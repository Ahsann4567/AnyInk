namespace AhsAnnotate.Models;

/// <summary>
/// Shapes-panel behaviour only (safe-coding separation): which
/// concrete shape choices dismiss the panel immediately. Table is
/// area-first now — choosing it must close Shapes at once so the
/// teacher can drag the table area without a second tap to cut the
/// panel away. Other shapes keep the panel for colour/thickness.
/// </summary>
public static class ShapesPanelModule
{
    public readonly record struct PickDecision(
        ShapeKind Shape, bool ClosePanel, bool KeepPopover);

    public static PickDecision Pick(ShapeKind shape)
    {
        bool close = shape == ShapeKind.Table;
        return new PickDecision(shape, close, !close);
    }

    /// <summary>The old in-panel table rows/columns/drag option is
    /// redundant: rows/columns are chosen in the area-first overlay
    /// on release, and +/- lives on the selected table. Never show
    /// a second table option inside Shapes.</summary>
    public static bool ShowInlineTableOption(ShapeKind shape) => false;
}
