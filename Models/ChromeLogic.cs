using System.Globalization;

namespace AhsAnnotate.Models;

/// <summary>Pure helpers for the collapsible toolbar pill and the clock
/// overlay. WPF-free so they can be unit-tested headlessly.</summary>
public static class ChromeLogic
{
    /// <summary>Movement (px) below which a press counts as a tap, not a
    /// drag. Generous enough for touch/smartboard fingers.</summary>
    public const double TapThreshold = 8.0;

    public static bool IsTap(double dx, double dy) =>
        Math.Sqrt(dx * dx + dy * dy) <= TapThreshold;

    /// <summary>
    /// Canonical child order for a toolbar panel: identity when
    /// not flipped, exact reverse when flipped. Flip is a physical
    /// reorder of the existing children (toolbar, colour dots,
    /// thickness circles) from their captured canonical order —
    /// never a mirror transform — so every icon and label stays
    /// upright and readable, and flipping back restores the exact
    /// original order.
    /// </summary>
    public static int[] ToolbarOrder(int childCount, bool flipped)
    {
        if (childCount <= 0) return Array.Empty<int>();
        var order = new int[childCount];
        for (int i = 0; i < childCount; i++)
            order[i] = flipped ? childCount - 1 - i : i;
        return order;
    }

    /// <summary>Clamps a floating element's top-left inside the stage.</summary>
    public static (double X, double Y) ClampPosition(
        double x, double y, double elementW, double elementH,
        double stageW, double stageH)
    {
        double maxX = Math.Max(0, stageW - elementW);
        double maxY = Math.Max(0, stageH - elementH);
        return (Math.Clamp(x, 0, maxX), Math.Clamp(y, 0, maxY));
    }

    /// <summary>Selection actions stack: right of the shape's right
    /// corner, top-aligned; flips to the left side when the stage
    /// edge leaves no room, always clamped inside the stage.</summary>
    public static (double X, double Y) SelectionActionsPosition(
        double shapeLeft, double shapeTop, double shapeRight,
        double actionsW, double actionsH, double stageW, double stageH,
        double gap = 2)
    {
        double x = shapeRight + gap;
        if (x + actionsW > stageW - 4)
            x = shapeLeft - gap - actionsW;
        return ClampPosition(x, shapeTop, actionsW, actionsH, stageW, stageH);
    }

    /// <summary>
    /// Top-left margin that puts a toolbar so one of its buttons'
    /// centre lands exactly on a target centre (Screen annotate: the
    /// overlay toolbar is placed so its Screen button sits where the
    /// main toolbar's Screen button was just clicked — same place,
    /// so clicking again in the same spot returns). The toolbar is
    /// clamped inside the stage; only when the target is too close
    /// to an edge for the whole toolbar to fit does the button land
    /// as close as the clamp allows.
    /// </summary>
    public static (double X, double Y) ToolbarMarginForButtonCentre(
        double targetCentreX, double targetCentreY,
        double buttonCentreInToolbarX, double buttonCentreInToolbarY,
        double toolbarW, double toolbarH, double stageW, double stageH) =>
        ClampPosition(targetCentreX - buttonCentreInToolbarX,
                      targetCentreY - buttonCentreInToolbarY,
                      toolbarW, toolbarH, stageW, stageH);

    /// <summary>Default collapsed-pill spot: bottom-LEFT corner with a
    /// small margin, inside the stage (teacher's preference: the round
    /// bubble tucks into the left side by default).</summary>
    public static (double X, double Y) CornerPosition(
        double elementW, double elementH, double stageW, double stageH,
        double margin = 16) =>
        BubbleSidePosition(false, elementW, elementH, stageW, stageH, margin);

    /// <summary>Collapsed bubble side follows the toolbar flip
    /// (teacher 2026-12-24): tools flipped to the right -> bubble
    /// tucks bottom-RIGHT; normal order -> bottom-LEFT. Symmetric:
    /// expanding returns the toolbar in the same orientation, and
    /// collapsing again lands on the same side. A remembered Y
    /// (teacher dragged the bubble up) is kept; X always follows
    /// the flip side so the bubble never strands opposite.</summary>
    public static (double X, double Y) BubbleSidePosition(
        bool flipped, double elementW, double elementH,
        double stageW, double stageH, double margin = 16,
        double? rememberedY = null)
    {
        double x = flipped ? stageW - elementW - margin : margin;
        double y = rememberedY ?? stageH - elementH - margin;
        return ClampPosition(x, y, elementW, elementH, stageW, stageH);
    }

    /// <summary>
    /// Maps the clock's bounds in canvas (stage) coordinates to a pixel
    /// rectangle in the rendered page bitmap, through the current view
    /// transform (offset + scale, DIP per PDF point). The rectangle is
    /// always clamped INTO the bitmap: when the clock sits off-page
    /// (page narrower than the stage, panned, fit-page side margins)
    /// the nearest page edge strip is sampled instead of giving up, so
    /// a white page still yields dark digits. Null only when inputs are
    /// degenerate (no page size / no bitmap / zero scale).
    /// </summary>
    public static (int X, int Y, int W, int H)? ClockSampleRegion(
        double clockLeft, double clockTop, double clockW, double clockH,
        double viewOffsetX, double viewOffsetY, double viewScale,
        double pageWidthPt, double pageHeightPt,
        int bitmapW, int bitmapH)
    {
        if (viewScale <= 0 || pageWidthPt <= 0 || pageHeightPt <= 0 ||
            bitmapW <= 0 || bitmapH <= 0 || clockW <= 0 || clockH <= 0)
            return null;
        double pxPerPtX = bitmapW / pageWidthPt;
        double pxPerPtY = bitmapH / pageHeightPt;
        double x0 = (clockLeft - viewOffsetX) / viewScale * pxPerPtX;
        double y0 = (clockTop - viewOffsetY) / viewScale * pxPerPtY;
        double x1 = (clockLeft + clockW - viewOffsetX) / viewScale * pxPerPtX;
        double y1 = (clockTop + clockH - viewOffsetY) / viewScale * pxPerPtY;
        // Clamp both corners into the bitmap (nearest-edge sampling).
        int cx0 = (int)Math.Clamp(Math.Round(Math.Min(x0, x1)), 0, bitmapW - 1);
        int cy0 = (int)Math.Clamp(Math.Round(Math.Min(y0, y1)), 0, bitmapH - 1);
        int cx1 = (int)Math.Clamp(Math.Round(Math.Max(x0, x1)), cx0 + 1, bitmapW);
        int cy1 = (int)Math.Clamp(Math.Round(Math.Max(y0, y1)), cy0 + 1, bitmapH);
        return (cx0, cy0, cx1 - cx0, cy1 - cy0);
    }

    // ----- Responsive chrome (smartboard scaling) -----
    // Smartboards often run Windows display scaling 150-200%, so a
    // 4K/1080p board may give the app only ~1280 DIP of width while
    // the fixed-size chrome was designed for a wide monitor. These
    // pure helpers decide how chrome shrinks to fit; the page view
    // itself is never touched.

    /// <summary>
    /// THE responsive formula: one uniform UI scale for every piece
    /// of chrome (top bar, bottom toolbar, panels, popovers, clock,
    /// bubble) so the whole UI fits beautifully on ANY monitor.
    ///
    /// Baseline design size is 1920x1080 DIP (scale 1). The scale
    /// follows the smaller of width/height ratios, clamped to
    /// [0.62, 1.15]: never so small that touch targets die, never
    /// oversized on a 4K board at 100% scaling. A final fit cap
    /// guarantees the widest bars (top bar / toolbar natural widths)
    /// always fit the window width with everything visible — if a
    /// tiny window forces below the floor, fit wins over the floor
    /// (nothing cut off, ever).
    ///
    /// Examples (DIP): 3840x2160 (4K@100%) -> 1.15; 2560x1440 ->
    /// 1.15; 1920x1080 -> 1; 1920x1080 board @150% (=1280x720 DIP)
    /// and 4K board @300% (also 1280x720) -> 0.667; 1366x768 laptop
    /// -> 0.711; 1280x800 -> 0.667.
    /// </summary>
    public static double UiScale(double windowWidth, double windowHeight,
                                 double topBarNaturalWidth,
                                 double toolbarNaturalWidth)
    {
        if (windowWidth <= 0 || windowHeight <= 0) return 1;
        double baseline = Math.Min(windowWidth / 1920.0,
                                   windowHeight / 1080.0);
        double scale = Math.Clamp(baseline, 0.62, 1.15);
        double fit = double.PositiveInfinity;
        if (topBarNaturalWidth > 0)
            fit = Math.Min(fit, (windowWidth - 16) / topBarNaturalWidth);
        if (toolbarNaturalWidth > 0)
            fit = Math.Min(fit, windowWidth * 0.92 / toolbarNaturalWidth);
        return Math.Min(scale, fit);
    }

    /// <summary>Clamp a popover/panel width to the stage with margins,
    /// never below a usable minimum unless the stage itself is tiny.</summary>
    public static double ClampPanelWidth(double designWidth, double stageWidth,
                                         double margin = 24, double minWidth = 220)
    {
        if (stageWidth <= 0) return designWidth;
        double avail = Math.Max(160, stageWidth - margin);
        return Math.Clamp(Math.Min(designWidth, avail), Math.Min(minWidth, avail), avail);
    }

    /// <summary>Left margin for a popover so it never runs off the
    /// right edge of the stage.</summary>
    public static double ClampPopoverLeft(double desiredLeft, double popWidth,
                                          double stageWidth, double margin = 12)
    {
        if (stageWidth <= 0) return desiredLeft;
        double maxLeft = Math.Max(margin, stageWidth - popWidth - margin);
        return Math.Clamp(desiredLeft, margin, maxLeft);
    }

    /// <summary>
    /// Pointer-tool slide swipe, natural page-turn direction
    /// (teacher's correction): swipe right-to-left (dx &lt; 0) =
    /// NEXT slide in sequence, left-to-right = PREVIOUS, exactly
    /// like turning a page / phone gallery. Returns +1 (next),
    /// -1 (previous) or 0 (not a swipe). Must travel 56+ DIP, be
    /// clearly horizontal, and be long (110+) or a quick flick.
    /// </summary>
    public static int SwipeSlideDirection(double dx, double dy, double elapsedMs)
    {
        double ax = Math.Abs(dx), ay = Math.Abs(dy);
        if (ax < 56) return 0;
        if (ax < ay * 1.35) return 0;
        double velocity = ax / Math.Max(1, elapsedMs) * 1000;
        if (ax < 110 && velocity < 260) return 0;
        return dx < 0 ? 1 : -1;
    }

    /// <summary>Pen thickness presets (small/medium/large circles);
    /// canonical values live in InkPalette with the highlighter's.</summary>
    public static readonly double[] ThicknessPresets =
        InkPalette.PenThicknessPresets;

    /// <summary>Clock text from Windows system time, 12-hour with
    /// seconds, e.g. "5:18:42 PM" (teacher confirmed: keep format).</summary>
    public static string FormatClock(DateTime now) =>
        now.ToString("h:mm:ss tt", CultureInfo.InvariantCulture);

    /// <summary>Fullscreen cursor rule (teacher): while writing, no
    /// cursor/icon at all — only ink. Otherwise the pointer shows so
    /// he can see where the mouse is, and hides only after a few
    /// seconds idle in fullscreen; any move brings it back. Windowed
    /// mode never idle-hides.</summary>
    public const double CursorIdleHideMs = 3000;
    public static bool ShouldHideCursor(bool fullscreen, bool writing,
                                        double idleMs, bool sliding = false) =>
        writing || sliding || (fullscreen && idleMs >= CursorIdleHideMs);
}

/// <summary>
/// One-slide-per-swipe gate: after a swipe fires, no further swipe
/// is accepted until the finger/mouse lifts AND a short cooldown
/// passes. Stops one board swipe jumping 2-3 slides when mouse,
/// stylus and touch paths overlap or the drag continues after the
/// page change. Pure/time-injected for headless tests.
/// </summary>
public sealed class SwipeGate
{
    public const double CooldownMs = 650;
    private double _lastFireMs = double.NegativeInfinity;
    private bool _liftedSinceFire = true;

    /// <summary>True (and locks) when this swipe may change the slide.</summary>
    public bool TryFire(double nowMs)
    {
        if (!_liftedSinceFire) return false;
        if (nowMs - _lastFireMs < CooldownMs) return false;
        _lastFireMs = nowMs;
        _liftedSinceFire = false;
        return true;
    }

    /// <summary>Finger/mouse lifted: next gesture may swipe again
    /// (still subject to the cooldown).</summary>
    public void Lift() => _liftedSinceFire = true;
}
