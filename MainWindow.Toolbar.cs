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
    private double _textSize = TextAnnotationModule.DefaultSize;
    private ToolKind _tool = ToolKind.Pen;
    private bool _toolUiSynced; // first SelectTool always syncs
    // Flip toolbar (teacher request): physical reorder of the
    // canonical children, persisted. Canonical lists are captured
    // once at build, before the first flip is applied.
    private bool _toolbarFlipped;
    private bool _thumbEraser;
    private bool _palmErase = true;
    private bool _diagnosticsOn = true;
    private bool _prefetchEnabled = true;
    private bool _inkPolish = true;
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

    private readonly List<(Button Button, Shape Dot, Shape Ring, int Slot)> _frontDots = new();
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
    private string? _hlSubtypeSig;
    private string? _eraserSubtypeSig;
    private string? _selectSubtypeSig;

    /// <summary>Where the next eyedropper tap lands: the active ink
    /// slot, or the page/background colour.</summary>
    private enum EyedropperTarget { InkSlot, PageColour }
    private EyedropperTarget _eyedropperTarget = EyedropperTarget.InkSlot;

    /// <summary>Tool to return to only when a sticky compass/divider
    /// is explicitly unselected/cancelled — never after a use.</summary>
    private ToolKind _toolBeforeGeometry = ToolKind.Pen;

    private bool _toolbarDragging;
    private bool _toolbarDragMoved;
    private Point _toolbarDragStart;

    // Settings writes are debounced: slider/wheel drags update ink
    // instantly in memory, disk is written once the hand pauses.
    private DispatcherTimer? _inkSaveTimer;
    private bool _syncingThickness;
    // Thickness/colour slider drags preview LIVE per sample:
    // selected shape/pen/highlighter and the live shape drag
    // restyle on every move. Only the undo entry, supersample
    // polish and settings save wait for drag completion / a
    // short pause, once with the exact final value.
    private DispatcherTimer? _thicknessCommitTimer;
    private bool _pendingPenCommit;
    private bool _pendingHlCommit;
    private bool _pendingShapeCommit;
    private bool _pendingColourCommit;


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
            captured.LostTouchCapture += (_, e) => TouchEnd(e);
            captured.LostMouseCapture += (_, _) =>
            {
                if (_sliderDragging != captured
                    || _sliderTouchId != -2) return;
                _sliderDragging = null;
                _sliderTouchId = -1;
                Services.DiagnosticsLog.SliderCommit();
                CommitPageSliderDrag(captured);
            };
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
        _textSize = settings.TextSize;
        _toolbarFlipped = settings.ToolbarFlipped;
        _thumbEraser = settings.ThumbEraserEnabled;
        _palmErase = settings.PalmEraseEnabled;
        _diagnosticsOn = settings.DiagnosticsEnabled;
        _prefetchEnabled = settings.PrefetchEnabled;
        _inkPolish = settings.InkPolishEnabled;
        _themeMode = ThemeModule.Parse(settings.ThemeMode);
        ApplyTheme();
        Services.DiagnosticsLog.Enabled = _diagnosticsOn;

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
        // active, shape presets 1/2/3 while Shapes is active).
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
            Content = MakeIcon(ToolbarIconModule.ShapeIcon(_shape, true), null, 26),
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
            (ShapeKind.Axes, "IconShapeAxes", "X-Y Axis", "drag the box; ticks, origin, X/Y labels"),
            (ShapeKind.Table, "IconShapeTable", "Table", "drag the area, then rows and columns"),
        };
        foreach (var (kind, icon, name, hint) in shapeIcons)
        {
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["LabelButton"],
                Content = MakeIcon(ToolbarIconModule.ShapeIcon(kind, false), null, 26),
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
                // ShapesPanelModule: Table closes Shapes at once
                // (area-first drag next, no second tap to cut the
                // panel); other shapes keep it for colour/thickness.
                // Explicit close: re-selecting the active Shapes
                // tool is a fast-path no-op and would not close it.
                var pick = ShapesPanelModule.Pick(captured);
                SelectTool(ToolKind.Shapes,
                           keepPopover: pick.KeepPopover);
                if (pick.ClosePanel)
                {
                    ClosePopovers();
                    Services.DiagnosticsLog.Artefact(
                        ToolArtefact.ShapesPanelClosedForTable,
                        "table picked, Shapes panel closed at once");
                }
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
        InitTableCreateDefaults();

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
            Canvas.PalmEraseEnabled = _palmErase;
            Canvas.InkPolishEnabled = _inkPolish;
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
            // Sticky compass: a finished use changes NO tool. Compass
            // stays selected/re-armed and the arc stays selected for
            // colour/thickness edits. In particular, never auto-switch
            // to Intelligent Shapes after release (board rule).
            Canvas.CompassUseEnded += _ =>
            {
                SyncGeometryButtons();
                UpdateSelectionBar();
            };
            // Explicit Esc/right-click cancel is the only compass
            // event that returns to the tool from before geometry.
            Canvas.CompassCancelled += () =>
            {
                _compassSelectionActive = false;
                SelectTool(_toolBeforeGeometry, keepPopover: true);
                SyncGeometryButtons();
                UpdateSelectionBar();
            };
            Canvas.StickyGeometryDismissed += () =>
            {
                SelectTool(_toolBeforeGeometry, keepPopover: true);
                SyncGeometryButtons();
                UpdateSelectionBar();
            };
            Canvas.SelectionChanged += UpdateSelectionBar;
        }
        SyncGeometryButtons();
        SyncShapeFillUi();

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
        SyncBubbleSideToFlip(); // bubble side follows flip
        Services.DiagnosticsLog.Artefact(
            Models.ToolArtefact.ToolbarFlipped,
            $"flipped={_toolbarFlipped} bubbleSide={(_toolbarFlipped ? "right" : "left")}");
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
                     (ShapesBtn, Tool_Click), (TextBtn, Tool_Click),
                     (GeometryBtn, Geometry_Click),
                     (SelectBtn, SelectTool_Click),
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

    /// <summary>Thumb eraser toggle: Settings only, never in
    /// the Eraser options panel (EraserPanelModule: exactly
    /// four modes there).</summary>
    private void ToggleThumbEraser()
    {
        _thumbEraser = !_thumbEraser;
        if (Canvas != null) Canvas.ThumbEraserEnabled = _thumbEraser;
        Services.DiagnosticsLog.Log(
            "settings", $"thumbEraser={_thumbEraser}");
        ScheduleInkSave();
    }

    // ----- Settings panel (teacher/PC toggles, all persisted) -----

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        SyncSettingsTexts();
        if (SetDiagnosticsPath != null)
            SetDiagnosticsPath.Text =
                Services.DiagnosticsLog.SummaryPath;
        ApplySettingsFilter();
        if (SettingsOverlay != null)
            SettingsOverlay.Visibility = Visibility.Visible;
        Services.DiagnosticsLog.Log("settings",
            $"opened category={_settingsCategory}");
    }

    private void SettingsClose_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsOverlay != null)
            SettingsOverlay.Visibility = Visibility.Collapsed;
    }

    private void SyncSettingsTexts()
    {
        void Set(System.Windows.Controls.TextBlock? t, string name, bool on)
        { if (t != null) t.Text = name + ": " + (on ? "On" : "Off"); }
        Set(SetThumbText, "Thumb eraser", _thumbEraser);
        Set(SetPalmText, "Palm erase (two fingers)", _palmErase);
        Set(SetClockText, "Clock", _clockEnabled);
        Set(SetIntelligentText, "Intelligent shapes", _intelligentShapes);
        Set(SetFlipText, "Toolbar flipped", _toolbarFlipped);
        Set(SetPrefetchText, "Next-page prefetch", _prefetchEnabled);
        Set(SetPolishText, "Ink polish (idle)", _inkPolish);
        Set(SetDiagnosticsText, "Diagnostics log", _diagnosticsOn);
        SetToolButtonActive(ThemeLightBtn, _themeMode == ThemeMode.Light);
        SetToolButtonActive(ThemeDarkBtn, _themeMode == ThemeMode.Dark);
        SetToolButtonActive(ThemeSystemBtn, _themeMode == ThemeMode.System);
    }

    private void SettingThumb_Click(object sender, RoutedEventArgs e)
    { ToggleThumbEraser(); SyncSettingsTexts(); }

    private void SettingPalm_Click(object sender, RoutedEventArgs e)
    {
        _palmErase = !_palmErase;
        if (Canvas != null) Canvas.PalmEraseEnabled = _palmErase;
        Services.DiagnosticsLog.Log("settings", $"palmErase={_palmErase}");
        SyncSettingsTexts(); ScheduleInkSave();
    }

    private void SettingClock_Click(object sender, RoutedEventArgs e)
    { ToggleClock(); SyncSettingsTexts(); }

    private void SettingIntelligent_Click(object sender, RoutedEventArgs e)
    {
        _intelligentShapes = !_intelligentShapes;
        if (Canvas != null) Canvas.IntelligentShapes = _intelligentShapes;
        UpdateShapeButtons();
        SyncSettingsTexts(); ScheduleInkSave();
    }

    private void SettingFlip_Click(object sender, RoutedEventArgs e)
    { FlipToolbar_Click(sender, e); SyncSettingsTexts(); }

    private void SettingPrefetch_Click(object sender, RoutedEventArgs e)
    {
        _prefetchEnabled = !_prefetchEnabled;
        Services.DiagnosticsLog.Log("settings", $"prefetch={_prefetchEnabled}");
        SyncSettingsTexts(); ScheduleInkSave();
    }

    private void SettingPolish_Click(object sender, RoutedEventArgs e)
    {
        _inkPolish = !_inkPolish;
        if (Canvas != null) Canvas.InkPolishEnabled = _inkPolish;
        Services.DiagnosticsLog.Log("settings", $"inkPolish={_inkPolish}");
        SyncSettingsTexts(); ScheduleInkSave();
    }

    private void SettingDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        _diagnosticsOn = !_diagnosticsOn;
        Services.DiagnosticsLog.Log("settings", $"diagnostics={_diagnosticsOn}");
        Services.DiagnosticsLog.Enabled = _diagnosticsOn;
        SyncSettingsTexts(); ScheduleInkSave();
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
        ShapeThicknessPresets123 = true,
        HighlighterThickness = _highlighterThickness,
        IntelligentIdentification = _intelligentShapes,
        ShapeThickness = _shapeThickness,
        EraserMode = _eraserMode,
        Stamp = _stamp,
        StampSize = _stampSize,
        SelectionLasso = _selectionLasso,
        TextSize = _textSize,
        ToolbarFlipped = _toolbarFlipped,
        ThumbEraserEnabled = _thumbEraser,
        PalmEraseEnabled = _palmErase,
        DiagnosticsEnabled = _diagnosticsOn,
        PrefetchEnabled = _prefetchEnabled,
        InkPolishEnabled = _inkPolish,
        ThemeMode = _themeMode.ToString(),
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

    /// <summary>Five separate front-colour options restored:
    /// five individual round dots in a row, each its own tap
    /// target. Same slots/handlers/wheel editing as before.</summary>
    private Button MakeFrontDot(int slot)
    {
        var ring = new Ellipse
        {
            Width = 32, Height = 32,
            Fill = Brushes.Transparent,
            Stroke = Brushes.Transparent,
            StrokeThickness = 2.4,
            IsHitTestVisible = false
        };
        var dot = new Ellipse
        {
            Width = 25, Height = 25,
            Fill = BrushOf(_palette[slot]),
            Stroke = BrushOf("#FFCFD4DC"),
            StrokeThickness = 1,
            IsHitTestVisible = false
        };
        var face = new Grid { Width = 34, Height = 34 };
        face.Children.Add(ring);
        face.Children.Add(dot);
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
            Name = $"ColourBtn{slot}", Tag = "Colour",
            Content = face,
            Cursor = Cursors.Hand,
            ToolTip = "Front colour — tap to use; edit it in the pen popover"
        };
        int captured = slot;
        button.Click += (_, _) => SelectSlot(captured);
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
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xCF, 0xD4, 0xDC)),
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
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xCF, 0xD4, 0xDC)),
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
        // Fill target: front colour sets fill, slot/stroke untouched.
        if (TryApplyShapeFillColour(_palette[slot])) return;
        if ((_tool is ToolKind.Pointer or ToolKind.Eraser or ToolKind.Laser)
                && Canvas?.HasSelection != true)
            SelectTool(ToolKind.Pen);
        SelectedSlot = slot;
        _editingSlot = null;
        ActiveCustom = false;
        ApplyInkColor(_palette[slot], pushRecent: false, editSlot: false);
        ScheduleInkSave();
    }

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
            // Selected separate colour: accent ring on its dot.
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            button.BorderThickness = new Thickness(0);
            SetDockBaseScale(button, 1.0);
            ring.Stroke = active
                ? ThemeBrush("AccentBrush")
                : Brushes.Transparent;
        }
        foreach (var (_, swatch, slot) in _slotButtons)
        {
            swatch.Background = BrushOf(_palette[slot]);
            bool editing = slot == _editingSlot;
            bool active = slot == SelectedSlot && !ActiveCustom;
            swatch.BorderBrush = editing
                ? BrushOf("#FFF59E0B")
                : active ? BrushOf("#FF1A56DB")
                : BrushOf("#FFCFD4DC");
            swatch.BorderThickness = new Thickness(editing || active ? 2.5 : 1);
        }
        foreach (var (_, swatch) in _customButtons)
        {
            swatch.Background = BrushOf(_tool == ToolKind.Highlighter
                ? _customHighlighterColor : _customColor);
            swatch.BorderBrush = ActiveCustom
                ? BrushOf("#FF1A56DB")
                : BrushOf("#FFCFD4DC");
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
            // Sampled slide colour applies at once and the picker
            // stays closed (no Done, no reopen hang).
            ApplyPageColour(hex);
            SyncPageColourUi(hex);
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
            Width = dot, Height = dot, Fill = BrushOf("#FF4F5663"),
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
            // via SetShapeThickness), never pen thickness. Pen and
            // shape circles are the same settled 1/2/3 scale.
            double before = _tool switch
            {
                ToolKind.Highlighter => _highlighterThickness,
                ToolKind.Shapes => _shapeThickness,
                _ => _thickness,
            };
            double value = _tool switch
            {
                ToolKind.Highlighter =>
                    InkPalette.HighlighterThicknessPresets[index],
                ToolKind.Shapes =>
                    InkPalette.ShapeThicknessPresets[index],
                _ => InkPalette.PenThicknessPresets[index],
            };
            if (Math.Abs(before - value) > 0.001)
                Services.DiagnosticsLog.Artefact(
                    Models.ToolArtefact.ThicknessPresetApplied,
                    $"tool={_tool} index={index} pt={value:0.#}");
            if (_tool == ToolKind.Highlighter)
                SetHighlighterThickness(value);
            else if (_tool == ToolKind.Shapes)
                SetShapeThickness(value);
            else
                SetPenThickness(value);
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
        if (Canvas != null)
        {
            Canvas.CurrentThickness = _thickness;
            // Selected art thickens under the finger, every move.
            Canvas.PreviewSelectionStyle(
                Canvas.PenModule.PenThicknessGesture, null, _thickness);
        }
        UpdateThicknessPreview();
        UpdateThicknessButtons();
        _pendingPenCommit = true;
        if (light) { ScheduleThicknessCommit(); return; }
        FlushThicknessCommit();
        ScheduleInkSave();
    }

    private void SetHighlighterThickness(double thickness,
                                         bool light = false)
    {
        _highlighterThickness = InkPalette.ClampHighlighterThickness(thickness);
        if (Canvas != null)
        {
            Canvas.HighlighterThickness = _highlighterThickness;
            Canvas.PreviewSelectionStyle(
                Canvas.PenModule.HighlighterThicknessGesture,
                null, _highlighterThickness,
                st => st.IsHighlighterInk);
        }
        UpdateThicknessPreview();
        UpdateThicknessButtons();
        _pendingHlCommit = true;
        if (light) { ScheduleThicknessCommit(); return; }
        FlushThicknessCommit();
        ScheduleInkSave();
    }

    private void SetShapeThickness(double thickness,
                                   bool light = false)
    {
        _shapeThickness = InkPalette.ClampShapeThickness(thickness);
        if (Canvas != null)
        {
            Canvas.ShapeThickness = _shapeThickness;
            // Selected shape/geometry art AND the live drag
            // preview thicken in real time, every slider move.
            Canvas.PreviewSelectionStyle(
                Canvas.ShapeModule.ThicknessGesture,
                null, _shapeThickness, st => st.IsShape);
        }
        UpdateThicknessPreview();
        UpdateThicknessButtons();
        _pendingShapeCommit = true;
        if (light) { ScheduleThicknessCommit(); return; }
        FlushThicknessCommit();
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

    /// <summary>Preview is already live on screen; this timer
    /// only commits the gesture (one undo, supersample polish,
    /// settings save) after drag completion / a short pause.</summary>
    private void ScheduleThicknessCommit()
    {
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
        bool any = _pendingPenCommit || _pendingShapeCommit
            || _pendingHlCommit || _pendingColourCommit;
        if (!any || Canvas == null)
        {
            _pendingPenCommit = _pendingHlCommit
                = _pendingShapeCommit = _pendingColourCommit = false;
            return;
        }
        bool changed = false;
        if (_pendingPenCommit &&
            Canvas.CommitSelectionStyle(
                Canvas.PenModule.PenThicknessGesture) is { } penItems)
        { PushUndo(new UndoEntry(new(), new(), penItems)); changed = true; }
        if (_pendingHlCommit &&
            Canvas.CommitSelectionStyle(
                Canvas.PenModule.HighlighterThicknessGesture) is { } hlItems)
        { PushUndo(new UndoEntry(new(), new(), hlItems)); changed = true; }
        if (_pendingShapeCommit &&
            Canvas.CommitSelectionStyle(
                Canvas.ShapeModule.ThicknessGesture) is { } shapeItems)
        { PushUndo(new UndoEntry(new(), new(), shapeItems)); changed = true; }
        if (_pendingColourCommit &&
            Canvas.CommitSelectionStyle(
                Canvas.PenModule.ColourGesture) is { } colourItems)
        { PushUndo(new UndoEntry(new(), new(), colourItems)); changed = true; }
        _pendingPenCommit = _pendingHlCommit
            = _pendingShapeCommit = _pendingColourCommit = false;
        if (changed) ScheduleAutosave();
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
        // highlighter, or shape (Shapes presets 1/2/3, same scale).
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
                ? BrushOf("#FF1A56DB")
                : BrushOf("#FF4F5663"); // cached
            dot.Stroke = Brushes.Transparent;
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
            Text = name, FontSize = 10.5, Foreground = (Brush)Application.Current.Resources["TextBrush"],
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
        if (stroke != null) { polygon.Stroke = stroke; polygon.StrokeThickness = 1.7; }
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
    private System.Windows.Controls.Canvas MakePenVisual(PenType type, bool trackAccent = true)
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
                if (trackAccent) _penAccentShapes.Add(pencilBand);
                Place(canvas, pencilBand, 15, 22);
                Place(canvas, Rect(3, 52, new SolidColorBrush(
                    Color.FromArgb(70, 255, 255, 255))), 18, 28);
                break;
            case PenType.Brush:
                var bristles = Poly("23,2 16,26 30,26", accent);
                if (trackAccent) _penAccentShapes.Add(bristles);
                Place(canvas, bristles, 0, 0);
                Place(canvas, Rect(15, 13, silver, 2), 15.5, 26);
                Place(canvas, Rect(15, 2, new SolidColorBrush(
                    Color.FromRgb(100, 116, 139))), 15.5, 31);
                Place(canvas, Rect(11, 41, new SolidColorBrush(
                    Color.FromRgb(120, 72, 20)), 3), 17.5, 39);
                break;
            case PenType.Marker:
                var chisel = Poly("16,12 30,4 30,18 16,18", accent);
                if (trackAccent) _penAccentShapes.Add(chisel);
                Place(canvas, chisel, 0, 0);
                Place(canvas, Rect(20, 62, new SolidColorBrush(
                    Color.FromRgb(226, 232, 240)), 3), 13, 18);
                var markerBand = Rect(20, 10, accent);
                if (trackAccent) _penAccentShapes.Add(markerBand);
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
                if (trackAccent) _penAccentShapes.Add(fountainBand);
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
            Text = "Stamp", FontSize = 10.5, Foreground = (Brush)Application.Current.Resources["TextBrush"],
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
                Services.DiagnosticsLog.Log("stamp", $"kind={captured}"); if (Canvas != null) Canvas.CurrentStamp = captured;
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

    /// <summary>Exact tray highlighter visual; toolbar reuses this
    /// same factory verbatim (no similar redraw).</summary>
    internal System.Windows.Controls.Canvas MakeHighlighterVisual(
        bool trackAccent = true)
    {
        var canvas = new System.Windows.Controls.Canvas { Width = 46, Height = 80 };
        var chisel = Poly("13,14 33,5 33,20 13,20", BrushOf(_highlighterColor, 170));
        Place(canvas, chisel, 0, 0);
        Place(canvas, Rect(24, 60, new SolidColorBrush(
            Color.FromRgb(226, 232, 240)), 4), 11, 20);
        var band = Rect(24, 12, BrushOf(_highlighterColor));
        if (trackAccent) _hlAccentShapes.Add(band);
        Place(canvas, band, 11, 34);
        return canvas;
    }

    private Button MakeHighlighterTrayButton()
    {
        var canvas = MakeHighlighterVisual();
        var content = new StackPanel();
        canvas.HorizontalAlignment = HorizontalAlignment.Center;
        content.Children.Add(canvas);
        content.Children.Add(new TextBlock
        {
            Text = "Highlighter", FontSize = 10.5, Foreground = (Brush)Application.Current.Resources["TextBrush"],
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
        var icon = MakeIcon(ToolbarIconModule.HighlighterSlotIcon(ToolKind.Laser), null, 44);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.Margin = new Thickness(0, 18, 0, 18);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock
        {
            Text = "Laser", FontSize = 10.5, Foreground = (Brush)Application.Current.Resources["TextBrush"],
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


    // ----- Flat minimal toolbar icons (Gemini trial) -----
    // Same silhouettes/subtype identity as before, one flat
    // colour each: no gradient, gloss or shadow (Tier0 safe).
    // Brushes cached/frozen: built once, zero per-switch cost.
    private static readonly Dictionary<string, Brush> _glossCache = new();
    private static Brush Gloss(string key, Color top, Color bottom)
    {
        if (_glossCache.TryGetValue(key, out var b)) return b;
        var flat = new SolidColorBrush(Mix(bottom, Colors.Black, 0.10));
        flat.Freeze();
        return _glossCache[key] = flat;
    }
    private static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t),
        (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    private static Brush FrozenBrush(Brush brush)
    { if (brush.CanFreeze) brush.Freeze(); return brush; }
    private static Brush Solid(string hex) =>
        _glossCache.TryGetValue(hex, out var b) ? b
        : _glossCache[hex] = FrozenBrush(new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(hex)));

    private static System.Windows.Controls.Canvas IconCanvas() =>
        new() { Width = 26, Height = 26 };

    private static void GlossStripe(System.Windows.Controls.Canvas c,
                                    double x, double y, double w)
    {
        // Gemini flat: no gloss stripe.
    }

    /// <summary>The Screen button icon, shared verbatim by the main
    /// toolbar and the screen-annotate overlay toolbar: clicking
    /// Screen must show the SAME icon in the SAME place, never a
    /// different glyph/label the teacher has to hunt for.</summary>
    internal static System.Windows.Controls.Canvas MakeScreenIcon()
    {
        var c = IconCanvas();
        c.IsHitTestVisible = false; // button owns the press
        Place(c, Rect(22, 15, Solid("#1A56DB"), 3), 2, 3);
        Place(c, Rect(18, 11, Solid("#FFFFFF"), 2), 4, 5);
        Place(c, Poly("7,13 12,7 15,11 18,8 18,14 7,14", Solid("#2F6FED")), 0, 0);
        Place(c, Rect(8, 3, Solid("#111318"), 1), 9, 19);
        return c;
    }


    /// <summary>Glossy 3D tool icon shared verbatim by the main
    /// toolbar and the screen-annotate toolbar (teacher 2026-12-24:
    /// Screen buttons looked ancient beside the main toolbar).
    /// One factory, same shapes/colours/size, so the two bars can
    /// never drift apart again.</summary>
    internal static System.Windows.Controls.Canvas MakeGlossyToolIcon(string tool)
    {
        var c = IconCanvas();
        switch (tool)
        {
            case "Pointer":
                Place(c, Poly("6,2 20,13 13,14.5 16,22 12.5,23.5 9.5,16 5,20",
                    Gloss("ptr", Color.FromRgb(224,242,254), Color.FromRgb(56,189,248)),
                    Solid("#075985")), 0, 0);
                GlossStripe(c, 7, 4, 7);
                break;
            case "Pen":
                Place(c, Poly("17,2 23,8 11,20 5,21 6,15",
                    Gloss("pen", Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Poly("6,15 11,20 5,21", Solid("#F59E0B")), 0, 0);
                Place(c, Poly("17,2 20,5 14,11 11,8", Solid("#EDE9FE")), 0, 0);
                break;
            case "Highlighter":
                Place(c, Poly("14,2 23,11 13,21 4,21 4,12",
                    Gloss("hl", Color.FromRgb(254,240,138), Color.FromRgb(234,179,8)),
                    Solid("#854D0E")), 0, 0);
                Place(c, Poly("14,2 17,5 8,14 4,12", Solid("#FFF7CC")), 0, 0);
                Place(c, Rect(10, 4, Solid("#F97316"), 1), 5, 17);
                break;
            case "Eraser":
                Place(c, Poly("15,3 23,11 14,20 6,20 3,17 3,14",
                    Gloss("era", Color.FromRgb(251,207,232), Color.FromRgb(236,72,153)),
                    Solid("#831843")), 0, 0);
                Place(c, Poly("15,3 18,6 9,15 6,12", Solid("#FFFFFF")), 0, 0);
                Place(c, Rect(19, 3, Solid("#38BDF8"), 1.5), 3, 20);
                break;
            case "Laser":
                Place(c, Poly("4,22 15,11 18,14 7,23",
                    Gloss("las", Color.FromRgb(254,202,202), Color.FromRgb(220,38,38)),
                    Solid("#7F1D1D")), 0, 0);
                var dot = new Ellipse { Width = 9, Height = 9,
                    Fill = Gloss("lasdot", Color.FromRgb(254,226,226), Color.FromRgb(239,68,68)),
                    Stroke = Solid("#991B1B"), StrokeThickness = 1 };
                Place(c, dot, 15, 2);
                GlossStripe(c, 17, 3, 5);
                break;

            case "Pencil":
                Place(c, Poly("17,2 23,8 10,21 4,22 5,16",
                    Gloss("pencil", Color.FromRgb(253,224,71), Color.FromRgb(217,119,6)),
                    Solid("#78350F")), 0, 0);
                Place(c, Poly("5,16 10,21 4,22", Solid("#FDE68A")), 0, 0);
                Place(c, Poly("17,2 23,8 20,11 14,5", Solid("#F472B6")), 0, 0);
                break;
            case "Fountain":
                Place(c, Poly("13,2 20,11 13,24 6,11",
                    Gloss("fount", Color.FromRgb(196,181,253), Color.FromRgb(109,40,217)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Poly("13,24 13,14", Solid("#EDE9FE")), 0, 0);
                var fdot = new Ellipse { Width = 5, Height = 5, Fill = Solid("#F59E0B") };
                Place(c, fdot, 10.5, 11);
                break;
            case "Brush":
                Place(c, Poly("16,2 22,8 15,13 11,9",
                    Gloss("brush", Color.FromRgb(165,243,252), Color.FromRgb(8,145,178)),
                    Solid("#164E63")), 0, 0);
                Place(c, Poly("11,9 15,13 12,20 4,24 5,16 8,12",
                    Gloss("bristle", Color.FromRgb(251,146,60), Color.FromRgb(234,88,12)),
                    Solid("#7C2D12")), 0, 0);
                break;
            case "Marker":
                Place(c, Poly("14,2 22,10 12,20 5,20 5,13",
                    Gloss("marker", Color.FromRgb(134,239,172), Color.FromRgb(22,163,74)),
                    Solid("#14532D")), 0, 0);
                Place(c, Poly("14,2 17,5 8,14 5,13", Solid("#DCFCE7")), 0, 0);
                Place(c, Rect(12, 4, Solid("#166534"), 1), 4, 20);
                break;
            case "Stamp":
                Place(c, Rect(18, 5, Gloss("stampbase", Color.FromRgb(252,211,77),
                    Color.FromRgb(217,119,6)), 2), 4, 19);
                Place(c, Rect(6, 8, Solid("#92400E"), 2), 10, 11);
                var knob = new Ellipse { Width = 12, Height = 12,
                    Fill = Gloss("stampknob", Color.FromRgb(253,224,71), Color.FromRgb(234,88,12)),
                    Stroke = Solid("#7C2D12"), StrokeThickness = 1 };
                Place(c, knob, 7, 1);
                GlossStripe(c, 10, 3, 6);
                break;
            case "EraserPartial":
                Place(c, Poly("15,3 23,11 14,20 6,20 3,17 3,14",
                    Gloss("era", Color.FromRgb(251,207,232), Color.FromRgb(236,72,153)),
                    Solid("#831843")), 0, 0);
                Place(c, Poly("15,3 18,6 9,15 6,12", Solid("#FFFFFF")), 0, 0);
                Place(c, Poly("3,23 9,23 6,19", Solid("#38BDF8")), 0, 0);
                break;
            case "EraserStroke":
                Place(c, Poly("15,3 23,11 14,20 6,20 3,17 3,14",
                    Gloss("erastroke", Color.FromRgb(254,215,170), Color.FromRgb(249,115,22)),
                    Solid("#7C2D12")), 0, 0);
                Place(c, Poly("2,23 14,23 20,18 23,20 16,25 4,25", Solid("#0EA5E9")), 0, -1);
                break;
            case "EraserClear":
                Place(c, Rect(20, 17, Gloss("eraclear", Color.FromRgb(254,205,211),
                    Color.FromRgb(225,29,72)), 3), 3, 4);
                Place(c, Poly("8,9 12,13 8,17 10,19 13,15 16,19 18,17 14,13 18,9 16,7 13,11 10,7",
                    Solid("#FFFFFF")), 0, 0);
                break;
            case "EraserClearWhole":
                Place(c, Rect(18, 15, Solid("#9F1239"), 3), 6, 2);
                Place(c, Rect(20, 17, Gloss("erawhole", Color.FromRgb(254,205,211),
                    Color.FromRgb(190,18,60)), 3), 3, 6);
                Place(c, Poly("8,11 12,15 8,19 10,21 13,17 16,21 18,19 14,15 18,11 16,9 13,13 10,9",
                    Solid("#FFFFFF")), 0, 0);
                break;
            case "Lasso":
                var loop = new Ellipse { Width = 19, Height = 16,
                    Fill = Gloss("lassofill", Color.FromRgb(255,237,213), Color.FromRgb(253,186,116)), Stroke = Solid("#EA580C"),
                    StrokeThickness = 2.6, StrokeDashArray = new DoubleCollection { 2, 1.2 } };
                Place(c, loop, 3, 2);
                Place(c, Poly("7,17 4,24 11,24 10,18", Solid("#EA580C"), Solid("#7C2D12")), 0, 0);
                break;
            case "RectSelect":
                Place(c, Rect(20, 18, Gloss("rectfill", Color.FromRgb(255,237,213), Color.FromRgb(253,186,116)), 2), 3, 4);
                var box = new System.Windows.Shapes.Rectangle { Width = 20, Height = 18,
                    Fill = Brushes.Transparent, Stroke = Solid("#F97316"),
                    StrokeThickness = 2.6, StrokeDashArray = new DoubleCollection { 2.5, 1.5 } };
                Place(c, box, 3, 4);
                Place(c, Poly("13,10 19,16 15.5,16.5 17,20 14.5,21 13,17.5 11,19",
                    Solid("#FFFFFF"), Solid("#9A3412")), 0, 0);
                break;
            case "Undo":
                Place(c, Poly("10,4 4,10 10,16 10,12 17,12 20,15 20,8 14,5 10,5",
                    Gloss("undo", Color.FromRgb(191,219,254), Color.FromRgb(37,99,235)),
                    Solid("#1E3A8A")), 0, 2);
                break;
            case "Export":
                Place(c, Rect(22, 16, Gloss("exp", Color.FromRgb(165,243,252), Color.FromRgb(8,145,178)), 3), 2, 6);
                var lens = new Ellipse { Width = 10, Height = 10,
                    Fill = Solid("#164E63"), Stroke = Solid("#ECFEFF"), StrokeThickness = 1.6 };
                Place(c, lens, 8, 9);
                Place(c, Rect(8, 4, Solid("#155E75"), 1), 9, 3);
                GlossStripe(c, 4, 7, 8);
                break;
            case "Bubble":
                var bubble = new Ellipse { Width = 20, Height = 20,
                    Fill = Solid("#E8F0FE"),
                    Stroke = Solid("#CFD4DC"), StrokeThickness = 1 };
                Place(c, bubble, 3, 2);
                Place(c, Poly("16,7 19,10 11,18 8,19 9,16",
                    Solid("#1A56DB")), 0, 0);
                break;
            case "Copy":
                Place(c, Rect(15, 15, Gloss("copyback", Color.FromRgb(191,219,254),
                    Color.FromRgb(96,165,250)), 3), 3, 3);
                Place(c, Rect(15, 15, Gloss("copyfront", Color.FromRgb(219,234,254),
                    Color.FromRgb(37,99,235)), 3), 8, 8);
                GlossStripe(c, 11, 10, 8);
                break;
            case "Paste":
                Place(c, Rect(17, 20, Gloss("pasteboard", Color.FromRgb(199,210,254),
                    Color.FromRgb(79,70,229)), 3), 4, 4);
                Place(c, Rect(12, 14, Solid("#EEF2FF"), 2), 6.5, 8);
                Place(c, Rect(9, 5, Gloss("pasteclip", Color.FromRgb(253,224,71),
                    Color.FromRgb(217,119,6)), 2), 8, 2);
                Place(c, Rect(8, 2, Solid("#818CF8"), 1), 8.5, 12);
                Place(c, Rect(8, 2, Solid("#A5B4FC"), 1), 8.5, 16);
                break;
            case "FlipLeft":
                // Dark destination triangle LEFT pointing left.
                Place(c, Poly("11,4 3,13 11,22", Gloss("flipdark",
                    Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Poly("15,4 23,13 15,22", Gloss("fliplight",
                    Color.FromRgb(237,233,254), Color.FromRgb(196,181,253)),
                    Solid("#6D28D9")), 0, 0);
                Place(c, Rect(2, 20, Solid("#4C1D95"), 1), 12, 3);
                GlossStripe(c, 5, 6, 5);
                break;
            case "FlipRight":
                Place(c, Poly("11,4 3,13 11,22", Gloss("fliplight",
                    Color.FromRgb(237,233,254), Color.FromRgb(196,181,253)),
                    Solid("#6D28D9")), 0, 0);
                Place(c, Poly("15,4 23,13 15,22", Gloss("flipdark",
                    Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Rect(2, 20, Solid("#4C1D95"), 1), 12, 3);
                GlossStripe(c, 16, 6, 5);
                break;
            case "FlipUp":
                Place(c, Poly("4,11 13,3 22,11", Gloss("flipdark",
                    Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Poly("4,15 13,23 22,15", Gloss("fliplight",
                    Color.FromRgb(237,233,254), Color.FromRgb(196,181,253)),
                    Solid("#6D28D9")), 0, 0);
                Place(c, Rect(20, 2, Solid("#4C1D95"), 1), 3, 12);
                GlossStripe(c, 6, 5, 5);
                break;
            case "FlipDown":
                Place(c, Poly("4,11 13,3 22,11", Gloss("fliplight",
                    Color.FromRgb(237,233,254), Color.FromRgb(196,181,253)),
                    Solid("#6D28D9")), 0, 0);
                Place(c, Poly("4,15 13,23 22,15", Gloss("flipdark",
                    Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Rect(20, 2, Solid("#4C1D95"), 1), 3, 12);
                GlossStripe(c, 6, 16, 5);
                break;
            case "Delete":
                Place(c, Rect(15, 15, Gloss("trash", Color.FromRgb(254,202,202),
                    Color.FromRgb(220,38,38)), 3), 5.5, 9);
                Place(c, Rect(19, 3.5, Gloss("trashlid", Color.FromRgb(248,113,113),
                    Color.FromRgb(185,28,28)), 1.5), 3.5, 6);
                Place(c, Rect(8, 3, Solid("#991B1B"), 1.5), 9, 3);
                Place(c, Rect(2, 9, Solid("#FFF1F2"), 1), 9.5, 12);
                Place(c, Rect(2, 9, Solid("#FFF1F2"), 1), 14.5, 12);
                GlossStripe(c, 8, 10, 7);
                break;
            case "Plus":
                // Filled glossy green plus, same 3D family/shadow
                // as selection-bar icons (table corner +/-).
                Place(c, Poly("10,3 16,3 16,10 23,10 23,16 16,16 16,23 10,23 10,16 3,16 3,10 10,10",
                    Gloss("plus", Color.FromRgb(187,247,208), Color.FromRgb(22,163,74)),
                    Solid("#14532D")), 0, 0);
                GlossStripe(c, 11, 4, 4);
                break;
            case "Minus":
                Place(c, Rect(20, 7, Gloss("minus", Color.FromRgb(254,202,202),
                    Color.FromRgb(220,38,38)), 3), 3, 9.5);
                var minusEdge = new System.Windows.Shapes.Rectangle
                { Width = 20, Height = 7, RadiusX = 3, RadiusY = 3,
                  Fill = Brushes.Transparent, Stroke = Solid("#7F1D1D"),
                  StrokeThickness = 1 };
                Place(c, minusEdge, 3, 9.5);
                GlossStripe(c, 6, 10.5, 9);
                break;
            case "Close":
                Place(c, Poly("6,4 13,11 20,4 22,6 15,13 22,20 20,22 13,15 6,22 4,20 11,13 4,6",
                    Gloss("cls", Color.FromRgb(254,202,202), Color.FromRgb(220,38,38)),
                    Solid("#7F1D1D")), 0, 0);
                break;
        }
        return c;
    }

    private void InstallGlossyToolIcons()
    {
        // Collapse control = exact Screen bubble icon, icon only.
        if (Grip != null)
        {
            var collapseIcon = MakeGlossyToolIcon("Bubble");
            collapseIcon.HorizontalAlignment = HorizontalAlignment.Center;
            collapseIcon.VerticalAlignment = VerticalAlignment.Center;
            collapseIcon.IsHitTestVisible = false;
            Grip.Child = collapseIcon;
        }
        if (PointerBtn != null) PointerBtn.Content = MakeGlossyToolIcon("Pointer");
        if (ScreenToolbarBtn != null)
            ScreenToolbarBtn.Content = MakeScreenIcon();
        if (UndoBtn != null) UndoBtn.Content = MakeGlossyToolIcon("Undo");
        if (RedoBtn != null)
        {
            var c = IconCanvas();
            Place(c, Poly("16,4 22,10 16,16 16,12 9,12 6,15 6,8 12,5 16,5",
                Gloss("redo", Color.FromRgb(153,246,228), Color.FromRgb(13,148,136)),
                Solid("#134E4A")), 0, 2);
            RedoBtn.Content = c;
        }
        // Selection bar: filled glossy 3D icons, same factory as
        // the main toolbar (teacher 2026-12-24: stroke-only icons
        // had no fill beside the rest).
        if (CopySelectionBtn != null)
            CopySelectionBtn.Content = MakeGlossyToolIcon("Copy");
        if (SelFlipLeftBtn != null)
            SelFlipLeftBtn.Content = MakeGlossyToolIcon("FlipLeft");
        if (SelFlipRightBtn != null)
            SelFlipRightBtn.Content = MakeGlossyToolIcon("FlipRight");
        if (SelFlipUpBtn != null)
            SelFlipUpBtn.Content = MakeGlossyToolIcon("FlipUp");
        if (SelFlipDownBtn != null)
            SelFlipDownBtn.Content = MakeGlossyToolIcon("FlipDown");
        if (DeleteSelectionBtn != null)
            DeleteSelectionBtn.Content = MakeGlossyToolIcon("Delete");
        // Table corner +/-: same filled glossy 3D + shadow icons
        // as the selection bar, small corner, no plate/number.
        if (TableColPlusBtn != null)
            TableColPlusBtn.Content = MakeGlossyToolIcon(
                TableCornerControlsModule.IconKeyFor(+1));
        if (TableRowPlusBtn != null)
            TableRowPlusBtn.Content = MakeGlossyToolIcon(
                TableCornerControlsModule.IconKeyFor(+1));
        if (TableColMinusBtn != null)
            TableColMinusBtn.Content = MakeGlossyToolIcon(
                TableCornerControlsModule.IconKeyFor(-1));
        if (TableRowMinusBtn != null)
            TableRowMinusBtn.Content = MakeGlossyToolIcon(
                TableCornerControlsModule.IconKeyFor(-1));
        // Zoom steppers keep their original flat +/− text signs
        // (user 2026-12-24: glossy zoom icons not needed).
        // Select picker: same filled glossy lasso/rectangle as the
        // toolbar slot, so picker and toolbar never drift.
        ReplacePickerIcon(SelectLassoBtn, MakeGlossyToolIcon("Lasso"));
        ReplacePickerIcon(SelectRectBtn, MakeGlossyToolIcon("RectSelect"));
        UpdateToolbarSubtypeIcons();
    }

    private static void ReplacePickerIcon(Button? button,
                                          FrameworkElement icon)
    {
        if (button?.Content is StackPanel row && row.Children.Count > 0)
        {
            icon.VerticalAlignment = VerticalAlignment.Center;
            icon.IsHitTestVisible = false;
            // A visual can have only one parent: detach the new
            // icon from wherever it lived before reparenting.
            if (icon.Parent is Panel oldPanel)
                oldPanel.Children.Remove(icon);
            else if (icon.Parent is ContentControl oldHost)
                oldHost.Content = null;
            // Disconnect-then-insert, never row.Children[0] = icon:
            // the occupied-index setter throws and crashed startup
            // (2026-12-24 error log, InstallGlossyToolIcons).
            ToolbarIconModule.ReplaceChild(row.Children, 0, icon);
        }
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
            ShapeKind.Axes => "X-Y Axis",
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

    /// <summary>Zoomed head crop of a tall tray visual (teacher
    /// 2026-12-24 07:07): only the head/point part fills the
    /// toolbar icon, never the whole pen squeezed in tiny. The
    /// visual itself is the picker's exact factory output; this
    /// only scales/translates it inside a clipped frame.</summary>
    private static FrameworkElement MakeHeadCropIcon(
        System.Windows.Controls.Canvas visual,
        ToolbarIconModule.IconCrop crop)
    {
        const double frameW = 30, frameH = 34;
        double scale = Math.Min(frameW / crop.Width,
                                frameH / crop.Height);
        visual.RenderTransform = new TransformGroup
        {
            Children =
            {
                new ScaleTransform(scale, scale),
                new TranslateTransform(
                    (frameW - crop.Width * scale) / 2 - crop.X * scale,
                    (frameH - crop.Height * scale) / 2 - crop.Y * scale),
            }
        };
        return new Border
        {
            Width = frameW, Height = frameH, ClipToBounds = true,
            Child = visual,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
    }

    /// <summary>Render a ToolbarIconModule key with the picker's
    /// own factory/asset verbatim; tall pen/highlighter tray
    /// visuals show their zoomed head crop (ToolbarIconModule).</summary>
    internal FrameworkElement MakeExactPickerIcon(string key)
    {
        if (key.StartsWith("PenVisual:", StringComparison.Ordinal))
        {
            var type = Enum.Parse<PenType>(key["PenVisual:".Length..]);
            return MakeHeadCropIcon(
                MakePenVisual(type, trackAccent: false),
                ToolbarIconModule.PenHeadCrop(type));
        }
        if (key == "HighlighterVisual")
            return MakeHeadCropIcon(
                MakeHighlighterVisual(trackAccent: false),
                ToolbarIconModule.HighlighterHeadCrop);
        if (key == "StampIcon") return MakeStampIcon(_stamp, 26);
        if (key == "IconLasso") return MakeGlossyToolIcon("Lasso");
        if (key == "IconSelect") return MakeGlossyToolIcon("RectSelect");
        return MakeIcon(key, null, 26);
    }

    private void UpdateToolbarSubtypeIcons()
    {
        // Full-size subtype icon (teacher 2026-12-24): icon seen =
        // current option, no parent + tiny badge. Mapping lives in
        // ToolbarIconModule; this only installs + logs the artefact.
        string penKey = ToolbarIconModule.PenSlotIcon(_tool, _penType);
        string penSig = penKey + ":" + _stamp + ":" + _color;
        if (penSig != _penSubtypeSig && PenBtn != null)
        {
            _penSubtypeSig = penSig;
PenBtn.Content = MakeExactPickerIcon(penKey);
            PenBtn.ToolTip = _tool == ToolKind.Stamp
                ? PenSubtypeName() + " — in Pen options (P)"
                : "Pen: " + PenSubtypeName() +
                  " (P) — click again for pen options";
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.ToolbarIconSubtype, "pen=" + penSig);
        }
        string hlKey = ToolbarIconModule.HighlighterSlotIcon(_tool);
        string hlSig = hlKey + ":" + _highlighterColor;
        if (hlSig != _hlSubtypeSig && HighlighterBtn != null)
        {
            _hlSubtypeSig = hlSig;
            HighlighterBtn.Content = MakeExactPickerIcon(hlKey);
            HighlighterBtn.ToolTip = _tool == ToolKind.Laser
                ? "Laser pointer (L) — click again for highlighter options"
                : "Highlighter (H) — click again for options incl. laser pointer";
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.ToolbarIconSubtype, "highlighter=" + hlKey);
        }
        string erKey = ToolbarIconModule.EraserIcon(_eraserMode);
        if (erKey != _eraserSubtypeSig && EraserBtn != null)
        {
            _eraserSubtypeSig = erKey;
            EraserBtn.Content = MakeExactPickerIcon(erKey);
            EraserBtn.ToolTip = "Eraser: " + _eraserMode +
                " (E) — click again for eraser options";
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.ToolbarIconSubtype, "eraser=" + erKey);
        }
        string selKey = ToolbarIconModule.SelectIcon(_selectionLasso);
        if (selKey != _selectSubtypeSig && SelectBtn != null)
        {
            _selectSubtypeSig = selKey;
            SelectBtn.Content = MakeExactPickerIcon(selKey);
            SelectBtn.ToolTip = _selectionLasso
                ? "Select: Lasso loop (Q) — click again for Lasso / Rectangle options"
                : "Select: Rectangle box (S) — click again for Lasso / Rectangle options";
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.ToolbarIconSubtype, "select=" + selKey);
        }

        var geo = Canvas?.ActiveGeoTool ?? GeoToolKind.None;
        string shapeKey = ToolbarIconModule.ShapeIcon(
            _shape, _intelligentShapes, geo);
        if (shapeKey != _shapeSubtypeSig && ShapesBtn != null)
        {
            _shapeSubtypeSig = shapeKey;
            ShapesBtn.Content = MakeExactPickerIcon(shapeKey);
            ShapesBtn.ToolTip = "Shapes: " + ShapeSubtypeName() +
                " (T) — click again for shape options";
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.ToolbarIconSubtype, "shape=" + shapeKey);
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

        // Sticky compass/divider lives under Shapes. Tapping Shapes
        // only opens/closes its menu so the teacher can unselect the
        // same instrument or explicitly pick another shape; opening
        // the menu itself must not deselect geometry or enable
        // Intelligent. Picking a shape/intelligent/other tool does.
        if (tool == ToolKind.Shapes && _tool == ToolKind.Shapes
            && Canvas != null
            && GeometryToolPolicy.IsSticky(Canvas.ActiveGeoTool))
        {
            bool wasOpen = ShapesPop?.Visibility == Visibility.Visible;
            ClosePopovers();
            if (!wasOpen && ShapesPop != null)
            {
                SyncThicknessUi();
                UpdateShapeButtons();
                SyncGeometryButtons();
                ShapesPop.Visibility = Visibility.Visible;
            }
            return;
        }

        // Clicking pen/highlighter/eraser/shapes again opens its own
        // options popover (pen and highlighter are separate now) —
        // unless a modal geometry instrument (compass/divider) is
        // out: then this tap is the teacher asking for the pen back,
        // so SelectTool puts the instrument away instead. (Board
        // trap: Pen was already the tool under the compass, every
        // Pen tap only opened the popover, no pen ever wrote.)
        var plan = ToolbarSelectionModule.Decide(
            _tool, tool, Canvas?.ActiveGeoTool ?? GeoToolKind.None,
            _toolUiSynced, keepPopover: false);
        if (plan.OpenPopoverOnly)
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
                    UpdatePenTypeButtons();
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
        // Explicit tool choice vs geometry instrument: modal
        // compass/divider always go away (they own every canvas
        // press, so keeping them silences the pen — v1.0.11 board
        // diagnostics); set square / drafter stay for ink/shape
        // tools so strokes snap along their edges.
        var plan = ToolbarSelectionModule.Decide(
            _tool, tool, Canvas?.ActiveGeoTool ?? GeoToolKind.None,
            _toolUiSynced, keepPopover);
        bool dismissGeo = Canvas != null && plan.DismissGeometry;
        if (plan.IsNoOp &&
            PerfPolicy.ToolSelectIsNoOp(tool == _tool, keepPopover))
            return;
        Services.DiagnosticsLog.Artefact(ToolArtefact.ToolTransition,
            $"{_tool}->{tool} geo={Canvas?.ActiveGeoTool} dismissGeo={dismissGeo} clearSel={plan.ClearSelection}");
        Services.DiagnosticsLog.Log("tool", $"select {tool} geo={Canvas?.ActiveGeoTool}");
        _tool = tool;
        DisarmEyedropper();
        if (dismissGeo && Canvas != null)
        {
            Services.DiagnosticsLog.Artefact(ToolArtefact.GeometryDismissed,
                $"{Canvas.ActiveGeoTool} on explicit {tool} select");
            Services.DiagnosticsLog.Info("Geometry",
                $"dismissed {Canvas.ActiveGeoTool} on explicit {tool} select");
            Canvas.ForceReleaseGeometryCapture(
                GeometryEscapeReason.OtherTool.ToString());
            Canvas.SetGeoTool(GeoToolKind.None);
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.GeometryDeselected,
                $"reason={GeometryEscapeReason.OtherTool} tool={tool}");
        }
        if (Canvas != null)
        {
            Canvas.Tool = tool;
            UpdateCursorVisibility();
            // Select and Lasso share the selection: switching between
            // them keeps the group for move/resize/duplicate/delete.
            if (plan.ClearSelection)
                Canvas.ClearSelection();
        }
        SetToolButtonActive(PointerBtn, tool == ToolKind.Pointer, dockRise: true);
        SetToolButtonActive(PenBtn, tool is ToolKind.Pen or ToolKind.Stamp, dockRise: true);
        SetToolButtonActive(HighlighterBtn, tool is ToolKind.Highlighter or ToolKind.Laser, dockRise: true);
        SetToolButtonActive(EraserBtn, tool == ToolKind.Eraser, dockRise: true);
        // One Select button for Lasso (priority) + Rectangle.
        SetToolButtonActive(SelectBtn,
            tool is ToolKind.Select or ToolKind.Lasso, dockRise: true);
        SetToolButtonActive(ShapesBtn, tool == ToolKind.Shapes, dockRise: true);
        SetToolButtonActive(TextBtn, tool == ToolKind.Text, dockRise: true);
        SyncGeometryDockButton();
        foreach (var b in new Button?[] { PointerBtn, PenBtn, HighlighterBtn,
                     EraserBtn, ShapesBtn, GeometryBtn, TextBtn, SelectBtn,
                     UndoBtn, RedoBtn, FullscreenBtn, ScreenToolbarBtn })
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
        UpdateSelectionBar(); // pen/stamp suppress bar at once
        _toolUiSynced = true;
    }

    // ----- Gemini flat selection -----
    // Selected: pale active pill (#E8F0FE) + accent icon/border.
    // Unselected dock tools: transparent, dark icon. Picker cells
    // (LabelButton): white + hairline. No rainbow, gloss, scale
    // or shadow; unchanged buttons are not touched.
    private static Brush ThemeBrush(string key) =>
        (Brush)Application.Current.Resources[key];

    private static readonly Dictionary<Button, bool> _toolBtnState = new();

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
        ["Laser"] = Color.FromRgb(248, 113, 113),      // red
        ["Undo"] = Color.FromRgb(96, 165, 250),
        ["Clear"] = Color.FromRgb(251, 113, 133),      // rose
        ["Export"] = Color.FromRgb(34, 211, 238),      // cyan
        ["Slide"] = Color.FromRgb(74, 222, 128),       // green
        ["Bubble"] = Color.FromRgb(129, 140, 248),     // indigo
        ["Close"] = Color.FromRgb(248, 113, 113),
        ["Geometry"] = Color.FromRgb(74, 222, 128),
        ["Text"] = Color.FromRgb(96, 165, 250),
        ["Screen"] = Color.FromRgb(74, 222, 128),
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

    internal static void SetToolButtonActive(Button? button, bool active,
        bool dockRise = false)
    {
        if (button == null) return;
        if (_toolBtnState.TryGetValue(button, out var was) && was == active)
            return;
        _toolBtnState[button] = active;
        bool pickerCell = button.Style ==
            Application.Current.Resources["LabelButton"];
        if (pickerCell)
        {
            button.Background = active
                ? ThemeBrush("ActivePillBrush")
                : ThemeBrush("SurfaceMutedBrush");
            button.Foreground = active
                ? ThemeBrush("AccentBrush") : ThemeBrush("TextBrush");
            button.BorderBrush = active
                ? ThemeBrush("AccentBrush")
                : ThemeBrush("IconBorderBrush");
            button.BorderThickness = new Thickness(active ? 2 : 1.2);
        }
        else
        {
            // Pre-interface-update toolbar vibe: colourful 3D hue
            // chip, white icon, thick white ring when selected.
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
        }
        button.FontWeight = active ? FontWeights.Bold
                                   : FontWeights.SemiBold;
        // Dock tools: selected rises slightly inside the shade,
        // near its top border; everything else stays fixed.
        SetDockBaseScale(button, dockRise && active ? 1.01 : 1.0);
    }

    /// <summary>Picker cells (pen tray, stamps, eraser/select/
    /// shape modes): selected = pale pill + accent border + bold
    /// label; unselected = white + hairline.</summary>
    private static readonly Dictionary<Button, bool> _pickerBtnState = new();
    internal static void SetPickerButtonActive(Button? button,
                                               bool active)
    {
        if (button == null) return;
        if (_pickerBtnState.TryGetValue(button, out var was) && was == active)
            return;
        _pickerBtnState[button] = active;
        button.Background = active
            ? ThemeBrush("ActivePillBrush")
            : ThemeBrush("SurfaceMutedBrush");
        button.Foreground = active
            ? ThemeBrush("AccentBrush") : ThemeBrush("TextBrush");
        button.BorderBrush = active
            ? ThemeBrush("AccentBrush")
            : ThemeBrush("IconBorderBrush");
        button.BorderThickness = new Thickness(active ? 2 : 1.2);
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
        UpdateToolbarSubtypeIcons();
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
        if (GeometryPop is { Visibility: Visibility.Visible }) GeometryPop.Visibility = Visibility.Collapsed;
        if (RadialCanvas is { Visibility: Visibility.Visible }) RadialCanvas.Visibility = Visibility.Collapsed;
        if (PageColourPop is { Visibility: Visibility.Visible }) PageColourPop.Visibility = Visibility.Collapsed;
        if (SettingsOverlay is { Visibility: Visibility.Visible }) SettingsOverlay.Visibility = Visibility.Collapsed;
        SyncGeometryDockButton();
    }

    private int _tableRows = 3;
    private int _tableCols = 3;

    /// <summary>Table last-used rows/columns defaults: drag
    /// area, release, table lands immediately (no popup);
    /// +/- lives on the selected table.</summary>
    private void InitTableCreateDefaults()
    {
        _tableRows = Math.Clamp(_tableRows, 1, 50);
        _tableCols = Math.Clamp(_tableCols, 1, 50);
        if (Canvas != null)
        {
            Canvas.TableRows = _tableRows;
            Canvas.TableCols = _tableCols;
        }
    }

    private void UpdateShapeButtons()
    {
        UpdateShapesPasteButton();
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
        if (ShapeHintText != null)
            ShapeHintText.Text = _intelligentShapes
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
                    ApplyInkColor(Wheels[0].CurrentHex, pushRecent: false, editSlot: true, liveGesture: true);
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
    private void ApplyInkColor(string hex, bool pushRecent, bool editSlot,
                               bool liveGesture = false)
    {
        string? parsed = ColorMath.ParseHex(hex);
        if (parsed == null) return;
        // Fill target (Shapes): wheel/hex/recent set fill only.
        if (TryApplyShapeFillColour(parsed)) return;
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
        // Selected shape/art + live drag preview recolour in
        // real time. Brightness drags preview per sample and
        // commit as one undo; a discrete pick commits at once.
        if (Canvas != null)
        {
            Canvas.PreviewSelectionStyle(
                Canvas.PenModule.ColourGesture, parsed, null);
            _pendingColourCommit = true;
            if (liveGesture) ScheduleThicknessCommit();
            else FlushThicknessCommit();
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
                        Stroke = new SolidColorBrush(Color.FromRgb(0xCF, 0xD4, 0xDC)),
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

    /// <summary>Explicitly choosing a different geometry overlay
    /// unselects sticky compass/divider and returns to prior tool.</summary>
    private void DismissStickyGeometryForOtherGeometry()
    {
        if (Canvas == null
            || !GeometryToolPolicy.IsSticky(Canvas.ActiveGeoTool))
            return;
        Canvas.SetGeoTool(GeoToolKind.None);
        SelectTool(_toolBeforeGeometry, keepPopover: true);
        SyncGeometryButtons();
    }

    private void Ruler_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas == null) return;
        DismissStickyGeometryForOtherGeometry();
        Canvas.RulerVisible = !Canvas.RulerVisible;
        SetToolButtonActive(RulerBtn, Canvas.RulerVisible);
        ClosePopovers();
    }

    private void Protractor_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas == null) return;
        DismissStickyGeometryForOtherGeometry();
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

    /// <summary>Separate sticky-geometry logic (compass/divider only):
    /// pick = Shapes underneath + Intelligent OFF + instrument stays
    /// selected through repeated uses. Same button again = explicit
    /// unselect and return to the prior tool. Another shape/tool
    /// selection dismisses it through SelectTool's geometry policy.
    /// No path here auto-enables Intelligent.</summary>
    /// <summary>Window-level escape gate: sticky compass/divider
    /// owns canvas presses only. Any press on toolbar, popover,
    /// tab bar, page controls or other chrome deselects it FIRST
    /// (capture watchdog included), then the press proceeds
    /// unhandled to its real target. Same/other geometry buttons
    /// keep their toggle/switch behaviour.</summary>
    private void WireGeometryEscapePresses()
    {
        AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, e) =>
                EscapeGeometryForChromePress(e.OriginalSource)),
            handledEventsToo: true);
        AddHandler(UIElement.PreviewTouchDownEvent,
            new EventHandler<TouchEventArgs>((_, e) =>
                EscapeGeometryForChromePress(e.OriginalSource)),
            handledEventsToo: true);
        AddHandler(UIElement.PreviewStylusDownEvent,
            new StylusDownEventHandler((_, e) =>
                EscapeGeometryForChromePress(e.OriginalSource)),
            handledEventsToo: true);
    }

    private void EscapeGeometryForChromePress(object? source)
    {
        if (Canvas == null
            || !GeometryToolPolicy.IsSticky(Canvas.ActiveGeoTool))
            return;
        var target = ClassifyGeometryPressTarget(source);
        if (GeometryEscapeModule.ShouldEscape(
                Canvas.ActiveGeoTool, target))
        {
            Canvas.EscapeStickyGeometry(
                GeometryEscapeModule.ReasonFor(target));
            SyncGeometryButtons();
        }
    }

    private GeometryPressTarget ClassifyGeometryPressTarget(object? source)
    {
        for (DependencyObject? v = source as DependencyObject;
             v != null; v = VisualTreeHelper.GetParent(v))
        {
            if (ReferenceEquals(v, Canvas))
                return GeometryPressTarget.Canvas;
            string name = (v as FrameworkElement)?.Name ?? "";
            if (name is "CompassBtn" or "DividerBtn" or "DividerLockBtn")
                return GeometryPressTarget.SameInstrument;
            if (name is "SetSquare45Btn" or "SetSquare60Btn"
                or "DrafterBtn" or "RulerBtn" or "ProtractorBtn")
                return GeometryPressTarget.OtherGeometry;
            if (name is "TabBar" or "TabStrip" or "TabPlusBtn")
                return GeometryPressTarget.TabBar;
            if (name is "CountBtn" or "PrevPageBtn" or "NextPageBtn"
                or "PageSlider" or "ThumbsPanel" or "ThumbsList")
                return GeometryPressTarget.PageControls;
            if (name is "ToolbarPill" or "ShapesPop" or "GeometryPop" or "PenPop"
                or "HighlighterPop" or "EraserPop" or "SelectPop"
                or "TopBarContent")
                return GeometryPressTarget.ToolbarOrPopover;
        }
        return GeometryPressTarget.OtherChrome;
    }

    private void PickStickyGeometry(GeoToolKind kind)
    {
        if (Canvas == null) return;
        if (Canvas.ActiveGeoTool == kind)
        {
            Canvas.ForceReleaseGeometryCapture(
                GeometryEscapeReason.SameInstrument.ToString());
            Canvas.SetGeoTool(GeoToolKind.None);
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.GeometryDeselected,
                $"{kind} reason={GeometryEscapeReason.SameInstrument}");
            SelectTool(_toolBeforeGeometry);
            ClosePopovers();
            SyncGeometryButtons();
            return;
        }
        // Switching compass<->divider keeps the original return tool;
        // only a fresh geometry pick records it.
        if (!GeometryToolPolicy.IsSticky(Canvas.ActiveGeoTool))
            _toolBeforeGeometry = _tool is ToolKind.Pen or ToolKind.Highlighter
                or ToolKind.Shapes ? _tool : ToolKind.Pen;
        _intelligentShapes = false;
        Canvas.IntelligentShapes = false;
        // Shapes is the geometry home (shape thickness/colour for
        // compass arc/divider ticks). This also dismisses any other
        // sticky instrument before the new one is set.
        SelectTool(ToolKind.Shapes, keepPopover: true);
        Canvas.SetGeoTool(kind);
        UpdateShapeButtons();
        SyncGeometryButtons();
        ScheduleInkSave();
        ClosePopovers(); // instrument is out; menu gets out of the way
    }

    private void Compass_Click(object sender, RoutedEventArgs e) =>
        PickStickyGeometry(GeoToolKind.Compass);

    private void Divider_Click(object sender, RoutedEventArgs e) =>
        PickStickyGeometry(GeoToolKind.Divider);

    private void DividerLock_Click(object sender, RoutedEventArgs e)
    {
        if (Canvas == null) return;
        bool wasDivider = Canvas.ActiveGeoTool == GeoToolKind.Divider;
        if (!wasDivider)
            PickStickyGeometry(GeoToolKind.Divider);
        Canvas.SetDividerLocked(wasDivider ? !Canvas.DividerLocked : true);
        ClosePopovers();
    }
    private void SetSquare45_Click(object sender, RoutedEventArgs e)
    {
        Canvas?.ToggleGeoTool(GeoToolKind.SetSquare45);
        SyncGeometryButtons();
        ClosePopovers();
    }
    private void SetSquare60_Click(object sender, RoutedEventArgs e)
    {
        Canvas?.ToggleGeoTool(GeoToolKind.SetSquare60);
        SyncGeometryButtons();
        ClosePopovers();
    }
    private void Drafter_Click(object sender, RoutedEventArgs e)
    {
        Canvas?.ToggleGeoTool(GeoToolKind.Drafter);
        SyncGeometryButtons();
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
        SyncGeometryDockButton();
        UpdateToolbarSubtypeIcons();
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
            Child = MakeIcon("IconPen", Brushes.White, 19) // accent centre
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
            ("IconShapes", "Shapes", () => { SelectTool(ToolKind.Shapes); UpdateShapeButtons(); if (ShapesPop != null) ShapesPop.Visibility = Visibility.Visible; }),
            ("IconGeometry", "Geometry", () => Geometry_Click(this, new RoutedEventArgs())),
            ("IconText", "Text", () => SelectTool(ToolKind.Text)),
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

    private Path MakeIcon(string resourceKey, Brush? stroke, double size, bool dashed = false)
    {
        var path = new Path
        {
            Data = (Geometry)Application.Current.Resources[resourceKey],
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 2.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = Brushes.Transparent,
            StrokeDashArray = dashed
                ? new DoubleCollection { 3, 2 } : null,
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
    /// (teacher's instruction). The round bubble only collapses it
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
        if (wasTap)
        {
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.BubbleControlTapped, "main toolbar bubble");
            CollapseToolbar();
        }
    }
}
