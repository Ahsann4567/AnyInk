namespace AhsAnnotate.Models;

/// <summary>Why sticky compass/divider was deselected. Sticky
/// means repeated geometry use only; it must never trap the
/// teacher inside Shapes or block tabs/pages/tools.</summary>
public enum GeometryEscapeReason
{
    SameInstrument,
    OtherTool,
    OtherShape,
    Toolbar,
    Tab,
    Page,
    EscapeKey,
    RightClick,
    WindowDeactivated,
    CaptureWatchdog,
}

/// <summary>Where a press landed, classified by the window
/// before the canvas can claim it.</summary>
public enum GeometryPressTarget
{
    Canvas,
    SameInstrument,
    OtherGeometry,
    ToolbarOrPopover,
    TabBar,
    PageControls,
    OtherChrome,
}

/// <summary>Isolated escape policy for measurement instruments.
/// A separate DLL would not change this state machine; keeping
/// the decision here gives the same boundary without packaging,
/// versioning or load-order risk. The window/canvas only wire
/// the decision to WPF capture and tool selection.</summary>
public static class GeometryEscapeModule
{
    public static bool ShouldEscape(
        GeoToolKind active, GeometryPressTarget target) =>
        GeometryToolPolicy.IsSticky(active)
        && target is not GeometryPressTarget.Canvas
            and not GeometryPressTarget.SameInstrument
            and not GeometryPressTarget.OtherGeometry;

    public static GeometryEscapeReason ReasonFor(
        GeometryPressTarget target) => target switch
    {
        GeometryPressTarget.TabBar => GeometryEscapeReason.Tab,
        GeometryPressTarget.PageControls => GeometryEscapeReason.Page,
        GeometryPressTarget.ToolbarOrPopover =>
            GeometryEscapeReason.Toolbar,
        _ => GeometryEscapeReason.OtherTool,
    };

    /// <summary>Capture may live only while a real contact is
    /// down and a geometry drag is running. Anything else is a
    /// stale capture that can route later toolbar/tab taps to
    /// the canvas, so the watchdog releases it.</summary>
    public static bool CaptureIsStale(
        bool captureHeld, bool contactDown, bool geometryDrag) =>
        captureHeld && (!contactDown || !geometryDrag);
}
