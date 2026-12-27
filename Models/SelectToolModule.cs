namespace AhsAnnotate.Models;

/// <summary>Select module: rectangle + lasso (lasso priority) +
/// move/scale/rotate edit. Selection survives Select&lt;-&gt;Lasso
/// and Shapes; every other tool clears it (toolbar module plan).</summary>
public sealed class SelectToolModule
{
    public ToolSession Session { get; } = new();
    public bool LassoMode { get; set; } = true; // lasso is priority

    public static bool KeepsSelection(ToolKind t) =>
        t is ToolKind.Select or ToolKind.Lasso or ToolKind.Shapes
            or ToolKind.Text;

    /// <summary>Rectangle select behaves like lasso: outline-
    /// intersecting ink/shapes/tables are selected.</summary>
    public static bool RectangleSelectsIntersecting => true;
    public static bool LassoSelectsIntersecting => true;

    /// <summary>Weak-board flavour policy: a select drag feeds
    /// from touch, stylus, promoted mouse and raw alike. The
    /// board may adopt the drag as touch-owned yet keep sending
    /// only stylus/mouse moves; swallowing those froze the
    /// lasso/box at its press point and lift cleared selection.
    /// Endpoint/lasso appends are idempotent/distance-guarded,
    /// so duplicate flavours are harmless.</summary>
    public static bool DragMayFeedEveryFlavour(string drag) =>
        drag is "SelectRect" or "SelectLasso" or "SelectMove"
            or "SelectScale" or "SelectFree" or "SelectRotate" or "TableLine";

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Move(InputFlavour f, int id) => Session.Move(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
