using System.IO;

namespace AhsAnnotate.Models;

/// <summary>The three sendable report files in %AppData%/AnyInk,
/// in one place so About, Settings and the log writers can never
/// disagree about a filename. Board ask (2026-12-26): all three
/// must be visible/openable directly, plus one button that opens
/// the AppData\AnyInk folder itself — no hunting through folders
/// to find the path.</summary>
public static class DiagnosticsFilesModule
{
    public sealed record Entry(string Key, string FileName,
                               string Label);

    public static readonly Entry[] Entries =
    {
        new("summary", "diagnostics-summary.txt",
            "Diagnostics summary"),
        new("diagnostics", "diagnostics.log",
            "Diagnostics log"),
        new("error", "error.log", "Error log"),
    };

    public static Entry? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        foreach (var e in Entries)
            if (string.Equals(e.Key, key.Trim(),
                    StringComparison.OrdinalIgnoreCase))
                return e;
        return null;
    }

    /// <summary>Full path of one report file inside the app-data
    /// folder, or null for an unknown key (never guess a file).</summary>
    public static string? PathFor(string appDataDir, string? key)
    {
        var entry = Find(key);
        if (entry == null || string.IsNullOrWhiteSpace(appDataDir))
            return null;
        return Path.Combine(appDataDir, entry.FileName);
    }

    /// <summary>Explorer argument that opens the folder itself
    /// (quoted: the path contains spaces on many PCs).</summary>
    public static string ExplorerFolderArgs(string appDataDir) =>
        "\"" + appDataDir.TrimEnd('\\', '/') + "\"";

    /// <summary>Written only when the file does not exist yet, so
    /// the button always opens something real instead of failing;
    /// an existing log is never overwritten.</summary>
    public static string PlaceholderText(string? key) =>
        Find(key) is { } e
            ? $"AnyInk {e.Label.ToLowerInvariant()}\n" +
              "(no data yet — use AnyInk, then open this again)\n"
            : "";
}
