namespace AhsAnnotate.Models;

/// <summary>Settings choice for the raw HID board type.
/// Default Auto: the app decides per board from device
/// identity/caps/observed width range; the user never has
/// to supply both boards' info. Ir/Capacitive force the
/// threshold family when Auto guesses wrong on a board.</summary>
public enum BoardTypeMode
{
    Auto,
    Ir,
    Capacitive,
}

/// <summary>Board kind the raw palm decision settled on.
/// Unknown = uncertain: raw width never drives the eraser
/// and the existing contact-cluster fallback stays in
/// charge, exactly as when no width is reported at all.</summary>
public enum BoardKind
{
    Unknown,
    Ir,
    Capacitive,
}

/// <summary>Why a <see cref="BoardKind"/> was chosen, for
/// diagnostics: a wrong board session must be explainable
/// from the log alone.</summary>
public enum BoardKindSource
{
    /// <summary>Explicit Settings mode (Ir/Capacitive).</summary>
    Mode,
    /// <summary>Strong technology hint in the device name.</summary>
    Name,
    /// <summary>Width/height logical-max range in HID caps.</summary>
    Caps,
    /// <summary>Observed width/height proved IR scale.</summary>
    Observed,
    /// <summary>No evidence: Unknown, cluster fallback.</summary>
    UncertainFallback,
}

/// <summary>
/// Raw HID palm decision logic (2026-12-27, AhsAn): the raw
/// HID width/height decision drives the palm eraser. The
/// board type is auto-decided per board so the same build
/// works on the IR board and the capacitive board without
/// the user supplying either board's info; Settings
/// Auto/IR/Capacitive (default Auto) is the override when
/// Auto is wrong. Thresholds are PalmFormulaModule's, only
/// ever in their own unit family: IR width or height
/// &gt; 240 board-calibrated, capacitive &gt; 158, eraser
/// cursor 90x135, lift ends palm mode. Uncertain board or
/// no width reported = cluster fallback, never a guess.
/// Pure/WPF-free for LogicTests; lives in AnyInk.Touch.dll,
/// read by the RawHidTouchInput reader in WindowsInput.
/// </summary>
public static class RawHidPalmLogic
{
    /// <summary>Eraser cursor shown while raw palm mode is
    /// active (PalmFormulaModule figures, one source).</summary>
    public const double EraserCursorWidth =
        PalmFormulaModule.EraserCursorWidth;   // 90
    public const double EraserCursorHeight =
        PalmFormulaModule.EraserCursorHeight;  // 135

    /// <summary>Caps heuristic boundary: a width/height
    /// logical max above this is treated as IR-scale units,
    /// 159..600 as capacitive-scale units. UNPROVEN on real
    /// boards: it assumes the logical range a board declares
    /// for width/height sits in the same scale family as the
    /// 150/158 palm thresholds. A capacitive board declaring
    /// a large logical max (e.g. 0..4095) would be read as
    /// IR and its palm would need width &gt; 240 instead of
    /// &gt; 158; the Settings IR/Capacitive override is the
    /// escape, and the decision+source+width are logged so
    /// one board session proves or refutes the heuristic.</summary>
    public const int CapsIrLogicalMaxThreshold = 600;

    /// <summary>No raw report for longer than this while
    /// palm is active = lifted (boards do not always send a
    /// final contacts=0 report). Post16Fix6: 300 ms was a
    /// dropout source — a rubbing hand that pauses or whose
    /// reports gap (1301x409 trigger session: eraser working,
    /// suddenly stopped, working again moments later) ended
    /// palm mode and the next report restarted it with a new
    /// rub proof. 800 ms holds through report gaps; a real
    /// missed lift only arms the eraser that much longer.</summary>
    public const long LiftTimeoutMs = 800;

    /// <summary>Consecutive below-threshold reports needed
    /// to end palm mode: one flickering report while the
    /// palm is still down must not toggle the eraser off.</summary>
    public const int BelowThresholdReportsToEnd = 2;

    /// <summary>Post16Fix6 continuous palm: below-threshold
    /// reports (hand splitting into fingers / size dipping
    /// while rubbing) must also persist this long before
    /// palm ends. Two fast reports a few ms apart used to
    /// kill the eraser mid-rub; it then restarted moments
    /// later when size recovered. A palm-size report inside
    /// the window cancels the pending end, session and rub
    /// proof untouched.</summary>
    public const long BelowThresholdHoldMs = 450;

    /// <summary>Contacts=0 / size=0 lift reports get a
    /// shorter hold: one flicker zero while the hand is
    /// still down must not end the rub, but a real lift
    /// (sustained zeros, or one zero then silence past the
    /// hold, checked in Tick) returns the pen promptly.</summary>
    public const long LiftReportHoldMs = 180;

    /// <summary>
    /// Decide the board kind. Order, strongest first:
    /// 1. Explicit mode wins over everything.
    /// 2. Strong technology hint in the device name
    ///    ("infrared", "IR touch/board/screen/digitizer",
    ///    "capacitive", "pcap"). Brand names alone (CVTE,
    ///    Seewo, HiteVision, ...) are NOT hints: those makers
    ///    ship both IR and capacitive boards. Note the raw
    ///    input device name is usually a HID interface path
    ///    (VID/PID, no friendly name), so this rarely fires;
    ///    vendor IDs are not mapped without board evidence.
    /// 3. Caps logical max (larger of width/height, absent
    ///    or &lt;= 0 counts as no evidence): &gt; 600 = Ir,
    ///    159..600 = Capacitive. &lt;= 158 proves nothing:
    ///    a palm could never cross either threshold inside
    ///    that range, so the scale family is undecidable
    ///    from caps alone.
    /// 4. Otherwise Unknown: uncertain, cluster fallback.
    ///    Observed width is deliberately NOT a decider
    ///    (audit fix): ObservedMax is monotonic, so the first
    ///    big touch would flip the kind mid-session and every
    ///    later report would be judged by a threshold family
    ///    the session did not start with. It is logged as a
    ///    hint only (<see cref="ObservedKindHint"/>).
    /// </summary>
    public static (BoardKind Kind, BoardKindSource Source)
        DecideBoardKindDetailed(
            BoardTypeMode mode, string? deviceName,
            int widthLogicalMax, int heightLogicalMax,
            double observedMaxWidth)
    {
        if (mode == BoardTypeMode.Ir)
            return (BoardKind.Ir, BoardKindSource.Mode);
        if (mode == BoardTypeMode.Capacitive)
            return (BoardKind.Capacitive, BoardKindSource.Mode);

        var byName = KindFromDeviceName(deviceName);
        if (byName != BoardKind.Unknown)
            return (byName, BoardKindSource.Name);

        int logicalMax = Math.Max(widthLogicalMax,
                                  heightLogicalMax);
        if (logicalMax > CapsIrLogicalMaxThreshold)
            return (BoardKind.Ir, BoardKindSource.Caps);
        if (logicalMax > PalmFormulaModule.CapacitiveThreshold)
            return (BoardKind.Capacitive, BoardKindSource.Caps);

        _ = observedMaxWidth; // hint only, never a decider
        return (BoardKind.Unknown,
                BoardKindSource.UncertainFallback);
    }

    /// <summary>Log-only hint from observed width: a value
    /// above the IR threshold suggests IR scale. Never fed
    /// back into the decision (monotonic-flip guard).</summary>
    public static BoardKind ObservedKindHint(
        double observedMaxWidth) =>
        observedMaxWidth > PalmFormulaModule.IrThreshold
            ? BoardKind.Ir : BoardKind.Unknown;

    /// <summary>Trial settings simplify: ONE Palm erase
    /// switch for the teacher. Raw width drives erasing
    /// whenever the board kind is established — explicit
    /// IR/Capacitive choice, or Auto auto-detect from device
    /// name/caps. Auto is no longer log-only. Unknown kind
    /// (no width data at all) keeps the cluster fallback.
    /// Multitouch is a separate feature and does not gate
    /// palm: a big touch erases alongside writers.</summary>
    public static bool MayDriveEraser(
        BoardTypeMode mode, BoardKind kind,
        bool multiTouchActive) =>
        kind != BoardKind.Unknown;

    /// <summary>Trial7: the multi-finger cluster trigger is
    /// only a no-size fallback. Once HID contact size is
    /// proven to drive the eraser on this board, palm erase
    /// is the single big contact only — five fingers never
    /// erase (teacher decision, trial6 board test).</summary>
    public static bool ClusterTriggerAllowed(
        bool hidSizeDrivesEraser) => !hidSizeDrivesEraser;

    /// <summary>Landing-scribble window: a stroke younger
    /// than this when raw palm converts is the hand's own
    /// landing ink, discarded; older ink is real writing
    /// and commits before the rub (same 500 ms retroactive
    /// window as BeginInkPalm).</summary>
    public const double YoungStrokeDiscardMs = 500.0;

    /// <summary>What happens to a live stroke when raw palm
    /// fires (trial7): a young landing stroke is discarded
    /// (it is the hand scribbling as it lands — committing
    /// it left stray ink the rub then had to chase); an
    /// established stroke commits, never cancelled.</summary>
    public enum RawPalmStrokeAction
    {
        None,
        CommitTouchStroke,
        CommitDragStroke,
        DiscardTouchStroke,
        DiscardDragStroke,
    }

    /// <summary>Trial11: a stroke that began at the palm's
    /// landing point is the hand's own scribble however
    /// long the HID decision took (left hand sliding
    /// left-to-right lands slower, decision arrived after
    /// the 500 ms window and the scribble committed as
    /// writing). Near-landing strokes discard up to this
    /// age; far/older ink is real writing and commits.</summary>
    public const double LandingStrokeDiscardMs = 2000.0;
    public const double LandingStrokeNearDip = 180.0;

    public static bool IsLandingStroke(
        double strokeAgeMs, double startDistanceDip) =>
        strokeAgeMs < YoungStrokeDiscardMs
        || (strokeAgeMs < LandingStrokeDiscardMs
            && startDistanceDip <= LandingStrokeNearDip);

    public static RawPalmStrokeAction StrokeActionOnRawPalm(
        bool touchWriting, bool dragDraw,
        double strokeAgeMs = double.MaxValue,
        double startDistanceDip = double.MaxValue)
    {
        bool young = IsLandingStroke(
            strokeAgeMs, startDistanceDip);
        return touchWriting
            ? young ? RawPalmStrokeAction.DiscardTouchStroke
                    : RawPalmStrokeAction.CommitTouchStroke
            : dragDraw
            ? young ? RawPalmStrokeAction.DiscardDragStroke
                    : RawPalmStrokeAction.CommitDragStroke
            : RawPalmStrokeAction.None;
    }

    /// <summary>Board kind only; see
    /// <see cref="DecideBoardKindDetailed"/> for the
    /// heuristics and their limits.</summary>
    public static BoardKind DecideBoardKind(
        BoardTypeMode mode, string? deviceName,
        int widthLogicalMax, int heightLogicalMax,
        double observedMaxWidth) =>
        DecideBoardKindDetailed(mode, deviceName,
            widthLogicalMax, heightLogicalMax,
            observedMaxWidth).Kind;

    /// <summary>Strong name hints only (see above). Tokens
    /// are alphanumeric runs, so "ir" must stand alone next
    /// to a touch/board word and cannot hide inside another
    /// word or a hex chunk of a device path.</summary>
    private static BoardKind KindFromDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BoardKind.Unknown;
        string lower = name.ToLowerInvariant();
        if (lower.Contains("infrared")
            || lower.Contains("irtouch")
            || lower.Contains("ir-touch")
            || lower.Contains("ir_touch"))
            return BoardKind.Ir;
        if (lower.Contains("capacitive")
            || lower.Contains("pcap")
            || lower.Contains("p-cap"))
            return BoardKind.Capacitive;
        var tokens = lower.Split(
            new[] { ' ', '\\', '/', '#', '&', '_', '-', '.',
                    '(', ')', '{', '}', ':', ';', ',' },
            StringSplitOptions.RemoveEmptyEntries);
        bool hasIr = tokens.Contains("ir");
        bool hasBoardWord = tokens.Any(t => t is "touch"
            or "board" or "screen" or "digitizer"
            or "touchscreen" or "whiteboard");
        if (hasIr && hasBoardWord) return BoardKind.Ir;
        return BoardKind.Unknown;
    }

    /// <summary>Palm = big touch in the board's own unit
    /// family (PalmFormulaModule thresholds). Unknown is
    /// never palm, whatever the value: uncertain boards keep
    /// the cluster fallback instead of a guessed eraser.</summary>
    public static bool IsPalm(BoardKind kind,
                              double width, double height) =>
        kind switch
        {
            BoardKind.Ir => PalmFormulaModule.IsBigTouch(
                PalmFormulaPath.IrRaw, width, height),
            BoardKind.Capacitive =>
                PalmFormulaModule.IsBigTouch(
                    PalmFormulaPath.CapacitiveRaw, width, height),
            _ => false,
        };

    /// <summary>Bounds check for one WM_INPUT HID payload
    /// (audit fix): the RAWHID header (dwSizeHid + dwCount)
    /// and every report must fit inside the buffer Windows
    /// actually handed us, with sane caps, before any pointer
    /// arithmetic trusts dwSizeHid/dwCount. Overflow-safe
    /// (64-bit math).</summary>
    public static bool IsReportBufferValid(
        long bufferBytes, long headerBytes,
        uint sizeHid, uint reportCount)
    {
        const long MaxReportBytes = 4096;
        const long MaxReports = 64;
        if (bufferBytes <= 0 || headerBytes < 0
            || sizeHid == 0 || reportCount == 0
            || sizeHid > MaxReportBytes
            || reportCount > MaxReports)
            return false;
        long needed = headerBytes + 8
                      + (long)sizeHid * reportCount;
        return needed <= bufferBytes;
    }

    /// <summary>Pair width/height per contact (link
    /// collection) and return the largest contact's own
    /// width+height (audit fix): width from one finger and
    /// height from another must never combine into a phantom
    /// big touch. Entries with both dimensions 0 are ignored;
    /// a contact reporting only one dimension keeps the other
    /// at 0.</summary>
    public static (double Width, double Height) LargestContact(
        IReadOnlyList<(int Link, double Width, double Height)>
            contacts)
    {
        double bestW = 0, bestH = 0, best = 0;
        foreach (var c in contacts)
        {
            double size = Math.Max(c.Width, c.Height);
            if (size > best)
            {
                best = size;
                bestW = Math.Max(0, c.Width);
                bestH = Math.Max(0, c.Height);
            }
        }
        return (bestW, bestH);
    }

    /// <summary>Log/payload spelling of a board kind:
    /// "ir" / "capacitive" / "unknown".</summary>
    public static string BoardTypeName(BoardKind kind) =>
        kind switch
        {
            BoardKind.Ir => "ir",
            BoardKind.Capacitive => "capacitive",
            _ => "unknown",
        };

    /// <summary>Log spelling of a decision source:
    /// "mode" / "name" / "caps" / "observed" /
    /// "uncertain-fallback".</summary>
    public static string SourceName(BoardKindSource source) =>
        source switch
        {
            BoardKindSource.Mode => "mode",
            BoardKindSource.Name => "name",
            BoardKindSource.Caps => "caps",
            BoardKindSource.Observed => "observed",
            _ => "uncertain-fallback",
        };
}

/// <summary>
/// Trial6: direct decode of this board's 58-byte HID report.
/// Trial5 log evidence (session 17:53:32): byte0=0x02
/// (report id), byte1=0x04/0x07 (contact flags: bit2 always
/// set = in-range, bits0-1 set = tip/confidence, so 0x07 is
/// a touching contact and 0x04 is in-range without tip),
/// byte2=0, bytes3-6 = X/Y, bytes7-8 and 9-10 little-endian
/// width/height: 70 for a finger/pen contact, 110 sustained
/// while the side of the hand was down (17:53:42-55 and
/// 17:54:01-02, changed=[7:70-&gt;110, 9:70-&gt;110]).
/// Caps declared no width/height usage, so this fixed-offset
/// decode is the only size source; it is gated on the exact
/// report shape (len 58, id 2) so other boards never hit it.
/// Threshold 90 sits midway between the observed finger (70)
/// and palm (110) values.
/// </summary>
public static class HidReportSizeLogic
{
    public const int ReportLength = 58;
    public const byte ReportId = 0x02;
    public const int PalmSizeThreshold = 90;
    public const int FingerSizeObserved = 70;
    public const int PalmSizeObserved = 110;

    public readonly record struct Decoded(
        byte Flags, int Width, int Height)
    {
        /// <summary>Tip switch bit: contact actually down.</summary>
        public bool TipDown => (Flags & 0x01) != 0;
        public bool IsPalmSize =>
            Width >= PalmSizeThreshold
            && Height >= PalmSizeThreshold;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> report, out Decoded decoded)
    {
        decoded = default;
        if (report.Length != ReportLength
            || report[0] != ReportId)
            return false;
        int w = report[7] | (report[8] << 8);
        int h = report[9] | (report[10] << 8);
        if (w <= 0 || h <= 0 || w > 1000 || h > 1000)
            return false;
        decoded = new Decoded(report[1], w, h);
        return true;
    }
}

/// <summary>
/// Stateful per-device palm tracker with lift hysteresis.
/// Palm turns ON the first report that crosses the board's
/// threshold. It ends only on SUSTAINED lift evidence
/// (Post16Fix6 continuous palm): zero-contact/size reports
/// held past LiftReportHoldMs, below-threshold reports
/// (count + BelowThresholdHoldMs), or report silence past
/// LiftTimeoutMs (checked via <see cref="Tick"/>). Brief
/// size dips, flicker zeros and report gaps while the hand
/// rubs change nothing — the eraser session, rub proof and
/// undo unit stay continuous. Times are caller-supplied
/// monotonic milliseconds (TickCount64).
/// </summary>
public sealed class RawPalmTracker
{
    /// <summary>Size-less reports may extend palm mode at
    /// most this long past the last sized report (audit
    /// fix): an endless stream of NoteReport refreshes must
    /// not keep a stale palm alive forever.</summary>
    public const long NoteReportMaxExtensionMs = 2000;

    private int _belowThresholdReports;
    private long _belowSinceMs = -1;
    private long _liftSinceMs = -1;
    private long _lastReportMs;
    private long _lastSizedReportMs;
    private bool _hasReport;

    public bool PalmActive { get; private set; }

    /// <summary>Lift evidence is being held (zero reports
    /// inside LiftReportHoldMs, or below-threshold reports
    /// inside BelowThresholdHoldMs): the hand may already be
    /// gone, palm is only waiting out the flicker hold. A
    /// fresh pen/finger down in this state is the writer
    /// returning, never a reason to keep erasing
    /// (Post16Fix7 pen-return delay).</summary>
    public bool PendingEnd =>
        PalmActive && (_liftSinceMs >= 0 || _belowSinceMs >= 0);

    /// <summary>
    /// Feed one raw report. contactCount is the board's
    /// reported contact count; pass a value &gt; 0 when the
    /// board has no contact-count usage, otherwise every
    /// report would look like a lift. A report with no size
    /// (width and height both 0) is a lift here; a reader
    /// whose board merely omits size on some reports while
    /// contacts remain should call <see cref="NoteReport"/>
    /// for those instead of Observe(0, 0, ...).
    /// </summary>
    public (bool PalmActive, bool Changed) Observe(
        BoardKind kind, double width, double height,
        uint contactCount, long nowMs)
    {
        _lastReportMs = nowMs;
        _lastSizedReportMs = nowMs;
        _hasReport = true;

        bool lifted = contactCount == 0
                      || (width <= 0 && height <= 0);
        if (lifted) return NoteLiftReport(nowMs);

        if (RawHidPalmLogic.IsPalm(kind, width, height))
        {
            _belowThresholdReports = 0;
            _belowSinceMs = -1;
            _liftSinceMs = -1;
            bool changed = !PalmActive;
            PalmActive = true;
            return (PalmActive, changed);
        }

        if (!PalmActive) return (false, false);
        return NoteBelowThreshold(nowMs);
    }

    /// <summary>Trial6: feed a size decision already made by
    /// the fixed-offset HID decode (HidReportSizeLogic),
    /// where no BoardKind threshold family applies. Same
    /// hysteresis as Observe: palm on first big report, ends
    /// after BelowThresholdReportsToEnd small reports, lift
    /// timeout, or Reset.</summary>
    public (bool PalmActive, bool Changed) ObserveDecoded(
        bool isPalmSize, long nowMs)
    {
        _lastReportMs = nowMs;
        _lastSizedReportMs = nowMs;
        _hasReport = true;
        if (isPalmSize)
        {
            _belowThresholdReports = 0;
            _belowSinceMs = -1;
            _liftSinceMs = -1;
            bool changed = !PalmActive;
            PalmActive = true;
            return (PalmActive, changed);
        }
        if (!PalmActive) return (false, false);
        return NoteBelowThreshold(nowMs);
    }

    /// <summary>A report arrived but carried no usable size
    /// while contacts remain: refresh the lift timeout only,
    /// palm state and flicker count untouched.</summary>
    public void NoteReport(long nowMs)
    {
        // Capped refresh: never past the extension window
        // after the last sized report, and never backwards.
        long cap = _lastSizedReportMs + NoteReportMaxExtensionMs;
        _lastReportMs = Math.Max(_lastReportMs,
                                 Math.Min(nowMs, cap));
        _hasReport = true;
    }

    /// <summary>Timeout check, called periodically by the
    /// reader while palm is active: silence longer than the
    /// lift timeout ends palm mode.</summary>
    public (bool PalmActive, bool Changed) Tick(long nowMs)
    {
        if (!PalmActive || !_hasReport) return (PalmActive, false);
        // Pending end whose hold expired in silence: a real
        // lift sends one zero then nothing; a hand that
        // shrank below threshold then went quiet is gone.
        if (_liftSinceMs >= 0
            && nowMs - _liftSinceMs
               >= RawHidPalmLogic.LiftReportHoldMs)
            return End();
        if (_belowSinceMs >= 0
            && _belowThresholdReports
               >= RawHidPalmLogic.BelowThresholdReportsToEnd
            && nowMs - _belowSinceMs
               >= RawHidPalmLogic.BelowThresholdHoldMs)
            return End();
        return nowMs - _lastReportMs
                   > RawHidPalmLogic.LiftTimeoutMs
            ? End()
            : (true, false);
    }

    /// <summary>Below-threshold report while palm is active:
    /// count + hold window; palm-size recovery cancels.</summary>
    private (bool PalmActive, bool Changed) NoteBelowThreshold(
        long nowMs)
    {
        _liftSinceMs = -1; // contacts present, just small
        if (_belowSinceMs < 0) _belowSinceMs = nowMs;
        _belowThresholdReports++;
        return _belowThresholdReports
                   >= RawHidPalmLogic.BelowThresholdReportsToEnd
               && nowMs - _belowSinceMs
                   >= RawHidPalmLogic.BelowThresholdHoldMs
            ? End()
            : (true, false);
    }

    /// <summary>Zero-contact / zero-size report while palm is
    /// active: hold briefly against flicker, then end.</summary>
    private (bool PalmActive, bool Changed) NoteLiftReport(
        long nowMs)
    {
        if (!PalmActive) return (false, false);
        if (_liftSinceMs < 0) _liftSinceMs = nowMs;
        return nowMs - _liftSinceMs
                   >= RawHidPalmLogic.LiftReportHoldMs
            ? End()
            : (true, false);
    }

    /// <summary>Real pen down ends the palm session NOW
    /// (Post16Fix7): the 180/450/800 ms holds exist to keep
    /// a rubbing hand continuous through dips/flicker/gaps,
    /// never to delay the pen. Clears every hold; a later
    /// small/zero report cannot resurrect palm, only a new
    /// palm-size report (hand landing again) can.</summary>
    public (bool PalmActive, bool Changed) EndForPenDown() =>
        PalmActive ? End() : (false, false);

    /// <summary>Forget all state (mode changed, device
    /// gone). Returns whether palm was active, so the
    /// caller can fire the matching palm-off decision.</summary>
    public bool Reset()
    {
        bool wasActive = PalmActive;
        PalmActive = false;
        _belowThresholdReports = 0;
        _belowSinceMs = -1;
        _liftSinceMs = -1;
        _hasReport = false;
        _lastSizedReportMs = 0;
        return wasActive;
    }

    private (bool PalmActive, bool Changed) End()
    {
        bool changed = PalmActive;
        PalmActive = false;
        _belowThresholdReports = 0;
        _belowSinceMs = -1;
        _liftSinceMs = -1;
        return (false, changed);
    }
}

/// <summary>
/// Pen return after palm erase (Post16Fix7, board report
/// "after palm erasing pen return delay"). The Fix6 holds
/// (450 ms size-dip, 180 ms zero, 800 ms silence) keep a
/// rubbing hand continuous, but they also kept the canvas
/// in palm mode after the hand lifted: the returning
/// pen/finger down was fed to the eraser
/// (FeedRawPalmPosition / BeginTouchInk gate, fresh-down
/// reset explicitly exempting raw palm) until the tracker
/// expired, so the first stroke started late or not at
/// all. Rule: a REAL pen down always ends palm at once,
/// whatever hold is running. A fresh small-contact down
/// (finger / passive pen) ends palm when lift evidence is
/// already pending, or palm activity has gone stale — the
/// hand is gone and this is the writer returning. A fresh
/// down while the hand is actively rubbing (recent palm
/// activity, no lift evidence), or a big contact landing
/// again, never ends palm: wipe continuity and stamp/all-
/// tool palm are preserved. Pure/WPF-free for LogicTests.
/// </summary>
public static class PalmReturnLogic
{
    /// <summary>Palm activity older than this with a fresh
    /// small down = hand gone (mirrors the ink-pointer
    /// stale reset the cluster path already used).</summary>
    public const double FreshDownStaleMs = 80.0;

    public static bool FreshDownEndsPalm(
        bool palmActive, bool realPen, bool bigContact,
        bool pendingEndEvidence, double msSincePalmActivity)
    {
        if (!palmActive) return false;
        if (realPen) return true;
        if (bigContact) return false; // hand landing again
        return pendingEndEvidence
            || msSincePalmActivity >= FreshDownStaleMs;
    }
}
