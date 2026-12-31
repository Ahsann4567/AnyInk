using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AhsAnnotate.Models;

namespace AhsAnnotate.Controls;

/// <summary>
/// Own Direct3D9Ex wet-ink surface (2026-12-27): the same wet
/// ribbon segments the WPF path fills (D3DInkLogic geometry),
/// drawn as opaque triangles on a background ink thread into two
/// shared A8R8G8B8 textures — accumulated segments + transient
/// tip — each presented through a WPF <see cref="D3DImage"/>.
/// Group opacity (highlighter) is the presenter's job, exactly
/// like the WPF wet group, so joints cannot double-darken.
///
/// Windows built-in only (d3d9.dll / user32.dll P/Invoke, COM
/// vtable calls through marshaled delegates — no unsafe code, no
/// packages). Policy (when this may run at all, surface pixel
/// cap, queue bound) lives in D3DInkLogic; this class is only
/// the device/surface machinery and never decides quality.
///
/// Threading contract:
///  - Construct on the UI thread (the D3DImages are created
///    there and keep that thread affinity). Dispose on the UI
///    thread too, so the back buffers can be detached
///    synchronously before the ink thread releases them.
///  - All other public methods may be called from any thread;
///    they only enqueue jobs and never throw. Segment jobs are
///    never dropped: past D3DInkLogic.MaxQueuedSegments queued
///    segments the surface fails (see below) instead of eating
///    ink. Tip jobs coalesce — only the latest pending tip is
///    drawn. Resize jobs coalesce the same way.
///  - Device creation is asynchronous on the ink thread; jobs
///    queued before it finishes run in order after it.
///    IsHealthy starts true and DeviceDescription starts
///    "unavailable: initializing" until creation completes.
///  - Any HRESULT failure, device-state loss, queue overflow or
///    exception on the ink thread flips IsHealthy to false,
///    logs "d3d surface fallback reason=... device=...", and
///    invokes onFailure exactly once, dispatched to the UI
///    dispatcher (so the callback may touch visuals; it must
///    replay the live stroke as WPF visuals). After failure
///    every job is a no-op. The log callback is invoked
///    synchronously from the calling/ink thread and must be
///    thread-safe; it is never called per segment.
///
/// Coordinates are DIP in canvas space, scaled by the effective
/// scale from D3DInkLogic.SurfaceSize. Call Resize before the
/// first DrawSegment (a segment with no surface is a failure;
/// tip/clear before Resize are harmless no-ops). The D3DImages
/// carry no DPI of their own: their DIP size equals the back
/// buffer pixel size, so the presenter must stretch them to the
/// canvas DIP size.
/// </summary>
public sealed class D3DInkSurface : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _log;
    private readonly Action<string> _onFailure;
    private readonly Thread _thread;

    // Job queue (guarded by _gate).
    private readonly object _gate = new();
    private readonly Queue<Job> _queue = new();
    private Job? _lastEnqueued;
    private TipJob? _pendingTip;
    private ResizeJob? _pendingResize;
    private int _queuedSegments;

    private volatile bool _healthy = true;
    private volatile bool _disposed;
    private int _failed; // Interlocked: failure reported once
    private volatile string _deviceDescription =
        "unavailable: initializing";
    private bool _deviceNamed; // ink thread / Fail only

    // UI-thread back-buffer state (guarded by _swapLock; the ink
    // thread takes it only while releasing retired surfaces, so a
    // pending UI swap can never touch a released pointer).
    private readonly object _swapLock = new();
    private volatile int _latestSwapGen;
    private bool _uiBackBufferSet;
    private int _uiPixelWidth;
    private int _uiPixelHeight;

    // Dirty-rect accumulation (guarded by _dirtyGate).
    private readonly object _dirtyGate = new();
    private RectI _dirtySegments;
    private RectI _dirtyTip;
    private bool _hasDirtySegments;
    private bool _hasDirtyTip;
    private bool _notifySegmentsScheduled;
    private bool _notifyTipScheduled;

    // Ink-thread-only device state.
    private IntPtr _hwnd;
    private bool _ownWindow;
    private IntPtr _deviceWindow;
    private IntPtr _d3d;
    private IntPtr _device;
    private IntPtr _backBuffer;
    private IntPtr _query;
    private int _msaaLevel; // 4, 2 or 0 (direct texture)
    private SurfaceSet? _segments;
    private SurfaceSet? _tip;
    private readonly List<SurfaceSet> _retired = new();
    private int _generation;
    private int _pixelWidth;
    private int _pixelHeight;
    private double _scale = 1.0;
    private bool _firstSegmentLogged;
    private long _lastResizeLogMs;
    private long _lastFlushMs;

    public D3DInkSurface(Dispatcher dispatcher,
                         Action<string> log,
                         Action<string> onFailure)
    {
        _dispatcher = dispatcher;
        _log = log;
        _onFailure = onFailure;
        SegmentsImage = new D3DImage();
        TipImage = new D3DImage();
        SegmentsImage.IsFrontBufferAvailableChanged +=
            OnFrontBufferAvailableChanged;
        TipImage.IsFrontBufferAvailableChanged +=
            OnFrontBufferAvailableChanged;
        _thread = new Thread(InkThreadMain)
        {
            IsBackground = true,
            Name = "AnyInk D3D ink surface",
        };
        _thread.Start();
    }

    public D3DImage SegmentsImage { get; }
    public D3DImage TipImage { get; }

    /// <summary>Trial7: fires on the UI thread (Render
    /// priority) with the generation of a completed clear.
    /// The presenter hides the D3D container synchronously
    /// at commit (async ClearJob otherwise double-draws
    /// live ink over committed) and restores opacity only
    /// on this ack.</summary>
    public event Action<int>? ClearCompleted;

    private int _clearGen; // guarded by _gate

    /// <summary>False after any device failure (and after
    /// Dispose). Starts true while the device is created
    /// asynchronously; onFailure is the authoritative signal.</summary>
    public bool IsHealthy => _healthy;

    /// <summary>Adapter description, or "unavailable: reason"
    /// before creation completes / after it fails.</summary>
    public string DeviceDescription => _deviceDescription;

    /// <summary>Size the surfaces for a DIP area at a DPI scale
    /// (pixel cap + effective scale from D3DInkLogic). Recreates
    /// both surfaces transparent when the pixel size changes; a
    /// same-pixel resize only updates the coordinate scale.
    /// Coalesces with a still-pending resize.</summary>
    public void Resize(double dipWidth, double dipHeight,
                       double dpiScale)
    {
        try
        {
            if (_disposed || !double.IsFinite(dipWidth) ||
                !double.IsFinite(dipHeight))
                return;
            var (pixelWidth, pixelHeight, scale) =
                D3DInkLogic.SurfaceSize(dipWidth, dipHeight,
                                        dpiScale);
            lock (_gate)
            {
                if (_pendingResize != null &&
                    ReferenceEquals(_pendingResize, _lastEnqueued))
                {
                    _pendingResize.PixelWidth = pixelWidth;
                    _pendingResize.PixelHeight = pixelHeight;
                    _pendingResize.Scale = scale;
                    return;
                }
                var job = new ResizeJob(pixelWidth, pixelHeight,
                                        scale);
                _pendingResize = job;
                EnqueueLocked(job);
            }
        }
        catch (Exception ex)
        {
            Fail("resize-exception " + ex.GetType().Name);
        }
    }

    /// <summary>Clear both surfaces transparent (new
    /// stroke). Returns the clear generation to await via
    /// <see cref="ClearCompleted"/>, or -1 when the surface
    /// is failed/disposed (no ack will fire).</summary>
    public int BeginStroke() => EnqueueClear();

    /// <summary>Clear both surfaces transparent. See
    /// <see cref="BeginStroke"/> for the generation.</summary>
    public int Clear() => EnqueueClear();

    /// <summary>Draw one accumulated wet segment (ribbon strip
    /// plus optional round start cap) into the segments surface.
    /// Never dropped; queue overflow is a surface failure so the
    /// caller can replay the stroke on the WPF path.</summary>
    public void DrawSegment(
        IReadOnlyList<(double X, double Y)> leftsDip,
        IReadOnlyList<(double X, double Y)> rightsDip,
        byte r, byte g, byte b,
        (double X, double Y, double R)? startCapDip,
        double toleranceDip = InkGeometry
            .EdgeSimplifyTolerancePt)
    {
        try
        {
            if (_disposed || _failed != 0) return;
            var lefts = CopyPoints(leftsDip);
            var rights = CopyPoints(rightsDip);
            if (!AllFinite(lefts) || !AllFinite(rights) ||
                (startCapDip is { } cap && !FiniteCap(cap)))
            {
                Fail("non-finite-segment-coordinate");
                return;
            }
            var job = new SegmentJob(lefts, rights, r, g, b,
                                     startCapDip, toleranceDip);
            bool overflow;
            lock (_gate)
            {
                overflow = _queuedSegments >=
                           D3DInkLogic.MaxQueuedSegments;
                if (!overflow)
                {
                    _queuedSegments++;
                    EnqueueLocked(job);
                }
            }
            if (overflow)
                Fail("segment-queue-full bound=" +
                     D3DInkLogic.MaxQueuedSegments);
        }
        catch (Exception ex)
        {
            Fail("draw-segment-exception " + ex.GetType().Name);
        }
    }

    /// <summary>Clear the tip surface and draw the transient tip
    /// (ribbon plus optional start/end caps). Coalesces: only
    /// the latest pending tip is drawn.</summary>
    public void DrawTip(
        IReadOnlyList<(double X, double Y)> leftsDip,
        IReadOnlyList<(double X, double Y)> rightsDip,
        byte r, byte g, byte b,
        (double X, double Y, double R)? startCapDip,
        (double X, double Y, double R)? endCapDip,
        double toleranceDip = InkGeometry
            .EdgeSimplifyTolerancePt)
    {
        try
        {
            if (_disposed || _failed != 0) return;
            var job = new TipJob(CopyPoints(leftsDip),
                                 CopyPoints(rightsDip), r, g, b,
                                 startCapDip, endCapDip,
                                 toleranceDip);
            EnqueueTip(job);
        }
        catch (Exception ex)
        {
            Fail("draw-tip-exception " + ex.GetType().Name);
        }
    }

    /// <summary>Clear the tip surface and draw a round dot
    /// (pen-down / tap tip). Coalesces with pending tips.</summary>
    public void DrawTipDot(double cxDip, double cyDip,
                           double radiusDip,
                           byte r, byte g, byte b)
    {
        try
        {
            if (_disposed || _failed != 0 ||
                !double.IsFinite(cxDip) ||
                !double.IsFinite(cyDip) ||
                !double.IsFinite(radiusDip) || radiusDip <= 0)
                return;
            EnqueueTip(TipJob.Dot(cxDip, cyDip, radiusDip,
                                  r, g, b));
        }
        catch (Exception ex)
        {
            Fail("draw-tip-dot-exception " + ex.GetType().Name);
        }
    }

    /// <summary>Detach the back buffers (synchronously when
    /// called on the UI thread, as contracted), then release
    /// every COM interface exactly once, in reverse creation
    /// order, on the ink thread. Never throws; idempotent. The
    /// join is bounded so a wedged driver cannot hang shutdown —
    /// the background ink thread then finishes (or not) alone.</summary>
    public void Dispose()
    {
        try
        {
            if (_disposed) return;
            _disposed = true;
            _healthy = false;
            try
            {
                SegmentsImage.IsFrontBufferAvailableChanged -=
                    OnFrontBufferAvailableChanged;
                TipImage.IsFrontBufferAvailableChanged -=
                    OnFrontBufferAvailableChanged;
            }
            catch { /* teardown only */ }

            if (_dispatcher.CheckAccess())
                DetachBackBuffersOnUi();
            else
            {
                try
                {
                    _dispatcher.BeginInvoke(
                        DispatcherPriority.Normal,
                        new Action(DetachBackBuffersOnUi));
                }
                catch { /* dispatcher gone; presenter is gone too */ }
            }

            lock (_gate)
            {
                EnqueueLocked(new ShutdownJob());
                Monitor.PulseAll(_gate);
            }
            if (!ReferenceEquals(Thread.CurrentThread, _thread))
                _thread.Join(TimeSpan.FromMilliseconds(1500));
        }
        catch { /* Dispose never throws */ }
    }

    // ---- enqueue helpers -------------------------------------

    private int EnqueueClear()
    {
        try
        {
            if (_disposed || _failed != 0) return -1;
            lock (_gate)
            {
                // Trial7: every clear enqueues with its own
                // generation (no coalescing): a coalesced
                // clear whose ack already fired would leave
                // the presenter hidden forever. Clears are
                // cheap and bounded by stroke commits.
                int gen = ++_clearGen;
                EnqueueLocked(new ClearJob(gen));
                return gen;
            }
        }
        catch (Exception ex)
        {
            Fail("clear-exception " + ex.GetType().Name);
            return -1;
        }
    }

    private void AckClear(int generation) =>
        BeginInvokeRender(() =>
        {
            try { ClearCompleted?.Invoke(generation); }
            catch { /* presenter gone */ }
        });

    private void EnqueueTip(TipJob job)
    {
        lock (_gate)
        {
            // Replace only a tip that is still the tail job: a
            // tip queued before a Clear/segment must keep its
            // place, or the newer tip would be cleared/covered
            // by the job that followed the old one.
            if (_pendingTip != null &&
                ReferenceEquals(_pendingTip, _lastEnqueued))
            {
                _pendingTip.CopyFrom(job);
                return;
            }
            _pendingTip = job;
            EnqueueLocked(job);
        }
    }

    private void EnqueueLocked(Job job)
    {
        _queue.Enqueue(job);
        _lastEnqueued = job;
        Monitor.PulseAll(_gate);
    }

    private void EnqueueReleaseRetired(int generation)
    {
        lock (_gate)
            EnqueueLocked(new ReleaseRetiredJob(generation));
    }

    private static (double X, double Y)[] CopyPoints(
        IReadOnlyList<(double X, double Y)>? points) =>
        points == null || points.Count == 0
            ? Array.Empty<(double X, double Y)>()
            : points.ToArray();

    private static bool AllFinite((double X, double Y)[] points)
    {
        foreach (var p in points)
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
                return false;
        return true;
    }

    private static bool FiniteCap((double X, double Y, double R) cap) =>
        double.IsFinite(cap.X) && double.IsFinite(cap.Y) &&
        double.IsFinite(cap.R);

    // ---- failure / logging ------------------------------------

    /// <summary>Flip to the WPF path permanently: log once,
    /// invoke onFailure once on the UI dispatcher. Safe from
    /// any thread; later calls are no-ops.</summary>
    private void Fail(string reason)
    {
        if (Interlocked.Exchange(ref _failed, 1) != 0) return;
        _healthy = false;
        if (!_deviceNamed)
            _deviceDescription = "unavailable: " + reason;
        SafeLog("d3d surface fallback reason=" + reason +
                " device=" + _deviceDescription);
        if (_disposed) return;
        void Notify()
        {
            try { _onFailure(reason); }
            catch { /* parent callback must not kill a thread */ }
        }
        try
        {
            if (_dispatcher.CheckAccess()) Notify();
            else _dispatcher.BeginInvoke(
                     DispatcherPriority.Normal, new Action(Notify));
        }
        catch { /* dispatcher shut down; nothing to replay into */ }
    }

    private void SafeLog(string message)
    {
        try { _log(message); }
        catch { /* diagnostics must never break ink */ }
    }

    // ---- UI-thread presentation --------------------------------

    private void OnFrontBufferAvailableChanged(
        object sender, DependencyPropertyChangedEventArgs e)
    {
        // WPF dropped (or regained) the front buffer, e.g. a
        // display change: when it is back, the ink thread
        // re-publishes the current surfaces as back buffers.
        try
        {
            if (_disposed || _failed != 0) return;
            if (!SegmentsImage.IsFrontBufferAvailable &&
                !TipImage.IsFrontBufferAvailable)
                return;
            lock (_gate)
                EnqueueLocked(new RepublishJob());
        }
        catch { /* event handler never throws */ }
    }

    /// <summary>Swap both D3DImage back buffers to a newly
    /// created surface pair (UI thread). Skipped when stale
    /// (a newer resize already superseded it) or while the
    /// front buffer is unavailable (the republish job retries
    /// when it returns); retired surfaces are released on the
    /// ink thread only after a swap actually replaced them.</summary>
    private void ApplySwap(int generation, IntPtr segmentsSurface,
                           IntPtr tipSurface, int pixelWidth,
                           int pixelHeight)
    {
        bool releaseRetired = false;
        lock (_swapLock)
        {
            if (_disposed || generation != _latestSwapGen)
            {
                releaseRetired = !_disposed;
            }
            else if (!SegmentsImage.IsFrontBufferAvailable ||
                     !TipImage.IsFrontBufferAvailable)
            {
                return; // republish on front-buffer return
            }
            else
            {
                bool segLocked = false, tipLocked = false;
                try
                {
                    SegmentsImage.Lock();
                    segLocked = true;
                    TipImage.Lock();
                    tipLocked = true;
                    SegmentsImage.SetBackBuffer(
                        D3DResourceType.IDirect3DSurface9,
                        segmentsSurface);
                    TipImage.SetBackBuffer(
                        D3DResourceType.IDirect3DSurface9,
                        tipSurface);
                    var full = new Int32Rect(0, 0, pixelWidth,
                                             pixelHeight);
                    SegmentsImage.AddDirtyRect(full);
                    TipImage.AddDirtyRect(full);
                    _uiBackBufferSet = true;
                    _uiPixelWidth = pixelWidth;
                    _uiPixelHeight = pixelHeight;
                    releaseRetired = true;
                }
                catch (Exception ex)
                {
                    Fail("set-backbuffer " + ex.GetType().Name);
                    return;
                }
                finally
                {
                    if (tipLocked) TipImage.Unlock();
                    if (segLocked) SegmentsImage.Unlock();
                }
            }
        }
        if (releaseRetired)
            EnqueueReleaseRetired(generation);
    }

    private void DetachBackBuffersOnUi()
    {
        lock (_swapLock)
        {
            _uiBackBufferSet = false;
            DetachOne(SegmentsImage);
            DetachOne(TipImage);
        }

        static void DetachOne(D3DImage image)
        {
            bool locked = false;
            try
            {
                image.Lock();
                locked = true;
                image.SetBackBuffer(
                    D3DResourceType.IDirect3DSurface9, IntPtr.Zero);
            }
            catch { /* teardown only */ }
            finally
            {
                if (locked)
                {
                    try { image.Unlock(); }
                    catch { /* teardown only */ }
                }
            }
        }
    }

    private void ScheduleDirtyNotifications()
    {
        bool scheduleSegments = false, scheduleTip = false;
        lock (_dirtyGate)
        {
            if (_hasDirtySegments && !_notifySegmentsScheduled)
            {
                _notifySegmentsScheduled = true;
                scheduleSegments = true;
            }
            if (_hasDirtyTip && !_notifyTipScheduled)
            {
                _notifyTipScheduled = true;
                scheduleTip = true;
            }
        }
        if (scheduleSegments)
            BeginInvokeRender(() => ApplyDirty(segments: true));
        if (scheduleTip)
            BeginInvokeRender(() => ApplyDirty(segments: false));
    }

    private void BeginInvokeRender(Action action)
    {
        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render,
                                    action);
        }
        catch { /* dispatcher gone; dirty rects are moot */ }
    }

    private void ApplyDirty(bool segments)
    {
        RectI rect;
        lock (_dirtyGate)
        {
            if (segments)
            {
                rect = _dirtySegments;
                _dirtySegments = default;
                _hasDirtySegments = false;
                _notifySegmentsScheduled = false;
            }
            else
            {
                rect = _dirtyTip;
                _dirtyTip = default;
                _hasDirtyTip = false;
                _notifyTipScheduled = false;
            }
        }
        if (rect.IsEmpty) return;
        lock (_swapLock)
        {
            if (_disposed || !_uiBackBufferSet) return;
            var image = segments ? SegmentsImage : TipImage;
            if (!image.IsFrontBufferAvailable) return;
            // A resize may have swapped in a smaller back buffer
            // since this rect accumulated; clamp to what is
            // actually presented (the swap added a full dirty).
            rect = rect.ClampTo(_uiPixelWidth, _uiPixelHeight);
            if (rect.IsEmpty) return;
            bool locked = false;
            try
            {
                image.Lock();
                locked = true;
                image.AddDirtyRect(new Int32Rect(
                    rect.X, rect.Y, rect.Width, rect.Height));
            }
            catch (Exception ex)
            {
                Fail("add-dirty-rect " + ex.GetType().Name);
            }
            finally
            {
                if (locked)
                {
                    try { image.Unlock(); }
                    catch { /* already failing over */ }
                }
            }
        }
    }

    // ---- ink thread --------------------------------------------

    private void InkThreadMain()
    {
        try
        {
            InitDevice();
        }
        catch (Exception ex)
        {
            Fail(ReasonOf(ex, "device-create"));
        }

        while (true)
        {
            Job job;
            lock (_gate)
            {
                while (_queue.Count == 0)
                    Monitor.Wait(_gate);
                job = _queue.Dequeue();
                if (job is SegmentJob) _queuedSegments--;
                if (ReferenceEquals(job, _pendingTip))
                    _pendingTip = null;
                if (ReferenceEquals(job, _pendingResize))
                    _pendingResize = null;
            }

            if (job is ShutdownJob)
            {
                ShutdownDevice();
                return;
            }

            try
            {
                Process(job);
            }
            catch (Exception ex)
            {
                // Presenter hidden awaiting ack must not
                // strand even when the clear itself failed
                // (failure callback hides it permanently).
                if (job is ClearJob failedClear)
                    AckClear(failedClear.Generation);
                Fail(ReasonOf(ex, "ink-thread"));
            }

            // Flush + notify when the queue drains (the common
            // case: one segment, presented at once) or at least
            // every ~8 ms during a burst, so wet ink never waits
            // for a pause in the stroke to appear.
            try
            {
                if (_failed != 0)
                {
                    lock (_dirtyGate)
                    {
                        _hasDirtySegments = false;
                        _hasDirtyTip = false;
                    }
                }
                else if (HasDirty())
                {
                    bool queueEmpty;
                    lock (_gate) queueEmpty = _queue.Count == 0;
                    long now = Environment.TickCount64;
                    if (queueEmpty || now - _lastFlushMs >= 8)
                    {
                        FlushGpu();
                        _lastFlushMs = now;
                        ScheduleDirtyNotifications();
                    }
                }
            }
            catch (Exception ex)
            {
                Fail(ReasonOf(ex, "gpu-flush"));
            }
        }
    }

    private bool HasDirty()
    {
        lock (_dirtyGate)
            return _hasDirtySegments || _hasDirtyTip;
    }

    private static string ReasonOf(Exception ex, string where) =>
        ex is D3DFailureException failure
            ? failure.Reason
            : where + "-exception " + ex.GetType().Name + ": " +
              ex.Message;

    private void Process(Job job)
    {
        switch (job)
        {
            case ReleaseRetiredJob release:
                ReleaseRetired(release.Generation);
                return;
            case RepublishJob:
                if (_failed == 0 && _segments != null &&
                    _tip != null)
                    DispatchSwap();
                return;
        }
        if (_failed != 0 || _disposed ||
            _device == IntPtr.Zero)
        {
            // Nothing to clear, but the presenter is hidden
            // awaiting this ack: always ack a clear.
            if (job is ClearJob earlyClear)
                AckClear(earlyClear.Generation);
            return;
        }

        switch (job)
        {
            case ResizeJob resize:
                ProcessResize(resize);
                break;
            case ClearJob clear:
                if (_segments != null && _tip != null)
                {
                    CheckDeviceState();
                    ClearSurface(_segments);
                    ClearSurface(_tip);
                    MarkFullDirty();
                }
                AckClear(clear.Generation);
                break;
            case SegmentJob segment:
                ProcessSegment(segment);
                break;
            case TipJob tip:
                ProcessTip(tip);
                break;
        }
    }

    private void ProcessResize(ResizeJob job)
    {
        _scale = job.Scale;
        if (_segments != null && _tip != null &&
            job.PixelWidth == _pixelWidth &&
            job.PixelHeight == _pixelHeight)
        {
            // Same pixels, new DIP mapping: content stays, the
            // presenter redraws; just present it all again.
            MarkFullDirty();
            return;
        }

        CheckDeviceState();
        SurfaceSet? newSegments = null, newTip = null;
        try
        {
            newSegments = CreateSurfaceSet(job.PixelWidth,
                                           job.PixelHeight);
            newTip = CreateSurfaceSet(job.PixelWidth,
                                      job.PixelHeight);
            ClearSurface(newSegments);
            ClearSurface(newTip);
        }
        catch
        {
            if (newTip != null) ReleaseSurfaceSet(newTip);
            if (newSegments != null) ReleaseSurfaceSet(newSegments);
            throw;
        }

        int generation = ++_generation;
        newSegments.Generation = generation;
        newTip.Generation = generation;
        if (_segments != null) _retired.Add(_segments);
        if (_tip != null) _retired.Add(_tip);
        _segments = newSegments;
        _tip = newTip;
        _pixelWidth = job.PixelWidth;
        _pixelHeight = job.PixelHeight;
        ApplyRenderStates();
        DispatchSwap();
        MarkFullDirty();

        long now = Environment.TickCount64;
        if (now - _lastResizeLogMs >= 500)
        {
            _lastResizeLogMs = now;
            SafeLog("d3d surface resize " + _pixelWidth + "x" +
                    _pixelHeight + " scale=" +
                    _scale.ToString("0.###") + " msaa=" +
                    MsaaText(_segments?.MsaaLevel ?? 0) +
                    " feather=1px device=" +
                    _deviceDescription);
        }
    }

    private void DispatchSwap()
    {
        if (_segments == null || _tip == null) return;
        int generation = _generation;
        _latestSwapGen = generation;
        IntPtr segmentsSurface = _segments.TextureSurface;
        IntPtr tipSurface = _tip.TextureSurface;
        int pixelWidth = _pixelWidth, pixelHeight = _pixelHeight;
        BeginInvokeRender(() => ApplySwap(
            generation, segmentsSurface, tipSurface,
            pixelWidth, pixelHeight));
    }

    private void ProcessSegment(SegmentJob job)
    {
        if (_segments == null)
            throw new D3DFailureException("draw-before-resize");
        CheckDeviceState();
        var primitives = BuildPrimitives(
            job.Lefts, job.Rights, job.StartCap, null,
            Colour(job.R, job.G, job.B), job.ToleranceDip);
        if (primitives.Count == 0) return;
        DrawInto(_segments, clearFirst: false, primitives);
        MarkDirty(segments: true,
                  BoundsOf(job.Lefts, job.Rights, job.StartCap,
                           null));
        if (!_firstSegmentLogged)
        {
            _firstSegmentLogged = true;
            SafeLog("d3d surface first segment msaa=" +
                    MsaaText(_msaaLevel) + " device=" +
                    _deviceDescription);
        }
    }

    private void ProcessTip(TipJob job)
    {
        if (_tip == null) return; // transient; next tip draws
        CheckDeviceState();
        uint colour = Colour(job.R, job.G, job.B);
        List<(int Type, Vertex[] Vertices)> primitives =
            job.IsDot
                ? new List<(int, Vertex[])>
                  {
                      (D3DPT_TRIANGLEFAN, CapVertices(
                          job.DotCx, job.DotCy, job.DotRadius,
                          colour)),
                      (D3DPT_TRIANGLESTRIP, CapRingVertices(
                          job.DotCx, job.DotCy, job.DotRadius,
                          colour)),
                  }
                : BuildPrimitives(job.Lefts, job.Rights,
                                  job.StartCap, job.EndCap,
                                  colour, job.ToleranceDip);
        DrawInto(_tip, clearFirst: true, primitives);
        // The tip surface was cleared: everything previously
        // shown must be presented again, not just the new tip.
        MarkFullDirtyTip();
    }

    /// <summary>Ribbon strip + caps as triangle primitives in
    /// pixel space, identical geometry to the WPF wet fill
    /// (D3DInkLogic.RibbonStrip / CapFan).</summary>
    private List<(int Type, Vertex[] Vertices)> BuildPrimitives(
        (double X, double Y)[] lefts,
        (double X, double Y)[] rights,
        (double X, double Y, double R)? startCap,
        (double X, double Y, double R)? endCap,
        uint colour,
        double toleranceDip = InkGeometry
            .EdgeSimplifyTolerancePt)
    {
        var primitives = new List<(int, Vertex[])>();
        if (startCap is { } start && start.R > 0)
        {
            primitives.Add((D3DPT_TRIANGLEFAN, CapVertices(
                start.X, start.Y, start.R, colour)));
            primitives.Add((D3DPT_TRIANGLESTRIP,
                CapRingVertices(start.X, start.Y, start.R,
                                colour)));
        }
        // Trial4 feather AA: live edge coverage at full
        // resolution with no MSAA surface (dropped above
        // ~2Mpx, which every 4K board exceeds).
        foreach (var strip in D3DInkLogic.FeatheredRibbon(
                     lefts, rights, _scale, toleranceDip))
        {
            if (strip.Count < 3) continue;
            var vertices = new Vertex[strip.Count];
            for (int i = 0; i < strip.Count; i++)
                vertices[i] = MakeVertex(
                    strip[i].X * _scale, strip[i].Y * _scale,
                    ColourWithAlpha(colour, strip[i].Alpha));
            primitives.Add((D3DPT_TRIANGLESTRIP, vertices));
        }
        if (endCap is { } end && end.R > 0)
        {
            primitives.Add((D3DPT_TRIANGLEFAN, CapVertices(
                end.X, end.Y, end.R, colour)));
            primitives.Add((D3DPT_TRIANGLESTRIP,
                CapRingVertices(end.X, end.Y, end.R, colour)));
        }
        return primitives;
    }

    private Vertex[] CapVertices(double cxDip, double cyDip,
                                 double radiusDip, uint colour)
    {
        // Trial7 centre ramp: opaque core fan shrunk
        // 0.5px inside the edge; FeatheredCapRing ramps
        // 255@-0.5px -> 0@+0.5px around it.
        var fan = D3DInkLogic.CapFan(cxDip * _scale,
                                     cyDip * _scale,
                                     Math.Max(0,
                                         radiusDip * _scale
                                         - D3DInkLogic
                                             .FeatherPx / 2));
        var vertices = new Vertex[fan.Count];
        for (int i = 0; i < fan.Count; i++)
            vertices[i] = MakeVertex(fan[i].X, fan[i].Y, colour);
        return vertices;
    }

    private Vertex[] CapRingVertices(
        double cxDip, double cyDip, double radiusDip,
        uint colour)
    {
        var ring = D3DInkLogic.FeatheredCapRing(
            cxDip * _scale, cyDip * _scale,
            radiusDip * _scale);
        var vertices = new Vertex[ring.Count];
        for (int i = 0; i < ring.Count; i++)
            vertices[i] = MakeVertex(ring[i].X, ring[i].Y,
                ColourWithAlpha(colour, ring[i].Alpha));
        return vertices;
    }

    private static uint ColourWithAlpha(uint colour, byte alpha) =>
        (colour & 0x00FFFFFFu) | ((uint)alpha << 24);

    private static Vertex MakeVertex(double pixelX, double pixelY,
                                     uint colour) => new()
    {
        // Direct3D 9 screen space puts pixel centres on integer
        // coordinates; canvas DIP puts them at half-integers.
        // The -0.5 makes the D3D fill land on the same pixels
        // as the WPF fill of the identical ribbon.
        X = (float)(pixelX - 0.5),
        Y = (float)(pixelY - 0.5),
        Z = 0f,
        Rhw = 1f,
        Diffuse = colour,
    };

    private static uint Colour(byte r, byte g, byte b) =>
        0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;

    private static (double MinX, double MinY, double MaxX,
                    double MaxY)? BoundsOf(
        (double X, double Y)[] lefts,
        (double X, double Y)[] rights,
        (double X, double Y, double R)? startCap,
        (double X, double Y, double R)? endCap)
    {
        double minX = double.PositiveInfinity,
               minY = double.PositiveInfinity,
               maxX = double.NegativeInfinity,
               maxY = double.NegativeInfinity;
        void Include(double x, double y)
        {
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
        }
        foreach (var p in lefts) Include(p.X, p.Y);
        foreach (var p in rights) Include(p.X, p.Y);
        if (startCap is { } s)
        {
            Include(s.X - s.R, s.Y - s.R);
            Include(s.X + s.R, s.Y + s.R);
        }
        if (endCap is { } e)
        {
            Include(e.X - e.R, e.Y - e.R);
            Include(e.X + e.R, e.Y + e.R);
        }
        return double.IsFinite(minX)
            ? (minX, minY, maxX, maxY)
            : null;
    }

    private void MarkDirty(bool segments,
        (double MinX, double MinY, double MaxX, double MaxY)? bounds)
    {
        if (bounds is not { } b) return;
        // Dirty rects are back-buffer pixels; 2px padding covers
        // MSAA edge coverage outside the exact geometry bounds.
        var (x, y, width, height) = D3DInkLogic.ClampDirty(
            b.MinX * _scale - 2, b.MinY * _scale - 2,
            (b.MaxX - b.MinX) * _scale + 4,
            (b.MaxY - b.MinY) * _scale + 4,
            _pixelWidth, _pixelHeight);
        if (width <= 0 || height <= 0) return;
        var rect = new RectI(x, y, width, height);
        lock (_dirtyGate)
        {
            if (segments)
            {
                _dirtySegments = _hasDirtySegments
                    ? _dirtySegments.Union(rect) : rect;
                _hasDirtySegments = true;
            }
            else
            {
                _dirtyTip = _hasDirtyTip
                    ? _dirtyTip.Union(rect) : rect;
                _hasDirtyTip = true;
            }
        }
    }

    private void MarkFullDirty()
    {
        lock (_dirtyGate)
        {
            _dirtySegments = new RectI(0, 0, _pixelWidth,
                                       _pixelHeight);
            _hasDirtySegments = true;
            _dirtyTip = new RectI(0, 0, _pixelWidth,
                                  _pixelHeight);
            _hasDirtyTip = true;
        }
    }

    private void MarkFullDirtyTip()
    {
        lock (_dirtyGate)
        {
            _dirtyTip = new RectI(0, 0, _pixelWidth,
                                  _pixelHeight);
            _hasDirtyTip = true;
        }
    }

    // ---- device creation / teardown (ink thread) ---------------

    private void InitDevice()
    {
        // Hidden window for CreateDeviceEx: a message-only
        // window owned by this thread (no visible window, no
        // message pump needed — we never Present to it). Some
        // drivers reject a message-only focus window, so device
        // creation retries on the desktop window before failing.
        _hwnd = CreateWindowExW(
            0, "STATIC", null, 0, 0, 0, 0, 0, HWND_MESSAGE,
            IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        _ownWindow = _hwnd != IntPtr.Zero;

        int hr = Direct3DCreate9Ex(D3D_SDK_VERSION, out _d3d);
        if (hr < 0 || _d3d == IntPtr.Zero)
            throw new D3DFailureException(
                "direct3dcreate9ex " + HrText(hr));

        ReadAdapterDescription();
        int adapterFormat = ReadAdapterFormat();

        // A8R8G8B8 render-target texture is the one format the
        // whole design rests on (alpha for AA edges + group
        // opacity); no substitute, fail to the WPF path.
        hr = V<CheckDeviceFormatDelegate>(_d3d, 10)(
            _d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL,
            adapterFormat, D3DUSAGE_RENDERTARGET,
            D3DRTYPE_TEXTURE, D3DFMT_A8R8G8B8);
        if (hr < 0)
            throw new D3DFailureException(
                "a8r8g8b8-render-target-unsupported " +
                HrText(hr));

        _msaaLevel = ProbeMsaaLevel();

        string windowKind;
        string vertexProcessing;
        CreateDeviceWithFallbacks(out windowKind,
                                  out vertexProcessing);

        // Keep the device back buffer so render targets can be
        // unbound before their surfaces are released.
        hr = V<GetBackBufferDelegate>(_device, 18)(
            _device, 0, 0, D3DBACKBUFFER_TYPE_MONO,
            out _backBuffer);
        if (hr < 0) _backBuffer = IntPtr.Zero;

        ApplyRenderStates();
        Check(V<SetFvfDelegate>(_device, 89)(
            _device, D3DFVF_XYZRHW_DIFFUSE), "set-fvf");

        // Event query used to flush submitted work before
        // notifying WPF, so the shared texture it samples is
        // never a frame stale. Optional: without it the surface
        // still works, just without the explicit flush.
        hr = V<CreateQueryDelegate>(_device, 118)(
            _device, D3DQUERYTYPE_EVENT, out _query);
        if (hr < 0) _query = IntPtr.Zero;

        SafeLog("d3d surface created device=" +
                _deviceDescription + " msaa=" +
                MsaaText(_msaaLevel) + " flush=" +
                (_query != IntPtr.Zero ? "event" : "none") +
                " vp=" + vertexProcessing + " window=" +
                windowKind);
    }

    private void ReadAdapterDescription()
    {
        // D3DADAPTER_IDENTIFIER9 is 1100 bytes: Driver[512],
        // Description[512], DeviceName[32], then version/ids.
        // Read it as a raw buffer; only the two strings matter.
        IntPtr buffer = Marshal.AllocHGlobal(1100);
        try
        {
            int hr = V<GetAdapterIdentifierDelegate>(_d3d, 5)(
                _d3d, D3DADAPTER_DEFAULT, 0, buffer);
            if (hr < 0) return;
            string description =
                ReadAnsi(buffer + 512, 512);
            string driver = ReadAnsi(buffer, 512);
            if (description.Length == 0) return;
            _deviceDescription = driver.Length > 0
                ? description + " (" + driver + ")"
                : description;
            _deviceNamed = true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string ReadAnsi(IntPtr ptr, int maxLength)
    {
        int length = 0;
        while (length < maxLength &&
               Marshal.ReadByte(ptr, length) != 0)
            length++;
        if (length == 0) return "";
        var bytes = new byte[length];
        Marshal.Copy(ptr, bytes, 0, length);
        string text = System.Text.Encoding.ASCII.GetString(bytes);
        // Diagnostics are one line per entry; keep it that way.
        return text.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private int ReadAdapterFormat()
    {
        int hr = V<GetAdapterDisplayModeDelegate>(_d3d, 8)(
            _d3d, D3DADAPTER_DEFAULT, out var mode);
        return hr >= 0 && mode.Format != D3DFMT_UNKNOWN
            ? mode.Format
            : D3DFMT_X8R8G8B8;
    }

    private int ProbeMsaaLevel()
    {
        foreach (int level in new[] { 4, 2 })
        {
            int hr = V<CheckDeviceMultiSampleTypeDelegate>(
                _d3d, 11)(
                _d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL,
                D3DFMT_A8R8G8B8, windowed: 1, level,
                out _);
            if (hr >= 0) return level;
        }
        return 0;
    }

    private void CreateDeviceWithFallbacks(out string windowKind,
                                           out string vpKind)
    {
        // Order: message-only window first (our own, invisible),
        // desktop window only if the driver rejects it; hardware
        // vertex processing first, software only on failure.
        var windows = new List<(IntPtr Hwnd, string Kind)>();
        if (_hwnd != IntPtr.Zero)
            windows.Add((_hwnd, "message-only"));
        IntPtr desktop = GetDesktopWindow();
        if (desktop != IntPtr.Zero && desktop != _hwnd)
            windows.Add((desktop, "desktop"));
        if (windows.Count == 0)
            throw new D3DFailureException("no-window-handle");

        int lastHr = 0;
        foreach (var (hwnd, kind) in windows)
        {
            foreach (var (flags, vp) in new[]
            {
                (D3DCREATE_MULTITHREADED | D3DCREATE_FPU_PRESERVE |
                 D3DCREATE_HARDWARE_VERTEXPROCESSING, "hardware"),
                (D3DCREATE_MULTITHREADED | D3DCREATE_FPU_PRESERVE |
                 D3DCREATE_SOFTWARE_VERTEXPROCESSING, "software"),
            })
            {
                var present = new PresentParameters
                {
                    BackBufferWidth = 16,
                    BackBufferHeight = 16,
                    BackBufferFormat = D3DFMT_UNKNOWN,
                    BackBufferCount = 1,
                    MultiSampleType = 0,
                    MultiSampleQuality = 0,
                    SwapEffect = D3DSWAPEFFECT_DISCARD,
                    DeviceWindow = hwnd,
                    Windowed = 1,
                    EnableAutoDepthStencil = 0,
                    AutoDepthStencilFormat = D3DFMT_UNKNOWN,
                    Flags = 0,
                    FullScreenRefreshRateInHz = 0,
                    PresentationInterval =
                        D3DPRESENT_INTERVAL_IMMEDIATE,
                };
                int hr = V<CreateDeviceExDelegate>(_d3d, 20)(
                    _d3d, D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL,
                    hwnd, flags, ref present, IntPtr.Zero,
                    out _device);
                if (hr >= 0 && _device != IntPtr.Zero)
                {
                    _deviceWindow = hwnd;
                    windowKind = kind;
                    vpKind = vp;
                    return;
                }
                lastHr = hr;
                Release(ref _device);
            }
        }
        throw new D3DFailureException(
            "create-device-ex " + HrText(lastHr));
    }

    private void ApplyRenderStates()
    {
        if (_device == IntPtr.Zero) return;
        var set = V<SetRenderStateDelegate>(_device, 57);
        // Opaque vertices; blending exists so MSAA-resolved AA
        // edge alpha composites correctly over earlier ink.
        Check(set(_device, D3DRS_ALPHABLENDENABLE, 1),
              "render-state alphablend");
        Check(set(_device, D3DRS_SRCBLEND, D3DBLEND_SRCALPHA),
              "render-state srcblend");
        Check(set(_device, D3DRS_DESTBLEND,
                  D3DBLEND_INVSRCALPHA),
              "render-state destblend");
        Check(set(_device, D3DRS_CULLMODE, D3DCULL_NONE),
              "render-state cull");
        Check(set(_device, D3DRS_ZENABLE, 0),
              "render-state zenable");
        Check(set(_device, D3DRS_ZWRITEENABLE, 0),
              "render-state zwrite");
        Check(set(_device, D3DRS_ALPHATESTENABLE, 0),
              "render-state alphatest");
        Check(set(_device, D3DRS_LIGHTING, 0),
              "render-state lighting");
    }

    private void CheckDeviceState()
    {
        // IDirect3DDevice9Ex::CheckDeviceState (the Ex
        // replacement for TestCooperativeLevel). S_PRESENT_
        // OCCLUDED and friends are success codes (>= 0): our
        // window is hidden by design, occlusion is not loss.
        int hr = V<CheckDeviceStateDelegate>(_device, 128)(
            _device, _deviceWindow);
        if (hr < 0)
            throw new D3DFailureException(
                "device-state " + HrText(hr));
    }

    private SurfaceSet CreateSurfaceSet(int pixelWidth,
                                        int pixelHeight)
    {
        IntPtr texture = IntPtr.Zero, surface = IntPtr.Zero,
               msaa = IntPtr.Zero;
        try
        {
            IntPtr sharedHandle = IntPtr.Zero;
            int hr = V<CreateTextureDelegate>(_device, 23)(
                _device, (uint)pixelWidth, (uint)pixelHeight,
                levels: 1, D3DUSAGE_RENDERTARGET,
                D3DFMT_A8R8G8B8, D3DPOOL_DEFAULT,
                out texture, ref sharedHandle);
            if (hr < 0 || texture == IntPtr.Zero)
                throw new D3DFailureException(
                    "create-shared-texture " + HrText(hr));

            hr = V<GetSurfaceLevelDelegate>(texture, 18)(
                texture, 0, out surface);
            if (hr < 0 || surface == IntPtr.Zero)
                throw new D3DFailureException(
                    "get-surface-level " + HrText(hr));

            // MSAA render target resolved into the texture by
            // StretchRect. Audit fix: the byte budget includes
            // MSAA bytes — level dropped above ~2 Mpx and
            // stepped down until the total cap holds (size
            // drop does not lower the probed level for later
            // smaller surfaces). Creation can still fail after
            // the capability probe (memory on a small iGPU):
            // step 4x -> 2x -> direct texture instead of
            // failing.
            int level = D3DInkLogic.MsaaLevelFor(
                pixelWidth, pixelHeight, _msaaLevel);
            if (level != _msaaLevel)
                SafeLog("d3d surface msaa budget " +
                        pixelWidth + "x" + pixelHeight +
                        " probed=" + MsaaText(_msaaLevel) +
                        " using=" + MsaaText(level) +
                        " bytes=" + D3DInkLogic.SurfaceBytes(
                            pixelWidth, pixelHeight, level));
            while (level > 0)
            {
                hr = V<CreateRenderTargetDelegate>(_device, 28)(
                    _device, (uint)pixelWidth,
                    (uint)pixelHeight, D3DFMT_A8R8G8B8,
                    level, 0, 0,
                    out msaa, IntPtr.Zero);
                if (hr >= 0 && msaa != IntPtr.Zero) break;
                Release(ref msaa);
                int lower = level == 4 ? 2 : 0;
                SafeLog("d3d surface msaa " + level +
                        "x render target failed " + HrText(hr) +
                        ", using " + MsaaText(lower));
                if (level == _msaaLevel) _msaaLevel = lower;
                level = lower;
            }

            var set = new SurfaceSet
            {
                Texture = texture,
                TextureSurface = surface,
                MsaaTarget = msaa,
                PixelWidth = pixelWidth,
                PixelHeight = pixelHeight,
                MsaaLevel = level,
            };
            texture = surface = msaa = IntPtr.Zero;
            return set;
        }
        finally
        {
            Release(ref msaa);
            Release(ref surface);
            Release(ref texture);
        }
    }

    private void ClearSurface(SurfaceSet set) =>
        DrawInto(set, clearFirst: true,
                 Array.Empty<(int, Vertex[])>());

    private void DrawInto(
        SurfaceSet set, bool clearFirst,
        IReadOnlyList<(int Type, Vertex[] Vertices)> primitives)
    {
        IntPtr target = set.MsaaTarget != IntPtr.Zero
            ? set.MsaaTarget
            : set.TextureSurface;
        Check(V<SetRenderTargetDelegate>(_device, 37)(
            _device, 0, target), "set-render-target");
        var viewport = new Viewport
        {
            X = 0,
            Y = 0,
            Width = (uint)set.PixelWidth,
            Height = (uint)set.PixelHeight,
            MinZ = 0f,
            MaxZ = 1f,
        };
        Check(V<SetViewportDelegate>(_device, 47)(
            _device, ref viewport), "set-viewport");

        if (clearFirst)
            Check(V<ClearDelegate>(_device, 43)(
                _device, 0, IntPtr.Zero, D3DCLEAR_TARGET,
                0x00000000, 1f, 0), "clear");

        if (primitives.Count > 0)
        {
            Check(V<BeginSceneDelegate>(_device, 41)(_device),
                  "begin-scene");
            Exception? drawError = null;
            try
            {
                var draw = V<DrawPrimitiveUpDelegate>(_device, 83);
                foreach (var (type, vertices) in primitives)
                {
                    if (vertices.Length < 3) continue;
                    var handle = GCHandle.Alloc(
                        vertices, GCHandleType.Pinned);
                    try
                    {
                        int hr = draw(
                            _device, type,
                            (uint)(vertices.Length - 2),
                            handle.AddrOfPinnedObject(),
                            Vertex.Stride);
                        if (hr < 0)
                            throw new D3DFailureException(
                                "draw-primitive-up " +
                                HrText(hr));
                    }
                    finally
                    {
                        handle.Free();
                    }
                }
            }
            catch (Exception ex)
            {
                drawError = ex;
            }
            int endHr = V<EndSceneDelegate>(_device, 42)(_device);
            if (drawError != null) throw drawError;
            Check(endHr, "end-scene");
        }

        if (set.MsaaTarget != IntPtr.Zero)
        {
            // MSAA resolve into the shared texture surface;
            // filter must be NONE for a multisampled source.
            Check(V<StretchRectDelegate>(_device, 34)(
                _device, set.MsaaTarget, IntPtr.Zero,
                set.TextureSurface, IntPtr.Zero,
                D3DTEXF_NONE), "stretch-rect-resolve");
        }
    }

    private void FlushGpu()
    {
        if (_query == IntPtr.Zero) return;
        Check(V<QueryIssueDelegate>(_query, 4)(
            _query, D3DISSUE_END), "query-issue");
        var getData = V<QueryGetDataDelegate>(_query, 5);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            int hr = getData(_query, IntPtr.Zero, 0,
                             D3DGETDATA_FLUSH);
            if (hr == 0) return; // S_OK: GPU reached the marker
            if (hr < 0)
                throw new D3DFailureException(
                    "query-get-data " + HrText(hr));
            // S_FALSE: still in flight.
            if (stopwatch.ElapsedMilliseconds > 3000)
                throw new D3DFailureException("gpu-flush-timeout");
            Thread.Yield();
        }
    }

    private void ReleaseRetired(int generation)
    {
        // Hold _swapLock so a UI swap that is about to present
        // one of these surfaces either happens first (WPF then
        // holds its own reference) or sees a stale generation
        // and skips the pointer entirely.
        lock (_swapLock)
        {
            for (int i = _retired.Count - 1; i >= 0; i--)
            {
                if (_retired[i].Generation >= generation)
                    continue;
                ReleaseSurfaceSet(_retired[i]);
                _retired.RemoveAt(i);
            }
        }
    }

    private void ReleaseSurfaceSet(SurfaceSet set)
    {
        // Reverse creation order: MSAA target, texture surface,
        // texture. Each interface released exactly once.
        Release(ref set.MsaaTarget);
        Release(ref set.TextureSurface);
        Release(ref set.Texture);
    }

    private void ShutdownDevice()
    {
        try
        {
            if (_device != IntPtr.Zero &&
                _backBuffer != IntPtr.Zero)
            {
                // Unbind our surfaces before releasing them.
                try
                {
                    V<SetRenderTargetDelegate>(_device, 37)(
                        _device, 0, _backBuffer);
                }
                catch { /* teardown only */ }
            }
            Release(ref _query);
            if (_tip != null) ReleaseSurfaceSet(_tip);
            if (_segments != null) ReleaseSurfaceSet(_segments);
            _tip = null;
            _segments = null;
            lock (_swapLock)
            {
                foreach (var set in _retired)
                    ReleaseSurfaceSet(set);
                _retired.Clear();
            }
            Release(ref _backBuffer);
            Release(ref _device);
            Release(ref _d3d);
        }
        catch { /* teardown only; process is letting go anyway */ }
        finally
        {
            if (_ownWindow && _hwnd != IntPtr.Zero)
            {
                try { DestroyWindow(_hwnd); }
                catch { /* teardown only */ }
                _hwnd = IntPtr.Zero;
            }
        }
    }

    private static void Release(ref IntPtr comObject)
    {
        if (comObject == IntPtr.Zero) return;
        IntPtr ptr = comObject;
        comObject = IntPtr.Zero;
        try
        {
            // IUnknown::Release, vtable index 2 on every COM
            // interface used here.
            V<ReleaseDelegate>(ptr, 2)(ptr);
        }
        catch { /* a failed Release must not stop teardown */ }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
            throw new D3DFailureException(what + " " + HrText(hr));
    }

    private static string HrText(int hr) =>
        "hr=0x" + ((uint)hr).ToString("X8");

    private static string MsaaText(int level) =>
        level == 0 ? "none" : level + "x";

    // ---- COM plumbing ------------------------------------------
    // Vtable indices verified against d3d9.h interface layouts
    // (IUnknown 0..2 on every interface):
    //   IDirect3D9:    GetAdapterIdentifier 5,
    //                  GetAdapterDisplayMode 8,
    //                  CheckDeviceFormat 10,
    //                  CheckDeviceMultiSampleType 11
    //   IDirect3D9Ex:  CreateDeviceEx 20 (after the 17 methods
    //                  of IDirect3D9 incl. IUnknown)
    //   IDirect3DDevice9: TestCooperativeLevel 3,
    //                  GetBackBuffer 18, CreateTexture 23,
    //                  CreateRenderTarget 28, StretchRect 34,
    //                  SetRenderTarget 37, BeginScene 41,
    //                  EndScene 42, Clear 43, SetViewport 47,
    //                  SetRenderState 57, DrawPrimitiveUP 83,
    //                  SetFVF 89, CreateQuery 118
    //   IDirect3DDevice9Ex: CheckDeviceState 128 (Device9 ends
    //                  at CreateQuery 118; Ex adds
    //                  SetConvolutionMonoKernel 119 ..
    //                  CheckDeviceState 128)
    //   IDirect3DTexture9: GetSurfaceLevel 18 (Resource 3..10,
    //                  BaseTexture 11..16, Texture
    //                  GetLevelDesc 17, GetSurfaceLevel 18)
    //   IDirect3DQuery9: Issue 4, GetData 5 (GetDevice 3)

    private static T V<T>(IntPtr comObject, int index)
        where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comObject);
        IntPtr method = Marshal.ReadIntPtr(
            vtable, index * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(method);
    }

    [DllImport("d3d9.dll", ExactSpelling = true)]
    private static extern int Direct3DCreate9Ex(
        uint sdkVersion, out IntPtr direct3D);

    [DllImport("user32.dll", CharSet = CharSet.Unicode,
               ExactSpelling = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string? windowName,
        uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode,
               ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterIdentifierDelegate(
        IntPtr self, uint adapter, uint flags, IntPtr identifier);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDisplayModeDelegate(
        IntPtr self, uint adapter, out DisplayMode mode);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckDeviceFormatDelegate(
        IntPtr self, uint adapter, int deviceType,
        int adapterFormat, uint usage, int resourceType,
        int checkFormat);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckDeviceMultiSampleTypeDelegate(
        IntPtr self, uint adapter, int deviceType,
        int surfaceFormat, int windowed, int multiSampleType,
        out uint qualityLevels);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateDeviceExDelegate(
        IntPtr self, uint adapter, int deviceType,
        IntPtr focusWindow, uint behaviorFlags,
        ref PresentParameters presentationParameters,
        IntPtr fullscreenDisplayMode, out IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckDeviceStateDelegate(
        IntPtr self, IntPtr destinationWindow);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBackBufferDelegate(
        IntPtr self, uint swapChain, uint backBuffer, int type,
        out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTextureDelegate(
        IntPtr self, uint width, uint height, uint levels,
        uint usage, int format, int pool, out IntPtr texture,
        ref IntPtr sharedHandle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetSurfaceLevelDelegate(
        IntPtr self, uint level, out IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateRenderTargetDelegate(
        IntPtr self, uint width, uint height, int format,
        int multiSample, uint multiSampleQuality, int lockable,
        out IntPtr surface, IntPtr sharedHandle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetRenderTargetDelegate(
        IntPtr self, uint renderTargetIndex, IntPtr surface);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetViewportDelegate(
        IntPtr self, ref Viewport viewport);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ClearDelegate(
        IntPtr self, uint count, IntPtr rects, uint flags,
        uint colour, float z, uint stencil);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int BeginSceneDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EndSceneDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DrawPrimitiveUpDelegate(
        IntPtr self, int primitiveType, uint primitiveCount,
        IntPtr vertexData, uint vertexStride);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StretchRectDelegate(
        IntPtr self, IntPtr sourceSurface, IntPtr sourceRect,
        IntPtr destSurface, IntPtr destRect, int filter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetRenderStateDelegate(
        IntPtr self, int state, uint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetFvfDelegate(IntPtr self, uint fvf);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateQueryDelegate(
        IntPtr self, int type, out IntPtr query);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryIssueDelegate(
        IntPtr self, uint issueFlags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryGetDataDelegate(
        IntPtr self, IntPtr data, uint size, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct PresentParameters
    {
        public int BackBufferWidth;
        public int BackBufferHeight;
        public int BackBufferFormat;
        public int BackBufferCount;
        public int MultiSampleType;
        public int MultiSampleQuality;
        public int SwapEffect;
        public IntPtr DeviceWindow;
        public int Windowed; // BOOL
        public int EnableAutoDepthStencil; // BOOL
        public int AutoDepthStencilFormat;
        public int Flags;
        public int FullScreenRefreshRateInHz;
        public int PresentationInterval;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayMode
    {
        public int Width;
        public int Height;
        public int RefreshRate;
        public int Format;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Viewport
    {
        public uint X;
        public uint Y;
        public uint Width;
        public uint Height;
        public float MinZ;
        public float MaxZ;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public const uint Stride = 20;
        public float X;
        public float Y;
        public float Z;
        public float Rhw;
        public uint Diffuse;
    }

    // d3d9.h constants (only the ones used above).
    private const uint D3D_SDK_VERSION = 32;
    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const uint D3DADAPTER_DEFAULT = 0;
    private const int D3DDEVTYPE_HAL = 1;
    private const int D3DFMT_UNKNOWN = 0;
    private const int D3DFMT_A8R8G8B8 = 21;
    private const int D3DFMT_X8R8G8B8 = 22;
    private const uint D3DUSAGE_RENDERTARGET = 0x00000001;
    private const int D3DRTYPE_TEXTURE = 3;
    private const int D3DPOOL_DEFAULT = 0;
    private const int D3DSWAPEFFECT_DISCARD = 1;
    private const int D3DPRESENT_INTERVAL_IMMEDIATE =
        unchecked((int)0x80000000);
    private const uint D3DCREATE_FPU_PRESERVE = 0x00000002;
    private const uint D3DCREATE_MULTITHREADED = 0x00000004;
    private const uint D3DCREATE_SOFTWARE_VERTEXPROCESSING =
        0x00000020;
    private const uint D3DCREATE_HARDWARE_VERTEXPROCESSING =
        0x00000040;
    private const int D3DBACKBUFFER_TYPE_MONO = 0;
    private const uint D3DCLEAR_TARGET = 0x00000001;
    private const int D3DTEXF_NONE = 0;
    private const int D3DPT_TRIANGLESTRIP = 5;
    private const int D3DPT_TRIANGLEFAN = 6;
    private const uint D3DFVF_XYZRHW_DIFFUSE = 0x004 | 0x040;
    private const int D3DRS_ZENABLE = 7;
    private const int D3DRS_ZWRITEENABLE = 14;
    private const int D3DRS_ALPHATESTENABLE = 15;
    private const int D3DRS_SRCBLEND = 19;
    private const int D3DRS_DESTBLEND = 20;
    private const int D3DRS_CULLMODE = 22;
    private const int D3DRS_ALPHABLENDENABLE = 27;
    private const int D3DRS_LIGHTING = 137;
    private const uint D3DBLEND_SRCALPHA = 5;
    private const uint D3DBLEND_INVSRCALPHA = 6;
    private const uint D3DCULL_NONE = 1;
    private const int D3DQUERYTYPE_EVENT = 4;
    private const uint D3DISSUE_END = 0x00000002;
    private const uint D3DGETDATA_FLUSH = 0x00000001;

    // ---- job / state types --------------------------------------

    private abstract class Job { }

    private sealed class ResizeJob : Job
    {
        public ResizeJob(int pixelWidth, int pixelHeight,
                         double scale)
        {
            PixelWidth = pixelWidth;
            PixelHeight = pixelHeight;
            Scale = scale;
        }
        public int PixelWidth;
        public int PixelHeight;
        public double Scale;
    }

    private sealed class ClearJob : Job
    {
        public ClearJob(int generation) =>
            Generation = generation;
        public int Generation { get; }
    }

    private sealed class SegmentJob : Job
    {
        public SegmentJob((double X, double Y)[] lefts,
                          (double X, double Y)[] rights,
                          byte r, byte g, byte b,
                          (double X, double Y, double R)? startCap,
                          double toleranceDip)
        {
            Lefts = lefts;
            Rights = rights;
            R = r;
            G = g;
            B = b;
            StartCap = startCap;
            ToleranceDip = toleranceDip;
        }
        public (double X, double Y)[] Lefts { get; }
        public (double X, double Y)[] Rights { get; }
        public byte R { get; }
        public byte G { get; }
        public byte B { get; }
        public (double X, double Y, double R)? StartCap { get; }
        public double ToleranceDip { get; }
    }

    private sealed class TipJob : Job
    {
        public TipJob((double X, double Y)[] lefts,
                      (double X, double Y)[] rights,
                      byte r, byte g, byte b,
                      (double X, double Y, double R)? startCap,
                      (double X, double Y, double R)? endCap,
                      double toleranceDip = InkGeometry
                          .EdgeSimplifyTolerancePt)
        {
            Lefts = lefts;
            Rights = rights;
            R = r;
            G = g;
            B = b;
            StartCap = startCap;
            EndCap = endCap;
            ToleranceDip = toleranceDip;
        }

        public static TipJob Dot(double cx, double cy,
                                 double radius,
                                 byte r, byte g, byte b) =>
            new(Array.Empty<(double X, double Y)>(),
                Array.Empty<(double X, double Y)>(), r, g, b,
                null, null)
            {
                IsDot = true,
                DotCx = cx,
                DotCy = cy,
                DotRadius = radius,
            };

        public void CopyFrom(TipJob other)
        {
            Lefts = other.Lefts;
            Rights = other.Rights;
            R = other.R;
            G = other.G;
            B = other.B;
            StartCap = other.StartCap;
            EndCap = other.EndCap;
            IsDot = other.IsDot;
            DotCx = other.DotCx;
            DotCy = other.DotCy;
            DotRadius = other.DotRadius;
            ToleranceDip = other.ToleranceDip;
        }

        public (double X, double Y)[] Lefts { get; private set; }
        public (double X, double Y)[] Rights { get; private set; }
        public byte R { get; private set; }
        public byte G { get; private set; }
        public byte B { get; private set; }
        public (double X, double Y, double R)? StartCap
            { get; private set; }
        public (double X, double Y, double R)? EndCap
            { get; private set; }
        public bool IsDot { get; private set; }
        public double DotCx { get; private set; }
        public double DotCy { get; private set; }
        public double DotRadius { get; private set; }
        public double ToleranceDip { get; private set; }
    }

    private sealed class ReleaseRetiredJob : Job
    {
        public ReleaseRetiredJob(int generation) =>
            Generation = generation;
        public int Generation { get; }
    }

    private sealed class RepublishJob : Job { }

    private sealed class ShutdownJob : Job { }

    private sealed class SurfaceSet
    {
        public IntPtr Texture;
        public IntPtr TextureSurface;
        public IntPtr MsaaTarget;
        public int PixelWidth;
        public int PixelHeight;
        public int Generation;
        public int MsaaLevel; // actually used (budget may drop)
    }

    private readonly struct RectI
    {
        public RectI(int x, int y, int width, int height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }
        public int X { get; }
        public int Y { get; }
        public int Width { get; }
        public int Height { get; }
        public bool IsEmpty => Width <= 0 || Height <= 0;

        public RectI Union(RectI other)
        {
            int x = Math.Min(X, other.X);
            int y = Math.Min(Y, other.Y);
            int right = Math.Max(X + Width,
                                 other.X + other.Width);
            int bottom = Math.Max(Y + Height,
                                  other.Y + other.Height);
            return new RectI(x, y, right - x, bottom - y);
        }

        public RectI ClampTo(int pixelWidth, int pixelHeight)
        {
            int x = Math.Clamp(X, 0, Math.Max(0, pixelWidth));
            int y = Math.Clamp(Y, 0, Math.Max(0, pixelHeight));
            int right = Math.Clamp(X + Width, 0,
                                   Math.Max(0, pixelWidth));
            int bottom = Math.Clamp(Y + Height, 0,
                                    Math.Max(0, pixelHeight));
            return new RectI(x, y, Math.Max(0, right - x),
                             Math.Max(0, bottom - y));
        }
    }

    private sealed class D3DFailureException : Exception
    {
        public D3DFailureException(string reason) : base(reason) =>
            Reason = reason;
        public string Reason { get; }
    }
}
