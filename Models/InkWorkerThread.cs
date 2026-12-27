using System.Diagnostics;

namespace AhsAnnotate.Models;

/// <summary>
/// Separate ink worker thread (2026-12-27): heavy committed-ink
/// geometry / smoothing / supersample polish prep moves OFF the UI
/// thread without adding ink latency. The contract, in order:
///
///  1. The UI live segment stays immediate. Nothing in here is on
///     the pointer-to-photon path: the live tip / emitted ribbon
///     keep drawing synchronously on the UI thread exactly as
///     before, so writing feel cannot regress by queueing delay.
///  2. The worker only prepares work whose result is an upgrade
///     of something already visible (committed vector ink ->
///     supersampled bitmap). If the worker is slow, busy or dead,
///     the teacher still sees the exact same vector ink; polish
///     simply lands later or, on failure, via the old idle path.
///  3. Results are applied on the UI thread (the WPF adapter
///     posts at DispatcherPriority.Render) in a small budgeted
///     slice, re-validated against current state, so a stale
///     result (page changed, stroke moved/erased, zoom settled
///     elsewhere) is dropped instead of painted.
///
/// Pure logic, no WPF types: queue/coalesce/budget behaviour is
/// unit-tested headlessly (tools/LogicTests), and the thread
/// wrapper can be pumped manually with a fake clock. The thin
/// WPF adapter is Controls/SupersampledInk + the polish wiring in
/// Controls/PageCanvas.LiveInk.cs.
/// </summary>
public enum InkJobKind
{
    /// <summary>Disposable refinement (e.g. a preview re-render).
    /// Coalesced per key, dropped oldest-first under overflow,
    /// never allowed to evict or delay a final commit.</summary>
    Preview = 0,

    /// <summary>Committed-ink preparation. Never dropped by
    /// overflow or coalescing: under a full queue it evicts the
    /// oldest preview, and if the queue holds only finals it is
    /// accepted past capacity (counted) rather than lost. The
    /// one exception is a stale generation (below): a final for
    /// a superseded page/view state is obsolete by definition —
    /// the newer state is already committed on the UI thread,
    /// and only its polish is discarded.</summary>
    Final = 1,
}

/// <summary>What one enqueue did, so callers can keep their own
/// bookkeeping exact (e.g. only retire a pending-polish entry
/// when the worker really accepted the job).</summary>
public enum InkEnqueueResult
{
    Queued,
    /// <summary>Same key already queued: latest payload won, in
    /// the original queue position (no starvation, no growth).</summary>
    Coalesced,
    /// <summary>A queued preview for the key became the final.</summary>
    UpgradedToFinal,
    /// <summary>Overflow evicted the oldest queued preview to
    /// make room for this job.</summary>
    EvictedOldestPreview,
    /// <summary>Generation older than the queue's current
    /// generation, or than the queued job for the same key.</summary>
    DroppedStaleGeneration,
    /// <summary>A preview arrived while a final for the same key
    /// and generation is queued: the final already covers it.</summary>
    DroppedPreviewAfterFinal,
    /// <summary>Queue full of finals; the incoming preview was
    /// dropped (previews are disposable, finals are not).</summary>
    DroppedPreviewOverflow,
    /// <summary>The worker thread could not start / has faulted:
    /// caller must run its old synchronous path.</summary>
    WorkerUnavailable,
}

/// <summary>One queued unit of ink preparation. Generation is the
/// caller's state stamp (per key and/or global, see queue docs);
/// Seq is the queue-assigned FIFO order.</summary>
public sealed record InkWorkEntry<TKey, TPayload>(
    TKey Key, TPayload Payload, InkJobKind Kind,
    long Generation, long Seq);

/// <summary>Frame budgets for worker + UI-apply slices. Weak
/// profile gets a smaller slice everywhere: fewer queued jobs,
/// shorter worker bursts with longer yields (a 2-4 core board
/// must keep a core for input/render), and at most one polish
/// swap applied per frame.</summary>
public sealed record InkWorkerBudget(
    int QueueCapacity,
    double WorkerSliceMs,
    double UiApplyBudgetMs,
    int MaxApplyPerFrame,
    int WorkerYieldMs);

public static class InkWorkerPolicy
{
    public static InkWorkerBudget For(bool isWeak, bool isMid) =>
        // One-path budget for every PC.
        new InkWorkerBudget(
            QueueCapacity: 48, WorkerSliceMs: 5.0,
            UiApplyBudgetMs: 1.5, MaxApplyPerFrame: 2,
            WorkerYieldMs: 3);

    /// <summary>True when a slice that has already done
    /// <paramref name="done"/> jobs in
    /// <paramref name="elapsedMs"/> must stop. Always allows the
    /// first job (progress even if one job overruns the slice:
    /// a single huge stroke must not deadlock the queue).</summary>
    public static bool SliceExhausted(
        int done, double elapsedMs, double budgetMs,
        int maxJobs = int.MaxValue) =>
        done >= maxJobs
        || (done >= 1 && elapsedMs >= Math.Max(0.1, budgetMs));
}

/// <summary>
/// Bounded, coalescing, generation-aware ink work queue.
/// Thread-safe (enqueue from UI, dequeue from worker).
///
/// Semantics:
///  - One queued entry per key: re-enqueueing a key coalesces
///    (latest payload/generation wins, original FIFO position
///    kept). A final upgrades a queued preview in place; a
///    preview never downgrades a queued final of the same
///    generation; a newer generation replaces either kind (the
///    older payload is stale, not "dropped work").
///  - Capacity bounds previews: overflow evicts the OLDEST
///    preview (freshest refinements survive). A final evicts a
///    preview too, and is accepted past capacity when only
///    finals are queued — a final commit is never dropped by
///    queue pressure (FinalOverflowAccepted counts it).
///  - Generations: BumpGeneration() invalidates everything
///    queued from older generations (page/view epoch change);
///    enqueueing an older generation is refused. Per key, an
///    older generation than the queued entry is refused. The
///    caller still re-validates at apply time: a job dequeued
///    before the bump can finish after it.
///  - Dequeue order: oldest final first, then oldest preview
///    (committed polish before disposable refinement; entries
///    are independent per key, so reordering is safe).
///
/// Capacity is small (24-96), so storage is a plain list with
/// linear scans: no per-enqueue dictionary churn on the UI
/// thread, and the key->generation map is pruned as soon as a
/// key leaves the queue (keys are stroke references; retaining
/// them would leak erased ink).
/// </summary>
public sealed class InkWorkQueue<TKey, TPayload>
    where TKey : notnull
{
    private readonly object _gate = new();
    private readonly List<InkWorkEntry<TKey, TPayload>> _entries = new();
    private readonly Dictionary<TKey, long> _latestGenByKey = new();
    private long _nextSeq = 1;
    private long _currentGeneration;

    public InkWorkQueue(int capacity) =>
        Capacity = Math.Max(1, capacity);

    public int Capacity { get; }

    public long CurrentGeneration
    {
        get { lock (_gate) return _currentGeneration; }
    }

    public int Count { get { lock (_gate) return _entries.Count; } }

    public int PreviewCount
    {
        get
        {
            lock (_gate)
                return _entries.Count(e => e.Kind == InkJobKind.Preview);
        }
    }

    public int FinalCount
    {
        get
        {
            lock (_gate)
                return _entries.Count(e => e.Kind == InkJobKind.Final);
        }
    }

    // Lifetime counters (diagnostics + tests; monotonic).
    public long CoalescedCount { get; private set; }
    public long EvictedPreviewCount { get; private set; }
    public long DroppedPreviewCount { get; private set; }
    public long StaleDroppedCount { get; private set; }
    public long FinalOverflowAcceptedCount { get; private set; }

    /// <summary>Start a new epoch: every queued entry from an
    /// older generation is discarded (counted stale) and older
    /// generations are refused from now on. Returns the new
    /// generation stamp for subsequent enqueues.</summary>
    public long BumpGeneration()
    {
        lock (_gate)
        {
            _currentGeneration++;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Generation >= _currentGeneration)
                    continue;
                ForgetKeyIfGone(_entries[i].Key, exceptIndex: i);
                _entries.RemoveAt(i);
                StaleDroppedCount++;
            }
            return _currentGeneration;
        }
    }

    public InkEnqueueResult Enqueue(
        TKey key, TPayload payload, InkJobKind kind, long generation)
    {
        lock (_gate)
        {
            if (generation < _currentGeneration)
            {
                StaleDroppedCount++;
                return InkEnqueueResult.DroppedStaleGeneration;
            }

            int existing = _entries.FindIndex(
                e => EqualityComparer<TKey>.Default.Equals(e.Key, key));
            if (existing >= 0)
            {
                var old = _entries[existing];
                if (generation < old.Generation)
                {
                    StaleDroppedCount++;
                    return InkEnqueueResult.DroppedStaleGeneration;
                }
                if (old.Kind == InkJobKind.Final
                    && kind == InkJobKind.Preview
                    && generation == old.Generation)
                {
                    DroppedPreviewCount++;
                    return InkEnqueueResult.DroppedPreviewAfterFinal;
                }
                _entries[existing] = old with
                {
                    Payload = payload,
                    Kind = kind,
                    Generation = generation,
                };
                _latestGenByKey[key] = generation;
                CoalescedCount++;
                return old.Kind == InkJobKind.Preview
                    && kind == InkJobKind.Final
                    ? InkEnqueueResult.UpgradedToFinal
                    : InkEnqueueResult.Coalesced;
            }

            bool evicted = false;
            if (_entries.Count >= Capacity)
            {
                int oldestPreview = _entries.FindIndex(
                    e => e.Kind == InkJobKind.Preview);
                if (oldestPreview >= 0)
                {
                    var victim = _entries[oldestPreview];
                    _entries.RemoveAt(oldestPreview);
                    ForgetKeyIfGone(victim.Key, exceptIndex: -1);
                    EvictedPreviewCount++;
                    DroppedPreviewCount++;
                    evicted = true;
                }
                else if (kind == InkJobKind.Preview)
                {
                    DroppedPreviewCount++;
                    return InkEnqueueResult.DroppedPreviewOverflow;
                }
                else
                {
                    // Only finals queued and another final
                    // arrives: never drop a final commit.
                    FinalOverflowAcceptedCount++;
                }
            }

            _entries.Add(new InkWorkEntry<TKey, TPayload>(
                key, payload, kind, generation, _nextSeq++));
            _latestGenByKey[key] = generation;
            return evicted
                ? InkEnqueueResult.EvictedOldestPreview
                : InkEnqueueResult.Queued;
        }
    }

    /// <summary>Next job to run: oldest final, else oldest
    /// preview. Stale entries (older than the current
    /// generation, or superseded per key) are skipped and
    /// counted, never returned.</summary>
    public bool TryDequeue(
        out InkWorkEntry<TKey, TPayload>? entry)
    {
        lock (_gate)
        {
            while (_entries.Count > 0)
            {
                int pick = _entries.FindIndex(
                    e => e.Kind == InkJobKind.Final);
                if (pick < 0) pick = 0;
                var candidate = _entries[pick];
                _entries.RemoveAt(pick);
                bool stale = candidate.Generation < _currentGeneration
                    || (_latestGenByKey.TryGetValue(
                            candidate.Key, out long latest)
                        && candidate.Generation < latest);
                ForgetKeyIfGone(candidate.Key, exceptIndex: -1);
                if (stale)
                {
                    StaleDroppedCount++;
                    continue;
                }
                entry = candidate;
                return true;
            }
            entry = null;
            return false;
        }
    }

    /// <summary>Drop queued work for one key (stroke erased /
    /// page left). Returns how many entries went (0 or 1: one
    /// entry per key by construction).</summary>
    public int Cancel(TKey key)
    {
        lock (_gate)
        {
            int removed = _entries.RemoveAll(
                e => EqualityComparer<TKey>.Default.Equals(e.Key, key));
            if (removed > 0) _latestGenByKey.Remove(key);
            return removed;
        }
    }

    /// <summary>Drop every queued preview, keep finals (e.g. the
    /// hand started writing: refinements yield, commits do not).</summary>
    public int CancelPreviews()
    {
        lock (_gate)
        {
            var keys = _entries
                .Where(e => e.Kind == InkJobKind.Preview)
                .Select(e => e.Key).ToList();
            int removed = _entries.RemoveAll(
                e => e.Kind == InkJobKind.Preview);
            foreach (var key in keys) ForgetKeyIfGone(key, -1);
            DroppedPreviewCount += removed;
            return removed;
        }
    }

    public bool Contains(TKey key, InkJobKind? kind = null)
    {
        lock (_gate)
            return _entries.Any(e =>
                EqualityComparer<TKey>.Default.Equals(e.Key, key)
                && (kind == null || e.Kind == kind.Value));
    }

    // Caller holds _gate and has already removed (or is about to
    // remove, at exceptIndex) one entry for key.
    private void ForgetKeyIfGone(TKey key, int exceptIndex)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (i == exceptIndex) continue;
            if (EqualityComparer<TKey>.Default.Equals(
                    _entries[i].Key, key))
                return;
        }
        _latestGenByKey.Remove(key);
    }
}

/// <summary>
/// Dedicated background thread draining an
/// <see cref="InkWorkQueue{TKey,TPayload}"/> in budgeted slices.
///
///  - BelowNormal priority, background, STA on Windows (WPF
///    DrawingGroup/RenderTargetBitmap preparation is not safe
///    on arbitrary MTA pool threads on every GPU driver; a
///    dedicated STA thread is the documented-safe shape, same
///    reason ExportService.RunOnSta exists).
///  - Started lazily on first enqueue: a session that never
///    polishes never pays for the thread.
///  - Slice budget from the live hardware profile (provider
///    delegate, re-read per slice so a live weak downgrade
///    shrinks bursts immediately); between slices it yields
///    (weak profile longer) so input/render keep a core.
///  - Paused while the hand writes (adapter sets Paused): prep
///    never competes with live ink, finals simply wait.
///  - A throwing job never kills the worker: the failure is
///    delivered as the result's error so the adapter can fall
///    back to the old synchronous path for that stroke. A
///    throwing result callback likewise cannot kill it.
///  - Dispose drops queued previews and abandons queued finals
///    (shutdown only; the committed vector ink is already on
///    screen, only polish is lost).
///
/// Manual mode (startThread: false) runs nothing by itself;
/// PumpSlice() executes one budgeted slice on the caller's
/// thread with the injected clock — the deterministic shape
/// the logic tests use.
/// </summary>
public sealed class InkWorkerThread<TKey, TPayload, TResult>
    : IDisposable
    where TKey : notnull
{
    private readonly Func<InkWorkEntry<TKey, TPayload>, TResult> _execute;
    private readonly Action<InkWorkEntry<TKey, TPayload>, TResult?,
        Exception?> _onResult;
    private readonly Func<InkWorkerBudget> _budget;
    private readonly Func<double> _nowMs;
    private readonly bool _startThread;
    private readonly string _name;
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly object _threadGate = new();
    private Thread? _thread;
    private volatile bool _paused;
    private volatile bool _disposed;
    private volatile bool _faulted;

    public InkWorkerThread(
        Func<InkWorkEntry<TKey, TPayload>, TResult> execute,
        Action<InkWorkEntry<TKey, TPayload>, TResult?, Exception?> onResult,
        Func<InkWorkerBudget> budget,
        Func<double>? nowMs = null,
        bool startThread = true,
        string name = "AnyInk-InkWorker")
    {
        _execute = execute;
        _onResult = onResult;
        _budget = budget;
        _nowMs = nowMs ?? DefaultNowMs;
        _startThread = startThread;
        _name = name;
        Queue = new InkWorkQueue<TKey, TPayload>(
            Math.Max(1, budget().QueueCapacity));
    }

    public InkWorkQueue<TKey, TPayload> Queue { get; }

    public bool IsFaulted => _faulted;
    public long JobsRun { get; private set; }
    public long JobsFailed { get; private set; }
    public long CallbackFailures { get; private set; }

    /// <summary>True while the hand is writing: the worker
    /// finishes its current job, then waits. Enqueues still
    /// coalesce/queue normally.</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (!value) _wake.Set();
        }
    }

    public InkEnqueueResult Enqueue(
        TKey key, TPayload payload, InkJobKind kind, long generation)
    {
        if (_disposed || _faulted)
            return InkEnqueueResult.WorkerUnavailable;
        var result = Queue.Enqueue(key, payload, kind, generation);
        if (result is InkEnqueueResult.DroppedStaleGeneration
            or InkEnqueueResult.DroppedPreviewAfterFinal
            or InkEnqueueResult.DroppedPreviewOverflow)
            return result;
        if (_startThread && !EnsureThread())
        {
            // Do not retain the job (keys are stroke references)
            // in a queue no thread will ever drain.
            Queue.Cancel(key);
            return InkEnqueueResult.WorkerUnavailable;
        }
        _wake.Set();
        return result;
    }

    public long BumpGeneration()
    {
        long gen = Queue.BumpGeneration();
        _wake.Set();
        return gen;
    }

    /// <summary>Run one budgeted slice on the calling thread
    /// (worker loop body; also the manual/test pump). Returns
    /// jobs executed. At least one job runs per slice when work
    /// is queued and not paused, however long it takes.</summary>
    public int PumpSlice()
    {
        if (_disposed || _paused) return 0;
        var budget = _budget();
        double start = _nowMs();
        int done = 0;
        while (!_disposed && !_paused
               && Queue.TryDequeue(out var entry) && entry != null)
        {
            TResult? result = default;
            Exception? error = null;
            try
            {
                result = _execute(entry);
            }
            catch (Exception ex)
            {
                error = ex;
                JobsFailed++;
            }
            JobsRun++;
            done++;
            try
            {
                _onResult(entry, result, error);
            }
            catch
            {
                // A broken result sink must not kill the worker;
                // the committed vector ink is unaffected.
                CallbackFailures++;
            }
            if (InkWorkerPolicy.SliceExhausted(
                    done, _nowMs() - start, budget.WorkerSliceMs))
                break;
        }
        return done;
    }

    private bool EnsureThread()
    {
        lock (_threadGate)
        {
            if (_thread != null) return !_faulted;
            try
            {
                _thread = new Thread(WorkerLoop)
                {
                    Name = _name,
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                };
                // WPF visual/bitmap prep needs STA on Windows;
                // elsewhere (headless tests) the call is
                // unsupported and unnecessary.
                if (OperatingSystem.IsWindows())
                    _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
                return true;
            }
            catch
            {
                _faulted = true;
                _thread = null;
                return false;
            }
        }
    }

    private void WorkerLoop()
    {
        try
        {
            while (!_disposed)
            {
                if (_paused || Queue.Count == 0)
                {
                    _wake.Reset();
                    // Re-check after reset: an enqueue between
                    // the count check and the reset must not be
                    // slept through.
                    if (!_disposed && !_paused && Queue.Count > 0)
                        continue;
                    _wake.Wait(250);
                    continue;
                }
                PumpSlice();
                if (!_disposed && !_paused && Queue.Count > 0)
                {
                    int yieldMs = Math.Max(0, _budget().WorkerYieldMs);
                    if (yieldMs > 0) Thread.Sleep(yieldMs);
                }
            }
        }
        catch
        {
            // Last-resort guard: a dead worker reports faulted so
            // adapters fall back to synchronous polish instead of
            // queueing into the void.
            _faulted = true;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _wake.Set();
        Thread? thread;
        lock (_threadGate) thread = _thread;
        // Background thread: never block shutdown on a long
        // raster; it exits after the current job.
        thread?.Join(2000);
        _wake.Dispose();
    }

    private static double DefaultNowMs() =>
        Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
}
