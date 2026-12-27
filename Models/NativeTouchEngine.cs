namespace AhsAnnotate.Models;

/// <summary>
/// Native touch/pen engine, own code only (no Note code/DLLs):
/// the pure, headless-testable half of the raw WM_POINTER path.
/// Services/RawPointerInput.cs owns the Win32 P/Invoke and WPF
/// transform probing; everything that can be decided from numbers
/// alone lives here so LogicTests can prove it on any OS:
///
///  - sample normalisation: pen pressure (0..1024) and tilt,
///    touch pressure and orientation, contact size on BOTH axes,
///    each gated on its validity mask (an unmasked field is
///    driver garbage, never ink data);
///  - coalesced-batch dedupe: exact-repeat history samples are
///    dropped before they reach the canvas, the final/current
///    sample is ALWAYS delivered so lift timing and the canvas
///    packet clock keep their existing semantics;
///  - per-pointer velocity (EMA over the real PerformanceCount
///    interval) and a capped prediction point for diagnostics /
///    a future canvas batch API — predicted points are never fed
///    as ink, they would draw where the hand has not been;
///  - frameId / timestamp regression counters, so a board that
///    reorders or reuses frames is visible in diagnostics
///    instead of silently thinning ink.
///
/// No allocation on the sample path: trackers are reused per
/// pointer id and removed on lift. Weak-board rule: a sample
/// costs a few arithmetic ops, never a string or a lock.
/// </summary>
public enum NativePointerKind { Touch, Pen }

/// <summary>One normalised raw sample in canvas DIP coordinates.
/// Pressure/orientation/tilt are NaN when the device did not
/// report them (mask bit clear); contact axes are 0 then.</summary>
public readonly record struct NativePointerSample(
    uint PointerId,
    NativePointerKind Kind,
    double X,
    double Y,
    uint FrameId,
    ulong PerformanceCount,
    uint MessageTimeMs,
    double ContactWidthDip,
    double ContactHeightDip,
    double Pressure01,
    double OrientationDeg,
    double TiltXDeg,
    double TiltYDeg,
    bool EraserEnd)
{
    /// <summary>The single size the existing canvas API takes:
    /// the larger contact axis, exactly as before.</summary>
    public double ContactSizeDip =>
        Math.Max(Finite(ContactWidthDip), Finite(ContactHeightDip));

    public bool HasPressure => double.IsFinite(Pressure01);
    public bool HasTilt =>
        double.IsFinite(TiltXDeg) || double.IsFinite(TiltYDeg);
    public bool HasOrientation => double.IsFinite(OrientationDeg);
    public bool HasContact => ContactSizeDip > 0;

    private static double Finite(double v) =>
        double.IsFinite(v) && v > 0 ? v : 0;
}

/// <summary>
/// Cached screen-pixel -> canvas-DIP affine transform:
///   canvasX = A*px + B*py + E
///   canvasY = C*px + D*py + F
/// Built once from three probes and reused for every coalesced
/// history sample, replacing a PointFromScreen + TranslatePoint
/// pair (two visual-tree walks) per sample. The caller owns
/// invalidation (window move/resize, DPI, canvas layout); this
/// struct only decides whether a probed transform is sane.
/// </summary>
public readonly record struct NativeCanvasTransform(
    double A, double B, double C, double D, double E, double F)
{
    public (double X, double Y) Apply(double screenPxX, double screenPxY) =>
        (A * screenPxX + B * screenPxY + E,
         C * screenPxX + D * screenPxY + F);

    /// <summary>DIP per screen pixel along each screen axis, for
    /// converting a contact rectangle axis by axis.</summary>
    public double DipPerPxX => Math.Sqrt(A * A + C * C);
    public double DipPerPxY => Math.Sqrt(B * B + D * D);

    /// <summary>Sane for a real display: finite, not mirrored
    /// into nonsense, scale between a 8K panel at 400% and a
    /// tiny window at 50% — outside that a probe went wrong and
    /// the caller must fall back to the slow per-point path.</summary>
    public bool IsUsable =>
        double.IsFinite(A) && double.IsFinite(B)
        && double.IsFinite(C) && double.IsFinite(D)
        && double.IsFinite(E) && double.IsFinite(F)
        && DipPerPxX is >= 0.05 and <= 8
        && DipPerPxY is >= 0.05 and <= 8
        && Math.Abs(A * D - B * C) > 1e-6;

    /// <summary>Affine from three probe mappings: screen (0,0),
    /// (span,0) and (0,span) mapped to canvas DIP.</summary>
    public static NativeCanvasTransform FromProbes(
        double spanPx,
        (double X, double Y) origin,
        (double X, double Y) xProbe,
        (double X, double Y) yProbe)
    {
        if (!(spanPx > 0) || !double.IsFinite(spanPx))
            return default;
        return new NativeCanvasTransform(
            (xProbe.X - origin.X) / spanPx,
            (yProbe.X - origin.X) / spanPx,
            (xProbe.Y - origin.Y) / spanPx,
            (yProbe.Y - origin.Y) / spanPx,
            origin.X, origin.Y);
    }
}

/// <summary>Win32 pointer field normalisation (pure).</summary>
public static class NativeTouchNormalize
{
    // POINTER_PEN_INFO.penMask bits.
    public const uint PenMaskPressure = 0x00000001;
    public const uint PenMaskRotation = 0x00000002;
    public const uint PenMaskTiltX = 0x00000004;
    public const uint PenMaskTiltY = 0x00000008;
    // POINTER_PEN_INFO.penFlags bits.
    public const uint PenFlagBarrel = 0x00000001;
    public const uint PenFlagInverted = 0x00000002;
    public const uint PenFlagEraser = 0x00000004;
    // POINTER_TOUCH_INFO.touchMask bits.
    public const uint TouchMaskContactArea = 0x00000001;
    public const uint TouchMaskOrientation = 0x00000002;
    public const uint TouchMaskPressure = 0x00000004;

    /// <summary>Pen pressure is reported 0..1024. NaN when the
    /// mask says the field is not valid.</summary>
    public static double PenPressure01(uint raw, uint penMask) =>
        (penMask & PenMaskPressure) == 0
            ? double.NaN
            : Math.Clamp(raw / 1024.0, 0, 1);

    /// <summary>Touch pressure is reported 0..1024. NaN when the
    /// mask says the field is not valid (most boards).</summary>
    public static double TouchPressure01(uint raw, uint touchMask) =>
        (touchMask & TouchMaskPressure) == 0
            ? double.NaN
            : Math.Clamp(raw / 1024.0, 0, 1);

    /// <summary>Touch orientation 0..359 degrees clockwise from
    /// the positive x-axis. NaN when unmasked; a reported 360
    /// wraps to 0, anything beyond is clamped into range.</summary>
    public static double OrientationDeg(uint raw, uint touchMask)
    {
        if ((touchMask & TouchMaskOrientation) == 0)
            return double.NaN;
        return raw % 360;
    }

    /// <summary>Pen tilt in degrees, -90..90 per axis. NaN when
    /// that axis is unmasked.</summary>
    public static double TiltDeg(int raw, uint penMask, bool xAxis)
    {
        uint bit = xAxis ? PenMaskTiltX : PenMaskTiltY;
        return (penMask & bit) == 0
            ? double.NaN
            : Math.Clamp(raw, -90, 90);
    }

    public static bool IsEraserEnd(uint penFlags) =>
        (penFlags & (PenFlagInverted | PenFlagEraser)) != 0;

    /// <summary>One contact-rectangle axis in DIP. A zero or
    /// inverted rectangle (board reports no size, e.g. the 4K
    /// panel) stays 0 so palm logic sees "unknown", never a
    /// fabricated size.</summary>
    public static double ContactAxisDip(int pxExtent, double dipPerPx)
    {
        if (pxExtent <= 0 || !double.IsFinite(dipPerPx)
            || dipPerPx <= 0)
            return 0;
        return pxExtent * dipPerPx;
    }

    /// <summary>PerformanceCount interval in milliseconds.
    /// NaN when either stamp or the frequency is unusable or
    /// the counter went backwards.</summary>
    public static double IntervalMs(ulong fromCount, ulong toCount,
                                    long performanceFrequency)
    {
        if (performanceFrequency <= 0 || fromCount == 0
            || toCount <= fromCount)
            return double.NaN;
        return (toCount - fromCount) * 1000.0
               / performanceFrequency;
    }
}

/// <summary>Per-contact session totals, handed back on lift for
/// one diagnostics line (never formatted per sample).</summary>
public readonly record struct NativeTouchSession(
    uint PointerId,
    NativePointerKind Kind,
    long Samples,
    long DuplicatesDropped,
    long PressureSamples,
    double MeanPressure01,
    double MaxContactWidthDip,
    double MaxContactHeightDip,
    double SpeedDipPerMs,
    bool EraserEnd);

public sealed class NativeTouchEngine
{
    /// <summary>Manhattan DIP under which a non-final history
    /// sample is an exact repeat of the last accepted one.
    /// Deliberately tiny: boards report integer pixels, so a
    /// real move is at least ~0.25 DIP even at 400% scaling;
    /// this only swallows true repeats, never slow writing.</summary>
    public const double DuplicateEpsilonDip = 0.05;

    private const double VelocityTauMs = 30.0;
    private const double MaxSpeedDipPerMs = 20.0;
    private const double MaxVelocityIntervalMs = 250.0;

    private sealed class Tracker
    {
        public NativePointerSample Last;
        public bool HasLast;
        public double VelX, VelY; // DIP per ms, EMA
        public long Samples, Duplicates, PressureSamples;
        public double PressureSum;
        public double MaxContactW, MaxContactH;
        public bool EraserEnd;
    }

    private readonly Dictionary<uint, Tracker> _trackers = new();
    private readonly long _performanceFrequency;

    public NativeTouchEngine(long performanceFrequency) =>
        _performanceFrequency = performanceFrequency;

    // Session-lifetime artefact counters (diagnostics summary).
    public long SamplesSeen { get; private set; }
    public long SamplesAccepted { get; private set; }
    public long DuplicatesDropped { get; private set; }
    public long Batches { get; private set; }
    public int MaxBatch { get; private set; }
    public long PenPressureSamples { get; private set; }
    public long TiltSamples { get; private set; }
    public long TouchPressureSamples { get; private set; }
    public long OrientationSamples { get; private set; }
    public long ContactAreaSamples { get; private set; }
    public long FrameRegressions { get; private set; }
    public long TimestampRegressions { get; private set; }

    public void NoteBatch(int sampleCount)
    {
        if (sampleCount <= 0) return;
        Batches++;
        if (sampleCount > MaxBatch) MaxBatch = sampleCount;
    }

    /// <summary>
    /// Decide one sample, oldest first within a batch.
    /// <paramref name="isFinalInBatch"/> is the current point:
    /// always accepted (existing canvas timing/lift semantics),
    /// even when it repeats the previous position. Earlier
    /// coalesced samples that exactly repeat the last accepted
    /// position for this pointer are dropped and counted.
    /// Returns true when the caller should deliver the sample.
    /// </summary>
    public bool Accept(in NativePointerSample sample,
                       bool isFinalInBatch)
    {
        SamplesSeen++;
        if (!_trackers.TryGetValue(sample.PointerId,
                                   out var tracker))
        {
            tracker = new Tracker();
            _trackers[sample.PointerId] = tracker;
        }

        if (tracker.HasLast)
        {
            // Frame/timestamp sanity: counted, never dropped on
            // this alone — some drivers reuse frame 0 or stamp
            // every coalesced sample with the frame time.
            uint lastFrame = tracker.Last.FrameId;
            if (sample.FrameId != 0 && lastFrame != 0
                && sample.FrameId < lastFrame
                && lastFrame - sample.FrameId < 0x80000000u)
                FrameRegressions++;
            if (sample.PerformanceCount != 0
                && tracker.Last.PerformanceCount != 0
                && sample.PerformanceCount
                   < tracker.Last.PerformanceCount)
                TimestampRegressions++;

            if (!isFinalInBatch
                && Math.Abs(sample.X - tracker.Last.X)
                   + Math.Abs(sample.Y - tracker.Last.Y)
                   <= DuplicateEpsilonDip)
            {
                tracker.Duplicates++;
                DuplicatesDropped++;
                return false;
            }
        }

        UpdateVelocity(tracker, in sample);
        tracker.Last = sample;
        tracker.HasLast = true;
        tracker.Samples++;
        tracker.EraserEnd |= sample.EraserEnd;
        if (sample.HasPressure)
        {
            tracker.PressureSamples++;
            tracker.PressureSum += sample.Pressure01;
            if (sample.Kind == NativePointerKind.Pen)
                PenPressureSamples++;
            else
                TouchPressureSamples++;
        }
        if (sample.HasTilt) TiltSamples++;
        if (sample.HasOrientation) OrientationSamples++;
        if (sample.HasContact)
        {
            ContactAreaSamples++;
            tracker.MaxContactW = Math.Max(
                tracker.MaxContactW, sample.ContactWidthDip);
            tracker.MaxContactH = Math.Max(
                tracker.MaxContactH, sample.ContactHeightDip);
        }
        SamplesAccepted++;
        return true;
    }

    private void UpdateVelocity(Tracker tracker,
                                in NativePointerSample sample)
    {
        if (!tracker.HasLast) return;
        double dtMs = NativeTouchNormalize.IntervalMs(
            tracker.Last.PerformanceCount,
            sample.PerformanceCount, _performanceFrequency);
        if (!double.IsFinite(dtMs) || dtMs <= 0)
            return; // same-frame stamp: keep the last velocity
        if (dtMs > MaxVelocityIntervalMs)
        {
            // Pause between strokes/segments: stale velocity
            // must not predict across the gap.
            tracker.VelX = 0;
            tracker.VelY = 0;
            return;
        }
        double vx = (sample.X - tracker.Last.X) / dtMs;
        double vy = (sample.Y - tracker.Last.Y) / dtMs;
        double speed = Math.Sqrt(vx * vx + vy * vy);
        if (speed > MaxSpeedDipPerMs)
        {
            double scale = MaxSpeedDipPerMs / speed;
            vx *= scale;
            vy *= scale;
        }
        double alpha = Math.Clamp(
            dtMs / (dtMs + VelocityTauMs), 0.05, 0.8);
        tracker.VelX += (vx - tracker.VelX) * alpha;
        tracker.VelY += (vy - tracker.VelY) * alpha;
    }

    public bool TryLatest(uint pointerId,
                          out NativePointerSample sample)
    {
        if (_trackers.TryGetValue(pointerId, out var tracker)
            && tracker.HasLast)
        {
            sample = tracker.Last;
            return true;
        }
        sample = default;
        return false;
    }

    /// <summary>EMA speed in DIP/ms, 0 for an unknown pointer.</summary>
    public double SpeedDipPerMs(uint pointerId) =>
        _trackers.TryGetValue(pointerId, out var tracker)
            ? Math.Sqrt(tracker.VelX * tracker.VelX
                        + tracker.VelY * tracker.VelY)
            : 0;

    /// <summary>
    /// Where the contact will be <paramref name="horizonMs"/>
    /// from its last sample at the current EMA velocity, lead
    /// capped at <paramref name="maxLeadDip"/>. Null when there
    /// is no trustworthy motion. Diagnostics/future-API only:
    /// callers must not feed this as ink.
    /// </summary>
    public (double X, double Y)? PredictedPoint(
        uint pointerId, double horizonMs = 16,
        double maxLeadDip = 16)
    {
        if (!_trackers.TryGetValue(pointerId, out var tracker)
            || !tracker.HasLast || tracker.Samples < 2)
            return null;
        double horizon = Math.Clamp(horizonMs, 0, 32);
        double leadX = tracker.VelX * horizon;
        double leadY = tracker.VelY * horizon;
        double lead = Math.Sqrt(leadX * leadX + leadY * leadY);
        if (lead < 0.5) return null; // effectively still
        double cap = Math.Max(0, maxLeadDip);
        if (lead > cap)
        {
            if (cap == 0) return null;
            leadX *= cap / lead;
            leadY *= cap / lead;
        }
        return (tracker.Last.X + leadX, tracker.Last.Y + leadY);
    }

    /// <summary>End one contact: returns its session totals for
    /// a single diagnostics line, or null if it never sampled.
    /// Safe to call for an unknown id (lift races).</summary>
    public NativeTouchSession? Reset(uint pointerId)
    {
        if (!_trackers.Remove(pointerId, out var tracker)
            || !tracker.HasLast)
            return null;
        return new NativeTouchSession(
            pointerId, tracker.Last.Kind, tracker.Samples,
            tracker.Duplicates, tracker.PressureSamples,
            tracker.PressureSamples > 0
                ? tracker.PressureSum / tracker.PressureSamples
                : double.NaN,
            tracker.MaxContactW, tracker.MaxContactH,
            Math.Sqrt(tracker.VelX * tracker.VelX
                      + tracker.VelY * tracker.VelY),
            tracker.EraserEnd);
    }
}
