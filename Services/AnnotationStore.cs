using System.Collections.Concurrent;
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
    // PR3 EXP-H4 cheap screen: files we verified this session
    // (path -> length+mtime) skip the full parse on later saves.
    private static readonly ConcurrentDictionary<string, (long Len, long Mtime)>
        VerifiedAutosaves = new();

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

    /// <summary>Resilient autosave locations, in order: the primary
    /// roaming AppData folder, then LocalAppData, then Temp. If the
    /// primary is locked, permission-denied or its disk is full, the
    /// same snapshot lands in a fallback and load picks the newest
    /// copy — annotation must practically never fail to save.
    /// A non-default (test/custom) dir falls back to a sibling so
    /// tests never touch the real AppData.</summary>
    public static IReadOnlyList<string> CandidateDirs(string annotationsDir)
    {
        var dirs = new List<string> { annotationsDir };
        try
        {
            if (string.Equals(Path.GetFullPath(annotationsDir),
                    Path.GetFullPath(AnnotationsDir),
                    StringComparison.OrdinalIgnoreCase))
            {
                string local = Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(local))
                    dirs.Add(Path.Combine(local, "AnyInk", "annotations"));
                dirs.Add(Path.Combine(Path.GetTempPath(), "AnyInk", "annotations"));
            }
            else
            {
                dirs.Add(annotationsDir.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar) + "-fallback");
            }
        }
        catch { /* primary alone still works */ }
        return dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Backoff before retry attempt n (1-based retry):
    /// quick for transient locks (antivirus/OneDrive), then slower.</summary>
    public static int RetryDelayMs(int retry) => retry switch
    {
        <= 0 => 0,
        1 => 150,
        2 => 400,
        3 => 900,
        _ => Math.Min(30000, 2000 * (1 << Math.Min(4, retry - 4))),
    };

    /// <summary>True for disk-full / quota errors (Win32 112/39).</summary>
    public static bool IsDiskFull(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            int code = e.HResult & 0xFFFF;
            if (e is IOException && (code == 112 || code == 39))
                return true;
            if (e.Message.Contains("not enough space",
                    StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("disk full",
                    StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string HashHex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>All candidate files for a document across locations:
    /// main, .bak, and a journal-referenced tmp whose hash verifies
    /// (a crash between tmp write and atomic replace).</summary>
    private static List<string> CandidateFiles(
        string annotationsDir, string sourcePath)
    {
        var files = new List<string>();
        foreach (string dir in CandidateDirs(annotationsDir))
        {
            string file;
            try { file = PathFor(dir, sourcePath); }
            catch { continue; }
            files.Add(file);
            files.Add(file + ".bak");
            string stable = StablePathFor(dir, sourcePath);
            if (!string.Equals(stable, file,
                    StringComparison.OrdinalIgnoreCase))
            {
                files.Add(stable);
                files.Add(stable + ".bak");
            }
            try
            {
                string journal = file + ".journal";
                if (!File.Exists(journal)) continue;
                string[] parts = File.ReadAllText(journal).Trim().Split('|');
                if (parts.Length < 2) continue;
                string tmp = Path.Combine(dir, Path.GetFileName(parts[0]));
                if (File.Exists(tmp) &&
                    HashHex(File.ReadAllBytes(tmp)) == parts[1])
                    files.Add(tmp);
            }
            catch { /* journal is best-effort recovery */ }
        }
        if (!files.Any(File.Exists))
        {
            // Recovery: file touched/copied before stable identity
            // existed -> old hash differs. Find by stored SourcePath.
            foreach (string dir in CandidateDirs(annotationsDir))
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    string wanted = Path.GetFullPath(sourcePath);
                    foreach (string f in Directory.GetFiles(dir, "*.json"))
                    {
                        try
                        {
                            if (new FileInfo(f).Length > 64 * 1024 * 1024)
                                continue;
                            var doc = JsonSerializer.Deserialize<AnnotationDocument>(
                                File.ReadAllText(f), JsonOptions);
                            if (doc != null && string.Equals(
                                    doc.SourcePath, wanted,
                                    StringComparison.OrdinalIgnoreCase))
                                files.Add(f);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        return files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Folder holding added screenshot/image page PNGs for one
    /// document, beside its autosave JSON (bytes never bloat the JSON).</summary>
    public static string PageImagesDir(string sourcePath) =>
        PageImagesDir(AnnotationsDir, sourcePath);

    public static string PageImagesDir(string annotationsDir, string sourcePath) =>
        Path.Combine(annotationsDir, "page-images", PathIdentity(sourcePath));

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
            string name = Path.GetFileName(entry.ImageFile);
            string path = Path.Combine(PageImagesDir(sourcePath), name);
            if (File.Exists(path)) return path;
            // Legacy identity folders (pre stable path identity):
            // find the uniquely-named image and migrate it across.
            string root = Path.Combine(AnnotationsDir, "page-images");
            if (Directory.Exists(root))
            {
                foreach (string dir in Directory.GetDirectories(root))
                {
                    string candidate = Path.Combine(dir, name);
                    if (!File.Exists(candidate)) continue;
                    try
                    {
                        Directory.CreateDirectory(
                            PageImagesDir(sourcePath));
                        File.Copy(candidate, path, overwrite: true);
                        return path;
                    }
                    catch { return candidate; }
                }
            }
            return path;
        }
        catch { return null; }
    }

    /// <summary>Find a stored image PNG by bare file name in any
    /// document's page-images folder (image annotations carry only
    /// the name; names are GUIDs, so the match is unique).</summary>
    public static string? FindImageFile(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try
        {
            string file = Path.GetFileName(name);
            string root = Path.Combine(AnnotationsDir, "page-images");
            if (!Directory.Exists(root)) return null;
            foreach (string dir in Directory.GetDirectories(root))
            {
                string candidate = Path.Combine(dir, file);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return null;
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

    /// <summary>Stable path-only identity: survives touch/copy/
    /// project re-save (length+mtime identity orphaned ink and
    /// screenshot pages whenever the file changed).</summary>
    public static string PathIdentity(string path)
    {
        string raw = "path|" + Path.GetFullPath(path).ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    public static string StablePathFor(string annotationsDir, string sourcePath) =>
        Path.Combine(annotationsDir, PathIdentity(sourcePath) + ".json");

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
        var best = LoadNewest(annotationsDir, sourcePath, originalSizes);
        return best ?? Empty(originalSizes);
    }

    /// <summary>Newest parseable autosave across primary, .bak,
    /// journal tmp and fallback locations. Newest is by the
    /// snapshot's SavedUtcTicks (file mtime for old files), so an
    /// empty newest save (ink deleted) beats older ink elsewhere.</summary>
    private static LoadedAnnotations? LoadNewest(
        string annotationsDir, string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes)
    {
        LoadedAnnotations? best = null;
        long bestScore = long.MinValue;
        List<string> candidates;
        try { candidates = CandidateFiles(annotationsDir, sourcePath); }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "AnnotationStore.LoadNewest:path");
            return null;
        }
        foreach (string candidate in candidates)
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                string json = File.ReadAllText(candidate);
                var loaded = ParseDocument(json, originalSizes,
                    out long savedTicks);
                if (loaded == null)
                {
                    ErrorLog.Append(null,
                        "AnnotationStore.LoadNewest:unparseable " + candidate);
                    continue;
                }
                long fileTicks =
                    File.GetLastWriteTimeUtc(candidate).Ticks;
                long nowTicks = DateTime.UtcNow.Ticks;
                long score = savedTicks > 0
                    ? Math.Min(savedTicks,
                        Math.Max(fileTicks, nowTicks))
                    : fileTicks;
                if (score > bestScore) { bestScore = score; best = loaded; }
            }
            catch (Exception ex)
            {
                ErrorLog.Append(ex, "AnnotationStore.LoadNewest");
            }
        }
        return best;
    }

    /// <summary>Like LoadDocument but reports whether an autosave
    /// actually parsed. Corrupt main+.bak must not override valid
    /// annotations embedded in a .ink project.</summary>
    public static bool TryLoadDocument(
        string sourcePath,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes,
        out LoadedAnnotations loaded)
    {
        var best = LoadNewest(AnnotationsDir, sourcePath, originalSizes);
        loaded = best ?? Empty(originalSizes);
        return best != null;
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
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes) =>
        ParseDocument(json, originalSizes, out _);

    public static LoadedAnnotations? ParseDocument(
        string? json,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes,
        out long savedUtcTicks)
    {
        savedUtcTicks = 0;
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var doc = JsonSerializer.Deserialize<AnnotationDocument>(json, JsonOptions);
            if (doc == null) return null;
            savedUtcTicks = doc.SavedUtcTicks;
            var strokes = Sanitize(doc.Strokes);
            // EXP-H3: pass the strokes into the page-sequence
            // sanitize so a rewritten page id (stale GUID ->
            // "orig:N") remaps Stroke.PageId with it; a stroke
            // left pointing at the old id would be silently
            // dropped from export by StrokesFor.
            var pages = originalSizes.Count > 0
                ? PageSequence.Sanitize(doc.Pages, originalSizes, strokes)
                : new List<PageEntry>();
            PageSequence.AssignStrokePageIds(strokes);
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
            s.TableRowPositions ??= new List<double>();
            s.TableColPositions ??= new List<double>();
            s.TableRowPositions = s.TableRowPositions
                .Where(double.IsFinite).Select(v => Math.Clamp(v, 0, 1)).ToList();
            s.TableColPositions = s.TableColPositions
                .Where(double.IsFinite).Select(v => Math.Clamp(v, 0, 1)).ToList();
            if (!Enum.IsDefined(s.Kind)) s.Kind = ShapeKind.Freehand;
            if (!Enum.IsDefined(s.Pen)) s.Pen = PenType.Fountain;
            if (!Enum.IsDefined(s.Stamp)) s.Stamp = StampKind.Star;
            s.Width = double.IsFinite(s.Width)
                ? Math.Clamp(s.Width, 0.1, 200) : 3;
            s.Opacity = double.IsFinite(s.Opacity)
                ? Math.Clamp(s.Opacity, 0, 1) : 1;
            s.TextSize = double.IsFinite(s.TextSize)
                ? Math.Clamp(s.TextSize, 6, 200) : 28;
            s.TableRows = Math.Clamp(s.TableRows, 1, 50);
            s.TableCols = Math.Clamp(s.TableCols, 1, 50);
            if (s.Text is { Length: > 10000 })
                s.Text = s.Text[..10000];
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
                {
                    if (pts[i] == null) { hasNull = true; continue; }
                    var pt = pts[i];
                    pt.X = double.IsFinite(pt.X)
                        ? Math.Clamp(pt.X, -100000, 100000) : 0;
                    pt.Y = double.IsFinite(pt.Y)
                        ? Math.Clamp(pt.Y, -100000, 100000) : 0;
                    pt.P = double.IsFinite(pt.P)
                        ? Math.Clamp(pt.P, 0, 1) : 0.5;
                }
                if (hasNull) s.Points = pts.Where(p => p != null).ToList();
                if (s.Points.Count > 200000)
                    s.Points = s.Points.Take(200000).ToList();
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
            return CandidateFiles(AnnotationsDir, sourcePath)
                .Any(File.Exists);
        }
        catch { return false; }
    }

    public static bool HasAnnotations(string annotationsDir, string sourcePath)
    {
        try
        {
            // Newest existing candidate only: a stale fallback/.bak
            // must not resurrect a badge after ink was deleted.
            string? newest = CandidateFiles(annotationsDir, sourcePath)
                .Where(File.Exists)
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .FirstOrDefault();
            if (newest == null) return false;
            using var fs = File.OpenRead(newest);
            var buf = new byte[Math.Min(65536, fs.Length)];
            int read = fs.Read(buf, 0, buf.Length);
            string text = Encoding.UTF8.GetString(buf, 0, read);
            return text.Contains("\"Strokes\":[{", StringComparison.Ordinal) ||
                   text.Contains("\"Pages\":[{", StringComparison.Ordinal);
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
        byte[] payload;
        try
        {
            var clean = Sanitize(strokes);
            if (pages != null)
            {
                var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < pages.Count; i++) indexById[pages[i].Id] = i;
                foreach (var st in clean)
                    if (!string.IsNullOrEmpty(st.PageId) &&
                        indexById.TryGetValue(st.PageId, out int idx))
                        st.Page = idx;
            }
            var doc = new AnnotationDocument
            {
                Version = 3,
                SourcePath = Path.GetFullPath(sourcePath),
                Pages = pages != null && PageSequence.IsModified(pages, originalCount)
                    ? pages.Select(pg => pg.Clone()).ToList()
                    : null,
                Strokes = clean,
                SavedUtcTicks = DateTime.UtcNow.Ticks,
            };
            payload = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "AnnotationStore.Save:serialize");
            return false;
        }

        // Resilient write: each location gets retries with backoff
        // (transient antivirus/OneDrive locks), a journal before the
        // atomic replace (crash recovery), verify-after-write by
        // hash, and disk-full cleanup + fallback locations. Success
        // in ANY location is a real save; load picks the newest.
        Exception? last = null;
        foreach (string dir in CandidateDirs(annotationsDir))
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0)
                    Thread.Sleep(RetryDelayMs(attempt));
                try
                {
                    if (TrySaveToDir(dir, sourcePath, payload))
                        return true;
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (IsDiskFull(ex)) CleanupForDiskFull(dir);
                }
            }
        }
        if (last != null) ErrorLog.Append(last, "AnnotationStore.Save");
        return false;
    }

    /// <summary>One atomic, journalled, verified write into a dir.
    /// Throws on failure so the caller can retry/fall back.</summary>
    private static bool TrySaveToDir(
        string dir, string sourcePath, byte[] payload)
    {
        // Dual-write stable path identity + legacy identity so a
        // touched/re-saved file never orphans its ink, and older
        // builds still find it. Success needs the stable copy;
        // legacy is best-effort.
        bool stableOk = TrySaveFile(
            dir, StablePathFor(dir, sourcePath), payload);
        try { TrySaveFile(dir, PathFor(dir, sourcePath), payload); }
        catch { }
        return stableOk;
    }

    private static bool TrySaveFile(
        string dir, string file, byte[] payload)
    {
        Directory.CreateDirectory(dir);
        string tmpName = Path.GetFileName(file) + "." +
            Guid.NewGuid().ToString("N") + ".tmp";
        string tmp = Path.Combine(dir, tmpName);
        string journal = file + ".journal";
        try
        {
            WriteBytesDurable(tmp, payload);
            // Journal first (durable): if power dies before the
            // replace, load recovers this exact tmp by hash.
            WriteTextDurable(journal,
                tmpName + "|" + HashHex(payload) + "|" +
                DateTime.UtcNow.Ticks);
            try
            {
                if (!File.Exists(file))
                    File.Move(tmp, file);
                else if (ExistingAutosaveParses(file))
                    File.Replace(tmp, file, file + ".bak");
                else
                    // EXP-H4: the main file on disk is corrupt /
                    // unparseable, so its .bak may hold the last
                    // good copy (recovered from it on load). Do NOT
                    // let File.Replace overwrite .bak with the
                    // corrupt main — land this (hash-verified below)
                    // snapshot with a plain move instead, leaving
                    // .bak untouched. Once this save verifies, the
                    // next save sees a usable main and resumes the
                    // normal Replace-to-.bak rotation.
                    File.Move(tmp, file, overwrite: true);
            }
            catch
            {
                // .bak locked etc.: overwrite move still lands the
                // new snapshot (previous copy is the only loss).
                if (File.Exists(tmp))
                    File.Move(tmp, file, overwrite: true);
                else throw;
            }
            // Verify after write: what is on disk must hash to the
            // payload, otherwise this location did not save.
            byte[] onDisk = File.ReadAllBytes(file);
            if (HashHex(onDisk) != HashHex(payload))
                throw new IOException("autosave verify mismatch: " + file);
            var verified = new FileInfo(file);
            VerifiedAutosaves[file] =
                (verified.Length, verified.LastWriteTimeUtc.Ticks);
            try { File.Delete(journal); } catch { }
            return true;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>True when the autosave file on disk parses as an
    /// annotation document (valid JSON, non-null strokes list).
    /// Used by TrySaveFile (EXP-H4): a file that fails this check
    /// is the corrupt main whose .bak must not be overwritten
    /// with it. A JSON that parses but carries garbage pages is
    /// still "usable" here — Sanitize repairs those on load — so
    /// this is a corruption screen, not a full validation.</summary>
    private static bool ExistingAutosaveParses(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (VerifiedAutosaves.TryGetValue(file, out var seen)
                && seen.Len == info.Length
                && seen.Mtime == info.LastWriteTimeUtc.Ticks)
                return true; // unchanged since our verified save
            string json = File.ReadAllText(file);
            var doc = JsonSerializer.Deserialize<AnnotationDocument>(json, JsonOptions);
            return doc != null && doc.Strokes != null;
        }
        catch { return false; }
    }

    /// <summary>Disk-full relief: stale tmp/journal files and the
    /// regenerable PPTX cache go first, never autosaves.</summary>
    private static void CleanupForDiskFull(string dir)
    {
        try
        {
            foreach (string f in Directory.GetFiles(dir, "*.tmp"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(f) <
                        DateTime.UtcNow.AddHours(-1))
                        File.Delete(f);
                }
                catch { }
            }
        }
        catch { }
        try
        {
            if (!Directory.Exists(CacheDir)) return;
            // Only AnyInk's own PPTX cache files (audit fix):
            // anything else in the directory is not ours.
            foreach (string f in Directory.GetFiles(CacheDir)
                         .Where(f => Models.CacheCleanupLogic
                             .IsPptxCacheFileName(f))
                         .OrderBy(File.GetLastWriteTimeUtc))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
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
