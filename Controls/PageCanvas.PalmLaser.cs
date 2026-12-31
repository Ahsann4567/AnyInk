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
    /// <summary>3+ contacts actually near each other (one
    /// hand), not far-apart writers.</summary>
    private bool PalmContactsClustered()
    {
        var pts = _contacts.AllContacts
            .Select(t => (t.X, t.Y)).ToList();
        if (pts.Count < PalmLogic.PalmContactCount) return false;
        var metrics = PhysicalDisplayMetrics.For(this);
        return PalmLogic.ClusterIsPalm(pts, metrics.DipPerMm);
    }

    /// <summary>Starts palm erase if the current contacts look like a
    /// whole hand. Returns true when the gesture is now a duster.</summary>
    private bool TryStartPalmErase()
    {
        if (!PalmEraseEnabled) return false;
        if (_palmActive) return true;
        // Trial7: HID size drives the eraser on this board
        // = single big contact only. The contact-cluster /
        // single-palm classifier path is the no-size
        // fallback and stays inert (no five-finger eraser).
        if (!RawHidPalmLogic.ClusterTriggerAllowed(
                _hidSizeDrivesEraser))
            return false;
        // One contact writes, always — unless the classifier has
        // proven a rubbing palm (averaged size + travel, writer
        // locked out). Resting/flat single contacts never erase.
        if (_contacts.Count == 1
            && _singlePalm.Intent != SinglePalmIntent.Palm)
            return false;
        if (PageSwapPending) return false; // never erase the wrong page
        if (_contacts.Count == 0) return false;
        // Area/gap gate: 3+ gapped fingers are not a palm.
        if (_contacts.Count >= 3 && !PalmContactsClustered())
            return false;
        // ALL contacts, rejected-for-writing included: first
        // finger wins protects the stroke, it must not hide a
        // deliberate rub or a hand from the duster (v0.7.7).
        var all = _contacts.AllContacts;
        var (cx, cy, _) = PalmLogic.Centroid(
            all.Select(t => (t.X, t.Y)).ToList());
        // 3+ contacts erase immediately; 2 erase on rub proof;
        // 1 erases only as a proven single palm (above).
        var phase = _contacts.Count == 1
            ? _palm.ObserveSinglePalm(Tool, qualified: true,
                                      StylusWriting)
            : _palm.ObserveContacts(Tool,
                all.Select(t => (t.Id, t.X, t.Y, t.Size)).ToList(),
                StylusWriting);
        string sig = $"{Tool}|{_contacts.Count}|{phase}|{StylusWriting}" +
                     $"|{_singlePalm.Intent}";
        if (sig != _lastPalmLogSig)
        {
            _lastPalmLogSig = sig;
            LogInput($"palm check contacts={_contacts.Count} " +
                     $"active={_contacts.ActiveCount} phase={phase} " +
                     $"stylusWriting={StylusWriting}", force: true);
        }
        if (phase != PalmPhase.Erasing) return false;
        // Fingers landing together to rub: the young stroke is
        // stray ink, discard it. A long-established stroke the
        // teacher really wrote is committed first (v0.7.9).
        if (_touchWriting)
        {
            bool young = (DateTime.UtcNow - _liveStrokeStartedUtc)
                         .TotalMilliseconds < 1200;
            // Single palm: the stroke is tentative candidate ink
            // (an established writer could never qualify), so it
            // is always discarded, never committed under the rub.
            if (young || _contacts.Count == 1) CancelTouchInk();
            else EndTouchInk();
        }
        else if (_drag == DragMode.Draw)
        {
            // Audit fix: a mouse/stylus live stroke must not hang
            // through the erase session and commit on a later up.
            bool young = (DateTime.UtcNow - _liveStrokeStartedUtc)
                         .TotalMilliseconds < 1200;
            if (young) { _liveStroke = null; ClearLiveInk(); }
            else FinishLiveStroke();
            _drag = DragMode.None;
            _pointerOwner.Release();
        }
        // Palm over a selection: cancel the transform drag
        // (restore, no undo) — never finish a shrink/distort
        // the hand caused by landing on a handle.
        if (_drag is DragMode.SelectMove or DragMode.SelectScale
            or DragMode.SelectFree or DragMode.SelectRotate
            or DragMode.TableLine or DragMode.SelectRect
            or DragMode.SelectLasso)
        {
            if (_drag is DragMode.SelectRect or DragMode.SelectLasso)
            { CancelOverlayPaint(); _lassoPoints.Clear(); }
            else CancelTransformDrag();
            _drag = DragMode.None;
            _touchEditing = false;
        }
        EndToolDragForPalm();
        _inkTwoFingerInert = false;
        _touchId = null; // panning stops, duster takes over
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ArmPalmResetTimer(); // missed lifts reset by timeout
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        BeginPalmRub(new Point(cx, cy), "cluster");
        DiagSvc.Log("palm",
            $"palmCluster contacts={_contacts.Count} " +
            $"tool={Tool} proofMm={TesterFixModule.PalmRubProofMm}");
        WritingStarted?.Invoke(this, EventArgs.Empty); // hide popovers/panel
        PalmEraseStep();
        return true;
    }

    // ----- Raw HID palm decision (2026-12-27) -----
    // Audit fix: only an explicit IR/Capacitive Settings
    // choice reaches here (Auto is log-only until a board
    // session verifies it; cluster fallback owns Auto).
    // Big touch (IR >300 / capacitive >158) IS the palm:
    // eraser cursor 90x135, lift ends the mode at once.
    // Rub proof still applies: a resting palm never
    // erases, the first rub erases from landing.
    private bool _rawPalmActive;
    // Trial11: a palm decision that arrives while blocked
    // (stylus-writing flag up because the board reports the
    // hand as a stylus, page swap, non-ink tool) must not
    // be dropped forever — heartbeats never START palm, so
    // a dropped first decision meant the hand wrote until
    // lift (left hand left-to-right report). Remember it
    // and retry on the next heartbeat while size holds.
    private (string BoardType, double Width, double Height)?
        _pendingRawPalm;
    // Fix7: raw tracker is holding lift evidence (zero/dip
    // reports inside the flicker hold). The hand may already
    // be gone; a fresh writer down now ends palm at once
    // instead of waiting out the hold. Cleared by the next
    // palm-size report (hand still rubbing) or palm end.
    private bool _rawPalmPendingEnd;

    // Trial7: HID contact size proven to drive the eraser
    // on this board (reader fires once). Cluster trigger
    // inert from then on; palm = single big contact only.
    private bool _hidSizeDrivesEraser;
    // Where _palmPos last came from + when a real pointer
    // position fed it (diagnostics + PalmEraseStep source
    // choice). The HID decision itself carries no X/Y.
    private string _palmPosSource = "none";
    private double _palmPosFedAtMs = double.MinValue;
    private Point? _palmCentreEma;
    private Point? _palmLandingPos;
    private DateTime _lastPalmStepLogUtc = DateTime.MinValue;

    public void SetHidSizeDrivesEraser()
    {
        if (_hidSizeDrivesEraser) return;
        _hidSizeDrivesEraser = true;
        DiagSvc.Log("raw-palm",
            "hid size drives eraser: cluster inert, " +
            "palm=single big contact only");
    }

    /// <summary>Seed a rub: landing point known (capsule
    /// starts there) or unknown (first PalmEraseStep centre
    /// becomes the landing — never seed rub proof at a
    /// stale/(0,0) _palmPos, trial6 root cause).</summary>
    private void BeginPalmRub(Point? seed, string source)
    {
        _palmRubLogged = false;
        _palmPosSource = source;
        if (seed is { } p)
        {
            _palmPos = p;
            _palmLandingPos = p;
            _palmCentreEma = p;
            _palmRub.Reset(p.X, p.Y, NowMs);
        }
        else
        {
            _palmLandingPos = null;
            _palmCentreEma = null;
            _palmRub.Clear();
        }
    }

    /// <summary>Trial7 root-cause fix: the board reports
    /// the hand as ONE stylus/mouse/touch pointer with no
    /// touch contacts, and the HID decision has no X/Y —
    /// so the pointer events themselves feed the eraser
    /// position. True = handled, caller must not write.</summary>
    private bool FeedRawPalmPosition(Point pos, string source)
    {
        if (!_rawPalmActive) return false;
        _palmPos = pos;
        _palmPosSource = source;
        _palmPosFedAtMs = NowMs;
        _lastPalmActivityUtc = DateTime.UtcNow;
        PalmEraseStep();
        return true;
    }

    /// <summary>Real pen down: palm session ends now, whole
    /// state reset, pending decision dropped so no heartbeat
    /// can resurrect the eraser under the pen (Fix7). The
    /// rub commits as its one undo unit; the pen tool was
    /// never switched, so this same press writes.</summary>
    private void EndPalmForPenDown(string source)
    {
        bool anyPalm = _rawPalmActive || _palmActive
            || _inkPalmActive || _inkPalmSuppressed
            || _inkTwoFingerInert || _pendingRawPalm != null;
        _pendingRawPalm = null;
        _rawPalmPendingEnd = false;
        if (!anyPalm) return;
        DiagSvc.Log("palm",
            $"pen return: palm ended at once source={source} " +
            $"raw={_rawPalmActive} ink={_inkPalmActive}");
        ForceResetPalmState("real pen down");
        // ForceReset early-outs when only raw/pending state
        // existed; make the end unconditional here.
        if (_rawPalmActive || _palmActive)
            EndPalmErase(force: true);
        _rawPalmActive = false;
        _inkPalmActive = false;
        _inkPalmSuppressed = false;
        _inkTwoFingerInert = false;
        _inkPointers.Clear();
        ResetPinch();
    }

    /// <summary>Fresh finger/passive-pen down while palm is
    /// (still) active: ends palm only when the hand is gone
    /// — lift evidence pending in the raw hold, or palm
    /// activity stale — and this contact is not itself a
    /// big hand landing again (Fix7). Mid-rub downs and big
    /// contacts change nothing: wipe continuity, stamp and
    /// all-tool palm preserved. True = palm ended, caller
    /// proceeds to write with this same down.</summary>
    private bool TryEndPalmForFreshDown(Point pos,
        double contactSize, string source)
    {
        bool palmActive = _rawPalmActive || _palmActive
            || _inkPalmActive;
        if (!palmActive) return false;
        var (axesW, axesH) = AdoptRawAxes(pos);
        bool big = HandClassifyLogic.IsBigContact(axesW, axesH)
            || (contactSize > 0 && axesW <= 0 && axesH <= 0
                && HandClassifyLogic.IsBigContact(
                       contactSize, contactSize));
        double staleMs = _lastPalmActivityUtc == DateTime.MinValue
            ? double.MaxValue
            : (DateTime.UtcNow - _lastPalmActivityUtc)
                .TotalMilliseconds;
        if (!PalmReturnLogic.FreshDownEndsPalm(
                palmActive, realPen: false, big,
                _rawPalmPendingEnd, staleMs))
            return false;
        DiagSvc.Log("palm",
            $"pen return: fresh down ended palm source={source} " +
            $"pendingEnd={_rawPalmPendingEnd} staleMs={staleMs:0} " +
            $"axes={axesW:0}x{axesH:0}");
        EndPalmForPenDown(source);
        return true;
    }

    public void SetRawPalmDecision(
        bool palmActive, string boardType,
        double width, double height,
        bool heartbeat = false, bool pendingEnd = false)
    {
        if (!palmActive)
        {
            _pendingRawPalm = null;
            _rawPalmPendingEnd = false;
            if (!_rawPalmActive) return;
            _rawPalmActive = false;
            DiagSvc.Log("raw-palm",
                $"lift boardType={boardType} " +
                $"width={width:0} height={height:0} mode=off");
            EndPalmErase(force: true);
            return;
        }
        if (_rawPalmActive)
        {
            // Heartbeat / repeat decision: HID reports own
            // lift, refresh activity so no canvas timer
            // kills a palm the aggregate still holds. Fix7:
            // while lift evidence is pending the hand may be
            // gone — record it and do NOT refresh activity,
            // so a returning writer down ends palm at once
            // instead of waiting out the hold.
            _rawPalmPendingEnd = pendingEnd;
            if (!pendingEnd)
                _lastPalmActivityUtc = DateTime.UtcNow;
            return;
        }
        // A heartbeat never STARTS palm on its own (only a
        // change does): after a pen takeover / reset the
        // hand must lift and land again, not resurrect
        // mid-ink. Trial11 exception: a change decision
        // that was blocked when it arrived is pending and
        // the heartbeat retries exactly that decision.
        if (heartbeat && _pendingRawPalm == null) return;
        // Every tool (Post16Fix6): stamp/sticker, Pointer,
        // Select, Shapes, Laser, Lasso, Text included. Only
        // state guards block: page swap, real stylus writing,
        // modal geometry drag live.
        if (!PalmEraseEnabled
            || PageSwapPending || StylusWriting
            || _geoDrag != GeoDrag.None
            || !PalmLogic.PalmEraseAllowedInTool(Tool))
        {
            if (!heartbeat)
            {
                _pendingRawPalm = (boardType, width, height);
                DiagSvc.Log("raw-palm",
                    $"decision pending (blocked) w={width:0} " +
                    $"h={height:0} stylusWriting={StylusWriting} " +
                    $"tool={Tool} pageSwap={PageSwapPending}");
            }
            return;
        }
        _pendingRawPalm = null;
        _rawPalmPendingEnd = false;
        // Trial7: a young landing stroke is the hand's own
        // scribble — discard it; established ink commits.
        double strokeAgeMs = (_touchWriting
                || _drag == DragMode.Draw)
            ? (DateTime.UtcNow - _liveStrokeStartedUtc)
                .TotalMilliseconds
            : double.MaxValue;
        double startDistanceDip = double.MaxValue;
        if (_liveStroke is { Points.Count: > 0 })
        {
            var fresh0 = _inkPointers.FreshPositions(NowMs);
            if (fresh0.Count > 0)
            {
                var (fcx, fcy, _) =
                    PalmLogic.Centroid(fresh0);
                double ddx = _liveStroke.Points[0].X - fcx;
                double ddy = _liveStroke.Points[0].Y - fcy;
                startDistanceDip =
                    Math.Sqrt(ddx * ddx + ddy * ddy);
            }
        }
        DiagSvc.Log("raw-palm",
            $"decision w={width:0} h={height:0} " +
            $"strokeAgeMs={strokeAgeMs:0} " +
            $"startDistDip={startDistanceDip:0}");
        switch (RawHidPalmLogic.StrokeActionOnRawPalm(
                    _touchWriting, _drag == DragMode.Draw,
                    strokeAgeMs, startDistanceDip))
        {
            case RawHidPalmLogic.RawPalmStrokeAction
                     .CommitTouchStroke:
                EndTouchInk();
                break;
            case RawHidPalmLogic.RawPalmStrokeAction
                     .DiscardTouchStroke:
                CancelTouchInk();
                break;
            case RawHidPalmLogic.RawPalmStrokeAction
                     .CommitDragStroke:
                FinishLiveStroke();
                _drag = DragMode.None;
                _pointerOwner.Release();
                break;
            case RawHidPalmLogic.RawPalmStrokeAction
                     .DiscardDragStroke:
                _liveStroke = null;
                ClearLiveInk();
                _drag = DragMode.None;
                _pointerOwner.Release();
                break;
        }
        if (_drag is DragMode.SelectMove or DragMode.SelectScale
            or DragMode.SelectFree or DragMode.SelectRotate
            or DragMode.TableLine or DragMode.SelectRect
            or DragMode.SelectLasso)
        {
            if (_drag is DragMode.SelectRect
                or DragMode.SelectLasso)
            { CancelOverlayPaint(); _lassoPoints.Clear(); }
            else CancelTransformDrag();
            _drag = DragMode.None;
            _touchEditing = false;
        }
        _palm.ObserveSinglePalm(Tool, qualified: true,
                                StylusWriting);
        if (!_palmActive) return;
        EndToolDragForPalm();
        _rawPalmActive = true;
        _inkTwoFingerInert = false;
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ArmPalmResetTimer();
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        // Seed from wherever the hand actually is: touch
        // contacts, else the ink pointers (the board's one
        // merged hand pointer), else unknown — first fed
        // pointer position becomes the landing. Seeding
        // rub proof at stale/(0,0) _palmPos was trial6's
        // never-erases root cause.
        Point? seed = null;
        string seedSource = "awaiting-pointer";
        var all = _contacts.AllContacts;
        if (all.Count > 0)
        {
            var (cx, cy, _) = PalmLogic.Centroid(
                all.Select(t => (t.X, t.Y)).ToList());
            seed = new Point(cx, cy);
            seedSource = "contacts";
        }
        else
        {
            var fresh = _inkPointers.FreshPositions(NowMs);
            if (fresh.Count > 0)
            {
                var (cx, cy, _) = PalmLogic.Centroid(fresh);
                seed = new Point(cx, cy);
                seedSource = "inkPointers";
            }
        }
        _palmRadius = (PalmFormulaModule.EraserCursorWidth
                       + PalmFormulaModule.EraserCursorHeight)
                      / 4.0; // 90x135 cursor, mean radius
        BeginPalmRub(seed, seedSource);
        DiagSvc.Log("raw-palm",
            $"palm boardType={boardType} width={width:0} " +
            $"height={height:0} cursor=90x135 mode=on " +
            $"seed={seedSource} " +
            $"pos={(seed is { } sp ? sp.ToString() : "unknown")}");
        WritingStarted?.Invoke(this, EventArgs.Empty);
        PalmEraseStep();
    }

    private void PalmEraseStep()
    {
        if (!_palmActive) return;
        // Centre source, best first (trial7): a pointer
        // position fed just now (the board's one merged
        // hand pointer — HID decision has no X/Y and touch
        // contacts are empty on this board), then touch
        // contacts, then fresh ink pointers. Never a stale
        // or (0,0) _palmPos: with no real centre there is
        // no step, rub proof simply waits for the hand.
        List<(double X, double Y)> points;
        double maxSize;
        string source;
        bool fedFresh = _rawPalmActive
            && NowMs - _palmPosFedAtMs <= 150;
        if (fedFresh)
        {
            points = new List<(double, double)>
                { (_palmPos.X, _palmPos.Y) };
            maxSize = PalmFormulaModule.EraserCursorHeight;
            source = _palmPosSource;
        }
        else if (_contacts.Count > 0)
        {
            var all = _contacts.AllContacts;
            points = all.Select(t => (t.X, t.Y)).ToList();
            maxSize = _rawPalmActive
                ? PalmFormulaModule.EraserCursorHeight
                : all.Max(t => t.Size);
            source = "contacts";
        }
        else if (_inkPointers.Count > 0)
        {
            points = _inkPointers.FreshPositions(NowMs)
                .ToList();
            maxSize = _rawPalmActive
                ? PalmFormulaModule.EraserCursorHeight
                : Math.Max(40,
                    _inkPointers.MaxContactSizeDip);
            source = "inkPointers";
        }
        else return; // no real centre yet: wait for hand
        if (points.Count == 0) return;
        _lastPalmActivityUtc = DateTime.UtcNow;
        var (rawCx, rawCy, spread) =
            PalmLogic.Centroid(points);
        // EMA-smoothed centre: duster + capsule follow the
        // hand without single-sample centroid jumps.
        double cx = rawCx, cy = rawCy;
        if (_palmCentreEma is { } ema)
            (cx, cy) = PalmLogic.SmoothCentroid(
                ema.X, ema.Y, rawCx, rawCy);
        _palmCentreEma = new Point(cx, cy);
        var centre = new Point(cx, cy);
        if (_palmLandingPos == null)
        {
            // First real centre is the landing: rub proof
            // starts here, not at a stale seed.
            _palmLandingPos = centre;
            _palmRub.Reset(cx, cy, NowMs);
        }
        _palmRadius = _rawPalmActive
            ? (PalmFormulaModule.EraserCursorWidth
               + PalmFormulaModule.EraserCursorHeight) / 4.0
            : PalmLogic.EraseRadius(spread, maxSize);
        // Minimal rub proof (~2 mm): session/inert state is
        // instant on landing, erase steps start on the first
        // real rub movement. Resting palm never erases; a
        // rub erases from its landing point (capsule seeded
        // there) so no white scribble / unerased start.
        var metrics = PhysicalDisplayMetrics.For(this);
        bool wasQualified = _palmRub.Qualified;
        bool queued = false;
        if (_palmRub.Observe(cx, cy, NowMs, metrics.DipPerMm))
        {
            if (!wasQualified && !_palmRubLogged)
            {
                _palmRubLogged = true;
                DiagSvc.Log("palm",
                    $"palm erase qualified raw={_rawPalmActive} " +
                    $"latencyMs={_palmRub.QualifiedAfterMs:0} " +
                    $"travelDip={_palmRub.CumulativeDip:0.0} " +
                    $"points={points.Count} source={source}");
                // Seed capsule at landing centroid.
                QueueErase(_palmLandingPos.Value,
                           _palmRadius, partial: true,
                           newPath: true);
                queued = true;
            }
            // Hand rub is always partial (Note duster). The
            // capsule cut interpolates the rub path, so fast
            // rubs leave no gaps.
            if (!IsUnderToolbar(centre))
            {
                QueueErase(centre, _palmRadius,
                           partial: true);
                queued = true;
            }
        }
        _palmPos = centre;
        _palmPosSource = source;
        if (_rawPalmActive
            && (DateTime.UtcNow - _lastPalmStepLogUtc)
                .TotalMilliseconds >= 500)
        {
            _lastPalmStepLogUtc = DateTime.UtcNow;
            DiagSvc.Log("raw-palm",
                $"step pos={centre} source={source} " +
                $"dir={( _palmLandingPos is { } lp ? (centre.X >= lp.X ? "L2R" : "R2L") : "?")} " +
                $"points={points.Count} " +
                $"qualified={_palmRub.Qualified} " +
                $"queueErase={queued} " +
                $"radius={_palmRadius:0}");
        }
        // Overlay-only refresh: whole-canvas InvalidateVisual
        // per rub sample re-rasterised page+ink on the weak
        // board (lag). Erase visuals/mask invalidate their
        // own bounds via the erase frame handler.
        RefreshEraseOverlay();
    }

    /// <summary>Ends the rub: everything erased becomes one undoable
    /// action (same event the eraser tool uses). A multi-pointer
    /// palm still holding 2+ pointers never ends from a stray
    /// touch-up of another flavour; only below-2 (InkPointerUp)
    /// or an explicit force (reset / real pen) ends it.</summary>
    private void EndPalmErase(bool force = false)
    {
        // Trial7: raw palm lift is owned by RawHid (HID
        // lift/timeout/device removal) or an explicit force
        // (real pen, reset, heartbeat-timeout backstop).
        // A stray touch-up flavour must never end it and
        // desync the aggregate, which would not re-fire.
        if (_rawPalmActive && !force) return;
        if (_inkPalmActive
            && _inkPointers.Count >= 2
            && !force)
            return;
        bool wasErasing = _palmActive;
        if (wasErasing) ReleasePan(null);
        _rawPalmActive = false;
        _rawPalmPendingEnd = false;
        if (force) _pendingRawPalm = null;
        _palmCentreEma = null;
        _palmLandingPos = null;
        _palmPosFedAtMs = double.MinValue;
        _palmRub.Clear();
        _inkPalmActive = false;
        _palmFingerLast = new();
        _palm.Lift(); // pen tool was never switched: live again now
        if (!wasErasing) return;
        CommitEraseSession();
        InvalidateVisual();
    }

    private void DrawPalmFeedback(DrawingContext dc)
    {
        // Nothing on hover/select: a duster glyph only while the
        // hand is actively erasing, gone on lift.
        if (_palmActive)
            DusterGlyph.Draw(dc, _palmPos, _palmRadius);
        else if (_drag == DragMode.Erase && _eraserPos is { } pos)
            DusterGlyph.Draw(dc, pos, EraserRadiusDip);
    }

    // ----- Helpers -----

    private void AddLaserPoint(Point pos)
    {
        NoteInteraction(); // Linear page scaling while trail paints
        // Cap + spacing: a 1000 Hz mouse queued ~900 points per
        // trail, each repaint allocating a pen+brush per segment.
        if (_laser.Count > 0)
        {
            var last = _laser[^1].Pos;
            double dx = pos.X - last.X, dy = pos.Y - last.Y;
            if (dx * dx + dy * dy < 4) return; // < 2 DIP apart
        }
        _laser.Add((pos, DateTime.UtcNow));
        if (_laser.Count > 240) _laser.RemoveRange(0, _laser.Count - 240);
        if (!_laserTimer.IsEnabled) _laserTimer.Start();
        InvalidateVisual();
    }

    private Stroke NewStroke(Point screenPos, double pressure)
    {
        var p = ScreenToPage(screenPos);
        if (Tool == ToolKind.Highlighter)
        {
            return new Stroke
            {
                Color = HighlighterModule.VisibleColour(HighlighterColor),
                Width = InkPalette.ClampHighlighterThickness(HighlighterThickness),
                Opacity = HighlighterModule.Opacity,
                IsHighlighter = true,
                PressureSensitive = false,
                Points = { new InkPoint(p.X, p.Y, pressure) }
            };
        }

        var (widthFactor, pressureSensitive) = PenTypeInfo.Of(CurrentPenType);
        return new Stroke
        {
            Color = CurrentColor,
            Width = CurrentThickness * widthFactor,
            Opacity = 1,
            PressureSensitive = pressureSensitive,
            Pen = CurrentPenType,
            Texture = CurrentTextureKind,
            Points = { new InkPoint(p.X, p.Y, pressure) }
        };
    }

}
