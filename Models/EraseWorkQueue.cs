namespace AhsAnnotate.Models;

/// <summary>
/// Frame-sliced eraser work queue (v0.6.6, tuned v0.6.7). A
/// fast/strong swipe used to hand ONE huge segment to the cutter
/// in a single frame: every stroke it crossed was split and its
/// visual re-recorded before the next frame could render — the
/// repeated stall the teacher felt, worst on a hard swipe. Now
/// the swipe path is chopped into short chunks queued in order;
/// each rendered frame spends only a small time budget cutting
/// chunks (resumable mid-chunk, candidate by candidate), while
/// the queued remainder is previewed instantly along the full
/// path. Pure logic, no WPF, so chunking/budget behaviour is
/// unit-testable headlessly. Coordinates are the space the ink
/// lives in, captured AT ENQUEUE: page points on the page canvas
/// (converted from screen DIP by the caller when the sample
/// arrives, so a pan/zoom while the queue drains can never move
/// the cut to a different part of the page), overlay DIP on the
/// screen canvas. Chunk length / merge caps are in that same
/// space; the page canvas passes its 56-DIP chunk as page points
/// at the enqueue-time scale so chunking feel is unchanged.
///
/// v0.6.7 audit fixes on top:
///  - chunks carry a sequence number, so the mask preview can
///    tell "nothing changed" and skip an identical rebuild;
///  - enqueue allocates nothing (no intermediate chunk list);
///  - under backlog, consecutive near-straight chunks merge back
///    into one capsule: cutting a long stroke once per merged
///    capsule instead of once per 56-DIP piece removes the
///    O(chunks x stroke-points) re-clone that dominated a fast
///    rub along long ink. Merging never bends the path by more
///    than the caller's deviation tolerance;
///  - the per-frame budget adapts to backlog, hand-up drain and
///    the measured frame interval, and a frame gate stops many
///    move events inside one frame from each spending a whole
///    frame's budget (input starving the render thread).
/// </summary>
public sealed class EraseWorkQueue
{
    /// <summary>One short piece of the erase path. Seq is the
    /// queue-assigned order stamp (0 for chunks built standalone
    /// by <see cref="ChunkSegment"/>).</summary>
    public readonly record struct Chunk(
        double Ax, double Ay, double Bx, double By,
        double Radius, bool Partial, long Seq = 0,
        double MaxMerged = MaxMergedLength,
        double MergeTolerance = MergeDeviationTolerance)
    {
        public double Length
        {
            get
            {
                double dx = Bx - Ax, dy = By - Ay;
                return Math.Sqrt(dx * dx + dy * dy);
            }
        }
    }

    /// <summary>Max chunk length: short enough that one chunk
    /// crosses only a few strokes, so a frame's cut stays small.</summary>
    public const double MaxChunkLength = 56;

    /// <summary>Base per-frame cutting budget. Well under a 16 ms
    /// frame so input/rendering keep flowing while the queue
    /// drains; <see cref="EraseBudgetPolicy"/> adapts it.</summary>
    public const double FrameBudgetMs = 3.5;

    /// <summary>Queue depth above which merging kicks in: below
    /// this the cutter is keeping up and fine chunks keep every
    /// frame slice small.</summary>
    public const int MergeBacklogThreshold = 4;

    /// <summary>Longest merged capsule: ~4 chunks. One cut per
    /// crossed stroke instead of four, still bounded work.</summary>
    public const double MaxMergedLength = MaxChunkLength * 6;

    /// <summary>How far a merged joint may sit off the straight
    /// capsule axis. Sub-DIP: invisible against a 20-DIP eraser,
    /// so the cut still matches the preview the teacher saw.</summary>
    public const double MergeDeviationTolerance = 0.75;

    private readonly Queue<Chunk> _queue = new();
    private long _nextSeq = 1;

    public int Count => _queue.Count;
    public bool IsEmpty => _queue.Count == 0;

    /// <summary>Seq of the oldest queued chunk (0 when empty) and
    /// of the newest ever queued: together with Count they form
    /// the mask-preview signature.</summary>
    public long FirstSeq => _queue.TryPeek(out var c) ? c.Seq : 0;
    public long LastSeq => _nextSeq - 1;

    /// <summary>Queued chunks in order (for the instant preview
    /// along the not-yet-cut part of the path).</summary>
    public IEnumerable<Chunk> Pending => _queue;

    public void Clear() => _queue.Clear();

    /// <summary>Restart chunk sequence numbers (new erase
    /// session: UI staging queue and background worker queue
    /// must assign identical seqs to identical chunking).</summary>
    public void ResetSequence() => _nextSeq = 1;

    /// <summary>Consume one sequence number without a chunk
    /// (clear-all pseudo-chunk keeps UI/worker seqs aligned).</summary>
    public void SkipSequence() => _nextSeq++;

    /// <summary>Chop a path segment into queued chunks. A zero-
    /// length segment (first touch) queues one point chunk so a
    /// tap still erases its disc. Allocates nothing.</summary>
    public void EnqueueSegment(
        double ax, double ay, double bx, double by,
        double radius, bool partial,
        double maxChunkLength = MaxChunkLength,
        double mergeTolerance = MergeDeviationTolerance)
    {
        double dx = bx - ax, dy = by - ay;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        double cap = maxChunkLength > 0 ? maxChunkLength : MaxChunkLength;
        int steps = Math.Max(1, (int)Math.Ceiling(dist / cap));
        // Merged-capsule cap scales with the chunk cap (6 chunks),
        // in the caller's coordinate space.
        double maxMerged = cap * (MaxMergedLength / MaxChunkLength);
        for (int i = 0; i < steps; i++)
        {
            double t0 = (double)i / steps, t1 = (double)(i + 1) / steps;
            _queue.Enqueue(new Chunk(
                ax + dx * t0, ay + dy * t0,
                ax + dx * t1, ay + dy * t1,
                radius, partial, _nextSeq++,
                maxMerged, mergeTolerance));
        }
        if (_queue.Count > CoalesceBacklogThreshold)
            CoalesceBacklog();
    }

    /// <summary>Queue depth where stale intermediate samples
    /// start being coalesced at enqueue (board log queue max
    /// was 54 during fast erase).</summary>
    public const int CoalesceBacklogThreshold = 24;

    /// <summary>Merge consecutive queued chunks into longer
    /// capsules, dropping intermediate joints whose deviation
    /// from the merged axis is at most 2 units (invisible
    /// against an eraser radius). Same partial/radius and
    /// exact continuation required, so a lift/re-touch path
    /// is never merged across. Order and last Seq preserved.</summary>
    public void CoalesceBacklog()
    {
        if (_queue.Count < 2) return;
        var items = _queue.ToArray();
        _queue.Clear();
        Chunk cur = items[0];
        for (int i = 1; i < items.Length; i++)
        {
            var next = items[i];
            double mergedLen = Math.Sqrt(
                (next.Bx - cur.Ax) * (next.Bx - cur.Ax) +
                (next.By - cur.Ay) * (next.By - cur.Ay));
            bool canMerge =
                next.Partial == cur.Partial
                && Math.Abs(next.Radius - cur.Radius) <= 0.01
                && Math.Abs(next.Ax - cur.Bx) <= 0.01
                && Math.Abs(next.Ay - cur.By) <= 0.01
                && mergedLen <= Math.Min(cur.MaxMerged,
                                         next.MaxMerged) * 2
                && EraserGeometry.DistToSegment(
                       cur.Bx, cur.By, cur.Ax, cur.Ay,
                       next.Bx, next.By) <= 2.0;
            if (canMerge)
                cur = cur with
                { Bx = next.Bx, By = next.By, Seq = next.Seq };
            else
            {
                _queue.Enqueue(cur);
                cur = next;
            }
        }
        _queue.Enqueue(cur);
    }

    public bool TryDequeue(out Chunk chunk) => _queue.TryDequeue(out chunk);

    public bool TryPeek(out Chunk chunk) => _queue.TryPeek(out chunk);

    /// <summary>
    /// Dequeue one chunk, merging following chunks into the same
    /// capsule while they continue it near-straightly (same mode,
    /// same radius, joint within
    /// <see cref="MergeDeviationTolerance"/> of the merged axis,
    /// total length within the chunks' merged cap). The
    /// caller enables this only under backlog, where re-cutting
    /// the same long strokes chunk after chunk costs far more
    /// than one longer capsule; the mask preview already hid the
    /// ink, so a slightly larger single cut stays invisible.
    /// The merged chunk keeps the last merged Seq.
    /// </summary>
    public bool TryDequeueMerged(out Chunk chunk)
    {
        if (!_queue.TryDequeue(out chunk)) return false;
        while (_queue.TryPeek(out var next))
        {
            if (next.Partial != chunk.Partial ||
                Math.Abs(next.Radius - chunk.Radius) > 0.01)
                break;
            // Must continue exactly where the merged capsule ends
            // (a lift/re-touch starts a new path, never merged).
            if (Math.Abs(next.Ax - chunk.Bx) > 0.01 ||
                Math.Abs(next.Ay - chunk.By) > 0.01)
                break;
            double mergedLen = Math.Sqrt(
                (next.Bx - chunk.Ax) * (next.Bx - chunk.Ax) +
                (next.By - chunk.Ay) * (next.By - chunk.Ay));
            if (mergedLen > Math.Min(chunk.MaxMerged, next.MaxMerged))
                break;
            // Joint deviation from the straight merged axis.
            if (EraserGeometry.DistToSegment(
                    chunk.Bx, chunk.By, chunk.Ax, chunk.Ay,
                    next.Bx, next.By)
                > Math.Min(chunk.MergeTolerance, next.MergeTolerance))
                break;
            _queue.Dequeue();
            chunk = chunk with { Bx = next.Bx, By = next.By, Seq = next.Seq };
        }
        return true;
    }

    /// <summary>Split a segment into pieces of at most
    /// <see cref="MaxChunkLength"/>, end to end, no gaps.</summary>
    public static List<Chunk> ChunkSegment(
        double ax, double ay, double bx, double by,
        double radius, bool partial,
        double maxChunkLength = MaxChunkLength,
        double mergeTolerance = MergeDeviationTolerance)
    {
        double dx = bx - ax, dy = by - ay;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        double cap = maxChunkLength > 0 ? maxChunkLength : MaxChunkLength;
        int steps = Math.Max(1, (int)Math.Ceiling(dist / cap));
        double maxMerged = cap * (MaxMergedLength / MaxChunkLength);
        var chunks = new List<Chunk>(steps);
        for (int i = 0; i < steps; i++)
        {
            double t0 = (double)i / steps, t1 = (double)(i + 1) / steps;
            chunks.Add(new Chunk(
                ax + dx * t0, ay + dy * t0,
                ax + dx * t1, ay + dy * t1,
                radius, partial, 0, maxMerged, mergeTolerance));
        }
        return chunks;
    }
}

/// <summary>
/// How much cutting one frame may do (v0.6.7). The fixed 4.5 ms
/// of v0.6.6 drained a hard swipe slowly (ink visibly trailing
/// the hand under the mask) yet was over half a frame on a
/// 120 Hz board. Now: a deeper backlog earns a larger slice
/// (catching up matters more than the last bit of smoothness,
/// and the mask already hides the ink), draining after lift
/// earns more again (no new input to protect), and the slice is
/// capped as a fraction of the measured frame interval so a
/// struggling 30 Hz board never gets a budget that compounds
/// its own lateness.
/// </summary>
public static class EraseBudgetPolicy
{
    public static double BudgetMs(
        int queueDepth, bool drainingAfterLift, double frameIntervalMs,
        double budgetScale = 1.0)
    {
        double budget = EraseWorkQueue.FrameBudgetMs;
        if (queueDepth > 48) budget = 5.0;
        else if (queueDepth > 16) budget = 4.5;
        else if (queueDepth > 6) budget = 4.0;
        if (drainingAfterLift) budget += 1.0;
        // Hard slice ceiling ~5 ms: heavy cutting now runs on
        // the background erase engine, so the UI slice is only
        // applying replacements + re-recording dirty visuals +
        // mask refresh. It must never again grow to the 49 ms
        // single-slice stall in the weak-PC diagnostics; the
        // mask preview covers the pending path instantly.
        budget = Math.Min(budget, 5.0);
        double interval = frameIntervalMs > 0 ? frameIntervalMs : 16.7;
        double cap = Math.Clamp(interval * 0.4, 2.5, 5.0);
        // Hardware profile scale (weak PC 0.75): a smaller cutting
        // slice per frame leaves input/render more of a slow frame;
        // the mask preview still hides erased ink instantly. An
        // invalid scale never inflates the budget.
        double scale = double.IsFinite(budgetScale) && budgetScale > 0
            ? Math.Min(budgetScale, 1.0)
            : 1.0;
        return Math.Min(budget, cap) * scale;
    }
}

/// <summary>
/// One cutting budget per rendered frame, shared by every move
/// event inside that frame (v0.6.7). Move events can fire far
/// faster than frames (120-240 Hz touch/stylus): in v0.6.6 each
/// one could spend the full 4.5 ms budget synchronously, so a
/// fast rub saturated the UI thread and the render that would
/// show the erased ink starved — lag the budget was meant to
/// prevent. The gate remembers what this frame window already
/// spent; extra moves only enqueue + preview (cheap), and the
/// frame handler resets the window and drains.
/// Pure logic: caller supplies a millisecond clock.
/// </summary>
public sealed class EraseFrameGate
{
    private double _windowStart = double.NegativeInfinity;
    private double _spentMs;

    /// <summary>Start a fresh frame window (frame handler).</summary>
    public void BeginFrame(double nowMs)
    {
        _windowStart = nowMs;
        _spentMs = 0;
    }

    /// <summary>Cutting time still allowed in this window.
    /// A window older than the frame interval rolls over, so the
    /// first touch after idle cuts instantly.</summary>
    public double Allowance(double nowMs, double budgetMs, double windowMs)
    {
        if (nowMs - _windowStart >= Math.Max(4, windowMs))
            BeginFrame(nowMs);
        return Math.Max(0, budgetMs - _spentMs);
    }

    public void Record(double spentMs) => _spentMs += Math.Max(0, spentMs);
}

/// <summary>
/// Predicted erase tip (v0.6.7): while the queue is backlogged
/// the mask preview extends a little ahead of the hand along
/// its velocity, compensating input-to-photon + drain lag the
/// way ink prediction does — ink vanishes where the hand is
/// about to be, not where it was a frame ago. Preview only:
/// the prediction is never queued or cut, so stopping or
/// reversing simply un-hides that sliver (bounded small).
/// </summary>
public static class ErasePrediction
{
    /// <summary>Below this speed the hand is precise work:
    /// no prediction, exact preview.</summary>
    public const double MinSpeedDipPerSec = 700;

    /// <summary>How far ahead to look: about one frame of lag.</summary>
    public const double HorizonMs = 11;

    /// <summary>Hard cap on the extension, however fast the swipe.</summary>
    public const double MaxExtensionDip = 30;

    /// <summary>Extension endpoint for a hand at (x,y) moving at
    /// (vx,vy) DIP/s; returns (x,y) itself when too slow.</summary>
    public static (double X, double Y) PredictedTip(
        double x, double y, double vx, double vy)
    {
        double speed = Math.Sqrt(vx * vx + vy * vy);
        if (speed < MinSpeedDipPerSec) return (x, y);
        double ext = Math.Min(MaxExtensionDip, speed * HorizonMs / 1000.0);
        return (x + vx / speed * ext, y + vy / speed * ext);
    }
}

/// <summary>
/// Where the instant erase-preview mask is applied (v0.6.8).
/// The analysis the teacher brought: Note 3 likely keeps a
/// raster backing bitmap separate from vector stroke data, so
/// visual erasing is a cheap small-rectangle bitmap edit
/// (dirty region) and the vector cut happens after. AnyInk
/// already splits the work that way (mask preview first,
/// frame-sliced vector cut after), but the mask sat on the
/// WHOLE ink layer: WPF re-rasterised the mask over the full
/// page bounds every frame the queue was backlogged, however
/// small the uncut remainder was — on a weak/software-rendered
/// PC that whole-layer raster is the remaining eraser cost.
///
/// Fix within the current architecture (no bitmap ink, so zoom
/// stays vector-sharp and selection/export are untouched):
/// apply the same mask brush only to the stroke visuals whose
/// bounds intersect the dirty rectangle (the uncut path plus
/// eraser radius), found through the session spatial grid.
/// WPF then rasterises the mask clipped to those visuals'
/// bounds — the dirty region — instead of the page. When a
/// huge swipe dirties most of the layer or touches very many
/// visuals, per-visual masks cost more than one layer mask,
/// so fall back to the whole-layer mask. Pure policy, tested.
/// </summary>
public static class EraseMaskPolicy
{
    /// <summary>Above this many touched visuals, one layer mask
    /// is cheaper than many small ones.</summary>
    public const int MaxMaskedVisuals = 48;

    /// <summary>Above this dirty/layer area fraction the dirty
    /// region is effectively the layer anyway.</summary>
    public const double MaxDirtyFraction = 0.6;

    public static bool UsePerVisualMask(
        int visualCount, double dirtyArea, double layerArea)
    {
        if (visualCount <= 0) return true; // nothing to hide
        if (visualCount > MaxMaskedVisuals) return false;
        if (layerArea <= 0) return false;
        return dirtyArea / layerArea <= MaxDirtyFraction;
    }

    /// <summary>Axis-aligned rectangle overlap (dirty-region
    /// candidate test); touching edges count as overlap.</summary>
    public static bool Intersects(
        double aMinX, double aMinY, double aMaxX, double aMaxY,
        double bMinX, double bMinY, double bMaxX, double bMaxY) =>
        aMinX <= bMaxX && aMaxX >= bMinX &&
        aMinY <= bMaxY && aMaxY >= bMinY;
}
