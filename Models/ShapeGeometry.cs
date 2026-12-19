namespace AhsAnnotate.Models;

/// <summary>
/// Pure geometry for shapes and selection transforms, in PDF page points.
/// No WPF dependency, so it is unit-testable headlessly. Rendering and
/// PDF/PNG export both draw from <see cref="Segments"/> (ellipse/circle are
/// drawn natively by renderers, approximated here for hit-testing).
/// </summary>
public static class ShapeGeometry
{
    public readonly record struct Seg(double X1, double Y1, double X2, double Y2);

    /// <summary>Axis-aligned bounds (minX, minY, maxX, maxY) of a stroke/shape.</summary>
    public static (double MinX, double MinY, double MaxX, double MaxY) Bounds(Stroke s)
    {
        if (s.Points.Count == 0) return (0, 0, 0, 0);
        if (s.Kind == ShapeKind.Circle && s.Points.Count >= 2)
        {
            double r = Radius(s);
            var c = s.Points[0];
            return (c.X - r, c.Y - r, c.X + r, c.Y + r);
        }
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (var p in s.Points)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        return (minX, minY, maxX, maxY);
    }

    public static double Radius(Stroke s) =>
        s.Points.Count >= 2
            ? Math.Sqrt(Math.Pow(s.Points[1].X - s.Points[0].X, 2) + Math.Pow(s.Points[1].Y - s.Points[0].Y, 2))
            : 0;

    /// <summary>All line segments that make up the shape outline (incl. arrowheads/axes).</summary>
    public static List<Seg> Segments(Stroke s)
    {
        var segs = new List<Seg>();
        if (s.Points.Count < 2)
        {
            if (s.Points.Count == 1)
                segs.Add(new Seg(s.Points[0].X, s.Points[0].Y, s.Points[0].X, s.Points[0].Y));
            return segs;
        }
        if (s.Kind == ShapeKind.Stamp)
            return StampGeometry.Segments(s);
        var a = s.Points[0];
        var b = s.Points[1];
        double minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X);
        double minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);

        switch (s.Kind)
        {
            case ShapeKind.Line:
                segs.Add(new Seg(a.X, a.Y, b.X, b.Y));
                break;
            case ShapeKind.Arrow:
                segs.Add(new Seg(a.X, a.Y, b.X, b.Y));
                segs.AddRange(ArrowHead(a.X, a.Y, b.X, b.Y, HeadSize(s)));
                break;
            case ShapeKind.Rectangle:
            case ShapeKind.Square:
                segs.Add(new Seg(minX, minY, maxX, minY));
                segs.Add(new Seg(maxX, minY, maxX, maxY));
                segs.Add(new Seg(maxX, maxY, minX, maxY));
                segs.Add(new Seg(minX, maxY, minX, minY));
                break;
            case ShapeKind.Trapezoid:
            {
                // Isosceles trapezoid in the drag box: top edge is the
                // middle half, base is the full box width.
                double inset = (maxX - minX) / 4;
                segs.Add(new Seg(minX + inset, minY, maxX - inset, minY));
                segs.Add(new Seg(maxX - inset, minY, maxX, maxY));
                segs.Add(new Seg(maxX, maxY, minX, maxY));
                segs.Add(new Seg(minX, maxY, minX + inset, minY));
                break;
            }
            case ShapeKind.DottedLine:
            {
                // Real dots as short segments with round caps in both
                // renderers (screen + PDF export share Segments), so
                // no dash-style API differences can break the look.
                double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) +
                                       (b.Y - a.Y) * (b.Y - a.Y));
                if (len < 0.01) { segs.Add(new Seg(a.X, a.Y, a.X, a.Y)); break; }
                double ux = (b.X - a.X) / len, uy = (b.Y - a.Y) / len;
                double dot = Math.Max(0.6, s.Width * 0.7);
                double step = Math.Max(4.5, s.Width * 3.0);
                for (double t = 0; t <= len; t += step)
                {
                    double t2 = Math.Min(len, t + dot);
                    segs.Add(new Seg(a.X + ux * t, a.Y + uy * t,
                                     a.X + ux * t2, a.Y + uy * t2));
                }
                break;
            }
            case ShapeKind.Polyline:
            case ShapeKind.Curve:
                for (int i = 1; i < s.Points.Count; i++)
                    segs.Add(new Seg(s.Points[i - 1].X, s.Points[i - 1].Y,
                                     s.Points[i].X, s.Points[i].Y));
                break;
            case ShapeKind.Triangle:
            {
                double midX = (minX + maxX) / 2;
                segs.Add(new Seg(midX, minY, maxX, maxY));
                segs.Add(new Seg(maxX, maxY, minX, maxY));
                segs.Add(new Seg(minX, maxY, midX, minY));
                break;
            }
            case ShapeKind.RightTriangle:
                // Right angle at bottom-left.
                segs.Add(new Seg(minX, minY, minX, maxY));
                segs.Add(new Seg(minX, maxY, maxX, maxY));
                segs.Add(new Seg(maxX, maxY, minX, minY));
                break;
            case ShapeKind.Axes:
            {
                // Origin at bottom-left of the drag box; x-axis right, y-axis up.
                double ox = minX, oy = maxY;
                segs.Add(new Seg(ox, oy, maxX, oy));
                segs.AddRange(ArrowHead(ox, oy, maxX, oy, HeadSize(s)));
                segs.Add(new Seg(ox, oy, ox, minY));
                segs.AddRange(ArrowHead(ox, oy, ox, minY, HeadSize(s)));
                break;
            }
            case ShapeKind.Ellipse:
            case ShapeKind.Circle:
            {
                var (cx, cy, rx, ry) = EllipseParams(s);
                const int steps = 48;
                for (int i = 0; i < steps; i++)
                {
                    double t0 = i * 2 * Math.PI / steps, t1 = (i + 1) * 2 * Math.PI / steps;
                    segs.Add(new Seg(cx + rx * Math.Cos(t0), cy + ry * Math.Sin(t0),
                                     cx + rx * Math.Cos(t1), cy + ry * Math.Sin(t1)));
                }
                break;
            }
            default: // Freehand polyline
                for (int i = 1; i < s.Points.Count; i++)
                    segs.Add(new Seg(s.Points[i - 1].X, s.Points[i - 1].Y, s.Points[i].X, s.Points[i].Y));
                break;
        }
        return segs;
    }

    /// <summary>Centre and radii for Ellipse (drag box) and Circle (centre+radius).</summary>
    public static (double Cx, double Cy, double Rx, double Ry) EllipseParams(Stroke s)
    {
        if (s.Kind == ShapeKind.Circle && s.Points.Count >= 2)
        {
            double r = Radius(s);
            return (s.Points[0].X, s.Points[0].Y, r, r);
        }
        var (minX, minY, maxX, maxY) = Bounds(s);
        return ((minX + maxX) / 2, (minY + maxY) / 2, (maxX - minX) / 2, (maxY - minY) / 2);
    }

    private static double HeadSize(Stroke s)
    {
        double len = s.Points.Count >= 2
            ? Math.Sqrt(Math.Pow(s.Points[1].X - s.Points[0].X, 2) + Math.Pow(s.Points[1].Y - s.Points[0].Y, 2))
            : 0;
        return Math.Clamp(len * 0.16, 7, 30) + s.Width * 1.5;
    }

    /// <summary>Two barbs of an arrowhead at (tipX,tipY), shaft coming from (fromX,fromY).</summary>
    public static List<Seg> ArrowHead(double fromX, double fromY, double tipX, double tipY, double size)
    {
        double angle = Math.Atan2(tipY - fromY, tipX - fromX);
        const double spread = 0.46; // ~26 degrees
        return new List<Seg>
        {
            new(tipX, tipY, tipX - size * Math.Cos(angle - spread), tipY - size * Math.Sin(angle - spread)),
            new(tipX, tipY, tipX - size * Math.Cos(angle + spread), tipY - size * Math.Sin(angle + spread))
        };
    }

    /// <summary>Shift-constrain the drag end point: square/circle box, or 45° line/arrow.</summary>
    public static InkPoint Constrain(ShapeKind kind, InkPoint start, InkPoint end)
    {
        double dx = end.X - start.X, dy = end.Y - start.Y;
        switch (kind)
        {
            case ShapeKind.Line:
            case ShapeKind.Arrow:
            case ShapeKind.DottedLine:
            {
                double len = Math.Sqrt(dx * dx + dy * dy);
                double snapped = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
                return new InkPoint(start.X + len * Math.Cos(snapped), start.Y + len * Math.Sin(snapped), end.P);
            }
            case ShapeKind.Circle:
            case ShapeKind.Polyline:
            case ShapeKind.Curve:
                return end; // circular / free path by construction
            default:
            {
                double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                return new InkPoint(start.X + Math.Sign(dx == 0 ? 1 : dx) * side,
                                    start.Y + Math.Sign(dy == 0 ? 1 : dy) * side, end.P);
            }
        }
    }

    // ----- Selection transforms (pure; used by canvas + undo) -----

    public static List<InkPoint> SnapshotPoints(Stroke s) => s.Points.Select(p => p.Clone()).ToList();

    public static void Translate(Stroke s, double dx, double dy)
    {
        foreach (var p in s.Points) { p.X += dx; p.Y += dy; }
    }

    /// <summary>Scale points about an anchor; returns the applied uniform factor.</summary>
    public static double ScaleAbout(Stroke s, double anchorX, double anchorY, double factor)
    {
        factor = Math.Clamp(factor, 0.05, 20);
        foreach (var p in s.Points)
        {
            p.X = anchorX + (p.X - anchorX) * factor;
            p.Y = anchorY + (p.Y - anchorY) * factor;
        }
        return factor;
    }

    /// <summary>Rotate points about a centre by radians (shape edit).</summary>
    public static void RotateAbout(Stroke s, double cx, double cy, double radians)
    {
        double cos = Math.Cos(radians), sin = Math.Sin(radians);
        foreach (var p in s.Points)
        {
            double dx = p.X - cx, dy = p.Y - cy;
            p.X = cx + dx * cos - dy * sin;
            p.Y = cy + dx * sin + dy * cos;
        }
    }

    /// <summary>Hit test for click-select: near the outline, or inside
    /// a closed shape's bounds (rectangle/ellipse/circle/triangle).</summary>
    public static bool HitTest(Stroke s, double x, double y, double tolerancePt)
    {
        if (DistanceToOutline(s, x, y) <= tolerancePt + s.Width / 2) return true;
        if (s.Kind is ShapeKind.Rectangle or ShapeKind.Square or ShapeKind.Trapezoid
                or ShapeKind.Ellipse or ShapeKind.Circle
                or ShapeKind.Triangle or ShapeKind.RightTriangle
                or ShapeKind.Stamp)
        {
            var b = Bounds(s);
            return x >= b.MinX && x <= b.MaxX && y >= b.MinY && y <= b.MaxY;
        }
        return false;
    }

    /// <summary>True if the stroke's bounds intersect the given page-space rectangle.</summary>
    public static bool IntersectsRect(Stroke s, double minX, double minY, double maxX, double maxY)
    {
        var b = Bounds(s);
        return b.MaxX >= minX && b.MinX <= maxX && b.MaxY >= minY && b.MinY <= maxY;
    }

    /// <summary>Distance from a page point to the nearest outline segment.</summary>
    public static double DistanceToOutline(Stroke s, double x, double y)
    {
        double best = double.MaxValue;
        foreach (var seg in Segments(s))
            best = Math.Min(best, DistanceToSegment(x, y, seg));
        return best;
    }

    /// <summary>Erase/hit fast path: bounds precheck + early exit the
    /// moment a segment is within threshold (audit: erase scanned
    /// every segment of every stroke per move).</summary>
    public static bool NearOutline(Stroke s, double x, double y, double threshold)
    {
        var b = Bounds(s);
        if (x < b.MinX - threshold || x > b.MaxX + threshold ||
            y < b.MinY - threshold || y > b.MaxY + threshold)
            return false;
        foreach (var seg in Segments(s))
            if (DistanceToSegment(x, y, seg) <= threshold) return true;
        return false;
    }

    public static double DistanceToSegment(double px, double py, Seg seg)
    {
        double dx = seg.X2 - seg.X1, dy = seg.Y2 - seg.Y1;
        double lenSq = dx * dx + dy * dy;
        double t = lenSq == 0 ? 0 : Math.Clamp(((px - seg.X1) * dx + (py - seg.Y1) * dy) / lenSq, 0, 1);
        double cx = seg.X1 + t * dx, cy = seg.Y1 + t * dy;
        return Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
    }
}
