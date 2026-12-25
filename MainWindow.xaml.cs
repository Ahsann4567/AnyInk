using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AhsAnnotate.Controls;
using AhsAnnotate.Models;
using AhsAnnotate.Services;
using Microsoft.Win32;

namespace AhsAnnotate;

public partial class MainWindow : Window
{
    private enum ViewMode { FitWidth, FitPage, Free }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Block OS gesture messages from the start, not only
        // after the first fullscreen toggle (outside-review
        // lag finding, verified). Restored on app close.
        Services.WindowsTouchGestures.ApplyEarly(
            PresentationSource.FromVisual(this)
                as System.Windows.Interop.HwndSource);
    }

    private OpenDocument? _doc;
    private int _page;
    /// <summary>Live page sequence (original + added blank − deleted).
    /// _page indexes into this list, never directly into the source.</summary>
    private List<PageEntry> _pages = new();
    private List<Stroke> _strokes = new();

    private PageEntry? CurrentEntry =>
        _page >= 0 && _page < _pages.Count ? _pages[_page] : null;
    private int LivePageCount => _pages.Count;
    // Mirrors of the active tab's stacks (see MainWindow.Tabs.cs).
    private Stack<UndoEntry> _undo = new();
    private Stack<UndoEntry> _redo = new();

    private ViewMode _mode = ViewMode.FitWidth;
    private bool _applyingFit;
    private bool _pendingFit;
    private bool _fullscreen;
    // Movement-lock fullscreen session: prior mode to restore on
    // exit, and whether the teacher manually chose a mode during
    // this fullscreen session (menu/K) — manual sticks across
    // page swaps and out of fullscreen (MoveLockLogic).
    private MoveLock _lockBeforeFullscreen = MoveLock.Free;
    private bool _lockManualInFullscreen;
    private WindowState _prevState;
    private WindowStyle _prevStyle;
    private ResizeMode _prevResize;
    private bool _prevTopmost;
    private Rect _prevBounds;
    private double _topBarHeight;
    private double _fullscreenShiftApplied;

    // Page render cache: previous / current / next bitmaps only, at the
    // current render DPI, so slide changes swap instantly with no white
    // flash and no transition effect. Latest render request always wins.
    private readonly Dictionary<int, BitmapSource> _pageCache = new();
    private OpenDocument? _cacheDoc;
    private int _cacheDpi;
    private OpenDocument? _displayedDoc;
    private string? _displayedPageId;
    private int _pendingEntryDirection;
    // Slide-change latency diagnostics (weak-PC speed point
    // 2026-12-24): GoToPage stamps, SwapToPage reports ms +
    // instant/waited so the log proves flip speed.
    private long _slideChangeStartTicks;
    private string _slideCacheState = "none";
    private string _slideChangeSource = "";
    private bool _fitWidthOnNextSwap;
    private int _renderSeq;
    private CancellationTokenSource? _renderCts;
    private CancellationTokenSource? _prefetchCts;
    private readonly DispatcherTimer _renderTimer;
    private readonly DispatcherTimer _autosaveTimer;
    private readonly Models.FrameTelemetry _frameTelemetry = new();
    private TimeSpan _lastFrameTime;
    private CancellationTokenSource? _thumbCts;
    private bool _thumbsLoaded;
    private bool _thumbsLoading;
    private bool _thumbsLoadRequested;
    private OpenDocument? _thumbsDoc;
    private DateTime _lastStyleUndoUtc;
    private bool _suppressThumbSelection;
    /// <summary>True once the window starts closing (incl. update restart):
    /// timers and async continuations must not touch UI after this.</summary>
    private bool _closing;

    /// <summary>Page insert/delete, undoable with its annotations.</summary>
    private sealed record PageOp(PageEntry Entry, int Index, bool WasInsert,
                                 List<Stroke> PageStrokes);

    /// <summary>Undo unit: added/removed strokes, select-tool transforms,
    /// or a page insert/delete.</summary>
    private sealed record PageColourOp(PageEntry Entry, string Before, string After);

    private sealed record UndoEntry(List<Stroke> Added, List<Stroke> Removed,
                                    List<TransformItem>? Transforms = null,
                                    PageOp? Page = null,
                                    List<PageOp>? Pages = null,
                                    (int From, int To)? Move = null,
                                    List<PageColourOp>? PageColours = null);

    private readonly string? _initialFile;

    /// <summary>
    /// Belt-and-braces after InitializeComponent: if the generated Connect()
    /// ever leaves a named field null (stale BAML / namescope mismatch —
    /// the v0.2.4 startup crash), resolve it from the namescope instead of
    /// crashing on first use.
    /// </summary>
    private void EnsureNamedElements()
    {
        PenPop ??= FindName("PenPop") as Border;
        HighlighterPop ??= FindName("HighlighterPop") as Border;
        EraserPop ??= FindName("EraserPop") as Border;
        ShapesPop ??= FindName("ShapesPop") as Border;
        GeometryPop ??= FindName("GeometryPop") as Border;
        GeometryBtn ??= FindName("GeometryBtn") as Button;
        TextBtn ??= FindName("TextBtn") as Button;
        RecentFilesPanel ??= FindName("RecentFilesPanel") as WrapPanel;
        RecentEmptyText ??= FindName("RecentEmptyText") as TextBlock;
        RadialCanvas ??= FindName("RadialCanvas") as System.Windows.Controls.Canvas;
        Canvas ??= FindName("Canvas") as Controls.PageCanvas;
        Stage ??= FindName("Stage") as Grid;
        Toolbar ??= FindName("Toolbar") as Border;
        Grip ??= FindName("Grip") as Border;
        PointerBtn ??= FindName("PointerBtn") as Button;
        PenBtn ??= FindName("PenBtn") as Button;
        HighlighterBtn ??= FindName("HighlighterBtn") as Button;
        EraserBtn ??= FindName("EraserBtn") as Button;
        SelectBtn ??= FindName("SelectBtn") as Button;
        SelectPop ??= FindName("SelectPop") as Border;
        SelectBtnIcon ??= FindName("SelectBtnIcon") as System.Windows.Shapes.Path;
        SelectLassoBtn ??= FindName("SelectLassoBtn") as Button;
        SelectRectBtn ??= FindName("SelectRectBtn") as Button;
        EraserPartialBtn ??= FindName("EraserPartialBtn") as Button;
        EraserStrokeBtn ??= FindName("EraserStrokeBtn") as Button;
        EraserClearBtn ??= FindName("EraserClearBtn") as Button;
        StampPanel ??= FindName("StampPanel") as System.Windows.Controls.Primitives.UniformGrid;
        StampPanelBorder ??= FindName("StampPanelBorder") as Border;
        ShapesBtn ??= FindName("ShapesBtn") as Button;
        ShapeSlotPanel ??= FindName("ShapeSlotPanel") as System.Windows.Controls.Primitives.UniformGrid;
        ShapeThickSlider ??= FindName("ShapeThickSlider") as Slider;
        ShapePreviewDot ??= FindName("ShapePreviewDot") as System.Windows.Shapes.Ellipse;
        ShapeThickValue ??= FindName("ShapeThickValue") as TextBlock;
        IntelligentToggleBtn ??= FindName("IntelligentToggleBtn") as Button;
        IntelligentToggleText ??= FindName("IntelligentToggleText") as TextBlock;
        ShapeHintText ??= FindName("ShapeHintText") as TextBlock;
        KeypadPanel ??= FindName("KeypadPanel") as System.Windows.Controls.Primitives.UniformGrid;
        GoToDisplay ??= FindName("GoToDisplay") as TextBlock;
        GoToLabel ??= FindName("GoToLabel") as TextBlock;
        GoToBox ??= FindName("GoToBox") as TextBox;
        RulerBtn ??= FindName("RulerBtn") as Button;
        ProtractorBtn ??= FindName("ProtractorBtn") as Button;
        FitWidthBtn ??= FindName("FitWidthBtn") as Button;
        FitPageBtn ??= FindName("FitPageBtn") as Button;
        FreeZoomBtn ??= FindName("FreeZoomBtn") as Button;
        ToolbarFitBtn ??= FindName("ToolbarFitBtn") as Button;
        PrevTabBtn ??= FindName("PrevTabBtn") as Button;
        NextTabBtn ??= FindName("NextTabBtn") as Button;
        UndoBtn ??= FindName("UndoBtn") as Button;
        RedoBtn ??= FindName("RedoBtn") as Button;
        ZoomLabel ??= FindName("ZoomLabel") as TextBlock;
        ZoomInBtn ??= FindName("ZoomInBtn") as Button;
        ZoomOutBtn ??= FindName("ZoomOutBtn") as Button;
        ScreenToolbarBtn ??= FindName("ScreenToolbarBtn") as Button;
        ColorPanel ??= FindName("ColorPanel") as StackPanel;
        PenTypePanel ??= FindName("PenTypePanel") as System.Windows.Controls.Primitives.UniformGrid;
        HlTrayPanel ??= FindName("HlTrayPanel") as System.Windows.Controls.Primitives.UniformGrid;
        PenSlotPanel ??= FindName("PenSlotPanel") as System.Windows.Controls.Primitives.UniformGrid;
        HlSlotPanel ??= FindName("HlSlotPanel") as System.Windows.Controls.Primitives.UniformGrid;
        PenThickSlider ??= FindName("PenThickSlider") as Slider;
        HlThickSlider ??= FindName("HlThickSlider") as Slider;
        PenPreviewDot ??= FindName("PenPreviewDot") as System.Windows.Shapes.Ellipse;
        HlPreviewDot ??= FindName("HlPreviewDot") as System.Windows.Shapes.Ellipse;
        PenThickValue ??= FindName("PenThickValue") as TextBlock;
        HlThickValue ??= FindName("HlThickValue") as TextBlock;
        ShapePanel ??= FindName("ShapePanel") as System.Windows.Controls.Primitives.UniformGrid;
        ThicknessPanel ??= FindName("ThicknessPanel") as StackPanel;
        ThumbsPanel ??= FindName("ThumbsPanel") as Border;
        LibraryPanel ??= FindName("LibraryPanel") as Border;
        GoToOverlay ??= FindName("GoToOverlay") as Border;
        ThumbAddBtn ??= FindName("ThumbAddBtn") as Button;
        ThumbDeleteBtn ??= FindName("ThumbDeleteBtn") as Button;
        ThumbsList ??= FindName("ThumbsList") as ListBox;
        AddPageToolbarBtn ??= FindName("AddPageToolbarBtn") as Button;
        CompassBtn ??= FindName("CompassBtn") as Button;
        DividerBtn ??= FindName("DividerBtn") as Button;
        SetSquare45Btn ??= FindName("SetSquare45Btn") as Button;
        SetSquare60Btn ??= FindName("SetSquare60Btn") as Button;
        DrafterBtn ??= FindName("DrafterBtn") as Button;
        ColorWheelControl ??= FindName("ColorWheelControl") as Controls.ColorWheel;
        HlColorWheelControl ??= FindName("HlColorWheelControl") as Controls.ColorWheel;
        BrightnessSlider ??= FindName("BrightnessSlider") as Slider;
        HlBrightnessSlider ??= FindName("HlBrightnessSlider") as Slider;
        HexBox ??= FindName("HexBox") as TextBox;
        HlHexBox ??= FindName("HlHexBox") as TextBox;
        RecentPanel ??= FindName("RecentPanel") as WrapPanel;
        HlRecentPanel ??= FindName("HlRecentPanel") as WrapPanel;
        RecentLabel ??= FindName("RecentLabel") as TextBlock;
        HlRecentLabel ??= FindName("HlRecentLabel") as TextBlock;
        CurrentColorPreview ??= FindName("CurrentColorPreview") as Border;
        HlCurrentColorPreview ??= FindName("HlCurrentColorPreview") as Border;
        ShapeColorWheelControl ??= FindName("ShapeColorWheelControl") as Controls.ColorWheel;
        ShapeBrightnessSlider ??= FindName("ShapeBrightnessSlider") as Slider;
        ShapeHexBox ??= FindName("ShapeHexBox") as TextBox;
        ShapeCurrentColorPreview ??= FindName("ShapeCurrentColorPreview") as Border;
        AboutOverlay ??= FindName("AboutOverlay") as Border;
        AboutVersionText ??= FindName("AboutVersionText") as TextBlock;
        ThumbSelectBtn ??= FindName("ThumbSelectBtn") as Button;
        ThumbColourBtn ??= FindName("ThumbColourBtn") as Button;
        ThumbColourSwatch ??= FindName("ThumbColourSwatch") as Border;
        ThumbSelectedText ??= FindName("ThumbSelectedText") as TextBlock;
        ThumbDeleteText ??= FindName("ThumbDeleteText") as TextBlock;
        ThumbColourText ??= FindName("ThumbColourText") as TextBlock;
        ThumbDuplicateBtn ??= FindName("ThumbDuplicateBtn") as Button;
        ThumbDuplicateText ??= FindName("ThumbDuplicateText") as TextBlock;
        ThumbExportBtn ??= FindName("ThumbExportBtn") as Button;
        ThumbExportText ??= FindName("ThumbExportText") as TextBlock;
        ThumbAllBtn ??= FindName("ThumbAllBtn") as Button;
        LibrarySelectBtn ??= FindName("LibrarySelectBtn") as Button;
        LibraryRemoveBtn ??= FindName("LibraryRemoveBtn") as Button;
        LibraryRemoveText ??= FindName("LibraryRemoveText") as TextBlock;
        LibrarySelectedText ??= FindName("LibrarySelectedText") as TextBlock;
        PageColourPop ??= FindName("PageColourPop") as Border;
        PageColourWheel ??= FindName("PageColourWheel") as Controls.ColorWheel;
        PageBrightnessSlider ??= FindName("PageBrightnessSlider") as Slider;
        PageColourHint ??= FindName("PageColourHint") as TextBlock;
        PageColourPreview ??= FindName("PageColourPreview") as Border;
        PageColourHexBox ??= FindName("PageColourHexBox") as TextBox;
        SelectionBar ??= FindName("SelectionBar") as Border;
        CopySelectionBtn ??= FindName("CopySelectionBtn") as Button;
        ShapesPasteBtn ??= FindName("ShapesPasteBtn") as Button;
        ShapesPasteText ??= FindName("ShapesPasteText") as TextBlock;
        SelFlipLeftBtn ??= FindName("SelFlipLeftBtn") as Button;
        SelFlipRightBtn ??= FindName("SelFlipRightBtn") as Button;
        SelFlipUpBtn ??= FindName("SelFlipUpBtn") as Button;
        SelFlipDownBtn ??= FindName("SelFlipDownBtn") as Button;
        DeleteSelectionBtn ??= FindName("DeleteSelectionBtn") as Button;
        TableColBar ??= FindName("TableColBar") as Border;
        TableRowBar ??= FindName("TableRowBar") as Border;
        TableColPlusBtn ??= FindName("TableColPlusBtn") as Button;
        TableColMinusBtn ??= FindName("TableColMinusBtn") as Button;
        TableRowPlusBtn ??= FindName("TableRowPlusBtn") as Button;
        TableRowMinusBtn ??= FindName("TableRowMinusBtn") as Button;
        ToolbarPill ??= FindName("ToolbarPill") as Border;
        ClockText ??= FindName("ClockText") as OutlinedText;
        ClockBtn ??= FindName("ClockBtn") as Button;
        ClockBtnText ??= FindName("ClockBtnText") as TextBlock;
        TopBarContent ??= FindName("TopBarContent") as Grid;
        ToolbarContent ??= FindName("ToolbarContent") as StackPanel;
        ToolbarGlass ??= FindName("ToolbarGlass") as Border;
        DockOverlay ??= FindName("DockOverlay") as System.Windows.Controls.Canvas;
        DockGlow ??= FindName("DockGlow") as System.Windows.Shapes.Ellipse;
        DockActiveDot ??= FindName("DockActiveDot") as System.Windows.Shapes.Ellipse;
        DockLabel ??= FindName("DockLabel") as Border;
        DockLabelText ??= FindName("DockLabelText") as TextBlock;
        OpenBtn ??= FindName("OpenBtn") as MenuItem;
        TabBar ??= FindName("TabBar") as Border;
        TabBarContent ??= FindName("TabBarContent") as DockPanel;
        TabStrip ??= FindName("TabStrip") as StackPanel;
        TabPlusBtn ??= FindName("TabPlusBtn") as Button;
        SaveProjectBtn ??= FindName("SaveProjectBtn") as MenuItem;
    }

    public MainWindow(string? initialFile)
    {
        _initialFile = initialFile;
        InitializeComponent();
        EnsureNamedElements();
        InitFullscreenGuard(); // before touch-reset: logs contacts
        InitFullscreenTransition();
        // Raw WM_POINTER fast path (Note raw-touch method, own
        // code): ink starts on the first sample, WPF touch adopts.
        if (Canvas != null) _ = new Services.RawPointerInput(this, Canvas);
        // Window deactivated mid-contact (Alt-Tab, OS gesture):
        // clear touch/palm state so no phantom contact survives.
        Deactivated += (_, _) =>
        {
            Canvas?.EscapeStickyGeometry(
                Models.GeometryEscapeReason.WindowDeactivated);
            Canvas?.ResetTouchInput();
        };
        WireGeometryEscapePresses();

        _renderTimer = new DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(
              Services.GraphicsInfo.Profile.RenderDelayMs) };
        _renderTimer.Tick += (_, _) => { _renderTimer.Stop(); _ = RenderCurrentPageAsync(); };

        // Strong autosave: at most ~150 ms after every ink change
        // (weak PC: 600 ms debounce, see HardwareProfile).
        _autosaveTimer = new DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(
              Services.GraphicsInfo.Profile.AutosaveDelayMs) };
        _autosaveTimer.Tick += (_, _) =>
        {
            _autosaveTimer.Stop();
            SaveCurrentBackground();
        };

        // Local frame telemetry (ring buffer, no disk/network):
        // About shows p50/p95 so lag tuning is measured on the
        // actual board, not guessed.
        CompositionTarget.Rendering += (_, e) =>
        {
            var t = ((RenderingEventArgs)e).RenderingTime;
            if (_lastFrameTime != TimeSpan.Zero)
            {
                double frameMs = (t - _lastFrameTime).TotalMilliseconds;
                _frameTelemetry.Record(frameMs);
                Services.DiagnosticsLog.RecordFrame(
                    frameMs, Canvas?.IsInkActive == true);
            }
            _lastFrameTime = t;
        };
        BuildToolbar();
        // Gemini minimal UI trial: applied once, counter/event
        // only (no per-frame cost, writing path untouched).
        Services.DiagnosticsLog.Artefact(ToolArtefact.GeminiUiApplied,
            $"canvas={GeminiUiModule.Canvas} accent={GeminiUiModule.Accent} " +
            $"features={GeminiUiModule.FeatureChecklist.Length}");
        WireZoomHoldButtons();
        WireScreenPress();
        SelectTool(ToolKind.Pen);
        UpdateSegButtons();
        UpdateUndoButtons();

        if (Canvas != null)
        {
        Canvas.ViewChanged += (_, _) =>
        {
            // Fires on EVERY pan move: touch UI only on real change,
            // rewriting label/buttons per move churned layout (lag).
            if (ZoomLabel != null)
            {
                string zoom = Canvas.ZoomPercent + "%";
                if (ZoomLabel.Text != zoom) ZoomLabel.Text = zoom;
            }
            if (!_applyingFit && _doc != null && _mode != ViewMode.Free)
            {
                _mode = ViewMode.Free;
                UpdateSegButtons();
            }
            ScheduleRender();
            if (Canvas.HasSelection) PositionSelectionActions();
        };
        Canvas.StrokeCompleted += stroke =>
        {
            stroke.Page = _page;
            stroke.PageId = CurrentEntry?.Id ?? "";
            _strokes.Add(stroke);
            PushUndo(new UndoEntry(new() { stroke }, new()));
            RefreshCanvasStrokes();
            ScheduleAutosave();
        };
        Canvas.StrokesErased += erased =>
        {
            // Clear-all is one-shot: back to Partial after the tap.
            if (_eraserMode == EraserMode.ClearAll)
            {
                _eraserMode = EraserMode.Partial;
                Canvas.EraserMode = EraserMode.Partial;
                UpdateEraserModeButtons();
                ScheduleInkSave();
            }
            foreach (var s in erased) _strokes.Remove(s);
            PushUndo(new UndoEntry(new(), erased));
            RefreshCanvasStrokes();
            ScheduleAutosave();
        };
        Canvas.StrokesReplaced += (removed, added) =>
        {
            foreach (var s in removed) _strokes.Remove(s);
            foreach (var s in added)
            {
                s.Page = _page;
                s.PageId = CurrentEntry?.Id ?? s.PageId;
                if (!_strokes.Contains(s)) _strokes.Add(s);
            }
            PushUndo(new UndoEntry(added, removed));
            RefreshCanvasStrokes();
            ScheduleAutosave();
        };
        Canvas.SelectionTransformed += items =>
        {
            PushUndo(new UndoEntry(new(), new(), items));
            RefreshCanvasStrokes();
            ScheduleAutosave();
        };
        Canvas.PageChangeRequested += direction =>
        {
            if (_doc == null) return;
            int target = _page + direction;
            if (target < 0 || target >= LivePageCount) return;
            // Reading-flow entry offset is applied at bitmap swap time, so
            // the old slide never jumps while the new one loads.
            GoToPage(target, direction, "swipe");
        };
        Canvas.RadialMenuRequested += ShowRadialMenu;
        Canvas.TextTapRequested += OnTextTapRequested;
        // Writing starts -> pen/colour window, other popovers and the
        // slide panel hide at once; tapping pen again reopens options.
        Canvas.WritingStarted += (_, _) =>
        {
            UpdateCursorVisibility(); // no cursor while writing
            ClosePopovers();
            if (ThumbsPanel != null)
                ThumbsPanel.Visibility = Visibility.Collapsed;
        };
        // Any tool pressing the page (Pointer/Select/Laser too,
        // mouse/finger/stylus) closes the thumbnail panel, exactly
        // like pen writing. Panel-internal presses never reach the
        // canvas, so reorder/multi-select inside it keep working.
        Canvas.PageInteractionStarted += (_, _) =>
        {
            if (ThumbsPanel?.Visibility == Visibility.Visible)
                ThumbsPanel.Visibility = Visibility.Collapsed;
        };
        }

        if (Stage != null) Stage.SizeChanged += (_, _) =>
        {
            if (_pendingFit && Stage.ActualWidth > 0)
            {
                _pendingFit = false;
                ApplyFit(ViewMode.FitWidth);
            }
            // Any other resize deliberately does NOT refit the page.
        };

        // Sticky page colour is session-only by design: every app
        // start, Add Page defaults to the source slide colour again;
        // only a manual colour change this session makes subsequent
        // new pages follow the changed colour.
        InitChrome();
        InitMultiSelect();
        InitLibrary(initialFile);
        InitUpdate();
        InitShellIntegration();
    }

    // ----- Document open / pages -----

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        try { await Open_ClickAsync(); }
        catch (Exception ex) { ErrorLog.Append(ex, "Open_Click"); }
    }

    private async Task Open_ClickAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open PDFs, PowerPoint, images or projects (select many)",
            Multiselect = true,
            Filter = "PDF, PowerPoint, images and projects|*.pdf;*.pptx;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.ink;*.AhsAn;*.anyink;*.ahsa|PDF files|*.pdf|PowerPoint|*.pptx|Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|AnyInk project|*.ink;*.AhsAn;*.anyink;*.ahsa|All files|*.*"
        };
        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
            await AddPathsAsync(dialog.FileNames, recursiveFolders: false, activate: true);
    }

    private List<Stroke> CurrentPageStrokes() =>
        CurrentEntry is { } entry
            ? PageSequence.StrokesFor(_strokes, entry)
            : new List<Stroke>();

    private void RefreshCanvasStrokes()
    {
        // Swap pending: old slide+ink stay displayed; pushing the
        // target page's ink now would flash it over the old slide.
        // SwapToPage sets the correct strokes at swap time.
        if (Canvas.PageSwapPending) return;
        Canvas.SetStrokes(CurrentPageStrokes());
    }

    /// <summary>Slide changer move. entryDirection is the landing:
    /// +1 flush at the new page's top, -1 flush at its bottom
    /// (sequential continuation, no gap — see
    /// ViewGeometry.ContinuationOffsetY), 0 keep the current offset
    /// (internal moves like add-page). Applied at bitmap swap so the
    /// old slide never jumps while the new one loads.</summary>
    private void GoToPage(int page, int entryDirection = 0,
                          string source = "nav")
    {
        Canvas?.EscapeStickyGeometry(Models.GeometryEscapeReason.Page);
        if (_doc == null || LivePageCount == 0) return;
        page = Math.Clamp(page, 0, LivePageCount - 1);
        if (page == _page && ReferenceEquals(_displayedDoc, _doc) &&
            _displayedPageId == CurrentEntry?.Id) return;
        int fromPage = _page;
        _slideChangeStartTicks =
            System.Diagnostics.Stopwatch.GetTimestamp();
        _slideChangeSource = source;
        var pageSw = System.Diagnostics.Stopwatch.StartNew();
        _page = page;
        _pendingEntryDirection = entryDirection;
        if (_activeEntry != null) _activeEntry.Page = page;
        // Zoom stays exactly as the user left it; position only moves
        // by the entry landing above. The old slide (bitmap + ink)
        // stays on screen until the new bitmap
        // is ready, then they swap instantly — no white, no effect.
        if (!ReferenceEquals(_displayedDoc, _doc) ||
            _displayedPageId != CurrentEntry?.Id)
        {
            Canvas!.PageSwapPending = true;
            Canvas.ClearSelection(); // old page selection must not act
        }
        else
        {
            // Navigated away and back before the render landed:
            // displayed page already matches, so pending must clear
            // here or ink stays blocked on the displayed page.
            Canvas!.PageSwapPending = false;
            _pendingEntryDirection = 0;
        }
        UpdatePageUi();
        ScheduleSessionSave();
        Services.DiagnosticsLog.Log("page", $"change {fromPage+1}->{page+1}/{LivePageCount} dir={entryDirection} ui={pageSw.ElapsedMilliseconds}ms");
        _ = RenderCurrentPageAsync();
    }

    private void UpdatePageUi()
    {
        if (CountBtn == null || PageSlider == null || ThumbsList == null) return;
        CountBtn.Content = _doc == null ? "– / –" : $"{_page + 1} / {LivePageCount}";
        if (GoToBox != null && GoToOverlay?.Visibility != Visibility.Visible)
            GoToBox.Text = _doc == null ? "" : (_page + 1).ToString();
        _suppressSlider = true;
        PageSlider.Maximum = Math.Max(1, LivePageCount);
        PageSlider.Value = _page + 1;
        _suppressSlider = false;
        if (_page >= 0 && ThumbsList.Items.Count > _page &&
            ThumbsPanel?.Visibility == Visibility.Visible)
        {
            _suppressThumbSelection = true;
            ThumbsList.SelectedIndex = _page;
            if (ThumbsList.SelectedItem != null)
                ThumbsList.ScrollIntoView(ThumbsList.SelectedItem);
            _suppressThumbSelection = false;
        }
    }

    private void PrevPage_Click(object sender, RoutedEventArgs e) => GoToPage(_page - 1, -1, "button");
    private void NextPage_Click(object sender, RoutedEventArgs e) => GoToPage(_page + 1, 1, "button");

    private void Count_Click(object sender, RoutedEventArgs e)
    {
        // Slide count toggles the thumbnail list (with slider + go-to box).
        bool show = ThumbsPanel.Visibility != Visibility.Visible;
        ThumbsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            // Open path defers thumbnail build; opening the panel
            // before that background build lands builds now.
            if (!ReferenceEquals(_thumbsDoc, _doc) ||
                _thumbs.Count != LivePageCount)
                BuildThumbnails();
            UpdatePageUi();
            _ = LoadThumbnailsAsync();
        }
    }

    private void ThumbsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressThumbSelection) return;
        // Multi-select gestures only toggle checkmarks (handled on
        // mouse-up); they must not navigate away from the lesson.
        if (_thumbSelectMode ||
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
            return;
        if (ThumbsList.SelectedIndex >= 0)
            GoToPage(ThumbsList.SelectedIndex,
                     ViewGeometry.EntryDirectionFor(_page, ThumbsList.SelectedIndex));
    }

    // ----- Rendering -----

    private void ScheduleRender()
    {
        if (_doc == null) return;
        if (_doc.IsImage && CurrentEntry?.OriginalIndex != null) return;
        // Pan/scroll at an already-rendered DPI needs no re-render.
        if (ReferenceEquals(_cacheDoc, _doc) && _cacheDpi == DesiredDpi() &&
            _pageCache.ContainsKey(_page) &&
            ReferenceEquals(_displayedDoc, _doc) &&
            _displayedPageId == CurrentEntry?.Id)
            return;
        _renderTimer.Stop();
        _renderTimer.Start();
    }

    private int DesiredDpi()
    {
        if (_doc == null || CurrentEntry == null) return 150;
        // HardwareProfile.PageRenderDpi: strong reproduces the old
        // formula exactly (1.15 overshoot, 6500 px / 16 Mpx / 420
        // DPI caps); weak drops overshoot and caps lower so one
        // page bitmap cannot eat a 4 GB machine's memory bandwidth.
        return Services.GraphicsInfo.Profile.PageRenderDpi(
            CurrentEntry.WidthPt, CurrentEntry.HeightPt,
            Canvas.ViewScale,
            VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    /// <summary>
    /// Shows the current page: instantly from the prev/current/next cache
    /// when possible, otherwise renders in the background while the
    /// previous slide stays fully displayed, then swaps bitmap + ink
    /// together with no fade or effect. A sharper zoom re-render likewise
    /// keeps the old bitmap until the new one is ready.
    /// </summary>
    private async Task<bool> RenderCurrentPageAsync()
    {
        if (_doc == null || CurrentEntry == null) return false;
        var doc = _doc;
        int page = _page;
        var entry = _pages[page];
        int dpi = DesiredDpi();

        if (!ReferenceEquals(_cacheDoc, doc) || _cacheDpi != dpi)
        {
            _pageCache.Clear(); // document or zoom-DPI changed: cache invalid
            _previewCache.Clear(); _previewCacheDoc = null;
            _cacheDoc = doc;
            _cacheDpi = dpi;
        }

        if (_pageCache.TryGetValue(page, out var cached))
        {
            _slideCacheState = "full-cache";
            if (!ReferenceEquals(_displayedDoc, doc) || _displayedPageId != entry.Id)
                SwapToPage(doc, page, cached);
            else if (!ReferenceEquals(Canvas.PageImage, cached))
                Canvas.SetPageImage(cached);
            else
            {
                Canvas.PageSwapPending = false;
                _pendingEntryDirection = 0;
            }
            PruneCache(doc);
            _ = PrefetchNeighborsAsync(doc, dpi);
            return true;
        }

        int seq = ++_renderSeq;
        _renderCts?.Cancel();
        _renderCts = new CancellationTokenSource();
        _prefetchCts?.Cancel(); // current page render has priority
        var token = _renderCts.Token;
        try
        {
            // Fast open: a page that is not on screen yet (file
            // open, tab switch, slide change) first swaps in a
            // cheap preview bitmap, then upgrades to full quality
            // in the background. Waiting for the full 250+ DPI
            // render before showing anything was the open delay.
            bool needsSwap = !ReferenceEquals(_displayedDoc, doc) ||
                             _displayedPageId != entry.Id;
            if (needsSwap && ReferenceEquals(_previewCacheDoc, doc)
                && _previewCache.TryGetValue(page, out var prefetched)
                && prefetched.EntryId == entry.Id)
            {
                _previewCache.Remove(page);
                _slideCacheState = "preview-cache";
                SwapToPage(doc, page, prefetched.Image);
                int fullDpi0 = DesiredDpi();
                if (_cacheDpi != fullDpi0)
                { _pageCache.Clear(); _cacheDoc = doc; _cacheDpi = fullDpi0; }
                _ = RenderFullUpgradeAsync(doc, page, entry, fullDpi0, seq, token);
                return true;
            }
            int previewDpi = needsSwap && !doc.IsImage
                ? OpenSpeedLogic.PreviewDpi(entry.WidthPt, dpi,
                      Services.GraphicsInfo.Profile.IsWeak)
                : 0;
            if (previewDpi > 0)
            {
                var preview = await Task.Run(() =>
                    seq != _renderSeq || token.IsCancellationRequested
                        ? null
                        : DocumentService.RenderEntry(doc, entry, previewDpi),
                    token);
                if (preview == null) return false;
                if (seq != _renderSeq || token.IsCancellationRequested ||
                    page != _page || !ReferenceEquals(doc, _doc))
                    return false;
                _slideCacheState = "preview-render";
                SwapToPage(doc, page, preview);
                // Fit Width may just have landed at swap time:
                // upgrade at the DPI the settled view wants.
                int fullDpi = DesiredDpi();
                if (_cacheDpi != fullDpi)
                {
                    _pageCache.Clear();
                    _cacheDoc = doc;
                    _cacheDpi = fullDpi;
                }
                _ = RenderFullUpgradeAsync(doc, page, entry, fullDpi,
                                           seq, token);
                return true;
            }
            // Latest-wins INSIDE the delegate: stale queued renders
            // never start PDFium work (audit H4).
            var image = await Task.Run(() =>
                seq != _renderSeq || token.IsCancellationRequested
                    ? null
                    : DocumentService.RenderEntry(doc, entry, dpi), token);
            if (image == null) return false;
            if (seq != _renderSeq || token.IsCancellationRequested ||
                page != _page || !ReferenceEquals(doc, _doc))
                return false; // stale: a newer slide/zoom request wins
            _pageCache[page] = image;
            _slideCacheState = "full-render";
            if (!ReferenceEquals(_displayedDoc, doc) || _displayedPageId != entry.Id)
                SwapToPage(doc, page, image);
            else
                Canvas.SetPageImage(image); // sharper bitmap, same page/ink
            PruneCache(doc);
            _ = PrefetchNeighborsAsync(doc, dpi);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            if (seq != _renderSeq || page != _page || !ReferenceEquals(doc, _doc))
                return false;
            // Render failed: show this page's ink over the dark stage
            // placeholder (never white, never the wrong slide).
            if (!ReferenceEquals(_displayedDoc, doc) || _displayedPageId != entry.Id)
                SwapToPage(doc, page, null);
            else
                Canvas.PageSwapPending = false;
            return false;
        }
    }

    /// <summary>Background full-quality render after a preview
    /// swap: replaces the preview bitmap in place (same page, ink
    /// and view untouched) and seeds the neighbour cache.</summary>
    private async Task RenderFullUpgradeAsync(OpenDocument doc, int page,
        Models.PageEntry entry, int dpi, int seq, CancellationToken token)
    {
        try
        {
            var image = await Task.Run(() =>
                seq != _renderSeq || token.IsCancellationRequested
                    ? null
                    : DocumentService.RenderEntry(doc, entry, dpi), token);
            if (image == null || seq != _renderSeq ||
                token.IsCancellationRequested || page != _page ||
                !ReferenceEquals(doc, _doc) ||
                _displayedPageId != entry.Id)
                return; // stale: newer page/zoom request wins
            _pageCache[page] = image;
            Canvas.SetPageImage(image);
            PruneCache(doc);
            _ = PrefetchNeighborsAsync(doc, dpi);
        }
        catch { /* preview stays on screen; next render retries */ }
    }

    /// <summary>Instant swap of bitmap + page size + ink, then any pending
    /// wheel entry offset / first-open Fit Width.</summary>
    private void SwapToPage(OpenDocument doc, int page, BitmapSource? image)
    {
        if (_pages.Count == 0) return;
        page = Math.Clamp(page, 0, _pages.Count - 1);
        var entry = _pages[page];
        _displayedDoc = doc;
        _displayedPageId = entry.Id;
        Canvas.SetPage(image, new Size(entry.WidthPt, entry.HeightPt),
                       CurrentPageStrokes());
        // Fullscreen lock default follows the page (portrait
        // VerticalOnly / landscape Locked) on every swap, unless
        // the teacher manually chose a mode this session.
        SetLockMode(MoveLockLogic.PageSwap(Canvas.LockMode,
            entry.WidthPt, entry.HeightPt,
            _fullscreen, _lockManualInFullscreen));
        if (_pendingTabView is { } tabView)
        {
            // Tab switch / project reopen: land at that tab's exact
            // zoom + position (never a refit).
            _pendingTabView = null;
            _applyingFit = true;
            Canvas.RestoreView(tabView.Scale, tabView.Offset);
            _applyingFit = false;
            UpdateSegButtons();
        }
        if (_pendingEntryDirection != 0)
        {
            int direction = _pendingEntryDirection;
            _pendingEntryDirection = 0;
            Canvas.SetPageEntryOffset(direction);
        }
        if (_fitWidthOnNextSwap)
        {
            _fitWidthOnNextSwap = false;
            if (Stage.ActualWidth > 0) ApplyFit(ViewMode.FitWidth);
            else _pendingFit = true; // stage not laid out yet (startup)
        }
        if (_slideChangeStartTicks != 0)
        {
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp()
                         - _slideChangeStartTicks) * 1000.0
                        / System.Diagnostics.Stopwatch.Frequency;
            _slideChangeStartTicks = 0;
            Services.DiagnosticsLog.Artefact(
                Models.SlideSpeedPolicy.IsInstant(ms)
                    ? Models.ToolArtefact.SlideChangeInstant
                    : Models.ToolArtefact.SlideChangeWaited,
                $"ms={ms:0.0} source={_slideChangeSource} " +
                $"cache={_slideCacheState} " +
                $"page={page + 1}/{LivePageCount} " +
                $"weak={Services.GraphicsInfo.Profile.IsWeak}");
        }
    }

    private void PruneCache(OpenDocument doc)
    {
        int radius = CurrentEntry is { } e
                     && e.WidthPt > e.HeightPt ? 2 : 1;
        var keep = ViewGeometry.CacheWindow(
            _page, LivePageCount, radius);
        foreach (int key in _pageCache.Keys.Where(k => !keep.Contains(k)).ToList())
            _pageCache.Remove(key); // frozen bitmaps are GC-released
    }

    /// <summary>Pre-renders previous and next pages at the current DPI so
    /// the next slide change is an instant cache swap.</summary>
    private async Task PrefetchNeighborsAsync(OpenDocument doc, int dpi)
    {
        _prefetchCts?.Cancel();
        var profile = Services.GraphicsInfo.Profile;
        if (!_prefetchEnabled || !profile.PrefetchNeighbors) return;
        // Pixel/byte gate, not DPI: fit-width A4 is 250-275 DPI
        // (the old dpi>250 gate disabled prefetch in exactly the
        // common classroom motion). Deep-zoom neighbours whose
        // bitmap would exceed the profile pixel budget are waste.
        double estPixels = CurrentEntry == null ? 0
            : CurrentEntry.WidthPt * dpi / 72.0
              * (CurrentEntry.HeightPt * dpi / 72.0);
        if (estPixels > profile.PageRenderMaxPixels * 1.25) return;
        _prefetchCts = new CancellationTokenSource();
        var token = _prefetchCts.Token;
        try { await Task.Delay(Models.SlideSpeedPolicy.PrefetchDelayMs(profile.IsWeak), token); }
        catch { return; }
        if (!ReferenceEquals(doc, _doc) || token.IsCancellationRequested) return;
        // Hand writing: never compete, but retry in background so
        // the neighbour is still ready for the next swipe.
        for (int wait = 0; Canvas.IsInkActive && wait < 40; wait++)
        {
            try { await Task.Delay(250, token); } catch { return; }
            if (!ReferenceEquals(doc, _doc)
                || token.IsCancellationRequested) return;
        }
        if (Canvas.IsInkActive) return;
        int center = _page;
        // Weak portrait: BOTH neighbours at preview DPI, next
        // first (instant flip either way, full quality upgrades
        // after swap). Landscape/strong: full-DPI neighbours.
        bool centerLandscape = CurrentEntry is { } ce
                               && ce.WidthPt > ce.HeightPt;
        foreach (int offset in Models.SlideSpeedPolicy
                     .PrefetchOrder(centerLandscape))
        {
            int page = center + offset;
            if (page < 0 || page >= _pages.Count || _pageCache.ContainsKey(page))
                continue;
            var entry = _pages[page];
            // Landscape slide: full-DPI neighbour (bitmap is
            // small, flip is instant and sharp — preview-then-
            // upgrade was the load + shape-blur on every slide
            // change). Portrait A4 keeps cheap preview.
            bool landscape = entry.WidthPt > entry.HeightPt;
            if (!landscape && Math.Abs(page - center) > 1)
                continue; // portrait: immediate neighbours only
            double estBytes = entry.WidthPt * dpi / 72.0
                * (entry.HeightPt * dpi / 72.0) * 4;
            if (!Models.SlideSpeedPolicy.ShouldPrefetchDistance(
                    Math.Abs(page - center), landscape,
                    profile.IsWeak, estBytes))
                continue; // weak-PC ±2 bitmap budget
            int renderDpi = profile.PrefetchNextPreviewOnly
                            && !landscape
                ? OpenSpeedLogic.PreviewDpi(entry.WidthPt, dpi, weakPc: true)
                : dpi;
            bool previewOnly = profile.PrefetchNextPreviewOnly
                               && !landscape;
            if (renderDpi <= 0) continue; // preview not cheaper
            if (previewOnly
                && ReferenceEquals(_previewCacheDoc, doc)
                && _previewCache.ContainsKey(page))
                continue;
            try
            {
                var image = await Task.Run(() =>
                    token.IsCancellationRequested
                        ? null
                        : DocumentService.RenderEntry(
                            doc, entry, renderDpi, background: true), token);
                if (image == null || token.IsCancellationRequested ||
                    page >= _pages.Count || _pages[page].Id != entry.Id ||
                    !ReferenceEquals(doc, _doc))
                    return;
                if (previewOnly)
                {
                    if (!ReferenceEquals(_previewCacheDoc, doc))
                    {
                        _previewCacheDoc = doc;
                        _previewCache.Clear();
                    }
                    _previewCache[page] = (entry.Id, image);
                    foreach (int k in _previewCache.Keys
                                 .Where(k => Math.Abs(k - _page) > 2)
                                 .ToList())
                        _previewCache.Remove(k);
                }
                else
                {
                    if (!ReferenceEquals(_cacheDoc, doc) || _cacheDpi != dpi)
                        return;
                    _pageCache[page] = image;
                    PruneCache(doc);
                }
            }
            catch { return; } // prefetch is best-effort
        }
    }

    private void ClearRenderCache()
    {
        _renderSeq++;
        _renderCts?.Cancel();
        _prefetchCts?.Cancel();
        _pageCache.Clear();
        _previewCache.Clear(); _previewCacheDoc = null;
        _cacheDoc = null;
        _pendingEntryDirection = 0;
    }

    private readonly ObservableCollection<ThumbItem> _thumbs = new();
    private readonly Dictionary<int, (string EntryId, BitmapSource Image)> _previewCache = new();
    private OpenDocument? _previewCacheDoc;

    private void BuildThumbnails()
    {
        // Preserve rendered bitmaps by PageId across rebuilds of
        // the SAME document (add/delete/move/recolour used to
        // blank + re-render every thumbnail). orig:{index} ids
        // collide across documents, so key on doc identity too.
        var keep = ReferenceEquals(_thumbsDoc, _doc)
            ? _thumbs.Where(t => t.Thumbnail != null)
                     .GroupBy(t => t.PageId)
                     .ToDictionary(g => g.Key, g => g.First().Thumbnail)
            : new Dictionary<string, BitmapSource?>();
        _thumbsDoc = _doc;
        ThumbnailMultiSelectModule.PruneCheckedIds(_pages, _thumbCheckedIds);
        _thumbs.Clear();
        if (_doc == null)
        {
            // No document: leave an empty list, nothing to build.
            if (ThumbsList != null) ThumbsList.ItemsSource = _thumbs;
            return;
        }
        for (int i = 0; i < _pages.Count; i++)
        {
            var entry = _pages[i];
            _thumbs.Add(new ThumbItem
            {
                Index = i,
                ThumbHeight = Math.Clamp(184.0 * entry.HeightPt /
                    Math.Max(1, entry.WidthPt), 72, 264),
                PageId = entry.Id,
                Number = i + 1,
                Label = entry.IsBlank ? $"{i + 1} +" : (i + 1).ToString(),
                IsBlank = entry.IsBlank,
                IsChecked = _thumbCheckedIds.Contains(entry.Id),
                SelectMode = _thumbSelectMode,
                ThumbBackground = entry.IsBlank
                    ? FrozenBrushFor(entry.FillColor)
                    : Brushes.White,
                // Corner swatch = this page's own fill (blank) or
                // plain white (PDF/image): never the sticky colour,
                // so unselected pages never look recoloured.
                SwatchBrush = FrozenBrushFor(
                    entry.IsBlank ? entry.FillColor : "#FFFFFFFF"),
                // Blank pages show their exact fill brush; a cached
                // solid bitmap could only ever be a stale colour.
                Thumbnail = entry.IsBlank ? null
                    : keep.TryGetValue(entry.Id, out var bmp) ? bmp : null
            });
        }
        if (ThumbsList != null) ThumbsList.ItemsSource = _thumbs;
        UpdatePageUi();
        UpdateThumbHeader();
    }

    /// <summary>Thumbnail byte-budget LRU: retained bitmaps are
    /// capped per profile (weak 32 MB / mid 48 MB / strong 64 MB);
    /// farthest-from-current evicted first, current ±2 pinned.
    /// Evicted thumbs keep their page-number label and reload on
    /// panel reopen (nearest first).</summary>
    private void EvictThumbnailsOverBudget(Models.HardwareProfile profile)
    {
        long budget = profile.ThumbnailByteBudget;
        if (budget <= 0) return;
        long total = 0;
        foreach (var t in _thumbs)
            if (t.Thumbnail != null)
                total += (long)t.Thumbnail.PixelWidth
                         * t.Thumbnail.PixelHeight * 4;
        if (total <= budget) return;
        foreach (var t in _thumbs
                     .Where(t => t.Thumbnail != null
                                 && Math.Abs(t.Index - _page) > 2)
                     .OrderByDescending(t => Math.Abs(t.Index - _page))
                     .ToList())
        {
            if (total <= budget) break;
            total -= (long)t.Thumbnail!.PixelWidth
                     * t.Thumbnail.PixelHeight * 4;
            t.Thumbnail = null;
        }
    }

    private async Task LoadThumbnailsAsync()
    {
        if (_doc == null || _thumbsLoaded) return;
        if (_thumbsLoading)
        {
            // A load is being cancelled/restarted (sequence
            // change): remember to run again when it exits,
            // instead of leaving the panel blank until reopen.
            _thumbsLoadRequested = true;
            return;
        }
        _thumbsLoading = true;
        _thumbCts?.Cancel();
        _thumbCts = new CancellationTokenSource();
        var token = _thumbCts.Token;
        var doc = _doc;
        try
        {
            var pages = _pages.ToList();
            // Current page outward, so the visible thumbs land first
            // on a 500-page document instead of page 1..N in order.
            var order = Enumerable.Range(0, pages.Count)
                .OrderBy(i => Math.Abs(i - _page)).ToList();
            var profile = Services.GraphicsInfo.Profile;
            int renderedThisLoad = 0;
            foreach (int page in order)
            {
                // Weak-PC thumbnail budget: nearest pages first,
                // at most ThumbnailMaxPerLoad per panel opening;
                // closing/reopening resumes where this stopped
                // (_thumbsLoaded stays false). Far thumbs keep
                // their page-number label and stay tappable.
                if (renderedThisLoad >= profile.ThumbnailMaxPerLoad)
                {
                    _thumbsLoaded = false;
                    return;
                }
                if (token.IsCancellationRequested) return;
                // Panel closed mid-load: stop rendering hundreds of
                // thumbnails in the background competing with ink.
                // Reopen resumes (already-loaded thumbs are kept).
                if (ThumbsPanel?.Visibility != Visibility.Visible)
                {
                    _thumbsLoaded = false;
                    return;
                }
                var entry = pages[page];
                if (entry.IsBlank) continue; // exact fill brush shows
                if (page < _thumbs.Count &&
                    _thumbs[page].PageId == entry.Id &&
                    _thumbs[page].Thumbnail != null)
                    continue; // resume: already rendered
                int dpi = profile.ThumbnailDpi(entry.WidthPt);
                BitmapSource? image;
                try
                {
                    image = await Task.Run(() =>
                        token.IsCancellationRequested
                            ? null
                            : DocumentService.RenderEntry(
                                doc, entry, dpi, background: true),
                        token);
                }
                catch (OperationCanceledException) { return; }
                catch { continue; } // one bad page must not kill the rest
                if (image == null || token.IsCancellationRequested ||
                    !ReferenceEquals(doc, _doc)) return;
                // Pages may have moved/been deleted during the load:
                // never stamp a thumbnail onto the wrong slide.
                if (page < _thumbs.Count && _thumbs[page].PageId == entry.Id)
                {
                    _thumbs[page].Thumbnail = image;
                    EvictThumbnailsOverBudget(profile);
                }
                renderedThisLoad++;
                // Weak PC: breathe between batches so thumbnail
                // PDFium renders never starve ink/input frames.
                if (profile.ThumbnailBatchYieldEvery > 0
                    && renderedThisLoad
                       % profile.ThumbnailBatchYieldEvery == 0)
                {
                    try
                    {
                        await Task.Delay(
                            profile.ThumbnailBatchYieldMs, token);
                    }
                    catch (OperationCanceledException) { return; }
                }
            }
            // Complete only if nothing was evicted for memory:
            // reopening then reloads the nearest missing thumbs.
            _thumbsLoaded = _thumbs.All(
                t => t.IsBlank || t.Thumbnail != null);
        }
        catch (OperationCanceledException) { }
        catch { /* thumbnails are decorative */ }
        finally
        {
            _thumbsLoading = false;
            if (_thumbsLoadRequested && !_thumbsLoaded
                && ThumbsPanel?.Visibility == Visibility.Visible)
            {
                _thumbsLoadRequested = false;
                _ = LoadThumbnailsAsync();
            }
            else _thumbsLoadRequested = false;
        }
    }

    // ----- Add page / delete page (live sequence, undoable) -----

    private static readonly Dictionary<string, Brush> _frozenBrushes = new();
    private static Brush FrozenBrushFor(string? hex)
    {
        string key = hex ?? "";
        if (_frozenBrushes.TryGetValue(key, out var brush))
            return brush;
        var b = new SolidColorBrush(ParseHexColor(hex));
        b.Freeze();
        if (_frozenBrushes.Count > 64) _frozenBrushes.Clear();
        _frozenBrushes[key] = b;
        return b;
    }

    private static Color ParseHexColor(string? hex)
    {
        var (a, r, g, b) = ColorMath.SplitHex(hex);
        return Color.FromArgb(a, r, g, b);
    }

    private void AddPage_Click(object sender, RoutedEventArgs e) => AddPageAfterCurrent();
    private void DeletePage_Click(object sender, RoutedEventArgs e) => DeletePageAt(_page);

    // Thumbnail panel header (smartboard touch): Add after the selected
    // slide; Delete removes the selected slide. Selection follows the
    // current page, so both act where the teacher is looking.
    private void ThumbAdd_Click(object sender, RoutedEventArgs e)
    {
        int selected = ThumbsList?.SelectedIndex ?? -1;
        if (selected >= 0 && selected != _page) GoToPage(selected);
        AddPageAfterCurrent();
    }

    private void ThumbDelete_Click(object sender, RoutedEventArgs e)
    {
        // Multi-select: one Delete removes exactly every checked
        // slide of this document, resolved by stable id.
        ThumbnailMultiSelectModule.PruneCheckedIds(_pages, _thumbCheckedIds);
        if (_thumbCheckedIds.Count > 0)
        {
            var ids = ThumbnailMultiSelectModule.CheckedIds(
                _pages, _thumbCheckedIds);
            var indices = ThumbnailMultiSelectModule
                .DeleteIndicesByIds(_pages, ids);
            DiagnosticsLog.Artefact(ToolArtefact.MultiPageDeleted,
                $"selectedIds=[{ThumbnailMultiSelectModule.DescribeIds(ids)}] " +
                $"selected={ids.Count} deleting={indices.Count}");
            DeletePagesAt(indices);
            return;
        }
        int selected = ThumbsList?.SelectedIndex ?? -1;
        DeletePageAt(selected >= 0 ? selected : _page);
    }

    /// <summary>
    /// One click: inserts a blank page right after the current one, same
    /// size. Colour: the teacher's sticky picked colour when set,
    /// otherwise the EXACT most-common edge colour of the current
    /// slide (no averaging — the new page matches the slide
    /// background with no visible difference). Moves to the new
    /// page ready to write. Undoable (Ctrl+Z).
    /// </summary>
    private void AddPageAfterCurrent()
    {
        if (_doc == null || CurrentEntry == null) return;
        var current = CurrentEntry;
        string sourceFill;
        if (current.IsBlank)
        {
            sourceFill = current.FillColor ?? "#FFFFFFFF";
        }
        else if (Canvas.PageImage != null && _displayedPageId == current.Id)
        {
            sourceFill = DocumentService.SampleBackgroundColor(Canvas.PageImage);
        }
        else
        {
            // Current slide's bitmap not on screen yet (still loading):
            // render it just to sample its exact background, rather
            // than guessing white.
            try
            {
                var bitmap = DocumentService.RenderEntry(_doc, current, 150);
                sourceFill = DocumentService.SampleBackgroundColor(bitmap);
            }
            catch { sourceFill = "#FFFFFFFF"; }
        }
        string fill = ColorMath.ResolvePageFill(_stickyPageColor, sourceFill);
        var blank = PageEntry.Blank(current.WidthPt, current.HeightPt, fill);
        int index = _page + 1;
        _pages.Insert(index, blank);
        PushUndo(new UndoEntry(new(), new(), Page: new PageOp(blank, index, true, new())));
        AfterSequenceChanged(index);
        ScheduleAutosave();
    }

    /// <summary>
    /// Deletes any page — original PDF page or added blank — from the
    /// live sequence (teacher skipping content in class). The source
    /// file is never modified; Ctrl+Z restores the page with its ink at
    /// its original position. The last remaining page cannot be deleted.
    /// </summary>
    private void DeletePageAt(int index) => DeletePagesAt(new[] { index });

    /// <summary>
    /// Deletes one or many pages at once (multi-select). At least one
    /// page must remain. One Ctrl+Z restores every deleted page with
    /// its ink at its original position.
    /// </summary>
    private void DeletePagesAt(IEnumerable<int> indices)
    {
        if (_doc == null) return;
        var clean = PageSequence.ValidateMultiDelete(indices, _pages.Count);
        if (clean == null)
        {
            if (_pages.Count > 0)
                MessageBox.Show(this,
                    "At least one page must remain — not every page can be deleted.\n\n" +
                    "অন্তত একটা page থাকতেই হবে।",
                    "AnyInk", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        int target = PageSequence.TargetAfterMultiDelete(clean, _page, _pages.Count);
        var ops = new List<PageOp>();
        foreach (int index in clean)
        {
            var entry = _pages[index];
            ops.Add(new PageOp(entry, index, false,
                PageSequence.StrokesFor(_strokes, entry)));
        }
        foreach (var op in ops)
        {
            foreach (var stroke in op.PageStrokes) _strokes.Remove(stroke);
            _pages.Remove(op.Entry);
            _thumbCheckedIds.Remove(op.Entry.Id);
        }
        PushUndo(new UndoEntry(new(), new(), Pages: ops));
        AfterSequenceChanged(target);
        ScheduleAutosave();
    }

    /// <summary>Undo/redo of a page-op batch: multi-delete
    /// (WasInsert=false) or multi-duplicate (WasInsert=true).
    /// Undo reverses the batch, redo reapplies it; ink travels
    /// with its page either way.</summary>
    private void ApplyPageOps(List<PageOp> ops, bool undo)
    {
        // Insert now = redoing inserts or undoing deletes.
        var insertOps = ops.Where(o => o.WasInsert != undo)
                           .OrderBy(o => o.Index).ToList();
        var removeOps = ops.Where(o => o.WasInsert == undo).ToList();
        int target = _page;
        if (removeOps.Count > 0)
        {
            var removeIndices = removeOps
                .Select(o => _pages.FindIndex(p => p.Id == o.Entry.Id))
                .Where(i => i >= 0).OrderBy(i => i).ToList();
            if (removeIndices.Count > 0)
                target = PageSequence.TargetAfterMultiDelete(
                    removeIndices, _page, _pages.Count);
            foreach (var op in removeOps)
            {
                // Remember ink drawn after a duplicate insert so
                // redo restores it too (same rule as single insert).
                var pageStrokes = PageSequence.StrokesFor(_strokes, op.Entry);
                if (op.WasInsert && pageStrokes.Count > 0)
                {
                    op.PageStrokes.Clear();
                    op.PageStrokes.AddRange(pageStrokes);
                }
                foreach (var stroke in pageStrokes) _strokes.Remove(stroke);
                _pages.RemoveAll(p => p.Id == op.Entry.Id);
                _thumbCheckedIds.Remove(op.Entry.Id);
            }
        }
        foreach (var op in insertOps)
        {
            int index = Math.Clamp(op.Index, 0, _pages.Count);
            if (_pages.All(p => p.Id != op.Entry.Id))
                _pages.Insert(index, op.Entry);
            foreach (var stroke in op.PageStrokes)
                if (!_strokes.Contains(stroke)) _strokes.Add(stroke);
        }
        if (insertOps.Count > 0)
            target = Math.Clamp(insertOps[0].Index, 0,
                Math.Max(0, _pages.Count - 1));
        AfterSequenceChanged(Math.Clamp(target, 0,
            Math.Max(0, _pages.Count - 1)));
    }

    /// <summary>Applies/undoes a page insert/delete from the undo stack.</summary>
    private void ApplyPageOp(PageOp op, bool undo)
    {
        bool insertNow = op.WasInsert != undo; // insert: redo inserts, undo removes
        int target;
        if (insertNow)
        {
            int index = Math.Clamp(op.Index, 0, _pages.Count);
            _pages.Insert(index, op.Entry);
            foreach (var s in op.PageStrokes)
                if (!_strokes.Contains(s)) _strokes.Add(s);
            target = index;
        }
        else
        {
            int index = _pages.FindIndex(p => p.Id == op.Entry.Id);
            if (index < 0) return;
            var pageStrokes = PageSequence.StrokesFor(_strokes, op.Entry);
            foreach (var s in pageStrokes) _strokes.Remove(s);
            // Remember ink drawn after the insert so redo restores it too.
            if (op.WasInsert && pageStrokes.Count > 0)
            {
                op.PageStrokes.Clear();
                op.PageStrokes.AddRange(pageStrokes);
            }
            _pages.RemoveAt(index);
            target = PageSequence.NeighbourAfterDelete(index, _pages.Count + 1);
        }
        AfterSequenceChanged(Math.Clamp(target, 0, Math.Max(0, _pages.Count - 1)));
    }

    /// <summary>
    /// After insert/delete/undo: refresh count, thumbnails and cache
    /// (indices shifted) and show the target page. Zoom/position are
    /// untouched; the old slide stays until the new bitmap swaps in —
    /// no refit, no white flash.
    /// </summary>
    private void AfterSequenceChanged(int targetPage,
                                      BitmapSource? preloaded = null)
    {
        _page = Math.Clamp(targetPage, 0, Math.Max(0, _pages.Count - 1));
        if (_activeEntry != null) _activeEntry.Page = _page;
        ClearRenderCache();
        if (preloaded != null && _doc != null)
        {
            // Screenshot slide: bitmap already in hand, swap instantly.
            _cacheDoc = _doc;
            _cacheDpi = DesiredDpi();
            _pageCache[_page] = preloaded;
        }
        _thumbCts?.Cancel();
        _thumbsLoaded = false;
        BuildThumbnails();
        if (ThumbsPanel.Visibility == Visibility.Visible)
            _ = LoadThumbnailsAsync();
        UpdatePageUi();
        if (_displayedPageId != CurrentEntry?.Id)
            Canvas.PageSwapPending = true;
        ScheduleSessionSave();
        _ = RenderCurrentPageAsync();
    }

    // ----- View modes / zoom / lock / fullscreen -----

    private void ApplyFit(ViewMode mode)
    {
        if (_doc == null) return;
        _mode = mode;
        _applyingFit = true;
        if (mode == ViewMode.FitWidth) Canvas.FitWidth();
        else if (mode == ViewMode.FitPage) Canvas.FitPage();
        _applyingFit = false;
        ZoomLabel.Text = Canvas.ZoomPercent + "%";
        UpdateSegButtons();
        ScheduleRender();
    }

    private void FitWidth_Click(object sender, RoutedEventArgs e) => ApplyFit(ViewMode.FitWidth);
    private void FitPage_Click(object sender, RoutedEventArgs e) => ApplyFit(ViewMode.FitPage);

    private void FreeZoom_Click(object sender, RoutedEventArgs e)
    {
        _mode = ViewMode.Free;
        UpdateSegButtons();
        SelectTool(ToolKind.Pointer);
    }

    /// <summary>Toolbar Fit (fullscreen): cycles Fit Width / Fit Page
    /// so the teacher can refit mid-presentation without exiting.</summary>
    private void ToolbarFit_Click(object sender, RoutedEventArgs e) =>
        ApplyFit(_mode == ViewMode.FitWidth ? ViewMode.FitPage : ViewMode.FitWidth);

    private void UpdateSegButtons()
    {
        SetToolButtonActive(ToolbarFitBtn, _mode is ViewMode.FitWidth or ViewMode.FitPage);
        if (ToolbarFitBtn != null)
            ToolbarFitBtn.ToolTip = _mode == ViewMode.FitWidth
                ? "Fit: Width now — tap for Fit Page"
                : "Fit: tap for Fit Width, tap again for Fit Page";
        SetSeg(FitWidthBtn, _mode == ViewMode.FitWidth);
        SetSeg(FitPageBtn, _mode == ViewMode.FitPage);
        SetSeg(FreeZoomBtn, _mode == ViewMode.Free);
    }

    private static void SetSeg(Button? button, bool active)
    {
        if (button == null) return;
        button.Background = active
            ? (Brush)Application.Current.Resources["ActivePillBrush"]
            : Brushes.Transparent;
        button.Foreground = active
            ? (Brush)Application.Current.Resources["AccentBrush"]
            : (Brush)Application.Current.Resources["MutedBrush"];
    }

    // Toolbar zoom +/-: one click = exactly one percent point on the
    // label (100% -> 101%). Press-and-hold (mouse, finger, pen):
    // the click step lands on press, then after a short delay the
    // zoom repeats continuously and accelerates until release or
    // sliding off the button. The Click that follows a press we
    // already stepped on is suppressed, so a click never steps
    // twice; keyboard activation (no press) still steps once.
    private DispatcherTimer? _zoomHoldTimer;
    private Button? _zoomHoldButton;
    private int _zoomHoldDirection;
    private int _zoomHoldRepeat;
    // Per-direction Click suppression (ZoomClickSuppression): an
    // opposite-button press can never consume this press's
    // suppression and make its Click step twice.
    private readonly ZoomClickSuppression _zoomSuppress = new();
    private readonly int[] _zoomPressGeneration = new int[2]; // [out, in]

    private void ZoomStepOnce(int direction)
    {
        if (Canvas == null) return;
        // Label percent: 100% = 96/72 DIP per PDF point, so
        // percent = ViewScale * 75 (matches Canvas.ZoomPercent).
        double percent = Canvas.ViewScale * 75.0;
        Canvas.ZoomCenter(ZoomStepLogic.ClickFactor(percent, direction));
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        if (_zoomSuppress.ConsumeClick(+1)) return;
        ZoomStepOnce(+1);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        if (_zoomSuppress.ConsumeClick(-1)) return;
        ZoomStepOnce(-1);
    }

    private void WireZoomHoldButtons()
    {
        WireZoomHold(ZoomInBtn, +1);
        WireZoomHold(ZoomOutBtn, -1);
        Deactivated += (_, _) => EndZoomHold(null);
    }

    private void WireZoomHold(Button? button, int direction)
    {
        if (button == null) return;
        // Press starts the step+hold for every pointer flavour;
        // touch/stylus promotion to mouse is deduped by the active
        // hold, so one finger can never step twice. Nothing is
        // marked handled: button press visual and dock feedback
        // keep working exactly as before.
        button.PreviewMouseLeftButtonDown += (_, _) =>
            BeginZoomPress(button, direction);
        button.PreviewTouchDown += (_, _) =>
            BeginZoomPress(button, direction);
        button.PreviewStylusDown += (_, _) =>
            BeginZoomPress(button, direction);
        // Release stops the hold; the Click-suppression flag is
        // cleared just after this input is dispatched (Click fires
        // synchronously inside it), so a later keyboard Click is
        // never swallowed.
        button.PreviewMouseLeftButtonUp += (_, _) =>
        { EndZoomHold(button); ScheduleZoomPressClear(direction); };
        button.PreviewTouchUp += (_, _) =>
        { EndZoomHold(button); ScheduleZoomPressClear(direction); };
        button.PreviewStylusUp += (_, _) =>
        { EndZoomHold(button); ScheduleZoomPressClear(direction); };
        // Sliding off the button stops the hold at once (mouse
        // capture can delay MouseLeave, so movement is checked too).
        button.MouseLeave += (_, _) => EndZoomHold(button);
        button.TouchLeave += (_, _) => EndZoomHold(button);
        button.StylusLeave += (_, _) => EndZoomHold(button);
        button.LostMouseCapture += (_, _) => EndZoomHold(button);
        button.LostTouchCapture += (_, _) => EndZoomHold(button);
        button.LostStylusCapture += (_, _) => EndZoomHold(button);
        button.PreviewMouseMove += (_, e) =>
        {
            if (_zoomHoldButton == button &&
                e.LeftButton == MouseButtonState.Pressed &&
                !InsideButton(button, e.GetPosition(button)))
                EndZoomHold(button);
        };
        button.PreviewTouchMove += (_, e) =>
        {
            if (_zoomHoldButton == button &&
                !InsideButton(button, e.GetTouchPoint(button).Position))
                EndZoomHold(button);
        };
        button.PreviewStylusMove += (_, e) =>
        {
            if (_zoomHoldButton == button &&
                !InsideButton(button, e.GetPosition(button)))
                EndZoomHold(button);
        };
    }

    private static bool InsideButton(Button button, Point pos) =>
        pos.X >= 0 && pos.Y >= 0 &&
        pos.X <= button.ActualWidth && pos.Y <= button.ActualHeight;

    private void BeginZoomPress(Button button, int direction)
    {
        if (!button.IsEnabled || _closing) return;
        if (_zoomHoldButton != null)
        {
            // Promoted duplicate of the held press: its suppression
            // is already recorded. Opposite button (second finger
            // while the first holds): record ITS suppression so
            // its Click does nothing and cannot consume the held
            // press's suppression.
            if (_zoomHoldButton != button)
                _zoomPressGeneration[direction > 0 ? 1 : 0] =
                    _zoomSuppress.Press(direction);
            return;
        }
        _zoomHoldButton = button;
        _zoomHoldDirection = direction;
        _zoomHoldRepeat = 0;
        _zoomPressGeneration[direction > 0 ? 1 : 0] =
            _zoomSuppress.Press(direction);
        ZoomStepOnce(direction); // the click's 1% step, on press
        _zoomHoldTimer ??= CreateZoomHoldTimer();
        _zoomHoldTimer.Interval =
            TimeSpan.FromMilliseconds(ZoomStepLogic.HoldDelayMs);
        _zoomHoldTimer.Start();
    }

    private DispatcherTimer CreateZoomHoldTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += (_, _) =>
        {
            if (_zoomHoldButton == null || _closing || Canvas == null ||
                Canvas.LockMode == MoveLock.Locked)
            {
                EndZoomHold(null);
                return;
            }
            Canvas.ZoomCenter(ZoomStepLogic.HoldFactor(
                _zoomHoldDirection, _zoomHoldRepeat));
            timer.Interval = TimeSpan.FromMilliseconds(
                ZoomStepLogic.HoldIntervalMs(_zoomHoldRepeat));
            _zoomHoldRepeat++;
        };
        return timer;
    }

    private void EndZoomHold(Button? button)
    {
        if (button != null && _zoomHoldButton != button) return;
        _zoomHoldButton = null;
        _zoomHoldTimer?.Stop();
    }

    private void ScheduleZoomPressClear(int direction)
    {
        // Generation of this direction's latest press: the clear
        // only drops that press's suppression, never a newer one.
        int generation = _zoomPressGeneration[direction > 0 ? 1 : 0];
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            _zoomSuppress.Clear(direction, generation));
    }

    private void SetLockMode(MoveLock mode)
    { if (Canvas != null) Canvas.LockMode = mode; }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    /// <summary>
    /// True fullscreen covering the whole monitor INCLUDING the taskbar.
    /// Root cause of the old bug: when the window was already Maximized,
    /// setting WindowState=Maximized again was a no-op, so the window kept
    /// its work-area bounds and the taskbar stayed visible. Now the window
    /// is explicitly sized to the full monitor rectangle (rcMonitor, not
    /// rcWork) of the monitor it is on, in Normal state.
    /// </summary>
    private void ToggleFullscreen()
    {
        _fullscreenGuardSuppress = true;
        try { RunFullscreenTransition(ToggleFullscreenCore); }
        finally { _fullscreenGuardSuppress = false; }
    }

    private void ToggleFullscreenCore()
    {
        if (!_fullscreen)
        {
            _prevState = WindowState;
            _prevStyle = WindowStyle;
            _prevResize = ResizeMode;
            _prevTopmost = Topmost;
            _prevBounds = _prevState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            _topBarHeight = TopBar.ActualHeight +
                (TabBar?.Visibility == Visibility.Visible
                    ? TabBar.ActualHeight : 0);

            ThumbsPanel.Visibility = Visibility.Collapsed;
            LibraryPanel.Visibility = Visibility.Collapsed;
            RestoreBanner.Visibility = Visibility.Collapsed;
            UpdateBanner.Visibility = Visibility.Collapsed; // reappears after fullscreen
            ClosePopovers();
            TopBar.Visibility = Visibility.Collapsed;
            if (TabBar != null) TabBar.Visibility = Visibility.Collapsed;
            // Stage grows upward by the top-bar height; compensate so the page
            // stays at the same position, same zoom. No refit, ever.
            // Clamping may apply less (page already flush at top = no blank);
            // remember the applied amount so exit reverses exactly that.
            _fullscreenShiftApplied = Canvas.ShiftOffset(0, _topBarHeight);

            var monitor = FullMonitorRectDip();
            _fullscreenBounds = monitor; // guard restores exactly this
            _fullscreen = true;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            if (WindowState != WindowState.Normal)
                WindowState = WindowState.Normal; // un-maximize so bounds apply
            // Cover the taskbar even if Explorer reasserts it; restored on exit.
            Topmost = true;
            // ONE bounds+z-order commit, redraw suppressed by the
            // transition wrapper: no black/split intermediate frame.
            // Gesture registry work is deferred past presentation.
            SetWindowBoundsAtomic(monitor, topmost: true);

            // Fullscreen default by page orientation: portrait
            // VerticalOnly, landscape Locked. Prior mode is saved
            // and restored on exit unless manually changed here.
            var (enterMode, prior, manual) =
                MoveLockLogic.EnterFullscreen(Canvas.LockMode,
                    CurrentEntry?.WidthPt ?? Canvas.PageSizePt.Width,
                    CurrentEntry?.HeightPt ?? Canvas.PageSizePt.Height);
            _lockBeforeFullscreen = prior;
            _lockManualInFullscreen = manual;
            SetLockMode(enterMode);
        }
        else
        {
            // _fullscreen must clear BEFORE RefreshTabBar: it hides the
            // bar while _fullscreen is true, so refreshing first left
            // the tab bar collapsed after exiting fullscreen.
            _fullscreen = false;
            Topmost = _prevTopmost;
            WindowStyle = _prevStyle;
            ResizeMode = _prevResize;
            WindowState = WindowState.Normal;
            // ONE bounds+z-order commit under redraw suppression;
            // maximize (if that was the prior state) also happens
            // before the single presented frame.
            var mon = FullMonitorRectDip();
            var cb = FullscreenTransitionModule.ClampBounds(
                _prevBounds.Left,_prevBounds.Top,_prevBounds.Width,_prevBounds.Height,
                mon.Left,mon.Top,mon.Width,mon.Height);
            SetWindowBoundsAtomic(new Rect(cb.L,cb.T,cb.W,cb.H), _prevTopmost);
            if (_prevState == WindowState.Maximized)
                WindowState = WindowState.Maximized;
            TopBar.Visibility = Visibility.Visible;
            RefreshTabBar(); // tab bar back: switch tabs windowed
            Canvas.ShiftOffset(0, -_fullscreenShiftApplied);
            RestoreUpdateBanner();

            // Restore the pre-fullscreen mode, unless the teacher
            // manually chose one during fullscreen (it sticks).
            SetLockMode(MoveLockLogic.ExitFullscreen(
                Canvas.LockMode, _lockBeforeFullscreen,
                _lockManualInFullscreen));
            _lockManualInFullscreen = false;
        }
        UpdateDockVisibility(); // dock only with a document, flush bottom
        _lastMouseMoveAt = DateTime.UtcNow;
        UpdateCursorVisibility();
        SetToolButtonActive(FullscreenBtn, _fullscreen);
        // Fullscreen lives ONLY in this dock button; in fullscreen
        // it is the obvious exit (label + tooltip switch).
        if (FullscreenBtn != null)
            FullscreenBtn.ToolTip = _fullscreen
                ? "Exit fullscreen (F11)" : "Fullscreen (F11)";
        // Fit pill beside zoom is always visible (Gemini dock);
        // the top Fit segment remains in windowed mode too.
        if (ToolbarFitBtn != null)
            ToolbarFitBtn.Visibility = Visibility.Visible;
        // ⏪/⏩ tab buttons live beside zoom in fullscreen only.
        UpdateFullscreenTabButtons();
    }

    /// <summary>Full bounds (taskbar included) of the monitor this window
    /// is on, in WPF device-independent units.</summary>
    private Rect FullMonitorRectDip()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var (left, top, width, height) = ViewGeometry.PhysicalToDipRect(
                info.rcMonitor.Left, info.rcMonitor.Top,
                info.rcMonitor.Right, info.rcMonitor.Bottom,
                dpi.DpiScaleX, dpi.DpiScaleY);
            return new Rect(left, top, width, height);
        }
        // Fallback: primary screen full size (still covers the taskbar).
        return new Rect(0, 0, SystemParameters.PrimaryScreenWidth,
                        SystemParameters.PrimaryScreenHeight);
    }

    private const int MONITOR_DEFAULTTONEAREST = 2;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor; // full monitor, taskbar included
        public RECT rcWork;    // work area — deliberately NOT used
        public int dwFlags;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    // ----- Export -----

    private async void ExportPdf_Click(object sender, RoutedEventArgs e)
    {
        try { await ExportPdf_ClickAsync(); }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ExportPdf_Click");
            try { SetBusy(false); } catch { /* overlay reset is best-effort */ }
        }
    }

    private async Task ExportPdf_ClickAsync(bool selectedOnly = false)
    {
        if (_doc == null) return;
        Canvas?.FlushEraseAndFinalize();
        if (selectedOnly)
            ThumbnailMultiSelectModule.PruneCheckedIds(
                _pages, _thumbCheckedIds);
        var targets = selectedOnly
            ? ThumbnailMultiSelectModule.Targets(_pages, _thumbCheckedIds,
                  (ThumbsList?.SelectedIndex ?? -1) >= 0
                      ? ThumbsList!.SelectedIndex : _page)
            : new List<int>();
        if (selectedOnly && targets.Count == 0) return;
        var dialog = new SaveFileDialog
        {
            Title = selectedOnly
                ? $"Export {targets.Count} selected slide(s) as PDF"
                : "Export annotated PDF",
            Filter = "PDF files|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(_doc.DisplayName) +
                (selectedOnly ? "-selected-annotated.pdf" : "-annotated.pdf")
        };
        if (dialog.ShowDialog(this) != true) return;

        SetBusy(true, "Exporting PDF...");
        var (exportPages, exportStrokes) = selectedOnly
            ? ThumbnailMultiSelectModule.ExportSubset(_pages, _strokes, targets)
            : (_pages.Select(p => p.Clone()).ToList(),
               _strokes.Select(s => s.Clone()).ToList());
        try
        {
            var doc = _doc;
            var pages = exportPages;
            var strokes = exportStrokes;
            await Task.Run(() =>
            {
                if (!Services.BackendWorker.TryExportPdf(doc, pages, strokes, dialog.FileName))
                    ExportService.ExportPdf(doc, pages, strokes, dialog.FileName);
            });
            if (selectedOnly)
                Services.DiagnosticsLog.Artefact(
                    ToolArtefact.SelectedPagesExported,
                    $"pages={targets.Count}");
            MessageBox.Show(this, "Annotated PDF saved:\n" + dialog.FileName,
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "PDF export failed.\n\n" + ex.Message,
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { SetBusy(false); }
    }

    private async void ExportPng_Click(object sender, RoutedEventArgs e)
    {
        try { await ExportPng_ClickAsync(); }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ExportPng_Click");
            try { SetBusy(false); } catch { /* overlay reset is best-effort */ }
        }
    }

    private async Task ExportPng_ClickAsync()
    {
        if (_doc == null) return;
        Canvas?.FlushEraseAndFinalize();
        var dialog = new SaveFileDialog
        {
            Title = "Export page as PNG",
            Filter = "PNG image|*.png",
            FileName = $"{Path.GetFileNameWithoutExtension(_doc.DisplayName)}-page{_page + 1}-annotated.png"
        };
        if (dialog.ShowDialog(this) != true) return;

        SetBusy(true, "Exporting PNG...");
        try
        {
            var doc = _doc;
            var entry = CurrentEntry!.Clone();
            var strokes = _strokes.Select(s => s.Clone()).ToList();
            await Task.Run(() => ExportService.RunOnSta(() =>
                ExportService.ExportPagePng(doc, entry, strokes, dialog.FileName)));
            MessageBox.Show(this, "Page image saved:\n" + dialog.FileName,
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "PNG export failed.\n\n" + ex.Message,
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { SetBusy(false); }
    }

    // ----- Undo / redo / autosave -----

    private void PushUndo(UndoEntry entry)
    {
        // Coalesce continuous style gestures (colour wheel drag,
        // brightness/thickness slider ticks on a selection): one
        // undo step per gesture, not dozens evicting real history.
        // Page-colour wheel/brightness ticks coalesce into one
        // undo step per gesture (same pages, <1.5 s apart): the
        // first Before wins, the latest After wins.
        if (entry.PageColours is { Count: > 0 } colours &&
            _undo.Count > 0 &&
            _undo.Peek().PageColours is { Count: > 0 } prevColours &&
            prevColours.Select(c => c.Entry.Id)
                .SequenceEqual(colours.Select(c => c.Entry.Id)) &&
            (DateTime.UtcNow - _lastStyleUndoUtc).TotalMilliseconds < 1500)
        {
            var topColour = _undo.Pop();
            var mergedColours = topColour.PageColours!
                .Zip(colours, (a, b) => a with { After = b.After }).ToList();
            _undo.Push(topColour with { PageColours = mergedColours });
            _lastStyleUndoUtc = DateTime.UtcNow;
            _redo.Clear();
            UpdateUndoButtons();
            return;
        }
        if (entry.PageColours is { Count: > 0 })
            _lastStyleUndoUtc = DateTime.UtcNow;
        static bool StyleOnly(UndoEntry e) =>
            e.Added.Count == 0 && e.Removed.Count == 0 &&
            e.Page == null && e.Pages == null && e.Move == null &&
            e.PageColours == null &&
            e.Transforms is { Count: > 0 } ts &&
            ts.All(t => !t.IsFlip &&
                        t.TableRowCountBefore == t.TableRowCountAfter &&
                        t.TableColCountBefore == t.TableColCountAfter &&
                        t.Before.Count == t.After.Count &&
                        t.Before.Zip(t.After).All(p =>
                            p.First.X == p.Second.X &&
                            p.First.Y == p.Second.Y) &&
                        t.TextBefore == t.TextAfter &&
                        t.TextSizeBefore == t.TextSizeAfter);
        if (StyleOnly(entry) && _undo.Count > 0 &&
            StyleOnly(_undo.Peek()) &&
            (DateTime.UtcNow - _lastStyleUndoUtc).TotalMilliseconds < 1500 &&
            _undo.Peek().Transforms!.Select(t => t.Stroke)
                .SequenceEqual(entry.Transforms!.Select(t => t.Stroke)))
        {
            var top = _undo.Pop();
            var merged = top.Transforms!.Zip(entry.Transforms!)
                .Select(pair => pair.First with
                {
                    After = pair.Second.After,
                    WidthAfter = pair.Second.WidthAfter,
                    ColorAfter = pair.Second.ColorAfter,
                    FillAfter = pair.Second.FillChanged
                        ? pair.Second.FillAfter : pair.First.FillAfter,
                    FillChanged = pair.First.FillChanged
                        || pair.Second.FillChanged,
                    NoStrokeAfter = pair.Second.NoStrokeChanged
                        ? pair.Second.NoStrokeAfter
                        : pair.First.NoStrokeAfter,
                    NoStrokeChanged = pair.First.NoStrokeChanged
                        || pair.Second.NoStrokeChanged,
                    TableRowsAfter = pair.Second.TableRowsAfter,
                    TableColsAfter = pair.Second.TableColsAfter,
                    TableRowCountAfter = pair.Second.TableRowCountAfter,
                    TableColCountAfter = pair.Second.TableColCountAfter,
                    TextAfter = pair.Second.TextAfter,
                    TextSizeAfter = pair.Second.TextSizeAfter
                }).ToList();
            _undo.Push(top with { Transforms = merged });
            _lastStyleUndoUtc = DateTime.UtcNow;
            _redo.Clear();
            UpdateUndoButtons();
            return;
        }
        if (StyleOnly(entry)) _lastStyleUndoUtc = DateTime.UtcNow;
        _undo.Push(entry);
        // Cap history (audit: unbounded undo retained every stroke
        // clone forever). 100 actions is plenty for a lesson.
        if (_undo.Count > 100)
        {
            var keep = _undo.Take(100).Reverse().ToList();
            _undo.Clear();
            foreach (var e in keep) _undo.Push(e);
        }
        _redo.Clear();
        UpdateUndoButtons();
    }

    /// <summary>Undo/redo of ink on another slide: go there so the
    /// teacher sees what changed (invisible undo invites a second
    /// press that undoes something else).</summary>
    private void NavigateToUndoPage(UndoEntry entry)
    {
        string? pageId = entry.Added.FirstOrDefault()?.PageId
            ?? entry.Removed.FirstOrDefault()?.PageId
            ?? entry.Transforms?.FirstOrDefault()?.Stroke.PageId;
        if (string.IsNullOrEmpty(pageId) ||
            pageId == CurrentEntry?.Id) return;
        int index = _pages.FindIndex(pg => pg.Id == pageId);
        if (index >= 0) GoToPage(index);
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_undo.Count == 0) return;
        var entry = _undo.Pop();
        if (entry.Move is { } move)
        {
            ApplyPageMove(move.To, move.From);
            _redo.Push(entry);
            UpdateUndoButtons();
            ScheduleAutosave();
            return;
        }
        if (entry.Pages is { } pageOps)
        {
            ApplyPageOps(pageOps, undo: true);
            _redo.Push(entry);
            UpdateUndoButtons();
            ScheduleAutosave();
            return;
        }
        if (entry.Page is { } pageOp)
        {
            ApplyPageOp(pageOp, undo: true);
            _redo.Push(entry);
            UpdateUndoButtons();
            ScheduleAutosave();
            return;
        }
        if (entry.PageColours is { } colourOps)
        {
            ApplyPageColours(colourOps, undo: true);
            _redo.Push(entry);
            UpdateUndoButtons();
            ScheduleAutosave();
            return;
        }
        foreach (var s in entry.Added) _strokes.Remove(s);
        foreach (var s in entry.Removed) _strokes.Add(s);
        if (entry.Transforms != null)
            foreach (var t in entry.Transforms)
            {
                t.Stroke.Points = t.Before.Select(p => p.Clone()).ToList();
                t.Stroke.Width = t.WidthBefore;
                if (t.ColorBefore != null) t.Stroke.Color = t.ColorBefore;
                if (t.FillChanged) t.Stroke.FillColor = t.FillBefore;
                if (t.NoStrokeChanged) t.Stroke.NoStroke = t.NoStrokeBefore;
                if (t.TableRowsBefore != null)
                    t.Stroke.TableRowPositions =
                        new List<double>(t.TableRowsBefore);
                if (t.TableColsBefore != null)
                    t.Stroke.TableColPositions =
                        new List<double>(t.TableColsBefore);
                if (t.TableRowCountBefore != null)
                    t.Stroke.TableRows = t.TableRowCountBefore.Value;
                if (t.TableColCountBefore != null)
                    t.Stroke.TableCols = t.TableColCountBefore.Value;
                if (t.TextBefore != null || t.TextAfter != null)
                    t.Stroke.Text = t.TextBefore;
                if (t.TextSizeBefore != null)
                    t.Stroke.TextSize = t.TextSizeBefore.Value;
            }
        _redo.Push(entry);
        RefreshCanvasStrokes();
        NavigateToUndoPage(entry);
        UpdateUndoButtons();
        ScheduleAutosave();
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (_redo.Count == 0) return;
        var entry = _redo.Pop();
        if (entry.Move is { } move)
        {
            ApplyPageMove(move.From, move.To);
            _undo.Push(entry);
            UpdateUndoButtons();
            ScheduleAutosave();
            return;
        }
        if (entry.Pages is { } pageOps)
        {
            ApplyPageOps(pageOps, undo: false);
            _undo.Push(entry);
            UpdateUndoButtons();
            ScheduleAutosave();
            return;
        }
        if (entry.Page is { } pageOp)
        {
            ApplyPageOp(pageOp, undo: false);
            _undo.Push(entry);
            UpdateUndoButtons();
            ScheduleAutosave();
            return;
        }
        if (entry.PageColours is { } colourOps)
        {
            ApplyPageColours(colourOps, undo: false);
            _undo.Push(entry);
            UpdateUndoButtons();
            ScheduleAutosave();
            return;
        }
        foreach (var s in entry.Removed) _strokes.Remove(s);
        foreach (var s in entry.Added) _strokes.Add(s);
        if (entry.Transforms != null)
            foreach (var t in entry.Transforms)
            {
                t.Stroke.Points = t.After.Select(p => p.Clone()).ToList();
                t.Stroke.Width = t.WidthAfter;
                if (t.ColorAfter != null) t.Stroke.Color = t.ColorAfter;
                if (t.FillChanged) t.Stroke.FillColor = t.FillAfter;
                if (t.NoStrokeChanged) t.Stroke.NoStroke = t.NoStrokeAfter;
                if (t.TableRowsAfter != null)
                    t.Stroke.TableRowPositions =
                        new List<double>(t.TableRowsAfter);
                if (t.TableColsAfter != null)
                    t.Stroke.TableColPositions =
                        new List<double>(t.TableColsAfter);
                if (t.TableRowCountAfter != null)
                    t.Stroke.TableRows = t.TableRowCountAfter.Value;
                if (t.TableColCountAfter != null)
                    t.Stroke.TableCols = t.TableColCountAfter.Value;
                if (t.TextBefore != null || t.TextAfter != null)
                    t.Stroke.Text = t.TextAfter;
                if (t.TextSizeAfter != null)
                    t.Stroke.TextSize = t.TextSizeAfter.Value;
            }
        _undo.Push(entry);
        RefreshCanvasStrokes();
        NavigateToUndoPage(entry);
        UpdateUndoButtons();
        ScheduleAutosave();
    }

    private void UpdateUndoButtons()
    {
        if (UndoBtn != null) UndoBtn.IsEnabled = _undo.Count > 0;
        if (RedoBtn != null) RedoBtn.IsEnabled = _redo.Count > 0;
    }

    private DateTime _autosaveFirstPendingUtc = DateTime.MinValue;
    private void ScheduleAutosave()
    {
        // Throttle with max delay: continuous writing must not
        // starve autosave by restarting the debounce forever.
        var now = DateTime.UtcNow;
        if (!_autosaveTimer.IsEnabled)
        {
            _autosaveFirstPendingUtc = now;
            _autosaveTimer.Start();
        }
        else if ((now - _autosaveFirstPendingUtc).TotalMilliseconds >=
                 Services.GraphicsInfo.Profile.AutosaveMaxDelayMs)
            return; // pending tick fires within its interval
        else
        {
            _autosaveTimer.Stop();
            _autosaveTimer.Start();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Whole-app close with annotated file(s) open: ask the
        // .ink save popup first (v0.7.12), same as Close button.
        // _closing already set means update-restart shutdown:
        // never prompt there. No annotated tab: close at once.
        if (!_allowAppClose && !_closing && AnyAnnotatedTabOpen())
        {
            e.Cancel = true;
            _ = PromptSaveInkBeforeAppCloseAsync();
            return;
        }
        _closing = true;
        Services.WindowsTouchGestures.Restore(System.Windows.PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource, "app-close");
        Services.WindowsTouchGestures.ReleaseAll("app-close");
        FlushInkSettings();
        CloseScreenAnnotateWindows();
        _renderTimer.Stop();
        _autosaveTimer.Stop();
        _sessionTimer?.Stop();
        _renderCts?.Cancel();
        _prefetchCts?.Cancel();
        _thumbCts?.Cancel();
        _downloadCts?.Cancel();
        try { SaveCurrentSync(); }
        catch (Exception ex) { ErrorLog.Append(ex, "OnClosing:autosave"); }
        // Normal close: no recovery prompt. Fatal close: keep
        // CleanShutdown=false so recovery is offered next start.
        try { SaveSession(cleanShutdown: !EmergencyClosing); }
        catch (Exception ex) { ErrorLog.Append(ex, "OnClosing:session"); }
        base.OnClosing(e);
    }

    // ----- Keyboard / drag-drop / busy -----

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Don't steal keys while typing in search / hex boxes.
        if (Keyboard.FocusedElement is TextBox) return;

        // Keypad open: digits/backspace/Enter/Escape belong to it.
        if (KeypadKeyDown(e.Key)) { e.Handled = true; return; }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        bool sliderFocused = Keyboard.FocusedElement is Slider;
        // Holding a destructive/toggle shortcut must not repeat it
        // (Ctrl+Delete page after page, F11 parity, Ctrl+W tabs).
        if (e.IsRepeat && (ctrl || e.Key == Key.F11
                || e.Key == Key.Delete)) return;

        switch (e.Key)
        {
            case Key.V when !ctrl: SelectTool(ToolKind.Pointer); break;
            case Key.P when !ctrl: SelectTool(ToolKind.Pen); break;
            case Key.H when ctrl: ToggleToolbarCollapsed(); break;
            case Key.H when !ctrl: SelectTool(ToolKind.Highlighter); break;
            case Key.S when !ctrl:
                _selectionLasso = false; SelectTool(ToolKind.Select); break;
            case Key.Q when !ctrl:
                _selectionLasso = true; SelectTool(ToolKind.Lasso); break;
            case Key.T when !ctrl: SelectTool(ToolKind.Shapes); break;
            case Key.X when !ctrl: SelectTool(ToolKind.Text); break;
            case Key.L when ctrl: Library_Click(this, e); break;
            case Key.L when !ctrl: SelectTool(ToolKind.Laser); break;
            case Key.G when ctrl: ShowGoToOverlay(); break;
            case Key.Delete when ThumbsList?.IsKeyboardFocusWithin == true
                    && (_thumbCheckedIds.Count > 0 || ThumbsList.SelectedIndex >= 0):
                ThumbDelete_Click(this, e);
                break;
            case Key.C when ctrl: CopySelection(); break;
            case Key.V when ctrl: PasteSelection(); break;
            case Key.D when ctrl: DuplicateSelection(); break;
            case Key.Delete when Canvas.HasSelection:
            {
                var removed = Canvas.SelectedStrokes.ToList();
                foreach (var s in removed) _strokes.Remove(s);
                Canvas.ClearSelection();
                PushUndo(new UndoEntry(new(), removed));
                RefreshCanvasStrokes();
                ScheduleAutosave();
                break;
            }
            case Key.E when ctrl && shift: ExportPdf_Click(this, e); break;
            case Key.E when !ctrl: SelectTool(ToolKind.Eraser); break;
            case Key.O when ctrl: Open_Click(this, e); break;
            case Key.S when ctrl && shift: _ = SaveProjectAsync(saveAs: true); break;
            case Key.S when ctrl: _ = SaveProjectAsync(saveAs: false); break;
            case Key.Tab when ctrl: CycleTab(shift ? -1 : 1); break;
            case Key.W when ctrl: CloseCurrentFile(); break;
            case Key.N when ctrl && shift: AddPageAfterCurrent(); break;
            case Key.N when ctrl: NewBlankPage_Click(this, e); break;
            case Key.Delete when ctrl: DeletePageAt(_page); break;
            case Key.Z when ctrl && shift: Redo_Click(this, e); break;
            case Key.Z when ctrl: Undo_Click(this, e); break;
            case Key.Y when ctrl: Redo_Click(this, e); break;
            case Key.PageDown: GoToPage(_page + 1, 1, "keyboard"); break;
            case Key.PageUp: GoToPage(_page - 1, -1, "keyboard"); break;
            case Key.Right when !sliderFocused: GoToPage(_page + 1, 1); break;
            case Key.Left when !sliderFocused: GoToPage(_page - 1, -1); break;
            case Key.OemPlus when !ctrl:
            case Key.Add: Canvas.ZoomCenter(1.25); break;
            case Key.OemMinus when !ctrl:
            case Key.Subtract: Canvas.ZoomCenter(0.8); break;
            case Key.F11: ToggleFullscreen(); break;
            case Key.Escape:
                if (Canvas?.EyedropperArmed == true)
                {
                    DisarmEyedropper();
                }
                else if (Canvas?.DismissOverlays() == true)
                {
                    SyncGeometryButtons();
                }
                else if (RadialCanvas?.Visibility == Visibility.Visible ||
                    PenPop?.Visibility == Visibility.Visible ||
                    HighlighterPop?.Visibility == Visibility.Visible ||
                    EraserPop?.Visibility == Visibility.Visible ||
                    ShapesPop?.Visibility == Visibility.Visible ||
                    GeometryPop?.Visibility == Visibility.Visible ||
                    SelectPop?.Visibility == Visibility.Visible ||
                    ThumbsPanel?.Visibility == Visibility.Visible ||
                    LibraryPanel?.Visibility == Visibility.Visible ||
                    GoToOverlay?.Visibility == Visibility.Visible ||
                    AboutOverlay?.Visibility == Visibility.Visible ||
                    SettingsOverlay?.Visibility == Visibility.Visible ||
                    PageColourPop?.Visibility == Visibility.Visible)
                {
                    ClosePopovers();
                    if (AboutOverlay != null) AboutOverlay.Visibility = Visibility.Collapsed;
                    if (ThumbsPanel != null) ThumbsPanel.Visibility = Visibility.Collapsed;
                    if (LibraryPanel != null) LibraryPanel.Visibility = Visibility.Collapsed;
                    if (GoToOverlay != null) GoToOverlay.Visibility = Visibility.Collapsed;
                }
                else if (Canvas?.HasSelection == true) Canvas.ClearSelection();
                else if (_fullscreen) ToggleFullscreen();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        try { await Window_DropAsync(e); }
        catch (Exception ex) { ErrorLog.Append(ex, "Window_Drop"); }
    }

    private async Task Window_DropAsync(DragEventArgs e)
    {
        // Many files and/or folders at once.
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            await AddPathsAsync(files, RecursiveCheck.IsChecked == true, activate: true);
    }

    private void SetBusy(bool busy, string? text = null)
    {
        if (text != null) BusyText.Text = text;
        BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Cursor = busy ? Cursors.Wait : null;
    }
}

public sealed class ThumbItem : INotifyPropertyChanged
{
    /// <summary>Live-sequence index.</summary>
    public int Index { get; init; }
    public string PageId { get; init; } = "";
    public int Number { get; init; }
    public string Label { get; init; } = "";
    public bool IsBlank { get; init; }
    /// <summary>Card height matching the page aspect at 184 wide, so
    /// the slide fills the thumbnail with no white gaps.</summary>
    public double ThumbHeight { get; init; } = 188;
    public string TrashTag => "trash:" + Index;
    public string ColourTag => "colour:" + Index;

    private Brush _thumbBackground = Brushes.White;
    public Brush ThumbBackground
    {
        get => _thumbBackground;
        set { _thumbBackground = value; Notify(nameof(ThumbBackground)); }
    }

    private Brush _swatchBrush = Brushes.White;
    /// <summary>Colour-swatch button fill: blank page fill, else the
    /// sticky new-page colour (or white before any manual pick).</summary>
    public Brush SwatchBrush
    {
        get => _swatchBrush;
        set { _swatchBrush = value; Notify(nameof(SwatchBrush)); }
    }

    private bool _isChecked;
    /// <summary>Multi-select checkmark state.</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            Notify(nameof(IsChecked));
            Notify(nameof(CheckVisibility));
            Notify(nameof(CheckCircleVisibility));
        }
    }

    private bool _selectMode;
    public bool SelectMode
    {
        get => _selectMode;
        set
        {
            if (_selectMode == value) return;
            _selectMode = value;
            Notify(nameof(CheckCircleVisibility));
        }
    }

    public Visibility CheckVisibility =>
        IsChecked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CheckCircleVisibility =>
        SelectMode && !IsChecked ? Visibility.Visible : Visibility.Collapsed;

    private BitmapSource? _thumbnail;
    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; Notify(nameof(Thumbnail)); }
    }

    private void Notify(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    public event PropertyChangedEventHandler? PropertyChanged;
}
