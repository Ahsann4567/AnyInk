namespace AhsAnnotate.Models;

/// <summary>
/// Memory/CPU measurement + low-memory handling policy
/// (item 5, 2026-12-27; the reported Note method in AnyInk's
/// own code): measure and log memory/CPU periodically, and
/// when real memory pressure arrives shed regenerable caches
/// in a fixed order — never ink, never autosave, never the
/// current page. Quality is never raised or lowered (item 1:
/// one path on every PC); the response keys on actual
/// pressure (GC memory-load vs the runtime's own high-load
/// threshold, committed heap vs total available), never on a
/// PC tier/profile, so a strong PC under pressure sheds
/// exactly like a weak board, and an idle weak board sheds
/// nothing.
///
/// Pure logic, no WPF/IO/process reads: LogicTests drive it
/// with simulated samples (real OOM cannot be forced safely).
/// The Foundation IMemoryPressureService samples the process
/// and owns the tracker; MainWindow applies shed plans to its
/// cache dictionaries via the item-4 CacheCleanup planner.
/// </summary>
public static class MemoryPressureLogic
{
    public enum PressureLevel
    {
        None,
        /// <summary>Shed preview cache (cheapest to rebuild).</summary>
        Elevated,
        /// <summary>+ thumbnail cache beyond current ±2.</summary>
        High,
        /// <summary>+ page neighbours beyond the current page
        /// (current page + annotations stay pinned) and the
        /// converted-PPTX disk cache.</summary>
        Critical,
    }

    /// <summary>One periodic resource sample. Byte fields are
    /// -1 when unavailable; CpuPercent/FrameP95Ms are -1 when
    /// unknown (first sample, or ink-active background sample
    /// without a cache snapshot: CacheBytes -1 then).</summary>
    public readonly record struct ResourceSample(
        long WorkingSetBytes, long PrivateBytes,
        long GcHeapBytes, long GcCommittedBytes,
        long GcFragmentedBytes, long TotalAvailableBytes,
        long MemoryLoadBytes, long HighLoadThresholdBytes,
        double CpuPercent, long CacheBytes, double FrameP95Ms,
        int Gen2Collections);

    /// <summary>Sample period: 45 s at Background priority is
    /// invisible next to writing and still catches a lesson-
    /// long memory climb in the log.</summary>
    public const int SampleIntervalMs = 45_000;

    /// <summary>First sample delay: startup/first paint never
    /// pay for measurement.</summary>
    public const int FirstSampleDelayMs = 30_000;

    /// <summary>While ink is active the sample (and any shed /
    /// warning it would trigger) defers and coalesces, retried
    /// after this delay — writing is never blocked.</summary>
    public const int DeferredRetryMs = 5_000;

    /// <summary>Cap on ink-active deferrals: after ~60 s of
    /// continuous writing one background-only sample (process/
    /// GC/CPU, no cache snapshot, no eviction) still runs so
    /// pressure is detected; shed/warning stay queued for the
    /// hand to lift.</summary>
    public const int MaxInkDeferrals = 12;

    /// <summary>Still under pressure after shedding: re-shed
    /// (caches may have refilled) at most this often.</summary>
    public static readonly TimeSpan RepeatShedInterval =
        TimeSpan.FromMinutes(5);

    /// <summary>Consecutive lower samples before the level
    /// falls (hysteresis: one lucky sample never flaps the
    /// episode, the warning, or recovery).</summary>
    public const int DowngradeSamples = 2;

    // Thresholds: identical constants on every PC (item 1).
    // Load ratio = system memory load / runtime high-load
    // threshold; committed ratio = GC committed / total
    // available to the GC. Either signal can raise the level.
    public const double ElevatedLoadRatio = 0.80;
    public const double HighLoadRatio = 0.90;
    public const double CriticalLoadRatio = 0.97;
    public const double ElevatedCommittedRatio = 0.70;
    public const double HighCommittedRatio = 0.85;
    public const double CriticalCommittedRatio = 0.95;

    public static double LoadRatio(ResourceSample s) =>
        s.MemoryLoadBytes > 0 && s.HighLoadThresholdBytes > 0
            ? (double)s.MemoryLoadBytes / s.HighLoadThresholdBytes
            : -1;

    public static double CommittedRatio(ResourceSample s) =>
        s.GcCommittedBytes > 0 && s.TotalAvailableBytes > 0
            ? (double)s.GcCommittedBytes / s.TotalAvailableBytes
            : -1;

    /// <summary>Classify one sample. No usable signal (all
    /// reads failed) is None: never shed on missing data.</summary>
    /// <summary>AnyInk's own footprint counts as large at
    /// 1 GiB working set/private or 512 MiB GC committed
    /// (audit fix): the modal warning is only for pressure
    /// AnyInk itself is materially contributing to. System
    /// pressure caused by other apps sheds AnyInk caches
    /// silently — interrupting a lesson with a modal about
    /// someone else's memory is worse than useless.</summary>
    public const long OwnLargeWorkingSetBytes =
        1024L * 1024 * 1024;
    public const long OwnLargePrivateBytes =
        1024L * 1024 * 1024;
    public const long OwnLargeGcCommittedBytes =
        512L * 1024 * 1024;

    public static bool OwnMemoryLarge(ResourceSample s) =>
        s.WorkingSetBytes >= OwnLargeWorkingSetBytes
        || s.PrivateBytes >= OwnLargePrivateBytes
        || s.GcCommittedBytes >= OwnLargeGcCommittedBytes;

    public static PressureLevel Classify(ResourceSample s)
    {
        double load = LoadRatio(s);
        double committed = CommittedRatio(s);
        if (load >= CriticalLoadRatio
            || committed >= CriticalCommittedRatio)
            return PressureLevel.Critical;
        if (load >= HighLoadRatio
            || committed >= HighCommittedRatio)
            return PressureLevel.High;
        if (load >= ElevatedLoadRatio
            || committed >= ElevatedCommittedRatio)
            return PressureLevel.Elevated;
        return PressureLevel.None;
    }

    /// <summary>Process CPU % of total machine capacity
    /// between two reads; -1 when it cannot be computed
    /// (first sample, clock went backwards, no cores).</summary>
    public static double CpuPercent(
        double prevCpuMs, double prevWallMs,
        double cpuMs, double wallMs, int logicalCores)
    {
        double wall = wallMs - prevWallMs;
        double cpu = cpuMs - prevCpuMs;
        if (prevWallMs < 0 || wall <= 0 || cpu < 0
            || logicalCores <= 0
            || !double.IsFinite(cpu) || !double.IsFinite(wall))
            return -1;
        return Math.Clamp(
            cpu / wall / logicalCores * 100.0, 0, 100);
    }

    /// <summary>Cache kinds shed at a level, in shed order:
    /// preview, thumbnail, page neighbours beyond pinned,
    /// PPTX disk cache. Ink/autosave/current page are never
    /// cache entries, so they can never appear here.</summary>
    public static IReadOnlyList<CacheCleanupLogic.CacheKind>
        ShedOrder(PressureLevel level) => level switch
        {
            PressureLevel.Elevated => new[]
                { CacheCleanupLogic.CacheKind.Preview },
            PressureLevel.High => new[]
            {
                CacheCleanupLogic.CacheKind.Preview,
                CacheCleanupLogic.CacheKind.Thumbnail,
            },
            PressureLevel.Critical => new[]
            {
                CacheCleanupLogic.CacheKind.Preview,
                CacheCleanupLogic.CacheKind.Thumbnail,
                CacheCleanupLogic.CacheKind.Page,
                CacheCleanupLogic.CacheKind.DiskPptx,
            },
            _ => Array.Empty<CacheCleanupLogic.CacheKind>(),
        };

    /// <summary>
    /// Shed plan for one mixed cache snapshot, reusing the
    /// item-4 planner: per kind in shed order, budget shrinks
    /// to exactly the pinned remainder, so every unpinned
    /// entry is planned (farthest-from-current first) and
    /// pinned entries — current page, its protected
    /// neighbours at non-critical levels, young PPTX .tmp —
    /// are never planned. Disk entries are planned here too;
    /// the service applies them to files.
    /// </summary>
    public static IReadOnlyList<CacheCleanupLogic.CacheEntry>
        PlanShed(IReadOnlyList<CacheCleanupLogic.CacheEntry> entries,
                 PressureLevel level, DateTime nowUtc)
    {
        var plan = new List<CacheCleanupLogic.CacheEntry>();
        foreach (var kind in ShedOrder(level))
        {
            var mine = entries.Where(e => e.Kind == kind).ToList();
            if (mine.Count == 0) continue;
            var pinned = mine.Where(e => e.Pinned).ToList();
            var budget = new CacheCleanupLogic.CacheBudget(
                MaxBytes: Math.Max(1,
                    pinned.Sum(e => Math.Max(0, e.Bytes))),
                MaxCount: Math.Max(1, pinned.Count),
                MaxAge: TimeSpan.Zero,
                ProtectedRadius: 0);
            // MaxCount floor of 1 with zero pinned would keep
            // one entry; planner count/byte loop needs a real
            // zero target, so plan zero-pinned kinds directly
            // in planner order (farthest, oldest, largest).
            if (pinned.Count == 0)
            {
                plan.AddRange(mine
                    .OrderByDescending(e => e.DistanceFromCurrent)
                    .ThenBy(e => e.LastAccessUtc)
                    .ThenByDescending(e => e.Bytes)
                    .ThenBy(e => e.Id, StringComparer.Ordinal));
                continue;
            }
            plan.AddRange(CacheCleanupLogic.PlanEvictions(
                mine, kind, budget, nowUtc));
        }
        return plan;
    }

    /// <summary>What one observation asks the caller to do.</summary>
    public readonly record struct PressureDecision(
        PressureLevel Level, bool ShouldShed,
        bool ShowWarning, bool WarningDeferred,
        bool Recovered, bool EpisodeStarted);

    /// <summary>
    /// Episode state machine (simulated-pressure tested):
    /// level rises at once, falls only after
    /// <see cref="DowngradeSamples"/> consecutive lower
    /// samples; shed on entering/escalating and again every
    /// <see cref="RepeatShedInterval"/> while pressure holds;
    /// warning once per episode at High+, deferred while ink
    /// is active and shown on the first idle observation that
    /// is still High+ (cancelled if pressure fully clears
    /// first — recovery is logged instead); recovery reported
    /// once when the level returns to None.
    /// </summary>
    public sealed class PressureTracker
    {
        private int _lowerStreak;
        private PressureLevel _lastShedLevel;
        private DateTime _lastShedUtc = DateTime.MinValue;
        private bool _warned;
        private bool _warningPending;

        public PressureLevel Level { get; private set; }
        public bool WarningPending => _warningPending;
        public long Episodes { get; private set; }
        public long Sheds { get; private set; }
        public long WarningsShown { get; private set; }
        public long Recoveries { get; private set; }

        public PressureDecision Observe(
            PressureLevel sampled, bool inkActive, DateTime nowUtc,
            bool ownMemoryLarge = true)
        {
            bool episodeStarted = false;
            bool recovered = false;

            if (sampled > Level)
            {
                if (Level == PressureLevel.None)
                {
                    episodeStarted = true;
                    Episodes++;
                    _warned = false;
                    _warningPending = false;
                }
                Level = sampled;
                _lowerStreak = 0;
            }
            else if (sampled < Level)
            {
                if (++_lowerStreak >= DowngradeSamples)
                {
                    Level = sampled;
                    _lowerStreak = 0;
                    if (Level < _lastShedLevel)
                        _lastShedLevel = Level;
                    if (Level == PressureLevel.None)
                    {
                        recovered = true;
                        Recoveries++;
                        _warned = false;
                        _warningPending = false;
                        _lastShedLevel = PressureLevel.None;
                    }
                }
            }
            else _lowerStreak = 0;

            bool shouldShed = Level != PressureLevel.None
                && (Level > _lastShedLevel
                    || nowUtc - _lastShedUtc >= RepeatShedInterval);
            if (shouldShed)
            {
                _lastShedLevel = Level;
                _lastShedUtc = nowUtc;
                Sheds++;
            }

            bool showWarning = false;
            // Modal only when AnyInk's own footprint is
            // large; otherwise shed silently (see
            // OwnMemoryLarge). _warned stays unset so a later
            // sample where AnyInk really is large can warn.
            if (Level >= PressureLevel.High && !_warned
                && ownMemoryLarge)
            {
                if (inkActive) _warningPending = true;
                else
                {
                    showWarning = true;
                    _warned = true;
                    _warningPending = false;
                    WarningsShown++;
                }
            }
            else if (Level < PressureLevel.High)
                _warningPending = false;

            return new PressureDecision(
                Level, shouldShed, showWarning,
                _warningPending, recovered, episodeStarted);
        }

        /// <summary>An allocation actually failed: treat as
        /// Critical now (shed everything sheddable), warning
        /// still deferred while writing. Ink/autosave are the
        /// caller's to protect first — shed, then save.</summary>
        public PressureDecision NoteAllocationFailure(
            bool inkActive, DateTime nowUtc)
        {
            var decision = Observe(
                PressureLevel.Critical, inkActive, nowUtc);
            // Even if a Critical shed just ran, a real failure
            // sheds again: caches may have refilled since.
            if (!decision.ShouldShed)
            {
                _lastShedLevel = PressureLevel.Critical;
                _lastShedUtc = nowUtc;
                Sheds++;
                decision = decision with { ShouldShed = true };
            }
            return decision;
        }

        /// <summary>Warning was due but ink started before it
        /// could show: re-pend it for the next idle sample
        /// instead of losing it or interrupting the stroke.</summary>
        public void DeferWarning()
        {
            if (_warned && Level >= PressureLevel.High)
            {
                _warned = false;
                _warningPending = true;
                if (WarningsShown > 0) WarningsShown--;
            }
        }
    }

    private static string MiB(long bytes) =>
        bytes < 0 ? "?" : $"{bytes / (1024.0 * 1024):0}MiB";

    /// <summary>One throttled diagnostics line per sample:
    /// working set/private, GC heap/committed, load ratios,
    /// CPU%, cache bytes, frame p95, pressure level.</summary>
    public static string FormatSampleLine(
        ResourceSample s, PressureLevel level, long sampleNumber,
        int deferred)
    {
        double load = LoadRatio(s);
        double committed = CommittedRatio(s);
        return
            $"sample={sampleNumber} deferred={deferred} " +
            $"level={level} ws={MiB(s.WorkingSetBytes)} " +
            $"private={MiB(s.PrivateBytes)} " +
            $"gcHeap={MiB(s.GcHeapBytes)} " +
            $"gcCommitted={MiB(s.GcCommittedBytes)} " +
            $"gcFrag={MiB(s.GcFragmentedBytes)} " +
            $"load={(load < 0 ? "?" : load.ToString("0.00"))} " +
            $"committedRatio=" +
            $"{(committed < 0 ? "?" : committed.ToString("0.00"))} " +
            $"cpu={(s.CpuPercent < 0 ? "?" : s.CpuPercent.ToString("0.0") + "%")} " +
            $"cache={MiB(s.CacheBytes)} " +
            $"frameP95={(s.FrameP95Ms < 0 ? "?" : s.FrameP95Ms.ToString("0.0") + "ms")} " +
            $"gen2={s.Gen2Collections}";
    }
}
