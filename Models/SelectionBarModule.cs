namespace AhsAnnotate.Models;

/// <summary>
/// Selection action-bar visibility only. Copy/Flip/Delete
/// never appear immediately on drawing/creating/pasting/single
/// select. Only double-click/double-tap on existing shape.
/// Pen/freehand and stamp never get bar. Copy slot becomes
/// Paste in the SAME slot after copy; Shapes Paste remains.
/// </summary>
public static class SelectionBarModule
{
    public const double ButtonSize = 34;
    public const double BarPadding = 0;
    public static bool HasBackingPlate => false;
    // Copy/Paste share ONE slot: Copy click replaces the icon
    // in place with Paste (no extra popup/space/pill). Paste
    // stays for repeat paste; selection change or a fresh
    // double-tap resets the slot to Copy.
    public static bool PasteInSelectionBar => true;
    public static bool HasPasteOnlyBar => false;
    public static bool PastePopupBesideCopyAfterCopy => false;

    public enum CopyPasteSlot { Copy, Paste }

    public static CopyPasteSlot AfterCopy => CopyPasteSlot.Paste;
    public static CopyPasteSlot AfterPaste(CopyPasteSlot slot) =>
        CopyPasteSlot.Paste; // repeat paste keeps Paste
    public static CopyPasteSlot Reset => CopyPasteSlot.Copy;
    public static string IconKeyFor(CopyPasteSlot slot) =>
        slot == CopyPasteSlot.Paste ? "Paste" : "Copy";
    public static string ToolTipFor(CopyPasteSlot slot) =>
        slot == CopyPasteSlot.Paste
            ? "Paste copied shape here (Ctrl+V)"
            : "Copy to clipboard (Ctrl+C)";

    public const double BarWidth = ButtonSize + BarPadding * 2;

    public readonly record struct Actions(
        bool Copy, bool FlipLeft, bool FlipRight,
        bool FlipUp, bool FlipDown, bool Delete, int Count)
    {
        public double Height => Count * ButtonSize + BarPadding * 2;
    }

    public static bool IsEligible(IReadOnlyList<Stroke> strokes, ToolKind tool)
    {
        if (tool is ToolKind.Pen or ToolKind.Highlighter or
            ToolKind.Stamp or ToolKind.Eraser or ToolKind.Laser)
            return false;
        return strokes.Count > 0 && strokes.All(s =>
            s.IsShape && s.Kind != ShapeKind.Stamp);
    }

    public static string SuppressionReason(IReadOnlyList<Stroke> strokes, ToolKind tool)
    {
        if (tool == ToolKind.Stamp || strokes.Any(s => s.Kind == ShapeKind.Stamp))
            return "stamp";
        if (tool is ToolKind.Pen or ToolKind.Highlighter || strokes.Any(s => !s.IsShape))
            return "pen-ink";
        return "not-double-tap";
    }

    public static Actions For(bool eligible, bool doubleTapArmed) =>
        eligible && doubleTapArmed
            ? new Actions(true, true, true, true, true, true, 6)
            : new Actions(false, false, false, false, false, false, 0);

    public static bool ShapesPasteVisible(bool clipboardHasInk) => clipboardHasInk;
}
