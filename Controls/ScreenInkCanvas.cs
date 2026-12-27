using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AhsAnnotate.Models;
using AhsAnnotate.Services;
using AhsAnnotate.Foundation;

namespace AhsAnnotate.Controls;

/// <summary>
/// Transparent ink surface for screen-annotation mode: draws freehand
/// strokes (screen DIP coordinates) over whatever app is behind the
/// overlay window, plus a fading laser trail and the palm-duster
/// feedback circle. Input is handled by the host window.
/// </summary>
public sealed class ScreenInkCanvas : FrameworkElement
{
    // Foundation services (item 3), cached after first resolve
    // so the overlay writing path pays no registry lookup.
    private static IInkEngineService? _inkSvc;
    private static IInkEngineService InkSvc =>
        _inkSvc ??= AnyInkServices.Resolve<IInkEngineService>();
    private static IExportService? _exportSvc;
    private static IExportService ExportSvc =>
        _exportSvc ??= AnyInkServices.Resolve<IExportService>();
    private static IGraphicsService? _graphicsSvc;
    private static IGraphicsService GraphicsSvc =>
        _graphicsSvc ??=
            AnyInkServices.Resolve<IGraphicsService>();
    private static IDiagnosticsService? _diagSvc;
    private static IDiagnosticsService DiagSvc =>
        _diagSvc ??=
            AnyInkServices.Resolve<IDiagnosticsService>();

    public List<Stroke> Strokes { get; } = new();

    private Stroke? _current;

    /// <summary>The live stroke being laid (raw points, appended
    /// by the host). Setting it starts the incremental live
    /// renderer (first dot painted synchronously); setting null
    /// (lift commit or palm cancel) clears the live visuals at
    /// once — the committed stroke then renders from Strokes
    /// exactly as before. The host calls
    /// <see cref="NotifyLiveInkChanged"/> after appending points.</summary>
    public Stroke? Current
    {
        get => _current;
        set
        {
            if (ReferenceEquals(_current, value)) return;
            _current = value;
            ResetLiveInk();
            if (value != null) ProcessLiveInkNow();
        }
    }

    /// <summary>Laser trail points with birth time (ms tick count).</summary>
    public List<(Point P, long Born)> LaserTrail { get; } = new();

    public Point? DusterCentre { get; set; }
    public double DusterRadius { get; set; }

    private static readonly Dictionary<(string, int), Brush> BrushCache = new();
    // One child visual per committed stroke: erasing cuts ink for
    // real during the drag and swaps only affected visuals, so ink
    // disappears exactly where the hand passes (no mask, v0.6.4).
    private readonly DrawingVisual _committedVisual = new();
    private readonly Dictionary<Stroke, DrawingVisual> _strokeVisuals = new();
    private Point? _eraseLast;

    // Supersampled ink bitmaps (v0.7.16), same policy as page ink:
    // exact geometry rasterised 2-3x, Fant downscale, Tier 0 vector.
    private long _inkBitmapPixels;
    private readonly Dictionary<DrawingVisual, long> _visualPixels = new();
    private void CreditVisual(DrawingVisual v)
    {
        if (_visualPixels.Remove(v, out long px))
            _inkBitmapPixels = Math.Max(0, _inkBitmapPixels - px);
    }
    private readonly HashSet<Stroke> _pendingSupersample = new();
    private System.Windows.Threading.DispatcherTimer? _supersampleTimer;

    private DrawingVisual RecordStrokeVisual(Stroke stroke,
                                             bool supersample = true)
    {
        if (supersample &&
            GraphicsSvc.Profile.InkSupersampleFactor(
                GraphicsSvc.Tier) > 1 &&
            _inkBitmapPixels <
                GraphicsSvc.Profile.InkBitmapBudgetPixels)
        {
            var raster = SupersampledInk.TryRender(
                dc => DrawStroke(dc, stroke),
                SupersampledInk.DpiScale(this), out long pixels,
                budgetPixels: GraphicsSvc.Profile.InkBitmapBudgetPixels - _inkBitmapPixels);
            if (raster != null)
            {
                _inkBitmapPixels += pixels;
                _visualPixels[raster] = pixels;
                return raster;
            }
        }
        var visual = new DrawingVisual();
        using var dc = visual.RenderOpen();
        DrawStroke(dc, stroke);
        return visual;
    }

    /// <summary>Deferred supersample polish (perf trial, same
    /// policy as PageCanvas): commit is vector-instant, bitmap
    /// upgrade runs on idle in small batches.</summary>
    private void QueueSupersampleUpgrade(Stroke stroke)
    {
        if (GraphicsSvc.Profile.InkSupersampleFactor(
                GraphicsSvc.Tier) <= 1)
            return; // weak PC / Tier 0: vector is the final quality
        _pendingSupersample.Add(stroke);
        _supersampleTimer ??=
            new System.Windows.Threading.DispatcherTimer();
        _supersampleTimer.Stop();
        _supersampleTimer.Interval = TimeSpan.FromMilliseconds(
            GraphicsSvc.Profile.SupersampleUpgradeDelayMs);
        _supersampleTimer.Tick -= SupersampleUpgradeTick;
        _supersampleTimer.Tick += SupersampleUpgradeTick;
        _supersampleTimer.Start();
    }

    private void SupersampleUpgradeTick(object? sender, EventArgs e)
    {
        _supersampleTimer?.Stop();
        if (!PerfPolicy.CanUpgradeSupersample(
                dragActive: Current != null,
                eraseActive: false,
                pendingCount: _pendingSupersample.Count))
        {
            if (_pendingSupersample.Count > 0)
            {
                _supersampleTimer!.Interval = TimeSpan.FromMilliseconds(
                    GraphicsSvc.Profile.SupersampleUpgradeDelayMs);
                _supersampleTimer.Start();
            }
            return;
        }
        var batch = _pendingSupersample
            .Take(GraphicsSvc.Profile.SupersampleUpgradeBatch).ToList();
        foreach (var st in batch) _pendingSupersample.Remove(st);
        foreach (var st in batch)
        {
            if (!_strokeVisuals.TryGetValue(st, out var old)) continue;
            if (_visualMembers.TryGetValue(old, out var m) &&
                m.Count > 1) continue; // shared erase visual
            int index = _committedVisual.Children.IndexOf(old);
            if (index < 0) continue;
            var visual = RecordStrokeVisual(st, supersample: true);
            CreditVisual(old);
            _committedVisual.Children.RemoveAt(index);
            _committedVisual.Children.Insert(index, visual);
            _strokeVisuals[st] = visual;
            if (_visualMembers.ContainsKey(old))
            {
                _visualMembers[visual] = _visualMembers[old];
                _visualMembers.Remove(old);
            }
        }
        InvalidateVisual();
        if (_pendingSupersample.Count > 0)
        {
            _supersampleTimer!.Interval = TimeSpan.FromMilliseconds(
                GraphicsSvc.Profile.SupersampleUpgradeBatchDelayMs);
            _supersampleTimer.Start();
        }
    }

    private void SyncCommittedKey()
    {
        int hash = 17;
        foreach (var st in Strokes)
            hash = hash * 31 + System.Runtime.CompilerServices
                .RuntimeHelpers.GetHashCode(st);
        _committedKey = (Strokes.Count, 0, hash, ActualWidth, ActualHeight);
    }

    private readonly Dictionary<Stroke,
        (double MinX, double MinY, double MaxX, double MaxY)> _boundsCache = new();
    private readonly Dictionary<DrawingVisual, List<Stroke>> _visualMembers = new();

    // Background cutting, same as PageCanvas: the heavy
    // capsule cuts/cloning run sequentially on a worker
    // (EraseSessionEngine); the UI enqueues segments,
    // mask-previews the pending path instantly, and applies
    // replacements + re-records dirty visuals in budgeted
    // frame slices (≤8 ms). Cutting synchronously in the
    // input handler was the indivisible-slice stall.
    private readonly EraseWorkQueue _eraseQueue = new();
    private readonly List<EraseWorkQueue.Chunk> _erasePendingChunks = new();
    private HashSet<Stroke>? _eraseSessionStrokes;
    private bool _eraseFrameHooked;
    private readonly HashSet<DrawingVisual> _eraseDirtyVisualSet = new();
    private readonly List<DrawingVisual> _eraseDirtyVisuals = new();
    private double _eraseFrameIntervalMs = 16.7;
    private double _eraseLastFrameMs = double.NaN;
    private bool _eraseMaskShown;
    private readonly WetInkSegmentStats _eraseStats = new();
    private readonly HashSet<DrawingVisual> _eraseMaskedVisuals = new();
    private readonly HashSet<DrawingVisual> _maskVisualScratch = new();
    private (long First, long Last, int Count,
             double W, double H, double PredX, double PredY) _eraseMaskSig;
    private Point? _eraseVelocityPos;
    private double _eraseVelocityAtMs;
    private Vector _eraseVelocity; // DIP per second, smoothed
    private readonly List<Point> _maskPoints = new();
    private static double NowMs => Environment.TickCount64;

    private enum EraseJobKind { Begin, Segment, Barrier }
    private sealed record EraseJob(
        EraseJobKind Kind,
        List<Stroke>? Snapshot = null,
        (double Ax, double Ay, double Bx, double By,
         double Radius) Segment = default,
        TaskCompletionSource? Barrier = null);
    private sealed record EraseResult(
        long Seq,
        List<EraseSessionEngine.Replacement>? Replacements = null,
        IReadOnlyDictionary<Stroke,
            (double MinX, double MinY, double MaxX, double MaxY)>?
            Bounds = null,
        Exception? Error = null);

    private System.Threading.Channels.Channel<EraseJob>? _eraseJobs;
    private readonly System.Collections.Concurrent
        .ConcurrentQueue<EraseResult> _eraseResults = new();
    private long _eraseLastSeq;
    private long _eraseAppliedSeq;
    private long _eraseFlushedSeq;
    private Exception? _eraseWorkerError;
    private readonly Dictionary<Stroke, DrawingVisual>
        _eraseVisualByStroke = new();
    private IReadOnlyDictionary<Stroke,
        (double MinX, double MinY, double MaxX, double MaxY)>?
        _eraseMaskBounds;
    private double _eraseMaskMaxHalfWidth;

    /// <summary>True while queued erase work is still draining
    /// (cutting, applying, or visual flush).</summary>
    public bool ErasePending =>
        _eraseAppliedSeq < _eraseLastSeq ||
        !_eraseResults.IsEmpty ||
        _eraseDirtyVisuals.Count > 0;

    /// <summary>Raised when the erase queue fully drains (the host
    /// defers its undo commit until then after a fast swipe).</summary>
    public event Action? EraseQueueDrained;

    /// <summary>Queue a partial-erase segment for the
    /// background cutter; ink under the pending path is
    /// masked instantly by the frame handler. Returns true
    /// if work was queued.</summary>
    public bool PartialEraseSegment(Point centre, double radius)
    {
        TrackEraseVelocity(centre);
        var from = _eraseLast ?? centre;
        if (_eraseLast is { } last && (centre - last).Length < 2) return false;
        _eraseLast = centre;
        // Only ink that existed when this erase began can be cut:
        // writing while the queue drains never loses new ink.
        if (_eraseSessionStrokes == null)
        {
            _eraseSessionStrokes = new HashSet<Stroke>(Strokes);
            _eraseQueue.Clear();
            _eraseQueue.ResetSequence();
            _erasePendingChunks.Clear();
            _eraseLastSeq = 0;
            _eraseAppliedSeq = 0;
            _eraseFlushedSeq = 0;
            _eraseWorkerError = null;
            _eraseMaskBounds = null;
            _eraseVisualByStroke.Clear();
            _eraseMaskMaxHalfWidth = 0;
            _eraseVelocity = new Vector(0, 0);
            foreach (var st in Strokes)
            {
                _eraseMaskMaxHalfWidth = Math.Max(
                    _eraseMaskMaxHalfWidth, st.Width / 2);
                if (_strokeVisuals.TryGetValue(st, out var visual))
                    _eraseVisualByStroke[st] = visual;
            }
            _eraseJobs = System.Threading.Channels.Channel
                .CreateUnbounded<EraseJob>();
            var jobs = _eraseJobs;
            var results = _eraseResults;
            _ = Task.Run(() => EraseWorkerLoop(jobs, results));
            jobs.Writer.TryWrite(new EraseJob(EraseJobKind.Begin,
                                              Snapshot: Strokes.ToList()));
        }
        _eraseQueue.EnqueueSegment(
            from.X, from.Y, centre.X, centre.Y, radius, partial: true);
        while (_eraseQueue.TryDequeue(out var chunk))
        {
            _erasePendingChunks.Add(chunk);
            _eraseLastSeq = chunk.Seq;
        }
        _eraseJobs?.Writer.TryWrite(new EraseJob(
            EraseJobKind.Segment,
            Segment: (from.X, from.Y, centre.X, centre.Y, radius)));
        HookEraseFrame();
        return true;
    }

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
                results.Enqueue(new EraseResult(chunk.Seq,
                    engine?.CutChunk(chunk)
                    ?? new List<EraseSessionEngine.Replacement>()));
            }
        }
        try
        {
            var reader = jobs.Reader;
            while (reader.WaitToReadAsync().AsTask()
                       .GetAwaiter().GetResult())
            {
                while (reader.TryRead(out var job))
                {
                    switch (job.Kind)
                    {
                        case EraseJobKind.Begin:
                            engine = new EraseSessionEngine(
                                job.Snapshot ?? new List<Stroke>());
                            results.Enqueue(new EraseResult(0,
                                Bounds: engine.SnapshotBounds));
                            break;
                        case EraseJobKind.Segment:
                            var s = job.Segment;
                            queue.EnqueueSegment(
                                s.Ax, s.Ay, s.Bx, s.By, s.Radius,
                                partial: true);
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
            while (jobs.Reader.TryRead(out var pending))
                pending.Barrier?.TrySetResult();
            results.Enqueue(new EraseResult(0, Error: ex));
        }
    }

    private void TrackEraseVelocity(Point centre)
    {
        double now = NowMs;
        if (_eraseVelocityPos is { } prev)
        {
            double dt = now - _eraseVelocityAtMs;
            if (dt is >= 1 and <= 120)
            {
                var instant = (centre - prev) * (1000.0 / dt);
                _eraseVelocity = _eraseVelocity * 0.45 + instant * 0.55;
            }
            else if (dt > 120)
                _eraseVelocity = new Vector(0, 0);
        }
        _eraseVelocityPos = centre;
        _eraseVelocityAtMs = now;
    }

    private void HookEraseFrame()
    {
        if (!ErasePending)
        {
            EndEraseSession();
            ClearErasePreview();
            EraseQueueDrained?.Invoke();
            return;
        }
        if (_eraseFrameHooked) return;
        _eraseFrameHooked = true;
        CompositionTarget.Rendering += OnEraseFrame;
    }

    private void EndEraseSession()
    {
        _eraseJobs?.Writer.TryComplete();
        _eraseJobs = null;
        _eraseSessionStrokes = null;
        _erasePendingChunks.Clear();
        _eraseVisualByStroke.Clear();
        _eraseMaskBounds = null;
    }

    /// <summary>One budgeted UI slice per frame (≤8 ms):
    /// apply replacements, flush dirty visuals, refresh mask.</summary>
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
            _erasePendingChunks.Count,
            drainingAfterLift: _eraseLast == null,
            _eraseFrameIntervalMs,
            GraphicsSvc.Profile.EraseBudgetScale);
        bool changed = ApplyEraseResults(budget, sw);
        FlushDirtyEraseVisuals(budget, sw);
        if (sw.Elapsed.TotalMilliseconds < budget || !_eraseMaskShown)
            UpdateErasePreview();
        if (changed) { SyncCommittedKey(); InvalidateVisual(); }
        if (_eraseWorkerError != null)
        {
            FlushDirtyEraseVisuals();
            CompositionTarget.Rendering -= OnEraseFrame;
            _eraseFrameHooked = false;
            EndEraseSession();
            ClearErasePreview();
            EraseQueueDrained?.Invoke();
            return;
        }
        if (ErasePending) return;
        CompositionTarget.Rendering -= OnEraseFrame;
        _eraseFrameHooked = false;
        EndEraseSession();
        ClearErasePreview();
        EraseQueueDrained?.Invoke();
    }

    private bool ApplyEraseResults(double budgetMs, Stopwatch sw)
    {
        bool changed = false;
        while (_eraseResults.TryPeek(out var result))
        {
            if (sw.Elapsed.TotalMilliseconds >= budgetMs &&
                result.Replacements != null)
                break;
            if (!_eraseResults.TryDequeue(out result)) break;
            if (result.Bounds != null) _eraseMaskBounds = result.Bounds;
            if (result.Error != null)
            {
                _eraseWorkerError = result.Error;
                DiagSvc.AppendError(result.Error,
                    "ScreenInkCanvas erase worker");
            }
            if (result.Replacements != null)
            {
                foreach (var (old, pieces) in result.Replacements)
                {
                    int i = Strokes.IndexOf(old);
                    if (i >= 0)
                    {
                        Strokes.RemoveAt(i);
                        Strokes.InsertRange(i, pieces);
                    }
                    _boundsCache.Remove(old);
                    if (_strokeVisuals.TryGetValue(old, out var visual))
                    {
                        _strokeVisuals.Remove(old);
                        if (!_visualMembers.TryGetValue(
                                visual, out var members))
                            members = new List<Stroke> { old };
                        members.Remove(old);
                        members.AddRange(pieces);
                        _visualMembers[visual] = members;
                        foreach (var piece in pieces)
                            _strokeVisuals[piece] = visual;
                        if (_eraseDirtyVisualSet.Add(visual))
                            _eraseDirtyVisuals.Add(visual);
                    }
                    changed = true;
                }
                _eraseAppliedSeq = Math.Max(_eraseAppliedSeq, result.Seq);
            }
        }
        return changed;
    }

    /// <summary>Re-record dirty visuals, budgeted between
    /// visuals (at least one per slice so it always drains).</summary>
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
            CreditVisual(visual); // re-recorded as vector below
            using var dc = visual.RenderOpen();
            if (_visualMembers.TryGetValue(visual, out var members))
                foreach (var member in members) DrawStroke(dc, member);
        }
        _eraseFlushedSeq = Math.Max(_eraseFlushedSeq, _eraseAppliedSeq);
        int drop = 0;
        while (drop < _erasePendingChunks.Count &&
               _erasePendingChunks[drop].Seq <= _eraseFlushedSeq)
            drop++;
        if (drop > 0) _erasePendingChunks.RemoveRange(0, drop);
    }

    /// <summary>Predicted mask tip while the cutter is behind
    /// and moving fast; preview only, never queued or cut.</summary>
    private Point? PredictedEraseTip()
    {
        if (_eraseLast is not { } tip) return null;
        if (NowMs - _eraseVelocityAtMs > 60) return null;
        var (x, y) = ErasePrediction.PredictedTip(
            tip.X, tip.Y, _eraseVelocity.X, _eraseVelocity.Y);
        if (Math.Abs(x - tip.X) < 0.5 && Math.Abs(y - tip.Y) < 0.5)
            return null;
        return new Point(x, y);
    }

    /// <summary>Instant mask preview of the pending path: ONE
    /// merged polyline, rebuilt only when the pending
    /// signature changed.</summary>
    private void UpdateErasePreview()
    {
        if (_erasePendingChunks.Count == 0 || ActualWidth <= 0)
        {
            ClearErasePreview();
            return;
        }
        var predicted = PredictedEraseTip();
        var sig = (_erasePendingChunks[0].Seq, _eraseLastSeq,
                   _erasePendingChunks.Count,
                   ActualWidth, ActualHeight,
                   Math.Round((predicted?.X ?? -1) / 4),
                   Math.Round((predicted?.Y ?? -1) / 4));
        if (_eraseMaskShown && sig == _eraseMaskSig) return;
        _eraseMaskSig = sig;
        _eraseMaskShown = true;

        var rect = new Rect(0, 0, ActualWidth, ActualHeight);
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            Brushes.White, null, new RectangleGeometry(rect)));

        bool haveRun = false;
        double runRadius = 0;
        _maskPoints.Clear();
        double dirtyMinX = double.MaxValue, dirtyMinY = double.MaxValue;
        double dirtyMaxX = double.MinValue, dirtyMaxY = double.MinValue;
        double dirtyRadius = 0;

        void FlushRun()
        {
            if (_maskPoints.Count == 0) return;
            dirtyRadius = Math.Max(dirtyRadius, runRadius + 2);
            var pen = new Pen(Brushes.Black, (runRadius + 2) * 2)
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
                if (len > 1e-9 && cross / len < 0.15 && dot > 0)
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
            if (!haveRun || Math.Abs(chunk.Radius - runRadius) > 0.01)
            {
                FlushRun();
                haveRun = true;
                runRadius = chunk.Radius;
                AddMaskPoint(new Point(chunk.Ax, chunk.Ay));
            }
            AddMaskPoint(new Point(chunk.Bx, chunk.By));
        }

        foreach (var chunk in _erasePendingChunks) MaskChunk(chunk);
        if (predicted is { } tip && haveRun) AddMaskPoint(tip);
        FlushRun();
        group.Freeze();
        var brush = new DrawingBrush(group)
        {
            Viewbox = rect,
            Viewport = rect,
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

    /// <summary>Dirty-region mask (see PageCanvas): brush only
    /// on stroke visuals touching the pending path's dirty
    /// rectangle; bounds from the worker, whole-layer fallback
    /// until they land or for huge swipes.</summary>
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
                minX, minY, maxX - minX, maxY - minY),
            ActualWidth, ActualHeight);
        if (_eraseMaskBounds == null ||
            !EraseMaskPolicy.UsePerVisualMask(
                _maskVisualScratch.Count, dirtyArea,
                ActualWidth * ActualHeight))
        {
            foreach (var visual in _eraseMaskedVisuals)
                visual.OpacityMask = null;
            _eraseMaskedVisuals.Clear();
            _committedVisual.OpacityMask = brush;
            return;
        }
        _committedVisual.OpacityMask = null;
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
                _eraseStats.Summary("screen", "Eraser"));
            _eraseStats.Reset();
        }
        if (!_eraseMaskShown && _committedVisual.OpacityMask == null &&
            _eraseMaskedVisuals.Count == 0) return;
        _eraseMaskShown = false;
        _committedVisual.OpacityMask = null;
        foreach (var visual in _eraseMaskedVisuals)
            visual.OpacityMask = null;
        _eraseMaskedVisuals.Clear();
    }

    /// <summary>Drain everything now (screenshot/clear moments):
    /// wait for the background cutter, apply + flush all.</summary>
    public void FlushEraseQueue()
    {
        if (_eraseFrameHooked)
        {
            CompositionTarget.Rendering -= OnEraseFrame;
            _eraseFrameHooked = false;
        }
        if (_eraseJobs != null)
        {
            var barrier = new TaskCompletionSource();
            _eraseJobs.Writer.TryWrite(new EraseJob(
                EraseJobKind.Barrier, Barrier: barrier));
            barrier.Task.GetAwaiter().GetResult();
        }
        var sw = Stopwatch.StartNew();
        bool changed = ApplyEraseResults(double.MaxValue, sw);
        FlushDirtyEraseVisuals();
        if (changed) SyncCommittedKey();
        EndEraseSession();
        _eraseLast = null;
        ClearErasePreview();
        EraseQueueDrained?.Invoke();
    }

    public void EndEraseSegment() => _eraseLast = null;

    private (int Count, int Points, int Hash, double W, double H) _committedKey;
    private static readonly Brush HitBrush = FrozenBrush(Color.FromArgb(1, 0, 0, 0));
    private static Brush FrozenBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    // Incremental live ink visuals, above committed ink (the
    // live stroke is the newest ink; on lift it becomes the
    // topmost committed stroke, so no colour pop at crossings).
    // _livePrefixVisual holds retained chunk visuals for the
    // immutable smoothed prefix; _liveTipVisual is the one
    // bounded tip window re-recorded per display frame. Updating
    // child visuals dirties only their bounds — the old path
    // invalidated the whole element and re-smoothed/re-outlined
    // the entire live stroke in OnRender per sample (O(n^2)
    // over a long overlay stroke, full-screen repaint).
    // Wet-ink group (item 2): prefix segments + tip under
    // one group opacity, same as the page canvas —
    // highlighter segments are opaque geometry, the group
    // carries translucency once, joints cannot dash.
    private readonly DrawingVisual _liveGroupVisual = new();
    private readonly DrawingVisual _livePrefixVisual = new();
    private readonly DrawingVisual _liveTipVisual = new();
    private readonly WetInkSegmentStats _wetStats = new();
    private string _wetTool = "Pen";

    // Incremental live-ink state (ScreenLiveInkLogic has the
    // planning maths). Smoothed segment samples are generated
    // once, one raw sample behind the hand; samples a holdback
    // arc behind the tip emit into retained prefix chunks and
    // never change again; the rest (pending + straight tail to
    // the last raw point) is the bounded tip redrawn per frame.
    // Prefix + tip together are exactly the SmoothLive curve
    // the old whole-stroke redraw painted, and lift still
    // commits SmoothLive(all raw) verbatim.
    private bool _liveStarted;
    private bool _liveEmitted; // a prefix chunk exists
    private int _liveNextSegment = 1; // next raw index to segment
    private int _liveRawSeen;
    private InkPoint? _liveAnchor; // last emitted sample (or raw0)
    private InkPoint? _livePrevCenter; // sample before the anchor
    private double _liveAnchorArc; // arc from stroke start to anchor
    private (double X, double Y) _liveAnchorLeft, _liveAnchorRight;
    private readonly List<InkPoint> _livePending = new();
    private readonly InkSampleBuffer _liveSampleBuffer = new();
    private double[] _liveArcScratch = new double[256];
    private bool _liveFrameHooked;

    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _committedVisual : _liveGroupVisual;

    public ScreenInkCanvas()
    {
        AddVisualChild(_committedVisual);
        AddVisualChild(_liveGroupVisual);
        _liveGroupVisual.Children.Add(_livePrefixVisual);
        _liveGroupVisual.Children.Add(_liveTipVisual);
        IsManipulationEnabled = false;
        // PalmFormula: manipulation eaten at the canvas so
        // pinch/zoom/pan can never rise to the window/shell
        // from the overlay surface (both multitouch modes;
        // pinch zoom is handled manually from touch events).
        ManipulationStarting += (_, e) =>
        { e.Cancel(); e.Handled = true; };
        ManipulationDelta += (_, e) =>
        { e.Cancel(); e.Handled = true; };
        ManipulationCompleted += (_, e) => e.Handled = true;
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
        RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified); // AA on
        // Grayscale AA, never ClearType RGB fringe (same as page).
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        // Supersampled ink bitmaps downscale with Fant only.
        RenderOptions.SetBitmapScalingMode(
            _committedVisual, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(
            this, BitmapScalingMode.HighQuality);
    }

    private static Brush BrushFor(Stroke stroke)
    {
        double opacity = stroke.EffectiveOpacity;
        var key = (stroke.Color + (stroke.IsHighlighterInk ? "|h" : "|p"),
                   (int)Math.Round(Math.Clamp(opacity, 0.05, 1) * 100));
        if (BrushCache.TryGetValue(key, out var cached)) return cached;
        Color color;
        try { color = (Color)ColorConverter.ConvertFromString(stroke.Color); }
        catch { color = Colors.Red; }
        // Pen ink 100% opaque, colour alpha included; only the
        // highlighter keeps translucency.
        if (!stroke.IsHighlighterInk) color.A = 255;
        var brush = new SolidColorBrush(color) { Opacity = Math.Clamp(opacity, 0.05, 1) };
        brush.Freeze();
        if (BrushCache.Count > 64) BrushCache.Clear();
        BrushCache[key] = brush;
        return brush;
    }

    /// <summary>Wet segment/tip brush: always opaque; the
    /// live group's opacity carries highlighter alpha once
    /// (InkSvc.GroupOpacity), exactly like the
    /// page canvas. Committed ink keeps BrushFor.</summary>
    private static Brush LiveBrushFor(Stroke stroke)
    {
        Color color;
        try { color = (Color)ColorConverter.ConvertFromString(stroke.Color); }
        catch { color = Colors.Red; }
        color.A = InkSvc.SegmentBrushAlpha;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(HitBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));
        RefreshCommitted();
        // Live stroke is NOT drawn here: it lives in the retained
        // prefix/tip child visuals (see NotifyLiveInkChanged), so
        // writing never invalidates this whole element or
        // re-smooths the stroke. Laser/duster stay in OnRender
        // exactly as before (under committed ink).

        // Laser: fading red glow dots, newest brightest.
        long now = Environment.TickCount64;
        foreach (var (p, born) in LaserTrail)
        {
            double age = (now - born) / 900.0;
            if (age >= 1) continue;
            double r = 7 * (1 - age) + 2;
            int bucket = (int)Math.Round((1 - age) * 16);
            dc.DrawEllipse(LaserBrush(bucket, glow: true), null, p,
                           r * 1.9, r * 1.9);
            dc.DrawEllipse(LaserBrush(bucket, glow: false), null, p, r, r);
        }

        if (DusterCentre is { } c && DusterRadius > 0)
            DusterGlyph.Draw(dc, c, DusterRadius);
    }

    private static readonly Brush[] LaserGlowBrushes =
        Enumerable.Range(0, 17).Select(i => FrozenBrush(Color.FromArgb(
            (byte)(90.0 * i / 16), 0xDC, 0x26, 0x26))).ToArray();
    private static readonly Brush[] LaserCoreBrushes =
        Enumerable.Range(0, 17).Select(i => FrozenBrush(Color.FromArgb(
            (byte)(255.0 * i / 16), 0xEF, 0x44, 0x44))).ToArray();
    private static Brush LaserBrush(int bucket, bool glow) =>
        (glow ? LaserGlowBrushes : LaserCoreBrushes)
            [Math.Clamp(bucket, 0, 16)];

    private void RefreshCommitted()
    {
        int hash = 17;
        foreach (var st in Strokes)
            hash = hash * 31 + System.Runtime.CompilerServices
                .RuntimeHelpers.GetHashCode(st);
        var key = (Strokes.Count, 0, hash, ActualWidth, ActualHeight);
        if (key == _committedKey) return;
        _committedKey = key;
        // Incremental (perf trial): reuse visuals of strokes
        // already recorded instead of re-rasterising every
        // committed stroke on each lift (the overlay hitch grew
        // with stroke count). Children.Clear disconnects them;
        // survivors are re-added below in order.
        var reusable = new Dictionary<Stroke, DrawingVisual>(
            _strokeVisuals);
        // A visual shared by several erase pieces draws them all;
        // reusing it for the first piece and re-recording the
        // rest drew those pieces twice. Only sole-member visuals
        // are reusable; shared pieces record fresh.
        var useCount = new Dictionary<DrawingVisual, int>();
        foreach (var v in reusable.Values)
            useCount[v] = useCount.GetValueOrDefault(v) + 1;
        var keptVisuals = new HashSet<DrawingVisual>();
        foreach (var stroke in Strokes)
            if (reusable.TryGetValue(stroke, out var kv)
                && useCount[kv] == 1)
                keptVisuals.Add(kv);
        foreach (var v in useCount.Keys)
            if (!keptVisuals.Contains(v)) CreditVisual(v);
        _committedVisual.Children.Clear();
        // Near-invisible full-canvas rect: committed bounds are
        // exactly the canvas, so the erase-preview mask aligns.
        var boundsVisual = new DrawingVisual();
        using (var bdc = boundsVisual.RenderOpen())
            bdc.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), null,
                new Rect(0, 0, ActualWidth, ActualHeight));
        _committedVisual.Children.Add(boundsVisual);
        _strokeVisuals.Clear();
        _eraseMaskedVisuals.Clear();
        _visualMembers.Clear();
        _boundsCache.Clear();
        _eraseDirtyVisuals.Clear();
        _eraseDirtyVisualSet.Clear();
        foreach (var stroke in Strokes)
        {
            if (reusable.TryGetValue(stroke, out var kept) &&
                keptVisuals.Contains(kept) &&
                VisualTreeHelper.GetParent(kept) == null)
            {
                _strokeVisuals[stroke] = kept;
                _visualMembers[kept] = new List<Stroke> { stroke };
                _committedVisual.Children.Add(kept);
                continue;
            }
            // New ink: vector now, supersample polish on idle.
            var visual = RecordStrokeVisual(stroke,
                                            supersample: false);
            _strokeVisuals[stroke] = visual;
            _committedVisual.Children.Add(visual);
            QueueSupersampleUpgrade(stroke);
        }
    }

    // ----- Incremental live ink -----
    //
    // Frame-coalesced: the host appends raw points on every
    // input event and calls NotifyLiveInkChanged; rendering
    // work runs at most once per display frame and costs
    // O(new samples + bounded tip), never O(whole stroke).
    // No prediction: the tip ends exactly at the last raw
    // point, as the old whole-stroke redraw did.

    /// <summary>Raw points were appended to Current. The first
    /// contact paints synchronously (instant dot); later samples
    /// coalesce into the next display frame.</summary>
    public void NotifyLiveInkChanged()
    {
        if (_current == null) return;
        if (!_liveStarted) { ProcessLiveInkNow(); return; }
        if (_liveFrameHooked) return;
        _liveFrameHooked = true;
        CompositionTarget.Rendering += OnLiveFrame;
    }

    private void OnLiveFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnLiveFrame;
        _liveFrameHooked = false;
        if (_current != null) ProcessLiveInkNow();
    }

    private void ResetLiveInk()
    {
        if (_liveFrameHooked)
        {
            CompositionTarget.Rendering -= OnLiveFrame;
            _liveFrameHooked = false;
        }
        if (_wetStats.HasEvidence)
            DiagSvc.Log("wetink",
                _wetStats.Summary("screen", _wetTool));
        _wetStats.Reset();
        _liveGroupVisual.Opacity = 1.0;
        _livePrefixVisual.Children.Clear();
        using (_liveTipVisual.RenderOpen()) { }
        _livePending.Clear();
        _liveStarted = false;
        _liveEmitted = false;
        _liveNextSegment = 1;
        _liveRawSeen = 0;
        _liveAnchor = null;
        _livePrevCenter = null;
        _liveAnchorArc = 0;
    }

    private static double LiveDist(InkPoint a, InkPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Generate newly-immutable curve segments, emit
    /// the prefix that is a holdback behind the tip, redraw the
    /// bounded tip. Synchronous flush; normally frame-coalesced
    /// through NotifyLiveInkChanged.</summary>
    private void ProcessLiveInkNow()
    {
        var stroke = _current;
        if (stroke == null || stroke.Points.Count == 0)
        {
            using (_liveTipVisual.RenderOpen()) { }
            return;
        }
        var pts = stroke.Points;
        // Points replaced/shrunk under us (no host path does
        // this): rebuild rather than paint a stale prefix.
        if (pts.Count < _liveRawSeen) ResetLiveInk();
        if (!_liveStarted)
        {
            _liveAnchor = pts[0].Clone();
            _liveStarted = true;
            _wetTool = stroke.IsHighlighterInk
                ? "Highlighter" : "Pen";
            Color c;
            try { c = (Color)ColorConverter.ConvertFromString(stroke.Color); }
            catch { c = Colors.Red; }
            _liveGroupVisual.Opacity =
                InkSvc.GroupOpacity(
                    stroke.IsHighlighterInk, c.A,
                    stroke.EffectiveOpacity);
        }
        // Segment i needs raw[i+1]; each segment is generated
        // exactly once and can never change afterwards.
        while (_liveNextSegment <= pts.Count - 2)
        {
            int i = _liveNextSegment++;
            _liveSampleBuffer.Reset();
            InkSvc.WriteSegmentSamples(
                pts[i - 1], pts[i], pts[i + 1], isFirst: i == 1,
                _liveSampleBuffer);
            for (int j = 0; j < _liveSampleBuffer.Count; j++)
                _livePending.Add(_liveSampleBuffer[j].ToPoint());
        }
        // Straight tail from the last curve point to the last
        // raw point: the only part SmoothLive revises as new
        // points arrive, and it is at most half a raw segment.
        var tail = pts.Count >= 2
            ? ScreenLiveInkLogic.TailSamples(
                _livePending.Count > 0 ? _livePending[^1]
                                       : _liveAnchor!,
                pts[^1])
            : new List<InkPoint>();

        if (_liveArcScratch.Length < _livePending.Count)
            Array.Resize(ref _liveArcScratch,
                Math.Max(_livePending.Count,
                         _liveArcScratch.Length * 2));
        double pendingArc = 0;
        var prev = _liveAnchor!;
        for (int i = 0; i < _livePending.Count; i++)
        {
            pendingArc += LiveDist(prev, _livePending[i]);
            _liveArcScratch[i] = pendingArc;
            prev = _livePending[i];
        }
        double tailArc = 0;
        foreach (var t in tail)
        {
            tailArc += LiveDist(prev, t);
            prev = t;
        }
        double totalArc = _liveAnchorArc + pendingArc + tailArc;

        int emit = ScreenLiveInkLogic.EmitCount(
            new ArraySegment<double>(
                _liveArcScratch, 0, _livePending.Count),
            pendingArc + tailArc,
            ScreenLiveInkLogic.HoldbackArc(
                stroke.Width, stroke.Profile,
                stroke.PressureSensitive),
            ScreenLiveInkLogic.MinBatchArc(stroke.IsHighlighterInk),
            maxPending: 240);
        // Highlighter emits opaque segments under the group
        // opacity on the same path as pen — no whole-stroke
        // redraw, no translucent chunk joints.
        if (emit > 0) EmitLiveChunk(emit, totalArc);
        DrawLiveTip(tail, totalArc);
        _liveRawSeen = pts.Count;
    }

    /// <summary>Retain the oldest <paramref name="emit"/> pending
    /// samples as one prefix chunk visual. Their sections are
    /// the final committed sections (same InkGeometry.Sections,
    /// end taper already 1 by the holdback rule, central-
    /// difference normals from the true neighbours), so emitted
    /// ink never changes shape on lift. Opaque pen overlaps one
    /// sample quad into the tip to hide the joint; translucent
    /// highlighter abuts exactly — overlap would double-darken
    /// a band at every joint.</summary>
    private void EmitLiveChunk(int emit, double totalArc)
    {
        var stroke = _current!;
        var centers = new List<InkPoint>(emit + 3);
        if (_livePrevCenter != null) centers.Add(_livePrevCenter);
        int anchorIdx = centers.Count;
        centers.Add(_liveAnchor!);
        for (int i = 0; i < emit; i++) centers.Add(_livePending[i]);
        InkPoint? lookahead =
            emit < _livePending.Count ? _livePending[emit] : null;
        if (lookahead != null) centers.Add(lookahead);

        double prevDist = _livePrevCenter != null
            ? LiveDist(_livePrevCenter, _liveAnchor!) : 0;
        var sections = InkGeometry.Sections(
            centers, stroke.Width, stroke.Profile,
            Math.Max(0, _liveAnchorArc - prevDist), totalArc,
            stroke.PressureSensitive);
        int endIdx = anchorIdx + emit; // new anchor section
        int geoEnd = !stroke.IsHighlighterInk && lookahead != null
            ? endIdx + 1 : endIdx;
        var lefts = new List<(double X, double Y)>(
            geoEnd - anchorIdx + 1);
        var rights = new List<(double X, double Y)>(
            geoEnd - anchorIdx + 1);
        for (int i = anchorIdx; i <= geoEnd; i++)
        {
            lefts.Add(sections[i].Left);
            rights.Add(sections[i].Right);
        }
        if (_liveEmitted)
        {
            // Exact joint with the previous chunk.
            lefts[0] = _liveAnchorLeft;
            rights[0] = _liveAnchorRight;
        }
        var brush = LiveBrushFor(stroke);
        _wetStats.RecordSegment(
            InkSvc.BoundsOf(lefts, rights),
            ActualWidth, ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawGeometry(brush, null,
                ExportSvc.SmoothOpenRibbonGeometry(lefts, rights));
            if (!_liveEmitted)
                DrawLiveCap(dc, brush, _liveAnchor!,
                    lefts[0], rights[0],
                    _liveAnchor!.X - centers[anchorIdx + 1].X,
                    _liveAnchor!.Y - centers[anchorIdx + 1].Y,
                    sections[anchorIdx].HalfWidth);
        }
        _livePrefixVisual.Children.Add(visual);
        // Bake many chunks into one retained visual so a very
        // long stroke cannot grow the visual tree without bound
        // (same policy as PageCanvas; drawings replay in order,
        // translucent abutments composite identically).
        if (_livePrefixVisual.Children.Count >
            InkSvc.MaxSegmentVisuals)
            BakeLivePrefix();

        _livePrevCenter = emit >= 2
            ? _livePending[emit - 2] : _liveAnchor;
        _liveAnchor = _livePending[emit - 1];
        _liveAnchorArc += _liveArcScratch[emit - 1];
        _liveAnchorLeft = sections[endIdx].Left;
        _liveAnchorRight = sections[endIdx].Right;
        _livePending.RemoveRange(0, emit);
        _liveEmitted = true;
    }

    private void BakeLivePrefix()
    {
        var baked = new DrawingVisual();
        using (var dc = baked.RenderOpen())
            foreach (DrawingVisual child in
                     _livePrefixVisual.Children)
                dc.DrawDrawing(child.Drawing);
        _livePrefixVisual.Children.Clear();
        _livePrefixVisual.Children.Add(baked);
    }

    /// <summary>Redraw the bounded tip window in place: anchor +
    /// pending samples + tail, with the current total length so
    /// its end taper is already the final taper. Sections are
    /// the same InkGeometry.Sections committed ink uses; the
    /// anchor edge is pinned to the emitted chunk's edge.</summary>
    private void DrawLiveTip(List<InkPoint> tail, double totalArc)
    {
        var stroke = _current!;
        using var dc = _liveTipVisual.RenderOpen();
        if (stroke.Points.Count == 1 && _livePending.Count == 0
            && tail.Count == 0 && !_liveEmitted)
        {
            // Instant dot at final dot size (same radius the old
            // whole-stroke DrawStroke used for a single point).
            var p = stroke.Points[0];
            double r = stroke.PressureSensitive
                ? InkGeometry.HalfWidth(
                    stroke.Width, p.P, stroke.Profile)
                : Math.Max(0.5, stroke.Width / 2);
            _wetStats.RecordTip(new WetInkSegmentLogic.SegmentRect(
                p.X - r, p.Y - r, r * 2, r * 2),
                ActualWidth, ActualHeight);
            dc.DrawEllipse(LiveBrushFor(stroke), null,
                           new Point(p.X, p.Y), r, r);
            return;
        }
        var centers = new List<InkPoint>(
            _livePending.Count + tail.Count + 2);
        if (_livePrevCenter != null) centers.Add(_livePrevCenter);
        int anchorIdx = centers.Count;
        centers.Add(_liveAnchor!);
        centers.AddRange(_livePending);
        centers.AddRange(tail);
        if (centers.Count < 2) return;

        double prevDist = _livePrevCenter != null
            ? LiveDist(_livePrevCenter, _liveAnchor!) : 0;
        var sections = InkGeometry.Sections(
            centers, stroke.Width, stroke.Profile,
            Math.Max(0, _liveAnchorArc - prevDist), totalArc,
            stroke.PressureSensitive);
        var lefts = new List<(double X, double Y)>(
            centers.Count - anchorIdx);
        var rights = new List<(double X, double Y)>(
            centers.Count - anchorIdx);
        for (int i = anchorIdx; i < centers.Count; i++)
        {
            lefts.Add(sections[i].Left);
            rights.Add(sections[i].Right);
        }
        if (_liveEmitted)
        {
            lefts[0] = _liveAnchorLeft;
            rights[0] = _liveAnchorRight;
        }
        var brush = LiveBrushFor(stroke);
        _wetStats.RecordTip(
            InkSvc.BoundsOf(lefts, rights),
            ActualWidth, ActualHeight);
        dc.DrawGeometry(brush, null,
            ExportSvc.SmoothOpenRibbonGeometry(lefts, rights));
        if (!_liveEmitted)
            DrawLiveCap(dc, brush, _liveAnchor!,
                lefts[0], rights[0],
                _liveAnchor!.X - centers[anchorIdx + 1].X,
                _liveAnchor!.Y - centers[anchorIdx + 1].Y,
                sections[anchorIdx].HalfWidth);
        var end = centers[^1];
        DrawLiveCap(dc, brush, end,
            lefts[^1], rights[^1],
            end.X - centers[^2].X, end.Y - centers[^2].Y,
            sections[^1].HalfWidth);
    }

    /// <summary>Semicircle cap abutting the ribbon butt edge —
    /// the committed outline's cap, without the interior
    /// overlap a full ellipse would double-darken on
    /// highlighter ink.</summary>
    private static void DrawLiveCap(
        DrawingContext dc, Brush brush, InkPoint centre,
        (double X, double Y) left, (double X, double Y) right,
        double outwardX, double outwardY, double radius)
    {
        if (radius <= 0) return;
        if (outwardX * outwardX + outwardY * outwardY < 1e-12)
        { outwardX = 1; outwardY = 0; }
        var pts = ScreenLiveInkLogic.CapArcPoints(
            centre.X, centre.Y, left, right,
            outwardX, outwardY, radius);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(pts[0].X, pts[0].Y), true, true);
            for (int i = 1; i < pts.Count; i++)
                ctx.LineTo(new Point(pts[i].X, pts[i].Y), true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(brush, null, geo);
    }

    private static void DrawStroke(DrawingContext dc, Stroke stroke,
                                   List<InkPoint>? pointsOverride = null)
    {
        var pts = pointsOverride ?? stroke.Points;
        if (pts.Count == 0) return;
        var brush = BrushFor(stroke);

        if (pts.Count == 1)
        {
            double r = stroke.PressureSensitive
                ? InkGeometry.HalfWidth(stroke.Width, pts[0].P, stroke.Profile)
                : Math.Max(0.5, stroke.Width / 2);
            dc.DrawEllipse(brush, null, new Point(pts[0].X, pts[0].Y), r, r);
            return;
        }

        // One filled vector ribbon, same as page ink: smooth edges,
        // no segment scalloping. Points are already input-filtered /
        // smoothed at commit — re-smoothing every stroke on every
        // repaint was pure lag, so draw them as stored.
        var outline = InkGeometry.RibbonOutline(pts, stroke.Width,
            stroke.Profile, stroke.PressureSensitive);
        if (outline.Count < 3) return;
        // Bézier ribbon, no edge pen (v0.7.3): same smooth
        // vector edge as page ink, live and committed.
        dc.DrawGeometry(brush, null,
            ExportSvc.SmoothRibbonGeometry(outline));
    }
}
