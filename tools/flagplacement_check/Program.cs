using System.Text.Json.Nodes;
using Civil3DMcpPlugin;

// Standalone check of FlagPlacer (C241 placeFlags) against the original Python flag placement. fixture.json was
// written by a Python script running that placement on a synthetic scene (area, pipes, structures, soft lines,
// another owner's line and poles, existing texts; coordinates in a local frame) and holds per flag Python's text
// position, score and whether a free spot was found. The C# port
// places the same flags in the same order; a flag matches when the text point is within 1 mm, or when the scores
// tie (another candidate with the same score, within 1e-6).
// Run: dotnet build -o out && dotnet out/flagplacement_check.dll [fixture.json]
var path = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "..", "fixture.json");
var fx = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
var failures = 0;
void Check(string name, bool ok, string detail = "")
{
  if (!ok) failures++;
  Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {name} {detail}");
}
List<(double X, double Y)> Pts(JsonNode? n) => n!.AsArray().Select(p => (p![0]!.GetValue<double>(), p[1]!.GetValue<double>())).ToList();

double h = fx["h"]!.GetValue<double>();
var placer = new FlagPlacer(fx["rotation"]!.GetValue<double>(), Pts(fx["area"]), fx["margin"]!.GetValue<double>());
foreach (var pipe in fx["pipes"]!.AsArray())
{
  var pts = Pts(pipe);
  placer.AddSoftLine(pts, FlagPlacer.NetworkWeight);
  placer.ReserveBuffered(pts, 0.35);
  placer.AddHard(pts, 0.15);
}
foreach (var s in fx["structures"]!.AsArray()) placer.AddHard(new[] { (s![0]!.GetValue<double>(), s[1]!.GetValue<double>()) }, s[2]!.GetValue<double>() + 0.1);
foreach (var l in fx["soft"]!.AsArray()) placer.AddSoftLine(Pts(l));
foreach (var l in fx["otherLines"]!.AsArray()) placer.AddHard(Pts(l), 0.15);
foreach (var c in fx["otherCircles"]!.AsArray()) placer.AddHard(new[] { (c![0]!.GetValue<double>(), c[1]!.GetValue<double>()) }, c[2]!.GetValue<double>() + 0.15);
foreach (var t in fx["texts"]!.AsArray()) placer.AddHard(Pts(t), 0.1, closed: true);

// C262: the largest distance from a point of one list to the nearest of the other (the frame's corners come in
// another order from shapely) and between two leaders point by point
double Apart(IReadOnlyList<(double X, double Y)> want, FlagPlacer.Pt[] got, bool ordered)
{
  if (want.Count != got.Length) return double.MaxValue;
  double D((double X, double Y) a, FlagPlacer.Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
  return ordered ? want.Select((q, i) => D(q, got[i])).Max() : want.Max(q => got.Min(g => D(q, g)));
}
(double W, double H)? Size(JsonNode f) => f["size"] is JsonArray s ? (s[0]!.GetValue<double>(), s[1]!.GetValue<double>()) : null;
// C262: a flag with a measured descent of its last line (in text heights) gets the landing's height as addMLeader draws it
(double Left, double Right)? Drop(JsonNode f) => f["descent"] is JsonValue d ? FlagPlacer.LandingDrops(h, d.GetValue<double>() * h) : null;

// C262: flags with a given text point first (fixed or hand-moved): the frame and the leader as Python's flagglage_text
foreach (var f in fx["placed"]?.AsArray() ?? new JsonArray())
{
  var a = Pts(new JsonArray(f!["anchor"]!.DeepClone()))[0];
  var t = Pts(new JsonArray(f["text"]!.DeepClone()))[0];
  var r = placer.AddPlacedFlag(a.X, a.Y, t.X, t.Y, f["contents"]!.GetValue<string>(), h, Size(f), f["attach"]?.GetValue<string>(), drop: Drop(f));
  var e = f["expected"]!;
  double db = Apart(Pts(e["box"]), r.BoxModel, false), dl = Apart(Pts(e["leader"]), r.LeaderModel, true);
  Check(f["id"]!.GetValue<string>(), r.Attach == e["attach"]!.GetValue<string>() && db < 1e-6 && dl < 1e-6, $"{r.Attach} box {db * 1000:F4} mm leader {dl * 1000:F4} mm from Python");
}

var matched = 0;
foreach (var f in fx["flags"]!.AsArray())
{
  var id = f!["id"]!.GetValue<string>();
  var a = Pts(new JsonArray(f["anchor"]!.DeepClone()))[0];
  var dirs = (f["directions"] as JsonArray)?.Select(x => x!.GetValue<double>()).ToList();
  var p = placer.Place(a.X, a.Y, f["text"]!.GetValue<string>(), h, dirs, size: Size(f), drop: Drop(f));
  var e = f["expected"]!;
  double ex = e["textX"]!.GetValue<double>(), ey = e["textY"]!.GetValue<double>(), es = e["score"]!.GetValue<double>();
  var dist = Math.Sqrt((p.TextX - ex) * (p.TextX - ex) + (p.TextY - ey) * (p.TextY - ey));
  // C262: the same position also means the same side, frame and leader
  var shape = p.Attach == e["attach"]!.GetValue<string>() && Apart(Pts(e["box"]), p.BoxModel, false) < 1e-6 && Apart(Pts(e["leader"]), p.LeaderModel, true) < 1e-6;
  var same = dist < 0.001 && p.Free == e["free"]!.GetValue<bool>() && Math.Abs(p.Score - es) < 1e-6 && shape;
  var tie = !same && dist >= 0.001 && Math.Abs(p.Score - es) < 1e-6;
  if (same || tie) matched++;
  Check(id, same || tie, $"free {p.Free} {p.Attach} score {p.Score:F4} (Python {es:F4}) text ({p.TextX:F3}, {p.TextY:F3}) d {dist * 1000:F2} mm{(tie ? " (tie)" : "")}{(!shape && dist < 0.001 ? " frame or leader differs" : "")}");
}
Check($"all {fx["flags"]!.AsArray().Count} flags as Python", matched == fx["flags"]!.AsArray().Count);

// text size and box (as the Python text size and box functions)
var (w, hh) = FlagPlacer.TextSize("STB1 TB 600\\PRL +45,30", 1.0);
Check("text size", Math.Abs(w - 11 * 0.68) < 1e-12 && Math.Abs(hh - 2.667) < 1e-12, $"{w} {hh}");
var (w2, _) = FlagPlacer.TextSize("S PP 200 8,0 {\\Fisocpeur|b0|i0|c0|p34;‰}", 1.0);
Check("formatting codes not measured", Math.Abs(w2 - 14 * 0.68) < 1e-12, $"{w2 / 0.68}");
// C262: the text point is the text's top corner on the leader's side and the frame lies pad outside the text
var b = FlagPlacer.FlagBox(new FlagPlacer.Pt(0, 0), 5, 2.667, "ML", 0.4);
Check("ML box", Math.Abs(b.MinX + 0.4) < 1e-12 && Math.Abs(b.MaxX - 5.4) < 1e-12 && Math.Abs(b.MaxY - 0.4) < 1e-12 && Math.Abs(b.MinY - (-2.667 - 0.4)) < 1e-12);
var br = FlagPlacer.FlagBox(new FlagPlacer.Pt(0, 0), 5, 2.667, "MR", 0.4);
Check("MR box", Math.Abs(br.MinX + 5.4) < 1e-12 && Math.Abs(br.MaxX - 0.4) < 1e-12 && Math.Abs(br.MaxY - 0.4) < 1e-12 && Math.Abs(br.MinY - (-2.667 - 0.4)) < 1e-12);
{
  // the geometry measured on the plotted sheets (2.5 mm text, 1:200 = 0.5 m): a leader ending 3.5 mm left of and
  // 2.75 mm below the text's top corner, a 2.5 mm landing, the frame 1.0 mm outside the text
  var pm = new FlagPlacer(0, new[] { (0.0, 0.0), (100.0, 0.0), (100.0, 100.0), (0.0, 100.0) }, 1.0);
  var f1 = pm.FromLanding(new FlagPlacer.Pt(10, 10), true, 4.0, 1.5, 0.5);
  Check("landing to text (ML)", Math.Abs(f1.Text.X - 10.7) < 1e-12 && Math.Abs(f1.Text.Y - 10.55) < 1e-12 && Math.Abs(f1.FrameEnd.X - 10.5) < 1e-12
    && Math.Abs(f1.Box.MinX - 10.5) < 1e-12 && Math.Abs(f1.Box.MaxX - 14.9) < 1e-12 && Math.Abs(f1.Box.MaxY - 10.75) < 1e-12 && Math.Abs(f1.Box.MinY - 8.85) < 1e-12, $"{f1.Text} {f1.Box}");
  var f2 = pm.FromLanding(new FlagPlacer.Pt(10, 10), false, 4.0, 1.5, 0.5);
  Check("landing to text (MR)", f2.Attach == "MR" && Math.Abs(f2.Text.X - 9.3) < 1e-12 && Math.Abs(f2.FrameEnd.X - 9.5) < 1e-12 && Math.Abs(f2.Box.MaxX - 9.5) < 1e-12 && Math.Abs(f2.Box.MinX - 5.1) < 1e-12);
  var f3 = pm.FromText(new FlagPlacer.Pt(0, 0), f1.Text, 4.0, 1.5, 0.5);
  Check("text to landing", f3.Attach == "ML" && Math.Abs(f3.Landing.X - 10) < 1e-12 && Math.Abs(f3.Landing.Y - 10) < 1e-12 && f3.Box == f1.Box);
  // the landing's height as measured on 38 drawn flags in the style Ledningsflagga: a leader from
  // the left ends h + descent below the text's top, one from the right at the underline, at least 0.2 h below the baseline
  var d0 = FlagPlacer.LandingDrops(0.5, 0.0);
  var dk = FlagPlacer.LandingDrops(0.5, 0.1);
  var dg = FlagPlacer.LandingDrops(0.5, 0.15);
  Check("landing drops", Math.Abs(d0.Left - 0.5) < 1e-12 && Math.Abs(d0.Right - 0.6) < 1e-12 && Math.Abs(dk.Left - 0.6) < 1e-12 && Math.Abs(dk.Right - 0.6) < 1e-12
    && Math.Abs(dg.Left - 0.65) < 1e-12 && Math.Abs(dg.Right - 0.65) < 1e-12, $"{d0} {dk} {dg}");
  var f4 = pm.FromLanding(new FlagPlacer.Pt(10, 10), true, 4.0, 1.5, 0.5, dg);
  var f5 = pm.FromLanding(new FlagPlacer.Pt(10, 10), false, 4.0, 1.5, 0.5, d0);
  Check("landing to text with a measured drop", Math.Abs(f4.Text.Y - 10.65) < 1e-12 && Math.Abs(f4.Box.MaxY - 10.85) < 1e-12 && Math.Abs(f5.Text.Y - 10.6) < 1e-12 && Math.Abs(f5.Text.X - 9.3) < 1e-12);
  var f6 = pm.FromText(new FlagPlacer.Pt(0, 0), f4.Text, 4.0, 1.5, 0.5, drop: dg);
  Check("text to landing with a measured drop", Math.Abs(f6.Landing.X - 10) < 1e-12 && Math.Abs(f6.Landing.Y - 10) < 1e-12 && f6.Box == f4.Box);
}
{
  // two flags side by side keep FlagGap between their frames, and a leader keeps LeaderGap from the other's frame
  var pg = new FlagPlacer(0, new[] { (0.0, 0.0), (100.0, 0.0), (100.0, 100.0), (0.0, 100.0) }, 1.0);
  var first = pg.Place(50, 50, "FIRST", 1.0, new[] { 0.0 }, size: (4.0, 1.0));
  var second = pg.Place(50, 51, "ANDRA", 1.0, new[] { 0.0 }, size: (4.0, 1.0));
  double Gap(FlagPlacer.Pt[] p, FlagPlacer.Pt[] q)
  {
    double dx = Math.Max(Math.Max(p.Min(c => c.X) - q.Max(c => c.X), q.Min(c => c.X) - p.Max(c => c.X)), 0);
    double dy = Math.Max(Math.Max(p.Min(c => c.Y) - q.Max(c => c.Y), q.Min(c => c.Y) - p.Max(c => c.Y)), 0);
    return Math.Max(dx, dy);
  }
  var gap = Gap(first.BoxModel, second.BoxModel);
  Check("flag gap", first.Free && second.Free && gap > pg.FlagGap, $"{gap:F3} (least {pg.FlagGap})");
}

// a flag boxed in by existing texts has no free spot: the soft placement is used and reported
{
  var pl = new FlagPlacer(0, new[] { (0.0, 0.0), (100.0, 0.0), (100.0, 100.0), (0.0, 100.0) }, 1.0);
  for (var i = -18; i <= 18; i++)
    for (var j = -18; j <= 18; j++)
      if (i != 0 || j != 0) pl.AddHard(new[] { (50.0 + 2.5 * i, 50.0 + 2.5 * j) }, 0.9);
  var p = pl.Place(50, 50, "BOXED IN", 1.0);
  Check("no free spot", !p.Free && p.Candidates > 0, $"score {p.Score:F2}");
}

// ---------- C265: the placement run (FlagRun) and the search with the review's rules (FlagSearch) ----------
FlagScene FixtureScene(bool legacy)
{
  var s = new FlagScene { Rotation = fx["rotation"]!.GetValue<double>(), Area = Pts(fx["area"]), H = h, Margin = fx["margin"]!.GetValue<double>() };
  s.Clear["clearance"] = 0.15;
  s.Clear["structureClearance"] = 0.1;
  s.Clear["reserve"] = 0.35;
  if (legacy) s.Search["legacy"] = 1;
  var k = 0;
  foreach (var pipe in fx["pipes"]!.AsArray())
  {
    var pts = Pts(pipe);
    for (var i = 0; i + 1 < pts.Count; i++)
      s.Pipes.Add(new FlagScene.ScenePipe($"P{k++}", "N", pts[i], pts[i + 1], 0, 0, false, false, null, null, 0, 0, null));
  }
  foreach (var st in fx["structures"]!.AsArray())
    s.Structures.Add(new FlagScene.SceneStructure($"S{k++}", "N", "Brunn", st![0]!.GetValue<double>(), st[1]!.GetValue<double>(), st[2]!.GetValue<double>(), false, 0, null, 0, 0, null, null));
  foreach (var l in fx["soft"]!.AsArray()) s.Soft.Add(Pts(l));
  foreach (var l in fx["otherLines"]!.AsArray()) s.Hard.Add(new FlagScene.SceneHard(Pts(l), 0.15, false, "line"));
  foreach (var c in fx["otherCircles"]!.AsArray())
    s.Hard.Add(new FlagScene.SceneHard(new() { (c![0]!.GetValue<double>(), c[1]!.GetValue<double>()) }, c[2]!.GetValue<double>() + 0.15, false, "circle"));
  foreach (var t in fx["texts"]!.AsArray()) s.Hard.Add(new FlagScene.SceneHard(Pts(t), 0.1, true, "text"));
  foreach (var f in fx["flags"]!.AsArray())
  {
    var text = f!["text"]!.GetValue<string>();
    var a = Pts(new JsonArray(f["anchor"]!.DeepClone()))[0];
    if (Size(f) is { } sz) s.Sizes[FlagScene.Contents(text)] = (sz.W, sz.H, f["descent"] is JsonValue d ? d.GetValue<double>() * h : double.NaN);
    s.Items.Add(new FlagScene.SceneItem(f["id"]!.GetValue<string>(), a.X, a.Y, text, new(), (f["directions"] as JsonArray)?.Select(x => x!.GetValue<double>()).ToList(), null, new()));
  }
  return s;
}
{
  // the run before C265 (search.legacy) is the loop that was in PlaceFlagsCommands: the same positions as Python's
  var legacy = FlagRun.Run(FixtureScene(true));
  var same = 0;
  foreach (var f in fx["flags"]!.AsArray())
  {
    var r = legacy.Flags.First(x => x.Id == f!["id"]!.GetValue<string>());
    var e = f!["expected"]!;
    var dist = Math.Sqrt(Math.Pow(r.TextX - e["textX"]!.GetValue<double>(), 2) + Math.Pow(r.TextY - e["textY"]!.GetValue<double>(), 2));
    if ((dist < 0.001 || Math.Abs(r.Score - e["score"]!.GetValue<double>()) < 1e-6) && r.Free == e["free"]!.GetValue<bool>()) same++;
  }
  Check("search.legacy places as Python", same == fx["flags"]!.AsArray().Count, $"{same} of {fx["flags"]!.AsArray().Count}");

  // the search: every flag keeps the rules, checked here with geometry of its own
  var scene = FixtureScene(false);
  var run = FlagRun.Run(scene);
  var placed = run.Flags.Where(x => x.Kind == "placed").ToList();
  static (double X0, double Y0, double X1, double Y1) Bounds(FlagPlacer.Pt[] p) => (p.Min(c => c.X), p.Min(c => c.Y), p.Max(c => c.X), p.Max(c => c.Y));
  static bool Cross(FlagPlacer.Pt a, FlagPlacer.Pt b, FlagPlacer.Pt c, FlagPlacer.Pt d)
  {
    static double O(FlagPlacer.Pt p, FlagPlacer.Pt q, FlagPlacer.Pt r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
    return O(c, d, a) * O(c, d, b) < 0 && O(a, b, c) * O(a, b, d) < 0;
  }
  var rotation = scene.Rotation * Math.PI / 180;
  FlagPlacer.Pt[] Sheet(FlagPlacer.Pt[] p) => p.Select(q => new FlagPlacer.Pt(q.X * Math.Cos(rotation) + q.Y * Math.Sin(rotation), -q.X * Math.Sin(rotation) + q.Y * Math.Cos(rotation))).ToArray();
  int gaps = 0, crossings = 0, longest = 0;
  for (var i = 0; i < placed.Count; i++)
  {
    if (placed[i].Distance > 18.0 * h + 1e-9) longest++;
    for (var j = i + 1; j < placed.Count; j++)
    {
      var (a0, b0, a1, b1) = Bounds(Sheet(placed[i].Box));
      var (c0, d0, c1, d1) = Bounds(Sheet(placed[j].Box));
      var dx = Math.Max(Math.Max(a0 - c1, c0 - a1), 0);
      var dy = Math.Max(Math.Max(b0 - d1, d0 - b1), 0);
      if (Math.Sqrt(dx * dx + dy * dy) <= 0.4 * h) gaps++;
      FlagPlacer.Pt[] l1 = placed[i].Leader, l2 = placed[j].Leader;
      if (Cross(l1[0], l1[1], l2[0], l2[1]) || Cross(l1[1], l1[2], l2[0], l2[1]) || Cross(l1[0], l1[1], l2[1], l2[2])) crossings++;
    }
  }
  Check("search: every flag free", placed.Count == fx["flags"]!.AsArray().Count && placed.All(x => x.Free && x.Breaks == null),
    $"{placed.Count(x => x.Free)} of {placed.Count} free{string.Concat(placed.Where(x => x.Breaks != null).Select(x => $"; {x.Id}: {string.Join(", ", x.Breaks!)}"))}");
  Check("search: frames apart, leaders not crossing, none too long", gaps == 0 && crossings == 0 && longest == 0, $"frames too near {gaps}, crossings {crossings}, too long {longest}");
  var again = FlagRun.Run(FixtureScene(false));
  Check("search: the same answer twice", placed.All(x => again.Flags.First(y => y.Id == x.Id) is var y && y.TextX == x.TextX && y.TextY == x.TextY && y.Attach == x.Attach));
  Check("search: shorter leaders than one flag at a time", placed.Average(x => x.Distance) <= legacy.Flags.Where(x => x.Kind == "placed").Average(x => x.Distance) + 1e-9,
    $"mean {placed.Average(x => x.Distance) / h:F1} h (before {legacy.Flags.Where(x => x.Kind == "placed").Average(x => x.Distance) / h:F1} h)");
}
{
  // a flag for pipes side by side (crossPipes): its leader crosses them; two flags whose arrows are near each other: no
  // leader passes the other arrow
  var s = new FlagScene { Rotation = 0, Area = new() { (0, 0), (100, 0), (100, 100), (0, 100) }, H = 1.0, Margin = 1.0 };
  s.Pipes.Add(new FlagScene.ScenePipe("A", "N", (40, 45), (60, 45), 0, 0, false, false, null, null, 0, 0, null));
  s.Pipes.Add(new FlagScene.ScenePipe("B", "N", (40, 47), (60, 47), 0, 0, false, false, null, null, 0, 0, null));
  s.Items.Add(new FlagScene.SceneItem("strak", 50, 44, "S PP 200\\PD PP 250", new(), null, null, new() { "A", "B" }));
  s.Items.Add(new FlagScene.SceneItem("near", 51.5, 44, "SNB1", new(), null, null, new()));
  s.Items.Add(new FlagScene.SceneItem("other", 50, 48.5, "VAV1 AV", new(), null, null, new()));
  var r = FlagRun.Run(s);
  var st = r.Flags.First(x => x.Id == "strak");
  bool Hits(FlagPlacer.Pt a, FlagPlacer.Pt b, double y) => (a.Y - y) * (b.Y - y) <= 0;
  Check("search: crossPipes reached", st.Free && Hits(st.Leader[0], st.Leader[1], 45) && Hits(st.Leader[0], st.Leader[1], 47), $"leader to ({st.Leader[1].X:F2}, {st.Leader[1].Y:F2})");
  double Seg(FlagPlacer.Pt p, FlagPlacer.Pt a, FlagPlacer.Pt b)
  {
    double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
    var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / l2, 0, 1);
    return Math.Sqrt(Math.Pow(p.X - a.X - t * dx, 2) + Math.Pow(p.Y - a.Y - t * dy, 2));
  }
  var arrows = r.Flags.Select(x => (x.Id, P: new FlagPlacer.Pt(x.AnchorX, x.AnchorY))).ToList();
  var past = r.Flags.Sum(x => arrows.Count(o => o.Id != x.Id && Seg(o.P, x.Leader[0], x.Leader[1]) < 0.48 - 1e-9));
  Check("search: no leader at another arrow", r.Flags.All(x => x.Free) && past == 0, $"{past}");
  var missing = FlagRun.Run(new FlagScene
  {
    Rotation = 0, Area = s.Area, H = 1.0, Margin = 1.0, Pipes = s.Pipes,
    Items = new() { new FlagScene.SceneItem("x", 50, 44, "X", new(), null, null, new() { "C" }) },
  });
  Check("search: an unknown crossPipes name is reported", missing.Notes is { Count: 1 } && missing.Notes[0].Contains("C"), string.Join("; ", missing.Notes ?? new()));
}
{
  // the bodies as drawn: the gully symbol of the company template (block _DB 1.2 x 0.6, absolute size 0.4, drawn 0.8 x 0.4 m)
  // turned 90 degrees, a flushing chamber (block _RB 0.3 high, size 0.2, round), a valve (block _AV a line 1.2 high,
  // size 0.3), a pipe with walls; Size is the symbol's drawn height (measured on plotted sheets, C265)
  var sym = new FlagScene.SceneSymbol(true, "UserDefinedPart", "_DB", new[] { -0.6, -0.3, 0.6, 0.3 }, "UseAbsoluteUnits", 0.4, 1, 1);
  var body = FlagRun.BodyOf(new FlagScene.SceneStructure("G", "N", "Rännstensbrunn", 10, 20, 0.2, false, Math.PI / 2, "Box", 0.4, 0.8, "RB", sym), 200)!;
  double bx0 = body.Min(q => q.X), bx1 = body.Max(q => q.X), by0 = body.Min(q => q.Y), by1 = body.Max(q => q.Y);
  var rb = FlagRun.BodyOf(new FlagScene.SceneStructure("R", "N", "Rensbrunn", 0, 0, 0.1, false, 0, null, 0.2, 0, "x",
    new FlagScene.SceneSymbol(true, "UserDefinedPart", "_RB", new[] { -0.15, -0.15, 0.15, 0.15 }, "UseAbsoluteUnits", 0.2, 1, 1, true)), 200)!;
  var av = FlagRun.BodyOf(new FlagScene.SceneStructure("V", "N", "Ventil", 0, 0, 0.2, true, 0, null, 0, 0, "x",
    new FlagScene.SceneSymbol(true, "UserDefinedPart", "_AV", new[] { 0.072, -0.6, 0.072, 0.6 }, "UseAbsoluteUnits", 0.3, 1, 1)), 200)!;
  Check("body: a symbol by its block, size and rotation", Math.Abs(bx1 - bx0 - 0.4) < 1e-9 && Math.Abs(by1 - by0 - 0.8) < 1e-9 && Math.Abs((bx0 + bx1) / 2 - 10) < 1e-9
    && Math.Abs(rb.Max(q => q.X) - 0.1 / Math.Cos(Math.PI / 24)) < 1e-9 && Math.Abs(av.Max(q => q.Y) - av.Min(q => q.Y) - 0.3) < 1e-9,
    $"gully {bx1 - bx0:F3} x {by1 - by0:F3}, chamber r {rb.Max(q => q.X):F3}, valve {av.Max(q => q.Y) - av.Min(q => q.Y):F3}");
  var hidden = FlagRun.BodyOf(new FlagScene.SceneStructure("B", "N", "Brytpunkt", 0, 0, 0.1, true, 0, null, 0, 0, "x", sym with { Visible = false }), 200);
  var round = FlagRun.BodyOf(new FlagScene.SceneStructure("T", "N", "Brunn", 0, 0, 0.3, false, 0, "Cylinder", 0.6, 0, "x", new FlagScene.SceneSymbol(true, "UseOuterPartBoundary", null, null, "UseDrawingScale", 0, 1, 1)), 200)!;
  Check("body: a hidden symbol is no body, the outer boundary is the part", hidden == null && Math.Abs(round.Max(q => q.X) - 0.3 / Math.Cos(Math.PI / 24)) < 1e-9);
  var walls = new FlagScene.ScenePipe("D", "N", (0, 0), (1, 0), 0.45, 0.5, true, true, "UsePartDimensions", "UseDrawingScale", 0, 0, null);
  var line = walls with { InsideWalls = false, OutsideWalls = false };
  Check("pipe walls: half the drawn width", Math.Abs(FlagRun.WallHalf(walls, 200) - 0.25) < 1e-12 && FlagRun.WallHalf(line, 200) == 0);
}

Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
