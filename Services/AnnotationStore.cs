using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>Loaded annotation state for one document: live page sequence + ink.</summary>
public sealed record LoadedAnnotations(List<PageEntry> Pages, List<Stroke> Strokes)
{
    public bool HasInk => Strokes.Count > 0;
}

/// <summary>
/// Autosaves annotations as JSON under %AppData%/AnyInk/annotations/
/// (migrated once from the pre-rename %AppData%/AhsAnnotate),
/// keyed by the identity (full path + size + last-write time) of the source
/// file, so reopening the same file restores its ink.
///
/// v0.3.0 format (Version 3) also stores the live page sequence when it
/// differs from the original (added blank pages / deleted original
/// pages) and strokes carry a stable PageId. v0.1/v0.2 files migrate
/// losslessly: strokes map from their legacy page index to that original
/// page's id, sequence defaults to the untouched original.
///
/// Writes are atomic (tmp file + move) and the previous good copy is kept as
/// a .bak sibling; Load falls back to .bak if the main JSON is corrupt, so a
/// crash or power cut mid-save cannot lose earlier annotation work.
/// </summary>
public static class AnnotationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private static string? _appDataDir;

    /// <summary>%AppData%/AnyInk. On first use after the rename, the
    /// old %AppData%/AhsAnnotate tree (autosaves, settings, session)
    /// is copied across once so nothing is lost; the old folder is
    /// left untouched as a fallback.</summary>
    public static string AppDataDir
    {
        get
        {
            if (_appDataDir != null) return _appDataDir;
            string root = Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(root, "AnyInk");
            // Assign before migrating: ErrorLog resolves AppDataDir,
            // so logging a migration failure must not re-enter here.
            _appDataDir = dir;
            try
            {
                string legacy = Path.Combine(root, "AhsAnnotate");
                if (!Directory.Exists(dir) && Directory.Exists(legacy))
                    CopyTree(legacy, dir);
            }
            catch (Exception ex)
            {
                // Migration is best-effort; fresh dir still works.
                ErrorLog.Append(ex, "AnnotationStore.AppDataMigration");
            }
            return dir;
        }
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
        {
            string dest = Path.Combine(to, Path.GetFileName(file));
            if (!File.Exists(dest)) File.Copy(file, dest);
        }
        foreach (string sub in Directory.GetDirectories(from))
            CopyTree(sub, Path.Combine(to, Path.GetFileName(sub)));
    }

    public static string AnnotationsDir => Path.Combine(AppDataDir, "annotations");

    public static string CacheDir => Path.Combine(AppDataDir, "cache");

    /// <summary>Folder holding added screenshot/image page PNGs for one
    /// document, beside its autosave JSON (bytes never bloat the JSON).</summary>
    public static string PageImagesDir(string sourcePath) =>
        PageImagesDir(AnnotationsDir, sourcePath);

    public static string PageImagesDir(string annotationsDir, string sourcePath) =>
        Path.Combine(annotationsDir, "page-images", FileIdentity(sourcePath));

    /// <summary>Stores an added image page's PNG bytes; returns the bare
    /// file name to persist on the PageEntry.</summary>
    public static string SavePageImage(string sourcePath, string pageId, byte[] pngBytes)
    {
        string dir = PageImagesDir(sourcePath);
        Directory.CreateDirectory(dir);
        string safeId = string.Concat(pageId.Where(c => char.IsLetterOrDigit(c) || c == '-'));
        string name = (safeId.Length > 0 ? safeId : Guid.NewGuid().ToString("N")) + ".png";
        string tmp = Path.Combine(dir, name + ".tmp");
        WriteBytesDurable(tmp, pngBytes);
        File.Move(tmp, Path.Combine(dir, name), overwrite: true);
        return name;
    }

    /// <summary>Writes bytes and flushes them to disk (fsync)
    /// before returning, so the atomic tmp+move/replace that
    /// follows can never rename a name whose contents a power cut
    /// then loses. Autosave/session writes only — never on the
    /// pen-input path.</summary>
    internal static void WriteBytesDurable(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Create,
            FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>UTF-8 (no BOM, same as File.WriteAllText) durable
    /// variant of <see cref="WriteBytesDurable"/>.</summary>
    internal static void WriteTextDurable(string path, string text) =>
        WriteBytesDurable(path, Encoding.UTF8.GetBytes(text));

    /// <summary>Full path of an added image page's PNG, or null.</summary>
    public static string? PageImagePath(string sourcePath, Models.PageEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ImageFile)) return null;
        try
        {
            return Path.Combine(PageImagesDir(sourcePath),
                Path.GetFileName(entry.ImageFile));
        }
        catch { return null; }
    }

    /// <summary>Stable identity hash for a file: path + length + last write time.</summary>
    public static string FileIdentity(string path)
    {
        var info = new FileInfo(path);
        // Synthetic documents (blank page) have a unique path whose
        // file need not exist: path-only identity, never throw.
        long len = info.Exists ? info.Length : 0;
        long ticks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
        string raw = $"{Path.GetFullPath(path).ToLowerInvariant()}|{len}|{ticks}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    public static string PathFor(string sourcePath) => PathFor(AnnotationsDir, sourcePath);

    public static string PathFor(string annotationsDir, string sourcePath) =>
        Path.Combine(annotationsDir, FileIdentity(sourcePath) + ".json");

    /// <summary>Legacy strokes-only load (kept for compatibility).</summary>
    public static List<Stroke> Load(string sourcePath) => Load(AnnotationsDir, sourcePath);

    public static List<Stroke> Load(string annotationsDir, string sourcePath) =>
        LoadDocument(annotationsDir, sourcePath,
            Array.Empty<(double, double)>()).Strokes;

    /// <summary>
    /// Loads page sequence + strokes for a document whose original page
    /// sizes are known. Missing/corrupt autosave yields the default
    /// sequence and no ink — never blocks opening the document.
    /// </summary>
    public static LoadedAnnotations LoadDocument(
        string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes) =>
        LoadDocument(AnnotationsDir, sourcePath, originalSizes);

    public static LoadedAnnotations LoadDocument(
        string annotationsDir, string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes)
    {
        string file;
        try { file = PathFor(annotationsDir, sourcePath); }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "AnnotationStore.LoadDocument:path");
            return Empty(originalSizes);
        }

        foreach (string candidate in new[] { file, file + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var loaded = ParseDocument(File.ReadAllText(candidate), originalSizes);
                if (loaded != null) return loaded;
                // File exists but does not parse: ink may be lost,
                // that is always worth a log line (not per-entry
                // badge checks — those stay silent in HasAnnotations).
                ErrorLog.Append(null,
                    "AnnotationStore.LoadDocument:unparseable " + candidate);
            }
            catch (Exception ex)
            {
                // Corrupt main copy: fall through to the .bak copy.
                ErrorLog.Append(ex, "AnnotationStore.LoadDocument");
            }
        }
        return Empty(originalSizes);
    }

    /// <summary>Like LoadDocument but reports whether an autosave
    /// actually parsed. Corrupt main+.bak must not override valid
    /// annotations embedded in a .ink project.</summary>
    public static bool TryLoadDocument(
        string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes,
        out LoadedAnnotations loaded)
    {
        loaded = Empty(originalSizes);
        string file;
        try { file = PathFor(sourcePath); }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "AnnotationStore.TryLoadDocument:path");
            return false;
        }
        foreach (string candidate in new[] { file, file + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var parsed = ParseDocument(File.ReadAllText(candidate), originalSizes);
                if (parsed != null) { loaded = parsed; return true; }
                ErrorLog.Append(null,
                    "AnnotationStore.TryLoadDocument:unparseable " + candidate);
            }
            catch (Exception ex)
            {
                ErrorLog.Append(ex, "AnnotationStore.TryLoadDocument");
            }
        }
        return false;
    }

    private static LoadedAnnotations Empty(
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes) =>
        new(PageSequence.Default(originalSizes), new List<Stroke>());

    /// <summary>
    /// Parses one autosave JSON payload (any version) into sequence + ink.
    /// Null when the payload is not a usable annotation document.
    /// </summary>
    public static LoadedAnnotations? ParseDocument(
        string? json,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var doc = JsonSerializer.Deserialize<AnnotationDocument>(json, JsonOptions);
            if (doc == null) return null;
            var strokes = Sanitize(doc.Strokes);
            PageSequence.AssignStrokePageIds(strokes);
            var pages = originalSizes.Count > 0
                ? PageSequence.Sanitize(doc.Pages, originalSizes)
                : new List<PageEntry>();
            return new LoadedAnnotations(pages, strokes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Drops null strokes/points and repairs null fields from hand-edited
    /// or partially-written JSON, so rendering can never null-reference.
    /// </summary>
    public static List<Stroke> Sanitize(IEnumerable<Stroke?>? strokes)
    {
        var clean = new List<Stroke>();
        if (strokes == null) return clean;
        foreach (var s in strokes)
        {
            if (s == null) continue;
            s.Color = string.IsNullOrWhiteSpace(s.Color) ? "#FFDC2626" : s.Color;
            s.PageId ??= "";
            var pts = s.Points;
            if (pts == null)
            {
                s.Points = new List<InkPoint>();
            }
            else
            {
                // Hot path: autosave/project saves hand Sanitize already
                // clean clones, so only rebuild the list when a null
                // point (hand-edited/partial JSON) really needs dropping
                // instead of copying every point again on each save.
                bool hasNull = false;
                for (int i = 0; i < pts.Count; i++)
                    if (pts[i] == null) { hasNull = true; break; }
                if (hasNull) s.Points = pts.Where(p => p != null).ToList();
            }
            clean.Add(s);
        }
        return clean;
    }

    /// <summary>
    /// Cheap badge check for the library list: true when an autosave exists
    /// and contains ink or a modified page sequence. Avoids deserialising
    /// 500 files.
    /// </summary>
    public static bool HasAnnotations(string sourcePath) => HasAnnotations(AnnotationsDir, sourcePath);

    /// <summary>True when an autosave file exists for this source at
    /// all — even an empty one (teacher deleted every stroke). Used
    /// for project files: an existing autosave is newer than the
    /// annotations embedded in the .ink and wins on reopen.</summary>
    public static bool HasAutosaveFile(string sourcePath)
    {
        try
        {
            string file = PathFor(sourcePath);
            return File.Exists(file) || File.Exists(file + ".bak");
        }
        catch { return false; }
    }

    public static bool HasAnnotations(string annotationsDir, string sourcePath)
    {
        try
        {
            string file = PathFor(annotationsDir, sourcePath);
            foreach (string candidate in new[] { file, file + ".bak" })
            {
                if (!File.Exists(candidate)) continue;
                // Our serializer writes ..."Strokes":[{...}] for non-empty
                // ink and "Pages":[{...}] only for a modified sequence.
                // Head only: badge check must not read whole ink JSON
                // for every library entry (audit M3).
                string text;
                using (var fs = File.OpenRead(candidate))
                {
                    var buf = new byte[Math.Min(65536, fs.Length)];
                    int read = fs.Read(buf, 0, buf.Length);
                    text = System.Text.Encoding.UTF8.GetString(buf, 0, read);
                }
                if (text.Contains("\"Strokes\":[{", StringComparison.Ordinal) ||
                    text.Contains("\"Pages\":[{", StringComparison.Ordinal))
                    return true;
                // Main autosave exists and is readable but empty:
                // ink was deleted; stale .bak must not resurrect badge.
                if (candidate == file && text.Contains("\"Strokes\"", StringComparison.Ordinal))
                    return false;
            }
        }
        catch { /* badge is best-effort */ }
        return false;
    }

    public static void Save(string sourcePath, IReadOnlyCollection<Stroke> strokes) =>
        Save(AnnotationsDir, sourcePath, strokes, pages: null, originalCount: 0);

    /// <summary>
    /// Saves ink + page sequence. The sequence is persisted only when it
    /// differs from the untouched original; each stroke's legacy Page is
    /// refreshed to its current sequence index for downgrade compatibility.
    /// </summary>
    public static bool Save(string sourcePath, IReadOnlyCollection<Stroke> strokes,
                            IReadOnlyList<PageEntry>? pages, int originalCount) =>
        Save(AnnotationsDir, sourcePath, strokes, pages, originalCount);

    public static bool Save(string annotationsDir, string sourcePath,
                            IReadOnlyCollection<Stroke> strokes,
                            IReadOnlyList<PageEntry>? pages, int originalCount)
    {
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(annotationsDir);
            var clean = Sanitize(strokes);
            if (pages != null)
            {
                var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < pages.Count; i++) indexById[pages[i].Id] = i;
                foreach (var s in clean)
                    if (!string.IsNullOrEmpty(s.PageId) &&
                        indexById.TryGetValue(s.PageId, out int idx))
                        s.Page = idx;
            }
            var doc = new AnnotationDocument
            {
                Version = 3,
                SourcePath = Path.GetFullPath(sourcePath),
                Pages = pages != null && PageSequence.IsModified(pages, originalCount)
                    ? pages.Select(p => p.Clone()).ToList()
                    : null,
                Strokes = clean
            };
            string file = PathFor(annotationsDir, sourcePath);
            tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            // Serialize straight to UTF-8 bytes: no string copy.
            WriteBytesDurable(tmp,
                JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions));
            // Atomic replace keeping previous good copy as .bak
            // (no whole-file copy: audit write amplification).
            if (File.Exists(file))
                File.Replace(tmp, file, file + ".bak");
            else
                File.Move(tmp, file);
            tmp = null;
            return true;
        }
        catch (Exception ex)
        {
            // Autosave is best-effort; never crash the app over it.
            // But a silently failing autosave loses ink, so log it.
            // Report failure so the worker path can fall back
            // in-process instead of claiming success.
            ErrorLog.Append(ex, "AnnotationStore.Save");
            return false;
        }
        finally
        {
            if (tmp != null)
                try { File.Delete(tmp); } catch { }
        }
    }
}

/// <summary>Persisted recent ink colours for the colour wheel popover.</summary>
public static class RecentColorsStore
{
    private static string FilePath => Path.Combine(AnnotationStore.AppDataDir, "recent-colors.json");

    public static List<string> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<string>();
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath));
            return ColorMath.PushRecent(list, color: "", cap: 12)
                .Where(c => c.Length > 0).ToList();
        }
        catch { return new List<string>(); }
    }

    public static void Save(IReadOnlyList<string> colors)
    {
        try
        {
            Directory.CreateDirectory(AnnotationStore.AppDataDir);
            string tmp = FilePath + ".tmp";
            AnnotationStore.WriteTextDurable(tmp, JsonSerializer.Serialize(colors));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* best-effort */ }
    }
}
