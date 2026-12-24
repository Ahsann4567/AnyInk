namespace AhsAnnotate.Models;

/// <summary>
/// Toolbar collapse control only: JUST the icon itself, small
/// and casual, no big background shape and no bubble-on-shape
/// double design (board rule 2026-12-24). No six dots either:
/// dots meant nothing to the teacher. The transparent hit area
/// stays finger-usable while the visible glyph is only the
/// Screen bubble icon itself. Main toolbar grip and Screen toolbar grip
/// share these exact values; collapse/expand behaviour stays in
/// the window/overlay code that owns each toolbar.
/// </summary>
public static class BubbleControlModule
{
    /// <summary>Collapse control size in the toolbar (DIP).</summary>
    public const double ControlSize = 36;
    /// <summary>No backing plate / ring / sphere behind the icon.</summary>
    public static bool HasBackingPlate => false;
    /// <summary>Collapsed side bubble size (DIP).</summary>
    public const double SideBubbleSize = 56;
    /// <summary>Screen-annotate bubble window size (DIP).</summary>
    public const double ScreenBubbleSize = 68;

    /// <summary>The six-dot grip is gone for good.</summary>
    public static bool ShowsSixDots => false;

    /// <summary>Exact existing Screen bubble icon (teacher
    /// 2026-12-24 screenshot): the glossy blue/purple sphere from
    /// MakeGlossyToolIcon("Bubble"), reused verbatim, no new icon,
    /// no dots, no chevron, no extra plate behind it.</summary>
    public static string Glyph => "screen-bubble-icon";
    public static string IconFactory => "MakeGlossyToolIcon:Bubble";

    /// <summary>Tap (not drag) on the bubble collapses; a drag on
    /// the Screen grip moves that toolbar instead. Same tap rule
    /// as every chrome tap.</summary>
    public static bool TapCollapses(double dx, double dy) =>
        ChromeLogic.IsTap(dx, dy);
}
