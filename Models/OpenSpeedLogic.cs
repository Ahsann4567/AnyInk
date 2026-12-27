namespace AhsAnnotate.Models;

/// <summary>
/// Fast-open policy (pure, headless-tested): the first page must
/// appear as soon as possible. Opening used to wait for one
/// full-quality render (fit-width A4 ≈ 250–275 DPI, 6–7.4 Mpx)
/// before anything showed. Now a cheap preview render swaps in
/// first and the full-quality bitmap replaces it in the
/// background — same final quality, same zoom/position, ink
/// anchored in page coordinates either way.
/// </summary>
public static class OpenSpeedLogic
{
    /// <summary>Preview DPI for a page that is not displayed yet,
    /// or 0 when a preview would not help (desired DPI already
    /// low, image page, invalid size). Target ≈1400 px wide
    /// (1100 weak): readable at fit-width, a fraction of the
    /// full render's pixels.</summary>
    public static int PreviewDpi(double pageWidthPt, int desiredDpi,
                                 bool weakPc)
    {
        if (!double.IsFinite(pageWidthPt) || pageWidthPt <= 0)
            return 0;
        // Transient preview only (full quality upgrades
        // after swap): measured RAM-weak PCs preview smaller
        // for crash safety.
        double targetPx = weakPc ? 900 : 1100;
        int preview = (int)Math.Round(targetPx / pageWidthPt * 72);
        preview = Math.Clamp(preview, 72, 150);
        // Only worth the extra render when clearly cheaper.
        return desiredDpi - preview >= 50 ? preview : 0;
    }

    /// <summary>Cache file name for a converted PPTX deck, keyed
    /// by identity (path + size + mtime + weak/strong rendering)
    /// so editing the deck or switching profile reconverts, and
    /// reopening the same deck skips conversion entirely.</summary>
    public static string PptxCacheName(string fullPath, long size,
                                       long mtimeTicks, bool weakPc)
    {
        // FNV-1a over the identity string: stable across runs,
        // no crypto cost on the open path.
        // Weak rendering downscales slide images (crash
        // safety), so its cache identity must differ from
        // the full-quality one (audit fix: both used to
        // share "|onepath" and could serve each other).
        string identity = fullPath.ToLowerInvariant() + "|" + size +
                          "|" + mtimeTicks
                          + (weakPc ? "|weak" : "|onepath");
        ulong hash = 14695981039346656037UL;
        foreach (char c in identity)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        // v7: image resolution (display-size target, no flat
        // 1600px weak cap) — decks cached blurry reconvert.
        // v6: empty-paragraph shape failure, custGeom paths,
        // group rotation/flip, srcRect crop, scaled text
        // insets, table merges — decks cached with vanished/
        // misaligned shapes must reconvert.
        // v5: show-all fallback + mostly-hidden retry;
        // v4: white-slide fix (background-shape guard, trigger
        // entrances, duplicate-id keying, blank-slide retry) must
        // not serve decks cached blank/white by the old converter.
        return "pptx8-" + hash.ToString("x16") + ".pdf";
    }

    /// <summary>May a converted deck be written to the cache?
    /// Never cache a failed or blank conversion: a white result
    /// (every slide blank, or any slide failed and substituted
    /// with a blank page) must reconvert on the next open, when
    /// the cause may be gone, instead of serving white forever.
    /// One legitimately blank slide in a real deck still caches.
    /// A genuinely all-blank deck simply reconverts each open —
    /// cheap, and correctness beats the cache hit.</summary>
    public static bool PptxCacheable(int slideCount, int failedSlides,
                                     int blankSlides) =>
        slideCount > 0 && failedSlides == 0 && blankSlides < slideCount;
}
