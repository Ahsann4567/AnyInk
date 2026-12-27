using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

// Table creation, area-first, NO popup (2026-12-24): drag the
// exact area, release, table lands immediately there with
// last-used rows/columns (default 3x3), selected so corner
// +/- adjusts with equal alignment. No pending state, no
// Rows/Columns panel eating screen space.
public sealed partial class PageCanvas
{
    private bool CreateTableImmediately(Stroke stroke)
    {
        var area = TableCreateModule.ApplyCounts(
            stroke, TableRows, TableCols);
        if (!TableCreateModule.IsUsable(area))
        {
            DiagSvc.Artefact(
                ToolArtefact.TableCreateCancelled,
                $"too-small w={area.Width:0.#} h={area.Height:0.#}");
            DrawLiveLayer();
            return false;
        }
        TableRows = stroke.TableRows;
        TableCols = stroke.TableCols; // last-used defaults
        DrawLiveLayer(); // preview off, committed table replaces it
        DiagSvc.Artefact(
            ToolArtefact.TableAreaChosen,
            $"x={area.X:0.#} y={area.Y:0.#} w={area.Width:0.#} " +
            $"h={area.Height:0.#} rows={stroke.TableRows} " +
            $"cols={stroke.TableCols} immediate=true popup=false");
        DiagSvc.Artefact(
            ToolArtefact.TableCreateConfirmed,
            $"x={area.X:0.#} y={area.Y:0.#} w={area.Width:0.#} " +
            $"h={area.Height:0.#} rows={stroke.TableRows} " +
            $"cols={stroke.TableCols} immediate=true");
        StrokeCompleted?.Invoke(stroke);
        SetSelection(new[] { stroke });
        InvalidateVisual();
        return true;
    }
}
