using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AhsAnnotate.Models;

namespace AhsAnnotate;

/// <summary>Settings panel wiring: category rail navigation,
/// search filtering, About/diagnostics actions. The toggles
/// themselves live in MainWindow.Toolbar.cs; this file only
/// makes sure every visible control does something.</summary>
public partial class MainWindow
{
    private string _settingsCategory = "Display";

    private (string Tag, Button Rail, StackPanel Section)[]
        SettingsMap() => new[]
    {
        ("General", SetCatGeneral, SecGeneral),
        ("Pen", SetCatPen, SecPen),
        ("Performance", SetCatPerformance, SecPerformance),
        ("Display", SetCatDisplay, SecDisplay),
        ("Saving", SetCatSaving, SecSaving),
        ("Diagnostics", SetCatDiagnostics, SecDiagnostics),
    };

    private void SettingsCategory_Click(object sender,
        RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }
            && SettingsModule.IsCategory(tag))
        {
            _settingsCategory = tag;
            if (SettingsSearchBox != null
                && SettingsSearchBox.Text.Length > 0)
                SettingsSearchBox.Text = ""; // fires filter
            else
                ApplySettingsFilter();
            Services.DiagnosticsLog.Log("settings",
                $"category={tag}");
        }
    }

    private void SettingsSearch_TextChanged(object sender,
        TextChangedEventArgs e) => ApplySettingsFilter();

    /// <summary>No search: only the chosen category section shows,
    /// rail highlights it. Searching: every section is scanned,
    /// non-matching rows hide, empty sections hide, and a
    /// no-match line appears instead of a blank panel.</summary>
    private void ApplySettingsFilter()
    {
        string query = SettingsSearchBox?.Text?.Trim() ?? "";
        bool searching = query.Length > 0;
        bool anyMatch = false;
        foreach (var (tag, rail, section) in SettingsMap())
        {
            SetToolButtonActive(rail,
                !searching && tag == _settingsCategory);
            if (section == null) continue;
            if (!searching)
            {
                section.Visibility = tag == _settingsCategory
                    ? Visibility.Visible : Visibility.Collapsed;
                foreach (UIElement child in section.Children)
                    child.Visibility = Visibility.Visible;
                continue;
            }
            bool sectionMatch = false;
            foreach (UIElement child in section.Children)
            {
                // Headings/notes have no Tag: keep them only when
                // their section has a matching row (decided below
                // by the section visibility itself).
                if (child is FrameworkElement { Tag: string keys })
                {
                    bool hit = SettingsModule.Matches(query, keys);
                    child.Visibility = hit
                        ? Visibility.Visible : Visibility.Collapsed;
                    sectionMatch |= hit;
                }
                else
                {
                    child.Visibility = Visibility.Visible;
                }
            }
            section.Visibility = sectionMatch
                ? Visibility.Visible : Visibility.Collapsed;
            anyMatch |= sectionMatch;
        }
        if (SettingsNoMatch != null)
            SettingsNoMatch.Visibility = searching && !anyMatch
                ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll?.ScrollToTop();
    }

    private void SettingsAbout_Click(object sender,
        RoutedEventArgs e)
    {
        if (SettingsOverlay != null)
            SettingsOverlay.Visibility = Visibility.Collapsed;
        About_Click(sender, e);
    }

    private void SettingsDiagnosticsOpen_Click(object sender,
        RoutedEventArgs e)
    {
        try
        {
            string path = Services.DiagnosticsLog.SummaryPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path))
                File.WriteAllText(path,
                    "AnyInk diagnostics summary\n" +
                    "(no session data yet — use AnyInk, then " +
                    "open this again)\n");
            Process.Start(new ProcessStartInfo(path)
            { UseShellExecute = true });
            Services.DiagnosticsLog.Log("settings",
                "diagnosticsSummaryOpened");
        }
        catch (Exception ex)
        {
            ErrorLogAppendSettings(ex);
            MessageBox.Show(this,
                "Diagnostics file খোলা যায়নি।\n" +
                Services.DiagnosticsLog.SummaryPath,
                "AnyInk", MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static void ErrorLogAppendSettings(Exception ex) =>
        Services.ErrorLog.Append(ex, "SettingsDiagnosticsOpen");
}
