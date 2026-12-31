namespace AhsAnnotate.Models;

/// <summary>
/// Timer cache cleanup policy (item 4, 2026-12-27; the reported
/// Note method in AnyInk's own code): slide/board/thumbnail
/// pre-cache is retained for instant page change, and a throttled
/// background timer trims it to clear budgets so a long lesson
/// on a weak board cannot grow bitmap memory without bound.
///
/// What already existed and is retained unchanged: neighbour
/// prefetch (PrefetchNeighborsAsync), the page bitmap cache
/// window (previous/current/next, ±2 landscape), the preview
/// cache (±2) and the thumbnail byte-budget eviction while the
/// panel loads. What this adds: one pure eviction planner with
/// byte/count/age budgets per cache, run by a 30 s idle timer
/// (TimerIntervalMs; first run 90 s) that defers while ink is
/// active
/// (WetInkSegmentLogic.ShouldDeferUiWork, CacheCleanup kind),
/// never evicts the current/neighbour pages needed for an
/// instant slide change, and logs runs/evictions/bytes
/// throttled. The converted-PPTX disk cache gets the same
/// treatment on a background thread (regenerable files only;
/// autosaves are never touched).
///
/// One path on every PC (item 1): budgets are identical
/// constants, never selected by hardware profile. They are
/// also the single source of truth for the cache sizes:
/// HardwareProfile mirrors the thumbnail numbers
/// (ThumbnailByteBudget 24 MiB, ThumbnailMaxPerLoad 150)
/// instead of keeping its own 48 MiB / 300, so the panel
/// loader never loads entries this planner immediately
/// evicts again. Pure logic,
/// no WPF/IO: LogicTests cover it; the Foundation
/// ICacheCleanupService and MainWindow apply the plan.
/// </summary>
public static class CacheCleanupLogic
{
    public enum CacheKind
    {
        /// <summary>Full-DPI page bitmaps (instant slide swap).</summary>
        Page,
        /// <summary>Preview-DPI neighbour bitmaps (instant flip,
        /// full quality upgrades after the swap).</summary>
        Preview,
        /// <summary>Thumbnail panel bitmaps.</summary>
        Thumbnail,
        /// <summary>Converted-PPTX files in %AppData%\AnyInk\cache.</summary>
        DiskPptx,
    }

    /// <summary>One cached item as the planner sees it.
    /// DistanceFromCurrent is pages away from the displayed
    /// page (-1 = unknown/not page-bound); Pinned items (the
    /// current page and its instant-change neighbours) are
    /// never evicted, even when expired or over budget.</summary>
    public readonly record struct CacheEntry(
        string Id, CacheKind Kind, long Bytes,
        DateTime LastAccessUtc, int DistanceFromCurrent,
        bool Pinned);

    /// <summary>Clear budget for one cache. A zero/negative
    /// limit disables that dimension; MaxAge &lt;= 0 disables
    /// age eviction. ProtectedRadius is documentation for the
    /// caller that pins entries (the planner itself only
    /// honours <see cref="CacheEntry.Pinned"/>).</summary>
    public readonly record struct CacheBudget(
        long MaxBytes, int MaxCount, TimeSpan MaxAge,
        int ProtectedRadius);

    public const long MiB = 1024L * 1024;

    /// <summary>Timer period. Cleanup is housekeeping, never
    /// urgent: once a minute at Background dispatcher priority
    /// is invisible next to writing.</summary>
    public const int TimerIntervalMs = 30_000;

    /// <summary>First run delay after window creation: startup
    /// and first paint never pay for housekeeping.</summary>
    public const int FirstRunDelayMs = 90_000;

    /// <summary>Re-check delay when a run defers because ink is
    /// active: cleanup waits for the hand, it never blocks it
    /// and is never dropped.</summary>
    public const int DeferredRetryMs = 5_000;

    /// <summary>Diagnostics throttle: log a run when it evicted
    /// something, otherwise at most every this many runs
    /// (10 runs = ~10 minutes), so the log proves cleanup is
    /// alive without a line a minute forever.</summary>
    public const int LogEveryRuns = 10;

    /// <summary>Page bitmaps: one bitmap is capped at 8 Mpx
    /// (~32 MiB, HardwareProfile; weak PCs 6 Mpx / ~24 MiB)
    /// and the retained window is at most 5 pages (landscape
    /// ±2). The budget is 64 MiB / 3 entries: it trims
    /// anything the window logic missed, but pinned entries
    /// (current ± radius) are never evicted, so a full pinned
    /// window can exceed the byte budget by design — the
    /// caller logs the over-budget remainder instead of
    /// evicting a neighbour an instant slide change needs.
    /// Unpinned pages older than 10 minutes go even under
    /// budget (stale lesson).</summary>
    public static CacheBudget PageBudget => new(
        MaxBytes: 64 * MiB, MaxCount: 3,
        MaxAge: TimeSpan.FromMinutes(10), ProtectedRadius: 2);

    /// <summary>Preview bitmaps: cheap neighbour flips, at most
    /// the ±2 window (4 neighbours), 16 MiB / 2 entries,
    /// 5 minutes. Pinned previews (current ±2) are never
    /// evicted, so the pinned window can exceed the budget
    /// the same way as pages; the remainder is logged.</summary>
    public static CacheBudget PreviewBudget => new(
        MaxBytes: 16 * MiB, MaxCount: 2,
        MaxAge: TimeSpan.FromMinutes(5), ProtectedRadius: 2);

    /// <summary>Thumbnails: 24 MiB byte budget (mirrored in
    /// HardwareProfile.ThumbnailByteBudget, the single source
    /// of truth — the panel loader caps at the same 24 MiB),
    /// at most 150 retained (HardwareProfile.
    /// ThumbnailMaxPerLoad), unpinned older than 15 minutes
    /// evicted. Current ±2 always pinned; the caller widens
    /// the pin while the panel is open so visible thumbs never
    /// blank under the teacher.</summary>
    public static CacheBudget ThumbnailBudget => new(
        MaxBytes: 24 * MiB, MaxCount: 150,
        MaxAge: TimeSpan.FromMinutes(15), ProtectedRadius: 2);

    /// <summary>Converted-PPTX disk cache: regenerable, so it
    /// is the first thing trimmed — 512 MiB, 20 decks, 30 days.
    /// Autosaves/session files live elsewhere and are never
    /// candidates.</summary>
    public static CacheBudget DiskPptxBudget => new(
        MaxBytes: 512 * MiB, MaxCount: 20,
        MaxAge: TimeSpan.FromDays(30), ProtectedRadius: 0);

    /// <summary>True only for files AnyInk itself wrote as
    /// converted-PPTX cache (OpenSpeedLogic.PptxCacheName:
    /// "pptx&lt;version&gt;-&lt;16 hex&gt;.pdf", plus its
    /// ".tmp" write-in-flight form). Audit fix: disk cleanup
    /// used to delete EVERY file in the cache directory;
    /// anything not matching this pattern — a user's file, a
    /// future feature's data — is never a candidate.</summary>
    public static bool IsPptxCacheFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        string name = fileName;
        int slash = Math.Max(name.LastIndexOf('/'),
                             name.LastIndexOf('\\'));
        if (slash >= 0) name = name[(slash + 1)..];
        if (name.EndsWith(".tmp",
                StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        if (!name.EndsWith(".pdf",
                StringComparison.OrdinalIgnoreCase))
            return false;
        name = name[..^4];
        if (!name.StartsWith("pptx",
                StringComparison.OrdinalIgnoreCase))
            return false;
        int dash = name.IndexOf('-');
        if (dash <= 4 || dash != name.Length - 17) return false;
        for (int i = 4; i < dash; i++)
            if (name[i] < '0' || name[i] > '9') return false;
        for (int i = dash + 1; i < name.Length; i++)
        {
            char c = char.ToLowerInvariant(name[i]);
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    public static CacheBudget BudgetFor(CacheKind kind) =>
        kind switch
        {
            CacheKind.Page => PageBudget,
            CacheKind.Preview => PreviewBudget,
            CacheKind.Thumbnail => ThumbnailBudget,
            _ => DiskPptxBudget,
        };

    /// <summary>Retained bitmap cost: 4 bytes per pixel
    /// (BGRA), the same accounting the thumbnail eviction
    /// always used.</summary>
    public static long BitmapBytes(int pixelWidth, int pixelHeight) =>
        pixelWidth > 0 && pixelHeight > 0
            ? (long)pixelWidth * pixelHeight * 4
            : 0;

    /// <summary>True when a cleanup run must wait: ink active
    /// (the WetInk defer policy, so writing is never blocked)
    /// or the window is closing. Deferred runs retry; they are
    /// coalesced into the next timer tick, never dropped.</summary>
    public static bool ShouldDeferCleanup(
        bool inkActive, bool closing) =>
        closing || WetInkSegmentLogic.ShouldDeferUiWork(
            WetInkSegmentLogic.UiWorkKind.CacheCleanup, inkActive);

    /// <summary>Throttled diagnostics decision for one run.</summary>
    public static bool ShouldLogRun(
        long runNumber, int evictions) =>
        evictions > 0
        || (runNumber > 0 && runNumber % LogEveryRuns == 0);

    /// <summary>
    /// Plan one cache's evictions, in eviction order:
    ///   1. expired unpinned entries, oldest access first;
    ///   2. then, while over the count or byte budget, the
    ///      farthest-from-current unpinned entry (ties: oldest
    ///      access, then largest, then id for determinism).
    /// Pinned entries are never planned, even if they alone
    /// exceed the budget — instant slide change outranks the
    /// budget, and the caller logs the over-budget remainder
    /// instead of evicting a neighbour. Entries of other kinds
    /// in the list are ignored, so one mixed snapshot can be
    /// planned cache by cache.
    /// </summary>
    public static IReadOnlyList<CacheEntry> PlanEvictions(
        IReadOnlyList<CacheEntry> entries, CacheKind kind,
        CacheBudget budget, DateTime nowUtc)
    {
        var mine = entries.Where(e => e.Kind == kind).ToList();
        var plan = new List<CacheEntry>();
        var planned = new HashSet<string>(StringComparer.Ordinal);

        long totalBytes = mine.Sum(e => Math.Max(0, e.Bytes));
        int totalCount = mine.Count;

        void Evict(CacheEntry e)
        {
            if (!planned.Add(e.Id)) return;
            plan.Add(e);
            totalBytes -= Math.Max(0, e.Bytes);
            totalCount--;
        }

        // 1) Age: stale unpinned entries go first, oldest first,
        //    even when the cache is under its byte/count budget.
        if (budget.MaxAge > TimeSpan.Zero)
        {
            foreach (var e in mine
                         .Where(e => !e.Pinned
                                     && nowUtc - e.LastAccessUtc
                                        > budget.MaxAge)
                         .OrderBy(e => e.LastAccessUtc)
                         .ThenBy(e => e.Id, StringComparer.Ordinal))
                Evict(e);
        }

        // 2) Count/bytes: farthest from the displayed page
        //    first (the thumbnail LRU order, generalised),
        //    then least recently used, then largest.
        while ((budget.MaxCount > 0 && totalCount > budget.MaxCount)
               || (budget.MaxBytes > 0
                   && totalBytes > budget.MaxBytes))
        {
            CacheEntry? victim = null;
            foreach (var e in mine)
            {
                if (e.Pinned || planned.Contains(e.Id)) continue;
                if (victim == null
                    || e.DistanceFromCurrent
                       > victim.Value.DistanceFromCurrent
                    || (e.DistanceFromCurrent
                        == victim.Value.DistanceFromCurrent
                        && (e.LastAccessUtc
                            < victim.Value.LastAccessUtc
                            || (e.LastAccessUtc
                                == victim.Value.LastAccessUtc
                                && (e.Bytes > victim.Value.Bytes
                                    || (e.Bytes == victim.Value.Bytes
                                        && string.CompareOrdinal(
                                               e.Id, victim.Value.Id)
                                           < 0))))))
                    victim = e;
            }
            if (victim == null) break; // only pinned remain
            Evict(victim.Value);
        }

        return plan;
    }

    /// <summary>Remaining count/bytes after a plan, for the
    /// throttled diagnostics line (proves the budget state,
    /// including a pinned-only over-budget remainder).</summary>
    public static (int Count, long Bytes) Remaining(
        IReadOnlyList<CacheEntry> entries, CacheKind kind,
        IReadOnlyList<CacheEntry> plan)
    {
        var planned = plan.Select(e => e.Id)
            .ToHashSet(StringComparer.Ordinal);
        int count = 0;
        long bytes = 0;
        foreach (var e in entries)
        {
            if (e.Kind != kind || planned.Contains(e.Id)) continue;
            count++;
            bytes += Math.Max(0, e.Bytes);
        }
        return (count, bytes);
    }
}
