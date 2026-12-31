using System;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using AhsAnnotate.Models;
using Microsoft.Win32;

namespace AhsAnnotate;

/// <summary>Light / Dark / Use System theme. Replaces the brush
/// resources with fresh SolidColorBrushes; every chrome surface
/// references them via DynamicResource, so the whole UI recolours
/// live. (The old build mutated the XAML brushes in place, but
/// WPF freezes resource brushes, so the mutation silently did
/// nothing and no mode ever changed colour on the board.)
/// Writing/erasing untouched. Solid fills only (Tier0).</summary>
public partial class MainWindow
{
    private ThemeMode _themeMode = ThemeMode.Light;
    private bool _themeSystemWired;

    private static bool SystemUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // AppsUseLightTheme: 1 = light, 0 = dark.
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    private void ApplyTheme()
    {
        bool dark = ThemeSvc.IsDark(_themeMode, SystemUsesDarkTheme());
        foreach (var (key, hex) in ThemeSvc.Palette(dark))
        {
            Application.Current.Resources[key] =
                new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString(hex));
        }
        // Selected-tool state cache: force repaint of active pills
        // under the new palette on next sync.
        // Item 4: full-size logo from the UHD pack on a UHD
        // panel (once loaded), right-sized default otherwise;
        // same artwork either way.
        var logo = new BitmapImage(new Uri(
            UhdSvc.LogoUriString(dark, PanelWidthPx,
                                 PanelHeightPx),
            UriKind.Absolute));
        LogoAbout.Source = logo;
        Controls.ToolIconFactory.ClearToolButtonState();
        _toolUiSynced = false;
        SelectTool(_tool, keepPopover: true);
        // Code-built surfaces hold brush instances directly:
        // rebuild/refresh the visible ones under the new palette.
        _colorDotsSig = null;
        UpdateColorDots();
        RefreshTabBar();
        RefreshRecentGrid();
        SyncSettingsTexts();
        UpdateThemeModeUi();
        ApplySettingsFilter();
        InvalidateVisual();
        DiagSvc.Log("theme",
            $"mode={_themeMode} dark={dark}");
        if (!_themeSystemWired)
        {
            _themeSystemWired = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (_themeMode != ThemeMode.System) return;
                if (e.Category is UserPreferenceCategory.General
                    or UserPreferenceCategory.Color
                    or UserPreferenceCategory.VisualStyle)
                    Dispatcher.BeginInvoke(ApplyTheme);
            };
        }
    }

    private void SetThemeMode(ThemeMode mode)
    {
        _themeMode = mode;
        ApplyTheme();
        SyncSettingsTexts();
        ScheduleInkSave();
    }

    private void ThemeLight_Click(object sender, RoutedEventArgs e) =>
        SetThemeMode(ThemeMode.Light);
    private void ThemeDark_Click(object sender, RoutedEventArgs e) =>
        SetThemeMode(ThemeMode.Dark);
    private void ThemeSystem_Click(object sender, RoutedEventArgs e) =>
        SetThemeMode(ThemeMode.System);

    /// <summary>Top-bar theme toggle (ThemeModeBtn, next to the
    /// Settings gear): switches light &lt;-&gt; dark directly, using
    /// the existing SetThemeMode / ApplyTheme path — no new theme
    /// system. From Use System it switches to the explicit opposite
    /// of the effective mode. The Settings gear still opens
    /// Settings; this button never opens Settings.</summary>
    private void ThemeModeToggle_Click(object sender, RoutedEventArgs e)
    {
        bool dark = ThemeSvc.IsDark(_themeMode, SystemUsesDarkTheme());
        SetThemeMode(dark ? ThemeMode.Light : ThemeMode.Dark);
    }

    /// <summary>Theme toggle icon + colour follow the effective
    /// mode (same pattern as the Clock button: colour, not text).
    /// Icon shows the mode you can switch TO: sun in dark mode
    /// (tap to go light), moon in light mode (tap to go dark).
    /// Colour: Accent in dark mode, Muted in light mode.</summary>
    private void UpdateThemeModeUi()
    {
        if (ThemeModeBtn == null) return;
        bool dark = ThemeSvc.IsDark(_themeMode, SystemUsesDarkTheme());
        if (ThemeModeSunIcon != null)
            ThemeModeSunIcon.Visibility = dark
                ? Visibility.Visible : Visibility.Collapsed;
        if (ThemeModeMoonIcon != null)
            ThemeModeMoonIcon.Visibility = dark
                ? Visibility.Collapsed : Visibility.Visible;
        ThemeModeBtn.Foreground = (System.Windows.Media.Brush)
            Application.Current.Resources[dark ? "AccentBrush" : "MutedBrush"];
        ThemeModeBtn.ToolTip = dark
            ? "Switch to light mode — currently dark"
            : "Switch to dark mode — currently light";
    }
}
