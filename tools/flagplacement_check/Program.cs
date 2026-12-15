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

Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
