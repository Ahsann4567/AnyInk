namespace AhsAnnotate.Models;

/// <summary>Input flavour a board may report for ONE physical press.
/// The same finger often arrives as touch + promoted mouse (+ raw);
/// exactly one flavour may own a tool session, the rest are twins.</summary>
public enum InputFlavour { Touch, Stylus, Mouse, Raw }

public enum ToolPressOutcome
{
    /// <summary>This press owns the tool session.</summary>
    Owned,
    /// <summary>Duplicate flavour of the owning press: swallow it,
    /// never start a second action alongside.</summary>
    DuplicateSwallowed,
    /// <summary>Tool does not want this press at all.</summary>
    NotMine
}

/// <summary>
/// Shared core (the only shared part): single-owner session state.
/// Every tool module owns its OWN ToolSession instance — no tool
/// reads or writes another tool's session, so fixing one tool's
/// press/move/release cannot move another tool's state.
/// Allocation-free: plain fields, safe on the hot input path.
/// </summary>
public sealed class ToolSession
{
    public bool Active { get; private set; }
    public InputFlavour OwnerFlavour { get; private set; }
    public int OwnerId { get; private set; }
    /// <summary>Set on release/cancel: caller must release mouse/
    /// touch capture even if a duplicate lift arrives first
    /// (divider-hang regression: capture held, toolbar dead).</summary>
    public bool CaptureReleaseRequired { get; private set; }

    public ToolPressOutcome Press(InputFlavour flavour, int id)
    {
        if (Active) return ToolPressOutcome.DuplicateSwallowed;
        Active = true;
        OwnerFlavour = flavour;
        OwnerId = id;
        CaptureReleaseRequired = false;
        return ToolPressOutcome.Owned;
    }

    /// <summary>True only for the owning flavour/id.</summary>
    public bool Move(InputFlavour flavour, int id) =>
        Active && flavour == OwnerFlavour && id == OwnerId;

    /// <summary>Release by owner ends the session. A duplicate
    /// flavour's lift NEVER ends (or restarts) the owner's drag,
    /// but capture must still be released by the caller.</summary>
    public bool Release(InputFlavour flavour, int id)
    {
        CaptureReleaseRequired = true;
        if (!Active) return false;
        if (flavour != OwnerFlavour || id != OwnerId) return false;
        Active = false;
        return true;
    }

    public void Cancel()
    {
        Active = false;
        CaptureReleaseRequired = true;
    }

    public void Reset()
    {
        Active = false;
        CaptureReleaseRequired = false;
    }
}

/// <summary>Shared input arbitration: which module may take a press.
/// Order is fixed and total — geometry modal first (it owns every
/// press), then the explicitly selected tool only. No tool falls
/// through into another tool's action (compass -&gt; intelligent
/// scribble regression).</summary>
public static class InputArbitration
{
    public enum PressRoute
    {
        GeometryModal, GeometryEdgeBody, SelectedTool, None
    }

    public static PressRoute Route(GeoToolKind geo, bool onInstrumentBody,
                                   ToolKind selected)
    {
        if (GeometryToolPolicy.IsModal(geo))
            return PressRoute.GeometryModal;
        if (GeometryToolPolicy.IsEdgeInstrument(geo) && onInstrumentBody)
            return PressRoute.GeometryEdgeBody;
        return PressRoute.SelectedTool;
    }

    /// <summary>Intelligent-shape writing may run ONLY when Shapes
    /// is the selected tool, intelligent is on, and no modal
    /// instrument is out. Compass/divider can never coexist.</summary>
    public static bool IntelligentMayWrite(ToolKind selected,
        bool intelligentOn, GeoToolKind geo) =>
        selected == ToolKind.Shapes && intelligentOn
        && !GeometryToolPolicy.IsModal(geo);
}
