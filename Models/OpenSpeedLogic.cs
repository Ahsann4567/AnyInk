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
        double targetPx = weakPc ? 1100 : 1400;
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
        string identity = fullPath.ToLowerInvariant() + "|" + size +
                          "|" + mtimeTicks + "|" + (weakPc ? "w" : "s");
        ulong hash = 14695981039346656037UL;
        foreach (char c in identity)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        // v3: bullet/bodyStyle + anchor/metrics alignment fix
        // must not serve decks cached by the old converter.
        return "pptx3-" + hash.ToString("x16") + ".pdf";
    }
}
