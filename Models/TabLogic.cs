namespace AhsAnnotate.Models;

/// <summary>
/// Pure document-tab logic (no WPF, headless-testable): tab identity
/// de-duplication (opening an already-open document activates its tab
/// instead of opening a second copy), which tab becomes active when
/// one closes, and tab titles.
/// </summary>
public static class TabLogic
{
    /// <summary>Identity key for a tab: the full source path,
    /// case-insensitive (Windows paths). Project (.ink) tabs key on
    /// the project path, library tabs on the document path, so the
    /// same PDF opened directly and via a project are two tabs with
    /// independent ink — deliberately.</summary>
    public static string KeyFor(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return System.IO.Path.GetFullPath(path.Trim())
                     .ToLowerInvariant(); }
        catch { return path.Trim().ToLowerInvariant(); }
    }

    /// <summary>Index of the tab already showing <paramref name="path"/>,
    /// or -1 when it is not open yet.</summary>
    public static int FindTab(IReadOnlyList<string> tabKeys, string? path)
    {
        string key = KeyFor(path);
        if (key.Length == 0) return -1;
        for (int i = 0; i < tabKeys.Count; i++)
            if (string.Equals(tabKeys[i], key, StringComparison.Ordinal))
                return i;
        return -1;
    }

    /// <summary>
    /// Active index after closing the tab at <paramref name="closedIndex"/>
    /// from <paramref name="countBefore"/> tabs: the tab that slides
    /// into its place, or the new last tab when the last one closed.
    /// -1 when no tabs remain (start screen). Closing a background tab
    /// keeps the active tab active (its index shifts if needed).
    /// </summary>
    public static int ActiveAfterClose(int closedIndex, int activeIndex,
                                       int countBefore)
    {
        int remaining = countBefore - 1;
        if (remaining <= 0) return -1;
        if (closedIndex != activeIndex)
            return activeIndex > closedIndex ? activeIndex - 1 : activeIndex;
        return Math.Clamp(closedIndex, 0, remaining - 1);
    }

    /// <summary>
    /// Index after stepping <paramref name="direction"/> tabs from
    /// <paramref name="currentIndex"/> among <paramref name="count"/>
    /// tabs, wrapping around both ends: next past the last tab lands
    /// on the first, prev before the first lands on the last (the
    /// fullscreen ⏪/⏩ tab buttons and Ctrl+Tab share this).
    /// -1 when there are no tabs.
    /// </summary>
    public static int WrapIndex(int currentIndex, int direction, int count)
    {
        if (count <= 0) return -1;
        int next = (currentIndex + direction) % count;
        return next < 0 ? next + count : next;
    }

    /// <summary>Short tab title: file name without extension, capped so
    /// many tabs stay readable; project tabs get a ◆ marker.</summary>
    public static string TitleFor(string? displayName, bool isProject,
                                  int maxChars = 26)
    {
        string name = string.IsNullOrWhiteSpace(displayName)
            ? "Document" : displayName.Trim();
        string noExt = System.IO.Path.GetFileNameWithoutExtension(name);
        if (!string.IsNullOrWhiteSpace(noExt)) name = noExt;
        if (name.Length > maxChars)
            name = name[..Math.Max(1, maxChars - 1)].TrimEnd() + "…";
        return isProject ? "◆ " + name : name;
    }
}
