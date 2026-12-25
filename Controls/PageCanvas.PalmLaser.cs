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
        _inkTwoFingerInert = false;
        _touchId = null; // panning stops, duster takes over
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ArmPalmResetTimer(); // missed lifts reset by timeout
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        _palmPos = new Point(cx, cy); // rub path starts at the hand
        WritingStarted?.Invoke(this, EventArgs.Empty); // hide popovers/panel
        PalmEraseStep();
        return true;
    }

    private void PalmEraseStep()
    {
        if (!_palmActive) return;
        // Multi-pointer palm erases at the ink pointers' centroid
        // (fingers may have arrived as stylus/mouse, with no touch
        // contacts at all); touch palm uses the contacts.
        List<(double X, double Y)> points;
        double maxSize;
        if (_inkPalmActive && _inkPointers.Count > 0)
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
        if (points.Count == 2)
        {
            // Two fingers: erase under EACH finger at a fixed
            // radius, never one huge disc at the centroid —
            // fingers far apart cut everything between them.
            _palmRadius = PalmLogic.TwoFingerEraseRadiusDip;
            var nextLast = new List<Point>();
            foreach (var pt in points)
            {
                var pos = new Point(pt.X, pt.Y);
                // Segment from THIS finger's last position
                // (nearest match), so a fast rub has no gaps
                // and never a capsule across to the other finger.
                Point? last = null;
                double best = 160;
                foreach (var prev in _palmFingerLast)
                {
                    double d = (pos - prev).Length;
                    if (d < best) { best = d; last = prev; }
                }
                if (last is { } lp)
                {
                    _eraseLastScreen = lp;
                    _eraseLastPage = ScreenToPage(lp);
                    QueueErase(pos, _palmRadius, partial: true);
                }
                else
                    QueueErase(pos, _palmRadius, partial: true,
                               newPath: true);
                nextLast.Add(pos);
            }
            _palmFingerLast = nextLast;
            _eraseLastScreen = null;
            _eraseLastPage = null;
        }
        else
        {
            _palmRadius = PalmLogic.EraseRadius(spread, maxSize);
            // Hand rub is always partial (Note duster). The
            // capsule cut interpolates the rub path, so fast
            // rubs leave no gaps.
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
