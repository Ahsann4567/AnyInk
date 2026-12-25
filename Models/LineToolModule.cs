namespace AhsAnnotate.Models;

/// <summary>Line/open-shape press rules — isolated pure logic.
/// An open shape has no fill to fall back on, so a fill-only
/// stroke checkbox state must never make it invisible. In the
/// Shapes tool a press creates a new shape unless it lands on
/// an existing shape or a selection handle; merely being inside
/// a previous diagonal line's rectangular bounds is empty area.</summary>
public static class LineToolModule
{
    public static bool RequiresStroke(ShapeKind kind) =>
        !AxesGridFillModule.IsFillable(kind);

    public static bool NoStrokeForNew(
        ShapeKind kind, bool strokeEnabled, bool intelligent) =>
        !intelligent && !strokeEnabled && !RequiresStroke(kind);

    public static bool ShapesPressEditsExisting(
        bool hitExistingShape, bool hitSelectionHandle) =>
        hitExistingShape || hitSelectionHandle;
}
