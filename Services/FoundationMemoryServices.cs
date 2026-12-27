using System.Diagnostics;
using System.IO;
using AhsAnnotate.Models;

namespace AhsAnnotate.Foundation;

/// <summary>
/// Foundation memory-pressure service (item 5): periodic
/// process/GC/CPU sampling + the pressure episode tracker,
/// behind an interface in the same registry as every other
/// service (item 3). Sampling reads only process counters
/// and GC memory info — no UI, no file I/O, never throws —
/// so MainWindow can run it at Background priority and defer
/// it while ink is active. Shed planning reuses the item-4
/// CacheCleanup planner (MemoryPressureLogic.PlanShed); the
/// caller applies in-memory plans to its own dictionaries,
/// this service applies the disk part to files.
/// </summary>
public interface IMemoryPressureService
{
    MemoryPressureLogic.PressureLevel Level { get; }
    bool WarningPending { get; }
    long Samples { get; }
    long Episodes { get; }
    long Sheds { get; }
    long WarningsShown { get; }
    long Recoveries { get; }

    /// <summary>Sample process working set/private, GC heap/
    /// committed/load, CPU% since the last sample, plus the
    /// caller's cache bytes (-1 unknown) and frame p95
    /// (-1 unknown); classify + advance the tracker.
    /// Never throws.</summary>
    (MemoryPressureLogic.ResourceSample Sample,
     MemoryPressureLogic.PressureDecision Decision) Sample(
        long cacheBytes, double frameP95Ms, bool inkActive);

    /// <summary>Allocation failure path: force Critical,
    /// shed decision now, warning deferred while writing.</summary>
    MemoryPressureLogic.PressureDecision NoteAllocationFailure(
        bool inkActive);

    /// <summary>Re-pend a warning that ink pre-empted.</summary>
    void DeferWarning();

    /// <summary>Shed plan for a mixed cache snapshot at a
    /// level (preview, thumbnail, page, disk order; pinned
    /// never planned).</summary>
    IReadOnlyList<CacheCleanupLogic.CacheEntry> PlanShed(
        IReadOnlyList<CacheCleanupLogic.CacheEntry> entries,
        MemoryPressureLogic.PressureLevel level, DateTime nowUtc);

    /// <summary>Shed the converted-PPTX disk cache entirely
    /// (regenerable files only; a young .tmp conversion in
    /// flight stays pinned). Background thread; never throws.
    /// Autosaves/session files live elsewhere, untouched.</summary>
    (int Evicted, long Bytes) ShedDiskCache(
        string cacheDir, DateTime nowUtc,
        IReadOnlyCollection<string>? pinnedPaths = null);

    string FormatSampleLine(
        MemoryPressureLogic.ResourceSample sample,
        MemoryPressureLogic.PressureLevel level, int deferred);
}

public sealed class MemoryPressureService
    : IMemoryPressureService
{
    private readonly object _gate = new();
    private readonly MemoryPressureLogic.PressureTracker
        _tracker = new();
    private double _prevCpuMs = -1;
    private double _prevWallMs = -1;
    private long _samples;

    public MemoryPressureLogic.PressureLevel Level
    {
        get { lock (_gate) return _tracker.Level; }
    }
    public bool WarningPending
    {
        get { lock (_gate) return _tracker.WarningPending; }
    }
    public long Samples
    {
        get { lock (_gate) return _samples; }
    }
    public long Episodes
    {
        get { lock (_gate) return _tracker.Episodes; }
    }
    public long Sheds
    {
        get { lock (_gate) return _tracker.Sheds; }
    }
    public long WarningsShown
    {
        get { lock (_gate) return _tracker.WarningsShown; }
    }
    public long Recoveries
    {
        get { lock (_gate) return _tracker.Recoveries; }
    }

    public (MemoryPressureLogic.ResourceSample,
            MemoryPressureLogic.PressureDecision) Sample(
        long cacheBytes, double frameP95Ms, bool inkActive)
    {
        lock (_gate)
        {
            _samples++;
            var sample = ReadSample(cacheBytes, frameP95Ms);
            var decision = _tracker.Observe(
                MemoryPressureLogic.Classify(sample),
                inkActive, DateTime.UtcNow,
                // Modal only when AnyInk itself is large;
                // other apps' pressure sheds silently.
                MemoryPressureLogic.OwnMemoryLarge(sample));
            return (sample, decision);
        }
    }

    private MemoryPressureLogic.ResourceSample ReadSample(
        long cacheBytes, double frameP95Ms)
    {
        long workingSet = -1, privateBytes = -1;
        double cpuPercent = -1;
        try
        {
            using var process = Process.GetCurrentProcess();
            workingSet = process.WorkingSet64;
            privateBytes = process.PrivateMemorySize64;
            double cpuMs =
                process.TotalProcessorTime.TotalMilliseconds;
            double wallMs = Stopwatch.GetTimestamp() * 1000.0
                            / Stopwatch.Frequency;
            cpuPercent = MemoryPressureLogic.CpuPercent(
                _prevCpuMs, _prevWallMs, cpuMs, wallMs,
                Environment.ProcessorCount);
            _prevCpuMs = cpuMs;
            _prevWallMs = wallMs;
        }
        catch { /* counters unavailable: sample still logged */ }

        long heap = -1, committed = -1, fragmented = -1,
            totalAvailable = -1, load = -1, threshold = -1;
        int gen2 = -1;
        try
        {
            var info = GC.GetGCMemoryInfo();
            heap = info.HeapSizeBytes;
            committed = info.TotalCommittedBytes;
            fragmented = info.FragmentedBytes;
            totalAvailable = info.TotalAvailableMemoryBytes;
            load = info.MemoryLoadBytes;
            threshold = info.HighMemoryLoadThresholdBytes;
            gen2 = GC.CollectionCount(2);
        }
        catch { /* GC info unavailable: ratios stay unknown */ }

        return new MemoryPressureLogic.ResourceSample(
            workingSet, privateBytes, heap, committed,
            fragmented, totalAvailable, load, threshold,
            cpuPercent, cacheBytes, frameP95Ms, gen2);
    }

    public MemoryPressureLogic.PressureDecision
        NoteAllocationFailure(bool inkActive)
    {
        lock (_gate)
            return _tracker.NoteAllocationFailure(
                inkActive, DateTime.UtcNow);
    }

    public void DeferWarning()
    {
        lock (_gate) _tracker.DeferWarning();
    }

    public IReadOnlyList<CacheCleanupLogic.CacheEntry> PlanShed(
        IReadOnlyList<CacheCleanupLogic.CacheEntry> entries,
        MemoryPressureLogic.PressureLevel level,
        DateTime nowUtc) =>
        MemoryPressureLogic.PlanShed(entries, level, nowUtc);

    public (int Evicted, long Bytes) ShedDiskCache(
        string cacheDir, DateTime nowUtc,
        IReadOnlyCollection<string>? pinnedPaths = null)
    {
        try
        {
            if (!Directory.Exists(cacheDir)) return (0, 0);
            // Pattern-only candidates, open decks pinned
            // (shared with the timer cleanup, audit fix).
            var entries = CacheCleanupService.DiskCacheEntries(
                cacheDir, nowUtc, pinnedPaths);
            var plan = PlanShed(entries,
                MemoryPressureLogic.PressureLevel.Critical,
                nowUtc);
            int evicted = 0;
            long bytes = 0;
            foreach (var e in plan)
            {
                try
                {
                    File.Delete(e.Id);
                    evicted++;
                    bytes += Math.Max(0, e.Bytes);
                }
                catch { /* locked cache file: next shed retries */ }
            }
            return (evicted, bytes);
        }
        catch { return (0, 0); }
    }

    public string FormatSampleLine(
        MemoryPressureLogic.ResourceSample sample,
        MemoryPressureLogic.PressureLevel level, int deferred) =>
        MemoryPressureLogic.FormatSampleLine(
            sample, level, Samples, deferred);
}

/// <summary>Item-5 registration (lazy factory; resolving
/// constructs only this small adapter, samples nothing).</summary>
public static class FoundationMemoryDefaults
{
    public static void Register(IServiceRegistry registry) =>
        registry.Register<IMemoryPressureService>(
            () => new MemoryPressureService());
}
