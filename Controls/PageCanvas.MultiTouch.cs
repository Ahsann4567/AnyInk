using System.Windows;
using System.Windows.Media;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

// Multitouch mode (Settings toggle, persisted). OFF: this
// partial never runs — normal single-writer + two-finger /
// palm-rub arbitration is byte-for-byte the old path.
// ON: per-contact ink. Each small finger / passive pen /
// active pen / mouse owns its own stroke; a large palm/fist
// contact (physical area 30 mm+, PalmAreaModule) erases
// while the others keep writing. Two small fingers write,
// never erase. Commits go through StrokeCompleted and the
// shared erase session (adopt-on-commit), so undo/.ink/
// autosave/export are the existing pipeline.
public sealed partial class PageCanvas
{
    private sealed class MultiContact
    {
        public required string Key;
        public MultiTouchRole Role;
        public Stroke? Stroke;
        public Point Start;
        public Point Last;
        public Point? EraseLast;
        public DateTime DownUtc;
        public double Travel;
        public readonly Queue<double> Sizes = new();
        public bool EraseArmed;
        public double Size;
        public double FirstSize;
        public double DipPerMm = PalmAreaModule.FallbackDipPerMm;
        public string ScaleSource = "";
        public bool IsPen;
        // Palm cluster (size-less board): members share an id,
        // only the leader erases, at the cluster centroid.
        public int ClusterId;
        public bool ClusterLeader;
        public Point ClusterStart;
        public double ClusterTravel;
        public readonly PalmRubTracker Rub = new();
        public bool RubLogged;
    }

    private readonly Dictionary<string, MultiContact> _multi = new();
    private readonly Dictionary<string, string> _multiAlias = new();
    private bool _multiFrameHooked;

    public bool MultiTouchActive => _multi.Count > 0;

    private bool MultiMayHandle(Point pos) =>
        MultiTouchEnabled && !PageSwapPending && !EyedropperArmed
        && Tool is ToolKind.Pen or ToolKind.Highlighter
            or ToolKind.Eraser
        && ActiveGeoTool == GeoToolKind.None
        && GeometryAllowsInkAt(pos)
        && _drag == DragMode.None;

    /// <summary>Down for one contact. True = handled here.</summary>
    private bool MultiDown(string key, Point pos, double size,
                           bool isPen, double pressure,
                           double contactWidth = 0,
                           double contactHeight = 0)
    {
        if (!MultiTouchEnabled) return false;
        if (IsUnderToolbar(pos)) return true; // toolbar wins
        _lastMultiActivityUtc = DateTime.UtcNow;
        if (!_captureWatchdog.IsEnabled) _captureWatchdog.Start();
        if (_multi.Count == 0 && !MultiMayHandle(pos)) return false;
        if (_multi.Count > 0 && Tool is not (ToolKind.Pen
                or ToolKind.Highlighter or ToolKind.Eraser))
        {
            // Tool changed mid-contact: extra contacts are
            // inert, never a competing pan/edit drag.
            _multiAlias[key] = "";
            return true;
        }
        var metrics0 = PhysicalDisplayMetrics.For(this);
        // Same fingertip, another flavour: alias, never a
        // second stroke at the same spot. Physical radius:
        // fixed DIP aliased separate palm fingers on 4K.
        foreach (var other in _multi.Values.ToList())
        {
            if (other.Key == key)
            {
                // Same id, far away: the board reused the id
                // for another finger. Commit the old stroke
                // as its own, never join the two fingers.
                if (AdaptiveBoardPolicy.IsStrokeJump(
                        pos.X - other.Last.X, pos.Y - other.Last.Y,
                        other.DipPerMm))
                {
                    MultiUp(key, other.Last, other.Size, 0.5);
                    break;
                }
                return true;
            }
            // Cross-flavour only: distinct same-flavour ids
            // are real contacts (palm fingers), never aliases.
            string flavour = key.Split(':')[0];
            string otherFlavour = other.Key.Split(':')[0];
            if (flavour != otherFlavour
                && MultiTouchModule.IsAliasMm(
                    pos.X - other.Last.X, pos.Y - other.Last.Y,
                    metrics0.DipPerMm))
            {
                _multiAlias[key] = other.Key;
                return true;
            }
        }
        if (_multi.Count >= MultiTouchModule.MaxContacts)
        {
            _multiAlias[key] = ""; // inert extra contact
            return true;
        }
        var metrics = metrics0;
        double rawSize = size <= 0 ? AdoptRawSize(pos) : 0;
        if (rawSize > 0) size = rawSize;
        // Native axes adopted when the flavour reported none
        // (stylus/mouse hardcode 0): Note-method big touch.
        if (contactWidth <= 0 && contactHeight <= 0)
            (contactWidth, contactHeight) = AdoptRawAxes(pos);
        var role = MultiTouchModule.Classify(
            isPen, size, Tool == ToolKind.Eraser,
            metrics.DipPerMm);
        // PalmFormula: WPF-path big touch (width>54 and
        // height>81 DIP) is palm at landing, whatever the
        // mm zone said; thresholds only in their own path.
        bool wpfBig = !isPen && Tool != ToolKind.Eraser
            && (PalmSvc.IsBigTouch(
                    PalmFormulaPath.Wpf, contactWidth,
                    contactHeight)
                || ContactSizeLogic.IsBigSingleContact(
                    contactWidth, contactHeight));
        if (wpfBig)
        {
            role = MultiTouchRole.PalmEraser;
            size = Math.Max(size,
                PalmSvc.EraserCursorWidth);
        }
        // Safe multitouch admission: at most two small
        // far-apart writers; a third small finger and a
        // close contact beside an established writer are
        // ignored whole (no ink, no gesture formation).
        if (role == MultiTouchRole.Writer && !isPen)
        {
            var writers = _multi.Values.Where(c =>
                c.Role == MultiTouchRole.Writer).ToList();
            double nearestMm = -1;
            bool nearestYoung = false;
            foreach (var w in writers)
            {
                double dMm = PalmAreaModule.DipToMm(
                    (pos - w.Last).Length, metrics.DipPerMm);
                if (nearestMm < 0 || dMm < nearestMm)
                {
                    nearestMm = dMm;
                    nearestYoung =
                        (DateTime.UtcNow - w.DownUtc)
                            .TotalMilliseconds
                            < MultiTouchModule.WriterLockAfterMs
                        && w.Travel
                            < MultiTouchModule.WriterLockTravelDip;
                }
            }
            var admission = PalmSvc.Admit(
                multitouchOn: true, isPen: false,
                isBigTouch: false, eraserTool: false,
                activeWriters: writers.Count,
                nearestWriterMm: nearestMm,
                nearestWriterYoung: nearestYoung);
            if (admission == PalmFormulaAdmission.Ignored)
            {
                role = MultiTouchRole.Ignored;
                DiagSvc.Log("palm-formula",
                    $"multitouch ignore {key} " +
                    $"writers={writers.Count} " +
                    $"nearestWriterMm={nearestMm:0} " +
                    $"nearestYoung={nearestYoung}");
            }
        }
        if (wpfBig)
            DiagSvc.Log("palm-formula",
                $"wpfBigTouch {key} w={contactWidth:0} " +
                $"h={contactHeight:0} eraser=90x135");
        var contact = new MultiContact
        {
            Key = key, Role = role, Start = pos, Last = pos,
            DownUtc = DateTime.UtcNow, Size = size, IsPen = isPen,
            FirstSize = size, DipPerMm = metrics.DipPerMm,
            ScaleSource = metrics.Source,
        };
        if (size > 0) contact.Sizes.Enqueue(size);
        // Eraser arbitration: a writer landing inside an
        // active palm cluster area cannot annotate (part of
        // the hand); far-apart second teacher still writes.
        if (role == MultiTouchRole.Writer
            && WriterInsideActiveCluster(pos, metrics.DipPerMm))
        {
            role = MultiTouchRole.Ignored;
            DiagSvc.Log("multitouch",
                $"writerBlockedByPalm {key} pos={pos}");
        }
        if (role == MultiTouchRole.Writer)
        {
            // Writing begins: a kept selection (pen recolour
            // context) clears so handles never ride the stroke.
            if (HasSelection) ClearSelection();
            contact.Stroke = NewStroke(pos, pressure);
        }
        _multi[key] = contact;
        WritingStarted?.Invoke(this, EventArgs.Empty);
        DiagSvc.Log("multitouch",
            $"down {key} role={role} size={size:0} " +
            $"sizeMm={PalmAreaModule.DipToMm(size, metrics.DipPerMm):0.0} " +
            $"zone={PalmAreaModule.ZoneForDip(size, metrics.DipPerMm)} " +
            $"dipPerMm={metrics.DipPerMm:0.00} " +
            $"scaleSource={metrics.Source} " +
            $"dpiScale={metrics.DpiScale:0.00} " +
            $"panelPx={metrics.PixelWidth} " +
            $"panelMm={metrics.PhysicalWidthMm} " +
            $"contacts={_multi.Count} rawSize={rawSize:0} " +
            $"palmEraseEnabled={PalmEraseEnabled}");
        if (role == MultiTouchRole.ToolEraser)
            MultiEraseStep(contact, pos, first: true);
        TryJoinPalmCluster(contact);
        TryFormPalmCluster();
        RequestMultiPaint();
        return true;
    }

    private int _nextClusterId = 1;
    // Native-layer contact sizes (trial4, Note method): the
    // board merges a palm into ONE stylus point with size=0
    // at the WPF layer, so the real width/height is read
    // below WPF (WM_TOUCH cxContact/cyContact, WM_POINTER
    // rcContact) and cached here; stylus/mouse/touch downs
    // adopt the nearest fresh axes. Width/Height are DIP;
    // a scalar-only reading stores Height=0 (unknown axis).
    private readonly List<(Point Pos, double Width,
        double Height, DateTime At)> _rawSizes = new();
    public void NoteRawContactSize(Point pos, double size) =>
        NoteRawContactAxes(pos, size, 0);
    public void NoteRawContactAxes(
        Point pos, double widthDip, double heightDip)
    {
        if (widthDip <= 0 && heightDip <= 0) return;
        var now = DateTime.UtcNow;
        _rawSizes.RemoveAll(r =>
            (now - r.At).TotalMilliseconds > 300);
        _rawSizes.Add((pos, Math.Max(0, widthDip),
                       Math.Max(0, heightDip), now));
        if (_rawSizes.Count > 32) _rawSizes.RemoveAt(0);
    }
    private (double Width, double Height) AdoptRawAxes(Point pos)
    {
        var now = DateTime.UtcNow;
        double bestW = 0, bestH = 0, bestDist = 40; // DIP
        foreach (var r in _rawSizes)
        {
            if ((now - r.At).TotalMilliseconds > 300) continue;
            double d = (r.Pos - pos).Length;
            if (d < bestDist)
            { bestDist = d; bestW = r.Width; bestH = r.Height; }
        }
        return (bestW, bestH);
    }
    private double AdoptRawSize(Point pos)
    {
        var (w, h) = AdoptRawAxes(pos);
        return Math.Max(w, h);
    }

    /// <summary>Size-less board palm: 3+ young finger contacts
    /// landing close together are one palm (tentative strokes
    /// discarded, rub proof still required before erasing).
    /// Established writers, real pens and the mouse never
    /// join; far-apart teachers never cluster.</summary>
    /// <summary>Late palm contact landing near an active
    /// cluster joins it (tentative stroke discarded) instead
    /// of writing scribble beside the duster. Far contacts
    /// (second teacher) never join.</summary>
    private void TryJoinPalmCluster(MultiContact contact)
    {
        if (contact.Role != MultiTouchRole.Writer || contact.IsPen
            || contact.Key == "mouse" || !PalmEraseEnabled
            || Tool == ToolKind.Eraser) return;
        foreach (var leader in _multi.Values.Where(c =>
                     c.ClusterId != 0 && c.ClusterLeader).ToList())
        {
            var centroid = ClusterCentroid(leader.ClusterId);
            double joinDip = PalmAreaModule.MmToDip(
                MultiTouchModule.ClusterEdgeMm, contact.DipPerMm);
            if ((contact.Last - centroid).Length > joinDip) continue;
            contact.Role = MultiTouchRole.PalmEraser;
            contact.Stroke = null; // scribble discarded
            contact.ClusterId = leader.ClusterId;
            contact.ClusterStart = leader.ClusterStart;
            contact.ClusterTravel = leader.ClusterTravel;
            contact.Size = Math.Max(contact.Size, leader.Size);
            DiagSvc.Log("multitouch",
                $"palmClusterJoin id={leader.ClusterId} " +
                $"key={contact.Key}");
            return;
        }
    }

    private void TryFormPalmCluster()
    {
        if (Tool == ToolKind.Eraser || !PalmEraseEnabled) return;
        var now = DateTime.UtcNow;
        var cand = _multi.Values.Where(c =>
            c.Role == MultiTouchRole.Writer && !c.IsPen
            && c.FirstSize <= 0
            && c.ClusterId == 0 && c.Key != "mouse"
            && c.Travel < MultiTouchModule.WriterLockTravelDip * 5
            && (now - c.DownUtc).TotalMilliseconds
                < MultiTouchModule.WriterLockAfterMs).ToList();
        if (cand.Count < MultiTouchModule.ClusterMinContacts)
            return;
        var pts = cand.Select(c => (c.Last.X, c.Last.Y)).ToList();
        var idx = MultiTouchModule.PalmClusterIndices(
            pts, cand[0].DipPerMm);
        if (idx.Length < MultiTouchModule.ClusterMinContacts)
            return;
        // Palm contacts land near-simultaneously; fingers that
        // started writing at staggered times are writers even
        // when close. 500 ms landing window.
        var downs = idx.Select(i => cand[i].DownUtc).ToList();
        if ((downs.Max() - downs.Min()).TotalMilliseconds > 500)
            return;
        int id = _nextClusterId++;
        var members = idx.Select(i => cand[i]).ToList();
        var centroid = new Point(
            members.Average(c => c.Last.X),
            members.Average(c => c.Last.Y));
        double spanDip = members.Max(c =>
            (c.Last - centroid).Length) * 2;
        foreach (var m in members)
        {
            m.Role = MultiTouchRole.PalmEraser;
            m.Stroke = null; // tentative ink discarded
            m.ClusterId = id;
            m.ClusterStart = centroid;
            m.ClusterTravel = 0;
            // Duster radius from cluster span (half, clamped
            // in PalmEraseRadiusDip via Size).
            m.Size = Math.Max(m.Size, spanDip);
        }
        members[0].ClusterLeader = true;
        members[0].Rub.Reset(centroid.X, centroid.Y, NowMs);
        members[0].RubLogged = false;
        // Nearby young writers are palm scribble: discard.
        // Established writer inside the cluster: commit its
        // ink, then inert until lift (never annotate under
        // the duster, never lose written annotation).
        double joinDip = PalmAreaModule.MmToDip(
            MultiTouchModule.ClusterEdgeMm, members[0].DipPerMm);
        foreach (var w in _multi.Values.Where(c =>
                     c.Role == MultiTouchRole.Writer
                     && c.ClusterId == 0).ToList())
        {
            if ((w.Last - centroid).Length > joinDip) continue;
            bool young = (now - w.DownUtc).TotalMilliseconds
                < MultiTouchModule.WriterLockAfterMs
                && w.Travel < MultiTouchModule.WriterLockTravelDip * 5;
            if (young) w.Stroke = null;
            else CommitMultiWriter(w);
            w.Role = MultiTouchRole.Ignored;
            DiagSvc.Log("multitouch",
                $"writerBlockedByPalm {w.Key} young={young}");
        }
        DiagSvc.Log("multitouch",
            $"palmCluster id={id} contacts={members.Count} " +
            $"spanMm={PalmAreaModule.DipToMm(spanDip, members[0].DipPerMm):0} " +
            $"sizeKnown={members.Any(m => m.FirstSize > 0)}");
    }

    private bool WriterInsideActiveCluster(Point pos,
                                           double dipPerMm)
    {
        foreach (var leader in _multi.Values.Where(c =>
                     c.ClusterId != 0 && c.ClusterLeader).ToList())
        {
            var centroid = ClusterCentroid(leader.ClusterId);
            double joinDip = PalmAreaModule.MmToDip(
                MultiTouchModule.ClusterEdgeMm, dipPerMm);
            if (TesterFixModule.WriterBlockedByEraser(
                    leader.Rub.Qualified || leader.EraseArmed,
                    (pos - centroid).Length, joinDip))
                return true;
            // Cluster formed but rub not yet proven: a new
            // contact inside it joins the palm, never writes.
            if ((pos - centroid).Length <= joinDip) return true;
        }
        return false;
    }

    private Point ClusterCentroid(int clusterId)
    {
        var members = _multi.Values
            .Where(c => c.ClusterId == clusterId).ToList();
        return members.Count == 0 ? new Point()
            : new Point(members.Average(c => c.Last.X),
                        members.Average(c => c.Last.Y));
    }

    private bool MultiMove(string key, Point pos, double size,
                           double pressure)
    {
        if (_multiAlias.TryGetValue(key, out var primary))
        {
            if (primary.Length > 0
                && _multi.TryGetValue(primary, out var aliased))
                MultiMoveContact(aliased, pos, size, pressure);
            return true;
        }
        if (!_multi.TryGetValue(key, out var contact))
            return false;
        MultiMoveContact(contact, pos, size, pressure);
        return true;
    }

    private void MultiMoveContact(MultiContact contact, Point pos,
                                  double size, double pressure)
    {
        _lastMultiActivityUtc = DateTime.UtcNow;
        var prevLast = contact.Last;
        contact.Travel += (pos - contact.Last).Length;
        contact.Last = pos;
        if (size > 0)
        {
            if (contact.FirstSize <= 0) contact.FirstSize = size;
            contact.Size = size;
            contact.Sizes.Enqueue(size);
            while (contact.Sizes.Count > 3) contact.Sizes.Dequeue();
        }
        // Palm size ramp: tentative writer upgrades, its few
        // tentative points are discarded, never committed.
        if (contact.Role == MultiTouchRole.Writer
            && contact.Sizes.Count >= 2
            && MultiTouchModule.ShouldUpgradeToPalm(
                contact.Sizes.Average(), contact.Sizes.Count,
                contact.Travel,
                (DateTime.UtcNow - contact.DownUtc)
                    .TotalMilliseconds,
                contact.DipPerMm, contact.FirstSize))
        {
            contact.Role = MultiTouchRole.PalmEraser;
            contact.Stroke = null;
            DiagSvc.Log("multitouch",
                $"upgrade {contact.Key} to palm " +
                $"avgSize={contact.Sizes.Average():0} " +
                $"avgMm={PalmAreaModule.DipToMm(contact.Sizes.Average(), contact.DipPerMm):0.0} " +
                $"firstMm={PalmAreaModule.DipToMm(contact.FirstSize, contact.DipPerMm):0.0} " +
                $"zone={PalmAreaModule.ZoneForDip(contact.Sizes.Average(), contact.DipPerMm)} " +
                $"dipPerMm={contact.DipPerMm:0.00} " +
                $"scaleSource={contact.ScaleSource}");
        }
        switch (contact.Role)
        {
            case MultiTouchRole.Writer when contact.Stroke != null:
            {
                if (IsUnderToolbar(pos)) break; // no ink under glass
                TryJoinPalmCluster(contact);
                if (contact.Role != MultiTouchRole.Writer) break;
                TryFormPalmCluster();
                if (contact.Role != MultiTouchRole.Writer) break;
                // Teleport jump = another finger under this id
                // (or alias flavour): split, never connect.
                if (contact.Stroke.Points.Count > 0
                    && AdaptiveBoardPolicy.IsStrokeJump(
                        pos.X - prevLast.X, pos.Y - prevLast.Y,
                        contact.DipPerMm))
                {
                    CommitMultiWriter(contact);
                    contact.Stroke = NewStroke(pos, pressure);
                    contact.Start = pos;
                    DiagSvc.Log("multitouch",
                        $"strokeSplitJump {contact.Key}");
                    break;
                }
                var page = ScreenToPage(pos);
                var last = contact.Stroke.Points[^1];
                if (Math.Abs(page.X - last.X)
                    + Math.Abs(page.Y - last.Y) > 0.04)
                    contact.Stroke.Points.Add(
                        new InkPoint(page.X, page.Y, pressure));
                break;
            }
            case MultiTouchRole.PalmEraser:
                if (contact.ClusterId != 0)
                {
                    // Any member's move drives the leader's
                    // erase at the centroid (leader may be the
                    // still finger while the palm rubs around
                    // it — that starved the duster on board).
                    if (!contact.ClusterLeader)
                    {
                        var lead = _multi.Values.FirstOrDefault(c =>
                            c.ClusterId == contact.ClusterId
                            && c.ClusterLeader);
                        if (lead != null)
                            MultiMoveContact(lead, lead.Last, 0, 0.5);
                        break;
                    }
                    var centroid = ClusterCentroid(contact.ClusterId);
                    contact.ClusterTravel = Math.Max(
                        contact.ClusterTravel,
                        (centroid - contact.ClusterStart).Length);
                    // Minimal rub proof (~2 mm cumulative +
                    // 1 mm displacement): instant on rub,
                    // resting palm never erases. Old gate was
                    // max(10 DIP, 6 mm) displacement = ~15 mm
                    // on 4K@300%, and back-and-forth rubs
                    // never displaced that far at all.
                    bool wasQualified = contact.Rub.Qualified;
                    if (contact.Rub.Observe(centroid.X, centroid.Y,
                            NowMs, contact.DipPerMm))
                    {
                        if (!wasQualified && !contact.RubLogged)
                        {
                            contact.RubLogged = true;
                            DiagSvc.Log("multitouch",
                                $"palmCluster id={contact.ClusterId} " +
                                $"erase latencyMs=" +
                                $"{contact.Rub.QualifiedAfterMs:0} " +
                                $"travelDip={contact.Rub.CumulativeDip:0.0}");
                            contact.EraseLast ??=
                                contact.ClusterStart;
                            MultiEraseStep(contact,
                                contact.ClusterStart, first: true);
                        }
                        contact.EraseLast ??= contact.ClusterStart;
                        if (!IsUnderToolbar(centroid))
                            MultiEraseStep(contact, centroid,
                                           first: false);
                    }
                    break;
                }
                // Rub proof (~3 mm physical): resting palm
                // never erases, rubbing palm erases at once
                // from its landing point.
                if (contact.Travel
                    >= TesterFixModule.SinglePalmRubDip(
                        contact.DipPerMm))
                {
                    if (!contact.RubLogged)
                    {
                        contact.RubLogged = true;
                        DiagSvc.Log("multitouch",
                            $"singlePalm erase {contact.Key} " +
                            $"travelDip={contact.Travel:0.0} " +
                            $"sizeMm={PalmAreaModule.DipToMm(contact.Size, contact.DipPerMm):0.0}");
                        contact.EraseLast ??= contact.Start;
                        MultiEraseStep(contact, contact.Start,
                                       first: true);
                    }
                    contact.EraseLast ??= contact.Start;
                    if (!IsUnderToolbar(pos))
                        MultiEraseStep(contact, pos, first: false);
                }
                break;
            case MultiTouchRole.ToolEraser:
                MultiEraseStep(contact, pos, first: false);
                break;
        }
        RequestMultiPaint();
    }

    private void MultiEraseStep(MultiContact contact, Point pos,
                                bool first)
    {
        if (Tool == ToolKind.Eraser
            && EraserMode == EraserMode.ClearAll)
        {
            if (first) EraseAt(pos);
            contact.EraseArmed = true;
            return;
        }
        bool largeArea = PalmAreaModule.ZoneForDip(
            contact.Size, contact.DipPerMm) == PalmAreaZone.Palm;
        bool partial = contact.Role == MultiTouchRole.PalmEraser
            || largeArea || EraserMode == EraserMode.Partial;
        double radius = contact.Role == MultiTouchRole.PalmEraser
                || largeArea
            ? MultiTouchModule.PalmEraseRadiusDip(
                  contact.Size, contact.DipPerMm)
            : EraserRadiusDip;
        // Per-contact erase path: seed the shared queue's last
        // point with THIS contact's last, so two dusters never
        // cut a capsule across to each other.
        _eraseLastScreen = first ? null : contact.EraseLast;
        _eraseLastPage = first || contact.EraseLast == null
            ? null : ScreenToPage(contact.EraseLast.Value);
        QueueErase(pos, radius, partial, newPath: first);
        contact.EraseLast = pos;
        contact.EraseArmed = true;
        _eraserPos = pos;
    }

    private bool MultiUp(string key, Point pos, double size,
                         double pressure)
    {
        if (_multiAlias.Remove(key, out var primary))
        {
            // Alias lift never ends the primary contact.
            return true;
        }
        if (!_multi.TryGetValue(key, out var contact))
            return false;
        // Lift position at the OTHER finger/centroid must not
        // add a connecting point: commit at the last real point.
        if (!AdaptiveBoardPolicy.IsStrokeJump(
                pos.X - contact.Last.X, pos.Y - contact.Last.Y,
                contact.DipPerMm))
            MultiMoveContact(contact, pos, size, pressure);
        else
            DiagSvc.Log("multitouch",
                $"liftJumpIgnored {key}");
        _multi.Remove(key);
        if (contact.ClusterLeader && contact.ClusterId != 0)
        {
            var next = _multi.Values.FirstOrDefault(
                c => c.ClusterId == contact.ClusterId);
            if (next != null)
            {
                next.ClusterLeader = true;
                next.ClusterStart = contact.ClusterStart;
                next.ClusterTravel = contact.ClusterTravel;
                next.EraseLast = contact.EraseLast;
                next.Rub.Reset(contact.ClusterStart.X,
                               contact.ClusterStart.Y, NowMs);
                if (contact.Rub.Qualified)
                    next.Rub.ForceQualify(contact.Last.X,
                        contact.Last.Y, NowMs);
                next.RubLogged = contact.RubLogged;
            }
        }
        if (contact.ClusterId != 0)
        {
            var left = _multi.Values.Where(
                c => c.ClusterId == contact.ClusterId).ToList();
            if (left.Count < MultiTouchModule.ClusterMinContacts)
                foreach (var m in left)
                {
                    // Remainder of a palm never resumes writing.
                    m.Role = MultiTouchRole.Ignored;
                    m.Stroke = null;
                }
        }
        if (contact.Role == MultiTouchRole.Writer)
            CommitMultiWriter(contact);
        if (!_multi.Values.Any(c =>
                c.Role is MultiTouchRole.PalmEraser
                    or MultiTouchRole.ToolEraser)
            && _eraseSnapshot != null)
            CommitEraseSession();
        RequestMultiPaint();
        InvalidateVisual();
        return true;
    }

    private void CommitMultiWriter(MultiContact contact)
    {
        if (contact.Stroke is not { Points.Count: > 0 } stroke)
            return;
        contact.Stroke = null;
        // Stored points = the exact live segment curve the
        // teacher saw (emitted + pending + tip), never a
        // re-smoothed version: shape cannot change on lift,
        // same rule as the single-writer path.
        if (_multiWet.TryGetValue(contact, out var wet)
            && wet.FinalSamples.Count >= 2)
        {
            var raw = stroke.Points;
            var remaining = raw.Skip(
                Math.Max(1, wet.NextSegment)).ToList();
            var tipStart = wet.FinalSamples[^1];
            var final = new List<InkPoint> { raw[0].Clone() };
            final.AddRange(wet.FinalSamples.Select(q => q.Clone()));
            final.AddRange(InkSmoothing.LiveTipSamples(
                tipStart, remaining, predicted: null));
            if (final.Count >= 2) stroke.Points = final;
        }
        else if (stroke.Points.Count > 2)
            stroke.Points = InkSmoothing.Smooth(stroke.Points);
        DiagSvc.Log("multitouch",
            $"commit {contact.Key} points={stroke.Points.Count} " +
            $"sizeMm={PalmAreaModule.DipToMm(contact.Size, contact.DipPerMm):0.0} " +
            $"contactsLeft={_multi.Count}");
        // Existing pipeline: undo/autosave/.ink/export. A palm
        // erase session still running adopts it (SetStrokes).
        StrokeCompleted?.Invoke(stroke);
    }

    /// <summary>Mode switched off / page changing: commit
    /// every live writer, close the erase session as one
    /// undo. Nothing is left hanging.</summary>
    public void EndAllMultiTouch()
    {
        if (_multi.Count == 0) { _multiAlias.Clear(); return; }
        foreach (var contact in _multi.Values.ToList())
            MultiUp(contact.Key, contact.Last, contact.Size, 0.5);
        _multiAlias.Clear();
        PaintMultiNow();
    }

    private void RequestMultiPaint()
    {
        NoteInteraction();
        if (_multiFrameHooked) return;
        _multiFrameHooked = true;
        CompositionTarget.Rendering += OnMultiFrame;
    }

    private void OnMultiFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnMultiFrame;
        _multiFrameHooked = false;
        PaintMultiNow();
    }

    // ----- Multitouch wet-ink segments (item 2) -----
    //
    // Each writer owns a wet group (retained segment visuals
    // + one persistent tip, group opacity for highlighter),
    // the same segment path as single-writer page ink and
    // the screen overlay. The old path re-smoothed and
    // re-outlined EVERY writer's whole stroke into one
    // visual every frame. Now a frame records only new
    // segments + each bounded tip; groups reconcile by
    // contact identity, so every discard path (palm cluster,
    // role change, lift) drops its ink with no extra hooks.

    private sealed class MultiWet
    {
        public readonly DrawingVisual Group = new();
        public readonly DrawingVisual Prefix = new();
        public readonly DrawingVisual Tip = new();
        public readonly WetInkSegmentStats Stats = new();
        public string Tool = "Pen";
        public bool Started;
        public bool Emitted;
        public int NextSegment = 1;
        public int RawSeen;
        public InkPoint? Anchor;
        public InkPoint? PrevCenter;
        public double AnchorArc;
        public (double X, double Y) AnchorLeft, AnchorRight;
        public readonly List<InkPoint> Pending = new();
        public readonly List<InkPoint> FinalSamples = new();
        public readonly InkSampleBuffer Buffer = new();
        public double[] ArcScratch = new double[256];
        public MultiWet()
        {
            Group.Children.Add(Prefix);
            Group.Children.Add(Tip);
        }
    }

    private readonly Dictionary<MultiContact, MultiWet>
        _multiWet = new();
    private readonly DrawingVisual _multiDusterVisual = new();
    private bool _multiDusterAdded;

    private static double MultiDist(InkPoint a, InkPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static Brush MultiLiveBrush(Stroke stroke)
    {
        var (_, r, g, b) = ExportSvc.ParseColor(stroke.Color);
        var brush = new SolidColorBrush(Color.FromArgb(
            InkSvc.SegmentBrushAlpha, r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>Frame paint: reconcile writer groups, emit
    /// new segments, redraw bounded tips + duster feedback.
    /// At most once per display frame (RequestMultiPaint).</summary>
    private void PaintMultiNow()
    {
        if (!_multiDusterAdded)
        {
            _multiVisual.Children.Add(_multiDusterVisual);
            _multiDusterAdded = true;
        }
        // Drop groups whose contact lifted / stroke discarded.
        foreach (var contact in _multiWet.Keys.ToList())
        {
            if (_multi.Values.Contains(contact)
                && contact.Role == MultiTouchRole.Writer
                && contact.Stroke != null) continue;
            var wet = _multiWet[contact];
            if (wet.Stats.HasEvidence)
                DiagSvc.Log("wetink",
                    wet.Stats.Summary("multitouch", wet.Tool));
            _multiVisual.Children.Remove(wet.Group);
            _multiWet.Remove(contact);
        }
        foreach (var contact in _multi.Values)
        {
            if (contact.Role != MultiTouchRole.Writer
                || contact.Stroke is not { Points.Count: > 0 } stroke)
                continue;
            if (!_multiWet.TryGetValue(contact, out var wet))
            {
                wet = new MultiWet();
                _multiWet[contact] = wet;
                // Duster feedback stays topmost.
                _multiVisual.Children.Insert(
                    Math.Max(0, _multiVisual.Children.Count - 1),
                    wet.Group);
            }
            ProcessMultiWet(contact, wet, stroke);
        }
        using var dc = _multiDusterVisual.RenderOpen();
        foreach (var contact in _multi.Values)
        {
            if (contact.Role == MultiTouchRole.Writer
                || !contact.EraseArmed) continue;
            // Duster feedback only while actively erasing.
            var page = ScreenToPage(contact.Last);
            double rad = (contact.Role
                    == MultiTouchRole.PalmEraser
                    || PalmAreaModule.ZoneForDip(
                           contact.Size, contact.DipPerMm)
                       == PalmAreaZone.Palm
                ? MultiTouchModule.PalmEraseRadiusDip(
                    contact.Size, contact.DipPerMm)
                : EraserRadiusDip) / Math.Max(0.05, ViewScale);
            var pen = new Pen(Brushes.Gray, 1.5 / ViewScale);
            pen.Freeze();
            dc.DrawEllipse(null, pen, page, rad, rad);
        }
    }

    private void ProcessMultiWet(
        MultiContact contact, MultiWet wet, Stroke stroke)
    {
        var pts = stroke.Points;
        if (pts.Count < wet.RawSeen)
        {
            // Points replaced under us: rebuild the group.
            wet.Prefix.Children.Clear();
            wet.Pending.Clear();
            wet.FinalSamples.Clear();
            wet.Started = false;
            wet.Emitted = false;
            wet.NextSegment = 1;
            wet.AnchorArc = 0;
        }
        if (!wet.Started)
        {
            wet.Anchor = pts[0].Clone();
            wet.Started = true;
            wet.Tool = stroke.IsHighlighterInk
                ? "Highlighter" : "Pen";
            var (a, _, _, _) =
                ExportSvc.ParseColor(stroke.Color);
            wet.Group.Opacity = InkSvc.GroupOpacity(
                stroke.IsHighlighterInk, a,
                stroke.EffectiveOpacity);
        }
        while (wet.NextSegment <= pts.Count - 2)
        {
            int i = wet.NextSegment++;
            wet.Buffer.Reset();
            InkSvc.WriteSegmentSamples(
                pts[i - 1], pts[i], pts[i + 1], isFirst: i == 1,
                wet.Buffer);
            for (int j = 0; j < wet.Buffer.Count; j++)
            {
                var sample = wet.Buffer[j].ToPoint();
                wet.Pending.Add(sample);
                wet.FinalSamples.Add(sample);
            }
        }
        var tail = pts.Count >= 2
            ? ScreenLiveInkLogic.TailSamples(
                wet.Pending.Count > 0 ? wet.Pending[^1]
                                      : wet.Anchor!,
                pts[^1])
            : new List<InkPoint>();
        if (wet.ArcScratch.Length < wet.Pending.Count)
            Array.Resize(ref wet.ArcScratch,
                Math.Max(wet.Pending.Count,
                         wet.ArcScratch.Length * 2));
        double pendingArc = 0;
        var prev = wet.Anchor!;
        for (int i = 0; i < wet.Pending.Count; i++)
        {
            pendingArc += MultiDist(prev, wet.Pending[i]);
            wet.ArcScratch[i] = pendingArc;
            prev = wet.Pending[i];
        }
        double tailArc = 0;
        foreach (var t in tail)
        {
            tailArc += MultiDist(prev, t);
            prev = t;
        }
        double totalArc = wet.AnchorArc + pendingArc + tailArc;
        int emit = InkSvc.EmitCount(
            new ArraySegment<double>(
                wet.ArcScratch, 0, wet.Pending.Count),
            pendingArc + tailArc,
            InkSvc.HoldbackArc(
                stroke.Width, stroke.Profile,
                stroke.PressureSensitive),
            InkSvc.MinBatchArc(
                stroke.IsHighlighterInk),
            maxPending: 240);
        if (emit > 0) EmitMultiChunk(wet, stroke, emit, totalArc);
        DrawMultiTip(wet, stroke, tail, totalArc);
        wet.RawSeen = pts.Count;
    }

    private void EmitMultiChunk(MultiWet wet, Stroke stroke,
                                int emit, double totalArc)
    {
        var centers = new List<InkPoint>(emit + 3);
        if (wet.PrevCenter != null) centers.Add(wet.PrevCenter);
        int anchorIdx = centers.Count;
        centers.Add(wet.Anchor!);
        for (int i = 0; i < emit; i++) centers.Add(wet.Pending[i]);
        InkPoint? lookahead =
            emit < wet.Pending.Count ? wet.Pending[emit] : null;
        if (lookahead != null) centers.Add(lookahead);
        double prevDist = wet.PrevCenter != null
            ? MultiDist(wet.PrevCenter, wet.Anchor!) : 0;
        var sections = InkGeometry.Sections(
            centers, stroke.Width, stroke.Profile,
            Math.Max(0, wet.AnchorArc - prevDist), totalArc,
            stroke.PressureSensitive);
        int endIdx = anchorIdx + emit;
        int geoEnd = lookahead != null ? endIdx + 1 : endIdx;
        var lefts = new List<(double X, double Y)>();
        var rights = new List<(double X, double Y)>();
        for (int i = anchorIdx; i <= geoEnd; i++)
        {
            lefts.Add(sections[i].Left);
            rights.Add(sections[i].Right);
        }
        if (wet.Emitted)
        {
            lefts[0] = wet.AnchorLeft;
            rights[0] = wet.AnchorRight;
        }
        var brush = MultiLiveBrush(stroke);
        wet.Stats.RecordSegment(
            InkSvc.BoundsOf(lefts, rights)
                .Scaled(ViewScale),
            ActualWidth, ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawGeometry(brush, null,
                ExportSvc.SmoothOpenRibbonGeometry(
                    lefts, rights));
            if (!wet.Emitted)
            {
                double r = sections[anchorIdx].HalfWidth;
                dc.DrawEllipse(brush, null,
                    new Point(wet.Anchor!.X, wet.Anchor.Y), r, r);
            }
        }
        wet.Prefix.Children.Add(visual);
        if (wet.Prefix.Children.Count >
            InkSvc.MaxSegmentVisuals)
        {
            var baked = new DrawingVisual();
            using (var dc = baked.RenderOpen())
                foreach (DrawingVisual child in wet.Prefix.Children)
                    dc.DrawDrawing(child.Drawing);
            wet.Prefix.Children.Clear();
            wet.Prefix.Children.Add(baked);
        }
        wet.PrevCenter = emit >= 2
            ? wet.Pending[emit - 2] : wet.Anchor;
        wet.Anchor = wet.Pending[emit - 1];
        wet.AnchorArc += wet.ArcScratch[emit - 1];
        wet.AnchorLeft = sections[endIdx].Left;
        wet.AnchorRight = sections[endIdx].Right;
        wet.Pending.RemoveRange(0, emit);
        wet.Emitted = true;
    }

    private void DrawMultiTip(MultiWet wet, Stroke stroke,
                              List<InkPoint> tail, double totalArc)
    {
        using var dc = wet.Tip.RenderOpen();
        if (stroke.Points.Count == 1 && wet.Pending.Count == 0
            && tail.Count == 0 && !wet.Emitted)
        {
            var pt = stroke.Points[0];
            double r = stroke.PressureSensitive
                ? InkGeometry.HalfWidth(
                    stroke.Width, pt.P, stroke.Profile)
                : Math.Max(0.5, stroke.Width / 2);
            wet.Stats.RecordTip(
                new WetInkSegmentLogic.SegmentRect(
                    (pt.X - r) * ViewScale, (pt.Y - r) * ViewScale,
                    r * 2 * ViewScale, r * 2 * ViewScale),
                ActualWidth, ActualHeight);
            dc.DrawEllipse(MultiLiveBrush(stroke), null,
                           new Point(pt.X, pt.Y), r, r);
            return;
        }
        var centers = new List<InkPoint>(
            wet.Pending.Count + tail.Count + 2);
        if (wet.PrevCenter != null) centers.Add(wet.PrevCenter);
        int anchorIdx = centers.Count;
        centers.Add(wet.Anchor!);
        centers.AddRange(wet.Pending);
        centers.AddRange(tail);
        if (centers.Count < 2) return;
        double prevDist = wet.PrevCenter != null
            ? MultiDist(wet.PrevCenter, wet.Anchor!) : 0;
        var sections = InkGeometry.Sections(
            centers, stroke.Width, stroke.Profile,
            Math.Max(0, wet.AnchorArc - prevDist), totalArc,
            stroke.PressureSensitive);
        var lefts = new List<(double X, double Y)>();
        var rights = new List<(double X, double Y)>();
        for (int i = anchorIdx; i < centers.Count; i++)
        {
            lefts.Add(sections[i].Left);
            rights.Add(sections[i].Right);
        }
        if (wet.Emitted)
        {
            lefts[0] = wet.AnchorLeft;
            rights[0] = wet.AnchorRight;
        }
        var brush = MultiLiveBrush(stroke);
        wet.Stats.RecordTip(
            InkSvc.BoundsOf(lefts, rights)
                .Scaled(ViewScale),
            ActualWidth, ActualHeight);
        dc.DrawGeometry(brush, null,
            ExportSvc.SmoothOpenRibbonGeometry(lefts, rights));
        if (!wet.Emitted)
        {
            double r = sections[anchorIdx].HalfWidth;
            dc.DrawEllipse(brush, null,
                new Point(wet.Anchor!.X, wet.Anchor.Y), r, r);
        }
        var end = centers[^1];
        double endR = sections[^1].HalfWidth;
        dc.DrawEllipse(brush, null,
            new Point(end.X, end.Y), endR, endR);
    }
}
