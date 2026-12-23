namespace AhsAnnotate.Models;

/// <summary>
/// Live shape preview cache key (weak-PC shape report): the
/// preview visual is rebuilt only when this key changes, so the
/// key must capture EVERYTHING that changes the drawn shape.
/// The old key used only the last point: a table drags by
/// rewriting all four corners, and its last corner is
/// (originX, endY), so dragging a table purely horizontally
/// never changed the key and the live preview stayed frozen at
/// its degenerate start size — the shape only appeared on lift.
/// Bounds + first/second/last points + count + kind + width +
/// view transform cover every shape kind (rect/ellipse/line end
/// point, table corners, free-path appends) with O(points) cost
/// only for the bounds scan of a usually 2-4 point shape.
/// Pure logic, covered by LogicTests.
/// </summary>
public readonly record struct ShapePreviewKey(
    Stroke? Stroke, ShapeKind Kind, double Width, int Points,
    double MinX, double MinY, double MaxX, double MaxY,
    double FirstX, double FirstY, double SecondX, double SecondY,
    double LastX, double LastY,
    double Scale, double OffX, double OffY)
{
    public static ShapePreviewKey For(Stroke stroke, double scale,
                                      double offX, double offY)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var p in stroke.Points)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        if (stroke.Points.Count == 0)
            minX = minY = maxX = maxY = 0;
        var first = stroke.Points.Count > 0 ? stroke.Points[0] : null;
        var second = stroke.Points.Count > 1 ? stroke.Points[1] : null;
        var last = stroke.Points.Count > 0 ? stroke.Points[^1] : null;
        return new ShapePreviewKey(
            stroke, stroke.Kind, stroke.Width, stroke.Points.Count,
            minX, minY, maxX, maxY,
            first?.X ?? 0, first?.Y ?? 0,
            second?.X ?? 0, second?.Y ?? 0,
            last?.X ?? 0, last?.Y ?? 0,
            scale, offX, offY);
    }
}
