using System.Text.Json;
using System.Text.Json.Nodes;
using Civil3DMcpPlugin;
using static Civil3DMcpPlugin.PipeNetworkCommands;

// Standalone check of C256 (NetworkSpecExpand.cs): the names syncPipeNetwork gives the nodes and pipes it makes from
// polylines. A new network gets the C224 names; a network with parts keeps the drawing's names and new parts get free
// names. Each case expands a spec against a "drawing" (the expansion of the base spec, as syncPipeNetwork would have
// built it) and compares the result by name: created, deleted, reconnected (a pipe of the same name with other end
// structures) and moved (a structure of the same name at another place).
// Run: dotnet build -o out && dotnet out/networknaming_check.dll
//   (no arguments)                                  the built-in cases
//   project <spec.json> <network> <snapshot.json> [<variant spec.json> <created,...> <deleted,...> <reconnected,...> <moved,...>]
//                                                   a project spec (nat_spec.json: nat.<network>) against the drawing's
//                                                   network ({structures [{name, x, y, partFamily}], pipes [{name,
//                                                   startStructure, endStructure}]}); the spec and the spec without a
//                                                   doubled first point must change nothing, a new network must get the
//                                                   drawing's names; a variant spec must give exactly the listed changes
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var failures = 0;
var checks = 0;
void Check(string name, bool ok, string detail = "")
{
  checks++;
  if (!ok) failures++;
  Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {name}{(detail.Length > 0 ? "  " + detail : "")}");
}
var json = new JsonSerializerOptions { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
string J(object? o) => JsonSerializer.Serialize(o, json);

string Pair(string? a, string? b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0 ? $"{a}|{b}" : $"{b}|{a}";

SpecModel Expand(SpecModel m, ExistingNetwork? ex = null)
{
  ExpandSpec(m, ex ?? new ExistingNetwork());
  return m;
}

ExistingNetwork Drawing(SpecModel m) => new()
{
  Structures = m.Structures.Select(s => new ExistingStructure(s.Name, s.X, s.Y, s.PartName)).ToList(),
  Pipes = m.Pipes.Select(p => new ExistingPipe(p.Name, p.StartStructure, p.EndStructure)).ToList(),
};

// the result against the drawing by name; the spec's renames applied to the drawing first (as SyncCore does)
(string[] Created, string[] Deleted, string[] Reconnected, string[] Moved) Diff(SpecModel m, ExistingNetwork ex)
{
  string R(string? n) => n != null && m.Renames.TryGetValue(n, out var t) ? t : n ?? "";
  var cmp = StringComparer.OrdinalIgnoreCase;
  var exS = ex.Structures.GroupBy(s => R(s.Name), cmp).ToDictionary(g => g.Key, g => g.First(), cmp);
  var exP = ex.Pipes.GroupBy(p => p.Name, cmp).ToDictionary(g => g.Key, g => Pair(R(g.First().Start), R(g.First().End)), cmp);
  var sN = new HashSet<string>(m.Structures.Select(s => s.Name), cmp);
  var pN = new HashSet<string>(m.Pipes.Select(p => p.Name), cmp);
  var created = m.Structures.Where(s => !exS.ContainsKey(s.Name)).Select(s => s.Name).Concat(m.Pipes.Where(p => !exP.ContainsKey(p.Name)).Select(p => p.Name));
  var deleted = exS.Keys.Where(n => !sN.Contains(n)).Concat(exP.Keys.Where(n => !pN.Contains(n)));
  var recon = m.Pipes.Where(p => exP.TryGetValue(p.Name, out var pr) && pr != Pair(p.StartStructure, p.EndStructure)).Select(p => p.Name);
  var moved = m.Structures.Where(s => exS.TryGetValue(s.Name, out var e) && Math.Sqrt((e.X - s.X) * (e.X - s.X) + (e.Y - s.Y) * (e.Y - s.Y)) > 0.001).Select(s => s.Name);
  string[] Sort(IEnumerable<string> x) => x.OrderBy(v => v, StringComparer.Ordinal).ToArray();
  return (Sort(created), Sort(deleted), Sort(recon), Sort(moved));
}

void Expect(string name, SpecModel m, ExistingNetwork ex, string[] created, string[] deleted, string[] reconnected, string[] moved, int renamed = 0)
{
  var d = Diff(m, ex);
  string S(string[] x) => "[" + string.Join(", ", x) + "]";
  bool Same(string[] a, string[] b) => a.OrderBy(v => v, StringComparer.Ordinal).SequenceEqual(b.OrderBy(v => v, StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
  var ok = Same(d.Created, created) && Same(d.Deleted, deleted) && Same(d.Reconnected, reconnected) && Same(d.Moved, moved) && m.Renamed.Count == renamed;
  Check(name, ok, ok ? $"created {S(d.Created)} reconnected {S(d.Reconnected)} deleted {S(d.Deleted)} moved {S(d.Moved)}"
    : $"created {S(d.Created)} (want {S(created)}) deleted {S(d.Deleted)} (want {S(deleted)}) reconnected {S(d.Reconnected)} (want {S(reconnected)}) moved {S(d.Moved)} (want {S(moved)}) renamed {m.Renamed.Count} (want {renamed}) naming {J(m.Naming)}");
}

if (args.Length >= 4 && args[0] == "project")
{
  ProjectChecks(args);
  Console.WriteLine(failures == 0 ? $"ALL OK ({checks} checks)" : $"{failures} of {checks} checks FAILED");
  return failures == 0 ? 0 : 1;
}

// ---------- built-in cases: line L, 5 corners 20 m apart, a valve VAV1 inserted in segment 2 ----------

SpecLine Line(string name, IEnumerable<(double X, double Y)> pts) => new()
{
  Name = name, PartName = "Tryckrör PE", Dia = 160, NodePrefix = name + "-BP", Pts = pts.Select(p => new SpecLinePoint { X = p.X, Y = p.Y, Orig = true }).ToList(),
};
SpecInsert Ins(int i, double x, double y, string part, string? name = null, string? line = null) => new(i, null, line, x, y, part, name, null, null, null);
var P = new List<(double X, double Y)> { (0, 0), (20, 0), (40, 0), (60, 0), (80, 0) };
SpecModel L(Func<List<(double X, double Y)>, List<(double X, double Y)>>? edit = null, string valve = "VAV1", params SpecInsert[] extra)
{
  var m = new SpecModel();
  m.Lines.Add(Line("L", edit == null ? P.ToList() : edit(P.ToList())));
  m.Inserts.Add(Ins(0, 30, 0.5, "Ventil", valve));
  m.Inserts.AddRange(extra);
  return m;
}
List<(double X, double Y)> With(List<(double X, double Y)> p, Action<List<(double X, double Y)>> f) { f(p); return p; }

var fresh = Expand(L());
var names = string.Join(" ", fresh.Structures.Select(s => s.Name)) + " / " + string.Join(" ", fresh.Pipes.Select(p => $"{p.Name}({p.StartStructure}-{p.EndStructure})"));
Check("new network: the C224 names", names == "L-BP1 L-BP2 VAV1 L-BP3 L-BP4 L-BP5 / L-01(L-BP1-L-BP2) L-02(L-BP2-VAV1) L-02b(VAV1-L-BP3) L-03(L-BP3-L-BP4) L-04(L-BP4-L-BP5)", names);
Check("new network: naming mode", (fresh.Naming?["mode"] as string ?? "").StartsWith("new network"), J(fresh.Naming));
var D0 = Drawing(fresh);

var same = Expand(L(), D0);
Expect("same spec: nothing changes", same, D0, [], [], [], []);
Check("same spec: nothing new", same.Naming?["new"] is List<Dictionary<string, object?>> { Count: 0 } && same.Renamed.Count == 0, J(same.Naming));

var c1 = Expand(L(p => With(p, q => q.Insert(1, (10, 3)))), D0);
Expect("corner added in segment 1: new node, L-01 split into L-01 + L-01b", c1, D0, ["L-BP6", "L-01b"], [], ["L-01"], []);

var c2 = Expand(L(p => With(p, q => q.Insert(2, (35, 0)))), D0);
Expect("corner added after the valve: L-02b split into L-02b + L-02c", c2, D0, ["L-BP6", "L-02c"], [], ["L-02b"], []);
Check("split reported", c2.Naming?["split"] is List<Dictionary<string, object?>> sp && sp.Count == 1 && (string?)sp[0]["pipe"] == "L-02b", J(c2.Naming?["split"]));

var c3 = Expand(L(p => With(p, q => q.RemoveAt(3))), D0);
Expect("corner removed: L-03 runs on to L-BP5, L-04 and L-BP4 go", c3, D0, [], ["L-BP4", "L-04"], ["L-03"], []);
Check("merge reported", c3.Naming?["merged"] is List<Dictionary<string, object?>> mg && mg.Count == 1 && (string?)mg[0]["pipe"] == "L-03", J(c3.Naming?["merged"]));

var c4 = Expand(L(p => With(p, q => q[3] = (60, 1))), D0);
Expect("corner moved 1 m: keeps L-BP4 (its place in the line)", c4, D0, [], [], [], ["L-BP4"]);
Check("moved reported", c4.Naming?["moved"] is List<Dictionary<string, object?>> mv && mv.Count == 1 && (string?)mv[0]["name"] == "L-BP4", J(c4.Naming?["moved"]));

var c5 = Expand(L(p => With(p, q => { q[2] = (40, 1); q[3] = (60, 1); })), D0);
Expect("two neighbouring corners moved: both keep their names (a run of as many nodes), VAV1 follows its segment", c5, D0, [], [], [], ["L-BP3", "L-BP4", "VAV1"]);

var c5b = Expand(L(p => With(p, q => { q.RemoveAt(3); q[2] = (50, 5); })), D0);
Expect("two corners replaced by one: a new node, the pipes keep their names in order, L-04 goes", c5b, D0, ["L-BP6"], ["L-BP3", "L-BP4", "L-04"], ["L-02b", "L-03"], ["VAV1"]);

var c6 = Expand(L(p => With(p, q => q.Add((100, 0)))), D0);
Expect("point appended: L-BP6 and L-05", c6, D0, ["L-BP6", "L-05"], [], [], []);

var c7 = Expand(L(p => With(p, q => q.Insert(0, (-20, 0)))), D0);
Expect("point prepended: L-BP6 and L-05 (next segment number), nothing renumbered", c7, D0, ["L-BP6", "L-05"], [], [], []);

var c8 = Expand(L(valve: "VAV9"), D0);
Expect("valve renamed in the spec at the same place: renamed, nothing else", c8, D0, [], [], [], [], renamed: 1);
Check("rename map", c8.Renames.TryGetValue("VAV1", out var to) && to == "VAV9", J(c8.Renamed));

var c9 = Expand(L(extra: Ins(1, 70, 0.4, "Ventil", "VAV2")), D0);
Expect("new named valve on L-04: L-04 + L-04b", c9, D0, ["VAV2", "L-04b"], [], ["L-04"], []);

var c10 = Expand(L(extra: Ins(1, 70, 0.4, "Ventil")), D0);
Expect("new unnamed valve on L-04: L-I1, L-04 + L-04b", c10, D0, ["L-I1", "L-04b"], [], ["L-04"], []);

var c11m = L();
c11m.Lines.Add(Line("M", new[] { (50.0, 0.0), (50.0, 20.0) }));
var c11 = Expand(c11m, D0);
Expect("new branch line on L-03: L-T1, L-03 + L-03b, M-01, M-BP1", c11, D0, ["L-T1", "L-03b", "M-01", "M-BP1"], [], ["L-03"], []);

var D1 = Drawing(fresh);
D1.Structures.Add(new ExistingStructure("L-BP7", 500, 500, "Brytpunkt"));
var c12 = Expand(L(p => With(p, q => q.Insert(1, (10, 3)))), D1);
Check("a new corner never takes a number in the drawing (L-BP7 there: L-BP8)", c12.Structures.Any(s => s.Name == "L-BP8") && !c12.Structures.Any(s => s.Name == "L-BP6"),
  string.Join(" ", c12.Structures.Select(s => s.Name)));

// a doubled first point (the C224 way to keep the numbers) is no longer needed
var dup = Expand(L(p => With(p, q => q.Insert(0, (0, 0)))));
var Dd = Drawing(dup);
Check("doubled first point, new network: L-02 ...", string.Join(" ", dup.Pipes.Select(p => p.Name)) == "L-02 L-03 L-03b L-04 L-05", string.Join(" ", dup.Pipes.Select(p => p.Name)));
Expect("doubled point removed: the names stay", Expand(L(), Dd), Dd, [], [], [], []);

// explicit structures and pipes (S, D): as before
SpecModel Explicit()
{
  var m = new SpecModel();
  foreach (var (n, x) in new[] { ("A", 0.0), ("B", 10.0), ("C", 20.0) }) m.Structures.Add(new SpecStructure { Name = n, PartName = "Tillsynsbrunn", X = x, Y = 0 });
  m.Pipes.Add(new SpecPipe { Name = "P1", PartName = "Markrör PP", StartStructure = "A", EndStructure = "B" });
  m.Pipes.Add(new SpecPipe { Name = "P2", PartName = "Markrör PP", StartStructure = "B", EndStructure = "C" });
  return m;
}
var De = Drawing(Expand(Explicit()));
var ce = Expand(Explicit(), De);
Expect("explicit structures and pipes: unchanged", ce, De, [], [], [], []);
Check("explicit pipes keep their given ends", string.Join(" ", ce.Pipes.Select(p => $"{p.Name}:{p.StartStructure}-{p.EndStructure}")) == "P1:A-B P2:B-C");

// a polyline next to explicit parts does not take their names, a new network with a clash gets the next free name
var clash = new SpecModel();
clash.Lines.Add(Line("L", P));
clash.Lines[0].PipeFormat = "{name}";
var clashed = Expand(clash);
Check("format without {seg}, new network: L, Lb, Lc, Ld", string.Join(" ", clashed.Pipes.Select(p => p.Name)) == "L Lb Lc Ld", string.Join(" ", clashed.Pipes.Select(p => p.Name)));

Console.WriteLine(failures == 0 ? $"ALL OK ({checks} checks)" : $"{failures} of {checks} checks FAILED");
return failures == 0 ? 0 : 1;

// ---------- a project spec against the drawing's network ----------

void ProjectChecks(string[] a)
{
  var spec = JsonNode.Parse(File.ReadAllText(a[1]))!.AsObject();
  var net = a[2];
  var snap = JsonNode.Parse(File.ReadAllText(a[3]))!.AsObject();
  var ex = new ExistingNetwork
  {
    Structures = snap["structures"]!.AsArray().Select(s => new ExistingStructure(s!["name"]!.GetValue<string>(), s["x"]!.GetValue<double>(), s["y"]!.GetValue<double>(), s["partFamily"]?.GetValue<string>() ?? "")).ToList(),
    Pipes = snap["pipes"]!.AsArray().Select(p => new ExistingPipe(p!["name"]!.GetValue<string>(), p["startStructure"]?.GetValue<string>(), p["endStructure"]?.GetValue<string>())).ToList(),
  };
  Expect($"{net}: the spec against the drawing changes nothing", Expand(Load(spec, net), ex), ex, [], [], [], []);
  var fr = Expand(Load(spec, net));
  Expect($"{net}: a new network gets the drawing's names (C224 names unchanged)", fr, ex, [], [], [], []);
  var noDup = Load(spec, net);
  var fixedLines = new List<string>();
  foreach (var l in noDup.Lines)
    if (l.Pts.Count > 2 && Math.Abs(l.Pts[0].X - l.Pts[1].X) < 1e-9 && Math.Abs(l.Pts[0].Y - l.Pts[1].Y) < 1e-9) { l.Pts.RemoveAt(0); fixedLines.Add(l.Name); }
  if (fixedLines.Count > 0)
    Expect($"{net}: without the doubled first point ({string.Join(", ", fixedLines)}) nothing changes", Expand(noDup, ex), ex, [], [], [], []);
  if (a.Length >= 9)
  {
    var v = Expand(Load(JsonNode.Parse(File.ReadAllText(a[4]))!.AsObject(), net), ex);
    string[] L2(string s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    Expect($"{net}: variant {Path.GetFileName(Path.GetDirectoryName(a[4]))}", v, ex, L2(a[5]), L2(a[6]), L2(a[7]), L2(a[8]));
    Console.WriteLine("     naming " + J(v.Naming));
    Console.WriteLine("     renamed " + J(v.Renamed));
  }
}

// nat_spec.json nat.<network> (gemensamt underneath, keys starting with _ are notes) as the plugin's ParseSpec reads it
SpecModel Load(JsonObject spec, string net)
{
  var o = spec["nat"]![net]!.AsObject();
  var g = spec["gemensamt"] as JsonObject;
  double? D(JsonObject x, string k) => x[k] is JsonValue v ? v.GetValue<double>() : null;
  string? S(JsonObject x, string k) => x[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
  (double X, double Y) XY(JsonNode n) => n is JsonArray arr ? (arr[0]!.GetValue<double>(), arr[1]!.GetValue<double>()) : (n["x"]!.GetValue<double>(), n["y"]!.GetValue<double>());
  JsonArray Arr(string k) => o[k] as JsonArray ?? new JsonArray();
  var m = new SpecModel
  {
    Snap = D(o, "snapTolerance") ?? (g == null ? null : D(g, "snapTolerance")) ?? 0.30,
    NodeTolerance = D(o, "nodeTolerance") ?? (g == null ? null : D(g, "nodeTolerance")) ?? 0.01,
  };
  foreach (var n in Arr("structures"))
  {
    var s = n!.AsObject();
    m.Structures.Add(new SpecStructure { Name = S(s, "name")!, PartName = S(s, "partName")!, Dia = D(s, "structureDiameter"), X = D(s, "x")!.Value, Y = D(s, "y")!.Value });
  }
  foreach (var n in Arr("pipes"))
  {
    var p = n!.AsObject();
    m.Pipes.Add(new SpecPipe { Name = S(p, "name")!, PartName = S(p, "partName")!, Dia = D(p, "diameter"), StartStructure = S(p, "startStructure"), EndStructure = S(p, "endStructure") });
  }
  foreach (var n in Arr("polylines"))
  {
    var l = n!.AsObject();
    var nm = S(l, "name")!;
    m.Lines.Add(new SpecLine
    {
      Name = nm, PartName = S(l, "partName")!, Dia = D(l, "diameter"), NodePrefix = S(l, "nodePrefix") ?? nm + "-BP", NodePart = S(l, "nodePartName") ?? "Brytpunkt",
      PipeFormat = S(l, "pipeNameFormat") ?? "{name}-{seg:02d}", Slope = D(l, "slopePermille"), CenterDepth = D(l, "centerDepth"),
      Pts = l["points"]!.AsArray().Select(q => { var (x, y) = XY(q!); return new SpecLinePoint { X = x, Y = y, Orig = true }; }).ToList(),
    });
  }
  var ins = Arr("insert");
  for (var i = 0; i < ins.Count; i++)
  {
    var t = ins[i]!.AsObject();
    var (x, y) = XY(t["at"]!);
    m.Inserts.Add(new SpecInsert(i, S(t, "pipe"), S(t, "line") ?? S(t, "polyline"), x, y, S(t, "partName")!, S(t, "name"), D(t, "structureDiameter"), D(t, "snap"), S(t, "newPipeName")));
  }
  return m;
}
