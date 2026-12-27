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
        return MultiTouchModule.PalmClusterIndices(
            pts, metrics.DipPerMm).Length
            >= PalmLogic.PalmContactCount;
    }

    /// <summary>Starts palm erase if the current contacts look like a
    /// whole hand. Returns true when the gesture is now a duster.</summary>
    private bool TryStartPalmErase()
    {
        if (!PalmEraseEnabled) return false;
        if (_palmActive) return true;
        // One contact writes, always — unless the classifier has
        // proven a rubbing palm (averaged size + travel, writer
        // locked out). Resting/flat single contacts never erase.
        if (_contacts.Count == 1
            && _singlePalm.Intent != SinglePalmIntent.Palm)
            return false;
        if (PageSwapPending) return false; // never erase the wrong page
        if (_contacts.Count == 0) return false;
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
        _inkTwoFingerInert = false;
        _touchId = null; // panning stops, duster takes over
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ArmPalmResetTimer(); // missed lifts reset by timeout
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        _palmPos = new Point(cx, cy); // rub path starts at the hand
        _palmRub.Reset(cx, cy, NowMs);
        _palmRubLogged = false;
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

    public void SetRawPalmDecision(
        bool palmActive, string boardType,
        double width, double height)
    {
        if (!palmActive)
        {
            if (!_rawPalmActive) return;
            _rawPalmActive = false;
            DiagSvc.Log("raw-palm",
                $"lift boardType={boardType} " +
                $"width={width:0} height={height:0} mode=off");
            EndPalmErase(force: true);
            return;
        }
        // Audit fix: raw palm never drives erasing while
        // multitouch is on (two writers own the contacts).
        if (_rawPalmActive || !PalmEraseEnabled
            || MultiTouchEnabled
            || PageSwapPending || StylusWriting)
            return;
        if (!PalmLogic.IsInkTool(Tool)) return;
        // Audit fix: raw width alone never cancels ink. A
        // young stroke is COMMITTED, not discarded — the
        // rub can erase it, cancelled ink is simply lost.
        // (Cluster palm keeps its proven-rub discard rule;
        // this path is a single width reading.)
        switch (RawHidPalmLogic.StrokeActionOnRawPalm(
                    _touchWriting, _drag == DragMode.Draw))
        {
            case RawHidPalmLogic.RawPalmStrokeAction
                     .CommitTouchStroke:
                EndTouchInk();
                break;
            case RawHidPalmLogic.RawPalmStrokeAction
                     .CommitDragStroke:
                FinishLiveStroke();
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
        _rawPalmActive = true;
        _inkTwoFingerInert = false;
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ArmPalmResetTimer();
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        var all = _contacts.AllContacts;
        if (all.Count > 0)
        {
            var (cx, cy, _) = PalmLogic.Centroid(
                all.Select(t => (t.X, t.Y)).ToList());
            _palmPos = new Point(cx, cy);
        }
        _palmRadius = (PalmFormulaModule.EraserCursorWidth
                       + PalmFormulaModule.EraserCursorHeight)
                      / 4.0; // 90x135 cursor, mean radius
        _palmRub.Reset(_palmPos.X, _palmPos.Y, NowMs);
        _palmRubLogged = false;
        DiagSvc.Log("raw-palm",
            $"palm boardType={boardType} width={width:0} " +
            $"height={height:0} cursor=90x135 mode=on");
        WritingStarted?.Invoke(this, EventArgs.Empty);
        PalmEraseStep();
    }

    private void PalmEraseStep()
    {
        if (!_palmActive) return;
        // Multi-pointer palm erases at the ink pointers' centroid
        // (fingers may have arrived as stylus/mouse, with no touch
        // contacts at all); touch palm uses the contacts.
        List<(double X, double Y)> points;
        double maxSize;
        if (_rawPalmActive)
        {
            var allRaw = _contacts.AllContacts;
            points = allRaw.Count > 0
                ? allRaw.Select(t => (t.X, t.Y)).ToList()
                : new List<(double, double)>
                    { (_palmPos.X, _palmPos.Y) };
            maxSize = PalmFormulaModule.EraserCursorHeight;
        }
        else if (_inkPalmActive && _inkPointers.Count > 0)
        {
            points = _inkPointers.Positions.ToList();
            maxSize = 40;
        }
        else
        {
            if (_contacts.Count == 0) return;
            var all = _contacts.AllContacts;
            points = all.Select(t => (t.X, t.Y)).ToList();
            maxSize = all.Max(t => t.Size);
        }
        _lastPalmActivityUtc = DateTime.UtcNow;
        var (cx, cy, spread) = PalmLogic.Centroid(points);
        var centre = new Point(cx, cy);
        _palmRadius = _rawPalmActive
            ? (PalmFormulaModule.EraserCursorWidth
               + PalmFormulaModule.EraserCursorHeight) / 4.0
            : PalmLogic.EraseRadius(spread, maxSize);
        // Minimal rub proof (~2 mm): session/inert state is
        // instant on landing, erase steps start on the first
        // real rub movement. Resting palm never erases; a
        // rub erases from its landing point (capsule seeded
        // at _palmPos) so no white scribble / unerased start.
        var metrics = PhysicalDisplayMetrics.For(this);
        bool wasQualified = _palmRub.Qualified;
        if (_palmRub.Observe(cx, cy, NowMs, metrics.DipPerMm))
        {
            if (!wasQualified && !_palmRubLogged)
            {
                _palmRubLogged = true;
                DiagSvc.Log("palm",
                    $"palmCluster erase latencyMs=" +
                    $"{_palmRub.QualifiedAfterMs:0} " +
                    $"travelDip={_palmRub.CumulativeDip:0.0} " +
                    $"contacts={points.Count}");
                // Seed capsule at landing centroid.
                QueueErase(_palmPos, _palmRadius, partial: true,
                           newPath: true);
            }
            // Hand rub is always partial (Note duster). The
            // capsule cut interpolates the rub path, so fast
            // rubs leave no gaps.
            if (!IsUnderToolbar(centre))
                QueueErase(centre, _palmRadius, partial: true);
        }
        _palmPos = centre;
        InvalidateVisual(); // duster feedback follows the hand
    }

    /// <summary>Ends the rub: everything erased becomes one undoable
    /// action (same event the eraser tool uses). A multi-pointer
    /// palm still holding 2+ pointers never ends from a stray
    /// touch-up of another flavour; only below-2 (InkPointerUp)
    /// or an explicit force (reset / real pen) ends it.</summary>
    private void EndPalmErase(bool force = false)
    {
        if (_inkPalmActive
            && _inkPointers.Count >= InkPointerTracker.PalmPointerCount
            && !force)
            return;
        bool wasErasing = _palmActive;
        _rawPalmActive = false;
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
            Points = { new InkPoint(p.X, p.Y, pressure) }
        };
    }

}
