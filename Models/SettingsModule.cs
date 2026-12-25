namespace AhsAnnotate.Models;

/// <summary>Settings navigation/search rules (pure, no WPF).
/// Every category rail button maps to one section; search matches
/// row keywords so a teacher can type "dark", "pdf" or "thumb"
/// and land on the right control.</summary>
public static class SettingsModule
{
    public static readonly string[] Categories =
    {
        "General", "Pen", "Performance", "Display", "Saving",
        "Diagnostics",
    };

    public static bool IsCategory(string? tag) =>
        tag != null && Categories.Contains(tag);

    /// <summary>Empty query matches everything. Otherwise every
    /// word of the query must appear in the row keywords
    /// (case-insensitive), so "set pc" finds Set-for-this-PC.</summary>
    public static bool Matches(string? query, string? keywords)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        if (string.IsNullOrWhiteSpace(keywords)) return false;
        string hay = keywords.ToLowerInvariant();
        foreach (string word in query.ToLowerInvariant()
                     .Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!hay.Contains(word)) return false;
        return true;
    }
}
