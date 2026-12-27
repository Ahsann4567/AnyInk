using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// Atomic fullscreen transition (2026-12-24 board report: brief
/// stick, black screen / split screen, then fullscreen).
///
/// Old path presented every intermediate state: panels/top bar
/// collapsed while still windowed, WindowStyle/ResizeMode/
/// WindowState changed sequentially (un-maximize exposed the
/// restore bounds), Left/Top/Width/Height were four separate
/// Win32 commits each firing SizeChanged -> ApplyResponsive +
/// Stage clamp relayouts, Topmost flipped, touch-gesture registry
/// work ran inline, and a Loaded-priority reclamp moved the page
/// in a later frame. DWM composited those half-states: newly
/// exposed area had no WPF surface yet (black), old surface
/// stretched beside it (split).
///
/// Now (FullscreenTransitionModule.Plan): WM_SETREDRAW off before
/// anything visible changes, chrome/bounds/lock prepared, ONE
/// SetWindowPos bounds+z-order commit (SWP_NOCOPYBITS so no old
/// bits stretch), responsive suppressed during the transition and
/// run once explicitly, final layout + no-blank clamp before
/// redraw is re-enabled, gesture registry work deferred to
/// Background priority after the frame presents. View transform
/// invariant untouched: no refit, only the existing top-bar
/// shift compensation and clamp.
/// </summary>
public partial class MainWindow
{
    private bool _fullscreenTransitioning;
    private FullscreenTransitionTracker? _fullscreenTracker;
    private bool _fullscreenTrackerWired;

    private void InitFullscreenTransition()
    {
        if (_fullscreenTrackerWired) return;
        _fullscreenTrackerWired = true;
        SizeChanged += (_, _) => _fullscreenTracker?.NoteSize();
        LocationChanged += (_, _) => _fullscreenTracker?.NoteLocation();
    }

    internal bool FullscreenTransitioning => _fullscreenTransitioning;

    /// <summary>Run one fullscreen toggle as a single presented
    /// frame. The core still owns enter/exit state; this wrapper
    /// owns presentation atomicity + diagnostics.</summary>
    private void RunFullscreenTransition(Action core)
    {
        var direction = _fullscreen
            ? FullscreenDirection.Exit : FullscreenDirection.Enter;
        var tracker = new FullscreenTransitionTracker();
        _fullscreenTracker = tracker;
        _fullscreenTransitioning = true;
        var sw = Stopwatch.StartNew();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        bool redrawSuppressed = SuppressRedraw(hwnd, true);
        try
        {
            core();
            // Final layout ONCE, before presenting: responsive
            // scale for the final size, toolbar bottom-centre,
            // clock/glass sampled against the final stage, then
            // the no-blank clamp synchronously (the old Loaded
            // reclamp presented a second, shifted frame).
            UpdateLayout();
            ApplyResponsive(force: true);
            AnchorToolbar();
            UpdateLayout();
            // Verify-and-redo (exit): stale restore bounds
            // after maximize logged off-screen rects, and a
            // normal window could land partly off-monitor.
            // Maximized is correct as-is; normal bounds are
            // clamped into the monitor once more.
            if (direction == FullscreenDirection.Exit
                && WindowState == WindowState.Normal)
            {
                var mon = WorkAreaRectDip();
                var cb = FullscreenTransitionModule.ClampBounds(
                    Left, Top, Width, Height,
                    mon.Left, mon.Top, mon.Width, mon.Height);
                if (Math.Abs(cb.L - Left) > 1
                    || Math.Abs(cb.T - Top) > 1
                    || Math.Abs(cb.W - Width) > 1
                    || Math.Abs(cb.H - Height) > 1)
                    SetWindowBoundsAtomic(
                        new Rect(cb.L, cb.T, cb.W, cb.H), Topmost);
            }
            Canvas?.ShiftOffset(0, 0);
            _lastClockColourAt = DateTime.MinValue;
            UpdateClockColour();
            UpdateToolbarGlass();
            Canvas?.InvalidateVisual();
        }
        finally
        {
            _fullscreenTransitioning = false;
            if (redrawSuppressed) SuppressRedraw(hwnd, false);
            _fullscreenTracker = null;
        }
        sw.Stop();
        DiagSvc.Artefact(
            direction == FullscreenDirection.Enter
                ? ToolArtefact.FullscreenEntered
                : ToolArtefact.FullscreenExited,
            tracker.Describe(sw.Elapsed.TotalMilliseconds) +
            $" bounds={Left:0},{Top:0} {Width:0}x{Height:0}" +
            $" state={WindowState}");
        // Gesture/registry work after the frame is on screen: it
        // journals + writes HKCU + broadcasts WM_SETTINGCHANGE,
        // which used to stick the transition mid-flight. State is
        // re-checked so a fast double-toggle cannot strand it.
        bool wantFullscreen = direction == FullscreenDirection.Enter;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (_closing || _fullscreen != wantFullscreen) return;
            var source = PresentationSource.FromVisual(this)
                as HwndSource;
            if (wantFullscreen)
            {
                GestureSvc.Acquire("fullscreen");
                GestureSvc.Apply(source?.Handle ?? IntPtr.Zero, "fullscreen");
            }
            else
            {
                GestureSvc.RestoreOnFullscreenExit(
                    source?.Handle ?? IntPtr.Zero);
                GestureSvc.Release("exit-fullscreen");
            }
        });
    }

    /// <summary>One Win32 bounds + z-order commit for the whole
    /// window (DIP rect in, physical pixels out, edges rounded so
    /// the monitor rect has no black seam). Falls back to the WPF
    /// properties if the handle/API is unavailable.</summary>
    private void SetWindowBoundsAtomic(Rect dip, bool topmost)
    {
        _fullscreenTracker?.NoteBoundsCommit();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var (x, y, w, h) = FullscreenTransitionModule.PhysicalBounds(
                dip.Left, dip.Top, dip.Width, dip.Height,
                dpi.DpiScaleX, dpi.DpiScaleY);
            bool ok = SetWindowPos(hwnd,
                topmost ? HwndTopmost : HwndNotopmost,
                x, y, w, h,
                SwpFrameChanged | SwpNoActivate | SwpNoCopyBits);
            if (ok) return;
        }
        Left = dip.Left;
        Top = dip.Top;
        Width = dip.Width;
        Height = dip.Height;
    }

    private const int WmSetRedraw = 0x000B;
    private const uint SwpNoCopyBits = 0x0100;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotopmost = new(-2);

    /// <summary>Freeze presentation while the transition prepares
    /// its final state; re-enabling forces one full redraw of the
    /// finished layout. Never throws: failure just means the old
    /// (still single-commit) path presents.</summary>
    private bool SuppressRedraw(IntPtr hwnd, bool suppress)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            return false;
        try
        {
            SendMessage(hwnd, WmSetRedraw, suppress ? IntPtr.Zero : new IntPtr(1), IntPtr.Zero);
            if (!suppress)
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
                    RdwInvalidate | RdwAllChildren | RdwUpdateNow);
            return true;
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "FullscreenSuppressRedraw");
            return false;
        }
    }

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg,
        IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hwnd, IntPtr updateRect,
        IntPtr updateRegion, uint flags);
}
