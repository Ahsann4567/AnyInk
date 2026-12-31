using System.Windows;

namespace AhsAnnotate.Shell;

/// <summary>
/// Boundary between AnyInk.Shell (window/fullscreen mechanics,
/// Note.exe-shell layer) and the Business/UI layer above it.
/// The shell never reaches into ink/toolbar/document state;
/// the host answers only these window questions.
/// </summary>
public interface IWindowShellHost
{
    Window Window { get; }
    bool IsFullscreen { get; }
    bool IsClosing { get; }
    bool ScreenAnnotateMode { get; }
    int TouchContactCount { get; }
    bool PalmErasing { get; }
    Rect WorkAreaDip();
    Rect FullMonitorDip();
    void SetBoundsAtomic(Rect dip, bool topmost);
    void Log(string category, string message);
    void LogInfo(string message, string category);
    void LogError(Exception ex, string context);
}
