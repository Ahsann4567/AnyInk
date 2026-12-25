namespace AhsAnnotate.Models;

/// <summary>
/// One erase session's cutting state, pure Models (no WPF):
/// snapshot, alive set, pieces map, spatial grid, segment
/// indexes. This is the heavy work — candidate search, capsule
/// cuts that clone surviving points, re-indexing pieces — and
/// it now runs on a background thread (PageCanvas owns the
/// visuals/mask/undo events and only applies the replacements
/// this engine returns, in budgeted frame slices).
///
/// Why: diagnostics (weak PC, 97 strokes) showed eraser
/// queueMax=1 with a 49 ms max slice — the queue never
/// backlogged, so every sample cut synchronously inside the
/// input handler: one indivisible chunk (clone a long stroke's
/// survivors + re-record its visual + rebuild the mask) was
/// the stall, and the frame budget could not split it.
/// Cutting here, sequentially in chunk order, preserves the
/// exact cut semantics (pieces feed later chunks, palm rub
/// radius/path unchanged); the UI mask previews the pending
/// path instantly while cuts catch up.
///
/// Threading: one engine is used by ONE background worker at
/// a time (jobs are sequential). Stroke points of snapshot
/// strokes must not be mutated while the session runs — the
/// same rule the UI-thread session already relied on.
/// </summary>
public sealed class EraseSessionEngine
{
    /// <summary>One stroke replaced by its surviving pieces
    /// (empty = removed), in cut order.</summary>
    public readonly record struct Replacement(
        Stroke Old, List<Stroke> Pieces);

    private const double Cell = 96;

    private readonly List<Stroke> _snapshot;
    private readonly HashSet<Stroke> _alive = new();
    private readonly Dictionary<Stroke, List<Stroke>> _pieces = new();
    private readonly Dictionary<Stroke,
        (double MinX, double MinY, double MaxX, double MaxY)> _bounds
        = new();
    private readonly Dictionary<(int, int), List<Stroke>> _grid = new();
    private readonly Dictionary<Stroke,
        EraserGeometry.StrokeSegmentIndex?> _indexes = new();
    private readonly Dictionary<Stroke, int> _seen = new();
    private readonly List<Stroke> _candidates = new();
    private int _stamp;
    private double _maxHalfWidth;

    public IReadOnlyList<Stroke> Snapshot => _snapshot;
    public int AliveCount => _alive.Count;
    public bool IsAlive(Stroke st) => _alive.Contains(st);
    public bool HasPieces(Stroke st) => _pieces.ContainsKey(st);

    /// <summary>Bounds of every snapshot stroke (for the UI
    /// mask's dirty-region visual targeting), computed here on
    /// the background thread instead of at first touch.</summary>
    public IReadOnlyDictionary<Stroke,
        (double MinX, double MinY, double MaxX, double MaxY)>
        SnapshotBounds { get; }

    public EraseSessionEngine(IReadOnlyList<Stroke> snapshot)
    {
        _snapshot = snapshot.ToList();
        var bounds = new Dictionary<Stroke,
            (double, double, double, double)>();
        foreach (var st in _snapshot)
        {
            _alive.Add(st);
            IndexStroke(st);
            bounds[st] = _bounds[st];
        }
        SnapshotBounds = bounds;
    }

    /// <summary>New ink written while the queue drains: adopt
    /// it (never erased by chunks queued before it — jobs are
    /// sequential — and never dropped by the final rebuild).</summary>
    public void Adopt(Stroke st)
    {
        if (_alive.Contains(st) || _pieces.ContainsKey(st)) return;
        _snapshot.Add(st);
        _alive.Add(st);
        IndexStroke(st);
    }

    private void IndexStroke(
        Stroke st,
        (double MinX, double MinY, double MaxX, double MaxY)?
            knownBounds = null)
    {
        var b = knownBounds ?? ShapeGeometry.Bounds(st);
        _bounds[st] = b;
        _maxHalfWidth = Math.Max(_maxHalfWidth, st.Width / 2);
        int x0 = (int)Math.Floor(b.MinX / Cell);
        int x1 = (int)Math.Floor(b.MaxX / Cell);
        int y0 = (int)Math.Floor(b.MinY / Cell);
        int y1 = (int)Math.Floor(b.MaxY / Cell);
        for (int gx = x0; gx <= x1; gx++)
        for (int gy = y0; gy <= y1; gy++)
        {
            if (!_grid.TryGetValue((gx, gy), out var list))
                _grid[(gx, gy)] = list = new List<Stroke>();
            list.Add(st);
        }
    }

    private EraserGeometry.StrokeSegmentIndex? IndexFor(Stroke st)
    {
        if (!_indexes.TryGetValue(st, out var index))
            _indexes[st] = index =
                EraserGeometry.BuildSegmentIndex(st);
        return index;
    }

    private List<Stroke> Candidates(
        double minX, double minY, double maxX, double maxY)
    {
        _candidates.Clear();
        int stamp = ++_stamp;
        int x0 = (int)Math.Floor(minX / Cell);
        int x1 = (int)Math.Floor(maxX / Cell);
        int y0 = (int)Math.Floor(minY / Cell);
        int y1 = (int)Math.Floor(maxY / Cell);
        for (int gx = x0; gx <= x1; gx++)
        for (int gy = y0; gy <= y1; gy++)
            if (_grid.TryGetValue((gx, gy), out var list))
                foreach (var st in list)
                {
                    if (!_alive.Contains(st)) continue;
                    if (_seen.TryGetValue(st, out int seen) &&
                        seen == stamp) continue;
                    _seen[st] = stamp;
                    _candidates.Add(st);
                }
        return _candidates;
    }

    private Replacement? Replace(
        Stroke old, List<Stroke> pieces,
        List<(double MinX, double MinY, double MaxX, double MaxY)>?
            pieceBounds = null,
        List<EraserGeometry.StrokeSegmentIndex?>? pieceIndexes = null)
    {
        if (!_alive.Remove(old)) return null;
        _pieces[old] = pieces;
        _indexes.Remove(old);
        for (int i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            _alive.Add(piece);
            IndexStroke(piece,
                pieceBounds != null && i < pieceBounds.Count
                    ? pieceBounds[i] : null);
            if (pieceIndexes != null && i < pieceIndexes.Count &&
                pieceIndexes[i] != null)
                _indexes[piece] = pieceIndexes[i];
        }
        return new Replacement(old, pieces);
    }

    /// <summary>Cut one queued chunk (page coords, radius
    /// included — exactly as enqueued). Returns the
    /// replacements in candidate order; empty when the chunk
    /// touched nothing.</summary>
    public List<Replacement> CutChunk(EraseWorkQueue.Chunk chunk)
    {
        var result = new List<Replacement>();
        double reach = chunk.Radius + _maxHalfWidth + 1;
        // Candidate list is the reused buffer; cutting replaces
        // strokes but never refills it mid-chunk (pieces are
        // indexed for LATER chunks, not re-cut by this one —
        // same as the UI session).
        var candidates = Candidates(
            Math.Min(chunk.Ax, chunk.Bx) - reach,
            Math.Min(chunk.Ay, chunk.By) - reach,
            Math.Max(chunk.Ax, chunk.Bx) + reach,
            Math.Max(chunk.Ay, chunk.By) + reach);
        foreach (var st in candidates)
        {
            if (!_alive.Contains(st)) continue;
            if (!_bounds.TryGetValue(st, out var bounds)) continue;
            if (chunk.Partial)
            {
                var cut = EraserGeometry.SplitStrokeCapsuleIndexed(
                    st, chunk.Ax, chunk.Ay, chunk.Bx, chunk.By,
                    chunk.Radius, bounds, IndexFor(st));
                if (cut == null) continue;
                if (Replace(st, cut.Value.Pieces,
                            cut.Value.PieceBounds,
                            cut.Value.PieceIndexes) is { } r)
                    result.Add(r);
            }
            else
            {
                double r = chunk.Radius + st.Width / 2;
                if (chunk.Bx < bounds.MinX - r &&
                    chunk.Ax < bounds.MinX - r ||
                    chunk.Bx > bounds.MaxX + r &&
                    chunk.Ax > bounds.MaxX + r ||
                    chunk.By < bounds.MinY - r &&
                    chunk.Ay < bounds.MinY - r ||
                    chunk.By > bounds.MaxY + r &&
                    chunk.Ay > bounds.MaxY + r)
                    continue;
                if (!NearStrokeCapsule(st, chunk.Ax, chunk.Ay,
                                       chunk.Bx, chunk.By, r,
                                       IndexFor(st)))
                    continue;
                if (Replace(st, new List<Stroke>()) is { } rep)
                    result.Add(rep);
            }
        }
        return result;
    }

    /// <summary>Clear-all: every alive stroke removed.</summary>
    public List<Replacement> ClearAll()
    {
        var result = new List<Replacement>();
        foreach (var st in _alive.ToList())
            if (Replace(st, new List<Stroke>()) is { } r)
                result.Add(r);
        return result;
    }

    /// <summary>Final stroke list (snapshot order, pieces
    /// expanded in place) plus the undo bookkeeping: originals
    /// that were removed/replaced and the new pieces.</summary>
    public (List<Stroke> Final, List<Stroke> Originals,
            List<Stroke> Replacements) ExpandFinal()
    {
        var final = new List<Stroke>(_snapshot.Count);
        foreach (var st in _snapshot) Expand(st, final);
        var snapshotSet = new HashSet<Stroke>(_snapshot);
        var originals = new List<Stroke>();
        foreach (var st in _snapshot)
            if (!_alive.Contains(st)) originals.Add(st);
        var replacements = new List<Stroke>();
        foreach (var st in final)
            if (!snapshotSet.Contains(st)) replacements.Add(st);
        return (final, originals, replacements);
    }

    private void Expand(Stroke st, List<Stroke> output)
    {
        if (_alive.Contains(st)) { output.Add(st); return; }
        if (_pieces.TryGetValue(st, out var pieces))
            foreach (var piece in pieces) Expand(piece, output);
    }

    /// <summary>Whole-stroke touch test (moved verbatim from
    /// PageCanvas so the cut semantics do not change).</summary>
    internal static bool NearStrokeCapsule(
        Stroke st, double ax, double ay, double bx, double by,
        double r, EraserGeometry.StrokeSegmentIndex? index = null)
    {
        double r2 = r * r;
        if (st.Kind == ShapeKind.Text)
        {
            var b = ShapeGeometry.Bounds(st);
            return bx >= b.MinX - r && ax <= b.MaxX + r &&
                   by >= b.MinY - r && ay <= b.MaxY + r ||
                   ax >= b.MinX - r && bx <= b.MaxX + r &&
                   ay >= b.MinY - r && by <= b.MaxY + r;
        }
        if (st.Kind != ShapeKind.Freehand)
        {
            foreach (var seg in ShapeGeometry.Segments(st))
                if (EraserGeometry.SegSegDistSq(
                        seg.X1, seg.Y1, seg.X2, seg.Y2,
                        ax, ay, bx, by) <= r2)
                    return true;
            return false;
        }
        var pts = st.Points;
        if (pts.Count == 1)
            return EraserGeometry.DistToSegmentSq(
                pts[0].X, pts[0].Y, ax, ay, bx, by) <= r2;
        double minX = Math.Min(ax, bx) - r, maxX = Math.Max(ax, bx) + r;
        double minY = Math.Min(ay, by) - r, maxY = Math.Max(ay, by) + r;
        bool Near(int i)
        {
            var p = pts[i - 1]; var q = pts[i];
            if (Math.Max(p.X, q.X) < minX || Math.Min(p.X, q.X) > maxX ||
                Math.Max(p.Y, q.Y) < minY || Math.Min(p.Y, q.Y) > maxY)
                return false;
            return EraserGeometry.SegSegDistSq(
                p.X, p.Y, q.X, q.Y, ax, ay, bx, by) <= r2;
        }
        if (index != null && index.SegmentCount == pts.Count - 1)
        {
            for (int blk = 0; blk < index.Blocks.Length; blk++)
            {
                var bb = index.Blocks[blk];
                if (bb.MaxX < minX || bb.MinX > maxX ||
                    bb.MaxY < minY || bb.MinY > maxY)
                    continue;
                int i0 = blk *
                    EraserGeometry.StrokeSegmentIndex.BlockSegments + 1;
                int i1 = Math.Min(pts.Count - 1, (blk + 1) *
                    EraserGeometry.StrokeSegmentIndex.BlockSegments);
                for (int i = i0; i <= i1; i++)
                    if (Near(i)) return true;
            }
            return false;
        }
        for (int i = 1; i < pts.Count; i++)
            if (Near(i)) return true;
        return false;
    }
}
