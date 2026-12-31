namespace AhsAnnotate.Models;

/// <summary>Toolbar/tool-selection module: the ONE place that
/// decides what a tool tap means. It returns a plan; the window
/// only applies it. No tool button handler invents its own
/// transition (that is how compass trapped the pen).</summary>
public static class ToolbarSelectionModule
{
    public readonly record struct Plan(
        bool OpenPopoverOnly,
        bool DismissGeometry,
        bool ClearSelection,
        bool IsNoOp);

    public static Plan Decide(ToolKind current, ToolKind tapped,
                              GeoToolKind geo, bool uiSynced,
                              bool keepPopover,
                              bool hasActiveSelection = false)
    {
        bool dismissGeo =
            GeometryToolPolicy.DismissOnExplicitToolSelect(geo, tapped);
        // Re-tap of active pen/highlighter/eraser/shapes opens its
        // popover ONLY when no modal instrument is trapping it;
        // with compass/divider out, the tap means "give me this
        // tool back" and must dismiss the instrument.
        // Pen slot shows Highlighter/Laser/Stamp icon while those
        // tools are active (they live in Pen options), so tapping
        // the slot (Tag=Pen) is a re-tap of the CURRENT tool:
        // open options, never switch to the last pen type
        // (Chinese brush report, still after Fix3 icon fix).
        bool penSlotRetap = tapped == ToolKind.Pen
            && current is ToolKind.Highlighter or ToolKind.Laser
                or ToolKind.Stamp;
        bool hlSlotRetap = tapped == ToolKind.Highlighter
            && current == ToolKind.Laser;
        bool popoverOnly = !dismissGeo
            && ((tapped == current
                 && tapped is ToolKind.Pen or ToolKind.Highlighter
                     or ToolKind.Eraser or ToolKind.Shapes)
                || penSlotRetap || hlSlotRetap);
        bool noOp = !dismissGeo && uiSynced && !keepPopover
            && (tapped == current || penSlotRetap || hlSlotRetap);
        // Pen tap with an active annotation selection keeps
        // it (copy recolour via pen picker); writing clears
        // it. Every other non-selection tool still clears.
        bool clear = !SelectToolModule.KeepsSelection(tapped)
            && !(tapped == ToolKind.Pen && hasActiveSelection);
        return new Plan(popoverOnly, dismissGeo, clear, noOp);
    }
}
