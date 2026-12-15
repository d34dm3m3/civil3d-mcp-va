using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Civil3DMcpPlugin;

// C265 (2026-12-10): replays the placement run of placeFlags on a scene the plugin wrote with placeFlags {sceneFile}:
// the same FlagRun the plugin runs (FlagPlacementRun.cs), without Civil 3D. For trying the search's rules on real
// sheets and for keeping a sheet as a regression case.
//   flagplacement_replay <scene.json> [<answer.json>] [key=value ...] [clear.key=value ...] [--free] [--bodies=f.json]
//     key=value        a search option (placeFlags search.*), model units
//     clear.key=value  a clearance (placeFlags obstacles.*), model units
//     --free           the fixed positions are dropped: every flag that is not hand-moved is searched
//     --start=f.json   the search starts from the landings in f.json {id: [x, y]} (model); --audit=f.json only checks them
//     --why=id[@x,y]   why the flag ends where it does, and how a landing at (x, y) (model) would fare
//     --bodies=f.json  writes the obstacle bodies (structures as drawn, pipes' wall half widths) and stops
// Prints a summary; the answer (placed, manual, noFreeSpot, skippedOutside as placeFlags gives them) goes to answer.json.
if (args.Length == 0 || !File.Exists(args[0]))
{
  Console.Error.WriteLine("usage: flagplacement_replay <scene.json> [<answer.json>] [key=value ...] [clear.key=value ...] [--free]");
  return 2;
}
var scene = FlagScene.FromJson((JsonObject)JsonNode.Parse(File.ReadAllText(args[0]))!);
string? outFile = null;
var why = new List<(string Id, (double X, double Y)? Near)>();
foreach (var a in args.Skip(1))
{
  if (a == "--free") { scene.Items = scene.Items.Select(i => i with { Fixed = null }).ToList(); continue; }
  if (a.StartsWith("--start=", StringComparison.Ordinal) || a.StartsWith("--audit=", StringComparison.Ordinal))
  {
    // --start=file.json {id: [x, y]}: the search starts from these landings (model); --audit=: only checks them
    // {id: [x, y, ml?]}: ml true = the text right of the leader, false = left, missing = by the landing's side
    var land = JsonNode.Parse(File.ReadAllText(a[8..]))!.AsObject().ToDictionary(kv => kv.Key,
      kv => (kv.Value![0]!.GetValue<double>(), kv.Value[1]!.GetValue<double>(), kv.Value.AsArray().Count > 2 ? kv.Value[2]!.GetValue<bool>() : (bool?)null));
    FlagRun.StartFrom = (land, a.StartsWith("--audit=", StringComparison.Ordinal));
    continue;
  }
  if (a.StartsWith("--bodies=", StringComparison.Ordinal))
  {
    // --bodies=file.json: the obstacle bodies the search builds (structures as drawn, pipes' wall half widths), for a
    // check against a plot; nothing is placed
    var bodies = new JsonObject
    {
      ["structures"] = new JsonArray(scene.Structures.Select(t => (JsonNode)new JsonObject
      {
        ["name"] = t.Name, ["network"] = t.Network, ["family"] = t.Family, ["inline"] = t.Inline, ["x"] = t.X, ["y"] = t.Y,
        ["rotation"] = t.Rotation, ["style"] = t.Style, ["view"] = t.Symbol?.View, ["sizeType"] = t.Symbol?.SizeType, ["size"] = t.Symbol?.Size,
        ["block"] = t.Symbol?.Block, ["round"] = t.Symbol?.Round,
        ["body"] = FlagRun.BodyOf(t, scene.Scale) is { } b ? new JsonArray(b.Select(q => (JsonNode)new JsonArray(q.X, q.Y)).ToArray()) : null,
      }).ToArray()),
      ["pipes"] = new JsonArray(scene.Pipes.Select(q => (JsonNode)new JsonObject
      {
        ["name"] = q.Name, ["network"] = q.Network, ["a"] = new JsonArray(q.A.X, q.A.Y), ["b"] = new JsonArray(q.B.X, q.B.Y), ["style"] = q.Style,
        ["wallHalf"] = FlagRun.WallHalf(q, scene.Scale),
      }).ToArray()),
    };
    File.WriteAllText(a[9..], bodies.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    Console.WriteLine($"bodies: {scene.Structures.Count(t => FlagRun.BodyOf(t, scene.Scale) != null)} of {scene.Structures.Count} structures, "
      + $"{scene.Pipes.Count(q => FlagRun.WallHalf(q, scene.Scale) > 0)} of {scene.Pipes.Count} pipes with walls -> {a[9..]}");
    return 0;
  }
  if (a.StartsWith("--why=", StringComparison.Ordinal))
  {
    // --why=id[@x,y]: why the flag is where it is, and how a landing at (x, y) (model) would fare
    var w = a[6..].Split('@');
    (double X, double Y)? near = w.Length > 1 ? (double.Parse(w[1].Split(',')[0], CultureInfo.InvariantCulture), double.Parse(w[1].Split(',')[1], CultureInfo.InvariantCulture)) : null;
    why.Add((w[0], near));
    continue;
  }
  var eq = a.IndexOf('=');
  if (eq < 0) { outFile = a; continue; }
  var (key, value) = (a[..eq], double.Parse(a[(eq + 1)..], CultureInfo.InvariantCulture));
  if (key.StartsWith("clear.", StringComparison.Ordinal)) scene.Clear[key[6..]] = value;
  else if (FlagRun.SearchDefaults.ContainsKey(key)) scene.Search[key] = value;
  else { Console.Error.WriteLine($"unknown search option '{key}' (known: {string.Join(", ", FlagRun.SearchDefaults.Keys)})"); return 2; }
}
if (why.Count > 0)
{
  foreach (var (id, near) in why) foreach (var line in FlagRun.Explain(scene, id, near)) Console.WriteLine(line);
  return 0;
}
var sw = Stopwatch.StartNew();
var run = FlagRun.Run(scene);
sw.Stop();
var answer = FlagRun.ToJson(run);
answer["layout"] = scene.Layout;
answer["textHeight"] = scene.H;
answer["scale"] = scene.Scale;
answer["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 3);
if (run.Search != null) answer["search"] = JsonSerializer.SerializeToNode(run.Search);
if (outFile != null)
  File.WriteAllText(outFile, answer.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
var kinds = run.Flags.GroupBy(f => f.Kind).ToDictionary(g => g.Key, g => g.Count());
var searched = run.Flags.Where(f => f.Kind == "placed").ToList();
Console.WriteLine($"{scene.Layout}: {run.Flags.Count} flags ({string.Join(", ", kinds.Select(k => $"{k.Value} {k.Key}"))}), "
  + $"no free spot {searched.Count(f => !f.Free)}, leader mean {(searched.Count > 0 ? searched.Average(f => f.Distance / scene.H) : 0):0.0} h, "
  + $"longest {(searched.Count > 0 ? searched.Max(f => f.Distance / scene.H) : 0):0.0} h, {sw.Elapsed.TotalSeconds:0.00} s");
foreach (var f in searched.Where(f => !f.Free))
  Console.WriteLine($"  no free spot: {f.Id}{(f.Breaks is { Count: > 0 } b ? " (" + string.Join("; ", b) + ")" : "")}");
return 0;
