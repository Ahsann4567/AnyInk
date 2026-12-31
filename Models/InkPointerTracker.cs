namespace AhsAnnotate.Models;

/// <summary>What one ink-pointer event did to the tracker.</summary>
public enum InkPointerEvent
{
    /// <summary>Nothing changed (unknown lift, idle move).</summary>
    None,
    /// <summary>A new simultaneous pointer appeared.</summary>
    Added,
    /// <summary>Same finger reported in another flavour/id
    /// (touch + promoted stylus + promoted mouse): aliased to the
    /// existing pointer, still ONE finger.</summary>
    Duplicate,
    /// <summary>One shared id (promoted mouse) alternated between
    /// two far-apart positions: two fingers share the id and the
    /// entry split into two pointers.</summary>
    Split,
    /// <summary>Known pointer moved.</summary>
    Moved,
    /// <summary>Pointer lifted.</summary>
    Removed,
}

/// <summary>
/// ALL simultaneous ink pointers across input flavours
/// (touch / stylus / mouse device ids), pure and WPF-free.
///
/// Why (board verdict v0.7.8): on the smartboard each finger is
/// reported as its own ink pointer, but not as simultaneous touch
/// contacts — the second/third finger's stylus/mouse moves fed the
/// ONE live stroke, so 2 fingers drew 2 overlapping lines and 3
/// fingers drew 3, and the touch-contact palm rule never fired.
/// This tracker is the single count that matters (v0.7.15):
/// 1 ink pointer writes, 2 rub-erase only when BOTH travel
/// together (mistouch-safe, no double line), 3 or more = palm
/// erase at once, whatever flavour or id each finger arrived
/// as. Windows steals 3-finger gestures on the board, so the
/// 2-finger rub is the reliable duster.
///
/// Same-finger duplicates: one finger commonly arrives as touch +
/// promoted stylus + promoted mouse at (nearly) the same position.
/// A down/move from a new key within
/// <see cref="DuplicateRadiusDip"/> of an active pointer is an
/// alias of that pointer, not a second finger. A new key far from
/// every active pointer is a real second finger.
///
/// Shared-id alternation: some boards promote every finger to the
/// single mouse device, so moves alternate A,B,A,B under one id.
/// A move that jumps far from the previous sample but lands back
/// near the sample before it is the other finger: the entry
/// splits into two pointers and later shared-id moves are
/// attributed to the nearest pointer. Fast single-finger writing
/// never splits: its samples keep travelling, they do not return
/// to two-samples-ago after a huge jump.
/// </summary>
public sealed class InkPointerTracker
{
    /// <summary>New key this close (DIP) to an active pointer is
    /// the same fingertip in another flavour. Real adjacent
    /// fingers land further apart than this.</summary>
    public const double DuplicateRadiusDip = 20.0;

    /// <summary>Shared-id move jump (DIP) that, combined with
    /// landing back near the sample before last, proves a second
    /// finger shares the id.</summary>
    public const double AlternatingJumpDip = 72.0;

    /// <summary>Landing within this (DIP) of the sample before
    /// last counts as "back at the other finger".</summary>
    public const double AlternatingReturnDip = 56.0;

    /// <summary>After palm erase drops below 2 pointers, the
    /// remaining finger stays inert only this long (ms). Board
    /// verdict v0.7.9: alias flavour lifts never all arrived, so
    /// the suppressed remainder never cleared and every later
    /// finger was treated as eraser until the pen tool was tapped
    /// (which reset state). The inert window must expire by
    /// itself; the next single finger writes. v0.7.11: board
    /// verdict was a visible delay after a 2-finger erase —
    /// writing at once still erased with one finger, the second
    /// touch wrote. So below-2 and fresh-down now reset
    /// INSTANTLY (no suppressed window at all); this is only a
    /// near-zero backstop, never a wait the teacher feels.</summary>
    public const double SuppressedResetMs = 80.0;

    /// <summary>Palm erase with no pointer activity for this long
    /// (ms) is a missed-lift phantom and resets to idle.</summary>
    public const double PalmStaleResetMs = 80.0;

    private sealed class Entry
    {
        public string PrimaryKey = "";
        public readonly HashSet<string> Keys = new();
        public double X, Y;
        // Landing point + farthest displacement: established-writer
        // proof (intent lock for single-palm classification).
        public double StartX, StartY;
        public double MaxTravelDip;
        // Last reported contact size (DIP, larger side); 0 when the
        // flavour/board does not report one (stylus/mouse, some IR
        // boards). Only touch events normally carry a size.
        public double SizeDip;
        public double PrevX, PrevY; // sample before last
        public bool HasPrev;
        public double DownMs;
        public double LastMs;
        // Pair-formation anchor for the 2-finger rub proof:
        // set when the count becomes exactly 2, so writing
        // before the second finger landed never counts.
        public double AnchorX, AnchorY;
    }

    private readonly List<Entry> _entries = new();

    /// <summary>Simultaneous ink pointers right now.</summary>
    public int Count => _entries.Count;

    /// <summary>Pointers that mean palm erase (whole hand).</summary>
    public const int PalmPointerCount = 3;

    /// <summary>2+ simultaneous pointers (inert pair or hand).</summary>
    public bool IsMulti => _entries.Count >= 2;

    /// <summary>Exactly two pointers: rub candidate. Erases
    /// only via <see cref="TwoFingerRubQualified"/> (both
    /// travel together); landing/mistouch never erases and
    /// never draws a second line.</summary>
    public bool IsTwoFinger => _entries.Count == 2;

    /// <summary>2-finger rub proof (v0.7.15): both pointers
    /// displaced at least PalmLogic.RubEachMoveDip from their
    /// pair-formation anchors, same general direction, finger
    /// separation. One moving finger + stationary ghost fails.
    /// Re-anchors when one finger travels far without
    /// qualifying, so a later deliberate rub is judged fresh.</summary>
    public bool TwoFingerRubQualified() => false;
    // Two-finger erase removed 2026-12-27: pair stays inert.

    private void AnchorPairIfNeeded()
    {
        if (_entries.Count != 2) return;
        foreach (var e in _entries)
        {
            e.AnchorX = e.X;
            e.AnchorY = e.Y;
        }
    }

    /// <summary>Minimum bounding-box diagonal (DIP) of the
    /// contact cluster for the no-width fallback to call it a
    /// palm. Three fingertips bunched in a small spot are not
    /// a palm heel; a real palm wipe spreads contacts wider.</summary>
    public const double ClusterMinSpreadDip = 95.0;

    /// <summary>Cluster contacts must have reported within
    /// this window: a stale pointer whose lift was missed
    /// (board log 21:34:48, inkPointers stuck at 3) must not
    /// combine with two fresh fingers into a phantom palm.</summary>
    public const double ClusterFreshMs = 2000.0;

    /// <summary>Pointer with no event for this long is a
    /// missed-lift phantom and is pruned on the next event.</summary>
    public const double StalePointerMs = 3000.0;

    /// <summary>3+ pointers spread like a palm (no-width
    /// cluster fallback). Count alone is NOT palm any more:
    /// stale/bunched contacts caused two-finger eraser.</summary>
    public bool IsPalm => ClusterQualified(LastActivityMs);

    /// <summary>Cluster palm decision at a moment in time:
    /// at least 3 FRESH contacts, spread at least
    /// ClusterMinSpreadDip, and — while an established writer
    /// is mid-stroke — a clearly palm-sized spread, so
    /// writing is not interrupted by a small cluster.</summary>
    public bool ClusterQualified(double nowMs,
                                 double dipPerMm = 0.9)
    {
        var fresh = _entries
            .Where(e => nowMs - e.LastMs <= ClusterFreshMs)
            .ToList();
        if (fresh.Count < PalmPointerCount) return false;
        // Area/gap rule: large, dense, gap-less = palm;
        // fingers (small/gapped) never erase, any count.
        if (!PalmLogic.ClusterIsPalm(
                fresh.Select(e => (e.X, e.Y)).ToList(), dipPerMm))
            return false;
        double minX = fresh.Min(e => e.X), maxX = fresh.Max(e => e.X);
        double minY = fresh.Min(e => e.Y), maxY = fresh.Max(e => e.Y);
        double diag = Dist(minX, minY, maxX, maxY);
        // Writing protection: an established writer mid-stroke
        // is never interrupted/erased by a cluster unless it
        // is unmistakably a whole hand (very large span).
        bool establishedWriter = fresh.Any(e =>
            (nowMs - e.DownMs >= 800
             && e.MaxTravelDip >= EstablishedWriterTravelDip)
            || (nowMs - e.DownMs >= 400
                && e.MaxTravelDip >= 60.0));
        if (establishedWriter && diag < 170.0)
            return false;
        return true;
    }

    /// <summary>Largest reported contact size among pointers
    /// (0 = no flavour reported a size).</summary>
    public double MaxContactSizeDip =>
        _entries.Count == 0 ? 0 : _entries.Max(e => e.SizeDip);

    /// <summary>Reported size of the sole pointer (0 when not
    /// exactly one pointer, or size unreported): the single-palm
    /// classifier's input on the touch path.</summary>
    public double SingleContactSizeDip =>
        _entries.Count == 1 ? _entries[0].SizeDip : 0;

    /// <summary>Established-writer thresholds, mirroring
    /// TouchContactTracker: down this long or travelled this far
    /// as the sole pointer.</summary>
    public const double EstablishedWriterMs = 250.0;
    public const double EstablishedWriterTravelDip = 24.0;

    /// <summary>Sole pointer is an established writer: single-palm
    /// classification must lock it to Writer and never switch it
    /// to a duster mid-contact, however flat the finger gets.</summary>
    public bool IsEstablishedWriter(double nowMs) =>
        _entries.Count == 1
        && (nowMs - _entries[0].DownMs >= EstablishedWriterMs
            || _entries[0].MaxTravelDip
               >= EstablishedWriterTravelDip);

    /// <summary>Primary keys, for logging (source:id).</summary>
    public IReadOnlyList<string> Keys =>
        _entries.Select(e => e.PrimaryKey).ToList();

    public bool Contains(string key) =>
        _entries.Any(e => e.Keys.Contains(key));

    /// <summary>True when a down at (x,y) from this key would be
    /// a genuinely new finger, not an alias flavour of a pointer
    /// already tracked (known key, or landing on top of one).</summary>
    public bool IsNewFinger(string source, int id, double x, double y) =>
        Find(KeyOf(source, id)) == null
        && Nearest(x, y, DuplicateRadiusDip) == null;

    /// <summary>Most recent down/move time across pointers
    /// (0 when empty).</summary>
    public double LastActivityMs =>
        _entries.Count == 0 ? 0 : _entries.Max(e => e.LastMs);

    /// <summary>Drop pointers with no event for idleMs (missed
    /// lifts). Returns pointers remaining.</summary>
    public int PruneStale(double nowMs, double idleMs)
    {
        // Trial6: synthetic mouse split entries (mouse:0#n)
        // never receive an up; trial5 log shows them piling
        // to #48 and holding two-finger inert / offsetting
        // the eraser centroid. They expire fast.
        _entries.RemoveAll(e =>
            nowMs - e.LastMs > idleMs
            || (e.PrimaryKey.Contains('#')
                && nowMs - e.LastMs > 700));
        return _entries.Count;
    }

    /// <summary>Positions of pointers active within freshMs:
    /// eraser centroid must follow the hand, not stale
    /// synthetic entries left at old positions (trial5:
    /// eraser lagged away from the hand). Trial7: window
    /// 700 -&gt; 150 ms and synthetic mouse-split entries
    /// (mouse:0#n, which never lift) never enter the
    /// centroid at all; with nothing fresh, the single most
    /// recent real pointer is the centre (held hand), never
    /// the whole stale set.</summary>
    public IReadOnlyList<(double X, double Y)> FreshPositions(
        double nowMs, double freshMs = 150)
    {
        var real = _entries
            .Where(e => !e.PrimaryKey.Contains('#'))
            .ToList();
        var fresh = real
            .Where(e => nowMs - e.LastMs <= freshMs)
            .Select(e => (e.X, e.Y)).ToList();
        if (fresh.Count > 0) return fresh;
        if (real.Count == 0)
            return Array.Empty<(double, double)>();
        var latest = real.MaxBy(e => e.LastMs)!;
        return new[] { (latest.X, latest.Y) };
    }

    /// <summary>Drop every entry whose primary key is not in
    /// <paramref name="keys"/> (pinch stale prune: a pinch member
    /// whose real touch contact is gone is a phantom from a missed
    /// lift, whatever its last event time). Returns remaining.</summary>
    public int RetainKeys(IReadOnlySet<string> keys)
    {
        _entries.RemoveAll(e => !keys.Contains(e.PrimaryKey));
        return _entries.Count;
    }

    public void Clear() => _entries.Clear();

    private static string KeyOf(string source, int id) => $"{source}:{id}";

    private Entry? Find(string key) =>
        _entries.FirstOrDefault(e => e.Keys.Contains(key));

    private Entry? Nearest(double x, double y, double maxDist)
    {
        Entry? best = null;
        double bestSq = maxDist * maxDist;
        foreach (var e in _entries)
        {
            double dx = e.X - x, dy = e.Y - y;
            double sq = dx * dx + dy * dy;
            if (sq <= bestSq) { bestSq = sq; best = e; }
        }
        return best;
    }

    private static void Touch(Entry e, double x, double y, double nowMs,
                              double contactSizeDip = 0)
    {
        e.PrevX = e.X; e.PrevY = e.Y; e.HasPrev = true;
        e.X = x; e.Y = y; e.LastMs = nowMs;
        // A flavour without size (promoted stylus/mouse alias)
        // must not erase the touch flavour's reported size.
        if (contactSizeDip > 0) e.SizeDip = contactSizeDip;
        e.MaxTravelDip = Math.Max(e.MaxTravelDip,
                                  Dist(x, y, e.StartX, e.StartY));
    }


    private int _mouseSyntheticSeq;

    /// <summary>Trial3 (board log 00:00:30): the promoted mouse
    /// (mouse:0) hops to each NEW finger before that finger's
    /// stylus-down arrives. Moving the mouse entry there made the
    /// stylus-down a "duplicate" of the mouse entry, so a 5-point
    /// palm cluster never grew past 2 tracker entries and palm
    /// erase never started; side-of-hand just wrote. A mouse hop
    /// far from its entry AND far from every other entry, while
    /// real stylus/touch fingers are tracked, is a new finger:
    /// pin it as a synthetic entry (the coming stylus-down then
    /// aliases onto it) and leave the mouse entry where it was.
    /// Hop back onto a known finger stays a duplicate, so two
    /// fingers can never invent a third. A lone real mouse
    /// (no other flavour tracked) never splits.</summary>
    private InkPointerEvent? MouseHop(string source, Entry entry,
        double x, double y, double nowMs, double contactSizeDip)
    {
        if (source != "mouse") return null;
        if (Dist(x, y, entry.X, entry.Y) <= DuplicateRadiusDip + 4)
            return null;
        bool realFingers = _entries.Any(e =>
            e.Keys.Any(k => !k.StartsWith("mouse:")));
        if (!realFingers) return null;
        if (Nearest(x, y, DuplicateRadiusDip) is { } near)
        {
            Touch(near, x, y, nowMs, contactSizeDip);
            return InkPointerEvent.Duplicate;
        }
        string synth = $"mouse:0#{++_mouseSyntheticSeq}";
        _entries.Add(new Entry
        {
            PrimaryKey = synth,
            Keys = { synth },
            X = x, Y = y, PrevX = x, PrevY = y,
            StartX = x, StartY = y,
            SizeDip = contactSizeDip > 0 ? contactSizeDip : 0,
            DownMs = nowMs, LastMs = nowMs,
            AnchorX = x, AnchorY = y,
        });
        AnchorPairIfNeeded();
        return InkPointerEvent.Added;
    }

    /// <summary>Register a pointer-down. A second entry means a
    /// second finger is down while the first is still active.</summary>
    public InkPointerEvent Down(string source, int id,
                                double x, double y, double nowMs,
                                double contactSizeDip = 0)
    {
        PruneStale(nowMs, StalePointerMs);
        string key = KeyOf(source, id);
        if (Find(key) is { } known)
        {
            if (MouseHop(source, known, x, y, nowMs,
                    contactSizeDip) is { } hop)
                return hop;
            Touch(known, x, y, nowMs, contactSizeDip);
            return InkPointerEvent.Duplicate;
        }
        // Same fingertip, another flavour: alias, still one finger.
        if (Nearest(x, y, DuplicateRadiusDip) is { } same)
        {
            same.Keys.Add(key);
            Touch(same, x, y, nowMs, contactSizeDip);
            return InkPointerEvent.Duplicate;
        }
        _entries.Add(new Entry
        {
            PrimaryKey = key,
            Keys = { key },
            X = x, Y = y, PrevX = x, PrevY = y,
            StartX = x, StartY = y,
            SizeDip = contactSizeDip > 0 ? contactSizeDip : 0,
            DownMs = nowMs, LastMs = nowMs,
            AnchorX = x, AnchorY = y,
        });
        AnchorPairIfNeeded(); // pair formed: rub judged from here
        return InkPointerEvent.Added;
    }

    /// <summary>Register a pointer move. Unknown keys are judged
    /// by position: near an active pointer = same finger alias,
    /// far = a second finger whose down was suppressed. A known
    /// shared id alternating between two positions splits.
    /// <paramref name="createUnknown"/> false (pinch): an unknown
    /// move NEVER creates or aliases an entry — only a real
    /// pointer-down may form a pinch pair, so a lagging promoted
    /// flavour move cannot invent the second pinch finger.</summary>
    public InkPointerEvent Move(string source, int id,
                                double x, double y, double nowMs,
                                double contactSizeDip = 0,
                                bool createUnknown = true)
    {
        // Prune OTHER stale entries (missed lifts); the moving
        // pointer itself is by definition alive.
        _entries.RemoveAll(e =>
            !e.Keys.Contains(KeyOf(source, id))
            && nowMs - e.LastMs > StalePointerMs);
        string key = KeyOf(source, id);
        var entry = Find(key);
        if (entry == null)
        {
            if (!createUnknown) return InkPointerEvent.None;
            if (_entries.Count == 0) return InkPointerEvent.None;
            if (Nearest(x, y, DuplicateRadiusDip) is { } same)
            {
                same.Keys.Add(key);
                Touch(same, x, y, nowMs, contactSizeDip);
                return InkPointerEvent.Duplicate;
            }
            // A move far from every active pointer with no down:
            // a second finger the board never announced.
            return Down(source, id, x, y, nowMs, contactSizeDip);
        }

        if (MouseHop(source, entry, x, y, nowMs,
                contactSizeDip) is { } hop)
            return hop;

        // Shared id already split: attribute to nearest pointer.
        // ONLY for split entries (synthetic # key): applying
        // nearest-attribution to two real fingers stole one
        // finger's moves for the other once they drew close,
        // breaking both writing and the 2-finger rub proof.
        if (_entries.Count >= 2
            && _entries.Any(e => e.PrimaryKey.Contains('#')))
        {
            var near = Nearest(x, y, double.MaxValue);
            if (near != null)
            {
                Touch(near, x, y, nowMs, contactSizeDip);
                return InkPointerEvent.Moved;
            }
        }

        // Alternation proof: huge jump from last sample, landing
        // back near the sample before it. Two fingers, one id.
        if (_entries.Count == 1 && entry.HasPrev)
        {
            double jump = Dist(x, y, entry.X, entry.Y);
            double back = Dist(x, y, entry.PrevX, entry.PrevY);
            if (jump >= AlternatingJumpDip
                && back <= AlternatingReturnDip)
            {
                // Existing entry stays at the last sample (finger
                // B); the new entry is this sample (finger A).
                // The shared key stays on the first entry; later
                // shared moves go to the nearest pointer above.
                _entries.Add(new Entry
                {
                    PrimaryKey = key + "#2",
                    Keys = { key + "#2" },
                    X = x, Y = y, PrevX = x, PrevY = y,
                    StartX = x, StartY = y,
                    SizeDip = contactSizeDip > 0 ? contactSizeDip : 0,
                    DownMs = nowMs, LastMs = nowMs,
                    AnchorX = x, AnchorY = y,
                });
                entry.LastMs = nowMs;
                AnchorPairIfNeeded();
                return InkPointerEvent.Split;
            }
        }

        Touch(entry, x, y, nowMs, contactSizeDip);
        return InkPointerEvent.Moved;
    }

    /// <summary>Register a lift. Returns pointers remaining.
    /// Any flavour lift removes the whole finger entry.</summary>
    public int Up(string source, int id)
    {
        string key = KeyOf(source, id);
        // Split entries carry a synthetic key; a shared-id lift
        // ends the whole shared gesture (both fingers shared it,
        // the board sends one lift for the id).
        if (_entries.Any(e => e.PrimaryKey.StartsWith(key + "#")))
        {
            // Trial3: a promoted-mouse lift is an alias lift.
            // Synthetic mouse entries are real fingers waiting
            // for their stylus alias; killing them on mouse-up
            // dropped a held palm mid-rub. Only a pure mouse
            // gesture (no stylus/touch tracked) ends wholesale.
            bool realFingers = _entries.Any(e =>
                e.Keys.Any(k => !k.StartsWith("mouse:")));
            if (realFingers)
            {
                _entries.RemoveAll(e =>
                    e.Keys.Count == 1 && e.Keys.Contains(key));
                return _entries.Count;
            }
            _entries.RemoveAll(e =>
                e.PrimaryKey == key
                || e.PrimaryKey.StartsWith(key + "#"));
            return _entries.Count;
        }
        var entry = Find(key);
        if (entry == null) return _entries.Count;
        // Trial fix: ANY flavour lift ends the finger. Boards
        // do not reliably send every alias lift (touch+stylus+
        // mouse), so waiting for all flavours left phantom
        // pointers stuck in the tracker (inkPointers=3 never
        // returned to 0) and later fingers joined a ghost.
        _entries.Remove(entry);
        return _entries.Count;
    }

    /// <summary>Centroid + spread of active pointers (DIP).</summary>
    public (double Cx, double Cy, double Spread) Centroid()
    {
        if (_entries.Count == 0) return (0, 0, 0);
        return PalmLogic.Centroid(
            _entries.Select(e => (e.X, e.Y)).ToList());
    }

    /// <summary>Positions of active pointers (DIP).</summary>
    public IReadOnlyList<(double X, double Y)> Positions =>
        _entries.Select(e => (e.X, e.Y)).ToList();

    private static double Dist(double x1, double y1,
                               double x2, double y2)
    {
        double dx = x1 - x2, dy = y1 - y2;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
