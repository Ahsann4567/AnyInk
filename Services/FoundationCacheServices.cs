using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using AhsAnnotate.Models;

namespace AhsAnnotate.Foundation;

/// <summary>
/// Foundation cache services (item 4): timer cache cleanup
/// and UHD resource separation behind interfaces, registered
/// in the same registry as every other service (item 3).
/// Consumers (MainWindow timer, theme/logo, shell icons) ask
/// these instead of reaching for policy statics or loading
/// assemblies themselves. WPF-free: pack URIs are strings the
/// caller turns into BitmapImages, so LogicTests cover the
/// contracts headlessly — including that resolving these
/// services and selecting the default pack loads no UHD
/// assembly.
/// </summary>
public interface ICacheCleanupService
{
    CacheCleanupLogic.CacheBudget BudgetFor(
        CacheCleanupLogic.CacheKind kind);

    /// <summary>Eviction plan for one cache (pure; the caller
    /// applies it to its own dictionaries/bitmaps).</summary>
    IReadOnlyList<CacheCleanupLogic.CacheEntry> PlanEvictions(
        IReadOnlyList<CacheCleanupLogic.CacheEntry> entries,
        CacheCleanupLogic.CacheKind kind, DateTime nowUtc);

    /// <summary>Same planner with a caller-adjusted budget
    /// (thumbnail load-time eviction: byte/count only, age is
    /// the timer's job).</summary>
    IReadOnlyList<CacheCleanupLogic.CacheEntry> PlanEvictions(
        IReadOnlyList<CacheCleanupLogic.CacheEntry> entries,
        CacheCleanupLogic.CacheKind kind,
        CacheCleanupLogic.CacheBudget budget, DateTime nowUtc);

    bool ShouldDefer(bool inkActive, bool closing);
    bool ShouldLogRun(long runNumber, int evictions);

    /// <summary>Trim the converted-PPTX disk cache directory
    /// to budget (age/count/bytes, oldest first). Regenerable
    /// files only; call on a background thread. Returns what
    /// was actually deleted. Never throws.</summary>
    (int Evicted, long Bytes) CleanupDiskCache(
        string cacheDir, DateTime nowUtc,
        IReadOnlyCollection<string>? pinnedPaths = null);
}

public sealed class CacheCleanupService : ICacheCleanupService
{
    public CacheCleanupLogic.CacheBudget BudgetFor(
        CacheCleanupLogic.CacheKind kind) =>
        CacheCleanupLogic.BudgetFor(kind);

    public IReadOnlyList<CacheCleanupLogic.CacheEntry> PlanEvictions(
        IReadOnlyList<CacheCleanupLogic.CacheEntry> entries,
        CacheCleanupLogic.CacheKind kind, DateTime nowUtc) =>
        CacheCleanupLogic.PlanEvictions(
            entries, kind, CacheCleanupLogic.BudgetFor(kind),
            nowUtc);

    public IReadOnlyList<CacheCleanupLogic.CacheEntry> PlanEvictions(
        IReadOnlyList<CacheCleanupLogic.CacheEntry> entries,
        CacheCleanupLogic.CacheKind kind,
        CacheCleanupLogic.CacheBudget budget, DateTime nowUtc) =>
        CacheCleanupLogic.PlanEvictions(
            entries, kind, budget, nowUtc);

    public bool ShouldDefer(bool inkActive, bool closing) =>
        CacheCleanupLogic.ShouldDeferCleanup(inkActive, closing);

    public bool ShouldLogRun(long runNumber, int evictions) =>
        CacheCleanupLogic.ShouldLogRun(runNumber, evictions);

    /// <summary>Disk-cache candidates (audit fix): ONLY
    /// files matching the PptxCacheName pattern AnyInk
    /// itself writes — anything else in the directory is
    /// never touched. Pinned: young .tmp (conversion in
    /// flight) and the caller-pinned open decks' cache
    /// files.</summary>
    public static List<CacheCleanupLogic.CacheEntry>
        DiskCacheEntries(
            string cacheDir, DateTime nowUtc,
            IReadOnlyCollection<string>? pinnedPaths)
    {
        var pinned = pinnedPaths == null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(pinnedPaths,
                StringComparer.OrdinalIgnoreCase);
        var entries = new List<CacheCleanupLogic.CacheEntry>();
        foreach (string file in Directory.GetFiles(cacheDir))
        {
            if (!CacheCleanupLogic.IsPptxCacheFileName(file))
                continue;
            try
            {
                var info = new FileInfo(file);
                bool tmp = file.EndsWith(
                    ".tmp", StringComparison.OrdinalIgnoreCase);
                entries.Add(new CacheCleanupLogic.CacheEntry(
                    Id: file,
                    Kind: CacheCleanupLogic.CacheKind.DiskPptx,
                    Bytes: info.Length,
                    LastAccessUtc: info.LastWriteTimeUtc,
                    DistanceFromCurrent: -1,
                    Pinned: pinned.Contains(file)
                        || (tmp && nowUtc - info.LastWriteTimeUtc
                                   < TimeSpan.FromHours(1))));
            }
            catch { /* one unreadable file skips itself */ }
        }
        return entries;
    }

    public (int Evicted, long Bytes) CleanupDiskCache(
        string cacheDir, DateTime nowUtc,
        IReadOnlyCollection<string>? pinnedPaths = null)
    {
        try
        {
            if (!Directory.Exists(cacheDir)) return (0, 0);
            var entries = DiskCacheEntries(
                cacheDir, nowUtc, pinnedPaths);
            var plan = PlanEvictions(
                entries, CacheCleanupLogic.CacheKind.DiskPptx,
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
                catch { /* locked cache file: next run retries */ }
            }
            return (evicted, bytes);
        }
        catch { return (0, 0); }
    }
}

/// <summary>UHD resource pack service: panel-resolution
/// selection + lazy load of AnyInk.Resource.Uhd.dll by name
/// (no compile-time reference, so default startup cannot load
/// it). Every failure falls back to the default pack with
/// identical visuals.</summary>
public interface IUhdResourceService
{
    /// <summary>True once the UHD pack assembly is loaded in
    /// this process (diagnostics proof of laziness).</summary>
    bool IsLoaded { get; }
    bool LoadFailed { get; }
    bool IsUhdPanel(int panelWidthPx, int panelHeightPx);

    /// <summary>Load the pack iff the panel is UHD. Returns
    /// IsLoaded. Call deferred/idle, never on the writing or
    /// startup path. Never throws.</summary>
    bool EnsureForPanel(int panelWidthPx, int panelHeightPx);

    /// <summary>Pack URI for an asset: UHD form only for a
    /// large asset on a UHD panel with the pack loaded,
    /// otherwise the exact default-pack URI as before.</summary>
    string AssetUriString(
        string fileName, int panelWidthPx, int panelHeightPx);
    string LogoUriString(
        bool dark, int panelWidthPx, int panelHeightPx);
}

public sealed class UhdResourceService : IUhdResourceService
{
    private readonly object _gate = new();
    private bool _loaded;
    private bool _failed;

    public bool IsLoaded
    {
        get { lock (_gate) return _loaded; }
    }

    public bool LoadFailed
    {
        get { lock (_gate) return _failed; }
    }

    public bool IsUhdPanel(int panelWidthPx, int panelHeightPx) =>
        UhdResourceLogic.IsUhdPanel(panelWidthPx, panelHeightPx);

    public bool EnsureForPanel(int panelWidthPx, int panelHeightPx)
    {
        lock (_gate)
        {
            if (!UhdResourceLogic.ShouldLoadUhdPack(
                    panelWidthPx, panelHeightPx, _loaded, _failed))
                return _loaded;
            try
            {
                Assembly asm = LoadAssembly();
                Type? pack = asm.GetType(
                    UhdResourceLogic.PackTypeName);
                int contract = pack?
                    .GetField("ContractVersion",
                        BindingFlags.Public | BindingFlags.Static)?
                    .GetRawConstantValue() is int c ? c : -1;
                if (pack == null
                    || contract != UhdResourceLogic.ContractVersion)
                {
                    _failed = true;
                    return false;
                }
                _loaded = true;
                return true;
            }
            catch
            {
                // Missing/mismatched pack: default resources,
                // identical visuals, no retry this session.
                _failed = true;
                return false;
            }
        }
    }

    private static Assembly LoadAssembly()
    {
        // Portable single-file: the DLL is inside the bundle
        // and loadable by simple name. Installed layout: it
        // sits beside AnyInk.exe and deps.json resolves it.
        try
        {
            return Assembly.Load(
                new AssemblyName(UhdResourceLogic.UhdAssemblyName));
        }
        catch (Exception ex) when (
            ex is FileNotFoundException or FileLoadException
                or BadImageFormatException)
        {
            string beside = Path.Combine(
                AppContext.BaseDirectory,
                UhdResourceLogic.UhdDllFileName);
            if (!File.Exists(beside)) throw;
            return AssemblyLoadContext.Default
                .LoadFromAssemblyPath(beside);
        }
    }

    public string AssetUriString(
        string fileName, int panelWidthPx, int panelHeightPx) =>
        UhdResourceLogic.AssetUriString(fileName,
            UhdResourceLogic.UseUhdPack(
                fileName, panelWidthPx, panelHeightPx, IsLoaded));

    public string LogoUriString(
        bool dark, int panelWidthPx, int panelHeightPx) =>
        AssetUriString(dark ? "logo-dark.png" : "logo.png",
                       panelWidthPx, panelHeightPx);
}

/// <summary>Item-4 registrations (lazy factories; resolving
/// constructs only these small adapters, loads no pack).</summary>
public static class FoundationCacheDefaults
{
    public static void Register(IServiceRegistry registry)
    {
        registry.Register<ICacheCleanupService>(
            () => new CacheCleanupService());
        registry.Register<IUhdResourceService>(
            () => new UhdResourceService());
    }
}
