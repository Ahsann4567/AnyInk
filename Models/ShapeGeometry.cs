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
        if (s.Kind == ShapeKind.Table)
            return TableSegments(s);
        if (s.Kind == ShapeKind.Subject && s.Points.Count >= 4)
        {
            var prims = SubjectShapesLoader.Primitives(s.SubjectShapeId);
            if (prims.Count > 0) return SubjectShapeGeometry.Segments(s, prims);
            // Pack DLL missing: box outline, never blank/invisible.
            var q = s.Points;
            return new List<Seg>
            {
                new(q[0].X, q[0].Y, q[1].X, q[1].Y),
                new(q[1].X, q[1].Y, q[2].X, q[2].Y),
                new(q[2].X, q[2].Y, q[3].X, q[3].Y),
                new(q[3].X, q[3].Y, q[0].X, q[0].Y),
            };
        }
        if (s.Kind is ShapeKind.Text or ShapeKind.Image && s.Points.Count >= 4)
        {
            // Box outline for hit/lasso/erase only; renderers draw
            // the glyphs, never this outline.
            var q = s.Points;
            return new List<Seg>
            {
                new(q[0].X, q[0].Y, q[1].X, q[1].Y),
                new(q[1].X, q[1].Y, q[2].X, q[2].Y),
                new(q[2].X, q[2].Y, q[3].X, q[3].Y),
                new(q[3].X, q[3].Y, q[0].X, q[0].Y),
            };
        }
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
            case ShapeKind.DottedRubberBand:
            {
                // Dotted closed loop: dot segments along each edge.
                int n = s.Points.Count;
                for (int i = 0; i < n; i++)
                {
                    var pa = s.Points[i];
                    var pb = s.Points[(i + 1) % n];
                    if (n < 3 && i == n - 1) break;
                    double len = Math.Sqrt((pb.X-pa.X)*(pb.X-pa.X)
                                         + (pb.Y-pa.Y)*(pb.Y-pa.Y));
                    if (len < 0.01) continue;
                    double ux = (pb.X-pa.X)/len, uy = (pb.Y-pa.Y)/len;
                    double dot = Math.Max(0.6, s.Width * 0.7);
                    double step = Math.Max(4.5, s.Width * 3.0);
                    for (double tt = 0; tt <= len; tt += step)
                    {
                        double t2 = Math.Min(len, tt + dot);
                        segs.Add(new Seg(pa.X+ux*tt, pa.Y+uy*tt,
                                         pa.X+ux*t2, pa.Y+uy*t2));
                    }
                }
                break;
            }
            case ShapeKind.Polygon:
            case ShapeKind.FillRegion:
                for (int i = 1; i < s.Points.Count; i++)
                    segs.Add(new Seg(s.Points[i - 1].X, s.Points[i - 1].Y,
                                     s.Points[i].X, s.Points[i].Y));
                if (s.Points.Count >= 3)
                    segs.Add(new Seg(s.Points[^1].X, s.Points[^1].Y,
                                     s.Points[0].X, s.Points[0].Y));
                break;
            case ShapeKind.Polyline:
            case ShapeKind.Curve:
                for (int i = 1; i < s.Points.Count; i++)
                    segs.Add(new Seg(s.Points[i - 1].X, s.Points[i - 1].Y,
                                     s.Points[i].X, s.Points[i].Y));
                break;
            case ShapeKind.Benzene:
            {
                var v=AxesGridFillModule.BenzeneVertices(s);
                for(int i=0;i<6;i++) segs.Add(new Seg(v[i].X,v[i].Y,v[(i+1)%6].X,v[(i+1)%6].Y));
                double cx=v.Average(p=>p.X),cy=v.Average(p=>p.Y);
                if(s.BenzeneCircle){
                    double r=Math.Sqrt(Math.Pow(v[0].X-cx,2)+Math.Pow(v[0].Y-cy,2))*0.62;
                    for(int i=0;i<36;i++){double t0=i*2*Math.PI/36,t1=(i+1)*2*Math.PI/36;
                        segs.Add(new Seg(cx+r*Math.Cos(t0),cy+r*Math.Sin(t0),cx+r*Math.Cos(t1),cy+r*Math.Sin(t1)));}
                } else {
                    // Alternating inner double bonds, inset toward centre.
                    foreach(int i in new[]{0,2,4}){
                        var va=v[i];var vb=v[(i+1)%6];
                        double ax=va.X+(cx-va.X)*0.22,ay=va.Y+(cy-va.Y)*0.22;
                        double bx=vb.X+(cx-vb.X)*0.22,by=vb.Y+(cy-vb.Y)*0.22;
                        // shorten ends so bonds clear vertices
                        segs.Add(new Seg(ax+(bx-ax)*0.12,ay+(by-ay)*0.12,
                                         ax+(bx-ax)*0.88,ay+(by-ay)*0.88));}
                }
                break;
            }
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
                // Ticks every 36pt + origin cross (X-Y axis shape).
                double tick = Math.Max(4, Math.Min(9, s.Width * 2.2));
                foreach (double t in AxesGridFillModule.AxisTicks(maxX - ox))
                    segs.Add(new Seg(ox + t, oy - tick / 2, ox + t, oy + tick / 2));
                foreach (double t in AxesGridFillModule.AxisTicks(oy - minY))
                    segs.Add(new Seg(ox - tick / 2, oy - t, ox + tick / 2, oy - t));
                segs.Add(new Seg(ox - tick / 2, oy, ox + tick / 2, oy));
                segs.Add(new Seg(ox, oy - tick / 2, ox, oy + tick / 2));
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

    /// <summary>Line fractions for one table axis: the stored
    /// custom positions when valid (right count, finite, strictly
    /// increasing, borders pinned 0/1), else evenly spaced.</summary>
    public static List<double> TableLineFractions(Stroke s, bool rows)
    {
        int count = Math.Clamp(rows ? s.TableRows : s.TableCols, 1, 50);
        var stored = rows ? s.TableRowPositions : s.TableColPositions;
        if (stored is { Count: > 0 } && stored.Count == count + 1 &&
            stored.All(v => double.IsFinite(v) && v >= 0 && v <= 1) &&
            Math.Abs(stored[0]) < 1e-9 && Math.Abs(stored[^1] - 1) < 1e-9 &&
            stored.Zip(stored.Skip(1)).All(p => p.Second > p.First))
            return new List<double>(stored);
        return Enumerable.Range(0, count + 1)
            .Select(i => (double)i / count).ToList();
    }

    /// <summary>Materialises both axes' fractions onto the stroke
    /// (uniform when untouched) so a line drag can move one.</summary>
    public static void EnsureTableLinePositions(Stroke s)
    {
        s.TableRowPositions = TableLineFractions(s, rows: true);
        s.TableColPositions = TableLineFractions(s, rows: false);
    }

    private static (double X, double Y) TablePoint(Stroke s, double u, double v)
    {
        var tl = s.Points[0]; var tr = s.Points[1];
        var br = s.Points[2]; var bl = s.Points[3];
        // Bilinear over the four corners: exact for the
        // parallelogram move/scale/rotate preserve.
        double x = tl.X * (1 - u) * (1 - v) + tr.X * u * (1 - v) +
                   br.X * u * v + bl.X * (1 - u) * v;
        double y = tl.Y * (1 - u) * (1 - v) + tr.Y * u * (1 - v) +
                   br.Y * u * v + bl.Y * (1 - u) * v;
        return (x, y);
    }

    /// <summary>One table line's segment (row line = horizontal
    /// across, index 0..rows; column line = vertical, 0..cols).</summary>
    public static Seg TableLineSegment(Stroke s, bool isRow, int index)
    {
        var fractions = TableLineFractions(s, isRow);
        double t = fractions[Math.Clamp(index, 0, fractions.Count - 1)];
        var a = isRow ? TablePoint(s, 0, t) : TablePoint(s, t, 0);
        var b = isRow ? TablePoint(s, 1, t) : TablePoint(s, t, 1);
        return new Seg(a.X, a.Y, b.X, b.Y);
    }

    /// <summary>Nearest table line within tolerance, or null.
    /// Interior click (cell) hits no line: Pointer/Pen modify
    /// only the line itself. (Shapes instead takes the whole
    /// table via <see cref="TableContains"/>.)</summary>
    public static (bool IsRow, int Index, double Distance)? TableLineHit(
        Stroke s, double x, double y, double tolerancePt)
    {
        if (s.Kind != ShapeKind.Table || s.Points.Count < 4) return null;
        (bool, int, double)? best = null;
        foreach (bool isRow in new[] { true, false })
        {
            int lines = TableLineFractions(s, isRow).Count;
            for (int i = 0; i < lines; i++)
            {
                double d = DistanceToSegment(x, y,
                    TableLineSegment(s, isRow, i));
                if (d <= tolerancePt + s.Width / 2 &&
                    (best == null || d < best.Value.Item3))
                    best = (isRow, i, d);
            }
        }
        return best;
    }

    /// <summary>True when the page point is inside the table box
    /// (cell interior or grid line), solved on the corner
    /// parallelogram so a rotated table contains exactly its own
    /// interior. The Shapes tool uses this to select/move/scale
    /// the whole table from anywhere inside it; Pointer/Pen keep
    /// the line-only rule (<see cref="TableLineHit"/>).</summary>
    public static bool TableContains(Stroke s, double x, double y)
    {
        if (s.Kind != ShapeKind.Table || s.Points.Count < 4)
            return false;
        return TableLocal(s, x, y) is { } local &&
               local.U >= 0 && local.U <= 1 &&
               local.V >= 0 && local.V <= 1;
    }

    /// <summary>Table-local (u across, v down) coordinates of a
    /// page point, solved on the corner parallelogram axes.</summary>
    public static (double U, double V)? TableLocal(Stroke s, double x, double y)
    {
        if (s.Points.Count < 4) return null;
        var tl = s.Points[0];
        double ax = s.Points[1].X - tl.X, ay = s.Points[1].Y - tl.Y;
        double bx = s.Points[3].X - tl.X, by = s.Points[3].Y - tl.Y;
        double det = ax * by - ay * bx;
        if (Math.Abs(det) < 1e-9) return null;
        double dx = x - tl.X, dy = y - tl.Y;
        return ((dx * by - dy * bx) / det, (ax * dy - ay * dx) / det);
    }

    /// <summary>Moves one table line to the pointer's local
    /// fraction. Interior lines slide between their neighbours
    /// (minimum gap kept, order never flips) making room for
    /// annotation; a border line moves that table edge, with the
    /// interior lines staying where they were on the page.</summary>
    public static void MoveTableLine(Stroke s, bool isRow, int index,
                                     double x, double y)
    {
        if (s.Kind != ShapeKind.Table || s.Points.Count < 4) return;
        if (TableLocal(s, x, y) is not { } local) return;
        EnsureTableLinePositions(s);
        var fractions = isRow ? s.TableRowPositions : s.TableColPositions;
        if (index < 0 || index >= fractions.Count) return;
        double target = isRow ? local.V : local.U;
        const double minGap = 0.015;
        if (index > 0 && index < fractions.Count - 1)
        {
            double lo = fractions[index - 1];
            double hi = fractions[index + 1];
            double gap = Math.Min(minGap, Math.Max(0, (hi - lo) / 2));
            fractions[index] = Math.Clamp(target, lo + gap, hi - gap);
            return;
        }
        // Border: shift the two edge corners along the axis by the
        // pointer's fraction delta, then re-derive interior
        // fractions so those lines do not move on the page.
        double delta = target - fractions[index];
        // Keep the box from collapsing/inverting.
        double neighbour = index == 0 ? fractions[1] : fractions[^2];
        delta = index == 0
            ? Math.Min(delta, neighbour - minGap)
            : Math.Max(delta, neighbour + minGap - 1);
        if (Math.Abs(delta) < 1e-12) return;
        var tl = s.Points[0]; var tr = s.Points[1];
        var br = s.Points[2]; var bl = s.Points[3];
        double ax = isRow ? bl.X - tl.X : tr.X - tl.X;
        double ay = isRow ? bl.Y - tl.Y : tr.Y - tl.Y;
        var edge = (isRow, index) switch
        {
            (true, 0) => new[] { tl, tr },
            (true, _) => new[] { bl, br },
            (false, 0) => new[] { tl, bl },
            _ => new[] { tr, br },
        };
        // Absolute interior positions before the edge moves.
        var before = fractions.ToList();
        foreach (var p in edge) { p.X += ax * delta; p.Y += ay * delta; }
        double span = 1 - delta * (index == 0 ? 1 : -1);
        for (int i = 1; i < fractions.Count - 1; i++)
            fractions[i] = index == 0
                ? (before[i] - delta) / span
                : before[i] / span;
        fractions[0] = 0;
        fractions[^1] = 1;
    }

    /// <summary>Table grid lines between the four corners
    /// (TL, TR, BR, BL), so move/resize/rotate transform the
    /// whole grid exactly. Rows/Cols clamped 1..50; custom line
    /// fractions honoured (dragged spacing).</summary>
    public static List<Seg> TableSegments(Stroke s)
    {
        var segs = new List<Seg>();
        if (s.Points.Count < 4) return segs;
        var rowFractions = TableLineFractions(s, rows: true);
        var colFractions = TableLineFractions(s, rows: false);
        for (int r = 0; r < rowFractions.Count; r++)
            segs.Add(TableLineSegment(s, true, r));
        for (int c = 0; c < colFractions.Count; c++)
            segs.Add(TableLineSegment(s, false, c));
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
            case ShapeKind.Polygon:
            case ShapeKind.DottedRubberBand:
            case ShapeKind.FillRegion:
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
    /// a closed shape's bounds (rectangle/ellipse/circle/triangle).
    /// A table's cell interior counts only when
    /// <paramref name="includeTableInterior"/> is set (Shapes tool:
    /// interior/grid press selects and moves the whole table);
    /// by default it selects nothing, so Pointer keeps its
    /// line-only modify and Select keeps lasso/rectangle for the
    /// whole table.</summary>
    public static bool HitTest(Stroke s, double x, double y,
                               double tolerancePt,
                               bool includeTableInterior = false)
    {
        if (includeTableInterior && TableContains(s, x, y))
            return true;
        if (DistanceToOutline(s, x, y) <= tolerancePt + s.Width / 2) return true;
        if (s.Kind is ShapeKind.Polygon or ShapeKind.DottedRubberBand or ShapeKind.FillRegion)
            return PolygonFillModule.Contains(
                PolygonFillModule.Outline(s), x, y);
        if (s.Kind is ShapeKind.Rectangle or ShapeKind.Square or ShapeKind.Trapezoid
                or ShapeKind.Ellipse or ShapeKind.Circle
                or ShapeKind.Triangle or ShapeKind.RightTriangle
                or ShapeKind.Stamp or ShapeKind.Text or ShapeKind.Subject or ShapeKind.Image
                or ShapeKind.Benzene)
        {
            var b = Bounds(s);
            return x >= b.MinX && x <= b.MaxX && y >= b.MinY && y <= b.MaxY;
        }
        return false;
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
