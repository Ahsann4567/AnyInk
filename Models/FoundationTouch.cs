using AhsAnnotate.Models;

namespace AhsAnnotate.Foundation;

/// <summary>Touch/palm decision service (AnyInk.Touch.dll):
/// the PalmFormula big-touch thresholds and contact admission,
/// behind an interface so canvases and the screen overlay do
/// not call the static module directly. The adapter forwards
/// to PalmFormulaModule unchanged — thresholds, admission and
/// the 90x135 eraser cursor are exactly item-3-before values.</summary>
public interface ITouchPalmService
{
    double EraserCursorWidth { get; }
    double EraserCursorHeight { get; }
    int MaxWriters { get; }
    bool IsBigTouch(PalmFormulaPath path, double width,
                    double height);
    (bool OverIr, bool OverCapacitive) RawThresholdFlags(
        double width, double height);
    PalmFormulaAdmission Admit(
        bool multitouchOn, bool isPen, bool isBigTouch,
        bool eraserTool, int activeWriters,
        double nearestWriterMm, bool nearestWriterYoung);
}

/// <summary>Windows gesture-block service: the interface lives
/// here (Touch, primitives only, no WPF types); the real
/// implementation is WindowsTouchGestures in
/// AnyInk.WindowsInput.dll, registered by the shell because
/// Platform cannot reference WindowsInput (it references
/// Platform). Holders are reference-counted exactly as before:
/// first Acquire journals + disables, last Release restores.</summary>
public interface IGestureBlockService
{
    void Acquire(string reason);
    void Release(string reason);
    void ReleaseAll(string reason);
    void RestoreStaleJournal();
    bool Apply(IntPtr hwnd, string reason);
    bool ApplyEarly(IntPtr hwnd);
    bool Restore(IntPtr hwnd, string reason);
    bool RestoreOnFullscreenExit(IntPtr hwnd);
    bool SetPermanentGestureBlock(bool off);
}
