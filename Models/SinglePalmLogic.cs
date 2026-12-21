using System.Globalization;

namespace AhsAnnotate.Models;

/// <summary>How readily one very large contact may become a palm
/// duster. Higher sensitivity = lower size threshold. The default
/// is <see cref="Medium"/>; persisting a user choice is deliberately
/// not wired yet (see SinglePalmClassifier.Sensitivity).</summary>
public enum PalmSensitivity { Low, Medium, High }

/// <summary>Intent of the single contact being classified.
/// Writer and Palm are terminal locks for that contact: once locked,
/// the contact never switches sides until it lifts.</summary>
public enum SinglePalmIntent
{
    /// <summary>No contact is being classified.</summary>
    None,
    /// <summary>Not enough evidence yet; the contact writes
    /// tentatively (a young tentative stroke is discarded if the
    /// contact later proves to be a rubbing palm).</summary>
    Undecided,
    /// <summary>Locked writer. Never becomes a palm, however flat
    /// the finger gets later in the same contact.</summary>
    Writer,
    /// <summary>Large-contact candidate: averaged size reached the
    /// enter threshold, but the rub proof is not complete yet.
    /// A resting candidate never erases.</summary>
    Candidate,
    /// <summary>Locked palm duster until lift.</summary>
    Palm,
}

/// <summary>Thresholds for one sensitivity level (sizes in DIP,
/// the larger side of the reported contact rectangle).</summary>
public readonly record struct SinglePalmThresholds(
    double EnterDip, double ExitDip, int MinSamples,
    double RubTravelDip, double MinDisplacementDip);

/// <summary>
/// Single large-contact palm detection, pure and WPF-free.
///
/// Some boards merge a whole palm/heel into ONE contact instead of
/// reporting 3+ fingers, so the multi-contact duster never fires.
/// This classifier is the conservative counterpart:
///
///  * Size alone never erases. The contact must average at/above
///    the enter threshold over the last 2-3 reported sizes
///    (multi-frame average: one spike cannot qualify), stay above
///    it for MinSamples observations, AND actually rub
///    (cumulative travel + real displacement). A resting palm or a
///    flat finger that merely sits there never erases.
///  * Hysteresis: a candidate is entered at EnterDip and only
///    dropped below the lower ExitDip, so size jitter around one
///    threshold cannot flap the state.
///  * Intent lock, writing first: a contact that was already an
///    established writer (adopted promoted stroke, or finger-like
///    size while travelling/resting, or a long ambiguous contact)
///    locks to Writer and can NEVER switch to palm mid-contact,
///    even if the finger flattens and the reported size balloons.
///    Likewise a qualified palm stays palm until lift even if the
///    reported size shrinks.
///  * Unknown size (0, board does not report it) never qualifies:
///    behaviour is exactly the old one-finger-writes rule.
///  * Only a sole contact with an ink tool qualifies. A second
///    contact hands over to the 2-finger rub / 3+ hand rules, and
///    a stylus actively writing suppresses qualification (resting
///    hand beside a real pen is safe).
///
/// Thresholds are deliberately conservative (fingertip ~30-45 DIP,
/// flat finger roughly 50-65 DIP on boards that report size):
/// Medium needs an 80 DIP average, well past a flat finger.
/// </summary>
public sealed class SinglePalmClassifier
{
    /// <summary>Writer lock: finger-like contact travelled this far
    /// (mirrors TouchContactTracker.EstablishedTravelDip).</summary>
    public const double WriterTravelDip = 24.0;

    /// <summary>Writer lock: finger-like contact down this long
    /// (mirrors TouchContactTracker.EstablishedAfterMs).</summary>
    public const double WriterAfterMs = 250.0;

    /// <summary>Ambiguous-size contact (between exit and enter)
    /// travelling/down this much locks to Writer: writing wins
    /// every tie, a late switch would eat a real stroke.</summary>
    public const double AmbiguousWriterTravelDip = 70.0;
    public const double AmbiguousWriterAfterMs = 700.0;

    /// <summary>Frames in the size average window.</summary>
    public const int AverageWindow = 3;

    public static SinglePalmThresholds ThresholdsFor(
        PalmSensitivity sensitivity) => sensitivity switch
    {
        // Low: only an unmistakable palm heel, longer rub proof.
        PalmSensitivity.Low => new(96, 78, 3, 26, 16),
        // High: smaller palms / boards that under-report size.
        PalmSensitivity.High => new(66, 52, 2, 14, 10),
        // Medium (default): 80 DIP average, 3 frames, 18 DIP rub
        // (same travel as the proven 2-finger rub gate).
        _ => new(80, 62, 3, 18, 12),
    };

    /// <summary>Parse a persisted sensitivity name; unknown values
    /// fall back to Medium so a corrupt setting can never make the
    /// duster trigger-happy.</summary>
    public static PalmSensitivity ParseSensitivity(string? name) =>
        Enum.TryParse<PalmSensitivity>(name, ignoreCase: true,
                                       out var parsed)
            ? parsed : PalmSensitivity.Medium;

    private PalmSensitivity _sensitivity = PalmSensitivity.Medium;

    /// <summary>Sensitivity for the NEXT contact. Changing it
    /// mid-contact never re-judges the live contact (its thresholds
    /// were captured at Begin), so a settings change cannot flip a
    /// stroke into an erase. Not persisted yet: the caller owns
    /// storage once a settings UI exists.</summary>
    public PalmSensitivity Sensitivity
    {
        get => _sensitivity;
        set => _sensitivity = value;
    }

    public SinglePalmIntent Intent { get; private set; }
        = SinglePalmIntent.None;

    /// <summary>Contact being classified, null when idle.</summary>
    public int? ContactId { get; private set; }

    /// <summary>Thresholds captured for the live contact.</summary>
    public SinglePalmThresholds Thresholds { get; private set; }
        = ThresholdsFor(PalmSensitivity.Medium);

    /// <summary>Sensitivity captured for the live contact.</summary>
    public PalmSensitivity ActiveSensitivity { get; private set; }
        = PalmSensitivity.Medium;

    /// <summary>Observations fed for this contact (down + moves).</summary>
    public int Frames { get; private set; }

    /// <summary>Observations with a reported (positive) size.</summary>
    public int SizeSamples { get; private set; }

    public double LastSizeDip { get; private set; }

    /// <summary>Mean of the last up-to-3 reported sizes (0 when the
    /// board reports no size).</summary>
    public double AverageSizeDip { get; private set; }

    public double MaxSizeDip { get; private set; }

    /// <summary>True once the contact reached Candidate at any
    /// point: the diagnostic-log trigger on lift.</summary>
    public bool EverCandidate { get; private set; }

    public double CumulativeTravelDip { get; private set; }
    public double MaxDisplacementDip { get; private set; }

    private readonly Queue<double> _sizes = new();
    private double _startX, _startY, _lastX, _lastY, _downMs;
    private int _aboveEnterStreak;

    /// <summary>Start classifying a fresh sole contact.
    /// <paramref name="writerAlreadyEstablished"/> is for adoption
    /// (the stroke began via a promoted stylus/mouse event): that
    /// writer locks immediately and can never become a palm.</summary>
    public SinglePalmIntent Begin(
        int id, double sizeDip, double x, double y, double nowMs,
        bool writerAlreadyEstablished = false, bool inkTool = true)
    {
        ContactId = id;
        ActiveSensitivity = _sensitivity;
        Thresholds = ThresholdsFor(_sensitivity);
        Intent = SinglePalmIntent.Undecided;
        Frames = 0;
        SizeSamples = 0;
        LastSizeDip = 0;
        AverageSizeDip = 0;
        MaxSizeDip = 0;
        EverCandidate = false;
        CumulativeTravelDip = 0;
        MaxDisplacementDip = 0;
        _sizes.Clear();
        _aboveEnterStreak = 0;
        _startX = _lastX = x;
        _startY = _lastY = y;
        _downMs = nowMs;
        return Sample(sizeDip, x, y, nowMs, contactCount: 1,
                      stylusWriting: false, inkTool,
                      writerAlreadyEstablished, isBegin: true);
    }

    /// <summary>Feed a move (or a repeated down) for the live
    /// contact. Observations for another id are ignored: a second
    /// contact is judged by the multi-contact rules, not here.</summary>
    public SinglePalmIntent Observe(
        int id, double sizeDip, double x, double y, double nowMs,
        int contactCount = 1, bool stylusWriting = false,
        bool inkTool = true, bool writerAlreadyEstablished = false)
    {
        if (ContactId != id) return Intent;
        return Sample(sizeDip, x, y, nowMs, contactCount,
                      stylusWriting, inkTool,
                      writerAlreadyEstablished, isBegin: false);
    }

    /// <summary>Contact lifted. Returns true when it had ever been
    /// a candidate/palm (caller logs the diagnostic summary).</summary>
    public bool End(int id)
    {
        if (ContactId != id) return false;
        bool interesting = EverCandidate
                           || Intent == SinglePalmIntent.Palm;
        Reset();
        return interesting;
    }

    public void Reset()
    {
        Intent = SinglePalmIntent.None;
        ContactId = null;
        Frames = 0;
        SizeSamples = 0;
        LastSizeDip = 0;
        AverageSizeDip = 0;
        MaxSizeDip = 0;
        EverCandidate = false;
        CumulativeTravelDip = 0;
        MaxDisplacementDip = 0;
        _sizes.Clear();
        _aboveEnterStreak = 0;
    }

    private SinglePalmIntent Sample(
        double sizeDip, double x, double y, double nowMs,
        int contactCount, bool stylusWriting, bool inkTool,
        bool writerAlreadyEstablished, bool isBegin)
    {
        Frames++;
        if (!isBegin)
        {
            double stepX = x - _lastX, stepY = y - _lastY;
            CumulativeTravelDip +=
                Math.Sqrt(stepX * stepX + stepY * stepY);
            double dispX = x - _startX, dispY = y - _startY;
            MaxDisplacementDip = Math.Max(MaxDisplacementDip,
                Math.Sqrt(dispX * dispX + dispY * dispY));
        }
        _lastX = x;
        _lastY = y;

        if (sizeDip > 0 && double.IsFinite(sizeDip))
        {
            SizeSamples++;
            LastSizeDip = sizeDip;
            MaxSizeDip = Math.Max(MaxSizeDip, sizeDip);
            _sizes.Enqueue(sizeDip);
            while (_sizes.Count > AverageWindow) _sizes.Dequeue();
            AverageSizeDip = _sizes.Average();
        }

        // Terminal locks: never switch sides mid-contact.
        if (Intent is SinglePalmIntent.Writer
                      or SinglePalmIntent.Palm)
            return Intent;

        // An established writer (adopted stroke) wins outright,
        // whatever size the board now reports for the finger.
        if (writerAlreadyEstablished)
            return Intent = SinglePalmIntent.Writer;

        // Not our gesture: multi-contact rules / resting hand
        // beside a writing stylus / non-ink tool. Stay undecided
        // (a later sole-contact rub may still qualify), but never
        // qualify from these observations.
        if (contactCount != 1 || stylusWriting || !inkTool)
        {
            _aboveEnterStreak = 0;
            return Intent;
        }

        double ageMs = Math.Max(0, nowMs - _downMs);
        var t = Thresholds;

        // Writer lock, finger-like size (unknown size counts as
        // finger-like: writing priority on size-less boards, and a
        // size that only appears late can never eat the stroke).
        bool fingerLike = AverageSizeDip < t.ExitDip;
        if (fingerLike
            && (MaxDisplacementDip >= WriterTravelDip
                || (ageMs >= WriterAfterMs && Frames >= 3)))
            return Intent = SinglePalmIntent.Writer;

        // Ambiguous size for a long/travelling contact: writer.
        if (AverageSizeDip < t.EnterDip
            && (CumulativeTravelDip >= AmbiguousWriterTravelDip
                || ageMs >= AmbiguousWriterAfterMs))
            return Intent = SinglePalmIntent.Writer;

        // Candidate enter/exit with hysteresis.
        if (AverageSizeDip >= t.EnterDip)
        {
            Intent = SinglePalmIntent.Candidate;
            EverCandidate = true;
            _aboveEnterStreak++;
        }
        else
        {
            _aboveEnterStreak = 0;
            if (Intent == SinglePalmIntent.Candidate
                && AverageSizeDip < t.ExitDip)
                Intent = SinglePalmIntent.Undecided;
            // Between exit and enter a candidate stays a candidate
            // (hysteresis) but makes no qualification progress.
        }

        // Palm proof: sustained large average over enough frames
        // AND an actual rub. Resting/flat contacts fail the rub;
        // spikes fail the average/streak.
        if (Intent == SinglePalmIntent.Candidate
            && SizeSamples >= t.MinSamples
            && _aboveEnterStreak >= t.MinSamples
            && CumulativeTravelDip >= t.RubTravelDip
            && MaxDisplacementDip >= t.MinDisplacementDip)
            Intent = SinglePalmIntent.Palm;

        return Intent;
    }

    /// <summary>One-line diagnostic for the input log: exactly the
    /// numbers needed to calibrate thresholds from a board session
    /// (reported size, averaged size, thresholds, intent).</summary>
    public string Diagnostic() => string.Create(
        CultureInfo.InvariantCulture,
        $"id={ContactId} intent={Intent} sensitivity={ActiveSensitivity} " +
        $"size={LastSizeDip:0} avgSize={AverageSizeDip:0.0} " +
        $"maxSize={MaxSizeDip:0} enter={Thresholds.EnterDip:0} " +
        $"exit={Thresholds.ExitDip:0} frames={Frames} " +
        $"sizeSamples={SizeSamples} travel={CumulativeTravelDip:0} " +
        $"displacement={MaxDisplacementDip:0}");
}
