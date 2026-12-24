using System.IO;
using System.Text;

namespace AhsAnnotate.Services;

/// <summary>
/// Append-only crash log at %AppData%/AnyInk/error.log so any future
/// failure is diagnosable (full exception + stack trace + app version)
/// instead of only a message in a dialog. Bounded: when the file grows
/// past the cap, only the most recent half is kept. Never throws.
/// </summary>
public static class ErrorLog
{
    public const long MaxBytes = 512 * 1024;

    public static string LogPath => Path.Combine(AnnotationStore.AppDataDir, "error.log");

    /// <summary>Pure formatting (unit-tested).</summary>
    public static string Format(Exception? ex, string? context, DateTimeOffset when, string version)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-----");
        sb.AppendLine($"{when:yyyy-MM-dd HH:mm:ss zzz}  AnyInk v{version}" +
                      (string.IsNullOrEmpty(context) ? "" : $"  [{context}]"));
        sb.AppendLine(ex?.ToString() ?? "(no exception object)");
        return sb.ToString();
    }

    /// <summary>Keeps only the tail of an over-long log (unit-tested).</summary>
    public static string TrimToTail(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        int start = text.Length - maxChars;
        int nl = text.IndexOf('\n', start);
        return nl >= 0 && nl + 1 < text.Length ? text[(nl + 1)..] : text[start..];
    }

    /// <summary>Pure formatting for an informational entry (startup
    /// diagnostics such as the render tier), same shape as Format.</summary>
    public static string FormatInfo(string message, string? context,
                                    DateTimeOffset when, string version)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-----");
        sb.AppendLine($"{when:yyyy-MM-dd HH:mm:ss zzz}  AnyInk v{version}" +
                      (string.IsNullOrEmpty(context) ? "" : $"  [{context}]"));
        sb.AppendLine(message);
        return sb.ToString();
    }

    private static readonly object Gate = new();
    // Serialises the actual file read/append/trim across every caller
    // (AppendInfo's background writes and synchronous Append calls used
    // to race on the same file, which can drop an entry or throw).
    private static readonly object FileGate = new();
    private static Task _chain = Task.CompletedTask;

    /// <summary>Info logging off the UI/input thread (pen-down
    /// diagnostics must never do file I/O before first ink).
    /// Serialised chain keeps order; bounded by drop-if-backlogged.</summary>
    public static void AppendInfo(string message, string? context = null) =>
        AppendInfoLazy(() => message, context);

    /// <summary>Lazy info logging: the message factory runs on
    /// the background chain, so the input thread does no string
    /// formatting and no file I/O. Bounded: if a write is still
    /// in flight the entry is dropped and counted, never queued
    /// behind the hand.</summary>
    public static void AppendInfoLazy(Func<string> messageFactory,
                                      string? context = null)
    {
        lock (Gate)
        {
            if (!_chain.IsCompleted)
            {
                DiagnosticsLog.ArtefactCount(
                    Models.ToolArtefact.InputLogDropped);
                return; // drop, never block input
            }
            DiagnosticsLog.ArtefactCount(
                Models.ToolArtefact.InputLogQueued);
            _chain = Task.Run(() =>
            {
                string message = messageFactory();
                DiagnosticsLog.Info(context ?? "", message);
                WriteEntry(FormatInfo(message, context,
                    DateTimeOffset.Now,
                    UpdateService.CurrentVersion.ToString()));
            });
        }
    }

    private static void WriteEntry(string entry)
    {
        try
        {
            lock (FileGate)
            {
                Directory.CreateDirectory(AnnotationStore.AppDataDir);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxBytes)
                {
                    string kept = TrimToTail(File.ReadAllText(LogPath), (int)(MaxBytes / 2));
                    File.WriteAllText(LogPath, kept);
                }
                File.AppendAllText(LogPath, entry);
            }
        }
        catch { /* logging must never crash the app */ }
    }

    public static void Append(Exception? ex, string? context = null)
    {
        try
        {
            DiagnosticsLog.Error(context ?? "",
                ex == null ? "(no exception)"
                           : ex.GetType().Name + ": " + ex.Message);
            string entry = Format(ex, context, DateTimeOffset.Now,
                                  UpdateService.CurrentVersion.ToString());
            WriteEntry(entry);
        }
        catch { /* logging must never crash the app */ }
    }
}
