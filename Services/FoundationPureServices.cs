using System.IO;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Foundation;

/// <summary>
/// Foundation services whose implementations are WPF-free
/// (item 3): settings, session, autosave, project file,
/// update, diagnostics, clipboard/selection and app cache.
/// Interfaces + forwarding adapters live in
/// AnyInk.Platform.dll; adapters add no logic, so every file
/// format, path, retry and message is identical to the static
/// stores they replace. Pure enough for LogicTests to cover
/// the contracts with fakes and temp folders.
/// </summary>
public interface ISettingsService
{
    InkSettings LoadInkSettings();
    void SaveInkSettings(InkSettings settings);
    List<string> LoadRecentColors();
    void SaveRecentColors(IReadOnlyList<string> colors);
    bool LoadClockEnabled();
    void SaveClockEnabled(bool enabled);
}

public sealed class SettingsService : ISettingsService
{
    public InkSettings LoadInkSettings() => InkSettingsStore.Load();
    public void SaveInkSettings(InkSettings settings) =>
        InkSettingsStore.Save(settings);
    public List<string> LoadRecentColors() =>
        RecentColorsStore.Load();
    public void SaveRecentColors(IReadOnlyList<string> colors) =>
        RecentColorsStore.Save(colors);
    public bool LoadClockEnabled() => ClockStore.Load();
    public void SaveClockEnabled(bool enabled) =>
        ClockStore.Save(enabled);
}

/// <summary>Session journal service: open tabs + recovery
/// decision, behind an interface for the library/tabs code.</summary>
public interface ISessionService
{
    SessionData? Load();
    void Save(SessionData data);
    string TabKey(SessionTab? tab);
    bool IsBlankSyntheticPath(string? path);
    List<SessionTab> RestorableTabs(SessionData? data);
    bool NeedsRecovery(SessionData? data);
    bool ShouldRestoreAfterUpdate(SessionData? data);
}

public sealed class SessionService : ISessionService
{
    public SessionData? Load() => SessionStore.Load();
    public void Save(SessionData data) => SessionStore.Save(data);
    public string TabKey(SessionTab? tab) =>
        SessionStore.TabKey(tab);
    public bool IsBlankSyntheticPath(string? path) =>
        SessionStore.IsBlankSyntheticPath(path);
    public List<SessionTab> RestorableTabs(SessionData? data) =>
        SessionStore.RestorableTabs(data);
    public bool NeedsRecovery(SessionData? data) =>
        SessionStore.NeedsRecovery(data);
    public bool ShouldRestoreAfterUpdate(SessionData? data) =>
        SessionStore.ShouldRestoreAfterUpdate(data);
}

/// <summary>Autosave service: annotation snapshots keyed by
/// source identity, page images and existence badges. The
/// atomic write/.bak/fallback/retry behaviour stays inside
/// AnnotationStore, untouched.</summary>
public interface IAutosaveService
{
    LoadedAnnotations LoadDocument(
        string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)>
            originalSizes);
    bool TryLoadDocument(
        string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)>
            originalSizes,
        out LoadedAnnotations loaded);
    bool Save(string sourcePath,
              IReadOnlyCollection<Stroke> strokes,
              IReadOnlyList<PageEntry>? pages,
              int originalCount);
    bool HasAnnotations(string sourcePath);
    bool HasAutosaveFile(string sourcePath);
    string SavePageImage(string sourcePath, string pageId,
                         byte[] pngBytes);
    string? PageImagePath(string sourcePath, PageEntry entry);
    string? FindImageFile(string? name);
    string PageImagesDir(string sourcePath);
}

public sealed class AutosaveService : IAutosaveService
{
    public LoadedAnnotations LoadDocument(
        string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)>
            originalSizes) =>
        AnnotationStore.LoadDocument(sourcePath, originalSizes);
    public bool TryLoadDocument(
        string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)>
            originalSizes,
        out LoadedAnnotations loaded) =>
        AnnotationStore.TryLoadDocument(sourcePath, originalSizes,
                                        out loaded);
    public bool Save(string sourcePath,
                     IReadOnlyCollection<Stroke> strokes,
                     IReadOnlyList<PageEntry>? pages,
                     int originalCount) =>
        AnnotationStore.Save(sourcePath, strokes, pages,
                             originalCount);
    public bool HasAnnotations(string sourcePath) =>
        AnnotationStore.HasAnnotations(sourcePath);
    public bool HasAutosaveFile(string sourcePath) =>
        AnnotationStore.HasAutosaveFile(sourcePath);
    public string SavePageImage(string sourcePath, string pageId,
                                byte[] pngBytes) =>
        AnnotationStore.SavePageImage(sourcePath, pageId,
                                      pngBytes);
    public string? PageImagePath(string sourcePath,
                                 PageEntry entry) =>
        AnnotationStore.PageImagePath(sourcePath, entry);
    public string? FindImageFile(string? name) =>
        AnnotationStore.FindImageFile(name);
    public string PageImagesDir(string sourcePath) =>
        AnnotationStore.PageImagesDir(sourcePath);
}

/// <summary>.ink project-file service: save/load/is-project
/// behind an interface for the tabs code. Format untouched.</summary>
public interface IProjectFileService
{
    string Extension { get; }
    bool IsProjectPath(string? path);
    void Save(string path, ProjectData data);
    ProjectData Load(
        string path,
        Func<ProjectManifest, byte[],
             IReadOnlyList<(double WidthPt, double HeightPt)>>
            sizesFor);
}

public sealed class ProjectFileService : IProjectFileService
{
    public string Extension => ProjectFile.Extension;
    public bool IsProjectPath(string? path) =>
        ProjectFile.IsProjectPath(path);
    public void Save(string path, ProjectData data) =>
        ProjectFile.Save(path, data);
    public ProjectData Load(
        string path,
        Func<ProjectManifest, byte[],
             IReadOnlyList<(double WidthPt, double HeightPt)>>
            sizesFor) =>
        ProjectFile.Load(path, sizesFor);
}

/// <summary>Update service: check/download/dismiss/apply-args
/// behind an interface for the About/update UI. The shell's
/// apply-update helper entry stays a direct static call in
/// App (it runs before composition, in a helper process).</summary>
public interface IUpdateService
{
    AppVersion CurrentVersion { get; }
    string AppDataDir { get; }
    string UpdatesDir { get; }
    string ReleasesPageUrl { get; }
    Task<UpdateCheckResult> CheckAsync(
        CancellationToken ct = default);
    Task<string> DownloadAsync(UpdateInfo info,
                               string updatesDir,
                               IProgress<int>? progress,
                               CancellationToken ct);
    AppVersion? LoadDismissedVersion(string? appDataDir);
    void SaveDismissedVersion(string? appDataDir,
                              AppVersion? version);
    bool ShouldShowBanner(UpdateInfo? info,
                          AppVersion? current,
                          AppVersion? dismissed);
    string FailureMessage(UpdateFailureKind kind);
    int CleanupStaleDownloads(string updatesDir,
                              AppVersion current);
    bool IsMzFile(string path);
    bool Sha256MatchesFile(string path, string? expectedDigest);
    string[] BuildApplyUpdateArguments(
        int processId, string targetExe, string downloadedExe,
        string? sha256Digest, string? relaunchArgument);
}

public sealed class UpdateServiceAdapter : IUpdateService
{
    public AppVersion CurrentVersion =>
        UpdateService.CurrentVersion;
    public string AppDataDir => UpdateService.AppDataDir;
    public string UpdatesDir => UpdateService.UpdatesDir;
    public string ReleasesPageUrl =>
        UpdateService.ReleasesPageUrl;
    public Task<UpdateCheckResult> CheckAsync(
        CancellationToken ct = default) =>
        UpdateService.CheckAsync(ct);
    public Task<string> DownloadAsync(UpdateInfo info,
                                      string updatesDir,
                                      IProgress<int>? progress,
                                      CancellationToken ct) =>
        UpdateService.DownloadAsync(info, updatesDir, progress,
                                    ct);
    public AppVersion? LoadDismissedVersion(
        string? appDataDir) =>
        UpdateService.LoadDismissedVersion(appDataDir);
    public void SaveDismissedVersion(string? appDataDir,
                                     AppVersion? version) =>
        UpdateService.SaveDismissedVersion(appDataDir, version);
    public bool ShouldShowBanner(UpdateInfo? info,
                                 AppVersion? current,
                                 AppVersion? dismissed) =>
        UpdateService.ShouldShowBanner(info, current, dismissed);
    public string FailureMessage(UpdateFailureKind kind) =>
        UpdateService.FailureMessage(kind);
    public int CleanupStaleDownloads(string updatesDir,
                                     AppVersion current) =>
        UpdateService.CleanupStaleDownloads(updatesDir, current);
    public bool IsMzFile(string path) =>
        UpdateService.IsMzFile(path);
    public bool Sha256MatchesFile(string path,
                                  string? expectedDigest) =>
        UpdateService.Sha256MatchesFile(path, expectedDigest);
    public string[] BuildApplyUpdateArguments(
        int processId, string targetExe, string downloadedExe,
        string? sha256Digest, string? relaunchArgument) =>
        UpdateService.BuildApplyUpdateArguments(processId,
            targetExe, downloadedExe, sha256Digest,
            relaunchArgument);
}

/// <summary>Diagnostics service: buffered diagnostics log +
/// error log behind one interface. Consumers cache the
/// resolved service, so per-frame counter calls are one
/// virtual dispatch into the same counter code — no strings,
/// no I/O, exactly as the static calls behaved.</summary>
public interface IDiagnosticsService
{
    bool Enabled { get; set; }
    void Start(string profileDescribe);
    void Activate();
    void Phase(bool startup, string name, double ms);
    void Log(string kind, string detail);
    void Info(string context, string detail);
    void Artefact(ToolArtefact kind, string detail);
    void Autosave(bool ok, double ms, int strokes,
                  string context);
    void PptxConversion(string detail);
    void Flush(bool final = false);
    void Shutdown();
    void AppendError(Exception? ex, string? context = null);
    void AppendInfo(string message, string? context = null);
    void AppendInfoLazy(Func<string> messageFactory,
                        string? context = null);
    void RecordFrame(double frameMs, bool inkActive);
    void ShapeSample();
    void ShapePainted();
    void ShapeRecognized();
    void EraserSample(int queueDepth);
    void EraserProcessed(double ms, int queueDepth);
    void SliderDragStart();
    void SliderMove();
    void SliderCommit();
    void ArtefactCount(ToolArtefact kind);
    void ShapeSession(string kind, bool intelligent,
                      int samples, int paints, int points,
                      double durationMs);
    void StrokeSession(string pen, double width,
                       double meanEffWidth, double meanPressure,
                       double minPressure, int points);
    void ToolPress(string button, string source,
                   double applyMs, bool applied);
    void Error(string context, string detail);
    // Item 5: memory/CPU samples + pressure events for the
    // diagnostics summary; frame p95 rides the sample line.
    void RecordResource(
        MemoryPressureLogic.ResourceSample sample,
        MemoryPressureLogic.PressureLevel level);
    void RecordPressureEvent(
        bool episodeStarted, bool shed, bool warning,
        bool recovered, int shedEntries, long shedBytes);
    double FrameP95Ms { get; }
}

public sealed class DiagnosticsService : IDiagnosticsService
{
    public bool Enabled
    {
        get => DiagnosticsLog.Enabled;
        set => DiagnosticsLog.Enabled = value;
    }
    public void Start(string profileDescribe) =>
        DiagnosticsLog.Start(profileDescribe);
    public void Activate() => DiagnosticsLog.Activate();
    public void Phase(bool startup, string name, double ms) =>
        DiagnosticsLog.Phase(startup, name, ms);
    public void Log(string kind, string detail) =>
        DiagnosticsLog.Log(kind, detail);
    public void Info(string context, string detail) =>
        DiagnosticsLog.Info(context, detail);
    public void Artefact(ToolArtefact kind, string detail) =>
        DiagnosticsLog.Artefact(kind, detail);
    public void Autosave(bool ok, double ms, int strokes,
                         string context) =>
        DiagnosticsLog.Autosave(ok, ms, strokes, context);
    public void PptxConversion(string detail) =>
        DiagnosticsLog.PptxConversion(detail);
    public void Flush(bool final = false) =>
        DiagnosticsLog.Flush(final);
    public void Shutdown() => DiagnosticsLog.Shutdown();
    public void AppendError(Exception? ex,
                            string? context = null) =>
        ErrorLog.Append(ex, context);
    public void AppendInfo(string message,
                           string? context = null) =>
        ErrorLog.AppendInfo(message, context);
    public void AppendInfoLazy(Func<string> messageFactory,
                               string? context = null) =>
        ErrorLog.AppendInfoLazy(messageFactory, context);
    public void RecordFrame(double frameMs, bool inkActive) =>
        DiagnosticsLog.RecordFrame(frameMs, inkActive);
    public void ShapeSample() => DiagnosticsLog.ShapeSample();
    public void ShapePainted() => DiagnosticsLog.ShapePainted();
    public void ShapeRecognized() =>
        DiagnosticsLog.ShapeRecognized();
    public void EraserSample(int queueDepth) =>
        DiagnosticsLog.EraserSample(queueDepth);
    public void EraserProcessed(double ms, int queueDepth) =>
        DiagnosticsLog.EraserProcessed(ms, queueDepth);
    public void SliderDragStart() =>
        DiagnosticsLog.SliderDragStart();
    public void SliderMove() => DiagnosticsLog.SliderMove();
    public void SliderCommit() => DiagnosticsLog.SliderCommit();
    public void ArtefactCount(ToolArtefact kind) =>
        DiagnosticsLog.ArtefactCount(kind);
    public void ShapeSession(string kind, bool intelligent,
                             int samples, int paints,
                             int points, double durationMs) =>
        DiagnosticsLog.ShapeSession(kind, intelligent, samples,
                                    paints, points, durationMs);
    public void StrokeSession(string pen, double width,
                              double meanEffWidth,
                              double meanPressure,
                              double minPressure, int points) =>
        DiagnosticsLog.StrokeSession(pen, width, meanEffWidth,
                                     meanPressure, minPressure,
                                     points);
    public void ToolPress(string button, string source,
                          double applyMs, bool applied) =>
        DiagnosticsLog.ToolPress(button, source, applyMs,
                                 applied);
    public void Error(string context, string detail) =>
        DiagnosticsLog.Error(context, detail);
    public void RecordResource(
        MemoryPressureLogic.ResourceSample sample,
        MemoryPressureLogic.PressureLevel level) =>
        DiagnosticsLog.RecordResource(sample, level);
    public void RecordPressureEvent(
        bool episodeStarted, bool shed, bool warning,
        bool recovered, int shedEntries, long shedBytes) =>
        DiagnosticsLog.RecordPressureEvent(
            episodeStarted, shed, warning, recovered,
            shedEntries, shedBytes);
    public double FrameP95Ms => DiagnosticsLog.FrameP95Ms;
}

/// <summary>Clipboard/selection service: the internal ink
/// clipboard (deep clones, cascade paste) as a registered
/// singleton, so copy survives page/tab switches exactly as
/// the window-owned module did.</summary>
public interface IClipboardService
{
    bool HasInk { get; }
    int Count { get; }
    int Copy(IEnumerable<Stroke> selection, string sourceKey);
    void Clear();
    List<Stroke> Paste(string targetKey, double pageWidthPt,
                       double pageHeightPt);
}

public sealed class ClipboardService : IClipboardService
{
    private readonly ClipboardModule _module = new();
    public bool HasInk => _module.HasInk;
    public int Count => _module.Count;
    public int Copy(IEnumerable<Stroke> selection,
                    string sourceKey) =>
        _module.Copy(selection, sourceKey);
    public void Clear() => _module.Clear();
    public List<Stroke> Paste(string targetKey,
                              double pageWidthPt,
                              double pageHeightPt) =>
        _module.Paste(targetKey, pageWidthPt, pageHeightPt);
}

/// <summary>App-data/cache locations service: the one place
/// consumers ask for AppData/cache/annotation folders and the
/// converted-deck cache path, instead of reaching into
/// AnnotationStore statics. Paths identical to before.</summary>
public interface IAppCacheService
{
    string AppDataDir { get; }
    string CacheDir { get; }
    string AnnotationsDir { get; }
    string PptxCachePath(string fullPath, long size,
                         long mtimeTicks, bool weakPc);
}

public sealed class AppCacheService : IAppCacheService
{
    public string AppDataDir => AnnotationStore.AppDataDir;
    public string CacheDir => AnnotationStore.CacheDir;
    public string AnnotationsDir => AnnotationStore.AnnotationsDir;
    public string PptxCachePath(string fullPath, long size,
                                long mtimeTicks, bool weakPc) =>
        Path.Combine(AnnotationStore.CacheDir,
            OpenSpeedLogic.PptxCacheName(fullPath, size,
                                         mtimeTicks, weakPc));
}

/// <summary>WPF-free Platform registrations (lazy factories).</summary>
public static class FoundationPurePlatformDefaults
{
    public static void Register(IServiceRegistry registry)
    {
        registry.Register<ISettingsService>(
            () => new SettingsService());
        registry.Register<ISessionService>(
            () => new SessionService());
        registry.Register<IAutosaveService>(
            () => new AutosaveService());
        registry.Register<IProjectFileService>(
            () => new ProjectFileService());
        registry.Register<IUpdateService>(
            () => new UpdateServiceAdapter());
        registry.Register<IDiagnosticsService>(
            () => new DiagnosticsService());
        registry.Register<IClipboardService>(
            () => new ClipboardService());
        registry.Register<IAppCacheService>(
            () => new AppCacheService());
        // Item 4: timer cache cleanup + UHD resource pack.
        FoundationCacheDefaults.Register(registry);
        // Item 5: memory/CPU sampling + pressure handling.
        FoundationMemoryDefaults.Register(registry);
    }
}
