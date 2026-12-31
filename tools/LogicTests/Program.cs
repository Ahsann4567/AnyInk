using System.IO.Compression;
using System.Xml.Linq;
using AhsAnnotate.Models;
using AhsAnnotate.Services;
using AhsAnnotate.Foundation;

// Headless assertions for pure logic. Exit 1 on first failure count > 0.
int failures = 0;
void Check(bool ok, string name)
{
    if (!ok) { failures++; Console.WriteLine($"FAIL: {name}"); }
    else Console.WriteLine($"ok: {name}");
}
void Eq(double actual, double expected, string name) =>
    Check(Math.Abs(actual - expected) < 1e-9, $"{name} (got {actual}, want {expected})");

// ----- Slide-changer continuity: portrait A4 at Fit Width -----
// A4 = 595x842 pt. Viewport 1920x1080: Fit Width scale = 1920/595,
// scaled height ~2717 > viewport, so only part of the page shows.
double vw = 1920, vh = 1080, a4w = 595, a4h = 842;
var (scale, fitX, fitY) = ViewGeometry.FitWidth(vw, vh, a4w, a4h, 0.15, 9);
Eq(fitX, 0, "A4 Fit Width x flush");
Eq(fitY, 0, "A4 Fit Width top flush");
double scaledH = a4h * scale;
Check(scaledH > vh, "A4 scaled taller than viewport");

// Next: top of next page flush with viewport top — nothing skipped.
Eq(ViewGeometry.ContinuationOffsetY(vh, a4h, scale, +1), 0,
   "next lands flush at top");
// Previous: bottom of previous page flush with viewport bottom.
double prevY = ViewGeometry.ContinuationOffsetY(vh, a4h, scale, -1);
Eq(prevY + scaledH, vh, "prev lands flush at bottom (no gap)");
// Symmetric round trip: bottom of page N -> next top -> prev bottom.
Eq(prevY, vh - scaledH, "prev offset exact");
// Old behaviour (keep offset) would have hidden the next page's top:
// from bottom-flush offset, kept offset != 0.
Check(vh - scaledH != 0, "kept-offset landing would gap (regression guard)");

// Different next-page height (mixed sizes) still flush.
Eq(ViewGeometry.ContinuationOffsetY(vh, 1200, scale, +1), 0,
   "taller next page flush top");
Eq(ViewGeometry.ContinuationOffsetY(vh, 1200, scale, -1) + 1200 * scale, vh,
   "taller prev page flush bottom");

// Short page (landscape slide fits height): centred both ways.
double slideScale = vw / 960; // 960x540 slide at fit width
Eq(ViewGeometry.ContinuationOffsetY(vh, 540, slideScale, +1),
   ViewGeometry.ContinuationOffsetY(vh, 540, slideScale, -1),
   "short page centred either direction");
Eq(ViewGeometry.ContinuationOffsetY(vh, 540, slideScale, +1), 0,
   "exact-fit slide flush");

// Entry direction: adjacent = continuation, jump = top, stay = 0.
Check(ViewGeometry.EntryDirectionFor(3, 4) == 1, "step next");
Check(ViewGeometry.EntryDirectionFor(3, 2) == -1, "step prev");
Check(ViewGeometry.EntryDirectionFor(3, 9) == 1, "jump forward to top");
Check(ViewGeometry.EntryDirectionFor(9, 3) == 1, "jump backward to top");
Check(ViewGeometry.EntryDirectionFor(3, 3) == 0, "stay put");

// Clamp still guards the landing (no blank beyond edges).
var (_, clampedY) = ViewGeometry.ClampOffset(vw, vh, a4w, a4h, scale, 0, prevY);
Eq(clampedY, prevY, "prev landing inside clamp range");

// ----- Front five palette -----
var defaults = InkPalette.NormalizePalette(null);
Check(defaults.Count == 5, "five slots");
Check(defaults[0] == "#FFFFFFFF" && defaults[1] == "#FFFACC15" &&
      defaults[2] == "#FF22C55E" && defaults[3] == "#FFEC4899" &&
      defaults[4] == "#FF3B82F6", "defaults white/yellow/green/pink/blue");
var custom = InkPalette.NormalizePalette(
    new[] { "#112233", "junk", "#FF0000" });
Check(custom[0] == "#FF112233", "custom slot kept canonical");
Check(custom[1] == defaults[1], "invalid slot falls back to its default");
Check(custom[2] == "#FFFF0000", "short hex canonicalised");
Check(custom[3] == defaults[3] && custom[4] == defaults[4],
      "missing slots default");
Check(InkPalette.SlotOf(defaults, "#facc15") == 1, "slot lookup");
Check(InkPalette.SlotOf(defaults, "#123456") == -1, "non-slot colour");
Check(InkPalette.NormalizeSlot(9) == 4 && InkPalette.NormalizeSlot(-2) == 0,
      "slot clamp");
// Palette separation: custom pick never touches main five; only an
// explicitly armed slot changes, and only that slot.
var pal = InkPalette.NormalizePalette(null);
Check(!InkPalette.ApplyPick(pal, null, "#FF8B5CF6"),
      "custom pick does not change palette");
Check(pal.SequenceEqual(defaults), "main five untouched by custom pick");
Check(InkPalette.ApplyPick(pal, 2, "#FF123456"), "armed slot edit applies");
Check(pal[2] == "#FF123456" && pal[0] == defaults[0] &&
      pal[1] == defaults[1] && pal[3] == defaults[3] &&
      pal[4] == defaults[4], "only armed slot changed");
Check(!InkPalette.ApplyPick(pal, 9, "#FF000000"), "invalid slot ignored");

// ----- Per-tool thickness -----
Eq(InkPalette.ClampPenThickness(0), InkPalette.PenThicknessMin, "pen min");
Eq(InkPalette.ClampPenThickness(99), InkPalette.PenThicknessMax, "pen max");
Eq(InkPalette.ClampPenThickness(double.NaN),
   InkPalette.PenThicknessDefault, "pen NaN default");
Eq(InkPalette.ClampHighlighterThickness(1),
   InkPalette.HighlighterThicknessMin, "highlighter min");
Eq(InkPalette.ClampHighlighterThickness(99),
   InkPalette.HighlighterThicknessMax, "highlighter max");
Check(InkPalette.HighlighterThicknessDefault == 20,
      "highlighter default = shifted small preset");
// Front three presets 1/2/3, default middle 2, same every pen.
Check(InkPalette.PenThicknessPresets.SequenceEqual(
        new[] { 1.0, 2.0, 3.0 }), "pen presets front three 1/2/3");
Check(InkPalette.PenThicknessPresets[1] == InkPalette.PenThicknessDefault,
      "default is the middle preset 2");
Check(InkPalette.PenThicknessDefault == 2.0,
      "pen default 2.0 for every brush/pen");
Check(Enum.GetValues<PenType>().All(t =>
        PenTypeInfo.Of(t).WidthFactor == 1.0),
      "no pen-type thickness multiplier");
Check(Enum.GetValues<PenType>().Length == 8,
      "pen set: Fountain/Brush/Pencil/Marker + Hard/Bamboo/Texture/Magic");
Check(!PenTypeInfo.Of(PenType.Hard).PressureSensitive,
      "hard pen uniform, no pressure");
Check(InkGeometry.WidthScale(0.2, InkProfile.Hard) ==
      InkGeometry.WidthScale(0.9, InkProfile.Hard),
      "hard width ignores pressure");
Check(InkGeometry.HalfWidthAt(3, 0.7, InkProfile.Texture, 10, 50) ==
      InkGeometry.HalfWidthAt(3, 0.7, InkProfile.Texture, 10, 50),
      "texture grain deterministic in arc");
Check(InkGeometry.HalfWidthAt(3, 0.7, InkProfile.Magic, 5, 50) !=
      InkGeometry.HalfWidthAt(3, 0.7, InkProfile.Magic, 8, 50),
      "magic width pulses along arc");
Check(new Stroke { Pen = PenType.Bamboo }.Profile == InkProfile.Bamboo,
      "bamboo stroke maps to bamboo profile");
Check(InkPalette.HighlighterThicknessPresets.SequenceEqual(
        new[] { 20.0, 36.0, 54.0 }), "highlighter presets unchanged");
Check(InkPalette.MatchingPresetIndex(InkPalette.PenThicknessPresets, 1.0) == 0,
      "small circle 1");
Check(InkPalette.MatchingPresetIndex(InkPalette.PenThicknessPresets, 2.0) == 1,
      "medium circle 2.0 = default");
Check(InkPalette.MatchingPresetIndex(InkPalette.PenThicknessPresets, 3.0) == 2,
      "large circle 3");
// One-time migration: saved shifted-up default 4.5 resets once,
// deliberate values and already-migrated 4.5 stay.
Check(new InkSettings { PenThickness = 4.5 }
        .ApplyPenDefaultRestore().PenThickness == 2.0,
      "pre-v0.7.4 thickness resets once to fixed 2.0");
Check(new InkSettings { PenThickness = 9.0,
        FixedThicknessPresets = true, ThicknessPresets123 = true }
        .ApplyPenDefaultRestore().PenThickness == 9.0,
      "slider choice after 1/2/3 migration kept");
// 1/2/3 migration: old-preset saves reset once to middle 2,
// shared by every pen/brush; slider inside still gives more/less.
{
    var old = new InkSettings { PenThickness = 2.5,
        FixedThicknessPresets = true }.ApplyPenDefaultRestore();
    Check(old.PenThickness == 2.0 && old.ThicknessPresets123,
          "old 2.5 preset resets once to middle 2");
    Check(Enum.GetValues<PenType>().All(t => old.ThicknessFor(t) == 2.0),
          "migrated 2 same for every pen/brush");
    old.SetThicknessFor(PenType.Brush, 3.0);
    Check(Enum.GetValues<PenType>().All(t => old.ThicknessFor(t) == 3.0),
          "front-three choice same for every pen/brush");
    old.SetThicknessFor(PenType.Pencil, 0.7);
    Check(Enum.GetValues<PenType>().All(t => old.ThicknessFor(t) == 0.7),
          "slider more/less same for every pen/brush");
}
Check(InkPalette.MatchingPresetIndex(
        InkPalette.HighlighterThicknessPresets, 36.0) == 1,
      "highlighter preset match");
Check(InkPalette.PreviewDotDiameter(0.8) >= 3 &&
      InkPalette.PreviewDotDiameter(32) <= 38 &&
      InkPalette.PreviewDotDiameter(5) > InkPalette.PreviewDotDiameter(2),
      "preview dot grows, clamped");

// ----- Toolbar zoom +/-: 1% click, press-hold accelerates -----
Eq(ZoomStepLogic.ClickTargetPercent(100, +1), 101, "zoom click +1pt label");
Eq(ZoomStepLogic.ClickTargetPercent(100, -1), 99, "zoom click -1pt label");
Eq(ZoomStepLogic.ClickTargetPercent(250.4, +1), 251, "zoom click from fractional");
Eq(ZoomStepLogic.ClickFactor(100, +1), 1.01, "zoom click factor 100->101");
Eq(ZoomStepLogic.ClickFactor(200, -1), 199.0 / 200, "zoom click factor 200->199");
Check(ZoomStepLogic.HoldDelayMs >= 250 && ZoomStepLogic.HoldDelayMs <= 500,
      "zoom hold delay before repeat");
Check(ZoomStepLogic.HoldIntervalMs(0) > ZoomStepLogic.HoldIntervalMs(5) &&
      ZoomStepLogic.HoldIntervalMs(5) > ZoomStepLogic.HoldIntervalMs(20),
      "zoom hold interval accelerates");
Eq(ZoomStepLogic.HoldIntervalMs(1000), 16, "zoom hold interval floor");
Check(ZoomStepLogic.HoldRelativeStep(0) < ZoomStepLogic.HoldRelativeStep(10),
      "zoom hold step grows");
Eq(ZoomStepLogic.HoldRelativeStep(1000), 0.05, "zoom hold step capped");
Check(ZoomStepLogic.HoldFactor(+1, 0) > 1 &&
      ZoomStepLogic.HoldFactor(-1, 0) < 1, "zoom hold direction");
{
    // Opposite-button suppression: press In (stepped), second
    // finger presses Out (ignored). Either release order: both
    // Clicks swallowed, neither consumes the other's suppression
    // (the shared-flag bug double-stepped the first button).
    var sup = new ZoomClickSuppression();
    int genIn = sup.Press(+1);
    int genOut = sup.Press(-1);
    Check(sup.ConsumeClick(-1), "zoom opposite click suppressed");
    Check(sup.ConsumeClick(+1),
          "zoom held click still suppressed after opposite");
    Check(!sup.ConsumeClick(+1) && !sup.ConsumeClick(-1),
          "zoom keyboard clicks never suppressed");
    // Deferred clear of an old press must not erase a newer one.
    var sup2 = new ZoomClickSuppression();
    int oldGen = sup2.Press(+1);
    sup2.Press(+1);
    sup2.Clear(+1, oldGen);
    Check(sup2.ConsumeClick(+1),
          "zoom stale clear keeps newer suppression");
    var sup3 = new ZoomClickSuppression();
    int g = sup3.Press(-1);
    sup3.Clear(-1, g);
    Check(!sup3.ConsumeClick(-1),
          "zoom released-outside clear frees keyboard click");
    _ = genIn; _ = genOut;
}

// ----- Screen button alignment: same centre, clamped -----
{
    var (mx, my) = ChromeLogic.ToolbarMarginForButtonCentre(
        500, 1000, 272, 28, 850, 56, 1920, 1080);
    Eq(mx + 272, 500, "screen button centre X preserved");
    Eq(my + 28, 1000, "screen button centre Y preserved");
    var (cx, cy) = ChromeLogic.ToolbarMarginForButtonCentre(
        100, 1070, 272, 28, 850, 56, 1920, 1080);
    Eq(cx, 0, "screen toolbar clamped left edge");
    Eq(cy, 1080 - 56, "screen toolbar clamped bottom edge");
    // Repeated toggles: identical inputs, identical margin
    // (the rise bug fed the previous margin into the measure).
    for (int i = 0; i < 5; i++)
    {
        var (rx, ry) = ChromeLogic.ToolbarMarginForButtonCentre(
            500, 1000, 272, 28, 850, 56, 1920, 1080);
        Check(rx == mx && ry == my, "screen margin stable toggle " + i);
    }
}

// ----- Dock labels: thickness pt, colour none, Undo/Redo names -----
Check(DockLogic.ThicknessLabel(1) == "1 pt", "thickness label 1 pt");
Check(DockLogic.ThicknessLabel(2) == "2 pt", "thickness label 2 pt");
Check(DockLogic.ThicknessLabel(3) == "3 pt", "thickness label 3 pt");
Check(DockLogic.ThicknessLabel(2.4) == "2.4 pt", "thickness label slider pt");
Check(DockLogic.LabelFor("ThicknessBtn1", "Thickness", null) == "",
      "thickness never labelled with the word Thickness");
Check(DockLogic.LabelFor("ColourBtn0", "Colour",
        "Front colour — tap to use") == "",
      "colour button has no name label");
Check(DockLogic.LabelFor("UndoBtn", null, "Undo (Ctrl+Z)") == "Undo",
      "undo name label");
Check(DockLogic.LabelFor("RedoBtn", null, "Redo (Ctrl+Y)") == "Redo",
      "redo name label");
// Middle-aligned pill: centre exactly over icon centre.
Check(DockLogic.LabelLeft(200, 110, 900) == 145,
      "label pill centre == icon centre (Highlighter)");
Check(DockLogic.LabelLeft(244, 70, 900) == 209,
      "label pill centre == icon centre (Eraser)");
Check(DockLogic.LabelLeft(20, 110, 900) == 0,
      "label pill clamps at dock left edge");
Check(DockLogic.LabelLeft(890, 110, 900) == 790,
      "label pill clamps at dock right edge");


// ----- Exact slide background colour + sticky page colour -----
// BGRA buffer: background #123456 everywhere, different content in
// the middle, a minority of off-colour edge pixels (anti-aliasing /
// a logo in the corner). Exact sampling must return #FF123456
// itself, never an averaged neighbour.
{
    int W = 200, H = 120, stride = W * 4;
    var px = new byte[stride * H];
    void SetPx(int x, int y, byte r, byte g, byte b, byte a = 255)
    {
        int i = y * stride + x * 4;
        px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = a;
    }
    for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++) SetPx(x, y, 0x12, 0x34, 0x56);
    for (int y = 30; y < 90; y++)
        for (int x = 40; x < 160; x++) SetPx(x, y, 0xFF, 0xFF, 0xFF);
    for (int x = 0; x < 30; x++) SetPx(x, 0, 0xFE, 0xDC, 0xBA); // corner logo strip
    for (int x = 0; x < W; x += 7) SetPx(x, H - 1, 0x10, 0x30, 0x50); // edge noise
    Check(ColorMath.ExactBorderColor(px, W, H, stride) == "#FF123456",
          "exact edge colour, no averaging");
    Check(ColorMath.DominantBorderColor(px, W, H, stride) == "#FF123456",
          "dominant alias is exact too");
    // Dark slide, exact black-ish custom colour.
    for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++) SetPx(x, y, 0x0B, 0x12, 0x20);
    Check(ColorMath.ExactBorderColor(px, W, H, stride) == "#FF0B1220",
          "exact dark slide colour");
    Check(ColorMath.ExactBorderColor(null, 0, 0, 0) == "#FFFFFFFF",
          "empty bitmap falls back to white");
    // Sticky rule preserved: manual colour wins for subsequent pages,
    // before any manual pick the slide colour is used.
    Check(ColorMath.ResolvePageFill(null, "#FF123456") == "#FF123456",
          "no manual pick: slide colour");
    Check(ColorMath.ResolvePageFill("#FFAA0000", "#FF123456") == "#FFAA0000",
          "manual pick sticks over slide colour");
    Check(ColorMath.ResolvePageFill("junk", null) == "#FFFFFFFF",
          "invalid sticky falls back to white");
}

// ----- Lasso selection: point-in-polygon -----
{
    // Concave L-shaped lasso.
    var lasso = new List<InkPoint>
    {
        new(0, 0), new(100, 0), new(100, 40), new(40, 40),
        new(40, 100), new(0, 100)
    };
    Check(LassoGeometry.Contains(lasso, 20, 20), "lasso: inside top bar");
    Check(LassoGeometry.Contains(lasso, 20, 80), "lasso: inside leg");
    Check(!LassoGeometry.Contains(lasso, 80, 80), "lasso: concave notch outside");
    Check(!LassoGeometry.Contains(lasso, 150, 20), "lasso: far outside");
    Check(LassoGeometry.Contains(lasso, 100, 20), "lasso: boundary counts inside");
    Check(LassoGeometry.Area(lasso) == 100 * 40 + 40 * 60, "lasso area");
    Check(!LassoGeometry.Contains(new List<InkPoint> { new(0, 0), new(1, 1) }, 0, 0),
          "degenerate lasso contains nothing");

    Stroke Free(params (double X, double Y)[] pts) => new()
    {
        Kind = ShapeKind.Freehand,
        Points = pts.Select(p => new InkPoint(p.X, p.Y)).ToList()
    };
    var inside = Free((10, 10), (30, 15), (20, 30));
    var crossing = Free((20, 20), (90, 90));       // one end in the notch
    var outside = Free((70, 70), (90, 90));
    var rectIn = new Stroke
    {
        Kind = ShapeKind.Rectangle,
        Points = { new InkPoint(5, 50), new InkPoint(35, 90) }
    };
    var ellipseOut = new Stroke
    {
        Kind = ShapeKind.Ellipse,
        Points = { new InkPoint(55, 55), new InkPoint(95, 95) }
    };
    var picked = LassoGeometry.SelectInside(
        new[] { inside, crossing, outside, rectIn, ellipseOut }, lasso);
    Check(picked.Count == 2 && picked.Contains(inside) && picked.Contains(rectIn),
          "lasso selects fully-inside stroke + shape only");
    var intersectPicked = LassoGeometry.SelectIntersecting(
        new[] { inside, crossing, outside, rectIn, ellipseOut }, lasso);
    Check(intersectPicked.Contains(crossing) &&
          !intersectPicked.Contains(outside),
          "lasso outline-intersecting ink taken, outside left");
    Check(SelectToolModule.LassoSelectsIntersecting &&
          SelectToolModule.RectangleSelectsIntersecting,
          "select: lasso and rectangle both outline-intersecting");
    // Weak-board flavour simulation: drag adopted as touch-owned,
    // then only stylus/mouse moves arrive. Every flavour must feed.
    Check(SelectToolModule.DragMayFeedEveryFlavour("SelectLasso") &&
          SelectToolModule.DragMayFeedEveryFlavour("SelectRect") &&
          SelectToolModule.DragMayFeedEveryFlavour("SelectMove") &&
          !SelectToolModule.DragMayFeedEveryFlavour("Draw"),
          "weak PC: select drag feeds touch/stylus/mouse/raw, ink untouched");
}

// ----- Intelligent identification: synthetic rough shapes -----
{
    List<InkPoint> Rough(IEnumerable<(double X, double Y)> pts, double wobble = 1.6)
    {
        int i = 0;
        return pts.Select(p => new InkPoint(
            p.X + wobble * Math.Sin(i * 1.7), p.Y + wobble * Math.Cos(i++ * 2.3))).ToList();
    }
    IEnumerable<(double, double)> EllipsePts(double cx, double cy, double rx, double ry, int n = 60)
    {
        for (int i = 0; i <= n; i++)
        {
            double t = i * 2 * Math.PI / n;
            yield return (cx + rx * Math.Cos(t), cy + ry * Math.Sin(t));
        }
    }
    IEnumerable<(double, double)> BoxPts(double x0, double y0, double x1, double y1, int per = 16)
    {
        for (int i = 0; i < per; i++) yield return (x0 + (x1 - x0) * i / per, y0);
        for (int i = 0; i < per; i++) yield return (x1, y0 + (y1 - y0) * i / per);
        for (int i = 0; i < per; i++) yield return (x1 - (x1 - x0) * i / per, y1);
        for (int i = 0; i <= per; i++) yield return (x0, y1 - (y1 - y0) * i / per);
    }
    IEnumerable<(double, double)> SegPts((double X, double Y) a, (double X, double Y) b, int n = 18)
    {
        for (int i = 0; i < n; i++)
            yield return (a.X + (b.X - a.X) * i / n, a.Y + (b.Y - a.Y) * i / n);
    }

    var circle = ShapeRecognition.Recognize(Rough(EllipsePts(100, 100, 55, 55)));
    Check(circle?.Kind == ShapeKind.Circle, "rough circle snaps to circle");
    Check(circle is { } c && Math.Abs(c.A.X - 100) < 4 && Math.Abs(c.B.X - c.A.X - 55) < 5,
          "circle centre/radius recovered");

    var ellipse = ShapeRecognition.Recognize(Rough(EllipsePts(120, 80, 90, 38)));
    Check(ellipse?.Kind == ShapeKind.Ellipse, "rough ellipse snaps to ellipse");

    var rect = ShapeRecognition.Recognize(Rough(BoxPts(20, 30, 220, 110)));
    Check(rect?.Kind == ShapeKind.Rectangle, "rough rectangle snaps to rectangle");

    var square = ShapeRecognition.Recognize(Rough(BoxPts(40, 40, 150, 150)));
    Check(square?.Kind == ShapeKind.Square, "rough square snaps to square");
    Check(square is { } sq && Math.Abs((sq.B.X - sq.A.X) - (sq.B.Y - sq.A.Y)) < 0.01,
          "snapped square sides equal");

    var triPts = SegPts((100, 20), (190, 150))
        .Concat(SegPts((190, 150), (10, 150)))
        .Concat(SegPts((10, 150), (100, 20)));
    var triangle = ShapeRecognition.Recognize(Rough(triPts));
    Check(triangle?.Kind == ShapeKind.Triangle, "rough triangle snaps to triangle");

    var line = ShapeRecognition.Recognize(Rough(SegPts((10, 90), (210, 30), 40), 1.2));
    Check(line?.Kind == ShapeKind.Line, "rough straight stroke snaps to line");

    // One-stroke arrow: tail -> tip -> barb end -> tip -> other barb.
    var arrowPts = SegPts((10, 100), (200, 100), 30)
        .Concat(SegPts((200, 100), (165, 78), 10))
        .Concat(SegPts((165, 78), (200, 100), 10))
        .Concat(SegPts((200, 100), (165, 122), 10))
        .Append((165.0, 122.0));
    var arrow = ShapeRecognition.Recognize(Rough(arrowPts, 1.0));
    Check(arrow?.Kind == ShapeKind.Arrow, "one-stroke arrow snaps to arrow");
    Check(arrow is { } ar && Math.Abs(ar.B.X - 200) < 6 && Math.Abs(ar.A.X - 10) < 6,
          "arrow tail/tip recovered");

    // Wavy line and scribble and tiny mark stay freehand.
    var wavy = Enumerable.Range(0, 60)
        .Select(i => new InkPoint(i * 4.0, 100 + 26 * Math.Sin(i * 0.45))).ToList();
    Check(ShapeRecognition.Recognize(wavy) == null, "wavy line not snapped");
    var scribble = Enumerable.Range(0, 80)
        .Select(i => new InkPoint(100 + 60 * Math.Sin(i * 1.3),
                                  100 + 55 * Math.Cos(i * 0.71))).ToList();
    Check(ShapeRecognition.Recognize(scribble) == null, "scribble not snapped");
    Check(ShapeRecognition.Recognize(Rough(EllipsePts(20, 20, 5, 5))) == null,
          "tiny circle (letter o) not snapped");

    // Polyline simplification keeps corners, drops straight-run points.
    var poly = SegPts((0, 0), (100, 0), 25)
        .Concat(SegPts((100, 0), (100, 80), 20)).Append((100.0, 80.0))
        .Select(p => new InkPoint(p.Item1, p.Item2)).ToList();
    var simplified = ShapeRecognition.Simplify(poly, 2.5);
    Check(simplified.Count == 3, "polyline simplifies to its corners");
}

// ----- Numeric keypad logic -----
{
    var (e1, f1) = KeypadLogic.PressDigit("3", fresh: true, '1');
    Check(e1 == "1" && !f1, "keypad first digit replaces current slide");
    var (e2, _) = KeypadLogic.PressDigit(e1, false, '2');
    Check(e2 == "12", "keypad appends digits");
    var (e3, _) = KeypadLogic.PressBackspace(e2, false);
    Check(e3 == "1", "keypad backspace");
    var (e4, _) = KeypadLogic.PressBackspace("7", fresh: true);
    Check(e4 == "", "keypad backspace on fresh entry clears");
    Check(KeypadLogic.PressClear().Entry == "", "keypad clear");
    Check(KeypadLogic.PressDigit("0", false, '5').Entry == "5",
          "keypad leading zero dropped");
    Check(KeypadLogic.TargetPage("12", 40) == 11, "keypad go target");
    Check(KeypadLogic.TargetPage("999", 40) == 39, "keypad go clamps to last");
    Check(KeypadLogic.TargetPage("0", 40) == 0, "keypad go clamps to first");
    Check(KeypadLogic.TargetPage("", 40) == null, "keypad empty stays open");
    Check(KeypadLogic.TargetPage("5", 0) == null, "keypad no pages");
}

// ----- v0.4.0 part C: brush pen, finger writing, tabs, project -----

// Brush dynamics: width follows pressure, ends point, ink opaque.
{
    Check(InkGeometry.WidthScale(0.1, InkProfile.Brush) <
          InkGeometry.WidthScale(0.5, InkProfile.Brush) &&
          InkGeometry.WidthScale(0.5, InkProfile.Brush) <
          InkGeometry.WidthScale(1.0, InkProfile.Brush),
          "brush width grows with pressure");
    Check(InkGeometry.WidthScale(1.0, InkProfile.Brush) >
          InkGeometry.WidthScale(1.0, InkProfile.Standard),
          "brush swells wider than fountain at full pressure");
    // v0.5.9: ALL pen ink 100% opaque — overlap must stay one
    // uniform colour, no transparency/darkening. Only the
    // highlighter is translucent, incl. legacy-file recognition.
    foreach (var pen in Enum.GetValues<PenType>())
    {
        var st = new Stroke { Pen = pen, Opacity = 0.55,
                              PressureSensitive = pen != PenType.Marker };
        Check(st.EffectiveOpacity == 1.0 && !st.IsHighlighterInk,
              $"{pen} ink fully opaque even if stored translucent");
    }
    var hl = new Stroke { Opacity = 0.45, IsHighlighter = true,
                          PressureSensitive = false };
    Check(hl.IsHighlighterInk && hl.EffectiveOpacity == 0.45,
          "PR3 TS-11 highlighter keeps stored opacity");
    var legacyHl = new Stroke { Opacity = 0.45,
                                PressureSensitive = false };
    Check(legacyHl.IsHighlighterInk &&
          legacyHl.EffectiveOpacity == 0.45,
          "PR3 TS-11 legacy highlighter keeps 0.45");
    var legacyPencil = new Stroke { Pen = PenType.Pencil,
        Opacity = 0.75, PressureSensitive = true };
    Check(legacyPencil.EffectiveOpacity == 1.0,
          "legacy translucent pencil repaired to opaque");
    Check(InkGeometry.TaperFactor(0, 6, InkProfile.Brush) < 0.1,
          "brush tip tapers to a point");
    Check(InkGeometry.TaperFactor(100, 6, InkProfile.Brush) == 1.0,
          "brush body full width past taper");
    // Straight constant-pressure stroke: pointed ends, fat middle.
    var pts = Enumerable.Range(0, 41)
        .Select(i => new InkPoint(i * 4.0, 100, 0.6)).ToList();
    var sections = InkGeometry.Sections(pts, 6, InkProfile.Brush);
    Check(sections[0].HalfWidth < sections[20].HalfWidth * 0.25,
          "brush start pointed at constant pressure");
    Check(sections[^1].HalfWidth < sections[20].HalfWidth * 0.25,
          "brush end pointed at constant pressure");
    var outline = InkGeometry.RibbonOutline(pts, 6, InkProfile.Brush);
    Check(outline.Max(o => o.X) > pts[^1].X,
          "brush tip flick extends past last sample");
    // No alpha slices exist any more: brush is one opaque ribbon.
    Check(outline.Count > 4,
          "brush single opaque ribbon outline");
    // Dense straight stroke: outline simplified to a handful of
    // vertices (no per-sample banding seams in the fill), while a
    // real curve keeps its shape points.
    var straight = Enumerable.Range(0, 201)
        .Select(i => new InkPoint(i * 2.0, 50, 0.5)).ToList();
    var straightOutline = InkGeometry.RibbonOutline(
        straight, 4, InkProfile.Standard);
    Check(straightOutline.Count < 40,
          $"dense straight outline simplified ({straightOutline.Count} pts)");
    var curve = Enumerable.Range(0, 201)
        .Select(i => new InkPoint(i * 2.0,
            50 + 30 * Math.Sin(i / 12.0), 0.5)).ToList();
    var curveOutline = InkGeometry.RibbonOutline(
        curve, 4, InkProfile.Standard);
    Check(curveOutline.Count > straightOutline.Count &&
          curveOutline.Max(o => o.Y) - curveOutline.Min(o => o.Y) > 55,
          "curve outline keeps shape after simplification");
    // Velocity thinning: fast brush stroke is thinner than slow.
    Check(InkDynamics.EffectivePressure(0.6, 3.0, InkProfile.Brush) <
          InkDynamics.EffectivePressure(0.6, 0.2, InkProfile.Brush),
          "fast brush thins, slow brush full");
    Check(InkDynamics.FingerPressure(0) == 0.5 &&
          InkDynamics.FingerPressure(45) > InkDynamics.FingerPressure(25),
          "finger contact-size pressure");
    var sub = InkDynamics.Subdivide(new InkPoint(0, 0, 0.4),
                                    new InkPoint(30, 0, 0.8), 3.0);
    Check(sub.Count == 10 && Math.Abs(sub[^1].X - 30) < 1e-9 &&
          Math.Abs(sub[^1].P - 0.8) < 1e-9,
          "fast finger move subdivided, endpoint exact");
}

// One-finger rule: pen writes, Pointer pans, resting palm inert.
{
    Check(FingerLogic.Decide(ToolKind.Pen, 1, false, false) ==
          FingerAction.Ink, "pen + one finger writes");
    Check(FingerLogic.Decide(ToolKind.Highlighter, 1, false, false) ==
          FingerAction.Ink, "highlighter + one finger writes");
    Check(FingerLogic.Decide(ToolKind.Eraser, 1, false, false) ==
          FingerAction.Ink, "eraser + one finger erases");
    Check(FingerLogic.Decide(ToolKind.Pointer, 1, false, false) ==
          FingerAction.Pan, "pointer + one finger pans/swipes");
    Check(FingerLogic.Decide(ToolKind.Pen, 1, true, false) ==
          FingerAction.TrackOnly,
          "resting palm while stylus writes: no ink");
    Check(FingerLogic.Decide(ToolKind.Pointer, 1, true, false) ==
          FingerAction.TrackOnly,
          "resting palm while stylus writes: no pan");
    Check(FingerLogic.Decide(ToolKind.Pen, 2, false, false) ==
          FingerAction.TrackOnly, "two fingers inert, never ink");
    Check(FingerLogic.Decide(ToolKind.Pen, 1, false, true) ==
          FingerAction.TrackOnly, "no finger ink during slide swap");
    Check(FingerLogic.Decide(ToolKind.Lasso, 1, false, false) ==
          FingerAction.Edit, "lasso + finger edits");
Check(FingerLogic.Decide(ToolKind.Laser, 1, false, false) ==
          FingerAction.Laser, "laser + one finger lasers, never pans");
    Check(FingerLogic.Decide(ToolKind.Shapes, 1, false, false) ==
          FingerAction.Edit, "shapes + finger draws live shape, never pans");
    Check(FingerLogic.Decide(ToolKind.Select, 1, false, false) ==
          FingerAction.Edit, "select + finger selects everywhere");
}

// Palm erase (v0.7.12): second finger inert, third finger erases,
// dropping below 3 ends it; stylus writing suppresses throughout.
{
    var palm = new PalmGestureMachine();
    // One finger writing (not a candidate).
    Check(palm.Observe(ToolKind.Pen, 1, 36, false, 100, 100) ==
          PalmPhase.Idle, "finger writing is not a palm candidate");
    // Second finger lands: inert, never erases (v0.7.12 mistouch).
    Check(palm.ObserveContacts(ToolKind.Pen,
              new List<(int, double, double, double)>{(1,100,100,36),(2,220,100,36)}, false) ==
          PalmPhase.Idle, "v0.7.15: second finger landing candidate, no erase");
    palm.ObserveContacts(ToolKind.Pen,
        new List<(int, double, double, double)>{(1,115,100,36),(2,235,100,36)}, false);
    Check(palm.ObserveContacts(ToolKind.Pen,
              new List<(int, double, double, double)>{(1,130,100,36),(2,250,100,36)}, false) ==
          PalmPhase.Idle, "palm-cluster: two-finger rub erases -> never");
    // Third finger: hand erase at once.
    Check(palm.ObserveContacts(ToolKind.Pen,
              new List<(int, double, double, double)>{(1,130,100,36),(2,250,100,36),(3,190,180,36)}, false) ==
          PalmPhase.Candidate, "trial2: 3 gapped fingers never erase");
    Check(palm.Observe(ToolKind.Pen, 2, 36, false, 190, 100) ==
          PalmPhase.Idle, "trial2: two fingers idle");
    Check(palm.Observe(ToolKind.Pen, 3, 36, false, 190, 100, true) ==
          PalmPhase.Erasing, "trial2: proven palm cluster erases");
    Check(palm.Observe(ToolKind.Pen, 1, 36, false, 190, 100) ==
          PalmPhase.Idle, "v0.7.12: one finger never erases");
    Check(palm.Lift() == ToolKind.Pen && !palm.IsErasing,
          "lift returns to pen");
    // Resting hand while stylus writes never erases.
    var palm2 = new PalmGestureMachine();
    Check(palm2.Observe(ToolKind.Pen, 3, 80, true, 100, 100) ==
          PalmPhase.Idle, "palm suppressed while stylus writes");
    Check(palm2.Observe(ToolKind.Pen, 3, 80, false, 100, 100, true) ==
          PalmPhase.Erasing, "trial2: palm erases once stylus lifts");
}

// Tabs: dedupe, close neighbour, titles.
{
    var keys = new List<string> {
        TabLogic.KeyFor(@"C:\Docs\A.pdf"), TabLogic.KeyFor(@"C:\Docs\B.pdf") };
    Check(TabLogic.FindTab(keys, @"c:\docs\a.PDF") == 0,
          "tab dedupe case-insensitive");
    Check(TabLogic.FindTab(keys, @"C:\Docs\C.pdf") == -1, "new doc new tab");
    Check(TabLogic.ActiveAfterClose(1, 1, 3) == 1,
          "close active middle: neighbour slides in");
    Check(TabLogic.ActiveAfterClose(2, 2, 3) == 1,
          "close active last: previous activates");
    Check(TabLogic.ActiveAfterClose(0, 2, 3) == 1,
          "close background tab keeps active (shifted)");
    Check(TabLogic.ActiveAfterClose(0, 0, 1) == -1,
          "close last tab: start screen");
    Check(TabLogic.TitleFor("Lecture 01.pdf", false) == "Lecture 01",
          "tab title strips extension");
    Check(TabLogic.TitleFor("Lecture 01.pdf", true).StartsWith("◆"),
          "project tab marked");
    // Fullscreen ⏪/⏩ wrap: next past last -> first, prev before
    // first -> last; plain steps and degenerate counts stay sane.
    Check(TabLogic.WrapIndex(0, 1, 3) == 1, "next tab steps forward");
    Check(TabLogic.WrapIndex(2, 1, 3) == 0, "next past last wraps to first");
    Check(TabLogic.WrapIndex(0, -1, 3) == 2, "prev before first wraps to last");
    Check(TabLogic.WrapIndex(2, -1, 3) == 1, "prev tab steps back");
    Check(TabLogic.WrapIndex(0, 1, 1) == 0, "single tab wraps to itself");
    Check(TabLogic.WrapIndex(0, 1, 0) == -1, "no tabs: no index");
}

// .ink project round-trip: embedded doc, sequence, ink, images, view.
{
    string dir = Path.Combine(Path.GetTempPath(),
                              "ahsannotate-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var sizes = new List<(double, double)> { (595, 842), (595, 842) };
        var pages = PageSequence.Default(sizes);
        var blank = PageEntry.Blank(595, 842, "#FF112233");
        var shot = PageEntry.Image(595, 335, "shot1.png");
        pages.Insert(1, blank);
        pages.Add(shot);
        var strokes = new List<Stroke>
        {
            new() { PageId = pages[0].Id, Color = "#FFDC2626", Width = 5.7,
                    Pen = PenType.Brush,
                    Points = { new InkPoint(10, 20, 0.3),
                               new InkPoint(60, 24, 0.9),
                               new InkPoint(110, 20, 0.4) } },
            new() { PageId = blank.Id, Kind = ShapeKind.Rectangle,
                    Color = "#FF2563EB", Width = 3,
                    Points = { new InkPoint(5, 5), new InkPoint(50, 40) } },
            new() { PageId = shot.Id, Color = "#FF16A34A", Width = 3,
                    Points = { new InkPoint(1, 2, 0.5) } },
        };
        byte[] pdfBytes = { 0x25, 0x50, 0x44, 0x46, 1, 2, 3, 4, 5 };
        byte[] pngBytes = { 0x89, 0x50, 0x4E, 0x47, 9, 8, 7 };
        string path = Path.Combine(dir, "lesson" + ProjectFile.Extension);
        ProjectFile.Save(path, new ProjectData
        {
            Manifest = new ProjectManifest
            {
                AppVersion = "0.4.0", DisplayName = "Lesson.pdf",
                SourceName = "Lesson.pdf", SourceKind = "pdf",
                CurrentPage = 2, ViewScale = 2.5,
                ViewOffsetX = -40, ViewOffsetY = -900,
            },
            DocumentBytes = pdfBytes,
            Pages = pages,
            Strokes = strokes,
            PageImages = new() { ["shot1.png"] = pngBytes },
        });
        Check(File.Exists(path) && !File.Exists(path + ".tmp"),
              "project saved atomically");
        var loaded = ProjectFile.Load(path, sizes);
        Check(loaded.DocumentBytes.SequenceEqual(pdfBytes),
              "embedded PDF bytes round-trip");
        Check(loaded.Pages.Count == 4 &&
              loaded.Pages[1].Id == blank.Id &&
              loaded.Pages[1].FillColor == "#FF112233" &&
              loaded.Pages[3].ImageFile == "shot1.png",
              "page sequence round-trip (blank + image page)");
        Check(loaded.Strokes.Count == 3 &&
              loaded.Strokes[0].Pen == PenType.Brush &&
              loaded.Strokes[0].Points.Count == 3 &&
              Math.Abs(loaded.Strokes[0].Points[1].P - 0.9) < 1e-9 &&
              loaded.Strokes[1].Kind == ShapeKind.Rectangle,
              "editable ink round-trip (brush, shape, pressure)");
        Check(loaded.PageImages.TryGetValue("shot1.png", out var img) &&
              img.SequenceEqual(pngBytes), "page image round-trip");
        Check(loaded.Manifest.CurrentPage == 2 &&
              loaded.Manifest.ViewScale == 2.5 &&
              loaded.Manifest.ViewOffsetY == -900,
              "manifest page/view round-trip");
        Check(loaded.Warnings.Count == 0, "clean project no warnings");
        // Re-save loaded data (edit on another PC) and reload: stable.
        loaded.Strokes.Add(new Stroke
        {
            PageId = loaded.Pages[0].Id, Width = 3,
            Points = { new InkPoint(200, 200, 0.5) }
        });
        ProjectFile.Save(path, loaded);
        var reloaded = ProjectFile.Load(path, sizes);
        Check(reloaded.Strokes.Count == 4, "re-edit + re-save round-trip");
        // Not a project / damaged files fail with a clear error.
        string junk = Path.Combine(dir, "junk.ink");
        File.WriteAllText(junk, "not a zip");
        bool threw = false;
        try { ProjectFile.Load(junk, sizes); }
        catch (Exception) { threw = true; }
        Check(threw, "damaged project rejected");
        Check(ProjectFile.IsProjectPath("lesson.ink") &&
              ProjectFile.IsProjectPath("lesson.INK") &&
              ProjectFile.IsProjectPath("x.AhsAn") &&
              ProjectFile.IsProjectPath("x.ANYINK") &&
              ProjectFile.IsProjectPath("x.AHSA") &&
              !ProjectFile.IsProjectPath("x.pdf"),
              "project extension check (.ink + legacy .AhsAn/.anyink/.ahsa)");
        Check(ProjectFile.Extension == ".ink" &&
              Path.GetFileName(path) == "lesson.ink" &&
              loaded.Manifest.Format == ProjectFile.FormatName,
              "new projects save as lesson.ink / AnyInk.Project");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

// Shell: .ink (+ legacy .AhsAn/.anyink/.ahsa) open-with keys mirror the PDF ones.
{
    Check(ShellLogic.ProjectOpenWithKey.EndsWith(@".ink\OpenWithProgids"),
          "ink open-with registry key");
    Check(ShellLogic.LegacyProjectOpenWithKey.EndsWith(@".AhsAn\OpenWithProgids"),
          "legacy AhsAn open-with registry key");
    Check(ShellLogic.OlderLegacyProjectOpenWithKey.EndsWith(@".anyink\OpenWithProgids"),
          "legacy anyink open-with registry key");
    Check(ShellLogic.OldestLegacyProjectOpenWithKey.EndsWith(@".ahsa\OpenWithProgids"),
          "legacy ahsa open-with registry key");
    Check(ShellLogic.ProgId == "AnyInk.PDF" &&
          ShellLogic.PdfIconFileName == "pdf-v3.ico" &&
          ShellLogic.ProjectIconFileName == "project-v2.ico" &&
          ShellLogic.IconFileValue(@"C:\Icons\pdf.ico") ==
              "\"C:\\Icons\\pdf.ico\",0",
          "PDF ProgId + PDF icon value");
    Check(ShellLogic.CapabilitiesKey == @"Software\AnyInk\Capabilities" &&
          ShellLogic.CapabilitiesFileAssocKey.EndsWith(@"\FileAssociations") &&
          ShellLogic.RegisteredApplicationsKey ==
              @"Software\RegisteredApplications" &&
          ShellLogic.DefaultAppsUri.Contains("registeredAppUser=AnyInk"),
          "default-apps capability registration keys");
    Check(ShellLogic.OpenCommand(@"C:\A B\AnyInk.exe") ==
          "\"C:\\A B\\AnyInk.exe\" \"%1\"", "open command quoting");
}


// ----- v0.5.0: thumbnail drag reorder + updater asset compat -----
{
    var sizes = Enumerable.Repeat((595.0, 842.0), 5).ToList();
    var pages = PageSequence.Default(sizes);
    var ink = new Stroke { PageId = pages[4].Id, Width = 3,
                           Points = { new InkPoint(1, 1) } };
    // Slide 5 -> position 1; current was slide 1, shifts to index 1.
    int cur = PageSequence.MovePage(pages, 4, 0, 0);
    Check(cur == 1 && pages[0].OriginalIndex == 4 &&
          pages[1].OriginalIndex == 0,
          "drag slide 5 to 1 reorders, current follows its page");
    Check(PageSequence.StrokesFor(new List<Stroke> { ink }, pages[0])
              .Count == 1,
          "ink travels with dragged page (stable id)");
    Check(PageSequence.BuildExportPlan(pages, new List<Stroke> { ink })
              [0].Strokes.Count == 1,
          "export order follows drag reorder");
    // Undo direction: move back 0 -> 4.
    cur = PageSequence.MovePage(pages, 0, 4, cur);
    Check(cur == 0 && pages[4].OriginalIndex == 4 &&
          pages[0].OriginalIndex == 0, "drag undo restores order");
    Check(PageSequence.MovePage(pages, 2, 2, 2) == -1 &&
          PageSequence.MovePage(pages, -1, 2, 2) == -1 &&
          PageSequence.MovePage(pages, 0, 99, 2) == -1,
          "no-op / invalid drag rejected");
    // Current page itself dragged: current index follows it.
    Check(PageSequence.MovePage(pages, 0, 4, 0) == 4,
          "dragging current slide keeps it current");
}
{
    // Updater: AnyInk.exe preferred, legacy AhsAnnotate.exe accepted
    // (old installs match only the legacy name, so releases ship both).
    string json = """
        {"tag_name":"v0.5.0","html_url":"https://github.com/Ahsann4567/AnyInk/releases/tag/v0.5.0",
         "assets":[
          {"name":"AhsAnnotate.exe","size":111,"browser_download_url":"https://github.com/Ahsann4567/AnyInk/releases/download/v0.5.0/AhsAnnotate.exe"},
          {"name":"AnyInk.exe","size":222,"browser_download_url":"https://github.com/Ahsann4567/AnyInk/releases/download/v0.5.0/AnyInk.exe"}]}
        """;
    var r = UpdateService.ParseRelease(json, new AppVersion(0, 4, 0));
    Check(r.Status == UpdateCheckStatus.UpdateAvailable &&
          r.Info!.AssetSize == 222, "updater prefers AnyInk.exe asset");
    string legacyOnly = json.Replace("\"AnyInk.exe\"", "\"AnyInk-Setup.exe\"");
    var r2 = UpdateService.ParseRelease(legacyOnly, new AppVersion(0, 4, 0));
    Check(r2.Status == UpdateCheckStatus.UpdateAvailable &&
          r2.Info!.AssetSize == 111,
          "updater accepts legacy AhsAnnotate.exe asset");
    Check(UpdateService.LegacyAssetName == "AhsAnnotate.exe",
          "legacy asset name pinned for old installs");
    // Failure kinds stay distinct (v0.7.0): rate limit != no internet.
    Check(UpdateService.ClassifyHttpStatus(403, "0", null)
              == UpdateFailureKind.RateLimited,
          "403 + remaining 0 = rate limited");
    Check(UpdateService.ClassifyHttpStatus(429, null, "60")
              == UpdateFailureKind.RateLimited,
          "429 + Retry-After = rate limited");
    Check(UpdateService.ClassifyHttpStatus(403, "42", null)
              == UpdateFailureKind.Blocked,
          "bare 403 = blocked, not rate limit");
    Check(UpdateService.ClassifyHttpStatus(503, null, null)
              == UpdateFailureKind.ServerError,
          "5xx = server error");
    Check(!UpdateService.FailureMessage(UpdateFailureKind.RateLimited)
              .Contains("internet connection"),
          "rate-limit message never blames internet");
    // Redirect fallback parsing.
    Check(UpdateService.ParseTagFromRedirect(
              "https://github.com/Ahsann4567/AnyInk/releases/tag/v0.7.0")
              ?.ToString() == "0.7.0",
          "redirect tag parsed");
    Check(UpdateService.ParseTagFromRedirect(
              "https://evil.example/releases/tag/v9.9.9") == null,
          "foreign redirect rejected");
    Check(UpdateService.ParseTagFromRedirect(
              "https://github.com/Ahsann4567/AnyInk/releases") == null,
          "tagless redirect rejected");
    var fb = UpdateService.ResultFromTag(new AppVersion(0, 7, 0),
                                         new AppVersion(0, 6, 9));
    Check(fb.Status == UpdateCheckStatus.UpdateAvailable &&
          fb.Info!.AssetSize == 0 &&
          fb.Info.DownloadUrl.EndsWith("/download/v0.7.0/AnyInk-Portable.exe"),
          "fallback builds standard asset URL, unknown size");
    var fb86 = UpdateService.ResultFromTag(new AppVersion(0, 7, 0),
                                           new AppVersion(0, 6, 9), x86: true);
    Check(fb86.Info!.DownloadUrl.EndsWith(
              "/download/v0.7.0/AnyInk-Portable-x86.exe"),
          "fallback x86 never receives x64 exe");
    Check(UpdateService.ResultFromTag(new AppVersion(0, 6, 9),
                                      new AppVersion(0, 6, 9)).Status
              == UpdateCheckStatus.UpToDate,
          "fallback same version = up to date");
}

// ----- Trial v2: thickness range, cursor, prediction -----
Check(InkPalette.PenThicknessMax >= 24 && InkPalette.HighlighterThicknessMax >= 64,
      "slider capacity wide (pen 24 / highlighter 64)");
Check(InkPalette.PenThicknessPresets.All(v =>
        v >= InkPalette.PenThicknessMin && v <= InkPalette.PenThicknessMax) &&
      InkPalette.HighlighterThicknessPresets.All(v =>
        v >= InkPalette.HighlighterThicknessMin &&
        v <= InkPalette.HighlighterThicknessMax),
      "circle presets inside slider range");
Check(InkPalette.PenThicknessPresets[2] > InkPalette.PenThicknessPresets[0],
      "large circle thicker than small (front three 1/2/3)");
Check(ChromeLogic.ShouldHideCursor(true, true, 0), "cursor hidden while writing");
Check(!ChromeLogic.ShouldHideCursor(true, false, 1000),
      "cursor visible fullscreen not writing");
Check(ChromeLogic.ShouldHideCursor(true, false, 3000),
      "cursor hides after idle in fullscreen");
Check(!ChromeLogic.ShouldHideCursor(false, false, 60000),
      "cursor never idle-hides windowed");
Check(ChromeLogic.ShouldHideCursor(false, false, 0, sliding: true),
      "no hand/icon while sliding");
{
    var pts = new List<InkPoint> { new(0, 0, .5), new(10, 0, .5) };
    var pred = InkSmoothing.PredictPoint(pts);
    Check(pred != null && pred.X > 10 && pred.X <= 18 && Math.Abs(pred.Y) < 1e-9,
          "predicted tip extends along velocity, clamped");
    Check(InkSmoothing.PredictPoint(new List<InkPoint>
        { new(0,0,.5), new(1,0,.5) }) == null,
          "no prediction when hand slow");
    var slow = InkSmoothing.FilterPoint(new InkPoint(0,0,.5), new InkPoint(1,0,.5));
    var fast = InkSmoothing.FilterPoint(new InkPoint(0,0,.5), new InkPoint(30,0,.5));
    Check(slow.X > 0.8 && slow.X < 0.95 && fast.X > 28,
          "adaptive stabilization: near-raw from first sample");
}


// Live ink final-quality in real time (v0.5.3): sparse mouse
// samples interpolate into a curve, corners preserved.
{
    // Fast mouse: samples 30pt apart on a curve.
    var a = new InkPoint(0, 0, .5);
    var b = new InkPoint(30, 6, .5);
    var c = new InkPoint(56, 24, .5);
    var seg = InkSmoothing.SegmentSamples(a, b, c, isFirst: true);
    Check(seg.Count >= 20, "sparse segment subdivided to ~1pt steps");
    double maxStep = 0; var prevPt = a;
    foreach (var p in seg)
    {
        maxStep = Math.Max(maxStep, Math.Sqrt(
            (p.X-prevPt.X)*(p.X-prevPt.X) + (p.Y-prevPt.Y)*(p.Y-prevPt.Y)));
        prevPt = p;
    }
    Check(maxStep <= 1.6, "live curve steps small, no polygon facets");
    Check(Math.Abs(seg[^1].X - 43) < 0.01 && Math.Abs(seg[^1].Y - 15) < 0.01,
          "segment ends exactly at midpoint(b,c) for seamless join");
    // Curve bows toward control point, not straight chord.
    Check(seg.Any(p => p.X > 20 && p.X < 32 && p.Y < p.X * 15.0 / 43 - 1),
          "live segment is a curve, not a straight quad");

    // Sharp corner preserved: right angle stays a corner.
    var corner = InkSmoothing.SmoothLive(new List<InkPoint>
        { new(0,0,.5), new(40,0,.5), new(40,40,.5) });
    Check(corner.Any(p => Math.Abs(p.X-40) < 0.01 && Math.Abs(p.Y) < 0.01),
          "sharp corner point preserved in live smoothing");
    Check(InkSmoothing.IsSharpCorner(
              new InkPoint(0,0), new InkPoint(40,0), new InkPoint(40,40)),
          "right angle detected as corner");
    Check(!InkSmoothing.IsSharpCorner(
              new InkPoint(0,0), new InkPoint(40,2), new InkPoint(80,0)),
          "gentle curve not a corner");
    Check(!InkSmoothing.IsSharpCorner(
              new InkPoint(0,0), new InkPoint(1,0), new InkPoint(1,1)),
          "tiny jitter not a corner");

    // Committed smoothing also keeps the corner.
    var committed = InkSmoothing.Smooth(new List<InkPoint>
        { new(0,0,.5), new(20,0,.5), new(40,0,.5),
          new(40,20,.5), new(40,40,.5) });
    Check(committed.Any(p => Math.Abs(p.X-40) < 1.5 && Math.Abs(p.Y) < 1.5),
          "committed smoothing preserves intentional corner");

    // Tip samples: smooth curve through remaining + prediction.
    var tip = InkSmoothing.LiveTipSamples(
        new InkPoint(0,0,.5),
        new List<InkPoint> { new(25,4,.5) },
        new InkPoint(42,12,.5));
    Check(tip.Count >= 25, "tip interpolated to ~1pt steps");
    Check(Math.Abs(tip[^1].X-42) < 0.01, "tip reaches predicted point");
    // SmoothLive endpoints exact.
    var live = InkSmoothing.SmoothLive(new List<InkPoint>
        { new(0,0,.5), new(30,10,.5), new(55,30,.5) });
    Check(live[0].X == 0 && Math.Abs(live[^1].X-55) < 0.01
          && Math.Abs(live[^1].Y-30) < 0.01,
          "SmoothLive endpoints exact");
}


// v0.5.4 pen rework: live=final width, tiny strokes, finger rule.
{
    // HalfWidthAt: emitted prefix (distFromEnd=inf, past taper) ==
    // committed section half-width at same arc.
    var pts = Enumerable.Range(0, 61)
        .Select(i => new InkPoint(i * 3.0, 50 + Math.Sin(i * 0.3) * 8, 0.55))
        .ToList();
    var secs = InkGeometry.Sections(pts, 6, InkProfile.Brush);
    double arc = 0; bool liveEqFinal = true;
    for (int i = 1; i < pts.Count; i++)
    {
        arc += Math.Sqrt(Math.Pow(pts[i].X-pts[i-1].X,2)+Math.Pow(pts[i].Y-pts[i-1].Y,2));
        double taper = InkGeometry.TaperLength(6, InkProfile.Brush);
        // Past the taper AND the half-width smoothing window.
        if (arc > taper + 12 && i < pts.Count - 12)
        {
            double live = InkGeometry.HalfWidthAt(6, pts[i].P,
                InkProfile.Brush, arc, double.MaxValue);
            if (Math.Abs(live - secs[i].HalfWidth) > 1e-9) liveEqFinal = false;
        }
    }
    Check(liveEqFinal, "live emitted width == committed width");
    // Tip window sections == committed sections for same total.
    var window = InkGeometry.Sections(pts.Skip(40).ToList(), 6,
        InkProfile.Brush, arcOffset: 120, totalLength: 180,
        pressureSensitive: true);
    Check(window.Count == 21 && window[^1].HalfWidth < window[5].HalfWidth,
          "tip window carries final end taper");
    // Brush velocity: fast flick much thinner than slow down-stroke.
    Check(InkDynamics.EffectivePressure(0.7, 3.5, InkProfile.Brush)
          < InkDynamics.EffectivePressure(0.7, 0.2, InkProfile.Brush) * 0.55,
          "brush fast flick thins strongly");
    Check(InkGeometry.WidthScale(0.15, InkProfile.Brush)
          < InkGeometry.WidthScale(0.9, InkProfile.Brush) * 0.35,
          "brush hairline to swell range");
    // Tiny stroke / dot kept through smoothing.
    var dot = InkSmoothing.SmoothLive(new List<InkPoint>{ new(10,10,.6) });
    Check(dot.Count == 1, "single dot kept");
    var tiny = InkSmoothing.SmoothLive(new List<InkPoint>{
        new(0,0,.6), new(2,1,.6), new(3,3,.6) });
    Check(tiny.Count >= 3 && Math.Abs(tiny[^1].X-3) < 0.01,
          "tiny lifted stroke kept, endpoint exact");
    // One huge finger contact with pen = writing, never palm.
    Check(!PalmLogic.IsCandidate(1, 90, ToolKind.Pen),
          "huge single finger still writes with pen");
    var palm3 = new PalmGestureMachine();
    Check(palm3.Observe(ToolKind.Pen, 1, 90, false, 0, 0) == PalmPhase.Idle
          && palm3.Observe(ToolKind.Pen, 1, 90, false, 40, 0) == PalmPhase.Idle,
          "single finger move never becomes palm erase");
    Check(!PalmLogic.IsCandidate(2, 40, ToolKind.Pen)
          && PalmLogic.IsCandidate(3, 40, ToolKind.Pen)
          && !PalmLogic.IsCandidate(2, 40, ToolKind.Pointer),
          "v0.7.15: two ink fingers candidate, pointer not");
    // v0.7.5: ghost/second contact must not steal finger writing.
    var ghost = new PalmGestureMachine();
    Check(ghost.Observe(ToolKind.Pen, 2, 40, false, 0, 0)
              == PalmPhase.Idle,
          "v0.7.15: any 2 contacts landing = candidate only");
    var rub = new PalmGestureMachine();
    rub.ObserveContacts(ToolKind.Pen, new List<(int, double, double, double)>{(1,0,0,40),(2,100,0,40)}, false);
    rub.ObserveContacts(ToolKind.Pen, new List<(int, double, double, double)>{(1,15,0,40),(2,115,0,40)}, false);
    Check(rub.ObserveContacts(ToolKind.Pen,
              new List<(int, double, double, double)>{(1,30,0,40),(2,130,0,40)}, false)
              == PalmPhase.Idle,
          "palm-cluster: deliberate 2-finger rub erases -> never");
    // One finger moves, second stationary (ghost/resting): no erase.
    var oneMoves = new PalmGestureMachine();
    oneMoves.ObserveContacts(ToolKind.Pen, new List<(int, double, double, double)>{(1,0,0,40),(2,100,0,40)}, false);
    oneMoves.ObserveContacts(ToolKind.Pen, new List<(int, double, double, double)>{(1,40,0,40),(2,100,0,40)}, false);
    Check(oneMoves.ObserveContacts(ToolKind.Pen,
              new List<(int, double, double, double)>{(1,80,0,40),(2,100,0,40)}, false)
              == PalmPhase.Idle,
          "v0.7.15: second contact stationary = no erase");
    // Opposite directions: no erase.
    var opposite = new PalmGestureMachine();
    opposite.ObserveContacts(ToolKind.Pen, new List<(int, double, double, double)>{(1,100,0,40),(2,200,0,40)}, false);
    opposite.ObserveContacts(ToolKind.Pen, new List<(int, double, double, double)>{(1,80,0,40),(2,220,0,40)}, false);
    Check(opposite.ObserveContacts(ToolKind.Pen,
              new List<(int, double, double, double)>{(1,60,0,40),(2,240,0,40)}, false)
              == PalmPhase.Idle,
          "v0.7.15: opposite 2 contacts, no erase");
    // Both move same direction but >260 DIP apart: no erase.
    var far = new PalmGestureMachine();
    far.ObserveContacts(ToolKind.Pen, new List<(int, double, double, double)>{(1,0,0,40),(2,400,0,40)}, false);
    far.ObserveContacts(ToolKind.Pen, new List<(int, double, double, double)>{(1,20,0,40),(2,420,0,40)}, false);
    Check(far.ObserveContacts(ToolKind.Pen,
              new List<(int, double, double, double)>{(1,40,0,40),(2,440,0,40)}, false)
              == PalmPhase.Idle,
          "v0.7.15: far-apart 2 contacts, no erase");
    // Mirror ghost + stale palm.
    Check(PalmLogic.IsMirrorGhost(200, 200, 1720, 880, 1920, 1080),
          "centre-mirror ghost rejected");
    Check(!PalmLogic.IsMirrorGhost(200, 200, 260, 240, 1920, 1080),
          "nearby real finger is not a ghost");
    var t0 = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
    Check(!PalmLogic.IsStale(t0, t0.AddSeconds(1))
          && PalmLogic.IsStale(t0, t0.AddSeconds(3))
          && !PalmLogic.IsStale(DateTime.MinValue, t0),
          "stale palm timeout");
    var hand = new PalmGestureMachine();
    Check(hand.Observe(ToolKind.Pen, 3, 40, false, 0, 0)
              == PalmPhase.Candidate,
          "trial2: count alone candidate, never erase");
    rub.Reset();
    Check(rub.Phase == PalmPhase.Idle
          && rub.Observe(ToolKind.Pen, 2, 40, false, 100, 0)
              == PalmPhase.Idle,
          "v0.7.15: palm reset clears, landing candidate only");
    // v0.7.6 touch brief: established-writer rejection, blob-split,
    // stale pruning, two-contact rub gate (stricter v0.7.5 limits).
    var tt = new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc);
    // Established by time: second contact rejected, writer alone active.
    var tr1 = new TouchContactTracker();
    Check(!tr1.Down(1, 100, 100, 40, tt, writerId: 1),
          "tracker: first finger active");
    Check(tr1.Down(2, 500, 400, 60, tt.AddMilliseconds(300), writerId: 1)
          && tr1.IsRejected(2) && tr1.ActiveCount == 1 && tr1.Count == 2,
          "tracker: resting palm rejected while established finger writes");
    // Established by travel before 250 ms.
    var tr2 = new TouchContactTracker();
    tr2.Down(1, 100, 100, 40, tt, writerId: 1);
    tr2.Move(1, 130, 100, 40, tt.AddMilliseconds(80));
    Check(tr2.IsEstablished(1, tt.AddMilliseconds(80))
          && tr2.Down(2, 500, 400, 40, tt.AddMilliseconds(90), writerId: 1),
          "tracker: travelled writer established, second rejected");
    // Curve returning near start stays established (max travel).
    tr2.Move(1, 104, 102, 40, tt.AddMilliseconds(120));
    Check(tr2.IsEstablished(1, tt.AddMilliseconds(120)),
          "tracker: max travel keeps writer established");
    // Two fingers landing together: neither rejected, rub can form.
    var tr3 = new TouchContactTracker();
    tr3.Down(1, 100, 100, 40, tt, writerId: 1);
    Check(!tr3.Down(2, 200, 100, 40, tt.AddMilliseconds(120), writerId: 1)
          && tr3.ActiveCount == 2,
          "tracker: two fingers landing together not rejected");
    Check(!tr3.TwoContactRubQualified(),
          "tracker: rub not qualified before travel");
    tr3.Move(1, 120, 100, 40, tt.AddMilliseconds(200));
    tr3.Move(2, 220, 100, 40, tt.AddMilliseconds(200));
    Check(!tr3.TwoContactRubQualified(),
          "tracker: two fingers never qualify (cluster only)");
    // One moves, other stationary: never qualifies (ghost/resting).
    var tr4 = new TouchContactTracker();
    tr4.Down(1, 100, 100, 40, tt, writerId: 1);
    tr4.Down(2, 200, 100, 40, tt.AddMilliseconds(50), writerId: 1);
    tr4.Move(1, 160, 100, 40, tt.AddMilliseconds(200));
    Check(!tr4.TwoContactRubQualified(),
          "tracker: one moving + stationary never qualifies");
    // Opposite directions / far apart: never qualifies.
    var tr5 = new TouchContactTracker();
    tr5.Down(1, 200, 100, 40, tt); tr5.Down(2, 300, 100, 40, tt);
    tr5.Move(1, 170, 100, 40, tt.AddMilliseconds(100));
    tr5.Move(2, 330, 100, 40, tt.AddMilliseconds(100));
    Check(!tr5.TwoContactRubQualified(),
          "tracker: opposite directions never qualify");
    var tr6 = new TouchContactTracker();
    tr6.Down(1, 100, 100, 40, tt); tr6.Down(2, 500, 100, 40, tt);
    tr6.Move(1, 130, 100, 40, tt.AddMilliseconds(100));
    tr6.Move(2, 530, 100, 40, tt.AddMilliseconds(100));
    Check(!tr6.TwoContactRubQualified(),
          "tracker: far-apart pair never qualifies (260 DIP limit)");
    // Blob-split: second blob within 24 DIP rejected even
    // unestablished; a real adjacent finger (~40 DIP) is not.
    var tr7 = new TouchContactTracker();
    tr7.Down(1, 100, 100, 40, tt, writerId: 1);
    Check(tr7.Down(2, 114, 108, 40, tt.AddMilliseconds(30), writerId: 1)
          && tr7.ActiveCount == 1,
          "tracker: blob-split within 24 DIP rejected");
    var tr7b = new TouchContactTracker();
    tr7b.Down(1, 100, 100, 40, tt, writerId: 1);
    Check(!tr7b.Down(2, 140, 100, 40, tt.AddMilliseconds(30), writerId: 1)
          && tr7b.ActiveCount == 2,
          "tracker: adjacent finger 40 DIP away not blob-rejected");
    Check(!tr7.Down(3, 400, 300, 40, tt.AddMilliseconds(60), writerId: 1)
          && tr7.ActiveCount == 3,
          "tracker: third contact is a hand, all become active");
    // Rejected palm + third contact: hand activates everything.
    Check(tr1.Down(3, 600, 500, 40, tt.AddMilliseconds(400), writerId: 1) == false
          && tr1.ActiveCount == 3 && !tr1.IsRejected(2),
          "tracker: hand un-rejects resting palm");
    // Stale pruning on new down, writer protected.
    var tr8 = new TouchContactTracker();
    tr8.Down(1, 100, 100, 40, tt, writerId: 1);
    tr8.Down(2, 500, 400, 40, tt.AddMilliseconds(300), writerId: 1);
    tr8.Move(1, 140, 100, 40, tt.AddMilliseconds(2000));
    Check(tr8.PruneStale(tt.AddMilliseconds(2000), protectedId: 1) == 1
          && tr8.Count == 1 && tr8.Contains(1),
          "tracker: stale rejected contact pruned, writer kept");
    var tr9 = new TouchContactTracker();
    tr9.Down(9, 100, 100, 40, tt);
    Check(!tr9.Down(10, 300, 100, 40, tt.AddMilliseconds(2000))
          && tr9.Count == 1 && tr9.Contains(10),
          "tracker: phantom contact pruned on next down");
    Check(tr9.PruneStale(tt.AddMilliseconds(2100), protectedId: 10) == 0,
          "tracker: fresh protected contact never pruned");
    // MarkEstablished (promoted-stroke adoption) rejects at once.
    var tr10 = new TouchContactTracker();
    tr10.Down(1, 100, 100, 40, tt, writerId: 1);
    tr10.MarkEstablished(1);
    Check(tr10.Down(2, 500, 400, 40, tt.AddMilliseconds(10), writerId: 1),
          "tracker: adopted stroke established immediately");
    // Remove/clear/unknown move.
    Check(!tr10.Move(99, 0, 0, 40, tt) && tr10.Remove(2)
          && tr10.ActiveCount == 1,
          "tracker: unknown move false, remove works");
    tr10.Clear();
    Check(tr10.Count == 0 && tr10.ActiveCount == 0,
          "tracker: clear empties");
    // Palm gate: unqualified pair cannot erase even with travel;
    // qualified pair still erases; 3+ hand never gated.
    var gated = new PalmGestureMachine();
    var pair1 = new List<(int, double, double, double)>{(1,0,0,40),(2,100,0,40)};
    var pair3 = new List<(int, double, double, double)>{(1,40,0,40),(2,140,0,40)};
    Check(gated.ObserveContacts(ToolKind.Pen, pair1, false,
              twoContactRubQualified: false) == PalmPhase.Idle,
          "v0.7.15: 2 contacts landing = candidate, no erase");
    Check(gated.ObserveContacts(ToolKind.Pen, pair3, false,
              twoContactRubQualified: true) == PalmPhase.Idle,
          "palm-cluster: both fingers rub together = erase -> never");
    var handGated = new PalmGestureMachine();
    handGated.Observe(ToolKind.Pen, 3, 40, false, 0, 0);
    Check(handGated.Observe(ToolKind.Pen, 3, 40, false, 2, 0)
              == PalmPhase.Candidate,
          "trial2 palm: 3 count alone never erases");
}

// v0.7.7 palm restore: board verdict was 2 fingers write and
// 3 fingers write instead of erasing. Integration of tracker +
// palm machine exactly as the canvases feed them (ALL contacts).
{
    var tt2 = new DateTime(2026, 12, 20, 2, 0, 0, DateTimeKind.Utc);
    List<(int, double, double, double)> All(TouchContactTracker t) =>
        t.AllContacts.Select(c => (c.Id, c.X, c.Y, c.Size)).ToList();

    // Adjacent fingers landing together, small rub: erases.
    var trA = new TouchContactTracker();
    var palmA = new PalmGestureMachine();
    trA.Down(1, 100, 100, 40, tt2, writerId: 1);
    trA.Down(2, 142, 104, 40, tt2.AddMilliseconds(90), writerId: 1);
    Check(!trA.StrongRubRequired
          && palmA.ObserveContacts(ToolKind.Pen, All(trA), false,
                 trA.TwoContactRubQualified(),
                 trA.StrongRubRequired) == PalmPhase.Idle,
          "v0.7.15: adjacent 2 fingers landing = candidate");
    trA.Move(1, 114, 102, 40, tt2.AddMilliseconds(220));
    trA.Move(2, 156, 106, 40, tt2.AddMilliseconds(220));
    Check(palmA.ObserveContacts(ToolKind.Pen, All(trA), false,
              trA.TwoContactRubQualified(),
              trA.StrongRubRequired) == PalmPhase.Idle,
          "v0.7.15: 14 DIP travel < 18 proof, no erase yet");

    // Established writer + resting palm: rejected for writing,
    // palm drift while writing never erases; a deliberate strong
    // rub afterwards does.
    var trB = new TouchContactTracker();
    var palmB = new PalmGestureMachine();
    trB.Down(1, 100, 100, 40, tt2, writerId: 1);
    trB.Move(1, 130, 102, 40, tt2.AddMilliseconds(900));
    Check(trB.Down(2, 140, 220, 70, tt2.AddMilliseconds(2000),
                   writerId: 1)
          && trB.IsRejected(2) && trB.StrongRubRequired,
          "v0.7.7: resting palm rejected, strong rub required");
    palmB.ObserveContacts(ToolKind.Pen, All(trB), false,
        trB.TwoContactRubQualified(), trB.StrongRubRequired);
    trB.Move(1, 170, 105, 40, tt2.AddMilliseconds(2600));
    trB.Move(2, 146, 222, 70, tt2.AddMilliseconds(2600));
    Check(palmB.ObserveContacts(ToolKind.Pen, All(trB), false,
              trB.TwoContactRubQualified(),
              trB.StrongRubRequired) == PalmPhase.Idle,
          "v0.7.15: resting second contact, no erase");
    trB.Move(1, 202, 105, 40, tt2.AddMilliseconds(2900));
    trB.Move(2, 178, 222, 70, tt2.AddMilliseconds(2900));
    Check(palmB.ObserveContacts(ToolKind.Pen, All(trB), false,
              trB.TwoContactRubQualified(),
              trB.StrongRubRequired) == PalmPhase.Idle,
          "palm-cluster: deliberate 2-finger rub after writing erases -> never");

    // Three fingers landing staggered beside an established
    // writer: hand erases on the landing observation, no move.
    var trC = new TouchContactTracker();
    var palmC = new PalmGestureMachine();
    trC.Down(1, 100, 100, 40, tt2, writerId: 1);
    trC.Move(1, 150, 100, 40, tt2.AddMilliseconds(800));
    trC.Down(2, 185, 104, 40, tt2.AddMilliseconds(900), writerId: 1);
    palmC.ObserveContacts(ToolKind.Pen, All(trC), false,
        trC.TwoContactRubQualified(), trC.StrongRubRequired);
    trC.Down(3, 225, 108, 40, tt2.AddMilliseconds(1050), writerId: 1);
    Check(trC.Count == 3 && trC.ActiveCount == 3
          && palmC.ObserveContacts(ToolKind.Pen, All(trC), false,
                 trC.TwoContactRubQualified(),
                 trC.StrongRubRequired) == PalmPhase.Candidate,
          "trial2 palm: 3 gapped fingers never erase");

    // Blob-split pair moving together is one fingertip: no erase.
    var palmD = new PalmGestureMachine();
    palmD.ObserveContacts(ToolKind.Pen,
        new List<(int, double, double, double)>{(1,100,100,40),(2,114,106,40)}, false);
    Check(palmD.ObserveContacts(ToolKind.Pen,
              new List<(int, double, double, double)>{(1,140,100,40),(2,154,106,40)}, false)
              == PalmPhase.Idle,
          "v0.7.15: blob-split pair (sep<26) never erases");

    // v0.7.15 fringe regression: Sections half-width is EXACT
    // HalfWidthAt (no chunk-vs-whole smoothing kernel), so live
    // and committed edges coincide, single colour, no fringe.
    var secPts = Enumerable.Range(0, 21)
        .Select(i => new InkPoint(i * 5.0, 100, i == 10 ? 1.0 : 0.5))
        .ToList();
    var secs = InkGeometry.Sections(secPts, 4, InkProfile.Standard);
    Check(Math.Abs(secs[10].HalfWidth
              - InkGeometry.HalfWidthAt(4, 1.0, InkProfile.Standard,
                    50, 50)) < 1e-9
          && Math.Abs(secs[5].HalfWidth
              - InkGeometry.HalfWidthAt(4, 0.5, InkProfile.Standard,
                    25, 75)) < 1e-9,
          "v0.7.15: section half-width exact, live==committed");
}

// v0.6.0: partial eraser split, stamp geometry, selection modes.
{
    var line = new Stroke
    {
        Kind = ShapeKind.Freehand, Color = "#FF000000", Width = 4,
        Points = Enumerable.Range(0, 21)
            .Select(i => new InkPoint(i * 10.0, 100)).ToList()
    };
    var pieces = EraserGeometry.SplitStroke(line, 100, 100, 15);
    Check(pieces != null && pieces.Count == 2,
          "partial erase splits stroke into two surviving pieces");
    Check(pieces!.All(pc => pc.Points.All(pt =>
              Math.Abs(pt.X - 100) > 14)),
          "touched part gone, rest remains");
    Check(pieces[0].Points.Min(pt => pt.X) == 0 &&
          pieces[1].Points.Max(pt => pt.X) == 200,
          "both ends survive partial erase");
    Check(EraserGeometry.SplitStroke(line, 100, 400, 15) == null,
          "untouched stroke not split");
    var gone = EraserGeometry.SplitStroke(line, 100, 100, 500);
    Check(gone != null && gone.Count == 0, "fully covered stroke erased");
    // Shape partially erased: rectangle becomes outline pieces.
    var rect = new Stroke
    {
        Kind = ShapeKind.Rectangle, Width = 3,
        Points = new() { new(0, 0), new(200, 120) }
    };
    var rectPieces = EraserGeometry.SplitStroke(rect, 100, 0, 18);
    Check(rectPieces != null && rectPieces.Count >= 1 &&
          rectPieces.All(pc => pc.Kind == ShapeKind.Freehand),
          "shape partial erase keeps surviving outline");

    // Stamp: box corners, outline segments, hit inside, transform.
    var stamp = new Stroke
    {
        Kind = ShapeKind.Stamp, Stamp = StampKind.Star, Width = 3,
        Points = StampGeometry.BoxPoints(100, 100, 30)
    };
    Check(StampGeometry.Segments(stamp).Count == 10,
          "star stamp outline segments");
    Check(ShapeGeometry.HitTest(stamp, 100, 100, 2),
          "stamp hit inside box (movable)");
    var b = ShapeGeometry.Bounds(stamp);
    Check(b.MinX == 70 && b.MaxX == 130, "stamp bounds from corners");
    ShapeGeometry.Translate(stamp, 10, 5);
    Check(ShapeGeometry.Bounds(stamp).MinX == 80,
          "stamp moves with selection transform");
    foreach (var kind in StampGeometry.All)
        Check(StampGeometry.Outline(kind).Count >= 1 &&
              StampGeometry.Outline(kind).All(l => l.Count >= 2),
              $"stamp outline {kind}");
    var cloned = stamp.Clone();
    Check(StampGeometry.IsFilled(StampKind.Star) &&
          StampGeometry.IsFilled(StampKind.Heart) &&
          !StampGeometry.IsFilled(StampKind.Check),
          "stamp filled kinds");
    Check(cloned.Stamp == StampKind.Star && cloned.Kind == ShapeKind.Stamp,
          "stamp clone keeps icon");

    // Selection priority + eraser mode defaults are pure settings.
    var settings = new InkSettings().Normalized();
    Check(settings.SelectionLasso, "lasso is default selection");
    Check(settings.EraserMode == EraserMode.Partial,
          "partial is default eraser mode");
    Check(settings.ShapeThickness == InkPalette.ShapeThicknessDefault,
          "shape thickness default");
}

// v0.6.2: erase path committed once on lift (mask preview drag).
{
    var line = new Stroke
    {
        Kind = ShapeKind.Freehand, Width = 4,
        Points = Enumerable.Range(0, 41)
            .Select(i => new InkPoint(i * 10.0, 100)).ToList()
    };
    var far = new Stroke
    {
        Kind = ShapeKind.Freehand, Width = 4,
        Points = new() { new(0, 900), new(400, 900) }
    };
    var path = new List<EraserGeometry.EraseSample>
    {
        new(100, 100, 18), new(200, 100, 18), new(300, 100, 18)
    };
    var (result, originals, replacements) =
        EraserGeometry.ApplyPath(new List<Stroke> { line, far }, path);
    Check(originals.Count == 1 && originals[0] == line,
          "erase path: only touched stroke is an original");
    Check(result.Contains(far),
          "erase path: far stroke untouched (same object, grid skip)");
    Check(replacements.Count == 2 &&
          replacements.All(pc => pc.Points.All(pt =>
              pt.X <= 80 || pt.X >= 320)),
          "erase path: capsule cut, both ends survive");
    var (r2, o2, _) = EraserGeometry.ApplyPath(
        new List<Stroke> { far }, path);
    Check(o2.Count == 0 && r2.Count == 1 && r2[0] == far,
          "erase path missing everything changes nothing");
    // Circle inside a closed shape, not touching outline: no cut.
    var rect = new Stroke
    {
        Kind = ShapeKind.Rectangle, Width = 3,
        Points = new() { new(0, 0), new(200, 120) }
    };
    Check(EraserGeometry.SplitStroke(rect, 100, 60, 10) == null,
          "erase inside shape outline erases nothing");
    // Stamp is a shape (Shapes-tool click-select target).
    Check(new Stroke { Kind = ShapeKind.Stamp }.IsShape &&
          !new Stroke { Kind = ShapeKind.Freehand }.IsShape,
          "stamp counts as shape, freehand does not");
}

// v0.6.4: stamp size slider wide range both ends.
Check(InkPalette.ClampStampSize(1) == InkPalette.StampSizeMin &&
      InkPalette.ClampStampSize(500) == InkPalette.StampSizeMax &&
      InkPalette.StampSizeMin <= 4 && InkPalette.StampSizeMax >= 72,
      "stamp size clamp wide range");
Check(new InkSettings { StampSize = 999 }.Normalized().StampSize ==
      InkPalette.StampSizeMax, "stamp size setting normalised");

// v0.6.5: one-pass capsule erase + blank first page recolourable.
{
    var line = new Stroke
    {
        Kind = ShapeKind.Freehand, Width = 4,
        Points = Enumerable.Range(0, 41)
            .Select(i => new InkPoint(i * 10.0, 100)).ToList()
    };
    var bounds = ShapeGeometry.Bounds(line);
    var pieces = EraserGeometry.SplitStrokeCapsule(
        line, 100, 100, 300, 100, 18, bounds);
    Check(pieces != null && pieces.Count == 2 &&
          pieces.All(pc => pc.Points.All(pt => pt.X <= 84 || pt.X >= 316)),
          "capsule erase: one pass, swept part gone, ends survive");
    Check(EraserGeometry.SplitStrokeCapsule(
              line, 100, 400, 300, 400, 18, bounds) == null,
          "capsule erase missing stroke changes nothing");
    var diag = EraserGeometry.SplitStrokeCapsule(
        line, 200, 0, 200, 200, 10, bounds);
    Check(diag != null && diag.Count == 2,
          "capsule crossing stroke cuts it");
    var rect = new Stroke
    {
        Kind = ShapeKind.Rectangle, Width = 3,
        Points = new() { new(0, 0), new(200, 120) }
    };
    Check(EraserGeometry.SplitStrokeCapsule(
              rect, 90, 60, 110, 60, 10, ShapeGeometry.Bounds(rect)) == null,
          "capsule inside shape outline erases nothing");
    // Blank start: first page is a blank entry, so page colour
    // recolours it at once (was the generated PDF original page).
    var first = PageEntry.Blank(960, 540, "#FFFFFFFF");
    Check(first.IsBlank && first.WidthPt == 960 && first.HeightPt == 540,
          "blank first page is a recolourable blank entry");
    first.FillColor = "#FF112233";
    var plan = PageSequence.BuildExportPlan(
        new List<PageEntry> { first }, new List<Stroke>());
    Check(plan.Count == 1 && plan[0].Entry.FillColor == "#FF112233",
          "blank first page colour reaches export plan");
    Check(PageSequence.IsModified(
              new List<PageEntry> { first }, 1),
          "blank-only sequence persists (not the untouched original)");
}

// v0.6.5: adaptive glass toolbar contrast.
{
    var dark = ColorMath.GlassStopsFor(10, 15, 25);
    var light = ColorMath.GlassStopsFor(250, 250, 250);
    double Lum(string hex)
    {
        var (_, r, g, b) = ColorMath.SplitHex(hex);
        return ColorMath.Luminance(r, g, b);
    }
    Check(Lum(dark.Bottom) > Lum(light.Bottom),
          "glass pales on dark slide, deepens on light slide");
    Check(dark.Top[1] != 'F' && light.Top[1] != 'F',
          "glass stays translucent (slide shows through)");
    Check(Lum(dark.Border) > 0.8 && Lum(light.Border) > 0.8,
          "glass highlight border bright on both");
}

// v0.6.6: frame-sliced erase queue — a fast swipe is chopped
// into short chunks, no gaps, order preserved, budget small.
{
    var chunks = EraseWorkQueue.ChunkSegment(0, 0, 1000, 0, 20, true);
    Check(chunks.Count >= 18, "fast swipe chopped into many chunks");
    Check(chunks.All(c => Math.Abs(c.Bx - c.Ax) <=
              EraseWorkQueue.MaxChunkLength + 0.001),
          "every chunk within max length");
    Check(chunks[0].Ax == 0 && chunks[^1].Bx == 1000,
          "chunks cover the full swipe");
    bool seamless = true;
    for (int i = 1; i < chunks.Count; i++)
        if (chunks[i].Ax != chunks[i - 1].Bx ||
            chunks[i].Ay != chunks[i - 1].By) seamless = false;
    Check(seamless, "chunks seamless, no coverage gaps");
    var tap = EraseWorkQueue.ChunkSegment(50, 50, 50, 50, 20, true);
    Check(tap.Count == 1 && tap[0].Ax == 50 && tap[0].Bx == 50,
          "tap queues one point chunk");
    var q = new EraseWorkQueue();
    q.EnqueueSegment(0, 0, 500, 300, 70, partial: true);
    q.EnqueueSegment(500, 300, 900, 300, 70, partial: false);
    Check(q.Count > 10 && q.Pending.First().Partial &&
          !q.Pending.Last().Partial,
          "queue preserves order and mode per chunk");
    Check(EraseWorkQueue.FrameBudgetMs < 8,
          "frame budget well under a 16ms frame");
    int drained = 0;
    while (q.TryDequeue(out _)) drained++;
    Check(q.IsEmpty && drained > 10, "queue drains fully");
}


// v0.6.7: eraser one-more-effort — chunk merging under backlog,
// adaptive budget, per-frame gate, predicted tip, clone shell.
{
    // Straight fast swipe merges into few long capsules, exact
    // coverage (same start/end as the unmerged path).
    var q = new EraseWorkQueue();
    q.EnqueueSegment(0, 0, 1000, 0, 20, partial: true);
    int rawCount = q.Count;
    var merged = new List<EraseWorkQueue.Chunk>();
    while (q.TryDequeueMerged(out var c)) merged.Add(c);
    Check(rawCount >= 18 && merged.Count <= 6 &&
          merged[0].Ax == 0 && merged[^1].Bx == 1000 &&
          merged.All(c => c.Length <=
              EraseWorkQueue.MaxMergedLength + 0.001),
          "backlog merge: straight swipe becomes few capsules");
    bool seamless = true;
    for (int i = 1; i < merged.Count; i++)
        if (merged[i].Ax != merged[i - 1].Bx) seamless = false;
    Check(seamless, "merged capsules seamless, no coverage gaps");

    // A sharp corner never merges across the bend.
    var q2 = new EraseWorkQueue();
    q2.EnqueueSegment(0, 0, 200, 0, 20, partial: true);
    q2.EnqueueSegment(200, 0, 200, 200, 20, partial: true);
    var merged2 = new List<EraseWorkQueue.Chunk>();
    while (q2.TryDequeueMerged(out var c)) merged2.Add(c);
    Check(merged2.All(c => !(c.Ax < 200 && c.Bx == 200 && c.By > 0)),
          "merge never cuts across a corner");
    Check(merged2[^1].By == 200, "corner path fully covered");

    // Mode/radius change and lift gaps never merge.
    var q3 = new EraseWorkQueue();
    q3.EnqueueSegment(0, 0, 100, 0, 20, partial: true);
    q3.EnqueueSegment(100, 0, 200, 0, 70, partial: true);
    q3.EnqueueSegment(500, 0, 600, 0, 70, partial: false);
    var merged3 = new List<EraseWorkQueue.Chunk>();
    while (q3.TryDequeueMerged(out var c)) merged3.Add(c);
    Check(merged3.Count == 3 &&
          merged3[0].Radius == 20 && merged3[1].Radius == 70 &&
          !merged3[2].Partial,
          "merge respects radius, mode and lift gaps");

    // Sequence stamps: mask signature inputs are monotonic.
    var q4 = new EraseWorkQueue();
    q4.EnqueueSegment(0, 0, 500, 0, 20, partial: true);
    long first = q4.FirstSeq, last = q4.LastSeq;
    q4.TryDequeue(out _);
    Check(first > 0 && last > first && q4.FirstSeq > first,
          "chunk sequence stamps advance (mask signature)");

    // Merged capsule cut == chunk-by-chunk cut on a long stroke:
    // same surviving ink (within subdivision tolerance).
    Stroke LongLine() => new()
    {
        Kind = ShapeKind.Freehand, Width = 4,
        Points = Enumerable.Range(0, 101)
            .Select(i => new InkPoint(i * 10.0, 100)).ToList()
    };
    var bounds = ShapeGeometry.Bounds(LongLine());
    var oneShot = EraserGeometry.SplitStrokeCapsule(
        LongLine(), 200, 100, 800, 100, 18, bounds);
    List<Stroke> stepwise = new() { LongLine() };
    for (double x = 200; x < 800; x += 56)
    {
        var next = new List<Stroke>();
        foreach (var st in stepwise)
        {
            var pieces = EraserGeometry.SplitStrokeCapsule(
                st, x, 100, Math.Min(800, x + 56), 100, 18,
                ShapeGeometry.Bounds(st));
            if (pieces == null) next.Add(st);
            else next.AddRange(pieces);
        }
        stepwise = next;
    }
    Check(oneShot != null && oneShot.Count == 2 &&
          stepwise.Count == 2 &&
          Math.Abs(oneShot[0].Points[^1].X -
                   stepwise[0].Points[^1].X) < 20 &&
          Math.Abs(oneShot[1].Points[0].X -
                   stepwise[1].Points[0].X) < 20,
          "merged capsule cut matches chunk-by-chunk cut");
    // Audit 4.1: single-pass + segment-interval index. Indexed cut
    // must produce byte-identical pieces to the plain cut, piece
    // bounds must match a rescan, and a long surviving piece must
    // hand back a reusable index.
    {
        Stroke Wavy() => new()
        {
            Kind = ShapeKind.Freehand, Width = 4,
            Points = Enumerable.Range(0, 2000)
                .Select(i => new InkPoint(i * 1.5,
                    300 + 120 * Math.Sin(i * 0.02), 0.4 + (i % 7) * 0.05))
                .ToList()
        };
        var wavy = Wavy();
        var wbounds = ShapeGeometry.Bounds(wavy);
        var index = EraserGeometry.BuildSegmentIndex(wavy);
        Check(index != null && index.BlockCount > 10,
              "segment index built for long freehand stroke");
        Check(EraserGeometry.BuildSegmentIndex(new Stroke
              {
                  Kind = ShapeKind.Freehand,
                  Points = { new(0, 0), new(10, 0) }
              }) == null,
              "segment index skipped for short stroke");
        var plain = EraserGeometry.SplitStrokeCapsule(
            Wavy(), 1400, 200, 1600, 420, 18, wbounds);
        var indexed = EraserGeometry.SplitStrokeCapsuleIndexed(
            wavy, 1400, 200, 1600, 420, 18, wbounds, index);
        Check(plain != null && indexed != null &&
              plain.Count == indexed.Value.Pieces.Count &&
              plain.Zip(indexed.Value.Pieces).All(pair =>
                  pair.First.Points.Count == pair.Second.Points.Count &&
                  pair.First.Points.Zip(pair.Second.Points).All(pt =>
                      pt.First.X == pt.Second.X &&
                      pt.First.Y == pt.Second.Y &&
                      pt.First.P == pt.Second.P)),
              "indexed capsule cut identical to plain cut");
        Check(indexed!.Value.Pieces.Zip(indexed.Value.PieceBounds)
                  .All(pair =>
                      ShapeGeometry.Bounds(pair.First) == pair.Second),
              "piece bounds tracked during cut match rescan");
        Check(indexed.Value.PieceIndexes.Any(ix => ix != null),
              "long surviving piece hands back its segment index");
        // Reuse a handed-back index for the next chunk.
        int longAt = indexed.Value.PieceIndexes
            .FindIndex(ix => ix != null);
        var piece = indexed.Value.Pieces[longAt];
        var pieceBounds = indexed.Value.PieceBounds[longAt];
        var againPlain = EraserGeometry.SplitStrokeCapsule(
            piece, pieceBounds.MinX + 40, pieceBounds.MinY - 50,
            pieceBounds.MinX + 40, pieceBounds.MaxY + 50, 14,
            pieceBounds);
        var againIndexed = EraserGeometry.SplitStrokeCapsuleIndexed(
            piece, pieceBounds.MinX + 40, pieceBounds.MinY - 50,
            pieceBounds.MinX + 40, pieceBounds.MaxY + 50, 14,
            pieceBounds, indexed.Value.PieceIndexes[longAt]);
        Check((againPlain == null) == (againIndexed == null) &&
              (againPlain == null ||
               againPlain.Count == againIndexed?.Pieces.Count),
              "handed-back piece index cuts like plain");
        // Untouched long stroke: null, nothing cloned into pieces.
        Check(EraserGeometry.SplitStrokeCapsuleIndexed(
                  Wavy(), 0, 900, 3000, 900, 18, wbounds,
                  EraserGeometry.BuildSegmentIndex(Wavy())) == null,
              "indexed cut missing long stroke changes nothing");
        // Stroke looping back through the capsule twice: two
        // touched ranges, three surviving pieces.
        var loop = new Stroke
        {
            Kind = ShapeKind.Freehand, Width = 4,
            Points = Enumerable.Range(0, 601)
                .Select(i => new InkPoint(
                    i <= 300 ? i * 2.0 : 1200 - i * 2.0,
                    i <= 300 ? 100 : 160))
                .ToList()
        };
        var loopPieces = EraserGeometry.SplitStrokeCapsuleIndexed(
            loop, 300, 40, 300, 220, 15, ShapeGeometry.Bounds(loop),
            EraserGeometry.BuildSegmentIndex(loop));
        Check(loopPieces != null && loopPieces.Value.Pieces.Count == 3,
              "loop-back stroke cut in both touched ranges");
        // Circle cut bounds twin.
        var circleCut = EraserGeometry.SplitStrokeWithBounds(
            Wavy(), 1500, 410, 60, wbounds);
        Check(circleCut != null &&
              circleCut.Value.Pieces.Zip(circleCut.Value.PieceBounds)
                  .All(pair =>
                      ShapeGeometry.Bounds(pair.First) == pair.Second),
              "circle cut piece bounds match rescan");
        // Stroke starting inside the capsule: its first point is
        // erased, not bulk-cloned as an untouched head.
        var startsInside = new Stroke
        {
            Kind = ShapeKind.Freehand, Width = 4,
            Points = Enumerable.Range(0, 401)
                .Select(i => new InkPoint(100 + i * 1.0, 100)).ToList()
        };
        var headCut = EraserGeometry.SplitStrokeCapsuleIndexed(
            startsInside, 100, 100, 130, 100, 18,
            ShapeGeometry.Bounds(startsInside),
            EraserGeometry.BuildSegmentIndex(startsInside));
        Check(headCut != null && headCut.Value.Pieces.Count == 1 &&
              headCut.Value.Pieces[0].Points[0].X > 145,
              "stroke head inside capsule is erased, not cloned");
    }


    // Adaptive budget: backlog and hand-up drain earn more,
    // a struggling/slow frame caps it, 120 Hz caps it lower.
    double calm = EraseBudgetPolicy.BudgetMs(2, false, 16.7);
    double backlog = EraseBudgetPolicy.BudgetMs(60, false, 16.7);
    double lifted = EraseBudgetPolicy.BudgetMs(60, true, 16.7);
    double slowBoard = EraseBudgetPolicy.BudgetMs(60, true, 33);
    double fastBoard = EraseBudgetPolicy.BudgetMs(60, true, 8.3);
    Check(calm >= 3 && calm <= 4 && backlog > calm &&
          lifted >= backlog && lifted <= 5,
          "budget grows with backlog and after lift, ceiling 5ms");
    Check(slowBoard <= 5 && fastBoard < lifted && fastBoard >= 2.5,
          "budget capped by measured frame interval");
    Check(ViewGeometry.CacheWindow(5, 53, 2).Count == 5
          && ViewGeometry.CacheWindow(0, 53, 2).Count == 3
          && ViewGeometry.CacheWindow(5, 53).Count == 3,
          "pptx: landscape cache window keeps two neighbours");
    Check(PalmLogic.EraseRadius(400, 40) == PalmLogic.MaxEraseRadiusDip
          && PalmLogic.MaxEraseRadiusDip <= 96
          && PalmLogic.TwoFingerEraseRadiusDip <= 52,
          "palm: far fingers cannot make a huge centroid eraser");

    // Background erase engine: sequential chunk cuts, pieces
    // feed later chunks, whole-stroke mode, adopt, clear-all,
    // final expansion + undo bookkeeping — same semantics as
    // the old UI-thread session, off the UI frame.
    {
        Stroke Line(double y, int n = 201) => new()
        {
            Kind = ShapeKind.Freehand, Width = 4,
            Points = Enumerable.Range(0, n)
                .Select(i => new InkPoint(i * 2.0, y)).ToList()
        };
        var l1 = Line(100); var l2 = Line(300);
        var engine = new EraseSessionEngine(new[] { l1, l2 });
        var chunk = new EraseWorkQueue.Chunk(
            200, 60, 200, 140, Radius: 15, Partial: true);
        var reps = engine.CutChunk(chunk);
        Check(reps.Count == 1 && reps[0].Old == l1
              && reps[0].Pieces.Count == 2
              && engine.IsAlive(l2),
              "erase engine: partial chunk cuts one stroke to pieces");
        // Second chunk cuts a surviving piece (sequential).
        var reps2 = engine.CutChunk(new EraseWorkQueue.Chunk(
            80, 60, 80, 140, Radius: 15, Partial: true));
        Check(reps2.Count == 1 && reps2[0].Pieces.Count == 2,
              "erase engine: later chunk cuts surviving piece");
        var (final, originals, replacements) = engine.ExpandFinal();
        Check(final.Count == 4 && originals.Count == 1
              && originals[0] == l1 && replacements.Count == 3
              && final.Contains(l2),
              "erase engine: final expansion + undo bookkeeping");
        // Whole-stroke mode removes the touched stroke only.
        var engine2 = new EraseSessionEngine(new[] { Line(100), Line(300) });
        var whole = engine2.CutChunk(new EraseWorkQueue.Chunk(
            200, 290, 200, 310, Radius: 12, Partial: false));
        Check(whole.Count == 1 && whole[0].Pieces.Count == 0
              && engine2.AliveCount == 1,
              "erase engine: whole-stroke chunk removes touched only");
        // Adopted ink is not cut by earlier chunks, is by later.
        var engine3 = new EraseSessionEngine(new[] { Line(100) });
        engine3.CutChunk(chunk);
        var adopted = Line(100);
        engine3.Adopt(adopted);
        var reps3 = engine3.CutChunk(new EraseWorkQueue.Chunk(
            320, 60, 320, 140, Radius: 15, Partial: true));
        Check(engine3.ExpandFinal().Final.Contains(adopted) == false
              && reps3.Any(r => r.Old == adopted),
              "erase engine: adopted ink cut by later chunks only");
        // Clear-all empties, originals = snapshot.
        var engine4 = new EraseSessionEngine(new[] { Line(100), Line(300) });
        var cleared = engine4.ClearAll();
        var (final4, originals4, _) = engine4.ExpandFinal();
        Check(cleared.Count == 2 && final4.Count == 0
              && originals4.Count == 2,
              "erase engine: clear-all removes every stroke");
        // Untouched chunk changes nothing.
        var engine5 = new EraseSessionEngine(new[] { Line(100) });
        Check(engine5.CutChunk(new EraseWorkQueue.Chunk(
                  200, 500, 260, 500, Radius: 15, Partial: true))
                  .Count == 0
              && engine5.AliveCount == 1,
              "erase engine: untouched chunk is a no-op");
    }

    // Frame gate: many moves in one frame share one budget;
    // the next window (or explicit frame) refills it.
    var gate = new EraseFrameGate();
    double a1 = gate.Allowance(1000, 4.5, 16.7);
    gate.Record(4.5);
    double a2 = gate.Allowance(1005, 4.5, 16.7);
    double a3 = gate.Allowance(1020, 4.5, 16.7);
    gate.Record(4.5);
    gate.BeginFrame(1030);
    double a4 = gate.Allowance(1030, 4.5, 16.7);
    Check(a1 == 4.5 && a2 == 0 && a3 == 4.5 && a4 == 4.5,
          "frame gate shares one budget across move events");

    // Predicted tip: still/slow hand = exact, fast hand extends
    // ahead along velocity, capped.
    var still = ErasePrediction.PredictedTip(100, 100, 100, 0);
    var fast = ErasePrediction.PredictedTip(100, 100, 2000, 0);
    var warp = ErasePrediction.PredictedTip(100, 100, 20000, 0);
    Check(still == (100.0, 100.0) &&
          fast.X > 115 && fast.X <= 130 && fast.Y == 100 &&
          warp.X == 100 + ErasePrediction.MaxExtensionDip,
          "predicted tip extends fast hand only, capped");

    // CloneShell: fields copied, points empty and independent.
    var orig = new Stroke
    {
        Kind = ShapeKind.Freehand, Width = 7, Color = "#FF00FF00",
        Points = new() { new(1, 2), new(3, 4) }
    };
    var shell = orig.CloneShell();
    shell.Points.Add(new InkPoint(9, 9));
    Check(shell.Width == 7 && shell.Color == orig.Color &&
          orig.Points.Count == 2 && shell.Points.Count == 1,
          "clone shell copies fields, not points");

    // Squared distance agrees with the sqrt version.
    Check(Math.Abs(
              EraserGeometry.DistToSegmentSq(50, 30, 0, 0, 100, 0) -
              Math.Pow(EraserGeometry.DistToSegment(50, 30, 0, 0, 100, 0), 2))
          < 1e-9,
          "squared segment distance consistent");
}

// ----- v0.6.8 dirty-region erase mask policy -----
Check(EraseMaskPolicy.UsePerVisualMask(3, 100 * 80, 595 * 842),
      "small dirty rect masks per visual");
Check(EraseMaskPolicy.UsePerVisualMask(0, 0, 595 * 842),
      "no touched visuals needs no layer mask");
Check(!EraseMaskPolicy.UsePerVisualMask(
          EraseMaskPolicy.MaxMaskedVisuals + 1, 100, 595 * 842),
      "many touched visuals fall back to layer mask");
Check(!EraseMaskPolicy.UsePerVisualMask(5, 595 * 842 * 0.9, 595 * 842),
      "page-wide dirty rect falls back to layer mask");
Check(EraseMaskPolicy.UsePerVisualMask(
          EraseMaskPolicy.MaxMaskedVisuals, 595 * 842 * 0.6, 595 * 842),
      "policy boundary stays per visual");
Check(!EraseMaskPolicy.UsePerVisualMask(3, 100, 0),
      "unknown layer area falls back safely");
Check(EraseMaskPolicy.Intersects(0, 0, 10, 10, 10, 5, 20, 15) &&
      !EraseMaskPolicy.Intersects(0, 0, 10, 10, 11, 0, 20, 10) &&
      EraseMaskPolicy.Intersects(0, 0, 100, 100, 40, 40, 50, 50),
      "dirty rect intersection test");


// ----- v0.6.9 GPU render policy -----
Check(RenderPolicy.TierFromRaw(0) == 0 &&
      RenderPolicy.TierFromRaw(1 << 16) == 1 &&
      RenderPolicy.TierFromRaw(2 << 16) == 2 &&
      RenderPolicy.TierFromRaw((2 << 16) | 0xFFFF) == 2,
      "render tier extracted from high word");
Check(RenderPolicy.Label(2) == "Graphics: GPU accelerated (Tier 2)" &&
      RenderPolicy.Label(1) == "Graphics: Partial GPU acceleration (Tier 1)" &&
      RenderPolicy.Label(0) == "Graphics: Software rendering (Tier 0)",
      "about graphics label per tier");
Check(RenderPolicy.ScalingFor(2, interacting: true) == PageScaling.HighQuality &&
      RenderPolicy.ScalingFor(2, interacting: false) == PageScaling.HighQuality &&
      RenderPolicy.ScalingFor(1, interacting: true) == PageScaling.HighQuality &&
      RenderPolicy.ScalingFor(1, interacting: false) == PageScaling.HighQuality,
      "trial9: fixed HighQuality scaling, no settle swap (blink)");
Check(RenderPolicy.ScalingFor(0, interacting: true) == PageScaling.HighQuality &&
      RenderPolicy.ScalingFor(0, interacting: false) == PageScaling.HighQuality,
      "onepath: Tier 0 same fixed HighQuality");
Check(!RenderPolicy.ToolbarShadowEnabled(2) &&
      !RenderPolicy.ToolbarShadowEnabled(1) &&
      !RenderPolicy.ToolbarShadowEnabled(0),
      "onepath: toolbar shadow off on every tier");
Eq(RenderPolicy.CacheRenderAtScale(0.6), 1, "cache scale floors at 1 (crisp downscale)");
Eq(RenderPolicy.CacheRenderAtScale(1.5), 1.5, "cache scale follows UiScale above 1");
Eq(RenderPolicy.CacheRenderAtScale(3), 2, "cache scale capped at 2");
Eq(RenderPolicy.CacheRenderAtScale(double.NaN), 1, "cache scale NaN-safe");
Eq(RenderPolicy.CacheRenderAtScale(0), 1, "cache scale zero-safe");

// ----- v0.7.16 supersampled ink rasterisation -----
Check(InkSupersample.FactorForTier(2) == 3 && InkSupersample.FactorForTier(3) == 3,
      "trial supersample: Tier 2 back to 3x");
Check(InkSupersample.FactorForTier(1) == 3
      && InkSupersample.FactorForTier(0) == 3,
      "trial3 supersample: fixed 3x every PC, no tier scaling");
{
    // Typical board stroke: 200x40 pt at Fit-Width scale ~3.2, DPI 1.
    var plan = InkSupersample.PlanFor(200, 40, 3.2, tier: 2);
    Check(plan.UseBitmap && plan.PixelWidth == 1920 && plan.PixelHeight == 384,
          "supersample: bitmap is exactly factor x display size");
    Check(Math.Abs(plan.EffectiveFactor - 3.0) < 0.01,
          "trial supersample: effective factor 3 at board scale");
    var plan1 = InkSupersample.PlanFor(200, 40, 3.2, tier: 1);
    Check(plan1.UseBitmap && Math.Abs(plan1.EffectiveFactor - 3.0) < 0.01,
          "trial3 supersample: fixed 3x on partial GPU too");
    Check(InkSupersample.PlanFor(200, 40, 3.2, tier: 0).UseBitmap,
          "onepath supersample: Tier 0 same bitmap plan");
    // Page-spanning stroke at high zoom: caps bound the bitmap.
    var huge = InkSupersample.PlanFor(595, 842, 9.0, tier: 2);
    Check(huge.Pixels <= InkSupersample.MaxBitmapPixels
          && huge.PixelWidth <= InkSupersample.MaxBitmapDimension
          && huge.PixelHeight <= InkSupersample.MaxBitmapDimension,
          "supersample: huge stroke bitmap capped, aspect kept");
    // Degenerate input never allocates.
    Check(!InkSupersample.PlanFor(0, 40, 3.2, 2).UseBitmap
          && !InkSupersample.PlanFor(200, -1, 3.2, 2).UseBitmap
          && !InkSupersample.PlanFor(200, 40, 0, 2).UseBitmap
          && !InkSupersample.PlanFor(double.NaN, 40, 3.2, 2).UseBitmap
          && !InkSupersample.PlanFor(200, 40, double.PositiveInfinity, 2).UseBitmap,
          "supersample: degenerate bounds/scale stay vector");
    // Tiny dot still supersamples (instant-ink dot edge smooth).
    var dot = InkSupersample.PlanFor(3, 3, 3.2, tier: 2);
    Check(dot.UseBitmap && dot.PixelWidth >= 19,
          "onepath supersample: tiny dot bitmap still 2x");
}
Check(!InkSupersample.NeedsReRender(3.2, 3.2)
      && !InkSupersample.NeedsReRender(3.2, 3.9)
      && !InkSupersample.NeedsReRender(3.2, 2.7),
      "supersample: small zoom change reuses bitmaps");
Check(InkSupersample.NeedsReRender(3.2, 4.5)
      && InkSupersample.NeedsReRender(3.2, 2.0),
      "supersample: settled zoom far from render scale re-rasterises");
Check(!InkSupersample.NeedsReRender(0, 3.2)
      && !InkSupersample.NeedsReRender(double.NaN, 3.2),
      "supersample: unknown render scale never forces re-render");


// v0.7.3 demo: per-pen thickness, nearest circle, finger floor,
// pointer ownership, pressure smoothing.
Check(InkPalette.NearestPresetIndex(InkPalette.PenThicknessPresets, 2.0) == 1,
      "default thickness lights medium circle");
Check(InkPalette.NearestPresetIndex(InkPalette.PenThicknessPresets, 10.0) == 2,
      "slider 10 lights large circle");
Check(InkPalette.NearestPresetIndex(InkPalette.PenThicknessPresets, 2.2) == 1,
      "slider 2.2 lights medium circle");
{
    var migrated = new InkSettings { PenThickness = 10 }.Normalized();
    Check(migrated.ThicknessFor(PenType.Fountain) == 10 &&
          migrated.ThicknessFor(PenType.Brush) == 10 &&
          migrated.ThicknessFor(PenType.Pencil) == 10,
          "legacy shared thickness migrates to every pen type");
    migrated.SetThicknessFor(PenType.Brush, 19);
    migrated.PenType = PenType.Brush;
    var round = migrated.Normalized();
    Check(round.ThicknessFor(PenType.Brush) == 19 &&
          round.ThicknessFor(PenType.Fountain) == 19 &&
          round.ThicknessFor(PenType.Pencil) == 19 &&
          round.PenThickness == 19 && round.PenType == PenType.Brush,
          "one shared thickness for every pen/brush (v0.7.4 fixed)");
    var bad = new InkSettings
    {
        PenType = (PenType)99,
        PenThicknessByType = new() { ["Brush"] = 999, ["Junk"] = 5 }
    }.Normalized();
    Check(bad.PenType == PenType.Fountain &&
          bad.ThicknessFor(PenType.Brush) == InkPalette.PenThicknessDefault &&
          !bad.PenThicknessByType.ContainsKey("Junk"),
          "invalid pen type/keys normalised away");
}
Check(InkDynamics.FingerPressure(0) == 0.5 &&
      InkDynamics.FingerPressure(8) == 0.5 &&
      InkDynamics.FingerPressure(25) >= 0.5 &&
      InkDynamics.FingerPressure(45) > InkDynamics.FingerPressure(25) &&
      InkDynamics.FingerPressure(200) <= 0.9,
      "finger pressure floor matches pen neutral, press swells");
{
    var owner = new PointerOwnership();
    Check(owner.TryClaim(PointerOwner.Mouse), "first flavour claims drag");
    Check(!owner.TryClaim(PointerOwner.Stylus),
          "promoted duplicate cannot restart drag");
    Check(owner.AdoptByTouch() && owner.Owner == PointerOwner.Touch,
          "touch adopts promoted stroke without restart");
    Check(!owner.TryClaim(PointerOwner.Mouse),
          "promoted mouse ignored while touch owns");
    owner.TakeOverByPen();
    Check(owner.Owner == PointerOwner.Stylus, "real pen wins over finger");
    owner.Release();
    Check(owner.TryClaim(PointerOwner.Touch), "release frees ownership");
}
{
    // Pressure jitter smooths: alternating raw pressure must not
    // scallop width sample-to-sample after FilterPoint + Smooth.
    var raw = Enumerable.Range(0, 21)
        .Select(i => new InkPoint(i * 4.0, 0, i % 2 == 0 ? 0.2 : 0.9))
        .ToList();
    var smooth = InkSmoothing.Smooth(raw);
    double maxJump = 0;
    for (int i = 1; i < smooth.Count; i++)
        maxJump = Math.Max(maxJump, Math.Abs(smooth[i].P - smooth[i - 1].P));
    Check(maxJump < 0.2, "pressure low-pass kills width scalloping");
    var filtered = InkSmoothing.FilterPoint(
        new InkPoint(0, 0, 0.5), new InkPoint(4, 0, 1.0));
    Check(filtered.P > 0.5 && filtered.P < 0.8,
          "live pressure blends slower than position");
}


// v0.7.12 palm rule: 1 contact writes, 2 inert (mistouch),
// 3+ erase immediately; stylus writing protected.
{
    Check(new PalmGestureMachine().Observe(ToolKind.Pen, 2, 40, false, 0, 0)
              == PalmPhase.Idle,
          "v0.7.15: pen + 2 contacts candidate, landing no erase");
    Check(new PalmGestureMachine().Observe(ToolKind.Highlighter, 2, 40, false, 0, 0)
              == PalmPhase.Idle,
          "v0.7.15: highlighter + 2 contacts candidate");
    Check(new PalmGestureMachine().Observe(ToolKind.Pen, 3, 40, false, 0, 0)
              == PalmPhase.Candidate,
          "trial2: pen + 3 contacts candidate only");
    Check(new PalmGestureMachine().ObserveContacts(ToolKind.Highlighter,
              new List<(int, double, double, double)>{(1,0,0,40),(2,50,0,40),(3,100,0,40)},
              false, twoContactRubQualified: false, strongRubRequired: true)
              == PalmPhase.Candidate,
          "trial2: highlighter + 3 gapped fingers candidate");
    Check(new PalmGestureMachine().Observe(ToolKind.Pen, 1, 40, false, 0, 0)
              == PalmPhase.Idle,
          "v0.7.8: pen + 1 contact writes, no palm");
    Check(new PalmGestureMachine().Observe(ToolKind.Pen, 2, 40, true, 0, 0)
              == PalmPhase.Idle,
          "v0.7.8: stylus writing suppresses 2-contact palm erase");
    Check(new PalmGestureMachine().Observe(ToolKind.Pointer, 2, 40, false, 0, 0)
              == PalmPhase.Idle,
          "v0.7.8: pointer + 2 contacts does not palm-erase");
    var liftBack = new PalmGestureMachine();
    liftBack.Observe(ToolKind.Pen, 3, 40, false, 0, 0);
    Check(liftBack.Observe(ToolKind.Pen, 2, 40, false, 10, 0) == PalmPhase.Idle
          && liftBack.Observe(ToolKind.Pen, 1, 40, false, 10, 0) == PalmPhase.Idle
          && liftBack.Lift() == ToolKind.Pen && !liftBack.IsErasing,
          "v0.7.15: erase ends below 2, pen again instantly");
}

// Ink pointer tracker (v0.7.9): every finger is its own ink
// pointer across touch/stylus/mouse ids; 2 inert, 3+ palm.
{
    // Same finger, three flavours at one spot: ONE pointer.
    var dup = new InkPointerTracker();
    Check(dup.Down("touch", 1, 100, 100, 0) == InkPointerEvent.Added
          && dup.Down("stylus", 7, 104, 98, 5) == InkPointerEvent.Duplicate
          && dup.Down("mouse", 0, 102, 101, 9) == InkPointerEvent.Duplicate
          && dup.Count == 1 && !dup.IsMulti,
          "v0.7.9: same finger touch+stylus+mouse aliases to one pointer");
    // Trial fix: any flavour lift ends the finger (boards
    // miss alias lifts; waiting left phantom pointers).
    Check(dup.Up("touch", 1) == 0 && dup.Count == 0,
          "trial: any flavour lift removes aliased pointer");

    // Second finger as distinct stylus id while first writes.
    var two = new InkPointerTracker();
    two.Down("stylus", 1, 200, 200, 0);
    Check(two.Down("stylus", 2, 320, 210, 80) == InkPointerEvent.Added
          && two.Count == 2 && two.IsMulti,
          "v0.7.9: second stylus finger while writing = multi (palm)");
    var (tcx, tcy, tspread) = two.Centroid();
    Check(Math.Abs(tcx - 260) < 1e-9 && Math.Abs(tcy - 205) < 1e-9
          && tspread > 50,
          "v0.7.9: palm centroid is between the two fingers");
    // Third finger joins; lifts drop below 2 only at one left.
    two.Down("touch", 9, 260, 300, 120);
    Check(two.Count == 3 && two.Up("touch", 9) == 2
          && two.Up("stylus", 2) == 1 && !two.IsMulti
          && two.Up("stylus", 1) == 0,
          "v0.7.9: 3 fingers multi, palm ends below 2 pointers");

    // Second finger announced only by a far move (down suppressed).
    var moveOnly = new InkPointerTracker();
    moveOnly.Down("touch", 1, 100, 100, 0);
    Check(moveOnly.Move("stylus", 5, 108, 104, 16)
              == InkPointerEvent.Duplicate && moveOnly.Count == 1,
          "v0.7.9: near unknown move is same-finger alias");
    Check(moveOnly.Move("stylus", 6, 300, 120, 32)
              == InkPointerEvent.Added && moveOnly.IsMulti,
          "v0.7.9: far unknown move is a second finger (palm)");

    // Shared mouse id alternating A,B,A: split into two pointers.
    var shared = new InkPointerTracker();
    shared.Down("mouse", 0, 100, 100, 0);
    shared.Move("mouse", 0, 112, 102, 16);   // finger A moves
    shared.Move("mouse", 0, 300, 110, 32);   // finger B sample
    Check(shared.Move("mouse", 0, 124, 104, 48)
              == InkPointerEvent.Split && shared.Count == 2
          && shared.IsMulti,
          "v0.7.9: shared mouse id alternating A,B,A splits (palm)");
    // Later shared moves attribute to the nearest finger.
    shared.Move("mouse", 0, 312, 112, 64);
    shared.Move("mouse", 0, 136, 106, 80);
    var (scx, _, _) = shared.Centroid();
    Check(Math.Abs(scx - 224) < 1e-9,
          "v0.7.9: shared moves keep both finger positions current");
    Check(shared.Up("mouse", 0) == 0,
          "v0.7.9: shared-id lift ends the whole shared gesture");

    // Fast single-finger writing never splits: samples travel on.
    var fast = new InkPointerTracker();
    fast.Down("mouse", 0, 0, 0, 0);
    bool split = false;
    for (int i = 1; i <= 8; i++)
        split |= fast.Move("mouse", 0, i * 90, i * 6, i * 16)
                 == InkPointerEvent.Split;
    Check(!split && fast.Count == 1,
          "v0.7.9: fast monotonic writing is one pointer, no split");
    // Unknown lift / idle move are harmless.
    Check(fast.Up("touch", 42) == 1
          && new InkPointerTracker().Move("mouse", 0, 5, 5, 0)
             == InkPointerEvent.None,
          "v0.7.9: unknown lift and idle move are no-ops");
}

// Write -> palm erase -> write cycle (v0.7.10): after a
// 2-finger erase the next single finger must write again.
// Board verdict v0.7.9: stuck as eraser until pen tool tapped,
// because aliased flavour lifts never all arrived.
{
    var cycle = new InkPointerTracker();
    var palm = new PalmGestureMachine();
    // 1 finger writes.
    cycle.Down("touch", 1, 100, 100, 0);
    cycle.Down("stylus", 7, 102, 99, 4);   // same finger alias
    cycle.Down("mouse", 0, 101, 100, 8);   // same finger alias
    Check(cycle.Count == 1 && !cycle.IsMulti
          && palm.Observe(ToolKind.Pen, 1, 40, false, 100, 100)
             == PalmPhase.Idle,
          "v0.7.10 cycle: one finger writes, no palm");
    // Second finger: inert pair, no erase (v0.7.12).
    cycle.Down("stylus", 8, 220, 110, 300);
    Check(cycle.IsTwoFinger && !cycle.IsPalm
          && palm.Observe(ToolKind.Pen, cycle.Count, 40, false, 160, 105)
             == PalmPhase.Idle,
          "v0.7.15 cycle: second finger candidate, landing no erase");
    // Third finger: hand erase.
    cycle.Down("touch", 9, 300, 160, 350);
    Check(!cycle.IsPalm
          && palm.Observe(ToolKind.Pen, cycle.Count, 40, false, 200, 120)
             == PalmPhase.Candidate,
          "trial2 cycle: gapped fingers never palm-erase");
    cycle.Move("stylus", 8, 260, 120, 400);
    cycle.Move("touch", 1, 140, 105, 400);
    // One finger lifts (below 3): erase ends instantly; alias
    // lifts of the remainder may never arrive (phantom keys).
    Check(cycle.Up("touch", 9) == 2 && !cycle.IsPalm,
          "v0.7.12 cycle: palm ends below 3 pointers");
    cycle.Up("stylus", 8);
    palm.Lift();
    Check(!palm.IsErasing && palm.Phase == PalmPhase.Idle,
          "v0.7.10 cycle: palm phase idle after rub");
    cycle.Up("touch", 1); // trial: whole finger gone at once
    Check(cycle.Count == 0,
          "trial cycle: no phantom alias remainder");
    // A fresh finger far from the phantom is a new writer, not
    // a second finger joining an erase.
    Check(cycle.IsNewFinger("touch", 2, 500, 400),
          "trial cycle: fresh finger detected after lift");
    // Canvas force-reset on that fresh down: tracker empty,
    // then the finger registers as the single writer.
    cycle.Clear();
    Check(cycle.Down("touch", 2, 500, 400, 900)
             == InkPointerEvent.Added
          && cycle.Count == 1 && !cycle.IsMulti
          && palm.Observe(ToolKind.Pen, 1, 40, false, 500, 400)
             == PalmPhase.Idle,
          "v0.7.10 cycle: next single finger writes after erase");
    // Timeout path: suppressed remainder with no activity is
    // pruned, tracker empty, writing resumes.
    var stale = new InkPointerTracker();
    stale.Down("touch", 1, 100, 100, 0);
    stale.Down("stylus", 2, 220, 100, 100);
    stale.Up("stylus", 2);
    Check(stale.PruneStale(100 + InkPointerTracker.SuppressedResetMs + 1,
                           InkPointerTracker.SuppressedResetMs) == 0
          && stale.Count == 0,
          "v0.7.10 cycle: suppressed remainder expires by timeout");
    Check(stale.Down("touch", 5, 300, 300, 2000)
             == InkPointerEvent.Added && !stale.IsMulti,
          "v0.7.10 cycle: write after timeout reset");
    // All-lift path: every flavour lifts, tracker empty.
    var lifted = new InkPointerTracker();
    lifted.Down("stylus", 1, 100, 100, 0);
    lifted.Down("stylus", 2, 220, 100, 50);
    Check(lifted.Up("stylus", 2) == 1 && lifted.Up("stylus", 1) == 0
          && lifted.Count == 0 && lifted.LastActivityMs == 0,
          "v0.7.10 cycle: all lifted = tracker empty, pen live");
}

// Close-time .ink save prompt (v0.7.10): only when
// annotations/changes exist; No still keeps backend autosave
// (wiring: autosave runs before the prompt, never deleted).
{
    var orig = PageSequence.Default(new List<(double, double)>
        { (595, 842), (595, 842) });
    Check(!PageSequence.CloseSavePromptNeeded(0, orig, 2),
          "v0.7.10 close prompt: untouched PDF closes silently");
    Check(PageSequence.CloseSavePromptNeeded(3, orig, 2),
          "v0.7.10 close prompt: annotated PDF asks .ink save");
    var blank = new List<PageEntry> { PageEntry.Blank(960, 540, "#FFFFFFFF") };
    Check(!PageSequence.CloseSavePromptNeeded(0, blank, 1),
          "v0.7.10 close prompt: untouched blank slide silent");
    Check(PageSequence.CloseSavePromptNeeded(1, blank, 1),
          "v0.7.10 close prompt: annotated blank slide asks");
    var added = PageSequence.Default(new List<(double, double)>
        { (595, 842) });
    added.Add(PageEntry.Blank(595, 842, "#FFFFFFFF"));
    Check(PageSequence.CloseSavePromptNeeded(0, added, 1),
          "v0.7.10 close prompt: added page is a change, asks");
}

// Immediate write after erase (v0.7.11): board verdict was a
// delay after 2-finger erase — writing at once still erased
// with one finger, second touch wrote. Below-2 and fresh-down
// now reset instantly; timeouts are near-zero backstops only.
{
    Check(InkPointerTracker.SuppressedResetMs <= 80
          && InkPointerTracker.PalmStaleResetMs <= 80,
          "v0.7.11 immediate: reset timeouts <= 80 ms");
    var imm = new InkPointerTracker();
    var palm2 = new PalmGestureMachine();
    imm.Down("touch", 1, 100, 100, 0);
    imm.Down("stylus", 7, 102, 99, 4); // alias, one finger
    Check(imm.Count == 1 && !imm.IsMulti,
          "v0.7.11 immediate: one finger writes");
    imm.Down("stylus", 8, 220, 110, 200); // second finger: inert
    Check(imm.IsTwoFinger && !imm.IsPalm
          && palm2.Observe(ToolKind.Pen, imm.Count, 40, false, 160, 105)
             == PalmPhase.Idle,
          "v0.7.15 immediate: two fingers candidate, no erase");
    imm.Down("touch", 9, 300, 160, 220); // third finger: erase
    Check(!imm.IsPalm
          && palm2.Observe(ToolKind.Pen, imm.Count, 40, false, 200, 120)
             == PalmPhase.Candidate,
          "trial2 immediate: three gapped fingers no erase");
    imm.Move("touch", 1, 140, 105, 260);
    imm.Move("stylus", 8, 260, 120, 260);
    imm.Up("touch", 9); // below 3: erase ends, canvas resets
    // One more lifts -> below 2 -> canvas ForceReset instantly
    // (tracker cleared, no suppressed window), even though
    // the remaining finger's alias lifts never arrive.
    Check(imm.Up("stylus", 8) == 1 && !imm.IsMulti,
          "v0.7.11 immediate: below 2 ends palm");
    imm.Clear(); palm2.Lift();
    // FIRST touch right after, same id and same spot as the
    // phantom remainder: writes, does not erase.
    Check(imm.Down("touch", 1, 140, 105, 270)
             == InkPointerEvent.Added
          && imm.Count == 1 && !imm.IsMulti
          && palm2.Observe(ToolKind.Pen, 1, 40, false, 140, 105)
             == PalmPhase.Idle,
          "v0.7.11 immediate: first touch after erase writes");
    imm.Down("stylus", 7, 142, 104, 274); // alias of writer
    imm.Move("touch", 1, 220, 140, 320);
    Check(imm.Count == 1 && !imm.IsMulti,
          "v0.7.11 immediate: stroke continues, no erase");
    // Repeat cycle at once: second finger inert again, lift,
    // immediate write again — no delay either way.
    imm.Down("touch", 2, 340, 150, 400);
    Check(imm.IsTwoFinger && !imm.IsPalm,
          "v0.7.12 immediate: two fingers inert again");
    Check(imm.Up("touch", 2) == 1, "v0.7.11 immediate: lift below 2");
    imm.Clear();
    Check(imm.Down("mouse", 0, 220, 140, 410)
             == InkPointerEvent.Added && !imm.IsMulti,
          "v0.7.11 immediate: write again with no wait");
}

// v0.7.12: 2 fingers inert / 3 erase + close-prompt audit.
// Canvas wiring (commit-on-mistouch, instant reset below 3 /
// pair end, app-close popup) mirrors these pure rules.
{
    var t12 = new InkPointerTracker();
    var p12 = new PalmGestureMachine();
    t12.Down("touch", 1, 100, 100, 0);
    Check(t12.Count == 1 && !t12.IsTwoFinger && !t12.IsPalm
          && p12.Observe(ToolKind.Pen, t12.Count, 40, false, 100, 100)
             == PalmPhase.Idle,
          "v0.7.12: 1 finger writes");
    t12.Down("stylus", 2, 220, 110, 100);
    t12.Move("touch", 1, 180, 130, 160);
    t12.Move("stylus", 2, 300, 140, 160);
    Check(t12.IsTwoFinger && !t12.IsPalm
          && !t12.TwoFingerRubQualified()
          && !PalmLogic.IsCandidate(2, 90, ToolKind.Pen)
          && !PalmLogic.IsPalm(2, 90, false),
          "v0.7.15: 2 fingers both rub = qualified erase");
    t12.Down("touch", 3, 260, 220, 200);
    Check(!t12.IsPalm
          && p12.Observe(ToolKind.Pen, t12.Count, 40, false, 240, 160)
             == PalmPhase.Candidate,
          "trial2: 3rd gapped finger never upgrades to erase");
    Check(t12.Up("touch", 3) == 2
          && p12.Observe(ToolKind.Pen, t12.Count, 40, false, 240, 135)
             == PalmPhase.Idle,
          "v0.7.15: drop to 2 keeps rub erase, below 2 ends");
    t12.Clear(); p12.Lift(); // canvas instant reset
    Check(t12.Down("touch", 1, 180, 130, 260)
             == InkPointerEvent.Added && t12.Count == 1,
          "v0.7.12: fresh finger writes at once after reset");
    // Shared-id split is two fingers: inert, not palm.
    var sh12 = new InkPointerTracker();
    sh12.Down("mouse", 0, 100, 100, 0);
    sh12.Move("mouse", 0, 112, 102, 16);
    sh12.Move("mouse", 0, 300, 110, 32);
    Check(sh12.Move("mouse", 0, 124, 104, 48)
             == InkPointerEvent.Split
          && sh12.IsTwoFinger && !sh12.IsPalm,
          "v0.7.12: shared-id two fingers inert, not palm");
    // Trial cluster rules: bunched/stale contacts are not palm.
    var bunch = new InkPointerTracker();
    bunch.Down("touch", 1, 100, 100, 0);
    bunch.Down("touch", 2, 130, 100, 50);
    bunch.Down("touch", 3, 115, 125, 90);
    Check(bunch.Count == 3 && !bunch.ClusterQualified(100),
          "trial cluster: bunched 3 fingertips not palm");
    var stalePalm = new InkPointerTracker();
    stalePalm.Down("stylus", 21, 100, 100, 0);
    stalePalm.Down("stylus", 25, 300, 120, 5000);
    stalePalm.Down("stylus", 26, 200, 260, 5050);
    Check(!stalePalm.ClusterQualified(5100),
          "trial cluster: stale pointer + 2 fingers not palm");
    Check(stalePalm.Count == 2,
          "trial cluster: stale pointer pruned on next down");
    var palmOk = new InkPointerTracker();
    palmOk.Down("touch", 1, 100, 100, 0);
    palmOk.Down("touch", 2, 140, 105, 30);
    palmOk.Down("touch", 3, 180, 100, 60);
    palmOk.Down("touch", 4, 140, 140, 90);
    palmOk.Down("touch", 5, 185, 145, 110);
    Check(palmOk.ClusterQualified(120),
          "trial cluster: spread fresh palm qualifies");
    // Close prompt audit: recoloured blank slide is a change.
    var recoloured = new List<PageEntry>
        { PageEntry.Blank(960, 540, "#FF112233") };
    Check(PageSequence.CloseSavePromptNeeded(0, recoloured, 1),
          "v0.7.12 close prompt: recoloured blank slide asks");
    var whiteBlank = new List<PageEntry>
        { PageEntry.Blank(960, 540, "#FFFFFFFF") };
    Check(!PageSequence.CloseSavePromptNeeded(0, whiteBlank, 1),
          "v0.7.12 close prompt: untouched white blank silent");
}

// ----- v0.7.13 segmented round colour wheel -----
{
    Check(ColorMath.WheelSegmentAt(0, 0.05) == (0, -1),
          "wheel: centre hub is white segment");
    Check(ColorMath.WheelSegmentColor(0, -1) == "#FFFFFFFF",
          "wheel: hub colour white");
    Check(ColorMath.WheelSegmentAt(0, 0.97) == (0, 0),
          "wheel: top outer segment red ring 0");
    Check(ColorMath.WheelSegmentAt(90, 0.97) == (6, 0),
          "wheel: right outer segment hue 90");
    Check(ColorMath.WheelSegmentAt(0, 0.20) == (0, 5),
          "wheel: inner segment lightest ring");
    Check(ColorMath.WheelSegmentAt(0, 1.05) == null,
          "wheel: outside picks nothing");
    // Dark outside gradually light inside, every hue.
    bool gradient = true;
    for (int hue = 0; hue < ColorMath.WheelHues; hue++)
    {
        double prev = -1;
        for (int ring = 0; ring < ColorMath.WheelRings; ring++)
        {
            var (_, r, g, b) = ColorMath.SplitHex(
                ColorMath.WheelSegmentColor(hue, ring));
            double lum = ColorMath.Luminance(r, g, b);
            if (lum < prev - 0.001) gradient = false;
            prev = lum;
        }
    }
    Check(gradient, "wheel: dark outer to light inner all hues");
    // Segment colour round-trips to itself as nearest (selected ring).
    bool roundTrip = true;
    for (int hue = 0; hue < ColorMath.WheelHues; hue += 3)
        for (int ring = 0; ring < ColorMath.WheelRings; ring++)
            if (ColorMath.NearestWheelSegment(
                    ColorMath.WheelSegmentColor(hue, ring)) != (hue, ring))
                roundTrip = false;
    Check(roundTrip, "wheel: selected ring matches picked segment");
    Check(ColorMath.NearestWheelSegment("#FFFFFFFF") == (0, -1),
          "wheel: white selects hub");
    Check(ColorMath.WheelHues == 24 && ColorMath.WheelRings == 6,
          "wheel: 24 hues x 6 rings touch segments");
}

// ----- v0.7.14 Windows touch gestures off in fullscreen -----
{
    Check(TouchGestureLogic.Values.Count == 21
          && TouchGestureLogic.Values.Any(
              v => v.Name == "TouchGestureSetting")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "ThreeFingerSlideEnabled")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "FourFingerSlideEnabled")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "ThreeFingerTapEnabled")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "FourFingerTapEnabled")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "AllowEdgeSwipe")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "TwoFingerTapEnabled")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "TouchMode_hold")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "Left_Edgy_Enabled")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "ContactVisualization")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "GestureVisualization")
          && TouchGestureLogic.Values.Any(
              v => v.Name == "DisableTLCorner"
                   && v.DisabledValue == 1),
          "gestures: all disturbing switches covered");
    Check(TouchGestureLogic.Values.Single(
              v => v.Name == "FlickMode").DisabledValue == 3
          && TouchGestureLogic.Values.Single(
              v => v.Name == "HoldMode").DisabledValue == 3
          && TouchGestureLogic.KeepsEssentialPen
          && TouchGestureLogic.Values
              .Select(v => v.Id).Distinct().Count() == 21,
          "gestures: pen flick/hold=3, essential pen kept, unique");
    Check(TouchGestureLogic.DisabledValue == 0
          && TouchGestureLogic.ShouldDisable(1)
          && !TouchGestureLogic.ShouldRestore(1)
          && TouchGestureLogic.ShouldRestore(0),
          "gestures: refcount restore only at zero holders");
    var journal = TouchGestureLogic.Values.Select(v =>
        new GestureJournalEntry { KeyPath = v.KeyPath, Name = v.Name,
            Existed = true, Value = 1 }).ToList();
    Check(TouchGestureLogic.JournalValid(journal),
          "gestures: own journal valid for crash restore");
    journal.Add(new GestureJournalEntry {
        KeyPath = @"Software\Evil", Name = "X" });
    Check(!TouchGestureLogic.JournalValid(journal)
          && !TouchGestureLogic.JournalValid(null)
          && !TouchGestureLogic.JournalValid(
              new List<GestureJournalEntry>()),
          "gestures: foreign/corrupt journal never restored");
    // Policy-locked value (EdgeUI denied, v1.0.8 log): never
    // changed -> drops out of the journal; changed+failed stays.
    var mixed = TouchGestureLogic.Values.Select(v =>
        new GestureJournalEntry { KeyPath = v.KeyPath, Name = v.Name,
            Existed = true, Value = 1,
            Changed = v.Name != "AllowEdgeSwipe" }).ToList();
    var failedIds = mixed.Select(e => e.KeyPath + "\\" + e.Name)
        .ToHashSet();
    var remaining = TouchGestureLogic.RemainingAfterRestore(
        mixed, failedIds);
    Check(remaining.Count == 20
          && remaining.All(e => e.Name != "AllowEdgeSwipe"),
          "gestures: denied never-changed value leaves journal");
    Check(TouchGestureLogic.RemainingAfterRestore(
              mixed, new HashSet<string>()).Count == 0,
          "gestures: successful restore clears journal");
    // Audit additions: documented switches only.
    Check(TouchGestureLogic.Values.Any(
              v => v.Name == "DualPressAndHold_Enabled"
                   && v.DisabledValue == 0 && v.EnabledValue == 1)
          && TouchGestureLogic.Values.Any(
              v => v.Name == "DisableBRCorner"
                   && v.DisabledValue == 1 && v.EnabledValue == 0)
          && TouchGestureLogic.Values.Any(
              v => v.Name == "PenWorkspaceButtonDesiredVisibility"
                   && v.DisabledValue == 0 && v.EnabledValue == 1),
          "gestures: dual-hold/BR-corner/pen-workspace covered");
    // Essential pen/touch/pinch guard: every forbidden switch
    // absent by name (TouchGate/MultiTouch would kill input,
    // Zoom/Pan are the teacher's in-app touchpad pinch/scroll,
    // Erase/RightMask are pen eraser/barrel, BL corner is
    // undocumented), and no FlickCommands QWORD key.
    Check(TouchGestureLogic.KeepsEssentialPen
          && TouchGestureLogic.ForbiddenNames.All(
              n => TouchGestureLogic.Values.All(v => v.Name != n))
          && TouchGestureLogic.Values.All(
              v => !v.KeyPath.Contains("FlickCommands")),
          "gestures: essential pen/touch/pinch never blocked");
    // Permanent block covers ALL categories/values, with the
    // right target each way (Disable* 1/0, Wisp modes 3/1,
    // GestureVisualization bitmask 0/31, plain switches 0/1).
    Check(TouchGestureLogic.PermanentValues.Count
              == TouchGestureLogic.Values.Count
          && TouchGestureLogic.Categories.All(
              c => TouchGestureLogic.PermanentValues.Any(
                  v => v.Category == c))
          && TouchGestureLogic.Categories.Count == 8
          && TouchGestureLogic.Values.All(v =>
              TouchGestureLogic.PermanentTarget(v, true)
                  == v.DisabledValue
              && TouchGestureLogic.PermanentTarget(v, false)
                  == v.EnabledValue)
          && TouchGestureLogic.PermanentTarget(
              TouchGestureLogic.Values.Single(
                  v => v.Name == "GestureVisualization"),
              false) == 31
          && TouchGestureLogic.PermanentTarget(
              TouchGestureLogic.Values.Single(
                  v => v.Name == "DisableBRCorner"), true) == 1
          && TouchGestureLogic.PermanentTarget(
              TouchGestureLogic.Values.Single(
                  v => v.Name == "FlickMode"), false) == 1,
          "gestures: permanent block all categories, targets exact");
    // Permanent choice during a hold survives hold restore:
    // journal entry repointed at the permanent target.
    var holdJournal = TouchGestureLogic.Values.Select(v =>
        new GestureJournalEntry { KeyPath = v.KeyPath, Name = v.Name,
            Existed = false, Value = 0, Changed = true }).ToList();
    var flick = TouchGestureLogic.Values.Single(
        v => v.Name == "FlickMode");
    Check(TouchGestureLogic.ApplyPermanentToJournal(
              holdJournal, flick, 3)
          && holdJournal.Single(e => e.Name == "FlickMode")
              is { Existed: true, Value: 3, Changed: true }
          && TouchGestureLogic.JournalValid(holdJournal),
          "gestures: permanent target folded into hold journal");
    // 3+ erase rule unchanged by gesture work.
    Check(!PalmLogic.IsPalm(2, 40, false)
          && !PalmLogic.IsPalm(3, 40, false),
          "trial2 gestures: count alone never erases");
}

// ----- v0.7.15 pen fringe + 2-finger rub -----
{
    // Mistouch: second finger lands, neither travels -> no erase.
    var mis = new InkPointerTracker();
    mis.Down("touch", 1, 100, 100, 0);
    mis.Down("stylus", 2, 180, 110, 100);
    mis.Move("touch", 1, 106, 102, 160);
    Check(!mis.TwoFingerRubQualified(),
          "v0.7.15 rub: mistouch/small move never erases");
    // One finger moves far, other stationary ghost -> no erase.
    mis.Move("touch", 1, 160, 110, 220);
    Check(!mis.TwoFingerRubQualified(),
          "v0.7.15 rub: one moving + stationary ghost no erase");
    // Both rub together from re-anchored pair -> erase.
    mis.Move("touch", 1, 190, 112, 280);
    mis.Move("stylus", 2, 242, 112, 280);
    Check(!mis.TwoFingerRubQualified(),
          "palm-cluster: both travel together still never erases");
    // Opposite directions (pinch) -> no erase.
    var pinch = new InkPointerTracker();
    pinch.Down("touch", 1, 100, 100, 0);
    pinch.Down("stylus", 2, 220, 100, 50);
    pinch.Move("touch", 1, 70, 100, 120);
    pinch.Move("stylus", 2, 250, 100, 120);
    Check(!pinch.TwoFingerRubQualified(),
          "v0.7.15 rub: opposite directions no erase");
    // Writing before second finger lands never counts.
    var w = new InkPointerTracker();
    w.Down("touch", 1, 0, 100, 0);
    w.Move("touch", 1, 300, 100, 500);
    w.Down("stylus", 2, 380, 110, 600);
    w.Move("touch", 1, 310, 100, 660);
    Check(!w.TwoFingerRubQualified(),
          "v0.7.15 rub: pre-pair writing travel not counted");
    // Outline: single smoothing, width preserved on a bend
    // (Chaikin+Bezier double-shrink removed).
    var bend = new List<InkPoint>();
    for (int i = 0; i <= 20; i++)
        bend.Add(new InkPoint(i * 5.0, 100 + i * i * 0.2, 0.5));
    var outline = InkGeometry.RibbonOutline(bend, 4);
    Check(outline.Count >= 10
          && outline.Max(o => o.Y) > 180,
          "v0.7.15 ink: bend outline keeps full extent");
}

// ----- v0.7.17 bug hunt regressions -----
{
    // Blank-page synthetic path: identity must not throw, stable.
    string blankPath = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "anyink-blank-" + Guid.NewGuid().ToString("N") + ".pdf");
    string id1 = AhsAnnotate.Services.AnnotationStore.FileIdentity(blankPath);
    Check(id1.Length == 32 && id1 == AhsAnnotate.Services.AnnotationStore.FileIdentity(blankPath),
          "v0.7.17 blank autosave identity stable, no throw");
    // Corrupt autosave must not parse as empty-over-embedded.
    Check(AhsAnnotate.Services.AnnotationStore.ParseDocument("{broken", new List<(double,double)>{(960,540)}) == null,
          "v0.7.17 corrupt autosave parse null");
    // Whole-stroke erase: crossing long segment middle hits.
    Check(EraserGeometry.SegSegDistSq(0,0,100,0, 50,-10,50,10) == 0,
          "v0.7.17 seg-seg crossing zero");
    Check(EraserGeometry.SegSegDistSq(0,0,100,0, 50,5,50,20) == 25,
          "v0.7.17 seg-seg gap squared");
    // Vertical-only preserveX clamped to no-blank interval.
    var (cx, _) = ViewGeometry.ClampOffset(1000, 600, 500, 700, 2.4, 50, 0, preserveX: true);
    Check(cx == 0, "v0.7.17 preserveX no blank right");
    var (cx2, _) = ViewGeometry.ClampOffset(1000, 600, 500, 700, 2.4, -999, 0, preserveX: true);
    Check(cx2 == -200, "v0.7.17 preserveX clamped left");
    // Update helper: --apply-update args round-trip, relaunch path
    // with spaces carried as one argument (ArgumentList, no quoting).
    string relaunchPath = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "My Documents", "lesson.pdf");
    string[] helperArgs = AhsAnnotate.Services.UpdateService.BuildApplyUpdateArguments(
        123,
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AnyInk.exe"),
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AnyInk-1.0.2.exe"),
        null, relaunchPath);
    Check(AhsAnnotate.Services.UpdateService.TryParseApplyUpdateArgs(
              helperArgs, out var helperReq) &&
          helperReq!.ProcessId == 123 && helperReq.Sha256Digest == null &&
          helperReq.RelaunchArgument == relaunchPath,
          "update helper args round-trip (no PowerShell)");
    // Shell working directory drive root.
    Check(AhsAnnotate.Services.ShellLogic.WorkingDirectory(@"C:\AnyInk.exe") == @"C:\",
          "v0.7.17 shell root working dir");
}

// ----- Premium dock (v1.0.1 trial) -----
Check(DockLogic.MagnifyFactor(0) > 1.08 && DockLogic.MagnifyFactor(0) < 1.11,
      "dock hover light zoom ~1.10");
Check(DockLogic.MagnifyFactor(42) > 0.93 && DockLogic.MagnifyFactor(42) < 0.98,
      "dock neighbour shrinks, no touch/overlap");
Check(DockLogic.MagnifyFactor(200) < 1.01, "dock far icon unmagnified");
Check(DockLogic.TotalScale(1.14, 0, false) <= DockLogic.MaxTotalScale,
      "dock selected+hover capped");
Check(DockLogic.TotalScale(1.0, 0, true) < DockLogic.TotalScale(1.0, 0, false),
      "dock press shrinks");
Check(DockLogic.RiseDip(0) == -4 && DockLogic.RiseDip(300) > -0.1,
      "dock rise falloff");
Check(DockLogic.LabelFor("FullscreenBtn", null, "Fullscreen (F11)")
        == "Fullscreen (F11)", "dock fullscreen label");
Check(DockLogic.LabelFor(null, "Pen", "Pen (P)") == "Pen",
      "dock pen label");
Check(DockLogic.LabelFor("ZoomOutBtn", null, "Zoom out") == "Zoom out",
      "dock zoom label");
Check(DockLogic.ToolLabel(ToolKind.Laser) == "Laser pointer",
      "dock laser label");
{
    // Overlap cap: sweep mouse positions, base combos and the
    // real dock widths/pitches; capped neighbours never touch
    // (half-width sum stays below pitch). Caps computed the way
    // MainWindow.Dock does: from the neighbour's uncapped target.
    bool neverTouch = true;
    foreach (var (wa, wb) in new[]
             { (40.0, 40.0), (44.0, 44.0), (62.0, 40.0),
               (48.0, 40.0), (44.0, 40.0), (40.0, 44.0) })
    foreach (double baseA in new[] { 1.0, 1.12, 1.14 })
    foreach (double baseB in new[] { 1.0, 1.12, 1.14 })
    {
        double pitch = (wa + wb) / 2 + 2; // 1 DIP margins each side
        for (double mx = -pitch; mx <= 2 * pitch; mx += 1.5)
        {
            double uncA = DockLogic.TotalScale(baseA, mx, false);
            double uncB = DockLogic.TotalScale(baseB, mx - pitch, false);
            double capA = DockLogic.OverlapCap(wa, wb, pitch, uncB);
            double capB = DockLogic.OverlapCap(wb, wa, pitch, uncA);
            double scaleA = DockLogic.TotalScale(baseA, mx, false, capA);
            double scaleB = DockLogic.TotalScale(
                baseB, mx - pitch, false, capB);
            if (wa * scaleA / 2 + wb * scaleB / 2 >= pitch)
                neverTouch = false;
        }
        // Resting (no hover): selected base capped, plain at 1.0.
        double restCapA = DockLogic.OverlapCap(wa, wb, pitch,
            Math.Min(baseB, DockLogic.MaxTotalScale));
        double restCapB = DockLogic.OverlapCap(wb, wa, pitch,
            Math.Min(baseA, DockLogic.MaxTotalScale));
        double restA = Math.Min(baseA, restCapA);
        double restB = Math.Min(baseB, restCapB);
        if (wa * restA / 2 + wb * restB / 2 >= pitch)
            neverTouch = false;
    }
    Check(neverTouch, "dock overlap cap: neighbours never touch");
    Check(DockLogic.OverlapCap(40, 40, 42, 1.0) < 1.14,
          "dock cap limits selected base at rest");
    Check(DockLogic.OverlapCap(40, 40, 42, 1.14) == 1.0,
          "dock cap floors plain neighbour at layout size");
    // Disabled: no magnification, no press shrink, capped base.
    Eq(DockLogic.TotalScale(1.0, 0, false, enabled: false), 1.0,
       "dock disabled never magnifies");
    Eq(DockLogic.TotalScale(1.0, 0, true, enabled: false), 1.0,
       "dock disabled never press-shrinks");
    Check(DockLogic.TotalScale(1.14, 0, false,
              DockLogic.OverlapCap(40, 40, 42, 1.0),
              enabled: false) < 1.14,
          "dock disabled selected rests capped");
}

{
    // Live chunk open chains: simplified, endpoints exact (butt joint full width)
    var lefts = Enumerable.Range(0, 40).Select(i => ((double)i * 0.3, -1.0)).ToList();
    var rights = Enumerable.Range(0, 40).Select(i => ((double)i * 0.3, 1.0)).ToList();
    var (ol, orr) = InkGeometry.OpenChains(lefts, rights);
    Check(ol.Count < 10 && ol[0] == lefts[0] && ol[^1] == lefts[^1]
          && orr[0] == rights[0] && orr[^1] == rights[^1],
          "live open chains simplified, butt ends exact");
    var dense = InkSmoothing.FilterPoint(new InkPoint(0,0,.5), new InkPoint(10,0,.5), 2);
    var sparse = InkSmoothing.FilterPoint(new InkPoint(0,0,.5), new InkPoint(10,0,.5), 16);
    Check(dense.X < sparse.X, "dt-aware filter: dense packets no lag compounding");
}

Check(PinchZoomLogic.Qualifies(200, 240, 10), "pinch out qualifies");
Check(PinchZoomLogic.Qualifies(240, 200, 10), "pinch in qualifies");
Check(!PinchZoomLogic.Qualifies(200, 204, 60), "rub/pan stable separation no pinch");
Check(!PinchZoomLogic.Qualifies(30, 80, 0), "pinch too-close fingers rejected");
Check(Math.Abs(PinchZoomLogic.Factor(200,220)-1.1)<1e-9, "pinch factor");
Check(PinchZoomLogic.Factor(200,400)==1.22, "pinch factor clamped");
{
    // Combined centroid math: page point under the old centroid
    // lands exactly under the new centroid at the new scale
    // (zoom-then-pan drifted by pan x (1 - factor)).
    var (sc, ox, oy) = PinchZoomLogic.Transform(
        400, 300, 460, 340, factor: 1.2,
        scale: 2.0, offsetX: 100, offsetY: 50,
        minScale: 0.15, maxScale: 9.0,
        locked: false, verticalOnly: false);
    Eq(sc, 2.4, "pinch transform scale");
    double pageX = (400 - 100) / 2.0, pageY = (300 - 50) / 2.0;
    Eq(ox + pageX * sc, 460, "pinch centroid anchored X");
    Eq(oy + pageY * sc, 340, "pinch centroid anchored Y");
    // Pure pan (factor 1) shifts offset by exactly the centroid delta.
    var (_, px, py) = PinchZoomLogic.Transform(
        400, 300, 430, 280, 1.0, 2.0, 100, 50, 0.15, 9.0, false, false);
    Eq(px, 130, "pinch pure pan X");
    Eq(py, 30, "pinch pure pan Y");
    // Locked: nothing moves. Vertical-only: X offset frozen.
    var lockedT = PinchZoomLogic.Transform(
        400, 300, 460, 340, 1.2, 2.0, 100, 50, 0.15, 9.0, true, false);
    Check(lockedT == (2.0, 100.0, 50.0), "pinch locked no change");
    var vertT = PinchZoomLogic.Transform(
        400, 300, 460, 340, 1.2, 2.0, 100, 50, 0.15, 9.0, false, true);
    Eq(vertT.OffsetX, 100, "pinch vertical-only freezes X");
    Eq(vertT.OffsetY + pageY * vertT.Scale, 340,
       "pinch vertical-only anchors Y");
    // Scale clamp still anchors at the clamped scale.
    var clampT = PinchZoomLogic.Transform(
        400, 300, 400, 300, 100.0, 2.0, 100, 50, 0.15, 9.0, false, false);
    Eq(clampT.Scale, 9.0, "pinch scale clamped");
    Eq(clampT.OffsetX + pageX * 9.0, 400, "pinch clamped anchor X");
    // Activation catch-up applies accumulated travel in full.
    Eq(PinchZoomLogic.ActivationFactor(200, 260), 1.3,
       "pinch activation catch-up full factor");
    Check(PinchZoomLogic.ActivationFactor(200, 260)
          > PinchZoomLogic.Factor(200, 260),
          "pinch catch-up exceeds per-move clamp");
    Eq(PinchZoomLogic.ActivationFactor(200, 200), 1.0,
       "pinch activation no travel no zoom");
}
{
    // Eyedropper duplicate flavour: same spot + milliseconds =
    // same tap (swallow); later or far = a real new tap.
    Check(EyedropperLogic.IsDuplicatePick(1050, 1000, 3, 4),
          "eyedropper duplicate flavour swallowed");
    Check(!EyedropperLogic.IsDuplicatePick(2000, 1000, 0, 0),
          "eyedropper later tap at same spot allowed");
    Check(!EyedropperLogic.IsDuplicatePick(1050, 1000, 200, 0),
          "eyedropper far second finger allowed");
    Check(!EyedropperLogic.IsDuplicatePick(
              1000, double.NegativeInfinity, 0, 0),
          "eyedropper no pick yet, nothing duplicate");
}
{
    // Erase chunks in page coords at enqueue: chunk cap and
    // merge caps scale with the caller's coordinate space, so a
    // 56-DIP chunk at view scale 2 is 28 page points and merged
    // capsules stay within 6 chunks in page space.
    var q = new EraseWorkQueue();
    q.EnqueueSegment(0, 0, 280, 0, radius: 10, partial: true,
                     maxChunkLength: 28, mergeTolerance: 0.375);
    Check(q.Count == 10, "erase page-space chunk count");
    var merged = new List<EraseWorkQueue.Chunk>();
    while (q.TryDequeueMerged(out var c)) merged.Add(c);
    Check(merged.All(c => c.Length <= 28 * 6 + 0.001),
          "erase page-space merged cap");
    Check(merged[0].Ax == 0 && merged[^1].Bx == 280,
          "erase page-space coverage exact");
    var pieces = EraseWorkQueue.ChunkSegment(
        0, 0, 100, 0, 5, true, maxChunkLength: 28);
    Check(pieces.All(c => c.Length <= 28 + 0.001),
          "erase ChunkSegment honours scaled cap");
}
{
    var table = new Stroke { Kind = ShapeKind.Table, TableRows = 2, TableCols = 3,
        Points = { new InkPoint(0,0), new InkPoint(300,0), new InkPoint(300,100), new InkPoint(0,100) } };
    Check(ShapeGeometry.Segments(table).Count == 3 + 4, "table grid lines rows+cols");
    Check(!ShapeGeometry.HitTest(table, 150, 25, 2),
          "table cell interior selects nothing (lasso/rect for whole)");
    Check(ShapeGeometry.TableLineHit(table, 150, 50, 2) is { IsRow: true, Index: 1 },
          "table row line hit selects only that line");
    Check(ShapeGeometry.TableLineHit(table, 100, 25, 2) is { IsRow: false, Index: 1 },
          "table column line hit");
    Check(ShapeGeometry.TableLineHit(table, 150, 25, 2) == null,
          "table cell centre hits no line");
    // Drag middle row line down: spacing opens above it.
    ShapeGeometry.MoveTableLine(table, true, 1, 150, 80);
    Check(Math.Abs(table.TableRowPositions[1] - 0.8) < 1e-9,
          "table row line dragged to custom fraction");
    Check(Math.Abs(ShapeGeometry.TableLineSegment(table, true, 1).Y1 - 80) < 1e-9,
          "table segments honour custom line position");
    // Neighbour clamp: cannot cross the border line.
    ShapeGeometry.MoveTableLine(table, true, 1, 150, 500);
    Check(table.TableRowPositions[1] < 1, "table line clamped before neighbour");
    ShapeGeometry.MoveTableLine(table, true, 1, 150, 80);
    // Border drag moves edge, interior line stays on the page.
    ShapeGeometry.MoveTableLine(table, true, 2, 150, 150);
    Check(Math.Abs(ShapeGeometry.Bounds(table).MaxY - 150) < 1e-9 &&
          Math.Abs(ShapeGeometry.TableLineSegment(table, true, 1).Y1 - 80) < 1e-9,
          "table border drag keeps interior line in place");
    var clone = table.Clone(10, 5);
    Check(clone.TableRows == 2 && clone.TableCols == 3 && clone.Points[0].X == 10, "table clone keeps size");
    Check(clone.TableRowPositions.SequenceEqual(table.TableRowPositions),
          "table clone keeps custom line positions");
    clone.TableRowPositions[1] = 0.5;
    Check(table.TableRowPositions[1] != 0.5, "table clone positions independent");
    ShapeGeometry.Translate(table, 20, 10);
    Check(ShapeGeometry.Bounds(table).MinX == 20, "table move");
    // Rotated table: local coords still find the line.
    var rot = new Stroke { Kind = ShapeKind.Table, TableRows = 2, TableCols = 2,
        Points = { new InkPoint(100,0), new InkPoint(200,100),
                   new InkPoint(100,200), new InkPoint(0,100) } };
    Check(ShapeGeometry.TableLineHit(rot, 100, 100, 2) != null,
          "rotated table centre line hit");
}

// Single large-contact palm (board merges palm into one contact):
// averaged size + rub proof only; resting/flat finger never
// erases; established writer never switches.
{
    var low = SinglePalmClassifier.ThresholdsFor(PalmSensitivity.Low);
    var med = SinglePalmClassifier.ThresholdsFor(PalmSensitivity.Medium);
    var high = SinglePalmClassifier.ThresholdsFor(PalmSensitivity.High);
    Check(low.EnterDip > med.EnterDip && med.EnterDip == high.EnterDip
          && Math.Abs(med.EnterDip - 30 * PalmAreaModule.FallbackDipPerMm) < 0.01
          && Math.Abs(med.ExitDip - 20 * PalmAreaModule.FallbackDipPerMm) < 0.01
          && med.ExitDip < med.EnterDip && med.MinSamples == 2
          && high.MinSamples == 2
          && new SinglePalmClassifier().Sensitivity
             == PalmSensitivity.Medium
          && SinglePalmClassifier.ParseSensitivity("high")
             == PalmSensitivity.High
          && SinglePalmClassifier.ParseSensitivity("bogus")
             == PalmSensitivity.Medium,
          "singlePalm: sensitivity thresholds, Medium default");

    // Rubbing palm heel at Medium: 90 DIP average over 3 frames
    // plus travel qualifies; then size shrinking keeps Palm lock.
    var palm = new SinglePalmClassifier();
    Check(palm.Begin(1, 130, 100, 100, 0) == SinglePalmIntent.Candidate
          && palm.Observe(1, 132, 110, 100, 16)
             == SinglePalmIntent.Candidate
          && palm.Observe(1, 128, 126, 100, 32)
             == SinglePalmIntent.Palm
          && palm.Observe(1, 40, 140, 100, 48)
             == SinglePalmIntent.Palm
          && palm.Diagnostic().Contains("avgSize=")
          && palm.Diagnostic().Contains("sensitivity=Medium")
          && palm.Diagnostic().Contains("avgMm=")
          && palm.Diagnostic().Contains("zone=")
          && palm.Diagnostic().Contains("dipPerMm="),
          "singlePalm: averaged large contact + rub = palm, locked");
    Check(palm.End(1) && palm.Intent == SinglePalmIntent.None,
          "singlePalm: lift resets, candidate reported for log");

    // Resting palm: huge but stationary never erases.
    var rest = new SinglePalmClassifier();
    rest.Begin(1, 130, 100, 100, 0);
    rest.Observe(1, 130, 101, 100, 100);
    Check(rest.Observe(1, 130, 100, 101, 300)
          == SinglePalmIntent.Candidate,
          "singlePalm: resting large contact never erases");

    // Flat finger writing (55 DIP) locks Writer by travel; later
    // flattening to 95 in the same contact never switches.
    var flat = new SinglePalmClassifier();
    flat.Begin(1, 65, 0, 0, 0);
    flat.Observe(1, 66, 14, 0, 16);
    Check(flat.Observe(1, 65, 28, 0, 32) == SinglePalmIntent.Writer
          && flat.Observe(1, 140, 60, 0, 64)
             == SinglePalmIntent.Writer
          && flat.Observe(1, 140, 90, 0, 96)
             == SinglePalmIntent.Writer,
          "singlePalm: flat finger writes, intent lock holds");

    // Adopted established writer: huge size from the first touch
    // frame still never becomes a palm.
    var adopted = new SinglePalmClassifier();
    Check(adopted.Begin(1, 130, 0, 0, 0,
                        writerAlreadyEstablished: true)
          == SinglePalmIntent.Writer
          && adopted.Observe(1, 130, 40, 0, 32)
             == SinglePalmIntent.Writer,
          "singlePalm: established writer never switches");

    // One size spike cannot qualify (multi-frame average), and
    // hysteresis keeps/drops the candidate at the exit threshold.
    var spike = new SinglePalmClassifier();
    spike.Begin(1, 190, 0, 0, 0);
    spike.Observe(1, 60, 4, 0, 16); // avg 125: candidate
    Check(spike.Observe(1, 60, 8, 0, 32)
          == SinglePalmIntent.Candidate // avg 103 > exit: held
          && spike.Observe(1, 60, 12, 0, 48)
             == SinglePalmIntent.Undecided, // avg 60 < exit 76: dropped
          "singlePalm: spike averaged out, hysteresis exit");

    // Ambiguous size (70) travelling far locks Writer; unknown
    // size (0) also locks Writer and late size cannot switch.
    var amb = new SinglePalmClassifier();
    amb.Begin(1, 95, 0, 0, 0);
    amb.Observe(1, 95, 40, 0, 16);
    Check(amb.Observe(1, 95, 80, 0, 32) == SinglePalmIntent.Writer
          && amb.Observe(1, 140, 120, 0, 48)
             == SinglePalmIntent.Writer,
          "singlePalm: ambiguous long contact locks writer");
    var unknown = new SinglePalmClassifier();
    unknown.Begin(1, 0, 0, 0, 0);
    Check(unknown.Observe(1, 0, 30, 0, 16)
          == SinglePalmIntent.Writer
          && unknown.Observe(1, 140, 60, 0, 32)
             == SinglePalmIntent.Writer,
          "singlePalm: size-less board writes, late size ignored");
    // Ambiguous 20-30 mm (dipPerMm=1: DIP == mm here): steady
    // 25 mm writing stays writer-side; 15 -> 29 mm ramp + rub
    // proves a settling palm.
    var steadyAmb = new SinglePalmClassifier();
    steadyAmb.Begin(1, 25, 0, 0, 0, dipPerMm: 1);
    steadyAmb.Observe(1, 25, 10, 0, 16);
    Check(steadyAmb.Observe(1, 25, 20, 0, 32)
          != SinglePalmIntent.Palm,
          "singlePalm: steady ambiguous 25mm never erases");
    var rampAmb = new SinglePalmClassifier();
    rampAmb.Begin(1, 15, 0, 0, 0, dipPerMm: 1);
    rampAmb.Observe(1, 29, 10, 0, 16);
    Check(rampAmb.Observe(1, 29, 20, 0, 32)
          == SinglePalmIntent.Palm,
          "singlePalm: ambiguous ramp+rub proves palm");

    // Suppression: second contact / stylus writing / non-ink tool
    // never qualify a large rubbing contact.
    var supp = new SinglePalmClassifier();
    supp.Begin(1, 130, 0, 0, 0);
    supp.Observe(1, 130, 12, 0, 16, contactCount: 2);
    Check(supp.Observe(1, 130, 24, 0, 32, contactCount: 2)
          != SinglePalmIntent.Palm
          && supp.Observe(1, 130, 36, 0, 48, stylusWriting: true)
             != SinglePalmIntent.Palm
          && supp.Observe(1, 130, 48, 0, 64, inkTool: false)
             != SinglePalmIntent.Palm,
          "singlePalm: multi/stylus/non-ink never qualify");

    // Sensitivity: 120 DIP (32mm) rub qualifies at High with
    // 2 samples; 90 DIP (24mm ambiguous, steady) never at Low.
    var hi = new SinglePalmClassifier
        { Sensitivity = PalmSensitivity.High };
    hi.Begin(1, 120, 0, 0, 0);
    Check(hi.Observe(1, 120, 22, 0, 16) == SinglePalmIntent.Palm,
          "singlePalm: High sensitivity qualifies smaller palm");
    var lo = new SinglePalmClassifier
        { Sensitivity = PalmSensitivity.Low };
    lo.Begin(1, 90, 0, 0, 0);
    lo.Observe(1, 90, 16, 0, 16);
    Check(lo.Observe(1, 90, 32, 0, 32) != SinglePalmIntent.Palm,
          "singlePalm: Low sensitivity rejects 90 DIP contact");
    // Sensitivity change mid-contact does not re-judge it.
    lo.Sensitivity = PalmSensitivity.High;
    Check(lo.Observe(1, 90, 48, 0, 48) != SinglePalmIntent.Palm
          && lo.ActiveSensitivity == PalmSensitivity.Low,
          "singlePalm: mid-contact sensitivity change inert");

    // Palm machine: qualified single palm erases and continues at
    // one contact; unqualified/stylus never start it
    // (any tool starts it since Post16Fix6).
    var machine = new PalmGestureMachine();
    Check(machine.ObserveSinglePalm(ToolKind.Pen, false, false)
          == PalmPhase.Idle
          && machine.ObserveSinglePalm(ToolKind.Pen, true, true)
             == PalmPhase.Idle
          && machine.ObserveSinglePalm(ToolKind.Pen, true, false)
             == PalmPhase.Erasing
          && machine.IsSinglePalm
          && machine.Observe(ToolKind.Pen, 1, 90, false, 10, 0)
             == PalmPhase.Erasing
          && machine.Lift() == ToolKind.Pen
          && !machine.IsSinglePalm && !machine.IsErasing,
          "singlePalm: machine session continues at 1, lift ends");

    // Ink pointer tracker carries contact size + writer proof;
    // size-less alias flavours do not erase the reported size.
    var sized = new InkPointerTracker();
    sized.Down("touch", 1, 100, 100, 0, contactSizeDip: 90);
    sized.Down("stylus", 7, 102, 100, 4);
    Check(sized.Count == 1 && sized.SingleContactSizeDip == 90
          && sized.MaxContactSizeDip == 90
          && !sized.IsEstablishedWriter(100),
          "singlePalm: tracker keeps touch size across alias");
    sized.Move("touch", 1, 130, 100, 100, contactSizeDip: 55);
    Check(sized.SingleContactSizeDip == 55
          && sized.IsEstablishedWriter(100),
          "singlePalm: tracker size updates, writer established");
}


// ----- Security: update digest/hosts/helper + .ink limits -----
{
    string hex = new string('a', 64);
    string withDigest = $$"""
        {"tag_name":"v9.9.9","html_url":"https://github.com/Ahsann4567/AnyInk/releases/tag/v9.9.9",
         "assets":[{"name":"AnyInk.exe","size":222,"digest":"sha256:{{hex.ToUpperInvariant()}}",
          "browser_download_url":"https://github.com/Ahsann4567/AnyInk/releases/download/v9.9.9/AnyInk.exe"}]}
        """;
    var rd = UpdateService.ParseRelease(withDigest, new AppVersion(1, 0, 1));
    Check(rd.Status == UpdateCheckStatus.UpdateAvailable &&
          rd.Info!.Sha256Digest == hex,
          "asset sha256 digest parsed + normalised");
    string badDigest = withDigest.Replace("sha256:" + hex.ToUpperInvariant(),
                                          "sha256:not-hex");
    Check(UpdateService.ParseRelease(badDigest, new AppVersion(1, 0, 1)).Status
              == UpdateCheckStatus.NoAsset,
          "malformed digest asset not offered (fail closed)");
    string noDigest = withDigest.Replace(
        "\"digest\":\"sha256:" + hex.ToUpperInvariant() + "\",", "");
    var rn = UpdateService.ParseRelease(noDigest, new AppVersion(1, 0, 1));
    Check(rn.Status == UpdateCheckStatus.UpdateAvailable &&
          rn.Info!.Sha256Digest == null,
          "absent digest keeps size/MZ path");
    string bothArch = $$"""
        {"tag_name":"v9.9.9","html_url":"https://github.com/Ahsann4567/AnyInk/releases/tag/v9.9.9",
         "assets":[{"name":"AnyInk-Portable.exe","size":222,
          "browser_download_url":"https://github.com/Ahsann4567/AnyInk/releases/download/v9.9.9/AnyInk-Portable.exe"},
         {"name":"AnyInk-Portable-x86.exe","size":111,
          "browser_download_url":"https://github.com/Ahsann4567/AnyInk/releases/download/v9.9.9/AnyInk-Portable-x86.exe"}]}
        """;
    Check(UpdateService.ParseRelease(bothArch, new AppVersion(1,0,1), x86: true)
              .Info!.AssetSize == 111
          && UpdateService.ParseRelease(bothArch, new AppVersion(1,0,1), x86: false)
              .Info!.AssetSize == 222,
          "updater never crosses x86/x64 architecture");
    Check(UpdateService.TryNormalizeSha256Digest("sha256:" + hex) == hex &&
          UpdateService.TryNormalizeSha256Digest(hex) == hex &&
          UpdateService.TryNormalizeSha256Digest("md5:" + hex) == null &&
          UpdateService.TryNormalizeSha256Digest("sha256:abc") == null &&
          UpdateService.TryNormalizeSha256Digest(null) == null,
          "digest normalisation strict");

    Check(UpdateService.IsTrustedDownloadUrl(
              "https://github.com/Ahsann4567/AnyInk/releases/download/v1/AnyInk.exe") &&
          UpdateService.IsTrustedDownloadUrl(
              "https://release-assets.githubusercontent.com/x?sig=1") &&
          UpdateService.IsTrustedDownloadUrl(
              "https://objects.githubusercontent.com/x") &&
          !UpdateService.IsTrustedDownloadUrl(
              "https://raw.githubusercontent.com/x") &&
          !UpdateService.IsTrustedDownloadUrl(
              "https://github.com.evil.example/x") &&
          !UpdateService.IsTrustedDownloadUrl(
              "https://evilgithubusercontent.com/x") &&
          !UpdateService.IsTrustedDownloadUrl("http://github.com/x") &&
          !UpdateService.IsTrustedDownloadUrl("https://github.com:8443/x"),
          "download host allowlist exact (no wildcard subdomains)");

    string dir = Path.Combine(Path.GetTempPath(),
        "anyink-sec-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        // Digest verification against a real file.
        string f = Path.Combine(dir, "AnyInk-9.9.9.exe");
        File.WriteAllBytes(f, new byte[] { (byte)'M', (byte)'Z', 1, 2, 3 });
        string real = UpdateService.ComputeSha256Hex(f);
        Check(UpdateService.Sha256MatchesFile(f, "sha256:" + real) &&
              !UpdateService.Sha256MatchesFile(f, hex) &&
              !UpdateService.Sha256MatchesFile(f, "junk"),
              "sha256 file verification");

        // Helper argument validation.
        Check(!UpdateService.TryParseApplyUpdateArgs(
                  new[] { "--apply-update", "0", @"C:\A\AnyInk.exe",
                          @"C:\T\AnyInk-9.9.9.exe", "-" }, out _),
              "helper rejects pid 0");
        Check(!UpdateService.TryParseApplyUpdateArgs(
                  new[] { "--apply-update", "5",
                          Path.Combine(dir, "AnyInk.exe"),
                          Path.Combine(dir, "evil.exe"), "-" }, out _),
              "helper rejects non-AnyInk-<version> source");
        Check(!UpdateService.TryParseApplyUpdateArgs(
                  new[] { "--apply-update", "5", f, f, "-" }, out _),
              "helper rejects target == source");
        Check(!UpdateService.TryRunApplyUpdateHelper(
                  new[] { @"C:\My Documents\lesson.pdf" }),
              "normal launch is not a helper invocation");

        // Full swap with a dead pid: target replaced, backup gone.
        // (Relaunch of the fake MZ target fails harmlessly here.)
        string target = Path.Combine(dir, "AnyInk.exe");
        File.WriteAllBytes(target, new byte[] { (byte)'M', (byte)'Z', 9 });
        byte[] newBytes = { (byte)'M', (byte)'Z', 7, 7, 7, 7 };
        File.WriteAllBytes(f, newBytes);
        string[] swapArgs = UpdateService.BuildApplyUpdateArguments(
            int.MaxValue, target, f,
            UpdateService.ComputeSha256Hex(f), null);
        Check(UpdateService.TryRunApplyUpdateHelper(swapArgs) &&
              File.ReadAllBytes(target).SequenceEqual(newBytes) &&
              !File.Exists(target + ".old"),
              "helper swaps exe and removes backup");
        // Digest mismatch: swap refused, target untouched.
        File.WriteAllBytes(f, new byte[] { (byte)'M', (byte)'Z', 1 });
        string[] badArgs = UpdateService.BuildApplyUpdateArguments(
            int.MaxValue, target, f, hex, null);
        Check(UpdateService.TryRunApplyUpdateHelper(badArgs) &&
              File.ReadAllBytes(target).SequenceEqual(newBytes),
              "helper refuses digest mismatch, keeps old exe");

        // Stale-download cleanup keeps a newer pending download.
        string upd = Path.Combine(dir, "updates");
        Directory.CreateDirectory(upd);
        foreach (string n in new[] { "AnyInk-1.0.1.exe", "AnyInk-9.9.9.exe",
                                     "AnyInk-9.9.9.exe.part",
                                     "apply-update.ps1", "update.log" })
            File.WriteAllText(Path.Combine(upd, n), "x");
        int removed = UpdateService.CleanupStaleDownloads(
            upd, new AppVersion(1, 0, 1));
        Check(removed == 3 &&
              File.Exists(Path.Combine(upd, "AnyInk-9.9.9.exe")) &&
              File.Exists(Path.Combine(upd, "update.log")),
              "stale download cleanup (.part/applied/ps1, keeps newer)");

        // ----- .ink hardening -----
        var sizes = new List<(double, double)> { (595, 842) };
        string MakeZip(string name, string manifestJson,
                       int extraEntries = 0, int manifestPad = 0)
        {
            string path = Path.Combine(dir, name);
            using var stream = File.Create(path);
            using var zip = new System.IO.Compression.ZipArchive(
                stream, System.IO.Compression.ZipArchiveMode.Create);
            void Add(string entryName, byte[] bytes)
            {
                var e = zip.CreateEntry(entryName);
                using var es = e.Open();
                es.Write(bytes, 0, bytes.Length);
            }
            Add("manifest.json", System.Text.Encoding.UTF8.GetBytes(
                manifestJson + new string(' ', manifestPad)));
            Add("document.pdf", new byte[] { 0x25, 0x50, 0x44, 0x46 });
            for (int i = 0; i < extraEntries; i++)
                Add($"page-images/p{i}.png", new byte[] { 1 });
            return path;
        }
        string Manifest(int version, string kind, string ext) =>
            "{\"Format\":\"AnyInk.Project\",\"Version\":" + version +
            ",\"SourceKind\":\"" + kind + "\",\"SourceExtension\":\"" + ext + "\"}";
        string LoadError(string path)
        {
            try { ProjectFile.Load(path, sizes); return ""; }
            catch (Exception ex) { return ex.Message; }
        }
        Check(LoadError(MakeZip("v0.ink", Manifest(0, "pdf", ".pdf")))
                  .Contains("damaged"),
              "manifest version < 1 rejected friendly");
        Check(LoadError(MakeZip("exe.ink", Manifest(1, "pdf", ".exe")))
                  .Contains("damaged"),
              "SourceExtension .exe rejected");
        Check(LoadError(MakeZip("kind.ink", Manifest(1, "script", ".pdf")))
                  .Contains("damaged"),
              "unknown SourceKind rejected");
        var img = ProjectFile.Load(
            MakeZip("img.ink", Manifest(1, "image", ".PNG")), sizes);
        Check(img.Manifest.SourceExtension == ".png",
              "allowlisted SourceExtension normalised");
        Check(ProjectFile.IsAllowedSourceExtension(".webp") &&
              !ProjectFile.IsAllowedSourceExtension(".exe") &&
              !ProjectFile.IsAllowedSourceExtension("../x.png") &&
              ProjectFile.NormalizeSourceExtension("image", ".exe") == ".png",
              "source extension allowlist helpers");
        Check(LoadError(MakeZip("many.ink", Manifest(1, "pdf", ".pdf"),
                                extraEntries: ProjectFile.MaxEntries))
                  .Contains("larger"),
              "zip entry-count cap enforced");
        Check(LoadError(MakeZip("bigmanifest.ink", Manifest(1, "pdf", ".pdf"),
                                manifestPad: (int)ProjectFile.MaxManifestBytes))
                  .Contains("larger"),
              "manifest size cap enforced");
        string junk = Path.Combine(dir, "junk2.ink");
        File.WriteAllText(junk, "not a zip at all");
        string junkError = LoadError(junk);
        Check(junkError.Contains("damaged") &&
              !junkError.Contains("Central Directory"),
              "corrupt zip gives friendly error, no internals");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

// ----- Perf trial: direct vector live ink, deferred polish -----
Check(!PerfPolicy.LiveInkUsesBitmap(2)
      && !PerfPolicy.LiveInkUsesBitmap(1)
      && !PerfPolicy.LiveInkUsesBitmap(0),
      "perf: live ink is direct vector on every tier, no per-frame bitmap");
Check(PerfPolicy.CanUpgradeSupersample(false, false, 1)
      && !PerfPolicy.CanUpgradeSupersample(true, false, 1)
      && !PerfPolicy.CanUpgradeSupersample(false, true, 1)
      && !PerfPolicy.CanUpgradeSupersample(false, false, 0),
      "perf: supersample polish only when hand idle and work pending");
Check(!PerfPolicy.CanUpgradeSupersample(false, false, true, false, 1)
      && !PerfPolicy.CanUpgradeSupersample(false, false, false, true, 1)
      && PerfPolicy.CanUpgradeSupersample(false, false, false, false, 1)
      && LagFixPolicy.WheelRecentlyActive(100)
      && !LagFixPolicy.WheelRecentlyActive(10000)
      && !LagFixPolicy.ShouldRestoreOnFullscreenExit(true)
      && LagFixPolicy.ShouldRestoreOnFullscreenExit(false)
      && LagFixPolicy.InputLogShouldQueue(0, 1)
      && !LagFixPolicy.InputLogShouldQueue(1, 1),
      "lag fixes: supersample blocked inertia/wheel, early gesture kept, input log bounded");
Check(PerfPolicy.SupersampleUpgradeDelayMs >= 250
      && PerfPolicy.SupersampleUpgradeBatch is >= 1 and <= 8
      && PerfPolicy.SupersampleUpgradeBatchDelayMs > 0,
      "perf: polish deferred and batched, never one long hitch");
Check(PerfPolicy.RawPointerMayStartInk(true, true, false, false, false, false, false)
      && !PerfPolicy.RawPointerMayStartInk(false, true, false, false, false, false, false)
      && !PerfPolicy.RawPointerMayStartInk(true, true, false, false, true, false, false)
      && !PerfPolicy.RawPointerMayStartInk(true, false, false, false, false, false, false),
      "raw pointer starts ink only sole touch ink tool");
Check(PerfPolicy.DockIconScale(true, true, true) == 1.0
      && PerfPolicy.DockIconScale(false, true, false) == 1.0
      && PerfPolicy.DockIconRise(true, false, false) == -6.0
      && PerfPolicy.DockIconRise(true, false, false) > -13.0
      && PerfPolicy.DockIconRise(false, true, true) == 0.0,
      "dock icons fixed, selected rises slightly inside shade");
Check(PerfPolicy.ClearWholeConfirmed(true, true)
      && !PerfPolicy.ClearWholeConfirmed(true, false)
      && !PerfPolicy.ClearWholeConfirmed(false, true),
      "clear whole needs both Yes");
Check(PerfPolicy.ToolSelectIsNoOp(true, false)
      && !PerfPolicy.ToolSelectIsNoOp(true, true)
      && !PerfPolicy.ToolSelectIsNoOp(false, false),
      "perf: re-selecting active tool is no-op unless popover intent");

// ----- Geometry instrument vs explicit pen choice (v1.0.11 board
// diagnostics: compass left out, Pen/Highlighter tapped repeatedly,
// tool=Pen geo=Compass, no ink ever; Pointer cleared it, pen wrote).
Check(GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.Compass, ToolKind.Pen)
      && GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.Compass, ToolKind.Highlighter)
      && GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.Compass, ToolKind.Shapes)
      && GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.Divider, ToolKind.Pen)
      && GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.Divider, ToolKind.Pointer),
      "geometry: modal compass/divider dismissed by any explicit tool select");
Check(!GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.SetSquare45, ToolKind.Pen)
      && !GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.SetSquare60, ToolKind.Highlighter)
      && !GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.Drafter, ToolKind.Shapes)
      && GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.SetSquare45, ToolKind.Pointer)
      && GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.Drafter, ToolKind.Eraser),
      "geometry: edge instruments stay for ink/shape, go for pointer/eraser");
Check(!GeometryToolPolicy.DismissOnExplicitToolSelect(GeoToolKind.None, ToolKind.Pen),
      "geometry: no instrument, nothing to dismiss");
// Compass resize while sweeping: radius follows the finger in/out
// (board: compass could not be made smaller/bigger to take a shape).
{
    var (grown, _) = CompassGesture.RadiusAfterMove(50, 120, 1.0, false);
    var (shrunk, _) = CompassGesture.RadiusAfterMove(120, 40, 1.0, false);
    Check(grown > 50 && shrunk < 120,
          "compass: sweep radius grows/shrinks with finger distance");
}
Check(GeometryToolPolicy.BlocksInkAt(GeoToolKind.Compass, onInstrument: false)
      && GeometryToolPolicy.BlocksInkAt(GeoToolKind.Divider, onInstrument: false)
      && GeometryToolPolicy.BlocksInkAt(GeoToolKind.SetSquare45, onInstrument: true)
      && !GeometryToolPolicy.BlocksInkAt(GeoToolKind.SetSquare45, onInstrument: false)
      && !GeometryToolPolicy.BlocksInkAt(GeoToolKind.Drafter, onInstrument: false)
      && !GeometryToolPolicy.BlocksInkAt(GeoToolKind.None, onInstrument: true),
      "geometry: modal blocks ink everywhere, edge only on its body/handle");
// Shape live preview vs geometry tools (board: shape live view gone
// after compass single-owner fix; each tool's logic separate).
Check(GeometryToolPolicy.ShapePreviewMayFeed(true, GeoToolKind.None)
      && GeometryToolPolicy.ShapePreviewMayFeed(true, GeoToolKind.SetSquare45)
      && GeometryToolPolicy.ShapePreviewMayFeed(true, GeoToolKind.SetSquare60)
      && GeometryToolPolicy.ShapePreviewMayFeed(true, GeoToolKind.Drafter),
      "shape preview: feeds with no/edge instrument out");
Check(!GeometryToolPolicy.ShapePreviewMayFeed(true, GeoToolKind.Compass)
      && !GeometryToolPolicy.ShapePreviewMayFeed(true, GeoToolKind.Divider),
      "shape preview: modal compass/divider press never feeds a shape");
Check(!GeometryToolPolicy.ShapePreviewMayFeed(false, GeoToolKind.None)
      && !GeometryToolPolicy.ShapePreviewMayFeed(false, GeoToolKind.Compass),
      "shape preview: no live shape drag, nothing feeds");
// Sticky compass/divider (board rule): repeated use never deselects
// and never auto-hands over to Intelligent; only explicit unselect
// or another tool/shape choice clears the instrument.
Check(GeometryToolPolicy.IsSticky(GeoToolKind.Compass)
      && GeometryToolPolicy.IsSticky(GeoToolKind.Divider)
      && GeometryToolPolicy.StaysSelectedAfterUse(GeoToolKind.Compass)
      && GeometryToolPolicy.StaysSelectedAfterUse(GeoToolKind.Divider),
      "sticky geometry: compass/divider stay selected after use");
Check(!GeometryToolPolicy.IsSticky(GeoToolKind.None)
      && !GeometryToolPolicy.StaysSelectedAfterUse(GeoToolKind.SetSquare45)
      && !GeometryToolPolicy.StaysSelectedAfterUse(GeoToolKind.SetSquare60)
      && !GeometryToolPolicy.StaysSelectedAfterUse(GeoToolKind.Drafter),
      "sticky geometry: edge instruments keep their separate logic");
Check(Enum.GetValues<ToolKind>().All(tool =>
          GeometryToolPolicy.DismissOnExplicitToolSelect(
              GeoToolKind.Compass, tool)
          && GeometryToolPolicy.DismissOnExplicitToolSelect(
              GeoToolKind.Divider, tool)),
      "sticky geometry: any explicit other tool/shape select deselects");
Check(CompassGesture.DecideRelease(
          sweepPress: true, radiusPt: 40, dragScreenDip: 80)
          == CompassReleaseAction.CompleteInk
      && CompassGesture.DecideRelease(
          sweepPress: true, radiusPt: 1, dragScreenDip: 2)
          == CompassReleaseAction.NoInkStaySelected
      && CompassGesture.DecideRelease(
          sweepPress: false, radiusPt: 1, dragScreenDip: 2)
          == CompassReleaseAction.ArmForSweep,
      "sticky compass: release completes/re-arms, never auto-deselects");


// ----- Weak-PC hardware profile -----
// The board case: i5-10210U, 4 GB RAM, UHD iGPU reporting Tier 2
// must classify weak (tier alone called it strong); the i7-13800H
// 16 GB trial machine must stay strong with every old constant.
{
    long GiB = HardwareProfile.GiB;
    var weak = HardwareProfile.For(tier: 2, ramBytes: 4 * GiB, logicalCores: 8);
    var strong = HardwareProfile.For(tier: 2, ramBytes: 16 * GiB, logicalCores: 20);
    Check(!weak.IsWeak && !strong.IsWeak && !weak.IsMid && !strong.IsMid,
          "onepath: 4GB and 16GB get the same single path, no mode");
    Check(HardwareProfile.IsWeakHardware(2, 6 * GiB, 8)
          && !HardwareProfile.IsWeakHardware(2, 6 * GiB + 1, 8),
          "profile: RAM threshold is 6 GiB on Tier 2");
    Check(HardwareProfile.IsWeakHardware(1, 8 * GiB, 8)
          && !HardwareProfile.IsWeakHardware(1, 8 * GiB + 1, 8)
          && !HardwareProfile.IsWeakHardware(2, 8 * GiB, 8),
          "profile: Tier 1 + <=8 GiB weak, 8 GiB Tier 2 strong");
    Check(HardwareProfile.IsWeakHardware(0, 16 * GiB, 20)
          && HardwareProfile.IsWeakHardware(2, 16 * GiB, 2)
          && !HardwareProfile.IsWeakHardware(2, 16 * GiB, 3),
          "profile: Tier 0 or <=2 cores weak regardless of RAM");
    Check(!HardwareProfile.IsWeakHardware(2, 0, 8)
          && !HardwareProfile.IsWeakHardware(2, 16 * GiB, 0)
          && HardwareProfile.IsWeakHardware(0, 0, 0),
          "profile: unknown RAM/cores fail open to strong");
    // Weak: vector-only ink, Linear page, no shadow/animation.
    Check(weak.InkSupersampleFactor(2) == 3.0
          && weak.InkBitmapBudgetPixels == 12_000_000
          && InkSupersample.PlanFor(200, 40, 3.2, 2,
                 weak.InkSupersampleFactorCap).UseBitmap
          && weak.InkSupersampleFactor(0) == 3.0,
          "trial: 3x Tier2 supersample, small budget");
    Check(RenderPolicy.ScalingFor(2, interacting: false,
              weak.PageScalingAlwaysLinear) == PageScaling.HighQuality
          && RenderPolicy.ScalingFor(2, interacting: true,
              weak.PageScalingAlwaysLinear) == PageScaling.HighQuality
          && !RenderPolicy.ToolbarShadowEnabled(2, weak.IsWeak)
          && !weak.ShadowsEnabled && !weak.AnimationsEnabled
          && weak.PrefetchNeighbors && weak.PrefetchNextPreviewOnly
          && !strong.PrefetchNextPreviewOnly,
          "audit: RAM-weak prefetch preview-only, quality same");
    Eq(RenderPolicy.CacheRenderAtScale(1.5, weak.ToolbarCacheMaxScale), 1,
       "weak: toolbar cache RenderAtScale capped at 1");
    Check(weak.SupersampleUpgradeDelayMs == 250
          && weak.SupersampleUpgradeBatch == 2
          && weak.AutosaveDelayMs == 1000 && weak.AutosaveMaxDelayMs == 6000
          && weak.ThumbnailMaxPerLoad == 150
          && weak.EraseBudgetScale == 0.85,
          "onepath: deferred work/autosave timing identical for all");
    Check(weak.GcHeapHardLimitBytes == 4 * GiB * 30 / 100
          && strong.GcHeapHardLimitBytes == 0
          && HardwareProfile.For(0, 0, 8).GcHeapHardLimitBytes == 0,
          "audit: GC cap only on measured RAM weakness/x86");
    Check(weak.MeasuredWeak && !strong.MeasuredWeak
          && !weak.IsWeak && !strong.IsWeak
          && HardwareProfile.IsRamWeak(1, 8 * GiB)
          && !HardwareProfile.IsRamWeak(2, 8 * GiB)
          && !HardwareProfile.IsRamWeak(2, 0),
          "audit: MeasuredWeak honest, quality IsWeak stays false");
    // Strong: every pre-profile constant, verbatim.
    Check(strong.InkSupersampleFactor(2) == 3.0
          && strong.InkBitmapBudgetPixels == 12_000_000
          && !strong.PageScalingAlwaysLinear && !strong.ShadowsEnabled
          && !strong.AnimationsEnabled && strong.PrefetchNeighbors
          && strong.ToolbarCacheMaxScale == 1.0
          && strong.PageRenderOvershoot == 1.0
          && strong.PageRenderMaxWidthPx == 4200
          && strong.PageRenderMaxPixels == 8_000_000
          && strong.PageRenderMaxDpi == 300
          && strong.ThumbnailTargetWidthPx == 200
          && strong.ThumbnailMaxPerLoad == 150
          && strong.SupersampleUpgradeDelayMs == 250
          && strong.SupersampleUpgradeBatch == 2
          && strong.AutosaveDelayMs == 1000
          && strong.AutosaveMaxDelayMs == 6000
          && strong.RenderDelayMs == 300
          && strong.GlassSampleThrottleMs == 600
          && strong.ClockSampleThrottleMs == 400
          && strong.EraseBudgetScale == 0.85
          && strong.InkBitmapBudgetPixels == weak.InkBitmapBudgetPixels
          && strong.PageRenderMaxPixels == weak.PageRenderMaxPixels
          && strong.AutosaveDelayMs == weak.AutosaveDelayMs
          && strong.ThumbnailByteBudget == weak.ThumbnailByteBudget,
          "onepath: identical quality/budgets/timing weak and strong");
    var mid = HardwareProfile.For(2, 8 * GiB, 8);
    var mid86 = HardwareProfile.For(2, 16 * GiB, 20, isX86: true);
    Check(!mid.IsMid && !mid.IsWeak && mid.PageRenderMaxPixels == 8_000_000
          && mid.InkSupersampleFactorCap == 3.0
          && mid.ThumbnailByteBudget == 24L * 1024 * 1024,
          "onepath: 8GB Tier2 same path, no mid mode");
    Check(!mid86.IsMid && mid86.GcHeapHardLimitBytes == GiB
          && strong.ThumbnailByteBudget == 24L * 1024 * 1024
          && weak.ThumbnailByteBudget == 24L * 1024 * 1024,
          "onepath: x86 GC safety cap only; thumbnail budget same");
    var tel = new FrameTelemetry(100);
    for (int i = 1; i <= 100; i++) tel.Record(i);
    tel.Record(double.NaN); tel.Record(-5);
    Check(tel.Count == 100 && tel.Percentile(50) == 50
          && tel.Percentile(95) == 95,
          "telemetry: ring buffer p50/p95, junk rejected");
    // Page render DPI: fit-width A4 on a 1920 board, then deep zoom.
    double fit = 1920.0 / 595;
    Check(strong.PageRenderDpi(595, 842, fit, 1.0) == 225
          && weak.PageRenderDpi(595, 842, fit, 1.0) == 225,
          "page DPI fit-width A4: strong 225, weak 225");
    Check(strong.PageRenderDpi(595, 842, 10, 1.0)
             == weak.PageRenderDpi(595, 842, 10, 1.0),
          "onepath: page DPI deep zoom identical weak and strong");
    Check(strong.PageRenderDpi(0, 842, fit, 1.0) == 150
          && weak.PageRenderDpi(double.NaN, 842, fit, 1.0) == 150,
          "page DPI degenerate input safe");
    // Thumbnails.
    Check(strong.ThumbnailDpi(595) == weak.ThumbnailDpi(595)
          && strong.ThumbnailDpi(960) == weak.ThumbnailDpi(960)
          && strong.ThumbnailDpi(100) == weak.ThumbnailDpi(100),
          "onepath: thumbnail DPI identical weak and strong");
    // Erase budget scale + factor cap guards.
    Eq(EraseBudgetPolicy.BudgetMs(2, false, 16.7, 0.75),
       EraseBudgetPolicy.BudgetMs(2, false, 16.7) * 0.75,
       "erase budget scales on weak PC");
    Eq(EraseBudgetPolicy.BudgetMs(2, false, 16.7, 2.0),
       EraseBudgetPolicy.BudgetMs(2, false, 16.7),
       "erase budget scale never inflates");
    Eq(EraseBudgetPolicy.BudgetMs(2, false, 16.7, double.NaN),
       EraseBudgetPolicy.BudgetMs(2, false, 16.7),
       "erase budget NaN scale safe");
    Check(InkSupersample.EffectiveFactor(2, 1.0) == 1.0
          && InkSupersample.EffectiveFactor(2, 1.5) == 1.5
          && InkSupersample.EffectiveFactor(2, double.NaN) == 3.0
          && InkSupersample.EffectiveFactor(0, 3.0) == 3.0,
          "supersample effective factor = min(tier, cap), guarded");
    Check(weak.ShapePreviewImmediate && strong.ShapePreviewImmediate,
          "shape preview immediate on weak and strong, never deferred");
    // Live shape preview key: every drag change must change it.
    {
        var table = new Stroke
        {
            Kind = ShapeKind.Table, Width = 2,
            Points = { new InkPoint(10, 10), new InkPoint(10, 10),
                       new InkPoint(10, 10), new InkPoint(10, 10) }
        };
        var k0 = ShapePreviewKey.For(table, 3.2, 0, 0);
        Check(ShapePreviewKey.For(table, 3.2, 0, 0) == k0,
              "shape preview key stable when nothing changed");
        // Horizontal table drag: corners become (10,10),(90,10),
        // (90,10),(10,10) — last point (10,10) is UNCHANGED, the
        // old last-point key froze the preview at zero size.
        table.Points[1] = new InkPoint(90, 10);
        table.Points[2] = new InkPoint(90, 10);
        Check(ShapePreviewKey.For(table, 3.2, 0, 0) != k0,
              "shape preview key changes on horizontal table drag");
        var k1 = ShapePreviewKey.For(table, 3.2, 0, 0);
        table.Points[2] = new InkPoint(90, 70);
        table.Points[3] = new InkPoint(10, 70);
        Check(ShapePreviewKey.For(table, 3.2, 0, 0) != k1
              && ShapePreviewKey.For(table, 3.2, 5, 0)
                 != ShapePreviewKey.For(table, 3.2, 0, 0),
              "shape preview key changes on vertical drag and pan");
        var rect = new Stroke
        {
            Kind = ShapeKind.Rectangle, Width = 2,
            Points = { new InkPoint(0, 0), new InkPoint(0, 0) }
        };
        var rk0 = ShapePreviewKey.For(rect, 1, 0, 0);
        rect.Points[1] = new InkPoint(50, 0);
        Check(ShapePreviewKey.For(rect, 1, 0, 0) != rk0,
              "shape preview key changes on rectangle drag");
    }
    Check(ShapePreviewLogic.ShouldRecognize(0, 0, 4, 0)
          && !ShapePreviewLogic.ShouldRecognize(10, 0, 8, 4)
          && ShapePreviewLogic.ShouldRecognize(10, 0, 16, 4)
          && ShapePreviewLogic.ShouldRecognize(70, 0, 8, 4)
          && !ShapePreviewLogic.ShouldRecognize(1000, 0, 3, 0),
          "intelligent preview: recognition cadence, path unthrottled");
    Check(weak.Describe().Contains("one-path")
          && strong.Describe().Contains("one-path"),
          "onepath: describe shows one-path on every PC");
}

// ----- Weak-PC shape preview + tool tap (v1.0.5 report) -----
{
    // Frame coalescer: dozens of raw-history/touch/mouse samples
    // between frames fold into exactly one paint; next frame can
    // queue again; cancel drops a queued paint.
    var frames = new FrameCoalescer();
    int hooks = 0, paints = 0;
    for (int i = 0; i < 40; i++)
        if (frames.Request()) hooks++;
    Check(hooks == 1 && frames.Queued,
          "shape preview: 40 samples in one frame queue one paint");
    if (frames.Consume()) paints++;
    Check(paints == 1 && !frames.Queued && !frames.Consume(),
          "shape preview: frame paints once, queue cleared");
    Check(frames.Request() && frames.Request() == false,
          "shape preview: next frame queues again, still coalesced");
    frames.Cancel();
    Check(!frames.Consume() && frames.Request(),
          "shape preview: cancel drops queued paint, reusable");

    // Tool press-apply dedupe: promoted twin suppressed,
    // genuine same-flavour double-tap applies, other button and
    // late press apply, keyboard Click applies.
    Check(PerfPolicy.ToolPressShouldApply(PerfPolicy.ToolPressSource.Touch, null, false, 0)
          && !PerfPolicy.ToolPressShouldApply(PerfPolicy.ToolPressSource.Mouse, PerfPolicy.ToolPressSource.Touch, true, 5)
          && !PerfPolicy.ToolPressShouldApply(PerfPolicy.ToolPressSource.Mouse, PerfPolicy.ToolPressSource.Stylus, true, 120)
          && PerfPolicy.ToolPressShouldApply(PerfPolicy.ToolPressSource.Touch, PerfPolicy.ToolPressSource.Touch, true, 180)
          && PerfPolicy.ToolPressShouldApply(PerfPolicy.ToolPressSource.Mouse, PerfPolicy.ToolPressSource.Mouse, true, 180)
          && PerfPolicy.ToolPressShouldApply(PerfPolicy.ToolPressSource.Mouse, PerfPolicy.ToolPressSource.Touch, false, 5)
          && PerfPolicy.ToolPressShouldApply(PerfPolicy.ToolPressSource.Mouse, PerfPolicy.ToolPressSource.Touch, true, 900),
          "tool press: promoted twin suppressed, double-tap applies");
    Check(!PerfPolicy.ToolClickShouldApply(true, 120)
          && PerfPolicy.ToolClickShouldApply(true, 5000)
          && PerfPolicy.ToolClickShouldApply(false, 120),
          "tool click: release of applied press suppressed, keyboard applies");
    Check(!RenderPolicy.ToolbarBitmapCacheEnabled(weakPc: true)
          && !RenderPolicy.ToolbarBitmapCacheEnabled(weakPc: false),
          "onepath: no whole-toolbar BitmapCache on any PC");
}

// ----- Phase-1 backend worker protocol/policy -----
{
    var payload = System.Text.Encoding.UTF8.GetBytes("{\"Kind\":\"Ping\"}");
    var framed = WorkerProtocol.Frame(payload);
    Check(WorkerProtocol.FrameLength(framed) == payload.Length
          && framed.Skip(4).SequenceEqual(payload),
          "worker: frame roundtrip");
    Check(WorkerProtocol.FrameLength(new byte[] { 0, 0, 0, 0 }) == -1
          && WorkerProtocol.FrameLength(new byte[] { 255, 255, 255, 127 }) == -1
          && WorkerProtocol.FrameLength(new byte[] { 1, 2 }) == -1,
          "worker: corrupt frame rejected");
    Check(WorkerProtocol.ExportCanUseWorker(false, true, 999_000_000)
          && WorkerProtocol.ExportCanUseWorker(false, false, 1024)
          && !WorkerProtocol.ExportCanUseWorker(false, false, 999_000_000)
          && !WorkerProtocol.ExportCanUseWorker(true, true, 1024),
          "worker: export policy file/small-inline only, never image");
    Check(WorkerProtocol.AutosaveCanUseWorker(synchronous: false)
          && !WorkerProtocol.AutosaveCanUseWorker(synchronous: true),
          "worker: background autosave only, sync save stays in-process");
}

// ----- Fast open: preview DPI + PPTX cache identity -----
{
    int preview = OpenSpeedLogic.PreviewDpi(595, 275, weakPc: false);
    Check(preview is >= 72 and <= 150 && 275 - preview >= 50,
          "fast open: A4 preview far cheaper than full render");
    Check(OpenSpeedLogic.PreviewDpi(595, 125, weakPc: false) == 0
          && OpenSpeedLogic.PreviewDpi(0, 275, weakPc: false) == 0
          && OpenSpeedLogic.PreviewDpi(double.NaN, 275, true) == 0,
          "fast open: no preview when not clearly cheaper/invalid");
    Check(OpenSpeedLogic.PreviewDpi(960, 300, weakPc: true)
          <= OpenSpeedLogic.PreviewDpi(960, 300, weakPc: false),
          "fast open: weak preview no larger than strong");
    string k1 = OpenSpeedLogic.PptxCacheName(@"C:\Decks\A.pptx", 100, 5, false);
    Check(k1 == OpenSpeedLogic.PptxCacheName(@"c:\decks\a.pptx", 100, 5, false)
          && k1 != OpenSpeedLogic.PptxCacheName(@"C:\Decks\A.pptx", 101, 5, false)
          && k1 != OpenSpeedLogic.PptxCacheName(@"C:\Decks\A.pptx", 100, 6, false)
          && k1 != OpenSpeedLogic.PptxCacheName(@"C:\Decks\A.pptx", 100, 5, true)
          && k1.EndsWith(".pdf") && k1.StartsWith("pptx8-"),
          "audit: PPTX cache key stable, edit/weak reconverts");
    // pptx5: decks cached blank/white by older converters are
    // orphaned by the version bump, and a blank/failed conversion
    // is never cached in the first place.
    Check(OpenSpeedLogic.PptxCacheable(3, failedSlides: 0, blankSlides: 1)
          && !OpenSpeedLogic.PptxCacheable(3, failedSlides: 1, blankSlides: 0)
          && !OpenSpeedLogic.PptxCacheable(3, failedSlides: 0, blankSlides: 3)
          && !OpenSpeedLogic.PptxCacheable(1, failedSlides: 0, blankSlides: 1)
          && !OpenSpeedLogic.PptxCacheable(0, failedSlides: 0, blankSlides: 0),
          "pptx white: blank/failed conversion never cached");
}

// ----- Slider drag: finger x -> value -----
{
    Check(SliderLogic.ValueFromPosition(15, 315, 1, 53, true, 1) == 1
          && SliderLogic.ValueFromPosition(300, 315, 1, 53, true, 1) == 53
          && SliderLogic.ValueFromPosition(157.5, 315, 1, 53, true, 1) == 27
          && SliderLogic.ValueFromPosition(-50, 315, 1, 53, true, 1) == 1
          && SliderLogic.ValueFromPosition(999, 315, 1, 53, true, 1) == 53,
          "slider: drag position maps/clamps/snaps across track");
    double a = SliderLogic.ValueFromPosition(100, 315, 0.5, 24, false, 0);
    double b = SliderLogic.ValueFromPosition(200, 315, 0.5, 24, false, 0);
    Check(b > a && a > 0.5 && b < 24,
          "slider: continuous drag moves value monotonically");
    var stats = new DiagnosticsStats();
    stats.SliderDragStart(); stats.SliderMove(); stats.SliderMove();
    stats.SliderCommit();
    Check(stats.SummaryLine().Contains(
              "slider drags=1 moves=2 commits=1"),
          "slider: diagnostics summary carries drag/move/commit");
}

// ----- PPTX alignment: autofit/baseline policy -----
{
    Check(PptxLogic.AutofitFontScale(62500) == 0.625
          && PptxLogic.AutofitFontScale(null) == 1.0
          && PptxLogic.AutofitFontScale(200000) == 1.0,
          "pptx align: normAutofit fontScale honoured, never grows");
    Check(PptxLogic.OverflowFitScale(120, 100) < 1.0
          && PptxLogic.OverflowFitScale(90, 100) == 1.0
          && PptxLogic.OverflowFitScale(1000, 100) == 0.5,
          "pptx align: overflow shrinks to fit with floor");
    Check(PptxLogic.BaselinePt(40) == 32 && PptxLogic.BaselinePt(0) == 0,
          "pptx align: common baseline from largest run");
    Check(PptxLogic.TxStyleCategory(false, "body") == "otherStyle"
          && PptxLogic.TxStyleCategory(false, null) == "otherStyle"
          && PptxLogic.TxStyleCategory(true, "body") == "bodyStyle"
          && PptxLogic.TxStyleCategory(true, "ctrTitle") == "titleStyle"
          && PptxLogic.TxStyleCategory(true, "pic") == "otherStyle",
          "pptx align: autoshapes take otherStyle, not body bullet/size");
    Check(PptxLogic.AnchorOffset("ctr", 40, 60) == -10
          && PptxLogic.AnchorOffset("b", 40, 60) == -20
          && PptxLogic.AnchorOffset("t", 40, 60) == 0
          && PptxLogic.AnchorOffset("ctr", 60, 40) == 10,
          "pptx align: anchor overflow centred, not clamped down");
    Check(PptxLogic.AlignOffset("ctr", 100, 0, 140) == -20
          && PptxLogic.AlignOffset("r", 100, 10, 40) == 50
          && PptxLogic.AlignOffset("l", 100, 10, 40) == 0,
          "pptx align: centred overflow even both sides");
    // Negative scale (flipped group) / negative ext maps to the
    // same positive box, never a vanishing negative size.
    var flipped = new PptxLogic.PptxTransform(-2, 1, 300, 0)
        .MapRect(new PptxLogic.PptxRect(10, 5, 50, 20));
    Check(flipped == new PptxLogic.PptxRect(180, 5, 100, 20),
          "pptx align: flipped transform maps to positive box");
    var negExt = PptxLogic.PptxTransform.Identity
        .MapRect(new PptxLogic.PptxRect(100, 50, -40, -10));
    Check(negExt == new PptxLogic.PptxRect(60, 40, 40, 10),
          "pptx align: negative ext normalised, not vanished");
    // Group flip mirrors child position inside the group box.
    var grp = PptxLogic.PptxTransform.Identity.ComposeGroup(
        new PptxLogic.PptxRect(0, 0, 200, 100),
        new PptxLogic.PptxRect(0, 0, 200, 100), flipH: true);
    Check(grp.MapRect(new PptxLogic.PptxRect(0, 0, 50, 100))
              == new PptxLogic.PptxRect(150, 0, 50, 100),
          "pptx align: flipped group mirrors child position");
    // srcRect crop: surviving region fills the frame exactly.
    var cropDest = PptxLogic.CroppedImageDest(
        new PptxLogic.PptxRect(100, 50, 200, 100), 0.25, 0, 0.25, 0.5);
    Check(cropDest == new PptxLogic.PptxRect(0, 50, 400, 200),
          "pptx align: srcRect crop dest expands, clip fills frame");
    Check(PptxLogic.CroppedImageDest(
              new PptxLogic.PptxRect(0, 0, 10, 10), 0.9, 0, 0.9, 0)
              == new PptxLogic.PptxRect(0, 0, 10, 10),
          "pptx align: degenerate crop falls back to frame");
    // custGeom path point scaling + flip.
    var cp = PptxLogic.CustomPathPoint(
        500, 250, 1000, 1000, new PptxLogic.PptxRect(10, 20, 200, 100),
        flipH: false, flipV: false);
    var cpf = PptxLogic.CustomPathPoint(
        500, 250, 1000, 1000, new PptxLogic.PptxRect(10, 20, 200, 100),
        flipH: true, flipV: true);
    Check(cp == (110.0, 45.0) && cpf == (110.0, 95.0),
          "pptx align: custGeom point scaled and flipped");
    // Image resolution: full-slide weak keeps 3840 (was flat
    // 1600 blur), half-slide scales with display size, small
    // originals untouched, tall images pixel-guarded.
    Check(PptxLogic.ImageTargetWidth(6000, 3000, 960, 960, weakPc: true)
              == 3840
          && PptxLogic.ImageTargetWidth(6000, 3000, 480, 960, weakPc: true)
              == 1920
          && PptxLogic.ImageTargetWidth(1200, 800, 960, 960, weakPc: true)
              == 1200
          && PptxLogic.ImageTargetWidth(6000, 3000, 960, 960, weakPc: false)
              == 3840,
          "pptx image: display-size target, original kept when fit");
    int tall = PptxLogic.ImageTargetWidth(2000, 20000, 960, 960,
                                          weakPc: true);
    Check(tall < 2000
          && (long)tall * (20000.0 * tall / 2000) <= 8_100_000,
          "pptx image: tall image held by pixel memory guard");
    Check(PptxLogic.ImageTargetWidth(8000, 1000, 960, 960, weakPc: true)
              == 3840,
          "pptx image: wide banner capped by slide budget");
}

// ----- PPTX animation final state / count -----
{
    const string pns =
        "http://schemas.openxmlformats.org/presentationml/2006/main";
    const string ans =
        "http://schemas.openxmlformats.org/drawingml/2006/main";
    string Para(string text) =>
        $"<a:p><a:r><a:t>{text}</a:t></a:r></a:p>";
    string Shape(int id, bool hidden = false, int paras = 1,
                 long extCx = 0, long extCy = 0) =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"S{id}\"" +
        (hidden ? " hidden=\"1\"" : "") +
        "/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>" +
        (extCx > 0
            ? $"<p:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/>" +
              $"<a:ext cx=\"{extCx}\" cy=\"{extCy}\"/></a:xfrm></p:spPr>"
            : "") +
        "<p:txBody><a:bodyPr/>" +
        "<a:lstStyle/>" +
        string.Concat(Enumerable.Range(0, paras)
            .Select(i => Para($"t{id}-{i}"))) +
        "</p:txBody></p:sp>";
    string TxEl(string? para) => para == null ? ""
        : para == "char"
            ? "<p:txEl><p:charRg st=\"0\" end=\"5\"/></p:txEl>"
            : $"<p:txEl><p:pRg st=\"{para.Split('-')[0]}\" " +
              $"end=\"{para.Split('-')[1]}\"/></p:txEl>";
    string Tgt(int spid, string? para = null) =>
        $"<p:tgtEl><p:spTgt spid=\"{spid}\">{TxEl(para)}</p:spTgt></p:tgtEl>";
    string SetVis(int spid, string val, bool held = true,
                  string? para = null) =>
        "<p:set><p:cBhvr><p:cTn" + (held ? " fill=\"hold\"" : "") +
        "/>" + Tgt(spid, para) +
        "<p:attrNameLst><p:attrName>style.visibility</p:attrName>" +
        $"</p:attrNameLst></p:cBhvr><p:to><p:strVal val=\"{val}\"/>" +
        "</p:to></p:set>";
    string Motion(int spid, string path, int rAng = 0) =>
        $"<p:animMotion origin=\"layout\" path=\"{path}\" rAng=\"{rAng}\">" +
        $"<p:cBhvr><p:cTn/>{Tgt(spid)}</p:cBhvr></p:animMotion>";
    string Eff(string cls, int spid, int preset = 1, int subtype = 0,
               string node = "clickEffect", string inner = "",
               string? para = null, int grp = 0, string fill = "") =>
        $"<p:par><p:cTn presetID=\"{preset}\" presetClass=\"{cls}\" " +
        $"presetSubtype=\"{subtype}\" grpId=\"{grp}\" nodeType=\"{node}\" " +
        (fill.Length == 0 ? "" : $"fill=\"{fill}\" ") + ">" +
        $"<p:childTnLst>{inner}<p:anim><p:cBhvr>{Tgt(spid, para)}" +
        "</p:cBhvr></p:anim></p:childTnLst></p:cTn></p:par>";
    string Timing(string main, string trigger = "") =>
        "<p:timing><p:tnLst><p:par><p:cTn dur=\"indefinite\" " +
        "nodeType=\"tmRoot\"><p:childTnLst>" +
        "<p:seq concurrent=\"1\" nextAc=\"seek\"><p:cTn " +
        "dur=\"indefinite\" nodeType=\"mainSeq\"><p:childTnLst>" +
        main + "</p:childTnLst></p:cTn></p:seq>" +
        (trigger.Length == 0 ? "" :
            "<p:seq concurrent=\"1\" nextAc=\"seek\"><p:cTn " +
            "dur=\"indefinite\" nodeType=\"interactiveSeq\">" +
            $"<p:childTnLst>{trigger}</p:childTnLst></p:cTn></p:seq>") +
        "</p:childTnLst></p:cTn></p:par></p:tnLst></p:timing>";
    PptxAnimationLogic.SlideAnimationResult Resolve(
        string shapes, string timing) =>
        PptxAnimationLogic.Resolve(XElement.Parse(
            $"<p:sld xmlns:p=\"{pns}\" xmlns:a=\"{ans}\"><p:cSld>" +
            $"<p:spTree>{shapes}</p:spTree></p:cSld>{timing}</p:sld>"),
            960, 540);

    // Entrance ends visible; exit after it ends hidden; count both.
    var r = Resolve(Shape(2), Timing(Eff("entr", 2)));
    Check(r.EffectCount == 1 && r.State(2)!.Visible,
          "pptx anim: entrance final visible, counted");
    r = Resolve(Shape(2), Timing(Eff("entr", 2) + Eff("exit", 2)));
    Check(r.EffectCount == 2 && !r.State(2)!.Visible,
          "pptx anim: exit after entrance final hidden");
    r = Resolve(Shape(2), Timing(Eff("exit", 2) + Eff("entr", 2)));
    Check(r.State(2)!.Visible,
          "pptx anim: re-entrance after exit final visible");
    // Emphasis/path classes alone never change visibility.
    r = Resolve(Shape(2), Timing(
        Eff("emph", 2, inner: SetVis(2, "hidden"))));
    Check(r.State(2)!.Visible,
          "pptx anim: emph visibility set cannot hide shape");
    // Held visibility set inside entr/exit beats the class.
    r = Resolve(Shape(2), Timing(
        Eff("exit", 2, inner: SetVis(2, "visible"))));
    Check(r.State(2)!.Visible,
          "pptx anim: held set visible overrides exit class");
    r = Resolve(Shape(2), Timing(
        Eff("entr", 2, inner: SetVis(2, "hidden"))));
    Check(!r.State(2)!.Visible,
          "pptx anim: held set hidden overrides entr class");
    r = Resolve(Shape(2), Timing(
        Eff("exit", 2, inner: SetVis(2, "visible", held: false))));
    Check(!r.State(2)!.Visible,
          "pptx anim: unheld set does not override exit class");
    // Authored-hidden: stays hidden untouched, entrance reveals it,
    // and its paragraphs start hidden until entered.
    r = Resolve(Shape(2, hidden: true, paras: 2), "");
    Check(r.EffectCount == 0 && !r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.Count == 2,
          "pptx anim: authored-hidden stays hidden, no timing");
    r = Resolve(Shape(2, hidden: true, paras: 2),
                Timing(Eff("entr", 2)));
    Check(r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.Count == 0,
          "pptx anim: entrance reveals authored-hidden shape+text");
    r = Resolve(Shape(2, hidden: true, paras: 2),
                Timing(Eff("entr", 2, para: "0-0")));
    Check(r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.SetEquals(new[] { 1 }),
          "pptx anim: paragraph entrance reveals only that paragraph");
    // Trigger-sequence effects count but do not apply.
    r = Resolve(Shape(2), Timing("", Eff("exit", 2)));
    Check(r.EffectCount == 1 && r.State(2)!.Visible
          && !r.Effects[0].InMainSequence,
          "pptx anim: trigger exit counted, not applied");
    // Paragraph build: three nodes, one pane item; paragraph exit
    // hides only that paragraph, frame stays.
    r = Resolve(Shape(2, paras: 3), Timing(
        Eff("entr", 2, para: "0-0") + Eff("entr", 2, para: "1-1") +
        Eff("entr", 2, para: "2-2")));
    Check(r.EffectCount == 1 && r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.Count == 0,
          "pptx anim: paragraph build counted once");
    r = Resolve(Shape(2, paras: 2), Timing(Eff("exit", 2, para: "0-0")));
    Check(r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.SetEquals(new[] { 0 }),
          "pptx anim: paragraph exit hides paragraph, not shape");
    r = Resolve(Shape(2, paras: 2), Timing(
        Eff("exit", 2, para: "0-0") + Eff("exit", 2, para: "1-1")));
    Check(r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.Count == 2,
          "pptx anim: all paragraphs exited, frame still final");
    // Character-range exit must not hide the whole shape.
    r = Resolve(Shape(2), Timing(Eff("exit", 2, para: "char")));
    Check(r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.Count == 0,
          "pptx anim: char-range exit leaves shape visible");
    // Nested preset is part of its outer effect: counted once, and
    // only the outer class drives the final state.
    r = Resolve(Shape(2, hidden: true), Timing(
        Eff("emph", 2, inner: Eff("entr", 2))));
    Check(r.EffectCount == 1 && !r.State(2)!.Visible,
          "pptx anim: nested preset counted/applied once (outer)");
    // Preset id/subtype/nodeType/target are parsed for the record.
    r = Resolve(Shape(7), Timing(
        Eff("entr", 7, preset: 5, subtype: 8, node: "withEffect")));
    Check(r.Effects.Count == 1 && r.Effects[0].PresetId == 5
          && r.Effects[0].PresetSubtype == 8
          && r.Effects[0].NodeType == "withEffect"
          && r.Effects[0].Spid == 7 && r.Effects[0].InMainSequence,
          "pptx anim: presetID/subtype/nodeType/target parsed");
    // Standalone held set in mainSeq applies; unheld reverts.
    r = Resolve(Shape(2), Timing(SetVis(2, "hidden")));
    Check(r.EffectCount == 0 && !r.State(2)!.Visible,
          "pptx anim: standalone held visibility set applies");
    r = Resolve(Shape(2), Timing(SetVis(2, "hidden", held: false)));
    Check(r.State(2)!.Visible,
          "pptx anim: unheld visibility set reverts, ignored");
    // Motion path end displacement, accumulation, curve, relative,
    // rAng rotation, and by-fallback.
    r = Resolve(Shape(2), Timing(Eff("path", 2,
        inner: Motion(2, "M 0 0 L 0.25 -0.1 E"))));
    Check(Math.Abs(r.State(2)!.OffsetXPt - 240) < 1e-9
          && Math.Abs(r.State(2)!.OffsetYPt + 54) < 1e-9
          && r.State(2)!.Visible,
          "pptx anim: motion path end offset in points");
    r = Resolve(Shape(2), Timing(
        Eff("path", 2, inner: Motion(2, "M 0 0 L 0.1 0 E")) +
        Eff("path", 2, inner: Motion(2, "M 0 0 L 0 0.1 E"))));
    Check(Math.Abs(r.State(2)!.OffsetXPt - 96) < 1e-9
          && Math.Abs(r.State(2)!.OffsetYPt - 54) < 1e-9,
          "pptx anim: sequential motion paths accumulate");
    Check(PptxAnimationLogic.TryMotionPathOffset(
              "M 0 0 C 0.1 0.1 0.2 0.1 0.3 0.2 E", out double cdx,
              out double cdy)
          && Math.Abs(cdx - 0.3) < 1e-9 && Math.Abs(cdy - 0.2) < 1e-9
          && PptxAnimationLogic.TryMotionPathOffset(
              "m 0.1 0.1 l 0.1 -0.05 E", out double rdx, out double rdy)
          && Math.Abs(rdx - 0.1) < 1e-9 && Math.Abs(rdy + 0.05) < 1e-9
          && !PptxAnimationLogic.TryMotionPathOffset(
              "junk", out _, out _),
          "pptx anim: curve/relative path ends, junk rejected");
    r = Resolve(Shape(2), Timing(Eff("path", 2,
        inner: Motion(2, "M 0 0 L 0.1 0 E", rAng: 5400000))));
    Check(Math.Abs(r.State(2)!.OffsetXPt) < 1e-6
          && Math.Abs(r.State(2)!.OffsetYPt - 96) < 1e-6,
          "pptx anim: motion rAng rotates displacement");
    r = Resolve(Shape(2), Timing(Eff("path", 2, inner:
        "<p:animMotion origin=\"layout\"><p:cBhvr><p:cTn/>" +
        Tgt(2) + "</p:cBhvr><p:by x=\"25000\" y=\"0\"/></p:animMotion>")));
    Check(Math.Abs(r.State(2)!.OffsetXPt - 240) < 1e-9,
          "pptx anim: pathless motion by= fallback");
    r = Resolve(Shape(2), Timing(
        Eff("emph", 2, inner: Motion(2, "M 0 0 L 0.25 0 E")) +
        Eff("path", 2, fill: "remove",
            inner: Motion(2, "M 0 0 L 0.25 0 E"))));
    Check(r.State(2)!.OffsetXPt == 0 && r.State(2)!.OffsetYPt == 0,
          "pptx anim: unheld emph motion / fill=remove path revert");
    // Hidden group seeds hidden; its child keeps its own state
    // (renderer skips the group subtree as a whole).
    string group =
        "<p:grpSp><p:nvGrpSpPr><p:cNvPr id=\"10\" name=\"G\" " +
        "hidden=\"1\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>" +
        "<p:grpSpPr/>" + Shape(11) + "</p:grpSp>";
    r = Resolve(group, "");
    Check(!r.State(10)!.Visible && r.State(11)!.Visible,
          "pptx anim: authored-hidden group seeded hidden");

    // Trigger entrances reveal authored-hidden shapes
    // (click-to-reveal); trigger exits still never apply, and a
    // held set hidden inside a trigger entrance negates it.
    r = Resolve(Shape(2, hidden: true, paras: 2),
                Timing("", Eff("entr", 2)));
    Check(r.EffectCount == 1 && r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.Count == 0,
          "pptx white: trigger entrance reveals authored-hidden");
    r = Resolve(Shape(2, hidden: true, paras: 2),
                Timing("", Eff("entr", 2, para: "1-1")));
    Check(r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.SetEquals(new[] { 0 }),
          "pptx white: trigger paragraph entrance reveals paragraph");
    r = Resolve(Shape(2, hidden: true),
                Timing("", Eff("entr", 2, inner: SetVis(2, "hidden"))));
    Check(!r.State(2)!.Visible,
          "pptx white: held set hidden negates trigger entrance");
    r = Resolve(Shape(2, hidden: true), Timing("", Eff("exit", 2)));
    Check(!r.State(2)!.Visible,
          "pptx white: trigger exit never reveals or applies");

    // >=90% background guard: exit / authored-hidden / held set /
    // motion must never remove the full-slide background; just
    // under the threshold the same exit still hides.
    // Slide is 960x540 pt = 12192000x6858000 EMU.
    r = Resolve(Shape(2, extCx: 12192000, extCy: 6858000),
                Timing(Eff("exit", 2)));
    Check(r.State(2)!.Visible && r.State(2)!.ProtectedBackground
          && r.ProtectedBackgrounds == 1,
          "pptx white: exit never removes full-slide background");
    r = Resolve(Shape(2, extCx: 10972800, extCy: 6858000),
                Timing(Eff("exit", 2)));
    Check(r.State(2)!.Visible
          && Math.Abs(r.State(2)!.Coverage - 0.90) < 1e-9,
          "pptx white: exactly 90% coverage is protected");
    r = Resolve(Shape(2, extCx: 10850880, extCy: 6858000),
                Timing(Eff("exit", 2)));
    Check(!r.State(2)!.Visible && !r.State(2)!.ProtectedBackground,
          "pptx white: 89% shape exit still hides");
    r = Resolve(Shape(2, hidden: true, paras: 2,
                      extCx: 12192000, extCy: 6858000), "");
    Check(r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.Count == 0,
          "pptx white: authored-hidden background still drawn");
    r = Resolve(Shape(2, extCx: 12192000, extCy: 6858000),
                Timing(SetVis(2, "hidden")));
    Check(r.State(2)!.Visible,
          "pptx white: held set hidden cannot remove background");
    r = Resolve(Shape(2, extCx: 12192000, extCy: 6858000),
                Timing(Eff("path", 2,
                           inner: Motion(2, "M 0 0 L 0.5 0 E"))));
    Check(r.State(2)!.Visible && r.State(2)!.OffsetXPt == 0,
          "pptx white: motion path cannot slide background away");
    // Paragraph exit on a background shape hides only the text;
    // the background fill itself stays.
    r = Resolve(Shape(2, paras: 2, extCx: 12192000, extCy: 6858000),
                Timing(Eff("exit", 2, para: "0-0")));
    Check(r.State(2)!.Visible
          && r.State(2)!.HiddenParagraphs.SetEquals(new[] { 0 }),
          "pptx white: paragraph exit on background hides text only");

    // Duplicate ids: each occurrence keeps its own authored
    // state; animation targets resolve to the first occurrence.
    r = Resolve(Shape(2, hidden: true) + Shape(2), "");
    Check(!r.State(2, 0)!.Visible && r.State(2, 1)!.Visible
          && r.DuplicateShapeIds == 1,
          "pptx white: hidden duplicate does not poison visible twin");
    r = Resolve(Shape(2) + Shape(2), Timing(Eff("exit", 2)));
    Check(!r.State(2, 0)!.Visible && r.State(2, 1)!.Visible,
          "pptx white: exit targets first duplicate only");
    r = Resolve(Shape(2, hidden: true) + Shape(2, hidden: true),
                Timing(Eff("entr", 2)));
    Check(r.State(2, 0)!.Visible && !r.State(2, 1)!.Visible,
          "pptx white: entrance reveals first duplicate only");

    // Authored-only fallback (Resolve failure / blank retry):
    // timing counted, never applied; background guard holds.
    var authored = PptxAnimationLogic.ResolveAuthoredOnly(
        XElement.Parse(
            $"<p:sld xmlns:p=\"{pns}\" xmlns:a=\"{ans}\"><p:cSld>" +
            "<p:spTree>" + Shape(2) + Shape(3, hidden: true) +
            Shape(4, hidden: true, extCx: 12192000, extCy: 6858000) +
            "</p:spTree></p:cSld>" +
            Timing(Eff("exit", 2) + Eff("entr", 3)) + "</p:sld>"),
        960, 540);
    Check(authored.EffectCount == 2 && authored.State(2)!.Visible
          && !authored.State(3)!.Visible && authored.State(4)!.Visible,
          "pptx white: authored fallback ignores timing, keeps guard");

    // Synthetic deck end-to-end: exited shape is not drawn, so the
    // PDF is smaller than the same deck without timing, and the
    // notice count survives conversion.
    string FullShape(int id, string text, int y, bool hidden = false,
                     long extCx = 4572000, long extCy = 914400,
                     int offX = 914400) =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"S{id}\"" +
        (hidden ? " hidden=\"1\"" : "") + "/>" +
        "<p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr><a:xfrm>" +
        $"<a:off x=\"{offX}\" y=\"{y}\"/><a:ext cx=\"{extCx}\" " +
        $"cy=\"{extCy}\"/></a:xfrm><a:prstGeom prst=\"rect\"/>" +
        "<a:solidFill><a:srgbClr val=\"FF0000\"/></a:solidFill>" +
        "</p:spPr><p:txBody><a:bodyPr/><a:lstStyle/>" +
        Para(text) + "</p:txBody></p:sp>";
    byte[] Deck(string timing, string? shapes = null,
                string? slideXml = null, string? slideRels = null,
                Dictionary<string, byte[]>? extraParts = null)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Entry(string name, string xml)
            {
                using var w = new StreamWriter(
                    zip.CreateEntry(name).Open());
                w.Write(xml);
            }
            Entry("ppt/presentation.xml",
                $"<p:presentation xmlns:p=\"{pns}\" " +
                "xmlns:r=\"http://schemas.openxmlformats.org/" +
                "officeDocument/2006/relationships\"><p:sldIdLst>" +
                "<p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst>" +
                "<p:sldSz cx=\"12192000\" cy=\"6858000\"/>" +
                "</p:presentation>");
            Entry("ppt/_rels/presentation.xml.rels",
                "<Relationships xmlns=\"http://schemas.openxml" +
                "formats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas." +
                "openxmlformats.org/officeDocument/2006/relationships" +
                "/slide\" Target=\"slides/slide1.xml\"/></Relationships>");
            if (slideRels != null)
                Entry("ppt/slides/_rels/slide1.xml.rels", slideRels);
            if (extraParts != null)
                foreach (var (name, data) in extraParts)
                {
                    using var entryStream = zip.CreateEntry(name).Open();
                    entryStream.Write(data, 0, data.Length);
                }
            Entry("ppt/slides/slide1.xml", slideXml ??
                ($"<p:sld xmlns:p=\"{pns}\" xmlns:a=\"{ans}\" " +
                 "xmlns:r=\"http://schemas.openxmlformats.org/" +
                 "officeDocument/2006/relationships\"><p:cSld>" +
                "<p:spTree>" + (shapes ??
                    FullShape(2, "Keep this text", 914400) +
                    FullShape(3, "Exited shape with plenty of text to " +
                                 "make the drawn version clearly bigger",
                              2743200)) +
                "</p:spTree></p:cSld>" + timing + "</p:sld>"));
        }
        return ms.ToArray();
    }
    var withExit = PptxService.ConvertToPdf(
        new MemoryStream(Deck(Timing(Eff("exit", 3)))),
        weakPc: false, "synthetic");
    var noTiming = PptxService.ConvertToPdf(
        new MemoryStream(Deck("")), weakPc: false, "synthetic");
    Check(withExit.SlideCount == 1 && withExit.AnimationCount == 1
          && noTiming.AnimationCount == 0
          && withExit.PdfBytes.Length > 4
          && System.Text.Encoding.ASCII.GetString(
                 withExit.PdfBytes, 0, 4) == "%PDF"
          && withExit.PdfBytes.Length < noTiming.PdfBytes.Length,
          "pptx anim: synthetic deck exit not drawn, count kept");
    // Diagnostics shape counts ride along per slide, and a
    // healthy conversion is cacheable.
    Check(withExit.Slides.Count == 1
          && withExit.Slides[0].ShapesTotal == 2
          && withExit.Slides[0].ShapesDrawn == 1
          && withExit.Slides[0].ShapesHidden == 1
          && withExit.Slides[0].ShapesFailed == 0
          && withExit.Slides[0].Animations == 1
          && withExit.Cacheable && withExit.FailedSlides == 0
          && withExit.BlankSlides == 0
          && withExit.Slides[0].Summary().Contains("shapes 1/2 drawn"),
          "pptx white: per-slide diagnostics shape counts");
    // Every shape exited: blank after final state, so the slide
    // retries with animation disabled and the content shows
    // instead of a white page.
    var allExit = PptxService.ConvertToPdf(
        new MemoryStream(Deck(Timing(Eff("exit", 2) + Eff("exit", 3)))),
        weakPc: false, "synthetic");
    Check(allExit.Slides[0].Retried
          && allExit.Slides[0].AnimationDisabled
          && allExit.Slides[0].ShapesDrawn == 2
          && allExit.AnimationCount == 2 && allExit.Cacheable
          && allExit.PdfBytes.Length >= noTiming.PdfBytes.Length,
          "pptx white: all-exited slide retries animation disabled");
    // Full-slide background exited + content kept: background
    // guard draws both, no retry needed.
    var bgDeck = PptxService.ConvertToPdf(
        new MemoryStream(Deck(Timing(Eff("exit", 2)),
            shapes: FullShape(2, "Background", 0,
                              extCx: 12192000, extCy: 6858000,
                              offX: 0) +
                    FullShape(3, "Content on top", 914400))),
        weakPc: false, "synthetic");
    Check(bgDeck.Slides[0].ShapesDrawn == 2
          && bgDeck.Slides[0].ShapesHidden == 0
          && bgDeck.Slides[0].ProtectedBackgrounds == 1
          && !bgDeck.Slides[0].Retried,
          "pptx white: exited background deck draws background+content");
    // Authored-hidden full-slide background, no timing at all.
    var hiddenBg = PptxService.ConvertToPdf(
        new MemoryStream(Deck("",
            shapes: FullShape(2, "Background", 0, hidden: true,
                              extCx: 12192000, extCy: 6858000,
                              offX: 0) +
                    FullShape(3, "Content on top", 914400))),
        weakPc: false, "synthetic");
    Check(hiddenBg.Slides[0].ShapesDrawn == 2
          && hiddenBg.Slides[0].ShapesHidden == 0,
          "pptx white: authored-hidden background deck not white");
    // Trigger entrance reveals the authored-hidden answer shape.
    var triggerDeck = PptxService.ConvertToPdf(
        new MemoryStream(Deck(Timing("", Eff("entr", 3)),
            shapes: FullShape(2, "Question", 914400) +
                    FullShape(3, "Hidden answer", 2743200,
                              hidden: true))),
        weakPc: false, "synthetic");
    Check(triggerDeck.Slides[0].ShapesDrawn == 2
          && triggerDeck.Slides[0].ShapesHidden == 0
          && triggerDeck.AnimationCount == 1,
          "pptx white: trigger-reveal deck draws hidden answer");
    // Duplicate ids end-to-end: hidden twin + visible twin.
    var dupDeck = PptxService.ConvertToPdf(
        new MemoryStream(Deck("",
            shapes: FullShape(2, "Hidden twin", 914400, hidden: true) +
                    FullShape(2, "Visible twin", 2743200))),
        weakPc: false, "synthetic");
    Check(dupDeck.Slides[0].ShapesTotal == 2
          && dupDeck.Slides[0].ShapesDrawn == 1
          && dupDeck.Slides[0].ShapesHidden == 1
          && dupDeck.Slides[0].DuplicateShapeIds == 1
          && dupDeck.Cacheable,
          "pptx white: duplicate-id deck draws visible twin");
    // Visible group, every child exited: still blank, so the
    // animation-disabled retry must fire (group itself does not
    // count as drawn content).
    string groupDeckShapes =
        "<p:grpSp><p:nvGrpSpPr><p:cNvPr id=\"10\" name=\"G\"/>" +
        "<p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm>" +
        "<a:off x=\"0\" y=\"0\"/><a:ext cx=\"12192000\" " +
        "cy=\"6858000\"/><a:chOff x=\"0\" y=\"0\"/>" +
        "<a:chExt cx=\"12192000\" cy=\"6858000\"/></a:xfrm>" +
        "</p:grpSpPr>" + FullShape(11, "Grouped content", 914400) +
        "</p:grpSp>";
    var groupDeck = PptxService.ConvertToPdf(
        new MemoryStream(Deck(Timing(Eff("exit", 11)),
                              shapes: groupDeckShapes)),
        weakPc: false, "synthetic");
    Check(groupDeck.Slides[0].Retried
          && groupDeck.Slides[0].ShapesDrawn == 1
          && groupDeck.Slides[0].ShapesTotal == 1,
          "pptx white: group with all children exited retries");
    // Corrupt slide part: blank page, failed + blank counted,
    // conversion uncacheable so the next open reconverts.
    var corrupt = PptxService.ConvertToPdf(
        new MemoryStream(Deck("", slideXml: "<p:sld><unclosed")),
        weakPc: false, "synthetic");
    Check(corrupt.SlideCount == 1 && corrupt.FailedSlides == 1
          && corrupt.BlankSlides == 1 && !corrupt.Cacheable
          && corrupt.Slides[0].Failed
          && corrupt.Slides[0].Error != null,
          "pptx white: corrupt slide failed, blank, uncacheable");
    // Genuinely empty slide: blank, uncacheable, but not failed.
    var empty = PptxService.ConvertToPdf(
        new MemoryStream(Deck("", shapes: "")),
        weakPc: false, "synthetic");
    Check(empty.BlankSlides == 1 && empty.FailedSlides == 0
          && !empty.Cacheable
          && empty.Slides[0].ShapesTotal == 0,
          "pptx white: empty deck blank and uncacheable, not failed");

    // Empty paragraph (trailing <a:p/> / bare <a:br/>) used to
    // throw on the empty line and fail the whole shape: fill
    // painted, text vanished, counted failed. Now drawn.
    string emptyParaShape =
        "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"S2\"/>" +
        "<p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr><a:xfrm>" +
        "<a:off x=\"914400\" y=\"914400\"/><a:ext cx=\"4572000\" " +
        "cy=\"1828800\"/></a:xfrm><a:prstGeom prst=\"rect\"/>" +
        "<a:solidFill><a:srgbClr val=\"00FF00\"/></a:solidFill>" +
        "</p:spPr><p:txBody><a:bodyPr/><a:lstStyle/>" +
        "<a:p><a:endParaRPr/></a:p>" +
        Para("Text after empty paragraph") +
        "<a:p><a:br/></a:p><a:p/></p:txBody></p:sp>";
    var emptyPara = PptxService.ConvertToPdf(
        new MemoryStream(Deck("", shapes: emptyParaShape)),
        weakPc: false, "synthetic");
    Check(emptyPara.Slides[0].ShapesDrawn == 1
          && emptyPara.Slides[0].ShapesFailed == 0,
          "pptx shape: empty paragraph does not fail the shape");
    // custGeom freeform draws its path instead of vanishing /
    // bounding-rectangle fallback.
    string custShape =
        "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Free\"/>" +
        "<p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr><a:xfrm>" +
        "<a:off x=\"914400\" y=\"914400\"/><a:ext cx=\"4572000\" " +
        "cy=\"2743200\"/></a:xfrm><a:custGeom><a:pathLst>" +
        "<a:path w=\"1000\" h=\"1000\">" +
        "<a:moveTo><a:pt x=\"0\" y=\"1000\"/></a:moveTo>" +
        "<a:lnTo><a:pt x=\"500\" y=\"0\"/></a:lnTo>" +
        "<a:cubicBezTo><a:pt x=\"700\" y=\"300\"/>" +
        "<a:pt x=\"800\" y=\"600\"/><a:pt x=\"1000\" y=\"1000\"/>" +
        "</a:cubicBezTo><a:close/></a:path></a:pathLst></a:custGeom>" +
        "<a:solidFill><a:srgbClr val=\"0000FF\"/></a:solidFill>" +
        "</p:spPr></p:sp>";
    var cust = PptxService.ConvertToPdf(
        new MemoryStream(Deck("", shapes: custShape)),
        weakPc: false, "synthetic");
    Check(cust.Slides[0].ShapesDrawn == 1
          && cust.Slides[0].ShapesFailed == 0
          && cust.PdfBytes.Length > 1000,
          "pptx shape: custGeom freeform drawn, not vanished");
    // Rotated group: children drawn (rotation applied to the
    // layout), not failed.
    string rotGroup =
        "<p:grpSp><p:nvGrpSpPr><p:cNvPr id=\"10\" name=\"G\"/>" +
        "<p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm " +
        "rot=\"2700000\" flipH=\"1\">" +
        "<a:off x=\"914400\" y=\"914400\"/><a:ext cx=\"4572000\" " +
        "cy=\"2743200\"/><a:chOff x=\"914400\" y=\"914400\"/>" +
        "<a:chExt cx=\"4572000\" cy=\"2743200\"/></a:xfrm>" +
        "</p:grpSpPr>" + FullShape(11, "Rotated grouped", 914400) +
        "</p:grpSp>";
    var rotDeck = PptxService.ConvertToPdf(
        new MemoryStream(Deck("", shapes: rotGroup)),
        weakPc: false, "synthetic");
    Check(rotDeck.Slides[0].ShapesDrawn == 1
          && rotDeck.Slides[0].ShapesFailed == 0,
          "pptx shape: rotated/flipped group child drawn");
    // No-geometry shape counts failed with a reason, not drawn.
    var noGeo = PptxService.ConvertToPdf(
        new MemoryStream(Deck("", shapes: Shape(2) +
            FullShape(3, "Real content", 914400))),
        weakPc: false, "synthetic");
    Check(noGeo.Slides[0].ShapesDrawn == 1
          && noGeo.Slides[0].ShapesFailed == 1
          && noGeo.Slides[0].FailedReasons.Count > 0,
          "pptx shape: no-geometry shape failed with reason");

    // Image resolution end-to-end: 4000px full-slide picture
    // on weak PC stores at 3840 (not the old flat 1600);
    // a small picture keeps its original width untouched.
    // Pure-C# solid PNG (Skia native is absent on the Linux
    // test host; the header probe must work without it).
    byte[] PngBytes(int w, int h)
    {
        static uint Crc(byte[] data)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte by in data)
            {
                crc ^= by;
                for (int k = 0; k < 8; k++)
                    crc = (crc & 1) != 0
                        ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
            return crc ^ 0xFFFFFFFF;
        }
        static byte[] Chunk(string type, byte[] data)
        {
            using var ms = new MemoryStream();
            void BE(int v) => ms.Write(new[]
                { (byte)(v >> 24), (byte)(v >> 16),
                  (byte)(v >> 8), (byte)v });
            BE(data.Length);
            byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
            ms.Write(typeBytes); ms.Write(data);
            BE((int)Crc(typeBytes.Concat(data).ToArray()));
            return ms.ToArray();
        }
        var ihdr = new byte[13];
        ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16);
        ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
        ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16);
        ihdr[6] = (byte)(h >> 8); ihdr[7] = (byte)h;
        ihdr[8] = 8; ihdr[9] = 2; // 8-bit RGB
        byte[] raw = new byte[h * (1 + w * 3)];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = y * (1 + w * 3) + 1 + x * 3;
                raw[o] = 100; raw[o + 1] = 149; raw[o + 2] = 237;
            }
        using var idatMs = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(
                   idatMs, System.IO.Compression.CompressionLevel.Optimal,
                   leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        return new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }
            .Concat(Chunk("IHDR", ihdr))
            .Concat(Chunk("IDAT", idatMs.ToArray()))
            .Concat(Chunk("IEND", Array.Empty<byte>())).ToArray();
    }
    string PicShape(int id, long extCx) =>
        $"<p:pic><p:nvPicPr><p:cNvPr id=\"{id}\" name=\"Pic{id}\"/>" +
        "<p:cNvPicPr/><p:nvPr/></p:nvPicPr>" +
        "<p:blipFill><a:blip r:embed=\"rId2\"/><a:stretch>" +
        "<a:fillRect/></a:stretch></p:blipFill><p:spPr><a:xfrm>" +
        $"<a:off x=\"0\" y=\"0\"/><a:ext cx=\"{extCx}\" " +
        "cy=\"6858000\"/></a:xfrm></p:spPr></p:pic>";
    string picRels =
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/" +
        "package/2006/relationships\"><Relationship Id=\"rId2\" " +
        "Type=\"http://schemas.openxmlformats.org/officeDocument/" +
        "2006/relationships/image\" Target=\"../media/image1.png\"/>" +
        "</Relationships>";
    var bigPic = PptxService.ConvertToPdf(
        new MemoryStream(Deck("", shapes: PicShape(2, 12192000),
            slideRels: picRels,
            extraParts: new() { ["ppt/media/image1.png"] =
                PngBytes(4000, 1000) })),
        weakPc: true, "synthetic");
    Check(bigPic.Slides[0].ShapesDrawn == 1
          && bigPic.Slides[0].Images == 1
          && bigPic.Slides[0].ImageMaxSourceWidth == 4000
          && bigPic.Slides[0].ImageMaxStoredWidth == 3840
          && bigPic.Slides[0].ImagesDownscaled == 1,
          "pptx image: weak full-slide 4000px stores 3840, not 1600");
    var smallPic = PptxService.ConvertToPdf(
        new MemoryStream(Deck("", shapes: PicShape(2, 12192000),
            slideRels: picRels,
            extraParts: new() { ["ppt/media/image1.png"] =
                PngBytes(1200, 600) })),
        weakPc: true, "synthetic");
    Check(smallPic.Slides[0].ImageMaxStoredWidth == 1200
          && smallPic.Slides[0].ImagesDownscaled == 0,
          "pptx image: small original kept untouched on weak PC");

}


// ----- Phase-3 ink core + PPTX gate -----
{
    var a = new InkPoint(0, 0, 0.5);
    var b = new InkPoint(30, 10, 0.7);
    var c = new InkPoint(60, 0, 0.5);
    var expected = InkSmoothing.SegmentSamples(a, b, c, isFirst: true);
    var buf = new InkSampleBuffer();
    InkCore.WriteSegmentSamples(a, b, c, isFirst: true, buf);
    Check(buf.Count == expected.Count
          && Enumerable.Range(0, buf.Count).All(i =>
              Math.Abs(buf[i].X - expected[i].X) < 1e-9
              && Math.Abs(buf[i].Y - expected[i].Y) < 1e-9
              && Math.Abs(buf[i].P - expected[i].P) < 1e-9),
          "ink core: segment samples identical to InkSmoothing");
    // Sharp corner path identical too.
    var corner = InkSmoothing.SegmentSamples(
        new InkPoint(0, 0), new InkPoint(40, 0), new InkPoint(40, 40),
        isFirst: false);
    buf.Reset();
    InkCore.WriteSegmentSamples(
        new InkPoint(0, 0), new InkPoint(40, 0), new InkPoint(40, 40),
        isFirst: false, buf);
    Check(buf.Count == corner.Count
          && Math.Abs(buf[buf.Count - 1].X - corner[^1].X) < 1e-9
          && Math.Abs(buf[buf.Count - 1].Y - corner[^1].Y) < 1e-9,
          "ink core: sharp-corner samples identical");
    var remaining = new List<InkPoint>
        { new(20, 5, 0.6), new(35, 12, 0.6) };
    var tipExpected = InkSmoothing.LiveTipSamples(
        new InkPoint(10, 0, 0.5), remaining, new InkPoint(45, 15, 0.6));
    buf.Reset();
    InkCore.WriteLiveTipSamples(
        new InkPoint(10, 0, 0.5), remaining, new InkPoint(45, 15, 0.6), buf);
    Check(buf.Count == tipExpected.Count
          && Enumerable.Range(0, buf.Count).All(i =>
              Math.Abs(buf[i].X - tipExpected[i].X) < 1e-9
              && Math.Abs(buf[i].Y - tipExpected[i].Y) < 1e-9),
          "ink core: live tip samples identical to InkSmoothing");
    Check(WorkerProtocol.IsPptxPath("deck.PPTX")
          && WorkerProtocol.IsPptxPath("a/b/slides.pptx")
          && !WorkerProtocol.IsPptxPath("doc.pdf")
          && !WorkerProtocol.IsPptxPath(null)
          && !WorkerProtocol.IsPptxPath("pptx"),
          "pptx gate: only .pptx activates the section");
}


// ----- Resilient autosave: practically never fail -----
{
    Check(AnnotationStore.RetryDelayMs(1) == 150
          && AnnotationStore.RetryDelayMs(3) == 900
          && AnnotationStore.RetryDelayMs(99) == 30000,
          "autosave retry backoff capped");
    Check(AnnotationStore.IsDiskFull(
              new IOException("x", unchecked((int)0x80070070)))
          && !AnnotationStore.IsDiskFull(new IOException("locked")),
          "autosave disk-full detection");
    string root = Path.Combine(Path.GetTempPath(),
        "anyink-autosave-test-" + Guid.NewGuid().ToString("N"));
    string primary = Path.Combine(root, "annotations");
    string source = Path.Combine(root, "lesson.pdf");
    Directory.CreateDirectory(root);
    File.WriteAllBytes(source, new byte[] { 1, 2, 3 });
    var ink = new List<Stroke> { new Stroke {
        Points = new List<InkPoint> { new(1, 1), new(9, 9) } } };
    var sizes = new List<(double, double)> { (595, 842) };
    Check(AnnotationStore.Save(primary, source, ink, null, 1),
          "autosave resilient save ok");
    Check(AnnotationStore.LoadDocument(primary, source, sizes)
              .Strokes.Count == 1,
          "autosave resilient load roundtrip");
    // Newest empty save beats older ink (deleted strokes stay gone).
    System.Threading.Thread.Sleep(5);
    Check(AnnotationStore.Save(primary, source,
              new List<Stroke>(), null, 1),
          "autosave empty save ok");
    Check(AnnotationStore.LoadDocument(primary, source, sizes)
              .Strokes.Count == 0,
          "autosave deleted ink does not resurrect from .bak");
    // Primary impossible (a file where the dir should be):
    // fallback sibling must land the save and load must find it.
    string blocked = Path.Combine(root, "blocked");
    File.WriteAllText(blocked, "not a dir");
    Check(AnnotationStore.Save(blocked, source, ink, null, 1),
          "autosave fallback location saves when primary blocked");
    Check(AnnotationStore.LoadDocument(blocked, source, sizes)
              .Strokes.Count == 1,
          "autosave load finds fallback copy");
    Check(AnnotationStore.HasAnnotations(blocked, source),
          "autosave badge sees fallback copy");
    // Journal recovery: tmp + journal, main missing/corrupt.
    string jdir = Path.Combine(root, "journal");
    Directory.CreateDirectory(jdir);
    string jfile = AnnotationStore.PathFor(jdir, source);
    string payload = System.Text.Json.JsonSerializer.Serialize(
        new AnnotationDocument { SourcePath = source, Strokes = ink,
            SavedUtcTicks = DateTime.UtcNow.Ticks });
    string tmpName = Path.GetFileName(jfile) + ".deadbeef.tmp";
    File.WriteAllText(Path.Combine(jdir, tmpName), payload);
    string hash = Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(payload)))
        .ToLowerInvariant();
    File.WriteAllText(jfile + ".journal",
        tmpName + "|" + hash + "|" + DateTime.UtcNow.Ticks);
    File.WriteAllText(jfile, "{corrupt");
    Check(AnnotationStore.LoadDocument(jdir, source, sizes)
              .Strokes.Count == 1,
          "autosave journal tmp recovers after crash mid-replace");
    try { Directory.Delete(root, recursive: true); } catch { }
    try { Directory.Delete(blocked + "-fallback", true); } catch { }
}

// Screen overlay incremental live ink: prefix segments + tail
// reconstruct SmoothLive exactly at EVERY raw prefix length, so
// emitted prefix ink is the final curve and lift changes nothing.
{
    var strokes = new List<List<InkPoint>>
    {
        // Sparse fast mouse curve.
        new() { new(0, 0, .5), new(30, 6, .6), new(56, 24, .4),
                new(90, 30, .7), new(140, 18, .5) },
        // Sharp corner + reversal.
        new() { new(0, 0, .5), new(40, 0, .5), new(40, 40, .5),
                new(41, 80, .5), new(10, 82, .5) },
        // Dense subdivided-style samples on a sine.
        Enumerable.Range(0, 120)
            .Select(i => new InkPoint(i * 2.5,
                50 + Math.Sin(i * 0.35) * 14, 0.3 + (i % 7) * 0.08))
            .ToList(),
        // Tiny stroke / dot.
        new() { new(10, 10, .6) },
        new() { new(10, 10, .6), new(13, 12, .6) },
        new() { new(10, 10, .6), new(11, 10, .6), new(11, 11, .6) },
    };
    bool exact = true;
    foreach (var raw in strokes)
    {
        // Incremental generation, as the canvas does it: segment
        // i is generated once when raw[i+1] exists and never
        // revised; only the tail is rebuilt per prefix.
        var generated = new List<InkPoint> { raw[0].Clone() };
        int nextSegment = 1;
        for (int n = 1; n <= raw.Count; n++)
        {
            while (nextSegment <= n - 2)
            {
                int i = nextSegment++;
                generated.AddRange(InkSmoothing.SegmentSamples(
                    raw[i - 1], raw[i], raw[i + 1], isFirst: i == 1));
            }
            var rebuilt = new List<InkPoint>(generated);
            if (n >= 2)
                rebuilt.AddRange(ScreenLiveInkLogic.TailSamples(
                    generated[^1], raw[n - 1]));
            var want = InkSmoothing.SmoothLive(raw.Take(n).ToList());
            if (rebuilt.Count != want.Count) { exact = false; break; }
            for (int i = 0; i < want.Count; i++)
                if (Math.Abs(rebuilt[i].X - want[i].X) > 1e-9 ||
                    Math.Abs(rebuilt[i].Y - want[i].Y) > 1e-9 ||
                    Math.Abs(rebuilt[i].P - want[i].P) > 1e-9)
                    exact = false;
        }
    }
    Check(exact,
        "screen live prefix+tail == SmoothLive at every prefix");

    // Emit planning: never emit inside the holdback, batch small
    // chunks, dense pending forces emission past the batch gate.
    double hold = ScreenLiveInkLogic.HoldbackArc(
        3.75, InkProfile.Standard, pressureSensitive: true);
    Check(hold >= InkGeometry.TaperLength(3.75, InkProfile.Standard),
        "screen live holdback covers end taper");
    Check(ScreenLiveInkLogic.HoldbackArc(
              15, InkProfile.Standard, pressureSensitive: false) > 0
          && ScreenLiveInkLogic.MinBatchArc(true) >
             ScreenLiveInkLogic.MinBatchArc(false),
        "highlighter chunks batch longer (fewer translucent joints)");
    var cum = Enumerable.Range(1, 100).Select(i => i * 0.3).ToList();
    int emit = ScreenLiveInkLogic.EmitCount(
        cum, arcFromAnchorToTip: 30, holdbackArc: 10,
        minBatchArc: 12, maxPending: 240);
    Check(emit > 0 && cum[emit - 1] <= 20
          && (emit == cum.Count || cum[emit] > 20),
        "emit stops exactly at holdback behind tip");
    Check(ScreenLiveInkLogic.EmitCount(
              cum, 15, holdbackArc: 10, minBatchArc: 12,
              maxPending: 240) == 0,
        "small emittable arc batches instead of emitting");
    Check(ScreenLiveInkLogic.EmitCount(
              cum, 15, holdbackArc: 10, minBatchArc: 12,
              maxPending: 50) > 0,
        "dense pending forces emission (bounded tip)");
    Check(ScreenLiveInkLogic.EmitCount(
              cum, 9, holdbackArc: 10, minBatchArc: 12,
              maxPending: 240) == 0,
        "nothing emits inside holdback");

    // Cap arc: exact endpoints, bulge through outward point,
    // every point on the cap circle (abuts, never overlaps).
    var cap = ScreenLiveInkLogic.CapArcPoints(
        100, 100, (100, 94), (100, 106), 1, 0, 6);
    Check(cap[0] == (100.0, 94.0) && cap[^1] == (100.0, 106.0)
          && cap.Any(p => p.X > 105.9 && Math.Abs(p.Y - 100) < 0.6)
          && cap.All(p => Math.Abs(Math.Sqrt(
              (p.X - 100) * (p.X - 100) +
              (p.Y - 100) * (p.Y - 100)) - 6) < 1e-9),
        "live cap semicircle abuts butt edge exactly");
    var capBack = ScreenLiveInkLogic.CapArcPoints(
        100, 100, (100, 106), (100, 94), -1, 0, 6);
    Check(capBack.Any(p => p.X < 94.1),
        "start cap bulges outward, not into the ribbon");
}


// ----- Session journal: crash/update tab recovery -----
{
    string dir = Path.Combine(Path.GetTempPath(),
        "anyink-session-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string pdf = Path.Combine(dir, "lesson.pdf");
        string ink = Path.Combine(dir, "saved.ink");
        File.WriteAllText(pdf, "pdf");
        File.WriteAllText(ink, "ink");
        string blank = Path.Combine(dir, "blank-pages",
            "blank-" + Guid.NewGuid().ToString("N") + ".pdf");
        string blank2 = Path.Combine(dir, "blank-pages",
            "blank-" + Guid.NewGuid().ToString("N") + ".pdf");

        // Round trip: library + project + two blanks, active = blank.
        var data = new SessionData
        {
            CleanShutdown = false,
            ActivePath = pdf,
            ActiveTabIndex = 2,
            Entries = new() { new SessionEntry { Path = pdf, Page = 3 } },
            Tabs = new()
            {
                new SessionTab { Kind = SessionTab.KindLibrary,
                    Path = pdf, ProjectPath = ink, Page = 3,
                    HasView = true, ViewScale = 1.5,
                    ViewOffsetX = -10, ViewOffsetY = 20, Mode = 2 },
                new SessionTab { Kind = SessionTab.KindProject,
                    Path = ink, Page = 1 },
                new SessionTab { Kind = SessionTab.KindBlank,
                    Path = blank, Page = 0, Mode = 1 },
                new SessionTab { Kind = SessionTab.KindBlank,
                    Path = blank2, Page = 2, Mode = 1 },
            },
        };
        SessionStore.SaveTo(dir, data);
        var loaded = SessionStore.LoadFrom(dir);
        Check(loaded != null && loaded.Tabs.Count == 4,
            "session: all tab kinds journaled");
        Check(loaded!.ActiveTabIndex == 2 &&
              loaded.Tabs[2].Kind == SessionTab.KindBlank &&
              loaded.Tabs[2].Path == blank,
            "session: active blank tab remembered");
        Check(loaded.Tabs[0].ProjectPath == ink &&
              loaded.Tabs[0].ViewScale == 1.5 && loaded.Tabs[0].Mode == 2,
            "session: library tab keeps project path + view");
        Check(SessionStore.NeedsRecovery(loaded),
            "session: unclean shutdown offers recovery");
        Check(SessionStore.RestorableTabs(loaded).Count == 4,
            "session: blank tabs restorable without a file");

        // Update restart: silent restore, no crash prompt.
        data.RestoreAfterUpdate = true;
        SessionStore.SaveTo(dir, data);
        loaded = SessionStore.LoadFrom(dir);
        Check(SessionStore.ShouldRestoreAfterUpdate(loaded) &&
              !SessionStore.NeedsRecovery(loaded),
            "session: update restart restores silently");

        // Clean close: nothing offered even with tabs journaled.
        data.RestoreAfterUpdate = false;
        data.CleanShutdown = true;
        SessionStore.SaveTo(dir, data);
        loaded = SessionStore.LoadFrom(dir);
        Check(!SessionStore.NeedsRecovery(loaded) &&
              !SessionStore.ShouldRestoreAfterUpdate(loaded),
            "session: clean close offers nothing");

        // Duplicates/invalid tabs never reach the journal.
        var messy = new SessionData
        {
            CleanShutdown = false,
            ActiveTabIndex = 99,
            Entries = new()
            {
                new SessionEntry { Path = pdf, Page = 1 },
                new SessionEntry { Path = pdf.ToUpperInvariant(), Page = 9 },
                new SessionEntry { Path = "  ", Page = 0 },
            },
            Tabs = new()
            {
                new SessionTab { Kind = SessionTab.KindLibrary, Path = pdf },
                new SessionTab { Kind = SessionTab.KindLibrary,
                    Path = pdf.ToUpperInvariant() },
                new SessionTab { Kind = SessionTab.KindBlank, Path = pdf },
                new SessionTab { Kind = "bogus", Path = ink },
                new SessionTab { Kind = SessionTab.KindProject, Path = ink,
                    Page = -5, HasView = true, ViewScale = double.NaN },
            },
        };
        SessionStore.SaveTo(dir, messy);
        loaded = SessionStore.LoadFrom(dir);
        Check(loaded!.Entries.Count == 1 && loaded.Entries[0].Page == 1,
            "session: duplicate library entries dropped, first wins");
        Check(loaded.Tabs.Count == 2 &&
              loaded.Tabs[1].Kind == SessionTab.KindProject &&
              loaded.Tabs[1].Page == 0 && !loaded.Tabs[1].HasView,
            "session: duplicate/invalid tabs dropped, values clamped");
        Check(loaded.ActiveTabIndex == -1,
            "session: out-of-range active index cleared");

        // Missing files are not restorable; blank still is.
        string gone = Path.Combine(dir, "gone.pdf");
        var missing = new SessionData
        {
            CleanShutdown = false,
            Tabs = new()
            {
                new SessionTab { Kind = SessionTab.KindLibrary, Path = gone },
                new SessionTab { Kind = SessionTab.KindBlank, Path = blank },
            },
        };
        var restorable = SessionStore.RestorableTabs(missing);
        Check(restorable.Count == 1 &&
              restorable[0].Kind == SessionTab.KindBlank,
            "session: missing library file skipped, blank kept");
        Check(SessionStore.NeedsRecovery(missing),
            "session: blank-only crash still offers recovery");
        missing.Tabs.RemoveAt(1);
        Check(!SessionStore.NeedsRecovery(missing),
            "session: nothing restorable, no recovery offer");

        // Legacy journal (entries + active path only) still recovers
        // the one tab old versions opened; no active path = none.
        File.WriteAllText(Path.Combine(dir, "session.json"),
            "{\"CleanShutdown\":false,\"ActivePath\":" +
            System.Text.Json.JsonSerializer.Serialize(pdf) +
            ",\"Entries\":[{\"Path\":" +
            System.Text.Json.JsonSerializer.Serialize(pdf) +
            ",\"Page\":4}]}");
        loaded = SessionStore.LoadFrom(dir);
        var legacy = SessionStore.RestorableTabs(loaded);
        Check(SessionStore.NeedsRecovery(loaded) && legacy.Count == 1 &&
              legacy[0].Kind == SessionTab.KindLibrary &&
              legacy[0].Page == 4,
            "session: legacy journal recovers active library tab");
        File.WriteAllText(Path.Combine(dir, "session.json"),
            "{\"CleanShutdown\":false,\"ActivePath\":null,\"Entries\":[{\"Path\":" +
            System.Text.Json.JsonSerializer.Serialize(pdf) +
            ",\"Page\":4}]}");
        loaded = SessionStore.LoadFrom(dir);
        Check(SessionStore.RestorableTabs(loaded).Count == 0 &&
              SessionStore.NeedsRecovery(loaded),
            "session: legacy library-only journal opens no tab unasked");

        // Corrupt main journal falls back to .bak.
        SessionStore.SaveTo(dir, data); // .bak = previous journal
        File.WriteAllText(Path.Combine(dir, "session.json"), "{corrupt");
        loaded = SessionStore.LoadFrom(dir);
        Check(loaded != null,
            "session: corrupt journal falls back to .bak");

        Check(SessionStore.IsBlankSyntheticPath(blank) &&
              !SessionStore.IsBlankSyntheticPath(pdf) &&
              !SessionStore.IsBlankSyntheticPath(
                  Path.Combine(dir, "blank-pages", "other.pdf")) &&
              !SessionStore.IsBlankSyntheticPath(null),
            "session: blank synthetic path validation");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}


// ----- Diagnostics stats (sendable session summary data) -----
{
    var d = new DiagnosticsStats();
    // Shape: 10 samples, 10 paints, none presented until a frame.
    for (int i = 0; i < 10; i++) { d.ShapeSample(); d.ShapePainted(100 + i); }
    Check(d.ShapeSamples == 10 && d.ShapePaints == 10
          && d.ShapePresented == 0,
          "diagnostics: shape samples/paints counted, presented waits for frame");
    d.RecordFrame(16.7, inkActive: true, nowMs: 125);
    Check(d.ShapePresented == 10 && d.ShapePaintToFrame.Count == 1,
          "diagnostics: frame presents pending shape paints with latency");
    // Painted-but-never-presented stays visible as a gap.
    d.ShapeSample(); d.ShapePainted(200);
    Check(d.ShapePaints == 11 && d.ShapePresented == 10,
          "diagnostics: unpresented paint shows as paints > presented");
    for (int i = 0; i < 90; i++) d.RecordFrame(16.7, false, 300 + i * 17);
    for (int i = 0; i < 10; i++) d.RecordFrame(60, true, 2000 + i * 60);
    Check(d.Frames.Count == 101 && d.Frames.Over(50) == 10
          && d.FramesInkActive.Count == 11
          && d.Frames.ApproxPercentile(50) <= 16.7
          && d.Frames.ApproxPercentile(95) >= 50,
          "diagnostics: frame histogram p50/p95 and over-50 count");
    d.ToolPressDone(3, applied: true);
    d.ToolPressDone(40, applied: true);
    d.ToolPressDone(0, applied: false);
    Check(d.ToolApplied == 2 && d.ToolDeduped == 1
          && d.ToolPress.MaxMs == 40,
          "diagnostics: tool applied/deduped + latency");
    d.EraserSample(5); d.EraserSample(42);
    d.EraserProcessed(8, 42); d.EraserProcessed(20, 3);
    Check(d.EraserSamples == 2 && d.EraserQueueMax == 42
          && d.EraserProcess.MaxMs == 20,
          "diagnostics: eraser samples, queue max, process slice");
    d.AutosaveDone(true, 120); d.AutosaveDone(false, 900);
    d.Error(); d.Info();
    string summary = d.SummaryText("profile: Tier 2, 3.9 GiB RAM -> Weak-PC mode");
    Check(d.AutosaveOk == 1 && d.AutosaveFailed == 1 && d.Errors == 1
          && summary.Contains("Weak-PC") && summary.Contains("[Shape preview]")
          && summary.Contains("presented=11")
          && summary.Contains("[Tool press]") && summary.Contains("[Eraser]")
          && summary.Contains("[Autosave]") && summary.Contains("[Frames]"),
          "diagnostics: summary text carries every section");
    Check(d.SummaryLine().Contains("shape samples=11")
          && d.SummaryLine().Contains("over50=10"),
          "diagnostics: one-line summary for periodic log");
    d.ArtefactBump(ToolArtefact.InputLogDropped);
    d.ArtefactBump(ToolArtefact.InputLogDropped);
    Check(d.DroppedEvents == 2
          && d.Artefacts.Of(ToolArtefact.InputLogDropped) == 2
          && d.SummaryText("p").Contains("dropped diagnostic events=2"),
          "overall: InputLogDropped counts in summary dropped");
    d.RecordFrame(21000, inkActive: false, nowMs: 99999);
    Check(d.IdleGaps == 1 && d.Frames.MaxMs <= 60,
          "overall: idle gap is not a 21s frame");
    var h = new DiagnosticsStats.Histogram();
    h.Record(double.NaN); h.Record(-1);
    Check(h.Count == 0, "diagnostics: junk histogram values rejected");
    // About/Settings: all three report files + folder button.
    Check(DiagnosticsFilesModule.Entries.Length == 3
          && DiagnosticsFilesModule.Entries[0].FileName
             == "diagnostics-summary.txt"
          && DiagnosticsFilesModule.Entries[1].FileName
             == "diagnostics.log"
          && DiagnosticsFilesModule.Entries[2].FileName
             == "error.log",
          "diagfolder: three report files, summary/log/error");
    Check(DiagnosticsFilesModule.PathFor(
              @"C:\Users\T\AppData\Roaming\AnyInk", "error")
          == Path.Combine(@"C:\Users\T\AppData\Roaming\AnyInk",
                          "error.log")
          && DiagnosticsFilesModule.PathFor(@"C:\AnyInk", "junk")
             == null
          && DiagnosticsFilesModule.PathFor("", "summary") == null,
          "diagfolder: path resolves in AppData, junk key null");
    Check(DiagnosticsFilesModule.ExplorerFolderArgs(
              @"C:\Users\A B\AppData\Roaming\AnyInk\")
          == "\"C:\\Users\\A B\\AppData\\Roaming\\AnyInk\""
          && DiagnosticsFilesModule.PlaceholderText("summary")
             .Contains("no data yet")
          && DiagnosticsFilesModule.PlaceholderText("junk") == "",
          "diagfolder: explorer args quoted, placeholder safe");
}

// ----- Thickness / pinch / slider-input round -----
{
    // Standard pens: NO velocity thinning at any speed (chosen
    // thickness is laid thickness); brush keeps its thinning.
    Eq(InkDynamics.EffectivePressure(0.5, 0.0, InkProfile.Standard),
       0.5, "standard pen slow full pressure");
    Eq(InkDynamics.EffectivePressure(0.5, 4.0, InkProfile.Standard),
       0.5, "standard pen fast still full pressure");
    Eq(InkDynamics.EffectivePressure(0.8, 3.0, InkProfile.Standard),
       0.8, "standard pen real pressure untouched by speed");
    Check(InkDynamics.EffectivePressure(0.5, 4.0, InkProfile.Brush)
          < 0.5 * 0.65,
          "brush still thins strongly when fast");
    // EMA speed: one short-interval spike cannot jump the speed;
    // sustained speed converges.
    double ema = InkDynamics.SmoothSpeed(0.5, 8.0, 2.0);
    Check(ema > 0.5 && ema < 1.2,
          "speed EMA absorbs one duplicate-interval spike");
    for (int i = 0; i < 40; i++)
        ema = InkDynamics.SmoothSpeed(ema, 2.0, 8.0);
    Check(Math.Abs(ema - 2.0) < 0.05,
          "speed EMA converges to sustained speed");
    Eq(InkDynamics.SmoothSpeed(1.0, 1.0, 16.0), 1.0,
       "speed EMA steady state exact");
    // Duplicate sample predicate: same target again (another
    // flavour) or on top of the stored point = duplicate; a real
    // step = not.
    Check(InkDynamics.IsDuplicateSample(10, 10, 12, 10, 12.1, 10),
          "duplicate flavour sample at last target dropped");
    Check(InkDynamics.IsDuplicateSample(10, 10, 12, 10, 10.1, 10.1),
          "sample on stored point dropped");
    Check(!InkDynamics.IsDuplicateSample(10, 10, 12, 10, 14, 10),
          "real step is not a duplicate");
    Check(!InkDynamics.IsDuplicateSample(10, 10, 12, 10, 12, 12),
          "turn away from last target is not a duplicate");
    // Pinch stronger qualification: small drift / pan-dominant
    // separation change never zooms; genuine pinch still does.
    Check(!PinchZoomLogic.Qualifies(200, 214, 0),
          "pinch 14 DIP drift no longer qualifies");
    Check(!PinchZoomLogic.Qualifies(200, 224, 40),
          "pinch pan-dominant travel rejected");
    Check(!PinchZoomLogic.Qualifies(400, 424, 0),
          "pinch wide fingers need relative change too");
    Check(PinchZoomLogic.Qualifies(200, 232, 10),
          "genuine pinch still qualifies");
    Check(PinchZoomLogic.QualifyStreakMoves >= 2,
          "pinch needs consecutive qualifying moves");
    // Unknown move never creates a pinch member; known move and
    // ink-path unknown creation still work.
    var pt = new InkPointerTracker();
    pt.Down("touch", 1, 100, 100, 0);
    Check(pt.Move("touch", 2, 300, 100, 16,
                  createUnknown: false) == InkPointerEvent.None
          && pt.Count == 1,
          "pinch unknown move creates no second finger");
    Check(pt.Move("touch", 2, 104, 100, 32,
                  createUnknown: false) == InkPointerEvent.None
          && pt.Count == 1,
          "pinch unknown near move aliases nothing");
    pt.Down("touch", 2, 300, 100, 48);
    Check(pt.Count == 2
          && pt.Move("touch", 2, 320, 100, 64,
                     createUnknown: false)
             == InkPointerEvent.Moved,
          "pinch pair forms on real downs, moves tracked");
    // Stale prune by live-contact set: phantom member dropped.
    Check(pt.RetainKeys(new HashSet<string> { "touch:2" }) == 1
          && pt.Contains("touch:2") && !pt.Contains("touch:1"),
          "pinch stale member pruned by live contacts");
    // Stroke width/pressure diagnostics aggregation.
    var ds = new DiagnosticsStats();
    ds.StrokeDone(2.0, 1.95, 0.5, 0.42, 120);
    ds.StrokeDone(3.0, 2.1, 0.35, 0.2, 80);
    ds.StrokeDone(0, 0, 0, 0, 0); // junk rejected
    Check(ds.StrokeCount == 2 && ds.StrokePoints == 200
          && Math.Abs(ds.StrokeMeanWidth - 2.5) < 1e-9
          && Math.Abs(ds.StrokeMeanPressure - 0.425) < 1e-9
          && ds.SummaryText("h").Contains("[Ink strokes]")
          && ds.SummaryLine().Contains("effWidth="),
          "diagnostics: stroke width/pressure summary");
}


// ----- Point 3: Shapes table + front thickness -----
Check(InkPalette.ShapeThicknessPresets.SequenceEqual(
        new[] { 1.0, 2.0, 3.0 }),
      "shape front presets restored to settled 1/2/3");
Check(InkPalette.ShapeThicknessPresets.SequenceEqual(
        InkPalette.PenThicknessPresets),
      "shape/compass preset scale identical to pen, no silent rescale");
Check(InkPalette.ShapeThicknessPresets[1] ==
        InkPalette.ShapeThicknessDefault
      && InkPalette.ShapeThicknessDefault == 2.0,
      "shape default is middle preset 2");
Check(InkPalette.NearestPresetIndex(
        InkPalette.ShapeThicknessPresets, 3.0) == 2 &&
      InkPalette.NearestPresetIndex(
        InkPalette.ShapeThicknessPresets, 1.0) == 0,
      "shape preset circles light small/large");
Check(InkPalette.ClampShapeThickness(8.0) == 8.0,
      "shape slider still allows thicker than presets");
// One-time migration: saved old shape default 4.5 resets once to
// middle 2; deliberate values and post-migration 4.5 stay.
Check(new InkSettings { ShapeThickness = 4.5 }
        .ApplyPenDefaultRestore().ShapeThickness == 2.0,
      "old shape default 4.5 resets once to 2");
Check(new InkSettings { ShapeThickness = 8.0 }
        .ApplyPenDefaultRestore().ShapeThickness == 8.0,
      "deliberate thicker shape slider value kept");
Check(new InkSettings { ShapeThickness = 4.5,
        ShapeThicknessPresets123 = true }
        .ApplyPenDefaultRestore().ShapeThickness == 4.5,
      "deliberate 4.5 after migration kept");
{
    var table = new Stroke { Kind = ShapeKind.Table,
        TableRows = 2, TableCols = 3,
        Points = { new InkPoint(0,0), new InkPoint(300,0),
                   new InkPoint(300,100), new InkPoint(0,100) } };
    // Shapes: cell interior and grid line both take whole table.
    Check(ShapeGeometry.TableContains(table, 150, 25),
          "shapes: table cell interior contained");
    Check(ShapeGeometry.TableContains(table, 150, 50),
          "shapes: table grid line contained");
    Check(!ShapeGeometry.TableContains(table, 350, 50),
          "shapes: outside table not contained");
    Check(ShapeGeometry.HitTest(table, 150, 25, 2,
            includeTableInterior: true),
          "shapes: interior hit selects whole table");
    // Pointer/Select default unchanged: interior no hit, line hit.
    Check(!ShapeGeometry.HitTest(table, 150, 25, 2),
          "pointer: table interior still no hit");
    Check(ShapeGeometry.HitTest(table, 150, 50, 2),
          "pointer: table grid line still hits");
    Check(ShapeGeometry.TableLineHit(table, 150, 50, 2) != null,
          "pointer/pen: table line modify target unchanged");
    // Rotated table interior follows the parallelogram.
    var rot = new Stroke { Kind = ShapeKind.Table,
        TableRows = 2, TableCols = 2,
        Points = { new InkPoint(100,0), new InkPoint(200,100),
                   new InkPoint(100,200), new InkPoint(0,100) } };
    Check(ShapeGeometry.TableContains(rot, 100, 100) &&
          !ShapeGeometry.TableContains(rot, 10, 10),
          "shapes: rotated table interior exact");
}

// ----- Point 7: rectangle selection like lasso -----
{
    Stroke Ink(params (double X, double Y)[] pts) => new()
    {
        Kind = ShapeKind.Freehand,
        Points = pts.Select(pt => new InkPoint(pt.X, pt.Y)).ToList(),
    };
    var inkIn = Ink((20, 20), (60, 60));
    var inkCross = Ink((0, 50), (200, 50));
    var inkOut = Ink((300, 300), (340, 340));
    // Bounds overlap the box, ink itself never enters it.
    var diagonal = new Stroke { Kind = ShapeKind.Line,
        Points = { new InkPoint(0, 100), new InkPoint(100, 0) } };
    var rectShape = new Stroke { Kind = ShapeKind.Rectangle,
        Points = { new InkPoint(20, 20), new InkPoint(80, 80) } };
    var table = new Stroke { Kind = ShapeKind.Table,
        TableRows = 2, TableCols = 3,
        Points = { new InkPoint(0,0), new InkPoint(300,0),
                   new InkPoint(300,100), new InkPoint(0,100) } };
    var ellipse = new Stroke { Kind = ShapeKind.Ellipse,
        Points = { new InkPoint(0, 0), new InkPoint(100, 100) } };

    Check(LassoGeometry.RectSelects(inkIn, 10, 10, 70, 70),
          "rect select: contained ink taken");
    Check(LassoGeometry.RectSelects(inkCross, 80, 40, 120, 60),
          "rect select: crossing ink taken");
    Check(!LassoGeometry.RectSelects(inkOut, 10, 10, 70, 70),
          "rect select: outside ink left");
    Check(!LassoGeometry.RectSelects(diagonal, 0, 0, 40, 40),
          "rect select: bounds-only diagonal not taken");
    Check(LassoGeometry.RectSelects(rectShape, 10, 10, 90, 90),
          "rect select: contained shape taken");
    Check(LassoGeometry.RectSelects(rectShape, 70, 70, 120, 120),
          "rect select: shape outline crossing taken");
    Check(LassoGeometry.RectSelects(table, 110, 10, 140, 40),
          "rect select: box inside table cell takes table");
    Check(LassoGeometry.RectSelects(table, 90, 40, 210, 60),
          "rect select: box over table grid takes table");
    Check(!LassoGeometry.RectSelects(table, 310, 10, 360, 60),
          "rect select: box outside table leaves table");
    Check(LassoGeometry.RectSelects(ellipse, 40, 40, 60, 60),
          "rect select: box inside ellipse takes ellipse");
    Check(!LassoGeometry.RectSelects(ellipse, 0, 0, 10, 10),
          "rect select: ellipse bounds corner not taken");
    // Mixed box: ink + shape + table together, outside ink left.
    var mixed = LassoGeometry.SelectInRect(
        new[] { inkIn, rectShape, table, inkOut }, 10, 10, 90, 90);
    Check(mixed.Count == 3 && mixed.Contains(inkIn) &&
          mixed.Contains(rectShape) && mixed.Contains(table),
          "rect select: ink+shape+table together");
    Check(LassoGeometry.SelectInRect(
            new[] { inkOut }, 10, 10, 70, 70).Count == 0,
          "rect select: empty box selects nothing");
    // Corner order does not matter (drag up-left).
    Check(LassoGeometry.RectSelects(inkIn, 70, 70, 10, 10),
          "rect select: reversed drag corners");
}

// ----- Point 5: fullscreen lock default/restore/manual -----
Check(MoveLockLogic.DefaultForPage(595, 842, MoveLock.Free) ==
        MoveLock.VerticalOnly,
      "lock: fullscreen portrait default VerticalOnly");
Check(MoveLockLogic.DefaultForPage(960, 540, MoveLock.Free) ==
        MoveLock.Locked,
      "lock: fullscreen landscape default Locked");
Check(MoveLockLogic.DefaultForPage(500, 500, MoveLock.Free) ==
        MoveLock.VerticalOnly,
      "lock: square page defaults VerticalOnly");
Check(MoveLockLogic.DefaultForPage(0, 0, MoveLock.Free) ==
        MoveLock.Free,
      "lock: unknown page keeps current");
Check(MoveLockLogic.Next(MoveLock.Free) == MoveLock.VerticalOnly &&
      MoveLockLogic.Next(MoveLock.VerticalOnly) == MoveLock.Locked &&
      MoveLockLogic.Next(MoveLock.Locked) == MoveLock.Free,
      "lock: K cycles Free/Vertical/Locked");
{
    // Enter portrait from Free, exit restores Free.
    var (mode, prior, manual) = MoveLockLogic.EnterFullscreen(
        MoveLock.Free, 595, 842);
    Check(mode == MoveLock.VerticalOnly && prior == MoveLock.Free &&
          !manual, "lock: enter portrait applies default, saves prior");
    Check(MoveLockLogic.ExitFullscreen(mode, prior, manual) ==
            MoveLock.Free,
          "lock: exit restores prior when not manual");
    // Enter landscape from a manual windowed Locked: default is
    // Locked anyway; prior still restored on exit.
    (mode, prior, manual) = MoveLockLogic.EnterFullscreen(
        MoveLock.VerticalOnly, 960, 540);
    Check(mode == MoveLock.Locked &&
          MoveLockLogic.ExitFullscreen(mode, prior, manual) ==
            MoveLock.VerticalOnly,
          "lock: enter landscape Locked, exit restores prior");
    // Manual choice in fullscreen sticks out of fullscreen.
    Check(MoveLockLogic.ExitFullscreen(
            MoveLock.Free, MoveLock.VerticalOnly, manual: true) ==
            MoveLock.Free,
          "lock: manual choice not restored away on exit");
    // Page swap reapplies only fullscreen + not manual.
    Check(MoveLockLogic.PageSwap(MoveLock.VerticalOnly, 960, 540,
            fullscreen: true, manual: false) == MoveLock.Locked,
          "lock: swap to landscape reapplies Locked");
    Check(MoveLockLogic.PageSwap(MoveLock.Locked, 595, 842,
            fullscreen: true, manual: false) ==
            MoveLock.VerticalOnly,
          "lock: swap to portrait reapplies VerticalOnly");
    Check(MoveLockLogic.PageSwap(MoveLock.Free, 960, 540,
            fullscreen: true, manual: true) == MoveLock.Free,
          "lock: manual choice survives page swap");
    Check(MoveLockLogic.PageSwap(MoveLock.Free, 960, 540,
            fullscreen: false, manual: false) == MoveLock.Free,
          "lock: windowed page swap never reapplies");
}

// ----- Point 5: flip toolbar canonical order + persist -----
Check(ChromeLogic.ToolbarOrder(5, flipped: false)
        .SequenceEqual(new[] { 0, 1, 2, 3, 4 }),
      "flip: unflipped colour order canonical");
Check(ChromeLogic.ToolbarOrder(5, flipped: true)
        .SequenceEqual(new[] { 4, 3, 2, 1, 0 }),
      "flip: colour children exact reverse");
Check(ChromeLogic.ToolbarOrder(3, flipped: true)
        .SequenceEqual(new[] { 2, 1, 0 }),
      "flip: thickness children exact reverse");
Check(ChromeLogic.ToolbarOrder(0, flipped: true).Length == 0 &&
      ChromeLogic.ToolbarOrder(1, flipped: true)
        .SequenceEqual(new[] { 0 }),
      "flip: empty/single panel safe");
{
    // Flip twice from canonical = original order exactly.
    var canonical = Enumerable.Range(0, 27).ToList();
    var once = ChromeLogic.ToolbarOrder(canonical.Count, true)
        .Select(i => canonical[i]).ToList();
    var back = ChromeLogic.ToolbarOrder(canonical.Count, false)
        .Select(i => canonical[i]).ToList();
    Check(once[0] == 26 && once[^1] == 0 &&
          back.SequenceEqual(canonical),
          "flip: toolbar reverse then canonical restore");
}
Check(!new InkSettings().Normalized().ToolbarFlipped,
      "flip: default unflipped");
Check(new InkSettings { ToolbarFlipped = true }
        .Normalized().ToolbarFlipped,
      "flip: persisted setting survives normalize");

Check(!new InkSettings().ThumbEraserEnabled
      && new InkSettings().PalmEraseEnabled
      && new InkSettings().DiagnosticsEnabled
      && new InkSettings().PrefetchEnabled
      && new InkSettings().InkPolishEnabled,
      "settings: thumb off, palm/diagnostics/prefetch/polish on by default");
Check(new InkSettings { ThumbEraserEnabled = true,
        PalmEraseEnabled = false, DiagnosticsEnabled = false,
        PrefetchEnabled = false, InkPolishEnabled = false }
        .Normalized() is { ThumbEraserEnabled: true,
        PalmEraseEnabled: false, DiagnosticsEnabled: false,
        PrefetchEnabled: false, InkPolishEnabled: false },
      "settings: toggles survive normalize (persisted)");


// ===== Modular safe-coding separation (2026-12-24) =====
// Per-tool modules + cross-tool conflict matrix. Each tool owns
// its session; no tool may write another tool's state.
{
    // Session single-owner: duplicate flavour swallowed, its
    // lift never ends/restarts owner, capture release required.
    var pen = new PenToolModule();
    Check(pen.Press(InputFlavour.Touch, 7) == ToolPressOutcome.Owned,
          "module pen: first press owns");
    Check(pen.Press(InputFlavour.Mouse, 0)
              == ToolPressOutcome.DuplicateSwallowed,
          "module pen: promoted twin swallowed");
    Check(!pen.Release(InputFlavour.Mouse, 0) && pen.Session.Active
              && pen.Session.CaptureReleaseRequired,
          "module pen: twin lift keeps owner, capture release set");
    Check(pen.Move(InputFlavour.Touch, 7)
              && !pen.Move(InputFlavour.Mouse, 0),
          "module pen: only owner moves");
    Check(pen.Release(InputFlavour.Touch, 7) && !pen.Session.Active,
          "module pen: owner release ends");

    // Isolation: pen session never touches eraser/select state.
    var eraser = new EraserToolModule();
    var select = new SelectToolModule();
    pen.Press(InputFlavour.Stylus, 1);
    Check(!eraser.Session.Active && !select.Session.Active,
          "module isolation: pen press leaves eraser/select idle");
    pen.Cancel();
    Check(!pen.Session.Active && pen.Session.CaptureReleaseRequired,
          "module pen: cancel cleans own session only");

    // Pen over table writes; Pointer only slides line; Shapes whole.
    Check(!PenToolModule.GrabsTableLine(ToolKind.Pen)
              && !ShapeToolModule.TableLineGrabbedBy(ToolKind.Pen)
              && !ShapeToolModule.TableLineGrabbedBy(ToolKind.Shapes)
              && ShapeToolModule.TableLineGrabbedBy(ToolKind.Pointer)
              && PointerToolModule.SlidesTableLine(ToolKind.Pointer),
          "conflict: table line Pointer-only, pen writes over");

    // Eraser palm cap + thumb default + clear-whole confirm.
    Check(EraserToolModule.PalmRadius(1000)
              == EraserToolModule.PalmMaxRadiusDip
              && EraserToolModule.PalmRadius(10)
              == EraserToolModule.PalmPerFingerRadiusDip
              && !new EraserToolModule().ThumbEnabled
              && EraserToolModule.ClearWholeNeedsDoubleConfirm,
          "module eraser: palm capped, thumb off, double confirm");

    // Pointer fullscreen defaults + pinch real touches only.
    Check(PointerToolModule.FullscreenDefault(true)
              == MoveLock.VerticalOnly
              && PointerToolModule.FullscreenDefault(false)
              == MoveLock.Locked
              && PointerToolModule.MayPan(MoveLock.VerticalOnly, false)
              && !PointerToolModule.MayPan(MoveLock.VerticalOnly, true)
              && !PointerToolModule.PinchQualifies(1)
              && PointerToolModule.PinchQualifies(2),
          "module pointer: fullscreen lock + pinch rules");

    // Select keeps selection only for select/lasso/shapes.
    Check(SelectToolModule.KeepsSelection(ToolKind.Lasso)
              && SelectToolModule.KeepsSelection(ToolKind.Shapes)
              && !SelectToolModule.KeepsSelection(ToolKind.Pen)
              && SelectToolModule.RectangleSelectsIntersecting,
          "module select: selection ownership");

    // Shape live preview: any flavour, never under modal geo.
    Check(ShapeToolModule.PreviewMayFeed(true, GeoToolKind.None)
              && ShapeToolModule.PreviewMayFeed(true, GeoToolKind.SetSquare45)
              && !ShapeToolModule.PreviewMayFeed(true, GeoToolKind.Compass)
              && !ShapeToolModule.PreviewMayFeed(true, GeoToolKind.Divider)
              && !ShapeToolModule.PreviewMayFeed(false, GeoToolKind.None),
          "conflict: shape live feeds, modal geo blocks");

    // Geometry sticky: use never deselects, toggle unselects,
    // other tool dismisses, intelligent never alongside.
    var geo = new GeometryToolModule();
    geo.Set(GeoToolKind.Compass);
    Check(geo.AfterUse() == GeoToolKind.Compass
              && geo.AfterUse() == GeoToolKind.Compass,
          "module geometry: compass sticky after repeated use");
    Check(!InputArbitration.IntelligentMayWrite(
              ToolKind.Shapes, true, GeoToolKind.Compass)
              && InputArbitration.IntelligentMayWrite(
              ToolKind.Shapes, true, GeoToolKind.None)
              && !InputArbitration.IntelligentMayWrite(
              ToolKind.Pen, true, GeoToolKind.None),
          "conflict: compass never intelligent");
    Check(InputArbitration.Route(GeoToolKind.Divider, false, ToolKind.Pen)
              == InputArbitration.PressRoute.GeometryModal
              && InputArbitration.Route(GeoToolKind.SetSquare60, true, ToolKind.Pen)
              == InputArbitration.PressRoute.GeometryEdgeBody
              && InputArbitration.Route(GeoToolKind.SetSquare60, false, ToolKind.Pen)
              == InputArbitration.PressRoute.SelectedTool,
          "arbitration: modal > edge body > selected tool");
    Check(geo.Toggle(GeoToolKind.Compass) == GeoToolKind.None,
          "module geometry: same instrument tap unselects");
    geo.Set(GeoToolKind.Divider);
    Check(geo.DismissOnToolSelect(ToolKind.Pen)
              && geo.DismissOnToolSelect(ToolKind.Pointer)
              && geo.AfterUse() == GeoToolKind.Divider,
          "module geometry: divider sticky, explicit tool dismisses");

    // Geometry escape trap matrix: sticky only on canvas/same
    // instrument/other geometry; every chrome exit deselects.
    foreach (var kind in new[] { GeoToolKind.Compass, GeoToolKind.Divider })
    {
        Check(!GeometryEscapeModule.ShouldEscape(kind, GeometryPressTarget.Canvas)
              && !GeometryEscapeModule.ShouldEscape(kind, GeometryPressTarget.SameInstrument)
              && !GeometryEscapeModule.ShouldEscape(kind, GeometryPressTarget.OtherGeometry),
              $"geometry escape: {kind} sticky on canvas/same/other-geometry");
        Check(GeometryEscapeModule.ShouldEscape(kind, GeometryPressTarget.ToolbarOrPopover)
              && GeometryEscapeModule.ShouldEscape(kind, GeometryPressTarget.TabBar)
              && GeometryEscapeModule.ShouldEscape(kind, GeometryPressTarget.PageControls)
              && GeometryEscapeModule.ShouldEscape(kind, GeometryPressTarget.OtherChrome),
              $"geometry escape: {kind} toolbar/tab/page/chrome always exits");
    }
    Check(GeometryEscapeModule.ReasonFor(GeometryPressTarget.TabBar)
              == GeometryEscapeReason.Tab
          && GeometryEscapeModule.ReasonFor(GeometryPressTarget.PageControls)
              == GeometryEscapeReason.Page
          && GeometryEscapeModule.ReasonFor(GeometryPressTarget.ToolbarOrPopover)
              == GeometryEscapeReason.Toolbar,
          "geometry escape: deselect reason classified");
    Check(GeometryEscapeModule.CaptureIsStale(true, false, false)
          && GeometryEscapeModule.CaptureIsStale(true, true, false)
          && !GeometryEscapeModule.CaptureIsStale(true, true, true)
          && !GeometryEscapeModule.CaptureIsStale(false, false, false),
          "geometry escape: capture watchdog only stale capture");
    Check(!GeometryEscapeModule.ShouldEscape(
              GeoToolKind.SetSquare45, GeometryPressTarget.TabBar),
          "geometry escape: edge instrument not modal-trapped");

    // Capture hygiene (low-end trap): stale owner reclaim on
    // every flavour, duplicate flavour never cleared, capture
    // only after geometry checks, frame-coalesced repaint and
    // popup shadows off on Tier 0 / weak.
    Check(GeometryCapturePolicy.OwnerIsStale(false, true, 5000, 4)
          && GeometryCapturePolicy.OwnerIsStale(false, true, 100, 200)
          && !GeometryCapturePolicy.OwnerIsStale(false, true, 100, 4)
          && !GeometryCapturePolicy.OwnerIsStale(true, true, 5000, 200)
          && !GeometryCapturePolicy.OwnerIsStale(false, false, 5000, 200),
          "geometry capture: stale owner cleared, duplicate flavour kept, live drag kept");
    Check(!GeometryCapturePolicy.MouseCaptureAllowed(true, true, false)
          && !GeometryCapturePolicy.MouseCaptureAllowed(true, false, false)
          && GeometryCapturePolicy.MouseCaptureAllowed(true, false, true)
          && GeometryCapturePolicy.MouseCaptureAllowed(false, false, false),
          "geometry capture: duplicate modal press never captures mouse");
    Check(GeometryCapturePolicy.CoalesceGeometryRepaint(0, false)
          && GeometryCapturePolicy.CoalesceGeometryRepaint(2, true)
          && GeometryCapturePolicy.CoalesceGeometryRepaint(2, false),
          "onepath geometry: repaint coalesced on every PC");
    Check(!GeometryCapturePolicy.PopupShadowEnabled(0, false)
          && !GeometryCapturePolicy.PopupShadowEnabled(2, true)
          && !GeometryCapturePolicy.PopupShadowEnabled(1, false)
          && !GeometryCapturePolicy.PopupShadowEnabled(2, false),
          "onepath geometry: popup shadow off on every PC");

    // Divider never traps: cancel/release always frees session.
    geo.Press(InputFlavour.Touch, 3);
    geo.Cancel();
    Check(!geo.Session.Active && geo.Session.CaptureReleaseRequired,
          "conflict: divider cancel frees capture, no Esc trap");

    // Stamp one tap one stamp; far/late tap places again.
    var stamp = new StampLaserToolModule();
    Check(stamp.TryPlace(1000, 100, 100)
              && !stamp.TryPlace(1050, 104, 102)
              && stamp.TryPlace(1100, 400, 400)
              && stamp.TryPlace(2000, 400, 400),
          "module stamp: twin swallowed, real tap places");

    // Screen annotate isolated from page tools.
    var screen = new ScreenAnnotateToolModule();
    Check(screen.Press(InputFlavour.Touch, 1)
              == ToolPressOutcome.NotMine,
          "module screen: closed overlay takes no press");
    screen.Open();
    Check(screen.Press(InputFlavour.Touch, 1) == ToolPressOutcome.Owned,
          "module screen: open overlay owns own session");
    screen.Close();
    Check(!screen.Active && !screen.Session.Active,
          "module screen: close cleans own session");

    // Toolbar plan: retap popover vs compass trap escape.
    var retap = ToolbarSelectionModule.Decide(ToolKind.Pen,
        ToolKind.Pen, GeoToolKind.None, true, false);
    Check(retap.OpenPopoverOnly && !retap.DismissGeometry,
          "toolbar: pen retap opens popover when free");
    var escape = ToolbarSelectionModule.Decide(ToolKind.Pen,
        ToolKind.Pen, GeoToolKind.Compass, true, false);
    Check(!escape.OpenPopoverOnly && escape.DismissGeometry
              && !escape.IsNoOp,
          "conflict: pen retap under compass dismisses compass");
    var toPen = ToolbarSelectionModule.Decide(ToolKind.Shapes,
        ToolKind.Pen, GeoToolKind.Divider, true, false);
    Check(toPen.DismissGeometry && toPen.ClearSelection,
          "toolbar: explicit pen dismisses divider + clears sel");
    var toLasso = ToolbarSelectionModule.Decide(ToolKind.Select,
        ToolKind.Lasso, GeoToolKind.None, true, false);
    Check(!toLasso.ClearSelection,
          "toolbar: select->lasso keeps selection");

    // Page navigation gates.
    var nav = new PageNavigationModule();
    Check(nav.WheelMayChangePage(1000)
              && !nav.WheelMayChangePage(1100)
              && nav.WheelMayChangePage(2000)
              && PageNavigationModule.SliderNavigatesOnRelease
              && PageNavigationModule.SwipeSlidesPerGesture == 1,
          "module pagenav: wheel gate, slider release, one swipe");

    // Artefact counters: screen behaviour inferable from log.
    var counters = new ToolArtefactCounters();
    counters.Bump(ToolArtefact.CompassClickDot);
    counters.Bump(ToolArtefact.CompassDragLine);
    counters.Bump(ToolArtefact.CompassDragLine);
    Check(counters.Of(ToolArtefact.CompassClickDot) == 1
              && counters.Of(ToolArtefact.CompassDragLine) == 2
              && counters.Of(
                  ToolArtefact.IntelligentWritingAlongsideGeometry) == 0
              && counters.Describe().Contains("CompassDragLine=2"),
          "diagnostics: artefact counters describe screen");
    var stats = new DiagnosticsStats();
    stats.Artefacts.Bump(ToolArtefact.DividerClickDot);
    Check(stats.SummaryText("h").Contains("DividerClickDot=1")
              && stats.SummaryLine().Contains("artefacts"),
          "diagnostics: summary carries artefacts");
}


// ----- Proactive completeness: thumbnail multi-select -----
{
    var pages = new List<PageEntry>
    {
        PageEntry.Original(0, 595, 842),
        PageEntry.Blank(595, 842, "#FFFFFFFF"),
        PageEntry.Blank(595, 842, "#FF112233"),
        PageEntry.Image(960, 540, "shot.png"),
        PageEntry.Original(1, 595, 842),
    };
    var ink0 = new Stroke { PageId = pages[0].Id, Page = 0,
        Points = new() { new(1, 1), new(9, 9) } };
    var ink1 = new Stroke { PageId = pages[1].Id, Page = 1,
        Points = new() { new(2, 2), new(8, 8) } };
    var ink4 = new Stroke { PageId = pages[4].Id, Page = 4,
        Points = new() { new(3, 3), new(7, 7) } };
    var strokes = new List<Stroke> { ink0, ink1, ink4 };
    var checkedIds = new HashSet<string>
        { pages[1].Id, pages[2].Id, pages[3].Id, pages[0].Id };

    Check(ThumbnailMultiSelectModule.CheckedIndices(pages, checkedIds)
              .SequenceEqual(new[] { 0, 1, 2, 3 }),
          "multiselect: checked indices in sequence order");
    Check(ThumbnailMultiSelectModule.Targets(pages, checkedIds, 4)
              .SequenceEqual(new[] { 0, 1, 2, 3 }),
          "multiselect: checked wins over fallback for every action");
    Check(ThumbnailMultiSelectModule.Targets(
              pages, new HashSet<string>(), 4).SequenceEqual(new[] { 4 })
          && ThumbnailMultiSelectModule.Targets(
              pages, new HashSet<string>(), 99).Count == 0,
          "multiselect: no checks falls back to selected/current only");
    Check(!ThumbnailMultiSelectModule.AllChecked(pages, checkedIds)
          && ThumbnailMultiSelectModule.AllChecked(pages,
              new HashSet<string>(pages.Select(p => p.Id))),
          "multiselect: All/Clear toggle state");

    // Multi-colour: blanks recolour together, original/image untouched.
    var plan = ThumbnailMultiSelectModule.PlanColour(
        pages, new[] { 0, 1, 2, 3 }, "#FF112233");
    Check(plan.Changes.Count == 1 && plan.SkippedNonBlank == 2
          && plan.AlreadyThatColour == 1
          && plan.Changes[0].Entry.Id == pages[1].Id
          && plan.Changes[0].Before == "#FFFFFFFF",
          "multi-colour: only changed blanks planned, original/image skipped");
    ThumbnailMultiSelectModule.ApplyColour(plan);
    Check(pages[1].FillColor == "#FF112233"
          && pages[0].FillColor == null && pages[3].FillColor == "#FFFFFFFF",
          "multi-colour: blanks recoloured, original/image untouched");
    var plan2 = ThumbnailMultiSelectModule.PlanColour(
        pages, new[] { 1, 2 }, "#FF445566");
    Check(plan2.Changes.Count == 2,
          "multi-colour: every checked blank changes at once");

    // Duplicate: copy after source, fresh id, ink deep-copied+rehomed.
    var dups = ThumbnailMultiSelectModule.BuildDuplicates(
        pages, strokes, new[] { 0, 1, 3 });
    Check(dups.Count == 3
          && dups.Select(d => d.InsertIndex).SequenceEqual(new[] { 1, 3, 6 }),
          "multi-duplicate: each copy lands right after its source");
    Check(dups[0].Entry.OriginalIndex == 0
          && dups[0].Entry.Id.StartsWith("dup:")
          && dups[0].Entry.Id != pages[0].Id
          && dups[1].Entry.IsBlank && dups[1].Entry.Id != pages[1].Id
          && dups[2].Entry.IsImagePage && dups[2].Entry.ImageFile == "shot.png",
          "multi-duplicate: fresh identities, source kind preserved");
    Check(dups[0].Strokes.Count == 1
          && dups[0].Strokes[0].PageId == dups[0].Entry.Id
          && !ReferenceEquals(dups[0].Strokes[0], ink0)
          && dups[0].Strokes[0].Points[0].X == 1,
          "multi-duplicate: ink deep-copied onto the copy");
    dups[0].Strokes[0].Points[0].X = 99;
    Check(ink0.Points[0].X == 1,
          "multi-duplicate: editing copy ink never edits source ink");

    // Duplicated original survives autosave sanitize (dup: identity).
    var persisted = new List<PageEntry?>
        { pages[0].Clone(), dups[0].Entry.Clone(), pages[4].Clone() };
    var sanitized = PageSequence.Sanitize(persisted,
        new List<(double, double)> { (595, 842), (595, 842) });
    Check(sanitized.Count == 3 && sanitized[1].Id == dups[0].Entry.Id
          && sanitized[1].OriginalIndex == 0,
          "multi-duplicate: duplicated original survives reload sanitize");

    // PR3 EXP-H3: stale page ids remap strokes, ink not orphaned.
    {
        var stalePages = new List<PageEntry?>
        {
            new PageEntry { Id = "stale-guid-1", OriginalIndex = 0, WidthPt = 595, HeightPt = 842 },
            new PageEntry { Id = "stale-guid-2", OriginalIndex = 1, WidthPt = 595, HeightPt = 842 },
        };
        var staleInk = new List<Stroke>
        {
            new Stroke { PageId = "stale-guid-1", Page = 0, Points = { new InkPoint(1, 1, 0.5) } },
            new Stroke { PageId = "stale-guid-2", Page = 1, Points = { new InkPoint(2, 2, 0.5) } },
        };
        var fixedPages = PageSequence.Sanitize(stalePages,
            new List<(double, double)> { (595, 842), (595, 842) }, staleInk);
        Check(fixedPages[0].Id == "orig:0" && staleInk[0].PageId == "orig:0"
              && staleInk[1].PageId == "orig:1",
              "PR3 EXP-H3 sanitize remaps strokes");
        var exportPlan = PageSequence.BuildExportPlan(fixedPages, staleInk);
        Check(exportPlan[0].Strokes.Count == 1 && exportPlan[1].Strokes.Count == 1,
              "PR3 EXP-H3 remapped ink in export plan");
    }

    // Export selected: subset only, sequence order, no leaked ink.
    var (expPages, expStrokes) = ThumbnailMultiSelectModule.ExportSubset(
        pages, strokes, new[] { 4, 1 });
    Check(expPages.Select(p => p.Id)
              .SequenceEqual(new[] { pages[1].Id, pages[4].Id })
          && expStrokes.Count == 2
          && expStrokes.All(st => st.PageId == pages[1].Id
                               || st.PageId == pages[4].Id),
          "export-selected: only checked pages and their ink, in order");

    // Exact checked rule (board bug 2026-12-24): mixed PDF+blank,
    // select 2 / 3 / all, only checked blanks recolour, PDF own
    // colour never changes, unselected blanks untouched.
    {
        var mix = new List<PageEntry>
        {
            PageEntry.Original(0, 595, 842),
            PageEntry.Blank(595, 842, "#FFFFFFFF"),
            PageEntry.Blank(595, 842, "#FFFFFFFF"),
            PageEntry.Original(1, 595, 842),
            PageEntry.Blank(595, 842, "#FFFFFFFF"),
            PageEntry.Blank(595, 842, "#FFFFFFFF"),
        };
        // Select 2 blanks: exactly those two change.
        var two = ThumbnailMultiSelectModule.TargetIds(
            mix, new HashSet<string> { mix[1].Id, mix[4].Id }, 0);
        var planTwo = ThumbnailMultiSelectModule.PlanColourByIds(
            mix, two, "#FF00AA00");
        ThumbnailMultiSelectModule.ApplyColour(planTwo);
        Check(mix[1].FillColor == "#FF00AA00"
              && mix[4].FillColor == "#FF00AA00"
              && mix[2].FillColor == "#FFFFFFFF"
              && mix[5].FillColor == "#FFFFFFFF"
              && mix[0].FillColor == null && mix[3].FillColor == null
              && planTwo.SkippedNonBlank == 0,
              "exact-colour: select 2 blanks, only those 2 recolour");
        // Select 3 mixed (PDF + 2 blanks): blanks change, PDF skipped.
        var three = ThumbnailMultiSelectModule.TargetIds(
            mix, new HashSet<string> { mix[0].Id, mix[2].Id, mix[5].Id }, 1);
        var planThree = ThumbnailMultiSelectModule.PlanColourByIds(
            mix, three, "#FF0000AA");
        ThumbnailMultiSelectModule.ApplyColour(planThree);
        Check(mix[2].FillColor == "#FF0000AA"
              && mix[5].FillColor == "#FF0000AA"
              && mix[0].FillColor == null
              && planThree.SkippedNonBlank == 1
              && planThree.SkippedIds!.SequenceEqual(new[] { mix[0].Id })
              && mix[1].FillColor == "#FF00AA00",
              "exact-colour: select 3 mixed, PDF skipped, blanks exact");
        // All select: every blank changes, every PDF untouched.
        var all = ThumbnailMultiSelectModule.TargetIds(
            mix, new HashSet<string>(mix.Select(p => p.Id)), 0);
        var planAll = ThumbnailMultiSelectModule.PlanColourByIds(
            mix, all, "#FFAA0000");
        ThumbnailMultiSelectModule.ApplyColour(planAll);
        Check(mix.Where(p => p.IsBlank)
                 .All(p => p.FillColor == "#FFAA0000")
              && mix.Where(p => !p.IsBlank).All(p => p.FillColor == null)
              && planAll.SkippedNonBlank == 2,
              "exact-colour: All recolours all blanks, no PDF page");
        // Snapshot ids survive reorder: apply hits the same pages
        // wherever they moved, never the pages now at old indices.
        var snap = new List<string> { mix[1].Id, mix[2].Id };
        (mix[1], mix[5]) = (mix[5], mix[1]);
        var planSnap = ThumbnailMultiSelectModule.PlanColourByIds(
            mix, snap, "#FF123456");
        Check(planSnap.Changes.Select(c => c.Entry.Id)
                  .OrderBy(x => x).SequenceEqual(snap.OrderBy(x => x)),
              "exact-colour: snapshot ids follow pages across reorder");
        // Stale ids from another document never resolve here:
        // orig:9 does not exist, a foreign blank guid neither.
        var stale = new HashSet<string>
            { "orig:9", "blank:" + Guid.NewGuid().ToString("N") };
        Check(ThumbnailMultiSelectModule.PruneCheckedIds(mix, stale) == 2
              && stale.Count == 0
              && ThumbnailMultiSelectModule.TargetIds(mix, stale, 3)
                     .SequenceEqual(new[] { mix[3].Id }),
              "exact-colour: stale foreign checks pruned, fallback only");
        // Delete exact checked together + undo data (ops restore).
        var delIds = new List<string> { mix[0].Id, mix[2].Id, mix[4].Id };
        var delIdx = ThumbnailMultiSelectModule
            .DeleteIndicesByIds(mix, delIds);
        var validated = PageSequence.ValidateMultiDelete(delIdx, mix.Count);
        Check(validated != null && validated.Count == 3
              && validated.Select(i => mix[i].Id)
                     .OrderBy(x => x).SequenceEqual(delIds.OrderBy(x => x)),
              "exact-delete: checked 3 delete exactly those 3");
        var remaining = mix.Where((_, i) => !delIdx.Contains(i)).ToList();
        Check(remaining.Count == 3
              && remaining.All(p => !delIds.Contains(p.Id)),
              "exact-delete: survivors are exactly the unchecked pages");
        Check(PageSequence.ValidateMultiDelete(
                  Enumerable.Range(0, mix.Count), mix.Count) == null,
              "exact-delete: all-pages delete still keeps one page");
    }

    // Artefact diagnostics for the new multi actions.
    var multiCounters = new ToolArtefactCounters();
    multiCounters.Bump(ToolArtefact.MultiPageColourApplied);
    multiCounters.Bump(ToolArtefact.MultiPageDuplicated);
    multiCounters.Bump(ToolArtefact.SelectedPagesExported);
    Check(multiCounters.Describe().Contains("MultiPageColourApplied=1")
          && multiCounters.Describe().Contains("SelectedPagesExported=1"),
          "diagnostics: multi-colour/duplicate/export artefacts logged");
}

// ----- Pen smoothness + eraser fastness regression guards -----
{
    // Sparse fast samples still become a dense smooth live curve
    // with exact endpoints and no step a board could show as facets.
    var raw = Enumerable.Range(0, 12)
        .Select(i => new InkPoint(i * 28.0, Math.Sin(i * 0.7) * 22, 0.55))
        .ToList();
    var live = InkSmoothing.SmoothLive(raw);
    double maxStep = 0;
    for (int i = 1; i < live.Count; i++)
        maxStep = Math.Max(maxStep, Math.Sqrt(
            Math.Pow(live[i].X - live[i - 1].X, 2) +
            Math.Pow(live[i].Y - live[i - 1].Y, 2)));
    Check(live.Count > raw.Count * 4 && maxStep <= 2.0
          && live[0].X == raw[0].X
          && Math.Abs(live[^1].X - raw[^1].X) < 0.01,
          "pen smoothness: sparse fast stroke densified, endpoints exact");
    var committed = InkSmoothing.Smooth(raw);
    Check(committed.Count >= raw.Count
          && committed.All(pt => double.IsFinite(pt.X)
                              && double.IsFinite(pt.Y)),
          "pen smoothness: committed stroke finite, never thinned away");
    // Trial thinning: dense raw stroke stores far fewer points.
    var denseRaw = Enumerable.Range(0, 400)
        .Select(i => new InkPoint(i * 0.5, Math.Sin(i * 0.05) * 6, 0.55))
        .ToList();
    var denseStored = InkSmoothing.Smooth(denseRaw);
    Check(denseStored.Count < denseRaw.Count / 2
          && denseStored[0].X == denseRaw[0].X
          && Math.Abs(denseStored[^1].X - denseRaw[^1].X) < 0.01,
          "trial thinning: stored points halved+, endpoints exact");
    // Trial erase coalesce: long straight fast swipe queues few.
    var eq = new EraseWorkQueue();
    for (int i = 0; i < 40; i++)
        eq.EnqueueSegment(i * 56, 100, (i + 1) * 56, 100,
                          radius: 20, partial: true);
    int eqBefore = eq.Count;
    eq.CoalesceBacklog();
    Check(eqBefore <= 24 && eq.Count <= 8,
          "trial erase queue: backlog coalesced, no 54-deep queue");
    Check(EraseWorkQueue.FrameBudgetMs <= 5
          && EraseBudgetPolicy.BudgetMs(500, true, 16.7) <= 5
          && EraseBudgetPolicy.BudgetMs(500, true, 33) <= 5,
          "eraser fastness: UI slice budget capped at 5ms even in backlog");
    var palm = new EraserToolModule();
    Check(EraserToolModule.PalmRadius(1000)
              == EraserToolModule.PalmMaxRadiusDip
          && EraserToolModule.PalmMaxRadiusDip <= 96
          && !palm.ThumbEnabled && palm.PalmEnabled,
          "eraser: palm cap kept, thumb off by default");
    var pen = new PenToolModule();
    Check(!PenToolModule.GrabsTableLine(ToolKind.Pen)
          && !PenToolModule.GrabsShapeEdit(ToolKind.Pen)
          && PenToolModule.IsInkTool(ToolKind.Highlighter),
          "pen: writes over table/shape, never grabs");
}


// ----- Fullscreen atomic transition (black/split frame fix) -----
{
    var enter = FullscreenTransitionModule.Plan(FullscreenDirection.Enter);
    var exit = FullscreenTransitionModule.Plan(FullscreenDirection.Exit);
    Check(enter[0] == "suppress-redraw" && exit[0] == "suppress-redraw"
          && enter.Count(x => x == "bounds-commit-once") == 1
          && exit.Count(x => x == "bounds-commit-once") == 1,
          "fullscreen: redraw suppressed first, one bounds commit");
    Check(enter.ToList().IndexOf("final-layout-once")
              < enter.ToList().IndexOf("present-once")
          && enter[^1] == "defer-gestures"
          && exit[^1] == "defer-gestures",
          "fullscreen: final layout before present, gestures deferred");
    Check(FullscreenTransitionModule.SuppressIntermediateLayout(true)
          && !FullscreenTransitionModule.SuppressIntermediateLayout(false),
          "fullscreen: intermediate responsive relayout suppressed");
    // 150% DPI monitor rect maps edge-exact, no black seam.
    var phys = FullscreenTransitionModule.PhysicalBounds(
        0, 0, 1280, 720, 1.5, 1.5);
    Check(phys == (0, 0, 1920, 1080),
          "fullscreen: physical bounds edge-exact at 150% DPI");
    var offset = FullscreenTransitionModule.PhysicalBounds(
        -1280, 0, 1280, 720, 1.5, 1.5);
    Check(offset.X == -1920 && offset.Width == 1920,
          "fullscreen: secondary monitor bounds exact");
    var tracker = new FullscreenTransitionTracker();
    tracker.NoteBoundsCommit(); tracker.NoteSize(); tracker.NoteLocation();
    Check(tracker.IntermediateEvents == 0
          && tracker.Describe(12.3).Contains("boundsCommits=1"),
          "fullscreen diagnostics: clean transition, no intermediate");
    var dirty = new FullscreenTransitionTracker();
    dirty.NoteSize(); dirty.NoteSize(); dirty.NoteLocation();
    dirty.NoteBoundsCommit(); dirty.NoteSize();
    Check(dirty.IntermediateEvents == 2,
          "fullscreen diagnostics: intermediate events counted");
    var fsCounters = new ToolArtefactCounters();
    fsCounters.Bump(ToolArtefact.FullscreenEntered);
    fsCounters.Bump(ToolArtefact.FullscreenExited);
    Check(fsCounters.Describe().Contains("FullscreenEntered=1"),
          "diagnostics: fullscreen enter/exit artefacts logged");
    // Lock defaults untouched by the transition work.
    Check(MoveLockLogic.EnterFullscreen(MoveLock.Free, 595, 842).Mode
              == MoveLock.VerticalOnly
          && MoveLockLogic.EnterFullscreen(MoveLock.Free, 842, 595).Mode
              == MoveLock.Locked,
          "fullscreen: portrait vertical / landscape lock defaults kept");
}


// ----- Flip / bubble side + grip -----
{
    var left = ChromeLogic.BubbleSidePosition(false, 56, 56, 1920, 1080);
    var right = ChromeLogic.BubbleSidePosition(true, 56, 56, 1920, 1080);
    Check(left.X == 16 && right.X == 1920 - 56 - 16
          && left.Y == right.Y,
          "bubble side: normal left, flipped right, same height");
    var keptY = ChromeLogic.BubbleSidePosition(
        true, 56, 56, 1920, 1080, rememberedY: 300);
    Check(keptY.X == 1920 - 56 - 16 && keptY.Y == 300,
          "bubble side: flip side wins, dragged height kept");
    Check(ChromeLogic.CornerPosition(56, 56, 1920, 1080) == left,
          "bubble side: default corner still bottom-left");
    var flipCounters = new ToolArtefactCounters();
    flipCounters.Bump(ToolArtefact.ToolbarFlipped);
    flipCounters.Bump(ToolArtefact.ToolbarBubbleCollapsed);
    flipCounters.Bump(ToolArtefact.ToolbarBubbleExpanded);
    Check(flipCounters.Describe().Contains("ToolbarBubbleCollapsed=1"),
          "diagnostics: flip/bubble artefacts logged");
}


// ----- Screen toolbar style/title fixed -----
{
    var screenCounters = new ToolArtefactCounters();
    screenCounters.Bump(ToolArtefact.ScreenToolbarShown);
    screenCounters.Bump(ToolArtefact.ScreenTitleBarFixed);
    Check(screenCounters.Describe().Contains("ScreenTitleBarFixed=1"),
          "diagnostics: screen toolbar/title artefacts logged");
    // No lift: margin Y is exactly centre minus button centre.
    var (sx, sy) = ChromeLogic.ToolbarMarginForButtonCentre(
        960, 1040, 300, 28, 900, 56, 1920, 1080);
    Check(sx + 300 == 960 && sy + 28 == 1040,
          "screen toolbar: exact centre, no vertical lift/shift");
}


// ----- Shape/pen/highlighter thickness live preview -----
{
    var shape = new Stroke { Kind = ShapeKind.Line, Width = 2,
        Color = "#FF000000" };
    var table = new Stroke { Kind = ShapeKind.Table, Width = 2,
        Color = "#FF000000" };
    var gesture = new ShapeToolModule().ThicknessGesture;
    gesture.Begin(new[] { shape, table });
    var c1 = gesture.Preview(4.5);
    Check(c1.Count == 2 && shape.Width == 4.5 && table.Width == 4.5,
          "shape thickness: first slider move previews live");
    gesture.Preview(7.25);
    Check(shape.Width == 7.25,
          "shape thickness: every move exact, not release-only");
    gesture.Preview(8);
    var changes = gesture.Commit();
    Check(changes.Count == 2 && changes[0].WidthBefore == 2
          && changes[0].WidthAfter == 8 && !gesture.Active,
          "shape thickness: one undo gesture, before start after exact final");
    // Drag back to start commits nothing.
    var g2 = new ThicknessPreviewGesture();
    g2.Begin(new[] { shape });
    g2.Preview(3); g2.Preview(8);
    Check(g2.Commit().Count == 0,
          "thickness: drag back to start = no undo entry");
    // Colour rides the same gesture, live + one commit.
    var g3 = new PenToolModule().ColourGesture;
    g3.Begin(new[] { shape });
    g3.Preview(null, "#FF00FF00");
    Check(shape.Color == "#FF00FF00",
          "colour: brightness move previews live");
    var colourChanges = g3.Commit();
    Check(colourChanges.Count == 1
          && colourChanges[0].ColorBefore == "#FF000000"
          && colourChanges[0].ColorAfter == "#FF00FF00",
          "colour: one undo gesture with exact final colour");
    // Pen/highlighter gestures are separate instances.
    var penModule = new PenToolModule();
    Check(!ReferenceEquals(penModule.PenThicknessGesture,
              penModule.HighlighterThicknessGesture)
          && !ReferenceEquals(penModule.PenThicknessGesture,
              new ShapeToolModule().ThicknessGesture),
          "thickness: pen/highlighter/shape gestures isolated");
    var thickCounters = new ToolArtefactCounters();
    thickCounters.Bump(ToolArtefact.ThicknessPreviewSample);
    thickCounters.Bump(ToolArtefact.ThicknessPreviewSample);
    thickCounters.Bump(ToolArtefact.ThicknessPreviewCommit);
    Check(thickCounters.Describe().Contains("ThicknessPreviewSample=2")
          && thickCounters.Describe().Contains("ThicknessPreviewCommit=1"),
          "diagnostics: thickness preview samples/commits logged");
    // Sticky geometry + shape live rules untouched.
    Check(ShapeToolModule.PreviewMayFeed(true, GeoToolKind.None)
          && !ShapeToolModule.PreviewMayFeed(true, GeoToolKind.Compass),
          "thickness round: shape live / sticky geometry rules kept");
}


// ----- Selected table row/column +/- -----
{
    var table = new Stroke { Kind = ShapeKind.Table,
        TableRows = 3, TableCols = 3,
        Points = { new InkPoint(0,0), new InkPoint(300,0),
                   new InkPoint(300,300), new InkPoint(0,300) } };
    table.TableColPositions = new() { 0, 0.2, 0.7, 1 };
    table.TableRowPositions = new() { 0, 0.5, 0.75, 1 };
    Check(TableEditModule.ResizeAxis(table, rows: false, +1)
          && table.TableCols == 4
          && table.TableColPositions.Zip(
              new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
              .All(p => Math.Abs(p.First - p.Second) < 1e-9)
          && table.TableRowPositions.SequenceEqual(
              new[] { 0.0, 0.5, 0.75, 1.0 }),
          "table col +: cells re-align evenly, other axis custom kept");
    Check(TableEditModule.ResizeAxis(table, rows: false, -1)
          && table.TableCols == 3
          && table.TableColPositions.Zip(
              new[] { 0.0, 1.0 / 3, 2.0 / 3, 1.0 })
              .All(p => Math.Abs(p.First - p.Second) < 1e-9),
          "table col -: cells re-align evenly, no squeezed cell");
    Check(TableEditModule.ResizeAxis(table, rows: true, +1)
          && table.TableRows == 4
          && table.TableRowPositions.Zip(
              new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
              .All(p => Math.Abs(p.First - p.Second) < 1e-9)
          && table.Points[0].X == 0 && table.Points[2].X == 300,
          "table row +: rows equal across same box, box kept");
    // Repeated plus: every step stays perfectly even.
    var even = new Stroke { Kind = ShapeKind.Table,
        TableRows = 5, TableCols = 10,
        Points = { new InkPoint(0,0), new InkPoint(900,0),
                   new InkPoint(900,500), new InkPoint(0,500) } };
    ShapeGeometry.EnsureTableLinePositions(even);
    TableEditModule.ResizeAxis(even, rows: false, +1);
    TableEditModule.ResizeAxis(even, rows: true, +1);
    Check(even.TableCols == 11 && even.TableRows == 6
          && even.TableColPositions.Zip(
              Enumerable.Range(0, 12).Select(i => i / 11.0))
              .All(p => Math.Abs(p.First - p.Second) < 1e-9)
          && even.TableRowPositions.Zip(
              Enumerable.Range(0, 7).Select(i => i / 6.0))
              .All(p => Math.Abs(p.First - p.Second) < 1e-9),
          "table +/+: repeated adds stay evenly aligned");
    var one = new Stroke { Kind = ShapeKind.Table,
        TableRows = 1, TableCols = 50 };
    Check(!TableEditModule.ResizeAxis(one, rows: true, -1)
          && one.TableRows == 1
          && !TableEditModule.ResizeAxis(one, rows: false, +1)
          && one.TableCols == 50,
          "table +/-: limits 1..50 enforced");
    var notTable = new Stroke { Kind = ShapeKind.Line };
    Check(!TableEditModule.ResizeAxis(notTable, rows: true, +1),
          "table +/-: non-table never resized");
    var tableCounters = new ToolArtefactCounters();
    tableCounters.Bump(ToolArtefact.TableRowAdded);
    tableCounters.Bump(ToolArtefact.TableColumnRemoved);
    Check(tableCounters.Describe().Contains("TableRowAdded=1")
          && tableCounters.Describe().Contains("TableColumnRemoved=1"),
          "diagnostics: table row/col add/remove artefacts");
    Check(!ShapeToolModule.TableLineGrabbedBy(ToolKind.Pen)
          && ShapeToolModule.TableLineGrabbedBy(ToolKind.Pointer),
          "table +/- round: pen writes over, Pointer slides line");
}


// ----- Table creation, area-first -----
{
    var area = TableCreateModule.Normalize(300, 250, 100, 80);
    Check(area.X == 100 && area.Y == 80
          && area.Width == 200 && area.Height == 170,
          "table area: drag any direction, exact position/size");
    Check(TableCreateModule.IsUsable(area)
          && !TableCreateModule.IsUsable(
              TableCreateModule.Normalize(10, 10, 12, 90))
          && !TableCreateModule.IsUsable(
              TableCreateModule.Normalize(10, 10, 10, 10)),
          "table area: tap/hairline creates nothing");
    var pending = new Stroke { Kind = ShapeKind.Table,
        TableRows = 3, TableCols = 3,
        TableRowPositions = new() { 0, 0.9, 1 },
        Points = { new InkPoint(300,250), new InkPoint(100,250),
                   new InkPoint(100,80), new InkPoint(300,80) } };
    var placed = TableCreateModule.ApplyCounts(pending, 4, 5);
    Check(placed == area && pending.TableRows == 4
          && pending.TableCols == 5
          && pending.Points[0].X == 100 && pending.Points[0].Y == 80
          && pending.Points[2].X == 300 && pending.Points[2].Y == 250
          && pending.TableRowPositions.Count == 0
          && pending.TableColPositions.Count == 0,
          "table release: exact dragged area, last rows/cols, equal spacing");
    Check(TableCreateModule.CreatesImmediatelyOnRelease
          && !TableCreateModule.HasRowsColumnsPopup,
          "table release: immediate create, no rows/columns popup");
    var createCounters = new ToolArtefactCounters();
    createCounters.Bump(ToolArtefact.TableAreaChosen);
    createCounters.Bump(ToolArtefact.TableCreateConfirmed);
    createCounters.Bump(ToolArtefact.TableCreateCancelled);
    Check(createCounters.Describe().Contains("TableAreaChosen=1")
          && createCounters.Describe().Contains("TableCreateConfirmed=1")
          && createCounters.Describe().Contains("TableCreateCancelled=1"),
          "diagnostics: table area/immediate/too-small artefacts");
    // Existing table rules untouched by creation flow.
    Check(TableEditModule.ResizeAxis(pending, rows: true, +1)
          && pending.TableRows == 5
          && !ShapeToolModule.TableLineGrabbedBy(ToolKind.Pen)
          && ShapeToolModule.TableLineGrabbedBy(ToolKind.Pointer),
          "table area round: +/- kept, pen writes, Pointer slides");
}


// ----- Shapes panel / table corner / selection bar / flip /
// clipboard: each feature its own module, tested separately,
// then the cross-tool matrix that must not regress. -----
{
    // ShapesPanelModule alone.
    var tablePick = ShapesPanelModule.Pick(ShapeKind.Table);
    Check(tablePick.ClosePanel && !tablePick.KeepPopover,
          "shapes panel: Table click closes panel at once");
    var rectPick = ShapesPanelModule.Pick(ShapeKind.Rectangle);
    Check(!rectPick.ClosePanel && rectPick.KeepPopover,
          "shapes panel: other shapes keep panel for colour/thickness");
    Check(!ShapesPanelModule.ShowInlineTableOption(ShapeKind.Table),
          "shapes panel: no redundant inline table option");

    // TableCornerControlsModule alone: compact, no count, corner.
    Check(TableCornerControlsModule.ButtonSize == 32
          && TableCornerControlsModule.ColumnBarWidth == 64
          && TableCornerControlsModule.RowBarHeight == 64
          && !TableCornerControlsModule.HasBackingPlate,
          "table corner: icon-only 32px signs, no plate, no count");
    Check(TableCornerControlsModule.IconKeyFor(+1) == "Plus"
          && TableCornerControlsModule.IconKeyFor(-1) == "Minus"
          && TableCornerControlsModule.IconFactory
              == "MakeGlossyToolIcon:Plus/Minus",
          "table corner: filled glossy 3D plus/minus, selection-bar family");
    var corner = TableCornerControlsModule.Place(
        200, 200, 900, 600, 1920, 1080);
    Check(corner.ColumnX == 200 && corner.ColumnY == 200 - 32 - 4
          && corner.RowX == 200 - 32 - 4 && corner.RowY == 200,
          "table corner: column above top-left, row left of same corner");
    var edge = TableCornerControlsModule.Place(
        0, 0, 700, 500, 1280, 720);
    Check(edge.ColumnX >= 4 && edge.ColumnY >= 4
          && edge.RowX >= 4 && edge.RowY >= 4
          && edge.ColumnX + 64 <= 1276 && edge.RowY + 64 <= 716,
          "table corner: stage-edge table clamps inside");
    var scaled = TableCornerControlsModule.Place(
        200, 200, 900, 600, 1920, 1080, scale: 0.667);
    Check(Math.Abs(scaled.ColumnY - (200 - 32 * 0.667 - 4 * 0.667)) < 0.01,
          "table corner: placement follows UiScale");

    // Selection bar: select/double-tap existing non-stamp shape.
    var barShape = new Stroke { Kind = ShapeKind.Rectangle,
        Points = { new InkPoint(100,100), new InkPoint(300,200) } };
    var bar = SelectionBarModule.For(
        SelectionBarModule.IsEligible(new[]{barShape}, ToolKind.Shapes), true);
    Check(bar.Copy && bar.Duplicate && bar.Delete && bar.Count == 3
          && SelectionBarModule.ButtonSize == 32
          && !SelectionBarModule.PastePopupBesideCopyAfterCopy
          && SelectionBarModule.PasteInSelectionBar
          && !SelectionBarModule.HasPasteOnlyBar,
          "selection bar: copy+duplicate+delete small buttons");
    Check(SelectionBarModule.AfterCopy
              == SelectionBarModule.CopyPasteSlot.Paste
          && SelectionBarModule.AfterPaste(
              SelectionBarModule.CopyPasteSlot.Paste)
              == SelectionBarModule.CopyPasteSlot.Paste
          && SelectionBarModule.Reset
              == SelectionBarModule.CopyPasteSlot.Copy
          && SelectionBarModule.IconKeyFor(
              SelectionBarModule.CopyPasteSlot.Copy) == "Copy"
          && SelectionBarModule.IconKeyFor(
              SelectionBarModule.CopyPasteSlot.Paste) == "Paste",
          "copy/paste slot: copy->paste same slot, repeat stays, reset copy");
    Check(SelectionBarModule.For(true, false).Count == 0
          && SelectionBarModule.For(false, true).Count == 0,
          "selection bar: create/no selection = hidden");
    Check(SelectionBarModule.IsEligible(
              new[]{new Stroke{Kind=ShapeKind.Freehand}}, ToolKind.Select)
          && SelectionBarModule.IsEligible(new[]{barShape}, ToolKind.Pen)
          && SelectionBarModule.IsEligible(
              new[]{new Stroke{Kind=ShapeKind.Text, Text="hello"}}, ToolKind.Select),
          "selection bar: pen ink, shape and text copy eligible");
    Check(!SelectionBarModule.IsEligible(
              new[]{new Stroke{Kind=ShapeKind.Stamp}}, ToolKind.Shapes)
          && !SelectionBarModule.IsEligible(new[]{barShape}, ToolKind.Stamp)
          && SelectionBarModule.SuppressionReason(
              new[]{barShape}, ToolKind.Stamp) == "stamp",
          "selection bar: stamp suppressed placement and double-tap");
    var tap = new SelectionDoubleTapModule();
    Check(!tap.Register(barShape, 1000, 150, 150)
          && !tap.Register(barShape, 1030, 151, 150)
          && tap.Register(barShape, 1300, 155, 152),
          "double-tap: twin flavour ignored, second genuine tap arms");
    Check(!tap.Register(barShape, 2000, 150, 150)
          && !tap.Register(barShape, 2700, 150, 150),
          "double-tap: slow taps do not arm");
    Check(!SelectionBarModule.ShouldArm(ToolKind.Pointer, true, false)
          && SelectionBarModule.ShouldArm(ToolKind.Pointer, true, true)
          && !SelectionBarModule.ShouldArm(ToolKind.Shapes, true, false)
          && SelectionBarModule.ShouldArm(ToolKind.Shapes, true, true)
          && SelectionBarModule.ShouldArm(ToolKind.Select, true, false)
          && SelectionBarModule.ShouldArm(ToolKind.Lasso, true, false)
          && !SelectionBarModule.ShouldArm(ToolKind.Select, false, true),
          "selection bar: hidden single-tap, double-tap shows, selection tool immediate");

    // Adjacent flip exact touching alignment, original untouched.
    var arrow = new Stroke { Kind = ShapeKind.Arrow,
        Points = { new InkPoint(100, 100), new InkPoint(300, 200) } };
    var rightCopy = SelectionFlipModule.CreateAdjacent(
        new[]{arrow}, FlipDirection.Right);
    var rb = SelectionFlipModule.BoundsOf(rightCopy);
    Check(arrow.Points[0].X == 100 && arrow.Points[1].X == 300
          && rb.MinX == 300 && rb.MaxX == 500
          && rb.MinY == 100 && rb.MaxY == 200
          && rightCopy[0].Points[0].X == 500
          && rightCopy[0].Points[1].X == 300,
          "flip Right: mirrored copy right touching, same y alignment");
    var belowCopy = SelectionFlipModule.CreateAdjacent(
        new[]{arrow}, FlipDirection.Down);
    var bb = SelectionFlipModule.BoundsOf(belowCopy);
    Check(bb.MinX == 100 && bb.MaxX == 300
          && bb.MinY == 200 && bb.MaxY == 300
          && belowCopy[0].Points[0].Y == 300
          && belowCopy[0].Points[1].Y == 200,
          "flip Down: mirrored copy below touching, same x alignment");
    var leftCopy = SelectionFlipModule.CreateAdjacent(
        new[]{arrow}, FlipDirection.Left);
    var lb2 = SelectionFlipModule.BoundsOf(leftCopy);
    Check(lb2.MinX == -100 && lb2.MaxX == 100
          && lb2.MinY == 100 && lb2.MaxY == 200
          && leftCopy[0].Points[0].X == 100
          && leftCopy[0].Points[1].X == -100
          && arrow.Points[0].X == 100,
          "flip Left: mirrored copy left touching, same y alignment");
    var upCopy = SelectionFlipModule.CreateAdjacent(
        new[]{arrow}, FlipDirection.Up);
    var ub = SelectionFlipModule.BoundsOf(upCopy);
    Check(ub.MinX == 100 && ub.MaxX == 300
          && ub.MinY == 0 && ub.MaxY == 100
          && upCopy[0].Points[0].Y == 100
          && upCopy[0].Points[1].Y == 0,
          "flip Up: mirrored copy above touching, same x alignment");
    foreach (var kind in Enum.GetValues<ShapeKind>())
    {
        if (kind is ShapeKind.Freehand or ShapeKind.Stamp) continue;
        foreach (var dir in Enum.GetValues<FlipDirection>())
        {
            var orig = new Stroke { Kind = kind,
                TableRows=2, TableCols=2,
                TableRowPositions=new(){0,0.2,1},
                TableColPositions=new(){0,0.25,1},
                Points= kind == ShapeKind.Circle
                    ? new(){new InkPoint(200,150),new InkPoint(300,150)}
                    : new(){new InkPoint(100,100),new InkPoint(300,100),
                        new InkPoint(300,200),new InkPoint(100,200)}};
            var copies = SelectionFlipModule.CreateAdjacent(new[]{orig}, dir);
            var cb = SelectionFlipModule.BoundsOf(copies);
            var origB = SelectionFlipModule.BoundsOf(new[]{orig});
            bool sameW = cb.MaxX - cb.MinX == origB.MaxX - origB.MinX;
            bool sameH = cb.MaxY - cb.MinY == origB.MaxY - origB.MinY;
            bool touching = dir switch
            {
                FlipDirection.Left => cb.MaxX == origB.MinX && sameW
                    && cb.MinY == origB.MinY && cb.MaxY == origB.MaxY,
                FlipDirection.Right => cb.MinX == origB.MaxX && sameW
                    && cb.MinY == origB.MinY && cb.MaxY == origB.MaxY,
                FlipDirection.Up => cb.MaxY == origB.MinY && sameH
                    && cb.MinX == origB.MinX && cb.MaxX == origB.MaxX,
                _ => cb.MinY == origB.MaxY && sameH
                    && cb.MinX == origB.MinX && cb.MaxX == origB.MaxX,
            };
            bool corners = kind != ShapeKind.Table ||
                (copies[0].Points[0].X == cb.MinX && copies[0].Points[0].Y == cb.MinY
                 && copies[0].Points[2].X == cb.MaxX && copies[0].Points[2].Y == cb.MaxY);
            Check(copies.Count == 1 && touching && corners
                  && orig.Points[0].X == (kind == ShapeKind.Circle ? 200 : 100),
                  $"flip adjacent {dir}: {kind} touching exact, original kept");
        }
    }
    var flipTable = new Stroke { Kind = ShapeKind.Table,
        TableRows=2, TableCols=3,
        TableRowPositions=new(){0,0.4,1},
        TableColPositions=new(){0,0.2,0.7,1},
        Points={new InkPoint(0,0),new InkPoint(300,0),
                new InkPoint(300,200),new InkPoint(0,200)}};
    var tableRight = SelectionFlipModule.CreateAdjacent(
        new[]{flipTable}, FlipDirection.Right)[0];
    Check(tableRight.TableColPositions.Zip(new[]{0.0,0.3,0.8,1.0})
              .All(p=>Math.Abs(p.First-p.Second)<1e-9)
          && tableRight.TableRowPositions.SequenceEqual(new[]{0.0,0.4,1.0})
          && flipTable.TableColPositions.SequenceEqual(new[]{0.0,0.2,0.7,1.0}),
          "flip Right: table col spacing mirrors in copy only");
    var tableBelow = SelectionFlipModule.CreateAdjacent(
        new[]{flipTable}, FlipDirection.Down)[0];
    Check(tableBelow.TableRowPositions.Zip(new[]{0.0,0.6,1.0})
              .All(p=>Math.Abs(p.First-p.Second)<1e-9),
          "flip Down: table row spacing mirrors in copy only");
    Check(SelectionFlipModule.CreateAdjacent(
              Array.Empty<Stroke>(), FlipDirection.Right).Count == 0,
          "flip adjacent: empty selection creates nothing");
    Check(Enum.GetValues<FlipDirection>().All(d =>
              SelectionFlipModule.IconKeyFor(d) == "Flip" + d),
          "flip icons: four filled symbols, dark triangle on destination side");

    // ClipboardModule alone: copy is not duplicate, same-page
    // cascade, other-slide centre, deep clones, clear.
    var clip = new ClipboardModule();
    var src = new Stroke { Kind = ShapeKind.Table,
        TableRows = 2, TableCols = 2,
        Points = { new InkPoint(100,100), new InkPoint(300,100),
                   new InkPoint(300,200), new InkPoint(100,200) } };
    Check(!clip.HasInk && clip.Paste("doc|p1", 960, 540).Count == 0,
          "clipboard: empty paste gives nothing");
    Check(clip.Copy(new[] { src }, "doc|p1") == 1 && clip.HasInk
          && src.Points[0].X == 100,
          "clipboard: copy stores only, original untouched");
    src.Points[0].X = 999; // later edits must not reach clipboard
    var same = clip.Paste("doc|p1", 960, 540);
    Check(same.Count == 1 && same[0].Points[0].X == 118
          && same[0].Points[0].Y == 118 && same[0].Kind == ShapeKind.Table,
          "clipboard: same slide paste cascades beside original");
    var same2 = clip.Paste("doc|p1", 960, 540);
    Check(same2[0].Points[0].X == 136,
          "clipboard: repeated paste cascades further");
    var other = clip.Paste("doc|p2", 960, 540);
    var ob = SelectionFlipModule.BoundsOf(other);
    Check(Math.Abs((ob.MinX + ob.MaxX) / 2 - (480 + 36)) < 0.01
          && Math.Abs((ob.MinY + ob.MaxY) / 2 - (270 + 36)) < 0.01,
          "clipboard: next slide paste centred, repeated pastes cascade");
    // Teacher flow: copy on one page, first paste on another
    // page (Shapes panel) lands exactly centred, size preserved.
    var flow = new ClipboardModule();
    flow.Copy(new[] { new Stroke { Kind = ShapeKind.Rectangle,
        Points = { new InkPoint(100,100), new InkPoint(300,200) } } },
        "doc|p1");
    var landed = flow.Paste("doc|p2", 960, 540);
    var lb = SelectionFlipModule.BoundsOf(landed);
    Check(Math.Abs((lb.MinX + lb.MaxX) / 2 - 480) < 0.01
          && Math.Abs((lb.MinY + lb.MaxY) / 2 - 270) < 0.01
          && lb.MaxX - lb.MinX == 200 && lb.MaxY - lb.MinY == 100,
          "clipboard: copy page1 -> Shapes paste page2 centred, ratio kept");
    Check(SelectionBarModule.ShapesPasteVisible(flow.HasInk)
          && !SelectionBarModule.ShapesPasteVisible(false),
          "shapes paste: button visible exactly when clipboard holds ink");
    // Same-page paste: slight down/right offset, copy visible,
    // exact size/ratio preserved.
    var flow2 = new ClipboardModule();
    flow2.Copy(new[] { new Stroke { Kind = ShapeKind.Rectangle,
        Points = { new InkPoint(100,100), new InkPoint(300,200) } } },
        "doc|p1");
    var offsetPaste = flow2.Paste("doc|p1", 960, 540);
    var pb = SelectionFlipModule.BoundsOf(offsetPaste);
    Check(pb.MinX == 118 && pb.MinY == 118
          && pb.MaxX - pb.MinX == 200 && pb.MaxY - pb.MinY == 100,
          "clipboard: same page paste offset down/right, size exact");
    var otherTab = clip.Paste("other-doc|p1", 595, 842);
    var tb = SelectionFlipModule.BoundsOf(otherTab);
    Check(tb.MinX >= 0 && tb.MaxX <= 595 && tb.MinY >= 0
          && tb.MaxY <= 842,
          "clipboard: other tab paste clamped inside its page");
    clip.Clear();
    Check(!clip.HasInk && clip.Paste("doc|p1", 960, 540).Count == 0,
          "clipboard: clear empties, paste hidden again");

    // Diagnostics artefacts for the whole round.
    var selCounters = new ToolArtefactCounters();
    selCounters.Bump(ToolArtefact.ShapesPanelClosedForTable);
    selCounters.Bump(ToolArtefact.SelectionCopied);
    selCounters.Bump(ToolArtefact.SelectionPasted);
    selCounters.Bump(ToolArtefact.SelectionFlipAdjacentCreated);
    selCounters.Bump(ToolArtefact.SelectionBarShown);
    selCounters.Bump(ToolArtefact.SelectionBarSuppressed);
    selCounters.Bump(ToolArtefact.ClipboardCleared);
    selCounters.Bump(ToolArtefact.BubbleControlTapped);
    Check(selCounters.Describe().Contains("ShapesPanelClosedForTable=1")
          && selCounters.Describe().Contains("SelectionCopied=1")
          && selCounters.Describe().Contains("SelectionPasted=1")
          && selCounters.Describe().Contains("SelectionFlipAdjacentCreated=1")
          && selCounters.Describe().Contains("SelectionBarShown=1")
          && selCounters.Describe().Contains("SelectionBarSuppressed=1")
          && selCounters.Describe().Contains("ClipboardCleared=1")
          && selCounters.Describe().Contains("BubbleControlTapped=1"),
          "diagnostics: panel close/copy/paste/flip/clear logged");

    // BubbleControlModule alone: no dots, round bubble, tap rule.
    Check(!BubbleControlModule.ShowsSixDots
          && BubbleControlModule.Glyph == "screen-bubble-icon"
          && BubbleControlModule.IconFactory == "MakeGlossyToolIcon:Bubble"
          && BubbleControlModule.ControlSize == 36
          && !BubbleControlModule.HasBackingPlate
          && BubbleControlModule.SideBubbleSize == 56,
          "bubble: exact Screen bubble icon only, no dots, no backing shape");
    Check(BubbleControlModule.TapCollapses(2, 2)
          && !BubbleControlModule.TapCollapses(60, 0),
          "bubble: tap collapses, drag does not");

    // Cross-tool matrix: pen/pointer/table-line/sticky/shape-live/
    // thickness rules untouched by this round.
    Check(!ShapeToolModule.TableLineGrabbedBy(ToolKind.Pen)
          && ShapeToolModule.TableLineGrabbedBy(ToolKind.Pointer)
          && ShapeToolModule.PreviewMayFeed(true, GeoToolKind.None)
          && !ShapeToolModule.PreviewMayFeed(true, GeoToolKind.Compass)
          && !ShapeToolModule.PreviewMayFeed(true, GeoToolKind.Divider),
          "matrix: pen writes over table, Pointer slides, shape live, sticky geometry");
    var thickShape = new Stroke { Kind = ShapeKind.Line, Width = 2 };
    var thickGesture = new ShapeToolModule().ThicknessGesture;
    thickGesture.Begin(new[] { thickShape });
    thickGesture.Preview(6);
    Check(thickShape.Width == 6
          && thickGesture.Commit()[0].WidthAfter == 6,
          "matrix: shape thickness still live, one undo gesture");
    Check(TableEditModule.ResizeAxis(flipTable, rows: false, +1)
          && flipTable.TableCols == 4
          && flipTable.TableColPositions.Zip(
              new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
              .All(p => Math.Abs(p.First - p.Second) < 1e-9),
          "matrix: flipped table +/- re-aligns evenly");
    // Exact picker icons: toolbar key IS the picker key/factory,
    // never a similar-meaning redraw (teacher 2026-12-24 07:01).
    Check(ToolbarIconModule.PenIcon(PenType.Pencil) == "PenVisual:Pencil"
          && ToolbarIconModule.PenIcon(PenType.Fountain) == "PenVisual:Fountain"
          && ToolbarIconModule.PenIcon(PenType.Brush) == "PenVisual:Brush"
          && ToolbarIconModule.PenIcon(PenType.Marker) == "PenVisual:Marker"
          && ToolbarIconModule.PenSlotIcon(ToolKind.Stamp, PenType.Pencil) == "StampIcon",
          "exact icon: pen tray visual / stamp icon verbatim in toolbar");
    Check(ToolbarIconModule.EraserIcon(EraserMode.Partial) == "IconEraserPartial"
          && ToolbarIconModule.EraserIcon(EraserMode.Stroke) == "IconEraserStroke"
          && ToolbarIconModule.EraserIcon(EraserMode.ClearAll) == "IconEraserClear"
          && ToolbarIconModule.EraserClearWholeIcon == "IconEraserClearWhole",
          "exact icon: eraser picker geometries verbatim in toolbar");
    Check(ToolbarIconModule.HighlighterSlotIcon(ToolKind.Highlighter) == "HighlighterVisual"
          && ToolbarIconModule.HighlighterSlotIcon(ToolKind.Laser) == "IconLaser"
          && ToolbarIconModule.SelectIcon(true) == "IconLasso"
          && ToolbarIconModule.SelectIcon(false) == "IconSelect",
          "exact icon: highlighter tray / laser / lasso / rectangle picker keys");
    // Head crop (teacher 2026-12-24 07:07): toolbar pen icon is
    // the zoomed head/point only, never the whole 80-tall pen.
    Check(Enum.GetValues<PenType>().All(t =>
          {
              var c = ToolbarIconModule.PenHeadCrop(t);
              return c.Y <= 2 && c.Height < 46
                     && c.X >= 0 && c.X + c.Width <= 46
                     && c.Y + c.Height <= 80
                     && 30.0 / c.Width > 1.1; // zoomed, not shrunk
          })
          && ToolbarIconModule.HighlighterHeadCrop.Height < 46,
          "head crop: pen/highlighter icon is zoomed head only");
    Check(Enum.GetValues<ShapeKind>().All(k =>
              ToolbarIconModule.ShapeIcon(k, false).StartsWith("Icon"))
          && ToolbarIconModule.ShapeIcon(ShapeKind.Table, false) == "IconShapeTable"
          && ToolbarIconModule.ShapeIcon(ShapeKind.Circle, true) == "IconIntelligent"
          && ToolbarIconModule.ShapeIcon(ShapeKind.Circle, false, GeoToolKind.Compass) == "IconCompass"
          && ToolbarIconModule.ShapeIcon(ShapeKind.Circle, false, GeoToolKind.Divider) == "IconDivider",
          "exact icon: shape/geometry picker geometries verbatim in toolbar");
    // Startup crash 2026-12-24: ReplacePickerIcon assigned an
    // occupied Children index directly, WPF threw. Simulate the
    // startup replace twice (picker row = icon + label): old icon
    // disconnects, new icon lands at index 0, label/order intact,
    // same-instance replace is a no-op.
    var pickerRow = new List<object> { "oldIcon", "Lasso" };
    ToolbarIconModule.ReplaceChild(pickerRow, 0, "glossyLasso");
    ToolbarIconModule.ReplaceChild(pickerRow, 0, "glossyLasso2");
    ToolbarIconModule.ReplaceChild(pickerRow, 0, pickerRow[0]);
    Check(pickerRow.Count == 2
          && (string)pickerRow[0] == "glossyLasso2"
          && (string)pickerRow[1] == "Lasso",
          "startup: picker icon replace twice disconnects first, order kept");
}


// ----- Geometry hardening (compass/divider special attention,
// 2026-12-24): log centre x=2142, tap radiusPt=1634/1646. -----
{
    double gw = 595, gh = 842, glw = 960, glh = 540;
    Check(GeometryHardeningModule.MaxRadiusPt(gw, gh) < 1634
          && GeometryHardeningModule.MaxRadiusPt(glw, glh) < 1634,
          "geometry hardened: page diagonal below log huge radius");
    Check(!GeometryHardeningModule.CentreIsSane(2142.75, 718.5, gw, gh)
          && !GeometryHardeningModule.CentreIsSane(2142.75, 718.5, glw, glh)
          && GeometryHardeningModule.CentreIsSane(300, 400, gw, gh)
          && GeometryHardeningModule.CentreIsSane(-50, 400, gw, gh)
          && !GeometryHardeningModule.CentreIsSane(double.NaN, 0, gw, gh),
          "geometry hardened: stale off-page centre rejected, near edge ok");
    Check(!GeometryHardeningModule.RadiusIsSane(1634.5, gw, gh)
          && GeometryHardeningModule.RadiusIsSane(200, gw, gh)
          && GeometryHardeningModule.ClampRadius(1634.5, gw, gh)
             == GeometryHardeningModule.MaxRadiusPt(gw, gh)
          && GeometryHardeningModule.ClampRadius(double.NaN, gw, gh) == 0,
          "geometry hardened: radius sanity and clamp");
    Check(GeometryHardeningModule.ClassifyArmedPress(
              true, centreSane: false, onHub: false, 1634, gw, gh)
          == CompassPressKind.Recentres
          && GeometryHardeningModule.ClassifyArmedPress(
              true, true, onHub: true, 0, gw, gh)
          == CompassPressKind.MoveCentre
          && GeometryHardeningModule.ClassifyArmedPress(
              true, true, onHub: false, 200, gw, gh)
          == CompassPressKind.Sweep
          && GeometryHardeningModule.ClassifyArmedPress(
              true, true, onHub: false, 5000, gw, gh)
          == CompassPressKind.Recentres
          && GeometryHardeningModule.ClassifyArmedPress(
              false, true, onHub: false, 200, gw, gh)
          == CompassPressKind.Recentres,
          "geometry hardened: armed press hub/sweep/recentre total");
    Check(GeometryHardeningModule.DecideSweepRelease(
              1634, dragScreenDip: 2, sweepRad: 0, gw, gh)
          == CompassReleaseAction.NoInkStaySelected
          && GeometryHardeningModule.DecideSweepRelease(
              200, dragScreenDip: 2, sweepRad: 0, gw, gh)
          == CompassReleaseAction.NoInkStaySelected
          && GeometryHardeningModule.DecideSweepRelease(
              200, dragScreenDip: 80, sweepRad: 0, gw, gh)
          == CompassReleaseAction.CompleteInk
          && GeometryHardeningModule.DecideSweepRelease(
              200, dragScreenDip: 2, sweepRad: 1.2, gw, gh)
          == CompassReleaseAction.CompleteInk
          && GeometryHardeningModule.DecideSweepRelease(
              1, dragScreenDip: 80, sweepRad: 1.2, gw, gh)
          == CompassReleaseAction.NoInkStaySelected,
          "geometry hardened: plain tap never commits, real drag does");
    Check(GeometryHardeningModule.ClampDividerDistance(5000, glw, glh)
          == GeometryHardeningModule.MaxRadiusPt(glw, glh)
          && GeometryHardeningModule.DividerPointsSane(
              100, 100, 300, 100, glw, glh)
          && !GeometryHardeningModule.DividerPointsSane(
              2142, 100, 2300, 100, glw, glh),
          "geometry hardened: divider lock/ticks distance sanity");
    // Every flavour feeds a live drag; only owner lift finishes.
    foreach (var owner in Enum.GetValues<InputFlavour>())
        foreach (var lift in Enum.GetValues<InputFlavour>())
            Check(GeometryHardeningModule.MoveMayFeed(true)
                  && !GeometryHardeningModule.MoveMayFeed(false)
                  && GeometryHardeningModule.ReleaseMayFinish(owner, lift)
                     == (owner == lift),
                  $"geometry hardened: flavour feed/release {owner}/{lift}");
    Check(GeometryHardeningModule.DragIsStale(true, false, false, false)
          && GeometryHardeningModule.DragIsStale(false, true, true, true)
          && !GeometryHardeningModule.DragIsStale(true, true, true, true)
          && !GeometryHardeningModule.DragIsStale(false, false, false, false),
          "geometry hardened: watchdog stale drag/capture only");
    foreach (var target in Enum.GetValues<GeometryPressTarget>())
        Check(GeometryHardeningModule.ExitKeepsInstrument(target)
              == (target is GeometryPressTarget.Canvas
                  or GeometryPressTarget.SameInstrument
                  or GeometryPressTarget.OtherGeometry),
              $"geometry hardened: exit matrix {target}");
    // State machine: select/use sticky/switch/deselect, pen free.
    var gm = new GeometryToolModule();
    foreach (var kind in new[] { GeoToolKind.Compass, GeoToolKind.Divider })
    {
        gm.Set(kind);
        Check(gm.AfterUse() == kind
              && Enum.GetValues<ToolKind>().All(
                  t => gm.DismissOnToolSelect(t)),
              $"geometry hardened: {kind} sticky use, any tool exits");
        Check(gm.Toggle(kind) == GeoToolKind.None,
              $"geometry hardened: {kind} same tap deselects");
    }
    gm.Set(GeoToolKind.Compass);
    Check(gm.Toggle(GeoToolKind.Divider) == GeoToolKind.Divider,
          "geometry hardened: compass->divider switch");
    // Edge write-through: body blocks, elsewhere pen writes;
    // intelligent never alongside modal, ok beside edge.
    foreach (var edge in new[] { GeoToolKind.SetSquare45,
             GeoToolKind.SetSquare60, GeoToolKind.Drafter })
        Check(GeometryToolPolicy.BlocksInkAt(edge, true)
              && !GeometryToolPolicy.BlocksInkAt(edge, false)
              && InputArbitration.IntelligentMayWrite(
                  ToolKind.Shapes, true, edge),
              $"geometry hardened: {edge} edge write-through");
    foreach (var modal in new[] { GeoToolKind.Compass, GeoToolKind.Divider })
        Check(!InputArbitration.IntelligentMayWrite(
                  ToolKind.Shapes, true, modal)
              && GeometryToolPolicy.BlocksInkAt(modal, false),
              $"geometry hardened: {modal} never intelligent alongside");
}

// Axes / math grid / shape fill
{
    var axes = new Stroke { Kind = ShapeKind.Axes, Width = 2,
        Points = { new InkPoint(100, 100), new InkPoint(460, 460) } };
    var segs = ShapeGeometry.Segments(axes);
    Check(segs.Count > 10, "axes: ticks + origin segments present");
    Check(AxesGridFillModule.AxisTicks(360).Count == 9, "axes: tick count");
    Check(AxesGridFillModule.IsFillable(ShapeKind.Rectangle)
          && AxesGridFillModule.IsFillable(ShapeKind.Table)
          && !AxesGridFillModule.IsFillable(ShapeKind.Axes)
          && !AxesGridFillModule.IsFillable(ShapeKind.Line),
          "fill: closed kinds only");
    Check(AxesGridFillModule.FillForNew(ShapeKind.Axes, "#FF00FF00") == null
          && AxesGridFillModule.FillForNew(ShapeKind.Circle, "#FF00FF00") == "#FF00FF00",
          "fill: new shape routing");
    var rect = new Stroke { Kind = ShapeKind.Rectangle, FillColor = "#FF00FF00",
        Points = { new InkPoint(0, 0), new InkPoint(100, 80) } };
    Check(AxesGridFillModule.FillPolygon(rect).Count >= 4, "fill: rect polygon");
    Check(rect.Clone().FillColor == "#FF00FF00"
          && rect.CloneShell().FillColor == "#FF00FF00", "fill: clone keeps");
    var grid = AxesGridFillModule.GridLines(960, 540, true);
    Check(grid.Any(l => l.Kind == AxesGridFillModule.GridLineKind.Axis)
          && grid.Any(l => l.Kind == AxesGridFillModule.GridLineKind.Major)
          && grid.Any(l => l.Kind == AxesGridFillModule.GridLineKind.Minor),
          "grid: minor/major/axis lines");
    Check(!AxesGridFillModule.GridLines(960, 540, false)
              .Any(l => l.Kind == AxesGridFillModule.GridLineKind.Axis),
          "grid: axes optional off");
    var page = PageEntry.MathGridPage(960, 540, "#FFFFFFFF", true);
    Check(page.MathGrid && page.MathGridAxes && page.Clone().MathGrid,
          "grid: page entry clone");
    Check(!LineToolModule.NoStrokeForNew(ShapeKind.Line, false, false)
          && !LineToolModule.NoStrokeForNew(ShapeKind.Arrow, false, false)
          && LineToolModule.NoStrokeForNew(ShapeKind.Rectangle, false, false),
          "line: fill-only state never hides open shape");
    Check(!LineToolModule.ShapesPressEditsExisting(false, false)
          && LineToolModule.ShapesPressEditsExisting(true, false)
          && LineToolModule.ShapesPressEditsExisting(false, true),
          "line: empty bounds press creates, hit/handle edits");
    Check(AxesGridFillModule.GridColour("#FFFFFFFF",
              AxesGridFillModule.GridLineKind.Minor).B > 200
          && AxesGridFillModule.GridColour("#FF000000",
              AxesGridFillModule.GridLineKind.Minor).B < 120,
          "grid: colour adapts to page fill");
}

// Polygon + fill bucket (2026-12-26 video quadrilateral)
{
    // Quadrilateral A(150,150) B(350,200) C(300,420) D(120,380),
    // axes origin (100,320): x-axis y=320 cuts it, sub-region
    // below is a smaller polygon containing tap (220,370).
    var quad = new Stroke { Kind = ShapeKind.Polygon, Width = 2,
        Points = { new InkPoint(150,150), new InkPoint(350,200),
                   new InkPoint(300,420), new InkPoint(120,380) } };
    var axes2 = new Stroke { Kind = ShapeKind.Axes, Width = 2,
        Points = { new InkPoint(100,80), new InkPoint(500,320) } };
    var all = new List<Stroke> { axes2, quad };
    Check(PolygonFillModule.Contains(
              PolygonFillModule.Outline(quad), 230, 280),
          "polygon: tap inside quadrilateral");
    Check(!PolygonFillModule.Contains(
              PolygonFillModule.Outline(quad), 60, 60),
          "polygon: tap outside quadrilateral");
    var below = PolygonFillModule.Subregion(quad, all, 220, 370);
    Check(below is { Count: >= 3 }
          && below.All(p => p.Y >= 319.9)
          && PolygonFillModule.Area(below)
             < PolygonFillModule.Area(PolygonFillModule.Outline(quad)),
          "bucket: sub-region below x-axis only");
    var above = PolygonFillModule.Subregion(quad, all, 230, 220);
    Check(above is { Count: >= 3 } && above.All(p => p.Y <= 320.1),
          "bucket: sub-region above x-axis only");
    // Diagonal corner-to-corner splits; segment ending inside does not.
    var diag = new Stroke { Kind = ShapeKind.Line,
        Points = { new InkPoint(150,150), new InkPoint(300,420) } };
    var tri = PolygonFillModule.Subregion(quad,
        new List<Stroke> { quad, diag }, 280, 260);
    Check(tri is { Count: >= 3 } && PolygonFillModule.Area(tri) < PolygonFillModule.Area(PolygonFillModule.Outline(quad)), "bucket: diagonal sub-triangle");
    var stub = new Stroke { Kind = ShapeKind.Line,
        Points = { new InkPoint(150,150), new InkPoint(230,280) } };
    var whole = PolygonFillModule.Subregion(quad,
        new List<Stroke> { quad, stub }, 220, 370);
    Check(whole is { Count: 4 },
          "bucket: segment ending inside does not split");
    Check(PolygonFillModule.TargetAt(all, 220, 370) == quad
          && PolygonFillModule.TargetAt(all, 40, 40) == null,
          "bucket: target smallest containing / miss");
    // Portion-wise fill: oval + rectangle overlap = 3 portions.
    var oval = new Stroke { Kind = ShapeKind.Ellipse, Width = 2,
        Points = { new InkPoint(100,100), new InkPoint(300,400) } };
    var rect2 = new Stroke { Kind = ShapeKind.Rectangle, Width = 2,
        Points = { new InkPoint(200,250), new InkPoint(400,450) } };
    var overlapAll = new List<Stroke> { oval, rect2 };
    var ovalOnly = PolygonFillModule.Portion(overlapAll, 150, 180);
    var bothPart = PolygonFillModule.Portion(overlapAll, 260, 320);
    var rectOnly = PolygonFillModule.Portion(overlapAll, 360, 400);
    Check(ovalOnly is { Count: >= 3 }
          && PolygonFillModule.Contains(ovalOnly, 150, 180)
          && !PolygonFillModule.Contains(ovalOnly, 260, 320)
          && !PolygonFillModule.Contains(ovalOnly, 360, 400),
          "portion: oval-only tap colours oval portion only");
    Check(bothPart is { Count: >= 3 }
          && PolygonFillModule.Contains(bothPart, 260, 320)
          && !PolygonFillModule.Contains(bothPart, 150, 180)
          && !PolygonFillModule.Contains(bothPart, 360, 400)
          && PolygonFillModule.Area(bothPart)
             < PolygonFillModule.Area(PolygonFillModule.Outline(rect2)),
          "portion: overlap tap colours overlap portion only");
    Check(rectOnly is { Count: >= 3 }
          && PolygonFillModule.Contains(rectOnly, 360, 400)
          && !PolygonFillModule.Contains(rectOnly, 260, 320)
          && !PolygonFillModule.Contains(rectOnly, 150, 180),
          "portion: rectangle-only tap colours rectangle portion only");
    double portionSum = PolygonFillModule.Area(ovalOnly!)
        + PolygonFillModule.Area(bothPart!)
        + PolygonFillModule.Area(rectOnly!);
    double unionArea = PolygonFillModule.Area(
            PolygonFillModule.Outline(oval))
        + PolygonFillModule.Area(PolygonFillModule.Outline(rect2))
        - PolygonFillModule.Area(bothPart!);
    Check(Math.Abs(portionSum - unionArea) < unionArea * 0.02,
          "portion: three portions tile the union, no overlap/gap");
    Check(PolygonFillModule.Portion(overlapAll, 50, 50) == null,
          "portion: tap outside both = no fill");
    // Nested shape: annulus portion has a hole; inner tap is inner.
    var outerBox = new Stroke { Kind = ShapeKind.Rectangle,
        Points = { new InkPoint(100,100), new InkPoint(400,400) } };
    var innerBox = new Stroke { Kind = ShapeKind.Rectangle,
        Points = { new InkPoint(200,200), new InkPoint(300,300) } };
    var nested = new List<Stroke> { outerBox, innerBox };
    var annulus = PolygonFillModule.Portion(nested, 150, 150);
    var innerPart = PolygonFillModule.Portion(nested, 250, 250);
    Check(annulus is { Count: >= 3 }
          && PolygonFillModule.Contains(annulus, 150, 150)
          && !PolygonFillModule.Contains(annulus, 250, 250)
          && Math.Abs(PolygonFillModule.Area(annulus) - 80000) < 1,
          "portion: nested annulus excludes inner hole");
    Check(innerPart is { Count: >= 3 }
          && Math.Abs(PolygonFillModule.Area(innerPart) - 10000) < 1,
          "portion: nested inner tap colours inner only");
    // Free transform: corner/edge distort, not fixed scale.
    var freeBox = (100.0, 100.0, 300.0, 300.0);
    // Physical palm area: 20mm writer, 30mm+ palm (incl.
    // >140mm), 20-30mm ambiguous writer unless ramp+rub.
    Check(PalmAreaModule.Zone(15) == PalmAreaZone.Writer
          && PalmAreaModule.Zone(20) == PalmAreaZone.Writer
          && PalmAreaModule.Zone(25) == PalmAreaZone.Ambiguous
          && PalmAreaModule.Zone(30) == PalmAreaZone.Palm
          && PalmAreaModule.Zone(160) == PalmAreaZone.Palm
          && PalmAreaModule.Zone(0) == PalmAreaZone.Unknown,
          "palmArea: 20mm writer, 30mm+ palm zones");
    double boardDipPerMm = PalmAreaModule.DipPerMmFromPhysical(
        3840, 1428, 3.0); // 65in 4K board at 300% scale
    Check(Math.Abs(boardDipPerMm - 0.896) < 0.01
          && PalmAreaModule.ZoneForDip(17, boardDipPerMm)
             == PalmAreaZone.Writer
          && PalmAreaModule.ZoneForDip(22, boardDipPerMm)
             == PalmAreaZone.Ambiguous
          && PalmAreaModule.ZoneForDip(28, boardDipPerMm)
             == PalmAreaZone.Palm
          && double.IsNaN(PalmAreaModule.DipPerMmFromPhysical(
                 1920, 0, 1))
          && PalmAreaModule.SanitizeDipPerMm(double.NaN)
             == PalmAreaModule.FallbackDipPerMm,
          "palmArea: actual panel DPI/scale conversion");
    // Multitouch (dipPerMm=1: DIP == mm): small fingers/pen
    // write together, large palm/fist erases.
    Check(MultiTouchModule.Classify(false, 15, false, 1)
          == MultiTouchRole.Writer, "multi 15mm finger writes");
    Check(MultiTouchModule.Classify(false, 20, false, 1)
          == MultiTouchRole.Writer, "multi 20mm finger writes");
    Check(MultiTouchModule.Classify(false, 25, false, 1)
          == MultiTouchRole.Writer,
          "multi ambiguous 25mm writes at landing");
    Check(MultiTouchModule.Classify(false, 30, false, 1)
          == MultiTouchRole.PalmEraser, "multi 30mm palm erases");
    Check(MultiTouchModule.Classify(false, 160, false, 1)
          == MultiTouchRole.PalmEraser,
          "multi >140mm still palm erases");
    Check(MultiTouchModule.Classify(true, 120, false, 1)
          == MultiTouchRole.Writer, "multi pen always writes");
    Check(MultiTouchModule.Classify(false, 0, false, 1)
          == MultiTouchRole.Writer, "multi unknown size writes");
    Check(MultiTouchModule.Classify(false, 15, true, 1)
          == MultiTouchRole.ToolEraser, "multi eraser tool erases");
    Check(MultiTouchModule.ShouldUpgradeToPalm(35, 3, 5, 200, 1, 15),
          "multi palm size ramp upgrades tentative writer");
    Check(!MultiTouchModule.ShouldUpgradeToPalm(35, 3, 80, 200, 1, 15),
          "multi established writer never upgrades");
    Check(MultiTouchModule.ShouldUpgradeToPalm(25, 3, 20, 200, 1, 15),
          "multi ambiguous ramp+rub upgrades to palm");
    Check(!MultiTouchModule.ShouldUpgradeToPalm(25, 3, 20, 200, 1, 25),
          "multi steady ambiguous finger never upgrades");
    Check(!MultiTouchModule.ShouldUpgradeToPalm(25, 3, 2, 200, 1, 15),
          "multi ambiguous ramp without rub never upgrades");
    Check(!MultiTouchModule.ShouldUpgradeToPalm(18, 3, 5, 200, 1, 15),
          "multi writer-size contact never upgrades");
    Check(MultiTouchModule.PalmEraseRadiusDip(40, 1) == 20
          && MultiTouchModule.PalmEraseRadiusDip(200, 1) == 28
          && MultiTouchModule.PalmEraseRadiusDip(10, 1) == 12,
          "multi palm radius physical 12-28mm");
    Check(MultiTouchModule.IsAlias(10, 10)
          && !MultiTouchModule.IsAlias(60, 0),
          "multi duplicate flavour alias radius");
    var cornerQuad = FreeTransformModule.DragQuad(freeBox, 0, -1, 50, 30);
    Check(cornerQuad[0] == (150.0, 130.0)
          && cornerQuad[1] == (300.0, 100.0)
          && cornerQuad[2] == (300.0, 300.0),
          "free: corner drag moves only that corner");
    var edgeQuad = FreeTransformModule.DragQuad(freeBox, -1, 0, 0, -40);
    Check(edgeQuad[0] == (100.0, 60.0) && edgeQuad[1] == (300.0, 60.0)
          && edgeQuad[2] == (300.0, 300.0),
          "free: edge drag moves whole edge only");
    var warped = FreeTransformModule.Warp(200, 200, freeBox, cornerQuad);
    Check(Math.Abs(warped.X - 212.5) < 0.01
          && Math.Abs(warped.Y - 207.5) < 0.01,
          "free: bilinear warp follows hand quad");
    var rectFree = new Stroke { Kind = ShapeKind.Rectangle,
        FillColor = "#FF00AA00",
        Points = { new InkPoint(100,100), new InkPoint(300,300) } };
    Check(FreeTransformModule.ConvertToPolygon(rectFree)
          && rectFree.Kind == ShapeKind.Polygon
          && rectFree.Points.Count == 4
          && rectFree.FillColor == "#FF00AA00",
          "free: rectangle converts to distortable polygon, fill kept");
    Check(FreeTransformModule.CanFree(new[]{rectFree})
          && !FreeTransformModule.CanFree(new[]{
              new Stroke { Kind = ShapeKind.Text } }),
          "free: shapes distort, text excluded");
    var freeNorm = FreeScreenshotModule.Normalize(300, 200, 100, 50, 800, 600);
    Check(freeNorm == (100.0, 50.0, 200.0, 150.0)
          && FreeScreenshotModule.Normalize(-50, -50, 900, 700, 800, 600)
             == (0.0, 0.0, 800.0, 600.0)
          && !FreeScreenshotModule.IsUsable(8, 100)
          && FreeScreenshotModule.IsUsable(100, 80),
          "freeshot: drag any direction normalised+clamped, tap rejected");
    var cropPx = FreeScreenshotModule.CropPixels(100, 50, 200, 150, 800, 600, 1600, 1200);
    Check(cropPx == (200, 100, 400, 300)
          && FreeScreenshotModule.CropPixels(790, 590, 100, 100, 800, 600, 1600, 1200)
             == (1580, 1180, 20, 20),
          "freeshot: DIP crop maps to pixels, edge clamped");
    var fitQuad = FreeScreenshotModule.FitQuad(960, 540, 1920, 1080);
    Check(fitQuad.Count == 4
          && Math.Abs((fitQuad[1].X - fitQuad[0].X) - 960 * 0.84) < 0.01
          && Math.Abs((fitQuad[2].Y - fitQuad[0].Y) - 540 * 0.84) < 0.01
          && Math.Abs(fitQuad[0].X - 960 * 0.08) < 0.01,
          "freeshot: paste quad centred, aspect kept, 84% of slide");
    var imgStroke = new Stroke { Kind = ShapeKind.Image,
        ImageFile = "img-test.png",
        Points = FreeScreenshotModule.FitQuad(960, 540, 800, 450) };
    var imgClone = imgStroke.Clone(10, 10);
    Check(imgClone.Kind == ShapeKind.Image
          && imgClone.ImageFile == "img-test.png"
          && ShapeGeometry.HitTest(imgStroke, 480, 270, 2)
          && FreeTransformModule.CanFree(new[]{imgStroke}),
          "freeshot: image annotation clones, interior hit, free-scale allowed");
    Check(AxesGridFillModule.IsFillable(ShapeKind.Polygon)
          && AxesGridFillModule.FillPolygon(quad).Count == 4
          && ShapeGeometry.Segments(quad).Count == 4
          && ShapeGeometry.HitTest(quad, 230, 280, 2),
          "polygon: fillable, closed segments, interior hit");
}

// ---- PPTX separate DLL contract + slide speed (2026-12-24) ----
{
    Check(PptxDllPolicy.ShouldLoadForPath(@"C:\Decks\A.PPTX")
          && !PptxDllPolicy.ShouldLoadForPath(@"C:\Docs\A.pdf")
          && !PptxDllPolicy.ShouldLoadForPath(null),
          "pptxdll: lazy load only for .pptx");
    Check(PptxDllPolicy.IsVersionCompatible(
              new Version(1,0,13,0), new Version(1,0,13,0))
          && !PptxDllPolicy.IsVersionCompatible(
              new Version(1,0,13,0), new Version(1,0,12,0))
          && !PptxDllPolicy.IsVersionCompatible(
              new Version(1,0,13,0), null),
          "pptxdll: version guard exact major.minor.patch");
    Check(PptxDllPolicy.IsContractCompatible(1)
          && !PptxDllPolicy.IsContractCompatible(2)
          && PptxService.ContractVersion == PptxDllPolicy.ContractVersion,
          "pptxdll: contract version matches service");
    Check(SlideSpeedPolicy.IsInstant(50)
          && !SlideSpeedPolicy.IsInstant(51)
          && SlideSpeedPolicy.PrefetchDelayMs(true) == 0
          && SlideSpeedPolicy.PrefetchDelayMs(false) == 0,
          "slidespeed: instant target + zero-delay background prefetch");
    Check(SlideSpeedPolicy.PrefetchOrder(true)
              .SequenceEqual(new[]{1,-1,2,-2})
          && SlideSpeedPolicy.PrefetchOrder(false)
              .SequenceEqual(new[]{1,-1}),
          "slidespeed: prefetch order landscape/portrait");
    Check(SlideSpeedPolicy.ShouldPrefetchDistance(2, true, true, 8_000_000)
          && !SlideSpeedPolicy.ShouldPrefetchDistance(2, true, true, 20_000_000)
          && !SlideSpeedPolicy.ShouldPrefetchDistance(2, false, false, 1)
          && SlideSpeedPolicy.ShouldPrefetchDistance(1, false, true, 99_000_000),
          "slidespeed: weak +-2 bitmap budget");
    Check(ThumbnailDragPolicy.LongPressMs == 450
          && ThumbnailDragPolicy.Decide(449, 0, false)
             == ThumbnailDragPolicy.Decision.Pending
          && ThumbnailDragPolicy.Decide(450, 8, false)
             == ThumbnailDragPolicy.Decision.ReorderArmed
          && ThumbnailDragPolicy.Decide(100, 9, false)
             == ThumbnailDragPolicy.Decision.Scroll
          && ThumbnailDragPolicy.Decide(5000, 0, true)
             == ThumbnailDragPolicy.Decision.Scroll
          && ThumbnailDragPolicy.IsScrollStart(4)
          && !ThumbnailDragPolicy.IsScrollStart(3.9)
          && ThumbnailDragPolicy.ClampVelocity(99999) == 4200
          && ThumbnailDragPolicy.DecayVelocity(1000, 180) == 500
          && ThumbnailDragPolicy.InertiaAlive(24)
          && !ThumbnailDragPolicy.InertiaAlive(23),
          "thumbnail: 450ms/8DIP long-press reorder only, 4DIP direct scroll + inertia");
    var wheel = new WheelSlideAccumulator();
    Check(wheel.Add(-120, 0) == 1, "wheel: one notch next");
    Check(wheel.Add(-120, 50) == 0, "wheel: cooldown holds carry");
    Check(wheel.Add(-1, 100) == 1, "wheel: carry flips after cooldown");
    var track = new WheelSlideAccumulator();
    Check(track.Add(-40, 0) == 0 && track.Add(-40, 30) == 0
          && track.Add(-40, 60) == 1,
          "wheel: trackpad deltas accumulate");
    var rev = new WheelSlideAccumulator();
    Check(rev.Add(-100, 0) == 0 && rev.Add(120, 30) == -1,
          "wheel: reversal resets carry");
    var stale = new WheelSlideAccumulator();
    Check(stale.Add(-100, 0) == 0 && stale.Add(-100, 1000) == 0,
          "wheel: stale carry resets");
}

// ---- Gemini minimal UI + Text tool (2026-12-24 trial) ----
{
    Check(GeminiUiModule.Canvas == "#E8EAED"
          && GeminiUiModule.Surface == "#FFFFFF"
          && GeminiUiModule.Hairline == "#CFD4DC"
          && GeminiUiModule.Accent == "#1A56DB"
          && GeminiUiModule.ActivePill == "#E8F0FE"
          && GeminiUiModule.Text == "#111318"
          && GeminiUiModule.TextMuted == "#4F5663",
          "gemini: exact theme tokens");
    Check(GeminiUiModule.LightDefault && GeminiUiModule.FlatIcons
          && !GeminiUiModule.GlossChrome && !GeminiUiModule.RainbowChrome,
          "gemini: light flat, no gloss/rainbow chrome");
    Check(!GeminiUiModule.ChromeEffectsEnabled(0, true)
          && !GeminiUiModule.ChromeEffectsEnabled(2, false)
          && !GeminiUiModule.ChromeAnimationEnabled(0, false, true)
          && !GeminiUiModule.ChromeAnimationEnabled(2, true, true)
          && !GeminiUiModule.ChromeAnimationEnabled(2, false, false)
          && !GeminiUiModule.ChromeAnimationEnabled(1, false, true),
          "onepath gemini: no shadow-blur-animation on any PC");
    Check(ThemeModule.Parse("Dark") == ThemeMode.Dark
          && ThemeModule.Parse("system") == ThemeMode.System
          && ThemeModule.Parse("junk") == ThemeMode.Light
          && !ThemeModule.IsDark(ThemeMode.Light, true)
          && ThemeModule.IsDark(ThemeMode.Dark, false)
          && ThemeModule.IsDark(ThemeMode.System, true)
          && !ThemeModule.IsDark(ThemeMode.System, false)
          && ThemeModule.Palette(false)["TextBrush"] == "#1B2430"
          && ThemeModule.Palette(true)["TextBrush"] == "#FFFFFF"
          && ThemeModule.Palette(true)["IconBorderBrush"] == "#9FB0C6",
          "theme: Light/Dark/System parse, resolve, contrast palettes");
    Check(SettingsModule.Categories.Length == 6
          && SettingsModule.IsCategory("Display")
          && !SettingsModule.IsCategory("Nope")
          && SettingsModule.Matches("", "anything")
          && SettingsModule.Matches("dark", "theme light dark system")
          && SettingsModule.Matches("set pc", "set for this pc pdf")
          && !SettingsModule.Matches("dark pdf", "theme light dark"),
          "settings: 6 categories, search keyword match");
    Check(InkPalette.SlotCount == 5
          && InkPalette.DefaultFrontColors.Length == 5,
          "colour: five separate front options restored");
    Check(ThemeModule.Palette(false)["SurfaceBrush"] != "#FFFFFF"
          && ThemeModule.Palette(false)["CanvasBrush"] == "#D9DEE6",
          "light theme: eye-comfort, no pure-white glare");
    Check(HighlighterModule.Opacity >= 0.55
          && HighlighterModule.VisibleColour("#FFFFFFFF") == "#FFF59E0B"
          && HighlighterModule.VisibleColour("#FFFACC15") != "#FFFACC15",
          "highlighter: visible opacity, white->amber, yellow deepened");
    Check(GeminiUiModule.FullscreenOnlyInDock
          && !GeminiUiModule.TopBarFullscreenDuplicate
          && !GeminiUiModule.GeometrySeparateFromShapes,
          "gemini: fullscreen dock-only, geometry under shapes");
    string mainXaml = System.IO.File.ReadAllText(
        System.IO.Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "MainWindow.xaml"));
    int shapesAt = mainXaml.IndexOf("x:Name=\"ShapesPop\"");
    int geoBoxAt = mainXaml.IndexOf("GEOMETRY BOX");
    int fillAt = mainXaml.IndexOf("x:Name=\"FillPop\"");
    Check(shapesAt >= 0 && geoBoxAt > shapesAt && fillAt > geoBoxAt
          && !mainXaml.Contains("x:Name=\"GeometryPop\"")
          && mainXaml.Contains("x:Name=\"CompassBtn\"")
          && mainXaml.Contains("x:Name=\"ProtractorBtn\""),
          "geometry: box at bottom of Shapes panel, no separate popover");
    string[] mustKeep =
    {
        "Start recent grid", "Blank page", "Open files", "Screen annotate",
        "Thumbnail rail", "Thumbnail multi-select", "Page number",
        "Zoom percent", "Manual zoom +/-", "Fit Width", "Fit Page",
        "Fullscreen bottom dock only", "Exit fullscreen in dock",
        "Fullscreen slide swipe", "Tabs", "Geometry under Shapes", "Compass",
        "Divider", "Protractor", "Shapes separate", "Intelligent shapes",
        "Table +/-", "X-Y axes", "Math grid page", "Text tool",
        "Pointer swipe/pan/pinch", "Pen fountain/brush/pencil/marker",
        "Stamp", "Highlighter", "Laser pointer", "Palm erase",
        "Lasso select", "Rectangle select", "Selection copy/paste",
        "Selection flip", "Selection delete", "Hide bubble collapse",
        "Flip toolbar |< >| ends", "Colour dots",
        "Thickness presets 1/2/3", "Colour wheel/hex/recent", "Eyedropper",
        "Undo", "Redo", "Library", "Export PDF", "Export PNG",
        "Save .ink project", "Settings", "Theme Light/Dark/System", "Clock", "About",
    };
    Check(mustKeep.All(GeminiUiModule.ChecklistHas)
          && GeminiUiModule.FeatureChecklist.Length >= 60
          && GeminiUiModule.FeatureChecklist.Distinct().Count()
             == GeminiUiModule.FeatureChecklist.Length,
          "gemini: feature checklist complete, no duplicates");

    // Enum append compatibility: old persisted values unchanged.
    Check((int)ToolKind.Pointer == 0 && (int)ToolKind.Stamp == 8
          && (int)ToolKind.Text == 9
          && (int)ShapeKind.Freehand == 0 && (int)ShapeKind.Table == 15
          && (int)ShapeKind.Text == 16,
          "text: enum values appended, old files still load");

    Check(TextAnnotationModule.Normalize("  a\r\nb  ") == "a\nb"
          && TextAnnotationModule.Normalize("   ") == ""
          && TextAnnotationModule.Normalize(null) == ""
          && TextAnnotationModule.Normalize(new string('x', 3000)).Length
             == TextAnnotationModule.MaxChars,
          "text: normalize/cap");
    Check(TextAnnotationModule.ClampSize(1) == TextAnnotationModule.MinSize
          && TextAnnotationModule.ClampSize(999) == TextAnnotationModule.MaxSize
          && TextAnnotationModule.ClampSize(double.NaN)
             == TextAnnotationModule.DefaultSize,
          "text: size clamp");
    var txt = TextAnnotationModule.Create("Hello\nWorld", 900, 500, 28,
                                         "#FF1A56DB", 2, 960, 540);
    Check(txt != null && TextAnnotationModule.IsText(txt)
          && txt.Kind == ShapeKind.Text && txt.Page == 2
          && txt.Points.Count == 4
          && txt.Points.Max(q => q.X) <= 960
          && txt.Points.Max(q => q.Y) <= 540,
          "text: create clamped inside page");
    Check(TextAnnotationModule.Create("   ", 0, 0, 28, "", 0) == null,
          "text: empty creates nothing");
    var clone = txt!.Clone();
    Check(clone.Text == txt.Text && clone.TextSize == txt.TextSize
          && clone.Kind == ShapeKind.Text,
          "text: clone keeps text/size (.ink/autosave)");
    double oldW = txt.Points.Max(q => q.X) - txt.Points.Min(q => q.X);
    Check(TextAnnotationModule.ApplyEdit(txt, "Hi", 40)
          && txt.Text == "Hi" && txt.TextSize == 40
          && txt.Points.Max(q => q.X) - txt.Points.Min(q => q.X) >= oldW - 0.001
          && !TextAnnotationModule.ApplyEdit(txt, "  ", 40),
          "text: edit keeps anchor/width, empty rejected");

    double cx = txt.Points.Average(q => q.X);
    double cy = txt.Points.Average(q => q.Y);
    Check(ShapeGeometry.HitTest(txt, cx, cy, 2),
          "text: interior hit-test");
    var loop = new List<InkPoint>
    {
        new(txt.Points.Min(q => q.X) - 5, txt.Points.Min(q => q.Y) - 5),
        new(txt.Points.Max(q => q.X) + 5, txt.Points.Min(q => q.Y) - 5),
        new(txt.Points.Max(q => q.X) + 5, txt.Points.Max(q => q.Y) + 5),
        new(txt.Points.Min(q => q.X) - 5, txt.Points.Max(q => q.Y) + 5),
    };
    Check(LassoGeometry.IsStrokeInside(txt, loop)
          && LassoGeometry.RectSelects(txt,
              txt.Points.Min(q => q.X) - 1, txt.Points.Min(q => q.Y) - 1,
              txt.Points.Max(q => q.X) + 1, txt.Points.Max(q => q.Y) + 1),
          "text: lasso + rectangle select");
    var cut = EraserGeometry.SplitStroke(txt, cx, cy, 10);
    Check(cut != null && cut.Count == 0,
          "text: eraser removes whole annotation");
    Check(SelectionBarModule.IsEligible(new[] { txt }, ToolKind.Text)
          && SelectToolModule.KeepsSelection(ToolKind.Text),
          "text: selection bar + keeps selection");
    Check(FingerLogic.Decide(ToolKind.Text, 1, false, false)
              == FingerAction.Ink
          && FingerLogic.Decide(ToolKind.Text, 1, false, true)
              == FingerAction.TrackOnly,
          "text: finger tap, page-swap guard");
    Check(DockLogic.ToolLabel(ToolKind.Text) == "Text",
          "text: dock label");
}

{
    // Full-check regressions (2026-12-24 night audit).
    var dense = new Stroke { Kind = ShapeKind.Table, TableRows = 50, TableCols = 2,
        Points = { new InkPoint(0,0), new InkPoint(300,0), new InkPoint(300,100), new InkPoint(0,100) } };
    ShapeGeometry.MoveTableLine(dense, true, 50, 150, 200);
    ShapeGeometry.MoveTableLine(dense, true, 25, 150, 120);
    Check(dense.TableRowPositions[25] > dense.TableRowPositions[24]
          && dense.TableRowPositions[25] < dense.TableRowPositions[26],
          "fullcheck: dense table interior drag never crashes");
    var crafted = new Stroke { Width = 1e9, TextSize = double.NaN,
        TableRowPositions = null!, TableColPositions = null!,
        Points = { new InkPoint(double.NaN, 1e12, 5) } };
    var clean = AhsAnnotate.Services.AnnotationStore.Sanitize(
        new[] { crafted });
    Check(clean[0].Width <= 200 && clean[0].TableRowPositions != null
          && clean[0].Points[0].X == 0 && clean[0].Points[0].P == 1,
          "fullcheck: crafted stroke sanitized/clamped");
    string tmpFile = Path.Combine(Path.GetTempPath(),
        "anyink-id-" + Guid.NewGuid().ToString("N") + ".pdf");
    File.WriteAllText(tmpFile, "x");
    string stable1 = AhsAnnotate.Services.AnnotationStore.PathIdentity(tmpFile);
    File.AppendAllText(tmpFile, "y");
    Check(stable1 == AhsAnnotate.Services.AnnotationStore.PathIdentity(tmpFile),
          "fullcheck: path identity survives file change");
    File.Delete(tmpFile);
    var session = new SessionData
    {
        ActiveTabIndex = 2,
        Tabs = new()
        {
            new SessionTab { Kind = SessionTab.KindLibrary, Path = "C:\\a.pdf" },
            new SessionTab { Kind = SessionTab.KindLibrary, Path = "C:\\A.PDF" },
            new SessionTab { Kind = SessionTab.KindProject, Path = "C:\\b.ink" },
        },
    };
    var normalized = SessionStore.Normalize(session);
    Check(normalized.Tabs.Count == 2 && normalized.ActiveTabIndex == 1,
          "fullcheck: session active tab remapped after dedupe");
}

{
    var h=ProtractorModule.RotateHandle(100,100,0);
    Check(Math.Abs(h.X-100)<0.01 && Math.Abs(h.Y-(100-ProtractorModule.RotateHandleOffsetDip))<0.01,"protractor: rotate handle above arc");
    Check(Math.Abs(ProtractorModule.AngleFromHandle(100,100,100,0))<0.01,"protractor: top handle angle 0");
    Check(Math.Abs(ProtractorModule.AngleFromHandle(100,100,200,100)-90)<0.01,"protractor: right handle angle 90");
    Check(ProtractorModule.NearHub(0,0,20,20) && !ProtractorModule.NearHub(0,0,40,0),"protractor: hub hit 30 DIP");
    // Trial7: position-only clamp never shrinks; a window
    // wider than the work area pins to its left edge.
    var cp=FullscreenTransitionModule.ClampPositionOnly(182,182,1936,1048,0,0,1920,1080);
    Check(cp.L==0 && cp.T==32,"trial7: position-only clamp, size kept");
    var cp2=FullscreenTransitionModule.ClampPositionOnly(-50,900,1000,700,0,0,1280,672);
    Check(cp2.L==0 && cp2.T==0,"trial7: position clamp into work area");
    var cp3=FullscreenTransitionModule.ClampPositionOnly(100,50,1000,600,0,0,1280,672);
    Check(cp3.L==100 && cp3.T==50,"trial7: inside work area untouched");
    // Trial7 startup ~92% work area, minimums respected.
    var iw=FullscreenTransitionModule.InitialWindowSize(1280,672,900,560);
    Check(Math.Abs(iw.W-1177.6)<0.01 && Math.Abs(iw.H-618.24)<0.01,"trial7: initial size 92% of work area");
    var iw2=FullscreenTransitionModule.InitialWindowSize(800,500,900,560);
    Check(iw2.W==800 && iw2.H==500,"trial7: initial size never exceeds small work area");
    // Trial7 exclusion rect from both transformed corners
    // (uiScale 0.62: 1000x100 glass -> 620x62 hole).
    var tr=FullscreenTransitionModule.TransformedRect(100,500,720,562);
    Check(tr.X==100 && tr.Y==500 && tr.W==620 && tr.H==62,"trial7: transformed rect both corners");
    var hlPts=Enumerable.Range(0,101).Select(i=>new InkPoint(i,0)).ToList();
    var hlDec=HighlighterModule.Decimate(hlPts,20);
    Check(hlDec.Count<40 && hlDec[0].X==0 && hlDec[^1].X==100,"highlighter: adaptive decimation keeps endpoints, one smooth geometry");
    Check(!AxesGridFillModule.AxesBoxBigEnough(200,6) && AxesGridFillModule.AxesBoxBigEnough(200,80),"axes: flat box rejected, real box accepted");
}


// Subject shape packs: catalog, lazy policy, geometry, clone.
{
    Check(!SubjectShapePolicy.ShouldLoad(ClassType.General) &&
          SubjectShapePolicy.ShouldLoad(ClassType.Chemistry),
          "subject: General never loads pack DLL, subject does");
    foreach (var cls in new[]{"Science","Medical","Engineering","ICT","Chemistry","Biology","Math","Physics"})
    {
        var list = AhsAnnotate.Shapes.SubjectShapeCatalog.ListEncoded(cls)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check(list.Length == 8, $"subject: {cls} pack has 8 shapes");
        foreach (var line in list)
        {
            var id = line.Split('|')[0];
            var prims = SubjectShapeGeometry.ParseEncoded(
                AhsAnnotate.Shapes.SubjectShapeCatalog.PrimitivesEncoded(id));
            Check(prims.Count >= 2 && prims.All(pr => pr.Points.Count >= 2),
                  $"subject: {id} primitives valid");
            Check(AhsAnnotate.Shapes.SubjectShapeCatalog
                      .IconResourceName(id)
                      == "AhsAnnotate.icons." + id + ".png",
                  $"subject: {id} real 3D icon resource named");
        }
    }
    var stroke = new Stroke
    {
        Kind = ShapeKind.Subject, SubjectShapeId = "math-cube",
        Points = new(){ new(100,100), new(300,100), new(300,300), new(100,300) }
    };
    var cubePrims = SubjectShapeGeometry.ParseEncoded(
        AhsAnnotate.Shapes.SubjectShapeCatalog.PrimitivesEncoded("math-cube"));
    Check(SubjectShapeGeometry.Segments(stroke, cubePrims).Count > 8,
          "subject: cube segments mapped to page");
    Check(ShapeGeometry.HitTest(stroke, 200, 200, 2),
          "subject: hit test inside box");
    var clone = stroke.Clone(10, 5);
    Check(clone.SubjectShapeId == "math-cube" && clone.Points[0].X == 110,
          "subject: clone keeps id + offset (copy/flip/undo safe)");
    Check(AxesGridFillModule.IsFillable(ShapeKind.Subject),
          "subject: fill colour applies");
    var dark = SubjectShapePolicy.ShadeRgb(37,99,235,-0.7);
    var light = SubjectShapePolicy.ShadeRgb(37,99,235,0.7);
    Check(dark.R < 37 && light.R > 37, "subject: shade dark/light faces");
    Check(SubjectShapePolicy.IconAttribution.Contains("Microsoft")
          && SubjectShapePolicy.IconAttribution.Contains("MIT"),
          "subject: Fluent Emoji MIT attribution present");
    Check(SubjectShapeGeometry.ParseEncoded("bad\n0.5|1|0,0;1,1").Count == 1,
          "subject: encoded parse skips bad lines");
}

{
    var bucket = new Stroke{Kind=ShapeKind.FillRegion,FillColor="#FF00FF00",NoStroke=true,
        Points={new(0,0),new(100,0),new(100,100),new(0,100)}};
    Check(AxesGridFillModule.SelectedHasFill(new[]{bucket}) &&
          !AxesGridFillModule.SelectedHasStroke(new[]{bucket}),
        "stroke/fill: bucket region fill counts for stroke-off guard");
    var expanded=AxesGridFillModule.ExpandPolygon(
        AxesGridFillModule.FillPolygon(bucket),3);
    Check(expanded.Min(p=>p.X)<-2.9 && expanded.Max(p=>p.X)>102.9,
        "stroke/fill: stroke-off bucket expands over original border");
    var benz=new Stroke{Kind=ShapeKind.Benzene,Width=3,
        Points={new(0,0),new(120,120)}};
    var bv=AxesGridFillModule.BenzeneVertices(benz);
    Check(bv.Count==6 && Math.Abs(bv[0].X-120)<0.01,
        "benzene: fixed regular hexagon vertices");
    Check(benz.BenzeneCircle && ShapeGeometry.Segments(benz).Count==42,
        "benzene: default centre circle, no three inner lines");
    var circleSegs=ShapeGeometry.Segments(benz).Skip(6).ToList();
    Check(Math.Abs(circleSegs.Average(q=>(q.X1+q.X2)/2)-60)<0.01 &&
          Math.Abs(circleSegs.Average(q=>(q.Y1+q.Y2)/2)-60)<0.01,
        "benzene: circle exactly in the middle");
    benz.BenzeneCircle=false;
    Check(ShapeGeometry.Segments(benz).Count==9,
        "benzene: toggle alternative is 3 alternating double bonds");
    benz.BenzeneCircle=true;
    Check(AxesGridFillModule.IsFillable(ShapeKind.Benzene) &&
          benz.Clone().BenzeneCircle,
        "benzene: fillable + circle flag clones");
}
{
    Check(!OpenClosePolicy.NeedsAutosave(false,false,false,false),
        "openclose: unchanged ink skips close autosave");
    Check(OpenClosePolicy.NeedsAutosave(true,false,false,false) &&
          OpenClosePolicy.NeedsAutosave(false,true,false,false) &&
          OpenClosePolicy.NeedsAutosave(false,false,true,false) &&
          OpenClosePolicy.NeedsAutosave(false,false,false,true),
        "openclose: dirty/pending/timer/failed all save");
    Check(OpenClosePolicy.WorkerWarmUpDelayMs(true,false) ==
          OpenClosePolicy.WorkerWarmUpDelayMs(false,false) &&
          OpenClosePolicy.GestureAcquireDelayMs(true) ==
          OpenClosePolicy.GestureAcquireDelayMs(false),
        "onepath openclose: identical defer delays on every PC");
    Check(!OpenClosePolicy.ShouldBuildThumbnails(false) &&
          OpenClosePolicy.ShouldBuildThumbnails(true),
        "openclose: thumbnails only when panel open");
    var phases=new PhaseTimings();
    phases.Mark("windowCtor",120); phases.Mark("firstPaint",300);
    Check(phases.Format("Startup timings").Contains("windowCtor: 120ms") &&
          phases.Snapshot().Count==2,
        "openclose: phase timings recorded + formatted");
}
{
    // BoardFix: palm cluster on size-less 4K board (dipPerMm .67)
    double dpm=0.67;
    var palm=new List<(double,double)>{(0,0),(36,6),(72,0),(36,18),(36,36),(72,38)};
    Check(MultiTouchModule.PalmClusterIndices(palm,dpm).Length==6,
        "trial2: dense large cluster is palm");
    var teachers=new List<(double,double)>{(0,0),(400,0),(800,10)};
    Check(MultiTouchModule.PalmClusterIndices(teachers,dpm).Length==0,
        "boardfix: far apart teachers never cluster");
    var two=new List<(double,double)>{(0,0),(15,0)};
    Check(MultiTouchModule.PalmClusterIndices(two,dpm).Length==0,
        "adaptive: two fingers write, never palm cluster");
    Check(MultiTouchModule.IsAliasMm(3,0,dpm)
          && !MultiTouchModule.IsAliasMm(20,0,dpm),
        "boardfix: alias physical mm, palm fingers not aliased");
    Check(InkPalette.IsNearWhite("#FFFFFFFF")
          && !InkPalette.IsNearWhite("#FF3B82F6")
          && InkPalette.DefaultPenSlot==4,
        "boardfix: pen default blue, white detected");
    Check(SlideSpeedPolicy.CacheDpiCloseEnough(250,252)
          && !SlideSpeedPolicy.CacheDpiCloseEnough(150,300),
        "boardfix: cache dpi tolerance keeps reverse swipe");
}
{
    // OnePath: GPU/panel/RAM never select quality.
    long GiB2=HardwareProfile.GiB, MiB2=1024L*1024;
    var board=HardwareProfile.For(2,64*GiB2,16,false,128*MiB2,3840L*2160,3);
    var pc=HardwareProfile.For(2,64*GiB2,16,false,6*GiB2,1920L*1080,1);
    var tiny=HardwareProfile.For(0,4*GiB2,2,true,0,3840L*2160,3);
    Check(board.InkSupersampleFactorCap==pc.InkSupersampleFactorCap
          && board.PageRenderMaxPixels==pc.PageRenderMaxPixels
          && board.AutosaveDelayMs==pc.AutosaveDelayMs
          && board.ShadowsEnabled==pc.ShadowsEnabled
          && tiny.InkSupersampleFactorCap==pc.InkSupersampleFactorCap
          && tiny.PageRenderMaxPixels==pc.PageRenderMaxPixels
          && board.Describe().Contains("one-path")
          && pc.Describe().Contains("one-path"),
        "onepath: 128MiB 4K board, 6GB GPU PC, tiny PC identical path");
    // Two-finger combine guard.
    Check(AdaptiveBoardPolicy.IsStrokeJump(200,0,0.67)
          && !AdaptiveBoardPolicy.IsStrokeJump(10,0,0.67),
        "onepath: teleport jump splits, normal move joins");
}
{
    // Trial2 area/gap palm: count alone never erases.
    double dpm2=0.9;
    var threeFingers=new List<(double,double)>{(0,0),(27,2),(54,0)};
    var threeWide=new List<(double,double)>{(0,0),(55,0),(110,0)};
    var fiveFingers=new List<(double,double)>{(0,10),(25,0),(50,5),(75,0),(100,12),(50,35)};
    var sideHand=new List<(double,double)>{(0,0),(30,6),(60,2),(90,8),(115,20),(60,28)};
    var twoOnly=new List<(double,double)>{(0,0),(90,40)};
    Check(!PalmLogic.ClusterIsPalm(threeFingers,dpm2)
          && !PalmLogic.ClusterIsPalm(threeWide,dpm2)
          && !PalmLogic.ClusterIsPalm(twoOnly,dpm2)
          && PalmLogic.ClusterIsPalm(fiveFingers,dpm2)
          && PalmLogic.ClusterIsPalm(sideHand,dpm2)
          && !PalmLogic.IsPalm(5,40,false),
        "trial2 palm: area/gap decides, finger count never");
    var pm=new PalmGestureMachine();
    Check(pm.Observe(ToolKind.Pen,3,40,false,0,0)==PalmPhase.Candidate
          && pm.Observe(ToolKind.Pen,5,40,false,0,0,true)==PalmPhase.Erasing
          && pm.Observe(ToolKind.Pen,2,40,false,0,0)==PalmPhase.Erasing
          && pm.Observe(ToolKind.Pen,1,40,false,0,0)==PalmPhase.Idle,
        "trial2 palm: hysteresis until lift, pen returns");
}
{
    // Trial3 mouse-hop: promoted mouse reaches each new finger
    // first (board log 00:00:30). Cluster must still grow to 5.
    var hop=new InkPointerTracker();
    hop.Down("stylus",15,1127,333,0);
    hop.Down("mouse",0,1127,333,1);          // alias of finger1
    hop.Move("mouse",0,1147,354,2);          // hop to finger2
    hop.Down("stylus",18,1147,354,3);        // aliases synthetic
    hop.Move("mouse",0,1060,366,4);          // hop to finger3
    hop.Down("stylus",19,1060,366,5);
    hop.Move("mouse",0,1096,333,6);
    hop.Down("stylus",21,1096,333,7);
    hop.Move("mouse",0,1151,391,8);
    hop.Down("stylus",23,1151,391,9);
    Check(hop.Count==5 && hop.ClusterQualified(10),
        "trial3 palm: mouse hop cannot swallow cluster fingers");
    hop.Up("mouse",0);
    Check(hop.Count>=4,
        "trial3 palm: mouse alias lift keeps held hand");
    // Two fingers + mouse alternating invents no third finger.
    var two=new InkPointerTracker();
    two.Down("stylus",1,100,100,0);
    two.Down("mouse",0,100,100,1);
    two.Move("mouse",0,220,120,2);
    two.Down("stylus",2,220,120,3);
    two.Move("mouse",0,100,100,4);
    two.Move("mouse",0,220,120,5);
    Check(two.Count==2 && !two.ClusterQualified(6),
        "trial3 palm: two fingers stay two, never erase");
    // Board-real spans from trial2 log (DIP, dpm 0.9).
    var board5=new List<(double,double)>
        {(1127,333),(1147,354),(1060,366),(1096,333),(1151,391)};
    var side4=new List<(double,double)>
        {(0,0),(28,10),(55,4),(82,16)};
    Check(PalmLogic.ClusterIsPalm(board5,0.9)
          && PalmLogic.ClusterIsPalm(side4,0.9),
        "trial3 palm: board span hand and side-of-hand qualify");
}
Check(PerfPolicy.ToolPressDuplicateWindowMs <= 200,
      "tool press: dedupe window short, genuine re-tap applies");

{
    // TesterFix 1: palm instant on rub, resting safe, far writers write.
    double dpmT = 0.67; // 4K@300% board
    var rub = new PalmRubTracker();
    rub.Reset(100, 100, 0);
    bool q1 = rub.Observe(100.3, 100.1, 16, dpmT);
    bool q2 = rub.Observe(101.6, 100.2, 32, dpmT);
    Check(!q1 && q2 && rub.QualifiedAfterMs <= 32,
        "testerfix palm: ~2mm rub qualifies instantly");
    var rest = new PalmRubTracker();
    rest.Reset(100, 100, 0);
    bool restQ = false;
    for (int i = 0; i < 60; i++)
        restQ |= rest.Observe(100 + (i % 2) * 0.2, 100, i * 16, dpmT);
    Check(!restQ, "testerfix palm: resting palm jitter never erases");
    var backForth = new PalmRubTracker();
    backForth.Reset(0, 0, 0);
    backForth.Observe(1.0, 0, 16, dpmT);
    Check(backForth.Observe(0.2, 0, 32, dpmT),
        "testerfix palm: back-and-forth rub qualifies (cumulative)");
    Check(TesterFixModule.SinglePalmRubDip(dpmT) < 4
          && MultiTouchModule.ClusterRubMm <= 2.0,
        "testerfix palm: single/cluster proof physical, not 15mm");
    var spT = SinglePalmClassifier.ThresholdsFor(
        PalmSensitivity.Medium, dpmT);
    Check(spT.RubTravelDip <= 8 && spT.MinSamples <= 2,
        "testerfix palm: single large palm proof lowered");
    Check(MultiTouchModule.PalmClusterIndices(
              new List<(double,double)>{(0,0),(500,0),(900,0)}, dpmT)
              .Length == 0,
        "testerfix palm: two far-apart writers still write");
    // TesterFix 2: toolbar press wins / stranded capture / dedupe.
    Check(TesterFixModule.ToolbarPressWins(true, true, false)
          && !TesterFixModule.ToolbarPressWins(true, false, true)
          && !TesterFixModule.ToolbarPressWins(false, true, true),
        "testerfix toolbar: press in toolbar rect clears stale owner");
    Check(TesterFixModule.CaptureIsStranded(true, false, true)
          && TesterFixModule.CaptureIsStranded(true, true, false)
          && !TesterFixModule.CaptureIsStranded(true, true, true)
          && !TesterFixModule.CaptureIsStranded(false, false, false),
        "testerfix toolbar: watchdog releases stranded, keeps live drag");
    Check(TesterFixModule.PointInRect(50, 50, 0, 40, 100, 30)
          && !TesterFixModule.PointInRect(50, 20, 0, 40, 100, 30),
        "testerfix toolbar: canvas input guard rect");
    Check(!PerfPolicy.ToolClickShouldApply(true, 200)
          && !PerfPolicy.ToolClickShouldApply(true, 699)
          && PerfPolicy.ToolClickShouldApply(true, 701),
        "trial: deduped twin never re-arms release click (one tap, one apply)");
    // TesterFix 3: front colour recolour vs pen-select.
    var inkKinds = new List<ShapeKind>{ ShapeKind.Freehand };
    Check(TesterFixModule.FrontColour(true, true, ToolKind.Select, inkKinds)
              == TesterFixModule.FrontColourAction.RecolourSelection
          && TesterFixModule.FrontColour(true, false, ToolKind.Lasso, inkKinds)
              == TesterFixModule.FrontColourAction.RecolourSelection
          && TesterFixModule.FrontColour(false, false, ToolKind.Pen, inkKinds)
              == TesterFixModule.FrontColourAction.SelectPen
          && TesterFixModule.FrontColour(true, false, ToolKind.Pen, inkKinds)
              == TesterFixModule.FrontColourAction.SelectPen,
        "testerfix colour: active selection recolours, else Pen instantly");
    Check(TesterFixModule.CanRecolour(ShapeKind.Freehand, ToolKind.Pen)
          && TesterFixModule.CanRecolour(ShapeKind.Text, ToolKind.Pen)
          && !TesterFixModule.CanRecolour(ShapeKind.Text, ToolKind.Shapes)
          && TesterFixModule.CanRecolour(ShapeKind.Rectangle, ToolKind.Shapes)
          && !TesterFixModule.CanRecolour(ShapeKind.Rectangle, ToolKind.Pen)
          && !TesterFixModule.CanRecolour(ShapeKind.Image, ToolKind.Pen),
        "testerfix colour: shape=Shapes, text=Pen, ink=pen picker");
    Check(!ToolbarSelectionModule.Decide(ToolKind.Select, ToolKind.Pen,
              GeoToolKind.None, true, false, hasActiveSelection: true)
              .ClearSelection
          && ToolbarSelectionModule.Decide(ToolKind.Select, ToolKind.Pen,
              GeoToolKind.None, true, false).ClearSelection,
        "testerfix colour: Pen tap keeps active selection for picker");
    // TesterFix 4: undo sequence / phantom / coalesce.
    Check(UndoOrderPolicy.IsPhantom(0,0,0,false,false,0)
          && !UndoOrderPolicy.IsPhantom(1,0,0,false,false,0)
          && !UndoOrderPolicy.IsPhantom(0,0,2,false,false,0),
        "testerfix undo: phantom entries rejected");
    Check(UndoOrderPolicy.ShouldFlushDeferred(true, false)
          && !UndoOrderPolicy.ShouldFlushDeferred(true, true)
          && !UndoOrderPolicy.ShouldFlushDeferred(false, false),
        "testerfix undo: deferred commit flushes before newer push/pop");
    Check(UndoOrderPolicy.MayCoalesce(true, 100)
          && !UndoOrderPolicy.MayCoalesce(false, 100)
          && !UndoOrderPolicy.MayCoalesce(true, 2000),
        "testerfix undo: discrete picks never merge, gesture samples do");
    // Sequence simulation of the flush rule: stroke, colour
    // (deferred), stroke -> undo order is last stroke, colour,
    // first stroke; never colour on top of the newer stroke.
    var seq = new List<string>();
    bool deferredColour = false;
    void PushSeq(string name) {
        if (UndoOrderPolicy.ShouldFlushDeferred(deferredColour, false))
        { seq.Add("colour"); deferredColour = false; }
        seq.Add(name);
    }
    PushSeq("stroke1"); deferredColour = true; PushSeq("stroke2");
    Check(seq.SequenceEqual(new[]{"stroke1","colour","stroke2"}),
        "testerfix undo: sequence stroke/colour/stroke in action order");
    // TesterFix 5: handles gating.
    Check(TesterFixModule.HandlesFor(inkKinds)
              == TesterFixModule.SelectionHandles.Uniform
          && TesterFixModule.HandlesFor(new List<ShapeKind>{
                  ShapeKind.Rectangle })
              == TesterFixModule.SelectionHandles.FreeTransform
          && TesterFixModule.HandlesFor(new List<ShapeKind>{
                  ShapeKind.Image })
              == TesterFixModule.SelectionHandles.FreeTransform
          && TesterFixModule.HandlesFor(new List<ShapeKind>{
                  ShapeKind.Freehand, ShapeKind.Rectangle })
              == TesterFixModule.SelectionHandles.Uniform
          && !FreeTransformModule.CanFree(new[]{
                  new Stroke { Kind = ShapeKind.Freehand } })
          && FreeTransformModule.CanFree(new[]{
                  new Stroke { Kind = ShapeKind.Image } }),
        "testerfix handles: ink uniform, shape/image free transform kept");
    // TesterFix 6: eraser arbitration.
    Check(TesterFixModule.WriterBlockedByEraser(true, 20, 67)
          && !TesterFixModule.WriterBlockedByEraser(true, 400, 67)
          && !TesterFixModule.WriterBlockedByEraser(false, 20, 67),
        "testerfix eraser: cluster-area writer blocked, far writer writes");
    // TesterFix 7: autosave debounce/dirty/ink.
    Check(TesterFixModule.Autosave(false, false, 99999, 99999, 800, 5000)
              == TesterFixModule.AutosaveDecision.SkipUnchanged
          && TesterFixModule.Autosave(true, true, 99999, 99999, 800, 5000)
              == TesterFixModule.AutosaveDecision.WaitInkActive
          && TesterFixModule.Autosave(true, false, 100, 100, 800, 5000)
              == TesterFixModule.AutosaveDecision.WaitIdle
          && TesterFixModule.Autosave(true, false, 900, 900, 800, 5000)
              == TesterFixModule.AutosaveDecision.Save
          && TesterFixModule.Autosave(true, false, 100, 6000, 800, 5000)
              == TesterFixModule.AutosaveDecision.Save,
        "testerfix autosave: changed-only, idle debounce, never mid-stroke");
    var strongT = HardwareProfile.For(2, 64*HardwareProfile.GiB, 16,
        false, 6*HardwareProfile.GiB, 1920L*1080, 1);
    var boardT = HardwareProfile.For(2, 64*HardwareProfile.GiB, 16,
        false, 0, 3840L*2160, 3);
    Check(strongT.AutosaveDelayMs == 1000
          && boardT.AutosaveDelayMs == 1000,
        "onepath autosave: identical 1000ms idle on board and PC");
    // TesterFix 8: GPU fallback parsing + decision.
    Check(TesterFixModule.ParseGpuMemoryValue(128L*1024*1024)
              == 128L*1024*1024
          && TesterFixModule.ParseGpuMemoryValue(
                 BitConverter.GetBytes(128L*1024*1024))
              == 128L*1024*1024
          && TesterFixModule.ParseGpuMemoryValue(
                 BitConverter.GetBytes(256u*1024*1024))
              == 256L*1024*1024
          && TesterFixModule.ParseGpuMemoryValue(-1) == 4294967295L
          && TesterFixModule.ParseGpuMemoryValue(null) == 0
          && TesterFixModule.ParseGpuMemoryValue("junk") == 0,
        "testerfix gpu: QWORD/DWORD/REG_BINARY AdapterRAM variants parse");
    Check(boardT.InkSupersampleFactorCap == strongT.InkSupersampleFactorCap
          && boardT.PageRenderMaxPixels == strongT.PageRenderMaxPixels,
        "onepath gpu: unknown GPU 4K same path as proven GPU");
}


// ----- NativeTouchEngine: raw WM_POINTER normalisation, dedupe,
// velocity/prediction, cached transform (own code, no Note) -----
{
    // Pen pressure/tilt gated on penMask, clamped to range.
    Eq(NativeTouchNormalize.PenPressure01(512,
        NativeTouchNormalize.PenMaskPressure), 0.5,
        "native: pen pressure 512/1024 = 0.5");
    Eq(NativeTouchNormalize.PenPressure01(4096,
        NativeTouchNormalize.PenMaskPressure), 1,
        "native: pen pressure over-range clamps to 1");
    Check(double.IsNaN(NativeTouchNormalize.PenPressure01(512, 0)),
        "native: unmasked pen pressure is NaN, never ink data");
    Eq(NativeTouchNormalize.TiltDeg(30,
        NativeTouchNormalize.PenMaskTiltX, xAxis: true), 30,
        "native: tilt X read when masked in");
    Check(double.IsNaN(NativeTouchNormalize.TiltDeg(30,
        NativeTouchNormalize.PenMaskTiltX, xAxis: false)),
        "native: tilt Y NaN when only tilt X masked in");
    Eq(NativeTouchNormalize.TiltDeg(-120,
        NativeTouchNormalize.PenMaskTiltY, xAxis: false), -90,
        "native: tilt clamps to -90");
    Check(NativeTouchNormalize.IsEraserEnd(
              NativeTouchNormalize.PenFlagInverted)
          && NativeTouchNormalize.IsEraserEnd(
              NativeTouchNormalize.PenFlagEraser)
          && !NativeTouchNormalize.IsEraserEnd(
              NativeTouchNormalize.PenFlagBarrel),
        "native: inverted/eraser pen end detected, barrel is not");

    // Touch pressure/orientation gated on touchMask.
    Eq(NativeTouchNormalize.TouchPressure01(256,
        NativeTouchNormalize.TouchMaskPressure), 0.25,
        "native: touch pressure 256/1024 = 0.25");
    Check(double.IsNaN(NativeTouchNormalize.TouchPressure01(256,
        NativeTouchNormalize.TouchMaskContactArea)),
        "native: touch pressure NaN without its mask bit");
    Eq(NativeTouchNormalize.OrientationDeg(90,
        NativeTouchNormalize.TouchMaskOrientation), 90,
        "native: touch orientation degrees");
    Eq(NativeTouchNormalize.OrientationDeg(360,
        NativeTouchNormalize.TouchMaskOrientation), 0,
        "native: orientation 360 wraps to 0");
    Check(double.IsNaN(NativeTouchNormalize.OrientationDeg(90, 0)),
        "native: unmasked orientation is NaN");

    // Contact axes: both, per-axis scale, unknown stays 0.
    Eq(NativeTouchNormalize.ContactAxisDip(60, 0.5), 30,
        "native: contact axis px -> DIP");
    Eq(NativeTouchNormalize.ContactAxisDip(0, 0.5), 0,
        "native: zero contact rect stays unknown (0)");
    Eq(NativeTouchNormalize.ContactAxisDip(-5, 0.5), 0,
        "native: inverted contact rect stays unknown (0)");
    var contactSample = new NativePointerSample(
        1, NativePointerKind.Touch, 10, 10, 1, 1000, 0,
        ContactWidthDip: 24, ContactHeightDip: 40,
        double.NaN, double.NaN, double.NaN, double.NaN, false);
    Eq(contactSample.ContactSizeDip, 40,
        "native: canvas contact size is the larger axis");

    // Cached affine transform from probes (150% DPI + offset).
    var transform = NativeCanvasTransform.FromProbes(256,
        (100, 50), (100 + 256 / 1.5, 50), (100, 50 + 256 / 1.5));
    Check(transform.IsUsable, "native: probed transform usable");
    var mapped = transform.Apply(300, 150);
    Check(Math.Abs(mapped.X - 300) < 1e-9
          && Math.Abs(mapped.Y - 150) < 1e-9,
        "native: affine maps screen px to canvas DIP");
    Check(Math.Abs(transform.DipPerPxX - 1 / 1.5) < 1e-9
          && Math.Abs(transform.DipPerPxY - 1 / 1.5) < 1e-9,
        "native: per-axis DIP-per-px from transform");
    Check(!default(NativeCanvasTransform).IsUsable
          && !NativeCanvasTransform.FromProbes(0,
              (0, 0), (1, 0), (0, 1)).IsUsable
          && !new NativeCanvasTransform(100, 0, 0, 100, 0, 0)
              .IsUsable,
        "native: degenerate/absurd transforms rejected (slow fallback)");

    // PerformanceCount interval.
    Eq(NativeTouchNormalize.IntervalMs(1000, 2000, 100_000), 10,
        "native: PerformanceCount interval ms");
    Check(double.IsNaN(NativeTouchNormalize.IntervalMs(2000, 1000, 100_000))
          && double.IsNaN(NativeTouchNormalize.IntervalMs(0, 1000, 100_000))
          && double.IsNaN(NativeTouchNormalize.IntervalMs(1000, 2000, 0)),
        "native: backwards/zero timestamps give NaN interval");

    // Dedupe: history repeats dropped, final always delivered,
    // slow real movement never swallowed.
    var engine = new NativeTouchEngine(performanceFrequency: 1000);
    NativePointerSample Sample(uint id, double x, double y,
        uint frame, ulong perf, double pressure = double.NaN) =>
        new(id, NativePointerKind.Pen, x, y, frame, perf, 0,
            0, 0, pressure, double.NaN, 10, -5, false);
    Check(engine.Accept(Sample(7, 100, 100, 1, 1000, 0.5),
                        isFinalInBatch: true),
        "native: first sample accepted");
    Check(!engine.Accept(Sample(7, 100, 100, 2, 1008, 0.5),
                         isFinalInBatch: false),
        "native: exact-repeat history sample dropped");
    Check(engine.Accept(Sample(7, 100, 100, 2, 1008, 0.5),
                        isFinalInBatch: true),
        "native: final/current sample always delivered");
    Check(engine.Accept(Sample(7, 100.2, 100, 3, 1016, 0.6),
                        isFinalInBatch: false),
        "native: small real move (0.2 DIP) not deduped");
    Check(engine.DuplicatesDropped == 1
          && engine.PenPressureSamples == 3
          && engine.TiltSamples == 3,
        "native: dupe/pressure/tilt counters");
    // A second pointer at the same spot is not a duplicate.
    Check(engine.Accept(Sample(8, 100.2, 100, 3, 1016),
                        isFinalInBatch: false),
        "native: other pointer same spot not deduped (multitouch)");

    // Frame/timestamp regressions counted, sample still accepted.
    Check(engine.Accept(Sample(7, 110, 100, 2, 1010),
                        isFinalInBatch: true)
          && engine.FrameRegressions == 1
          && engine.TimestampRegressions == 1,
        "native: frame/timestamp regression counted, not dropped");

    // Velocity + capped prediction from real intervals.
    var fast = new NativeTouchEngine(performanceFrequency: 1000);
    for (int i = 0; i <= 10; i++)
        fast.Accept(Sample(9, i * 20, 0, (uint)(i + 1),
                           (ulong)(1000 + i * 10), 0.8),
                    isFinalInBatch: i == 10);
    Check(fast.SpeedDipPerMs(9) is > 1.5 and < 2.1,
        "native: EMA velocity ~2 DIP/ms for 20 DIP/10ms");
    var predicted = fast.PredictedPoint(9, horizonMs: 16);
    Check(predicted is { } pp && pp.X > 200 && pp.X <= 216
          && Math.Abs(pp.Y) < 1e-9,
        "native: prediction ahead of travel, lead capped");
    Check(fast.PredictedPoint(9, horizonMs: 16, maxLeadDip: 0)
              == null,
        "native: zero lead cap means no prediction");
    // Long pause resets velocity: no prediction across the gap.
    fast.Accept(Sample(9, 220, 0, 99, 5000, 0.8),
                isFinalInBatch: true);
    Check(fast.SpeedDipPerMs(9) == 0
          && fast.PredictedPoint(9) == null,
        "native: pause >250ms resets velocity/prediction");
    // Session totals on lift; unknown id is a safe no-op.
    var session = fast.Reset(9);
    Check(session is { Samples: 12, PressureSamples: 12 }
          && Math.Abs(session.Value.MeanPressure01 - 0.8) < 1e-9,
        "native: session totals on lift");
    Check(fast.Reset(9) == null && fast.Reset(12345) == null,
        "native: reset of unknown pointer is null");
    fast.NoteBatch(37);
    Check(fast.Batches == 1 && fast.MaxBatch == 37,
        "native: batch counters");
}

// ResourceDll: theme/logo/icon pack URIs name AnyInk.Resource.
Check(ResourceModule.ThemeDictionaryUri
        == "pack://application:,,,/AnyInk.Resource;component/Theme.xaml"
      && ResourceModule.AssetUriString("logo.png").EndsWith(
            "AnyInk.Resource;component/Assets/logo.png")
      && ResourceModule.AssetUriString("logo-dark.png").EndsWith(
            "AnyInk.Resource;component/Assets/logo-dark.png")
      && ResourceModule.AssetUriString("pdf-v3.ico").EndsWith(
            "AnyInk.Resource;component/Assets/pdf-v3.ico"),
    "resourcedll: theme/logo/icon URIs point into AnyInk.Resource.dll");

// ----- Ink worker thread: bounded coalescing queue -----
// Committed polish prep off the UI thread; live ink stays
// immediate. Finals never drop under queue pressure, previews
// coalesce / drop oldest-first, stale generations drop.
{
    // Coalesce per key: latest payload wins, queue does not grow,
    // original FIFO position kept.
    var q = new InkWorkQueue<string, int>(capacity: 4);
    Check(q.Enqueue("a", 1, InkJobKind.Preview, 1)
              == InkEnqueueResult.Queued
          && q.Enqueue("b", 2, InkJobKind.Preview, 1)
              == InkEnqueueResult.Queued
          && q.Enqueue("a", 3, InkJobKind.Preview, 1)
              == InkEnqueueResult.Coalesced
          && q.Count == 2 && q.CoalescedCount == 1,
        "inkworker: same-key preview coalesces, no growth");
    Check(q.TryDequeue(out var first) && first!.Key == "a"
          && first.Payload == 3,
        "inkworker: coalesced job keeps position, latest payload");

    // Final upgrades a queued preview; preview after final drops.
    var q2 = new InkWorkQueue<string, int>(capacity: 4);
    q2.Enqueue("s", 1, InkJobKind.Preview, 1);
    Check(q2.Enqueue("s", 2, InkJobKind.Final, 1)
              == InkEnqueueResult.UpgradedToFinal
          && q2.FinalCount == 1 && q2.PreviewCount == 0
          && q2.Enqueue("s", 3, InkJobKind.Preview, 1)
              == InkEnqueueResult.DroppedPreviewAfterFinal
          && q2.TryDequeue(out var fin) && fin!.Payload == 2
          && fin.Kind == InkJobKind.Final,
        "inkworker: final upgrades preview, preview-after-final drops");

    // Bounded: overflow evicts OLDEST preview, freshest survive.
    var q3 = new InkWorkQueue<string, int>(capacity: 3);
    q3.Enqueue("p1", 1, InkJobKind.Preview, 1);
    q3.Enqueue("p2", 2, InkJobKind.Preview, 1);
    q3.Enqueue("p3", 3, InkJobKind.Preview, 1);
    Check(q3.Enqueue("p4", 4, InkJobKind.Preview, 1)
              == InkEnqueueResult.EvictedOldestPreview
          && q3.Count == 3 && !q3.Contains("p1")
          && q3.Contains("p4") && q3.EvictedPreviewCount == 1,
        "inkworker: overflow drops oldest preview only");

    // Final under full queue evicts a preview; finals-only full
    // queue drops incoming previews but NEVER a final.
    var q4 = new InkWorkQueue<string, int>(capacity: 2);
    q4.Enqueue("p", 1, InkJobKind.Preview, 1);
    q4.Enqueue("f1", 2, InkJobKind.Final, 1);
    Check(q4.Enqueue("f2", 3, InkJobKind.Final, 1)
              == InkEnqueueResult.EvictedOldestPreview
          && q4.FinalCount == 2 && !q4.Contains("p"),
        "inkworker: final evicts preview under pressure");
    Check(q4.Enqueue("p2", 4, InkJobKind.Preview, 1)
              == InkEnqueueResult.DroppedPreviewOverflow
          && q4.Enqueue("f3", 5, InkJobKind.Final, 1)
              == InkEnqueueResult.Queued
          && q4.Count == 3 && q4.FinalCount == 3
          && q4.FinalOverflowAcceptedCount == 1,
        "inkworker: final accepted past capacity, preview dropped");

    // Dequeue: oldest final before previews, FIFO within kind.
    var order = new List<string>();
    while (q4.TryDequeue(out var e)) order.Add(e!.Key);
    Check(order.SequenceEqual(new[] { "f1", "f2", "f3" }),
        "inkworker: finals dequeue FIFO before previews");

    // Generations: bump discards queued stale work, older
    // generations refused, per-key older generation refused.
    var q5 = new InkWorkQueue<string, int>(capacity: 8);
    q5.Enqueue("old", 1, InkJobKind.Final, q5.CurrentGeneration);
    long gen = q5.BumpGeneration();
    Check(gen == 1 && q5.Count == 0 && q5.StaleDroppedCount == 1
          && q5.Enqueue("older", 2, InkJobKind.Final, 0)
              == InkEnqueueResult.DroppedStaleGeneration
          && q5.Enqueue("new", 3, InkJobKind.Final, gen)
              == InkEnqueueResult.Queued,
        "inkworker: generation bump drops stale, refuses older");
    var q6 = new InkWorkQueue<string, int>(capacity: 8);
    q6.Enqueue("k", 10, InkJobKind.Final, 5);
    Check(q6.Enqueue("k", 9, InkJobKind.Final, 4)
              == InkEnqueueResult.DroppedStaleGeneration
          && q6.TryDequeue(out var kept) && kept!.Payload == 10,
        "inkworker: per-key older generation refused");

    // Cancel / cancel-previews keep finals.
    var q7 = new InkWorkQueue<string, int>(capacity: 8);
    q7.Enqueue("p", 1, InkJobKind.Preview, 1);
    q7.Enqueue("f", 2, InkJobKind.Final, 1);
    Check(q7.CancelPreviews() == 1 && q7.Contains("f")
          && q7.Cancel("f") == 1 && q7.Count == 0,
        "inkworker: cancel-previews keeps finals, cancel by key");

    // Budgets: weak strictly smaller than mid than strong.
    var weakB = InkWorkerPolicy.For(isWeak: true, isMid: false);
    var midB = InkWorkerPolicy.For(isWeak: false, isMid: true);
    var strongB = InkWorkerPolicy.For(isWeak: false, isMid: false);
    Check(weakB == midB && midB == strongB
          && weakB.MaxApplyPerFrame == 2,
        "onepath inkworker: identical queue/slice/apply budget");
    Check(!InkWorkerPolicy.SliceExhausted(0, 999, 1.0)
          && InkWorkerPolicy.SliceExhausted(1, 1.0, 1.0)
          && !InkWorkerPolicy.SliceExhausted(1, 0.5, 1.0)
          && InkWorkerPolicy.SliceExhausted(4, 0, 99, maxJobs: 4),
        "inkworker: slice always allows first job, then budget rules");

    // Manual pump: budgeted slice with fake clock, pause gate,
    // job failure delivered as error and worker survives.
    double fakeNow = 0;
    var ran = new List<string>();
    var results = new List<(string Key, int? Value, bool Error)>();
    using var worker = new InkWorkerThread<string, int, int>(
        execute: entry =>
        {
            fakeNow += 2.0; // each job costs 2 ms of fake time
            if (entry.Payload < 0)
                throw new InvalidOperationException("boom");
            ran.Add(entry.Key);
            return entry.Payload * 10;
        },
        onResult: (entry, value, error) =>
            results.Add((entry.Key, value, error != null)),
        budget: () => InkWorkerPolicy.For(isWeak: true, isMid: false),
        nowMs: () => fakeNow,
        startThread: false);
    worker.Enqueue("a", 1, InkJobKind.Final, 1);
    worker.Enqueue("b", 2, InkJobKind.Final, 1);
    worker.Enqueue("c", -1, InkJobKind.Final, 1);
    worker.Enqueue("d", 4, InkJobKind.Final, 1);
    worker.Paused = true;
    Check(worker.PumpSlice() == 0 && ran.Count == 0,
        "inkworker: paused worker runs nothing (hand writing)");
    worker.Paused = false;
    // One-path slice 5 ms, jobs cost 2 ms: first slice runs 3
    // jobs (budget checked after each, first always allowed).
    Check(worker.PumpSlice() == 3 && ran.SequenceEqual(new[] { "a", "b" })
          && results.Count == 3 && results[0].Value == 10,
        "onepath inkworker: pump slice respects frame budget");
    Check(worker.PumpSlice() == 1 && worker.JobsFailed == 1
          && results.Count == 4 && results[2].Error
          && worker.Queue.Count == 0,
        "inkworker: job failure delivered as error, worker survives");
}

// ContactSizeLogic (trial4, Note method): native contact
// axes convert to DIP; one merged palm point over the Note
// thresholds (smaller>54, larger>81, either orientation) is
// palm; fingertip/unknown never; young stroke may convert,
// established writer never.
{
    Check(Math.Abs(ContactSizeLogic.TouchHundredthsMmToDip(
              6000, 1.5) - 90) < 0.001
          && ContactSizeLogic.TouchHundredthsMmToDip(0, 1.5) == 0
          && ContactSizeLogic.TouchHundredthsMmToDip(
              6000, 0) == 0,
        "contactsize: WM_TOUCH hundredths-mm to DIP");
    Check(Math.Abs(ContactSizeLogic.PointerPxToDip(
              270, 1.0 / 3) - 90) < 0.001
          && ContactSizeLogic.PointerPxToDip(0, 0.5) == 0,
        "contactsize: WM_POINTER px to DIP");
    Check(ContactSizeLogic.IsBigSingleContact(60, 100)
          && ContactSizeLogic.IsBigSingleContact(100, 60)
          && !ContactSizeLogic.IsBigSingleContact(54, 200)
          && !ContactSizeLogic.IsBigSingleContact(60, 81)
          && !ContactSizeLogic.IsBigSingleContact(20, 25)
          && !ContactSizeLogic.IsBigSingleContact(0, 0)
          && !ContactSizeLogic.IsBigSingleContact(90, 0),
        "contactsize: big single contact, orientation-free");
    Check(ContactSizeLogic.MayConvertStroke(false, 99999)
          && ContactSizeLogic.MayConvertStroke(true, 300)
          && !ContactSizeLogic.MayConvertStroke(true, 5000),
        "contactsize: young stroke converts, established never");
    // Trial6 HID 58-byte decode (trial5 log values).
    static byte[] Hid58(byte flags, int w, int h)
    {
        var r = new byte[58];
        r[0] = 0x02; r[1] = flags;
        r[7] = (byte)w; r[8] = (byte)(w >> 8);
        r[9] = (byte)h; r[10] = (byte)(h >> 8);
        return r;
    }
    Check(HidReportSizeLogic.TryDecode(
              Hid58(0x07, 70, 70), out var finger)
          && finger.Width == 70 && !finger.IsPalmSize
          && finger.TipDown,
        "hid58: finger 70x70 flags07 tip, not palm");
    Check(HidReportSizeLogic.TryDecode(
              Hid58(0x04, 110, 110), out var palm)
          && palm.IsPalmSize && !palm.TipDown,
        "hid58: palm 110x110 flags04, palm size");
    Check(!HidReportSizeLogic.TryDecode(
              new byte[57], out _)
          && !HidReportSizeLogic.TryDecode(
              Hid58(0x07, 0, 0), out _),
        "hid58: wrong length / zero size rejected");
    var hidTracker = new RawPalmTracker();
    Check(hidTracker.ObserveDecoded(true, 1000).Changed
          && hidTracker.PalmActive
          && !hidTracker.ObserveDecoded(false, 1100).Changed
          && hidTracker.PalmActive
          && !hidTracker.ObserveDecoded(false, 1200).Changed
          && hidTracker.PalmActive
          && hidTracker.ObserveDecoded(false, 1600).Changed
          && !hidTracker.PalmActive,
        "hid58: decoded palm hysteresis, sustained small ends");
    // Trial7 FreshPositions: 150 ms window, synthetic
    // mouse-split entries excluded, held-hand fallback is
    // the latest real pointer only.
    var freshTr = new InkPointerTracker();
    freshTr.Down("stylus", 1, 100, 100, 1000);
    freshTr.Down("stylus", 2, 300, 100, 1000);
    var freshNow = freshTr.FreshPositions(1100);
    Check(freshNow.Count == 2,
        "trial7: fresh positions inside 150ms window");
    var freshLater = freshTr.FreshPositions(5000);
    Check(freshLater.Count == 1,
        "trial7: stale centroid falls back to latest real pointer only");
}

// PalmFormula (2026-12-27): thresholds only in their own
// path, single-owner OFF, safe two-writer ON.
{
    Check(PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.IrRaw, 268, 160)
          && PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.IrRaw, 88, 289)
          && !PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.IrRaw, 110, 110)
          && PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.IrRaw, 200, 34)
          && !PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.IrRaw, 150, 150),
        "palmformula: IR either axis >150 palm (fist/grip/left), finger no");
    Check(RawHidPalmLogic.IsLandingStroke(900, 40)
          && !RawHidPalmLogic.IsLandingStroke(900, 400)
          && RawHidPalmLogic.IsLandingStroke(300, 400)
          && !RawHidPalmLogic.IsLandingStroke(3000, 40),
        "trial11: near-landing stroke discards to 2s, far/old commits");
    Check(PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.CapacitiveRaw, 159, 10)
          && !PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.CapacitiveRaw, 158, 158),
        "palmformula: capacitive width or height >158 is palm");
    Check(PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.Wpf, 55, 82)
          && !PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.Wpf, 55, 81)
          && !PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.Wpf, 54, 200),
        "palmformula: WPF needs width>54 AND height>81");
    Check(!PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.UnknownRaw, 9999, 9999)
          && !PalmFormulaModule.IsBigTouch(
              PalmFormulaPath.Wpf, 0, 0),
        "palmformula: unknown raw / no width never erases");
    var flags = PalmFormulaModule.RawThresholdFlags(200, 10);
    Check(flags.OverIr && flags.OverCapacitive
          && !PalmFormulaModule.RawThresholdFlags(110, 110).OverIr,
        "palmformula: raw flags separate IR from capacitive");
    Check(PalmFormulaModule.EraserCursorWidth == 90
          && PalmFormulaModule.EraserCursorHeight == 135,
        "palmformula: eraser cursor 90x135");
    // OFF: first owner writes, second small ignored, big
    // touch takes over as palm, pen always writes.
    Check(PalmFormulaModule.Admit(false, false, false,
              false, 0, -1, false)
              == PalmFormulaAdmission.Writer
          && PalmFormulaModule.Admit(false, false, false,
              false, 1, 200, false)
              == PalmFormulaAdmission.Ignored
          && PalmFormulaModule.Admit(false, false, true,
              false, 1, 10, false)
              == PalmFormulaAdmission.PalmEraser
          && PalmFormulaModule.Admit(false, true, false,
              false, 1, 10, false)
              == PalmFormulaAdmission.Writer,
        "palmformula: OFF single owner, big palm takeover");
    // ON: two far writers, third ignored, close beside
    // established ignored, close beside young admitted as
    // cluster candidate, big erases alongside.
    Check(PalmFormulaModule.Admit(true, false, false,
              false, 1, 200, false)
              == PalmFormulaAdmission.Writer
          && PalmFormulaModule.Admit(true, false, false,
              false, 2, 200, false)
              == PalmFormulaAdmission.Ignored
          && PalmFormulaModule.Admit(true, false, false,
              false, 1, 30, false)
              == PalmFormulaAdmission.Ignored
          && PalmFormulaModule.Admit(true, false, false,
              false, 1, 30, true)
              == PalmFormulaAdmission.Writer
          && PalmFormulaModule.Admit(true, false, true,
              false, 2, 10, false)
              == PalmFormulaAdmission.PalmEraser,
        "palmformula: ON two-writer cap, close rule, palm");
}

// RawHidPalmLogic (2026-12-27): auto board-type decision,
// raw palm thresholds, lift/hysteresis/timeout tracker,
// uncertain = cluster fallback (never a guessed eraser).
{
    // Explicit mode wins over name, caps and observed.
    Check(RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Ir, "Capacitive Touch", 200, 200, 0)
              == BoardKind.Ir
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Capacitive, "Infrared Board",
              5000, 5000, 900)
              == BoardKind.Capacitive
          && RawHidPalmLogic.DecideBoardKindDetailed(
              BoardTypeMode.Ir, null, 0, 0, 0).Source
              == BoardKindSource.Mode,
        "rawpalm: explicit mode wins over all evidence");
    // Strong name hints only; brands alone prove nothing
    // (they ship both kinds), device paths prove nothing.
    Check(RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, "Infrared Touch Board", 0, 0, 0)
              == BoardKind.Ir
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, "IR Touch Screen", 0, 0, 0)
              == BoardKind.Ir
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, "Capacitive Digitizer", 0, 0, 0)
              == BoardKind.Capacitive
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, "PCAP touch", 0, 0, 0)
              == BoardKind.Capacitive
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, "Seewo HiteVision CVTE", 0, 0, 0)
              == BoardKind.Unknown
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto,
              @"\\?\HID#VID_1234&PID_5678&MI_00#7&abc", 0, 0, 0)
              == BoardKind.Unknown
          && RawHidPalmLogic.DecideBoardKindDetailed(
              BoardTypeMode.Auto, "Infrared Board", 0, 0, 0).Source
              == BoardKindSource.Name,
        "rawpalm: strong name hints, brands/paths ignored");
    // Caps logical-max heuristic boundaries.
    Check(RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, null, 601, 0, 0) == BoardKind.Ir
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, null, 0, 5000, 0) == BoardKind.Ir
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, null, 600, 600, 0)
              == BoardKind.Capacitive
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, null, 159, 0, 0)
              == BoardKind.Capacitive
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, null, 158, 158, 0)
              == BoardKind.Unknown
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, null, 0, 0, 0)
              == BoardKind.Unknown
          && RawHidPalmLogic.DecideBoardKindDetailed(
              BoardTypeMode.Auto, null, 1000, 0, 0).Source
              == BoardKindSource.Caps,
        "rawpalm: caps >600 IR, 159..600 capacitive, else unknown");
    // Audit: observed width never decides (monotonic flip);
    // it is a log hint only, kind stays stable all session.
    Check(RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, null, 0, 0, 301)
              == BoardKind.Unknown
          && RawHidPalmLogic.DecideBoardKind(
              BoardTypeMode.Auto, null, 158, 0, 500)
              == BoardKind.Unknown
          && RawHidPalmLogic.ObservedKindHint(301)
              == BoardKind.Ir
          && RawHidPalmLogic.ObservedKindHint(150)
              == BoardKind.Unknown,
        "audit: observed max cannot flip board kind");
    Check(RawHidPalmLogic.MayDriveEraser(
              BoardTypeMode.Auto, BoardKind.Ir, false)
          && RawHidPalmLogic.MayDriveEraser(
              BoardTypeMode.Auto, BoardKind.Capacitive, false)
          && !RawHidPalmLogic.MayDriveEraser(
              BoardTypeMode.Auto, BoardKind.Unknown, false)
          && RawHidPalmLogic.MayDriveEraser(
              BoardTypeMode.Ir, BoardKind.Ir, false)
          && RawHidPalmLogic.MayDriveEraser(
              BoardTypeMode.Capacitive,
              BoardKind.Capacitive, false)
          && RawHidPalmLogic.MayDriveEraser(
              BoardTypeMode.Ir, BoardKind.Ir,
              multiTouchActive: true)
          && !RawHidPalmLogic.MayDriveEraser(
              BoardTypeMode.Ir, BoardKind.Unknown, false),
        "trial: Auto auto-detect drives, multitouch does not gate palm");
    // Trial7: young landing stroke discarded on raw palm
    // convert; established ink commits, never cancelled.
    Check(RawHidPalmLogic.StrokeActionOnRawPalm(
              true, false, strokeAgeMs: 100)
              == RawHidPalmLogic.RawPalmStrokeAction
                  .DiscardTouchStroke
          && RawHidPalmLogic.StrokeActionOnRawPalm(
              false, true, strokeAgeMs: 100)
              == RawHidPalmLogic.RawPalmStrokeAction
                  .DiscardDragStroke
          && RawHidPalmLogic.StrokeActionOnRawPalm(
              true, false, strokeAgeMs: 2000)
              == RawHidPalmLogic.RawPalmStrokeAction
                  .CommitTouchStroke
          && RawHidPalmLogic.StrokeActionOnRawPalm(
              false, true, strokeAgeMs: 2000)
              == RawHidPalmLogic.RawPalmStrokeAction
                  .CommitDragStroke
          && RawHidPalmLogic.StrokeActionOnRawPalm(
              false, false, strokeAgeMs: 100)
              == RawHidPalmLogic.RawPalmStrokeAction.None,
        "trial7: raw palm discards young landing stroke, commits established");
    // Trial7: cluster trigger only as no-size fallback.
    Check(RawHidPalmLogic.ClusterTriggerAllowed(
              hidSizeDrivesEraser: false)
          && !RawHidPalmLogic.ClusterTriggerAllowed(
              hidSizeDrivesEraser: true),
        "trial7: HID size drives = cluster inert, single big contact only");
    // Trial7: EMA centroid step.
    var ema1 = PalmLogic.SmoothCentroid(0, 0, 100, 50);
    Check(Math.Abs(ema1.X - 75) < 0.001
          && Math.Abs(ema1.Y - 37.5) < 0.001
          && PalmLogic.SmoothCentroid(10, 10, 10, 10)
              == (10.0, 10.0),
        "trial9: palm centroid EMA 0.75 toward raw centre (tighter tracking)");
    Check(RawHidPalmLogic.IsReportBufferValid(100, 24, 16, 4)
          && !RawHidPalmLogic.IsReportBufferValid(90, 24, 16, 4)
          && !RawHidPalmLogic.IsReportBufferValid(
              100000, 24, 0xFFFFFFFF, 0xFFFFFFFF)
          && !RawHidPalmLogic.IsReportBufferValid(100, 24, 0, 4)
          && !RawHidPalmLogic.IsReportBufferValid(100, 24, 16, 0)
          && !RawHidPalmLogic.IsReportBufferValid(
              1000000, 24, 8192, 2)
          && !RawHidPalmLogic.IsReportBufferValid(
              1000000, 24, 16, 100),
        "audit: raw HID report buffer bounds-checked");
    Check(RawHidPalmLogic.LargestContact(new[]
              { (1, 400.0, 10.0), (2, 10.0, 500.0) })
              == (10.0, 500.0)
          && RawHidPalmLogic.LargestContact(new[]
              { (1, 100.0, 0.0), (2, 0.0, 90.0) })
              == (100.0, 0.0)
          && RawHidPalmLogic.LargestContact(
              Array.Empty<(int, double, double)>()) == (0.0, 0.0),
        "audit: width/height paired per contact");
    // Uncertain fallback: no evidence, source named, and a
    // capacitive-sized value never erases while unknown.
    var uncertain = RawHidPalmLogic.DecideBoardKindDetailed(
        BoardTypeMode.Auto, null, 0, 0, 200);
    Check(uncertain.Kind == BoardKind.Unknown
          && uncertain.Source
              == BoardKindSource.UncertainFallback
          && !RawHidPalmLogic.IsPalm(
              BoardKind.Unknown, 200, 200)
          && !RawHidPalmLogic.IsPalm(
              BoardKind.Unknown, 9999, 9999)
          && RawHidPalmLogic.SourceName(uncertain.Source)
              == "uncertain-fallback"
          && RawHidPalmLogic.BoardTypeName(BoardKind.Ir) == "ir"
          && RawHidPalmLogic.BoardTypeName(BoardKind.Capacitive)
              == "capacitive"
          && RawHidPalmLogic.BoardTypeName(BoardKind.Unknown)
              == "unknown",
        "rawpalm: uncertain board never raw-erases (fallback)");
    // Thresholds in their own family + cursor constants.
    Check(RawHidPalmLogic.IsPalm(BoardKind.Ir, 268, 160)
          && RawHidPalmLogic.IsPalm(BoardKind.Ir, 88, 289)
          && RawHidPalmLogic.IsPalm(BoardKind.Ir, 200, 34)
          && !RawHidPalmLogic.IsPalm(BoardKind.Ir, 150, 150)
          && !RawHidPalmLogic.IsPalm(BoardKind.Ir, 110, 110)
          && RawHidPalmLogic.IsPalm(
              BoardKind.Capacitive, 159, 10)
          && !RawHidPalmLogic.IsPalm(
              BoardKind.Capacitive, 158, 158)
          && !RawHidPalmLogic.IsPalm(BoardKind.Ir, 0, 0)
          && RawHidPalmLogic.EraserCursorWidth == 90
          && RawHidPalmLogic.EraserCursorHeight == 135,
        "rawpalm: IR >150, capacitive >158, cursor 90x135");

    // Tracker: on at first palm report, repeat no change,
    // below-threshold flicker keeps palm (Fix6 hold), only
    // sustained below-threshold ends it.
    var tracker = new RawPalmTracker();
    Check(tracker.Observe(BoardKind.Ir, 100, 100, 1, 0)
              == (false, false)
          && tracker.Observe(BoardKind.Ir, 400, 100, 3, 10)
              == (true, true)
          && tracker.Observe(BoardKind.Ir, 420, 100, 3, 20)
              == (true, false)
          && tracker.Observe(BoardKind.Ir, 100, 100, 3, 30)
              == (true, false)
          && tracker.Observe(BoardKind.Ir, 400, 100, 3, 40)
              == (true, false)
          && tracker.Observe(BoardKind.Ir, 100, 100, 2, 50)
              == (true, false)
          && tracker.Observe(BoardKind.Ir, 90, 90, 1, 60)
              == (true, false)
          && tracker.Observe(BoardKind.Ir, 90, 90, 1, 600)
              == (false, true)
          && !tracker.PalmActive,
        "rawpalm tracker: hysteresis, sustained below ends");
    // Lift: flicker zero held, sustained zero ends; one
    // zero then silence ends via Tick after the hold.
    Check(tracker.Observe(BoardKind.Capacitive, 200, 50, 2, 1000)
              == (true, true)
          && tracker.Observe(BoardKind.Capacitive, 200, 50, 0, 1010)
              == (true, false)
          && tracker.Observe(BoardKind.Capacitive, 200, 50, 0, 1200)
              == (false, true)
          && tracker.Observe(BoardKind.Capacitive, 200, 50, 2, 1300)
              == (true, true)
          && tracker.Observe(BoardKind.Capacitive, 0, 0, 2, 1310)
              == (true, false)
          && tracker.Tick(1500) == (false, true),
        "rawpalm tracker: lift hold, sustained/silent zero ends");
    // Silence timeout (Fix6 800 ms): gap held, then ends; a
    // size-less report with contacts refreshes the clock.
    Check(tracker.Observe(BoardKind.Ir, 400, 100, 3, 2000)
              == (true, true)
          && tracker.Tick(2800) == (true, false),
        "rawpalm tracker: timeout not yet at 800ms");
    tracker.NoteReport(2750);
    Check(tracker.Tick(3550) == (true, false)
          && tracker.Tick(3551) == (false, true)
          && tracker.Tick(9999) == (false, false),
        "rawpalm tracker: NoteReport refreshes, >800ms ends");
    // Unknown kind never activates; Reset reports wasActive.
    Check(tracker.Observe(BoardKind.Unknown, 9999, 9999, 5, 4000)
              == (false, false)
          && !tracker.Reset()
          && tracker.Observe(BoardKind.Ir, 400, 100, 3, 4010)
              == (true, true)
          && tracker.Reset() && !tracker.PalmActive,
        "rawpalm tracker: unknown inert, reset reports state");
    // Audit: endless size-less reports cannot keep palm
    // alive past the extension cap after the last sized one.
    var capped = new RawPalmTracker();
    capped.Observe(BoardKind.Ir, 400, 100, 3, 10000);
    for (long t = 10100; t <= 20000; t += 100)
        capped.NoteReport(t);
    Check(capped.Tick(10000
              + RawPalmTracker.NoteReportMaxExtensionMs
              + RawHidPalmLogic.LiftTimeoutMs)
              == (true, false)
          && capped.Tick(10000
              + RawPalmTracker.NoteReportMaxExtensionMs
              + RawHidPalmLogic.LiftTimeoutMs + 1)
              == (false, true),
        "audit: NoteReport refresh capped");
}


// ----- Item 2: wet-ink segment rendering -----
{
    // Segment dirty bounds: ribbon edges + AA pad, scaled.
    var lefts = new List<(double, double)> { (10, 20), (110, 20) };
    var rights = new List<(double, double)> { (10, 30), (110, 30) };
    var dirty = WetInkSegmentLogic.BoundsOf(lefts, rights);
    Check(dirty.X == 9 && dirty.Y == 19
          && dirty.Width == 102 && dirty.Height == 12,
        "wetink: segment dirty bounds from edge chains");
    Check(WetInkSegmentLogic.BoundsOf(
              new List<(double, double)>(),
              new List<(double, double)>()).IsEmpty,
        "wetink: empty segment has empty dirty rect");
    var capsule = WetInkSegmentLogic.CapsuleBounds(
        100, 100, 200, 100, 20);
    Check(capsule.X == 80 && capsule.Width == 140
          && capsule.Height == 40,
        "wetink: eraser capsule dirty bounds");
    double frac = WetInkSegmentLogic.DirtyFraction(
        dirty.Scaled(2), 1920, 1080);
    Check(frac > 0 && frac < 0.01,
        "wetink: one segment dirties a small canvas fraction");
    Check(WetInkSegmentLogic.DirtyFraction(dirty, 0, 0) == 0,
        "wetink: dirty fraction safe on zero canvas");

    // Emission policy identical on page/screen/multitouch:
    // WetInk numbers pinned equal to ScreenLiveInkLogic.
    foreach (var profile in Enum.GetValues<InkProfile>())
    foreach (bool pressure in new[] { false, true })
    foreach (double w in new[] { 1.0, 2.0, 14.0, 30.0 })
        Check(WetInkSegmentLogic.HoldbackArc(w, profile, pressure)
              == ScreenLiveInkLogic.HoldbackArc(w, profile, pressure),
            $"wetink: holdback matches screen w={w} p={pressure}");
    Check(WetInkSegmentLogic.MinBatchArc(true)
          == ScreenLiveInkLogic.MinBatchArc(true)
          && WetInkSegmentLogic.MinBatchArc(false)
          == ScreenLiveInkLogic.MinBatchArc(false),
        "wetink: min batch matches screen");
    var cum = Enumerable.Range(1, 40).Select(i => i * 4.0).ToList();
    foreach (double tip in new[] { 0.0, 20.0, 60.0, 160.0, 500.0 })
    foreach (bool hl in new[] { false, true })
        Check(WetInkSegmentLogic.EmitCount(cum, tip,
                  WetInkSegmentLogic.HoldbackArc(14,
                      InkProfile.Standard, false),
                  WetInkSegmentLogic.MinBatchArc(hl), 240)
              == ScreenLiveInkLogic.EmitCount(cum, tip,
                  ScreenLiveInkLogic.HoldbackArc(14,
                      InkProfile.Standard, false),
                  ScreenLiveInkLogic.MinBatchArc(hl), 240),
            $"wetink: emit count matches screen tip={tip} hl={hl}");
    // No-full-redraw policy: a long stroke emits many small
    // segments, each dirty rect far below canvas area, and
    // the tip window stays bounded by the holdback.
    {
        double arc = 0; int segments = 0; double maxDirty = 0;
        var pending = new List<double>();
        for (int i = 0; i < 2000; i++)
        {
            arc += 3; pending.Add(arc);
            // cumArc is relative to the anchor: rebuild cheaply
            var rel = pending.Select(v => v - (arc - pending.Count * 3.0)).ToList();
            int emit = WetInkSegmentLogic.EmitCount(rel,
                pending.Count * 3.0,
                WetInkSegmentLogic.HoldbackArc(2,
                    InkProfile.Standard, true),
                WetInkSegmentLogic.MinBatchArc(false), 240);
            if (emit > 0)
            {
                segments++;
                double segArc = rel[emit - 1];
                maxDirty = Math.Max(maxDirty,
                    WetInkSegmentLogic.DirtyFraction(
                        new WetInkSegmentLogic.SegmentRect(
                            0, 0, segArc, 6), 1920, 1080));
                pending.RemoveRange(0, emit);
            }
        }
        Check(segments > 50,
            $"wetink: long stroke splits into segments ({segments})");
        Check(maxDirty < 0.05,
            "wetink: no segment dirties the whole canvas");
        Check(pending.Count < 240,
            "wetink: tip window stays bounded");
    }

    // Group opacity: pen opaque, highlighter alpha applied
    // once at the group, segments always opaque.
    Check(WetInkSegmentLogic.SegmentBrushAlpha == 255,
        "wetink: segment brush always opaque");
    Check(WetInkSegmentLogic.GroupOpacity(false, 128, 0.5) == 1.0,
        "wetink: pen group opacity 1");
    Check(Math.Abs(WetInkSegmentLogic.GroupOpacity(
              true, 255, HighlighterModule.Opacity)
          - HighlighterModule.Opacity) < 1e-9,
        "wetink: highlighter group opacity = committed alpha");
    Check(Math.Abs(WetInkSegmentLogic.GroupOpacity(
              true, 128, 0.55) - 128 / 255.0 * 0.55) < 1e-9,
        "wetink: highlighter colour alpha x opacity once");
    Check(WetInkSegmentLogic.MaxSegmentVisuals == 160,
        "wetink: segment visuals bake at 160");

    // Writing path vs UI work: heavy work defers while ink
    // is active; ink/eraser/toolbar press never defer.
    foreach (var kind in Enum.GetValues<WetInkSegmentLogic.UiWorkKind>())
        Check(!WetInkSegmentLogic.ShouldDeferUiWork(kind, false),
            $"wetink: no deferral when idle {kind}");
    Check(!WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.InkRender, true)
          && !WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.ErasePreview, true)
          && !WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.ToolPress, true),
        "wetink: ink/eraser/toolbar press never deferred");
    Check(WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.PolishApply, true)
          && WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.Autosave, true)
          && WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.Thumbnails, true)
          && WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.PageRender, true)
          && WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.ChromeSync, true)
          && WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.Persistence, true),
        "wetink: heavy UI work defers while writing");

    // Stats evidence: counters + summary, full redraws 0.
    var stats = new WetInkSegmentStats();
    stats.RecordSegment(dirty.Scaled(2), 1920, 1080);
    stats.RecordTip(dirty, 1920, 1080);
    string summary = stats.Summary("page", "Highlighter");
    Check(stats.Segments == 1 && stats.TipRedraws == 1
          && stats.FullRedraws == 0
          && summary.Contains("segments=1")
          && summary.Contains("fullRedraws=0")
          && summary.Contains("dirtyMaxPct="),
        "wetink: stats summary carries segment evidence");
    stats.Reset();
    Check(!stats.HasEvidence && stats.Segments == 0,
        "wetink: stats reset between strokes");
}


// ----- Foundation interface layer (item 3) -----
{
    // Registry: lazy factory, singleton, missing, replace.
    var reg = new AhsAnnotate.Foundation.ServiceRegistry();
    int built = 0;
    reg.Register<AhsAnnotate.Foundation.ITouchPalmService>(
        () => { built++; return new AhsAnnotate.Foundation.TouchPalmService(); });
    Check(built == 0 && reg.IsRegistered<AhsAnnotate.Foundation.ITouchPalmService>(),
        "foundation: register constructs nothing (lazy factory)");
    Check(reg.RegisteredNames.Count == 1
          && reg.RegisteredNames[0] == "ITouchPalmService",
        "foundation: registered names listed without constructing");
    var palm1 = reg.Resolve<AhsAnnotate.Foundation.ITouchPalmService>();
    var palm2 = reg.Resolve<AhsAnnotate.Foundation.ITouchPalmService>();
    Check(built == 1 && ReferenceEquals(palm1, palm2),
        "foundation: resolve constructs once, singleton after");
    Check(!reg.TryResolve<AhsAnnotate.Foundation.IDockService>(out var missing)
          && missing == null,
        "foundation: TryResolve missing returns false/null");
    bool threw = false;
    try { reg.Resolve<AhsAnnotate.Foundation.IDockService>(); }
    catch (InvalidOperationException) { threw = true; }
    Check(threw, "foundation: Resolve missing throws clearly");

    // Pure defaults: every interface resolves, contracts match
    // the static modules they adapt (behaviour identical).
    var pure = new AhsAnnotate.Foundation.ServiceRegistry();
    AhsAnnotate.Foundation.FoundationPureDefaults.Register(pure);
    AhsAnnotate.Foundation.FoundationPurePlatformDefaults.Register(pure);
    // 15 (item 3) + cache cleanup + UHD resources (item 4)
    // + memory pressure (item 5).
    Check(pure.RegisteredNames.Count == 18,
        $"foundation: 18 pure/platform services registered ({pure.RegisteredNames.Count})");
    var palm = pure.Resolve<AhsAnnotate.Foundation.ITouchPalmService>();
    Check(palm.IsBigTouch(PalmFormulaPath.Wpf, 55, 82)
          == PalmFormulaModule.IsBigTouch(PalmFormulaPath.Wpf, 55, 82)
          && palm.IsBigTouch(PalmFormulaPath.IrRaw, 301, 0)
          && !palm.IsBigTouch(PalmFormulaPath.UnknownRaw, 999, 999)
          && palm.EraserCursorWidth == 90 && palm.EraserCursorHeight == 135
          && palm.Admit(false, false, false, false, 1, -1, false)
             == PalmFormulaAdmission.Ignored,
        "foundation: touch/palm contract = PalmFormulaModule");
    var ink = pure.Resolve<AhsAnnotate.Foundation.IInkEngineService>();
    Check(ink.SegmentBrushAlpha == 255 && ink.MaxSegmentVisuals == 160
          && ink.DeferredUiRetryMs == WetInkSegmentLogic.DeferredUiRetryMs
          && ink.GroupOpacity(true, 255, HighlighterModule.Opacity)
             == WetInkSegmentLogic.GroupOpacity(true, 255, HighlighterModule.Opacity)
          && ink.EmitCount(new List<double> { 10, 30, 60 }, 100, 12, 12, 240)
             == WetInkSegmentLogic.EmitCount(new List<double> { 10, 30, 60 }, 100, 12, 12, 240)
          && ink.ShouldDeferUiWork(WetInkSegmentLogic.UiWorkKind.Autosave, true)
          && !ink.ShouldDeferUiWork(WetInkSegmentLogic.UiWorkKind.InkRender, true),
        "foundation: ink engine contract = WetInkSegmentLogic");
    var bufA = new InkSampleBuffer(); var bufB = new InkSampleBuffer();
    ink.WriteSegmentSamples(new InkPoint(0, 0), new InkPoint(50, 10),
                            new InkPoint(100, 0), true, bufA);
    InkCore.WriteSegmentSamples(new InkPoint(0, 0), new InkPoint(50, 10),
                                new InkPoint(100, 0), true, bufB);
    Check(bufA.Count == bufB.Count && bufA.Count > 0
          && bufA[bufA.Count - 1].X == bufB[bufB.Count - 1].X,
        "foundation: ink sampler contract = InkCore");
    var geo = pure.Resolve<AhsAnnotate.Foundation.IGeometryService>();
    Check(geo.Distance(0, 0, 3, 4) == 5
          && geo.SnapAngleDeg(44) == GeometryMath.SnapAngleDeg(44)
          && geo.CompassArcPoints(0, 0, 100, 0, Math.PI).Count
             == GeometryMath.CompassArcPoints(0, 0, 100, 0, Math.PI).Count
          && geo.PtToCm(72) == GeometryMath.PtToCm(72),
        "foundation: geometry contract = GeometryMath");
    var shapeSvc = pure.Resolve<AhsAnnotate.Foundation.IShapeGeometryService>();
    var rect = new Stroke
    {
        Kind = ShapeKind.Rectangle,
        Points = { new InkPoint(10, 20), new InkPoint(110, 80) }
    };
    Check(shapeSvc.Bounds(rect) == ShapeGeometry.Bounds(rect)
          && shapeSvc.HitTest(rect, 60, 50, 2)
          && shapeSvc.SnapshotPoints(rect).Count == 2,
        "foundation: shape geometry contract = ShapeGeometry");
    var screen = pure.Resolve<AhsAnnotate.Foundation.IScreenAnnotateService>();
    Check(screen.ScreenshotFileName(new DateTime(2026, 12, 27, 1, 2, 3))
             == "screen-annotate-20261227-010203.png"
          && screen.ClampBubble(-5, 9999, 68, 0, 0, 1920, 1080)
             == ScreenInkLogic.ClampBubble(-5, 9999, 68, 0, 0, 1920, 1080)
          && screen.IsUsableFreeRect(20, 20)
          && !screen.IsUsableFreeRect(5, 20),
        "foundation: screen annotate contract = ScreenInkLogic/FreeScreenshot");
    var dock = pure.Resolve<AhsAnnotate.Foundation.IDockService>();
    Check(dock.MaxTotalScale == DockLogic.MaxTotalScale
          && dock.TotalScale(1.14, 0, false)
             == DockLogic.TotalScale(1.14, 0, false)
          && dock.ThicknessLabel(2) == "2 pt"
          && dock.DecideToolTap(ToolKind.Pen, ToolKind.Pen,
                 GeoToolKind.None, true, false).OpenPopoverOnly,
        "foundation: dock contract = DockLogic/ToolbarSelection");

    // Lazy packs: resolving subject service + General list
    // loads no SubjectShapes/Pptx/ScreenUi assembly.
    var subject = pure.Resolve<AhsAnnotate.Foundation.ISubjectShapesService>();
    Check(subject.List(ClassType.General).Count == 0
          && !subject.IsLoaded,
        "foundation: subject General list loads no pack");
    var loadedNames = AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetName().Name).ToHashSet();
    Check(!loadedNames.Contains("AnyInk.SubjectShapes")
          && !loadedNames.Contains("AnyInk.Pptx")
          && !loadedNames.Contains("AnyInk.ScreenUi"),
        "foundation: registry loads no lazy PPTX/SubjectShapes/ScreenUi");

    // Clipboard singleton contract through the registry.
    var clip = pure.Resolve<AhsAnnotate.Foundation.IClipboardService>();
    var clipStroke = new Stroke
    {
        Points = { new InkPoint(100, 100), new InkPoint(160, 140) }
    };
    Check(clip.Copy(new[] { clipStroke }, "page-a") == 1 && clip.HasInk
          && clip.Paste("page-a", 960, 540).Count == 1,
        "foundation: clipboard copy/paste through service");
    clip.Clear();
    Check(!clip.HasInk && clip.Count == 0,
        "foundation: clipboard clear through service");

    // Session contract (pure decisions, no file I/O).
    var session = pure.Resolve<AhsAnnotate.Foundation.ISessionService>();
    Check(session.NeedsRecovery(null) == SessionStore.NeedsRecovery(null)
          && session.RestorableTabs(null).Count == 0
          && session.IsBlankSyntheticPath(null)
             == SessionStore.IsBlankSyntheticPath(null),
        "foundation: session contract = SessionStore");

    // Fakes replace real registrations (consumer contract):
    // a consumer resolving IDiagnosticsService gets the fake.
    var fakeDiag = new FakeDiagnostics();
    pure.RegisterInstance<AhsAnnotate.Foundation.IDiagnosticsService>(fakeDiag);
    AhsAnnotate.Foundation.AnyInkServices.Install(pure);
    AhsAnnotate.Foundation.AnyInkServices
        .Resolve<AhsAnnotate.Foundation.IDiagnosticsService>()
        .Log("foundation-test", "hello");
    Check(fakeDiag.Lines.Count == 1
          && fakeDiag.Lines[0] == "foundation-test:hello",
        "foundation: fake diagnostics replaces real via registry");
    var fakeSettings = new FakeSettings();
    pure.RegisterInstance<AhsAnnotate.Foundation.ISettingsService>(fakeSettings);
    Check(AhsAnnotate.Foundation.AnyInkServices
            .Resolve<AhsAnnotate.Foundation.ISettingsService>()
            .LoadClockEnabled(),
        "foundation: fake settings replaces real via registry");
}



// ----- Item 4: cache timer cleanup + UHD resource separation -----
{
    var now = new DateTime(2026, 12, 27, 19, 0, 0,
                           DateTimeKind.Utc);
    CacheCleanupLogic.CacheEntry E(
        string id, CacheCleanupLogic.CacheKind kind, long bytes,
        double ageMinutes, int distance, bool pinned = false) =>
        new(id, kind, bytes,
            now.AddMinutes(-ageMinutes), distance, pinned);

    // Clear budgets, one path on every PC.
    Check(CacheCleanupLogic.PageBudget.MaxBytes == 64 * CacheCleanupLogic.MiB
          && CacheCleanupLogic.PageBudget.MaxCount == 3
          && CacheCleanupLogic.PreviewBudget.MaxBytes == 16 * CacheCleanupLogic.MiB
          && CacheCleanupLogic.PreviewBudget.MaxCount == 2
          && CacheCleanupLogic.ThumbnailBudget.MaxBytes == 24 * CacheCleanupLogic.MiB
          && CacheCleanupLogic.ThumbnailBudget.MaxCount == 150
          && CacheCleanupLogic.DiskPptxBudget.MaxBytes == 512 * CacheCleanupLogic.MiB
          && CacheCleanupLogic.DiskPptxBudget.MaxCount == 20
          && CacheCleanupLogic.TimerIntervalMs == 30_000
          && CacheCleanupLogic.BitmapBytes(100, 50) == 20_000
          && CacheCleanupLogic.BitmapBytes(0, 50) == 0,
        "cache: clear byte/count budgets + 60s timer");
    Check(CacheCleanupLogic.ShouldLogRun(1, 1)
          && !CacheCleanupLogic.ShouldLogRun(1, 0)
          && !CacheCleanupLogic.ShouldLogRun(9, 0)
          && CacheCleanupLogic.ShouldLogRun(10, 0),
        "cache: diagnostics log throttled (evictions or every 10 runs)");

    // Defer while writing (WetInk policy), never when idle.
    Check(WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.CacheCleanup, true)
          && !WetInkSegmentLogic.ShouldDeferUiWork(
              WetInkSegmentLogic.UiWorkKind.CacheCleanup, false)
          && CacheCleanupLogic.ShouldDeferCleanup(true, false)
          && !CacheCleanupLogic.ShouldDeferCleanup(false, false)
          && CacheCleanupLogic.ShouldDeferCleanup(false, true),
        "cache: cleanup defers while ink active / closing, runs idle");

    // Byte budget: farthest-from-current evicted first, current
    // and neighbours pinned even though they hold most bytes.
    var pages = new List<CacheCleanupLogic.CacheEntry>
    {
        E("cur", CacheCleanupLogic.CacheKind.Page, 40, 1, 0, pinned: true),
        E("next", CacheCleanupLogic.CacheKind.Page, 40, 1, 1, pinned: true),
        E("prev", CacheCleanupLogic.CacheKind.Page, 40, 1, 1, pinned: true),
        E("far2", CacheCleanupLogic.CacheKind.Page, 30, 1, 2),
        E("far5", CacheCleanupLogic.CacheKind.Page, 30, 1, 5),
        E("far3", CacheCleanupLogic.CacheKind.Page, 30, 1, 3),
    };
    var byteBudget = new CacheCleanupLogic.CacheBudget(
        MaxBytes: 150, MaxCount: 0, MaxAge: TimeSpan.Zero,
        ProtectedRadius: 1);
    var plan = CacheCleanupLogic.PlanEvictions(
        pages, CacheCleanupLogic.CacheKind.Page, byteBudget, now);
    Check(plan.Select(e => e.Id).SequenceEqual(
              new[] { "far5", "far3" }),
        "cache: byte budget evicts farthest first, neighbours kept");
    var left = CacheCleanupLogic.Remaining(
        pages, CacheCleanupLogic.CacheKind.Page, plan);
    Check(left.Count == 4 && left.Bytes == 150,
        "cache: remaining count/bytes after plan");

    // Neighbour protection beats budget AND age: pinned entries
    // are never planned, even expired and alone over budget.
    var pinnedOnly = new List<CacheCleanupLogic.CacheEntry>
    {
        E("cur", CacheCleanupLogic.CacheKind.Page, 999, 9999, 0, pinned: true),
        E("next", CacheCleanupLogic.CacheKind.Page, 999, 9999, 1, pinned: true),
    };
    Check(CacheCleanupLogic.PlanEvictions(
              pinnedOnly, CacheCleanupLogic.CacheKind.Page,
              CacheCleanupLogic.PageBudget, now).Count == 0,
        "cache: current/neighbour never evicted (expired + over budget)");

    // Age: expired unpinned first, oldest first, under budget.
    var aged = new List<CacheCleanupLogic.CacheEntry>
    {
        E("fresh", CacheCleanupLogic.CacheKind.Preview, 10, 1, 2),
        E("old", CacheCleanupLogic.CacheKind.Preview, 10, 30, 2),
        E("older", CacheCleanupLogic.CacheKind.Preview, 10, 60, 2),
        E("pinnedOld", CacheCleanupLogic.CacheKind.Preview, 10, 60, 1, pinned: true),
    };
    var agePlan = CacheCleanupLogic.PlanEvictions(
        aged, CacheCleanupLogic.CacheKind.Preview,
        CacheCleanupLogic.PreviewBudget, now);
    Check(agePlan.Select(e => e.Id).SequenceEqual(
              new[] { "older", "old" }),
        "cache: age eviction oldest first, pinned neighbour kept");

    // Count budget + tie-breaks: same distance -> oldest access
    // first; other kinds in a mixed snapshot are ignored.
    var mixed = new List<CacheCleanupLogic.CacheEntry>
    {
        E("a", CacheCleanupLogic.CacheKind.Thumbnail, 10, 5, 9),
        E("b", CacheCleanupLogic.CacheKind.Thumbnail, 10, 50, 9),
        E("c", CacheCleanupLogic.CacheKind.Thumbnail, 10, 1, 9),
        E("other", CacheCleanupLogic.CacheKind.Page, 10, 500, 9),
    };
    var countPlan = CacheCleanupLogic.PlanEvictions(
        mixed, CacheCleanupLogic.CacheKind.Thumbnail,
        new CacheCleanupLogic.CacheBudget(0, 2, TimeSpan.Zero, 2),
        now);
    Check(countPlan.Select(e => e.Id).SequenceEqual(new[] { "b" }),
        "cache: count budget, oldest first on distance tie, kinds isolated");

    // Thumbnail load-time order preserved: farthest first.
    var thumbs = Enumerable.Range(0, 10).Select(i =>
        E("t" + i, CacheCleanupLogic.CacheKind.Thumbnail,
          100, 1, Math.Abs(i - 4), pinned: Math.Abs(i - 4) <= 2))
        .ToList();
    var thumbPlan = CacheCleanupLogic.PlanEvictions(
        thumbs, CacheCleanupLogic.CacheKind.Thumbnail,
        CacheCleanupLogic.ThumbnailBudget with
        { MaxBytes = 700, MaxAge = TimeSpan.Zero }, now);
    Check(thumbPlan.Select(e => e.Id).SequenceEqual(
              new[] { "t9", "t0", "t8" }),
        "cache: thumbnail eviction farthest-from-current first");

    // Disk cache cleanup through the Foundation service:
    // expired deck + count trim, young .tmp pinned, recent kept.
    var cacheSvc = new AhsAnnotate.Foundation.CacheCleanupService();
    string dir = Path.Combine(Path.GetTempPath(),
        "anyink-cache-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string oldDeck = Path.Combine(dir, "pptx8-0000000000000001.pdf");
        File.WriteAllBytes(oldDeck, new byte[100]);
        File.SetLastWriteTimeUtc(oldDeck, now.AddDays(-40));
        string youngTmp = Path.Combine(dir, "pptx8-0000000000000002.pdf.tmp");
        File.WriteAllBytes(youngTmp, new byte[100]);
        File.SetLastWriteTimeUtc(youngTmp, now.AddMinutes(-5));
        for (int i = 0; i < 22; i++)
        {
            string f = Path.Combine(dir, $"pptx8-{i + 16:x16}.pdf");
            File.WriteAllBytes(f, new byte[10]);
            File.SetLastWriteTimeUtc(f, now.AddDays(-i));
        }
        string notes = Path.Combine(dir, "teacher-notes.pdf");
        File.WriteAllBytes(notes, new byte[999]);
        File.SetLastWriteTimeUtc(notes, now.AddDays(-90));
        var (evicted, bytes) = cacheSvc.CleanupDiskCache(dir, now);
        Check(evicted == 4 && bytes == 130
              && !File.Exists(oldDeck)
              && File.Exists(youngTmp)
              && File.Exists(notes)
              && Directory.GetFiles(dir).Length == 21,
            "audit: disk cleanup pattern-only, tmp+notes kept");
        Check(cacheSvc.CleanupDiskCache(
                  Path.Combine(dir, "missing"), now) == (0, 0),
            "cache: disk cleanup missing dir is a no-op");
    }
    finally { Directory.Delete(dir, recursive: true); }

    // UHD selection: panel resolution only, strict threshold.
    Check(!UhdResourceLogic.IsUhdPanel(1920, 1080)
          && !UhdResourceLogic.IsUhdPanel(2560, 1440)
          && !UhdResourceLogic.IsUhdPanel(3440, 1440)
          && !UhdResourceLogic.IsUhdPanel(3840, 1600)
          && !UhdResourceLogic.IsUhdPanel(0, 0)
          && UhdResourceLogic.IsUhdPanel(3840, 2160)
          && UhdResourceLogic.IsUhdPanel(2160, 3840)
          && UhdResourceLogic.IsUhdPanel(4096, 2160)
          && UhdResourceLogic.IsUhdPanel(5120, 2880),
        "uhd: threshold 3840x2160 either orientation, panel only");
    Check(UhdResourceLogic.ShouldLoadUhdPack(3840, 2160, false, false)
          && !UhdResourceLogic.ShouldLoadUhdPack(1920, 1080, false, false)
          && !UhdResourceLogic.ShouldLoadUhdPack(3840, 2160, true, false)
          && !UhdResourceLogic.ShouldLoadUhdPack(3840, 2160, false, true),
        "uhd: load once, UHD panel only, no retry after failure");
    Check(UhdResourceLogic.IsLargeAsset("logo.png")
          && UhdResourceLogic.IsLargeAsset("icon.png")
          && UhdResourceLogic.IsLargeAsset("pdf-v3.ico")
          && !UhdResourceLogic.IsLargeAsset("creator.jpg")
          && !UhdResourceLogic.IsLargeAsset("AnyInk.ico")
          && !UhdResourceLogic.IsLargeAsset(null),
        "uhd: large assets are logos/icon/file-icons, creator stays default");

    // Default URI byte-identical to before the split; UHD URI
    // only for large asset + UHD panel + loaded pack.
    Check(UhdResourceLogic.AssetUriString("logo.png", false)
              == ResourceModule.AssetUriString("logo.png")
          && UhdResourceLogic.LogoUriString(true, false)
              == ResourceModule.AssetUriString("logo-dark.png")
          && UhdResourceLogic.AssetUriString("logo.png", true)
              == "pack://application:,,,/AnyInk.Resource.Uhd;"
                 + "component/Assets/logo.png"
          && !UhdResourceLogic.UseUhdPack("logo.png", 3840, 2160, false)
          && !UhdResourceLogic.UseUhdPack("logo.png", 1920, 1080, true)
          && !UhdResourceLogic.UseUhdPack("creator.jpg", 3840, 2160, true)
          && UhdResourceLogic.UseUhdPack("logo.png", 3840, 2160, true),
        "uhd: default URI unchanged, UHD URI gated on panel+loaded+large");

    // Panel size rides the profile for UHD selection +
    // diagnostics; budgets stay one-path identical.
    var uhdProfile = HardwareProfile.For(
        2, 4 * HardwareProfile.GiB, 8,
        displayWidthPx: 3840, displayHeightPx: 2160);
    var fhdProfile = HardwareProfile.For(
        2, 64 * HardwareProfile.GiB, 20,
        displayWidthPx: 1920, displayHeightPx: 1080);
    Check(uhdProfile.Describe().Contains("panel=3840x2160")
          && uhdProfile.Describe().Contains("(UHD)")
          && !fhdProfile.Describe().Contains("(UHD)")
          && uhdProfile.ThumbnailByteBudget
             == fhdProfile.ThumbnailByteBudget,
        "uhd: profile panel size for selection only, budgets identical");

    // Foundation services via registry: resolving + default
    // selection loads NO UHD assembly; UHD panel with the pack
    // absent (this test output) falls back to default URIs.
    var registry = new AhsAnnotate.Foundation.ServiceRegistry();
    AhsAnnotate.Foundation.FoundationCacheDefaults.Register(registry);
    var cleanup = registry.Resolve<
        AhsAnnotate.Foundation.ICacheCleanupService>();
    var uhd = registry.Resolve<
        AhsAnnotate.Foundation.IUhdResourceService>();
    Check(cleanup.BudgetFor(CacheCleanupLogic.CacheKind.Page)
              == CacheCleanupLogic.PageBudget
          && cleanup.ShouldDefer(true, false)
          && !uhd.IsLoaded && !uhd.LoadFailed
          && !uhd.EnsureForPanel(1920, 1080)
          && !uhd.IsLoaded
          && uhd.LogoUriString(false, 1920, 1080)
             == ResourceModule.AssetUriString("logo.png"),
        "uhd: default panel never loads pack, default logo URI");
    bool uhdLoaded = uhd.EnsureForPanel(3840, 2160);
    Check(uhdLoaded == uhd.IsLoaded
          && (uhd.IsLoaded
              ? uhd.LogoUriString(false, 3840, 2160).Contains(
                    "AnyInk.Resource.Uhd")
              : uhd.LoadFailed
                && uhd.LogoUriString(false, 3840, 2160)
                   == ResourceModule.AssetUriString("logo.png")),
        "uhd: UHD panel loads pack or falls back to default exactly");
    var loadedNames = AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetName().Name).ToHashSet();
    Check(uhd.IsLoaded
          == loadedNames.Contains("AnyInk.Resource.Uhd"),
        "uhd: IsLoaded matches actually-loaded assemblies (lazy proof)");
}


// ----- Item 5: memory/CPU logging + low-memory handling -----
// Simulated pressure only: real OOM cannot be forced safely.
{
    var now = new DateTime(2026, 12, 27, 20, 0, 0,
                           DateTimeKind.Utc);
    MemoryPressureLogic.ResourceSample Sample(
        double loadRatio, double committedRatio) => new(
        WorkingSetBytes: 500 * CacheCleanupLogic.MiB,
        PrivateBytes: 600 * CacheCleanupLogic.MiB,
        GcHeapBytes: 200 * CacheCleanupLogic.MiB,
        GcCommittedBytes: (long)(committedRatio * 1000),
        GcFragmentedBytes: 0,
        TotalAvailableBytes: 1000,
        MemoryLoadBytes: (long)(loadRatio * 1000),
        HighLoadThresholdBytes: 1000,
        CpuPercent: 12.5, CacheBytes: 64 * CacheCleanupLogic.MiB,
        FrameP95Ms: 16.7, Gen2Collections: 3);

    Check(MemoryPressureLogic.SampleIntervalMs == 45_000
          && MemoryPressureLogic.FirstSampleDelayMs == 30_000
          && MemoryPressureLogic.DeferredRetryMs == 5_000
          && MemoryPressureLogic.MaxInkDeferrals == 12,
        "memory: 45s sample, 30s first, 5s ink deferral coalesce");
    Check(MemoryPressureLogic.Classify(Sample(0.50, 0.40))
              == MemoryPressureLogic.PressureLevel.None
          && MemoryPressureLogic.Classify(Sample(0.80, 0.40))
              == MemoryPressureLogic.PressureLevel.Elevated
          && MemoryPressureLogic.Classify(Sample(0.50, 0.70))
              == MemoryPressureLogic.PressureLevel.Elevated
          && MemoryPressureLogic.Classify(Sample(0.90, 0.40))
              == MemoryPressureLogic.PressureLevel.High
          && MemoryPressureLogic.Classify(Sample(0.50, 0.85))
              == MemoryPressureLogic.PressureLevel.High
          && MemoryPressureLogic.Classify(Sample(0.97, 0.40))
              == MemoryPressureLogic.PressureLevel.Critical
          && MemoryPressureLogic.Classify(Sample(0.50, 0.95))
              == MemoryPressureLogic.PressureLevel.Critical
          && MemoryPressureLogic.Classify(Sample(0.79, 0.69))
              == MemoryPressureLogic.PressureLevel.None,
        "memory: thresholds load .80/.90/.97 committed .70/.85/.95");
    var noSignal = new MemoryPressureLogic.ResourceSample(
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1);
    Check(MemoryPressureLogic.Classify(noSignal)
              == MemoryPressureLogic.PressureLevel.None
          && MemoryPressureLogic.LoadRatio(noSignal) == -1,
        "memory: no signal never sheds");
    Check(MemoryPressureLogic.CpuPercent(-1, -1, 100, 1000, 4) == -1
          && Math.Abs(MemoryPressureLogic.CpuPercent(
                 0, 0, 1000, 10000, 4) - 2.5) < 0.001
          && MemoryPressureLogic.CpuPercent(0, 0, 999999, 1000, 4) == 100
          && MemoryPressureLogic.CpuPercent(500, 1000, 400, 2000, 4) == -1,
        "memory: cpu% of total capacity, clamped, unknown first");

    // Shed order + pinned protection via the item-4 planner.
    CacheCleanupLogic.CacheEntry E(
        string id, CacheCleanupLogic.CacheKind kind, long bytes,
        int distance, bool pinned = false) =>
        new(id, kind, bytes, now, distance, pinned);
    var entries = new List<CacheCleanupLogic.CacheEntry>
    {
        E("pvNear", CacheCleanupLogic.CacheKind.Preview, 10, 1, pinned: true),
        E("pvFar", CacheCleanupLogic.CacheKind.Preview, 10, 5),
        E("thCur", CacheCleanupLogic.CacheKind.Thumbnail, 10, 0, pinned: true),
        E("thFar", CacheCleanupLogic.CacheKind.Thumbnail, 10, 9),
        E("pgCur", CacheCleanupLogic.CacheKind.Page, 100, 0, pinned: true),
        E("pgNext", CacheCleanupLogic.CacheKind.Page, 100, 1),
        E("pgFar", CacheCleanupLogic.CacheKind.Page, 100, 4),
        E("disk1", CacheCleanupLogic.CacheKind.DiskPptx, 50, -1),
        E("diskTmp", CacheCleanupLogic.CacheKind.DiskPptx, 50, -1, pinned: true),
    };
    var elevated = MemoryPressureLogic.PlanShed(entries,
        MemoryPressureLogic.PressureLevel.Elevated, now);
    Check(elevated.Select(e => e.Id).SequenceEqual(new[] { "pvFar" }),
        "memory: elevated sheds preview only, pinned preview kept");
    var high = MemoryPressureLogic.PlanShed(entries,
        MemoryPressureLogic.PressureLevel.High, now);
    Check(high.Select(e => e.Id).SequenceEqual(
              new[] { "pvFar", "thFar" }),
        "memory: high sheds preview then thumbnail, page untouched");
    var critical = MemoryPressureLogic.PlanShed(entries,
        MemoryPressureLogic.PressureLevel.Critical, now);
    Check(critical.Select(e => e.Id).SequenceEqual(
              new[] { "pvFar", "thFar", "pgFar", "pgNext", "disk1" })
          && !critical.Any(e => e.Pinned),
        "memory: critical order preview>thumb>page neighbours>disk, pinned/current kept");
    Check(MemoryPressureLogic.PlanShed(entries,
              MemoryPressureLogic.PressureLevel.None, now).Count == 0
          && MemoryPressureLogic.ShedOrder(
                 MemoryPressureLogic.PressureLevel.Critical)
             .SequenceEqual(new[]
             {
                 CacheCleanupLogic.CacheKind.Preview,
                 CacheCleanupLogic.CacheKind.Thumbnail,
                 CacheCleanupLogic.CacheKind.Page,
                 CacheCleanupLogic.CacheKind.DiskPptx,
             }),
        "memory: none sheds nothing, shed order fixed");

    // Episode: warning deferred while writing, shown once idle.
    var tracker = new MemoryPressureLogic.PressureTracker();
    var d1 = tracker.Observe(
        MemoryPressureLogic.PressureLevel.High,
        inkActive: true, now);
    Check(d1.EpisodeStarted && d1.ShouldShed
          && !d1.ShowWarning && d1.WarningDeferred,
        "memory: high while writing sheds decision, warning deferred");
    var d2 = tracker.Observe(
        MemoryPressureLogic.PressureLevel.High,
        inkActive: true, now.AddSeconds(45));
    Check(!d2.ShouldShed && !d2.ShowWarning && d2.WarningDeferred,
        "memory: no repeat shed/warning inside interval while writing");
    var d3 = tracker.Observe(
        MemoryPressureLogic.PressureLevel.High,
        inkActive: false, now.AddSeconds(90));
    Check(d3.ShowWarning && !d3.WarningDeferred,
        "memory: deferred warning shown once when idle");
    var d4 = tracker.Observe(
        MemoryPressureLogic.PressureLevel.Critical,
        inkActive: false, now.AddSeconds(135));
    Check(d4.ShouldShed && !d4.ShowWarning,
        "memory: escalation sheds again, warning not repeated");
    // Hysteresis + recovery: one clear sample keeps episode,
    // second recovers once and resets warning for next episode.
    var d5 = tracker.Observe(
        MemoryPressureLogic.PressureLevel.None,
        inkActive: false, now.AddSeconds(180));
    Check(d5.Level == MemoryPressureLogic.PressureLevel.Critical
          && !d5.Recovered,
        "memory: one clear sample does not flap episode");
    var d6 = tracker.Observe(
        MemoryPressureLogic.PressureLevel.None,
        inkActive: false, now.AddSeconds(225));
    Check(d6.Level == MemoryPressureLogic.PressureLevel.None
          && d6.Recovered && tracker.Recoveries == 1
          && tracker.Episodes == 1 && tracker.WarningsShown == 1,
        "memory: recovery after two clear samples, counters exact");
    var d7 = tracker.Observe(
        MemoryPressureLogic.PressureLevel.High,
        inkActive: false, now.AddSeconds(270));
    Check(d7.EpisodeStarted && d7.ShowWarning && d7.ShouldShed,
        "memory: new episode warns/sheds again after recovery");

    // Repeat shed while pressure holds past the interval.
    var repeat = new MemoryPressureLogic.PressureTracker();
    repeat.Observe(MemoryPressureLogic.PressureLevel.Elevated,
                   false, now);
    Check(!repeat.Observe(
              MemoryPressureLogic.PressureLevel.Elevated,
              false, now.AddMinutes(4)).ShouldShed
          && repeat.Observe(
              MemoryPressureLogic.PressureLevel.Elevated,
              false, now.AddMinutes(6)).ShouldShed,
        "memory: repeat shed after 5min while pressure holds");

    // Allocation failure forces critical + shed even right
    // after a shed; warning still deferred while writing.
    var oom = new MemoryPressureLogic.PressureTracker();
    oom.Observe(MemoryPressureLogic.PressureLevel.Critical,
                false, now);
    var od = oom.NoteAllocationFailure(
        inkActive: true, now.AddSeconds(10));
    Check(od.Level == MemoryPressureLogic.PressureLevel.Critical
          && od.ShouldShed,
        "memory: allocation failure forces critical shed");
    var oom2 = new MemoryPressureLogic.PressureTracker();
    var od2 = oom2.NoteAllocationFailure(
        inkActive: true, now);
    Check(od2.EpisodeStarted && od2.ShouldShed
          && !od2.ShowWarning && od2.WarningDeferred
          && oom2.Observe(
                 MemoryPressureLogic.PressureLevel.Critical,
                 false, now.AddSeconds(45)).ShowWarning,
        "memory: allocation failure warning deferred to idle");

    // Sample line carries every required field.
    string line = MemoryPressureLogic.FormatSampleLine(
        Sample(0.91, 0.86),
        MemoryPressureLogic.PressureLevel.High, 7, 2);
    Check(line.Contains("sample=7") && line.Contains("deferred=2")
          && line.Contains("level=High") && line.Contains("ws=500MiB")
          && line.Contains("private=600MiB")
          && line.Contains("gcHeap=200MiB")
          && line.Contains("load=0.91")
          && line.Contains("committedRatio=0.86")
          && line.Contains("cpu=12.5%") && line.Contains("cache=64MiB")
          && line.Contains("frameP95=16.7ms"),
        "memory: sample line ws/private/heap/load/cpu/cache/frameP95");

    // Diagnostics summary carries last/peak + pressure counts.
    var stats = new DiagnosticsStats();
    stats.RecordFrame(16.7, inkActive: true, nowMs: 1000);
    Check(stats.FrameP95Ms > 0
          && stats.SummaryLine().Contains("mem samples=0"),
        "memory: frame p95 available, summary honest before samples");
    stats.RecordResource(Sample(0.91, 0.86),
        MemoryPressureLogic.PressureLevel.High);
    stats.RecordPressureEvent(true, true, true, false, 5, 12345);
    string summary = stats.SummaryText("header");
    Check(stats.SummaryLine().Contains("mem samples=1 level=High")
          && summary.Contains("[Memory/CPU]")
          && summary.Contains("episodes=1 sheds=1")
          && summary.Contains("shedEntries=5 shedBytes=12345")
          && summary.Contains("warnings=1 recoveries=0"),
        "memory: diagnostics-summary last/peak + pressure counters");

    // Foundation service via registry: real sample reads this
    // process, disk shed keeps young tmp, autosave untouched
    // (only the cache dir handed in is ever touched).
    var registry = new AhsAnnotate.Foundation.ServiceRegistry();
    AhsAnnotate.Foundation.FoundationMemoryDefaults.Register(registry);
    var memory = registry.Resolve<
        AhsAnnotate.Foundation.IMemoryPressureService>();
    var (realSample, realDecision) = memory.Sample(
        cacheBytes: 1024, frameP95Ms: 16.7, inkActive: false);
    Check(memory.Samples == 1
          && realSample.WorkingSetBytes > 0
          && realSample.GcHeapBytes > 0
          && realSample.CacheBytes == 1024
          && memory.FormatSampleLine(
                 realSample, realDecision.Level, 0)
             .Contains("sample=1"),
        "memory: service samples real process/GC via registry");
    string dir = Path.Combine(Path.GetTempPath(),
        "anyink-memory-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        string deck = Path.Combine(dir, "pptx8-00000000000000aa.pdf");
        File.WriteAllBytes(deck, new byte[100]);
        string tmp = Path.Combine(dir, "pptx8-00000000000000bb.pdf.tmp");
        File.WriteAllBytes(tmp, new byte[50]);
        File.SetLastWriteTimeUtc(tmp, now.AddMinutes(-5));
        string pinnedDeck = Path.Combine(
            dir, "pptx8-00000000000000cc.pdf");
        File.WriteAllBytes(pinnedDeck, new byte[70]);
        var (evicted, bytes) = memory.ShedDiskCache(
            dir, now, new[] { pinnedDeck });
        Check(evicted == 1 && bytes == 100
              && !File.Exists(deck) && File.Exists(tmp)
              && File.Exists(pinnedDeck),
            "audit: disk shed pattern-only, open deck pinned");
        Check(memory.ShedDiskCache(
                  Path.Combine(dir, "missing"), now) == (0, 0),
            "memory: disk shed missing dir is a no-op");
    }
    finally { Directory.Delete(dir, recursive: true); }
}


// ----- D3D ink surface policy + geometry -----
{
    Check(D3DInkLogic.Decide(false, 0, false, false).Mode
              == D3DInkLogic.InkSurfaceMode.D3D
          && D3DInkLogic.Decide(true, 2, false, false).Mode
              == D3DInkLogic.InkSurfaceMode.D3D,
        "trial3 d3d: fixed path every PC, no option no tier");
    Check(D3DInkLogic.Decide(true, 2, true, false).Reason
              == D3DInkLogic.FallbackReason.DeviceFailed
          && D3DInkLogic.Decide(true, 2, false, true).Reason
              == D3DInkLogic.FallbackReason.MultiTouchWriters
          && D3DInkLogic.Decide(true, 2, false, false, true).Reason
              == D3DInkLogic.FallbackReason.ScreenOverlay,
        "d3d: device-loss/multitouch/screen fall back");
    var (pw, ph, eff) = D3DInkLogic.SurfaceSize(1280, 720, 3.0);
    Check(pw == 3840 && ph == 2160 && Math.Abs(eff - 3) < 1e-9,
        "d3d: 4K board surface at full DPI scale");
    var (cw, ch, ceff) = D3DInkLogic.SurfaceSize(3840, 2160, 3.0);
    Check((long)cw * ch <= D3DInkLogic.MaxSurfacePixels
          && ceff < 3.0 && cw > 0 && ch > 0,
        "d3d: oversized surface capped to pixel budget");
    Check(D3DInkLogic.SurfaceSize(0, 0, 0).PixelWidth >= 1,
        "d3d: degenerate size never zero");
    var strip = D3DInkLogic.RibbonStrip(
        new List<(double, double)> { (0, 0), (10, 1), (20, 0), (30, 1) },
        new List<(double, double)> { (0, 4), (10, 5), (20, 4), (30, 5) });
    Check(strip.Count >= 8 && strip.Count % 2 == 0
          && strip[0] == (0, 0) && strip[1] == (0, 4),
        "d3d: ribbon strip alternates exact edge endpoints");
    Check(D3DInkLogic.RibbonStrip(
              new List<(double, double)> { (0, 0) },
              new List<(double, double)> { (0, 4), (1, 4) })
              .Count == 0,
        "d3d: degenerate ribbon draws nothing");
    // Trial7 centre-ramp feather: 1px total centred on
    // the edge — alpha 0 at edge+0.5px, 255 at edge-0.5px,
    // core shrunk 0.5px inside (scale 3: 0.5px = 1/6 DIP).
    var feathered = D3DInkLogic.FeatheredRibbon(
        new List<(double, double)> { (0, 0), (30, 0) },
        new List<(double, double)> { (0, 4), (30, 4) },
        scale: 3.0);
    Check(feathered.Count == 3
          && feathered[0][0].Alpha == 0
          && feathered[0][1].Alpha == 255
          && feathered[1].All(v => v.Alpha == 255)
          && feathered[2][0].Alpha == 255
          && feathered[2][1].Alpha == 0
          && Math.Abs(feathered[0][0].Y - (-0.5 / 3)) < 0.01
          && Math.Abs(feathered[0][1].Y - (0.5 / 3)) < 0.01
          && Math.Abs(feathered[1][0].Y - (0.5 / 3)) < 0.01
          && Math.Abs(feathered[1][1].Y - (4 - 0.5 / 3)) < 0.01
          && Math.Abs(feathered[2][0].Y - (4 - 0.5 / 3)) < 0.01
          && Math.Abs(feathered[2][1].Y - (4 + 0.5 / 3)) < 0.01
          && D3DInkLogic.FeatherPx == 1.0,
        "trial7 d3d: centre-ramp feather 255@-0.5px 0@+0.5px, core shrunk");
    var ring = D3DInkLogic.FeatheredCapRing(10, 10, 5);
    Check(ring.Count > 24 && ring[0].Alpha == 255
          && ring[1].Alpha == 0
          && Math.Abs(ring[0].X - 14.5) < 1e-9
          && Math.Abs(ring[1].X - 15.5) < 1e-9,
        "trial7 d3d: cap centre ramp radius-0.5..+0.5px");
    // Trial7: one simplify tolerance, one unit.
    Check(InkGeometry.EdgeSimplifyTolerancePt == 0.03,
        "trial7: edge simplify tolerance 0.03 page-pt live+committed");
    var fan = D3DInkLogic.CapFan(10, 10, 5);
    Check(fan.Count > 13 && fan[0] == (10, 10)
          && Math.Abs(fan[1].X - 15) < 1e-9,
        "d3d: round cap fan centre + rim");
    Check(D3DInkLogic.ClampDirty(-5, -5, 20, 20, 100, 80)
              == (0, 0, 15, 15)
          && D3DInkLogic.ClampDirty(200, 0, 10, 10, 100, 80)
              .Width == 0,
        "d3d: dirty rect clamped to surface");
    var flat = D3DInkLogic.FlattenEdgeChain(
        new List<(double, double)> { (0, 0), (10, 10), (20, 0) });
    Check(flat[0] == (0, 0) && flat[^1] == (20, 0)
          && flat.Count > 3,
        "d3d: bezier edge flattened, endpoints exact");
}


// ----- Plug-in module system (2026-12-27) -----
// Id rule + descriptor validation.
Check(PluginModuleLogic.IsValidId("anyink.eraser"),
      "plugin id dotted valid");
Check(PluginModuleLogic.IsValidId("acme.laser-pointer2"),
      "plugin id hyphen/digit valid");
Check(!PluginModuleLogic.IsValidId("Eraser"),
      "plugin id uppercase rejected");
Check(!PluginModuleLogic.IsValidId("anyink..eraser"),
      "plugin id empty segment rejected");
Check(!PluginModuleLogic.IsValidId("-eraser") &&
      !PluginModuleLogic.IsValidId("eraser-") &&
      !PluginModuleLogic.IsValidId("a b") &&
      !PluginModuleLogic.IsValidId("") &&
      !PluginModuleLogic.IsValidId(null),
      "plugin id junk rejected");

PluginModuleDescriptor PluginDesc(string id, string name = "Mod",
        string category = "Pen & Tools", bool builtIn = false,
        string source = "test", params PluginFeature[] features) =>
    new(id, name, "desc", category, builtIn, source, features);
var featA = new PluginFeature("mod.alpha", "Alpha",
    "toolbar.mod", "mod");
Check(PluginModuleLogic.Validate(
        PluginDesc("acme.mod", features: featA)).Count == 0,
      "plugin descriptor valid");
Check(PluginModuleLogic.Validate(
        PluginDesc("BAD ID", features: featA)).Count > 0,
      "plugin descriptor bad id flagged");
Check(PluginModuleLogic.Validate(
        PluginDesc("acme.mod", name: " ", features: featA)).Count > 0,
      "plugin descriptor empty name flagged");
Check(PluginModuleLogic.Validate(PluginDesc("acme.mod",
        features: new[] { featA, featA })).Any(e =>
        e.Contains("duplicate feature")),
      "plugin descriptor duplicate feature flagged");
Check(PluginModuleLogic.Validate(null).Count > 0,
      "plugin descriptor null flagged, no throw");

// Disabled-id normalization + enabled resolution.
Check(PluginModuleLogic.NormalizeDisabledIds(
        new[] { " AnyInk.Eraser ", "anyink.eraser", "junk id", "" })
      .SequenceEqual(new[] { "anyink.eraser" }),
      "plugin disabled ids normalized/deduped");
Check(PluginModuleLogic.IsEnabled("anyink.eraser", null),
      "plugin built-in defaults enabled");
Check(!PluginModuleLogic.IsEnabled("acme.new", null,
          isBuiltIn: false, consented: false),
      "audit: external module defaults DISABLED, no consent");
Check(PluginModuleLogic.IsEnabled("acme.new", null,
          isBuiltIn: false, consented: true)
      && !PluginModuleLogic.IsEnabled("acme.new",
          new[] { "acme.new" }, isBuiltIn: false,
          consented: true),
      "audit: consented external enabled unless disabled");
Check(!PluginModuleLogic.IsEnabled("anyink.eraser",
        new[] { "anyink.eraser" }),
      "plugin disabled set disables");

// Merge: built-in wins duplicate, duplicate rejected as broken,
// disabled set applied, discovered sorted, broken passes through.
var pluginMerged = PluginModuleLogic.Merge(
    new[] { PluginDesc("anyink.eraser", "Eraser", builtIn: true,
                source: "built-in", features: featA) },
    new[]
    {
        PluginDesc("zeta.mod", features: featA),
        PluginDesc("anyink.eraser", "Fake Eraser",
            source: "evil.dll", features: featA),
        PluginDesc("acme.mod", features: featA),
        PluginModuleLogic.Broken("/mods/broken.dll", "bad image"),
    },
    new[] { "acme.mod" });
Check(pluginMerged[0].Id == "anyink.eraser" && pluginMerged[0].Enabled &&
      pluginMerged[0].Descriptor.IsBuiltIn,
      "plugin merge built-in first and enabled");
var pluginDup = pluginMerged.Single(m => m.Descriptor.Source == "evil.dll");
Check(pluginDup.IsBroken && !pluginDup.Enabled &&
      pluginDup.Descriptor.Error!.Contains("duplicate module id") &&
      pluginDup.Descriptor.Features.Count == 0,
      "plugin merge duplicate id rejected as broken entry");
Check(pluginMerged.Single(m => m.Id == "acme.mod").Enabled == false,
      "plugin merge disabled set applied to discovered");
Check(pluginMerged.Single(m => m.Id == "zeta.mod").Enabled,
      "plugin merge consented discovered enabled");
var brokenEntry = pluginMerged.Single(m => m.Id == "broken.broken");
Check(brokenEntry.IsBroken && !brokenEntry.Enabled &&
      brokenEntry.Descriptor.Category ==
          PluginModuleLogic.BrokenCategory &&
      brokenEntry.Descriptor.Error == "bad image",
      "plugin broken entry representation");
Check(pluginMerged.Select(m => m.Id).SequenceEqual(new[]
      { "anyink.eraser", "acme.mod", "anyink.eraser",
        "broken.broken", "zeta.mod" }),
      "plugin merge order built-ins then discovered by id");

// Enabled-features filter + feature-id de-duplication.
var enabledFeats = PluginModuleLogic.EnabledFeatures(pluginMerged);
Check(enabledFeats.Count == 1 && enabledFeats[0].Id == "mod.alpha",
      "plugin enabled features filter disabled/broken/dupes");

// Host end-to-end: built-ins real, toggle persists via callback,
// broken DLL never crashes, core-named DLL skipped.
{
    var savedDisabled = new List<string>();
    var pluginLogs = new List<string>();
    using var host = new PluginModuleHost(
        (kind, detail) => pluginLogs.Add(kind + ":" + detail),
        () => savedDisabled,
        ids => { savedDisabled.Clear(); savedDisabled.AddRange(ids); });
    host.Discover(Array.Empty<string>());
    var ids = host.Modules.Select(m => m.Id).ToList();
    Check(ids.SequenceEqual(new[] { "anyink.eraser",
            "anyink.export", "anyink.pptx-animation" }),
          "plugin host built-in modules present");
    Check(host.Modules.All(m => m.IsBuiltIn && m.Enabled &&
            m.Error == null),
          "plugin host built-ins enabled by default");
    var eraser = host.Modules.Single(m => m.Id == "anyink.eraser");
    Check(eraser.Category == "Pen & Tools" &&
          eraser.Features.Select(f => f.Id).SequenceEqual(new[]
          { "eraser.partial", "eraser.whole-stroke",
            "eraser.clear-all", "eraser.clear-whole-annotation" }),
          "plugin host eraser real features");
    var export = host.Modules.Single(m => m.Id == "anyink.export");
    Check(export.Category == "Saving & Export" &&
          export.Features.Select(f => f.Id).SequenceEqual(new[]
          { "export.pdf", "export.png", "export.ink" }),
          "plugin host export real features");
    var pptx = host.Modules.Single(
        m => m.Id == "anyink.pptx-animation");
    Check(pptx.Category == "Saving & Export" &&
          pptx.Features.Any(f =>
              f.Id == "pptx.animation-final-state"),
          "plugin host pptx animation real feature");
    Check(host.EnabledFeatures().Any(f => f.Id == "export.pdf") &&
          host.IsEnabled("anyink.export"),
          "plugin host enabled features include export");

    int changedEvents = 0;
    host.ModulesChanged += () => changedEvents++;
    Check(host.SetEnabled("anyink.export", false),
          "plugin host disable export ok");
    Check(!host.IsEnabled("anyink.export") &&
          savedDisabled.SequenceEqual(new[] { "anyink.export" }) &&
          !host.EnabledFeatures().Any(f => f.Id == "export.pdf") &&
          changedEvents == 1,
          "plugin host disable persists + filters features");
    Check(host.SetEnabled("anyink.export", false) &&
          changedEvents == 1,
          "plugin host redundant disable is a no-op");
    Check(host.SetEnabled("anyink.export", true) &&
          host.IsEnabled("anyink.export") &&
          savedDisabled.Count == 0,
          "plugin host re-enable clears persisted disabled id");
    Check(!host.SetEnabled("acme.missing", false),
          "plugin host unknown module toggle returns false");

    // Broken + core-named DLLs in a modules folder.
    string dir = Path.Combine(Path.GetTempPath(),
        "anyink-plugin-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        File.WriteAllBytes(Path.Combine(dir, "JunkPlugin.dll"),
            new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(Path.Combine(dir, "AnyInk.Core.dll"),
            new byte[] { 5, 6, 7, 8 });
        host.Discover(new[] { dir });
        var junk = host.Modules.SingleOrDefault(
            m => m.Name == "JunkPlugin.dll");
        Check(junk != null && junk.NeedsConsent && !junk.Enabled &&
              junk.Error == null && junk.Features.Count == 0 &&
              junk.Sha256 != null && junk.Sha256.Length == 64 &&
              junk.Source.EndsWith("JunkPlugin.dll"),
              "audit: unconsented DLL listed, NOT loaded, hash shown");
        Check(!host.Modules.Any(m =>
                m.Source.Contains("AnyInk.Core.dll")),
              "plugin host core assembly in modules folder skipped");
        Check(host.IsEnabled("anyink.eraser") &&
              host.Modules.Count == 4,
              "plugin host built-ins survive broken DLL");
        Check(!host.SetEnabled(junk!.Id, true),
              "audit: consenting junk DLL fails load, not enabled");
        Check(host.Modules.Any(m => m.Error != null
                  && m.Source.EndsWith("JunkPlugin.dll")
                  && !m.Enabled),
              "audit: consented junk DLL becomes broken entry");
        Check(pluginLogs.Any(l => l.StartsWith("plugin-broken:")),
              "plugin host broken module logged");
    }
    finally { Directory.Delete(dir, recursive: true); }
}

// Host honours a pre-persisted disabled set at discovery, and
// preserves disabled ids of absent modules when saving.
{
    var saved = new List<string> { "acme.absent" };
    using var host = new PluginModuleHost(null,
        () => new[] { "anyink.eraser", "acme.absent" },
        ids => { saved.Clear(); saved.AddRange(ids); });
    host.Discover(Array.Empty<string>());
    Check(!host.IsEnabled("anyink.eraser") &&
          host.IsEnabled("anyink.export"),
          "plugin host persisted disabled set applied at discover");
    Check(host.SetEnabled("anyink.export", false) &&
          saved.Contains("acme.absent") &&
          saved.Contains("anyink.eraser") &&
          saved.Contains("anyink.export"),
          "plugin host absent module disabled id preserved on save");
}


// ----- Audit fixes (2026-12-27) -----
{
    // Consent keys: exact name+hash only.
    string hash = new string('a', 64);
    string otherHash = new string('b', 64);
    Check(PluginModuleLogic.ConsentKey("Mod.dll", hash)
              == "mod.dll|" + hash
          && PluginModuleLogic.ConsentKey("mod.txt", hash) == null
          && PluginModuleLogic.ConsentKey("mod.dll", "xyz") == null
          && PluginModuleLogic.IsConsented(
              new[] { "mod.dll|" + hash }, "MOD.DLL", hash)
          && !PluginModuleLogic.IsConsented(
              new[] { "mod.dll|" + hash }, "mod.dll", otherHash),
        "audit: consent binds exact DLL name+hash");
    Check(PluginModuleLogic.NormalizeConsents(new[]
              { "mod.dll|" + hash, "junk", "mod.dll|" + hash })
              .Count == 1,
        "audit: consent list normalized");

    // Host: persisted lists truthful BEFORE discovery (a
    // settings save cannot wipe them), absent ids preserved.
    var savedDisabled2 = new List<string>();
    var savedConsents = new List<string>();
    using (var host = new PluginModuleHost(null,
        () => new[] { "acme.absent", "anyink.export" },
        ids => { savedDisabled2.Clear();
                 savedDisabled2.AddRange(ids); },
        () => new[] { "gone.dll|" + hash },
        keys => { savedConsents.Clear();
                  savedConsents.AddRange(keys); }))
    {
        Check(!host.Discovered
              && host.DisabledIds.Contains("acme.absent")
              && host.DisabledIds.Contains("anyink.export")
              && host.ConsentedIds.Count == 1,
            "audit: disabled/consent lists loaded pre-discovery");
        host.Discover(Array.Empty<string>());
        Check(host.Discovered
              && !host.IsEnabled("anyink.export")
              && host.IsEnabled("anyink.eraser"),
            "audit: built-ins default on, disabled honoured");
        host.SetEnabled("anyink.eraser", false);
        Check(savedDisabled2.Contains("acme.absent")
              && savedDisabled2.Contains("anyink.export")
              && savedDisabled2.Contains("anyink.eraser"),
            "audit: save preserves absent/broken disabled ids");
    }

    // D3D MSAA budget includes MSAA bytes.
    Check(D3DInkLogic.MsaaLevelFor(1280, 720, 4) == 4
          && D3DInkLogic.MsaaLevelFor(1920, 1080, 4) == 0
          && D3DInkLogic.MsaaLevelFor(3840, 2160, 4) == 0
          && D3DInkLogic.MsaaLevelFor(800, 600, 0) == 0
          && D3DInkLogic.SurfaceBytes(1920, 1080, 0)
              == 1920L * 1080 * 4 * 2
          && D3DInkLogic.SurfaceBytes(1000, 1000, 4)
              == 1000L * 1000 * 4 * 5 * 2
          && D3DInkLogic.SurfaceBytes(3840, 2160,
              D3DInkLogic.MsaaLevelFor(3840, 2160, 4))
              <= D3DInkLogic.MaxTotalSurfaceBytes,
        "audit: MSAA dropped above ~2Mpx, bytes capped");

    // Memory modal only when AnyInk itself is large.
    var smallOwn = new MemoryPressureLogic.ResourceSample(
        200L * 1024 * 1024, 200L * 1024 * 1024, 0, 0, 0,
        4L * 1024 * 1024 * 1024, 0, 0, -1, -1, -1, 0);
    var largeOwn = smallOwn with
    {
        WorkingSetBytes = 2L * 1024 * 1024 * 1024,
    };
    Check(!MemoryPressureLogic.OwnMemoryLarge(smallOwn)
          && MemoryPressureLogic.OwnMemoryLarge(largeOwn),
        "audit: own-memory-large threshold");
    var memTracker = new MemoryPressureLogic.PressureTracker();
    var silent = memTracker.Observe(
        MemoryPressureLogic.PressureLevel.High,
        inkActive: false, DateTime.UtcNow,
        ownMemoryLarge: false);
    Check(silent.ShouldShed && !silent.ShowWarning,
        "audit: system pressure sheds silently, no modal");
    var warned = memTracker.Observe(
        MemoryPressureLogic.PressureLevel.High,
        inkActive: false, DateTime.UtcNow.AddSeconds(1),
        ownMemoryLarge: true);
    Check(warned.ShowWarning,
        "audit: modal when AnyInk own footprint large");

    // Disk cache cleanup pattern: only our PPTX cache files.
    Check(CacheCleanupLogic.IsPptxCacheFileName(
              "pptx8-0123456789abcdef.pdf")
          && CacheCleanupLogic.IsPptxCacheFileName(
              "pptx8-0123456789abcdef.pdf.tmp")
          && CacheCleanupLogic.IsPptxCacheFileName(
              @"C:\cache\pptx4-0123456789abcdef.pdf")
          && !CacheCleanupLogic.IsPptxCacheFileName("notes.pdf")
          && !CacheCleanupLogic.IsPptxCacheFileName(
              "pptx8-xyz.pdf")
          && !CacheCleanupLogic.IsPptxCacheFileName(
              "pptx-0123456789abcdef.pdf")
          && !CacheCleanupLogic.IsPptxCacheFileName(
              "my-pptx8-0123456789abcdef.pdf")
          && !CacheCleanupLogic.IsPptxCacheFileName(null),
        "audit: disk cleanup only PptxCacheName-pattern files");
    Check(OpenSpeedLogic.PptxCacheName("a.pptx", 1, 2, false)
          != OpenSpeedLogic.PptxCacheName("a.pptx", 1, 2, true),
        "audit: weak/strong PPTX cache names differ");

    Check(SlideSpeedPolicy.ShouldPrefetchDistance(
              2, true, weakPc: false, 10.0 * 1024 * 1024)
          && !SlideSpeedPolicy.ShouldPrefetchDistance(
              2, true, weakPc: true, 10.0 * 1024 * 1024)
          && SlideSpeedPolicy.ShouldPrefetchDistance(
              1, false, weakPc: true, 100.0 * 1024 * 1024)
          && OpenSpeedLogic.PreviewDpi(595, 300, weakPc: true)
              < OpenSpeedLogic.PreviewDpi(595, 300, weakPc: false),
        "audit: prefetch preview safety on measured weakness");

    // Foundation registry: racing resolves construct once.
    var registry = new ServiceRegistry();
    int constructions = 0;
    registry.Register<object>(() =>
    {
        Interlocked.Increment(ref constructions);
        Thread.Sleep(20);
        return new object();
    });
    var resolved = new object?[16];
    Parallel.For(0, resolved.Length,
        i => resolved[i] = registry.Resolve<object>());
    Check(constructions == 1
          && resolved.All(r => ReferenceEquals(r, resolved[0])),
        "audit: registry per-slot Lazy, one construction");
}

// Trial20 regression: ZoomLabel was removed from the dock in
// trial15, so ApplyFit (fullscreen enter/exit refit) must guard
// it; the unguarded write threw NullReferenceException on the
// board at 21:10:46 (enter) and 21:12:30 (exit). Source scan,
// since MainWindow cannot instantiate headless.
{
    string? dir = Directory.GetCurrentDirectory();
    string? src = null;
    for (int i = 0; i < 8 && dir != null; i++)
    {
        string candidate = Path.Combine(dir, "MainWindow.xaml.cs");
        if (File.Exists(candidate)) { src = File.ReadAllText(candidate); break; }
        dir = Directory.GetParent(dir)?.FullName;
    }
    Check(src != null, "trial20: MainWindow source found for ApplyFit guard scan");
    if (src != null)
    {
        int start = src.IndexOf("private void ApplyFit", StringComparison.Ordinal);
        int end = start >= 0
            ? src.IndexOf("private void FitWidth_Click", start, StringComparison.Ordinal)
            : -1;
        string body = start >= 0 && end > start
            ? src[start..end] : "";
        Check(body.Contains("if (ZoomLabel != null)"),
            "trial20: ApplyFit guards removed ZoomLabel");
        Check(!body.Contains("\n        ZoomLabel.Text"),
            "trial20: ApplyFit has no unguarded ZoomLabel write");
        Check(body.Contains("Canvas == null"),
            "trial20: ApplyFit guards Canvas");
    }
}

// Trial21: pen popover compact + colour wheel back, no
// Pen/Highlighter text toggle; custom textures change the ink
// profile; stamp pen lays a sticker trail spaced by size.
{
    // Texture kinds map to distinct deterministic profiles.
    var grain = new Stroke { Pen = PenType.Texture, Texture = TextureKind.Grain };
    var chalk = new Stroke { Pen = PenType.Texture, Texture = TextureKind.Chalk };
    var canvasT = new Stroke { Pen = PenType.Texture, Texture = TextureKind.Canvas };
    var rough = new Stroke { Pen = PenType.Texture, Texture = TextureKind.Rough };
    Check(grain.Profile == InkProfile.Texture
          && chalk.Profile == InkProfile.TextureChalk
          && canvasT.Profile == InkProfile.TextureCanvas
          && rough.Profile == InkProfile.TextureRough,
        "trial21: texture kinds map to distinct profiles");
    double hwGrain = InkGeometry.HalfWidthAt(6, 0.5, InkProfile.Texture, 10, 100);
    double hwChalk = InkGeometry.HalfWidthAt(6, 0.5, InkProfile.TextureChalk, 10, 100);
    Check(Math.Abs(hwGrain - hwChalk) > 0.05
          && hwGrain > 0 && hwChalk > 0,
        "trial21: chalk grain writes differently from grain");
    Check(chalk.Clone().Texture == TextureKind.Chalk
          && chalk.CloneShell().Texture == TextureKind.Chalk,
        "trial21: texture kind survives clone");
    // Stamp trail spacing: clamped, grows with stamp size.
    double spSmall = StampLaserToolModule.TrailSpacingDip(4, 1);
    double spBig = StampLaserToolModule.TrailSpacingDip(40, 1);
    Check(spSmall >= 18 && spBig > spSmall && spBig <= 96,
        "trial21: stamp trail spacing clamped and size-aware");
    Check(!StampLaserToolModule.ShouldTrailPlace(100, 100, 110, 100, spBig)
          && StampLaserToolModule.ShouldTrailPlace(100, 100, 100 + spBig, 100, spBig),
        "trial21: stamp trail places only past spacing");
    // Source scan: wheel restored, toggle text gone.
    string? dir = Directory.GetCurrentDirectory();
    string? xaml = null;
    for (int i = 0; i < 8 && dir != null; i++)
    {
        string candidate = Path.Combine(dir, "MainWindow.xaml");
        if (File.Exists(candidate)) { xaml = File.ReadAllText(candidate); break; }
        dir = Directory.GetParent(dir)?.FullName;
    }
    Check(xaml != null, "trial21: MainWindow.xaml found for popover scan");
    if (xaml != null)
    {
        int start = xaml.IndexOf("x:Name=\"PenPop\"", StringComparison.Ordinal);
        int end = start >= 0
            ? xaml.IndexOf("x:Name=\"HighlighterPop\"", start, StringComparison.Ordinal)
            : -1;
        string pop = start >= 0 && end > start ? xaml[start..end] : "";
        Check(pop.Contains("ColorWheelControl"),
            "trial21: colour wheel panel back in Pen popover");
        Check(!pop.Contains("PenModePenBtn") && !pop.Contains("PenModeHighlighterBtn"),
            "trial21: no Pen/Highlighter text toggle in Pen popover");
        Check(pop.Contains("TexturePanel") && pop.Contains("StampPanel"),
            "trial21: texture + stamp sub-panels in Pen popover");
    }
}

// Trial22: Note pen popover, rubber band, theme dock.
{
    Check(StampGeometry.All.Contains(StampKind.Smile)
          && StampGeometry.All.Contains(StampKind.Sad)
          && StampGeometry.All.Contains(StampKind.Flag)
          && StampGeometry.Outline(StampKind.Smile).Count >= 3
          && StampGeometry.Outline(StampKind.Flag).Count >= 2,
        "trial22: sticker grid has smile/sad/flag");
    var dots = new Stroke { Pen = PenType.Texture,
        Texture = TextureKind.Dots };
    Check(dots.Profile == InkProfile.TextureDots
          && dots.Clone().Texture == TextureKind.Dots,
        "trial22: dots texture profile + clone");
    var dotted = new Stroke { Kind = ShapeKind.DottedRubberBand,
        Width = 3, Points = { new(0,0), new(100,0),
            new(100,100), new(0,100) } };
    var segs = ShapeGeometry.Segments(dotted);
    Check(segs.Count > 12
          && segs.All(sg => Math.Sqrt((sg.X2-sg.X1)*(sg.X2-sg.X1)
              + (sg.Y2-sg.Y1)*(sg.Y2-sg.Y1)) < 10),
        "trial22: dotted rubber band = dotted closed loop");
    Check(ThemeModule.Palette(false)["DockBrush"] == "#EFF4FA"
          && ThemeModule.Palette(true)["DockBrush"] == "#16213A"
          && ThemeModule.Palette(false)["PanelBrush"]
             != ThemeModule.Palette(true)["PanelBrush"],
        "trial22: dock/popover palette follows theme");
    string? dir = Directory.GetCurrentDirectory();
    string? xaml = null;
    for (int i = 0; i < 8 && dir != null; i++)
    {
        string candidate = Path.Combine(dir, "MainWindow.xaml");
        if (File.Exists(candidate))
        { xaml = File.ReadAllText(candidate); break; }
        dir = Directory.GetParent(dir)?.FullName;
    }
    Check(xaml != null && xaml.Contains("PenPopTitle")
          && xaml.Contains("PenPresetPanel")
          && xaml.Contains("FillPop")
          && xaml.Contains("DynamicResource DockBrush"),
        "trial22: pen title/12-colour/fill pop/theme dock in XAML");
}


// Trial23: wide Note pen popover, big icons, no clipped labels.
{
    string? dir = Directory.GetCurrentDirectory();
    string? xaml = null; string? toolbar = null;
    for (int i = 0; i < 8 && dir != null; i++)
    {
        string c = Path.Combine(dir, "MainWindow.xaml");
        if (File.Exists(c)) { xaml = File.ReadAllText(c);
            toolbar = File.ReadAllText(Path.Combine(dir,
                "MainWindow.Toolbar.cs")); break; }
        dir = Directory.GetParent(dir)?.FullName;
    }
    Check(xaml != null && xaml.Contains("Width=\"840\"")
          && xaml.Contains("#0B0B0D")
          && xaml.Contains("PenPopTitle"),
        "trial23: wide popover + black title bar");
    Check(toolbar != null
          && toolbar.Contains("Width = 54, Height = 96")
          && !toolbar.Contains("content.Children.Add(MakePenSample(type))"),
        "trial23: big pen icons, wave sample gone");
    Check(toolbar != null
          && toolbar.Contains("PenPopTitle.Text = \"Highlighter\"")
          && toolbar.Contains("PenPopTitle.Text = \"Laser Pen\""),
        "trial23: title shows clicked pen name");
}

// Trial24: window clamp/maximize + texture marks, no fill.
{
    Check(!FullscreenTransitionModule.ShouldClampPosition(
              100, 100, 1200, 700, 0, 0, 1920, 1040),
          "trial24: window on monitor not clamped (no shake)");
    Check(!FullscreenTransitionModule.ShouldClampPosition(
              1500, 100, 1200, 700, 0, 0, 1920, 1040),
          "trial24: monitor straddle not clamped");
    Check(FullscreenTransitionModule.ShouldClampPosition(
              5000, 100, 1200, 700, 0, 0, 1920, 1040),
          "trial24: mostly offscreen window clamped");
    Check(FullscreenTransitionModule.MaximizedNeedsFix(
              960, 1040, 1920, 1040)
          && !FullscreenTransitionModule.MaximizedNeedsFix(
              1920, 1040, 1920, 1040),
          "trial24: half-screen maximize detected, full ok");
    var pts = new List<InkPoint>();
    for (int i = 0; i <= 40; i++)
        pts.Add(new InkPoint { X = i * 5, Y = 50, P = 0.6 });
    var grain = InkGeometry.TextureMarks(pts, 6, InkProfile.Texture);
    var grain2 = InkGeometry.TextureMarks(pts, 6, InkProfile.Texture);
    var dots = InkGeometry.TextureMarks(pts, 6, InkProfile.TextureDots);
    var rough = InkGeometry.TextureMarks(pts, 6, InkProfile.TextureRough);
    Check(grain.Count > 20 && grain.SequenceEqual(grain2),
          "trial24: texture grain marks deterministic");
    Check(dots.Count > 5 && dots.All(m => m.R > 0.8),
          "trial24: dots texture big clear dots");
    Check(rough.All(m => m.Length > 0),
          "trial24: rough texture dashes, no solid fill");
    Check(InkGeometry.IsTextureProfile(InkProfile.TextureChalk)
          && !InkGeometry.IsTextureProfile(InkProfile.Hard),
          "trial24: texture profile gate");
}


// ----- Post-v1.0.16 trial: points 1,6,2,4+5,3 -----
{
    // Point 1: one touch once, two taps twice, no time window.
    var gate = new ButtonPressGate();
    int undo = 0;
    void Tap(int id)
    {
        if (gate.TryPress(PressFlavour.Touch, id)) undo++;
        // promoted mouse twin of the same tap: never counts
        if (gate.TryPress(PressFlavour.Mouse, 0, promotedMouse: true)) undo++;
        if (gate.TryPress(PressFlavour.Mouse, 0)) undo++; // twin while down
        Check(!gate.ClickShouldApply(), "post16: press Click suppressed");
        gate.Release(PressFlavour.Touch, id);
        Check(!gate.ClickShouldApply(), "post16: release Click suppressed once");
        gate.ClearPendingClick();
    }
    Tap(11);
    Check(undo == 1, "post16: one touch = one Undo");
    Tap(12); // immediate second tap, no waiting: must count
    Check(undo == 2, "post16: two taps = two Undo (no time window)");
    Check(gate.ClickShouldApply(), "post16: keyboard Click still applies");
    var mouseGate = new ButtonPressGate();
    Check(mouseGate.TryPress(PressFlavour.Mouse, 0), "post16: real mouse applies");
    Check(!mouseGate.TryPress(PressFlavour.Mouse, 0), "post16: duplicate mouse down inert");
    mouseGate.Release(PressFlavour.Mouse, 0);
    Check(mouseGate.TryPress(PressFlavour.Mouse, 0), "post16: second mouse click applies");
    var penGate = new ButtonPressGate();
    Check(penGate.TryPress(PressFlavour.Stylus, 7), "post16: pen tap applies");
    Check(!penGate.TryPress(PressFlavour.Mouse, 0, promotedMouse: true),
          "post16: pen promoted mouse twin inert");
    penGate.Release(PressFlavour.Stylus, 7);
    // Click-carrier buttons (Fullscreen/Undo/pen tray, no
    // press-apply): promoted mouse raises the only Click and
    // must pass exactly once per tap (Post16 regression).
    var fsGate = new ButtonPressGate();
    int fs = 0;
    void FsTap(int id)
    {
        if (fsGate.TryClickCarrierPress(PressFlavour.Touch, id)) { }
        if (fsGate.TryClickCarrierPress(PressFlavour.Mouse, 0, promotedMouse: true)) fs++;
        if (fsGate.TryClickCarrierPress(PressFlavour.Mouse, 0, promotedMouse: true)) fs++;
        if (fsGate.TryClickCarrierPress(PressFlavour.Mouse, 0)) fs++;
        fsGate.Release(PressFlavour.Touch, id);
    }
    FsTap(21);
    Check(fs == 1, "post16fix: fullscreen touch tap = one Click");
    FsTap(22);
    Check(fs == 2, "post16fix: second fullscreen tap = second Click");
    var fsPen = new ButtonPressGate();
    Check(fsPen.TryClickCarrierPress(PressFlavour.Stylus, 9), "post16fix: pen arms fullscreen");
    Check(fsPen.TryClickCarrierPress(PressFlavour.Mouse, 0, promotedMouse: true),
          "post16fix: pen promoted mouse carries Click");
    Check(!fsPen.TryClickCarrierPress(PressFlavour.Mouse, 0, promotedMouse: true),
          "post16fix: duplicate carrier suppressed");
    fsPen.Release(PressFlavour.Stylus, 9);
    var fsMouse = new ButtonPressGate();
    Check(fsMouse.TryClickCarrierPress(PressFlavour.Mouse, 0), "post16fix: real mouse Click passes");
    Check(!fsMouse.TryClickCarrierPress(PressFlavour.Mouse, 0), "post16fix: duplicate mouse down inert");
    fsMouse.Release(PressFlavour.Mouse, 0);
    Check(fsMouse.TryClickCarrierPress(PressFlavour.Mouse, 0), "post16fix: second mouse click passes");
    // Triple-flavour board tap (touch+stylus+mouse): one apply.
    var triGate = new ButtonPressGate();
    Check(triGate.TryPress(PressFlavour.Touch, 31), "fix2: touch applies");
    Check(!triGate.TryPress(PressFlavour.Stylus, 32), "fix2: stylus twin inert");
    Check(!triGate.TryPress(PressFlavour.Mouse, 0, promotedMouse: true), "fix2: mouse twin inert");
    triGate.Release(PressFlavour.Touch, 31);
    Check(triGate.TryPress(PressFlavour.Stylus, 33), "fix2: next tap applies");
    triGate.Release(PressFlavour.Stylus, 33);
    var triCarrier = new ButtonPressGate();
    int triClicks = 0;
    if (triCarrier.TryClickCarrierPress(PressFlavour.Touch, 41)) { }
    if (triCarrier.TryClickCarrierPress(PressFlavour.Stylus, 42)) triClicks++;
    if (triCarrier.TryClickCarrierPress(PressFlavour.Mouse, 0, promotedMouse: true)) triClicks++;
    if (triCarrier.TryClickCarrierPress(PressFlavour.Mouse, 0, promotedMouse: true)) triClicks++;
    Check(triClicks == 1, "fix2: triple tap = one carrier Click");
    triCarrier.Release(PressFlavour.Touch, 41);
    // Every tray pen shows its own icon, never Fountain fallback.
    var penIcons = Enum.GetValues<PenType>()
        .Select(t => ToolbarIconModule.PenIcon(t)).ToList();
    Check(penIcons.Distinct().Count() == penIcons.Count,
          "fix2: all pen subtype icons distinct");
    Check(ToolbarIconModule.PenIcon(PenType.Hard) == "PenVisual:Hard"
          && ToolbarIconModule.PenIcon(PenType.Bamboo) == "PenVisual:Bamboo"
          && ToolbarIconModule.PenIcon(PenType.Texture) == "PenVisual:Texture",
          "fix2: hard/bamboo/texture icons show");
    // Portrait zoom: vertical-only pinch still scales, lock
    // toggles once per triple-flavour tap, pan Y still moves.
    var portrait = PinchZoomLogic.Transform(
        400, 600, 400, 620, 1.25, 1.0, 0, -100,
        0.15, 9.0, locked: false, verticalOnly: true);
    Check(portrait.Scale > 1.24 && portrait.OffsetX == 0,
          "fix2: portrait pinch zooms, X preserved");
    var zoomGate = new ButtonPressGate();
    int zoomToggles = 0;
    if (zoomGate.TryClickCarrierPress(PressFlavour.Touch, 51)) { }
    if (zoomGate.TryClickCarrierPress(PressFlavour.Stylus, 52)) zoomToggles++;
    if (zoomGate.TryClickCarrierPress(PressFlavour.Mouse, 0, promotedMouse: true)) zoomToggles++;
    Check(zoomToggles == 1, "fix2: portrait zoom button one toggle per tap");
    // Laser/highlighter -> Chinese brush: first tray pick wins
    // the contact cycle; neighbour twin blocked until lift.
    var tray = new TrayPickGate();
    var t0 = DateTime.UtcNow;
    object laserBtn = new(), bambooBtn = new(), hlBtn = new();
    Check(tray.TryPick(laserBtn, t0), "fix3: laser pick wins");
    Check(!tray.TryPick(bambooBtn, t0.AddMilliseconds(30)),
          "fix3: bamboo neighbour twin blocked after laser");
    Check(tray.TryPick(laserBtn, t0.AddMilliseconds(40)),
          "fix3: same-button re-pick counts");
    tray.ReleaseAll();
    Check(tray.TryPick(bambooBtn, t0.AddMilliseconds(60)),
          "fix3: deliberate bamboo after lift counts");
    var tray2 = new TrayPickGate();
    Check(tray2.TryPick(hlBtn, t0), "fix3: highlighter pick wins");
    Check(!tray2.TryPick(bambooBtn, t0.AddMilliseconds(30)),
          "fix3: bamboo neighbour twin blocked after highlighter");
    Check(tray2.TryPick(bambooBtn,
              t0.AddMilliseconds(TrayPickGate.LostLiftTimeoutMs + 1)),
          "fix3: lost-lift timeout frees tray");
    Check(ToolbarIconModule.PenSlotIcon(ToolKind.Laser, PenType.Bamboo) == "IconLaser"
          && ToolbarIconModule.PenSlotIcon(ToolKind.Highlighter, PenType.Bamboo) == "HighlighterVisual"
          && ToolbarIconModule.PenSlotIcon(ToolKind.Pen, PenType.Bamboo) == "PenVisual:Bamboo",
          "fix3: laser/highlighter icon, never Chinese brush");
    Check(ToolbarIconModule.HighlighterSlotIcon(ToolKind.Laser) == "IconLaser"
          && ToolbarIconModule.HighlighterSlotIcon(ToolKind.Highlighter) == "HighlighterVisual",
          "fix3: laser/highlighter slot icons show");
    Check(ToolSelectLogic.IsNoOp(true, false)
          && !ToolSelectLogic.IsNoOp(true, true)
          && !ToolSelectLogic.IsNoOp(false, false),
          "post16: tool select idempotent, re-tap is popover intent");

    // Point 6: single finger writes; side-of-hand/fist erases.
    HandEvidence Ev(int n, double w, double h, double span = 0,
                    bool pen = false, bool near = false) =>
        new(n, w, h, span, 0, pen, near, false);
    Check(HandClassifyLogic.Classify(Ev(1, 30, 34)) == HandIntent.Writer,
          "post16: single finger writes like pen");
    Check(HandClassifyLogic.Classify(Ev(1, 45, 50)) == HandIntent.Writer,
          "post16: flat finger still writes, never erases");
    Check(HandClassifyLogic.Classify(Ev(1, 60, 95)) == HandIntent.PalmEraser,
          "post16: side of hand erases instantly");
    Check(HandClassifyLogic.Classify(Ev(1, 95, 60)) == HandIntent.PalmEraser,
          "post16: side of hand rotated (left hand) erases");
    Check(HandClassifyLogic.Classify(Ev(1, 42, 110)) == HandIntent.PalmEraser,
          "post16: elongated hand edge erases");
    Check(HandClassifyLogic.Classify(Ev(1, 80, 84)) == HandIntent.PalmEraser,
          "post16: fist erases");
    Check(HandClassifyLogic.Classify(Ev(2, 30, 34, 120)) == HandIntent.Inert,
          "post16: two ordinary fingers never erase");
    Check(HandClassifyLogic.Classify(Ev(3, 30, 34, 180)) == HandIntent.PalmEraser,
          "post16: close 3-contact cluster is one hand");
    Check(HandClassifyLogic.Classify(Ev(3, 30, 34, 900)) == HandIntent.Inert,
          "post16: far-apart contacts are not a hand");
    Check(HandClassifyLogic.Classify(Ev(1, 60, 95, pen: true)) == HandIntent.Inert,
          "post16: pen down suppresses touch eraser");
    Check(HandClassifyLogic.Classify(Ev(1, 30, 34, near: true)) == HandIntent.Inert,
          "post16: pen near suppresses touch ink");
    Check(HandClassifyLogic.Describe(Ev(1, 60, 95), HandIntent.PalmEraser)
              .Contains("intent=PalmEraser"),
          "post16: classification diagnostics line");
    Check(FingerStrokeGate.IsProvisional(true, 100, 10)
          && !FingerStrokeGate.IsProvisional(true, 900, 10)
          && !FingerStrokeGate.IsProvisional(false, 100, 10),
          "post16: finger stroke provisional window, pen never");
    Check(FingerStrokeGate.CancelOnSecondContact(true, HandIntent.PalmEraser, false)
          && FingerStrokeGate.CancelOnSecondContact(true, HandIntent.Inert, true)
          && !FingerStrokeGate.CancelOnSecondContact(false, HandIntent.PalmEraser, true),
          "post16: provisional cancels on palm/pinch, established never");

    // Point 2: batch order, dedupe, unsupported, active first.
    var plan = BatchOpenLogic.Plan(
        new[] { @"C:\a\one.pdf", @"C:\a\two.PPTX", @"C:\a\one.pdf",
                @"C:\a\notes.txt", @"C:\a\three.ink", @"C:\a\open.pdf" },
        new[] { @"C:\a\open.pdf" });
    Check(plan.Count == 6
          && plan[0].Action == BatchItemAction.OpenTab
          && plan[1].Action == BatchItemAction.OpenTab
          && plan[2].Action == BatchItemAction.AlreadyOpen
          && plan[3].Action == BatchItemAction.Unsupported
          && plan[4].Action == BatchItemAction.OpenTab
          && plan[5].Action == BatchItemAction.AlreadyOpen,
          "post16: batch plan preserves order, dedupes, reports unsupported");
    Check(BatchOpenLogic.ActiveIndex(new[] { false, true, true }) == 1
          && BatchOpenLogic.ActiveIndex(new[] { false, false }) == -1,
          "post16: first successfully opened file becomes active");
    Check(BatchOpenLogic.ProgressText(1, 4, "two.pdf").Contains("2 of 4"),
          "post16: batch progress text");
    Check(BatchOpenLogic.SummaryText(3, 1, 1, false).Contains("1 could not open"),
          "post16: batch summary keeps failures visible");

    // Points 4+5: bubble panel side, tap vs drag, slide fit.
    Check(BubblePanelLogic.IsTap(3, 4) && !BubblePanelLogic.IsTap(30, 0),
          "post16: bubble tap vs drag threshold");
    Check(BubblePanelLogic.SideFor(100, 0, 1920) == BubblePanelSide.Right,
          "post16: bubble panel opens right normally");
    Check(BubblePanelLogic.SideFor(1800, 0, 1920) == BubblePanelSide.Left,
          "post16: bubble near right edge opens panel left");
    var (leftL, widthL) = BubblePanelLogic.WindowBounds(
        1800, true, BubblePanelSide.Left);
    Check(Math.Abs(leftL + widthL - (1800 + BubblePanelLogic.BubbleSize)) < 0.01,
          "post16: opening left keeps bubble in place");
    var fit = BubblePanelLogic.FitWithMargin(960, 540, 1920, 1080);
    Check(Math.Abs(fit.W / fit.H - 1920.0 / 1080) < 0.001 && fit.X > 0 && fit.Y > 0,
          "post16: slide add keeps ratio with margin");
    var (rw, rh) = BubblePanelLogic.ResizeKeepingRatio(480, 16.0 / 9, 960, 540);
    Check(Math.Abs(rw / rh - 16.0 / 9) < 0.001,
          "post16: corner resize keeps ratio, only resize");
    Check(BubblePanelLogic.CapCapture(3840, 2160) == (2560, 1440)
          && BubblePanelLogic.CapCapture(1280, 720) == (1280, 720),
          "post16: capture resolution capped for weak PC");

    // Point 3: pinch + zoom lock, pan still allowed.
    Check(ZoomLockLogic.CanPinch(ZoomLockState.Free, false, false,
              false, false, ToolKind.Pen),
          "post16: pinch zoom in pen tool, no stroke yet");
    Check(!ZoomLockLogic.CanPinch(ZoomLockState.Free, true, false,
              false, false, ToolKind.Pen),
          "post16: pen active = no pinch");
    Check(!ZoomLockLogic.CanPinch(ZoomLockState.Locked, false, false,
              false, false, ToolKind.Pointer),
          "post16: zoom locked = two fingers do not zoom");
    Check(ZoomLockLogic.LockedPairPans(ZoomLockState.Locked, false, false),
          "post16: zoom locked = two-finger drag pans");
    Eq(ZoomLockLogic.ApplyScale(ZoomLockState.Locked, 2.0, 1.5, 0.2, 8), 2.0,
       "post16: locked scale unchanged exactly");
    Eq(ZoomLockLogic.PageRadius(44, 2.0), 22,
       "post16: eraser radius in page units at any zoom");
    // Fix4: pen-slot re-tap while Highlighter/Laser/Stamp is
    // active opens options, never switches to Chinese brush.
    Check(ToolbarSelectionModule.Decide(ToolKind.Highlighter,
              ToolKind.Pen, GeoToolKind.None, true, false)
              .OpenPopoverOnly
          && ToolbarSelectionModule.Decide(ToolKind.Laser,
              ToolKind.Pen, GeoToolKind.None, true, false)
              .OpenPopoverOnly
          && ToolbarSelectionModule.Decide(ToolKind.Stamp,
              ToolKind.Pen, GeoToolKind.None, true, false)
              .OpenPopoverOnly
          && ToolbarSelectionModule.Decide(ToolKind.Laser,
              ToolKind.Highlighter, GeoToolKind.None, true, false)
              .OpenPopoverOnly
          && !ToolbarSelectionModule.Decide(ToolKind.Pointer,
              ToolKind.Pen, GeoToolKind.None, true, false)
              .OpenPopoverOnly,
          "fix4: highlighter slot re-tap stays, never Chinese brush");
    // Fix4: hand zoom every tool, icon is hand/lock not plus.
    Check(ZoomLockLogic.CanPinch(ZoomLockState.Free, false, false,
              false, false, ToolKind.Eraser)
          && ZoomLockLogic.CanPinch(ZoomLockState.Free, false, false,
              false, false, ToolKind.Shapes)
          && ZoomLockLogic.CanPinch(ZoomLockState.Free, false, false,
              false, false, ToolKind.Highlighter)
          && ZoomLockLogic.IconKey(ZoomLockState.Free) == "HandZoom"
          && ZoomLockLogic.IconKey(ZoomLockState.Locked)
                 == "HandZoomLocked",
          "fix4: hand zoom all tools, hand/lock icon no plus");
    // Fix4 shape handles: side dot resizes that side only.
    var ebox = (MinX: 100.0, MinY: 100.0, MaxX: 300.0, MaxY: 200.0);
    var er = FreeTransformModule.EdgeResize(ebox, 1, 400, 150);
    var el = FreeTransformModule.EdgeResize(ebox, 3, 0, 150);
    var et = FreeTransformModule.EdgeResize(ebox, 0, 200, 50);
    var eb = FreeTransformModule.EdgeResize(ebox, 2, 200, 300);
    Check(Math.Abs(er.Fx - 1.5) < 1e-9 && er.Fy == 1
          && er.AnchorX == 100
          && Math.Abs(el.Fx - 1.5) < 1e-9 && el.AnchorX == 300
          && Math.Abs(et.Fy - 1.5) < 1e-9 && et.Fx == 1
          && et.AnchorY == 200
          && Math.Abs(eb.Fy - 2.0) < 1e-9 && eb.AnchorY == 100
          && FreeTransformModule.EdgeResize(ebox, 1, 101, 150).Fx > 0,
          "fix4: side dot resizes that side only, opposite fixed");
    Check(ZoomLockLogic.Toggle(ZoomLockState.Free) == ZoomLockState.Locked
          && ZoomLockLogic.IndicatorText(ZoomLockState.Locked, 150)
                 .Contains("locked"),
          "post16: zoom lock toggle + indicator");
}


// ----- Post16Fix6: hand pinch (stylus fingers), continuous
// palm, palm in all tools, dark-green blank board -----
{
    // Board evidence: fingers as stylusDown pen=False,
    // distinct ids, far apart = pinch pair. First finger
    // alone registers and writes/pans; second forms pair.
    var pair = new PinchPairTracker();
    Check(pair.Down("stylus", 11, 400, 400, 0)
              == PinchDownResult.First
          && pair.Count == 1
          && pair.Down("stylus", 12, 700, 400, 120)
              == PinchDownResult.Pair
          && pair.Count == 2
          && pair.Keys[0] == "stylus:11"
          && pair.Keys[1] == "stylus:12",
        "fix6 pinch: distinct far stylus ids form pair");
    // Pair moves: spread qualifies zoom, together too;
    // unknown move never creates a member.
    Check(pair.Move("stylus", 11, 360, 400, 200)
          && pair.Move("stylus", 12, 740, 400, 200)
          && PinchZoomLogic.Qualifies(300, 380, 0)
          && !pair.Move("stylus", 99, 100, 100, 210)
          && pair.Count == 2,
        "fix6 pinch: pair moves tracked, unknown invents none");
    // Promoted mouse alias of finger 2 (near + recent):
    // dedupe, still pair of two; its lift keeps the pair
    // (stylus key still down); stylus lift suppresses rest.
    Check(pair.Down("mouse", 0, 745, 405, 260)
              == PinchDownResult.Alias
          && pair.Count == 2
          && pair.Up("mouse", 0) == 2
          && pair.Up("stylus", 12) == 1
          && pair.Up("stylus", 11) == 0,
        "fix6 pinch: mouse alias dedupe + alias lift keeps pair");
    // Same finger touch + stylus flavour near/recent: ONE
    // finger, never a phantom pair (portrait pan stays pan).
    var alias = new PinchPairTracker();
    Check(alias.Down("touch", 5, 500, 500, 0)
              == PinchDownResult.First
          && alias.Down("stylus", 9, 530, 512, 80)
              == PinchDownResult.Alias
          && alias.Count == 1
          && alias.Down("mouse", 0, 505, 498, 120)
              == PinchDownResult.Alias
          && alias.Count == 1,
        "fix6 pinch: touch/stylus/mouse same finger aliases");
    // Cross-flavour far second finger pairs with touch first;
    // near-but-stale cross-flavour is a real second finger.
    var mixed = new PinchPairTracker();
    Check(mixed.Down("touch", 5, 300, 400, 0)
              == PinchDownResult.First
          && mixed.Down("stylus", 9, 650, 400, 300)
              == PinchDownResult.Pair,
        "fix6 pinch: touch first + far stylus second pairs");
    var staleNear = new PinchPairTracker();
    staleNear.Down("touch", 5, 500, 500, 0);
    Check(staleNear.Down("stylus", 9, 540, 500,
              PinchPairTracker.AliasWindowMs + 500)
              == PinchDownResult.Pair,
        "fix6 pinch: near cross-flavour after window is finger 2");
    // Blob split: same-flavour ids on one fingertip rejected;
    // shared mouse far re-press never drags tracked finger.
    var blob = new PinchPairTracker();
    blob.Down("stylus", 11, 400, 400, 0);
    Check(blob.Down("stylus", 12, 412, 404, 50)
              == PinchDownResult.BlobSplit
          && blob.Count == 1,
        "fix6 pinch: same-flavour blob split rejected");
    var shared = new PinchPairTracker();
    shared.Down("mouse", 0, 400, 400, 0);
    Check(shared.Down("mouse", 0, 800, 400, 100)
              == PinchDownResult.SharedMouse
          && shared.Count == 1
          && shared.Positions[0] == (400.0, 400.0)
          && shared.Down("stylus", 7, 800, 400, 150)
              == PinchDownResult.Pair,
        "fix6 pinch: shared mouse ambiguous, stylus pairs");
    // Third finger reported, pair members protected from
    // stale prune while pair live; lone missed lift pruned.
    var third = new PinchPairTracker();
    third.Down("stylus", 1, 300, 400, 0);
    third.Down("stylus", 2, 700, 400, 100);
    Check(third.Down("stylus", 3, 500, 700, 5000,
              pairLive: true) == PinchDownResult.Third
          && third.Count == 3
          && third.RemoveKey("stylus", 3) == 2,
        "fix6 pinch: third finger, held pair not stale-pruned");
    var phantom = new PinchPairTracker();
    phantom.Down("stylus", 1, 300, 400, 0);
    Check(phantom.Down("stylus", 2, 700, 400,
              PinchPairTracker.StaleMs + 1000)
              == PinchDownResult.First
          && phantom.Count == 1,
        "fix6 pinch: lone missed-lift entry pruned, no phantom pair");
    // Touch-only member pruned when contact gone; stylus
    // member never judged by touch contact list.
    var retain = new PinchPairTracker();
    retain.Down("stylus", 11, 300, 400, 0);
    retain.Down("touch", 5, 700, 400, 50);
    Check(retain.RetainLiveTouch(new HashSet<string>())
              == 1
          && retain.Keys[0] == "stylus:11",
        "fix6 pinch: stale touch pruned, stylus member kept");
    // Zoom lock: pair pans, scale exact; portrait
    // VerticalOnly pinch still scales (fullscreen both ways).
    Check(ZoomLockLogic.LockedPairPans(
              ZoomLockState.Locked, false, false)
          && ZoomLockLogic.ApplyScale(
              ZoomLockState.Locked, 2.0, 1.4, 0.2, 9) == 2.0
          && PinchZoomLogic.Transform(500, 400, 520, 420, 1.25,
              2.0, 100, 50, 0.2, 9, locked: false,
              verticalOnly: true).Scale == 2.5,
        "fix6 pinch: zoom-lock pan + portrait pinch scales");

    // Continuous palm (1301x409 trigger session): size dip
    // + flicker zero + report gap mid-rub never drop palm;
    // recovery needs no restart; sustained lift ends.
    var cont = new RawPalmTracker();
    Check(cont.Observe(BoardKind.Ir, 1301, 409, 2, 0)
              == (true, true)
          && cont.Observe(BoardKind.Ir, 120, 90, 3, 100)
              == (true, false)   // hand splits, size dips
          && cont.Observe(BoardKind.Ir, 110, 80, 3, 140)
              == (true, false)   // 2nd small report, fast
          && cont.Observe(BoardKind.Ir, 0, 0, 0, 180)
              == (true, false)   // flicker zero
          && cont.Observe(BoardKind.Ir, 1250, 390, 2, 260)
              == (true, false)   // recovered, same session
          && cont.Tick(900) == (true, false) // report gap
          && cont.Observe(BoardKind.Ir, 1301, 409, 2, 950)
              == (true, false)
          && cont.Observe(BoardKind.Ir, 0, 0, 0, 1000)
              == (true, false)
          && cont.Tick(1000 + RawHidPalmLogic.LiftReportHoldMs)
              == (false, true),
        "fix6 palm: dip/flicker/gap held, sustained lift ends");

    // Palm in ALL tools, stamp/sticker included; selected
    // tool preserved by the machine (ToolBefore).
    Check(Enum.GetValues<ToolKind>()
              .All(PalmLogic.PalmEraseAllowedInTool)
          && PalmLogic.PalmEraseAllowedInTool(ToolKind.Stamp),
        "fix6 palm: allowed in every tool incl stamp");
    foreach (var tool in Enum.GetValues<ToolKind>())
    {
        var machine = new PalmGestureMachine();
        var phase = machine.ObserveSinglePalm(
            tool, qualified: true, stylusWriting: false);
        Check(phase == PalmPhase.Erasing
              && machine.ToolBefore == tool
              && machine.Lift() == tool,
            $"fix6 palm: single palm erases in {tool}, tool kept");
    }
    var penGuard = new PalmGestureMachine();
    Check(penGuard.ObserveSinglePalm(ToolKind.Stamp,
              qualified: true, stylusWriting: true)
              != PalmPhase.Erasing,
        "fix6 palm: real pen writing still suppresses palm");

    // Dark-green blank board default; sticky colour wins;
    // existing pages unchanged; colour change = recolour
    // the blank entry (plan changes it, originals skipped).
    Check(PageSequence.DefaultBlankFillColor == "#FF0B3D2E"
          && PageSequence.NewBlankFill(null)
              == PageSequence.DefaultBlankFillColor
          && PageSequence.NewBlankFill("#FFFFFFFF")
              == "#FFFFFFFF",
        "fix6 blank: dark green default, sticky colour wins");
    var greenBlank = new List<PageEntry>
        { PageEntry.Blank(960, 540,
              PageSequence.NewBlankFill(null)) };
    Check(greenBlank[0].IsBlank
          && greenBlank[0].FillColor
              == PageSequence.DefaultBlankFillColor
          && !PageSequence.CloseSavePromptNeeded(
              0, greenBlank, 1),
        "fix6 blank: new board green, untouched closes silent");
    var existing = new List<PageEntry>
    {
        PageEntry.Original(0, 960, 540),
        PageEntry.Blank(960, 540, "#FFFFFFFF"),
    };
    var recolour = ThumbnailMultiSelectModule.PlanColour(
        existing, new[] { 0, 1 }, "#FF112233");
    Check(existing[0].FillColor == null
          && recolour.Changes.Count == 1
          && recolour.SkippedNonBlank == 1,
        "fix6 blank: colour change recolours blank only");
    var sanitized = PageSequence.Sanitize(
        new List<PageEntry?>
        {
            new() { Id = "blank:old", WidthPt = 960,
                    HeightPt = 540, FillColor = "#FFFFFFFF" },
        },
        new List<(double, double)> { (960, 540) });
    Check(sanitized[0].FillColor == "#FFFFFFFF",
        "fix6 blank: existing restored page colour unchanged");
}

// ----- Post16Fix7: zoom lock toggle + pen return -----
{
    // One tap = one toggle: first genuine flavour applies,
    // sequential touch/stylus/mouse twins inside the alias
    // window are absorbed, deliberate unlock tap counts.
    var tapGate = new ZoomLockTapGate();
    var lockState = ZoomLockState.Free;
    void LockTap(double nowMs)
    {
        if (tapGate.TryToggle(nowMs))
            lockState = ZoomLockLogic.Toggle(lockState);
    }
    LockTap(0);            // stylus pen=False finger press
    LockTap(40);           // touch twin, sequential
    LockTap(90);           // promoted-mouse twin
    Check(lockState == ZoomLockState.Locked
          && ZoomLockLogic.IconKey(lockState) == "HandZoomLocked",
        "fix7 lock: one tap toggles once, padlock icon");
    LockTap(600);          // deliberate second tap: unlock
    Check(lockState == ZoomLockState.Free
          && ZoomLockLogic.IconKey(lockState) == "HandZoom",
        "fix7 lock: deliberate re-tap unlocks");
    LockTap(650);          // twin of the unlock tap: inert
    Check(lockState == ZoomLockState.Free,
        "fix7 lock: unlock twin never re-locks");
    // Press gate underneath: triple flavour while down is
    // one genuine press; promoted mouse never applies.
    var pressGate = new ButtonPressGate();
    int pressApplies = 0;
    if (pressGate.TryPress(PressFlavour.Stylus, 71)) pressApplies++;
    if (pressGate.TryPress(PressFlavour.Touch, 72)) pressApplies++;
    if (pressGate.TryPress(PressFlavour.Mouse, 0,
            promotedMouse: true)) pressApplies++;
    Check(pressApplies == 1
          && !pressGate.ClickShouldApply(),
        "fix7 lock: press-apply once, Click twin suppressed");
    pressGate.Release(PressFlavour.Stylus, 71);
    Check(!pressGate.ClickShouldApply()
          && pressGate.ClickShouldApply(),
        "fix7 lock: release Click suppressed, keyboard applies");

    // Locked pinch: pair pans, scale EXACTLY unchanged for
    // spread and together; unlock restores zoom scaling.
    var lockedSpread = ZoomLockLogic.LockedPairStep(
        2.0, 100, 50, centroidDx: 30, centroidDy: -12);
    Check(lockedSpread.Scale == 2.0
          && lockedSpread.OffsetX == 130
          && lockedSpread.OffsetY == 38
          && ZoomLockLogic.LockedPairPans(
                 ZoomLockState.Locked, false, false)
          && !ZoomLockLogic.CanPinch(ZoomLockState.Locked,
                 false, false, false, false, ToolKind.Pen)
          && ZoomLockLogic.ApplyScale(ZoomLockState.Locked,
                 2.0, 1.22, 0.15, 9) == 2.0
          && ZoomLockLogic.ApplyScale(ZoomLockState.Locked,
                 2.0, 0.82, 0.15, 9) == 2.0,
        "fix7 lock: locked pinch pans only, no scale change");
    Check(ZoomLockLogic.CanPinch(ZoomLockState.Free,
              false, false, false, false, ToolKind.Pen)
          && ZoomLockLogic.ApplyScale(ZoomLockState.Free,
                 2.0, 1.22, 0.15, 9) > 2.0
          && PinchZoomLogic.Transform(500, 400, 500, 400,
                 1.22, 2.0, 100, 50, 0.15, 9,
                 locked: false, verticalOnly: false).Scale > 2.0,
        "fix7 lock: unlock restores pinch zoom");

    // Pen return: real pen ends palm NOW inside every hold
    // (dip 450 / zero 180 / silence 800); small reports
    // after cannot resurrect; hand landing again can.
    var penReturn = new RawPalmTracker();
    penReturn.Observe(BoardKind.Ir, 1301, 409, 2, 0);
    penReturn.Observe(BoardKind.Ir, 120, 90, 3, 100); // dip
    Check(penReturn.PalmActive && penReturn.PendingEnd
          && penReturn.EndForPenDown() == (false, true)
          && !penReturn.PalmActive && !penReturn.PendingEnd
          && penReturn.Observe(BoardKind.Ir, 120, 90, 3, 150)
                 == (false, false)
          && penReturn.Tick(5000) == (false, false),
        "fix7 palm: pen down ends dip hold at once, no resurrect");
    var penZero = new RawPalmTracker();
    penZero.Observe(BoardKind.Ir, 1301, 409, 2, 0);
    penZero.Observe(BoardKind.Ir, 0, 0, 0, 100); // flicker/lift
    Check(penZero.PendingEnd
          && penZero.EndForPenDown() == (false, true)
          && penZero.Observe(BoardKind.Ir, 1301, 409, 2, 400)
                 == (true, true),
        "fix7 palm: pen ends zero hold; hand re-land erases again");
    // Fresh-down rule: writer return vs wipe continuity.
    Check(PalmReturnLogic.FreshDownEndsPalm(
              true, realPen: true, bigContact: false,
              pendingEndEvidence: false, msSincePalmActivity: 0)
          && PalmReturnLogic.FreshDownEndsPalm(
              true, realPen: false, bigContact: false,
              pendingEndEvidence: true, msSincePalmActivity: 10)
          && PalmReturnLogic.FreshDownEndsPalm(
              true, realPen: false, bigContact: false,
              pendingEndEvidence: false,
              msSincePalmActivity: PalmReturnLogic.FreshDownStaleMs)
          && !PalmReturnLogic.FreshDownEndsPalm(
              true, realPen: false, bigContact: false,
              pendingEndEvidence: false, msSincePalmActivity: 20)
          && !PalmReturnLogic.FreshDownEndsPalm(
              true, realPen: false, bigContact: true,
              pendingEndEvidence: true, msSincePalmActivity: 500)
          && !PalmReturnLogic.FreshDownEndsPalm(
              false, realPen: true, bigContact: false,
              pendingEndEvidence: true, msSincePalmActivity: 500),
        "fix7 palm: pen/small-after-lift ends, mid-rub/big keeps");
    // Continuity untouched: dip/flicker/gap still held when
    // no pen returns (Fix6 behaviour, stamp palm included).
    var cont7 = new RawPalmTracker();
    Check(cont7.Observe(BoardKind.Ir, 1301, 409, 2, 0)
              == (true, true)
          && cont7.Observe(BoardKind.Ir, 120, 90, 3, 100)
              == (true, false) && cont7.PendingEnd
          && cont7.Observe(BoardKind.Ir, 1250, 390, 2, 300)
              == (true, false) && !cont7.PendingEnd
          && PalmLogic.PalmEraseAllowedInTool(ToolKind.Stamp),
        "fix7 palm: dip recovery same session, stamp palm kept");
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURES");
return failures == 0 ? 0 : 1;
// Test fakes for the Foundation contracts (item 3): consumers
// depend on the interface, so these stand in with no file I/O.
sealed class FakeDiagnostics
    : AhsAnnotate.Foundation.IDiagnosticsService
{
    public List<string> Lines { get; } = new();
    public bool Enabled { get; set; } = true;
    public void Start(string profileDescribe) { }
    public void Activate() { }
    public void Phase(bool startup, string name, double ms) { }
    public void Log(string kind, string detail) =>
        Lines.Add(kind + ":" + detail);
    public void Info(string context, string detail) { }
    public void Artefact(ToolArtefact kind, string detail) { }
    public void Autosave(bool ok, double ms, int strokes,
                         string context) { }
    public void PptxConversion(string detail) { }
    public void Flush(bool final = false) { }
    public void Shutdown() { }
    public void AppendError(Exception? ex,
                            string? context = null) { }
    public void AppendInfo(string message,
                           string? context = null) { }
    public void AppendInfoLazy(Func<string> messageFactory,
                               string? context = null) { }
    public void RecordFrame(double frameMs, bool inkActive) { }
    public void ShapeSample() { }
    public void ShapePainted() { }
    public void ShapeRecognized() { }
    public void EraserSample(int queueDepth) { }
    public void EraserProcessed(double ms, int queueDepth) { }
    public void SliderDragStart() { }
    public void SliderMove() { }
    public void SliderCommit() { }
    public void ArtefactCount(ToolArtefact kind) { }
    public void ShapeSession(string kind, bool intelligent,
                             int samples, int paints, int points,
                             double durationMs) { }
    public void StrokeSession(string pen, double width,
                              double meanEffWidth,
                              double meanPressure,
                              double minPressure, int points) { }
    public void ToolPress(string button, string source,
                          double applyMs, bool applied) { }
    public void Error(string context, string detail) { }
    public void RecordResource(
        MemoryPressureLogic.ResourceSample sample,
        MemoryPressureLogic.PressureLevel level) { }
    public void RecordPressureEvent(
        bool episodeStarted, bool shed, bool warning,
        bool recovered, int shedEntries, long shedBytes) { }
    public double FrameP95Ms => -1;
}

sealed class FakeSettings
    : AhsAnnotate.Foundation.ISettingsService
{
    public InkSettings LoadInkSettings() => new();
    public void SaveInkSettings(InkSettings settings) { }
    public List<string> LoadRecentColors() => new();
    public void SaveRecentColors(IReadOnlyList<string> colors) { }
    public bool LoadClockEnabled() => true;
    public void SaveClockEnabled(bool enabled) { }
}
