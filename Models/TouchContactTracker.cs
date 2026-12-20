namespace AhsAnnotate.Models;

/// <summary>One tracked touch contact (screen DIP). A
/// <see cref="Rejected"/> contact is tracked so its lift is seen,
/// but it is inert: it cannot cut a stroke, pan, edit or erase.</summary>
public sealed class TrackedContact
{
    public required int Id { get; init; }
    public double X { get; internal set; }
    public double Y { get; internal set; }
    public double Size { get; internal set; }
    public bool Rejected { get; internal set; }
    public DateTime DownUtc { get; internal set; }
    public DateTime LastUtc { get; internal set; }
    public double StartX { get; internal set; }
    public double StartY { get; internal set; }
    /// <summary>Farthest displacement from the landing point, so a
    /// writing curve that returns near its start stays established.</summary>
    public double MaxTravelDip { get; internal set; }
    /// <summary>Stroke was already in progress when this contact was
    /// adopted (promoted stylus/mouse event, board id change).</summary>
    public bool ForceEstablished { get; internal set; }
}

/// <summary>
/// Smartboard touch-contact classification (handoff brief, v0.7.6).
/// Pure logic, WPF-free for headless tests. The canvases keep their
/// active-contact position dictionaries in sync from
/// <see cref="ActiveContacts"/>; rejected contacts never reach the
/// palm centroid, pan, editing or ink paths.
///
/// Rules:
///  1. First contact wins FOR WRITING: while a finger is an
///     ESTABLISHED writer (down at least 250 ms or travelled at
///     least 24 DIP) and it is the only active contact, a new
///     contact is Rejected (resting palm, sleeve, second blob) —
///     it cannot write/pan/edit. But rejection must not HIDE the
///     contact from palm detection (v0.7.7 root cause: rejected
///     contacts returned early in the canvases, so the palm
///     machine never saw a deliberate 2-finger rub and the hand
///     kept writing). Canvases feed ALL contacts to the palm
///     machine; only a proven rub (both move together) or a hand
///     (3+) interrupts the stroke, a resting palm never does.
///  2. Blob-split rejection: a contact landing within 24 DIP of
///     an active contact is the same fingertip split by an IR
///     board, and is Rejected. (48 DIP also rejected real adjacent
///     fingers on a big board, whose centres are ~30-60 DIP apart.)
///  3. Three or more contacts are a hand: everything becomes
///     active, including previously rejected contacts, and the
///     palm machine erases immediately.
///  4. Stale pruning: on each new touch-down, contacts idle for
///     more than 1500 ms are dropped (the writing finger is
///     protected), so one lost TouchUp cannot block finger writing
///     until restart.
///  5. Two-contact rub gate: both contacts must move together
///     from where the PAIR formed (not from the writer's original
///     landing point — its writing direction is irrelevant), at
///     finger-like separation. Same thresholds/basis as
///     PalmGestureMachine, so the gate never double-counts travel.
/// </summary>
public sealed class TouchContactTracker
{
    /// <summary>Landing within this of an active contact = same
    /// fingertip split into two blobs by the board.</summary>
    public const double NearDuplicateDip = 24.0;

    /// <summary>Contact with no event for longer than this is stale
    /// (missed lift) and is pruned on the next touch-down.</summary>
    public const double StaleAfterMs = 1500.0;

    /// <summary>Writer down at least this long is established.</summary>
    public const double EstablishedAfterMs = 250.0;

    /// <summary>Writer travelled at least this far is established.</summary>
    public const double EstablishedTravelDip = 24.0;

    /// <summary>Pair formed this long after the first contact
    /// landed (or after it travelled
    /// <see cref="StrongRubWriterTravelDip"/>): resting-palm risk,
    /// so the palm machine demands a stronger rub.</summary>
    public const double StrongRubAfterMs = 700.0;
    public const double StrongRubWriterTravelDip = 70.0;

    private readonly Dictionary<int, TrackedContact> _contacts = new();
    private readonly Dictionary<int, (double X, double Y)> _pairStarts = new();

    /// <summary>True while exactly two contacts are down and the
    /// pair formed long after the writer was established.</summary>
    public bool StrongRubRequired { get; private set; }

    /// <summary>All tracked contacts, rejected included.</summary>
    public int Count => _contacts.Count;

    /// <summary>Contacts that may write / pan / edit / erase.</summary>
    public int ActiveCount => _contacts.Values.Count(c => !c.Rejected);

    public IReadOnlyList<TrackedContact> ActiveContacts =>
        _contacts.Values.Where(c => !c.Rejected).ToList();

    /// <summary>Every contact, rejected included: the palm
    /// machine's view (a rejected resting palm that starts
    /// rubbing deliberately, or a third finger, is a hand).</summary>
    public IReadOnlyList<TrackedContact> AllContacts =>
        _contacts.Values.ToList();

    public bool Contains(int id) => _contacts.ContainsKey(id);

    public bool IsRejected(int id) =>
        _contacts.TryGetValue(id, out var c) && c.Rejected;

    public bool TryGet(int id, out TrackedContact contact) =>
        _contacts.TryGetValue(id, out contact!);

    /// <summary>Established writer: down long enough, travelled far
    /// enough, or adopted mid-stroke.</summary>
    public bool IsEstablished(int id, DateTime nowUtc) =>
        _contacts.TryGetValue(id, out var c) && !c.Rejected
        && (c.ForceEstablished
            || (nowUtc - c.DownUtc).TotalMilliseconds >= EstablishedAfterMs
            || c.MaxTravelDip >= EstablishedTravelDip);

    /// <summary>The stroke this contact owns was already in progress
    /// (promoted event / id change): treat it as established now.</summary>
    public void MarkEstablished(int id)
    {
        if (_contacts.TryGetValue(id, out var c)) c.ForceEstablished = true;
    }

    /// <summary>Drop contacts idle past <see cref="StaleAfterMs"/>,
    /// never the protected (writing) contact. Returns how many.</summary>
    public int PruneStale(DateTime nowUtc, int? protectedId = null)
    {
        var stale = _contacts.Values
            .Where(c => c.Id != protectedId
                        && (nowUtc - c.LastUtc).TotalMilliseconds
                           > StaleAfterMs)
            .Select(c => c.Id).ToList();
        foreach (int id in stale) _contacts.Remove(id);
        if (stale.Count > 0) RefreshPairState(nowUtc);
        return stale.Count;
    }

    /// <summary>Register a touch-down. Prunes stale contacts first
    /// (writing finger protected). Returns true when the new
    /// contact is Rejected (inert). <paramref name="writerId"/> is
    /// the finger currently laying ink, if any.</summary>
    public bool Down(int id, double x, double y, double size,
                     DateTime nowUtc, int? writerId = null)
    {
        if (_contacts.TryGetValue(id, out var existing))
        {
            Move(id, x, y, size, nowUtc);
            return existing.Rejected;
        }
        PruneStale(nowUtc, writerId);
        // Pair forming? Judge resting-palm risk from the contact
        // already down BEFORE the new one joins.
        TrackedContact? sole = _contacts.Count == 1
            ? _contacts.Values.First() : null;
        bool strongRub = sole != null
            && ((nowUtc - sole.DownUtc).TotalMilliseconds
                    >= StrongRubAfterMs
                || sole.MaxTravelDip >= StrongRubWriterTravelDip);

        bool rejected;
        if (_contacts.Count + 1 >= PalmLogic.PalmContactCount)
        {
            // Whole hand: everything becomes active, including a
            // palm that was rejected while the finger wrote.
            foreach (var c in _contacts.Values) c.Rejected = false;
            rejected = false;
        }
        else if (_contacts.Values.Any(c => !c.Rejected
                     && Distance(c.X, c.Y, x, y) <= NearDuplicateDip))
        {
            rejected = true; // blob-split of an active fingertip
        }
        else if (writerId is int writer
                 && ActiveCount == 1
                 && IsEstablished(writer, nowUtc))
        {
            rejected = true; // first contact wins
        }
        else rejected = false;

        _contacts[id] = new TrackedContact
        {
            Id = id, X = x, Y = y, Size = size, Rejected = rejected,
            DownUtc = nowUtc, LastUtc = nowUtc, StartX = x, StartY = y,
        };
        if (_contacts.Count == 2)
        {
            // Anchor the rub at pair formation: the writer's
            // current position, not where it first landed.
            _pairStarts.Clear();
            foreach (var c in _contacts.Values)
                _pairStarts[c.Id] = (c.X, c.Y);
            StrongRubRequired = strongRub;
        }
        else
        {
            _pairStarts.Clear();
            StrongRubRequired = false;
        }
        return rejected;
    }

    /// <summary>Update a contact's position. False when unknown
    /// (caller decides whether that is an id change to adopt).</summary>
    public bool Move(int id, double x, double y, double size,
                     DateTime nowUtc)
    {
        if (!_contacts.TryGetValue(id, out var c)) return false;
        c.X = x; c.Y = y; c.Size = size; c.LastUtc = nowUtc;
        c.MaxTravelDip = Math.Max(c.MaxTravelDip,
                                  Distance(c.StartX, c.StartY, x, y));
        return true;
    }

    public bool Remove(int id)
    {
        bool removed = _contacts.Remove(id);
        if (removed) RefreshPairState(DateTime.UtcNow);
        return removed;
    }

    public void Clear()
    {
        _contacts.Clear();
        _pairStarts.Clear();
        StrongRubRequired = false;
    }

    /// <summary>After a lift/prune the remaining contacts may
    /// form a fresh pair: re-anchor at their current positions
    /// (a hand already erasing stays erasing in the palm machine
    /// until every contact lifts, regardless of this).</summary>
    private void RefreshPairState(DateTime nowUtc)
    {
        _ = nowUtc;
        _pairStarts.Clear();
        StrongRubRequired = false;
        if (_contacts.Count != 2) return;
        foreach (var c in _contacts.Values)
            _pairStarts[c.Id] = (c.X, c.Y);
    }

    /// <summary>Two-contact rub gate: exactly two contacts
    /// (rejected-for-writing included), BOTH moved at least
    /// <see cref="PalmLogic.RubEachMoveDip"/> from where the pair
    /// formed, finger-like separation, same general direction.
    /// One writing finger plus a stationary ghost/resting palm
    /// can never qualify. Stale anchors re-anchor (see PalmLogic).</summary>
    public bool TwoContactRubQualified()
    {
        if (_contacts.Count != 2 || _pairStarts.Count != 2)
            return false;
        var pair = _contacts.Values.ToList();
        var a = pair[0]; var b = pair[1];
        if (!_pairStarts.TryGetValue(a.Id, out var sa)
            || !_pairStarts.TryGetValue(b.Id, out var sb))
            return false;
        double sep = Distance(a.X, a.Y, b.X, b.Y);
        if (sep < PalmLogic.RubMinSeparationDip
            || sep > PalmLogic.RubMaxSeparationDip) return false;
        double ax = a.X - sa.X, ay = a.Y - sa.Y;
        double bx = b.X - sb.X, by = b.Y - sb.Y;
        double la = Math.Sqrt(ax * ax + ay * ay);
        double lb = Math.Sqrt(bx * bx + by * by);
        bool qualified = la >= PalmLogic.RubEachMoveDip
            && lb >= PalmLogic.RubEachMoveDip
            && (ax * bx + ay * by) / (la * lb)
               >= PalmLogic.RubSameDirectionCos;
        if (!qualified
            && Math.Max(la, lb) > PalmLogic.RubReanchorDip)
        {
            _pairStarts[a.Id] = (a.X, a.Y);
            _pairStarts[b.Id] = (b.X, b.Y);
        }
        return qualified;
    }

    private static double Distance(double x1, double y1,
                                   double x2, double y2)
    {
        double dx = x2 - x1, dy = y2 - y1;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
