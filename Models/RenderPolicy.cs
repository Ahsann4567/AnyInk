namespace AhsAnnotate.Models;

/// <summary>Page bitmap scaling quality chosen by <see cref="RenderPolicy"/>.</summary>
public enum PageScaling
{
    /// <summary>Bilinear: cheap per frame, page bitmap is high-DPI so
    /// it still looks clean while moving.</summary>
    Linear,

    /// <summary>Fant (WPF HighQuality): best settled quality, but
    /// expensive to re-run on a huge page bitmap every frame.</summary>
    HighQuality,
}

/// <summary>
/// Pure GPU-rendering policy (v0.6.9): maps WPF's render tier
/// (RenderCapability.Tier high word: 0 = software, 1 = partial GPU,
/// 2 = full GPU) to user-visible label + rendering choices. No WPF
/// types here so the logic tests can cover it headlessly; the thin
/// WPF adapter is Services/GraphicsInfo.
/// </summary>
public static class RenderPolicy
{
    /// <summary>Idle time after the last pan/zoom/write/erase before
    /// the page bitmap goes back to HighQuality scaling.</summary>
    public const int SettleDelayMs = 250;

    /// <summary>RenderCapability.Tier packs the tier in the high word
    /// (low word is reserved); extract and clamp to a sane range.</summary>
    public static int TierFromRaw(int rawTier) =>
        Math.Max(0, rawTier >> 16);

    /// <summary>About-dialog line so the teacher can verify the GPU
    /// (e.g. the GTX card) is actually being used.</summary>
    public static string Label(int tier) => tier switch
    {
        >= 2 => $"Graphics: GPU accelerated (Tier {tier})",
        1 => "Graphics: Partial GPU acceleration (Tier 1)",
        _ => "Graphics: Software rendering (Tier 0)",
    };

    /// <summary>
    /// Page bitmap scaling: Linear while interacting (pan/zoom/write/
    /// erase re-scale the huge page bitmap every frame; Fant there is
    /// pure raster cost), HighQuality once settled. Tier 0 (weak PC,
    /// software rendering) stays Linear always — no feature loss, the
    /// page bitmap is rendered well above display resolution.
    /// </summary>
    public static PageScaling ScalingFor(int tier, bool interacting) =>
        ScalingFor(tier, interacting, alwaysLinear: false);

    /// <summary>ScalingFor with the hardware profile: a weak PC
    /// (e.g. Tier 2 UHD + 4 GB RAM) stays Linear even when settled,
    /// exactly like Tier 0 — Fant re-scaling a multi-megapixel page
    /// bitmap is memory-bandwidth the weak iGPU does not have.</summary>
    public static PageScaling ScalingFor(int tier, bool interacting,
                                         bool alwaysLinear) =>
        // Tier 0 stays Linear always; every tier stays Linear
        // while interacting (pan/zoom/write/erase re-scale the
        // huge page bitmap every frame). HighQuality only once
        // settled on a capable tier. Trial9 note: the settle
        // swap (Linear -> HighQuality 250 ms after lift) once
        // caused a visible shudder at pen lift; if that blink
        // returns on a board, the fix belongs in the settle
        // timing/caller, not in forcing Fant during interaction.
        alwaysLinear || tier <= 0 || interacting
            ? PageScaling.Linear
            : PageScaling.HighQuality;

    /// <summary>Drop shadows are a per-frame blur raster; on Tier 0
    /// software rendering the toolbar shadow is dropped entirely.</summary>
    public static bool ToolbarShadowEnabled(int tier) => false;

    /// <summary>Shadow rule with the hardware profile: weak PCs
    /// drop every panel/toolbar shadow blur, whatever the tier.</summary>
    public static bool ToolbarShadowEnabled(int tier, bool weakPc) =>
        false; // one-path: shadow blur off on every PC

    /// <summary>
    /// BitmapCache RenderAtScale for the toolbar under the responsive
    /// UiScale LayoutTransform: never below 1 (cache at design size,
    /// transform downscales it — stays crisp), follow UiScale above 1
    /// so a big window does not upscale a small cache, capped at 2
    /// to bound cache memory.
    /// </summary>
    public static double CacheRenderAtScale(double uiScale) =>
        CacheRenderAtScale(uiScale, cap: 2.0);

    /// <summary>CacheRenderAtScale with a profile cap (weak PC
    /// caps at 1: the cache bitmap is a quarter of the pixels it
    /// would be at RenderAtScale 2, at a small crispness cost
    /// under a large UiScale).</summary>
    /// <summary>
    /// Whole-toolbar BitmapCache: strong PCs keep it (glass +
    /// shadow raster once, composite over the moving page). Weak
    /// PCs drop it: the shadow is already off there, and every
    /// subtree change — dock label on press, selected rise, tool
    /// state — invalidated the cache and re-rastered the ENTIRE
    /// toolbar (gradients, ~25 buttons, text) before the tap's
    /// feedback could show, which read as click lag / a dead
    /// first tap. Without the cache WPF re-renders only the
    /// changed button/label region.
    /// </summary>
    public static bool ToolbarBitmapCacheEnabled(bool weakPc) =>
        false; // one-path: no whole-toolbar cache re-raster

    public static double CacheRenderAtScale(double uiScale, double cap)
    {
        double hi = double.IsFinite(cap) && cap >= 1.0 ? cap : 2.0;
        return double.IsFinite(uiScale) && uiScale > 0
            ? Math.Clamp(uiScale, 1.0, hi)
            : 1.0;
    }
}
