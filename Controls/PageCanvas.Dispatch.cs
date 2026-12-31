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
    /// <summary>Ruler/protractor body or rotate handle press:
    /// starts its drag directly (touch/stylus/mouse alike).</summary>
    private bool TryBeginOverlayDrag(Point pos)
    {
        if (Tool == ToolKind.Laser) return false;
        if (NearRulerRotateHandle(pos)) { _drag = DragMode.RulerRotate; return true; }
        if (InsideRulerBody(pos))
        {
            _drag = DragMode.RulerMove;
            _rulerGrabOffset = new Point(pos.X - _rulerCenter.X, pos.Y - _rulerCenter.Y);
            return true;
        }
        if (_protractorVisible && ProtractorModule.NearRotateHandle(
                _protractorCenter.X, _protractorCenter.Y, _protractorAngleDeg, pos.X, pos.Y))
        { _drag = DragMode.ProtractorRotate; return true; }
        if (_protractorVisible && ProtractorModule.NearHub(
                _protractorCenter.X, _protractorCenter.Y, pos.X, pos.Y))
        {
            _drag = DragMode.ProtractorMove;
            _protractorGrabOffset = new Point(pos.X - _protractorCenter.X, pos.Y - _protractorCenter.Y);
            return true;
        }
        return false;
    }

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        if (IsUnderToolbar(e.GetPosition(this)))
        { e.Handled = true; return; } // toolbar press wins
        NoteCanvasInput();
        RaisePageInteraction();
        // PalmFormula owner lock: capture stylus+mouse to
        // the canvas at press start so input cannot wander
        // to toolbar/shell mid-contact. Toolbar rect was
        // already excluded above (toolbar press wins), and
        // the capture watchdog releases any stranded capture.
        try { CaptureStylus(); } catch { }
        CaptureCanvasMouse();
        // Boards also report a finger as a stylus: that promoted
        // event must not end the finger stroke it belongs to
        // (dot-line-dot: middle touch moves were discarded).
        bool isPen = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        LogInput($"stylusDown pen={isPen} id={e.StylusDevice?.Id} " +
                 $"pos={e.GetPosition(this)}", force: true);
        // Fix7 pen return: a real pen down ends any palm
        // session IMMEDIATELY, before geometry/multi/overlay
        // early returns can swallow it and before the raw
        // tracker's 180/450/800 ms holds can delay writing.
        // Multitouch writers live = palm may erase beside
        // them, so only then is the session left alone.
        if (isPen && !(MultiTouchEnabled && MultiTouchActive))
            EndPalmForPenDown("stylus");
        // Eyedropper: a finger reported as stylus picks exactly
        // like touch/mouse. This check was missing, so the finger
        // started ink (pen/highlighter/eraser) or a pinch instead
        // of sampling. A duplicate flavour of a tap that already
        // picked via touch is swallowed the same way.
        if (!isPen && (EyedropperArmed
                || IsEyedropperDuplicate(e.GetPosition(this))))
        {
            TryEyedropperPick(e.GetPosition(this));
            e.Handled = true;
            return;
        }
        // Geometry instrument / ruler / protractor: this press
        // drives it directly. Finger-as-stylus promotion to
        // mouse is unreliable on boards (handled touch can
        // suppress it), which left compass etc. dead.
        // Stale geometry owner (lift event lost / board changed
        // the contact id): never let it hang the instrument —
        // a fresh press with no drag running reclaims it. This
        // was the divider hang: no option worked, Esc only.
        // Same helper on touch/mouse down (GeometryCapturePolicy).
        ClearStaleGeoOwner(e.GetPosition(this), "stylus");
        if (GeometryBlocksInkAt(e.GetPosition(this)))
        {
            // First flavour owns the instrument; a duplicate flavour
            // of the same press is swallowed, never promoted to
            // mouse where it would start an intelligent shape.
            if (!GeoPressOwned
                && GeometryMouseDown(e.GetPosition(this), 0.5))
                _geoStylusId = e.StylusDevice?.Id ?? 0;
            else if (GeoPressOwned)
                DiagSvc.ArtefactCount(
                    ToolArtefact.GeometryPressSwallowed);
            _stylusDown = true;
            WritingStarted?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }
        if (_drag == DragMode.None && TryBeginOverlayDrag(e.GetPosition(this)))
        {
            _geoStylusId = e.StylusDevice?.Id ?? 0;
            _stylusDown = true;
            e.Handled = true;
            return;
        }
        if (MultiDown($"stylus:{e.StylusDevice?.Id ?? 0}",
                e.GetPosition(this), 0, isPen, 0.5))
        { _stylusDown = true; e.Handled = true; return; }
        // Hand pinch (Post16Fix6): this board's fingers arrive
        // as stylusDown pen=False with distinct ids, so a
        // non-pen stylus finger registers for pinch BEFORE the
        // ink-pointer path can make it two-finger inert.
        // Multitouch ON writers already returned via MultiDown
        // above and are never stolen. Alias flavours of the
        // same finger dedupe inside PinchDown; a formed pair
        // swallows every later flavour of its fingers.
        if (!isPen && PinchDown("stylus",
                e.StylusDevice?.Id ?? 0, e.GetPosition(this)))
        { _stylusDown = true; e.Handled = true; return; }
        if (!isPen && (_pinchCandidate || _pinchActive
                || _pinchSuppressRemaining))
        { e.Handled = true; return; }
        // Finger-as-stylus: track every device id. A second
        // distinct finger while the first writes is palm erase,
        // not a second line in the same stroke (v0.7.9). The
        // same finger's duplicate aliases to one pointer.
        if (!isPen && InkPointerDown("stylus",
                e.StylusDevice?.Id ?? 0, e.GetPosition(this)))
        { e.Handled = true; return; }
        // A finger-as-stylus press during any pan (touch or
        // promoted-mouse) that did not form a pinch pair is a
        // duplicate flavour or a guarded second finger:
        // single pan owner wins.
        if (!isPen && _panOwner != null && _panOwner != "inertia")
        { e.Handled = true; return; }
        if (_touchWriting && !isPen) { e.Handled = true; return; }
        // Duplicate flavour of a touch-owned edit drag (shape /
        // select / lasso / table line / ruler): swallow, never
        // promote to a second drag alongside it.
        if (_touchEditing && !isPen) { e.Handled = true; return; }
        if (!isPen && _pointerOwner.Owner == PointerOwner.Touch)
        { e.Handled = true; return; }
        // Finger reported ONLY as stylus (no touch event follows on
        // some boards): write directly from the stylus path instead
        // of relying on mouse promotion, which the handled touch
        // event can suppress. A later touch event adopts this
        // stroke (PromotedFingerId), stylus moves feed it below.
        if (!isPen && Tool == ToolKind.Laser)
        {
            _drag = DragMode.Laser;
            AddLaserPoint(e.GetPosition(this));
            e.Handled = true;
            return;
        }
        if (!isPen && !_touchWriting && _drag == DragMode.None &&
            !PageSwapPending && GeometryAllowsInkAt(e.GetPosition(this)) &&
            Tool is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Eraser)
        {
            // Side of hand reported as one stylus point: raw
            // axes decide instantly, else finger writes.
            var (rawW, rawH) = AdoptRawAxes(e.GetPosition(this));
            if (TryInstantHandErase(e.GetPosition(this), rawW, rawH))
            { _stylusDown = true; e.Handled = true; return; }
            _stylusDown = true;
            BeginTouchInk(e.GetPosition(this), 40, PromotedFingerId,
                          flavour: "stylus");
            e.Handled = true;
            return;
        }
        if (Tool == ToolKind.Pointer && _drag == DragMode.None
            && BeginPointerPan(e.GetPosition(this), "mouse"))
        { _stylusDown = true; e.Handled = true; return; }
        _stylusDown = true;
        if (isPen && (_pinchCandidate || _pinchActive))
        {
            // Real pen wins over a held hand pair at once.
            LogPinch("reject reason=real-pen-down pair reset");
            ResetPinch();
        }
        if (isPen) _realPenDown = true;
        if (_touchWriting)
        {
            EndTouchInk(); // commit finger ink, never discard it
            _pointerOwner.TakeOverByPen();
            LogInput("pen takeover from finger");
        }
        else if (isPen) _pointerOwner.TryClaim(PointerOwner.Stylus);
        // Real pen wins: commit any rub, never erase while writing.
        EndPalmErase(force: isPen);
        if (isPen)
        {
            _inkPointers.Clear();
            _inkPalmSuppressed = false;
            _inkTwoFingerInert = false;
        }
        base.OnStylusDown(e); // promotes to mouse: stylus draws with pen tool
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        // Finger-as-stylus moves: a second device id (or one id
        // alternating between two fingers) is palm erase; its
        // moves must never feed the live stroke (v0.7.9).
        bool isPenMove = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        if (isPenMove) NotePenHover(); // pen near: touch inert
        if (_geoDrag != GeoDrag.None
            && _geoStylusId != (e.StylusDevice?.Id ?? 0)
            && GeometryHardeningModule.MoveMayFeed(true))
        {
            GeometryMouseMove(e.GetPosition(this), leftPressed: true);
            e.Handled = true;
            return;
        }
        if (_geoStylusId is int gsid && gsid == (e.StylusDevice?.Id ?? 0))
        {
            var gp = e.GetPosition(this);
            if (_geoDrag != GeoDrag.None) GeometryMouseMove(gp, leftPressed: true);
            else if (_drag == DragMode.RulerMove)
            { _rulerCenter = new Point(gp.X - _rulerGrabOffset.X, gp.Y - _rulerGrabOffset.Y); InvalidateVisual(); }
            else if (_drag == DragMode.RulerRotate)
            { _rulerAngleDeg = Math.Atan2(gp.Y - _rulerCenter.Y, gp.X - _rulerCenter.X) * 180 / Math.PI; InvalidateVisual(); }
            else if (_drag == DragMode.ProtractorMove && !_touchEditing)
            { _protractorCenter = new Point(gp.X - _protractorGrabOffset.X, gp.Y - _protractorGrabOffset.Y); InvalidateVisual(); }
            else if (_drag == DragMode.ProtractorRotate && !_touchEditing)
            { _protractorAngleDeg = ProtractorModule.AngleFromHandle(_protractorCenter.X, _protractorCenter.Y, gp.X, gp.Y); InvalidateVisual(); }
            e.Handled = true;
            return;
        }
        // Live shape preview feeds from EVERY flavour (endpoint
        // idempotent, freehand distance-guarded): whichever
        // flavour the board keeps sending, the preview follows.
        // Modal compass/divider still owns its press outright.
        if (GeometryToolPolicy.ShapePreviewMayFeed(
                _drag == DragMode.Shape && _liveStroke != null,
                ActiveGeoTool))
        { ShapeDragTo(e.GetPosition(this)); e.Handled = true; return; }
        if (!isPenMove && _touchEditing
            && SelectToolModule.DragMayFeedEveryFlavour(_drag.ToString()))
        { SelectDragTo(e.GetPosition(this)); e.Handled = true; return; }
        if (!isPenMove && _touchEditing) { e.Handled = true; return; }
        if (MultiTouchActive)
        {
            try
            {
                var packets = e.StylusDevice?.GetStylusPoints(this);
                if (packets is { Count: > 0 })
                    foreach (var pkt in packets)
                        MultiMove(
                            $"stylus:{e.StylusDevice?.Id ?? 0}",
                            new Point(pkt.X, pkt.Y), 0,
                            Math.Clamp(pkt.PressureFactor, 0.05, 1));
                else
                    MultiMove($"stylus:{e.StylusDevice?.Id ?? 0}",
                        e.GetPosition(this), 0, 0.5);
            }
            catch
            {
                MultiMove($"stylus:{e.StylusDevice?.Id ?? 0}",
                    e.GetPosition(this), 0, 0.5);
            }
            e.Handled = true;
            return;
        }
        // Hand pinch moves (Post16Fix6): pair members drive
        // zoom / locked pan here, before ink-pointer inert or
        // the writing feed can claim the sample. A lone first
        // finger returns false and writes/pans as before.
        if (!isPenMove && PinchMove("stylus",
                e.StylusDevice?.Id ?? 0, e.GetPosition(this)))
        { e.Handled = true; return; }
        if (!isPenMove && InkPointerMove("stylus",
                e.StylusDevice?.Id ?? 0, e.GetPosition(this)))
        { e.Handled = true; return; }
        // During a touch pan / pinch, promoted stylus moves
        // must not promote into a competing mouse pan.
        if (!isPenMove && (_pinchCandidate || _pinchActive
                || (_panOwner?.StartsWith("touch:") ?? false)))
        { e.Handled = true; return; }
        if (!isPenMove && Tool == ToolKind.Laser && _drag == DragMode.Laser)
        {
            AddLaserPoint(e.GetPosition(this));
            e.Handled = true;
            return;
        }
        // Direct stylus path (no mouse promotion needed): finger
        // strokes started above and pen strokes whose promoted
        // mouse moves were suppressed both keep writing here.
        if (_touchWriting)
        {
            // Feed only if stylus owns the ink feed (or the owner
            // fell silent): ClaimInkFeed inside decides, duplicate
            // flavours never reach pressure/time.
            MoveTouchInk(e.GetPosition(this), 40, flavour: "stylus");
            e.Handled = true;
            return;
        }
        if (!_touchWriting && _drag is DragMode.Draw or DragMode.Erase &&
            _pointerOwner.Owner == PointerOwner.Stylus)
        {
            // ALL coalesced packets (position+pressure each):
            // one point per event faceted fast pen turns.
            try
            {
                var packets = e.StylusDevice?.GetStylusPoints(this);
                if (packets is { Count: > 0 } && _drag == DragMode.Draw)
                {
                    for (int i = 0; i < packets.Count; i++)
                        MoveTouchInk(new Point(packets[i].X, packets[i].Y), 40,
                            Math.Clamp(packets[i].PressureFactor, 0.05, 1.0),
                            packetCount: packets.Count,
                            lastPacket: i == packets.Count - 1,
                            flavour: "stylus");
                    e.Handled = true;
                    return;
                }
            }
            catch { }
            MoveTouchInk(e.GetPosition(this), 40, 0.5,
                         flavour: "stylus");
            e.Handled = true;
            return;
        }
        if (_drag == DragMode.PointerPan && _panOwner == "mouse")
        {
            var pp = e.GetPosition(this);
            if (!_pointerMoved && (pp - _downPos).Length > 5)
            { _pointerMoved = true; RaiseSlidingChanged(); }
            if (_pointerMoved && !_swipeFired)
                SetPanFromDrag(pp, horizontal: false);
            e.Handled = true; return;
        }
        // Shape drag fed directly by stylus moves too: on the
        // weak board the promoted mouse move can lag behind the
        // finger, leaving the preview at its first dot. First
        // stylus id adopts the drag; a second finger's id is
        // ignored (duplicate promoted mouse move is idempotent:
        // rectangle endpoint same, freehand distance-guarded).
        if (_drag == DragMode.Shape && _liveStroke != null)
        {
            int id = e.StylusDevice?.Id ?? 0;
            _shapeStylusId ??= id;
            if (_shapeStylusId == id)
            {
                ShapeDragTo(e.GetPosition(this));
                e.Handled = true;
                return;
            }
        }
        base.OnStylusMove(e);
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        bool isPenUp = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        LogInput($"stylusUp pen={isPenUp} id={e.StylusDevice?.Id}",
                 force: true);
        _stylusDown = false;
        _realPenDown = false;
        if (_geoStylusId is int guid && guid == (e.StylusDevice?.Id ?? 0))
        {
            _geoStylusId = null;
            if (_geoDrag != GeoDrag.None) GeometryMouseUp(e.GetPosition(this));
            else if (_drag is DragMode.RulerMove or DragMode.RulerRotate
                     or DragMode.ProtractorMove or DragMode.ProtractorRotate) _drag = DragMode.None;
            e.Handled = true;
            return;
        }
        if (MultiUp($"stylus:{e.StylusDevice?.Id ?? 0}",
                e.GetPosition(this), 0, 0.5))
        { e.Handled = true; return; }
        // Hand pinch lift (Post16Fix6): pair member / suppressed
        // remainder lifts are consumed here, never ink lifts.
        if (!isPenUp && PinchUp("stylus",
                e.StylusDevice?.Id ?? 0))
        { e.Handled = true; return; }
        // Palm lift: ends below 3 pointers, one undo (v0.7.9).
        if (!isPenUp && InkPointerUp("stylus",
                e.StylusDevice?.Id ?? 0,
                e.GetPosition(this)))
        { e.Handled = true; return; }
        ReleaseInkFeed("stylus");
        if (_touchWriting && _touchWritingId == PromotedFingerId)
        {
            MoveTouchInk(e.GetPosition(this), 40, flavour: "stylus");
            EndTouchInk();
            e.Handled = true;
            return;
        }
        if (_drag == DragMode.PointerPan && _panOwner == "mouse")
        {
            _drag = DragMode.None; ReleasePan("mouse");
            RaiseSlidingChanged(); e.Handled = true; return;
        }
        if (_touchEditing
            && SelectToolModule.DragMayFeedEveryFlavour(_drag.ToString()))
            SelectDragTo(e.GetPosition(this)); // lift endpoint, touch lift finishes
        base.OnStylusUp(e);
        // Hand may still be rubbing after the stylus lifts: its touch
        // contacts were tracked all along, so the duster can start now
        // without the teacher lifting and re-touching.
        if (_contacts.Count > 0) TryStartPalmErase();
    }

    protected override void OnStylusLeave(StylusEventArgs e)
    {
        // Always clear stylus flags (v0.7.5): a flag left set by a
        // leave mid-drag blocked touch/palm input afterwards. A
        // promoted-finger stroke is committed, never left hanging;
        // a real pen stroke keeps its drag (capture may return),
        // only the down flags reset.
        _stylusDown = false;
        _realPenDown = false;
        if (MultiUp($"stylus:{e.StylusDevice?.Id ?? 0}",
                e.GetPosition(this), 0, 0.5))
        { base.OnStylusLeave(e); return; }
        if (e.StylusDevice?.TabletDevice?.Type
                != TabletDeviceType.Stylus
            && PinchUp("stylus", e.StylusDevice?.Id ?? 0))
        { base.OnStylusLeave(e); return; }
        if ((_inkPalmActive || _inkPalmSuppressed || _inkTwoFingerInert
                || _rawPalmActive)
            && InkPointerUp("stylus", e.StylusDevice?.Id ?? 0,
                            e.GetPosition(this)))
        { base.OnStylusLeave(e); return; }
        ReleaseInkFeed("stylus");
        if (_touchWriting && _touchWritingId == PromotedFingerId)
            EndTouchInk();
        base.OnStylusLeave(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        // Capture lost mid-drag (board/OS stole it): finish the
        // stroke/erase instead of leaving it hanging forever.
        // Our own release on mouse-up is flagged and ignored.
        if (!_releasingCapture &&
            _drag is DragMode.PointerPan or DragMode.MiddlePan)
        {
            _drag = DragMode.None;
            _pointerMoved = false;
            ReleasePan(null);
            RaiseSlidingChanged();
        }
        else if (!_releasingCapture &&
            _drag is DragMode.Draw or DragMode.Shape or DragMode.Erase
                or DragMode.SelectMove or DragMode.SelectScale or DragMode.SelectFree
                or DragMode.SelectRotate or DragMode.TableLine)
        {
            LogInput("lost mouse capture, finishing drag");
            if (_drag == DragMode.Erase)
            {
                CommitEraseSession();
                InvalidateVisual();
            }
            else if (_drag is DragMode.Draw or DragMode.Shape)
                FinishLiveStroke();
            else FinishTransformDrag();
            _drag = DragMode.None;
            _pointerOwner.Release();
            _stylusDown = false;
        }
        else if (!_releasingCapture &&
            _drag is DragMode.SelectRect or DragMode.SelectLasso)
        {
            CancelOverlayPaint();
            if (_drag == DragMode.SelectRect) FinishRect();
            else FinishLasso();
            _drag = DragMode.None;
            _pointerOwner.Release();
            _stylusDown = false;
        }
        else if (!_releasingCapture &&
            _drag is DragMode.RulerMove or DragMode.RulerRotate
                or DragMode.ProtractorMove or DragMode.ProtractorRotate or DragMode.Laser)
        {
            _drag = DragMode.None;
            _pointerOwner.Release();
            _stylusDown = false;
            InvalidateVisual();
        }
        else if (_drag == DragMode.None) _stylusDown = false;
        if (!_releasingCapture)
        {
            // Instrument drag cannot outlive capture loss.
            _geoDrag = GeoDrag.None;
            _geoStylusId = null;
            _geoTouchId = null;
            _geoMouseOwned = false;
        }
        base.OnLostMouseCapture(e);
    }

    /// <summary>Stylus is actively laying ink (suppresses palm erase).
    /// Mere stylus-down state must not block hand-rub detection.</summary>
    // A finger stroke started by its promoted stylus event sets
    // _stylusDown too; that is TOUCH writing, not a real pen, and
    // must never suppress palm erase (v0.7.7).
    private bool StylusWriting => _stylusDown && !_touchWriting &&
        _drag is DragMode.Draw or DragMode.Shape or DragMode.Erase;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (IsUnderToolbar(e.GetPosition(this)))
        {
            // Trapped toolbar press (stale capture): clear
            // owner/capture, never annotate behind the glass.
            ReleaseStaleCaptureForToolbarPress(
                pressInToolbarRect: true);
            e.Handled = true;
            return;
        }
        NoteCanvasInput();
        RaisePageInteraction();
        // Finger promoted to mouse: track it. A second finger's
        // mouse-down far from the writer is palm erase; the same
        // finger's promotion aliases to one pointer (v0.7.9).
        // A real pen's promotion is not a finger pointer.
        bool penMouse = e.StylusDevice?.TabletDevice?.Type
            == TabletDeviceType.Stylus;
        if (MultiDown("mouse", e.GetPosition(this), 0,
                penMouse, PressureOf(e)))
        { CaptureCanvasMouse(); e.Handled = true; return; }
        // Promoted mouse duplicate of an eyedropper tap that
        // already picked via touch/stylus: swallow, never ink.
        // (Real mouse and real pen presses are untouched.)
        if (!penMouse && e.StylusDevice != null
            && IsEyedropperDuplicate(e.GetPosition(this)))
        { e.Handled = true; return; }
        // Hand pinch alias (Post16Fix6): a PROMOTED mouse press
        // (StylusDevice present, not a real pen, never a real
        // mouse) registers as its finger's flavour so the same
        // finger's stylus/touch down dedupes against it, and a
        // mouse-first finger can pair with a stylus second
        // finger. A formed pair swallows this flavour whole.
        if (!penMouse && e.StylusDevice != null
            && PinchDown("mouse", 0, e.GetPosition(this)))
        { CaptureCanvasMouse(); e.Handled = true; return; }
        if (!penMouse && (_pinchCandidate || _pinchActive
                || _pinchSuppressRemaining))
        { e.Handled = true; return; }
        if (!penMouse && InkPointerDown("mouse", 0,
                e.GetPosition(this)))
        { e.Handled = true; return; }
        // Trial7 writing gate: while palm erasing, a
        // non-pen mouse press feeds the eraser position
        // (InkPointerDown above) and never starts a stroke
        // through the switch below. Real pen still wins
        // via OnStylusDown.
        if (!penMouse && (_rawPalmActive || _palmActive))
        {
            FeedRawPalmPosition(e.GetPosition(this),
                                "mouseDown");
            e.Handled = true;
            return;
        }
        // No competing pan: a press during a touch pan / pinch
        // / existing mouse pan is a duplicate flavour or second
        // finger (single pan owner). Pinch itself is handled
        // above for promoted flavours only.
        if (_pinchCandidate || _pinchActive
            || (_panOwner != null && _panOwner != "mouse"
                && _panOwner != "inertia")
            || _drag is DragMode.PointerPan or DragMode.MiddlePan)
        { e.Handled = true; return; }
        // Promoted mouse event for the writing finger: touch owns
        // this stroke, promotion must not end/restart it.
        if (_touchWriting) { e.Handled = true; return; }
        // Stale touch-edit flag with no drag live (missed/id-
        // changed touch lift): self-heal, never silence the
        // next press/preview forever.
        if (_touchEditing && _drag == DragMode.None)
        { _touchEditing = false; _touchId = null; }
        // Same for a touch-owned edit/overlay drag (shape, select,
        // lasso, table line, ruler, protractor): the promoted
        // mouse duplicate must not restart it or start another.
        if (_touchEditing
            || _drag is DragMode.RulerMove or DragMode.RulerRotate
                or DragMode.ProtractorMove or DragMode.ProtractorRotate)
        { e.Handled = true; return; }
        // Second finger (promoted mouse) landing far from the
        // current transform/select/shape drag: finish/cancel that
        // drag and swallow this press. Without this the press
        // restarted the drag at the second finger (same-flavour
        // claim succeeds), corrupting the snapshot/undo. A
        // same-finger duplicate flavour lands on the drag point
        // and keeps the existing adoption behaviour.
        if (!penMouse && _drag is DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectFree or DragMode.SelectRotate
                or DragMode.TableLine or DragMode.SelectRect
                or DragMode.SelectLasso or DragMode.Shape)
        {
            var dragPage = _drag switch
            {
                DragMode.SelectRect => _selectRectCurrent,
                DragMode.SelectLasso when _lassoPoints.Count > 0 =>
                    new Point(_lassoPoints[^1].X, _lassoPoints[^1].Y),
                DragMode.Shape when _liveStroke is { Points.Count: > 0 } =>
                    new Point(_liveStroke.Points[^1].X,
                              _liveStroke.Points[^1].Y),
                _ => _lastPagePos,
            };
            var dragScreen = PageToScreen(dragPage.X, dragPage.Y);
            if ((e.GetPosition(this) - dragScreen).Length > 32)
            {
                EndDragForSecondFinger();
                e.Handled = true;
                return;
            }
        }
        // First flavour owns the drag; a promoted duplicate from
        // another flavour is ignored, never a restart.
        var flavour = e.StylusDevice != null
            ? PointerOwner.Stylus : PointerOwner.Mouse;
        if (_drag != DragMode.None &&
            !_pointerOwner.TryClaim(flavour))
        { e.Handled = true; return; }
        _pointerOwner.TryClaim(flavour);
        base.OnMouseLeftButtonDown(e);
        var pos = e.GetPosition(this);
        if (TryEyedropperPick(pos)) { e.Handled = true; return; }
        _inertiaTimer.Stop();
        _downPos = pos;
        _downOffset = ViewOffset;
        _pointerMoved = false;
        _downAt = DateTime.UtcNow;
        _swipeFired = false;
        _snapSegment = null;
        // Stale geometry owner reclaim, same as stylus/touch:
        // a lost lift must not leave GeoPressOwned true forever.
        ClearStaleGeoOwner(pos, "mouse");

        // Slide bitmap still loading: previous page is on screen, so ink
        // tools pause briefly (pan/zoom still work) — no wrong-page ink.
        // No capture taken for a paused press: stranded capture
        // would steal the next toolbar/tab tap.
        if (PageSwapPending && Tool is ToolKind.Pen or ToolKind.Highlighter
                or ToolKind.Shapes or ToolKind.Eraser or ToolKind.Select
                or ToolKind.Lasso or ToolKind.Stamp or ToolKind.Text)
        {
            _drag = DragMode.None;
            e.Handled = true;
            return;
        }

        // Geometry-box tools win over ink tools while active.
        // Modal compass/divider (and an edge instrument's body)
        // own EVERY press: if touch/stylus already owns this press,
        // the promoted mouse duplicate is swallowed here — it must
        // never fall through to Shapes/intelligent-shape writing
        // alongside the instrument (board regression).
        // Capture is taken only AFTER these checks, and only
        // when this press actually starts the instrument: a
        // duplicate modal press capturing the mouse was one path
        // to the low-end compass/divider trap (later toolbar/tab
        // clicks routed to the canvas).
        if (Tool != ToolKind.Laser && GeometryBlocksInkAt(pos))
        {
            WritingStarted?.Invoke(this, EventArgs.Empty);
            bool ownedBefore = GeoPressOwned;
            bool started = !ownedBefore
                && GeometryMouseDown(pos, PressureOf(e));
            if (started) _geoMouseOwned = true;
            else if (ownedBefore)
                DiagSvc.ArtefactCount(
                    ToolArtefact.GeometryPressSwallowed);
            if (GeometryCapturePolicy.MouseCaptureAllowed(
                    geometryBlocksInk: true, ownedBefore, started))
            {
                CaptureCanvasMouse();
                DiagSvc.ArtefactCount(
                    ToolArtefact.CaptureOwnerClaimed);
            }
            e.Handled = true;
            return;
        }
        CaptureCanvasMouse();
        DiagSvc.ArtefactCount(ToolArtefact.CaptureOwnerClaimed);
        // Overlay handles win over tools (but not over the laser).
        if (Tool != ToolKind.Laser && NearRulerRotateHandle(pos))
        {
            _drag = DragMode.RulerRotate;
        }
        else if (Tool != ToolKind.Laser && InsideRulerBody(pos))
        {
            _drag = DragMode.RulerMove;
            _rulerGrabOffset = new Point(pos.X - _rulerCenter.X, pos.Y - _rulerCenter.Y);
        }
        else if (Tool != ToolKind.Laser && _protractorVisible &&
                 ProtractorModule.NearRotateHandle(_protractorCenter.X, _protractorCenter.Y, _protractorAngleDeg, pos.X, pos.Y))
        {
            _drag = DragMode.ProtractorRotate;
        }
        else if (Tool != ToolKind.Laser && _protractorVisible &&
                 ProtractorModule.NearHub(_protractorCenter.X, _protractorCenter.Y, pos.X, pos.Y))
        {
            _drag = DragMode.ProtractorMove;
            _protractorGrabOffset = new Point(pos.X - _protractorCenter.X, pos.Y - _protractorCenter.Y);
        }
        else
        {
            if (Tool is ToolKind.Pen or ToolKind.Highlighter
                    or ToolKind.Shapes or ToolKind.Eraser or ToolKind.Lasso
                    or ToolKind.Stamp or ToolKind.Text)
                WritingStarted?.Invoke(this, EventArgs.Empty);
            switch (Tool)
            {
                case ToolKind.Pointer:
                    // Click a shape/art to select + edit it (move,
                    // resize, rotate); empty area swipes/scrolls.
                    if (TryBeginShapeEdit(pos)) break;
                    if (ClaimPan("mouse"))
                        _drag = DragMode.PointerPan;
                    break;
                case ToolKind.Pen:
                    // Pen always writes, even on a table line.
                    // Only Pointer grabs/slides a table line.
                    goto case ToolKind.Highlighter;
                case ToolKind.Highlighter:
                    if (HasSelection) ClearSelection();
                    _liveStrokeStartedUtc = DateTime.UtcNow;
                    bool snapped = Tool == ToolKind.Pen && TryBeginEdgeSnap(pos);
                    _liveStroke = NewStroke(snapped ? SnapToEdge(pos) : pos, PressureOf(e));
                    _drag = DragMode.Draw;
                    BeginInkTracking(pos,
                        e.StylusDevice != null ? "stylus" : "mouse");
                    BeginLiveInk();
                    break;
                case ToolKind.Shapes:
                {
                    // Click an existing shape/stamp/geometry ink to
                    // select + modify it right here (colour/thickness
                    // from the shape picker, drag move/resize) — no
                    // pointer-tool detour, no delete-and-redraw.
                    // Empty area creates a new shape as before.
                    if (TryPolygonFillPress(pos)) break;
                    // Move only in Move mode; otherwise a drag
                    // always draws a NEW shape, even over an
                    // existing shape. A tap (not drag) on an
                    // existing shape still arms double-tap
                    // options via the tap candidate.
                    // Dotted-boundary dots grab from Shape tool
                    // itself, Move mode or not; body drag still
                    // draws a new shape unless Move is armed.
                    if (_selected.Count > 0
                        && _selected.All(st => st.IsShape)
                        && TryGrabSelection(pos, handlesOnly: true))
                        break;
                    if (_shapeMoveArmed
                        && TryBeginShapeEdit(pos, shapesOnly: true))
                        break;
                    _shapeTapCandidate =
                        HitStroke(pos, shapesOnly: true) is { } hit
                            ? (hit, pos) : null;
                    BeginShapeDrag(pos);
                    break;
                }
                case ToolKind.Stamp:
                    BeginStampTrail(pos);
                    break;
                case ToolKind.Text:
                    RequestTextTap(pos);
                    break;
                case ToolKind.Eraser:
                    _drag = DragMode.Erase;
                    BeginEraseSession();
                    EraseAt(pos);
                    break;
                case ToolKind.Select:
                    BeginSelect(pos);
                    break;
                case ToolKind.Lasso:
                    BeginLasso(pos);
                    break;
                case ToolKind.Laser:
                    _drag = DragMode.Laser;
                    AddLaserPoint(pos);
                    break;
            }
        }
        e.Handled = true;
    }

    /// <summary>Topmost stroke under the point (shapes first-class:
    /// click selects for editing, Note-style).</summary>
    private Stroke? HitStroke(Point screenPos, bool shapesOnly = false)
    {
        var page = ScreenToPage(screenPos);
        double tol = 14.0 / Math.Max(0.2, ViewScale);
        for (int i = Strokes.Count - 1; i >= 0; i--)
        {
            if (shapesOnly && !Strokes[i].IsShape) continue;
            // Shapes only: a table's cell interior is a hit, so
            // interior press selects/moves/scales the whole table.
            // Pointer/Select keep the line-only table rule.
            if (ShapeSvc.HitTest(Strokes[i], page.X, page.Y, tol,
                    includeTableInterior: shapesOnly))
                return Strokes[i];
        }
        return null;
    }

}
