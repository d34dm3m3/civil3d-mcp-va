using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>C224 (F5, 2026-11-24): the declarative level of syncPipeNetwork. Polylines split into pipes and break
/// points with stable names, parts inserted on a line or a pipe (valves), branches where a line's end lies on another
/// line, and elevation rules: gravity pipes graded upstream from outlets, pressure pipes at a depth below the surface in
/// every node. Use case: project scripts computed all of this in Python (gravity grading, pressure depths, valves on
/// lines, branches, services) before calling syncPipeNetwork and wrote the node elevations to a side file; three
/// projects did the same.</summary>
public static partial class PipeNetworkCommands
{
  // the spec model, the expansion of polylines and insert, and the C256 names: NetworkSpecExpand.cs

  private static double? Num(JsonObject o, string key) => o[key] is JsonValue v ? v.GetValue<double>() : null;
  private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

  private static readonly HashSet<string> Junctions = new(StringComparer.OrdinalIgnoreCase) { "invert", "centered", "crown" };

  private static string? ReadJunction(JsonObject o, string what)
  {
    var j = Str(o, "junction");
    if (j != null && !Junctions.Contains(j))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{what}.junction must be invert, centered or crown. Nothing was changed.");
    return j?.ToLowerInvariant();
  }

  /// <summary>Reads structures, pipes, polylines, insert and outlets with the rule parameters.</summary>
  private static SpecModel ParseSpec(JsonObject? parameters)
  {
    var m = new SpecModel
    {
      Snap = PluginRuntime.GetOptionalDouble(parameters, "snapTolerance") ?? 0.30,
      NodeTolerance = PluginRuntime.GetOptionalDouble(parameters, "nodeTolerance") ?? 0.01,
      DropStraight = PluginRuntime.GetOptionalDouble(parameters, "dropStraight") ?? 0.0,
      DropBend = PluginRuntime.GetOptionalDouble(parameters, "dropBend") ?? 0.0,
      BendDeg = PluginRuntime.GetOptionalDouble(parameters, "bendThresholdDeg") ?? 10.0,
    };
    var junction = PluginRuntime.GetOptionalString(parameters, "junction");
    if (junction != null && !Junctions.Contains(junction))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "junction must be invert, centered or crown. Nothing was changed.");
    m.Junction = junction?.ToLowerInvariant() ?? ((PluginRuntime.GetOptionalBool(parameters, "crownToCrown") ?? false) ? "crown" : "invert");
    if (!(m.NodeTolerance > 0) || m.Snap < 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "nodeTolerance must be > 0 and snapTolerance >= 0. Nothing was changed.");

    var sArr = (PluginRuntime.GetParameter(parameters, "structures") as JsonArray) ?? new JsonArray();
    for (var i = 0; i < sArr.Count; i++)
    {
      if (sArr[i] is not JsonObject o || Str(o, "name") is not string nm || Str(o, "partName") is not string pn || o["x"] == null || o["y"] == null)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"structures[{i}] needs name, partName, x and y. Nothing was changed.");
      m.Structures.Add(new SpecStructure
      {
        Name = nm, PartName = pn, Dia = Num(o, "structureDiameter"), X = Num(o, "x")!.Value, Y = Num(o, "y")!.Value,
        Rim = Num(o, "rim"), Sump = Num(o, "sump"), Depth = Num(o, "depthBelowSurface"),
      });
    }
    var pArr = (PluginRuntime.GetParameter(parameters, "pipes") as JsonArray) ?? new JsonArray();
    for (var i = 0; i < pArr.Count; i++)
    {
      if (pArr[i] is not JsonObject o || Str(o, "name") is not string nm || Str(o, "partName") is not string pn)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"pipes[{i}] needs name and partName. Nothing was changed.");
      var p = new SpecPipe
      {
        Name = nm, PartName = pn, Dia = Num(o, "diameter"), StartStructure = Str(o, "startStructure"), EndStructure = Str(o, "endStructure"),
        StartXY = o["start"] == null ? null : ReadXY(o["start"], $"pipes[{i}].start"), EndXY = o["end"] == null ? null : ReadXY(o["end"], $"pipes[{i}].end"),
        StartInvert = Num(o, "startInvert"), EndInvert = Num(o, "endInvert"), StartZ = Num(o, "startZ"), EndZ = Num(o, "endZ"),
        Slope = Num(o, "slopePermille"), CenterDepth = Num(o, "centerDepth"), Junction = ReadJunction(o, $"pipes[{i}]"),
      };
      if ((p.StartStructure == null && p.StartXY == null) || (p.EndStructure == null && p.EndXY == null))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"pipes[{i}] ({nm}): each end needs a structure or a point. Nothing was changed.");
      if (p.Explicit && ((p.StartInvert == null && p.StartZ == null) || (p.EndInvert == null && p.EndZ == null)))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"pipes[{i}] ({nm}): give startInvert or startZ, and endInvert or endZ. Nothing was changed.");
      if (p.Explicit && p.Slope != null)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"pipes[{i}] ({nm}): give either slopePermille or the end heights, not both. Nothing was changed.");
      if (p.Slope != null && (p.StartStructure == null || p.EndStructure == null))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"pipes[{i}] ({nm}): a graded pipe (slopePermille) needs a structure at both ends. Nothing was changed.");
      m.Pipes.Add(p);
    }
    var lArr = (PluginRuntime.GetParameter(parameters, "polylines") as JsonArray) ?? new JsonArray();
    for (var i = 0; i < lArr.Count; i++)
    {
      if (lArr[i] is not JsonObject o || Str(o, "name") is not string nm || Str(o, "partName") is not string pn || o["points"] is not JsonArray pts || pts.Count < 2)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"polylines[{i}] needs name, partName and at least two points. Nothing was changed.");
      var line = new SpecLine
      {
        Name = nm, PartName = pn, Dia = Num(o, "diameter"), NodePrefix = Str(o, "nodePrefix") ?? nm + "-BP", NodePart = Str(o, "nodePartName") ?? "Brytpunkt",
        PipeFormat = Str(o, "pipeNameFormat") ?? "{name}-{seg:02d}", Slope = Num(o, "slopePermille"), CenterDepth = Num(o, "centerDepth"),
        Junction = ReadJunction(o, $"polylines[{i}]"),
      };
      for (var k = 0; k < pts.Count; k++)
      {
        var (x, y) = ReadXY(pts[k], $"polylines[{i}].points[{k}]");
        line.Pts.Add(new SpecLinePoint { X = x, Y = y, Orig = true });
      }
      m.Lines.Add(line);
    }
    var iArr = (PluginRuntime.GetParameter(parameters, "insert") as JsonArray) ?? new JsonArray();
    for (var i = 0; i < iArr.Count; i++)
    {
      if (iArr[i] is not JsonObject o || o["at"] == null || Str(o, "partName") is not string pn)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"insert[{i}] needs at {{x, y}} and partName. Nothing was changed.");
      var (x, y) = ReadXY(o["at"], $"insert[{i}].at");
      var pipe = Str(o, "pipe");
      var line = Str(o, "line") ?? Str(o, "polyline");
      if (pipe != null && line != null)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"insert[{i}]: give pipe or line, not both. Nothing was changed.");
      m.Inserts.Add(new SpecInsert(i, pipe, line, x, y, pn, Str(o, "name"), Num(o, "structureDiameter"), Num(o, "snap"), Str(o, "newPipeName")));
    }
    var oArr = (PluginRuntime.GetParameter(parameters, "outlets") as JsonArray) ?? new JsonArray();
    for (var i = 0; i < oArr.Count; i++)
    {
      if (oArr[i] is not JsonObject o || Str(o, "structure") is not string st)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"outlets[{i}] needs structure (and invert, except for a downstream end). Nothing was changed.");
      m.Outlets.Add(new SpecOutlet(st, Num(o, "invert")));
    }
    if (m.Outlets.Count > 0 && m.Outlets.All(o => o.Invert == null))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "At least one outlet needs an invert. Nothing was changed.");
    return m;
  }

  // ---------- elevation rules ----------

  private sealed record HeightResult(List<Dictionary<string, object?>> Nodes, List<Dictionary<string, object?>> Pipes);

  /// <summary>Fills the heights of pipes without given heights. Graded pipes (slopePermille): from the outlets with an
  /// invert upstream, through every graded pipe whose other end is not yet known: invert at the known structure = its
  /// outgoing invert + the drop through it (dropStraight or dropBend by the horizontal deviation over bendThresholdDeg,
  /// none in break points and fittings; at least the junction offset: centered (D out - d in) / 2, crown D out - d in), then
  /// + slope x the centre-to-centre length. An outlet without invert is a downstream end: the run of graded pipes from
  /// it back to the first structure with three or more graded pipes (or an outlet) is graded downhill from there.
  /// Pressure pipes: the centre at a structure with depthBelowSurface is its rim (given or the surface) - depth; else
  /// the pipe's centerDepth below the rim or surface at that end. Structures without a given sump get the lowest invert
  /// at them (graded) or the centre (depth; Civil lowers the sump to the lowest pipe invert).</summary>
  private static HeightResult ApplyHeightRules(SpecModel m, CivilSurface? surface, Func<string, (double X, double Y, double Rim, string Family)?> existing,
    Func<SpecPipe, double> inner)
  {
    var sByName = m.Structures.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
    foreach (var dup in m.Structures.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Structure name '{dup.Key}' is used twice (given and from a polyline or insert). Nothing was changed.");
    (double X, double Y) XYn(string n) => sByName.TryGetValue(n, out var s) ? (s.X, s.Y)
      : existing(n) is { } e ? (e.X, e.Y) : throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Structure '{n}' is neither given nor in the network. Nothing was changed.");
    string Family(string n) => sByName.TryGetValue(n, out var s) ? s.PartName : existing(n)?.Family ?? "";
    double? Ground(double x, double y) => SurfaceZ(surface, x, y);
    double RimOf(string n)
    {
      if (sByName.TryGetValue(n, out var s))
      {
        s.Rim ??= Ground(s.X, s.Y) ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Structure '{s.Name}': no rim given and no surface elevation at ({s.X:F2}, {s.Y:F2}). Nothing was changed.");
        return s.Rim.Value;
      }
      return existing(n)?.Rim ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Structure '{n}' is neither given nor in the network. Nothing was changed.");
    }
    var nodeOut = new List<Dictionary<string, object?>>();
    var pipeOut = new List<Dictionary<string, object?>>();

    // graded network
    var graded = m.Pipes.Where(p => p.Slope != null).ToList();
    var outInv = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    var pipeInv = new Dictionary<SpecPipe, (string Down, double DownInv, string Up, double UpInv)>();
    if (graded.Count > 0)
    {
      if (m.Outlets.Count == 0)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{graded.Count} pipes have slopePermille but no outlets are given. Nothing was changed.");
      var adj = new Dictionary<string, List<SpecPipe>>(StringComparer.OrdinalIgnoreCase);
      foreach (var p in graded)
        foreach (var n in new[] { p.StartStructure!, p.EndStructure! })
          (adj.TryGetValue(n, out var l) ? l : adj[n] = new List<SpecPipe>()).Add(p);
      string Other(SpecPipe p, string n) => string.Equals(p.StartStructure, n, StringComparison.OrdinalIgnoreCase) ? p.EndStructure! : p.StartStructure!;
      double Len(SpecPipe p) { var a = XYn(p.StartStructure!); var b = XYn(p.EndStructure!); return Dist(a.X, a.Y, b.X, b.Y); }
      var outPipe = new Dictionary<string, SpecPipe?>(StringComparer.OrdinalIgnoreCase);
      double Drop(string node, SpecPipe pin, SpecPipe? pout)
      {
        if (pout == null) return 0;
        var fall = 0.0;
        if (!InlineFamilies.Contains(Family(node)))
        {
          var c = XYn(node); var u = XYn(Other(pin, node)); var d = XYn(Other(pout, node));
          double ix = c.X - u.X, iy = c.Y - u.Y, ox = d.X - c.X, oy = d.Y - c.Y;
          var li = Math.Sqrt(ix * ix + iy * iy); var lo = Math.Sqrt(ox * ox + oy * oy);
          var dev = li < 1e-9 || lo < 1e-9 ? 0 : Math.Acos(Math.Clamp((ix * ox + iy * oy) / (li * lo), -1, 1)) * 180 / Math.PI;
          fall = dev > m.BendDeg ? m.DropBend : m.DropStraight;
        }
        var din = inner(pin); var dout = inner(pout);
        var off = (pin.Junction ?? m.Junction) switch { "crown" => dout - din, "centered" => (dout - din) / 2, _ => 0.0 };
        return Math.Max(fall, Math.Max(0, off));
      }
      foreach (var o in m.Outlets)
        if (!adj.ContainsKey(o.Structure))
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Outlet '{o.Structure}' has no graded pipe. Nothing was changed.");
      var invertOutlets = m.Outlets.Where(o => o.Invert != null).ToList();
      var isOutlet = new HashSet<string>(m.Outlets.Select(o => o.Structure), StringComparer.OrdinalIgnoreCase);
      // downstream ends: the run back to the first junction
      var sinkRuns = new List<(string Junction, List<SpecPipe> Run)>();
      var sinkPipes = new HashSet<SpecPipe>();
      foreach (var o in m.Outlets.Where(o => o.Invert == null))
      {
        var run = new List<SpecPipe>();
        var cur = o.Structure;
        SpecPipe? prev = null;
        while (true)
        {
          var next = adj[cur].Where(p => p != prev).ToList();
          if (cur != o.Structure && (adj[cur].Count >= 3 || isOutlet.Contains(cur))) break;
          if (next.Count != 1)
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Outlet '{o.Structure}' without invert must end a single run of graded pipes ('{cur}' has {next.Count} further). Nothing was changed.");
          run.Add(next[0]);
          prev = next[0];
          cur = Other(next[0], cur);
          if (run.Count > graded.Count)
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Outlet '{o.Structure}' without invert lies on a loop. Nothing was changed.");
        }
        run.Reverse();   // from the junction down to the outlet
        sinkRuns.Add((cur, run));
        foreach (var p in run) sinkPipes.Add(p);
      }
      var queue = new Queue<string>();
      foreach (var o in invertOutlets) { outInv[o.Structure] = o.Invert!.Value; outPipe[o.Structure] = null; queue.Enqueue(o.Structure); }
      var loops = new List<SpecPipe>();
      while (queue.Count > 0)
      {
        var s = queue.Dequeue();
        foreach (var p in adj[s])
        {
          if (pipeInv.ContainsKey(p) || sinkPipes.Contains(p) || outPipe[s] == p) continue;
          var u = Other(p, s);
          if (outInv.ContainsKey(u)) { if (!loops.Contains(p)) loops.Add(p); continue; }
          var down = outInv[s] + Drop(s, p, outPipe[s]);
          var up = down + p.Slope!.Value / 1000 * Len(p);
          pipeInv[p] = (s, down, u, up);
          outInv[u] = up;
          outPipe[u] = p;
          queue.Enqueue(u);
        }
      }
      foreach (var (j, run) in sinkRuns)
      {
        if (!outInv.TryGetValue(j, out var inv))
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"The downstream run from '{j}' is not reached from an outlet with invert. Nothing was changed.");
        var cur = j;
        SpecPipe? pin = null;
        foreach (var p in run)
        {
          var start = pin == null ? inv : inv - Drop(cur, pin, p);
          var n = Other(p, cur);
          var end = start - p.Slope!.Value / 1000 * Len(p);
          pipeInv[p] = (n, end, cur, start);
          outInv[n] = end;
          outPipe[n] = null;
          cur = n; inv = end; pin = p;
        }
      }
      foreach (var p in loops.Where(p => !pipeInv.ContainsKey(p)))
      {
        var a = p.StartStructure!; var b = p.EndStructure!;
        var (down, up) = outInv[a] <= outInv[b] ? (a, b) : (b, a);
        pipeInv[p] = (down, outInv[down], up, outInv[up]);
        m.Warnings.Add($"Pipe '{p.Name}' closes a loop: it runs between the inverts its structures got from other pipes ({outInv[down]:F3} to {outInv[up]:F3}), not at its slopePermille.");
      }
      var unreached = graded.Where(p => !pipeInv.ContainsKey(p)).Select(p => p.Name).ToList();
      if (unreached.Count > 0)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Graded pipes not connected to an outlet: {string.Join(", ", unreached)}. Nothing was changed.");
      foreach (var p in graded)
      {
        var g = pipeInv[p];
        var startIsDown = string.Equals(p.StartStructure, g.Down, StringComparison.OrdinalIgnoreCase);
        p.StartInvert = startIsDown ? g.DownInv : g.UpInv;
        p.EndInvert = startIsDown ? g.UpInv : g.DownInv;
        var L = Len(p);
        pipeOut.Add(new Dictionary<string, object?> { ["name"] = p.Name, ["rule"] = "graded", ["down"] = g.Down, ["up"] = g.Up,
          ["invertDown"] = Math.Round(g.DownInv, 4), ["invertUp"] = Math.Round(g.UpInv, 4), ["length"] = Math.Round(L, 3),
          ["slopePermille"] = Math.Round(L < 1e-9 ? 0 : (g.UpInv - g.DownInv) / L * 1000, 2) });
      }
      foreach (var (n, inv) in outInv)
      {
        var low = pipeInv.Values.Where(g => string.Equals(g.Down, n, StringComparison.OrdinalIgnoreCase)).Select(g => g.DownInv)
          .Concat(pipeInv.Values.Where(g => string.Equals(g.Up, n, StringComparison.OrdinalIgnoreCase)).Select(g => g.UpInv)).Append(inv).Min();
        if (sByName.TryGetValue(n, out var s)) s.Sump ??= low;
        var rim = RimOf(n);
        nodeOut.Add(new Dictionary<string, object?> { ["name"] = n, ["rule"] = "graded", ["rim"] = Math.Round(rim, 4), ["invert"] = Math.Round(low, 4),
          ["depth"] = Math.Round(rim - low, 3), ["outlet"] = isOutlet.Contains(n) ? true : null, ["inExisting"] = sByName.ContainsKey(n) ? null : true });
      }
    }

    // depth below the surface (pressure pipes)
    var centre = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    foreach (var s in m.Structures.Where(s => s.Depth != null && !outInv.ContainsKey(s.Name)))
    {
      var z = RimOf(s.Name) - s.Depth!.Value;
      centre[s.Name] = z;
      s.Sump ??= z;
      nodeOut.Add(new Dictionary<string, object?> { ["name"] = s.Name, ["rule"] = "depth", ["rim"] = Math.Round(s.Rim!.Value, 4), ["centre"] = Math.Round(z, 4),
        ["depth"] = s.Depth });
    }
    foreach (var p in m.Pipes.Where(p => p.Slope == null && !p.Explicit))
    {
      double EndZ(string? st, (double X, double Y)? xy, string which)
      {
        if (st != null && centre.TryGetValue(st, out var z)) return z;
        if (p.CenterDepth != null)
        {
          if (st != null) return RimOf(st) - p.CenterDepth.Value;
          var g = Ground(xy!.Value.X, xy.Value.Y) ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Pipe '{p.Name}': no surface elevation at its {which}. Nothing was changed.");
          return g - p.CenterDepth.Value;
        }
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Pipe '{p.Name}' has no height at its {which}: give startInvert/startZ and endInvert/endZ, slopePermille with outlets, centerDepth, or depthBelowSurface on the structure. Nothing was changed.");
      }
      p.StartZ = EndZ(p.StartStructure, p.StartXY, "start");
      p.EndZ = EndZ(p.EndStructure, p.EndXY, "end");
      pipeOut.Add(new Dictionary<string, object?> { ["name"] = p.Name, ["rule"] = "depth", ["startZ"] = Math.Round(p.StartZ.Value, 4), ["endZ"] = Math.Round(p.EndZ.Value, 4) });
    }
    return new HeightResult(nodeOut, pipeOut);
  }
}
