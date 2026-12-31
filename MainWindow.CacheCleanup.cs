using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AhsAnnotate.Models;

namespace AhsAnnotate;

/// <summary>
/// Cache timer cleanup + UHD resource init (item 4).
///
/// Pre-cache is retained exactly as before (neighbour prefetch,
/// page bitmap window, preview cache, thumbnail cache — slide
/// change stays an instant swap). A 30 s Background-priority
/// timer (CacheCleanupLogic.TimerIntervalMs; first run 90 s)
/// trims those caches to the CacheCleanupLogic budgets
/// (bytes/count/age, one path on every PC): it defers while
/// ink is active (WetInk defer policy, so writing is never
/// blocked), never evicts the current/neighbour pages needed
/// for instant slide change, and logs runs/evictions/bytes
/// throttled. The converted-PPTX disk cache is trimmed on a
/// background thread in the same run.
///
/// UHD resources: after first paint, idle, the panel size
/// decides — UHD panel loads AnyInk.Resource.Uhd.dll and the
/// About logo / window icon swap to the full-size rasters;
/// any other panel never loads the pack and keeps the lighter
/// default resources. Same artwork either way; a missing pack
/// falls back silently. The diagnostics line names the panel,
/// the decision and the loaded AnyInk modules, so a board log
/// proves which pack ran.
/// </summary>
public partial class MainWindow
{
    private DispatcherTimer? _cacheCleanupTimer;
    private long _cacheCleanupRuns;
    private int _cacheCleanupDeferred;
    private (int W, int H) _lastUhdPanel;
    private bool _uhdLogged;
    // Last-access stamps for age eviction. Missing = unknown
    // age, treated as "now" on first sight so nothing is
    // evicted for an age we never measured.
    private readonly Dictionary<int, DateTime> _pageCacheAccess = new();
    private readonly Dictionary<int, DateTime> _previewCacheAccess = new();
    private readonly Dictionary<string, DateTime> _thumbAccess = new();

    private void TouchPageCache(int page) =>
        _pageCacheAccess[page] = DateTime.UtcNow;

    private void TouchPreviewCache(int page) =>
        _previewCacheAccess[page] = DateTime.UtcNow;

    private void TouchThumb(string pageId) =>
        _thumbAccess[pageId] = DateTime.UtcNow;

    private int PanelWidthPx => WindowPanelPx().W;
    private int PanelHeightPx => WindowPanelPx().H;

    /// <summary>Physical pixels of the monitor this window is
    /// on (PerMonitorV2, so rcMonitor is physical), falling
    /// back to the primary panel from the profile. UHD pack
    /// selection uses the panel the teacher actually sees,
    /// including a secondary UHD board.</summary>
    private (int W, int H) WindowPanelPx()
    {
        try
        {
            var hwnd = new System.Windows.Interop
                .WindowInteropHelper(this).Handle;
            IntPtr monitor = MonitorFromWindow(
                hwnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO
            {
                cbSize = System.Runtime.InteropServices
                    .Marshal.SizeOf<MONITORINFO>()
            };
            if (monitor != IntPtr.Zero
                && GetMonitorInfo(monitor, ref info))
            {
                int w = info.rcMonitor.Right - info.rcMonitor.Left;
                int h = info.rcMonitor.Bottom - info.rcMonitor.Top;
                if (w > 0 && h > 0) return (w, h);
            }
        }
        catch { /* fall back to primary panel below */ }
        return (GraphicsSvc.Profile.DisplayWidthPx,
                GraphicsSvc.Profile.DisplayHeightPx);
    }

    private void InitCacheCleanupAndUhd()
    {
        _cacheCleanupTimer = new DispatcherTimer(
            DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(
                CacheCleanupLogic.FirstRunDelayMs)
        };
        _cacheCleanupTimer.Tick += (_, _) => RunCacheCleanup();
        _cacheCleanupTimer.Start();

        // UHD decision after first paint, at idle priority:
        // startup/first paint never pay for the pack, and a
        // non-UHD panel never loads it at all.
        Loaded += (_, _) => Dispatcher.BeginInvoke(
            DispatcherPriority.Background, InitUhdResources);
        // Plug-in discovery (hashing + consented constructors)
        // on a background thread after first paint, so module
        // gates are truthful without touching startup/writing.
        Loaded += (_, _) => EnsurePluginDiscovery();
        // Window dragged to another panel: re-decide (cheap
        // size check; loads/logs only on a real panel change).
        LocationChanged += (_, _) => Dispatcher.BeginInvoke(
            DispatcherPriority.Background, InitUhdResources);
    }

    private void InitUhdResources()
    {
        if (_closing) return;
        var (w, h) = WindowPanelPx();
        if (_uhdLogged && (w, h) == _lastUhdPanel) return;
        _lastUhdPanel = (w, h);
        _uhdLogged = true;
        bool uhd = UhdSvc.IsUhdPanel(w, h);
        bool loaded = uhd && UhdSvc.EnsureForPanel(w, h);
        if (loaded)
        {
            try
            {
                bool dark = ThemeModule.IsDark(
                    _themeMode, SystemUsesDarkTheme());
                LogoAbout.Source = new BitmapImage(new Uri(
                    UhdSvc.LogoUriString(dark, w, h),
                    UriKind.Absolute));
                // Same icon artwork, 2048px raster: Alt-Tab /
                // taskbar stay crisp on the UHD panel.
                Icon = new BitmapImage(new Uri(
                    UhdSvc.AssetUriString("icon.png", w, h),
                    UriKind.Absolute));
            }
            catch
            {
                // Pack loaded but a bitmap failed: default
                // logo/icon already on screen stay as they are.
            }
        }
        DiagSvc.Log("resources",
            $"panel={w}x{h} uhd={uhd} uhdPackLoaded={loaded} " +
            $"loadFailed={UhdSvc.LoadFailed} modules=" +
            string.Join(",", AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(a => a.GetName().Name)
                .Where(n => n != null && n.StartsWith("AnyInk."))
                .OrderBy(n => n)));
    }

    private void RunCacheCleanup()
    {
        if (_cacheCleanupTimer == null) return;
        if (_closing)
        {
            _cacheCleanupTimer.Stop();
            return;
        }
        // Writing never blocked: defer (coalesced, retried in
        // 5 s) while ink is active, exactly like autosave and
        // thumbnail work under the WetInk policy.
        if (CacheCleanupSvc.ShouldDefer(
                Canvas?.IsInkActive == true, _closing))
        {
            _cacheCleanupDeferred++;
            _cacheCleanupTimer.Interval = TimeSpan.FromMilliseconds(
                CacheCleanupLogic.DeferredRetryMs);
            return;
        }
        _cacheCleanupTimer.Interval = TimeSpan.FromMilliseconds(
            CacheCleanupLogic.TimerIntervalMs);
        _cacheCleanupRuns++;
        long run = _cacheCleanupRuns;
        var now = DateTime.UtcNow;

        // Snapshot + plan per cache (shared with item-5
        // pressure shedding; radii below are the item-4
        // instant-slide-change protection).
        int pageRadius = CurrentEntry is { } e
                         && e.WidthPt > e.HeightPt ? 2 : 1;
        int thumbRadius = ThumbsPanel?.Visibility
                          == System.Windows.Visibility.Visible
            ? 8
            : CacheCleanupLogic.ThumbnailBudget.ProtectedRadius;
        var (pageEntries, previewEntries, thumbEntries) =
            BuildCacheEntries(pageRadius, 2, thumbRadius, now);

        var pagePlan = CacheCleanupSvc.PlanEvictions(
            pageEntries, CacheCleanupLogic.CacheKind.Page, now);
        foreach (var planned in pagePlan)
            if (int.TryParse(planned.Id, out int page))
            {
                _pageCache.Remove(page);
                _pageCacheAccess.Remove(page);
            }
        var previewPlan = CacheCleanupSvc.PlanEvictions(
            previewEntries, CacheCleanupLogic.CacheKind.Preview,
            now);
        foreach (var planned in previewPlan)
            if (int.TryParse(planned.Id, out int page))
            {
                _previewCache.Remove(page);
                _previewCacheAccess.Remove(page);
            }
        var thumbPlan = CacheCleanupSvc.PlanEvictions(
            thumbEntries, CacheCleanupLogic.CacheKind.Thumbnail,
            now);
        if (thumbPlan.Count > 0)
        {
            var evictIds = thumbPlan.Select(planned => planned.Id)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var t in _thumbs)
                if (t.Thumbnail != null
                    && evictIds.Contains(t.PageId))
                {
                    t.Thumbnail = null;
                    _thumbAccess.Remove(t.PageId);
                }
            // Reopening the panel reloads nearest missing
            // thumbs (existing resume path).
            _thumbsLoaded = false;
        }

        int evicted = pagePlan.Count + previewPlan.Count
                      + thumbPlan.Count;
        long bytes = pagePlan.Sum(planned => planned.Bytes)
                     + previewPlan.Sum(planned => planned.Bytes)
                     + thumbPlan.Sum(planned => planned.Bytes);
        if (CacheCleanupSvc.ShouldLogRun(run, evicted))
        {
            var pageLeft = CacheCleanupLogic.Remaining(
                pageEntries, CacheCleanupLogic.CacheKind.Page,
                pagePlan);
            var previewLeft = CacheCleanupLogic.Remaining(
                previewEntries,
                CacheCleanupLogic.CacheKind.Preview, previewPlan);
            var thumbLeft = CacheCleanupLogic.Remaining(
                thumbEntries,
                CacheCleanupLogic.CacheKind.Thumbnail, thumbPlan);
            DiagSvc.Log("cache",
                $"cleanup run={run} deferred={_cacheCleanupDeferred} " +
                $"evicted page={pagePlan.Count} " +
                $"preview={previewPlan.Count} " +
                $"thumb={thumbPlan.Count} bytes={bytes} " +
                $"remain page={pageLeft.Count}/{pageLeft.Bytes} " +
                $"preview={previewLeft.Count}/{previewLeft.Bytes} " +
                $"thumb={thumbLeft.Count}/{thumbLeft.Bytes} " +
                $"uhdPackLoaded={UhdSvc.IsLoaded} " +
                $"wsMiB={System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576} " +
                $"gcMiB={GC.GetTotalMemory(false) / 1048576} tabs={_tabs.Count}");
        }

        // Disk cache (converted PPTX decks) on a background
        // thread: file IO never touches the UI/writing path.
        // Open decks' cache files are pinned (audit fix).
        string cacheDir = CacheSvc.CacheDir;
        var pinnedDisk = PinnedDiskCachePaths();
        _ = Task.Run(() =>
        {
            var (diskEvicted, diskBytes) =
                CacheCleanupSvc.CleanupDiskCache(
                    cacheDir, now, pinnedDisk);
            if (diskEvicted > 0 && !_closing)
                DiagSvc.Log("cache",
                    $"cleanupDisk run={run} evicted={diskEvicted} " +
                    $"bytes={diskBytes}");
        });
    }

    /// <summary>Converted-PPTX cache files of decks open in
    /// any tab: pinned against disk cleanup/shed so reopening
    /// an open deck never reconverts (audit fix). Both weak
    /// and full-quality cache names are pinned.</summary>
    private List<string> PinnedDiskCachePaths()
    {
        var pinned = new List<string>();
        try
        {
            foreach (var tab in _tabs)
            {
                if (!tab.Doc.IsPptx) continue;
                var info = new System.IO.FileInfo(
                    tab.Doc.SourcePath);
                if (!info.Exists) continue;
                foreach (bool weak in new[] { false, true })
                    pinned.Add(CacheSvc.PptxCachePath(
                        info.FullName, info.Length,
                        info.LastWriteTimeUtc.Ticks, weak));
            }
        }
        catch { /* pinning is best-effort */ }
        return pinned;
    }

    /// <summary>Cache snapshot for cleanup (item 4) and
    /// pressure shedding (item 5). Pinned = current page and
    /// the neighbours an instant slide change needs: caller
    /// page radius (cleanup: landscape ±2, portrait ±1;
    /// critical pressure: 0, current page only), caller
    /// preview radius (cleanup ±2; pressure 0 — preview is
    /// the first, cheapest shed), caller thumbnail radius
    /// (cleanup: ±8 while the panel is open; pressure: ±2).
    /// Ink/autosave are never entries.</summary>
    private (List<CacheCleanupLogic.CacheEntry> Page,
             List<CacheCleanupLogic.CacheEntry> Preview,
             List<CacheCleanupLogic.CacheEntry> Thumb)
        BuildCacheEntries(int pageRadius, int previewRadius,
                          int thumbRadius, DateTime now)
    {
        var pageEntries = _pageCache.Select(kv =>
            new CacheCleanupLogic.CacheEntry(
                Id: kv.Key.ToString(),
                Kind: CacheCleanupLogic.CacheKind.Page,
                Bytes: CacheCleanupLogic.BitmapBytes(
                    kv.Value.PixelWidth, kv.Value.PixelHeight),
                LastAccessUtc: AccessOf(_pageCacheAccess, kv.Key, now),
                DistanceFromCurrent: Math.Abs(kv.Key - _page),
                Pinned: Math.Abs(kv.Key - _page) <= pageRadius))
            .ToList();
        var previewEntries = _previewCache.Select(kv =>
            new CacheCleanupLogic.CacheEntry(
                Id: kv.Key.ToString(),
                Kind: CacheCleanupLogic.CacheKind.Preview,
                Bytes: CacheCleanupLogic.BitmapBytes(
                    kv.Value.Image.PixelWidth,
                    kv.Value.Image.PixelHeight),
                LastAccessUtc: AccessOf(
                    _previewCacheAccess, kv.Key, now),
                DistanceFromCurrent: Math.Abs(kv.Key - _page),
                Pinned: Math.Abs(kv.Key - _page)
                        <= previewRadius))
            .ToList();
        var thumbEntries = _thumbs
            .Where(t => t.Thumbnail != null)
            .Select(t => new CacheCleanupLogic.CacheEntry(
                Id: t.PageId,
                Kind: CacheCleanupLogic.CacheKind.Thumbnail,
                Bytes: CacheCleanupLogic.BitmapBytes(
                    t.Thumbnail!.PixelWidth,
                    t.Thumbnail.PixelHeight),
                LastAccessUtc: _thumbAccess.TryGetValue(
                        t.PageId, out var at)
                    ? at
                    : _thumbAccess[t.PageId] = now,
                DistanceFromCurrent: Math.Abs(t.Index - _page),
                Pinned: Math.Abs(t.Index - _page) <= thumbRadius))
            .ToList();
        return (pageEntries, previewEntries, thumbEntries);
    }

    private static DateTime AccessOf(
        Dictionary<int, DateTime> map, int key, DateTime now) =>
        map.TryGetValue(key, out var at) ? at : map[key] = now;
}

