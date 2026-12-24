namespace AhsAnnotate.Models;

/// <summary>Pen / highlighter / brush module: owns its session and
/// its rules only. Pen NEVER grabs a table line or a shape edit —
/// pen always writes (board rule). Highlighter/laser share the
/// tray but keep separate subtype state in the toolbar module.</summary>
public sealed class PenToolModule
{
    public ToolSession Session { get; } = new();
    public PenType PenType { get; set; } = PenType.Fountain;
    public bool IsHighlighter { get; set; }
    /// <summary>Pen and highlighter keep separate thickness
    /// gestures: live preview every move, one undo on release.</summary>
    public ThicknessPreviewGesture PenThicknessGesture { get; } = new();
    public ThicknessPreviewGesture HighlighterThicknessGesture { get; } = new();
    public ThicknessPreviewGesture ColourGesture { get; } = new();

    public static bool IsInkTool(ToolKind t) =>
        t is ToolKind.Pen or ToolKind.Highlighter;

    /// <summary>Pen over a table line writes ink; only Pointer
    /// slides the line (ShapeToolModule owns that rule).</summary>
    public static bool GrabsTableLine(ToolKind t) => false;

    public static bool GrabsShapeEdit(ToolKind t) => false;

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Move(InputFlavour f, int id) => Session.Move(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
