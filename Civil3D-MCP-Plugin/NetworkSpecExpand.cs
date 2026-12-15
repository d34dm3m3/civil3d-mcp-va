using System.Text.RegularExpressions;

namespace Civil3DMcpPlugin;

/// <summary>C224 spec model and the expansion of polylines, insert and branches into structures and pipes (moved here
/// from NetworkSpecCommands.cs), and C256 (2026-11-26) stable names for the parts the polylines make. Plain C# without
/// Civil types, so tools/networknaming_check runs the expansion offline.
/// C256 need: C224 named a polyline's pipes by segment index and its nodes by a counter per prefix, so a corner added
/// in the middle of a line (a test: one point added in one water line) renamed every later part: the names moved to
/// other places, the sync moved six structures and created and deleted parts, and the sheets' labels and profiles that
/// point at pipe names would have followed the wrong pipes. A user's spec had a doubled first point in one line only
/// to keep the pipe numbers.</summary>
public static partial class PipeNetworkCommands
{
  // ---------- spec model (mutable while the spec is expanded) ----------

  internal sealed class SpecStructure
  {
    public string Name = "";
    public string PartName = "";
    public double? Dia;
    public double X, Y;
    public double? Rim, Sump, Depth;
    public string Origin = "structures";
    // C256, nodes of polylines
    public bool Explicit = true;        // the spec names it (a given structure or a named point)
    public string Kind = "given";       // corner, insert, branch, given
    public string? Positional;          // the C224 name (corner counter, {line}-I{k}, {line}-T{k})
    public SpecLine? Line;              // the line that made it
    public string? ExName;              // the drawing structure it is (null: new)
  }

  internal sealed class SpecPipe
  {
    public string Name = "";
    public string PartName = "";
    public double? Dia;
    public string? StartStructure, EndStructure;
    public (double X, double Y)? StartXY, EndXY;
    public double? StartInvert, EndInvert, StartZ, EndZ, Slope, CenterDepth;
    public string? Junction;
    public string Origin = "pipes";
    public bool Explicit => StartInvert != null || StartZ != null || EndInvert != null || EndZ != null;
    // C256, pipes of polylines
    public SpecLine? Line;
    public SpecStructure? StartNode, EndNode;
    public int Seg, Sub;
  }

  internal sealed class SpecLinePoint
  {
    public double X, Y;
    public bool Orig;
    public string? Name, Part;
    public double? Dia;
    public string Kind = "vertex";
    public SpecStructure? Node;
  }

  internal sealed class SpecLine
  {
    public string Name = "";
    public List<SpecLinePoint> Pts = new();
    public string PartName = "";
    public double? Dia;
    public string NodePrefix = "";
    public string NodePart = "Brytpunkt";
    public string PipeFormat = "{name}-{seg:02d}";
    public double? Slope, CenterDepth;
    public string? Junction;
  }

  internal sealed record SpecInsert(int Index, string? Pipe, string? Line, double X, double Y, string PartName, string? Name, double? Dia,
    double? Snap, string? NewPipeName);

  internal sealed record SpecOutlet(string Structure, double? Invert);

  internal sealed class SpecModel
  {
    public List<SpecStructure> Structures = new();
    public List<SpecPipe> Pipes = new();
    public List<SpecLine> Lines = new();
    public List<SpecInsert> Inserts = new();
    public List<SpecOutlet> Outlets = new();
    public double Snap = 0.30;
    public double NodeTolerance = 0.01;
    public double DropStraight, DropBend, BendDeg = 10;
    public string Junction = "invert";
    public List<Dictionary<string, object?>> Inserted = new();
    public List<Dictionary<string, object?>> Branches = new();
    public List<Dictionary<string, object?>> LineReport = new();
    public List<string> Warnings = new();
    // C256: drawing structures the spec renames (old name -> new name), the answer's renamed and naming
    public Dictionary<string, string> Renames = new(StringComparer.OrdinalIgnoreCase);
    public List<Dictionary<string, object?>> Renamed = new();
    public Dictionary<string, object?>? Naming;
  }

  /// <summary>C256: the network as it is in the drawing (names, places, families, the structures at each pipe end).</summary>
  internal sealed record ExistingStructure(string Name, double X, double Y, string Family);
  internal sealed record ExistingPipe(string Name, string? Start, string? End);
  internal sealed class ExistingNetwork
  {
    public List<ExistingStructure> Structures = new();
    public List<ExistingPipe> Pipes = new();
    public bool Empty => Structures.Count == 0 && Pipes.Count == 0;
  }

  // ---------- plane geometry (plain doubles: the expansion runs before anything is opened) ----------

  private static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

  private static (double D, double T, double X, double Y) SegmentProjection(double ax, double ay, double bx, double by, double px, double py)
  {
    double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
    var t = l2 < 1e-18 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0, 1);
    double qx = ax + t * dx, qy = ay + t * dy;
    return (Dist(px, py, qx, qy), t, qx, qy);
  }

  /// <summary>Nearest point of a polyline: distance, segment index (the point lies between Pts[seg] and Pts[seg + 1]),
  /// the projected point. The first segment wins a tie.</summary>
  private static (double D, int Seg, double X, double Y) LineProjection(List<SpecLinePoint> pts, double px, double py)
  {
    (double D, int Seg, double X, double Y) best = (double.MaxValue, 0, 0, 0);
    for (var i = 0; i < pts.Count - 1; i++)
    {
      var p = SegmentProjection(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y, px, py);
      if (p.D < best.D - 1e-12) best = (p.D, i, p.X, p.Y);
    }
    return best;
  }

  private static readonly Regex SegToken = new(@"\{seg(?::0*(\d+)d?)?\}", RegexOptions.Compiled);
  private const string SubLetters = "bcdefghijklmnopqrstuvwxyz";

  private static string SubSuffix(int sub) => sub == 0 ? "" : sub <= SubLetters.Length ? SubLetters[sub - 1].ToString() : "_" + sub;

  private static string PipeName(string format, string line, int seg, int sub)
  {
    var s = format.Replace("{name}", line);
    s = SegToken.Replace(s, mm => mm.Groups[1].Success ? seg.ToString().PadLeft(int.Parse(mm.Groups[1].Value), '0') : seg.ToString());
    return s + SubSuffix(sub);
  }

  // ---------- expansion: insert, branches, polylines to structures and pipes ----------

  /// <summary>Expands polylines, inserts and branches into structures and pipes (as the original Python network script, passes 1-2):
  /// 1. inserts on lines, in the given order: within snap of a point of the line (the nearest line unless line is
  ///    given) the point becomes the part, else the projection is inserted; 2. branches: a line end within nodeTolerance
  ///    of another line (not at one of its points) is inserted there; 3. nodes, lines in order: points within
  ///    nodeTolerance are one node (also a given structure at that place); 4. a pipe per segment, segments under 0.05 m
  ///    are skipped; C256: the names (NameLineParts): in a network with parts the drawing's names are kept and new parts
  ///    get free names, in a new network the C224 names (corner counter per nodePrefix, a named point keeps its name,
  ///    "{line}-I{k}" insert, "{line}-T{k}" branch; pipes by pipeNameFormat with the corner number, a segment split by
  ///    inserted points b, c, ...); 5. inserts on pipes split the pipe (newPipeName, default "{pipe}b").</summary>
  internal static void ExpandSpec(SpecModel m, ExistingNetwork ex)
  {
    var lineByName = new Dictionary<string, SpecLine>(StringComparer.OrdinalIgnoreCase);
    foreach (var l in m.Lines)
      if (!lineByName.TryAdd(l.Name, l))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Polyline '{l.Name}' is given twice. Nothing was changed.");

    // 1. inserts on lines
    foreach (var ins in m.Inserts.Where(x => x.Pipe == null))
    {
      if (m.Lines.Count == 0)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"insert[{ins.Index}] names no pipe and there are no polylines. Nothing was changed.");
      SpecLine line;
      if (ins.Line != null)
      {
        if (!lineByName.TryGetValue(ins.Line, out line!))
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"insert[{ins.Index}]: polyline '{ins.Line}' is not given. Nothing was changed.");
      }
      else line = m.Lines.OrderBy(l => LineProjection(l.Pts, ins.X, ins.Y).D).First();
      var snap = ins.Snap ?? m.Snap;
      var near = Enumerable.Range(0, line.Pts.Count).OrderBy(k => Dist(line.Pts[k].X, line.Pts[k].Y, ins.X, ins.Y)).First();
      var dNear = Dist(line.Pts[near].X, line.Pts[near].Y, ins.X, ins.Y);
      if (dNear <= snap)
      {
        var q = line.Pts[near];
        if (ins.Name != null) q.Name = ins.Name;
        q.Part = ins.PartName;
        q.Dia = ins.Dia;
        m.Inserted.Add(new Dictionary<string, object?> { ["insert"] = ins.Index, ["line"] = line.Name, ["partName"] = ins.PartName, ["snapped"] = true,
          ["distance"] = Math.Round(dNear, 3), ["at"] = new[] { Math.Round(q.X, 4), Math.Round(q.Y, 4) } });
        continue;
      }
      var pr = LineProjection(line.Pts, ins.X, ins.Y);
      line.Pts.Insert(pr.Seg + 1, new SpecLinePoint { X = pr.X, Y = pr.Y, Orig = false, Name = ins.Name, Part = ins.PartName, Dia = ins.Dia, Kind = "insert" });
      m.Inserted.Add(new Dictionary<string, object?> { ["insert"] = ins.Index, ["line"] = line.Name, ["partName"] = ins.PartName, ["snapped"] = false,
        ["distance"] = Math.Round(pr.D, 3), ["at"] = new[] { Math.Round(pr.X, 4), Math.Round(pr.Y, 4) } });
    }

    // 2. branches: a line end on another line
    foreach (var b in m.Lines)
      foreach (var e in new[] { b.Pts[0], b.Pts[^1] })
        foreach (var h in m.Lines)
        {
          if (ReferenceEquals(h, b)) continue;
          if (h.Pts.Any(q => Dist(q.X, q.Y, e.X, e.Y) < m.NodeTolerance)) continue;
          var pr = LineProjection(h.Pts, e.X, e.Y);
          if (pr.D > m.NodeTolerance) continue;
          h.Pts.Insert(pr.Seg + 1, new SpecLinePoint { X = e.X, Y = e.Y, Orig = false, Kind = "branch" });
          m.Branches.Add(new Dictionary<string, object?> { ["line"] = b.Name, ["on"] = h.Name, ["at"] = new[] { Math.Round(e.X, 4), Math.Round(e.Y, 4) } });
        }

    // 3. nodes, with the C224 name as a proposal (NameLineParts gives the final names)
    var nodes = new List<SpecStructure>();
    var counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    SpecStructure? Find(double x, double y) =>
      nodes.FirstOrDefault(n => Dist(n.X, n.Y, x, y) < m.NodeTolerance) ?? m.Structures.FirstOrDefault(s => Dist(s.X, s.Y, x, y) < m.NodeTolerance);
    foreach (var line in m.Lines)
    {
      int ins = 0, br = 0;
      foreach (var q in line.Pts)
      {
        var node = Find(q.X, q.Y);
        if (node == null)
        {
          string name;
          if (q.Orig)
          {
            counters[line.NodePrefix] = counters.TryGetValue(line.NodePrefix, out var c) ? c + 1 : 1;
            name = q.Name ?? line.NodePrefix + counters[line.NodePrefix];
          }
          else name = q.Name ?? (q.Kind == "branch" ? $"{line.Name}-T{++br}" : $"{line.Name}-I{++ins}");
          node = new SpecStructure
          {
            Name = name, PartName = q.Part ?? line.NodePart, Dia = q.Dia, X = q.X, Y = q.Y, Depth = line.CenterDepth, Origin = "polyline:" + line.Name,
            Explicit = q.Name != null, Kind = q.Orig ? "corner" : q.Kind, Positional = name, Line = line,
          };
          nodes.Add(node);
        }
        else if (node.Origin.StartsWith("polyline:"))
        {
          if (q.Name != null) { node.Name = q.Name; node.Explicit = true; }   // a corner made by another line becomes the named part
          if (q.Part != null) { node.PartName = q.Part; node.Dia = q.Dia; }
          node.Depth ??= line.CenterDepth;
        }
        else if (q.Part != null && q.Name == null)
        {
          node.PartName = q.Part;
          node.Dia = q.Dia ?? node.Dia;
        }
        q.Node = node;
      }
    }

    // 4. pipes of the lines (C224 names as the proposal)
    var linePipes = new List<(SpecLine Line, List<SpecPipe> Pipes)>();
    foreach (var line in m.Lines)
    {
      int seg = 0, sub = 0;
      var made = new List<SpecPipe>();
      for (var i = 0; i < line.Pts.Count - 1; i++)
      {
        var a = line.Pts[i];
        var b = line.Pts[i + 1];
        if (a.Orig) { seg++; sub = 0; } else sub++;
        if (ReferenceEquals(a.Node, b.Node) || Dist(a.X, a.Y, b.X, b.Y) < 0.05) continue;
        made.Add(new SpecPipe
        {
          Name = PipeName(line.PipeFormat, line.Name, seg, sub), PartName = line.PartName, Dia = line.Dia,
          StartXY = (a.Node!.X, a.Node.Y), EndXY = (b.Node!.X, b.Node.Y), StartNode = a.Node, EndNode = b.Node, Line = line, Seg = seg, Sub = sub,
          Slope = line.Slope, CenterDepth = line.Slope == null ? line.CenterDepth : null, Junction = line.Junction, Origin = "polyline:" + line.Name,
        });
      }
      linePipes.Add((line, made));
    }

    NameLineParts(m, nodes, linePipes, ex);
    m.Structures.AddRange(nodes);
    foreach (var (line, made) in linePipes)
    {
      foreach (var p in made) { p.StartStructure = p.StartNode!.Name; p.EndStructure = p.EndNode!.Name; }
      m.Pipes.AddRange(made);
      m.LineReport.Add(new Dictionary<string, object?>
      {
        ["name"] = line.Name, ["nodes"] = line.Pts.Select(q => q.Node!.Name).Distinct().ToList(), ["pipes"] = made.Select(p => p.Name).ToList(),
        ["length"] = Math.Round(Enumerable.Range(0, line.Pts.Count - 1).Sum(k => Dist(line.Pts[k].X, line.Pts[k].Y, line.Pts[k + 1].X, line.Pts[k + 1].Y)), 3),
      });
    }

    // 5. inserts on pipes
    var exXY = ex.Structures.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => (g.First().X, g.First().Y), StringComparer.OrdinalIgnoreCase);
    (double X, double Y)? XYOf(string? structure) =>
      structure == null ? null : m.Structures.FirstOrDefault(s => string.Equals(s.Name, structure, StringComparison.OrdinalIgnoreCase)) is { } s ? (s.X, s.Y)
        : exXY.TryGetValue(structure, out var e) ? e : null;
    foreach (var ins in m.Inserts.Where(x => x.Pipe != null))
    {
      var p = m.Pipes.FirstOrDefault(x => string.Equals(x.Name, ins.Pipe, StringComparison.OrdinalIgnoreCase))
        ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"insert[{ins.Index}]: pipe '{ins.Pipe}' is not in the spec. Nothing was changed.");
      var a = p.StartXY ?? XYOf(p.StartStructure) ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"insert[{ins.Index}]: the start of '{p.Name}' has no position. Nothing was changed.");
      var b = p.EndXY ?? XYOf(p.EndStructure) ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"insert[{ins.Index}]: the end of '{p.Name}' has no position. Nothing was changed.");
      var pr = SegmentProjection(a.X, a.Y, b.X, b.Y, ins.X, ins.Y);
      var L = Dist(a.X, a.Y, b.X, b.Y);
      var snap = ins.Snap ?? m.Snap;
      var dA = Dist(a.X, a.Y, ins.X, ins.Y);
      var dB = Dist(b.X, b.Y, ins.X, ins.Y);
      if (Math.Min(dA, dB) <= snap)
      {
        var endName = dA <= dB ? p.StartStructure : p.EndStructure;
        var st = (endName == null ? null : m.Structures.FirstOrDefault(s => string.Equals(s.Name, endName, StringComparison.OrdinalIgnoreCase)))
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"insert[{ins.Index}] snaps to the {(dA <= dB ? "start" : "end")} of '{p.Name}', which is not a structure of the spec. Nothing was changed.");
        st.PartName = ins.PartName;
        st.Dia = ins.Dia ?? st.Dia;
        if (ins.Name != null && !string.Equals(ins.Name, st.Name, StringComparison.OrdinalIgnoreCase)) RenameInSpec(m, st, ins.Name);
        m.Inserted.Add(new Dictionary<string, object?> { ["insert"] = ins.Index, ["pipe"] = p.Name, ["partName"] = ins.PartName, ["snapped"] = true,
          ["structure"] = st.Name, ["distance"] = Math.Round(Math.Min(dA, dB), 3) });
        continue;
      }
      if (pr.T <= 0 || pr.T >= 1 || L < 0.1)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"insert[{ins.Index}] does not lie along '{p.Name}'. Nothing was changed.");
      var newName = ins.Name ?? $"{p.Name}-I";
      var newPipe = ins.NewPipeName ?? p.Name + "b";
      var node = new SpecStructure { Name = newName, PartName = ins.PartName, Dia = ins.Dia, X = pr.X, Y = pr.Y, Origin = "insert" };
      var q = new SpecPipe
      {
        Name = newPipe, PartName = p.PartName, Dia = p.Dia, StartStructure = newName, EndStructure = p.EndStructure, StartXY = (pr.X, pr.Y), EndXY = p.EndXY,
        Slope = p.Slope, CenterDepth = p.CenterDepth, Junction = p.Junction, Origin = p.Origin,
      };
      double? Lerp(double? u, double? v) => u == null || v == null ? null : u + (v - u) * pr.T;
      if (p.Explicit)
      {
        // heights given: the new point lies on the pipe's grade
        q.StartInvert = Lerp(p.StartInvert, p.EndInvert); q.StartZ = Lerp(p.StartZ, p.EndZ);
        q.EndInvert = p.EndInvert; q.EndZ = p.EndZ;
        if (q.StartInvert == null && q.StartZ == null)
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"insert[{ins.Index}]: '{p.Name}' mixes inverts and centre elevations; give one kind to insert in it. Nothing was changed.");
        p.EndInvert = q.StartInvert; p.EndZ = q.StartZ;
        node.Sump = q.StartInvert ?? q.StartZ;
      }
      else if (p.Slope == null)
      {
        var sDepth = m.Structures.FirstOrDefault(s => string.Equals(s.Name, p.StartStructure, StringComparison.OrdinalIgnoreCase))?.Depth;
        var eDepth = m.Structures.FirstOrDefault(s => string.Equals(s.Name, p.EndStructure, StringComparison.OrdinalIgnoreCase))?.Depth;
        node.Depth = p.CenterDepth ?? sDepth ?? eDepth;
      }
      p.EndStructure = newName;
      p.EndXY = (pr.X, pr.Y);
      m.Structures.Add(node);
      m.Pipes.Insert(m.Pipes.IndexOf(p) + 1, q);
      m.Inserted.Add(new Dictionary<string, object?> { ["insert"] = ins.Index, ["pipe"] = p.Name, ["partName"] = ins.PartName, ["snapped"] = false,
        ["structure"] = newName, ["newPipe"] = newPipe, ["distance"] = Math.Round(pr.D, 3), ["at"] = new[] { Math.Round(pr.X, 4), Math.Round(pr.Y, 4) } });
    }
  }

  /// <summary>A structure of the spec gets another name; the pipes and outlets that name it follow.</summary>
  internal static void RenameInSpec(SpecModel m, SpecStructure st, string name)
  {
    foreach (var x in m.Pipes)
    {
      if (string.Equals(x.StartStructure, st.Name, StringComparison.OrdinalIgnoreCase)) x.StartStructure = name;
      if (string.Equals(x.EndStructure, st.Name, StringComparison.OrdinalIgnoreCase)) x.EndStructure = name;
    }
    for (var i = 0; i < m.Outlets.Count; i++)
      if (string.Equals(m.Outlets[i].Structure, st.Name, StringComparison.OrdinalIgnoreCase)) m.Outlets[i] = m.Outlets[i] with { Structure = name };
    st.Name = name;
  }

  // ---------- C256 stable names ----------

  /// <summary>C256: the names of the nodes and pipes the polylines make. A network with no parts in the drawing gets the
  /// C224 names. Otherwise the drawing's names are kept and only new parts get new names:
  /// nodes: 1. a named point (insert name, given structure) keeps its name; where the drawing has a structure of another
  /// name within nodeTolerance and none of the spec's name, that structure is renamed (renamed). 2. An unnamed point takes
  /// the name of the drawing structure within nodeTolerance. 3. A point not found there takes the name of the drawing
  /// structure in its place in the line: between the same two kept nodes (or after the same one at a line end) the
  /// drawing has a run of as many structures of the same families, not used by the spec (a moved corner). 4. Else a new
  /// name: corner nodePrefix + the number after the highest of that prefix in the drawing and the spec, insert
  /// "{line}-I{k}", branch "{line}-T{k}" the same way.
  /// pipes, per run of the line between two kept nodes (or a kept node and a line end): the drawing's run between the
  /// same nodes through structures the spec no longer uses gives its names in order; a pipe with the same two end nodes
  /// (either direction) is the one-to-one case; when the line has more pipes there (a new node splits a pipe) the first
  /// keeps the name and the next ones get the next free letters of that name (V-Main-02b -> V-Main-02c, as insert);
  /// when it has fewer (a corner removed) the first name is kept and the rest are deleted. Pipes left get the next free
  /// letter of a named pipe of the same corner segment, else the next free segment number of the line's pipeNameFormat
  /// (above every name in the drawing and the spec). A name in the drawing is never given to another part.
  /// The answer: renamed and naming {mode, kept, moved, split, merged, new [{name, kind, line, reason}]}.</summary>
  private static void NameLineParts(SpecModel m, List<SpecStructure> nodes, List<(SpecLine Line, List<SpecPipe> Pipes)> lines, ExistingNetwork ex)
  {
    var cmp = StringComparer.OrdinalIgnoreCase;
    var sTaken = new HashSet<string>(cmp);
    foreach (var s in m.Structures) sTaken.Add(s.Name);
    foreach (var n in nodes.Where(n => n.Explicit)) sTaken.Add(n.Name);
    foreach (var i in m.Inserts.Where(i => i.Pipe != null && i.Name != null)) sTaken.Add(i.Name!);
    var pTaken = new HashSet<string>(cmp);
    foreach (var p in m.Pipes) pTaken.Add(p.Name);
    foreach (var i in m.Inserts.Where(i => i.Pipe != null && i.NewPipeName != null)) pTaken.Add(i.NewPipeName!);
    var all = lines.SelectMany(l => l.Pipes).ToList();
    var newOut = new List<Dictionary<string, object?>>();
    void New(string name, string kind, SpecLine? line, string reason) =>
      newOut.Add(new Dictionary<string, object?> { ["name"] = name, ["kind"] = kind, ["line"] = line?.Name, ["reason"] = reason });

    if (ex.Empty)
    {
      // a network not in the drawing yet: the C224 names; a clash (a named point or a pipeNameFormat without {seg})
      // takes the next free name
      foreach (var n in nodes.Where(n => !n.Explicit))
      {
        if (sTaken.Contains(n.Name)) n.Name = NextNodeName(n, sTaken);
        sTaken.Add(n.Name);
      }
      foreach (var p in all)
      {
        if (pTaken.Contains(p.Name)) p.Name = NextPipeName(p.Name, p.Line!, pTaken);
        pTaken.Add(p.Name);
      }
      m.Naming = new Dictionary<string, object?> { ["mode"] = "new network (C224 names)" };
      return;
    }

    var exS = ex.Structures.GroupBy(s => s.Name, cmp).ToDictionary(g => g.Key, g => g.First(), cmp);
    foreach (var s in ex.Structures) sTaken.Add(s.Name);
    foreach (var p in ex.Pipes) pTaken.Add(p.Name);
    var adj = new Dictionary<string, List<ExistingPipe>>(cmp);
    foreach (var p in ex.Pipes)
      foreach (var e in new[] { p.Start, p.End }.Distinct(cmp))
        if (e != null) (adj.TryGetValue(e, out var l) ? l : adj[e] = new List<ExistingPipe>()).Add(p);
    var usedS = new HashSet<string>(cmp);                                     // drawing structures the spec uses
    var usedP = new HashSet<ExistingPipe>(ReferenceEqualityComparer.Instance);  // drawing pipes given a spec pipe
    foreach (var s in m.Structures.Where(s => exS.ContainsKey(s.Name))) { s.ExName = s.Name; usedS.Add(s.Name); }
    foreach (var n in nodes.Where(n => n.Explicit && exS.ContainsKey(n.Name))) { n.ExName = n.Name; usedS.Add(n.Name); }
    var exPByName = ex.Pipes.GroupBy(p => p.Name, cmp).ToDictionary(g => g.Key, g => g.First(), cmp);
    foreach (var p in m.Pipes.Where(p => exPByName.ContainsKey(p.Name))) usedP.Add(exPByName[p.Name]);
    ExistingStructure? Near(SpecStructure n) => ex.Structures.Where(s => !usedS.Contains(s.Name) && Dist(s.X, s.Y, n.X, n.Y) <= m.NodeTolerance)
      .OrderBy(s => Dist(s.X, s.Y, n.X, n.Y)).FirstOrDefault();

    // nodes 2: unnamed points by place
    foreach (var n in nodes.Where(n => !n.Explicit))
      if (Near(n) is { } e) { n.Name = e.Name; n.ExName = e.Name; usedS.Add(e.Name); }
    // nodes 1: a named point where the drawing has a structure of another name
    foreach (var n in nodes.Where(n => n.Explicit && n.ExName == null))
      if (Near(n) is { } e)
      {
        n.ExName = e.Name;
        usedS.Add(e.Name);
        m.Renames[e.Name] = n.Name;
        m.Renamed.Add(new Dictionary<string, object?> { ["kind"] = "structure", ["from"] = e.Name, ["to"] = n.Name,
          ["reason"] = $"the spec names the point {n.Name} where the drawing has {e.Name}" });
      }

    // the drawing's run from a kept structure to another kept one (to) or to a free line end (to null): through
    // structures the spec does not use, each with two pipes; the shortest, null when none or two of the same length
    (List<ExistingPipe> Pipes, List<string> Nodes)? Run(string from, string? to)
    {
      var found = new List<(List<ExistingPipe>, List<string>)>();
      if (!adj.TryGetValue(from, out var first)) return null;
      foreach (var f in first)
      {
        if (usedP.Contains(f)) continue;
        var pipes = new List<ExistingPipe> { f };
        var path = new List<string>();
        var cur = Other(f, from);
        var prev = f;
        while (cur != null && pipes.Count <= ex.Pipes.Count)
        {
          path.Add(cur);
          if (to != null && cmp.Equals(cur, to)) { found.Add((pipes, path)); break; }
          if (usedS.Contains(cur) || cmp.Equals(cur, from)) break;
          var deg = adj.TryGetValue(cur, out var l) ? l : new List<ExistingPipe>();
          if (to == null && deg.Count == 1) { found.Add((pipes, path)); break; }
          if (deg.Count != 2) break;
          var nx = ReferenceEquals(deg[0], prev) ? deg[1] : deg[0];
          if (usedP.Contains(nx) || pipes.Any(x => ReferenceEquals(x, nx))) break;
          pipes.Add(nx);
          prev = nx;
          cur = Other(nx, cur);
        }
      }
      if (found.Count == 0) return null;
      var best = found.OrderBy(f => f.Item1.Count).ToList();
      return best.Count > 1 && best[1].Item1.Count == best[0].Item1.Count ? null : best[0];
    }
    string? Other(ExistingPipe p, string at) => cmp.Equals(p.Start, at) ? p.End : cmp.Equals(p.End, at) ? p.Start : null;

    // runs of a line's pipes between kept nodes; Rev: oriented from the end (a run from the line start to a kept node)
    List<(List<SpecPipe> Pipes, SpecStructure? From, SpecStructure? To, bool Rev)> Spans(List<SpecPipe> pipes)
    {
      var spans = new List<(List<SpecPipe>, SpecStructure?, SpecStructure?, bool)>();
      var cur = new List<SpecPipe>();
      void Close()
      {
        if (cur.Count == 0) return;
        var a = cur[0].StartNode!; var b = cur[^1].EndNode!;
        bool ka = a.ExName != null, kb = b.ExName != null;
        if (ka) spans.Add((cur, a, kb ? b : null, false));
        else if (kb) spans.Add((Enumerable.Reverse(cur).ToList(), b, null, true));
        cur = new List<SpecPipe>();
      }
      foreach (var p in pipes)
      {
        if (cur.Count > 0 && (!ReferenceEquals(cur[^1].EndNode, p.StartNode) || p.StartNode!.ExName != null)) Close();
        cur.Add(p);
      }
      Close();
      return spans;
    }
    // the spec nodes of a run beyond its first node (oriented), the last one only at a free line end
    List<SpecStructure> SpanNodes((List<SpecPipe> Pipes, SpecStructure? From, SpecStructure? To, bool Rev) s)
    {
      var ns = s.Pipes.Select(p => s.Rev ? p.StartNode! : p.EndNode!).ToList();
      if (s.To != null) ns.RemoveAt(ns.Count - 1);
      return ns;
    }

    // nodes 3: moved, by their place in the line
    var moved = new List<Dictionary<string, object?>>();
    foreach (var (line, pipes) in lines)
      foreach (var s in Spans(pipes))
      {
        if (s.From == null || (s.To != null && ReferenceEquals(s.From, s.To))) continue;
        var spec = SpanNodes(s);
        if (spec.Count == 0 || spec.Any(n => n.Explicit || n.ExName != null)) continue;
        var run = Run(s.From.ExName!, s.To?.ExName);
        if (run == null) continue;
        var exNodes = s.To == null ? run.Value.Nodes : run.Value.Nodes.Take(run.Value.Nodes.Count - 1).ToList();
        if (exNodes.Count != spec.Count || exNodes.Any(usedS.Contains)
            || spec.Zip(exNodes).Any(z => !string.Equals(z.First.PartName, exS[z.Second].Family, StringComparison.OrdinalIgnoreCase))) continue;
        foreach (var (n, e) in spec.Zip(exNodes))
        {
          n.Name = e; n.ExName = e; usedS.Add(e);
          moved.Add(new Dictionary<string, object?> { ["name"] = e, ["line"] = line.Name, ["distance"] = Math.Round(Dist(n.X, n.Y, exS[e].X, exS[e].Y), 3),
            ["reason"] = s.To == null ? $"the line end after {s.From.Name}" : $"between {s.From.Name} and {s.To.Name}" });
        }
      }

    // nodes 4: new
    foreach (var n in nodes.Where(n => !n.Explicit && n.ExName == null))
    {
      n.Name = NextNodeName(n, sTaken);
      sTaken.Add(n.Name);
      New(n.Name, "structure", n.Line, $"new {n.Kind}");
    }

    // pipes, by the runs between kept nodes
    var named = new HashSet<SpecPipe>(ReferenceEqualityComparer.Instance);
    var split = new List<Dictionary<string, object?>>();
    var merged = new List<Dictionary<string, object?>>();
    var keptPipes = 0;
    foreach (var (line, pipes) in lines)
      foreach (var s in Spans(pipes))
      {
        if (s.From == null || (s.To != null && ReferenceEquals(s.From, s.To))) continue;
        var run = Run(s.From.ExName!, s.To?.ExName);
        if (run == null) continue;
        var exPipes = run.Value.Pipes;
        var k = Math.Min(s.Pipes.Count, exPipes.Count);
        for (var i = 0; i < k; i++)
        {
          s.Pipes[i].Name = exPipes[i].Name;
          usedP.Add(exPipes[i]);
          named.Add(s.Pipes[i]);
          keptPipes++;
        }
        if (s.Pipes.Count > exPipes.Count)
        {
          var last = exPipes[^1].Name;
          var into = new List<string> { last };
          foreach (var p in s.Pipes.Skip(exPipes.Count))
          {
            p.Name = NextPipeName(last, line, pTaken);
            pTaken.Add(p.Name);
            named.Add(p);
            into.Add(p.Name);
            New(p.Name, "pipe", line, $"split of {exPipes[^1].Name}");
            last = p.Name;
          }
          split.Add(new Dictionary<string, object?> { ["pipe"] = exPipes[^1].Name, ["line"] = line.Name, ["into"] = into });
        }
        else if (exPipes.Count > s.Pipes.Count)
          merged.Add(new Dictionary<string, object?> { ["pipe"] = exPipes[k - 1].Name, ["line"] = line.Name,
            ["replaces"] = exPipes.Skip(k).Select(p => p.Name).ToList() });
      }

    // pipes left: the next letter of a named pipe of the same corner segment, else a new segment number
    foreach (var (line, pipes) in lines)
      foreach (var g in pipes.Where(p => !named.Contains(p)).GroupBy(p => p.Seg).ToList())
      {
        var prev = pipes.Where(p => p.Seg == g.Key && named.Contains(p)).Select(p => p.Name).LastOrDefault();
        var reason = prev != null ? $"after {prev} in its corner segment" : "new segment";
        foreach (var p in g)
        {
          p.Name = prev == null ? NewSegmentName(line, pTaken) : NextPipeName(prev, line, pTaken);
          pTaken.Add(p.Name);
          named.Add(p);
          New(p.Name, "pipe", line, reason);
          prev = p.Name;
        }
      }

    m.Naming = new Dictionary<string, object?>
    {
      ["mode"] = "drawing (names kept)",
      ["kept"] = new Dictionary<string, int> { ["structures"] = nodes.Count(n => n.ExName != null && string.Equals(n.ExName, n.Name, StringComparison.OrdinalIgnoreCase)), ["pipes"] = keptPipes },
      ["moved"] = moved, ["split"] = split, ["merged"] = merged, ["new"] = newOut,
    };
  }

  /// <summary>C256: a node's next free name: stem + the number after the highest taken one (corner: nodePrefix, insert
  /// "{line}-I", branch "{line}-T").</summary>
  private static string NextNodeName(SpecStructure n, HashSet<string> taken)
  {
    var line = n.Line?.Name ?? n.Name;
    var stem = n.Kind == "corner" ? n.Line?.NodePrefix ?? n.Name : n.Kind == "branch" ? $"{line}-T" : $"{line}-I";
    var rx = new Regex("^" + Regex.Escape(stem) + @"(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    var max = 0;
    foreach (var t in taken)
      if (rx.Match(t) is { Success: true } mm && int.TryParse(mm.Groups[1].Value, out var v)) max = Math.Max(max, v);
    return stem + (max + 1);
  }

  /// <summary>C256: names the line's pipeNameFormat makes: groups seg (when the format has {seg}) and sub (b..z, _N).</summary>
  private static Regex PipeNamePattern(SpecLine line)
  {
    var s = line.PipeFormat.Replace("{name}", line.Name);
    var mm = SegToken.Match(s);
    var pat = mm.Success ? Regex.Escape(s[..mm.Index]) + @"(?<seg>\d+)" + Regex.Escape(s[(mm.Index + mm.Length)..]) : Regex.Escape(s);
    return new Regex("^" + pat + @"(?<sub>[b-z]|_\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  }

  private static int SubOf(Group g) =>
    !g.Success ? 0 : g.Value.StartsWith('_') ? int.Parse(g.Value[1..]) : SubLetters.IndexOf(char.ToLowerInvariant(g.Value[0])) + 1;

  /// <summary>C256: the next free name after a pipe name: the next letter in the same segment of the line's format
  /// (V-Main-02b -> V-Main-02c), else the name with b, c, ...</summary>
  private static string NextPipeName(string name, SpecLine line, HashSet<string> taken)
  {
    var mm = PipeNamePattern(line).Match(name);
    if (mm.Success && mm.Groups["seg"].Success && int.TryParse(mm.Groups["seg"].Value, out var seg))
      for (var sub = SubOf(mm.Groups["sub"]) + 1; ; sub++)
      {
        var n = PipeName(line.PipeFormat, line.Name, seg, sub);
        if (!taken.Contains(n)) return n;
      }
    var stem = mm.Success && mm.Groups["sub"].Success ? name[..^mm.Groups["sub"].Length] : name;
    for (var sub = (mm.Success ? SubOf(mm.Groups["sub"]) : 0) + 1; ; sub++)
    {
      var n = stem + SubSuffix(sub);
      if (!taken.Contains(n)) return n;
    }
  }

  /// <summary>C256: a new segment of a line: the number after the highest segment number of the line's format among
  /// the taken names (without {seg} in the format: the format's name, then b, c, ...).</summary>
  private static string NewSegmentName(SpecLine line, HashSet<string> taken)
  {
    var rx = PipeNamePattern(line);
    if (!SegToken.IsMatch(line.PipeFormat))
    {
      var b = PipeName(line.PipeFormat, line.Name, 0, 0);
      return taken.Contains(b) ? NextPipeName(b, line, taken) : b;
    }
    var max = 0;
    foreach (var t in taken)
      if (rx.Match(t) is { Success: true } mm && int.TryParse(mm.Groups["seg"].Value, out var v)) max = Math.Max(max, v);
    return PipeName(line.PipeFormat, line.Name, max + 1, 0);
  }
}
