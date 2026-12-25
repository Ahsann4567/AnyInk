namespace AhsAnnotate.Models;

/// <summary>
/// Text annotation model (Gemini trial Text tool). Pure logic,
/// platform-neutral so Linux cross + LogicTests compile it too.
/// A text annotation is a normal Stroke (Kind=Text) whose Points
/// are the 4 box corners (TL,TR,BR,BL) — exactly like Stamp/Table
/// — so selection, move/scale/rotate, copy/flip, delete, undo,
/// autosave and .ink all reuse the proven stroke pipeline.
/// Text/TextSize ride on the Stroke itself.
/// </summary>
public static class TextAnnotationModule
{
    public const double DefaultSize = 28;
    public const double MinSize = 12;
    public const double MaxSize = 96;
    public const int MaxChars = 2000;

    public static double ClampSize(double size) =>
        double.IsFinite(size)
            ? Math.Clamp(size, MinSize, MaxSize) : DefaultSize;

    /// <summary>Trim outer blank lines/spaces, normalise CRLF,
    /// cap length. Empty result = no annotation.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string t = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (t.Length > MaxChars) t = t[..MaxChars].TrimEnd();
        return t;
    }

    public static string[] Lines(string? text) =>
        Normalize(text).Split('\n');

    /// <summary>Estimated box for the text at <paramref name="size"/>.
    /// Width estimate is deliberately generous (0.62em avg glyph,
    /// wide-script safe-ish); rendering wraps inside the box, and
    /// the teacher can scale the box with selection handles.</summary>
    public static (double W, double H) EstimateBox(string? text,
                                                   double size)
    {
        size = ClampSize(size);
        string[] lines = Lines(text);
        int longest = 1;
        foreach (string line in lines)
            longest = Math.Max(longest, line.Length);
        double w = Math.Clamp(longest * size * 0.62 + size * 0.8,
                              size * 3, 1400);
        double h = Math.Max(1, lines.Length) * size * 1.32 + size * 0.35;
        return (w, h);
    }

    /// <summary>4 corners for a box whose top-left is (x,y).</summary>
    public static List<InkPoint> BoxPoints(double x, double y,
                                         double w, double h) => new()
    {
        new InkPoint(x, y), new InkPoint(x + w, y),
        new InkPoint(x + w, y + h), new InkPoint(x, y + h),
    };

    /// <summary>Build a text stroke anchored at the tap point,
    /// kept inside the page when page size is known.</summary>
    public static Stroke? Create(string? text, double x, double y,
                                 double size, string color, int page,
                                 double pageW = 0, double pageH = 0)
    {
        string t = Normalize(text);
        if (t.Length == 0) return null;
        size = ClampSize(size);
        var (w, h) = EstimateBox(t, size);
        if (pageW > w) x = Math.Clamp(x, 0, pageW - w);
        if (pageH > h) y = Math.Clamp(y, 0, pageH - h);
        return new Stroke
        {
            Page = page,
            Kind = ShapeKind.Text,
            Color = string.IsNullOrWhiteSpace(color)
                ? "#FF111318" : color,
            Width = 2,
            Text = t,
            TextSize = size,
            Points = BoxPoints(x, y, w, h),
        };
    }

    /// <summary>Apply edited text/size to an existing annotation,
    /// keeping its top-left anchor; box re-estimated but never
    /// shrunk below the current box width (manual scale kept).</summary>
    public static bool ApplyEdit(Stroke stroke, string? text,
                                 double size)
    {
        string t = Normalize(text);
        if (t.Length == 0 || stroke.Points.Count < 4) return false;
        size = ClampSize(size);
        double x = stroke.Points.Min(p => p.X);
        double y = stroke.Points.Min(p => p.Y);
        double oldW = stroke.Points.Max(p => p.X) - x;
        var (w, h) = EstimateBox(t, size);
        w = Math.Max(w, Math.Min(oldW, 1400));
        stroke.Text = t;
        stroke.TextSize = size;
        stroke.Points = BoxPoints(x, y, w, h);
        return true;
    }

    public static bool IsText(Stroke? s) =>
        s is { Kind: ShapeKind.Text } && !string.IsNullOrEmpty(s.Text);
}
