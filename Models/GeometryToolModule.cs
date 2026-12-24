namespace AhsAnnotate.Models;

/// <summary>Geometry module: compass/divider (modal, sticky),
/// set squares/drafter (edge), ruler/protractor overlays.
/// Finishing a use NEVER deselects compass/divider and NEVER
/// hands the next press to Intelligent Shapes. Unselect is an
/// explicit tap on the same instrument or another tool/shape.</summary>
public sealed class GeometryToolModule
{
    public ToolSession Session { get; } = new();
    public GeoToolKind Active { get; private set; } = GeoToolKind.None;

    /// <summary>Toggle same instrument = unselect; other = switch.</summary>
    public GeoToolKind Toggle(GeoToolKind kind)
    {
        Active = Active == kind ? GeoToolKind.None : kind;
        if (Active == GeoToolKind.None) Session.Cancel();
        return Active;
    }

    public void Set(GeoToolKind kind)
    {
        Active = kind;
        if (kind == GeoToolKind.None) Session.Cancel();
    }

    /// <summary>After a completed/cancelled-by-release use the
    /// instrument stays exactly as selected (sticky).</summary>
    public GeoToolKind AfterUse() => Active;

    public bool DismissOnToolSelect(ToolKind tool) =>
        GeometryToolPolicy.DismissOnExplicitToolSelect(Active, tool);

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Move(InputFlavour f, int id) => Session.Move(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
