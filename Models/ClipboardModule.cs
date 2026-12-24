namespace AhsAnnotate.Models;

/// <summary>
/// Internal clipboard only: copy stores deep clones (never an
/// instant duplicate), paste hands back fresh clones placed for
/// the target page. Same page: cascade offset beside the
/// original. Another slide/tab: centred on that page, clamped
/// inside it, repeated pastes cascade from the centre. The
/// clipboard survives page and tab switches because it lives
/// here, not on a page. Undo/autosave/selection are the caller's.
/// </summary>
public sealed class ClipboardModule
{
    private readonly List<Stroke> _items = new();
    private string _sourceKey = "";
    private int _pasteCount;

    public bool HasInk => _items.Count > 0;
    public int Count => _items.Count;

    /// <summary>Copy = clipboard only. Returns items stored.</summary>
    public int Copy(IEnumerable<Stroke> selection, string sourceKey)
    {
        _items.Clear();
        foreach (var s in selection)
            if (s.Points.Count > 0) _items.Add(s.Clone());
        _sourceKey = sourceKey ?? "";
        _pasteCount = 0;
        return _items.Count;
    }

    public void Clear()
    {
        _items.Clear();
        _sourceKey = "";
        _pasteCount = 0;
    }

    /// <summary>Fresh clones for one paste onto the target page,
    /// already translated. Empty when the clipboard is empty.</summary>
    public List<Stroke> Paste(string targetKey, double pageWidthPt,
                              double pageHeightPt)
    {
        if (_items.Count == 0) return new List<Stroke>();
        _pasteCount++;
        double cascade = 18.0 * _pasteCount;
        double dx, dy;
        if (targetKey == _sourceKey)
        {
            dx = cascade; dy = cascade;
        }
        else
        {
            var b = SelectionFlipModule.BoundsOf(_items);
            double w = b.MaxX - b.MinX, h = b.MaxY - b.MinY;
            double wantMinX = (pageWidthPt - w) / 2 + cascade - 18;
            double wantMinY = (pageHeightPt - h) / 2 + cascade - 18;
            // Clamp inside the page when it fits; oversize ink
            // pins to the top-left rather than vanishing off-page.
            wantMinX = w <= pageWidthPt
                ? Math.Clamp(wantMinX, 0, pageWidthPt - w)
                : 0;
            wantMinY = h <= pageHeightPt
                ? Math.Clamp(wantMinY, 0, pageHeightPt - h)
                : 0;
            dx = wantMinX - b.MinX;
            dy = wantMinY - b.MinY;
        }
        return _items.Select(s => s.Clone(dx, dy)).ToList();
    }
}
