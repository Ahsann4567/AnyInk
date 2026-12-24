namespace AhsAnnotate.Models;

/// <summary>Geometry-box instruments (from the classic school geometry box).</summary>
public enum GeoToolKind
{
    None,
    Compass,
    Divider,
    SetSquare45,
    SetSquare60,
    Drafter
}

/// <summary>
/// Which geometry instrument may stay out for which explicit tool choice.
///
/// Board regression (2026-12-24, v1.0.11 diagnostics): the compass was
/// left active, then Pen / Highlighter were tapped again and again.
/// SelectTool deliberately kept every instrument for ink tools, and
/// re-tapping the already-active Pen only opened its popover, so the
/// compass consumed every canvas press and no pen wrote at all
/// (tool=Pen geo=Compass, touchDown, never inkPointerDown/stroke).
/// Pointer finally cleared it and writing returned at once.
///
/// Compass and divider are modal STICKY instruments (board rule,
/// 2026-12-24): finishing one use never deselects them and never
/// hands the next press to Intelligent Shapes. They stay selected
/// for repeated use until the teacher taps the same instrument to
/// unselect it, or explicitly chooses another tool/shape (which
/// routes through SelectTool). Set squares and the drafter are edge
/// instruments: they stay out for Pen/Highlighter/Shapes so ink can
/// snap along their edges, and only block ink on their own
/// body/rotate handle — never the whole page.
/// </summary>
public static class GeometryToolPolicy
{
    public static bool IsModal(GeoToolKind geo) =>
        geo is GeoToolKind.Compass or GeoToolKind.Divider;

    /// <summary>Compass/divider remain the selected instrument after
    /// every completed, cancelled-by-release, or repeated use. Only
    /// an explicit unselect/other-tool choice may clear them.</summary>
    public static bool IsSticky(GeoToolKind geo) => IsModal(geo);

    public static bool StaysSelectedAfterUse(GeoToolKind geo) =>
        IsSticky(geo);

    public static bool IsEdgeInstrument(GeoToolKind geo) =>
        geo is GeoToolKind.SetSquare45 or GeoToolKind.SetSquare60
            or GeoToolKind.Drafter;

    /// <summary>True when an explicit main-tool selection must put
    /// this instrument away before the tool can work.</summary>
    public static bool DismissOnExplicitToolSelect(
        GeoToolKind geo, ToolKind tool)
    {
        if (geo == GeoToolKind.None) return false;
        if (IsModal(geo)) return true;
        // Edge instruments stay only for the tools that draw with them.
        return tool is not (ToolKind.Pen or ToolKind.Highlighter
                            or ToolKind.Shapes);
    }

    /// <summary>True when a press at this spot belongs to the
    /// instrument instead of ink. Modal instruments own every press;
    /// edge instruments own only their body/rotate handle.</summary>
    public static bool BlocksInkAt(GeoToolKind geo, bool onInstrument) =>
        IsModal(geo) || (IsEdgeInstrument(geo) && onInstrument);

    /// <summary>Separate per-tool input logic, no cross-tool
    /// conflict: a live shape drag's preview may be fed by ANY
    /// input flavour (touch/stylus/mouse/raw — endpoint updates
    /// are idempotent, freehand points distance-guarded), so
    /// whichever flavour the board keeps sending, the preview
    /// follows. The ONLY exception is a modal compass/divider
    /// press, which owns its input outright and must never
    /// also feed/write a shape alongside (compass regression).
    /// Edge instruments never block the shape preview.</summary>
    public static bool ShapePreviewMayFeed(
        bool shapeDragLive, GeoToolKind geo) =>
        shapeDragLive && !IsModal(geo);
}
