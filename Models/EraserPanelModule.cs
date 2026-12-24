namespace AhsAnnotate.Models;

/// <summary>
/// Eraser options panel contents only (board rule 2026-12-24):
/// exactly four modes — Partial, Whole stroke, Clear all (this
/// page), Clear whole annotation (every page). The thumb-eraser
/// toggle does NOT belong here; it lives only in Settings, so
/// the panel stays exactly the four erase modes.
/// </summary>
public static class EraserPanelModule
{
    public static IReadOnlyList<string> Modes { get; } = new[]
    {
        "Partial", "Whole stroke", "Clear all",
        "Clear whole annotation"
    };

    public static bool ThumbToggleInPanel => false;
    public static bool ThumbToggleInSettingsOnly => true;
}
