namespace AhsAnnotate.Models;

/// <summary>Theme choice: Light / Dark / Use System. Pure rules;
/// WPF brush application lives in MainWindow.Theme.cs. Tier0:
/// solid fills only, no blur/shadow in either mode.</summary>
public enum ThemeMode { Light, Dark, System }

public static class ThemeModule
{
    public static ThemeMode Parse(string? value) =>
        Enum.TryParse<ThemeMode>(value, ignoreCase: true, out var m)
            ? m : ThemeMode.Light;

    public static bool IsDark(ThemeMode mode, bool systemDark) =>
        mode == ThemeMode.Dark
        || (mode == ThemeMode.System && systemDark);

    /// <summary>Brush key -> hex, both modes high contrast:
    /// dark icons on light surface, light icons on dark surface,
    /// accent border visible on both.</summary>
    public static IReadOnlyDictionary<string, string> Palette(bool dark) =>
        dark ? DarkPalette : LightPalette;

    // Eye-comfort light: no pure-white glare (surface #F6F7F9,
    // canvas deeper matte), text/muted/icon contrast kept
    // WCAG AA+ on every surface.
    private static readonly Dictionary<string, string> LightPalette = new()
    {
        ["CanvasBrush"] = "#D9DEE6", ["BgBrush"] = "#D9DEE6",
        ["SurfaceBrush"] = "#F6F7F9", ["PanelBrush"] = "#F6F7F9",
        ["SurfaceMutedBrush"] = "#E9EDF2", ["PanelAltBrush"] = "#E9EDF2",
        ["HairlineBrush"] = "#A8B2C2", ["BorderBrush2"] = "#A8B2C2",
        ["AccentBrush"] = "#1A56DB", ["ActivePillBrush"] = "#D8E4F8",
        ["AccentSoftBrush"] = "#D8E4F8", ["TextBrush"] = "#1B2430",
        ["MutedBrush"] = "#3F4C61", ["HoverBrush"] = "#D8E4F8",
        ["IconSurfaceBrush"] = "#E1E8F1", ["IconBorderBrush"] = "#5B6B82",
        ["DockBrush"] = "#EFF4FA", ["DockBorderBrush"] = "#C9D4E2",
    };

    private static readonly Dictionary<string, string> DarkPalette = new()
    {
        ["CanvasBrush"] = "#111318", ["BgBrush"] = "#111318",
        ["SurfaceBrush"] = "#1C2028", ["PanelBrush"] = "#1C2028",
        ["SurfaceMutedBrush"] = "#262C36", ["PanelAltBrush"] = "#262C36",
        ["HairlineBrush"] = "#465064", ["BorderBrush2"] = "#465064",
        ["AccentBrush"] = "#7FB0FF", ["ActivePillBrush"] = "#243A5E",
        ["AccentSoftBrush"] = "#243A5E", ["TextBrush"] = "#FFFFFF",
        ["MutedBrush"] = "#CBD5E1", ["HoverBrush"] = "#2E3A4D",
        ["IconSurfaceBrush"] = "#323B49", ["IconBorderBrush"] = "#9FB0C6",
        ["DockBrush"] = "#16213A", ["DockBorderBrush"] = "#33415E",
    };
}
