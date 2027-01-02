using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using AhsAnnotate.Models;
using AhsAnnotate.Foundation;

namespace AhsAnnotate.Services;

/// <summary>
/// Separate backend worker process (same exe, --anyink-worker):
/// autosave serialize/fsync and PDF export run there at
/// BelowNormal priority, so on a weak PC they cannot compete with
/// ink rendering or tool taps in the UI process — the Note-style
/// split, in our own code. Ink/touch/shape stay in-process (IPC
/// per pointer sample would add lag).
///
/// Safety contract: every entry point returns false on ANY worker
/// problem (spawn failure, pipe break, timeout, job error) and the
/// caller then runs the exact old in-process path. The worker is
/// spawned lazily on a background thread, warmed up after startup,
/// and exits when the pipe closes (main process gone) or on
/// Shutdown. One job at a time; jobs already ran off the UI thread
/// before, so IPC adds no UI-thread cost.
/// </summary>
public static class BackendWorker
{
    private sealed class Job
    {
        public string Kind { get; set; } = "";
        public string SourcePath { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string OutputPath { get; set; } = "";
        public int OriginalCount { get; set; }
        public List<PageEntry>? Pages { get; set; }
        public List<Stroke>? Strokes { get; set; }
        /// <summary>Small synthetic PDF bytes, base64; null when the
        /// worker re-reads SourcePath from disk.</summary>
        public string? PdfBytesBase64 { get; set; }
        /// <summary>PPTX conversion: weak-PC adaptive rendering
        /// (downscaled images) vs full quality on a strong PC.</summary>
        public bool WeakPc { get; set; }
    }

    private sealed class Reply
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        /// <summary>ConvertPptx result: generated PDF, base64.</summary>
        public string? PdfBytesBase64 { get; set; }
        public int SlideCount { get; set; }
        public int AnimationCount { get; set; }
        /// <summary>ConvertPptx white-slide diagnostics: the UI
        /// must not cache a blank/failed conversion, and the
        /// shape counts go to the diagnostics summary.</summary>
        public bool PptxCacheable { get; set; }
        public int PptxFailedSlides { get; set; }
        public int PptxBlankSlides { get; set; }
        public int PptxShapesTotal { get; set; }
        public int PptxShapesDrawn { get; set; }
        public int PptxShapesHidden { get; set; }
        public int PptxShapesFailed { get; set; }
    }

    private static readonly object Gate = new();
    private static Process? _process;
    private static NamedPipeClientStream? _pipe;
    private static bool _disabled;

    /// <summary>True when args request worker mode; pipe name out.</summary>
    public static bool TryParseWorkerArgs(string[] args, out string pipeName)
    {
        pipeName = "";
        if (args.Length >= 2 && args[0] == WorkerProtocol.WorkerArg &&
            args[1].Length > 0)
        {
            pipeName = args[1];
            return true;
        }
        return false;
    }

    /// <summary>Spawn + ping on a background thread so the first
    /// real job never pays process-start cost mid-class.</summary>
    public static void WarmUp(int delayMs = 0) => _ = Task.Run(async () =>
    {
        // With an initial file opening, worker spawn must not
        // compete with first-page render on a weak PC.
        if (delayMs > 0) await Task.Delay(delayMs);
        try { Send(new Job { Kind = nameof(WorkerProtocol.JobKind.Ping) },
                   TimeSpan.FromSeconds(20)); }
        catch { /* fallback covers everything */ }
    });

    public static bool TryAutosave(string sourcePath,
        IReadOnlyCollection<Stroke> strokes,
        IReadOnlyList<PageEntry>? pages, int originalCount)
    {
        if (!WorkerProtocol.AutosaveCanUseWorker(synchronous: false))
            return false;
        // Caller owns an isolated snapshot (phase 3: no second
        // deep clone here — it ran on the drain thread for nothing).
        return Send(new Job
        {
            Kind = nameof(WorkerProtocol.JobKind.Autosave),
            SourcePath = sourcePath,
            OriginalCount = originalCount,
            Pages = pages?.ToList(),
            Strokes = strokes.ToList(),
        }, TimeSpan.FromSeconds(60));
    }

    public static bool TryExportPdf(OpenDocument doc,
        IReadOnlyList<PageEntry> pages,
        IReadOnlyCollection<Stroke> strokes, string outputPath)
    {
        bool sourceExists = false;
        try { sourceExists = !doc.IsPptx && File.Exists(doc.SourcePath); } catch { }
        if (!WorkerProtocol.ExportCanUseWorker(doc.IsImage, sourceExists,
                doc.PdfBytes?.LongLength ?? 0))
            return false;
        return Send(new Job
        {
            Kind = nameof(WorkerProtocol.JobKind.ExportPdf),
            SourcePath = doc.SourcePath,
            DisplayName = doc.DisplayName,
            OutputPath = outputPath,
            Pages = pages.ToList(),
            Strokes = strokes.ToList(),
            PdfBytesBase64 = sourceExists || doc.PdfBytes == null
                ? null
                : Convert.ToBase64String(doc.PdfBytes),
        }, TimeSpan.FromMinutes(10));
    }

    /// <summary>PPTX section: convert in the worker process so
    /// slide parsing/rendering never touches the UI process.
    /// Null on any worker problem; caller converts in-process.</summary>
    public static (byte[] PdfBytes, int Slides, int Animations,
                   bool Cacheable, int FailedSlides, int BlankSlides,
                   int ShapesTotal, int ShapesDrawn,
                   int ShapesHidden, int ShapesFailed)?
        TryConvertPptx(string path, bool weakPc)
    {
        if (!WorkerProtocol.IsPptxPath(path)) return null;
        var reply = SendJob(new Job
        {
            Kind = nameof(WorkerProtocol.JobKind.ConvertPptx),
            SourcePath = path,
            WeakPc = weakPc,
        }, TimeSpan.FromMinutes(5));
        if (reply?.PdfBytesBase64 == null) return null;
        try
        {
            return (Convert.FromBase64String(reply.PdfBytesBase64),
                    reply.SlideCount, reply.AnimationCount,
                    reply.PptxCacheable, reply.PptxFailedSlides,
                    reply.PptxBlankSlides, reply.PptxShapesTotal,
                    reply.PptxShapesDrawn, reply.PptxShapesHidden,
                    reply.PptxShapesFailed);
        }
        catch { return null; }
    }

    private static bool Send(Job job, TimeSpan timeout) =>
        SendJob(job, timeout) != null;

    private static Reply? SendJob(Job job, TimeSpan timeout)
    {
        lock (Gate)
        {
            if (_disabled) return null;
            try
            {
                EnsureStarted();
                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(job);
                byte[] framed = WorkerProtocol.Frame(payload);
                _pipe!.Write(framed, 0, framed.Length);
                _pipe.Flush();

                using var cts = new CancellationTokenSource(timeout);
                byte[] header = ReadExact(4, cts.Token);
                int len = WorkerProtocol.FrameLength(header);
                if (len < 0) throw new InvalidDataException("bad frame");
                byte[] body = ReadExact(len, cts.Token);
                var reply = JsonSerializer.Deserialize<Reply>(body);
                if (reply is { Ok: true }) return reply;
                ErrorLog.Append(null,
                    "BackendWorker job failed: " + (reply?.Error ?? "?"));
                return null; // caller falls back in-process
            }
            catch (Exception ex)
            {
                // Worker wedged/dead: kill it, disable for the
                // session (no respawn storms on a weak PC), and let
                // the caller run the old in-process path.
                ErrorLog.Append(ex, "BackendWorker.Send");
                Teardown();
                _disabled = true;
                return null;
            }
        }
    }

    private static byte[] ReadExact(int count, CancellationToken token)
    {
        var buf = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = _pipe!.ReadAsync(buf, read, count - read, token)
                           .GetAwaiter().GetResult();
            if (n == 0) throw new EndOfStreamException("worker pipe closed");
            read += n;
        }
        return buf;
    }

    private static void EnsureStarted()
    {
        if (_process is { HasExited: false } && _pipe is { IsConnected: true })
            return;
        Teardown();

        string pipeName = "AnyInkWorker-" + Guid.NewGuid().ToString("N");
        string exe = Environment.ProcessPath
            ?? throw new InvalidOperationException("no process path");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        // Dev runs under dotnet.exe: pass our dll first.
        if (Path.GetFileNameWithoutExtension(exe)
                .Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // Dev-only path; single-file builds spawn the exe itself
            // and never reach here (Location is empty there).
            #pragma warning disable IL3000 // dev-only dotnet.exe path; single-file never reaches here
            string dll = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "";
#pragma warning restore IL3000
            if (string.IsNullOrEmpty(dll))
                throw new InvalidOperationException("no worker dll path");
            psi.ArgumentList.Add(dll);
        }
        psi.ArgumentList.Add(WorkerProtocol.WorkerArg);
        psi.ArgumentList.Add(pipeName);

        _process = Process.Start(psi)
            ?? throw new InvalidOperationException("worker spawn failed");
        try { _process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch { /* priority is best-effort */ }

        _pipe = new NamedPipeClientStream(".", pipeName,
            PipeDirection.InOut, PipeOptions.Asynchronous);
        _pipe.Connect(15000);
        ErrorLog.AppendInfo("Backend worker process started", "BackendWorker");
    }

    private static void Teardown()
    {
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        try
        {
            if (_process is { HasExited: false }) _process.Kill();
        }
        catch { }
        try { _process?.Dispose(); } catch { }
        _process = null;
    }

    /// <summary>Never waits out a running job (up to 10 min), which
    /// would leave a windowless process holding the single-instance
    /// mutex. If busy, just return: the worker finishes the job and
    /// exits when it finds the pipe closed.</summary>
    public static void Shutdown()
    {
        if (!Monitor.TryEnter(Gate, TimeSpan.FromSeconds(2))) return;
        try { Teardown(); }
        finally { Monitor.Exit(Gate); }
    }

    // ----- Worker side (same exe, no window ever shown) -----

    public static void RunWorker(string pipeName)
    {
        try { Process.GetCurrentProcess().PriorityClass =
                  ProcessPriorityClass.BelowNormal; }
        catch { }
        using var server = new NamedPipeServerStream(pipeName,
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        server.WaitForConnection();
        while (true)
        {
            byte[]? header = ReadExactOrNull(server, 4);
            if (header == null) return; // main process gone: exit
            int len = WorkerProtocol.FrameLength(header);
            if (len < 0) return;
            byte[]? body = ReadExactOrNull(server, len);
            if (body == null) return;

            var reply = new Reply { Ok = true };
            try
            {
                var job = JsonSerializer.Deserialize<Job>(body)
                    ?? throw new InvalidDataException("empty job");
                Execute(job, reply);
            }
            catch (Exception ex)
            {
                reply.Ok = false;
                reply.Error = ex.Message;
                try { ErrorLog.Append(ex, "BackendWorker.Execute"); }
                catch { }
            }
            byte[] framed = WorkerProtocol.Frame(
                JsonSerializer.SerializeToUtf8Bytes(reply));
            server.Write(framed, 0, framed.Length);
            server.Flush();
        }
    }

    private static byte[]? ReadExactOrNull(Stream stream, int count)
    {
        var buf = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = stream.Read(buf, read, count - read);
            if (n == 0) return null;
            read += n;
        }
        return buf;
    }

    private static void Execute(Job job, Reply reply)
    {
        switch (job.Kind)
        {
            case nameof(WorkerProtocol.JobKind.Ping):
                return;
            case nameof(WorkerProtocol.JobKind.Autosave):
                if (!AnyInkServices.Resolve<IAutosaveService>()
                        .Save(job.SourcePath,
                        job.Strokes ?? new List<Stroke>(),
                        job.Pages, job.OriginalCount))
                    throw new IOException("Worker autosave failed");
                return;
            case nameof(WorkerProtocol.JobKind.ExportPdf):
            {
                byte[] pdfBytes = job.PdfBytesBase64 != null
                    ? Convert.FromBase64String(job.PdfBytesBase64)
                    : File.ReadAllBytes(job.SourcePath);
                var doc = AnyInkServices.Resolve<IDocumentService>()
                    .OpenPdf(job.SourcePath, pdfBytes,
                    string.IsNullOrEmpty(job.DisplayName)
                        ? Path.GetFileName(job.SourcePath)
                        : job.DisplayName);
                AnyInkServices.Resolve<IExportService>()
                    .ExportPdf(doc,
                    job.Pages ?? new List<PageEntry>(),
                    job.Strokes ?? new List<Stroke>(),
                    job.OutputPath);
                return;
            }
            case nameof(WorkerProtocol.JobKind.ConvertPptx):
            {
                // Conversion is on the open path (teacher waiting
                // for slide 1): BelowNormal made it crawl behind
                // every other process. Normal for this job only;
                // autosave/export stay BelowNormal.
                try { Process.GetCurrentProcess().PriorityClass =
                          ProcessPriorityClass.Normal; } catch { }
                Models.PptxConversionResult converted;
                try
                {
                    converted = AnyInkServices
                        .Resolve<IPptxConversionService>()
                        .ConvertToPdf(
                        job.SourcePath, job.WeakPc);
                }
                finally
                {
                    try { Process.GetCurrentProcess().PriorityClass =
                              ProcessPriorityClass.BelowNormal; } catch { }
                }
                reply.PdfBytesBase64 =
                    Convert.ToBase64String(converted.PdfBytes);
                reply.SlideCount = converted.SlideCount;
                reply.AnimationCount = converted.AnimationCount;
                reply.PptxCacheable = converted.Cacheable;
                reply.PptxFailedSlides = converted.FailedSlides;
                reply.PptxBlankSlides = converted.BlankSlides;
                reply.PptxShapesTotal = converted.ShapesTotal;
                reply.PptxShapesDrawn = converted.ShapesDrawn;
                reply.PptxShapesHidden = converted.ShapesHidden;
                reply.PptxShapesFailed = converted.ShapesFailed;
                // Per-slide shape counts, one log entry (rapid
                // per-slide entries would be dropped by the
                // info-log backlog guard).
                ErrorLog.AppendInfo(
                    "PPTX conversion per-slide:\n" + string.Join(
                        "\n", converted.SlideSummaries),
                    "PptxDllLoader.ConvertToPdf (worker)");
                return;
            }
            default:
                throw new InvalidDataException("unknown job " + job.Kind);
        }
    }
}
