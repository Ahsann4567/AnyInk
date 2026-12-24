namespace AhsAnnotate.Models;

/// <summary>Shapes module: line/rect/ellipse/table/intelligent.
/// Owns live-preview feeding and table rules. A shape stays
/// selected after creation for colour/thickness/move/resize.</summary>
public sealed class ShapeToolModule
{
    public ToolSession Session { get; } = new();
    public ShapeKind Current { get; set; } = ShapeKind.Line;
    public bool Intelligent { get; set; }
    public int TableRows { get; set; } = 3;
    public int TableCols { get; set; } = 3;
    /// <summary>Shape thickness/colour slider gesture: live
    /// preview every move, one undo on release.</summary>
    public ThicknessPreviewGesture ThicknessGesture { get; } = new();

    /// <summary>Live preview follows ANY flavour (idempotent
    /// endpoint) except a modal compass/divider press, which
    /// must never feed/write a shape alongside.</summary>
    public static bool PreviewMayFeed(bool dragLive, GeoToolKind geo) =>
        GeometryToolPolicy.ShapePreviewMayFeed(dragLive, geo);

    /// <summary>Table line: Pointer only. Pen writes over it,
    /// Shapes selects/moves the whole table, cell interior
    /// selects nothing (lasso/rectangle own whole-table).</summary>
    public static bool TableLineGrabbedBy(ToolKind t) =>
        PointerToolModule.SlidesTableLine(t);

    public static bool StaysSelectedAfterCreate => true;

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Move(InputFlavour f, int id) => Session.Move(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
