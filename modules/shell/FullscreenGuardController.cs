using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace AhsAnnotate.Shell;

/// <summary>
/// Fullscreen guard, moved verbatim from MainWindow partial
/// into AnyInk.Shell (trial8, Note-layer separation).
/// Behaviour identical; host answers window questions via
/// IWindowShellHost. Original rationale: OS touch gestures
/// (3-finger swipe = show desktop) shrank fullscreen on the
/// board; while fullscreen a minimize/shrink/move away from
/// the stored monitor rect is reverted, deactivation during
/// a hand contact reasserts, plain Alt-Tab is left alone.
/// </summary>
public sealed class FullscreenGuardController
{
    private readonly IWindowShellHost _host;
    private Window W => _host.Window;
    public FullscreenGuardController(IWindowShellHost host) => _host = host;

    public Rect FullscreenBounds { get; set; }
    public bool Suppress { get; set; }
    private bool _maxClampGuard;
    private DispatcherTimer? _fullscreenRestoreTimer;
    // Windowed snap-back: last known good bounds/state while
    // active, restored if an OS gesture steals the window
    // during a palm/multi-contact rub.
    private Rect _lastGoodBounds;
    private WindowState _lastGoodState = WindowState.Maximized;
    private int _snapBackAttempts;

    public void Init()
    {
        // Window-level gesture suppression (canvas already had it).
        W.IsManipulationEnabled = false;
        Stylus.SetIsPressAndHoldEnabled(W, false);
        Stylus.SetIsFlicksEnabled(W, false);
        Stylus.SetIsTapFeedbackEnabled(W, false);
        Stylus.SetIsTouchFeedbackEnabled(W, false);
        W.ManipulationStarting += (_, e) =>
        {
            e.Cancel(); // no pinch/swipe manipulation, ever
            e.Handled = true;
        };
        W.ManipulationDelta += (_, e) =>
        {
            e.Cancel();
            e.Handled = true;
        };
        W.ManipulationCompleted += (_, e) => e.Handled = true;

        _fullscreenRestoreTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(60), // fast snap-back
        };
        _fullscreenRestoreTimer.Tick += (_, _) =>
        {
            _fullscreenRestoreTimer!.Stop();
            if (_host.IsFullscreen) ReassertFullscreen("timer");
            else ReassertWindowed("timer");
            // Retry until active again (foreground lock race):
            // 60 -> 250 -> 600 ms, then give up and log.
            if (!W.IsActive && _snapBackAttempts < 3
                && !_host.IsClosing && !_host.ScreenAnnotateMode)
            {
                _snapBackAttempts++;
                _fullscreenRestoreTimer.Interval =
                    TimeSpan.FromMilliseconds(
                        _snapBackAttempts == 1 ? 250 : 600);
                _fullscreenRestoreTimer.Start();
            }
            else
            {
                if (!W.IsActive && _snapBackAttempts >= 3)
                    _host.LogInfo(
                        "snap-back gave up: window still inactive",
                        "Input");
                _snapBackAttempts = 0;
                _fullscreenRestoreTimer.Interval =
                    TimeSpan.FromMilliseconds(60);
            }
        };

        // Registered BEFORE the ResetTouchInput deactivation handler
        // (constructor order) so contact count/phase are still live.
        W.Deactivated += (_, _) =>
        {
            int contacts = _host.TouchContactCount;
            bool palm = _host.PalmErasing;
            _host.LogInfo(
                $"main deactivated: fullscreen={_host.IsFullscreen} " +
                $"state={W.WindowState} contacts={contacts} " +
                $"palmErasing={palm} bounds={W.Left:0},{W.Top:0} " +
                $"{W.Width:0}x{W.Height:0} topmost={W.Topmost} " +
                $"screenAnnotate={_host.ScreenAnnotateMode}", "Input");
            // Hand on the board + window lost activation = OS
            // gesture stole it: take fullscreen back. A plain
            // Alt-Tab/dialog (no contacts) is left alone.
            // Trial4: in fullscreen even ONE contact counts —
            // the board merges a palm/five fingers into few
            // points, so >=3 missed the steal (trial3 log:
            // desktop showed, no deactivation snap-back).
            if (palm || contacts >= 3
                || (_host.IsFullscreen && contacts >= 1))
            {
                _host.Log("gestures",
                    $"fullscreen steal snap-back contacts={contacts} " +
                    $"palm={palm} fullscreen={_host.IsFullscreen}");
                ScheduleFullscreenRestore();
            }
            else if (W.IsActive == false && W.WindowState != WindowState.Minimized)
            {
                _lastGoodBounds = new Rect(W.Left, W.Top, W.Width, W.Height);
                _lastGoodState = W.WindowState;
            }
        };
        W.StateChanged += (_, _) =>
        {
            _host.LogInfo(
                $"main stateChanged: fullscreen={_host.IsFullscreen} " +
                $"state={W.WindowState} contacts=" +
                $"{_host.TouchContactCount}", "Input");
            if (W.WindowState == WindowState.Minimized
                && (_host.IsFullscreen
                    || (_host.TouchContactCount) >= 3
                    || (_host.PalmErasing)))
                ScheduleFullscreenRestore();
            else if (W.WindowState != WindowState.Minimized)
            {
                // Trial7: NO maximized clamp. Default
                // maximized geometry (work area + invisible
                // frame, client = work area exactly) is
                // correct; clamping window bounds to the
                // work area shifted the client = strip.
                _lastGoodState = W.WindowState;
                if (W.WindowState == WindowState.Normal)
                    _lastGoodBounds =
                        new Rect(W.Left, W.Top, W.Width, W.Height);
            }
        };
        W.SizeChanged += (_, _) =>
        { GuardFullscreenBounds(); ClampToWorkArea(); };
        W.LocationChanged += (_, _) =>
        { GuardFullscreenBounds(); ClampToWorkArea(); };
    }

    /// <summary>Trial7: Normal-state POSITION-ONLY clamp.
    /// Never shrink, never touch Maximized (its frame-
    /// offset geometry is correct — client = work area).
    /// The old shrink-to-work-area clamp pinned the
    /// startup window to fill the work area (maximize =
    /// same ratio) and fought maximized bounds (strip).</summary>
    private void ClampToWorkArea()
    {
        if (_host.IsFullscreen || _host.IsClosing || _host.ScreenAnnotateMode
            || !W.IsVisible || _maxClampGuard
            || W.WindowState != WindowState.Normal)
            return;
        try
        {
            var wa = _host.WorkAreaDip();
            if (wa.Width <= 0 || wa.Height <= 0) return;
            // Trial24: never fight a drag / monitor straddle.
            if (!AhsAnnotate.Models.FullscreenTransitionModule
                    .ShouldClampPosition(W.Left, W.Top,
                        W.Width, W.Height,
                        wa.Left, wa.Top, wa.Width, wa.Height))
                return;
            var (x, y) = AhsAnnotate.Models.FullscreenTransitionModule
                .ClampPositionOnly(W.Left, W.Top, W.Width, W.Height,
                    wa.Left, wa.Top, wa.Width, wa.Height);
            if (Math.Abs(x - W.Left) <= 1
                && Math.Abs(y - W.Top) <= 1)
                return;
            _maxClampGuard = true;
            try
            {
                _host.Log("bounds",
                    $"work-area position clamp " +
                    $"{W.Left:0},{W.Top:0} {W.Width:0}x{W.Height:0}" +
                    $" -> {x:0},{y:0} (size kept) " +
                    $"state={W.WindowState}");
                _host.SetBoundsAtomic(
                    new Rect(x, y, W.Width, W.Height), W.Topmost);
            }
            finally { _maxClampGuard = false; }
        }
        catch (Exception ex)
        {
            _host.LogError(ex, "ClampToWorkArea");
        }
    }

    private void GuardFullscreenBounds()
    {
        if (!_host.IsFullscreen || Suppress || _host.IsClosing
            || _host.ScreenAnnotateMode || !W.IsVisible
            || W.WindowState == WindowState.Minimized
            || FullscreenBounds.IsEmpty)
            return;
        bool shrunk = Math.Abs(W.Left - FullscreenBounds.Left) > 2
            || Math.Abs(W.Top - FullscreenBounds.Top) > 2
            || Math.Abs(W.Width - FullscreenBounds.Width) > 2
            || Math.Abs(W.Height - FullscreenBounds.Height) > 2;
        if (!shrunk) return;
        _host.LogInfo(
            $"fullscreen bounds changed by OS/gesture: " +
            $"{W.Left:0},{W.Top:0} {W.Width:0}x{W.Height:0} != " +
            $"{FullscreenBounds.Left:0},{FullscreenBounds.Top:0} " +
            $"{FullscreenBounds.Width:0}x{FullscreenBounds.Height:0}" +
            $" contacts={_host.TouchContactCount}", "Input");
        ScheduleFullscreenRestore();
    }

    private void ScheduleFullscreenRestore()
    {
        if (Suppress || _host.IsClosing
            || _host.ScreenAnnotateMode)
            return;
        _fullscreenRestoreTimer?.Stop();
        _fullscreenRestoreTimer?.Start();
    }

    /// <summary>Windowed/maximized snap-back after an OS
    /// gesture steal during palm/multi-contact: restore
    /// state/bounds and reactivate. Plain Alt-Tab (no
    /// contacts) never reaches here.</summary>
    private void ReassertWindowed(string why)
    {
        if (Suppress || _host.IsClosing
            || _host.ScreenAnnotateMode || !W.IsVisible) return;
        _host.LogInfo(
            $"reasserting windowed ({why}) attempt=" +
            $"{_snapBackAttempts} state={W.WindowState} " +
            $"active={W.IsActive}", "Input");
        Suppress = true;
        try
        {
            if (W.WindowState == WindowState.Minimized)
                W.WindowState = _lastGoodState == WindowState.Minimized
                    ? WindowState.Maximized : _lastGoodState;
            if (W.WindowState == WindowState.Normal
                && !_lastGoodBounds.IsEmpty)
                _host.SetBoundsAtomic(_lastGoodBounds,
                                      topmost: W.Topmost);
        }
        finally { Suppress = false; }
        W.Activate();
        W.Focus();
    }

    /// <summary>Put the fullscreen window back exactly as it was:
    /// normal state, monitor bounds, topmost, activated. No-op when
    /// not fullscreen / intentionally hidden / closing.</summary>
    private void ReassertFullscreen(string why)
    {
        if (!_host.IsFullscreen || Suppress || _host.IsClosing
            || _host.ScreenAnnotateMode || !W.IsVisible)
            return;
        var bounds = FullscreenBounds.IsEmpty
            ? _host.FullMonitorDip() : FullscreenBounds;
        _host.LogInfo(
            $"reasserting fullscreen ({why}): state={W.WindowState} " +
            $"bounds={W.Left:0},{W.Top:0} {W.Width:0}x{W.Height:0} -> " +
            $"{bounds.Left:0},{bounds.Top:0} " +
            $"{bounds.Width:0}x{bounds.Height:0}", "Input");
        Suppress = true;
        try
        {
            if (W.WindowState != WindowState.Normal)
                W.WindowState = WindowState.Normal;
            W.Topmost = true;
            // One bounds commit: sequential W.Left/W.Top/W.Width/W.Height
            // presented black/split intermediate frames.
            _host.SetBoundsAtomic(bounds, topmost: true);
        }
        finally
        {
            Suppress = false;
        }
        W.Activate();
        W.Focus();
    }
}
