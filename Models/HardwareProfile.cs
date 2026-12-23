namespace AhsAnnotate.Models;

/// <summary>
/// Hardware profile (weak-PC round): WPF render Tier alone
/// misclassifies a weak smartboard PC as strong. An i5-10210U with
/// 4 GB RAM and Intel UHD graphics reports Tier 2 (full GPU), so it
/// used to get 3x supersampled ink bitmaps, Fant page scaling,
/// blur shadows and a 16 Mpx page-render budget exactly like a
/// 16 GB i7 — and lagged, while the i7 was smooth. Tier says the
/// GPU path exists; it says nothing about memory bandwidth, RAM
/// headroom or CPU speed.
///
/// This pure policy combines tier + total RAM + logical cores into
/// one profile. The weak profile removes only polish/memory costs:
/// committed ink stays the same fill-only vector geometry the live
/// pen already draws (no bitmap upgrade, no Fant downscale of ink
/// or page, no shadow blur, no dock animation re-rastering the
/// toolbar cache), page/thumbnail renders get smaller budgets,
/// deferred work runs later in smaller slices, and autosave clones
/// less often. No feature is removed and live pen quality is
/// untouched. The strong profile reproduces every previous
/// constant exactly, so a strong PC behaves as before.
///
/// Detection (conservative, fail-open): weak when Tier 0 (software
/// rendering), or known RAM &lt;= 6 GiB, or Tier &lt;= 1 with known
/// RAM &lt;= 8 GiB, or &lt;= 2 logical cores. Unknown RAM/cores
/// never make a machine weak by themselves: a detection failure
/// keeps today's behaviour instead of degrading a strong PC.
/// The thin OS adapter is Services/GraphicsInfo.
/// </summary>
public sealed record HardwareProfile
{
    public const long GiB = 1024L * 1024 * 1024;

    /// <summary>Known RAM at or below this is weak on any tier.
    /// A 4 GB board reports ~3.7-4.0 GiB (UHD shares some), an
    /// 8 GB machine ~7.7 GiB, so 6 GiB separates them cleanly.</summary>
    public const long WeakRamMaxBytes = 6 * GiB;

    /// <summary>Partial/no GPU (Tier &lt;= 1) plus RAM at or below
    /// this is also weak; 8 GB with a full Tier 2 GPU stays strong.</summary>
    public const long WeakRamPartialGpuMaxBytes = 8 * GiB;

    /// <summary>At most this many logical cores is weak regardless
    /// of RAM/tier (old dual-core boards). The i5-10210U reports 8
    /// logical cores, so it is caught by RAM, not by this rule.</summary>
    public const int WeakLogicalCoresMax = 2;

    public required bool IsWeak { get; init; }
    /// <summary>Mid profile: 8 GB Tier-2 or any x86 process.
    /// Not weak (shadows/animation stay), but raster/memory
    /// budgets are capped so it cannot behave like 16 GB x64.</summary>
    public bool IsMid { get; init; }
    public bool IsX86 { get; init; }
    public required int Tier { get; init; }
    public required long RamBytes { get; init; }
    public required int LogicalCores { get; init; }

    // ----- Ink / page rasterisation -----
    /// <summary>Cap on the tier's supersample factor. Weak = 1:
    /// committed ink is vector-only, identical geometry to the
    /// live stroke, zero ink bitmaps to rasterise, upload, Fant-
    /// downscale per pan frame, or hold in RAM.</summary>
    public required double InkSupersampleFactorCap { get; init; }

    /// <summary>Total committed-ink bitmap budget per canvas.</summary>
    public required long InkBitmapBudgetPixels { get; init; }

    /// <summary>Weak: page bitmap scaling stays Linear even when
    /// settled (no Fant re-scale of a multi-megapixel bitmap).</summary>
    public required bool PageScalingAlwaysLinear { get; init; }

    /// <summary>Drop-shadow blur on toolbar/popovers/panels.
    /// Weak: off everywhere (blur is a per-invalidation raster).</summary>
    public required bool ShadowsEnabled { get; init; }

    /// <summary>Dock rise/label animations. Weak: instant state
    /// changes; an animated icon inside the toolbar BitmapCache
    /// re-rasters the whole cached glass every animation frame.</summary>
    public required bool AnimationsEnabled { get; init; }

    /// <summary>Toolbar BitmapCache RenderAtScale cap.</summary>
    public required double ToolbarCacheMaxScale { get; init; }

    // ----- Page render budget (see PageRenderDpi) -----
    public required double PageRenderOvershoot { get; init; }
    public required double PageRenderMaxWidthPx { get; init; }
    public required double PageRenderMaxPixels { get; init; }
    public required int PageRenderMaxDpi { get; init; }

    /// <summary>Pre-render prev/next pages. Weak: off — two extra
    /// page bitmaps plus PDFium renders competing with the hand;
    /// the next page still renders in the background on demand
    /// while the current slide stays up.</summary>
    public required bool PrefetchNeighbors { get; init; }
    /// <summary>Weak: prefetch only the NEXT page, at preview
    /// DPI, so a forward flip swaps instantly without two full
    /// neighbour bitmaps competing with the hand.</summary>
    public bool PrefetchNextPreviewOnly { get; init; }
    /// <summary>Byte budget for retained thumbnail bitmaps (LRU
    /// eviction beyond this; visible/current pinned).</summary>
    public long ThumbnailByteBudget { get; init; } = 64L * 1024 * 1024;

    // ----- Thumbnails -----
    public required double ThumbnailTargetWidthPx { get; init; }

    /// <summary>Max thumbnails rendered per panel opening
    /// (nearest the current page first; reopening resumes).</summary>
    public required int ThumbnailMaxPerLoad { get; init; }

    /// <summary>Yield to the UI thread every this many thumbnails
    /// (0 = never; strong keeps the old tight loop).</summary>
    public required int ThumbnailBatchYieldEvery { get; init; }
    public required int ThumbnailBatchYieldMs { get; init; }

    // ----- Deferred polish / timers -----
    public required int SupersampleUpgradeDelayMs { get; init; }
    public required int SupersampleUpgradeBatch { get; init; }
    public required int SupersampleUpgradeBatchDelayMs { get; init; }

    /// <summary>Autosave debounce / max delay. Weak clones the
    /// whole stroke list on the UI thread less often; the trade
    /// is a crash-loss window of a few seconds of ink instead of
    /// ~1 s (close/page-switch/emergency saves stay synchronous).</summary>
    public required int AutosaveDelayMs { get; init; }
    public required int AutosaveMaxDelayMs { get; init; }

    /// <summary>Delay before a zoom re-render starts; weak waits
    /// longer so pinch bursts do not queue PDFium renders.</summary>
    public required int RenderDelayMs { get; init; }

    /// <summary>Pan-time colour sampling throttles (toolbar glass /
    /// clock): each sample allocates a pixel buffer and copies out
    /// of the page bitmap on the UI thread.</summary>
    public required int GlassSampleThrottleMs { get; init; }
    public required int ClockSampleThrottleMs { get; init; }

    /// <summary>Live shape preview paints in the same frame as
    /// the drag move, on every profile. Weak mode defers polish
    /// (supersample/autosave/thumbnails), never the shape the
    /// hand is currently dragging.</summary>
    public required bool ShapePreviewImmediate { get; init; }

    /// <summary>Multiplier on the per-frame erase cutting budget.
    /// The budget is already time-based; weak spends a smaller
    /// slice per frame (mask preview still hides ink instantly)
    /// so input/render keep a larger share of a slow frame.</summary>
    public required double EraseBudgetScale { get; init; }

    /// <summary>GC heap hard limit to apply at startup (0 = leave
    /// the GC alone). Weak only: 30% of known RAM, so the managed
    /// heap cannot balloon into paging on a 4 GB machine. Page and
    /// ink bitmaps are native memory and unaffected; the stroke
    /// model is far below this cap.</summary>
    public required long GcHeapHardLimitBytes { get; init; }

    public static bool IsWeakHardware(int tier, long ramBytes,
                                      int logicalCores) =>
        tier <= 0
        || (ramBytes > 0 && ramBytes <= WeakRamMaxBytes)
        || (tier <= 1 && ramBytes > 0
            && ramBytes <= WeakRamPartialGpuMaxBytes)
        || (logicalCores > 0 && logicalCores <= WeakLogicalCoresMax);

    public static bool IsMidHardware(int tier, long ramBytes,
                                     int logicalCores, bool isX86) =>
        !IsWeakHardware(tier, ramBytes, logicalCores)
        && (isX86 || (ramBytes > 0 && ramBytes <= 10 * GiB));

    public static HardwareProfile For(int tier, long ramBytes,
                                      int logicalCores,
                                      bool isX86 = false)
    {
        bool weak = IsWeakHardware(tier, ramBytes, logicalCores);
        bool mid = IsMidHardware(tier, ramBytes, logicalCores, isX86);
        if (mid) return Mid(tier, ramBytes, logicalCores, isX86);
        return weak
            ? new HardwareProfile
            {
                IsWeak = true,
                Tier = tier,
                RamBytes = ramBytes,
                LogicalCores = logicalCores,
                InkSupersampleFactorCap = 1.0,
                InkBitmapBudgetPixels = 0,
                PageScalingAlwaysLinear = true,
                ShadowsEnabled = false,
                AnimationsEnabled = false,
                ToolbarCacheMaxScale = 1.0,
                PageRenderOvershoot = 1.0,
                // Frame p95 ~33-50ms on the weak board: a
                // 7-8 Mpx page bitmap re-scaled every pan/ink
                // frame is the raster cost. 6 Mpx / 250 DPI
                // still covers fit-width A4 (~1920px wide)
                // near 1:1; deep zoom upscales slightly.
                PageRenderMaxWidthPx = 3400,
                PageRenderMaxPixels = 6_000_000,
                PageRenderMaxDpi = 250,
                PrefetchNeighbors = true,
                PrefetchNextPreviewOnly = true,
                ThumbnailByteBudget = 32L * 1024 * 1024,
                ThumbnailTargetWidthPx = 160,
                ThumbnailMaxPerLoad = 150,
                ThumbnailBatchYieldEvery = 6,
                ThumbnailBatchYieldMs = 50,
                SupersampleUpgradeDelayMs = 1200,
                SupersampleUpgradeBatch = 1,
                SupersampleUpgradeBatchDelayMs = 400,
                AutosaveDelayMs = 600,
                AutosaveMaxDelayMs = 3000,
                RenderDelayMs = 350,
                GlassSampleThrottleMs = 900,
                ClockSampleThrottleMs = 500,
                ShapePreviewImmediate = true,
                EraseBudgetScale = 0.75,
                GcHeapHardLimitBytes = ramBytes > 0
                    ? ramBytes * 30 / 100
                    : 0,
            }
            : new HardwareProfile
            {
                // Every value below is the pre-profile constant,
                // verbatim: a strong PC must not change at all.
                IsWeak = false,
                Tier = tier,
                RamBytes = ramBytes,
                LogicalCores = logicalCores,
                InkSupersampleFactorCap = 3.0,
                InkBitmapBudgetPixels = InkSupersample.MaxCanvasPixels,
                PageScalingAlwaysLinear = false,
                ShadowsEnabled = true,
                AnimationsEnabled = true,
                ToolbarCacheMaxScale = 2.0,
                PageRenderOvershoot = 1.15,
                PageRenderMaxWidthPx = 6500,
                PageRenderMaxPixels = 16_000_000,
                PageRenderMaxDpi = 420,
                PrefetchNeighbors = true,
                ThumbnailTargetWidthPx = 260,
                ThumbnailMaxPerLoad = int.MaxValue,
                ThumbnailBatchYieldEvery = 0,
                ThumbnailBatchYieldMs = 0,
                SupersampleUpgradeDelayMs =
                    PerfPolicy.SupersampleUpgradeDelayMs,
                SupersampleUpgradeBatch =
                    PerfPolicy.SupersampleUpgradeBatch,
                SupersampleUpgradeBatchDelayMs =
                    PerfPolicy.SupersampleUpgradeBatchDelayMs,
                AutosaveDelayMs = 150,
                AutosaveMaxDelayMs = 1000,
                RenderDelayMs = 220,
                GlassSampleThrottleMs = 150,
                ClockSampleThrottleMs = 120,
                ShapePreviewImmediate = true,
                EraseBudgetScale = 1.0,
                GcHeapHardLimitBytes = 0,
            };
    }

    private static HardwareProfile Mid(int tier, long ramBytes,
                                       int logicalCores, bool isX86) =>
        new()
        {
            IsWeak = false, IsMid = true, IsX86 = isX86,
            Tier = tier, RamBytes = ramBytes, LogicalCores = logicalCores,
            InkSupersampleFactorCap = 2.0,
            InkBitmapBudgetPixels = InkSupersample.MaxCanvasPixels / 2,
            PageScalingAlwaysLinear = false,
            ShadowsEnabled = true, AnimationsEnabled = true,
            ToolbarCacheMaxScale = 1.5,
            PageRenderOvershoot = 1.08,
            PageRenderMaxWidthPx = 5600,
            PageRenderMaxPixels = 12_000_000,
            PageRenderMaxDpi = 360,
            PrefetchNeighbors = true,
            ThumbnailTargetWidthPx = 200,
            ThumbnailMaxPerLoad = 300,
            ThumbnailBatchYieldEvery = 12,
            ThumbnailBatchYieldMs = 25,
            ThumbnailByteBudget = 48L * 1024 * 1024,
            SupersampleUpgradeDelayMs = PerfPolicy.SupersampleUpgradeDelayMs,
            SupersampleUpgradeBatch = 2,
            SupersampleUpgradeBatchDelayMs = PerfPolicy.SupersampleUpgradeBatchDelayMs,
            AutosaveDelayMs = 250, AutosaveMaxDelayMs = 1500,
            RenderDelayMs = 260,
            GlassSampleThrottleMs = 250, ClockSampleThrottleMs = 200,
            ShapePreviewImmediate = true, EraseBudgetScale = 0.9,
            // x86 address space is the scarce resource even on a
            // big-RAM machine: cap managed heap at ~1 GiB there.
            GcHeapHardLimitBytes = isX86 ? GiB : 0,
        };

    /// <summary>Effective supersample factor: the tier's factor
    /// capped by this profile (weak Tier 2 = 1, vector-only).</summary>
    public double InkSupersampleFactor(int tier) =>
        InkSupersample.EffectiveFactor(tier, InkSupersampleFactorCap);

    /// <summary>
    /// Page render DPI for the current view (extracted verbatim
    /// from MainWindow.DesiredDpi; the strong profile reproduces
    /// the old formula exactly). Weak drops the 1.15 overshoot,
    /// caps width/total pixels/DPI lower: a fit-width A4 page on a
    /// 1920 board renders ~250 DPI (~2066x2922, 6.0 Mpx) instead of
    /// ~275 DPI (~2280x3225, 7.4 Mpx), and deep zoom stops at
    /// 275 DPI instead of 420, so one page bitmap stays ~24 MB
    /// worst case instead of ~64 MB. Trade: deep-zoom text is
    /// upscaled (softer) on weak PCs; fit-width is near 1:1.
    /// </summary>
    public int PageRenderDpi(double pageWidthPt, double pageHeightPt,
                             double viewScale, double dpiScale)
    {
        if (!double.IsFinite(pageWidthPt) || pageWidthPt <= 0
            || !double.IsFinite(viewScale) || viewScale <= 0)
            return 150;
        if (!double.IsFinite(dpiScale) || dpiScale <= 0) dpiScale = 1;
        double targetPx = pageWidthPt * viewScale * dpiScale
            * PageRenderOvershoot;
        targetPx = Math.Min(targetPx, PageRenderMaxWidthPx);
        double heightPx = pageHeightPt * viewScale * dpiScale
            * PageRenderOvershoot;
        if (targetPx * heightPx > PageRenderMaxPixels)
            targetPx *= Math.Sqrt(
                PageRenderMaxPixels / (targetPx * heightPx));
        int dpi = (int)Math.Round(targetPx / pageWidthPt * 72);
        dpi = Math.Clamp(dpi, 72, PageRenderMaxDpi);
        // Bucket to 25-DPI steps so small zoom changes reuse the
        // cache instead of invalidating prev/current/next.
        return (int)Math.Ceiling(dpi / 25.0) * 25;
    }

    /// <summary>Thumbnail render DPI (strong = old formula:
    /// 260 px wide, clamped 24-150; weak = 160 px, clamped 12-90,
    /// so an A4 thumb is ~157x222 instead of ~198x280+ and 150
    /// retained thumbs stay ~21 MB instead of growing unbounded
    /// on a 500-page document).</summary>
    public int ThumbnailDpi(double pageWidthPt)
    {
        if (!double.IsFinite(pageWidthPt) || pageWidthPt <= 0)
            return IsWeak ? 12 : 24;
        double dpi = ThumbnailTargetWidthPx / pageWidthPt * 72;
        return IsWeak
            ? (int)Math.Clamp(dpi, 12, 90)
            : (int)Math.Clamp(dpi, 24, 150);
    }

    /// <summary>One-line diagnostic for the startup log / About,
    /// so a lag report shows exactly which profile was chosen.</summary>
    public string Describe()
    {
        string ram = RamBytes > 0
            ? $"{RamBytes / (double)GiB:0.0} GiB RAM"
            : "RAM unknown";
        string cores = LogicalCores > 0
            ? $"{LogicalCores} logical cores"
            : "cores unknown";
        return $"Tier {Tier}, {ram}, {cores} -> " +
               (IsWeak ? "Weak-PC mode" : IsMid ? "Mid profile" : "Strong profile")
               + (IsX86 ? ", x86" : "");
    }
}
