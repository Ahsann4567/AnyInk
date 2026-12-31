using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AhsAnnotate.Models;
using AhsAnnotate.Foundation;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AhsAnnotate;

/// <summary>
/// The small round floating bubble left on the desktop in
/// screen-annotation mode. The teacher uses any app/browser behind it;
/// tapping the bubble opens the transparent annotation overlay.
/// Dragging moves it. It never activates/steals focus on show.
/// </summary>
public partial class BubbleWindow : Window
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Same all-gestures/feedback block as the main window.
        AnyInkServices.Resolve<IGestureBlockService>()
            .ApplyEarly(
            (PresentationSource.FromVisual(this)
                as System.Windows.Interop.HwndSource)
                ?.Handle ?? IntPtr.Zero);
    }

    public bool AllowClose { get; set; }
    public event Action? Tapped;
    public event Action? BackToAppRequested;
    public event Action? ExitModeRequested;
    /// <summary>Panel action: return/pen/highlighter/laser/
    /// pointer/eraser/screenshot/slide/undo/clear.</summary>
    public event Action<string>? PanelAction;
    public event Action<string>? ColourPicked;
    public event Action<double>? ThicknessPicked;
    public bool PanelExpanded { get; private set; }
    private Rect _monitor = Rect.Empty;
    private double _bubbleLeft;
    private string _activeTool = "pen";
    private BubblePanelSide _panelSide = BubblePanelSide.Right;

    public void SetMonitorRect(Rect monitor) => _monitor = monitor;

    /// <summary>Tool state sync: panel highlights the live
    /// overlay tool; pen keeps the panel open.</summary>
    public void SetActiveTool(string tool)
    {
        _activeTool = tool;
        foreach (var (btn, name) in new[]
                 {
                     (PanelPenBtn, "pen"),
                     (PanelEraserBtn, "eraser"),
                     (PanelHighlighterBtn, "highlighter"),
                     (PanelLaserBtn, "laser"),
                     (PanelPointerBtn, "pointer"),
                 })
        {
            if (btn == null) continue;
            btn.FontWeight = name == tool
                ? FontWeights.Bold : FontWeights.Normal;
            btn.Opacity = name == tool ? 1.0 : 0.75;
        }
    }

    public void CollapsePanel()
    {
        if (PanelExpanded) TogglePanel();
    }

    /// <summary>Hidden-window reset: panel collapsed, bubble
    /// size restored, position untouched (caller places it).</summary>
    public void ResetPanelState()
    {
        PanelExpanded = false;
        PanelHost.Visibility = Visibility.Collapsed;
        Grid.SetColumn(BubbleHost, 0);
        Grid.SetColumn(PanelHost, 1);
        Width = BubblePanelLogic.BubbleSize;
        Height = BubblePanelLogic.BubbleSize;
    }

    private void TogglePanel()
    {
        if (!PanelExpanded) _bubbleLeft = Left;
        PanelExpanded = !PanelExpanded;
        PanelHost.Visibility = PanelExpanded
            ? Visibility.Visible : Visibility.Collapsed;
        double monLeft = _monitor.IsEmpty
            ? SystemParameters.VirtualScreenLeft : _monitor.Left;
        double monWidth = _monitor.IsEmpty
            ? SystemParameters.VirtualScreenWidth : _monitor.Width;
        var side = _panelSide = BubblePanelLogic.SideFor(
            _bubbleLeft, monLeft, monWidth);
        // Panel right of bubble normally; left near right edge.
        Grid.SetColumn(BubbleHost,
            side == BubblePanelSide.Left && PanelExpanded ? 1 : 0);
        Grid.SetColumn(PanelHost,
            side == BubblePanelSide.Left && PanelExpanded ? 0 : 1);
        PanelHost.Margin = side == BubblePanelSide.Left
            ? new Thickness(0, 0, 8, 0) : new Thickness(8, 0, 0, 0);
        var (left, width) = BubblePanelLogic.WindowBounds(
            _bubbleLeft, PanelExpanded, side);
        Left = left;
        Width = width;
        Height = PanelExpanded ? 560 : BubblePanelLogic.BubbleSize;
        if (PanelExpanded && !_monitor.IsEmpty
            && Top + Height > _monitor.Bottom)
            Top = Math.Max(_monitor.Top, _monitor.Bottom - Height);
        if (!PanelExpanded) Left = _bubbleLeft;
        Tapped?.Invoke();
    }

    private void PanelReturn_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("return");
    private void PanelPen_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("pen"); // panel stays open
    private void PanelEraser_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("eraser");
    private void PanelHighlighter_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("highlighter");
    private void PanelLaser_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("laser");
    private void PanelPointer_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("pointer");
    private void PanelUndo_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("undo");
    private void PanelClear_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("clear");
    private void PanelShot_Click(object sender, RoutedEventArgs e) =>
        PanelAction?.Invoke("screenshot");
    private void PanelSlide_Click(object sender, RoutedEventArgs e)
    {
        CollapsePanel(); // slide-add action closes the panel
        PanelAction?.Invoke("slide");
    }

    private void BuildPanelOptions()
    {
        foreach (string hex in new[]
                 { "#FFDC2626", "#FF2563EB", "#FF16A34A",
                   "#FF111827", "#FFFACC15" })
        {
            string captured = hex;
            var dot = new Ellipse
            {
                Width = 30, Height = 30,
                Fill = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString(hex)),
                Stroke = Brushes.Gray, StrokeThickness = 1,
            };
            var btn = new Button
            {
                Content = dot, Width = 42, Height = 42,
                Margin = new Thickness(2, 0, 2, 0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
            };
            Controls.PressOnce.Wire(btn);
            btn.Click += (_, _) => ColourPicked?.Invoke(captured);
            PanelColourRow.Children.Add(btn);
        }
        foreach (double thickness in InkPalette.PenThicknessPresets)
        {
            double captured = thickness;
            var btn = new Button
            {
                Content = thickness.ToString("0"),
                Width = 52, Height = 40,
                Margin = new Thickness(2, 0, 2, 0),
                FontSize = 14, FontWeight = FontWeights.SemiBold,
                ToolTip = "Pen thickness " + thickness.ToString("0"),
            };
            Controls.PressOnce.Wire(btn);
            btn.Click += (_, _) => ThicknessPicked?.Invoke(captured);
            PanelThicknessRow.Children.Add(btn);
        }
        foreach (var btn in new[]
                 {
                     PanelReturnBtn, PanelPenBtn, PanelEraserBtn,
                     PanelShotBtn, PanelSlideBtn, PanelUndoBtn,
                     PanelClearBtn, PanelHighlighterBtn,
                     PanelLaserBtn, PanelPointerBtn,
                 })
            if (btn != null) Controls.PressOnce.Wire(btn);
    }

    private bool _dragging;
    private bool _moved;
    private Point _dragStartScreen;
    private Point _windowStart;

    public BubbleWindow()
    {
        InitializeComponent();
        BuildPanelOptions();

        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Annotate over screen" };
        open.Click += (_, _) => { if (!PanelExpanded) TogglePanel(); };
        var back = new MenuItem { Header = "Back to AnyInk" };
        back.Click += (_, _) => BackToAppRequested?.Invoke();
        var exit = new MenuItem { Header = "Exit bubble mode" };
        exit.Click += (_, _) => ExitModeRequested?.Invoke();
        menu.Items.Add(open);
        menu.Items.Add(back);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        ContextMenu = menu;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Alt+F4 must not strand the app with every window hidden:
        // route to exit-mode unless the app itself is shutting down.
        if (!AllowClose)
        {
            e.Cancel = true;
            ExitModeRequested?.Invoke();
            return;
        }
        base.OnClosing(e);
    }

    private bool InPanel(object? source)
    {
        var el = source as DependencyObject;
        while (el != null)
        {
            if (el == PanelHost) return true;
            el = System.Windows.Media.VisualTreeHelper.GetParent(el);
        }
        return false;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (InPanel(e.OriginalSource)) { base.OnMouseLeftButtonDown(e); return; }
        base.OnMouseLeftButtonDown(e);
        _dragging = true;
        _moved = false;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _windowStart = new Point(Left, Top);
        _bubbleLeft = PanelExpanded ? _bubbleLeft : Left;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        DragTo(PointToScreen(e.GetPosition(this)));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        if (!_moved) TogglePanel();
        e.Handled = true;
    }

    // Smartboard finger / passive stylus: these arrive as touch or
    // stylus, not always as promoted mouse, so the bubble would not
    // float/drag at all on the board. Same drag-or-tap as mouse.
    protected override void OnTouchDown(TouchEventArgs e)
    {
        if (InPanel(e.OriginalSource)) { base.OnTouchDown(e); return; }
        base.OnTouchDown(e);
        _dragging = true; _moved = false;
        _dragStartScreen = PointToScreen(e.GetTouchPoint(this).Position);
        _windowStart = new Point(Left, Top);
        _bubbleLeft = PanelExpanded ? _bubbleLeft : Left;
        CaptureTouch(e.TouchDevice);
        e.Handled = true;
    }
    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        if (!_dragging) return;
        DragTo(PointToScreen(e.GetTouchPoint(this).Position));
        e.Handled = true;
    }
    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseTouchCapture(e.TouchDevice);
        if (!_moved) TogglePanel();
        e.Handled = true;
    }
    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        if (InPanel(e.OriginalSource)) { base.OnStylusDown(e); return; }
        // Real pen and finger-as-stylus both float the bubble.
        base.OnStylusDown(e);
        _dragging = true; _moved = false;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _windowStart = new Point(Left, Top);
        _bubbleLeft = PanelExpanded ? _bubbleLeft : Left;
        CaptureStylus();
        e.Handled = true;
    }
    protected override void OnStylusMove(StylusEventArgs e)
    {
        base.OnStylusMove(e);
        if (!_dragging) return;
        DragTo(PointToScreen(e.GetPosition(this)));
        e.Handled = true;
    }
    protected override void OnStylusUp(StylusEventArgs e)
    {
        base.OnStylusUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseStylusCapture();
        if (!_moved) TogglePanel();
        e.Handled = true;
    }
    private void DragTo(Point now)
    {
        double dx = now.X - _dragStartScreen.X;
        double dy = now.Y - _dragStartScreen.Y;
        if (!BubblePanelLogic.IsTap(dx / System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX, dy / System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleY)) _moved = true;
        if (!_moved) return;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        Left = Math.Clamp(_windowStart.X + dx / dpi.DpiScaleX,
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - ActualWidth);
        if (PanelExpanded)
            _bubbleLeft = Left + (_panelSide == BubblePanelSide.Left
                ? BubblePanelLogic.PanelWidth + BubblePanelLogic.PanelGap
                : 0);
        Top = Math.Clamp(_windowStart.Y + dy / dpi.DpiScaleY,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - ActualHeight);
    }
}
