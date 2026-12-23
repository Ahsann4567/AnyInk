using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

/// <summary>
/// Transparent ink surface for screen-annotation mode: draws freehand
/// strokes (screen DIP coordinates) over whatever app is behind the
/// overlay window, plus a fading laser trail and the palm-duster
/// feedback circle. Input is handled by the host window.
/// </summary>
public sealed class ScreenInkCanvas : FrameworkElement
{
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
            GraphicsInfo.Profile.InkSupersampleFactor(
                GraphicsInfo.Tier) > 1 &&
            _inkBitmapPixels <
                GraphicsInfo.Profile.InkBitmapBudgetPixels)
        {
            var raster = SupersampledInk.TryRender(
                dc => DrawStroke(dc, stroke),
                SupersampledInk.DpiScale(this), out long pixels,
                budgetPixels: GraphicsInfo.Profile.InkBitmapBudgetPixels - _inkBitmapPixels);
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
        if (GraphicsInfo.Profile.InkSupersampleFactor(
                GraphicsInfo.Tier) <= 1)
            return; // weak PC / Tier 0: vector is the final quality
        _pendingSupersample.Add(stroke);
        _supersampleTimer ??=
            new System.Windows.Threading.DispatcherTimer();
        _supersampleTimer.Stop();
        _supersampleTimer.Interval = TimeSpan.FromMilliseconds(
            GraphicsInfo.Profile.SupersampleUpgradeDelayMs);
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
                    GraphicsInfo.Profile.SupersampleUpgradeDelayMs);
                _supersampleTimer.Start();
            }
            return;
        }
        var batch = _pendingSupersample
            .Take(GraphicsInfo.Profile.SupersampleUpgradeBatch).ToList();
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
                GraphicsInfo.Profile.SupersampleUpgradeBatchDelayMs);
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

    // Frame-sliced erase queue (v0.6.6, tuned v0.6.7, same as
    // PageCanvas): a fast swipe enqueues short chunks previewed
    // instantly by mask; cuts drain a few ms per frame,
    // resumable mid-chunk, so no frame stalls on one huge
    // segment. v0.6.7: cut before masking (mask only the uncut
    // remainder, one merged polyline, skipped when unchanged),
    // one adaptive budget per frame shared by all move events,
    // batched visual re-record, chunk merging under backlog, a
    // session spatial grid (was: scan every stroke per chunk),
    // and a predicted mask tip on fast swipes.
    private readonly EraseWorkQueue _eraseQueue = new();
    private EraseWorkQueue.Chunk? _eraseCurrent;
    private List<Stroke>? _eraseCurrentCandidates;
    private int _eraseCurrentIndex;
    private HashSet<Stroke>? _eraseSessionStrokes;
    private bool _eraseFrameHooked;
    private readonly Dictionary<(int, int), List<Stroke>> _eraseGrid = new();
    private readonly Dictionary<Stroke, int> _eraseSeen = new();
    private readonly List<Stroke> _eraseCandidateBuffer = new();
    private int _eraseStamp;
    private double _eraseMaxHalfWidth;
    private const double EraseCell = 128;
    private readonly HashSet<DrawingVisual> _eraseDirtyVisualSet = new();
    private readonly List<DrawingVisual> _eraseDirtyVisuals = new();
    private readonly EraseFrameGate _eraseGate = new();
    private double _eraseFrameIntervalMs = 16.7;
    private double _eraseLastFrameMs = double.NaN;
    private bool _eraseMaskShown;
    // v0.6.8 dirty-region mask (same as PageCanvas): stroke
    // visuals carrying the preview mask, not the whole layer.
    private readonly HashSet<DrawingVisual> _eraseMaskedVisuals = new();
    private readonly HashSet<DrawingVisual> _maskVisualScratch = new();
    private (long Current, long First, long Last, int Count,
             double W, double H, double PredX, double PredY) _eraseMaskSig;
    private Point? _eraseVelocityPos;
    private double _eraseVelocityAtMs;
    private Vector _eraseVelocity; // DIP per second, smoothed
    private readonly List<Point> _maskPoints = new();
    private static double NowMs => Environment.TickCount64;

    /// <summary>True while queued erase work is still draining.</summary>
    public bool ErasePending =>
        !_eraseQueue.IsEmpty || _eraseCurrent != null;

    /// <summary>Raised when the erase queue fully drains (the host
    /// defers its undo commit until then after a fast swipe).</summary>
    public event Action? EraseQueueDrained;

    /// <summary>Queue a partial-erase segment. Cutting runs
    /// first under this frame's remaining budget; ink under the
    /// uncut remainder is masked instantly. Returns true if work
    /// was queued.</summary>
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
            _eraseGrid.Clear();
            _eraseSeen.Clear();
            _eraseMaxHalfWidth = 0;
            _eraseVelocity = new Vector(0, 0);
            foreach (var st in Strokes) IndexEraseStroke(st);
        }
        _eraseQueue.EnqueueSegment(
            from.X, from.Y, centre.X, centre.Y, radius, partial: true);
        double budget = EraseBudgetPolicy.BudgetMs(
            _eraseQueue.Count, drainingAfterLift: false,
            _eraseFrameIntervalMs,
            GraphicsInfo.Profile.EraseBudgetScale);
        double allowance = _eraseGate.Allowance(
            NowMs, budget, _eraseFrameIntervalMs);
        if (allowance > 0.05)
            _eraseGate.Record(ProcessEraseQueue(allowance));
        else
            UpdateErasePreview(); // budget spent: preview now, cut next frame
        HookEraseFrame();
        return true;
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

    private void IndexEraseStroke(Stroke st)
    {
        if (!_boundsCache.TryGetValue(st, out var b))
            _boundsCache[st] = b = ShapeGeometry.Bounds(st);
        _eraseMaxHalfWidth = Math.Max(_eraseMaxHalfWidth, st.Width / 2);
        int x0 = (int)Math.Floor(b.MinX / EraseCell), x1 = (int)Math.Floor(b.MaxX / EraseCell);
        int y0 = (int)Math.Floor(b.MinY / EraseCell), y1 = (int)Math.Floor(b.MaxY / EraseCell);
        for (int gx = x0; gx <= x1; gx++)
        for (int gy = y0; gy <= y1; gy++)
        {
            if (!_eraseGrid.TryGetValue((gx, gy), out var list))
                _eraseGrid[(gx, gy)] = list = new List<Stroke>();
            list.Add(st);
        }
    }

    private void HookEraseFrame()
    {
        if (!ErasePending)
        {
            _eraseSessionStrokes = null;
            ClearErasePreview();
            EraseQueueDrained?.Invoke();
            return;
        }
        if (_eraseFrameHooked) return;
        _eraseFrameHooked = true;
        CompositionTarget.Rendering += OnEraseFrame;
    }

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
        _eraseGate.BeginFrame(NowMs);
        double budget = EraseBudgetPolicy.BudgetMs(
            _eraseQueue.Count, drainingAfterLift: _eraseLast == null,
            _eraseFrameIntervalMs,
            GraphicsInfo.Profile.EraseBudgetScale);
        _eraseGate.Record(ProcessEraseQueue(budget));
        if (ErasePending) return;
        CompositionTarget.Rendering -= OnEraseFrame;
        _eraseFrameHooked = false;
        _eraseSessionStrokes = null;
        ClearErasePreview();
        EraseQueueDrained?.Invoke();
    }

    /// <summary>Cut queued chunks until the budget is spent;
    /// resumable mid-chunk. Dirty visuals flush and the remainder
    /// mask refreshes before returning. Returns ms spent.</summary>
    private double ProcessEraseQueue(double budgetMs)
    {
        var sw = Stopwatch.StartNew();
        bool changed = false;
        while (true)
        {
            if (_eraseCurrent == null)
            {
                bool got = _eraseQueue.Count >
                        EraseWorkQueue.MergeBacklogThreshold
                    ? _eraseQueue.TryDequeueMerged(out var chunk)
                    : _eraseQueue.TryDequeue(out chunk);
                if (!got) break;
                _eraseCurrent = chunk;
                _eraseCurrentCandidates = ChunkCandidates(chunk);
                _eraseCurrentIndex = 0;
            }
            var current = _eraseCurrent.Value;
            var candidates = _eraseCurrentCandidates!;
            while (_eraseCurrentIndex < candidates.Count)
            {
                var st = candidates[_eraseCurrentIndex++];
                if (CutCandidate(st, current)) changed = true;
                if (sw.Elapsed.TotalMilliseconds >= budgetMs)
                {
                    if (_eraseCurrentIndex >= candidates.Count)
                    {
                        _eraseCurrent = null;
                        _eraseCurrentCandidates = null;
                    }
                    FlushDirtyEraseVisuals();
                    UpdateErasePreview();
                    if (changed) { SyncCommittedKey(); InvalidateVisual(); }
                    return sw.Elapsed.TotalMilliseconds;
                }
            }
            _eraseCurrent = null;
            _eraseCurrentCandidates = null;
            if (sw.Elapsed.TotalMilliseconds >= budgetMs) break;
        }
        FlushDirtyEraseVisuals();
        UpdateErasePreview();
        if (changed) { SyncCommittedKey(); InvalidateVisual(); }
        return sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>Session strokes near the chunk, via the spatial
    /// grid into a reused buffer (v0.6.6 scanned every stroke
    /// and allocated a list per chunk).</summary>
    private List<Stroke> ChunkCandidates(EraseWorkQueue.Chunk chunk)
    {
        double reach = chunk.Radius + _eraseMaxHalfWidth + 1;
        double minX = Math.Min(chunk.Ax, chunk.Bx) - reach;
        double maxX = Math.Max(chunk.Ax, chunk.Bx) + reach;
        double minY = Math.Min(chunk.Ay, chunk.By) - reach;
        double maxY = Math.Max(chunk.Ay, chunk.By) + reach;
        _eraseCandidateBuffer.Clear();
        int stamp = ++_eraseStamp;
        int x0 = (int)Math.Floor(minX / EraseCell), x1 = (int)Math.Floor(maxX / EraseCell);
        int y0 = (int)Math.Floor(minY / EraseCell), y1 = (int)Math.Floor(maxY / EraseCell);
        for (int gx = x0; gx <= x1; gx++)
        for (int gy = y0; gy <= y1; gy++)
            if (_eraseGrid.TryGetValue((gx, gy), out var list))
                foreach (var st in list)
                {
                    if (_eraseSessionStrokes != null &&
                        !_eraseSessionStrokes.Contains(st)) continue;
                    if (_eraseSeen.TryGetValue(st, out int seen) &&
                        seen == stamp) continue;
                    _eraseSeen[st] = stamp;
                    _eraseCandidateBuffer.Add(st);
                }
        return _eraseCandidateBuffer;
    }

    private bool CutCandidate(Stroke st, EraseWorkQueue.Chunk chunk)
    {
        if (_eraseSessionStrokes != null &&
            !_eraseSessionStrokes.Contains(st)) return false;
        if (!_boundsCache.TryGetValue(st, out var b))
            _boundsCache[st] = b = ShapeGeometry.Bounds(st);
        var pieces = EraserGeometry.SplitStrokeCapsule(
            st, chunk.Ax, chunk.Ay, chunk.Bx, chunk.By, chunk.Radius, b);
        if (pieces == null) return false;
        // IndexOf only for strokes actually cut (was: every
        // candidate, O(strokes) each).
        int i = Strokes.IndexOf(st);
        if (i < 0) return false;
        Strokes.RemoveAt(i);
        Strokes.InsertRange(i, pieces);
        _boundsCache.Remove(st);
        _eraseSessionStrokes?.Remove(st);
        foreach (var piece in pieces)
        {
            _eraseSessionStrokes?.Add(piece);
            IndexEraseStroke(piece);
        }
        if (_strokeVisuals.TryGetValue(st, out var visual))
        {
            _strokeVisuals.Remove(st);
            if (!_visualMembers.TryGetValue(visual, out var members))
                members = new List<Stroke> { st };
            members.Remove(st);
            members.AddRange(pieces);
            _visualMembers[visual] = members;
            foreach (var piece in pieces) _strokeVisuals[piece] = visual;
            if (_eraseDirtyVisualSet.Add(visual))
                _eraseDirtyVisuals.Add(visual);
        }
        return true;
    }

    /// <summary>Re-record each visual a cut touched, once per
    /// frame slice (several cuts into one visual coalesce).</summary>
    private void FlushDirtyEraseVisuals()
    {
        if (_eraseDirtyVisuals.Count == 0) return;
        foreach (var visual in _eraseDirtyVisuals)
        {
            CreditVisual(visual); // re-recorded as vector below
            using var dc = visual.RenderOpen();
            if (_visualMembers.TryGetValue(visual, out var members))
                foreach (var member in members) DrawStroke(dc, member);
        }
        _eraseDirtyVisuals.Clear();
        _eraseDirtyVisualSet.Clear();
    }

    /// <summary>Predicted mask tip while backlogged and moving
    /// fast; preview only, never queued or cut.</summary>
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

    /// <summary>Instant mask preview of the queued (not yet cut)
    /// path: ONE merged polyline drawing per radius run, rebuilt
    /// only when the queue signature changed (fresh brush on
    /// change — mutating the old mask drawing never repainted
    /// on the board).</summary>
    private void UpdateErasePreview()
    {
        if (!ErasePending || ActualWidth <= 0)
        {
            ClearErasePreview();
            return;
        }
        var predicted = PredictedEraseTip();
        var sig = (_eraseCurrent?.Seq ?? 0, _eraseQueue.FirstSeq,
                   _eraseQueue.LastSeq, _eraseQueue.Count,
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

        if (_eraseCurrent is { } current) MaskChunk(current);
        foreach (var chunk in _eraseQueue.Pending) MaskChunk(chunk);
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

    /// <summary>v0.6.8 dirty-region mask (see PageCanvas): the
    /// preview brush goes only on stroke visuals touching the
    /// uncut path's dirty rectangle, so the mask raster is
    /// clipped to those bounds instead of the full screen;
    /// huge swipes fall back to one whole-layer mask.</summary>
    private void ApplyEraseMask(Brush brush,
        double minX, double minY, double maxX, double maxY)
    {
        _maskVisualScratch.Clear();
        if (_eraseSessionStrokes != null && maxX >= minX && maxY >= minY)
        {
            double reach = _eraseMaxHalfWidth + 1;
            int stamp = ++_eraseStamp;
            int x0 = (int)Math.Floor((minX - reach) / EraseCell);
            int x1 = (int)Math.Floor((maxX + reach) / EraseCell);
            int y0 = (int)Math.Floor((minY - reach) / EraseCell);
            int y1 = (int)Math.Floor((maxY + reach) / EraseCell);
            for (int gx = x0; gx <= x1; gx++)
            for (int gy = y0; gy <= y1; gy++)
                if (_eraseGrid.TryGetValue((gx, gy), out var list))
                    foreach (var st in list)
                    {
                        if (!_eraseSessionStrokes.Contains(st)) continue;
                        if (_eraseSeen.TryGetValue(st, out int seen) &&
                            seen == stamp) continue;
                        _eraseSeen[st] = stamp;
                        if (!_boundsCache.TryGetValue(st, out var b) ||
                            !EraseMaskPolicy.Intersects(
                                b.MinX, b.MinY, b.MaxX, b.MaxY,
                                minX - reach, minY - reach,
                                maxX + reach, maxY + reach))
                            continue;
                        if (_strokeVisuals.TryGetValue(st, out var visual))
                            _maskVisualScratch.Add(visual);
                    }
        }
        double dirtyArea = Math.Max(0, maxX - minX) *
                           Math.Max(0, maxY - minY);
        if (!EraseMaskPolicy.UsePerVisualMask(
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
        if (!_eraseMaskShown && _committedVisual.OpacityMask == null &&
            _eraseMaskedVisuals.Count == 0) return;
        _eraseMaskShown = false;
        _committedVisual.OpacityMask = null;
        foreach (var visual in _eraseMaskedVisuals)
            visual.OpacityMask = null;
        _eraseMaskedVisuals.Clear();
    }

    /// <summary>Drain everything now (screenshot/clear moments).</summary>
    public void FlushEraseQueue()
    {
        if (_eraseFrameHooked)
        {
            CompositionTarget.Rendering -= OnEraseFrame;
            _eraseFrameHooked = false;
        }
        ProcessEraseQueue(double.MaxValue);
        _eraseSessionStrokes = null;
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
    private readonly DrawingVisual _livePrefixVisual = new();
    private readonly DrawingVisual _liveTipVisual = new();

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

    protected override int VisualChildrenCount => 3;
    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _committedVisual,
        1 => _livePrefixVisual,
        _ => _liveTipVisual,
    };

    public ScreenInkCanvas()
    {
        AddVisualChild(_committedVisual);
        AddVisualChild(_livePrefixVisual);
        AddVisualChild(_liveTipVisual);
        IsManipulationEnabled = false;
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
        RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified); // AA on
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
        }
        // Segment i needs raw[i+1]; each segment is generated
        // exactly once and can never change afterwards.
        while (_liveNextSegment <= pts.Count - 2)
        {
            int i = _liveNextSegment++;
            _liveSampleBuffer.Reset();
            InkCore.WriteSegmentSamples(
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
        var brush = BrushFor(stroke);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawGeometry(brush, null,
                ExportService.SmoothOpenRibbonGeometry(lefts, rights));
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
        if (_livePrefixVisual.Children.Count > 160)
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
            dc.DrawEllipse(BrushFor(stroke), null,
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
        var brush = BrushFor(stroke);
        dc.DrawGeometry(brush, null,
            ExportService.SmoothOpenRibbonGeometry(lefts, rights));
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
            ExportService.SmoothRibbonGeometry(outline));
    }
}
