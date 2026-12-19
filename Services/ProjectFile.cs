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
    /// <summary>Extension of the embedded image document (image kind).</summary>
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

    private const string ManifestEntry = "manifest.json";
    private const string AnnotationsEntry = "annotations.json";
    private const string PageImagesPrefix = "page-images/";

    private static readonly JsonSerializerOptions JsonOptions =
        new() { WriteIndented = true };

    public static bool IsProjectPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return string.Equals(ext, Extension, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, LegacyExtension, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, OlderLegacyExtension, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, OldestLegacyExtension, StringComparison.OrdinalIgnoreCase);
    }

    private static string DocumentEntry(ProjectManifest manifest) =>
        manifest.SourceKind == "image" ? "document.image" : "document.pdf";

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
        string tmp = full + ".tmp";
        try
        {
            using (var stream = File.Create(tmp))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                data.Manifest.Format = FormatName;
                data.Manifest.Version = CurrentVersion;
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
    /// message when the file is not an AnyInk project or is from
    /// a newer format version. Page sequence/ink are sanitised
    /// against the embedded document's original page sizes, exactly
    /// like an autosave load.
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
        using var stream = File.OpenRead(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        var manifestBytes = ReadEntry(zip, ManifestEntry)
            ?? throw new InvalidDataException(
                "This is not an AnyInk project file (.ink).");
        ProjectManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ProjectManifest>(
                           Encoding.UTF8.GetString(manifestBytes), JsonOptions)
                       ?? throw new InvalidDataException("Empty manifest.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "This project file is damaged (bad manifest).", ex);
        }
        if (!string.Equals(manifest.Format, FormatName,
                           StringComparison.Ordinal) &&
            !string.Equals(manifest.Format, LegacyFormatName,
                           StringComparison.Ordinal))
            throw new InvalidDataException(
                "This is not an AnyInk project file (.ink).");
        if (manifest.Version > CurrentVersion)
            throw new InvalidDataException(
                $"This project was saved by a newer AnyInk " +
                $"(project format v{manifest.Version}). Update the app to open it.");

        byte[] document = ReadEntry(zip, DocumentEntry(manifest))
            ?? ReadEntry(zip, "document.pdf")
            ?? ReadEntry(zip, "document.image")
            ?? throw new InvalidDataException(
                "This project file is damaged (embedded document missing).");

        var originalSizes = sizesFor(manifest, document);
        var warnings = new List<string>();
        string? annotationsJson = ReadEntry(zip, AnnotationsEntry) is { } ab
            ? Encoding.UTF8.GetString(ab) : null;
        var loaded = AnnotationStore.ParseDocument(annotationsJson,
                                                   originalSizes)
                     ?? new LoadedAnnotations(
                         PageSequence.Default(originalSizes),
                         new List<Stroke>());
        if (annotationsJson == null)
            warnings.Add("Annotations were missing; opened the document only.");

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
            using var ms = new MemoryStream();
            using (var entryStream = entry.Open())
                entryStream.CopyTo(ms);
            if (ms.Length > 0) images[bare] = ms.ToArray();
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

    private static byte[]? ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), name,
                          StringComparison.OrdinalIgnoreCase));
        if (entry == null) return null;
        using var ms = new MemoryStream();
        using (var stream = entry.Open())
            stream.CopyTo(ms);
        return ms.ToArray();
    }
}
