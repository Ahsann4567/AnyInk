using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// Gemini minimal UI trial glue: start-screen recent grid
/// (library reuse, path-only cards — no bytes/thumbnails loaded
/// for inactive files), separate Geometry popover toggle, and
/// the start-screen Math Grid action. No writing/erasing code.
/// </summary>
public partial class MainWindow
{
    private bool _startListView;
    private bool _startSortByName;

    private void StartGrid_Click(object sender, RoutedEventArgs e)
    { _startListView = false; RefreshRecentGrid(); }

    private void StartList_Click(object sender, RoutedEventArgs e)
    { _startListView = true; RefreshRecentGrid(); }

    private void StartSort_Click(object sender, RoutedEventArgs e)
    {
        _startSortByName = !_startSortByName;
        if (StartSortBtn != null)
            StartSortBtn.Content = _startSortByName ? "Sort: Name⌄" : "Sort⌄";
        RefreshRecentGrid();
    }

    /// <summary>Rebuild recent-file cards from the library
    /// (visited first, newest first, max 8). Cheap: names only.</summary>
    private void RefreshRecentGrid()
    {
        if (RecentFilesPanel == null) return;
        RecentFilesPanel.Children.Clear();
        string query = "";
        var filtered = _library.Where(e => query.Length == 0
            || e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || e.Folder.Contains(query, StringComparison.OrdinalIgnoreCase));
        var recent8 = filtered
            .OrderByDescending(e => e.Visited)
            .ThenByDescending(e => _library.IndexOf(e))
            .Take(8);
        var recent = (_startSortByName
                ? recent8.OrderBy(e => e.Name)
                : recent8)
            .ToList();
        if (StartViewAllBtn != null)
            StartViewAllBtn.Content = $"View All ({_library.Count})";
        if (RecentEmptyText != null)
            RecentEmptyText.Visibility = recent.Count == 0
                ? Visibility.Visible : Visibility.Collapsed;
        foreach (var entry in recent)
        {
            var captured = entry;
            var content = new StackPanel();
            var preview = new Border
            {
                Height = _startListView ? 44 : 118,
                CornerRadius = new CornerRadius(12),
                Background = (Brush)Application.Current.Resources["SurfaceMutedBrush"],
                BorderBrush = (Brush)Application.Current.Resources["HairlineBrush"],
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = Path.GetExtension(entry.Name)
                        .TrimStart('.').ToUpperInvariant(),
                    Foreground = (Brush)Application.Current.Resources["AccentBrush"],
                    FontWeight = FontWeights.Bold,
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            content.Children.Add(preview);
            content.Children.Add(new TextBlock
            {
                Text = entry.Name,
                Foreground = (Brush)Application.Current.Resources["TextBrush"],
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 34,
                Margin = new Thickness(0, 7, 0, 0),
            });
            content.Children.Add(new TextBlock
            {
                Text = entry.HasAnnotations
                    ? "✎ inked · " + entry.Folder
                    : entry.Folder,
                Foreground = (Brush)Application.Current.Resources["MutedBrush"],
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 0, 0),
            });
            var card = new Button
            {
                Style = (Style)Application.Current.Resources["LabelButton"],
                Width = _startListView
                    ? Math.Max(320, Math.Min(1000,
                        (RecentFilesPanel.ActualWidth > 0
                            ? RecentFilesPanel.ActualWidth - 12 : 1000)))
                    : 252,
                Height = _startListView ? 128 : 214,
                Margin = new Thickness(6),
                Padding = new Thickness(12, 10, 12, 10),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
                Content = content,
                ToolTip = entry.Path,
            };
            card.Click += async (_, _) =>
            {
                DiagSvc.Artefact(
                    ToolArtefact.RecentFileOpened, captured.Name);
                await ActivateEntryAsync(captured);
            };
            RecentFilesPanel.Children.Add(card);
        }
    }

    /// <summary>Geometry lives at the bottom of the Shapes
    /// panel (old GEOMETRY BOX placement, restored at AhsAn's
    /// direction): opening Geometry shows that same panel,
    /// never a separate popover elsewhere. Same instruments
    /// and handlers. Clicking Geometry inside the open panel
    /// keeps it open (the box is already visible below).</summary>
    private void Geometry_Click(object sender, RoutedEventArgs e)
    {
        if (ToolClickIsPressRelease(sender)) return;
        bool wasOpen = ShapesPop?.Visibility == Visibility.Visible;
        if (!wasOpen)
        {
            ClosePopovers();
            SyncGeometryButtons();
            if (ShapesPop != null)
                ShapesPop.Visibility = Visibility.Visible;
            DiagSvc.Artefact(
                ToolArtefact.GeometryPanelOpened,
                $"tool={_tool} geo={Canvas?.ActiveGeoTool}");
        }
        else SyncGeometryButtons();
        SyncGeometryDockButton();
    }

    private void SyncGeometryDockButton()
    {
        bool active = ShapesPop?.Visibility == Visibility.Visible
            || (Canvas?.ActiveGeoTool ?? GeoToolKind.None)
                != GeoToolKind.None
            || Canvas?.RulerVisible == true
            || Canvas?.ProtractorVisible == true;
        SetToolButtonActive(GeometryBtn, active, dockRise: true);
    }

    /// <summary>Start screen Math Grid: blank board whose first
    /// page is a full math grid (same entry the thumbnail panel
    /// adds, centre axes per the Axes toggle state).</summary>
    private void StartMathGrid_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        SaveCurrentSync();
        CaptureActiveTab();
        var doc = Docs.CreateBlankLandscape();
        var tab = new DocumentTab
        {
            Doc = doc,
            Pages = new List<PageEntry>
            {
                PageEntry.MathGridPage(960, 540,
                                       PageSequence.NewBlankFill(_stickyPageColor),
                                       _mathGridAxes)
            },
            Strokes = new List<Stroke>(),
            Page = 0,
            Entry = null,
            SourceName = doc.DisplayName,
            Mode = ViewMode.FitPage,
        };
        _tabs.Add(tab);
        _activeTab = null;
        _ = ActivateTabAsync(tab);
        DiagSvc.Artefact(ToolArtefact.MathGridPageAdded,
            $"start-screen axes={_mathGridAxes}");
    }
}
