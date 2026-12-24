namespace AhsAnnotate.Models;

/// <summary>Eraser module: partial / whole-stroke / clear-all,
/// palm rub and thumb gates. Owns only eraser state; palm/thumb
/// are eraser inputs, never pen or pointer state.</summary>
public sealed class EraserToolModule
{
    public ToolSession Session { get; } = new();
    public EraserMode Mode { get; set; } = EraserMode.Partial;
    public bool PalmEnabled { get; set; } = true;
    public bool ThumbEnabled { get; set; } // default off (settings)

    /// <summary>Two fingers far apart must not make one huge
    /// eraser cutting the middle: per-finger radius, capped.</summary>
    public const double PalmPerFingerRadiusDip = 52;
    public const double PalmMaxRadiusDip = 96;

    public static double PalmRadius(double fingerSpreadDip) =>
        Math.Min(PalmMaxRadiusDip,
                 Math.Max(PalmPerFingerRadiusDip, fingerSpreadDip / 2));

    /// <summary>Clear-whole-annotation is a separate confirmed
    /// action (two Yes/No/Cancel), never a press side effect.</summary>
    public static bool ClearWholeNeedsDoubleConfirm => true;

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Move(InputFlavour f, int id) => Session.Move(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
