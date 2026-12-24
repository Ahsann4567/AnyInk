using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>
/// Buffered, asynchronous diagnostics: the data behind a board
/// problem, saved so the user can send one file instead of
/// describing what the screen did.
///
/// Files (in %AppData%/AnyInk):
///   diagnostics.log          — timestamped events + a summary
///                              line every few seconds (bounded,
///                              tail-kept like error.log).
///   diagnostics-summary.txt  — the current session at a glance:
///                              profile/RAM/tier, frame times,
///                              shape samples/paints/presented,
///                              tool latency, eraser, autosave,
///                              errors, recent events. THIS is the
///                              file to send when something lags.
///
/// No writing lag: input/render paths only bump counters in
/// DiagnosticsStats or enqueue a short string into a bounded
/// queue (drop + count when full, never block). All formatting
/// and file I/O runs on one background writer thread.
/// </summary>
public static class DiagnosticsLog
{
    public const long MaxBytes = 1024 * 1024;
    private const int QueueCap = 2048;
    private const int RecentCap = 200;

    public static string LogPath =>
        Path.Combine(AnnotationStore.AppDataDir, "diagnostics.log");
    public static string SummaryPath =>
        Path.Combine(AnnotationStore.AppDataDir,
                     "diagnostics-summary.txt");

    private static readonly DiagnosticsStats Stats = new();
    private static readonly ConcurrentQueue<string> Queue = new();
    private static int _queued;
    private static readonly Queue<string> Recent = new();
    private static readonly object RecentGate = new();
    private static Timer? _timer;
    private static int _started;
    private static string _header = "";
    private static DateTimeOffset _sessionStart;

    private static double NowMs =>
        Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    /// <summary>Start the writer and stamp the session header
    /// (version, profile/RAM/tier, OS, process bitness). Safe to
    /// call once at startup; later calls are ignored.</summary>
    public static void Start(string profileDescribe)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _sessionStart = DateTimeOffset.Now;
        _header =
            $"session start {_sessionStart:yyyy-MM-dd HH:mm:ss zzz}\n" +
            $"AnyInk v{UpdateService.CurrentVersion}\n" +
            $"profile: {profileDescribe}\n" +
            $"process: {(Environment.Is64BitProcess ? "64-bit" : "32-bit")}, " +
            $"{Environment.ProcessorCount} logical cores\n" +
            $"os: {Environment.OSVersion}";
        Event("session", _header.Replace('\n', ';'));
        _timer = new Timer(_ => Flush(), null,
                           TimeSpan.FromSeconds(5),
                           TimeSpan.FromSeconds(5));
    }

    // ----- hot paths: counters only, no strings, no I/O -----

    public static void RecordFrame(double frameMs, bool inkActive) =>
        Stats.RecordFrame(frameMs, inkActive, NowMs);

    public static void ShapeSample() => Stats.ShapeSample();
    public static void ShapePainted() => Stats.ShapePainted(NowMs);
    public static void ShapeRecognized() => Stats.ShapeRecognized();

    public static void EraserSample(int queueDepth) =>
        Stats.EraserSample(queueDepth);

    public static void EraserProcessed(double ms, int queueDepth) =>
        Stats.EraserProcessed(ms, queueDepth);

    public static void SliderDragStart() => Stats.SliderDragStart();
    public static void SliderMove() => Stats.SliderMove();
    public static void SliderCommit() => Stats.SliderCommit();

    /// <summary>Visual artefact: counter bump (hot-path safe)
    /// plus one buffered event line with context, so screen
    /// behaviour is inferable from the log alone.</summary>
    public static void Artefact(ToolArtefact kind, string detail)
    {
        Stats.Artefacts.Bump(kind);
        Event("artefact", $"{kind} {detail}");
    }

    /// <summary>Counter only, for per-move artefacts.</summary>
    public static void ArtefactCount(ToolArtefact kind) =>
        Stats.Artefacts.Bump(kind);

    // ----- low-frequency events: bounded queue, async write -----

    /// <summary>Settings toggle: off = no event/file writing
    /// (counters still bump in memory, near-zero cost).</summary>
    public static bool Enabled { get; set; } = true;

    private static void Event(string kind, string detail)
    {
        if (!Enabled) return;
        string line =
            $"{DateTimeOffset.Now:HH:mm:ss.fff} [{kind}] {detail}";
        if (Interlocked.Increment(ref _queued) > QueueCap)
        {
            Interlocked.Decrement(ref _queued);
            Stats.Dropped();
            return;
        }
        Queue.Enqueue(line);
        lock (RecentGate)
        {
            Recent.Enqueue(line);
            while (Recent.Count > RecentCap) Recent.Dequeue();
        }
    }

    public static void ShapeSession(string kind, bool intelligent,
                                    int samples, int paints,
                                    int points, double durationMs)
    {
        Stats.ShapeSessionDone();
        Event("shape",
              $"kind={kind} intelligent={intelligent} " +
              $"samples={samples} paints={paints} points={points} " +
              $"duration={durationMs:0}ms");
    }

    /// <summary>One committed freehand stroke: chosen vs laid
    /// width and stored pressure, so thin-ink reports carry data.</summary>
    public static void StrokeSession(string pen, double width,
                                     double meanEffWidth,
                                     double meanPressure,
                                     double minPressure, int points)
    {
        Stats.StrokeDone(width, meanEffWidth, meanPressure,
                         minPressure, points);
        Event("stroke",
              $"pen={pen} width={width:0.00} " +
              $"effWidth={meanEffWidth:0.00} " +
              $"pressure mean={meanPressure:0.00} " +
              $"min={minPressure:0.00} points={points}");
    }

    public static void ToolPress(string button, string source,
                                 double applyMs, bool applied)
    {
        Stats.ToolPressDone(applyMs, applied);
        if (applied)
            Event("tool",
                  $"{button} via {source} apply={applyMs:0.0}ms");
    }

    public static void Autosave(bool ok, double ms, int strokes,
                                string context)
    {
        Stats.AutosaveDone(ok, ms);
        Event("autosave",
              $"ok={ok} {ms:0}ms strokes={strokes} {context}");
    }

    /// <summary>One PPTX conversion: slide/animation counts and
    /// shape total/drawn/hidden/failed, so a white-slide report
    /// carries the numbers (per-slide lines go to error.log).</summary>
    public static void PptxConversion(string detail) =>
        Event("pptx", detail);

    public static void Error(string context, string detail)
    {
        Stats.Error();
        Event("error", $"{context}: {detail}");
    }

    /// <summary>Any low-frequency event: tool/geometry/page/stamp.</summary>
    public static void Log(string kind, string detail) => Event(kind, detail);

    public static void Info(string context, string detail)
    {
        Stats.Info();
        Event("info", $"{context}: {detail}");
    }

    // ----- background writer -----

    /// <summary>Drain the queue to diagnostics.log (with a
    /// periodic summary line) and rewrite the sendable summary
    /// file. Runs on the timer thread / at exit; never throws,
    /// never touches the UI.</summary>
    public static void Flush(bool final = false)
    {
        try
        {
            var sb = new StringBuilder();
            while (Queue.TryDequeue(out string? line))
            {
                Interlocked.Decrement(ref _queued);
                sb.AppendLine(line);
            }
            sb.AppendLine(
                $"{DateTimeOffset.Now:HH:mm:ss.fff} [summary] " +
                Stats.SummaryLine());
            Directory.CreateDirectory(AnnotationStore.AppDataDir);
            if (File.Exists(LogPath) &&
                new FileInfo(LogPath).Length > MaxBytes)
            {
                string kept = ErrorLog.TrimToTail(
                    File.ReadAllText(LogPath), (int)(MaxBytes / 2));
                File.WriteAllText(LogPath, kept);
            }
            File.AppendAllText(LogPath, sb.ToString());

            string recent;
            lock (RecentGate)
                recent = string.Join("\n", Recent);
            string summary =
                Stats.SummaryText(_header) +
                $"\nupdated {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}" +
                (final ? " (session end)" : "") +
                "\n\n[Recent events]\n" + recent + "\n\n" +
                "Send this file (diagnostics-summary.txt) when " +
                "reporting lag or a shape/tool/eraser problem.\n";
            string tmp = SummaryPath + ".tmp";
            File.WriteAllText(tmp, summary);
            File.Move(tmp, SummaryPath, overwrite: true);
        }
        catch { /* diagnostics must never crash the app */ }
    }

    public static void Shutdown()
    {
        try { _timer?.Dispose(); } catch { }
        Flush(final: true);
    }
}
