using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

/// <summary>
/// C265 (2026-12-10): what placeFlags reads from the drawing, as plain data. Split from PlaceFlagsCommands so that the
/// placement run (FlagRun) can be replayed outside Civil 3D on a scene written with placeFlags {sceneFile}
/// (tools/flagplacement_replay): the search's rules are tried and regression-tested on real sheets without a drawing.
/// All lengths are model units unless a name says PerH (text heights). No AutoCAD types.
/// </summary>
public sealed class FlagScene
{
  /// <summary>A pipe with what its style draws in plan: Inner and Outer are the part's diameters, InsideWalls and
  /// OutsideWalls whether the style shows the walls, WallSizeType UsePartDimensions | UserDefinedWallSize with the
  /// style's own StyleInner/StyleOuter in WallSizeUnits.</summary>
  public sealed record ScenePipe(string Name, string Network, (double X, double Y) A, (double X, double Y) B, double Inner, double Outer,
    bool InsideWalls, bool OutsideWalls, string? WallSizeType, string? WallSizeUnits, double StyleInner, double StyleOuter, string? Style);

  /// <summary>A structure style's plan symbol: View UseOuterPartBoundary | UserDefinedPart, the block with its extents
  /// in block units [minX, minY, maxX, maxY], Round when its outline is a circle, SizeType (UseAbsoluteUnits: Size in
  /// model units) and the block scales.</summary>
  public sealed record SceneSymbol(bool Visible, string? View, string? Block, double[]? BlockExtents, string? SizeType, double Size, double ScaleX, double ScaleY,
    bool Round = false);

  /// <summary>A structure: Radius is the circle the placement used before C265 (half the inner diameter, at least
  /// 0.1), Inline a break point, valve or other part on the line (PipeNetworkGeometry.InlineFamilies), Rotation in
  /// radians, Shape the part's bounding shape with its outer diameter or width and its length.</summary>
  public sealed record SceneStructure(string Name, string Network, string Family, double X, double Y, double Radius, bool Inline, double Rotation,
    string? Shape, double Outer, double Length, string? Style, SceneSymbol? Symbol);

  /// <summary>A hard obstacle as read: a point, a polyline or a closed convex polygon, grown by R.</summary>
  public sealed record SceneHard(List<(double X, double Y)> Pts, double R, bool Closed, string What);

  /// <summary>CrossPipes: the pipes the leader must cross (a flag for several pipes side by side); Weight: how much
  /// the leader's length counts for this flag (1: as the others).</summary>
  public sealed record SceneItem(string Id, double X, double Y, string Text, List<(double X, double Y)> Extra, List<double>? Directions,
    (double X, double Y)? Fixed, List<string> CrossPipes, double Weight = 1.0);

  /// <summary>A hand-moved flag that stays: its arrow, text point, the text it shows after the run, its side and its
  /// leader lines as drawn.</summary>
  public sealed record SceneManual(string Id, double ArrowX, double ArrowY, double TextX, double TextY, string Shown, string Attach,
    List<List<(double X, double Y)>> Leaders);

  public int Version { get; set; } = 1;
  public string? Layout { get; set; }
  public string IdPrefix { get; set; } = "";
  /// <summary>The sheet's x axis in the model, degrees (= -twist of the viewport).</summary>
  public double Rotation { get; set; }
  public List<(double X, double Y)> Area { get; set; } = new();
  public double? Scale { get; set; }
  /// <summary>The text height in model units.</summary>
  public double H { get; set; }
  public double Margin { get; set; }
  public double Inset { get; set; }
  public double GapPerH { get; set; } = 0.4;
  public double DoglegPerH { get; set; } = 1.0;
  public string? Style { get; set; }
  public string? LeftAttach { get; set; }
  public string? RightAttach { get; set; }
  /// <summary>The clearances the caller gave (obstacles.*), model units; a key that is missing takes its default.</summary>
  public Dictionary<string, double> Clear { get; set; } = new(StringComparer.Ordinal);
  /// <summary>The search options the caller gave (search.*); a key that is missing takes its default.</summary>
  public Dictionary<string, double> Search { get; set; } = new(StringComparer.Ordinal);
  public List<ScenePipe> Pipes { get; set; } = new();
  public List<SceneStructure> Structures { get; set; } = new();
  public List<List<(double X, double Y)>> Soft { get; set; } = new();
  public List<SceneHard> Hard { get; set; } = new();
  /// <summary>The texts' measured width, height and descent of the last line, by their MText contents.</summary>
  public Dictionary<string, (double W, double H, double Descent)> Sizes { get; set; } = new(StringComparer.Ordinal);
  public List<SceneItem> Items { get; set; } = new();
  public List<SceneManual> Manuals { get; set; } = new();

  /// <summary>A text as MText contents (new lines as \P), the key of Sizes.</summary>
  public static string Contents(string text) => text.Replace("\r\n", "\\P").Replace("\n", "\\P");

  // ---------- JSON ----------

  private static JsonArray P((double X, double Y) p) => new(p.X, p.Y);
  private static JsonArray L(IEnumerable<(double X, double Y)> pts) => new(pts.Select(p => (JsonNode?)P(p)).ToArray());
  private static (double X, double Y) Pt(JsonNode? n) => (n![0]!.GetValue<double>(), n[1]!.GetValue<double>());
  private static List<(double X, double Y)> Pts(JsonNode? n) => n is JsonArray a ? a.Select(Pt).ToList() : new();
  private static double D(JsonNode? n, double fallback = 0) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : fallback;
  private static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
  private static bool B(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
  private static JsonObject Map(Dictionary<string, double> d)
  {
    var o = new JsonObject();
    foreach (var kv in d) o[kv.Key] = kv.Value;
    return o;
  }

  public JsonObject ToJson()
  {
    var sizes = new JsonObject();
    foreach (var kv in Sizes) sizes[kv.Key] = new JsonArray(kv.Value.W, kv.Value.H, double.IsFinite(kv.Value.Descent) ? kv.Value.Descent : null);
    return new JsonObject
    {
      ["version"] = Version, ["layout"] = Layout, ["idPrefix"] = IdPrefix, ["rotation"] = Rotation, ["area"] = L(Area), ["scale"] = Scale, ["h"] = H,
      ["margin"] = Margin, ["inset"] = Inset, ["gapPerH"] = GapPerH, ["doglegPerH"] = DoglegPerH, ["style"] = Style, ["leftAttach"] = LeftAttach,
      ["rightAttach"] = RightAttach, ["clear"] = Map(Clear), ["search"] = Map(Search),
      ["pipes"] = new JsonArray(Pipes.Select(p => (JsonNode?)new JsonObject
      {
        ["name"] = p.Name, ["network"] = p.Network, ["a"] = P(p.A), ["b"] = P(p.B), ["inner"] = p.Inner, ["outer"] = p.Outer, ["insideWalls"] = p.InsideWalls,
        ["outsideWalls"] = p.OutsideWalls, ["wallSizeType"] = p.WallSizeType, ["wallSizeUnits"] = p.WallSizeUnits, ["styleInner"] = p.StyleInner,
        ["styleOuter"] = p.StyleOuter, ["style"] = p.Style,
      }).ToArray()),
      ["structures"] = new JsonArray(Structures.Select(s => (JsonNode?)new JsonObject
      {
        ["name"] = s.Name, ["network"] = s.Network, ["family"] = s.Family, ["x"] = s.X, ["y"] = s.Y, ["radius"] = s.Radius, ["inline"] = s.Inline,
        ["rotation"] = s.Rotation, ["shape"] = s.Shape, ["outer"] = s.Outer, ["length"] = s.Length, ["style"] = s.Style,
        ["symbol"] = s.Symbol is { } y ? new JsonObject
        {
          ["visible"] = y.Visible, ["view"] = y.View, ["block"] = y.Block,
          ["blockExtents"] = y.BlockExtents is { } e ? new JsonArray(e.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()) : null,
          ["sizeType"] = y.SizeType, ["size"] = y.Size, ["scaleX"] = y.ScaleX, ["scaleY"] = y.ScaleY, ["round"] = y.Round,
        } : null,
      }).ToArray()),
      ["soft"] = new JsonArray(Soft.Select(l => (JsonNode?)L(l)).ToArray()),
      ["hard"] = new JsonArray(Hard.Select(x => (JsonNode?)new JsonObject { ["pts"] = L(x.Pts), ["r"] = x.R, ["closed"] = x.Closed, ["what"] = x.What }).ToArray()),
      ["sizes"] = sizes,
      ["items"] = new JsonArray(Items.Select(i => (JsonNode?)new JsonObject
      {
        ["id"] = i.Id, ["x"] = i.X, ["y"] = i.Y, ["text"] = i.Text, ["extra"] = L(i.Extra),
        ["directions"] = i.Directions is { } d ? new JsonArray(d.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()) : null,
        ["fixed"] = i.Fixed is { } f ? P(f) : null,
        ["crossPipes"] = new JsonArray(i.CrossPipes.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()), ["weight"] = i.Weight,
      }).ToArray()),
      ["manuals"] = new JsonArray(Manuals.Select(m => (JsonNode?)new JsonObject
      {
        ["id"] = m.Id, ["arrow"] = new JsonArray(m.ArrowX, m.ArrowY), ["text"] = new JsonArray(m.TextX, m.TextY), ["shown"] = m.Shown, ["attach"] = m.Attach,
        ["leaders"] = new JsonArray(m.Leaders.Select(l => (JsonNode?)L(l)).ToArray()),
      }).ToArray()),
    };
  }

  public static FlagScene FromJson(JsonObject o)
  {
    var s = new FlagScene
    {
      Version = (int)D(o["version"], 1), Layout = S(o["layout"]), IdPrefix = S(o["idPrefix"]) ?? "", Rotation = D(o["rotation"]), Area = Pts(o["area"]),
      Scale = o["scale"] is JsonValue ? D(o["scale"]) : null, H = D(o["h"]), Margin = D(o["margin"]), Inset = D(o["inset"]), GapPerH = D(o["gapPerH"], 0.4),
      DoglegPerH = D(o["doglegPerH"], 1.0), Style = S(o["style"]), LeftAttach = S(o["leftAttach"]), RightAttach = S(o["rightAttach"]),
    };
    foreach (var kv in o["clear"] as JsonObject ?? new JsonObject()) s.Clear[kv.Key] = D(kv.Value);
    foreach (var kv in o["search"] as JsonObject ?? new JsonObject()) s.Search[kv.Key] = D(kv.Value);
    foreach (var p in o["pipes"] as JsonArray ?? new JsonArray())
      s.Pipes.Add(new ScenePipe(S(p!["name"]) ?? "", S(p["network"]) ?? "", Pt(p["a"]), Pt(p["b"]), D(p["inner"]), D(p["outer"]), B(p["insideWalls"]), B(p["outsideWalls"]),
        S(p["wallSizeType"]), S(p["wallSizeUnits"]), D(p["styleInner"]), D(p["styleOuter"]), S(p["style"])));
    foreach (var t in o["structures"] as JsonArray ?? new JsonArray())
    {
      var y = t!["symbol"] as JsonObject;
      s.Structures.Add(new SceneStructure(S(t["name"]) ?? "", S(t["network"]) ?? "", S(t["family"]) ?? "", D(t["x"]), D(t["y"]), D(t["radius"]), B(t["inline"]), D(t["rotation"]),
        S(t["shape"]), D(t["outer"]), D(t["length"]), S(t["style"]),
        y == null ? null : new SceneSymbol(B(y["visible"]), S(y["view"]), S(y["block"]), (y["blockExtents"] as JsonArray)?.Select(v => D(v)).ToArray(), S(y["sizeType"]),
          D(y["size"]), D(y["scaleX"], 1), D(y["scaleY"], 1), B(y["round"]))));
    }
    foreach (var l in o["soft"] as JsonArray ?? new JsonArray()) s.Soft.Add(Pts(l));
    foreach (var x in o["hard"] as JsonArray ?? new JsonArray()) s.Hard.Add(new SceneHard(Pts(x!["pts"]), D(x["r"]), B(x["closed"]), S(x["what"]) ?? ""));
    foreach (var kv in o["sizes"] as JsonObject ?? new JsonObject())
      if (kv.Value is JsonArray a && a.Count >= 2) s.Sizes[kv.Key] = (D(a[0]), D(a[1]), a.Count > 2 && a[2] is JsonValue ? D(a[2]) : double.NaN);
    foreach (var i in o["items"] as JsonArray ?? new JsonArray())
      s.Items.Add(new SceneItem(S(i!["id"]) ?? "", D(i["x"]), D(i["y"]), S(i["text"]) ?? "", Pts(i["extra"]), (i["directions"] as JsonArray)?.Select(v => D(v)).ToList(),
        i["fixed"] is JsonArray f ? Pt(f) : null, (i["crossPipes"] as JsonArray)?.Select(v => S(v) ?? "").Where(v => v.Length > 0).ToList() ?? new List<string>(),
        D(i["weight"], 1.0)));
    foreach (var m in o["manuals"] as JsonArray ?? new JsonArray())
    {
      var a = Pt(m!["arrow"]);
      var t = Pt(m["text"]);
      s.Manuals.Add(new SceneManual(S(m["id"]) ?? "", a.X, a.Y, t.X, t.Y, S(m["shown"]) ?? "", S(m["attach"]) ?? "ML",
        (m["leaders"] as JsonArray)?.Select(Pts).ToList() ?? new List<List<(double X, double Y)>>()));
    }
    return s;
  }
}

/// <summary>
/// C265: the placement run of placeFlags on a FlagScene, so that the command and tools/flagplacement_replay run the
/// same code. Run: the obstacles as they are drawn (a pipe with the walls its style shows, a structure as its plan
/// symbol, the parts on the line too), the hand-moved flags and the fixed ones as they stand, the others placed by
/// FlagSearch (FlagPlacementSearch.cs). RunLegacy (search.legacy): the run before C265, moved here from
/// PlaceFlagsCommands unchanged: a pipe as its centre line, a structure as a circle of its inner diameter, one flag at a
/// time in the items' order (FlagPlacer.Place).
/// </summary>
public static class FlagRun
{
  /// <summary>Kind: manual (hand-moved, kept), fixed (the caller's text point), placed (searched), outside (the
  /// anchor lies outside the area, not flagged). Box: the frame's corners, Leader: arrow, last vertex, landing's end
  /// (model).</summary>
  public sealed record FlagResult(string Id, string Kind, double AnchorX, double AnchorY, double TextX, double TextY, bool Free, double Score, string Attach,
    double Distance, double AngleDeg, int Candidates, FlagPlacer.Pt[] Box, FlagPlacer.Pt[] Leader, bool Measured, List<string>? Breaks = null);

  /// <summary>Search: what the search did (orders, cost, the measures used), null for the run before C265
  /// (search.legacy); Notes: what the caller should know (a crossPipes name that no pipe has).</summary>
  public sealed record Result(List<FlagResult> Flags, FlagPlacer Placer, bool LandingMeasured, Dictionary<string, object?>? Search = null, List<string>? Notes = null);

  /// <summary>The clearances of placeFlags {obstacles} that the run uses (model units; missing: the default in text heights).</summary>
  public static readonly string[] ClearKeys = { "clearance", "structureClearance", "textClearance", "reserve", "flagClearance", "leaderClearance", "paperClearance" };

  /// <summary>The options of placeFlags {search} with their defaults (lengths in text heights; given by the caller in
  /// model units).</summary>
  public static readonly IReadOnlyDictionary<string, double> SearchDefaults = new Dictionary<string, double>(StringComparer.Ordinal)
  {
    ["legacy"] = 0, ["orders"] = 40, ["seed"] = 1, ["maxLeader"] = 18.0, ["lengthFree"] = 2.4, ["lengthWeight"] = 2.25, ["sidePenalty"] = 3.0, ["offDirection"] = 8.0,
    ["edgeClearance"] = 0.5, ["marginPenalty"] = 40.0, ["anchorClearance"] = 0.48, ["clusterSize"] = 6,
  };

  /// <summary>The search options that are lengths: the default is in text heights, a given value in model units.</summary>
  public static readonly string[] SearchLengths = { "maxLeader", "lengthFree", "edgeClearance", "anchorClearance" };

  private const string BottomOfTop = "AttachmentBottomOfTop";          // TextAttachmentType, "bottom of top line"
  private const string BottomOfTopLine = "AttachmentBottomOfTopLine";  // "underline top line"

  public static Result Run(FlagScene s) => s.Search.TryGetValue("legacy", out var legacy) && legacy != 0 ? RunLegacy(s) : RunSearch(s);

  /// <summary>For tools/flagplacement_replay: the search's own account of a flag (FlagSearch.Explain), after the run.
  /// near: a landing (model) to test.</summary>
  internal static List<string> Explain(FlagScene s, string id, (double X, double Y)? near)
  {
    _explain = (id, near, new List<string>());
    try { RunSearch(s); return _explain.Value.Out; }
    finally { _explain = null; }
  }

  [ThreadStatic] private static (string Id, (double X, double Y)? Near, List<string> Out)? _explain;

  /// <summary>For tools/flagplacement_replay: landings (model) the search starts from; only: audit them, no search.</summary>
#pragma warning disable CS0649 // set only by tools/flagplacement_replay
  [ThreadStatic] internal static (Dictionary<string, (double X, double Y, bool? Left)> Landings, bool Only)? StartFrom;
#pragma warning restore CS0649

  /// <summary>Half the width a pipe is drawn with in plan (model units): the widest of the walls its style shows, 0
  /// for a pipe drawn as its centre line alone.</summary>
  internal static double WallHalf(FlagScene.ScenePipe p, double? scale)
  {
    double Width(bool shown, double part, double style)
    {
      if (!shown) return 0;
      if (p.WallSizeType != "UserDefinedWallSize") return part;
      return p.WallSizeUnits switch
      {
        "UseAbsoluteUnits" => style,
        "UseDrawingScale" => scale is double sc ? style * sc / 1000.0 : part,
        _ => part,
      };
    }
    return Math.Max(0, Math.Max(Width(p.InsideWalls, p.Inner, p.StyleInner), Width(p.OutsideWalls, p.Outer, p.StyleOuter))) / 2;
  }

  /// <summary>A structure's body in plan as its style draws it (a model polygon), null when nothing is drawn.</summary>
  internal static List<(double X, double Y)>? BodyOf(FlagScene.SceneStructure t, double? scale)
  {
    List<(double X, double Y)> Circle(double r, int n = 24)
    {
      // around the circle, not inside it
      var rr = r / Math.Cos(Math.PI / n);
      return Enumerable.Range(0, n).Select(i => (t.X + rr * Math.Cos(2 * Math.PI * i / n), t.Y + rr * Math.Sin(2 * Math.PI * i / n))).ToList();
    }
    List<(double X, double Y)> Rect(double x0, double y0, double x1, double y1)
    {
      double c = Math.Cos(t.Rotation), s = Math.Sin(t.Rotation);
      return new[] { (x0, y0), (x1, y0), (x1, y1), (x0, y1) }.Select(q => (t.X + q.Item1 * c - q.Item2 * s, t.Y + q.Item1 * s + q.Item2 * c)).ToList();
    }
    var y = t.Symbol;
    if (y == null) return t.Inline ? null : Circle(t.Radius);
    if (!y.Visible) return null;
    if (y.View == "UserDefinedPart" && y.BlockExtents is { Length: 4 } e)
    {
      // Size is the drawn height of the symbol (the block's y extent), not a scale factor. Measured on plotted
      // sheets 2026-12-10 (C265): block _TB 0.6 high with Size 0.6 drawn 0.6 m, _RB 0.3
      // high with Size 0.2 drawn 0.2 m, _NB 1.0 high with Size 1.2 drawn 1.2 m, _DB 1.2 x 0.6 with Size 0.4 drawn
      // 0.8 x 0.4 m; a valve block (a line 1.2 high) with Size 0.3 is 0.3 m long (C202).
      double ht = e[3] - e[1], unit = ht > 1e-9 ? ht : e[2] - e[0];
      double? size = y.SizeType switch
      {
        "UseAbsoluteUnits" => y.Size,
        "UseDrawingScale" => scale is double sc ? y.Size * sc / 1000.0 : null,
        _ => null,
      };
      double? k = y.SizeType == "UseFixedScale" ? 1.0 : size is double z && unit > 1e-9 ? z / unit : null;
      if (k is double f && f > 0)
      {
        double fx = f * (y.SizeType == "UseFixedScale" ? y.ScaleX : 1.0), fy = f * (y.SizeType == "UseFixedScale" ? y.ScaleY : 1.0);
        if (y.Round) return Circle(Math.Max(Math.Max(Math.Abs(e[0]), Math.Abs(e[2])) * fx, Math.Max(Math.Abs(e[1]), Math.Abs(e[3])) * fy));
        return Rect(e[0] * fx, e[1] * fy, e[2] * fx, e[3] * fy);
      }
    }
    if (y.View == "UseOuterPartBoundary" && t.Shape == "Box" && t.Outer > 0 && t.Length > 0) return Rect(-t.Length / 2, -t.Outer / 2, t.Length / 2, t.Outer / 2);
    if (y.View == "UseOuterPartBoundary" && t.Outer > 0) return Circle(t.Outer / 2);
    return Circle(t.Radius);
  }

  private static Result RunSearch(FlagScene s)
  {
    var h = s.H;
    double C(string key, double perH) => s.Clear.TryGetValue(key, out var v) ? v : perH * h;
    double O(string key) => s.Search.TryGetValue(key, out var v) ? (SearchLengths.Contains(key) ? v / h : v) : SearchDefaults[key];
    var placer = new FlagPlacer(s.Rotation, s.Area, s.Margin)
    {
      FrameGap = s.GapPerH, Dogleg = s.DoglegPerH, FlagGap = Math.Max(0, C("flagClearance", 0.4)) / h, LeaderGap = Math.Max(0, C("leaderClearance", 0.12)) / h,
    };
    (double W, double H) SizeOf(string text) => s.Sizes.TryGetValue(FlagScene.Contents(text), out var sz) ? (sz.W, sz.H) : FlagPlacer.TextSize(text, h);
    bool Measured(string text) => s.Sizes.ContainsKey(FlagScene.Contents(text));
    double? DropFor(string? attach, (double Left, double Right) d) => attach switch
    {
      BottomOfTop => d.Left,
      BottomOfTopLine => d.Right,
      _ => null,
    };
    (double Left, double Right)? DropOf(string text)
    {
      if (!s.Sizes.TryGetValue(FlagScene.Contents(text), out var sz) || double.IsNaN(sz.Descent)) return null;
      var d = FlagPlacer.LandingDrops(h, sz.Descent);
      var fallback = placer.LandingDrop * h;
      return (DropFor(s.LeftAttach, d) ?? fallback, DropFor(s.RightAttach, d) ?? fallback);
    }
    var landingMeasured = DropFor(s.LeftAttach, (0, 0)) != null && DropFor(s.RightAttach, (0, 0)) != null;
    FlagPlacer.Pt Sheet((double X, double Y) q) => placer.ToSheet(q.X, q.Y);
    FlagPlacer.Pt[] Model(IEnumerable<FlagPlacer.Pt> pts) => pts.Select(q => { var (x, y) = placer.ToModel(q); return new FlagPlacer.Pt(x, y); }).ToArray();

    // the obstacles as they are drawn
    var pipes = new List<FlagSearch.Pipe>();
    var bodies = new List<FlagSearch.Body>();
    foreach (var p in s.Pipes)
    {
      placer.AddHard(new[] { p.A, p.B }, WallHalf(p, s.Scale) + C("clearance", 0.15), what: "pipe " + p.Name);
      FlagPlacer.Pt a = Sheet(p.A), b = Sheet(p.B);
      pipes.Add(new FlagSearch.Pipe(a, b, p.Name, FlagPlacer.BoundsOf(new[] { a, b })));
    }
    foreach (var t in s.Structures)
    {
      if (BodyOf(t, s.Scale) is not { } poly) continue;
      placer.AddHard(poly, C("structureClearance", 0.1), closed: true, what: "structure " + t.Name);
      var sp = poly.Select(Sheet).ToArray();
      bodies.Add(new FlagSearch.Body(sp, FlagPlacer.BoundsOf(sp), t.Name));
    }
    foreach (var pts in s.Soft) placer.AddSoftLine(pts);
    foreach (var x in s.Hard) placer.AddHard(x.Pts, x.R, x.Closed, x.What);

    var options = new FlagSearch.Options
    {
      MaxLeader = O("maxLeader"), LengthFree = O("lengthFree"), LengthWeight = O("lengthWeight"), SidePenalty = O("sidePenalty"), OffDirection = O("offDirection"),
      EdgeClearance = O("edgeClearance"), MarginPenalty = O("marginPenalty"), AnchorClearance = O("anchorClearance"), Orders = (int)Math.Round(O("orders")),
      Seed = (int)Math.Round(O("seed")), ClusterSize = Math.Clamp((int)Math.Round(O("clusterSize")), 2, 8),
    };
    var search = new FlagSearch(placer, h, s.Margin, options, pipes, bodies);
    var manual = s.Manuals.GroupBy(m => m.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    var nodes = new Dictionary<string, (FlagSearch.Node? Node, string Kind)>(StringComparer.Ordinal);
    var notes = new List<string>();
    foreach (var it in s.Items)
    {
      if (manual.TryGetValue(it.Id, out var m))
      {
        // a hand-moved flag stays where the user put it: the text it shows after the run, on the side it has, its leaders as drawn
        var a = placer.ToSheet(m.ArrowX, m.ArrowY);
        var (w, hh) = SizeOf(m.Shown);
        var f = placer.FromText(a, placer.ToSheet(m.TextX, m.TextY), w, hh, h, m.Attach, DropOf(m.Shown));
        nodes[it.Id] = (search.AddPlaced(it.Id, a, f, m.Leaders.Where(l => l.Count >= 2).Select(l => l.Select(Sheet).ToArray()), Array.Empty<FlagPlacer.Pt>()), "manual");
      }
      else if (it.Fixed is { } fx)
      {
        var a = placer.ToSheet(it.X, it.Y);
        var (w, hh) = SizeOf(it.Text);
        var f = placer.FromText(a, placer.ToSheet(fx.X, fx.Y), w, hh, h, null, DropOf(it.Text));
        var extra = it.Extra.Select(Sheet).ToArray();
        var lines = new[] { new[] { a, f.Landing, f.FrameEnd } }.Concat(extra.Select(q => new[] { q, f.Landing, f.FrameEnd }));
        nodes[it.Id] = (search.AddPlaced(it.Id, a, f, lines, extra), "fixed");
      }
      else if (!placer.InsideArea(it.X, it.Y, s.Inset)) nodes[it.Id] = (null, "outside");
      else
      {
        var (w, hh) = SizeOf(it.Text);
        var n = search.AddMovable(it.Id, placer.ToSheet(it.X, it.Y), it.Extra.Select(Sheet), w, hh, DropOf(it.Text), it.Weight, it.Directions, it.CrossPipes);
        if (n.CrossMissing.Count > 0) notes.Add($"{it.Id}: crossPipes names no pipe that was read: {string.Join(", ", n.CrossMissing)}");
        nodes[it.Id] = (n, "placed");
      }
    }
    if (StartFrom is { } st)
    {
      search.Start = st.Landings.ToDictionary(kv => kv.Key, kv => (placer.ToSheet(kv.Value.X, kv.Value.Y), kv.Value.Left), StringComparer.Ordinal);
      search.StartOnly = st.Only;
    }
    search.Solve();
    if (_explain is { } ex) ex.Out.AddRange(search.Explain(ex.Id, ex.Near is { } nm ? placer.ToSheet(nm.X, nm.Y) : null));

    var flags = new List<FlagResult>();
    foreach (var it in s.Items)
    {
      var (n, kind) = nodes[it.Id];
      if (n?.At is not { } c)
      {
        flags.Add(new FlagResult(it.Id, "outside", it.X, it.Y, 0, 0, false, 0, "", 0, 0, 0, Array.Empty<FlagPlacer.Pt>(), Array.Empty<FlagPlacer.Pt>(), false));
        continue;
      }
      var box = Model(c.F.Box.Corners);
      var leader = Model(c.Leaders[0]);
      if (kind == "manual")
      {
        var m = manual[it.Id];
        flags.Add(new FlagResult(it.Id, kind, m.ArrowX, m.ArrowY, m.TextX, m.TextY, false, 0, c.F.Attach, 0, 0, 0, box, leader, Measured(m.Shown)));
      }
      else if (kind == "fixed")
        flags.Add(new FlagResult(it.Id, kind, it.X, it.Y, it.Fixed!.Value.X, it.Fixed.Value.Y, false, 0, c.F.Attach, 0, 0, 0, box, leader, Measured(it.Text)));
      else
      {
        var (tx, ty) = placer.ToModel(c.F.Text);
        flags.Add(new FlagResult(it.Id, kind, it.X, it.Y, tx, ty, n.Breaks.Count == 0, n.Cost, c.F.Attach, c.D, c.A, n.Generated, box, leader, Measured(it.Text),
          n.Breaks.Count > 0 ? n.Breaks.ToList() : null));
      }
    }
    var used = new Dictionary<string, object?>
    {
      ["orders"] = search.OrdersTried, ["bestOrder"] = search.BestOrder, ["pairMoves"] = search.PairMoves, ["clusterMoves"] = search.ClusterMoves, ["cost"] = Math.Round(search.Cost, 2), ["seed"] = options.Seed,
      ["maxLeader"] = Math.Round(options.MaxLeader * h, 4), ["lengthFree"] = Math.Round(options.LengthFree * h, 4), ["lengthWeight"] = options.LengthWeight,
      ["sidePenalty"] = options.SidePenalty, ["offDirection"] = options.OffDirection, ["edgeClearance"] = Math.Round(options.EdgeClearance * h, 4),
      ["marginPenalty"] = options.MarginPenalty, ["anchorClearance"] = Math.Round(options.AnchorClearance * h, 4),
      ["bodies"] = bodies.Count, ["pipesWithWalls"] = s.Pipes.Count(p => WallHalf(p, s.Scale) > 0),
    };
    return new Result(flags, placer, landingMeasured, used, notes);
  }

  private static Result RunLegacy(FlagScene s)
  {
    var h = s.H;
    double C(string key, double perH) => s.Clear.TryGetValue(key, out var v) ? v : perH * h;
    // C262: the frame and the landing as addMLeader draws them (from the multileader style), and the least distances
    // between two flags' frames and between a leader and another flag's frame
    var placer = new FlagPlacer(s.Rotation, s.Area, s.Margin)
    {
      FrameGap = s.GapPerH, Dogleg = s.DoglegPerH, FlagGap = Math.Max(0, C("flagClearance", 0.4)) / h, LeaderGap = Math.Max(0, C("leaderClearance", 0.12)) / h,
    };
    (double W, double H)? SizeOf(string? text) => text != null && s.Sizes.TryGetValue(FlagScene.Contents(text), out var sz) ? (sz.W, sz.H) : null;
    // C262: the landing's height below the text's top by the style's attachment (measured for "bottom of top line" and
    // "underline top line", the template's Ledningsflagga); another attachment or an unmeasured text: LandingDrop x h
    double? DropFor(string? attach, (double Left, double Right) d) => attach switch
    {
      BottomOfTop => d.Left,
      BottomOfTopLine => d.Right,
      _ => null,
    };
    (double Left, double Right)? DropOf(string? text)
    {
      if (text == null || !s.Sizes.TryGetValue(FlagScene.Contents(text), out var sz) || double.IsNaN(sz.Descent)) return null;
      var d = FlagPlacer.LandingDrops(h, sz.Descent);
      var fallback = placer.LandingDrop * h;
      return (DropFor(s.LeftAttach, d) ?? fallback, DropFor(s.RightAttach, d) ?? fallback);
    }
    var landingMeasured = DropFor(s.LeftAttach, (0, 0)) != null && DropFor(s.RightAttach, (0, 0)) != null;

    foreach (var p in s.Pipes)
    {
      var pts = new[] { p.A, p.B };
      placer.AddSoftLine(pts, FlagPlacer.NetworkWeight);
      placer.ReserveBuffered(pts, C("reserve", 0.35));
      placer.AddHard(pts, C("clearance", 0.15));
    }
    foreach (var t in s.Structures.Where(t => !t.Inline)) placer.AddHard(new[] { (t.X, t.Y) }, t.Radius + C("structureClearance", 0.1));
    foreach (var pts in s.Soft) placer.AddSoftLine(pts);
    foreach (var x in s.Hard) placer.AddHard(x.Pts, x.R, x.Closed);

    var manual = s.Manuals.GroupBy(m => m.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    // hand-moved flags first: they stay where the user put them and the others keep clear of them
    var manualOut = new Dictionary<string, FlagResult>(StringComparer.Ordinal);
    foreach (var it in s.Items)
      if (manual.TryGetValue(it.Id, out var m))
      {
        // C262: the text it shows after this run, on the side it has in the drawing, with its leaders as drawn
        var r = placer.AddPlacedFlag(m.ArrowX, m.ArrowY, m.TextX, m.TextY, m.Shown, h, SizeOf(m.Shown), m.Attach, m.Leaders, DropOf(m.Shown));
        manualOut[it.Id] = new FlagResult(it.Id, "manual", m.ArrowX, m.ArrowY, m.TextX, m.TextY, false, 0, r.Attach, 0, 0, 0, r.BoxModel, r.LeaderModel, SizeOf(m.Shown) != null);
      }
    var fixedOut = new Dictionary<string, FlagResult>(StringComparer.Ordinal);
    foreach (var it in s.Items.Where(i => i.Fixed != null && !manual.ContainsKey(i.Id)))
    {
      var f = placer.AddPlacedFlag(it.X, it.Y, it.Fixed!.Value.X, it.Fixed.Value.Y, it.Text, h, SizeOf(it.Text), drop: DropOf(it.Text));
      foreach (var q in it.Extra) placer.AddLeader(new[] { q, (f.LeaderModel[1].X, f.LeaderModel[1].Y), (f.LeaderModel[2].X, f.LeaderModel[2].Y) });
      fixedOut[it.Id] = new FlagResult(it.Id, "fixed", it.X, it.Y, it.Fixed.Value.X, it.Fixed.Value.Y, false, 0, f.Attach, 0, 0, 0, f.BoxModel, f.LeaderModel, SizeOf(it.Text) != null);
    }

    var flags = new List<FlagResult>();
    foreach (var it in s.Items)
    {
      if (manualOut.TryGetValue(it.Id, out var mo)) { flags.Add(mo); continue; }
      if (fixedOut.TryGetValue(it.Id, out var fo)) { flags.Add(fo); continue; }
      if (!placer.InsideArea(it.X, it.Y, s.Inset))
      {
        flags.Add(new FlagResult(it.Id, "outside", it.X, it.Y, 0, 0, false, 0, "", 0, 0, 0, Array.Empty<FlagPlacer.Pt>(), Array.Empty<FlagPlacer.Pt>(), false));
        continue;
      }
      var p = placer.Place(it.X, it.Y, it.Text, h, it.Directions, size: SizeOf(it.Text), drop: DropOf(it.Text));
      foreach (var q in it.Extra) placer.AddLeader(new[] { q, (p.LeaderModel[1].X, p.LeaderModel[1].Y), (p.LeaderModel[2].X, p.LeaderModel[2].Y) });
      flags.Add(new FlagResult(it.Id, "placed", it.X, it.Y, p.TextX, p.TextY, p.Free, p.Score, p.Attach, p.Distance, p.AngleDeg, p.Candidates, p.BoxModel, p.LeaderModel,
        SizeOf(it.Text) != null));
    }
    return new Result(flags, placer, landingMeasured);
  }

  /// <summary>The run's flags as placeFlags answers them (placed, manual, noFreeSpot, skippedOutside), for the replay.</summary>
  public static JsonObject ToJson(Result r)
  {
    static JsonArray Pts(FlagPlacer.Pt[] pts) => new(pts.Select(q => (JsonNode?)new JsonArray(Math.Round(q.X, 4), Math.Round(q.Y, 4))).ToArray());
    var placed = new JsonArray();
    var manual = new JsonArray();
    var noFree = new JsonArray();
    var outside = new JsonArray();
    foreach (var f in r.Flags)
      switch (f.Kind)
      {
        case "manual":
          manual.Add(new JsonObject
          {
            ["id"] = f.Id, ["text"] = new JsonArray(f.TextX, f.TextY), ["reason"] = "hand-moved", ["attach"] = f.Attach, ["box"] = Pts(f.Box), ["leader"] = Pts(f.Leader),
            ["measured"] = f.Measured,
          });
          break;
        case "fixed":
          placed.Add(new JsonObject
          {
            ["id"] = f.Id, ["anchor"] = new JsonArray(f.AnchorX, f.AnchorY), ["text"] = new JsonArray(f.TextX, f.TextY), ["fixed"] = true, ["free"] = null,
            ["attach"] = f.Attach, ["box"] = Pts(f.Box), ["leader"] = Pts(f.Leader), ["measured"] = f.Measured,
          });
          break;
        case "outside":
          outside.Add(f.Id);
          break;
        default:
          if (!f.Free) noFree.Add(f.Id);
          placed.Add(new JsonObject
          {
            ["id"] = f.Id, ["anchor"] = new JsonArray(f.AnchorX, f.AnchorY), ["text"] = new JsonArray(Math.Round(f.TextX, 4), Math.Round(f.TextY, 4)), ["free"] = f.Free,
            ["score"] = Math.Round(f.Score, 3), ["attach"] = f.Attach, ["distance"] = Math.Round(f.Distance, 3), ["angleDeg"] = f.AngleDeg, ["candidates"] = f.Candidates,
            ["box"] = Pts(f.Box), ["leader"] = Pts(f.Leader), ["measured"] = f.Measured,
          });
          if (f.Breaks is { Count: > 0 } br) ((JsonObject)placed[^1]!)["breaks"] = new JsonArray(br.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray());
          break;
      }
    return new JsonObject { ["placed"] = placed, ["manual"] = manual, ["noFreeSpot"] = noFree, ["skippedOutside"] = outside };
  }
}
