namespace AhsAnnotate.Models;

/// <summary>Pointer module: pan / pinch / swipe / table-line slide.
/// Fullscreen defaults: portrait vertical-only, landscape locked.
/// Pointer is the ONLY tool that slides a table line.</summary>
public sealed class PointerToolModule
{
    public ToolSession Session { get; } = new();

    public static MoveLock FullscreenDefault(bool portrait) =>
        portrait ? MoveLock.VerticalOnly : MoveLock.Locked;

    public static bool MayPan(MoveLock mode, bool horizontal) =>
        mode == MoveLock.Free
        || (mode == MoveLock.VerticalOnly && !horizontal);

    public static bool SlidesTableLine(ToolKind t) =>
        t == ToolKind.Pointer;

    /// <summary>Pinch needs two REAL touches; a promoted mouse
    /// twin never counts as the second finger.</summary>
    public static bool PinchQualifies(int realTouchCount) =>
        realTouchCount >= 2;

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Move(InputFlavour f, int id) => Session.Move(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
