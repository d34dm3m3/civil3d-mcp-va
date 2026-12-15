namespace Civil3DMcpPlugin;

using Box = FlagPlacer.Box;
using Layout = FlagPlacer.Layout;
using Pt = FlagPlacer.Pt;

/// <summary>
/// C265 (2026-12-10): the search of placeFlags with the rules of a flag review script
/// (2026-12-07), so that searched positions pass the
/// review without positions fixed by a script.
///
/// Before (C241/C262, FlagPlacer.Place): one flag at a time in the items' order, each taking its best free candidate
/// and never moved again; a leader crossing another leader cost 5 (soft), the area's edge 1000 (soft), nothing kept a
/// leader from another flag's arrow, and when the near candidates were taken the search went out to 37 text heights.
/// On five plan sheets of one project without fixed positions that gave 31 crossing leaders, 16 leaders over 45 mm, 7
/// leaders at another flag's arrow and 1 frame at the view's edge (the frames themselves were right after C262).
///
/// Now, as the review script does it: every flag gets its candidates once (leader directions every 6 degrees, 14
/// lengths from 2 to 17.2 text heights, both sides for a nearly vertical leader), tried against what does not depend
/// on other flags: the frame free of the hard obstacles and inside the area, the leader's first part not through its
/// own frame, not at another flag's arrow, across the pipes the item names (crossPipes). The cost is the leader's
/// length beyond 2.4 text heights, the text on the left of its leader, pipes crossed and followed, a structure in the
/// leader's way, lines under the frame. Between two flags the hard rules are: frames at least FlagGap apart, no
/// leader within LeaderGap of another frame, no two leaders crossing (two leaders from the same point excepted), no two
/// leaders in a straight line from the same point. The flags are placed in the items' order, then in shuffled orders
/// (seeded: the same call gives the same positions), each order improved one flag at a time; the cheapest order is
/// improved two flags at a time. A flag with no position that keeps the rules gets the one that breaks the fewest and
/// is reported with the rules it breaks.
///
/// Lengths are text heights unless a name says otherwise; everything runs in the sheet frame of the FlagPlacer.
/// No AutoCAD types (tools/flagplacement_replay and tools/flagplacement_check compile this file).
/// </summary>
internal sealed class FlagSearch
{
  internal sealed class Options
  {
    /// <summary>The longest leader (arrow to last vertex): 45 mm at 2.5 mm text.</summary>
    public double MaxLeader = 18.0;
    /// <summary>The leader's length that costs nothing (6 mm at 2.5 mm text) and the cost per text height beyond it.</summary>
    public double LengthFree = 2.4, LengthWeight = 2.25;
    /// <summary>The text on the left of its leader (MR).</summary>
    public double SidePenalty = 3.0;
    /// <summary>A leader more than 15 degrees from every direction the item gives.</summary>
    public double OffDirection = 8.0;
    /// <summary>The frame's least distance to the area's edge (hard), and the cost of a frame outside the margin.</summary>
    public double EdgeClearance = 0.5, MarginPenalty = 40.0;
    /// <summary>A leader's least distance to another flag's arrow (1.2 mm at 2.5 mm text).</summary>
    public double AnchorClearance = 0.48;
    /// <summary>The orders tried (the first is the items' order) and the seed of the shuffles.</summary>
    public int Orders = 40, Seed = 1;
    /// <summary>How many flags are placed again together around a flag that still breaks a rule (all their orders).</summary>
    public int ClusterSize = 5;
  }

  // the review's measures in text heights (mm at 2.5 mm text / 2.5)
  private const double BothSides = 1.16;      // a leader this near vertical can have its text on either side
  private const double CrossWeight = 5.0, CrossFree = 0.8;                      // a pipe crossed beyond 0.8 from the arrow
  private const double AlongWeight = 3.75, AlongDistance = 1.0, AlongPerCross = 2.8, AlongFree = 2.0, AlongFrom = 1.6;
  private const double BodyPenalty = 30.0, BodyFrom = 1.4;                      // a structure in the leader's way
  private const double SoftLine = 0.3, SoftLength = 0.75;                       // a line under the frame, and per text height of it
  private const double NearGap = 0.5, NearWeight = 5.0;                         // frames nearer than this
  private const double TightGap = 0.4, TightPenalty = 12.0;                     // a leader along another frame
  private const double JamDistance = 0.88, JamStep = 0.8, JamFree = 1.2, JamWeight = 2.0;   // leaders side by side
  private const double InLineDistance = 1.0, InLineCos = -0.9;                  // two leaders in a line from one point
  private const double OtherAnchor = 0.4;                                       // arrows nearer than this are the same point
  private const double SamePoint = 0.6, SamePointReach = 0.8;                   // two leaders from the same point may cross there
  // a crossing (or a leader at another arrow) is let through only when nothing else is left, and costs more than any
  // position that keeps the rules (the longest leader costs about 60)
  private const double RelaxPenalty = 400.0, PairBreak = 1000.0, StaticBreak = 5000.0, Unplaced = 5000.0;

  internal static readonly double[] Angles = Enumerable.Range(0, 60).Select(i => 6.0 * i).Concat(new[] { 87.0, 93.0, 267.0, 273.0 }).OrderBy(a => a).ToArray();
  internal static readonly double[] Distances = { 2.0, 2.6, 3.2, 4.0, 4.8, 5.8, 6.8, 8.0, 9.2, 10.4, 12.0, 13.6, 15.2, 17.2 };

  internal sealed record Pipe(Pt A, Pt B, string Name, Box Bounds);
  internal sealed record Body(Pt[] Poly, Box Bounds, string Name);

  /// <summary>A position of a flag: its layout, its leader lines (the first is the main one: arrow, last vertex,
  /// landing's end; then one per extra arrow), the leader's length and direction, the cost that does not depend on other
  /// flags, how many other arrows the leader passes (allowed only when nothing else is left) and the rules it breaks
  /// by itself (last resort).</summary>
  internal sealed class Cand
  {
    public Layout F;
    public Pt[][] Leaders = Array.Empty<Pt[]>();
    public double D, A, Static;
    public int AtAnchor;
    public Box Reach;
    public List<string>? Breaks;
  }

  internal sealed class Node
  {
    public int Index;
    public string Id = "";
    public Pt Anchor;
    public Pt[] Extra = Array.Empty<Pt>();
    public double W, Hh, Weight = 1.0;
    public (double Left, double Right)? Drop;
    public IReadOnlyList<double>? Directions;
    public List<Pipe> Cross = new();
    public List<string> CrossMissing = new();
    public bool Movable;
    public Cand? At;
    public List<Cand> Cands = new();
    public List<Cand>? All;
    public int Generated;
    public double Cost;
    public List<string> Breaks = new();
  }

  private readonly FlagPlacer _placer;
  private readonly double _h, _margin;
  private readonly Options _opt;
  private readonly List<Pipe> _pipes;
  private readonly List<Body> _bodies;
  private readonly List<Node> _nodes = new();
  /// <summary>For tools/flagplacement_replay: landings (sheet) to start from instead of the first greedy order.</summary>
  internal Dictionary<string, (Pt Landing, bool? Left)>? Start;
  internal bool StartOnly;

  public IReadOnlyList<Node> Nodes => _nodes;
  /// <summary>What the search did: the order that won (0 = the items' order), the orders tried, the cost.</summary>
  public int BestOrder { get; private set; }
  public int OrdersTried { get; private set; }
  public double Cost { get; private set; }
  public int PairMoves { get; private set; }
  public int ClusterMoves { get; private set; }

  /// <param name="margin">the frame's preferred distance from the area's edge (model units)</param>
  public FlagSearch(FlagPlacer placer, double h, double margin, Options options, IEnumerable<Pipe> pipes, IEnumerable<Body> bodies)
  {
    _placer = placer;
    _h = h;
    _margin = margin;
    _opt = options;
    _pipes = pipes.ToList();
    _bodies = bodies.ToList();
  }

  /// <summary>A flag to place. Sheet coordinates; w and hh the text's size, crossPipes the pipes its leader must cross.</summary>
  public Node AddMovable(string id, Pt anchor, IEnumerable<Pt> extra, double w, double hh, (double Left, double Right)? drop, double weight,
    IReadOnlyList<double>? directions, IEnumerable<string> crossPipes)
  {
    var n = new Node
    {
      Index = _nodes.Count, Id = id, Anchor = anchor, Extra = extra.ToArray(), W = w, Hh = hh, Drop = drop, Weight = weight > 0 ? weight : 1.0,
      Directions = directions, Movable = true,
    };
    foreach (var name in crossPipes)
    {
      var found = _pipes.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
      if (found.Count == 0) n.CrossMissing.Add(name); else n.Cross.AddRange(found);
    }
    _nodes.Add(n);
    return n;
  }

  /// <summary>A flag that stays where it is (hand-moved, or with a fixed position): the others keep the rules against it.</summary>
  public Node AddPlaced(string id, Pt anchor, Layout layout, IEnumerable<Pt[]> leaders, Pt[] extra)
  {
    var n = new Node { Index = _nodes.Count, Id = id, Anchor = anchor, Extra = extra, Movable = false };
    var lines = leaders.Where(l => l.Length >= 2).ToArray();
    if (lines.Length == 0) lines = new[] { new[] { anchor, layout.Landing, layout.FrameEnd } };
    n.At = new Cand { F = layout, Leaders = lines, D = FlagPlacer.Len(lines[0][0], lines[0][1]), Reach = ReachOf(layout.Box, lines) };
    _nodes.Add(n);
    return n;
  }

  private Box ReachOf(Box box, Pt[][] leaders) => FlagPlacer.BoundsOf(box.Corners.Concat(leaders.SelectMany(l => l)), 1.0 * _h);

  private Pt[][] LeadersOf(Node n, Layout f)
  {
    var lines = new Pt[1 + n.Extra.Length][];
    lines[0] = new[] { n.Anchor, f.Landing, f.FrameEnd };
    for (var i = 0; i < n.Extra.Length; i++) lines[i + 1] = new[] { n.Extra[i], f.Landing, f.FrameEnd };
    return lines;
  }

  // ---------- a candidate by itself ----------

  /// <summary>The rules a position breaks by itself (null: none). atAnchor counts the other arrows the leader passes,
  /// which is not in the list: those positions are kept for when nothing else is left.</summary>
  private List<string>? StaticBreaks(Node n, Layout f, bool all, out int atAnchor)
  {
    atAnchor = 0;
    List<string>? breaks = null;
    bool Add(string s) { (breaks ??= new List<string>()).Add(s); return !all; }
    var box = f.Box;
    if (!_placer.InsideBy(box, _opt.EdgeClearance * _h) && Add("frame at the area's edge")) return breaks;
    if (FlagPlacer.SegBox(n.Anchor, f.Landing, box) <= 1e-9 && Add("leader through its own frame")) return breaks;
    foreach (var p in n.Cross)
      if (!FlagPlacer.SegSegTouch(n.Anchor, f.Landing, p.A, p.B) && Add("leader does not cross " + p.Name)) return breaks;
    // a frame keeps from another flag's arrow what it keeps from that flag's leader (LeaderGap), also before that flag
    // has a position
    var boxClear = _placer.LeaderGap * _h + 1e-9;
    foreach (var o in _nodes)
    {
      if (ReferenceEquals(o, n)) continue;
      if (FlagPlacer.PointBox(o.Anchor, box) <= boxClear && Add($"frame on the arrow of {o.Id}")) return breaks;
      foreach (var e in o.Extra)
        if (FlagPlacer.PointBox(e, box) <= boxClear && Add($"frame on an arrow of {o.Id}")) return breaks;
      if (PassesAnchor(n.Anchor, f.Landing, o.Anchor)) atAnchor++;
    }
    if (_placer.HardHit(box) is { } what && Add("frame on " + what)) return breaks;
    return breaks;
  }

  /// <summary>The leader a-l passes the other flag's arrow o: within AnchorClearance of it, heading towards it, and o is
  /// not the same point as a. A leader from an arrow 1.0-1.2 mm from another and heading away from it is near it only
  /// at its start, which no position can change.</summary>
  private bool PassesAnchor(Pt a, Pt l, Pt o)
  {
    if (FlagPlacer.Len(o, a) <= OtherAnchor * _h || FlagPlacer.PointSeg(o, a, l) >= _opt.AnchorClearance * _h) return false;
    return (o.X - a.X) * (l.X - a.X) + (o.Y - a.Y) * (l.Y - a.Y) > 0;
  }

  /// <summary>For tools/flagplacement_replay: why the flag's candidates are left out, and how its position nearest a
  /// given landing (sheet coordinates) fares against the rules.</summary>
  internal List<string> Explain(string id, Pt? near)
  {
    var outp = new List<string>();
    var n = _nodes.FirstOrDefault(x => x.Id == id);
    if (n == null) { outp.Add($"{id}: no such flag"); return outp; }
    var all = Generate(n, true);
    var why = new Dictionary<string, int>();
    foreach (var c in all)
    {
      var k = c.Breaks is { Count: > 0 } b ? b[0].Split(" of ")[0] : c.AtAnchor > 0 ? "leader at another arrow" : "free of itself";
      why[k] = why.GetValueOrDefault(k) + 1;
    }
    outp.Add($"{id}: {all.Count} candidates: " + string.Join(", ", why.OrderByDescending(x => x.Value).Select(x => $"{x.Value} {x.Key}")));
    var at = n.At;
    if (near is { } q)
    {
      var c = all.OrderBy(x => FlagPlacer.Len(x.F.Landing, q)).First();
      var penalty = 0.0;
      var pw = new List<string>();
      foreach (var o in _nodes) if (o.At != null && !ReferenceEquals(o, n)) Pair(n, c, o, o.At, false, ref penalty, pw);
      outp.Add($"  nearest to the given landing: {FlagPlacer.Len(c.F.Landing, q) / _h:0.00} h off, d {c.D / _h:0.0} h at {c.A} deg {c.F.Attach}, static cost {c.Static:0.0}"
        + $", own breaks [{string.Join("; ", c.Breaks ?? new List<string>())}], at other arrows {c.AtAnchor}, against the others [{string.Join("; ", pw)}] + {penalty:0.0}");
      foreach (var hh in new[] { c.F.Box })
        outp.Add($"  hard hit: {_placer.HardHit(hh) ?? "none"}, inside by edge: {_placer.InsideBy(hh, _opt.EdgeClearance * _h)}");
    }
    if (at != null) outp.Add($"  placed: d {at.D / _h:0.0} h at {at.A} deg {at.F.Attach}, static cost {at.Static:0.0}, total {n.Cost:0.0}");
    // the cheapest positions that keep its own rules, and what stops each against the others where they stand
    foreach (var c in all.Where(c => c.Breaks == null).OrderBy(c => c.Static).Take(25))
    {
      var penalty = 0.0;
      var pw = new List<string>();
      foreach (var o in _nodes) if (o.At != null && !ReferenceEquals(o, n)) Pair(n, c, o, o.At, false, ref penalty, pw);
      outp.Add($"    d {c.D / _h,4:0.0} h {c.A,5:0} deg {c.F.Attach} cost {c.Static,5:0.0}{(c.AtAnchor > 0 ? " AT ARROW" : "")}: {(pw.Count == 0 ? "free" : string.Join("; ", pw.Distinct()))}");
    }
    return outp;
  }

  private static double AngleBetween(double a, double b)
  {
    var d = Math.Abs(a - b) % 360.0;
    return d > 180 ? 360 - d : d;
  }

  /// <summary>Where segments a-b and c-d meet (touching counts), null when they do not.</summary>
  private static Pt? Meet(Pt a, Pt b, Pt c, Pt d)
  {
    double rx = b.X - a.X, ry = b.Y - a.Y, sx = d.X - c.X, sy = d.Y - c.Y;
    var den = rx * sy - ry * sx;
    if (Math.Abs(den) < 1e-15) return null;
    double qx = c.X - a.X, qy = c.Y - a.Y;
    var t = (qx * sy - qy * sx) / den;
    var u = (qx * ry - qy * rx) / den;
    return t >= 0 && t <= 1 && u >= 0 && u <= 1 ? new Pt(a.X + t * rx, a.Y + t * ry) : null;
  }

  /// <summary>The length of a-b that lies within r of p0-p1 (sampled every step).</summary>
  private static double Along(Pt a, Pt b, Pt p0, Pt p1, double r, double step)
  {
    if (FlagPlacer.Clip(a, b, FlagPlacer.BoundsOf(new[] { p0, p1 }, r)) is not { } t) return 0;
    var len = FlagPlacer.Len(a, b) * (t.T1 - t.T0);
    if (len <= 0) return 0;
    var n = Math.Max(1, (int)Math.Ceiling(len / step));
    var hit = 0;
    for (var i = 0; i < n; i++)
    {
      var u = t.T0 + (t.T1 - t.T0) * (i + 0.5) / n;
      if (FlagPlacer.PointSeg(new Pt(a.X + (b.X - a.X) * u, a.Y + (b.Y - a.Y) * u), p0, p1) <= r) hit++;
    }
    return len * hit / n;
  }

  /// <summary>The cost of a position that does not depend on the other flags.</summary>
  private double StaticCost(Node n, Layout f, double d, double a)
  {
    var h = _h;
    var k = _opt.LengthWeight * n.Weight * Math.Max(0, d / h - _opt.LengthFree);
    if (f.Attach == "MR") k += _opt.SidePenalty;
    if (n.Directions is { Count: > 0 } dirs && !dirs.Any(x => AngleBetween(x, a) <= 15.0)) k += _opt.OffDirection;
    if (!_placer.InsideBy(f.Box, _margin)) k += _opt.MarginPenalty;
    // pipes the leader crosses (away from its own arrow) and pipes it runs along: hard to tell from the pipe
    var reach = FlagPlacer.BoundsOf(new[] { n.Anchor, f.Landing }, AlongDistance * h);
    var crossed = 0;
    var along = 0.0;
    foreach (var p in _pipes)
    {
      if (!p.Bounds.Touches(reach)) continue;
      if (Meet(n.Anchor, f.Landing, p.A, p.B) is { } m && FlagPlacer.Len(m, n.Anchor) > CrossFree * h) crossed++;
      if (d > AlongFrom * h) along += Along(p.A, p.B, n.Anchor, f.Landing, AlongDistance * h, 0.2 * h);
    }
    var own = n.Cross.Count;
    var extra = Math.Max(0, crossed - own);
    k += CrossWeight * extra;
    if (d > AlongFrom * h)
    {
      var l = along / h - AlongPerCross * (extra + own) - AlongFree;
      if (l > 0) k += AlongWeight * l;
    }
    // the leader through another structure than its own (the first 1.4 text heights count as its own)
    if (d > (BodyFrom + 0.04) * h)
    {
      var from = new Pt(n.Anchor.X + (f.Landing.X - n.Anchor.X) * BodyFrom * h / d, n.Anchor.Y + (f.Landing.Y - n.Anchor.Y) * BodyFrom * h / d);
      var rest = FlagPlacer.BoundsOf(new[] { from, f.Landing, f.FrameEnd });
      foreach (var b in _bodies)
        if (b.Bounds.Touches(rest) && (FlagPlacer.SegTouchesPoly(from, f.Landing, b.Poly, b.Bounds) || FlagPlacer.SegTouchesPoly(f.Landing, f.FrameEnd, b.Poly, b.Bounds)))
        {
          k += BodyPenalty;
          break;
        }
    }
    var (lines, length) = _placer.SoftUnder(f.Box);
    k += SoftLine * lines + SoftLength * length / h;
    return k;
  }

  /// <summary>The candidate with its leader's last vertex at landing (null when it breaks a rule of its own and all is false).</summary>
  private Cand? Make(Node n, Pt landing, bool left, bool all)
  {
    var f = _placer.FromLanding(landing, left, n.W, n.Hh, _h, n.Drop);
    var breaks = StaticBreaks(n, f, all, out var atAnchor);
    if (breaks != null && !all) return null;
    var lines = LeadersOf(n, f);
    var d = FlagPlacer.Len(n.Anchor, landing);
    var a = Math.Atan2(landing.Y - n.Anchor.Y, landing.X - n.Anchor.X) * 180 / Math.PI;
    if (a < 0) a += 360;
    return new Cand
    {
      F = f, Leaders = lines, D = d, A = Math.Round(a, 3), AtAnchor = atAnchor, Breaks = breaks, Reach = ReachOf(f.Box, lines),
      Static = StaticCost(n, f, d, a) + StaticBreak * (breaks?.Count ?? 0),
    };
  }

  private List<Cand> Generate(Node n, bool all)
  {
    var list = new List<Cand>();
    var h = _h;
    foreach (var a in Angles)
    {
      double c = Math.Cos(a * Math.PI / 180), s = Math.Sin(a * Math.PI / 180);
      foreach (var d0 in Distances)
      {
        if (d0 > _opt.MaxLeader + 1e-9) continue;
        var d = d0 * h;
        double ax = d * c, ay = d * s;
        var landing = new Pt(n.Anchor.X + ax, n.Anchor.Y + ay);
        // a nearly vertical leader: the text can stand on either side (the multileader takes its side from where the
        // text point lies against the arrow, and the text point lies 1.4 text heights inside the landing)
        foreach (var left in Math.Abs(ax) < BothSides * h ? new[] { true, false } : new[] { ax >= 0 })
        {
          if (!all) n.Generated++;
          var f = _placer.FromLanding(landing, left, n.W, n.Hh, h, n.Drop);
          var breaks = StaticBreaks(n, f, all, out var atAnchor);
          if (breaks != null && !all) continue;
          var lines = LeadersOf(n, f);
          list.Add(new Cand
          {
            F = f, Leaders = lines, D = d, A = a, AtAnchor = atAnchor, Breaks = breaks, Reach = ReachOf(f.Box, lines),
            Static = StaticCost(n, f, d, a) + StaticBreak * (breaks?.Count ?? 0),
          });
        }
      }
    }
    // the cheapest first; equal cost: the order they were made in (the direction, then the length)
    return list.Select((cand, i) => (cand, i)).OrderBy(t => t.cand.Static).ThenBy(t => t.i).Select(t => t.cand).ToList();
  }

  // ---------- two flags ----------

  private static double BoxGap(Box r, Box s)
  {
    var dx = Math.Max(Math.Max(r.MinX - s.MaxX, s.MinX - r.MaxX), 0.0);
    var dy = Math.Max(Math.Max(r.MinY - s.MaxY, s.MinY - r.MaxY), 0.0);
    return dx > 0 || dy > 0 ? Math.Sqrt(dx * dx + dy * dy) : -Math.Min(Math.Min(r.MaxX - s.MinX, s.MaxX - r.MinX), Math.Min(r.MaxY - s.MinY, s.MaxY - r.MinY));
  }

  private static double LeadersToBox(Pt[][] leaders, Box box)
  {
    var d = double.MaxValue;
    foreach (var l in leaders)
      for (var i = 0; i + 1 < l.Length; i++) d = Math.Min(d, FlagPlacer.SegBox(l[i], l[i + 1], box));
    return d;
  }

  /// <summary>Segments a-b and c-d cross in their interiors.</summary>
  private static bool Crosses(Pt a, Pt b, Pt c, Pt d)
  {
    static double O(Pt p, Pt q, Pt r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
    double d1 = O(c, d, a), d2 = O(c, d, b), d3 = O(a, b, c), d4 = O(a, b, d);
    return d1 * d2 < 0 && d3 * d4 < 0;
  }

  /// <summary>Two leader lines cross. Two leaders to the same point (a new valve where the old one stands) cross only
  /// on paper: not counted when the arrows lie within 0.6 text heights and the crossing within 0.8 of them.</summary>
  private bool LeadersCross(Pt[] l1, Pt[] l2)
  {
    var same = FlagPlacer.Len(l1[0], l2[0]) < SamePoint * _h;
    for (var i = 0; i + 1 < l1.Length; i++)
      for (var j = 0; j + 1 < l2.Length; j++)
      {
        // the landing two leader lines of one flag share is not a crossing
        if (!Crosses(l1[i], l1[i + 1], l2[j], l2[j + 1])) continue;
        if (same && FlagPlacer.PointSeg(l1[0], l2[j], l2[j + 1]) < SamePointReach * _h && FlagPlacer.PointSeg(l2[0], l1[i], l1[i + 1]) < SamePointReach * _h) continue;
        return true;
      }
    return false;
  }

  /// <summary>How many text heights of l1's first part run within 0.88 of l2's first part, beyond 1.2 (bundles of
  /// leaders are hard to follow).</summary>
  private double Jam(Pt[] l1, Pt[] l2)
  {
    Pt a = l1[0], b = l1[1], c = l2[0], d = l2[1];
    var near = JamDistance * _h;
    if (Math.Min(a.X, b.X) - near > Math.Max(c.X, d.X) || Math.Max(a.X, b.X) + near < Math.Min(c.X, d.X)
        || Math.Min(a.Y, b.Y) - near > Math.Max(c.Y, d.Y) || Math.Max(a.Y, b.Y) + near < Math.Min(c.Y, d.Y)) return 0;
    var len = FlagPlacer.Len(a, b);
    var n = Math.Max(2, (int)(len / (JamStep * _h)));
    var hit = 0;
    for (var i = 1; i <= n; i++)
      if (FlagPlacer.PointSeg(new Pt(a.X + (b.X - a.X) * i / n, a.Y + (b.Y - a.Y) * i / n), c, d) < near) hit++;
    return Math.Max(0, hit * len / n / _h - JamFree);
  }

  /// <summary>The rules between flag p at a and flag q at b. Returns the number of hard rules broken (stops at the
  /// first unless why is given) and adds the soft costs to penalty. relax: crossing leaders cost 60 instead.</summary>
  private int Pair(Node p, Cand a, Node q, Cand b, bool relax, ref double penalty, List<string>? why)
  {
    if (!a.Reach.Touches(b.Reach)) return 0;
    var h = _h;
    var broken = 0;
    var gap = BoxGap(a.F.Box, b.F.Box);
    if (gap <= _placer.FlagGap * h + 1e-9)
    {
      if (why == null) return 1;
      broken++;
      why.Add(gap < 0 ? $"frame on the frame of {q.Id}" : $"frame {gap / h:0.00} text heights from the frame of {q.Id}");
    }
    else if (gap < NearGap * h) penalty += NearWeight * (NearGap - gap / h);
    double mine = LeadersToBox(a.Leaders, b.F.Box), theirs = LeadersToBox(b.Leaders, a.F.Box);
    if (mine <= _placer.LeaderGap * h + 1e-9)
    {
      if (why == null) return 1;
      broken++;
      why.Add($"leader through the frame of {q.Id}");
    }
    if (theirs <= _placer.LeaderGap * h + 1e-9)
    {
      if (why == null) return 1;
      broken++;
      why.Add($"frame on the leader of {q.Id}");
    }
    if (Math.Min(mine, theirs) > _placer.LeaderGap * h + 1e-9 && Math.Min(mine, theirs) <= TightGap * h) penalty += TightPenalty;
    Pt[] l1 = a.Leaders[0], l2 = b.Leaders[0];
    if (FlagPlacer.Len(l1[0], l2[0]) < InLineDistance * h)
    {
      double v1x = l1[1].X - l1[0].X, v1y = l1[1].Y - l1[0].Y, v2x = l2[1].X - l2[0].X, v2y = l2[1].Y - l2[0].Y;
      var nn = Math.Sqrt(v1x * v1x + v1y * v1y) * Math.Sqrt(v2x * v2x + v2y * v2y);
      if (nn > 1e-12 && (v1x * v2x + v1y * v2y) / nn < InLineCos)
      {
        if (why == null) return 1;
        broken++;
        why.Add($"leader in a line with the leader of {q.Id}");
      }
    }
    var cross = false;
    foreach (var x in a.Leaders)
    {
      foreach (var y in b.Leaders)
        if (LeadersCross(x, y)) { cross = true; break; }
      if (cross) break;
    }
    if (cross)
    {
      if (relax && why == null) penalty += RelaxPenalty;
      else
      {
        if (why == null) return 1;
        broken++;
        why.Add($"leader crosses the leader of {q.Id}");
      }
    }
    penalty += JamWeight * Jam(l1, l2);
    return broken;
  }

  // ---------- placing ----------

  /// <summary>The best position of the flag against the flags that have one: null when none keeps the rules.</summary>
  private (Cand C, double Cost)? Best(Node n, bool relax)
  {
    (Cand C, double Cost)? best = null;
    foreach (var c in n.Cands)
    {
      if (best is { } b && c.Static >= b.Cost) break;
      var penalty = 0.0;
      if (c.AtAnchor > 0)
      {
        if (!relax) continue;
        penalty += RelaxPenalty * c.AtAnchor;
      }
      var ok = true;
      foreach (var q in _nodes)
      {
        if (q.At == null || ReferenceEquals(q, n)) continue;
        if (Pair(n, c, q, q.At, relax, ref penalty, null) > 0) { ok = false; break; }
      }
      if (ok && (best == null || c.Static + penalty < best.Value.Cost - 1e-9)) best = (c, c.Static + penalty);
    }
    return best;
  }

  /// <summary>No position keeps the rules: the one that breaks the fewest (a rule of its own 5000, a rule against
  /// another flag 1000).</summary>
  private (Cand C, double Cost) LastResort(Node n)
  {
    n.All ??= Generate(n, true);
    (Cand C, double Cost)? best = null;
    foreach (var c in n.All)
    {
      if (best is { } b && c.Static >= b.Cost) break;
      var penalty = RelaxPenalty * c.AtAnchor;
      var broken = 0;
      var why = new List<string>();
      foreach (var q in _nodes)
        if (q.At != null && !ReferenceEquals(q, n)) broken += Pair(n, c, q, q.At, false, ref penalty, why);
      var cost = c.Static + penalty + PairBreak * broken;
      if (best == null || cost < best.Value.Cost - 1e-9) best = (c, cost);
    }
    return best!.Value;
  }

  /// <summary>The cost of the flag where it stands against all the others that have a position (as Put would count it).</summary>
  private double CostAt(Node n, Cand c)
  {
    var penalty = RelaxPenalty * c.AtAnchor;
    var broken = 0;
    foreach (var q in _nodes)
      if (q.At != null && !ReferenceEquals(q, n)) broken += Pair(n, c, q, q.At, false, ref penalty, new List<string>());
    return c.Static + penalty + (broken > 0 || c.Breaks != null ? Unplaced + PairBreak * broken : 0);
  }

  /// <summary>While orders are tried inside a cluster: a flag with no position that keeps the rules takes its cheapest
  /// own one at the highest cost instead of searching all positions for the least bad (that order loses anyway).</summary>
  private bool _quick;

  private double Put(Node n)
  {
    var r = Best(n, false) ?? Best(n, true);
    if (r is { } ok) { n.At = ok.C; return ok.Cost; }
    if (_quick && n.Cands.Count > 0) { n.At = n.Cands[0]; return 2 * Unplaced + PairBreak * _nodes.Count; }
    var (c, cost) = LastResort(n);
    n.At = c;
    return Unplaced + cost;
  }

  /// <summary>A small generator of its own, so that the shuffles are the same on every machine and runtime.</summary>
  private sealed class Lcg
  {
    private ulong _s;
    public Lcg(int seed) => _s = (ulong)(seed + 1) * 0x9E3779B97F4A7C15UL;
    public int Next(int n)
    {
      _s = _s * 6364136223846793005UL + 1442695040888963407UL;
      return (int)((_s >> 33) % (ulong)n);
    }
  }

  public void Solve()
  {
    var movable = _nodes.Where(n => n.Movable).ToList();
    foreach (var n in movable) n.Cands = Generate(n, false);
    if (movable.Count == 0) return;
    var rnd = new Lcg(_opt.Seed);
    Cand?[]? bestAt = null;
    double[]? bestCost = null;
    var bestSum = double.MaxValue;
    var orders = Math.Max(1, _opt.Orders);
    for (var v = 0; v < orders; v++)
    {
      var order = movable.ToList();
      if (v > 0)
        for (var i = order.Count - 1; i > 0; i--)
        {
          var j = rnd.Next(i + 1);
          (order[i], order[j]) = (order[j], order[i]);
        }
      foreach (var n in movable) n.At = null;
      var cost = new double[_nodes.Count];
      if (v == 0 && Start != null)
      {
        foreach (var n in movable)
          if (Start.TryGetValue(n.Id, out var q)) n.At = Make(n, q.Landing, q.Left ?? q.Landing.X >= n.Anchor.X, true);
        foreach (var n in movable) cost[n.Index] = n.At != null ? CostAt(n, n.At) : Put(n);
        if (StartOnly)
        {
          foreach (var n in movable) n.Cost = cost[n.Index];
          Cost = movable.Sum(n => cost[n.Index]);
          Audit();
          return;
        }
      }
      else
        foreach (var n in order) cost[n.Index] = Put(n);
      for (var round = 0; round < 3; round++)   // one at a time
      {
        var changed = false;
        foreach (var n in order)
        {
          var old = n.At;
          n.At = null;
          var k = Put(n);
          if (k < cost[n.Index] - 1e-6) { cost[n.Index] = k; changed = true; }
          else n.At = old;
        }
        if (!changed) break;
      }
      var sum = movable.Sum(n => cost[n.Index]);
      OrdersTried = v + 1;
      if (sum < bestSum - 1e-6)
      {
        bestSum = sum;
        bestAt = _nodes.Select(n => n.At).ToArray();
        bestCost = cost;
        BestOrder = v;
      }
      if (v == 0 && orders > 1 && movable.Count == 1) break;
    }
    for (var i = 0; i < _nodes.Count; i++) _nodes[i].At = bestAt![i];
    var costs = bestCost!;
    // two at a time: both taken away and put back in both orders
    var far = 2 * (_opt.MaxLeader + 2.0) * _h;
    for (var round = 0; round < 3; round++)
    {
      var changed = false;
      for (var i = 0; i < movable.Count; i++)
        for (var j = i + 1; j < movable.Count; j++)
        {
          Node a = movable[i], b = movable[j];
          // two flags whose frames can never come near each other do not need each other's place
          if (FlagPlacer.Len(a.Anchor, b.Anchor) > far + a.W + b.W + a.Hh + b.Hh) continue;
          foreach (var (first, then) in new[] { (a, b), (b, a) })
          {
            Cand? oa = a.At, ob = b.At;
            a.At = null;
            b.At = null;
            var k1 = Put(first);
            var k2 = Put(then);
            if (k1 + k2 < costs[a.Index] + costs[b.Index] - 1e-6)
            {
              costs[first.Index] = k1;
              costs[then.Index] = k2;
              changed = true;
              PairMoves++;
            }
            else { a.At = oa; b.At = ob; }
          }
        }
      if (!changed) break;
    }
    Clusters(movable, costs);
    Cost = movable.Sum(n => costs[n.Index]);
    foreach (var n in movable) n.Cost = costs[n.Index];
    Audit();
  }

  /// <summary>The flags the flag breaks a rule with where they stand (empty: none), and whether it breaks one of its own.</summary>
  private (List<Node> Others, bool Own) Conflicts(Node n)
  {
    var others = new List<Node>();
    var c = n.At;
    if (c == null) return (others, true);
    var own = c.Breaks is { Count: > 0 } || c.AtAnchor > 0;
    foreach (var q in _nodes)
    {
      if (q.At == null || ReferenceEquals(q, n)) continue;
      var penalty = 0.0;
      if (Pair(n, c, q, q.At, false, ref penalty, null) > 0) others.Add(q);
    }
    return (others, own);
  }

  /// <summary>The flags that break a rule with the flag's cheapest positions (those that keep its own rules), the one
  /// that stands in the way most often first.</summary>
  private List<Node> Blockers(Node n, int take = 16)
  {
    var count = new Dictionary<Node, int>();
    foreach (var c in n.Cands.Take(take))
      foreach (var q in _nodes)
      {
        if (q.At == null || ReferenceEquals(q, n)) continue;
        var penalty = 0.0;
        if (Pair(n, c, q, q.At, false, ref penalty, null) > 0) count[q] = count.GetValueOrDefault(q) + 1;
      }
    return count.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.Index).Select(kv => kv.Key).ToList();
  }

  /// <summary>The orders a cluster is tried in: all of them up to 4 flags, else the given order and 47 shuffled ones.</summary>
  private static IEnumerable<int[]> Orders(int n, Lcg rnd)
  {
    if (n <= 4)
    {
      foreach (var p in Permutations(n)) yield return p;
      yield break;
    }
    yield return Enumerable.Range(0, n).ToArray();
    for (var v = 0; v < 47; v++)
    {
      var a = Enumerable.Range(0, n).ToArray();
      for (var i = n - 1; i > 0; i--) { var j = rnd.Next(i + 1); (a[i], a[j]) = (a[j], a[i]); }
      yield return a;
    }
  }

  private static IEnumerable<int[]> Permutations(int n)
  {
    var a = Enumerable.Range(0, n).ToArray();
    yield return (int[])a.Clone();
    // Heap's algorithm
    var c = new int[n];
    var i = 0;
    while (i < n)
    {
      if (c[i] < i)
      {
        if (i % 2 == 0) (a[0], a[i]) = (a[i], a[0]); else (a[c[i]], a[i]) = (a[i], a[c[i]]);
        yield return (int[])a.Clone();
        c[i]++;
        i = 0;
      }
      else { c[i] = 0; i++; }
    }
  }

  /// <summary>Around each flag that still breaks a rule: it, the flags it breaks a rule with and the nearest other
  /// flags (ClusterSize in all) taken away and placed again in every order, each order improved one flag at a time;
  /// the cheapest is kept when it is cheaper than before. Three rounds.</summary>
  private void Clusters(List<Node> movable, double[] costs)
  {
    var k = Math.Max(2, _opt.ClusterSize);
    var rnd = new Lcg(_opt.Seed + 7919);
    for (var round = 0; round < 3; round++)
    {
      var changed = false;
      foreach (var n in movable)
      {
        var (others, own) = Conflicts(n);
        if (others.Count == 0 && !own) continue;
        var cluster = new List<Node> { n };
        cluster.AddRange(others.Where(o => o.Movable && !cluster.Contains(o)));
        // the flags that stand where its cheapest positions would be, most often first
        foreach (var o in Blockers(n).Where(o => o.Movable && !cluster.Contains(o)))
        {
          if (cluster.Count >= k) break;
          cluster.Add(o);
        }
        foreach (var o in movable.Where(o => !cluster.Contains(o)).OrderBy(o => cluster.Min(x => FlagPlacer.Len(x.Anchor, o.Anchor))))
        {
          if (cluster.Count >= k) break;
          cluster.Add(o);
        }
        if (cluster.Count > k) cluster = cluster.Take(k).ToList();
        var old = cluster.Select(x => x.At).ToArray();
        var before = cluster.Sum(x => costs[x.Index]);
        (Cand?[] At, double[] Cost, double Sum)? best = null;
        _quick = true;
        foreach (var perm in Orders(cluster.Count, rnd))
        {
          foreach (var x in cluster) x.At = null;
          var cost = new double[cluster.Count];
          foreach (var j in perm) cost[j] = Put(cluster[j]);
          for (var j = 0; j < cluster.Count; j++)
          {
            var keep = cluster[j].At;
            cluster[j].At = null;
            var kk = Put(cluster[j]);
            if (kk < cost[j] - 1e-6) cost[j] = kk; else cluster[j].At = keep;
          }
          var sum = cost.Sum();
          if (best == null || sum < best.Value.Sum - 1e-6) best = (cluster.Select(x => x.At).ToArray(), cost, sum);
        }
        _quick = false;
        if (best is { } b && b.Sum < before - 1e-6)
        {
          for (var j = 0; j < cluster.Count; j++) { cluster[j].At = b.At[j]; costs[cluster[j].Index] = b.Cost[j]; }
          changed = true;
          ClusterMoves++;
        }
        else
          for (var j = 0; j < cluster.Count; j++) cluster[j].At = old[j];
      }
      if (!changed) break;
    }
  }

  /// <summary>The rules each searched flag breaks where it ended up (none for a flag with a free position).</summary>
  private void Audit()
  {
    foreach (var n in _nodes.Where(n => n.Movable && n.At != null))
    {
      n.Breaks.Clear();
      var c = n.At!;
      if (StaticBreaks(n, c.F, true, out var atAnchor) is { } own) n.Breaks.AddRange(own);
      if (atAnchor > 0)
        foreach (var o in _nodes)
          if (!ReferenceEquals(o, n) && PassesAnchor(n.Anchor, c.F.Landing, o.Anchor)) n.Breaks.Add($"leader at the arrow of {o.Id}");
      if (c.D > _opt.MaxLeader * _h + 1e-9) n.Breaks.Add("leader longer than the longest allowed");
      var penalty = 0.0;
      foreach (var q in _nodes)
        if (q.At != null && !ReferenceEquals(q, n)) Pair(n, c, q, q.At, false, ref penalty, n.Breaks);
    }
  }
}
