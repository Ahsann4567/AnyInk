namespace AhsAnnotate.Models;

/// <summary>
/// Exact picker-icon rule (teacher 2026-12-24 07:01): whatever
/// icon exists inside the options, the toolbar shows THAT icon
/// verbatim — same asset/factory key, never a similar-meaning
/// redraw. Keys below are the picker keys themselves:
/// PenVisual:* = MakePenVisual tray pens, StampIcon = tray stamp,
/// HighlighterVisual = tray highlighter, Icon* = App.xaml picker
/// geometries (eraser/select/shape/geometry/laser).
///
/// Head-crop rule (teacher 2026-12-24 07:07): the pen tray
/// visual is a tall standing pen; the toolbar must NOT squeeze
/// the whole pen in tiny. Show only the head/point part, zoomed
/// to fill the icon — pencil cone+tip+band, fountain nib+band,
/// brush bristle+ferrule, marker/highlighter chisel+band — the
/// exact picker visual cropped, never a similar redraw.
/// Crops are in the tray canvas' 46x80 coordinate space.
/// </summary>
public static class ToolbarIconModule
{
    public readonly record struct IconCrop(
        double X, double Y, double Width, double Height);

    public static IconCrop PenHeadCrop(PenType type) => type switch
    {
        // Wood cone (y2-22) + accent band (22-28), a sliver of body.
        PenType.Pencil => new(12.5, 0.5, 21, 29.5),
        // Bristle (2-26) + silver ferrule (26-39).
        PenType.Brush => new(13, 0.5, 20, 39.5),
        // Chisel tip (4-18) + neck + accent band (30-40).
        PenType.Marker => new(10.5, 2, 25, 39),
        // Fountain nib (2-37) + accent band (37-43).
        _ => new(11.5, 0.5, 23, 43.5),
    };

    /// Highlighter head: chisel tip (5-20) + band (34-46).
    public static IconCrop HighlighterHeadCrop => new(8.5, 3, 29, 44);

    public static string PenIcon(PenType type) => type switch
    {
        PenType.Pencil => "PenVisual:Pencil",
        PenType.Brush => "PenVisual:Brush",
        PenType.Marker => "PenVisual:Marker",
        _ => "PenVisual:Fountain",
    };

    public static string PenSlotIcon(ToolKind tool, PenType type) =>
        tool == ToolKind.Stamp ? "StampIcon" : PenIcon(type);

    public static string EraserIcon(EraserMode mode) => mode switch
    {
        EraserMode.Stroke => "IconEraserStroke",
        EraserMode.ClearAll => "IconEraserClear",
        _ => "IconEraserPartial",
    };

    public const string EraserClearWholeIcon = "IconEraserClearWhole";

    public static string HighlighterSlotIcon(ToolKind tool) =>
        tool == ToolKind.Laser ? "IconLaser" : "HighlighterVisual";

    public static string SelectIcon(bool lasso) =>
        lasso ? "IconLasso" : "IconSelect";

    public static string ShapeIcon(ShapeKind kind, bool intelligent,
                                   GeoToolKind geo = GeoToolKind.None)
    {
        if (geo != GeoToolKind.None)
            return geo switch
            {
                GeoToolKind.Compass => "IconCompass",
                GeoToolKind.Divider => "IconDivider",
                GeoToolKind.SetSquare45 => "IconSetSquare45",
                GeoToolKind.SetSquare60 => "IconSetSquare60",
                GeoToolKind.Drafter => "IconDrafter",
                _ => "IconShapes",
            };
        if (intelligent) return "IconIntelligent";
        return kind switch
        {
            ShapeKind.Line => "IconShapeLine",
            ShapeKind.Arrow => "IconShapeArrow",
            ShapeKind.Rectangle => "IconShapeRect",
            ShapeKind.Ellipse => "IconShapeEllipse",
            ShapeKind.Circle => "IconShapeCircle",
            ShapeKind.Triangle => "IconShapeTriangle",
            ShapeKind.RightTriangle => "IconShapeRightTriangle",
            ShapeKind.Axes => "IconShapeAxes",
            ShapeKind.Square => "IconShapeSquare",
            ShapeKind.Trapezoid => "IconShapeTrapezoid",
            ShapeKind.Polyline => "IconShapePolyline",
            ShapeKind.DottedLine => "IconShapeDotted",
            ShapeKind.Curve => "IconShapeCurve",
            ShapeKind.Table => "IconShapeTable",
            ShapeKind.Polygon => "IconShapePolygon",
            ShapeKind.DottedRubberBand => "IconShapeDotted",
            ShapeKind.FillRegion => "IconFillBucket",
            ShapeKind.Benzene => "IconShapeBenzene",
            _ => "IconShapes",
        };
    }

    /// <summary>Replace the child at an index in a visual-children
    /// collection. NEVER assign children[index] = item directly:
    /// WPF's VisualCollection/UIElementCollection indexer setter
    /// throws ArgumentException ("Specified index is already in
    /// use. Disconnect the Visual child at the specified index
    /// first.") when the slot is occupied — that crashed startup
    /// 2026-12-24 in ReplacePickerIcon -> InstallGlossyToolIcons
    /// -> BuildToolbar. Disconnect (RemoveAt) first, then Insert
    /// at the same index so siblings keep their order. Replacing
    /// with the instance already there is a no-op. Works on the
    /// non-generic IList both UIElementCollection and List&lt;T&gt;
    /// implement, so LogicTests simulate the exact sequence.</summary>
    public static void ReplaceChild(System.Collections.IList children,
                                    int index, object item)
    {
        if (index < children.Count)
        {
            if (ReferenceEquals(children[index], item)) return;
            children.RemoveAt(index);
        }
        children.Insert(index, item);
    }

    public static bool AllDistinct(IEnumerable<string> keys)
    {
        var list = keys.ToList();
        return list.Distinct().Count() == list.Count;
    }
}
