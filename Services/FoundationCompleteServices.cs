using AhsAnnotate.Foundation;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>
/// Foundation completion (2026-12-27, AhsAn: 30+ real
/// interfaces, none partial): six more service interfaces,
/// each with a real adapter over the existing implementation
/// and a migrated consumer — D3D ink surface policy (page
/// canvas), plug-in feature modules (Settings), raw HID palm
/// decision (main window / page canvas), theme (theme
/// application), clock overlay persistence (settings), page
/// navigation policy (slider/wheel). With these the registry
/// carries 32 interfaces. Adapters forward unchanged;
/// behaviour is identical to the direct calls they replace.
/// </summary>
public interface ID3DInkService
{
    (D3DInkLogic.InkSurfaceMode Mode,
     D3DInkLogic.FallbackReason Reason)
        Decide(bool enabledInSettings, int renderTier,
               bool deviceFailed, bool multiTouchActive,
               bool screenOverlay = false);
    (int PixelWidth, int PixelHeight, double EffectiveScale)
        SurfaceSize(double dipWidth, double dipHeight,
                    double dpiScale);
}

public sealed class D3DInkService : ID3DInkService
{
    public (D3DInkLogic.InkSurfaceMode,
            D3DInkLogic.FallbackReason)
        Decide(bool enabledInSettings, int renderTier,
               bool deviceFailed, bool multiTouchActive,
               bool screenOverlay = false) =>
        D3DInkLogic.Decide(enabledInSettings, renderTier,
                           deviceFailed, multiTouchActive,
                           screenOverlay);

    public (int, int, double) SurfaceSize(
        double dipWidth, double dipHeight, double dpiScale) =>
        D3DInkLogic.SurfaceSize(dipWidth, dipHeight, dpiScale);
}

/// <summary>Plug-in feature modules: discovery, enable/disable
/// and feature registration without touching core code.
/// Broken/missing modules are entries with an error, never a
/// crash. Settings lists Modules and toggles SetEnabled.</summary>
public interface IPluginModuleService
{
    IReadOnlyList<PluginModuleInfo> Modules { get; }
    /// <summary>False until the first background discovery
    /// completes; shell gates treat built-ins as
    /// default-enabled until then.</summary>
    bool Discovered { get; }
    /// <summary>Persisted lists as the host holds them
    /// (absent/broken ids preserved): settings saves write
    /// these back verbatim, never a recomputed subset.</summary>
    IReadOnlyList<string> DisabledIds { get; }
    IReadOnlyList<string> ConsentedIds { get; }
    event Action? ModulesChanged;
    void Discover();
    bool SetEnabled(string moduleId, bool enabled);
    bool IsEnabled(string moduleId);
    IReadOnlyList<PluginFeature> EnabledFeatures();
}

public sealed class PluginModuleService : IPluginModuleService
{
    private readonly PluginModuleHost _host;

    public PluginModuleService()
    {
        _host = new PluginModuleHost(
            log: (kind, detail) =>
                DiagnosticsLog.Log(kind, detail),
            loadDisabledIds: () =>
                InkSettingsStore.Load().DisabledPluginModules,
            saveDisabledIds: ids =>
            {
                var settings = InkSettingsStore.Load();
                settings.DisabledPluginModules = ids.ToList();
                InkSettingsStore.Save(settings);
            },
            loadConsents: () =>
                InkSettingsStore.Load().ConsentedPluginModules,
            saveConsents: keys =>
            {
                var settings = InkSettingsStore.Load();
                settings.ConsentedPluginModules = keys.ToList();
                InkSettingsStore.Save(settings);
            });
    }

    public IReadOnlyList<PluginModuleInfo> Modules =>
        _host.Modules;
    public bool Discovered => _host.Discovered;
    public IReadOnlyList<string> DisabledIds => _host.DisabledIds;
    public IReadOnlyList<string> ConsentedIds =>
        _host.ConsentedIds;
    public event Action? ModulesChanged
    {
        add => _host.ModulesChanged += value;
        remove => _host.ModulesChanged -= value;
    }
    public void Discover() => _host.Discover();
    public bool SetEnabled(string moduleId, bool enabled) =>
        _host.SetEnabled(moduleId, enabled);
    public bool IsEnabled(string moduleId) =>
        _host.IsEnabled(moduleId);
    public IReadOnlyList<PluginFeature> EnabledFeatures() =>
        _host.EnabledFeatures();
}

/// <summary>Raw HID palm decision: board-type auto-decision
/// and big-touch thresholds behind one interface; the reader
/// (WindowsInput) and the canvas consume the decision, the
/// cluster fallback stays when the board kind is uncertain.</summary>
public interface IRawHidPalmService
{
    BoardKind DecideBoardKind(
        BoardTypeMode mode, string? deviceName,
        int widthLogicalMax, int heightLogicalMax,
        double observedMaxWidth);
    bool IsPalm(BoardKind kind, double width, double height);
    double EraserCursorWidth { get; }
    double EraserCursorHeight { get; }
}

public sealed class RawHidPalmService : IRawHidPalmService
{
    public BoardKind DecideBoardKind(
        BoardTypeMode mode, string? deviceName,
        int widthLogicalMax, int heightLogicalMax,
        double observedMaxWidth) =>
        RawHidPalmLogic.DecideBoardKind(
            mode, deviceName, widthLogicalMax,
            heightLogicalMax, observedMaxWidth);

    public bool IsPalm(BoardKind kind, double width,
                       double height) =>
        RawHidPalmLogic.IsPalm(kind, width, height);

    public double EraserCursorWidth =>
        PalmFormulaModule.EraserCursorWidth;
    public double EraserCursorHeight =>
        PalmFormulaModule.EraserCursorHeight;
}

/// <summary>Theme rules (Light/Dark/System) behind an
/// interface; WPF brush application stays in the window.</summary>
public interface IThemeService
{
    ThemeMode Parse(string? value);
    bool IsDark(ThemeMode mode, bool systemDark);
    IReadOnlyDictionary<string, string> Palette(bool dark);
}

public sealed class ThemeService : IThemeService
{
    public ThemeMode Parse(string? value) =>
        ThemeModule.Parse(value);
    public bool IsDark(ThemeMode mode, bool systemDark) =>
        ThemeModule.IsDark(mode, systemDark);
    public IReadOnlyDictionary<string, string> Palette(
        bool dark) => ThemeModule.Palette(dark);
}

/// <summary>Clock overlay on/off persistence.</summary>
public interface IClockService
{
    bool LoadEnabled();
    void SaveEnabled(bool enabled);
}

public sealed class ClockService : IClockService
{
    public bool LoadEnabled() => ClockStore.Load();
    public void SaveEnabled(bool enabled) =>
        ClockStore.Save(enabled);
}

/// <summary>Page navigation policy: wheel gate, slider
/// release navigation, one swipe = one slide.</summary>
public interface IPageNavigationService
{
    bool WheelMayChangePage(double nowMs);
    bool SliderNavigatesOnRelease { get; }
    int SwipeSlidesPerGesture { get; }
    void Cancel();
}

public sealed class PageNavigationService
    : IPageNavigationService
{
    private readonly PageNavigationModule _module = new();
    public bool WheelMayChangePage(double nowMs) =>
        _module.WheelMayChangePage(nowMs);
    public bool SliderNavigatesOnRelease =>
        PageNavigationModule.SliderNavigatesOnRelease;
    public int SwipeSlidesPerGesture =>
        PageNavigationModule.SwipeSlidesPerGesture;
    public void Cancel() => _module.Cancel();
}
