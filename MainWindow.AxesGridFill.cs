using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>X-Y Axis shape, Math Grid page and shape fill UI —
/// isolated partial (safe coding): stroke colour and fill colour
/// are separate targets; colour picks route by the target toggle
/// only while the Shapes tool is active.</summary>
public partial class MainWindow
{
    private bool _shapeFillTarget;          // false=Stroke, true=Fill
    private bool _shapeStrokeOn = true;     // Stroke checkbox
    private string? _shapeFill;             // null = no fill
    private bool _mathGridAxes = true;      // smart default

    private void ShapeStrokeTarget_Click(object sender, RoutedEventArgs e) =>
        SetShapeFillTarget(false);

    private void ShapeFillTarget_Click(object sender, RoutedEventArgs e) =>
        SetShapeFillTarget(true);

    private void SetShapeFillTarget(bool fill)
    {
        _shapeFillTarget = fill;
        DiagSvc.Artefact(ToolArtefact.ShapeFillTargetChanged,
            fill ? "target=Fill" : "target=Stroke");
        SyncShapeFillUi();
    }

    /// <summary>Stroke checkbox: tick = stroke on + colour
    /// target Stroke; untick = stroke none (fill-only).
    /// Both off would make an invisible shape, so the last
    /// remaining part cannot be unticked.</summary>
    private void ShapeStrokeCheck_Click(object sender, RoutedEventArgs e)
    {
        bool on = ShapeStrokeCheck?.IsChecked == true;
        if (!on && _shapeFill == null &&
            !AxesGridFillModule.SelectedHasFill(
                Canvas?.SelectedStrokes ?? Array.Empty<Stroke>()))
        {
            SyncShapeFillUi(); // re-tick: shape must stay visible
            return;
        }
        _shapeStrokeOn = on;
        if (on) _shapeFillTarget = false;
        if (Canvas?.ApplyShapeStroke(on) is { } items)
        {
            PushUndo(new UndoEntry(new(), new(), items));
            ScheduleAutosave();
        }
        SyncShapeFillUi();
    }

    /// <summary>Fill checkbox: tick = fill on with the current
    /// colour + colour target Fill; untick = fill none.
    /// Replaces the old No fill button.</summary>
    private void ShapeFillCheck_Click(object sender, RoutedEventArgs e)
    {
        bool on = ShapeFillCheck?.IsChecked == true;
        if (!on && !_shapeStrokeOn &&
            !AxesGridFillModule.SelectedHasStroke(
                Canvas?.SelectedStrokes ?? Array.Empty<Stroke>()))
        {
            SyncShapeFillUi();
            return;
        }
        if (on)
        {
            _shapeFillTarget = true;
            TryApplyShapeFillColour(_color);
        }
        else
        {
            _shapeFill = null;
            if (Canvas?.ApplyShapeFill(null) is { } items)
            {
                PushUndo(new UndoEntry(new(), new(), items));
                ScheduleAutosave();
            }
        }
        SyncShapeFillUi();
    }

    private bool _benzeneCircle = true;
    private void BenzeneCircle_Click(object sender, RoutedEventArgs e)
    {
        _benzeneCircle = !_benzeneCircle;
        if (Canvas?.ApplyBenzeneCircle(_benzeneCircle) is { } items)
        {
            PushUndo(new UndoEntry(new(), new(), items));
            ScheduleAutosave();
        }
        SyncShapeFillUi();
    }
    /// <summary>Checkbox state follows the selected shape itself
    /// (bucket region included), so unticking Stroke on a
    /// bucket-filled shape is never blocked by stale defaults.</summary>
    private void SyncShapeStyleFromSelection()
    {
        var sel = Canvas?.SelectedStrokes
            .Where(s => s.IsShape).ToList();
        if (sel is not { Count: > 0 }) return;
        _shapeStrokeOn = sel.Any(s => !s.NoStroke);
        _shapeFill = sel.Select(s => s.FillColor)
            .FirstOrDefault(f => f != null);
        var benz = sel.FirstOrDefault(s => s.Kind == ShapeKind.Benzene);
        if (benz != null) _benzeneCircle = benz.BenzeneCircle;
        SyncShapeFillUi();
    }
    private void SyncShapeFillUi()
    {
        if (BenzeneCircleBtn != null)
            BenzeneCircleBtn.Content = _benzeneCircle
                ? "Benzene: circle" : "Benzene: double bonds";
        if (ShapeStrokeCheck != null)
            ShapeStrokeCheck.IsChecked = _shapeStrokeOn;
        if (ShapeFillCheck != null)
            ShapeFillCheck.IsChecked = _shapeFill != null;
        if (ShapeStrokeTargetBtn != null)
        {
            ShapeStrokeTargetBtn.Background = _shapeFillTarget
                ? ThemeBrush("SurfaceBrush")
                : ThemeBrush("ActivePillBrush");
            ShapeStrokeTargetBtn.Foreground = _shapeFillTarget
                ? ThemeBrush("TextBrush") : ThemeBrush("AccentBrush");
            ShapeStrokeTargetBtn.Opacity = _shapeStrokeOn ? 1 : 0.55;
        }
        if (ShapeFillTargetBtn != null)
        {
            ShapeFillTargetBtn.Background = _shapeFillTarget
                ? ThemeBrush("ActivePillBrush")
                : ThemeBrush("SurfaceBrush");
            ShapeFillTargetBtn.Foreground = _shapeFillTarget
                ? ThemeBrush("AccentBrush") : ThemeBrush("TextBrush");
            ShapeFillTargetBtn.Opacity = _shapeFill != null ? 1 : 0.55;
        }
        if (ShapeFillSwatch != null)
            ShapeFillSwatch.Background = _shapeFill == null
                ? Brushes.Transparent : BrushOf(_shapeFill);
    }

    /// <summary>Colour pick routing: while Shapes is active and
    /// Fill is the target, front colours / wheel / hex set the
    /// fill (selected shapes + next shape), never the stroke.
    /// Returns true when the pick was consumed as fill.</summary>
    private bool TryApplyShapeFillColour(string hex)
    {
        if (!_shapeFillTarget || _tool != ToolKind.Shapes) return false;
        string? parsed = ColorMath.ParseHex(hex);
        if (parsed == null) return true;
        _shapeFill = parsed;
        if (Canvas?.ApplyShapeFill(parsed) is { } items)
        {
            PushUndo(new UndoEntry(new(), new(), items));
            ScheduleAutosave();
        }
        SyncShapeFillUi();
        ScheduleInkSave();
        return true;
    }

    // ----- Math Grid page -----

    private void ThumbMathGrid_Click(object sender, RoutedEventArgs e)
    {
        int selected = ThumbsList?.SelectedIndex ?? -1;
        if (selected >= 0 && selected != _page) GoToPage(selected);
        AddMathGridPageAfterCurrent();
    }

    private void MathGridAxesToggle_Click(object sender, RoutedEventArgs e)
    {
        _mathGridAxes = !_mathGridAxes;
        if (MathGridAxesBtn != null)
            MathGridAxesBtn.Content =
                _mathGridAxes ? "Axes: On" : "Axes: Off";
    }

    /// <summary>One click: full math grid page after the current
    /// one, same size, white (or sticky page colour), minor/major
    /// grid lines as background with optional centre X/Y axes.
    /// Shapes and ink draw over it; undoable.</summary>
    private void AddMathGridPageAfterCurrent()
    {
        if (_doc == null || CurrentEntry == null) return;
        var current = CurrentEntry;
        // In a blank board the grid page matches the board
        // colour (dark green default); on a slide it stays
        // white unless the teacher picked a sticky colour.
        string fill = ColorMath.ResolvePageFill(
            _stickyPageColor,
            current.IsBlank
                ? current.FillColor ?? PageSequence.DefaultBlankFillColor
                : "#FFFFFFFF");
        var grid = PageEntry.MathGridPage(
            current.WidthPt, current.HeightPt, fill, _mathGridAxes);
        int index = _page + 1;
        _pages.Insert(index, grid);
        PushUndo(new UndoEntry(new(), new(),
            Page: new PageOp(grid, index, true, new())));
        AfterSequenceChanged(index);
        ScheduleAutosave();
        DiagSvc.Artefact(ToolArtefact.MathGridPageAdded,
            $"axes={_mathGridAxes} size={current.WidthPt:0}x{current.HeightPt:0}");
    }
}
