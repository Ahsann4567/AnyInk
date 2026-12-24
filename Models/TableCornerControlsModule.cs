namespace AhsAnnotate.Models;

/// <summary>
/// Selected-table corner +/- placement only. Compact + and -
/// signs, no count: the column pair hugs the table's top-left
/// corner from above (aligned with the left edge), the row pair
/// hugs the same corner from the left side (aligned with the top
/// edge), forming one balanced corner cluster. When the table
/// touches the stage edge the pair clamps inside the stage.
/// Pure geometry: no WPF, no table mutation (TableEditModule).
/// </summary>
public static class TableCornerControlsModule
{
    /// <summary>One +/- button, DIP at UI scale 1. Smaller than
    /// before (46) but still a clear finger target on a board.</summary>
    public const double ButtonSize = 32;
    /// <summary>Icon-only: no black shade plate behind signs.</summary>
    public const double BarPadding = 0;
    public static bool HasBackingPlate => false;
    /// <summary>Same filled glossy 3D + shadow icon family as the
    /// selection bar (teacher 2026-12-24): green filled plus,
    /// red filled minus, clear sign, no plate, no number.</summary>
    public static string IconKeyFor(int delta) =>
        delta >= 0 ? "Plus" : "Minus";
    public static string IconFactory => "MakeGlossyToolIcon:Plus/Minus";
    /// <summary>Horizontal column bar: two buttons + padding.</summary>
    public const double ColumnBarWidth = ButtonSize * 2 + BarPadding * 2;
    public const double ColumnBarHeight = ButtonSize + BarPadding * 2;
    /// <summary>Vertical row bar: two buttons + padding.</summary>
    public const double RowBarWidth = ButtonSize + BarPadding * 2;
    public const double RowBarHeight = ButtonSize * 2 + BarPadding * 2;
    public const double Gap = 4;

    public readonly record struct Placement(
        double ColumnX, double ColumnY, double RowX, double RowY);

    public static Placement Place(
        double tableLeft, double tableTop, double tableRight,
        double tableBottom, double stageW, double stageH,
        double scale = 1)
    {
        if (scale <= 0) scale = 1;
        double colW = ColumnBarWidth * scale;
        double colH = ColumnBarHeight * scale;
        double rowW = RowBarWidth * scale;
        double rowH = RowBarHeight * scale;
        double gap = Gap * scale;

        // Column pair: above the top edge, left-aligned with the
        // table's top-left corner. No room above -> just inside
        // the top edge so it never leaves the stage.
        double colX = Clamp(tableLeft, 4, stageW - colW - 4);
        double colY = tableTop - colH - gap;
        if (colY < 4) colY = Math.Min(tableTop + gap,
                                      Math.Max(4, stageH - colH - 4));

        // Row pair: left of the left edge, top-aligned with the
        // same corner. No room left -> just inside the left edge.
        double rowY = Clamp(tableTop, 4, stageH - rowH - 4);
        double rowX = tableLeft - rowW - gap;
        if (rowX < 4) rowX = Math.Min(tableLeft + gap,
                                      Math.Max(4, stageW - rowW - 4));

        return new Placement(
            Clamp(colX, 4, stageW - colW - 4),
            Clamp(colY, 4, stageH - colH - 4),
            Clamp(rowX, 4, stageW - rowW - 4),
            Clamp(rowY, 4, stageH - rowH - 4));
    }

    private static double Clamp(double v, double lo, double hi) =>
        hi < lo ? lo : Math.Clamp(v, lo, hi);
}
