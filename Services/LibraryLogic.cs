using System.IO;

namespace AhsAnnotate.Services;

/// <summary>
/// Pure library/batch logic (no WPF): folder scanning for 500+ file imports,
/// de-duplication, and batch-export output naming. Headless-testable.
/// Only paths are handled here; document bytes are loaded one at a time by
/// the caller, never for the whole library at once.
/// </summary>
public static class LibraryLogic
{
    public static readonly string[] SupportedExtensions =
        { ".pdf", ".pptx", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };

    public static bool IsSupportedPath(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>
    /// All supported files in a folder, sorted by name. Recursive only when
    /// asked. Unreadable subfolders are skipped, never fatal.
    /// </summary>
    public static List<string> ScanFolder(string folder, bool recursive)
    {
        var results = new List<string>();
        if (!Directory.Exists(folder)) return results;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*.*", options))
                if (IsSupportedPath(file))
                    results.Add(Path.GetFullPath(file));
        }
        catch { /* partial results are still useful */ }
        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    /// <summary>
    /// Expands dropped/imported paths: files kept as-is, folders expanded.
    /// De-duplicated case-insensitively, order preserved.
    /// </summary>
    public static List<string> ExpandPaths(IEnumerable<string> paths, bool recursiveFolders,
        IEnumerable<string>? alreadyInLibrary = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (alreadyInLibrary != null)
            foreach (string p in alreadyInLibrary) seen.Add(Path.GetFullPath(p));

        var results = new List<string>();
        foreach (string path in paths)
        {
            if (Directory.Exists(path))
            {
                foreach (string file in ScanFolder(path, recursiveFolders))
                    if (seen.Add(file)) results.Add(file);
            }
            else if (File.Exists(path) && IsSupportedPath(path))
            {
                string full = Path.GetFullPath(path);
                if (seen.Add(full)) results.Add(full);
            }
        }
        return results;
    }

    /// <summary>
    /// Output path for batch export: &lt;name&gt;-annotated.pdf in the output
    /// folder, with -2, -3, ... suffixes on collision (existing files on disk
    /// or names already claimed in this batch).
    /// </summary>
    public static string BatchOutputPath(string outputFolder, string sourcePath, ISet<string> claimed)
    {
        string baseName = Path.GetFileNameWithoutExtension(sourcePath) + "-annotated";
        string candidate = Path.Combine(outputFolder, baseName + ".pdf");
        int n = 2;
        while (claimed.Contains(candidate) || File.Exists(candidate))
        {
            candidate = Path.Combine(outputFolder, $"{baseName}-{n}.pdf");
            n++;
        }
        claimed.Add(candidate);
        return candidate;
    }
}
