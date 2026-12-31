namespace AhsAnnotate.Models;

/// <summary>
/// Gemini minimal professional UI contract (trial, 2026-12-24).
/// Pure data/rules so LogicTests can prove the theme tokens and
/// the no-feature-dropped checklist without WPF. The XAML/code
/// chrome mirrors these exact values; writing/erasing paths do
/// not read this module at all (zero hot-path cost).
/// </summary>
public static class GeminiUiModule
{
    // Exact theme tokens (light default).
    public const string Canvas = "#E8EAED";       // matte grey stage
    public const string Surface = "#FFFFFF";      // white cards/dock
    public const string SurfaceMuted = "#F4F6F9"; // quiet inset
    public const string Hairline = "#CFD4DC";     // 1px borders
    public const string Accent = "#1A56DB";       // single accent
    public const string ActivePill = "#E8F0FE";   // selected pill
    public const string Text = "#111318";
    public const string TextMuted = "#4F5663";
    public const string Hover = "#DCE8FA";
    public const string IconSurface = "#E9EEF6";
    public const string IconBorder = "#8FA0B8";
    public const double TopBarHeight = 44;
    public const double StartActionBarHeight = 64;

    public const bool LightDefault = true;
    public const bool FlatIcons = true;
    public const bool GlossChrome = false;
    public const bool RainbowChrome = false;

    /// <summary>Tier0/weak-PC rule: chrome never pays for shadow,
    /// blur or animation. (Dock label fade / selected rise are
    /// already gated by GraphicsInfo tier + AnimationsEnabled;
    /// this trial removes the remaining chrome effects outright.)</summary>
    public static bool ChromeEffectsEnabled(int tier, bool weak) => false;
    public static bool ChromeAnimationEnabled(int tier, bool weak,
                                              bool animationsOn) =>
        false; // one-path: chrome animation off everywhere

    /// <summary>Fullscreen lives ONLY in the bottom dock (and its
    /// exit state there); never duplicated in the top bar.</summary>
    public const bool FullscreenOnlyInDock = true;
    public const bool TopBarFullscreenDuplicate = false;

    /// <summary>Geometry box sits at the bottom of the Shapes
    /// panel (old placement restored 2026-12-31); it never
    /// opens as a separate popover elsewhere.</summary>
    public const bool GeometrySeparateFromShapes = false;

    /// <summary>Every feature that must survive the Gemini reskin.
    /// LogicTests asserts this list is complete; the board report
    /// repeats it. Adding a feature means adding it here too.</summary>
    public static readonly string[] FeatureChecklist =
    {
        "Start recent grid", "Blank page", "Open files", "Screen annotate",
        "Slim top bar", "Thumbnail rail", "Thumbnail multi-select",
        "Page number", "Zoom percent", "Manual zoom +/-",
        "Fit Width", "Fit Page", "Free Zoom",
        "Fullscreen bottom dock only", "Exit fullscreen in dock",
        "Fullscreen slide swipe", "Tabs", "Tab switch in fullscreen",
        "Geometry under Shapes", "Compass", "Divider", "Divider lock",
        "Set square 45", "Set square 60", "Drafter", "Roller ruler",
        "Protractor", "Shapes separate", "Intelligent shapes",
        "Shape stroke colour", "Shape fill colour", "Table +/-",
        "X-Y axes", "Math grid page", "Text tool",
        "Pointer swipe/pan/pinch", "Pen fountain/brush/pencil/marker",
        "Stamp", "Highlighter", "Laser pointer",
        "Eraser partial/stroke/clear/clear-whole", "Palm erase",
        "Lasso select", "Rectangle select", "Selection copy/paste",
        "Selection flip", "Selection delete",
        "Hide bubble collapse", "Flip toolbar |< >| ends",
        "Colour dots", "Thickness presets 1/2/3", "Colour wheel/hex/recent",
        "Eyedropper", "Undo", "Redo", "Add page", "Delete page",
        "Library", "Export PDF", "Export PNG", "Save .ink project",
        "Settings", "Theme Light/Dark/System", "Clock", "About", "Update check",
    };

    public static bool ChecklistHas(string feature) =>
        FeatureChecklist.Contains(feature);
}
