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
    public event Action? MinimizeToBubbleRequested;
    public event Action? CloseToAppRequested;
    /// <summary>Annotated screenshot -> insert as page after the
    /// current slide. False when no document is open.</summary>
    public event Func<ScreenshotInsert, bool>? AddToSlidesRequested;

    /// <summary>Toolbar back to its own position: flush bottom-centre,
    /// exactly like the main window toolbar (grip drag is session-only).</summary>
    public void ResetToolbarPosition()
    {
        OverlayToolbar.HorizontalAlignment = HorizontalAlignment.Center;
        OverlayToolbar.VerticalAlignment = VerticalAlignment.Bottom;
        OverlayToolbar.Margin = new Thickness(0);
        SetActive(OvScreenBtn, true); // Screen toggle visibly on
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
    private bool _touchDrawing;
    private bool _erasing;
    // Erase drag = mask preview only; path cut once on lift.
    private List<Stroke>? _eraseSnapshot;
    private bool _commitEraseWhenDrained;
    private bool _stylusDown;
    private readonly Dictionary<int, (Point Pos, double Size)> _touches = new();
    private readonly PalmGestureMachine _palm = new();
    private bool _palmActive => _palm.IsErasing;
    private Point _palmLast;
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

    public ScreenAnnotateWindow()
    {
        InitializeComponent();
        BuildColorAndThickness();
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
            if (_stylusDown || _touches.Count > 0) return;
            BeginInput(e.GetPosition(Ink), 0.5);
            Ink.CaptureMouse();
            e.Handled = true;
        };
        Ink.MouseMove += (_, e) =>
        {
            if (_drawing || _erasing || _tool == OvTool.Laser)
                MoveInput(e.GetPosition(Ink), 0.5);
        };
        Ink.MouseLeftButtonUp += (_, e) =>
        {
            EndInput();
            Ink.ReleaseMouseCapture();
            e.Handled = true;
        };

        Ink.StylusDown += (_, e) =>
        {
            _stylusDown = true;
            if (_touchDrawing) { _touchDrawing = false; EndInput(); } // commit finger ink
            if (_palmActive) EndPalm();
            BeginInput(e.GetPosition(Ink), PressureOf(e));
            Ink.CaptureStylus();
            e.Handled = true;
        };
        Ink.StylusMove += (_, e) =>
        {
            if (_stylusDown) MoveInput(e.GetPosition(Ink), PressureOf(e));
            e.Handled = true;
        };
        Ink.StylusUp += (_, e) =>
        {
            _stylusDown = false;
            EndInput();
            Ink.ReleaseStylusCapture();
            if (_touches.Count > 0) TryBeginPalm();
            e.Handled = true;
        };

        Ink.TouchDown += OnTouchDown;
        Ink.TouchMove += OnTouchMove;
        Ink.TouchUp += OnTouchUp;

        OverlayGrip.MouseLeftButtonDown += (_, e) =>
        {
            _toolbarDragging = true;
            _toolbarDragStart = e.GetPosition(this);
            var pos = OverlayToolbar.TransformToAncestor(this).Transform(new Point(0, 0));
            _toolbarStartPos = pos;
            OverlayToolbar.HorizontalAlignment = HorizontalAlignment.Left;
            OverlayToolbar.VerticalAlignment = VerticalAlignment.Top;
            OverlayToolbar.Margin = new Thickness(pos.X, pos.Y, 0, 0);
            OverlayGrip.CaptureMouse();
            e.Handled = true;
        };
        OverlayGrip.MouseMove += (_, e) =>
        {
            if (!_toolbarDragging) return;
            var pos = e.GetPosition(this);
            var (x, y) = ChromeLogic.ClampPosition(
                _toolbarStartPos.X + pos.X - _toolbarDragStart.X,
                _toolbarStartPos.Y + pos.Y - _toolbarDragStart.Y,
                OverlayToolbar.ActualWidth, OverlayToolbar.ActualHeight,
                ActualWidth, ActualHeight);
            OverlayToolbar.Margin = new Thickness(x, y, 0, 0);
        };
        OverlayGrip.MouseLeftButtonUp += (_, e) =>
        {
            bool wasDragging = _toolbarDragging;
            _toolbarDragging = false;
            OverlayGrip.ReleaseMouseCapture();
            e.Handled = true;
            // Tap (no drag) on the six dots collapses the toolbar
            // into the round corner bubble, like the main window;
            // tapping that bubble reopens the overlay in place.
            var pos = e.GetPosition(this);
            if (wasDragging && ChromeLogic.IsTap(
                    pos.X - _toolbarDragStart.X, pos.Y - _toolbarDragStart.Y))
                MinimizeToBubbleRequested?.Invoke();
        };
        OverlayGrip.TouchDown += (_, e) =>
        {
            _gripTouchStart = e.GetTouchPoint(this).Position;
            e.Handled = true;
        };
        OverlayGrip.TouchUp += (_, e) =>
        {
            var pos = e.GetTouchPoint(this).Position;
            e.Handled = true;
            if (ChromeLogic.IsTap(pos.X - _gripTouchStart.X,
                                  pos.Y - _gripTouchStart.Y))
                MinimizeToBubbleRequested?.Invoke();
        };

        _laserTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _laserTimer.Tick += (_, _) =>
        {
            long cutoff = Environment.TickCount64 - 950;
            if (Ink.LaserTrail.RemoveAll(t => t.Born < cutoff) > 0)
                Ink.InvalidateVisual();
            if (Ink.LaserTrail.Count == 0) _laserTimer.Stop();
        };

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusPill.Visibility = Visibility.Collapsed;
        };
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
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 5, ShadowDepth = 1.6,
                    Opacity = 0.5, Color = Colors.Black
                },
            };
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["ToolButton"],
                Content = ellipse,
                ToolTip = "Colour",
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

        foreach (var thickness in Thicknesses)
        {
            double captured = thickness;
            var dot = new Ellipse
            {
                Width = Math.Min(22, thickness * 2.4),
                Height = Math.Min(22, thickness * 2.4),
                Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["ToolButton"],
                Content = dot,
                ToolTip = "Thickness",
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

    private static void SetActive(Button? button, bool active)
    {
        if (button == null) return;
        button.Background = active
            ? (Brush)Application.Current.Resources["AccentBrush"]
            : Brushes.Transparent;
        button.Foreground = active
            ? Brushes.White
            : (Brush)Application.Current.Resources["TextBrush"];
    }

    private void SelectTool(OvTool tool)
    {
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
    private void OvScreen_Click(object sender, RoutedEventArgs e) =>
        CloseToAppRequested?.Invoke(); // Screen toggle off: return as-was
    private void OvBubble_Click(object sender, RoutedEventArgs e) => MinimizeToBubbleRequested?.Invoke();
    private void OvClose_Click(object sender, RoutedEventArgs e) => CloseToAppRequested?.Invoke();

    private void OvUndo_Click(object sender, RoutedEventArgs e) => Undo();
    private void OvClear_Click(object sender, RoutedEventArgs e) => ClearInk();
    private async void OvShot_Click(object sender, RoutedEventArgs e) =>
        await CaptureAndUseAsync(addToSlides: false);
    private async void OvSlide_Click(object sender, RoutedEventArgs e) =>
        await CaptureAndUseAsync(addToSlides: true);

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
                _drawing = true;
                Ink.Current = new Stroke
                {
                    Color = _tool == OvTool.Highlighter ? _highlighterColor : _color,
                    Width = (_tool == OvTool.Highlighter ? _thickness * 4 : _thickness) * 1.25,
                    Opacity = _tool == OvTool.Highlighter ? 0.45 : 1.0,
                    IsHighlighter = _tool == OvTool.Highlighter,
                    PressureSensitive = _tool == OvTool.Pen,
                    Points = new List<InkPoint> { new(pos.X, pos.Y, pressure) },
                };
                Ink.InvalidateVisual();
                break;
            case OvTool.Eraser:
                _erasing = true;
                _eraseSnapshot ??= Ink.Strokes.ToList(); Ink.EndEraseSegment();
                EraseAt(pos, 22);
                break;
            case OvTool.Laser:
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
            Ink.InvalidateVisual();
        }
        else if (_erasing)
        {
            EraseAt(pos, 22);
        }
        else if (_tool == OvTool.Laser && Mouse.LeftButton == MouseButtonState.Pressed)
        {
            AddLaser(pos);
        }
    }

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
        _drawing = false;
        _erasing = false;
    }

    /// <summary>Partial erase: ink is cut for real under the hand,
    /// in real time (v0.6.4); undo snapshot taken at drag start.</summary>
    private void EraseAt(Point centre, double radius)
    {
        _eraseSnapshot ??= Ink.Strokes.ToList();
        Ink.PartialEraseSegment(centre, radius);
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

    private void OnTouchDown(object? sender, TouchEventArgs e)
    {
        if (_tool == OvTool.Pointer) return;
        var tp = e.GetTouchPoint(Ink);
        double size = Math.Max(tp.Size.Width, tp.Size.Height);
        _touches[e.TouchDevice.Id] = (tp.Position, size);
        e.Handled = true; // no mouse promotion: we handle touch ourselves

        if (_touchDrawing && _touches.Count > 1)
        { _touchDrawing = false; EndInput(); } // commit, never discard
        if (TryBeginPalm()) return;
        if (_palm.IsCandidate || _touches.Count > 1) return; // rub forming
        if (_touches.Count == 1 && !_stylusDown)
        {
            _touchDrawing = true;
            BeginInput(tp.Position,
                       InkDynamics.FingerPressure(size));
        }
    }

    private void OnTouchMove(object? sender, TouchEventArgs e)
    {
        var tp = e.GetTouchPoint(Ink);
        double size = Math.Max(tp.Size.Width, tp.Size.Height);
        if (_touches.ContainsKey(e.TouchDevice.Id))
            _touches[e.TouchDevice.Id] = (tp.Position, size);
        e.Handled = true;

        if (_palmActive) { MovePalm(); return; }
        if (_touchDrawing && _touches.Count == 1)
        {
            MoveInput(tp.Position, InkDynamics.FingerPressure(size));
            return;
        }
        if (TryBeginPalm()) return;
        if (_palm.IsCandidate || _touches.Count > 1) return;
        if (_touches.Count == 1 && !_stylusDown)
            MoveInput(tp.Position, InkDynamics.FingerPressure(size));
    }

    private void OnTouchUp(object? sender, TouchEventArgs e)
    {
        _touches.Remove(e.TouchDevice.Id);
        e.Handled = true;
        if (_palmActive)
        {
            if (_touches.Count == 0) EndPalm(); // pen live again, tool unchanged
            else MovePalm();
            return;
        }
        if (_touches.Count == 0) { _palm.Lift(); _touchDrawing = false; EndInput(); }
    }

    /// <summary>Pen selected + 2-finger/hand rub = eraser; lift = pen.</summary>
    private bool TryBeginPalm()
    {
        if (_palmActive) return true;
        if (_touches.Count == 0) return false;
        var pts = _touches.Values.Select(t => (t.Pos.X, t.Pos.Y)).ToList();
        var (cx, cy, _) = PalmLogic.Centroid(pts);
        bool stylusWriting = _stylusDown && (_drawing || _erasing);
        var phase = _palm.Observe(PalmTool, _touches.Count,
            _touches.Values.Max(t => t.Size), stylusWriting, cx, cy);
        if (phase != PalmPhase.Erasing) return false;
        BeginPalm();
        return true;
    }

    /// <summary>Second contact landed while finger-writing: discard
    /// the partial stroke so the rub never commits stray ink.</summary>
    private void CancelTouchStroke()
    {
        _touchDrawing = false;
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
        // A rub that started as a finger stroke/erase becomes a duster:
        // drop the in-progress stroke, keep already-erased ink undoable.
        if (Ink.Current != null) { Ink.Current = null; _drawing = false; }
        if (_erasing) { CommitErase(); _erasing = false; }
        _eraseSnapshot ??= Ink.Strokes.ToList(); Ink.EndEraseSegment();
        MovePalm(first: true);
    }

    private void MovePalm(bool first = false)
    {
        if (_touches.Count == 0) return;
        var pts = _touches.Values.Select(t => (t.Pos.X, t.Pos.Y)).ToList();
        var (cx, cy, spread) = PalmLogic.Centroid(pts);
        double radius = PalmLogic.EraseRadius(spread, _touches.Values.Max(t => t.Size));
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

    private void EndPalm()
    {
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
            {
                using var ms = new MemoryStream();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(ms);
                return ms.ToArray();
            });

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
                ScreenInkLogic.ScreenshotFileName(DateTime.Now));
            for (int n = 2; File.Exists(path); n++)
                path = IOPath.Combine(folder,
                    IOPath.GetFileNameWithoutExtension(
                        ScreenInkLogic.ScreenshotFileName(DateTime.Now)) + $"-{n}.png");
            await File.WriteAllBytesAsync(path, png);
            ShowStatus(addToSlides
                ? "No document open — screenshot saved: Pictures\\AnyInk\\" + IOPath.GetFileName(path)
                : "Screenshot saved: Pictures\\AnyInk\\" + IOPath.GetFileName(path));
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ScreenAnnotateScreenshot");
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
                    ExportService.DrawStrokeWpf(dc, stroke, 1.0);
            }
            var target = new RenderTargetBitmap(w, h,
                96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            target.Render(visual);
            target.Freeze();
            return (target, w, h);
        }
        finally
        {
            Show();
            Activate();
            Focus();
        }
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
