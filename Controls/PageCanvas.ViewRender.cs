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
    /// <summary>
    /// True while a slide change is waiting for its bitmap: the previous
    /// page stays fully displayed (no white flash, no effect) and drawing
    /// is paused so ink cannot land on the wrong page.
    /// </summary>
    public bool PageSwapPending { get; set; }

    public void SetPage(BitmapSource? image, Size pageSizePt, IReadOnlyList<Stroke> strokes)
    {
        // Multitouch writers commit on the OLD page first.
        EndAllMultiTouch();
        // Page swap mid-drain: finish the erase on the old page
        // first so its undo/autosave land on the right page.
        if (_eraseSnapshot != null)
        {
            FlushEraseQueue();
            FinalizeEraseSession();
        }
        ResetTouchInput(commitLive: false); // page change: no stale contacts
        _laser.Clear(); // screen-coord trail must not carry over
        PageImage = image;
        PageSizePt = pageSizePt;
        Strokes = strokes;
        _liveStroke = null;
        ClearLiveInk();
        DrawLiveLayer(); // no preview from the old page lingers
        _selected.Clear(); InvalidateSelectionBounds();
        SelectionChanged?.Invoke(); // always sync selection UI
        PageSwapPending = false;
        MarkInkDirty();
        PageImageChanged?.Invoke(this, EventArgs.Empty);
        // Keep the user's position, clamped only if the new page would
        // otherwise reveal blank space beyond its edges.
        ViewOffset = ClampedOffset(ViewOffset);
        InvalidateVisual();
    }

    /// <summary>Swap only the bitmap (sharper re-render of the same page):
    /// strokes, selection and transform are untouched, no flicker.</summary>
    public void SetPageImage(BitmapSource image)
    {
        PageImage = image;
        PageSwapPending = false;
        // Same page/ink: redraw ONLY the page bitmap. Marking ink
        // dirty here rebuilt every supersampled stroke on each
        // zoom re-render (second full rebuild per zoom).
        _pageDirty = true;
        PageImageChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>The no-blank clamp for a candidate offset at the current scale.</summary>
    private Point ClampedOffset(Point offset)
    {
        if (PageSizePt.Width <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return offset;
        var (x, y) = ViewGeometry.ClampOffset(ActualWidth, ActualHeight,
            PageSizePt.Width, PageSizePt.Height, ViewScale, offset.X, offset.Y,
            preserveX: LockMode == MoveLock.VerticalOnly);
        return new Point(x, y);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // Resize never refits; only clamps offset. Base content is in
        // page coordinates under a transform, so no repaint needed.
        var clamped = ClampedOffset(ViewOffset);
        if (clamped != ViewOffset) ViewOffset = clamped;
        SyncBaseTransform();
        ApplyToolbarClip();
        InvalidateVisual();
    }

    public void SetStrokes(IReadOnlyList<Stroke> strokes)
    {
        if (_eraseSnapshot != null)
        {
            var incoming = new HashSet<Stroke>(strokes);
            if (_eraseSnapshot.All(incoming.Contains))
            {
                // New ink written while the erase queue drains:
                // adopt it into the session (never erased by the
                // queued path, never dropped by the final rebuild)
                // and keep the live erase visuals as they are.
                foreach (var st in strokes)
                {
                    if (_eraseSnapshot.Contains(st)) continue;
                    _eraseSnapshot.Add(st);
                    // Background cutter adopts it in job order:
                    // chunks queued before it cannot erase it.
                    _eraseStateVersion++;
                    _eraseFinalData = null;
                    _eraseFinalizeRequested = false;
                    SendEraseJob(new EraseJob(
                        EraseJobKind.Adopt, Adopted: st));
                    if (_inkVisuals.ContainsKey(st)) continue;
                    var visual = RecordStrokeVisual(
                        st, supersample: false);
                    _inkVisuals[st] = visual;
                    _inkVisual.Children.Add(visual);
                    QueueSupersampleUpgrade(st);
                }
                InvalidateVisual();
                return;
            }
            // Undo/redo/page change mid-drain: finish first.
            FlushEraseQueue();
            FinalizeEraseSession();
        }
        if (!TryIncrementalSetStrokes(strokes))
        {
            Strokes = strokes;
            MarkInkDirty();
        }
        // External stroke/point changes (undo/redo/delete) can
        // move selected ink without a drag: cached bounds die here.
        InvalidateSelectionBounds();
        if (_selected.RemoveAll(s => !strokes.Contains(s)) > 0)
            SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>Pen/eraser priority: stroke lift must NOT rebuild
    /// every supersampled stroke on a dense page. Append-only
    /// records only new ink; removal-only drops only its visuals;
    /// erase-finish (visuals already final) adopts with no rebuild.
    /// Anything else falls back to full rebuild.</summary>
    private bool TryIncrementalSetStrokes(IReadOnlyList<Stroke> strokes)
    {
        if (_baseDirty || PageSizePt.Width <= 0) return false;
        var old = Strokes;
        // Erase finish: visuals already show exactly these strokes.
        if (strokes.Count == _inkVisuals.Count &&
            strokes.All(_inkVisuals.ContainsKey))
        {
            Strokes = strokes;
            return true;
        }
        // Append-only (normal stroke commit).
        if (strokes.Count >= old.Count &&
            old.SequenceEqual(strokes.Take(old.Count)) &&
            old.All(_inkVisuals.ContainsKey))
        {
            for (int i = old.Count; i < strokes.Count; i++)
            {
                if (_inkVisuals.ContainsKey(strokes[i])) continue;
                // Vector now (no lift hitch), supersample on idle.
                var visual = RecordStrokeVisual(
                    strokes[i], supersample: false);
                _inkVisuals[strokes[i]] = visual;
                _inkVisual.Children.Add(visual);
                QueueSupersampleUpgrade(strokes[i]);
            }
            Strokes = strokes;
            return true;
        }
        // Removal-only, order preserved (undo/delete/clear).
        var newSet = new HashSet<Stroke>(strokes);
        if (strokes.Count <= old.Count &&
            strokes.SequenceEqual(old.Where(newSet.Contains)) &&
            old.All(_inkVisuals.ContainsKey))
        {
            foreach (var st in old)
            {
                if (newSet.Contains(st)) continue;
                var visual = _inkVisuals[st];
                if (_visualMembers.TryGetValue(visual, out var members)
                    && members.Count > 1)
                    return false; // shared erase visual: full rebuild
                _inkVisual.Children.Remove(visual);
                _inkVisuals.Remove(st);
                _visualMembers.Remove(visual);
                if (_visualPixels.Remove(visual, out long px))
                    _inkBitmapPixels -= px;
            }
            Strokes = strokes;
            return true;
        }
        return false;
    }

    public void RefreshInk() { MarkInkDirty(); InvalidateVisual(); }

    // ----- Deferred supersample polish (perf trial) -----
    // Stroke lift used to rasterise a 3x bitmap synchronously:
    // the hitch landed exactly when the hand lifts, delaying the
    // next stroke and the next tool tap. Now commit records plain
    // vector instantly (same geometry, GPU AA) and the bitmap
    // upgrade runs on idle in small batches (PerfPolicy). Polish
    // never competes with the hand.
    private readonly HashSet<Stroke> _pendingSupersample = new();
    private DispatcherTimer? _supersampleTimer;

    private void QueueSupersampleUpgrade(Stroke stroke)
    {
        if (!InkPolishEnabled) return;
        if (GraphicsSvc.Profile.InkSupersampleFactor(
                GraphicsSvc.Tier) <= 1)
            return; // weak PC / Tier 0: vector is the final quality
        _pendingSupersample.Add(stroke);
        _supersampleTimer ??= new DispatcherTimer();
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
        bool inertiaWheel = _inertiaTimer.IsEnabled
            || LagFixPolicy.WheelRecentlyActive(
                (DateTime.UtcNow - _lastWheelUtc).TotalMilliseconds);
        if (inertiaWheel && _pendingSupersample.Count > 0)
            DiagSvc.ArtefactCount(
                ToolArtefact.SupersampleBlockedInertiaWheel);
        if (!PerfPolicy.CanUpgradeSupersample(
                dragActive: _drag != DragMode.None
                    || MultiTouchActive,
                eraseActive: _eraseSnapshot != null,
                inertiaActive: _inertiaTimer.IsEnabled,
                wheelActive: LagFixPolicy.WheelRecentlyActive(
                    (DateTime.UtcNow - _lastWheelUtc)
                        .TotalMilliseconds),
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
        // Only strokes still on the page with a sole visual:
        // shared erase visuals keep vector until a full rebuild
        // (replacing one would drop its siblings).
        var ready = batch.Where(st =>
            _inkVisuals.TryGetValue(st, out var v) &&
            (!_visualMembers.TryGetValue(v, out var m) ||
             m.Count <= 1)).ToList();
        if (ready.Count > 0)
        {
            RefreshStrokeVisuals(ready, supersample: true);
            InvalidateVisual();
        }
        if (_pendingSupersample.Count > 0)
        {
            _supersampleTimer!.Interval = TimeSpan.FromMilliseconds(
                GraphicsSvc.Profile.SupersampleUpgradeBatchDelayMs);
            _supersampleTimer.Start();
        }
    }

    // ----- View transform (user-controlled only) -----

    public void FitWidth()
    {
        if (PageSizePt.Width <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return;
        // Flush: page fills the width exactly, top edge at the screen top
        // (tall A4) or centred (short page). No margin, no blank.
        var (scale, x, y) = ViewGeometry.FitWidth(ActualWidth, ActualHeight,
            PageSizePt.Width, PageSizePt.Height, MinScale, MaxScale);
        ViewScale = scale;
        ViewOffset = new Point(x, y);
        NotifyViewChanged();
    }

    public void FitPage()
    {
        if (PageSizePt.Width <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return;
        // Flush on the limiting axis: no blank above/below when height
        // limits, centred on the other axis, never distorted.
        var (scale, x, y) = ViewGeometry.FitPage(ActualWidth, ActualHeight,
            PageSizePt.Width, PageSizePt.Height, MinScale, MaxScale);
        ViewScale = scale;
        ViewOffset = new Point(x, y);
        NotifyViewChanged();
    }

    /// <summary>Zoom keeping the page point under <paramref name="screenPoint"/> fixed on screen.
    /// Locked: no zoom. VerticalOnly: horizontal offset never changes.</summary>
    public void ZoomAt(Point screenPoint, double factor)
    {
        if (LockMode == MoveLock.Locked) return;
        var pagePoint = ScreenToPage(screenPoint);
        double oldOffsetX = ViewOffset.X;
        ViewScale = ClampScale(ViewScale * factor);
        ViewOffset = new Point(screenPoint.X - pagePoint.X * ViewScale,
                               screenPoint.Y - pagePoint.Y * ViewScale);
        if (LockMode == MoveLock.VerticalOnly)
            ViewOffset = new Point(oldOffsetX, ViewOffset.Y);
        // Anchored zoom, then clamped into the no-blank range.
        ViewOffset = ClampedOffset(ViewOffset);
        NotifyViewChanged();
    }

    public void ZoomCenter(double factor) =>
        ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), factor);

    /// <summary>Shifts the offset without touching scale (e.g. top-bar collapse compensation).</summary>
    /// <summary>Returns the dy actually applied after clamping, so the
    /// caller can reverse exactly that much (fullscreen compensation).</summary>
    public double ShiftOffset(double dx, double dy)
    {
        NoteInteraction();
        double beforeY = ViewOffset.Y;
        ViewOffset = ClampedOffset(new Point(ViewOffset.X + dx, ViewOffset.Y + dy));
        SyncBaseTransform();
        InvalidateVisual();
        return ViewOffset.Y - beforeY;
    }

    /// <summary>Restores a saved view exactly (tab switch / project
    /// reopen): scale + offset as the teacher left them, clamped only
    /// against showing blank space. Never a refit.</summary>
    public void RestoreView(double scale, Point offset)
    {
        if (scale > 0) ViewScale = ClampScale(scale);
        ViewOffset = ClampedOffset(offset);
        NotifyViewChanged();
    }

    /// <summary>Pan honouring the movement lock and the no-blank clamp.
    /// Returns false when the page edge stopped the movement.</summary>
    private bool ApplyPanDelta(double dx, double dy)
    {
        if (LockMode == MoveLock.Locked) return false;
        if (LockMode == MoveLock.VerticalOnly) dx = 0;
        if (dx == 0 && dy == 0) return false;
        var next = ClampedOffset(new Point(ViewOffset.X + dx, ViewOffset.Y + dy));
        if (next == ViewOffset) return false;
        ViewOffset = next;
        SyncBaseTransform(); InvalidateVisual(); // visual NOW, every sample
        RequestPanNotify(); // listeners frame-coalesced; flushed on lift
        return true;
    }

    private void SetPanFromDrag(Point pos, bool horizontal = true)
    {
        double dx = horizontal ? pos.X - _downPos.X : 0;
        double dy = pos.Y - _downPos.Y;
        if (LockMode == MoveLock.Locked) return;
        if (LockMode == MoveLock.VerticalOnly) dx = 0;
        var next = ClampedOffset(new Point(_downOffset.X + dx, _downOffset.Y + dy));
        if (next == ViewOffset) return;
        ViewOffset = next;
        SyncBaseTransform(); InvalidateVisual(); // visual NOW, every sample
        RequestPanNotify(); // listeners frame-coalesced; flushed on lift
    }

    /// <summary>
    /// Slide-changer continuity landing, applied at bitmap-swap time
    /// for every sequential step (next/prev buttons, keys, wheel edge,
    /// swipe, slider step): next page flush at its top, previous page
    /// flush at its bottom, so scrolling continues exactly where the
    /// visible part ended — no gap, nothing skipped. A jump lands at
    /// the top (direction +1). Zoom and X are untouched; this is the
    /// user's own page-change action, never a refit.
    /// </summary>
    public void SetPageEntryOffset(int direction)
    {
        double y = ViewGeometry.ContinuationOffsetY(
            ActualHeight, PageSizePt.Height, ViewScale, direction);
        ViewOffset = ClampedOffset(new Point(ViewOffset.X, y));
        NotifyViewChanged();
    }

    // ----- Eyedropper: next tap samples the page bitmap, draws nothing -----

    /// <summary>Armed by the popover eyedropper button; the next
    /// mouse/stylus/finger tap on the page picks that pixel's colour
    /// (page bitmap only — ink strokes on top are not sampled).</summary>
    public bool EyedropperArmed { get; set; }

    // Last pick, for duplicate-flavour suppression: the same
    // finger's touch/stylus/mouse events arrive in board-dependent
    // order, and whichever picks first disarms — the others must
    // not then ink/drag at the pick spot (EyedropperLogic).
    private double _eyedropperPickedMs = double.NegativeInfinity;
    private Point _eyedropperPickedPos;

    private bool TryEyedropperPick(Point screenPos)
    {
        if (!EyedropperArmed) return false;
        EyedropperArmed = false;
        _eyedropperPickedMs = NowMs;
        _eyedropperPickedPos = screenPos;
        EyedropperPicked?.Invoke(SamplePageColor(screenPos));
        return true;
    }

    /// <summary>True when this finger press is another flavour of
    /// the tap that just picked (same spot, milliseconds later):
    /// swallow it instead of inking/dragging.</summary>
    private bool IsEyedropperDuplicate(Point screenPos) =>
        EyedropperLogic.IsDuplicatePick(
            NowMs, _eyedropperPickedMs,
            screenPos.X - _eyedropperPickedPos.X,
            screenPos.Y - _eyedropperPickedPos.Y);

    private string? SamplePageColor(Point screenPos)
    {
        if (PageImage == null || PageSizePt.Width <= 0 || PageSizePt.Height <= 0)
            return null;
        var page = ScreenToPage(screenPos);
        if (page.X < 0 || page.Y < 0 ||
            page.X >= PageSizePt.Width || page.Y >= PageSizePt.Height)
            return null; // tapped off the page: cancel, change nothing
        int px = Math.Clamp(
            (int)(page.X / PageSizePt.Width * PageImage.PixelWidth),
            0, PageImage.PixelWidth - 1);
        int py = Math.Clamp(
            (int)(page.Y / PageSizePt.Height * PageImage.PixelHeight),
            0, PageImage.PixelHeight - 1);
        try
        {
            BitmapSource source = PageImage;
            if (source.Format != PixelFormats.Bgra32 &&
                source.Format != PixelFormats.Pbgra32 &&
                source.Format != PixelFormats.Bgr32)
                source = new FormatConvertedBitmap(
                    source, PixelFormats.Bgra32, null, 0);
            var pixel = new byte[4];
            source.CopyPixels(new Int32Rect(px, py, 1, 1), pixel, 4, 0);
            return ColorMath.ToHex(pixel[2], pixel[1], pixel[0]); // BGRA
        }
        catch { return null; }
    }

    public Point ScreenToPage(Point screen) =>
        new((screen.X - ViewOffset.X) / ViewScale, (screen.Y - ViewOffset.Y) / ViewScale);

    private Point PageToScreen(double x, double y) =>
        new(ViewOffset.X + x * ViewScale, ViewOffset.Y + y * ViewScale);

    private static double ClampScale(double scale) => Math.Clamp(scale, MinScale, MaxScale);

    private void NotifyViewChanged()
    {
        CancelPanFrame(); // this notification carries latest state
        NoteInteraction(); // pan/zoom: Linear scaling until settled
        SyncBaseTransform();
        // Live-ink slices carry the old transform; rebuild them under
        // the new one (view changes mid-stroke are rare — pan/zoom
        // while writing — so this O(n) once is fine).
        if (_drag == DragMode.Draw && _liveStroke != null &&
            _liveInkVisual.Children.Count > 1)
        {
            ClearLiveInk();
            AppendLiveInk();
        }
        // View moved mid-shape-drag (wheel zoom): preview follows
        // in the next frame under the new transform.
        if (_drag == DragMode.Shape && _liveStroke != null)
            RequestShapePreview();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    // ----- Rendering -----

    protected override void OnRender(DrawingContext dc)
    {
        SyncBaseTransform();
        // Erase drags never dirty the base (mask preview only), so
        // this re-records page+ink only when ink/page really change.
        if (_baseDirty) DrawBaseLayer();
        else if (_pageDirty) DrawPageLayer();
        // Live shape preview is maintained by Begin/ShapeDragTo/
        // Finish + the frame hook, never mutated inside OnRender
        // (tree churn during render scheduled yet another pass).
        // Safety net only: a stale preview (drag ended through a
        // path that did not clear it) clears next frame.
        if (_liveShapeShown &&
            (_liveStroke == null ||
             _drag == DragMode.Draw))
            RequestShapePreview();
        bool overlayNeeded = _selected.Count > 0 || _tableLine != null || _laser.Count > 0
            || _rulerVisible || _protractorVisible || _palmActive
            || ActiveGeoTool != GeoToolKind.None
            || _drag is DragMode.SelectRect or DragMode.SelectLasso
            or DragMode.Erase;
        if (overlayNeeded || _overlayDrawn)
        {
            using var odc = _overlayVisual.RenderOpen();
            if (overlayNeeded)
            {
                DrawSelection(odc);
                DrawOverlays(odc);
            }
            _overlayDrawn = overlayNeeded;
        }
    }

    private void DrawPageLayer()
    {
        _pageDirty = false;
        using var dc = _baseVisual.RenderOpen();
        if (PageSizePt.Width <= 0 || PageSizePt.Height <= 0) return;
        // Recorded in PAGE coordinates; _baseTransform applies the
        // view. Pan/zoom/selection of view never re-records ink.
        var pageRect = new Rect(0, 0, PageSizePt.Width, PageSizePt.Height);
        if (PageImage != null)
        {
            dc.DrawRoundedRectangle(PageShadowBrush, null,
                new Rect(2, 5, pageRect.Width, pageRect.Height), 2, 2);
            dc.DrawImage(PageImage, pageRect);
        }
        else
        {
            dc.DrawRectangle(PageEmptyBrush, PageEmptyPen, pageRect);
        }
    }

    private void DrawBaseLayer()
    {
        _baseDirty = false;
        if (PageSizePt.Width <= 0 || PageSizePt.Height <= 0)
        {
            _pageDirty = false;
            // Document closed: drop old ink visuals/bitmaps.
            _inkVisual.Children.Clear();
            _inkVisuals.Clear();
            _visualPixels.Clear();
            _inkBitmapPixels = 0;
            // Drop every visual/stroke reference the closed document
            // left in the erase/supersample bookkeeping: these maps
            // otherwise keep the old page's visuals and strokes alive
            // until the next rebuild.
            _inkVisual.OpacityMask = null;
            _eraseMaskedVisuals.Clear();
            _eraseDirtyVisuals.Clear();
            _eraseDirtyVisualSet.Clear();
            _visualMembers.Clear();
            _pendingSupersample.Clear();
            _supersampleTimer?.Stop();
            _eraseMaskShown = false;
            return;
        }
        DrawPageLayer();
        RebuildInkVisuals();
    }

    /// <summary>Device pixels per page point right now: view scale
    /// times monitor DPI scale. Supersampled ink rasterises at a
    /// multiple of this (InkSupersample).</summary>
    private double InkDisplayScale =>
        ViewScale * SupersampledInk.DpiScale(this);

    private DrawingVisual RecordStrokeVisual(Stroke stroke,
                                             bool supersample = true)
    {
        // Supersampled bitmap of the exact same geometry when the
        // tier and canvas budget allow; plain vector otherwise
        // (Tier 0 weak PC). Stroke data/export never change.
        // Tier pre-check: TryRender records the whole stroke just
        // to learn bounds, so on Tier 0 every stroke was outlined
        // twice per rebuild on exactly the weak PCs it protects.
        if (supersample &&
            GraphicsSvc.Profile.InkSupersampleFactor(
                GraphicsSvc.Tier) > 1 &&
            _inkBitmapPixels <
                GraphicsSvc.Profile.InkBitmapBudgetPixels)
        {
            var raster = SupersampledInk.TryRender(
                dc => ExportSvc.DrawStrokeWpf(dc, stroke, 1.0),
                InkDisplayScale, out long pixels,
                budgetPixels: GraphicsSvc.Profile.InkBitmapBudgetPixels - _inkBitmapPixels);
            if (raster != null && _inkBitmapPixels + pixels <=
                    GraphicsSvc.Profile.InkBitmapBudgetPixels)
            {
                _inkBitmapPixels += pixels;
                _visualPixels[raster] = pixels;
                _inkBitmapScale = InkDisplayScale;
                return raster;
            }
        }
        var visual = new DrawingVisual();
        using var dc = visual.RenderOpen();
        ExportSvc.DrawStrokeWpf(dc, stroke, 1.0);
        return visual;
    }

    /// <summary>Re-record ONLY the selected strokes' visuals in
    /// place (z-order kept). Select drags/style edits used to
    /// MarkInkDirty per move/tick, re-outlining + re-rasterising
    /// every stroke on the page to move/recolour one shape.
    /// Mid-drag vector is fine; drag end / style edit restores
    /// supersampled quality. Shared erase-piece visuals fall back
    /// to a full rebuild (replacing one would drop its siblings).</summary>
    private void RefreshSelectedVisuals(bool supersample) =>
        RefreshStrokeVisuals(_selected, supersample);

    private void RefreshStrokeVisuals(IEnumerable<Stroke> strokes,
                                      bool supersample)
    {
        // One replace per visual: several selected strokes can
        // share one visual (erase pieces), and a duplicate entry
        // must never replace the same slot twice.
        var done = new HashSet<DrawingVisual>();
        foreach (var stroke in strokes)
        {
            if (!_inkVisuals.TryGetValue(stroke, out var old))
            { MarkInkDirty(); continue; }
            if (!done.Add(old)) continue;
            if (_visualMembers.TryGetValue(old, out var members) &&
                members.Count > 1)
            { MarkInkDirty(); continue; }
            int index = _inkVisual.Children.IndexOf(old);
            if (index < 0) { MarkInkDirty(); continue; }
            if (_visualPixels.Remove(old, out long oldPixels))
                _inkBitmapPixels -= oldPixels;
            var visual = RecordStrokeVisual(stroke, supersample);
            if (ReferenceEquals(visual, old) ||
                VisualTreeHelper.GetParent(visual) != null)
            { MarkInkDirty(); continue; }
            // NEVER Children[index] = visual: the VisualCollection
            // indexer does not disconnect the old child first and
            // throws "Specified index is already in use" (v0.7.18
            // board crash on select-drag). Remove, then insert at
            // the same index so z-order is kept.
            _inkVisual.Children.RemoveAt(index);
            _inkVisual.Children.Insert(index, visual);
            _inkVisuals[stroke] = visual;
            if (_visualMembers.ContainsKey(old))
            {
                _visualMembers[visual] = _visualMembers[old];
                _visualMembers.Remove(old);
            }
        }
    }

    private void RebuildInkVisuals()
    {
        _pendingSupersample.Clear();
        _supersampleTimer?.Stop();
        _inkBitmapPixels = 0;
        _visualPixels.Clear();
        // Always stamp the scale, even if zero bitmaps survived
        // the budget: a stale scale made the settle timer rebuild
        // all ink after every interaction burst, forever.
        _inkBitmapScale = InkDisplayScale;
        _inkVisual.Children.Clear();
        _inkVisuals.Clear();
        _eraseMaskedVisuals.Clear();
        _visualMembers.Clear();
        _eraseDirtyVisuals.Clear();
        _eraseDirtyVisualSet.Clear();
        // Near-invisible full-page rect: ink group bounds are
        // exactly the page, so the erase-preview mask aligns.
        if (PageSizePt.Width > 0)
        {
            var boundsVisual = new DrawingVisual();
            using var bdc = boundsVisual.RenderOpen();
            bdc.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), null,
                new Rect(0, 0, PageSizePt.Width, PageSizePt.Height));
            _inkVisual.Children.Add(boundsVisual);
        }
        foreach (var stroke in Strokes)
        {
            // Vector first, supersample polish on idle: page
            // switch/undo used to rasterise every stroke
            // synchronously before the page could paint.
            var visual = RecordStrokeVisual(stroke,
                                            supersample: false);
            _inkVisuals[stroke] = visual;
            _inkVisual.Children.Add(visual);
            QueueSupersampleUpgrade(stroke);
        }
    }

}
