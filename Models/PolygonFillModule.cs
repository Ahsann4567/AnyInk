namespace AhsAnnotate.Models;

/// <summary>
/// Polygon plotting + fill-bucket geometry (video request
/// 2026-12-26: teacher plots quadrilateral A-B-C-D, fills it,
/// then fills the sub-triangle below the x-axis another colour).
/// Pure page-point math, no WPF: weak-PC safe, unit-testable.
///
/// Bucket scope (honest): tap inside a closed vector shape
/// (polygon / rectangle / triangle / trapezoid / ellipse /
/// table box / earlier fill region). The region is then cut by
/// every straight line that FULLY crosses it — x/y axes and
/// line/arrow/dotted/polyline segments whose endpoints lie
/// outside or on the boundary — keeping the side containing
/// the tap (Sutherland–Hodgman half-plane clip per cutter).
/// A segment ending inside the region does not split it, and
/// freehand ink / PDF artwork is not flood-filled: that would
/// need raster flood fill, which is neither vector nor
/// weak-PC safe.
/// </summary>
public static class PolygonFillModule
{
    public readonly record struct Pt(double X, double Y);

    public static double Area(IReadOnlyList<Pt> poly)
    {
        double a = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var p = poly[i]; var q = poly[(i + 1) % poly.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return Math.Abs(a) / 2;
    }

    public static bool Contains(IReadOnlyList<Pt> poly, double x, double y)
    {
        if (poly.Count < 3) return false;
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i]; var b = poly[j];
            if ((a.Y > y) != (b.Y > y) &&
                x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>Closed outline of a fillable stroke, or empty.</summary>
    public static List<Pt> Outline(Stroke s)
    {
        if (s.Kind is ShapeKind.Polygon or ShapeKind.FillRegion)
            return s.Points.Select(p => new Pt(p.X, p.Y)).ToList();
        if (s.Kind is ShapeKind.Ellipse or ShapeKind.Circle)
        {
            var (cx, cy, rx, ry) = ShapeGeometry.EllipseParams(s);
            if (rx <= 0 || ry <= 0) return new();
            var pts = new List<Pt>(96);
            for (int i = 0; i < 96; i++)
            {
                double t = i * 2 * Math.PI / 96;
                pts.Add(new Pt(cx + rx * Math.Cos(t), cy + ry * Math.Sin(t)));
            }
            return pts;
        }
        if (s.Kind is ShapeKind.Rectangle or ShapeKind.Square
            or ShapeKind.Triangle or ShapeKind.RightTriangle
            or ShapeKind.Trapezoid or ShapeKind.Table
            or ShapeKind.Benzene)
        {
            var poly = AxesGridFillModule.FillPolygon(s);
            // FillPolygon repeats the first point at the end for
            // segment-built outlines; drop the duplicate.
            var pts = poly.Select(p => new Pt(p.X, p.Y)).ToList();
            if (pts.Count > 1 &&
                Math.Abs(pts[0].X - pts[^1].X) < 1e-9 &&
                Math.Abs(pts[0].Y - pts[^1].Y) < 1e-9)
                pts.RemoveAt(pts.Count - 1);
            return pts;
        }
        return new();
    }

    private static double Cross(Pt a, Pt b, Pt p) =>
        (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

    /// <summary>Clip polygon to the half-plane of line a-b that
    /// contains tap. Tap on the line: unchanged.</summary>
    public static List<Pt> ClipToTapSide(
        IReadOnlyList<Pt> poly, Pt a, Pt b, Pt tap)
    {
        double side = Cross(a, b, tap);
        if (Math.Abs(side) < 1e-9 || poly.Count < 3)
            return poly.ToList();
        double sign = Math.Sign(side);
        var outPts = new List<Pt>();
        for (int i = 0; i < poly.Count; i++)
        {
            var cur = poly[i];
            var prev = poly[(i + poly.Count - 1) % poly.Count];
            double dc = Cross(a, b, cur) * sign;
            double dp = Cross(a, b, prev) * sign;
            bool curIn = dc >= -1e-9, prevIn = dp >= -1e-9;
            if (curIn != prevIn)
            {
                double t = dp / (dp - dc);
                outPts.Add(new Pt(prev.X + (cur.X - prev.X) * t,
                                  prev.Y + (cur.Y - prev.Y) * t));
            }
            if (curIn) outPts.Add(cur);
        }
        return outPts;
    }

    /// <summary>True when segment a-b fully cuts the polygon:
    /// it crosses the interior and neither endpoint is strictly
    /// inside (endpoint on boundary counts as a full cut, e.g.
    /// a diagonal drawn corner to corner).</summary>
    public static bool FullyCuts(IReadOnlyList<Pt> poly, Pt a, Pt b)
    {
        if (poly.Count < 3) return false;
        bool EndpointInside(Pt p) =>
            Contains(poly, p.X, p.Y) &&
            poly.Zip(poly.Skip(1).Append(poly[0])).All(e =>
                ShapeGeometry.DistanceToSegment(p.X, p.Y,
                    new ShapeGeometry.Seg(e.First.X, e.First.Y,
                                          e.Second.X, e.Second.Y)) > 1.5);
        if (EndpointInside(a) || EndpointInside(b)) return false;
        // Interior crossing: some polygon vertex on each side,
        // and the segment itself passes through the interior
        // (midpoint of the clipped chord inside, or segment
        // crosses two edges).
        double sa = 0, sb = 0;
        foreach (var v in poly)
        {
            double c = Cross(a, b, v);
            if (c > 1e-9) sa = 1; else if (c < -1e-9) sb = 1;
        }
        if (sa == 0 || sb == 0) return false;
        int crossings = 0;
        for (int i = 0; i < poly.Count; i++)
            if (SegmentsCross(a, b, poly[i], poly[(i + 1) % poly.Count]))
                crossings++;
        return crossings >= 2;
    }

    private static bool SegmentsCross(Pt a, Pt b, Pt c, Pt d)
    {
        double d1 = Cross(c, d, a), d2 = Cross(c, d, b);
        double d3 = Cross(a, b, c), d4 = Cross(a, b, d);
        return ((d1 > 0) != (d2 > 0)) && ((d3 > 0) != (d4 > 0)) ||
               Math.Abs(d1) < 1e-9 || Math.Abs(d2) < 1e-9;
    }

    /// <summary>Cutter lines from other strokes: axes (infinite
    /// x/y lines through the origin corner) and straight
    /// segments. The target stroke itself is excluded.</summary>
    public static IEnumerable<(Pt A, Pt B, bool Infinite)> Cutters(
        IEnumerable<Stroke> strokes, Stroke target)
    {
        foreach (var s in strokes)
        {
            if (ReferenceEquals(s, target) || s.Points.Count < 2)
                continue;
            if (s.Kind == ShapeKind.Axes)
            {
                var b = ShapeGeometry.Bounds(s);
                // x-axis: horizontal line at origin y (box bottom);
                // y-axis: vertical line at origin x (box left).
                yield return (new Pt(b.MinX - 10000, b.MaxY),
                              new Pt(b.MaxX + 10000, b.MaxY), true);
                yield return (new Pt(b.MinX, b.MinY - 10000),
                              new Pt(b.MinX, b.MaxY + 10000), true);
            }
            else if (s.Kind is ShapeKind.Line or ShapeKind.Arrow
                     or ShapeKind.DottedLine or ShapeKind.Polyline)
            {
                for (int i = 1; i < s.Points.Count; i++)
                    yield return (new Pt(s.Points[i - 1].X, s.Points[i - 1].Y),
                                  new Pt(s.Points[i].X, s.Points[i].Y),
                                  false);
            }
        }
    }

    /// <summary>Sub-region of target containing tap: the exact
    /// arrangement portion (overlapping closed shapes split it
    /// into portions; only the tapped portion is returned),
    /// falling back to straight-line cuts. Null outside.</summary>
    public static List<Pt>? Subregion(
        Stroke target, IEnumerable<Stroke> all, double tapX, double tapY)
    {
        var list = all as IReadOnlyList<Stroke> ?? all.ToList();
        if (!Contains(Outline(target), tapX, tapY)) return null;
        return Portion(list, tapX, tapY)
            ?? SubregionByLines(target, list, tapX, tapY);
    }

    private static List<Pt>? SubregionByLines(
        Stroke target, IEnumerable<Stroke> all, double tapX, double tapY)
    {
        var poly = Outline(target);
        if (poly.Count < 3 || !Contains(poly, tapX, tapY)) return null;
        var tap = new Pt(tapX, tapY);
        foreach (var (a, b, infinite) in Cutters(all, target))
        {
            if (!infinite && !FullyCuts(poly, a, b)) continue;
            if (infinite && !FullyCuts(poly, a, b)) continue;
            var clipped = ClipToTapSide(poly, a, b, tap);
            if (clipped.Count >= 3 && Area(clipped) > 1)
                poly = clipped;
        }
        return Area(poly) > 1 ? poly : null;
    }

    /// <summary>Smallest closed shape containing the tap (so a
    /// small triangle inside a big quadrilateral wins).</summary>
    public static Stroke? TargetAt(
        IEnumerable<Stroke> strokes, double x, double y)
    {
        Stroke? best = null;
        double bestArea = double.MaxValue;
        foreach (var s in strokes)
        {
            var poly = Outline(s);
            if (poly.Count < 3 || !Contains(poly, x, y)) continue;
            double area = Area(poly);
            if (area < bestArea) { bestArea = area; best = s; }
        }
        return best;
    }

    // ---- Portion-wise fill (2026-12-26: oval + rectangle =
    // three portions; tap colours ONLY that portion) ----
    // Planar arrangement face extraction: every overlapping
    // closed outline (and straight cutter) is split at every
    // intersection into a straight-line graph; directed
    // half-edge traversal yields each face ring. The tapped
    // portion is the smallest positive-area ring containing
    // the tap, with negative rings inside it as holes
    // (bridged into one polygon: winding + even-odd both
    // render the hole, .ink/export pipeline unchanged).
    // Pure page-point math on tap only: weak-PC safe.

    private readonly record struct Seg(Pt A, Pt B);

    private static (double MinX, double MinY, double MaxX, double MaxY)
        BBox(IReadOnlyList<Pt> poly) =>
        (poly.Min(p => p.X), poly.Min(p => p.Y),
         poly.Max(p => p.X), poly.Max(p => p.Y));

    private static bool BBoxHit(
        (double MinX, double MinY, double MaxX, double MaxY) a,
        (double MinX, double MinY, double MaxX, double MaxY) b) =>
        a.MinX <= b.MaxX + 1 && b.MinX <= a.MaxX + 1 &&
        a.MinY <= b.MaxY + 1 && b.MinY <= a.MaxY + 1;

    /// <summary>Exact tapped portion among overlapping closed
    /// shapes, or null when the tap is inside none / the
    /// arrangement degenerates (caller falls back).</summary>
    public static List<Pt>? Portion(
        IEnumerable<Stroke> strokes, double tapX, double tapY)
    {
        var all = strokes as IReadOnlyList<Stroke> ?? strokes.ToList();
        var outlines = new List<(Stroke Stroke, List<Pt> Poly)>();
        foreach (var s in all)
        {
            var poly = Outline(s);
            if (poly.Count >= 3 && Area(poly) > 1)
                outlines.Add((s, poly));
        }
        var containing = outlines
            .Where(o => Contains(o.Poly, tapX, tapY)).ToList();
        if (containing.Count == 0) return null;
        var regionBox = containing
            .Select(o => BBox(o.Poly))
            .Aggregate((a, b) => (Math.Min(a.MinX, b.MinX),
                Math.Min(a.MinY, b.MinY), Math.Max(a.MaxX, b.MaxX),
                Math.Max(a.MaxY, b.MaxY)));
        // Boundary set: real shape outlines overlapping the
        // region. Earlier fill regions are colour, not walls:
        // excluding them lets a re-tap recolour the same
        // portion instead of subdividing by its own edge.
        // A lone fill region (originals deleted) still bounds.
        bool hasReal = containing.Any(
            o => o.Stroke.Kind != ShapeKind.FillRegion);
        var walls = outlines
            .Where(o => BBoxHit(BBox(o.Poly), regionBox) &&
                (o.Stroke.Kind != ShapeKind.FillRegion || !hasReal))
            .Select(o => o.Poly).ToList();
        if (walls.Count == 0) return null;

        var segs = new List<Seg>();
        foreach (var poly in walls)
            for (int i = 0; i < poly.Count; i++)
            {
                var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                if (Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) > 1e-9)
                    segs.Add(new Seg(a, b));
            }
        // Straight cutters (axes / lines) also split portions.
        var anchor = containing[0].Stroke;
        foreach (var (a, b, infinite) in Cutters(all, anchor))
        {
            Pt ca = a, cb = b;
            if (infinite)
            {
                // Clip the axis line to the region box (+margin).
                double m = 10;
                if (Math.Abs(a.Y - b.Y) < 1e-9)
                {
                    if (a.Y < regionBox.MinY - m ||
                        a.Y > regionBox.MaxY + m) continue;
                    ca = new Pt(regionBox.MinX - m, a.Y);
                    cb = new Pt(regionBox.MaxX + m, a.Y);
                }
                else
                {
                    if (a.X < regionBox.MinX - m ||
                        a.X > regionBox.MaxX + m) continue;
                    ca = new Pt(a.X, regionBox.MinY - m);
                    cb = new Pt(a.X, regionBox.MaxY + m);
                }
            }
            var box = (Math.Min(ca.X, cb.X), Math.Min(ca.Y, cb.Y),
                       Math.Max(ca.X, cb.X), Math.Max(ca.Y, cb.Y));
            if (BBoxHit(box, regionBox)) segs.Add(new Seg(ca, cb));
        }
        if (segs.Count == 0 || segs.Count > 4000) return null;
        return FaceAt(segs, tapX, tapY);
    }

    private static double SignedArea(IReadOnlyList<Pt> poly)
    {
        double a = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var p = poly[i]; var q = poly[(i + 1) % poly.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return a / 2;
    }

    /// <summary>Split segments at intersections, traverse
    /// half-edge faces, return the tapped face (holes bridged).</summary>
    private static List<Pt>? FaceAt(
        List<Seg> segs, double tapX, double tapY)
    {
        // Split points per segment (parameters t in [0,1]).
        var cuts = segs.Select(_ => new List<double> { 0, 1 }).ToList();
        for (int i = 0; i < segs.Count; i++)
        for (int j = i + 1; j < segs.Count; j++)
        {
            var s = segs[i]; var t = segs[j];
            if (Math.Max(s.A.X, s.B.X) < Math.Min(t.A.X, t.B.X) - 1e-9 ||
                Math.Max(t.A.X, t.B.X) < Math.Min(s.A.X, s.B.X) - 1e-9 ||
                Math.Max(s.A.Y, s.B.Y) < Math.Min(t.A.Y, t.B.Y) - 1e-9 ||
                Math.Max(t.A.Y, t.B.Y) < Math.Min(s.A.Y, s.B.Y) - 1e-9)
                continue;
            double rx = s.B.X - s.A.X, ry = s.B.Y - s.A.Y;
            double sx = t.B.X - t.A.X, sy = t.B.Y - t.A.Y;
            double denom = rx * sy - ry * sx;
            double qx = t.A.X - s.A.X, qy = t.A.Y - s.A.Y;
            if (Math.Abs(denom) > 1e-12)
            {
                double u = (qx * sy - qy * sx) / denom;
                double v = (qx * ry - qy * rx) / denom;
                if (u is >= -1e-9 and <= 1 + 1e-9 &&
                    v is >= -1e-9 and <= 1 + 1e-9)
                {
                    cuts[i].Add(Math.Clamp(u, 0, 1));
                    cuts[j].Add(Math.Clamp(v, 0, 1));
                }
            }
            else if (Math.Abs(qx * ry - qy * rx) < 1e-9)
            {
                // Collinear: split each at the other's endpoints
                // projected on it (shared-edge portions).
                double rr = rx * rx + ry * ry, ss = sx * sx + sy * sy;
                if (rr > 0)
                    foreach (var p in new[] { t.A, t.B })
                    {
                        double u = ((p.X - s.A.X) * rx +
                                    (p.Y - s.A.Y) * ry) / rr;
                        if (u is > 1e-9 and < 1 - 1e-9) cuts[i].Add(u);
                    }
                if (ss > 0)
                    foreach (var p in new[] { s.A, s.B })
                    {
                        double v = ((p.X - t.A.X) * sx +
                                    (p.Y - t.A.Y) * sy) / ss;
                        if (v is > 1e-9 and < 1 - 1e-9) cuts[j].Add(v);
                    }
            }
        }
        // Nodes (merged by rounded key) + undirected edges.
        var nodes = new List<Pt>();
        var nodeId = new Dictionary<(long, long), int>();
        int Node(Pt p)
        {
            var key = ((long)Math.Round(p.X * 1e6),
                       (long)Math.Round(p.Y * 1e6));
            if (nodeId.TryGetValue(key, out int id)) return id;
            id = nodes.Count;
            nodes.Add(p);
            nodeId[key] = id;
            return id;
        }
        var edges = new HashSet<(int, int)>();
        for (int i = 0; i < segs.Count; i++)
        {
            var ts = cuts[i].Distinct().OrderBy(x => x).ToList();
            for (int k = 1; k < ts.Count; k++)
            {
                if (ts[k] - ts[k - 1] < 1e-9) continue;
                Pt At(double u) => new(
                    segs[i].A.X + (segs[i].B.X - segs[i].A.X) * u,
                    segs[i].A.Y + (segs[i].B.Y - segs[i].A.Y) * u);
                int a = Node(At(ts[k - 1])), b = Node(At(ts[k]));
                if (a != b)
                    edges.Add(a < b ? (a, b) : (b, a));
            }
        }
        if (edges.Count == 0) return null;
        // Outgoing directed edges per node, sorted by angle.
        var outgoing = new Dictionary<int, List<int>>();
        foreach (var (a, b) in edges)
        {
            if (!outgoing.TryGetValue(a, out var la))
                outgoing[a] = la = new();
            if (!outgoing.TryGetValue(b, out var lb))
                outgoing[b] = lb = new();
            la.Add(b); lb.Add(a);
        }
        foreach (var (id, list) in outgoing)
            list.Sort((x, y) => Math.Atan2(
                    nodes[x].Y - nodes[id].Y, nodes[x].X - nodes[id].X)
                .CompareTo(Math.Atan2(
                    nodes[y].Y - nodes[id].Y, nodes[y].X - nodes[id].X)));
        // Half-edge face traversal: at each vertex take the
        // outgoing edge just clockwise from the reverse edge
        // (predecessor in atan2 order, screen coords), which
        // keeps one face consistently on the same side.
        var visited = new HashSet<(int, int)>();
        var faces = new List<List<Pt>>();
        foreach (var (a, b) in edges)
        foreach (var start in new[] { (a, b), (b, a) })
        {
            if (!visited.Add(start)) continue;
            var ring = new List<int> { start.Item1 };
            var cur = start;
            for (int guard = 0; guard <= edges.Count * 2 + 4; guard++)
            {
                visited.Add(cur);
                int from = cur.Item1, at = cur.Item2;
                if (at == start.Item1 && ring.Count >= 3) break;
                ring.Add(at);
                var outs = outgoing[at];
                double rev = Math.Atan2(nodes[from].Y - nodes[at].Y,
                                        nodes[from].X - nodes[at].X);
                int next = outs[^1];
                foreach (int cand in outs)
                {
                    double ang = Math.Atan2(nodes[cand].Y - nodes[at].Y,
                                            nodes[cand].X - nodes[at].X);
                    if (ang < rev - 1e-12) next = cand;
                    else break;
                }
                cur = (at, next);
                if (cur == start) break;
            }
            if (ring.Count >= 3)
            {
                var poly = ring.Select(id => nodes[id]).ToList();
                if (Math.Abs(SignedArea(poly)) > 1) faces.Add(poly);
            }
        }
        // Tapped portion: smallest positive ring containing tap.
        List<Pt>? outer = null;
        double outerArea = double.MaxValue;
        foreach (var face in faces)
        {
            double area = SignedArea(face);
            if (area > 1 && area < outerArea &&
                Contains(face, tapX, tapY))
            {
                outer = face; outerArea = area;
            }
        }
        if (outer == null) return null;
        // Holes: negative rings inside outer, tap outside them,
        // outermost such rings only (islands inside a hole are
        // already excluded by the hole itself).
        var holes = faces
            .Where(f => SignedArea(f) < -1 &&
                        !Contains(f, tapX, tapY) &&
                        f.All(p => Contains(outer, p.X, p.Y) ||
                            OnBoundary(outer, p)))
            .ToList();
        holes = holes.Where(h => !holes.Any(other =>
            !ReferenceEquals(other, h) &&
            h.All(p => Contains(other, p.X, p.Y) ||
                       OnBoundary(other, p)))).ToList();
        var result = new List<Pt>(outer);
        foreach (var hole in holes)
            result = Bridge(result, hole);
        return Area(result) > 1 ? result : null;
    }

    private static bool OnBoundary(IReadOnlyList<Pt> poly, Pt p)
    {
        for (int i = 0; i < poly.Count; i++)
        {
            var a = poly[i]; var b = poly[(i + 1) % poly.Count];
            if (ShapeGeometry.DistanceToSegment(p.X, p.Y,
                    new ShapeGeometry.Seg(a.X, a.Y, b.X, b.Y)) < 0.01)
                return true;
        }
        return false;
    }

    /// <summary>Splice a hole ring into the outer ring with a
    /// zero-width bridge between nearest vertices.</summary>
    private static List<Pt> Bridge(List<Pt> outer, List<Pt> hole)
    {
        int oi = 0, hi = 0;
        double best = double.MaxValue;
        for (int i = 0; i < outer.Count; i++)
        for (int j = 0; j < hole.Count; j++)
        {
            double dx = outer[i].X - hole[j].X;
            double dy = outer[i].Y - hole[j].Y;
            double d = dx * dx + dy * dy;
            if (d < best) { best = d; oi = i; hi = j; }
        }
        var result = new List<Pt>();
        for (int i = 0; i <= oi; i++) result.Add(outer[i]);
        for (int k = 0; k <= hole.Count; k++)
            result.Add(hole[(hi + k) % hole.Count]);
        result.Add(outer[oi]);
        for (int i = oi + 1; i < outer.Count; i++) result.Add(outer[i]);
        return result;
    }
}
