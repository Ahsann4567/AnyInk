using System.IO;
using System.Text.Json;

namespace AhsAnnotate.Services;

/// <summary>One library document in the saved session (path + page only).</summary>
public sealed class SessionEntry
{
    public string Path { get; set; } = "";
    public int Page { get; set; }
}

/// <summary>
/// Session journal: library paths, active file, per-file page, and whether
/// the previous run shut down cleanly. Written while running with
/// CleanShutdown=false and flipped to true on normal close, so a crash or
/// power cut is detected on next startup and recovery can be offered.
/// Annotations themselves live in <see cref="AnnotationStore"/>.
/// </summary>
public sealed class SessionData
{
    public bool CleanShutdown { get; set; } = true;
    public string? ActivePath { get; set; }
    public List<SessionEntry> Entries { get; set; } = new();
}

public static class SessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static string SessionPath => Path.Combine(AnnotationStore.AppDataDir, "session.json");

    public static SessionData? Load() => LoadFrom(AnnotationStore.AppDataDir);

    public static SessionData? LoadFrom(string appDataDir)
    {
        string file = Path.Combine(appDataDir, "session.json");
        foreach (string candidate in new[] { file, file + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var data = JsonSerializer.Deserialize<SessionData>(File.ReadAllText(candidate), JsonOptions);
                if (data != null)
                {
                    // JSON may carry "Entries":null or null/blank paths.
                    data.Entries = (data.Entries ?? new List<SessionEntry>())
                        .Where(e => e != null && !string.IsNullOrWhiteSpace(e.Path))
                        .ToList();
                    return data;
                }
            }
            catch (Exception ex)
            {
                // Fall through to .bak; a corrupt journal loses the
                // recovery offer, so leave a trace.
                ErrorLog.Append(ex, "SessionStore.Load");
            }
        }
        return null;
    }

    public static void Save(SessionData data) => SaveTo(AnnotationStore.AppDataDir, data);

    public static void SaveTo(string appDataDir, SessionData data)
    {
        try
        {
            Directory.CreateDirectory(appDataDir);
            string file = Path.Combine(appDataDir, "session.json");
            string tmp = file + "." + Guid.NewGuid().ToString("N")
                         + ".tmp";
            // fsync before the move: the journal's whole job is
            // surviving a crash/power cut, so its bytes must be on
            // disk, not only in the OS cache.
            AnnotationStore.WriteTextDurable(
                tmp, JsonSerializer.Serialize(data, JsonOptions));
            // Atomic replace keeping previous journal as .bak
            // (a plain copy could corrupt .bak mid-crash).
            if (File.Exists(file))
                File.Replace(tmp, file, file + ".bak");
            else
                File.Move(tmp, file);
        }
        catch (Exception ex)
        {
            // Session journal is best-effort, but a failing journal
            // silently kills crash recovery — log it.
            ErrorLog.Append(ex, "SessionStore.Save");
        }
    }

    /// <summary>
    /// True when the previous session ended abnormally and at least one of
    /// its files still exists, i.e. recovery should be offered.
    /// </summary>
    public static bool NeedsRecovery(SessionData? data) =>
        data != null && !data.CleanShutdown && data.Entries != null &&
        data.Entries.Any(e => e != null && !string.IsNullOrWhiteSpace(e.Path) && File.Exists(e.Path));
}
