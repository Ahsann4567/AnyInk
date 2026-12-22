using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AhsAnnotate.Models;

namespace AhsAnnotate;

/// <summary>
/// Premium interactive dock (adapted master prompt, v1.0.1 trial):
/// frosted glass dock (XAML), mouse-only magnification with rise +
/// glow, floating tool-name pill on hover/select, press feedback and
/// an active dot under the selected tool.
///
/// Smartboard adaptations (why not a literal macOS dock):
/// - Magnification is RenderTransform only: layout never shifts, so
///   neighbouring buttons never move under a finger.
/// - Touch / finger-as-stylus never magnifies (hover does not exist
///   on the board); touch only gets press feedback + the label.
/// - No backdrop blur (WPF has none cheaply; the adaptive glass
///   gradient + inner highlight carries the frosted look, cached).
/// - Tier 0 (software rendering) / animations off: no magnification,
///   no fades — label and dot still work, zero per-frame cost.
/// All tools, order, handlers and shortcuts are untouched.
/// </summary>
public partial class MainWindow
{
    private sealed class DockTransform
    {
        public readonly ScaleTransform Scale = new(1, 1);
        public readonly TranslateTransform Move = new();
        public double Base = 1.0;
        public double HoverX = double.NaN; // NaN = not hovering
        public bool Pressed;
        // Neighbour overlap cap (DockLogic.OverlapCap), refreshed
        // from the actual dock geometry: magnification and the
        // selected base can never make neighbours touch.
        public double Cap = DockLogic.MaxTotalScale;
    }

    // Weak keys: screen-annotate / popover buttons come and go.
    private static readonly ConditionalWeakTable<Button, DockTransform>
        _dockTransforms = new();

    private static DockTransform TransformFor(Button button)
    {
        if (_dockTransforms.TryGetValue(button, out var t)) return t;
        t = new DockTransform();
        button.RenderTransformOrigin = new Point(0.5, 0.5);
        button.RenderTransform = new TransformGroup
        {
            Children = { t.Scale, t.Move },
        };
        _dockTransforms.Add(button, t);
        return t;
    }

    /// <summary>Selected-state base scale (tool 1.14, colour 1.12,
    /// picker 1.05). Replaces the old direct RenderTransform writes
    /// so magnification/press compose with selection instead of
    /// overwriting it.</summary>
    internal static void SetDockBaseScale(Button button, double scale)
    {
        var t = TransformFor(button);
        if (Math.Abs(t.Base - scale) < 0.001) return;
        t.Base = scale;
        ApplyDockTransform(button, t, animate: false);
    }

    private static bool DockAnimated =>
        Services.GraphicsInfo.Tier >= 1 && SystemParameters.ClientAreaAnimation;

    private static void ApplyDockTransform(Button button, DockTransform t,
                                           bool animate)
    {
        double target, rise;
        if (!button.IsEnabled)
        {
            // Disabled: no magnification, no press shrink, no rise
            // — rests at its capped base however close the mouse.
            target = DockLogic.TotalScale(t.Base, 0, pressed: false,
                                          t.Cap, enabled: false);
            rise = 0.0;
        }
        else if (double.IsNaN(t.HoverX) || !DockAnimated)
        {
            target = Math.Min(t.Base * (t.Pressed ? 0.92 : 1.0), t.Cap);
            rise = t.Pressed ? 1.0 : 0.0;
        }
        else
        {
            target = DockLogic.TotalScale(t.Base, t.HoverX, t.Pressed,
                                          t.Cap);
            rise = DockLogic.RiseDip(t.HoverX) + (t.Pressed ? 2.0 : 0.0);
        }
        if (animate && DockAnimated)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(140));
            t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(target, dur) { EasingFunction = ease });
            t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(target, dur) { EasingFunction = ease });
            t.Move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(rise, dur) { EasingFunction = ease });
        }
        else
        {
            t.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            t.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            t.Move.BeginAnimation(TranslateTransform.YProperty, null);
            t.Scale.ScaleX = t.Scale.ScaleY = target;
            t.Move.Y = rise;
        }
    }

    // ----- Dock items / geometry -----
    private sealed record DockItem(FrameworkElement Element, double CenterX,
                                   double Width, string Label);
    private readonly List<DockItem> _dockItems = new();
    private readonly HashSet<FrameworkElement> _dockWired = new();
    private bool _dockReady;
    private FrameworkElement? _dockHover;
    private FrameworkElement? _dockFocus;
    private FrameworkElement? _dockLabelOwner;
    private DateTime _dockTouchAt = DateTime.MinValue;
    private DispatcherTimer? _dockLabelTimer;
    private FrameworkElement? _dockLabelAnchor;

    private void InitDock()
    {
        if (_dockReady || ToolbarContent == null || ToolbarGlass == null)
            return;
        _dockReady = true;
        _dockLabelTimer = new DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(1200) };
        _dockLabelTimer.Tick += (_, _) =>
        {
            _dockLabelTimer.Stop();
            if (_dockHover == null && _dockFocus == null)
                HideDockLabel();
        };

        RefreshDockItems();

        ToolbarGlass.MouseMove += Dock_MouseMove;
        ToolbarGlass.MouseLeave += (_, _) => EndDockHover();
        ToolbarContent.SizeChanged += (_, _) =>
        {
            RefreshDockItems();
            PositionDockIndicator();
            PositionDockLabel(); // label stays middle-aligned
        };
        // No LayoutUpdated tree-walk per layout pass (latency):
        // SizeChanged + tool-select refresh centres instead.
        PositionDockIndicator();
    }

    private bool DockCentresStale()
    {
        // Cheap check: visible-item count vs cached count.
        int visible = 0;
        CountVisible(ToolbarContent, ref visible);
        return visible != _dockItems.Count;
    }

    private static void CountVisible(Panel? panel, ref int count)
    {
        if (panel == null) return;
        foreach (UIElement child in panel.Children)
        {
            if (child is Panel sub) CountVisible(sub, ref count);
            else if (child is FrameworkElement fe
                     && fe.Visibility == Visibility.Visible
                     && (fe is Button || fe.Name == "Grip"))
                count++;
        }
    }

    private void RefreshDockItems()
    {
        _dockItems.Clear();
        if (ToolbarContent == null) return;
        double x = 0;
        CollectDockItems(ToolbarContent, ref x);
        // Fit/tab buttons only appear in fullscreen: wire on arrival.
        foreach (var item in _dockItems)
            if (_dockWired.Add(item.Element))
                WireDockItem(item.Element);
        UpdateDockCaps(mouseX: null);
    }

    /// <summary>Recompute every dock button's overlap cap from its
    /// actual neighbours (widths + centre pitch), so no pair of
    /// neighbours can touch at any magnification or selected-base
    /// scale. With a mouse position, neighbour scales are their
    /// hover targets at that position; resting, they are their
    /// base scales. Caps only ever limit growth (floored at 1.0
    /// in DockLogic), so plain neighbours never shrink at rest.
    /// Applying after a cap change keeps a newly-selected button
    /// capped even before the next mouse move.</summary>
    private void UpdateDockCaps(double? mouseX, bool apply = true)
    {
        for (int i = 0; i < _dockItems.Count; i++)
        {
            var item = _dockItems[i];
            if (item.Element is not Button button) continue;
            double cap = DockLogic.MaxTotalScale;
            for (int j = i - 1; j <= i + 1; j += 2)
            {
                if (j < 0 || j >= _dockItems.Count) continue;
                var neighbour = _dockItems[j];
                double neighbourScale = 1.0;
                if (neighbour.Element is Button nb
                    && nb.Name != "ScreenToolbarBtn")
                {
                    var nt = TransformFor(nb);
                    neighbourScale = mouseX is { } mx && DockAnimated
                        ? DockLogic.TotalScale(
                            nt.Base, mx - neighbour.CenterX, nt.Pressed,
                            enabled: nb.IsEnabled)
                        : Math.Min(nt.Base, DockLogic.MaxTotalScale);
                }
                cap = Math.Min(cap, DockLogic.OverlapCap(
                    item.Width, neighbour.Width,
                    Math.Abs(neighbour.CenterX - item.CenterX),
                    neighbourScale));
            }
            var t = TransformFor(button);
            if (Math.Abs(t.Cap - cap) < 0.0005) continue;
            t.Cap = cap;
            // During mouse-move the magnification loop right after
            // applies every near button with its new cap; applying
            // here too would restart each animation twice.
            if (apply)
                ApplyDockTransform(button, t, animate: mouseX != null);
        }
    }

    private void CollectDockItems(Panel panel, ref double x)
    {
        foreach (UIElement child in panel.Children)
        {
            if (child is not FrameworkElement fe) continue;
            if (fe.Visibility != Visibility.Visible) continue;
            double w = fe.ActualWidth;
            if (w <= 0) w = fe.Width > 0 ? fe.Width : 40;
            if (fe is Panel sub)
            {
                double inner = x + fe.Margin.Left;
                CollectDockItems(sub, ref inner);
                x = inner + fe.Margin.Right;
                continue;
            }
            double center = x + fe.Margin.Left + w / 2;
            if (fe is Button || fe.Name == "Grip")
            {
                string label = DockLogic.LabelFor(
                    fe.Name, (fe as Button)?.Tag as string,
                    fe.ToolTip as string);
                _dockItems.Add(new DockItem(fe, center, w, label));
            }
            x += fe.Margin.Left + w + fe.Margin.Right;
        }
    }

    /// <summary>Label to show for a dock item right now. Thickness
    /// circles show their point value ("1 pt" / "2 pt" / "3 pt", the
    /// actual value a click sets — highlighter levels while it is
    /// active), never the word "Thickness". Colour buttons have NO
    /// name label (empty = show nothing). Everything else uses its
    /// cached short label (Undo/Redo included).</summary>
    private string DockLabelFor(DockItem item)
    {
        if (item.Element is Button button &&
            button.Name.StartsWith("ThicknessBtn") &&
            int.TryParse(button.Name.AsSpan("ThicknessBtn".Length),
                         out int index) &&
            index >= 0 && index < InkPalette.PenThicknessPresets.Length)
        {
            double pt = _tool == ToolKind.Highlighter
                ? InkPalette.HighlighterThicknessPresets[index]
                : InkPalette.PenThicknessPresets[index];
            return DockLogic.ThicknessLabel(pt);
        }
        // Pen / Shapes labels name the armed subtype (the badge on
        // the button), resolved live like the thickness value.
        if (item.Element == PenBtn)
            return _tool == ToolKind.Stamp
                ? PenSubtypeName() : "Pen: " + PenSubtypeName();
        if (item.Element == ShapesBtn)
            return "Shapes: " + ShapeSubtypeName();
        return item.Label;
    }

    /// <summary>Live centre of a dock button in DockOverlay space,
    /// measured from the actual layout at show time. The cached
    /// CenterX can be stale (collected before layout / after a
    /// UiScale change), which put Highlighter/Eraser labels over
    /// Pointer/Pen. Falls back to the cache if not connected.</summary>
    private double LiveCenterX(DockItem item) =>
        LiveCenterX(item.Element, item.CenterX);

    private double LiveCenterX(FrameworkElement element, double fallback = 0)
    {
        try
        {
            if (DockOverlay != null && element.ActualWidth > 0)
                // DockOverlay is a SIBLING of ToolbarContent, not an
                // ancestor of the buttons: TransformToAncestor threw
                // every time and the fallback 0 pinned every label
                // pill to the dock's left edge (board video). 
                // TransformToVisual works across siblings.
                return element.TransformToVisual(DockOverlay)
                    .Transform(new Point(element.ActualWidth / 2,
                                         element.ActualHeight / 2)).X;
        }
        catch (InvalidOperationException) { }
        return fallback;
    }

    private void ShowDockLabelFor(DockItem item, bool transient = false)
    {
        // Disabled buttons show no label (hover, touch, keyboard).
        if (item.Element is Button { IsEnabled: false }) return;
        _dockLabelOwner = item.Element;
        ShowDockLabel(DockLabelFor(item), item.Element, transient);
    }

    /// <summary>Press feedback label: thickness shows its pt value
    /// and Undo/Redo show their names on click/tap too, not only
    /// on hover. Colour presses show nothing.</summary>
    private void ShowPressDockLabel(Button button)
    {
        if (!button.IsEnabled) return;
        if (button.Name is not ("UndoBtn" or "RedoBtn") &&
            !button.Name.StartsWith("ThicknessBtn"))
            return;
        var item = _dockItems.FirstOrDefault(i => i.Element == button);
        if (item != null) ShowDockLabelFor(item, transient: true);
    }

    private void WireDockItem(FrameworkElement element)
    {
        // The floating pill replaces the native tooltip on the dock
        // (two labels would overlap); detailed hints stay in popovers.
        ToolTipService.SetIsEnabled(element, false);
        element.MouseEnter += (_, e) =>
        {
            if (e.StylusDevice != null) return; // finger-as-stylus
            if (element is Button { IsEnabled: false }) return;
            _dockHover = element;
            var item = _dockItems.FirstOrDefault(i => i.Element == element);
            if (item != null) ShowDockLabelFor(item);
        };
        element.MouseLeave += (_, _) =>
        {
            if (_dockHover == element) _dockHover = null;
            if (!_dockLabelTimer!.IsEnabled && _dockFocus == null)
                HideDockLabel();
        };
        element.GotKeyboardFocus += (_, _) =>
        {
            if (element is Button { IsEnabled: false }) return;
            _dockFocus = element;
            var item = _dockItems.FirstOrDefault(i => i.Element == element);
            if (item != null) ShowDockLabelFor(item);
        };
        element.LostKeyboardFocus += (_, _) =>
        {
            // Keyboard label hides when focus leaves (it used to
            // stay up until the next hover/timer).
            if (_dockFocus == element) _dockFocus = null;
            if (_dockLabelOwner == element && _dockHover == null)
                HideDockLabel();
        };
        element.IsEnabledChanged += (_, _) =>
        {
            // Became disabled while hovered/focused/pressed: drop
            // magnification, press, hover and label at once.
            if (element is not Button button || button.IsEnabled)
                return;
            if (_dockHover == element) _dockHover = null;
            if (_dockFocus == element) _dockFocus = null;
            var t = TransformFor(button);
            t.HoverX = double.NaN;
            t.Pressed = false;
            ApplyDockTransform(button, t, animate: true);
            if (_dockLabelOwner == element) HideDockLabel();
        };
        if (element is Button button)
        {
            // handledEventsToo: thickness circles mark press handled.
            button.AddHandler(PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler((_, e) =>
                {
                    if (e.StylusDevice != null) return;
                    SetDockPressed(button, true);
                    ShowPressDockLabel(button);
                }), handledEventsToo: true);
            button.AddHandler(PreviewMouseLeftButtonUpEvent,
                new MouseButtonEventHandler((_, _) =>
                    SetDockPressed(button, false)), handledEventsToo: true);
            button.PreviewTouchDown += (_, _) =>
            {
                if (!button.IsEnabled) return;
                _dockTouchAt = DateTime.UtcNow;
                EndDockHover();
                SetDockPressed(button, true);
                var item = _dockItems.FirstOrDefault(
                    i => i.Element == button);
                if (item != null) ShowDockLabelFor(item, transient: true);
            };
            button.PreviewTouchUp += (_, _) => SetDockPressed(button, false);
            button.PreviewStylusDown += (_, _) => ShowPressDockLabel(button);
            button.MouseLeave += (_, _) => SetDockPressed(button, false);
        }
    }

    private void SetDockPressed(Button button, bool pressed)
    {
        // Screen stays exactly in place at exactly its size (the
        // overlay Screen button aligns to it): no press shrink.
        if (button.Name == "ScreenToolbarBtn") return;
        if (pressed && !button.IsEnabled) return;
        var t = TransformFor(button);
        if (t.Pressed == pressed) return;
        t.Pressed = pressed;
        ApplyDockTransform(button, t, animate: true);
    }

    private double _dockLastMouseX = double.NaN;

    private void Dock_MouseMove(object sender, MouseEventArgs e)
    {
        // Mouse only: finger-as-stylus and fresh touch never magnify.
        if (e.StylusDevice != null || !DockAnimated
            || (DateTime.UtcNow - _dockTouchAt).TotalMilliseconds < 600)
            return;
        double mouseX = e.GetPosition(ToolbarContent).X;
        if (!double.IsNaN(_dockLastMouseX)
            && Math.Abs(mouseX - _dockLastMouseX) < 2)
            return;
        _dockLastMouseX = mouseX;
        UpdateDockCaps(mouseX, apply: false);
        DockItem? nearest = null;
        double nearestDist = double.MaxValue;
        foreach (var item in _dockItems)
        {
            double dist = Math.Abs(item.CenterX - mouseX);
            if (dist < nearestDist) { nearestDist = dist; nearest = item; }
            if (item.Element is not Button button) continue;
            // Screen never magnifies/rises: same place, same icon.
            if (button.Name == "ScreenToolbarBtn") continue;
            var t = TransformFor(button);
            // Disabled never magnifies (mouse-move distance alone
            // used to grow it; disabled buttons get no MouseEnter
            // but the glass still tracks the mouse over them).
            if (!button.IsEnabled)
            {
                if (!double.IsNaN(t.HoverX))
                {
                    t.HoverX = double.NaN;
                    ApplyDockTransform(button, t, animate: true);
                }
                continue;
            }
            double hoverX = mouseX - item.CenterX;
            // Far icons: settle once, no per-move animations.
            if (dist > 140 && double.IsNaN(t.HoverX)) continue;
            if (dist > 140)
            {
                t.HoverX = double.NaN;
                ApplyDockTransform(button, t, animate: true);
                continue;
            }
            if (!double.IsNaN(t.HoverX) &&
                Math.Abs(t.HoverX - hoverX) < 3) continue;
            t.HoverX = hoverX;
            ApplyDockTransform(button, t, animate: true);
        }
        if (nearest != null && DockGlow != null && ToolbarContent != null
            && nearest.Element is not Button { IsEnabled: false })
        {
            System.Windows.Controls.Canvas.SetLeft(DockGlow, LiveCenterX(nearest) - DockGlow.Width / 2);
            System.Windows.Controls.Canvas.SetTop(DockGlow, ToolbarContent.ActualHeight - 14);
            DockGlow.Opacity = 0.55;
        }
    }

    private void EndDockHover()
    {
        _dockLastMouseX = double.NaN;
        UpdateDockCaps(mouseX: null);
        foreach (var item in _dockItems)
        {
            if (item.Element is not Button button) continue;
            var t = TransformFor(button);
            if (double.IsNaN(t.HoverX)) continue;
            t.HoverX = double.NaN;
            ApplyDockTransform(button, t, animate: true);
        }
        if (DockGlow != null) DockGlow.Opacity = 0;
    }

    // ----- Floating label + active dot -----

    private void ShowDockLabel(string text, FrameworkElement? anchor,
                               bool transient = false)
    {
        if (DockLabel == null || DockLabelText == null
            || ToolbarContent == null)
            return;
        if (string.IsNullOrEmpty(text) || anchor == null)
        {
            HideDockLabel(); // colour buttons: no name label, ever
            return;
        }
        _dockLabelAnchor = anchor;
        if (DockLabelText.Text != text) DockLabelText.Text = text;
        DockLabel.Visibility = Visibility.Visible;
        PositionDockLabel();
        // Re-centre AFTER layout with the pill's real ActualWidth.
        // The old width cache was measured once (DesiredSize, which
        // includes the UiScale LayoutTransform) and reused in
        // design units, so on the scaled board the pill centre
        // drifted off its icon (Highlighter/Eraser over Pointer/Pen).
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(PositionDockLabel));
        if (DockAnimated)
        {
            DockLabel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, new Duration(
                    TimeSpan.FromMilliseconds(120))));
        }
        else DockLabel.Opacity = 1;
        if (transient)
        {
            _dockLabelTimer?.Stop();
            _dockLabelTimer?.Start();
        }
    }

    /// <summary>Centre the name pill exactly over its icon
    /// (middle-aligned), measured live from layout every time.</summary>
    private void PositionDockLabel()
    {
        if (DockLabel == null || _dockLabelAnchor == null
            || DockLabel.Visibility != Visibility.Visible)
            return;
        double w = DockLabel.ActualWidth;
        if (w <= 0)
        {
            DockLabel.Measure(new Size(double.PositiveInfinity,
                                       double.PositiveInfinity));
            // DesiredSize includes the UiScale LayoutTransform;
            // convert back to design units for Canvas coordinates.
            double scale = _uiScale > 0 ? _uiScale : 1;
            w = DockLabel.DesiredSize.Width / scale;
        }
        double dockW = DockOverlay?.ActualWidth > 0
            ? DockOverlay.ActualWidth
            : ToolbarContent?.ActualWidth ?? 0;
        System.Windows.Controls.Canvas.SetLeft(DockLabel,
            DockLogic.LabelLeft(LiveCenterX(_dockLabelAnchor), w, dockW));
        System.Windows.Controls.Canvas.SetTop(DockLabel, -42);
    }

    private void HideDockLabel()
    {
        _dockLabelOwner = null;
        _dockLabelAnchor = null;
        if (DockLabel == null) return;
        if (DockAnimated && DockLabel.Visibility == Visibility.Visible)
        {
            var fade = new DoubleAnimation(0, new Duration(
                TimeSpan.FromMilliseconds(140)));
            fade.Completed += (_, _) =>
            {
                if (_dockHover == null && _dockFocus == null)
                    DockLabel.Visibility = Visibility.Collapsed;
            };
            DockLabel.BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            DockLabel.Opacity = 0;
            DockLabel.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Called from SelectTool: label for ~1.2 s + active dot
    /// moves under the newly selected tool.</summary>
    private void OnDockToolSelected(ToolKind tool)
    {
        if (!_dockReady) return;
        if (DockCentresStale()) RefreshDockItems();
        else UpdateDockCaps(mouseX: null);
        PositionDockIndicator();
        var button = DockButtonFor(tool);
        var item = button == null ? null
            : _dockItems.FirstOrDefault(i => i.Element == button);
        if (item != null && _dockHover == null)
        {
            _dockLabelOwner = null; // transient, not focus/hover-owned
            ShowDockLabel(
                tool is ToolKind.Pen or ToolKind.Stamp or ToolKind.Shapes
                    ? DockLabelFor(item)
                    : DockLogic.ToolLabel(tool),
                item.Element, transient: true);
        }
    }

    private Button? DockButtonFor(ToolKind tool) => tool switch
    {
        ToolKind.Pointer => PointerBtn,
        ToolKind.Pen or ToolKind.Stamp => PenBtn,
        ToolKind.Highlighter or ToolKind.Laser => HighlighterBtn,
        ToolKind.Eraser => EraserBtn,
        ToolKind.Shapes => ShapesBtn,
        ToolKind.Select or ToolKind.Lasso => SelectBtn,
        _ => null,
    };

    private void PositionDockIndicator()
    {
        if (DockActiveDot == null || ToolbarContent == null) return;
        var button = DockButtonFor(_tool);
        var item = button == null ? null
            : _dockItems.FirstOrDefault(i => i.Element == button);
        if (item == null)
        {
            DockActiveDot.Visibility = Visibility.Collapsed;
            return;
        }
        DockActiveDot.Visibility = Visibility.Visible;
        System.Windows.Controls.Canvas.SetLeft(DockActiveDot, LiveCenterX(item) - 3);
        System.Windows.Controls.Canvas.SetTop(DockActiveDot, ToolbarContent.ActualHeight + 1);
    }
}
