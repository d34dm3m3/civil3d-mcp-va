using System.Text.RegularExpressions;

namespace Civil3DMcpPlugin;

/// <summary>
/// C241 (F9, 2026-11-25): the flag placement of the original Python text layout (its placer class) with the hard rules
/// of the projects' Python flag scripts (2026-10-26): a text box may not
/// touch another flag's box or leader, a network part (pipes buffered, structure bodies), another owner's object or an
/// existing text, and a leader may not run through another flag's box; among the free candidates the soft score
/// decides: line length inside the box (network lines x 10), leader crossings x 2, leader length x 0.05, overlap with
/// placed or reserved areas x 100 + 50 x area, leaders through them x 20, outside the drawing area x 1000, plus
/// 5 x crossings with placed leaders and 0.2 x the leader's length in text heights. Candidates: the item's directions
/// (default the text to the right of the leader, a drafting rule) at 2.5-14 text heights, then all right-hand directions
/// out to 37; with no free candidate the best soft candidate (3-10 text heights) is used and reported as noFreeSpot.
///
/// Everything runs in the sheet's frame (model rotated by -rotationDeg around an origin), where the flags' boxes are axis
/// aligned. No AutoCAD types, so tools/flagplacement_check compiles this file alone and compares it with the Python
/// placement on the same cases.
///
/// C262 (2026-12-08): the box and the leader are modelled as the multileader is drawn. Before, the text point was
/// taken as the middle of the first line with half a text height of air around the text, and the leader as a straight
/// line from the arrow to the text point. A multileader's text point (MLeader.TextLocation) is the text's top corner on
/// the leader's side, the frame is drawn at the landing gap from the text, and the leader runs from the arrow to its
/// last vertex and from there along the landing (the dogleg) to the frame. Measured on 91 plotted flags (2.5 mm text):
/// the old box lay 1.9 mm too high, and searched positions that the model called free overlapped in the plot. Now:
/// a candidate is the leader's last vertex (direction and distance describe the leader line itself), the text lies
/// beyond the landing on the side the leader comes from, the box is the text's real extents (measured by the caller,
/// else estimated from the character count) grown by FrameGap, the leader is the two segments, two frames keep FlagGap
/// apart and a leader keeps LeaderGap from another flag's frame.
/// </summary>
public sealed class FlagPlacer
{
  public const double CharWidth = 0.68;     // isocp: character width / text height (0.50-0.80 per text, 0.69 on average in the plots)
  public const double LineSpacing = 1.667;  // MText line spacing / text height
  public const double NetworkWeight = 10.0; // a flag must not cover a pipe (drafting rule, 2026-10-11)

  // C262: the multileader's geometry in text heights (the plugin sets FrameGap and Dogleg from the multileader style).
  /// <summary>The frame's distance from the text = the multileader's landing gap (1.0 mm at 2.5 mm text).</summary>
  public double FrameGap { get; set; } = 0.4;
  /// <summary>The landing's length, from the leader's last vertex to the frame (2.5 mm at 2.5 mm text).</summary>
  public double Dogleg { get; set; } = 1.0;
  /// <summary>The landing's height below the text's top when the text's descent is not known (2.5-3.25 mm at 2.5 mm
  /// text, see LandingDrops).</summary>
  public double LandingDrop { get; set; } = 1.1;

  /// <summary>C262: the landing's height below the text's top (model units) for a leader from the left (ML) and from
  /// the right (MR), as addMLeader draws it in a style that attaches "bottom of top line" on the left and "underline
  /// top line" on the right (the template's Ledningsflagga). Measured on 38 drawn flags: the
  /// text height plus the descent of the text's last line (MText.Descent: 0, 0.2 h with a comma, 0.3 h with g); on the
  /// right the underline lies at least 0.2 h below the base line. Accents above the first line do not move it.</summary>
  public static (double Left, double Right) LandingDrops(double h, double descent, double underline = 0.2)
    => (h + Math.Max(0, descent), h + Math.Max(underline * h, descent));
  /// <summary>The least distance between two flags' frames.</summary>
  public double FlagGap { get; set; } = 0.4;
  /// <summary>The least distance between a leader and another flag's frame.</summary>
  public double LeaderGap { get; set; } = 0.12;

  public static readonly double[] FirstDistances = { 2.5, 3.5, 5.0, 7.0, 9.0, 11.5, 14.0 };
  public static readonly double[] WideDistances = { 2.5, 4.0, 6.0, 8.5, 11.5, 15.0, 19.0, 24.0, 30.0, 37.0 };
  public static readonly double[] SoftDistances = { 3.0, 4.5, 6.0, 8.0, 10.0 };

  public readonly record struct Pt(double X, double Y);

  public readonly record struct Box(double MinX, double MinY, double MaxX, double MaxY)
  {
    public double Area => Math.Max(0, MaxX - MinX) * Math.Max(0, MaxY - MinY);
    public bool Touches(Box o) => MinX <= o.MaxX && o.MinX <= MaxX && MinY <= o.MaxY && o.MinY <= MaxY;
    public Pt[] Corners => new[] { new Pt(MinX, MinY), new Pt(MaxX, MinY), new Pt(MaxX, MaxY), new Pt(MinX, MaxY) };
  }

  private sealed record Soft(Pt A, Pt B, double Weight, int Group, bool StartIsEnd, bool EndIsEnd, Box Bounds);

  /// <summary>A hard obstacle: points (a point, a polyline, or a closed convex polygon) grown by Radius.</summary>
  private sealed record Hard(Pt[] Points, bool Closed, double Radius, Box Bounds, string? What = null);

  /// <summary>A placed or reserved area (convex polygon) for the soft score.</summary>
  private sealed record Area(Pt[] Poly, Box Bounds);

  /// <summary>TextX/TextY: the multileader's text point (model). BoxModel: the frame's corners, LeaderModel: the arrow,
  /// the leader's last vertex and the landing's end at the frame (model).</summary>
  public sealed record Placement(double TextX, double TextY, double Score, bool Free, string Attach, double Distance, double AngleDeg,
    Pt[] BoxModel, int Candidates, Pt[] LeaderModel);

  /// <summary>A flag in the sheet frame: the frame, the text's top corner on the leader's side (MLeader.TextLocation),
  /// the leader's last vertex (where the landing starts) and the landing's end at the frame.</summary>
  public readonly record struct Layout(Box Box, Pt Text, Pt Landing, Pt FrameEnd, string Attach);

  private readonly double _ox, _oy, _cos, _sin;
  private readonly List<Soft> _soft = new();
  private readonly List<Hard> _hard = new();
  private readonly List<Area> _placed = new();          // Placerare.placerade (flags and reserved areas)
  private readonly List<Box> _flagBoxes = new();        // Fritt.rutor
  private readonly List<Pt[]> _leaders = new();         // Fritt.ledare: arrow, last vertex, landing's end
  private readonly Pt[] _drawing;                        // the drawing area in the sheet frame
  private readonly double _margin;
  private int _group;

  public double RotationDeg { get; }

  /// <param name="rotationDeg">the sheet's x axis in the model (degrees, = -twist of the viewport)</param>
  /// <param name="area">the drawing area in model coordinates (a polygon)</param>
  /// <param name="margin">the distance a box keeps from the area's edge (Placerare marginal)</param>
  public FlagPlacer(double rotationDeg, IReadOnlyList<(double X, double Y)> area, double margin, double? originX = null, double? originY = null)
  {
    if (area.Count < 3) throw new ArgumentException("the drawing area needs at least 3 points");
    RotationDeg = rotationDeg;
    _ox = originX ?? area.Average(p => p.X);
    _oy = originY ?? area.Average(p => p.Y);
    _cos = Math.Cos(rotationDeg * Math.PI / 180);
    _sin = Math.Sin(rotationDeg * Math.PI / 180);
    _drawing = area.Select(p => ToSheet(p.X, p.Y)).ToArray();
    _margin = margin;
  }

  public Pt ToSheet(double x, double y)
  {
    double dx = x - _ox, dy = y - _oy;
    return new Pt(dx * _cos + dy * _sin, -dx * _sin + dy * _cos);
  }

  public (double X, double Y) ToModel(Pt p) => (_ox + p.X * _cos - p.Y * _sin, _oy + p.X * _sin + p.Y * _cos);

  internal static Box BoundsOf(IEnumerable<Pt> pts, double grow = 0)
  {
    double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
    foreach (var p in pts) { x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); }
    return new Box(x0 - grow, y0 - grow, x1 + grow, y1 + grow);
  }

  // ---------- obstacles ----------

  /// <summary>A soft line (weight 1; networks NetworkWeight): its length inside a box and its crossings with a leader
  /// are scored. A polyline counts once per crossing leader (shapely crosses on the whole line).</summary>
  public void AddSoftLine(IReadOnlyList<(double X, double Y)> points, double weight = 1.0)
  {
    if (points.Count < 2) return;
    var g = _group++;
    var s = points.Select(p => ToSheet(p.X, p.Y)).ToArray();
    for (var i = 0; i + 1 < s.Length; i++)
    {
      if (Math.Abs(s[i].X - s[i + 1].X) < 1e-12 && Math.Abs(s[i].Y - s[i + 1].Y) < 1e-12) continue;
      _soft.Add(new Soft(s[i], s[i + 1], weight, g, i == 0, i + 2 == s.Length, BoundsOf(new[] { s[i], s[i + 1] })));
    }
  }

  /// <summary>A hard obstacle: a box may not come within radius of it (a point = a circle, a polyline = a buffered
  /// line, closed = a convex polygon, e.g. an existing text's box).</summary>
  public void AddHard(IReadOnlyList<(double X, double Y)> points, double radius, bool closed = false, string? what = null)
  {
    if (points.Count == 0) return;
    var s = points.Select(p => ToSheet(p.X, p.Y)).ToArray();
    _hard.Add(new Hard(s, closed && s.Length >= 3, Math.Max(0, radius), BoundsOf(s, Math.Max(0, radius)), what));
  }

  // ---------- C265: the obstacles as FlagSearch asks for them (no flags: the search keeps those itself) ----------

  /// <summary>The first hard obstacle the box comes too close to (its name, "an obstacle" without one), null when the
  /// box is free of them all.</summary>
  internal string? HardHit(Box box)
  {
    foreach (var hd in _hard)
      if (hd.Bounds.Touches(box) && HardDistance(hd, box) <= hd.Radius) return hd.What ?? "an obstacle";
    return null;
  }

  /// <summary>The box lies inside the drawing area, at least clearance from its edge.</summary>
  internal bool InsideBy(Box b, double clearance)
  {
    foreach (var c in b.Corners) if (!InPolygon(_drawing, c)) return false;
    for (var i = 0; i < _drawing.Length; i++)
      if (SegBox(_drawing[i], _drawing[(i + 1) % _drawing.Length], b) < clearance - 1e-12) return false;
    return true;
  }

  /// <summary>The soft lines under the box: how many (a polyline counts once) and their length inside it.</summary>
  internal (int Lines, double Length) SoftUnder(Box box)
  {
    var length = 0.0;
    HashSet<int>? groups = null;
    foreach (var s in _soft)
    {
      if (!s.Bounds.Touches(box)) continue;
      if (Clip(s.A, s.B, box) is { } r && r.T1 >= r.T0)
      {
        length += (r.T1 - r.T0) * Len(s.A, s.B);
        (groups ??= new HashSet<int>()).Add(s.Group);
      }
    }
    return (groups?.Count ?? 0, length);
  }

  /// <summary>A reserved area for the soft score (Placerare.reservera), e.g. a pipe buffered by 0.35: overlapping it
  /// costs 100 + 50 x area, a leader through it 20.</summary>
  public void Reserve(IReadOnlyList<(double X, double Y)> convexPolygon)
  {
    var s = convexPolygon.Select(p => ToSheet(p.X, p.Y)).ToArray();
    if (s.Length >= 3) _placed.Add(new Area(s, BoundsOf(s)));
  }

  /// <summary>A line buffered by radius as a convex polygon per segment (round caps, 16 points per quarter as shapely),
  /// reserved for the soft score.</summary>
  public void ReserveBuffered(IReadOnlyList<(double X, double Y)> points, double radius)
  {
    for (var i = 0; i + 1 < points.Count; i++)
    {
      var a = ToSheet(points[i].X, points[i].Y);
      var b = ToSheet(points[i + 1].X, points[i + 1].Y);
      var poly = Capsule(a, b, radius);
      _placed.Add(new Area(poly, BoundsOf(poly)));
    }
  }

  private static Pt[] Capsule(Pt a, Pt b, double r, int quad = 16)
  {
    var ang = Math.Atan2(b.Y - a.Y, b.X - a.X);
    var list = new List<Pt>();
    // around b from +90 to -90 degrees (relative to the direction), then around a from -90 to -270
    for (var k = 0; k <= 2 * quad; k++)
    {
      var t = ang + Math.PI / 2 - k * Math.PI / (2 * quad);
      list.Add(new Pt(b.X + r * Math.Cos(t), b.Y + r * Math.Sin(t)));
    }
    for (var k = 0; k <= 2 * quad; k++)
    {
      var t = ang - Math.PI / 2 - k * Math.PI / (2 * quad);
      list.Add(new Pt(a.X + r * Math.Cos(t), a.Y + r * Math.Sin(t)));
    }
    list.Reverse();   // counterclockwise
    return list.ToArray();
  }

  /// <summary>A flag whose text point is given (a hand-moved one kept, or one with a fixed position): its box and
  /// leader count as placed. size: the text's measured width and height (else estimated); attach: ML or MR when the
  /// side is known from the drawing, else the side addMLeader takes (the text after the arrow along the text
  /// direction = ML); drawnLeaders: the flag's leader lines as they are drawn (model), kept instead of the modelled
  /// one. Returns the frame's corners and the leader (arrow, last vertex, landing's end) in the model.</summary>
  public (Pt[] BoxModel, Pt[] LeaderModel, string Attach) AddPlacedFlag(double anchorX, double anchorY, double textX, double textY, string text, double h,
    (double W, double H)? size = null, string? attach = null, IReadOnlyList<IReadOnlyList<(double X, double Y)>>? drawnLeaders = null,
    (double Left, double Right)? drop = null)
  {
    var a = ToSheet(anchorX, anchorY);
    var t = ToSheet(textX, textY);
    var (w, hh) = size ?? TextSize(text, h);
    var f = FromText(a, t, w, hh, h, attach, drop);
    var drawn = drawnLeaders?.Where(l => l.Count >= 2).Select(l => l.Select(p => ToSheet(p.X, p.Y)).ToArray()).ToList();
    if (drawn is not { Count: > 0 })
    {
      Keep(f, a);
      return (ModelOf(f.Box.Corners), ModelOf(new[] { a, f.Landing, f.FrameEnd }), f.Attach);
    }
    _placed.Add(new Area(f.Box.Corners, f.Box));
    _flagBoxes.Add(f.Box);
    _leaders.AddRange(drawn);
    return (ModelOf(f.Box.Corners), ModelOf(drawn[0]), f.Attach);
  }

  /// <summary>One more leader line of a placed flag (an extra arrow, model points): the others keep clear of it.</summary>
  public void AddLeader(IReadOnlyList<(double X, double Y)> points)
  {
    if (points.Count >= 2) _leaders.Add(points.Select(p => ToSheet(p.X, p.Y)).ToArray());
  }

  private Pt[] ModelOf(IEnumerable<Pt> pts) => pts.Select(c => { var (cx, cy) = ToModel(c); return new Pt(cx, cy); }).ToArray();

  // ---------- text ----------

  private static readonly Regex Codes = new(@"\\[ACcFfHLlOoQTWpqKkSs][^;\\{}]*;|\\[LlOoKk]|[{}]", RegexOptions.Compiled);

  /// <summary>The MText's visible lines (\P and newline split, formatting codes removed).</summary>
  public static string[] Lines(string text) => text.Replace("\\P", "\n").Replace("\r\n", "\n").Split('\n').Select(l => Codes.Replace(l, "")).ToArray();

  /// <summary>Width and height of a text in model units (as the Python text size function): an estimate from the
  /// character count for when the text cannot be measured. The real width is 0.50-0.80 x h per character and the
  /// real height grows with accents and descenders (one line 1.0-1.6 x h), so the plugin measures the MText instead.</summary>
  public static (double W, double H) TextSize(string text, double h)
  {
    var lines = Lines(text);
    return (lines.Max(l => l.Length) * h * CharWidth, h + (lines.Length - 1) * h * LineSpacing);
  }

  /// <summary>The flag's frame in the sheet frame (Placerare._ruta). C262: t is the text's top corner on the leader's
  /// side (top left for ML, top right for MR), as MLeader.TextLocation; the text of width w and height hh grows down
  /// and away from the leader, and the frame lies pad (the landing gap) outside it. Before: t was taken as the middle
  /// of the first line and the air as half a text height, which put the box 0.6-0.8 text heights too high.</summary>
  public static Box FlagBox(Pt t, double w, double hh, string attach, double pad)
    => attach == "MR" ? new Box(t.X - w - pad, t.Y - hh - pad, t.X + pad, t.Y + pad) : new Box(t.X - pad, t.Y - hh - pad, t.X + w + pad, t.Y + pad);

  /// <summary>The flag whose leader ends in landing (a candidate): the landing runs Dogleg to the frame, the text
  /// starts FrameGap inside it and the landing drop above the landing. left: the text to the right of the landing (ML).
  /// drop: the landing's height below the text's top for ML and MR (LandingDrops), else LandingDrop x h.</summary>
  public Layout FromLanding(Pt landing, bool left, double w, double hh, double h, (double Left, double Right)? drop = null)
  {
    double pad = FrameGap * h, reach = (Dogleg + FrameGap) * h;
    var t = new Pt(landing.X + (left ? reach : -reach), landing.Y + (drop is { } dr ? (left ? dr.Left : dr.Right) : LandingDrop * h));
    var attach = left ? "ML" : "MR";
    return new Layout(FlagBox(t, w, hh, attach, pad), t, landing, new Pt(left ? t.X - pad : t.X + pad, landing.Y), attach);
  }

  /// <summary>The flag whose text point is given: the landing lies Dogleg + FrameGap before the text on the leader's
  /// side. The side is the one addMLeader takes (the text point at or after the arrow along the sheet's x axis = ML)
  /// unless attach says what the drawing has.</summary>
  public Layout FromText(Pt anchor, Pt t, double w, double hh, double h, string? attach = null, (double Left, double Right)? drop = null)
  {
    var left = attach == null ? t.X - anchor.X >= 0 : attach != "MR";
    double pad = FrameGap * h, reach = (Dogleg + FrameGap) * h;
    var landing = new Pt(left ? t.X - reach : t.X + reach, t.Y - (drop is { } dr ? (left ? dr.Left : dr.Right) : LandingDrop * h));
    var side = left ? "ML" : "MR";
    return new Layout(FlagBox(t, w, hh, side, pad), t, landing, new Pt(left ? t.X - pad : t.X + pad, landing.Y), side);
  }

  // ---------- geometry ----------

  /// <summary>Liang-Barsky: the parameter range of segment a-b inside the closed box, or null.</summary>
  internal static (double T0, double T1)? Clip(Pt a, Pt b, Box box)
  {
    double t0 = 0, t1 = 1, dx = b.X - a.X, dy = b.Y - a.Y;
    bool Edge(double p, double q)
    {
      if (Math.Abs(p) < 1e-15) return q >= 0;
      var r = q / p;
      if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
      else { if (r < t0) return false; if (r < t1) t1 = r; }
      return true;
    }
    if (Edge(-dx, a.X - box.MinX) && Edge(dx, box.MaxX - a.X) && Edge(-dy, a.Y - box.MinY) && Edge(dy, box.MaxY - a.Y)) return (t0, t1);
    return null;
  }

  internal static double Len(Pt a, Pt b) => Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));

  internal static double PointBox(Pt p, Box b)
  {
    var dx = Math.Max(Math.Max(b.MinX - p.X, 0), p.X - b.MaxX);
    var dy = Math.Max(Math.Max(b.MinY - p.Y, 0), p.Y - b.MaxY);
    return Math.Sqrt(dx * dx + dy * dy);
  }

  internal static double PointSeg(Pt p, Pt a, Pt b)
  {
    double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
    var t = l2 < 1e-24 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / l2, 0, 1);
    return Len(p, new Pt(a.X + t * dx, a.Y + t * dy));
  }

  internal static double SegBox(Pt a, Pt b, Box box)
  {
    if (Clip(a, b, box) != null) return 0;
    var d = Math.Min(PointBox(a, box), PointBox(b, box));
    foreach (var c in box.Corners) d = Math.Min(d, PointSeg(c, a, b));
    return d;
  }

  internal static bool InPolygon(Pt[] poly, Pt p)
  {
    var inside = false;
    for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
      if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) && p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X) inside = !inside;
    return inside;
  }

  private static double HardDistance(Hard h, Box box)
  {
    if (h.Points.Length == 1) return PointBox(h.Points[0], box);
    var d = double.MaxValue;
    var n = h.Closed ? h.Points.Length : h.Points.Length - 1;
    for (var i = 0; i < n; i++) d = Math.Min(d, SegBox(h.Points[i], h.Points[(i + 1) % h.Points.Length], box));
    if (h.Closed && d > 0 && InPolygon(h.Points, new Pt((box.MinX + box.MaxX) / 2, (box.MinY + box.MaxY) / 2))) return 0;
    return d;
  }

  /// <summary>Segments a-b and c-d cross: the leader (a-b) in its interior, the obstacle (c-d) in its interior or at
  /// an inner vertex of its polyline (shapely crosses on the whole line).</summary>
  private static bool Crosses(Pt a, Pt b, Pt c, Pt d, bool cStrict = true, bool dStrict = true)
  {
    double rx = b.X - a.X, ry = b.Y - a.Y, sx = d.X - c.X, sy = d.Y - c.Y;
    var den = rx * sy - ry * sx;
    if (Math.Abs(den) < 1e-15) return false;
    double qx = c.X - a.X, qy = c.Y - a.Y;
    var t = (qx * sy - qy * sx) / den;
    var u = (qx * ry - qy * rx) / den;
    // 1e-6 m from the ends: an anchor on the line touches it (its coordinates are rounded off the line), not a crossing
    var e = 1e-6 / Math.Max(Math.Sqrt(rx * rx + ry * ry), 1e-9);
    var f = 1e-6 / Math.Max(Math.Sqrt(sx * sx + sy * sy), 1e-9);
    if (!(t > e && t < 1 - e)) return false;
    var u0 = cStrict ? f : -f;
    var u1 = dStrict ? 1 - f : 1 + f;
    return u > u0 && u < u1;
  }

  /// <summary>Sutherland-Hodgman: the convex polygon clipped to the box.</summary>
  private static List<Pt> ClipPoly(Pt[] poly, Box b)
  {
    var list = poly.ToList();
    foreach (var (inside, cut) in new (Func<Pt, bool>, Func<Pt, Pt, Pt>)[]
    {
      (p => p.X >= b.MinX, (p, q) => new Pt(b.MinX, p.Y + (q.Y - p.Y) * (b.MinX - p.X) / (q.X - p.X))),
      (p => p.X <= b.MaxX, (p, q) => new Pt(b.MaxX, p.Y + (q.Y - p.Y) * (b.MaxX - p.X) / (q.X - p.X))),
      (p => p.Y >= b.MinY, (p, q) => new Pt(p.X + (q.X - p.X) * (b.MinY - p.Y) / (q.Y - p.Y), b.MinY)),
      (p => p.Y <= b.MaxY, (p, q) => new Pt(p.X + (q.X - p.X) * (b.MaxY - p.Y) / (q.Y - p.Y), b.MaxY)),
    })
    {
      if (list.Count == 0) break;
      var outList = new List<Pt>();
      for (var i = 0; i < list.Count; i++)
      {
        Pt cur = list[i], prev = list[(i + list.Count - 1) % list.Count];
        bool ci = inside(cur), pi = inside(prev);
        if (ci) { if (!pi) outList.Add(cut(prev, cur)); outList.Add(cur); }
        else if (pi) outList.Add(cut(prev, cur));
      }
      list = outList;
    }
    return list;
  }

  private static double PolyArea(List<Pt> p)
  {
    var a = 0.0;
    for (var i = 0; i < p.Count; i++) { var q = p[(i + 1) % p.Count]; a += p[i].X * q.Y - q.X * p[i].Y; }
    return Math.Abs(a) / 2;
  }

  /// <summary>Convex polygon and box share a point (separating axis test, closed).</summary>
  private static bool Touches(Pt[] poly, Box polyBounds, Box b)
  {
    if (!polyBounds.Touches(b)) return false;
    var corners = b.Corners;
    for (var i = 0; i < poly.Length; i++)
    {
      Pt p = poly[i], q = poly[(i + 1) % poly.Length];
      double nx = q.Y - p.Y, ny = p.X - q.X;
      var pmin = double.MaxValue; var pmax = double.MinValue;
      foreach (var v in poly) { var s = v.X * nx + v.Y * ny; pmin = Math.Min(pmin, s); pmax = Math.Max(pmax, s); }
      var bmin = double.MaxValue; var bmax = double.MinValue;
      foreach (var v in corners) { var s = v.X * nx + v.Y * ny; bmin = Math.Min(bmin, s); bmax = Math.Max(bmax, s); }
      var tol = 1e-12 * (Math.Abs(nx) + Math.Abs(ny));
      if (pmax < bmin - tol || bmax < pmin - tol) return false;
    }
    return true;
  }

  internal static bool SegTouchesPoly(Pt a, Pt b, Pt[] poly, Box bounds)
  {
    if (!BoundsOf(new[] { a, b }).Touches(bounds)) return false;
    if (InPolygon(poly, a) || InPolygon(poly, b)) return true;
    for (var i = 0; i < poly.Length; i++)
      if (SegSegTouch(a, b, poly[i], poly[(i + 1) % poly.Length])) return true;
    return false;
  }

  internal static bool SegSegTouch(Pt a, Pt b, Pt c, Pt d)
  {
    static double Cross(Pt o, Pt p, Pt q) => (p.X - o.X) * (q.Y - o.Y) - (p.Y - o.Y) * (q.X - o.X);
    double d1 = Cross(c, d, a), d2 = Cross(c, d, b), d3 = Cross(a, b, c), d4 = Cross(a, b, d);
    if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0))) return true;
    bool On(Pt o, Pt p, Pt q) => Math.Min(o.X, p.X) - 1e-12 <= q.X && q.X <= Math.Max(o.X, p.X) + 1e-12 && Math.Min(o.Y, p.Y) - 1e-12 <= q.Y && q.Y <= Math.Max(o.Y, p.Y) + 1e-12;
    return (Math.Abs(d1) < 1e-15 && On(c, d, a)) || (Math.Abs(d2) < 1e-15 && On(c, d, b)) || (Math.Abs(d3) < 1e-15 && On(a, b, c)) || (Math.Abs(d4) < 1e-15 && On(a, b, d));
  }

  /// <summary>The box lies inside the drawing area shrunk by the margin (rityta.buffer(-marginal).contains).</summary>
  private bool InsideDrawing(Box b)
  {
    foreach (var c in b.Corners) if (!InPolygon(_drawing, c)) return false;
    for (var i = 0; i < _drawing.Length; i++)
      if (SegBox(_drawing[i], _drawing[(i + 1) % _drawing.Length], b) < _margin - 1e-12) return false;
    return true;
  }

  /// <summary>Whether a point lies inside the drawing area shrunk by inset (anchors outside are not flagged).</summary>
  public bool InsideArea(double x, double y, double inset)
  {
    var p = ToSheet(x, y);
    if (!InPolygon(_drawing, p)) return false;
    for (var i = 0; i < _drawing.Length; i++)
      if (PointSeg(p, _drawing[i], _drawing[(i + 1) % _drawing.Length]) < inset) return false;
    return true;
  }

  // ---------- scoring ----------

  /// <summary>Placerare.poang: the soft score of a box and its leader (C262: the leader is the polyline arrow, last
  /// vertex, landing's end; a line counts once however many of its segments it crosses, a placed area once).</summary>
  private double Score(Box box, Pt[] leader, bool withLeader)
  {
    var p = 0.0;
    foreach (var s in _soft)
    {
      if (!s.Bounds.Touches(box)) continue;
      if (Clip(s.A, s.B, box) is { } r && r.T1 > r.T0) p += s.Weight * (r.T1 - r.T0) * Len(s.A, s.B);
    }
    if (withLeader)
    {
      var ll = 0.0;
      for (var i = 0; i + 1 < leader.Length; i++) ll += Len(leader[i], leader[i + 1]);
      if (ll > 0)
      {
        var lbounds = BoundsOf(leader);
        var crossed = new HashSet<int>();
        foreach (var s in _soft)
        {
          if (crossed.Contains(s.Group) || !s.Bounds.Touches(lbounds)) continue;
          for (var i = 0; i + 1 < leader.Length; i++)
            if (Crosses(leader[i], leader[i + 1], s.A, s.B, s.StartIsEnd, s.EndIsEnd)) { crossed.Add(s.Group); break; }
        }
        p += 2.0 * crossed.Count;
        p += 0.05 * ll;
        foreach (var a in _placed)
          for (var i = 0; i + 1 < leader.Length; i++)
            if (SegTouchesPoly(leader[i], leader[i + 1], a.Poly, a.Bounds)) { p += 20.0; break; }
      }
    }
    foreach (var a in _placed)
      if (Touches(a.Poly, a.Bounds, box)) p += 100.0 + 50.0 * PolyArea(ClipPoly(a.Poly, box));
    if (!InsideDrawing(box)) p += 1000.0;
    return p;
  }

  /// <summary>Fritt.ok: the box is free of the hard obstacles, keeps FlagGap from the other flags' boxes and LeaderGap
  /// from their leaders, and the leader keeps LeaderGap from the other flags' boxes (C262: before, touching was the
  /// only test, on a box that was not the drawn one).</summary>
  private bool Free(Box box, Pt[] leader, double h)
  {
    foreach (var hd in _hard)
      if (hd.Bounds.Touches(box) && HardDistance(hd, box) <= hd.Radius) return false;
    double fg = FlagGap * h, lg = LeaderGap * h;
    foreach (var r in _flagBoxes) if (new Box(r.MinX - fg, r.MinY - fg, r.MaxX + fg, r.MaxY + fg).Touches(box)) return false;
    foreach (var l in _leaders)
      for (var i = 0; i + 1 < l.Length; i++) if (SegBox(l[i], l[i + 1], box) <= lg) return false;
    foreach (var r in _flagBoxes)
      for (var i = 0; i + 1 < leader.Length; i++) if (SegBox(leader[i], leader[i + 1], r) <= lg) return false;
    return true;
  }

  /// <summary>The placed flags whose leader the leader crosses (a flag counts once; an inner vertex of its leader
  /// counts as on the line, its ends do not).</summary>
  private int LeaderCrossings(Pt[] leader)
  {
    var n = 0;
    foreach (var l in _leaders)
    {
      var hit = false;
      for (var i = 0; i + 1 < leader.Length && !hit; i++)
        for (var j = 0; j + 1 < l.Length && !hit; j++)
          hit = Crosses(leader[i], leader[i + 1], l[j], l[j + 1], j == 0, j + 2 == l.Length);
      if (hit) n++;
    }
    return n;
  }

  /// <summary>The right-hand directions of plan_flaggor (2, 12, ... degrees with the text to the right of the leader).</summary>
  public static double[] RightHand() => Enumerable.Range(0, 36).Select(i => 2.0 + 10 * i).Where(a => Math.Cos(a * Math.PI / 180) > 0).ToArray();

  /// <summary>Places a flag with its arrow at (x, y): the best free candidate (placera), else the best soft one
  /// (Placerare.flagga) marked not free. The box and leader are kept for the following flags.</summary>
  /// <param name="size">the text's measured width and height in model units (C262); without it the estimate of
  /// TextSize is used</param>
  /// <param name="drop">the landing's height below the text's top for ML and MR in model units (LandingDrops, C262);
  /// without it LandingDrop x h</param>
  public Placement Place(double x, double y, string text, double h, IReadOnlyList<double>? directions = null,
    IReadOnlyList<double>? first = null, IReadOnlyList<double>? wide = null, IReadOnlyList<double>? soft = null, (double W, double H)? size = null,
    (double Left, double Right)? drop = null)
  {
    var anchor = ToSheet(x, y);
    var (w, hh) = size ?? TextSize(text, h);
    var right = RightHand();
    var dirs = directions is { Count: > 0 } ? directions : right;
    var n = 0;
    foreach (var (ds, angles) in new[] { (first ?? FirstDistances, dirs), (wide ?? WideDistances, (IReadOnlyList<double>)right) })
    {
      (double P, Layout F, double D, double A)? best = null;
      foreach (var d0 in ds)
      {
        var d = d0 * h;
        foreach (var a in angles)
        {
          n++;
          double ax = d * Math.Cos(a * Math.PI / 180), ay = d * Math.Sin(a * Math.PI / 180);
          // C260 (2026-12-03): a leader pointing left gets its text to the left (MR), as the multileader is drawn; before,
          // the free placement always took the box as ML (on a test sheet a flag's box lay over two others).
          // C262 (2026-12-08): the candidate point is the leader's last vertex, not the text point. Before, the text
          // point lay at the candidate and the drawn landing 1.4 text heights before it, so the leader that was
          // scored (arrow to text point) was not the one drawn. The text point now follows from the landing, always
          // on the far side of the arrow, which is also the side addMLeader takes for it.
          var f = FromLanding(new Pt(anchor.X + ax, anchor.Y + ay), ax >= 0, w, hh, h, drop);
          var leader = new[] { anchor, f.Landing, f.FrameEnd };
          if (!Free(f.Box, leader, h)) continue;
          var p = Score(f.Box, leader, true) + 5.0 * LeaderCrossings(leader) + 0.2 * d;
          // ties: the first candidate. C262: within 1e-6 (was 1e-9): candidates at the same distance in other directions
          // often score the same, and Python's sums in model coordinates carry noise of about 1e-9
          if (best == null || p < best.Value.P - 1e-6) best = (p, f, d, a);
        }
      }
      if (best is { } b) return Result(b.F, anchor, b.P, true, b.D, b.A, n);
    }
    // no free spot: the soft placement (Placerare.flagga with the item's directions)
    (double P, Layout F, double D, double A)? s = null;
    foreach (var d0 in soft ?? SoftDistances)
    {
      var d = d0 * h;
      foreach (var a in dirs)
      {
        n++;
        double ax = d * Math.Cos(a * Math.PI / 180), ay = d * Math.Sin(a * Math.PI / 180);
        var f = FromLanding(new Pt(anchor.X + ax, anchor.Y + ay), ax >= 0, w, hh, h, drop);
        var p = Score(f.Box, new[] { anchor, f.Landing, f.FrameEnd }, true);
        if (s == null || p < s.Value.P - 1e-6) s = (p, f, d, a);
      }
    }
    var sb = s!.Value;
    return Result(sb.F, anchor, sb.P, false, sb.D, sb.A, n);
  }

  private Placement Result(Layout f, Pt anchor, double score, bool free, double d, double a, int n)
  {
    Keep(f, anchor);
    var (mx, my) = ToModel(f.Text);
    return new Placement(mx, my, score, free, f.Attach, d, a, ModelOf(f.Box.Corners), n, ModelOf(new[] { anchor, f.Landing, f.FrameEnd }));
  }

  private void Keep(Layout f, Pt anchor)
  {
    _placed.Add(new Area(f.Box.Corners, f.Box));
    _flagBoxes.Add(f.Box);
    _leaders.Add(new[] { anchor, f.Landing, f.FrameEnd });
  }
}
