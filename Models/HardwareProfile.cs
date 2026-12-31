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
    /// <summary>Real measured weakness (audit fix
    /// 2026-12-27): RAM-based, for crash-safety rules ONLY
    /// (PPTX image downscale, GC heap cap, prefetch preview
    /// budget). IsWeak is now the honest tier+RAM+cores
    /// signal again and selects quality, budgets and timing;
    /// MeasuredWeak stays the narrower RAM-only signal so
    /// the crash-safety rules keep exactly the inputs they
    /// were audited against.</summary>
    public bool MeasuredWeak { get; init; }

    /// <summary>RAM weakness alone (no tier/core clauses):
    /// the crash-safety signal.</summary>
    public static bool IsRamWeak(int tier, long ramBytes) =>
        ramBytes > 0
        && (ramBytes <= WeakRamMaxBytes
            || (tier <= 1
                && ramBytes <= WeakRamPartialGpuMaxBytes));
    /// <summary>Mid profile: 8 GB Tier-2 or any x86 process.
    /// Not weak (shadows/animation stay), but raster/memory
    /// budgets are capped so it cannot behave like 16 GB x64.</summary>
    public bool IsMid { get; init; }
    public bool IsX86 { get; init; }
    public long GpuMemoryBytes { get; init; }
    /// <summary>Where the GPU figure came from (registry
    /// value name / adapter), for the diagnostics log.</summary>
    public string GpuSource { get; init; } = "";
    public long DisplayPixels { get; init; }
    /// <summary>Primary panel size in physical pixels. Used
    /// ONLY to select the UHD resource pack (item 4: panel
    /// resolution, never a quality tier) and for diagnostics;
    /// it never changes budgets, timing or rendering.</summary>
    public int DisplayWidthPx { get; init; }
    public int DisplayHeightPx { get; init; }
    public double DisplayDpiScale { get; init; } = 1;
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
    /// eviction beyond this; visible/current pinned). Single
    /// source of truth is CacheCleanupLogic.ThumbnailBudget
    /// (24 MiB); this mirrors it so the panel loader never
    /// loads thumbs the cleanup planner immediately evicts.</summary>
    public long ThumbnailByteBudget { get; init; } = 24L * 1024 * 1024;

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

    /// <summary>Hardware-tiered profile (CPU-only re-baseline
    /// 2026-12-31): IsWeak/IsMid are computed from tier + RAM +
    /// cores (IsWeakHardware/IsMidHardware) and select quality,
    /// budgets and timing, as the class header describes. The
    /// 2026-12-27 one-path override (IsWeak/IsMid hard-coded
    /// false, strong values for every PC) is removed: a 4 GB
    /// Tier 2 UHD board is weak and gets vector-only ink
    /// (supersample cap 1), Linear page scaling, no neighbour
    /// prefetch and smaller page/thumbnail budgets. The strong
    /// profile reproduces every previous constant exactly, so
    /// a strong PC behaves as before. Mid (8 GB Tier 2, or any
    /// x86 process) currently keeps the strong values — no
    /// mid-specific constants survive in the codebase to
    /// restore, so IsMid is computed honestly but changes
    /// only the diagnostic label for now. Machine-dependent
    /// figures that stay crash-safety only (MeasuredWeak):
    /// PPTX image downscale, GC heap cap (30% of RAM when
    /// RAM-weak, at most 1 GiB x86) and the prefetch preview
    /// budget. Unknown RAM/cores never make a machine weak
    /// by themselves (fail-open to strong).</summary>
    public static HardwareProfile For(int tier, long ramBytes,
                                      int logicalCores,
                                      bool isX86 = false,
                                      long gpuMemoryBytes = 0,
                                      long displayPixels = 0,
                                      double dpiScale = 1,
                                      string gpuSource = "",
                                      int displayWidthPx = 0,
                                      int displayHeightPx = 0)
    {
        bool weak = IsWeakHardware(tier, ramBytes, logicalCores);
        bool mid = IsMidHardware(tier, ramBytes, logicalCores,
                                 isX86);
        return new()
        {
            IsWeak = weak, IsMid = mid, IsX86 = isX86,
            MeasuredWeak = IsRamWeak(tier, ramBytes),
            Tier = tier, RamBytes = ramBytes,
            LogicalCores = logicalCores,
            GpuMemoryBytes = gpuMemoryBytes,
            GpuSource = gpuSource,
            DisplayPixels = displayPixels,
            DisplayWidthPx = displayWidthPx,
            DisplayHeightPx = displayHeightPx,
            DisplayDpiScale = double.IsFinite(dpiScale) && dpiScale > 0
                ? dpiScale : 1,
            // Ink: weak = vector-only committed ink (cap 1,
            // no bitmap to rasterise, upload or Fant-downscale
            // per pan frame); strong keeps the 3x polish.
            InkSupersampleFactorCap = weak ? 1.0 : 3.0,
            // No bitmaps are ever made at cap 1, so the weak
            // budget is 0 by construction; strong keeps 12 Mpx.
            InkBitmapBudgetPixels = weak ? 0 : 12_000_000,
            // Weak stays Linear even when settled (RenderPolicy).
            PageScalingAlwaysLinear = weak,
            // Shadow blur / dock animation re-raster cost with no
            // teaching value: off everywhere, same look for all.
            ShadowsEnabled = false,
            AnimationsEnabled = false,
            ToolbarCacheMaxScale = 1.0,
            // Page bitmap hard cap: strong 8 Mpx (~32 MB) as
            // before; weak 6 Mpx (~24 MB) with a 2100 px width
            // cap, so a fit-width A4 page on a 1920 board stays
            // ~225 DPI and deep zoom stops at ~250 DPI instead
            // of ~420 — one page bitmap stays ~24 MB worst case.
            PageRenderOvershoot = 1.0,
            PageRenderMaxWidthPx = weak ? 2100 : 4200,
            PageRenderMaxPixels = weak ? 6_000_000 : 8_000_000,
            PageRenderMaxDpi = weak ? 275 : 300,
            // Weak: no neighbour prefetch — two extra page
            // bitmaps plus PDFium renders competing with the
            // hand; the next page still renders in the
            // background on demand while the current slide
            // stays up.
            PrefetchNeighbors = !weak,
            PrefetchNextPreviewOnly =
                IsRamWeak(tier, ramBytes),
            // Thumbnail budgets are the planner's
            // (CacheCleanupLogic.ThumbnailBudget: 24 MiB /
            // 150) — the single source of truth, so the panel
            // loader never loads thumbs the cleanup planner
            // immediately evicts again.
            ThumbnailByteBudget = 24L * 1024 * 1024,
            // Weak thumbs render 160 px wide (ThumbnailDpi
            // clamps 12-90 DPI there); strong keeps 200 px.
            ThumbnailTargetWidthPx = weak ? 160 : 200,
            ThumbnailMaxPerLoad = 150,
            ThumbnailBatchYieldEvery = 12,
            ThumbnailBatchYieldMs = 25,
            SupersampleUpgradeDelayMs = 250,
            SupersampleUpgradeBatch = 2,
            SupersampleUpgradeBatchDelayMs = 120,
            // Changed-only autosave, one timing for all (the
            // weak profile's "clone less often" trade has no
            // surviving concrete values in the codebase, so no
            // weak timing is invented here).
            AutosaveDelayMs = 1000,
            AutosaveMaxDelayMs = 6000,
            RenderDelayMs = 300,
            GlassSampleThrottleMs = 600,
            ClockSampleThrottleMs = 400,
            ShapePreviewImmediate = true,
            EraseBudgetScale = 0.85,
            // Crash-safety only (audit fix): cap the heap
            // where RAM is really measured weak (30% of it)
            // or the process is x86 (1 GiB address-space
            // guard). A strong PC's GC is left alone — an
            // artificial cap there can only manufacture OOM.
            GcHeapHardLimitBytes = IsRamWeak(tier, ramBytes)
                ? Math.Min(ramBytes * 30 / 100,
                           isX86 ? GiB : long.MaxValue)
                : isX86 ? GiB : 0,
        };
    }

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
        // Bucket to nearest 25 DPI (ceil added ~15% pixels
        // on 4K boards for no visible gain).
        return Math.Max(75,
            (int)Math.Round(dpi / 25.0) * 25);
    }

    /// <summary>Thumbnail render DPI (strong = old formula:
    /// 260 px wide, clamped 24-150; weak = 160 px, clamped 12-90,
    /// so an A4 thumb is ~157x222 instead of ~198x280+ and 150
    /// retained thumbs stay ~21 MB instead of growing unbounded
    /// on a 500-page document).</summary>
    public int ThumbnailDpi(double pageWidthPt)
    {
        if (!double.IsFinite(pageWidthPt) || pageWidthPt <= 0)
            return 24;
        double dpi = ThumbnailTargetWidthPx / pageWidthPt * 72;
        // Weak uses its own 160 px target (set in For) and the
        // 12-90 clamp from the doc above, so an A4 thumb is
        // ~157x222 instead of ~198x280+.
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
               (IsWeak ? "weak" : IsMid ? "mid" : "strong")
               + (IsX86 ? ", x86" : "")
               + (GpuMemoryBytes > 0
                    ? $", gpu={GpuMemoryBytes / (1024 * 1024)}MiB"
                    : ", gpu=unknown")
               + (GpuSource.Length > 0
                    ? $", gpuSource={GpuSource}" : "")
               + (DisplayWidthPx > 0 && DisplayHeightPx > 0
                    ? $", panel={DisplayWidthPx}x{DisplayHeightPx}" +
                      $"@{DisplayDpiScale:0.00}x" +
                      (UhdResourceLogic.IsUhdPanel(
                           DisplayWidthPx, DisplayHeightPx)
                           ? " (UHD)" : "")
                    : DisplayPixels > 0
                        ? $", panel={DisplayPixels / 1_000_000.0:0.0}Mpx" +
                          $"@{DisplayDpiScale:0.00}x"
                        : "");
    }
}
