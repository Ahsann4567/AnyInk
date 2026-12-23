namespace AhsAnnotate.Models;

/// <summary>
/// Live shape preview cache key (weak-PC shape report): the
/// preview visual is rebuilt only when this key changes, so the
/// key must capture EVERYTHING that changes the drawn shape.
/// The old key used only the last point: a table drags by
/// rewriting all four corners, and its last corner is
/// (originX, endY), so dragging a table purely horizontally
/// never changed the key and the live preview stayed frozen at
/// its degenerate start size — the shape only appeared on lift.
/// Bounds + first/second/last points + count + kind + width +
/// view transform cover every shape kind (rect/ellipse/line end
/// point, table corners, free-path appends) with O(points) cost
/// only for the bounds scan of a usually 2-4 point shape.
/// Pure logic, covered by LogicTests.
/// </summary>
public readonly record struct ShapePreviewKey(
    Stroke? Stroke, ShapeKind Kind, double Width, int Points,
    double MinX, double MinY, double MaxX, double MaxY,
    double FirstX, double FirstY, double SecondX, double SecondY,
    double LastX, double LastY,
    double Scale, double OffX, double OffY)
{
    public static ShapePreviewKey For(Stroke stroke, double scale,
                                      double offX, double offY)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var p in stroke.Points)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        if (stroke.Points.Count == 0)
            minX = minY = maxX = maxY = 0;
        var first = stroke.Points.Count > 0 ? stroke.Points[0] : null;
        var second = stroke.Points.Count > 1 ? stroke.Points[1] : null;
        var last = stroke.Points.Count > 0 ? stroke.Points[^1] : null;
        return new ShapePreviewKey(
            stroke, stroke.Kind, stroke.Width, stroke.Points.Count,
            minX, minY, maxX, maxY,
            first?.X ?? 0, first?.Y ?? 0,
            second?.X ?? 0, second?.Y ?? 0,
            last?.X ?? 0, last?.Y ?? 0,
            scale, offX, offY);
    }
}

/// <summary>
/// Frame coalescer for the live shape preview (weak-PC report:
/// shape invisible while dragging, pen smooth). Pen ink already
/// paints at most once per display frame (CompositionTarget.
/// Rendering); shape drag repainted on EVERY input sample —
/// raw WM_POINTER history alone can deliver dozens of samples
/// per update, plus the WPF touch/mouse move for the same
/// position — and each repaint built a new DrawingVisual,
/// churned the visual tree and invalidated the whole canvas.
/// On a weak PC the UI/render queue never caught up until lift,
/// so no preview frame was ever presented mid-drag. Samples now
/// only update the stroke points (cheap); this coalescer turns
/// any number of requests between frames into exactly one
/// paint of the latest state, in the next frame — the same
/// contract live ink uses. Pure logic, covered by LogicTests.
/// </summary>
public sealed class FrameCoalescer
{
    private bool _queued;

    /// <summary>True when the caller must hook the next frame;
    /// false when a paint is already queued for it (this request
    /// folds into that paint, which reads the latest state).</summary>
    public bool Request()
    {
        if (_queued) return false;
        _queued = true;
        return true;
    }

    /// <summary>Frame arrived: clear the queue. True when a paint
    /// was pending and must run now.</summary>
    public bool Consume()
    {
        bool was = _queued;
        _queued = false;
        return was;
    }

    /// <summary>Drop a queued paint (drag ended/cancelled and the
    /// caller painted or cleared synchronously instead).</summary>
    public void Cancel() => _queued = false;

    public bool Queued => _queued;
}

/// <summary>Live intelligent-shape recognition cadence: the
/// freehand path paints synchronously on EVERY sample (weak PCs
/// included), but template recognition is O(points) and only
/// needs to refresh a few times per second to show the snapped
/// shape growing. Pure logic, covered by LogicTests.</summary>
public static class ShapePreviewLogic
{
    public static bool ShouldRecognize(
        double nowMs, double lastMs, int pointCount, int lastCount) =>
        pointCount >= 4 &&
        (lastCount == 0 || pointCount - lastCount >= 12 ||
         nowMs - lastMs >= 60);
}
