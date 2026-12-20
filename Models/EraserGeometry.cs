namespace AhsAnnotate.Models;

/// <summary>
/// Partial eraser (Note-style): only the part of the ink under the
/// eraser goes, the rest stays. A touched stroke is split into the
/// runs that survive outside the eraser circle. Pure logic, no WPF,
/// so the split is unit-testable headlessly.
///
/// Freehand ink keeps its identity (colour/width/pressure per point).
/// Shapes/stamps have no per-point path, so a partially erased shape
/// becomes freehand runs of its outline — visually identical ink,
/// minus the touched part.
/// </summary>
public static class EraserGeometry
{
    /// <summary>One eraser-path sample (page points + radius).</summary>
    public readonly record struct EraseSample(double X, double Y, double Radius);

    /// <summary>
    /// Commit a whole erase drag at once (lift): the drag itself only
    /// shows a mask preview, so no stroke is split and no ink layer
    /// is repainted per move. A spatial grid (128 pt cells) over
    /// stroke bounds picks the few candidates near the path; every
    /// other stroke is returned untouched (same object). Candidates
    /// are cut by circles sampled along the path at ~0.4·radius
    /// spacing, matching the capsule mask the teacher saw.
    /// Returns result (order preserved), originals removed and the
    /// surviving replacement pieces — one undo unit.
    /// </summary>
    public static (List<Stroke> Result, List<Stroke> Originals,
                   List<Stroke> Replacements) ApplyPath(
        IReadOnlyList<Stroke> strokes, IReadOnlyList<EraseSample> path)
    {
        var result = new List<Stroke>(strokes);
        var originals = new List<Stroke>();
        var replacements = new List<Stroke>();
        if (strokes.Count == 0 || path.Count == 0)
            return (result, originals, replacements);

        double maxRadius = 0, minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var s in path)
        {
            maxRadius = Math.Max(maxRadius, s.Radius);
            minX = Math.Min(minX, s.X); maxX = Math.Max(maxX, s.X);
            minY = Math.Min(minY, s.Y); maxY = Math.Max(maxY, s.Y);
        }

        // Spatial grid over stroke bounds.
        const double Cell = 128;
        var bounds = new (double MinX, double MinY, double MaxX, double MaxY)[strokes.Count];
        var grid = new Dictionary<(int, int), List<int>>();
        double maxHalfWidth = 0;
        for (int i = 0; i < strokes.Count; i++)
        {
            bounds[i] = ShapeGeometry.Bounds(strokes[i]);
            maxHalfWidth = Math.Max(maxHalfWidth, strokes[i].Width / 2);
            int x0 = (int)Math.Floor(bounds[i].MinX / Cell);
            int x1 = (int)Math.Floor(bounds[i].MaxX / Cell);
            int y0 = (int)Math.Floor(bounds[i].MinY / Cell);
            int y1 = (int)Math.Floor(bounds[i].MaxY / Cell);
            for (int gx = x0; gx <= x1; gx++)
            for (int gy = y0; gy <= y1; gy++)
            {
                if (!grid.TryGetValue((gx, gy), out var list))
                    grid[(gx, gy)] = list = new List<int>();
                list.Add(i);
            }
        }
        double reach = maxRadius + maxHalfWidth;
        var candidates = new SortedSet<int>();
        int cx0 = (int)Math.Floor((minX - reach) / Cell);
        int cx1 = (int)Math.Floor((maxX + reach) / Cell);
        int cy0 = (int)Math.Floor((minY - reach) / Cell);
        int cy1 = (int)Math.Floor((maxY + reach) / Cell);
        for (int gx = cx0; gx <= cx1; gx++)
        for (int gy = cy0; gy <= cy1; gy++)
            if (grid.TryGetValue((gx, gy), out var list))
                foreach (int i in list) candidates.Add(i);
        if (candidates.Count == 0) return (result, originals, replacements);

        // Circles sampled along the path (capsule coverage).
        var circles = new List<EraseSample>();
        for (int i = 0; i < path.Count; i++)
        {
            if (i == 0) { circles.Add(path[0]); continue; }
            var a = path[i - 1]; var b = path[i];
            double dist = Math.Sqrt((b.X - a.X) * (b.X - a.X) +
                                    (b.Y - a.Y) * (b.Y - a.Y));
            double spacing = Math.Max(2, Math.Min(a.Radius, b.Radius) * 0.4);
            int steps = Math.Max(1, (int)Math.Ceiling(dist / spacing));
            for (int k = 1; k <= steps; k++)
            {
                double t = (double)k / steps;
                circles.Add(new EraseSample(
                    a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t,
                    a.Radius + (b.Radius - a.Radius) * t));
            }
        }

        result.Clear();
        for (int i = 0; i < strokes.Count; i++)
        {
            if (!candidates.Contains(i)) { result.Add(strokes[i]); continue; }
            var pieces = new List<Stroke> { strokes[i] };
            var pieceBounds = new List<(double, double, double, double)>
                { bounds[i] };
            bool changed = false;
            foreach (var c in circles)
            {
                if (pieces.Count == 0) break;
                // Cheap reject: circle far from this stroke entirely.
                if (c.X < bounds[i].MinX - c.Radius - strokes[i].Width / 2 ||
                    c.X > bounds[i].MaxX + c.Radius + strokes[i].Width / 2 ||
                    c.Y < bounds[i].MinY - c.Radius - strokes[i].Width / 2 ||
                    c.Y > bounds[i].MaxY + c.Radius + strokes[i].Width / 2)
                    continue;
                var next = new List<Stroke>();
                var nextBounds = new List<(double, double, double, double)>();
                for (int j = 0; j < pieces.Count; j++)
                {
                    var cut = SplitStroke(pieces[j], c.X, c.Y, c.Radius,
                                          pieceBounds[j]);
                    if (cut == null)
                    {
                        next.Add(pieces[j]); nextBounds.Add(pieceBounds[j]);
                    }
                    else
                    {
                        changed = true;
                        foreach (var piece in cut)
                        {
                            next.Add(piece);
                            nextBounds.Add(ShapeGeometry.Bounds(piece));
                        }
                    }
                }
                pieces = next; pieceBounds = nextBounds;
            }
            if (!changed) { result.Add(strokes[i]); continue; }
            originals.Add(strokes[i]);
            replacements.AddRange(pieces);
            result.AddRange(pieces);
        }
        return (result, originals, replacements);
    }

    /// <summary>
    /// Split one stroke against an eraser circle (page points).
    /// Returns null when the circle does not touch the stroke at all
    /// (caller leaves it alone); otherwise the surviving pieces
    /// (possibly empty = fully erased).
    /// </summary>
    public static List<Stroke>? SplitStroke(
        Stroke stroke, double cx, double cy, double radius) =>
        SplitStroke(stroke, cx, cy, radius, ShapeGeometry.Bounds(stroke));

    /// <summary>Bounds supplied by the caller's erase-session index:
    /// no per-move scan of every point of every stroke.</summary>
    public static List<Stroke>? SplitStroke(
        Stroke stroke, double cx, double cy, double radius,
        (double MinX, double MinY, double MaxX, double MaxY) bounds)
    {
        double reach = radius + stroke.Width / 2;
        if (cx < bounds.MinX - reach || cx > bounds.MaxX + reach ||
            cy < bounds.MinY - reach || cy > bounds.MaxY + reach)
            return null;
        // Outline ink only: a circle inside a closed shape but not
        // touching its outline erases nothing (and must not convert
        // the shape to freehand pieces).
        if (!NearStroke(stroke, cx, cy, reach))
            return null;

        // Path to cut: freehand points, or shape/stamp outline runs.
        var runs = new List<List<InkPoint>>();
        if (stroke.Kind == ShapeKind.Freehand)
        {
            runs.Add(stroke.Points);
        }
        else
        {
            foreach (var seg in ShapeGeometry.Segments(stroke))
                runs.Add(new List<InkPoint>
                {
                    new(seg.X1, seg.Y1), new(seg.X2, seg.Y2)
                });
            runs = JoinRuns(runs);
        }

        var pieces = new List<Stroke>();
        foreach (var run in runs)
            foreach (var piece in CutRun(run, cx, cy, reach))
            {
                var clone = stroke.CloneShell();
                clone.Kind = ShapeKind.Freehand;
                clone.PressureSensitive = stroke.Kind == ShapeKind.Freehand
                    ? stroke.PressureSensitive : false;
                clone.Points = piece;
                pieces.Add(clone);
            }
        return pieces;
    }

    /// <summary>
    /// Split one stroke against the eraser CAPSULE swept from
    /// (ax,ay) to (bx,by) in ONE pass over its points (v0.6.5).
    /// The old real-time path re-ran SplitStroke once per sampled
    /// circle along the segment: every circle rescanned and
    /// re-cloned every surviving point, so a fast rub over a long
    /// stroke cost O(circles x points) allocations per move event
    /// — the remaining board lag. Here each segment is classified
    /// once by its distance to the eraser segment; only segments
    /// near the boundary are subdivided. Returns null when the
    /// capsule does not touch the stroke.
    /// </summary>
    public static List<Stroke>? SplitStrokeCapsule(
        Stroke stroke, double ax, double ay, double bx, double by,
        double radius,
        (double MinX, double MinY, double MaxX, double MaxY) bounds)
    {
        double reach = radius + stroke.Width / 2;
        double reach2 = reach * reach;
        double minX = Math.Min(ax, bx) - reach, maxX = Math.Max(ax, bx) + reach;
        double minY = Math.Min(ay, by) - reach, maxY = Math.Max(ay, by) + reach;
        if (bounds.MaxX < minX || bounds.MinX > maxX ||
            bounds.MaxY < minY || bounds.MinY > maxY)
            return null;

        // Freehand (the common case) cuts its point list directly:
        // no runs-of-runs allocation per candidate per chunk.
        List<List<InkPoint>>? shapeRuns = null;
        if (stroke.Kind != ShapeKind.Freehand)
        {
            shapeRuns = new List<List<InkPoint>>();
            foreach (var seg in ShapeGeometry.Segments(stroke))
                shapeRuns.Add(new List<InkPoint>
                {
                    new(seg.X1, seg.Y1), new(seg.X2, seg.Y2)
                });
            shapeRuns = JoinRuns(shapeRuns);
        }

        // Touch test first (no allocation): outline ink only, so a
        // capsule inside a closed shape erases nothing. Squared
        // distances throughout: no sqrt per segment (v0.6.7).
        bool RunTouches(List<InkPoint> run)
        {
            if (run.Count == 1)
                return DistToSegmentSq(run[0].X, run[0].Y, ax, ay, bx, by)
                    <= reach2;
            for (int i = 1; i < run.Count; i++)
            {
                var p = run[i - 1]; var q = run[i];
                // Cheap bbox reject before the distance: most
                // segments of a long stroke are far away.
                if (Math.Max(p.X, q.X) < minX || Math.Min(p.X, q.X) > maxX ||
                    Math.Max(p.Y, q.Y) < minY || Math.Min(p.Y, q.Y) > maxY)
                    continue;
                if (SegSegDistanceSq(p.X, p.Y, q.X, q.Y, ax, ay, bx, by)
                    <= reach2)
                    return true;
            }
            return false;
        }

        bool touches;
        if (shapeRuns == null) touches = RunTouches(stroke.Points);
        else
        {
            touches = false;
            foreach (var run in shapeRuns)
                if (RunTouches(run)) { touches = true; break; }
        }
        if (!touches) return null;

        var pieces = new List<Stroke>();
        void AddPieces(List<InkPoint> run)
        {
            foreach (var piece in CutRunCapsule(
                         run, ax, ay, bx, by, reach, minX, minY, maxX, maxY))
            {
                var clone = stroke.CloneShell();
                clone.Kind = ShapeKind.Freehand;
                clone.PressureSensitive = stroke.Kind == ShapeKind.Freehand
                    ? stroke.PressureSensitive : false;
                clone.Points = piece;
                pieces.Add(clone);
            }
        }
        if (shapeRuns == null) AddPieces(stroke.Points);
        else foreach (var run in shapeRuns) AddPieces(run);
        return pieces;
    }

    /// <summary>Cut one polyline by the eraser capsule. Segments
    /// wholly outside are emitted as-is; boundary segments are
    /// subdivided to ~reach/4 so the cut edge follows the hand.</summary>
    private static List<List<InkPoint>> CutRunCapsule(
        List<InkPoint> run, double ax, double ay, double bx, double by,
        double reach, double minX, double minY, double maxX, double maxY)
    {
        double reach2 = reach * reach;
        var pieces = new List<List<InkPoint>>();
        if (run.Count == 1)
        {
            if (DistToSegmentSq(run[0].X, run[0].Y, ax, ay, bx, by) > reach2)
                pieces.Add(new List<InkPoint> { run[0].Clone() });
            return pieces;
        }
        List<InkPoint>? current = null;
        for (int i = 1; i < run.Count; i++)
        {
            var a = run[i - 1]; var b = run[i];
            if (Math.Max(a.X, b.X) < minX || Math.Min(a.X, b.X) > maxX ||
                Math.Max(a.Y, b.Y) < minY || Math.Min(a.Y, b.Y) > maxY ||
                SegSegDistanceSq(a.X, a.Y, b.X, b.Y, ax, ay, bx, by) > reach2)
            {
                EmitSpan(a, b, 0, 1);
                continue;
            }
            double segLen = Math.Sqrt((b.X - a.X) * (b.X - a.X) +
                                      (b.Y - a.Y) * (b.Y - a.Y));
            int steps = Math.Clamp(
                (int)Math.Ceiling(segLen / Math.Max(1, reach * 0.25)), 1, 64);
            double spanStart = -1;
            for (int k = 0; k < steps; k++)
            {
                double t0 = (double)k / steps, t1 = (double)(k + 1) / steps;
                double mx = a.X + (b.X - a.X) * (t0 + t1) / 2;
                double my = a.Y + (b.Y - a.Y) * (t0 + t1) / 2;
                bool outside = DistToSegmentSq(mx, my, ax, ay, bx, by) > reach2;
                if (outside && spanStart < 0) spanStart = t0;
                if (!outside && spanStart >= 0)
                {
                    EmitSpan(a, b, spanStart, t0);
                    spanStart = -1;
                    Flush();
                }
            }
            if (spanStart >= 0)
                EmitSpan(a, b, spanStart, 1); // may continue next segment
            else if (DistToSegmentSq(b.X, b.Y, ax, ay, bx, by) <= reach2)
                Flush();
        }
        Flush();
        // Drop single-point fragments (no LINQ in the hot path).
        for (int i = pieces.Count - 1; i >= 0; i--)
            if (pieces[i].Count < 2) pieces.RemoveAt(i);
        return pieces;

        void EmitSpan(InkPoint a, InkPoint b, double from, double to)
        {
            if (to - from < 1e-9) return;
            current ??= new List<InkPoint>(Math.Min(run.Count, 128));
            // Endpoints copy the original point (pieces must not
            // share points with the undo original, which selection
            // transforms mutate in place) — but a span continuing
            // the current piece needs no start copy at all: the
            // previous span already emitted that exact point.
            // v0.6.6 allocated two lerps per segment and discarded
            // one; a long stroke paid ~2 allocations per point.
            if (from <= 0)
            {
                if (current.Count == 0) current.Add(a.Clone());
                else if (Math.Abs(current[^1].X - a.X) > 1e-9 ||
                         Math.Abs(current[^1].Y - a.Y) > 1e-9)
                    current.Add(a.Clone());
            }
            else
            {
                var start = LerpPoint(a, b, from);
                if (current.Count == 0 ||
                    Math.Abs(current[^1].X - start.X) > 1e-9 ||
                    Math.Abs(current[^1].Y - start.Y) > 1e-9)
                    current.Add(start);
            }
            current.Add(to >= 1 ? b.Clone() : LerpPoint(a, b, to));
        }
        void Flush()
        {
            if (current is { Count: >= 1 }) pieces.Add(current);
            current = null;
        }
    }

    private static InkPoint LerpPoint(InkPoint a, InkPoint b, double t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t,
            a.P + (b.P - a.P) * t);

    /// <summary>Distance from point to segment (page points).</summary>
    /// <summary>Squared distance between two segments (0 when they
    /// cross). Endpoint-to-segment minima suffice in 2D.</summary>
    public static double SegSegDistSq(
        double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy)
    {
        double d1 = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
        double d2 = (bx - ax) * (dy - ay) - (by - ay) * (dx - ax);
        double d3 = (dx - cx) * (ay - cy) - (dy - cy) * (ax - cx);
        double d4 = (dx - cx) * (by - cy) - (dy - cy) * (bx - cx);
        if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) &&
            ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)))
            return 0;
        return Math.Min(
            Math.Min(DistToSegmentSq(ax, ay, cx, cy, dx, dy),
                     DistToSegmentSq(bx, by, cx, cy, dx, dy)),
            Math.Min(DistToSegmentSq(cx, cy, ax, ay, bx, by),
                     DistToSegmentSq(dx, dy, ax, ay, bx, by)));
    }

    public static double DistToSegment(
        double px, double py, double ax, double ay, double bx, double by) =>
        Math.Sqrt(DistToSegmentSq(px, py, ax, ay, bx, by));

    /// <summary>Squared distance from point to segment: the hot
    /// eraser loops compare against reach^2 and skip the sqrt.</summary>
    public static double DistToSegmentSq(
        double px, double py, double ax, double ay, double bx, double by)
    {
        double vx = bx - ax, vy = by - ay;
        double len2 = vx * vx + vy * vy;
        double t = len2 < 1e-12 ? 0
            : Math.Clamp(((px - ax) * vx + (py - ay) * vy) / len2, 0, 1);
        double dx = px - (ax + vx * t), dy = py - (ay + vy * t);
        return dx * dx + dy * dy;
    }

    private static double SegSegDistanceSq(
        double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy)
    {
        if (SegmentsCross(ax, ay, bx, by, cx, cy, dx, dy)) return 0;
        return Math.Min(
            Math.Min(DistToSegmentSq(ax, ay, cx, cy, dx, dy),
                     DistToSegmentSq(bx, by, cx, cy, dx, dy)),
            Math.Min(DistToSegmentSq(cx, cy, ax, ay, bx, by),
                     DistToSegmentSq(dx, dy, ax, ay, bx, by)));
    }

    private static bool SegmentsCross(
        double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy)
    {
        double d1 = Cross(cx, cy, dx, dy, ax, ay);
        double d2 = Cross(cx, cy, dx, dy, bx, by);
        double d3 = Cross(ax, ay, bx, by, cx, cy);
        double d4 = Cross(ax, ay, bx, by, dx, dy);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) &&
               ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));

        static double Cross(double ox, double oy, double px, double py,
                            double qx, double qy) =>
            (px - ox) * (qy - oy) - (py - oy) * (qx - ox);
    }

    private static bool NearStroke(Stroke s, double x, double y, double reach)
    {
        if (s.Kind != ShapeKind.Freehand)
            return ShapeGeometry.NearOutline(s, x, y, reach);
        // Direct segment loop: Segments() allocated a list of every
        // point on every eraser move.
        if (s.Points.Count == 1)
        {
            double dx = s.Points[0].X - x, dy = s.Points[0].Y - y;
            return dx * dx + dy * dy <= reach * reach;
        }
        for (int i = 1; i < s.Points.Count; i++)
        {
            var a = s.Points[i - 1]; var b = s.Points[i];
            if (ShapeGeometry.DistanceToSegment(x, y,
                    new ShapeGeometry.Seg(a.X, a.Y, b.X, b.Y)) <= reach)
                return true;
        }
        return false;
    }

    /// <summary>Join outline segments that share endpoints into longer
    /// runs, so a cut shape stays a few clean pieces, not confetti.</summary>
    private static List<List<InkPoint>> JoinRuns(List<List<InkPoint>> segs)
    {
        var runs = new List<List<InkPoint>>();
        foreach (var seg in segs)
        {
            var tail = runs.FirstOrDefault(r =>
                Near(r[^1], seg[0]));
            if (tail != null) tail.Add(seg[1]);
            else runs.Add(new List<InkPoint>(seg));
        }
        return runs;
    }

    private static bool Near(InkPoint a, InkPoint b) =>
        Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01;

    /// <summary>Cut one polyline run by the eraser circle using
    /// exact segment/circle intersections. The old version densified
    /// and cloned the WHOLE stroke on every move (the stutter);
    /// untouched points are now shared, only boundary points are new.</summary>
    private static List<List<InkPoint>> CutRun(
        List<InkPoint> run, double cx, double cy, double reach)
    {
        var pieces = new List<List<InkPoint>>();
        if (run.Count == 1)
        {
            double dx = run[0].X - cx, dy = run[0].Y - cy;
            if (dx * dx + dy * dy > reach * reach)
                pieces.Add(new List<InkPoint> { run[0].Clone() });
            return pieces;
        }
        List<InkPoint>? current = null;
        double r2 = reach * reach;
        for (int i = 1; i < run.Count; i++)
        {
            var a = run[i - 1]; var b = run[i];
            double vx = b.X - a.X, vy = b.Y - a.Y;
            double wx = a.X - cx, wy = a.Y - cy;
            double qa = vx * vx + vy * vy;
            double qb = 2 * (wx * vx + wy * vy);
            double qc = wx * wx + wy * wy - r2;
            // Outside intervals of t in [0,1] for this segment.
            // A segment with NO outside interval must flush the
            // current piece — otherwise the piece bridges straight
            // across the erased gap (found by the path test).
            if (qa < 1e-12)
            {
                if (qc > 0) EmitSpan(a, b, 0, 1); else Flush();
                continue;
            }
            double disc = qb * qb - 4 * qa * qc;
            if (disc <= 0)
            {
                if (qc > 0) EmitSpan(a, b, 0, 1); else Flush();
                continue;
            }
            double sq = Math.Sqrt(disc);
            double lo = (-qb - sq) / (2 * qa);
            double hi = (-qb + sq) / (2 * qa);
            if (hi <= 0 || lo >= 1)
            {
                EmitSpan(a, b, 0, 1); // whole segment outside
                continue;
            }
            bool emitted = false;
            if (lo > 0) { EmitSpan(a, b, 0, Math.Min(1, lo)); emitted = true; }
            if (hi < 1) { EmitSpan(a, b, Math.Max(0, hi), 1); emitted = true; }
            if (!emitted) Flush();
        }
        Flush();
        for (int i = pieces.Count - 1; i >= 0; i--)
            if (pieces[i].Count < 2) pieces.RemoveAt(i);
        return pieces;

        void EmitSpan(InkPoint a, InkPoint b, double from, double to)
        {
            if (to - from < 1e-9)
            {
                // Segment just touches the circle: break the run here
                // only if the touch point is interior.
                if (from > 0 && from < 1) Flush();
                return;
            }
            current ??= new List<InkPoint>(Math.Min(run.Count, 128));
            if (from <= 0)
            {
                if (current.Count == 0 ||
                    Math.Abs(current[^1].X - a.X) > 1e-9 ||
                    Math.Abs(current[^1].Y - a.Y) > 1e-9)
                    current.Add(a.Clone());
            }
            else
            {
                var start = Lerp(a, b, from);
                if (current.Count == 0 ||
                    Math.Abs(current[^1].X - start.X) > 1e-9 ||
                    Math.Abs(current[^1].Y - start.Y) > 1e-9)
                    current.Add(start);
            }
            current.Add(to >= 1 ? b.Clone() : Lerp(a, b, to));
            if (to < 1) Flush();
        }
        void Flush()
        {
            if (current is { Count: >= 1 }) pieces.Add(current);
            current = null;
        }
        static InkPoint Lerp(InkPoint a, InkPoint b, double t) =>
            // Always a fresh point: pieces must not share points with
            // the original stroke kept for undo.
            new InkPoint(
                a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t,
                a.P + (b.P - a.P) * t);
    }
}
