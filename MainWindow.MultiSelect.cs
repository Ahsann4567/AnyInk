using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// Smartboard-friendly multi-select (slides + library PDFs), sticky
/// page colour, and selected-ink copy/duplicate.
///
/// Multi-select: a visible ☑ Select toggle puts the panel in check
/// mode where taps toggle checkmarks (no navigation); Ctrl+click does
/// the same for mouse users and Shift+click checks a range. One
/// Delete/Remove action then applies to every checked item.
///
/// Page colour: the swatch beside the trash icon (and the panel header
/// Colour button) opens palette + wheel. Picking a colour recolours
/// every checked added blank page at once (or the selected blank page
/// when nothing is checked) and becomes the sticky default for all
/// subsequent Add Page until changed again (this session only; a
/// fresh app start defaults to the slide colour again).
/// On an original PDF/image page it only sets that sticky default —
/// original content is never recoloured. Duplicate and Export use
/// the same checked-or-selected rule (ThumbnailMultiSelectModule),
/// so every multi-select button agrees on its targets.
/// </summary>
public partial class MainWindow
{
    private readonly HashSet<string> _thumbCheckedIds = new(StringComparer.Ordinal);
    private bool _thumbSelectMode;
    private bool _librarySelectMode;
    private string? _stickyPageColor;

    private int _thumbTapIndex = -1;
    private Point _thumbTapPos;
    private int _thumbAnchorIndex = -1;
    private int _thumbTouchId = -1;
    private int _thumbTouchIndex = -1;
    private Point _thumbTouchPos;
    private string? _thumbTouchHandledId;
    private DateTime _thumbTouchHandledUtc = DateTime.MinValue;
    private LibraryEntry? _libraryTapEntry;
    private Point _libraryTapPos;
    private LibraryEntry? _libraryAnchorEntry;

    private List<int> _pageColourTargets = new();
    /// <summary>Exact pages chosen when the colour panel opened,
    /// by stable id. Apply re-resolves ids against the current
    /// sequence, so indices shifting can never recolour a
    /// neighbour instead of a checked page.</summary>
    private List<string> _pageColourTargetIds = new();
    private int _pageColourSessionChanged;
    private int _pageColourSessionSkippedPdf;
    private int _pageColourSessionAlready;
    private string? _pageColourSessionColour;
    /// <summary>Selection came from compass: tapping elsewhere then
    /// deselects AND returns to pen so writing resumes at once.</summary>
    private bool _compassSelectionActive;
    private bool _syncingPageColour;

    private void InitMultiSelect()
    {
        // Page colour: segmented round wheel only (v0.7.13) — the old
        // square swatch grid is gone; tap a segment to apply at once.
        if (PageColourWheel != null)
            PageColourWheel.ColorPicked += hex =>
            {
                if (!_syncingPageColour &&
                    PageColourPop?.Visibility == Visibility.Visible)
                    ApplyPageColour(hex);
            };
        if (PageBrightnessSlider != null)
            PageBrightnessSlider.ValueChanged += (_, e) =>
            {
                if (_syncingPageColour || PageColourWheel == null ||
                    PageColourPop?.Visibility != Visibility.Visible) return;
                PageColourWheel.SetBrightness(e.NewValue);
                ApplyPageColour(PageColourWheel.CurrentHex);
            };
        UpdateThumbHeader();
        UpdateLibraryHeader();
        UpdateSelectionBar();
    }

    // ----- Slides multi-select -----

    private void ThumbSelect_Click(object sender, RoutedEventArgs e)
    {
        _thumbSelectMode = !_thumbSelectMode;
        if (!_thumbSelectMode) ClearThumbChecks();
        foreach (var thumb in _thumbs) thumb.SelectMode = _thumbSelectMode;
        UpdateThumbHeader();
    }

    private void ClearThumbChecks()
    {
        _thumbCheckedIds.Clear();
        foreach (var thumb in _thumbs) thumb.IsChecked = false;
    }

    private void ThumbsList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _thumbTapIndex = -1;
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) != null)
            return; // trash / colour buttons handle themselves
        if (!_thumbSelectMode &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            return;
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not ThumbItem thumb) return;
        // Promoted mouse twin of a touch tap already toggled:
        // swallow it so one board tap checks exactly once.
        if (thumb.PageId == _thumbTouchHandledId &&
            (DateTime.UtcNow - _thumbTouchHandledUtc).TotalMilliseconds < 700)
            return;
        _thumbTapIndex = thumb.Index;
        _thumbTapPos = e.GetPosition(ThumbsList);
    }

    private void ThumbsList_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_thumbTapIndex < 0) return;
        int index = _thumbTapIndex;
        _thumbTapIndex = -1;
        // A scroll drag is not a tap: only toggle on a near-still release.
        if ((e.GetPosition(ThumbsList) - _thumbTapPos).Length > 12) return;
        if (index < 0 || index >= _pages.Count) return;

        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (shift && _thumbAnchorIndex >= 0)
        {
            int lo = Math.Min(_thumbAnchorIndex, index);
            int hi = Math.Max(_thumbAnchorIndex, index);
            for (int i = lo; i <= hi && i < _pages.Count; i++)
                SetThumbChecked(i, true);
        }
        else
        {
            SetThumbChecked(index, !_thumbCheckedIds.Contains(_pages[index].Id));
            _thumbAnchorIndex = index;
        }
        UpdateThumbHeader();
        e.Handled = true;
    }


    // Board touch check-toggle: handled on the touch path itself,
    // not left to mouse promotion (ScrollViewer panning could eat
    // the promoted mouse-up on some taps, so a tap navigated
    // without checking and colour then hit the fallback page).
    private void ThumbsList_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        _thumbTouchId = -1; _thumbTouchIndex = -1;
        if (!_thumbSelectMode) return;
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) != null)
            return;
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not ThumbItem thumb) return;
        _thumbTouchId = e.TouchDevice.Id;
        _thumbTouchIndex = thumb.Index;
        _thumbTouchPos = e.GetTouchPoint(ThumbsList).Position;
    }

    private void ThumbsList_PreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (e.TouchDevice.Id != _thumbTouchId) return;
        if ((e.GetTouchPoint(ThumbsList).Position - _thumbTouchPos).Length > 14)
            _thumbTouchId = -1; // scroll drag, not a check tap
    }

    private void ThumbsList_PreviewTouchUp(object? sender, TouchEventArgs e)
    {
        if (e.TouchDevice.Id != _thumbTouchId || _thumbTouchIndex < 0) return;
        int index = _thumbTouchIndex;
        _thumbTouchId = -1; _thumbTouchIndex = -1;
        if (!_thumbSelectMode || index >= _pages.Count) return;
        SetThumbChecked(index, !_thumbCheckedIds.Contains(_pages[index].Id));
        _thumbAnchorIndex = index;
        _thumbTouchHandledId = _pages[index].Id;
        _thumbTouchHandledUtc = DateTime.UtcNow;
        _thumbTapIndex = -1;
        UpdateThumbHeader();
        e.Handled = true;
    }

    // ----- Thumbnail drag reorder (mouse + touch) -----
    // Press a slide, drag it to its new place, release: the page
    // sequence reorders (1 -> 5, 5 -> 1, anywhere), ink travels with
    // the page by stable id, export follows the new order, Ctrl+Z
    // undoes. A plain tap still navigates / toggles checks as before;
    // drag only starts past a threshold so taps and panel scroll
    // intent stay intact. While dragging, the target slot highlights
    // and the panel auto-scrolls near its edges.
    private int _thumbDragFrom = -1;
    private int _thumbDragTarget = -1;
    private Point _thumbDragStart;
    private bool _thumbDragging;
    private ListBoxItem? _thumbDragItem;

    private void ApplyPageMove(int from, int to)
    {
        int current = PageSequence.MovePage(_pages, from, to, _page);
        if (current < 0) return;
        AfterSequenceChanged(current);
    }

    private void MovePageTo(int from, int to)
    {
        if (_doc == null || from == to) return;
        int current = PageSequence.MovePage(_pages, from, to, _page);
        if (current < 0) return;
        PushUndo(new UndoEntry(new(), new(), Move: (from, to)));
        AfterSequenceChanged(current);
        ScheduleAutosave();
    }

    private int ThumbIndexAt(Point pos)
    {
        if (ThumbsList == null) return -1;
        var hit = System.Windows.Media.VisualTreeHelper.HitTest(ThumbsList, pos);
        var item = FindAncestor<ListBoxItem>(hit?.VisualHit);
        return item?.DataContext is ThumbItem t ? t.Index : -1;
    }

    private void ThumbDragBegin(Point pos, object? source)
    {
        _thumbDragFrom = -1; _thumbDragging = false; _thumbDragTarget = -1;
        if (_thumbSelectMode || _doc == null || _pages.Count < 2) return;
        if (FindAncestor<Button>(source as DependencyObject) != null) return;
        var item = FindAncestor<ListBoxItem>(source as DependencyObject);
        if (item?.DataContext is not ThumbItem thumb) return;
        _thumbDragFrom = thumb.Index;
        _thumbDragTarget = thumb.Index;
        _thumbDragStart = pos;
        _thumbDragItem = item;
    }

    private bool ThumbDragMove(Point pos)
    {
        if (_thumbDragFrom < 0 || ThumbsList == null) return false;
        if (!_thumbDragging)
        {
            if ((pos - _thumbDragStart).Length < 14) return false;
            _thumbDragging = true;
            _suppressThumbSelection = true;
            if (_thumbDragItem != null) _thumbDragItem.Opacity = 0.55;
        }
        // Auto-scroll near panel edges so a long move (1 -> 20) works.
        var scroll = FindAncestor<System.Windows.Controls.ScrollViewer>(
            ThumbsList) ?? FindDescendantScroll(ThumbsList);
        if (scroll != null)
        {
            if (pos.Y < 46) scroll.LineUp();
            else if (pos.Y > ThumbsList.ActualHeight - 46) scroll.LineDown();
        }
        int target = ThumbIndexAt(pos);
        if (target >= 0 && target != _thumbDragTarget)
        {
            _thumbDragTarget = target;
            // Highlight the slot the slide will land in.
            ThumbsList.SelectedIndex = target;
        }
        return true;
    }

    private static System.Windows.Controls.ScrollViewer? FindDescendantScroll(
        DependencyObject root)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper
                 .GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.ScrollViewer sv) return sv;
            var found = FindDescendantScroll(child);
            if (found != null) return found;
        }
        return null;
    }

    private bool ThumbDragEnd()
    {
        bool wasDragging = _thumbDragging;
        int from = _thumbDragFrom, to = _thumbDragTarget;
        if (_thumbDragItem != null) _thumbDragItem.Opacity = 1;
        _thumbDragFrom = -1; _thumbDragging = false;
        _thumbDragTarget = -1; _thumbDragItem = null;
        if (!wasDragging) return false;
        _suppressThumbSelection = false;
        if (from >= 0 && to >= 0 && from != to) MovePageTo(from, to);
        else UpdatePageUi(); // restore selection highlight
        return true;
    }

    private void ThumbsList_DragMouseDown(object sender, MouseButtonEventArgs e) =>
        ThumbDragBegin(e.GetPosition(ThumbsList), e.OriginalSource);

    private void ThumbsList_DragMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (ThumbDragMove(e.GetPosition(ThumbsList))) e.Handled = true;
    }

    private void ThumbsList_DragMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (ThumbDragEnd()) e.Handled = true;
    }

    private void ThumbsList_DragTouchDown(object? sender, TouchEventArgs e) =>
        ThumbDragBegin(e.GetTouchPoint(ThumbsList).Position, e.OriginalSource);

    private void ThumbsList_DragTouchMove(object? sender, TouchEventArgs e)
    {
        if (ThumbDragMove(e.GetTouchPoint(ThumbsList).Position))
            e.Handled = true; // dragging a slide, not scrolling the panel
    }

    private void ThumbsList_DragTouchUp(object? sender, TouchEventArgs e)
    {
        if (ThumbDragEnd()) e.Handled = true;
    }

    private void SetThumbChecked(int index, bool isChecked)
    {
        if (index < 0 || index >= _pages.Count) return;
        string id = _pages[index].Id;
        if (isChecked) _thumbCheckedIds.Add(id);
        else _thumbCheckedIds.Remove(id);
        // Sync the visual by identity, never by position: the
        // checkmark the teacher sees is the page that will act.
        foreach (var thumb in _thumbs)
            if (thumb.PageId == id) thumb.IsChecked = isChecked;
    }

    private void UpdateThumbHeader()
    {
        // Count only checks that are pages of THIS document;
        // stale ids (other tab/delete) are pruned, never counted.
        ThumbnailMultiSelectModule.PruneCheckedIds(_pages, _thumbCheckedIds);
        int count = ThumbnailMultiSelectModule
            .CheckedIndices(_pages, _thumbCheckedIds).Count;
        if (ThumbSelectedText != null)
            ThumbSelectedText.Text = count > 0 ? $"{count} selected" : "";
        if (ThumbDeleteText != null)
            ThumbDeleteText.Text = count > 0 ? $"Delete ({count})" : "Delete";
        if (ThumbColourText != null)
            ThumbColourText.Text = count > 0 ? $"Colour ({count})" : "Colour";
        if (ThumbDuplicateText != null)
            ThumbDuplicateText.Text =
                count > 0 ? $"Duplicate ({count})" : "Duplicate";
        if (ThumbExportText != null)
            ThumbExportText.Text = count > 0 ? $"Export ({count})" : "Export";
        if (ThumbAllBtn != null)
            ThumbAllBtn.Content =
                ThumbnailMultiSelectModule.AllChecked(_pages, _thumbCheckedIds)
                    ? "Clear" : "All";
        if (ThumbSelectBtn != null)
        {
            ThumbSelectBtn.Content = _thumbSelectMode ? "☑ Selecting…" : "☑ Select";
            SetToolButtonActive(ThumbSelectBtn, _thumbSelectMode);
            // LabelButton active state: accent bg needs white text.
            ThumbSelectBtn.Foreground = Brushes.White;
            if (!_thumbSelectMode)
                ThumbSelectBtn.Background =
                    (Brush)Application.Current.Resources["PanelAltBrush"];
        }
        if (ThumbColourSwatch != null)
            ThumbColourSwatch.Background = new SolidColorBrush(
                ParseHexColor(_stickyPageColor ?? "#FFFFFFFF"));
    }

    // ----- Library multi-select -----

    private void LibrarySelect_Click(object sender, RoutedEventArgs e)
    {
        _librarySelectMode = !_librarySelectMode;
        if (!_librarySelectMode)
            foreach (var entry in _library) entry.IsChecked = false;
        foreach (var entry in _library) entry.SelectMode = _librarySelectMode;
        UpdateLibraryHeader();
    }

    private void LibraryList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _libraryTapEntry = null;
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) != null)
            return; // ✕ remove button handles itself
        if (!_librarySelectMode &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            return;
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not LibraryEntry entry) return;
        _libraryTapEntry = entry;
        _libraryTapPos = e.GetPosition(LibraryList);
    }

    private void LibraryList_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        var entry = _libraryTapEntry;
        _libraryTapEntry = null;
        if (entry == null) return;
        if ((e.GetPosition(LibraryList) - _libraryTapPos).Length > 12) return;

        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (shift && _libraryAnchorEntry != null)
        {
            int a = _library.IndexOf(_libraryAnchorEntry);
            int b = _library.IndexOf(entry);
            if (a >= 0 && b >= 0)
                for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++)
                    _library[i].IsChecked = true;
        }
        else
        {
            entry.IsChecked = !entry.IsChecked;
            _libraryAnchorEntry = entry;
        }
        UpdateLibraryHeader();
        e.Handled = true;
    }

    private void UpdateLibraryHeader()
    {
        int count = _library.Count(e => e.IsChecked);
        if (LibrarySelectedText != null)
            LibrarySelectedText.Text = count > 0 ? $"{count} selected" : "";
        if (LibraryRemoveText != null)
            LibraryRemoveText.Text = count > 0 ? $"Remove ({count})" : "Remove";
        if (LibraryRemoveBtn != null) LibraryRemoveBtn.IsEnabled = count > 0;
        if (LibrarySelectBtn != null)
        {
            LibrarySelectBtn.Content = _librarySelectMode ? "☑ Selecting…" : "☑ Select";
            LibrarySelectBtn.Background = _librarySelectMode
                ? (Brush)Application.Current.Resources["AccentBrush"]
                : (Brush)Application.Current.Resources["PanelAltBrush"];
            LibrarySelectBtn.Foreground = Brushes.White;
        }
    }

    private async void LibraryRemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        try { await LibraryRemoveSelected_ClickAsync(); }
        catch (Exception ex)
        { ErrorLog.Append(ex, "LibraryRemoveSelected_Click"); }
    }

    private async Task LibraryRemoveSelected_ClickAsync()
    {
        var entries = _library.Where(x => x.IsChecked).ToList();
        await RemoveLibraryEntriesAsync(entries);
        UpdateLibraryHeader();
    }

    // ----- Page colour (sticky) -----

    private void ThumbColour_Click(object sender, RoutedEventArgs e)
    {
        int selected = ThumbsList?.SelectedIndex ?? -1;
        OpenPageColour(selected >= 0 ? selected : _page);
    }

    /// <summary>Opens page colour for every checked page when any
    /// are checked (multi-colour), else the tapped/selected page.
    /// A corner swatch tap on a checked page therefore recolours
    /// the whole checked set, matching multi-delete.</summary>
    private void OpenPageColour(int index)
    {
        if (_doc == null || index < 0 || index >= _pages.Count) return;
        ThumbnailMultiSelectModule.PruneCheckedIds(_pages, _thumbCheckedIds);
        _pageColourTargetIds = ThumbnailMultiSelectModule.TargetIds(
            _pages, _thumbCheckedIds, index);
        _pageColourTargets = ThumbnailMultiSelectModule.ResolveIds(
            _pages, _pageColourTargetIds);
        if (_pageColourTargets.Count == 0) return;
        _pageColourSessionChanged = 0;
        _pageColourSessionSkippedPdf = 0;
        _pageColourSessionAlready = 0;
        _pageColourSessionColour = null;
        int blankCount = _pageColourTargets.Count(i => _pages[i].IsBlank);
        if (PageColourHint != null)
            PageColourHint.Text = _pageColourTargets.Count > 1
                ? $"{_pageColourTargets.Count} selected: {blankCount} blank " +
                  "page(s) recolour at once; original/image slides stay " +
                  "as they are. New pages will also use this colour."
                : _pages[_pageColourTargets[0]].IsBlank
                    ? "This added page recolours at once. New pages will also " +
                      "use this colour until you change it."
                    : "Original slide stays as it is. New pages will use this " +
                      "colour until you change it.";
        var firstBlank = _pageColourTargets
            .Select(i => _pages[i]).FirstOrDefault(e => e.IsBlank);
        string current = firstBlank?.FillColor ?? _stickyPageColor ?? "#FFFFFFFF";
        _syncingPageColour = true;
        try
        {
            PageColourWheel?.SetColor(current);
            if (PageBrightnessSlider != null && PageColourWheel != null)
                PageBrightnessSlider.Value = PageColourWheel.Brightness;
        }
        finally { _syncingPageColour = false; }
        SyncPageColourUi(current);
        if (PageColourPop != null) PageColourPop.Visibility = Visibility.Visible;
    }

    /// <summary>Exact hex code + preview swatch mirror the current
    /// page colour (shown as #RRGGBB; stored canonical #AARRGGBB).</summary>
    private void SyncPageColourUi(string hex)
    {
        string? parsed = ColorMath.ParseHex(hex);
        if (parsed == null) return;
        if (PageColourPreview != null)
            PageColourPreview.Background =
                new SolidColorBrush(ParseHexColor(parsed));
        if (PageColourHexBox != null && !PageColourHexBox.IsKeyboardFocused)
            PageColourHexBox.Text = "#" + parsed[3..];
    }

    private void PageColourHexBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || PageColourHexBox == null) return;
        string? parsed = ColorMath.ParseHex(PageColourHexBox.Text);
        if (parsed != null)
        {
            ApplyPageColour(parsed);
            _syncingPageColour = true;
            try
            {
                PageColourWheel?.SetColor(parsed);
                if (PageBrightnessSlider != null && PageColourWheel != null)
                    PageBrightnessSlider.Value = PageColourWheel.Brightness;
            }
            finally { _syncingPageColour = false; }
            PageColourHexBox.Text = "#" + parsed[3..];
        }
        else
        {
            // Invalid code: revert to the colour actually in use.
            SyncPageColourUi(_stickyPageColor ?? "#FFFFFFFF");
            if (PageColourHexBox != null)
                PageColourHexBox.Text =
                    "#" + (ColorMath.ParseHex(_stickyPageColor) ?? "#FFFFFFFF")[3..];
        }
        e.Handled = true;
    }

    /// <summary>Eyedropper for the page colour: next tap samples any
    /// part of the slide exactly (see OnEyedropperPicked).</summary>
    private void PageColourEyedropper_Click(object sender, RoutedEventArgs e) =>
        ArmEyedropper(EyedropperTarget.PageColour);

    private void ApplyPageColour(string hex)
    {
        string? parsed = ColorMath.ParseHex(hex);
        if (parsed == null || _doc == null) return;
        // Sticky default for every subsequent Add Page this session
        // (not persisted: next app start returns to slide colour).
        _stickyPageColor = parsed;

        var plan = ThumbnailMultiSelectModule.PlanColourByIds(
            _pages, _pageColourTargetIds, parsed);
        _pageColourSessionSkippedPdf = plan.SkippedNonBlank;
        _pageColourSessionAlready = plan.AlreadyThatColour;
        if (plan.Changes.Count > 0)
        {
            var changes = ThumbnailMultiSelectModule.ApplyColour(plan);
            // One coalesced undo step for the whole gesture, however
            // many pages/wheel ticks it took (PushUndo merges ticks).
            PushUndo(new UndoEntry(new(), new(),
                PageColours: changes
                    .Select(c => new PageColourOp(c.Entry, c.Before, c.After))
                    .ToList()));
            RefreshPageColourEntries(changes.Select(c => c.Entry));
            _pageColourSessionChanged =
                Math.Max(_pageColourSessionChanged, changes.Count);
            _pageColourSessionColour = parsed;
            if (_pageColourTargets.Count > 1)
                DiagnosticsLog.ArtefactCount(
                    ToolArtefact.MultiPageColourApplied);
            ScheduleAutosave();
        }
        SyncPageColourUi(parsed);
        // Only the header swatch shows the sticky new-page colour.
        // Recolouring every PDF thumbnail's corner swatch made
        // unselected pages look changed; their own colour and
        // swatch stay exactly as they were.
        UpdateThumbHeader();
    }

    /// <summary>Refreshes thumbnails/cache/render after page fills
    /// changed (apply, undo or redo). Only changed pages lose their
    /// cached bitmap; the current page re-renders in place with no
    /// refit or reposition.</summary>
    private void RefreshPageColourEntries(IEnumerable<PageEntry> entries)
    {
        bool currentChanged = false;
        foreach (var entry in entries)
        {
            int index = _pages.FindIndex(p => p.Id == entry.Id);
            if (index < 0) continue;
            if (index < _thumbs.Count && entry.IsBlank)
            {
                var brush = new SolidColorBrush(
                    ParseHexColor(entry.FillColor ?? "#FFFFFFFF"));
                _thumbs[index].ThumbBackground = brush;
                _thumbs[index].SwatchBrush = brush;
                _thumbs[index].Thumbnail = null;
            }
            _pageCache.Remove(index);
            if (index == _page) currentChanged = true;
        }
        _thumbsLoaded = false;
        if (ThumbsPanel.Visibility == Visibility.Visible)
            _ = LoadThumbnailsAsync();
        if (currentChanged)
        {
            ClearRenderCache();
            _ = RenderCurrentPageAsync();
        }
    }

    /// <summary>Undo/redo of a page-colour gesture (one or many
    /// blank pages recoloured together).</summary>
    private void ApplyPageColours(List<PageColourOp> ops, bool undo)
    {
        foreach (var op in ops)
            op.Entry.FillColor = undo ? op.Before : op.After;
        RefreshPageColourEntries(ops.Select(o => o.Entry));
    }

    private void PageColourDone_Click(object sender, RoutedEventArgs e)
    {
        if (_pageColourTargetIds.Count > 0)
            DiagnosticsLog.Artefact(ToolArtefact.MultiPageColourApplied,
                $"selectedIds=[{ThumbnailMultiSelectModule.DescribeIds(_pageColourTargetIds)}] " +
                $"selected={_pageColourTargetIds.Count} " +
                $"recoloured={_pageColourSessionChanged} " +
                $"skippedPdf={_pageColourSessionSkippedPdf} " +
                $"already={_pageColourSessionAlready} " +
                $"colour={_pageColourSessionColour}");
        if (PageColourPop != null) PageColourPop.Visibility = Visibility.Collapsed;
    }

    // ----- Multi-select completeness: duplicate / export / all -----

    private int ThumbFallbackIndex()
    {
        int selected = ThumbsList?.SelectedIndex ?? -1;
        return selected >= 0 ? selected : _page;
    }

    /// <summary>Duplicates every checked slide with its ink (or the
    /// selected slide), each copy right after its source. One
    /// Ctrl+Z removes every copy. Checks move to the copies so the
    /// next colour/export/delete acts on them.</summary>
    private void ThumbDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        ThumbnailMultiSelectModule.PruneCheckedIds(_pages, _thumbCheckedIds);
        var targets = ThumbnailMultiSelectModule.Targets(
            _pages, _thumbCheckedIds, ThumbFallbackIndex());
        var items = ThumbnailMultiSelectModule.BuildDuplicates(
            _pages, _strokes, targets);
        if (items.Count == 0) return;
        bool wasMulti = _thumbCheckedIds.Count > 0;
        var ops = new List<PageOp>();
        foreach (var item in items)
        {
            _pages.Insert(Math.Clamp(item.InsertIndex, 0, _pages.Count),
                          item.Entry);
            _strokes.AddRange(item.Strokes);
            ops.Add(new PageOp(item.Entry, item.InsertIndex, true,
                               item.Strokes));
        }
        PushUndo(new UndoEntry(new(), new(), Pages: ops));
        if (wasMulti)
        {
            _thumbCheckedIds.Clear();
            foreach (var item in items) _thumbCheckedIds.Add(item.Entry.Id);
        }
        if (items.Count > 1)
            DiagnosticsLog.Artefact(ToolArtefact.MultiPageDuplicated,
                $"pages={items.Count}");
        AfterSequenceChanged(items[0].InsertIndex);
        ScheduleAutosave();
    }

    /// <summary>Exports checked slides only (or the selected slide)
    /// as one annotated PDF; top-bar Export PDF still exports all.</summary>
    private async void ThumbExportSelected_Click(object sender, RoutedEventArgs e)
    {
        try { await ExportPdf_ClickAsync(selectedOnly: true); }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ThumbExportSelected_Click");
            try { SetBusy(false); } catch { /* overlay reset is best-effort */ }
        }
    }

    /// <summary>All checks every slide (entering select mode);
    /// Clear unchecks everything. Same toggle the header label shows.</summary>
    private void ThumbAll_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _pages.Count == 0) return;
        ThumbnailMultiSelectModule.PruneCheckedIds(_pages, _thumbCheckedIds);
        if (ThumbnailMultiSelectModule.AllChecked(_pages, _thumbCheckedIds))
        {
            ClearThumbChecks();
            DiagnosticsLog.ArtefactCount(ToolArtefact.MultiSelectCleared);
        }
        else
        {
            _thumbSelectMode = true;
            for (int i = 0; i < _pages.Count; i++) SetThumbChecked(i, true);
            foreach (var thumb in _thumbs) thumb.SelectMode = true;
            DiagnosticsLog.ArtefactCount(ToolArtefact.MultiSelectAll);
        }
        UpdateThumbHeader();
    }

    // ----- Selected ink actions -----
    // Each feature its own module, no jumble: SelectionBarModule
    // decides buttons/size, ClipboardModule owns copy/paste state
    // and placement, SelectionFlipModule mirrors points,
    // TableCornerControlsModule places table +/-, TableEditModule
    // resizes the table. This partial only wires them to undo,
    // autosave and the canvas.

    private readonly ClipboardModule _clipboardModule = new();
    // Copy/Paste ONE slot (SelectionBarModule.CopyPasteSlot):
    // Copy click -> Paste icon replaces it in the same place.
    private SelectionBarModule.CopyPasteSlot _copyPasteSlot =
        SelectionBarModule.CopyPasteSlot.Copy;
    private List<Stroke> _copyPasteSelection = new();
    private int _copyPasteArmCount;

    private string ClipboardPageKey() =>
        (_doc?.SourcePath ?? "") + "|" + (CurrentEntry?.Id ?? "");

    private void UpdateSelectionBar()
    {
        if (SelectionBar == null) return;
        int count = Canvas?.SelectedStrokes.Count ?? 0;
        bool eligible = Canvas != null &&
            SelectionBarModule.IsEligible(Canvas.SelectedStrokes, _tool);
        var actions = SelectionBarModule.For(
            eligible, Canvas?.SelectionBarArmed ?? false);
        SyncCopyPasteSlot();
        SelectionBar.Visibility = actions.Count > 0 && _doc != null
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateShapesPasteButton();
        if (CopySelectionBtn != null)
        {
            CopySelectionBtn.Visibility = actions.Copy
                ? Visibility.Visible : Visibility.Collapsed;
            CopySelectionBtn.Content = MakeGlossyToolIcon(
                SelectionBarModule.IconKeyFor(_copyPasteSlot));
            CopySelectionBtn.ToolTip =
                SelectionBarModule.ToolTipFor(_copyPasteSlot);
        }
        if (SelFlipLeftBtn != null)
            SelFlipLeftBtn.Visibility = actions.FlipLeft
                ? Visibility.Visible : Visibility.Collapsed;
        if (SelFlipRightBtn != null)
            SelFlipRightBtn.Visibility = actions.FlipRight
                ? Visibility.Visible : Visibility.Collapsed;
        if (SelFlipUpBtn != null)
            SelFlipUpBtn.Visibility = actions.FlipUp
                ? Visibility.Visible : Visibility.Collapsed;
        if (SelFlipDownBtn != null)
            SelFlipDownBtn.Visibility = actions.FlipDown
                ? Visibility.Visible : Visibility.Collapsed;
        if (DeleteSelectionBtn != null)
            DeleteSelectionBtn.Visibility = actions.Delete
                ? Visibility.Visible : Visibility.Collapsed;
        if (SelectionBar.Visibility == Visibility.Visible)
            PositionSelectionActions();
        UpdateTableControls();
        if (count == 0 && _compassSelectionActive && _tool == ToolKind.Select)
        {
            _compassSelectionActive = false;
            SelectTool(ToolKind.Pen); // writing resumes
            return;
        }
        if (count == 0) _compassSelectionActive = false;
    }

    /// <summary>Slot reset rule: selection identity change or a
    /// fresh double-tap arm returns Paste slot to Copy. Repeat
    /// paste updates the snapshot itself, so it stays Paste.</summary>
    private void SyncCopyPasteSlot()
    {
        var current = Canvas?.SelectedStrokes.ToList() ?? new();
        int arms = Canvas?.SelectionBarArmCount ?? 0;
        bool sameSelection = current.Count == _copyPasteSelection.Count &&
            current.Zip(_copyPasteSelection)
                .All(pair => ReferenceEquals(pair.First, pair.Second));
        if (_copyPasteSlot == SelectionBarModule.CopyPasteSlot.Paste &&
            (!sameSelection || arms != _copyPasteArmCount))
        {
            _copyPasteSlot = SelectionBarModule.Reset;
            DiagnosticsLog.Artefact(ToolArtefact.SelectionBarShown,
                "reason=copy-paste-slot-reset-to-copy");
        }
        if (_copyPasteSlot == SelectionBarModule.CopyPasteSlot.Copy)
        {
            _copyPasteSelection = current;
            _copyPasteArmCount = arms;
        }
    }

    /// <summary>Shapes-panel Paste button sync (primary paste
    /// route). Called on copy/clear and whenever Shapes opens,
    /// so it is correct after page/tab switches.</summary>
    internal void UpdateShapesPasteButton()
    {
        if (ShapesPasteBtn == null) return;
        bool show = SelectionBarModule.ShapesPasteVisible(
            _clipboardModule.HasInk) && _doc != null;
        ShapesPasteBtn.Visibility = show
            ? Visibility.Visible : Visibility.Collapsed;
        if (show && ShapesPasteText != null)
            ShapesPasteText.Text = _clipboardModule.Count == 1
                ? "Paste copied shape"
                : $"Paste copied shapes ({_clipboardModule.Count})";
    }

    private void ShapesPaste_Click(object sender, RoutedEventArgs e)
    {
        if (!_clipboardModule.HasInk) return;
        PasteSelection();
        ClosePopovers(); // pasted ink visible + selected at once
        UpdateSelectionBar();
    }

    /// <summary>Icons follow the selected shape's right corner
    /// (flips left at the stage edge). Margin is parent-space DIP;
    /// bar size from SelectionBarModule, scaled by UiScale.</summary>
    internal void PositionSelectionActions()
    {
        if (SelectionBar == null || Canvas == null || Stage == null) return;
        if (Canvas.SelectionScreenBounds() is not { } b) return;
        double scale = _uiScale > 0 ? _uiScale : 1;
        var actions = SelectionBarModule.For(true, true);
        double w = SelectionBarModule.BarWidth * scale;
        double h = actions.Height * scale;
        // Hug the shape: 2 DIP gap from its right edge, top-aligned
        // with its top corner (teacher: not far from the shape).
        var (x, y) = ChromeLogic.SelectionActionsPosition(
            b.Left, b.Top, b.Right, w, h,
            Stage.ActualWidth, Stage.ActualHeight, gap: 2);
        SelectionBar.Margin = new Thickness(x, y, 0, 0);
        PositionTableControls(b);
    }

    /// <summary>Table corner +/-: only for exactly one selected
    /// table, compact signs only, no count. Placement is
    /// TableCornerControlsModule's alone.</summary>
    private void UpdateTableControls()
    {
        var table = Canvas?.SelectedTable;
        bool show = table != null && _doc != null;
        if (TableColBar != null)
            TableColBar.Visibility = show
                ? Visibility.Visible : Visibility.Collapsed;
        if (TableRowBar != null)
            TableRowBar.Visibility = show
                ? Visibility.Visible : Visibility.Collapsed;
        if (!show || table == null) return;
        if (TableColPlusBtn != null)
            TableColPlusBtn.IsEnabled =
                TableEditModule.CanResize(table, rows: false, +1);
        if (TableColMinusBtn != null)
            TableColMinusBtn.IsEnabled =
                TableEditModule.CanResize(table, rows: false, -1);
        if (TableRowPlusBtn != null)
            TableRowPlusBtn.IsEnabled =
                TableEditModule.CanResize(table, rows: true, +1);
        if (TableRowMinusBtn != null)
            TableRowMinusBtn.IsEnabled =
                TableEditModule.CanResize(table, rows: true, -1);
        if (Canvas?.SelectionScreenBounds() is { } b)
            PositionTableControls(b);
    }

    private void PositionTableControls(Rect b)
    {
        if (Stage == null || Canvas?.SelectedTable == null) return;
        double scale = _uiScale > 0 ? _uiScale : 1;
        var place = TableCornerControlsModule.Place(
            b.Left, b.Top, b.Right, b.Bottom,
            Stage.ActualWidth, Stage.ActualHeight, scale);
        if (TableColBar != null)
            TableColBar.Margin =
                new Thickness(place.ColumnX, place.ColumnY, 0, 0);
        if (TableRowBar != null)
            TableRowBar.Margin =
                new Thickness(place.RowX, place.RowY, 0, 0);
    }

    private void ResizeSelectedTable(bool rows, int delta)
    {
        if (Canvas?.ResizeSelectedTable(rows, delta) is { } items)
        {
            PushUndo(new UndoEntry(new(), new(), items));
            ScheduleAutosave();
        }
        UpdateTableControls();
    }

    private void TableColPlus_Click(object sender, RoutedEventArgs e) =>
        ResizeSelectedTable(rows: false, +1);
    private void TableColMinus_Click(object sender, RoutedEventArgs e) =>
        ResizeSelectedTable(rows: false, -1);
    private void TableRowPlus_Click(object sender, RoutedEventArgs e) =>
        ResizeSelectedTable(rows: true, +1);
    private void TableRowMinus_Click(object sender, RoutedEventArgs e) =>
        ResizeSelectedTable(rows: true, -1);

    /// <summary>Copy button / Ctrl+C: clipboard only, never an
    /// instant duplicate. The Copy icon is replaced in its own
    /// slot by the Paste icon — no extra popup or space.</summary>
    private void CopySelection()
    {
        if (Canvas == null || !Canvas.HasSelection) return;
        int stored = _clipboardModule.Copy(
            Canvas.SelectedStrokes, ClipboardPageKey());
        if (stored == 0) return;
        DiagnosticsLog.Artefact(ToolArtefact.SelectionCopied,
            $"strokes={stored} kinds=" + string.Join(",",
                Canvas.SelectedStrokes.Select(s => s.Kind).Distinct()));
        _copyPasteSlot = SelectionBarModule.AfterCopy;
        _copyPasteSelection = Canvas.SelectedStrokes.ToList();
        _copyPasteArmCount = Canvas.SelectionBarArmCount;
        DiagnosticsLog.Artefact(ToolArtefact.SelectionBarShown,
            "reason=copy-slot-replaced-by-paste");
        UpdateSelectionBar();
    }

    private void CopySelection_Click(object sender, RoutedEventArgs e)
    {
        if (_copyPasteSlot == SelectionBarModule.CopyPasteSlot.Paste)
        {
            // Repeat paste: slot stays Paste, snapshot follows the
            // pasted selection so the reset rule does not fire.
            PasteSelection(showBar: true);
            _copyPasteSlot = SelectionBarModule.AfterPaste(_copyPasteSlot);
            _copyPasteSelection =
                Canvas?.SelectedStrokes.ToList() ?? new();
            _copyPasteArmCount = Canvas?.SelectionBarArmCount ?? 0;
            UpdateSelectionBar();
        }
        else CopySelection();
    }

    /// <summary>Shapes-panel Paste / Ctrl+V: same slide cascades beside
    /// the original; another slide/tab centres on that page.
    /// One undo unit, pasted ink selected.</summary>
    private void PasteSelection(bool showBar = false)
    {
        if (!_clipboardModule.HasInk || CurrentEntry == null ||
            Canvas.PageSwapPending) return;
        var copies = _clipboardModule.Paste(
            ClipboardPageKey(),
            CurrentEntry.WidthPt, CurrentEntry.HeightPt);
        if (copies.Count == 0) return;
        DiagnosticsLog.Artefact(ToolArtefact.SelectionPasted,
            $"strokes={copies.Count} page={_page + 1}");
        AddPlacedCopies(copies, showBar: showBar);
    }

    /// <summary>Ctrl+D only: instant duplicate beside the
    /// original. The bar's Copy button is clipboard copy.</summary>
    private void DuplicateSelection()
    {
        if (Canvas == null || !Canvas.HasSelection) return;
        AddPlacedCopies(Canvas.SelectedStrokes
            .Select(s => s.Clone(18.0, 18.0)).ToList());
    }

    /// <summary>Adds already-placed copies on the current page
    /// (undoable), selects them for move/flip/copy again.</summary>
    private void AddPlacedCopies(List<Stroke> copies,
                                 bool showBar = false)
    {
        if (CurrentEntry == null || copies.Count == 0) return;
        foreach (var copy in copies)
        {
            copy.Page = _page;
            copy.PageId = CurrentEntry.Id;
        }
        _strokes.AddRange(copies);
        PushUndo(new UndoEntry(copies, new()));
        RefreshCanvasStrokes();
        Canvas.SetSelection(copies, showBar: showBar);
        ScheduleAutosave();
        UpdateSelectionBar();
    }

    /// <summary>Four flip directions: mirrored copy touching
    /// the original on the chosen side. Original stays; one
    /// undo removes the adjacent copies.</summary>
    private void FlipLeft_Click(object sender, RoutedEventArgs e) =>
        FlipSelection(FlipDirection.Left);
    private void FlipRight_Click(object sender, RoutedEventArgs e) =>
        FlipSelection(FlipDirection.Right);
    private void FlipUp_Click(object sender, RoutedEventArgs e) =>
        FlipSelection(FlipDirection.Up);
    private void FlipDown_Click(object sender, RoutedEventArgs e) =>
        FlipSelection(FlipDirection.Down);

    private void FlipSelection(FlipDirection direction)
    {
        if (Canvas == null || !Canvas.HasSelection ||
            CurrentEntry == null) return;
        var copies = Canvas.CreateFlipAdjacent(direction);
        if (copies.Count == 0) { UpdateSelectionBar(); return; }
        AddPlacedCopies(copies, showBar: true);
    }

    private void DeleteSelection_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas == null || !Canvas.HasSelection) return;
        var removed = Canvas.SelectedStrokes.ToList();
        foreach (var s in removed) _strokes.Remove(s);
        Canvas.ClearSelection();
        PushUndo(new UndoEntry(new(), removed));
        RefreshCanvasStrokes();
        ScheduleAutosave();
        UpdateSelectionBar();
    }

}
