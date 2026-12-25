using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>Manifest inside a .ink project file (manifest.json).</summary>
public sealed class ProjectManifest
{
    public string Format { get; set; } = ProjectFile.FormatName;
    public int Version { get; set; } = ProjectFile.CurrentVersion;
    public string AppVersion { get; set; } = "";
    public string CreatedUtc { get; set; } = "";
    /// <summary>Name shown in the tab/title (original document name).</summary>
    public string DisplayName { get; set; } = "";
    /// <summary>Original source file name (informational only; the
    /// document bytes are embedded, the path is never required).</summary>
    public string SourceName { get; set; } = "";
    /// <summary>"pdf" or "image".</summary>
    public string SourceKind { get; set; } = "pdf";
    /// <summary>Extension of the embedded source document. Only the
    /// allowlisted document/image extensions ever load (see
    /// <see cref="ProjectFile.IsAllowedSourceExtension"/>); anything
    /// else (".exe", a path, ...) marks the file as damaged.</summary>
    public string SourceExtension { get; set; } = ".pdf";
    public int CurrentPage { get; set; }
    /// <summary>Saved view (zoom + pan) so reopening lands exactly
    /// where the teacher left off. 0 scale = fit width on open.</summary>
    public double ViewScale { get; set; }
    public double ViewOffsetX { get; set; }
    public double ViewOffsetY { get; set; }
}

/// <summary>Everything needed to write or rebuild one project.</summary>
public sealed class ProjectData
{
    public required ProjectManifest Manifest { get; init; }
    /// <summary>Embedded source document bytes (PDF or image).</summary>
    public required byte[] DocumentBytes { get; init; }
    /// <summary>Live page sequence (always the full sequence).</summary>
    public required List<PageEntry> Pages { get; init; }
    public required List<Stroke> Strokes { get; init; }
    /// <summary>Added image-page PNGs by bare file name.</summary>
    public Dictionary<string, byte[]> PageImages { get; init; } = new();
    /// <summary>Non-fatal problems found while saving/loading (e.g. a
    /// page image whose file was missing).</summary>
    public List<string> Warnings { get; init; } = new();
}

/// <summary>
/// Raw/editable project file (.ink): a zip holding the embedded
/// source document, the full annotation model (page sequence + ink
/// as JSON, same shape as the autosave), added page images and a
/// manifest. Opening it on another PC restores the document with
/// fully re-editable annotations; exporting the annotated PDF works
/// exactly as for the original file. Pure IO (no WPF) so the
/// save/load round-trip is headless-testable.
///
/// Layout:
///   manifest.json        format/version/name/current page/view
///   document.pdf|.image  embedded source bytes
///   annotations.json     AnnotationDocument (pages + strokes)
///   page-images/&lt;name&gt;.png  added screenshot/image pages
/// Writes are atomic (tmp file + move) like the autosave.
///
/// Loading treats the file as untrusted (projects travel between
/// PCs): zip entry count, per-entry size and total uncompressed
/// size are capped (zip-bomb guard), the manifest version must be
/// at least 1, and SourceKind/SourceExtension are allowlisted.
/// Caps are far above any real project (a 70 MB textbook PDF with
/// hundreds of screenshot pages fits easily) so legitimate files
/// are unaffected. Corrupt files fail with one plain, friendly
/// message instead of raw zip internals.
/// </summary>
public static class ProjectFile
{
    /// <summary>Project extension: short .ink, matching AnyInk.</summary>
    public const string Extension = ".ink";
    /// <summary>Previous project extension; still opens.</summary>
    public const string LegacyExtension = ".AhsAn";
    /// <summary>Earlier project extension; still opens.</summary>
    public const string OlderLegacyExtension = ".anyink";
    /// <summary>Original pre-rename project extension; still opens.</summary>
    public const string OldestLegacyExtension = ".ahsa";
    public const string FormatName = "AnyInk.Project";
    /// <summary>Manifest format written before the rename; loads.</summary>
    public const string LegacyFormatName = "AhsAnnotate.Project";
    public const int CurrentVersion = 1;

    // Zip-bomb caps (uncompressed sizes). Generous on purpose:
    // they exist to stop a crafted file exhausting memory/disk,
    // not to constrain real lessons.
    public const int MaxEntries = 4096;
    public const long MaxEntryBytes = 1024L * 1024 * 1024;          // 1 GiB
    public const long MaxTotalUncompressedBytes = 2L * 1024 * 1024 * 1024; // 2 GiB
    public const long MaxManifestBytes = 1024L * 1024;              // 1 MiB
    public const long MaxAnnotationsBytes = 256L * 1024 * 1024;     // 256 MiB
    public const long MaxDocumentBytes = MaxEntryBytes;             // 1 GiB
    public const long MaxPageImageBytes = 128L * 1024 * 1024;       // 128 MiB

    /// <summary>One friendly message for every corrupt/not-a-project
    /// failure, so the dialog never shows zip internals.</summary>
    public const string CorruptMessage =
        "This project file is damaged or is not an AnyInk project (.ink), " +
        "so it cannot be opened. ফাইলটি নষ্ট বা AnyInk project নয়।";

    private const string ManifestEntry = "manifest.json";
    private const string AnnotationsEntry = "annotations.json";
    private const string PageImagesPrefix = "page-images/";

    /// <summary>Extensions an embedded source document may claim:
    /// PDF plus the image formats the app itself opens (mirrors
    /// DocumentService.ImageExtensions, duplicated here so this
    /// file stays WPF-free for the cross edition / logic tests).
    /// Kind/extension mismatch is tolerated on load because the
    /// cross edition saves image projects with the default ".pdf";
    /// the extension is informational and never used as a path.</summary>
    private static readonly HashSet<string> AllowedSourceExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };

    private static readonly JsonSerializerOptions JsonOptions =
        new() { WriteIndented = true };

    /// <summary>Our own already-friendly load failures; distinguishes
    /// them from raw zip InvalidDataExceptions worth rewording.
    /// Converted to InvalidDataException at the Load boundary
    /// (InvalidDataException itself is sealed).</summary>
    private sealed class ProjectFormatException(string message, Exception? inner = null)
        : Exception(message, inner);

    public static bool IsProjectPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return string.Equals(ext, Extension, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, LegacyExtension, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, OlderLegacyExtension, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, OldestLegacyExtension, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedSourceExtension(string? extension) =>
        !string.IsNullOrWhiteSpace(extension) &&
        AllowedSourceExtensions.Contains(extension.Trim());

    /// <summary>Lower-cased allowlisted extension, or the kind's
    /// default when missing/invalid. Used on save (never lose a
    /// teacher's work over metadata) and to normalise on load.</summary>
    public static string NormalizeSourceExtension(string? sourceKind, string? extension)
    {
        string ext = (extension ?? "").Trim().ToLowerInvariant();
        if (AllowedSourceExtensions.Contains(ext)) return ext;
        return NormalizeSourceKind(sourceKind) == "image" ? ".png" : ".pdf";
    }

    /// <summary>"pdf"/"image" (trimmed, lower-cased); empty means
    /// "pdf" as before, anything else is returned as-is so the
    /// loader can reject it.</summary>
    public static string NormalizeSourceKind(string? sourceKind)
    {
        string kind = (sourceKind ?? "").Trim().ToLowerInvariant();
        return kind.Length == 0 ? "pdf" : kind;
    }

    private static string DocumentEntry(ProjectManifest manifest) =>
        NormalizeSourceKind(manifest.SourceKind) == "image"
            ? "document.image" : "document.pdf";

    /// <summary>Serialises annotations exactly as stored in the zip:
    /// full page sequence always (unlike autosave, which omits an
    /// untouched sequence), strokes with stable PageIds.</summary>
    public static string SerializeAnnotations(
        IReadOnlyList<PageEntry> pages, IReadOnlyCollection<Stroke> strokes,
        string sourceName)
    {
        var clean = AnnotationStore.Sanitize(strokes);
        var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < pages.Count; i++) indexById[pages[i].Id] = i;
        foreach (var s in clean)
        {
            if (string.IsNullOrWhiteSpace(s.PageId) &&
                s.Page >= 0 && s.Page < pages.Count)
                s.PageId = pages[s.Page].Id;
            if (!string.IsNullOrEmpty(s.PageId) &&
                indexById.TryGetValue(s.PageId, out int idx))
                s.Page = idx;
        }
        var doc = new AnnotationDocument
        {
            Version = 3,
            SourcePath = sourceName,
            Pages = pages.Select(p => p.Clone()).ToList(),
            Strokes = clean
        };
        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static void Save(string path, ProjectData data)
    {
        string full = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(full) ?? ".";
        Directory.CreateDirectory(dir);
        string tmp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(tmp))
            {
              using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
              {
                data.Manifest.Format = FormatName;
                data.Manifest.Version = CurrentVersion;
                // Never write metadata our own loader would reject.
                data.Manifest.SourceKind =
                    NormalizeSourceKind(data.Manifest.SourceKind) == "image"
                        ? "image" : "pdf";
                data.Manifest.SourceExtension = NormalizeSourceExtension(
                    data.Manifest.SourceKind, data.Manifest.SourceExtension);
                if (string.IsNullOrWhiteSpace(data.Manifest.CreatedUtc))
                    data.Manifest.CreatedUtc = DateTime.UtcNow.ToString("O");
                WriteEntry(zip, ManifestEntry,
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(data.Manifest, JsonOptions)));
                WriteEntry(zip, DocumentEntry(data.Manifest),
                    data.DocumentBytes);
                WriteEntry(zip, AnnotationsEntry,
                    Encoding.UTF8.GetBytes(SerializeAnnotations(
                        data.Pages, data.Strokes,
                        data.Manifest.SourceName)));
                foreach (var (name, bytes) in data.PageImages)
                {
                    string bare = Path.GetFileName(name);
                    if (bare.Length == 0 || bytes.Length == 0) continue;
                    WriteEntry(zip, PageImagesPrefix + bare, bytes);
                }
              }
              stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] bytes)
    {
        // PDFs/PNGs are already compressed: storing avoids burning CPU
        // re-compressing them on every save (fast save on the board PC).
        var level = name.EndsWith(".json", StringComparison.Ordinal)
            ? CompressionLevel.Optimal
            : CompressionLevel.NoCompression;
        var entry = zip.CreateEntry(name, level);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Loads a project. Throws InvalidDataException with a plain
    /// message when the file is not an AnyInk project, is damaged,
    /// is implausibly large, or is from a newer format version.
    /// Page sequence/ink are sanitised against the embedded
    /// document's original page sizes, exactly like an autosave load.
    /// </summary>
    public static ProjectData Load(
        string path,
        IReadOnlyList<(double WidthPt, double HeightPt)> originalSizes) =>
        Load(path, (_, _) => originalSizes);

    /// <summary>Single-pass load: <paramref name="sizesFor"/> is called
    /// with the manifest + embedded document bytes once they are read,
    /// so the caller can open the document and report its original
    /// page sizes before annotations are sanitised — the zip (and a
    /// big embedded PDF) is read exactly once.</summary>
    public static ProjectData Load(
        string path,
        Func<ProjectManifest, byte[],
             IReadOnlyList<(double WidthPt, double HeightPt)>> sizesFor)
    {
        try
        {
            return LoadCore(path, sizesFor);
        }
        catch (ProjectFormatException ex)
        {
            // Already a friendly, specific message.
            throw new InvalidDataException(ex.Message, ex.InnerException);
        }
        catch (InvalidDataException ex)
        {
            // Not a zip, truncated, bad CRC/deflate, ... one plain
            // message instead of zip internals in the dialog.
            throw new InvalidDataException(CorruptMessage, ex);
        }
    }

    private static ProjectData LoadCore(
        string path,
        Func<ProjectManifest, byte[],
             IReadOnlyList<(double WidthPt, double HeightPt)>> sizesFor)
    {
        using var stream = File.OpenRead(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        ValidateZipShape(zip);

        var manifestBytes = ReadEntry(zip, ManifestEntry, MaxManifestBytes)
            ?? throw new ProjectFormatException(CorruptMessage);
        ProjectManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ProjectManifest>(
                           Encoding.UTF8.GetString(manifestBytes), JsonOptions)
                       ?? throw new ProjectFormatException(CorruptMessage);
        }
        catch (JsonException ex)
        {
            throw new ProjectFormatException(CorruptMessage, ex);
        }
        if (!string.Equals(manifest.Format, FormatName,
                           StringComparison.Ordinal) &&
            !string.Equals(manifest.Format, LegacyFormatName,
                           StringComparison.Ordinal))
            throw new ProjectFormatException(CorruptMessage);
        if (manifest.Version < 1)
            throw new ProjectFormatException(CorruptMessage);
        if (manifest.Version > CurrentVersion)
            throw new ProjectFormatException(
                $"This project was saved by a newer AnyInk " +
                $"(project format v{manifest.Version}). Update the app to open it.");
        manifest.SourceKind = NormalizeSourceKind(manifest.SourceKind);
        if (manifest.SourceKind is not ("pdf" or "image"))
            throw new ProjectFormatException(CorruptMessage);
        if (!string.IsNullOrWhiteSpace(manifest.SourceExtension) &&
            !IsAllowedSourceExtension(manifest.SourceExtension))
            throw new ProjectFormatException(CorruptMessage);
        manifest.SourceExtension = NormalizeSourceExtension(
            manifest.SourceKind, manifest.SourceExtension);

        byte[] document = ReadEntry(zip, DocumentEntry(manifest), MaxDocumentBytes)
            ?? ReadEntry(zip, "document.pdf", MaxDocumentBytes)
            ?? ReadEntry(zip, "document.image", MaxDocumentBytes)
            ?? throw new ProjectFormatException(CorruptMessage);

        var originalSizes = sizesFor(manifest, document);
        var warnings = new List<string>();
        string? annotationsJson =
            ReadEntry(zip, AnnotationsEntry, MaxAnnotationsBytes) is { } ab
                ? Encoding.UTF8.GetString(ab) : null;
        var parsedAnnotations = AnnotationStore.ParseDocument(
            annotationsJson, originalSizes);
        var loaded = parsedAnnotations
                     ?? new LoadedAnnotations(
                         PageSequence.Default(originalSizes),
                         new List<Stroke>());
        if (annotationsJson == null)
            warnings.Add("Annotations were missing; opened the document only.");
        else if (parsedAnnotations == null)
            warnings.Add("Annotations in this project are damaged and could not be read. The document opened without ink; saving will replace the damaged annotations.");

        var images = new Dictionary<string, byte[]>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(PageImagesPrefix,
                                 StringComparison.OrdinalIgnoreCase))
                continue;
            string bare = Path.GetFileName(name);
            if (bare.Length == 0) continue; // never trust zip paths
            byte[] bytes = ReadEntryBytes(entry, MaxPageImageBytes);
            if (bytes.Length > 0) images[bare] = bytes;
        }
        foreach (var page in loaded.Pages.Where(p => p.IsImagePage))
            if (page.ImageFile != null &&
                !images.ContainsKey(Path.GetFileName(page.ImageFile)))
                warnings.Add(
                    $"Page image '{page.ImageFile}' is missing from the project.");

        return new ProjectData
        {
            Manifest = manifest,
            DocumentBytes = document,
            Pages = loaded.Pages,
            Strokes = loaded.Strokes,
            PageImages = images,
            Warnings = warnings
        };
    }

    /// <summary>Zip-bomb guard, checked from the central directory
    /// before anything is decompressed: entry count, each entry's
    /// declared uncompressed size, and their total. Streaming reads
    /// re-enforce caps in case a declared size lies.</summary>
    private static void ValidateZipShape(ZipArchive zip)
    {
        if (zip.Entries.Count > MaxEntries)
            throw new ProjectFormatException(TooLargeMessage());
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            long length = entry.Length;
            if (length < 0 || length > MaxEntryBytes)
                throw new ProjectFormatException(TooLargeMessage());
            total += length;
            if (total > MaxTotalUncompressedBytes)
                throw new ProjectFormatException(TooLargeMessage());
        }
    }

    private static string TooLargeMessage() =>
        "This project file is far larger than any AnyInk project should be, " +
        "so it was not opened. ফাইলটি অস্বাভাবিক বড়, তাই খোলা হয়নি।";

    private static byte[]? ReadEntry(ZipArchive zip, string name, long maxBytes)
    {
        var entry = zip.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), name,
                          StringComparison.OrdinalIgnoreCase));
        return entry == null ? null : ReadEntryBytes(entry, maxBytes);
    }

    /// <summary>Reads one entry with a hard streaming cap: at most
    /// <paramref name="maxBytes"/> are ever materialised, whatever
    /// the central directory declared.</summary>
    private static byte[] ReadEntryBytes(ZipArchiveEntry entry, long maxBytes)
    {
        if (entry.Length > maxBytes)
            throw new ProjectFormatException(TooLargeMessage());
        using var ms = new MemoryStream(
            (int)Math.Min(entry.Length, 64L * 1024 * 1024));
        using var stream = entry.Open();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new ProjectFormatException(TooLargeMessage());
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }
}
