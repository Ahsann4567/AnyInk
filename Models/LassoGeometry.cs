namespace AhsAnnotate.Models;

/// <summary>
/// Pure lasso-selection geometry (no WPF, headless-testable): a freeform
/// polygon drawn around annotations on the page. A stroke/shape is
/// selected when its ink outline lies inside the polygon — every
/// outline point inside (boundary counts as inside), so a stroke that
/// crosses the lasso edge is left out, exactly like circling whole
/// items on a smartboard. Shapes are tested by their outline segments
/// (ellipse/circle sampled), not just their two defining points, so a
/// big rectangle whose corners are circled but whose edge cuts outside
/// a concave lasso is not falsely taken.
/// </summary>
public static class LassoGeometry
{
    /// <summary>Point-in-polygon (even-odd ray cast). Points on an edge
    /// (within <paramref name="boundaryTolerancePt"/>) count as inside,
    /// so ink touching the lasso line is still selected.</summary>
    public static bool Contains(IReadOnlyList<InkPoint> polygon, double x, double y,
                                double boundaryTolerancePt = 0.75)
    {
        if (polygon.Count < 3) return false;

        // Boundary first: on (or almost on) any edge = inside.
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var seg = new ShapeGeometry.Seg(polygon[j].X, polygon[j].Y,
                                            polygon[i].X, polygon[i].Y);
            if (ShapeGeometry.DistanceToSegment(x, y, seg) <= boundaryTolerancePt)
                return true;
        }

        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            double xi = polygon[i].X, yi = polygon[i].Y;
            double xj = polygon[j].X, yj = polygon[j].Y;
            // Edge straddles the horizontal ray at y?
            if ((yi > y) == (yj > y)) continue;
            double xCross = xi + (y - yi) / (yj - yi) * (xj - xi);
            if (x < xCross) inside = !inside;
        }
        return inside;
    }

    /// <summary>Absolute polygon area in square page points (shoelace).
    /// Near-zero area means the "lasso" was really a tap or a line.</summary>
    public static double Area(IReadOnlyList<InkPoint> polygon)
    {
        if (polygon.Count < 3) return 0;
        double sum = 0;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            sum += polygon[j].X * polygon[i].Y - polygon[i].X * polygon[j].Y;
        return Math.Abs(sum) / 2.0;
    }

    /// <summary>True when the stroke's whole outline is inside the
    /// lasso. Freehand/polyline/curve: every point. Shapes: every
    /// outline segment endpoint (sampled for ellipse/circle/arrow),
    /// which also covers the bounds corners of box shapes.</summary>
    public static bool IsStrokeInside(Stroke stroke, IReadOnlyList<InkPoint> polygon)
    {
        if (polygon.Count < 3 || stroke.Points.Count == 0) return false;
        if (stroke.Kind is ShapeKind.Freehand or ShapeKind.Polyline or ShapeKind.Curve)
            return stroke.Points.All(p => Contains(polygon, p.X, p.Y));

        foreach (var seg in ShapeGeometry.Segments(stroke))
        {
            if (!Contains(polygon, seg.X1, seg.Y1) ||
                !Contains(polygon, seg.X2, seg.Y2))
                return false;
        }
        return true;
    }

    /// <summary>Every stroke fully circled by the lasso, in page order.</summary>
    public static List<Stroke> SelectInside(IEnumerable<Stroke> strokes,
                                            IReadOnlyList<InkPoint> polygon) =>
        polygon.Count < 3
            ? new List<Stroke>()
            : strokes.Where(s => IsStrokeInside(s, polygon)).ToList();

    /// <summary>True when outline intersects lasso: endpoint
    /// inside, segment crossing a lasso edge, or lasso wholly
    /// inside a closed shape/table interior. This is the board
    /// rule (same as rectangle); requiring the whole outline
    /// inside made ordinary circling select nothing.</summary>
    public static bool IntersectsStroke(Stroke stroke,
                                        IReadOnlyList<InkPoint> polygon)
    {
        if (polygon.Count < 3 || stroke.Points.Count == 0) return false;
        foreach (var seg in ShapeGeometry.Segments(stroke))
        {
            if (Contains(polygon, seg.X1, seg.Y1) ||
                Contains(polygon, seg.X2, seg.Y2)) return true;
            for (int i = 0, j = polygon.Count - 1;
                 i < polygon.Count; j = i++)
                if (SegmentsIntersect(seg,
                        new ShapeGeometry.Seg(polygon[j].X, polygon[j].Y,
                                              polygon[i].X, polygon[i].Y)))
                    return true;
        }
        double cx = polygon.Average(p => p.X);
        double cy = polygon.Average(p => p.Y);
        return InteriorContains(stroke, cx, cy);
    }

    public static List<Stroke> SelectIntersecting(
        IEnumerable<Stroke> strokes, IReadOnlyList<InkPoint> polygon) =>
        polygon.Count < 3
            ? new List<Stroke>()
            : strokes.Where(s => IntersectsStroke(s, polygon)).ToList();

    private static double Cross(double ax, double ay, double bx,
                                double by, double cx, double cy) =>
        (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);

    private static bool SegmentsIntersect(ShapeGeometry.Seg a,
                                          ShapeGeometry.Seg b)
    {
        double d1 = Cross(b.X1, b.Y1, b.X2, b.Y2, a.X1, a.Y1);
        double d2 = Cross(b.X1, b.Y1, b.X2, b.Y2, a.X2, a.Y2);
        double d3 = Cross(a.X1, a.Y1, a.X2, a.Y2, b.X1, b.Y1);
        double d4 = Cross(a.X1, a.Y1, a.X2, a.Y2, b.X2, b.Y2);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) &&
               ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    // ----- Rectangle selection: lasso's sibling -----
    // A box selects ink/shapes/tables the way a teacher expects
    // from dragging over them: the stroke's actual outline
    // intersects the box (contained ink included), or the box
    // sits inside a closed shape/table interior. Outline-based,
    // not bounds-based: a diagonal line whose bounding box
    // overlaps the selection box but whose ink never enters it
    // is NOT taken, and neither is the empty corner of a circle.

    /// <summary>True when the stroke should be taken by a
    /// rectangle selection box (page points, min/max any order).</summary>
    public static bool RectSelects(Stroke stroke, double x1, double y1,
                                   double x2, double y2)
    {
        if (stroke.Points.Count == 0) return false;
        double minX = Math.Min(x1, x2), maxX = Math.Max(x1, x2);
        double minY = Math.Min(y1, y2), maxY = Math.Max(y1, y2);
        // Bounds disjoint: outline and interior are inside the
        // bounds (arrowheads may poke a little outside, so pad).
        var b = ShapeGeometry.Bounds(stroke);
        double pad = stroke.Width + 30;
        if (b.MaxX + pad < minX || b.MinX - pad > maxX ||
            b.MaxY + pad < minY || b.MinY - pad > maxY)
            return false;
        foreach (var seg in ShapeGeometry.Segments(stroke))
            if (SegmentIntersectsRect(seg, minX, minY, maxX, maxY))
                return true;
        // No outline in the box: the box may sit wholly inside a
        // closed shape/table (dragging a small box inside a big
        // table cell or rectangle still takes that table/shape).
        return InteriorContains(stroke,
            (minX + maxX) / 2, (minY + maxY) / 2);
    }

    /// <summary>Every stroke taken by the rectangle box, page order.</summary>
    public static List<Stroke> SelectInRect(IEnumerable<Stroke> strokes,
                                            double x1, double y1,
                                            double x2, double y2) =>
        strokes.Where(s => RectSelects(s, x1, y1, x2, y2)).ToList();

    private static bool PointInRect(double x, double y, double minX,
                                    double minY, double maxX, double maxY) =>
        x >= minX && x <= maxX && y >= minY && y <= maxY;

    private static bool SegmentIntersectsRect(ShapeGeometry.Seg seg,
        double minX, double minY, double maxX, double maxY)
    {
        if (PointInRect(seg.X1, seg.Y1, minX, minY, maxX, maxY) ||
            PointInRect(seg.X2, seg.Y2, minX, minY, maxX, maxY))
            return true;
        // Liang-Barsky clip: segment crosses the box at all?
        double dx = seg.X2 - seg.X1, dy = seg.Y2 - seg.Y1;
        double t0 = 0, t1 = 1;
        foreach (var (p, q) in new[]
                 {
                     (-dx, seg.X1 - minX), (dx, maxX - seg.X1),
                     (-dy, seg.Y1 - minY), (dy, maxY - seg.Y1),
                 })
        {
            if (Math.Abs(p) < 1e-12)
            {
                if (q < 0) return false; // parallel and outside
                continue;
            }
            double t = q / p;
            if (p < 0) t0 = Math.Max(t0, t);
            else t1 = Math.Min(t1, t);
            if (t0 > t1) return false;
        }
        return true;
    }

    /// <summary>Exact-ish interior test for closed shapes/tables
    /// (open ink/lines/axes have no interior).</summary>
    private static bool InteriorContains(Stroke s, double x, double y)
    {
        switch (s.Kind)
        {
            case ShapeKind.Table:
                return ShapeGeometry.TableContains(s, x, y);
            case ShapeKind.Ellipse:
            case ShapeKind.Circle:
            {
                var (cx, cy, rx, ry) = ShapeGeometry.EllipseParams(s);
                if (rx <= 0 || ry <= 0) return false;
                double nx = (x - cx) / rx, ny = (y - cy) / ry;
                return nx * nx + ny * ny <= 1;
            }
            case ShapeKind.Rectangle:
            case ShapeKind.Square:
            case ShapeKind.Stamp:
            case ShapeKind.Text:
            {
                var b = ShapeGeometry.Bounds(s);
                return PointInRect(x, y, b.MinX, b.MinY, b.MaxX, b.MaxY);
            }
            case ShapeKind.Triangle:
            case ShapeKind.RightTriangle:
            case ShapeKind.Trapezoid:
            {
                // Outline segments are emitted in polygon order;
                // their start points are the vertices.
                var polygon = ShapeGeometry.Segments(s)
                    .Select(seg => new InkPoint(seg.X1, seg.Y1)).ToList();
                return Contains(polygon, x, y);
            }
            default:
                return false;
        }
    }
}
