namespace AhsAnnotate.Models;

/// <summary>What an armed-compass press means.</summary>
public enum CompassPressKind
{
    MoveCentre,
    Sweep,
    Recentres,
}

/// <summary>
/// Hardening rules for the measurement instruments, isolated from
/// canvas/WPF so every board flavour and trap path is testable.
///
/// Board evidence (2026-12-24 weak-PC diagnostics): the armed
/// compass centre sat at page x=2142 (far off the page) and plain
/// taps at screen x~276 committed radiusPt=1634/1646 arcs. Two
/// rules were missing: centre/radius sanity, and a sweep press
/// with no drag must never commit ink. Compass/divider are the
/// repeatedly-troublesome tools, so their state transitions are
/// total here: select, use, sticky, deselect, switch, and every
/// escape reason classify in one place.
/// </summary>
public static class GeometryHardeningModule
{
    /// <summary>Largest sane radius/distance: the page diagonal.
    /// A circle wider than the page diagonal cannot be a classroom
    /// compass use; it is a stale centre or a misread press.</summary>
    public static double MaxRadiusPt(double pageWidthPt, double pageHeightPt)
    {
        if (!(pageWidthPt > 0) || !(pageHeightPt > 0)
            || double.IsNaN(pageWidthPt) || double.IsNaN(pageHeightPt))
            return 1200;
        return Math.Sqrt(pageWidthPt * pageWidthPt
                         + pageHeightPt * pageHeightPt);
    }

    /// <summary>Centre must lie on the page or within a quarter
    /// diagonal of it (a centre just off-page is legitimate for a
    /// big arc; x=2142 on an A4/16:9 page is stale state).</summary>
    public static bool CentreIsSane(
        double cx, double cy, double pageWidthPt, double pageHeightPt)
    {
        if (double.IsNaN(cx) || double.IsNaN(cy)
            || double.IsInfinity(cx) || double.IsInfinity(cy))
            return false;
        double margin = MaxRadiusPt(pageWidthPt, pageHeightPt) * 0.25;
        return cx >= -margin && cy >= -margin
            && cx <= pageWidthPt + margin
            && cy <= pageHeightPt + margin;
    }

    public static bool RadiusIsSane(
        double radiusPt, double pageWidthPt, double pageHeightPt) =>
        !double.IsNaN(radiusPt) && !double.IsInfinity(radiusPt)
        && radiusPt >= 0
        && radiusPt <= MaxRadiusPt(pageWidthPt, pageHeightPt);

    public static double ClampRadius(
        double radiusPt, double pageWidthPt, double pageHeightPt) =>
        double.IsNaN(radiusPt) || radiusPt < 0
            ? 0
            : Math.Min(radiusPt,
                       MaxRadiusPt(pageWidthPt, pageHeightPt));

    /// <summary>Classify a press while the compass is armed.
    /// Hub press moves the centre; a sane press sweeps; a press
    /// whose centre is stale/off-page or whose radius would be
    /// absurd re-centres at the press instead of committing a
    /// giant arc on release.</summary>
    public static CompassPressKind ClassifyArmedPress(
        bool armed, bool centreSane, bool onHub, double radiusPt,
        double pageWidthPt, double pageHeightPt)
    {
        if (!armed) return CompassPressKind.Recentres;
        if (onHub && centreSane) return CompassPressKind.MoveCentre;
        if (!centreSane
            || !RadiusIsSane(radiusPt, pageWidthPt, pageHeightPt))
            return CompassPressKind.Recentres;
        return CompassPressKind.Sweep;
    }

    /// <summary>Sweep release commits only after a real drag or a
    /// real swept angle. A plain tap (the log's huge-arc taps)
    /// re-arms with no ink, whatever the radius.</summary>
    public static CompassReleaseAction DecideSweepRelease(
        double radiusPt, double dragScreenDip, double sweepRad,
        double pageWidthPt, double pageHeightPt)
    {
        if (!RadiusIsSane(radiusPt, pageWidthPt, pageHeightPt)
            || radiusPt < CompassGesture.MinRadiusPt)
            return CompassReleaseAction.NoInkStaySelected;
        bool realDrag = dragScreenDip >= CompassGesture.ClickSlopDip
            || Math.Abs(sweepRad) >= 0.17;
        return realDrag
            ? CompassReleaseAction.CompleteInk
            : CompassReleaseAction.NoInkStaySelected;
    }

    /// <summary>Divider distance/lock sanity: same diagonal cap,
    /// non-finite collapses to zero (unlocked).</summary>
    public static double ClampDividerDistance(
        double distancePt, double pageWidthPt, double pageHeightPt) =>
        ClampRadius(distancePt, pageWidthPt, pageHeightPt);

    public static bool DividerPointsSane(
        double ax, double ay, double bx, double by,
        double pageWidthPt, double pageHeightPt) =>
        CentreIsSane(ax, ay, pageWidthPt, pageHeightPt)
        && CentreIsSane(bx, by, pageWidthPt, pageHeightPt)
        && RadiusIsSane(
            Math.Sqrt((bx-ax)*(bx-ax)+(by-ay)*(by-ay)),
            pageWidthPt, pageHeightPt);

    /// <summary>Duplicate-flavour moves may FEED a live geometry
    /// drag (endpoint updates are idempotent; sweep accumulation
    /// of the same angle is a no-op). Owner-only feeding froze
    /// instruments when the board stopped sending the owning
    /// flavour mid-drag — the same failure as the select tool.</summary>
    public static bool MoveMayFeed(bool dragLive) => dragLive;

    /// <summary>Only the owning flavour's lift finishes a drag;
    /// a duplicate lift never commits or cancels it.</summary>
    public static bool ReleaseMayFinish(
        InputFlavour owner, InputFlavour lift) => owner == lift;

    /// <summary>Watchdog: capture with no drag, or a drag with no
    /// owner and no capture, is stale and must be force-released
    /// so the next toolbar/tab/tool press reaches its target.</summary>
    public static bool DragIsStale(
        bool dragLive, bool ownerKnown, bool captureHeld,
        bool contactDown) =>
        (captureHeld && !dragLive)
        || (dragLive && !ownerKnown && !captureHeld && !contactDown);

    /// <summary>Every exit from sticky geometry, total: chrome
    /// presses, explicit tool/shape/geometry choice, tab, page,
    /// Esc, right-click, deactivation. Canvas use is the ONLY
    /// press that keeps the instrument.</summary>
    public static bool ExitKeepsInstrument(GeometryPressTarget target) =>
        target is GeometryPressTarget.Canvas
            or GeometryPressTarget.SameInstrument
            or GeometryPressTarget.OtherGeometry;
}
