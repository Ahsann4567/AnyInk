namespace AhsAnnotate.Models;

/// <summary>
/// Phase-1 lightweight architecture (Note-style process split, own
/// code): heavy backend work — autosave serialize/fsync and PDF
/// export — runs in a separate worker process so it can never steal
/// CPU/render time from the UI process on a weak PC. Ink, touch and
/// shape preview stay IN the UI process on purpose: sending every
/// pointer sample over IPC would ADD lag, the opposite of the goal.
///
/// This file is the pure protocol/policy half (unit-tested headless):
/// length-prefixed framing and the decision of when a job may go to
/// the worker. Every worker job has an in-process fallback with the
/// exact old behaviour, so a worker failure can never lose a save
/// or an export, and no feature or position changes.
/// </summary>
public static class WorkerProtocol
{
    public const string WorkerArg = "--anyink-worker";
    public const int MaxFrameBytes = 256 * 1024 * 1024;
    /// <summary>Synthetic (blank/image-project) PDFs at or under this
    /// size may travel inline; bigger documents are re-read from
    /// their source file by the worker instead of copied over IPC.</summary>
    public const int MaxInlinePdfBytes = 8 * 1024 * 1024;

    public enum JobKind { Ping, Autosave, ExportPdf, ConvertPptx }

    /// <summary>PPTX section (phase 3): conversion runs in the
    /// worker ONLY when a .pptx is imported — the section never
    /// activates for PDF/image work, so PDF users pay nothing.
    /// Pure extension gate, unit-tested headless.</summary>
    public static bool IsPptxPath(string? path) =>
        path != null && path.EndsWith(".pptx",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>4-byte little-endian length prefix + payload.</summary>
    public static byte[] Frame(byte[] payload)
    {
        var framed = new byte[4 + payload.Length];
        framed[0] = (byte)payload.Length;
        framed[1] = (byte)(payload.Length >> 8);
        framed[2] = (byte)(payload.Length >> 16);
        framed[3] = (byte)(payload.Length >> 24);
        payload.CopyTo(framed, 4);
        return framed;
    }

    /// <summary>Decodes a length prefix; -1 when implausible
    /// (corrupt stream — caller drops the worker and falls back).</summary>
    public static int FrameLength(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4) return -1;
        int len = header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24);
        return len is > 0 and <= MaxFrameBytes ? len : -1;
    }

    /// <summary>
    /// May this export run in the worker? Only for a plain PDF whose
    /// bytes the worker can obtain itself: re-read from the source
    /// file, or small synthetic bytes sent inline. Image documents
    /// and large in-memory-only PDFs stay in-process (old path).
    /// </summary>
    public static bool ExportCanUseWorker(
        bool isImage, bool sourceFileExists, long pdfBytesLength) =>
        !isImage && (sourceFileExists ||
                     (pdfBytesLength > 0 && pdfBytesLength <= MaxInlinePdfBytes));

    /// <summary>Background autosave may use the worker; the
    /// synchronous close/emergency save never does — it must land
    /// even if the worker is wedged or already gone.</summary>
    public static bool AutosaveCanUseWorker(bool synchronous) => !synchronous;
}
