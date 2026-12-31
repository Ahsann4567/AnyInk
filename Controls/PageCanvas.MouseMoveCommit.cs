using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

// Safe-coding separation (2026-12-24): this partial owns ONLY
// the tool area named in the file. Shared core (fields, view
// transform, rendering surface, undo events) stays in
// PageCanvas.cs; per-tool rules/state live in Models/*ToolModule.cs.
// Exact text move from the former monolith: behaviour unchanged.
public sealed partial class PageCanvas
{

    protected override void OnMouseMove(MouseEventArgs e)
    {
        // Shared mouse id alternating between two fingers splits
        // into two pointers -> palm erase; the zigzag stroke is
        // discarded, never committed (v0.7.9).
        bool penMouseMove = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        if (MultiTouchActive
            && e.LeftButton == MouseButtonState.Pressed
            && MultiMove("mouse", e.GetPosition(this), 0,
                         PressureOf(e)))
        { e.Handled = true; return; }
        // Hand pinch (Post16Fix6): promoted-mouse moves of a
        // pair member drive zoom / locked pan; any other press
        // move during a pair is swallowed before ink pointers.
        if (!penMouseMove && e.StylusDevice != null
            && e.LeftButton == MouseButtonState.Pressed
            && PinchMove("mouse", 0, e.GetPosition(this)))
        { e.Handled = true; return; }
        if (!penMouseMove && (_pinchCandidate || _pinchActive
                || _pinchSuppressRemaining))
        { e.Handled = true; return; }
        if (!penMouseMove
            && e.LeftButton == MouseButtonState.Pressed
            && InkPointerMove("mouse", 0, e.GetPosition(this)))
        { e.Handled = true; return; }
        if (_pinchCandidate || _pinchActive
            || (_panOwner?.StartsWith("touch:") ?? false))
        { e.Handled = true; return; }
        // Stamp pen trail (trial21): sticker follows the pen.
        if (_stampTrailActive && Tool == ToolKind.Stamp
            && e.LeftButton == MouseButtonState.Pressed)
        { StampTrailTo(e.GetPosition(this)); e.Handled = true; return; }
        // Live shape preview feeds from every flavour (see
        // stylus move): a touch-owned shape drag whose touch
        // moves stop must still preview from mouse moves.
        if (e.LeftButton == MouseButtonState.Pressed
            && GeometryToolPolicy.ShapePreviewMayFeed(
                _drag == DragMode.Shape && _liveStroke != null,
                ActiveGeoTool))
        { ShapeDragTo(e.GetPosition(this), PressureOf(e)); e.Handled = true; return; }
        if (_touchEditing
            && e.LeftButton == MouseButtonState.Pressed
            && SelectToolModule.DragMayFeedEveryFlavour(_drag.ToString()))
        { SelectDragTo(e.GetPosition(this)); e.Handled = true; return; }
        if (_touchEditing) { e.Handled = true; return; }
        if (_touchWriting)
        {
            // Fallback: touch adopted the stroke but touch moves
            // stopped arriving (board sends only promoted mouse
            // moves). After a short silence, mouse moves feed the
            // finger stroke so the middle path is never lost.
            if ((DateTime.UtcNow - _lastTouchMoveUtc).TotalMilliseconds > 120 &&
                e.LeftButton == MouseButtonState.Pressed)
                MoveTouchInk(e.GetPosition(this), 40, flavour: "mouse");
            e.Handled = true;
            return;
        }
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        if (Tool == ToolKind.Eraser && _drag == DragMode.Erase)
            _eraserPos = pos; // hover shows nothing
        if (_geoDrag != GeoDrag.None)
        {
            // Every flavour may feed the live instrument drag
            // (endpoint idempotent); owner-only feeding froze it
            // when the board stopped sending the owning flavour.
            // It must still never feed a shape/pan alongside.
            if (GeometryHardeningModule.MoveMayFeed(true)
                && e.LeftButton == MouseButtonState.Pressed)
                GeometryMouseMove(pos, leftPressed: true);
            e.Handled = true;
            return;
        }
        if (GeometryMouseMove(pos, e.LeftButton == MouseButtonState.Pressed))
            return;
        if (RubberDraftActive && e.LeftButton == MouseButtonState.Pressed)
        { RubberDragTo(pos); return; }
        if (PolygonDraftActive && e.LeftButton != MouseButtonState.Pressed)
        { RubberDragEnd(); PolygonHoverTo(pos); return; }

        switch (_drag)
        {
            case DragMode.PointerPan:
                // Pointer tool: horizontal swipe changes slide (right-to-left =
                // next, left-to-right = previous, one per swipe), vertical drag scrolls the
                // tall page. No click-zoom any more (teacher removed
                // it); toolbar / Ctrl+wheel zoom remain.
                if (!_pointerMoved && (pos - _downPos).Length > 5)
                { _pointerMoved = true; RaiseSlidingChanged(); }
                if (!_swipeFired)
                {
                    int dir = ChromeLogic.SwipeSlideDirection(
                        pos.X - _downPos.X, pos.Y - _downPos.Y,
                        (DateTime.UtcNow - _downAt).TotalMilliseconds);
                    if (dir != 0 && _swipeGate.TryFire(NowMs))
                    {
                        _swipeFired = true;
                        ViewOffset = ClampedOffset(_downOffset);
                        NotifyViewChanged();
                        PageChangeRequested?.Invoke(dir);
                        return;
                    }
                }
                if (_pointerMoved && !_swipeFired)
                    SetPanFromDrag(pos, horizontal: false);
                return;
            case DragMode.MiddlePan:
                if (!_pointerMoved && (pos - _downPos).Length > 5)
                { _pointerMoved = true; RaiseSlidingChanged(); }
                if (_pointerMoved) SetPanFromDrag(pos);
                return;
            case DragMode.RulerMove:
                _rulerCenter = new Point(pos.X - _rulerGrabOffset.X, pos.Y - _rulerGrabOffset.Y);
                InvalidateVisual();
                return;
            case DragMode.RulerRotate:
                _rulerAngleDeg = Math.Atan2(pos.Y - _rulerCenter.Y, pos.X - _rulerCenter.X) * 180 / Math.PI;
                InvalidateVisual();
                return;
            case DragMode.ProtractorMove:
                // Y must use grab offset, not centre.Y (that fed the
                // centre back into itself: kapa-kapi shaking).
                if (!_touchEditing) _protractorCenter = new Point(pos.X - _protractorGrabOffset.X, pos.Y - _protractorGrabOffset.Y);
                InvalidateVisual();
                return;
            case DragMode.ProtractorRotate:
                if (!_touchEditing) _protractorAngleDeg = ProtractorModule.AngleFromHandle(_protractorCenter.X, _protractorCenter.Y, pos.X, pos.Y);
                InvalidateVisual();
                return;
            case DragMode.Laser:
                if (e.LeftButton == MouseButtonState.Pressed) AddLaserPoint(pos);
                return;
            case DragMode.TableLine:
            case DragMode.SelectRect:
            case DragMode.SelectLasso:
            case DragMode.SelectRotate:
            case DragMode.SelectMove:
            case DragMode.SelectScale:
            case DragMode.SelectFree:
                // Shared coalesced path (raw/touch/mouse identical).
                SelectDragTo(pos);
                return;
            case DragMode.Shape:
                if (_liveStroke != null)
                    ShapeDragTo(pos, PressureOf(e));
                return;
            case DragMode.Draw:
                // TS-04: hover must never extend a live stroke.
                // After a deactivation (or any lost lift) the
                // drag can outlive the button: only feed points
                // while the button — or a real pen tip — is
                // actually down. Genuine stylus strokes are
                // unaffected: in-contact promoted moves carry
                // LeftButton pressed, and the direct stylus path
                // (OnStylusMove → MoveTouchInk) never comes here.
                if (e.LeftButton != MouseButtonState.Pressed
                    && !_realPenDown)
                    return;
                // Single-owner feed: promoted mouse duplicates of a
                // stylus/touch/raw-fed stroke drop out here, before
                // pressure/time (silence takeover inside).
                if (_liveStroke != null
                    && ClaimInkFeed(e.StylusDevice != null
                                        ? "stylus" : "mouse"))
                {
                    // Collect EVERY stylus sample since the last event
                    // (coalesced packets: boards report faster than
                    // mouse-move): denser points = smoother live curve,
                    // no faceting, no dropped fast-writing samples.
                    bool added = false;
                    var now = DateTime.UtcNow;
                    double elapsedMs = Math.Max(1.0,
                        (now - _lastInkAt).TotalMilliseconds);
                    if (e.StylusDevice != null && _snapSegment == null)
                    {
                        try
                        {
                            var packets = e.StylusDevice.GetStylusPoints(this);
                            double sampleMs = elapsedMs /
                                Math.Max(1, packets.Count);
                            foreach (var sp in packets)
                            {
                                var pp = ScreenToPage(new Point(sp.X, sp.Y));
                                var l = _liveStroke.Points[^1];
                                if (!InkDynamics.IsDuplicateSample(
                                        l.X, l.Y,
                                        _lastInkPagePos.X,
                                        _lastInkPagePos.Y, pp.X, pp.Y))
                                {
                                    double pressure = DynamicPressure(
                                        new InkPoint(pp.X, pp.Y),
                                        Math.Clamp(sp.PressureFactor, 0.05, 1.0),
                                        sampleMs);
                                    _liveStroke.Points.Add(InkSmoothing.FilterPoint(l,
                                        new InkPoint(pp.X, pp.Y, pressure), sampleMs));
                                    added = true;
                                }
                            }
                        }
                        catch { /* fall through to single point */ }
                    }
                    if (!added)
                    {
                        var effective = _snapSegment != null ? SnapToEdge(pos) : pos;
                        var p = ScreenToPage(effective);
                        var last = _liveStroke.Points[^1];
                        if (!InkDynamics.IsDuplicateSample(
                                last.X, last.Y,
                                _lastInkPagePos.X, _lastInkPagePos.Y,
                                p.X, p.Y))
                        {
                            double pressure = DynamicPressure(
                                new InkPoint(p.X, p.Y), PressureOf(e),
                                elapsedMs);
                            _liveStroke.Points.Add(_snapSegment != null
                                ? new InkPoint(p.X, p.Y, pressure)
                                : InkSmoothing.FilterPoint(last,
                                    new InkPoint(p.X, p.Y, pressure), elapsedMs));
                            added = true;
                        }
                    }
                    // Time advances only on an accepted sample:
                    // duplicates must not shrink the next interval.
                    if (added) _lastInkAt = now;
                    if (added) AppendLiveInk(); // O(1) slice, no redraw
                }
                return;
            case DragMode.Erase:
                EraseAt(pos); // drag active, button state unreliable on boards
                return;
        }
    }

    /// <summary>Drag-box end for shapes; Table keeps 4 corners.</summary>
    private void SetShapeEnd(InkPoint end)
    {
        if (_liveStroke == null || _liveStroke.Points.Count < 2) return;
        if (_liveStroke.Kind is ShapeKind.Table or ShapeKind.Subject && _liveStroke.Points.Count >= 4)
        {
            var o = _liveStroke.Points[0];
            _liveStroke.Points[1] = new InkPoint(end.X, o.Y);
            _liveStroke.Points[2] = end;
            _liveStroke.Points[3] = new InkPoint(o.X, end.Y);
        }
        else _liveStroke.Points[1] = end;
    }

    /// <summary>Commits the live stroke (mouse, stylus or finger):
    /// smooths the stored path once, applies shape recognition /
    /// simplification, clears the incremental slices and hands the
    /// stroke to MainWindow. Screen, autosave and export then show
    /// the identical curve.</summary>
    private void FinishLiveStroke()
    {
        FlushLiveInk();
        _inkFeedOwner = null;
        if (_liveStroke == null) { ClearLiveInk(); return; }
        var stroke = _liveStroke;
        // Final stored points = the exact live curve samples the
        // teacher saw (emitted + pending + tip without prediction),
        // never a re-smoothed version: shape cannot change on lift.
        List<InkPoint>? finalSamples = null;
        if (_drag == DragMode.Draw && stroke.Kind == ShapeKind.Freehand
            && stroke.Points.Count > 1 && _liveTipCenter != null)
        {
            var raw = stroke.Points;
            var remaining = raw.Skip(Math.Max(1, _liveCurveIndex)).ToList();
            var tipStart = _liveFinalSamples.Count > 0
                ? _liveFinalSamples[^1] : raw[0];
            finalSamples = new List<InkPoint> { raw[0].Clone() };
            finalSamples.AddRange(_liveFinalSamples.Select(s => s.Clone()));
            finalSamples.AddRange(InkSmoothing.LiveTipSamples(
                tipStart, remaining, predicted: null));
        }
        if (_drag == DragMode.Shape)
            DiagSvc.ShapeSession(
                stroke.Kind.ToString(), IntelligentShapes,
                _diagShapeSamples, _diagShapePaints,
                stroke.Points.Count, NowMs - _diagShapeStartMs);
        _liveStroke = null;
        // Trial6 blink: live D3D ink stays until the committed
        // visual is added (StrokeCompleted below); clearing
        // first presented one frame with no stroke / a
        // different-looking stroke at lift.
        // Table, area-first, no popup: release commits at
        // once in the exact area, last-used rows/cols.
        if (_drag == DragMode.Shape && !IntelligentShapes &&
            stroke.Kind == ShapeKind.Table)
        {
            ClearLiveInk();
            CreateTableImmediately(stroke);
            InvalidateVisual();
            return;
        }
        // (live layer cleared after commit, see below)
        bool bigEnough = stroke.Kind == ShapeKind.Freehand
            ? stroke.Points.Count > 0
            : ShapeSvc.Bounds(stroke) is var b &&
              (stroke.Kind == ShapeKind.Axes
                ? AxesGridFillModule.AxesBoxBigEnough(b.MaxX-b.MinX,b.MaxY-b.MinY)
                : b.MaxX - b.MinX > 2 || b.MaxY - b.MinY > 2);
        // Tap on existing shape (not a drag): discard the tiny
        // live shape, select the hit shape and arm double-tap
        // options (Move/Copy/Duplicate/Delete) as before.
        if (!bigEnough && _drag == DragMode.Shape
            && _shapeTapCandidate is { } tap
            && Strokes.Contains(tap.Hit))
        {
            _shapeTapCandidate = null;
            SetSelection(new[] { tap.Hit },
                showBar: RegisterExistingShapeTap(tap.Hit, tap.Pos));
            ClearLiveInk();
            InvalidateVisual();
            return;
        }
        _shapeTapCandidate = null;
        // Trial6 dot-line: a 1-2 point freehand landing during
        // palm erase is a stray finger dot, never ink; it used
        // to commit and link to remaining writing on release.
        if (bigEnough && stroke.Kind == ShapeKind.Freehand
            && stroke.Points.Count <= 2
            && (_inkPalmActive || _palmActive
                || _inkTwoFingerInert))
        {
            ClearLiveInk(); DrawLiveLayer();
            InvalidateVisual();
            return;
        }
        if (bigEnough)
        {
            if (_drag == DragMode.Shape && IntelligentShapes)
            {
                // Intelligent identification: rough shape snaps to
                // the perfect one; unrecognised ink stays freehand.
                if (ShapeRecognition.Recognize(stroke.Points) is { } rec)
                {
                    stroke.Kind = rec.Kind;
                    stroke.FillColor = AxesGridFillModule.FillForNew(
                        rec.Kind, ShapeFillColor);
                    stroke.NoStroke = LineToolModule.NoStrokeForNew(
                        rec.Kind, ShapeStrokeEnabled, false);
                    stroke.Points = new List<InkPoint> { rec.A, rec.B };
                }
                else
                {
                    stroke.Points = InkSmoothing.Smooth(stroke.Points);
                }
            }
            else if (stroke.Kind == ShapeKind.Polyline)
            {
                var simplified = ShapeRecognition.Simplify(
                    stroke.Points, epsilonPt: 2.5);
                if (simplified.Count >= 2) stroke.Points = simplified;
            }
            else if (stroke.Kind == ShapeKind.Curve)
            {
                stroke.Points = InkSmoothing.Smooth(stroke.Points);
            }
            else if (stroke.Kind == ShapeKind.Freehand)
            {
                if (finalSamples is { Count: >= 2 })
                    stroke.Points = finalSamples;
                // Single-point stroke stays a dot, never dropped.
            }
            if (stroke.Kind == ShapeKind.Freehand
                && stroke.Points.Count > 0)
            {
                // Width/pressure diagnostics (once per stroke):
                // chosen width vs laid width from stored pressure.
                double pSum = 0, pMin = 1, effSum = 0;
                foreach (var pt in stroke.Points)
                {
                    pSum += pt.P;
                    if (pt.P < pMin) pMin = pt.P;
                    effSum += stroke.PressureSensitive
                        ? stroke.Width * InkGeometry.WidthScale(
                              pt.P, stroke.Profile)
                        : stroke.Width;
                }
                int n = stroke.Points.Count;
                DiagSvc.StrokeSession(
                    stroke.IsHighlighterInk ? "Highlighter"
                        : stroke.Pen.ToString(),
                    stroke.Width, effSum / n, pSum / n, pMin, n);
            }
            if (stroke.Kind == ShapeKind.Axes)
                DiagSvc.Artefact(ToolArtefact.AxesShapeCreated,
                    $"box={ShapeSvc.Bounds(stroke)}");
            if (stroke.Kind == ShapeKind.Line)
                DiagSvc.ArtefactCount(
                    ToolArtefact.LineShapeCommitted);
            if (stroke.Kind == ShapeKind.Subject)
                DiagSvc.Artefact(
                    ToolArtefact.SubjectShapeCreated,
                    $"id={stroke.SubjectShapeId} box={ShapeSvc.Bounds(stroke)}");
            DiagSvc.Log("lift",
                $"commit kind={stroke.Kind} " +
                $"points={stroke.Points.Count} " +
                $"liveRenderer={(_d3dActiveStroke ? "D3D" : "WpfVector")}");
            StrokeCompleted?.Invoke(stroke);
            ClearLiveInk();
            DrawLiveLayer();
            // Shape stays selected until unselect: colour/thickness/
            // move/resize from the shape tool right away (priority).
            if (_drag == DragMode.Shape && stroke.IsShape)
                SetSelection(new[] { stroke });
        }
        if (!bigEnough && stroke.Kind == ShapeKind.Axes)
            DiagSvc.Artefact(ToolArtefact.AxesShapeDiscarded,
                $"box={ShapeSvc.Bounds(stroke)} min={AxesGridFillModule.AxesMinBoxPt}");
        if (!bigEnough && stroke.Kind == ShapeKind.Line)
            DiagSvc.ArtefactCount(
                ToolArtefact.LineShapeDiscarded);
        if (!bigEnough) { ClearLiveInk(); DrawLiveLayer(); }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        EndStampTrail();
        bool penMouseUp = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        // Every lift releases mouse capture, even duplicate-
        // flavour lifts: capture left on the canvas routes ALL
        // later toolbar taps to the canvas and no option works
        // (divider hang, Esc only). Touch/pan state is separate
        // from mouse capture and is not disturbed by releasing.
        void ReleaseCapture()
        {
            if (!IsMouseCaptured) return;
            _releasingCapture = true;
            ReleaseMouseCapture();
            _releasingCapture = false;
            DiagSvc.ArtefactCount(ToolArtefact.CaptureReleased);
        }
        if (MultiUp("mouse", e.GetPosition(this), 0,
                PressureOf(e)))
        { ReleaseCapture(); e.Handled = true; return; }
        // Hand pinch lift (Post16Fix6): promoted-mouse alias
        // lift keeps the pair (stylus/touch key still down);
        // a mouse-only member lift ends/suppresses cleanly.
        if (!penMouseUp && e.StylusDevice != null
            && PinchUp("mouse", 0))
        { ReleaseCapture(); e.Handled = true; return; }
        if (!penMouseUp && (_pinchCandidate || _pinchActive
                || _pinchSuppressRemaining))
        { ReleaseCapture(); e.Handled = true; return; }
        if (!penMouseUp && InkPointerUp("mouse", 0,
                e.GetPosition(this)))
        { ReleaseCapture(); e.Handled = true; return; }
        if (_pinchCandidate || _pinchActive
            || (_panOwner?.StartsWith("touch:") ?? false))
        { ReleaseCapture(); e.Handled = true; return; }
        if (_touchWriting) { ReleaseCapture(); e.Handled = true; return; }
        // Duplicate lift must not end a touch-owned edit drag.
        // But a stale touch-edit flag with no drag live must
        // not strand owner/capture either (toolbar hang).
        if (_touchEditing && _drag != DragMode.None)
        { ReleaseCapture(); e.Handled = true; return; }
        if (_touchEditing) _touchEditing = false;
        base.OnMouseLeftButtonUp(e);
        var pos = e.GetPosition(this);
        // Final point at the lift position for every flavour
        // (touch already did this; mouse/stylus truncated the
        // tail on a fast lift).
        AddFinalMousePoint(pos, PressureOf(e));
        _releasingCapture = true;
        ReleaseMouseCapture();
        _releasingCapture = false;
        _swipeGate.Lift();
        if (_geoDrag != GeoDrag.None && !_geoMouseOwned)
        {
            // Touch/stylus owns this instrument press; its own lift
            // finishes it. The duplicate mouse lift ends nothing.
            e.Handled = true;
            return;
        }
        bool geoWasOwned = _geoMouseOwned;
        _geoMouseOwned = false;
        if (GeometryMouseUp(pos))
        {
            e.Handled = true;
            return;
        }
        if (geoWasOwned && GeometryToolPolicy.IsModal(ActiveGeoTool))
        {
            e.Handled = true;
            return;
        }

        switch (_drag)
        {
            case DragMode.PointerPan:
                // Click does nothing now: pointer is for swiping slides
                // and scrolling; zoom lives on the toolbar/Ctrl+wheel.
                break;
            case DragMode.Draw:
            case DragMode.Shape:
                FinishLiveStroke();
                break;
            case DragMode.Erase:
                CommitEraseSession();
                InvalidateVisual(); // duster gone on lift
                break;
            case DragMode.SelectRect:
                CancelOverlayPaint();
                FinishRect();
                break;
            case DragMode.SelectLasso:
                CancelOverlayPaint();
                FinishLasso();
                break;
            case DragMode.SelectMove:
            case DragMode.SelectScale:
            case DragMode.SelectFree:
            case DragMode.SelectRotate:
            case DragMode.TableLine:
                FinishTransformDrag();
                InvalidateVisual();
                break;
        }
        _drag = DragMode.None;
        ReleasePan("mouse"); // flushes coalesced pan notify
        _pointerOwner.Release();
        RaiseSlidingChanged(); // slide ended: cursor back
        e.Handled = true;
    }

    /// <summary>Lift-position point for mouse/stylus drags:
    /// draw appends it, shape endpoint lands on it, eraser
    /// erases under it. No-op for other drags.</summary>
    private void AddFinalMousePoint(Point pos, double pressure)
    {
        if (SelectToolModule.DragMayFeedEveryFlavour(_drag.ToString()))
        { SelectDragTo(pos); return; }
        if (_drag == DragMode.Erase) { EraseAt(pos); return; }
        if (_liveStroke == null) return;
        if (_drag == DragMode.Shape)
        {
            bool freePath = IntelligentShapes ||
                _liveStroke.Kind is ShapeKind.Polyline or ShapeKind.Curve;
            var p = ScreenToPage(pos);
            if (freePath)
            {
                var last = _liveStroke.Points[^1];
                if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) > 0.04)
                    _liveStroke.Points.Add(new InkPoint(p.X, p.Y, pressure));
            }
            else if (_liveStroke.Points.Count > 1)
            {
                var end = new InkPoint(p.X, p.Y);
                if (_liveStroke.Kind == ShapeKind.Square ||
                    (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                    end = ShapeSvc.Constrain(
                        _liveStroke.Kind, _liveStroke.Points[0], end);
                SetShapeEnd(end);
            }
            return;
        }
        if (_drag != DragMode.Draw) return;
        var effective = _snapSegment != null ? SnapToEdge(pos) : pos;
        var page = ScreenToPage(effective);
        var lastPt = _liveStroke.Points[^1];
        if (Math.Abs(page.X - lastPt.X) + Math.Abs(page.Y - lastPt.Y) <= 0.04)
            return;
        double dyn = DynamicPressure(
            new InkPoint(page.X, page.Y), pressure,
            Math.Max(1.0, (DateTime.UtcNow - _lastInkAt).TotalMilliseconds));
        _liveStroke.Points.Add(_snapSegment != null
            ? new InkPoint(page.X, page.Y, dyn)
            : InkSmoothing.FilterPoint(lastPt,
                new InkPoint(page.X, page.Y, dyn)));
        AppendLiveInk();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        var pos = e.GetPosition(this);
        if (CancelCompass()
            || CancelStickyGeometry(GeometryEscapeReason.RightClick))
        {
            // Right-click cancels compass/divider: no ink, back to prior tool.
        }
        else if (Tool != ToolKind.Laser)
            RadialMenuRequested?.Invoke(pos); // Air Command-style quick menu
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton == MouseButton.Middle)
        {
            if (!ClaimPan("middle")) { e.Handled = true; return; }
            RaisePageInteraction();
            _drag = DragMode.MiddlePan;
            _pointerMoved = true;
            RaiseSlidingChanged();
            _downPos = e.GetPosition(this);
            _downOffset = ViewOffset;
            CaptureCanvasMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton == MouseButton.Middle)
        {
            if (_drag == DragMode.MiddlePan) _drag = DragMode.None;
            ReleasePan("middle");
            ReleaseMouseCapture();
            RaiseSlidingChanged();
            e.Handled = true;
        }
    }

}
