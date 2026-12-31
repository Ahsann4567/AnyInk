using System.IO;
using IOPath = System.IO.Path;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;
using AhsAnnotate.Foundation;

namespace AhsAnnotate;

/// <summary>
/// Transparent full-screen annotation overlay for bubble mode: draw over
/// a browser, video or any app. Ink lives in screen DIP coordinates and
/// survives minimize-to-bubble until cleared. Esc returns to the bubble;
/// ✕ returns to the AnyInk main window (document untouched).
/// </summary>
/// <summary>Annotated screenshot ready to insert as a slide: PNG
/// bytes for storage plus the captured bitmap itself, so the new
/// page displays instantly with no decode/render wait.</summary>
public sealed record ScreenshotInsert(
    byte[] PngBytes, int PixelWidth, int PixelHeight,
    BitmapSource Bitmap);

public partial class ScreenAnnotateWindow : Window
{
    // Foundation services (item 3), cached after first resolve.
    // This window itself stays in lazy AnyInk.ScreenUi.dll.
    private static ITouchPalmService? _palmSvc;
    private static ITouchPalmService PalmSvc =>
        _palmSvc ??= AnyInkServices.Resolve<ITouchPalmService>();
    private static IScreenAnnotateService? _screenSvc;
    private static IScreenAnnotateService ScreenSvc =>
        _screenSvc ??=
            AnyInkServices.Resolve<IScreenAnnotateService>();
    private static IExportService? _exportSvc;
    private static IExportService ExportSvc =>
        _exportSvc ??= AnyInkServices.Resolve<IExportService>();
    private static IDockService? _dockSvc;
    private static IDockService DockSvc =>
        _dockSvc ??= AnyInkServices.Resolve<IDockService>();
    private static IGraphicsService? _graphicsSvc;
    private static IGraphicsService GraphicsSvc =>
        _graphicsSvc ??=
            AnyInkServices.Resolve<IGraphicsService>();
    private static IGestureBlockService? _gestureSvc;
    private static IGestureBlockService GestureSvc =>
        _gestureSvc ??=
            AnyInkServices.Resolve<IGestureBlockService>();
    private static IDiagnosticsService? _diagSvc;
    private static IDiagnosticsService DiagSvc =>
        _diagSvc ??=
            AnyInkServices.Resolve<IDiagnosticsService>();
    private static IPluginModuleService? _pluginSvc;
    private static IPluginModuleService PluginSvc =>
        _pluginSvc ??=
            AnyInkServices.Resolve<IPluginModuleService>();

    /// <summary>Eraser module gate (audit fix): built-in
    /// default enabled until discovery completes.</summary>
    private static bool EraserModuleEnabled =>
        !PluginSvc.Discovered
        || PluginSvc.IsEnabled("anyink.eraser");

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Same all-gestures/feedback block as the main window.
        GestureSvc.ApplyEarly(
            (PresentationSource.FromVisual(this)
                as System.Windows.Interop.HwndSource)
                ?.Handle ?? IntPtr.Zero);
    }

    public bool AllowClose { get; set; }
    public event Action? MinimizeToBubbleRequested;
    public event Action? CloseToAppRequested;
    /// <summary>Annotated screenshot -> insert as page after the
    /// current slide. False when no document is open.</summary>
    public event Func<ScreenshotInsert, bool>? AddToSlidesRequested;
    /// <summary>Free-screenshot crop -> paste as a free-scale
    /// image annotation on the EXISTING slide. False when no
    /// document is open.</summary>
    public event Func<ScreenshotInsert, bool>? PasteToSlideRequested;
    /// <summary>Free-screenshot mode ended (cancel/copy/slide):
    /// the bubble may come back.</summary>
    public event Action? FreeShotEnded;

    // ----- Bubble panel API (points 4+5) -----
    // The bubble panel is the screen toolbar now: the overlay's
    // own bottom toolbar stays hidden in bubble mode, ink and
    // tools are driven from the panel beside the bubble.
    public string CurrentToolName => _tool.ToString().ToLowerInvariant();
    public void SetToolbarVisible(bool visible) =>
        OverlayToolbar.Visibility = visible
            ? Visibility.Visible : Visibility.Collapsed;
    public void SelectToolByName(string name)
    {
        SelectTool(name switch
        {
            "eraser" => OvTool.Eraser,
            "highlighter" => OvTool.Highlighter,
            "laser" => OvTool.Laser,
            "pointer" => OvTool.Pointer,
            _ => OvTool.Pen,
        });
    }
    public void SetColourHex(string hex)
    {
        if (_tool == OvTool.Highlighter) _highlighterColor = hex;
        else
        {
            _color = hex;
            if (_tool is OvTool.Pointer or OvTool.Eraser or OvTool.Laser)
                SelectTool(OvTool.Pen);
        }
        UpdateColorDots();
    }
    public void SetThicknessValue(double thickness)
    {
        _thickness = thickness;
        UpdateThicknessButtons();
    }
    public void UndoInk() => Undo();
    public void ClearInkPublic() => ClearInk();
    public void StartFreeScreenshot() => BeginFreeShot();
    public async Task AddSlideAsync() =>
        await CaptureAndUseAsync(addToSlides: true);

    /// <summary>
    /// Toolbar home for this showing. When the main window passes
    /// the centre its Screen button occupied when clicked (in this
    /// window's DIP coordinates) plus its responsive UI scale, the
    /// overlay toolbar is placed so THIS Screen button — same slot,
    /// same size, same glossy icon — sits exactly there: clicking
    /// Screen never makes the button jump or change, and clicking
    /// it again in the same spot returns. Without a captured centre
    /// (radial menu / collapsed pill entry) it falls back to flush
    /// bottom-centre like the main toolbar. Grip drag remains
    /// session-only and is reset on every showing.
    /// State indication is subtle only: a green edge + tint at the
    /// same 1px thickness — no scale-up, no label, no icon swap.
    /// </summary>
    public void ResetToolbarPosition(Point? screenButtonCentre = null,
                                     double uiScale = 1)
    {
        if (uiScale <= 0) uiScale = 1;
        OverlayToolbar.LayoutTransform = Math.Abs(uiScale - 1) < 0.001
            ? Transform.Identity
            : new ScaleTransform(uiScale, uiScale);
        OvScreenBtn.BorderBrush = new SolidColorBrush(
            Color.FromRgb(74, 222, 128)); // green edge: Screen is on
        OvScreenBtn.BorderThickness = new Thickness(1);
        OvScreenBtn.Background = new SolidColorBrush(
            Color.FromArgb(56, 34, 197, 94)); // subtle green tint

        // Reset EVERY placement input before measuring. The old
        // code measured with the previous showing's Margin still
        // set: DesiredSize includes margin, so each Screen toggle
        // measured a taller toolbar, clamped it higher, and the
        // dock rose a little more every time (board report).
        OverlayToolbar.Margin = new Thickness(0);
        OverlayToolbar.HorizontalAlignment = HorizontalAlignment.Left;
        OverlayToolbar.VerticalAlignment = VerticalAlignment.Top;
        if (screenButtonCentre is not { } centre)
        {
            // Flush bottom-centre exactly like the main toolbar:
            // no lift, so the bar never shifts on entering Screen.
            OverlayToolbar.HorizontalAlignment = HorizontalAlignment.Center;
            OverlayToolbar.VerticalAlignment = VerticalAlignment.Bottom;
            OverlayToolbar.Margin = new Thickness(0);
            return;
        }
        // Measure in DESIGN units (no LayoutTransform), then scale
        // the numbers once. Measuring under the transform and
        // multiplying again double-scaled the button centre, so
        // the dock landed with a gap under it instead of flush
        // like the main toolbar.
        OverlayToolbar.LayoutTransform = Transform.Identity;
        OverlayToolbar.Measure(new Size(double.PositiveInfinity,
                                        double.PositiveInfinity));
        Size designSize = OverlayToolbar.DesiredSize;
        OverlayToolbar.Arrange(new Rect(0, 0,
                                        designSize.Width,
                                        designSize.Height));
        Point btnTopLeft = OvScreenBtn
            .TransformToAncestor(OverlayToolbar)
            .Transform(new Point(0, 0));
        double btnCx = (btnTopLeft.X + OvScreenBtn.ActualWidth / 2) * uiScale;
        double btnCy = (btnTopLeft.Y + OvScreenBtn.ActualHeight / 2) * uiScale;
        OverlayToolbar.LayoutTransform = Math.Abs(uiScale - 1) < 0.001
            ? Transform.Identity
            : new ScaleTransform(uiScale, uiScale);
        double stageW = ActualWidth > 0 ? ActualWidth : Width;
        double stageH = ActualHeight > 0 ? ActualHeight : Height;
        var (x, y) = ChromeLogic.ToolbarMarginForButtonCentre(
            centre.X, centre.Y, btnCx, btnCy,
            designSize.Width * uiScale, designSize.Height * uiScale,
            stageW, stageH);
        // Exact alignment, no lift: Screen button centre stays
        // precisely where it was clicked, bar does not shift.
        OverlayToolbar.Margin = new Thickness(x, y, 0, 0);
        DiagSvc.Artefact(ToolArtefact.ScreenToolbarShown,
            $"margin={x:0},{y:0} scale={uiScale:0.00}");
    }

    /// <summary>One Win32 bounds commit for the overlay window
    /// (sequential Left/Top/Width/Height presented shifted frames).</summary>
    internal void SetBoundsAtomic(Rect dip)
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var (x, y, w, h) = FullscreenTransitionModule.PhysicalBounds(
                dip.Left, dip.Top, dip.Width, dip.Height,
                dpi.DpiScaleX, dpi.DpiScaleY);
            if (SetWindowPos(hwnd, new IntPtr(-1), x, y, w, h,
                    0x0020 | 0x0010 | 0x0100))
                return;
        }
        Left = dip.Left; Top = dip.Top;
        Width = dip.Width; Height = dip.Height;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
        int x, int y, int width, int height, uint flags);

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            CloseToAppRequested?.Invoke();
            return;
        }
        base.OnClosing(e);
    }

    private enum OvTool { Pointer, Pen, Highlighter, Eraser, Laser }

    private OvTool _tool = OvTool.Pen;
    private string _color = "#FFDC2626";
    private string _highlighterColor = "#FFFACC15";
    private double _thickness = InkPalette.PenThicknessDefault;

    private readonly List<(Button Button, string Color)> _colorDots = new();
    private readonly List<(Button Button, double Thickness)> _thicknessButtons = new();
    private static readonly string[] Palette =
        { "#FFDC2626", "#FF2563EB", "#FF16A34A", "#FFF97316", "#FF111827", "#FFFFFFFF", "#FFFACC15" };
    private static readonly double[] Thicknesses = InkPalette.PenThicknessPresets;

    // Undo entries: strokes added by an action, strokes removed by it.
    private readonly Stack<(List<Stroke> Added, List<Stroke> Removed)> _undo = new();

    private bool _drawing;
    private bool _laserActive;
    private bool _touchDrawing;
    private int? _touchDrawingId;
    private bool _touchResumeGap;
    private bool _erasing;
    // Erase drag = mask preview only; path cut once on lift.
    private List<Stroke>? _eraseSnapshot;
    private bool _commitEraseWhenDrained;
    private bool _stylusDown;
    // Active contacts only; _contacts classifies (established-
    // writer + blob-split rejection, stale pruning, v0.7.6) and
    // _touches is its synced active cache, same as PageCanvas.
    private readonly Dictionary<int, (Point Pos, double Size)> _touches = new();
    private readonly TouchContactTracker _contacts = new();
    private readonly PalmGestureMachine _palm = new();

    private void SyncActiveTouches()
    {
        _touches.Clear();
        foreach (var c in _contacts.ActiveContacts)
            _touches[c.Id] = (new Point(c.X, c.Y), c.Size);
    }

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
            _contacts.Down(id, pos.X, pos.Y, size, DateTime.UtcNow);
            if (_touchDrawing && id == _touchDrawingId)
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
    // ALL simultaneous ink pointers across flavours/ids (v0.7.9,
    // same as PageCanvas): each board finger arrives as its own
    // stylus/mouse pointer, not simultaneous touch contacts, so
    // 2/3 fingers drew 2/3 lines. Pen/highlighter: 2 ink
    // pointers inert, 3+ = palm erase, end below 3 (v0.7.12),
    // one undo; remaining finger inert until lift.
    private readonly InkPointerTracker _inkPointers = new();
    private bool _inkPalmActive;
    // Exactly two ink pointers (v0.7.12): inert pair, same rule
    // as PageCanvas — mistouch never erases, no double line,
    // third finger upgrades to hand erase, drop to one resets.
    private bool _inkTwoFingerInert;
    private bool _inkPalmSuppressed;
    private DateTime _inkPalmSuppressedSinceUtc = DateTime.MinValue;
    private DateTime _strokeStartedUtc = DateTime.MinValue;
    // Decisive palm reset (v0.7.10, same as PageCanvas): palm
    // erase must never stick as eraser after the hand lifts.
    // Aliased flavour lifts may never all arrive, so palm state
    // resets on all-lift, on a fresh single-finger down, and on
    // a short timeout — never only on tool tap.
    private readonly DispatcherTimer _palmResetTimer =
        new() { Interval = TimeSpan.FromMilliseconds(40) };

    private void ArmPalmResetTimer()
    {
        if (!_palmResetTimer.IsEnabled) _palmResetTimer.Start();
    }

    private void ForceResetPalmState(string reason,
                                     int? keepTouchId = null)
    {
        if (!_inkPalmActive && !_inkPalmSuppressed && !_palmActive
            && !_inkTwoFingerInert
            && _inkPointers.Count == 0) return;
        LogInkPointer($"palm force reset ({reason})");
        _palmResetTimer.Stop();
        if (_palmActive) EndPalm(force: true);
        _inkPalmActive = false;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        _inkPalmSuppressedSinceUtc = DateTime.MinValue;
        _inkPointers.Clear();
        _palm.Reset();
        if (keepTouchId is int keep)
        {
            foreach (var c in _contacts.AllContacts.ToList())
                if (c.Id != keep) _contacts.Remove(c.Id);
            SyncActiveTouches();
        }
        else TrackTouchClear();
        Ink.DusterCentre = null;
        Ink.InvalidateVisual();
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
    // Palm tracking in every overlay tool (Post16Fix6,
    // same rule as PageCanvas): Pointer/Eraser/Laser yield
    // to a proven palm; a lone finger proceeds as before.
    private bool InkToolActive => true;
    private static double NowMs => Environment.TickCount64;

    private void LogInkPointer(string what) =>
        DiagSvc.AppendInfo(
            $"overlay {what}: pointers={_inkPointers.Count}" +
            $"[{string.Join(",", _inkPointers.Keys)}] " +
            $"inkPalm={_inkPalmActive} suppressed={_inkPalmSuppressed} " +
            $"tool={_tool} contacts={_contacts.Count}", "Input");

    /// <summary>True = handled (palm/suppressed), do not write.</summary>
    private bool InkPointerDown(string source, int id, Point pos)
    {
        if (!InkToolActive) return false;
        // Fresh genuinely-new finger after the rub ended below
        // 2 pointers: reset and let it write (v0.7.10).
        // v0.7.11: ANY fresh down after the rub resets at once
        // (same key/spot included); a down after >80 ms of palm
        // silence is a new write after missed lifts.
        if ((_inkPalmSuppressed && !_inkPalmActive)
            || ((_inkPalmActive || _palmActive)
                && _lastPalmActivityUtc != DateTime.MinValue
                && (DateTime.UtcNow - _lastPalmActivityUtc)
                    .TotalMilliseconds
                    >= InkPointerTracker.PalmStaleResetMs))
            ForceResetPalmState("fresh down after palm erase",
                keepTouchId: source == "touch" ? id : null);
        if (!_inkPalmActive && !_inkPalmSuppressed && !_drawing
            && !_touchDrawing && !_palmActive && !_inkTwoFingerInert)
            _inkPointers.Clear(); // missed-lift self-heal
        var ev = _inkPointers.Down(source, id, pos.X, pos.Y, NowMs);
        LogInkPointer($"inkPointerDown {source}:{id} ev={ev} pos={pos}");
        if (_inkPointers.ClusterQualified(NowMs))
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

    /// <summary>Second finger (v0.7.12): commit the live stroke,
    /// then both fingers inert — no erase, no second line.
    /// Shared-id zigzag is discarded. Third finger = hand erase.</summary>
    private void EnterTwoFingerInert(bool discardZigzag)
    {
        if (_inkTwoFingerInert && !discardZigzag) return;
        LogInkPointer(
            $"twoFinger inert discardZigzag={discardZigzag}");
        // Two fingers never destroy writing (trial2).
        if (_touchDrawing || Ink.Current != null)
        {
            if (discardZigzag) CancelTouchStroke();
            else { _touchDrawing = false; _touchDrawingId = null; EndInput(); }
        }
        if (_erasing) { CommitErase(); _erasing = false; }
        _inkTwoFingerInert = true;
    }

    private bool InkPointerMove(string source, int id, Point pos)
    {
        if (!InkToolActive) return false;
        if (_inkPalmSuppressed && !_inkPalmActive)
        {
            ForceResetPalmState("suppressed remainder move");
            return true;
        }
        if (_inkPointers.Count == 0) return false;
        var ev = _inkPointers.Move(source, id, pos.X, pos.Y, NowMs);
        if (ev == InkPointerEvent.Split)
        {
            LogInkPointer($"inkPointerSplit {source}:{id}");
            if (_inkPointers.ClusterQualified(NowMs)) BeginInkPalm(alwaysDiscard: true);
            else EnterTwoFingerInert(discardZigzag: true);
            return true;
        }
        if (_inkPointers.ClusterQualified(NowMs))
        {
            if (_inkPalmActive) MovePalm();
            else BeginInkPalm(alwaysDiscard: false);
            return true;
        }
        if (_inkPalmActive && _inkPointers.Count >= 2)
        { MovePalm(); return true; } // hysteresis until lift
        if (_inkPointers.IsTwoFinger)
        {
            // Two fingers NEVER erase (2026-12-27).
            EnterTwoFingerInert(discardZigzag: false);
            return true;
        }
        return _inkPalmSuppressed || _inkTwoFingerInert;
    }

    private bool InkPointerUp(string source, int id)
    {
        if (!_inkPointers.Contains($"{source}:{id}")
            && !_inkPalmActive && !_inkPalmSuppressed
            && !_inkTwoFingerInert)
            return false;
        int remaining = _inkPointers.Up(source, id);
        LogInkPointer(
            $"inkPointerUp {source}:{id} remaining={remaining}");
        if (_inkPalmActive)
        {
            if (remaining < 2)
            {
                // Instant reset (v0.7.11, same as PageCanvas): no
                // suppressed window after a rub.
                _inkPalmSuppressed = true;
                _inkPalmSuppressedSinceUtc = DateTime.UtcNow;
                EndPalm(force: true); // one undo for the rub
                ForceResetPalmState("pointers below 3");
            }
            return true;
        }
        if (_inkTwoFingerInert)
        {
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

    private void BeginInkPalm(bool alwaysDiscard)
    {
        if (_inkPalmActive) { MovePalm(); return; }
        bool young = (DateTime.UtcNow - _strokeStartedUtc)
                     .TotalMilliseconds < 1200;
        LogInkPointer(
            $"inkPalm begin discard={alwaysDiscard || young} young={young}");
        // Young/zigzag stroke discarded, established committed.
        if (_touchDrawing || Ink.Current != null)
        {
            if (alwaysDiscard || young) CancelTouchStroke();
            else { _touchDrawing = false; _touchDrawingId = null; EndInput(); }
        }
        if (_erasing) { CommitErase(); _erasing = false; }
        _inkPalmActive = true;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        ArmPalmResetTimer();
        var (cx, cy, _) = _inkPointers.Centroid();
        _palm.Observe(PalmTool,
                      Math.Max(InkPointerTracker.PalmPointerCount,
                               _inkPointers.Count),
                      40, false, cx, cy);
        _eraseSnapshot ??= Ink.Strokes.ToList();
        Ink.EndEraseSegment();
        MovePalm(first: true);
    }

    private Point _palmLast;
    private DateTime _lastPalmActivityUtc = DateTime.MinValue;
    private string _lastPalmLogSig = "";
    private ToolKind PalmTool => _tool switch
    {
        OvTool.Pen => ToolKind.Pen,
        OvTool.Highlighter => ToolKind.Highlighter,
        OvTool.Eraser => ToolKind.Eraser,
        OvTool.Pointer => ToolKind.Pointer,
        _ => ToolKind.Laser,
    };

    private readonly DispatcherTimer _laserTimer;
    private readonly DispatcherTimer _statusTimer;

    private bool _toolbarDragging;
    private Point _toolbarDragStart;
    private Point _toolbarStartPos;
    private Point _gripTouchStart;
    private bool _dragFromGrip;
    private string? _dragKind;


    private Rect _lastOverlayExclusion = Rect.Empty;
    private void UpdateOverlayToolbarClip()
    {
        try
        {
            if (Ink == null || OverlayToolbar == null) return;
            Rect rect = Rect.Empty;
            if (OverlayToolbar.Visibility == Visibility.Visible
                && OverlayToolbar.ActualWidth > 0)
            {
                // Trial7: both corners transformed (scaled
                // origin + unscaled size = oversized hole).
                var tl = OverlayToolbar.TranslatePoint(
                    new Point(0, 0), Ink);
                var br = OverlayToolbar.TranslatePoint(
                    new Point(OverlayToolbar.ActualWidth,
                              OverlayToolbar.ActualHeight),
                    Ink);
                var (rx, ry, rw, rh) =
                    FullscreenTransitionModule
                        .TransformedRect(tl.X, tl.Y,
                                         br.X, br.Y);
                rect = new Rect(rx, ry, rw, rh);
            }
            if (rect == _lastOverlayExclusion) return;
            _lastOverlayExclusion = rect;
            if (rect.IsEmpty || Ink.ActualWidth <= 0)
            { Ink.Clip = null; return; }
            Ink.Clip = new CombinedGeometry(
                GeometryCombineMode.Exclude,
                new RectangleGeometry(new Rect(
                    0, 0, Ink.ActualWidth, Ink.ActualHeight)),
                new RectangleGeometry(rect));
        }
        catch { /* layout transient */ }
    }

    public ScreenAnnotateWindow()
    {
        InitializeComponent();
        LayoutUpdated += (_, _) => UpdateOverlayToolbarClip();
        // Weak PC: no shadow blur on the floating toolbar/status
        // pill (uncached BlurRadius-30/22 re-raster per move).
        if (!GraphicsSvc.Profile.ShadowsEnabled)
        {
            if (OverlayToolbar != null) OverlayToolbar.Effect = null;
            if (StatusPill != null) StatusPill.Effect = null;
        }
        // Same glossy 3D icons as the main toolbar, verbatim from
        // the shared factory (thin stroke icons read ancient).
        OvPointerBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("Pointer");
        OvPenBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("Fountain");
        OvHighlighterBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("Highlighter");
        OvEraserBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("EraserPartial");
        OvLaserBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("Laser");
        OvUndoBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("Undo");
        OvShotBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("Export");
        OvBubbleBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("Bubble");
        // Overlay collapse grip: same Screen bubble icon, icon only.
        var collapseIcon = Controls.ToolIconFactory.MakeGlossyToolIcon("Bubble");
        collapseIcon.HorizontalAlignment = HorizontalAlignment.Center;
        collapseIcon.VerticalAlignment = VerticalAlignment.Center;
        collapseIcon.IsHitTestVisible = false;
        OverlayGrip.Child = collapseIcon;
        OvCloseBtn.Content = Controls.ToolIconFactory.MakeGlossyToolIcon("Close");
        OvScreenBtn.Content = Controls.ToolIconFactory.MakeScreenIcon();
        // Non-tool buttons get the same hue chip as main toolbar.
        foreach (var b in new[] { OvUndoBtn, OvClearBtn, OvShotBtn,
                                  OvFreeShotBtn, OvSlideBtn, OvBubbleBtn, OvCloseBtn })
            SetActive(b, false);
        BuildColorAndThickness();
        Controls.PressOnce.Wire(OvUndoBtn); // one tap, one undo
        SelectTool(OvTool.Pen);
        Ink.EraseQueueDrained += () =>
        {
            if (_commitEraseWhenDrained)
            {
                _commitEraseWhenDrained = false;
                CommitErase();
            }
        };
        UpdateUndoButton();

        Ink.MouseLeftButtonDown += (_, e) =>
        {
            bool penMouse = e.StylusDevice?.TabletDevice?.Type
                == System.Windows.Input.TabletDeviceType.Stylus;
            if (!penMouse && InkPointerDown("mouse", 0,
                    e.GetPosition(Ink)))
            { e.Handled = true; return; }
            if (_stylusDown || _touches.Count > 0) return;
            BeginInput(e.GetPosition(Ink), 0.5);
            Ink.CaptureMouse();
            e.Handled = true;
        };
        Ink.MouseMove += (_, e) =>
        {
            bool penMouse = e.StylusDevice?.TabletDevice?.Type
                == System.Windows.Input.TabletDeviceType.Stylus;
            if (!penMouse
                && e.LeftButton == MouseButtonState.Pressed
                && InkPointerMove("mouse", 0, e.GetPosition(Ink)))
            { e.Handled = true; return; }
            if (_touchDrawing) return; // touch owns the stroke
            if (_drawing || _erasing || _tool == OvTool.Laser)
                MoveInput(e.GetPosition(Ink), 0.5);
        };
        Ink.MouseLeftButtonUp += (_, e) =>
        {
            bool penMouse = e.StylusDevice?.TabletDevice?.Type
                == System.Windows.Input.TabletDeviceType.Stylus;
            if (!penMouse && InkPointerUp("mouse", 0))
            { e.Handled = true; return; }
            if (_touchDrawing) { e.Handled = true; return; }
            EndInput();
            Ink.ReleaseMouseCapture();
            e.Handled = true;
        };

        Ink.StylusDown += (_, e) =>
        {
            bool isPen = e.StylusDevice?.TabletDevice?.Type
                == System.Windows.Input.TabletDeviceType.Stylus;
            // Second finger-as-stylus = palm erase (v0.7.9).
            if (!isPen && InkPointerDown("stylus",
                    e.StylusDevice?.Id ?? 0, e.GetPosition(Ink)))
            { e.Handled = true; return; }
            // Finger reported as stylus must not end its own stroke.
            if (_touchDrawing && !isPen)
            { e.Handled = true; return; }
            _stylusDown = true;
            if (_touchDrawing) { _touchDrawing = false; EndInput(); } // commit finger ink
            if (_palmActive) EndPalm(force: isPen);
            if (isPen)
            { _inkPointers.Clear(); _inkPalmSuppressed = false; _inkTwoFingerInert = false; }
            BeginInput(e.GetPosition(Ink), PressureOf(e));
            Ink.CaptureStylus();
            e.Handled = true;
        };
        Ink.StylusMove += (_, e) =>
        {
            bool isPen = e.StylusDevice?.TabletDevice?.Type
                == System.Windows.Input.TabletDeviceType.Stylus;
            if (!isPen && InkPointerMove("stylus",
                    e.StylusDevice?.Id ?? 0, e.GetPosition(Ink)))
            { e.Handled = true; return; }
            if (_stylusDown) MoveInput(e.GetPosition(Ink), PressureOf(e));
            e.Handled = true;
        };
        Ink.StylusUp += (_, e) =>
        {
            bool isPen = e.StylusDevice?.TabletDevice?.Type
                == System.Windows.Input.TabletDeviceType.Stylus;
            _stylusDown = false;
            if (!isPen && InkPointerUp("stylus",
                    e.StylusDevice?.Id ?? 0))
            { e.Handled = true; return; }
            EndInput();
            Ink.ReleaseStylusCapture();
            if (_touches.Count > 0) TryBeginPalm();
            e.Handled = true;
        };

        Ink.TouchDown += OnTouchDown;
        Ink.TouchMove += OnTouchMove;
        Ink.TouchUp += OnTouchUp;
        Ink.TouchLeave += OnTouchUp; // cancelled contact: same cleanup
        Ink.LostTouchCapture += (_, e) =>
        { if (_contacts.Contains(e.TouchDevice.Id)) OnTouchUp(Ink, e); };
        Ink.StylusLeave += (_, _) => { _stylusDown = false; };
        IsVisibleChanged += (_, _) =>
        { if (IsVisible) _shownAt = DateTime.UtcNow; };
        InitOverlayGuard(); // before touch-reset: logs contacts
        Deactivated += (_, _) => ResetTouchInput();

        // Drag the WHOLE toolbar (not only the bubble): on the
        // board the teacher grabs the bar itself; grip-only drag
        // read as "fixed, does not float". Buttons keep their
        // clicks; a tap on the dots still collapses to the bubble.
        // Mouse / touch / finger-as-stylus all take the same path,
        // with a kind guard so promoted mouse events cannot restart
        // (and freeze) a touch/stylus drag mid-move.
        OverlayToolbar!.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IsInButton(e.OriginalSource)) return;
            if (!BeginGripDrag(e.GetPosition(this),
                    IsInGrip(e.OriginalSource), "mouse")) return;
            OverlayToolbar.CaptureMouse();
            e.Handled = true;
        };
        OverlayToolbar.PreviewMouseMove += (_, e) =>
        {
            if (_toolbarDragging && _dragKind == "mouse")
                GripDragTo(e.GetPosition(this));
        };
        OverlayToolbar.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!_toolbarDragging || _dragKind != "mouse") return;
            EndGripDrag(e.GetPosition(this));
            OverlayToolbar.ReleaseMouseCapture();
            e.Handled = true;
        };
        OverlayToolbar.PreviewTouchDown += (_, e) =>
        {
            if (IsInButton(e.OriginalSource)) return;
            _gripTouchStart = e.GetTouchPoint(this).Position;
            if (!BeginGripDrag(_gripTouchStart,
                    IsInGrip(e.OriginalSource), "touch")) return;
            OverlayToolbar.CaptureTouch(e.TouchDevice);
            e.Handled = true;
        };
        OverlayToolbar.PreviewTouchMove += (_, e) =>
        {
            if (_toolbarDragging && _dragKind == "touch")
                GripDragTo(e.GetTouchPoint(this).Position);
            if (_dragKind == "touch") e.Handled = true;
        };
        OverlayToolbar.PreviewTouchUp += (_, e) =>
        {
            if (!_toolbarDragging || _dragKind != "touch") return;
            EndGripDrag(e.GetTouchPoint(this).Position);
            OverlayToolbar.ReleaseTouchCapture(e.TouchDevice);
            e.Handled = true;
        };
        OverlayToolbar.PreviewStylusDown += (_, e) =>
        {
            if (IsInButton(e.OriginalSource)) return;
            _gripTouchStart = e.GetPosition(this);
            if (!BeginGripDrag(_gripTouchStart,
                    IsInGrip(e.OriginalSource), "stylus")) return;
            OverlayToolbar.CaptureStylus();
            e.Handled = true;
        };
        OverlayToolbar.PreviewStylusMove += (_, e) =>
        {
            if (_toolbarDragging && _dragKind == "stylus")
                GripDragTo(e.GetPosition(this));
            if (_dragKind == "stylus") e.Handled = true;
        };
        OverlayToolbar.PreviewStylusUp += (_, e) =>
        {
            if (!_toolbarDragging || _dragKind != "stylus") return;
            EndGripDrag(e.GetPosition(this));
            OverlayToolbar.ReleaseStylusCapture();
            e.Handled = true;
        };

        _laserTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _laserTimer.Tick += (_, _) =>
        {
            long cutoff = Environment.TickCount64 - 950;
            if (Ink.LaserTrail.RemoveAll(t => t.Born < cutoff) > 0)
                Ink.InvalidateVisual();
            if (Ink.LaserTrail.Count == 0) _laserTimer.Stop();
        };

        _palmResetTimer.Tick += (_, _) => PalmResetTimerTick();
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusPill!.Visibility = Visibility.Collapsed;
        };
        WireFreeShotInput();
    }

    private bool IsInButton(object? source) => IsIn(source, typeof(Button));
    private bool IsInGrip(object? source)
    {
        var el = source as DependencyObject;
        while (el != null && el != OverlayToolbar)
        {
            if (el == OverlayGrip) return true;
            el = VisualTreeHelper.GetParent(el);
        }
        return false;
    }
    private bool IsIn(object? source, Type type)
    {
        var el = source as DependencyObject;
        while (el != null && el != OverlayToolbar)
        {
            if (type.IsInstanceOfType(el)) return true;
            el = VisualTreeHelper.GetParent(el);
        }
        return false;
    }

    private bool BeginGripDrag(Point start, bool fromGrip, string kind)
    {
        if (_toolbarDragging) return false; // promoted duplicate
        _toolbarDragging = true;
        _dragFromGrip = fromGrip;
        _dragKind = kind;
        _toolbarDragStart = start;
        _gripTouchStart = start;
        var pos = OverlayToolbar.TransformToAncestor(this).Transform(new Point(0, 0));
        _toolbarStartPos = pos;
        OverlayToolbar.HorizontalAlignment = HorizontalAlignment.Left;
        OverlayToolbar.VerticalAlignment = VerticalAlignment.Top;
        OverlayToolbar.Margin = new Thickness(pos.X, pos.Y, 0, 0);
        return true;
    }

    private void EndGripDrag(Point pos)
    {
        bool wasDragging = _toolbarDragging;
        bool fromGrip = _dragFromGrip;
        _toolbarDragging = false;
        _dragKind = null;
        _dragFromGrip = false;
        // Tap on the round bubble collapses to the side bubble;
        // a tap elsewhere on the bar does nothing (drag handle).
        if (wasDragging && fromGrip &&
            BubbleControlModule.TapCollapses(
                pos.X - _gripTouchStart.X, pos.Y - _gripTouchStart.Y))
        {
            DiagSvc.Artefact(
                ToolArtefact.BubbleControlTapped, "screen toolbar bubble");
            MinimizeToBubbleRequested?.Invoke();
        }
    }
    private void GripDragTo(Point pos)
    {
        // Real on-screen size from transform bounds. DesiredSize
        // includes the (large, alignment) margin and goes stale
        // after Margin changes, which clamped the drag wrong and
        // left the toolbar feeling fixed in place.
        var bounds = OverlayToolbar.TransformToAncestor(this)
            .TransformBounds(new Rect(OverlayToolbar.RenderSize));
        double tw = bounds.Width, th = bounds.Height;
        var (x, y) = ChromeLogic.ClampPosition(
            _toolbarStartPos.X + pos.X - _toolbarDragStart.X,
            _toolbarStartPos.Y + pos.Y - _toolbarDragStart.Y,
            tw, th, ActualWidth, ActualHeight);
        OverlayToolbar.Margin = new Thickness(x, y, 0, 0);
    }

    private static double PressureOf(StylusEventArgs e)
    {
        try
        {
            var points = e.GetStylusPoints(null);
            return points.Count > 0 ? Math.Clamp(points[0].PressureFactor, 0.05, 1) : 0.5;
        }
        catch { return 0.5; }
    }

    // ----- Tools / colours -----

    private void BuildColorAndThickness()
    {
        foreach (var colorHex in Palette)
        {
            string captured = colorHex;
            var ellipse = new Ellipse
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(3),
                Fill = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString(colorHex)),
                Stroke = new SolidColorBrush(Color.FromArgb(70, 0, 0, 0)),
                StrokeThickness = 1,
                Effect = GraphicsSvc.Profile.ShadowsEnabled
                    ? new System.Windows.Media.Effects.DropShadowEffect
                    {
                        BlurRadius = 5, ShadowDepth = 1.6,
                        Opacity = 0.5, Color = Colors.Black
                    }
                    : null,
            };
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["ToolButton"],
                Content = ellipse,
                // Colour buttons: no name label/tooltip.
            };
            button.Click += (_, _) =>
            {
                if (_tool == OvTool.Highlighter) _highlighterColor = captured;
                else
                {
                    _color = captured;
                    if (_tool is OvTool.Pointer or OvTool.Eraser or OvTool.Laser) SelectTool(OvTool.Pen);
                }
                UpdateColorDots();
            };
            _colorDots.Add((button, colorHex));
            OvColorPanel.Children.Add(button);
        }

        for (int i = 0; i < Thicknesses.Length; i++)
        {
            double thickness = Thicknesses[i];
            double captured = thickness;
            // Same readable dot sizes as the main front three.
            double dotSize = i switch { 0 => 11, 1 => 17, _ => 24 };
            var dot = new Ellipse
            {
                Width = dotSize,
                Height = dotSize,
                Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["ToolButton"],
                Tag = "Thickness",
                Content = dot,
                ToolTip = DockSvc.ThicknessLabel(thickness),
            };
            void Apply() { _thickness = captured; UpdateThicknessButtons(); }
            button.PreviewMouseLeftButtonDown += (_, e) => { Apply(); e.Handled = true; };
            button.PreviewTouchDown += (_, e) => { Apply(); e.Handled = true; };
            button.Click += (_, _) => Apply();
            _thicknessButtons.Add((button, thickness));
            OvThicknessPanel.Children.Add(button);
        }
        UpdateColorDots();
        UpdateThicknessButtons();
    }

    private void UpdateColorDots()
    {
        string current = _tool == OvTool.Highlighter ? _highlighterColor : _color;
        foreach (var (button, color) in _colorDots)
        {
            if (button.Content is Ellipse ellipse)
            {
                bool active = string.Equals(color, current, StringComparison.OrdinalIgnoreCase);
                ellipse.Stroke = active
                    ? Brushes.White
                    : new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));
                ellipse.StrokeThickness = active ? 2.4 : 1;
            }
        }
    }

    private void UpdateThicknessButtons()
    {
        foreach (var (button, thickness) in _thicknessButtons)
            SetActive(button, Math.Abs(thickness - _thickness) < 0.01);
    }

    private static void SetActive(Button? button, bool active) =>
        // Same colourful 3D chip + white-ring/scale selection as
        // the main bottom toolbar (v0.7.7).
        Controls.ToolIconFactory.SetToolButtonActive(button, active);

    private void SelectTool(OvTool tool)
    {
        if (tool == OvTool.Eraser && !EraserModuleEnabled)
            return;
        if (_tool != tool) ResetTouchInput();
        _tool = tool;
        Ink.Cursor = Cursors.Arrow; // visible unless actively writing
        SetActive(OvPointerBtn, tool == OvTool.Pointer);
        SetActive(OvPenBtn, tool == OvTool.Pen);
        SetActive(OvHighlighterBtn, tool == OvTool.Highlighter);
        SetActive(OvEraserBtn, tool == OvTool.Eraser);
        SetActive(OvLaserBtn, tool == OvTool.Laser);
        UpdateColorDots();
    }

    private void OvPointer_Click(object sender, RoutedEventArgs e) => SelectTool(OvTool.Pointer);
    private void OvPen_Click(object sender, RoutedEventArgs e) => SelectTool(OvTool.Pen);
    private void OvHighlighter_Click(object sender, RoutedEventArgs e) => SelectTool(OvTool.Highlighter);
    private void OvEraser_Click(object sender, RoutedEventArgs e) => SelectTool(OvTool.Eraser);
    private void OvLaser_Click(object sender, RoutedEventArgs e) => SelectTool(OvTool.Laser);
    private DateTime _shownAt = DateTime.MinValue;

    private void OvScreen_Click(object sender, RoutedEventArgs e)
    {
        // Ignore the entering press's release/promoted click: the
        // overlay Screen button sits exactly under the finger that
        // just pressed main Screen, so an immediate click here is
        // that same press, not a deliberate return.
        if ((DateTime.UtcNow - _shownAt).TotalMilliseconds < 500)
            return;
        CloseToAppRequested?.Invoke(); // Screen toggle off: return as-was
    }
    private void OvBubble_Click(object sender, RoutedEventArgs e)
    {
        DiagSvc.Artefact(
            ToolArtefact.BubbleControlTapped, "screen bubble button");
        MinimizeToBubbleRequested?.Invoke();
    }
    private void OvClose_Click(object sender, RoutedEventArgs e) => CloseToAppRequested?.Invoke();

    private void OvUndo_Click(object sender, RoutedEventArgs e) => Undo();
    private void OvClear_Click(object sender, RoutedEventArgs e) => ClearInk();
    private async void OvShot_Click(object sender, RoutedEventArgs e)
    {
        try { await CaptureAndUseAsync(addToSlides: false); }
        catch (Exception ex) { DiagSvc.AppendError(ex, "OvShot_Click"); }
    }
    private async void OvSlide_Click(object sender, RoutedEventArgs e)
    {
        try { await CaptureAndUseAsync(addToSlides: true); }
        catch (Exception ex) { DiagSvc.AppendError(ex, "OvSlide_Click"); }
    }

    private void UpdateUndoButton() => OvUndoBtn.IsEnabled = _undo.Count > 0;

    private void PushUndo(List<Stroke> added, List<Stroke> removed)
    {
        if (added.Count == 0 && removed.Count == 0) return;
        _undo.Push((added, removed));
        if (_undo.Count > 100)
        {
            var keep = _undo.Take(100).Reverse().ToList();
            _undo.Clear();
            foreach (var e in keep) _undo.Push(e);
        }
        UpdateUndoButton();
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        var (added, removed) = _undo.Pop();
        foreach (var s in added) Ink.Strokes.Remove(s);
        foreach (var s in removed)
            if (!Ink.Strokes.Contains(s)) Ink.Strokes.Add(s);
        Ink.InvalidateVisual();
        UpdateUndoButton();
    }

    private void ClearInk()
    {
        Ink.FlushEraseQueue();
        if (Ink.Strokes.Count == 0) return;
        var removed = Ink.Strokes.ToList();
        Ink.Strokes.Clear();
        PushUndo(new List<Stroke>(), removed);
        Ink.InvalidateVisual();
    }

    // ----- Drawing input -----

    private void BeginInput(Point pos, double pressure)
    {
        if (_tool == OvTool.Pointer) return; // mouse visible, no ink
        Ink.Cursor = Cursors.None; // hide only while writing
        switch (_tool)
        {
            case OvTool.Pen:
            case OvTool.Highlighter:
                _strokeStartedUtc = DateTime.UtcNow;
                _drawing = true;
                Ink.Current = new Stroke
                {
                    Color = _tool == OvTool.Highlighter ? AhsAnnotate.Models.HighlighterModule.VisibleColour(_highlighterColor) : _color,
                    Width = (_tool == OvTool.Highlighter ? _thickness * 4 : _thickness) * 1.25,
                    Opacity = _tool == OvTool.Highlighter ? AhsAnnotate.Models.HighlighterModule.Opacity : 1.0,
                    IsHighlighter = _tool == OvTool.Highlighter,
                    PressureSensitive = _tool == OvTool.Pen,
                    Points = new List<InkPoint> { new(pos.X, pos.Y, pressure) },
                };
                // Setting Current paints the first dot at once
                // (incremental live ink); no whole-overlay
                // InvalidateVisual per stroke/sample any more.
                break;
            case OvTool.Eraser:
                _erasing = true;
                _eraseSnapshot ??= Ink.Strokes.ToList(); Ink.EndEraseSegment();
                EraseAt(pos, 22);
                break;
            case OvTool.Laser:
                _laserActive = true;
                AddLaser(pos);
                break;
        }
    }

    private void MoveInput(Point pos, double pressure)
    {
        if (_drawing && Ink.Current != null)
        {
            var last = Ink.Current.Points[^1];
            double dx = pos.X - last.X, dy = pos.Y - last.Y;
            if (dx * dx + dy * dy < 0.04) return; // tiny strokes count
            // Filter jitter, subdivide fast gaps (touch reports few
            // samples): smooth curve, no faceting, no lag.
            var filtered = InkSmoothing.FilterPoint(
                last, new InkPoint(pos.X, pos.Y, pressure));
            foreach (var pt in InkDynamics.Subdivide(last, filtered, 3.0))
                Ink.Current.Points.Add(pt);
            // Frame-coalesced incremental live ink: prefix chunks
            // retained, only the bounded tip redraws next frame.
            Ink.NotifyLiveInkChanged();
        }
        else if (_erasing)
        {
            EraseAt(pos, 22);
        }
        // Explicit active flag, not Mouse.LeftButton: touch/stylus
        // suppress mouse promotion, so finger laser drew one dot.
        else if (_tool == OvTool.Laser && _laserActive)
        {
            AddLaser(pos);
        }
    }

    /// <summary>TS-12: end/commit any active stroke/erase
    /// before the overlay hides (minimise/exit), so no stroke
    /// resumes stale on re-show. Safe when idle (EndInput is
    /// a no-op then, apart from a repaint).</summary>
    public void FinishActiveInput() => EndInput();

    private void EndInput()
    {
        Ink.Cursor = Cursors.Arrow;
        if (_drawing && Ink.Current != null)
        {
            var finished = Ink.Current;
            Ink.Current = null;
            finished.Points = InkSmoothing.SmoothLive(finished.Points); // exact live curve
            Ink.Strokes.Add(finished);
            PushUndo(new List<Stroke> { finished }, new List<Stroke>());
            Ink.InvalidateVisual();
        }
        if (_erasing) CommitErase();
        Ink.DusterCentre = null; // gone on lift
        _drawing = false;
        _erasing = false;
        _laserActive = false;
        Ink.InvalidateVisual();
    }

    /// <summary>Partial erase: ink is cut for real under the hand,
    /// in real time (v0.6.4); undo snapshot taken at drag start.</summary>
    private void EraseAt(Point centre, double radius)
    {
        _eraseSnapshot ??= Ink.Strokes.ToList();
        Ink.DusterCentre = centre; // duster only while actively erasing
        Ink.DusterRadius = radius;
        Ink.PartialEraseSegment(centre, radius);
        Ink.InvalidateVisual();
    }

    /// <summary>Lift: one undo unit for the whole drag/rub.</summary>
    private void CommitErase()
    {
        Ink.EndEraseSegment();
        // Fast swipe still draining frame by frame: undo commit
        // waits for the queue, lifting never freezes.
        if (Ink.ErasePending)
        {
            _commitEraseWhenDrained = true;
            return;
        }
        if (_eraseSnapshot != null)
        {
            var now = new HashSet<Stroke>(Ink.Strokes);
            var before = new HashSet<Stroke>(_eraseSnapshot);
            var originals = _eraseSnapshot.Where(st => !now.Contains(st)).ToList();
            var replacements = Ink.Strokes.Where(st => !before.Contains(st)).ToList();
            PushUndo(replacements, originals);
            _eraseSnapshot = null;
        }
        Ink.InvalidateVisual();
    }

    private void AddLaser(Point pos)
    {
        Ink.LaserTrail.Add((pos, Environment.TickCount64));
        if (Ink.LaserTrail.Count > 240)
            Ink.LaserTrail.RemoveRange(0, Ink.LaserTrail.Count - 240);
        Ink.InvalidateVisual();
        if (!_laserTimer.IsEnabled) _laserTimer.Start();
    }

    // ----- Touch + palm erase -----

    // ----- Overlay fullscreen guard (v0.7.8) -----
    // Same OS-gesture problem as the main window: multi-finger
    // gestures can minimize/show-desktop over the overlay.
    // Window-level manipulation/stylus suppression + revert a
    // minimize + reassert topmost after palm deactivation.
    private Rect _overlayBounds;
    private bool _overlayGuardSuppress;

    private void InitOverlayGuard()
    {
        IsManipulationEnabled = false;
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
        ManipulationStarting += (_, e) =>
        {
            e.Cancel();
            e.Handled = true;
        };
        ManipulationDelta += (_, e) =>
        {
            e.Cancel();
            e.Handled = true;
        };
        ManipulationCompleted += (_, e) => e.Handled = true;
        Deactivated += (_, _) =>
        {
            DiagSvc.AppendInfo(
                $"overlay deactivated: state={WindowState} " +
                $"contacts={_contacts.Count} palmErasing={_palmActive} " +
                $"visible={IsVisible}", "Input");
            if (IsVisible && (_contacts.Count >= 2 || _palmActive))
                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsVisible || _overlayGuardSuppress) return;
                    Topmost = true;
                    Activate();
                }, System.Windows.Threading.DispatcherPriority.Background);
        };
        StateChanged += (_, _) =>
        {
            DiagSvc.AppendInfo(
                $"overlay stateChanged: state={WindowState} " +
                $"contacts={_contacts.Count} visible={IsVisible}",
                "Input");
            if (IsVisible && WindowState == WindowState.Minimized
                && !_overlayBounds.IsEmpty)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsVisible) return;
                    _overlayGuardSuppress = true;
                    try
                    {
                        WindowState = WindowState.Normal;
                        Left = _overlayBounds.Left;
                        Top = _overlayBounds.Top;
                        Width = _overlayBounds.Width;
                        Height = _overlayBounds.Height;
                        Topmost = true;
                    }
                    finally { _overlayGuardSuppress = false; }
                    Activate();
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
        };
        SizeChanged += (_, _) =>
        {
            if (IsVisible && WindowState == WindowState.Normal
                && Width > 0 && Height > 0 && !_overlayGuardSuppress)
                _overlayBounds = new Rect(Left, Top, Width, Height);
        };
    }

    /// <summary>Clear touch/palm/stylus state (deactivated, tool
    /// change): no phantom contact may block the next finger.</summary>
    private void ResetTouchInput()
    {
        if (_palmActive) EndPalm(force: true); else _palm.Reset();
        _palmResetTimer.Stop();
        _inkPointers.Clear();
        _inkPalmActive = false;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        _inkPalmSuppressedSinceUtc = DateTime.MinValue;
        // TS-12: tool switch / deactivation must end the MOUSE
        // stroke/erase too, not only the touch one — otherwise a
        // pen stroke started before the switch keeps inking (and
        // an erase keeps erasing) under the new tool, and the
        // laser trail keeps growing. EndInput commits the stroke
        // / erase exactly as lift would; the trail itself is
        // cleared so it does not linger under the new tool.
        if (_touchDrawing || _drawing || _erasing || _laserActive)
            EndInput();
        Ink.LaserTrail.Clear();
        _laserTimer.Stop();
        _touchDrawing = false;
        _touchDrawingId = null;
        _touchResumeGap = false;
        TrackTouchClear();
        _stylusDown = false;
        Ink.DusterCentre = null;
    }

    private void OnTouchDown(object? sender, TouchEventArgs e)
    {
        if (_tool == OvTool.Pointer) return;
        // Fresh touch after a rub resets before tracking (v0.7.11).
        if ((_inkPalmSuppressed && !_inkPalmActive)
            || ((_inkPalmActive || _palmActive)
                && _lastPalmActivityUtc != DateTime.MinValue
                && (DateTime.UtcNow - _lastPalmActivityUtc)
                    .TotalMilliseconds
                    >= InkPointerTracker.PalmStaleResetMs))
            ForceResetPalmState("fresh touch after palm erase");
        if (_palmActive && PalmLogic.IsStale(_lastPalmActivityUtc,
                                             DateTime.UtcNow))
        { EndPalm(); TrackTouchClear(); }
        var tp = e.GetTouchPoint(Ink);
        double size = Math.Max(tp.Size.Width, tp.Size.Height);
        // Mirror-ghost rejection NOT for ink tools (v0.7.8
        // v0.7.12: 2 contacts inert, 3+ = erase).
        if (_touchDrawing && _touches.Count == 1
            && !PalmLogic.IsInkTool(PalmTool))
        {
            var first = _touches.Values.First().Pos;
            if (PalmLogic.IsMirrorGhost(first.X, first.Y,
                    tp.Position.X, tp.Position.Y,
                    Ink.ActualWidth, Ink.ActualHeight))
            { e.Handled = true; return; } // ghost: first finger wins
        }
        bool rejected = TrackTouchDown(
            e.TouchDevice.Id, tp.Position, size,
            _touchDrawing ? _touchDrawingId : null);
        // PalmFormula owner lock on the overlay too.
        try { Ink.CaptureTouch(e.TouchDevice); } catch { }
        if (PalmSvc.IsBigTouch(
                Models.PalmFormulaPath.Wpf,
                tp.Size.Width, tp.Size.Height))
            DiagSvc.Log("palm-formula",
                $"screen wpfBigTouch id={e.TouchDevice.Id} " +
                $"w={tp.Size.Width:0} h={tp.Size.Height:0}");
        e.Handled = true; // no mouse promotion: we handle touch ourselves
        if (InkPointerDown("touch", e.TouchDevice.Id, tp.Position))
            return;
        if (rejected)
        {
            // Inert for drawing, but the palm machine must see it:
            // a deliberate rub / hand erases, a resting palm does
            // not (v0.7.7, same fix as the page canvas).
            TryBeginPalm();
            return;
        }

        // First finger wins: second contact ignored for writing.
        if (TryBeginPalm()) return;
        if ((_palm.IsCandidate || _contacts.Count > 1)
            && (_touchDrawing || _touches.Count != 1))
            return; // rub forming (single active + resting palm writes)
        if (_touches.Count == 1 && !_stylusDown)
        {
            _touchDrawing = true;
            _touchDrawingId = e.TouchDevice.Id;
            BeginInput(tp.Position,
                       InkDynamics.FingerPressure(size));
        }
    }

    private void OnTouchMove(object? sender, TouchEventArgs e)
    {
        var tp = e.GetTouchPoint(Ink);
        double size = Math.Max(tp.Size.Width, tp.Size.Height);
        if (_contacts.IsRejected(e.TouchDevice.Id))
        {
            TrackTouchMove(e.TouchDevice.Id, tp.Position, size);
            if (InkPointerMove("touch", e.TouchDevice.Id, tp.Position)) { }
            else if (_palmActive) MovePalm();
            else TryBeginPalm(); // rub proof; resting palm: no erase
            e.Handled = true;
            return; // inert contact: never draws
        }
        if (_contacts.Contains(e.TouchDevice.Id))
            TrackTouchMove(e.TouchDevice.Id, tp.Position, size);
        e.Handled = true;
        if (InkPointerMove("touch", e.TouchDevice.Id, tp.Position))
            return;

        if (_palmActive)
        {
            if (PalmLogic.IsStale(_lastPalmActivityUtc, DateTime.UtcNow))
            { EndPalm(force: true); _inkPointers.Clear(); _inkPalmSuppressed = false; _inkTwoFingerInert = false; TrackTouchClear(); TrackTouchMove(e.TouchDevice.Id, tp.Position, size); }
            else { MovePalm(); return; }
        }
        if (_touchDrawing && _contacts.Count > 1 && TryBeginPalm()) return;
        if (_touchDrawing && e.TouchDevice.Id == _touchDrawingId)
        {
            if (_touchResumeGap && Ink.Current != null &&
                Ink.Current.Points.Count > 0)
            {
                _touchResumeGap = false;
                var last = Ink.Current.Points[^1];
                double dx = tp.Position.X - last.X;
                double dy = tp.Position.Y - last.Y;
                if (dx * dx + dy * dy > 24 * 24)
                {
                    EndInput(); // commit, fresh stroke: no chord
                    _touchDrawing = true;
                    BeginInput(tp.Position,
                               InkDynamics.FingerPressure(size));
                    return;
                }
            }
            MoveInput(tp.Position, InkDynamics.FingerPressure(size));
            return;
        }
        if (TryBeginPalm()) return;
        if ((_palm.IsCandidate || _contacts.Count > 1)
            && _touches.Count != 1) return;
        if (_touches.Count == 1 && !_stylusDown)
            MoveInput(tp.Position, InkDynamics.FingerPressure(size));
    }

    private void OnTouchUp(object? sender, TouchEventArgs e)
    {
        if (InkPointerUp("touch", e.TouchDevice.Id))
        {
            TrackTouchRemove(e.TouchDevice.Id);
            e.Handled = true;
            return;
        }
        if (_contacts.IsRejected(e.TouchDevice.Id))
        {
            TrackTouchRemove(e.TouchDevice.Id);
            if (_palmActive)
            {
                if (_contacts.Count < 2)
                    EndPalm();
                else MovePalm();
            }
            e.Handled = true;
            return; // inert contact lifted: drawing untouched
        }
        bool wasDrawingFinger = _touchDrawing &&
                                e.TouchDevice.Id == _touchDrawingId;
        TrackTouchRemove(e.TouchDevice.Id);
        e.Handled = true;
        if (_palmActive)
        {
            // Below 3 contacts hand erase ends; pen live again.
            if (_contacts.Count < 2)
                EndPalm();
            else MovePalm();
            return;
        }
        if (_touches.Count == 0)
        {
            _palm.Lift(); _touchDrawing = false; _touchDrawingId = null;
            _touchResumeGap = false;
            EndInput();
            return;
        }
        if (_touches.Count == 1 && _tool != OvTool.Pointer && !_stylusDown)
        {
            var (id, contact) = _touches.First();
            _palm.Reset();
            if (_touchDrawing && !wasDrawingFinger)
            {
                // Ghost/extra lifted: original finger resumes.
                _touchResumeGap = true;
            }
            else if (!_touchDrawing || wasDrawingFinger)
            {
                // Remaining finger takes over without a fresh down.
                if (_touchDrawing) EndInput();
                _touchDrawing = true;
                _touchDrawingId = id;
                BeginInput(contact.Pos,
                           InkDynamics.FingerPressure(contact.Size));
            }
        }
    }

    /// <summary>Pen selected + 2-finger/hand rub = eraser; lift = pen.</summary>
    private bool TryBeginPalm()
    {
        if (_palmActive) return true;
        if (_contacts.Count == 0) return false;
        // ALL contacts incl. rejected-for-drawing (v0.7.7).
        var all = _contacts.AllContacts;
        bool stylusWriting = _stylusDown && !_touchDrawing
                             && (_drawing || _erasing);
        // v0.7.12: 3+ contacts erase immediately; 2 never erase.
        // BeginPalm commits/discards the current stroke first.
        var phase = _palm.ObserveContacts(PalmTool,
            all.Select(t => (t.Id, t.X, t.Y, t.Size)).ToList(),
            stylusWriting);
        string sig = $"{PalmTool}|{_contacts.Count}|{phase}|{stylusWriting}";
        if (sig != _lastPalmLogSig)
        {
            _lastPalmLogSig = sig;
            DiagSvc.AppendInfo(
                $"overlay palm check contacts={_contacts.Count} " +
                $"active={_contacts.ActiveCount} phase={phase} " +
                $"tool={PalmTool} stylusWriting={stylusWriting} " +
                $"touchDrawing={_touchDrawing}", "Input");
        }
        if (phase != PalmPhase.Erasing) return false;
        BeginPalm();
        return true;
    }

    /// <summary>Second contact landed while finger-writing: discard
    /// the partial stroke so the rub never commits stray ink.</summary>
    private void CancelTouchStroke()
    {
        _touchDrawing = false;
        _touchDrawingId = null;
        if (Ink.Current != null)
        {
            Ink.Current = null;
            _drawing = false;
            Ink.InvalidateVisual();
        }
        if (_erasing) { CommitErase(); _erasing = false; }
    }

    private void BeginPalm()
    {
        // Fingers landing together to rub: young stroke is stray
        // ink, discard it; established stroke committed (v0.7.9).
        bool young = (DateTime.UtcNow - _strokeStartedUtc)
                     .TotalMilliseconds < 1200;
        if ((_touchDrawing || Ink.Current != null) && young)
            CancelTouchStroke();
        else if (_touchDrawing || Ink.Current != null)
        {
            // Established stroke (touch or mouse) is committed,
            // never silently discarded (audit fix).
            _touchDrawing = false; _touchDrawingId = null; EndInput();
        }
        _inkTwoFingerInert = false;
        if (_erasing) { CommitErase(); _erasing = false; }
        _eraseSnapshot ??= Ink.Strokes.ToList(); Ink.EndEraseSegment();
        ArmPalmResetTimer(); // missed lifts reset by timeout
        MovePalm(first: true);
    }

    private void MovePalm(bool first = false)
    {
        List<(double X, double Y)> pts;
        double maxSize;
        if (_inkPalmActive && _inkPointers.Count > 0)
        {
            pts = _inkPointers.Positions.ToList();
            maxSize = 40;
        }
        else
        {
            if (_contacts.Count == 0) return;
            var all = _contacts.AllContacts;
            pts = all.Select(t => (t.X, t.Y)).ToList();
            maxSize = all.Max(t => t.Size);
        }
        _lastPalmActivityUtc = DateTime.UtcNow;
        var (cx, cy, spread) = PalmLogic.Centroid(pts);
        double radius = PalmLogic.EraseRadius(spread, maxSize);
        var centre = new Point(cx, cy);

        // Interpolate along the rub path so fast rubs leave no gaps.
        if (!first)
        {
            double dist = Math.Sqrt(Math.Pow(centre.X - _palmLast.X, 2) +
                                    Math.Pow(centre.Y - _palmLast.Y, 2));
            int steps = Math.Clamp((int)(dist / Math.Max(12, radius / 2)), 1, 24);
            for (int i = 1; i <= steps; i++)
            {
                var p = new Point(
                    _palmLast.X + (centre.X - _palmLast.X) * i / steps,
                    _palmLast.Y + (centre.Y - _palmLast.Y) * i / steps);
                EraseAt(p, radius);
            }
        }
        else
        {
            EraseAt(centre, radius);
        }
        _palmLast = centre;
        Ink.DusterCentre = centre;
        Ink.DusterRadius = radius;
        Ink.InvalidateVisual();
    }

    private void EndPalm(bool force = false)
    {
        if (_inkPalmActive
            && _inkPointers.Count >= InkPointerTracker.PalmPointerCount
            && !force)
            return;
        _inkPalmActive = false;
        _palm.Lift(); // selected tool never changed: pen again at once
        Ink.DusterCentre = null;
        CommitErase();
        Ink.InvalidateVisual();
    }

    // ----- Keyboard -----

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (e.Key)
        {
            case Key.Escape when _freeShotActive: EndFreeShot(); break;
            case Key.Escape: MinimizeToBubbleRequested?.Invoke(); break;
            case Key.V when !ctrl: SelectTool(OvTool.Pointer); break;
            case Key.P when !ctrl: SelectTool(OvTool.Pen); break;
            case Key.H when !ctrl: SelectTool(OvTool.Highlighter); break;
            case Key.E when !ctrl: SelectTool(OvTool.Eraser); break;
            case Key.L when !ctrl: SelectTool(OvTool.Laser); break;
            case Key.Z when ctrl: Undo(); break;
            default: base.OnPreviewKeyDown(e); return;
        }
        e.Handled = true;
    }

    // ----- Screenshot with ink -----

    private bool _capturing;

    /// <summary>
    /// Captures desktop + ink and either saves a PNG to
    /// Pictures\AnyInk or inserts it as a slide page.
    ///
    /// Root cause of the old "Screenshot failed": the capture relied on
    /// BitBlt with CAPTUREBLT including the layered overlay, then
    /// encoded a BitmapSource created from an HBitmap that the finally
    /// block had already deleted (CreateBitmapSourceFromHBitmap does
    /// not guarantee a pixel copy, and Freeze does not copy either) —
    /// the PNG encoder then read a dead handle and threw.
    ///
    /// Now: the overlay hides, the desktop alone is captured with its
    /// pixels copied out immediately, and the ink is composited
    /// manually on top — so the video frame and the ink are both
    /// present, and our toolbar/bubble never appear in the shot.
    /// </summary>
    private async Task CaptureAndUseAsync(bool addToSlides)
    {
        Ink.FlushEraseQueue(); // screenshot shows final ink
        if (_capturing) return;
        _capturing = true;
        bool wasVisible = IsVisible;
        try
        {
            ShowStatus(addToSlides ? "Adding to slides…" : "Saving screenshot…");
            // Capture + composite (overlay hidden for one DWM frame),
            // then the overlay is back immediately; the expensive PNG
            // encode runs off the UI thread so nothing freezes.
            var (bitmap, pxW, pxH) = await CaptureCompositeBitmapAsync();
            byte[] png = await Task.Run(() =>
                ExportSvc.RunOnSta(() =>
                {
                    using var ms = new MemoryStream();
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    encoder.Save(ms);
                    return ms.ToArray();
                }));

            if (addToSlides && AddToSlidesRequested?.Invoke(
                    new ScreenshotInsert(png, pxW, pxH, bitmap)) == true)
            {
                ShowStatus("Added to slides — new page after the current one");
                return;
            }

            string folder = IOPath.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "AnyInk");
            Directory.CreateDirectory(folder);
            string path = IOPath.Combine(folder,
                ScreenSvc.ScreenshotFileName(DateTime.Now));
            for (int n = 2; File.Exists(path); n++)
                path = IOPath.Combine(folder,
                    IOPath.GetFileNameWithoutExtension(
                        ScreenSvc.ScreenshotFileName(DateTime.Now)) + $"-{n}.png");
            await File.WriteAllBytesAsync(path, png);
            ShowStatus(addToSlides
                ? "No document open — screenshot saved: Pictures\\AnyInk\\" + IOPath.GetFileName(path)
                : "Screenshot saved: Pictures\\AnyInk\\" + IOPath.GetFileName(path));
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "ScreenAnnotateScreenshot");
            ShowStatus("Screenshot failed — see error.log");
        }
        finally
        {
            _capturing = false;
            if (wasVisible && !IsVisible)
            {
                Show();
                Activate();
                Focus();
            }
        }
    }

    private async Task<(BitmapSource Bitmap, int PxW, int PxH)>
        CaptureCompositeBitmapAsync()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double dipW = ActualWidth, dipH = ActualHeight;
        int x = (int)Math.Round(Left * dpi.DpiScaleX);
        int y = (int)Math.Round(Top * dpi.DpiScaleY);
        int w = Math.Max(1, (int)Math.Round(dipW * dpi.DpiScaleX));
        int h = Math.Max(1, (int)Math.Round(dipH * dpi.DpiScaleY));
        var strokes = Ink.Strokes.ToList();

        // Hide the whole overlay (toolbar, status, ink) so the desktop
        // capture is clean; ink is composited back manually below.
        // DwmFlush waits for the compositor to present a frame without
        // us (~one frame) instead of a fixed 180 ms sleep.
        Hide();
        try
        {
            await Task.Run(() =>
            {
                try { DwmFlush(); }
                catch { Thread.Sleep(60); } // DWM unavailable: brief wait
            });
            var desktop = CaptureDesktop(x, y, w, h);

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(desktop, new Rect(0, 0, dipW, dipH));
                foreach (var stroke in strokes)
                    ExportSvc.DrawStrokeWpf(dc, stroke, 1.0);
            }
            // Weak-PC cap: longest side bounded, ratio kept.
            var (capW, capH) = BubblePanelLogic.CapCapture(w, h);
            var target = new RenderTargetBitmap(capW, capH,
                96.0 * capW / Math.Max(1, dipW),
                96.0 * capH / Math.Max(1, dipH),
                PixelFormats.Pbgra32);
            target.Render(visual);
            target.Freeze();
            return (target, capW, capH);
        }
        finally
        {
            Show();
            Activate();
            Focus();
        }
    }


    // ----- Free screenshot (area select -> copy / slide) -----

    private bool _freeShotActive;
    private bool _freeDragging;
    private Point _freeStart;
    private (double X, double Y, double W, double H) _freeRect;

    private void OvFreeShot_Click(object sender, RoutedEventArgs e) =>
        BeginFreeShot();

    private void BeginFreeShot()
    {
        if (_capturing) return;
        _freeShotActive = true;
        _freeDragging = false;
        _freeRect = default;
        FreeShotRect.Visibility = Visibility.Collapsed;
        FreeShotBar.Visibility = Visibility.Collapsed;
        FreeShotHint.Visibility = Visibility.Visible;
        FreeShotLayer.Visibility = Visibility.Visible;
        // Centre the hint pill near the top of the stage.
        FreeShotHint.Measure(new Size(double.PositiveInfinity,
                                      double.PositiveInfinity));
        Canvas.SetLeft(FreeShotHint,
            Math.Max(8, (ActualWidth - FreeShotHint.DesiredSize.Width) / 2));
        Canvas.SetTop(FreeShotHint, 26);
        SetActive(OvFreeShotBtn, true);
        Focus();
    }

    private void EndFreeShot()
    {
        bool wasActive = _freeShotActive;
        _freeShotActive = false;
        _freeDragging = false;
        FreeShotLayer.Visibility = Visibility.Collapsed;
        SetActive(OvFreeShotBtn, false);
        if (wasActive) FreeShotEnded?.Invoke();
    }

    private void WireFreeShotInput()
    {
        void Down(Point pos)
        {
            if (!_freeShotActive) return;
            _freeDragging = true;
            _freeStart = pos;
            _freeRect = (pos.X, pos.Y, 0, 0);
            FreeShotBar.Visibility = Visibility.Collapsed;
            FreeShotHint.Visibility = Visibility.Collapsed;
            UpdateFreeRectVisual();
        }
        void Move(Point pos)
        {
            if (!_freeDragging) return;
            _freeRect = ScreenSvc.NormalizeFreeRect(
                _freeStart.X, _freeStart.Y, pos.X, pos.Y,
                ActualWidth, ActualHeight);
            UpdateFreeRectVisual();
        }
        void Up()
        {
            if (!_freeDragging) return;
            _freeDragging = false;
            if (!ScreenSvc.IsUsableFreeRect(_freeRect.W, _freeRect.H))
            {
                // Tap / hair drag = cancel the selection, stay in
                // free-shot mode so the teacher can drag again.
                FreeShotRect.Visibility = Visibility.Collapsed;
                FreeShotHint.Visibility = Visibility.Visible;
                return;
            }
            ShowFreeShotBar();
        }
        FreeShotLayer.MouseLeftButtonDown += (_, e) =>
        { Down(e.GetPosition(FreeShotLayer)); FreeShotLayer.CaptureMouse(); e.Handled = true; };
        FreeShotLayer.MouseMove += (_, e) =>
        { if (_freeDragging) { Move(e.GetPosition(FreeShotLayer)); e.Handled = true; } };
        FreeShotLayer.MouseLeftButtonUp += (_, e) =>
        { Up(); FreeShotLayer.ReleaseMouseCapture(); e.Handled = true; };
        FreeShotLayer.TouchDown += (_, e) =>
        { Down(e.GetTouchPoint(FreeShotLayer).Position); e.Handled = true; };
        FreeShotLayer.TouchMove += (_, e) =>
        { Move(e.GetTouchPoint(FreeShotLayer).Position); e.Handled = true; };
        FreeShotLayer.TouchUp += (_, e) => { Up(); e.Handled = true; };
        FreeShotLayer.StylusDown += (_, e) =>
        { Down(e.GetPosition(FreeShotLayer)); e.Handled = true; };
        FreeShotLayer.StylusMove += (_, e) =>
        { if (_freeDragging) { Move(e.GetPosition(FreeShotLayer)); e.Handled = true; } };
        FreeShotLayer.StylusUp += (_, e) => { Up(); e.Handled = true; };
    }

    private void UpdateFreeRectVisual()
    {
        FreeShotRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(FreeShotRect, _freeRect.X);
        Canvas.SetTop(FreeShotRect, _freeRect.Y);
        FreeShotRect.Width = _freeRect.W;
        FreeShotRect.Height = _freeRect.H;
    }

    private void ShowFreeShotBar()
    {
        FreeShotBar.Visibility = Visibility.Visible;
        FreeShotBar.Measure(new Size(double.PositiveInfinity,
                                     double.PositiveInfinity));
        double bw = FreeShotBar.DesiredSize.Width;
        double bh = FreeShotBar.DesiredSize.Height;
        double x = Math.Clamp(_freeRect.X + (_freeRect.W - bw) / 2,
                              8, Math.Max(8, ActualWidth - bw - 8));
        // Below the selection; above it when the bottom is tight.
        double y = _freeRect.Y + _freeRect.H + 10;
        if (y + bh > ActualHeight - 8)
            y = Math.Max(8, _freeRect.Y - bh - 10);
        Canvas.SetLeft(FreeShotBar, x);
        Canvas.SetTop(FreeShotBar, y);
    }

    private void FreeCancel_Click(object sender, RoutedEventArgs e) =>
        EndFreeShot();

    private async void FreeCopy_Click(object sender, RoutedEventArgs e)
    {
        try { await CaptureFreeShotAsync(FreeShotUse.CopyOnly); }
        catch (Exception ex) { DiagSvc.AppendError(ex, "FreeCopy_Click"); }
    }
    private async void FreeNewSlide_Click(object sender, RoutedEventArgs e)
    {
        try { await CaptureFreeShotAsync(FreeShotUse.NewSlide); }
        catch (Exception ex) { DiagSvc.AppendError(ex, "FreeNewSlide_Click"); }
    }
    private async void FreeThisSlide_Click(object sender, RoutedEventArgs e)
    {
        try { await CaptureFreeShotAsync(FreeShotUse.ThisSlide); }
        catch (Exception ex) { DiagSvc.AppendError(ex, "FreeThisSlide_Click"); }
    }

    private enum FreeShotUse { CopyOnly, NewSlide, ThisSlide }

    /// <summary>Capture desktop+ink, crop to the dragged area,
    /// copy the crop straight to the clipboard (always), then
    /// optionally add it as a new slide or paste it free-scale
    /// on the existing slide.</summary>
    private async Task CaptureFreeShotAsync(FreeShotUse use)
    {
        if (_capturing || !ScreenSvc.IsUsableFreeRect(_freeRect.W, _freeRect.H))
            return;
        _capturing = true;
        var rect = _freeRect;
        double dipW = ActualWidth, dipH = ActualHeight;
        EndFreeShot(); // selection UI never appears in the crop
        try
        {
            Ink.FlushEraseQueue();
            var (full, pxW, pxH) = await CaptureCompositeBitmapAsync();
            var (cx, cy, cw, ch) = ScreenSvc.CropPixels(
                rect.X, rect.Y, rect.W, rect.H, dipW, dipH, pxW, pxH);
            var crop = new CroppedBitmap(full,
                new Int32Rect(cx, cy, cw, ch));
            crop.Freeze();
            byte[] png = await Task.Run(() =>
                ExportSvc.RunOnSta(() =>
                {
                    using var ms = new MemoryStream();
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(crop));
                    encoder.Save(ms);
                    return ms.ToArray();
                }));

            // Direct copy, always: paste anywhere (Ctrl+V).
            bool copied = false;
            try { Clipboard.SetImage(crop); copied = true; }
            catch (Exception ex) { DiagSvc.AppendError(ex, "FreeShotClipboard"); }

            var insert = new ScreenshotInsert(png, cw, ch, crop);
            string status;
            switch (use)
            {
                case FreeShotUse.NewSlide
                    when AddToSlidesRequested?.Invoke(insert) == true:
                    DiagSvc.Artefact(
                        ToolArtefact.FreeScreenshotNewSlide,
                        $"{cw}x{ch}px copied={copied}");
                    status = "Copied — added as a new slide";
                    break;
                case FreeShotUse.ThisSlide
                    when PasteToSlideRequested?.Invoke(insert) == true:
                    DiagSvc.Artefact(
                        ToolArtefact.FreeScreenshotThisSlide,
                        $"{cw}x{ch}px copied={copied}");
                    // Main window returns to the front for scaling.
                    return;
                case FreeShotUse.NewSlide:
                case FreeShotUse.ThisSlide:
                    status = copied
                        ? "Copied — no document open for a slide"
                        : "Screenshot failed — see error.log";
                    break;
                default:
                    DiagSvc.Artefact(
                        ToolArtefact.FreeScreenshotCopied,
                        $"{cw}x{ch}px copied={copied}");
                    status = copied
                        ? "Copied — paste anywhere with Ctrl+V"
                        : "Copy failed — see error.log";
                    break;
            }
            ShowStatus(status);
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "FreeScreenshot");
            ShowStatus("Screenshot failed — see error.log");
        }
        finally { _capturing = false; }
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusPill.Visibility = Visibility.Visible;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private static BitmapSource CaptureDesktop(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException(
                $"Invalid capture size {width}x{height}.");
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new InvalidOperationException("GetDC failed.");
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr bmp = memDc == IntPtr.Zero
            ? IntPtr.Zero
            : CreateCompatibleBitmap(screenDc, width, height);
        if (memDc == IntPtr.Zero || bmp == IntPtr.Zero)
        {
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            throw new InvalidOperationException("Could not create capture bitmap.");
        }
        IntPtr old = SelectObject(memDc, bmp);
        try
        {
            // Plain SRCCOPY of the desktop (overlay is hidden). Some
            // drivers need CAPTUREBLT; try it only as a fallback.
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, x, y, SRCCOPY) &&
                !BitBlt(memDc, 0, 0, width, height, screenDc, x, y,
                        SRCCOPY | CAPTUREBLT))
                throw new InvalidOperationException(
                    $"BitBlt failed (Win32 error {Marshal.GetLastWin32Error()}).");
            var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                bmp, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            // Copy pixels NOW, while the HBitmap is alive: the source
            // may reference the handle, which the finally deletes.
            var copy = new WriteableBitmap(source);
            copy.Freeze();
            return copy;
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(bmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hDC, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDC);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr dest, int dx, int dy, int w, int h,
        IntPtr src, int sx, int sy, int rop);
}
