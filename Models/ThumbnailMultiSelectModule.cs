namespace AhsAnnotate.Models;

/// <summary>
/// Thumbnail multi-select module: owns checked-page resolution and
/// the pure plans for colour / duplicate / export-selected. It never
/// touches pen, eraser, shape or geometry state; MainWindow only
/// applies the plan to UI/cache/autosave. Original PDF and image
/// pages are never recoloured (existing page-colour rule): only
/// added blank pages change fill, the picked colour also becomes
/// the sticky new-page default in the caller.
/// </summary>
public static class ThumbnailMultiSelectModule
{
    public sealed record ColourChange(PageEntry Entry, string Before, string After);

    public sealed record ColourPlan(
        List<ColourChange> Changes, int SkippedNonBlank, int AlreadyThatColour,
        List<string>? TargetIds = null, List<string>? SkippedIds = null,
        List<string>? AlreadyIds = null);

    public sealed record DuplicateItem(
        int SourceIndex, int InsertIndex, PageEntry Entry, List<Stroke> Strokes);

    /// <summary>Checked page indices in sequence order.</summary>
    public static List<int> CheckedIndices(
        IReadOnlyList<PageEntry> pages, IReadOnlySet<string> checkedIds)
    {
        var indices = new List<int>();
        for (int i = 0; i < pages.Count; i++)
            if (checkedIds.Contains(pages[i].Id)) indices.Add(i);
        return indices;
    }

    /// <summary>Checked ids that exist in THIS document, in page
    /// order. Identity is document-scoped: "orig:3" in one PDF is
    /// a different page from "orig:3" in another, so a checked set
    /// carried across a tab/document switch must never resolve
    /// against the new document. Callers clear checks on switch;
    /// this resolution is the second lock.</summary>
    public static List<string> CheckedIds(
        IReadOnlyList<PageEntry> pages, IReadOnlySet<string> checkedIds) =>
        CheckedIndices(pages, checkedIds).Select(i => pages[i].Id).ToList();

    /// <summary>Drops checked ids that are not pages of the current
    /// document (stale after delete/tab switch). Returns how many
    /// were dropped, for diagnostics.</summary>
    public static int PruneCheckedIds(
        IReadOnlyList<PageEntry> pages, ISet<string> checkedIds)
    {
        var live = new HashSet<string>(pages.Select(p => p.Id),
                                       StringComparer.Ordinal);
        int before = checkedIds.Count;
        foreach (string id in checkedIds.Where(
                     id => !live.Contains(id)).ToList())
            checkedIds.Remove(id);
        return before - checkedIds.Count;
    }

    /// <summary>Exact target ids for an action: every checked page
    /// of this document when any are checked, otherwise the
    /// fallback page alone. Actions snapshot THESE ids and resolve
    /// them again at apply time, never captured indices, so a
    /// reorder/insert between opening a panel and applying can
    /// never recolour or delete a neighbouring page.</summary>
    public static List<string> TargetIds(
        IReadOnlyList<PageEntry> pages, IReadOnlySet<string> checkedIds,
        int fallbackIndex)
    {
        var checkedNow = CheckedIds(pages, checkedIds);
        if (checkedNow.Count > 0) return checkedNow;
        return fallbackIndex >= 0 && fallbackIndex < pages.Count
            ? new List<string> { pages[fallbackIndex].Id }
            : new List<string>();
    }

    /// <summary>Resolves snapshot ids to current indices, page
    /// order, duplicates and vanished ids dropped.</summary>
    public static List<int> ResolveIds(
        IReadOnlyList<PageEntry> pages, IEnumerable<string> ids)
    {
        var wanted = new HashSet<string>(ids, StringComparer.Ordinal);
        var indices = new List<int>();
        for (int i = 0; i < pages.Count; i++)
            if (wanted.Contains(pages[i].Id)) indices.Add(i);
        return indices;
    }

    /// <summary>Short id list for one diagnostics line.</summary>
    public static string DescribeIds(IEnumerable<string> ids) =>
        string.Join(",", ids.Select(id =>
            id.Length <= 14 ? id : id[..8] + "…"));

    /// <summary>Targets for a thumbnail action: every checked page
    /// when any are checked, otherwise the fallback (selected or
    /// current) page alone. This is the completeness rule the
    /// multi-delete already used, now shared by colour, duplicate
    /// and export so the buttons can never disagree.</summary>
    public static List<int> Targets(
        IReadOnlyList<PageEntry> pages, IReadOnlySet<string> checkedIds,
        int fallbackIndex)
    {
        var checkedIndices = CheckedIndices(pages, checkedIds);
        if (checkedIndices.Count > 0) return checkedIndices;
        return fallbackIndex >= 0 && fallbackIndex < pages.Count
            ? new List<int> { fallbackIndex }
            : new List<int>();
    }

    public static bool AllChecked(
        IReadOnlyList<PageEntry> pages, IReadOnlySet<string> checkedIds) =>
        pages.Count > 0 && CheckedIndices(pages, checkedIds).Count == pages.Count;

    /// <summary>Plans (does not apply) a page-colour change over the
    /// target indices: blank pages that would change, non-blank
    /// pages skipped untouched, blanks already that colour.</summary>
    public static ColourPlan PlanColour(
        IReadOnlyList<PageEntry> pages, IEnumerable<int> indices, string parsedHex)
    {
        var changes = new List<ColourChange>();
        var targetIds = new List<string>();
        var skippedIds = new List<string>();
        var alreadyIds = new List<string>();
        foreach (int i in indices.Distinct().OrderBy(i => i))
        {
            if (i < 0 || i >= pages.Count) continue;
            var entry = pages[i];
            targetIds.Add(entry.Id);
            // PDF original / image pages: own colour never changes,
            // only added blank pages recolour (teacher rule).
            if (!entry.IsBlank) { skippedIds.Add(entry.Id); continue; }
            string before = entry.FillColor ?? "#FFFFFFFF";
            if (string.Equals(before, parsedHex, StringComparison.OrdinalIgnoreCase))
                alreadyIds.Add(entry.Id);
            else
                changes.Add(new ColourChange(entry, before, parsedHex));
        }
        return new ColourPlan(changes, skippedIds.Count, alreadyIds.Count,
                              targetIds, skippedIds, alreadyIds);
    }

    /// <summary>Colour plan from snapshot ids resolved against the
    /// CURRENT sequence: exactly those pages, wherever they now
    /// sit; vanished ids change nothing.</summary>
    public static ColourPlan PlanColourByIds(
        IReadOnlyList<PageEntry> pages, IEnumerable<string> ids,
        string parsedHex) =>
        PlanColour(pages, ResolveIds(pages, ids), parsedHex);

    /// <summary>Exact delete indices from snapshot ids resolved
    /// against the current sequence.</summary>
    public static List<int> DeleteIndicesByIds(
        IReadOnlyList<PageEntry> pages, IEnumerable<string> ids) =>
        ResolveIds(pages, ids);

    /// <summary>Applies a colour plan; returns the changes made
    /// (for one coalesced undo step in the caller).</summary>
    public static List<ColourChange> ApplyColour(ColourPlan plan)
    {
        foreach (var change in plan.Changes)
            change.Entry.FillColor = change.After;
        return plan.Changes;
    }

    /// <summary>
    /// Builds duplicate pages (not yet inserted): each copy lands
    /// immediately after its source, carries a fresh stable id and
    /// deep-copied ink re-homed to the copy. Duplicating an original
    /// page keeps OriginalIndex (same source slide, same render and
    /// export) under a "dup:" id so identity never collides with
    /// the source page or another copy.
    /// </summary>
    public static List<DuplicateItem> BuildDuplicates(
        IReadOnlyList<PageEntry> pages, IReadOnlyList<Stroke> strokes,
        IEnumerable<int> indices)
    {
        var items = new List<DuplicateItem>();
        int insertedBefore = 0;
        foreach (int i in indices.Distinct().OrderBy(i => i))
        {
            if (i < 0 || i >= pages.Count) continue;
            var source = pages[i];
            var copy = source.Clone();
            copy.Id = source.IsBlank
                ? "blank:" + Guid.NewGuid().ToString("N")
                : source.IsImagePage
                    ? "img:" + Guid.NewGuid().ToString("N")
                    : "dup:" + Guid.NewGuid().ToString("N");
            int insertIndex = i + 1 + insertedBefore;
            var ink = PageSequence.StrokesFor(strokes, source)
                .Select(s =>
                {
                    var clone = s.Clone();
                    clone.PageId = copy.Id;
                    clone.Page = insertIndex;
                    return clone;
                }).ToList();
            items.Add(new DuplicateItem(i, insertIndex, copy, ink));
            insertedBefore++;
        }
        return items;
    }

    /// <summary>Export-selected subset: cloned pages in sequence
    /// order plus only their cloned ink, so a selected export can
    /// never leak unselected pages or strokes.</summary>
    public static (List<PageEntry> Pages, List<Stroke> Strokes) ExportSubset(
        IReadOnlyList<PageEntry> pages, IReadOnlyList<Stroke> strokes,
        IEnumerable<int> indices)
    {
        var wanted = indices.Where(i => i >= 0 && i < pages.Count)
                            .Distinct().OrderBy(i => i).ToList();
        var exportPages = wanted.Select(i => pages[i].Clone()).ToList();
        var ids = new HashSet<string>(exportPages.Select(p => p.Id),
                                      StringComparer.Ordinal);
        var exportStrokes = strokes
            .Where(s => ids.Contains(s.PageId))
            .Select(s => s.Clone()).ToList();
        return (exportPages, exportStrokes);
    }
}
