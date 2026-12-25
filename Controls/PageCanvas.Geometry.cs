using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

/// <summary>
/// Geometry-box overlays: compass (draws real ink arcs/circles), divider
/// (measure / lock / transfer equal lengths), 45° and 60°/30° set squares
/// and a parallel drafter. Overlays themselves are never exported or
/// saved; only compass-drawn arcs and divider tick marks become ink
/// (undoable like any stroke). Pen strokes snap along set-square and
/// drafter edges. One instrument at a time; Esc or tool switch dismisses.
///
/// Compass/divider (AhsAn's smartboard feedback): STICKY instruments.
/// Release after a use re-arms the same instrument for repeated use;
/// it never auto-switches to Intelligent Shapes or another tool.
/// The drawn circle/arc stays selected for colour/thickness edits.
/// Only tapping the same instrument again, Esc/right-click cancel
/// (compass), or explicitly choosing another tool/shape unselects it.
/// A plain click on the compass centre arms the two-step sweep.
/// </summary>
public sealed partial class PageCanvas
{
    public GeoToolKind ActiveGeoTool { get; private set; } = GeoToolKind.None;

    // Touch contact that grabbed the instrument itself (body/handle,
    // or a modal compass/divider press). Its moves/ups drive the
    // geometry drag; promoted mouse duplicates must not restart it.
    private int? _geoTouchId;
    private int? _geoStylusId;
    private bool _geoMouseOwned;
    private DispatcherTimer? _geometryCaptureWatchdog;
    // When/where the current owner claimed the instrument, so a
    // same-press duplicate flavour is never mistaken for a stale
    // owner (GeometryCapturePolicy.OwnerIsStale).
    private DateTime _geoOwnerPressUtc = DateTime.MinValue;
    private bool _geometryRepaintScheduled;

    /// <summary>One board press arrives as several flavours (touch +
    /// finger-as-stylus + promoted mouse, in any order). The FIRST
    /// flavour owns the instrument drag; every duplicate must be
    /// swallowed. Regression: touch/stylus owned the compass, then
    /// the promoted mouse duplicate fell through to the Shapes tool
    /// and intelligent-shape freehand wrote alongside the compass
    /// (and a stylus duplicate after a mouse press restarted the
    /// compass centre under the finger, so it could not be resized).</summary>
    private bool GeoPressOwned =>
        _geoTouchId != null || _geoStylusId != null
        || _geoMouseOwned || _geoDrag != GeoDrag.None;

    /// <summary>True when this press belongs to the instrument, not
    /// ink: modal compass/divider own every press, set square /
    /// drafter own only their body and rotate handle. Everywhere
    /// else the pen writes (snapping to an edge when near one) —
    /// an edge instrument must never silence the whole page.</summary>
    private bool GeometryBlocksInkAt(Point pos)
    {
        bool onInstrument = ActiveGeoTool switch
        {
            GeoToolKind.SetSquare45 or GeoToolKind.SetSquare60 =>
                (pos - SetSquareRotateHandle()).Length <= 30
                || InsideSetSquare(pos, excludeHole: true),
            GeoToolKind.Drafter =>
                (pos - DrafterRotateHandle()).Length <= 30
                || InsideDrafter(pos),
            _ => false,
        };
        return GeometryToolPolicy.BlocksInkAt(ActiveGeoTool, onInstrument);
    }

    private bool GeometryAllowsInkAt(Point pos) =>
        !GeometryBlocksInkAt(pos);
    public event Action? GeoToolChanged;

    /// <summary>One compass use ended: true = ink drawn. The compass
    /// remains selected/re-armed; MainWindow must not switch tools.</summary>
    public event Action<bool>? CompassUseEnded;

    /// <summary>Explicit Esc/right-click compass cancel. Only this
    /// path (or unselect/other-tool choice) returns to prior tool.</summary>
    public event Action? CompassCancelled;

    /// <summary>Explicit Esc dismissal of sticky divider (compass has
    /// its own cancel event above).</summary>
    public event Action? StickyGeometryDismissed;

    /// <summary>Divider distance lock: B keeps its distance from A and
    /// clicks stamp equal-length tick marks.</summary>
    public bool DividerLocked { get; private set; }

    private enum GeoDrag
    {
        None, CompassCentre, CompassSweep, CompassMoveCentre, DividerPlace, DividerMoveA, DividerMoveB,
        OverlayMove, OverlayRotate
    }

    private GeoDrag _geoDrag = GeoDrag.None;
    private Point _geoGrabOffset;

    // Compass (page coordinates)
    private Point? _compassCentre;
    private double _compassRadiusPt;
    private double _sweepStartAngle;
    private double _sweepAccumulated;
    private double _sweepPrevAngle;
    private Point _geoCursorScreen;
    /// <summary>Centre placed by a plain click; next press sweeps.</summary>
    private bool _compassArmed;
    private bool _compassRadiusLocked;
    private bool _compassSweepStarted;
    private double _compassDragDip;
    private Point _geoPressScreen;
    private double _geoDragDip;

    // Divider (page coordinates)
    private Point? _dividerA;
    private Point? _dividerB;
    private double _dividerLockedPt;

    // Set squares / drafter (screen DIP, like the ruler)
    private Point _setSquareCenter = new(420, 340);
    private double _setSquareAngleDeg;
    private Point _drafterCenter = new(460, 340);
    private double _drafterAngleDeg;
    private const double DrafterLength = 430;
    private const double DrafterGap = 78;   // perpendicular distance between rulers
    private const double DrafterWidth = 30;

    private double SetSquareLongLeg => ActiveGeoTool == GeoToolKind.SetSquare45 ? 300 : 350;
    private bool SetSquareIs45 => ActiveGeoTool == GeoToolKind.SetSquare45;

    /// <summary>Shows an instrument (or hides it when toggled again).</summary>
    public void ToggleGeoTool(GeoToolKind kind)
    {
        SetGeoTool(ActiveGeoTool == kind ? GeoToolKind.None : kind);
    }

    public void SetGeoTool(GeoToolKind kind)
    {
        // No-op when unchanged: SelectTool calls SetGeoTool(None)
        // on every Pointer/Eraser/Select/Laser switch, and the
        // unconditional InvalidateVisual repainted the whole
        // canvas (tool-dependent switch lag). Re-arming an
        // instrument goes through ToggleGeoTool (kind differs).
        // Exception: deselecting (None) ALWAYS releases capture,
        // even when already None — a capture stranded by a missed
        // lift must never survive an explicit deselect/tab/tool
        // switch and keep stealing toolbar/tab taps.
        if (kind == ActiveGeoTool)
        {
            if (kind == GeoToolKind.None)
                ForceReleaseGeometryCapture("SetGeoToolNone");
            return;
        }
        // Any instrument change frees the previous press's
        // capture/owners before the new state is armed.
        ForceReleaseGeometryCapture($"SetGeoTool:{kind}");
        var previousGeo = ActiveGeoTool;
        ActiveGeoTool = kind;
        GeometryModule.Set(kind);
        if (GeometryToolPolicy.IsSticky(kind))
            StartGeometryCaptureWatchdog();
        else
            _geometryCaptureWatchdog?.Stop();
        _geoDrag = GeoDrag.None;
        _geoTouchId = null;
        _geoStylusId = null;
        _geoMouseOwned = false;
        if (kind == GeoToolKind.None)
        {
            _compassCentre = null;
            _compassArmed = false;
            _dividerA = null;
            _dividerB = null;
        }
        else if (ActualWidth > 0)
        {
            // Every instrument visible immediately at screen
            // centre on pick (board report: compass/divider
            // silently active but nothing on screen, pen dead).
            var mid = new Point(ActualWidth / 2, ActualHeight / 2);
            _geoCursorScreen = mid + new Vector(90, 60);
            if (kind == GeoToolKind.Compass)
            {
                _compassCentre = ScreenToPage(mid);
                // Armed: drag from the pencil sweeps, grab hub
                // moves centre, press elsewhere re-centres+sweeps.
                _compassArmed = true;
                _compassRadiusPt = 0;
                _sweepAccumulated = 0;
            }
            else if (kind == GeoToolKind.Divider)
            {
                _dividerA = ScreenToPage(mid + new Vector(-70, 0));
                _dividerB = ScreenToPage(mid + new Vector(70, 0));
            }
            _setSquareCenter = mid + new Vector(-60, 40);
            _drafterCenter = mid;
        }
        DiagnosticsLog.Artefact(ToolArtefact.GeometrySelected,
            $"{previousGeo}->{kind}");
        DiagnosticsLog.Log("geometry", $"geo={kind} centre={_compassCentre} dividerA={_dividerA} size={ActualWidth:0}x{ActualHeight:0}");
        InvalidateVisual();
        GeoToolChanged?.Invoke();
    }

    /// <summary>Force-release every capture flavour held by the
    /// canvas and clear geometry ownership. Returns true when a
    /// capture/owner was actually stale. This is the watchdog
    /// escape hatch: stale capture routes later toolbar/tab taps
    /// to the canvas, which feels like compass/divider trapping
    /// the whole UI.</summary>
    public bool ForceReleaseGeometryCapture(string reason)
    {
        bool geoOwner = _geoTouchId != null || _geoStylusId != null
            || _geoMouseOwned || _geoDrag != GeoDrag.None;
        // Never steal capture from a live non-geometry drag (select
        // unfinished root): finish select first, else leave it.
        if (!geoOwner && _drag is DragMode.SelectRect or DragMode.SelectLasso)
            EndSelectDrag();
        else if (!geoOwner && _drag != DragMode.None
                 && reason != "ActivateTab")
            return false;
        bool held = IsMouseCaptured
            || ReferenceEquals(Mouse.Captured, this)
            || TouchesCaptured.Any()
            || ReferenceEquals(Stylus.Captured, this)
            || _geoTouchId != null || _geoStylusId != null
            || _geoMouseOwned;
        if (!held) return false;
        _geoDrag = GeoDrag.None;
        _geoTouchId = null;
        _geoStylusId = null;
        _geoMouseOwned = false;
        if (IsMouseCaptured || ReferenceEquals(Mouse.Captured, this))
        {
            _releasingCapture = true;
            ReleaseMouseCapture();
            _releasingCapture = false;
        }
        foreach (var touch in TouchesCaptured.ToList())
            touch.Capture(null);
        if (ReferenceEquals(Stylus.Captured, this))
            Stylus.Capture(null);
        DiagnosticsLog.ArtefactCount(
            ToolArtefact.GeometryCaptureReleased);
        if (reason == GeometryEscapeReason.CaptureWatchdog.ToString())
            DiagnosticsLog.Artefact(ToolArtefact.CaptureWatchdogReleased,
                $"reason={reason} geo={ActiveGeoTool}");
        else
            DiagnosticsLog.Artefact(ToolArtefact.GeometryCaptureReleased,
                $"reason={reason} geo={ActiveGeoTool}");
        return true;
    }

    /// <summary>Stale geometry owner (lift event lost / board
    /// changed the contact id): a fresh press with no drag
    /// running reclaims the instrument. Called from stylus,
    /// touch AND mouse down — previously only stylus cleared
    /// it, so a lost touch/mouse lift left GeoPressOwned true
    /// forever on the low-end board. A same-press duplicate
    /// flavour (near, within the window) is not stale and the
    /// owner survives, so e.g. a divider tick never stamps
    /// twice. Returns true when an owner was cleared.</summary>
    private bool ClearStaleGeoOwner(Point pos, string flavour)
    {
        bool ownerHeld = _geoTouchId != null || _geoStylusId != null
            || _geoMouseOwned;
        double ms = _geoOwnerPressUtc == DateTime.MinValue
            ? double.MaxValue
            : (DateTime.UtcNow - _geoOwnerPressUtc).TotalMilliseconds;
        double dist = (pos - _geoPressScreen).Length;
        if (!GeometryCapturePolicy.OwnerIsStale(
                _geoDrag != GeoDrag.None, ownerHeld, ms, dist))
            return false;
        _geoTouchId = null;
        _geoStylusId = null;
        _geoMouseOwned = false;
        DiagnosticsLog.Artefact(ToolArtefact.StaleGeoOwnerCleared,
            $"flavour={flavour} geo={ActiveGeoTool} ms={ms:0} dist={dist:0}");
        return true;
    }

    /// <summary>Geometry drag repaint, coalesced to one per
    /// rendered frame on weak/Tier-0 PCs: every move sample
    /// still updates radius/sweep/divider state, only the
    /// raster is frame-gated, so the live preview follows at
    /// frame rate instead of jamming the UI thread (which
    /// widened the missed-lift race on software rendering).
    /// Strong PCs repaint per sample as before.</summary>
    private void InvalidateGeometryDrag()
    {
        if (!GeometryCapturePolicy.CoalesceGeometryRepaint(
                GraphicsInfo.Tier, GraphicsInfo.Profile.IsWeak))
        {
            InvalidateVisual();
            return;
        }
        if (_geometryRepaintScheduled)
        {
            DiagnosticsLog.ArtefactCount(
                ToolArtefact.GeometryRepaintCoalesced);
            return;
        }
        _geometryRepaintScheduled = true;
        CompositionTarget.Rendering += GeometryRepaintOnce;
    }

    private void GeometryRepaintOnce(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= GeometryRepaintOnce;
        _geometryRepaintScheduled = false;
        InvalidateVisual();
    }

    /// <summary>Press/lift endpoints paint immediately, never
    /// wait for the coalesced frame.</summary>
    private void FlushGeometryRepaint()
    {
        if (_geometryRepaintScheduled)
        {
            CompositionTarget.Rendering -= GeometryRepaintOnce;
            _geometryRepaintScheduled = false;
        }
        InvalidateVisual();
    }

    private void StartGeometryCaptureWatchdog()
    {
        _geometryCaptureWatchdog ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _geometryCaptureWatchdog.Tick -= GeometryCaptureWatchdogTick;
        _geometryCaptureWatchdog.Tick += GeometryCaptureWatchdogTick;
        if (!_geometryCaptureWatchdog.IsEnabled)
            _geometryCaptureWatchdog.Start();
    }

    private void GeometryCaptureWatchdogTick(object? sender, EventArgs e)
    {
        if (!GeometryToolPolicy.IsSticky(ActiveGeoTool))
        {
            _geometryCaptureWatchdog?.Stop();
            return;
        }
        bool captureHeld = IsMouseCaptured
            || ReferenceEquals(Mouse.Captured, this)
            || TouchesCaptured.Any()
            || ReferenceEquals(Stylus.Captured, this);
        bool contactDown = Mouse.LeftButton == MouseButtonState.Pressed
            || _geoTouchId != null || _geoStylusId != null
            || _geoMouseOwned;
        bool ownerKnown = _geoTouchId != null || _geoStylusId != null
            || _geoMouseOwned;
        if (GeometryEscapeModule.CaptureIsStale(
                captureHeld, contactDown, _geoDrag != GeoDrag.None)
            || GeometryHardeningModule.DragIsStale(
                _geoDrag != GeoDrag.None, ownerKnown,
                captureHeld, contactDown))
            ForceReleaseGeometryCapture(
                GeometryEscapeReason.CaptureWatchdog.ToString());
    }

    /// <summary>Explicit escape from sticky compass/divider.
    /// Sticky survives repeated geometry use, never a toolbar,
    /// tab, page, other-tool, Esc or right-click exit.</summary>
    public bool EscapeStickyGeometry(GeometryEscapeReason reason)
    {
        if (!GeometryToolPolicy.IsSticky(ActiveGeoTool))
        {
            ForceReleaseGeometryCapture(reason.ToString());
            return false;
        }
        var was = ActiveGeoTool;
        ForceReleaseGeometryCapture(reason.ToString());
        SetGeoTool(GeoToolKind.None);
        DiagnosticsLog.Artefact(ToolArtefact.GeometryDeselected,
            $"{was} reason={reason}");
        DiagnosticsLog.Artefact(ToolArtefact.GeometryDismissed,
            $"{was} reason={reason}");
        StickyGeometryDismissed?.Invoke();
        return true;
    }

    public void SetDividerLocked(bool locked)
    {
        DividerLocked = locked;
        if (locked && _dividerA is { } a && _dividerB is { } b)
            _dividerLockedPt = GeometryHardeningModule.ClampDividerDistance(
                GeometryMath.Distance(a.X, a.Y, b.X, b.Y),
                PageSizePt.Width, PageSizePt.Height);
        InvalidateVisual();
        GeoToolChanged?.Invoke();
    }

    private bool DismissGeometryOverlays()
    {
        if (ActiveGeoTool == GeoToolKind.None) return false;
        if (GeometryToolPolicy.IsSticky(ActiveGeoTool))
            return EscapeStickyGeometry(GeometryEscapeReason.EscapeKey);
        ForceReleaseGeometryCapture(GeometryEscapeReason.EscapeKey.ToString());
        SetGeoTool(GeoToolKind.None);
        return true;
    }

    /// <summary>Esc / right-click while the compass is out: explicit
    /// cancel, no ink, compass unselects and previous tool returns.</summary>
    public bool CancelCompass()
    {
        if (ActiveGeoTool != GeoToolKind.Compass) return false;
        ForceReleaseGeometryCapture(GeometryEscapeReason.RightClick.ToString());
        SetGeoTool(GeoToolKind.None);
        DiagnosticsLog.Artefact(ToolArtefact.GeometryDeselected,
            $"Compass reason={GeometryEscapeReason.RightClick}");
        CompassCancelled?.Invoke();
        return true;
    }

    /// <summary>Right-click/Esc escape for divider too (compass
    /// had CancelCompass; divider had no equivalent exit).</summary>
    public bool CancelStickyGeometry(GeometryEscapeReason reason) =>
        EscapeStickyGeometry(reason);

    /// <summary>Compass gesture finished: ink (when usable) is already
    /// committed by the caller. STICKY: keep Compass active and re-arm
    /// at the same centre for immediate repeated use (hub drag moves
    /// the centre). Never switch to Intelligent/another tool here.</summary>
    private void CompleteCompassUse(bool completed)
    {
        _geoDrag = GeoDrag.None;
        _compassArmed = _compassCentre != null;
        _compassRadiusPt = 0;
        _compassRadiusLocked = false;
        _compassSweepStarted = false;
        _compassDragDip = 0;
        _sweepAccumulated = 0;
        DiagnosticsLog.Artefact(ToolArtefact.GeometryUseEnded,
            $"Compass ink={completed} sticky={ActiveGeoTool}");
        DiagnosticsLog.Log("geometry",
            $"compass use ended ink={completed} sticky={GeometryToolPolicy.StaysSelectedAfterUse(ActiveGeoTool)} geo={ActiveGeoTool}");
        InvalidateVisual();
        CompassUseEnded?.Invoke(completed);
    }

    // ----- Edge snapping -----

    private List<(Point A, Point B)> GeometrySnapSegments()
    {
        var segments = new List<(Point, Point)>();
        if (ActiveGeoTool is GeoToolKind.SetSquare45 or GeoToolKind.SetSquare60)
        {
            var (a, b, c) = SetSquareScreenVertices();
            segments.Add((a, b));
            segments.Add((b, c));
            segments.Add((c, a));
        }
        else if (ActiveGeoTool == GeoToolKind.Drafter)
        {
            foreach (double offset in new[] { -DrafterGap / 2, DrafterGap / 2 })
                foreach (double edge in new[] { -DrafterWidth / 2, DrafterWidth / 2 })
                    segments.Add((
                        DrafterToScreen(new Point(-DrafterLength / 2, offset + edge)),
                        DrafterToScreen(new Point(DrafterLength / 2, offset + edge))));
        }
        return segments;
    }

    private (Point A, Point B, Point C) SetSquareScreenVertices()
    {
        var (a, b, c) = GeometryMath.SetSquareVertices(SetSquareIs45, SetSquareLongLeg);
        Point Map((double X, double Y) p)
        {
            var (x, y) = GeometryMath.Transform(p.X, p.Y,
                _setSquareCenter.X, _setSquareCenter.Y, _setSquareAngleDeg);
            return new Point(x, y);
        }
        return (Map(a), Map(b), Map(c));
    }

    private Point DrafterToScreen(Point local)
    {
        var (x, y) = GeometryMath.Transform(local.X, local.Y,
            _drafterCenter.X, _drafterCenter.Y, _drafterAngleDeg);
        return new Point(x, y);
    }

    private Point SetSquareRotateHandle()
    {
        var (_, b, _) = SetSquareScreenVertices();
        var dir = b - _setSquareCenter;
        if (dir.Length < 1) dir = new Vector(1, 0);
        dir.Normalize();
        return b + dir * 24;
    }

    private Point DrafterRotateHandle() =>
        DrafterToScreen(new Point(DrafterLength / 2 + 24, 0));

    private bool InsideSetSquare(Point screen, bool excludeHole)
    {
        var local = GeometryMath.InverseTransform(screen.X, screen.Y,
            _setSquareCenter.X, _setSquareCenter.Y, _setSquareAngleDeg);
        var (a, b, c) = GeometryMath.SetSquareVertices(SetSquareIs45, SetSquareLongLeg);
        if (!GeometryMath.InsideTriangle(local.X, local.Y, a, b, c)) return false;
        if (excludeHole)
        {
            var hole = HoleVertices(a, b, c);
            if (GeometryMath.InsideTriangle(local.X, local.Y, hole.A, hole.B, hole.C))
                return false;
        }
        return true;
    }

    private static ((double X, double Y) A, (double X, double Y) B, (double X, double Y) C)
        HoleVertices((double X, double Y) a, (double X, double Y) b, (double X, double Y) c)
    {
        double cx = (a.X + b.X + c.X) / 3, cy = (a.Y + b.Y + c.Y) / 3;
        (double X, double Y) Shrink((double X, double Y) p) =>
            (cx + (p.X - cx) * 0.52, cy + (p.Y - cy) * 0.52);
        return (Shrink(a), Shrink(b), Shrink(c));
    }

    private bool InsideDrafter(Point screen)
    {
        var local = GeometryMath.InverseTransform(screen.X, screen.Y,
            _drafterCenter.X, _drafterCenter.Y, _drafterAngleDeg);
        if (Math.Abs(local.X) > DrafterLength / 2) return false;
        return Math.Abs(Math.Abs(local.Y) - DrafterGap / 2) <= DrafterWidth / 2;
    }

    // ----- Input -----

    private bool GeometryMouseDown(Point pos, double pressure)
    {
        _geoOwnerPressUtc = DateTime.UtcNow;
        _geoCursorScreen = pos;
        _geoPressScreen = pos;
        _geoDragDip = 0;
        switch (ActiveGeoTool)
        {
            case GeoToolKind.Compass:
            {
                DiagnosticsLog.Artefact(ToolArtefact.CompassClickDot,
                    $"tool={Tool} pos={pos.X:0},{pos.Y:0} armed={_compassArmed} centre={_compassCentre}");
                var page = ScreenToPage(pos);
                double pw = PageSizePt.Width, ph = PageSizePt.Height;
                bool centreSane = _compassCentre is { } cc
                    && GeometryHardeningModule.CentreIsSane(
                        cc.X, cc.Y, pw, ph);
                bool onHub = _compassCentre is { } hc
                    && (pos - PageToScreen(hc.X, hc.Y)).Length <= 40;
                double pressRadius = _compassCentre is { } rc
                    ? GeometryMath.Distance(rc.X, rc.Y, page.X, page.Y)
                    : 0;
                var pressKind = GeometryHardeningModule.ClassifyArmedPress(
                    _compassArmed, centreSane, onHub, pressRadius, pw, ph);
                if (pressKind == CompassPressKind.MoveCentre
                    && _compassCentre is { } armedCentre)
                {
                    _geoDrag = GeoDrag.CompassMoveCentre;
                    _geoGrabOffset = new Point(page.X - armedCentre.X,
                                               page.Y - armedCentre.Y);
                }
                else if (pressKind == CompassPressKind.Sweep
                         && _compassCentre is { } sweepCentre)
                {
                    _compassRadiusPt = Math.Max(CompassGesture.MinRadiusPt,
                        GeometryHardeningModule.ClampRadius(
                            pressRadius, pw, ph));
                    _sweepStartAngle = Math.Atan2(page.Y - sweepCentre.Y, page.X - sweepCentre.X);
                    _sweepPrevAngle = _sweepStartAngle;
                    _sweepAccumulated = 0;
                    _compassDragDip = 0;
                    _geoDrag = GeoDrag.CompassSweep;
                }
                else
                {
                    // Fresh centre, or stale-centre/huge-radius
                    // recovery: press becomes the new centre, drag
                    // sweeps, plain click arms. Never a giant arc
                    // from a centre the teacher cannot see.
                    if (_compassArmed && _compassCentre != null)
                    {
                        DiagnosticsLog.Artefact(
                            ToolArtefact.GeometryRadiusRejected,
                            $"centre={_compassCentre} radiusPt={pressRadius:0.0} maxPt={GeometryHardeningModule.MaxRadiusPt(pw, ph):0.0}");
                        DiagnosticsLog.Artefact(
                            ToolArtefact.GeometryRecentred,
                            $"page={page.X:0},{page.Y:0}");
                    }
                    _compassCentre = page;
                    _compassArmed = false;
                    _compassRadiusPt = 0;
                    _compassRadiusLocked = false;
                    _compassSweepStarted = false;
                    _compassDragDip = 0;
                    _sweepAccumulated = 0;
                    _geoDrag = GeoDrag.CompassCentre;
                }
                InvalidateVisual();
                return true;
            }
            case GeoToolKind.Divider:
            {
                DiagnosticsLog.Artefact(ToolArtefact.DividerClickDot,
                    $"tool={Tool} pos={pos.X:0},{pos.Y:0} locked={DividerLocked} a={_dividerA} b={_dividerB}");
                var page = ScreenToPage(pos);
                if (_dividerA is { } sa && _dividerB is { } sb
                    && !GeometryHardeningModule.DividerPointsSane(
                        sa.X, sa.Y, sb.X, sb.Y,
                        PageSizePt.Width, PageSizePt.Height))
                {
                    DiagnosticsLog.Artefact(
                        ToolArtefact.GeometryRadiusRejected,
                        $"divider a={sa} b={sb}");
                    _dividerA = null;
                    _dividerB = null;
                    DividerLocked = false;
                    _dividerLockedPt = 0;
                }
                if (_dividerA is { } a && _dividerB is { } b)
                {
                    if ((pos - PageToScreen(a.X, a.Y)).Length <= 34)
                    {
                        _geoDrag = GeoDrag.DividerMoveA;
                        _geoGrabOffset = new Point(page.X - a.X, page.Y - a.Y);
                        return true;
                    }
                    if ((pos - PageToScreen(b.X, b.Y)).Length <= 34)
                    {
                        _geoDrag = GeoDrag.DividerMoveB;
                        return true;
                    }
                    if (DividerLocked)
                    {
                        StampDividerTickLogged(page);
                        return true;
                    }
                }
                _dividerA = page;
                _dividerB = page;
                _geoDrag = GeoDrag.DividerPlace;
                InvalidateVisual();
                return true;
            }
            case GeoToolKind.SetSquare45:
            case GeoToolKind.SetSquare60:
                if ((pos - SetSquareRotateHandle()).Length <= 30)
                {
                    _geoDrag = GeoDrag.OverlayRotate;
                    return true;
                }
                if (InsideSetSquare(pos, excludeHole: true))
                {
                    _geoDrag = GeoDrag.OverlayMove;
                    _geoGrabOffset = new Point(pos.X - _setSquareCenter.X,
                                               pos.Y - _setSquareCenter.Y);
                    return true;
                }
                return false; // pen draws (with edge snap) elsewhere / through the hole
            case GeoToolKind.Drafter:
                if ((pos - DrafterRotateHandle()).Length <= 30)
                {
                    _geoDrag = GeoDrag.OverlayRotate;
                    return true;
                }
                if (InsideDrafter(pos))
                {
                    _geoDrag = GeoDrag.OverlayMove;
                    _geoGrabOffset = new Point(pos.X - _drafterCenter.X,
                                               pos.Y - _drafterCenter.Y);
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private bool GeometryMouseMove(Point pos, bool leftPressed)
    {
        _geoCursorScreen = pos;
        if (_geoDrag == GeoDrag.None)
            return false; // no hover guideline before dragging
        if (!leftPressed) return false;
        _geoDragDip = Math.Max(_geoDragDip,
            (pos - _geoPressScreen).Length);
        _compassDragDip = Math.Max(_compassDragDip, _geoDragDip);
        var page = ScreenToPage(pos);
        if (_geoDrag is GeoDrag.CompassCentre or GeoDrag.CompassSweep)
            DiagnosticsLog.ArtefactCount(ToolArtefact.CompassDragLine);
        else if (_geoDrag is GeoDrag.DividerPlace
                 or GeoDrag.DividerMoveA or GeoDrag.DividerMoveB)
            DiagnosticsLog.ArtefactCount(ToolArtefact.DividerDragLine);
        switch (_geoDrag)
        {
            case GeoDrag.CompassMoveCentre:
                _compassCentre = new Point(page.X - _geoGrabOffset.X,
                                           page.Y - _geoGrabOffset.Y);
                break;
            case GeoDrag.CompassCentre:
                // Centre stays where it was pressed; the cursor sets
                // radius and sweep (radius locks once sweeping).
                if (_compassCentre is { } dragCentre)
                {
                    _compassDragDip = Math.Max(_compassDragDip,
                        (pos - PageToScreen(dragCentre.X, dragCentre.Y)).Length);
                    double dist = GeometryMath.Distance(
                        dragCentre.X, dragCentre.Y, page.X, page.Y);
                    if (dist >= CompassGesture.MinRadiusPt)
                    {
                        double angle = Math.Atan2(page.Y - dragCentre.Y, page.X - dragCentre.X);
                        if (!_compassSweepStarted)
                        {
                            _compassSweepStarted = true;
                            _sweepStartAngle = angle;
                            _sweepPrevAngle = angle;
                            _sweepAccumulated = 0;
                        }
                        else
                        {
                            _sweepAccumulated = GeometryMath.AccumulateSweep(
                                _sweepAccumulated, _sweepPrevAngle, angle);
                            _sweepPrevAngle = angle;
                        }
                    }
                    (_compassRadiusPt, _compassRadiusLocked) =
                        CompassGesture.RadiusAfterMove(_compassRadiusPt, dist,
                            _sweepAccumulated, _compassRadiusLocked);
                    _compassRadiusPt = GeometryHardeningModule.ClampRadius(
                        _compassRadiusPt, PageSizePt.Width, PageSizePt.Height);
                }
                break;
            case GeoDrag.CompassSweep:
                if (_compassCentre is { } centre)
                {
                    // Radius follows the finger in/out while sweeping,
                    // so the circle can be made smaller/bigger to the
                    // size needed before release (was fixed at the
                    // press distance: resize was impossible).
                    double dist = GeometryMath.Distance(
                        centre.X, centre.Y, page.X, page.Y);
                    (_compassRadiusPt, _) = CompassGesture.RadiusAfterMove(
                        _compassRadiusPt, dist, _sweepAccumulated, false);
                    _compassRadiusPt = Math.Max(
                        CompassGesture.MinRadiusPt,
                        GeometryHardeningModule.ClampRadius(
                            _compassRadiusPt,
                            PageSizePt.Width, PageSizePt.Height));
                    if (dist >= CompassGesture.MinRadiusPt)
                    {
                        double angle = Math.Atan2(page.Y - centre.Y, page.X - centre.X);
                        _sweepAccumulated = GeometryMath.AccumulateSweep(
                            _sweepAccumulated, _sweepPrevAngle, angle);
                        _sweepPrevAngle = angle;
                    }
                }
                break;
            case GeoDrag.DividerPlace:
            case GeoDrag.DividerMoveB:
                if (_dividerA is { } a)
                    _dividerB = DividerLocked && _dividerLockedPt > 0
                        ? PointAtDistance(a, page, _dividerLockedPt)
                        : page;
                break;
            case GeoDrag.DividerMoveA:
                if (_dividerA is { } oldA && _dividerB is { } oldB)
                {
                    var newA = new Point(page.X - _geoGrabOffset.X, page.Y - _geoGrabOffset.Y);
                    _dividerB = new Point(oldB.X + newA.X - oldA.X, oldB.Y + newA.Y - oldA.Y);
                    _dividerA = newA;
                }
                break;
            case GeoDrag.OverlayMove:
                if (ActiveGeoTool == GeoToolKind.Drafter)
                    _drafterCenter = new Point(pos.X - _geoGrabOffset.X, pos.Y - _geoGrabOffset.Y);
                else
                    _setSquareCenter = new Point(pos.X - _geoGrabOffset.X, pos.Y - _geoGrabOffset.Y);
                break;
            case GeoDrag.OverlayRotate:
            {
                bool drafter = ActiveGeoTool == GeoToolKind.Drafter;
                var center = drafter ? _drafterCenter : _setSquareCenter;
                double angle = Math.Atan2(pos.Y - center.Y, pos.X - center.X) * 180 / Math.PI;
                angle = GeometryMath.SnapAngleDeg(angle);
                if (drafter) _drafterAngleDeg = angle;
                else _setSquareAngleDeg = angle;
                break;
            }
        }
        InvalidateGeometryDrag();
        return true;
    }

    private bool GeometryMouseUp(Point pos)
    {
        if (_geoDrag == GeoDrag.None) return false;
        var drag = _geoDrag;
        _geoDrag = GeoDrag.None;
        var page = ScreenToPage(pos);

        if (drag == GeoDrag.CompassMoveCentre)
        {
            _compassArmed = true; // still armed, centre just nudged
            FlushGeometryRepaint();
            return true;
        }
        if (drag is GeoDrag.CompassSweep or GeoDrag.CompassCentre &&
            _compassCentre is { } centre)
        {
            var action = drag == GeoDrag.CompassSweep
                ? GeometryHardeningModule.DecideSweepRelease(
                    _compassRadiusPt, _geoDragDip, _sweepAccumulated,
                    PageSizePt.Width, PageSizePt.Height)
                : CompassGesture.DecideRelease(
                    sweepPress: false,
                    _compassRadiusPt, _compassDragDip);
            if (action == CompassReleaseAction.ArmForSweep)
            {
                // Plain click: centre placed, compass stays out for the
                // sweep press (Esc / right-click still cancels).
                _compassArmed = true;
                FlushGeometryRepaint();
                return true;
            }
            bool inked = false;
            if (action == CompassReleaseAction.CompleteInk && !PageSwapPending)
            {
                // Compass arc becomes real ink (undoable, exported).
                var stroke = new Stroke
                {
                    Kind = ShapeKind.Curve, // shape art: Shapes thickness/colour restyle it
                    Color = CurrentColor,
                    Width = ShapeThickness,
                    Opacity = 1,
                    PressureSensitive = false,
                    Points = GeometryMath.CompassArcPoints(
                        centre.X, centre.Y, _compassRadiusPt,
                        _sweepStartAngle, CompassGesture.SnapSweep(_sweepAccumulated, arcMode: drag == GeoDrag.CompassSweep))
                };
                StrokeCompleted?.Invoke(stroke);
                DiagnosticsLog.Artefact(ToolArtefact.CompassInkCommitted,
                    $"radiusPt={_compassRadiusPt:0.0} stickyGeo={ActiveGeoTool}");
                // Arc stays selected for colour/thickness/Duplicate;
                // compass ALSO stays selected for the next use.
                SetSelection(new[] { stroke });
                inked = true;
            }
            // Sticky: release re-arms compass; no auto Intelligent.
            CompleteCompassUse(inked);
            return true;
        }
        else if (drag == GeoDrag.DividerPlace && _dividerA is { } a)
        {
            _dividerB = DividerLocked && _dividerLockedPt > 0
                ? PointAtDistance(a, page, _dividerLockedPt)
                : page;
            if (GeometryMath.Distance(a.X, a.Y, _dividerB.Value.X, _dividerB.Value.Y) < 2)
                _dividerB = null;
            else if (DividerLocked)
                _dividerLockedPt = GeometryMath.Distance(
                    a.X, a.Y, _dividerB.Value.X, _dividerB.Value.Y);
        }
        if (drag is GeoDrag.DividerPlace or GeoDrag.DividerMoveA
                or GeoDrag.DividerMoveB)
        {
            DiagnosticsLog.Artefact(ToolArtefact.DividerUseEnded,
                $"sticky={ActiveGeoTool} locked={DividerLocked}");
            DiagnosticsLog.Artefact(ToolArtefact.GeometryUseEnded,
                $"Divider sticky={ActiveGeoTool}");
            DiagnosticsLog.Log("geometry",
                $"divider use ended sticky={GeometryToolPolicy.StaysSelectedAfterUse(ActiveGeoTool)} geo={ActiveGeoTool}");
        }
        FlushGeometryRepaint();
        return true;
    }

    private bool GeometryMouseWheel(Point pos, int delta, bool shift)
    {
        double step = (delta > 0 ? 2 : -2) * (shift ? 7.5 : 1);
        switch (ActiveGeoTool)
        {
            case GeoToolKind.SetSquare45:
            case GeoToolKind.SetSquare60:
                if (!InsideSetSquare(pos, excludeHole: false) &&
                    (pos - SetSquareRotateHandle()).Length > 30) return false;
                _setSquareAngleDeg = GeometryMath.SnapAngleDeg(_setSquareAngleDeg + step);
                InvalidateVisual();
                return true;
            case GeoToolKind.Drafter:
                if (!InsideDrafter(pos) &&
                    (pos - DrafterRotateHandle()).Length > 30) return false;
                _drafterAngleDeg = GeometryMath.SnapAngleDeg(_drafterAngleDeg + step);
                InvalidateVisual();
                return true;
            default:
                return false;
        }
    }

    private static Point PointAtDistance(Point from, Point toward, double distance)
    {
        double dx = toward.X - from.X, dy = toward.Y - from.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 0.001) return new Point(from.X + distance, from.Y);
        return new Point(from.X + dx / len * distance, from.Y + dy / len * distance);
    }

    /// <summary>Stamps a small tick cross at the point (equal-length mark).</summary>
    private void StampDividerTickLogged(Point page)
    {
        DiagnosticsLog.Artefact(ToolArtefact.DividerTickStamped,
            $"page={page.X:0},{page.Y:0} lockedPt={_dividerLockedPt:0.0}");
        StampDividerTick(page);
    }

    private void StampDividerTick(Point page)
    {
        if (PageSwapPending) return;
        const double arm = 7;
        var marks = new List<Stroke>();
        foreach (var (dx, dy) in new[] { (arm, arm), (arm, -arm) })
        {
            var mark = new Stroke
            {
                Kind = ShapeKind.Line,
                Color = CurrentColor,
                // Exact chosen thickness, no silent 0.7 rescale:
                // divider art follows the same 1/2/3 scale.
                Width = ShapeThickness,
                Opacity = 1,
                PressureSensitive = false,
                Points =
                {
                    new InkPoint(page.X - dx, page.Y - dy),
                    new InkPoint(page.X + dx, page.Y + dy)
                }
            };
            marks.Add(mark);
            StrokeCompleted?.Invoke(mark);
        }
        // Tick stays selected as one group so Copy/Flip/Delete
        // are reachable at once; divider itself stays sticky.
        SetSelection(marks);
    }

    // ----- Drawing (realistic translucent instruments with depth) -----

    private void DrawGeometryOverlays(DrawingContext dc)
    {
        switch (ActiveGeoTool)
        {
            case GeoToolKind.Compass: DrawCompass(dc); break;
            case GeoToolKind.Divider: DrawDivider(dc); break;
            case GeoToolKind.SetSquare45:
            case GeoToolKind.SetSquare60: DrawSetSquare(dc); break;
            case GeoToolKind.Drafter: DrawDrafter(dc); break;
        }
    }

    private void DrawReadout(DrawingContext dc, string text, Point at)
    {
        double width = text.Length * 7.2 + 16;
        var rect = new Rect(at.X - width / 2, at.Y - 12, width, 24);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(215, 15, 23, 42)),
            new Pen(new SolidColorBrush(Color.FromArgb(160, 165, 180, 252)), 1), rect, 12, 12);
        DrawSmallText(dc, text, new Point(rect.X + 8, rect.Y + 4.5), Brushes.White, 12);
    }

    // ----- Realistic instrument drawing helpers -----
    // Colours/shapes follow the classic school geometry box photo:
    // red/black compass with yellow pencil, blue/silver divider, yellow
    // protractor, blue 60° / red 45° set squares, silver drafter with
    // red joints, white roller scale. Gradients + shadows + screws give
    // the real-object feel; dark outlines keep them readable on black
    // slides, translucent bodies on white ones.

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double width)
    {
        var pen = new Pen(FrozenBrush(color), width)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static LinearGradientBrush CylGradient(
        Point from, Point to, Color dark, Color light, Color mid)
    {
        // Cylindrical shading across a leg/body: dark-light-mid-dark.
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = from,
            EndPoint = to
        };
        brush.GradientStops.Add(new GradientStop(dark, 0));
        brush.GradientStops.Add(new GradientStop(light, 0.32));
        brush.GradientStops.Add(new GradientStop(mid, 0.62));
        brush.GradientStops.Add(new GradientStop(dark, 1));
        brush.Freeze();
        return brush;
    }

    private static Point Along(Point a, Point b, double t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private static Vector Perp(Vector v)
    {
        if (v.Length < 0.001) return new Vector(0, 1);
        v.Normalize();
        return new Vector(-v.Y, v.X);
    }

    /// <summary>Tapered instrument leg with shadow, cylindrical shading
    /// and a dark outline — the basic building block of compass/divider.</summary>
    private static void DrawTaperedLeg(DrawingContext dc, Point hinge, Point tip,
                                       double widthHinge, double widthTip,
                                       Color light, Color mid, Color dark)
    {
        var dir = tip - hinge;
        var perp = Perp(dir);
        Point[] Poly(double dx, double dy) => new[]
        {
            hinge + perp * (widthHinge / 2) + new Vector(dx, dy),
            hinge - perp * (widthHinge / 2) + new Vector(dx, dy),
            tip - perp * (widthTip / 2) + new Vector(dx, dy),
            tip + perp * (widthTip / 2) + new Vector(dx, dy)
        };
        StreamGeometry Geo(Point[] pts)
        {
            var geo = new StreamGeometry();
            using var ctx = geo.Open();
            ctx.BeginFigure(pts[0], true, true);
            ctx.PolyLineTo(pts.Skip(1).ToList(), true, false);
            geo.Freeze();
            return geo;
        }
        dc.DrawGeometry(FrozenBrush(Color.FromArgb(75, 0, 0, 0)), null, Geo(Poly(3, 6)));
        var fill = CylGradient(hinge - perp * (widthHinge / 2),
                               hinge + perp * (widthHinge / 2), dark, light, mid);
        dc.DrawGeometry(fill, FrozenPen(Color.FromArgb(200, 15, 23, 42), 1.1), Geo(Poly(0, 0)));
    }

    /// <summary>Slotted screw head with radial shading.</summary>
    private static void DrawScrew(DrawingContext dc, Point centre, double radius,
                                  Color light, Color dark)
    {
        var fill = new RadialGradientBrush
        {
            Center = new Point(0.36, 0.32),
            GradientOrigin = new Point(0.36, 0.32),
            RadiusX = 0.85,
            RadiusY = 0.85
        };
        fill.GradientStops.Add(new GradientStop(light, 0));
        fill.GradientStops.Add(new GradientStop(dark, 1));
        fill.Freeze();
        dc.DrawEllipse(FrozenBrush(Color.FromArgb(80, 0, 0, 0)), null,
            centre + new Vector(2, 3.5), radius, radius);
        dc.DrawEllipse(fill, FrozenPen(Color.FromArgb(210, 15, 23, 42), 1.2),
            centre, radius, radius);
        var slot = FrozenPen(Color.FromArgb(190, 15, 23, 42), Math.Max(1.4, radius * 0.22));
        dc.DrawLine(slot, centre + new Vector(-radius * 0.62, radius * 0.3),
                          centre + new Vector(radius * 0.62, -radius * 0.3));
        dc.DrawEllipse(FrozenBrush(Color.FromArgb(170, 255, 255, 255)), null,
            centre + new Vector(-radius * 0.34, -radius * 0.4), radius * 0.2, radius * 0.14);
    }

    /// <summary>Knurled adjustment wheel (compass/divider centre wheel).</summary>
    private static void DrawKnurledWheel(DrawingContext dc, Point centre, double radius,
                                         Color light, Color dark)
    {
        var tickPen = FrozenPen(Color.FromArgb(200, 15, 23, 42), 1.3);
        for (int i = 0; i < 16; i++)
        {
            double a = i * Math.PI / 8;
            var outer = centre + new Vector(Math.Cos(a) * (radius + 1.6),
                                            Math.Sin(a) * (radius + 1.6));
            var inner = centre + new Vector(Math.Cos(a) * (radius - 2.2),
                                            Math.Sin(a) * (radius - 2.2));
            dc.DrawLine(tickPen, inner, outer);
        }
        DrawScrew(dc, centre, radius, light, dark);
    }

    /// <summary>Yellow school pencil held by the compass: hex body, wood
    /// cone, graphite point, silver ferrule and pink eraser.</summary>
    private static void DrawPencil(DrawingContext dc, Point tip, Vector dir)
    {
        if (dir.Length < 0.001) dir = new Vector(0, 1);
        dir.Normalize();
        var perp = Perp(dir);
        var woodBase = tip - dir * 17;
        var bodyEnd = tip - dir * 62;
        // Eraser + ferrule at the back.
        dc.DrawLine(FrozenPen(Color.FromRgb(244, 114, 182), 9),
            bodyEnd - dir * 7, bodyEnd + dir * 1);
        dc.DrawLine(FrozenPen(Color.FromRgb(203, 213, 225), 9.6),
            bodyEnd + dir * 1, bodyEnd + dir * 8);
        // Yellow hex body with facet shading.
        DrawTaperedLeg(dc, bodyEnd + dir * 8, woodBase, 9, 8.4,
            Color.FromRgb(253, 224, 71), Color.FromRgb(250, 204, 21),
            Color.FromRgb(202, 138, 4));
        dc.DrawLine(FrozenPen(Color.FromArgb(120, 161, 98, 7), 1),
            bodyEnd + dir * 9 + perp * 1.8, woodBase + perp * 1.8);
        // Wood cone + graphite point.
        DrawTaperedLeg(dc, woodBase, tip, 8.4, 0.8,
            Color.FromRgb(254, 243, 199), Color.FromRgb(252, 211, 106),
            Color.FromRgb(217, 119, 6));
        DrawTaperedLeg(dc, tip - dir * 6, tip, 3.2, 0.6,
            Color.FromRgb(100, 116, 139), Color.FromRgb(51, 65, 85),
            Color.FromRgb(15, 23, 42));
    }

    /// <summary>Steel needle point of the compass/divider.</summary>
    private static void DrawNeedle(DrawingContext dc, Point tip, Vector dir, double length = 24)
    {
        if (dir.Length < 0.001) dir = new Vector(0, 1);
        dir.Normalize();
        DrawTaperedLeg(dc, tip - dir * length, tip, 4.6, 0.6,
            Color.FromRgb(241, 245, 249), Color.FromRgb(203, 213, 225),
            Color.FromRgb(100, 116, 139));
    }

    private void DrawCompass(DrawingContext dc)
    {
        if (_compassCentre is not { } centrePage)
            return; // nothing shown before the press: no guideline
        var centre = PageToScreen(centrePage.X, centrePage.Y);
        var cursorPage = ScreenToPage(_geoCursorScreen);
        bool dragging = _geoDrag is GeoDrag.CompassCentre or GeoDrag.CompassSweep;
        // While dragging the radius is the gesture's (locked once
        // sweeping); armed/hover preview follows the cursor.
        double radiusPt = dragging
            ? _compassRadiusPt
            : GeometryMath.Distance(centrePage.X, centrePage.Y, cursorPage.X, cursorPage.Y);
        // Pencil point stays under the finger (circle grows with the
        // drag); only the two-step sweep press tracks the arc end.
        double pencilAngle = _geoDrag == GeoDrag.CompassSweep
            ? _sweepStartAngle + _sweepAccumulated
            : Math.Atan2(cursorPage.Y - centrePage.Y, cursorPage.X - centrePage.X);
        var pencilPage = new Point(
            centrePage.X + radiusPt * Math.Cos(pencilAngle),
            centrePage.Y + radiusPt * Math.Sin(pencilAngle));
        var pencil = PageToScreen(pencilPage.X, pencilPage.Y);
        if (radiusPt < CompassGesture.MinRadiusPt) pencil = centre + new Vector(46, 30);

        // Live arc only while actually dragging (no guideline before).
        if (dragging && radiusPt >= CompassGesture.MinRadiusPt)
        {
            var (a, r, g, b) = ColorMath.SplitHex(CurrentColor);
            var previewPen = new Pen(new SolidColorBrush(Color.FromArgb(205, r, g, b)),
                Math.Max(1, ShapeThickness * ViewScale * 0.8))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                DashStyle = null
            };
            double sweep = CompassGesture.SnapSweep(_sweepAccumulated, arcMode: _geoDrag == GeoDrag.CompassSweep);
            var points = GeometryMath.CompassArcPoints(
                centrePage.X, centrePage.Y, radiusPt,
                dragging ? _sweepStartAngle : pencilAngle, sweep);
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(PageToScreen(points[0].X, points[0].Y), false, false);
                ctx.PolyLineTo(points.Skip(1).Select(p => PageToScreen(p.X, p.Y)).ToList(),
                    true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(null, previewPen, geo);
        }

        // Hinge above the midpoint, height grows with the opening.
        double span = (pencil - centre).Length;
        var hinge = new Point((centre.X + pencil.X) / 2,
            Math.Min(centre.Y, pencil.Y) - Math.Clamp(span * 0.5, 58, 118));

        // Pencil first (leg clamp draws over it), then the two legs:
        // red needle leg + black pencil leg, like the photo.
        DrawPencil(dc, pencil, pencil - hinge);
        DrawTaperedLeg(dc, hinge, centre, 14, 6.5,
            Color.FromRgb(252, 165, 165), Color.FromRgb(220, 38, 38),
            Color.FromRgb(127, 29, 29));
        DrawTaperedLeg(dc, hinge, pencil, 14, 7.5,
            Color.FromRgb(148, 163, 184), Color.FromRgb(51, 65, 85),
            Color.FromRgb(2, 6, 23));
        // Pencil holder clamp band near the tip.
        var clampAt = Along(hinge, pencil, 0.86);
        dc.DrawLine(FrozenPen(Color.FromRgb(220, 38, 38), 11),
            clampAt - Perp(pencil - hinge) * 6, clampAt + Perp(pencil - hinge) * 6);
        DrawNeedle(dc, centre, centre - hinge);

        // Adjustment bar + knurled wheel between the legs.
        var barA = Along(hinge, centre, 0.4);
        var barB = Along(hinge, pencil, 0.4);
        dc.DrawLine(FrozenPen(Color.FromRgb(100, 116, 139), 4.5), barA, barB);
        DrawKnurledWheel(dc, Along(barA, barB, 0.5), 10,
            Color.FromRgb(252, 165, 165), Color.FromRgb(185, 28, 28));

        // Handle stem + grip above the hinge, hinge screw on top.
        dc.DrawLine(FrozenPen(Color.FromRgb(30, 41, 59), 13),
            hinge + new Vector(0, -34), hinge + new Vector(0, -6));
        dc.DrawLine(FrozenPen(Color.FromRgb(220, 38, 38), 13.6),
            hinge + new Vector(0, -30), hinge + new Vector(0, -24));
        DrawScrew(dc, hinge, 12.5,
            Color.FromRgb(252, 165, 165), Color.FromRgb(185, 28, 28));

        // Centre hub ring so the exact centre stays visible.
        dc.DrawEllipse(FrozenBrush(Color.FromArgb(235, 255, 255, 255)),
            FrozenPen(Color.FromRgb(220, 38, 38), 2.4), centre, 10, 10);
        dc.DrawEllipse(FrozenBrush(Color.FromRgb(220, 38, 38)), null, centre, 2.2, 2.2);

        // Small radius readout only while dragging.
        if (dragging && radiusPt >= CompassGesture.MinRadiusPt)
            DrawReadout(dc, $"r = {GeometryMath.PtToCm(radiusPt):0.0} cm",
                centre + new Vector(0, -34));
    }

    private void DrawDivider(DrawingContext dc)
    {
        if (_dividerA is not { } aPage)
            return; // no guideline before the first press
        var a = PageToScreen(aPage.X, aPage.Y);
        var bPage = _dividerB ?? ScreenToPage(_geoCursorScreen);
        if (_dividerB == null && DividerLocked && _dividerLockedPt > 0)
            bPage = PointAtDistance(aPage, bPage, _dividerLockedPt);
        var b = PageToScreen(bPage.X, bPage.Y);
        double distPt = GeometryMath.Distance(aPage.X, aPage.Y, bPage.X, bPage.Y);

        double span = (b - a).Length;
        var hinge = new Point((a.X + b.X) / 2,
            Math.Min(a.Y, b.Y) - Math.Clamp(span * 0.55, 64, 124));

        // Silver tapered legs with blue upper sleeves (photo divider).
        foreach (var tip in new[] { a, b })
        {
            DrawTaperedLeg(dc, hinge, tip, 11, 2.6,
                Color.FromRgb(241, 245, 249), Color.FromRgb(203, 213, 225),
                Color.FromRgb(100, 116, 139));
            DrawTaperedLeg(dc, hinge, Along(hinge, tip, 0.34), 12.5, 9,
                Color.FromRgb(147, 197, 253), Color.FromRgb(37, 99, 235),
                Color.FromRgb(30, 58, 138));
            DrawNeedle(dc, tip, tip - hinge, 20);
            dc.DrawEllipse(FrozenBrush(Color.FromArgb(235, 255, 255, 255)),
                FrozenPen(Color.FromRgb(37, 99, 235), 2.2), tip, 6, 6);
            dc.DrawEllipse(FrozenBrush(Color.FromRgb(37, 99, 235)), null, tip, 2.1, 2.1);
        }

        // Adjustment bar + wheel between the legs, handle on top.
        var barA = Along(hinge, a, 0.44);
        var barB = Along(hinge, b, 0.44);
        dc.DrawLine(FrozenPen(Color.FromRgb(100, 116, 139), 4), barA, barB);
        DrawKnurledWheel(dc, Along(barA, barB, 0.5), 9.5,
            Color.FromRgb(147, 197, 253), Color.FromRgb(29, 78, 216));
        dc.DrawLine(FrozenPen(Color.FromRgb(37, 99, 235), 12),
            hinge + new Vector(0, -32), hinge + new Vector(0, -6));
        dc.DrawLine(FrozenPen(Color.FromRgb(191, 219, 254), 12.6),
            hinge + new Vector(0, -28), hinge + new Vector(0, -22));
        DrawScrew(dc, hinge, 11.5,
            Color.FromRgb(147, 197, 253), Color.FromRgb(29, 78, 216));

        DrawReadout(dc, DividerLocked
            ? $"{GeometryMath.PtToCm(distPt):0.0} cm · locked"
            : $"{GeometryMath.PtToCm(distPt):0.0} cm",
            hinge + new Vector(0, -52));
    }

    private void DrawSetSquare(DrawingContext dc)
    {
        bool is45 = SetSquareIs45;
        var (a, b, c) = GeometryMath.SetSquareVertices(is45, SetSquareLongLeg);
        var hole = HoleVertices(a, b, c);

        dc.PushTransform(new TranslateTransform(_setSquareCenter.X, _setSquareCenter.Y));
        dc.PushTransform(new RotateTransform(_setSquareAngleDeg));

        StreamGeometry Triangle(
            (double X, double Y) p1, (double X, double Y) p2, (double X, double Y) p3,
            (double X, double Y)? h1 = null, (double X, double Y)? h2 = null,
            (double X, double Y)? h3 = null)
        {
            var geo = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using var ctx = geo.Open();
            ctx.BeginFigure(new Point(p1.X, p1.Y), true, true);
            ctx.LineTo(new Point(p2.X, p2.Y), true, false);
            ctx.LineTo(new Point(p3.X, p3.Y), true, false);
            if (h1 != null && h2 != null && h3 != null)
            {
                ctx.BeginFigure(new Point(h1.Value.X, h1.Value.Y), true, true);
                ctx.LineTo(new Point(h2.Value.X, h2.Value.Y), true, false);
                ctx.LineTo(new Point(h3.Value.X, h3.Value.Y), true, false);
            }
            geo.Freeze();
            return geo;
        }

        // Shadow, then translucent plastic body (blue 60°, red 45°).
        dc.PushTransform(new TranslateTransform(4, 7));
        dc.DrawGeometry(FrozenBrush(Color.FromArgb(70, 0, 0, 0)), null,
            Triangle(a, b, c, hole.A, hole.B, hole.C));
        dc.Pop();

        var body = is45
            ? new LinearGradientBrush(Color.FromArgb(165, 252, 165, 165),
                                      Color.FromArgb(150, 239, 68, 68), 90)
            : new LinearGradientBrush(Color.FromArgb(165, 147, 197, 253),
                                      Color.FromArgb(150, 37, 99, 235), 90);
        body.Freeze();
        var edgeColor = is45 ? Color.FromRgb(185, 28, 28) : Color.FromRgb(29, 78, 216);
        dc.DrawGeometry(body, FrozenPen(Color.FromArgb(240, edgeColor.R, edgeColor.G, edgeColor.B), 2),
            Triangle(a, b, c, hole.A, hole.B, hole.C));
        // Bevel: bright inner edge + hole rim, like moulded plastic.
        dc.DrawGeometry(null, FrozenPen(Color.FromArgb(150, 255, 255, 255), 1.4),
            Triangle(hole.A, hole.B, hole.C));
        dc.DrawLine(FrozenPen(Color.FromArgb(160, 255, 255, 255), 2.2),
            new Point(a.X + 6, a.Y - 4), new Point(b.X - 6, b.Y - 4));
        // Diagonal sheen across the plastic.
        var sheen = new StreamGeometry();
        using (var ctx = sheen.Open())
        {
            ctx.BeginFigure(new Point(a.X + 30, a.Y), true, true);
            ctx.LineTo(new Point(a.X + SetSquareLongLeg * 0.55, a.Y), true, false);
            ctx.LineTo(new Point(a.X + 30, c.Y * 0.55), true, false);
        }
        sheen.Freeze();
        dc.DrawGeometry(FrozenBrush(Color.FromArgb(42, 255, 255, 255)), null, sheen);

        // Ruler markings: mm ticks + cm numbers along the long leg,
        // ticks along the short leg and the hypotenuse.
        var tickPen = FrozenPen(Color.FromArgb(225, 15, 23, 42), 1);
        var textBrush = FrozenBrush(Color.FromArgb(235, 15, 23, 42));
        const double cmDip = 37.795;
        for (double cm = 0.5; cm * cmDip < SetSquareLongLeg - 6; cm += 0.5)
        {
            double x = cm * cmDip;
            bool whole = Math.Abs(cm - Math.Round(cm)) < 0.01;
            dc.DrawLine(tickPen, new Point(x, 0), new Point(x, whole ? -12 : -7));
            if (whole)
                DrawSmallText(dc, ((int)cm).ToString(), new Point(x - 4, -26), textBrush, 9.5);
        }
        double shortLeg = Math.Abs(c.Y);
        for (double cm = 0.5; cm * cmDip < shortLeg - 6; cm += 0.5)
        {
            double y = -cm * cmDip;
            bool whole = Math.Abs(cm - Math.Round(cm)) < 0.01;
            dc.DrawLine(tickPen, new Point(0, y), new Point(whole ? 12 : 7, y));
            if (whole)
                DrawSmallText(dc, ((int)cm).ToString(), new Point(14, y - 5), textBrush, 9.5);
        }
        var hypA = new Point(b.X, b.Y);
        var hypB = new Point(c.X, c.Y);
        var hypPerp = Perp(hypB - hypA);
        if (hypPerp.Y < 0) hypPerp = -hypPerp; // ticks point into the body
        double hypLen = (hypB - hypA).Length;
        for (double cm = 0.5; cm * cmDip < hypLen - 8; cm += 0.5)
        {
            var p = Along(hypA, hypB, cm * cmDip / hypLen);
            bool whole = Math.Abs(cm - Math.Round(cm)) < 0.01;
            dc.DrawLine(tickPen, p, p + hypPerp * (whole ? 11 : 6.5));
        }

        // Angle arcs + labels at each corner.
        void AngleArc(Point corner, double startDeg, double sweepDeg, double radius)
        {
            var geo = new StreamGeometry();
            using var ctx = geo.Open();
            double s = startDeg * Math.PI / 180;
            var start = corner + new Vector(Math.Cos(s) * radius, Math.Sin(s) * radius);
            double e = (startDeg + sweepDeg) * Math.PI / 180;
            var end = corner + new Vector(Math.Cos(e) * radius, Math.Sin(e) * radius);
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(radius, radius), 0, false,
                sweepDeg >= 0 ? SweepDirection.Clockwise : SweepDirection.Counterclockwise,
                true, false);
            geo.Freeze();
            dc.DrawGeometry(null, FrozenPen(Color.FromArgb(220, 15, 23, 42), 1.3), geo);
        }
        AngleArc(new Point(a.X, a.Y), 0, -90, 30);
        AngleArc(new Point(b.X, b.Y), 180, is45 ? -45 : -30, 34);
        AngleArc(new Point(c.X, c.Y), 90, is45 ? -45 : -60, 34);
        DrawSmallText(dc, "90°", new Point(16, -26), textBrush, 12.5);
        DrawSmallText(dc, is45 ? "45°" : "30°", new Point(b.X - 48, -28), textBrush, 12.5);
        DrawSmallText(dc, is45 ? "45°" : "60°", new Point(16, c.Y + 10), textBrush, 12.5);
        DrawSmallText(dc, is45 ? "SET SQUARE 45°" : "SET SQUARE 60°",
            new Point(SetSquareLongLeg * 0.30, -16), textBrush, 10.5);
        DrawSmallText(dc, "AnyInk", new Point(SetSquareLongLeg * 0.30, -34),
            FrozenBrush(Color.FromArgb(150, 15, 23, 42)), 9);

        dc.Pop();
        dc.Pop();

        // Rotate handle (large touch target).
        var handle = SetSquareRotateHandle();
        dc.DrawEllipse(FrozenBrush(Color.FromArgb(80, 0, 0, 0)), null,
            handle + new Vector(2, 3.5), 14, 14);
        dc.DrawEllipse(Brushes.White, FrozenPen(edgeColor, 2), handle, 14, 14);
        DrawSmallText(dc, "⟳", new Point(handle.X - 7, handle.Y - 10), textBrush, 15);
    }

    private void DrawDrafter(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(_drafterCenter.X, _drafterCenter.Y));
        dc.PushTransform(new RotateTransform(_drafterAngleDeg));

        foreach (double offset in new[] { -DrafterGap / 2, DrafterGap / 2 })
        {
            var rect = new Rect(-DrafterLength / 2, offset - DrafterWidth / 2,
                                DrafterLength, DrafterWidth);
            dc.DrawRoundedRectangle(FrozenBrush(Color.FromArgb(70, 0, 0, 0)), null,
                new Rect(rect.X + 3, rect.Y + 6, rect.Width, rect.Height), 5, 5);
            // Silver-white ruler body with bevel highlight.
            var body = new LinearGradientBrush(
                Color.FromArgb(238, 248, 250, 252), Color.FromArgb(228, 203, 213, 225), 90);
            body.Freeze();
            dc.DrawRoundedRectangle(body,
                FrozenPen(Color.FromArgb(240, 100, 116, 139), 1.5), rect, 5, 5);
            dc.DrawLine(FrozenPen(Color.FromArgb(190, 255, 255, 255), 1.8),
                new Point(rect.X + 6, rect.Y + 2.5), new Point(rect.Right - 6, rect.Y + 2.5));
            dc.DrawLine(FrozenPen(Color.FromArgb(120, 100, 116, 139), 1),
                new Point(rect.X + 6, rect.Bottom - 2.5), new Point(rect.Right - 6, rect.Bottom - 2.5));

            // cm/mm ticks + numbers along the outer edge.
            var tickPen = FrozenPen(Color.FromArgb(230, 51, 65, 85), 1);
            var textBrush = FrozenBrush(Color.FromArgb(235, 51, 65, 85));
            double outerY = offset + Math.Sign(offset) * DrafterWidth / 2;
            double tickDir = -Math.Sign(offset);
            for (double cm = 0; cm * 37.795 <= DrafterLength - 10; cm += 0.5)
            {
                double x = -DrafterLength / 2 + 5 + cm * 37.795;
                bool whole = Math.Abs(cm - Math.Round(cm)) < 0.01;
                dc.DrawLine(tickPen, new Point(x, outerY),
                    new Point(x, outerY + tickDir * (whole ? 11 : 7)));
                if (whole && cm > 0)
                    DrawSmallText(dc, ((int)cm).ToString(),
                        new Point(x - 4, outerY + tickDir * 21 - 5), textBrush, 9);
            }
        }

        // Parallel linkage: double steel arms + red screw joints.
        foreach (double x in new[] { -DrafterLength / 2 + 46, DrafterLength / 2 - 46 })
        {
            var top = new Point(x, -DrafterGap / 2);
            var bottom = new Point(x + 34, DrafterGap / 2);
            var perp = Perp(bottom - top);
            foreach (double side in new[] { -4.5, 4.5 })
            {
                dc.DrawLine(FrozenPen(Color.FromArgb(90, 0, 0, 0), 5),
                    top + perp * side + new Vector(2, 4),
                    bottom + perp * side + new Vector(2, 4));
                dc.DrawLine(FrozenPen(Color.FromRgb(71, 85, 105), 5),
                    top + perp * side, bottom + perp * side);
                dc.DrawLine(FrozenPen(Color.FromArgb(150, 226, 232, 240), 1.6),
                    top + perp * side + new Vector(-1, -1),
                    bottom + perp * side + new Vector(-1, -1));
            }
            DrawScrew(dc, top, 10,
                Color.FromRgb(252, 165, 165), Color.FromRgb(185, 28, 28));
            DrawScrew(dc, bottom, 10,
                Color.FromRgb(252, 165, 165), Color.FromRgb(185, 28, 28));
        }
        // Centre handle knob on the top ruler.
        DrawKnurledWheel(dc, new Point(0, -DrafterGap / 2), 11,
            Color.FromRgb(252, 165, 165), Color.FromRgb(185, 28, 28));
        DrawSmallText(dc, "DRAFTER · parallel",
            new Point(-52, DrafterGap / 2 - 7),
            FrozenBrush(Color.FromArgb(230, 51, 65, 85)), 10.5);

        dc.Pop();
        dc.Pop();

        var handle = DrafterRotateHandle();
        dc.DrawEllipse(FrozenBrush(Color.FromArgb(80, 0, 0, 0)), null,
            handle + new Vector(2, 3.5), 14, 14);
        dc.DrawEllipse(Brushes.White,
            FrozenPen(Color.FromArgb(240, 100, 116, 139), 2), handle, 14, 14);
        DrawSmallText(dc, "⟳", new Point(handle.X - 7, handle.Y - 10),
            FrozenBrush(Color.FromArgb(235, 51, 65, 85)), 15);
        DrawReadout(dc, $"{((_drafterAngleDeg % 360) + 360) % 360:0}°",
            _drafterCenter + new Vector(0, -DrafterGap / 2 - 38));
    }
}
