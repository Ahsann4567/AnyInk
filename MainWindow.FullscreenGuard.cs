using System.Windows;
using AhsAnnotate.Shell;

namespace AhsAnnotate;

/// <summary>
/// Thin adapter (trial8): fullscreen guard mechanics live in
/// AnyInk.Shell (FullscreenGuardController), Note-layer
/// separation. MainWindow only answers the host questions.
/// </summary>
public partial class MainWindow : IWindowShellHost
{
    private FullscreenGuardController? _shellGuard;
    private GestureBlocker? _gestureBlocker;

    private bool _fullscreenGuardSuppress
    {
        get => _shellGuard?.Suppress ?? false;
        set { if (_shellGuard != null) _shellGuard.Suppress = value; }
    }

    private Rect _fullscreenBounds
    {
        get => _shellGuard?.FullscreenBounds ?? System.Windows.Rect.Empty;
        set
        {
            if (_shellGuard != null)
                _shellGuard.FullscreenBounds = value;
        }
    }

    private void InitFullscreenGuard()
    {
        _shellGuard = new FullscreenGuardController(this);
        _shellGuard.Init();
    }

    // IWindowShellHost — Business/UI answers, shell mechanics.
    Window IWindowShellHost.Window => this;
    bool IWindowShellHost.IsFullscreen => _fullscreen;
    bool IWindowShellHost.IsClosing => _closing;
    bool IWindowShellHost.ScreenAnnotateMode => _screenAnnotateMode;
    int IWindowShellHost.TouchContactCount =>
        Canvas?.TouchContactCount ?? 0;
    bool IWindowShellHost.PalmErasing =>
        Canvas?.PalmErasing ?? false;
    Rect IWindowShellHost.WorkAreaDip() => WorkAreaRectDip();
    Rect IWindowShellHost.FullMonitorDip() => FullMonitorRectDip();
    void IWindowShellHost.SetBoundsAtomic(Rect dip, bool topmost) =>
        SetWindowBoundsAtomic(dip, topmost);
    void IWindowShellHost.Log(string category, string message) =>
        DiagSvc.Log(category, message);
    void IWindowShellHost.LogInfo(string message, string category) =>
        DiagSvc.AppendInfo(message, category);
    void IWindowShellHost.LogError(Exception ex, string context) =>
        DiagSvc.AppendError(ex, context);
}
