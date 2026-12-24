using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// Fullscreen guard (v0.7.8). Board verdict: pen tool + multiple
/// fingers made the whole fullscreen shrink and the desktop show.
/// That is a Windows/OS touch gesture (3-finger swipe down =
/// show desktop/minimize, 3-finger up = task view, edge swipes),
/// not app code: AnyInk has no pinch/swipe-to-exit handler and
/// fullscreen is a borderless topmost window sized to the monitor.
/// Mitigations, as far as an app can go:
///  1. Window-level: manipulation off, stylus press-and-hold /
///     flicks / tap+touch feedback off (previously only the canvas
///     had these; toolbar/root could still feed OS gestures), and
///     any manipulation that still starts is cancelled.
///  2. While fullscreen, a minimize or a shrink/move away from the
///     stored monitor rectangle is reverted (bounds + topmost +
///     activate), so show-desktop cannot strand the lesson.
///  3. Deactivation during a multi-contact palm gesture reasserts
///     fullscreen; plain deactivation (dialog, Alt-Tab) only logs.
///  4. Every deactivation/state change is logged with contact
///     count + palm phase so the board's error.log shows exactly
///     what Windows did.
/// v0.7.14: WindowsTouchGestures also forces the known HKCU
/// 3/4-finger + edge-swipe switches off while fullscreen/overlay
/// (originals journaled + restored). Some builds apply that only
/// after sign-out, so this guard remains the in-session net.
/// </summary>
public partial class MainWindow
{
    private Rect _fullscreenBounds;
    private bool _fullscreenGuardSuppress;
    private DispatcherTimer? _fullscreenRestoreTimer;

    private void InitFullscreenGuard()
    {
        // Window-level gesture suppression (canvas already had it).
        IsManipulationEnabled = false;
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
        ManipulationStarting += (_, e) =>
        {
            e.Cancel(); // no pinch/swipe manipulation, ever
            e.Handled = true;
        };
        ManipulationDelta += (_, e) =>
        {
            e.Cancel();
            e.Handled = true;
        };
        ManipulationCompleted += (_, e) => e.Handled = true;

        _fullscreenRestoreTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(60), // fast snap-back
        };
        _fullscreenRestoreTimer.Tick += (_, _) =>
        {
            _fullscreenRestoreTimer!.Stop();
            ReassertFullscreen("timer");
        };

        // Registered BEFORE the ResetTouchInput deactivation handler
        // (constructor order) so contact count/phase are still live.
        Deactivated += (_, _) =>
        {
            int contacts = Canvas?.TouchContactCount ?? 0;
            bool palm = Canvas?.PalmErasing ?? false;
            ErrorLog.AppendInfo(
                $"main deactivated: fullscreen={_fullscreen} " +
                $"state={WindowState} contacts={contacts} " +
                $"palmErasing={palm} bounds={Left:0},{Top:0} " +
                $"{Width:0}x{Height:0} topmost={Topmost} " +
                $"screenAnnotate={_screenAnnotateMode}", "Input");
            // Hand on the board + window lost activation = OS
            // gesture stole it: take fullscreen back. A plain
            // Alt-Tab/dialog (no contacts) is left alone.
            if (_fullscreen && (contacts >= 2 || palm))
                ScheduleFullscreenRestore();
        };
        StateChanged += (_, _) =>
        {
            ErrorLog.AppendInfo(
                $"main stateChanged: fullscreen={_fullscreen} " +
                $"state={WindowState} contacts=" +
                $"{Canvas?.TouchContactCount ?? 0}", "Input");
            if (_fullscreen && WindowState == WindowState.Minimized)
                ScheduleFullscreenRestore();
        };
        SizeChanged += (_, _) => GuardFullscreenBounds();
        LocationChanged += (_, _) => GuardFullscreenBounds();
    }

    private void GuardFullscreenBounds()
    {
        if (!_fullscreen || _fullscreenGuardSuppress || _closing
            || _screenAnnotateMode || !IsVisible
            || WindowState == WindowState.Minimized
            || _fullscreenBounds.IsEmpty)
            return;
        bool shrunk = Math.Abs(Left - _fullscreenBounds.Left) > 2
            || Math.Abs(Top - _fullscreenBounds.Top) > 2
            || Math.Abs(Width - _fullscreenBounds.Width) > 2
            || Math.Abs(Height - _fullscreenBounds.Height) > 2;
        if (!shrunk) return;
        ErrorLog.AppendInfo(
            $"fullscreen bounds changed by OS/gesture: " +
            $"{Left:0},{Top:0} {Width:0}x{Height:0} != " +
            $"{_fullscreenBounds.Left:0},{_fullscreenBounds.Top:0} " +
            $"{_fullscreenBounds.Width:0}x{_fullscreenBounds.Height:0}" +
            $" contacts={Canvas?.TouchContactCount ?? 0}", "Input");
        ScheduleFullscreenRestore();
    }

    private void ScheduleFullscreenRestore()
    {
        if (_fullscreenGuardSuppress || _closing
            || _screenAnnotateMode)
            return;
        _fullscreenRestoreTimer?.Stop();
        _fullscreenRestoreTimer?.Start();
    }

    /// <summary>Put the fullscreen window back exactly as it was:
    /// normal state, monitor bounds, topmost, activated. No-op when
    /// not fullscreen / intentionally hidden / closing.</summary>
    private void ReassertFullscreen(string why)
    {
        if (!_fullscreen || _fullscreenGuardSuppress || _closing
            || _screenAnnotateMode || !IsVisible)
            return;
        var bounds = _fullscreenBounds.IsEmpty
            ? FullMonitorRectDip() : _fullscreenBounds;
        ErrorLog.AppendInfo(
            $"reasserting fullscreen ({why}): state={WindowState} " +
            $"bounds={Left:0},{Top:0} {Width:0}x{Height:0} -> " +
            $"{bounds.Left:0},{bounds.Top:0} " +
            $"{bounds.Width:0}x{bounds.Height:0}", "Input");
        _fullscreenGuardSuppress = true;
        try
        {
            if (WindowState != WindowState.Normal)
                WindowState = WindowState.Normal;
            Topmost = true;
            // One bounds commit: sequential Left/Top/Width/Height
            // presented black/split intermediate frames.
            SetWindowBoundsAtomic(bounds, topmost: true);
        }
        finally
        {
            _fullscreenGuardSuppress = false;
        }
        Activate();
        Focus();
    }
}
