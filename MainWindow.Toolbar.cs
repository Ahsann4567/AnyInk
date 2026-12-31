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
    // Trial24 tool persistence: a tray pick is final. Twin
    // touch/mouse press + release-Click, or a click landing
    // as the highlighting stroke lifts, must not re-pick the
    // neighbouring pen (Highlighter -> Chinese brush report).
    private Button? _lastTrayButton;
    private DateTime _lastTrayPickAt = DateTime.MinValue;
    private DateTime _lastStrokeEndAt = DateTime.MinValue;
    private bool TrayPickAllowed(Button button)
    {
        var now = DateTime.UtcNow;
        if (Canvas?.IsInkActive == true) return false;
        if ((now - _lastStrokeEndAt).TotalMilliseconds < 350)
            return false; // stroke-lift landing click
        if (button == _lastTrayButton
            && (now - _lastTrayPickAt).TotalMilliseconds < 500)
            return false; // twin flavour of same pick
        _lastTrayButton = button;
        _lastTrayPickAt = now;
        return true;
    }
    private bool _toolUiSynced; // first SelectTool always syncs
    // Flip toolbar (teacher request): physical reorder of the
    // canonical children, persisted. Canonical lists are captured
    // once at build, before the first flip is applied.
    private bool _toolbarFlipped;
    private bool _thumbEraser;
    private bool _palmErase = true;
    private bool _multiTouch;
    private bool _winGesturesOff;
    private bool _diagnosticsOn = true;
    private bool _prefetchEnabled = true;
    private bool _inkPolish = true;
    private bool _d3dInk;
    private string _boardTypeMode = "Auto";
    private bool _pluginDiscoveryStarted;
    private bool _pluginDiscoveryDone;
    private List<UIElement>? _toolbarCanonical;
    private List<UIElement>? _leftDockCanonical;
    private List<UIElement>? _rightDockCanonical;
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
    // Pen-tray copies (trial21): Note's seven in the pen list -
    // Highlighter/Laser/Stamp are tools, not pen types.
    private Button? _penTrayHighlighterButton;
    private Button? _penTrayLaserButton;
    private readonly List<(Button Button, TextureKind Kind)> _textureButtons = new();
    private TextureKind _textureKind = TextureKind.Grain;

    private readonly List<(Button Button, ShapeKind Kind)> _shapeButtons = new();
    private ShapeKind _shape = ShapeKind.Line;
    /// <summary>Intelligent identification mode in the shapes picker:
    /// rough freehand shapes snap perfect (persisted).</summary>
    private bool _intelligentShapes = true;
    private Button? _intelligentCellButton;
    private ClassType _classType = ClassType.General;
    private string? _subjectShapeId;
    private readonly List<(Button Button, ClassType Type)> _classTypeButtons = new();
    private readonly List<(Button Button, string Id)> _subjectShapeButtons = new();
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
                DiagSvc.SliderDragStart();
                SetFromX(e.GetTouchPoint(captured).Position.X);
                e.Handled = true;
            };
            captured.PreviewTouchMove += (_, e) =>
            {
                if (_sliderDragging != captured
                    || e.TouchDevice.Id != _sliderTouchId) return;
                DiagSvc.SliderMove();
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
                DiagSvc.SliderCommit();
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
                DiagSvc.SliderCommit();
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
                DiagSvc.SliderDragStart();
                SetFromX(e.GetPosition(captured).X);
                e.Handled = true;
            };
            captured.PreviewMouseMove += (_, e) =>
            {
                if (_sliderDragging != captured
                    || _sliderTouchId != -2) return;
                DiagSvc.SliderMove();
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
                DiagSvc.SliderCommit();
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
        var settings = SettingsSvc.LoadInkSettings();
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
        _textureKind = settings.TextureKind;
        _selectionLasso = settings.SelectionLasso;
        _textSize = settings.TextSize;
        _toolbarFlipped = settings.ToolbarFlipped;
        _thumbEraser = true; // palm always on (trial2)
        _palmErase = true; // saved false ignored, file compat kept
        _multiTouch = settings.MultiTouchEnabled;
        _winGesturesOff = settings.WinGesturesOffPermanent;
        _diagnosticsOn = settings.DiagnosticsEnabled;
        _prefetchEnabled = settings.PrefetchEnabled;
        _inkPolish = true; // fixed path
        // Honour the saved setting (default OFF in
        // InkSettingsStore): D3D wet ink is opt-in, and
        // D3DInkLogic.Decide also refuses Tier 0, so a
        // CPU-only class PC never attempts a D3D device.
        // No Settings UI toggle exists yet — the value can
        // only be changed in the settings file for now.
        _d3dInk = settings.D3DInkEnabled;
        _boardTypeMode = settings.BoardTypeMode;
        ApplyBoardTypeMode();
        _themeMode = ThemeModule.Parse(settings.ThemeMode);
        ApplyTheme();
        DiagSvc.Enabled = _diagnosticsOn;

        _inkSaveTimer = new DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(450) };
        _inkSaveTimer.Tick += (_, _) =>
        {
            _inkSaveTimer.Stop();
            if (InkSvc.ShouldDeferUiWork(
                    Models.WetInkSegmentLogic.UiWorkKind.Persistence,
                    inkActive: Canvas?.IsInkActive == true))
            {
                _inkSaveTimer.Interval = TimeSpan.FromMilliseconds(
                    InkSvc.DeferredUiRetryMs);
                _inkSaveTimer.Start();
                return;
            }
            _inkSaveTimer.Interval =
                TimeSpan.FromMilliseconds(450);
            SaveInkSettings();
        };

        InstallGlossyToolIcons();
        for (int slot = 0; slot < InkPalette.SlotCount; slot++)
            ColorPanel?.Children.Add(MakeFrontDot(slot));
        BuildSlotGrid(PenSlotPanel);
        BuildPresetColourGrid(PenPresetPanel);
        BuildPresetColourGrid(FillPresetPanel);
        BuildSlotGrid(HlSlotPanel);
        BuildSlotGrid(ShapeSlotPanel); // same front five, shapes picker

        // Toolbar three circles: small/medium/large for the active
        // tool (pen presets, highlighter presets while it is
        // active, shape presets 1/2/3 while Shapes is active).
        for (int i = 0; i < 3; i++)
            ThicknessPanel?.Children.Add(MakeThicknessCircle(i));

        // Pen tray (trial21): Note's seven in the user's order -
        // Hard-tipped, Paintbrush, Highlighter, Chinese brush,
        // Laser Pen, Stamp pen, Texture pen - then Pencil/Fountain
        // extras. Highlighter/Laser/Stamp are the real tools (the
        // old opaque Marker pen-type and Magic pulse pen leave the
        // tray; their enum values stay for old files).
        PenTypePanel?.Children.Add(MakePenTrayButton(PenType.Hard));
        PenTypePanel?.Children.Add(MakePenTrayButton(PenType.Brush));
        _penTrayHighlighterButton = MakeHighlighterTrayButton(inPenTray: true);
        PenTypePanel?.Children.Add(_penTrayHighlighterButton);
        PenTypePanel?.Children.Add(MakePenTrayButton(PenType.Bamboo));
        _penTrayLaserButton = MakeLaserTrayButton();
        PenTypePanel?.Children.Add(_penTrayLaserButton);
        _stampTrayButton = MakeStampTrayButton();
        PenTypePanel?.Children.Add(_stampTrayButton);
        PenTypePanel?.Children.Add(MakePenTrayButton(PenType.Texture));
        // Bottom row = Note's seven only (trial22).
        BuildStampPanel();
        BuildTexturePanel();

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
            (ShapeKind.Polyline, "IconShapePolyline", "Rubber band", "tap each corner, drag to adjust, tick to finish"),
            (ShapeKind.DottedRubberBand, "IconShapeDotted", "Dotted rubber band", "tap each corner, drag to adjust, tick closes dotted polygon"),
            (ShapeKind.DottedLine, "IconShapeDotted", "Dotted line", "drag; Shift = 45°"),
            (ShapeKind.Curve, "IconShapeCurve", "Curve", "drag a smooth curve"),
            (ShapeKind.Arrow, "IconShapeArrow", "Arrow", "drag; Shift = 45°"),
            (ShapeKind.Line, "IconShapeLine", "Line", "drag; Shift = 45°"),
            (ShapeKind.Axes, "IconShapeAxes", "X-Y Axis", "drag the box; ticks, origin, X/Y labels"),
            (ShapeKind.Table, "IconShapeTable", "Table", "drag the area, then rows and columns"),
            (ShapeKind.Polygon, "IconShapePolygon", "Polygon", "tap each corner, drag to adjust, tick or first dot closes"),
            (ShapeKind.FillRegion, "IconFillBucket", "Fill bucket", "tap inside a closed shape or sub-region to fill"),
            (ShapeKind.Benzene, "IconShapeBenzene", "Benzene", "drag the box; fixed hexagon, circle in the centre"),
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
                    DiagSvc.Artefact(
                        ToolArtefact.ShapesPanelClosedForTable,
                        "table picked, Shapes panel closed at once");
                }
                UpdateShapeButtons();
                ScheduleInkSave();
            };
            _shapeButtons.Add((button, kind));
            ShapePanel?.Children.Add(button);
        }
        BuildClassTypePanel();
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
                if (_syncingThickness) return;
                // Trial23: one slider in the pen popover serves
                // the selected pen, Highlighter included.
                if (_tool == ToolKind.Highlighter)
                    SetHighlighterThickness(e.NewValue, light: true);
                else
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
            Canvas.ThumbEraserEnabled = true;
            Canvas.PalmEraseEnabled = true;
            Canvas.MultiTouchEnabled = _multiTouch;
            Canvas.InkPolishEnabled = _inkPolish;
            Canvas.D3DInkEnabled = _d3dInk;
            Canvas.CurrentStamp = _stamp;
            Canvas.CurrentTextureKind = _textureKind;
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
        _leftDockCanonical = LeftDock?.Children
            .Cast<UIElement>().ToList();
        _rightDockCanonical = RightDock?.Children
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
        // Whole assembly flips: all three docks reverse their
        // items AND the side docks swap corners (left dock to
        // the right corner, right dock to the left), so the
        // entire toolbar portion switches side together.
        ReorderPanel(ToolbarContent, _toolbarCanonical,
                     _toolbarFlipped);
        ReorderPanel(LeftDock, _leftDockCanonical,
                     _toolbarFlipped);
        ReorderPanel(RightDock, _rightDockCanonical,
                     _toolbarFlipped);
        if (LeftDockGlass != null && RightDockGlass != null)
        {
            Grid.SetColumn(LeftDockGlass, _toolbarFlipped ? 2 : 0);
            Grid.SetColumn(RightDockGlass, _toolbarFlipped ? 0 : 2);
            LeftDockGlass.HorizontalAlignment = _toolbarFlipped
                ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            RightDockGlass.HorizontalAlignment = _toolbarFlipped
                ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            LeftDockGlass.Style = (Style)Resources[_toolbarFlipped
                ? "DockPillRight" : "DockPillLeft"];
            RightDockGlass.Style = (Style)Resources[_toolbarFlipped
                ? "DockPillLeft" : "DockPillRight"];
        }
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
        Toolbar?.UpdateLayout();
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
        DiagSvc.Artefact(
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
    // Colour popover context: pen picker recolours ink/text,
    // Shapes picker recolours shapes, whatever tool holds
    // the selection (copy colour change).
    private ToolKind _colourContext = ToolKind.Pen;
    private bool _pendingColourCoalesce;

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
        // The deduped promoted twin must not re-arm this
        // Click (trial fix): every board tap has a twin, so
        // re-arming applied each tap twice and popovers
        // opened then instantly closed.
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
                    DiagSvc.ToolPress(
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
                    DiagSvc.ToolPress(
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

    // ----- Settings panel (teacher/PC toggles, all persisted) -----

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        EnsurePluginDiscovery();
        SyncSettingsTexts();
        SyncPluginModulesUi();
        if (SetDiagnosticsPath != null)
            SetDiagnosticsPath.Text =
                CacheSvc.AppDataDir;
        ApplySettingsFilter();
        if (SettingsOverlay != null)
            SettingsOverlay.Visibility = Visibility.Visible;
        DiagSvc.Log("settings",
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
        Set(SetWinGesturesText, "Block Windows 3/4-finger gestures", _winGesturesOff);
        Set(SetMultiTouchText, "Multitouch (multi-pen)", _multiTouch);
        Set(SetClockText, "Clock", _clockEnabled);
        Set(SetIntelligentText, "Intelligent shapes", _intelligentShapes);
        Set(SetFlipText, "Toolbar flipped", _toolbarFlipped);
        Set(SetPrefetchText, "Next-page prefetch", _prefetchEnabled);
        if (SetBoardTypeText != null)
            SetBoardTypeText.Text =
                "Board type (advanced): " + _boardTypeMode
                + (_boardTypeMode == "Auto"
                    ? " (auto-detect)"
                    : " (manual override)");
        ApplyPluginGates();
        Set(SetDiagnosticsText, "Diagnostics log", _diagnosticsOn);
        SetToolButtonActive(ThemeLightBtn, _themeMode == ThemeMode.Light);
        SetToolButtonActive(ThemeDarkBtn, _themeMode == ThemeMode.Dark);
        SetToolButtonActive(ThemeSystemBtn, _themeMode == ThemeMode.System);
    }

    private void SettingMultiTouch_Click(object sender, RoutedEventArgs e)
    {
        _multiTouch = !_multiTouch;
        if (_rawHid != null)
            _rawHid.MultiTouchActive = _multiTouch;
        if (Canvas != null)
        {
            if (!_multiTouch) Canvas.EndAllMultiTouch();
            Canvas.MultiTouchEnabled = _multiTouch;
        }
        DiagSvc.Log(
            "settings", $"multiTouch={_multiTouch}");
        SyncSettingsTexts(); ScheduleInkSave();
    }

    private void SettingWinGestures_Click(object sender, RoutedEventArgs e)
    {
        _winGesturesOff = !_winGesturesOff;
        bool ok = Services.WindowsTouchGestures
            .SetPermanentGestureBlock(_winGesturesOff);
        DiagSvc.Log("settings",
            $"winGesturesOffPermanent={_winGesturesOff} ok={ok}");
        SyncSettingsTexts(); ScheduleInkSave();
    }

    private void SettingWinTouchSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(
                    "ms-settings:devices-touch")
                { UseShellExecute = true });
        }
        catch { /* Settings app unavailable: logged by OS */ }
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
        DiagSvc.Log("settings", $"prefetch={_prefetchEnabled}");
        SyncSettingsTexts(); ScheduleInkSave();
    }



    private void SettingBoardType_Click(
        object sender, RoutedEventArgs e)
    {
        _boardTypeMode = _boardTypeMode switch
        {
            "Auto" => "Ir",
            "Ir" => "Capacitive",
            _ => "Auto",
        };
        ApplyBoardTypeMode();
        DiagSvc.Log("settings",
            $"boardTypeMode={_boardTypeMode}");
        SyncSettingsTexts(); ScheduleInkSave();
    }

    // ----- Plug-in modules: discovery, consent, gates -----
    // Audit fixes: discovery (file hashing + consented
    // module constructors) runs on a background thread,
    // kicked once at startup idle / first Settings open —
    // never on the UI/writing path and never from a
    // colour/theme settings save. External DLLs are listed
    // unloaded with name/path/SHA-256; tapping one is the
    // explicit consent that loads that exact file.

    /// <summary>Built-in eraser gate. Before discovery
    /// completes the built-in default (enabled) applies, so
    /// writing/erasing is never blocked waiting on a scan.</summary>
    private bool EraserModuleEnabled =>
        !_pluginDiscoveryDone
        || PluginSvc.IsEnabled("anyink.eraser");

    private bool ExportModuleEnabled =>
        !_pluginDiscoveryDone
        || PluginSvc.IsEnabled("anyink.export");

    private void EnsurePluginDiscovery()
    {
        if (_pluginDiscoveryStarted) return;
        _pluginDiscoveryStarted = true;
        _ = Task.Run(() =>
        {
            try { PluginSvc.Discover(); }
            catch (Exception ex)
            {
                DiagSvc.Log("plugin",
                    $"discovery failed, core unaffected: " +
                    ex.Message);
            }
            Dispatcher.BeginInvoke(() =>
            {
                _pluginDiscoveryDone = PluginSvc.Discovered;
                ApplyPluginGates();
                if (SettingsOverlay?.Visibility
                        == Visibility.Visible)
                    SyncPluginModulesUi();
            });
        });
    }

    /// <summary>One place for module-gated button/canvas
    /// state: eraser tool + palm/thumb erase follow the
    /// eraser module; export/save buttons are
    /// open-and-enabled (UpdateDocButtons owns the open
    /// half, this refreshes it with the module half).</summary>
    private void ApplyPluginGates()
    {
        if (EraserBtn != null)
            EraserBtn.IsEnabled = EraserModuleEnabled;
        if (Canvas != null)
        {
            Canvas.PalmEraseEnabled = true; // always on
            Canvas.ThumbEraserEnabled = true;
        }
        if (!EraserModuleEnabled && _tool == ToolKind.Eraser)
            SelectTool(ToolKind.Pen);
        UpdateDocButtons();
    }

    /// <summary>Plug-in feature modules in Settings:
    /// built-ins toggle on/off; external DLLs show
    /// name/path/SHA-256 and stay unloaded until tapped
    /// (consent); broken modules show their error. Toggles
    /// run on a background thread (constructors/OnEnable
    /// are plugin code), then the panel + gates refresh.</summary>
    private void SyncPluginModulesUi()
    {
        if (PluginModulesPanel == null) return;
        PluginModulesPanel.Children.Clear();
        if (!_pluginDiscoveryDone)
        {
            PluginModulesPanel.Children.Add(
                new System.Windows.Controls.TextBlock
                {
                    Text = "Scanning modules…",
                    FontSize = 14,
                    Margin = new Thickness(0, 5, 0, 0),
                });
            return;
        }
        foreach (var module in PluginSvc.Modules)
        {
            var captured = module;
            string state = module.Error != null ? "Broken"
                : module.NeedsConsent ? "Off — tap to allow"
                : module.Enabled ? "On" : "Off";
            string detail = module.NeedsConsent
                ? module.Source + "\nSHA-256: " + module.Sha256
                : module.Error ?? module.Description;
            var button = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("LabelButton"),
                MinHeight = 50,
                Margin = new Thickness(0, 5, 0, 0),
                HorizontalContentAlignment =
                    HorizontalAlignment.Left,
                Padding = new Thickness(16, 8, 16, 8),
                Tag = "module plugin feature " + module.Id,
                ToolTip = detail,
                Content = new System.Windows.Controls.TextBlock
                {
                    Text = module.Name + ": " + state
                        + (module.IsBuiltIn ? "" : " (plug-in)")
                        + (module.NeedsConsent
                            ? "\n" + module.Source
                              + "\nSHA-256: "
                              + module.Sha256?[..16] + "…"
                            : ""),
                    FontWeight = FontWeights.Bold,
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            button.Click += (_, _) =>
            {
                if (captured.Error != null) return;
                bool target = captured.NeedsConsent
                    || !captured.Enabled;
                _ = Task.Run(() =>
                {
                    PluginSvc.SetEnabled(captured.Id, target);
                    Dispatcher.BeginInvoke(() =>
                    {
                        DiagSvc.Log("plugin",
                            $"module={captured.Id} " +
                            $"enabled={PluginSvc.IsEnabled(captured.Id)}");
                        ApplyPluginGates();
                        SyncPluginModulesUi();
                        ScheduleInkSave();
                    });
                });
            };
            PluginModulesPanel.Children.Add(button);
        }
    }

    private void SettingDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        _diagnosticsOn = !_diagnosticsOn;
        DiagSvc.Log("settings", $"diagnostics={_diagnosticsOn}");
        DiagSvc.Enabled = _diagnosticsOn;
        SyncSettingsTexts(); ScheduleInkSave();
    }

    private void SaveInkSettings() => SettingsSvc.SaveInkSettings(new InkSettings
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
        PenColorVisibleDefault = true,
        ThicknessPresets123 = true,
        ShapeThicknessPresets123 = true,
        HighlighterThickness = _highlighterThickness,
        IntelligentIdentification = _intelligentShapes,
        ShapeThickness = _shapeThickness,
        EraserMode = _eraserMode,
        Stamp = _stamp,
        StampSize = _stampSize,
        TextureKind = _textureKind,
        SelectionLasso = _selectionLasso,
        TextSize = _textSize,
        ToolbarFlipped = _toolbarFlipped,
        ThumbEraserEnabled = _thumbEraser,
        PalmEraseEnabled = _palmErase,
        MultiTouchEnabled = _multiTouch,
        WinGesturesOffPermanent = _winGesturesOff,
        DiagnosticsEnabled = _diagnosticsOn,
        PrefetchEnabled = _prefetchEnabled,
        InkPolishEnabled = _inkPolish,
        D3DInkEnabled = _d3dInk,
        BoardTypeMode = _boardTypeMode,
        // Host lists verbatim: absent/broken ids and
        // consents preserved, never recomputed from the
        // currently listed modules (that wiped them).
        DisabledPluginModules = PluginSvc.DisabledIds.ToList(),
        ConsentedPluginModules = PluginSvc.ConsentedIds.ToList(),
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
            ToolTip = $"Front colour {slot + 1} ({_palette[slot]}) — tap to use; edit it in the pen popover"
        };
        int captured = slot;
        // Press-apply like tool buttons: colour + Pen load on
        // touch-down, not on release Click (board felt a long
        // load between colour tap and pen ready).
        void Press(PerfPolicy.ToolPressSource source)
        {
            var now = DateTime.UtcNow;
            bool same = button == _lastToolPressButton;
            double ms = (now - _lastToolPressAt).TotalMilliseconds;
            if (!PerfPolicy.ToolPressShouldApply(
                    source, _lastToolPressSource, same, ms))
            { return; }
            _lastToolPressButton = button;
            _lastToolPressSource = source;
            _lastToolPressAt = now;
            _toolPressApplying = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { SelectSlot(captured, forcePen: true); }
            finally
            {
                _toolPressApplying = false;
                DiagSvc.ToolPress(button.Name, source.ToString(),
                    sw.Elapsed.TotalMilliseconds, applied: true);
            }
        }
        button.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, e) =>
            {
                if (e.StylusDevice != null) return;
                Press(PerfPolicy.ToolPressSource.Mouse);
            }), handledEventsToo: true);
        button.AddHandler(UIElement.PreviewTouchDownEvent,
            new EventHandler<TouchEventArgs>((_, _) =>
                Press(PerfPolicy.ToolPressSource.Touch)),
            handledEventsToo: true);
        button.AddHandler(UIElement.PreviewStylusDownEvent,
            new StylusDownEventHandler((_, _) =>
                Press(PerfPolicy.ToolPressSource.Stylus)),
            handledEventsToo: true);
        button.Click += (sender, _) =>
        {
            if (ToolClickIsPressRelease(sender)) return;
            SelectSlot(captured, forcePen: true);
        };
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
                ToolTip = $"Front colour slot {slot + 1} ({_palette[slot]}) — tap to select, then edit with wheel / hex / eyedropper"
            };
            int captured = slot;
            button.Click += (_, _) => SelectSlot(captured);
            button.ToolTip = $"Front colour {slot + 1} ({_palette[slot]}) — tap to use it";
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
                ToolTip = $"Edit front colour {slot + 1} — tap, then pick a colour"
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

    // Trial22: right panel of Pen popover swaps colour grid /
    // sticker grid / pattern grid, Note-style.
    private void ShowPenRightPanel(string which)
    {
        if (PenColourPanel != null)
            PenColourPanel.Visibility = which == "colour"
                ? Visibility.Visible : Visibility.Collapsed;
        if (StampPanelBorder != null)
            StampPanelBorder.Visibility = which == "stamp"
                ? Visibility.Visible : Visibility.Collapsed;
        if (TexturePanelBorder != null)
            TexturePanelBorder.Visibility = which == "texture"
                ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static readonly string[] PresetColours =
    {
        "#FF000000", "#FFFFFFFF", "#FFEF4444", "#FFF97316",
        "#FFFACC15", "#FF22C55E", "#FF06B6D4", "#FF2563EB",
        "#FF7C3AED", "#FFEC4899", "#FF92400E", "#FF64748B"
    };

    /// <summary>12 preset swatches + eyedropper (trial22).</summary>
    private void BuildPresetColourGrid(
        System.Windows.Controls.Primitives.UniformGrid? panel)
    {
        if (panel == null) return;
        foreach (string hex in PresetColours)
        {
            var swatch = new Border
            {
                Width = 30, Height = 30,
                CornerRadius = new CornerRadius(7),
                Background = BrushOf(hex),
                BorderBrush = new SolidColorBrush(
                    Color.FromRgb(0xCF, 0xD4, 0xDC)),
                BorderThickness = new Thickness(1)
            };
            var button = new Button
            {
                Style = (Style)Resources["ToolButton"],
                Width = 36, Height = 36, Content = swatch,
                ToolTip = "Colour " + hex
            };
            string captured = hex;
            button.Click += (_, _) =>
            {
                _editingSlot = null;
                ActiveCustom = true;
                _customColor = captured;
                ApplyInkColor(captured, pushRecent: true,
                              editSlot: false);
                ScheduleInkSave();
            };
            panel.Children.Add(button);
        }
        var eyedropper = new Button
        {
            Style = (Style)Resources["ToolButton"],
            Width = 36, Height = 36,
            Content = MakeIcon("IconEyedropper", null, 20),
            ToolTip = "Eyedropper — tap, then tap the page"
        };
        eyedropper.Click += (_, _) => ArmEyedropper();
        panel.Children.Add(eyedropper);
    }

    private void ArmSlotEdit(int slot)
    {
        _editingSlot = _editingSlot == slot ? null : slot;
        UpdateColorDots();
    }

    private void SelectCustom()
    {
        _colourContext = _tool;
        _editingSlot = null;
        ActiveCustom = true;
        ApplyInkColor(_tool == ToolKind.Highlighter
            ? _customHighlighterColor : _customColor,
            pushRecent: false, editSlot: false);
        ScheduleInkSave();
    }

    /// <summary>Use a front slot as the active tool's ink. From the
    /// toolbar with pointer/eraser/laser active, this picks the pen up.</summary>
    private void SelectSlot(int slot, bool forcePen = false)
    {
        // Front five on the dock: tap = Pen tool with that
        // colour, immediately (2026-12-26), whatever tool was
        // active. Popover slot grid keeps fill-target routing.
        if (forcePen
            && Canvas != null
            && TesterFixModule.FrontColour(
                Canvas.HasSelection, Canvas.SelectionBarArmed,
                _tool,
                Canvas.SelectedStrokes.Select(x => x.Kind).ToList())
                == TesterFixModule.FrontColourAction
                    .RecolourSelection)
        {
            // Active copied/pasted annotation selection: front
            // colour recolours it (undoable), tool + selection
            // + bar stay. No selection -> Pen instantly below.
            _penSlot = slot;
            _editingSlot = null;
            ActiveCustom = false;
            _colourContext = _tool == ToolKind.Shapes
                ? ToolKind.Shapes : ToolKind.Pen;
            ApplyInkColor(_palette[slot], pushRecent: false,
                          editSlot: false);
            UpdateSelectionBar();
            ScheduleInkSave();
            return;
        }
        if (forcePen)
        {
            // Instant front colour -> Pen: set colour first, one
            // tool sync only, no wheel/hex sync for hidden popovers.
            _penSlot = slot;
            _editingSlot = null;
            ActiveCustom = false;
            _color = _palette[slot];
            if (Canvas != null) Canvas.CurrentColor = _color;
            if (_tool != ToolKind.Pen) SelectTool(ToolKind.Pen);
            else UpdateColorDots();
            ScheduleInkSave();
            return;
        }
        if (TryApplyShapeFillColour(_palette[slot])) return;
        _colourContext = _tool;
        if ((_tool is ToolKind.Pointer or ToolKind.Eraser or ToolKind.Laser)
                && Canvas?.HasSelection != true)
            SelectTool(ToolKind.Pen);
        SelectedSlot = slot;
        _editingSlot = null;
        ActiveCustom = false;
        ApplyInkColor(_palette[slot], pushRecent: false, editSlot: false,
            recolourSelection: !forcePen);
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
                DiagSvc.Artefact(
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
            if (PenThickSlider != null)
            {
                bool hl = _tool == ToolKind.Highlighter;
                PenThickSlider.Maximum = hl ? 64 : 24;
                PenThickSlider.Value = hl
                    ? _highlighterThickness : _thickness;
            }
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
            bool hl = _tool == ToolKind.Highlighter;
            double d = hl ? InkPalette.PreviewDotDiameter(
                _highlighterThickness) : penDot;
            PenPreviewDot.Width = d;
            PenPreviewDot.Height = d;
            PenPreviewDot.Fill = BrushOf(hl
                ? _highlighterColor : _color, hl ? (byte)170
                : (byte)255);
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
        {
            PushUndo(new UndoEntry(new(), new(), colourItems),
                     coalesceStyle: _pendingColourCoalesce);
            changed = true;
        }
        _pendingColourCoalesce = false;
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
            PenType.Brush => "Paintbrush",
            PenType.Pencil => "Pencil",
            PenType.Marker => "Highlighter",
            PenType.Hard => "Hard-tipped pen",
            PenType.Bamboo => "Chinese brush",
            PenType.Texture => "Texture pen",
            PenType.Magic => "Stamp pen",
            _ => "Fountain",
        };
        string tip = type switch
        {
            PenType.Brush => "Paintbrush — soft, wide, pressure-sensitive",
            PenType.Pencil => "Pencil — thin, light, pressure-sensitive",
            PenType.Marker => "Highlighter pen — bold, opaque",
            PenType.Hard => "Hard-tipped pen — uniform width, no pressure",
            PenType.Bamboo => "Chinese brush — flat-nib calligraphy feel",
            PenType.Texture => "Texture pen — pick a custom texture, writing follows it",
            PenType.Magic => "Stamp pen — pick a sticker, it draws as you move",
            _ => "Fountain pen — classic pressure ink",
        };
        var content = new StackPanel();
        // Note-style tray: big standing pen (like the geometry icons'
        // size) with a sample stroke under it showing the ink feel.
        // Trial23: large Note-style pen, no clipped label/wave;
        // the black title bar shows the selected pen name.
        var visual = new Viewbox
        {
            Width = 54, Height = 96, Stretch = Stretch.Uniform,
            Child = MakePenVisual(type),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        content.Children.Add(visual);
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = content,
            Margin = new Thickness(2),
            Padding = new Thickness(2, 3, 2, 1),
            ToolTip = tip,
            ClickMode = ClickMode.Press,
        };
        button.Click += (_, _) =>
        {
            if (!TrayPickAllowed(button)) return;
            // Same thickness for every brush/pen (v0.7.4 fixed).
            _penType = type;
            if (Canvas != null)
            {
                Canvas.CurrentPenType = type;
                Canvas.CurrentThickness = _thickness;
            }
            // Texture pen shows its custom textures; every other
            // pen hides both sub-panels.
            ShowPenRightPanel(type == PenType.Texture ? "texture" : "colour");
            if (PenPopTitle != null) PenPopTitle.Text = name;
            SelectTool(ToolKind.Pen, keepPopover: true);
            UpdatePenTypeButtons();
            SyncThicknessUi(); // slider + circles + preview, one state
            ScheduleInkSave();
        };
        _penTypeButtons.Add((button, type));
        return button;
    }

    private static void Place(System.Windows.Controls.Canvas canvas, UIElement el,
                              double left, double top) =>
        ToolIconFactory.Place(canvas, el, left, top);

    private static Polygon Poly(string points, Brush fill, Brush? stroke = null) =>
        ToolIconFactory.Poly(points, fill, stroke);

    private static System.Windows.Shapes.Rectangle Rect(
        double w, double h, Brush fill, double radius = 0) =>
        ToolIconFactory.Rect(w, h, fill, radius);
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
            case PenType.Hard:
                // Pencil-like hard tip: wood cone, black body.
                Place(canvas, Poly("23,1 15,22 31,22",
                    new SolidColorBrush(Color.FromRgb(238, 205, 155))), 0, 0);
                Place(canvas, Poly("23,1 19,12 27,12", dark), 0, 0);
                Place(canvas, Rect(16, 58, dark, 2), 15, 22);
                Place(canvas, Rect(3, 52, new SolidColorBrush(
                    Color.FromArgb(80, 255, 255, 255))), 18, 27);
                var hardBand = Rect(16, 5, silver);
                Place(canvas, hardBand, 15, 22);
                break;
            case PenType.Bamboo:
                // Chinese brush: black bristle teardrop, bamboo handle.
                Place(canvas, Poly("23,1 16,14 18,30 28,30 30,14",
                    dark), 0, 0);
                Place(canvas, Rect(12, 8, silver, 2), 17, 30);
                Place(canvas, Rect(10, 42, new SolidColorBrush(
                    Color.FromRgb(146, 96, 44)), 3), 18, 38);
                Place(canvas, Rect(10, 3, new SolidColorBrush(
                    Color.FromRgb(110, 70, 30))), 18, 52);
                Place(canvas, Rect(10, 3, new SolidColorBrush(
                    Color.FromRgb(110, 70, 30))), 18, 66);
                break;
            case PenType.Texture:
            case PenType.Magic:
                // Patterned barrel, light tip: no black fill
                // shape (trial24 user: texture/dots only).
                Place(canvas, Poly("23,1 16,20 30,20",
                    new SolidColorBrush(Color.FromRgb(238, 205, 155))), 0, 0);
                Place(canvas, Rect(15, 60, new SolidColorBrush(
                    Color.FromRgb(214, 196, 168)), 3), 15.5, 20);
                var dotBrush = new SolidColorBrush(
                    Color.FromRgb(120, 90, 55));
                for (int row = 0; row < 6; row++)
                    for (int col = 0; col < 3; col++)
                        Place(canvas, new Ellipse { Width = 3.4,
                            Height = 3.4, Fill = dotBrush },
                            18 + col * 5 + (row % 2) * 2, 26 + row * 9);
                var texBand = Rect(15, 6, dotBrush);
                Place(canvas, texBand, 15.5, 20);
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
            { Width = 56, Height = 16, HorizontalAlignment =
              HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) };
        double width = type switch
        {
            PenType.Pencil => 1.6,
            PenType.Brush => 6.5,
            PenType.Marker => 8,
            PenType.Hard => 3.2,
            PenType.Bamboo => 5.5,
            PenType.Texture => 4.2,
            PenType.Magic => 5.0,
            _ => 3.2,
        };
        var path = new Path
        {
            Data = Geometry.Parse(
                "M3,12 C15,3 25,15 36,7 C43,2 49,6 53,4"),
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
        // Trial23: gold star wand like Note, no clipped label.
        var wand = new System.Windows.Controls.Canvas
            { Width = 46, Height = 80 };
        var star = MakeStampIcon(StampKind.Star, 40,
            new SolidColorBrush(Color.FromRgb(245, 176, 65)));
        Place(wand, star, 3, 0);
        Place(wand, Rect(6, 44, new SolidColorBrush(
            Color.FromRgb(17, 24, 39)), 3), 20, 36);
        var icon = new Viewbox { Width = 54, Height = 96,
            Stretch = Stretch.Uniform, Child = wand,
            HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(icon);
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = content,
            Margin = new Thickness(3),
            Padding = new Thickness(2, 4, 2, 2),
            ToolTip = "Stamp pen — choose a sticker, then move the pen: the sticker draws",
            ClickMode = ClickMode.Press,
        };
        button.Click += (_, _) =>
        {
            if (!TrayPickAllowed(button)) return;
            SelectTool(ToolKind.Stamp, keepPopover: true);
            ShowPenRightPanel("stamp");
            if (PenPopTitle != null) PenPopTitle.Text = "Stamp pen";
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
                Content = MakeStampIcon(kind, 28),
                MinHeight = 40,
                Margin = new Thickness(2),
                ToolTip = StampGeometry.Name(kind) +
                          " sticker — move the pen and it draws"
            };
            var captured = kind;
            button.Click += (_, _) =>
            {
                _stamp = captured;
                DiagSvc.Log("stamp", $"kind={captured}"); if (Canvas != null) Canvas.CurrentStamp = captured;
                SelectTool(ToolKind.Stamp, keepPopover: true);
                UpdatePenTypeButtons();
                ScheduleInkSave();
            };
            _stampButtons.Add((button, kind));
            StampPanel.Children.Add(button);
        }
        var plus = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = "+", FontSize = 20, MinHeight = 40,
            Margin = new Thickness(2),
            ToolTip = "Bigger stamp (cycles size)"
        };
        plus.Click += (_, _) =>
        {
            _stampSize = _stampSize >= 64 ? 16 : _stampSize + 12;
            if (StampSizeSlider != null)
                StampSizeSlider.Value = _stampSize;
            if (Canvas != null) Canvas.StampHalfSize = _stampSize;
            ScheduleInkSave();
        };
        StampPanel.Children.Add(plus);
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

    private Button MakeHighlighterTrayButton(bool inPenTray = false)
    {
        // Compact like the pen tray cells (trial21).
        var visual = new Viewbox
        {
            Width = 54, Height = 96, Stretch = Stretch.Uniform,
            Child = MakeHighlighterVisual(),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var content = new StackPanel();
        content.Children.Add(visual);
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = content,
            Margin = new Thickness(2),
            Padding = new Thickness(2, 3, 2, 1),
            ToolTip = "Highlighter — translucent, wide (the separate highlighter tool)",
            ClickMode = ClickMode.Press,
        };
        button.Click += (_, _) =>
        {
            if (!TrayPickAllowed(button)) return;
            ReleaseStickyCapture();
            SelectTool(ToolKind.Highlighter, keepPopover: true);
            if (inPenTray)
            {
                // Trial23 (Note vibe): Highlighter lives INSIDE
                // the pen popover — no separate old popover.
                if (PenPopTitle != null)
                    PenPopTitle.Text = "Highlighter";
                ShowPenRightPanel("colour");
                if (PenPop != null)
                    PenPop.Visibility = Visibility.Visible;
                SyncColorUi();
                SyncThicknessUi();
                UpdatePenTypeButtons();
            }
        };
        return button;
    }

    private Button MakeLaserTrayButton()
    {
        var content = new StackPanel();
        // Trial23: silver laser pen barrel, red dot tip.
        var laser = new System.Windows.Controls.Canvas
            { Width = 46, Height = 80 };
        Place(laser, new Ellipse { Width = 8, Height = 8,
            Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68)) },
            19, 0);
        Place(laser, Poly("23,8 17,24 29,24",
            new SolidColorBrush(Color.FromRgb(148, 163, 184))), 0, 0);
        Place(laser, Rect(14, 56, new SolidColorBrush(
            Color.FromRgb(203, 213, 225)), 3), 16, 24);
        Place(laser, Rect(14, 4, new SolidColorBrush(
            Color.FromRgb(100, 116, 139))), 16, 36);
        Place(laser, Rect(14, 4, new SolidColorBrush(
            Color.FromRgb(100, 116, 139))), 16, 48);
        Place(laser, Rect(3, 50, new SolidColorBrush(
            Color.FromArgb(120, 255, 255, 255))), 19, 27);
        content.Children.Add(new Viewbox { Width = 54, Height = 96,
            Stretch = Stretch.Uniform, Child = laser,
            HorizontalAlignment = HorizontalAlignment.Center });
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = content,
            Margin = new Thickness(2),
            Padding = new Thickness(2, 3, 2, 1),
            ToolTip = "Laser Pen (L) — fading trail, never saved",
            ClickMode = ClickMode.Press,
        };
        button.Click += (_, _) =>
        {
            if (!TrayPickAllowed(button)) return;
            if (PenPopTitle != null) PenPopTitle.Text = "Laser Pen";
            Laser_Click(button, new RoutedEventArgs());
        };
        return button;
    }

    /// <summary>Custom texture options for the Texture pen
    /// (trial21): Grain / Chalk / Canvas / Rough, each with a
    /// sample stroke in its own grain; writing follows the pick
    /// live and committed (same deterministic profile).</summary>
    private void BuildTexturePanel()
    {
        if (TexturePanel == null) return;
        foreach (var kind in Enum.GetValues<TextureKind>())
        {
            var content = new StackPanel();
            content.Children.Add(MakeTextureSample(kind));
            content.Children.Add(new TextBlock
            {
                Text = kind.ToString(), FontSize = 11.5, FontWeight = FontWeights.Bold,
                Foreground = (Brush)Application.Current.Resources["TextBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 1)
            });
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["LabelButton"],
                Content = content,
                Margin = new Thickness(2),
                Padding = new Thickness(2, 3, 2, 1),
                ToolTip = kind + " texture — writing follows this grain"
            };
            var captured = kind;
            button.Click += (_, _) =>
            {
                _textureKind = captured;
                _penType = PenType.Texture;
                if (Canvas != null)
                {
                    Canvas.CurrentTextureKind = captured;
                    Canvas.CurrentPenType = PenType.Texture;
                    Canvas.CurrentThickness = _thickness;
                }
                DiagSvc.Log("texture", $"kind={captured}");
                SelectTool(ToolKind.Pen, keepPopover: true);
                UpdatePenTypeButtons();
                ScheduleInkSave();
            };
            _textureButtons.Add((button, kind));
            TexturePanel.Children.Add(button);
        }
        var plus = new Button
        {
            Style = (Style)Application.Current.Resources["LabelButton"],
            Content = "+", FontSize = 20, MinHeight = 40,
            Margin = new Thickness(2),
            ToolTip = "More patterns — cycles texture"
        };
        plus.Click += (_, _) =>
        {
            var kinds = Enum.GetValues<TextureKind>();
            _textureKind = kinds[((int)_textureKind + 1) % kinds.Length];
            _penType = PenType.Texture;
            if (Canvas != null)
            {
                Canvas.CurrentTextureKind = _textureKind;
                Canvas.CurrentPenType = PenType.Texture;
            }
            SelectTool(ToolKind.Pen, keepPopover: true);
            UpdatePenTypeButtons();
            ScheduleInkSave();
        };
        TexturePanel.Children.Add(plus);
    }

    private System.Windows.Controls.Canvas MakeTextureSample(TextureKind kind)
    {
        // Trial24: pattern must READ at a glance - big clear
        // marks on a light card, each kind visibly different,
        // no solid black line underneath.
        var canvas = new System.Windows.Controls.Canvas
            { Width = 76, Height = 36, HorizontalAlignment =
              HorizontalAlignment.Center };
        var card = Rect(76, 36, new SolidColorBrush(
            Color.FromRgb(248, 250, 252)), 6);
        Place(canvas, card, 0, 0);
        var ink = BrushOf(_color);
        void Dot(double x, double y, double r) =>
            Place(canvas, new Ellipse { Width = r * 2, Height = r * 2,
                Fill = ink }, x - r, y - r);
        void Dash(double x, double y, double len, double ang, double w)
        {
            var line = new Line
            {
                X1 = x - Math.Cos(ang) * len / 2,
                Y1 = y - Math.Sin(ang) * len / 2,
                X2 = x + Math.Cos(ang) * len / 2,
                Y2 = y + Math.Sin(ang) * len / 2,
                Stroke = ink, StrokeThickness = w,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };
            Place(canvas, line, 0, 0);
        }
        switch (kind)
        {
            case TextureKind.Chalk: // coarse broken bites
                foreach (var (x, y, r) in new[] {
                    (10d,18d,4.5),(22d,12d,3.5),(34d,22d,5d),
                    (47d,13d,3.5),(59d,21d,4.5),(69d,15d,3d) })
                    Dot(x, y, r);
                break;
            case TextureKind.Canvas: // regular weave rows
                for (int row = 0; row < 3; row++)
                    for (int col = 0; col < 6; col++)
                        Dot(9 + col * 12, 9 + row * 9, 2.4);
                break;
            case TextureKind.Rough: // angular dashes
                foreach (var (x, y, a) in new[] {
                    (11d,18d,-0.5),(24d,13d,0.4),(37d,22d,-0.3),
                    (50d,13d,0.6),(63d,20d,-0.4) })
                    Dash(x, y, 11, a, 3.2);
                break;
            case TextureKind.Dots: // big clear dots
                foreach (var x in new[] { 12d, 28d, 44d, 60d })
                    Dot(x, 18, 5.5);
                break;
            default: // Grain: fine dense dots
                for (int i = 0; i < 14; i++)
                    Dot(7 + i * 5, 18 + ((i * 7) % 13) - 6, 1.9);
                break;
        }
        return canvas;
    }
    internal static System.Windows.Controls.Canvas MakeScreenIcon() =>
        ToolIconFactory.MakeScreenIcon();

    internal static System.Windows.Controls.Canvas MakeGlossyToolIcon(string tool) =>
        ToolIconFactory.MakeGlossyToolIcon(tool);

    private static System.Windows.Controls.Canvas IconCanvas() =>
        ToolIconFactory.IconCanvas();
    private static Brush Gloss(string key, Color top, Color bottom) =>
        ToolIconFactory.Gloss(key, top, bottom);
    private static Brush Solid(string hex) => ToolIconFactory.Solid(hex);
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
        if (DuplicateSelectionBtn != null)
            DuplicateSelectionBtn.Content = MakeGlossyToolIcon("Duplicate");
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
            PenType.Brush => "Paintbrush",
            PenType.Marker => "Marker",
            PenType.Hard => "Hard-tipped pen",
            PenType.Bamboo => "Chinese brush",
            PenType.Texture => "Texture pen: " + _textureKind,
            PenType.Magic => "Stamp pen",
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
            ShapeKind.Polyline => "Rubber band",
            ShapeKind.DottedRubberBand => "Dotted rubber band",
            ShapeKind.DottedLine => "Dotted line",
            ShapeKind.Curve => "Curve",
            ShapeKind.Table => "Table",
            ShapeKind.Polygon => "Polygon",
            ShapeKind.Benzene => "Benzene",
            ShapeKind.FillRegion => "Fill bucket",
            ShapeKind.Subject => _subjectShapeId ?? "Subject shape",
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
            DiagSvc.Artefact(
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
            DiagSvc.Artefact(
                ToolArtefact.ToolbarIconSubtype, "highlighter=" + hlKey);
        }
        string erKey = ToolbarIconModule.EraserIcon(_eraserMode);
        if (erKey != _eraserSubtypeSig && EraserBtn != null)
        {
            _eraserSubtypeSig = erKey;
            EraserBtn.Content = MakeExactPickerIcon(erKey);
            EraserBtn.ToolTip = "Eraser: " + _eraserMode +
                " (E) — click again for eraser options";
            DiagSvc.Artefact(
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
            DiagSvc.Artefact(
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
            DiagSvc.Artefact(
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
        SetPickerButtonActive(_penTrayHighlighterButton,
                              _tool == ToolKind.Highlighter);
        SetPickerButtonActive(_penTrayLaserButton,
                              _tool == ToolKind.Laser);
        foreach (var (button, kind) in _textureButtons)
            SetPickerButtonActive(button,
                kind == _textureKind && _penType == PenType.Texture
                && _tool == ToolKind.Pen);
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
        if (tool == ToolKind.Eraser && !EraserModuleEnabled)
            return;
        var plan = DockSvc.DecideToolTap(
            _tool, tool, Canvas?.ActiveGeoTool ?? GeoToolKind.None,
            _toolUiSynced, keepPopover: false,
            hasActiveSelection: Canvas?.HasSelection == true
                && (Canvas.SelectionBarArmed
                    || _tool is ToolKind.Select or ToolKind.Lasso));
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
                _colourContext = tool;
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

    // Trial15 hard constraint: grouped-popover / tab switches
    // release any sticky modal capture first.
    internal void ReleaseStickyCapture()
    {
        System.Windows.Input.Mouse.Captured?.ReleaseMouseCapture();
        Canvas?.ForceReleaseGeometryCapture("GroupedSwitch");
    }
    private void PenPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && PenThickSlider != null
            && double.TryParse(b.Tag?.ToString(), out var v))
            PenThickSlider.Value = v;
    }
    private void ShapesGeometry_Click(object sender, RoutedEventArgs e)
    { ReleaseStickyCapture(); Geometry_Click(sender, e); }
    private void ShapesText_Click(object sender, RoutedEventArgs e)
    { ReleaseStickyCapture(); SelectTool(ToolKind.Text); }
    private void ShapesFill_Click(object sender, RoutedEventArgs e)
    {
        ReleaseStickyCapture();
        _shape = ShapeKind.FillRegion;
        _intelligentShapes = false;
        if (Canvas != null)
        {
            Canvas.CurrentShape = ShapeKind.FillRegion;
            Canvas.IntelligentShapes = false;
        }
        if (FillPop != null) FillPop.Visibility = Visibility.Visible;
        UpdateShapeButtons();
    }
    private void SelectTool(ToolKind tool, bool keepPopover = false)
    {
        // Audit fix: eraser module gate at the one entry
        // point — toolbar, keyboard E, radial, popover mode
        // picks all land here. Built-in default enabled, so
        // this only bites when the teacher disabled Eraser
        // in Settings.
        if (tool == ToolKind.Eraser && !EraserModuleEnabled)
        {
            DiagSvc.Log("plugin",
                "eraser select blocked: module disabled");
            return;
        }
        // Fast path (perf trial): re-selecting the active tool
        // with no popover intent changes nothing; skip the whole
        // UI sync so repeated taps/keys never queue layout work
        // ahead of the next stroke. First call always syncs.
        // Explicit tool choice vs geometry instrument: modal
        // compass/divider always go away (they own every canvas
        // press, so keeping them silences the pen — v1.0.11 board
        // diagnostics); set square / drafter stay for ink/shape
        // tools so strokes snap along their edges.
        var plan = DockSvc.DecideToolTap(
            _tool, tool, Canvas?.ActiveGeoTool ?? GeoToolKind.None,
            _toolUiSynced, keepPopover,
            hasActiveSelection: Canvas?.HasSelection == true
                && (Canvas.SelectionBarArmed
                    || _tool is ToolKind.Select or ToolKind.Lasso));
        bool dismissGeo = Canvas != null && plan.DismissGeometry;
        if (plan.IsNoOp &&
            PerfPolicy.ToolSelectIsNoOp(tool == _tool, keepPopover))
            return;
        DiagSvc.Artefact(ToolArtefact.ToolTransition,
            $"{_tool}->{tool} geo={Canvas?.ActiveGeoTool} dismissGeo={dismissGeo} clearSel={plan.ClearSelection}");
        DiagSvc.Log("tool", $"select {tool} geo={Canvas?.ActiveGeoTool}");
        _tool = tool;
        DisarmEyedropper();
        if (dismissGeo && Canvas != null)
        {
            DiagSvc.Artefact(ToolArtefact.GeometryDismissed,
                $"{Canvas.ActiveGeoTool} on explicit {tool} select");
            DiagSvc.Info("Geometry",
                $"dismissed {Canvas.ActiveGeoTool} on explicit {tool} select");
            Canvas.ForceReleaseGeometryCapture(
                GeometryEscapeReason.OtherTool.ToString());
            Canvas.SetGeoTool(GeoToolKind.None);
            DiagSvc.Artefact(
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
        ToolIconFactory.ThemeBrush(key);

    internal static void SetToolButtonActive(Button? button, bool active,
        bool dockRise = false) =>
        ToolIconFactory.SetToolButtonActive(button, active, dockRise,
            SetDockBaseScale);

    internal static void SetPickerButtonActive(Button? button, bool active) =>
        ToolIconFactory.SetPickerButtonActive(button, active,
            SetDockBaseScale);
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
        if (!EraserModuleEnabled) return;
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
        if (!EraserModuleEnabled) return;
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
        if (FillPop is { Visibility: Visibility.Visible }) FillPop.Visibility = Visibility.Collapsed;
        if (RadialCanvas is { Visibility: Visibility.Visible }) RadialCanvas.Visibility = Visibility.Collapsed;
        if (PageColourPop is { Visibility: Visibility.Visible }) PageColourPop.Visibility = Visibility.Collapsed;
        if (SettingsOverlay is { Visibility: Visibility.Visible }) SettingsOverlay.Visibility = Visibility.Collapsed;
        // Stale leftovers: overlays/labels that stayed visible
        // after a menu/option press brought the old one back.
        if (AboutOverlay is { Visibility: Visibility.Visible }) AboutOverlay.Visibility = Visibility.Collapsed;
        if (GoToOverlay is { Visibility: Visibility.Visible }) GoToOverlay.Visibility = Visibility.Collapsed;
        if (DockLabel is { Visibility: Visibility.Visible }) { DockLabel.Visibility = Visibility.Collapsed; DockLabel.Opacity = 0; }
        EndDockHover();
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

    /// <summary>Class Type select in Shapes: General keeps the
    /// existing grid untouched; a subject lazy-loads its pack DLL
    /// and shows only that subject's shapes (mini vector preview
    /// + name, big touch target).</summary>
    private void BuildClassTypePanel()
    {
        foreach (var type in Enum.GetValues<ClassType>())
        {
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["LabelButton"],
                Content = type.ToString(),
                MinHeight = 44,
                Margin = new Thickness(3),
                FontSize = 12.5,
                ToolTip = type == ClassType.General
                    ? "General shapes (existing)"
                    : type + " class shapes"
            };
            var captured = type;
            button.Click += (_, _) => SetClassType(captured);
            _classTypeButtons.Add((button, type));
            ClassTypePanel?.Children.Add(button);
        }
        UpdateClassTypeButtons();
    }

    private void SetClassType(ClassType type)
    {
        _classType = type;
        if (SubjectShapePanel != null)
            SubjectShapePanel.Children.Clear();
        _subjectShapeButtons.Clear();
        bool subject = SubjectShapePolicy.ShouldLoad(type);
        if (SubjectShapeBorder != null)
            SubjectShapeBorder.Visibility = subject
                ? Visibility.Visible : Visibility.Collapsed;
        if (subject)
        {
            foreach (var info in SubjectSvc.List(type))
            {
                var button = new Button
                {
                    Style = (Style)Application.Current
                        .Resources["LabelButton"],
                    Content = MakeSubjectShapePreview(info),
                    MinHeight = 62,
                    Margin = new Thickness(3),
                    ToolTip = info.Name + " — drag the box on the page"
                };
                var captured = info;
                button.Click += (_, _) =>
                {
                    _shape = ShapeKind.Subject;
                    _subjectShapeId = captured.Id;
                    _intelligentShapes = false;
                    if (Canvas != null)
                    {
                        Canvas.CurrentShape = ShapeKind.Subject;
                        Canvas.CurrentSubjectShapeId = captured.Id;
                        Canvas.IntelligentShapes = false;
                    }
                    SelectTool(ToolKind.Shapes, keepPopover: true);
                    UpdateShapeButtons();
                };
                _subjectShapeButtons.Add((button, info.Id));
                SubjectShapePanel?.Children.Add(button);
            }
            DiagSvc.Artefact(
                ToolArtefact.SubjectShapesLoaded,
                $"class={type} shapes={_subjectShapeButtons.Count} dllLoaded={SubjectSvc.IsLoaded}");
        }
        UpdateClassTypeButtons();
        UpdateShapeButtons();
    }

    private FrameworkElement MakeSubjectShapePreview(
        SubjectShapeInfo info)
    {
        var panel = new StackPanel();
        // Real 3D icon preview (Fluent Emoji, MIT); vector
        // preview below is the fallback.
        var icon = Services.SubjectIconImage.For(info.Id);
        if (icon != null)
        {
            panel.Children.Add(new System.Windows.Controls.Image
            {
                Source = icon, Width = 44, Height = 44,
                HorizontalAlignment = HorizontalAlignment.Center,
                Stretch = Stretch.Uniform
            });
            panel.Children.Add(new TextBlock
            {
                Text = info.Name, FontSize = 10.5,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, MaxWidth = 76
            });
            return panel;
        }
        var canvas = new System.Windows.Controls.Canvas
        {
            Width = 40, Height = 40,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var prims = SubjectSvc.Primitives(info.Id);
        foreach (var prim in prims)
        {
            if (prim.Points.Count < 2) continue;
            var (sr, sg, sb) = SubjectShapePolicy.ShadeRgb(
                37, 99, 235, prim.Shade);
            var brush = new SolidColorBrush(
                Color.FromRgb(sr, sg, sb));
            brush.Freeze();
            if (prim.Closed && prim.Points.Count >= 3)
            {
                var poly = new System.Windows.Shapes.Polygon
                {
                    Fill = brush,
                    Stroke = Brushes.White,
                    StrokeThickness = 0.7
                };
                foreach (var p in prim.Points)
                    poly.Points.Add(new Point(
                        20 + p.X * 18, 20 + p.Y * 18));
                canvas.Children.Add(poly);
            }
            else
            {
                var line = new System.Windows.Shapes.Polyline
                {
                    Stroke = brush,
                    StrokeThickness = 1.8,
                    StrokeLineJoin = PenLineJoin.Round
                };
                foreach (var p in prim.Points)
                    line.Points.Add(new Point(
                        20 + p.X * 18, 20 + p.Y * 18));
                canvas.Children.Add(line);
            }
        }
        panel.Children.Add(canvas);
        panel.Children.Add(new TextBlock
        {
            Text = info.Name,
            FontSize = 10.5,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 76
        });
        return panel;
    }

    private void UpdateClassTypeButtons()
    {
        foreach (var (button, type) in _classTypeButtons)
            SetPickerButtonActive(button, type == _classType);
        foreach (var (button, id) in _subjectShapeButtons)
            SetPickerButtonActive(button,
                !_intelligentShapes &&
                _shape == ShapeKind.Subject &&
                id == _subjectShapeId);
    }

    private void UpdateShapeButtons()
    {
        UpdateShapesPasteButton();
        foreach (var (button, kind) in _shapeButtons)
            SetPickerButtonActive(button,
                !_intelligentShapes && kind == _shape);
        SetPickerButtonActive(_intelligentCellButton,
                              _intelligentShapes);
        UpdateClassTypeButtons();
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
        _recentColors = SettingsSvc.LoadRecentColors();
        RebuildRecentColors();
        foreach (var wheel in Wheels)
        {
            var capturedWheel = wheel;
            wheel.ColorPicked += hex =>
            {
                _colourContext =
                    capturedWheel == ShapeColorWheelControl
                        ? ToolKind.Shapes
                        : capturedWheel == HlColorWheelControl
                            ? ToolKind.Highlighter : ToolKind.Pen;
                ApplyInkColor(hex, pushRecent: false,
                              editSlot: true, liveGesture: true);
            };
        }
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
                               bool liveGesture = false,
                               bool recolourSelection = true)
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
        if (_colourContext == ToolKind.Highlighter)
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
        if (Canvas != null && recolourSelection)
        {
            Canvas.PreviewSelectionStyle(
                Canvas.PenModule.ColourGesture, parsed, null,
                colourContext: _colourContext);
            _pendingColourCommit = true;
            _pendingColourCoalesce = liveGesture;
            if (liveGesture) ScheduleThicknessCommit();
            else FlushThicknessCommit();
        }
        if (pushRecent)
        {
            _recentColors = ColorMath.PushRecent(_recentColors, parsed);
            SettingsSvc.SaveRecentColors(_recentColors);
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
        if (Canvas == null) return;
        var target = ClassifyGeometryPressTarget(source);
        // Toolbar press always wins over stale canvas
        // capture/owner (lost lift trapped toolbar taps).
        if (target != GeometryPressTarget.Canvas)
            Canvas.ReleaseStaleCaptureForToolbarPress(
                target == GeometryPressTarget.ToolbarOrPopover);
        if (!GeometryToolPolicy.IsSticky(Canvas.ActiveGeoTool))
            return;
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
            if (name is "Toolbar" or "ToolbarGlass" or "ToolbarContent"
                or "ToolbarPill" or "ShapesPop" or "GeometryPop" or "PenPop"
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
            DiagSvc.Artefact(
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
            AboutVersionText.Text = $"Version {UpdateSvc.CurrentVersion}";
        // Live tier read: verifies the GPU is actually in use.
        if (AboutGraphicsText != null)
            AboutGraphicsText.Text = GraphicsSvc.Label +
                "\n" + _frameTelemetry.Describe();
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
            DiagSvc.Artefact(
                ToolArtefact.BubbleControlTapped, "main toolbar bubble");
            CollapseToolbar();
        }
    }
}
