using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using AcEntity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin;

/// <summary>C243 surveyStructures (2026-11-25): the RS4 survey of existing structures read per structure against the
/// drawing. Use case: two project scripts did it in Python
/// against the municipality's GDB (names, LevelFrom/LevelTo); in the drawing the existing VA lies as the VA map's
/// polylines on BK_Bef_Spill/BK_Bef_Dag/BK_Bef_Vatten and P109 blocks (_NB, _RB, _TB, _DB ...) on one layer
/// BK_Bef_VA_Brunn without names, or as the VA map export's own layers ("SNB -
/// Nedstigningsbrunn" with Markörsymbol, "S - Spillvattenledning"), or as pipe networks. The algorithm is pure
/// (SurveyInterpreter in SurveyMath.cs); this file collects what the drawing has. Reads only.</summary>
public static partial class PipeNetworkCommands
{
  private static readonly string[] DefaultNameTags = { "NAMN", "NAME", "ID", "BRUNN", "BRUNNSNAMN", "BETECKNING", "ENTITYID", "NR" };

  /// <summary>C243: {group? | points? ([numbers] or [{x, y, z, description, number?, name?}]), codes?, radius=1.5,
  /// matchRadius=2.5, endTolerance=0.8, otherEndTolerance=1.5, angleTolerance=60, invertWords?, bottomWords?,
  /// rimWords?, crownWords?, groundWords?, categories?, against?: {networks?, layers?, sourcePath?, includeXrefs=true,
  /// systems?: {pattern: s|d|v|dr}, nameTags?}, expected?, expectedLayers?, surface?} (C247: crown points, sizes,
  /// structures not surveyed, lids against a surface; C248: profile: true takes codes and words from the code table).</summary>
  public static Task<object?> SurveyStructuresAsync(JsonObject? parameters)
  {
    var groupName = PluginRuntime.GetOptionalString(parameters, "group");
    var pointsNode = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    if (string.IsNullOrWhiteSpace(groupName) == (pointsNode == null || pointsNode.Count == 0))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give group (a point group) or points (COGO point numbers or {x, y, z, description}), one of them.");
    var o = SurveyCommands.ReadSurveyOptions(parameters);
    // C247 (N5): the structures that should have been surveyed (names or handles, or layers); C247 (N9): the surface
    // the lids are compared with
    var expectedNames = (PluginRuntime.GetParameter(parameters, "expected") as JsonArray)?.Select(n => n is JsonValue v && v.TryGetValue<string>(out var t) ? t.Trim() : null).OfType<string>().Where(t => t.Length > 0).ToList();
    var expectedLayers = (PluginRuntime.GetParameter(parameters, "expectedLayers") as JsonArray)?.Select(n => n is JsonValue v && v.TryGetValue<string>(out var t) ? t.Trim() : null).OfType<string>().Where(t => t.Length > 0).ToList();
    var surfaceName = PluginRuntime.GetOptionalString(parameters, "surface");
    var against = PluginRuntime.GetParameter(parameters, "against") as JsonObject;
    List<string> Strings(JsonNode? n) => n switch
    {
      JsonArray a => a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
      JsonValue v when v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) => new List<string> { s },
      _ => new List<string>(),
    };
    var netPatterns = Strings(against?["networks"]);
    var layerPatterns = Strings(against?["layers"]);
    var sourcePaths = Strings(against?["sourcePath"]).Select(s => FileBoundary.ResolveLocalReadPath(s, ".dwg")).ToList();
    var includeXrefs = against?["includeXrefs"]?.GetValue<bool>() ?? true;
    var nameTags = Strings(against?["nameTags"]) is { Count: > 0 } nt ? nt : DefaultNameTags.ToList();
    var systems = (against?["systems"] as JsonObject)?.Select(kv => (Pattern: kv.Key, System: kv.Value?.GetValue<string>()?.Trim().ToLowerInvariant())).ToList()
      ?? new List<(string Pattern, string? System)>();
    if (layerPatterns.Count == 0 && sourcePaths.Count > 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "against.sourcePath needs against.layers (the layers to read in it).");
    const double ArcStep = 0.25;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var warnings = new List<string>();
      // ---- the survey points
      var points = new List<SurveyPoint>();
      if (!string.IsNullOrWhiteSpace(groupName))
      {
        var numbers = PointCommands.PointNumbersForGroup(civilDoc, transaction, groupName!);
        foreach (ObjectId id in civilDoc.CogoPoints)
        {
          var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, id, OpenMode.ForRead);
          if (numbers.Contains(p.PointNumber)) points.Add(new SurveyPoint((int)p.PointNumber, p.PointName ?? "", p.Easting, p.Northing, p.Elevation, p.RawDescription ?? ""));
        }
      }
      else
      {
        var wanted = pointsNode!.OfType<JsonValue>().Select(v => v.GetValue<int>()).ToHashSet();
        var byNumber = new Dictionary<int, SurveyPoint>();
        if (wanted.Count > 0)
          foreach (ObjectId id in civilDoc.CogoPoints)
          {
            var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, id, OpenMode.ForRead);
            if (wanted.Contains((int)p.PointNumber)) byNumber[(int)p.PointNumber] = new SurveyPoint((int)p.PointNumber, p.PointName ?? "", p.Easting, p.Northing, p.Elevation, p.RawDescription ?? "");
          }
        var missing = wanted.Where(n => !byNumber.ContainsKey(n)).ToList();
        if (missing.Count > 0) throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No COGO points {SurveyInterpreter.Ranges(missing.Select(n => (uint)Math.Max(0, n)))}.");
        var i = 0;
        foreach (var n in pointsNode)
        {
          i++;
          if (n is JsonValue v) points.Add(byNumber[v.GetValue<int>()]);
          else if (n is JsonObject po)
            points.Add(new SurveyPoint(po["number"]?.GetValue<int>(), po["name"]?.GetValue<string>() ?? $"p{i}",
              po["x"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points[{i - 1}] has no x."),
              po["y"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points[{i - 1}] has no y."),
              po["z"]?.GetValue<double>() ?? 0, po["description"]?.GetValue<string>() ?? ""));
        }
      }
      points = points.OrderBy(p => p.Number ?? int.MaxValue).ToList();
      if (points.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Point group '{groupName}' has no points.");

      string? SystemOf(string name, out string? from)
      {
        foreach (var (pattern, sys) in systems)
          if (PatternMatch(pattern, name)) { from = "systems"; return string.IsNullOrEmpty(sys) ? null : sys; }
        var s = SurveyInterpreter.SystemFromName(name);
        from = s == null ? null : "name";
        return s;
      }

      // ---- network structures and their pipes
      var candidates = new List<SurveyCandidate>();
      var lineEnds = new List<SurveyLink>();
      var networkNames = new List<string>();
      if (netPatterns.Count > 0)
      {
        var all = ListPipeNetworkNames(civilDoc, transaction).Where(n => !string.IsNullOrEmpty(n)).ToList();
        networkNames = all.Where(n => netPatterns.Any(p => NetworkNameMatch(p, n))).ToList();
        var unknown = netPatterns.Where(p => !all.Any(n => NetworkNameMatch(p, n))).ToList();
        if (unknown.Count > 0) warnings.Add($"No pipe network matches {string.Join(", ", unknown)}.");
        var index = new PartIndex(networkNames.Select(n => FindPipeNetworkByName(civilDoc, transaction, n, OpenMode.ForRead)), transaction);
        var names = index.Structures.ToDictionary(x => x.Structure.ObjectId, x => x.Structure.Name);
        foreach (var (net, s) in index.Structures)
        {
          if (InlineFamilies.Contains(s.PartFamilyName ?? "")) continue;
          var sys = SystemOf(net, out var from);
          var c = new SurveyCandidate
          {
            Kind = "structure", Name = s.Name, Network = net, Handle = s.Handle.ToString(), Layer = s.Layer, X = s.Location.X, Y = s.Location.Y,
            System = sys, SystemFrom = from == null ? null : "network", PartFamily = s.PartFamilyName,
            Type = SurveyInterpreter.TypeFromFamily(s.PartFamilyName) ?? SurveyInterpreter.TypeFromName(s.Name),
          };
          try { c.Rim = s.RimElevation; } catch (Autodesk.AutoCAD.Runtime.Exception) { }
          try { c.Sump = s.SumpElevation; } catch (Autodesk.AutoCAD.Runtime.Exception) { }
          foreach (var (pnet, p) in index.PipesAt(s.ObjectId))
          {
            var atStart = p.StartStructureId == s.ObjectId;
            Point3d near = atStart ? p.StartPoint : p.EndPoint, far = atStart ? p.EndPoint : p.StartPoint;
            var farId = atStart ? p.EndStructureId : p.StartStructureId;
            c.Links.Add(new SurveyLink
            {
              Kind = "pipe", Network = pnet, Name = p.Name, Handle = p.Handle.ToString(), Layer = p.Layer, System = sys,
              X = near.X, Y = near.Y, Z = near.Z, FarX = far.X, FarY = far.Y,
              BearingDeg = Math.Atan2(far.Y - near.Y, far.X - near.X) * 180 / Math.PI,
              FarName = !farId.IsNull && names.TryGetValue(farId, out var fn) ? fn : null,
              Invert = Math.Round(near.Z - p.InnerDiameterOrWidth / 2, 4), DiameterMm = NominalDiameterMm(p).Mm, InnerDiameterM = p.InnerDiameterOrWidth,
            });
          }
          candidates.Add(c);
        }
      }

      // ---- blocks and lines on the layers (drawing, loaded xrefs, side databases)
      var scanned = new Dictionary<string, int>();
      void Collect(Transaction tr, BlockTableRecord space, Matrix3d xf, string source, int depth)
      {
        foreach (ObjectId oid in space)
        {
          if (tr.GetObject(oid, OpenMode.ForRead) is not AcEntity e) continue;
          if (e is BlockReference br)
          {
            var btr = (BlockTableRecord)tr.GetObject(br.BlockTableRecord, OpenMode.ForRead);
            if (btr.IsFromExternalReference)
            {
              if (includeXrefs && depth < 4 && btr.IsResolved) Collect(tr, btr, xf * br.BlockTransform, "xref:" + btr.Name, depth + 1);
              continue;
            }
            if (!layerPatterns.Any(l => PatternMatch(l, e.Layer))) continue;
            scanned[source] = scanned.GetValueOrDefault(source) + 1;
            var blockName = btr.Name;
            try { if (br.IsDynamicBlock) blockName = ((BlockTableRecord)tr.GetObject(br.DynamicBlockTableRecord, OpenMode.ForRead)).Name; } catch (Autodesk.AutoCAD.Runtime.Exception) { }
            Dictionary<string, string>? attrs = null;
            foreach (ObjectId aid in br.AttributeCollection)
            {
              if (aid.IsErased || tr.GetObject(aid, OpenMode.ForRead) is not AttributeReference ar || ar.IsErased) continue;
              (attrs ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[ar.Tag] = ar.TextString;
            }
            var name = attrs == null ? null : nameTags.Select(t => attrs.TryGetValue(t, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null).FirstOrDefault(v => v != null);
            var at = br.Position.TransformBy(xf);
            var sys = SystemOf(e.Layer, out var from);
            string? sysFrom = from == null ? null : "layer";
            if (sys == null)
            {
              sys = SurveyInterpreter.SystemFromName(blockName);
              sysFrom = sys == null ? null : "block";
            }
            candidates.Add(new SurveyCandidate
            {
              Kind = "block", Name = name, Block = blockName, Handle = e.Handle.ToString(), Layer = e.Layer, Source = source, X = at.X, Y = at.Y,
              Type = SurveyInterpreter.TypeFromName(blockName) ?? SurveyInterpreter.TypeFromName(e.Layer), System = sys, SystemFrom = sysFrom, Attributes = attrs,
            });
            continue;
          }
          if (e is not Curve curve || !layerPatterns.Any(l => PatternMatch(l, e.Layer))) continue;
          scanned[source] = scanned.GetValueOrDefault(source) + 1;
          List<Point3d> v;
          try { v = CurveVertices(curve, xf, ArcStep); }
          catch (Autodesk.AutoCAD.Runtime.Exception) { continue; }
          // closed curves (circles) and points are not lines with ends
          if (v.Count < 2 || curve.Closed && !(curve is Polyline)) continue;
          var lsys = SystemOf(e.Layer, out _);
          lineEnds.AddRange(SurveyInterpreter.LineEnds(v.Select(q => (q.X, q.Y, q.Z)).ToList(), e.Handle.ToString(), e.Layer, source, lsys));
        }
      }
      if (layerPatterns.Count > 0)
      {
        Collect(transaction, (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead), Matrix3d.Identity, "drawing", 0);
        foreach (var path in sourcePaths)
        {
          using var side = new Database(false, true);
          side.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, "");
          side.CloseInput(true);
          using var t = side.TransactionManager.StartTransaction();
          Collect(t, (BlockTableRecord)t.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(side), OpenMode.ForRead), Matrix3d.Identity, "file:" + System.IO.Path.GetFileName(path), 0);
          t.Commit();
        }
        if (scanned.Values.Sum() == 0) warnings.Add($"Nothing found on the layers {string.Join(", ", layerPatterns)}.");
      }
      if (netPatterns.Count == 0 && layerPatterns.Count == 0) warnings.Add("No against.networks or against.layers: the points are grouped, but not tied to existing structures.");

      SurveyInterpreter.InferBlockSystems(candidates.Where(c => c.Kind == "block").ToList(), lineEnds, o.SystemTolerance);
      var (structures, unclustered, w) = SurveyInterpreter.Interpret(points, candidates, lineEnds, o);
      warnings.AddRange(w);

      // ---- C247 (N5): expected structures that no surveyed group was tied to
      object? notSurveyed = null;
      if (expectedNames is { Count: > 0 } || expectedLayers is { Count: > 0 })
      {
        var tied = structures.Select(s => (s["match"] as Dictionary<string, object?>)?["handle"] as string).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expected = candidates.Where(c =>
          (expectedNames != null && expectedNames.Any(n => string.Equals(n, c.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(n, c.Handle, StringComparison.OrdinalIgnoreCase)))
          || (expectedLayers != null && expectedLayers.Any(l => PatternMatch(l, c.Layer)))).ToList();
        var notFound = expectedNames?.Where(n => !candidates.Any(c => string.Equals(n, c.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(n, c.Handle, StringComparison.OrdinalIgnoreCase))).ToList();
        var missing = expected.Where(c => !tied.Contains(c.Handle)).Select(c => new Dictionary<string, object?>
        {
          ["kind"] = c.Kind, ["name"] = c.Name, ["block"] = c.Block, ["network"] = c.Network, ["handle"] = c.Handle, ["layer"] = c.Layer, ["source"] = c.Source,
          ["type"] = c.Type, ["system"] = c.System, ["x"] = Math.Round(c.X, 3), ["y"] = Math.Round(c.Y, 3),
        }).ToList();
        notSurveyed = new Dictionary<string, object?>
        {
          ["expected"] = expected.Count, ["surveyed"] = expected.Count - missing.Count, ["notSurveyed"] = missing,
          ["expectedNotFound"] = notFound is { Count: > 0 } ? notFound : null,
        };
        if (missing.Count > 0) warnings.Add($"{missing.Count} of {expected.Count} expected structures were not surveyed (notSurveyed).");
        if (notFound is { Count: > 0 }) warnings.Add($"Expected {string.Join(", ", notFound.Take(10))} is not among the structures read (name or handle).");
      }

      // ---- C247 (N9): the measured lids against the surface (the lid points' mean position)
      object? surfaceCheck = null;
      if (!string.IsNullOrWhiteSpace(surfaceName))
      {
        var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName!, OpenMode.ForRead);
        var diffs = new List<double>();
        var outsideSurface = new List<object?>();
        foreach (var s in structures)
        {
          if (s["rim"] is not double rim || s["rimAt"] is not double[] at) continue;
          try
          {
            var z = surface.FindElevationAtXY(at[0], at[1]);
            s["rimSurface"] = Math.Round(z, 3);
            s["rimSurfaceDiff"] = Math.Round(rim - z, 3);
            diffs.Add(rim - z);
          }
          catch (Exception e) when (e is Autodesk.AutoCAD.Runtime.Exception or ArgumentException or InvalidOperationException || e.GetType().Name.Contains("PointNotOnEntity"))
          {
            s["rimSurface"] = null;
            outsideSurface.Add(s["id"]);
          }
        }
        var sorted = diffs.OrderBy(d => d).ToList();
        surfaceCheck = new Dictionary<string, object?>
        {
          ["surface"] = surface.Name, ["n"] = sorted.Count,
          ["median"] = sorted.Count == 0 ? null : Math.Round(sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2, 3),
          ["min"] = sorted.Count == 0 ? null : Math.Round(sorted[0], 3), ["max"] = sorted.Count == 0 ? null : Math.Round(sorted[^1], 3),
          ["outsideSurface"] = outsideSurface,
        };
      }
      var bySystem = candidates.GroupBy(c => c.System ?? "unknown").ToDictionary(g => g.Key, g => g.Count());
      return new Dictionary<string, object?>
      {
        ["source"] = string.IsNullOrWhiteSpace(groupName) ? "points" : $"group {groupName}",
        ["pointCount"] = points.Count, ["structureCount"] = structures.Count,
        ["matched"] = structures.Count(s => s["match"] != null), ["unmatched"] = structures.Where(s => s["match"] == null).Select(s => s["id"]).ToList(),
        ["structures"] = structures, ["unclustered"] = unclustered,
        ["notSurveyed"] = notSurveyed, ["surfaceCheck"] = surfaceCheck,
        ["invertAboveRim"] = structures.Where(s => s["invertAboveRim"] != null).Select(s => s["id"]).ToList(),
        ["against"] = new Dictionary<string, object?> { ["networks"] = networkNames, ["layers"] = layerPatterns, ["sources"] = sourcePaths, ["includeXrefs"] = includeXrefs, ["scanned"] = scanned },
        ["candidates"] = new Dictionary<string, object?>
        {
          ["structures"] = candidates.Count(c => c.Kind == "structure"), ["blocks"] = candidates.Count(c => c.Kind == "block"), ["lineEnds"] = lineEnds.Count,
          ["bySystem"] = bySystem, ["blockSystemFrom"] = candidates.Where(c => c.Kind == "block").GroupBy(c => c.SystemFrom ?? "none").ToDictionary(g => g.Key, g => g.Count()),
        },
        ["parameters"] = new Dictionary<string, object?>
        {
          ["radius"] = o.Radius, ["matchRadius"] = o.MatchRadius, ["endTolerance"] = o.EndTolerance, ["otherEndTolerance"] = o.OtherEndTolerance, ["angleTolerance"] = o.AngleTolerance, ["systemTolerance"] = o.SystemTolerance,
          ["codes"] = o.Codes == null ? "default (s|d|v)(nb|sb|tb|rb|db|dk|mb|pu|fa|oa|sv|av|bp|sp|sk)" : (object?)o.Codes.Concat(o.CodeMap.Keys).OrderBy(k => k).ToList(),
          ["invertWords"] = o.InvertWords, ["bottomWords"] = o.BottomWords, ["rimWords"] = o.RimWords, ["crownWords"] = o.CrownWords, ["groundWords"] = o.GroundWords,
          ["codeMap"] = o.CodeMap.Count > 0 ? o.CodeMap.Keys.OrderBy(k => k).ToList() : null, ["categories"] = o.Categories.Count > 0 ? o.Categories : null,
        },
        ["warnings"] = warnings,
      };
    });
  }

  /// <summary>The vertices of a curve in model coordinates: polylines with their arcs sampled every arcStep, 2D and
  /// 3D polylines vertex by vertex, lines, and other curves (arcs, splines) sampled.</summary>
  private static List<Point3d> CurveVertices(Curve c, Matrix3d xf, double arcStep)
  {
    var list = new List<Point3d>();
    switch (c)
    {
      case Line ln:
        list.Add(ln.StartPoint.TransformBy(xf)); list.Add(ln.EndPoint.TransformBy(xf));
        break;
      case Polyline pl:
      {
        var n = pl.Closed ? pl.NumberOfVertices : pl.NumberOfVertices - 1;
        if (pl.NumberOfVertices > 0) list.Add(pl.GetPoint3dAt(0).TransformBy(xf));
        for (var i = 0; i < n; i++)
        {
          var j = (i + 1) % pl.NumberOfVertices;
          if (Math.Abs(pl.GetBulgeAt(i)) > 1e-9)
          {
            var seg = pl.GetArcSegmentAt(i);
            var k = Math.Clamp((int)Math.Ceiling(seg.Radius * Math.Abs(seg.EndAngle - seg.StartAngle) / arcStep), 2, 400);
            for (var m = 1; m < k; m++) list.Add(pl.GetPointAtParameter(i + (double)m / k).TransformBy(xf));
          }
          list.Add(pl.GetPoint3dAt(j).TransformBy(xf));
        }
        break;
      }
      case Polyline2d or Polyline3d:
        for (var t = c.StartParam; t <= c.EndParam + 1e-9; t += 1) list.Add(c.GetPointAtParameter(Math.Min(t, c.EndParam)).TransformBy(xf));
        break;
      default:
      {
        var length = c.GetDistanceAtParameter(c.EndParam) - c.GetDistanceAtParameter(c.StartParam);
        var k = Math.Clamp((int)Math.Ceiling(length / arcStep), 8, 4000);
        for (var m = 0; m <= k; m++) list.Add(c.GetPointAtDist(length * m / k).TransformBy(xf));
        break;
      }
    }
    return list;
  }
}
