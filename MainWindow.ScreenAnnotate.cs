using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using AhsAnnotate.Models;

namespace AhsAnnotate;

/// <summary>
/// Screen annotation: clicking Screen goes straight to the drawing
/// overlay over whatever app is behind, with the bottom toolbar in
/// its own flush bottom-centre position and the Screen toggle
/// visible/active in it — clicking Screen again returns exactly
/// where the teacher was, fullscreen state, page, zoom and toolbar
/// position all restored (the main window is only hidden, never
/// resized or refit). The bubble remains as the minimize state
/// (Esc / ●) for using the app behind without ink.
/// </summary>
public partial class MainWindow
{
    private BubbleWindow? _bubble;
    private ScreenAnnotateWindow? _overlay;
    private bool _screenAnnotateMode;
    private bool _overlayGestureHold;
    /// <summary>Fullscreen state to restore on return from Screen.</summary>
    private bool _screenReturnFullscreen;
    private IntPtr _prevForeground;
    private Point? _bubblePos; // remembered during the session
    /// <summary>Centre (screen DIP) the main toolbar's Screen button
    /// occupied when clicked: the overlay toolbar is aligned so its
    /// identical Screen button sits exactly there — same place,
    /// same icon, click again in the same spot to return. Null when
    /// entered without the toolbar button visible (radial/pill).</summary>
    private Point? _screenButtonCentreDip;
    // Exact main-window place to return to (title/top bar fixed):
    // bounds, state, style, topmost, top/tab bar visibility.
    private Rect _screenReturnBounds;
    private WindowState _screenReturnState;
    private WindowStyle _screenReturnStyle;
    private ResizeMode _screenReturnResize;
    private bool _screenReturnTopmost;
    private Visibility _screenReturnTopBarVis;
    private Visibility _screenReturnTabBarVis;

    private void ScreenAnnotate_Click(object sender, RoutedEventArgs e) =>
        EnterScreenAnnotateMode();

    private bool _screenPressWired;

    /// <summary>Enter on PRESS, not only Click: on the board a tap
    /// that moves a hair never raises Click, so Screen felt dead
    /// (fullscreen blank-page video: label showed, click did
    /// nothing). Handled=true stops the later Click double-firing;
    /// keyboard Click remains. The overlay ignores its Screen
    /// button for 500 ms after showing, so the same press's
    /// release/promoted click cannot instantly return.</summary>
    internal void WireScreenPress()
    {
        if (_screenPressWired || ScreenToolbarBtn == null) return;
        _screenPressWired = true;
        ScreenToolbarBtn.AddHandler(
            UIElement.PreviewMouseLeftButtonDownEvent,
            new System.Windows.Input.MouseButtonEventHandler((_, e) =>
            { EnterScreenAnnotateMode(); e.Handled = true; }),
            handledEventsToo: true);
        ScreenToolbarBtn.AddHandler(
            UIElement.PreviewTouchDownEvent,
            new EventHandler<System.Windows.Input.TouchEventArgs>((_, e) =>
            { EnterScreenAnnotateMode(); e.Handled = true; }),
            handledEventsToo: true);
        ScreenToolbarBtn.AddHandler(
            UIElement.PreviewStylusDownEvent,
            new System.Windows.Input.StylusDownEventHandler((_, e) =>
            { EnterScreenAnnotateMode(); e.Handled = true; }),
            handledEventsToo: true);
    }

    internal void EnterScreenAnnotateMode()
    {
        if (_screenAnnotateMode)
        {
            // Self-heal a stuck flag: main visible again but neither
            // overlay nor bubble showing means a previous enter
            // died midway; without this every later Screen click
            // silently did nothing forever.
            bool overlayUp = _overlay is { IsVisible: true };
            bool bubbleUp = _bubble is { IsVisible: true };
            if (IsVisible && !overlayUp && !bubbleUp)
            {
                DiagSvc.AppendInfo(
                    "screen annotate flag stuck; resetting", "Screen");
                _screenAnnotateMode = false;
            }
            else return;
        }
        try
        {
            // Remember the exact place to return to. Fullscreen is
            // NOT toggled off: the main window keeps its fullscreen
            // bounds/topmost while hidden, so returning restores the
            // identical fullscreen view (page, zoom, toolbar).
            _screenReturnFullscreen = _fullscreen;
            _screenReturnBounds = new Rect(Left, Top, Width, Height);
            _screenReturnState = WindowState;
            _screenReturnStyle = WindowStyle;
            _screenReturnResize = ResizeMode;
            _screenReturnTopmost = Topmost;
            _screenReturnTopBarVis = TopBar.Visibility;
            _screenReturnTabBarVis = TabBar?.Visibility
                ?? Visibility.Collapsed;
            _screenButtonCentreDip = CaptureScreenButtonCentreDip();
            ClosePopovers();
            SaveCurrentSync();

            EnsureScreenAnnotateWindows();
            _screenAnnotateMode = true;

            // Bubble position for the minimize state: left side of
            // the monitor this window is on (remembered after drag).
            var monitor = FullMonitorRectDip();
            var (x, y) = _bubblePos is { } remembered
                ? ScreenSvc.ClampBubble(remembered.X, remembered.Y, 68,
                    monitor.Left, monitor.Top, monitor.Width, monitor.Height)
                : ScreenSvc.BubbleDefaultPosition(68, monitor.Width, monitor.Height);
            if (_bubblePos == null)
            {
                x += monitor.Left;
                y += monitor.Top;
            }
            _bubble!.Left = x;
            _bubble.Top = y;

            // Points 4+5: Screen goes into the bubble only —
            // no full toolbar/title bar along the bottom. The
            // teacher taps the bubble for the panel (return,
            // pen + options, eraser, screenshot, slide add).
            // Show bubble BEFORE hiding main: if showing fails,
            // the teacher is never stranded with no window.
            _bubble!.SetMonitorRect(monitor);
            _bubble.ResetPanelState();
            _bubble.Show();
            if (_bubble.IsVisible) Hide();
            else throw new InvalidOperationException(
                "bubble window did not become visible");
            DiagSvc.Log("screen",
                "entered bubble mode (no bottom toolbar)");
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "EnterScreenAnnotateMode");
            _screenAnnotateMode = false;
            Show();
            Activate();
            MessageBox.Show(this,
                "Screen annotate could not start.\n\n" + ex.Message,
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Main Screen button centre in screen DIP, or null
    /// when the button is not visible/laid out (collapsed pill,
    /// radial entry): the overlay then uses its bottom-centre home.
    /// PointToScreen returns physical pixels; divide by the DPI
    /// scale to get the DIP the overlay window is positioned in.</summary>
    private Point? CaptureScreenButtonCentreDip()
    {
        try
        {
            if (ScreenToolbarBtn == null || !ScreenToolbarBtn.IsVisible ||
                ScreenToolbarBtn.ActualWidth <= 0 ||
                PresentationSource.FromVisual(ScreenToolbarBtn) == null)
                return null;
            Point physical = ScreenToolbarBtn.PointToScreen(new Point(
                ScreenToolbarBtn.ActualWidth / 2,
                ScreenToolbarBtn.ActualHeight / 2));
            var dpi = VisualTreeHelper.GetDpi(ScreenToolbarBtn);
            return new Point(physical.X / dpi.DpiScaleX,
                             physical.Y / dpi.DpiScaleY);
        }
        catch (InvalidOperationException)
        {
            return null; // visual disconnected: bottom-centre fallback
        }
    }

    private void EnsureScreenAnnotateWindows()
    {
        if (_bubble == null)
        {
            _bubble = new BubbleWindow();
            _bubble.BackToAppRequested += ExitScreenAnnotateMode;
            _bubble.ExitModeRequested += ExitScreenAnnotateMode;
            _bubble.PanelAction += OnBubblePanelAction;
            _bubble.ColourPicked += hex =>
            {
                EnsureOverlayForTool();
                _overlay!.SetColourHex(hex);
                _bubble.SetActiveTool(_overlay.CurrentToolName);
            };
            _bubble.ThicknessPicked += value =>
            {
                EnsureOverlayForTool();
                _overlay!.SetThicknessValue(value);
            };
            _bubble.LocationChanged += (_, _) =>
            {
                if (_bubble is { IsVisible: true })
                    _bubblePos = new Point(_bubble.Left, _bubble.Top);
            };
        }
        if (_overlay == null)
        {
            _overlay = new ScreenAnnotateWindow();
            _overlay.MinimizeToBubbleRequested += MinimizeOverlayToBubble;
            _overlay.CloseToAppRequested += ExitScreenAnnotateMode;
            _overlay.AddToSlidesRequested += InsertScreenshotPage;
            _overlay.PasteToSlideRequested += PasteScreenshotOnSlide;
            _overlay.FreeShotEnded += () =>
            {
                // Bubble hid for the capture; bring it back
                // unless we already returned to AnyInk.
                if (_screenAnnotateMode && _bubble != null
                    && !_bubble.IsVisible)
                    _bubble.Show();
            };
        }
    }

    /// <summary>Monitor rectangle (DIP) containing the bubble's centre —
    /// the overlay covers that monitor, taskbar included.</summary>
    private Rect BubbleMonitorRectDip()
    {
        // First Screen click: bubble has never been shown, so it has no
        // PresentationSource and PointToScreen throws "This Visual is
        // not connected to a PresentationSource". The main window's
        // monitor is the right one then (teacher just clicked Screen).
        if (_bubble == null || !_bubble.IsVisible ||
            PresentationSource.FromVisual(_bubble) == null)
            return FullMonitorRectDip();
        Point centre;
        try
        {
            centre = _bubble.PointToScreen(
                new Point(_bubble.ActualWidth / 2, _bubble.ActualHeight / 2));
        }
        catch (InvalidOperationException)
        {
            return FullMonitorRectDip(); // visual disconnected mid-call
        }
        var pt = new POINT { X = (int)centre.X, Y = (int)centre.Y };
        IntPtr monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO
        {
            cbSize = Marshal.SizeOf<MONITORINFO>(),
        };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            var dpi = VisualTreeHelper.GetDpi(_bubble);
            var (left, top, width, height) = ViewGeometry.PhysicalToDipRect(
                info.rcMonitor.Left, info.rcMonitor.Top,
                info.rcMonitor.Right, info.rcMonitor.Bottom,
                dpi.DpiScaleX, dpi.DpiScaleY);
            return new Rect(left, top, width, height);
        }
        return FullMonitorRectDip();
    }

    private void ShowOverlay(bool showBubble = true)
    {
        if (!_screenAnnotateMode || _overlay == null || _bubble == null) return;
        _prevForeground = GetForegroundWindow();
        var rect = BubbleMonitorRectDip();
        _overlay.SetBoundsAtomic(rect); // one commit, no shift frames
        // Same place, same icon: align the overlay Screen button to
        // the centre the main Screen button was clicked at (kept
        // across bubble minimize/reopen), at the main UI scale.
        Point? centre = _screenButtonCentreDip is { } c
            ? new Point(c.X - rect.Left, c.Y - rect.Top)
            : null;
        _overlay.ResetToolbarPosition(centre, _uiScale);
        _overlay.SetToolbarVisible(false); // bubble panel is the toolbar
        if (!_overlayGestureHold)
        {
            _overlayGestureHold = true;
            GestureSvc.Acquire("screen-overlay");
        }
        _overlay.Show();
        _overlay.Activate();
        _overlay.Focus();
        // Bubble + panel stay above the ink overlay (except
        // during capture, when it must not appear in the shot).
        if (showBubble && _bubble != null)
        {
            _bubble.Topmost = true;
            if (!_bubble.IsVisible) _bubble.Show();
        }
    }

    private void EnsureOverlayForTool(bool showBubble = true)
    {
        if (_overlay is not { IsVisible: true })
            ShowOverlay(showBubble);
    }

    /// <summary>Bubble panel actions (points 4+5). Pen and
    /// options keep the panel open; slide-add closes it (in
    /// the bubble) and returns to the new slide selected.</summary>
    private async void OnBubblePanelAction(string action)
    {
        try
        {
            DiagSvc.Log("screen", "bubble panel action=" + action);
            switch (action)
            {
                case "return":
                    ExitScreenAnnotateMode();
                    break;
                case "pen":
                case "highlighter":
                case "laser":
                case "eraser":
                    EnsureOverlayForTool();
                    _overlay!.SelectToolByName(action);
                    _bubble?.SetActiveTool(action);
                    break;
                case "pointer":
                    // Use the app behind: ink overlay away,
                    // bubble + panel stay.
                    _overlay?.FinishActiveInput(); // PR3 TS-12
                    _overlay?.Hide();
                    ReleaseOverlayGestureHold();
                    _bubble?.SetActiveTool("pointer");
                    break;
                case "undo":
                    _overlay?.UndoInk();
                    break;
                case "clear":
                    _overlay?.ClearInkPublic();
                    break;
                case "screenshot":
                    // Bubble must not appear in the capture.
                    _bubble?.Hide();
                    EnsureOverlayForTool(showBubble: false);
                    _overlay!.StartFreeScreenshot();
                    break;
                case "slide":
                    _bubble?.Hide();
                    EnsureOverlayForTool(showBubble: false);
                    await _overlay!.AddSlideAsync();
                    if (_screenAnnotateMode)
                        ExitScreenAnnotateMode();
                    break;
            }
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "OnBubblePanelAction");
            if (_screenAnnotateMode) _bubble?.Show();
        }
    }

    /// <summary>
    /// Inserts an annotated screenshot as a new image page right after
    /// the current page (annotatable, exportable, autosaved; PNG bytes
    /// stored beside the autosave JSON). Returns false when no document
    /// is open so the overlay just saves the PNG instead.
    /// </summary>
    private bool InsertScreenshotPage(ScreenshotInsert shot)
    {
        if (_doc == null || CurrentEntry == null || shot.PngBytes.Length == 0)
            return false;
        try
        {
            int pxW = shot.PixelWidth, pxH = shot.PixelHeight;
            if (pxW <= 0 || pxH <= 0) return false;
            var current = CurrentEntry;
            // New slide same size as current; the screen
            // annotation lands fitted with a margin, aspect
            // ratio preserved exactly, as a free image the
            // teacher can move / corner-resize (ratio kept).
            // Prior ink is never flattened into it.
            var entry = Models.PageEntry.Blank(
                current.WidthPt, current.HeightPt, "#FFFFFFFF");
            string file = AutosaveSvc.SavePageImage(
                _doc.SourcePath,
                "img-" + Guid.NewGuid().ToString("N"),
                shot.PngBytes);
            Services.ImageAnnotationImage.Register(file, shot.Bitmap);
            var (fx, fy, fw, fh) = Models.BubblePanelLogic
                .FitWithMargin(current.WidthPt, current.HeightPt,
                               pxW, pxH);
            var stroke = new Stroke
            {
                Kind = ShapeKind.Image,
                ImageFile = file,
                PageId = entry.Id,
                NoStroke = true,
                Points = new List<InkPoint>
                {
                    new(fx, fy), new(fx + fw, fy),
                    new(fx + fw, fy + fh), new(fx, fy + fh),
                },
            };
            int index = _page + 1;
            stroke.Page = index;
            _pages.Insert(index, entry);
            _strokes.Add(stroke);
            // One-step undo: page + image together.
            PushUndo(new UndoEntry(new() { stroke }, new(),
                Page: new PageOp(entry, index, true,
                                 new List<Stroke> { stroke })));
            AfterSequenceChanged(index);
            RefreshCanvasStrokes();
            Canvas?.SetSelection(new[] { stroke }, showBar: true);
            ScheduleAutosave();
            DiagSvc.Log("screen",
                $"slideAdd marginFit {fw:0}x{fh:0}pt ratio={fw / fh:0.000} px={pxW}x{pxH}");
            return true;
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "InsertScreenshotPage");
            return false;
        }
    }

    /// <summary>Free-screenshot crop onto the EXISTING slide as a
    /// free-scale image annotation (centred, aspect kept), then
    /// return to AnyInk with it selected so the teacher can drag
    /// corners/edges to scale it by hand at once.</summary>
    private bool PasteScreenshotOnSlide(ScreenshotInsert shot)
    {
        if (_doc == null || CurrentEntry == null || shot.PngBytes.Length == 0)
            return false;
        try
        {
            string file = AutosaveSvc.SavePageImage(
                _doc.SourcePath, "img-" + Guid.NewGuid().ToString("N"),
                shot.PngBytes);
            Services.ImageAnnotationImage.Register(file, shot.Bitmap);
            var entry = CurrentEntry;
            var stroke = new Stroke
            {
                Kind = ShapeKind.Image,
                ImageFile = file,
                Page = _page,
                PageId = entry.Id,
                NoStroke = true,
                Points = ScreenSvc.FitQuad(
                    entry.WidthPt, entry.HeightPt,
                    shot.PixelWidth, shot.PixelHeight),
            };
            _strokes.Add(stroke);
            PushUndo(new UndoEntry(new() { stroke }, new()));
            RefreshCanvasStrokes();
            Canvas?.SetSelection(new[] { stroke }, showBar: true);
            ScheduleAutosave();
            ExitScreenAnnotateMode(); // back to the slide to scale it
            return true;
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "PasteScreenshotOnSlide");
            return false;
        }
    }

    private void MinimizeOverlayToBubble()
    {
        if (!_screenAnnotateMode || _overlay == null || _bubble == null) return;
        ReleaseOverlayGestureHold();
        _overlay.FinishActiveInput(); // PR3 TS-12
        _overlay.Hide(); // ink preserved inside the overlay window
        _bubble.Show();
        // Give focus back to the app the teacher was using, best effort.
        if (_prevForeground != IntPtr.Zero)
            SetForegroundWindow(_prevForeground);
    }

    private void ExitScreenAnnotateMode()
    {
        if (!_screenAnnotateMode) return;
        _screenAnnotateMode = false;
        ReleaseOverlayGestureHold();
        _overlay?.FinishActiveInput(); // PR3 TS-12
        // Tool sync: never return stuck in screen eraser;
        // pen is the home tool again on the main toolbar.
        if (_overlay?.CurrentToolName == "eraser")
            SelectTool(ToolKind.Pen);
        _overlay?.Hide();
        _bubble?.CollapsePanel();
        _bubble?.Hide();
        // Return exactly where the teacher was: the window was only
        // hidden, so fullscreen bounds, page, zoom/pan and the bottom
        // toolbar position are already identical. Reassert topmost
        // for the fullscreen case (Explorer may have reclaimed it).
        if (_screenReturnFullscreen && _fullscreen)
            Topmost = true;
        // Title/top bar fixed in its place: restore the exact
        // bounds/state/chrome captured on entering Screen, under
        // redraw suppression, so Show() cannot present a shifted
        // intermediate frame. (Assumption: "title bar" = main
        // window title/top bar; overlay has no title bar, and its
        // toolbar lift was removed separately.)
        IntPtr hwnd = new System.Windows.Interop
            .WindowInteropHelper(this).Handle;
        bool suppressed = SuppressRedraw(hwnd, true);
        try
        {
            TopBar.Visibility = _screenReturnTopBarVis;
            if (TabBar != null) TabBar.Visibility = _screenReturnTabBarVis;
            WindowStyle = _screenReturnStyle;
            ResizeMode = _screenReturnResize;
            if (WindowState != WindowState.Normal)
                WindowState = WindowState.Normal;
            double dx = Math.Abs(Left - _screenReturnBounds.Left);
            double dy = Math.Abs(Top - _screenReturnBounds.Top);
            if (dx > 0.5 || dy > 0.5
                || Math.Abs(Width - _screenReturnBounds.Width) > 0.5
                || Math.Abs(Height - _screenReturnBounds.Height) > 0.5)
                SetWindowBoundsAtomic(_screenReturnBounds,
                    _screenReturnTopmost);
            if (_screenReturnState == WindowState.Maximized)
                WindowState = WindowState.Maximized;
            Topmost = _screenReturnFullscreen && _fullscreen
                ? true : _screenReturnTopmost;
            AnchorToolbar(); // flush bottom-centre, as always
            Show();
            UpdateLayout();
            DiagSvc.Artefact(
                Models.ToolArtefact.ScreenTitleBarFixed,
                $"delta={dx:0.0},{dy:0.0} bounds={Left:0},{Top:0} {Width:0}x{Height:0}");
        }
        finally
        {
            if (suppressed) SuppressRedraw(hwnd, false);
        }
        Activate();
        Focus();
    }

    private void ReleaseOverlayGestureHold()
    {
        if (!_overlayGestureHold) return;
        _overlayGestureHold = false;
        GestureSvc.Release("screen-overlay-end");
    }

    /// <summary>Called from OnClosing so bubble/overlay never keep the
    /// process alive after the main window closes.</summary>
    private void CloseScreenAnnotateWindows()
    {
        if (_overlay != null) _overlay.AllowClose = true;
        if (_bubble != null) _bubble.AllowClose = true;
        try { _overlay?.Close(); } catch { /* shutting down anyway */ }
        try { _bubble?.Close(); } catch { /* shutting down anyway */ }
        _overlay = null;
        _bubble = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, int flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
