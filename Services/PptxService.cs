using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using AhsAnnotate.Models;
using PdfSharpCore.Drawing;
using PdfSharpCore.Fonts;
using PdfSharpCore.Pdf;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace AhsAnnotate.Services;

/// <summary>Result of converting a .pptx deck to PDF, fully in memory.</summary>
public sealed class PptxConversion
{
    public required byte[] PdfBytes { get; init; }
    public required int SlideCount { get; init; }
    /// <summary>Preset animation effects found across all slides
    /// (outermost p:cTn nodes carrying @presetClass; a paragraph
    /// build counts once, like PowerPoint's animation pane, and
    /// trigger-sequence effects are included). They are not played
    /// stepwise — see PptxService remarks for the final state that
    /// is drawn instead.</summary>
    public required int AnimationCount { get; init; }
    /// <summary>Per-slide shape counts / outcome, for the log and
    /// diagnostics summary (a white slide must be explainable
    /// from the log alone: total vs drawn vs hidden vs failed).</summary>
    public required IReadOnlyList<PptxSlideDiagnostics> Slides { get; init; }
    /// <summary>Slides that failed outright (blank page substituted).</summary>
    public int FailedSlides => Slides.Count(s => s.Failed);
    /// <summary>Slides with no slide-tree shape drawn (white).</summary>
    public int BlankSlides => Slides.Count(s => s.ShapesDrawn == 0);
    /// <summary>False for blank/failed conversions: the caller must
    /// not cache them, so the next open reconverts instead of
    /// serving a white deck forever.</summary>
    // Same rule as OpenSpeedLogic.PptxCacheable in the main app,
    // inlined so this assembly needs no main-app reference and
    // no duplicate type crosses the DLL boundary.
    public bool Cacheable =>
        SlideCount > 0 && FailedSlides == 0
        && BlankSlides < SlideCount
        && !(ShapesTotal > 0 && ShapesFailed * 10 > ShapesTotal);
    public int ShapesTotal => Slides.Sum(s => s.ShapesTotal);
    public int ShapesDrawn => Slides.Sum(s => s.ShapesDrawn);
    public int ShapesHidden => Slides.Sum(s => s.ShapesHidden);
    public int ShapesFailed => Slides.Sum(s => s.ShapesFailed);
}

/// <summary>One slide's conversion outcome: shape counts for the
/// slide tree (master/layout drawn counted separately), animation
/// count, and whether the white-slide guards fired (animation
/// disabled / retried / background protected / duplicate ids).</summary>
public sealed class PptxSlideDiagnostics
{
    public int Index; // 1-based
    public string PartPath = "";
    public int Animations;
    public int ShapesTotal;
    public int ShapesDrawn;
    public int ShapesHidden;
    public int ShapesFailed;
    public int MasterShapesDrawn;
    public int DuplicateShapeIds;
    public int ProtectedBackgrounds;
    /// <summary>Animation final state was not applied (resolve
    /// failed or blank-slide retry): authored state was drawn.</summary>
    public bool AnimationDisabled;
    public bool Retried;
    public bool Failed;
    public string? Error;
    public List<string> FailedReasons = new();
    /// <summary>Embedded images drawn on this slide, how many
    /// were downscaled to their display-size target, and the
    /// widest source vs stored widths (resolution reports are
    /// explainable from the log alone).</summary>
    public int Images;
    public int ImagesDownscaled;
    public int ImageMaxSourceWidth;
    public int ImageMaxStoredWidth;

    public string Summary() =>
        $"slide {Index} ({PartPath}): shapes {ShapesDrawn}/{ShapesTotal} drawn, " +
        $"{ShapesHidden} hidden, {ShapesFailed} failed, " +
        $"master/layout {MasterShapesDrawn} drawn, anim {Animations}" +
        (DuplicateShapeIds > 0 ? $", duplicateIds {DuplicateShapeIds}" : "") +
        (ProtectedBackgrounds > 0
            ? $", protectedBackgrounds {ProtectedBackgrounds}" : "") +
        (AnimationDisabled ? ", animationDisabled" : "") +
        (Retried ? ", retried" : "") +
        (Failed ? ", FAILED" : "") +
        (Error != null ? $", error: {Error}" : "") +
        (FailedReasons.Count > 0 ? ", failedReasons: " +
            string.Join(" | ", FailedReasons.Take(3)) : "") +
        (Images > 0
            ? $", images {Images} ({ImagesDownscaled} downscaled, " +
              $"maxWidth {ImageMaxSourceWidth}->{ImageMaxStoredWidth})"
            : "");
}

/// <summary>
/// PPTX animation final-state resolution (pure XML in, state out —
/// unit-testable headlessly via LogicTests, which compiles this file).
///
/// Semantics, deliberately a safe subset of PowerPoint playback:
///  • The main sequence (p:seq whose cTn @nodeType="mainSeq")
///    is applied, in document order — that is the state after the
///    presenter has clicked through the slide. Interactive/trigger
///    sequences are counted; their entrances also reveal
///    authored-hidden shapes (the common click-to-reveal-answer
///    pattern, which otherwise renders white), but trigger
///    exit/emph/path effects are never applied.
///  • White-slide guard: a shape covering ≥90% of the slide is
///    the background. Exit/hidden/motion must never remove it —
///    decks that exit or author-hide their full-slide background
///    (relying on a later entrance, a trigger, or a duplicate id)
///    otherwise render as a blank white page.
///  • Duplicate shape ids (corrupt/generator decks) are keyed by
///    (id, occurrence in document order): each duplicate keeps
///    its own authored state instead of inheriting the first
///    twin's hidden state. Animation targets resolve to the
///    first occurrence, the only unambiguous reading.
///  • presetClass entr → visible at end, exit → hidden at end,
///    emph/path/verb/mediaplay → visibility unchanged. A held
///    p:set of style.visibility inside an entr/exit effect is more
///    authoritative than the class and wins; sets inside emph/path
///    effects (flash/blink style) are ignored so they cannot hide a
///    shape PowerPoint leaves on screen.
///  • Authored-hidden shapes (cNvPr @hidden) start hidden — whole
///    shape and every paragraph — until an entrance shows them.
///  • Paragraph targets (spTgt/txEl/pRg) show/hide only those
///    paragraphs; the shape frame/fill is untouched, matching a
///    text build. A shape-level entrance clears paragraph hiding.
///  • Motion paths (p:animMotion) accumulate their end displacement
///    (path end − path start, fractions of the slide size, @rAng
///    applied). Sequential paths therefore add up.
///  • Standalone held visibility sets / motion nodes in the main
///    sequence (custom effects with no preset wrapper) also apply.
///  • Count: outermost preset nodes only (a preset nested inside
///    another preset is part of that effect), with a consecutive
///    run of paragraph-build nodes for the same shape/preset
///    counted once, like the animation pane.
/// Not resolved: emphasis scale/rotation/colour end states, generic
/// ppt_x/ppt_y anim position, character-range (charRg) targets
/// (treated as paragraph-less, so they never hide a whole shape).
/// </summary>
internal static class PptxAnimationLogic
{
    private static readonly XNamespace P =
        "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A =
        "http://schemas.openxmlformats.org/drawingml/2006/main";

    /// <summary>Slide-area fraction at/above which a shape is the
    /// background and exit/hidden/motion may not remove it.</summary>
    internal const double BackgroundCoverageThreshold = 0.90;

    internal sealed class ShapeFinalState
    {
        public bool Visible = true;
        public double OffsetXPt;
        public double OffsetYPt;
        public HashSet<int> HiddenParagraphs = new();
        public int ParagraphCount;
        /// <summary>Fraction of the slide area this shape covers
        /// (intersection of its rect with the slide).</summary>
        public double Coverage;
        public bool AuthoredHidden;
        /// <summary>≥90% coverage: never removed by exit/hidden.</summary>
        public bool ProtectedBackground;
    }

    internal sealed record PresetEffectInfo(
        int? PresetId, string PresetClass, int? PresetSubtype,
        string? NodeType, int? Spid, (int Start, int End)? Paragraphs,
        bool InMainSequence);

    internal sealed class SlideAnimationResult
    {
        public int EffectCount;
        /// <summary>Keyed by (shape id, occurrence in document
        /// order) so duplicate ids keep separate authored states.</summary>
        public Dictionary<(int Id, int Occurrence), ShapeFinalState>
            Shapes = new();
        public List<PresetEffectInfo> Effects = new();
        /// <summary>Extra occurrences beyond the first, summed over
        /// duplicated ids (diagnostics).</summary>
        public int DuplicateShapeIds;
        /// <summary>Seeded ≥90%-coverage background shapes.</summary>
        public int ProtectedBackgrounds;

        public ShapeFinalState? State(int id, int occurrence = 0) =>
            Shapes.TryGetValue((id, occurrence), out var st) ? st : null;
    }

    private static bool Flag(XAttribute? attr) =>
        attr != null && (attr.Value == "1" ||
            string.Equals(attr.Value, "true",
                          StringComparison.OrdinalIgnoreCase));

    private static int? IntAttr(XElement? el, string name) =>
        el != null && int.TryParse(el.Attribute(name)?.Value,
            NumberStyles.Integer, CultureInfo.InvariantCulture,
            out int v) ? v : null;

    /// <summary>cNvPr of a shape element (nvSpPr/nvPicPr/nvGrpSpPr/
    /// nvCxnSpPr/nvGraphicFramePr), or null for non-shapes such as
    /// mc:AlternateContent.</summary>
    internal static XElement? CNvPr(XElement shape) =>
        shape.Elements()
            .FirstOrDefault(e => e.Name.LocalName.StartsWith(
                "nv", StringComparison.Ordinal))
            ?.Element(P + "cNvPr");

    internal static int? ShapeId(XElement shape) =>
        IntAttr(CNvPr(shape), "id");

    internal static bool AuthoredHidden(XElement shape) =>
        Flag(CNvPr(shape)?.Attribute("hidden"));

    /// <summary>Fraction of the slide area a shape's rect covers
    /// (intersection with the slide, so a huge off-slide shape does
    /// not count). 0 when the shape carries no xfrm (geometry
    /// inherited from the layout is not resolved here). Group
    /// children are measured in group-child coordinates — an
    /// approximation, exact for the usual full-slide background
    /// shapes that sit at the top level.</summary>
    internal static double CoverageFraction(
        XElement shape, double slideWidthPt, double slideHeightPt)
    {
        if (slideWidthPt <= 0 || slideHeightPt <= 0) return 0;
        var xfrm = shape.Element(P + "spPr")?.Element(A + "xfrm")
                   ?? shape.Element(P + "grpSpPr")?.Element(A + "xfrm")
                   ?? shape.Element(P + "xfrm"); // graphicFrame
        var off = xfrm?.Element(A + "off");
        var ext = xfrm?.Element(A + "ext");
        double? ox = NumAttr(off, "x"), oy = NumAttr(off, "y");
        double? cx = NumAttr(ext, "cx"), cy = NumAttr(ext, "cy");
        if (ox == null || oy == null || cx == null || cy == null)
            return 0;
        double x = PptxLogic.EmuToPt(ox.Value);
        double y = PptxLogic.EmuToPt(oy.Value);
        double w = Math.Abs(PptxLogic.EmuToPt(cx.Value));
        double h = Math.Abs(PptxLogic.EmuToPt(cy.Value));
        double overlapW = Math.Min(x + w, slideWidthPt) - Math.Max(x, 0);
        double overlapH = Math.Min(y + h, slideHeightPt) - Math.Max(y, 0);
        if (overlapW <= 0 || overlapH <= 0) return 0;
        return overlapW * overlapH / (slideWidthPt * slideHeightPt);
    }

    internal static bool IsProtectedBackground(
        XElement shape, double slideWidthPt, double slideHeightPt) =>
        CoverageFraction(shape, slideWidthPt, slideHeightPt)
            >= BackgroundCoverageThreshold;

    private static double? NumAttr(XElement? el, string name) =>
        el != null && double.TryParse(el.Attribute(name)?.Value,
            NumberStyles.Float, CultureInfo.InvariantCulture,
            out double v) ? v : null;

    internal static bool IsShapeElement(XElement e) =>
        e.Name.LocalName is "sp" or "pic" or "grpSp" or "cxnSp"
            or "graphicFrame";

    /// <summary>Walk shape elements in exactly the order the
    /// renderer draws them: tree children in document order,
    /// group children recursed, mc:AlternateContent via its
    /// Fallback only (the Choice branch is never drawn, so its
    /// shapes must not consume duplicate-id occurrences).</summary>
    internal static void WalkShapes(XElement parent,
                                    Action<XElement> visit)
    {
        foreach (var child in parent.Elements())
        {
            if (IsShapeElement(child))
            {
                visit(child);
                if (child.Name.LocalName == "grpSp")
                    WalkShapes(child, visit);
            }
            else if (child.Name.LocalName == "AlternateContent")
            {
                // Mirror the renderer: Fallback branch, else the
                // Choice branch when no Fallback exists.
                var branch = child.Elements().FirstOrDefault(
                        e => e.Name.LocalName == "Fallback")
                    ?? child.Elements().FirstOrDefault(
                        e => e.Name.LocalName == "Choice");
                if (branch != null) WalkShapes(branch, visit);
            }
        }
    }

    public static SlideAnimationResult Resolve(
        XElement? slideRoot, double slideWidthPt, double slideHeightPt) =>
        ResolveCore(slideRoot, slideWidthPt, slideHeightPt,
                    applyTiming: true);

    /// <summary>Authored state only, animation disabled: the
    /// fallback when Resolve throws or a slide renders blank.
    /// Effects are still counted (defensively) for the notice,
    /// but no timing is applied — authored-hidden shapes stay
    /// hidden, exited shapes stay visible, and the ≥90%
    /// background guard still holds.</summary>
    public static SlideAnimationResult ResolveAuthoredOnly(
        XElement? slideRoot, double slideWidthPt, double slideHeightPt) =>
        ResolveCore(slideRoot, slideWidthPt, slideHeightPt,
                    applyTiming: false);

    private static SlideAnimationResult ResolveCore(
        XElement? slideRoot, double slideWidthPt, double slideHeightPt,
        bool applyTiming)
    {
        var result = new SlideAnimationResult();
        if (slideRoot == null) return result;
        var states = result.Shapes;

        // Seed every slide shape (group children included) with its
        // authored visibility, so untouched hidden shapes stay
        // hidden. Duplicate ids get one state per occurrence: a
        // hidden first twin must not poison its visible duplicate
        // (a white-slide cause in generator decks).
        var spTree = slideRoot.Element(P + "cSld")?.Element(P + "spTree");
        var occurrences = new Dictionary<int, int>();
        if (spTree != null)
            WalkShapes(spTree, shape =>
            {
                if (ShapeId(shape) is not int id) return;
                int occurrence = occurrences.TryGetValue(id, out int n)
                    ? n : 0;
                occurrences[id] = occurrence + 1;
                if (occurrence > 0) result.DuplicateShapeIds++;
                int paras = shape.Element(P + "txBody")
                                ?.Elements(A + "p").Count() ?? 0;
                bool hidden = AuthoredHidden(shape);
                double coverage = CoverageFraction(
                    shape, slideWidthPt, slideHeightPt);
                bool protectedBg =
                    coverage >= BackgroundCoverageThreshold;
                if (protectedBg) result.ProtectedBackgrounds++;
                states[(id, occurrence)] = new ShapeFinalState
                {
                    // The background is never authored-hidden away.
                    Visible = !hidden || protectedBg,
                    ParagraphCount = paras,
                    Coverage = coverage,
                    AuthoredHidden = hidden,
                    ProtectedBackground = protectedBg,
                    HiddenParagraphs = hidden && !protectedBg
                        ? new HashSet<int>(Enumerable.Range(0, paras))
                        : new HashSet<int>()
                };
            });

        var timing = slideRoot.Element(P + "timing");
        if (timing == null) return result;

        XElement? mainSeq = timing.Descendants(P + "seq")
            .FirstOrDefault(seq =>
                seq.Element(P + "cTn")?.Attribute("nodeType")?.Value
                    == "mainSeq"
                || seq.Attribute("nodeType")?.Value == "mainSeq");
        bool InMain(XElement node) =>
            mainSeq != null && node.Ancestors().Contains(mainSeq);
        bool InPreset(XElement node) => node.Ancestors().Any(a =>
            a.Name == P + "cTn" && a.Attribute("presetClass") != null);

        List<XElement> presets;
        try
        {
            presets = timing.Descendants(P + "cTn")
                .Where(c => c.Attribute("presetClass") != null
                            && !InPreset(c))
                .ToList();

            // Count + describe every outermost preset effect,
            // wherever it lives (main or trigger sequence);
            // collapse a consecutive paragraph-build run into the
            // one pane item it represents.
            (int? Spid, int? Id, string Class, int? Grp)? prevBuild = null;
            foreach (var ctn in presets)
            {
                var info = Describe(ctn, InMain(ctn));
                result.Effects.Add(info);
                bool isBuild = info.Paragraphs != null;
                var key = (info.Spid, info.PresetId, info.PresetClass,
                           IntAttr(ctn, "grpId"));
                if (!(isBuild && prevBuild == key)) result.EffectCount++;
                prevBuild = isBuild ? key : null;
            }
        }
        catch
        {
            // Authored-only fallback must never throw on the very
            // timing tree that broke Resolve; counting is a notice,
            // not worth losing the slide over.
            if (applyTiming) throw;
            return result;
        }
        if (!applyTiming) return result;

        ShapeFinalState StateFor(int spid)
        {
            // Animation targets resolve to the first occurrence.
            if (!states.TryGetValue((spid, 0), out var st))
                states[(spid, 0)] = st = new ShapeFinalState();
            return st;
        }

        void ApplyVisibility(int spid, (int Start, int End)? paras,
                             bool visible)
        {
            var st = StateFor(spid);
            if (paras is { } range)
            {
                int start = Math.Max(0, range.Start);
                int end = range.End;
                if (st.ParagraphCount > 0)
                    end = Math.Min(end, st.ParagraphCount - 1);
                end = Math.Min(end, start + 999); // corrupt-range guard
                if (visible)
                {
                    st.Visible = true;
                    for (int i = start; i <= end; i++)
                        st.HiddenParagraphs.Remove(i);
                }
                else
                {
                    // Frame/fill stays; only the paragraphs go.
                    for (int i = start; i <= end; i++)
                        st.HiddenParagraphs.Add(i);
                }
            }
            else if (visible)
            {
                st.Visible = true;
                st.HiddenParagraphs.Clear();
            }
            else if (!st.ProtectedBackground)
                st.Visible = false;
            // else: exit/hidden never removes the ≥90% background.
        }

        void ApplyMotion(int spid, XElement animMotion)
        {
            var st = StateFor(spid);
            // A motion path must not slide the background away
            // either — same white page by another route.
            if (st.ProtectedBackground) return;
            if (MotionOffsetPt(animMotion, slideWidthPt, slideHeightPt)
                    is not { } off) return;
            st.OffsetXPt += off.X;
            st.OffsetYPt += off.Y;
        }

        // End visibility of an entr/exit preset: last held
        // visibility set for the target wins over the class
        // (Appear/Disappear carry one); an unheld set reverts at
        // effect end, so it must not override the class.
        bool? PresetEndVisible(XElement node, PresetEffectInfo info)
        {
            if (info.PresetClass is not ("entr" or "exit")) return null;
            bool? endVisible = null;
            foreach (var set in node.Descendants(P + "set"))
                if (VisibilitySet(set) is { Held: true } vs
                    && vs.Spid == info.Spid)
                    endVisible = vs.Visible;
            return endVisible ?? info.PresetClass == "entr";
        }

        // One document-order pass over the main sequence so preset
        // effects and standalone set/motion nodes interleave exactly
        // as authored.
        foreach (var node in timing.Descendants())
        {
            if (!InMain(node)) continue;
            if (node.Name == P + "cTn"
                && node.Attribute("presetClass") != null
                && !InPreset(node))
            {
                var info = Describe(node, inMain: true);
                if (info.Spid is not int spid) continue;
                if (PresetEndVisible(node, info) is bool vis)
                    ApplyVisibility(spid, info.Paragraphs, vis);
                foreach (var motion in node.Descendants(P + "animMotion"))
                    if (TargetOf(motion).Spid == spid
                        && MotionPersists(motion, node,
                                          info.PresetClass == "path"))
                        ApplyMotion(spid, motion);
            }
            else if (node.Name == P + "set" && !InPreset(node))
            {
                // Custom held set with no preset wrapper. Unheld sets
                // revert when the effect ends, so they change nothing
                // in the final state.
                if (VisibilitySet(node) is { Held: true } vs)
                    ApplyVisibility(vs.Spid, vs.Paragraphs, vs.Visible);
            }
            else if (node.Name == P + "animMotion" && !InPreset(node))
            {
                if (TargetOf(node).Spid is int spid
                    && MotionPersists(node, null, isPathPreset: false))
                    ApplyMotion(spid, node);
            }
        }

        // Trigger (interactive) sequences: entrances reveal
        // authored-hidden shapes — click-to-reveal content is
        // authored hidden and only a trigger entrance shows it,
        // so ignoring triggers rendered those slides white.
        // Trigger exits/emphasis/paths stay unapplied: they only
        // run on a click that may never happen, and applying an
        // exit would hide content the presenter may never remove.
        foreach (var node in presets)
        {
            if (InMain(node)) continue;
            var info = Describe(node, inMain: false);
            if (info.PresetClass != "entr"
                || info.Spid is not int spid) continue;
            if (PresetEndVisible(node, info) == true)
                ApplyVisibility(spid, info.Paragraphs, visible: true);
        }
        return result;
    }

    private static PresetEffectInfo Describe(XElement ctn, bool inMain)
    {
        var (spid, paras) = TargetOf(ctn);
        return new PresetEffectInfo(
            IntAttr(ctn, "presetID"),
            ctn.Attribute("presetClass")?.Value ?? "",
            IntAttr(ctn, "presetSubtype"),
            ctn.Attribute("nodeType")?.Value,
            spid, paras, inMain);
    }

    /// <summary>First spTgt target under a timing node: shape id and
    /// paragraph range (null range = whole shape; charRg counts as
    /// whole-shape here but callers only hide on entr/exit class, and
    /// a char-range exit hiding the shape would be wrong, so charRg
    /// is reported as an empty range that hides no paragraph and
    /// leaves the frame — see the range handling in Resolve).</summary>
    private static (int? Spid, (int Start, int End)? Paragraphs)
        TargetOf(XElement node)
    {
        var spTgt = node.Descendants(P + "spTgt").FirstOrDefault();
        if (spTgt == null) return (null, null);
        int? spid = IntAttr(spTgt, "spid");
        var txEl = spTgt.Element(P + "txEl");
        var pRg = txEl?.Element(P + "pRg");
        if (pRg != null)
            return (spid, (IntAttr(pRg, "st") ?? 0,
                           IntAttr(pRg, "end") ?? int.MaxValue));
        if (txEl?.Element(P + "charRg") != null)
            return (spid, (-1, -1)); // hides/shows no paragraph
        return (spid, null);
    }

    /// <summary>A p:set of style.visibility, or null when the set
    /// animates something else. Held = its cTn fill="hold".</summary>
    private static (int Spid, (int Start, int End)? Paragraphs,
                    bool Visible, bool Held)? VisibilitySet(XElement set)
    {
        var cBhvr = set.Element(P + "cBhvr");
        bool isVisibility = cBhvr?.Element(P + "attrNameLst")
            ?.Elements(P + "attrName")
            .Any(a => a.Value.Trim() == "style.visibility") == true;
        if (!isVisibility) return null;
        string? val = set.Element(P + "to")?.Element(P + "strVal")
            ?.Attribute("val")?.Value;
        if (val is not ("visible" or "hidden")) return null;
        var (spid, paras) = TargetOf(set);
        if (spid is not int id) return null;
        bool held = cBhvr?.Element(P + "cTn")?.Attribute("fill")?.Value
                    == "hold";
        return (id, paras, val == "visible", held);
    }

    /// <summary>Whether a motion node's displacement survives into
    /// the final state: a motion-path preset ends displaced unless
    /// explicitly fill="remove"; motion buried in another preset (or
    /// standalone) only persists when held.</summary>
    private static bool MotionPersists(
        XElement animMotion, XElement? presetCtn, bool isPathPreset)
    {
        string? motionFill = animMotion.Element(P + "cBhvr")
            ?.Element(P + "cTn")?.Attribute("fill")?.Value;
        string? presetFill = presetCtn?.Attribute("fill")?.Value;
        if (motionFill == "remove" || presetFill == "remove")
            return false;
        return isPathPreset || motionFill == "hold"
               || presetFill == "hold";
    }

    /// <summary>End displacement of a p:animMotion in points, or
    /// null when it carries no usable path/from-to/by.</summary>
    internal static (double X, double Y)? MotionOffsetPt(
        XElement animMotion, double slideWidthPt, double slideHeightPt)
    {
        double dxFrac, dyFrac;
        string? path = animMotion.Attribute("path")?.Value;
        if (!string.IsNullOrWhiteSpace(path)
            && TryMotionPathOffset(path, out dxFrac, out dyFrac))
        {
            // path parsed below
        }
        else
        {
            (double X, double Y)? Pt(string name)
            {
                var el = animMotion.Element(P + name);
                if (el == null) return null;
                double x = ParseNum(el.Attribute("x")?.Value) ?? 0;
                double y = ParseNum(el.Attribute("y")?.Value) ?? 0;
                // TLPoint values are slide fractions in some writers
                // and 100000ths in others; magnitude tells them apart.
                if (Math.Abs(x) > 2 || Math.Abs(y) > 2)
                { x /= 100000.0; y /= 100000.0; }
                return (x, y);
            }
            if (Pt("by") is { } by) { dxFrac = by.X; dyFrac = by.Y; }
            else if (Pt("to") is { } to)
            {
                var from = Pt("from") ?? (0, 0);
                dxFrac = to.X - from.X; dyFrac = to.Y - from.Y;
            }
            else return null;
        }
        if (!double.IsFinite(dxFrac) || !double.IsFinite(dyFrac))
            return null;
        double dx = Math.Clamp(dxFrac, -3, 3) * slideWidthPt;
        double dy = Math.Clamp(dyFrac, -3, 3) * slideHeightPt;
        double rAng = (ParseNum(animMotion.Attribute("rAng")?.Value)
                       ?? 0) / 60000.0; // 60000ths of a degree
        if (Math.Abs(rAng % 360) > 0.001)
        {
            double rad = rAng * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            // Screen coordinates (y down): positive angle is clockwise.
            (dx, dy) = (dx * cos - dy * sin, dx * sin + dy * cos);
        }
        return (dx, dy);
    }

    private static double? ParseNum(string? s) =>
        s != null && double.TryParse(s, NumberStyles.Float,
            CultureInfo.InvariantCulture, out double v) ? v : null;

    /// <summary>
    /// Displacement of a DrawingML motion path ("M 0 0 L 0.25 0.1 E",
    /// curves "C …", relative lowercase forms, H/V, arcs) as slide
    /// fractions: final point − first move point. Only the end point
    /// matters for the final state, so curve control points are
    /// consumed but not evaluated.
    /// </summary>
    internal static bool TryMotionPathOffset(
        string path, out double dxFrac, out double dyFrac)
    {
        dxFrac = dyFrac = 0;
        var tokens = new List<object>(); // char command or double
        int i = 0;
        while (i < path.Length)
        {
            char c = path[i];
            if (char.IsWhiteSpace(c) || c == ',') { i++; continue; }
            if (char.IsLetter(c)) { tokens.Add(c); i++; continue; }
            int start = i;
            if (c is '+' or '-') i++;
            bool dot = false, digit = false;
            while (i < path.Length)
            {
                char d = path[i];
                if (char.IsDigit(d)) { digit = true; i++; }
                else if (d == '.' && !dot) { dot = true; i++; }
                else if (d is 'e' or 'E' && digit)
                {
                    i++;
                    if (i < path.Length && path[i] is '+' or '-') i++;
                }
                else break;
            }
            if (!digit || ParseNum(path[start..i]) is not double num)
                return false;
            tokens.Add(num);
        }

        double cx = 0, cy = 0, startX = 0, startY = 0;
        bool haveStart = false;
        char cmd = '\0';
        int t = 0;
        double Next() => t < tokens.Count && tokens[t] is double d
            ? (t++, d).Item2 : double.NaN;
        bool HasNum() => t < tokens.Count && tokens[t] is double;

        while (t < tokens.Count)
        {
            if (tokens[t] is char letter)
            {
                cmd = letter;
                t++;
                if (cmd is 'E' or 'e') break;
                if (cmd is 'Z' or 'z') { cx = startX; cy = startY; continue; }
            }
            if (cmd == '\0' || !HasNum()) return haveStart;
            bool rel = char.IsLower(cmd);
            switch (char.ToUpperInvariant(cmd))
            {
                case 'M':
                case 'L':
                case 'T':
                {
                    double x = Next(), y = Next();
                    if (!double.IsFinite(x) || !double.IsFinite(y))
                        return false;
                    if (rel) { x += cx; y += cy; }
                    cx = x; cy = y;
                    if (char.ToUpperInvariant(cmd) == 'M' && !haveStart)
                    { startX = cx; startY = cy; haveStart = true; }
                    if (char.ToUpperInvariant(cmd) == 'M')
                        cmd = rel ? 'l' : 'L'; // implicit lineto
                    break;
                }
                case 'H':
                {
                    double x = Next();
                    if (!double.IsFinite(x)) return false;
                    cx = rel ? cx + x : x;
                    break;
                }
                case 'V':
                {
                    double y = Next();
                    if (!double.IsFinite(y)) return false;
                    cy = rel ? cy + y : y;
                    break;
                }
                case 'C':
                {
                    double[] a = { Next(), Next(), Next(), Next(),
                                   Next(), Next() };
                    if (a.Any(v => !double.IsFinite(v))) return false;
                    cx = rel ? cx + a[4] : a[4];
                    cy = rel ? cy + a[5] : a[5];
                    break;
                }
                case 'S':
                case 'Q':
                {
                    double[] a = { Next(), Next(), Next(), Next() };
                    if (a.Any(v => !double.IsFinite(v))) return false;
                    cx = rel ? cx + a[2] : a[2];
                    cy = rel ? cy + a[3] : a[3];
                    break;
                }
                case 'A':
                {
                    double[] a = { Next(), Next(), Next(), Next(),
                                   Next(), Next(), Next() };
                    if (a.Any(v => !double.IsFinite(v))) return false;
                    cx = rel ? cx + a[5] : a[5];
                    cy = rel ? cy + a[6] : a[6];
                    break;
                }
                default:
                    return haveStart;
            }
        }
        if (!haveStart) return false;
        dxFrac = cx - startX;
        dyFrac = cy - startY;
        return double.IsFinite(dxFrac) && double.IsFinite(dyFrac);
    }
}

/// <summary>
/// Self-contained PPTX → PDF conversion. No external software (no
/// PowerPoint, no LibreOffice) and no extra packages: the deck is an
/// OPC zip of DrawingML, parsed with System.IO.Compression +
/// System.Xml.Linq and drawn with PdfSharpCore (SkiaSharp, already a
/// transitive dependency, only re-encodes oversized/odd-format images).
///
/// What renders, per slide, in document (z) order:
///  • slide size + slide order from ppt/presentation.xml and its rels;
///  • a solid slide background (p:bg) when the slide itself declares one;
///  • text boxes / placeholders / autoshape text: paragraphs, runs with
///    font size (@sz/100 pt, default 18), bold/italic, srgbClr colour,
///    paragraph alignment, word wrap, insets, vertical anchor;
///  • pictures (a:blip @r:embed via the slide's rels) drawn into their
///    shape rectangle; on weak PCs images wider than 1600 px are
///    downscaled and re-encoded as PNG first;
///  • basic autoshapes (rect, roundRect, ellipse, line, triangle,
///    diamond; anything else falls back to its bounding rectangle) with
///    solid fill / outline from spPr, plus connectors;
///  • group shapes, recursed with their chOff/chExt transform applied;
///  • shape rotation (@rot) around the shape centre.
///
/// Honest limits — this is a faithful static rendering, not PowerPoint:
///  • Animations/transitions are NOT played stepwise. Each slide is
///    drawn in the final state of its main animation sequence
///    (p:timing mainSeq, applied in document order): entrance effects
///    end visible, exit effects end hidden, an authored-hidden shape
///    (cNvPr @hidden) stays hidden unless an entrance shows it,
///    paragraph builds hide/show only their paragraphs, a held
///    style.visibility set wins over the preset class, and a motion
///    path (presetClass="path") shifts the shape by the path's end
///    displacement. Trigger-sequence effects are counted in
///    AnimationCount; trigger entrances reveal authored-hidden
///    shapes (click-to-reveal), other trigger effects are not
///    applied. A shape covering ≥90% of the slide is the
///    background and exit/hidden/motion never removes it, and a
///    slide that fails or renders blank retries once with
///    animation disabled (authored state) instead of staying
///    white. Emphasis scale/rotation/colour end states are not applied
///    — those shapes stay at their authored size/angle/colour.
///    AnimationCount reports the effect count so the UI can say
///    "N animations (final state)" instead of pretending.
///  • Theme/master/layout inheritance IS resolved: scheme colours
///    (with tint/shade), slide→layout→master background (solid,
///    gradient first stop, picture, theme bg style), master/layout
///    shapes under the slide, placeholder geometry and text styles
///    (lstStyle + master txStyles), theme fonts (+mj-lt etc.) and
///    p:style fill/line references.
///  • Tables render; charts/SmartArt show their fallback shapes when
///    present, else a labelled placeholder. Video/media shows its
///    poster frame with a play badge, or a dark media block when the
///    deck has no poster. Cropped-picture source rectangles, shadows
///    and other effects are not applied.
///  • Fonts sync with the PC: the deck's typeface is used when it is
///    installed (embedded deck fonts win when readable); complex
///    script (e.g. Bangla) falls back to an installed font that
///    actually covers it and is HarfBuzz-shaped, so conjuncts form
///    instead of tofu boxes.
///
/// Robustness: a corrupt or missing part skips that shape (or leaves a
/// blank page for a corrupt slide) instead of failing the whole deck.
/// Per-slide diagnostics (shape total/drawn/hidden/failed) ride along
/// in the result for the log, and blank/failed conversions report
/// Cacheable=false so callers never cache a white deck.
/// Only a file that is not a readable presentation at all — not a zip,
/// no ppt/presentation.xml, or zero slides — throws
/// <see cref="InvalidDataException"/>. Zip-bomb guards cap the entry
/// count and total/per-entry uncompressed sizes.
/// </summary>
public static class PptxService
{
    /// <summary>Stable contract with the main app loader
    /// (Models/PptxContracts.cs in AnyInk): bump on both sides
    /// if the ConvertToPdf surface changes.</summary>
    public const int ContractVersion = 1;

    // Zip safety caps: generous for real decks, fatal for zip bombs.
    private const int MaxEntries = 2000;
    private const long MaxTotalUncompressed = 512L * 1024 * 1024;
    private const long MaxEntryUncompressed = 128L * 1024 * 1024;
    private const long MaxXmlBytes = 32L * 1024 * 1024;
    private const int MaxSlides = 1000;

    private static readonly XNamespace P =
        "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A =
        "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace MC =
        "http://schemas.openxmlformats.org/markup-compatibility/2006";

    public static bool IsPptx(string path) => PptxLogic.IsPptxExtension(path);

    /// <summary>Convert the .pptx at <paramref name="path"/> to PDF bytes.
    /// <paramref name="weakPc"/> downscales wide images before embedding
    /// so the resulting PDF stays light to render on a weak machine.</summary>
    public static PptxConversion ConvertToPdf(string path, bool weakPc)
    {
        using var file = File.OpenRead(path);
        return ConvertToPdf(file, weakPc, Path.GetFileNameWithoutExtension(path));
    }

    internal static PptxConversion ConvertToPdf(Stream stream, bool weakPc, string title)
    {
        Dictionary<string, ZipArchiveEntry> parts;
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            parts = IndexParts(zip);
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                "This file is not a readable PowerPoint (.pptx) presentation.", ex);
        }

        using (zip)
        {
            var presentation = ReadXml(parts, "ppt/presentation.xml")
                ?? throw new InvalidDataException(
                    "This file is not a PowerPoint (.pptx) presentation " +
                    "(ppt/presentation.xml is missing or corrupt).");

            RegisterEmbeddedFonts(parts, presentation);
            var (slideWidthPt, slideHeightPt) = SlideSize(presentation);
            var slidePaths = SlideOrder(parts, presentation);
            if (slidePaths.Count == 0)
                throw new InvalidDataException("This presentation has no slides.");

            using var pdf = new PdfDocument();
            pdf.Info.Title = title;
            pdf.Info.Creator = "AnyInk";
            var renderer = new SlideRenderer(parts, weakPc);
            var slideDiags = new List<PptxSlideDiagnostics>();

            for (int i = 0; i < slidePaths.Count; i++)
            {
                string slidePath = slidePaths[i];
                var page = pdf.AddPage();
                page.Width = XUnit.FromPoint(slideWidthPt);
                page.Height = XUnit.FromPoint(slideHeightPt);
                using var gfx = XGraphics.FromPdfPage(page);
                gfx.DrawRectangle(XBrushes.White, 0, 0, slideWidthPt, slideHeightPt);
                slideDiags.Add(RenderSlideWithRetry(
                    renderer, gfx, slidePath, i + 1,
                    slideWidthPt, slideHeightPt));
            }

            using var ms = new MemoryStream();
            pdf.Save(ms, closeStream: false);
            return new PptxConversion
            {
                PdfBytes = ms.ToArray(),
                SlideCount = slidePaths.Count,
                AnimationCount = slideDiags.Sum(d => d.Animations),
                Slides = slideDiags
            };
        }
    }

    /// <summary>Draw one slide with the white-slide safety net:
    /// any failure, or a blank result (shapes exist but none
    /// drawn — the animation final state hid/failed them all),
    /// retries once with animation disabled (authored state).
    /// The retry paints over the first attempt on the same page:
    /// a blank first attempt left only background, and visible
    /// content beats a faithful white page. Every outcome lands
    /// in the returned diagnostics for the per-slide log; a slide
    /// that still fails stays as the blank page and marks the
    /// conversion uncacheable.</summary>
    private static PptxSlideDiagnostics RenderSlideWithRetry(
        SlideRenderer renderer, XGraphics gfx, string slidePath,
        int index, double slideWidthPt, double slideHeightPt)
    {
        PptxSlideDiagnostics diag;
        string? firstError = null;
        try
        {
            diag = renderer.RenderSlide(
                gfx, slidePath, index, slideWidthPt, slideHeightPt,
                applyAnimation: true);
        }
        catch (Exception ex)
        {
            firstError = ex.GetType().Name + ": " + ex.Message;
            diag = renderer.LastDiagnostics
                   ?? new PptxSlideDiagnostics
                   { Index = index, PartPath = slidePath };
        }

        // Blank OR mostly-hidden: a drawn background shape must
        // not mask content the animation state hid (the white
        // slide the user saw). Retry when hidden+failed at
        // least matches what was drawn.
        bool blank = diag.ShapesTotal > 0
                     && diag.ShapesHidden + diag.ShapesFailed > 0
                     && (diag.ShapesDrawn == 0
                         || (diag.ShapesHidden + diag.ShapesFailed >= 2
                             && diag.ShapesHidden + diag.ShapesFailed
                                > diag.ShapesDrawn));
        if (firstError == null && !blank) return diag;
        if (diag.Failed && firstError == null)
            return diag; // missing/corrupt part: retry cannot help

        string reason = firstError != null
            ? "render failed (" + firstError + ")"
            : $"blank after animation final state " +
              $"({diag.ShapesHidden} hidden, {diag.ShapesFailed} failed " +
              $"of {diag.ShapesTotal})";
        try
        {
            var retry = renderer.RenderSlide(
                gfx, slidePath, index, slideWidthPt, slideHeightPt,
                applyAnimation: false);
            retry.Retried = true;
            retry.AnimationDisabled = true;
            retry.Animations = Math.Max(retry.Animations, diag.Animations);
            retry.Error = reason + "; retried with animation disabled" +
                          (retry.Error != null ? "; " + retry.Error : "");
            bool stillBlank = retry.ShapesTotal > 0
                && retry.ShapesHidden + retry.ShapesFailed > 0
                && (retry.ShapesDrawn == 0
                    || (retry.ShapesHidden + retry.ShapesFailed >= 2
                        && retry.ShapesHidden + retry.ShapesFailed
                           > retry.ShapesDrawn));
            if (!stillBlank) return retry;
            // Last resort: authored-hidden content (click-to-
            // reveal decks whose trigger we could not resolve)
            // is drawn anyway. Visible content beats a white
            // slide — this is why PPTX went white again: the
            // authored retry kept the same hidden shapes hidden.
            var showAll = renderer.RenderSlide(
                gfx, slidePath, index, slideWidthPt, slideHeightPt,
                applyAnimation: false, ignoreHidden: true);
            showAll.Retried = true;
            showAll.AnimationDisabled = true;
            showAll.Animations = Math.Max(showAll.Animations, diag.Animations);
            showAll.Error = retry.Error +
                "; still blank, show-all fallback used";
            return showAll;
        }
        catch (Exception ex)
        {
            diag.Failed = true;
            diag.Retried = true;
            diag.AnimationDisabled = true;
            diag.Error = reason + "; animation-disabled retry also " +
                         "failed (" + ex.GetType().Name + ": " +
                         ex.Message + ")";
            return diag;
        }
    }

    // ── Package plumbing ─────────────────────────────────────────────

    private static Dictionary<string, ZipArchiveEntry> IndexParts(ZipArchive zip)
    {
        if (zip.Entries.Count > MaxEntries)
            throw new InvalidDataException(
                "This presentation has too many parts to open safely.");
        long total = 0;
        var parts = new Dictionary<string, ZipArchiveEntry>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            total += entry.Length;
            if (entry.Length > MaxEntryUncompressed || total > MaxTotalUncompressed)
                throw new InvalidDataException(
                    "This presentation is too large to open safely.");
            string name = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (name.Length > 0 && !name.EndsWith('/'))
                parts[name] = entry;
        }
        return parts;
    }

    private static byte[]? ReadPart(
        Dictionary<string, ZipArchiveEntry> parts, string partPath, long maxBytes)
    {
        if (!parts.TryGetValue(partPath, out var entry)) return null;
        if (entry.Length > maxBytes) return null;
        try
        {
            using var src = entry.Open();
            using var ms = new MemoryStream((int)Math.Min(entry.Length, 1 << 20));
            var buffer = new byte[81920];
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (ms.Length + read > maxBytes) return null;
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
        catch { return null; }
    }

    private static XDocument? ReadXml(
        Dictionary<string, ZipArchiveEntry> parts, string partPath)
    {
        byte[]? bytes = ReadPart(parts, partPath, MaxXmlBytes);
        if (bytes == null) return null;
        try
        {
            // DTDs prohibited and no resolver: a deck must never make us
            // fetch or expand anything external (XXE / billion laughs).
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmlBytes
            };
            using var ms = new MemoryStream(bytes);
            using var reader = XmlReader.Create(ms, settings);
            return XDocument.Load(reader);
        }
        catch { return null; }
    }

    /// <summary>Relationship Id → resolved part path for one part.</summary>
    private static Dictionary<string, string> Relationships(
        Dictionary<string, ZipArchiveEntry> parts, string ownerPart)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var doc = ReadXml(parts, PptxLogic.RelsPartPath(ownerPart));
        if (doc?.Root == null) return map;
        string baseDir = PptxLogic.PartDirectory(ownerPart);
        foreach (var rel in doc.Root.Elements())
        {
            if (rel.Name.LocalName != "Relationship") continue;
            string? id = (string?)rel.Attribute("Id");
            string? target = (string?)rel.Attribute("Target");
            string? mode = (string?)rel.Attribute("TargetMode");
            if (id == null || target == null) continue;
            if (string.Equals(mode, "External", StringComparison.OrdinalIgnoreCase))
                continue;
            string? resolved = PptxLogic.ResolvePartPath(baseDir, target);
            if (resolved != null) map[id] = resolved;
        }
        return map;
    }

    /// <summary>Relationship Id → (resolved part, relationship type).</summary>
    private static Dictionary<string, (string Part, string Type)> RelationshipsTyped(
        Dictionary<string, ZipArchiveEntry> parts, string ownerPart)
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        var doc = ReadXml(parts, PptxLogic.RelsPartPath(ownerPart));
        if (doc?.Root == null) return map;
        string baseDir = PptxLogic.PartDirectory(ownerPart);
        foreach (var rel in doc.Root.Elements())
        {
            if (rel.Name.LocalName != "Relationship") continue;
            string? id = (string?)rel.Attribute("Id");
            string? target = (string?)rel.Attribute("Target");
            string type = (string?)rel.Attribute("Type") ?? "";
            if (id == null || target == null) continue;
            if (string.Equals((string?)rel.Attribute("TargetMode"), "External",
                    StringComparison.OrdinalIgnoreCase))
            {
                // External media (linked video/audio): keep the target so
                // the shape can still show its poster / placeholder.
                map[id] = (target, type);
                continue;
            }
            string? resolved = PptxLogic.ResolvePartPath(baseDir, target);
            if (resolved != null) map[id] = (resolved, type);
        }
        return map;
    }

    // ── Embedded fonts ───────────────────────────────────────────────
    // Decks may embed their fonts (ppt/fonts/*.fntdata). When present
    // and readable they win over substitution, so the deck looks as
    // authored even on a PC without that font installed. Plain sfnt
    // data is used as-is; GUID-obfuscated data is de-obfuscated when
    // the GUID is present and the result validates as a font.

    private sealed class EmbeddedFontResolver : IFontResolver
    {
        private readonly IFontResolver _inner;
        public Dictionary<string, byte[]> Fonts = new(StringComparer.OrdinalIgnoreCase);
        public EmbeddedFontResolver(IFontResolver inner) => _inner = inner;
        public string DefaultFontName => _inner.DefaultFontName;
        public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic)
        {
            string key = Key(familyName, isBold, isItalic);
            if (Fonts.ContainsKey(key))
                return new FontResolverInfo(key);
            string plain = Key(familyName, false, false);
            if (Fonts.ContainsKey(plain))
                return new FontResolverInfo(plain);
            return _inner.ResolveTypeface(familyName, isBold, isItalic);
        }
        public byte[] GetFont(string faceName) =>
            Fonts.TryGetValue(faceName, out var bytes) ? bytes : _inner.GetFont(faceName);
        public static string Key(string family, bool bold, bool italic) =>
            "anyink-embedded:" + family + (bold ? ":b" : "") + (italic ? ":i" : "");
    }

    private static bool LooksLikeFont(byte[] b) =>
        b.Length > 4 &&
        ((b[0] == 0 && b[1] == 1 && b[2] == 0 && b[3] == 0) ||
         (b[0] == (byte)'O' && b[1] == (byte)'T' && b[2] == (byte)'T' && b[3] == (byte)'O') ||
         (b[0] == (byte)'t' && b[1] == (byte)'t' && b[2] == (byte)'c' && b[3] == (byte)'f') ||
         (b[0] == (byte)'t' && b[1] == (byte)'r' && b[2] == (byte)'u' && b[3] == (byte)'e'));

    private static byte[]? DeobfuscateFont(byte[] data, string? guidText)
    {
        if (LooksLikeFont(data)) return data;
        if (!Guid.TryParse(guidText, out var guid)) return null;
        byte[] key = guid.ToByteArray();
        foreach (bool reversed in new[] { true, false })
        {
            var copy = (byte[])data.Clone();
            for (int i = 0; i < Math.Min(32, copy.Length); i++)
                copy[i] ^= key[reversed ? 15 - (i % 16) : i % 16];
            if (LooksLikeFont(copy)) return copy;
        }
        return null;
    }

    private static void RegisterEmbeddedFonts(
        Dictionary<string, ZipArchiveEntry> parts, XDocument presentation)
    {
        try
        {
            var list = presentation.Root?.Element(P + "embeddedFontLst");
            if (list == null) return;
            var rels = Relationships(parts, "ppt/presentation.xml");
            var found = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var embedded in list.Elements(P + "embeddedFont"))
            {
                string? typeface = (string?)embedded.Element(P + "font")
                    ?.Attribute("typeface");
                if (string.IsNullOrWhiteSpace(typeface)) continue;
                string? guid = (string?)embedded.Attribute("guid");
                foreach (var (element, bold, italic) in new[]
                         {
                             ("regular", false, false), ("bold", true, false),
                             ("italic", false, true), ("boldItalic", true, true)
                         })
                {
                    string? id = (string?)embedded.Element(P + element)
                        ?.Attribute(R + "id");
                    if (id == null || !rels.TryGetValue(id, out string? part))
                        continue;
                    byte[]? raw = ReadPart(parts, part, MaxEntryUncompressed);
                    byte[]? font = raw == null ? null : DeobfuscateFont(raw, guid);
                    if (font != null)
                        found[EmbeddedFontResolver.Key(typeface, bold, italic)] = font;
                }
            }
            if (found.Count == 0) return;
            if (GlobalFontSettings.FontResolver is EmbeddedFontResolver existing)
            {
                foreach (var kv in found) existing.Fonts[kv.Key] = kv.Value;
            }
            else
            {
                var resolver = new EmbeddedFontResolver(
                    GlobalFontSettings.FontResolver);
                foreach (var kv in found) resolver.Fonts[kv.Key] = kv.Value;
                GlobalFontSettings.FontResolver = resolver;
            }
        }
        catch { /* embedded fonts are best-effort, never fatal */ }
    }

    private static (double WidthPt, double HeightPt) SlideSize(XDocument presentation)
    {
        var sz = presentation.Root?.Element(P + "sldSz");
        double cx = Num(sz?.Attribute("cx")) ?? 0;
        double cy = Num(sz?.Attribute("cy")) ?? 0;
        // Default 4:3 (10in × 7.5in) when the deck does not say.
        double w = cx > 0 ? PptxLogic.EmuToPt(cx) : 720;
        double h = cy > 0 ? PptxLogic.EmuToPt(cy) : 540;
        return (Math.Clamp(w, 36, 5000), Math.Clamp(h, 36, 5000));
    }

    private static List<string> SlideOrder(
        Dictionary<string, ZipArchiveEntry> parts, XDocument presentation)
    {
        var rels = Relationships(parts, "ppt/presentation.xml");
        var paths = new List<string>();
        var list = presentation.Root?.Element(P + "sldIdLst");
        if (list != null)
        {
            foreach (var sldId in list.Elements(P + "sldId"))
            {
                string? id = (string?)sldId.Attribute(R + "id");
                if (id != null && rels.TryGetValue(id, out string? part))
                    paths.Add(part);
                if (paths.Count >= MaxSlides) break;
            }
        }
        if (paths.Count == 0)
        {
            // Fallback: some generators omit sldIdLst ordering; take the
            // slide parts in name order rather than refusing the deck.
            paths = parts.Keys
                .Where(k => k.StartsWith("ppt/slides/slide",
                            StringComparison.OrdinalIgnoreCase) &&
                            k.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSlides)
                .ToList();
        }
        return paths;
    }

    // ── Small XML helpers ────────────────────────────────────────────

    private static double? Num(XAttribute? attr) =>
        attr != null &&
        double.TryParse(attr.Value, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double v)
            ? v : null;

    private static bool Flag(XAttribute? attr) =>
        attr != null && (attr.Value == "1" ||
            string.Equals(attr.Value, "true", StringComparison.OrdinalIgnoreCase));

    // ── Theme / master / layout context ──────────────────────────────
    // Real decks keep almost everything that matters — background,
    // placeholder geometry, text styles, scheme colours, theme fonts —
    // in the slide master/layout/theme, not on the slide itself.
    // Ignoring that inheritance renders most real slides white/blank,
    // so it is resolved here per slide.

    internal sealed class ThemeInfo
    {
        public Dictionary<string, (byte R, byte G, byte B)> Colors = new();
        public string? MajorLatin, MinorLatin, MajorCs, MinorCs, MajorEa, MinorEa;
        public List<XElement> BgFillStyles = new();
        public List<XElement> FillStyles = new();
        public List<XElement> LineStyles = new();
    }

    internal sealed class SlideContext
    {
        public ThemeInfo Theme = new();
        public Dictionary<string, string> ClrMap = new();
        public XDocument? LayoutDoc;
        public string? LayoutPath;
        public XDocument? MasterDoc;
        public string? MasterPath;
        public XElement? TxStyles; // master p:txStyles
        // Placeholder shapes inherited from layout then master.
        public List<XElement> LayoutPlaceholders = new();
        public List<XElement> MasterPlaceholders = new();
    }

    private static ThemeInfo ParseTheme(XDocument? doc)
    {
        var theme = new ThemeInfo();
        var elements = doc?.Root?.Element(A + "themeElements");
        var scheme = elements?.Element(A + "clrScheme");
        if (scheme != null)
            foreach (var c in scheme.Elements())
            {
                var srgb = c.Element(A + "srgbClr");
                var sys = c.Element(A + "sysClr");
                string? hex = (string?)srgb?.Attribute("val")
                              ?? (string?)sys?.Attribute("lastClr");
                if (PptxLogic.TryParseSrgb(hex, out var rgb))
                    theme.Colors[c.Name.LocalName] = rgb;
            }
        var fonts = elements?.Element(A + "fontScheme");
        string? Face(string majorMinor, string script) =>
            (string?)fonts?.Element(A + majorMinor)?.Element(A + script)
                ?.Attribute("typeface");
        theme.MajorLatin = Face("majorFont", "latin");
        theme.MinorLatin = Face("minorFont", "latin");
        theme.MajorCs = Face("majorFont", "cs");
        theme.MinorCs = Face("minorFont", "cs");
        theme.MajorEa = Face("majorFont", "ea");
        theme.MinorEa = Face("minorFont", "ea");
        var fmt = elements?.Element(A + "fmtScheme");
        theme.BgFillStyles = fmt?.Element(A + "bgFillStyleLst")
            ?.Elements().ToList() ?? new();
        theme.FillStyles = fmt?.Element(A + "fillStyleLst")
            ?.Elements().ToList() ?? new();
        theme.LineStyles = fmt?.Element(A + "lnStyleLst")
            ?.Elements().ToList() ?? new();
        return theme;
    }

    private static List<XElement> PlaceholdersOf(XDocument? doc)
    {
        var tree = doc?.Root?.Element(P + "cSld")?.Element(P + "spTree");
        if (tree == null) return new();
        return tree.Elements(P + "sp")
            .Where(sp => sp.Element(P + "nvSpPr")?.Element(P + "nvPr")
                             ?.Element(P + "ph") != null)
            .ToList();
    }

    private static (string Type, string? Idx) PlaceholderKey(XElement shape)
    {
        var ph = shape.Element(P + "nvSpPr")?.Element(P + "nvPr")
                      ?.Element(P + "ph")
                 ?? shape.Element(P + "nvPicPr")?.Element(P + "nvPr")
                      ?.Element(P + "ph")
                 ?? shape.Element(P + "nvGraphicFramePr")?.Element(P + "nvPr")
                      ?.Element(P + "ph");
        return ((string?)ph?.Attribute("type") ?? "body",
                (string?)ph?.Attribute("idx"));
    }

    private static bool IsPlaceholder(XElement shape) =>
        shape.Descendants(P + "ph").Any() &&
        (shape.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph") != null ||
         shape.Element(P + "nvPicPr")?.Element(P + "nvPr")?.Element(P + "ph") != null ||
         shape.Element(P + "nvGraphicFramePr")?.Element(P + "nvPr")?.Element(P + "ph") != null);

    /// <summary>Layout/master placeholder a slide placeholder inherits
    /// geometry and text style from (same idx first, then same type).</summary>
    private static XElement? InheritedPlaceholder(
        SlideContext ctx, XElement shape)
    {
        var (type, idx) = PlaceholderKey(shape);
        foreach (var list in new[] { ctx.LayoutPlaceholders, ctx.MasterPlaceholders })
        {
            var exact = list.FirstOrDefault(sp =>
            {
                var k = PlaceholderKey(sp);
                return k.Idx == idx && (idx != null || k.Type == type);
            });
            if (exact != null) return exact;
            var byType = list.FirstOrDefault(sp => PlaceholderKey(sp).Type == type);
            if (byType != null) return byType;
            // Title variants inherit from each other in PowerPoint.
            if (type is "title" or "ctrTitle")
            {
                var t = list.FirstOrDefault(sp =>
                    PlaceholderKey(sp).Type is "title" or "ctrTitle");
                if (t != null) return t;
            }
        }
        return null;
    }

    /// <summary>Solid colour from a fill element (a:solidFill, or the
    /// first stop of a:gradFill as an approximation).</summary>
    private static XColor? FillColor(XElement? parent, SlideContext? ctx = null,
                                     XColor? phColor = null)
    {
        if (parent == null) return null;
        var solid = parent.Element(A + "solidFill");
        if (solid != null) return ColorOf(solid, ctx, phColor);
        var grad = parent.Element(A + "gradFill");
        var stops = grad?.Element(A + "gsLst")?.Elements(A + "gs").ToList();
        if (stops is { Count: > 0 })
            return ColorOf(stops.OrderBy(
                g => Num(g.Attribute("pos")) ?? 0).First(), ctx, phColor);
        var patt = parent.Element(A + "pattFill");
        if (patt != null)
            return ColorOf(patt.Element(A + "fgClr"), ctx, phColor)
                   ?? ColorOf(patt.Element(A + "bgClr"), ctx, phColor);
        return null;
    }

    private static XColor? ColorOf(XElement? holder, SlideContext? ctx = null,
                                   XColor? phColor = null)
    {
        if (holder == null) return null;
        (byte R, byte G, byte B)? rgb = null;
        XElement? colorEl = null;
        var srgb = holder.Element(A + "srgbClr");
        var sys = holder.Element(A + "sysClr");
        var scheme = holder.Element(A + "schemeClr");
        if (srgb != null && PptxLogic.TryParseSrgb(
                (string?)srgb.Attribute("val"), out var sRgb))
        { rgb = sRgb; colorEl = srgb; }
        else if (sys != null && PptxLogic.TryParseSrgb(
                (string?)sys.Attribute("lastClr"), out var yRgb))
        { rgb = yRgb; colorEl = sys; }
        else if (scheme != null && ctx != null)
        {
            string name = (string?)scheme.Attribute("val") ?? "";
            if (name == "phClr" && phColor is XColor pc) return pc;
            if (ctx.ClrMap.TryGetValue(name, out string? mapped)) name = mapped;
            if (ctx.Theme.Colors.TryGetValue(name, out var tRgb))
            { rgb = tRgb; colorEl = scheme; }
        }
        if (rgb == null || colorEl == null) return null;
        double r = rgb.Value.R, g = rgb.Value.G, b = rgb.Value.B;
        // DrawingML colour transforms, in document order.
        foreach (var t in colorEl.Elements())
        {
            double v = (Num(t.Attribute("val")) ?? 100000) / 100000.0;
            switch (t.Name.LocalName)
            {
                case "tint": r += (255 - r) * v; g += (255 - g) * v; b += (255 - b) * v; break;
                case "shade": r *= v; g *= v; b *= v; break;
                case "lumMod":
                case "lumOff":
                {
                    // Approximate in RGB around luminance.
                    double lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                    double target = t.Name.LocalName == "lumMod"
                        ? lum * v : lum + 255 * v;
                    double delta = target - lum;
                    r += delta; g += delta; b += delta;
                    break;
                }
            }
        }
        byte alpha = PptxLogic.AlphaToByte(
            Num(colorEl.Element(A + "alpha")?.Attribute("val")));
        return XColor.FromArgb(alpha,
            (byte)Math.Clamp(Math.Round(r), 0, 255),
            (byte)Math.Clamp(Math.Round(g), 0, 255),
            (byte)Math.Clamp(Math.Round(b), 0, 255));
    }

    /// <summary>Shape rectangle (points, local coordinates) + rotation
    /// in degrees from an a:xfrm. Null when off/ext are missing — such a
    /// shape inherits its geometry from the layout, which we do not
    /// resolve, so the caller skips it.</summary>
    private static (PptxLogic.PptxRect Rect, double RotationDeg,
                    bool FlipH, bool FlipV)? Xfrm(XElement? xfrm)
    {
        if (xfrm == null) return null;
        var off = xfrm.Element(A + "off");
        var ext = xfrm.Element(A + "ext");
        double? x = Num(off?.Attribute("x")), y = Num(off?.Attribute("y"));
        double? cx = Num(ext?.Attribute("cx")), cy = Num(ext?.Attribute("cy"));
        if (x == null || y == null || cx == null || cy == null) return null;
        double rot = (Num(xfrm.Attribute("rot")) ?? 0) / 60000.0;
        return (new PptxLogic.PptxRect(
                    PptxLogic.EmuToPt(x.Value), PptxLogic.EmuToPt(y.Value),
                    PptxLogic.EmuToPt(cx.Value), PptxLogic.EmuToPt(cy.Value)),
                rot, Flag(xfrm.Attribute("flipH")), Flag(xfrm.Attribute("flipV")));
    }

    /// <summary>Shape xfrm merged over the inherited placeholder
    /// xfrm piece by piece (off / ext / rot / flip). A slide
    /// placeholder often carries only off (moved) or only ext
    /// (resized); taking either xfrm whole returned null and
    /// the shape vanished.</summary>
    private static (PptxLogic.PptxRect Rect, double RotationDeg,
                    bool FlipH, bool FlipV)? XfrmMerged(
        XElement? xfrm, XElement? inheritedXfrm)
    {
        if (Xfrm(xfrm) is { } own) return own;
        if (xfrm == null) return Xfrm(inheritedXfrm);
        var merged = new XElement(A + "xfrm",
            xfrm.Attributes(),
            xfrm.Element(A + "off") ?? inheritedXfrm?.Element(A + "off"),
            xfrm.Element(A + "ext") ?? inheritedXfrm?.Element(A + "ext"));
        if (merged.Attribute("rot") == null &&
            inheritedXfrm?.Attribute("rot") != null)
            merged.SetAttributeValue("rot",
                inheritedXfrm.Attribute("rot")!.Value);
        foreach (string flip in new[] { "flipH", "flipV" })
            if (merged.Attribute(flip) == null &&
                inheritedXfrm?.Attribute(flip) != null)
                merged.SetAttributeValue(flip,
                    inheritedXfrm.Attribute(flip)!.Value);
        return Xfrm(merged);
    }

    // ── Per-deck renderer (holds the font cache) ─────────────────────

    private sealed class SlideRenderer
    {
        private readonly Dictionary<string, ZipArchiveEntry> _parts;
        private readonly bool _weakPc;
        private readonly Dictionary<(string Family, double Size, bool Bold, bool Italic), XFont>
            _fonts = new();
        private readonly Dictionary<string, SlideContext> _contexts = new();
        // Import-speed caches: layout/master/theme XML, rels and
        // media were re-read/re-parsed for EVERY slide (53-slide
        // deck = 53x the same master/theme/layout parse), and a
        // repeated background image was re-decoded/re-encoded
        // per slide. One parse/decode per part per conversion.
        private readonly Dictionary<string, XDocument?> _xmlCache = new();
        private readonly Dictionary<string, Dictionary<string, string>>
            _relsCache = new();
        private readonly Dictionary<string,
            Dictionary<string, (string Part, string Type)>>
            _relsTypedCache = new();
        private readonly Dictionary<string, byte[]?> _mediaCache = new();
        private readonly Dictionary<(int Ref, int Length, int Width),
            byte[]?> _preparedCache = new();
        private readonly Dictionary<string, SlideContext>
            _layoutContexts = new();

        private XDocument? Xml(string part)
        {
            if (!_xmlCache.TryGetValue(part, out var doc))
                _xmlCache[part] = doc = ReadXml(_parts, part);
            return doc;
        }
        private Dictionary<string, string> Rels(string part)
        {
            if (!_relsCache.TryGetValue(part, out var rels))
                _relsCache[part] = rels = Relationships(_parts, part);
            return rels;
        }
        private string? RelatedCached(string owner, string suffix)
        {
            if (!_relsTypedCache.TryGetValue(owner, out var rels))
                _relsTypedCache[owner] = rels =
                    RelationshipsTyped(_parts, owner);
            foreach (var (_, (part, type)) in rels)
                if (type.EndsWith(suffix,
                        StringComparison.OrdinalIgnoreCase))
                    return part;
            return null;
        }
        private byte[]? Media(string part)
        {
            if (!_mediaCache.TryGetValue(part, out var bytes))
                _mediaCache[part] = bytes =
                    ReadPart(_parts, part, MaxEntryUncompressed);
            return bytes;
        }
        private SlideContext _ctx = new();
        // Animation final state for the slide tree being drawn.
        // Master/layout trees never apply it: timing targets slide
        // shape ids, and master shapes may reuse the same ids.
        // Keyed by (id, occurrence) for duplicate-id decks; the
        // occurrence counter advances in draw order, which is the
        // same walk Resolve seeded with.
        private Dictionary<(int Id, int Occurrence),
                           PptxAnimationLogic.ShapeFinalState>
            _animShapes = new();
        private readonly Dictionary<int, int> _occurrences = new();
        private bool _inSlideTree;
        private bool _ignoreHidden;
        private double _slideWidthPt, _slideHeightPt;
        private PptxSlideDiagnostics _diag = new();

        /// <summary>Diagnostics of the slide being / last drawn,
        /// so a mid-slide failure still reports its shape counts.</summary>
        public PptxSlideDiagnostics? LastDiagnostics { get; private set; }

        public SlideRenderer(Dictionary<string, ZipArchiveEntry> parts, bool weakPc)
        {
            _parts = parts;
            _weakPc = weakPc;
        }

        private SlideContext ContextFor(string slidePath)
        {
            if (_contexts.TryGetValue(slidePath, out var cached)) return cached;
            string? layoutPath =
                RelatedCached(slidePath, "/slideLayout");
            if (layoutPath != null
                && _layoutContexts.TryGetValue(layoutPath, out var shared))
            {
                _contexts[slidePath] = shared;
                return shared;
            }
            var ctx = new SlideContext();
            ctx.LayoutPath = layoutPath;
            if (ctx.LayoutPath != null)
            {
                ctx.LayoutDoc = Xml(ctx.LayoutPath);
                ctx.MasterPath = RelatedCached(ctx.LayoutPath, "/slideMaster");
            }
            ctx.MasterPath ??= RelatedCached("ppt/presentation.xml", "/slideMaster")
                ?? _parts.Keys.FirstOrDefault(k =>
                    k.StartsWith("ppt/slideMasters/", StringComparison.OrdinalIgnoreCase)
                    && k.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
            if (ctx.MasterPath != null)
            {
                ctx.MasterDoc = Xml(ctx.MasterPath);
                var clrMap = ctx.MasterDoc?.Root?.Element(P + "clrMap");
                if (clrMap != null)
                    foreach (var attr in clrMap.Attributes())
                        ctx.ClrMap[attr.Name.LocalName] = attr.Value;
                ctx.TxStyles = ctx.MasterDoc?.Root?.Element(P + "txStyles");
                string? themePath = RelatedCached(ctx.MasterPath, "/theme")
                    ?? _parts.Keys.FirstOrDefault(k =>
                        k.StartsWith("ppt/theme/", StringComparison.OrdinalIgnoreCase)
                        && k.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
                if (themePath != null)
                    ctx.Theme = ParseTheme(Xml(themePath));
            }
            ctx.LayoutPlaceholders = PlaceholdersOf(ctx.LayoutDoc);
            ctx.MasterPlaceholders = PlaceholdersOf(ctx.MasterDoc);
            _contexts[slidePath] = ctx;
            if (ctx.LayoutPath != null)
                _layoutContexts[ctx.LayoutPath] = ctx;
            return ctx;
        }

        /// <summary>Draw one slide; returns its diagnostics
        /// (shape counts, animation count, guard flags).
        /// <paramref name="applyAnimation"/> false draws the
        /// authored state (animation disabled) — the retry path
        /// for a blank/failed first attempt. A Resolve failure
        /// likewise falls back to authored state here, before
        /// anything is painted, instead of losing the slide.</summary>
        public PptxSlideDiagnostics RenderSlide(
            XGraphics gfx, string slidePath, int index,
            double slideWidthPt, double slideHeightPt,
            bool applyAnimation, bool ignoreHidden = false)
        {
            _ignoreHidden = ignoreHidden;
            _diag = new PptxSlideDiagnostics
            {
                Index = index,
                PartPath = slidePath,
                AnimationDisabled = !applyAnimation
            };
            LastDiagnostics = _diag;
            _slideWidthPt = slideWidthPt;
            _slideHeightPt = slideHeightPt;
            var doc = Xml(slidePath);
            var root = doc?.Root;
            if (root == null)
            {
                _diag.Failed = true;
                _diag.Error = "slide part missing or corrupt";
                return _diag;
            }
            _ctx = ContextFor(slidePath);

            PptxAnimationLogic.SlideAnimationResult anim;
            if (applyAnimation)
            {
                try
                {
                    anim = PptxAnimationLogic.Resolve(
                        root, slideWidthPt, slideHeightPt);
                }
                catch (Exception ex)
                {
                    // Never let animation resolution white a slide:
                    // authored state is always drawable.
                    anim = PptxAnimationLogic.ResolveAuthoredOnly(
                        root, slideWidthPt, slideHeightPt);
                    _diag.AnimationDisabled = true;
                    _diag.Error =
                        "animation resolve failed (" +
                        ex.GetType().Name + ": " + ex.Message +
                        "); authored state used";
                }
            }
            else
            {
                anim = PptxAnimationLogic.ResolveAuthoredOnly(
                    root, slideWidthPt, slideHeightPt);
            }
            _animShapes = anim.Shapes;
            _occurrences.Clear();
            _diag.Animations = anim.EffectCount;
            _diag.DuplicateShapeIds = anim.DuplicateShapeIds;
            _diag.ProtectedBackgrounds = anim.ProtectedBackgrounds;

            if (_ignoreHidden)
                gfx.DrawRectangle(XBrushes.White, 0, 0,
                                  slideWidthPt, slideHeightPt);
            DrawBackground(gfx, root, slidePath, slideWidthPt, slideHeightPt);

            bool showMaster = !string.Equals(
                (string?)root.Attribute("showMasterSp"), "0",
                StringComparison.OrdinalIgnoreCase);
            bool layoutShowMaster = !string.Equals(
                (string?)_ctx.LayoutDoc?.Root?.Attribute("showMasterSp"), "0",
                StringComparison.OrdinalIgnoreCase);
            if (showMaster && layoutShowMaster && _ctx.MasterDoc != null
                && _ctx.MasterPath != null)
                DrawShapeTree(gfx, _ctx.MasterDoc, _ctx.MasterPath,
                              skipPlaceholders: true, isSlideTree: false);
            if (showMaster && _ctx.LayoutDoc != null && _ctx.LayoutPath != null)
                DrawShapeTree(gfx, _ctx.LayoutDoc, _ctx.LayoutPath,
                              skipPlaceholders: true, isSlideTree: false);
            DrawShapeTree(gfx, doc!, slidePath, skipPlaceholders: false,
                          isSlideTree: true);
            return _diag;
        }

        private void DrawShapeTree(XGraphics gfx, XDocument doc, string partPath,
                                   bool skipPlaceholders, bool isSlideTree)
        {
            _inSlideTree = isSlideTree;
            var spTree = doc.Root?.Element(P + "cSld")?.Element(P + "spTree");
            if (spTree == null) return;
            var rels = Rels(partPath);
            foreach (var shape in spTree.Elements())
            {
                if (skipPlaceholders && IsPlaceholder(shape)) continue;
                // Master/layout date/footer/number placeholders are
                // handled by the slide's own placeholders; skip prompts.
                try
                {
                    DrawShape(gfx, shape, rels, PptxLogic.PptxTransform.Identity);
                }
                catch
                {
                    // Skip the broken shape (counted in DrawShape),
                    // keep the rest of the slide.
                }
            }
        }

        private void DrawBackground(XGraphics gfx, XElement slideRoot,
                                    string slidePath, double w, double h)
        {
            // Slide bg wins, then layout, then master (PowerPoint order).
            foreach (var (doc, path) in new[]
                     {
                         ((XDocument?)null, (string?)slidePath),
                         (_ctx.LayoutDoc, _ctx.LayoutPath),
                         (_ctx.MasterDoc, _ctx.MasterPath)
                     })
            {
                XElement? bg = doc == null
                    ? slideRoot.Element(P + "cSld")?.Element(P + "bg")
                    : doc.Root?.Element(P + "cSld")?.Element(P + "bg");
                if (bg == null) continue;
                string owner = path ?? "";
                var rels = owner.Length > 0
                    ? Rels(owner)
                    : new Dictionary<string, string>();
                if (DrawFillRect(gfx, bg, rels, new PptxLogic.PptxRect(0, 0, w, h)))
                    return;
            }
        }

        /// <summary>Draw a fill (bgPr / bgRef / spPr style) into a rect.
        /// Returns true when something was painted.</summary>
        private bool DrawFillRect(XGraphics gfx, XElement bg,
                                  Dictionary<string, string> rels,
                                  PptxLogic.PptxRect rect)
        {
            var bgPr = bg.Element(P + "bgPr");
            var bgRef = bg.Element(P + "bgRef");
            XElement? fillHolder = bgPr;
            XColor? phColor = bgRef == null ? null : ColorOf(bgRef, _ctx);
            if (bgPr == null && bgRef != null)
            {
                int idx = (int)(Num(bgRef.Attribute("idx")) ?? 0);
                if (idx >= 1 && idx <= _ctx.Theme.BgFillStyles.Count)
                {
                    // Theme style element IS the fill element; wrap it.
                    var style = _ctx.Theme.BgFillStyles[idx - 1];
                    fillHolder = new XElement(A + "wrap", style);
                    if (style.Name.LocalName == "solidFill")
                        fillHolder = new XElement(A + "wrap",
                            new XElement(A + "solidFill", style.Elements()));
                }
            }
            if (fillHolder == null) return false;
            // Picture background.
            var blip = fillHolder.Descendants(A + "blip").FirstOrDefault();
            string? embed = (string?)blip?.Attribute(R + "embed");
            if (embed != null && rels.TryGetValue(embed, out string? media))
            {
                byte[]? bytes = Media(media);
                if (bytes is { Length: > 0 } && DrawImageBytes(gfx, bytes, rect))
                    return true;
            }
            if (FillColor(fillHolder, _ctx, phColor) is XColor color)
            {
                gfx.DrawRectangle(new XSolidBrush(color),
                                  rect.X, rect.Y, rect.Width, rect.Height);
                return true;
            }
            return false;
        }

        /// <summary>Draw image bytes into rect, honouring an
        /// a:srcRect crop (fractions trimmed per side) and
        /// flipH/flipV. Crop: the full image is scaled so the
        /// surviving region fills rect, clipped to rect —
        /// ignoring srcRect stretched the whole picture into
        /// the frame (misaligned/distorted designs).</summary>
        private bool DrawImageBytes(XGraphics gfx, byte[] bytes,
                                    PptxLogic.PptxRect rect,
                                    (double L, double T, double R, double B)?
                                        crop = null,
                                    bool flipH = false, bool flipV = false)
        {
            var dest = crop is { } c
                ? PptxLogic.CroppedImageDest(rect, c.L, c.T, c.R, c.B)
                : rect;
            if (IsOversizedImage(bytes)) return false;
            bytes = PrepareImage(bytes, dest.Width) ?? bytes;
            bool Draw(byte[] data)
            {
                using var image = XImage.FromStream(
                    () => new MemoryStream(data));
                var state = gfx.Save();
                try
                {
                    if (crop != null)
                        gfx.IntersectClip(new XRect(
                            rect.X, rect.Y, rect.Width, rect.Height));
                    if (flipH || flipV)
                    {
                        double cx = rect.X + rect.Width / 2;
                        double cy = rect.Y + rect.Height / 2;
                        gfx.TranslateTransform(cx, cy);
                        gfx.ScaleTransform(flipH ? -1 : 1,
                                           flipV ? -1 : 1);
                        gfx.TranslateTransform(-cx, -cy);
                    }
                    gfx.DrawImage(image, dest.X, dest.Y,
                                  dest.Width, dest.Height);
                }
                finally { gfx.Restore(state); }
                return true;
            }
            try { return Draw(bytes); }
            catch
            {
                byte[]? png = ReencodeImage(bytes, dest.Width);
                if (png == null) return false;
                try { return Draw(png); }
                catch { return false; }
            }
        }

        /// <summary>A few-KB file can declare a huge pixel size and
        /// need gigabytes to decode; the zip byte caps do not
        /// catch that.</summary>
        private static bool IsOversizedImage(byte[] bytes)
        {
            const long MaxPixels = 100_000_000;
            if (!TryImageSize(bytes, out int w, out int h))
            {
                using var codec = SKCodec.Create(new MemoryStream(bytes));
                if (codec == null) return false;
                w = codec.Info.Width;
                h = codec.Info.Height;
            }
            return (long)w * h > MaxPixels;
        }

        /// <summary>a:srcRect crop fractions (XML units are
        /// 1000ths of a percent: 100000 = 100%), or null when
        /// absent/all-zero.</summary>
        private static (double L, double T, double R, double B)?
            SrcRectCrop(XElement? blipFill)
        {
            var src = blipFill?.Element(A + "srcRect");
            if (src == null) return null;
            double F(string name) =>
                Math.Clamp((Num(src.Attribute(name)) ?? 0) / 100000.0,
                           0, 0.99);
            var crop = (F("l"), F("t"), F("r"), F("b"));
            return crop is (0, 0, 0, 0) ? null : crop;
        }

        private void DrawShape(XGraphics gfx, XElement shape,
                               Dictionary<string, string> rels,
                               PptxLogic.PptxTransform transform)
        {
            if (shape.Name.LocalName == "AlternateContent")
            {
                // SmartArt/diagram fallback carries plain shapes;
                // the wrapper itself is not counted, its fallback
                // children are (matching Resolve's seeding walk).
                // Some generators emit only the Choice branch
                // (plain shapes inside): draw those rather than
                // dropping the block entirely.
                var branch = shape.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "Fallback")
                    ?? shape.Elements()
                        .FirstOrDefault(e => e.Name.LocalName == "Choice");
                if (branch != null)
                    foreach (var child in branch.Elements())
                        DrawShape(gfx, child, rels, transform);
                return;
            }

            // Non-shape children (nvGrpSpPr and friends) draw
            // nothing and must not count as drawn content.
            if (!PptxAnimationLogic.IsShapeElement(shape)) return;

            // Leaf shapes are counted; a group is only counted
            // when hidden (as one hidden unit), so a visible group
            // whose children are all hidden still reads as blank.
            bool isGroup = shape.Name.LocalName == "grpSp";
            if (_inSlideTree && !isGroup) _diag.ShapesTotal++;
            try
            {
                // Animation/authored state (slide tree only): exited
                // or authored-hidden shapes are not drawn; a motion
                // path shifts the shape — for a group the shift
                // rides the transform into its children.
                // Master/layout shapes only honour authored-hidden,
                // and even then never for a ≥90% background shape.
                PptxAnimationLogic.ShapeFinalState? animState = null;
                bool hidden = false;
                if (_inSlideTree
                    && PptxAnimationLogic.ShapeId(shape) is int shapeId)
                {
                    int occurrence = _occurrences.TryGetValue(
                        shapeId, out int n) ? n : 0;
                    _occurrences[shapeId] = occurrence + 1;
                    if (_animShapes.TryGetValue(
                            (shapeId, occurrence), out animState))
                    {
                        if (!animState.Visible) hidden = true;
                        else if (animState.OffsetXPt != 0
                                 || animState.OffsetYPt != 0)
                            transform = new PptxLogic.PptxTransform(
                                transform.Sx, transform.Sy,
                                transform.Tx + animState.OffsetXPt,
                                transform.Ty + animState.OffsetYPt);
                    }
                    else if (PptxAnimationLogic.AuthoredHidden(shape)
                             && !PptxAnimationLogic.IsProtectedBackground(
                                    shape, _slideWidthPt, _slideHeightPt))
                        hidden = true;
                }
                else if (PptxAnimationLogic.AuthoredHidden(shape))
                {
                    if (PptxAnimationLogic.IsProtectedBackground(
                            shape, _slideWidthPt, _slideHeightPt))
                        _diag.ProtectedBackgrounds++;
                    else hidden = true;
                }
                if (hidden && !_ignoreHidden)
                {
                    if (_inSlideTree)
                    {
                        if (isGroup) _diag.ShapesTotal++;
                        _diag.ShapesHidden++;
                        ConsumeDescendantOccurrences(shape);
                    }
                    return;
                }

                bool drawn = shape.Name.LocalName switch
                {
                    "grpSp" => DrawGroupCounted(gfx, shape, rels, transform),
                    "pic" => DrawPicture(gfx, shape, rels, transform),
                    "sp" or "cxnSp" => DrawAutoshape(
                        gfx, shape, rels, transform,
                        !_ignoreHidden && animState is { HiddenParagraphs.Count: > 0 }
                            ? animState.HiddenParagraphs : null),
                    "graphicFrame" => DrawGraphicFrame(
                        gfx, shape, rels, transform),
                    _ => true
                };
                if (!isGroup)
                {
                    if (drawn)
                    {
                        if (_inSlideTree) _diag.ShapesDrawn++;
                        else _diag.MasterShapesDrawn++;
                    }
                    else if (_inSlideTree)
                    {
                        // Silent no-geometry return: counted
                        // drawn before, so a vanished shape was
                        // invisible in the log. Count it failed
                        // with the reason instead.
                        _diag.ShapesFailed++;
                        string reason = shape.Name.LocalName +
                            ": no usable geometry (xfrm missing/" +
                            "degenerate, nothing painted)";
                        if (_diag.FailedReasons.Count < 5 &&
                            !_diag.FailedReasons.Contains(reason))
                            _diag.FailedReasons.Add(reason);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_inSlideTree && !isGroup)
                {
                    _diag.ShapesFailed++;
                    string reason = shape.Name.LocalName + ": " +
                        ex.GetType().Name + ": " + ex.Message;
                    if (_diag.FailedReasons.Count < 5 &&
                        !_diag.FailedReasons.Contains(reason))
                        _diag.FailedReasons.Add(reason);
                }
                throw;
            }
        }

        /// <summary>A hidden group/frame is not recursed into, but
        /// its descendant shapes still consumed duplicate-id
        /// occurrences when Resolve seeded them — advance the
        /// counter past them so later duplicates stay aligned.</summary>
        private void ConsumeDescendantOccurrences(XElement shape)
        {
            if (shape.Name.LocalName != "grpSp") return;
            PptxAnimationLogic.WalkShapes(shape, child =>
            {
                if (PptxAnimationLogic.ShapeId(child) is int id)
                    _occurrences[id] = _occurrences.TryGetValue(
                        id, out int n) ? n + 1 : 1;
            });
        }

        private bool DrawGraphicFrame(XGraphics gfx, XElement frame,
                                      Dictionary<string, string> rels,
                                      PptxLogic.PptxTransform transform)
        {
            var xfrmEl = frame.Element(P + "xfrm");
            if (Xfrm(xfrmEl) is not { } xf) return false;
            var rect = transform.MapRect(xf.Rect);
            var tbl = frame.Descendants(A + "tbl").FirstOrDefault();
            if (tbl != null)
            {
                // Table rotation was ignored (placeholder box
                // honoured it); cell text scales with the frame.
                bool ok = false;
                WithRotation(gfx, rect, xf.RotationDeg, () =>
                    ok = DrawTable(gfx, tbl, rect,
                                   Math.Abs(transform.Sx),
                                   Math.Abs(transform.Sy)));
                return ok;
            }
            // Chart / SmartArt without fallback: visible placeholder so
            // the slide does not silently lose the content block.
            string name = (string?)frame.Element(P + "nvGraphicFramePr")
                ?.Element(P + "cNvPr")?.Attribute("name") ?? "Content";
            WithRotation(gfx, rect, xf.RotationDeg, () =>
            {
                gfx.DrawRectangle(
                    new XPen(XColor.FromArgb(255, 0x8A, 0x8A, 0x8A), 1),
                    new XSolidBrush(XColor.FromArgb(255, 0xF2, 0xF2, 0xF2)),
                    rect.X, rect.Y, rect.Width, rect.Height);
                var style = new RunStyle(14, false, false, XColors.Black, "Arial");
                gfx.DrawString(name, Font(style), XBrushes.Black,
                               rect.X + rect.Width / 2, rect.Y + rect.Height / 2,
                               XStringFormats.Center);
            });
            return true;
        }

        private bool DrawTable(XGraphics gfx, XElement tbl,
                               PptxLogic.PptxRect rect,
                               double scaleX = 1, double scaleY = 1)
        {
            var cols = tbl.Element(A + "tblGrid")?.Elements(A + "gridCol")
                .Select(c => PptxLogic.EmuToPt(Num(c.Attribute("w")) ?? 0))
                .ToList() ?? new();
            var rows = tbl.Elements(A + "tr").ToList();
            if (cols.Count == 0 || rows.Count == 0) return false;
            double totalW = cols.Sum(), totalH = rows.Sum(
                r => PptxLogic.EmuToPt(Num(r.Attribute("h")) ?? 0));
            if (totalW <= 0 || totalH <= 0) return false;
            var rowHeights = rows.Select(r =>
                PptxLogic.EmuToPt(Num(r.Attribute("h")) ?? 0)
                / totalH * rect.Height).ToList();
            double y = rect.Y;
            for (int ri = 0; ri < rows.Count; ri++)
            {
                double rowH = rowHeights[ri];
                double x = rect.X;
                int ci = 0;
                foreach (var cell in rows[ri].Elements(A + "tc"))
                {
                    if (ci >= cols.Count) break;
                    // Merged cells: gridSpan/rowSpan size the
                    // master cell; hMerge/vMerge cells are
                    // covered by it and must not paint or
                    // consume a fresh column slot beyond their
                    // own (ignoring this shifted every cell
                    // after a merge).
                    int gridSpan = Math.Max(1,
                        (int)(Num(cell.Attribute("gridSpan")) ?? 1));
                    int rowSpan = Math.Max(1,
                        (int)(Num(cell.Attribute("rowSpan")) ?? 1));
                    // hMerge placeholder: the master cell's
                    // gridSpan already advanced x/ci past it.
                    if (Flag(cell.Attribute("hMerge"))) continue;
                    // vMerge placeholder occupies its column in
                    // this row (master was in a row above):
                    // advance past it, paint nothing.
                    if (Flag(cell.Attribute("vMerge")))
                    {
                        x += cols.Skip(ci).Take(gridSpan).Sum()
                             / totalW * rect.Width;
                        ci += gridSpan;
                        continue;
                    }
                    double colW = cols.Skip(ci).Take(gridSpan).Sum()
                                  / totalW * rect.Width;
                    {

                        double cellH = rowHeights.Skip(ri)
                            .Take(rowSpan).Sum();
                        var cellRect = new PptxLogic.PptxRect(
                            x, y, colW, cellH);
                        var tcPr = cell.Element(A + "tcPr");
                        if (FillColor(tcPr, _ctx) is XColor fill)
                            gfx.DrawRectangle(new XSolidBrush(fill),
                                cellRect.X, cellRect.Y,
                                cellRect.Width, cellRect.Height);
                        gfx.DrawRectangle(new XPen(XColors.Gray, 0.5),
                            cellRect.X, cellRect.Y,
                            cellRect.Width, cellRect.Height);
                        var txBody = cell.Element(A + "txBody");
                        if (txBody != null)
                            DrawText(gfx, txBody, cellRect, scaleY,
                                     null, scaleX: scaleX);
                    }
                    x += colW;
                    ci += gridSpan;
                }
                y += rowH;
            }
            return true;
        }

        private bool DrawGroupCounted(XGraphics gfx, XElement group,
                                      Dictionary<string, string> rels,
                                      PptxLogic.PptxTransform transform)
        {
            DrawGroup(gfx, group, rels, transform);
            return true; // children count themselves
        }

        private void DrawGroup(XGraphics gfx, XElement group,
                               Dictionary<string, string> rels,
                               PptxLogic.PptxTransform transform)
        {
            var xfrm = group.Element(P + "grpSpPr")?.Element(A + "xfrm");
            var child = transform;
            double rotation = 0;
            var groupRect = new PptxLogic.PptxRect(0, 0, 0, 0);
            if (Xfrm(xfrm) is { } g)
            {
                var chOff = xfrm!.Element(A + "chOff");
                var chExt = xfrm.Element(A + "chExt");
                var chRect = new PptxLogic.PptxRect(
                    PptxLogic.EmuToPt(Num(chOff?.Attribute("x")) ?? 0),
                    PptxLogic.EmuToPt(Num(chOff?.Attribute("y")) ?? 0),
                    PptxLogic.EmuToPt(Num(chExt?.Attribute("cx")) ?? 0),
                    PptxLogic.EmuToPt(Num(chExt?.Attribute("cy")) ?? 0));
                child = transform.ComposeGroup(g.Rect, chRect,
                                               g.FlipH, g.FlipV);
                rotation = g.RotationDeg;
                groupRect = transform.MapRect(g.Rect);
            }
            // With no usable group xfrm we still recurse, ignoring the
            // transform, rather than dropping the whole group.
            // Group rotation rotates the whole child layout
            // around the group centre (it was ignored, so
            // rotated groups rendered unrotated/misaligned).
            WithRotation(gfx, groupRect, rotation, () =>
            {
                foreach (var shape in group.Elements())
                {
                    if (shape.Name.LocalName == "grpSpPr") continue;
                    try { DrawShape(gfx, shape, rels, child); }
                    catch { /* skip broken child */ }
                }
            });
        }

        private bool DrawPicture(XGraphics gfx, XElement pic,
                                 Dictionary<string, string> rels,
                                 PptxLogic.PptxTransform transform)
        {
            var spPr = pic.Element(P + "spPr");
            var xfOpt = XfrmMerged(spPr?.Element(A + "xfrm"),
                IsPlaceholder(pic)
                    ? InheritedPlaceholder(_ctx, pic)
                        ?.Element(P + "spPr")?.Element(A + "xfrm")
                    : null);
            if (xfOpt is not { } xf) return false;
            var rect = transform.MapRect(xf.Rect);
            if (rect.Width <= 0 || rect.Height <= 0) return false;

            bool isVideo = pic.Descendants().Any(e =>
                e.Name.LocalName is "videoFile" or "audioFile")
                || PlaceholderKey(pic).Type == "media";
            var blipFill = pic.Element(P + "blipFill");
            string? embed = (string?)blipFill?.Element(A + "blip")
                ?.Attribute(R + "embed");
            byte[]? bytes = null;
            if (embed != null && rels.TryGetValue(embed, out string? mediaPart))
                bytes = Media(mediaPart);

            WithRotation(gfx, rect, xf.RotationDeg, () =>
            {
                bool drawn = bytes is { Length: > 0 }
                             && DrawImageBytes(gfx, bytes, rect,
                                               SrcRectCrop(blipFill),
                                               xf.FlipH, xf.FlipV);
                if (!drawn)
                {
                    // Video/media with no poster frame in the deck (or an
                    // undecodable poster): show a clear media block
                    // instead of invisible white.
                    gfx.DrawRectangle(
                        new XSolidBrush(XColor.FromArgb(255, 0x1F, 0x1F, 0x1F)),
                        rect.X, rect.Y, rect.Width, rect.Height);
                    if (isVideo) DrawPlayBadge(gfx, rect);
                    return;
                }
                if (isVideo) DrawPlayBadge(gfx, rect);
            });
            return true;
        }

        private static void DrawPlayBadge(XGraphics gfx, PptxLogic.PptxRect rect)
        {
            double d = Math.Min(rect.Width, rect.Height) * 0.28;
            if (d < 12) return;
            double cx = rect.X + rect.Width / 2, cy = rect.Y + rect.Height / 2;
            gfx.DrawEllipse(
                new XSolidBrush(XColor.FromArgb(160, 0, 0, 0)),
                cx - d / 2, cy - d / 2, d, d);
            var tri = new[]
            {
                new XPoint(cx - d * 0.16, cy - d * 0.24),
                new XPoint(cx - d * 0.16, cy + d * 0.24),
                new XPoint(cx + d * 0.26, cy)
            };
            gfx.DrawPolygon(new XSolidBrush(XColors.White), tri, XFillMode.Winding);
        }

        private bool DrawAutoshape(XGraphics gfx, XElement shape,
                                   Dictionary<string, string> rels,
                                   PptxLogic.PptxTransform transform,
                                   IReadOnlySet<int>? hiddenParagraphs = null)
        {
            var spPr = shape.Element(P + "spPr");
            XElement? inherited = IsPlaceholder(shape)
                ? InheritedPlaceholder(_ctx, shape) : null;
            var xfOpt = XfrmMerged(spPr?.Element(A + "xfrm"),
                                   inherited?.Element(P + "spPr")
                                       ?.Element(A + "xfrm"));
            if (xfOpt is not { } xf) return false;
            var rect = transform.MapRect(xf.Rect);

            string preset = (string?)spPr?
                .Element(A + "prstGeom")?.Attribute("prst")
                ?? (string?)inherited?.Element(P + "spPr")
                    ?.Element(A + "prstGeom")?.Attribute("prst") ?? "";
            bool isTextBox = Flag(shape.Element(P + "nvSpPr")
                ?.Element(P + "cNvSpPr")?.Attribute("txBox"));
            bool isPlaceholder = inherited != null || IsPlaceholder(shape);

            // p:style references theme fill/line styles with a scheme
            // colour (phClr) — the usual source of coloured shapes and
            // of white-on-white text when ignored.
            var styleEl = shape.Element(P + "style")
                          ?? inherited?.Element(P + "style");
            XColor? styleFill = null, styleLine = null;
            var fillRef = styleEl?.Element(A + "fillRef");
            if (fillRef != null)
            {
                int idx = (int)(Num(fillRef.Attribute("idx")) ?? 0);
                XColor? ph = ColorOf(fillRef, _ctx);
                if (idx >= 1 && idx <= _ctx.Theme.FillStyles.Count)
                {
                    var st = _ctx.Theme.FillStyles[idx - 1];
                    styleFill = FillColor(
                        new XElement(A + "wrap", st), _ctx, ph);
                }
                styleFill ??= idx > 0 ? ph : null;
            }
            var lineRef = styleEl?.Element(A + "lnRef");
            if (lineRef != null && (Num(lineRef.Attribute("idx")) ?? 0) > 0)
                styleLine = ColorOf(lineRef, _ctx);

            XColor? fill = FillColor(spPr, _ctx);
            bool fillDeclared = spPr != null &&
                (spPr.Element(A + "solidFill") != null ||
                 spPr.Element(A + "noFill") != null ||
                 spPr.Element(A + "gradFill") != null ||
                 spPr.Element(A + "blipFill") != null ||
                 spPr.Element(A + "pattFill") != null);
            if (fill == null && !fillDeclared)
                fill = styleFill
                       ?? FillColor(inherited?.Element(P + "spPr"), _ctx);
            if (fill == null && !fillDeclared && !isTextBox && !isPlaceholder &&
                preset.Length > 0 && preset != "line")
            {
                fill = _ctx.Theme.Colors.TryGetValue("accent1", out var acc)
                    ? XColor.FromArgb(255, acc.R, acc.G, acc.B)
                    : XColor.FromArgb(255, 0x44, 0x72, 0xC4);
            }

            var ln = spPr?.Element(A + "ln");
            XColor? lineColor = ln?.Element(A + "noFill") != null
                ? null : FillColor(ln, _ctx) ?? styleLine;
            double lineWidth = Math.Max(0.25,
                PptxLogic.EmuToPt(Num(ln?.Attribute("w")) ?? 9525) *
                Math.Abs(transform.Sy));
            if (lineColor == null && ln != null &&
                ln.Element(A + "noFill") == null && preset == "line")
                lineColor = XColors.Black;

            var txBody = shape.Element(P + "txBody");
            bool hasText = txBody != null && txBody.Descendants(A + "t")
                .Any(t => !string.IsNullOrWhiteSpace(t.Value));
            // Empty slide placeholders show prompt text in PowerPoint's
            // editor only; never paint their inherited box/text.
            if (isPlaceholder && !hasText && fill == null) return true;

            WithRotation(gfx, rect, xf.RotationDeg, () =>
            {
                // Picture-filled shape (common for designed backgrounds).
                var blipFill = spPr?.Element(A + "blipFill");
                string? blipEmbed = (string?)blipFill
                    ?.Element(A + "blip")?.Attribute(R + "embed");
                bool pictureFilled = false;
                if (blipEmbed != null
                    && rels.TryGetValue(blipEmbed, out string? mediaPart))
                {
                    byte[]? bytes = Media(mediaPart);
                    if (bytes is { Length: > 0 })
                        pictureFilled = DrawImageBytes(
                            gfx, bytes, rect, SrcRectCrop(blipFill),
                            xf.FlipH, xf.FlipV);
                }
                if (!pictureFilled)
                {
                    // a:custGeom freeform: draw its real path.
                    // It has no prstGeom, so it used to fall to
                    // the bounding rectangle — or vanish when
                    // no default fill applied.
                    var custGeom = spPr?.Element(A + "custGeom")
                        ?? inherited?.Element(P + "spPr")
                            ?.Element(A + "custGeom");
                    if (custGeom == null ||
                        !DrawCustomGeometry(gfx, custGeom, rect,
                                            xf.FlipH, xf.FlipV,
                                            fill, lineColor, lineWidth))
                        DrawPreset(gfx, preset, rect, xf.FlipH, xf.FlipV,
                                   fill, lineColor, lineWidth);
                }
                if (txBody != null)
                    DrawText(gfx, txBody, rect, Math.Abs(transform.Sy),
                             new TextDefaults(shape, inherited, _ctx),
                             hiddenParagraphs,
                             scaleX: Math.Abs(transform.Sx));
            });
            return true;
        }

        /// <summary>Where a shape's text defaults come from: its own
        /// lstStyle, the inherited placeholder's, then master txStyles.</summary>
        internal sealed class TextDefaults
        {
            public XElement? Shape;
            public XElement? Inherited;
            public SlideContext Ctx;
            public TextDefaults(XElement? shape, XElement? inherited,
                                SlideContext ctx)
            { Shape = shape; Inherited = inherited; Ctx = ctx; }

            public XElement? LevelStyle(int level)
            {
                string lvl = $"lvl{Math.Clamp(level + 1, 1, 9)}pPr";
                return Shape?.Element(P + "txBody")?.Element(A + "lstStyle")
                           ?.Element(A + lvl)
                       ?? Inherited?.Element(P + "txBody")
                           ?.Element(A + "lstStyle")?.Element(A + lvl)
                       ?? TxStyleLevel(lvl);
            }

            private XElement? TxStyleLevel(string lvl)
            {
                if (Shape == null || Ctx.TxStyles == null) return null;
                // PlaceholderKey defaults a missing ph type to
                // "body"; without the IsPlaceholder gate every
                // autoshape pill/card inherited bodyStyle — its
                // bullet, font size and alignment.
                string cat = PptxLogic.TxStyleCategory(
                    IsPlaceholder(Shape) || Inherited != null,
                    PlaceholderKey(Shape).Type);
                return Ctx.TxStyles.Element(P + cat)?.Element(A + lvl);
            }
        }

        /// <summary>Draw an a:custGeom freeform path (moveTo /
        /// lnTo / cubicBezTo / quadBezTo / close) scaled from
        /// path coordinates into the shape rect. Returns false
        /// when the geometry carries no usable path, so the
        /// caller can fall back to the bounding preset.</summary>
        private static bool DrawCustomGeometry(
            XGraphics gfx, XElement custGeom, PptxLogic.PptxRect rect,
            bool flipH, bool flipV,
            XColor? fill, XColor? line, double lineWidth)
        {
            XBrush? brush = fill is XColor f ? new XSolidBrush(f) : null;
            XPen? pen = line is XColor l
                ? new XPen(l, lineWidth)
                    { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round }
                : null;
            if (brush == null && pen == null) return false;
            var paths = custGeom.Element(A + "pathLst")
                ?.Elements(A + "path").ToList();
            if (paths is not { Count: > 0 }) return false;
            bool drew = false;
            foreach (var pathEl in paths)
            {
                double pathW = Num(pathEl.Attribute("w")) ?? 0;
                double pathH = Num(pathEl.Attribute("h")) ?? 0;
                // No path size: coordinates are EMU in shape
                // space; scale by the shape's own extent.
                if (pathW <= 0) pathW = rect.Width * PptxLogic.EmuPerPoint;
                if (pathH <= 0) pathH = rect.Height * PptxLogic.EmuPerPoint;
                bool pathFill = !string.Equals(
                    (string?)pathEl.Attribute("fill"), "none",
                    StringComparison.OrdinalIgnoreCase);
                bool pathStroke = !string.Equals(
                    (string?)pathEl.Attribute("stroke"), "0",
                    StringComparison.OrdinalIgnoreCase);
                var path = new XGraphicsPath();
                XPoint? current = null, start = null;
                XPoint Pt(XElement? pt)
                {
                    double px = Num(pt?.Attribute("x")) ?? 0;
                    double py = Num(pt?.Attribute("y")) ?? 0;
                    var (x, y) = PptxLogic.CustomPathPoint(
                        px, py, pathW, pathH, rect, flipH, flipV);
                    return new XPoint(x, y);
                }
                foreach (var cmd in pathEl.Elements())
                {
                    var pts = cmd.Elements(A + "pt").ToList();
                    switch (cmd.Name.LocalName)
                    {
                        case "moveTo" when pts.Count >= 1:
                            current = start = Pt(pts[0]);
                            break;
                        case "lnTo" when pts.Count >= 1 && current != null:
                            var to = Pt(pts[0]);
                            path.AddLine(current.Value, to);
                            current = to;
                            break;
                        case "cubicBezTo" when pts.Count >= 3
                                               && current != null:
                            var c1 = Pt(pts[0]);
                            var c2 = Pt(pts[1]);
                            var end = Pt(pts[2]);
                            path.AddBezier(current.Value, c1, c2, end);
                            current = end;
                            break;
                        case "quadBezTo" when pts.Count >= 2
                                              && current != null:
                            // Quadratic → cubic control points.
                            var q = Pt(pts[0]);
                            var qEnd = Pt(pts[1]);
                            var qc1 = new XPoint(
                                current.Value.X + 2.0 / 3 * (q.X - current.Value.X),
                                current.Value.Y + 2.0 / 3 * (q.Y - current.Value.Y));
                            var qc2 = new XPoint(
                                qEnd.X + 2.0 / 3 * (q.X - qEnd.X),
                                qEnd.Y + 2.0 / 3 * (q.Y - qEnd.Y));
                            path.AddBezier(current.Value, qc1, qc2, qEnd);
                            current = qEnd;
                            break;
                        case "close":
                            path.CloseFigure();
                            current = start;
                            break;
                        // arcTo: not converted; the following
                        // commands still draw from the last point.
                    }
                }
                if (current == null) continue;
                var useBrush = pathFill ? brush : null;
                var usePen = pathStroke ? pen : null;
                if (useBrush == null && usePen == null) continue;
                if (usePen != null && useBrush != null)
                    gfx.DrawPath(usePen, useBrush, path);
                else if (useBrush != null)
                    gfx.DrawPath(useBrush, path);
                else
                    gfx.DrawPath(usePen!, path);
                drew = true;
            }
            return drew;
        }

        private static void DrawPreset(XGraphics gfx, string preset,
                                       PptxLogic.PptxRect r, bool flipH, bool flipV,
                                       XColor? fill, XColor? line, double lineWidth)
        {
            if (r.Width < 0 || r.Height < 0) return;
            // flipH/flipV mirror the geometry (text is drawn
            // separately, unmirrored, as in PowerPoint). Only
            // the line preset handled flips before; a flipped
            // triangle/arrow landed pointing the wrong way.
            if ((flipH || flipV) && preset is not ("line"
                                                   or "straightConnector1"))
            {
                var state = gfx.Save();
                try
                {
                    double cx = r.X + r.Width / 2;
                    double cy = r.Y + r.Height / 2;
                    gfx.TranslateTransform(cx, cy);
                    gfx.ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1);
                    gfx.TranslateTransform(-cx, -cy);
                    DrawPreset(gfx, preset, r, false, false,
                               fill, line, lineWidth);
                }
                finally { gfx.Restore(state); }
                return;
            }
            XBrush? brush = fill is XColor f ? new XSolidBrush(f) : null;
            XPen? pen = line is XColor l
                ? new XPen(l, lineWidth)
                    { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round }
                : null;
            if (brush == null && pen == null) return;

            switch (preset)
            {
                case "line":
                case "straightConnector1":
                {
                    double x1 = flipH ? r.X + r.Width : r.X;
                    double x2 = flipH ? r.X : r.X + r.Width;
                    double y1 = flipV ? r.Y + r.Height : r.Y;
                    double y2 = flipV ? r.Y : r.Y + r.Height;
                    gfx.DrawLine(pen ?? new XPen(XColors.Black, lineWidth),
                                 x1, y1, x2, y2);
                    break;
                }
                case "ellipse":
                    if (brush != null && pen != null)
                        gfx.DrawEllipse(pen, brush, r.X, r.Y, r.Width, r.Height);
                    else if (brush != null)
                        gfx.DrawEllipse(brush, r.X, r.Y, r.Width, r.Height);
                    else
                        gfx.DrawEllipse(pen!, r.X, r.Y, r.Width, r.Height);
                    break;
                case "roundRect":
                {
                    double radius = Math.Min(r.Width, r.Height) * 0.16667;
                    if (brush != null && pen != null)
                        gfx.DrawRoundedRectangle(pen, brush, r.X, r.Y,
                            r.Width, r.Height, radius * 2, radius * 2);
                    else if (brush != null)
                        gfx.DrawRoundedRectangle(brush, r.X, r.Y,
                            r.Width, r.Height, radius * 2, radius * 2);
                    else
                        gfx.DrawRoundedRectangle(pen!, r.X, r.Y,
                            r.Width, r.Height, radius * 2, radius * 2);
                    break;
                }
                case "triangle":
                case "diamond":
                {
                    var pts = preset == "triangle"
                        ? new[]
                          {
                              new XPoint(r.X + r.Width / 2, r.Y),
                              new XPoint(r.X + r.Width, r.Y + r.Height),
                              new XPoint(r.X, r.Y + r.Height)
                          }
                        : new[]
                          {
                              new XPoint(r.X + r.Width / 2, r.Y),
                              new XPoint(r.X + r.Width, r.Y + r.Height / 2),
                              new XPoint(r.X + r.Width / 2, r.Y + r.Height),
                              new XPoint(r.X, r.Y + r.Height / 2)
                          };
                    if (brush != null) gfx.DrawPolygon(brush, pts, XFillMode.Winding);
                    if (pen != null) gfx.DrawPolygon(pen, pts);
                    break;
                }
                default: // rect and every other preset: bounding rectangle
                    if (brush != null && pen != null)
                        gfx.DrawRectangle(pen, brush, r.X, r.Y, r.Width, r.Height);
                    else if (brush != null)
                        gfx.DrawRectangle(brush, r.X, r.Y, r.Width, r.Height);
                    else
                        gfx.DrawRectangle(pen!, r.X, r.Y, r.Width, r.Height);
                    break;
            }
        }

        private static void WithRotation(XGraphics gfx, PptxLogic.PptxRect rect,
                                         double rotationDeg, Action draw)
        {
            if (Math.Abs(rotationDeg % 360) < 0.01) { draw(); return; }
            var state = gfx.Save();
            try
            {
                double cx = rect.X + rect.Width / 2;
                double cy = rect.Y + rect.Height / 2;
                gfx.TranslateTransform(cx, cy);
                gfx.RotateTransform(rotationDeg);
                gfx.TranslateTransform(-cx, -cy);
                draw();
            }
            finally { gfx.Restore(state); }
        }

        // ── Text ─────────────────────────────────────────────────────

        private sealed record RunStyle(double SizePt, bool Bold, bool Italic,
                                       XColor Color, string Family,
                                       string? LatinFamily = null);

        private sealed class Word
        {
            public required string Text;
            public required RunStyle Style;
            public double Width;
            public double SpaceWidth;
        }

        private sealed class TextLine
        {
            public List<(Word Word, double X)> Items = new();
            public double Width;
            public double Height;
            public string Align = "l";
            public double IndentX;
        }

        private void DrawText(XGraphics gfx, XElement txBody,
                              PptxLogic.PptxRect rect, double scaleY,
                              TextDefaults? defaults,
                              IReadOnlySet<int>? hiddenParagraphs = null,
                              double scaleX = -1)
        {
            // Insets/margins live in shape-local coordinates, so
            // inside a scaled group they scale with the shape —
            // the font already did (scaleY), the box did not,
            // which shifted grouped text off its pill.
            if (scaleX < 0) scaleX = scaleY;
            scaleX = Math.Abs(scaleX);
            scaleY = Math.Abs(scaleY);
            // bodyPr inherits per attribute/element, not as a
            // whole: a shape bodyPr that only sets wrap must not
            // lose the placeholder's anchor="ctr", insets or
            // normAutofit (that left pill text top-aligned and
            // unshrunk at the wrong size).
            var bodyPr = txBody.Element(A + "bodyPr");
            var inhBodyPr = defaults?.Inherited?.Element(P + "txBody")
                ?.Element(A + "bodyPr");
            double? BodyNum(string name) =>
                Num(bodyPr?.Attribute(name))
                ?? Num(inhBodyPr?.Attribute(name));
            string? BodyAttr(string name) =>
                (string?)bodyPr?.Attribute(name)
                ?? (string?)inhBodyPr?.Attribute(name);
            double lIns = PptxLogic.EmuToPt(BodyNum("lIns") ?? 91440) * scaleX;
            double rIns = PptxLogic.EmuToPt(BodyNum("rIns") ?? 91440) * scaleX;
            double tIns = PptxLogic.EmuToPt(BodyNum("tIns") ?? 45720) * scaleY;
            double bIns = PptxLogic.EmuToPt(BodyNum("bIns") ?? 45720) * scaleY;
            string anchor = BodyAttr("anchor") ?? "t";
            bool wrap = !string.Equals(BodyAttr("wrap"),
                                       "none", StringComparison.OrdinalIgnoreCase);

            double boxX = rect.X + lIns;
            double boxW = Math.Max(1, rect.Width - lIns - rIns);
            double boxH = Math.Max(1, rect.Height - tIns - bIns);

            // normAutofit: PowerPoint's stored shrink-to-fit.
            var normFit = bodyPr?.Element(A + "normAutofit")
                          ?? inhBodyPr?.Element(A + "normAutofit");
            double fontScale = PptxLogic.AutofitFontScale(
                Num(normFit?.Attribute("fontScale")));
            double lnReduction = Math.Clamp(
                (Num(normFit?.Attribute("lnSpcReduction")) ?? 0)
                / 100000.0, 0, 0.9);

            List<TextLine> Layout(double scale)
            {
                var result = new List<TextLine>();
                int paraIndex = 0;
                foreach (var para in txBody.Elements(A + "p"))
                {
                    // Paragraph-build final state: exited (or never
                    // entered, on an authored-hidden shape) paragraphs
                    // are skipped; the rest keep their own alignment,
                    // font and spacing exactly as laid out before.
                    if (hiddenParagraphs?.Contains(paraIndex++) == true)
                        continue;
                    LayoutParagraph(gfx, para,
                                    wrap ? boxW : double.MaxValue,
                                    scaleY, result, defaults,
                                    scale, lnReduction, scaleX);
                }
                return result;
            }
            var lines = Layout(fontScale);
            if (lines.Count == 0) return;
            if (normFit != null)
            {
                double fit = PptxLogic.OverflowFitScale(
                    lines.Sum(l => l.Height), boxH);
                if (fit < 1.0) lines = Layout(fontScale * fit);
            }

            double totalH = lines.Sum(l => l.Height);
            double y = rect.Y + tIns
                       + PptxLogic.AnchorOffset(anchor, boxH, totalH);

            foreach (var line in lines)
            {
                // Empty paragraph / bare <a:br/>: the line keeps
                // its height (spacing) but has no words. Drawing
                // it used to throw on Items.Max() and fail the
                // whole shape — fill painted, text vanished,
                // shape counted failed. Designed decks carry
                // trailing empty paragraphs everywhere.
                if (line.Items.Count == 0) { y += line.Height; continue; }
                double startX = boxX + line.IndentX
                    + PptxLogic.AlignOffset(line.Align, boxW,
                                            line.IndentX, line.Width);
                if (line.Items.Any(i => IsComplexText(i.Word.Text)))
                {
                    DrawComplexLine(gfx, line, startX, y);
                }
                else
                {
                    // One baseline for the whole line: mixed sizes
                    // top-aligned was the up/down misalignment.
                    double baseline = y + PptxLogic.BaselinePt(
                        line.Items.Max(i => i.Word.Style.SizePt));
                    foreach (var (word, x) in line.Items)
                    {
                        var font = Font(word.Style);
                        gfx.DrawString(word.Text, font,
                                       new XSolidBrush(word.Style.Color),
                                       startX + x, baseline,
                                       XStringFormats.BaseLineLeft);
                    }
                }
                y += line.Height;
            }
        }

        private void LayoutParagraph(XGraphics gfx, XElement para,
                                     double boxW, double scaleY,
                                     List<TextLine> lines,
                                     TextDefaults? defaults,
                                     double fontScale = 1.0,
                                     double lnReduction = 0,
                                     double scaleX = -1)
        {
            if (scaleX < 0) scaleX = scaleY;
            var pPr = para.Element(A + "pPr");
            int level = (int)(Num(pPr?.Attribute("lvl")) ?? 0);
            var lvlStyle = defaults?.LevelStyle(level);
            string align = (string?)pPr?.Attribute("algn")
                           ?? (string?)lvlStyle?.Attribute("algn") ?? "l";
            double marL = PptxLogic.EmuToPt(
                Num(pPr?.Attribute("marL"))
                ?? Num(lvlStyle?.Attribute("marL")) ?? 0) * Math.Abs(scaleX);
            double indent = PptxLogic.EmuToPt(
                Num(pPr?.Attribute("indent"))
                ?? Num(lvlStyle?.Attribute("indent")) ?? 0) * Math.Abs(scaleX);
            var lnSpc = pPr?.Element(A + "lnSpc")
                        ?? lvlStyle?.Element(A + "lnSpc");
            double? lnSpcPct = Num(lnSpc?.Element(A + "spcPct")
                ?.Attribute("val"));
            // Fixed line spacing (spcPts) overrides percentage.
            double? lnSpcFixed = SpcPtsValue(lnSpc);
            if (lnSpcFixed > 0)
            {
                lnSpcPct = null;
                lnSpcFixed *= Math.Abs(scaleY);
            }
            double spaceBefore = SpcPts(pPr?.Element(A + "spcBef")
                ?? lvlStyle?.Element(A + "spcBef")) * Math.Abs(scaleY);
            double spaceAfter = SpcPts(pPr?.Element(A + "spcAft")
                ?? lvlStyle?.Element(A + "spcAft")) * Math.Abs(scaleY);

            // Flatten runs (and fields) into words; a:br forces a break.
            var tokens = new List<Word?>(); // null = forced line break
            // buNone is an explicit OFF: it must stop inheritance,
            // not fall through to the level style's bullet (that
            // put a • before every line of these decks).
            string? bullet = BulletText(pPr, out bool bulletOff)
                ?? (bulletOff ? null : BulletText(lvlStyle, out _));
            bool firstRun = true;
            foreach (var child in para.Elements())
            {
                if (child.Name == A + "br") { tokens.Add(null); continue; }
                if (child.Name != A + "r" && child.Name != A + "fld") continue;
                var style = StyleOf(child.Element(A + "rPr"), scaleY,
                                    child.Element(A + "t")?.Value ?? "",
                                    lvlStyle?.Element(A + "defRPr"),
                                    para.Element(A + "endParaRPr"),
                                    pPr?.Element(A + "defRPr"));
                if (fontScale != 1.0)
                    style = style with
                    { SizePt = Math.Max(1, style.SizePt * fontScale) };
                string text = child.Element(A + "t")?.Value ?? "";
                if (firstRun && bullet != null) text = bullet + text;
                firstRun = false;
                foreach (string wordText in SplitWords(text))
                {
                    var word = new Word { Text = wordText, Style = style };
                    word.Width = Measure(gfx, wordText, style);
                    word.SpaceWidth = Measure(gfx, " ", style);
                    tokens.Add(word);
                }
            }

            double defaultSize = 18 * scaleY;
            var line = NewLine(align, marL + indent);
            bool firstLine = true;

            void Flush(bool force)
            {
                if (line.Items.Count == 0 && !force) return;
                if (line.Height <= 0)
                    line.Height = LineHeight(defaultSize * fontScale, lnSpcPct, lnSpcFixed, lnReduction);
                if (firstLine) line.Height += spaceBefore;
                lines.Add(line);
                firstLine = false;
                line = NewLine(align, marL);
            }

            foreach (var token in tokens)
            {
                if (token == null) { Flush(force: true); continue; }
                double avail = boxW - line.IndentX;
                double needed = line.Items.Count == 0
                    ? token.Width
                    : line.Width + token.SpaceWidth + token.Width;
                if (line.Items.Count > 0 && needed > avail)
                {
                    Flush(force: false);
                    avail = boxW - line.IndentX;
                    needed = token.Width;
                }
                if (token.Width > avail && avail > 1)
                {
                    // A single word wider than the box: break it by
                    // characters so it stays inside the shape.
                    foreach (var piece in BreakWord(gfx, token, avail))
                    {
                        if (line.Items.Count > 0 &&
                            line.Width + piece.SpaceWidth + piece.Width > avail)
                            Flush(force: false);
                        Place(line, piece, lnSpcPct, lnSpcFixed, lnReduction);
                    }
                    continue;
                }
                Place(line, token, lnSpcPct, lnSpcFixed, lnReduction);
            }
            Flush(force: tokens.Count == 0);
            if (spaceAfter > 0 && lines.Count > 0)
                lines[^1].Height += spaceAfter;
        }

        private static TextLine NewLine(string align, double indentX) =>
            new() { Align = align, IndentX = Math.Max(0, indentX) };

        private static double LineHeight(double sizePt, double? lnSpcPct,
                                         double? lnSpcFixed,
                                         double lnReduction) =>
            (lnSpcFixed is double f && f > 0
                ? f
                : PptxLogic.LineHeightPt(sizePt, lnSpcPct))
            * (1.0 - lnReduction);

        private void Place(TextLine line, Word word,
                           double? lnSpcPct, double? lnSpcFixed,
                           double lnReduction)
        {
            double x = line.Items.Count == 0
                ? 0 : line.Width + word.SpaceWidth;
            line.Items.Add((word, x));
            line.Width = x + word.Width;
            double h = LineHeight(word.Style.SizePt, lnSpcPct,
                                  lnSpcFixed, lnReduction);
            // Bangla fonts carry a taller ascent+descent than
            // 1.2 em; a 1.2 em line box centres the glyphs low
            // in their pill and clips descenders. Use the real
            // font metrics (scaled by the same lnSpc factor).
            if (lnSpcFixed is not > 0 && IsComplexText(word.Text))
            {
                double metrics = ComplexMetricsHeight(word.Style);
                if (metrics > 0)
                    h = Math.Max(h, metrics
                        * (lnSpcPct is double p && p > 0
                            ? Math.Clamp(p / 100000.0, 0.5, 3.0) : 1.0)
                        * (1.0 - lnReduction));
            }
            line.Height = Math.Max(line.Height, h);
        }

        private static double ComplexMetricsHeight(RunStyle style)
        {
            try
            {
                using var tf = SKTypeface.FromFamilyName(style.Family,
                    style.Bold ? SKFontStyleWeight.Bold
                               : SKFontStyleWeight.Normal,
                    SKFontStyleWidth.Normal,
                    style.Italic ? SKFontStyleSlant.Italic
                                 : SKFontStyleSlant.Upright);
                using var f = new SKFont(tf, (float)style.SizePt);
                var m = f.Metrics;
                return -m.Ascent + m.Descent + m.Leading;
            }
            catch { return 0; }
        }

        private IEnumerable<Word> BreakWord(XGraphics gfx, Word word, double avail)
        {
            string rest = word.Text;
            while (rest.Length > 1 && Measure(gfx, rest, word.Style) > avail)
            {
                int take = rest.Length - 1;
                while (take > 1 && Measure(gfx, rest[..take], word.Style) > avail)
                    take--;
                string piece = rest[..take];
                rest = rest[take..];
                yield return new Word
                {
                    Text = piece,
                    Style = word.Style,
                    Width = Measure(gfx, piece, word.Style),
                    SpaceWidth = 0
                };
            }
            yield return new Word
            {
                Text = rest,
                Style = word.Style,
                Width = Measure(gfx, rest, word.Style),
                SpaceWidth = word.SpaceWidth
            };
        }

        private static IEnumerable<string> SplitWords(string text)
        {
            int i = 0;
            while (i < text.Length)
            {
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                if (i > start) yield return text[start..i];
            }
        }

        private static string? BulletText(XElement? pPr, out bool off)
        {
            off = pPr?.Element(A + "buNone") != null;
            if (pPr == null || off) return null;
            string? ch = (string?)pPr.Element(A + "buChar")?.Attribute("char");
            if (!string.IsNullOrEmpty(ch)) return ch + " ";
            if (pPr.Element(A + "buAutoNum") != null) return "• ";
            return null;
        }

        private static double? SpcPtsValue(XElement? spc)
        {
            double v = (Num(spc?.Element(A + "spcPts")
                ?.Attribute("val")) ?? 0) / 100.0;
            return v > 0 ? Math.Clamp(v, 1, 400) : null;
        }

        private static double SpcPts(XElement? spc) =>
            Math.Clamp((Num(spc?.Element(A + "spcPts")?.Attribute("val")) ?? 0)
                       / 100.0, 0, 200);

        private static bool IsComplexText(string text) =>
            text.Any(c => c >= '\u0590');

        private RunStyle StyleOf(XElement? rPr, double scaleY, string text,
                                 XElement? defRPr = null,
                                 XElement? endParaRPr = null,
                                 XElement? paraDefRPr = null)
        {
            // Run properties inherit: rPr → pPr/defRPr (the
            // paragraph's own default — designed decks put the
            // real size there) → lstStyle/txStyles defRPr →
            // endParaRPr. Skipping pPr/defRPr sized pill text
            // from the level style instead: too big or small.
            double? sz = Num(rPr?.Attribute("sz"))
                         ?? Num(paraDefRPr?.Attribute("sz"))
                         ?? Num(defRPr?.Attribute("sz"))
                         ?? Num(endParaRPr?.Attribute("sz"));
            double size = PptxLogic.FontSizePt(sz) * scaleY;
            bool bold = Flag(rPr?.Attribute("b")
                             ?? paraDefRPr?.Attribute("b")
                             ?? defRPr?.Attribute("b"));
            bool italic = Flag(rPr?.Attribute("i")
                               ?? paraDefRPr?.Attribute("i")
                               ?? defRPr?.Attribute("i"));
            XColor color = FillColor(rPr, _ctx)
                           ?? FillColor(paraDefRPr, _ctx)
                           ?? FillColor(defRPr, _ctx)
                           ?? FillColor(endParaRPr, _ctx) ?? XColors.Black;

            bool complexScript = IsComplexText(text);
            string? Face(XElement? holder, string script) =>
                (string?)holder?.Element(A + script)?.Attribute("typeface");
            string? family =
                (complexScript
                    ? Face(rPr, "cs") ?? Face(paraDefRPr, "cs")
                      ?? Face(defRPr, "cs")
                    : null)
                ?? Face(rPr, "latin") ?? Face(paraDefRPr, "latin")
                ?? Face(defRPr, "latin")
                ?? Face(endParaRPr, "latin");
            family = ResolveThemeFont(family, complexScript);
            if (string.IsNullOrWhiteSpace(family)) family = "Arial";
            string latinFamily = ResolveThemeFont(
                Face(rPr, "latin") ?? Face(paraDefRPr, "latin")
                ?? Face(defRPr, "latin"), false) ?? family;
            if (complexScript)
                family = ComplexScriptFamily(family.Trim(), text);
            return new RunStyle(Math.Clamp(size, 1, 400), bold, italic,
                                color, family.Trim(), latinFamily.Trim());
        }

        private string? ResolveThemeFont(string? family, bool complexScript)
        {
            if (string.IsNullOrWhiteSpace(family)) return null;
            family = family.Trim();
            if (!family.StartsWith('+')) return family;
            var t = _ctx.Theme;
            return family switch
            {
                "+mj-lt" => t.MajorLatin,
                "+mn-lt" => t.MinorLatin,
                "+mj-cs" => t.MajorCs ?? t.MajorLatin,
                "+mn-cs" => t.MinorCs ?? t.MinorLatin,
                "+mj-ea" => t.MajorEa ?? t.MajorLatin,
                "+mn-ea" => t.MinorEa ?? t.MinorLatin,
                _ => complexScript ? t.MinorCs ?? t.MinorLatin : t.MinorLatin
            };
        }

        // Fonts must sync with the PC: if the deck's font is installed
        // and actually covers the script, use it exactly. Only when it
        // is missing or has no glyphs for the text (the tofu-box cause:
        // a Latin font chosen for Bangla) fall back to an installed
        // font that covers it.
        // Static: font resolution scans installed fonts; the
        // answer cannot change mid-session, so later decks (and
        // the long-lived worker) must not rescan per deck.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string>
            _complexFamilies = new();

        private string ComplexScriptFamily(string requested, string sample)
        {
            string key = requested + "|" + (sample.FirstOrDefault(c => c >= '\u0590'));
            if (_complexFamilies.TryGetValue(key, out string? cached))
                return cached;
            string chosen = requested;
            if (!TypefaceCovers(requested, sample))
            {
                foreach (string fallback in new[]
                         {
                             // Bengali-capable fonts commonly installed
                             // on Bangladeshi Windows PCs, then general.
                             "Hind Siliguri", "Noto Sans Bengali",
                             "Nirmala UI", "Shonar Bangla", "Vrinda",
                             "SolaimanLipi", "Kalpurush", "Siyam Rupali",
                             "Baloo Da 2", "Tiro Bangla", "Arial Unicode MS",
                             "Segoe UI", "Noto Sans"
                         })
                {
                    if (TypefaceCovers(fallback, sample))
                    { chosen = fallback; break; }
                }
            }
            _complexFamilies[key] = chosen;
            return chosen;
        }

        private static bool TypefaceCovers(string family, string sample)
        {
            try
            {
                using var typeface = SKTypeface.FromFamilyName(family);
                if (typeface == null) return false;
                // FromFamilyName substitutes a default when missing;
                // only trust it when the family name really matches.
                if (!string.Equals(typeface.FamilyName, family,
                        StringComparison.OrdinalIgnoreCase))
                    return false;
                foreach (char c in sample)
                {
                    if (c < '\u0590' || char.IsWhiteSpace(c)) continue;
                    if (!typeface.ContainsGlyphs(c.ToString())) return false;
                }
                return true;
            }
            catch { return false; }
        }

        // Complex-script lines are rasterised with SkiaSharp (which
        // shapes conjuncts/ligatures) using the PC's installed font,
        // because PdfSharpCore draws unshaped glyphs — Bangla breaks
        // into tofu/isolated forms that way. Latin text stays vector.
        private void DrawComplexLine(XGraphics gfx, TextLine line,
                                     double startX, double y)
        {
            const float supersample = 3f;
            // Pad the raster so tall Bangla ascents/descenders
            // are never clipped by the line box; the image is
            // drawn shifted up by the same pad.
            double padPt = line.Items.Count == 0 ? 0
                : line.Items.Max(i => i.Word.Style.SizePt) * 0.4;
            double widthPt = Math.Max(1, line.Width + 4);
            double heightPt = Math.Max(1, line.Height + padPt * 2);
            int wPx = (int)Math.Ceiling(widthPt * supersample);
            int hPx = (int)Math.Ceiling(heightPt * supersample);
            if (wPx <= 0 || hPx <= 0 || wPx > 12000 || hPx > 4000) return;
            try
            {
                using var bitmap = new SKBitmap(wPx, hPx);
                using var canvas = new SKCanvas(bitmap);
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(supersample);
                // Common baseline: biggest run sets it, smaller runs
                // sit ON it (top-aligning mixed sizes was the
                // up/down misalignment in price/time lines).
                float maxAscent = 0, maxDescent = 0;
                foreach (var (word, _) in line.Items)
                {
                    var st = word.Style;
                    string fam = IsComplexText(word.Text)
                        ? st.Family
                        : ResolveFamily(st.LatinFamily ?? st.Family);
                    using var tf = SKTypeface.FromFamilyName(fam,
                        st.Bold ? SKFontStyleWeight.Bold
                                : SKFontStyleWeight.Normal,
                        SKFontStyleWidth.Normal,
                        st.Italic ? SKFontStyleSlant.Italic
                                  : SKFontStyleSlant.Upright);
                    using var f = new SKFont(tf, (float)st.SizePt);
                    maxAscent = Math.Max(maxAscent, -f.Metrics.Ascent);
                    maxDescent = Math.Max(maxDescent, f.Metrics.Descent);
                }
                // Centre the real glyph metrics inside the line
                // box (plus pad): baseline = pad + centred ascent.
                float commonBaseline = (float)padPt
                    + (float)((line.Height
                               - (maxAscent + maxDescent)) / 2)
                    + maxAscent;
                foreach (var (word, x) in line.Items)
                {
                    var style = word.Style;
                    string wordFamily = IsComplexText(word.Text)
                        ? style.Family
                        : ResolveFamily(style.LatinFamily ?? style.Family);
                    using var typeface = SKTypeface.FromFamilyName(
                        wordFamily,
                        style.Bold ? SKFontStyleWeight.Bold
                                   : SKFontStyleWeight.Normal,
                        SKFontStyleWidth.Normal,
                        style.Italic ? SKFontStyleSlant.Italic
                                     : SKFontStyleSlant.Upright);
                    using var font = new SKFont(typeface, (float)style.SizePt);
                    using var paint = new SKPaint
                    {
                        Color = new SKColor(style.Color.R, style.Color.G,
                                            style.Color.B, (byte)(style.Color.A * 255)),
                        IsAntialias = true
                    };
                    float baseline = commonBaseline;
                    // HarfBuzz shaping: conjuncts and vowel-sign
                    // reordering (e.g. Bangla ি) form correctly.
                    canvas.DrawShapedText(word.Text, (float)(x + 2), baseline,
                                          SKTextAlign.Left, font, paint);
                }
                using var image = SKImage.FromBitmap(bitmap);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                if (data == null) return;
                byte[] png = data.ToArray();
                using var ximage = XImage.FromStream(() => new MemoryStream(png));
                gfx.DrawImage(ximage, startX - 2, y - padPt,
                              widthPt, heightPt);
            }
            catch
            {
                // Raster path failed: fall back to vector drawing rather
                // than losing the text entirely.
                foreach (var (word, x) in line.Items)
                    gfx.DrawString(word.Text, Font(word.Style),
                                   new XSolidBrush(word.Style.Color),
                                   startX + x, y, XStringFormats.TopLeft);
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string>
            _resolvedFamilies = new();

        private XFont Font(RunStyle style)
        {
            string family = ResolveFamily(style.Family);
            var key = (family, Math.Round(style.SizePt, 2),
                       style.Bold, style.Italic);
            if (_fonts.TryGetValue(key, out var cached)) return cached;
            var flags = (style.Bold ? XFontStyle.Bold : XFontStyle.Regular) |
                        (style.Italic ? XFontStyle.Italic : XFontStyle.Regular);
            XFont font;
            try { font = new XFont(family, style.SizePt, flags); }
            catch { font = new XFont("Arial", style.SizePt, flags); }
            _fonts[key] = font;
            return font;
        }

        // PdfSharpCore's default font resolver silently substitutes an
        // arbitrary installed font when the requested family is missing
        // (observed: "Arial" on a machine without Arial resolved to a
        // Telugu-only font, rendering Latin text as tofu boxes). So a
        // family is only trusted when the resolver's face name actually
        // matches it (allowing common Windows file-name aliases);
        // otherwise fall back to a family that verifiably resolves.
        private string ResolveFamily(string requested)
        {
            if (_resolvedFamilies.TryGetValue(requested, out string? cached))
                return cached;
            string chosen = requested;
            if (!FamilyResolves(requested))
            {
                chosen = "Arial";
                foreach (string fallback in new[]
                         { "Arial", "Segoe UI", "Calibri", "Liberation Sans",
                           "DejaVu Sans", "Noto Sans" })
                {
                    if (FamilyResolves(fallback)) { chosen = fallback; break; }
                }
            }
            _resolvedFamilies[requested] = chosen;
            return chosen;
        }

        private static bool FamilyResolves(string family)
        {
            try
            {
                var info = GlobalFontSettings.FontResolver
                    .ResolveTypeface(family, false, false);
                if (info?.FaceName == null) return false;
                string face = NormalizeFontName(
                    Path.GetFileNameWithoutExtension(info.FaceName));
                string want = NormalizeFontName(family);
                if (face.StartsWith(want) || want.StartsWith(face))
                    return true;
                return FontFileAliases.TryGetValue(want, out string? alias) &&
                       face.StartsWith(alias);
            }
            catch { return false; }
        }

        private static string NormalizeFontName(string name) =>
            new(name.Where(char.IsLetterOrDigit)
                    .Select(char.ToLowerInvariant).ToArray());

        // Windows font file stems that do not start with the family name.
        private static readonly Dictionary<string, string> FontFileAliases =
            new()
            {
                ["timesnewroman"] = "times",
                ["couriernew"] = "cour",
                ["trebuchetms"] = "trebuc",
                ["comicsansms"] = "comic",
                ["arialnarrow"] = "arialn",
                ["bookantiqua"] = "bkant",
                ["centurygothic"] = "gothic",
                ["palatinolinotype"] = "pala",
                ["lucidasansunicode"] = "l_10646",
                ["microsoftsansserif"] = "micross",
            };

        private double Measure(XGraphics gfx, string text, RunStyle style)
        {
            if (IsComplexText(text))
            {
                try
                {
                    string wordFamily = style.Family;
                    using var typeface = SKTypeface.FromFamilyName(
                        wordFamily,
                        style.Bold ? SKFontStyleWeight.Bold
                                   : SKFontStyleWeight.Normal,
                        SKFontStyleWidth.Normal,
                        style.Italic ? SKFontStyleSlant.Italic
                                     : SKFontStyleSlant.Upright);
                    using var font = new SKFont(typeface, (float)style.SizePt);
                    using var shaper = new SKShaper(typeface);
                    return shaper.Shape(text, font).Width;
                }
                catch { /* fall through to vector measure */ }
            }
            try { return gfx.MeasureString(text, Font(style)).Width; }
            catch { return text.Length * style.SizePt * 0.5; }
        }

        // ── Image re-encoding (SkiaSharp) ────────────────────────────
        // Resolution policy (PptxLogic.ImageTargetWidth): an
        // image keeps its original bytes — full resolution, no
        // re-encode loss — unless it is wider than its on-slide
        // display size needs or breaks the decoded-pixel memory
        // guard. The old flat weak-PC cap (1600 px for every
        // image, full-slide backgrounds included) was the blur
        // the user saw; the page itself renders up to 4608 px
        // wide on weak PCs.

        /// <summary>Downscale only when the source exceeds its
        /// display-size target / memory guard. Null = keep the
        /// original bytes. Header-only probe first, so a huge
        /// image that fits is never fully decoded here.</summary>
        private byte[]? PrepareImage(byte[] bytes, double displayWidthPt)
        {
            var key = (System.Runtime.CompilerServices
                           .RuntimeHelpers.GetHashCode(bytes),
                       bytes.Length,
                       (int)Math.Round(displayWidthPt / 16));
            if (_preparedCache.TryGetValue(key, out var cached))
                return cached;
            var prepared = PrepareImageUncached(bytes, displayWidthPt);
            _preparedCache[key] = prepared;
            return prepared;
        }

        private byte[]? PrepareImageUncached(
            byte[] bytes, double displayWidthPt)
        {
            try
            {
                // Pure header probe for the common formats (no
                // native decode at all when the original is
                // kept); Skia codec only for the rest.
                if (!TryImageSize(bytes, out int srcW, out int srcH))
                {
                    using var codec = SKCodec.Create(
                        new MemoryStream(bytes));
                    if (codec == null) return null;
                    srcW = codec.Info.Width;
                    srcH = codec.Info.Height;
                }
                if (srcW <= 0 || srcH <= 0) return null;
                int target = PptxLogic.ImageTargetWidth(
                    srcW, srcH, displayWidthPt, _slideWidthPt, _weakPc);
                _diag.Images++;
                _diag.ImageMaxSourceWidth =
                    Math.Max(_diag.ImageMaxSourceWidth, srcW);
                _diag.ImageMaxStoredWidth =
                    Math.Max(_diag.ImageMaxStoredWidth, target);
                if (target >= srcW) return null;
                _diag.ImagesDownscaled++;
                return ReencodeImage(bytes, displayWidthPt);
            }
            catch { return null; }
        }

        /// <summary>Pixel size from the image header alone:
        /// PNG IHDR, JPEG SOF, GIF, BMP. False for other
        /// formats (caller probes via Skia).</summary>
        internal static bool TryImageSize(byte[] b,
                                          out int width, out int height)
        {
            width = height = 0;
            if (b.Length >= 24 && b[0] == 0x89 && b[1] == 0x50
                && b[2] == 0x4E && b[3] == 0x47) // PNG
            {
                width = (b[16] << 24) | (b[17] << 16)
                        | (b[18] << 8) | b[19];
                height = (b[20] << 24) | (b[21] << 16)
                         | (b[22] << 8) | b[23];
                return width > 0 && height > 0;
            }
            if (b.Length >= 10 && b[0] == 'G' && b[1] == 'I'
                && b[2] == 'F') // GIF
            {
                width = b[6] | (b[7] << 8);
                height = b[8] | (b[9] << 8);
                return width > 0 && height > 0;
            }
            if (b.Length >= 26 && b[0] == 'B' && b[1] == 'M') // BMP
            {
                width = BitConverter.ToInt32(b, 18);
                height = Math.Abs(BitConverter.ToInt32(b, 22));
                return width > 0 && height > 0;
            }
            if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8) // JPEG
            {
                int i = 2;
                while (i + 9 < b.Length)
                {
                    if (b[i] != 0xFF) { i++; continue; }
                    byte marker = b[i + 1];
                    if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3
                        or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA
                        or 0xCB or 0xCD or 0xCE or 0xCF)
                    {
                        height = (b[i + 5] << 8) | b[i + 6];
                        width = (b[i + 7] << 8) | b[i + 8];
                        return width > 0 && height > 0;
                    }
                    if (marker is 0xD8 or 0x01
                        || (marker >= 0xD0 && marker <= 0xD7))
                    { i += 2; continue; }
                    int len = (b[i + 2] << 8) | b[i + 3];
                    if (len < 2) return false;
                    i += 2 + len;
                }
            }
            return false;
        }

        /// <summary>Decode any SkiaSharp-supported image, resize
        /// to targetWidth (never upscale) and re-encode: JPEG
        /// q90 for opaque images (a fraction of the old PNG
        /// size, so the PDF stays light to render), PNG when
        /// the image carries alpha. Null when undecodable.</summary>
        private byte[]? ReencodeImage(byte[] bytes, double displayWidthPt)
        {
            try
            {
                using var bitmap = SKBitmap.Decode(bytes);
                if (bitmap == null) return null;
                int targetWidth = PptxLogic.ImageTargetWidth(
                    bitmap.Width, bitmap.Height, displayWidthPt,
                    _slideWidthPt, _weakPc);
                SKBitmap source = bitmap;
                SKBitmap? resized = null;
                try
                {
                    if (targetWidth > 0 && bitmap.Width > targetWidth)
                    {
                        int h = Math.Max(1, (int)Math.Round(
                            bitmap.Height * (double)targetWidth
                            / bitmap.Width));
                        resized = bitmap.Resize(
                            new SKImageInfo(targetWidth, h),
                            new SKSamplingOptions(SKCubicResampler.Mitchell));
                        if (resized != null) source = resized;
                    }
                    using var image = SKImage.FromBitmap(source);
                    bool opaque = source.AlphaType == SKAlphaType.Opaque;
                    using var data = opaque
                        ? image.Encode(SKEncodedImageFormat.Jpeg, 90)
                        : image.Encode(SKEncodedImageFormat.Png, 100);
                    return data?.ToArray();
                }
                finally { resized?.Dispose(); }
            }
            catch { return null; }
        }
    }
}
