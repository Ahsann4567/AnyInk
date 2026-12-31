using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// Collapsible bottom toolbar (round bubble tap hides it into a small
/// draggable pill; tap the pill to bring the full toolbar back) and the
/// real-time clock overlay (top-right, Windows system time, on/off
/// persisted, shows in fullscreen only when the teacher left it on).
/// </summary>
public partial class MainWindow
{
    private bool _toolbarCollapsed;
    private Point? _pillPos; // remembered during the session

    /// <summary>The full toolbar's one and only home: fixed
    /// bottom-centre, flush with the bottom edge, always
    /// (teacher's instruction — no gap underneath, never moves
    /// until the bubble/collapse is tapped). Only the bubble drags.</summary>
    /// <summary>Exact Gemini flow: start screen has NO bottom
    /// toolbar; dock appears only when a file/board is open, and
    /// in fullscreen it sits flush at the very bottom.</summary>
    internal void UpdateDockVisibility()
    {
        bool hasDoc = _tabs.Count > 0;
        if (Toolbar != null)
            Toolbar.Visibility = hasDoc && !_toolbarCollapsed
                ? Visibility.Visible : Visibility.Collapsed;
        if (ToolbarPill != null)
            ToolbarPill.Visibility = hasDoc && _toolbarCollapsed
                ? Visibility.Visible : Visibility.Collapsed;
        if (hasDoc) AnchorToolbar();
    }

    internal void AnchorToolbar()
    {
        if (Toolbar == null) return;
        // Trial16: Left/Right docks attached to corners flush
        // with screen edges; Center dock floats (bottom margin
        // in XAML). Width compensates uiScale LayoutTransform
        // so scaled toolbar spans the full window width.
        Toolbar.HorizontalAlignment = HorizontalAlignment.Stretch;
        Toolbar.VerticalAlignment = VerticalAlignment.Bottom;
        Toolbar.Margin = new Thickness(0);
        Toolbar.Padding = new Thickness(0, 44, 0, 0);
        if (ActualWidth > 0 && _uiScale > 0)
            Toolbar.Width = ActualWidth / _uiScale;
    }

    private bool _pillDragging;
    private bool _pillMoved;
    private Point _pillDragStart;
    private Point _pillStartPos;

    private bool _clockEnabled = true;
    private DispatcherTimer? _clockTimer;

    // Toolbar BitmapCache (v0.6.9): the outer Toolbar border is a
    // transparent padded cache host around ToolbarGlass, so the
    // glass gradient + BlurRadius-30 drop shadow raster once and
    // composite as a bitmap over the moving page instead of
    // re-rastering every pan/erase frame. WPF invalidates the cache
    // when subtree content changes (adaptive glass colour, button
    // states), so nothing goes stale. RenderAtScale follows UiScale
    // (ApplyResponsive) to stay crisp under the LayoutTransform.
    private System.Windows.Media.BitmapCache? _toolbarCache;

    private System.Windows.Rect _lastToolbarExclusion = System.Windows.Rect.Empty;
    private void UpdateToolbarExclusion()
    {
        try
        {
            if (Canvas == null || ToolbarGlass == null) return;
            System.Windows.Rect rect = System.Windows.Rect.Empty;
            if (Toolbar != null
                && Toolbar.Visibility == Visibility.Visible
                && ToolbarGlass.ActualWidth > 0)
            {
                // Trial7: transform BOTH corners. Origin
                // is uiScale-scaled, ActualWidth is not —
                // mixing them made the clip hole ~1.6x too
                // big on the board (Stage strip under
                // toolbar).
                var tl = ToolbarGlass.TranslatePoint(
                    new Point(0, 0), Canvas);
                var br = ToolbarGlass.TranslatePoint(
                    new Point(ToolbarGlass.ActualWidth,
                              ToolbarGlass.ActualHeight),
                    Canvas);
                var (rx, ry, rw, rh) =
                    FullscreenTransitionModule
                        .TransformedRect(tl.X, tl.Y,
                                         br.X, br.Y);
                rect = new System.Windows.Rect(
                    rx, ry, rw, rh);
            }
            if (rect == _lastToolbarExclusion) return;
            _lastToolbarExclusion = rect;
            Canvas.SetToolbarExclusion(rect);
        }
        catch { /* layout transient */ }
    }

    private void InitToolbarCache()
    {
        if (Toolbar == null) return;
        // Weak PC: no whole-toolbar BitmapCache (RenderPolicy):
        // shadow already off there, and every label/state change
        // re-rastered the entire toolbar before tap feedback
        // showed. Direct rendering dirties only the changed part.
        if (!RenderPolicy.ToolbarBitmapCacheEnabled(false))
        {
            StripPopupShadows();
            return;
        }
        _toolbarCache = new System.Windows.Media.BitmapCache
        {
            RenderAtScale = RenderPolicy.CacheRenderAtScale(
                _uiScale, GraphicsSvc.Profile.ToolbarCacheMaxScale),
            EnableClearType = false, // translucent glass: ClearType off
            SnapsToDevicePixels = true,
        };
        Toolbar.CacheMode = _toolbarCache;
        // Tier 0 / weak PC: drop the shadow blur entirely
        // (weak-PC auto-reduce, no feature loss). A Tier 2 UHD
        // iGPU with 4 GB RAM is weak here even though the old
        // tier-only rule kept every BlurRadius-24/30 shadow.
        if (GraphicsSvc.Tier == 0 || !GeometryCapturePolicy.PopupShadowEnabled(
                GraphicsSvc.Tier,
                GraphicsSvc.Profile.IsWeak
                || !GraphicsSvc.Profile.ShadowsEnabled))
            StripPopupShadows();
    }

    /// <summary>Tier 0 (software rendering) / weak PC: drop
    /// every popup/panel drop-shadow blur, ShapesPop (the
    /// geometry popover) included, descendants too — an
    /// uncached BlurRadius-24/30 shadow re-rasters on every
    /// in-popover invalidation (wheel/slider ticks) and jams
    /// the UI thread the instrument drag also needs. Counted
    /// in diagnostics so the board log proves the tier rule
    /// actually fired.</summary>
    private void StripPopupShadows()
    {
        int stripped = 0;
        void Strip(FrameworkElement? el)
        {
            if (el == null) return;
            if (el.Effect != null) { el.Effect = null; stripped++; }
            foreach (var child in System.Windows.LogicalTreeHelper
                         .GetChildren(el))
                if (child is FrameworkElement fe) Strip(fe);
        }
        Strip(ToolbarGlass); Strip(LeftDockGlass); Strip(RightDockGlass);
        foreach (var pop in new FrameworkElement?[]
                 { PenPop, HighlighterPop, EraserPop, ShapesPop, GeometryPop,
                   SelectPop, PageColourPop, ThumbsPanel,
                   GoToOverlay, AboutOverlay, SelectionBar, TableColBar, TableRowBar,
                   LibraryPanel, ToolbarPill, DockLabel, Grip,
                   RestoreBanner, UpdateBanner, BatchOverlay })
            Strip(pop);
        if (stripped > 0)
            DiagSvc.Artefact(ToolArtefact.PopupShadowStripped,
                $"tier={GraphicsSvc.Tier} one-path stripped={stripped}");
    }

    private void InitChrome()
    {
        InitToolbarCache();
        InitDock();
        _clockEnabled = ClockSvc.LoadEnabled();
        UpdateClockUi();
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => { if (Canvas?.IsInkActive != true) UpdateClockText(); }; // idle UI while annotating (Note)
        if (_clockEnabled) _clockTimer.Start(); // idle: no wakeups when off
        UpdateClockText();

        if (ToolbarPill != null)
        {
            ToolbarPill.MouseLeftButtonDown += Pill_MouseLeftButtonDown;
            ToolbarPill.MouseMove += Pill_MouseMove;
            ToolbarPill.MouseLeftButtonUp += Pill_MouseLeftButtonUp;
        }
        UpdateDockVisibility();
        InitCursorVisibility();
        InitResponsive();
        if (Stage != null) Stage.SizeChanged += (_, _) => ClampChromeToStage();
        if (Canvas != null)
        {
            // Refresh clock colour the moment a new page bitmap lands
            // or the view pans/zooms, not only on the 1s tick.
            Canvas.PageImageChanged += (_, _) =>
                Dispatcher.BeginInvoke(() =>
                {
                    UpdateClockColour();
                    UpdateToolbarGlass();
                }, System.Windows.Threading.DispatcherPriority.Background);
            Canvas.ViewChanged += (_, _) =>
            {
                UpdateClockColour();
                UpdateToolbarGlass();
            };
        }
    }

    // ----- Collapsible toolbar -----

    internal void ToggleToolbarCollapsed()
    {
        if (_toolbarCollapsed) ExpandToolbar();
        else CollapseToolbar();
    }

    private void CollapseToolbar()
    {
        if (Toolbar == null || ToolbarPill == null || _toolbarCollapsed) return;
        ClosePopovers();
        Toolbar.Visibility = Visibility.Collapsed;
        _toolbarCollapsed = true;

        ToolbarPill.Visibility = Visibility.Visible;
        ToolbarPill.UpdateLayout();
        var (w, h) = PillSizeDip();
        // Bubble side follows flip: flipped -> right, normal -> left.
        var (x, y) = ChromeLogic.BubbleSidePosition(
            _toolbarFlipped, w, h,
            Stage?.ActualWidth ?? 0, Stage?.ActualHeight ?? 0,
            rememberedY: _pillPos?.Y);
        PlacePill(x, y);
        DiagSvc.Artefact(
            Models.ToolArtefact.ToolbarBubbleCollapsed,
            $"side={(_toolbarFlipped ? "right" : "left")} flipped={_toolbarFlipped}");
    }

    private void ExpandToolbar()
    {
        if (Toolbar == null || ToolbarPill == null || !_toolbarCollapsed) return;
        _toolbarCollapsed = false;
        ToolbarPill.Visibility = Visibility.Collapsed;
        AnchorToolbar(); // always back to exact bottom-centre
        Toolbar.Visibility = Visibility.Visible;
        // Orientation is the persisted flip state, unchanged by
        // collapse/expand: same side logic every round trip.
        DiagSvc.Artefact(
            Models.ToolArtefact.ToolbarBubbleExpanded,
            $"flipped={_toolbarFlipped}");
    }

    /// <summary>Flip toggled while collapsed: bubble moves to the
    /// new flip side at once, keeping its height.</summary>
    internal void SyncBubbleSideToFlip()
    {
        if (!_toolbarCollapsed || ToolbarPill == null
            || ToolbarPill.Visibility != Visibility.Visible) return;
        var (w, h) = PillSizeDip();
        var (x, y) = ChromeLogic.BubbleSidePosition(
            _toolbarFlipped, w, h,
            Stage?.ActualWidth ?? 0, Stage?.ActualHeight ?? 0,
            rememberedY: ToolbarPill.Margin.Top);
        PlacePill(x, y);
    }

    /// <summary>Collapsed pill on-screen size (DIP): design size
    /// times the responsive scale. ActualWidth alone ignores the
    /// LayoutTransform relationship and let the pill clamp/drift
    /// differently at every scale.</summary>
    private (double W, double H) PillSizeDip()
    {
        // DesiredSize includes LayoutTransform + Margin; subtract
        // the margin for the true on-screen size at any scale.
        if (ToolbarPill == null) return (56, 56);
        double w = ToolbarPill.DesiredSize.Width -
                   ToolbarPill.Margin.Left - ToolbarPill.Margin.Right;
        double h = ToolbarPill.DesiredSize.Height -
                   ToolbarPill.Margin.Top - ToolbarPill.Margin.Bottom;
        return (w > 0 ? w : 56, h > 0 ? h : 56);
    }

    private void PlacePill(double x, double y)
    {
        if (ToolbarPill == null) return;
        ToolbarPill.HorizontalAlignment = HorizontalAlignment.Left;
        ToolbarPill.VerticalAlignment = VerticalAlignment.Top;
        ToolbarPill.Margin = new Thickness(x, y, 0, 0);
        _pillPos = new Point(x, y);
    }

    private void Pill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ToolbarPill == null || Stage == null) return;
        _pillDragging = true;
        _pillMoved = false;
        _pillDragStart = e.GetPosition(Stage);
        _pillStartPos = new Point(ToolbarPill.Margin.Left, ToolbarPill.Margin.Top);
        ToolbarPill.CaptureMouse();
        e.Handled = true;
    }

    private void Pill_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pillDragging || ToolbarPill == null || Stage == null) return;
        var pos = e.GetPosition(Stage);
        double dx = pos.X - _pillDragStart.X;
        double dy = pos.Y - _pillDragStart.Y;
        if (!ChromeLogic.IsTap(dx, dy)) _pillMoved = true;
        if (!_pillMoved) return;
        var (pw, ph) = PillSizeDip();
        var (x, y) = ChromeLogic.ClampPosition(
            _pillStartPos.X + dx, _pillStartPos.Y + dy,
            pw, ph, Stage.ActualWidth, Stage.ActualHeight);
        PlacePill(x, y);
    }

    private void Pill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pillDragging) return;
        _pillDragging = false;
        ToolbarPill?.ReleaseMouseCapture();
        // Tap (no real movement) expands; a drag just repositions.
        if (!_pillMoved) ExpandToolbar();
        e.Handled = true;
    }

    /// <summary>After resize/fullscreen: the full toolbar re-anchors
    /// to fixed bottom-centre; only the collapsed bubble is clamped
    /// inside the stage (it alone may be dragged). Never refits page.</summary>
    private void ClampChromeToStage()
    {
        // Atomic fullscreen transition: no intermediate relayout;
        // final anchor/responsive run once before presenting.
        if (FullscreenTransitioning) return;
        AnchorToolbar();
        ApplyResponsive();
        if (Stage == null || Stage.ActualWidth <= 0) return;
        if (_toolbarCollapsed && ToolbarPill != null &&
            ToolbarPill.Visibility == Visibility.Visible)
        {
            var (pw, ph) = PillSizeDip();
            var (x, y) = ChromeLogic.ClampPosition(
                ToolbarPill.Margin.Left, ToolbarPill.Margin.Top,
                pw, ph, Stage.ActualWidth, Stage.ActualHeight);
            PlacePill(x, y);
        }
        UpdateClockColour();
    }

    // ----- Real-time clock -----

    private void Clock_Click(object sender, RoutedEventArgs e) => ToggleClock();

    /// <summary>File menu > Exit. Close() runs OnClosing, which
    /// flushes autosave and the session journal first.</summary>
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    internal void ToggleClock()
    {
        _clockEnabled = !_clockEnabled;
        ClockSvc.SaveEnabled(_clockEnabled);
        if (_clockEnabled) { _clockTimer?.Start(); _lastClockColourAt = DateTime.MinValue; }
        else _clockTimer?.Stop();
        UpdateClockUi();
        UpdateClockText();
        UpdateClockColour();
    }

    private void UpdateClockUi()
    {
        if (ClockText != null)
            ClockText.Visibility = _clockEnabled
                ? Visibility.Visible : Visibility.Collapsed;
        if (ClockBtn != null)
        {
            ClockBtn.ToolTip = _clockEnabled
                ? "Clock is ON — shows top-right, also in fullscreen. Click to turn off."
                : "Clock is OFF — click to show the time top-right (also in fullscreen).";
            // Icon-only clock button: on vs off is shown by colour
            // (accent = on, muted = off), never by text.
            ClockBtn.Foreground = _clockEnabled
                ? (System.Windows.Media.Brush)Application.Current.Resources["AccentBrush"]
                : (System.Windows.Media.Brush)Application.Current.Resources["MutedBrush"];
        }
    }

    private string _lastClockText = "";
    private DateTime _lastClockColourAt = DateTime.MinValue;
    private void UpdateClockText()
    {
        if (_closing || ClockText == null || !_clockEnabled) return;
        string text = ChromeLogic.FormatClock(DateTime.Now);
        if (text != _lastClockText) { _lastClockText = text; ClockText.Text = text; }
    }

    /// <summary>
    /// Minimal adaptive clock: sample the rendered page pixels behind
    /// the clock and pick plain white or near-black thin digits.
    /// No outline, no background.
    ///
    /// Root cause of the old always-white bug: the clock bounds were
    /// mapped with TransformToAncestor(Canvas), but Canvas is a SIBLING
    /// of the clock (both children of Stage), not an ancestor — that
    /// call throws InvalidOperationException, the catch swallowed it,
    /// and the colour never left its white default. Now bounds come
    /// from TransformToVisual (valid between any two visuals in the
    /// same tree) and the pure ChromeLogic.ClockSampleRegion maps
    /// them through the view transform, clamping into the bitmap so
    /// off-page clocks sample the nearest page edge instead of
    /// defaulting to white.
    /// </summary>
    private void UpdateClockColour()
    {
        if (ClockText == null || !_clockEnabled || _closing) return;
        // Pixel sampling never competes with writing; the
        // next ViewChanged / page swap refreshes it.
        if (InkSvc.ShouldDeferUiWork(
                Models.WetInkSegmentLogic.UiWorkKind.ChromeSync,
                inkActive: Canvas?.IsInkActive == true))
            return;
        // Pan/zoom fires ViewChanged per move; sampling allocates a
        // pixel buffer each call. 120 ms throttle is invisible.
        var now = DateTime.UtcNow;
        if ((now - _lastClockColourAt).TotalMilliseconds <
            GraphicsSvc.Profile.ClockSampleThrottleMs) return;
        _lastClockColourAt = now;
        try
        {
            if (ClockText.ActualWidth <= 0 || Canvas == null)
            {
                ApplyClockColour(255, 255, 255);
                return;
            }
            var bitmap = Canvas.PageImage;
            if (bitmap == null)
            {
                // Blank/added page (no bitmap): its fill colour is the
                // background. No document: dark stage -> white digits.
                var fill = CurrentEntry?.FillColor;
                if (fill != null)
                {
                    var (_, fr, fg, fb) = ColorMath.SplitHex(fill);
                    ApplyClockColour(fr, fg, fb);
                }
                else ApplyClockColour(11, 18, 32);
                return;
            }
            var bounds = ClockText.TransformToVisual(Canvas)
                .TransformBounds(new Rect(0, 0,
                    ClockText.ActualWidth, ClockText.ActualHeight));
            var region = ChromeLogic.ClockSampleRegion(
                bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                Canvas.ViewOffset.X, Canvas.ViewOffset.Y, Canvas.ViewScale,
                Canvas.PageSizePt.Width, Canvas.PageSizePt.Height,
                bitmap.PixelWidth, bitmap.PixelHeight);
            if (region == null) { ApplyClockColour(255, 255, 255); return; }
            var (cx, cy, cw, ch) = region.Value;

            var bgra = bitmap.Format == System.Windows.Media.PixelFormats.Bgra32
                ? bitmap
                : new System.Windows.Media.Imaging.FormatConvertedBitmap(bitmap,
                    System.Windows.Media.PixelFormats.Bgra32, null, 0);
            int stride = cw * 4;
            var pixels = System.Buffers.ArrayPool<byte>.Shared
                .Rent(stride * ch);
            try
            {
                bgra.CopyPixels(new Int32Rect(cx, cy, cw, ch),
                                pixels, stride, 0);
                var avg = ColorMath.AverageRegion(
                    pixels, cw, ch, stride, 0, 0, cw, ch);
                if (avg == null) return;
                ApplyClockColour(avg.Value.R, avg.Value.G,
                                 avg.Value.B);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
            }
        }
        catch (Exception ex)
        {
            // Cosmetic, but never invisible again: log instead of the
            // silent swallow that hid the always-white bug.
            DiagSvc.AppendError(ex, "UpdateClockColour");
        }
    }

    private void ApplyClockColour(byte bgR, byte bgG, byte bgB)
    {
        if (ClockText == null) return;
        var (hex, shadow) = ColorMath.ClockTextFor(bgR, bgG, bgB);
        var (_, r, g, b) = ColorMath.SplitHex(hex);
        ClockText.TextColor = System.Windows.Media.Color.FromRgb(r, g, b);
        ClockText.Shadow = shadow;
    }

    // ----- Gemini flat dock -----
    // White surface + hairline border, always. No adaptive glass
    // sampling (less work on weak PCs, professional minimal look
    // on light and dark slides alike).
    private void UpdateToolbarGlass()
    {
        // Intentionally empty: dock colours are theme tokens.
    }

}

public partial class MainWindow
{
    // ----- Cursor visibility -----
    // Writing: no cursor/icon, only ink. Not writing: pointer visible
    // (teacher must see where the mouse is), auto-hiding after a few
    // seconds idle in fullscreen; any mouse move shows it again.
    private DispatcherTimer? _cursorTimer;
    private DateTime _lastMouseMoveAt = DateTime.UtcNow;

    private void InitCursorVisibility()
    {
        PreviewMouseMove += (_, _) =>
        {
            _lastMouseMoveAt = DateTime.UtcNow;
            UpdateCursorVisibility();
            if (_fullscreen && _cursorTimer?.IsEnabled == false)
                _cursorTimer.Start();
        };
        _cursorTimer = new DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(400) };
        _cursorTimer.Tick += (_, _) =>
        {
            UpdateCursorVisibility();
            // Poll for fullscreen idle-hide and wheel-slide restore.
            if (!_fullscreen && Canvas?.IsSliding != true)
                _cursorTimer?.Stop();
        };
        if (Canvas != null)
            Canvas.SlidingChanged += (_, _) =>
            {
                UpdateCursorVisibility();
                if (Canvas.IsSliding) _cursorTimer?.Start();
            };
        UpdateCursorVisibility();
    }

    internal void UpdateCursorVisibility()
    {
        if (Canvas == null) return;
        bool writing = Canvas.IsInkActive;
        double idleMs = (DateTime.UtcNow - _lastMouseMoveAt).TotalMilliseconds;
        if (ChromeLogic.ShouldHideCursor(_fullscreen, writing, idleMs,
                Canvas.IsSliding))
        {
            Canvas.Cursor = Cursors.None;
            // Sliding: no hand anywhere, even crossing toolbar.
            Mouse.OverrideCursor = Canvas.IsSliding ? Cursors.None : null;
            return;
        }
        Mouse.OverrideCursor = null;
        Canvas.Cursor = Canvas.EyedropperArmed ? Cursors.Cross
            : _tool == ToolKind.Pointer ? Cursors.Hand
            : _tool is ToolKind.Lasso or ToolKind.Stamp ? Cursors.Cross
            : Cursors.Arrow;
    }
}
