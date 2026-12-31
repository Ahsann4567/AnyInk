using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;
using AhsAnnotate.Shell;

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
    // Trial8: mode captured when a fullscreen refit is queued;
    // default FitWidth preserves the pre-existing startup
    // _pendingFit behaviour.
    private ViewMode _pendingFitMode = ViewMode.FitWidth;
    private FullscreenTransitionTracker? _fullscreenTracker;
    private bool _fullscreenTrackerWired;

    private void InitFullscreenTransition()
    {
        if (_fullscreenTrackerWired) return;
        _fullscreenTrackerWired = true;
        SizeChanged += (_, _) => _fullscreenTracker?.NoteSize();
        LocationChanged += (_, _) => _fullscreenTracker?.NoteLocation();
        SourceInitialized += (_, _) =>
        {
            // Trial8: WndProc subclass (gesture/syscommand
            // blocking + fullscreen bounds pin) lives in
            // AnyInk.Shell. No WM_GETMINMAXINFO override
            // (trial7: default maximized geometry stands).
            _gestureBlocker = new GestureBlocker(this,
                () => _fullscreenTransitioning,
                () => _fullscreenGuardSuppress);
            _gestureBlocker.Install();
        };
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
            // Trial7: exit-to-Maximized needs NO clamp —
            // default maximized geometry (frame offset
            // included) is correct; clamping it to the work
            // area caused the strip. Exit-to-Normal gets a
            // position-only clamp (never shrink).
            if (direction == FullscreenDirection.Exit
                && WindowState == WindowState.Normal)
            {
                var mon = WorkAreaRectDip();
                var (cl, ct) = FullscreenTransitionModule
                    .ClampPositionOnly(Left, Top,
                        Width, Height,
                        mon.Left, mon.Top,
                        mon.Width, mon.Height);
                if (Math.Abs(cl - Left) > 1
                    || Math.Abs(ct - Top) > 1)
                    SetWindowBoundsAtomic(
                        new Rect(cl, ct, Width, Height),
                        Topmost);
            }
            // Trial8 fullscreen canvas small, timing fix:
            // trial7 called ApplyFit synchronously here,
            // before WPF had processed the WM_SIZE from the
            // bounds commit, so it fitted the OLD Stage size
            // and the page stayed small on PC and board.
            // Queue the refit instead: Stage.SizeChanged
            // consumes it once the final size is laid out
            // (Dispatcher fallback in QueueFullscreenRefit
            // covers a size that was already final, where
            // no further SizeChanged would fire).
            // Free zoom is the teacher's own: untouched.
            if (_doc != null
                && _mode is ViewMode.FitWidth
                    or ViewMode.FitPage)
                QueueFullscreenRefit(direction);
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
        LogTransitionDiagnostics(direction);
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

    /// <summary>Trial8: queue a FitWidth/FitPage refit for
    /// after the fullscreen bounds commit has been laid out.
    /// Stage.SizeChanged (wired in the ctor) is the primary
    /// consumer; the Loaded-priority callback is only a
    /// fallback for the case where the final size was already
    /// in place and no SizeChanged follows. Whichever runs
    /// first consumes _pendingFit; the other no-ops.</summary>
    private void QueueFullscreenRefit(
        FullscreenDirection direction)
    {
        _pendingFitMode = _mode;
        _pendingFit = true;
        DiagSvc.Log("bounds",
            $"fullscreen refit queued {direction} " +
            $"mode={_pendingFitMode} stage=" +
            $"{Stage?.ActualWidth:0}x{Stage?.ActualHeight:0}");
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_closing) return;
            ConsumePendingFit("dispatcher-loaded");
        });
    }

    /// <summary>Trial8: run a queued refit against the
    /// Stage size that is actually laid out now, and log
    /// that size so the board/PC log proves which size was
    /// fitted. No-op when nothing is queued or the Stage
    /// has no size yet (SizeChanged will retry).</summary>
    private void ConsumePendingFit(string source)
    {
        if (!_pendingFit || Stage == null
            || Stage.ActualWidth <= 0
            || Stage.ActualHeight <= 0)
            return;
        _pendingFit = false;
        DiagSvc.Log("bounds",
            $"fullscreen refit applied source={source} " +
            $"mode={_pendingFitMode} stage=" +
            $"{Stage.ActualWidth:0}x{Stage.ActualHeight:0} " +
            $"fullscreen={_fullscreen}");
        ApplyFit(_pendingFitMode);
    }

    /// <summary>Trial7 transition diagnostics: window vs
    /// client rect (maximized frame offset proof), uiScale,
    /// toolbar exclusion rect and view scale, so a board
    /// strip/small-canvas report is decidable from the log.</summary>
    private void LogTransitionDiagnostics(
        FullscreenDirection direction)
    {
        try
        {
            UpdateToolbarExclusion();
            string client = "unknown";
            if (Canvas != null)
            {
                var tl = Canvas.TranslatePoint(
                    new Point(0, 0), this);
                client = $"{tl.X:0},{tl.Y:0} " +
                    $"{Canvas.ActualWidth:0}x" +
                    $"{Canvas.ActualHeight:0}";
            }
            DiagSvc.Log("bounds",
                $"transition {direction} window=" +
                $"{Left:0},{Top:0} {Width:0}x{Height:0} " +
                $"state={WindowState} client(canvas)={client} " +
                $"uiScale={_uiScale:0.000} " +
                $"exclusion={_lastToolbarExclusion} " +
                $"mode={_mode} " +
                $"viewScale={Canvas?.ViewScale:0.000}");
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "TransitionDiagnostics");
        }
    }

    /// <summary>One Win32 bounds + z-order commit for the whole
    /// window (DIP rect in, physical pixels out, edges rounded so
    /// the monitor rect has no black seam). Falls back to the WPF
    /// properties if the handle/API is unavailable.</summary>
    private void SetWindowBoundsAtomic(Rect dip, bool topmost)
    {
        _fullscreenTracker?.NoteBoundsCommit();
        WindowNative.SetBoundsAtomic(this, dip, topmost);
    }

    /// <summary>Freeze presentation while the transition prepares
    /// its final state; re-enabling forces one full redraw of the
    /// finished layout. Never throws: failure just means the old
    /// (still single-commit) path presents.</summary>
    private bool SuppressRedraw(IntPtr hwnd, bool suppress) =>
        WindowNative.SuppressRedraw(this, suppress,
            (ex, ctx) => DiagSvc.AppendError(ex, ctx));
}
