using System.Windows.Media;
using System.Windows.Media.Imaging;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Foundation;

/// <summary>
/// Foundation services with WPF types (item 3), in
/// AnyInk.Platform.dll: document, export, PPTX conversion,
/// backend worker, graphics and shell integration, plus the
/// composition root. Adapters only forward to the existing
/// static services — rendering, export bytes, worker protocol
/// and update behaviour are identical. Lazy modules stay lazy:
/// resolving IPptxConversionService constructs only this
/// adapter; AnyInk.Pptx.dll loads on the first ConvertToPdf,
/// and nothing here references ScreenUi or SubjectShapes.
/// </summary>
public interface IDocumentService
{
    bool IsSupported(string path);
    OpenDocument OpenPdf(string sourcePath, byte[] pdfBytes,
                         string displayName);
    OpenDocument CreateBlankLandscape();
    OpenDocument CreateBlankLandscape(string? sourcePath);
    OpenDocument OpenPptx(string path, string displayName);
    OpenDocument OpenImage(string path);
    OpenDocument OpenImageBytes(string sourcePath, byte[] bytes,
                                string displayName);
    BitmapSource RenderPage(OpenDocument doc, int page, int dpi,
                            bool background = false);
    BitmapSource RenderEntry(OpenDocument doc, PageEntry entry,
                             int dpi, bool background = false);
    string SampleBackgroundColor(BitmapSource? bitmap);
}

public sealed class DocumentServiceAdapter : IDocumentService
{
    public bool IsSupported(string path) =>
        DocumentService.IsSupported(path);
    public OpenDocument OpenPdf(string sourcePath, byte[] pdfBytes,
                                string displayName) =>
        DocumentService.OpenPdf(sourcePath, pdfBytes, displayName);
    public OpenDocument CreateBlankLandscape() =>
        DocumentService.CreateBlankLandscape();
    public OpenDocument CreateBlankLandscape(string? sourcePath) =>
        DocumentService.CreateBlankLandscape(sourcePath);
    public OpenDocument OpenPptx(string path, string displayName) =>
        DocumentService.OpenPptx(path, displayName);
    public OpenDocument OpenImage(string path) =>
        DocumentService.OpenImage(path);
    public OpenDocument OpenImageBytes(string sourcePath,
                                       byte[] bytes,
                                       string displayName) =>
        DocumentService.OpenImageBytes(sourcePath, bytes,
                                       displayName);
    public BitmapSource RenderPage(OpenDocument doc, int page,
                                   int dpi,
                                   bool background = false) =>
        DocumentService.RenderPage(doc, page, dpi, background);
    public BitmapSource RenderEntry(OpenDocument doc,
                                    PageEntry entry, int dpi,
                                    bool background = false) =>
        DocumentService.RenderEntry(doc, entry, dpi, background);
    public string SampleBackgroundColor(BitmapSource? bitmap) =>
        DocumentService.SampleBackgroundColor(bitmap);
}

/// <summary>Export service: annotated PDF/PNG + STA runner +
/// committed-stroke drawing for the screen overlay.</summary>
public interface IExportService
{
    void ExportPdf(OpenDocument doc,
                   IReadOnlyList<PageEntry> pages,
                   IReadOnlyCollection<Stroke> strokes,
                   string outputPath);
    void ExportPagePng(OpenDocument doc, PageEntry entry,
                       IReadOnlyCollection<Stroke> strokes,
                       string outputPath, int dpi = 200);
    void RunOnSta(Action work);
    T RunOnSta<T>(Func<T> work);
    void DrawStrokeWpf(DrawingContext dc, Stroke stroke,
                       double scale);
    (byte A, byte R, byte G, byte B) ParseColor(string hex);
    StreamGeometry SmoothRibbonGeometry(
        IReadOnlyList<(double X, double Y)> outline,
        double scale = 1.0);
    StreamGeometry SmoothOpenRibbonGeometry(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights);
}

public sealed class ExportServiceAdapter : IExportService
{
    public void ExportPdf(OpenDocument doc,
                          IReadOnlyList<PageEntry> pages,
                          IReadOnlyCollection<Stroke> strokes,
                          string outputPath) =>
        ExportService.ExportPdf(doc, pages, strokes, outputPath);
    public void ExportPagePng(OpenDocument doc, PageEntry entry,
                              IReadOnlyCollection<Stroke> strokes,
                              string outputPath, int dpi = 200) =>
        ExportService.ExportPagePng(doc, entry, strokes,
                                    outputPath, dpi);
    public void RunOnSta(Action work) =>
        ExportService.RunOnSta(work);
    public T RunOnSta<T>(Func<T> work) =>
        ExportService.RunOnSta(work);
    public void DrawStrokeWpf(DrawingContext dc, Stroke stroke,
                              double scale) =>
        ExportService.DrawStrokeWpf(dc, stroke, scale);
    public (byte A, byte R, byte G, byte B) ParseColor(
        string hex) => ExportService.ParseColor(hex);
    public StreamGeometry SmoothRibbonGeometry(
        IReadOnlyList<(double X, double Y)> outline,
        double scale = 1.0) =>
        ExportService.SmoothRibbonGeometry(outline, scale);
    public StreamGeometry SmoothOpenRibbonGeometry(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights) =>
        ExportService.SmoothOpenRibbonGeometry(lefts, rights);
}

/// <summary>PPTX conversion service: the lazy
/// AnyInk.Pptx.dll boundary. IsLoaded proves laziness in
/// diagnostics; ConvertToPdf is the only call that loads it.</summary>
public interface IPptxConversionService
{
    bool IsLoaded { get; }
    PptxConversionResult ConvertToPdf(string path, bool weakPc);
}

public sealed class PptxConversionService
    : IPptxConversionService
{
    public bool IsLoaded => PptxDllLoader.IsLoaded;
    public PptxConversionResult ConvertToPdf(string path,
                                             bool weakPc) =>
        PptxDllLoader.ConvertToPdf(path, weakPc);
}

/// <summary>Backend worker service: heavy autosave/export/
/// PPTX jobs in the worker process, with in-process fallback
/// owned by the caller exactly as before. Worker-process
/// entry points (TryParseWorkerArgs/RunWorker) stay direct in
/// App: they run before composition in the helper process.</summary>
public interface IBackendWorkerService
{
    void WarmUp(int delayMs = 0);
    bool TryAutosave(string sourcePath,
                     IReadOnlyCollection<Stroke> strokes,
                     IReadOnlyList<PageEntry>? pages,
                     int originalCount);
    bool TryExportPdf(OpenDocument doc,
                      IReadOnlyList<PageEntry> pages,
                      IReadOnlyCollection<Stroke> strokes,
                      string outputPath);
    (byte[] PdfBytes, int Slides, int Animations,
     bool Cacheable, int FailedSlides, int BlankSlides,
     int ShapesTotal, int ShapesDrawn, int ShapesHidden,
     int ShapesFailed)? TryConvertPptx(string path, bool weakPc);
    void Shutdown();
}

public sealed class BackendWorkerService
    : IBackendWorkerService
{
    public void WarmUp(int delayMs = 0) =>
        BackendWorker.WarmUp(delayMs);
    public bool TryAutosave(string sourcePath,
                            IReadOnlyCollection<Stroke> strokes,
                            IReadOnlyList<PageEntry>? pages,
                            int originalCount) =>
        BackendWorker.TryAutosave(sourcePath, strokes, pages,
                                  originalCount);
    public bool TryExportPdf(OpenDocument doc,
                             IReadOnlyList<PageEntry> pages,
                             IReadOnlyCollection<Stroke> strokes,
                             string outputPath) =>
        BackendWorker.TryExportPdf(doc, pages, strokes,
                                   outputPath);
    public (byte[] PdfBytes, int Slides, int Animations,
            bool Cacheable, int FailedSlides, int BlankSlides,
            int ShapesTotal, int ShapesDrawn, int ShapesHidden,
            int ShapesFailed)? TryConvertPptx(string path,
                                              bool weakPc) =>
        BackendWorker.TryConvertPptx(path, weakPc);
    public void Shutdown() => BackendWorker.Shutdown();
}

/// <summary>Graphics/hardware service: render tier + the
/// one-path hardware profile (item 1: profile informs budgets
/// and diagnostics; it never selects a different quality
/// path for writing/erasing).</summary>
public interface IGraphicsService
{
    int Tier { get; }
    HardwareProfile Profile { get; }
    string Label { get; }
    string Describe();
    void ApplyGcSafetyLimit();
}

public sealed class GraphicsService : IGraphicsService
{
    public int Tier => GraphicsInfo.Tier;
    public HardwareProfile Profile => GraphicsInfo.Profile;
    public string Label => GraphicsInfo.Label;
    public string Describe() => GraphicsInfo.Describe();
    public void ApplyGcSafetyLimit() =>
        GraphicsInfo.ApplyGcSafetyLimit();
}

/// <summary>Shell integration service: desktop shortcut +
/// PDF Open-with registration behind an interface.</summary>
public interface IShellIntegrationService
{
    string ExePath { get; }
    string ShortcutPath { get; }
    bool ShortcutExists { get; }
    void CreateDesktopShortcut();
    void RegisterPdfOpenWith();
    void OpenDefaultAppsSettings();
}

public sealed class ShellIntegrationService
    : IShellIntegrationService
{
    public string ExePath => ShellIntegration.ExePath;
    public string ShortcutPath => ShellIntegration.ShortcutPath;
    public bool ShortcutExists => ShellIntegration.ShortcutExists;
    public void CreateDesktopShortcut() =>
        ShellIntegration.CreateDesktopShortcut();
    public void RegisterPdfOpenWith() =>
        ShellIntegration.RegisterPdfOpenWith();
    public void OpenDefaultAppsSettings() =>
        ShellIntegration.OpenDefaultAppsSettings();
}

/// <summary>
/// Composition root (shell/Platform): registers every
/// Foundation service as a lazy factory and installs the
/// registry process-wide. Called once from App.OnStartup
/// before any window exists; registration itself constructs
/// nothing, does no I/O and loads no lazy module
/// (PPTX/SubjectShapes/ScreenUi). The gesture-block service
/// is registered by the shell right after this, because its
/// implementation lives in AnyInk.WindowsInput.dll, which
/// Platform cannot reference.
/// </summary>
public static class FoundationComposition
{
    public static IServiceRegistry RegisterAll()
    {
        var registry = new ServiceRegistry();
        FoundationPureDefaults.Register(registry);
        FoundationPurePlatformDefaults.Register(registry);
        registry.Register<IDocumentService>(
            () => new DocumentServiceAdapter());
        registry.Register<IExportService>(
            () => new ExportServiceAdapter());
        registry.Register<IPptxConversionService>(
            () => new PptxConversionService());
        registry.Register<IBackendWorkerService>(
            () => new BackendWorkerService());
        registry.Register<IGraphicsService>(
            () => new GraphicsService());
        registry.Register<IShellIntegrationService>(
            () => new ShellIntegrationService());
        // Foundation completion: 32 interfaces total.
        registry.Register<ID3DInkService>(
            () => new D3DInkService());
        registry.Register<IPluginModuleService>(
            () => new PluginModuleService());
        registry.Register<IRawHidPalmService>(
            () => new RawHidPalmService());
        registry.Register<IThemeService>(
            () => new ThemeService());
        registry.Register<IClockService>(
            () => new ClockService());
        registry.Register<IPageNavigationService>(
            () => new PageNavigationService());
        AnyInkServices.Install(registry);
        return registry;
    }
}
