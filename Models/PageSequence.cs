namespace AhsAnnotate.Models;

/// <summary>
/// One page in the live page sequence of an open document. Identity is
/// stable: original pages are "orig:{index}", added blank pages carry a
/// guid. Strokes reference <see cref="Id"/> (Stroke.PageId), so ink stays
/// on its page across insert/delete/undo. The source file on disk is
/// never modified; the sequence lives in the autosave model and is
/// applied at export time.
/// </summary>
public sealed class PageEntry
{
    public string Id { get; set; } = "";
    /// <summary>Index into the source document, or null for an added blank page.</summary>
    public int? OriginalIndex { get; set; }
    public double WidthPt { get; set; }
    public double HeightPt { get; set; }
    /// <summary>Blank-page fill colour as #AARRGGBB (null for original pages).</summary>
    public string? FillColor { get; set; }
    /// <summary>Added screenshot/image page: file name (not path) of the
    /// PNG stored in the autosave page-images folder for this document.
    /// Null for original and blank pages. Bytes live outside the JSON.</summary>
    public string? ImageFile { get; set; }
    /// <summary>Math grid background (minor/major lines) drawn as
    /// page background, never ink. Old files default false.</summary>
    public bool MathGrid { get; set; }
    /// <summary>Centre X/Y axes on a math grid page.</summary>
    public bool MathGridAxes { get; set; }

    /// <summary>Added blank page (solid fill, no image).</summary>
    public bool IsBlank => OriginalIndex == null && ImageFile == null;
    /// <summary>Added screenshot/image page.</summary>
    public bool IsImagePage => OriginalIndex == null && ImageFile != null;
    /// <summary>Any page added by the teacher (blank or image).</summary>
    public bool IsAdded => OriginalIndex == null;

    public static string OriginalId(int index) => $"orig:{index}";

    public static PageEntry Original(int index, double widthPt, double heightPt) => new()
    {
        Id = OriginalId(index),
        OriginalIndex = index,
        WidthPt = widthPt,
        HeightPt = heightPt
    };

    public static PageEntry Blank(double widthPt, double heightPt, string fillColor) => new()
    {
        Id = "blank:" + Guid.NewGuid().ToString("N"),
        OriginalIndex = null,
        WidthPt = widthPt,
        HeightPt = heightPt,
        FillColor = fillColor
    };

    public static PageEntry MathGridPage(double widthPt, double heightPt,
        string fillColor, bool centreAxes)
    {
        var e = Blank(widthPt, heightPt, fillColor);
        e.MathGrid = true;
        e.MathGridAxes = centreAxes;
        return e;
    }

    public static PageEntry Image(double widthPt, double heightPt, string imageFile) => new()
    {
        Id = "img:" + Guid.NewGuid().ToString("N"),
        OriginalIndex = null,
        WidthPt = widthPt,
        HeightPt = heightPt,
        FillColor = "#FFFFFFFF",
        ImageFile = imageFile
    };

    public PageEntry Clone() => new()
    {
        Id = Id,
        OriginalIndex = OriginalIndex,
        WidthPt = WidthPt,
        HeightPt = HeightPt,
        FillColor = FillColor,
        ImageFile = ImageFile,
        MathGrid = MathGrid,
        MathGridAxes = MathGridAxes
    };
}

/// <summary>One page of an export plan: what to emit, in order, with its ink.</summary>
public sealed record ExportPagePlan(PageEntry Entry, List<Stroke> Strokes);

/// <summary>
/// Pure page-sequence logic (no WPF): default sequence, insert/delete,
/// legacy migration, stroke-to-page assignment and export planning.
/// Headless-testable.
/// </summary>
public static class PageSequence
{
    /// <summary>Post16Fix6: a NEW blank board/page opens dark
    /// green (chalkboard) at first. Existing, restored and
    /// original pages keep their own colour exactly; the page
    /// colour picker recolours the blank page at once and the
    /// sticky picked colour wins for later new pages.</summary>
    public const string DefaultBlankFillColor = "#FF0B3D2E";

    /// <summary>Fill for a newly opened blank board: teacher's
    /// sticky picked colour when set, else dark green.</summary>
    public static string NewBlankFill(string? stickyColor) =>
        string.IsNullOrWhiteSpace(stickyColor)
            ? DefaultBlankFillColor
            : stickyColor;
    /// <summary>The untouched sequence: every original page, in order.</summary>
    public static List<PageEntry> Default(IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes)
    {
        var pages = new List<PageEntry>(originalSizes.Count);
        for (int i = 0; i < originalSizes.Count; i++)
            pages.Add(PageEntry.Original(i, originalSizes[i].WidthPt, originalSizes[i].HeightPt));
        return pages;
    }

    /// <summary>True when the sequence differs from the untouched original
    /// (pages added, deleted or reordered) and must be persisted.</summary>
    public static bool IsModified(IReadOnlyList<PageEntry> pages, int originalCount)
    {
        if (pages.Count != originalCount) return true;
        for (int i = 0; i < pages.Count; i++)
            if (pages[i].OriginalIndex != i) return true;
        return false;
    }

    /// <summary>Close-time .ink save prompt needed? Only when
    /// annotations or page changes exist. A single untouched
    /// blank page (new slide, nothing written) closes silently.
    /// Pure logic for headless tests.</summary>
    public static bool CloseSavePromptNeeded(
        int strokeCount, IReadOnlyList<PageEntry> pages,
        int originalCount)
    {
        if (strokeCount > 0) return true;
        if (pages.Count == 1 && pages[0].IsBlank)
        {
            // A recoloured blank slide is a change worth saving;
            // only the untouched default closes silently. The
            // legacy white default (pre-Post16Fix6 restored
            // pages, unchanged) also closes silently.
            string fill = pages[0].FillColor ?? "#FFFFFFFF";
            return !string.Equals(fill, DefaultBlankFillColor,
                                  StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fill, "#FFFFFFFF",
                                  StringComparison.OrdinalIgnoreCase);
        }
        return IsModified(pages, originalCount);
    }

    /// <summary>
    /// Repairs a persisted sequence against the current source document:
    /// drops original pages that no longer exist, fixes sizes from the
    /// source, de-duplicates ids, and guarantees at least one page.
    /// </summary>
    public static List<PageEntry> Sanitize(
        IEnumerable<PageEntry?>? pages,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes) =>
        Sanitize(pages, originalSizes, strokes: null);

    /// <summary>
    /// Same repair as the two-argument Sanitize overload, plus
    /// remapping <see cref="Stroke.PageId"/> onto the repaired ids
    /// (EXP-H3).
    /// The plain overload rewrote page ids (stale GUID → "orig:N")
    /// but left strokes pointing at the old ids, so
    /// <see cref="StrokesFor"/> silently dropped that ink from
    /// export. Here every old id that is rewritten is recorded
    /// first and strokes carrying it are re-pointed at the new id.
    /// Strokes whose page was dropped (source shrank) keep their
    /// id and stay orphans, excluded from export by design; blank
    /// PageIds are left for <see cref="AssignStrokePageIds"/>.
    /// Pure logic, headless-testable.
    /// </summary>
    public static List<PageEntry> Sanitize(
        IEnumerable<PageEntry?>? pages,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes,
        IEnumerable<Stroke>? strokes)
    {
        var remap = new Dictionary<string, string>(StringComparer.Ordinal);
        var clean = SanitizeCore(pages, originalSizes, remap);
        if (strokes != null)
        {
            foreach (var s in strokes)
            {
                if (s == null) continue;
                if (!string.IsNullOrWhiteSpace(s.PageId) &&
                    remap.TryGetValue(s.PageId, out string? next))
                    s.PageId = next;
            }
        }
        return clean;
    }

    private static List<PageEntry> SanitizeCore(
        IEnumerable<PageEntry?>? pages,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes,
        Dictionary<string, string> remap)
    {
        var clean = new List<PageEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (pages != null)
        {
            foreach (var p in pages)
            {
                if (p == null) continue;
                string oldId = p.Id ?? "";
                if (p.OriginalIndex is int oi)
                {
                    if (oi < 0 || oi >= originalSizes.Count) continue; // source shrank
                    // A duplicated original page keeps its unique
                    // "dup:" identity (same source slide, own ink);
                    // anything else is the canonical original id.
                    if (string.IsNullOrWhiteSpace(p.Id) ||
                        !p.Id.StartsWith("dup:", StringComparison.Ordinal))
                        p.Id = PageEntry.OriginalId(oi);
                    p.WidthPt = originalSizes[oi].WidthPt;
                    p.HeightPt = originalSizes[oi].HeightPt;
                    p.FillColor = null;
                    p.ImageFile = null;
                }
                else
                {
                    // Image pages keep only a bare file name (no paths).
                    if (!string.IsNullOrWhiteSpace(p.ImageFile))
                        p.ImageFile = System.IO.Path.GetFileName(p.ImageFile.Trim());
                    if (string.IsNullOrWhiteSpace(p.ImageFile)) p.ImageFile = null;
                    string prefix = p.ImageFile != null ? "img:" : "blank:";
                    if (string.IsNullOrWhiteSpace(p.Id) ||
                        !(p.Id.StartsWith("blank:", StringComparison.Ordinal) ||
                          p.Id.StartsWith("img:", StringComparison.Ordinal)))
                        p.Id = prefix + Guid.NewGuid().ToString("N");
                    p.WidthPt = double.IsFinite(p.WidthPt)
                        ? Math.Clamp(p.WidthPt, 1, 5000) : 960;
                    p.HeightPt = double.IsFinite(p.HeightPt)
                        ? Math.Clamp(p.HeightPt, 1, 5000) : 540;
                    p.FillColor = string.IsNullOrWhiteSpace(p.FillColor) ? "#FFFFFFFF" : p.FillColor;
                }
                if (!string.IsNullOrWhiteSpace(oldId) &&
                    !string.Equals(oldId, p.Id, StringComparison.Ordinal) &&
                    !remap.ContainsKey(oldId))
                    remap[oldId] = p.Id;
                if (!seen.Add(p.Id)) continue; // duplicate identity: keep first
                clean.Add(p);
            }
        }
        if (clean.Count == 0)
            clean = Default(originalSizes);
        return clean;
    }

    /// <summary>
    /// Assigns every stroke a stable PageId. Legacy strokes (v0.1/v0.2
    /// autosave) only carry the original page index in Stroke.Page; they
    /// are mapped to that original page's id losslessly. Strokes whose
    /// page no longer exists keep their id (orphans are excluded from
    /// export but never crash anything).
    /// </summary>
    public static void AssignStrokePageIds(IEnumerable<Stroke> strokes)
    {
        foreach (var s in strokes)
        {
            if (s == null) continue;
            if (string.IsNullOrWhiteSpace(s.PageId))
                s.PageId = PageEntry.OriginalId(Math.Max(0, s.Page));
        }
    }

    /// <summary>Strokes belonging to one sequence page (by stable id).</summary>
    public static List<Stroke> StrokesFor(IReadOnlyList<Stroke> strokes, PageEntry entry) =>
        strokes.Where(s => string.Equals(s.PageId, entry.Id, StringComparison.Ordinal)).ToList();

    /// <summary>
    /// Export plan: exactly the live sequence, in order, each page with
    /// its ink. Deleted original pages are absent; blank pages carry
    /// their fill colour; orphan strokes (deleted page) are excluded.
    /// </summary>
    public static List<ExportPagePlan> BuildExportPlan(
        IReadOnlyList<PageEntry> pages, IReadOnlyList<Stroke> strokes) =>
        pages.Select(p => new ExportPagePlan(p, StrokesFor(strokes, p))).ToList();

    /// <summary>
    /// Validates a multi-page delete: distinct in-range indices, sorted.
    /// Returns null when nothing valid was chosen or when the delete
    /// would remove every page (at least one page must remain).
    /// </summary>
    public static List<int>? ValidateMultiDelete(
        IEnumerable<int>? indices, int pageCount)
    {
        if (indices == null || pageCount <= 0) return null;
        var clean = indices.Where(i => i >= 0 && i < pageCount)
                           .Distinct().OrderBy(i => i).ToList();
        if (clean.Count == 0 || clean.Count >= pageCount) return null;
        return clean;
    }

    /// <summary>
    /// Sequence index to show after deleting <paramref name="deleted"/>
    /// (sorted, validated) when <paramref name="current"/> was showing:
    /// the first surviving page after the current one slides into place,
    /// else the last surviving page before it. When the current page
    /// survives, its shifted index is returned.
    /// </summary>
    public static int TargetAfterMultiDelete(
        IReadOnlyList<int> deleted, int current, int pageCount)
    {
        var gone = new HashSet<int>(deleted);
        int survivingBeforeCurrent = 0;
        for (int i = 0; i < pageCount; i++)
        {
            if (gone.Contains(i)) continue;
            if (i == current) return survivingBeforeCurrent;
            if (i > current) return survivingBeforeCurrent; // next survivor
            survivingBeforeCurrent++;
        }
        return Math.Max(0, survivingBeforeCurrent - 1); // last survivor
    }

    /// <summary>Moves the page at <paramref name="from"/> to position
    /// <paramref name="to"/> (thumbnail drag reorder). Ink follows by
    /// stable PageId, export follows list order. Returns the new index
    /// of the page that was current, or -1 when nothing moved.</summary>
    public static int MovePage(List<PageEntry> pages, int from, int to,
                               int current)
    {
        if (from < 0 || from >= pages.Count || to < 0 || to >= pages.Count ||
            from == to)
            return -1;
        var entry = pages[from];
        pages.RemoveAt(from);
        pages.Insert(to, entry);
        if (current == from) return to;
        if (from < current && to >= current) return current - 1;
        if (from > current && to <= current) return current + 1;
        return current;
    }

    /// <summary>Index a neighbour page should show after deleting
    /// <paramref name="deletedIndex"/> from a sequence of
    /// <paramref name="countBefore"/> pages: the next page slides into
    /// place, or the previous one when the last page was deleted.</summary>
    public static int NeighbourAfterDelete(int deletedIndex, int countBefore) =>
        Math.Clamp(deletedIndex, 0, Math.Max(0, countBefore - 2));
}
