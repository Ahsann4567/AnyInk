using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;
using AhsAnnotate.Foundation;

namespace AhsAnnotate.Controls;

/// <summary>Before/after snapshot of one stroke moved/scaled with the Select tool (for undo).</summary>
public sealed record TransformItem(Stroke Stroke, List<InkPoint> Before, double WidthBefore,
                                   List<InkPoint> After, double WidthAfter,
                                   string? ColorBefore = null, string? ColorAfter = null,
                                   List<double>? TableRowsBefore = null,
                                   List<double>? TableRowsAfter = null,
                                   List<double>? TableColsBefore = null,
                                   List<double>? TableColsAfter = null,
                                   int? TableRowCountBefore = null,
                                   int? TableRowCountAfter = null,
                                   int? TableColCountBefore = null,
                                   int? TableColCountAfter = null,
                                   // Flip transform: never coalesced
                                   // into a style gesture, so each
                                   // flip is exactly one undo step
                                   // even on a symmetric shape whose
                                   // points land back on themselves.
                                   bool IsFlip = false,
                                   string? FillBefore = null,
                                   string? FillAfter = null,
                                   bool FillChanged = false,
                                   bool NoStrokeBefore = false,
                                   bool NoStrokeAfter = false,
                                   bool NoStrokeChanged = false,
                                   // Text annotation edit/scale
                                   // (Gemini trial).
                                   string? TextBefore = null,
                                   string? TextAfter = null,
                                   double? TextSizeBefore = null,
                                   double? TextSizeAfter = null,
                                   // Free transform may convert a
                                   // closed shape to Polygon.
                                   ShapeKind? KindBefore = null,
                                   ShapeKind? KindAfter = null,
                                   bool? BenzeneCircleBefore = null,
                                   bool? BenzeneCircleAfter = null);

/// <summary>
/// Displays one page plus its ink and owns the view transform (scale + pan).
///
/// CORE RULE: the transform changes ONLY through explicit user actions here
/// (pointer swipe/scroll, drag pan, wheel, toolbar zoom) or an explicit
/// Fit Width / Fit Page request. Resizing the window, entering/leaving
/// fullscreen, switching tools and changing pages never refit the page, so a
/// portrait A4 page never shrinks compact on a landscape monitor.
///
/// No blank space: every pan/scroll/zoom path clamps the offset so the
/// page stops exactly flush with its edges (see ViewGeometry); a page
/// smaller than the viewport is centred and locked on that axis.
///
/// Movement lock: Free (pan anywhere), VerticalOnly (up/down only, never
/// left/right — the fullscreen default), Locked (page fixed; annotations
/// can still be moved/resized with the Select tool).
/// </summary>
public sealed partial class PageCanvas : FrameworkElement
{
    // Foundation services (item 3), resolved once and cached
    // statically: the writing/erasing path pays one virtual
    // dispatch into the same logic, never a registry lookup
    // per sample. Lazy accessors, so type initialisation can
    // never run before the shell composition root.
    private static ITouchPalmService? _palmSvc;
    private static ITouchPalmService PalmSvc =>
        _palmSvc ??= AnyInkServices.Resolve<ITouchPalmService>();
    private static IInkEngineService? _inkSvc;
    private static IInkEngineService InkSvc =>
        _inkSvc ??= AnyInkServices.Resolve<IInkEngineService>();
    private static IShapeGeometryService? _shapeSvc;
    private static IShapeGeometryService ShapeSvc =>
        _shapeSvc ??=
            AnyInkServices.Resolve<IShapeGeometryService>();
    private static IGeometryService? _geometrySvc;
    private static IGeometryService GeometrySvc =>
        _geometrySvc ??=
            AnyInkServices.Resolve<IGeometryService>();
    private static ISubjectShapesService? _subjectSvc;
    private static ISubjectShapesService SubjectSvc =>
        _subjectSvc ??=
            AnyInkServices.Resolve<ISubjectShapesService>();
    private static IExportService? _exportSvc;
    private static IExportService ExportSvc =>
        _exportSvc ??= AnyInkServices.Resolve<IExportService>();
    private static IGraphicsService? _graphicsSvc;
    private static IGraphicsService GraphicsSvc =>
        _graphicsSvc ??=
            AnyInkServices.Resolve<IGraphicsService>();
    private static IDiagnosticsService? _diagSvc;
    private static IDiagnosticsService DiagSvc =>
        _diagSvc ??=
            AnyInkServices.Resolve<IDiagnosticsService>();

    private const double MinScale = 0.15;   // DIP per PDF point
    private const double MaxScale = 9.0;
    private const double ActualSizeScale = 96.0 / 72.0; // 100% = true PDF size

    public BitmapSource? PageImage { get; private set; }
    public Size PageSizePt { get; private set; }
    public IReadOnlyList<Stroke> Strokes { get; private set; } = Array.Empty<Stroke>();

    // Per-tool modules (safe-coding separation, 2026-12-24):
    // each tool owns its session/rules/state; this canvas is the
    // shared rendering/input surface only and never lets one
    // tool write another tool's state.
    internal readonly PenToolModule PenModule = new();
    internal readonly EraserToolModule EraserModule = new();
    internal readonly PointerToolModule PointerModule = new();
    internal readonly SelectToolModule SelectModule = new();
    internal readonly ShapeToolModule ShapeModule = new();
    internal readonly GeometryToolModule GeometryModule = new();
    internal readonly StampLaserToolModule StampModule = new();
    internal readonly ScreenAnnotateToolModule ScreenModule = new();
    internal readonly PageNavigationModule PageNavModule = new();

    private ToolKind _tool = ToolKind.Pointer;
    public ToolKind Tool
    {
        get => _tool;
        set
        {
            if (_tool == value) return;
            _tool = value;
            _shapeMoveArmed = false;
            _shapeTapCandidate = null;
            // TS-10: the laser trail belongs to the Laser tool;
            // it must not linger (or keep growing, see
            // FinishLiveDragForSwitch) under the new tool.
            _laser.Clear();
            _laserTimer.Stop();
            // TS-18: an open polygon/rubber-band draft is not a
            // stroke; it must not survive the switch and resume
            // under a new tool.
            CancelPolygonDraft();
            // Tool change mid-contact: no stale touch/palm state may
            // leak into the new tool (v0.7.5 analysis patch).
            // ResetTouchInput(commitLive: true) now also finishes
            // a live mouse/stylus Draw/Shape/Erase/Laser drag
            // exactly as lift would (TS-01/TS-05/TS-08).
            ResetTouchInput(commitLive: true);
            // Merge of fix-B (TS-10/TS-22): clear the D3D wet
            // layer after the drag is finished, so no stale D3D
            // texture survives into the new tool. Null-safe:
            // ClearD3DInk returns early when _d3dSurface is null.
            ClearD3DInk();
        }
    }
    public string CurrentColor { get; set; } = "#FFDC2626";
    /// <summary>Shape fill colour, separate from stroke colour.
    /// Null = no fill. Only closed shapes take it.</summary>
    public string? ShapeFillColor { get; set; }
    /// <summary>Stroke checkbox: false = new shapes fill-only.</summary>
    public bool ShapeStrokeEnabled { get; set; } = true;
    public bool BenzeneCircleDefault { get; set; } = true;
    /// <summary>Highlighter ink colour (colour wheel can change it).</summary>
    public string HighlighterColor { get; set; } = "#FFFACC15";
    public double CurrentThickness { get; set; } = InkPalette.PenThicknessDefault;
    /// <summary>Highlighter stroke width in PDF points (its own slider,
    /// persisted separately from pen thickness; was a fixed 14).</summary>
    public double HighlighterThickness { get; set; } =
        InkPalette.HighlighterThicknessDefault;
    public PenType CurrentPenType { get; set; } = PenType.Fountain;
    /// <summary>Custom texture grain for the Texture pen.</summary>
    public TextureKind CurrentTextureKind { get; set; } = TextureKind.Grain;
    /// <summary>Shape/geometry stroke width (own slider, v0.6.0).</summary>
    public double ShapeThickness { get; set; } =
        InkPalette.ShapeThicknessDefault;
    /// <summary>Partial / whole-stroke / clear-all eraser.</summary>
    public EraserMode EraserMode { get; set; } = EraserMode.Partial;
    /// <summary>Thumb eraser (one large contact rubs = duster):
    /// settings toggle, OFF by default — only teachers who turn
    /// it on get single-contact erasing; two-finger/palm rub
    /// is unaffected either way.</summary>
    public bool ThumbEraserEnabled { get; set; }
    /// <summary>Settings: two-finger/palm rub erase on/off.</summary>
    public bool PalmEraseEnabled { get; set; } = true;
    /// <summary>Settings: multitouch multi-pen mode. Off =
    /// normal two-finger/palm erase; on = per-contact ink +
    /// palm-area eraser. Persisted.</summary>
    public bool MultiTouchEnabled { get; set; }
    /// <summary>Settings: idle supersample ink polish on/off.</summary>
    public bool InkPolishEnabled { get; set; } = true;
    /// <summary>Stamp icon placed on tap.</summary>
    public StampKind CurrentStamp { get; set; } = StampKind.Star;
    /// <summary>Stamp half-size in page points (own slider, wide
    /// range: tiny rating stars to big markers).</summary>
    public double StampHalfSize { get; set; } = InkPalette.StampSizeDefault;
    public ShapeKind CurrentShape { get; set; } = ShapeKind.Line;
    /// <summary>Armed subject-pack shape id (CurrentShape == Subject).</summary>
    public string? CurrentSubjectShapeId { get; set; }
    /// <summary>Table size chosen in the shapes picker.</summary>
    public int TableRows { get; set; } = 3;
    public int TableCols { get; set; } = 3;

    /// <summary>Create a table in the visible page area, selected
    /// so Shapes can drag/scale it into place at once (the tool
    /// stays Shapes; Pointer line-modify is unchanged).
    /// Goes through StrokeCompleted: undo/autosave/export included.</summary>
    public Stroke? CreateTable(int rows, int cols)
    {
        if (PageSizePt.Width <= 0 || PageSizePt.Height <= 0) return null;
        rows = Math.Clamp(rows, 1, 50); cols = Math.Clamp(cols, 1, 50);
        TableRows = rows; TableCols = cols;
        // Starts small at a specific place (upper-left of the
        // visible page), never full-screen: teacher drags it in
        // Shapes (interior/grid press moves the whole table) and
        // resizes from the selection handles.
        double w = Math.Min(PageSizePt.Width * 0.45, cols * 72);
        double h = Math.Min(PageSizePt.Height * 0.45, rows * 30);
        var origin = ActualWidth > 0
            ? ScreenToPage(new Point(ActualWidth * 0.18, ActualHeight * 0.18))
            : new Point(PageSizePt.Width * 0.12, PageSizePt.Height * 0.12);
        double x = Math.Clamp(origin.X, 0, Math.Max(0, PageSizePt.Width - w));
        double y = Math.Clamp(origin.Y, 0, Math.Max(0, PageSizePt.Height - h));
        var stroke = new Stroke
        {
            Kind = ShapeKind.Table, Color = CurrentColor,
            FillColor = AxesGridFillModule.FillForNew(ShapeKind.Table, ShapeFillColor),
            NoStroke = !ShapeStrokeEnabled,
            Width = ShapeThickness, Opacity = 1,
            PressureSensitive = false, TableRows = rows, TableCols = cols,
            Points =
            {
                new InkPoint(x, y), new InkPoint(x + w, y),
                new InkPoint(x + w, y + h), new InkPoint(x, y + h)
            }
        };
        StrokeCompleted?.Invoke(stroke);
        SetSelection(new[] { stroke });
        InvalidateVisual();
        return stroke;
    }
    /// <summary>Intelligent identification (shapes picker): with the
    /// Shapes tool, drag a rough circle/rectangle/triangle/line/arrow
    /// freehand and it snaps to the perfect shape on release;
    /// unrecognised strokes stay as freehand ink.</summary>
    public bool IntelligentShapes { get; set; }
    public MoveLock LockMode { get; set; } = MoveLock.Free;
    /// <summary>Zoom lock (point 3): only zoom locks. Pan and
    /// every tool keep working; ink stays in page coordinates,
    /// zoom+pan change the view only.</summary>
    public ZoomLockState ZoomLock { get; set; } = ZoomLockState.Free;
    public bool ZoomLocked => ZoomLock == ZoomLockState.Locked;

    public double ViewScale { get; private set; } = ActualSizeScale;
    public Point ViewOffset { get; private set; } = new(0, 0);
    public int ZoomPercent => (int)Math.Round(ViewScale / ActualSizeScale * 100);

    public event EventHandler? ViewChanged;
    /// <summary>Raised when the displayed page bitmap is swapped
    /// (page change / sharper re-render) so overlays sampling the page
    /// (adaptive clock) can refresh immediately.</summary>
    public event EventHandler? PageImageChanged;
    public event Action<Stroke>? StrokeCompleted;
    public event Action<List<Stroke>>? StrokesErased;
    /// <summary>Partial erase: originals removed, surviving pieces
    /// added — one undo unit (removed, added).</summary>
    public event Action<List<Stroke>, List<Stroke>>? StrokesReplaced;
    public event Action<Point>? RadialMenuRequested;
    /// <summary>Wheel asked for previous (-1) / next (+1) slide.</summary>
    public event Action<int>? PageChangeRequested;
    /// <summary>Writing/ink input just started (pen, highlighter,
    /// shapes, eraser, geometry ink): MainWindow auto-hides popovers
    /// and the slide panel so nothing covers the writing.</summary>
    public event EventHandler? WritingStarted;
    /// <summary>Any direct press on the page (mouse, finger or
    /// stylus, every tool incl. Pointer/Select/Laser): MainWindow
    /// closes the thumbnail panel, same as pen writing does.
    /// Presses inside the panel itself never reach the canvas
    /// (the panel overlays it), so drag-reorder/multi-select in
    /// the panel are unaffected.</summary>
    public event EventHandler? PageInteractionStarted;
    private void RaisePageInteraction() =>
        PageInteractionStarted?.Invoke(this, EventArgs.Empty);
    /// <summary>Eyedropper tap resolved: sampled page colour as
    /// #AARRGGBB, or null when the tap missed the page / no bitmap.
    /// The tap never draws ink.</summary>
    public event Action<string?>? EyedropperPicked;
    public event Action<List<TransformItem>>? SelectionTransformed;
    /// <summary>Text tool tap: page position + existing text
    /// annotation under the tap (null = create new). MainWindow
    /// owns the editor dialog/undo/autosave.</summary>
    public event Action<Point, Stroke?>? TextTapRequested;
    /// <summary>Selection set changed (MainWindow shows Duplicate/Delete bar).</summary>
    public event Action? SelectionChanged;
    /// <summary>Sliding (pan/scroll/inertia) started or ended:
    /// cursor must hide while sliding, restore after.</summary>
    public event EventHandler? SlidingChanged;

    private enum DragMode
    {
        None, PointerPan, MiddlePan, Draw, Erase, Shape,
        SelectRect, SelectLasso, SelectMove, SelectScale, SelectRotate, SelectFree, TableLine, RulerMove, RulerRotate, ProtractorMove, ProtractorRotate, Laser
    }

    private DragMode _drag = DragMode.None;
    private Stroke? _liveStroke;
    private bool _pointerMoved;
    private DateTime _downAt;
    private bool _swipeFired;
    private readonly SwipeGate _swipeGate = new();
    private static double NowMs => DateTime.UtcNow.Ticks / 10000.0;
    private Point _downPos;
    private Point _downOffset;
    private Point? _eraserPos;

    // Selection
    private readonly List<Stroke> _selected = new();
    private Point _selectRectStart;       // page coords
    private Point _selectRectCurrent;     // page coords
    private readonly List<InkPoint> _lassoPoints = new(); // page coords
    private Point _lastPagePos;
    private List<TransformItem>? _transformBefore;
    private Point _scaleAnchor;           // page coords (opposite corner)
    private double _scaleStartDist;
    // Free transform (corner/edge distort) drag state.
    private (double MinX, double MinY, double MaxX, double MaxY) _freeBox;
    private int _freeCorner = -1, _freeEdge = -1;
    private bool _edgeResize; // side-dot axis resize, no distort
    private Point _freeStartPage;
    private List<(Stroke Stroke, List<InkPoint> Points)>? _freeSnapshot;
    private (double X, double Y)[]? _freeQuad;
    private Point _rotateCentre;          // page coords
    private double _rotatePrevAngle;
    // One selected table line (Pointer click on the line
    // itself): drag slides it, spacing the rows/columns for
    // annotation room. Whole-table move stays lasso/rectangle.
    private (Stroke Stroke, bool IsRow, int Index)? _tableLine;

    // Select/transform frame coalesce (audit 5.1): input samples
    // (raw history + WPF duplicate, often dozens per frame) only
    // update cheap transform state; the expensive part — re-
    // outlining selected visuals, SelectionChanged (action icons),
    // whole-canvas invalidate — runs at most once per display
    // frame, or immediately when a frame is already overdue
    // (weak-PC Rendering starvation guard, same idea as shape
    // preview). Lift/interruption flushes synchronously in
    // FinishTransformDrag, so the final position and the undo
    // snapshot are exact. Scale is deferred as a factor and
    // applied in place from the Before snapshot at flush: no
    // per-sample clone of every selected point.
    private readonly FrameCoalescer _transformFrames = new();
    private bool _transformFrameHooked;
    private double _lastTransformPaintMs;
    private bool _transformVisualsPending;
    private bool _overlayPaintPending;
    private bool _selectionChangedPending;
    private Stroke? _tableLineVisualPending;
    private double? _pendingScaleFactor;
    // Cumulative move-drag translation and the value it had when
    // the bounds cache was computed: flush translates the cache
    // by the difference, so a bounds read mid-frame (already
    // moved points) is never translated twice.
    private double _moveTotalDx, _moveTotalDy;
    private double _selBoundsMoveDx, _selBoundsMoveDy;
    private bool _transformBoundsStale;
    // Selection bounds cache: DrawSelection + the SelectionChanged
    // handler (action icons) used to rescan every selected point
    // per sample/render. Move drags translate the cache
    // analytically; scale/rotate/table-line invalidate it at
    // flush (one rescan per frame, shared by both readers);
    // every selection-set or external stroke change invalidates.
    private (double MinX, double MinY, double MaxX, double MaxY)?
        _selBoundsCache;
    private bool _selBoundsCacheValid;
    private void InvalidateSelectionBounds() =>
        _selBoundsCacheValid = false;

    public IReadOnlyList<Stroke> SelectedStrokes => _selected;
    public bool HasSelection => _selected.Count > 0;
    private readonly SelectionDoubleTapModule _doubleTap = new();
    private bool _selectionBarArmed;
    // Trial2 shape Move mode: normal Shapes drag ALWAYS draws
    // a new shape (even over an existing one). Dragging moves
    // a shape only after Move is chosen in the double-tap
    // options (or with Pointer/Select tools).
    private bool _shapeMoveArmed;
    public bool ShapeMoveArmed => _shapeMoveArmed;
    public void ToggleShapeMove()
    {
        _shapeMoveArmed = !_shapeMoveArmed;
        DiagSvc.Log("shape", $"moveMode={_shapeMoveArmed}");
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }
    private (Stroke Hit, Point Pos)? _shapeTapCandidate;
    /// <summary>True after double-tapping an existing
    /// annotation/shape, selecting with Select/Lasso, or
    /// flip/paste chaining. Single tap elsewhere and
    /// creation alone stay false (bar normally hidden).</summary>
    public bool SelectionBarArmed => _selectionBarArmed;
    private int _selectionBarArmCount;
    /// <summary>Increments on each fresh double-tap arm, so the
    /// Copy/Paste slot can reset to Copy on a new double-tap
    /// even when the same shape stays selected.</summary>
    public int SelectionBarArmCount => _selectionBarArmCount;

    internal bool RegisterExistingShapeTap(Stroke hit, Point pos)
    {
        bool eligible = SelectionBarModule.IsEligible(
            new[] { hit }, Tool);
        bool dbl = _doubleTap.Register(hit, NowMs, pos.X, pos.Y);
        _selectionBarArmed = SelectionBarModule.ShouldArm(
            Tool, eligible, dbl);
        if (_selectionBarArmed) _selectionBarArmCount++;
        if (_selectionBarArmed)
            DiagSvc.Artefact(ToolArtefact.SelectionBarShown,
                $"reason={(dbl ? "double-tap" : "selection-tool")} kind={hit.Kind} tool={Tool}");
        else if (!eligible)
            DiagSvc.Artefact(ToolArtefact.SelectionBarSuppressed,
                $"reason={SelectionBarModule.SuppressionReason(new[]{hit}, Tool)} kind={hit.Kind} tool={Tool}");
        return _selectionBarArmed;
    }

    internal void DisarmSelectionBar(string reason)
    {
        if (_selectionBarArmed)
            DiagSvc.Artefact(ToolArtefact.SelectionBarSuppressed,
                $"reason={reason} tool={Tool}");
        _selectionBarArmed = false;
    }

    public void ClearSelection()
    {
        // No-op when already empty (v0.7.18 tool-lag fix): every
        // tool switch called this, and the unconditional repaint
        // re-rendered the whole canvas (page + supersampled ink)
        // even though nothing was selected.
        _selectionBarArmed = false;
        _shapeMoveArmed = false;
        if (_selected.Count == 0 && _tableLine == null) return;
        _selected.Clear();
        _tableLine = null;
        InvalidateSelectionBounds();
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>Selects exactly these strokes (compass result, paste,
    /// duplicate) so handles + Duplicate bar appear immediately.</summary>
    public void SetSelection(IEnumerable<Stroke> strokes,
                             bool showBar = false)
    {
        _selectionBarArmed = showBar;
        _tableLine = null;
        _selected.Clear();
        _selected.AddRange(strokes.Where(s => Strokes.Contains(s)));
        InvalidateSelectionBounds();
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    // Ruler / protractor overlays (screen space, never exported)
    private bool _rulerVisible;
    private Point _rulerCenter = new(420, 320);
    private double _rulerAngleDeg;
    private const double RulerLength = 460;
    private const double RulerWidth = 56;
    private Point _rulerGrabOffset;
    // Pen edge-snapping: nearest overlay edge segment (screen DIP) the
    // current stroke is glued to (ruler / set square / drafter).
    private (Point A, Point B)? _snapSegment;

    private bool _protractorVisible;
    private Point _protractorCenter = new(420, 380);
    private const double ProtractorRadius = 150;
    private Point _protractorGrabOffset;
    private double _protractorAngleDeg;

    public bool RulerVisible
    {
        get => _rulerVisible;
        set
        {
            _rulerVisible = value;
            if (value && ActualWidth > 0)
                _rulerCenter = new Point(ActualWidth / 2, ActualHeight / 2);
            InvalidateVisual();
        }
    }

    public bool ProtractorVisible
    {
        get => _protractorVisible;
        set
        {
            bool was = _protractorVisible;
            _protractorVisible = value;
            if (value && !was && ActualWidth > 0)
            {
                _protractorCenter = new Point(ActualWidth / 2, ActualHeight * 0.62);
                _protractorAngleDeg = 0;
                DiagSvc.Artefact(ToolArtefact.ProtractorShown,
                    $"centre={_protractorCenter.X:0},{_protractorCenter.Y:0} singleOverlay=1");
            }
            if (!value && _drag is DragMode.ProtractorMove or DragMode.ProtractorRotate)
                _drag = DragMode.None;
            InvalidateVisual();
        }
    }

    // Laser pointer (fading trail, never saved/exported)
    private readonly List<(Point Pos, DateTime At)> _laser = new();
    private readonly DispatcherTimer _laserTimer;

    // Touch pan + inertia
    private int? _touchId;
    private Point _touchLast;
    private Point _touchStart;
    private DateTime _touchStartAt;
    private bool _touchSwipeFired;
    private bool _touchEditing;
    private Vector _touchVelocity; // DIP per second
    private DateTime _touchLastAt;
    private bool _stylusDown;

    // Palm erase (board duster): pen selected + hand rub = erase,
    // hand lift = pen again (tool itself never changes).
    // Active contacts only (rejected contacts are inert and never
    // reach ink/pan/palm paths); _contacts is the classification
    // source of truth (established-writer + blob-split rejection,
    // stale pruning) and _touches is its synced active cache.
    private readonly Dictionary<int, (Point Pos, double Size)> _touches = new();
    private readonly TouchContactTracker _contacts = new();
    private readonly PalmGestureMachine _palm = new();

    // Single large-contact palm (board merges the palm into one
    // contact): conservative classifier, Medium sensitivity by
    // default, not persisted yet. It only ever starts the duster
    // after averaged-size + rub proof; an established writer is
    // locked and never switches (see SinglePalmLogic).
    private readonly SinglePalmClassifier _singlePalm = new();

    /// <summary>Feed the single-palm classifier and log its
    /// diagnostic (contact size / average / thresholds / intent)
    /// on intent changes and on large-contact landings, so a board
    /// session's error.log carries the numbers needed to calibrate
    /// thresholds. Returns the contact's intent.</summary>
    private SinglePalmIntent FeedSinglePalm(
        int id, Point pos, double contactSize, bool isDown,
        bool writerAlreadyEstablished = false)
    {
        // Palm always on (trial2): no thumb/palm switch gates it.
        var before = _singlePalm.Intent;
        // All tools (Post16Fix6): single-palm classifier runs
        // in Stamp/Pointer/Select/... too, not only ink tools.
        bool inkTool = PalmLogic.PalmEraseAllowedInTool(Tool)
                       && GeometryAllowsInkAt(pos)
                       && !_touchEditing;
        var metrics = PhysicalDisplayMetrics.For(this);
        var intent = isDown
            ? _singlePalm.Begin(id, contactSize, pos.X, pos.Y, NowMs,
                                writerAlreadyEstablished, inkTool,
                                metrics.DipPerMm)
            : _singlePalm.Observe(id, contactSize, pos.X, pos.Y,
                                  NowMs, _contacts.Count,
                                  StylusWriting, inkTool,
                                  writerAlreadyEstablished);
        if ((intent != before
             && intent is SinglePalmIntent.Candidate
                          or SinglePalmIntent.Palm)
            || (isDown
                && contactSize >= _singlePalm.Thresholds.ExitDip))
            LogInput($"singlePalm {(isDown ? "down" : "move")} " +
                     _singlePalm.Diagnostic() +
                     $" scaleSource={metrics.Source}" +
                     $" dpiScale={metrics.DpiScale:0.00}" +
                     $" panelPx={metrics.PixelWidth}" +
                     $" panelMm={metrics.PhysicalWidthMm}",
                     force: true);
        return intent;
    }

    private void SyncActiveTouches()
    {
        _touches.Clear();
        foreach (var c in _contacts.ActiveContacts)
            _touches[c.Id] = (new Point(c.X, c.Y), c.Size);
    }

    /// <summary>Register a touch-down with the tracker. True when
    /// the contact is rejected (resting palm / blob-split while an
    /// established finger writes): tracked for its lift, inert.</summary>
    private bool TrackTouchDown(int id, Point pos, double size,
                                int? writerId)
    {
        bool rejected = _contacts.Down(id, pos.X, pos.Y, size,
                                       DateTime.UtcNow, writerId);
        SyncActiveTouches();
        return rejected;
    }

    private void TrackTouchMove(int id, Point pos, double size)
    {
        if (!_contacts.Move(id, pos.X, pos.Y, size, DateTime.UtcNow))
        {
            // Unknown id (board id change / stale-cleanup re-add):
            // adopt as an active contact; a writing finger's new id
            // is established at once (stroke already in progress).
            _contacts.Down(id, pos.X, pos.Y, size, DateTime.UtcNow);
            if (_touchWriting && id == _touchWritingId)
                _contacts.MarkEstablished(id);
        }
        SyncActiveTouches();
    }

    private void TrackTouchRemove(int id)
    {
        _contacts.Remove(id);
        SyncActiveTouches();
    }

    private void TrackTouchClear()
    {
        _contacts.Clear();
        _touches.Clear();
    }
    private bool _palmActive => _palm.IsErasing;
    /// <summary>Live contacts/pointers (all flavours): the
    /// fullscreen guard must see multi-finger gestures even when
    /// the board reports fingers as stylus/mouse, not touch.</summary>
    private Rect _toolbarExclusion = Rect.Empty;
    /// <summary>Toolbar glass rect in canvas coords: ink and
    /// page are clipped out from under the toolbar, so no
    /// stroke ever shows over/through the glass. Empty =
    /// toolbar hidden/collapsed to bubble.</summary>
    public void SetToolbarExclusion(Rect rect)
    {
        if (rect == _toolbarExclusion) return;
        _toolbarExclusion = rect;
        ApplyToolbarClip();
    }
    private void ApplyToolbarClip()
    {
        if (_toolbarExclusion.IsEmpty
            || ActualWidth <= 0 || ActualHeight <= 0)
        { Clip = null; return; }
        var full = new RectangleGeometry(
            new Rect(0, 0, ActualWidth, ActualHeight));
        // Trial9 shade: square hole corners showed as a
        // grey band around the rounded dock. Inset the
        // hole inside the glass body; page/ink show in
        // the rounded corners, glass still covers centre.
        var ex = _toolbarExclusion;
        double inset = Math.Min(10,
            Math.Min(ex.Width, ex.Height) / 4);
        var hole = new RectangleGeometry(new Rect(
            ex.X + inset, ex.Y + inset,
            Math.Max(0, ex.Width - 2 * inset),
            Math.Max(0, ex.Height - 2 * inset)));
        Clip = new CombinedGeometry(
            GeometryCombineMode.Exclude, full, hole);
    }

    /// <summary>Input side of the toolbar clip (tester:
    /// annotation behind the toolbar, toolbar not sensing
    /// press): a press/move inside the toolbar glass rect
    /// must never annotate/erase/select on the canvas. The
    /// visual clip alone hid the ink; the stroke still
    /// committed behind the glass and stranded capture
    /// routed later toolbar taps here.</summary>
    internal bool IsUnderToolbar(Point pos) =>
        !_toolbarExclusion.IsEmpty
        && TesterFixModule.PointInRect(pos.X, pos.Y,
            _toolbarExclusion.X, _toolbarExclusion.Y,
            _toolbarExclusion.Width, _toolbarExclusion.Height);

    // ----- Capture watchdog (toolbar hang) -----
    // A lost lift left mouse capture on the canvas: every
    // later toolbar tap routed to the canvas (annotation
    // behind the toolbar, toolbar dead) until some other
    // path released it. Watchdog: captured + button up, or
    // captured + no drag/owner, is stranded and released
    // within one tick. A live drag is never cut.
    private readonly DispatcherTimer _captureWatchdog =
        new() { Interval = TimeSpan.FromMilliseconds(250) };
    private DateTime _lastCanvasInputUtc = DateTime.MinValue;

    internal void NoteCanvasInput() =>
        _lastCanvasInputUtc = DateTime.UtcNow;

    internal void CaptureCanvasMouse()
    {
        CaptureMouse();
        if (!_captureWatchdog.IsEnabled)
            _captureWatchdog.Start();
    }

    private void CaptureWatchdogTick()
    {
        bool dragActive = _drag != DragMode.None
            || _geoDrag != GeoDrag.None || MultiTouchActive
            || _touchWriting || _touchEditing || _palmActive;
        bool buttonDown =
            Mouse.LeftButton == MouseButtonState.Pressed
            || Mouse.MiddleButton == MouseButtonState.Pressed;
        if (TesterFixModule.CaptureIsStranded(
                IsMouseCaptured, buttonDown, dragActive))
        {
            LogInput("capture watchdog: stranded capture released",
                     force: true);
            ReleaseCanvasCapture(clearOwner: true);
        }
        // Multitouch eraser/writer with no activity at all for
        // 5 s is a missed lift (stuck eraser overlay): end it
        // cleanly; the next finger writes at once.
        if (_multi.Count > 0
            && (DateTime.UtcNow - _lastMultiActivityUtc)
                .TotalSeconds > 5)
        {
            LogInput("multitouch watchdog: stale contacts ended",
                     force: true);
            EndAllMultiTouch();
        }
        if (!IsMouseCaptured && _multi.Count == 0)
            _captureWatchdog.Stop();
    }

    internal void ReleaseCanvasCapture(bool clearOwner)
    {
        if (IsMouseCaptured)
        {
            _releasingCapture = true;
            ReleaseMouseCapture();
            _releasingCapture = false;
        }
        if (clearOwner)
        {
            _pointerOwner.Release();
            _stylusDown = false;
            if (_drag == DragMode.None) _touchEditing = false;
        }
    }

    /// <summary>Toolbar press wins: called by the window on
    /// any chrome press. Clears a stale canvas owner/capture
    /// so the press reaches its real target; a genuine live
    /// canvas drag (button down, recent input) is untouched
    /// unless the press is inside the toolbar rect, which a
    /// canvas drag can never legitimately produce.</summary>
    public void ReleaseStaleCaptureForToolbarPress(
        bool pressInToolbarRect)
    {
        bool ownerActive = _pointerOwner.IsOwned
            || _touchEditing || _geoDrag != GeoDrag.None;
        if (TesterFixModule.ToolbarPressWins(
                pressInToolbarRect, IsMouseCaptured, ownerActive))
        {
            LogInput("toolbar press wins: stale owner cleared",
                     force: true);
            if (_drag is DragMode.SelectMove or DragMode.SelectScale
                or DragMode.SelectFree or DragMode.SelectRotate
                or DragMode.TableLine)
                CancelTransformDrag();
            else if (_drag is DragMode.Draw or DragMode.Shape)
                FinishLiveStroke();
            else if (_drag == DragMode.Erase)
                CommitEraseSession();
            _drag = DragMode.None;
            _touchEditing = false;
            ReleaseCanvasCapture(clearOwner: true);
            return;
        }
        // Ordinary chrome press: only stranded capture goes.
        bool dragActive = _drag != DragMode.None
            || MultiTouchActive || _touchWriting;
        bool buttonDown =
            Mouse.LeftButton == MouseButtonState.Pressed;
        if (TesterFixModule.CaptureIsStranded(
                IsMouseCaptured, buttonDown, dragActive))
            ReleaseCanvasCapture(clearOwner: true);
    }

    /// <summary>Erase session committed but still draining:
    /// MainWindow flushes it before a newer undo push/pop so
    /// undo order is action order.</summary>
    public bool EraseCommitPending => _eraseCommitPending;

    // Palm rub proof (cluster/hand): session starts at once
    // (writers inert/discarded), erase steps only after the
    // minimal rub proof; resting palm never erases.
    private readonly PalmRubTracker _palmRub = new();
    private bool _palmRubLogged;
    private DateTime _lastMultiActivityUtc = DateTime.MinValue;
    public int TouchContactCount => Math.Max(
        Math.Max(_contacts.Count, _inkPointers.Count),
        _multi.Count);
    /// <summary>True while the palm/hand duster is erasing.</summary>
    public bool PalmErasing => _palmActive
        || _multi.Values.Any(c =>
            c.Role == MultiTouchRole.PalmEraser);
    private Point _touchStartOffset;
    private Point _palmPos;
    private double _palmRadius = 70;
    private List<Point> _palmFingerLast = new();
    private DateTime _lastPalmActivityUtc = DateTime.MinValue;
    private string _lastPalmLogSig = "";
    private readonly DispatcherTimer _inertiaTimer;
    private Vector _inertiaVelocity;
    private bool _touchPanning;
    // Single pan owner: exactly one flavour/contact pans at a
    // time ("touch:{id}", "mouse", "middle", "inertia"). A second
    // finger's promoted mouse/stylus press, or a touch landing
    // during a mouse pan, must never start a competing pan that
    // fights the first (portrait Pointer drags zoomed/jumped).
    private string? _panOwner;
    // Pan/pinch view notifications are frame-coalesced: samples
    // update ViewScale/ViewOffset immediately (geometry always
    // exact), but SyncBaseTransform + invalidate + ViewChanged
    // run at most once per display frame, or immediately when a
    // frame is overdue; lift/interruption flushes synchronously.
    private readonly FrameCoalescer _panFrames = new();
    private bool _panFrameHooked;
    private double _lastPanNotifyMs;
    // Two-finger hand pinch zoom (every tool, windowed +
    // fullscreen, portrait + landscape). Post16Fix6: the board
    // reports fingers as stylusDown pen=False with distinct ids
    // and almost no touchDown, so real-touch-only pinch never
    // formed. PinchPairTracker admits non-pen stylus fingers
    // with near/time alias dedupe against touch/mouse flavours
    // of the same finger, so one finger in two flavours still
    // cannot invent a phantom pair.
    private readonly PinchPairTracker _pinchPointers = new();
    private bool _pinchCandidate;
    private bool _pinchActive;
    private bool _pinchSuppressRemaining;
    private bool _lockedPairPan; // zoom locked: pair pans only
    private int _pinchQualifyStreak;
    private double _pinchStartDistance;
    private double _pinchLastDistance;
    private Point _pinchStartCentroid;
    private Point _pinchLastCentroid;
    // Identity of the two pointers forming the pinch pair: when
    // membership changes (third finger lands/lifts, a pair member
    // lifts leaving the third), anchors re-seat on the new pair
    // instead of measuring the next move against the old pair's
    // centroid/distance (a sudden zoom/pan jump).
    private string _pinchPairSig = "";
    private bool _overlayDrawn;
    private DateTime _wheelSlideUntil = DateTime.MinValue;
    /// <summary>True while page is sliding (pointer/middle drag,
    /// touch pan, inertia, wheel scroll): NO hand/icon shown.</summary>
    public bool IsSliding =>
        (_drag is DragMode.PointerPan or DragMode.MiddlePan
            && _pointerMoved)
        || _touchPanning || _pinchActive || _inertiaTimer.IsEnabled
        || DateTime.UtcNow < _wheelSlideUntil;
    private void RaiseSlidingChanged() =>
        SlidingChanged?.Invoke(this, EventArgs.Empty);

    private readonly WheelSlideAccumulator _wheelSlides = new();
    private DateTime _lastWheelUtc = DateTime.MinValue;

    // Cached layers: page + committed ink in _baseVisual (rebuilt only
    // when ink/page/view changes), live freehand ink appended slice by
    // slice into _liveInkVisual (O(1) per pen point — the whole live
    // stroke is NEVER redrawn while writing), live shapes in
    // _liveVisual, selection/overlays in _overlayVisual. Writing no
    // longer repaints the whole page, every old stroke, or even the
    // current stroke for each sample: ink feels fast on the board.
    private readonly DrawingVisual _baseVisual = new();
    // Committed ink in its own visual/group (page bitmap stays in
    // _baseVisual) so a partial-erase drag can hide ink under an
    // opacity mask without touching the page or splitting strokes.
    private readonly DrawingVisual _inkVisual = new();
    // One child visual per stroke: erasing touches only the affected
    // stroke visuals, so ink disappears in real time with no mask
    // and no whole-layer repaint (v0.6.4).
    private readonly Dictionary<Stroke, DrawingVisual> _inkVisuals = new();
    // Supersampled ink bitmaps (v0.7.16): total committed bitmap
    // pixels on this canvas (budget in InkSupersample) and the
    // display scale they were rasterised at, so a settled zoom far
    // from it re-rasterises instead of upscaling soft.
    private long _inkBitmapPixels;
    private double _inkBitmapScale;
    // Live shape preview: ONE persistent child visual, re-recorded
    // in place at most once per display frame (FrameCoalescer).
    // Weak-PC root cause of "shape invisible while dragging, pen
    // smooth": pen ink is frame-coalesced with small dirty
    // regions, but shape drag rebuilt a new DrawingVisual,
    // cleared/re-added it in the visual tree and invalidated the
    // WHOLE canvas on every input sample — raw WM_POINTER history
    // alone delivers dozens of samples per update, plus the WPF
    // touch/mouse move for the same position. The weak PC's
    // render queue never presented a preview frame until lift.
    // Now samples only move the stroke points; the next frame
    // paints the latest state into the same visual, dirtying
    // only the shape's own bounds. Key guard: unchanged shape/
    // view never re-records.
    private readonly DrawingVisual _liveShapeVisual = new();
    // Dedicated TOPMOST screen-space preview overlay (weak-PC
    // report v1.0.8: rectangle/intelligent preview invisible
    // while dragging, final shape fine, high-end fine). The old
    // preview lived under the overlay in page coordinates behind
    // an 8 ms throttle + frame coalescer; on the weak PC the
    // render queue presented only the first dot / a straight
    // chord. This overlay is drawn synchronously on EVERY drag
    // sample, in screen coordinates, above every other layer,
    // independent of hardware profile / render tier.
    private readonly DrawingVisual _shapePreviewVisual = new();
    private ShapeRecognition.Recognized? _recognizedPreview;
    private double _lastRecognizeMs;
    private int _lastRecognizeCount;
    private int? _shapeStylusId;
    private readonly TransformGroup _liveShapeTransform = new()
    {
        Children = { new ScaleTransform(1, 1), new TranslateTransform(0, 0) }
    };
    private bool _liveShapeShown;
    private readonly FrameCoalescer _shapePreviewFrames = new();
    private double _lastShapePaintMs;
    // Diagnostics session counters (shape drag): samples in,
    // paints out; presented is counted globally at frame time.
    private int _diagShapeSamples;
    private int _diagShapePaints;
    private double _diagShapeStartMs;
    // Wet-ink group (item 2): retained segment visuals plus
    // ONE persistent tip visual as the last child, all under
    // a single group opacity. Pen group opacity is 1;
    // highlighter segments/tip are opaque geometry and the
    // group carries the translucency once, so joints never
    // double-darken or dash. Only a new segment's bounds /
    // the bounded tip window dirty per frame — never the
    // whole stroke, never the whole canvas.
    private readonly DrawingVisual _liveInkVisual = new();
    private readonly DrawingVisual _liveTipVisual = new();
    private readonly WetInkSegmentStats _wetStats = new();
    private string _wetTool = "Pen";
    private readonly DrawingVisual _liveVisual = new();
    private readonly DrawingVisual _multiVisual = new();
    private readonly DrawingVisual _overlayVisual = new();
    private bool _baseDirty = true;
    private bool _pageDirty;
    private void MarkInkDirty() => _baseDirty = true;
    // Per-visual supersample pixels, so replacing one stroke's
    // visual keeps the canvas budget accounting exact.
    private readonly Dictionary<DrawingVisual, long> _visualPixels = new();
    // Pan/zoom only moves this transform; page+ink are recorded once
    // in page coordinates, never re-outlined per pan move (audit fix).
    private readonly TransformGroup _baseTransform = new()
    {
        Children = { new ScaleTransform(1, 1), new TranslateTransform(0, 0) }
    };
    private void SyncBaseTransform()
    {
        ((ScaleTransform)_baseTransform.Children[0]).ScaleX = ViewScale;
        ((ScaleTransform)_baseTransform.Children[0]).ScaleY = ViewScale;
        ((TranslateTransform)_baseTransform.Children[1]).X = ViewOffset.X;
        ((TranslateTransform)_baseTransform.Children[1]).Y = ViewOffset.Y;
    }

    // ----- Interaction bitmap scaling (v0.6.9) -----
    // Fant (HighQuality) re-scaling of the huge page bitmap on every
    // pan/zoom/erase/write frame is pure raster cost; the bitmap is
    // rendered well above display resolution, so Linear looks clean
    // while moving. Settled (no interaction for SettleDelayMs) goes
    // back to HighQuality for the sharpest resting page. Tier 0
    // software rendering stays Linear always (RenderPolicy).
    private readonly DispatcherTimer _scalingSettleTimer;
    private DateTime _lastInteractionNoteUtc = DateTime.MinValue;

    private static BitmapScalingMode ToWpfScaling(PageScaling scaling) =>
        scaling == PageScaling.HighQuality
            ? BitmapScalingMode.HighQuality
            : BitmapScalingMode.Linear;

    private void ApplyScaling(bool interacting)
    {
        var mode = ToWpfScaling(RenderPolicy.ScalingFor(
            GraphicsSvc.Tier, interacting,
            GraphicsSvc.Profile.PageScalingAlwaysLinear));
        // Base page bitmap ONLY (v0.7.15): setting this on the
        // whole canvas let Linear scaling touch cached ink
        // visuals while writing — a blurred/fringed stroke edge
        // that sharpened on settle. Vector ink is never scaled.
        if (RenderOptions.GetBitmapScalingMode(_baseVisual) != mode)
            RenderOptions.SetBitmapScalingMode(_baseVisual, mode);
    }

    /// <summary>Called from pan/zoom (NotifyViewChanged), writing
    /// (AppendLiveInk) and erasing (QueueErase). Throttled: stylus
    /// samples arrive far faster than the settle timer needs
    /// restarting, so notes within 100 ms of the last are folded —
    /// worst case the page settles ~150 ms after the hand stops.</summary>
    private void NoteInteraction()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastInteractionNoteUtc).TotalMilliseconds < 100 &&
            _scalingSettleTimer.IsEnabled)
            return;
        _lastInteractionNoteUtc = now;
        ApplyScaling(interacting: true);
        _scalingSettleTimer.Stop();
        _scalingSettleTimer.Start();
    }
    // Whole stage hit-tests (base content is page-sized under a
    // transform, so it cannot provide the hit surface itself).
    protected override HitTestResult HitTestCore(PointHitTestParameters p) =>
        new PointHitTestResult(this, p.HitPoint);
    protected override int VisualChildrenCount => 8;
    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _baseVisual,
        1 => _inkVisual,
        2 => _d3dContainer,
        3 => _liveInkVisual,
        4 => _multiVisual,
        5 => _liveVisual,
        6 => _overlayVisual,
        _ => _shapePreviewVisual
    };

    // Incremental live-ink state (see AppendLiveInk). Curve
    // segments are emitted one raw sample behind the hand (a
    // midpoint-quadratic segment needs its next sample); the
    // remaining tip + prediction redraw in place each sample.
    private bool _liveStarted;
    private int _liveCurveIndex = 1; // next segment centre to emit
    private InkPoint? _liveTipCenter; // last emitted curve point
    private (double X, double Y) _livePrevLeft, _livePrevRight;
    private double _livePrevHalf;
    private double _liveArcLength; // arc to last emitted point
    // Curve samples not yet emitted: the last taper-length of the
    // stroke stays in the redrawn tip so its end taper is already
    // final; emitted prefix can never change shape on lift.
    private readonly List<InkPoint> _livePending = new();
    // Every curve sample of this stroke (emitted + pending): on
    // lift these become the stored points verbatim.
    private readonly List<InkPoint> _liveFinalSamples = new();
    // Phase-3 ink core: reusable sample buffer + arc scratch, so
    // the live path allocates no per-segment/per-frame lists.
    private readonly InkSampleBuffer _liveSampleBuffer = new();
    private double[] _liveArcScratch = new double[256];
    private readonly Dictionary<int, Brush> _liveBrushCache = new();
    private bool _liveFrameHooked;
    private bool _liveSuppressPrediction;
    private InkPoint? _livePrevCenter; // centre before _liveTipCenter (overlap)
    private DispatcherTimer? _liveTipTimer;
    private static readonly Brush PageShadowBrush = Frozen(new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)));
    private static readonly Brush PageEmptyBrush = Frozen(new SolidColorBrush(Color.FromRgb(11, 18, 32)));
    private static readonly Pen PageEmptyPen = FrozenPen(new SolidColorBrush(Color.FromRgb(30, 41, 59)), 1);
    private static Brush Frozen(SolidColorBrush b) { b.Freeze(); return b; }
    private static Pen FrozenPen(Brush b, double w) { var p = new Pen(b, w); p.Freeze(); return p; }

    // Velocity dynamics tracking for the stroke being laid.
    private DateTime _lastInkAt;
    private Point _lastInkPagePos;
    private double _inkSpeedEma;
    // Single ink-feed owner flavour ("raw"/"touch"/"stylus"/
    // "mouse"): the flavour that started the stroke feeds it;
    // duplicate flavours of the same fingertip are dropped
    // before any pressure/time update (their interleaving made
    // measured speed spike and ink thin, worst on high-end PCs
    // delivering raw history + touch + promoted events). Another
    // flavour takes over only after the owner falls silent
    // (missed lift / suppressed moves), so the path never gaps
    // for longer than the silence window.
    private string? _inkFeedOwner;
    private DateTime _inkFeedLastUtc = DateTime.MinValue;
    private const double InkFeedSilenceMs = 120.0;

    // One-finger writing state (pen/highlighter/eraser + finger).
    private bool _touchWriting;
    private int? _touchWritingId;
    // Second/ghost contact landed mid-stroke: writing is suspended,
    // not killed. Back to one contact it resumes (gap-checked).
    private bool _touchSuspended;
    private bool _touchResumeGap;

    // Pointer ownership (v0.7.3): first contact owns the drag,
    // touch adopts a stroke its promoted mouse/stylus event
    // started, promoted duplicates never end/restart it.
    private readonly PointerOwnership _pointerOwner = new();
    private bool _realPenDown; // true stylus (not finger promotion)
    private bool _releasingCapture;
    private DateTime _lastInputLogUtc = DateTime.MinValue;
    private DateTime _lastTouchActivityUtc = DateTime.MinValue;
    private DateTime _lastTouchMoveUtc = DateTime.MinValue;
    /// <summary>Sentinel writing id: finger stroke started by its
    /// promoted stylus event before any touch event arrived.</summary>
    private const int PromotedFingerId = -999;

    // ALL simultaneous ink pointers across flavours/ids (v0.7.9).
    // Board verdict: each finger arrives as its own stylus/mouse
    // ink pointer, never as simultaneous touch contacts, so the
    // touch-contact palm rule never fired and 2/3 fingers drew
    // 2/3 overlapping lines into the one live stroke. Pen/
    // highlighter: 2 ink pointers inert, 3+ = palm erase,
    // whatever flavour each finger arrived as (v0.7.12). Same-finger promoted
    // duplicates alias to one pointer (see InkPointerTracker).
    private readonly InkPointerTracker _inkPointers = new();
    private bool _inkPalmActive;
    // Exactly two ink pointers (v0.7.12): inert pair. A mistouch
    // second finger must not erase and must not draw a second
    // line; the live stroke is committed, both fingers do
    // nothing until a third finger turns it into a hand erase
    // or the pair lifts / drops to one (instant reset).
    private bool _inkTwoFingerInert;
    // Palm ended below 3 pointers: the remaining finger is inert
    // until it lifts, it must not start writing mid-rub.
    private bool _inkPalmSuppressed;
    private DateTime _inkPalmSuppressedSinceUtc = DateTime.MinValue;
    private DateTime _liveStrokeStartedUtc = DateTime.MinValue;
    // Decisive palm reset (v0.7.10): board verdict was palm erase
    // worked, then writing never came back — stuck as eraser
    // until the pen tool was tapped several times (tool change
    // reset state). Cause: an aliased pointer entry survives
    // until EVERY flavour (touch+stylus+mouse) lifts, and the
    // board does not reliably send every flavour lift, so the
    // suppressed remainder / palm phase never cleared and the
    // next finger joined a phantom pointer as "second finger"
    // = erase again. Fix: palm state resets by itself — on
    // all-lift, on a fresh single-finger down after the rub, and
    // on a short timeout — never only on tool tap.
    private readonly DispatcherTimer _palmResetTimer =
        new() { Interval = TimeSpan.FromMilliseconds(40) };

    private void ArmPalmResetTimer()
    {
        if (!_palmResetTimer.IsEnabled) _palmResetTimer.Start();
    }

    /// <summary>Force palm/pointer state back to idle: erase
    /// session committed as one undo, tracker empty, inert flag
    /// cleared, palm phase idle. The selected pen tool was never
    /// changed, so the next single finger writes at once.</summary>
    private void ForceResetPalmState(string reason,
                                     int? keepTouchId = null)
    {
        if (!_inkPalmActive && !_inkPalmSuppressed && !_palmActive
            && !_inkTwoFingerInert
            && _inkPointers.Count == 0) return;
        LogInput($"palm force reset ({reason})", force: true);
        _palmResetTimer.Stop();
        if (_palmActive) EndPalmErase(force: true);
        _inkPalmActive = false;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        _inkPalmSuppressedSinceUtc = DateTime.MinValue;
        _inkPointers.Clear();
        _palm.Reset();
        // A fresh finger that triggered this reset keeps its
        // contact (it is about to write); every phantom contact
        // from the rub is dropped.
        if (keepTouchId is int keep)
        {
            foreach (var c in _contacts.AllContacts.ToList())
                if (c.Id != keep) _contacts.Remove(c.Id);
            SyncActiveTouches();
        }
        else TrackTouchClear();
        _touchId = null;
        InvalidateVisual(); // duster glyph gone
    }

    private void PalmResetTimerTick()
    {
        var now = DateTime.UtcNow;
        if (_inkPalmSuppressed
            && (now - _inkPalmSuppressedSinceUtc).TotalMilliseconds
                >= InkPointerTracker.SuppressedResetMs)
        {
            ForceResetPalmState("suppressed remainder timeout");
            return;
        }
        // Trial7: raw HID palm is exempt from the 80 ms
        // reset (trial6: timer killed it at 85-95 ms while
        // the HID aggregate stayed on and never re-fired,
        // so the hand wrote). Lift is owned by RawHid
        // (lift/timeout/removal) + heartbeat refresh; only
        // a >3 s heartbeat silence (lost lift) backstops.
        if (_rawPalmActive)
        {
            if (_lastPalmActivityUtc != DateTime.MinValue
                && (now - _lastPalmActivityUtc)
                    .TotalMilliseconds >= 3000)
                ForceResetPalmState(
                    "raw palm heartbeat timeout");
            return;
        }
        // Post16Fix6 continuous palm: an ACTIVE palm with
        // pointers still down is never timer-killed for a
        // pause between samples. The old 80 ms kill hit the
        // merged one-pointer hand (count 1 < 3) mid-rub: the
        // eraser suddenly stopped, then restarted moments
        // later on the next big-contact sample. Timer now
        // backstops only all-lifted stuck state (80 ms) or a
        // long phantom hold (2.5 s); missed lifts are still
        // caught instantly by the fresh-down stale reset.
        if ((_inkPalmActive || _palmActive)
            && _lastPalmActivityUtc != DateTime.MinValue
            && ((_inkPointers.Count == 0
                 && (now - _lastPalmActivityUtc).TotalMilliseconds
                    >= InkPointerTracker.PalmStaleResetMs)
                || (now - _lastPalmActivityUtc).TotalMilliseconds
                    >= 2500))
        {
            ForceResetPalmState("palm activity timeout");
            return;
        }
        if (!_inkPalmActive && !_inkPalmSuppressed && !_palmActive
            && !_inkTwoFingerInert)
            _palmResetTimer.Stop();
    }


    public PageCanvas()
    {
        AddVisualChild(_baseVisual);
        AddVisualChild(_inkVisual);
        InitD3DVisuals(); // D3D ink layer under live visuals
        AddVisualChild(_liveInkVisual);
        _liveInkVisual.Children.Add(_liveTipVisual);
        AddVisualChild(_multiVisual);
        AddVisualChild(_liveVisual);
        AddVisualChild(_overlayVisual);
        AddVisualChild(_shapePreviewVisual); // topmost: live shape
        _baseVisual.Transform = _baseTransform;
        _inkVisual.Transform = _baseTransform;
        _multiVisual.Transform = _baseTransform;
        // Persistent preview child (see field note): added once,
        // content re-recorded in place per frame while dragging.
        _liveShapeVisual.Transform = _liveShapeTransform;
        _liveVisual.Children.Add(_liveShapeVisual);
        ClipToBounds = true;
        Focusable = false;
        // Suppress Windows touch gestures (edge/back swipe, flicks,
        // press-and-hold, tap feedback) on the writing surface: the
        // "Back" icon while writing was the OS gesture UI.
        IsManipulationEnabled = false;
        // PalmFormula: manipulation eaten at the canvas so
        // pinch/zoom/pan can never rise to the window/shell
        // from the writing surface (both multitouch modes;
        // pinch zoom is handled manually from touch events).
        ManipulationStarting += (_, e) =>
        { e.Cancel(); e.Handled = true; };
        ManipulationDelta += (_, e) =>
        { e.Cancel(); e.Handled = true; };
        ManipulationCompleted += (_, e) => e.Handled = true;
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
        // Page bitmap scaling (v0.6.9): HighQuality (Fant) only when
        // settled; Linear while pan/zoom/write/erase re-scale the
        // huge page bitmap every frame, and Linear always on Tier 0
        // software rendering. See NoteInteraction / RenderPolicy.
        // Ink is vector geometry, unaffected — AA stays on below.
        RenderOptions.SetBitmapScalingMode(_baseVisual, ToWpfScaling(
            RenderPolicy.ScalingFor(
                GraphicsSvc.Tier, interacting: false,
                GraphicsSvc.Profile.PageScalingAlwaysLinear)));
        _scalingSettleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(RenderPolicy.SettleDelayMs),
        };
        _scalingSettleTimer.Tick += (_, _) =>
        {
            _scalingSettleTimer.Stop();
            ApplyScaling(interacting: false);
            // Trial7: no zoom-settle ink rebuild. Committed
            // ink is vector (sharp at any scale); rebuilding
            // every visual after zoom was a delayed swap.
        };
        // Vector ink must anti-alias (never EdgeMode.Aliased): smooth
        // edges at any zoom/DPI, ink is geometry, not a bitmap.
        RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);
        // Grayscale AA, never ClearType subpixel: RGB colour
        // fringe on text/ink edges on the board (2026-12-26).
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Animated);
        // Supersampled ink bitmaps downscale with Fant only
        // (v0.7.16), on the ink layers themselves — the base page
        // bitmap keeps its own Linear/HighQuality policy above.
        foreach (var inkLayer in new[]
                 { _inkVisual, _liveInkVisual, _multiVisual, _liveVisual })
            RenderOptions.SetBitmapScalingMode(
                inkLayer, BitmapScalingMode.HighQuality);

        _laserTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _laserTimer.Tick += (_, _) =>
        {
            _laser.RemoveAll(p => (DateTime.UtcNow - p.At).TotalMilliseconds > 900);
            if (_laser.Count == 0) _laserTimer.Stop();
            InvalidateVisual();
        };

        _inertiaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _palmResetTimer.Tick += (_, _) => PalmResetTimerTick();
        _captureWatchdog.Tick += (_, _) => CaptureWatchdogTick();
        _inertiaTimer.Tick += (_, _) =>
        {
            _inertiaVelocity *= 0.92;
            if (_inertiaVelocity.Length < 12)
            {
                _inertiaTimer.Stop();
                ReleasePan("inertia");
                RaiseSlidingChanged();
                return;
            }
            // Stop dead at the page edge instead of pushing into blank.
            if (!ApplyPanDelta(_inertiaVelocity.X * 0.016, _inertiaVelocity.Y * 0.016))
            {
                _inertiaTimer.Stop();
                ReleasePan("inertia");
                RaiseSlidingChanged();
            }
        };
    }


    private double _lastTextTapMs;
    private Point _lastTextTapPos;

    /// <summary>Text tool tap (mouse/touch/stylus): one physical
    /// tap raises one request — promoted twins within 900ms near
    /// the same spot are swallowed, so the editor never reopens
    /// itself after closing.</summary>
    private void RequestTextTap(Point screenPos)
    {
        if (PageSwapPending) return;
        double now = NowMs;
        if (now - _lastTextTapMs < 900 &&
            (screenPos - _lastTextTapPos).Length < 28)
            return;
        _lastTextTapMs = now;
        _lastTextTapPos = screenPos;
        WritingStarted?.Invoke(this, EventArgs.Empty);
        var page = ScreenToPage(screenPos);
        Stroke? existing = null;
        double tol = 14.0 / Math.Max(0.2, ViewScale);
        for (int i = Strokes.Count - 1; i >= 0; i--)
            if (Strokes[i].Kind == ShapeKind.Text &&
                ShapeSvc.HitTest(Strokes[i], page.X, page.Y, tol))
            { existing = Strokes[i]; break; }
        if (existing != null) SetSelection(new[] { existing });
        TextTapRequested?.Invoke(page, existing);
    }

    // Stamp-pen trail (trial21): press places one sticker, then
    // moving the pen lays the SAME sticker along the path, spaced
    // by StampLaserToolModule.TrailSpacingDip. Twin flavours
    // (touch + promoted mouse) cannot double-place: spacing is
    // measured from the last placed sticker.
    private bool _stampTrailActive;
    private Point _stampTrailLast;

    private void BeginStampTrail(Point screenPos)
    {
        _stampTrailActive = true;
        _stampTrailLast = screenPos;
        PlaceStamp(screenPos);
    }

    private void StampTrailTo(Point screenPos)
    {
        if (!_stampTrailActive || Tool != ToolKind.Stamp) return;
        if (IsUnderToolbar(screenPos)) return;
        double spacing = StampLaserToolModule.TrailSpacingDip(
            StampHalfSize, ViewScale);
        if (!StampLaserToolModule.ShouldTrailPlace(
                _stampTrailLast.X, _stampTrailLast.Y,
                screenPos.X, screenPos.Y, spacing))
            return;
        _stampTrailLast = screenPos;
        PlaceStamp(screenPos);
    }

    private void EndStampTrail() => _stampTrailActive = false;

    /// <summary>Tap-to-place stamp: filled icon centred on the tap,
    /// pen colour, teacher-chosen size; every tap places one more.</summary>
    private void PlaceStamp(Point screenPos)
    {
        if (PageSwapPending) return;
        // One tap, one stamp: dedupe lives in the stamp module's
        // own state (touch + promoted-mouse twins swallowed).
        if (!StampModule.TryPlace(NowMs, screenPos.X, screenPos.Y))
        {
            DiagSvc.ArtefactCount(ToolArtefact.StampTwinSwallowed);
            return;
        }
        DiagSvc.ArtefactCount(ToolArtefact.StampPlaced);
        var p = ScreenToPage(screenPos);
        double half = InkPalette.ClampStampSize(StampHalfSize);
        var stroke = new Stroke
        {
            Kind = ShapeKind.Stamp,
            Stamp = CurrentStamp,
            Color = CurrentColor,
            Width = Math.Clamp(half * 0.22, 1.2, 14.0),
            Opacity = 1,
            PressureSensitive = false,
            Points = StampGeometry.BoxPoints(p.X, p.Y, half)
        };
        StrokeCompleted?.Invoke(stroke);
        // Stamp rule: repeated taps place many; never select,
        // never show Copy/Flip/Delete/Done for a stamp.
        _selectionBarArmed = false;
        _selected.Clear();
        InvalidateSelectionBounds();
        DiagSvc.Artefact(ToolArtefact.SelectionBarSuppressed,
            "reason=stamp tool=Stamp");
        SelectionChanged?.Invoke();
        MarkInkDirty();
        InvalidateVisual();
    }

}
