namespace AhsAnnotate.Models;

/// <summary>
/// Wet-ink segment rendering policy (item 2, 2026-12-27; the
/// reported Note method in AnyInk's own code): live ink is
/// rendered in retained segments, never by redrawing the whole
/// stroke or the whole canvas per frame, and heavy UI work is
/// deferred/coalesced while the hand is writing so it cannot
/// block the writing path.
///
/// Mechanism, honestly within WPF limits: input, segment
/// recording and visual-tree edits still run on the UI thread
/// (WPF visuals have UI-thread affinity; there is no honest
/// way to record a DrawingVisual off it). What is separate:
///   * each new curve chunk is recorded ONCE into its own
///     retained segment visual — O(new samples), never
///     O(whole stroke) — and only that segment's bounds are
///     dirtied for the render thread;
///   * only the bounded tip window (holdback arc behind the
///     hand) is re-recorded per display frame;
///   * committed-ink polish rasterises on the ink worker
///     thread, erase cutting on the erase worker, autosave
///     serialisation on the backend worker — all paused or
///     deferred while ink is active (ShouldDeferUiWork);
///   * highlighter segments are OPAQUE geometry under one
///     group opacity (GroupOpacity): translucency is applied
///     once to the whole wet stroke, so segment joints and
///     the tip overlap can neither double-darken nor leave
///     the light dashes translucent chunk joints showed.
///     The one cost WPF charges for group opacity is an
///     intermediate surface over the wet stroke's bounds on
///     the render thread — bounded by the stroke, never the
///     canvas, and no CPU recording of old segments.
///
/// One path on every PC (item 1): these numbers never vary by
/// hardware profile. Pure logic, no WPF: LogicTests cover it.
/// </summary>
public static class WetInkSegmentLogic
{
    /// <summary>Axis-aligned dirty rectangle in ink coordinates
    /// (page points on the page canvas, DIP on the overlay).</summary>
    public readonly record struct SegmentRect(
        double X, double Y, double Width, double Height)
    {
        public double Area =>
            Math.Max(0, Width) * Math.Max(0, Height);
        public bool IsEmpty => Width <= 0 || Height <= 0;

        public SegmentRect Union(SegmentRect other)
        {
            if (IsEmpty) return other;
            if (other.IsEmpty) return this;
            double x = Math.Min(X, other.X);
            double y = Math.Min(Y, other.Y);
            double r = Math.Max(X + Width, other.X + other.Width);
            double b = Math.Max(Y + Height, other.Y + other.Height);
            return new SegmentRect(x, y, r - x, b - y);
        }

        public SegmentRect Inflate(double pad) => IsEmpty
            ? this
            : new SegmentRect(X - pad, Y - pad,
                              Width + pad * 2, Height + pad * 2);

        /// <summary>Same rect in display DIP at a view scale.</summary>
        public SegmentRect Scaled(double scale) => new(
            X * scale, Y * scale, Width * scale, Height * scale);
    }

    /// <summary>Dirty bounds of one ribbon segment from its two
    /// edge chains, padded for anti-aliasing spill. This is the
    /// area WPF must re-rasterise for the segment; everything
    /// outside it is retained.</summary>
    public static SegmentRect BoundsOf(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights,
        double pad = 1.0)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        void Eat(IReadOnlyList<(double X, double Y)> pts)
        {
            for (int i = 0; i < pts.Count; i++)
            {
                if (pts[i].X < minX) minX = pts[i].X;
                if (pts[i].Y < minY) minY = pts[i].Y;
                if (pts[i].X > maxX) maxX = pts[i].X;
                if (pts[i].Y > maxY) maxY = pts[i].Y;
            }
        }
        Eat(lefts);
        Eat(rights);
        if (minX == double.MaxValue)
            return new SegmentRect(0, 0, 0, 0);
        return new SegmentRect(minX, minY,
            maxX - minX, maxY - minY).Inflate(pad);
    }

    /// <summary>Dirty bounds of a capsule (eraser segment):
    /// the segment's box grown by the eraser radius.</summary>
    public static SegmentRect CapsuleBounds(
        double ax, double ay, double bx, double by, double radius)
    {
        double x = Math.Min(ax, bx) - radius;
        double y = Math.Min(ay, by) - radius;
        return new SegmentRect(x, y,
            Math.Abs(bx - ax) + radius * 2,
            Math.Abs(by - ay) + radius * 2);
    }

    /// <summary>Fraction of the canvas one dirty rect covers
    /// (0..1, clamped). Segment evidence in diagnostics is
    /// this number per segment/tip, never a full-canvas 1.0
    /// on the writing path.</summary>
    public static double DirtyFraction(
        SegmentRect dirty, double canvasWidth, double canvasHeight)
    {
        double canvas = canvasWidth * canvasHeight;
        if (canvas <= 0 || dirty.IsEmpty) return 0;
        return Math.Clamp(dirty.Area / canvas, 0, 1);
    }

    // ----- segment emission (same numbers as the screen
    // overlay's ScreenLiveInkLogic; LogicTests pin them equal
    // so page, overlay and multitouch emit identically) -----

    /// <summary>Arc kept in the redrawn tip behind the hand:
    /// past the end taper, so an emitted sample's width is
    /// already final and never changes on lift.</summary>
    public static double HoldbackArc(double width, InkProfile profile,
                                     bool pressureSensitive) =>
        pressureSensitive
            ? Math.Max(InkGeometry.TaperLength(width, profile) + 1, 10.0)
            : 12.0;

    /// <summary>Smallest emitted chunk worth a retained visual.
    /// Highlighter chunks are longer: fewer joints, and under
    /// group opacity joints are invisible either way.</summary>
    public static double MinBatchArc(bool isHighlighter) =>
        isHighlighter ? 48.0 : 12.0;

    /// <summary>How many pending curve samples may emit into a
    /// retained segment now (holdback + batching, bounded tip).
    /// Identical rule to ScreenLiveInkLogic.EmitCount.</summary>
    public static int EmitCount(
        IReadOnlyList<double> cumArcFromAnchor,
        double arcFromAnchorToTip,
        double holdbackArc, double minBatchArc, int maxPending)
    {
        double limit = arcFromAnchorToTip - holdbackArc;
        int emit = 0;
        while (emit < cumArcFromAnchor.Count &&
               cumArcFromAnchor[emit] <= limit)
            emit++;
        if (emit == 0) return 0;
        if (cumArcFromAnchor[emit - 1] < minBatchArc &&
            cumArcFromAnchor.Count < maxPending)
            return 0;
        return emit;
    }

    /// <summary>Retained segment visuals per wet stroke before
    /// they bake into one retained visual (bounds the visual
    /// tree on a very long stroke; baking replays drawings,
    /// it never re-outlines ink).</summary>
    public const int MaxSegmentVisuals = 160;

    // ----- group opacity (highlighter joints) -----

    /// <summary>Alpha every wet segment/tip brush carries:
    /// fully opaque. Translucency lives once on the group
    /// (GroupOpacity), so overlaps composite exactly like
    /// one whole-stroke geometry — no darker joints, no
    /// light AA dashes, live shape = committed shape.</summary>
    public const int SegmentBrushAlpha = 255;

    /// <summary>Opacity applied once to the whole wet-ink
    /// group. Pen ink is 1 (opaque, colour alpha ignored,
    /// exactly like committed ink); highlighter is its
    /// committed alpha: colour alpha × effective opacity,
    /// the same product ExportService paints committed
    /// highlighter with, so lift changes nothing.</summary>
    public static double GroupOpacity(
        bool isHighlighter, int colorAlpha, double effectiveOpacity)
    {
        if (!isHighlighter) return 1.0;
        double a = Math.Clamp(colorAlpha, 0, 255) / 255.0;
        return Math.Clamp(
            a * Math.Clamp(effectiveOpacity, 0.02, 1.0), 0.02, 1.0);
    }

    // ----- writing path vs UI work -----

    /// <summary>Work that can contend with the hand.</summary>
    public enum UiWorkKind
    {
        /// <summary>Recording the new wet segment/tip itself.</summary>
        InkRender,
        /// <summary>Eraser mask preview under the hand.</summary>
        ErasePreview,
        /// <summary>Toolbar/chrome press: always wins, at once.</summary>
        ToolPress,
        /// <summary>Committed-ink supersample polish apply.</summary>
        PolishApply,
        /// <summary>Autosave snapshot capture + write.</summary>
        Autosave,
        /// <summary>Thumbnail panel build/refresh.</summary>
        Thumbnails,
        /// <summary>Page bitmap re-render at a new DPI.</summary>
        PageRender,
        /// <summary>Clock colour sampling / toolbar glass sync.</summary>
        ChromeSync,
        /// <summary>Session/settings persistence writes.</summary>
        Persistence,
        /// <summary>Timer cache cleanup (item 4): evicting
        /// page/preview/thumbnail bitmaps to budget.</summary>
        CacheCleanup,
    }

    /// <summary>True when this work must wait until the hand
    /// lifts (deferred + coalesced, never dropped): heavy UI
    /// work must not block writing. Ink, eraser preview and
    /// toolbar presses are never deferred — ink is immediate
    /// on input and a toolbar press always wins.</summary>
    public static bool ShouldDeferUiWork(
        UiWorkKind kind, bool inkActive) =>
        inkActive && kind is UiWorkKind.PolishApply
            or UiWorkKind.Autosave or UiWorkKind.Thumbnails
            or UiWorkKind.PageRender or UiWorkKind.ChromeSync
            or UiWorkKind.Persistence
            or UiWorkKind.CacheCleanup;

    /// <summary>Re-check delay for deferred UI work while ink
    /// stays active: short enough that lift feels instant,
    /// long enough that timers never spin against the hand.</summary>
    public const int DeferredUiRetryMs = 300;
}

/// <summary>
/// Per-stroke segment-rendering evidence for diagnostics:
/// segments emitted, tip redraws, dirty area vs canvas, and
/// full-canvas redraws on the writing path (must stay 0).
/// Counters only — recording never formats strings or does
/// I/O; the summary line is built once, throttled, off the
/// per-sample path (stroke end / erase-session end).
/// </summary>
public sealed class WetInkSegmentStats
{
    public int Segments { get; private set; }
    public int TipRedraws { get; private set; }
    public int FullRedraws { get; private set; }
    public double DirtyAreaTotal { get; private set; }
    public double DirtyFractionMax { get; private set; }
    public double CanvasArea { get; private set; }

    public void Reset()
    {
        Segments = 0;
        TipRedraws = 0;
        FullRedraws = 0;
        DirtyAreaTotal = 0;
        DirtyFractionMax = 0;
        CanvasArea = 0;
    }

    private void Note(WetInkSegmentLogic.SegmentRect dirtyDip,
                      double canvasWidth, double canvasHeight)
    {
        CanvasArea = Math.Max(CanvasArea,
                              canvasWidth * canvasHeight);
        DirtyAreaTotal += dirtyDip.Area;
        double fraction = WetInkSegmentLogic.DirtyFraction(
            dirtyDip, canvasWidth, canvasHeight);
        if (fraction > DirtyFractionMax)
            DirtyFractionMax = fraction;
    }

    /// <summary>One retained segment recorded; dirtyDip is its
    /// bounds in display DIP.</summary>
    public void RecordSegment(
        WetInkSegmentLogic.SegmentRect dirtyDip,
        double canvasWidth, double canvasHeight)
    {
        Segments++;
        Note(dirtyDip, canvasWidth, canvasHeight);
    }

    /// <summary>One bounded tip-window redraw.</summary>
    public void RecordTip(
        WetInkSegmentLogic.SegmentRect dirtyDip,
        double canvasWidth, double canvasHeight)
    {
        TipRedraws++;
        Note(dirtyDip, canvasWidth, canvasHeight);
    }

    /// <summary>A whole-canvas redraw on the writing path.
    /// Counted so diagnostics can prove it never happens;
    /// no segment-path caller should ever call this.</summary>
    public void RecordFullRedraw() => FullRedraws++;

    public bool HasEvidence => Segments > 0 || TipRedraws > 0;

    /// <summary>One diagnostics line: segments, tip redraws,
    /// mean/max dirty fraction of the canvas, full redraws.
    /// Built at stroke/session end only, never per sample.</summary>
    public string Summary(string surface, string tool)
    {
        int paints = Segments + TipRedraws;
        double mean = paints > 0 && CanvasArea > 0
            ? DirtyAreaTotal / paints / CanvasArea : 0;
        return $"surface={surface} tool={tool} " +
               $"segments={Segments} tipRedraws={TipRedraws} " +
               $"dirtyMeanPct={mean * 100:0.00} " +
               $"dirtyMaxPct={DirtyFractionMax * 100:0.00} " +
               $"fullRedraws={FullRedraws}";
    }
}
