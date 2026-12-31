namespace AhsAnnotate.Models;

/// <summary>What one pinch pointer-down did to the pair.</summary>
public enum PinchDownResult
{
    /// <summary>First finger registered; normal one-finger path
    /// (write / pan) continues with it.</summary>
    First,
    /// <summary>Same fingertip in another flavour (touch +
    /// finger-as-stylus + promoted mouse): aliased onto the
    /// existing finger, still ONE finger, never a pair.</summary>
    Alias,
    /// <summary>Second distinct finger: the pinch pair formed.</summary>
    Pair,
    /// <summary>Third distinct finger while a pair is down.</summary>
    Third,
    /// <summary>Same-flavour blob split of a tracked finger
    /// (two ids on one fingertip): not a second finger.</summary>
    BlobSplit,
    /// <summary>Shared promoted-mouse id re-pressed far from its
    /// finger: ambiguous which finger it is, never moves the
    /// tracked finger and never forms a pair by itself.</summary>
    SharedMouse,
}

/// <summary>
/// Pinch pair membership across input flavours (Post16Fix6,
/// board log diagnostics-58ebae14): on the owner's board the
/// fingers arrive as stylusDown pen=False with distinct ids and
/// almost no touchDown, so the old real-touch-only pinch never
/// formed a candidate and hand zoom was dead. Non-pen stylus
/// fingers now form the pair here, with alias dedupe so one
/// finger reported in two flavours cannot invent the second
/// pinch finger (the phantom-pair zoom the touch-only rule was
/// protecting against):
///
///  - Distinct same-flavour ids far apart = distinct fingers.
///    Same-flavour ids within BlobSplitDip = one fingertip
///    split into two blobs, rejected.
///  - Cross-flavour down near a tracked finger = that finger's
///    other flavour: within AliasExactDip always, within
///    AliasRadiusDip only while the tracked finger was active
///    within AliasWindowMs (a lagging/offset promoted flavour
///    arrives right after its finger; a genuinely new finger
///    landing near a long-held finger is a second finger).
///  - Promoted mouse (mouse:0) is one shared id for every
///    finger: it may alias onto a finger or be the first
///    flavour of finger one, but a far re-press never drags
///    the tracked finger across the board.
///  - Moves never create a member: only a down forms the pair,
///    so a lagging flavour move cannot invent a finger. A
///    shared-mouse move landing on the OTHER pair member is
///    that finger's promoted move and updates it.
///  - A held-still finger is never pruned while its pair is
///    live (one finger still, the other spreads is a normal
///    pinch); a lone entry idle past StaleMs is a missed lift
///    and is pruned on the next down so it cannot pair with a
///    later writing finger.
///  - Lifts: any touch/stylus lift ends its finger (boards do
///    not reliably send every flavour lift). A promoted-mouse
///    lift ends the finger only when mouse is its sole flavour;
///    beside a stylus/touch key it is an alias lift.
///
/// Pure/WPF-free for LogicTests; lives in AnyInk.Touch.dll.
/// </summary>
public sealed class PinchPairTracker
{
    /// <summary>Cross-flavour down this close is the same
    /// fingertip whatever the timing.</summary>
    public const double AliasExactDip = 20.0;
    /// <summary>Cross-flavour down this close is the same
    /// fingertip only while it was recently active (offset /
    /// lagging promoted flavour).</summary>
    public const double AliasRadiusDip = 48.0;
    public const double AliasWindowMs = 1200.0;
    /// <summary>Same-flavour distinct ids this close are one
    /// fingertip split into two blobs (mirrors the touch
    /// contact tracker's near-duplicate rule).</summary>
    public const double BlobSplitDip = 24.0;
    /// <summary>Lone entry idle this long = missed lift.</summary>
    public const double StaleMs = 3000.0;

    private sealed class Entry
    {
        public string PrimaryKey = "";
        public readonly HashSet<string> Keys = new();
        public double X, Y;
        public double DownMs;
        public double LastMs;
    }

    private readonly List<Entry> _entries = new();

    public int Count => _entries.Count;

    /// <summary>Primary keys (source:id), pair order = landing
    /// order, for logging and pair-signature checks.</summary>
    public IReadOnlyList<string> Keys =>
        _entries.Select(e => e.PrimaryKey).ToList();

    public IReadOnlyList<(double X, double Y)> Positions =>
        _entries.Select(e => (e.X, e.Y)).ToList();

    public bool Contains(string key) =>
        _entries.Any(e => e.Keys.Contains(key));

    public void Clear() => _entries.Clear();

    private static string KeyOf(string source, int id) =>
        $"{source}:{id}";

    private static string FlavourOf(string key) =>
        key.Split(':')[0];

    private Entry? Find(string key) =>
        _entries.FirstOrDefault(e => e.Keys.Contains(key));

    private Entry? Nearest(double x, double y, out double dist)
    {
        Entry? best = null;
        dist = double.MaxValue;
        foreach (var e in _entries)
        {
            double d = PinchZoomLogic.Distance(x, y, e.X, e.Y);
            if (d < dist) { dist = d; best = e; }
        }
        return best;
    }

    private static void Touch(Entry e, double x, double y,
                              double nowMs)
    {
        e.X = x; e.Y = y; e.LastMs = nowMs;
    }

    /// <summary>Drop lone missed-lift entries. Never called
    /// against a live pair: a held-still pinch finger stays.</summary>
    public int PruneStale(double nowMs)
    {
        _entries.RemoveAll(e => nowMs - e.LastMs > StaleMs);
        return _entries.Count;
    }

    /// <summary>Drop touch-only entries whose contact is gone
    /// (missed TouchUp). An entry that also carries a stylus
    /// key is still down in that flavour and stays; stylus /
    /// mouse entries are judged by lift + stale rules, not by
    /// the touch contact list (the board's fingers may never
    /// have been touch contacts at all).</summary>
    public int RetainLiveTouch(IReadOnlySet<string> liveTouchKeys)
    {
        _entries.RemoveAll(e =>
            e.Keys.All(k => FlavourOf(k) == "touch")
            && !e.Keys.Any(liveTouchKeys.Contains));
        return _entries.Count;
    }

    /// <summary>Register a finger down. <paramref name="pairLive"/>
    /// protects a formed pair from stale pruning when a third
    /// finger lands.</summary>
    public PinchDownResult Down(string source, int id,
                                double x, double y, double nowMs,
                                bool pairLive = false)
    {
        if (!pairLive) PruneStale(nowMs);
        string key = KeyOf(source, id);
        if (Find(key) is { } known)
        {
            double d = PinchZoomLogic.Distance(x, y, known.X, known.Y);
            // Shared promoted-mouse id pressed again far away:
            // the other finger's promotion. Ambiguous — never
            // drag the tracked finger to it.
            if (source == "mouse" && d > AliasRadiusDip)
                return PinchDownResult.SharedMouse;
            Touch(known, x, y, nowMs);
            return _entries.Count >= 2
                ? PinchDownResult.Pair
                : PinchDownResult.Alias;
        }
        if (Nearest(x, y, out double nearDist) is { } near)
        {
            bool sameFlavour =
                FlavourOf(near.PrimaryKey) == source
                || near.Keys.Any(k => FlavourOf(k) == source);
            if (sameFlavour && nearDist <= BlobSplitDip)
                return PinchDownResult.BlobSplit;
            if (!sameFlavour
                && (nearDist <= AliasExactDip
                    || (nearDist <= AliasRadiusDip
                        && nowMs - near.LastMs <= AliasWindowMs)))
            {
                near.Keys.Add(key);
                Touch(near, x, y, nowMs);
                return PinchDownResult.Alias;
            }
        }
        _entries.Add(new Entry
        {
            PrimaryKey = key,
            Keys = { key },
            X = x, Y = y, DownMs = nowMs, LastMs = nowMs,
        });
        return _entries.Count switch
        {
            1 => PinchDownResult.First,
            2 => PinchDownResult.Pair,
            _ => PinchDownResult.Third,
        };
    }

    /// <summary>Register a move. True = a tracked finger moved.
    /// Unknown keys never create or alias a member.</summary>
    public bool Move(string source, int id,
                     double x, double y, double nowMs)
    {
        string key = KeyOf(source, id);
        var entry = Find(key);
        if (entry == null) return false;
        if (source == "mouse"
            && PinchZoomLogic.Distance(x, y, entry.X, entry.Y)
               > AliasRadiusDip)
        {
            // Shared mouse id now reporting the other finger:
            // attribute to that member when it lands on it,
            // otherwise ignore rather than dragging this one.
            var other = _entries
                .Where(e => e != entry)
                .OrderBy(e => PinchZoomLogic.Distance(x, y, e.X, e.Y))
                .FirstOrDefault();
            if (other != null
                && PinchZoomLogic.Distance(x, y, other.X, other.Y)
                   <= AliasRadiusDip)
            {
                Touch(other, x, y, nowMs);
                return true;
            }
            return false;
        }
        Touch(entry, x, y, nowMs);
        return true;
    }

    /// <summary>Register a lift. Returns fingers remaining.
    /// Unknown lift = no change.</summary>
    public int Up(string source, int id)
    {
        string key = KeyOf(source, id);
        var entry = Find(key);
        if (entry == null) return _entries.Count;
        if (source == "mouse"
            && entry.Keys.Any(k => FlavourOf(k) != "mouse"))
        {
            // Alias lift: the finger is still down as
            // stylus/touch; only the mouse flavour ended.
            entry.Keys.Remove(key);
            return _entries.Count;
        }
        _entries.Remove(entry);
        return _entries.Count;
    }

    /// <summary>Remove the finger carrying this key whole
    /// (third-finger rejection / palm-cluster handover).</summary>
    public int RemoveKey(string source, int id)
    {
        var entry = Find(KeyOf(source, id));
        if (entry != null) _entries.Remove(entry);
        return _entries.Count;
    }
}
