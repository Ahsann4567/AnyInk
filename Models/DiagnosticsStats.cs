using System.Text;

namespace AhsAnnotate.Models;

/// <summary>
/// Pure, allocation-light aggregation for the diagnostics log.
/// Input/render paths only bump counters and histogram buckets
/// (no strings, no file I/O, no sorting); formatting happens on
/// the background writer thread when a summary is flushed.
/// This is what lets a board problem be diagnosed from data the
/// user sends instead of from a verbal description alone:
/// frame times, shape-preview samples vs paints vs presented
/// frames, tool-press latency, eraser work, autosave and errors.
/// </summary>
public sealed class DiagnosticsStats
{
    /// <summary>Histogram for a millisecond quantity.</summary>
    public sealed class Histogram
    {
        private static readonly double[] Bounds =
            { 4, 8, 12, 16.7, 20, 25, 33, 42, 50, 100, 250, 1000 };
        private readonly long[] _buckets = new long[Bounds.Length + 1];
        public long Count { get; private set; }
        public double SumMs { get; private set; }
        public double MaxMs { get; private set; }
        public double MeanMs => Count == 0 ? 0 : SumMs / Count;

        public void Record(double ms)
        {
            if (!double.IsFinite(ms) || ms < 0) return;
            Count++;
            SumMs += ms;
            if (ms > MaxMs) MaxMs = ms;
            int i = 0;
            while (i < Bounds.Length && ms > Bounds[i]) i++;
            _buckets[i]++;
        }

        /// <summary>Bucket-approximate percentile (upper bound of
        /// the bucket containing it); exact enough to see whether
        /// frames sit at 16.7 ms or blow past 50 ms.</summary>
        public double ApproxPercentile(double p)
        {
            if (Count == 0) return 0;
            long target = (long)Math.Ceiling(
                Math.Clamp(p, 0, 100) / 100.0 * Count);
            long seen = 0;
            for (int i = 0; i < _buckets.Length; i++)
            {
                seen += _buckets[i];
                if (seen >= target)
                    return i < Bounds.Length ? Bounds[i] : MaxMs;
            }
            return MaxMs;
        }

        public long Over(double ms)
        {
            long n = 0;
            for (int i = 0; i < _buckets.Length; i++)
            {
                double lo = i == 0 ? 0 : Bounds[i - 1];
                if (lo >= ms) n += _buckets[i];
            }
            return n;
        }

        public string Describe(string label) =>
            $"{label}: n={Count} mean={MeanMs:0.0}ms " +
            $"p50~{ApproxPercentile(50):0.0}ms " +
            $"p95~{ApproxPercentile(95):0.0}ms max={MaxMs:0.0}ms";
    }

    private readonly object _gate = new();
    public Histogram Frames { get; } = new();
    /// <summary>Intervals over 250ms are idle gaps between sparse
    /// renders, not frames; counted separately so p95/max stop
    /// reporting 21-second "frames" (overall check).</summary>
    public long IdleGaps { get; private set; }
    public Histogram FramesInkActive { get; } = new();
    public Histogram ShapePaintToFrame { get; } = new();
    public Histogram ToolPress { get; } = new();
    public Histogram EraserProcess { get; } = new();
    public Histogram Autosave { get; } = new();

    public long ShapeSamples { get; private set; }
    public long ShapePaints { get; private set; }
    public long ShapePresented { get; private set; }
    public long ShapeRecognitions { get; private set; }
    public long ShapeSessions { get; private set; }
    private long _shapePendingPaints;
    private double _shapeLastPaintMs = -1;

    public long ToolApplied { get; private set; }
    public long ToolDeduped { get; private set; }

    public long EraserSamples { get; private set; }
    public long EraserProcessCalls { get; private set; }
    public int EraserQueueMax { get; private set; }

    // Committed freehand strokes: chosen width vs laid width, so a
    // "thickness feels thin" report is visible in data (mean
    // effective width = width x pressure width-scale, taper
    // excluded; mean/min stored pressure alongside).
    public long StrokeCount { get; private set; }
    public long StrokePoints { get; private set; }
    private double _strokeWidthSum;
    private double _strokeEffWidthSum;
    private double _strokePressureSum;
    private double _strokePressureMinSum;
    public double StrokeMeanWidth =>
        StrokeCount == 0 ? 0 : _strokeWidthSum / StrokeCount;
    public double StrokeMeanEffWidth =>
        StrokeCount == 0 ? 0 : _strokeEffWidthSum / StrokeCount;
    public double StrokeMeanPressure =>
        StrokeCount == 0 ? 0 : _strokePressureSum / StrokeCount;
    public double StrokeMeanMinPressure =>
        StrokeCount == 0 ? 0 : _strokePressureMinSum / StrokeCount;

    // Slider drags: press/move/commit counts, so "drag does not
    // move, click works" is visible in data (moves must rise
    // with every drag; commits = releases that applied a value).
    public long SliderDrags { get; private set; }
    public long SliderMoves { get; private set; }
    public long SliderCommits { get; private set; }
    public void SliderDragStart() { lock (_gate) SliderDrags++; }
    public void SliderMove() { lock (_gate) SliderMoves++; }
    public void SliderCommit() { lock (_gate) SliderCommits++; }

    // Memory/CPU (item 5): last + peak resource sample and
    // pressure-episode counters, so diagnostics-summary shows
    // whether lag came with memory pressure and what was shed.
    public long ResourceSamples { get; private set; }
    public MemoryPressureLogic.ResourceSample LastResource { get; private set; }
    public MemoryPressureLogic.PressureLevel LastPressureLevel { get; private set; }
    public long PeakWorkingSetBytes { get; private set; }
    public long PeakPrivateBytes { get; private set; }
    public long PeakGcHeapBytes { get; private set; }
    public double PeakCpuPercent { get; private set; } = -1;
    public long PressureEpisodes { get; private set; }
    public long PressureSheds { get; private set; }
    public long PressureWarnings { get; private set; }
    public long PressureRecoveries { get; private set; }
    public long ShedEntries { get; private set; }
    public long ShedBytes { get; private set; }

    public void RecordResource(
        MemoryPressureLogic.ResourceSample sample,
        MemoryPressureLogic.PressureLevel level)
    {
        lock (_gate)
        {
            ResourceSamples++;
            LastResource = sample;
            LastPressureLevel = level;
            PeakWorkingSetBytes = Math.Max(
                PeakWorkingSetBytes, sample.WorkingSetBytes);
            PeakPrivateBytes = Math.Max(
                PeakPrivateBytes, sample.PrivateBytes);
            PeakGcHeapBytes = Math.Max(
                PeakGcHeapBytes, sample.GcHeapBytes);
            if (sample.CpuPercent > PeakCpuPercent)
                PeakCpuPercent = sample.CpuPercent;
        }
    }

    /// <summary>Pressure event counters: episode/shed/warning/
    /// recovery plus shed totals (entries/bytes actually freed).</summary>
    public void RecordPressureEvent(
        bool episodeStarted, bool shed, bool warning,
        bool recovered, int shedEntries, long shedBytes)
    {
        lock (_gate)
        {
            if (episodeStarted) PressureEpisodes++;
            if (shed) PressureSheds++;
            if (warning) PressureWarnings++;
            if (recovered) PressureRecoveries++;
            ShedEntries += Math.Max(0, shedEntries);
            ShedBytes += Math.Max(0, shedBytes);
        }
    }

    /// <summary>Frame p95 for the memory sample line: ink-active
    /// frames when any were recorded, else all frames; -1 none.</summary>
    public double FrameP95Ms
    {
        get
        {
            lock (_gate)
                return FramesInkActive.Count > 0
                    ? FramesInkActive.ApproxPercentile(95)
                    : Frames.Count > 0
                        ? Frames.ApproxPercentile(95) : -1;
        }
    }

    public long AutosaveOk { get; private set; }
    public long AutosaveFailed { get; private set; }
    public long Errors { get; private set; }
    public long Infos { get; private set; }
    public long DroppedEvents { get; private set; }

    /// <summary>What the screen actually did per tool (click
    /// dots, drag lines, capture owner, transitions).</summary>
    public ToolArtefactCounters Artefacts { get; } = new();

    /// <summary>One presented display frame. Also settles any
    /// shape paints waiting for presentation: paints recorded
    /// since the previous frame are counted presented at this
    /// frame, with paint-to-frame latency from the last paint.
    /// If samples rise but presented does not, the preview is
    /// being painted but never reaching the screen — exactly the
    /// weak-PC shape report, now visible in data.</summary>
    public void RecordFrame(double frameMs, bool inkActive,
                            double nowMs)
    {
        lock (_gate)
        {
            if (frameMs > 250) IdleGaps++;
            else
            {
                Frames.Record(frameMs);
                if (inkActive) FramesInkActive.Record(frameMs);
            }
            if (_shapePendingPaints > 0)
            {
                ShapePresented += _shapePendingPaints;
                _shapePendingPaints = 0;
                if (_shapeLastPaintMs >= 0)
                    ShapePaintToFrame.Record(
                        Math.Max(0, nowMs - _shapeLastPaintMs));
                _shapeLastPaintMs = -1;
            }
        }
    }

    public void ShapeSample()
    {
        lock (_gate) ShapeSamples++;
    }

    public void ShapePainted(double nowMs)
    {
        lock (_gate)
        {
            ShapePaints++;
            _shapePendingPaints++;
            _shapeLastPaintMs = nowMs;
        }
    }

    public void ShapeRecognized()
    {
        lock (_gate) ShapeRecognitions++;
    }

    public void ShapeSessionDone()
    {
        lock (_gate) ShapeSessions++;
    }

    public void ToolPressDone(double applyMs, bool applied)
    {
        lock (_gate)
        {
            if (applied)
            {
                ToolApplied++;
                ToolPress.Record(applyMs);
            }
            else ToolDeduped++;
        }
    }

    public void EraserSample(int queueDepth)
    {
        lock (_gate)
        {
            EraserSamples++;
            if (queueDepth > EraserQueueMax)
                EraserQueueMax = queueDepth;
        }
    }

    public void EraserProcessed(double ms, int queueDepth)
    {
        lock (_gate)
        {
            EraserProcessCalls++;
            EraserProcess.Record(ms);
            if (queueDepth > EraserQueueMax)
                EraserQueueMax = queueDepth;
        }
    }

    /// <summary>One committed freehand stroke's width/pressure
    /// summary (computed once on lift, never per sample).</summary>
    public void StrokeDone(double width, double meanEffWidth,
                           double meanPressure, double minPressure,
                           int points)
    {
        if (!double.IsFinite(width) || width <= 0 || points <= 0)
            return;
        lock (_gate)
        {
            StrokeCount++;
            StrokePoints += points;
            _strokeWidthSum += width;
            _strokeEffWidthSum += Math.Max(0, meanEffWidth);
            _strokePressureSum += Math.Clamp(meanPressure, 0, 1);
            _strokePressureMinSum += Math.Clamp(minPressure, 0, 1);
        }
    }

    public void AutosaveDone(bool ok, double ms)
    {
        lock (_gate)
        {
            if (ok) AutosaveOk++; else AutosaveFailed++;
            Autosave.Record(ms);
        }
    }

    public void Error() { lock (_gate) Errors++; }
    public void Info() { lock (_gate) Infos++; }
    public void Dropped() { lock (_gate) DroppedEvents++; }

    /// <summary>Artefact bump with unified dropped accounting:
    /// InputLogDropped is a dropped diagnostic event, so the
    /// summary dropped count must include it (logs showed
    /// InputLogDropped=2 beside dropped=0).</summary>
    public void ArtefactBump(ToolArtefact kind)
    {
        Artefacts.Bump(kind);
        if (kind == ToolArtefact.InputLogDropped) Dropped();
    }

    /// <summary>One-line periodic summary for diagnostics.log.</summary>
    public string SummaryLine()
    {
        lock (_gate)
        {
            return
                $"frames n={Frames.Count} p50~{Frames.ApproxPercentile(50):0.0}ms " +
                $"p95~{Frames.ApproxPercentile(95):0.0}ms max={Frames.MaxMs:0.0}ms " +
                $"over25={Frames.Over(25)} over50={Frames.Over(50)} | " +
                $"inkFrames n={FramesInkActive.Count} " +
                $"p95~{FramesInkActive.ApproxPercentile(95):0.0}ms | " +
                $"shape samples={ShapeSamples} paints={ShapePaints} " +
                $"presented={ShapePresented} sessions={ShapeSessions} " +
                $"recognitions={ShapeRecognitions} | " +
                $"tool applied={ToolApplied} deduped={ToolDeduped} " +
                $"p95~{ToolPress.ApproxPercentile(95):0.0}ms max={ToolPress.MaxMs:0.0}ms | " +
                $"eraser samples={EraserSamples} process={EraserProcessCalls} " +
                $"queueMax={EraserQueueMax} max={EraserProcess.MaxMs:0.0}ms | " +
                $"strokes n={StrokeCount} width={StrokeMeanWidth:0.00} " +
                $"effWidth={StrokeMeanEffWidth:0.00} " +
                $"pressure mean={StrokeMeanPressure:0.00} " +
                $"minMean={StrokeMeanMinPressure:0.00} | " +
                $"slider drags={SliderDrags} moves={SliderMoves} " +
                $"commits={SliderCommits} | " +
                $"autosave ok={AutosaveOk} failed={AutosaveFailed} | " +
                $"errors={Errors} dropped={DroppedEvents} | " +
                MemorySummarySegment() + " | " +
                $"artefacts {Artefacts.Describe()}";
        }
    }

    private string MemorySummarySegment()
    {
        if (ResourceSamples == 0) return "mem samples=0";
        var s = LastResource;
        static string MiB(long b) =>
            b < 0 ? "?" : $"{b / (1024.0 * 1024):0}MiB";
        return
            $"mem samples={ResourceSamples} level={LastPressureLevel} " +
            $"ws={MiB(s.WorkingSetBytes)}/{MiB(PeakWorkingSetBytes)} " +
            $"private={MiB(s.PrivateBytes)}/{MiB(PeakPrivateBytes)} " +
            $"gcHeap={MiB(s.GcHeapBytes)}/{MiB(PeakGcHeapBytes)} " +
            $"cpu={(s.CpuPercent < 0 ? "?" : s.CpuPercent.ToString("0.0") + "%")}" +
            $"/{(PeakCpuPercent < 0 ? "?" : PeakCpuPercent.ToString("0.0") + "%")} " +
            $"cache={MiB(s.CacheBytes)} " +
            $"pressure episodes={PressureEpisodes} sheds={PressureSheds} " +
            $"shedEntries={ShedEntries} shedBytes={ShedBytes} " +
            $"warnings={PressureWarnings} recoveries={PressureRecoveries}";
    }

    /// <summary>Full session summary (the file the user sends).</summary>
    public string SummaryText(string header)
    {
        lock (_gate)
        {
            var sb = new StringBuilder();
            sb.AppendLine("AnyInk diagnostics — session summary");
            sb.AppendLine(header);
            sb.AppendLine();
            sb.AppendLine("[Frames]");
            sb.AppendLine(Frames.Describe("all frames"));
            sb.AppendLine(FramesInkActive.Describe("frames while ink/shape/erase active"));
            sb.AppendLine($"frames over 25ms: {Frames.Over(25)}, over 50ms: {Frames.Over(50)}, idle gaps (>250ms, not frames): {IdleGaps}");
            sb.AppendLine();
            sb.AppendLine("[Shape preview]");
            sb.AppendLine($"samples={ShapeSamples} paints={ShapePaints} presented={ShapePresented} sessions={ShapeSessions} recognitions={ShapeRecognitions}");
            sb.AppendLine(ShapePaintToFrame.Describe("paint to next frame"));
            sb.AppendLine("samples >> paints: input coalesced/throttled. paints >> presented: painted but not reaching screen.");
            sb.AppendLine();
            sb.AppendLine("[Tool press]");
            sb.AppendLine($"applied={ToolApplied} deduped(promoted twins)={ToolDeduped}");
            sb.AppendLine(ToolPress.Describe("press apply"));
            sb.AppendLine();
            sb.AppendLine("[Eraser]");
            sb.AppendLine($"samples={EraserSamples} process calls={EraserProcessCalls} queue max={EraserQueueMax}");
            sb.AppendLine(EraserProcess.Describe("erase process slice"));
            sb.AppendLine();
            sb.AppendLine("[Ink strokes]");
            sb.AppendLine($"strokes={StrokeCount} points={StrokePoints}");
            sb.AppendLine($"chosen width mean={StrokeMeanWidth:0.00} laid width mean={StrokeMeanEffWidth:0.00} (pressure width-scale applied, end taper excluded)");
            sb.AppendLine($"stored pressure mean={StrokeMeanPressure:0.00} per-stroke min mean={StrokeMeanMinPressure:0.00}");
            sb.AppendLine("laid << chosen with low pressure: velocity/duplicate thinning or light contact, not the slider.");
            sb.AppendLine();
            sb.AppendLine("[Autosave]");
            sb.AppendLine($"ok={AutosaveOk} failed={AutosaveFailed}");
            sb.AppendLine(Autosave.Describe("autosave write"));
            sb.AppendLine();
            sb.AppendLine("[Memory/CPU]");
            sb.AppendLine(MemorySummarySegment());
            sb.AppendLine("ws/private/gcHeap are last/peak. level is actual memory pressure (same thresholds every PC); sheds free preview/thumbnail/page-neighbour/disk caches only, never ink/autosave/current page.");
            sb.AppendLine();
            sb.AppendLine("[Errors]");
            sb.AppendLine($"errors={Errors} infos={Infos} dropped diagnostic events={DroppedEvents}");
            sb.AppendLine();
            sb.AppendLine("[Tool artefacts — what the screen did]");
            sb.AppendLine(Artefacts.Describe());
            sb.AppendLine("CompassClickDot/DragLine without InkCommitted: press seen, sweep not finishing. IntelligentWritingAlongsideGeometry must stay 0. CaptureHeldAfterLift must stay 0 (divider trap).");
            return sb.ToString();
        }
    }
}
