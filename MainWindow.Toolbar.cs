using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using AhsAnnotate.Controls;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>Toolbar construction and behaviour: tools, the five front
/// colour slots, Note-style pen/highlighter popovers (thickness slider
/// + preview on top, pen tray bottom-left, colour grid right with
/// eyedropper), Air Command-style radial menu, draggable toolbar.</summary>
public partial class MainWindow
{
    // Five front slots: toolbar dots and popover grids are the same
    // slots, kept SEPARATE from custom colours (teacher request):
    // wheel / hex / recent / eyedropper set a custom ink colour and
    // never touch the main five. A slot changes only when its pencil
    // badge arms it for editing and then a colour is picked.
    private List<string> _palette = InkPalette.NormalizePalette(null);
    private int _penSlot;
    private int _highlighterSlot = 1;
    private string _color = InkPalette.DefaultFrontColors[0];
    private string _highlighterColor = InkPalette.DefaultFrontColors[1];
    private string _customColor = InkPalette.DefaultCustomColor;
    private string _customHighlighterColor = InkPalette.DefaultCustomColor;
    private bool _penCustom;
    private bool _highlighterCustom;
    private int? _editingSlot;
    private bool ActiveCustom
    {
        get => _tool == ToolKind.Highlighter ? _highlighterCustom : _penCustom;
        set { if (_tool == ToolKind.Highlighter) _highlighterCustom = value; else _penCustom = value; }
    }
    private List<string> _recentColors = new();
    private bool _syncingColor;
    private double _thickness = InkPalette.PenThicknessDefault;
    // Per-pen-type thickness memory (v0.7.3): each pen keeps its
    // own last thickness; _thickness is the current type's value
    // and the front circles + slider both mirror this one state.
    private readonly Dictionary<PenType, double> _thicknessByType = new();
    private double _highlighterThickness = InkPalette.HighlighterThicknessDefault;
    private PenType _penType = PenType.Fountain;
    private double _shapeThickness = InkPalette.ShapeThicknessDefault;
    private EraserMode _eraserMode = EraserMode.Partial;
    private StampKind _stamp = StampKind.Star;
    private double _stampSize = InkPalette.StampSizeDefault;
    private bool _selectionLasso = true; // Lasso is the priority
    private ToolKind _tool = ToolKind.Pen;
    private bool _toolUiSynced; // first SelectTool always syncs
    // Flip toolbar (teacher request): physical reorder of the
    // canonical children, persisted. Canonical lists are captured
    // once at build, before the first flip is applied.
    private bool _toolbarFlipped;
    private bool _thumbEraser;
    private List<UIElement>? _toolbarCanonical;
    private List<UIElement>? _colourCanonical;
    private List<UIElement>? _thicknessCanonical;

    private int SelectedSlot
    {
        get => _tool == ToolKind.Highlighter ? _highlighterSlot : _penSlot;
        set
        {
            if (_tool == ToolKind.Highlighter) _highlighterSlot = value;
            else _penSlot = value;
        }
    }

    private readonly List<(Button Button, Ellipse Dot, Ellipse Ring, int Slot)> _frontDots = new();
    private readonly List<(Button Button, Border Swatch, int Slot)> _slotButtons = new();
    private readonly List<(Button Button, Border Swatch)> _customButtons = new();
    private readonly List<(Button Button, Ellipse Dot, int Index)> _thicknessButtons = new();
    private readonly List<(Button Button, PenType Type)> _penTypeButtons = new();
    private readonly List<Shape> _penAccentShapes = new();
    private readonly List<Path> _penSampleStrokes = new();
    private readonly List<Shape> _hlAccentShapes = new();
    private Button? _laserTrayButton;
    private Button? _stampTrayButton;
    private readonly List<(Button Button, StampKind Kind)> _stampButtons = new();
    private Button? _highlighterTrayButton;

    private readonly List<(Button Button, ShapeKind Kind)> _shapeButtons = new();
    private ShapeKind _shape = ShapeKind.Line;
    /// <summary>Intelligent identification mode in the shapes picker:
    /// rough freehand shapes snap perfect (persisted).</summary>
    private bool _intelligentShapes = true;
    private Button? _intelligentCellButton;
    // Last-selected subtype badge signatures (toolbar Pen/Shapes
    // buttons): rebuild the badge only when the subtype changes.
    private string? _penSubtypeSig;
    private string? _shapeSubtypeSig;

    /// <summary>Where the next eyedropper tap lands: the active ink
    /// slot, or the page/background colour.</summary>
    private enum EyedropperTarget { InkSlot, PageColour }
    private EyedropperTarget _eyedropperTarget = EyedropperTarget.InkSlot;

    /// <summary>Tool to return to when the one-shot compass finishes.</summary>
    private ToolKind _toolBeforeCompass = ToolKind.Pen;

    private bool _toolbarDragging;
    private bool _toolbarDragMoved;
    private Point _toolbarDragStart;

    // Settings writes are debounced: slider/wheel drags update ink
    // instantly in memory, disk is written once the hand pauses.
    private DispatcherTimer? _inkSaveTimer;
    private bool _syncingThickness;
    // Thickness slider drags are LIGHT per sample (field + canvas
    // + preview dot/label only); the heavy sync — selection
    // restyle + undo entry, all-slider sync, settings save — is
    // deferred to drag completion / a short pause, once with the
    // final value instead of per sample.
    private DispatcherTimer? _thicknessCommitTimer;
    private bool _pendingPenCommit;
    private bool _pendingHlCommit;
    private bool _pendingShapeCommit;


    // ----- Slider drag ownership -----
    // A finger on the track was captured by the template
    // RepeatButton: value jumped once, moves swallowed (click
    // worked, drag did not). Own press/move/release for every
    // slider and map finger x -> value on each move
    // (SliderLogic). Keyboard/wheel stay stock.
    private readonly HashSet<Slider> _sliderDragWired = new();
    private Slider? _sliderDragging;
    private int _sliderTouchId = -1;
    internal bool PageSliderDragging =>
        _sliderDragging != null && _sliderDragging == PageSlider;

    private void WireSliderDrag(params Slider?[] sliders)
    {
        foreach (var slider in sliders)
        {
            if (slider == null || !_sliderDragWired.Add(slider))
                continue;
            var captured = slider;
            void SetFromX(double x)
            {
                double v = Models.SliderLogic.ValueFromPosition(
                    x, captured.ActualWidth, captured.Minimum,
                    captured.Maximum, captured.IsSnapToTickEnabled,
                    captured.TickFrequency);
                if (Math.Abs(v - captured.Value) > 0.0001)
                    captured.Value = v;
            }
            captured.PreviewTouchDown += (_, e) =>
            {
                if (_sliderDragging != null) return;
                _sliderDragging = captured;
                _sliderTouchId = e.TouchDevice.Id;
                e.TouchDevice.Capture(captured);
                Services.DiagnosticsLog.SliderDragStart();
                SetFromX(e.GetTouchPoint(captured).Position.X);
                e.Handled = true;
            };
            captured.PreviewTouchMove += (_, e) =>
            {
                if (_sliderDragging != captured
                    || e.TouchDevice.Id != _sliderTouchId) return;
                Services.DiagnosticsLog.SliderMove();
                SetFromX(e.GetTouchPoint(captured).Position.X);
                e.Handled = true;
            };
            void TouchEnd(TouchEventArgs e)
            {
                if (_sliderDragging != captured
                    || e.TouchDevice.Id != _sliderTouchId) return;
                _sliderDragging = null;
                _sliderTouchId = -1;
                e.TouchDevice.Capture(null);
                Services.DiagnosticsLog.SliderCommit();
                CommitPageSliderDrag(captured);
                e.Handled = true;
            }
            captured.PreviewTouchUp += (_, e) => TouchEnd(e);
            captured.TouchLeave += (_, e) => TouchEnd(e);
            captured.PreviewMouseDown += (_, e) =>
            {
                // Touch promotes to mouse: the touch path above
                // already owns that contact.
                if (_sliderDragging != null
                    || e.StylusDevice != null) return;
                _sliderDragging = captured;
                _sliderTouchId = -2;
                captured.CaptureMouse();
                Services.DiagnosticsLog.SliderDragStart();
                SetFromX(e.GetPosition(captured).X);
                e.Handled = true;
            };
            captured.PreviewMouseMove += (_, e) =>
            {
                if (_sliderDragging != captured
                    || _sliderTouchId != -2) return;
                Services.DiagnosticsLog.SliderMove();
                SetFromX(e.GetPosition(captured).X);
                e.Handled = true;
            };
            captured.PreviewMouseUp += (_, e) =>
            {
                if (_sliderDragging != captured
                    || _sliderTouchId != -2) return;
                _sliderDragging = null;
                _sliderTouchId = -1;
                captured.ReleaseMouseCapture();
                Services.DiagnosticsLog.SliderCommit();
                CommitPageSliderDrag(captured);
                e.Handled = true;
            };
        }
    }

    private void CommitPageSliderDrag(Slider slider)
    {
        // Page slider navigates once, on release (see
        // PageSlider_ValueChanged): every tick used to GoToPage
        // + render, which also fought the drag itself.
        if (slider != PageSlider || _doc == null) return;
        int target = (int)Math.Round(slider.Value) - 1;
        GoToPage(target,
            Models.ViewGeometry.EntryDirectionFor(_page, target));
    }

    private void BuildToolbar()
    {
        var settings = InkSettingsStore.Load();
        _palette = settings.Palette;
        _penSlot = settings.PenSlot;
        _highlighterSlot = settings.HighlighterSlot;
        _color = settings.PenColor;
        _highlighterColor = settings.HighlighterColor;
        _customColor = settings.CustomPenColor;
        _customHighlighterColor = settings.CustomHighlighterColor;
        _penCustom = _color != _palette[_penSlot];
        _highlighterCustom = _highlighterColor != _palette[_highlighterSlot];
        _penType = settings.PenType;
        foreach (var type in Enum.GetValues<PenType>())
            _thicknessByType[type] = settings.ThicknessFor(type);
        _thickness = _thicknessByType[_penType];
        _highlighterThickness = settings.HighlighterThickness;
        _intelligentShapes = settings.IntelligentIdentification;
        _shapeThickness = settings.ShapeThickness;
        _eraserMode = settings.EraserMode;
        _stamp = settings.Stamp;
        _stampSize = settings.StampSize;
        _selectionLasso = settings.SelectionLasso;
        _toolbarFlipped = settings.ToolbarFlipped;
        _thumbEraser = settings.ThumbEraserEnabled;

        _inkSaveTimer = new DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(450) };
        _inkSaveTimer.Tick += (_, _) => { _inkSaveTimer.Stop(); SaveInkSettings(); };

        InstallGlossyToolIcons();
        for (int slot = 0; slot < InkPalette.SlotCount; slot++)
            ColorPanel?.Children.Add(MakeFrontDot(slot));
        BuildSlotGrid(PenSlotPanel);
        BuildSlotGrid(HlSlotPanel);
        BuildSlotGrid(ShapeSlotPanel); // same front five, shapes picker

        // Toolbar three circles: small/medium/large for the active
        // tool (pen presets, highlighter presets while it is
        // active, shape presets 2/4.5/8 while Shapes is active).
        for (int i = 0; i < 3; i++)
            ThicknessPanel?.Children.Add(MakeThicknessCircle(i));

        // Pen tray, Note-style: realistic pens standing in a tray.
        foreach (var type in new[]
                 { PenType.Pencil, PenType.Fountain, PenType.Brush })
            PenTypePanel?.Children.Add(MakePenTrayButton(type));
        // Marker is gone (same job as highlighter): Stamp takes its
        // tray place, Note-style — tap an icon, tap the slide.
        _stampTrayButton = MakeStampTrayButton();
        PenTypePanel?.Children.Add(_stampTrayButton);
        BuildStampPanel();

        // Highlighter tray: the highlighter itself + laser pointer
        // (laser lives in the highlighter options, teacher's request).
        _highlighterTrayButton = MakeHighlighterTrayButton();
        HlTrayPanel?.Children.Add(_highlighterTrayButton);
        _laserTrayButton = MakeLaserTrayButton();
        HlTrayPanel?.Children.Add(_laserTrayButton);

        // Shapes picker, Note intelligent-identification layout:
        // intelligent cell first, then the shape icon grid in the
        // reference order. Icons only, name in the tooltip.
        _intelligentCellButton = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = MakeIcon("IconIntelligent", null, 26),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinHeight = 52,
            Margin = new Thickness(3),
            ToolTip = "Intelligent identification — draw a rough circle, " +
                      "rectangle, triangle, line or arrow; it snaps perfect"
        };
        _intelligentCellButton.Click += (_, _) => SetIntelligentShapes(true);
        ShapePanel?.Children.Add(_intelligentCellButton);

        var shapeIcons = new (ShapeKind Kind, string Icon, string Name, string Hint)[]
        {
            (ShapeKind.Circle, "IconShapeCircle", "Circle", "drag out from the centre"),
            (ShapeKind.Ellipse, "IconShapeEllipse", "Ellipse", "drag the box; Shift = circle"),
            (ShapeKind.Rectangle, "IconShapeRect", "Rectangle", "drag the box; Shift = square"),
            (ShapeKind.RightTriangle, "IconShapeRightTriangle", "Right triangle", "drag the box"),
            (ShapeKind.Trapezoid, "IconShapeTrapezoid", "Trapezoid", "drag the box"),
            (ShapeKind.Triangle, "IconShapeTriangle", "Triangle", "drag the box"),
            (ShapeKind.Square, "IconShapeSquare", "Square", "drag — sides stay equal"),
            (ShapeKind.Polyline, "IconShapePolyline", "Polyline", "drag through the corners"),
            (ShapeKind.DottedLine, "IconShapeDotted", "Dotted line", "drag; Shift = 45°"),
            (ShapeKind.Curve, "IconShapeCurve", "Curve", "drag a smooth curve"),
            (ShapeKind.Arrow, "IconShapeArrow", "Arrow", "drag; Shift = 45°"),
            (ShapeKind.Line, "IconShapeLine", "Line", "drag; Shift = 45°"),
            (ShapeKind.Axes, "IconShapeAxes", "Axes (x, y)", "drag the box"),
            (ShapeKind.Table, "IconShapeTable", "Table", "choose rows and columns"),
        };
        foreach (var (kind, icon, name, hint) in shapeIcons)
        {
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["LabelButton"],
                Content = MakeIcon(icon, null, 26),
                MinHeight = 52,
                Margin = new Thickness(3),
                ToolTip = name + " — " + hint
            };
            var captured = kind;
            button.Click += (_, _) =>
            {
                _shape = captured;
                _intelligentShapes = false; // concrete shape chosen
                if (Canvas != null)
                {
                    Canvas.CurrentShape = captured;
                    Canvas.IntelligentShapes = false;
                }
                SelectTool(ToolKind.Shapes, keepPopover: true);
                UpdateShapeButtons();
                ScheduleInkSave();
            };
            _shapeButtons.Add((button, kind));
            ShapePanel?.Children.Add(button);
        }
        if (Canvas != null)
        {
            Canvas.CurrentShape = _shape;
            Canvas.IntelligentShapes = _intelligentShapes;
        }
        UpdateShapeButtons();
        InitTablePanel();

        // Thickness sliders: direct ValueChanged handlers, no
        // binding round-trip, LIGHT per sample (see
        // ScheduleThicknessCommit). No tick snap while dragging:
        // the value is continuous under the finger and rounds
        // once when the drag completes.
        if (PenThickSlider != null)
        {
            PenThickSlider.ValueChanged += (_, e) =>
            {
                if (!_syncingThickness)
                    SetPenThickness(e.NewValue, light: true);
            };
            RoundSliderOnDragCompleted(PenThickSlider, 0.1);
        }
        if (HlThickSlider != null)
        {
            HlThickSlider.ValueChanged += (_, e) =>
            {
                if (!_syncingThickness)
                    SetHighlighterThickness(e.NewValue, light: true);
            };
            RoundSliderOnDragCompleted(HlThickSlider, 0.5);
        }
        // Shapes picker slider: shape/geometry thickness, its own
        // value beyond the front three circles.
        if (ShapeThickSlider != null)
        {
            ShapeThickSlider.ValueChanged += (_, e) =>
            {
                if (!_syncingThickness)
                    SetShapeThickness(e.NewValue, light: true);
            };
            RoundSliderOnDragCompleted(ShapeThickSlider, 0.1);
        }

        if (StampSizeSlider != null)
        {
            StampSizeSlider.Value = _stampSize;
            // Wired once here (was only wired inside Reset Colours,
            // so the stamp-size slider did nothing until a reset).
            StampSizeSlider.ValueChanged += (_, e) =>
            {
                _stampSize = InkPalette.ClampStampSize(e.NewValue);
                if (Canvas != null) Canvas.StampHalfSize = _stampSize;
                ScheduleInkSave();
            };
            RoundSliderOnDragCompleted(StampSizeSlider, 1.0);
        }

        UpdateThumbEraserText();
        WireSliderDrag(PageSlider, PenThickSlider, HlThickSlider,
            ShapeThickSlider, StampSizeSlider, BrightnessSlider,
            HlBrightnessSlider, ShapeBrightnessSlider,
            PageBrightnessSlider);
        if (Canvas != null)
        {
            Canvas.CurrentColor = _color;
            Canvas.HighlighterColor = _highlighterColor;
            Canvas.CurrentThickness = _thickness;
            Canvas.HighlighterThickness = _highlighterThickness;
            Canvas.ShapeThickness = _shapeThickness;
            Canvas.EraserMode = _eraserMode;
            Canvas.ThumbEraserEnabled = _thumbEraser;
            Canvas.CurrentStamp = _stamp;
            Canvas.StampHalfSize = _stampSize;
            Canvas.CurrentPenType = _penType;
            Canvas.EyedropperPicked += OnEyedropperPicked;
        }
        UpdateColorDots();
        UpdateThicknessButtons();
        UpdatePenTypeButtons();
        SyncThicknessUi();
        InitColorWheel();
        if (Canvas != null)
        {
            Canvas.GeoToolChanged += SyncGeometryButtons;
            // Compass done: instrument away, drawn shape stays selected
            // (move/resize/duplicate). Cancelled: back to previous tool.
            Canvas.CompassOneShotEnded += completed =>
            {
                _compassSelectionActive = completed;
                SelectTool(completed ? ToolKind.Select : _toolBeforeCompass);
                SyncGeometryButtons();
                UpdateSelectionBar();
            };
            Canvas.SelectionChanged += UpdateSelectionBar;
        }
        SyncGeometryButtons();

        if (Grip != null)
        {
            Grip.MouseMove += Grip_MouseMove;
            Grip.MouseLeftButtonUp += Grip_MouseLeftButtonUp;
        }
        if (RadialCanvas != null)
            RadialCanvas.MouseLeftButtonDown += (_, _) => ClosePopovers();
        WireToolPressButtons();
        // Capture canonical order, then apply the persisted flip
        // before InitDock/InitResponsive collect/anchor anything,
        // so dock centres and popover anchors start correct.
        CaptureCanonicalToolbar();
        ApplyToolbarFlip(reanchor: false);
    }

    // ----- Flip toolbar (mirror order, icons upright) -----

    private void CaptureCanonicalToolbar()
    {
        if (_toolbarCanonical != null) return; // once, pre-flip
        _toolbarCanonical = ToolbarContent?.Children
            .Cast<UIElement>().ToList();
        _colourCanonical = ColorPanel?.Children
            .Cast<UIElement>().ToList();
        _thicknessCanonical = ThicknessPanel?.Children
            .Cast<UIElement>().ToList();
    }

    private static void ReorderPanel(Panel? panel,
                                     List<UIElement>? canonical,
                                     bool flipped)
    {
        if (panel == null || canonical == null) return;
        panel.Children.Clear();
        foreach (int i in ChromeLogic.ToolbarOrder(
                     canonical.Count, flipped))
            panel.Children.Add(canonical[i]);
    }

    /// <summary>Flip = reorder the existing children in exact
    /// reverse canonical order (toolbar + front colours +
    /// thickness circles). No mirror transform and no
    /// FlowDirection, so icons/text stay upright; handlers, dock
    /// wiring and selection state ride along on the same elements.
    /// After a live toggle the dock items, active dot, label and
    /// every popover anchor are recomputed from the new layout
    /// (same size, so SizeChanged alone would never fire).</summary>
    private void ApplyToolbarFlip(bool reanchor)
    {
        CaptureCanonicalToolbar();
        ReorderPanel(ToolbarContent, _toolbarCanonical,
                     _toolbarFlipped);
        ReorderPanel(ColorPanel, _colourCanonical, _toolbarFlipped);
        ReorderPanel(ThicknessPanel, _thicknessCanonical,
                     _toolbarFlipped);
        if (!reanchor) return;
        ReanchorAfterFlip();
        // Layout may settle a frame later (UiScale transform):
        // re-anchor once more at Loaded priority, like the dock
        // label recentring.
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(ReanchorAfterFlip));
    }

    private void ReanchorAfterFlip()
    {
        if (_closing) return;
        ToolbarContent?.UpdateLayout();
        RefreshDockItems();       // centres in the new order
        PositionDockIndicator();  // active dot under its tool
        PositionDockLabel();      // label pill over its icon
        EndDockHover();           // glow never points at old spot
        ApplyResponsive();        // popovers re-anchor to buttons
        AnchorToolbar();          // still fixed bottom-centre
    }

    private void FlipToolbar_Click(object sender, RoutedEventArgs e)
    {
        _toolbarFlipped = !_toolbarFlipped;
        ApplyToolbarFlip(reanchor: true);
        ScheduleInkSave(); // persisted in ink settings
    }

    // ----- Tool buttons apply on PRESS (weak-PC tap report) -----
    // Tool buttons acted only on Click (release): a board tap
    // that moves a hair, or whose release lands off the button
    // while the weak PC is busy, never raises Click — first tap
    // dead, second tap works, exactly as reported (thickness
    // circles were press-applied earlier for this same reason).
    // Press-apply with PerfPolicy dedupe: one physical tap
    // arrives as touch/stylus press + promoted mouse press +
    // Click; only the first applies, so selecting a tool never
    // instantly re-taps it open. Same-flavour double-tap still
    // opens the popover; keyboard Click still works.
    private Button? _lastToolPressButton;
    private PerfPolicy.ToolPressSource? _lastToolPressSource;
    private DateTime _lastToolPressAt = DateTime.MinValue;
    private bool _toolPressApplying;

    /// <summary>True when a Click event is just the release of a
    /// press that already applied on this button (applying again
    /// would re-tap the tool and open its popover). Keyboard /
    /// accessibility Click has no recent press and applies. The
    /// guard lives in the handlers because the XAML Click handler
    /// was registered before any guard handler could be.</summary>
    private bool ToolClickIsPressRelease(object sender)
    {
        if (_toolPressApplying) return false;
        bool same = sender is Button b && b == _lastToolPressButton;
        double ms = (DateTime.UtcNow - _lastToolPressAt).TotalMilliseconds;
        return !PerfPolicy.ToolClickShouldApply(same, ms);
    }

    private void WireToolPressButtons()
    {
        foreach (var (button, handler) in new (Button?, RoutedEventHandler)[]
                 {
                     (PointerBtn, Tool_Click), (PenBtn, Tool_Click),
                     (HighlighterBtn, Tool_Click), (EraserBtn, Tool_Click),
                     (ShapesBtn, Tool_Click), (SelectBtn, SelectTool_Click),
                 })
        {
            if (button == null) continue;
            var captured = button;
            var apply = handler;
            void Press(PerfPolicy.ToolPressSource source)
            {
                var now = DateTime.UtcNow;
                bool same = captured == _lastToolPressButton;
                double ms = (now - _lastToolPressAt).TotalMilliseconds;
                if (!PerfPolicy.ToolPressShouldApply(
                        source, _lastToolPressSource, same, ms))
                {
                    DiagnosticsLog.ToolPress(
                        captured.Name, source.ToString(), 0,
                        applied: false);
                    return; // promoted twin of the press that applied
                }
                _lastToolPressButton = captured;
                _lastToolPressSource = source;
                _lastToolPressAt = now;
                _toolPressApplying = true;
                var pressSw = System.Diagnostics.Stopwatch.StartNew();
                try { apply(captured, new RoutedEventArgs()); }
                finally
                {
                    _toolPressApplying = false;
                    DiagnosticsLog.ToolPress(
                        captured.Name, source.ToString(),
                        pressSw.Elapsed.TotalMilliseconds,
                        applied: true);
                }
            }
            // Not marked handled: dock label/press feedback and
            // button focus keep working exactly as before; the
            // dedupe rule + click guard in the handlers stop the
            // promoted twin / release Click applying twice.
            captured.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler((_, e) =>
                {
                    // Promoted mouse twin of a pen/finger press:
                    // PreviewStylusDown/PreviewTouchDown already
                    // applied for this contact — never apply again
                    // (that re-tap would open/close the popover).
                    if (e.StylusDevice != null) return;
                    Press(PerfPolicy.ToolPressSource.Mouse);
                }), handledEventsToo: true);
            captured.AddHandler(UIElement.PreviewTouchDownEvent,
                new EventHandler<TouchEventArgs>((_, e) =>
                {
                    Press(PerfPolicy.ToolPressSource.Touch);
                }), handledEventsToo: true);
            captured.AddHandler(UIElement.PreviewStylusDownEvent,
                new StylusDownEventHandler((_, e) =>
                {
                    Press(PerfPolicy.ToolPressSource.Stylus);
                }), handledEventsToo: true);
        }
    }

    private void ThumbEraser_Click(object sender, RoutedEventArgs e)
    {
        _thumbEraser = !_thumbEraser;
        if (Canvas != null) Canvas.ThumbEraserEnabled = _thumbEraser;
        UpdateThumbEraserText();
        ScheduleInkSave();
    }

    private void UpdateThumbEraserText()
    {
        if (ThumbEraserText != null)
            ThumbEraserText.Text =
                "Thumb eraser: " + (_thumbEraser ? "On" : "Off");
    }

    private void SaveInkSettings() => InkSettingsStore.Save(new InkSettings
    {
        Palette = _palette.ToList(),
        PenSlot = _penSlot,
        HighlighterSlot = _highlighterSlot,
        PenColor = _color,
        HighlighterColor = _highlighterColor,
        CustomPenColor = _customColor,
        CustomHighlighterColor = _customHighlighterColor,
        PenThickness = _thickness,
        PenThicknessByType = _thicknessByType.ToDictionary(
            kv => kv.Key.ToString(), kv => kv.Value),
        PenType = _penType,
        PenThicknessDefaultRestored = true,
        FixedThicknessPresets = true,
        ThicknessPresets123 = true,
        HighlighterThickness = _highlighterThickness,
        IntelligentIdentification = _intelligentShapes,
        ShapeThickness = _shapeThickness,
        EraserMode = _eraserMode,
        Stamp = _stamp,
        StampSize = _stampSize,
        SelectionLasso = _selectionLasso,
        ToolbarFlipped = _toolbarFlipped,
        ThumbEraserEnabled = _thumbEraser,
    });

    private void ScheduleInkSave()
    {
        _inkSaveTimer?.Stop();
        _inkSaveTimer?.Start();
    }

    /// <summary>Flush a pending debounced save (window closing).</summary>
    private void FlushInkSettings()
    {
        FlushThicknessCommit(); // deferred slider sync, then save
        if (_inkSaveTimer?.IsEnabled == true)
        {
            _inkSaveTimer.Stop();
            SaveInkSettings();
        }
    }

    // ----- Front five + popover slot grids -----

    private static readonly Dictionary<string, SolidColorBrush> _brushCache = new();
    private static SolidColorBrush BrushOf(string hex, byte? alpha = null)
    {
        string key = hex + "|" + (alpha?.ToString() ?? "");
        if (_brushCache.TryGetValue(key, out var cached)) return cached;
        var (a, r, g, b) = ColorMath.SplitHex(hex);
        var brush = new SolidColorBrush(Color.FromArgb(alpha ?? a, r, g, b));
        brush.Freeze();
        if (_brushCache.Count > 128) _brushCache.Clear();
        _brushCache[key] = brush;
        return brush;
    }

    private Button MakeFrontDot(int slot)
    {
        // Same 40x40 footprint as every other toolbar button (the
        // old 30x30 button + 19px dot looked small and plain beside
        // them). Polished colour circle: soft drop depth, thin
        // inner rim, gloss highlight, and an outer selection ring.
        var ring = new Ellipse
        {
            Width = 32, Height = 32,
            Fill = Brushes.Transparent,
            Stroke = Brushes.Transparent,
            StrokeThickness = 2.2,
            IsHitTestVisible = false
        };
        var dot = new Ellipse
        {
            Width = 25, Height = 25,
            Fill = BrushOf(_palette[slot]),
            Stroke = new SolidColorBrush(Color.FromArgb(70, 0, 0, 0)),
            StrokeThickness = 1,
            IsHitTestVisible = false,
            // Weak PC: no shadow blur (inside the toolbar cache,
            // every cache invalidation re-rasters it).
            Effect = Services.GraphicsInfo.Profile.ShadowsEnabled
                ? new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 5, ShadowDepth = 1.6,
                    Opacity = 0.5, Color = Colors.Black
                }
                : null
        };
        var gloss = new Ellipse
        {
            Width = 11, Height = 7,
            Margin = new Thickness(0, -11, 6, 0),
            Fill = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            IsHitTestVisible = false
        };
        // Dark glass socket behind the colour: on the glass toolbar
        // this reads far more professional than a bare white ring.
        var socket = new Ellipse
        {
            Width = 31, Height = 31,
            Fill = new SolidColorBrush(Color.FromArgb(150, 5, 9, 18)),
            Stroke = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            StrokeThickness = 1,
            IsHitTestVisible = false
        };
        var face = new Grid { Width = 34, Height = 34 };
        face.Children.Add(socket);
        face.Children.Add(ring);
        face.Children.Add(dot);
        face.Children.Add(gloss);
        foreach (UIElement child in face.Children)
        {
            if (child is FrameworkElement fe)
            {
                fe.HorizontalAlignment = HorizontalAlignment.Center;
                fe.VerticalAlignment = VerticalAlignment.Center;
            }
        }
        var button = new Button
        {
            Style = (Style)Resources["ToolButton"],
            // Colour buttons show NO dock name label (DockLogic).
            Name = $"ColourBtn{slot}", Tag = "Colour",
            Content = face,
            ToolTip = "Front colour — tap to use; edit it in the pen popover"
        };
        button.Click += (_, _) => SelectSlot(slot);
        _frontDots.Add((button, dot, ring, slot));
        return button;
    }

    /// <summary>Colour grid: five square slot swatches, eyedropper in
    /// the bottom-right (sixth) cell, like the Note reference.</summary>
    private void BuildSlotGrid(System.Windows.Controls.Primitives.UniformGrid? panel)
    {
        if (panel == null) return;
        for (int slot = 0; slot < InkPalette.SlotCount; slot++)
        {
            var swatch = new Border
            {
                Width = 34, Height = 34,
                CornerRadius = new CornerRadius(7),
                Background = BrushOf(_palette[slot]),
                BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1)
            };
            var button = new Button
            {
                Style = (Style)Resources["ToolButton"],
                Width = 40, Height = 40,
                Content = swatch,
                ToolTip = "Front colour slot — tap to select, then edit with wheel / hex / eyedropper"
            };
            int captured = slot;
            button.Click += (_, _) => SelectSlot(captured);
            button.ToolTip = "Front colour — tap to use it";
            _slotButtons.Add((button, swatch, slot));
            // Pencil badge: the ONLY way a main-five slot changes.
            // Tap it to arm this slot, then pick wheel/hex/eyedropper.
            var badge = new Button
            {
                Style = (Style)Resources["ToolButton"],
                Width = 20, Height = 20,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Content = MakeIcon("IconPencil", null, 11),
                ToolTip = "Edit this front colour — tap, then pick a colour"
            };
            badge.Click += (_, _) => ArmSlotEdit(captured);
            var cell = new Grid { Width = 40, Height = 40 };
            cell.Children.Add(button);
            cell.Children.Add(badge);
            panel.Children.Add(cell);
        }
        var eyedropper = new Button
        {
            Style = (Style)Resources["ToolButton"],
            Width = 40, Height = 40,
            Content = MakeIcon("IconEyedropper", null, 20),
            ToolTip = "Eyedropper — tap, then tap the page to pick a custom colour (front five unchanged)"
        };
        eyedropper.Click += (_, _) => ArmEyedropper();
        panel.Children.Add(eyedropper);
        // Custom colour cell: the random/any colour, separate from
        // the main five. Tap to use it; wheel/hex/eyedropper set it.
        var customSwatch = new Border
        {
            Width = 34, Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = BrushOf(_customColor),
            BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
            BorderThickness = new Thickness(1)
        };
        var custom = new Button
        {
            Style = (Style)Resources["ToolButton"],
            Width = 40, Height = 40,
            Content = customSwatch,
            ToolTip = "Custom colour — any colour from wheel / hex / eyedropper, front five stay untouched"
        };
        custom.Click += (_, _) => SelectCustom();
        _customButtons.Add((custom, customSwatch));
        panel.Children.Add(custom);
    }

    private void ArmSlotEdit(int slot)
    {
        _editingSlot = _editingSlot == slot ? null : slot;
        UpdateColorDots();
    }

    private void SelectCustom()
    {
        _editingSlot = null;
        ActiveCustom = true;
        ApplyInkColor(_tool == ToolKind.Highlighter
            ? _customHighlighterColor : _customColor,
            pushRecent: false, editSlot: false);
        ScheduleInkSave();
    }

    /// <summary>Use a front slot as the active tool's ink. From the
    /// toolbar with pointer/eraser/laser active, this picks the pen up.</summary>
    private void SelectSlot(int slot)
    {
        if ((_tool is ToolKind.Pointer or ToolKind.Eraser or ToolKind.Laser)
                && Canvas?.HasSelection != true)
            SelectTool(ToolKind.Pen);
        SelectedSlot = slot;
        _editingSlot = null;
        ActiveCustom = false;
        ApplyInkColor(_palette[slot], pushRecent: false, editSlot: false);
        ScheduleInkSave();
    }

    private bool? _selectIconLasso;
    private string? _colorDotsSig;
    private void UpdateColorDots()
    {
        string sig = string.Join(",", _palette) + "|" + SelectedSlot
            + "|" + ActiveCustom + "|" + _editingSlot + "|" + _tool
            + "|" + _color + "|" + _highlighterColor
            + "|" + _customColor + "|" + _customHighlighterColor;
        if (sig == _colorDotsSig) return;
        _colorDotsSig = sig;
        foreach (var (button, dot, ring, slot) in _frontDots)
        {
            dot.Fill = BrushOf(_palette[slot]);
            bool active = slot == SelectedSlot && !ActiveCustom;
            // Selected colour: white ring + white button rim +
            // scale-up, same language as the selected tool.
            button.Background = active
                ? BrushOf("#5AFFFFFF") // cached, no per-switch alloc
                : Brushes.Transparent;
            button.BorderBrush = active
                ? Brushes.White : Brushes.Transparent;
            button.BorderThickness = new Thickness(active ? 2.5 : 1);
            SetDockBaseScale(button, active ? 1.12 : 1.0);
            ring.Stroke = active
                ? Brushes.White
                : Brushes.Transparent;
        }
        foreach (var (_, swatch, slot) in _slotButtons)
        {
            swatch.Background = BrushOf(_palette[slot]);
            bool editing = slot == _editingSlot;
            bool active = slot == SelectedSlot && !ActiveCustom;
            swatch.BorderBrush = editing
                ? BrushOf("#FFF59E0B")
                : active ? Brushes.White
                : BrushOf("#FF334155");
            swatch.BorderThickness = new Thickness(editing || active ? 2.5 : 1);
        }
        foreach (var (_, swatch) in _customButtons)
        {
            swatch.Background = BrushOf(_tool == ToolKind.Highlighter
                ? _customHighlighterColor : _customColor);
            swatch.BorderBrush = ActiveCustom
                ? Brushes.White
                : BrushOf("#FF334155");
            swatch.BorderThickness = new Thickness(ActiveCustom ? 2.5 : 1);
        }
        // Pen tray accents + preview dots follow the ink colour.
        foreach (var shape in _penAccentShapes)
            shape.Fill = BrushOf(_color);
        foreach (var sample in _penSampleStrokes)
            sample.Stroke = BrushOf(_color);
        foreach (var shape in _hlAccentShapes)
            shape.Fill = BrushOf(_highlighterColor);
        if (PenPreviewDot != null) PenPreviewDot.Fill = BrushOf(_color);
        if (HlPreviewDot != null) HlPreviewDot.Fill = BrushOf(_highlighterColor, 115);
        if (ShapePreviewDot != null) ShapePreviewDot.Fill = BrushOf(_color);
    }

    private void ResetColours_Click(object sender, RoutedEventArgs e)
    {
        _palette = InkPalette.NormalizePalette(null);
        _editingSlot = null;
        _penCustom = _highlighterCustom = false;
        _color = _palette[_penSlot];
        _highlighterColor = _palette[_highlighterSlot];
        // Handler wired once at build; re-subscribing here stacked
        // a duplicate handler on every Reset Colours click.
        if (StampSizeSlider != null)
            StampSizeSlider.Value = _stampSize;

        if (Canvas != null)
        {
            Canvas.CurrentColor = _color;
            Canvas.HighlighterColor = _highlighterColor;
        }
        UpdateColorDots();
        SyncColorUi();
        SaveInkSettings();
    }

    // ----- Eyedropper -----

    private void ArmEyedropper(EyedropperTarget target = EyedropperTarget.InkSlot)
    {
        _eyedropperTarget = target;
        ClosePopovers();
        if (target == EyedropperTarget.PageColour && ThumbsPanel != null)
            ThumbsPanel.Visibility = Visibility.Collapsed; // whole slide tappable
        if (Canvas != null)
        {
            Canvas.EyedropperArmed = true;
            Canvas.Cursor = Cursors.Cross;
        }
    }

    private void DisarmEyedropper()
    {
        if (Canvas?.EyedropperArmed == true)
        {
            Canvas.EyedropperArmed = false;
            UpdateCursorVisibility();
        }
    }

    private void OnEyedropperPicked(string? hex)
    {
        var target = _eyedropperTarget;
        _eyedropperTarget = EyedropperTarget.InkSlot;
        DisarmEyedropper();
        if (hex == null)
        {
            // Tapped off-page: nothing changes; page-colour picker
            // reopens so the teacher is not left stranded.
            if (target == EyedropperTarget.PageColour && PageColourPop != null)
                PageColourPop.Visibility = Visibility.Visible;
            return;
        }
        if (target == EyedropperTarget.PageColour)
        {
            // Sampled slide colour becomes the page colour (sticky
            // for new pages; a blank target page recolours at once),
            // then the picker reopens showing the exact hex.
            ApplyPageColour(hex);
            SyncPageColourUi(hex);
            if (PageColourPop != null)
                PageColourPop.Visibility = Visibility.Visible;
            return;
        }
        ApplyInkColor(hex, pushRecent: true, editSlot: true);
    }

    // ----- Thickness: sliders + toolbar circles, per tool -----

    private Button MakeThicknessCircle(int index)
    {
        double dot = index switch { 0 => 11, 1 => 17, _ => 24 };
        var circle = new Ellipse
        {
            Width = dot, Height = dot, Fill = Brushes.White,
            IsHitTestVisible = false, // whole button is the target
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        string[] names = { "Small", "Medium", "Large" };
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["ToolButton"],
            Name = $"ThicknessBtn{index}", Tag = "Thickness",
            Width = 44, Height = 44,
            Content = circle,
            ToolTip = $"{names[index]} thickness " +
                $"(pen {InkPalette.PenThicknessPresets[index]:0.#} / " +
                $"highlighter {InkPalette.HighlighterThicknessPresets[index]:0.#} / " +
                $"shape {InkPalette.ShapeThicknessPresets[index]:0.#})"
        };
        void Apply()
        {
            // Front circles follow the active tool: in Shapes they
            // modify shape thickness (selected shape/table too,
            // via SetShapeThickness), never pen thickness.
            if (_tool == ToolKind.Highlighter)
                SetHighlighterThickness(InkPalette.HighlighterThicknessPresets[index]);
            else if (_tool == ToolKind.Shapes)
                SetShapeThickness(InkPalette.ShapeThicknessPresets[index]);
            else
                SetPenThickness(InkPalette.PenThicknessPresets[index]);
        }
        // Apply on PRESS (mouse, stylus, touch), not only on Click:
        // on the smartboard a tap that moves a hair never raises
        // Click, which made the circles feel dead. Click stays as
        // keyboard/accessibility path; applying twice is idempotent.
        button.PreviewMouseLeftButtonDown += (_, e) =>
        { Apply(); e.Handled = true; };
        button.PreviewTouchDown += (_, e) =>
        { Apply(); e.Handled = true; };
        button.Click += (_, _) => Apply();
        _thicknessButtons.Add((button, circle, index));
        return button;
    }

    private void SetPenThickness(double thickness, bool light = false)
    {
        _thickness = InkPalette.ClampPenThickness(thickness);
        foreach (var t in Enum.GetValues<PenType>())
            _thicknessByType[t] = _thickness; // same for every pen
        if (Canvas != null) Canvas.CurrentThickness = _thickness;
        if (light)
        {
            UpdateThicknessPreview();
            ScheduleThicknessCommit(pen: true);
            return;
        }
        _pendingPenCommit = false;
        if (Canvas != null)
        {
            // Selected shape/art takes the new thickness too (edit).
            if (Canvas.ApplySelectionStyle(null, _thickness) is { } items)
            {
                PushUndo(new UndoEntry(new(), new(), items));
                // Canvas already re-recorded the selected visuals;
                // a full RefreshCanvasStrokes rebuilt all ink.
                ScheduleAutosave();
            }
        }
        SyncThicknessUi();
        ScheduleInkSave();
    }

    private void SetHighlighterThickness(double thickness,
                                         bool light = false)
    {
        _highlighterThickness = InkPalette.ClampHighlighterThickness(thickness);
        if (Canvas != null)
            Canvas.HighlighterThickness = _highlighterThickness;
        if (light)
        {
            UpdateThicknessPreview();
            ScheduleThicknessCommit(hl: true);
            return;
        }
        _pendingHlCommit = false;
        SyncThicknessUi();
        ScheduleInkSave();
    }

    private void SetShapeThickness(double thickness,
                                   bool light = false)
    {
        _shapeThickness = InkPalette.ClampShapeThickness(thickness);
        if (Canvas != null) Canvas.ShapeThickness = _shapeThickness;
        if (light)
        {
            UpdateThicknessPreview();
            ScheduleThicknessCommit(shape: true);
            return;
        }
        _pendingShapeCommit = false;
        if (Canvas != null)
        {
            // Selected shape/geometry art takes it too (edit).
            var shapes = Canvas.SelectedStrokes
                .Where(s => s.IsShape).ToList();
            if (shapes.Count > 0 &&
                Canvas.ApplySelectionStyle(null, _shapeThickness, shapesOnly: true) is { } items)
            {
                PushUndo(new UndoEntry(new(), new(), items));
                // Canvas already re-recorded the selected visuals;
                // a full RefreshCanvasStrokes rebuilt all ink.
                ScheduleAutosave();
            }
        }
        SyncThicknessUi();
        ScheduleInkSave();
    }

    /// <summary>Sliders, preview dots, value labels and toolbar circles
    /// all mirror the stored per-tool thickness. Programmatic slider
    /// sets are guarded so they never feed back as user drags.</summary>
    private void SyncThicknessUi()
    {
        _syncingThickness = true;
        try
        {
            if (PenThickSlider != null) PenThickSlider.Value = _thickness;
            if (HlThickSlider != null) HlThickSlider.Value = _highlighterThickness;
            if (ShapeThickSlider != null) ShapeThickSlider.Value = _shapeThickness;
        }
        finally { _syncingThickness = false; }

        UpdateThicknessPreview();
        UpdateThicknessButtons();
    }

    /// <summary>Preview dots + value labels only: the light
    /// per-sample slider-drag update (no slider sets, no toolbar
    /// circles, no selection restyle).</summary>
    private void UpdateThicknessPreview()
    {
        var (widthFactor, _) = PenTypeInfo.Of(_penType);
        double penDot = InkPalette.PreviewDotDiameter(_thickness * widthFactor);
        if (PenPreviewDot != null)
        {
            PenPreviewDot.Width = penDot;
            PenPreviewDot.Height = penDot;
        }
        double hlDot = InkPalette.PreviewDotDiameter(_highlighterThickness);
        if (HlPreviewDot != null)
        {
            HlPreviewDot.Width = hlDot;
            HlPreviewDot.Height = hlDot;
        }
        double shapeDot = InkPalette.PreviewDotDiameter(_shapeThickness);
        if (ShapePreviewDot != null)
        {
            ShapePreviewDot.Width = shapeDot;
            ShapePreviewDot.Height = shapeDot;
        }
        if (PenThickValue != null)
            PenThickValue.Text = $"Thickness {_thickness:0.0}";
        if (ShapeThickValue != null)
            ShapeThickValue.Text = $"Shape thickness {_shapeThickness:0.0}";
        if (HlThickValue != null)
            HlThickValue.Text = $"Thickness {_highlighterThickness:0.0}";
    }

    /// <summary>Defer the heavy thickness sync (selection
    /// restyle + undo, all-slider sync, settings save) until the
    /// drag completes or pauses: once with the final value.</summary>
    private void ScheduleThicknessCommit(bool pen = false,
                                         bool hl = false,
                                         bool shape = false)
    {
        _pendingPenCommit |= pen;
        _pendingHlCommit |= hl;
        _pendingShapeCommit |= shape;
        if (_thicknessCommitTimer == null)
        {
            _thicknessCommitTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _thicknessCommitTimer.Tick += (_, _) =>
                FlushThicknessCommit();
        }
        _thicknessCommitTimer.Stop();
        _thicknessCommitTimer.Start();
    }

    private void FlushThicknessCommit()
    {
        _thicknessCommitTimer?.Stop();
        bool pen = _pendingPenCommit;
        bool shape = _pendingShapeCommit;
        bool any = pen || shape || _pendingHlCommit;
        _pendingPenCommit = _pendingHlCommit
            = _pendingShapeCommit = false;
        if (!any) return;
        if (Canvas != null && pen
            && Canvas.ApplySelectionStyle(null, _thickness)
               is { } penItems)
        {
            PushUndo(new UndoEntry(new(), new(), penItems));
            ScheduleAutosave();
        }
        if (Canvas != null && shape
            && Canvas.SelectedStrokes.Any(st => st.IsShape)
            && Canvas.ApplySelectionStyle(null, _shapeThickness,
                                          shapesOnly: true)
               is { } shapeItems)
        {
            PushUndo(new UndoEntry(new(), new(), shapeItems));
            ScheduleAutosave();
        }
        SyncThicknessUi();
        ScheduleInkSave();
    }

    /// <summary>No tick snap while dragging; round to the tidy
    /// step once the thumb drag completes, then commit the
    /// deferred sync immediately.</summary>
    private void RoundSliderOnDragCompleted(Slider slider,
                                            double step)
    {
        slider.AddHandler(Thumb.DragCompletedEvent,
            new DragCompletedEventHandler((_, _) =>
            {
                double rounded = Math.Round(slider.Value / step)
                                 * step;
                if (Math.Abs(rounded - slider.Value) > 1e-9)
                    slider.Value = rounded; // light handler fires
                FlushThicknessCommit();
            }));
    }

    private string? _thicknessSig;
    private void UpdateThicknessButtons()
    {
        // Circles mirror the active tool's thickness: pen,
        // highlighter, or shape (Shapes presets 2/4.5/8).
        var (presets, value) = _tool switch
        {
            ToolKind.Highlighter =>
                (InkPalette.HighlighterThicknessPresets,
                 _highlighterThickness),
            ToolKind.Shapes =>
                (InkPalette.ShapeThicknessPresets, _shapeThickness),
            _ => (InkPalette.PenThicknessPresets, _thickness),
        };
        string sig = _tool + "|" + _thickness + "|"
            + _highlighterThickness + "|" + _shapeThickness;
        if (sig == _thicknessSig) return;
        _thicknessSig = sig;
        // Nearest circle lights for ANY slider value: front
        // circles and slider are one synced state, never blank.
        int active = InkPalette.NearestPresetIndex(presets, value);
        foreach (var (button, dot, index) in _thicknessButtons)
        {
            SetToolButtonActive(button, index == active);
            // Selected thickness: white dot with a dark rim on the
            // saturated chip + white ring/scale from the button
            // itself; unselected dots stay quiet cyan.
            dot.Fill = index == active
                ? Brushes.White
                : BrushOf("#FFA5F3FC"); // cached
            dot.Stroke = index == active
                ? BrushOf("#FF082F49") // cached
                : Brushes.Transparent;
            dot.StrokeThickness = index == active ? 2 : 0;
        }
    }

    // ----- Realistic pen tray (Note-style, no PRO badges) -----

    private Button MakePenTrayButton(PenType type)
    {
        string name = type switch
        {
            PenType.Brush => "Brush",
            PenType.Pencil => "Pencil",
            PenType.Marker => "Marker",
            _ => "Fountain",
        };
        string tip = type switch
        {
            PenType.Brush => "Brush — soft, wide, pressure-sensitive",
            PenType.Pencil => "Pencil — thin, light, pressure-sensitive",
            PenType.Marker => "Marker — bold, opaque",
            _ => "Fountain pen — classic pressure ink",
        };
        var content = new StackPanel();
        // Note-style tray: big standing pen (like the geometry icons'
        // size) with a sample stroke under it showing the ink feel.
        var visual = new Viewbox
        {
            Width = 62, Height = 108, Stretch = Stretch.Uniform,
            Child = MakePenVisual(type),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(visual);
        content.Children.Add(MakePenSample(type));
        content.Children.Add(new TextBlock
        {
            Text = name, FontSize = 10.5, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2)
        });
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = content,
            Margin = new Thickness(3),
            Padding = new Thickness(2, 4, 2, 2),
            ToolTip = tip,
        };
        button.Click += (_, _) =>
        {
            // Same thickness for every brush/pen (v0.7.4 fixed).
            _penType = type;
            if (Canvas != null)
            {
                Canvas.CurrentPenType = type;
                Canvas.CurrentThickness = _thickness;
            }
            SelectTool(ToolKind.Pen, keepPopover: true);
            UpdatePenTypeButtons();
            SyncThicknessUi(); // slider + circles + preview, one state
            ScheduleInkSave();
        };
        _penTypeButtons.Add((button, type));
        return button;
    }

    private static void Place(System.Windows.Controls.Canvas canvas, UIElement el,
                              double left, double top)
    {
        System.Windows.Controls.Canvas.SetLeft(el, left);
        System.Windows.Controls.Canvas.SetTop(el, top);
        canvas.Children.Add(el);
    }

    private static Polygon Poly(string points, Brush fill, Brush? stroke = null)
    {
        var polygon = new Polygon { Fill = fill };
        foreach (string pair in points.Split(' '))
        {
            var xy = pair.Split(',');
            polygon.Points.Add(new Point(
                double.Parse(xy[0], System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(xy[1], System.Globalization.CultureInfo.InvariantCulture)));
        }
        if (stroke != null) { polygon.Stroke = stroke; polygon.StrokeThickness = 1; }
        return polygon;
    }

    private static System.Windows.Shapes.Rectangle Rect(
        double w, double h, Brush fill, double radius = 0) => new()
    {
        Width = w, Height = h, Fill = fill,
        RadiusX = radius, RadiusY = radius
    };

    /// <summary>A pen standing tip-up in the tray, like the reference:
    /// pencil with wood cone, fountain nib, brush with ferrule, marker
    /// with chisel tip. Ink-coloured accents follow the chosen colour.</summary>
    private System.Windows.Controls.Canvas MakePenVisual(PenType type)
    {
        var canvas = new System.Windows.Controls.Canvas { Width = 46, Height = 80 };
        var dark = new SolidColorBrush(Color.FromRgb(17, 24, 39));
        var silver = new SolidColorBrush(Color.FromRgb(203, 213, 225));
        var accent = BrushOf(_color);
        switch (type)
        {
            case PenType.Pencil:
                Place(canvas, Poly("23,2 15,22 31,22",
                    new SolidColorBrush(Color.FromRgb(231, 192, 138))), 0, 0);
                Place(canvas, Poly("23,2 19.5,11 26.5,11", dark), 0, 0);
                Place(canvas, Rect(16, 58, dark, 2), 15, 22);
                var pencilBand = Rect(16, 6, accent);
                _penAccentShapes.Add(pencilBand);
                Place(canvas, pencilBand, 15, 22);
                Place(canvas, Rect(3, 52, new SolidColorBrush(
                    Color.FromArgb(70, 255, 255, 255))), 18, 28);
                break;
            case PenType.Brush:
                var bristles = Poly("23,2 16,26 30,26", accent);
                _penAccentShapes.Add(bristles);
                Place(canvas, bristles, 0, 0);
                Place(canvas, Rect(15, 13, silver, 2), 15.5, 26);
                Place(canvas, Rect(15, 2, new SolidColorBrush(
                    Color.FromRgb(100, 116, 139))), 15.5, 31);
                Place(canvas, Rect(11, 41, new SolidColorBrush(
                    Color.FromRgb(120, 72, 20)), 3), 17.5, 39);
                break;
            case PenType.Marker:
                var chisel = Poly("16,12 30,4 30,18 16,18", accent);
                _penAccentShapes.Add(chisel);
                Place(canvas, chisel, 0, 0);
                Place(canvas, Rect(20, 62, new SolidColorBrush(
                    Color.FromRgb(226, 232, 240)), 3), 13, 18);
                var markerBand = Rect(20, 10, accent);
                _penAccentShapes.Add(markerBand);
                Place(canvas, markerBand, 13, 30);
                break;
            default: // Fountain
                Place(canvas, Poly("23,2 14,28 23,37 32,28", silver,
                    new SolidColorBrush(Color.FromRgb(100, 116, 139))), 0, 0);
                Place(canvas, new Line
                {
                    X1 = 23, Y1 = 8, X2 = 23, Y2 = 30,
                    Stroke = dark, StrokeThickness = 1.4
                }, 0, 0);
                Place(canvas, new Ellipse
                { Width = 5, Height = 5, Fill = dark }, 20.5, 24);
                Place(canvas, Rect(17, 43, dark, 3), 14.5, 37);
                var fountainBand = Rect(17, 6, accent);
                _penAccentShapes.Add(fountainBand);
                Place(canvas, fountainBand, 14.5, 37);
                break;
        }
        return canvas;
    }

    /// <summary>Sample ink stroke under each tray pen, Note-style:
    /// pencil thin/light, fountain swelling, brush wide pointed
    /// taper, marker bold flat. Follows the chosen ink colour.</summary>
    private System.Windows.Controls.Canvas MakePenSample(PenType type)
    {
        var canvas = new System.Windows.Controls.Canvas
            { Width = 76, Height = 24, HorizontalAlignment =
              HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
        double width = type switch
        {
            PenType.Pencil => 1.6,
            PenType.Brush => 6.5,
            PenType.Marker => 8,
            _ => 3.2,
        };
        var path = new Path
        {
            Data = Geometry.Parse(
                "M4,17 C20,4 34,22 48,10 C58,2 66,8 72,6"),
            Stroke = BrushOf(_color),
            StrokeThickness = width,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Opacity = 1, // sample matches real ink: fully opaque
        };
        _penSampleStrokes.Add(path);
        canvas.Children.Add(path);
        return canvas;
    }

    /// <summary>Stamp in the pen tray (replaces Marker): star/check/
    /// cross/heart/sun/moon/arrow/exclaim, tap slide to place.</summary>
    private Button MakeStampTrayButton()
    {
        var content = new StackPanel();
        var icon = MakeStampIcon(_stamp, 54);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.Margin = new Thickness(0, 24, 0, 24);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock
        {
            Text = "Stamp", FontSize = 10.5, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2)
        });
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = content,
            Margin = new Thickness(3),
            Padding = new Thickness(2, 4, 2, 2),
            ToolTip = "Stamp — choose an icon, tap the slide to place it",
        };
        button.Click += (_, _) =>
        {
            SelectTool(ToolKind.Stamp, keepPopover: true);
            if (StampPanelBorder != null)
                StampPanelBorder.Visibility = Visibility.Visible;
            UpdatePenTypeButtons();
        };
        return button;
    }

    private void BuildStampPanel()
    {
        if (StampPanel == null) return;
        foreach (var kind in StampGeometry.All)
        {
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["LabelButton"],
                Content = MakeStampIcon(kind, 34),
                MinHeight = 52,
                Margin = new Thickness(3),
                ToolTip = StampGeometry.Name(kind) +
                          " stamp — tap the slide to place it"
            };
            var captured = kind;
            button.Click += (_, _) =>
            {
                _stamp = captured;
                if (Canvas != null) Canvas.CurrentStamp = captured;
                SelectTool(ToolKind.Stamp, keepPopover: true);
                UpdatePenTypeButtons();
                ScheduleInkSave();
            };
            _stampButtons.Add((button, kind));
            StampPanel.Children.Add(button);
        }
    }

    /// <summary>Stamp icon drawn from the same outline geometry the
    /// placed stamp uses, in the current ink colour.</summary>
    private System.Windows.Controls.Canvas MakeStampIcon(StampKind kind,
                                                         double size,
                                                         Brush? brush = null)
    {
        brush ??= BrushOf(_color);
        var canvas = new System.Windows.Controls.Canvas
            { Width = size, Height = size };
        double half = size / 2 - 3;
        foreach (var line in StampGeometry.Outline(kind))
        {
            bool closed = line.Count >= 3 &&
                Math.Abs(line[0].X - line[^1].X) < 0.01 &&
                Math.Abs(line[0].Y - line[^1].Y) < 0.01;
            if (StampGeometry.IsFilled(kind) && closed)
            {
                var filled = new Polygon { Fill = brush };
                foreach (var pt in line)
                    filled.Points.Add(new Point(
                        size / 2 + pt.X * half, size / 2 + pt.Y * half));
                canvas.Children.Add(filled);
                continue;
            }
            var poly = new Polyline
            {
                Stroke = brush,
                StrokeThickness = Math.Max(3.2, size / 9),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            foreach (var pt in line)
                poly.Points.Add(new Point(
                    size / 2 + pt.X * half, size / 2 + pt.Y * half));
            canvas.Children.Add(poly);
        }
        return canvas;
    }

    private Button MakeHighlighterTrayButton()
    {
        var canvas = new System.Windows.Controls.Canvas { Width = 46, Height = 80 };
        var chisel = Poly("13,14 33,5 33,20 13,20", BrushOf(_highlighterColor, 170));
        Place(canvas, chisel, 0, 0);
        Place(canvas, Rect(24, 60, new SolidColorBrush(
            Color.FromRgb(226, 232, 240)), 4), 11, 20);
        var band = Rect(24, 12, BrushOf(_highlighterColor));
        _hlAccentShapes.Add(band); // tray tint follows the ink colour
        Place(canvas, band, 11, 34);
        var content = new StackPanel();
        canvas.HorizontalAlignment = HorizontalAlignment.Center;
        content.Children.Add(canvas);
        content.Children.Add(new TextBlock
        {
            Text = "Highlighter", FontSize = 10.5, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2)
        });
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = content,
            Margin = new Thickness(3),
            Padding = new Thickness(2, 4, 2, 2),
            ToolTip = "Highlighter — translucent, wide",
        };
        button.Click += (_, _) => SelectTool(ToolKind.Highlighter, keepPopover: true);
        return button;
    }

    private Button MakeLaserTrayButton()
    {
        var content = new StackPanel();
        var icon = MakeIcon("IconLaser", null, 44);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.Margin = new Thickness(0, 18, 0, 18);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock
        {
            Text = "Laser", FontSize = 10.5, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2)
        });
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = content,
            Margin = new Thickness(3),
            Padding = new Thickness(2, 4, 2, 2),
            ToolTip = "Laser pointer (L) — fading trail, never saved",
        };
        button.Click += (_, _) => Laser_Click(button, new RoutedEventArgs());
        return button;
    }


    // ----- Filled glossy 3D toolbar icons (v0.7.18) -----
    // No thin stroke outlines: solid filled shapes, gradient +
    // gloss highlight + soft shadow, each tool a distinct colour
    // and silhouette so it reads at a glance on the board.
    // Brushes cached/frozen: built once, zero per-switch cost.
    private static readonly Dictionary<string, Brush> _glossCache = new();
    private static Brush Gloss(string key, Color top, Color bottom)
    {
        if (_glossCache.TryGetValue(key, out var b)) return b;
        var g = new LinearGradientBrush(top, bottom, 90);
        g.Freeze();
        return _glossCache[key] = g;
    }
    private static Brush Solid(string hex) =>
        _glossCache.TryGetValue(hex, out var b) ? b
        : _glossCache[hex] = FrozenBrush(new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(hex)));

    private static System.Windows.Controls.Canvas IconCanvas()
    {
        var c = new System.Windows.Controls.Canvas { Width = 26, Height = 26 };
        var shadow = new Ellipse
        {
            Width = 18, Height = 5,
            Fill = Solid("#55000000")
        };
        Place(c, shadow, 4, 21);
        return c;
    }
    private static void GlossStripe(System.Windows.Controls.Canvas c,
                                    double x, double y, double w)
    {
        var s = new Ellipse { Width = w, Height = 4, Fill = Solid("#88FFFFFF") };
        Place(c, s, x, y);
    }

    /// <summary>The Screen button icon, shared verbatim by the main
    /// toolbar and the screen-annotate overlay toolbar: clicking
    /// Screen must show the SAME icon in the SAME place, never a
    /// different glyph/label the teacher has to hunt for.</summary>
    internal static System.Windows.Controls.Canvas MakeScreenIcon()
    {
        var c = IconCanvas();
        Place(c, Rect(22, 15, Gloss("scr", Color.FromRgb(187,247,208),
            Color.FromRgb(22,163,74)), 3), 2, 3);
        Place(c, Rect(18, 11, Solid("#052E16"), 2), 4, 5);
        Place(c, Poly("7,13 12,7 15,11 18,8 18,14 7,14", Solid("#4ADE80")), 0, 0);
        Place(c, Rect(8, 3, Solid("#166534"), 1), 9, 19);
        return c;
    }

    private void InstallGlossyToolIcons()
    {
        if (PointerBtn != null)
        {
            var c = IconCanvas();
            Place(c, Poly("6,2 20,13 13,14.5 16,22 12.5,23.5 9.5,16 5,20",
                Gloss("ptr", Color.FromRgb(224,242,254), Color.FromRgb(56,189,248)),
                Solid("#075985")), 0, 0);
            GlossStripe(c, 7, 4, 7);
            PointerBtn.Content = c;
        }
        if (PenBtn != null)
        {
            var c = IconCanvas();
            Place(c, Poly("17,2 23,8 11,20 5,21 6,15",
                Gloss("pen", Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                Solid("#4C1D95")), 0, 0);
            Place(c, Poly("6,15 11,20 5,21", Solid("#F59E0B")), 0, 0);
            Place(c, Poly("17,2 20,5 14,11 11,8", Solid("#EDE9FE")), 0, 0);
            PenBtn.Content = c;
        }
        if (HighlighterBtn != null)
        {
            var c = IconCanvas();
            Place(c, Poly("14,2 23,11 13,21 4,21 4,12",
                Gloss("hl", Color.FromRgb(254,240,138), Color.FromRgb(234,179,8)),
                Solid("#854D0E")), 0, 0);
            Place(c, Poly("14,2 17,5 8,14 4,12", Solid("#FFF7CC")), 0, 0);
            Place(c, Rect(10, 4, Solid("#F97316"), 1), 5, 17);
            HighlighterBtn.Content = c;
        }
        if (EraserBtn != null)
        {
            var c = IconCanvas();
            Place(c, Poly("15,3 23,11 14,20 6,20 3,17 3,14",
                Gloss("era", Color.FromRgb(251,207,232), Color.FromRgb(236,72,153)),
                Solid("#831843")), 0, 0);
            Place(c, Poly("15,3 18,6 9,15 6,12", Solid("#FFFFFF")), 0, 0);
            Place(c, Rect(19, 3, Solid("#38BDF8"), 1.5), 3, 20);
            EraserBtn.Content = c;
        }
        if (ShapesBtn != null)
        {
            var c = IconCanvas();
            Place(c, Poly("3,21 10,8 17,21",
                Gloss("tri", Color.FromRgb(153,246,228), Color.FromRgb(13,148,136)),
                Solid("#134E4A")), 0, 0);
            var circle = new Ellipse { Width = 12, Height = 12,
                Fill = Gloss("cir", Color.FromRgb(254,215,170), Color.FromRgb(249,115,22)),
                Stroke = Solid("#7C2D12"), StrokeThickness = 1 };
            Place(c, circle, 13, 3);
            Place(c, Rect(9, 9, Gloss("sq", Color.FromRgb(221,214,254),
                Color.FromRgb(139,92,246)), 2), 14, 13);
            GlossStripe(c, 15, 4, 6);
            ShapesBtn.Content = c;
        }
        if (ScreenToolbarBtn != null)
            ScreenToolbarBtn.Content = MakeScreenIcon();
        if (SelectBtn != null)
        {
            var c = IconCanvas();
            var ring = new Ellipse { Width = 19, Height = 17,
                Fill = Solid("#33FB923C"), Stroke = Solid("#F97316"),
                StrokeThickness = 3.5, StrokeDashArray = new DoubleCollection { 2, 1.2 } };
            Place(c, ring, 3, 3);
            Place(c, Poly("12,9 18,15 14.5,15.5 16,19 13.5,20 12,16.5 10,18",
                Solid("#FFFFFF"), Solid("#9A3412")), 0, 0);
            SelectBtn.Content = c;
        }
        if (UndoBtn != null)
        {
            var c = IconCanvas();
            Place(c, Poly("10,4 4,10 10,16 10,12 17,12 20,15 20,8 14,5 10,5",
                Gloss("undo", Color.FromRgb(191,219,254), Color.FromRgb(37,99,235)),
                Solid("#1E3A8A")), 0, 2);
            UndoBtn.Content = c;
        }
        if (RedoBtn != null)
        {
            var c = IconCanvas();
            Place(c, Poly("16,4 22,10 16,16 16,12 9,12 6,15 6,8 12,5 16,5",
                Gloss("redo", Color.FromRgb(153,246,228), Color.FromRgb(13,148,136)),
                Solid("#134E4A")), 0, 2);
            RedoBtn.Content = c;
        }
        UpdateToolbarSubtypeIcons();
    }

    // ----- Last-selected subtype on the Pen / Shapes buttons -----
    // The glossy family icon stays (readable at a glance); a white
    // badge disc at its bottom-right corner carries the subtype the
    // teacher last picked in the popover (pencil/fountain/brush or
    // stamp; the concrete shape, or intelligent identification), so
    // the toolbar itself answers "which pen / which shape is armed?"
    // without reopening the popover. Tooltip + dock label name it too.

    private string PenSubtypeName() => _tool == ToolKind.Stamp
        ? "Stamp: " + StampGeometry.Name(_stamp)
        : _penType switch
        {
            PenType.Pencil => "Pencil",
            PenType.Brush => "Brush",
            PenType.Marker => "Marker",
            _ => "Fountain pen",
        };

    private string ShapeSubtypeName() => _intelligentShapes
        ? "Intelligent identification"
        : _shape switch
        {
            ShapeKind.Line => "Line",
            ShapeKind.Arrow => "Arrow",
            ShapeKind.Rectangle => "Rectangle",
            ShapeKind.Ellipse => "Ellipse",
            ShapeKind.Circle => "Circle",
            ShapeKind.Triangle => "Triangle",
            ShapeKind.RightTriangle => "Right triangle",
            ShapeKind.Axes => "Axes (x, y)",
            ShapeKind.Square => "Square",
            ShapeKind.Trapezoid => "Trapezoid",
            ShapeKind.Polyline => "Polyline",
            ShapeKind.DottedLine => "Dotted line",
            ShapeKind.Curve => "Curve",
            ShapeKind.Table => "Table",
            _ => "Shapes",
        };

    private static void SetSubtypeBadge(Button? button, FrameworkElement glyph,
                                        string ringHex)
    {
        if (button?.Content is not System.Windows.Controls.Canvas canvas)
            return;
        // Drop the previous badge (disc + glyph), keep the family icon.
        for (int i = canvas.Children.Count - 1; i >= 0; i--)
            if (canvas.Children[i] is FrameworkElement fe &&
                fe.Name.StartsWith("SubtypeBadge", StringComparison.Ordinal))
                canvas.Children.RemoveAt(i);
        var disc = new Ellipse
        {
            Name = "SubtypeBadgeDisc",
            Width = 16, Height = 16,
            Fill = Brushes.White,
            Stroke = Solid(ringHex),
            StrokeThickness = 1.4,
        };
        // Canvas is 26x26 inside the 40px button; the badge may
        // overflow the canvas corner a few px and still sit inside
        // the button (WPF does not clip canvas children by default).
        Place(canvas, disc, 12.5, 12.5);
        glyph.Name = "SubtypeBadgeGlyph";
        Place(canvas, glyph, 14.5, 14.5);
    }

    private void UpdateToolbarSubtypeIcons()
    {
        string penSig = _tool == ToolKind.Stamp
            ? "stamp:" + _stamp : "pen:" + _penType;
        if (penSig != _penSubtypeSig && PenBtn != null)
        {
            _penSubtypeSig = penSig;
            FrameworkElement glyph = _tool == ToolKind.Stamp
                ? MakeStampIcon(_stamp, 12, Solid("#4C1D95"))
                : MakeIcon(_penType switch
                  {
                      PenType.Pencil => "IconPencil",
                      PenType.Brush => "IconBrush",
                      PenType.Marker => "IconMarker",
                      _ => "IconFountain",
                  }, Solid("#4C1D95"), 12);
            glyph.Width = 12; glyph.Height = 12;
            SetSubtypeBadge(PenBtn, glyph, "#7C3AED");
            PenBtn.ToolTip = _tool == ToolKind.Stamp
                ? PenSubtypeName() + " — in Pen options (P)"
                : "Pen: " + PenSubtypeName() +
                  " (P) — click again for pen options";
        }

        string shapeSig = _intelligentShapes
            ? "intelligent" : "shape:" + _shape;
        if (shapeSig != _shapeSubtypeSig && ShapesBtn != null)
        {
            _shapeSubtypeSig = shapeSig;
            var glyph = MakeIcon(_intelligentShapes
                ? "IconIntelligent"
                : _shape switch
                  {
                      ShapeKind.Line => "IconShapeLine",
                      ShapeKind.Arrow => "IconShapeArrow",
                      ShapeKind.Rectangle => "IconShapeRect",
                      ShapeKind.Ellipse => "IconShapeEllipse",
                      ShapeKind.Circle => "IconShapeCircle",
                      ShapeKind.Triangle => "IconShapeTriangle",
                      ShapeKind.RightTriangle => "IconShapeRightTriangle",
                      ShapeKind.Axes => "IconShapeAxes",
                      ShapeKind.Square => "IconShapeSquare",
                      ShapeKind.Trapezoid => "IconShapeTrapezoid",
                      ShapeKind.Polyline => "IconShapePolyline",
                      ShapeKind.DottedLine => "IconShapeDotted",
                      ShapeKind.Curve => "IconShapeCurve",
                      ShapeKind.Table => "IconShapeTable",
                      _ => "IconShapes",
                  }, Solid("#134E4A"), 12);
            glyph.Width = 12; glyph.Height = 12;
            SetSubtypeBadge(ShapesBtn, glyph, "#0D9488");
            ShapesBtn.ToolTip = "Shapes: " + ShapeSubtypeName() +
                " (T) — click again for shape options";
        }
    }

    private void UpdatePenTypeButtons()
    {
        foreach (var (button, type) in _penTypeButtons)
            SetPickerButtonActive(button,
                type == _penType && _tool == ToolKind.Pen);
        SetPickerButtonActive(_stampTrayButton,
                              _tool == ToolKind.Stamp);
        foreach (var (button, kind) in _stampButtons)
            SetPickerButtonActive(button, kind == _stamp);
        SetPickerButtonActive(_highlighterTrayButton,
                              _tool != ToolKind.Laser);
        SetPickerButtonActive(_laserTrayButton,
                              _tool == ToolKind.Laser);
        UpdateToolbarSubtypeIcons();
    }

    // ----- Tools -----

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (ToolClickIsPressRelease(sender)) return;
        if (sender is not Button { Tag: string tag }) return;
        var tool = Enum.Parse<ToolKind>(tag);

        // Clicking pen/highlighter/eraser/shapes again opens its own
        // options popover (pen and highlighter are separate now).
        if (tool == _tool && tool is ToolKind.Pen or ToolKind.Highlighter
                or ToolKind.Eraser or ToolKind.Shapes)
        {
            var pop = tool switch
            {
                ToolKind.Pen => PenPop,
                ToolKind.Highlighter => HighlighterPop,
                ToolKind.Eraser => EraserPop,
                _ => ShapesPop
            };
            bool wasOpen = pop?.Visibility == Visibility.Visible;
            if (!wasOpen && pop is not null)
            {
                // Sync only what this popover shows, and never on
                // close (closing paid the full sync before).
                if (pop == PenPop || pop == HighlighterPop)
                {
                    SyncColorUi();
                    SyncThicknessUi();
                }
                else if (pop == ShapesPop)
                {
                    SyncThicknessUi();
                    UpdateShapeButtons();
                }
                else if (tool == ToolKind.Eraser)
                    UpdateEraserModeButtons();
            }
            ClosePopovers();
            if (pop != null)
                pop.Visibility = wasOpen ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        SelectTool(tool);
        if (tool == ToolKind.Shapes && ShapesPop != null)
        {
            SyncThicknessUi();
            UpdateShapeButtons();
            ShapesPop.Visibility = Visibility.Visible; // choose shape / ruler first time
        }
    }

    private void SelectTool(ToolKind tool, bool keepPopover = false)
    {
        // Fast path (perf trial): re-selecting the active tool
        // with no popover intent changes nothing; skip the whole
        // UI sync so repeated taps/keys never queue layout work
        // ahead of the next stroke. First call always syncs.
        if (_toolUiSynced &&
            PerfPolicy.ToolSelectIsNoOp(tool == _tool, keepPopover))
            return;
        _tool = tool;
        DisarmEyedropper();
        // Geometry instruments stay while choosing ink/shapes, and are
        // dismissed when switching to pointer/eraser/select/laser.
        if (Canvas != null && tool is ToolKind.Pointer or ToolKind.Eraser
                or ToolKind.Select or ToolKind.Laser or ToolKind.Lasso
                or ToolKind.Stamp)
            Canvas.SetGeoTool(GeoToolKind.None);
        if (Canvas != null)
        {
            Canvas.Tool = tool;
            UpdateCursorVisibility();
            // Select and Lasso share the selection: switching between
            // them keeps the group for move/resize/duplicate/delete.
            if (tool is not (ToolKind.Select or ToolKind.Lasso or ToolKind.Shapes))
                Canvas.ClearSelection();
        }
        SetToolButtonActive(PointerBtn, tool == ToolKind.Pointer);
        SetToolButtonActive(PenBtn, tool is ToolKind.Pen or ToolKind.Stamp);
        SetToolButtonActive(HighlighterBtn, tool is ToolKind.Highlighter or ToolKind.Laser);
        SetToolButtonActive(EraserBtn, tool == ToolKind.Eraser);
        // One Select button for Lasso (priority) + Rectangle.
        SetToolButtonActive(SelectBtn,
            tool is ToolKind.Select or ToolKind.Lasso);
        if (SelectBtnIcon != null && _selectIconLasso != _selectionLasso)
        {
            _selectIconLasso = _selectionLasso;
            SelectBtnIcon.Data = (Geometry)Application.Current.Resources[
                _selectionLasso ? "IconLasso" : "IconSelect"];
            if (SelectBtn != null)
                SelectBtn.ToolTip = _selectionLasso
                    ? "Select: Lasso loop (Q) — click again for Lasso / Rectangle options"
                    : "Select: Rectangle box (S) — click again for Lasso / Rectangle options";
        }
        SetToolButtonActive(ShapesBtn, tool == ToolKind.Shapes);
        foreach (var b in new Button?[] { PointerBtn, PenBtn, HighlighterBtn,
                     EraserBtn, ShapesBtn, SelectBtn, UndoBtn, RedoBtn,
                     FullscreenBtn, ScreenToolbarBtn })
            if (b?.ToolTip is string tip)
                AutomationProperties.SetName(b, tip);
        if (!keepPopover) ClosePopovers();
        UpdateColorDots();      // selected slot is per tool
        UpdateThicknessButtons(); // circles show the active tool's size
        // Tray highlight lives inside the pen/highlighter popovers:
        // only touch it when one is open (syncs on open anyway).
        if (PenPop?.Visibility == Visibility.Visible
            || HighlighterPop?.Visibility == Visibility.Visible)
            UpdatePenTypeButtons();
        // Pen<->Stamp share PenBtn: badge follows even when the
        // popover (and its tray sync above) is closed. Sig-guarded.
        UpdateToolbarSubtypeIcons();
        OnDockToolSelected(tool); // label pill + active dot
        _toolUiSynced = true;
    }

    // ----- Colourful 3D toolbar + unmistakable selection (v0.7.7) -----
    // Each tool owns a hue. Unselected: translucent hue chip with a
    // bright hue icon (readable on the adaptive glass over light
    // and dark slides). Selected: saturated hue gradient, white
    // icon, thick white ring and a 14% scale-up — visible from
    // the back of the classroom, never a subtle tint change.
    private static readonly Dictionary<string, Color> ToolHues = new()
    {
        ["Pointer"] = Color.FromRgb(56, 189, 248),     // sky
        ["Pen"] = Color.FromRgb(167, 139, 250),        // violet
        ["Highlighter"] = Color.FromRgb(250, 204, 21), // yellow
        ["Eraser"] = Color.FromRgb(244, 114, 182),     // pink
        ["Shapes"] = Color.FromRgb(45, 212, 191),      // teal
        ["Lasso"] = Color.FromRgb(251, 146, 60),       // orange
        ["Select"] = Color.FromRgb(251, 146, 60),
        ["Thickness"] = Color.FromRgb(34, 211, 238),   // cyan
        ["Lock"] = Color.FromRgb(251, 191, 36),        // amber
        ["Fullscreen"] = Color.FromRgb(129, 140, 248), // indigo
        ["Fit"] = Color.FromRgb(96, 165, 250),         // blue
    };

    private static Color HueFor(Button button)
    {
        string key = button.Tag as string ?? "";
        if (ToolHues.TryGetValue(key, out var hue)) return hue;
        string name = button.Name ?? "";
        foreach (var (k, v) in ToolHues)
            if (name.Contains(k, StringComparison.OrdinalIgnoreCase))
                return v;
        if (name.Contains("Ruler") || name.Contains("Compass")
            || name.Contains("Divider") || name.Contains("Square")
            || name.Contains("Drafter") || name.Contains("Protractor"))
            return Color.FromRgb(74, 222, 128); // geometry green
        return Color.FromRgb(129, 140, 248);
    }

    private static Color Mix(Color c, Color other, double t) =>
        Color.FromRgb(
            (byte)(c.R + (other.R - c.R) * t),
            (byte)(c.G + (other.G - c.G) * t),
            (byte)(c.B + (other.B - c.B) * t));

    private static Brush FrozenBrush(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static readonly Dictionary<(Color, bool), Brush> _chipCache = new();

    private static Brush ChipBrush(Color hue, bool active)
    {
        // Cached (v0.7.18): tool switches rebuilt every gradient
        // brush for every button, forcing layout/render churn.
        if (_chipCache.TryGetValue((hue, active), out var cached))
            return cached;
        var made = MakeChipBrush(hue, active);
        _chipCache[(hue, active)] = made;
        return made;
    }

    private static Brush MakeChipBrush(Color hue, bool active)
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        if (active)
        {
            gradient.GradientStops.Add(new GradientStop(
                Mix(hue, Colors.White, 0.28), 0));
            gradient.GradientStops.Add(new GradientStop(hue, 0.5));
            gradient.GradientStops.Add(new GradientStop(
                Mix(hue, Colors.Black, 0.30), 1));
        }
        else
        {
            gradient.GradientStops.Add(new GradientStop(
                Color.FromArgb(64, hue.R, hue.G, hue.B), 0));
            gradient.GradientStops.Add(new GradientStop(
                Color.FromArgb(30, hue.R, hue.G, hue.B), 1));
        }
        return FrozenBrush(gradient);
    }

    private static readonly Dictionary<Button, bool> _toolBtnState = new();

    internal static void SetToolButtonActive(Button? button, bool active)
    {
        if (button == null) return;
        // Unchanged buttons are not touched (v0.7.18): rewriting
        // background/border/transform on all of them every switch
        // invalidated toolbar layout each time.
        if (_toolBtnState.TryGetValue(button, out var was) && was == active)
            return;
        _toolBtnState[button] = active;
        var hue = HueFor(button);
        button.Background = ChipBrush(hue, active);
        button.Foreground = active
            ? Brushes.White
            : FrozenBrush(new SolidColorBrush(
                Mix(hue, Colors.White, 0.30)));
        button.BorderBrush = active
            ? Brushes.White
            : FrozenBrush(new SolidColorBrush(
                Color.FromArgb(140, hue.R, hue.G, hue.B)));
        button.BorderThickness = new Thickness(active ? 2.5 : 1);
        button.FontWeight = active ? FontWeights.Bold
                                   : FontWeights.SemiBold;
        SetDockBaseScale(button, active ? 1.14 : 1.0);
    }

    /// <summary>Picker cells (pen tray, stamps, eraser/select/
    /// shape modes): selected = saturated gradient + thick white
    /// ring + scale + bold label; unselected = quiet panel.</summary>
    private static readonly Dictionary<Button, bool> _pickerBtnState = new();
    internal static void SetPickerButtonActive(Button? button,
                                               bool active)
    {
        if (button == null) return;
        // Unchanged cells untouched (same guard as tool buttons):
        // rewriting transform/background on ~15 cells per sync
        // render-invalidated all of them for nothing.
        if (_pickerBtnState.TryGetValue(button, out var was) && was == active)
            return;
        _pickerBtnState[button] = active;
        var hue = Color.FromRgb(99, 102, 241); // indigo accent
        button.Background = active
            ? ChipBrush(hue, true)
            : (Brush)Application.Current.Resources["PanelAltBrush"];
        button.Foreground = Brushes.White;
        button.BorderBrush = active
            ? Brushes.White
            : (Brush)Application.Current.Resources["BorderBrush2"];
        button.BorderThickness = new Thickness(active ? 3 : 1);
        SetDockBaseScale(button, 1.0); // picker cells never move
        if (button.Content is StackPanel panel)
            foreach (var label in panel.Children.OfType<TextBlock>())
                label.FontWeight = active ? FontWeights.Bold
                                          : FontWeights.Normal;
    }

    // ----- Eraser modes (labelled picker) -----
    private void SetEraserMode(EraserMode mode)
    {
        _eraserMode = mode;
        if (Canvas != null) Canvas.EraserMode = mode;
        SelectTool(ToolKind.Eraser);
        UpdateEraserModeButtons();
        ScheduleInkSave();
    }
    private void EraserPartial_Click(object sender, RoutedEventArgs e) =>
        SetEraserMode(EraserMode.Partial);
    private void EraserStroke_Click(object sender, RoutedEventArgs e) =>
        SetEraserMode(EraserMode.Stroke);
    private void EraserClear_Click(object sender, RoutedEventArgs e)
    {
        // Clear all acts at once on this tap: only the CURRENT
        // single page's annotation is removed (undoable), then
        // back to Partial so a stray tap never wipes twice.
        SetEraserMode(EraserMode.ClearAll);
        Canvas?.ClearAllInk();
        SetEraserMode(EraserMode.Partial);
        ClosePopovers();
    }
    private void EraserClearWhole_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        // Clear WHOLE annotation from the document (every page),
        // guarded by two confirmations, Yes/No/Cancel each. No or
        // Cancel at either step changes nothing. One undo unit:
        // Undo restores the whole annotation, Redo clears again.
        if (_strokes.Count == 0) return;
        var first = InAppDialog.ShowYesNoCancel(this,
            "You want to erase whole annotation from the document?",
            "AnyInk");
        if (first != MessageBoxResult.Yes) return;
        var second = InAppDialog.ShowYesNoCancel(this,
            "Are you Sure???",
            "AnyInk");
        if (!Models.PerfPolicy.ClearWholeConfirmed(
                first == MessageBoxResult.Yes,
                second == MessageBoxResult.Yes))
            return;
        var removed = _strokes.ToList();
        _strokes.Clear();
        Canvas?.ClearSelection();
        PushUndo(new UndoEntry(new(), removed));
        RefreshCanvasStrokes();
        ScheduleAutosave();
        SetEraserMode(EraserMode.Partial);
    }
    private void UpdateEraserModeButtons()
    {
        foreach (var (button, mode) in new[]
        {
            (EraserPartialBtn, EraserMode.Partial),
            (EraserStrokeBtn, EraserMode.Stroke),
            (EraserClearBtn, EraserMode.ClearAll)
        })
        {
            SetPickerButtonActive(button, mode == _eraserMode);
        }
    }

    // ----- Merged selection: Lasso first, Rectangle inside -----
    private void SelectTool_Click(object sender, RoutedEventArgs e)
    {
        if (ToolClickIsPressRelease(sender)) return;
        if (_tool is ToolKind.Select or ToolKind.Lasso)
        {
            bool wasOpen = SelectPop?.Visibility == Visibility.Visible;
            ClosePopovers();
            if (SelectPop != null && !wasOpen)
            {
                UpdateSelectModeButtons();
                SelectPop.Visibility = Visibility.Visible;
            }
            return;
        }
        SelectTool(_selectionLasso ? ToolKind.Lasso : ToolKind.Select);
    }
    private void SelectLasso_Click(object sender, RoutedEventArgs e)
    {
        _selectionLasso = true;
        SelectTool(ToolKind.Lasso);
        ScheduleInkSave();
    }
    private void SelectRect_Click(object sender, RoutedEventArgs e)
    {
        _selectionLasso = false;
        SelectTool(ToolKind.Select);
        ScheduleInkSave();
    }
    private void UpdateSelectModeButtons()
    {
        SetPickerButtonActive(SelectLassoBtn, _selectionLasso);
        SetPickerButtonActive(SelectRectBtn, !_selectionLasso);
    }

    private void ClosePopovers_Click(object sender, RoutedEventArgs e) =>
        ClosePopovers();

    private void ClosePopovers()
    {
        // Null-conditional throughout: a missing popover element (stale
        // BAML / namescope mismatch) must never crash startup or tool
        // switching. This exact dereference crashed v0.2.4 on launch.
        if (PenPop is { Visibility: Visibility.Visible }) PenPop.Visibility = Visibility.Collapsed;
        if (HighlighterPop is { Visibility: Visibility.Visible }) HighlighterPop.Visibility = Visibility.Collapsed;
        if (EraserPop is { Visibility: Visibility.Visible }) EraserPop.Visibility = Visibility.Collapsed;
        if (SelectPop is { Visibility: Visibility.Visible }) SelectPop.Visibility = Visibility.Collapsed;
        if (ShapesPop is { Visibility: Visibility.Visible }) ShapesPop.Visibility = Visibility.Collapsed;
        if (RadialCanvas is { Visibility: Visibility.Visible }) RadialCanvas.Visibility = Visibility.Collapsed;
        if (PageColourPop is { Visibility: Visibility.Visible }) PageColourPop.Visibility = Visibility.Collapsed;
    }

    private int _tableRows = 3;
    private int _tableCols = 3;

    /// <summary>Table rows/columns steppers (touch targets) +
    /// Create. Values clamp 1..50 and feed drag-draw too.</summary>
    private void InitTablePanel()
    {
        void Sync()
        {
            _tableRows = Math.Clamp(_tableRows, 1, 50);
            _tableCols = Math.Clamp(_tableCols, 1, 50);
            if (TableRowsValue != null)
                TableRowsValue.Text = _tableRows.ToString();
            if (TableColsValue != null)
                TableColsValue.Text = _tableCols.ToString();
            if (Canvas != null)
            {
                Canvas.TableRows = _tableRows;
                Canvas.TableCols = _tableCols;
            }
        }
        if (TableRowsMinus != null)
            TableRowsMinus.Click += (_, _) => { _tableRows--; Sync(); };
        if (TableRowsPlus != null)
            TableRowsPlus.Click += (_, _) => { _tableRows++; Sync(); };
        if (TableColsMinus != null)
            TableColsMinus.Click += (_, _) => { _tableCols--; Sync(); };
        if (TableColsPlus != null)
            TableColsPlus.Click += (_, _) => { _tableCols++; Sync(); };
        if (TableCreateBtn != null)
            TableCreateBtn.Click += (_, _) =>
            {
                if (_doc == null || Canvas == null) return;
                ClosePopovers();
                Canvas.CreateTable(_tableRows, _tableCols);
                // Stay in Shapes with the table selected: interior/
                // grid drag moves it, handles scale it, front
                // colour/thickness modify it, Done stays in Shapes.
                // (No Pointer switch; Pointer line-modify unchanged.)
                SelectTool(ToolKind.Shapes);
            };
        Sync();
    }

    private void UpdateShapeButtons()
    {
        foreach (var (button, kind) in _shapeButtons)
            SetPickerButtonActive(button,
                !_intelligentShapes && kind == _shape);
        SetPickerButtonActive(_intelligentCellButton,
                              _intelligentShapes);
        if (IntelligentToggleText != null)
            IntelligentToggleText.Text = _intelligentShapes
                ? "Intelligent identification: On"
                : "Intelligent identification: Off";
        SetPickerButtonActive(IntelligentToggleBtn,
                              _intelligentShapes);
        if (TablePanel != null)
            TablePanel.Visibility = !_intelligentShapes &&
                _shape == ShapeKind.Table
                ? Visibility.Visible : Visibility.Collapsed;
        if (ShapeHintText != null)
            ShapeHintText.Text = !_intelligentShapes &&
                    _shape == ShapeKind.Table
                ? "Choose rows and columns, Create table, then drag inside it to move, handles to resize. Or drag on the page to size it."
                : _intelligentShapes
                ? "Draw a rough shape freehand — it snaps perfect. Click an existing shape to select and modify it here."
                : "Drag empty area to draw. Click an existing shape to select it, then change colour/thickness here.";
        UpdateToolbarSubtypeIcons();
    }

    /// <summary>Intelligent identification on/off (toggle row + first
    /// grid cell). On: freehand shapes snap perfect. Off: the last
    /// concrete shape is dragged out as before. Persisted.</summary>
    private void SetIntelligentShapes(bool on)
    {
        _intelligentShapes = on;
        if (Canvas != null) Canvas.IntelligentShapes = on;
        SelectTool(ToolKind.Shapes, keepPopover: true);
        UpdateShapeButtons();
        ScheduleInkSave();
    }

    private void IntelligentToggle_Click(object sender, RoutedEventArgs e) =>
        SetIntelligentShapes(!_intelligentShapes);

    // ----- Colour wheel + hex + recent (both popovers, same slots) -----

    private ColorWheel[] Wheels => new[]
        { ColorWheelControl, HlColorWheelControl, ShapeColorWheelControl }
        .Where(w => w != null).Cast<ColorWheel>().ToArray();
    private Slider[] BrightnessSliders => new[]
        { BrightnessSlider, HlBrightnessSlider, ShapeBrightnessSlider }
        .Where(s => s != null).Cast<Slider>().ToArray();
    private TextBox[] HexBoxes => new[] { HexBox, HlHexBox, ShapeHexBox }
        .Where(t => t != null).Cast<TextBox>().ToArray();

    private void InitColorWheel()
    {
        _recentColors = RecentColorsStore.Load();
        RebuildRecentColors();
        foreach (var wheel in Wheels)
            wheel.ColorPicked += hex =>
                ApplyInkColor(hex, pushRecent: false, editSlot: true);
        foreach (var slider in BrightnessSliders)
            slider.ValueChanged += (_, e) =>
            {
                if (_syncingColor) return;
                foreach (var wheel in Wheels) wheel.SetBrightness(e.NewValue);
                if (Wheels.Length > 0)
                    ApplyInkColor(Wheels[0].CurrentHex, pushRecent: false, editSlot: true);
            };
        foreach (var box in HexBoxes)
            box.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                string? parsed = ColorMath.ParseHex(box.Text);
                if (parsed != null)
                    ApplyInkColor(parsed, pushRecent: true, editSlot: true);
                else SyncColorUi(); // revert invalid text
                e.Handled = true;
            };
        SyncColorUi();
    }

    /// <summary>Applies a colour to the active ink. A pick
    /// (<paramref name="editSlot"/> true from wheel/hex/recent/
    /// eyedropper) is CUSTOM and never touches the main five —
    /// unless a slot was explicitly armed with its pencil badge,
    /// in which case exactly that slot is rewritten.</summary>
    private void ApplyInkColor(string hex, bool pushRecent, bool editSlot)
    {
        string? parsed = ColorMath.ParseHex(hex);
        if (parsed == null) return;
        if (editSlot)
        {
            if (InkPalette.ApplyPick(_palette, _editingSlot, parsed))
            {
                SelectedSlot = _editingSlot!.Value;
                ActiveCustom = false;
            }
            else
            {
                ActiveCustom = true;
                if (_tool == ToolKind.Highlighter) _customHighlighterColor = parsed;
                else _customColor = parsed;
            }
        }
        if (_tool == ToolKind.Highlighter)
        {
            _highlighterColor = parsed;
            if (Canvas != null) Canvas.HighlighterColor = parsed;
        }
        else
        {
            _color = parsed;
            if (Canvas != null) Canvas.CurrentColor = parsed;
        }
        // Selected shape/art recolours with the dots/wheel (edit).
        if (Canvas?.ApplySelectionStyle(parsed, null) is { } styleItems)
        {
            PushUndo(new UndoEntry(new(), new(), styleItems));
            ScheduleAutosave();
        }
        if (pushRecent)
        {
            _recentColors = ColorMath.PushRecent(_recentColors, parsed);
            RecentColorsStore.Save(_recentColors);
            RebuildRecentColors();
        }
        UpdateColorDots();
        SyncColorUi();
        ScheduleInkSave();
    }

    private void SyncColorUi()
    {
        string current = _tool == ToolKind.Highlighter ? _highlighterColor : _color;
        _syncingColor = true;
        try
        {
            foreach (var wheel in Wheels) wheel.SetColor(current);
            if (Wheels.Length > 0)
                foreach (var slider in BrightnessSliders)
                    slider.Value = Wheels[0].Brightness;
            foreach (var box in HexBoxes)
                if (!box.IsKeyboardFocused)
                    box.Text = "#" + current[3..]; // #RRGGBB
            if (CurrentColorPreview != null)
                CurrentColorPreview.Background = BrushOf(_color);
            if (HlCurrentColorPreview != null)
                HlCurrentColorPreview.Background = BrushOf(_highlighterColor);
            if (ShapeCurrentColorPreview != null)
                ShapeCurrentColorPreview.Background = BrushOf(_color);
        }
        finally { _syncingColor = false; }
    }

    private void RebuildRecentColors()
    {
        foreach (var (panel, label) in new[]
                 { (RecentPanel, RecentLabel), (HlRecentPanel, HlRecentLabel) })
        {
            if (panel == null) continue;
            panel.Children.Clear();
            foreach (string color in _recentColors)
            {
                var button = new Button
                {
                    Style = (Style)Resources["ToolButton"],
                    Width = 34,
                    Height = 34,
                    Content = new Ellipse
                    {
                        Width = 24,
                        Height = 24,
                        Fill = BrushOf(color),
                        Stroke = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                        StrokeThickness = 1
                    },
                    ToolTip = "Recent colour " + color + " (custom colour)"
                };
                string captured = color;
                button.Click += (_, _) =>
                    ApplyInkColor(captured, pushRecent: true, editSlot: true);
                panel.Children.Add(button);
            }
            if (label != null)
                label.Visibility = _recentColors.Count > 0
                    ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ----- Geometry overlays + laser (Note 3 inspired; overlays never exported) -----

    private void Ruler_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas == null) return;
        Canvas.RulerVisible = !Canvas.RulerVisible;
        SetToolButtonActive(RulerBtn, Canvas.RulerVisible);
        ClosePopovers();
    }

    private void Protractor_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas == null) return;
        Canvas.ProtractorVisible = !Canvas.ProtractorVisible;
        SetToolButtonActive(ProtractorBtn, Canvas.ProtractorVisible);
        ClosePopovers();
    }

    private void Laser_Click(object sender, RoutedEventArgs e)
    {
        SelectTool(ToolKind.Laser);
        ClosePopovers();
    }

    // ----- Geometry box buttons -----

    private void Compass_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas == null) return;
        if (Canvas.ActiveGeoTool != GeoToolKind.Compass)
            _toolBeforeCompass = _tool is ToolKind.Pen or ToolKind.Highlighter
                or ToolKind.Shapes ? _tool : ToolKind.Pen;
        Canvas.ToggleGeoTool(GeoToolKind.Compass);
        ClosePopovers(); // instrument is out; menu gets out of the way
    }
    private void Divider_Click(object sender, RoutedEventArgs e)
    {
        Canvas?.ToggleGeoTool(GeoToolKind.Divider);
        ClosePopovers();
    }
    private void DividerLock_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas != null) Canvas.SetDividerLocked(!Canvas.DividerLocked);
    }
    private void SetSquare45_Click(object sender, RoutedEventArgs e)
    {
        Canvas?.ToggleGeoTool(GeoToolKind.SetSquare45);
        ClosePopovers();
    }
    private void SetSquare60_Click(object sender, RoutedEventArgs e)
    {
        Canvas?.ToggleGeoTool(GeoToolKind.SetSquare60);
        ClosePopovers();
    }
    private void Drafter_Click(object sender, RoutedEventArgs e)
    {
        Canvas?.ToggleGeoTool(GeoToolKind.Drafter);
        ClosePopovers();
    }

    private void SyncGeometryButtons()
    {
        if (Canvas == null) return;
        SetToolButtonActive(CompassBtn, Canvas.ActiveGeoTool == GeoToolKind.Compass);
        SetToolButtonActive(DividerBtn, Canvas.ActiveGeoTool == GeoToolKind.Divider);
        SetToolButtonActive(DividerLockBtn, Canvas.DividerLocked);
        SetToolButtonActive(SetSquare45Btn, Canvas.ActiveGeoTool == GeoToolKind.SetSquare45);
        SetToolButtonActive(SetSquare60Btn, Canvas.ActiveGeoTool == GeoToolKind.SetSquare60);
        SetToolButtonActive(DrafterBtn, Canvas.ActiveGeoTool == GeoToolKind.Drafter);
        SetToolButtonActive(RulerBtn, Canvas.RulerVisible);
        SetToolButtonActive(ProtractorBtn, Canvas.ProtractorVisible);
    }

    // ----- About -----

    private void About_Click(object sender, RoutedEventArgs e)
    {
        if (AboutVersionText != null)
            AboutVersionText.Text = $"Version {UpdateService.CurrentVersion}";
        // Live tier read: verifies the GPU is actually in use.
        if (AboutGraphicsText != null)
            AboutGraphicsText.Text = Services.GraphicsInfo.Label +
                "\n" + _frameTelemetry.Describe() +
                "\nDiagnostics: %AppData%\\AnyInk\\diagnostics-summary.txt";
        if (AboutOverlay != null) AboutOverlay.Visibility = Visibility.Visible;
    }

    private void AboutClose_Click(object sender, RoutedEventArgs e)
    {
        if (AboutOverlay is { Visibility: Visibility.Visible }) AboutOverlay.Visibility = Visibility.Collapsed;
    }

    private void AboutGitHub_Click(object sender, RoutedEventArgs e) =>
        OpenInBrowser("https://github.com/Ahsann4567/AnyInk");

    // ----- Air Command-style radial quick menu -----

    private void ShowRadialMenu(Point at)
    {
        if (RadialCanvas == null) return;
        RadialCanvas.Children.Clear();
        RadialCanvas.Visibility = Visibility.Visible;

        double cx = Math.Clamp(at.X, 92, Math.Max(92, (Stage?.ActualWidth ?? 0) - 92));
        double cy = Math.Clamp(at.Y, 92, Math.Max(92, (Stage?.ActualHeight ?? 0) - 92));

        var center = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(23),
            Background = (Brush)Application.Current.Resources["AccentBrush"],
            Child = MakeIcon("IconPen", Brushes.White, 19)
        };
        System.Windows.Controls.Canvas.SetLeft(center, cx - 23);
        System.Windows.Controls.Canvas.SetTop(center, cy - 23);
        RadialCanvas.Children.Add(center);

        var items = new (string Icon, string Tip, Action Action)[]
        {
            ("IconPen", "Pen", () => SelectTool(ToolKind.Pen)),
            ("IconHighlighter", "Highlighter", () => SelectTool(ToolKind.Highlighter)),
            ("IconEraser", "Eraser", () => SelectTool(ToolKind.Eraser)),
            ("IconPointer", "Pointer (swipe slides)", () => SelectTool(ToolKind.Pointer)),
            ("IconLasso", "Select (lasso / rectangle)", () =>
                SelectTool(_selectionLasso ? ToolKind.Lasso : ToolKind.Select)),
            ("IconShapes", "Shapes", () => { SelectTool(ToolKind.Shapes); if (ShapesPop != null) ShapesPop.Visibility = Visibility.Visible; }),
            ("IconUndo", "Undo", () => Undo_Click(this, new RoutedEventArgs())),
            ("IconNext", "Next page", () => GoToPage(_page + 1, 1)),
            ("IconClock", "Clock on/off", () => ToggleClock()),
            ("IconScreen", "Screen annotate bubble", () => EnterScreenAnnotateMode()),
        };

        for (int i = 0; i < items.Length; i++)
        {
            double angle = i / (double)items.Length * Math.PI * 2 - Math.PI / 2;
            var (icon, tip, action) = items[i];
            var button = new Button
            {
                Style = (Style)Resources["RadialButton"],
                Content = MakeIcon(icon, null, 19),
                ToolTip = tip
            };
            button.Click += (_, _) => { ClosePopovers(); action(); };
            System.Windows.Controls.Canvas.SetLeft(button, cx + Math.Cos(angle) * 64 - 24);
            System.Windows.Controls.Canvas.SetTop(button, cy + Math.Sin(angle) * 64 - 24);
            RadialCanvas.Children.Add(button);
        }
    }

    private Path MakeIcon(string resourceKey, Brush? stroke, double size)
    {
        var path = new Path
        {
            Data = (Geometry)Application.Current.Resources[resourceKey],
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.9,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (stroke != null)
        {
            path.Stroke = stroke;
        }
        else
        {
            // Follow the host button's foreground (hover turns it white).
            path.SetBinding(Shape.StrokeProperty,
                new System.Windows.Data.Binding("Foreground")
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(
                        System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
                });
        }
        return path;
    }

    // ----- Toolbar grip: tap collapses; toolbar itself never moves -----

    /// <summary>The full toolbar is fixed bottom-centre always
    /// (teacher's instruction). The six-dot grip only collapses it
    /// into the draggable round bubble on tap — dragging the grip no
    /// longer repositions the toolbar up/down or sideways.</summary>
    private void Grip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _toolbarDragging = true;
        _toolbarDragMoved = false;
        _toolbarDragStart = e.GetPosition(Stage);
        Grip.CaptureMouse();
        e.Handled = true;
    }

    private void Grip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_toolbarDragging) return;
        var pos = e.GetPosition(Stage);
        if (!Models.ChromeLogic.IsTap(pos.X - _toolbarDragStart.X,
                                      pos.Y - _toolbarDragStart.Y))
            _toolbarDragMoved = true; // a drag: ignore, toolbar stays put
    }

    private void Grip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasTap = _toolbarDragging && !_toolbarDragMoved;
        _toolbarDragging = false;
        Grip.ReleaseMouseCapture();
        AnchorToolbar();
        if (wasTap) CollapseToolbar();
    }
}
