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
                    var cut = SplitStrokeWithBounds(
                        pieces[j], c.X, c.Y, c.Radius, pieceBounds[j]);
                    if (cut == null)
                    {
                        next.Add(pieces[j]); nextBounds.Add(pieceBounds[j]);
                    }
                    else
                    {
                        changed = true;
                        // Bounds were tracked while the pieces were
                        // emitted: no rescan of every surviving
                        // point to re-index them.
                        next.AddRange(cut.Value.Pieces);
                        nextBounds.AddRange(cut.Value.PieceBounds);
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
        (double MinX, double MinY, double MaxX, double MaxY) bounds) =>
        SplitStrokeWithBounds(stroke, cx, cy, radius, bounds)?.Pieces;

    /// <summary>Circle cut that also returns each piece's bounds,
    /// tracked while the piece was emitted, so the caller can
    /// re-index pieces without rescanning every surviving point.</summary>
    public static CapsuleCut? SplitStrokeWithBounds(
        Stroke stroke, double cx, double cy, double radius,
        (double MinX, double MinY, double MaxX, double MaxY) bounds)
    {
        double reach = radius + stroke.Width / 2;
        if (cx < bounds.MinX - reach || cx > bounds.MaxX + reach ||
            cy < bounds.MinY - reach || cy > bounds.MaxY + reach)
            return null;
        // Text annotation: touching it removes it whole (never
        // cut the box into invalid text fragments).
        if (stroke.Kind == ShapeKind.Text)
            return new CapsuleCut(new List<Stroke>(),
                new List<(double, double, double, double)>(),
                new List<StrokeSegmentIndex?>());
        // Outline ink only: a circle inside a closed shape but not
        // touching its outline erases nothing (and must not convert
        // the shape to freehand pieces). Freehand needs no separate
        // gate: its touched-segment range below is the gate.
        if (stroke.Kind != ShapeKind.Freehand &&
            !NearStroke(stroke, cx, cy, reach))
            return null;

        var runs = OutlineRuns(stroke);
        // One classification scan per run finds the touched segment
        // range; the cut then bulk-clones the untouched head/tail
        // and only classifies/subdivides inside the range. The old
        // path scanned the whole stroke for touch, scanned it again
        // to cut, and cloned through per-segment span logic even
        // kilometres from the eraser.
        var ranges = new (int First, int Last)[runs.Count];
        bool touches = false;
        for (int r = 0; r < runs.Count; r++)
        {
            ranges[r] = TouchedRangeCircle(runs[r], cx, cy, reach);
            if (ranges[r].First >= 0) touches = true;
        }
        if (!touches) return null;

        var builder = new PieceBuilder(trackBlocks: false);
        for (int r = 0; r < runs.Count; r++)
            CutRunCircle(builder, runs[r], ranges[r], cx, cy, reach);
        return FinishCut(stroke, builder);
    }

    /// <summary>
    /// Segment-interval index over one long freehand stroke: the
    /// AABB of every block of <see cref="BlockSegments"/> segments.
    /// A capsule cut only classifies segments in blocks whose AABB
    /// overlaps the capsule; far blocks are skipped without touching
    /// their points. Built lazily by the erase session for strokes
    /// that actually become candidates, and handed back for long
    /// surviving pieces (computed while they were emitted), so a
    /// rub along one long stroke never rescans it per chunk.
    /// Valid only while the stroke's points do not move: the erase
    /// session owns it and drops it at finalize; a segment-count
    /// mismatch makes the cutter ignore a stale index.
    /// </summary>
    public sealed class StrokeSegmentIndex
    {
        internal const int BlockSegments = 64;
        /// <summary>Below this many points the plain scan is
        /// already cheaper than maintaining blocks.</summary>
        internal const int MinPoints = 257;

        internal (double MinX, double MinY, double MaxX, double MaxY)[]
            Blocks { get; }
        internal int SegmentCount { get; }
        public int BlockCount => Blocks.Length;

        internal StrokeSegmentIndex(
            (double MinX, double MinY, double MaxX, double MaxY)[] blocks,
            int segmentCount)
        {
            Blocks = blocks;
            SegmentCount = segmentCount;
        }
    }

    /// <summary>Result of a capsule/circle cut: surviving pieces
    /// with their bounds (and segment index for long pieces),
    /// aligned by position, ready to re-index without a rescan.</summary>
    public readonly record struct CapsuleCut(
        List<Stroke> Pieces,
        List<(double MinX, double MinY, double MaxX, double MaxY)>
            PieceBounds,
        List<StrokeSegmentIndex?> PieceIndexes);

    /// <summary>Build the segment index for a long freehand stroke,
    /// or null when the stroke is short or not freehand (plain scan
    /// is fine there). One pass over the points.</summary>
    public static StrokeSegmentIndex? BuildSegmentIndex(Stroke stroke)
    {
        if (stroke.Kind != ShapeKind.Freehand ||
            stroke.Points.Count < StrokeSegmentIndex.MinPoints)
            return null;
        var pts = stroke.Points;
        int segments = pts.Count - 1;
        int blockCount = (segments + StrokeSegmentIndex.BlockSegments - 1)
            / StrokeSegmentIndex.BlockSegments;
        var blocks = new (double, double, double, double)[blockCount];
        for (int b = 0; b < blockCount; b++)
        {
            int i0 = b * StrokeSegmentIndex.BlockSegments + 1;
            int i1 = Math.Min(segments,
                              (b + 1) * StrokeSegmentIndex.BlockSegments);
            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            for (int i = i0 - 1; i <= i1; i++)
            {
                var p = pts[i];
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }
            blocks[b] = (minX, minY, maxX, maxY);
        }
        return new StrokeSegmentIndex(blocks, segments);
    }

    /// <summary>
    /// Split one stroke against the eraser CAPSULE swept from
    /// (ax,ay) to (bx,by). Returns null when the capsule does not
    /// touch the stroke.
    /// </summary>
    public static List<Stroke>? SplitStrokeCapsule(
        Stroke stroke, double ax, double ay, double bx, double by,
        double radius,
        (double MinX, double MinY, double MaxX, double MaxY) bounds) =>
        SplitStrokeCapsuleIndexed(stroke, ax, ay, bx, by, radius,
                                  bounds, null)?.Pieces;

    /// <summary>
    /// Capsule cut, single-pass (audit section 4.1): one scan
    /// classifies segments and records the touched range — with a
    /// <see cref="StrokeSegmentIndex"/> only near blocks are even
    /// scanned — then the untouched head/tail are bulk-cloned in a
    /// tight loop and only the touched range is subdivided. Piece
    /// bounds and long-piece indexes are tracked during emission.
    /// Surviving points are still cloned (never shared with the
    /// undo original, which selection transforms mutate in place);
    /// what is gone is the second full scan, the per-segment span
    /// logic far from the cut, and the re-index rescan.
    /// </summary>
    public static CapsuleCut? SplitStrokeCapsuleIndexed(
        Stroke stroke, double ax, double ay, double bx, double by,
        double radius,
        (double MinX, double MinY, double MaxX, double MaxY) bounds,
        StrokeSegmentIndex? index)
    {
        double reach = radius + stroke.Width / 2;
        double minX = Math.Min(ax, bx) - reach, maxX = Math.Max(ax, bx) + reach;
        double minY = Math.Min(ay, by) - reach, maxY = Math.Max(ay, by) + reach;
        if (bounds.MaxX < minX || bounds.MinX > maxX ||
            bounds.MaxY < minY || bounds.MinY > maxY)
            return null;
        if (stroke.Kind == ShapeKind.Text)
            return new CapsuleCut(new List<Stroke>(),
                new List<(double, double, double, double)>(),
                new List<StrokeSegmentIndex?>());

        bool freehand = stroke.Kind == ShapeKind.Freehand;
        var runs = OutlineRuns(stroke);
        var ranges = new (int First, int Last)[runs.Count];
        bool touches = false;
        for (int r = 0; r < runs.Count; r++)
        {
            ranges[r] = TouchedRangeCapsule(
                runs[r], ax, ay, bx, by, reach, minX, minY, maxX, maxY,
                freehand ? index : null);
            if (ranges[r].First >= 0) touches = true;
        }
        // Outline ink only: a capsule inside a closed shape (or
        // missing the outline) erases nothing, and no point was
        // cloned speculatively to learn that.
        if (!touches) return null;

        var builder = new PieceBuilder(
            trackBlocks: freehand &&
                stroke.Points.Count >= StrokeSegmentIndex.MinPoints);
        for (int r = 0; r < runs.Count; r++)
            CutRunCapsule(builder, runs[r], ranges[r],
                          ax, ay, bx, by, reach, minX, minY, maxX, maxY);
        return FinishCut(stroke, builder);
    }

    /// <summary>Path to cut: freehand points directly (no
    /// runs-of-runs allocation per candidate), or shape/stamp
    /// outline runs joined at shared endpoints.</summary>
    private static List<List<InkPoint>> OutlineRuns(Stroke stroke)
    {
        if (stroke.Kind == ShapeKind.Freehand)
            return new List<List<InkPoint>> { stroke.Points };
        var runs = new List<List<InkPoint>>();
        foreach (var seg in ShapeGeometry.Segments(stroke))
            runs.Add(new List<InkPoint>
            {
                new(seg.X1, seg.Y1), new(seg.X2, seg.Y2)
            });
        return JoinRuns(runs);
    }

    private static CapsuleCut FinishCut(Stroke stroke, PieceBuilder builder)
    {
        builder.Finish();
        var pieces = new List<Stroke>(builder.Pieces.Count);
        foreach (var piece in builder.Pieces)
        {
            var clone = stroke.CloneShell();
            clone.Kind = ShapeKind.Freehand;
            clone.PressureSensitive = stroke.Kind == ShapeKind.Freehand
                ? stroke.PressureSensitive : false;
            clone.Text = null; // cut pieces are plain ink
            clone.Points = piece;
            pieces.Add(clone);
        }
        return new CapsuleCut(pieces, builder.BoundsList, builder.Indexes);
    }

    /// <summary>First/last segment index (segment i joins points
    /// i-1 and i) whose distance to the capsule is within reach;
    /// (-1,-1) when the run is untouched. With an index, blocks
    /// whose AABB misses the capsule bbox are skipped whole: a
    /// touched segment's AABB must overlap that bbox, so its block
    /// AABB does too.</summary>
    private static (int First, int Last) TouchedRangeCapsule(
        List<InkPoint> run, double ax, double ay, double bx, double by,
        double reach, double minX, double minY, double maxX, double maxY,
        StrokeSegmentIndex? index)
    {
        double reach2 = reach * reach;
        if (run.Count == 1)
            return DistToSegmentSq(run[0].X, run[0].Y, ax, ay, bx, by)
                <= reach2 ? (0, 0) : (-1, -1);
        int first = -1, last = -1;
        void Scan(int i0, int i1)
        {
            for (int i = i0; i <= i1; i++)
            {
                var p = run[i - 1]; var q = run[i];
                if (Math.Max(p.X, q.X) < minX || Math.Min(p.X, q.X) > maxX ||
                    Math.Max(p.Y, q.Y) < minY || Math.Min(p.Y, q.Y) > maxY)
                    continue;
                if (SegSegDistanceSq(p.X, p.Y, q.X, q.Y, ax, ay, bx, by)
                    <= reach2)
                {
                    if (first < 0) first = i;
                    last = i;
                }
            }
        }
        if (index != null && index.SegmentCount == run.Count - 1)
        {
            for (int b = 0; b < index.Blocks.Length; b++)
            {
                var blk = index.Blocks[b];
                if (blk.MaxX < minX || blk.MinX > maxX ||
                    blk.MaxY < minY || blk.MinY > maxY)
                    continue;
                int i0 = b * StrokeSegmentIndex.BlockSegments + 1;
                int i1 = Math.Min(run.Count - 1,
                                  (b + 1) * StrokeSegmentIndex.BlockSegments);
                Scan(i0, i1);
            }
        }
        else Scan(1, run.Count - 1);
        return (first, last);
    }

    /// <summary>Circle twin of <see cref="TouchedRangeCapsule"/>.</summary>
    private static (int First, int Last) TouchedRangeCircle(
        List<InkPoint> run, double cx, double cy, double reach)
    {
        double reach2 = reach * reach;
        if (run.Count == 1)
        {
            double dx = run[0].X - cx, dy = run[0].Y - cy;
            return dx * dx + dy * dy <= reach2 ? (0, 0) : (-1, -1);
        }
        int first = -1, last = -1;
        for (int i = 1; i < run.Count; i++)
        {
            var p = run[i - 1]; var q = run[i];
            if (Math.Max(p.X, q.X) < cx - reach ||
                Math.Min(p.X, q.X) > cx + reach ||
                Math.Max(p.Y, q.Y) < cy - reach ||
                Math.Min(p.Y, q.Y) > cy + reach)
                continue;
            if (DistToSegmentSq(cx, cy, p.X, p.Y, q.X, q.Y) <= reach2)
            {
                if (first < 0) first = i;
                last = i;
            }
        }
        return (first, last);
    }

    /// <summary>
    /// Accumulates surviving pieces while a cut emits points:
    /// bounds per piece and, for long freehand pieces, the segment
    /// block index — both tracked incrementally so re-indexing a
    /// piece never rescans it. Points added here are always fresh
    /// clones/lerps, never shared with the undo original.
    /// </summary>
    private sealed class PieceBuilder
    {
        private readonly bool _trackBlocks;
        public List<List<InkPoint>> Pieces { get; } = new();
        public List<(double MinX, double MinY, double MaxX, double MaxY)>
            BoundsList { get; } = new();
        public List<StrokeSegmentIndex?> Indexes { get; } = new();

        private List<InkPoint>? _current;
        private int _capacityHint;
        private double _minX, _minY, _maxX, _maxY;
        private List<(double, double, double, double)>? _blocks;
        private (double MinX, double MinY, double MaxX, double MaxY) _block;
        private int _blockSegments;

        public PieceBuilder(bool trackBlocks) => _trackBlocks = trackBlocks;

        public bool HasCurrent => _current is { Count: > 0 };
        public InkPoint? Last => HasCurrent ? _current![^1] : null;

        public void Add(InkPoint p)
        {
            if (_current == null)
            {
                _current = new List<InkPoint>(
                    Math.Max(128, _capacityHint));
                _minX = _maxX = p.X;
                _minY = _maxY = p.Y;
                _blocks = _trackBlocks
                    ? new List<(double, double, double, double)>()
                    : null;
                _blockSegments = 0;
            }
            else
            {
                if (p.X < _minX) _minX = p.X;
                if (p.X > _maxX) _maxX = p.X;
                if (p.Y < _minY) _minY = p.Y;
                if (p.Y > _maxY) _maxY = p.Y;
                if (_blocks != null)
                {
                    var prev = _current[^1];
                    if (_blockSegments == StrokeSegmentIndex.BlockSegments)
                    {
                        _blocks.Add(_block);
                        _blockSegments = 0;
                    }
                    if (_blockSegments == 0)
                        _block = (Math.Min(prev.X, p.X),
                                  Math.Min(prev.Y, p.Y),
                                  Math.Max(prev.X, p.X),
                                  Math.Max(prev.Y, p.Y));
                    else
                    {
                        if (p.X < _block.MinX) _block.MinX = p.X;
                        if (p.X > _block.MaxX) _block.MaxX = p.X;
                        if (p.Y < _block.MinY) _block.MinY = p.Y;
                        if (p.Y > _block.MaxY) _block.MaxY = p.Y;
                    }
                    _blockSegments++;
                }
            }
            _current.Add(p);
        }

        /// <summary>Bulk-clone run[from..to] (inclusive) into the
        /// current piece: the untouched head/tail of a long stroke
        /// in one tight loop, no per-segment span logic.</summary>
        public void AddCloneRange(List<InkPoint> run, int from, int to)
        {
            if (to < from) return;
            _capacityHint = (_current?.Count ?? 0) + (to - from + 1);
            _current?.EnsureCapacity(_capacityHint);
            for (int i = from; i <= to; i++) Add(run[i].Clone());
        }

        public void Flush()
        {
            if (_current is not { Count: >= 1 }) { _current = null; return; }
            Pieces.Add(_current);
            BoundsList.Add((_minX, _minY, _maxX, _maxY));
            Indexes.Add(_blocks != null &&
                        _current.Count >= StrokeSegmentIndex.MinPoints
                ? new StrokeSegmentIndex(
                    FinishBlocks(), _current.Count - 1)
                : null);
            _current = null;
            _blocks = null;
        }

        private (double, double, double, double)[] FinishBlocks()
        {
            if (_blockSegments > 0) _blocks!.Add(_block);
            return _blocks!.ToArray();
        }

        /// <summary>Flush, then drop single-point fragments (with
        /// their bounds/index, keeping the lists aligned).</summary>
        public void Finish()
        {
            Flush();
            for (int i = Pieces.Count - 1; i >= 0; i--)
                if (Pieces[i].Count < 2)
                {
                    Pieces.RemoveAt(i);
                    BoundsList.RemoveAt(i);
                    Indexes.RemoveAt(i);
                }
        }
    }

    /// <summary>Cut one polyline by the eraser capsule. Segments
    /// outside the touched range are bulk-cloned; inside it,
    /// wholly-outside segments are emitted as-is and boundary
    /// segments subdivided to ~reach/4 so the cut edge follows
    /// the hand. Output points are identical to the old
    /// scan-twice cutter.</summary>
    private static void CutRunCapsule(
        PieceBuilder builder, List<InkPoint> run, (int First, int Last) range,
        double ax, double ay, double bx, double by,
        double reach, double minX, double minY, double maxX, double maxY)
    {
        double reach2 = reach * reach;
        if (run.Count == 1)
        {
            if (range.First < 0) builder.Add(run[0].Clone());
            builder.Flush();
            return;
        }
        if (range.First < 0)
        {
            builder.AddCloneRange(run, 0, run.Count - 1);
            builder.Flush();
            return;
        }
        // Head: segments before the first touched one are wholly
        // outside, covering points 0..First-1. First == 1 has no
        // head: point 0 may itself be inside the capsule, and the
        // boundary segment below decides whether it survives.
        if (range.First > 1)
            builder.AddCloneRange(run, 0, range.First - 1);
        for (int i = range.First; i <= range.Last; i++)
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
                    builder.Flush();
                }
            }
            if (spanStart >= 0)
                EmitSpan(a, b, spanStart, 1); // may continue next segment
            else if (DistToSegmentSq(b.X, b.Y, ax, ay, bx, by) <= reach2)
                builder.Flush();
        }
        // Tail: segments after the last touched one are wholly
        // outside. The last touched segment must end outside the
        // capsule (an inside end point would touch the next
        // segment too), so the open piece ends exactly at
        // run[Last] and the tail simply continues it. The fallback
        // keeps the old per-segment path if that ever fails.
        if (range.Last < run.Count - 1)
        {
            if (builder.Last is { } tail &&
                Math.Abs(tail.X - run[range.Last].X) <= 1e-9 &&
                Math.Abs(tail.Y - run[range.Last].Y) <= 1e-9)
                builder.AddCloneRange(run, range.Last + 1, run.Count - 1);
            else
                for (int i = range.Last + 1; i < run.Count; i++)
                    EmitSpan(run[i - 1], run[i], 0, 1);
        }
        builder.Flush();

        void EmitSpan(InkPoint a, InkPoint b, double from, double to)
        {
            if (to - from < 1e-9) return;
            // Endpoints copy the original point (pieces must not
            // share points with the undo original, which selection
            // transforms mutate in place) — but a span continuing
            // the current piece needs no start copy at all: the
            // previous span already emitted that exact point.
            if (from <= 0)
            {
                if (!builder.HasCurrent) builder.Add(a.Clone());
                else if (Math.Abs(builder.Last!.X - a.X) > 1e-9 ||
                         Math.Abs(builder.Last!.Y - a.Y) > 1e-9)
                    builder.Add(a.Clone());
            }
            else
            {
                var start = LerpPoint(a, b, from);
                if (!builder.HasCurrent ||
                    Math.Abs(builder.Last!.X - start.X) > 1e-9 ||
                    Math.Abs(builder.Last!.Y - start.Y) > 1e-9)
                    builder.Add(start);
            }
            builder.Add(to >= 1 ? b.Clone() : LerpPoint(a, b, to));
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
    /// exact segment/circle intersections inside the touched
    /// range; untouched head/tail bulk-cloned. Same output as the
    /// old whole-run cutter.</summary>
    private static void CutRunCircle(
        PieceBuilder builder, List<InkPoint> run, (int First, int Last) range,
        double cx, double cy, double reach)
    {
        double r2 = reach * reach;
        if (run.Count == 1)
        {
            if (range.First < 0) builder.Add(run[0].Clone());
            builder.Flush();
            return;
        }
        if (range.First < 0)
        {
            builder.AddCloneRange(run, 0, run.Count - 1);
            builder.Flush();
            return;
        }
        if (range.First > 1)
            builder.AddCloneRange(run, 0, range.First - 1);
        for (int i = range.First; i <= range.Last; i++)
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
                if (qc > 0) EmitSpan(a, b, 0, 1); else builder.Flush();
                continue;
            }
            double disc = qb * qb - 4 * qa * qc;
            if (disc <= 0)
            {
                if (qc > 0) EmitSpan(a, b, 0, 1); else builder.Flush();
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
            if (!emitted) builder.Flush();
        }
        // Tail wholly outside, continuing the open piece at
        // run[Last] (same argument as the capsule cutter; fallback
        // is the old per-segment path).
        if (range.Last < run.Count - 1)
        {
            if (builder.Last is { } tail &&
                Math.Abs(tail.X - run[range.Last].X) <= 1e-9 &&
                Math.Abs(tail.Y - run[range.Last].Y) <= 1e-9)
                builder.AddCloneRange(run, range.Last + 1, run.Count - 1);
            else
                for (int i = range.Last + 1; i < run.Count; i++)
                    EmitSpan(run[i - 1], run[i], 0, 1);
        }
        builder.Flush();

        void EmitSpan(InkPoint a, InkPoint b, double from, double to)
        {
            if (to - from < 1e-9)
            {
                // Segment just touches the circle: break the run here
                // only if the touch point is interior.
                if (from > 0 && from < 1) builder.Flush();
                return;
            }
            if (from <= 0)
            {
                if (!builder.HasCurrent ||
                    Math.Abs(builder.Last!.X - a.X) > 1e-9 ||
                    Math.Abs(builder.Last!.Y - a.Y) > 1e-9)
                    builder.Add(a.Clone());
            }
            else
            {
                var start = LerpPoint(a, b, from);
                if (!builder.HasCurrent ||
                    Math.Abs(builder.Last!.X - start.X) > 1e-9 ||
                    Math.Abs(builder.Last!.Y - start.Y) > 1e-9)
                    builder.Add(start);
            }
            builder.Add(to >= 1 ? b.Clone() : LerpPoint(a, b, to));
            if (to < 1) builder.Flush();
        }
    }
}
