namespace AhsAnnotate.Models;

/// <summary>Four flip directions (teacher 2026-12-24 07:19):
/// mirrored copy touching the original on that side — Left
/// across the left edge, Right across the right edge, Up across
/// the top edge, Down across the bottom edge. Symbol direction
/// matches placement direction.</summary>
public enum FlipDirection { Left, Right, Up, Down }

/// <summary>
/// Adjacent flip only. Original stays exactly in place; a
/// mirrored copy is created across the shared edge, same size
/// and alignment, touching with no gap/offset. Neither in-place
/// mirror (symmetric shapes showed no board change) nor offset
/// duplicate. Compass/divider/geometry/table/intelligent art
/// all work as strokes. Table spacing mirrors; corners TL,TR,BR,BL.
/// Stamp/freehand are excluded by SelectionBarModule.
/// </summary>
public static class SelectionFlipModule
{
    /// <summary>Glossy icon key per direction; the dark filled
    /// triangle sits on the destination side pointing that way,
    /// so the symbol alone says where the copy lands.</summary>
    public static string IconKeyFor(FlipDirection direction) =>
        "Flip" + direction;

    public static (double MinX, double MinY, double MaxX, double MaxY)
        BoundsOf(IEnumerable<Stroke> strokes)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        bool any = false;
        foreach (var s in strokes)
        {
            if (s.Points.Count == 0) continue;
            any = true;
            var b = ShapeGeometry.Bounds(s);
            minX = Math.Min(minX, b.MinX); minY = Math.Min(minY, b.MinY);
            maxX = Math.Max(maxX, b.MaxX); maxY = Math.Max(maxY, b.MaxY);
        }
        return any ? (minX, minY, maxX, maxY) : (0, 0, 0, 0);
    }

    public static List<Stroke> CreateAdjacent(
        IReadOnlyList<Stroke> strokes, FlipDirection direction)
    {
        var targets = strokes.Where(s => s.Points.Count > 0).ToList();
        if (targets.Count == 0) return new();
        var b = BoundsOf(targets);
        var copies = new List<Stroke>(targets.Count);
        foreach (var s in targets)
        {
            var copy = s.Clone();
            foreach (var p in copy.Points)
            {
                switch (direction)
                {
                    case FlipDirection.Left: p.X = 2 * b.MinX - p.X; break;
                    case FlipDirection.Right: p.X = 2 * b.MaxX - p.X; break;
                    case FlipDirection.Up: p.Y = 2 * b.MinY - p.Y; break;
                    default: p.Y = 2 * b.MaxY - p.Y; break;
                }
            }
            if (copy.Kind is ShapeKind.Table or ShapeKind.Stamp or ShapeKind.Subject &&
                copy.Points.Count >= 4)
            {
                if (direction is FlipDirection.Left or FlipDirection.Right)
                {
                    (copy.Points[0], copy.Points[1]) = (copy.Points[1], copy.Points[0]);
                    (copy.Points[2], copy.Points[3]) = (copy.Points[3], copy.Points[2]);
                }
                else
                {
                    (copy.Points[0], copy.Points[3]) = (copy.Points[3], copy.Points[0]);
                    (copy.Points[1], copy.Points[2]) = (copy.Points[2], copy.Points[1]);
                }
            }
            if (copy.Kind == ShapeKind.Table)
            {
                if (direction is FlipDirection.Left or FlipDirection.Right &&
                    copy.TableColPositions.Count > 1)
                    copy.TableColPositions = Mirror(copy.TableColPositions);
                if (direction is FlipDirection.Up or FlipDirection.Down &&
                    copy.TableRowPositions.Count > 1)
                    copy.TableRowPositions = Mirror(copy.TableRowPositions);
            }
            copies.Add(copy);
        }
        return copies;
    }

    private static List<double> Mirror(List<double> fractions) =>
        fractions.AsEnumerable().Reverse().Select(u => 1 - u).ToList();
}
