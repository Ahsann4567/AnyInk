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
        tier <= 0 || interacting ? PageScaling.Linear : PageScaling.HighQuality;

    /// <summary>Drop shadows are a per-frame blur raster; on Tier 0
    /// software rendering the toolbar shadow is dropped entirely.</summary>
    public static bool ToolbarShadowEnabled(int tier) => tier >= 1;

    /// <summary>
    /// BitmapCache RenderAtScale for the toolbar under the responsive
    /// UiScale LayoutTransform: never below 1 (cache at design size,
    /// transform downscales it — stays crisp), follow UiScale above 1
    /// so a big window does not upscale a small cache, capped at 2
    /// to bound cache memory.
    /// </summary>
    public static double CacheRenderAtScale(double uiScale) =>
        double.IsFinite(uiScale) && uiScale > 0
            ? Math.Clamp(uiScale, 1.0, 2.0)
            : 1.0;
}
