namespace AhsAnnotate.Models;

/// <summary>
/// Pure view-geometry logic (no WPF types, headless-testable): the
/// no-blank-space clamp and the flush fit calculations.
///
/// Rule: the page may never reveal blank space beyond its edges.
/// - Scaled page larger than the viewport on an axis: the offset stays in
///   [viewport - page, 0], so scrolling stops exactly flush with the
///   page edge — zero margin, zero blank.
/// - Scaled page smaller than the viewport: the page is centred on that
///   axis and locked there (it cannot be dragged into blank space).
/// </summary>
public static class ViewGeometry
{
    /// <summary>Clamp one axis offset so no blank shows beyond the page edge.</summary>
    public static double ClampAxis(double viewport, double scaledPage, double offset)
    {
        if (viewport <= 0 || scaledPage <= 0) return offset;
        if (scaledPage >= viewport)
            return Math.Clamp(offset, viewport - scaledPage, 0);
        return (viewport - scaledPage) / 2; // smaller: centred + locked
    }

    /// <summary>
    /// Clamp both axes. When <paramref name="preserveX"/> is set (Vertical-only
    /// movement) X is left exactly as-is while the page is at least as wide
    /// as the viewport; a narrower page is still centred so no blank shows.
    /// </summary>
    public static (double X, double Y) ClampOffset(
        double viewportW, double viewportH,
        double pageWPt, double pageHPt, double scale,
        double offsetX, double offsetY, bool preserveX = false)
    {
        double scaledW = pageWPt * scale;
        double scaledH = pageHPt * scale;
        // Preserve X only inside the no-blank interval; a resize
        // must never leave blank space stranded on the right.
        double x = preserveX && scaledW >= viewportW
            ? Math.Clamp(offsetX, viewportW - scaledW, 0)
            : ClampAxis(viewportW, scaledW, offsetX);
        double y = ClampAxis(viewportH, scaledH, offsetY);
        return (x, y);
    }

    /// <summary>
    /// Fit Width: page fills the viewport width exactly (no side margin),
    /// top flush with the viewport top when taller than the viewport,
    /// vertically centred when shorter. Scale is clamped by the caller;
    /// the returned offset is then clamped again, so an extreme page that
    /// hits the scale limits still shows no blank.
    /// </summary>
    public static (double Scale, double X, double Y) FitWidth(
        double viewportW, double viewportH, double pageWPt, double pageHPt,
        double minScale, double maxScale)
    {
        double scale = Math.Clamp(viewportW / pageWPt, minScale, maxScale);
        double scaledW = pageWPt * scale;
        double scaledH = pageHPt * scale;
        double x = ClampAxis(viewportW, scaledW, (viewportW - scaledW) / 2);
        double y = scaledH >= viewportH ? 0 : (viewportH - scaledH) / 2;
        return (scale, x, y);
    }

    /// <summary>
    /// Fit Page: whole page visible, flush with the viewport on the
    /// limiting axis (no top/bottom blank when height limits, no side
    /// blank when width limits), centred on the other axis. The page is
    /// never stretched or distorted.
    /// </summary>
    public static (double Scale, double X, double Y) FitPage(
        double viewportW, double viewportH, double pageWPt, double pageHPt,
        double minScale, double maxScale)
    {
        double scale = Math.Clamp(
            Math.Min(viewportW / pageWPt, viewportH / pageHPt), minScale, maxScale);
        double x = ClampAxis(viewportW, pageWPt * scale, (viewportW - pageWPt * scale) / 2);
        double y = ClampAxis(viewportH, pageHPt * scale, (viewportH - pageHPt * scale) / 2);
        return (scale, x, y);
    }

    /// <summary>
    /// Slide-changer continuity (portrait A4 at Fit Width is taller
    /// than the viewport, so only part of a page is visible): a
    /// sequential step lands flush where the visible part ended, with
    /// no gap and nothing skipped or repeated.
    /// - Next (+1): the new page's top edge is flush with the viewport
    ///   top (offsetY = 0) — reading continues at its first line,
    ///   exactly after the previous page's bottom.
    /// - Previous (-1): the new page's bottom edge is flush with the
    ///   viewport bottom (offsetY = viewportH - scaledH) — scrolling
    ///   up continues into its last line.
    /// - A page no taller than the viewport is centred either way.
    /// Keeping the old offset instead (the old button behaviour) hid
    /// the top of the next page / bottom of the previous one: a gap.
    /// </summary>
    public static double ContinuationOffsetY(
        double viewportH, double pageHPt, double scale, int direction)
    {
        double scaledH = pageHPt * scale;
        if (scaledH <= viewportH) return (viewportH - scaledH) / 2;
        return direction > 0 ? 0 : viewportH - scaledH;
    }

    /// <summary>Back-compat alias for <see cref="ContinuationOffsetY"/>.</summary>
    public static double PageEntryOffsetY(
        double viewportH, double pageHPt, double scale, int direction) =>
        ContinuationOffsetY(viewportH, pageHPt, scale, direction);

    /// <summary>
    /// Entry direction for a slide-changer move (buttons, keys, wheel
    /// edge, swipe, slider, thumbnails, go-to): an adjacent step is a
    /// continuation (+1 next / -1 previous, flush as above); a jump
    /// over pages lands at the chosen page's top (+1); staying put is
    /// 0 (offset untouched).
    /// </summary>
    public static int EntryDirectionFor(int currentPage, int targetPage)
    {
        int diff = targetPage - currentPage;
        if (diff == 0) return 0;
        if (Math.Abs(diff) == 1) return Math.Sign(diff);
        return 1;
    }

    /// <summary>
    /// Converts a physical-pixel monitor rectangle (Win32 rcMonitor, the
    /// FULL monitor including the taskbar area — never rcWork) into WPF
    /// device-independent units for Window Left/Top/Width/Height.
    /// </summary>
    public static (double Left, double Top, double Width, double Height) PhysicalToDipRect(
        double physLeft, double physTop, double physRight, double physBottom,
        double dpiScaleX, double dpiScaleY)
    {
        if (dpiScaleX <= 0) dpiScaleX = 1;
        if (dpiScaleY <= 0) dpiScaleY = 1;
        return (physLeft / dpiScaleX, physTop / dpiScaleY,
                (physRight - physLeft) / dpiScaleX,
                (physBottom - physTop) / dpiScaleY);
    }

    /// <summary>Pages kept in the render cache: previous, current, next only.</summary>
    public static IReadOnlyList<int> CacheWindow(int current, int pageCount)
        => CacheWindow(current, pageCount, 1);

    /// <summary>Radius 2 for landscape slides: a 16:9 slide
    /// bitmap is a fraction of an A4 portrait one, so keeping
    /// two neighbours each way is cheap and slide flips in
    /// either direction hit the cache instead of loading.</summary>
    public static IReadOnlyList<int> CacheWindow(
        int current, int pageCount, int radius)
    {
        radius = Math.Clamp(radius, 0, 4);
        var pages = new List<int>(radius * 2 + 1);
        for (int p = current - radius; p <= current + radius; p++)
            if (p >= 0 && p < pageCount) pages.Add(p);
        return pages;
    }
}

/// <summary>
/// Page-movement lock rules (pure, headless-testable). Fullscreen
/// default follows the page: portrait (incl. square) scrolls
/// VerticalOnly, landscape is Locked. Entering fullscreen saves
/// the prior mode; leaving restores it — unless the teacher
/// manually chose a mode during that fullscreen session (lock
/// menu or K cycle), in which case the manual choice sticks
/// across page swaps and out of fullscreen. While not manual,
/// a page swap in fullscreen reapplies the new page's default.
/// </summary>
public static class MoveLockLogic
{
    /// <summary>Fullscreen default for a page size. Unknown size
    /// (no page yet) keeps <paramref name="current"/>; the first
    /// page swap in fullscreen then applies the real default.</summary>
    public static MoveLock DefaultForPage(double widthPt, double heightPt,
                                          MoveLock current) =>
        widthPt <= 0 || heightPt <= 0 ? current
        : widthPt > heightPt ? MoveLock.Locked
        : MoveLock.VerticalOnly;

    /// <summary>K-key cycle: Free -> VerticalOnly -> Locked -> Free.</summary>
    public static MoveLock Next(MoveLock mode) => mode switch
    {
        MoveLock.Free => MoveLock.VerticalOnly,
        MoveLock.VerticalOnly => MoveLock.Locked,
        _ => MoveLock.Free,
    };

    /// <summary>Enter fullscreen: apply the page default, remember
    /// the prior mode, manual flag cleared.</summary>
    public static (MoveLock Mode, MoveLock Prior, bool Manual)
        EnterFullscreen(MoveLock current, double widthPt, double heightPt) =>
        (DefaultForPage(widthPt, heightPt, current), current, false);

    /// <summary>Exit fullscreen: restore the prior mode unless the
    /// teacher manually chose one during fullscreen.</summary>
    public static MoveLock ExitFullscreen(MoveLock current, MoveLock prior,
                                          bool manual) =>
        manual ? current : prior;

    /// <summary>Page swapped: in fullscreen with no manual choice,
    /// reapply the new page's default; otherwise unchanged.</summary>
    public static MoveLock PageSwap(MoveLock current, double widthPt,
                                    double heightPt, bool fullscreen,
                                    bool manual) =>
        fullscreen && !manual
            ? DefaultForPage(widthPt, heightPt, current)
            : current;
}

/// <summary>
/// Toolbar zoom +/- steps (pure, headless-testable). One click moves
/// the zoom label by exactly ONE percent point (100% -> 101%), never
/// the old x1.25 jump. Press-and-hold: after a short delay the zoom
/// repeats continuously and accelerates — the repeat interval shrinks
/// and the per-tick relative step grows (both capped) — so a hold
/// sweeps fast without the first moment lurching. Direction is +1
/// (in) / -1 (out); percents are the label percent (100 = true size).
/// </summary>
public static class ZoomStepLogic
{
    /// <summary>Hold time before continuous repeat starts: a normal
    /// click (press+release inside this) is exactly one 1% step.</summary>
    public const double HoldDelayMs = 350;

    /// <summary>Label percent one click lands on: the displayed
    /// (rounded) percent plus/minus one point.</summary>
    public static double ClickTargetPercent(double currentPercent, int direction)
    {
        double shown = Math.Round(currentPercent,
                                  MidpointRounding.AwayFromZero);
        return Math.Max(1, shown + Math.Sign(direction));
    }

    /// <summary>Zoom factor for one click: exactly one percent point
    /// on the label from wherever the view currently sits.</summary>
    public static double ClickFactor(double currentPercent, int direction)
    {
        if (currentPercent <= 0) return 1;
        return ClickTargetPercent(currentPercent, direction) / currentPercent;
    }

    /// <summary>Interval before repeat tick <paramref name="repeatIndex"/>
    /// (0-based): starts gentle, accelerates to a fast floor.</summary>
    public static double HoldIntervalMs(int repeatIndex)
    {
        int r = Math.Max(0, repeatIndex);
        return Math.Max(16, 90 * Math.Pow(0.84, r));
    }

    /// <summary>Relative step of repeat tick <paramref name="repeatIndex"/>:
    /// 1.2% growing to a 5% cap, so holding sweeps exponentially like
    /// a pinch instead of crawling one point at a time at high zoom.</summary>
    public static double HoldRelativeStep(int repeatIndex)
    {
        int r = Math.Max(0, repeatIndex);
        return Math.Min(0.05, 0.012 * Math.Pow(1.16, r));
    }

    /// <summary>Zoom factor for one hold-repeat tick.</summary>
    public static double HoldFactor(int direction, int repeatIndex) =>
        1 + Math.Sign(direction) * HoldRelativeStep(repeatIndex);
}

/// <summary>
/// Which zoom-button Clicks to swallow after a press already
/// stepped (pure, headless-testable). Suppression is PER DIRECTION:
/// the old single shared flag meant a second finger pressing the
/// OPPOSITE button while the first was held consumed the first
/// press's suppression with its own Click, so the first button's
/// Click then stepped a second time (or the opposite stepped,
/// depending on release order). Now each direction carries its own
/// pending suppression: a stepped press suppresses its own Click,
/// an ignored opposite press (second finger while a hold is
/// active) suppresses its Click too — it must do nothing — and
/// neither can consume the other's. A Click with no press behind
/// it (keyboard) is never suppressed. The generation guards the
/// deferred clear after release: clearing an old press must not
/// erase a newer press's suppression in the same direction.
/// </summary>
public sealed class ZoomClickSuppression
{
    private bool _pendingIn;
    private bool _pendingOut;
    private int _generationIn;
    private int _generationOut;

    /// <summary>Record a press in <paramref name="direction"/>
    /// (+1 in / -1 out), stepped or ignored: its Click is
    /// suppressed either way. Returns the press generation for
    /// the deferred clear.</summary>
    public int Press(int direction)
    {
        if (direction > 0) { _pendingIn = true; return ++_generationIn; }
        _pendingOut = true; return ++_generationOut;
    }

    /// <summary>True when this direction's Click is the tail of a
    /// recorded press and must be swallowed (consumed once).</summary>
    public bool ConsumeClick(int direction)
    {
        if (direction > 0)
        {
            bool pending = _pendingIn;
            _pendingIn = false;
            return pending;
        }
        bool pendingOut = _pendingOut;
        _pendingOut = false;
        return pendingOut;
    }

    /// <summary>Deferred clear after release (the Click, if any,
    /// has already fired synchronously): drop the suppression so
    /// a later keyboard Click steps — unless a newer press in the
    /// same direction has superseded this generation.</summary>
    public void Clear(int direction, int generation)
    {
        if (direction > 0)
        {
            if (generation == _generationIn) _pendingIn = false;
        }
        else if (generation == _generationOut) _pendingOut = false;
    }
}
