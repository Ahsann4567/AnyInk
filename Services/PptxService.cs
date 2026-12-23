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
}

/// <summary>
/// PPTX animation final-state resolution (pure XML in, state out —
/// unit-testable headlessly via LogicTests, which compiles this file).
///
/// Semantics, deliberately a safe subset of PowerPoint playback:
///  • Only the main sequence (p:seq whose cTn @nodeType="mainSeq")
///    is applied, in document order — that is the state after the
///    presenter has clicked through the slide. Interactive/trigger
///    sequences are counted but never applied.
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

    internal sealed class ShapeFinalState
    {
        public bool Visible = true;
        public double OffsetXPt;
        public double OffsetYPt;
        public HashSet<int> HiddenParagraphs = new();
        public int ParagraphCount;
    }

    internal sealed record PresetEffectInfo(
        int? PresetId, string PresetClass, int? PresetSubtype,
        string? NodeType, int? Spid, (int Start, int End)? Paragraphs,
        bool InMainSequence);

    internal sealed class SlideAnimationResult
    {
        public int EffectCount;
        public Dictionary<int, ShapeFinalState> Shapes = new();
        public List<PresetEffectInfo> Effects = new();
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

    public static SlideAnimationResult Resolve(
        XElement? slideRoot, double slideWidthPt, double slideHeightPt)
    {
        var result = new SlideAnimationResult();
        if (slideRoot == null) return result;
        var states = result.Shapes;

        // Seed every slide shape (group children included) with its
        // authored visibility, so untouched hidden shapes stay hidden.
        var spTree = slideRoot.Element(P + "cSld")?.Element(P + "spTree");
        if (spTree != null)
            foreach (var shape in spTree.Descendants().Where(e =>
                         e.Name.LocalName is "sp" or "pic" or "grpSp"
                             or "cxnSp" or "graphicFrame"))
            {
                if (ShapeId(shape) is not int id || states.ContainsKey(id))
                    continue;
                int paras = shape.Element(P + "txBody")
                                ?.Elements(A + "p").Count() ?? 0;
                bool hidden = AuthoredHidden(shape);
                states[id] = new ShapeFinalState
                {
                    Visible = !hidden,
                    ParagraphCount = paras,
                    HiddenParagraphs = hidden
                        ? new HashSet<int>(Enumerable.Range(0, paras))
                        : new HashSet<int>()
                };
            }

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

        var presets = timing.Descendants(P + "cTn")
            .Where(c => c.Attribute("presetClass") != null && !InPreset(c))
            .ToList();

        // Count + describe every outermost preset effect, wherever it
        // lives (main or trigger sequence); collapse a consecutive
        // paragraph-build run into the one pane item it represents.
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

        ShapeFinalState StateFor(int spid)
        {
            if (!states.TryGetValue(spid, out var st))
                states[spid] = st = new ShapeFinalState();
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
            else st.Visible = false;
        }

        void ApplyMotion(int spid, XElement animMotion)
        {
            if (MotionOffsetPt(animMotion, slideWidthPt, slideHeightPt)
                    is not { } off) return;
            var st = StateFor(spid);
            st.OffsetXPt += off.X;
            st.OffsetYPt += off.Y;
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
                bool? endVisible = null;
                if (info.PresetClass is "entr" or "exit")
                {
                    // Last held visibility set for this target wins
                    // over the class (Appear/Disappear carry one).
                    // An unheld set reverts at effect end, so it
                    // must not override the class.
                    foreach (var set in node.Descendants(P + "set"))
                        if (VisibilitySet(set) is { Held: true } vs
                            && vs.Spid == spid)
                            endVisible = vs.Visible;
                    endVisible ??= info.PresetClass == "entr";
                }
                if (endVisible is bool vis)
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
///    AnimationCount but not applied (they only run when clicked),
///    and emphasis scale/rotation/colour end states are not applied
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
/// Only a file that is not a readable presentation at all — not a zip,
/// no ppt/presentation.xml, or zero slides — throws
/// <see cref="InvalidDataException"/>. Zip-bomb guards cap the entry
/// count and total/per-entry uncompressed sizes.
/// </summary>
public static class PptxService
{
    // Zip safety caps: generous for real decks, fatal for zip bombs.
    private const int MaxEntries = 2000;
    private const long MaxTotalUncompressed = 512L * 1024 * 1024;
    private const long MaxEntryUncompressed = 128L * 1024 * 1024;
    private const long MaxXmlBytes = 32L * 1024 * 1024;
    private const int MaxSlides = 1000;
    private const int WeakPcMaxImageWidth = 1600;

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
            int animations = 0;

            foreach (string slidePath in slidePaths)
            {
                var page = pdf.AddPage();
                page.Width = XUnit.FromPoint(slideWidthPt);
                page.Height = XUnit.FromPoint(slideHeightPt);
                using var gfx = XGraphics.FromPdfPage(page);
                gfx.DrawRectangle(XBrushes.White, 0, 0, slideWidthPt, slideHeightPt);
                try
                {
                    animations += renderer.RenderSlide(
                        gfx, slidePath, slideWidthPt, slideHeightPt);
                }
                catch
                {
                    // One corrupt slide must not lose the whole deck:
                    // it stays as the blank page drawn above.
                }
            }

            using var ms = new MemoryStream();
            pdf.Save(ms, closeStream: false);
            return new PptxConversion
            {
                PdfBytes = ms.ToArray(),
                SlideCount = slidePaths.Count,
                AnimationCount = animations
            };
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

    private static string? RelatedPart(
        Dictionary<string, ZipArchiveEntry> parts, string ownerPart,
        string typeSuffix)
    {
        foreach (var (_, (part, type)) in RelationshipsTyped(parts, ownerPart))
            if (type.EndsWith(typeSuffix, StringComparison.OrdinalIgnoreCase))
                return part;
        return null;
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

    // ── Per-deck renderer (holds the font cache) ─────────────────────

    private sealed class SlideRenderer
    {
        private readonly Dictionary<string, ZipArchiveEntry> _parts;
        private readonly bool _weakPc;
        private readonly Dictionary<(string Family, double Size, bool Bold, bool Italic), XFont>
            _fonts = new();
        private readonly Dictionary<string, SlideContext> _contexts = new();
        private SlideContext _ctx = new();
        // Animation final state for the slide tree being drawn.
        // Master/layout trees never apply it: timing targets slide
        // shape ids, and master shapes may reuse the same ids.
        private Dictionary<int, PptxAnimationLogic.ShapeFinalState>
            _animShapes = new();
        private bool _applyAnim;

        public SlideRenderer(Dictionary<string, ZipArchiveEntry> parts, bool weakPc)
        {
            _parts = parts;
            _weakPc = weakPc;
        }

        private SlideContext ContextFor(string slidePath)
        {
            if (_contexts.TryGetValue(slidePath, out var cached)) return cached;
            var ctx = new SlideContext();
            ctx.LayoutPath = RelatedPart(_parts, slidePath, "/slideLayout");
            if (ctx.LayoutPath != null)
            {
                ctx.LayoutDoc = ReadXml(_parts, ctx.LayoutPath);
                ctx.MasterPath = RelatedPart(_parts, ctx.LayoutPath, "/slideMaster");
            }
            ctx.MasterPath ??= RelatedPart(_parts, "ppt/presentation.xml", "/slideMaster")
                ?? _parts.Keys.FirstOrDefault(k =>
                    k.StartsWith("ppt/slideMasters/", StringComparison.OrdinalIgnoreCase)
                    && k.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
            if (ctx.MasterPath != null)
            {
                ctx.MasterDoc = ReadXml(_parts, ctx.MasterPath);
                var clrMap = ctx.MasterDoc?.Root?.Element(P + "clrMap");
                if (clrMap != null)
                    foreach (var attr in clrMap.Attributes())
                        ctx.ClrMap[attr.Name.LocalName] = attr.Value;
                ctx.TxStyles = ctx.MasterDoc?.Root?.Element(P + "txStyles");
                string? themePath = RelatedPart(_parts, ctx.MasterPath, "/theme")
                    ?? _parts.Keys.FirstOrDefault(k =>
                        k.StartsWith("ppt/theme/", StringComparison.OrdinalIgnoreCase)
                        && k.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
                if (themePath != null)
                    ctx.Theme = ParseTheme(ReadXml(_parts, themePath));
            }
            ctx.LayoutPlaceholders = PlaceholdersOf(ctx.LayoutDoc);
            ctx.MasterPlaceholders = PlaceholdersOf(ctx.MasterDoc);
            _contexts[slidePath] = ctx;
            return ctx;
        }

        /// <summary>Draw one slide; returns its preset-animation count.</summary>
        public int RenderSlide(XGraphics gfx, string slidePath,
                               double slideWidthPt, double slideHeightPt)
        {
            var doc = ReadXml(_parts, slidePath);
            var root = doc?.Root;
            if (root == null) return 0;
            _ctx = ContextFor(slidePath);

            var anim = PptxAnimationLogic.Resolve(
                root, slideWidthPt, slideHeightPt);
            _animShapes = anim.Shapes;

            DrawBackground(gfx, root, slideWidthPt, slideHeightPt);

            bool showMaster = !string.Equals(
                (string?)root.Attribute("showMasterSp"), "0",
                StringComparison.OrdinalIgnoreCase);
            bool layoutShowMaster = !string.Equals(
                (string?)_ctx.LayoutDoc?.Root?.Attribute("showMasterSp"), "0",
                StringComparison.OrdinalIgnoreCase);
            if (showMaster && layoutShowMaster && _ctx.MasterDoc != null
                && _ctx.MasterPath != null)
                DrawShapeTree(gfx, _ctx.MasterDoc, _ctx.MasterPath,
                              skipPlaceholders: true,
                              applyAnimationFinalState: false);
            if (showMaster && _ctx.LayoutDoc != null && _ctx.LayoutPath != null)
                DrawShapeTree(gfx, _ctx.LayoutDoc, _ctx.LayoutPath,
                              skipPlaceholders: true,
                              applyAnimationFinalState: false);
            DrawShapeTree(gfx, doc!, slidePath, skipPlaceholders: false,
                          applyAnimationFinalState: true);
            return anim.EffectCount;
        }

        private void DrawShapeTree(XGraphics gfx, XDocument doc, string partPath,
                                   bool skipPlaceholders,
                                   bool applyAnimationFinalState)
        {
            _applyAnim = applyAnimationFinalState;
            var spTree = doc.Root?.Element(P + "cSld")?.Element(P + "spTree");
            if (spTree == null) return;
            var rels = Relationships(_parts, partPath);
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
                    // Skip the broken shape, keep the rest of the slide.
                }
            }
        }

        private void DrawBackground(XGraphics gfx, XElement slideRoot,
                                    double w, double h)
        {
            // Slide bg wins, then layout, then master (PowerPoint order).
            foreach (var (doc, path) in new[]
                     {
                         ((XDocument?)null, (string?)null),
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
                    ? Relationships(_parts, owner)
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
                byte[]? bytes = ReadPart(_parts, media, MaxEntryUncompressed);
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

        private bool DrawImageBytes(XGraphics gfx, byte[] bytes,
                                    PptxLogic.PptxRect rect)
        {
            if (_weakPc) bytes = DownscaleIfWide(bytes) ?? bytes;
            try
            {
                using var image = XImage.FromStream(() => new MemoryStream(bytes));
                gfx.DrawImage(image, rect.X, rect.Y, rect.Width, rect.Height);
                return true;
            }
            catch
            {
                byte[]? png = ReencodePng(bytes, _weakPc ? WeakPcMaxImageWidth : 0);
                if (png == null) return false;
                try
                {
                    using var image = XImage.FromStream(() => new MemoryStream(png));
                    gfx.DrawImage(image, rect.X, rect.Y, rect.Width, rect.Height);
                    return true;
                }
                catch { return false; }
            }
        }

        private void DrawShape(XGraphics gfx, XElement shape,
                               Dictionary<string, string> rels,
                               PptxLogic.PptxTransform transform)
        {
            // Animation final state (slide tree only): exited or
            // authored-hidden shapes are not drawn; a motion path
            // shifts the shape — for a group the shift rides the
            // transform into its children. Master/layout shapes only
            // honour authored-hidden (cNvPr @hidden).
            PptxAnimationLogic.ShapeFinalState? animState = null;
            if (shape.Name.LocalName != "AlternateContent")
            {
                if (_applyAnim
                    && PptxAnimationLogic.ShapeId(shape) is int shapeId
                    && _animShapes.TryGetValue(shapeId, out animState))
                {
                    if (!animState.Visible) return;
                    if (animState.OffsetXPt != 0 || animState.OffsetYPt != 0)
                        transform = new PptxLogic.PptxTransform(
                            transform.Sx, transform.Sy,
                            transform.Tx + animState.OffsetXPt,
                            transform.Ty + animState.OffsetYPt);
                }
                else if (PptxAnimationLogic.AuthoredHidden(shape))
                    return;
            }
            switch (shape.Name.LocalName)
            {
                case "grpSp":
                    DrawGroup(gfx, shape, rels, transform);
                    break;
                case "pic":
                    DrawPicture(gfx, shape, rels, transform);
                    break;
                case "sp":
                case "cxnSp":
                    DrawAutoshape(gfx, shape, rels, transform,
                        animState is { HiddenParagraphs.Count: > 0 }
                            ? animState.HiddenParagraphs : null);
                    break;
                case "graphicFrame":
                    DrawGraphicFrame(gfx, shape, rels, transform);
                    break;
                case "AlternateContent":
                    // SmartArt/diagram fallback carries plain shapes.
                    var fallback = shape.Elements()
                        .FirstOrDefault(e => e.Name.LocalName == "Fallback");
                    if (fallback != null)
                        foreach (var child in fallback.Elements())
                            DrawShape(gfx, child, rels, transform);
                    break;
            }
        }

        private void DrawGraphicFrame(XGraphics gfx, XElement frame,
                                      Dictionary<string, string> rels,
                                      PptxLogic.PptxTransform transform)
        {
            var xfrmEl = frame.Element(P + "xfrm");
            if (Xfrm(xfrmEl) is not { } xf) return;
            var rect = transform.MapRect(xf.Rect);
            var tbl = frame.Descendants(A + "tbl").FirstOrDefault();
            if (tbl != null) { DrawTable(gfx, tbl, rect); return; }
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
        }

        private void DrawTable(XGraphics gfx, XElement tbl,
                               PptxLogic.PptxRect rect)
        {
            var cols = tbl.Element(A + "tblGrid")?.Elements(A + "gridCol")
                .Select(c => PptxLogic.EmuToPt(Num(c.Attribute("w")) ?? 0))
                .ToList() ?? new();
            var rows = tbl.Elements(A + "tr").ToList();
            if (cols.Count == 0 || rows.Count == 0) return;
            double totalW = cols.Sum(), totalH = rows.Sum(
                r => PptxLogic.EmuToPt(Num(r.Attribute("h")) ?? 0));
            if (totalW <= 0 || totalH <= 0) return;
            double y = rect.Y;
            foreach (var row in rows)
            {
                double rowH = PptxLogic.EmuToPt(Num(row.Attribute("h")) ?? 0)
                              / totalH * rect.Height;
                double x = rect.X;
                var cells = row.Elements(A + "tc").ToList();
                for (int i = 0; i < cells.Count && i < cols.Count; i++)
                {
                    double colW = cols[i] / totalW * rect.Width;
                    var cellRect = new PptxLogic.PptxRect(x, y, colW, rowH);
                    var tcPr = cells[i].Element(A + "tcPr");
                    if (FillColor(tcPr, _ctx) is XColor fill)
                        gfx.DrawRectangle(new XSolidBrush(fill),
                            cellRect.X, cellRect.Y, cellRect.Width, cellRect.Height);
                    gfx.DrawRectangle(new XPen(XColors.Gray, 0.5),
                        cellRect.X, cellRect.Y, cellRect.Width, cellRect.Height);
                    var txBody = cells[i].Element(A + "txBody");
                    if (txBody != null) DrawText(gfx, txBody, cellRect, 1, null);
                    x += colW;
                }
                y += rowH;
            }
        }

        private void DrawGroup(XGraphics gfx, XElement group,
                               Dictionary<string, string> rels,
                               PptxLogic.PptxTransform transform)
        {
            var xfrm = group.Element(P + "grpSpPr")?.Element(A + "xfrm");
            var child = transform;
            if (Xfrm(xfrm) is { } g)
            {
                var chOff = xfrm!.Element(A + "chOff");
                var chExt = xfrm.Element(A + "chExt");
                var chRect = new PptxLogic.PptxRect(
                    PptxLogic.EmuToPt(Num(chOff?.Attribute("x")) ?? 0),
                    PptxLogic.EmuToPt(Num(chOff?.Attribute("y")) ?? 0),
                    PptxLogic.EmuToPt(Num(chExt?.Attribute("cx")) ?? 0),
                    PptxLogic.EmuToPt(Num(chExt?.Attribute("cy")) ?? 0));
                child = transform.ComposeGroup(g.Rect, chRect);
            }
            // With no usable group xfrm we still recurse, ignoring the
            // transform, rather than dropping the whole group.
            foreach (var shape in group.Elements())
            {
                if (shape.Name.LocalName == "grpSpPr") continue;
                try { DrawShape(gfx, shape, rels, child); }
                catch { /* skip broken child */ }
            }
        }

        private void DrawPicture(XGraphics gfx, XElement pic,
                                 Dictionary<string, string> rels,
                                 PptxLogic.PptxTransform transform)
        {
            var spPr = pic.Element(P + "spPr");
            var xfOpt = Xfrm(spPr?.Element(A + "xfrm"));
            if (xfOpt == null && IsPlaceholder(pic))
            {
                var inherited = InheritedPlaceholder(_ctx, pic);
                xfOpt = Xfrm(inherited?.Element(P + "spPr")?.Element(A + "xfrm"));
            }
            if (xfOpt is not { } xf) return;
            var rect = transform.MapRect(xf.Rect);
            if (rect.Width <= 0 || rect.Height <= 0) return;

            bool isVideo = pic.Descendants().Any(e =>
                e.Name.LocalName is "videoFile" or "audioFile")
                || PlaceholderKey(pic).Type == "media";
            string? embed = (string?)pic
                .Element(P + "blipFill")?.Element(A + "blip")
                ?.Attribute(R + "embed");
            byte[]? bytes = null;
            if (embed != null && rels.TryGetValue(embed, out string? mediaPart))
                bytes = ReadPart(_parts, mediaPart, MaxEntryUncompressed);

            WithRotation(gfx, rect, xf.RotationDeg, () =>
            {
                bool drawn = bytes is { Length: > 0 }
                             && DrawImageBytes(gfx, bytes, rect);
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

        private void DrawAutoshape(XGraphics gfx, XElement shape,
                                   Dictionary<string, string> rels,
                                   PptxLogic.PptxTransform transform,
                                   IReadOnlySet<int>? hiddenParagraphs = null)
        {
            var spPr = shape.Element(P + "spPr");
            XElement? inherited = IsPlaceholder(shape)
                ? InheritedPlaceholder(_ctx, shape) : null;
            var xfOpt = Xfrm(spPr?.Element(A + "xfrm"))
                        ?? Xfrm(inherited?.Element(P + "spPr")
                                    ?.Element(A + "xfrm"));
            if (xfOpt is not { } xf) return;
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
            if (isPlaceholder && !hasText && fill == null) return;

            WithRotation(gfx, rect, xf.RotationDeg, () =>
            {
                // Picture-filled shape (common for designed backgrounds).
                string? blipEmbed = (string?)spPr?.Element(A + "blipFill")
                    ?.Element(A + "blip")?.Attribute(R + "embed");
                bool pictureFilled = false;
                if (blipEmbed != null
                    && rels.TryGetValue(blipEmbed, out string? mediaPart))
                {
                    byte[]? bytes = ReadPart(_parts, mediaPart,
                                             MaxEntryUncompressed);
                    if (bytes is { Length: > 0 })
                        pictureFilled = DrawImageBytes(gfx, bytes, rect);
                }
                if (!pictureFilled)
                    DrawPreset(gfx, preset, rect, xf.FlipH, xf.FlipV,
                               fill, lineColor, lineWidth);
                if (txBody != null)
                    DrawText(gfx, txBody, rect, Math.Abs(transform.Sy),
                             new TextDefaults(shape, inherited, _ctx),
                             hiddenParagraphs);
            });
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

        private static void DrawPreset(XGraphics gfx, string preset,
                                       PptxLogic.PptxRect r, bool flipH, bool flipV,
                                       XColor? fill, XColor? line, double lineWidth)
        {
            if (r.Width < 0 || r.Height < 0) return;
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
                              IReadOnlySet<int>? hiddenParagraphs = null)
        {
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
            double lIns = PptxLogic.EmuToPt(BodyNum("lIns") ?? 91440);
            double rIns = PptxLogic.EmuToPt(BodyNum("rIns") ?? 91440);
            double tIns = PptxLogic.EmuToPt(BodyNum("tIns") ?? 45720);
            double bIns = PptxLogic.EmuToPt(BodyNum("bIns") ?? 45720);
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
                                    scale, lnReduction);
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
                                     double lnReduction = 0)
        {
            var pPr = para.Element(A + "pPr");
            int level = (int)(Num(pPr?.Attribute("lvl")) ?? 0);
            var lvlStyle = defaults?.LevelStyle(level);
            string align = (string?)pPr?.Attribute("algn")
                           ?? (string?)lvlStyle?.Attribute("algn") ?? "l";
            double marL = PptxLogic.EmuToPt(
                Num(pPr?.Attribute("marL"))
                ?? Num(lvlStyle?.Attribute("marL")) ?? 0);
            double indent = PptxLogic.EmuToPt(
                Num(pPr?.Attribute("indent"))
                ?? Num(lvlStyle?.Attribute("indent")) ?? 0);
            var lnSpc = pPr?.Element(A + "lnSpc")
                        ?? lvlStyle?.Element(A + "lnSpc");
            double? lnSpcPct = Num(lnSpc?.Element(A + "spcPct")
                ?.Attribute("val"));
            // Fixed line spacing (spcPts) overrides percentage.
            double? lnSpcFixed = SpcPtsValue(lnSpc);
            if (lnSpcFixed > 0)
                lnSpcPct = null;
            double spaceBefore = SpcPts(pPr?.Element(A + "spcBef")
                ?? lvlStyle?.Element(A + "spcBef"));
            double spaceAfter = SpcPts(pPr?.Element(A + "spcAft")
                ?? lvlStyle?.Element(A + "spcAft"));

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

        private static byte[]? DownscaleIfWide(byte[] bytes)
        {
            try
            {
                using var bitmap = SKBitmap.Decode(bytes);
                if (bitmap == null || bitmap.Width <= WeakPcMaxImageWidth)
                    return null;
                return ReencodePng(bytes, WeakPcMaxImageWidth);
            }
            catch { return null; }
        }

        /// <summary>Decode any SkiaSharp-supported image and re-encode as
        /// PNG, optionally capping the width. Null when undecodable.</summary>
        private static byte[]? ReencodePng(byte[] bytes, int maxWidth)
        {
            try
            {
                using var bitmap = SKBitmap.Decode(bytes);
                if (bitmap == null) return null;
                SKBitmap source = bitmap;
                SKBitmap? resized = null;
                try
                {
                    if (maxWidth > 0 && bitmap.Width > maxWidth)
                    {
                        int h = Math.Max(1, (int)Math.Round(
                            bitmap.Height * (double)maxWidth / bitmap.Width));
                        resized = bitmap.Resize(
                            new SKImageInfo(maxWidth, h),
                            new SKSamplingOptions(SKCubicResampler.Mitchell));
                        if (resized != null) source = resized;
                    }
                    using var image = SKImage.FromBitmap(source);
                    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                    return data?.ToArray();
                }
                finally { resized?.Dispose(); }
            }
            catch { return null; }
        }
    }
}
