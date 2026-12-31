namespace AhsAnnotate.Models;

/// <summary>
/// Selection action-bar visibility only. Small buttons:
/// Copy, Duplicate and Delete (2026-12-26 annotation copy).
/// Copy slot becomes Paste in the SAME slot after copy;
/// Shapes Paste remains. Normally hidden: double-tap an
/// existing annotation/shape to show. Selection tools
/// (Select/Lasso) show immediately on selection. Never
/// immediately on drawing/creating. Stamp never.
/// </summary>
public static class SelectionBarModule
{
    public const double ButtonSize = 32;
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
            ? "Paste copied annotation here (Ctrl+V)"
            : "Copy annotation (Ctrl+C)";

    public const double BarWidth = ButtonSize + BarPadding * 2;

    public readonly record struct Actions(
        bool Copy, bool Duplicate, bool Delete, int Count,
        bool Move = false)
    {
        public double Height => Count * ButtonSize + BarPadding * 2;
    }

    public static bool IsEligible(IReadOnlyList<Stroke> strokes, ToolKind tool)
    {
        if (tool is ToolKind.Stamp or ToolKind.Eraser or ToolKind.Laser)
            return false;
        return strokes.Count > 0 && strokes.All(s =>
            s.Kind != ShapeKind.Stamp);
    }

    public static string SuppressionReason(IReadOnlyList<Stroke> strokes, ToolKind tool)
    {
        if (tool == ToolKind.Stamp || strokes.Any(s => s.Kind == ShapeKind.Stamp))
            return "stamp";
        if (tool is ToolKind.Eraser or ToolKind.Laser)
            return "tool";
        return "not-double-tap";
    }

    /// <summary>Arm rule: selection tools show at once;
    /// every other tool needs a genuine double-tap.</summary>
    public static bool ShouldArm(ToolKind tool, bool eligible,
                                 bool isDoubleTap) =>
        eligible && (tool is ToolKind.Select or ToolKind.Lasso
                     || isDoubleTap);

    public static Actions For(bool eligible, bool selectedOrDoubleTap,
                              bool moveVisible = false) =>
        eligible && selectedOrDoubleTap
            ? new Actions(true, true, true, moveVisible ? 4 : 3,
                          Move: moveVisible)
            : new Actions(false, false, false, 0);

    public static bool ShapesPasteVisible(bool clipboardHasInk) => clipboardHasInk;
}
