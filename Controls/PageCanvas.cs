using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

/// <summary>Before/after snapshot of one stroke moved/scaled with the Select tool (for undo).</summary>
public sealed record TransformItem(Stroke Stroke, List<InkPoint> Before, double WidthBefore,
                                   List<InkPoint> After, double WidthAfter,
                                   string? ColorBefore = null, string? ColorAfter = null,
                                   List<double>? TableRowsBefore = null,
                                   List<double>? TableRowsAfter = null,
                                   List<double>? TableColsBefore = null,
                                   List<double>? TableColsAfter = null);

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
    private const double MinScale = 0.15;   // DIP per PDF point
    private const double MaxScale = 9.0;
    private const double ActualSizeScale = 96.0 / 72.0; // 100% = true PDF size

    public BitmapSource? PageImage { get; private set; }
    public Size PageSizePt { get; private set; }
    public IReadOnlyList<Stroke> Strokes { get; private set; } = Array.Empty<Stroke>();

    private ToolKind _tool = ToolKind.Pointer;
    public ToolKind Tool
    {
        get => _tool;
        set
        {
            if (_tool == value) return;
            _tool = value;
            // Tool change mid-contact: no stale touch/palm state may
            // leak into the new tool (v0.7.5 analysis patch).
            ResetTouchInput(commitLive: true);
        }
    }
    public string CurrentColor { get; set; } = "#FFDC2626";
    /// <summary>Highlighter ink colour (colour wheel can change it).</summary>
    public string HighlighterColor { get; set; } = "#FFFACC15";
    public double CurrentThickness { get; set; } = InkPalette.PenThicknessDefault;
    /// <summary>Highlighter stroke width in PDF points (its own slider,
    /// persisted separately from pen thickness; was a fixed 14).</summary>
    public double HighlighterThickness { get; set; } =
        InkPalette.HighlighterThicknessDefault;
    public PenType CurrentPenType { get; set; } = PenType.Fountain;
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
    /// <summary>Stamp icon placed on tap.</summary>
    public StampKind CurrentStamp { get; set; } = StampKind.Star;
    /// <summary>Stamp half-size in page points (own slider, wide
    /// range: tiny rating stars to big markers).</summary>
    public double StampHalfSize { get; set; } = InkPalette.StampSizeDefault;
    public ShapeKind CurrentShape { get; set; } = ShapeKind.Line;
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
    /// <summary>Selection set changed (MainWindow shows Duplicate/Delete bar).</summary>
    public event Action? SelectionChanged;
    /// <summary>Sliding (pan/scroll/inertia) started or ended:
    /// cursor must hide while sliding, restore after.</summary>
    public event EventHandler? SlidingChanged;

    private enum DragMode
    {
        None, PointerPan, MiddlePan, Draw, Erase, Shape,
        SelectRect, SelectLasso, SelectMove, SelectScale, SelectRotate, TableLine, RulerMove, RulerRotate, ProtractorMove, Laser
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

    public void ClearSelection()
    {
        // No-op when already empty (v0.7.18 tool-lag fix): every
        // tool switch called this, and the unconditional repaint
        // re-rendered the whole canvas (page + supersampled ink)
        // even though nothing was selected.
        if (_selected.Count == 0 && _tableLine == null) return;
        _selected.Clear();
        _tableLine = null;
        InvalidateSelectionBounds();
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>Selects exactly these strokes (compass result, paste,
    /// duplicate) so handles + Duplicate bar appear immediately.</summary>
    public void SetSelection(IEnumerable<Stroke> strokes)
    {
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
            _protractorVisible = value;
            if (value && ActualWidth > 0)
                _protractorCenter = new Point(ActualWidth / 2, ActualHeight * 0.62);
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
        if (!ThumbEraserEnabled)
            return SinglePalmIntent.Writer;
        var before = _singlePalm.Intent;
        bool inkTool = PalmLogic.IsInkTool(Tool)
                       && ActiveGeoTool == GeoToolKind.None
                       && !_touchEditing;
        var intent = isDown
            ? _singlePalm.Begin(id, contactSize, pos.X, pos.Y, NowMs,
                                writerAlreadyEstablished, inkTool)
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
                     _singlePalm.Diagnostic(), force: true);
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
    public int TouchContactCount =>
        Math.Max(_contacts.Count, _inkPointers.Count);
    /// <summary>True while the palm/hand duster is erasing.</summary>
    public bool PalmErasing => _palmActive;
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
    // Two-finger pinch zoom (Pointer tool, windowed + fullscreen).
    // REAL TOUCH CONTACTS ONLY: promoted stylus/mouse flavours of
    // one finger used to alias into a phantom pair (offset/lag
    // past the duplicate radius) and a one-finger portrait pan
    // zoomed instead. Pen-tool two-finger rub erase is untouched
    // (separation-stable, all flavours via _inkPointers).
    private readonly InkPointerTracker _pinchPointers = new();
    private bool _pinchCandidate;
    private bool _pinchActive;
    private bool _pinchSuppressRemaining;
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

    private DateTime _lastWheelPageChange = DateTime.MinValue;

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
    private readonly DrawingVisual _liveInkVisual = new();
    private readonly DrawingVisual _predictedVisual = new();
    private readonly DrawingVisual _liveVisual = new();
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
            GraphicsInfo.Tier, interacting,
            GraphicsInfo.Profile.PageScalingAlwaysLinear));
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
    protected override int VisualChildrenCount => 7;
    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _baseVisual,
        1 => _inkVisual,
        2 => _liveInkVisual,
        3 => _predictedVisual,
        4 => _liveVisual,
        5 => _overlayVisual,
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
        // Active palm with 2+ pointers still down is NOT timer-
        // killed for holding still; missed lifts are caught by
        // the fresh-down stale reset (<=80 ms silence). Timer
        // only backstops a below-2/suppressed remainder.
        if ((_inkPalmActive || _palmActive)
            && _inkPointers.Count < 2
            && _lastPalmActivityUtc != DateTime.MinValue
            && (now - _lastPalmActivityUtc).TotalMilliseconds
                >= InkPointerTracker.PalmStaleResetMs)
        {
            ForceResetPalmState("palm activity timeout");
            return;
        }
        if (!_inkPalmActive && !_inkPalmSuppressed && !_palmActive
            && !_inkTwoFingerInert)
            _palmResetTimer.Stop();
    }

    // ----- Single pan owner + frame-coalesced pan notify -----

    private bool ClaimPan(string owner)
    {
        // Inertia is a leftover glide, not a held contact: any
        // real press takes the view over from it at once.
        if (_panOwner == "inertia" && owner != "inertia")
        {
            _inertiaTimer.Stop();
            _panOwner = null;
        }
        if (_panOwner == null || _panOwner == owner)
        {
            _panOwner = owner;
            return true;
        }
        return false;
    }

    /// <summary>Release the pan (only by its owner, or any owner
    /// when <paramref name="owner"/> is null: pinch/reset takeover)
    /// and flush the coalesced notification so listeners see the
    /// exact final offset.</summary>
    private void ReleasePan(string? owner)
    {
        if (owner != null && _panOwner != owner) return;
        _panOwner = null;
        FlushPanNotify();
    }

    /// <summary>Queue one view notification for the next display
    /// frame; a sample arriving a frame or more after the last
    /// notification flushes immediately (weak-PC Rendering
    /// starvation guard, same contract as transform paint).</summary>
    private void RequestPanNotify()
    {
        if (NowMs - _lastPanNotifyMs >= 16)
        {
            CancelPanFrame();
            _lastPanNotifyMs = NowMs;
            NotifyViewChanged();
        }
        else if (_panFrames.Request())
        {
            _panFrameHooked = true;
            CompositionTarget.Rendering += OnPanFrame;
        }
    }

    private void OnPanFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnPanFrame;
        _panFrameHooked = false;
        if (_panFrames.Consume())
        {
            _lastPanNotifyMs = NowMs;
            NotifyViewChanged();
        }
    }

    private void CancelPanFrame()
    {
        _panFrames.Cancel();
        if (_panFrameHooked)
        {
            CompositionTarget.Rendering -= OnPanFrame;
            _panFrameHooked = false;
        }
    }

    /// <summary>Deliver a queued pan notification now (lift,
    /// interruption, reset): final view state is never left
    /// unannounced.</summary>
    private void FlushPanNotify()
    {
        if (!_panFrames.Queued) return;
        CancelPanFrame();
        _lastPanNotifyMs = NowMs;
        NotifyViewChanged();
    }

    // ----- Two-finger pinch zoom + pan (Pointer tool) -----

    private string PinchPairSignature() =>
        _pinchPointers.Count >= 2
            ? _pinchPointers.Keys[0] + "|" + _pinchPointers.Keys[1]
            : "";

    /// <summary>Seat start/last anchors on the current pair without
    /// moving the view: pair formation and every membership change
    /// start measuring from where the fingers actually are.</summary>
    private void ReanchorPinch()
    {
        var pts = _pinchPointers.Positions;
        _pinchStartDistance = _pinchLastDistance =
            PinchZoomLogic.Distance(pts[0].X, pts[0].Y, pts[1].X, pts[1].Y);
        _pinchStartCentroid = _pinchLastCentroid = new Point(
            (pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);
        _pinchPairSig = PinchPairSignature();
        _pinchQualifyStreak = 0;
    }

    /// <summary>Drop pinch members that are no longer real touch
    /// contacts (missed-lift phantom; the contact tracker's own
    /// stale prune on touch-down removes the phantom contact
    /// first). No time-based prune here: a finger held still
    /// before the second lands is a legitimate pinch member.
    /// A candidate that loses its pair this way ends cleanly; the
    /// remaining real finger is NOT suppressed (it never pinched).</summary>
    private void PrunePinchStale()
    {
        if (_pinchPointers.Count == 0) return;
        var live = _contacts.AllContacts
            .Where(c => !c.Rejected)
            .Select(c => $"touch:{c.Id}")
            .ToHashSet();
        int before = _pinchPointers.Count;
        _pinchPointers.RetainKeys(live);
        if (_pinchPointers.Count == before) return;
        LogInput($"pinch stale prune {before}->{_pinchPointers.Count}",
                 force: true);
        if (_pinchPointers.Count < 2
            && (_pinchCandidate || _pinchActive))
        {
            _pinchCandidate = false;
            _pinchActive = false;
            _pinchSuppressRemaining = false;
            _pinchPairSig = "";
            _pinchQualifyStreak = 0;
            RaiseSlidingChanged();
        }
    }

    /// <summary>Second finger / pinch takes over: finish or cancel
    /// whatever one-finger drag was in progress, cleanly, before
    /// the view starts moving under it. Transform drags (move /
    /// scale / rotate / table line) FINISH — the shape stays where
    /// the first finger put it, as one undo unit. Box/lasso
    /// selection drags CANCEL — the previous selection stands, no
    /// half-drawn loop selects on lift. Pan/ruler/protractor just
    /// stop. Without this the drag stayed live through the pinch:
    /// its moves kept transforming against a moving view and its
    /// lift finished against pinch positions.</summary>
    private void EndDragForSecondFinger()
    {
        switch (_drag)
        {
            case DragMode.SelectMove or DragMode.SelectScale
                or DragMode.SelectRotate or DragMode.TableLine:
                FinishTransformDrag();
                break;
            case DragMode.SelectRect:
                CancelOverlayPaint();
                break; // cancel: selection unchanged
            case DragMode.SelectLasso:
                CancelOverlayPaint();
                _lassoPoints.Clear(); // cancel: selection unchanged
                break;
            case DragMode.Shape:
                _liveStroke = null; // cancel the half-drawn shape
                DrawLiveLayer();
                break;
        }
        _drag = DragMode.None;
        _touchEditing = false;
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _touchPanning = false;
        _inertiaTimer.Stop();
        ReleasePan(null); // pinch/second finger owns the view now
        _pointerOwner.Release();
        InvalidateVisual();
    }

    /// <summary>One combined pinch step (zoom + centroid pan in a
    /// single view change / notification): the page point under
    /// the old centroid lands under the new one. See
    /// PinchZoomLogic.Transform for the drift this replaces.</summary>
    private void ApplyPinchStep(Point oldCentroid, Point newCentroid,
                                double factor)
    {
        if (LockMode == MoveLock.Locked) return;
        var (scale, offsetX, offsetY) = PinchZoomLogic.Transform(
            oldCentroid.X, oldCentroid.Y, newCentroid.X, newCentroid.Y,
            factor, ViewScale, ViewOffset.X, ViewOffset.Y,
            MinScale, MaxScale,
            locked: false,
            verticalOnly: LockMode == MoveLock.VerticalOnly);
        if (scale == ViewScale
            && Math.Abs(offsetX - ViewOffset.X) < 0.01
            && Math.Abs(offsetY - ViewOffset.Y) < 0.01)
            return;
        ViewScale = scale;
        ViewOffset = ClampedOffset(new Point(offsetX, offsetY));
        SyncBaseTransform(); InvalidateVisual();
        RequestPanNotify(); // listeners coalesced, flushed on lift
    }

    /// <summary>Pinch is formed ONLY by two real touch contacts.
    /// Promoted stylus/mouse flavours never enter the tracker:
    /// one finger reported in two flavours (offset/lagging past
    /// the alias radius) formed a phantom pair and a one-finger
    /// portrait pan zoomed instead of panning. Boards that report
    /// fingers only as stylus/mouse keep pan/swipe; they lose
    /// pinch rather than zooming by accident.</summary>
    private bool PinchDown(string source, int id, Point pos)
    {
        if (source != "touch") return false;
        if (Tool != ToolKind.Pointer || PageSwapPending) return false;
        // A rejected contact (blob-split of the pan finger) is not
        // a second finger and must never complete a pinch pair.
        if (_contacts.IsRejected(id)) return false;
        PrunePinchStale();
        if (_pinchPointers.Count == 0 && !_pinchCandidate)
            _pinchSuppressRemaining = false;
        _pinchPointers.Down(source, id, pos.X, pos.Y, NowMs);
        if (_pinchPointers.Count < 2) return false;
        if (_pinchCandidate)
        {
            // Pair already formed: a third finger landing must not
            // reset an active pinch back to candidate or re-anchor
            // it. Only a genuine pair membership change re-seats
            // the anchors, keeping the active state.
            if (PinchPairSignature() != _pinchPairSig) ReanchorPinch();
            return true;
        }
        _pinchCandidate = true;
        _pinchActive = false;
        ReanchorPinch();
        // Pinch takes over: finish/cancel the one-finger drag
        // (shape edit, table line, box/lasso, pan) cleanly.
        EndDragForSecondFinger();
        RaiseSlidingChanged();
        LogInput($"pinch candidate dist={_pinchStartDistance:0}", force: true);
        return true;
    }

    private bool PinchMove(string source, int id, Point pos)
    {
        if (source != "touch") return false;
        if (Tool != ToolKind.Pointer) return false;
        PrunePinchStale();
        // Unknown move NEVER creates a pinch member: only a real
        // touch-down forms the pair. Swallow it while a candidate
        // is deciding (no pan under a forming pinch); otherwise
        // fall through to the normal one-finger paths, which
        // ignore ids they do not own.
        if (!_pinchPointers.Contains($"touch:{id}"))
            return _pinchCandidate || _pinchSuppressRemaining;
        if (_pinchSuppressRemaining && _pinchPointers.Count <= 1)
        {
            _pinchPointers.Move(source, id, pos.X, pos.Y, NowMs,
                                createUnknown: false);
            return true; // remaining finger inert until lift
        }
        if (_pinchPointers.Count == 0) return false;
        _pinchPointers.Move(source, id, pos.X, pos.Y, NowMs,
                            createUnknown: false);
        if (_pinchPointers.Count < 2) return false;
        if (!_pinchCandidate)
        {
            // Pair present without a candidate (state reset under
            // two held contacts): anchor now, finish/cancel the
            // one-finger drag it interrupted.
            _pinchCandidate = true;
            _pinchActive = false;
            ReanchorPinch();
            EndDragForSecondFinger();
            return true;
        }
        if (PinchPairSignature() != _pinchPairSig)
        {
            // Membership changed under the move (a member
            // replaced): re-seat anchors on the new pair, keep
            // the active state, move nothing this sample.
            ReanchorPinch();
            return true;
        }
        var pts = _pinchPointers.Positions;
        double dist = PinchZoomLogic.Distance(
            pts[0].X, pts[0].Y, pts[1].X, pts[1].Y);
        var centroid = new Point((pts[0].X + pts[1].X) / 2,
                                 (pts[0].Y + pts[1].Y) / 2);
        if (!_pinchActive)
        {
            double travel = (centroid - _pinchStartCentroid).Length;
            if (!PinchZoomLogic.Qualifies(_pinchStartDistance, dist, travel))
            {
                _pinchQualifyStreak = 0;
                return true; // candidate: no pan/swipe while deciding
            }
            // Stronger qualification: the separation change must
            // hold for consecutive moves, so one noisy sample
            // cannot zoom a pan. Catch-up below still applies the
            // full accumulated travel.
            if (++_pinchQualifyStreak
                < PinchZoomLogic.QualifyStreakMoves)
                return true;
            _pinchActive = true;
            var startCentroid = _pinchStartCentroid;
            double factor = PinchZoomLogic.ActivationFactor(
                _pinchStartDistance, dist);
            _pinchLastDistance = dist;
            _pinchLastCentroid = centroid;
            RaiseSlidingChanged();
            LogInput("pinch zoom active", force: true);
            ApplyPinchStep(startCentroid, centroid, factor);
            return true;
        }
        double stepFactor = PinchZoomLogic.Factor(_pinchLastDistance, dist);
        var lastCentroid = _pinchLastCentroid;
        _pinchLastDistance = dist;
        _pinchLastCentroid = centroid;
        ApplyPinchStep(lastCentroid, centroid, stepFactor);
        return true;
    }

    private bool PinchUp(string source, int id)
    {
        if (source != "touch") return false;
        if (_pinchPointers.Count == 0 && !_pinchCandidate
            && !_pinchSuppressRemaining) return false;
        bool wasPair = _pinchCandidate || _pinchActive;
        int remaining = _pinchPointers.Up(source, id);
        if (remaining >= 2)
        {
            // A pair member lifted and a third finger remains (or
            // the third lifted): if the pair membership changed,
            // re-seat anchors on the surviving pair, keep the
            // active state — the next move must not measure
            // against the departed finger's centroid/distance.
            if (_pinchCandidate
                && PinchPairSignature() != _pinchPairSig)
                ReanchorPinch();
            return true;
        }
        FlushPanNotify(); // final pinch view state, announced now
        if (wasPair && remaining == 1)
        {
            // One finger left: inert until it lifts, never a
            // sudden pan/swipe from the pinch position.
            _pinchCandidate = false;
            _pinchActive = false;
            _pinchSuppressRemaining = true;
            _pinchPairSig = "";
            _pinchQualifyStreak = 0;
            RaiseSlidingChanged();
            return true;
        }
        _pinchCandidate = false;
        _pinchActive = false;
        _pinchSuppressRemaining = false;
        _pinchPairSig = "";
        _pinchQualifyStreak = 0;
        _pinchPointers.Clear();
        RaiseSlidingChanged();
        return wasPair;
    }

    private void ResetPinch()
    {
        _pinchPointers.Clear();
        _pinchCandidate = false;
        _pinchActive = false;
        _pinchSuppressRemaining = false;
        _pinchPairSig = "";
        _pinchQualifyStreak = 0;
    }

    private bool InkToolActive =>
        PalmLogic.IsInkTool(Tool) && ActiveGeoTool == GeoToolKind.None
        && !_realPenDown && !PageSwapPending;

    /// <summary>Register an ink pointer-down (touch/stylus/mouse).
    /// True = handled here (palm erase or suppressed remainder):
    /// caller must not write with this event.</summary>
    private bool InkPointerDown(string source, int id, Point pos,
                                double contactSize = 0)
    {
        if (!InkToolActive) return false;
        // Decisive reset (v0.7.10): palm already ended below 3
        // pointers and this is a genuinely NEW finger landing
        // (not an alias flavour of the remaining finger): the
        // rub is over, this finger writes. Without this it
        // joined the phantom remainder as a second pointer and
        // palm erase restarted forever (stuck eraser).
        // v0.7.11: ANY fresh down after the rub resets at once,
        // even same key / same spot as the phantom remainder
        // (IsNewFinger gating made the first immediate write
        // erase and only the second touch write). A down while
        // palm is active but silent >80 ms is likewise a new
        // write after missed lifts, not a finger joining a rub
        // (a joining finger lands while the rub is moving).
        if ((_inkPalmSuppressed && !_inkPalmActive)
            || ((_inkPalmActive || _palmActive)
                && _lastPalmActivityUtc != DateTime.MinValue
                && (DateTime.UtcNow - _lastPalmActivityUtc)
                    .TotalMilliseconds
                    >= InkPointerTracker.PalmStaleResetMs))
            ForceResetPalmState("fresh down after palm erase",
                keepTouchId: source == "touch" ? id : null);
        // Self-heal between gestures: a missed lift must not make
        // the next single finger a phantom second pointer.
        if (!_inkPalmActive && !_inkPalmSuppressed && !_touchWriting
            && !_inkTwoFingerInert
            && _drag == DragMode.None && !_palmActive)
            _inkPointers.Clear();
        var ev = _inkPointers.Down(source, id, pos.X, pos.Y, NowMs,
                                   contactSize);
        LogInput($"inkPointerDown {source}:{id} ev={ev} " +
                 $"size={contactSize:0} pointers={_inkPointers.Count}" +
                 $"[{string.Join(",", _inkPointers.Keys)}] pos={pos}",
                 force: true);
        if (_inkPointers.IsPalm)
        {
            BeginInkPalm(alwaysDiscard: false);
            return true;
        }
        if (_inkPointers.IsTwoFinger)
        {
            EnterTwoFingerInert(discardZigzag: false);
            return true;
        }
        return _inkPalmSuppressed || _inkTwoFingerInert;
    }

    /// <summary>Second finger landed (v0.7.12): commit the live
    /// stroke (a mistouch must not destroy annotation), then both
    /// fingers are inert — no erase, no second line. A shared-id
    /// zigzag stroke is the one exception: it is already corrupted
    /// alternating lines, so it is discarded. A third finger
    /// upgrades this to palm erase; dropping to one finger resets
    /// instantly so the next fresh touch writes.</summary>
    private void EnterTwoFingerInert(bool discardZigzag)
    {
        if (_inkTwoFingerInert && !discardZigzag) return;
        LogInput($"twoFinger inert pointers={_inkPointers.Count}" +
                 $"[{string.Join(",", _inkPointers.Keys)}] " +
                 $"discardZigzag={discardZigzag}", force: true);
        if (_touchWriting)
        {
            if (discardZigzag) CancelTouchInk();
            else EndTouchInk(); // commit, never discard on mistouch
        }
        else if (_drag == DragMode.Draw)
        {
            if (discardZigzag) { _liveStroke = null; ClearLiveInk(); }
            else FinishLiveStroke();
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
        // Table-line drag interrupted by the second finger:
        // finish it (one undo) instead of leaving it live under
        // the inert pair.
        if (_drag is DragMode.TableLine or DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectRotate)
            EndDragForSecondFinger();
        _inkTwoFingerInert = true;
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
    }

    /// <summary>Register an ink pointer move. True = handled here
    /// (palm erasing at the pointers' centroid, or suppressed).</summary>
    private bool InkPointerMove(string source, int id, Point pos,
                                double contactSize = 0)
    {
        if (!InkToolActive) return false;
        // Backstop (v0.7.11): a suppressed remainder move resets
        // state instantly and is inert itself — it never erases
        // with one finger and never blocks the next fresh down.
        if (_inkPalmSuppressed && !_inkPalmActive)
        {
            ForceResetPalmState("suppressed remainder move");
            return true;
        }
        if (_inkPointers.Count == 0) return false;
        var ev = _inkPointers.Move(source, id, pos.X, pos.Y, NowMs,
                                   contactSize);
        if (ev == InkPointerEvent.Split)
        {
            // One shared id alternating between two fingers: the
            // live stroke is a zigzag between them, always discard.
            LogInput($"inkPointerSplit {source}:{id} " +
                     $"pointers={_inkPointers.Count}" +
                     $"[{string.Join(",", _inkPointers.Keys)}]",
                     force: true);
            // Split = two fingers share one id: inert pair (the
            // zigzag stroke is discarded), NOT erase (v0.7.12).
            if (_inkPointers.IsPalm) BeginInkPalm(alwaysDiscard: true);
            else EnterTwoFingerInert(discardZigzag: true);
            return true;
        }
        if (_inkPointers.IsPalm)
        {
            if (_inkPalmActive) PalmEraseStep();
            else BeginInkPalm(alwaysDiscard: false);
            return true;
        }
        if (_inkPointers.IsTwoFinger)
        {
            // 2-finger rub (v0.7.15): both fingers travelled
            // together = duster. Landing/mistouch alone (one
            // finger still, or neither travelled) stays inert.
            if (_inkPointers.TwoFingerRubQualified())
                BeginInkPalm(alwaysDiscard: false);
            else
                EnterTwoFingerInert(discardZigzag: false);
            return true;
        }
        return _inkPalmSuppressed || _inkTwoFingerInert;
    }

    /// <summary>Register an ink pointer lift. Palm erase ends
    /// below 3 pointers as ONE undo unit; a remaining finger
    /// stays suppressed until it lifts. True = handled here.</summary>
    private bool InkPointerUp(string source, int id)
    {
        if (!_inkPointers.Contains($"{source}:{id}")
            && !_inkPalmActive && !_inkPalmSuppressed
            && !_inkTwoFingerInert)
            return false;
        int remaining = _inkPointers.Up(source, id);
        LogInput($"inkPointerUp {source}:{id} remaining={remaining} " +
                 $"inkPalm={_inkPalmActive} suppressed={_inkPalmSuppressed}",
                 force: true);
        if (_inkPalmActive)
        {
            if (remaining < InkPointerTracker.PalmPointerCount)
            {
                // Rub over: reset INSTANTLY (v0.7.11), whether one
                // finger remains or none. No suppressed window:
                // the remaining finger is simply forgotten (its
                // later moves/lift are inert unknowns), and the
                // next fresh down writes at once. Suppressed is
                // set first only so ForceReset does not early-out
                // when remaining == 0 and contacts still linger.
                _inkPalmSuppressed = true;
                _inkPalmSuppressedSinceUtc = DateTime.UtcNow;
                EndPalmErase(force: true); // one undo for the rub
                ForceResetPalmState("pointers below 3");
            }
            return true;
        }
        if (_inkTwoFingerInert)
        {
            // Pair dropped to one/none: instant reset, remaining
            // finger forgotten (its moves are inert unknowns),
            // next fresh touch writes with no delay (v0.7.11/12).
            if (remaining < 2)
                ForceResetPalmState("two-finger pair ended");
            return true;
        }
        if (_inkPalmSuppressed)
        {
            if (remaining == 0)
                ForceResetPalmState("suppressed remainder lifted");
            return true;
        }
        return false;
    }

    /// <summary>Second ink pointer while the first is active:
    /// the gesture is a duster, not two strokes. A young stroke
    /// (fingers landing together to rub) is discarded, never
    /// committed as stray ink; a long-established stroke the
    /// teacher really wrote is committed first.</summary>
    private void BeginInkPalm(bool alwaysDiscard)
    {
        if (_inkPalmActive) { PalmEraseStep(); return; }
        if (PageSwapPending) return;
        bool young = (DateTime.UtcNow - _liveStrokeStartedUtc)
                     .TotalMilliseconds < 1200;
        bool discard = alwaysDiscard || young;
        LogInput($"inkPalm begin pointers={_inkPointers.Count}" +
                 $"[{string.Join(",", _inkPointers.Keys)}] " +
                 $"discardStroke={discard} young={young}", force: true);
        if (_touchWriting)
        {
            if (discard) CancelTouchInk();
            else EndTouchInk();
        }
        else if (_drag == DragMode.Draw)
        {
            if (discard) { _liveStroke = null; ClearLiveInk(); }
            else FinishLiveStroke();
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
        if (_drag is DragMode.TableLine or DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectRotate)
            EndDragForSecondFinger();
        _inkPalmActive = true;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        ArmPalmResetTimer(); // missed lifts reset by timeout
        var (cx, cy, _) = _inkPointers.Centroid();
        _palm.Observe(Tool,
                      Math.Max(InkPointerTracker.PalmPointerCount,
                               _inkPointers.Count), 40,
                      false, cx, cy);
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        _palmPos = new Point(cx, cy);
        WritingStarted?.Invoke(this, EventArgs.Empty);
        PalmEraseStep();
    }

    /// <summary>Clear every touch/palm/stylus flag (window
    /// deactivated, tool change, page change). A missed TouchUp on
    /// the board must never leave a phantom contact that makes
    /// every later finger a "second contact" with no ink.</summary>
    public void ResetTouchInput(bool commitLive = true)
    {
        if (_palmActive) EndPalmErase(force: true);
        else _palm.Reset();
        _palmResetTimer.Stop();
        _singlePalm.Reset();
        _inkPointers.Clear();
        _rawPointersDown.Clear();
        _rawWriterId = null;
        ResetPinch();
        _inkPalmActive = false;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        _inkPalmSuppressedSinceUtc = DateTime.MinValue;
        if (_touchWriting)
        {
            if (commitLive) EndTouchInk();
            else
            {
                _touchWriting = false;
                _touchWritingId = null;
                _liveStroke = null;
                ClearLiveInk();
                if (_drag is DragMode.Draw or DragMode.Erase)
                    _drag = DragMode.None;
            }
        }
        if (_drag is DragMode.TableLine or DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectRotate)
        {
            FinishTransformDrag();
            _drag = DragMode.None;
        }
        _touchSuspended = false;
        _touchResumeGap = false;
        TrackTouchClear();
        _touchId = null;
        _touchEditing = false;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ReleasePan(null); // flush + free the pan owner
        _stylusDown = false;
        _realPenDown = false;
        _pointerOwner.Release();
        _swipeGate.Lift();
    }

    private void LogInput(string what, bool force = false)
    {
        // Board diagnosis: every down/up is logged (force), moves
        // throttled. error.log shows exactly which flavour the
        // board sent and why a finger did or did not write.
        var now = DateTime.UtcNow;
        if (!force && (now - _lastInputLogUtc).TotalSeconds < 1) return;
        _lastInputLogUtc = now;
        ErrorLog.AppendInfo(
            $"input {what}: owner={_pointerOwner.Owner} drag={_drag} " +
            $"tool={Tool} geo={ActiveGeoTool} touches={_touches.Count}/{_contacts.Count} " +
            $"touchWriting={_touchWriting}/{_touchWritingId} " +
            $"palmPhase={_palm.Phase} palmContacts={_contacts.Count} " +
            $"inkPointers={_inkPointers.Count}" +
            $"[{string.Join(",", _inkPointers.Keys)}] " +
            $"inkPalm={_inkPalmActive} " +
            $"stylusDown={_stylusDown} realPen={_realPenDown} " +
            $"swapPending={PageSwapPending}", "Input");
    }

    /// <summary>True when a touch lands on/near the live stroke:
    /// it is the same finger whose promoted stylus/mouse event
    /// started the stroke, not a resting hand elsewhere.</summary>
    private bool TouchNearLiveStroke(Point pos)
    {
        if (_liveStroke == null || _liveStroke.Points.Count == 0)
            return false;
        var last = _liveStroke.Points[^1];
        var screen = PageToScreen(last.X, last.Y);
        return (pos - screen).Length <= 90;
    }

    public PageCanvas()
    {
        AddVisualChild(_baseVisual);
        AddVisualChild(_inkVisual);
        AddVisualChild(_liveInkVisual);
        AddVisualChild(_predictedVisual);
        AddVisualChild(_liveVisual);
        AddVisualChild(_overlayVisual);
        AddVisualChild(_shapePreviewVisual); // topmost: live shape
        _baseVisual.Transform = _baseTransform;
        _inkVisual.Transform = _baseTransform;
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
                GraphicsInfo.Tier, interacting: false,
                GraphicsInfo.Profile.PageScalingAlwaysLinear)));
        _scalingSettleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(RenderPolicy.SettleDelayMs),
        };
        _scalingSettleTimer.Tick += (_, _) =>
        {
            _scalingSettleTimer.Stop();
            ApplyScaling(interacting: false);
            // Zoom settled far from the scale committed ink bitmaps
            // were supersampled at: re-rasterise at the new scale
            // so edges stay sharp, never upscaled-soft (v0.7.16).
            // Never mid-drag or mid-erase: those own the visuals.
            if (_drag == DragMode.None && _eraseSnapshot == null
                && GraphicsInfo.Profile.InkSupersampleFactor(
                       GraphicsInfo.Tier) > 1
                && InkSupersample.NeedsReRender(
                    _inkBitmapScale, InkDisplayScale))
                RebuildInkVisuals();
        };
        // Vector ink must anti-alias (never EdgeMode.Aliased): smooth
        // edges at any zoom/DPI, ink is geometry, not a bitmap.
        RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);
        // Supersampled ink bitmaps downscale with Fant only
        // (v0.7.16), on the ink layers themselves — the base page
        // bitmap keeps its own Linear/HighQuality policy above.
        foreach (var inkLayer in new[]
                 { _inkVisual, _liveInkVisual, _predictedVisual, _liveVisual })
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

    /// <summary>
    /// True while a slide change is waiting for its bitmap: the previous
    /// page stays fully displayed (no white flash, no effect) and drawing
    /// is paused so ink cannot land on the wrong page.
    /// </summary>
    public bool PageSwapPending { get; set; }

    public void SetPage(BitmapSource? image, Size pageSizePt, IReadOnlyList<Stroke> strokes)
    {
        // Page swap mid-drain: finish the erase on the old page
        // first so its undo/autosave land on the right page.
        if (_eraseSnapshot != null)
        {
            FlushEraseQueue();
            FinalizeEraseSession();
        }
        ResetTouchInput(commitLive: false); // page change: no stale contacts
        _laser.Clear(); // screen-coord trail must not carry over
        PageImage = image;
        PageSizePt = pageSizePt;
        Strokes = strokes;
        _liveStroke = null;
        ClearLiveInk();
        DrawLiveLayer(); // no preview from the old page lingers
        _selected.Clear(); InvalidateSelectionBounds();
        SelectionChanged?.Invoke(); // always sync selection UI
        PageSwapPending = false;
        MarkInkDirty();
        PageImageChanged?.Invoke(this, EventArgs.Empty);
        // Keep the user's position, clamped only if the new page would
        // otherwise reveal blank space beyond its edges.
        ViewOffset = ClampedOffset(ViewOffset);
        InvalidateVisual();
    }

    /// <summary>Swap only the bitmap (sharper re-render of the same page):
    /// strokes, selection and transform are untouched, no flicker.</summary>
    public void SetPageImage(BitmapSource image)
    {
        PageImage = image;
        PageSwapPending = false;
        // Same page/ink: redraw ONLY the page bitmap. Marking ink
        // dirty here rebuilt every supersampled stroke on each
        // zoom re-render (second full rebuild per zoom).
        _pageDirty = true;
        PageImageChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>The no-blank clamp for a candidate offset at the current scale.</summary>
    private Point ClampedOffset(Point offset)
    {
        if (PageSizePt.Width <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return offset;
        var (x, y) = ViewGeometry.ClampOffset(ActualWidth, ActualHeight,
            PageSizePt.Width, PageSizePt.Height, ViewScale, offset.X, offset.Y,
            preserveX: LockMode == MoveLock.VerticalOnly);
        return new Point(x, y);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // Resize never refits; only clamps offset. Base content is in
        // page coordinates under a transform, so no repaint needed.
        var clamped = ClampedOffset(ViewOffset);
        if (clamped != ViewOffset) ViewOffset = clamped;
        SyncBaseTransform();
        InvalidateVisual();
    }

    public void SetStrokes(IReadOnlyList<Stroke> strokes)
    {
        if (_eraseSnapshot != null)
        {
            var incoming = new HashSet<Stroke>(strokes);
            if (_eraseSnapshot.All(incoming.Contains))
            {
                // New ink written while the erase queue drains:
                // adopt it into the session (never erased by the
                // queued path, never dropped by the final rebuild)
                // and keep the live erase visuals as they are.
                foreach (var st in strokes)
                {
                    if (_eraseSnapshot.Contains(st)) continue;
                    _eraseSnapshot.Add(st);
                    // Background cutter adopts it in job order:
                    // chunks queued before it cannot erase it.
                    _eraseStateVersion++;
                    _eraseFinalData = null;
                    _eraseFinalizeRequested = false;
                    SendEraseJob(new EraseJob(
                        EraseJobKind.Adopt, Adopted: st));
                    if (_inkVisuals.ContainsKey(st)) continue;
                    var visual = RecordStrokeVisual(
                        st, supersample: false);
                    _inkVisuals[st] = visual;
                    _inkVisual.Children.Add(visual);
                    QueueSupersampleUpgrade(st);
                }
                InvalidateVisual();
                return;
            }
            // Undo/redo/page change mid-drain: finish first.
            FlushEraseQueue();
            FinalizeEraseSession();
        }
        if (!TryIncrementalSetStrokes(strokes))
        {
            Strokes = strokes;
            MarkInkDirty();
        }
        // External stroke/point changes (undo/redo/delete) can
        // move selected ink without a drag: cached bounds die here.
        InvalidateSelectionBounds();
        if (_selected.RemoveAll(s => !strokes.Contains(s)) > 0)
            SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>Pen/eraser priority: stroke lift must NOT rebuild
    /// every supersampled stroke on a dense page. Append-only
    /// records only new ink; removal-only drops only its visuals;
    /// erase-finish (visuals already final) adopts with no rebuild.
    /// Anything else falls back to full rebuild.</summary>
    private bool TryIncrementalSetStrokes(IReadOnlyList<Stroke> strokes)
    {
        if (_baseDirty || PageSizePt.Width <= 0) return false;
        var old = Strokes;
        // Erase finish: visuals already show exactly these strokes.
        if (strokes.Count == _inkVisuals.Count &&
            strokes.All(_inkVisuals.ContainsKey))
        {
            Strokes = strokes;
            return true;
        }
        // Append-only (normal stroke commit).
        if (strokes.Count >= old.Count &&
            old.SequenceEqual(strokes.Take(old.Count)) &&
            old.All(_inkVisuals.ContainsKey))
        {
            for (int i = old.Count; i < strokes.Count; i++)
            {
                if (_inkVisuals.ContainsKey(strokes[i])) continue;
                // Vector now (no lift hitch), supersample on idle.
                var visual = RecordStrokeVisual(
                    strokes[i], supersample: false);
                _inkVisuals[strokes[i]] = visual;
                _inkVisual.Children.Add(visual);
                QueueSupersampleUpgrade(strokes[i]);
            }
            Strokes = strokes;
            return true;
        }
        // Removal-only, order preserved (undo/delete/clear).
        var newSet = new HashSet<Stroke>(strokes);
        if (strokes.Count <= old.Count &&
            strokes.SequenceEqual(old.Where(newSet.Contains)) &&
            old.All(_inkVisuals.ContainsKey))
        {
            foreach (var st in old)
            {
                if (newSet.Contains(st)) continue;
                var visual = _inkVisuals[st];
                if (_visualMembers.TryGetValue(visual, out var members)
                    && members.Count > 1)
                    return false; // shared erase visual: full rebuild
                _inkVisual.Children.Remove(visual);
                _inkVisuals.Remove(st);
                _visualMembers.Remove(visual);
                if (_visualPixels.Remove(visual, out long px))
                    _inkBitmapPixels -= px;
            }
            Strokes = strokes;
            return true;
        }
        return false;
    }

    public void RefreshInk() { MarkInkDirty(); InvalidateVisual(); }

    // ----- Deferred supersample polish (perf trial) -----
    // Stroke lift used to rasterise a 3x bitmap synchronously:
    // the hitch landed exactly when the hand lifts, delaying the
    // next stroke and the next tool tap. Now commit records plain
    // vector instantly (same geometry, GPU AA) and the bitmap
    // upgrade runs on idle in small batches (PerfPolicy). Polish
    // never competes with the hand.
    private readonly HashSet<Stroke> _pendingSupersample = new();
    private DispatcherTimer? _supersampleTimer;

    private void QueueSupersampleUpgrade(Stroke stroke)
    {
        if (GraphicsInfo.Profile.InkSupersampleFactor(
                GraphicsInfo.Tier) <= 1)
            return; // weak PC / Tier 0: vector is the final quality
        _pendingSupersample.Add(stroke);
        _supersampleTimer ??= new DispatcherTimer();
        _supersampleTimer.Stop();
        _supersampleTimer.Interval = TimeSpan.FromMilliseconds(
            GraphicsInfo.Profile.SupersampleUpgradeDelayMs);
        _supersampleTimer.Tick -= SupersampleUpgradeTick;
        _supersampleTimer.Tick += SupersampleUpgradeTick;
        _supersampleTimer.Start();
    }

    private void SupersampleUpgradeTick(object? sender, EventArgs e)
    {
        _supersampleTimer?.Stop();
        if (!PerfPolicy.CanUpgradeSupersample(
                dragActive: _drag != DragMode.None,
                eraseActive: _eraseSnapshot != null,
                pendingCount: _pendingSupersample.Count))
        {
            if (_pendingSupersample.Count > 0)
            {
                _supersampleTimer!.Interval = TimeSpan.FromMilliseconds(
                    GraphicsInfo.Profile.SupersampleUpgradeDelayMs);
                _supersampleTimer.Start();
            }
            return;
        }
        var batch = _pendingSupersample
            .Take(GraphicsInfo.Profile.SupersampleUpgradeBatch).ToList();
        foreach (var st in batch) _pendingSupersample.Remove(st);
        // Only strokes still on the page with a sole visual:
        // shared erase visuals keep vector until a full rebuild
        // (replacing one would drop its siblings).
        var ready = batch.Where(st =>
            _inkVisuals.TryGetValue(st, out var v) &&
            (!_visualMembers.TryGetValue(v, out var m) ||
             m.Count <= 1)).ToList();
        if (ready.Count > 0)
        {
            RefreshStrokeVisuals(ready, supersample: true);
            InvalidateVisual();
        }
        if (_pendingSupersample.Count > 0)
        {
            _supersampleTimer!.Interval = TimeSpan.FromMilliseconds(
                GraphicsInfo.Profile.SupersampleUpgradeBatchDelayMs);
            _supersampleTimer.Start();
        }
    }

    // ----- View transform (user-controlled only) -----

    public void FitWidth()
    {
        if (PageSizePt.Width <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return;
        // Flush: page fills the width exactly, top edge at the screen top
        // (tall A4) or centred (short page). No margin, no blank.
        var (scale, x, y) = ViewGeometry.FitWidth(ActualWidth, ActualHeight,
            PageSizePt.Width, PageSizePt.Height, MinScale, MaxScale);
        ViewScale = scale;
        ViewOffset = new Point(x, y);
        NotifyViewChanged();
    }

    public void FitPage()
    {
        if (PageSizePt.Width <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return;
        // Flush on the limiting axis: no blank above/below when height
        // limits, centred on the other axis, never distorted.
        var (scale, x, y) = ViewGeometry.FitPage(ActualWidth, ActualHeight,
            PageSizePt.Width, PageSizePt.Height, MinScale, MaxScale);
        ViewScale = scale;
        ViewOffset = new Point(x, y);
        NotifyViewChanged();
    }

    /// <summary>Zoom keeping the page point under <paramref name="screenPoint"/> fixed on screen.
    /// Locked: no zoom. VerticalOnly: horizontal offset never changes.</summary>
    public void ZoomAt(Point screenPoint, double factor)
    {
        if (LockMode == MoveLock.Locked) return;
        var pagePoint = ScreenToPage(screenPoint);
        double oldOffsetX = ViewOffset.X;
        ViewScale = ClampScale(ViewScale * factor);
        ViewOffset = new Point(screenPoint.X - pagePoint.X * ViewScale,
                               screenPoint.Y - pagePoint.Y * ViewScale);
        if (LockMode == MoveLock.VerticalOnly)
            ViewOffset = new Point(oldOffsetX, ViewOffset.Y);
        // Anchored zoom, then clamped into the no-blank range.
        ViewOffset = ClampedOffset(ViewOffset);
        NotifyViewChanged();
    }

    public void ZoomCenter(double factor) =>
        ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), factor);

    /// <summary>Shifts the offset without touching scale (e.g. top-bar collapse compensation).</summary>
    /// <summary>Returns the dy actually applied after clamping, so the
    /// caller can reverse exactly that much (fullscreen compensation).</summary>
    public double ShiftOffset(double dx, double dy)
    {
        NoteInteraction();
        double beforeY = ViewOffset.Y;
        ViewOffset = ClampedOffset(new Point(ViewOffset.X + dx, ViewOffset.Y + dy));
        SyncBaseTransform();
        InvalidateVisual();
        return ViewOffset.Y - beforeY;
    }

    /// <summary>Restores a saved view exactly (tab switch / project
    /// reopen): scale + offset as the teacher left them, clamped only
    /// against showing blank space. Never a refit.</summary>
    public void RestoreView(double scale, Point offset)
    {
        if (scale > 0) ViewScale = ClampScale(scale);
        ViewOffset = ClampedOffset(offset);
        NotifyViewChanged();
    }

    /// <summary>Pan honouring the movement lock and the no-blank clamp.
    /// Returns false when the page edge stopped the movement.</summary>
    private bool ApplyPanDelta(double dx, double dy)
    {
        if (LockMode == MoveLock.Locked) return false;
        if (LockMode == MoveLock.VerticalOnly) dx = 0;
        if (dx == 0 && dy == 0) return false;
        var next = ClampedOffset(new Point(ViewOffset.X + dx, ViewOffset.Y + dy));
        if (next == ViewOffset) return false;
        ViewOffset = next;
        SyncBaseTransform(); InvalidateVisual(); // visual NOW, every sample
        RequestPanNotify(); // listeners frame-coalesced; flushed on lift
        return true;
    }

    private void SetPanFromDrag(Point pos, bool horizontal = true)
    {
        double dx = horizontal ? pos.X - _downPos.X : 0;
        double dy = pos.Y - _downPos.Y;
        if (LockMode == MoveLock.Locked) return;
        if (LockMode == MoveLock.VerticalOnly) dx = 0;
        var next = ClampedOffset(new Point(_downOffset.X + dx, _downOffset.Y + dy));
        if (next == ViewOffset) return;
        ViewOffset = next;
        SyncBaseTransform(); InvalidateVisual(); // visual NOW, every sample
        RequestPanNotify(); // listeners frame-coalesced; flushed on lift
    }

    /// <summary>
    /// Slide-changer continuity landing, applied at bitmap-swap time
    /// for every sequential step (next/prev buttons, keys, wheel edge,
    /// swipe, slider step): next page flush at its top, previous page
    /// flush at its bottom, so scrolling continues exactly where the
    /// visible part ended — no gap, nothing skipped. A jump lands at
    /// the top (direction +1). Zoom and X are untouched; this is the
    /// user's own page-change action, never a refit.
    /// </summary>
    public void SetPageEntryOffset(int direction)
    {
        double y = ViewGeometry.ContinuationOffsetY(
            ActualHeight, PageSizePt.Height, ViewScale, direction);
        ViewOffset = ClampedOffset(new Point(ViewOffset.X, y));
        NotifyViewChanged();
    }

    // ----- Eyedropper: next tap samples the page bitmap, draws nothing -----

    /// <summary>Armed by the popover eyedropper button; the next
    /// mouse/stylus/finger tap on the page picks that pixel's colour
    /// (page bitmap only — ink strokes on top are not sampled).</summary>
    public bool EyedropperArmed { get; set; }

    // Last pick, for duplicate-flavour suppression: the same
    // finger's touch/stylus/mouse events arrive in board-dependent
    // order, and whichever picks first disarms — the others must
    // not then ink/drag at the pick spot (EyedropperLogic).
    private double _eyedropperPickedMs = double.NegativeInfinity;
    private Point _eyedropperPickedPos;

    private bool TryEyedropperPick(Point screenPos)
    {
        if (!EyedropperArmed) return false;
        EyedropperArmed = false;
        _eyedropperPickedMs = NowMs;
        _eyedropperPickedPos = screenPos;
        EyedropperPicked?.Invoke(SamplePageColor(screenPos));
        return true;
    }

    /// <summary>True when this finger press is another flavour of
    /// the tap that just picked (same spot, milliseconds later):
    /// swallow it instead of inking/dragging.</summary>
    private bool IsEyedropperDuplicate(Point screenPos) =>
        EyedropperLogic.IsDuplicatePick(
            NowMs, _eyedropperPickedMs,
            screenPos.X - _eyedropperPickedPos.X,
            screenPos.Y - _eyedropperPickedPos.Y);

    private string? SamplePageColor(Point screenPos)
    {
        if (PageImage == null || PageSizePt.Width <= 0 || PageSizePt.Height <= 0)
            return null;
        var page = ScreenToPage(screenPos);
        if (page.X < 0 || page.Y < 0 ||
            page.X >= PageSizePt.Width || page.Y >= PageSizePt.Height)
            return null; // tapped off the page: cancel, change nothing
        int px = Math.Clamp(
            (int)(page.X / PageSizePt.Width * PageImage.PixelWidth),
            0, PageImage.PixelWidth - 1);
        int py = Math.Clamp(
            (int)(page.Y / PageSizePt.Height * PageImage.PixelHeight),
            0, PageImage.PixelHeight - 1);
        try
        {
            BitmapSource source = PageImage;
            if (source.Format != PixelFormats.Bgra32 &&
                source.Format != PixelFormats.Pbgra32 &&
                source.Format != PixelFormats.Bgr32)
                source = new FormatConvertedBitmap(
                    source, PixelFormats.Bgra32, null, 0);
            var pixel = new byte[4];
            source.CopyPixels(new Int32Rect(px, py, 1, 1), pixel, 4, 0);
            return ColorMath.ToHex(pixel[2], pixel[1], pixel[0]); // BGRA
        }
        catch { return null; }
    }

    public Point ScreenToPage(Point screen) =>
        new((screen.X - ViewOffset.X) / ViewScale, (screen.Y - ViewOffset.Y) / ViewScale);

    private Point PageToScreen(double x, double y) =>
        new(ViewOffset.X + x * ViewScale, ViewOffset.Y + y * ViewScale);

    private static double ClampScale(double scale) => Math.Clamp(scale, MinScale, MaxScale);

    private void NotifyViewChanged()
    {
        CancelPanFrame(); // this notification carries latest state
        NoteInteraction(); // pan/zoom: Linear scaling until settled
        SyncBaseTransform();
        // Live-ink slices carry the old transform; rebuild them under
        // the new one (view changes mid-stroke are rare — pan/zoom
        // while writing — so this O(n) once is fine).
        if (_drag == DragMode.Draw && _liveStroke != null &&
            _liveInkVisual.Children.Count > 0)
        {
            ClearLiveInk();
            AppendLiveInk();
        }
        // View moved mid-shape-drag (wheel zoom): preview follows
        // in the next frame under the new transform.
        if (_drag == DragMode.Shape && _liveStroke != null)
            RequestShapePreview();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    // ----- Rendering -----

    protected override void OnRender(DrawingContext dc)
    {
        SyncBaseTransform();
        // Erase drags never dirty the base (mask preview only), so
        // this re-records page+ink only when ink/page really change.
        if (_baseDirty) DrawBaseLayer();
        else if (_pageDirty) DrawPageLayer();
        // Live shape preview is maintained by Begin/ShapeDragTo/
        // Finish + the frame hook, never mutated inside OnRender
        // (tree churn during render scheduled yet another pass).
        // Safety net only: a stale preview (drag ended through a
        // path that did not clear it) clears next frame.
        if (_liveShapeShown &&
            (_liveStroke == null || _drag == DragMode.Draw))
            RequestShapePreview();
        bool overlayNeeded = _selected.Count > 0 || _tableLine != null || _laser.Count > 0
            || _rulerVisible || _protractorVisible || _palmActive
            || ActiveGeoTool != GeoToolKind.None
            || _drag is DragMode.SelectRect or DragMode.SelectLasso
            or DragMode.Erase;
        if (overlayNeeded || _overlayDrawn)
        {
            using var odc = _overlayVisual.RenderOpen();
            if (overlayNeeded)
            {
                DrawSelection(odc);
                DrawOverlays(odc);
            }
            _overlayDrawn = overlayNeeded;
        }
    }

    private void DrawPageLayer()
    {
        _pageDirty = false;
        using var dc = _baseVisual.RenderOpen();
        if (PageSizePt.Width <= 0 || PageSizePt.Height <= 0) return;
        // Recorded in PAGE coordinates; _baseTransform applies the
        // view. Pan/zoom/selection of view never re-records ink.
        var pageRect = new Rect(0, 0, PageSizePt.Width, PageSizePt.Height);
        if (PageImage != null)
        {
            dc.DrawRoundedRectangle(PageShadowBrush, null,
                new Rect(2, 5, pageRect.Width, pageRect.Height), 2, 2);
            dc.DrawImage(PageImage, pageRect);
        }
        else
        {
            dc.DrawRectangle(PageEmptyBrush, PageEmptyPen, pageRect);
        }
    }

    private void DrawBaseLayer()
    {
        _baseDirty = false;
        if (PageSizePt.Width <= 0 || PageSizePt.Height <= 0)
        {
            _pageDirty = false;
            // Document closed: drop old ink visuals/bitmaps.
            _inkVisual.Children.Clear();
            _inkVisuals.Clear();
            _visualPixels.Clear();
            _inkBitmapPixels = 0;
            // Drop every visual/stroke reference the closed document
            // left in the erase/supersample bookkeeping: these maps
            // otherwise keep the old page's visuals and strokes alive
            // until the next rebuild.
            _inkVisual.OpacityMask = null;
            _eraseMaskedVisuals.Clear();
            _eraseDirtyVisuals.Clear();
            _eraseDirtyVisualSet.Clear();
            _visualMembers.Clear();
            _pendingSupersample.Clear();
            _supersampleTimer?.Stop();
            _eraseMaskShown = false;
            return;
        }
        DrawPageLayer();
        RebuildInkVisuals();
    }

    /// <summary>Device pixels per page point right now: view scale
    /// times monitor DPI scale. Supersampled ink rasterises at a
    /// multiple of this (InkSupersample).</summary>
    private double InkDisplayScale =>
        ViewScale * SupersampledInk.DpiScale(this);

    private DrawingVisual RecordStrokeVisual(Stroke stroke,
                                             bool supersample = true)
    {
        // Supersampled bitmap of the exact same geometry when the
        // tier and canvas budget allow; plain vector otherwise
        // (Tier 0 weak PC). Stroke data/export never change.
        // Tier pre-check: TryRender records the whole stroke just
        // to learn bounds, so on Tier 0 every stroke was outlined
        // twice per rebuild on exactly the weak PCs it protects.
        if (supersample &&
            GraphicsInfo.Profile.InkSupersampleFactor(
                GraphicsInfo.Tier) > 1 &&
            _inkBitmapPixels <
                GraphicsInfo.Profile.InkBitmapBudgetPixels)
        {
            var raster = SupersampledInk.TryRender(
                dc => ExportService.DrawStrokeWpf(dc, stroke, 1.0),
                InkDisplayScale, out long pixels,
                budgetPixels: GraphicsInfo.Profile.InkBitmapBudgetPixels - _inkBitmapPixels);
            if (raster != null && _inkBitmapPixels + pixels <=
                    GraphicsInfo.Profile.InkBitmapBudgetPixels)
            {
                _inkBitmapPixels += pixels;
                _visualPixels[raster] = pixels;
                _inkBitmapScale = InkDisplayScale;
                return raster;
            }
        }
        var visual = new DrawingVisual();
        using var dc = visual.RenderOpen();
        ExportService.DrawStrokeWpf(dc, stroke, 1.0);
        return visual;
    }

    /// <summary>Re-record ONLY the selected strokes' visuals in
    /// place (z-order kept). Select drags/style edits used to
    /// MarkInkDirty per move/tick, re-outlining + re-rasterising
    /// every stroke on the page to move/recolour one shape.
    /// Mid-drag vector is fine; drag end / style edit restores
    /// supersampled quality. Shared erase-piece visuals fall back
    /// to a full rebuild (replacing one would drop its siblings).</summary>
    private void RefreshSelectedVisuals(bool supersample) =>
        RefreshStrokeVisuals(_selected, supersample);

    private void RefreshStrokeVisuals(IEnumerable<Stroke> strokes,
                                      bool supersample)
    {
        // One replace per visual: several selected strokes can
        // share one visual (erase pieces), and a duplicate entry
        // must never replace the same slot twice.
        var done = new HashSet<DrawingVisual>();
        foreach (var stroke in strokes)
        {
            if (!_inkVisuals.TryGetValue(stroke, out var old))
            { MarkInkDirty(); continue; }
            if (!done.Add(old)) continue;
            if (_visualMembers.TryGetValue(old, out var members) &&
                members.Count > 1)
            { MarkInkDirty(); continue; }
            int index = _inkVisual.Children.IndexOf(old);
            if (index < 0) { MarkInkDirty(); continue; }
            if (_visualPixels.Remove(old, out long oldPixels))
                _inkBitmapPixels -= oldPixels;
            var visual = RecordStrokeVisual(stroke, supersample);
            if (ReferenceEquals(visual, old) ||
                VisualTreeHelper.GetParent(visual) != null)
            { MarkInkDirty(); continue; }
            // NEVER Children[index] = visual: the VisualCollection
            // indexer does not disconnect the old child first and
            // throws "Specified index is already in use" (v0.7.18
            // board crash on select-drag). Remove, then insert at
            // the same index so z-order is kept.
            _inkVisual.Children.RemoveAt(index);
            _inkVisual.Children.Insert(index, visual);
            _inkVisuals[stroke] = visual;
            if (_visualMembers.ContainsKey(old))
            {
                _visualMembers[visual] = _visualMembers[old];
                _visualMembers.Remove(old);
            }
        }
    }

    private void RebuildInkVisuals()
    {
        _pendingSupersample.Clear();
        _supersampleTimer?.Stop();
        _inkBitmapPixels = 0;
        _visualPixels.Clear();
        // Always stamp the scale, even if zero bitmaps survived
        // the budget: a stale scale made the settle timer rebuild
        // all ink after every interaction burst, forever.
        _inkBitmapScale = InkDisplayScale;
        _inkVisual.Children.Clear();
        _inkVisuals.Clear();
        _eraseMaskedVisuals.Clear();
        _visualMembers.Clear();
        _eraseDirtyVisuals.Clear();
        _eraseDirtyVisualSet.Clear();
        // Near-invisible full-page rect: ink group bounds are
        // exactly the page, so the erase-preview mask aligns.
        if (PageSizePt.Width > 0)
        {
            var boundsVisual = new DrawingVisual();
            using var bdc = boundsVisual.RenderOpen();
            bdc.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), null,
                new Rect(0, 0, PageSizePt.Width, PageSizePt.Height));
            _inkVisual.Children.Add(boundsVisual);
        }
        foreach (var stroke in Strokes)
        {
            // Vector first, supersample polish on idle: page
            // switch/undo used to rasterise every stroke
            // synchronously before the page could paint.
            var visual = RecordStrokeVisual(stroke,
                                            supersample: false);
            _inkVisuals[stroke] = visual;
            _inkVisual.Children.Add(visual);
            QueueSupersampleUpgrade(stroke);
        }
    }

    /// <summary>Queue a shape-preview paint for the next display
    /// frame. Any number of input samples between frames fold
    /// into one paint of the latest points (FrameCoalescer) —
    /// the same contract live pen ink uses, and why the pen
    /// stayed smooth on the weak PC while shapes did not.</summary>
    private void RequestShapePreview()
    {
        if (_shapePreviewFrames.Request())
            CompositionTarget.Rendering += OnShapePreviewFrame;
    }

    private void OnShapePreviewFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnShapePreviewFrame;
        if (_shapePreviewFrames.Consume())
        {
            _lastShapePaintMs = NowMs;
            DrawLiveLayer();
        }
    }

    /// <summary>Live shape preview: DIRECT synchronous vector
    /// overlay, painted on every drag sample on every profile
    /// (weak included — no throttle, no frame coalescer, no
    /// profile gate). Screen-space geometry on a topmost visual,
    /// so neither the page transform, bitmap scaling, supersample
    /// budget nor render tier can hide it. Intelligent shapes
    /// show the live freehand path AND the currently recognised
    /// snapped shape (dashed) as it grows; recognition refreshes
    /// on a cadence (ShapePreviewLogic), the path never waits.
    /// Called on drag begin, every ShapeDragTo sample, view
    /// change, and finish/cancel to clear.</summary>
    private void DrawLiveLayer()
    {
        if (_liveStroke == null || PageSizePt.Width <= 0 ||
            _drag == DragMode.Draw)
        {
            if (_liveShapeShown)
            {
                using (_shapePreviewVisual.RenderOpen()) { }
                using (_liveShapeVisual.RenderOpen()) { }
                _liveShapeShown = false;
                _recognizedPreview = null;
                _lastRecognizeCount = 0;
                _shapeStylusId = null;
                InvalidateVisual();
            }
            return;
        }
        var stroke = _liveStroke;
        if (stroke.Points.Count == 0) return;
        var brush = LiveBrush(1.0);
        double penWidth = Math.Max(1.0, stroke.Width * ViewScale);
        var pen = new Pen(brush, penWidth)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        Point Map(InkPoint pt) => PageToScreen(pt.X, pt.Y);
        using (var dc = _shapePreviewVisual.RenderOpen())
        {
            bool freePath = IntelligentShapes ||
                stroke.Kind is ShapeKind.Freehand
                    or ShapeKind.Polyline or ShapeKind.Curve;
            if (freePath)
            {
                if (stroke.Points.Count == 1)
                {
                    double r = Math.Max(1.5, penWidth / 2);
                    dc.DrawEllipse(brush, null,
                        Map(stroke.Points[0]), r, r);
                }
                else
                {
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(Map(stroke.Points[0]),
                                        false, false);
                        for (int i = 1; i < stroke.Points.Count; i++)
                            ctx.LineTo(Map(stroke.Points[i]),
                                       true, false);
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, pen, geo);
                }
                if (IntelligentShapes)
                {
                    double now = NowMs;
                    if (ShapePreviewLogic.ShouldRecognize(
                            now, _lastRecognizeMs,
                            stroke.Points.Count, _lastRecognizeCount))
                    {
                        _lastRecognizeMs = now;
                        _lastRecognizeCount = stroke.Points.Count;
                        _recognizedPreview =
                            ShapeRecognition.Recognize(stroke.Points);
                        DiagnosticsLog.ShapeRecognized();
                    }
                    if (_recognizedPreview is { } rec)
                    {
                        var ghost = new Stroke
                        {
                            Kind = rec.Kind,
                            Color = stroke.Color,
                            Width = stroke.Width,
                            Points = { rec.A, rec.B },
                        };
                        var ghostPen = new Pen(brush, penWidth + 1.5)
                        {
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round,
                            LineJoin = PenLineJoin.Round,
                            DashStyle = new DashStyle(
                                new DoubleCollection { 4, 3 }, 0),
                        };
                        ghostPen.Freeze();
                        DrawShapeScreen(dc, ghost, ghostPen);
                    }
                }
            }
            else DrawShapeScreen(dc, stroke, pen);
        }
        _liveShapeShown = true;
        _lastShapePaintMs = NowMs;
        _diagShapePaints++;
        DiagnosticsLog.ShapePainted();
        // Force presentation of the new bounds this frame; the
        // weak PC must not sit on a queued preview until lift.
        InvalidateVisual();
    }

    /// <summary>One shape's outline in screen coordinates
    /// (ellipse/circle as ellipse, everything else as its
    /// defining segments: rectangle, triangle, table grid...).</summary>
    private void DrawShapeScreen(
        DrawingContext dc, Stroke stroke, Pen pen)
    {
        if (stroke.Kind is ShapeKind.Ellipse or ShapeKind.Circle)
        {
            var (cx, cy, rx, ry) = ShapeGeometry.EllipseParams(stroke);
            if (rx > 0 && ry > 0)
                dc.DrawEllipse(null, pen, PageToScreen(cx, cy),
                               rx * ViewScale, ry * ViewScale);
            else if (stroke.Points.Count > 0)
            {
                double r = Math.Max(1.5, pen.Thickness / 2);
                dc.DrawEllipse(pen.Brush, null,
                    PageToScreen(stroke.Points[0].X,
                                 stroke.Points[0].Y), r, r);
            }
            return;
        }
        var segs = ShapeGeometry.Segments(stroke);
        if (segs.Count == 0 && stroke.Points.Count > 0)
        {
            double r = Math.Max(1.5, pen.Thickness / 2);
            dc.DrawEllipse(pen.Brush, null,
                PageToScreen(stroke.Points[0].X,
                             stroke.Points[0].Y), r, r);
            return;
        }
        foreach (var seg in segs)
            dc.DrawLine(pen, PageToScreen(seg.X1, seg.Y1),
                        PageToScreen(seg.X2, seg.Y2));
    }

    /// <summary>Page-to-screen transform for live ink visuals.</summary>
    private TransformGroup ViewTransform() => new()
    {
        Children =
        {
            new ScaleTransform(ViewScale, ViewScale),
            new TranslateTransform(ViewOffset.X, ViewOffset.Y),
        },
    };

    private static DrawingVisual VectorVisual(Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using var dc = visual.RenderOpen();
        draw(dc);
        return visual;
    }

    // ----- Incremental live ink (fast writing) -----
    //
    // Lag audit (v0.4.0): the old path re-smoothed and re-outlined the
    // ENTIRE live stroke on every sample (O(n^2) over a stroke) and
    // re-smoothed every committed stroke on every base repaint. Now:
    // coalesced stylus packets are all consumed, each new sample
    // appends exactly one ribbon slice visual (O(1)), committed ink
    // uses a smoothed-points cache, and the base layer only repaints
    // when ink/page/view actually change.

    private Brush LiveBrush(double opacity)
    {
        var (a, r, g, b) = ExportService.ParseColor(
            _liveStroke?.Color ?? CurrentColor);
        // Pen ink 100% opaque (colour alpha ignored too); only
        // highlighter ink keeps its translucency.
        int alpha = _liveStroke is { IsHighlighterInk: false }
            ? 255
            : Math.Clamp(
                (int)Math.Round(a * Math.Clamp(opacity, 0.02, 1)), 0, 255);
        int key = (alpha << 24) | (r << 16) | (g << 8) | b;
        if (_liveBrushCache.TryGetValue(key, out var cached)) return cached;
        var brush = new SolidColorBrush(
            Color.FromArgb((byte)alpha, r, g, b));
        brush.Freeze();
        if (_liveBrushCache.Count > 96) _liveBrushCache.Clear();
        _liveBrushCache[key] = brush;
        return brush;
    }

    private double LiveHalfWidth(InkPoint pt, double arcFromStart,
                                 double distFromEnd = double.MaxValue)
    {
        var stroke = _liveStroke!;
        // Same function committed ink uses (InkGeometry.HalfWidthAt).
        // Emitted prefix passes distFromEnd=+inf: it is emitted only
        // once it is a full taper-length behind the tip, so its
        // final end-taper factor is already 1 / start-taper only.
        return InkGeometry.HalfWidthAt(stroke.Width, pt.P,
            stroke.Profile, arcFromStart, distFromEnd,
            stroke.PressureSensitive);
    }

    private double LiveDotRadius(InkPoint pt)
    {
        var stroke = _liveStroke!;
        return stroke.PressureSensitive
            ? InkGeometry.HalfWidth(stroke.Width, pt.P, stroke.Profile)
            : Math.Max(0.5, stroke.Width / 2);
    }

    private double LiveOpacity() => _liveStroke!.EffectiveOpacity;

    /// <summary>Starts the incremental renderer for _liveStroke.</summary>
    private void BeginLiveInk()
    {
        ClearLiveInk();
        AppendLiveInk();
    }

    /// <summary>True while ink/shape/erase drag is in progress
    /// (cursor must be invisible then: only the ink).</summary>
    public bool IsInkActive => _drag is DragMode.Draw or DragMode.Shape
        or DragMode.Erase;

    private void ClearLiveInk()
    {
        if (_liveFrameHooked)
        {
            CompositionTarget.Rendering -= OnLiveFrame;
            _liveFrameHooked = false;
        }
        _liveTipTimer?.Stop();
        _liveSuppressPrediction = false;
        _livePrevCenter = null;
        _predictedVisual.Children.Clear();
        using (_predictedVisual.RenderOpen()) { }
        _liveInkVisual.Children.Clear();
        _liveStarted = false;
        _liveCurveIndex = 1;
        _liveTipCenter = null;
        _liveArcLength = 0;
        _livePrevHalf = 0;
        _livePending.Clear();
        _liveFinalSamples.Clear();
    }

    /// <summary>
    /// Appends final-quality curve segments for samples not yet
    /// rendered. Root cause of the old "pixels while writing, smooth
    /// after lift": live ink was straight ribbon quads between raw
    /// samples — mouse samples are sparse, so fast strokes were
    /// polygons with a staircase edge, while the committed stroke
    /// got midpoint-quadratic smoothing. Now each segment is the
    /// SAME midpoint-quadratic curve the committed stroke uses
    /// (InkSmoothing.SegmentSamples, ~1 pt subdivision, sharp
    /// corners preserved), drawn as ONE filled ribbon polygon per
    /// segment so it anti-aliases as a single vector shape in page
    /// coordinates at any zoom. Segments emit one sample behind the
    /// hand; DrawLiveTip covers the remaining tip + prediction as
    /// a smooth curve, redrawn in place. Still O(new samples).
    /// </summary>
    /// <summary>Frame-coalesced live render: samples are captured
    /// on every event, but chunk+tip bitmaps render at most once
    /// per display frame (pen priority: no wasted bitmaps between
    /// frames, ink still appears in the very next frame).</summary>
    private void AppendLiveInk()
    {
        NoteInteraction();
        if (!_liveStarted) { AppendLiveInkNow(); return; }
        _liveSuppressPrediction = false;
        if (_liveFrameHooked) return;
        _liveFrameHooked = true;
        CompositionTarget.Rendering += OnLiveFrame;
    }

    private void OnLiveFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnLiveFrame;
        _liveFrameHooked = false;
        AppendLiveInkNow();
        ArmLiveTipRetract();
    }

    /// <summary>Synchronous flush (lift / view change): every
    /// captured sample is rendered before commit maths runs.</summary>
    private void FlushLiveInk()
    {
        if (_liveFrameHooked)
        {
            CompositionTarget.Rendering -= OnLiveFrame;
            _liveFrameHooked = false;
        }
        if (_liveStroke != null && _drag == DragMode.Draw)
            AppendLiveInkNow();
    }

    private void ArmLiveTipRetract()
    {
        _liveTipTimer ??= new DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(28) };
        _liveTipTimer.Stop();
        _liveTipTimer.Tick -= LiveTipRetractTick;
        _liveTipTimer.Tick += LiveTipRetractTick;
        _liveTipTimer.Start();
    }

    private void LiveTipRetractTick(object? sender, EventArgs e)
    {
        _liveTipTimer?.Stop();
        if (_drag != DragMode.Draw || _liveStroke == null) return;
        // Hand stopped: predicted tip must not hang off-path.
        _liveSuppressPrediction = true;
        DrawLiveTip();
    }

    private void AppendLiveInkNow()
    {
        NoteInteraction(); // writing: Linear scaling until settled
        var stroke = _liveStroke;
        if (stroke == null || stroke.Points.Count == 0) return;
        var pts = stroke.Points;

        if (!_liveStarted)
        {
            // Instant ink from the first contact point: DrawLiveTip
            // paints the dot at final dot size immediately, no
            // initial-point filtering or waiting for a second sample.
            var first = pts[0];
            _livePrevHalf = LiveHalfWidth(first, 0, 0);
            _livePrevLeft = (first.X, first.Y - _livePrevHalf);
            _livePrevRight = (first.X, first.Y + _livePrevHalf);
            _liveTipCenter = first.Clone();
            _liveStarted = true;
        }

        while (_liveCurveIndex <= pts.Count - 2)
        {
            int c = _liveCurveIndex++;
            // Ink core: same curve into the reusable buffer, then
            // materialise only the stored points (pending + final
            // share the same instances, as before).
            _liveSampleBuffer.Reset();
            InkCore.WriteSegmentSamples(
                pts[c - 1], pts[c], pts[c + 1], isFirst: c == 1,
                _liveSampleBuffer);
            for (int i = 0; i < _liveSampleBuffer.Count; i++)
            {
                var sample = _liveSampleBuffer[i].ToPoint();
                _livePending.Add(sample);
                _liveFinalSamples.Add(sample);
            }
        }
        EmitPendingPrefix();

        // Bake hundreds of segment visuals into one so a very long
        // stroke does not grow the visual tree without bound.
        if (_liveInkVisual.Children.Count > 160) BakeLiveInk();
        DrawLiveTip();
    }

    /// <summary>Emits pending samples that are a full taper-length
    /// behind the current tip: their final width is already known
    /// exactly, so emitted ink never changes on lift. The rest
    /// stays in the redrawn tip with its live end taper.</summary>
    private void EmitPendingPrefix()
    {
        var stroke = _liveStroke;
        if (stroke == null || _livePending.Count == 0 ||
            _liveTipCenter == null) return;
        double taper = stroke.PressureSensitive
            ? InkGeometry.TaperLength(stroke.Width, stroke.Profile)
            : 0;
        if (_liveArcScratch.Length < _livePending.Count)
            Array.Resize(ref _liveArcScratch,
                Math.Max(_livePending.Count, _liveArcScratch.Length * 2));
        var cum = _liveArcScratch;
        double arc = 0;
        var prev = _liveTipCenter;
        for (int i = 0; i < _livePending.Count; i++)
        {
            var cur = _livePending[i];
            arc += Math.Sqrt((cur.X - prev.X) * (cur.X - prev.X)
                           + (cur.Y - prev.Y) * (cur.Y - prev.Y));
            cum[i] = arc;
            prev = cur;
        }
        double holdback = Math.Max(taper, 10.0);
        int emit = 0;
        while (emit < _livePending.Count && cum[emit] <= arc - holdback) emit++;
        // Batch chunks: tip paints the holdback identically, so
        // emitting tiny slices only adds joints/seams/bitmaps.
        if (emit == 0 || (cum[emit - 1] < 12.0 && _livePending.Count < 240))
            return;
        var prefix = _livePending.Take(emit).ToList();
        var lookahead = emit < _livePending.Count
            ? _livePending[emit] : null;
        _livePending.RemoveRange(0, emit);
        EmitLiveRibbon(prefix, lookahead);
    }

    /// <summary>Draws curve samples as one ribbon polygon visual,
    /// continuing exactly from the previous segment's edge. One
    /// opaque fill for every pen type, exactly like committed ink,
    /// so neither shape nor colour changes on lift.</summary>
    private void EmitLiveRibbon(List<InkPoint> samples,
                                InkPoint? lookahead = null)
    {
        if (samples.Count == 0 || _liveTipCenter == null) return;
        bool atStrokeStart = _liveArcLength <= 0;
        var startCenter = _liveTipCenter;
        var centers = new List<InkPoint> { _liveTipCenter };
        centers.AddRange(samples);
        // One overlap quad past the joint + central normal at the
        // boundary: duplicate opaque geometry covers bitmap seams.
        if (lookahead != null) centers.Add(lookahead);
        var lefts = new List<(double X, double Y)> { _livePrevLeft };
        var rights = new List<(double X, double Y)> { _livePrevRight };
        double opacitySum = 0;
        // Exact HalfWidthAt, NO chunk smoothing (v0.7.15): the
        // v0.7.7 kernel smoothed each emitted chunk here but
        // the whole stroke in committed Sections, so live and
        // committed widths differed and overlapped as a fringe
        // beside the stroke. Same function, same normal as
        // Sections = live shape is committed shape.
        var halves = new List<double> { _livePrevHalf };
        double arc = _liveArcLength;
        double arcAtEnd = arc;
        for (int i = 1; i < centers.Count; i++)
        {
            var prev = centers[i - 1];
            var cur = centers[i];
            double dx = cur.X - prev.X, dy = cur.Y - prev.Y;
            arc += Math.Sqrt(dx * dx + dy * dy);
            halves.Add(LiveHalfWidth(cur, arc));
            if (i == samples.Count) arcAtEnd = arc;
            if (i <= samples.Count) opacitySum += LiveOpacity();
        }
        for (int i = 1; i < centers.Count; i++)
        {
            var cur = centers[i];
            // Central-difference normal, exactly as Sections.
            var behind = centers[Math.Max(0, i - 1)];
            var ahead = centers[Math.Min(centers.Count - 1, i + 1)];
            double ddx = ahead.X - behind.X, ddy = ahead.Y - behind.Y;
            double dlen = Math.Sqrt(ddx * ddx + ddy * ddy);
            if (dlen < 1e-6) { ddx = 1; ddy = 0; dlen = 1; }
            double half = halves[i];
            double nx = -ddy / dlen, ny = ddx / dlen;
            lefts.Add((cur.X + nx * half, cur.Y + ny * half));
            rights.Add((cur.X - nx * half, cur.Y - ny * half));
        }
        var brush = LiveBrush(opacitySum / Math.Max(1, samples.Count));
        // NO joint disc (v0.7.15): a disc of radius=half-width at
        // every segment joint protrudes past the ribbon on bends
        // and its AA edge read as a different-colour fringe
        // hugging the stroke. Adjacent segments share the exact
        // edge points, so the ribbon is continuous without it.
        double startHalf = halves[0];
        AddLiveVisual(dc => DrawRibbonPolygon(dc, brush, lefts, rights,
            startCap: atStrokeStart
                ? (startCenter.X, startCenter.Y, startHalf) : null));
        int endIdx = samples.Count; // centres[0] + samples
        _liveArcLength = arcAtEnd;
        _livePrevHalf = halves[endIdx];
        _livePrevLeft = lefts[endIdx];
        _livePrevRight = rights[endIdx];
        _livePrevCenter = centers[endIdx - 1].Clone();
        _liveTipCenter = centers[endIdx].Clone();
    }

    private static void DrawRibbonPolygon(
        DrawingContext dc, Brush brush,
        List<(double X, double Y)> lefts,
        List<(double X, double Y)> rights,
        (double X, double Y, double R)? startCap = null,
        (double X, double Y, double R)? endCap = null)
    {
        // Open butt-ended ribbon with simplified edge chains =
        // committed edge quality live. Closed midpoint-wrap
        // pinched every chunk joint to zero width (scatter).
        if (lefts.Count < 2 || rights.Count < 2) return;
        dc.DrawGeometry(brush, null,
            ExportService.SmoothOpenRibbonGeometry(lefts, rights));
        if (startCap is { } sc && sc.R > 0)
            dc.DrawEllipse(brush, null, new Point(sc.X, sc.Y), sc.R, sc.R);
        if (endCap is { } ec && ec.R > 0)
            dc.DrawEllipse(brush, null, new Point(ec.X, ec.Y), ec.R, ec.R);
    }

    /// <summary>
    /// Live tip (never stored): from the last emitted curve point
    /// through the remaining raw samples to the velocity-predicted
    /// point, as a smooth Catmull-Rom ribbon redrawn in place each
    /// sample. The visible tip is final-quality curve, tracks the
    /// hand between OS packets, and is replaced by real segments
    /// as samples arrive; cleared on lift.
    /// </summary>
    private void DrawLiveTip()
    {
        _predictedVisual.Children.Clear();
        using (_predictedVisual.RenderOpen()) { }
        var stroke = _liveStroke;
        if (stroke == null || _drag != DragMode.Draw ||
            _liveTipCenter == null)
            return;
        var pts = stroke.Points;
        // Single contact, no move yet: instant dot at final size.
        if (pts.Count == 1 && _livePending.Count == 0)
        {
            double r = LiveDotRadius(pts[0]);
            var brush = LiveBrush(LiveOpacity());
            var centre = new Point(pts[0].X, pts[0].Y);
            ShowTipVisual(dc => dc.DrawEllipse(brush, null, centre, r, r));
            return;
        }
        int remStart = Math.Min(pts.Count, Math.Max(1, _liveCurveIndex));
        var remaining = pts.GetRange(remStart, pts.Count - remStart);
        var predicted = _liveSuppressPrediction
            ? null : InkSmoothing.PredictPoint(pts);
        var tipStart = _livePending.Count > 0
            ? _livePending[^1] : _liveTipCenter;
        _liveSampleBuffer.Reset();
        InkCore.WriteLiveTipSamples(
            tipStart, remaining, predicted, _liveSampleBuffer);
        var centers = new List<InkPoint>(
            _livePending.Count + _liveSampleBuffer.Count + 2);
        if (_livePrevCenter != null) centers.Add(_livePrevCenter);
        centers.Add(_liveTipCenter);
        centers.AddRange(_livePending);
        for (int i = 0; i < _liveSampleBuffer.Count; i++)
            centers.Add(_liveSampleBuffer[i].ToPoint());
        if (centers.Count < 2) return;
        double windowArc = 0;
        int realCount = centers.Count - (predicted != null ? 1 : 0);
        for (int i = 1; i < realCount; i++)
        {
            double ddx = centers[i].X - centers[i - 1].X;
            double ddy = centers[i].Y - centers[i - 1].Y;
            windowArc += Math.Sqrt(ddx * ddx + ddy * ddy);
        }
        double prevDist = 0;
        if (_livePrevCenter != null)
        {
            prevDist = Math.Sqrt(
                Math.Pow(centers[1].X - centers[0].X, 2) +
                Math.Pow(centers[1].Y - centers[0].Y, 2));
            windowArc -= prevDist;
        }
        // Same Sections/HalfWidthAt as committed ink, with the
        // current total length: end taper already final, so lift
        // changes nothing but removing the predicted extension.
        var sections = InkGeometry.Sections(centers, stroke.Width,
            stroke.Profile, Math.Max(0, _liveArcLength - prevDist),
            _liveArcLength + windowArc, stroke.PressureSensitive);
        var lefts = sections.Select(s => s.Left).ToList();
        var rights = sections.Select(s => s.Right).ToList();
        // Exact joint with emitted ink (v0.7.15): Sections taper
        // narrows the tip start when the window is shorter than
        // the taper, stepping in from the emitted edge and
        // leaving a fringe notch. Pin the first edge to the
        // emitted segment's last edge points.
        int joint = _livePrevCenter != null ? 1 : 0;
        if (lefts.Count > joint)
        {
            lefts[joint] = _livePrevLeft;
            rights[joint] = _livePrevRight;
        }
        var tipBrush = LiveBrush(LiveOpacity());
        var end = centers[^1];
        double endHalf = sections.Count > 0
            ? sections[^1].HalfWidth : _livePrevHalf;
        bool atStart = _liveArcLength <= 0 && _livePrevCenter == null;
        ShowTipVisual(dc => DrawRibbonPolygon(dc, tipBrush, lefts, rights,
            startCap: atStart
                ? (centers[0].X, centers[0].Y, _livePrevHalf) : null,
            endCap: (end.X, end.Y, endHalf)));
    }

    /// <summary>Live tip + emitted slices: DIRECT VECTOR ink
    /// (perf trial, Note 3 RawTouchEngine idea in own code).
    /// v0.7.16 supersampled every live frame into a fresh
    /// RenderTargetBitmap: a synchronous raster + GPU upload on
    /// the UI thread per frame, felt as touch lag on the board
    /// iGPU. The ribbon geometry is identical fill-only smooth
    /// curve either way; WPF GPU anti-aliases it with zero
    /// per-frame allocation. Committed ink still receives the
    /// full supersampled polish, deferred to idle (below), so
    /// resting ink quality is unchanged.</summary>
    private void ShowTipVisual(Action<DrawingContext> draw)
    {
        var visual = VectorVisual(draw);
        visual.Transform = ViewTransform();
        _predictedVisual.Children.Add(visual);
    }

    private void AddLiveVisual(Action<DrawingContext> draw)
    {
        var visual = VectorVisual(draw);
        visual.Transform = ViewTransform();
        _liveInkVisual.Children.Add(visual);
    }

    private void BakeLiveInk()
    {
        var baked = new DrawingVisual();
        using (var dc = baked.RenderOpen())
        {
            foreach (DrawingVisual child in _liveInkVisual.Children)
            {
                if (child.Transform != null)
                    dc.PushTransform(child.Transform);
                dc.DrawDrawing(child.Drawing);
                if (child.Transform != null) dc.Pop();
            }
        }
        _liveInkVisual.Children.Clear();
        _liveInkVisual.Children.Add(baked);
    }

    /// <summary>Discards the in-progress finger stroke (a second
    /// contact landed / stylus took over): the hand is about to rub,
    /// so the partial ink must not commit.</summary>
    private void CancelTouchInk()
    {
        if (!_touchWriting) return;
        _inkFeedOwner = null;
        _touchWriting = false;
        _touchWritingId = null;
        if (_pointerOwner.Owner == PointerOwner.Touch)
            _pointerOwner.Release();
        if (_drag == DragMode.Draw)
        {
            _liveStroke = null;
            ClearLiveInk();
        }
        else if (_drag == DragMode.Erase)
            CommitEraseSession();
        if (_drag is DragMode.Draw or DragMode.Erase)
            _drag = DragMode.None;
        InvalidateVisual();
    }

    // ----- Velocity dynamics -----

    private void BeginInkTracking(Point screenPos,
                                  string flavour = "touch")
    {
        _lastInkPagePos = ScreenToPage(screenPos);
        _lastInkAt = DateTime.UtcNow;
        _inkSpeedEma = 0;
        _inkFeedOwner = flavour;
        _inkFeedLastUtc = _lastInkAt;
    }

    /// <summary>Single-owner ink feed: only the flavour that
    /// started the stroke feeds it. Duplicate flavours of the
    /// same fingertip (raw/touch/promoted stylus/mouse) are
    /// dropped before any pressure/time update; another flavour
    /// takes over only after the owner falls silent, so a
    /// suppressed owner never leaves a gap in the path.</summary>
    private bool ClaimInkFeed(string flavour)
    {
        var now = DateTime.UtcNow;
        if (_inkFeedOwner == null || _inkFeedOwner == flavour
            || (now - _inkFeedLastUtc).TotalMilliseconds
               >= InkFeedSilenceMs)
        {
            _inkFeedOwner = flavour;
            _inkFeedLastUtc = now;
            return true;
        }
        return false;
    }

    private void ReleaseInkFeed(string flavour)
    {
        if (_inkFeedOwner == flavour) _inkFeedOwner = null;
    }

    /// <summary>Pressure with brush velocity thinning baked in
    /// (standard pens keep reported pressure at any speed).
    /// <paramref name="sampleMs"/> is the time this sample
    /// represents (event interval / coalesced packet count);
    /// speed is EMA-smoothed so one short interval cannot spike
    /// it. Callers dedupe BEFORE calling: this updates the last
    /// accepted target position.</summary>
    private double DynamicPressure(InkPoint pagePoint, double rawPressure,
                                   double sampleMs)
    {
        double dist = Math.Sqrt(
            Math.Pow(pagePoint.X - _lastInkPagePos.X, 2) +
            Math.Pow(pagePoint.Y - _lastInkPagePos.Y, 2));
        _lastInkPagePos = new Point(pagePoint.X, pagePoint.Y);
        if (_liveStroke == null || !_liveStroke.PressureSensitive)
            return rawPressure;
        double instant = dist / Math.Max(1.0, sampleMs);
        _inkSpeedEma = InkDynamics.SmoothSpeed(
            _inkSpeedEma, instant, sampleMs);
        return InkDynamics.EffectivePressure(
            rawPressure, _inkSpeedEma, _liveStroke.Profile);
    }

    /// <summary>Selection bounds in stage DIP (for the floating
    /// Duplicate/Delete/Done icons at the shape's right corner).</summary>
    public Rect? SelectionScreenBounds()
    {
        if (SelectionBoundsPage() is not { } b) return null;
        var p0 = PageToScreen(b.MinX, b.MinY);
        var p1 = PageToScreen(b.MaxX, b.MaxY);
        return new Rect(p0.X - 6, p0.Y - 6,
                        Math.Max(4, p1.X - p0.X + 12),
                        Math.Max(4, p1.Y - p0.Y + 12));
    }

    private (double MinX, double MinY, double MaxX, double MaxY)? SelectionBoundsPage()
    {
        if (_selected.Count == 0) return null;
        if (_selBoundsCacheValid) return _selBoundsCache;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var s in _selected)
        {
            var b = ShapeGeometry.Bounds(s);
            minX = Math.Min(minX, b.MinX); minY = Math.Min(minY, b.MinY);
            maxX = Math.Max(maxX, b.MaxX); maxY = Math.Max(maxY, b.MaxY);
        }
        _selBoundsCache = (minX, minY, maxX, maxY);
        _selBoundsCacheValid = true;
        _selBoundsMoveDx = _moveTotalDx;
        _selBoundsMoveDy = _moveTotalDy;
        return _selBoundsCache;
    }

    private void DrawSelection(DrawingContext dc)
    {
        var accent = new SolidColorBrush(Color.FromRgb(79, 70, 229));
        if (_drag == DragMode.SelectLasso && _lassoPoints.Count >= 2)
        {
            // Freeform lasso loop: dashed outline + soft fill, closing
            // back to the start so the circled area is obvious.
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(PageToScreen(_lassoPoints[0].X, _lassoPoints[0].Y),
                                true, true);
                ctx.PolyLineTo(_lassoPoints.Skip(1)
                    .Select(p => PageToScreen(p.X, p.Y)).ToList(), true, false);
            }
            geo.Freeze();
            var pen = new Pen(accent, 1.6) { DashStyle = DashStyles.Dash };
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(36, 79, 70, 229)),
                            pen, geo);
        }
        if (_drag == DragMode.SelectRect)
        {
            var p0 = PageToScreen(Math.Min(_selectRectStart.X, _selectRectCurrent.X),
                                  Math.Min(_selectRectStart.Y, _selectRectCurrent.Y));
            var p1 = PageToScreen(Math.Max(_selectRectStart.X, _selectRectCurrent.X),
                                  Math.Max(_selectRectStart.Y, _selectRectCurrent.Y));
            var pen = new Pen(accent, 1.4) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(36, 79, 70, 229)), pen,
                             new Rect(p0, p1));
        }

        if (_tableLine is { } line && Strokes.Contains(line.Stroke))
        {
            // Only the clicked line is selected: accent overlay on
            // that line alone, grip dots at ends + middle.
            var seg = ShapeGeometry.TableLineSegment(
                line.Stroke, line.IsRow, line.Index);
            var a = PageToScreen(seg.X1, seg.Y1);
            var bpt = PageToScreen(seg.X2, seg.Y2);
            dc.DrawLine(new Pen(accent, 4) { StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round }, a, bpt);
            foreach (var grip in new[] { a, bpt,
                         new Point((a.X + bpt.X) / 2, (a.Y + bpt.Y) / 2) })
                dc.DrawEllipse(Brushes.White, new Pen(accent, 1.8),
                               grip, 6, 6);
        }

        if (SelectionBoundsPage() is { } b)
        {
            var p0 = PageToScreen(b.MinX, b.MinY);
            var p1 = PageToScreen(b.MaxX, b.MaxY);
            var rect = new Rect(p0.X - 6, p0.Y - 6, Math.Max(4, p1.X - p0.X + 12), Math.Max(4, p1.Y - p0.Y + 12));
            var pen = new Pen(accent, 1.6) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, pen, rect);
            // Corner resize handles (all four) + rotate handle above
            // the top centre, Note-style shape editing.
            foreach (var corner in new[] { rect.TopLeft, rect.TopRight,
                                           rect.BottomLeft, rect.BottomRight })
                dc.DrawRectangle(Brushes.White, new Pen(accent, 1.6),
                    new Rect(corner.X - 8, corner.Y - 8, 16, 16));
            var rot = new Point((rect.Left + rect.Right) / 2, rect.Top - 30);
            dc.DrawLine(new Pen(accent, 1.4), new Point(rot.X, rect.Top), rot);
            dc.DrawEllipse(Brushes.White, new Pen(accent, 1.6), rot, 10, 10);
            dc.DrawEllipse(accent, null, rot, 3, 3);
        }
    }

    private void DrawOverlays(DrawingContext dc)
    {
        DrawPalmFeedback(dc);
        DrawGeometryOverlays(dc);
        if (_protractorVisible) DrawProtractor(dc);
        if (_rulerVisible) DrawRuler(dc);
        DrawLaser(dc);
    }

    /// <summary>Esc handling: dismisses geometry overlays first.
    /// Returns true when something was dismissed.</summary>
    public bool DismissOverlays()
    {
        // Compass cancel also restores the previous tool (one-shot).
        bool any = CancelCompass() || DismissGeometryOverlays();
        if (_rulerVisible) { _rulerVisible = false; any = true; }
        if (_protractorVisible) { _protractorVisible = false; any = true; }
        if (any) InvalidateVisual();
        return any;
    }

    private void DrawRuler(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(_rulerCenter.X, _rulerCenter.Y));
        dc.PushTransform(new RotateTransform(_rulerAngleDeg));

        // Roller scale like the photo: white/cream plastic, INCH scale
        // along the top edge, CM scale along the bottom, soft shadow,
        // bevel highlight and a red centre line.
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(75, 0, 0, 0)), null,
            new Rect(-RulerLength / 2 + 3, -RulerWidth / 2 + 6, RulerLength, RulerWidth), 6, 6);
        var body = new LinearGradientBrush(
            Color.FromArgb(242, 255, 255, 255), Color.FromArgb(232, 226, 232, 240), 90);
        body.Freeze();
        var edge = new Pen(new SolidColorBrush(Color.FromArgb(240, 100, 116, 139)), 1.5);
        edge.Freeze();
        dc.DrawRoundedRectangle(body, edge,
            new Rect(-RulerLength / 2, -RulerWidth / 2, RulerLength, RulerWidth), 6, 6);
        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), 1.8),
            new Point(-RulerLength / 2 + 6, -RulerWidth / 2 + 2.5),
            new Point(RulerLength / 2 - 6, -RulerWidth / 2 + 2.5));
        // Red centre line (roller scales carry one for parallel work).
        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(200, 220, 38, 38)), 1.4),
            new Point(-RulerLength / 2 + 8, 0), new Point(RulerLength / 2 - 8, 0));

        var tickPen = new Pen(new SolidColorBrush(Color.FromArgb(235, 30, 41, 59)), 1);
        tickPen.Freeze();
        var textBrush = new SolidColorBrush(Color.FromArgb(235, 30, 41, 59));
        textBrush.Freeze();
        // Inch ticks along the top edge (96 DIP per inch, 1/8 steps).
        for (double inch = 0; inch * 96 <= RulerLength - 16; inch += 0.125)
        {
            double x = -RulerLength / 2 + 8 + inch * 96;
            bool whole = Math.Abs(inch - Math.Round(inch)) < 0.01;
            bool half = Math.Abs(inch * 2 - Math.Round(inch * 2)) < 0.01;
            dc.DrawLine(tickPen, new Point(x, -RulerWidth / 2),
                        new Point(x, -RulerWidth / 2 + (whole ? 14 : half ? 10 : 6.5)));
            if (whole && inch > 0)
                DrawSmallText(dc, ((int)inch).ToString(), new Point(x - 4, -RulerWidth / 2 + 15), textBrush, 9.5);
        }
        // Centimetre/mm ticks along the bottom edge (37.795 DIP per cm).
        for (double cm = 0; cm * 37.795 <= RulerLength - 16; cm += 0.5)
        {
            double x = -RulerLength / 2 + 8 + cm * 37.795;
            bool whole = Math.Abs(cm - Math.Round(cm)) < 0.01;
            dc.DrawLine(tickPen, new Point(x, RulerWidth / 2),
                        new Point(x, RulerWidth / 2 - (whole ? 14 : 8)));
            if (whole && cm > 0)
                DrawSmallText(dc, ((int)cm).ToString(), new Point(x - 4, RulerWidth / 2 - 25), textBrush, 9.5);
        }
        DrawSmallText(dc, "INCH", new Point(-RulerLength / 2 + 8, -RulerWidth / 2 + 15), textBrush, 8.5);
        DrawSmallText(dc, "CM", new Point(-RulerLength / 2 + 8, RulerWidth / 2 - 25), textBrush, 8.5);
        DrawSmallText(dc, $"{((_rulerAngleDeg % 360) + 360) % 360:0}°",
            new Point(RulerLength / 2 - 42, -9), textBrush, 11);

        // Rotate handle at the right end (large touch target).
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)), null,
            new Point(RulerLength / 2 + 20, 3.5), 14, 14);
        dc.DrawEllipse(Brushes.White, edge, new Point(RulerLength / 2 + 18, 0), 14, 14);
        DrawSmallText(dc, "⟳", new Point(RulerLength / 2 + 11, -10), textBrush, 15);

        dc.Pop();
        dc.Pop();
    }

    private void DrawProtractor(DrawingContext dc)
    {
        // Yellow translucent protractor like the photo: outer 0-180
        // scale, inner reverse scale, degree numbers, inner cut-out
        // semicircle and centre crosshair.
        var centre = _protractorCenter;
        double radius = ProtractorRadius;
        var body = new LinearGradientBrush(
            Color.FromArgb(205, 253, 224, 71), Color.FromArgb(185, 250, 204, 21), 90);
        body.Freeze();
        var edge = new Pen(new SolidColorBrush(Color.FromArgb(240, 202, 138, 4)), 1.8);
        edge.Freeze();

        StreamGeometry Semicircle(double r)
        {
            var geo = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using var ctx = geo.Open();
            ctx.BeginFigure(new Point(centre.X - r, centre.Y), true, true);
            ctx.ArcTo(new Point(centre.X + r, centre.Y), new Size(r, r), 0, false,
                SweepDirection.Clockwise, true, false);
            geo.Freeze();
            return geo;
        }

        dc.PushTransform(new TranslateTransform(3, 6));
        dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(65, 0, 0, 0)), null, Semicircle(radius));
        dc.Pop();

        // Body with inner cut-out (EvenOdd: outer + inner semicircle).
        var bodyGeo = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var ctx = bodyGeo.Open())
        {
            ctx.BeginFigure(new Point(centre.X - radius, centre.Y), true, true);
            ctx.ArcTo(new Point(centre.X + radius, centre.Y), new Size(radius, radius),
                0, false, SweepDirection.Clockwise, true, false);
            double inner = radius * 0.52;
            ctx.BeginFigure(new Point(centre.X - inner, centre.Y), true, true);
            ctx.ArcTo(new Point(centre.X + inner, centre.Y), new Size(inner, inner),
                0, false, SweepDirection.Clockwise, true, false);
        }
        bodyGeo.Freeze();
        dc.DrawGeometry(body, edge, bodyGeo);
        // Bevel highlight along the outer rim.
        dc.DrawGeometry(null,
            new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 2),
            Semicircle(radius - 3));

        var tickPen = new Pen(new SolidColorBrush(Color.FromArgb(235, 113, 63, 18)), 1);
        tickPen.Freeze();
        var textBrush = new SolidColorBrush(Color.FromArgb(240, 113, 63, 18));
        textBrush.Freeze();
        for (int deg = 0; deg <= 180; deg += 5)
        {
            double rad = deg * Math.PI / 180;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            bool ten = deg % 10 == 0;
            // Outer scale ticks.
            dc.DrawLine(tickPen,
                new Point(centre.X - cos * (radius - (ten ? 16 : 10)),
                          centre.Y - sin * (radius - (ten ? 16 : 10))),
                new Point(centre.X - cos * radius, centre.Y - sin * radius));
            // Inner reverse-scale ticks.
            double innerR = radius * 0.62;
            dc.DrawLine(tickPen,
                new Point(centre.X - cos * innerR, centre.Y - sin * innerR),
                new Point(centre.X - cos * (innerR + (ten ? 12 : 7)),
                          centre.Y - sin * (innerR + (ten ? 12 : 7))));
            if (ten)
            {
                // Outer numbers 0..180 left-to-right, inner numbers
                // reversed, like a real protractor.
                var outerLabel = new Point(
                    centre.X - cos * (radius - 30) - (deg >= 100 ? 11 : 7),
                    centre.Y - sin * (radius - 30) - 7);
                DrawSmallText(dc, deg.ToString(), outerLabel, textBrush, 10.5);
                var innerLabel = new Point(
                    centre.X - cos * (radius * 0.62 + 24) - (180 - deg >= 100 ? 10 : 6),
                    centre.Y - sin * (radius * 0.62 + 24) - 6);
                DrawSmallText(dc, (180 - deg).ToString(), innerLabel, textBrush, 9);
            }
        }
        // Baseline + centre crosshair + drag hub.
        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(220, 113, 63, 18)), 1.6),
            new Point(centre.X - radius, centre.Y), new Point(centre.X + radius, centre.Y));
        dc.DrawLine(tickPen, new Point(centre.X - 14, centre.Y), new Point(centre.X + 14, centre.Y));
        dc.DrawLine(tickPen, new Point(centre.X, centre.Y - 14), new Point(centre.X, centre.Y + 6));
        dc.DrawEllipse(Brushes.White, edge, centre, 10, 10);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(202, 138, 4)), null, centre, 3, 3);
        DrawSmallText(dc, "PROTRACTOR", new Point(centre.X - 34, centre.Y - radius * 0.40),
            textBrush, 9.5);
    }

    private void DrawLaser(DrawingContext dc)
    {
        if (_laser.Count == 0) return;
        var now = DateTime.UtcNow;
        for (int i = 1; i < _laser.Count; i++)
        {
            double age = (now - _laser[i].At).TotalMilliseconds;
            byte alpha = (byte)Math.Clamp(255 * (1 - age / 900), 0, 255);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 239, 68, 68)), 3.4)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawLine(pen, _laser[i - 1].Pos, _laser[i].Pos);
        }
        var head = _laser[^1].Pos;
        double headAge = (now - _laser[^1].At).TotalMilliseconds;
        byte headAlpha = (byte)Math.Clamp(255 * (1 - headAge / 900), 0, 255);
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(
            (byte)(headAlpha * 90 / 255), 239, 68, 68)), null, head, 11, 11);
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(
            headAlpha, 239, 68, 68)), null, head, 5, 5);
    }

    private static void DrawSmallText(DrawingContext dc, string text, Point at, Brush brush, double size)
    {
        var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
            Application.Current?.MainWindow is { } mw ? VisualTreeHelper.GetDpi(mw).PixelsPerDip : 1.0);
        dc.DrawText(ft, at);
    }

    // ----- Ruler helpers -----

    private Point RulerLocal(Point screen)
    {
        double rad = -_rulerAngleDeg * Math.PI / 180;
        double dx = screen.X - _rulerCenter.X, dy = screen.Y - _rulerCenter.Y;
        return new Point(dx * Math.Cos(rad) - dy * Math.Sin(rad),
                         dx * Math.Sin(rad) + dy * Math.Cos(rad));
    }

    private Point RulerToScreen(Point local)
    {
        double rad = _rulerAngleDeg * Math.PI / 180;
        return new Point(_rulerCenter.X + local.X * Math.Cos(rad) - local.Y * Math.Sin(rad),
                         _rulerCenter.Y + local.X * Math.Sin(rad) + local.Y * Math.Cos(rad));
    }

    private bool NearRulerRotateHandle(Point screen) =>
        _rulerVisible && (screen - RulerToScreen(new Point(RulerLength / 2 + 18, 0))).Length <= 15;

    private bool InsideRulerBody(Point screen)
    {
        if (!_rulerVisible) return false;
        var l = RulerLocal(screen);
        return Math.Abs(l.X) <= RulerLength / 2 && Math.Abs(l.Y) < RulerWidth / 2 - 10;
    }

    /// <summary>All overlay edges the pen can snap to (screen DIP):
    /// roller-scale long edges plus geometry-box edges.</summary>
    private List<(Point A, Point B)> SnapSegments()
    {
        var segments = new List<(Point, Point)>();
        if (_rulerVisible)
        {
            foreach (double edge in new[] { -RulerWidth / 2, RulerWidth / 2 })
                segments.Add((RulerToScreen(new Point(-RulerLength / 2, edge)),
                              RulerToScreen(new Point(RulerLength / 2, edge))));
        }
        segments.AddRange(GeometrySnapSegments());
        return segments;
    }

    /// <summary>If the pen starts within 16 DIP of an overlay edge,
    /// remember that edge so the stroke glues to it (straight lines
    /// along ruler / set square / drafter, like real geometry work).</summary>
    private bool TryBeginEdgeSnap(Point screen)
    {
        _snapSegment = null;
        double best = 16;
        foreach (var seg in SnapSegments())
        {
            var (_, dist) = GeometryMath.ProjectOnSegment(
                screen.X, screen.Y, seg.A.X, seg.A.Y, seg.B.X, seg.B.Y);
            if (dist < best)
            {
                best = dist;
                _snapSegment = seg;
            }
        }
        return _snapSegment != null;
    }

    private Point SnapToEdge(Point screen)
    {
        if (_snapSegment is not { } seg) return screen;
        var (point, _) = GeometryMath.ProjectOnSegment(
            screen.X, screen.Y, seg.A.X, seg.A.Y, seg.B.X, seg.B.Y);
        return new Point(point.X, point.Y);
    }

    // ----- Mouse input -----

    private double PressureOf(MouseEventArgs e)
    {
        try
        {
            if (e.StylusDevice != null)
            {
                var points = e.StylusDevice.GetStylusPoints(this);
                if (points.Count > 0)
                    return Math.Clamp(points[^1].PressureFactor, 0.05, 1.0);
            }
        }
        catch { /* mouse fallback below */ }
        return 0.5;
    }

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        RaisePageInteraction();
        // Boards also report a finger as a stylus: that promoted
        // event must not end the finger stroke it belongs to
        // (dot-line-dot: middle touch moves were discarded).
        bool isPen = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        LogInput($"stylusDown pen={isPen} id={e.StylusDevice?.Id} " +
                 $"pos={e.GetPosition(this)}", force: true);
        // Eyedropper: a finger reported as stylus picks exactly
        // like touch/mouse. This check was missing, so the finger
        // started ink (pen/highlighter/eraser) or a pinch instead
        // of sampling. A duplicate flavour of a tap that already
        // picked via touch is swallowed the same way.
        if (!isPen && (EyedropperArmed
                || IsEyedropperDuplicate(e.GetPosition(this))))
        {
            TryEyedropperPick(e.GetPosition(this));
            e.Handled = true;
            return;
        }
        // Finger-as-stylus: track every device id. A second
        // distinct finger while the first writes is palm erase,
        // not a second line in the same stroke (v0.7.9). The
        // same finger's duplicate aliases to one pointer.
        if (!isPen && InkPointerDown("stylus",
                e.StylusDevice?.Id ?? 0, e.GetPosition(this)))
        { e.Handled = true; return; }
        // Pinch is real-touch only; a finger-as-stylus press
        // during any pan (touch or promoted-mouse) is a duplicate
        // flavour or a second finger: single pan owner wins.
        if (!isPen && _panOwner != null && _panOwner != "inertia")
        { e.Handled = true; return; }
        if (_touchWriting && !isPen) { e.Handled = true; return; }
        if (!isPen && _pointerOwner.Owner == PointerOwner.Touch)
        { e.Handled = true; return; }
        // Finger reported ONLY as stylus (no touch event follows on
        // some boards): write directly from the stylus path instead
        // of relying on mouse promotion, which the handled touch
        // event can suppress. A later touch event adopts this
        // stroke (PromotedFingerId), stylus moves feed it below.
        if (!isPen && Tool == ToolKind.Laser)
        {
            _drag = DragMode.Laser;
            AddLaserPoint(e.GetPosition(this));
            e.Handled = true;
            return;
        }
        if (!isPen && !_touchWriting && _drag == DragMode.None &&
            !PageSwapPending && ActiveGeoTool == GeoToolKind.None &&
            Tool is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Eraser)
        {
            _stylusDown = true;
            BeginTouchInk(e.GetPosition(this), 40, PromotedFingerId,
                          flavour: "stylus");
            e.Handled = true;
            return;
        }
        if (Tool == ToolKind.Pointer && _drag == DragMode.None
            && BeginPointerPan(e.GetPosition(this), "mouse"))
        { _stylusDown = true; e.Handled = true; return; }
        _stylusDown = true;
        if (isPen) _realPenDown = true;
        if (_touchWriting)
        {
            EndTouchInk(); // commit finger ink, never discard it
            _pointerOwner.TakeOverByPen();
            LogInput("pen takeover from finger");
        }
        else if (isPen) _pointerOwner.TryClaim(PointerOwner.Stylus);
        // Real pen wins: commit any rub, never erase while writing.
        EndPalmErase(force: isPen);
        if (isPen)
        {
            _inkPointers.Clear();
            _inkPalmSuppressed = false;
            _inkTwoFingerInert = false;
        }
        base.OnStylusDown(e); // promotes to mouse: stylus draws with pen tool
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        // Finger-as-stylus moves: a second device id (or one id
        // alternating between two fingers) is palm erase; its
        // moves must never feed the live stroke (v0.7.9).
        bool isPenMove = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        if (!isPenMove && InkPointerMove("stylus",
                e.StylusDevice?.Id ?? 0, e.GetPosition(this)))
        { e.Handled = true; return; }
        // No stylus pinch: during a touch pan / pinch, promoted
        // stylus moves must not promote into a competing mouse pan.
        if (!isPenMove && (_pinchCandidate || _pinchActive
                || (_panOwner?.StartsWith("touch:") ?? false)))
        { e.Handled = true; return; }
        if (!isPenMove && Tool == ToolKind.Laser && _drag == DragMode.Laser)
        {
            AddLaserPoint(e.GetPosition(this));
            e.Handled = true;
            return;
        }
        // Direct stylus path (no mouse promotion needed): finger
        // strokes started above and pen strokes whose promoted
        // mouse moves were suppressed both keep writing here.
        if (_touchWriting)
        {
            // Feed only if stylus owns the ink feed (or the owner
            // fell silent): ClaimInkFeed inside decides, duplicate
            // flavours never reach pressure/time.
            MoveTouchInk(e.GetPosition(this), 40, flavour: "stylus");
            e.Handled = true;
            return;
        }
        if (!_touchWriting && _drag is DragMode.Draw or DragMode.Erase &&
            _pointerOwner.Owner == PointerOwner.Stylus)
        {
            // ALL coalesced packets (position+pressure each):
            // one point per event faceted fast pen turns.
            try
            {
                var packets = e.StylusDevice?.GetStylusPoints(this);
                if (packets is { Count: > 0 } && _drag == DragMode.Draw)
                {
                    for (int i = 0; i < packets.Count; i++)
                        MoveTouchInk(new Point(packets[i].X, packets[i].Y), 40,
                            Math.Clamp(packets[i].PressureFactor, 0.05, 1.0),
                            packetCount: packets.Count,
                            lastPacket: i == packets.Count - 1,
                            flavour: "stylus");
                    e.Handled = true;
                    return;
                }
            }
            catch { }
            MoveTouchInk(e.GetPosition(this), 40, 0.5,
                         flavour: "stylus");
            e.Handled = true;
            return;
        }
        if (_drag == DragMode.PointerPan && _panOwner == "mouse")
        {
            var pp = e.GetPosition(this);
            if (!_pointerMoved && (pp - _downPos).Length > 5)
            { _pointerMoved = true; RaiseSlidingChanged(); }
            if (_pointerMoved && !_swipeFired)
                SetPanFromDrag(pp, horizontal: false);
            e.Handled = true; return;
        }
        // Shape drag fed directly by stylus moves too: on the
        // weak board the promoted mouse move can lag behind the
        // finger, leaving the preview at its first dot. First
        // stylus id adopts the drag; a second finger's id is
        // ignored (duplicate promoted mouse move is idempotent:
        // rectangle endpoint same, freehand distance-guarded).
        if (_drag == DragMode.Shape && _liveStroke != null)
        {
            int id = e.StylusDevice?.Id ?? 0;
            _shapeStylusId ??= id;
            if (_shapeStylusId == id)
            {
                ShapeDragTo(e.GetPosition(this));
                e.Handled = true;
                return;
            }
        }
        base.OnStylusMove(e);
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        bool isPenUp = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        LogInput($"stylusUp pen={isPenUp} id={e.StylusDevice?.Id}",
                 force: true);
        _stylusDown = false;
        _realPenDown = false;
        // Palm lift: ends below 3 pointers, one undo (v0.7.9).
        if (!isPenUp && InkPointerUp("stylus",
                e.StylusDevice?.Id ?? 0))
        { e.Handled = true; return; }
        ReleaseInkFeed("stylus");
        if (_touchWriting && _touchWritingId == PromotedFingerId)
        {
            MoveTouchInk(e.GetPosition(this), 40, flavour: "stylus");
            EndTouchInk();
            e.Handled = true;
            return;
        }
        if (_drag == DragMode.PointerPan && _panOwner == "mouse")
        {
            _drag = DragMode.None; ReleasePan("mouse");
            RaiseSlidingChanged(); e.Handled = true; return;
        }
        base.OnStylusUp(e);
        // Hand may still be rubbing after the stylus lifts: its touch
        // contacts were tracked all along, so the duster can start now
        // without the teacher lifting and re-touching.
        if (_contacts.Count > 0) TryStartPalmErase();
    }

    protected override void OnStylusLeave(StylusEventArgs e)
    {
        // Always clear stylus flags (v0.7.5): a flag left set by a
        // leave mid-drag blocked touch/palm input afterwards. A
        // promoted-finger stroke is committed, never left hanging;
        // a real pen stroke keeps its drag (capture may return),
        // only the down flags reset.
        _stylusDown = false;
        _realPenDown = false;
        if ((_inkPalmActive || _inkPalmSuppressed || _inkTwoFingerInert)
            && InkPointerUp("stylus", e.StylusDevice?.Id ?? 0))
        { base.OnStylusLeave(e); return; }
        ReleaseInkFeed("stylus");
        if (_touchWriting && _touchWritingId == PromotedFingerId)
            EndTouchInk();
        base.OnStylusLeave(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        // Capture lost mid-drag (board/OS stole it): finish the
        // stroke/erase instead of leaving it hanging forever.
        // Our own release on mouse-up is flagged and ignored.
        if (!_releasingCapture &&
            _drag is DragMode.PointerPan or DragMode.MiddlePan)
        {
            _drag = DragMode.None;
            _pointerMoved = false;
            ReleasePan(null);
            RaiseSlidingChanged();
        }
        else if (!_releasingCapture &&
            _drag is DragMode.Draw or DragMode.Shape or DragMode.Erase
                or DragMode.SelectMove or DragMode.SelectScale
                or DragMode.SelectRotate or DragMode.TableLine)
        {
            LogInput("lost mouse capture, finishing drag");
            if (_drag == DragMode.Erase)
            {
                CommitEraseSession();
                InvalidateVisual();
            }
            else if (_drag is DragMode.Draw or DragMode.Shape)
                FinishLiveStroke();
            else FinishTransformDrag();
            _drag = DragMode.None;
            _pointerOwner.Release();
            _stylusDown = false;
        }
        else if (_drag == DragMode.None) _stylusDown = false;
        base.OnLostMouseCapture(e);
    }

    /// <summary>Stylus is actively laying ink (suppresses palm erase).
    /// Mere stylus-down state must not block hand-rub detection.</summary>
    // A finger stroke started by its promoted stylus event sets
    // _stylusDown too; that is TOUCH writing, not a real pen, and
    // must never suppress palm erase (v0.7.7).
    private bool StylusWriting => _stylusDown && !_touchWriting &&
        _drag is DragMode.Draw or DragMode.Shape or DragMode.Erase;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        RaisePageInteraction();
        // Finger promoted to mouse: track it. A second finger's
        // mouse-down far from the writer is palm erase; the same
        // finger's promotion aliases to one pointer (v0.7.9).
        // A real pen's promotion is not a finger pointer.
        bool penMouse = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        // Promoted mouse duplicate of an eyedropper tap that
        // already picked via touch/stylus: swallow, never ink.
        // (Real mouse and real pen presses are untouched.)
        if (!penMouse && e.StylusDevice != null
            && IsEyedropperDuplicate(e.GetPosition(this)))
        { e.Handled = true; return; }
        if (!penMouse && InkPointerDown("mouse", 0,
                e.GetPosition(this)))
        { e.Handled = true; return; }
        // No mouse pinch, and no competing pan: a press during a
        // touch pan / pinch / existing mouse pan is a duplicate
        // flavour or second finger (single pan owner).
        if (_pinchCandidate || _pinchActive
            || (_panOwner != null && _panOwner != "mouse"
                && _panOwner != "inertia")
            || _drag is DragMode.PointerPan or DragMode.MiddlePan)
        { e.Handled = true; return; }
        // Promoted mouse event for the writing finger: touch owns
        // this stroke, promotion must not end/restart it.
        if (_touchWriting) { e.Handled = true; return; }
        // Second finger (promoted mouse) landing far from the
        // current transform/select/shape drag: finish/cancel that
        // drag and swallow this press. Without this the press
        // restarted the drag at the second finger (same-flavour
        // claim succeeds), corrupting the snapshot/undo. A
        // same-finger duplicate flavour lands on the drag point
        // and keeps the existing adoption behaviour.
        if (!penMouse && _drag is DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectRotate
                or DragMode.TableLine or DragMode.SelectRect
                or DragMode.SelectLasso or DragMode.Shape)
        {
            var dragPage = _drag switch
            {
                DragMode.SelectRect => _selectRectCurrent,
                DragMode.SelectLasso when _lassoPoints.Count > 0 =>
                    new Point(_lassoPoints[^1].X, _lassoPoints[^1].Y),
                DragMode.Shape when _liveStroke is { Points.Count: > 0 } =>
                    new Point(_liveStroke.Points[^1].X,
                              _liveStroke.Points[^1].Y),
                _ => _lastPagePos,
            };
            var dragScreen = PageToScreen(dragPage.X, dragPage.Y);
            if ((e.GetPosition(this) - dragScreen).Length > 32)
            {
                EndDragForSecondFinger();
                e.Handled = true;
                return;
            }
        }
        // First flavour owns the drag; a promoted duplicate from
        // another flavour is ignored, never a restart.
        var flavour = e.StylusDevice != null
            ? PointerOwner.Stylus : PointerOwner.Mouse;
        if (_drag != DragMode.None &&
            !_pointerOwner.TryClaim(flavour))
        { e.Handled = true; return; }
        _pointerOwner.TryClaim(flavour);
        base.OnMouseLeftButtonDown(e);
        var pos = e.GetPosition(this);
        if (TryEyedropperPick(pos)) { e.Handled = true; return; }
        _inertiaTimer.Stop();
        CaptureMouse();
        _downPos = pos;
        _downOffset = ViewOffset;
        _pointerMoved = false;
        _downAt = DateTime.UtcNow;
        _swipeFired = false;
        _snapSegment = null;

        // Slide bitmap still loading: previous page is on screen, so ink
        // tools pause briefly (pan/zoom still work) — no wrong-page ink.
        if (PageSwapPending && Tool is ToolKind.Pen or ToolKind.Highlighter
                or ToolKind.Shapes or ToolKind.Eraser or ToolKind.Select
                or ToolKind.Lasso or ToolKind.Stamp)
        {
            _drag = DragMode.None;
            e.Handled = true;
            return;
        }

        // Geometry-box tools win over ink tools while active.
        if (Tool != ToolKind.Laser && ActiveGeoTool != GeoToolKind.None)
            WritingStarted?.Invoke(this, EventArgs.Empty);
        if (Tool != ToolKind.Laser && GeometryMouseDown(pos, PressureOf(e)))
        {
            e.Handled = true;
            return;
        }
        // Overlay handles win over tools (but not over the laser).
        if (Tool != ToolKind.Laser && NearRulerRotateHandle(pos))
        {
            _drag = DragMode.RulerRotate;
        }
        else if (Tool != ToolKind.Laser && InsideRulerBody(pos))
        {
            _drag = DragMode.RulerMove;
            _rulerGrabOffset = new Point(pos.X - _rulerCenter.X, pos.Y - _rulerCenter.Y);
        }
        else if (Tool != ToolKind.Laser && _protractorVisible &&
                 (pos - _protractorCenter).Length <= 16)
        {
            _drag = DragMode.ProtractorMove;
            _protractorGrabOffset = new Point(pos.X - _protractorCenter.X, pos.Y - _protractorCenter.Y);
        }
        else
        {
            if (Tool is ToolKind.Pen or ToolKind.Highlighter
                    or ToolKind.Shapes or ToolKind.Eraser or ToolKind.Lasso
                    or ToolKind.Stamp)
                WritingStarted?.Invoke(this, EventArgs.Empty);
            switch (Tool)
            {
                case ToolKind.Pointer:
                    // Click a shape/art to select + edit it (move,
                    // resize, rotate); empty area swipes/scrolls.
                    if (TryBeginShapeEdit(pos)) break;
                    if (ClaimPan("mouse"))
                        _drag = DragMode.PointerPan;
                    break;
                case ToolKind.Pen:
                    // Pen always writes, even on a table line.
                    // Only Pointer grabs/slides a table line.
                    goto case ToolKind.Highlighter;
                case ToolKind.Highlighter:
                    _liveStrokeStartedUtc = DateTime.UtcNow;
                    bool snapped = Tool == ToolKind.Pen && TryBeginEdgeSnap(pos);
                    _liveStroke = NewStroke(snapped ? SnapToEdge(pos) : pos, PressureOf(e));
                    _drag = DragMode.Draw;
                    BeginInkTracking(pos,
                        e.StylusDevice != null ? "stylus" : "mouse");
                    BeginLiveInk();
                    break;
                case ToolKind.Shapes:
                {
                    // Click an existing shape/stamp/geometry ink to
                    // select + modify it right here (colour/thickness
                    // from the shape picker, drag move/resize) — no
                    // pointer-tool detour, no delete-and-redraw.
                    // Empty area creates a new shape as before.
                    if (TryBeginShapeEdit(pos, shapesOnly: true)) break;
                    BeginShapeDrag(pos);
                    break;
                }
                case ToolKind.Stamp:
                    PlaceStamp(pos);
                    break;
                case ToolKind.Eraser:
                    _drag = DragMode.Erase;
                    BeginEraseSession();
                    EraseAt(pos);
                    break;
                case ToolKind.Select:
                    BeginSelect(pos);
                    break;
                case ToolKind.Lasso:
                    BeginLasso(pos);
                    break;
                case ToolKind.Laser:
                    _drag = DragMode.Laser;
                    AddLaserPoint(pos);
                    break;
            }
        }
        e.Handled = true;
    }

    /// <summary>Topmost stroke under the point (shapes first-class:
    /// click selects for editing, Note-style).</summary>
    private Stroke? HitStroke(Point screenPos, bool shapesOnly = false)
    {
        var page = ScreenToPage(screenPos);
        double tol = 14.0 / Math.Max(0.2, ViewScale);
        for (int i = Strokes.Count - 1; i >= 0; i--)
        {
            if (shapesOnly && !Strokes[i].IsShape) continue;
            // Shapes only: a table's cell interior is a hit, so
            // interior press selects/moves/scales the whole table.
            // Pointer/Select keep the line-only table rule.
            if (ShapeGeometry.HitTest(Strokes[i], page.X, page.Y, tol,
                    includeTableInterior: shapesOnly))
                return Strokes[i];
        }
        return null;
    }

    /// <summary>Handles/move for the current selection. Returns true
    /// when the press grabbed a handle or the selection body.</summary>
    private bool TryGrabSelection(Point pos)
    {
        if (SelectionBoundsPage() is not { } b) return false;
        var page = ScreenToPage(pos);
        var p0 = PageToScreen(b.MinX, b.MinY);
        var p1 = PageToScreen(b.MaxX, b.MaxY);
        var rect = new Rect(p0.X - 6, p0.Y - 6,
            Math.Max(4, p1.X - p0.X + 12), Math.Max(4, p1.Y - p0.Y + 12));
        // Rotate handle above top centre.
        var rot = new Point((rect.Left + rect.Right) / 2, rect.Top - 30);
        if ((pos - rot).Length <= 20)
        {
            _drag = DragMode.SelectRotate;
            _rotateCentre = new Point((b.MinX + b.MaxX) / 2, (b.MinY + b.MaxY) / 2);
            _rotatePrevAngle = Math.Atan2(page.Y - _rotateCentre.Y, page.X - _rotateCentre.X);
            _transformBefore = SnapshotSelection();
            _lastPagePos = page;
            return true;
        }
        // Any corner resizes, anchored at the opposite corner.
        var corners = new[]
        {
            (Screen: rect.TopLeft, Anchor: new Point(b.MaxX, b.MaxY)),
            (Screen: rect.TopRight, Anchor: new Point(b.MinX, b.MaxY)),
            (Screen: rect.BottomLeft, Anchor: new Point(b.MaxX, b.MinY)),
            (Screen: rect.BottomRight, Anchor: new Point(b.MinX, b.MinY)),
        };
        foreach (var (screen, anchor) in corners)
        {
            if (Math.Abs(pos.X - screen.X) <= 20 && Math.Abs(pos.Y - screen.Y) <= 20)
            {
                _drag = DragMode.SelectScale;
                _scaleAnchor = anchor;
                _scaleStartDist = Math.Max(1, (page - _scaleAnchor).Length);
                _transformBefore = SnapshotSelection();
                _lastPagePos = page;
                return true;
            }
        }
        if (page.X >= b.MinX && page.X <= b.MaxX && page.Y >= b.MinY && page.Y <= b.MaxY)
        {
            _drag = DragMode.SelectMove;
            _transformBefore = SnapshotSelection();
            _lastPagePos = page;
            return true;
        }
        return false;
    }

    /// <summary>Start a shape drag (mouse, finger, raw pointer):
    /// the shape is live from the first sample — DrawLiveLayer
    /// paints it while dragging, never only after release.</summary>
    private void BeginShapeDrag(Point pos)
    {
        var p = ScreenToPage(pos);
        bool freePath = IntelligentShapes ||
            CurrentShape is ShapeKind.Polyline or ShapeKind.Curve;
        _liveStroke = new Stroke
        {
            Kind = IntelligentShapes ? ShapeKind.Freehand : CurrentShape,
            Color = CurrentColor,
            Width = ShapeThickness,
            Opacity = 1,
            PressureSensitive = false,
            TableRows = TableRows, TableCols = TableCols,
            Points = { new InkPoint(p.X, p.Y) }
        };
        if (!freePath)
        {
            _liveStroke.Points.Add(new InkPoint(p.X, p.Y));
            if (_liveStroke.Kind == ShapeKind.Table)
            {
                _liveStroke.Points.Add(new InkPoint(p.X, p.Y));
                _liveStroke.Points.Add(new InkPoint(p.X, p.Y));
            }
        }
        _drag = DragMode.Shape;
        _diagShapeSamples = 1;
        _diagShapePaints = 0;
        _diagShapeStartMs = NowMs;
        DiagnosticsLog.ShapeSample();
        _recognizedPreview = null;
        _lastRecognizeCount = 0;
        _shapeStylusId = null;
        DrawLiveLayer(); // first dot synchronously, not next sample
    }

    /// <summary>Live shape drag move, shared by mouse / finger /
    /// raw pointer: updates the end point (or free path) and
    /// repaints the preview in the same frame.</summary>
    private void ShapeDragTo(Point pos, double pressure = 0.5)
    {
        if (_liveStroke == null) return;
        _diagShapeSamples++;
        DiagnosticsLog.ShapeSample();
        var p = ScreenToPage(pos);
        bool freePath = IntelligentShapes ||
            _liveStroke.Kind is ShapeKind.Polyline or ShapeKind.Curve;
        if (freePath)
        {
            var last = _liveStroke.Points[^1];
            if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) > 0.04)
                _liveStroke.Points.Add(new InkPoint(p.X, p.Y, pressure));
        }
        else
        {
            var end = new InkPoint(p.X, p.Y);
            if (_liveStroke.Kind == ShapeKind.Square ||
                (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                end = ShapeGeometry.Constrain(_liveStroke.Kind,
                                              _liveStroke.Points[0], end);
            SetShapeEnd(end);
        }
        // DIRECT synchronous preview on EVERY sample, every
        // profile: the weak PC showed no live rectangle and only
        // a dot/chord for intelligent shapes when this was
        // throttled/coalesced behind the render queue.
        NoteInteraction();
        DrawLiveLayer();
    }

    /// <summary>Pointer click exactly on a table line: only
    /// that line selects, drag slides it. Pen never calls this
    /// — pen always writes. Cell-interior clicks never select
    /// the whole table — that is lasso/rectangle's job.</summary>
    private bool TryBeginTableLine(Point pos)
    {
        var page = ScreenToPage(pos);
        double tol = 14.0 / Math.Max(0.2, ViewScale);
        for (int i = Strokes.Count - 1; i >= 0; i--)
        {
            if (ShapeGeometry.TableLineHit(Strokes[i], page.X, page.Y,
                    tol) is not { } hit) continue;
            _selected.Clear();
            InvalidateSelectionBounds();
            _tableLine = (Strokes[i], hit.IsRow, hit.Index);
            _drag = DragMode.TableLine;
            _transformBefore = SnapshotStrokes(new[] { Strokes[i] });
            _lastPagePos = page;
            SelectionChanged?.Invoke();
            InvalidateVisual();
            return true;
        }
        return false;
    }

    /// <summary>Pointer click on a shape: select it and start editing
    /// (drag moves). Returns false on empty area (swipe/scroll).</summary>
    private bool TryBeginShapeEdit(Point pos, bool shapesOnly = false)
    {
        // Pointer: a table line press wins over whole-shape
        // editing and slides only that line. Pen never takes a
        // line (it writes); Shapes NEVER takes a line either:
        // grid/interior press falls through to whole-table
        // select/move below, handles scale it.
        if (!shapesOnly && _selected.Count == 0 &&
            TryBeginTableLine(pos)) return true;
        // Shapes tool grabs only a shape selection (a freehand
        // selection from Pointer/Select is left to those tools).
        if ((!shapesOnly || _selected.All(st => st.IsShape)) &&
            TryGrabSelection(pos)) return true;
        if (HitStroke(pos, shapesOnly) is { } hit)
        {
            SetSelection(new[] { hit });
            _drag = DragMode.SelectMove;
            _transformBefore = SnapshotSelection();
            _lastPagePos = ScreenToPage(pos);
            return true;
        }
        if (_selected.Count > 0 || _tableLine != null) ClearSelection();
        return false;
    }

    /// <summary>Queue one transform paint. Samples between frames
    /// fold into it; a sample arriving a frame or more after the
    /// last paint flushes immediately, so a weak PC whose
    /// Rendering callbacks starve behind input still shows the
    /// drag moving (paint rate stays capped at ~60/s either way).</summary>
    private void RequestTransformPaint(bool visuals,
                                       bool selectionChanged)
    {
        _overlayPaintPending = true;
        if (visuals) _transformVisualsPending = true;
        if (selectionChanged) _selectionChangedPending = true;
        if (NowMs - _lastTransformPaintMs >= 16)
            FlushTransformPaint();
        else if (_transformFrames.Request())
        {
            _transformFrameHooked = true;
            CompositionTarget.Rendering += OnTransformFrame;
        }
    }

    private void OnTransformFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnTransformFrame;
        _transformFrameHooked = false;
        if (_transformFrames.Consume()) FlushTransformPaint();
    }

    /// <summary>Drop a queued frame paint without dropping pending
    /// transform state (rect/lasso lift paints synchronously
    /// instead; a pending scale is never discarded unapplied).</summary>
    private void CancelTransformFrame()
    {
        _transformFrames.Cancel();
        if (_transformFrameHooked)
        {
            CompositionTarget.Rendering -= OnTransformFrame;
            _transformFrameHooked = false;
        }
    }

    /// <summary>Rect/lasso lift: the caller paints the final
    /// selection synchronously, so the queued overlay paint dies.</summary>
    private void CancelOverlayPaint()
    {
        CancelTransformFrame();
        _overlayPaintPending = false;
    }

    /// <summary>Apply any deferred scale, re-record pending
    /// visuals once, notify selection listeners once, invalidate
    /// once. Called per frame while dragging and synchronously
    /// on lift/interruption (FinishTransformDrag) so the final
    /// position is exact before the undo snapshot.</summary>
    private void FlushTransformPaint()
    {
        CancelTransformFrame();
        if (!_overlayPaintPending && !_transformVisualsPending &&
            !_selectionChangedPending &&
            _tableLineVisualPending == null &&
            _pendingScaleFactor == null)
            return;
        _overlayPaintPending = false;
        _lastTransformPaintMs = NowMs;
        bool hadScale = _pendingScaleFactor.HasValue;
        if (hadScale) ApplyPendingScale();
        if (_transformVisualsPending)
        {
            RefreshSelectedVisuals(supersample: false);
            _transformVisualsPending = false;
        }
        if (_tableLineVisualPending is { } lineStroke)
        {
            RefreshStrokeVisuals(new[] { lineStroke },
                                 supersample: false);
            _tableLineVisualPending = null;
        }
        // Bounds cache before SelectionChanged: its handler reads
        // SelectionScreenBounds for the action icons.
        if (_selBoundsCacheValid && _selBoundsCache is { } b &&
            (_selBoundsMoveDx != _moveTotalDx ||
             _selBoundsMoveDy != _moveTotalDy))
        {
            double mdx = _moveTotalDx - _selBoundsMoveDx;
            double mdy = _moveTotalDy - _selBoundsMoveDy;
            _selBoundsCache = (b.MinX + mdx, b.MinY + mdy,
                               b.MaxX + mdx, b.MaxY + mdy);
            _selBoundsMoveDx = _moveTotalDx;
            _selBoundsMoveDy = _moveTotalDy;
        }
        if (hadScale || _transformBoundsStale)
        {
            InvalidateSelectionBounds();
            _transformBoundsStale = false;
        }
        if (_selectionChangedPending)
        {
            _selectionChangedPending = false;
            SelectionChanged?.Invoke(); // action icons follow
        }
        InvalidateVisual();
    }

    /// <summary>Apply the latest deferred scale factor from the
    /// drag-start snapshot, writing scaled coordinates into the
    /// existing point objects (identical arithmetic to clone +
    /// ScaleAbout, zero allocation for dense ink).</summary>
    private void ApplyPendingScale()
    {
        double factor = _pendingScaleFactor!.Value;
        _pendingScaleFactor = null;
        if (_transformBefore == null) return;
        foreach (var item in _transformBefore)
        {
            var pts = item.Stroke.Points;
            if (pts.Count == item.Before.Count)
            {
                for (int i = 0; i < pts.Count; i++)
                {
                    pts[i].X = _scaleAnchor.X +
                        (item.Before[i].X - _scaleAnchor.X) * factor;
                    pts[i].Y = _scaleAnchor.Y +
                        (item.Before[i].Y - _scaleAnchor.Y) * factor;
                    pts[i].P = item.Before[i].P;
                }
            }
            else
            {
                item.Stroke.Points =
                    item.Before.Select(pt => pt.Clone()).ToList();
                ShapeGeometry.ScaleAbout(item.Stroke, _scaleAnchor.X,
                                         _scaleAnchor.Y, factor);
            }
            item.Stroke.Width =
                Math.Max(0.25, item.WidthBefore * factor);
        }
    }

    /// <summary>Shared select-drag move (mouse + touch + raw).
    /// Samples only update transform state; painting coalesces
    /// to one flush per frame (RequestTransformPaint). Duplicate
    /// samples (WPF move repeating the raw position) are free.</summary>
    private void SelectDragTo(Point pos)
    {
        NoteInteraction();
        var page = ScreenToPage(pos);
        switch (_drag)
        {
            case DragMode.Shape:
                ShapeDragTo(pos);
                return;
            case DragMode.SelectRect:
                _selectRectCurrent = page;
                RequestTransformPaint(visuals: false,
                                      selectionChanged: false);
                return;
            case DragMode.SelectLasso:
                AppendLassoPoint(page);
                RequestTransformPaint(visuals: false,
                                      selectionChanged: false);
                return;
            case DragMode.TableLine:
            {
                if (_tableLine is { } line)
                {
                    ShapeGeometry.MoveTableLine(line.Stroke, line.IsRow,
                                                line.Index, page.X, page.Y);
                    _tableLineVisualPending = line.Stroke;
                    _transformBoundsStale = true;
                    RequestTransformPaint(visuals: false,
                                          selectionChanged: false);
                }
                _lastPagePos = page;
                return;
            }
            case DragMode.SelectMove:
            {
                double dx = page.X - _lastPagePos.X, dy = page.Y - _lastPagePos.Y;
                _lastPagePos = page;
                if (dx == 0 && dy == 0) return;
                foreach (var stroke in _selected)
                    ShapeGeometry.Translate(stroke, dx, dy);
                _moveTotalDx += dx;
                _moveTotalDy += dy;
                RequestTransformPaint(visuals: true,
                                      selectionChanged: true);
                return;
            }
            case DragMode.SelectScale:
            {
                if (_transformBefore == null) return;
                double factor = Math.Clamp(
                    (page - _scaleAnchor).Length / _scaleStartDist,
                    0.05, 20);
                if (_pendingScaleFactor == factor) return;
                // Deferred: applied once per frame from the Before
                // snapshot, not cloned per sample.
                _pendingScaleFactor = factor;
                RequestTransformPaint(visuals: true,
                                      selectionChanged: true);
                return;
            }
            case DragMode.SelectRotate:
            {
                double angle = Math.Atan2(page.Y - _rotateCentre.Y,
                                          page.X - _rotateCentre.X);
                double delta = angle - _rotatePrevAngle;
                while (delta > Math.PI) delta -= 2 * Math.PI;
                while (delta < -Math.PI) delta += 2 * Math.PI;
                _rotatePrevAngle = angle;
                if (delta == 0) return;
                foreach (var stroke in _selected)
                    ShapeGeometry.RotateAbout(stroke, _rotateCentre.X,
                                              _rotateCentre.Y, delta);
                _transformBoundsStale = true;
                RequestTransformPaint(visuals: true,
                                      selectionChanged: true);
                return;
            }
            default:
                return;
        }
    }

    /// <summary>Shared select-drag finish: box/lasso select or transform undo.</summary>
    private void EndSelectDrag()
    {
        CancelOverlayPaint();
        if (_drag == DragMode.SelectLasso)
        {
            FinishLasso();
        }
        else if (_drag == DragMode.SelectRect)
        {
            FinishRect();
        }
        else FinishTransformDrag();
        _drag = DragMode.None;
        InvalidateVisual();
    }

    /// <summary>Rectangle press, exactly like lasso: grabbing the
    /// existing selection's handles/body moves/resizes the group;
    /// anywhere else — over ink, shapes or a table interior too —
    /// starts the selection box. (Before, a press on ink/shape
    /// moved that one item instead of boxing, so the box could
    /// only start on empty area / table interior and rectangle
    /// selection felt like it only ever took the table.) A tap
    /// still click-selects in <see cref="FinishRect"/>.</summary>
    private void BeginSelect(Point pos)
    {
        var page = ScreenToPage(pos);
        _lastPagePos = page;
        if (TryGrabSelection(pos)) return;
        _drag = DragMode.SelectRect;
        _selectRectStart = page;
        _selectRectCurrent = page;
        InvalidateVisual();
    }

    /// <summary>Rectangle release, lasso's sibling: everything
    /// whose outline intersects the box (contained ink included,
    /// box-inside-table/shape included) becomes the selection —
    /// ink, shapes and tables alike. A tap-sized box is a click:
    /// select the ink under it, or clear (same as lasso tap).</summary>
    private void FinishRect()
    {
        double minX = Math.Min(_selectRectStart.X, _selectRectCurrent.X);
        double maxX = Math.Max(_selectRectStart.X, _selectRectCurrent.X);
        double minY = Math.Min(_selectRectStart.Y, _selectRectCurrent.Y);
        double maxY = Math.Max(_selectRectStart.Y, _selectRectCurrent.Y);
        // A real drag (even a long thin box) selects; only a
        // tap-sized press is a click.
        if (maxX - minX > 6 || maxY - minY > 6)
        {
            _selected.Clear();
            _selected.AddRange(LassoGeometry.SelectInRect(
                Strokes, minX, minY, maxX, maxY));
            InvalidateSelectionBounds();
            SelectionChanged?.Invoke();
        }
        else
        {
            var screen = PageToScreen(_selectRectStart.X,
                                      _selectRectStart.Y);
            if (HitStroke(screen) is { } hit)
                SetSelection(new[] { hit });
            else
                ClearSelection();
        }
        InvalidateVisual();
    }

    /// <summary>Lasso press: grabbing the existing selection's handles
    /// or body moves/resizes the group (same as Select); anywhere else
    /// starts a freeform loop around the annotations to take.</summary>
    private void BeginLasso(Point pos)
    {
        _lastPagePos = ScreenToPage(pos);
        if (TryGrabSelection(pos)) return;
        _drag = DragMode.SelectLasso;
        _lassoPoints.Clear();
        var page = ScreenToPage(pos);
        _lassoPoints.Add(new InkPoint(page.X, page.Y));
        InvalidateVisual();
    }

    private void AppendLassoPoint(Point page)
    {
        if (_lassoPoints.Count > 0)
        {
            var last = _lassoPoints[^1];
            double dx = page.X - last.X, dy = page.Y - last.Y;
            // ~3 DIP between kept points: smooth loop, bounded count.
            double minStep = 3.0 / Math.Max(0.2, ViewScale);
            if (dx * dx + dy * dy < minStep * minStep) return;
        }
        _lassoPoints.Add(new InkPoint(page.X, page.Y));
    }

    /// <summary>Lasso release: everything whose outline is fully inside
    /// the loop becomes the selection (move/resize handles, corner
    /// Duplicate/Delete/Done and undo all work as for box select).
    /// A tap-sized loop is a click: select the ink under it, or clear.</summary>
    private void FinishLasso()
    {
        var polygon = _lassoPoints.ToList();
        _lassoPoints.Clear();
        if (polygon.Count >= 3 && LassoGeometry.Area(polygon) > 25)
        {
            _selected.Clear();
            _selected.AddRange(LassoGeometry.SelectInside(Strokes, polygon));
            InvalidateSelectionBounds();
            SelectionChanged?.Invoke();
        }
        else if (polygon.Count > 0)
        {
            var screen = PageToScreen(polygon[0].X, polygon[0].Y);
            if (HitStroke(screen) is { } hit)
                SetSelection(new[] { hit });
            else
                ClearSelection();
        }
        InvalidateVisual();
    }

    /// <summary>Recolour / re-thickness the selection (shape edit via
    /// colour dots + thickness circles). Returns undo items, or null
    /// when nothing is selected / nothing changed.</summary>
    public List<TransformItem>? ApplySelectionStyle(string? color, double? width,
                                                    bool shapesOnly = false)
    {
        if (_selected.Count == 0) return null;
        var items = new List<TransformItem>();
        foreach (var stroke in _selected)
        {
            if (shapesOnly && !stroke.IsShape) continue;
            string beforeColor = stroke.Color;
            double beforeWidth = stroke.Width;
            if (color != null) stroke.Color = color;
            if (width != null) stroke.Width = Math.Max(0.25, width.Value);
            if (stroke.Color != beforeColor || stroke.Width != beforeWidth)
                items.Add(new TransformItem(stroke,
                    ShapeGeometry.SnapshotPoints(stroke), beforeWidth,
                    ShapeGeometry.SnapshotPoints(stroke), stroke.Width,
                    beforeColor, stroke.Color));
        }
        if (items.Count == 0) return null;
        RefreshSelectedVisuals(supersample: true);
        InvalidateVisual();
        return items;
    }

    private List<TransformItem> SnapshotSelection() =>
        SnapshotStrokes(_selected);

    private static List<TransformItem> SnapshotStrokes(
        IEnumerable<Stroke> strokes) =>
        strokes.Select(s => new TransformItem(
            s, ShapeGeometry.SnapshotPoints(s), s.Width,
            ShapeGeometry.SnapshotPoints(s), s.Width,
            TableRowsBefore: new List<double>(s.TableRowPositions),
            TableRowsAfter: new List<double>(s.TableRowPositions),
            TableColsBefore: new List<double>(s.TableColPositions),
            TableColsAfter: new List<double>(s.TableColPositions))).ToList();

    /// <summary>Finishes a transform drag (move/scale/rotate/table
    /// line): one undo unit when anything actually changed,
    /// including custom table line positions.</summary>
    private void FinishTransformDrag()
    {
        // Synchronous flush: deferred scale applied and final
        // visuals/selection state painted BEFORE the undo
        // snapshot below, exactly as the last per-sample paint
        // used to leave them.
        FlushTransformPaint();
        if (_transformBefore == null) return;
        var items = _transformBefore
            .Select(t => t with
            {
                After = ShapeGeometry.SnapshotPoints(t.Stroke),
                WidthAfter = t.Stroke.Width,
                TableRowsAfter = new List<double>(
                    t.Stroke.TableRowPositions),
                TableColsAfter = new List<double>(
                    t.Stroke.TableColPositions)
            })
            .Where(t => t.WidthBefore != t.WidthAfter ||
                        t.Before.Zip(t.After).Any(pair =>
                            pair.First.X != pair.Second.X ||
                            pair.First.Y != pair.Second.Y) ||
                        !(t.TableRowsBefore ?? new()).SequenceEqual(
                            t.TableRowsAfter ?? new()) ||
                        !(t.TableColsBefore ?? new()).SequenceEqual(
                            t.TableColsAfter ?? new()))
            .ToList();
        if (items.Count > 0) SelectionTransformed?.Invoke(items);
        else RefreshStrokeVisuals(
            _transformBefore.Select(t => t.Stroke), supersample: true);
        _transformBefore = null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        // Shared mouse id alternating between two fingers splits
        // into two pointers -> palm erase; the zigzag stroke is
        // discarded, never committed (v0.7.9).
        bool penMouseMove = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        if (!penMouseMove
            && e.LeftButton == MouseButtonState.Pressed
            && InkPointerMove("mouse", 0, e.GetPosition(this)))
        { e.Handled = true; return; }
        if (_pinchCandidate || _pinchActive
            || (_panOwner?.StartsWith("touch:") ?? false))
        { e.Handled = true; return; }
        if (_touchWriting)
        {
            // Fallback: touch adopted the stroke but touch moves
            // stopped arriving (board sends only promoted mouse
            // moves). After a short silence, mouse moves feed the
            // finger stroke so the middle path is never lost.
            if ((DateTime.UtcNow - _lastTouchMoveUtc).TotalMilliseconds > 120 &&
                e.LeftButton == MouseButtonState.Pressed)
                MoveTouchInk(e.GetPosition(this), 40, flavour: "mouse");
            e.Handled = true;
            return;
        }
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        if (Tool == ToolKind.Eraser && _drag == DragMode.Erase)
            _eraserPos = pos; // hover shows nothing
        if (GeometryMouseMove(pos, e.LeftButton == MouseButtonState.Pressed))
            return;

        switch (_drag)
        {
            case DragMode.PointerPan:
                // Pointer tool: horizontal swipe changes slide (right-to-left =
                // next, left-to-right = previous, one per swipe), vertical drag scrolls the
                // tall page. No click-zoom any more (teacher removed
                // it); toolbar / Ctrl+wheel zoom remain.
                if (!_pointerMoved && (pos - _downPos).Length > 5)
                { _pointerMoved = true; RaiseSlidingChanged(); }
                if (!_swipeFired)
                {
                    int dir = ChromeLogic.SwipeSlideDirection(
                        pos.X - _downPos.X, pos.Y - _downPos.Y,
                        (DateTime.UtcNow - _downAt).TotalMilliseconds);
                    if (dir != 0 && _swipeGate.TryFire(NowMs))
                    {
                        _swipeFired = true;
                        ViewOffset = ClampedOffset(_downOffset);
                        NotifyViewChanged();
                        PageChangeRequested?.Invoke(dir);
                        return;
                    }
                }
                if (_pointerMoved && !_swipeFired)
                    SetPanFromDrag(pos, horizontal: false);
                return;
            case DragMode.MiddlePan:
                if (!_pointerMoved && (pos - _downPos).Length > 5)
                { _pointerMoved = true; RaiseSlidingChanged(); }
                if (_pointerMoved) SetPanFromDrag(pos);
                return;
            case DragMode.RulerMove:
                _rulerCenter = new Point(pos.X - _rulerGrabOffset.X, pos.Y - _rulerGrabOffset.Y);
                InvalidateVisual();
                return;
            case DragMode.RulerRotate:
                _rulerAngleDeg = Math.Atan2(pos.Y - _rulerCenter.Y, pos.X - _rulerCenter.X) * 180 / Math.PI;
                InvalidateVisual();
                return;
            case DragMode.ProtractorMove:
                _protractorCenter = new Point(pos.X - _protractorGrabOffset.X, pos.Y - _protractorGrabOffset.Y);
                InvalidateVisual();
                return;
            case DragMode.Laser:
                if (e.LeftButton == MouseButtonState.Pressed) AddLaserPoint(pos);
                return;
            case DragMode.TableLine:
            case DragMode.SelectRect:
            case DragMode.SelectLasso:
            case DragMode.SelectRotate:
            case DragMode.SelectMove:
            case DragMode.SelectScale:
                // Shared coalesced path (raw/touch/mouse identical).
                SelectDragTo(pos);
                return;
            case DragMode.Shape:
                if (_liveStroke != null)
                    ShapeDragTo(pos, PressureOf(e));
                return;
            case DragMode.Draw:
                // Single-owner feed: promoted mouse duplicates of a
                // stylus/touch/raw-fed stroke drop out here, before
                // pressure/time (silence takeover inside).
                if (_liveStroke != null
                    && ClaimInkFeed(e.StylusDevice != null
                                        ? "stylus" : "mouse"))
                {
                    // Collect EVERY stylus sample since the last event
                    // (coalesced packets: boards report faster than
                    // mouse-move): denser points = smoother live curve,
                    // no faceting, no dropped fast-writing samples.
                    bool added = false;
                    var now = DateTime.UtcNow;
                    double elapsedMs = Math.Max(1.0,
                        (now - _lastInkAt).TotalMilliseconds);
                    if (e.StylusDevice != null && _snapSegment == null)
                    {
                        try
                        {
                            var packets = e.StylusDevice.GetStylusPoints(this);
                            double sampleMs = elapsedMs /
                                Math.Max(1, packets.Count);
                            foreach (var sp in packets)
                            {
                                var pp = ScreenToPage(new Point(sp.X, sp.Y));
                                var l = _liveStroke.Points[^1];
                                if (!InkDynamics.IsDuplicateSample(
                                        l.X, l.Y,
                                        _lastInkPagePos.X,
                                        _lastInkPagePos.Y, pp.X, pp.Y))
                                {
                                    double pressure = DynamicPressure(
                                        new InkPoint(pp.X, pp.Y),
                                        Math.Clamp(sp.PressureFactor, 0.05, 1.0),
                                        sampleMs);
                                    _liveStroke.Points.Add(InkSmoothing.FilterPoint(l,
                                        new InkPoint(pp.X, pp.Y, pressure), sampleMs));
                                    added = true;
                                }
                            }
                        }
                        catch { /* fall through to single point */ }
                    }
                    if (!added)
                    {
                        var effective = _snapSegment != null ? SnapToEdge(pos) : pos;
                        var p = ScreenToPage(effective);
                        var last = _liveStroke.Points[^1];
                        if (!InkDynamics.IsDuplicateSample(
                                last.X, last.Y,
                                _lastInkPagePos.X, _lastInkPagePos.Y,
                                p.X, p.Y))
                        {
                            double pressure = DynamicPressure(
                                new InkPoint(p.X, p.Y), PressureOf(e),
                                elapsedMs);
                            _liveStroke.Points.Add(_snapSegment != null
                                ? new InkPoint(p.X, p.Y, pressure)
                                : InkSmoothing.FilterPoint(last,
                                    new InkPoint(p.X, p.Y, pressure), elapsedMs));
                            added = true;
                        }
                    }
                    // Time advances only on an accepted sample:
                    // duplicates must not shrink the next interval.
                    if (added) _lastInkAt = now;
                    if (added) AppendLiveInk(); // O(1) slice, no redraw
                }
                return;
            case DragMode.Erase:
                EraseAt(pos); // drag active, button state unreliable on boards
                return;
        }
    }

    /// <summary>Drag-box end for shapes; Table keeps 4 corners.</summary>
    private void SetShapeEnd(InkPoint end)
    {
        if (_liveStroke == null || _liveStroke.Points.Count < 2) return;
        if (_liveStroke.Kind == ShapeKind.Table && _liveStroke.Points.Count >= 4)
        {
            var o = _liveStroke.Points[0];
            _liveStroke.Points[1] = new InkPoint(end.X, o.Y);
            _liveStroke.Points[2] = end;
            _liveStroke.Points[3] = new InkPoint(o.X, end.Y);
        }
        else _liveStroke.Points[1] = end;
    }

    /// <summary>Commits the live stroke (mouse, stylus or finger):
    /// smooths the stored path once, applies shape recognition /
    /// simplification, clears the incremental slices and hands the
    /// stroke to MainWindow. Screen, autosave and export then show
    /// the identical curve.</summary>
    private void FinishLiveStroke()
    {
        FlushLiveInk();
        _inkFeedOwner = null;
        if (_liveStroke == null) { ClearLiveInk(); return; }
        var stroke = _liveStroke;
        // Final stored points = the exact live curve samples the
        // teacher saw (emitted + pending + tip without prediction),
        // never a re-smoothed version: shape cannot change on lift.
        List<InkPoint>? finalSamples = null;
        if (_drag == DragMode.Draw && stroke.Kind == ShapeKind.Freehand
            && stroke.Points.Count > 1 && _liveTipCenter != null)
        {
            var raw = stroke.Points;
            var remaining = raw.Skip(Math.Max(1, _liveCurveIndex)).ToList();
            var tipStart = _liveFinalSamples.Count > 0
                ? _liveFinalSamples[^1] : raw[0];
            finalSamples = new List<InkPoint> { raw[0].Clone() };
            finalSamples.AddRange(_liveFinalSamples.Select(s => s.Clone()));
            finalSamples.AddRange(InkSmoothing.LiveTipSamples(
                tipStart, remaining, predicted: null));
        }
        if (_drag == DragMode.Shape)
            DiagnosticsLog.ShapeSession(
                stroke.Kind.ToString(), IntelligentShapes,
                _diagShapeSamples, _diagShapePaints,
                stroke.Points.Count, NowMs - _diagShapeStartMs);
        _liveStroke = null;
        ClearLiveInk();
        DrawLiveLayer(); // preview off: committed stroke replaces it
        bool bigEnough = stroke.Kind == ShapeKind.Freehand
            ? stroke.Points.Count > 0
            : ShapeGeometry.Bounds(stroke) is var b &&
              (b.MaxX - b.MinX > 2 || b.MaxY - b.MinY > 2);
        if (bigEnough)
        {
            if (_drag == DragMode.Shape && IntelligentShapes)
            {
                // Intelligent identification: rough shape snaps to
                // the perfect one; unrecognised ink stays freehand.
                if (ShapeRecognition.Recognize(stroke.Points) is { } rec)
                {
                    stroke.Kind = rec.Kind;
                    stroke.Points = new List<InkPoint> { rec.A, rec.B };
                }
                else
                {
                    stroke.Points = InkSmoothing.Smooth(stroke.Points);
                }
            }
            else if (stroke.Kind == ShapeKind.Polyline)
            {
                var simplified = ShapeRecognition.Simplify(
                    stroke.Points, epsilonPt: 2.5);
                if (simplified.Count >= 2) stroke.Points = simplified;
            }
            else if (stroke.Kind == ShapeKind.Curve)
            {
                stroke.Points = InkSmoothing.Smooth(stroke.Points);
            }
            else if (stroke.Kind == ShapeKind.Freehand)
            {
                if (finalSamples is { Count: >= 2 })
                    stroke.Points = finalSamples;
                // Single-point stroke stays a dot, never dropped.
            }
            if (stroke.Kind == ShapeKind.Freehand
                && stroke.Points.Count > 0)
            {
                // Width/pressure diagnostics (once per stroke):
                // chosen width vs laid width from stored pressure.
                double pSum = 0, pMin = 1, effSum = 0;
                foreach (var pt in stroke.Points)
                {
                    pSum += pt.P;
                    if (pt.P < pMin) pMin = pt.P;
                    effSum += stroke.PressureSensitive
                        ? stroke.Width * InkGeometry.WidthScale(
                              pt.P, stroke.Profile)
                        : stroke.Width;
                }
                int n = stroke.Points.Count;
                DiagnosticsLog.StrokeSession(
                    stroke.IsHighlighterInk ? "Highlighter"
                        : stroke.Pen.ToString(),
                    stroke.Width, effSum / n, pSum / n, pMin, n);
            }
            StrokeCompleted?.Invoke(stroke);
            // Shape stays selected until unselect: colour/thickness/
            // move/resize from the shape tool right away (priority).
            if (_drag == DragMode.Shape && stroke.IsShape)
                SetSelection(new[] { stroke });
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        bool penMouseUp = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        if (!penMouseUp && InkPointerUp("mouse", 0))
        { e.Handled = true; return; }
        // Duplicate-flavour lift during touch pan/pinch: never
        // release capture or pointer ownership from under it.
        if (_pinchCandidate || _pinchActive
            || (_panOwner?.StartsWith("touch:") ?? false))
        { e.Handled = true; return; }
        if (_touchWriting) { e.Handled = true; return; }
        base.OnMouseLeftButtonUp(e);
        var pos = e.GetPosition(this);
        // Final point at the lift position for every flavour
        // (touch already did this; mouse/stylus truncated the
        // tail on a fast lift).
        AddFinalMousePoint(pos, PressureOf(e));
        _releasingCapture = true;
        ReleaseMouseCapture();
        _releasingCapture = false;
        _swipeGate.Lift();
        if (GeometryMouseUp(pos))
        {
            e.Handled = true;
            return;
        }

        switch (_drag)
        {
            case DragMode.PointerPan:
                // Click does nothing now: pointer is for swiping slides
                // and scrolling; zoom lives on the toolbar/Ctrl+wheel.
                break;
            case DragMode.Draw:
            case DragMode.Shape:
                FinishLiveStroke();
                break;
            case DragMode.Erase:
                CommitEraseSession();
                InvalidateVisual(); // duster gone on lift
                break;
            case DragMode.SelectRect:
                CancelOverlayPaint();
                FinishRect();
                break;
            case DragMode.SelectLasso:
                CancelOverlayPaint();
                FinishLasso();
                break;
            case DragMode.SelectMove:
            case DragMode.SelectScale:
            case DragMode.SelectRotate:
            case DragMode.TableLine:
                FinishTransformDrag();
                InvalidateVisual();
                break;
        }
        _drag = DragMode.None;
        ReleasePan("mouse"); // flushes coalesced pan notify
        _pointerOwner.Release();
        RaiseSlidingChanged(); // slide ended: cursor back
        e.Handled = true;
    }

    /// <summary>Lift-position point for mouse/stylus drags:
    /// draw appends it, shape endpoint lands on it, eraser
    /// erases under it. No-op for other drags.</summary>
    private void AddFinalMousePoint(Point pos, double pressure)
    {
        if (_drag == DragMode.Erase) { EraseAt(pos); return; }
        if (_liveStroke == null) return;
        if (_drag == DragMode.Shape)
        {
            bool freePath = IntelligentShapes ||
                _liveStroke.Kind is ShapeKind.Polyline or ShapeKind.Curve;
            var p = ScreenToPage(pos);
            if (freePath)
            {
                var last = _liveStroke.Points[^1];
                if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) > 0.04)
                    _liveStroke.Points.Add(new InkPoint(p.X, p.Y, pressure));
            }
            else if (_liveStroke.Points.Count > 1)
            {
                var end = new InkPoint(p.X, p.Y);
                if (_liveStroke.Kind == ShapeKind.Square ||
                    (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                    end = ShapeGeometry.Constrain(
                        _liveStroke.Kind, _liveStroke.Points[0], end);
                SetShapeEnd(end);
            }
            return;
        }
        if (_drag != DragMode.Draw) return;
        var effective = _snapSegment != null ? SnapToEdge(pos) : pos;
        var page = ScreenToPage(effective);
        var lastPt = _liveStroke.Points[^1];
        if (Math.Abs(page.X - lastPt.X) + Math.Abs(page.Y - lastPt.Y) <= 0.04)
            return;
        double dyn = DynamicPressure(
            new InkPoint(page.X, page.Y), pressure,
            Math.Max(1.0, (DateTime.UtcNow - _lastInkAt).TotalMilliseconds));
        _liveStroke.Points.Add(_snapSegment != null
            ? new InkPoint(page.X, page.Y, dyn)
            : InkSmoothing.FilterPoint(lastPt,
                new InkPoint(page.X, page.Y, dyn)));
        AppendLiveInk();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        var pos = e.GetPosition(this);
        if (CancelCompass())
        {
            // Right-click cancels the compass: no ink, back to pen.
        }
        else if (Tool != ToolKind.Laser)
            RadialMenuRequested?.Invoke(pos); // Air Command-style quick menu
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton == MouseButton.Middle)
        {
            if (!ClaimPan("middle")) { e.Handled = true; return; }
            RaisePageInteraction();
            _drag = DragMode.MiddlePan;
            _pointerMoved = true;
            RaiseSlidingChanged();
            _downPos = e.GetPosition(this);
            _downOffset = ViewOffset;
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton == MouseButton.Middle)
        {
            if (_drag == DragMode.MiddlePan) _drag = DragMode.None;
            ReleasePan("middle");
            ReleaseMouseCapture();
            RaiseSlidingChanged();
            e.Handled = true;
        }
    }

    // ----- Wheel: scroll within page, slide change at the edge -----

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        bool ctrlWheel = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (!ctrlWheel)
        {
            _wheelSlideUntil = DateTime.UtcNow.AddMilliseconds(300);
            RaiseSlidingChanged();
        }
        var pos = e.GetPosition(this);
        bool ctrl = ctrlWheel;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (!ctrl && GeometryMouseWheel(pos, e.Delta, shift))
        {
            // geometry overlay rotated
        }
        else if (_rulerVisible && !ctrl && (InsideRulerBody(pos) || NearRulerRotateHandle(pos)))
        {
            _rulerAngleDeg += (e.Delta > 0 ? 2 : -2) * (shift ? 5 : 1);
            InvalidateVisual();
        }
        else if (ctrl)
        {
            ZoomAt(pos, e.Delta > 0 ? 1.12 : 1 / 1.12);
        }
        else if (shift)
        {
            RequestWheelPageChange(e.Delta < 0 ? 1 : -1); // Shift+wheel = direct slide change
        }
        else
        {
            double pageH = PageSizePt.Height * ViewScale;
            if (LockMode == MoveLock.Locked)
            {
                RequestWheelPageChange(e.Delta < 0 ? 1 : -1);
            }
            else if (pageH <= ActualHeight + 1)
            {
                // Whole page fits: wheel changes the slide directly.
                RequestWheelPageChange(e.Delta < 0 ? 1 : -1);
            }
            else
            {
                // Tall page (e.g. portrait A4 at Fit Width): wheel scrolls
                // through the page first, stopping exactly flush at the
                // top/bottom edge (zero blank); only the next notch at
                // the edge changes the slide.
                double maxY = 0;                               // top edge flush
                double minY = ActualHeight - pageH;            // bottom edge flush
                if (e.Delta < 0 && ViewOffset.Y <= minY + 0.5)
                {
                    RequestWheelPageChange(1);
                }
                else if (e.Delta > 0 && ViewOffset.Y >= maxY - 0.5)
                {
                    RequestWheelPageChange(-1);
                }
                else
                {
                    double newY = Math.Clamp(ViewOffset.Y + e.Delta, minY, maxY);
                    ViewOffset = ClampedOffset(new Point(ViewOffset.X, newY));
                    NotifyViewChanged();
                }
            }
        }
        e.Handled = true;
    }

    private void RequestWheelPageChange(int direction)
    {
        // Cooldown so one flick does not skip many slides.
        if ((DateTime.UtcNow - _lastWheelPageChange).TotalMilliseconds < 350) return;
        _lastWheelPageChange = DateTime.UtcNow;
        PageChangeRequested?.Invoke(direction);
    }

    // ----- Touch: the selected tool decides what one finger does.
    // Pen/highlighter/eraser + one finger WRITES (passive/silicone
    // stylus included — it reports as touch); Pointer + finger pans /
    // swipes slides; Select/Lasso edit. 2+ fingers / hand rub =
    // automatic eraser, lift = pen again. A resting palm while the
    // stylus writes is tracked only: no ink, no pan, no erase. -----

    private static double ContactSize(TouchEventArgs e, UIElement relativeTo)
    {
        try
        {
            var size = e.GetTouchPoint(relativeTo).Size;
            return Math.Max(size.Width, size.Height);
        }
        catch { return 0; } // board does not report contact size
    }

    /// <summary>One finger begins ink/erase with the selected tool,
    /// exactly like the stylus path (same stroke, same commit).</summary>
    private void BeginTouchInk(Point pos, double contactSize, int touchId,
                               string flavour = "touch")
    {
        _liveStrokeStartedUtc = DateTime.UtcNow;
        WritingStarted?.Invoke(this, EventArgs.Empty);
        _pointerOwner.TryClaim(PointerOwner.Touch);
        _touchWriting = true;
        _touchWritingId = touchId;
        _touchId = touchId;
        if (Tool == ToolKind.Stamp)
        {
            _touchWriting = false;
            _touchWritingId = null;
            PlaceStamp(pos);
            return;
        }
        if (Tool == ToolKind.Eraser)
        {
            _drag = DragMode.Erase;
            BeginEraseSession();
            EraseAt(pos);
            return;
        }
        // Pen (finger/stylus/mouse) always writes, even on a
        // table line; only Pointer grabs/slides a line.
        bool snapped = Tool == ToolKind.Pen && TryBeginEdgeSnap(pos);
        _snapSegment = snapped ? _snapSegment : null;
        _liveStroke = NewStroke(snapped ? SnapToEdge(pos) : pos,
                                InkDynamics.FingerPressure(contactSize));
        _drag = DragMode.Draw;
        BeginInkTracking(pos, flavour);
        BeginLiveInk();
    }

    private void MoveTouchInk(Point pos, double contactSize,
                              double? pressureOverride = null,
                              int packetCount = 1,
                              bool lastPacket = true,
                              string flavour = "touch")
    {
        if (_drag == DragMode.Erase)
        {
            EraseAt(pos);
            return;
        }
        if (_drag != DragMode.Draw || _liveStroke == null) return;
        if (_touchResumeGap)
        {
            _touchResumeGap = false;
            // Finger moved while a ghost/second contact suspended
            // writing: start a fresh stroke here instead of drawing
            // a straight chord across the gap. Small movement just
            // continues the same stroke.
            var lastScreen = PageToScreen(_liveStroke.Points[^1].X,
                                          _liveStroke.Points[^1].Y);
            if ((pos - lastScreen).Length > 24)
            {
                int id = _touchWritingId ?? PromotedFingerId;
                EndTouchInk();
                BeginTouchInk(pos, contactSize, id, flavour);
                return;
            }
        }
        // Single-owner feed + dedupe BEFORE pressure/time: a
        // duplicate flavour sample must not refresh _lastInkAt or
        // _lastInkPagePos, or the next real sample's full step
        // over a tiny interval reads as a speed spike and thins.
        if (!ClaimInkFeed(flavour)) return;
        var effective = _snapSegment != null ? SnapToEdge(pos) : pos;
        var target = ScreenToPage(effective);
        var last = _liveStroke.Points[^1];
        if (InkDynamics.IsDuplicateSample(
                last.X, last.Y,
                _lastInkPagePos.X, _lastInkPagePos.Y,
                target.X, target.Y))
            return;
        var now = DateTime.UtcNow;
        double elapsedMs = Math.Max(1.0,
            (now - _lastInkAt).TotalMilliseconds);
        if (lastPacket) _lastInkAt = now;
        double sampleMs = elapsedMs / Math.Max(1, packetCount);
        double pressure = DynamicPressure(
            new InkPoint(target.X, target.Y),
            pressureOverride ?? InkDynamics.FingerPressure(contactSize),
            sampleMs);
        // NO collinear subdivision: SegmentSamples curves between
        // real samples; fake straight points faceted every turn.
        var filtered = _snapSegment != null
            ? new InkPoint(target.X, target.Y, pressure)
            : InkSmoothing.FilterPoint(last,
                  new InkPoint(target.X, target.Y, pressure), sampleMs);
        if (Math.Abs(filtered.X - last.X) +
            Math.Abs(filtered.Y - last.Y) > 0.04)
            _liveStroke.Points.Add(filtered);
        AppendLiveInk(); // frame-coalesced render
    }

    private void EndTouchInk()
    {
        _inkFeedOwner = null;
        _touchWriting = false;
        _touchWritingId = null;
        _touchSuspended = false;
        _touchResumeGap = false;
        if (_pointerOwner.Owner == PointerOwner.Touch)
            _pointerOwner.Release();
        if (_drag == DragMode.Draw)
            FinishLiveStroke();
        else if (_drag == DragMode.Erase)
        {
            CommitEraseSession();
            InvalidateVisual();
        }
        _drag = DragMode.None;
        _snapSegment = null;
    }

    // ----- Raw WM_POINTER fast path (Note raw-touch method, own
    // code): Windows delivers WM_POINTER before WPF promotes the
    // contact to touch/stylus/mouse. A sole touch contact with an
    // ink tool starts ink at once; the WPF touch event that
    // follows adopts the stroke (existing adoption logic), so
    // palm/finger rules are unchanged. Raw updates feed the live
    // drag (ink, eraser, shape, selection, pan/file movement)
    // with every coalesced sample; the later WPF move for the
    // same position is filtered as a duplicate by the existing
    // distance/idempotence guards. Nothing is marked handled at
    // the window level, so toolbar/popovers keep working. -----
    private readonly HashSet<int> _rawPointersDown = new();
    private int? _rawWriterId;

    private bool BeginPointerPan(Point pos, string owner)
    {
        if (Tool != ToolKind.Pointer || PageSwapPending) return false;
        if (TryBeginShapeEdit(pos)) return true;
        if (!ClaimPan(owner)) return false;
        _drag = DragMode.PointerPan;
        _downPos = pos; _downOffset = ViewOffset;
        _pointerMoved = false; _downAt = DateTime.UtcNow;
        _swipeFired = false;
        return true;
    }

    public void RawPointerDown(int pointerId, bool isTouch, Point pos,
                               double contactSize)
    {
        bool otherDown = _rawPointersDown.Count > 0
            || _contacts.Count > 0 || _touchWriting;
        _rawPointersDown.Add(pointerId);
        // Stamp excluded: a raw start + WPF touch would place two.
        if (isTouch && !otherDown && _drag == DragMode.None
            && BeginPointerPan(pos, "mouse"))
        { RaisePageInteraction(); return; }
        bool inkTool = Tool is ToolKind.Pen or ToolKind.Highlighter
            or ToolKind.Eraser;
        if (!PerfPolicy.RawPointerMayStartInk(
                isTouch, inkTool, PageSwapPending,
                _drag != DragMode.None, otherDown, EyedropperArmed,
                ActiveGeoTool != GeoToolKind.None))
            return;
        RaisePageInteraction();
        _rawWriterId = pointerId;
        // Negative sentinel id: never collides with a WPF touch id;
        // adoption swaps in the real id when the touch event lands.
        BeginTouchInk(pos, contactSize, -1000 - pointerId,
                      flavour: "raw");
    }

    public void RawPointerMove(int pointerId, Point pos,
                               double contactSize,
                               int packetCount = 1,
                               bool lastPacket = true)
    {
        if (!_rawPointersDown.Contains(pointerId)) return;
        // Only the owning contact feeds the drag: a second
        // finger/palm/pen landing mid-drag must not hijack the
        // stroke, erase, shape or pan at its own position.
        if (_rawPointersDown.Count > 1
            && _rawWriterId != pointerId) return;
        switch (_drag)
        {
            case DragMode.Draw:
                if (_touchWriting)
                    MoveTouchInk(pos, contactSize,
                                 packetCount: packetCount,
                                 lastPacket: lastPacket,
                                 flavour: "raw");
                break;
            case DragMode.Erase:
                EraseAt(pos);
                break;
            case DragMode.Shape:
            case DragMode.SelectRect:
            case DragMode.SelectLasso:
            case DragMode.SelectMove:
            case DragMode.SelectScale:
            case DragMode.SelectRotate:
            case DragMode.TableLine:
                SelectDragTo(pos);
                break;
            case DragMode.PointerPan:
                if (!_swipeFired && _panOwner == "mouse")
                    SetPanFromDrag(pos, horizontal: false);
                break;
            case DragMode.MiddlePan:
                if (_panOwner == "middle") SetPanFromDrag(pos);
                break;
            case DragMode.Laser:
                AddLaserPoint(pos);
                break;
        }
    }

    public void RawPointerUp(int pointerId)
    {
        _rawPointersDown.Remove(pointerId);
        if (_rawWriterId == pointerId)
        {
            _rawWriterId = null;
            // Raw feed ended: the adopting touch flavour feeds
            // from its next move, no silence wait.
            ReleaseInkFeed("raw");
        }
        // Lift/commit stays on the WPF touch path (one commit,
        // palm bookkeeping intact); raw only starts/feeds.
    }

    protected override void OnTouchDown(TouchEventArgs e)
    {
        RaisePageInteraction();
        // Always track contacts, even while the stylus is down: if the
        // stylus lifts mid-rub the hand is already known. Handled=true
        // prevents mouse promotion; finger ink is handled explicitly
        // here so it can never double-draw through promotion.
        _inertiaTimer.Stop();
        // Fresh touch after a rub (v0.7.11): reset BEFORE tracking
        // so this finger is never rejected as a blob/second
        // contact against a phantom remainder — it writes on
        // this first touch, not the second. Same for a palm
        // silent >80 ms (missed lifts).
        if ((_inkPalmSuppressed && !_inkPalmActive)
            || ((_inkPalmActive || _palmActive)
                && _lastPalmActivityUtc != DateTime.MinValue
                && (DateTime.UtcNow - _lastPalmActivityUtc)
                    .TotalMilliseconds
                    >= InkPointerTracker.PalmStaleResetMs))
            ForceResetPalmState("fresh touch after palm erase");
        // Stale palmActive (missed lift): clean up before anything.
        if (_palmActive && PalmLogic.IsStale(_lastPalmActivityUtc,
                                             DateTime.UtcNow))
        {
            LogInput("stale palm cleanup", force: true);
            EndPalmErase();
            TrackTouchClear();
            _touchId = null;
        }
        var pos = e.GetTouchPoint(this).Position;
        // Stale contacts (missed TouchUp/Leave) made every new
        // finger a 'second contact' -> palm candidate -> no ink.
        if (_touches.Count > 0 && !_touchWriting && !_palmActive &&
            _drag == DragMode.None &&
            (DateTime.UtcNow - _lastTouchActivityUtc).TotalSeconds > 1.5)
        {
            LogInput($"pruning {_touches.Count} stale touches", force: true);
            TrackTouchClear();
            _palm.Lift();
            _touchId = null;
        }
        _lastTouchActivityUtc = DateTime.UtcNow;
        _lastTouchMoveUtc = DateTime.UtcNow;
        if (EyedropperArmed || IsEyedropperDuplicate(pos))
        {
            // Pick, or swallow the duplicate flavour of a tap that
            // already picked via stylus/mouse: never ink after it.
            TryEyedropperPick(pos);
            e.Handled = true;
            return;
        }
        double contactSize = ContactSize(e, this);
        // Ghost mirror of the writing finger: reject outright,
        // first finger keeps writing untouched. NOT for ink tools
        // (v0.7.12: 2 contacts inert, 3+ contacts = palm erase).
        if (_touchWriting && _touches.Count == 1
            && !PalmLogic.IsInkTool(Tool))
        {
            var first = _touches.Values.First().Pos;
            if (PalmLogic.IsMirrorGhost(first.X, first.Y, pos.X, pos.Y,
                                        ActualWidth, ActualHeight))
            {
                LogInput("mirror ghost rejected", force: true);
                e.Handled = true;
                return;
            }
        }
        // A touch that IS the writing finger (promoted-event
        // adoption) must never be rejected as a second contact.
        // ROOT CAUSE of "2/3 fingers write instead of erase"
        // (v0.7.7): adoption also fired for any NEW finger landing
        // within 90 DIP of the live stroke tip — exactly where a
        // hand lands to erase — removing the writer contact and
        // making the extra finger the writer, so the contact
        // count never reached 2/3. Adoption is now only possible
        // when no real writer contact is tracked (promoted event
        // arrived first / writer contact already gone); a new
        // finger beside a tracked writer is a new finger.
        bool writerTracked = _touchWritingId is int wid
            && wid != PromotedFingerId && _contacts.Contains(wid);
        bool adoptionCandidate =
            (_touchWriting && !writerTracked
                && (_touchWritingId == PromotedFingerId ||
                    _rawWriterId != null ||
                    TouchNearLiveStroke(pos)))
            || (!_touchWriting && _contacts.Count == 0 &&
                _drag is DragMode.Draw or DragMode.Erase &&
                _pointerOwner.Owner is PointerOwner.Mouse
                    or PointerOwner.Stylus &&
                Tool is ToolKind.Pen or ToolKind.Highlighter
                    or ToolKind.Eraser &&
                (!_realPenDown || TouchNearLiveStroke(pos)));
        if (adoptionCandidate && _touchWritingId is int oldWriterId
            && oldWriterId != e.TouchDevice.Id)
            TrackTouchRemove(oldWriterId); // board changed the id
        bool rejected = TrackTouchDown(
            e.TouchDevice.Id, pos, contactSize,
            adoptionCandidate ? null
                : _touchWriting ? _touchWritingId : null);
        e.TouchDevice.Capture(this);
        e.Handled = true;
        LogInput($"touchDown id={e.TouchDevice.Id} size={contactSize:0} pos={pos}" +
                 (rejected ? " REJECTED (first finger wins)" : ""),
                 force: true);
        // All-flavour pointer count decides (v0.7.9): a touch far
        // from a promoted-stylus/mouse writer is a second finger
        // (palm erase), never an adoption of that stroke. The
        // same finger's touch aliases near the writer and adopts.
        // Sole contact: start single-palm classification. An
        // adopted promoted stroke is an established writer and
        // locks at once — it can never switch to the duster.
        if (_contacts.Count == 1 && !rejected)
            FeedSinglePalm(e.TouchDevice.Id, pos, contactSize,
                           isDown: true,
                           writerAlreadyEstablished:
                               adoptionCandidate
                               || (_touchWriting
                                   && _touchWritingId
                                      == e.TouchDevice.Id));
        if (PinchDown("touch", e.TouchDevice.Id, pos)) return;
        if (InkPointerDown("touch", e.TouchDevice.Id, pos,
                           contactSize)) return;
        if (rejected)
        {
            // Inert for writing (first finger wins), but a
            // deliberate rub / third finger is a hand: the palm
            // machine must see ALL contacts or the duster can
            // never start (v0.7.7). Resting palm: no rub, no erase.
            TryStartPalmErase();
            return;
        }
        // Second contact while a transform/select/shape drag is
        // live (Select/Lasso/Shapes editing; Pointer pinch and
        // ink two-finger already returned above): finish the
        // transform / cancel the selection drag, and swallow this
        // contact — the first finger's remaining moves/lift are
        // inert because editing/touch-id are cleared.
        if (_touches.Count > 1 && _drag is DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectRotate
                or DragMode.TableLine or DragMode.SelectRect
                or DragMode.SelectLasso or DragMode.Shape)
        {
            EndDragForSecondFinger();
            e.Handled = true;
            return;
        }
        // Stroke already writing from this finger's promoted
        // stylus event: adopt the real touch id, never restart.
        if (_touchWriting && adoptionCandidate)
        {
            _touchWritingId = e.TouchDevice.Id;
            _touchId = e.TouchDevice.Id;
            _contacts.MarkEstablished(e.TouchDevice.Id);
            _realPenDown = false;
            _stylusDown = false;
            LogInput("touch adopted promoted-finger stroke", force: true);
            return;
        }

        // Race (v0.7.3): the finger's promoted mouse/stylus event
        // arrived BEFORE this touch event and already started the
        // stroke. Touch adopts it without restarting, so touch
        // moves supply the whole middle path (dot-line-dot fix
        // for the opposite event order too).
        if (!_touchWriting && adoptionCandidate)
        {
            _pointerOwner.AdoptByTouch();
            _realPenDown = false;
            _stylusDown = false;
            _touchWriting = true;
            _touchWritingId = e.TouchDevice.Id;
            _touchId = e.TouchDevice.Id;
            _contacts.MarkEstablished(e.TouchDevice.Id);
            LogInput("touch adopted promoted stroke");
            return;
        }

        // Resting palm/fingers while the stylus writes: track only.
        // No ink, no pan, no erase — the writing hand is safe.
        if (StylusWriting) return;
        // Laser: extra resting finger must not kill the first
        // finger's trail (it cleared _touchId and never resumed).
        if (Tool == ToolKind.Laser && _touchId != null &&
            e.TouchDevice.Id != _touchId) return;

        // Decisive rule (v0.7.8): a second contact with an ink
        // tool is palm erase at once (TryStartPalmErase commits
        // the current stroke first, never discards it).
        if (_touchWriting && _contacts.Count > 1)
            LogInput("extra contact: palm erase takes over",
                     force: true);

        if (TryStartPalmErase()) return;
        // Rub candidate forming blocks new ink/pan — except when
        // the only other contact is a rejected resting palm and
        // this is the single active finger: it writes, and its
        // moves still feed the palm machine for a proven rub.
        if ((_palm.IsCandidate || _contacts.Count > 1)
            && (_touchWriting || _touches.Count != 1))
        {
            // Rub candidate forming: stop panning and undo the small
            // pan the first finger made, so the page does not jump
            // while the teacher starts rubbing. (Only when a pan was
            // actually in progress — never restore a stale offset.)
            bool wasPanning = _touchId != null && !_touchWriting &&
                              !_touchEditing;
            if (_touchId is int panId) ReleasePan($"touch:{panId}");
            _touchId = null;
            _touchVelocity = new Vector(0, 0);
            if (wasPanning && ViewOffset != _touchStartOffset)
            {
                ViewOffset = _touchStartOffset;
                NotifyViewChanged();
            }
            return;
        }
        if (_touches.Count != 1) return;
        // Single pan owner: a touch landing during a mouse/middle
        // pan is tracked only (a second touch may still form a
        // pinch above, which takes the view over cleanly).
        if (_panOwner is "mouse" or "middle") return;

        var action = FingerLogic.Decide(Tool, _touches.Count,
                                        StylusWriting, PageSwapPending);
        if (action == FingerAction.Edit && Tool == ToolKind.Lasso)
        {
            WritingStarted?.Invoke(this, EventArgs.Empty);
            BeginLasso(pos);
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        if (Tool is ToolKind.Pointer or ToolKind.Select or ToolKind.Shapes
                && !PageSwapPending &&
                TryBeginShapeEdit(pos, shapesOnly: Tool == ToolKind.Shapes))
        {
            // Finger on a shape/table: select + move/resize/rotate.
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        // Selection everywhere by finger too: Select drags a box
        // (shapes, tables, ink alike), Shapes drags a new live
        // shape/table. Previously both fell through to pan, so on
        // the board selection/shape only appeared after release
        // via promoted mouse events.
        if (action == FingerAction.Edit && Tool == ToolKind.Select)
        {
            WritingStarted?.Invoke(this, EventArgs.Empty);
            BeginSelect(pos);
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        if (action == FingerAction.Edit && Tool == ToolKind.Shapes
            && ActiveGeoTool == GeoToolKind.None)
        {
            WritingStarted?.Invoke(this, EventArgs.Empty);
            BeginShapeDrag(pos);
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        if (action == FingerAction.Laser)
        {
            // Finger laser (v0.7.18): was falling through to pan,
            // so on the board the laser never showed.
            _touchId = e.TouchDevice.Id;
            AddLaserPoint(pos);
            return;
        }
        if (action == FingerAction.Ink &&
            ActiveGeoTool == GeoToolKind.None)
        {
            BeginTouchInk(pos, contactSize, e.TouchDevice.Id);
            return;
        }
        // Pointer (and shapes): one finger pans/swipes.
        if (!ClaimPan($"touch:{e.TouchDevice.Id}")) return;
        _touchId = e.TouchDevice.Id;
        _touchLast = pos;
        _touchStart = pos;
        _touchStartOffset = ViewOffset;
        _touchStartAt = DateTime.UtcNow;
        _touchSwipeFired = false;
        _touchLastAt = DateTime.UtcNow;
        _touchVelocity = new Vector(0, 0);
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        if (_contacts.IsRejected(e.TouchDevice.Id))
        {
            // Inert for writing/pan, but its movement is exactly
            // what proves a deliberate rub: feed the palm machine
            // (v0.7.7). A resting palm that does not rub with the
            // writer never erases; the stroke is untouched.
            var rp = e.GetTouchPoint(this).Position;
            TrackTouchMove(e.TouchDevice.Id, rp, ContactSize(e, this));
            _lastTouchActivityUtc = DateTime.UtcNow;
            if (PinchMove("touch", e.TouchDevice.Id, rp)) { }
            else if (InkPointerMove("touch", e.TouchDevice.Id, rp,
                                    ContactSize(e, this))) { }
            else if (_palmActive) PalmEraseStep();
            else TryStartPalmErase();
            e.Handled = true;
            return;
        }
        if (!_touches.ContainsKey(e.TouchDevice.Id))
        {
            // Board changed the contact id mid-stroke: adopt it as
            // the writing finger instead of dropping every move.
            if (_touchWriting && _touches.Count <= 1)
            {
                TrackTouchClear();
                _touchWritingId = e.TouchDevice.Id;
                _touchId = e.TouchDevice.Id;
            }
            else
            {
                base.OnTouchMove(e);
                return;
            }
        }
        var pos = e.GetTouchPoint(this).Position;
        double contactSize = ContactSize(e, this);
        TrackTouchMove(e.TouchDevice.Id, pos, contactSize);
        _lastTouchActivityUtc = DateTime.UtcNow;
        _lastTouchMoveUtc = DateTime.UtcNow;
        e.Handled = true;
        // Second finger by move (down suppressed): palm erase at
        // the centroid, never a second line (v0.7.9).
        if (PinchMove("touch", e.TouchDevice.Id, pos)) return;
        if (InkPointerMove("touch", e.TouchDevice.Id, pos,
                           contactSize)) return;

        // Single-palm proof on the sole contact: averaged large
        // size + rub travel. A contact the classifier is not
        // tracking (resumed remaining finger) begins here locked
        // as writer if it is already writing — never a switch.
        if (_contacts.Count == 1)
        {
            var spIntent = _singlePalm.ContactId == e.TouchDevice.Id
                ? FeedSinglePalm(e.TouchDevice.Id, pos, contactSize,
                                 isDown: false)
                : FeedSinglePalm(e.TouchDevice.Id, pos, contactSize,
                                 isDown: true,
                                 writerAlreadyEstablished:
                                     _touchWriting);
            if (spIntent == SinglePalmIntent.Palm && !_palmActive
                && TryStartPalmErase())
                return;
        }

        if (StylusWriting && !_touchWriting) return; // resting hand
        if (_touchEditing)
        {
            if (e.TouchDevice.Id == _touchId) SelectDragTo(pos);
            return;
        }
        if (_palmActive)
        {
            if (PalmLogic.IsStale(_lastPalmActivityUtc, DateTime.UtcNow))
            {
                EndPalmErase(force: true);
                _inkPointers.Clear();
                _inkPalmSuppressed = false;
                _inkTwoFingerInert = false;
                TrackTouchClear();
                TrackTouchMove(e.TouchDevice.Id, pos, contactSize);
                ResumeRemainingTouch();
                return;
            }
            PalmEraseStep(); return;
        }
        // First finger wins: writing continues with extra contacts
        // down; only a proven palm rub interrupts it.
        if (_touchWriting)
        {
            if (_contacts.Count > 1 && TryStartPalmErase()) return;
            if (e.TouchDevice.Id == _touchWritingId)
                MoveTouchInk(pos, contactSize);
            return;
        }
        if (Tool == ToolKind.Laser)
        {
            if (e.TouchDevice.Id == _touchId) AddLaserPoint(pos);
            return;
        }
        if (TryStartPalmErase()) return;
        if ((_palm.IsCandidate || _contacts.Count > 1)
            && _touches.Count != 1) return; // rub forming
        if (_touchId == null || e.TouchDevice.Id != _touchId) return;
        var now = DateTime.UtcNow;
        double dt = Math.Max(0.001, (now - _touchLastAt).TotalSeconds);
        var delta = pos - _touchLast;
        _touchVelocity = _touchVelocity * 0.6 + (delta / dt) * 0.4;
        _touchLast = pos;
        _touchLastAt = now;
        if (Tool == ToolKind.Pointer)
        {
            // Finger swipe with pointer tool changes slide, same rule
            // as mouse/stylus; vertical finger drag scrolls.
            if (!_touchSwipeFired)
            {
                int dir = ChromeLogic.SwipeSlideDirection(
                    pos.X - _touchStart.X, pos.Y - _touchStart.Y,
                    (now - _touchStartAt).TotalMilliseconds);
                if (dir != 0 && _swipeGate.TryFire(NowMs))
                {
                    _touchSwipeFired = true;
                    _touchVelocity = new Vector(0, 0);
                    PageChangeRequested?.Invoke(dir);
                    return;
                }
            }
            if (!_touchSwipeFired)
            {
                if (!_touchPanning && delta.Length > 1)
                { _touchPanning = true; RaiseSlidingChanged(); }
                ApplyPanDelta(0, delta.Y);
            }
            return;
        }
        if (!_touchPanning && delta.Length > 1)
        { _touchPanning = true; RaiseSlidingChanged(); }
        ApplyPanDelta(delta.X, delta.Y); // lock-aware: vertical-only in fullscreen
    }

    protected override void OnTouchLeave(TouchEventArgs e)
    {
        // Contact slid off / board cancelled it: same cleanup as
        // lift, so no stale contact blocks the next finger.
        LogInput($"touchLeave id={e.TouchDevice.Id}", force: true);
        OnTouchUp(e);
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        if (_contacts.Contains(e.TouchDevice.Id))
        {
            LogInput($"lostTouchCapture id={e.TouchDevice.Id}", force: true);
            OnTouchUp(e);
        }
        base.OnLostTouchCapture(e);
    }

    /// <summary>Back to exactly one contact after a second/ghost
    /// contact: that finger takes over without needing a fresh
    /// TouchDown (which will never come for a finger already down).
    /// Ink tools start writing at its current position; Pointer
    /// resumes panning from there.</summary>
    private void ResumeRemainingTouch()
    {
        // Remaining finger after a palm rub is inert until lift.
        if (_inkPalmSuppressed) return;
        if (_touches.Count != 1 || _palmActive || _touchWriting ||
            _touchEditing || StylusWriting || PageSwapPending) return;
        var (id, contact) = _touches.First();
        _palm.Reset();
        var action = FingerLogic.Decide(Tool, 1, StylusWriting,
                                        PageSwapPending);
        if (action == FingerAction.Ink && ActiveGeoTool == GeoToolKind.None)
        {
            LogInput($"touch resume remaining id={id}", force: true);
            BeginTouchInk(contact.Pos, contact.Size, id);
            return;
        }
        if (Tool == ToolKind.Laser)
        {
            _touchId = id;
            AddLaserPoint(contact.Pos);
            return;
        }
        if (Tool == ToolKind.Pointer)
        {
            if (!ClaimPan($"touch:{id}")) return;
            _touchId = id;
            _touchLast = contact.Pos;
            _touchStart = contact.Pos;
            _touchStartOffset = ViewOffset;
            _touchStartAt = DateTime.UtcNow;
            _touchLastAt = DateTime.UtcNow;
            _touchSwipeFired = false;
            _touchVelocity = new Vector(0, 0);
        }
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        _lastTouchActivityUtc = DateTime.UtcNow;
        // Single-palm contact lifting ends its erase session as
        // one undo (below-2 multi-contact rule must not strand
        // it); diagnostic summary logs candidate/palm contacts.
        if (_singlePalm.ContactId == e.TouchDevice.Id)
        {
            bool wasSinglePalm = _palmActive && _palm.IsSinglePalm
                                 && _contacts.Count <= 1;
            if (_singlePalm.EverCandidate
                || _singlePalm.Intent == SinglePalmIntent.Palm)
                LogInput("singlePalm up " + _singlePalm.Diagnostic(),
                         force: true);
            _singlePalm.End(e.TouchDevice.Id);
            if (wasSinglePalm) EndPalmErase(force: true);
        }
        if (PinchUp("touch", e.TouchDevice.Id))
        {
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            _swipeGate.Lift();
            e.Handled = true;
            return;
        }
        // Multi-pointer palm lift: ends below 3 pointers
        // as one undo; contact bookkeeping still cleaned here.
        if (InkPointerUp("touch", e.TouchDevice.Id))
        {
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            _swipeGate.Lift();
            e.Handled = true;
            return;
        }
        if (_contacts.IsRejected(e.TouchDevice.Id))
        {
            // Inert contact lifted: writing untouched, but if it
            // was part of an erasing hand the rub ends only when
            // EVERY contact has lifted (one undo unit).
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            if (_palmActive)
            {
                // Below 2 contacts the hand erase ends, unless the
                // remaining contact is the proven single palm.
                if (_contacts.Count < PalmLogic.RubContactCount
                    && !_palm.IsSinglePalm)
                    EndPalmErase();
                else PalmEraseStep();
            }
            e.Handled = true;
            return;
        }
        LogInput($"touchUp id={e.TouchDevice.Id}", force: true);
        _swipeGate.Lift();
        if (_touchEditing)
        {
            if (e.TouchDevice.Id != _touchId)
            {
                TrackTouchRemove(e.TouchDevice.Id);
                e.TouchDevice.Capture(null);
                e.Handled = true;
                return;
            }
            _touchEditing = false;
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            if (_drag == DragMode.Shape)
            {
                ShapeDragTo(e.GetTouchPoint(this).Position);
                FinishLiveStroke();
                _drag = DragMode.None;
            }
            else EndSelectDrag();
            _touchId = null;
            e.Handled = true;
            return;
        }
        if (_touchWriting && e.TouchDevice.Id == _touchWritingId)
        {
            // Final point at the lift position, path never truncated
            // (skipped while suspended: that point would chord).
            if (!_touchSuspended)
                MoveTouchInk(e.GetTouchPoint(this).Position,
                             ContactSize(e, this));
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            EndTouchInk(); // commit finger ink like stylus ink
            _touchId = null;
            if (_touches.Count == 0) _palm.Lift();
            else ResumeRemainingTouch(); // remaining finger writes on
            e.Handled = true;
            return;
        }
        bool wasPan = _touchId != null && e.TouchDevice.Id == _touchId;
        TrackTouchRemove(e.TouchDevice.Id);
        e.TouchDevice.Capture(null);
        if (_palmActive)
        {
            // Hand erase ends below 2 contacts; one undo unit.
            // Tool was never switched, so the pen is live again at
            // once. A proven single palm continues at 1 contact.
            if (_contacts.Count < PalmLogic.RubContactCount
                && !_palm.IsSinglePalm)
                EndPalmErase();
            else PalmEraseStep();
            e.Handled = true;
            return;
        }
        if (_touches.Count == 0) _palm.Lift(); // candidate dropped
        // Extra/ghost contact lifted: suspended writing resumes on
        // the original finger, gap-checked on its next move.
        if (_touchWriting && _touchSuspended && _touches.Count == 1)
        {
            _touchSuspended = false;
            _touchResumeGap = true;
            _palm.Reset();
            LogInput("touch writing resumed", force: true);
            e.Handled = true;
            return;
        }
        if (!wasPan)
        {
            ResumeRemainingTouch();
            e.Handled = true;
            return;
        }
        _touchId = null;
        _touchPanning = false;
        ReleasePan($"touch:{e.TouchDevice.Id}");
        if (_touchSwipeFired) _touchVelocity = new Vector(0, 0);
        if (_touchVelocity.Length > 60 && LockMode != MoveLock.Locked &&
            Tool == ToolKind.Pointer && ClaimPan("inertia"))
        {
            _inertiaVelocity = _touchVelocity;
            _inertiaTimer.Start();
        }
        RaiseSlidingChanged();
        e.Handled = true;
    }

    /// <summary>Starts palm erase if the current contacts look like a
    /// whole hand. Returns true when the gesture is now a duster.</summary>
    private bool TryStartPalmErase()
    {
        if (_palmActive) return true;
        // One contact writes, always — unless the classifier has
        // proven a rubbing palm (averaged size + travel, writer
        // locked out). Resting/flat single contacts never erase.
        if (_contacts.Count == 1
            && _singlePalm.Intent != SinglePalmIntent.Palm)
            return false;
        if (PageSwapPending) return false; // never erase the wrong page
        if (_contacts.Count == 0) return false;
        // ALL contacts, rejected-for-writing included: first
        // finger wins protects the stroke, it must not hide a
        // deliberate rub or a hand from the duster (v0.7.7).
        var all = _contacts.AllContacts;
        var (cx, cy, _) = PalmLogic.Centroid(
            all.Select(t => (t.X, t.Y)).ToList());
        // 3+ contacts erase immediately; 2 erase on rub proof;
        // 1 erases only as a proven single palm (above).
        var phase = _contacts.Count == 1
            ? _palm.ObserveSinglePalm(Tool, qualified: true,
                                      StylusWriting)
            : _palm.ObserveContacts(Tool,
                all.Select(t => (t.Id, t.X, t.Y, t.Size)).ToList(),
                StylusWriting);
        string sig = $"{Tool}|{_contacts.Count}|{phase}|{StylusWriting}" +
                     $"|{_singlePalm.Intent}";
        if (sig != _lastPalmLogSig)
        {
            _lastPalmLogSig = sig;
            LogInput($"palm check contacts={_contacts.Count} " +
                     $"active={_contacts.ActiveCount} phase={phase} " +
                     $"stylusWriting={StylusWriting}", force: true);
        }
        if (phase != PalmPhase.Erasing) return false;
        // Fingers landing together to rub: the young stroke is
        // stray ink, discard it. A long-established stroke the
        // teacher really wrote is committed first (v0.7.9).
        if (_touchWriting)
        {
            bool young = (DateTime.UtcNow - _liveStrokeStartedUtc)
                         .TotalMilliseconds < 1200;
            // Single palm: the stroke is tentative candidate ink
            // (an established writer could never qualify), so it
            // is always discarded, never committed under the rub.
            if (young || _contacts.Count == 1) CancelTouchInk();
            else EndTouchInk();
        }
        else if (_drag == DragMode.Draw)
        {
            // Audit fix: a mouse/stylus live stroke must not hang
            // through the erase session and commit on a later up.
            bool young = (DateTime.UtcNow - _liveStrokeStartedUtc)
                         .TotalMilliseconds < 1200;
            if (young) { _liveStroke = null; ClearLiveInk(); }
            else FinishLiveStroke();
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
        _inkTwoFingerInert = false;
        _touchId = null; // panning stops, duster takes over
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ArmPalmResetTimer(); // missed lifts reset by timeout
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        _palmPos = new Point(cx, cy); // rub path starts at the hand
        WritingStarted?.Invoke(this, EventArgs.Empty); // hide popovers/panel
        PalmEraseStep();
        return true;
    }

    private void PalmEraseStep()
    {
        if (!_palmActive) return;
        // Multi-pointer palm erases at the ink pointers' centroid
        // (fingers may have arrived as stylus/mouse, with no touch
        // contacts at all); touch palm uses the contacts.
        List<(double X, double Y)> points;
        double maxSize;
        if (_inkPalmActive && _inkPointers.Count > 0)
        {
            points = _inkPointers.Positions.ToList();
            maxSize = 40;
        }
        else
        {
            if (_contacts.Count == 0) return;
            var all = _contacts.AllContacts;
            points = all.Select(t => (t.X, t.Y)).ToList();
            maxSize = all.Max(t => t.Size);
        }
        _lastPalmActivityUtc = DateTime.UtcNow;
        var (cx, cy, spread) = PalmLogic.Centroid(points);
        var centre = new Point(cx, cy);
        if (points.Count == 2)
        {
            // Two fingers: erase under EACH finger at a fixed
            // radius, never one huge disc at the centroid —
            // fingers far apart cut everything between them.
            _palmRadius = PalmLogic.TwoFingerEraseRadiusDip;
            var nextLast = new List<Point>();
            foreach (var pt in points)
            {
                var pos = new Point(pt.X, pt.Y);
                // Segment from THIS finger's last position
                // (nearest match), so a fast rub has no gaps
                // and never a capsule across to the other finger.
                Point? last = null;
                double best = 160;
                foreach (var prev in _palmFingerLast)
                {
                    double d = (pos - prev).Length;
                    if (d < best) { best = d; last = prev; }
                }
                if (last is { } lp)
                {
                    _eraseLastScreen = lp;
                    _eraseLastPage = ScreenToPage(lp);
                    QueueErase(pos, _palmRadius, partial: true);
                }
                else
                    QueueErase(pos, _palmRadius, partial: true,
                               newPath: true);
                nextLast.Add(pos);
            }
            _palmFingerLast = nextLast;
            _eraseLastScreen = null;
            _eraseLastPage = null;
        }
        else
        {
            _palmRadius = PalmLogic.EraseRadius(spread, maxSize);
            // Hand rub is always partial (Note duster). The
            // capsule cut interpolates the rub path, so fast
            // rubs leave no gaps.
            QueueErase(centre, _palmRadius, partial: true);
        }
        _palmPos = centre;
        InvalidateVisual(); // duster feedback follows the hand
    }

    /// <summary>Ends the rub: everything erased becomes one undoable
    /// action (same event the eraser tool uses). A multi-pointer
    /// palm still holding 2+ pointers never ends from a stray
    /// touch-up of another flavour; only below-2 (InkPointerUp)
    /// or an explicit force (reset / real pen) ends it.</summary>
    private void EndPalmErase(bool force = false)
    {
        if (_inkPalmActive
            && _inkPointers.Count >= InkPointerTracker.PalmPointerCount
            && !force)
            return;
        bool wasErasing = _palmActive;
        _inkPalmActive = false;
        _palmFingerLast = new();
        _palm.Lift(); // pen tool was never switched: live again now
        if (!wasErasing) return;
        CommitEraseSession();
        InvalidateVisual();
    }

    private void DrawPalmFeedback(DrawingContext dc)
    {
        // Nothing on hover/select: a duster glyph only while the
        // hand is actively erasing, gone on lift.
        if (_palmActive)
            DusterGlyph.Draw(dc, _palmPos, _palmRadius);
        else if (_drag == DragMode.Erase && _eraserPos is { } pos)
            DusterGlyph.Draw(dc, pos, EraserRadiusDip);
    }

    // ----- Helpers -----

    private void AddLaserPoint(Point pos)
    {
        NoteInteraction(); // Linear page scaling while trail paints
        // Cap + spacing: a 1000 Hz mouse queued ~900 points per
        // trail, each repaint allocating a pen+brush per segment.
        if (_laser.Count > 0)
        {
            var last = _laser[^1].Pos;
            double dx = pos.X - last.X, dy = pos.Y - last.Y;
            if (dx * dx + dy * dy < 4) return; // < 2 DIP apart
        }
        _laser.Add((pos, DateTime.UtcNow));
        if (_laser.Count > 240) _laser.RemoveRange(0, _laser.Count - 240);
        if (!_laserTimer.IsEnabled) _laserTimer.Start();
        InvalidateVisual();
    }

    private Stroke NewStroke(Point screenPos, double pressure)
    {
        var p = ScreenToPage(screenPos);
        if (Tool == ToolKind.Highlighter)
        {
            return new Stroke
            {
                Color = HighlighterColor,
                Width = InkPalette.ClampHighlighterThickness(HighlighterThickness),
                Opacity = 0.45,
                IsHighlighter = true,
                PressureSensitive = false,
                Points = { new InkPoint(p.X, p.Y, pressure) }
            };
        }

        var (widthFactor, pressureSensitive) = PenTypeInfo.Of(CurrentPenType);
        return new Stroke
        {
            Color = CurrentColor,
            Width = CurrentThickness * widthFactor,
            Opacity = 1,
            PressureSensitive = pressureSensitive,
            Pen = CurrentPenType,
            Points = { new InkPoint(p.X, p.Y, pressure) }
        };
    }

    private const double EraserRadiusDip = 20;
    // Real-time eraser, background cutting (diagnostics-driven):
    // weak-PC log showed eraser queueMax=1, max slice 49 ms —
    // the queue never backlogged, so every sample cut
    // synchronously inside the input handler and one
    // indivisible chunk (clone a long stroke's survivors +
    // re-record its visual + rebuild the mask) stalled the
    // frame; the budget could not split it. Now the heavy
    // cutting (EraseSessionEngine: candidate grid, capsule
    // cuts, piece cloning/indexing) runs sequentially on a
    // background worker in exact chunk order — palm rub path/
    // radius and cut semantics unchanged — while the UI only:
    //   * enqueues the segment (cheap arithmetic),
    //   * mask-previews the pending path instantly (real-time
    //     visual erase feedback, dirty-region per-visual mask),
    //   * applies replacements + re-records dirty visuals in
    //     budgeted frame slices (EraseBudgetPolicy, ≤8 ms).
    // Undo/autosave bookkeeping still happens once, on lift,
    // after the worker drains and the UI has applied it all.
    private List<Stroke>? _eraseSnapshot;
    private readonly Dictionary<DrawingVisual, List<Stroke>> _visualMembers = new();
    private Point? _eraseLastScreen;
    // Last erase sample in PAGE coords, captured when the sample
    // arrived: queued chunks are page-space, so a pan/zoom while
    // the queue drains never moves a cut (or the next segment's
    // start) to a different part of the page.
    private Point? _eraseLastPage;
    private bool _eraseFrameHooked;
    private bool _eraseCommitPending;
    // Batched visual re-record + mask state.
    private readonly HashSet<DrawingVisual> _eraseDirtyVisualSet = new();
    private readonly List<DrawingVisual> _eraseDirtyVisuals = new();
    private double _eraseFrameIntervalMs = 16.7;
    private double _eraseLastFrameMs = double.NaN;
    private bool _eraseMaskShown;
    // Dirty-region mask: stroke visuals currently carrying the
    // preview mask (usually a handful near the pending path),
    // instead of the whole ink layer.
    private readonly HashSet<DrawingVisual> _eraseMaskedVisuals = new();
    private readonly HashSet<DrawingVisual> _maskVisualScratch = new();
    private (long First, long Last, int Count,
             double Scale, double PredX, double PredY,
             bool Clear) _eraseMaskSig;
    private Point? _eraseVelocityPos;
    private double _eraseVelocityAtMs;
    private Vector _eraseVelocity; // DIP per second, smoothed
    private readonly List<Point> _maskPoints = new();

    // ── Background erase worker ──────────────────────────────────
    private enum EraseJobKind { Begin, Segment, Adopt, ClearAll, Finalize, Barrier }
    private sealed record EraseJob(
        EraseJobKind Kind,
        List<Stroke>? Snapshot = null,
        (double Ax, double Ay, double Bx, double By, double Radius,
         bool Partial, double MaxChunk, double MergeTol) Segment = default,
        Stroke? Adopted = null,
        long Seq = 0,
        long Token = 0,
        TaskCompletionSource? Barrier = null);
    private enum EraseResultKind { BeginDone, ChunkDone, FinalData, Error }
    private sealed record EraseResult(
        EraseResultKind Kind,
        long Seq = 0,
        long Token = 0,
        List<EraseSessionEngine.Replacement>? Replacements = null,
        IReadOnlyDictionary<Stroke,
            (double MinX, double MinY, double MaxX, double MaxY)>?
            Bounds = null,
        (List<Stroke> Final, List<Stroke> Originals,
         List<Stroke> Replacements)? Final = null,
        Exception? Error = null);

    private System.Threading.Channels.Channel<EraseJob>? _eraseJobs;
    private readonly System.Collections.Concurrent
        .ConcurrentQueue<EraseResult> _eraseResults = new();
    // UI-side chunk staging for the mask: same chunking the
    // worker applies, so seqs line up (merged chunk = last seq).
    private readonly EraseWorkQueue _eraseQueue = new();
    private readonly List<EraseWorkQueue.Chunk> _erasePendingChunks = new();
    private long _eraseLastSeq;        // newest chunk seq enqueued
    private long _eraseAppliedSeq;     // newest chunk seq applied
    private long _eraseFlushedSeq;     // applied + visuals flushed
    private bool _eraseClearMask;      // clear-all pending: mask all
    private bool _eraseClearQueued;
    private bool _eraseFinalizeRequested;
    private long _eraseStateVersion; // bumped on adopt
    private (List<Stroke> Final, List<Stroke> Originals,
             List<Stroke> Replacements)? _eraseFinalData;
    private Exception? _eraseWorkerError;
    // Snapshot stroke -> its visual + bounds (mask targeting;
    // bounds computed by the worker, visual captured here).
    private readonly Dictionary<Stroke, DrawingVisual>
        _eraseVisualByStroke = new();
    private IReadOnlyDictionary<Stroke,
        (double MinX, double MinY, double MaxX, double MaxY)>?
        _eraseMaskBounds;
    private double _eraseMaskMaxHalfWidth;

    private void BeginEraseSession(bool partialOnly = false)
    {
        // A previous drag may still be draining after lift:
        // keep that session (one undo unit grows) instead of
        // snapshot-ing half-erased ink as a new original.
        if (_eraseSnapshot != null)
        {
            _eraseCommitPending = false;
            // Re-touch before a requested finalize landed:
            // its data is stale once new chunks queue (the
            // seq/token check on apply discards it).
            _eraseFinalData = null;
            return;
        }
        _eraseSnapshot = Strokes.ToList();
        _eraseLastScreen = null;
        _eraseLastPage = null;
        _eraseQueue.Clear();
        _eraseQueue.ResetSequence();
        _erasePendingChunks.Clear();
        _eraseLastSeq = 0;
        _eraseAppliedSeq = 0;
        _eraseFlushedSeq = 0;
        _eraseClearMask = false;
        _eraseClearQueued = false;
        _eraseCommitPending = false;
        _eraseFinalizeRequested = false;
        _eraseStateVersion = 0;
        _eraseFinalData = null;
        while (_eraseResults.TryDequeue(out _)) { }
        _eraseWorkerError = null;
        _eraseMaskBounds = null;
        _eraseVisualByStroke.Clear();
        _eraseMaskMaxHalfWidth = 0;
        _eraseVelocity = new Vector(0, 0);
        _eraseVelocityPos = null;
        foreach (var st in _eraseSnapshot)
        {
            _eraseMaskMaxHalfWidth = Math.Max(
                _eraseMaskMaxHalfWidth, st.Width / 2);
            if (_inkVisuals.TryGetValue(st, out var visual))
                _eraseVisualByStroke[st] = visual;
        }
        _eraseJobs = System.Threading.Channels.Channel
            .CreateUnbounded<EraseJob>();
        var jobs = _eraseJobs;
        var results = _eraseResults;
        _ = Task.Run(() => EraseWorkerLoop(jobs, results));
        jobs.Writer.TryWrite(new EraseJob(EraseJobKind.Begin,
                                          Snapshot: _eraseSnapshot));
    }

    /// <summary>Sequential background cutter: jobs in order,
    /// chunks merged under backlog exactly as the UI queue did.
    /// Never touches WPF; results go to the UI queue.</summary>
    private static void EraseWorkerLoop(
        System.Threading.Channels.Channel<EraseJob> jobs,
        System.Collections.Concurrent.ConcurrentQueue<EraseResult> results)
    {
        EraseSessionEngine? engine = null;
        var queue = new EraseWorkQueue();
        void CutQueued()
        {
            while (!queue.IsEmpty)
            {
                bool got = queue.Count >
                        EraseWorkQueue.MergeBacklogThreshold
                    ? queue.TryDequeueMerged(out var chunk)
                    : queue.TryDequeue(out chunk);
                if (!got) break;
                var reps = engine?.CutChunk(chunk)
                    ?? new List<EraseSessionEngine.Replacement>();
                results.Enqueue(new EraseResult(
                    EraseResultKind.ChunkDone, chunk.Seq, Replacements: reps));
            }
        }
        try
        {
            var reader = jobs.Reader;
            while (reader.WaitToReadAsync().AsTask()
                       .GetAwaiter().GetResult())
            {
                // Drain everything available so chunk merging
                // sees the real backlog; non-chunk jobs flush
                // queued cuts first (order is semantics: adopt/
                // clear/finalize must not jump the queue).
                while (reader.TryRead(out var job))
                {
                    switch (job.Kind)
                    {
                        case EraseJobKind.Begin:
                            engine = new EraseSessionEngine(
                                job.Snapshot ?? new List<Stroke>());
                            results.Enqueue(new EraseResult(
                                EraseResultKind.BeginDone,
                                Bounds: engine.SnapshotBounds));
                            break;
                        case EraseJobKind.Segment:
                            var s = job.Segment;
                            queue.EnqueueSegment(
                                s.Ax, s.Ay, s.Bx, s.By, s.Radius,
                                s.Partial, s.MaxChunk, s.MergeTol);
                            break;
                        case EraseJobKind.Adopt:
                            CutQueued();
                            if (job.Adopted != null)
                                engine?.Adopt(job.Adopted);
                            break;
                        case EraseJobKind.ClearAll:
                            CutQueued();
                            results.Enqueue(new EraseResult(
                                EraseResultKind.ChunkDone, job.Seq,
                                Replacements: engine?.ClearAll()
                                ?? new List<EraseSessionEngine
                                    .Replacement>()));
                            break;
                        case EraseJobKind.Finalize:
                            CutQueued();
                            results.Enqueue(new EraseResult(
                                EraseResultKind.FinalData,
                                Seq: job.Seq, Token: job.Token,
                                Final: engine?.ExpandFinal()));
                            break;
                        case EraseJobKind.Barrier:
                            CutQueued();
                            job.Barrier?.TrySetResult();
                            break;
                    }
                }
                CutQueued();
            }
        }
        catch (Exception ex)
        {
            // Never leave a synchronous flush waiting on a
            // barrier this worker will not reach.
            while (jobs.Reader.TryRead(out var pending))
                pending.Barrier?.TrySetResult();
            results.Enqueue(new EraseResult(
                EraseResultKind.Error, Error: ex));
        }
    }

    private void SendEraseJob(EraseJob job) =>
        _eraseJobs?.Writer.TryWrite(job);

    /// <summary>Apply one replacement to the visual bookkeeping
    /// (cheap; the visual re-record itself is budgeted).</summary>
    private void ApplyEraseReplacement(
        EraseSessionEngine.Replacement replacement)
    {
        var (old, pieces) = replacement;
        if (_selected.Remove(old)) InvalidateSelectionBounds();
        if (!_inkVisuals.TryGetValue(old, out var visual)) return;
        _inkVisuals.Remove(old);
        if (!_visualMembers.TryGetValue(visual, out var members))
            members = new List<Stroke> { old };
        members.Remove(old);
        members.AddRange(pieces);
        _visualMembers[visual] = members;
        foreach (var piece in pieces) _inkVisuals[piece] = visual;
        if (_eraseDirtyVisualSet.Add(visual))
            _eraseDirtyVisuals.Add(visual);
    }

    /// <summary>Drain worker results into the UI, budgeted:
    /// replacements applied in order until the slice budget is
    /// spent; the rest wait for the next frame (mask covers
    /// their path meanwhile). Returns true when a final-data
    /// result landed.</summary>
    private bool ApplyEraseResults(double budgetMs, Stopwatch sw)
    {
        bool finalLanded = false;
        while (_eraseResults.TryPeek(out var result))
        {
            // Always make progress on the first result; after
            // that the budget rules the slice.
            if (sw.Elapsed.TotalMilliseconds >= budgetMs &&
                result.Kind == EraseResultKind.ChunkDone)
                break;
            if (!_eraseResults.TryDequeue(out result)) break;
            switch (result.Kind)
            {
                case EraseResultKind.BeginDone:
                    _eraseMaskBounds = result.Bounds;
                    break;
                case EraseResultKind.ChunkDone:
                    if (result.Replacements != null)
                        foreach (var rep in result.Replacements)
                            ApplyEraseReplacement(rep);
                    _eraseAppliedSeq = Math.Max(
                        _eraseAppliedSeq, result.Seq);
                    if (_eraseClearQueued &&
                        result.Seq >= _eraseLastSeq)
                    {
                        _eraseClearQueued = false;
                        _eraseClearMask = false;
                    }
                    break;
                case EraseResultKind.FinalData:
                    // Stale if new chunks/adopted ink arrived
                    // after the finalize request (re-touch
                    // before it landed): discard, re-request
                    // at the next drain.
                    if (result.Seq == _eraseLastSeq &&
                        result.Token == _eraseStateVersion)
                    {
                        _eraseFinalData = result.Final;
                        finalLanded = true;
                    }
                    else
                        _eraseFinalizeRequested = false;
                    break;
                case EraseResultKind.Error:
                    _eraseWorkerError = result.Error;
                    ErrorLog.Append(result.Error!,
                        "PageCanvas erase worker");
                    break;
            }
        }
        return finalLanded;
    }

    /// <summary>Re-record dirty visuals, budgeted between
    /// visuals (at least one per slice so it always drains;
    /// a single huge stroke's geometry is atomic, but it no
    /// longer stacks with cutting + mask in one slice).</summary>
    private void FlushDirtyEraseVisuals(
        double budgetMs = double.MaxValue, Stopwatch? sw = null)
    {
        bool first = true;
        while (_eraseDirtyVisuals.Count > 0)
        {
            if (!first && sw != null &&
                sw.Elapsed.TotalMilliseconds >= budgetMs)
                return;
            first = false;
            var visual = _eraseDirtyVisuals[0];
            _eraseDirtyVisuals.RemoveAt(0);
            _eraseDirtyVisualSet.Remove(visual);
            // Re-recording replaces a supersampled bitmap visual
            // with fresh content: release its pixel budget so a
            // long erase session does not permanently shrink the
            // canvas budget.
            if (_visualPixels.Remove(visual, out long oldPixels))
                _inkBitmapPixels -= oldPixels;
            using var dc = visual.RenderOpen();
            if (_visualMembers.TryGetValue(visual, out var members))
                foreach (var member in members)
                    ExportService.DrawStrokeWpf(dc, member, 1.0);
        }
        _eraseFlushedSeq = Math.Max(_eraseFlushedSeq, _eraseAppliedSeq);
        PrunePendingEraseChunks();
    }

    private void PrunePendingEraseChunks()
    {
        int drop = 0;
        while (drop < _erasePendingChunks.Count &&
               _erasePendingChunks[drop].Seq <= _eraseFlushedSeq)
            drop++;
        if (drop > 0) _erasePendingChunks.RemoveRange(0, drop);
    }

    private bool EraseDrained =>
        _eraseAppliedSeq >= _eraseLastSeq &&
        _eraseResults.IsEmpty &&
        _eraseDirtyVisuals.Count == 0;

    /// <summary>Clear-all right now (toolbar tap): every stroke
    /// on the page removed as one undo unit.</summary>
    public void ClearAllInk()
    {
        if (_eraseSnapshot != null)
        {
            FlushEraseQueue();
            FinalizeEraseSession();
        }
        if (Strokes.Count == 0) return;
        var erased = Strokes.ToList();
        Strokes = Array.Empty<Stroke>();
        _selected.Clear();
        InvalidateSelectionBounds();
        _eraseDirtyVisuals.Clear(); _eraseDirtyVisualSet.Clear();
        ClearErasePreview();
        _eraseLastScreen = null;
        _eraseLastPage = null;
        MarkInkDirty();
        InvalidateVisual();
        StrokesErased?.Invoke(erased);
    }

    /// <summary>Queue an erase position: enqueue the segment
    /// for the background cutter (page coords captured NOW, so
    /// pan/zoom while draining never moves a cut) and let the
    /// frame handler mask-preview + apply. Input handling
    /// itself does no cutting, cloning or visual work.</summary>
    private void QueueErase(Point screenPos, double radiusDip, bool partial,
                            bool newPath = false)
    {
        if (_eraseSnapshot == null)
            BeginEraseSession(partialOnly: partial);
        NoteInteraction(); // erasing: Linear scaling until settled
        _eraserPos = screenPos;
        if (newPath)
        {
            // Separate erase path (second finger): never draw a
            // capsule from the other finger to this one.
            _eraseLastScreen = null;
            _eraseLastPage = null;
        }
        TrackEraseVelocity(screenPos);
        if (_eraseLastScreen is { } last && (screenPos - last).Length < 2)
            return; // coalesce tiny moves, coverage unchanged
        _eraseLastScreen = screenPos;
        var pagePos = ScreenToPage(screenPos);
        var fromPage = _eraseLastPage ?? pagePos;
        _eraseLastPage = pagePos;
        double scale = Math.Max(0.05, ViewScale);
        double radiusPage = partial
            ? radiusDip / scale
            : 12.0 / Math.Max(0.2, ViewScale);
        double maxChunk = EraseWorkQueue.MaxChunkLength / scale;
        double mergeTol = EraseWorkQueue.MergeDeviationTolerance / scale;
        // UI staging chunks mirror the worker's chunking for
        // the mask + seq accounting.
        _eraseQueue.EnqueueSegment(
            fromPage.X, fromPage.Y, pagePos.X, pagePos.Y,
            radiusPage, partial, maxChunk, mergeTol);
        while (_eraseQueue.TryDequeue(out var chunk))
        {
            _erasePendingChunks.Add(chunk);
            _eraseLastSeq = chunk.Seq;
        }
        SendEraseJob(new EraseJob(EraseJobKind.Segment,
            Segment: (fromPage.X, fromPage.Y, pagePos.X, pagePos.Y,
                      radiusPage, partial, maxChunk, mergeTol)));
        HookEraseFrame();
    }

    private void TrackEraseVelocity(Point screenPos)
    {
        double now = NowMs;
        if (_eraseVelocityPos is { } prev)
        {
            double dt = now - _eraseVelocityAtMs;
            if (dt is >= 1 and <= 120)
            {
                var instant = (screenPos - prev) * (1000.0 / dt);
                _eraseVelocity = _eraseVelocity * 0.45 + instant * 0.55;
            }
            else if (dt > 120)
                _eraseVelocity = new Vector(0, 0);
        }
        _eraseVelocityPos = screenPos;
        _eraseVelocityAtMs = now;
    }

    private void HookEraseFrame()
    {
        if (_eraseSnapshot == null) return;
        if (EraseDrained && !_eraseCommitPending &&
            _eraseFinalData == null)
        {
            ClearErasePreview();
            return;
        }
        if (_eraseFrameHooked) return;
        _eraseFrameHooked = true;
        CompositionTarget.Rendering += OnEraseFrame;
    }

    /// <summary>One UI erase slice per rendered frame, hard
    /// budgeted (≤8 ms): apply worker replacements, re-record
    /// dirty visuals, refresh the pending-path mask. The heavy
    /// cutting already happened on the background worker.</summary>
    private void OnEraseFrame(object? sender, EventArgs e)
    {
        if (e is RenderingEventArgs args)
        {
            double frameMs = args.RenderingTime.TotalMilliseconds;
            if (!double.IsNaN(_eraseLastFrameMs))
            {
                double interval = frameMs - _eraseLastFrameMs;
                if (interval is >= 4 and <= 100)
                    _eraseFrameIntervalMs =
                        _eraseFrameIntervalMs * 0.7 + interval * 0.3;
            }
            _eraseLastFrameMs = frameMs;
        }
        var sw = Stopwatch.StartNew();
        double budget = EraseBudgetPolicy.BudgetMs(
            _erasePendingChunks.Count, _eraseCommitPending,
            _eraseFrameIntervalMs,
            GraphicsInfo.Profile.EraseBudgetScale);
        ApplyEraseResults(budget, sw);
        FlushDirtyEraseVisuals(budget, sw);
        // Mask refresh only if the slice still has room (a
        // one-frame-stale mask still covers the pending path;
        // flushed ink already shows its cut).
        if (sw.Elapsed.TotalMilliseconds < budget * 0.6 || !_eraseMaskShown)
            UpdateErasePreview();
        if (_drag == DragMode.Erase || _palmActive)
            RefreshEraseOverlay();
        if (sw.Elapsed.TotalMilliseconds > 0)
            DiagnosticsLog.EraserProcessed(
                sw.Elapsed.TotalMilliseconds,
                _erasePendingChunks.Count);
        if (_eraseWorkerError != null)
        {
            // Cutting failed: keep the ink as-is (mask cleared,
            // no undo event) rather than finalizing a guess.
            FlushDirtyEraseVisuals();
            CompositionTarget.Rendering -= OnEraseFrame;
            _eraseFrameHooked = false;
            ClearErasePreview();
            EndEraseSessionState();
            return;
        }
        if (!EraseDrained) return;
        if (_eraseCommitPending && _eraseFinalData == null &&
            !_eraseFinalizeRequested)
        {
            _eraseFinalizeRequested = true;
            SendEraseJob(new EraseJob(EraseJobKind.Finalize,
                                      Seq: _eraseLastSeq,
                                      Token: _eraseStateVersion));
            return; // final data lands next frame(s)
        }
        CompositionTarget.Rendering -= OnEraseFrame;
        _eraseFrameHooked = false;
        ClearErasePreview();
        if (_eraseCommitPending) FinalizeEraseSession();
    }

    /// <summary>Eraser motion fast path: dirty stroke visuals
    /// and the mask already invalidate only their own bounds,
    /// so a whole-canvas InvalidateVisual per frame slice
    /// (page bitmap + every layer re-rasterised on weak PCs)
    /// was pure lag. Only the duster overlay needs refreshing;
    /// when selection/laser/geometry share the overlay, fall
    /// back to the full invalidate so nothing stale remains.</summary>
    private void RefreshEraseOverlay()
    {
        if (_selected.Count > 0 || _tableLine != null ||
            _laser.Count > 0 || _rulerVisible || _protractorVisible ||
            ActiveGeoTool != GeoToolKind.None)
        {
            InvalidateVisual();
            return;
        }
        using var dc = _overlayVisual.RenderOpen();
        DrawPalmFeedback(dc);
        _overlayDrawn = _palmActive || _drag == DragMode.Erase;
    }

    /// <summary>Predicted mask tip in screen DIP while the
    /// cutter is behind and the hand is still moving fast;
    /// null otherwise. Preview only — never queued, never cut.</summary>
    private Point? PredictedEraseTip()
    {
        if (_eraseLastScreen is not { } tip) return null;
        if (NowMs - _eraseVelocityAtMs > 60) return null;
        var (x, y) = ErasePrediction.PredictedTip(
            tip.X, tip.Y, _eraseVelocity.X, _eraseVelocity.Y);
        if (Math.Abs(x - tip.X) < 0.5 && Math.Abs(y - tip.Y) < 0.5)
            return null;
        return new Point(x, y);
    }

    /// <summary>Instant preview of the pending (not yet
    /// applied/flushed) path: an opacity mask hides ink along
    /// the full pending path right now, while background cuts
    /// and budgeted visual flushes catch up. One merged
    /// polyline per radius/mode run, rebuilt only when the
    /// pending signature changed.</summary>
    private void UpdateErasePreview()
    {
        if ((_erasePendingChunks.Count == 0 && !_eraseClearMask) ||
            PageSizePt.Width <= 0)
        {
            ClearErasePreview();
            return;
        }
        var predicted = PredictedEraseTip();
        var sig = (_erasePendingChunks.Count > 0
                       ? _erasePendingChunks[0].Seq : 0,
                   _eraseLastSeq, _erasePendingChunks.Count, ViewScale,
                   Math.Round((predicted?.X ?? -1) / 4),
                   Math.Round((predicted?.Y ?? -1) / 4),
                   _eraseClearMask);
        if (_eraseMaskShown && sig == _eraseMaskSig) return;
        _eraseMaskSig = sig;
        _eraseMaskShown = true;

        var pageRect = new Rect(0, 0, PageSizePt.Width, PageSizePt.Height);
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            Brushes.White, null, new RectangleGeometry(pageRect)));

        if (_eraseClearMask)
        {
            // Clear-all pending: hide the whole ink layer until
            // the removal is applied and flushed.
            group.Children.Add(new GeometryDrawing(
                Brushes.Black, null, new RectangleGeometry(pageRect)));
            group.Freeze();
            var clearBrush = new DrawingBrush(group)
            {
                Viewbox = pageRect, Viewport = pageRect,
                ViewboxUnits = BrushMappingMode.Absolute,
                ViewportUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.Fill, TileMode = TileMode.None
            };
            clearBrush.Freeze();
            foreach (var visual in _eraseMaskedVisuals)
                visual.OpacityMask = null;
            _eraseMaskedVisuals.Clear();
            _inkVisual.OpacityMask = clearBrush;
            return;
        }

        bool haveRun = false, runPartial = true;
        double runRadiusPage = 0;
        _maskPoints.Clear();
        double dirtyMinX = double.MaxValue, dirtyMinY = double.MaxValue;
        double dirtyMaxX = double.MinValue, dirtyMaxY = double.MinValue;
        double dirtyRadius = 0;

        void FlushRun()
        {
            if (_maskPoints.Count == 0) return;
            double radiusPage = runRadiusPage
                + 2.0 / Math.Max(0.05, ViewScale);
            dirtyRadius = Math.Max(dirtyRadius, radiusPage);
            var pen = new Pen(Brushes.Black, radiusPage * 2)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            pen.Freeze();
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(_maskPoints[0], false, false);
                if (_maskPoints.Count == 1)
                    ctx.LineTo(new Point(
                        _maskPoints[0].X + 0.01, _maskPoints[0].Y),
                        true, false);
                else
                    ctx.PolyLineTo(
                        _maskPoints.GetRange(1, _maskPoints.Count - 1),
                        true, false);
            }
            geometry.Freeze();
            group.Children.Add(new GeometryDrawing(null, pen, geometry));
            _maskPoints.Clear();
        }

        void AddMaskPoint(Point pg)
        {
            dirtyMinX = Math.Min(dirtyMinX, pg.X);
            dirtyMinY = Math.Min(dirtyMinY, pg.Y);
            dirtyMaxX = Math.Max(dirtyMaxX, pg.X);
            dirtyMaxY = Math.Max(dirtyMaxY, pg.Y);
            int n = _maskPoints.Count;
            if (n >= 2)
            {
                var a = _maskPoints[n - 2];
                var b = _maskPoints[n - 1];
                double vx = pg.X - a.X, vy = pg.Y - a.Y;
                double len = Math.Sqrt(vx * vx + vy * vy);
                double cross = Math.Abs(
                    (b.X - a.X) * vy - (b.Y - a.Y) * vx);
                double dot = (b.X - a.X) * vx + (b.Y - a.Y) * vy;
                if (len > 1e-9 && cross / len < 0.1 && dot > 0)
                {
                    _maskPoints[n - 1] = pg;
                    return;
                }
            }
            if (n == 0 ||
                Math.Abs(_maskPoints[n - 1].X - pg.X) > 1e-9 ||
                Math.Abs(_maskPoints[n - 1].Y - pg.Y) > 1e-9)
                _maskPoints.Add(pg);
        }

        void MaskChunk(EraseWorkQueue.Chunk chunk)
        {
            if (!haveRun || chunk.Partial != runPartial ||
                Math.Abs(chunk.Radius - runRadiusPage) > 0.01)
            {
                FlushRun();
                haveRun = true;
                runPartial = chunk.Partial;
                runRadiusPage = chunk.Radius;
                AddMaskPoint(new Point(chunk.Ax, chunk.Ay));
            }
            AddMaskPoint(new Point(chunk.Bx, chunk.By));
        }

        foreach (var chunk in _erasePendingChunks) MaskChunk(chunk);
        if (predicted is { } tip && haveRun && runPartial)
            AddMaskPoint(ScreenToPage(tip));
        FlushRun();
        group.Freeze();
        var brush = new DrawingBrush(group)
        {
            Viewbox = pageRect,
            Viewport = pageRect,
            ViewboxUnits = BrushMappingMode.Absolute,
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.Fill,
            TileMode = TileMode.None
        };
        brush.Freeze();
        ApplyEraseMask(brush,
            dirtyMinX - dirtyRadius, dirtyMinY - dirtyRadius,
            dirtyMaxX + dirtyRadius, dirtyMaxY + dirtyRadius);
    }

    /// <summary>Dirty-region mask: the preview brush goes only
    /// on stroke visuals whose snapshot bounds intersect the
    /// pending path's dirty rectangle, so WPF rasterises the
    /// mask over those visuals' bounds instead of the whole
    /// page. Bounds come from the background worker; until
    /// they land (first frames) or when a swipe dirties most
    /// of the layer, one whole-layer mask is used
    /// (EraseMaskPolicy). Ink written while draining is not in
    /// the snapshot and never masked, matching the cut.</summary>
    private void ApplyEraseMask(Brush brush,
        double minX, double minY, double maxX, double maxY)
    {
        _maskVisualScratch.Clear();
        if (_eraseMaskBounds != null && maxX >= minX && maxY >= minY)
        {
            double reach = _eraseMaskMaxHalfWidth + 1;
            foreach (var (st, b) in _eraseMaskBounds)
            {
                if (!EraseMaskPolicy.Intersects(
                        b.MinX, b.MinY, b.MaxX, b.MaxY,
                        minX - reach, minY - reach,
                        maxX + reach, maxY + reach))
                    continue;
                if (_eraseVisualByStroke.TryGetValue(st, out var visual))
                    _maskVisualScratch.Add(visual);
            }
        }
        double dirtyArea = Math.Max(0, maxX - minX) *
                           Math.Max(0, maxY - minY);
        double layerArea = PageSizePt.Width * PageSizePt.Height;
        if (_eraseMaskBounds == null ||
            !EraseMaskPolicy.UsePerVisualMask(
                _maskVisualScratch.Count, dirtyArea, layerArea))
        {
            foreach (var visual in _eraseMaskedVisuals)
                visual.OpacityMask = null;
            _eraseMaskedVisuals.Clear();
            _inkVisual.OpacityMask = brush;
            return;
        }
        _inkVisual.OpacityMask = null;
        foreach (var visual in _eraseMaskedVisuals)
            if (!_maskVisualScratch.Contains(visual))
                visual.OpacityMask = null;
        foreach (var visual in _maskVisualScratch)
            visual.OpacityMask = brush;
        _eraseMaskedVisuals.Clear();
        _eraseMaskedVisuals.UnionWith(_maskVisualScratch);
    }

    private void ClearErasePreview()
    {
        if (!_eraseMaskShown && _inkVisual.OpacityMask == null &&
            _eraseMaskedVisuals.Count == 0) return;
        _eraseMaskShown = false;
        _inkVisual.OpacityMask = null;
        foreach (var visual in _eraseMaskedVisuals)
            visual.OpacityMask = null;
        _eraseMaskedVisuals.Clear();
    }

    /// <summary>Drain everything now (page swap / clear-all /
    /// stroke-list replacement / export): wait for the
    /// background cutter, apply + flush all. Correctness over
    /// smoothness for these rare non-drag moments; the worker
    /// has usually already finished, so the wait is empty.</summary>
    private void FlushEraseQueue()
    {
        if (_eraseFrameHooked)
        {
            CompositionTarget.Rendering -= OnEraseFrame;
            _eraseFrameHooked = false;
        }
        if (_eraseSnapshot != null && _eraseJobs != null)
        {
            var barrier = new TaskCompletionSource();
            SendEraseJob(new EraseJob(EraseJobKind.Barrier,
                                      Barrier: barrier));
            barrier.Task.GetAwaiter().GetResult();
        }
        var sw = Stopwatch.StartNew();
        ApplyEraseResults(double.MaxValue, sw);
        FlushDirtyEraseVisuals();
        ClearErasePreview();
    }

    /// <summary>Export/close/save moments: drain any queued
    /// erase cuts and finalize the session so the host stroke
    /// list (undo/autosave/export) reflects the final ink, not
    /// the pre-erase state of a fast swipe.</summary>
    public void FlushEraseAndFinalize()
    {
        FlushEraseQueue();
        if (_eraseSnapshot != null) FinalizeEraseSession();
    }

    /// <summary>One undo unit for the whole erase drag/rub.
    /// Lifting the hand never freezes on the remainder: the
    /// frame handler drains apply/flush in budgeted slices,
    /// then finalizes (undo/autosave) when drained.</summary>
    private void CommitEraseSession()
    {
        _eraseLastScreen = null;
        _eraseLastPage = null;
        if (_eraseSnapshot == null) return;
        if (!EraseDrained || _eraseFinalData == null)
        {
            _eraseCommitPending = true;
            HookEraseFrame();
            return;
        }
        FinalizeEraseSession();
    }

    private void FinalizeEraseSession()
    {
        _eraseCommitPending = false;
        ClearErasePreview();
        if (_eraseSnapshot == null) return;
        if (_eraseFinalData == null)
        {
            // Synchronous path (page swap/export): ask the
            // worker for the final expansion and wait for it.
            FlushEraseQueue();
            if (_eraseFinalData == null && _eraseWorkerError == null)
            {
                SendEraseJob(new EraseJob(EraseJobKind.Finalize,
                                          Seq: _eraseLastSeq,
                                          Token: _eraseStateVersion));
                var barrier = new TaskCompletionSource();
                SendEraseJob(new EraseJob(EraseJobKind.Barrier,
                                          Barrier: barrier));
                barrier.Task.GetAwaiter().GetResult();
                var sw = Stopwatch.StartNew();
                ApplyEraseResults(double.MaxValue, sw);
                FlushDirtyEraseVisuals();
            }
        }
        if (_eraseFinalData is not { } data)
        {
            // Worker error: leave ink untouched, no undo event.
            EndEraseSessionState();
            InvalidateVisual();
            return;
        }
        var (final, originals, replacements) = data;
        Strokes = final;
        foreach (var piece in replacements)
            if (_inkVisuals.TryGetValue(piece, out var pv) &&
                (!_visualMembers.TryGetValue(pv, out var pm) ||
                 pm.Count <= 1))
                QueueSupersampleUpgrade(piece);
        EndEraseSessionState();
        if (originals.Count > 0)
        {
            if (replacements.Count > 0)
                StrokesReplaced?.Invoke(originals, replacements);
            else
                StrokesErased?.Invoke(originals);
        }
        InvalidateVisual();
    }

    private void EndEraseSessionState()
    {
        _eraseJobs?.Writer.TryComplete();
        _eraseJobs = null;
        _eraseSnapshot = null;
        _erasePendingChunks.Clear();
        _eraseQueue.Clear();
        _eraseVisualByStroke.Clear();
        _eraseMaskBounds = null;
        _eraseFinalData = null;
        _eraseFinalizeRequested = false;
        _eraseClearMask = false;
        _eraseClearQueued = false;
        _eraseLastScreen = null;
        _eraseLastPage = null;
    }

    /// <summary>Tap-to-place stamp: filled icon centred on the tap,
    /// pen colour, teacher-chosen size; every tap places one more.</summary>
    private void PlaceStamp(Point screenPos)
    {
        if (PageSwapPending) return;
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
        MarkInkDirty();
        InvalidateVisual();
    }

    private void EraseAt(Point screenPos)
    {
        _eraserPos = screenPos;
        DiagnosticsLog.EraserSample(_erasePendingChunks.Count);
        switch (EraserMode)
        {
            case EraserMode.ClearAll:
                if (_eraseSnapshot == null) BeginEraseSession();
                if (_eraseSnapshot!.Count == 0 || _eraseClearQueued)
                    return;
                _eraseClearQueued = true;
                _eraseClearMask = true;
                _eraseQueue.SkipSequence();
                _eraseLastSeq++;
                SendEraseJob(new EraseJob(EraseJobKind.ClearAll,
                                          Seq: _eraseLastSeq));
                HookEraseFrame();
                return;
            case EraserMode.Stroke:
                QueueErase(screenPos, EraserRadiusDip, partial: false);
                return;
            default:
                QueueErase(screenPos, EraserRadiusDip, partial: true);
                return;
        }
    }

}
