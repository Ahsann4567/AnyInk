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
    // ----- Wheel: scroll within page, slide change at the edge -----

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        _lastWheelUtc = DateTime.UtcNow;
        bool ctrlWheel = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (!ctrlWheel)
        {
            _wheelSlideUntil = DateTime.UtcNow.AddMilliseconds(300);
            RaiseSlidingChanged();
        }
        var pos = e.GetPosition(this);
        bool ctrl = ctrlWheel;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (!ctrl && GeometryMouseWheel(pos, e.Delta, shift))
        {
            // geometry overlay rotated
        }
        else if (_rulerVisible && !ctrl && (InsideRulerBody(pos) || NearRulerRotateHandle(pos)))
        {
            _rulerAngleDeg += (e.Delta > 0 ? 2 : -2) * (shift ? 5 : 1);
            InvalidateVisual();
        }
        else if (ctrl)
        {
            ZoomAt(pos, e.Delta > 0 ? 1.12 : 1 / 1.12);
        }
        else if (shift)
        {
            RequestWheelPageChange(e.Delta); // Shift+wheel = direct slide change
        }
        else
        {
            double pageH = PageSizePt.Height * ViewScale;
            if (LockMode == MoveLock.Locked)
            {
                RequestWheelPageChange(e.Delta);
            }
            else if (pageH <= ActualHeight + 1)
            {
                // Whole page fits: wheel changes the slide directly.
                RequestWheelPageChange(e.Delta);
            }
            else
            {
                // Tall page (e.g. portrait A4 at Fit Width): wheel scrolls
                // through the page first, stopping exactly flush at the
                // top/bottom edge (zero blank); only the next notch at
                // the edge changes the slide.
                double maxY = 0;                               // top edge flush
                double minY = ActualHeight - pageH;            // bottom edge flush
                if (e.Delta < 0 && ViewOffset.Y <= minY + 0.5)
                {
                    RequestWheelPageChange(e.Delta);
                }
                else if (e.Delta > 0 && ViewOffset.Y >= maxY - 0.5)
                {
                    RequestWheelPageChange(e.Delta);
                }
                else
                {
                    double newY = Math.Clamp(ViewOffset.Y + e.Delta, minY, maxY);
                    ViewOffset = ClampedOffset(new Point(ViewOffset.X, newY));
                    // Frame-coalesced: rapid wheel notches update
                    // the offset every time but paint/notify once
                    // per frame (weak-PC scroll hitch).
                    RequestPanNotify();
                }
            }
        }
        e.Handled = true;
    }

    private void RequestWheelPageChange(int delta)
    {
        // Delta accumulator + 90ms cooldown (SlideSpeedPolicy):
        // one notch flips one slide, trackpad deltas add up, a
        // fast flick flips again promptly instead of hitting
        // the old flat 350ms ignore window.
        int direction = _wheelSlides.Add(delta, NowMs);
        if (direction != 0) PageChangeRequested?.Invoke(direction);
    }

    // ----- Touch: the selected tool decides what one finger does.
    // Pen/highlighter/eraser + one finger WRITES (passive/silicone
    // stylus included — it reports as touch); Pointer + finger pans /
    // swipes slides; Select/Lasso edit. 2+ fingers / hand rub =
    // automatic eraser, lift = pen again. A resting palm while the
    // stylus writes is tracked only: no ink, no pan, no erase. -----

    private static double ContactSize(TouchEventArgs e, UIElement relativeTo)
    {
        try
        {
            var size = e.GetTouchPoint(relativeTo).Size;
            return Math.Max(size.Width, size.Height);
        }
        catch { return 0; } // board does not report contact size
    }

    /// <summary>Both contact axes (WPF DIP) for the
    /// PalmFormula WPF threshold (width&gt;54, height&gt;81).
    /// 0x0 when the board reports no size: cluster fallback.</summary>
    private static (double Width, double Height) ContactBounds(
        TouchEventArgs e, UIElement relativeTo)
    {
        try
        {
            var size = e.GetTouchPoint(relativeTo).Size;
            return (size.Width, size.Height);
        }
        catch { return (0, 0); }
    }

    /// <summary>One finger begins ink/erase with the selected tool,
    /// exactly like the stylus path (same stroke, same commit).</summary>
    private void BeginTouchInk(Point pos, double contactSize, int touchId,
                               string flavour = "touch")
    {
        if (IsUnderToolbar(pos)) return;
        // Trial5 dot-link guard + trial7 writing gate:
        // while palm erasing (raw HID single-big-contact
        // included), no touch ink/erase/stamp starts — the
        // hand must erase, never draw (trial6: hand wrote
        // because BeginTouchInk had no raw-palm gate).
        if (_rawPalmActive || _palmActive || _inkPalmActive)
        {
            DiagSvc.Log("palm",
                "dot-link guard: touch ink blocked during palm erase");
            return;
        }
        if (Tool is ToolKind.Pen or ToolKind.Highlighter
            && HasSelection) ClearSelection();
        _liveStrokeStartedUtc = DateTime.UtcNow;
        WritingStarted?.Invoke(this, EventArgs.Empty);
        _pointerOwner.TryClaim(PointerOwner.Touch);
        _touchWriting = true;
        _touchWritingId = touchId;
        _touchId = touchId;
        if (Tool == ToolKind.Stamp)
        {
            _touchWriting = false;
            _touchWritingId = null;
            BeginStampTrail(pos);
            return;
        }
        if (Tool == ToolKind.Text)
        {
            _touchWriting = false;
            _touchWritingId = null;
            RequestTextTap(pos);
            return;
        }
        if (Tool == ToolKind.Eraser)
        {
            _drag = DragMode.Erase;
            BeginEraseSession();
            EraseAt(pos);
            return;
        }
        // Pen (finger/stylus/mouse) always writes, even on a
        // table line; only Pointer grabs/slides a line.
        bool snapped = Tool == ToolKind.Pen && TryBeginEdgeSnap(pos);
        _snapSegment = snapped ? _snapSegment : null;
        _liveStroke = NewStroke(snapped ? SnapToEdge(pos) : pos,
                                InkDynamics.FingerPressure(contactSize));
        _drag = DragMode.Draw;
        BeginInkTracking(pos, flavour);
        BeginLiveInk();
    }

    private void MoveTouchInk(Point pos, double contactSize,
                              double? pressureOverride = null,
                              int packetCount = 1,
                              bool lastPacket = true,
                              string flavour = "touch")
    {
        if (IsUnderToolbar(pos)) return; // no ink under glass
        if (_drag == DragMode.Erase)
        {
            EraseAt(pos);
            return;
        }
        if (_drag != DragMode.Draw || _liveStroke == null) return;
        if (_touchResumeGap)
        {
            _touchResumeGap = false;
            // Finger moved while a ghost/second contact suspended
            // writing: start a fresh stroke here instead of drawing
            // a straight chord across the gap. Small movement just
            // continues the same stroke.
            var lastScreen = PageToScreen(_liveStroke.Points[^1].X,
                                          _liveStroke.Points[^1].Y);
            if ((pos - lastScreen).Length > 24)
            {
                int id = _touchWritingId ?? PromotedFingerId;
                EndTouchInk();
                BeginTouchInk(pos, contactSize, id, flavour);
                return;
            }
        }
        // Single-owner feed + dedupe BEFORE pressure/time: a
        // duplicate flavour sample must not refresh _lastInkAt or
        // _lastInkPagePos, or the next real sample's full step
        // over a tiny interval reads as a speed spike and thins.
        if (!ClaimInkFeed(flavour)) return;
        var effective = _snapSegment != null ? SnapToEdge(pos) : pos;
        var target = ScreenToPage(effective);
        var last = _liveStroke.Points[^1];
        if (InkDynamics.IsDuplicateSample(
                last.X, last.Y,
                _lastInkPagePos.X, _lastInkPagePos.Y,
                target.X, target.Y))
            return;
        var now = DateTime.UtcNow;
        double elapsedMs = Math.Max(1.0,
            (now - _lastInkAt).TotalMilliseconds);
        if (lastPacket) _lastInkAt = now;
        double sampleMs = elapsedMs / Math.Max(1, packetCount);
        double pressure = DynamicPressure(
            new InkPoint(target.X, target.Y),
            pressureOverride ?? InkDynamics.FingerPressure(contactSize),
            sampleMs);
        // NO collinear subdivision: SegmentSamples curves between
        // real samples; fake straight points faceted every turn.
        var filtered = _snapSegment != null
            ? new InkPoint(target.X, target.Y, pressure)
            : InkSmoothing.FilterPoint(last,
                  new InkPoint(target.X, target.Y, pressure), sampleMs);
        if (Math.Abs(filtered.X - last.X) +
            Math.Abs(filtered.Y - last.Y) > 0.04)
            _liveStroke.Points.Add(filtered);
        AppendLiveInk(); // frame-coalesced render
    }

    private void EndTouchInk()
    {
        _inkFeedOwner = null;
        _touchWriting = false;
        _touchWritingId = null;
        _touchSuspended = false;
        _touchResumeGap = false;
        if (_pointerOwner.Owner == PointerOwner.Touch)
            _pointerOwner.Release();
        if (_drag == DragMode.Draw)
            FinishLiveStroke();
        else if (_drag == DragMode.Shape)
            // TS-07: a touch shape drag used to be dropped here
            // with _drag None but _liveStroke orphaned (never
            // committed, live visuals never cleared). Commit it
            // as a shape, exactly like a Draw drag.
            FinishLiveStroke();
        else if (_drag == DragMode.Erase)
        {
            CommitEraseSession();
            InvalidateVisual();
        }
        _drag = DragMode.None;
        _snapSegment = null;
    }

    // ----- Raw WM_POINTER fast path (Note raw-touch method, own
    // code): Windows delivers WM_POINTER before WPF promotes the
    // contact to touch/stylus/mouse. A sole touch contact with an
    // ink tool starts ink at once; the WPF touch event that
    // follows adopts the stroke (existing adoption logic), so
    // palm/finger rules are unchanged. Raw updates feed the live
    // drag (ink, eraser, shape, selection, pan/file movement)
    // with every coalesced sample; the later WPF move for the
    // same position is filtered as a duplicate by the existing
    // distance/idempotence guards. Nothing is marked handled at
    // the window level, so toolbar/popovers keep working. -----
    private readonly HashSet<int> _rawPointersDown = new();
    private int? _rawWriterId;

    private bool BeginPointerPan(Point pos, string owner)
    {
        if (Tool != ToolKind.Pointer || PageSwapPending) return false;
        if (TryBeginShapeEdit(pos)) return true;
        if (!ClaimPan(owner)) return false;
        _drag = DragMode.PointerPan;
        _downPos = pos; _downOffset = ViewOffset;
        _pointerMoved = false; _downAt = DateTime.UtcNow;
        _swipeFired = false;
        return true;
    }

    public void RawPointerDown(int pointerId, bool isTouch, Point pos,
                               double contactSize)
    {
        if (IsUnderToolbar(pos)) return;
        // Fix7 pen return on the fastest flavour too: fresh
        // small down after lift ends palm before the eraser
        // feed can swallow the returning writer.
        TryEndPalmForFreshDown(pos, contactSize, "rawDown");
        // Trial7: hand pointer feeds palm eraser position.
        if (FeedRawPalmPosition(pos, "rawDown")) return;
        NoteRawContactSize(pos, contactSize);
        // Multitouch owns contacts via WPF touch/stylus; raw
        // size cached above so MultiDown can adopt it.
        if (MultiTouchEnabled) return;
        bool otherDown = _rawPointersDown.Count > 0
            || _contacts.Count > 0 || _touchWriting;
        _rawPointersDown.Add(pointerId);
        // Modal compass/divider owns the press: no raw pan/ink/shape
        // alongside it; the WPF flavour starts the instrument.
        if (GeometryToolPolicy.IsModal(ActiveGeoTool)) return;
        // Stamp excluded: a raw start + WPF touch would place two.
        if (isTouch && !otherDown && _drag == DragMode.None
            && BeginPointerPan(pos, "mouse"))
        { RaisePageInteraction(); return; }
        bool inkTool = Tool is ToolKind.Pen or ToolKind.Highlighter
            or ToolKind.Eraser;
        if (!PerfPolicy.RawPointerMayStartInk(
                isTouch, inkTool, PageSwapPending,
                _drag != DragMode.None, otherDown, EyedropperArmed,
                GeometryBlocksInkAt(pos)))
            return;
        RaisePageInteraction();
        _rawWriterId = pointerId;
        // Negative sentinel id: never collides with a WPF touch id;
        // adoption swaps in the real id when the touch event lands.
        BeginTouchInk(pos, contactSize, -1000 - pointerId,
                      flavour: "raw");
    }

    public void RawPointerMove(int pointerId, Point pos,
                               double contactSize,
                               int packetCount = 1,
                               bool lastPacket = true)
    {
        // Trial7: fastest hand samples feed the eraser.
        if (FeedRawPalmPosition(pos, "rawMove")) return;
        NoteRawContactSize(pos, contactSize);
        if (!_rawPointersDown.Contains(pointerId)) return;
        // Only the owning contact feeds the drag: a second
        // finger/palm/pen landing mid-drag must not hijack the
        // stroke, erase, shape or pan at its own position.
        if (_rawPointersDown.Count > 1
            && _rawWriterId != pointerId) return;
        if (_geoDrag != GeoDrag.None)
        {
            // Fastest samples feed the instrument (compass radius /
            // sweep, divider) directly; the owning WPF flavour's
            // duplicate move at the same spot is idempotent.
            GeometryMouseMove(pos, leftPressed: true);
            return;
        }
        switch (_drag)
        {
            case DragMode.Draw:
                if (_touchWriting)
                    MoveTouchInk(pos, contactSize,
                                 packetCount: packetCount,
                                 lastPacket: lastPacket,
                                 flavour: "raw");
                break;
            case DragMode.Erase:
                EraseAt(pos);
                break;
            case DragMode.Shape:
            case DragMode.SelectRect:
            case DragMode.SelectLasso:
            case DragMode.SelectMove:
            case DragMode.SelectScale:
            case DragMode.SelectFree:
            case DragMode.SelectRotate:
            case DragMode.TableLine:
                SelectDragTo(pos);
                break;
            case DragMode.PointerPan:
                if (!_swipeFired && _panOwner == "mouse")
                    SetPanFromDrag(pos, horizontal: false);
                break;
            case DragMode.MiddlePan:
                if (_panOwner == "middle") SetPanFromDrag(pos);
                break;
            case DragMode.Laser:
                AddLaserPoint(pos);
                break;
        }
    }

    public void RawPointerUp(int pointerId)
    {
        _rawPointersDown.Remove(pointerId);
        if (_rawWriterId == pointerId)
        {
            _rawWriterId = null;
            // Raw feed ended: the adopting touch flavour feeds
            // from its next move, no silence wait.
            ReleaseInkFeed("raw");
        }
        // Lift/commit stays on the WPF touch path (one commit,
        // palm bookkeeping intact); raw only starts/feeds.
    }

    protected override void OnTouchDown(TouchEventArgs e)
    {
        if (IsUnderToolbar(e.GetTouchPoint(this).Position))
        { e.Handled = true; return; } // toolbar press wins
        NoteCanvasInput();
        RaisePageInteraction();
        var touchBounds = ContactBounds(e, this);
        if (MultiDown($"touch:{e.TouchDevice.Id}",
                e.GetTouchPoint(this).Position,
                ContactSize(e, this), isPen: false,
                InkDynamics.FingerPressure(ContactSize(e, this)),
                touchBounds.Width, touchBounds.Height))
        {
            e.TouchDevice.Capture(this);
            e.Handled = true;
            return;
        }
        // Always track contacts, even while the stylus is down: if the
        // stylus lifts mid-rub the hand is already known. Handled=true
        // prevents mouse promotion; finger ink is handled explicitly
        // here so it can never double-draw through promotion.
        _inertiaTimer.Stop();
        // Fresh touch after a rub (v0.7.11): reset BEFORE tracking
        // so this finger is never rejected as a blob/second
        // contact against a phantom remainder — it writes on
        // this first touch, not the second. Same for a palm
        // silent >80 ms (missed lifts).
        if ((_inkPalmSuppressed && !_inkPalmActive)
            || (!_rawPalmActive
                && (_inkPalmActive || _palmActive)
                && _lastPalmActivityUtc != DateTime.MinValue
                && (DateTime.UtcNow - _lastPalmActivityUtc)
                    .TotalMilliseconds
                    >= InkPointerTracker.PalmStaleResetMs))
            ForceResetPalmState("fresh touch after palm erase");
        // Stale palmActive (missed lift): clean up before
        // anything. Raw palm exempt: RawHid owns its lift.
        if (!_rawPalmActive && _palmActive
            && PalmLogic.IsStale(_lastPalmActivityUtc,
                                 DateTime.UtcNow))
        {
            LogInput("stale palm cleanup", force: true);
            EndPalmErase();
            TrackTouchClear();
            _touchId = null;
        }
        var pos = e.GetTouchPoint(this).Position;
        // Stale contacts (missed TouchUp/Leave) made every new
        // finger a 'second contact' -> palm candidate -> no ink.
        if (_touches.Count > 0 && !_touchWriting && !_palmActive &&
            _drag == DragMode.None &&
            (DateTime.UtcNow - _lastTouchActivityUtc).TotalSeconds > 1.5)
        {
            LogInput($"pruning {_touches.Count} stale touches", force: true);
            TrackTouchClear();
            _palm.Lift();
            _touchId = null;
        }
        _lastTouchActivityUtc = DateTime.UtcNow;
        _lastTouchMoveUtc = DateTime.UtcNow;
        // Stale geometry owner reclaim, same as stylus/mouse:
        // previously only stylus cleared it, so a lost touch
        // lift left compass/divider owned forever (low-end trap).
        ClearStaleGeoOwner(pos, "touch");
        if (EyedropperArmed || IsEyedropperDuplicate(pos))
        {
            // Pick, or swallow the duplicate flavour of a tap that
            // already picked via stylus/mouse: never ink after it.
            TryEyedropperPick(pos);
            e.Handled = true;
            return;
        }
        double contactSize = ContactSize(e, this);
        // Ghost mirror of the writing finger: reject outright,
        // first finger keeps writing untouched. NOT for ink tools
        // (v0.7.12: 2 contacts inert, 3+ contacts = palm erase).
        if (_touchWriting && _touches.Count == 1
            && !PalmLogic.IsInkTool(Tool))
        {
            var first = _touches.Values.First().Pos;
            if (PalmLogic.IsMirrorGhost(first.X, first.Y, pos.X, pos.Y,
                                        ActualWidth, ActualHeight))
            {
                LogInput("mirror ghost rejected", force: true);
                e.Handled = true;
                return;
            }
        }
        // A touch that IS the writing finger (promoted-event
        // adoption) must never be rejected as a second contact.
        // ROOT CAUSE of "2/3 fingers write instead of erase"
        // (v0.7.7): adoption also fired for any NEW finger landing
        // within 90 DIP of the live stroke tip — exactly where a
        // hand lands to erase — removing the writer contact and
        // making the extra finger the writer, so the contact
        // count never reached 2/3. Adoption is now only possible
        // when no real writer contact is tracked (promoted event
        // arrived first / writer contact already gone); a new
        // finger beside a tracked writer is a new finger.
        bool writerTracked = _touchWritingId is int wid
            && wid != PromotedFingerId && _contacts.Contains(wid);
        bool adoptionCandidate =
            (_touchWriting && !writerTracked
                && (_touchWritingId == PromotedFingerId ||
                    _rawWriterId != null ||
                    TouchNearLiveStroke(pos)))
            || (!_touchWriting && _contacts.Count == 0 &&
                _drag is DragMode.Draw or DragMode.Erase &&
                _pointerOwner.Owner is PointerOwner.Mouse
                    or PointerOwner.Stylus &&
                Tool is ToolKind.Pen or ToolKind.Highlighter
                    or ToolKind.Eraser &&
                (!_realPenDown || TouchNearLiveStroke(pos)));
        if (adoptionCandidate && _touchWritingId is int oldWriterId
            && oldWriterId != e.TouchDevice.Id)
            TrackTouchRemove(oldWriterId); // board changed the id
        bool rejected = TrackTouchDown(
            e.TouchDevice.Id, pos, contactSize,
            adoptionCandidate ? null
                : _touchWriting ? _touchWritingId : null);
        e.TouchDevice.Capture(this);
        e.Handled = true;
        LogInput($"touchDown id={e.TouchDevice.Id} size={contactSize:0} pos={pos}" +
                 (rejected ? " REJECTED (first finger wins)" : ""),
                 force: true);
        // All-flavour pointer count decides (v0.7.9): a touch far
        // from a promoted-stylus/mouse writer is a second finger
        // (palm erase), never an adoption of that stroke. The
        // same finger's touch aliases near the writer and adopts.
        // Sole contact: start single-palm classification. An
        // adopted promoted stroke is an established writer and
        // locks at once — it can never switch to the duster.
        if (_contacts.Count == 1 && !rejected)
            FeedSinglePalm(e.TouchDevice.Id, pos, contactSize,
                           isDown: true,
                           writerAlreadyEstablished:
                               adoptionCandidate
                               || (_touchWriting
                                   && _touchWritingId
                                      == e.TouchDevice.Id));
        // Point 6 + Post16Fix6: sole side-of-hand/fist contact
        // erases instantly in EVERY tool (stamp/sticker too);
        // ordinary single finger falls through to the tool.
        // Pen near/down: touch inert (resting hand must not
        // stamp/write beside the pen either).
        if (_contacts.Count == 1 && !rejected
            && PalmLogic.PalmEraseAllowedInTool(Tool))
        {
            if (TryInstantHandErase(pos, touchBounds.Width,
                                    touchBounds.Height))
                return;
            if (PenNearNow && !_touchWriting)
            {
                ClassifyHand(1, touchBounds.Width,
                             touchBounds.Height, 0);
                LogInput("touch inert: pen near", force: true);
                return;
            }
        }
        if (PinchDown("touch", e.TouchDevice.Id, pos,
                touchBounds.Width, touchBounds.Height)) return;
        // Alias flavour of a pair member / suppressed
        // remainder: swallowed, never an ink pointer.
        if (_pinchCandidate || _pinchActive
            || _pinchSuppressRemaining) return;
        if (InkPointerDown("touch", e.TouchDevice.Id, pos,
                           contactSize)) return;
        // Third contact landing near the others is a palm,
        // whatever the tool: erase session, not a handle grab.
        // Far-apart contacts (second teacher) never cluster.
        if (_contacts.Count >= PalmLogic.PalmContactCount
            && PalmContactsClustered()
            && TryStartPalmErase()) return;
        // Duplicate touch flavour of a mouse/stylus-owned edit
        // drag (shape/select/lasso/table line): never restarts
        // the drag at the same finger, but ADOPT it as the touch
        // editor — this touch is captured + handled, so it
        // suppresses mouse promotion and every later move may
        // arrive ONLY as a touch move. Returning without
        // adoption left _touchId null, touch moves dead, and
        // the shape live preview frozen/gone until lift
        // (board regression after the compass single-owner fix).
        if (_touchId == null && !_touchEditing && !_touchWriting
            && _drag is DragMode.Shape or DragMode.SelectRect
                or DragMode.SelectLasso or DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectFree or DragMode.SelectRotate
                or DragMode.TableLine or DragMode.RulerMove
                or DragMode.RulerRotate or DragMode.ProtractorMove or DragMode.ProtractorRotate)
        {
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            if (_drag is DragMode.ProtractorMove or DragMode.ProtractorRotate
                or DragMode.RulerMove or DragMode.RulerRotate)
                _geoStylusId = null; // single owner, no kapa-kapi
            if (_drag == DragMode.Shape && _liveStroke != null)
                ShapeDragTo(pos);
            return;
        }
        if (rejected)
        {
            // Inert for writing (first finger wins), but a
            // deliberate rub / third finger is a hand: the palm
            // machine must see ALL contacts or the duster can
            // never start (v0.7.7). Resting palm: no rub, no erase.
            TryStartPalmErase();
            return;
        }
        // Second contact while a transform/select/shape drag is
        // live (Select/Lasso/Shapes editing; Pointer pinch and
        // ink two-finger already returned above): finish the
        // transform / cancel the selection drag, and swallow this
        // contact — the first finger's remaining moves/lift are
        // inert because editing/touch-id are cleared.
        if (_touches.Count > 1 && _drag is DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectFree or DragMode.SelectRotate
                or DragMode.TableLine or DragMode.SelectRect
                or DragMode.SelectLasso or DragMode.Shape)
        {
            EndDragForSecondFinger();
            e.Handled = true;
            return;
        }
        // Stroke already writing from this finger's promoted
        // stylus event: adopt the real touch id, never restart.
        if (_touchWriting && adoptionCandidate)
        {
            _touchWritingId = e.TouchDevice.Id;
            _touchId = e.TouchDevice.Id;
            _contacts.MarkEstablished(e.TouchDevice.Id);
            _realPenDown = false;
            _stylusDown = false;
            LogInput("touch adopted promoted-finger stroke", force: true);
            return;
        }

        // Race (v0.7.3): the finger's promoted mouse/stylus event
        // arrived BEFORE this touch event and already started the
        // stroke. Touch adopts it without restarting, so touch
        // moves supply the whole middle path (dot-line-dot fix
        // for the opposite event order too).
        if (!_touchWriting && adoptionCandidate)
        {
            _pointerOwner.AdoptByTouch();
            _realPenDown = false;
            _stylusDown = false;
            _touchWriting = true;
            _touchWritingId = e.TouchDevice.Id;
            _touchId = e.TouchDevice.Id;
            _contacts.MarkEstablished(e.TouchDevice.Id);
            LogInput("touch adopted promoted stroke");
            return;
        }

        // Resting palm/fingers while the stylus writes: track only.
        // No ink, no pan, no erase — the writing hand is safe.
        if (StylusWriting) return;
        // Laser: extra resting finger must not kill the first
        // finger's trail (it cleared _touchId and never resumed).
        if (Tool == ToolKind.Laser && _touchId != null &&
            e.TouchDevice.Id != _touchId) return;

        // Decisive rule (v0.7.8): a second contact with an ink
        // tool is palm erase at once (TryStartPalmErase commits
        // the current stroke first, never discards it).
        if (_touchWriting && _contacts.Count > 1)
            LogInput("extra contact: palm erase takes over",
                     force: true);

        if (TryStartPalmErase()) return;
        // Rub candidate forming blocks new ink/pan — except when
        // the only other contact is a rejected resting palm and
        // this is the single active finger: it writes, and its
        // moves still feed the palm machine for a proven rub.
        if ((_palm.IsCandidate || _contacts.Count > 1)
            && (_touchWriting || _touches.Count != 1))
        {
            // Rub candidate forming: stop panning and undo the small
            // pan the first finger made, so the page does not jump
            // while the teacher starts rubbing. (Only when a pan was
            // actually in progress — never restore a stale offset.)
            bool wasPanning = _touchId != null && !_touchWriting &&
                              !_touchEditing;
            if (_touchId is int panId) ReleasePan($"touch:{panId}");
            _touchId = null;
            _touchVelocity = new Vector(0, 0);
            if (wasPanning && ViewOffset != _touchStartOffset)
            {
                ViewOffset = _touchStartOffset;
                NotifyViewChanged();
            }
            return;
        }
        if (_touches.Count != 1) return;
        // Single pan owner: a touch landing during a mouse/middle
        // pan is tracked only (a second touch may still form a
        // pinch above, which takes the view over cleanly).
        if (_panOwner is "mouse" or "middle") return;

        var action = FingerLogic.Decide(Tool, _touches.Count,
                                        StylusWriting, PageSwapPending);
        if (action == FingerAction.Edit && Tool == ToolKind.Lasso)
        {
            WritingStarted?.Invoke(this, EventArgs.Empty);
            BeginLasso(pos);
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        if (GeometryBlocksInkAt(pos))
        {
            if (!GeoPressOwned && GeometryMouseDown(pos, 0.5))
                _geoTouchId = e.TouchDevice.Id;
            _touchId = e.TouchDevice.Id;
            WritingStarted?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (_drag == DragMode.None && TryBeginOverlayDrag(pos))
        {
            _touchId = e.TouchDevice.Id;
            _touchEditing = true;
            return;
        }
        if (Tool == ToolKind.Shapes && TryPolygonFillPress(pos))
        {
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        if (Tool == ToolKind.Shapes && _selected.Count > 0
            && _selected.All(st => st.IsShape)
            && TryGrabSelection(pos, handlesOnly: true))
        {
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        if ((Tool is ToolKind.Pointer or ToolKind.Select
                || (Tool == ToolKind.Shapes && _shapeMoveArmed))
                && !PageSwapPending &&
                TryBeginShapeEdit(pos, shapesOnly: Tool == ToolKind.Shapes))
        {
            // Finger on a shape/table: select + move/resize/rotate.
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        // Selection everywhere by finger too: Select drags a box
        // (shapes, tables, ink alike), Shapes drags a new live
        // shape/table. Previously both fell through to pan, so on
        // the board selection/shape only appeared after release
        // via promoted mouse events.
        if (action == FingerAction.Edit && Tool == ToolKind.Select)
        {
            WritingStarted?.Invoke(this, EventArgs.Empty);
            BeginSelect(pos);
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        if (action == FingerAction.Edit && Tool == ToolKind.Shapes
            && GeometryAllowsInkAt(pos))
        {
            WritingStarted?.Invoke(this, EventArgs.Empty);
            _shapeTapCandidate =
                HitStroke(pos, shapesOnly: true) is { } hit
                    ? (hit, pos) : null;
            BeginShapeDrag(pos);
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            return;
        }
        if (action == FingerAction.Laser)
        {
            // Finger laser (v0.7.18): was falling through to pan,
            // so on the board the laser never showed.
            _touchId = e.TouchDevice.Id;
            AddLaserPoint(pos);
            return;
        }
        if (action == FingerAction.Ink &&
            GeometryAllowsInkAt(pos))
        {
            BeginTouchInk(pos, contactSize, e.TouchDevice.Id);
            return;
        }
        // Press on the instrument itself (modal compass/divider
        // anywhere, set square / drafter body or handle): this
        // contact drives the geometry drag. It must never fall
        // through to pan, and the promoted mouse duplicate must
        // not restart the drag (guarded by _geoTouchId).
        if (GeometryBlocksInkAt(pos))
        {
            if (!GeoPressOwned && GeometryMouseDown(pos, 0.5))
                _geoTouchId = e.TouchDevice.Id;
            _touchId = e.TouchDevice.Id;
            return;
        }
        // Pointer (and shapes): one finger pans/swipes.
        if (!ClaimPan($"touch:{e.TouchDevice.Id}")) return;
        _touchId = e.TouchDevice.Id;
        _touchLast = pos;
        _touchStart = pos;
        _touchStartOffset = ViewOffset;
        _touchStartAt = DateTime.UtcNow;
        _touchSwipeFired = false;
        _touchLastAt = DateTime.UtcNow;
        _touchVelocity = new Vector(0, 0);
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        if (MultiMove($"touch:{e.TouchDevice.Id}",
                e.GetTouchPoint(this).Position,
                ContactSize(e, this),
                InkDynamics.FingerPressure(ContactSize(e, this))))
        { e.Handled = true; return; }
        if (_contacts.IsRejected(e.TouchDevice.Id))
        {
            // Inert for writing/pan, but its movement is exactly
            // what proves a deliberate rub: feed the palm machine
            // (v0.7.7). A resting palm that does not rub with the
            // writer never erases; the stroke is untouched.
            var rp = e.GetTouchPoint(this).Position;
            TrackTouchMove(e.TouchDevice.Id, rp, ContactSize(e, this));
            _lastTouchActivityUtc = DateTime.UtcNow;
            if (PinchMove("touch", e.TouchDevice.Id, rp)) { }
            else if (InkPointerMove("touch", e.TouchDevice.Id, rp,
                                    ContactSize(e, this))) { }
            else if (_palmActive) PalmEraseStep();
            else TryStartPalmErase();
            e.Handled = true;
            return;
        }
        if (!_touches.ContainsKey(e.TouchDevice.Id))
        {
            // Board changed the contact id mid-stroke: adopt it as
            // the writing finger instead of dropping every move.
            if (_touchWriting && _touches.Count <= 1)
            {
                TrackTouchClear();
                _touchWritingId = e.TouchDevice.Id;
                _touchId = e.TouchDevice.Id;
            }
            else
            {
                base.OnTouchMove(e);
                return;
            }
        }
        var pos = e.GetTouchPoint(this).Position;
        double contactSize = ContactSize(e, this);
        TrackTouchMove(e.TouchDevice.Id, pos, contactSize);
        _lastTouchActivityUtc = DateTime.UtcNow;
        _lastTouchMoveUtc = DateTime.UtcNow;
        e.Handled = true;
        if (_geoTouchId == e.TouchDevice.Id
            || (_geoDrag != GeoDrag.None && _touches.Count <= 1
                && GeometryHardeningModule.MoveMayFeed(true)))
        {
            GeometryMouseMove(pos, leftPressed: true);
            return;
        }
        // Live shape preview from touch moves even when another
        // flavour started the drag (adoption on down above; this
        // also covers a board id change mid-drag). Modal
        // compass/divider presses never reach a shape drag.
        if (_touches.Count <= 1
            && GeometryToolPolicy.ShapePreviewMayFeed(
                _drag == DragMode.Shape && _liveStroke != null,
                ActiveGeoTool))
        {
            _touchEditing = true;
            _touchId = e.TouchDevice.Id;
            ShapeDragTo(pos);
            return;
        }
        // Second finger by move (down suppressed): palm erase at
        // the centroid, never a second line (v0.7.9).
        if (PinchMove("touch", e.TouchDevice.Id, pos)) return;
        if (InkPointerMove("touch", e.TouchDevice.Id, pos,
                           contactSize)) return;

        // Single-palm proof on the sole contact: averaged large
        // size + rub travel. A contact the classifier is not
        // tracking (resumed remaining finger) begins here locked
        // as writer if it is already writing — never a switch.
        if (_contacts.Count == 1)
        {
            var spIntent = _singlePalm.ContactId == e.TouchDevice.Id
                ? FeedSinglePalm(e.TouchDevice.Id, pos, contactSize,
                                 isDown: false)
                : FeedSinglePalm(e.TouchDevice.Id, pos, contactSize,
                                 isDown: true,
                                 writerAlreadyEstablished:
                                     _touchWriting);
            if (spIntent == SinglePalmIntent.Palm && !_palmActive
                && TryStartPalmErase())
                return;
        }

        if (StylusWriting && !_touchWriting) return; // resting hand
        // Palm cluster over a selection: erase, never drag a
        // handle into a shrink (tester point 3). 3+ contacts
        // near each other; TryStartPalmErase cancels the
        // transform drag and restores the selection first.
        if (_contacts.Count >= PalmLogic.PalmContactCount
            && PalmContactsClustered()
            && _drag is DragMode.SelectMove or DragMode.SelectScale
                or DragMode.SelectFree or DragMode.SelectRotate
                or DragMode.TableLine or DragMode.SelectRect
                or DragMode.SelectLasso or DragMode.Shape)
        {
            if (TryStartPalmErase()) return;
        }
        if (_palmActive) { PalmEraseStep(); return; }
        if (_touchEditing)
        {
            if (e.TouchDevice.Id == _touchId)
            {
                if (_drag == DragMode.RulerMove)
                { _rulerCenter = new Point(pos.X - _rulerGrabOffset.X, pos.Y - _rulerGrabOffset.Y); InvalidateVisual(); }
                else if (_drag == DragMode.RulerRotate)
                { _rulerAngleDeg = Math.Atan2(pos.Y - _rulerCenter.Y, pos.X - _rulerCenter.X) * 180 / Math.PI; InvalidateVisual(); }
                else if (_drag == DragMode.ProtractorMove)
                { _protractorCenter = new Point(pos.X - _protractorGrabOffset.X, pos.Y - _protractorGrabOffset.Y); InvalidateVisual(); }
                else if (_drag == DragMode.ProtractorRotate)
                { _protractorAngleDeg = ProtractorModule.AngleFromHandle(_protractorCenter.X, _protractorCenter.Y, pos.X, pos.Y); InvalidateVisual(); }
                else if (RubberDraftActive) RubberDragTo(pos);
                else SelectDragTo(pos);
            }
            return;
        }
        if (_palmActive)
        {
            if (!_rawPalmActive
                && PalmLogic.IsStale(_lastPalmActivityUtc, DateTime.UtcNow))
            {
                EndPalmErase(force: true);
                _inkPointers.Clear();
                _inkPalmSuppressed = false;
                _inkTwoFingerInert = false;
                TrackTouchClear();
                TrackTouchMove(e.TouchDevice.Id, pos, contactSize);
                ResumeRemainingTouch();
                return;
            }
            PalmEraseStep(); return;
        }
        // First finger wins: writing continues with extra contacts
        // down; only a proven palm rub interrupts it.
        if (_touchWriting)
        {
            if (_contacts.Count > 1 && TryStartPalmErase()) return;
            if (e.TouchDevice.Id == _touchWritingId)
                MoveTouchInk(pos, contactSize);
            return;
        }
        if (Tool == ToolKind.Stamp)
        {
            if (e.TouchDevice.Id == _touchId) StampTrailTo(pos);
            return;
        }
        if (Tool == ToolKind.Laser)
        {
            if (e.TouchDevice.Id == _touchId) AddLaserPoint(pos);
            return;
        }
        if (TryStartPalmErase()) return;
        if ((_palm.IsCandidate || _contacts.Count > 1)
            && _touches.Count != 1) return; // rub forming
        if (_touchId == null || e.TouchDevice.Id != _touchId) return;
        var now = DateTime.UtcNow;
        double dt = Math.Max(0.001, (now - _touchLastAt).TotalSeconds);
        var delta = pos - _touchLast;
        _touchVelocity = _touchVelocity * 0.6 + (delta / dt) * 0.4;
        _touchLast = pos;
        _touchLastAt = now;
        if (Tool == ToolKind.Pointer)
        {
            // Finger swipe with pointer tool changes slide, same rule
            // as mouse/stylus; vertical finger drag scrolls.
            if (!_touchSwipeFired)
            {
                int dir = ChromeLogic.SwipeSlideDirection(
                    pos.X - _touchStart.X, pos.Y - _touchStart.Y,
                    (now - _touchStartAt).TotalMilliseconds);
                if (dir != 0 && _swipeGate.TryFire(NowMs))
                {
                    _touchSwipeFired = true;
                    _touchVelocity = new Vector(0, 0);
                    PageChangeRequested?.Invoke(dir);
                    return;
                }
            }
            if (!_touchSwipeFired)
            {
                if (!_touchPanning && delta.Length > 1)
                { _touchPanning = true; RaiseSlidingChanged(); }
                ApplyPanDelta(0, delta.Y);
            }
            return;
        }
        if (!_touchPanning && delta.Length > 1)
        { _touchPanning = true; RaiseSlidingChanged(); }
        ApplyPanDelta(delta.X, delta.Y); // lock-aware: vertical-only in fullscreen
    }

    protected override void OnTouchLeave(TouchEventArgs e)
    {
        // Contact slid off / board cancelled it: same cleanup as
        // lift, so no stale contact blocks the next finger.
        LogInput($"touchLeave id={e.TouchDevice.Id}", force: true);
        OnTouchUp(e);
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        if (_contacts.Contains(e.TouchDevice.Id))
        {
            LogInput($"lostTouchCapture id={e.TouchDevice.Id}", force: true);
            OnTouchUp(e);
        }
        base.OnLostTouchCapture(e);
    }

    /// <summary>Back to exactly one contact after a second/ghost
    /// contact: that finger takes over without needing a fresh
    /// TouchDown (which will never come for a finger already down).
    /// Ink tools start writing at its current position; Pointer
    /// resumes panning from there.</summary>
    private void ResumeRemainingTouch()
    {
        // Remaining finger after a palm rub is inert until lift.
        if (_inkPalmSuppressed) return;
        if (_touches.Count != 1 || _palmActive || _touchWriting ||
            _touchEditing || StylusWriting || PageSwapPending
            || PenNearNow) return;
        var (id, contact) = _touches.First();
        _palm.Reset();
        var action = FingerLogic.Decide(Tool, 1, StylusWriting,
                                        PageSwapPending);
        if (action == FingerAction.Ink && Tool != ToolKind.Text &&
            GeometryAllowsInkAt(contact.Pos))
        {
            LogInput($"touch resume remaining id={id}", force: true);
            BeginTouchInk(contact.Pos, contact.Size, id);
            return;
        }
        if (Tool == ToolKind.Laser)
        {
            _touchId = id;
            AddLaserPoint(contact.Pos);
            return;
        }
        if (Tool == ToolKind.Pointer)
        {
            if (!ClaimPan($"touch:{id}")) return;
            _touchId = id;
            _touchLast = contact.Pos;
            _touchStart = contact.Pos;
            _touchStartOffset = ViewOffset;
            _touchStartAt = DateTime.UtcNow;
            _touchLastAt = DateTime.UtcNow;
            _touchSwipeFired = false;
            _touchVelocity = new Vector(0, 0);
        }
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        EndStampTrail();
        _lastTouchActivityUtc = DateTime.UtcNow;
        if (MultiUp($"touch:{e.TouchDevice.Id}",
                e.GetTouchPoint(this).Position,
                ContactSize(e, this),
                InkDynamics.FingerPressure(ContactSize(e, this))))
        {
            e.TouchDevice.Capture(null);
            e.Handled = true;
            return;
        }
        // Single-palm contact lifting ends its erase session as
        // one undo (below-2 multi-contact rule must not strand
        // it); diagnostic summary logs candidate/palm contacts.
        if (_singlePalm.ContactId == e.TouchDevice.Id)
        {
            bool wasSinglePalm = _palmActive && _palm.IsSinglePalm
                                 && _contacts.Count <= 1;
            if (_singlePalm.EverCandidate
                || _singlePalm.Intent == SinglePalmIntent.Palm)
                LogInput("singlePalm up " + _singlePalm.Diagnostic(),
                         force: true);
            _singlePalm.End(e.TouchDevice.Id);
            if (wasSinglePalm) EndPalmErase(force: true);
        }
        if (PinchUp("touch", e.TouchDevice.Id))
        {
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            _swipeGate.Lift();
            e.Handled = true;
            return;
        }
        // Multi-pointer palm lift: ends below 3 pointers
        // as one undo; contact bookkeeping still cleaned here.
        if (InkPointerUp("touch", e.TouchDevice.Id,
                         e.GetTouchPoint(this).Position))
        {
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            _swipeGate.Lift();
            e.Handled = true;
            return;
        }
        if (_contacts.IsRejected(e.TouchDevice.Id))
        {
            // Inert contact lifted: writing untouched, but if it
            // was part of an erasing hand the rub ends only when
            // EVERY contact has lifted (one undo unit).
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            if (_palmActive)
            {
                // Below 2 contacts the hand erase ends, unless the
                // remaining contact is the proven single palm.
                if (_contacts.Count < 2
                    && !_palm.IsSinglePalm)
                    EndPalmErase();
                else PalmEraseStep();
            }
            e.Handled = true;
            return;
        }
        LogInput($"touchUp id={e.TouchDevice.Id}", force: true);
        _swipeGate.Lift();
        if (_touchEditing)
        {
            if (e.TouchDevice.Id != _touchId)
            {
                TrackTouchRemove(e.TouchDevice.Id);
                e.TouchDevice.Capture(null);
                e.Handled = true;
                return;
            }
            _touchEditing = false;
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            if (_drag is DragMode.RulerMove or DragMode.RulerRotate
                or DragMode.ProtractorMove or DragMode.ProtractorRotate)
                _drag = DragMode.None;
            else if (_drag == DragMode.Shape)
            {
                ShapeDragTo(e.GetTouchPoint(this).Position);
                FinishLiveStroke();
                _drag = DragMode.None;
            }
            else
            {
                // Lift endpoint: weak PC may coalesce/starve the
                // last moves; without it box/lasso stayed tap-sized.
                if (SelectToolModule.DragMayFeedEveryFlavour(_drag.ToString()))
                    SelectDragTo(e.GetTouchPoint(this).Position);
                EndSelectDrag();
            }
            _touchId = null;
            e.Handled = true;
            return;
        }
        if (_touchWriting && e.TouchDevice.Id == _touchWritingId)
        {
            // Final point at the lift position, path never truncated
            // (skipped while suspended: that point would chord).
            if (!_touchSuspended)
                MoveTouchInk(e.GetTouchPoint(this).Position,
                             ContactSize(e, this));
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            EndTouchInk(); // commit finger ink like stylus ink
            _touchId = null;
            if (_touches.Count == 0) _palm.Lift();
            else ResumeRemainingTouch(); // remaining finger writes on
            e.Handled = true;
            return;
        }
        if (_geoTouchId == e.TouchDevice.Id)
        {
            _geoTouchId = null;
            _touchId = null;
            GeometryMouseUp(e.GetTouchPoint(this).Position);
            TrackTouchRemove(e.TouchDevice.Id);
            e.TouchDevice.Capture(null);
            e.Handled = true;
            return;
        }
        bool wasPan = _touchId != null && e.TouchDevice.Id == _touchId;
        TrackTouchRemove(e.TouchDevice.Id);
        e.TouchDevice.Capture(null);
        if (_palmActive)
        {
            // Hand erase ends below 2 contacts; one undo unit.
            // Tool was never switched, so the pen is live again at
            // once. A proven single palm continues at 1 contact.
            if (_contacts.Count < 2
                && !_palm.IsSinglePalm)
                EndPalmErase();
            else PalmEraseStep();
            e.Handled = true;
            return;
        }
        if (_touches.Count == 0) _palm.Lift(); // candidate dropped
        // Extra/ghost contact lifted: suspended writing resumes on
        // the original finger, gap-checked on its next move.
        if (_touchWriting && _touchSuspended && _touches.Count == 1)
        {
            _touchSuspended = false;
            _touchResumeGap = true;
            _palm.Reset();
            LogInput("touch writing resumed", force: true);
            e.Handled = true;
            return;
        }
        if (!wasPan)
        {
            ResumeRemainingTouch();
            e.Handled = true;
            return;
        }
        _touchId = null;
        _touchPanning = false;
        ReleasePan($"touch:{e.TouchDevice.Id}");
        if (_touchSwipeFired) _touchVelocity = new Vector(0, 0);
        if (_touchVelocity.Length > 60 && LockMode != MoveLock.Locked &&
            Tool == ToolKind.Pointer && ClaimPan("inertia"))
        {
            _inertiaVelocity = _touchVelocity;
            _inertiaTimer.Start();
        }
        RaiseSlidingChanged();
        e.Handled = true;
    }

}
