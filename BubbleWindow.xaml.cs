using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AhsAnnotate.Models;
using AhsAnnotate.Foundation;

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

    private bool _dragging;
    private bool _moved;
    private Point _dragStartScreen;
    private Point _windowStart;

    public BubbleWindow()
    {
        InitializeComponent();

        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Annotate over screen" };
        open.Click += (_, _) => Tapped?.Invoke();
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

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragging = true;
        _moved = false;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _windowStart = new Point(Left, Top);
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
        if (!_moved) Tapped?.Invoke();
        e.Handled = true;
    }

    // Smartboard finger / passive stylus: these arrive as touch or
    // stylus, not always as promoted mouse, so the bubble would not
    // float/drag at all on the board. Same drag-or-tap as mouse.
    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);
        _dragging = true; _moved = false;
        _dragStartScreen = PointToScreen(e.GetTouchPoint(this).Position);
        _windowStart = new Point(Left, Top);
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
        if (!_moved) Tapped?.Invoke();
        e.Handled = true;
    }
    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        // Real pen and finger-as-stylus both float the bubble.
        base.OnStylusDown(e);
        _dragging = true; _moved = false;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _windowStart = new Point(Left, Top);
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
        if (!_moved) Tapped?.Invoke();
        e.Handled = true;
    }
    private void DragTo(Point now)
    {
        double dx = now.X - _dragStartScreen.X;
        double dy = now.Y - _dragStartScreen.Y;
        if (!ChromeLogic.IsTap(dx, dy)) _moved = true;
        if (!_moved) return;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        Left = Math.Clamp(_windowStart.X + dx / dpi.DpiScaleX,
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - ActualWidth);
        Top = Math.Clamp(_windowStart.Y + dy / dpi.DpiScaleY,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - ActualHeight);
    }
}
