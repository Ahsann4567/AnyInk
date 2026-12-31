using System.IO;

namespace AhsAnnotate.Models;

/// <summary>
/// Batch open plan (post-v1.0.16 point 2): many files selected
/// or dropped open as consecutive tabs IN THE GIVEN ORDER.
/// Sequential loading (one document probed at a time, weak-PC
/// memory), one failure never stops the rest, progress +
/// cancel between files, and the FIRST successfully opened
/// file in the order becomes the active tab; the rest wait as
/// lazy tabs whose bytes load only when first shown.
/// Pure/WPF-free for LogicTests; lives in AnyInk.Platform.dll.
/// </summary>
public enum BatchItemAction { OpenTab, AlreadyOpen, Unsupported }

public readonly record struct BatchItem(
    string Path, BatchItemAction Action);

public static class BatchOpenLogic
{
    private static readonly string[] Supported =
    {
        ".pdf", ".pptx", ".png", ".jpg", ".jpeg", ".bmp",
        ".gif", ".webp", ".ink", ".ahsan", ".anyink", ".ahsa",
    };

    public static bool IsSupported(string path) =>
        Supported.Contains(
            Path.GetExtension(path).ToLowerInvariant());

    public static bool IsProject(string path) =>
        Path.GetExtension(path).ToLowerInvariant()
            is ".ink" or ".ahsan" or ".anyink" or ".ahsa";

    /// <summary>Plan preserving input order exactly. Duplicates
    /// inside one batch open once (later copies are AlreadyOpen);
    /// files already in a tab are not reopened. Unsupported
    /// files are reported, never silently dropped.</summary>
    public static List<BatchItem> Plan(
        IEnumerable<string> paths,
        IEnumerable<string> alreadyOpenPaths)
    {
        var open = new HashSet<string>(
            alreadyOpenPaths.Select(Normalize),
            StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        var items = new List<BatchItem>();
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string path = raw.Trim();
            string key = Normalize(path);
            if (!IsSupported(path))
                items.Add(new BatchItem(path,
                    BatchItemAction.Unsupported));
            else if (open.Contains(key) || !seen.Add(key))
                items.Add(new BatchItem(path,
                    BatchItemAction.AlreadyOpen));
            else
                items.Add(new BatchItem(path,
                    BatchItemAction.OpenTab));
        }
        return items;
    }

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path.Trim()); }
        catch { return path.Trim(); }
    }

    /// <summary>Index of the tab to activate: the first item in
    /// order that actually opened. -1 when none did (active tab
    /// then stays exactly as it was).</summary>
    public static int ActiveIndex(IReadOnlyList<bool> openedInOrder)
    {
        for (int i = 0; i < openedInOrder.Count; i++)
            if (openedInOrder[i]) return i;
        return -1;
    }

    public static string ProgressText(int done, int total,
                                      string fileName) =>
        total <= 1
            ? $"Opening {fileName}..."
            : $"Opening {done + 1} of {total}: {fileName}...";

    public static string SummaryText(int opened, int failed,
                                     int skipped, bool cancelled)
    {
        var parts = new List<string>();
        if (opened > 0) parts.Add($"{opened} opened");
        if (failed > 0) parts.Add($"{failed} could not open");
        if (skipped > 0) parts.Add($"{skipped} skipped");
        if (cancelled) parts.Add("cancelled");
        return parts.Count == 0
            ? "Nothing opened."
            : "Batch open: " + string.Join(", ", parts) + ".";
    }
}
