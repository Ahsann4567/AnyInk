namespace AhsAnnotate.Models;

/// <summary>
/// Fullscreen transition policy (2026-12-24 board report: entering
/// fullscreen briefly stuck, black screen / screen split in two,
/// then fullscreen). Cause: the old path presented many intermediate
/// states — chrome collapsed while windowed, WindowStyle/ResizeMode/
/// WindowState changed one by one (un-maximize exposed restore
/// bounds), then Left/Top/Width/Height were four separate Win32
/// bounds commits, each firing SizeChanged -> responsive relayout,
/// and a Loaded-priority reclamp presented yet another frame.
///
/// This module owns ONLY the transition rules so no tool logic can
/// leak into it: suppress redraw first, prepare chrome + final
/// bounds, commit bounds in ONE Win32 call, run final layout once,
/// present once, defer gesture/registry work until after the frame.
/// The page view transform is never refit/repositioned here; only
/// the existing top-bar shift compensation + no-blank clamp apply.
/// </summary>
public enum FullscreenDirection { Enter, Exit }

public static class FullscreenTransitionModule
{
    /// <summary>Ordered steps of one atomic transition. Tests pin
    /// this order: redraw suppression before any visible change,
    /// exactly one bounds commit, final layout before present,
    /// gesture work deferred past the presented frame.</summary>
    public static IReadOnlyList<string> Plan(FullscreenDirection direction) =>
        direction == FullscreenDirection.Enter
            ? new[]
            {
                "suppress-redraw",
                "collapse-chrome",
                "shift-offset-compensate",
                "style-state",
                "bounds-commit-once",
                "lock-default",
                "final-layout-once",
                "present-once",
                "defer-gestures",
            }
            : new[]
            {
                "suppress-redraw",
                "style-state",
                "bounds-commit-once",
                "restore-chrome",
                "shift-offset-reverse",
                "lock-restore",
                "final-layout-once",
                "present-once",
                "defer-gestures",
            };

    /// <summary>Responsive/clamp handlers must not relayout on every
    /// intermediate SizeChanged during the transition; the final
    /// layout runs once, explicitly, before presenting.</summary>
    public static bool SuppressIntermediateLayout(bool transitioning) =>
        transitioning;

    /// <summary>Trial7 position-only clamp: move a Normal
    /// window back inside the work area WITHOUT shrinking
    /// it. The old size clamp (and the WM_GETMINMAXINFO
    /// maximized override) fought Windows' own maximized
    /// geometry: maximized window is work area + invisible
    /// resize frame (-6,-6, 1292x684 on a 1280x672 work
    /// area) and its CLIENT rect is exactly the work area.
    /// Forcing window size = work area shifted the client
    /// past the right/bottom edge = the board strip.
    /// Maximized windows are never clamped at all.</summary>
    public static (double L, double T) ClampPositionOnly(
        double l, double t, double w, double h,
        double ml, double mt, double mw, double mh)
    {
        if (mw <= 0 || mh <= 0) return (l, t);
        double maxL = ml + Math.Max(0, mw - w);
        double maxT = mt + Math.Max(0, mh - h);
        return (Math.Clamp(l, ml, maxL),
                Math.Clamp(t, mt, maxT));
    }

    /// <summary>Trial7 startup size: ~92% of the work area
    /// (centred by WindowStartupLocation), never below the
    /// window minimums unless the work area itself is
    /// smaller. The old fixed 1280x800 + shrink-clamp
    /// pinned the window to one side filling the work
    /// area, so maximize looked like the same ratio.</summary>
    public static (double W, double H) InitialWindowSize(
        double workW, double workH,
        double minW, double minH)
    {
        if (workW <= 0 || workH <= 0)
            return (Math.Max(minW, 1280), Math.Max(minH, 800));
        double w = Math.Clamp(workW * 0.92,
                              Math.Min(minW, workW), workW);
        double h = Math.Clamp(workH * 0.92,
                              Math.Min(minH, workH), workH);
        return (w, h);
    }

    /// <summary>Trial7 toolbar-exclusion rect from BOTH
    /// transformed corners. Origin-only transform + raw
    /// ActualWidth mixed scaled origin with unscaled size
    /// (uiScale ~0.62 on the board = hole 1.6x too big,
    /// Stage brush strip showing under the toolbar).</summary>
    public static (double X, double Y, double W, double H)
        TransformedRect(double x1, double y1,
                        double x2, double y2) =>
        (Math.Min(x1, x2), Math.Min(y1, y2),
         Math.Abs(x2 - x1), Math.Abs(y2 - y1));

    /// <summary>Trial24 dual-monitor: only clamp a Normal
    /// window that is mostly OFF its monitor work area.
    /// Clamping on every LocationChanged fought the user's
    /// drag across monitors (nearest-monitor + old-monitor
    /// DPI conversion yanked it back = shaking), and a
    /// window legitimately straddling two monitors must be
    /// left alone. Clamp only when less than 25% of the
    /// window overlaps the work area.</summary>
    public static bool ShouldClampPosition(
        double l, double t, double w, double h,
        double ml, double mt, double mw, double mh)
    {
        if (w <= 0 || h <= 0 || mw <= 0 || mh <= 0) return false;
        double ox = Math.Max(0,
            Math.Min(l + w, ml + mw) - Math.Max(l, ml));
        double oy = Math.Max(0,
            Math.Min(t + h, mt + mh) - Math.Max(t, mt));
        return ox * oy < 0.25 * w * h;
    }

    /// <summary>Trial24: a Maximized window must fill its
    /// monitor work area. Half-screen maximize (dual
    /// monitor / mixed DPI restore-bounds confusion) is
    /// detected when either dimension is under 90% of the
    /// work area; caller re-maximizes from work-area bounds.</summary>
    public static bool MaximizedNeedsFix(
        double winW, double winH, double waW, double waH) =>
        waW > 0 && waH > 0
        && (winW < waW * 0.9 || winH < waH * 0.9);

    public static (int X, int Y, int Width, int Height) PhysicalBounds(
        double leftDip, double topDip, double widthDip, double heightDip,
        double dpiScaleX, double dpiScaleY)
    {
        double sx = dpiScaleX > 0 ? dpiScaleX : 1;
        double sy = dpiScaleY > 0 ? dpiScaleY : 1;
        int x = (int)Math.Round(leftDip * sx);
        int y = (int)Math.Round(topDip * sy);
        int right = (int)Math.Round((leftDip + widthDip) * sx);
        int bottom = (int)Math.Round((topDip + heightDip) * sy);
        return (x, y, Math.Max(1, right - x), Math.Max(1, bottom - y));
    }
}

/// <summary>Counts bounds events seen while a transition runs, so
/// diagnostics can prove whether intermediate frames still occur
/// on the board (size/location events beyond the final commit).</summary>
public sealed class FullscreenTransitionTracker
{
    public int SizeEvents { get; private set; }
    public int LocationEvents { get; private set; }
    public int BoundsCommits { get; private set; }

    public void NoteSize() => SizeEvents++;
    public void NoteLocation() => LocationEvents++;
    public void NoteBoundsCommit() => BoundsCommits++;

    /// <summary>Events that could have presented an intermediate
    /// frame: every size/location event except the final commit's
    /// own pair. Zero is the goal; redraw suppression should keep
    /// even these from reaching the screen.</summary>
    public int IntermediateEvents =>
        Math.Max(0, SizeEvents + LocationEvents - BoundsCommits * 2);

    public string Describe(double elapsedMs) =>
        $"ms={elapsedMs:0.0} sizeEvents={SizeEvents} " +
        $"locationEvents={LocationEvents} boundsCommits={BoundsCommits} " +
        $"intermediateEvents={IntermediateEvents}";
}
