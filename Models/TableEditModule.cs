namespace AhsAnnotate.Models;

/// <summary>Selected-table row/column +/- logic, isolated from
/// pen writing and Pointer line-slide. Plus/minus changes the
/// count by one and redistributes that axis evenly across the
/// same outer box, so every cell is equal size (never a squeezed
/// last cell). The teacher can slide lines afterwards with
/// Pointer to customise. Outer box and all ink untouched.
/// Limits 1..50.</summary>
public static class TableEditModule
{
    public const int Min = 1;
    public const int Max = 50;

    public static bool CanResize(Stroke table, bool rows, int delta)
    {
        if (table.Kind != ShapeKind.Table || delta == 0) return false;
        int count = Math.Clamp(rows ? table.TableRows : table.TableCols,
                               Min, Max);
        return delta > 0 ? count < Max : count > Min;
    }

    /// <returns>True when the table actually changed.</returns>
    public static bool ResizeAxis(Stroke table, bool rows, int delta)
    {
        if (!CanResize(table, rows, delta)) return false;
        ShapeGeometry.EnsureTableLinePositions(table);
        int count = Math.Clamp(
            rows ? table.TableRows : table.TableCols, Min, Max)
            + Math.Sign(delta);
        var fractions = EqualFractions(count);
        if (rows)
        {
            table.TableRowPositions = fractions;
            table.TableRows = count;
        }
        else
        {
            table.TableColPositions = fractions;
            table.TableCols = count;
        }
        return true;
    }

    /// <summary>Equal cell fractions for a count: 0, 1/n, ... 1.</summary>
    public static List<double> EqualFractions(int count)
    {
        count = Math.Clamp(count, Min, Max);
        var fractions = new List<double>(count + 1);
        for (int i = 0; i <= count; i++)
            fractions.Add((double)i / count);
        return fractions;
    }
}
