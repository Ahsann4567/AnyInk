namespace AhsAnnotate.Models;

/// <summary>Screen-annotate module: overlay over other apps with
/// its own pen/highlighter/eraser/laser session. It never writes
/// page-canvas tool state; screenshot/+Slide hand off explicitly.</summary>
public sealed class ScreenAnnotateToolModule
{
    public ToolSession Session { get; } = new();
    public bool Active { get; private set; }
    public void Open() => Active = true;
    public void Close() { Active = false; Session.Cancel(); }

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Active ? Session.Press(f, id) : ToolPressOutcome.NotMine;
    public bool Move(InputFlavour f, int id) =>
        Active && Session.Move(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
