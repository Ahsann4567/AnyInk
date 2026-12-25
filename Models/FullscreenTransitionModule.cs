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

    /// <summary>DIP rect -> physical pixels for one SetWindowPos.
    /// Edges are rounded independently so a monitor rect maps to
    /// exactly rcMonitor with no 1px black seam at any DPI.</summary>
    /// <summary>Clamp restored bounds inside monitor: exit must never
    /// land partly off-screen (log: 182,182 1936x1048 on 1920x1080).</summary>
    public static (double L,double T,double W,double H) ClampBounds(
        double l,double t,double w,double h,
        double ml,double mt,double mw,double mh)
    {
        if (mw<=0||mh<=0) return (l,t,Math.Max(320,w),Math.Max(240,h));
        w=Math.Clamp(w,320,mw); h=Math.Clamp(h,240,mh);
        l=Math.Clamp(l,ml,ml+mw-w); t=Math.Clamp(t,mt,mt+mh-h);
        return (l,t,w,h);
    }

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
