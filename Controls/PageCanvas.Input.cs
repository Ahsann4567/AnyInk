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
    // ----- Single pan owner + frame-coalesced pan notify -----

    private bool ClaimPan(string owner)
    {
        // Inertia is a leftover glide, not a held contact: any
        // real press takes the view over from it at once.
        if (_panOwner == "inertia" && owner != "inertia")
        {
            _inertiaTimer.Stop();
            _panOwner = null;
        }
        if (_panOwner == null || _panOwner == owner)
        {
            _panOwner = owner;
            return true;
        }
        return false;
    }

    /// <summary>Release the pan (only by its owner, or any owner
    /// when <paramref name="owner"/> is null: pinch/reset takeover)
    /// and flush the coalesced notification so listeners see the
    /// exact final offset.</summary>
    private void ReleasePan(string? owner)
    {
        if (owner != null && _panOwner != owner) return;
        _panOwner = null;
        FlushPanNotify();
    }

    /// <summary>Queue one view notification for the next display
    /// frame; a sample arriving a frame or more after the last
    /// notification flushes immediately (weak-PC Rendering
    /// starvation guard, same contract as transform paint).</summary>
    private void RequestPanNotify()
    {
        if (NowMs - _lastPanNotifyMs >= 16)
        {
            CancelPanFrame();
            _lastPanNotifyMs = NowMs;
            NotifyViewChanged();
        }
        else if (_panFrames.Request())
        {
            _panFrameHooked = true;
            CompositionTarget.Rendering += OnPanFrame;
        }
    }

    private void OnPanFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnPanFrame;
        _panFrameHooked = false;
        if (_panFrames.Consume())
        {
            _lastPanNotifyMs = NowMs;
            NotifyViewChanged();
        }
    }

    private void CancelPanFrame()
    {
        _panFrames.Cancel();
        if (_panFrameHooked)
        {
            CompositionTarget.Rendering -= OnPanFrame;
            _panFrameHooked = false;
        }
    }

    /// <summary>Deliver a queued pan notification now (lift,
    /// interruption, reset): final view state is never left
    /// unannounced.</summary>
    private void FlushPanNotify()
    {
        if (!_panFrames.Queued) return;
        CancelPanFrame();
        _lastPanNotifyMs = NowMs;
        NotifyViewChanged();
    }

    // ----- Two-finger pinch zoom + pan (Pointer tool) -----

    private string PinchPairSignature() =>
        _pinchPointers.Count >= 2
            ? _pinchPointers.Keys[0] + "|" + _pinchPointers.Keys[1]
            : "";

    /// <summary>Seat start/last anchors on the current pair without
    /// moving the view: pair formation and every membership change
    /// start measuring from where the fingers actually are.</summary>
    private void ReanchorPinch()
    {
        var pts = _pinchPointers.Positions;
        _pinchStartDistance = _pinchLastDistance =
            PinchZoomLogic.Distance(pts[0].X, pts[0].Y, pts[1].X, pts[1].Y);
        _pinchStartCentroid = _pinchLastCentroid = new Point(
            (pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);
        _pinchPairSig = PinchPairSignature();
        _pinchQualifyStreak = 0;
    }

    /// <summary>Drop pinch members that are no longer real touch
    /// contacts (missed-lift phantom; the contact tracker's own
    /// stale prune on touch-down removes the phantom contact
    /// first). No time-based prune here: a finger held still
    /// before the second lands is a legitimate pinch member.
    /// A candidate that loses its pair this way ends cleanly; the
    /// remaining real finger is NOT suppressed (it never pinched).</summary>
    private void PrunePinchStale()
    {
        if (_pinchPointers.Count == 0) return;
        var live = _contacts.AllContacts
            .Where(c => !c.Rejected)
            .Select(c => $"touch:{c.Id}")
            .ToHashSet();
        int before = _pinchPointers.Count;
        _pinchPointers.RetainKeys(live);
        if (_pinchPointers.Count == before) return;
        LogInput($"pinch stale prune {before}->{_pinchPointers.Count}",
                 force: true);
        if (_pinchPointers.Count < 2
            && (_pinchCandidate || _pinchActive))
        {
            _pinchCandidate = false;
            _pinchActive = false;
            _pinchSuppressRemaining = false;
            _pinchPairSig = "";
            _pinchQualifyStreak = 0;
            RaiseSlidingChanged();
        }
    }

    /// <summary>Second finger / pinch takes over: finish or cancel
    /// whatever one-finger drag was in progress, cleanly, before
    /// the view starts moving under it. Transform drags (move /
    /// scale / rotate / table line) FINISH — the shape stays where
    /// the first finger put it, as one undo unit. Box/lasso
    /// selection drags CANCEL — the previous selection stands, no
    /// half-drawn loop selects on lift. Pan/ruler/protractor just
    /// stop. Without this the drag stayed live through the pinch:
    /// its moves kept transforming against a moving view and its
    /// lift finished against pinch positions.</summary>
    private void EndDragForSecondFinger()
    {
        switch (_drag)
        {
            case DragMode.SelectMove or DragMode.SelectScale or DragMode.SelectFree
                or DragMode.SelectRotate or DragMode.TableLine:
                FinishTransformDrag();
                break;
            case DragMode.SelectRect:
                CancelOverlayPaint();
                DiagSvc.Artefact(ToolArtefact.SelectCancelled, "kind=Rectangle reason=secondFinger");
                break;
            case DragMode.SelectLasso:
                CancelOverlayPaint();
                _lassoPoints.Clear();
                DiagSvc.Artefact(ToolArtefact.SelectCancelled, "kind=Lasso reason=secondFinger");
                break;
            case DragMode.Shape:
                _liveStroke = null; // cancel the half-drawn shape
                DrawLiveLayer();
                break;
        }
        _drag = DragMode.None;
        _touchEditing = false;
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _touchPanning = false;
        _inertiaTimer.Stop();
        ReleasePan(null); // pinch/second finger owns the view now
        _pointerOwner.Release();
        InvalidateVisual();
    }

    /// <summary>One combined pinch step (zoom + centroid pan in a
    /// single view change / notification): the page point under
    /// the old centroid lands under the new one. See
    /// PinchZoomLogic.Transform for the drift this replaces.</summary>
    private void ApplyPinchStep(Point oldCentroid, Point newCentroid,
                                double factor)
    {
        if (LockMode == MoveLock.Locked) return;
        var (scale, offsetX, offsetY) = PinchZoomLogic.Transform(
            oldCentroid.X, oldCentroid.Y, newCentroid.X, newCentroid.Y,
            factor, ViewScale, ViewOffset.X, ViewOffset.Y,
            MinScale, MaxScale,
            locked: false,
            verticalOnly: LockMode == MoveLock.VerticalOnly);
        if (scale == ViewScale
            && Math.Abs(offsetX - ViewOffset.X) < 0.01
            && Math.Abs(offsetY - ViewOffset.Y) < 0.01)
            return;
        ViewScale = scale;
        ViewOffset = ClampedOffset(new Point(offsetX, offsetY));
        SyncBaseTransform(); InvalidateVisual();
        RequestPanNotify(); // listeners coalesced, flushed on lift
    }

    /// <summary>Pinch is formed ONLY by two real touch contacts.
    /// Promoted stylus/mouse flavours never enter the tracker:
    /// one finger reported in two flavours (offset/lagging past
    /// the alias radius) formed a phantom pair and a one-finger
    /// portrait pan zoomed instead of panning. Boards that report
    /// fingers only as stylus/mouse keep pan/swipe; they lose
    /// pinch rather than zooming by accident.</summary>
    private bool PinchDown(string source, int id, Point pos)
    {
        if (source != "touch") return false;
        if (Tool != ToolKind.Pointer || PageSwapPending) return false;
        // A rejected contact (blob-split of the pan finger) is not
        // a second finger and must never complete a pinch pair.
        if (_contacts.IsRejected(id)) return false;
        PrunePinchStale();
        if (_pinchPointers.Count == 0 && !_pinchCandidate)
            _pinchSuppressRemaining = false;
        _pinchPointers.Down(source, id, pos.X, pos.Y, NowMs);
        if (_pinchPointers.Count < 2) return false;
        if (_pinchCandidate)
        {
            // Pair already formed: a third finger landing must not
            // reset an active pinch back to candidate or re-anchor
            // it. Only a genuine pair membership change re-seats
            // the anchors, keeping the active state.
            if (PinchPairSignature() != _pinchPairSig) ReanchorPinch();
            return true;
        }
        _pinchCandidate = true;
        _pinchActive = false;
        ReanchorPinch();
        // Pinch takes over: finish/cancel the one-finger drag
        // (shape edit, table line, box/lasso, pan) cleanly.
        EndDragForSecondFinger();
        RaiseSlidingChanged();
        LogInput($"pinch candidate dist={_pinchStartDistance:0}", force: true);
        return true;
    }

    private bool PinchMove(string source, int id, Point pos)
    {
        if (source != "touch") return false;
        if (Tool != ToolKind.Pointer) return false;
        PrunePinchStale();
        // Unknown move NEVER creates a pinch member: only a real
        // touch-down forms the pair. Swallow it while a candidate
        // is deciding (no pan under a forming pinch); otherwise
        // fall through to the normal one-finger paths, which
        // ignore ids they do not own.
        if (!_pinchPointers.Contains($"touch:{id}"))
            return _pinchCandidate || _pinchSuppressRemaining;
        if (_pinchSuppressRemaining && _pinchPointers.Count <= 1)
        {
            _pinchPointers.Move(source, id, pos.X, pos.Y, NowMs,
                                createUnknown: false);
            return true; // remaining finger inert until lift
        }
        if (_pinchPointers.Count == 0) return false;
        _pinchPointers.Move(source, id, pos.X, pos.Y, NowMs,
                            createUnknown: false);
        if (_pinchPointers.Count < 2) return false;
        if (!_pinchCandidate)
        {
            // Pair present without a candidate (state reset under
            // two held contacts): anchor now, finish/cancel the
            // one-finger drag it interrupted.
            _pinchCandidate = true;
            _pinchActive = false;
            ReanchorPinch();
            EndDragForSecondFinger();
            return true;
        }
        if (PinchPairSignature() != _pinchPairSig)
        {
            // Membership changed under the move (a member
            // replaced): re-seat anchors on the new pair, keep
            // the active state, move nothing this sample.
            ReanchorPinch();
            return true;
        }
        var pts = _pinchPointers.Positions;
        double dist = PinchZoomLogic.Distance(
            pts[0].X, pts[0].Y, pts[1].X, pts[1].Y);
        var centroid = new Point((pts[0].X + pts[1].X) / 2,
                                 (pts[0].Y + pts[1].Y) / 2);
        if (!_pinchActive)
        {
            double travel = (centroid - _pinchStartCentroid).Length;
            if (!PinchZoomLogic.Qualifies(_pinchStartDistance, dist, travel))
            {
                _pinchQualifyStreak = 0;
                return true; // candidate: no pan/swipe while deciding
            }
            // Stronger qualification: the separation change must
            // hold for consecutive moves, so one noisy sample
            // cannot zoom a pan. Catch-up below still applies the
            // full accumulated travel.
            if (++_pinchQualifyStreak
                < PinchZoomLogic.QualifyStreakMoves)
                return true;
            _pinchActive = true;
            var startCentroid = _pinchStartCentroid;
            double factor = PinchZoomLogic.ActivationFactor(
                _pinchStartDistance, dist);
            _pinchLastDistance = dist;
            _pinchLastCentroid = centroid;
            RaiseSlidingChanged();
            LogInput("pinch zoom active", force: true);
            ApplyPinchStep(startCentroid, centroid, factor);
            return true;
        }
        double stepFactor = PinchZoomLogic.Factor(_pinchLastDistance, dist);
        var lastCentroid = _pinchLastCentroid;
        _pinchLastDistance = dist;
        _pinchLastCentroid = centroid;
        ApplyPinchStep(lastCentroid, centroid, stepFactor);
        return true;
    }

    private bool PinchUp(string source, int id)
    {
        if (source != "touch") return false;
        if (_pinchPointers.Count == 0 && !_pinchCandidate
            && !_pinchSuppressRemaining) return false;
        bool wasPair = _pinchCandidate || _pinchActive;
        int remaining = _pinchPointers.Up(source, id);
        if (remaining >= 2)
        {
            // A pair member lifted and a third finger remains (or
            // the third lifted): if the pair membership changed,
            // re-seat anchors on the surviving pair, keep the
            // active state — the next move must not measure
            // against the departed finger's centroid/distance.
            if (_pinchCandidate
                && PinchPairSignature() != _pinchPairSig)
                ReanchorPinch();
            return true;
        }
        FlushPanNotify(); // final pinch view state, announced now
        if (wasPair && remaining == 1)
        {
            // One finger left: inert until it lifts, never a
            // sudden pan/swipe from the pinch position.
            _pinchCandidate = false;
            _pinchActive = false;
            _pinchSuppressRemaining = true;
            _pinchPairSig = "";
            _pinchQualifyStreak = 0;
            RaiseSlidingChanged();
            return true;
        }
        _pinchCandidate = false;
        _pinchActive = false;
        _pinchSuppressRemaining = false;
        _pinchPairSig = "";
        _pinchQualifyStreak = 0;
        _pinchPointers.Clear();
        RaiseSlidingChanged();
        return wasPair;
    }

    private void ResetPinch()
    {
        _pinchPointers.Clear();
        _pinchCandidate = false;
        _pinchActive = false;
        _pinchSuppressRemaining = false;
        _pinchPairSig = "";
        _pinchQualifyStreak = 0;
    }

    // Ink may start here unless a modal instrument owns the press
    // or the press is on an edge instrument's body/handle. Once a
    // stroke / palm session is live, later contacts still register
    // wherever they land (second finger = palm erase proof).
    private bool InkToolActiveAt(Point pos) =>
        (PalmLogic.IsInkTool(Tool)
         // Palm over a selection (Select/Lasso/Shapes): track
         // pointers so 3+ near contacts erase instead of the
         // first finger dragging a handle and shrinking the
         // selection (tester point 3, fingers-as-stylus path).
         || (Tool is ToolKind.Select or ToolKind.Lasso
                 or ToolKind.Shapes
             && PalmEraseEnabled
             && (HasSelection || _inkPointers.Count > 0
                 || _drag is DragMode.SelectMove
                     or DragMode.SelectScale or DragMode.SelectFree
                     or DragMode.SelectRotate)))
        && (GeometryAllowsInkAt(pos)
            || _touchWriting || _inkPointers.Count > 0)
        && !_realPenDown && !PageSwapPending;

    /// <summary>Register an ink pointer-down (touch/stylus/mouse).
    /// True = handled here (palm erase or suppressed remainder):
    /// caller must not write with this event.</summary>
    private bool InkPointerDown(string source, int id, Point pos,
                                double contactSize = 0)
    {
        // Trial7: raw palm active = this pointer IS the
        // hand; feed the eraser position, never write.
        if (FeedRawPalmPosition(pos, $"inkDown:{source}"))
            return true;
        if (!InkToolActiveAt(pos)) return false;
        // Decisive reset (v0.7.10): palm already ended below 3
        // pointers and this is a genuinely NEW finger landing
        // (not an alias flavour of the remaining finger): the
        // rub is over, this finger writes. Without this it
        // joined the phantom remainder as a second pointer and
        // palm erase restarted forever (stuck eraser).
        // v0.7.11: ANY fresh down after the rub resets at once,
        // even same key / same spot as the phantom remainder
        // (IsNewFinger gating made the first immediate write
        // erase and only the second touch write). A down while
        // palm is active but silent >80 ms is likewise a new
        // write after missed lifts, not a finger joining a rub
        // (a joining finger lands while the rub is moving).
        if ((_inkPalmSuppressed && !_inkPalmActive)
            || (!_rawPalmActive
                && (_inkPalmActive || _palmActive)
                && _lastPalmActivityUtc != DateTime.MinValue
                && (DateTime.UtcNow - _lastPalmActivityUtc)
                    .TotalMilliseconds
                    >= InkPointerTracker.PalmStaleResetMs))
            ForceResetPalmState("fresh down after palm erase",
                keepTouchId: source == "touch" ? id : null);
        // Self-heal between gestures: a missed lift must not make
        // the next single finger a phantom second pointer.
        if (!_inkPalmActive && !_inkPalmSuppressed && !_touchWriting
            && !_inkTwoFingerInert
            && _drag == DragMode.None && !_palmActive)
            _inkPointers.Clear();
        // Native contact axes (trial4, Note method): stylus/
        // mouse flavours report size 0; adopt the WM_TOUCH /
        // WM_POINTER width/height cached for this spot.
        var (axesW, axesH) = AdoptRawAxes(pos);
        if (contactSize <= 0)
            contactSize = Math.Max(axesW, axesH);
        var ev = _inkPointers.Down(source, id, pos.X, pos.Y, NowMs,
                                   contactSize);
        LogInput($"inkPointerDown {source}:{id} ev={ev} " +
                 $"size={contactSize:0} axes={axesW:0}x{axesH:0} " +
                 $"pointers={_inkPointers.Count}" +
                 $"[{string.Join(",", _inkPointers.Keys)}] pos={pos}",
                 force: true);
        // One merged palm point is still a palm: both native
        // axes over the Note thresholds = gesture eraser at
        // landing, lift ends it (InkPointerUp). Primary point
        // only; later fingers are ignored by the palm state.
        if (PalmEraseEnabled
            && ContactSizeLogic.IsBigSingleContact(axesW, axesH))
        {
            DiagSvc.Log("palm-formula",
                $"bigSingleContact {source}:{id} " +
                $"axes={axesW:0}x{axesH:0}dip " +
                $"pointers={_inkPointers.Count} " +
                "path=native-contact-size eraser=90x135");
            BeginInkPalm(alwaysDiscard: false);
            return true;
        }
        // Trial7: cluster trigger inert when HID size
        // drives the eraser (single big contact only);
        // fingers then fall to two-finger-inert / writing
        // rules, never five-finger erase.
        if (RawHidPalmLogic.ClusterTriggerAllowed(
                _hidSizeDrivesEraser)
            && _inkPointers.ClusterQualified(NowMs))
        {
            DiagSvc.Log("palm-formula",
                $"single-owner palm cluster pointers=" +
                $"{_inkPointers.Count} size={contactSize:0} " +
                (contactSize > 0
                    ? "path=size"
                    : "path=cluster-fallback-no-width"));
            BeginInkPalm(alwaysDiscard: false);
            return true;
        }
        if (_inkPointers.IsTwoFinger)
        {
            DiagSvc.Log("palm-formula",
                "single-owner second finger ignored " +
                "(two-finger eraser removed)");
            EnterTwoFingerInert(discardZigzag: false);
            return true;
        }
        return _inkPalmSuppressed || _inkTwoFingerInert;
    }

    /// <summary>Second finger landed (v0.7.12): commit the live
    /// stroke (a mistouch must not destroy annotation), then both
    /// fingers are inert — no erase, no second line. A shared-id
    /// zigzag stroke is the one exception: it is already corrupted
    /// alternating lines, so it is discarded. A third finger
    /// upgrades this to palm erase; dropping to one finger resets
    /// instantly so the next fresh touch writes.</summary>
    private void EnterTwoFingerInert(bool discardZigzag)
    {
        if (_inkTwoFingerInert && !discardZigzag) return;
        LogInput($"twoFinger inert pointers={_inkPointers.Count}" +
                 $"[{string.Join(",", _inkPointers.Keys)}] " +
                 $"discardZigzag={discardZigzag}", force: true);
        // Young stroke = palm landing scribble: discard, so
        // finger1->finger2->finger3 never commits stray ink
        // outside the erased area. Established stroke commits.
        // Two fingers NEVER erase and never destroy writing:
        // the stroke always commits (only a shared-id zigzag,
        // already corrupted, is discarded).
        if (_touchWriting)
        {
            if (discardZigzag) CancelTouchInk();
            else EndTouchInk();
        }
        else if (_drag == DragMode.Draw)
        {
            if (discardZigzag)
            { _liveStroke = null; ClearLiveInk(); }
            else FinishLiveStroke();
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
        // Table-line drag interrupted by the second finger:
        // finish it (one undo) instead of leaving it live under
        // the inert pair.
        if (_drag is DragMode.TableLine or DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectFree or DragMode.SelectRotate)
        {
            CancelTransformDrag(); // restore, never shrink-commit
            _drag = DragMode.None;
            _touchEditing = false;
            _pointerOwner.Release();
        }
        _inkTwoFingerInert = true;
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
    }

    /// <summary>Register an ink pointer move. True = handled here
    /// (palm erasing at the pointers' centroid, or suppressed).</summary>
    private bool InkPointerMove(string source, int id, Point pos,
                                double contactSize = 0)
    {
        if (FeedRawPalmPosition(pos, $"inkMove:{source}"))
            return true;
        if (!InkToolActiveAt(pos)) return false;
        // Backstop (v0.7.11): a suppressed remainder move resets
        // state instantly and is inert itself — it never erases
        // with one finger and never blocks the next fresh down.
        if (_inkPalmSuppressed && !_inkPalmActive)
        {
            ForceResetPalmState("suppressed remainder move");
            return true;
        }
        if (_inkPointers.Count == 0) return false;
        var ev = _inkPointers.Move(source, id, pos.X, pos.Y, NowMs,
                                   contactSize);
        if (ev == InkPointerEvent.Split)
        {
            // One shared id alternating between two fingers: the
            // live stroke is a zigzag between them, always discard.
            LogInput($"inkPointerSplit {source}:{id} " +
                     $"pointers={_inkPointers.Count}" +
                     $"[{string.Join(",", _inkPointers.Keys)}]",
                     force: true);
            // Split = two fingers share one id: inert pair (the
            // zigzag stroke is discarded), NOT erase (v0.7.12).
            // Trial7: cluster inert when HID size drives.
            if (RawHidPalmLogic.ClusterTriggerAllowed(
                    _hidSizeDrivesEraser)
                && _inkPointers.ClusterQualified(NowMs))
                BeginInkPalm(alwaysDiscard: true);
            else EnterTwoFingerInert(discardZigzag: true);
            return true;
        }
        // Native axes arriving on move (WM_TOUCH after the
        // stylus down): a big single contact converts the
        // young landing scribble to palm erase; an established
        // writer is never converted (ContactSizeLogic).
        if (!_inkPalmActive && PalmEraseEnabled)
        {
            var (axesW, axesH) = AdoptRawAxes(pos);
            bool strokeLive = _touchWriting
                || _drag == DragMode.Draw;
            double ageMs = strokeLive
                ? (DateTime.UtcNow - _liveStrokeStartedUtc)
                    .TotalMilliseconds
                : 0;
            if (ContactSizeLogic.IsBigSingleContact(axesW, axesH)
                && ContactSizeLogic.MayConvertStroke(
                    strokeLive, ageMs))
            {
                DiagSvc.Log("palm-formula",
                    $"bigSingleContactMove {source}:{id} " +
                    $"axes={axesW:0}x{axesH:0}dip " +
                    $"strokeAgeMs={ageMs:0} " +
                    "path=native-contact-size eraser=90x135");
                BeginInkPalm(alwaysDiscard: false);
                return true;
            }
        }
        if (RawHidPalmLogic.ClusterTriggerAllowed(
                _hidSizeDrivesEraser)
            && _inkPointers.ClusterQualified(NowMs))
        {
            if (_inkPalmActive) PalmEraseStep();
            else BeginInkPalm(alwaysDiscard: false);
            return true;
        }
        // Hysteresis: palm continues while 2+ contacts remain,
        // even if the cluster shrinks below the start proof.
        if (_inkPalmActive && _inkPointers.Count >= 1)
        {
            PalmEraseStep();
            return true;
        }
        if (_inkPointers.IsTwoFinger)
        {
            // Two fingers NEVER erase (2026-12-27): inert pair
            // until a third contact forms the palm cluster.
            EnterTwoFingerInert(discardZigzag: false);
            return true;
        }
        return _inkPalmSuppressed || _inkTwoFingerInert;
    }

    /// <summary>Register an ink pointer lift. Palm erase ends
    /// below 3 pointers as ONE undo unit; a remaining finger
    /// stays suppressed until it lifts. True = handled here.</summary>
    private bool InkPointerUp(string source, int id,
                              Point? pos = null)
    {
        // Trial7: final hand position feeds the eraser;
        // the lift itself does NOT end raw palm (RawHid
        // owns lift — ending here desyncs the aggregate).
        if (_rawPalmActive)
        {
            if (pos is { } p)
                FeedRawPalmPosition(p, $"inkUp:{source}");
            else
                _lastPalmActivityUtc = DateTime.UtcNow;
            return true;
        }
        if (!_inkPointers.Contains($"{source}:{id}")
            && !_inkPalmActive && !_inkPalmSuppressed
            && !_inkTwoFingerInert)
            return false;
        int remaining = _inkPointers.Up(source, id);
        LogInput($"inkPointerUp {source}:{id} remaining={remaining} " +
                 $"inkPalm={_inkPalmActive} suppressed={_inkPalmSuppressed}",
                 force: true);
        if (_inkPalmActive)
        {
            if (remaining < 1) // hand fully lifted: pen returns.
            // Trial3 hysteresis: palm holds while ANY contact
            // remains (held hand dropping 5->1 fingers used to
            // release mid-rub); fresh-down reset still frees
            // the next write instantly after a missed lift.
            {
                // Rub over: reset INSTANTLY (v0.7.11), whether one
                // finger remains or none. No suppressed window:
                // the remaining finger is simply forgotten (its
                // later moves/lift are inert unknowns), and the
                // next fresh down writes at once. Suppressed is
                // set first only so ForceReset does not early-out
                // when remaining == 0 and contacts still linger.
                _inkPalmSuppressed = true;
                _inkPalmSuppressedSinceUtc = DateTime.UtcNow;
                EndPalmErase(force: true); // one undo for the rub
                ForceResetPalmState("pointers below 3");
            }
            return true;
        }
        if (_inkTwoFingerInert)
        {
            // Pair dropped to one/none: instant reset, remaining
            // finger forgotten (its moves are inert unknowns),
            // next fresh touch writes with no delay (v0.7.11/12).
            if (remaining < 2)
                ForceResetPalmState("two-finger pair ended");
            return true;
        }
        if (_inkPalmSuppressed)
        {
            if (remaining == 0)
                ForceResetPalmState("suppressed remainder lifted");
            return true;
        }
        return false;
    }

    /// <summary>Second ink pointer while the first is active:
    /// the gesture is a duster, not two strokes. A young stroke
    /// (fingers landing together to rub) is discarded, never
    /// committed as stray ink; a long-established stroke the
    /// teacher really wrote is committed first.</summary>
    private void BeginInkPalm(bool alwaysDiscard)
    {
        if (!PalmEraseEnabled) return;
        if (_inkPalmActive) { PalmEraseStep(); return; }
        if (PageSwapPending) return;
        // Only landing scribble (<350 ms) is discarded; real
        // writing commits before the palm erases over it.
        bool young = (DateTime.UtcNow - _liveStrokeStartedUtc)
                     .TotalMilliseconds < 500; // retroactive window
        bool discard = alwaysDiscard || young;
        LogInput($"inkPalm begin pointers={_inkPointers.Count}" +
                 $"[{string.Join(",", _inkPointers.Keys)}] " +
                 $"discardStroke={discard} young={young}", force: true);
        if (_touchWriting)
        {
            if (discard) CancelTouchInk();
            else EndTouchInk();
        }
        else if (_drag == DragMode.Draw)
        {
            if (discard) { _liveStroke = null; ClearLiveInk(); }
            else FinishLiveStroke();
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
        if (_drag is DragMode.TableLine or DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectFree or DragMode.SelectRotate)
        {
            CancelTransformDrag();
            _drag = DragMode.None;
            _touchEditing = false;
            _pointerOwner.Release();
        }
        _inkPalmActive = true;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        ArmPalmResetTimer(); // missed lifts reset by timeout
        var (cx, cy, _) = _inkPointers.Centroid();
        _palm.Observe(Tool,
                      _inkPointers.Count, 40,
                      false, cx, cy, clusterQualified: true);
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        BeginPalmRub(new Point(cx, cy), "inkCluster");
        DiagSvc.Log("palm",
            $"palmCluster pointers={_inkPointers.Count} tool={Tool}");
        WritingStarted?.Invoke(this, EventArgs.Empty);
        PalmEraseStep();
    }

    /// <summary>Clear every touch/palm/stylus flag (window
    /// deactivated, tool change, page change). A missed TouchUp on
    /// the board must never leave a phantom contact that makes
    /// every later finger a "second contact" with no ink.</summary>
    public void ResetTouchInput(bool commitLive = true)
    {
        if (commitLive) EndAllMultiTouch();
        else { _multi.Clear(); _multiAlias.Clear(); PaintMultiNow(); }
        if (_palmActive) EndPalmErase(force: true);
        else _palm.Reset();
        _palmResetTimer.Stop();
        _singlePalm.Reset();
        _inkPointers.Clear();
        _rawPointersDown.Clear();
        _rawWriterId = null;
        ResetPinch();
        _inkPalmActive = false;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        _inkPalmSuppressedSinceUtc = DateTime.MinValue;
        if (_touchWriting)
        {
            if (commitLive) EndTouchInk();
            else
            {
                _touchWriting = false;
                _touchWritingId = null;
                _liveStroke = null;
                ClearLiveInk();
                if (_drag is DragMode.Draw or DragMode.Shape
                        or DragMode.Erase)
                    _drag = DragMode.None;
            }
        }
        // Mouse/stylus live drag (TS-01/TS-05/TS-08/TS-10): the
        // touch path above commits via EndTouchInk, but a mouse/
        // stylus Draw/Shape/Erase/Laser drag used to survive a
        // tool change or deactivation and commit under the new
        // tool on lift. Finish it exactly as lift would, before
        // the new tool (or the deactivated window) can observe
        // it. Touch writing is excluded: _touchWriting drags
        // commit via EndTouchInk above.
        if (commitLive && !_touchWriting)
            FinishLiveDragForSwitch();
        if (_drag is DragMode.TableLine or DragMode.SelectMove
                or DragMode.SelectScale or DragMode.SelectFree or DragMode.SelectRotate)
        {
            FinishTransformDrag();
            _drag = DragMode.None;
        }
        if (_drag is DragMode.SelectRect or DragMode.SelectLasso)
        {
            DiagSvc.Artefact(ToolArtefact.SelectCancelled,
                $"kind={_drag} reason=reset");
            CancelOverlayPaint();
            _lassoPoints.Clear();
            _drag = DragMode.None;
            InvalidateVisual();
        }
        _touchSuspended = false;
        _touchResumeGap = false;
        TrackTouchClear();
        _touchId = null;
        _touchEditing = false;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ReleasePan(null); // flush + free the pan owner
        _stylusDown = false;
        _realPenDown = false;
        _pointerOwner.Release();
        _palmRub.Clear();
        ReleaseCanvasCapture(clearOwner: true);
        _swipeGate.Lift();
    }

    /// <summary>Central finish-or-discard point for a live
    /// mouse/stylus drag (TS-01/TS-02/TS-03/TS-05/TS-08/TS-10):
    /// tool switch, window deactivation and page/tab swap all
    /// land here. Finishes the drag exactly as lift would —
    /// Draw/Shape commit via FinishLiveStroke (old style
    /// snapshot, stamped to the still-current page by
    /// StrokeCompleted), Laser ends its trail — so no drag can
    /// survive into a new tool/page and commit under the wrong
    /// one. Touch writing is excluded: it commits via
    /// EndTouchInk. No-op when nothing is live; safe to call
    /// twice (second call sees _drag None / no snapshot).</summary>
    public void FinishLiveDragForSwitch()
    {
        if (_touchWriting) return;
        bool eraseWasLive = _drag == DragMode.Erase;
        if (_drag is DragMode.Draw or DragMode.Shape)
        {
            FinishLiveStroke();
            _drag = DragMode.None;
        }
        else if (_drag == DragMode.Erase)
        {
            CommitEraseSession();
            _drag = DragMode.None;
        }
        else if (_drag == DragMode.Laser)
        {
            _laser.Clear();
            _laserTimer.Stop();
            _drag = DragMode.None;
        }
        // Erase session with no live _drag (palm rub, or a lift
        // whose drain is still pending): committing is what lift
        // does, and CommitEraseSession is idempotent — a second
        // call while the drain is pending only re-marks it
        // pending, and a drained session finalises at once.
        // This also covers a palm-erase snapshot that used to
        // survive a reset and re-join on the next page/tool
        // (TS-08 residual). Skipped when the live Erase drag
        // above already committed it.
        if (_eraseSnapshot != null && !eraseWasLive)
            CommitEraseSession();
    }

    private void LogInput(string what, bool force = false)
    {
        // Board diagnosis: every down/up is logged (force), moves
        // throttled. error.log shows exactly which flavour the
        // board sent and why a finger did or did not write.
        var now = DateTime.UtcNow;
        if (!force && (now - _lastInputLogUtc).TotalSeconds < 1) return;
        _lastInputLogUtc = now;
        // Snapshot values only; string formatting + file I/O run
        // on the background log chain (hot path stays clean).
        var owner = _pointerOwner.Owner; var drag = _drag;
        var tool = Tool; var geo = ActiveGeoTool;
        int touches = _touches.Count, contacts = _contacts.Count;
        bool tw = _touchWriting; int twId = _touchWritingId ?? -1;
        var palmPhase = _palm.Phase;
        int inkCount = _inkPointers.Count;
        string inkKeys = string.Join(",", _inkPointers.Keys);
        bool inkPalm = _inkPalmActive, stylus = _stylusDown;
        bool realPen = _realPenDown, swap = PageSwapPending;
        DiagSvc.AppendInfoLazy(() =>
            $"input {what}: owner={owner} drag={drag} " +
            $"tool={tool} geo={geo} touches={touches}/{contacts} " +
            $"touchWriting={tw}/{twId} " +
            $"palmPhase={palmPhase} palmContacts={contacts} " +
            $"inkPointers={inkCount}[{inkKeys}] " +
            $"inkPalm={inkPalm} stylusDown={stylus} " +
            $"realPen={realPen} swapPending={swap}", "Input");
    }

    /// <summary>True when a touch lands on/near the live stroke:
    /// it is the same finger whose promoted stylus/mouse event
    /// started the stroke, not a resting hand elsewhere.</summary>
    private bool TouchNearLiveStroke(Point pos)
    {
        if (_liveStroke == null || _liveStroke.Points.Count == 0)
            return false;
        var last = _liveStroke.Points[^1];
        var screen = PageToScreen(last.X, last.Y);
        return (pos - screen).Length <= 90;
    }
}
