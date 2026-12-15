using System.Text.Json;
using System.Text.Json.Nodes;
using Civil3DMcpPlugin;

// Standalone check of SurveyMath.cs (C242 SurveyFileReader, C243 SurveyInterpreter, C245-C248 PXY/zip, sizes and
// crowns, SurveyChecks, SurveyCodeTable on the rule profile) without Civil 3D.
// Run: dotnet build -o out && dotnet out/surveymath_check.dll
//   (no arguments)            the built-in cases
//   read <file>               the records of a .shp or .csv as JSON (compare with geopandas)
//   interpret <in.json>       {points [{number, x, y, z, description}], candidates [{kind, name, block, network, x, y,
//                             system, type, rim, sump}], lines [{handle, layer, system, vertices [[x, y, z]]}],
//                             options {radius, matchRadius, endTolerance, otherEndTolerance, angleTolerance}} -> the answer
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var json = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
if (args.Length >= 2 && args[0] == "read")
{
  var f = SurveyFileReader.Read(args[1]);
  Console.WriteLine(JsonSerializer.Serialize(new
  {
    f.Format, f.ShapeType, f.Encoding, f.Separator, f.CoordinateSystem, f.VerticalSystem, f.Fields, f.Columns, f.Warnings,
    records = f.Records.Select(r => new { r.Row, r.Name, r.X, r.Y, r.Z, r.Description, r.Problem, solution = f.Value(r, "solution"), rmsE = f.Value(r, "rmsE"), rmsZ = f.Value(r, "rmsZ") }),
  }, json));
  return 0;
}
if (args.Length >= 2 && args[0] == "interpret")
{
  var input = JsonNode.Parse(File.ReadAllText(args[1]))!.AsObject();
  var pts = input["points"]!.AsArray().Select(n => new SurveyPoint(n!["number"]?.GetValue<int>(), n["name"]?.GetValue<string>() ?? "", n["x"]!.GetValue<double>(), n["y"]!.GetValue<double>(), n["z"]!.GetValue<double>(), n["description"]!.GetValue<string>())).ToList();
  var cands = input["candidates"]!.AsArray().Select(n => new SurveyCandidate
  {
    Kind = n!["kind"]?.GetValue<string>() ?? "block", Name = n["name"]?.GetValue<string>(), Block = n["block"]?.GetValue<string>(), Network = n["network"]?.GetValue<string>(),
    X = n["x"]!.GetValue<double>(), Y = n["y"]!.GetValue<double>(), System = n["system"]?.GetValue<string>(), Type = n["type"]?.GetValue<string>(),
    Handle = n["handle"]?.GetValue<string>() ?? n["name"]?.GetValue<string>() ?? "", Layer = n["layer"]?.GetValue<string>() ?? "",
  }).ToList();
  var ends = input["lines"]!.AsArray().SelectMany(n => SurveyInterpreter.LineEnds(n!["vertices"]!.AsArray().Select(v => (v![0]!.GetValue<double>(), v[1]!.GetValue<double>(), v.AsArray().Count > 2 ? v[2]!.GetValue<double>() : 0.0)).ToList(),
    n["handle"]!.GetValue<string>(), n["layer"]?.GetValue<string>() ?? "", "file", n["system"]?.GetValue<string>())).ToList();
  var opt = new SurveyOptions();
  if (input["options"] is JsonObject o)
  {
    opt.Radius = o["radius"]?.GetValue<double>() ?? opt.Radius; opt.MatchRadius = o["matchRadius"]?.GetValue<double>() ?? opt.MatchRadius;
    opt.EndTolerance = o["endTolerance"]?.GetValue<double>() ?? opt.EndTolerance; opt.OtherEndTolerance = o["otherEndTolerance"]?.GetValue<double>() ?? opt.OtherEndTolerance;
    opt.AngleTolerance = o["angleTolerance"]?.GetValue<double>() ?? opt.AngleTolerance;
  }
  SurveyInterpreter.InferBlockSystems(cands, ends, opt.SystemTolerance);
  var (structures, unclustered, warnings) = SurveyInterpreter.Interpret(pts, cands, ends, opt);
  Console.WriteLine(JsonSerializer.Serialize(new { structures, unclustered, warnings }, json));
  return 0;
}

var failures = 0;
void Check(string name, bool ok, string detail = "")
{
  if (!ok) failures++;
  Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {name} {detail}");
}
var opts = new SurveyOptions();
var p1 = SurveyInterpreter.Parse("snb vg", opts);
Check("snb vg: code snb, system s, type nb, invert", p1 == ("snb", "s", "nb", "invert"), p1.ToString());
var p2 = SurveyInterpreter.Parse("Dsb lh", opts);
Check("Dsb lh: rim", p2 == ("dsb", "d", "sb", "rim"), p2.ToString());
var p3 = SurveyInterpreter.Parse("snb botten mitten", opts);
Check("snb botten mitten: bottom", p3.Role == "bottom", p3.ToString());
var p4 = SurveyInterpreter.Parse("dtb 4vägs vg", opts);
Check("dtb 4vägs vg: invert", p4 == ("dtb", "d", "tb", "invert"), p4.ToString());
var p5 = SurveyInterpreter.Parse("stb 400 lh", opts);
Check("stb 400 lh: rim", p5 == ("stb", "s", "tb", "rim"), p5.ToString());
var p6 = SurveyInterpreter.Parse("vg 150_i utg", opts);
Check("vg 150_i utg: no code", p6.Code == null && p6.Role == "invert", p6.ToString());
foreach (var (name, want) in new[] { ("BK_Bef_Spill", "s"), ("BK_Bef_Dag", "d"), ("BK_Bef_Vatten", "v"), ("BK_Bef_Dranering", "dr"), ("BK_Bef_Spill_Tryck", "s"),
  ("S - Spillvattenledning", "s"), ("SNB - Nedstigningsbrunn", "s"), ("DDB - Dagvattenbrunn", "d"), ("VSV - Servisventil", "v"), ("DRÄ - Dräneringsledning", "dr"),
  ("S_Main", "s"), ("D-serv", "d"), ("V_Main", "v"), ("bef|S - Spillvattenledning", "s") })
  Check($"system of {name}", SurveyInterpreter.SystemFromName(name) == want, SurveyInterpreter.SystemFromName(name) ?? "null");
foreach (var name in new[] { "BK_Bef_VA_Brunn", "Tom", "Baskarta|Bostad", "_NB", "_DB", "_SV", "Markörsymbol" })
  Check($"no system from {name}", SurveyInterpreter.SystemFromName(name) == null, SurveyInterpreter.SystemFromName(name) ?? "null");
foreach (var (name, want) in new[] { ("_NB", "nb"), ("_RB", "rb"), ("bef|_TB", "tb"), ("_DB", "db"), ("SNB - Nedstigningsbrunn", "nb"), ("VSV - Servisventil", "sv") })
  Check($"type of {name}", SurveyInterpreter.TypeFromName(name) == want, SurveyInterpreter.TypeFromName(name) ?? "null");
Check("type of Markörsymbol is unknown", SurveyInterpreter.TypeFromName("Markörsymbol") == null);
Check("sb and rb are the same type", SurveyInterpreter.SameType("sb", "rb"));
Check("ranges", SurveyInterpreter.Ranges(new uint[] { 105, 101, 102, 103, 110, 111 }) == "101-103,105,110-111", SurveyInterpreter.Ranges(new uint[] { 105, 101, 102, 103, 110, 111 }));
Check("parse ranges", SurveyInterpreter.ParseRanges("101-103, 105")!.SetEquals(new uint[] { 101, 102, 103, 105 }));
Check("parse ranges refuses >500", SurveyInterpreter.ParseRanges(">500") == null);

// A manhole with two pipes (west and north-east), surveyed lid + 2 inverts, and a gully block at the far end of one pipe.
var cands0 = new List<SurveyCandidate>
{
  new() { Kind = "block", Block = "_NB", Type = "nb", X = 100, Y = 100, Handle = "A" },
  new() { Kind = "block", Block = "_NB", Type = "nb", X = 60, Y = 100, Handle = "B" },
  new() { Kind = "block", Block = "_DB", Type = "db", X = 130, Y = 130, Handle = "C" },
  new() { Kind = "block", Block = "_NB", Type = "nb", X = 101.3, Y = 100.2, Handle = "D" },   // the other medium's manhole beside it
};
var lines0 = SurveyInterpreter.LineEnds(new List<(double, double, double)> { (100, 100, 0), (60, 100, 0) }, "L1", "BK_Bef_Spill", "t", "s")
  .Concat(SurveyInterpreter.LineEnds(new List<(double, double, double)> { (100, 100, 0), (130, 130, 0) }, "L2", "BK_Bef_Spill", "t", "s"))
  .Concat(SurveyInterpreter.LineEnds(new List<(double, double, double)> { (101.3, 100.2, 0), (101.3, 140, 0) }, "L3", "BK_Bef_Dag", "t", "d")).ToList();
SurveyInterpreter.InferBlockSystems(cands0, lines0, 0.8);
Check("block systems from the lines", cands0[0].System == "s" && cands0[1].System == "s" && cands0[3].System == "d", string.Join(",", cands0.Select(c => c.System)));
Check("a gully at a line end takes the line's system", cands0[2].System == "s" && cands0[2].SystemFrom == "lines", $"{cands0[2].System} {cands0[2].SystemFrom}");
var pts0 = new List<SurveyPoint>
{
  new(1, "1", 100.05, 100.02, 58.0, "snb lh"),
  new(2, "2", 99.6, 100.05, 55.40, "snb vg"),     // west: L1
  new(3, "3", 100.3, 100.35, 55.35, "snb vg"),    // north-east: L2
  new(4, "4", 101.35, 100.25, 57.9, "dnb lh"),
};
var (s0, u0, w0) = SurveyInterpreter.Interpret(pts0, cands0, lines0, opts);
Check("two structures", s0.Count == 2, s0.Count.ToString());
var snb = s0[0];
var match = (Dictionary<string, object?>)snb["match"]!;
Check("snb tied to A, not to the D manhole 1,3 m away", (string?)match["handle"] == "A", (string?)match["handle"] ?? "");
var inv = (List<Dictionary<string, object?>>)snb["inverts"]!;
string? PipeOf(int n) => ((Dictionary<string, object?>?)inv.First(i => (int?)i["number"] == n)["pipe"])?["handle"] as string;
Check("vg 2 to L1 (west), vg 3 to L2 (north-east)", PipeOf(2) == "L1" && PipeOf(3) == "L2", $"{PipeOf(2)} {PipeOf(3)}");
var other = (Dictionary<string, object?>)((Dictionary<string, object?>)inv.First(i => (int?)i["number"] == 2)["pipe"]!)["otherStructure"]!;
Check("L1's other structure is B", (string?)other["handle"] == "B", (string?)other["handle"] ?? "");
Check("rim is the lh point", (double?)snb["rim"] == 58.0, snb["rim"]?.ToString() ?? "");
Check("inverts sorted by elevation", (int?)inv[0]["number"] == 3, inv[0]["number"]?.ToString() ?? "");
var dnb = s0[1];
Check("dnb tied to D (system d)", (string?)((Dictionary<string, object?>)dnb["match"]!)["handle"] == "D");
// ---- C245 (N11): text rows as importCogoPoints reads them
var d1 = SurveyFileReader.ReadData("1 6239500.10 214150.20 55.30 snb vg pp\n2 6239501.00 214151.00 55.10 dnb lh", "pnezd");
Check("pnezd: x = easting (3rd column), y = northing (2nd)", d1.Records[0].X == 214150.2 && d1.Records[0].Y == 6239500.1 && d1.Records[0].Z == 55.3, $"{d1.Records[0].X} {d1.Records[0].Y}");
Check("pnezd: the whole description", d1.Records[0].Description == "snb vg pp", d1.Records[0].Description);
var d2 = SurveyFileReader.ReadData("1;214150,20;6239500,10;55,30;snb vg", "penz");
Check("penz with semicolons: decimal comma, x = easting", d2.Records[0].X == 214150.2 && d2.Records[0].Y == 6239500.1 && d2.Records[0].Z == 55.3 && d2.Records[0].Description == "snb vg", $"{d2.Records[0].X} {d2.Records[0].Y} {d2.Records[0].Z} '{d2.Records[0].Description}'");
var d3 = SurveyFileReader.ReadData("214150.2,6239500.1,55.3,stb 400, vg", "xyzd");
Check("xyzd with commas: the description keeps the columns after the coordinates", d3.Records[0].X == 214150.2 && d3.Records[0].Description == "stb 400,vg", d3.Records[0].Description);

// ---- C245: PXY (GeoPad), as the earlier Python PXY reader reads it
var pxyText = "XYZ-COORD-FILE  ,V1.00,2026-04-24                                         ,\r\n                                        ,                                 ,\r\n"
  + "2             6100100.1234 150100.5678    140.1192 vav        lh          ,\r\n"
  + "1             6100200.2345 150200.6789    136.8390 vav        lh          ,\r\n"
  + "2             6100300.3456 150300.7890    135.8881 DNB        vg 300_I BTG,\r\n";
var px = SurveyFileReader.ReadData(pxyText, null);
Check("pxy detected from the header", px.Format == "pxy" && px.HeaderDate == "2026-04-24", $"{px.Format} {px.HeaderDate}");
Check("pxy: three rows, X north / Y east", px.Records.Count == 3 && px.Records[0].X == 150100.5678 && px.Records[0].Y == 6100100.1234, $"{px.Records.Count} {px.Records[0].X} {px.Records[0].Y}");
Check("pxy: description folded, remark kept", px.Records[0].Description == "vav lh" && px.Records[2].Description == "DNB vg 300_I BTG", $"'{px.Records[0].Description}' '{px.Records[2].Description}'");
Check("pxy: names as in the file (2 twice)", string.Join(",", px.Records.Select(r => r.Name)) == "2,1,2", string.Join(",", px.Records.Select(r => r.Name)));
var tmp = Path.Combine(Path.GetTempPath(), "surveymath_check_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmp);
try
{
  var zipPath = Path.Combine(tmp, "proj.zip");
  using (var z = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
  {
    using (var w = new StreamWriter(z.CreateEntry("proj/260424_1258.pxy").Open(), System.Text.Encoding.Latin1)) w.Write(pxyText.Replace("vav", "väv"));
    using (var w = new StreamWriter(z.CreateEntry("proj/Sweref 99 13 30 RH2000_SWEN17.lok").Open())) w.Write("// SBG Loc file\r\n7\r\nSweref 99 13 30 / RH2000 (SWEN17)\r\n// Gtr from local\r\n0\r\n");
    using (var w = new StreamWriter(z.CreateEntry("proj/project.cnf").Open())) w.Write("[Main]\r\n");
  }
  var zf = SurveyFileReader.Read(zipPath);
  Check("zip: the one .pxy read, Windows-1252", zf.Format == "pxy" && zf.Entry == "proj/260424_1258.pxy" && zf.Records.Count == 3 && zf.Records[0].Description == "väv lh" && zf.Encoding == "windows-1252", $"{zf.Format} {zf.Entry} {zf.Records.Count} '{zf.Records[0].Description}' {zf.Encoding}");
  Check("zip: coordinate system from the .lok", zf.CoordinateSystem == "Sweref 99 13 30" && zf.VerticalSystem == "RH2000 (SWEN17)" && zf.CoordinateSystemFrom == "lok", $"{zf.CoordinateSystem} | {zf.VerticalSystem} | {zf.CoordinateSystemFrom}");
}
finally { Directory.Delete(tmp, true); }
// optional: a real GeoPad project backup (SURVEY_SAMPLE_ZIP)
var RealZip = Environment.GetEnvironmentVariable("SURVEY_SAMPLE_ZIP") ?? "";
if (RealZip.Length > 0 && File.Exists(RealZip))
{
  var rz = SurveyFileReader.Read(RealZip);
  var dups = rz.Records.GroupBy(r => r.Name).Count(g => g.Count() > 1);
  Check($"{RealZip}: read, numbers repeat ({rz.Records.Count} rows, {dups} numbers more than once)", rz.Records.Count > 10 && dups > 0 && rz.CoordinateSystem == "Sweref 99 13 30", $"{rz.Records.Count} {dups} {rz.CoordinateSystem} {rz.VerticalSystem}");
}

// ---- C247 (N10): sizes and crown points
var ps1 = SurveyInterpreter.ParseSize("stb 400 vg", opts);
Check("stb 400 vg: 400 is the structure's size", ps1 == (400.0, "structure", false), ps1.ToString());
var ps2 = SurveyInterpreter.ParseSize("DNB vg 300_I BTG", opts);
Check("DNB vg 300_I BTG: pipe 300 inner", ps2 == (300.0, "pipe", true), ps2.ToString());
var ps3 = SurveyInterpreter.ParseSize("dtb 4vägs vg", opts);
Check("dtb 4vägs vg: no size", ps3.SizeMm == null, ps3.ToString());
var pc = SurveyInterpreter.Parse("SSB INKOMMANDE SSERV HJ", opts);
Check("SSB INKOMMANDE SSERV HJ: crown", pc == ("ssb", "s", "sb", "crown"), pc.ToString());
var pm = SurveyInterpreter.Parse("mark", opts);
Check("mark: ground", pm.Role == "ground" && pm.Code == null, pm.ToString());
var candN = new List<SurveyCandidate> { new() { Kind = "structure", Name = "SNB1", Network = "S", Type = "nb", System = "s", X = 100, Y = 100, Handle = "N1", Rim = 58 } };
candN[0].Links.Add(new SurveyLink { Kind = "pipe", Network = "S", Name = "P1", Handle = "P1", System = "s", X = 100, Y = 100, Z = 55.6, FarX = 60, FarY = 100, BearingDeg = 180, Invert = 55.5, DiameterMm = 200, InnerDiameterM = 0.18 });
var (sN, _, _) = SurveyInterpreter.Interpret(new List<SurveyPoint> { new(10, "10", 100, 100, 58.02, "snb lh"), new(11, "11", 99.7, 100, 55.69, "snb hj") }, candN, new List<SurveyLink>(), opts);
var invN = ((List<Dictionary<string, object?>>)sN[0]["inverts"]!)[0];
Check("crown 55.69 on a pipe of inner 0.18: invert 55.51, invertDiff 0.01", (double?)invN["invertFromCrown"] == 55.51 && (string?)invN["invertFromCrownBasis"] == "pipe" && (double?)((Dictionary<string, object?>)invN["pipe"]!)["invertDiff"] == 0.01, $"{invN["invertFromCrown"]} {invN["invertFromCrownBasis"]} {((Dictionary<string, object?>?)invN["pipe"])?["invertDiff"]}");
Check("connectedNotSurveyed 0 (the one pipe has its point)", (int?)sN[0]["connectedNotSurveyed"] == 0, sN[0]["connectedNotSurveyed"]?.ToString() ?? "null");
var (sA, _, _) = SurveyInterpreter.Interpret(new List<SurveyPoint> { new(20, "20", 100, 100, 55.0, "snb lh"), new(21, "21", 99.7, 100, 55.2, "snb vg") }, candN, new List<SurveyLink>(), opts);
Check("an invert above the lid is flagged", sA[0]["invertAboveRim"] is List<int?> l && l.SequenceEqual(new int?[] { 21 }), string.Join(",", (sA[0]["invertAboveRim"] as List<int?>) ?? new List<int?>()));

// ---- C246 (analysis 7): plausibility checks
var chkPts = new List<SurveyPoint>
{
  new(101, "1", 100, 100, 58.0, "snb lh"), new(102, "2", 99.6, 100, 55.4, "snb vg"),
  new(103, "3", 99.61, 100.01, 55.41, "snb vg"),          // the same invert measured twice
  new(104, "4", 200, 200, 57.0, "dnb vg"),                // no lid in this structure
  new(105, "5", 300, 300, 56.0, "stb lh"), new(106, "6", 300.05, 300, 56.2, "stb vg"),   // invert above the lid
  new(107, "7", 400, 400, 55.0, "dsb lh"), new(108, "8", 400, 400, 53.9, "dsb vg"),      // same plan position, other height: not a duplicate
};
var chk = SurveyChecks.Run(chkPts, new Dictionary<int, double> { [101] = 0.012, [104] = 0.041 }, opts, 0.05, 0.03);
var dupL = (List<Dictionary<string, object?>>)chk["duplicates"]!;
Check("checks: one duplicate (102/103), not the lid over the invert", dupL.Count == 1 && ((string[])dupL[0]["numbers"]!).SequenceEqual(new[] { "102", "103" }), string.Join("; ", dupL.Select(x => string.Join("/", (string[])x["numbers"]!))));
Check("checks: invert above the lid in stb 105", ((List<Dictionary<string, object?>>)chk["invertAboveRim"]!).Select(x => x["number"]).SequenceEqual(new object?[] { "106" }));
Check("checks: dnb 104 without a lid", ((List<Dictionary<string, object?>>)chk["invertWithoutRim"]!).Select(x => x["structure"]).SequenceEqual(new object?[] { "dnb 104" }));
Check("checks: elevation RMS 0.041 over 0.03", ((List<Dictionary<string, object?>>)chk["rmsZOver"]!).Select(x => x["number"]).SequenceEqual(new object?[] { "104" }));

// ---- C248: the code table of the rule profile
// optional: a rule profile with a bas.inmatning code table (RULE_PROFILE)
var ProfilePath = Environment.GetEnvironmentVariable("RULE_PROFILE") ?? "";
if (ProfilePath.Length > 0 && File.Exists(ProfilePath))
{
  var inm = (JsonObject)JsonNode.Parse(File.ReadAllText(ProfilePath))!["bas"]!["inmatning"]!;
  var codes = SurveyCodeTable.Codes(inm);
  Check("table: codes with system and type", codes.Count >= 20 && codes.Any(c => (string)c!["code"]! == "vbp" && (string)c["system"]! == "v" && (string)c["type"]! == "bp"), codes.Count.ToString());
  var sbp = SurveyCodeTable.StyleByPrefix(inm);
  Check("table: snb -> PUNKT-INM-S + 'Punkt- Nummer Höjd Kod S'", (string?)sbp["snb"]?["layer"] == "PUNKT-INM-S" && (string?)sbp["snb"]?["labelStyle"] == "Punkt- Nummer Höjd Kod S", sbp["snb"]?.ToJsonString() ?? "");
  Check("table: *lh and *gh on their own layers", (string?)sbp["*lh"]?["layer"] == "PUNKT-INM-LOCK" && (string?)sbp["*hjässa"]?["layer"] == "PUNKT-INM-HJASSA", $"{sbp["*lh"]?.ToJsonString()} {sbp["*hjässa"]?.ToJsonString()}");
  var lay = SurveyCodeTable.Layers(inm);
  Check("table: S red 1, D green 3, V blue 5, lid off and not plotted", (int?)lay["PUNKT-INM-S"]?["color"] == 1 && (int?)lay["PUNKT-INM-D-TEXT"]?["color"] == 3 && (int?)lay["PUNKT-INM-V"]?["color"] == 5 && (bool?)lay["PUNKT-INM-LOCK"]?["on"] == false && (bool?)lay["PUNKT-INM-LOCK"]?["plot"] == false, lay.ToJsonString()[..Math.Min(300, lay.ToJsonString().Length)]);
  var cop = SurveyCodeTable.LabelStyleCopies(inm);
  Check("table: three label style copies with text layers", cop.Count == 3 && cop.Any(c => (string)c!["name"]! == "Punkt- Nummer Höjd Kod D" && (string)c["layer"]! == "PUNKT-INM-D-TEXT"), cop.ToJsonString());
  var w = SurveyCodeTable.Words(inm);
  Check("table: words per role", w["invert"].SequenceEqual(new[] { "vg" }) && w["rim"].Contains("lock") && w["crown"].Contains("hj"), string.Join(" | ", w.Select(kv => kv.Key + ":" + string.Join(",", kv.Value))));
  var keyObjs = SurveyCodeTable.DescriptionKeys(inm, "anycase");
  var keys = keyObjs.Select(k => (string)k!["code"]!).ToList();
  var snbKey = keyObjs.First(k => (string)k!["code"]! == "[sS][nN][bB]*")!;
  Check("table: one any-case key per code, snb -> PUNKT-INM-S, Generell, the S copy", keys.Count == codes.Count && (string?)snbKey["layer"] == "PUNKT-INM-S" && (string?)snbKey["pointStyle"] == "Generell" && (string?)snbKey["labelStyle"] == "Punkt- Nummer Höjd Kod S", $"{keys.Count} {snbKey.ToJsonString()}");
  var vkeys = SurveyCodeTable.DescriptionKeys(inm, "variants").Select(k => (string)k!["code"]!).ToList();
  Check("table: variants snb*, SNB*, Snb*", vkeys.Count == 3 * codes.Count && vkeys.Contains("SNB*") && vkeys.Contains("Dsb*"), vkeys.Count.ToString());
  // the table's codes and words give the same structures as the built-in lists on a real survey's codes
  var o2 = new SurveyOptions { InvertWords = w["invert"].Concat(w["bottom"]).ToArray(), BottomWords = w["bottom"].ToArray(), RimWords = w["rim"].ToArray(), CrownWords = w["crown"].ToArray(), GroundWords = w["ground"].ToArray(), Codes = new HashSet<string>() };
  foreach (var c in codes) o2.CodeMap[(string)c!["code"]!] = ((string)c["system"]!, (string)c["type"]!);
  foreach (var desc in new[] { "snb vg", "Dsb lh", "snb botten mitten", "dtb 4vägs vg", "stb 400 lh", "vsv lh", "ssb lh" })
    Check($"table parse = built-in parse: {desc}", SurveyInterpreter.Parse(desc, o2) == SurveyInterpreter.Parse(desc, opts), $"{SurveyInterpreter.Parse(desc, o2)} {SurveyInterpreter.Parse(desc, opts)}");
}

// ---- C246 (N1): the quality fields of Emlid's shapefile
// optional: an Emlid Flow shapefile with two antenna heights, 69 points at 4.095 and 36 at 5.095 (SURVEY_SAMPLE_SHP)
var SampleShp = Environment.GetEnvironmentVariable("SURVEY_SAMPLE_SHP") ?? "";
if (SampleShp.Length > 0 && File.Exists(SampleShp))
{
  var sample = SurveyFileReader.Read(SampleShp);
  Check("sample: antenna height, tilt, samples and baseline fields", sample.Columns["antennaHeight"] == "Antenna ht" && sample.Columns["tilt"] == "Tilt angle" && sample.Columns["samples"] == "Samples" && sample.Columns["baseline"] == "Baseline", string.Join(", ", sample.Columns.Where(c => c.Key is "antennaHeight" or "tilt" or "samples" or "baseline").Select(c => $"{c.Key}={c.Value}")));
  var heights = sample.Records.Select(r => sample.Value(r, "antennaHeight")).GroupBy(v => v).ToDictionary(g => g.Key ?? "", g => g.Count());
  Check("sample: 4.095 on 69 points, 5.095 on 36", heights.GetValueOrDefault("4.095") == 69 && heights.GetValueOrDefault("5.095") == 36, string.Join(", ", heights.Select(kv => $"{kv.Key}: {kv.Value}")));
}
Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
