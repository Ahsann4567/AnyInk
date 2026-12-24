namespace AhsAnnotate.Models;

/// <summary>Table creation, area-first, NO popup (user
/// 2026-12-24): drag exact area, release, table lands
/// immediately with last-used rows/columns; selected corner
/// +/- adjusts. Pure logic only.</summary>
public static class TableCreateModule
{
    public const int MinCount = 1;
    public const int MaxCount = 50;
    /// <summary>Smallest usable drag, page points, each side.
    /// A tap or a hairline drag is not an area: no overlay,
    /// nothing created (same spirit as shape big-enough).</summary>
    public const double MinAreaSidePt = 8;
    public static bool CreatesImmediatelyOnRelease => true;
    public static bool HasRowsColumnsPopup => false;

    public readonly record struct Area(
        double X, double Y, double Width, double Height);

    /// <summary>Drag in any direction -> normalised box with
    /// exact dragged position/size.</summary>
    public static Area Normalize(
        double x1, double y1, double x2, double y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2),
            Math.Abs(x2 - x1), Math.Abs(y2 - y1));

    public static Area FromStroke(Stroke table)
    {
        if (table.Points.Count == 0) return new Area(0, 0, 0, 0);
        double minX = table.Points.Min(p => p.X);
        double minY = table.Points.Min(p => p.Y);
        double maxX = table.Points.Max(p => p.X);
        double maxY = table.Points.Max(p => p.Y);
        return new Area(minX, minY, maxX - minX, maxY - minY);
    }

    public static bool IsUsable(Area area) =>
        area.Width >= MinAreaSidePt && area.Height >= MinAreaSidePt;

    public static int ClampCount(int count) =>
        Math.Clamp(count, MinCount, MaxCount);

    /// <summary>Apply last-used rows/columns to the pending
    /// stroke: corners normalised TL/TR/BR/BL at the exact
    /// dragged area, equal line spacing (stale custom line
    /// positions from a previous life never leak in).</summary>
    public static Area ApplyCounts(Stroke table, int rows, int cols)
    {
        var area = FromStroke(table);
        table.Kind = ShapeKind.Table;
        table.TableRows = ClampCount(rows);
        table.TableCols = ClampCount(cols);
        table.TableRowPositions = new List<double>();
        table.TableColPositions = new List<double>();
        table.Points = new List<InkPoint>
        {
            new(area.X, area.Y),
            new(area.X + area.Width, area.Y),
            new(area.X + area.Width, area.Y + area.Height),
            new(area.X, area.Y + area.Height),
        };
        return area;
    }

}
