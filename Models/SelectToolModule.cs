namespace AhsAnnotate.Models;

/// <summary>Select module: rectangle + lasso (lasso priority) +
/// move/scale/rotate edit. Selection survives Select&lt;-&gt;Lasso
/// and Shapes; every other tool clears it (toolbar module plan).</summary>
public sealed class SelectToolModule
{
    public ToolSession Session { get; } = new();
    public bool LassoMode { get; set; } = true; // lasso is priority

    public static bool KeepsSelection(ToolKind t) =>
        t is ToolKind.Select or ToolKind.Lasso or ToolKind.Shapes;

    /// <summary>Rectangle select behaves like lasso: outline-
    /// intersecting ink/shapes/tables are selected.</summary>
    public static bool RectangleSelectsIntersecting => true;

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Move(InputFlavour f, int id) => Session.Move(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
