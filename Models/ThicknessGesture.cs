namespace AhsAnnotate.Models;

/// <summary>One thickness/colour slider gesture: preview samples
/// mutate the targets immediately (real-time on screen), while
/// the before-state is captured once so release commits exactly
/// one undo unit with the exact final value. Shared by the pen,
/// highlighter and shape modules; each module owns its own
/// instance so tools never write each other's gesture state.</summary>
public sealed record ThicknessChange(
    Stroke Stroke, double WidthBefore, double WidthAfter,
    string ColorBefore, string ColorAfter);

public sealed class ThicknessPreviewGesture
{
    private readonly Dictionary<Stroke, (double Width, string Color)>
        _before = new();

    public bool Active => _before.Count > 0;
    public int Samples { get; private set; }
    public double? LastWidth { get; private set; }

    /// <summary>Capture before-state once per target. Targets
    /// joining mid-gesture (selection changed) capture their
    /// current state, never an already-previewed value twice.</summary>
    public void Begin(IEnumerable<Stroke> targets)
    {
        foreach (var stroke in targets)
            _before.TryAdd(stroke, (stroke.Width, stroke.Color));
    }

    /// <summary>Apply one preview sample NOW. Returns only the
    /// strokes whose visible style actually changed, so the
    /// caller repaints exactly those, every move.</summary>
    public List<Stroke> Preview(double? width, string? color = null)
    {
        Samples++;
        if (width != null) LastWidth = Math.Max(0.25, width.Value);
        var changed = new List<Stroke>();
        foreach (var stroke in _before.Keys)
        {
            bool dirty = false;
            if (width != null)
            {
                double exact = Math.Max(0.25, width.Value);
                if (stroke.Width != exact)
                {
                    stroke.Width = exact;
                    dirty = true;
                }
            }
            if (color != null && stroke.Color != color)
            {
                stroke.Color = color;
                dirty = true;
            }
            if (dirty) changed.Add(stroke);
        }
        return changed;
    }

    /// <summary>Release: one change list, before = gesture start,
    /// after = exact final preview value. No net change (dragged
    /// back to start) commits nothing.</summary>
    public List<ThicknessChange> Commit()
    {
        var changes = new List<ThicknessChange>();
        foreach (var (stroke, before) in _before)
        {
            if (stroke.Width != before.Width ||
                stroke.Color != before.Color)
                changes.Add(new ThicknessChange(
                    stroke, before.Width, stroke.Width,
                    before.Color, stroke.Color));
        }
        _before.Clear();
        Samples = 0;
        LastWidth = null;
        return changes;
    }

    public void Cancel()
    {
        foreach (var (stroke, before) in _before)
        {
            stroke.Width = before.Width;
            stroke.Color = before.Color;
        }
        _before.Clear();
        Samples = 0;
        LastWidth = null;
    }
}
