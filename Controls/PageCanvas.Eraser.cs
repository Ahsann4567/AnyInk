using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

// Safe-coding separation (2026-12-24): this partial owns ONLY
// the tool area named in the file. Shared core (fields, view
// transform, rendering surface, undo events) stays in
// PageCanvas.cs; per-tool rules/state live in Models/*ToolModule.cs.
// Exact text move from the former monolith: behaviour unchanged.
public sealed partial class PageCanvas
{
    private const double EraserRadiusDip = 20;
    // Real-time eraser, background cutting (diagnostics-driven):
    // weak-PC log showed eraser queueMax=1, max slice 49 ms —
    // the queue never backlogged, so every sample cut
    // synchronously inside the input handler and one
    // indivisible chunk (clone a long stroke's survivors +
    // re-record its visual + rebuild the mask) stalled the
    // frame; the budget could not split it. Now the heavy
    // cutting (EraseSessionEngine: candidate grid, capsule
    // cuts, piece cloning/indexing) runs sequentially on a
    // background worker in exact chunk order — palm rub path/
    // radius and cut semantics unchanged — while the UI only:
    //   * enqueues the segment (cheap arithmetic),
    //   * mask-previews the pending path instantly (real-time
    //     visual erase feedback, dirty-region per-visual mask),
    //   * applies replacements + re-records dirty visuals in
    //     budgeted frame slices (EraseBudgetPolicy, ≤8 ms).
    // Undo/autosave bookkeeping still happens once, on lift,
    // after the worker drains and the UI has applied it all.
    private List<Stroke>? _eraseSnapshot;
    private readonly Dictionary<DrawingVisual, List<Stroke>> _visualMembers = new();
    private Point? _eraseLastScreen;
    // Last erase sample in PAGE coords, captured when the sample
    // arrived: queued chunks are page-space, so a pan/zoom while
    // the queue drains never moves a cut (or the next segment's
    // start) to a different part of the page.
    private Point? _eraseLastPage;
    private bool _eraseFrameHooked;
    private bool _eraseCommitPending;
    // Batched visual re-record + mask state.
    private readonly HashSet<DrawingVisual> _eraseDirtyVisualSet = new();
    private readonly List<DrawingVisual> _eraseDirtyVisuals = new();
    private double _eraseFrameIntervalMs = 16.7;
    private double _eraseLastFrameMs = double.NaN;
    private double _eraseMaskAtMs = double.NegativeInfinity;
    private bool _eraseMaskShown;
    // Eraser segment evidence (item 2): dirty rect of the
    // pending-path mask vs canvas, logged at session end.
    private readonly WetInkSegmentStats _eraseStats = new();
    // Dirty-region mask: stroke visuals currently carrying the
    // preview mask (usually a handful near the pending path),
    // instead of the whole ink layer.
    private readonly HashSet<DrawingVisual> _eraseMaskedVisuals = new();
    private readonly HashSet<DrawingVisual> _maskVisualScratch = new();
    private (long First, long Last, int Count,
             double Scale, double PredX, double PredY,
             bool Clear) _eraseMaskSig;
    private Point? _eraseVelocityPos;
    private double _eraseVelocityAtMs;
    private Vector _eraseVelocity; // DIP per second, smoothed
    private readonly List<Point> _maskPoints = new();

    // ── Background erase worker ──────────────────────────────────
    private enum EraseJobKind { Begin, Segment, Adopt, ClearAll, Finalize, Barrier }
    private sealed record EraseJob(
        EraseJobKind Kind,
        List<Stroke>? Snapshot = null,
        (double Ax, double Ay, double Bx, double By, double Radius,
         bool Partial, double MaxChunk, double MergeTol) Segment = default,
        Stroke? Adopted = null,
        long Seq = 0,
        long Token = 0,
        TaskCompletionSource? Barrier = null);
    private enum EraseResultKind { BeginDone, ChunkDone, FinalData, Error }
    private sealed record EraseResult(
        EraseResultKind Kind,
        long Seq = 0,
        long Token = 0,
        List<EraseSessionEngine.Replacement>? Replacements = null,
        IReadOnlyDictionary<Stroke,
            (double MinX, double MinY, double MaxX, double MaxY)>?
            Bounds = null,
        (List<Stroke> Final, List<Stroke> Originals,
         List<Stroke> Replacements)? Final = null,
        Exception? Error = null);

    private System.Threading.Channels.Channel<EraseJob>? _eraseJobs;
    private readonly System.Collections.Concurrent
        .ConcurrentQueue<EraseResult> _eraseResults = new();
    // UI-side chunk staging for the mask: same chunking the
    // worker applies, so seqs line up (merged chunk = last seq).
    private readonly EraseWorkQueue _eraseQueue = new();
    private readonly List<EraseWorkQueue.Chunk> _erasePendingChunks = new();
    private long _eraseLastSeq;        // newest chunk seq enqueued
    private long _eraseAppliedSeq;     // newest chunk seq applied
    private long _eraseFlushedSeq;     // applied + visuals flushed
    private bool _eraseClearMask;      // clear-all pending: mask all
    private bool _eraseClearQueued;
    private bool _eraseFinalizeRequested;
    private long _eraseStateVersion; // bumped on adopt
    private (List<Stroke> Final, List<Stroke> Originals,
             List<Stroke> Replacements)? _eraseFinalData;
    private Exception? _eraseWorkerError;
    // Snapshot stroke -> its visual + bounds (mask targeting;
    // bounds computed by the worker, visual captured here).
    private readonly Dictionary<Stroke, DrawingVisual>
        _eraseVisualByStroke = new();
    private IReadOnlyDictionary<Stroke,
        (double MinX, double MinY, double MaxX, double MaxY)>?
        _eraseMaskBounds;
    private double _eraseMaskMaxHalfWidth;

    private void BeginEraseSession(bool partialOnly = false)
    {
        // A previous drag may still be draining after lift:
        // keep that session (one undo unit grows) instead of
        // snapshot-ing half-erased ink as a new original.
        if (_eraseSnapshot != null)
        {
            _eraseCommitPending = false;
            // Re-touch before a requested finalize landed:
            // its data is stale once new chunks queue (the
            // seq/token check on apply discards it).
            _eraseFinalData = null;
            return;
        }
        _eraseSnapshot = Strokes.ToList();
        _eraseLastScreen = null;
        _eraseLastPage = null;
        _eraseQueue.Clear();
        _eraseQueue.ResetSequence();
        _erasePendingChunks.Clear();
        _eraseLastSeq = 0;
        _eraseAppliedSeq = 0;
        _eraseFlushedSeq = 0;
        _eraseClearMask = false;
        _eraseClearQueued = false;
        _eraseCommitPending = false;
        _eraseFinalizeRequested = false;
        _eraseStateVersion = 0;
        _eraseFinalData = null;
        while (_eraseResults.TryDequeue(out _)) { }
        _eraseWorkerError = null;
        _eraseMaskBounds = null;
        _eraseVisualByStroke.Clear();
        _eraseMaskMaxHalfWidth = 0;
        _eraseVelocity = new Vector(0, 0);
        _eraseVelocityPos = null;
        foreach (var st in _eraseSnapshot)
        {
            _eraseMaskMaxHalfWidth = Math.Max(
                _eraseMaskMaxHalfWidth, st.Width / 2);
            if (_inkVisuals.TryGetValue(st, out var visual))
                _eraseVisualByStroke[st] = visual;
        }
        _eraseJobs = System.Threading.Channels.Channel
            .CreateUnbounded<EraseJob>();
        var jobs = _eraseJobs;
        var results = _eraseResults;
        _ = Task.Run(() => EraseWorkerLoop(jobs, results));
        jobs.Writer.TryWrite(new EraseJob(EraseJobKind.Begin,
                                          Snapshot: _eraseSnapshot));
    }

    /// <summary>Sequential background cutter: jobs in order,
    /// chunks merged under backlog exactly as the UI queue did.
    /// Never touches WPF; results go to the UI queue.</summary>
    private static void EraseWorkerLoop(
        System.Threading.Channels.Channel<EraseJob> jobs,
        System.Collections.Concurrent.ConcurrentQueue<EraseResult> results)
    {
        EraseSessionEngine? engine = null;
        var queue = new EraseWorkQueue();
        void CutQueued()
        {
            while (!queue.IsEmpty)
            {
                bool got = queue.Count >
                        EraseWorkQueue.MergeBacklogThreshold
                    ? queue.TryDequeueMerged(out var chunk)
                    : queue.TryDequeue(out chunk);
                if (!got) break;
                var reps = engine?.CutChunk(chunk)
                    ?? new List<EraseSessionEngine.Replacement>();
                results.Enqueue(new EraseResult(
                    EraseResultKind.ChunkDone, chunk.Seq, Replacements: reps));
            }
        }
        try
        {
            var reader = jobs.Reader;
            while (reader.WaitToReadAsync().AsTask()
                       .GetAwaiter().GetResult())
            {
                // Drain everything available so chunk merging
                // sees the real backlog; non-chunk jobs flush
                // queued cuts first (order is semantics: adopt/
                // clear/finalize must not jump the queue).
                while (reader.TryRead(out var job))
                {
                    switch (job.Kind)
                    {
                        case EraseJobKind.Begin:
                            engine = new EraseSessionEngine(
                                job.Snapshot ?? new List<Stroke>());
                            results.Enqueue(new EraseResult(
                                EraseResultKind.BeginDone,
                                Bounds: engine.SnapshotBounds));
                            break;
                        case EraseJobKind.Segment:
                            var s = job.Segment;
                            queue.EnqueueSegment(
                                s.Ax, s.Ay, s.Bx, s.By, s.Radius,
                                s.Partial, s.MaxChunk, s.MergeTol);
                            break;
                        case EraseJobKind.Adopt:
                            CutQueued();
                            if (job.Adopted != null)
                                engine?.Adopt(job.Adopted);
                            break;
                        case EraseJobKind.ClearAll:
                            CutQueued();
                            results.Enqueue(new EraseResult(
                                EraseResultKind.ChunkDone, job.Seq,
                                Replacements: engine?.ClearAll()
                                ?? new List<EraseSessionEngine
                                    .Replacement>()));
                            break;
                        case EraseJobKind.Finalize:
                            CutQueued();
                            results.Enqueue(new EraseResult(
                                EraseResultKind.FinalData,
                                Seq: job.Seq, Token: job.Token,
                                Final: engine?.ExpandFinal()));
                            break;
                        case EraseJobKind.Barrier:
                            CutQueued();
                            job.Barrier?.TrySetResult();
                            break;
                    }
                }
                CutQueued();
            }
        }
        catch (Exception ex)
        {
            // Never leave a synchronous flush waiting on a
            // barrier this worker will not reach.
            while (jobs.Reader.TryRead(out var pending))
                pending.Barrier?.TrySetResult();
            results.Enqueue(new EraseResult(
                EraseResultKind.Error, Error: ex));
        }
    }

    private void SendEraseJob(EraseJob job) =>
        _eraseJobs?.Writer.TryWrite(job);

    /// <summary>Apply one replacement to the visual bookkeeping
    /// (cheap; the visual re-record itself is budgeted).</summary>
    private void ApplyEraseReplacement(
        EraseSessionEngine.Replacement replacement)
    {
        var (old, pieces) = replacement;
        if (_selected.Remove(old)) InvalidateSelectionBounds();
        if (!_inkVisuals.TryGetValue(old, out var visual)) return;
        _inkVisuals.Remove(old);
        if (!_visualMembers.TryGetValue(visual, out var members))
            members = new List<Stroke> { old };
        members.Remove(old);
        members.AddRange(pieces);
        _visualMembers[visual] = members;
        foreach (var piece in pieces) _inkVisuals[piece] = visual;
        if (_eraseDirtyVisualSet.Add(visual))
            _eraseDirtyVisuals.Add(visual);
    }

    /// <summary>Drain worker results into the UI, budgeted:
    /// replacements applied in order until the slice budget is
    /// spent; the rest wait for the next frame (mask covers
    /// their path meanwhile). Returns true when a final-data
    /// result landed.</summary>
    private bool ApplyEraseResults(double budgetMs, Stopwatch sw)
    {
        bool finalLanded = false;
        while (_eraseResults.TryPeek(out var result))
        {
            // Always make progress on the first result; after
            // that the budget rules the slice.
            if (sw.Elapsed.TotalMilliseconds >= budgetMs &&
                result.Kind == EraseResultKind.ChunkDone)
                break;
            if (!_eraseResults.TryDequeue(out result)) break;
            switch (result.Kind)
            {
                case EraseResultKind.BeginDone:
                    _eraseMaskBounds = result.Bounds;
                    break;
                case EraseResultKind.ChunkDone:
                    if (result.Replacements != null)
                        foreach (var rep in result.Replacements)
                            ApplyEraseReplacement(rep);
                    _eraseAppliedSeq = Math.Max(
                        _eraseAppliedSeq, result.Seq);
                    if (_eraseClearQueued &&
                        result.Seq >= _eraseLastSeq)
                    {
                        _eraseClearQueued = false;
                        _eraseClearMask = false;
                    }
                    break;
                case EraseResultKind.FinalData:
                    // Stale if new chunks/adopted ink arrived
                    // after the finalize request (re-touch
                    // before it landed): discard, re-request
                    // at the next drain.
                    if (result.Seq == _eraseLastSeq &&
                        result.Token == _eraseStateVersion)
                    {
                        _eraseFinalData = result.Final;
                        finalLanded = true;
                    }
                    else
                        _eraseFinalizeRequested = false;
                    break;
                case EraseResultKind.Error:
                    _eraseWorkerError = result.Error;
                    DiagSvc.AppendError(result.Error!,
                        "PageCanvas erase worker");
                    break;
            }
        }
        return finalLanded;
    }

    /// <summary>Re-record dirty visuals, budgeted between
    /// visuals (at least one per slice so it always drains;
    /// a single huge stroke's geometry is atomic, but it no
    /// longer stacks with cutting + mask in one slice).</summary>
    private void FlushDirtyEraseVisuals(
        double budgetMs = double.MaxValue, Stopwatch? sw = null)
    {
        bool first = true;
        while (_eraseDirtyVisuals.Count > 0)
        {
            if (!first && sw != null &&
                sw.Elapsed.TotalMilliseconds >= budgetMs)
                return;
            first = false;
            var visual = _eraseDirtyVisuals[0];
            _eraseDirtyVisuals.RemoveAt(0);
            _eraseDirtyVisualSet.Remove(visual);
            // Re-recording replaces a supersampled bitmap visual
            // with fresh content: release its pixel budget so a
            // long erase session does not permanently shrink the
            // canvas budget.
            if (_visualPixels.Remove(visual, out long oldPixels))
                _inkBitmapPixels -= oldPixels;
            using var dc = visual.RenderOpen();
            if (_visualMembers.TryGetValue(visual, out var members))
                foreach (var member in members)
                    ExportSvc.DrawStrokeWpf(dc, member, 1.0);
        }
        _eraseFlushedSeq = Math.Max(_eraseFlushedSeq, _eraseAppliedSeq);
        PrunePendingEraseChunks();
    }

    private void PrunePendingEraseChunks()
    {
        int drop = 0;
        while (drop < _erasePendingChunks.Count &&
               _erasePendingChunks[drop].Seq <= _eraseFlushedSeq)
            drop++;
        if (drop > 0) _erasePendingChunks.RemoveRange(0, drop);
    }

    private bool EraseDrained =>
        _eraseAppliedSeq >= _eraseLastSeq &&
        _eraseResults.IsEmpty &&
        _eraseDirtyVisuals.Count == 0;

    /// <summary>Clear-all right now (toolbar tap): every stroke
    /// on the page removed as one undo unit.</summary>
    public void ClearAllInk()
    {
        if (_eraseSnapshot != null)
        {
            FlushEraseQueue();
            FinalizeEraseSession();
        }
        if (Strokes.Count == 0) return;
        var erased = Strokes.ToList();
        Strokes = Array.Empty<Stroke>();
        _selected.Clear();
        InvalidateSelectionBounds();
        _eraseDirtyVisuals.Clear(); _eraseDirtyVisualSet.Clear();
        ClearErasePreview();
        _eraseLastScreen = null;
        _eraseLastPage = null;
        MarkInkDirty();
        InvalidateVisual();
        StrokesErased?.Invoke(erased);
    }

    /// <summary>Queue an erase position: enqueue the segment
    /// for the background cutter (page coords captured NOW, so
    /// pan/zoom while draining never moves a cut) and let the
    /// frame handler mask-preview + apply. Input handling
    /// itself does no cutting, cloning or visual work.</summary>
    private void QueueErase(Point screenPos, double radiusDip, bool partial,
                            bool newPath = false)
    {
        if (IsUnderToolbar(screenPos)) return;
        if (_eraseSnapshot == null)
            BeginEraseSession(partialOnly: partial);
        NoteInteraction(); // erasing: Linear scaling until settled
        _eraserPos = screenPos;
        if (newPath)
        {
            // Separate erase path (second finger): never draw a
            // capsule from the other finger to this one.
            _eraseLastScreen = null;
            _eraseLastPage = null;
        }
        TrackEraseVelocity(screenPos);
        if (_eraseLastScreen is { } last && (screenPos - last).Length < 2.0) // trial9: finer capsule, queue headroom (max 4)
            return; // coalesce tiny moves, coverage unchanged
        _eraseLastScreen = screenPos;
        var pagePos = ScreenToPage(screenPos);
        var fromPage = _eraseLastPage ?? pagePos;
        _eraseLastPage = pagePos;
        double scale = Math.Max(0.05, ViewScale);
        // Eraser hit radius in PAGE units: same wipe erases
        // the same ink at any zoom+pan (annotation page coords).
        double radiusPage = partial
            ? ZoomLockLogic.PageRadius(radiusDip, scale)
            : ZoomLockLogic.PageRadius(12.0,
                  Math.Max(0.2, ViewScale));
        double maxChunk = EraseWorkQueue.MaxChunkLength / scale;
        double mergeTol = EraseWorkQueue.MergeDeviationTolerance / scale;
        // UI staging chunks mirror the worker's chunking for
        // the mask + seq accounting.
        _eraseQueue.EnqueueSegment(
            fromPage.X, fromPage.Y, pagePos.X, pagePos.Y,
            radiusPage, partial, maxChunk, mergeTol);
        while (_eraseQueue.TryDequeue(out var chunk))
        {
            _erasePendingChunks.Add(chunk);
            _eraseLastSeq = chunk.Seq;
        }
        SendEraseJob(new EraseJob(EraseJobKind.Segment,
            Segment: (fromPage.X, fromPage.Y, pagePos.X, pagePos.Y,
                      radiusPage, partial, maxChunk, mergeTol)));
        HookEraseFrame();
    }

    private void TrackEraseVelocity(Point screenPos)
    {
        double now = NowMs;
        if (_eraseVelocityPos is { } prev)
        {
            double dt = now - _eraseVelocityAtMs;
            if (dt is >= 1 and <= 120)
            {
                var instant = (screenPos - prev) * (1000.0 / dt);
                _eraseVelocity = _eraseVelocity * 0.45 + instant * 0.55;
            }
            else if (dt > 120)
                _eraseVelocity = new Vector(0, 0);
        }
        _eraseVelocityPos = screenPos;
        _eraseVelocityAtMs = now;
    }

    private void HookEraseFrame()
    {
        if (_eraseSnapshot == null) return;
        if (EraseDrained && !_eraseCommitPending &&
            _eraseFinalData == null)
        {
            ClearErasePreview();
            return;
        }
        if (_eraseFrameHooked) return;
        _eraseFrameHooked = true;
        CompositionTarget.Rendering += OnEraseFrame;
    }

    /// <summary>One UI erase slice per rendered frame, hard
    /// budgeted (≤8 ms): apply worker replacements, re-record
    /// dirty visuals, refresh the pending-path mask. The heavy
    /// cutting already happened on the background worker.</summary>
    private void OnEraseFrame(object? sender, EventArgs e)
    {
        if (e is RenderingEventArgs args)
        {
            double frameMs = args.RenderingTime.TotalMilliseconds;
            if (!double.IsNaN(_eraseLastFrameMs))
            {
                double interval = frameMs - _eraseLastFrameMs;
                if (interval is >= 4 and <= 100)
                    _eraseFrameIntervalMs =
                        _eraseFrameIntervalMs * 0.7 + interval * 0.3;
            }
            _eraseLastFrameMs = frameMs;
        }
        var sw = Stopwatch.StartNew();
        double budget = EraseBudgetPolicy.BudgetMs(
            _erasePendingChunks.Count, _eraseCommitPending,
            _eraseFrameIntervalMs,
            GraphicsSvc.Profile.EraseBudgetScale);
        ApplyEraseResults(budget, sw);
        FlushDirtyEraseVisuals(budget, sw);
        // Mask refresh only if the slice still has room (a
        // one-frame-stale mask still covers the pending path;
        // flushed ink already shows its cut).
        // Trial5: mask rebuild throttled (rebuilding the
        // merged mask each frame was the lag); trial7:
        // 30 -> 16 ms so the erased preview tracks the
        // hand at frame rate without rebuilding per sample.
        if ((sw.Elapsed.TotalMilliseconds < budget * 0.6
                || !_eraseMaskShown)
            && NowMs - _eraseMaskAtMs >= 16)
        {
            _eraseMaskAtMs = NowMs;
            UpdateErasePreview();
        }
        if (_drag == DragMode.Erase || _palmActive)
            RefreshEraseOverlay();
        if (sw.Elapsed.TotalMilliseconds > 0)
            DiagSvc.EraserProcessed(
                sw.Elapsed.TotalMilliseconds,
                _erasePendingChunks.Count);
        if (_eraseWorkerError != null)
        {
            // Cutting failed: keep the ink as-is (mask cleared,
            // no undo event) rather than finalizing a guess.
            FlushDirtyEraseVisuals();
            CompositionTarget.Rendering -= OnEraseFrame;
            _eraseFrameHooked = false;
            ClearErasePreview();
            EndEraseSessionState();
            return;
        }
        if (!EraseDrained) return;
        if (_eraseCommitPending && _eraseFinalData == null &&
            !_eraseFinalizeRequested)
        {
            _eraseFinalizeRequested = true;
            SendEraseJob(new EraseJob(EraseJobKind.Finalize,
                                      Seq: _eraseLastSeq,
                                      Token: _eraseStateVersion));
            return; // final data lands next frame(s)
        }
        CompositionTarget.Rendering -= OnEraseFrame;
        _eraseFrameHooked = false;
        ClearErasePreview();
        if (_eraseCommitPending) FinalizeEraseSession();
    }

    /// <summary>Eraser motion fast path: dirty stroke visuals
    /// and the mask already invalidate only their own bounds,
    /// so a whole-canvas InvalidateVisual per frame slice
    /// (page bitmap + every layer re-rasterised on weak PCs)
    /// was pure lag. Only the duster overlay needs refreshing;
    /// when selection/laser/geometry share the overlay, fall
    /// back to the full invalidate so nothing stale remains.</summary>
    private void RefreshEraseOverlay()
    {
        if (_selected.Count > 0 || _tableLine != null ||
            _laser.Count > 0 || _rulerVisible || _protractorVisible ||
            ActiveGeoTool != GeoToolKind.None)
        {
            InvalidateVisual();
            return;
        }
        using var dc = _overlayVisual.RenderOpen();
        DrawPalmFeedback(dc);
        _overlayDrawn = _palmActive || _drag == DragMode.Erase;
    }

    /// <summary>Predicted mask tip in screen DIP while the
    /// cutter is behind and the hand is still moving fast;
    /// null otherwise. Preview only — never queued, never cut.</summary>
    private Point? PredictedEraseTip()
    {
        if (_eraseLastScreen is not { } tip) return null;
        if (NowMs - _eraseVelocityAtMs > 60) return null;
        var (x, y) = ErasePrediction.PredictedTip(
            tip.X, tip.Y, _eraseVelocity.X, _eraseVelocity.Y);
        if (Math.Abs(x - tip.X) < 0.5 && Math.Abs(y - tip.Y) < 0.5)
            return null;
        return new Point(x, y);
    }

    /// <summary>Instant preview of the pending (not yet
    /// applied/flushed) path: an opacity mask hides ink along
    /// the full pending path right now, while background cuts
    /// and budgeted visual flushes catch up. One merged
    /// polyline per radius/mode run, rebuilt only when the
    /// pending signature changed.</summary>
    private void UpdateErasePreview()
    {
        if ((_erasePendingChunks.Count == 0 && !_eraseClearMask) ||
            PageSizePt.Width <= 0)
        {
            ClearErasePreview();
            return;
        }
        var predicted = PredictedEraseTip();
        var sig = (_erasePendingChunks.Count > 0
                       ? _erasePendingChunks[0].Seq : 0,
                   _eraseLastSeq, _erasePendingChunks.Count, ViewScale,
                   Math.Round((predicted?.X ?? -1) / 4),
                   Math.Round((predicted?.Y ?? -1) / 4),
                   _eraseClearMask);
        if (_eraseMaskShown && sig == _eraseMaskSig) return;
        _eraseMaskSig = sig;
        _eraseMaskShown = true;

        var pageRect = new Rect(0, 0, PageSizePt.Width, PageSizePt.Height);
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            Brushes.White, null, new RectangleGeometry(pageRect)));

        if (_eraseClearMask)
        {
            // Clear-all pending: hide the whole ink layer until
            // the removal is applied and flushed.
            group.Children.Add(new GeometryDrawing(
                Brushes.Black, null, new RectangleGeometry(pageRect)));
            group.Freeze();
            var clearBrush = new DrawingBrush(group)
            {
                Viewbox = pageRect, Viewport = pageRect,
                ViewboxUnits = BrushMappingMode.Absolute,
                ViewportUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.Fill, TileMode = TileMode.None
            };
            clearBrush.Freeze();
            foreach (var visual in _eraseMaskedVisuals)
                visual.OpacityMask = null;
            _eraseMaskedVisuals.Clear();
            _inkVisual.OpacityMask = clearBrush;
            return;
        }

        bool haveRun = false, runPartial = true;
        double runRadiusPage = 0;
        _maskPoints.Clear();
        double dirtyMinX = double.MaxValue, dirtyMinY = double.MaxValue;
        double dirtyMaxX = double.MinValue, dirtyMaxY = double.MinValue;
        double dirtyRadius = 0;

        void FlushRun()
        {
            if (_maskPoints.Count == 0) return;
            double radiusPage = runRadiusPage
                + 2.0 / Math.Max(0.05, ViewScale);
            dirtyRadius = Math.Max(dirtyRadius, radiusPage);
            var pen = new Pen(Brushes.Black, radiusPage * 2)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            pen.Freeze();
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(_maskPoints[0], false, false);
                if (_maskPoints.Count == 1)
                    ctx.LineTo(new Point(
                        _maskPoints[0].X + 0.01, _maskPoints[0].Y),
                        true, false);
                else
                    ctx.PolyLineTo(
                        _maskPoints.GetRange(1, _maskPoints.Count - 1),
                        true, false);
            }
            geometry.Freeze();
            group.Children.Add(new GeometryDrawing(null, pen, geometry));
            _maskPoints.Clear();
        }

        void AddMaskPoint(Point pg)
        {
            dirtyMinX = Math.Min(dirtyMinX, pg.X);
            dirtyMinY = Math.Min(dirtyMinY, pg.Y);
            dirtyMaxX = Math.Max(dirtyMaxX, pg.X);
            dirtyMaxY = Math.Max(dirtyMaxY, pg.Y);
            int n = _maskPoints.Count;
            if (n >= 2)
            {
                var a = _maskPoints[n - 2];
                var b = _maskPoints[n - 1];
                double vx = pg.X - a.X, vy = pg.Y - a.Y;
                double len = Math.Sqrt(vx * vx + vy * vy);
                double cross = Math.Abs(
                    (b.X - a.X) * vy - (b.Y - a.Y) * vx);
                double dot = (b.X - a.X) * vx + (b.Y - a.Y) * vy;
                if (len > 1e-9 && cross / len < 0.1 && dot > 0)
                {
                    _maskPoints[n - 1] = pg;
                    return;
                }
            }
            if (n == 0 ||
                Math.Abs(_maskPoints[n - 1].X - pg.X) > 1e-9 ||
                Math.Abs(_maskPoints[n - 1].Y - pg.Y) > 1e-9)
                _maskPoints.Add(pg);
        }

        void MaskChunk(EraseWorkQueue.Chunk chunk)
        {
            if (!haveRun || chunk.Partial != runPartial ||
                Math.Abs(chunk.Radius - runRadiusPage) > 0.01)
            {
                FlushRun();
                haveRun = true;
                runPartial = chunk.Partial;
                runRadiusPage = chunk.Radius;
                AddMaskPoint(new Point(chunk.Ax, chunk.Ay));
            }
            AddMaskPoint(new Point(chunk.Bx, chunk.By));
        }

        foreach (var chunk in _erasePendingChunks) MaskChunk(chunk);
        if (predicted is { } tip && haveRun && runPartial)
            AddMaskPoint(ScreenToPage(tip));
        FlushRun();
        group.Freeze();
        var brush = new DrawingBrush(group)
        {
            Viewbox = pageRect,
            Viewport = pageRect,
            ViewboxUnits = BrushMappingMode.Absolute,
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.Fill,
            TileMode = TileMode.None
        };
        brush.Freeze();
        ApplyEraseMask(brush,
            dirtyMinX - dirtyRadius, dirtyMinY - dirtyRadius,
            dirtyMaxX + dirtyRadius, dirtyMaxY + dirtyRadius);
    }

    /// <summary>Dirty-region mask: the preview brush goes only
    /// on stroke visuals whose snapshot bounds intersect the
    /// pending path's dirty rectangle, so WPF rasterises the
    /// mask over those visuals' bounds instead of the whole
    /// page. Bounds come from the background worker; until
    /// they land (first frames) or when a swipe dirties most
    /// of the layer, one whole-layer mask is used
    /// (EraseMaskPolicy). Ink written while draining is not in
    /// the snapshot and never masked, matching the cut.</summary>
    private void ApplyEraseMask(Brush brush,
        double minX, double minY, double maxX, double maxY)
    {
        _maskVisualScratch.Clear();
        if (_eraseMaskBounds != null && maxX >= minX && maxY >= minY)
        {
            double reach = _eraseMaskMaxHalfWidth + 1;
            foreach (var (st, b) in _eraseMaskBounds)
            {
                if (!EraseMaskPolicy.Intersects(
                        b.MinX, b.MinY, b.MaxX, b.MaxY,
                        minX - reach, minY - reach,
                        maxX + reach, maxY + reach))
                    continue;
                if (_eraseVisualByStroke.TryGetValue(st, out var visual))
                    _maskVisualScratch.Add(visual);
            }
        }
        double dirtyArea = Math.Max(0, maxX - minX) *
                           Math.Max(0, maxY - minY);
        _eraseStats.RecordSegment(
            new WetInkSegmentLogic.SegmentRect(
                minX, minY, maxX - minX, maxY - minY)
                .Scaled(ViewScale),
            ActualWidth, ActualHeight);
        double layerArea = PageSizePt.Width * PageSizePt.Height;
        if (_eraseMaskBounds == null ||
            !EraseMaskPolicy.UsePerVisualMask(
                _maskVisualScratch.Count, dirtyArea, layerArea))
        {
            foreach (var visual in _eraseMaskedVisuals)
                visual.OpacityMask = null;
            _eraseMaskedVisuals.Clear();
            _inkVisual.OpacityMask = brush;
            return;
        }
        _inkVisual.OpacityMask = null;
        foreach (var visual in _eraseMaskedVisuals)
            if (!_maskVisualScratch.Contains(visual))
                visual.OpacityMask = null;
        foreach (var visual in _maskVisualScratch)
            visual.OpacityMask = brush;
        _eraseMaskedVisuals.Clear();
        _eraseMaskedVisuals.UnionWith(_maskVisualScratch);
    }

    private void ClearErasePreview()
    {
        if (_eraseStats.HasEvidence)
        {
            DiagSvc.Log("wetink",
                _eraseStats.Summary("page", "Eraser"));
            _eraseStats.Reset();
        }
        if (!_eraseMaskShown && _inkVisual.OpacityMask == null &&
            _eraseMaskedVisuals.Count == 0) return;
        _eraseMaskShown = false;
        _inkVisual.OpacityMask = null;
        foreach (var visual in _eraseMaskedVisuals)
            visual.OpacityMask = null;
        _eraseMaskedVisuals.Clear();
    }

    /// <summary>Drain everything now (page swap / clear-all /
    /// stroke-list replacement / export): wait for the
    /// background cutter, apply + flush all. Correctness over
    /// smoothness for these rare non-drag moments; the worker
    /// has usually already finished, so the wait is empty.</summary>
    private void FlushEraseQueue()
    {
        if (_eraseFrameHooked)
        {
            CompositionTarget.Rendering -= OnEraseFrame;
            _eraseFrameHooked = false;
        }
        if (_eraseSnapshot != null && _eraseJobs != null)
        {
            var barrier = new TaskCompletionSource();
            SendEraseJob(new EraseJob(EraseJobKind.Barrier,
                                      Barrier: barrier));
            barrier.Task.GetAwaiter().GetResult();
        }
        var sw = Stopwatch.StartNew();
        ApplyEraseResults(double.MaxValue, sw);
        FlushDirtyEraseVisuals();
        ClearErasePreview();
    }

    /// <summary>Export/close/save moments: drain any queued
    /// erase cuts and finalize the session so the host stroke
    /// list (undo/autosave/export) reflects the final ink, not
    /// the pre-erase state of a fast swipe.</summary>
    public void FlushEraseAndFinalize()
    {
        FlushEraseQueue();
        if (_eraseSnapshot != null) FinalizeEraseSession();
    }

    /// <summary>One undo unit for the whole erase drag/rub.
    /// Lifting the hand never freezes on the remainder: the
    /// frame handler drains apply/flush in budgeted slices,
    /// then finalizes (undo/autosave) when drained.</summary>
    private void CommitEraseSession()
    {
        _eraseLastScreen = null;
        _eraseLastPage = null;
        if (_eraseSnapshot == null) return;
        if (!EraseDrained || _eraseFinalData == null)
        {
            _eraseCommitPending = true;
            HookEraseFrame();
            return;
        }
        FinalizeEraseSession();
    }

    private void FinalizeEraseSession()
    {
        _eraseCommitPending = false;
        ClearErasePreview();
        if (_eraseSnapshot == null) return;
        if (_eraseFinalData == null)
        {
            // Synchronous path (page swap/export): ask the
            // worker for the final expansion and wait for it.
            FlushEraseQueue();
            if (_eraseFinalData == null && _eraseWorkerError == null)
            {
                SendEraseJob(new EraseJob(EraseJobKind.Finalize,
                                          Seq: _eraseLastSeq,
                                          Token: _eraseStateVersion));
                var barrier = new TaskCompletionSource();
                SendEraseJob(new EraseJob(EraseJobKind.Barrier,
                                          Barrier: barrier));
                barrier.Task.GetAwaiter().GetResult();
                var sw = Stopwatch.StartNew();
                ApplyEraseResults(double.MaxValue, sw);
                FlushDirtyEraseVisuals();
            }
        }
        if (_eraseFinalData is not { } data)
        {
            // Worker error: leave ink untouched, no undo event.
            EndEraseSessionState();
            InvalidateVisual();
            return;
        }
        var (final, originals, replacements) = data;
        Strokes = final;
        // Trial7: replacement visuals are vector-final;
        // no delayed supersample upgrade queue.
        EndEraseSessionState();
        if (originals.Count > 0)
        {
            if (replacements.Count > 0)
                StrokesReplaced?.Invoke(originals, replacements);
            else
                StrokesErased?.Invoke(originals);
        }
        InvalidateVisual();
    }

    private void EndEraseSessionState()
    {
        _eraseJobs?.Writer.TryComplete();
        _eraseJobs = null;
        _eraseSnapshot = null;
        _erasePendingChunks.Clear();
        _eraseQueue.Clear();
        _eraseVisualByStroke.Clear();
        _eraseMaskBounds = null;
        _eraseFinalData = null;
        _eraseFinalizeRequested = false;
        _eraseClearMask = false;
        _eraseClearQueued = false;
        _eraseLastScreen = null;
        _eraseLastPage = null;
    }

    private void EraseAt(Point screenPos)
    {
        _eraserPos = screenPos;
        DiagSvc.EraserSample(_erasePendingChunks.Count);
        switch (EraserMode)
        {
            case EraserMode.ClearAll:
                if (_eraseSnapshot == null) BeginEraseSession();
                if (_eraseSnapshot!.Count == 0 || _eraseClearQueued)
                    return;
                _eraseClearQueued = true;
                _eraseClearMask = true;
                _eraseQueue.SkipSequence();
                _eraseLastSeq++;
                SendEraseJob(new EraseJob(EraseJobKind.ClearAll,
                                          Seq: _eraseLastSeq));
                HookEraseFrame();
                return;
            case EraserMode.Stroke:
                QueueErase(screenPos, EraserRadiusDip, partial: false);
                return;
            default:
                QueueErase(screenPos, EraserRadiusDip, partial: true);
                return;
        }
    }
}
