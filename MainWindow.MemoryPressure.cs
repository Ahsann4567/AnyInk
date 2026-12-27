using System.Windows;
using System.Windows.Threading;
using AhsAnnotate.Models;

namespace AhsAnnotate;

/// <summary>
/// Memory/CPU measurement + low-memory handling (item 5).
///
/// A 45 s Background-priority timer samples process working
/// set/private, GC heap/committed/load, CPU%, cache bytes and
/// frame p95, logs one throttled [memory] line, and feeds the
/// diagnostics summary. While ink is active the sample defers
/// and coalesces (5 s retry, never blocks writing); after
/// ~60 s of continuous writing one background-only sample
/// still detects pressure, with shed/warning queued for the
/// hand to lift.
///
/// Under real pressure (same thresholds every PC, item 1)
/// caches shed in order — preview, thumbnail beyond ±2, page
/// neighbours beyond the pinned current page, PPTX disk
/// cache — reusing the item-4 planner. Ink, autosave and the
/// current page are never shed. The teacher is warned once
/// per episode, only when idle; recovery is logged when
/// pressure clears. Allocation failures shed first, then the
/// existing emergency autosave runs (App), so ink survives.
/// </summary>
public partial class MainWindow
{
    private DispatcherTimer? _memoryTimer;
    private int _memoryDeferrals;
    private MemoryPressureLogic.PressureLevel _pendingShedLevel;
    private int _pressureShedQueued;

    private void InitMemoryPressure()
    {
        _memoryTimer = new DispatcherTimer(
            DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(
                MemoryPressureLogic.FirstSampleDelayMs)
        };
        _memoryTimer.Tick += (_, _) => RunMemorySample();
        _memoryTimer.Start();
    }

    private void RunMemorySample()
    {
        if (_memoryTimer == null) return;
        if (_closing)
        {
            _memoryTimer.Stop();
            return;
        }
        bool inkActive = Canvas?.IsInkActive == true;
        // Writing never blocked: defer + coalesce. A pending
        // shed/warning is not dropped — tracker state and
        // _pendingShedLevel carry it to the first idle tick.
        if (inkActive
            && _memoryDeferrals
               < MemoryPressureLogic.MaxInkDeferrals)
        {
            _memoryDeferrals++;
            _memoryTimer.Interval = TimeSpan.FromMilliseconds(
                MemoryPressureLogic.DeferredRetryMs);
            return;
        }
        int deferred = _memoryDeferrals;
        _memoryDeferrals = 0;

        var now = DateTime.UtcNow;
        // Pressure snapshot pins: current page only (critical
        // sheds neighbours), no preview pinned (first shed),
        // thumbnails ±2. Pinning
        // does not change the byte total, so one snapshot
        // serves the sample and any shed it triggers. While
        // ink is still active (deferral cap reached) no cache
        // snapshot is taken and nothing is evicted.
        List<CacheCleanupLogic.CacheEntry>? entries = null;
        long cacheBytes = -1;
        if (!inkActive)
        {
            var (page, preview, thumb) =
                BuildCacheEntries(0, 0, 2, now);
            entries = page.Concat(preview).Concat(thumb).ToList();
            cacheBytes = entries.Sum(
                e => Math.Max(0, e.Bytes));
        }

        var (sample, decision) = MemorySvc.Sample(
            cacheBytes, DiagSvc.FrameP95Ms, inkActive);
        DiagSvc.RecordResource(sample, decision.Level);
        DiagSvc.Log("memory", MemorySvc.FormatSampleLine(
            sample, decision.Level, deferred));

        bool shedApplied = false;
        int shedEntries = 0;
        long shedBytes = 0;
        var shedLevel = decision.Level;
        if (_pendingShedLevel > shedLevel)
            shedLevel = _pendingShedLevel;
        if (!inkActive && entries != null
            && (decision.ShouldShed
                || _pendingShedLevel
                   != MemoryPressureLogic.PressureLevel.None))
        {
            (shedEntries, shedBytes) =
                ApplyPressureShed(entries, shedLevel, now);
            shedApplied = true;
            _pendingShedLevel =
                MemoryPressureLogic.PressureLevel.None;
        }
        else if (decision.ShouldShed)
        {
            // Detected while writing: queue, never evict
            // under the hand.
            _pendingShedLevel = decision.Level;
            DiagSvc.Log("memory",
                $"shedDeferred level={decision.Level} " +
                "reason=inkActive");
        }

        bool warningShown = false;
        if (decision.ShowWarning)
        {
            if (Canvas?.IsInkActive == true)
                MemorySvc.DeferWarning();
            else
            {
                ShowMemoryWarning();
                warningShown = true;
            }
        }
        if (decision.Recovered)
            DiagSvc.Log("memory",
                $"recovered episodes={MemorySvc.Episodes} " +
                $"sheds={MemorySvc.Sheds} " +
                $"warnings={MemorySvc.WarningsShown}");
        DiagSvc.RecordPressureEvent(
            decision.EpisodeStarted, shedApplied, warningShown,
            decision.Recovered, shedEntries, shedBytes);

        // Pending shed/warning retries in 5 s (hand may lift);
        // otherwise the normal 45 s sample period.
        _memoryTimer.Interval = TimeSpan.FromMilliseconds(
            _pendingShedLevel
                != MemoryPressureLogic.PressureLevel.None
            || MemorySvc.WarningPending
                ? MemoryPressureLogic.DeferredRetryMs
                : MemoryPressureLogic.SampleIntervalMs);
    }

    /// <summary>Apply one shed plan to the cache dictionaries
    /// (disk part on a background thread). Returns in-memory
    /// entries/bytes shed; disk totals log + count separately
    /// when they land. Current page/ink/autosave untouched.</summary>
    private (int Entries, long Bytes) ApplyPressureShed(
        List<CacheCleanupLogic.CacheEntry> entries,
        MemoryPressureLogic.PressureLevel level, DateTime now)
    {
        var plan = MemorySvc.PlanShed(entries, level, now);
        int preview = 0, thumb = 0, page = 0;
        long bytes = 0;
        var thumbIds = new HashSet<string>(
            StringComparer.Ordinal);
        foreach (var planned in plan)
        {
            bytes += Math.Max(0, planned.Bytes);
            switch (planned.Kind)
            {
                case CacheCleanupLogic.CacheKind.Preview:
                    if (int.TryParse(planned.Id, out int pp))
                    {
                        _previewCache.Remove(pp);
                        _previewCacheAccess.Remove(pp);
                        preview++;
                    }
                    break;
                case CacheCleanupLogic.CacheKind.Thumbnail:
                    thumbIds.Add(planned.Id);
                    thumb++;
                    break;
                case CacheCleanupLogic.CacheKind.Page:
                    // Pinned current page is never in the plan;
                    // neighbours re-render on demand.
                    if (int.TryParse(planned.Id, out int pg)
                        && pg != _page)
                    {
                        _pageCache.Remove(pg);
                        _pageCacheAccess.Remove(pg);
                        page++;
                    }
                    break;
            }
        }
        if (thumbIds.Count > 0)
        {
            foreach (var t in _thumbs)
                if (t.Thumbnail != null
                    && thumbIds.Contains(t.PageId))
                {
                    t.Thumbnail = null;
                    _thumbAccess.Remove(t.PageId);
                }
            _thumbsLoaded = false;
        }
        int keptPinned = entries.Count(e => e.Pinned);
        DiagSvc.Log("memory",
            $"shed level={level} preview={preview} " +
            $"thumb={thumb} pageNeighbours={page} " +
            $"bytes={bytes} pinnedKept={keptPinned} " +
            $"currentPage={_page}");
        if (level == MemoryPressureLogic.PressureLevel.Critical)
        {
            string cacheDir = CacheSvc.CacheDir;
            var pinnedDisk = PinnedDiskCachePaths();
            _ = Task.Run(() =>
            {
                var (diskEvicted, diskBytes) =
                    MemorySvc.ShedDiskCache(
                        cacheDir, now, pinnedDisk);
                if (diskEvicted > 0 && !_closing)
                {
                    DiagSvc.Log("memory",
                        $"shedDisk evicted={diskEvicted} " +
                        $"bytes={diskBytes}");
                    DiagSvc.RecordPressureEvent(
                        false, false, false, false,
                        diskEvicted, diskBytes);
                }
            });
        }
        return (preview + thumb + page, bytes);
    }

    private void ShowMemoryWarning()
    {
        DiagSvc.Log("memory",
            $"warningShown level={MemorySvc.Level}");
        try
        {
            MessageBox.Show(this,
                "This computer is running low on memory. " +
                "AnyInk cleared its preview/thumbnail caches " +
                "to protect your annotations — your ink and " +
                "autosave are safe. Closing other apps will " +
                "help. Saving an .ink file is a good idea.\n\n" +
                "কম্পিউটারের মেমরি কমে গেছে। Annotation বাঁচাতে " +
                "AnyInk preview/thumbnail cache পরিষ্কার করেছে — " +
                "আপনার লেখা ও autosave নিরাপদ আছে। অন্য অ্যাপ " +
                "বন্ধ করলে ভালো হবে। .ink file save করে রাখুন।",
                "AnyInk — low memory",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { /* warning must never break annotating */ }
    }

    /// <summary>Allocation-failure recovery (App OOM path, UI
    /// thread): shed every sheddable cache first so the
    /// emergency autosave that follows has room, warn only
    /// when idle (else the timer shows it after lift).
    /// Returns in-memory bytes shed.</summary>
    public long TryRecoverFromAllocationFailure()
    {
        if (_closing) return 0;
        bool inkActive = Canvas?.IsInkActive == true;
        var decision = MemorySvc.NoteAllocationFailure(inkActive);
        var now = DateTime.UtcNow;
        var (page, preview, thumb) = BuildCacheEntries(0, 0, 2, now);
        var entries = page.Concat(preview).Concat(thumb).ToList();
        var (shedEntries, shedBytes) = ApplyPressureShed(
            entries, MemoryPressureLogic.PressureLevel.Critical,
            now);
        // Ask the GC to reclaim the shed bitmaps without
        // blocking the UI thread on a full collection.
        try
        {
            GC.Collect(GC.MaxGeneration,
                       GCCollectionMode.Optimized,
                       blocking: false);
        }
        catch { /* reclaim request is best-effort */ }
        bool warningShown = false;
        if (decision.ShowWarning && !inkActive)
        {
            ShowMemoryWarning();
            warningShown = true;
        }
        else if (_memoryTimer != null)
            _memoryTimer.Interval = TimeSpan.FromMilliseconds(
                MemoryPressureLogic.DeferredRetryMs);
        DiagSvc.Log("memory",
            $"allocationFailure shedEntries={shedEntries} " +
            $"shedBytes={shedBytes} inkActive={inkActive} " +
            $"warningDeferred={MemorySvc.WarningPending}");
        DiagSvc.RecordPressureEvent(
            decision.EpisodeStarted, true, warningShown,
            false, shedEntries, shedBytes);
        return shedBytes;
    }

    /// <summary>Background allocation failure (autosave drain):
    /// queue one critical shed on the UI thread at Background
    /// priority. Autosave retry itself stays with the drain
    /// loop; this only frees cache memory for it.</summary>
    public void RequestPressureShedFromBackground()
    {
        if (Interlocked.Exchange(ref _pressureShedQueued, 1) != 0)
            return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background,
                () =>
                {
                    Interlocked.Exchange(
                        ref _pressureShedQueued, 0);
                    if (!_closing)
                        TryRecoverFromAllocationFailure();
                });
        }
        catch
        {
            Interlocked.Exchange(ref _pressureShedQueued, 0);
        }
    }
}
