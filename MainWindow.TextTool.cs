using System.Windows;
using AhsAnnotate.Controls;
using AhsAnnotate.Models;

namespace AhsAnnotate;

/// <summary>
/// Text tool (Gemini trial): tap page = add text annotation,
/// tap existing text = edit/delete. Annotations are normal
/// strokes (ShapeKind.Text, 4-corner box), so move/scale/rotate,
/// copy/flip, delete, undo, autosave, .ink and export all reuse
/// the proven pipeline. Separate partial: writing/erasing paths
/// are untouched by this tool.
/// </summary>
public partial class MainWindow
{
    private bool _textEditorOpen;

    private void OnTextTapRequested(Point pagePos, Stroke? existing)
    {
        if (_textEditorOpen || _doc == null || Canvas == null) return;
        Services.DiagnosticsLog.Artefact(ToolArtefact.TextToolUsed,
            existing != null ? "edit" : "new");
        _textEditorOpen = true;
        try
        {
            if (existing != null) EditTextAnnotation(existing);
            else CreateTextAnnotation(pagePos);
        }
        finally { _textEditorOpen = false; }
    }

    private void CreateTextAnnotation(Point pagePos)
    {
        var (result, text, size) = InAppDialog.ShowTextEditor(
            this, "", _textSize, existing: false);
        if (result != InAppDialog.TextEditResult.Save) return;
        _textSize = TextAnnotationModule.ClampSize(size);
        ScheduleInkSave();
        var entry = CurrentEntry;
        var stroke = TextAnnotationModule.Create(
            text, pagePos.X, pagePos.Y, size, _color, _page,
            entry?.WidthPt ?? 0, entry?.HeightPt ?? 0);
        if (stroke == null) return; // empty text: no annotation
        stroke.PageId = entry?.Id ?? "";
        _strokes.Add(stroke);
        PushUndo(new UndoEntry(new() { stroke }, new()));
        RefreshCanvasStrokes();
        Canvas?.SetSelection(new[] { stroke });
        ScheduleAutosave();
        Services.DiagnosticsLog.Artefact(
            ToolArtefact.TextAnnotationCreated,
            $"chars={stroke.Text?.Length ?? 0} size={stroke.TextSize:0}");
    }

    private void EditTextAnnotation(Stroke existing)
    {
        var (result, text, size) = InAppDialog.ShowTextEditor(
            this, existing.Text ?? "", existing.TextSize,
            existing: true);
        if (result == InAppDialog.TextEditResult.Cancel) return;
        if (result == InAppDialog.TextEditResult.Delete ||
            TextAnnotationModule.Normalize(text).Length == 0)
        {
            _strokes.Remove(existing);
            PushUndo(new UndoEntry(new(), new() { existing }));
            RefreshCanvasStrokes();
            ScheduleAutosave();
            Services.DiagnosticsLog.Artefact(
                ToolArtefact.TextAnnotationDeleted, "editor");
            return;
        }
        var beforePoints = ShapeGeometry.SnapshotPoints(existing);
        string? beforeText = existing.Text;
        double beforeSize = existing.TextSize;
        if (!TextAnnotationModule.ApplyEdit(existing, text, size))
            return;
        _textSize = TextAnnotationModule.ClampSize(size);
        ScheduleInkSave();
        if (beforeText == existing.Text &&
            Math.Abs(beforeSize - existing.TextSize) < 0.01)
        {
            existing.Points = beforePoints; // no-op edit
            return;
        }
        PushUndo(new UndoEntry(new(), new(),
            new List<TransformItem>
            {
                new(existing, beforePoints, existing.Width,
                    ShapeGeometry.SnapshotPoints(existing),
                    existing.Width,
                    TextBefore: beforeText, TextAfter: existing.Text,
                    TextSizeBefore: beforeSize,
                    TextSizeAfter: existing.TextSize)
            }));
        RefreshCanvasStrokes();
        Canvas?.SetSelection(new[] { existing });
        ScheduleAutosave();
        Services.DiagnosticsLog.Artefact(
            ToolArtefact.TextAnnotationEdited,
            $"chars={existing.Text?.Length ?? 0} size={existing.TextSize:0}");
    }
}
