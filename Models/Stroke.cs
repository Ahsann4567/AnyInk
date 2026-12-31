using System.Text.Json.Serialization;

namespace AhsAnnotate.Models;

public enum ToolKind
{
    Pointer,
    Pen,
    Highlighter,
    Eraser,
    Select,
    Shapes,
    Laser,
    /// <summary>Freeform lasso selection (appended: old values keep
    /// their meaning in persisted settings).</summary>
    Lasso,
    /// <summary>Tap-to-place stamp (star/check/...), appended v0.6.0.</summary>
    Stamp,
    /// <summary>Tap page, type a text annotation (Gemini trial,
    /// appended: old values keep their meaning).</summary>
    Text
}

/// <summary>How the eraser removes ink (persisted).</summary>
public enum EraserMode
{
    /// <summary>Only the touched part goes; the rest of the stroke stays.</summary>
    Partial,
    /// <summary>Touching a stroke removes the whole stroke.</summary>
    Stroke,
    /// <summary>One tap clears all ink on the page (undoable).</summary>
    ClearAll
}

/// <summary>Stamp icons placed by tap (Note-style). Appended values
/// only; stored in autosave/project files.</summary>
public enum StampKind
{
    Star, Check, Cross, Heart, Sun, Moon, Arrow, Exclaim,
    // Appended trial22 (Note sticker grid): old files unchanged.
    Smile, Sad, Flag
}

/// <summary>How the page may move. Fullscreen defaults to VerticalOnly.</summary>
public enum MoveLock
{
    /// <summary>Page pans freely in every direction.</summary>
    Free,
    /// <summary>Page moves up/down only, never left/right (fullscreen default).</summary>
    VerticalOnly,
    /// <summary>Page is fixed; only annotations can be moved/resized (Select tool).</summary>
    Locked
}

/// <summary>
/// Geometry kind of a <see cref="Stroke"/>. Shapes reuse the stroke pipeline
/// (autosave, undo, selection transform, vector export): for shapes,
/// Points holds the defining endpoints in page coordinates
/// (start/end, opposite corners, or centre + radius point for Circle).
/// </summary>
public enum ShapeKind
{
    Freehand,
    Line,
    Arrow,
    Rectangle,
    Ellipse,
    Circle,
    Triangle,
    RightTriangle,
    Axes,
    // Appended for the Note-style shape picker (v0.4.0): numeric values
    // of the kinds above are unchanged, so old autosaves still load.
    /// <summary>Square: opposite corners, sides equal by construction.</summary>
    Square,
    /// <summary>Isosceles trapezoid inside the drag box (short top).</summary>
    Trapezoid,
    /// <summary>Multi-vertex open polyline; Points are the vertices.</summary>
    Polyline,
    /// <summary>Straight dotted line between the two endpoints.</summary>
    DottedLine,
    /// <summary>Smooth open curve; Points are the smoothed path.</summary>
    Curve,
    /// <summary>Stamp icon; Points are its four box corners
    /// (TL, TR, BR, BL) so move/resize/rotate transform it exactly.</summary>
    Stamp,
    /// <summary>Table grid; Points are its four box corners
    /// (TL, TR, BR, BL), TableRows/TableCols on the stroke.</summary>
    Table,
    /// <summary>Text annotation; Points are its four box corners
    /// (TL, TR, BR, BL), Text/TextSize on the stroke. Appended
    /// (Gemini trial): old autosaves/.ink load unchanged.</summary>
    Text,
    /// <summary>Subject shape pack shape; Points are its four box
    /// corners (TL, TR, BR, BL), SubjectShapeId names the shape
    /// in the lazy AnyInk.SubjectShapes.dll catalog. Appended:
    /// old autosaves/.ink load unchanged.</summary>
    Subject,
    /// <summary>Tap-point polygon; Points are the vertices in
    /// order, closed back to the first. Appended 2026-12-26.</summary>
    Polygon,
    /// <summary>Fill-bucket region; Points are the region
    /// outline vertices, FillColor is the bucket colour,
    /// NoStroke. Appended 2026-12-26.</summary>
    FillRegion,
    /// <summary>Fixed benzene ring; Points are drag-box corners,
    /// BenzeneCircle selects circle vs alternating double bonds.
    /// Appended 2026-12-26.</summary>
    Benzene,
    /// <summary>Pasted screenshot/image; Points are its four box
    /// corners (TL, TR, BR, BL), ImageFile names the PNG in the
    /// page-images store. Free-scale/rotate/move like a shape.
    /// Appended 2026-12-26.</summary>
    Image,
    /// <summary>Dotted rubber band (trial22): click vertices,
    /// dotted closed polygon.</summary>
    DottedRubberBand
}

/// <summary>Note-style pen types. FIXED decision (v0.7.4): every
/// brush/pen uses the SAME chosen thickness, no per-type scaling;
/// types differ only in pressure feel. 100% opaque ink.</summary>
public enum PenType
{
    Fountain,
    Brush,
    Pencil,
    Marker,
    // Note ink-engine pen set (trial14, appended: old files load
    // unchanged). Hard/Bamboo/Texture/Magic join Brush/Mark(er)/
    // Laser to complete Note's seven pen types.
    Hard,
    Bamboo,
    Texture,
    Magic
}

/// <summary>Custom texture for the Texture pen (trial21, appended:
/// old files default Grain = the trial14 texture grain).</summary>
public enum TextureKind
{
    Grain,
    Chalk,
    Canvas,
    Rough,
    Dots
}

public static class PenTypeInfo
{
    public static (double WidthFactor, bool PressureSensitive) Of(PenType type) => type switch
    {
        // No opacity dimension: semi-transparent pen ink showed
        // through itself wherever strokes overlapped. Only the
        // highlighter (separate tool) is translucent.
        PenType.Marker or PenType.Hard => (1.0, false),
        _ => (1.0, true) // Fountain / Brush / Pencil: same thickness
    };
}

/// <summary>A point in PDF page coordinates (points, origin top-left of the page).</summary>
public sealed class InkPoint
{
    public double X { get; set; }
    public double Y { get; set; }

    /// <summary>Stylus pressure 0..1 (0.5 for mouse).</summary>
    public double P { get; set; } = 0.5;

    public InkPoint() { }

    public InkPoint(double x, double y, double pressure = 0.5)
    {
        X = x;
        Y = y;
        P = pressure;
    }

    public InkPoint Clone() => new(X, Y, P);
}

/// <summary>
/// One freehand stroke or shape. All geometry is stored in PDF points relative
/// to the top-left corner of its page, so ink stays anchored to the page under
/// any zoom/pan of the view.
/// </summary>
public sealed class Stroke
{
    /// <summary>Legacy page index (v0.1/v0.2 autosave; also written as the
    /// current sequence index for downgrade compatibility).</summary>
    public int Page { get; set; }

    /// <summary>Stable page identity (PageEntry.Id) — authoritative since
    /// v0.3.0. Empty in legacy files; migrated from <see cref="Page"/>.</summary>
    public string PageId { get; set; } = "";

    /// <summary>Freehand (default, v0.1 files) or a math/geometry shape.</summary>
    public ShapeKind Kind { get; set; } = ShapeKind.Freehand;

    /// <summary>Colour as #AARRGGBB.</summary>
    public string Color { get; set; } = "#FFDC2626";

    /// <summary>Shape fill colour #AARRGGBB, separate from stroke
    /// Color. Null = no fill (default; old files load unfilled).</summary>
    public string? FillColor { get; set; }
    /// <summary>Shape outline off (Stroke checkbox unticked):
    /// fill-only shape. Old files default false = stroke on.</summary>
    public bool NoStroke { get; set; }

    /// <summary>Stroke width in PDF points (before pressure modulation).</summary>
    public double Width { get; set; } = 3;

    /// <summary>Stored opacity. Only highlighter ink may be below
    /// 1; pen/shape ink is forced opaque by EffectiveOpacity, which
    /// also repairs legacy translucent pencil/brush strokes.</summary>
    public double Opacity { get; set; } = 1;

    /// <summary>True only for highlighter ink (appended v0.5.9;
    /// legacy highlighter strokes are recognised by signature).</summary>
    public bool IsHighlighter { get; set; }

    public bool PressureSensitive { get; set; } = true;

    /// <summary>Pen type that laid this ink (v0.4.0, appended: old
    /// autosaves default to Fountain and render as before). Brush
    /// strokes render/export with brush taper (width dynamics only;
    /// ink itself is always fully opaque).</summary>
    public PenType Pen { get; set; } = PenType.Fountain;

    /// <summary>Custom texture grain (only Pen == Texture).</summary>
    public TextureKind Texture { get; set; } = TextureKind.Grain;

    /// <summary>Which stamp icon (only when Kind == Stamp).</summary>
    public StampKind Stamp { get; set; } = StampKind.Star;

    /// <summary>Table grid size (only when Kind == Table).</summary>
    public int TableRows { get; set; } = 3;
    public int TableCols { get; set; } = 3;

    /// <summary>Custom table line positions as fractions (0..1)
    /// across the box, one per line incl. both borders
    /// (count = rows/cols + 1). Empty = evenly spaced (all tables
    /// made before line-dragging, and fresh tables). Persisted in
    /// autosave/.ink; export draws from the same fractions.</summary>
    public List<double> TableRowPositions { get; set; } = new();
    public List<double> TableColPositions { get; set; } = new();

    /// <summary>Text annotation body (only when Kind == Text;
    /// null in every older file).</summary>
    public string? Text { get; set; }

    /// <summary>Text annotation font size in page points
    /// (only when Kind == Text).</summary>
    public double TextSize { get; set; } = 28;

    /// <summary>Subject pack shape id (only when Kind == Subject).</summary>
    public string? SubjectShapeId { get; set; }
    /// <summary>Benzene inner circle (default) instead of
    /// alternating double bonds.</summary>
    public bool BenzeneCircle { get; set; } = true;
    /// <summary>PNG file name (only when Kind == Image).</summary>
    public string? ImageFile { get; set; }

    [JsonIgnore]
    public InkProfile Profile => Pen switch
    {
        PenType.Brush => InkProfile.Brush,
        PenType.Hard => InkProfile.Hard,
        PenType.Bamboo => InkProfile.Bamboo,
        PenType.Texture => Texture switch
        {
            TextureKind.Chalk => InkProfile.TextureChalk,
            TextureKind.Canvas => InkProfile.TextureCanvas,
            TextureKind.Rough => InkProfile.TextureRough,
            TextureKind.Dots => InkProfile.TextureDots,
            _ => InkProfile.Texture
        },
        PenType.Magic => InkProfile.Magic,
        _ => InkProfile.Standard
    };

    public List<InkPoint> Points { get; set; } = new();

    /// <summary>Highlighter is the ONLY translucent ink. Legacy
    /// files have no IsHighlighter flag: their highlighter strokes
    /// are the freehand, non-pressure, ~0.45-opacity ones (marker
    /// is non-pressure too but stored opaque, so it stays opaque).
    /// TS-11: the stored opacity is preserved as-is — the old
    /// floor (Math.Max(Opacity, HighlighterModule.Opacity)) silently
    /// raised legacy 0.45 strokes to 0.55 on every load/render/
    /// export. New strokes are created with Opacity =
    /// HighlighterModule.Opacity (0.55), so they are unaffected.</summary>
    [JsonIgnore]
    public bool IsHighlighterInk => IsHighlighter ||
        (Kind == ShapeKind.Freehand && !PressureSensitive &&
         Opacity <= 0.5);

    [JsonIgnore]
    public double EffectiveOpacity => IsHighlighterInk
        ? Math.Clamp(Opacity, 0.05, 1.0)
        : 1.0;

    [JsonIgnore]
    public bool IsShape => Kind != ShapeKind.Freehand;

    /// <summary>Deep copy, optionally offset in page points (duplicate /
    /// paste beside the original). Page identity is copied; the caller
    /// reassigns it when pasting onto another page.</summary>
    public Stroke Clone(double dx = 0, double dy = 0)
    {
        var points = new List<InkPoint>(Points.Count);
        for (int i = 0; i < Points.Count; i++)
        {
            var pt = Points[i];
            points.Add(new InkPoint(pt.X + dx, pt.Y + dy, pt.P));
        }
        return new Stroke
        {
            Page = Page,
            PageId = PageId,
            Kind = Kind,
            Color = Color,
            FillColor = FillColor,
            NoStroke = NoStroke,
            Width = Width,
            Opacity = Opacity,
            IsHighlighter = IsHighlighter,
            PressureSensitive = PressureSensitive,
            Pen = Pen,
            Texture = Texture,
            Stamp = Stamp,
            TableRows = TableRows,
            TableCols = TableCols,
            TableRowPositions = new List<double>(TableRowPositions),
            TableColPositions = new List<double>(TableColPositions),
            Text = Text,
            TextSize = TextSize,
            SubjectShapeId = SubjectShapeId,
            BenzeneCircle = BenzeneCircle,
            ImageFile = ImageFile,
            Points = points
        };
    }

    /// <summary>Copy of every field EXCEPT the points (empty
    /// list). The eraser cutter builds surviving pieces this way:
    /// Clone() deep-copied every point of a long stroke only for
    /// the caller to throw the copy away and install the piece's
    /// points — a full wasted clone per piece per cut (v0.6.7).</summary>
    public Stroke CloneShell() => new()
    {
        Page = Page,
        PageId = PageId,
        Kind = Kind,
        Color = Color,
        FillColor = FillColor,
        Width = Width,
        Opacity = Opacity,
        IsHighlighter = IsHighlighter,
        PressureSensitive = PressureSensitive,
        Pen = Pen,
        Texture = Texture,
        Stamp = Stamp,
        TableRows = TableRows,
        TableCols = TableCols,
        TableRowPositions = new List<double>(TableRowPositions),
        TableColPositions = new List<double>(TableColPositions),
        Text = Text,
        TextSize = TextSize,
        SubjectShapeId = SubjectShapeId,
        BenzeneCircle = BenzeneCircle,
        ImageFile = ImageFile,
        NoStroke = NoStroke,
        Points = new List<InkPoint>()
    };
}

/// <summary>Serialised annotation file for one source document.</summary>
public sealed class AnnotationDocument
{
    public int Version { get; set; } = 3;
    public string SourcePath { get; set; } = "";

    /// <summary>Live page sequence (added blank / deleted original pages).
    /// Null/empty when the sequence is the untouched original — the common
    /// case, and how v0.1/v0.2 files look.</summary>
    public List<PageEntry>? Pages { get; set; }

    public List<Stroke> Strokes { get; set; } = new();

    /// <summary>UTC ticks when this autosave snapshot was written.
    /// Lets load pick the newest copy across primary/fallback/journal
    /// locations (an empty newest save must beat older ink, so deleted
    /// strokes never resurrect). Zero in pre-resilience files.</summary>
    public long SavedUtcTicks { get; set; }
}
