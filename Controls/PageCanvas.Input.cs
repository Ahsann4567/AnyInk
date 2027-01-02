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

    // ----- Two-finger hand pinch zoom + pan (every tool) -----
    // Post16Fix6 (board log diagnostics-58ebae14, 18:43-52):
    // pinch candidate NEVER formed, zoom lock toggled, only 5
    // touchDown in the session, fingers arrived as stylusDown
    // pen=False with distinct ids, raw HID contacts=2. Root
    // cause: PinchDown/Move/Up rejected source != "touch" and
    // Dispatch said pinch is real-touch only, so the board's
    // finger-as-stylus pair was swallowed as duplicate flavour
    // / two-finger inert. Non-pen stylus fingers now form the
    // pair through PinchPairTracker: alias dedupe vs the same
    // finger's touch/mouse flavour (near + recent), distinct
    // far ids = pair, real pen / palm / geometry guards, zoom
    // lock = pair pans, portrait + landscape fullscreen alike.
    // Every decision logs a [pinch] diagnostics line.

    private void LogPinch(string what) =>
        DiagSvc.Log("pinch", what);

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

    /// <summary>Drop touch-only pinch members whose contact is
    /// gone (missed TouchUp phantom). Stylus/mouse members are
    /// NOT judged by the touch contact list: on this board the
    /// fingers were never touch contacts, and pruning them here
    /// was part of why no candidate ever formed. A candidate
    /// that loses its pair this way ends cleanly; the remaining
    /// finger is NOT suppressed (it never pinched).</summary>
    private void PrunePinchStale()
    {
        if (_pinchPointers.Count == 0) return;
        var live = _contacts.AllContacts
            .Where(c => !c.Rejected)
            .Select(c => $"touch:{c.Id}")
            .ToHashSet();
        int before = _pinchPointers.Count;
        _pinchPointers.RetainLiveTouch(live);
        if (_pinchPointers.Count == before) return;
        LogPinch($"reject reason=stale-touch-member " +
                 $"members {before}->{_pinchPointers.Count}");
        if (_pinchPointers.Count < 2
            && (_pinchCandidate || _pinchActive))
        {
            _pinchCandidate = false;
            _pinchActive = false;
            _lockedPairPan = false;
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
        EndStampTrail(); // no stickers under pinch/second finger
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
    /// PinchZoomLogic.Transform for the drift this replaces.
    /// Portrait fullscreen (VerticalOnly) still scales; only the
    /// horizontal offset is preserved, exactly as ZoomAt.</summary>
    private void ApplyPinchStep(Point oldCentroid, Point newCentroid,
                                double factor)
    {
        // Explicit two-hand zoom beats the movement-lock default
        // (fullscreen landscape = Locked was killing pinch);
        // only the teacher's zoom lock stops zoom. Locked here
        // (stale pair mode after a mid-pair toggle) still pans
        // by the centroid delta and NEVER scales (Fix7).
        if (ZoomLocked)
        {
            var locked = ZoomLockLogic.LockedPairStep(
                ViewScale, ViewOffset.X, ViewOffset.Y,
                newCentroid.X - oldCentroid.X,
                newCentroid.Y - oldCentroid.Y);
            ViewScale = locked.Scale; // unchanged, exactly
            ApplyPanDelta(newCentroid.X - oldCentroid.X,
                          newCentroid.Y - oldCentroid.Y,
                          force: true);
            return;
        }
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

    /// <summary>Why a pinch down was refused, or null when the
    /// finger may register. Guards, in order: page swap, palm
    /// erase live (any path), sticky geometry instrument, real
    /// pen down, multitouch writers live / established stroke
    /// with multitouch ON, rejected touch contact, big
    /// side-of-hand contact in an ink tool (that landing is
    /// the duster, never a pinch finger).</summary>
    private string? PinchRejectReason(string source, int id,
                                      Point pos,
                                      double contactWidth,
                                      double contactHeight)
    {
        if (PageSwapPending) return "page-swap";
        if (_palmActive || _inkPalmActive || _rawPalmActive)
            return "palm-active";
        if (ActiveGeoTool != GeoToolKind.None) return "geometry";
        if (_realPenDown) return "real-pen-down";
        if (MultiTouchEnabled && MultiTouchActive)
            return "multitouch-writers";
        bool established = MultiTouchEnabled && _touchWriting
            && !FingerStrokeGate.IsProvisional(true,
                (DateTime.UtcNow - _liveStrokeStartedUtc)
                    .TotalMilliseconds, 0);
        if (established) return "multitouch-established-stroke";
        if (source == "touch" && _contacts.IsRejected(id))
            return "rejected-contact";
        if (PalmEraseEnabled
            && PalmLogic.PalmEraseAllowedInTool(Tool))
        {
            double w = contactWidth, h = contactHeight;
            if (w <= 0 && h <= 0)
                (w, h) = AdoptRawAxes(pos);
            if (HandClassifyLogic.IsBigContact(w, h))
                return $"palm-big-contact {w:0}x{h:0}";
        }
        return null;
    }

    /// <summary>Register a finger down for hand pinch. Sources:
    /// touch, non-pen stylus (the board's finger flavour), and
    /// promoted mouse only (callers never pass a real mouse).
    /// True = handled here (pair formed / third finger
    /// swallowed): caller must not write/pan/edit with it.
    /// False = first finger, alias flavour, or a guarded
    /// reject: the normal one-finger path continues.</summary>
    private bool PinchDown(string source, int id, Point pos,
                           double contactWidth = 0,
                           double contactHeight = 0)
    {
        if (PinchRejectReason(source, id, pos,
                contactWidth, contactHeight) is { } reason)
        {
            LogPinch($"reject reason={reason} {source}:{id} " +
                     $"pos={pos} tool={Tool} " +
                     $"members={_pinchPointers.Count}" +
                     $"[{string.Join(",", _pinchPointers.Keys)}]");
            // A guard arriving under a formed pair (palm /
            // geometry / pen) ends the candidate cleanly; the
            // caller path (palm feed, geometry press) owns the
            // finger from here.
            if (_pinchCandidate || _pinchActive) ResetPinch();
            return false;
        }
        // Zoom lock: the pair still forms, it pans instead of
        // zooming. Free: the pair pinch-zooms. CanPinch /
        // LockedPairPans remain the settled rule; the guards
        // above already excluded pen/palm/swap/established.
        bool lockedPan = ZoomLockLogic.LockedPairPans(
            ZoomLock, _realPenDown, _palmActive);
        if (!lockedPan && !ZoomLockLogic.CanPinch(
                ZoomLock, _realPenDown, _palmActive,
                PageSwapPending, establishedStroke: false, Tool))
        {
            LogPinch($"reject reason=zoom-lock-state {source}:{id}");
            return false;
        }
        PrunePinchStale();
        if (_pinchPointers.Count == 0 && !_pinchCandidate)
            _pinchSuppressRemaining = false;
        var result = _pinchPointers.Down(source, id, pos.X, pos.Y,
            NowMs, pairLive: _pinchCandidate || _pinchActive);
        switch (result)
        {
            case PinchDownResult.First:
                LogPinch($"first {source}:{id} pos={pos} " +
                         $"locked={ZoomLocked}");
                return false;
            case PinchDownResult.Alias:
                LogPinch($"reject reason=alias-same-finger " +
                         $"{source}:{id} pos={pos} " +
                         $"members={_pinchPointers.Count}" +
                         $"[{string.Join(",", _pinchPointers.Keys)}]");
                return false;
            case PinchDownResult.BlobSplit:
                LogPinch($"reject reason=blob-split {source}:{id} " +
                         $"pos={pos}");
                return false;
            case PinchDownResult.SharedMouse:
                LogPinch($"reject reason=shared-mouse-id " +
                         $"{source}:{id} pos={pos}");
                return false;
            case PinchDownResult.Third:
                return PinchThirdFinger(source, id, pos);
        }
        // Pair formed (second distinct finger, far id).
        if (_pinchCandidate)
        {
            // Known member re-pressed under a live pair: only a
            // genuine membership change re-seats the anchors,
            // keeping the active state.
            if (PinchPairSignature() != _pinchPairSig) ReanchorPinch();
            return true;
        }
        _pinchCandidate = true;
        _pinchActive = false;
        _lockedPairPan = ZoomLocked;
        _pinchSuppressRemaining = false;
        // Multitouch OFF: the first finger's stroke is the
        // pinch landing, cancelled whole — provisional or
        // established, no dot/scribble left under the zoom
        // (two hands land one after another, so it is usually
        // past the provisional window). Multitouch ON writers
        // never reach here (guard + MultiDown own them).
        if (!MultiTouchEnabled && _touchWriting)
        {
            CancelTouchInk();
            LogPinch("candidate cancelled finger stroke");
        }
        else if (!MultiTouchEnabled && _drag == DragMode.Draw)
        {
            // Promoted-mouse flavour started the stroke.
            _liveStroke = null;
            ClearLiveInk();
            _drag = DragMode.None;
            _pointerOwner.Release();
            LogPinch("candidate cancelled mouse-flavour stroke");
        }
        else if (_drag == DragMode.Erase)
        {
            CommitEraseSession(); // eraser drag ends cleanly
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
        // The pair is a view gesture, not ink pointers: clear
        // any two-finger-inert state the first finger entered
        // so a later palm cluster is judged from the pinch
        // members seeded at third-finger time, not stale ink.
        _inkPointers.Clear();
        _inkTwoFingerInert = false;
        ReanchorPinch();
        // Pinch takes over: finish/cancel the one-finger drag
        // (shape edit, table line, box/lasso, pan) cleanly.
        EndDragForSecondFinger();
        RaiseSlidingChanged();
        LogPinch($"candidate members=" +
                 $"[{string.Join(",", _pinchPointers.Keys)}] " +
                 $"dist={_pinchStartDistance:0} " +
                 $"locked={ZoomLocked} tool={Tool}");
        return true;
    }

    /// <summary>Third distinct finger under a live pair. A
    /// dense cluster in an ink tool is the hand landing to
    /// erase: pinch ends, the three members seed the ink
    /// tracker, and the caller's InkPointerDown judges the
    /// palm cluster. Anything else is swallowed so it cannot
    /// reset or re-anchor the pair.</summary>
    private bool PinchThirdFinger(string source, int id, Point pos)
    {
        var pts = _pinchPointers.Positions
            .Select(p => (p.X, p.Y)).ToList();
        bool palmCluster = PalmEraseEnabled
            && PalmLogic.PalmEraseAllowedInTool(Tool)
            && PalmLogic.ClusterIsPalm(pts);
        if (palmCluster)
        {
            LogPinch($"reject reason=palm-cluster-third " +
                     $"{source}:{id} pos={pos} " +
                     $"members=[{string.Join(",", _pinchPointers.Keys)}]");
            var members = _pinchPointers.Keys
                .Zip(_pinchPointers.Positions).ToList();
            ResetPinch();
            _inkPointers.Clear();
            _inkTwoFingerInert = false;
            foreach (var (key, p) in members)
            {
                var parts = key.Split(':');
                _inkPointers.Down(parts[0],
                    int.TryParse(parts[1], out int mid) ? mid : 0,
                    p.X, p.Y, NowMs);
            }
            return false; // caller InkPointerDown = palm judge
        }
        _pinchPointers.RemoveKey(source, id);
        LogPinch($"reject reason=third-finger {source}:{id} " +
                 $"pos={pos} pair kept " +
                 $"[{string.Join(",", _pinchPointers.Keys)}]");
        return true;
    }

    private bool PinchMove(string source, int id, Point pos)
    {
        if (_palmActive || _inkPalmActive || _rawPalmActive)
        {
            if (_pinchCandidate || _pinchActive)
            {
                LogPinch("reject reason=palm-active move");
                ResetPinch();
            }
            return false;
        }
        if (ActiveGeoTool != GeoToolKind.None && _pinchCandidate)
        {
            LogPinch("reject reason=geometry move");
            ResetPinch();
            return false;
        }
        PrunePinchStale();
        // Unknown move NEVER creates a pinch member: only a
        // finger down forms the pair. Swallow it while a
        // candidate is deciding (no pan/ink under a forming
        // pinch); otherwise fall through to the normal
        // one-finger paths, which ignore ids they do not own.
        if (!_pinchPointers.Contains($"{source}:{id}"))
            return _pinchCandidate || _pinchActive
                   || _pinchSuppressRemaining;
        if (!_pinchPointers.Move(source, id, pos.X, pos.Y, NowMs))
            return _pinchCandidate || _pinchActive
                   || _pinchSuppressRemaining;
        if (_pinchPointers.Count < 2)
            return _pinchSuppressRemaining; // remaining inert
        if (!_pinchCandidate)
        {
            // Pair present without a candidate (state reset
            // under two held contacts): anchor now, finish /
            // cancel the one-finger drag it interrupted.
            _pinchCandidate = true;
            _pinchActive = false;
            _lockedPairPan = ZoomLocked;
            _pinchSuppressRemaining = false;
            ReanchorPinch();
            EndDragForSecondFinger();
            LogPinch($"candidate members=" +
                     $"[{string.Join(",", _pinchPointers.Keys)}] " +
                     $"dist={_pinchStartDistance:0} via=move");
            return true;
        }
        if (PinchPairSignature() != _pinchPairSig)
        {
            // Membership changed under the move: re-seat
            // anchors on the new pair, keep the active state,
            // move nothing this sample.
            ReanchorPinch();
            return true;
        }
        var pts = _pinchPointers.Positions;
        double dist = PinchZoomLogic.Distance(
            pts[0].X, pts[0].Y, pts[1].X, pts[1].Y);
        var centroid = new Point((pts[0].X + pts[1].X) / 2,
                                 (pts[0].Y + pts[1].Y) / 2);
        // Zoom lock toggled under held fingers: switch mode
        // in place, re-anchored, never a dead pair.
        if (ZoomLocked != _lockedPairPan)
        {
            _lockedPairPan = ZoomLocked;
            _pinchActive = _lockedPairPan;
            ReanchorPinch();
            LogPinch($"active mode=" +
                     $"{(_lockedPairPan ? "locked-pan" : "zoom")} " +
                     "via=lock-toggle");
            return true;
        }
        if (_lockedPairPan)
        {
            // Zoom locked: two-finger drag pans, scale fixed,
            // no stroke/eraser from the pair. Single finger
            // still writes, so pan lives here. Force pan:
            // portrait + landscape fullscreen alike.
            if (!_pinchActive)
            {
                _pinchActive = true;
                LogPinch($"active mode=locked-pan dist={dist:0}");
            }
            ApplyPanDelta(centroid.X - _pinchLastCentroid.X,
                          centroid.Y - _pinchLastCentroid.Y,
                          force: true);
            _pinchLastCentroid = centroid;
            _pinchLastDistance = dist;
            return true;
        }
        if (!_pinchActive)
        {
            double travel = (centroid - _pinchStartCentroid).Length;
            if (!PinchZoomLogic.Qualifies(_pinchStartDistance, dist, travel))
            {
                _pinchQualifyStreak = 0;
                return true; // candidate: no pan/ink while deciding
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
            LogPinch($"active mode=zoom dist={dist:0} " +
                     $"factor={factor:0.00} scale={ViewScale:0.00}");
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
        if (!_pinchPointers.Contains($"{source}:{id}")
            && !_pinchCandidate && !_pinchActive
            && !_pinchSuppressRemaining) return false;
        bool wasPair = _pinchCandidate || _pinchActive;
        bool wasSuppress = _pinchSuppressRemaining;
        int remaining = _pinchPointers.Up(source, id);
        if (remaining >= 2)
        {
            // Alias lift (promoted mouse beside its stylus /
            // touch key) or a third finger lifting: the pair
            // stands; re-seat anchors only if membership
            // actually changed.
            if (_pinchCandidate
                && PinchPairSignature() != _pinchPairSig)
                ReanchorPinch();
            LogPinch($"up {source}:{id} pair kept " +
                     $"[{string.Join(",", _pinchPointers.Keys)}]");
            return true;
        }
        FlushPanNotify(); // final pinch view state, announced now
        if (wasPair && remaining == 1)
        {
            // One finger left: inert until it lifts, never a
            // sudden pan/ink from the pinch position. A fresh
            // second finger down re-forms the pair.
            _pinchCandidate = false;
            _pinchActive = false;
            _lockedPairPan = false;
            _pinchSuppressRemaining = true;
            _pinchPairSig = "";
            _pinchQualifyStreak = 0;
            RaiseSlidingChanged();
            LogPinch($"up {source}:{id} remaining suppressed");
            return true;
        }
        _pinchCandidate = false;
        _pinchActive = false;
        _lockedPairPan = false;
        _pinchSuppressRemaining = false;
        _pinchPairSig = "";
        _pinchQualifyStreak = 0;
        _pinchPointers.Clear();
        RaiseSlidingChanged();
        if (wasPair || wasSuppress)
            LogPinch($"up {source}:{id} pair ended");
        return wasPair || wasSuppress;
    }

    private void ResetPinch()
    {
        _pinchPointers.Clear();
        _pinchCandidate = false;
        _pinchActive = false;
        _lockedPairPan = false;
        _pinchSuppressRemaining = false;
        _pinchPairSig = "";
        _pinchQualifyStreak = 0;
    }

    // Palm tracking in EVERY tool (Post16Fix6: stamp/sticker
    // selected, palm eraser did nothing). Pointers register
    // here so a big side-of-hand contact or a dense cluster
    // erases whatever tool is selected; a lone ordinary
    // finger returns false from InkPointerDown and the tool
    // (stamp trail, pan, select drag, laser...) proceeds
    // exactly as before. Modal geometry / edge-instrument
    // body still owns its press; once a stroke / palm session
    // is live, later contacts register wherever they land.
    private bool InkToolActiveAt(Point pos) =>
        PalmLogic.PalmEraseAllowedInTool(Tool)
        && (GeometryAllowsInkAt(pos)
            || _touchWriting || _inkPointers.Count > 0)
        && !_realPenDown && !PageSwapPending;

    /// <summary>Palm takes over from a tool drag (Post16Fix6):
    /// stamp trail ends (no stickers laid under the rub),
    /// laser/shape half-drag cancels, eraser-tool session
    /// commits as its own undo before the palm session opens.
    /// Draw/select-transform cleanup stays with each palm
    /// entry point, which knows young vs established.</summary>
    private void EndToolDragForPalm()
    {
        EndStampTrail();
        _touchPanning = false;
        _inertiaTimer.Stop();
        ReleasePan(null); // palm owns the view, no stale pan
        if (_drag is DragMode.Laser or DragMode.Shape)
        {
            _liveStroke = null;
            ClearLiveInk();
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
        else if (_drag == DragMode.Erase)
        {
            CommitEraseSession();
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
    }

    /// <summary>Register an ink pointer-down (touch/stylus/mouse).
    /// True = handled here (palm erase or suppressed remainder):
    /// caller must not write with this event.</summary>
    private bool InkPointerDown(string source, int id, Point pos,
                                double contactSize = 0)
    {
        // Fix7 pen return: a fresh small-contact down after
        // the hand lifted (lift evidence pending in the raw
        // tracker hold, or palm activity stale) is the writer
        // returning — end palm NOW and let this same down
        // write, instead of feeding it to the eraser until
        // the 180/450/800 ms hold expires. A big contact or
        // a down mid-rub never ends palm (continuity kept).
        TryEndPalmForFreshDown(pos, contactSize,
                               $"inkDown:{source}");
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
        // Two fingers NEVER erase and never destroy writing. A
        // brand-new short mark is not writing yet (the fingers
        // landed together): discard it, like a shared-id zigzag.
        // An established stroke commits.
        bool stray = discardZigzag || LiveStrokeIsProvisional();
        if (_touchWriting)
        {
            if (stray) CancelTouchInk();
            else EndTouchInk();
        }
        else if (_drag == DragMode.Draw)
        {
            if (stray)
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

    /// <summary>Live stroke still too young and short to be
    /// deliberate writing (see FingerStrokeGate).</summary>
    private bool LiveStrokeIsProvisional()
    {
        if (_liveStroke == null || _liveStroke.Points.Count == 0)
            return false;
        var first = _liveStroke.Points[0];
        var start = PageToScreen(first.X, first.Y);
        double travel = _liveStroke.Points
            .Max(p => (PageToScreen(p.X, p.Y) - start).Length);
        return FingerStrokeGate.IsProvisional(true,
            (DateTime.UtcNow - _liveStrokeStartedUtc).TotalMilliseconds,
            travel);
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
        EndToolDragForPalm();
        _inkPalmActive = true;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        ArmPalmResetTimer(); // missed lifts reset by timeout
        var (cx, cy, _) = _inkPointers.Centroid();
        // Big single contact (merged hand, count 1) must enter
        // via ObserveSinglePalm: Observe's cluster candidate
        // gate rejects count 1, leaving _palmActive false and
        // PalmEraseStep a no-op (eraser never actually ran).
        if (_inkPointers.Count == 1)
            _palm.ObserveSinglePalm(Tool, qualified: true,
                                    StylusWriting);
        else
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
