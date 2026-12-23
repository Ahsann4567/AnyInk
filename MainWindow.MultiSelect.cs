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
/// Colour button) opens palette + wheel. Picking a colour recolours an
/// added blank page immediately and becomes the sticky default for all
/// subsequent Add Page until changed again (this session only; a
/// fresh app start defaults to the slide colour again).
/// On an original PDF page it only sets that sticky default — original
/// content is never recoloured.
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
    private LibraryEntry? _libraryTapEntry;
    private Point _libraryTapPos;
    private LibraryEntry? _libraryAnchorEntry;

    private int _pageColourTarget = -1;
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
        if (index < _thumbs.Count) _thumbs[index].IsChecked = isChecked;
    }

    private void UpdateThumbHeader()
    {
        int count = _thumbCheckedIds.Count;
        if (ThumbSelectedText != null)
            ThumbSelectedText.Text = count > 0 ? $"{count} selected" : "";
        if (ThumbDeleteText != null)
            ThumbDeleteText.Text = count > 0 ? $"Delete ({count})" : "Delete";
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

    private void OpenPageColour(int index)
    {
        if (_doc == null || index < 0 || index >= _pages.Count) return;
        _pageColourTarget = index;
        var entry = _pages[index];
        if (PageColourHint != null)
            PageColourHint.Text = entry.IsBlank
                ? "This added page recolours at once. New pages will also " +
                  "use this colour until you change it."
                : "Original slide stays as it is. New pages will use this " +
                  "colour until you change it.";
        string current = entry.IsBlank
            ? entry.FillColor ?? "#FFFFFFFF"
            : _stickyPageColor ?? "#FFFFFFFF";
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

        if (_pageColourTarget >= 0 && _pageColourTarget < _pages.Count)
        {
            var entry = _pages[_pageColourTarget];
            if (entry.IsBlank && entry.FillColor != parsed)
            {
                entry.FillColor = parsed;
                if (_pageColourTarget < _thumbs.Count)
                {
                    var brush = new SolidColorBrush(ParseHexColor(parsed));
                    _thumbs[_pageColourTarget].ThumbBackground = brush;
                    _thumbs[_pageColourTarget].SwatchBrush = brush;
                    _thumbs[_pageColourTarget].Thumbnail = null;
                }
                _thumbsLoaded = false;
                if (ThumbsPanel.Visibility == Visibility.Visible)
                    _ = LoadThumbnailsAsync();
                // Neighbours are prefetched: drop the stale bitmap
                // even when the recoloured page is not current.
                _pageCache.Remove(_pageColourTarget);
                if (_pageColourTarget == _page)
                {
                    ClearRenderCache();
                    _ = RenderCurrentPageAsync();
                }
                ScheduleAutosave();
            }
        }
        SyncPageColourUi(parsed);
        // Refresh every swatch so the sticky colour is visible at a glance.
        var stickyBrush = new SolidColorBrush(ParseHexColor(parsed));
        for (int i = 0; i < _thumbs.Count && i < _pages.Count; i++)
            if (!_pages[i].IsBlank) _thumbs[i].SwatchBrush = stickyBrush;
        UpdateThumbHeader();
    }

    private void PageColourDone_Click(object sender, RoutedEventArgs e)
    {
        if (PageColourPop != null) PageColourPop.Visibility = Visibility.Collapsed;
    }

    // ----- Selected ink: copy / paste / duplicate -----

    private readonly List<Stroke> _clipboard = new();
    private int _pasteCount;

    private void UpdateSelectionBar()
    {
        if (SelectionBar == null) return;
        int count = Canvas?.SelectedStrokes.Count ?? 0;
        // Always sync visibility first: the compass auto-return-to-pen
        // below must never leave a stale bar on screen (Done / Delete /
        // tap-elsewhere after duplicating a compass shape).
        SelectionBar.Visibility = count > 0 && _doc != null
            ? Visibility.Visible : Visibility.Collapsed;
        if (SelectionBar.Visibility == Visibility.Visible)
            PositionSelectionActions();
        if (count == 0 && _compassSelectionActive && _tool == ToolKind.Select)
        {
            _compassSelectionActive = false;
            SelectTool(ToolKind.Pen); // writing resumes
            return;
        }
        if (count == 0) _compassSelectionActive = false;
    }

    /// <summary>Icons follow the selected shape's right corner
    /// (flips left at the stage edge). Margin is in unscaled units,
    /// so divide the stage-DIP target by the responsive scale.</summary>
    internal void PositionSelectionActions()
    {
        if (SelectionBar == null || Canvas == null || Stage == null) return;
        if (Canvas.SelectionScreenBounds() is not { } b) return;
        double scale = _uiScale > 0 ? _uiScale : 1;
        double w = 54 * scale, h = 142 * scale;
        // Hug the shape: 2 DIP gap from its right edge, top-aligned
        // with its top corner (teacher: not far from the shape).
        var (x, y) = ChromeLogic.SelectionActionsPosition(
            b.Left, b.Top, b.Right, w, h,
            Stage.ActualWidth, Stage.ActualHeight, gap: 2);
        SelectionBar.Margin = new Thickness(x, y, 0, 0); // margin is parent-space DIP
    }

    private void CopySelection()
    {
        if (Canvas == null || !Canvas.HasSelection) return;
        _clipboard.Clear();
        _clipboard.AddRange(Canvas.SelectedStrokes.Select(s => s.Clone()));
        _pasteCount = 0;
    }

    private void PasteSelection()
    {
        if (_clipboard.Count == 0 || CurrentEntry == null ||
            Canvas.PageSwapPending) return;
        _pasteCount++;
        AddCopies(_clipboard, 18.0 * _pasteCount);
    }

    private void DuplicateSelection()
    {
        if (Canvas == null || !Canvas.HasSelection) return;
        AddCopies(Canvas.SelectedStrokes.ToList(), 18.0);
    }

    /// <summary>Adds offset copies on the current page (undoable),
    /// selects the copies so they can be moved/duplicated again.</summary>
    private void AddCopies(IReadOnlyList<Stroke> sources, double offset)
    {
        if (CurrentEntry == null || sources.Count == 0) return;
        var copies = sources.Select(s =>
        {
            var copy = s.Clone(offset, offset);
            copy.Page = _page;
            copy.PageId = CurrentEntry.Id;
            return copy;
        }).ToList();
        _strokes.AddRange(copies);
        PushUndo(new UndoEntry(copies, new()));
        RefreshCanvasStrokes();
        Canvas.SetSelection(copies);
        ScheduleAutosave();
    }

    private void DuplicateSelection_Click(object sender, RoutedEventArgs e) =>
        DuplicateSelection();

    private void DeleteSelection_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas == null || !Canvas.HasSelection) return;
        var removed = Canvas.SelectedStrokes.ToList();
        foreach (var s in removed) _strokes.Remove(s);
        Canvas.ClearSelection();
        PushUndo(new UndoEntry(new(), removed));
        RefreshCanvasStrokes();
        ScheduleAutosave();
    }

    private void DoneSelection_Click(object sender, RoutedEventArgs e)
    {
        // Dismiss bar + handles at once. In Shapes, Done stays in
        // Shapes (next shape/table right away); from Select/Lasso/
        // Pointer/compass it returns to pen writing as before.
        _compassSelectionActive = false;
        if (SelectionBar != null) SelectionBar.Visibility = Visibility.Collapsed;
        Canvas?.ClearSelection();
        if (_tool != ToolKind.Shapes)
            SelectTool(ToolKind.Pen); // back to writing
        UpdateSelectionBar();
    }
}
