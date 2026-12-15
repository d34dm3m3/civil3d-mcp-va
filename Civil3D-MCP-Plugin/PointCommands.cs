using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

public static class PointCommands
{
  /// <summary>
  /// C252 (2026-11-25): the user's pointer points (valves, a hydrant, a dozen COGO points in three projects) took a
  /// listCogoPoints, one alignmentPointToStation per point (about 40 calls) and a nearest-part search in the script.
  /// {groupName? | group?, numbers? ([int] or "101-110,112"), descriptionContains?, descriptionRegex?, bbox? {minX,
  /// minY, maxX, maxY}, alignment?, maxOffset? (with alignment: only points this near), snapTo? {networks: [names, *
  /// wildcard], maxDistance?}, limit?, offset?}: the filters narrow totalCount; station/offset (as alignmentPointToStation)
  /// and the nearest network part come per returned point.
  /// </summary>
  public static Task<object?> ListCogoPointsAsync(JsonObject? parameters)
  {
    var groupName = PluginRuntime.GetOptionalString(parameters, "groupName") ?? PluginRuntime.GetOptionalString(parameters, "group");
    var limit = PluginRuntime.GetOptionalInt(parameters, "limit") ?? int.MaxValue;
    var offset = PluginRuntime.GetOptionalInt(parameters, "offset") ?? 0;
    var numbers = ReadNumbers(parameters, "numbers", out _);
    var contains = PluginRuntime.GetOptionalString(parameters, "descriptionContains");
    Regex? regex = null;
    if (PluginRuntime.GetOptionalString(parameters, "descriptionRegex") is { Length: > 0 } pattern)
    {
      try { regex = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); }
      catch (ArgumentException e) { throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"descriptionRegex is not a valid regular expression: {e.Message}"); }
    }
    double[]? box = null;
    if (PluginRuntime.GetParameter(parameters, "bbox") is JsonObject bb)
    {
      box = new[] { "minX", "minY", "maxX", "maxY" }.Select(k => bb[k]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "bbox needs minX, minY, maxX and maxY.")).ToArray();
      if (box[0] >= box[2] || box[1] >= box[3]) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "bbox must have minX < maxX and minY < maxY.");
    }
    var alignmentName = PluginRuntime.GetOptionalString(parameters, "alignment");
    var maxOffset = PluginRuntime.GetOptionalDouble(parameters, "maxOffset");
    if (maxOffset != null && string.IsNullOrWhiteSpace(alignmentName)) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "maxOffset needs alignment.");
    var snap = PluginRuntime.GetParameter(parameters, "snapTo") as JsonObject;
    var snapNetworks = snap?["networks"] switch
    {
      JsonArray a => a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList(),
      JsonValue v when v.TryGetValue<string>(out var s) => new List<string> { s },
      _ => null,
    };
    if (snap != null && (snapNetworks == null || snapNetworks.Count == 0)) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "snapTo needs networks (names, * wildcard).");
    var snapMax = snap?["maxDistance"]?.GetValue<double>();

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      HashSet<uint>? allowedNumbers = null;
      if (!string.IsNullOrWhiteSpace(groupName))
      {
        allowedNumbers = TryGetPointNumbersForGroup(civilDoc, transaction, groupName!);
      }

      var allPoints = EnumeratePoints(civilDoc, transaction)
        .Where(p => allowedNumbers == null || allowedNumbers.Contains(p.PointNumber))
        .Where(p => numbers == null || numbers.Contains(p.PointNumber))
        .Where(p => contains == null || (p.RawDescription ?? "").Contains(contains, StringComparison.OrdinalIgnoreCase))
        .Where(p => regex == null || regex.IsMatch(p.RawDescription ?? ""))
        .Where(p => box == null || (p.Easting >= box[0] && p.Easting <= box[2] && p.Northing >= box[1] && p.Northing <= box[3]))
        .OrderBy(p => p.PointNumber)
        .ToList();

      var alignment = string.IsNullOrWhiteSpace(alignmentName) ? null : CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName!);
      var stations = new Dictionary<uint, AlignmentCommands.NearestOnAlignment>();
      AlignmentCommands.NearestOnAlignment StationOf(CogoPoint p)
      {
        if (!stations.TryGetValue(p.PointNumber, out var s)) stations[p.PointNumber] = s = AlignmentCommands.NearestStation(alignment!, p.Easting, p.Northing);
        return s;
      }
      if (alignment != null && maxOffset != null) allPoints = allPoints.Where(p => StationOf(p).Distance <= maxOffset.Value + 1e-9).ToList();

      var parts = snapNetworks == null ? null : NetworkParts(civilDoc, transaction, snapNetworks, out var snapWarnings);

      // C244: layer and styles per point (use case 2026-11-25: S and D points on their own layers, labels in a fixed colour)
      var styleNames = new Dictionary<ObjectId, string?>();
      var page = allPoints.Skip(offset).Take(limit).Select(p =>
      {
        var d = CivilObjectUtils.ToPointData(p);
        SurveyCommands.AddStyleData(d, p, transaction, styleNames);
        if (alignment != null)
        {
          var s = StationOf(p);
          d["station"] = Math.Round(s.Station, 3);
          d["offset"] = Math.Round(s.Offset, 3);
          d["distanceFromAlignment"] = Math.Round(s.Distance, 3);
          if (s.OutOfRange) d["outOfRange"] = true;
        }
        if (parts != null) d["snap"] = Snap(parts, p.Easting, p.Northing, snapMax);
        return d;
      }).ToList();

      var result = new Dictionary<string, object?>
      {
        ["totalCount"] = allPoints.Count,
        ["returnedCount"] = page.Count,
        ["points"] = page,
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
      if (alignment != null) result["alignment"] = alignment.Name;
      if (parts != null) result["snapNetworks"] = parts.Networks;
      return result;
    });
  }

  /// <summary>C252: the pipes and structures of the matched networks for snapTo.</summary>
  private sealed class SnapParts
  {
    public List<string> Networks = new();
    public List<(string Network, Pipe Pipe)> Pipes = new();
    public List<(string Network, Structure Structure)> Structures = new();
  }

  private static SnapParts NetworkParts(CivilDocument civilDoc, Transaction transaction, List<string> patterns, out List<string> warnings)
  {
    warnings = new List<string>();
    var all = PipeNetworkCommands.ListPipeNetworkNames(civilDoc, transaction).Where(n => !string.IsNullOrEmpty(n)).ToList();
    var parts = new SnapParts { Networks = all.Where(n => patterns.Any(p => PipeNetworkCommands.NetworkNameMatch(p, n))).ToList() };
    if (parts.Networks.Count == 0)
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No pipe network matches {string.Join(", ", patterns)}. Networks: {string.Join(", ", all)}.");
    foreach (var name in parts.Networks)
    {
      var net = PipeNetworkCommands.FindPipeNetworkByName(civilDoc, transaction, name, OpenMode.ForRead);
      foreach (ObjectId id in net.GetPipeIds()) parts.Pipes.Add((name, CivilObjectUtils.GetRequiredObject<Pipe>(transaction, id, OpenMode.ForRead)));
      foreach (ObjectId id in net.GetStructureIds()) parts.Structures.Add((name, CivilObjectUtils.GetRequiredObject<Structure>(transaction, id, OpenMode.ForRead)));
    }
    return parts;
  }

  /// <summary>C252: the nearest pipe (plan distance to its centre line between the ends, the point on it, the distance
  /// along from the start and the invert there) and the nearest structure (plan distance to its centre).</summary>
  private static Dictionary<string, object?>? Snap(SnapParts parts, double x, double y, double? maxDistance)
  {
    Dictionary<string, object?>? pipe = null, structure = null;
    double best = double.MaxValue;
    foreach (var (net, p) in parts.Pipes)
    {
      Point3d a = p.StartPoint, b = p.EndPoint;
      double vx = b.X - a.X, vy = b.Y - a.Y, len2 = vx * vx + vy * vy;
      var t = len2 < 1e-12 ? 0 : Math.Clamp(((x - a.X) * vx + (y - a.Y) * vy) / len2, 0, 1);
      double px = a.X + vx * t, py = a.Y + vy * t;
      var d = Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
      if (d >= best) continue;
      best = d;
      var half = p.InnerDiameterOrWidth / 2;
      pipe = new Dictionary<string, object?>
      {
        ["network"] = net, ["name"] = p.Name, ["handle"] = p.Handle.ToString(), ["distance"] = Math.Round(d, 3),
        ["x"] = Math.Round(px, 3), ["y"] = Math.Round(py, 3), ["along"] = Math.Round(Math.Sqrt(len2) * t, 3), ["length2d"] = Math.Round(Math.Sqrt(len2), 3),
        ["invertAt"] = Math.Round(a.Z + (b.Z - a.Z) * t - half, 3), ["startInvert"] = Math.Round(a.Z - half, 3), ["endInvert"] = Math.Round(b.Z - half, 3),
      };
    }
    var bestS = double.MaxValue;
    foreach (var (net, s) in parts.Structures)
    {
      var d = Math.Sqrt((x - s.Location.X) * (x - s.Location.X) + (y - s.Location.Y) * (y - s.Location.Y));
      if (d >= bestS) continue;
      bestS = d;
      structure = new Dictionary<string, object?> { ["network"] = net, ["name"] = s.Name, ["handle"] = s.Handle.ToString(), ["distance"] = Math.Round(d, 3), ["x"] = Math.Round(s.Location.X, 3), ["y"] = Math.Round(s.Location.Y, 3) };
      try { structure["rim"] = Math.Round(s.RimElevation, 3); } catch (Autodesk.AutoCAD.Runtime.Exception) { }
      try { structure["sump"] = Math.Round(s.SumpElevation, 3); } catch (Autodesk.AutoCAD.Runtime.Exception) { }
    }
    if (maxDistance is double m)
    {
      if (pipe != null && best > m) pipe = null;
      if (structure != null && bestS > m) structure = null;
    }
    if (pipe == null && structure == null) return null;
    return new Dictionary<string, object?>
    {
      ["nearest"] = structure != null && (pipe == null || bestS <= best) ? "structure" : "pipe",
      ["pipe"] = pipe, ["structure"] = structure,
    };
  }

  /// <summary>C252: point numbers from a list ([101, 102]) or ranges ("101-110,112"); ranged is true for the text form
  /// (missing numbers in a range are allowed there). Null when the parameter is absent.</summary>
  internal static HashSet<uint>? ReadNumbers(JsonObject? parameters, string name, out bool ranged)
  {
    ranged = false;
    switch (PluginRuntime.GetParameter(parameters, name))
    {
      case null: return null;
      case JsonArray a:
        var list = a.Select(n => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : (n is JsonValue s && s.TryGetValue<string>(out var t) && int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var j) ? j : 0)).ToList();
        if (list.Any(n => n <= 0)) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} must list positive point numbers. Nothing was changed.");
        return list.Select(n => (uint)n).ToHashSet();
      case JsonValue v when v.TryGetValue<string>(out var text):
        ranged = true;
        return SurveyInterpreter.ParseRanges(text) ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} '{text}' is not a number list (101-110,112). Nothing was changed.");
      case JsonValue v when v.TryGetValue<int>(out var one) && one > 0:
        return new HashSet<uint> { (uint)one };
      default:
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} must be [numbers] or a range text \"101-110,112\". Nothing was changed.");
    }
  }

  public static Task<object?> GetCogoPointAsync(JsonObject? parameters)
  {
    var pointNumber = (uint)PluginRuntime.GetRequiredInt(parameters, "pointNumber");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var point = FindPointByNumber(civilDoc, transaction, pointNumber, OpenMode.ForRead);
      var data = CivilObjectUtils.ToPointData(point);
      SurveyCommands.AddStyleData(data, point, transaction, new());   // C244
      return data;
    });
  }

  /// <summary>
  /// C134 (2026-10-14): COGO points by number to a layer (an existing layer). Use case (a project): 135 points on one
  /// layer made the drawing unreadable; the user wanted them split by type and the river bottom points turned off.
  /// setCogoPointsLayer {numbers:[...], layer}. All numbers are checked first; nothing changes if one is missing.
  /// </summary>
  public static Task<object?> SetCogoPointsLayerAsync(JsonObject? parameters)
  {
    var numbers = (PluginRuntime.GetParameter(parameters, "numbers") as JsonArray)?.Select(n => n?.GetValue<int>() ?? 0).Distinct().ToList();
    if (numbers == null || numbers.Count == 0 || numbers.Any(n => n <= 0))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "numbers must list positive point numbers. Nothing was changed.");
    var layer = PluginRuntime.GetRequiredString(parameters, "layer");
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var table = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      if (!table.Has(layer))
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No layer '{layer}'. Nothing was changed.");
      var points = numbers.Select(n => FindPointByNumber(civilDoc, transaction, (uint)n, OpenMode.ForWrite)).ToList();
      foreach (var point in points)
        point.Layer = layer;
      return new Dictionary<string, object?> { ["layer"] = layer, ["moved"] = points.Count };
    });
  }

  public static Task<object?> CreateCogoPointsAsync(JsonObject? parameters)
  {
    var pointsNode = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    if (pointsNode == null || pointsNode.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "createCogoPoints requires a non-empty 'points' array.");
    }

    var startNumber = PluginRuntime.GetOptionalInt(parameters, "startNumber");
    // C249: the three-argument CogoPoints.Add takes useNextPointNumSetting, not useDescriptionKey: the drawing's
    // description keys were never applied; useDescriptionKeys: true applies them at creation
    var useKeys = PluginRuntime.GetOptionalBool(parameters, "useDescriptionKeys") ?? false;

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var createdNumbers = new List<uint>();
      var collection = civilDoc.CogoPoints;

      for (var index = 0; index < pointsNode.Count; index++)
      {
        if (pointsNode[index] is not JsonObject pointNode)
        {
          continue;
        }

        var x = pointNode["x"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing x.");
        var y = pointNode["y"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing y.");
        var z = pointNode["z"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing z.");
        var description = pointNode["description"]?.GetValue<string?>() ?? string.Empty;

        var objectId = useKeys ? collection.Add(new Point3d(x, y, z), description, true, false, true) : collection.Add(new Point3d(x, y, z), description, true);
        var point = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, objectId, OpenMode.ForWrite);

        // C129 (2026-10-13): setting the number the point already got threw (internal error); set only a different one
        if (startNumber.HasValue && point.PointNumber != (uint)(startNumber.Value + index))
        {
          point.PointNumber = (uint)(startNumber.Value + index);
        }

        createdNumbers.Add(point.PointNumber);
      }

      return new Dictionary<string, object?>
      {
        ["created"] = createdNumbers.Count,
        ["pointNumbers"] = createdNumbers,
        ["descriptionKeys"] = useKeys,
      };
    });
  }

  /// <summary>
  /// importCogoPoints {format, data, targetSurface?}. C245 (N11, 2026-11-25): the rows are read as importSurveyPoints
  /// reads a text file (SurveyFileReader.ReadData): pnezd put the northing in x and penz the elevation in y and the
  /// northing in z, numbers were parsed with the thread's culture (a Swedish decimal comma against the comma separator)
  /// and the description was cut at the first space. Formats: pnezd, penzd (= penz), pnez, xyzd, xyz, nezd, enzd, pxy,
  /// header (a header row with Easting/Northing/Elevation); the columns after the coordinates are the description. The
  /// points get Civil's next numbers, as before; the file's own point numbers come back as fileNames.
  /// </summary>
  public static Task<object?> ImportCogoPointsAsync(JsonObject? parameters)
  {
    var format = PluginRuntime.GetRequiredString(parameters, "format").Trim().ToLowerInvariant();
    var data = PluginRuntime.GetRequiredString(parameters, "data");
    var targetSurface = PluginRuntime.GetOptionalString(parameters, "targetSurface");
    if (!string.IsNullOrWhiteSpace(targetSurface))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.API_ERROR",
        "Importing COGO points directly into a target surface is not implemented. No points were imported.");
    }
    SurveyFile file;
    try { file = SurveyFileReader.ReadData(data, format == "penz" ? "penzd" : format); }
    catch (Exception e) when (e is InvalidDataException or ArgumentException)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{e.Message} No points were imported.");
    }
    var bad = file.Records.Where(r => r.Problem != null).ToList();
    if (bad.Count > 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Rows {string.Join(", ", bad.Take(10).Select(r => r.Row))} do not give three numbers for format '{format}' ({bad[0].Problem}). No points were imported.");
    var hasNames = file.Columns.TryGetValue("name", out var nameField) && nameField != null;

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var createdNumbers = new List<uint>();
      foreach (var r in file.Records)
      {
        var objectId = civilDoc.CogoPoints.Add(new Point3d(r.X, r.Y, r.Z), r.Description, true);
        var point = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, objectId, OpenMode.ForRead);
        createdNumbers.Add(point.PointNumber);
      }

      return new Dictionary<string, object?>
      {
        ["imported"] = createdNumbers.Count,
        ["pointNumbers"] = createdNumbers,
        ["fileNames"] = hasNames ? file.Records.Select(r => r.Name).ToList() : null,
        ["format"] = format, ["separator"] = file.Separator, ["columns"] = file.Fields,
        ["warnings"] = file.Warnings,
        ["targetSurface"] = null,
      };
    });
  }

  /// <summary>
  /// deleteCogoPoints {pointNumbers? | numbers? ([int] or "101-150,160"), group?, deleteGroup?, dryRun?}. C253
  /// (2026-11-25): pointer points went with a list of numbers after every task; now a range or a whole point group
  /// (both: the group's points within the numbers). A listed number that is missing is an error (nothing is deleted);
  /// numbers of a range that are not there are reported as notFound. deleteGroup (with group) also erases the point
  /// group. dryRun lists what would go.
  /// </summary>
  public static Task<object?> DeleteCogoPointsAsync(JsonObject? parameters)
  {
    var listed = ReadNumbers(parameters, "pointNumbers", out var rangedA) ?? ReadNumbers(parameters, "numbers", out rangedA);
    var groupName = PluginRuntime.GetOptionalString(parameters, "group");
    var deleteGroup = PluginRuntime.GetOptionalBool(parameters, "deleteGroup") ?? false;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    if ((listed == null || listed.Count == 0) && string.IsNullOrWhiteSpace(groupName))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "deleteCogoPoints requires pointNumbers/numbers (a list or \"101-150\") or group.");
    }
    if (deleteGroup && string.IsNullOrWhiteSpace(groupName))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "deleteGroup needs group. Nothing was deleted.");

    Dictionary<string, object?> Body(Autodesk.AutoCAD.ApplicationServices.Document doc, CivilDocument civilDoc, Database database, Transaction transaction)
    {
      var byNumber = new Dictionary<uint, ObjectId>();
      foreach (ObjectId id in civilDoc.CogoPoints)
      {
        var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, id, OpenMode.ForRead);
        byNumber[p.PointNumber] = id;
      }
      HashSet<uint>? inGroup = string.IsNullOrWhiteSpace(groupName) ? null : PointNumbersForGroup(civilDoc, transaction, groupName!);
      var wanted = listed != null && listed.Count > 0
        ? (inGroup == null ? listed : listed.Where(inGroup.Contains).ToHashSet())
        : inGroup!;
      var notFound = wanted.Where(n => !byNumber.ContainsKey(n)).OrderBy(n => n).ToList();
      if (notFound.Count > 0 && listed != null && !rangedA && inGroup == null)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"COGO points {SurveyInterpreter.Ranges(notFound)} were not found. Nothing was deleted.");
      var deleted = new List<uint>();
      var locked = new List<uint>();
      foreach (var n in wanted.Where(byNumber.ContainsKey).OrderBy(n => n))
      {
        var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, byNumber[n], OpenMode.ForRead);
        if (p.IsLocked) { locked.Add(n); continue; }
        if (!dryRun) { p.UpgradeOpen(); p.Erase(); }
        deleted.Add(n);
      }
      var groupDeleted = false;
      if (deleteGroup && !dryRun && locked.Count == 0)
      {
        foreach (ObjectId gid in civilDoc.PointGroups)
        {
          if (gid.IsNull || gid.IsErased) continue;
          var g = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, gid, OpenMode.ForRead);
          if (!string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase)) continue;
          // the collection removes it: an erased group left a null id that broke listPointGroups (live 2026-11-25)
          civilDoc.PointGroups.Remove(gid);
          groupDeleted = true;
          break;
        }
      }
      return new Dictionary<string, object?>
      {
        ["deleted"] = dryRun ? 0 : deleted.Count,
        ["pointNumbers"] = dryRun ? new List<uint>() : deleted,
        ["numbers"] = SurveyInterpreter.Ranges(deleted),
        ["wouldDelete"] = dryRun ? SurveyInterpreter.Ranges(deleted) : null,
        ["wouldDeleteCount"] = dryRun ? deleted.Count : null,
        ["notFound"] = notFound.Count > 0 ? SurveyInterpreter.Ranges(notFound) : null,
        ["locked"] = locked.Count > 0 ? SurveyInterpreter.Ranges(locked) : null,
        ["group"] = groupName, ["groupDeleted"] = groupDeleted, ["dryRun"] = dryRun,
      };
    }

    return dryRun ? CivilExecution.ReadAsync<object?>(Body) : CivilExecution.WriteAsync<object?>(Body);
  }

  /// <summary>
  /// C254 (2026-11-25): setCogoPoints {numbers ([int] or "101-103"), description?, elevation?, x?, y?, renumberTo?,
  /// applyDescriptionKeys?, updateGroups? (true), dryRun?}. Use case: a misread code ("dnb" for "snb"), a wrong height or a
  /// point to give another number went through deleteCogoPoints + createCogoPoints (and out of its point group).
  /// x, y need one point; renumberTo is the new number (several points: the first of consecutive numbers), every target
  /// must be free. updateGroups rewrites the number lists of the point groups that held the old number. Everything is
  /// checked before the first change.
  /// </summary>
  public static Task<object?> SetCogoPointsAsync(JsonObject? parameters)
  {
    var numbers = ReadNumbers(parameters, "numbers", out _);
    if (numbers == null || numbers.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "numbers must list the points (a list or \"101-103\"). Nothing was changed.");
    var order = (PluginRuntime.GetParameter(parameters, "numbers") as JsonArray)?.Select(n => (uint)n!.GetValue<int>()).Distinct().ToList() ?? numbers.OrderBy(n => n).ToList();
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var elevation = PluginRuntime.GetOptionalDouble(parameters, "elevation");
    var x = PluginRuntime.GetOptionalDouble(parameters, "x");
    var y = PluginRuntime.GetOptionalDouble(parameters, "y");
    var renumberTo = PluginRuntime.GetOptionalInt(parameters, "renumberTo");
    var applyKeys = PluginRuntime.GetOptionalBool(parameters, "applyDescriptionKeys") ?? false;
    var updateGroups = PluginRuntime.GetOptionalBool(parameters, "updateGroups") ?? true;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    if (description == null && elevation == null && x == null && y == null && renumberTo == null && !applyKeys)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give description, elevation, x, y, renumberTo or applyDescriptionKeys. Nothing was changed.");
    if ((x != null || y != null) && order.Count != 1) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "x and y move one point; give one number. Nothing was changed.");
    if (renumberTo is <= 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "renumberTo must be positive. Nothing was changed.");

    Dictionary<string, object?> Body(Autodesk.AutoCAD.ApplicationServices.Document doc, CivilDocument civilDoc, Database database, Transaction transaction)
    {
      var byNumber = new Dictionary<uint, ObjectId>();
      foreach (ObjectId id in civilDoc.CogoPoints)
        byNumber[CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, id, OpenMode.ForRead).PointNumber] = id;
      var missing = order.Where(n => !byNumber.ContainsKey(n)).ToList();
      if (missing.Count > 0) throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No COGO points {SurveyInterpreter.Ranges(missing)}. Nothing was changed.");
      var targets = new Dictionary<uint, uint>();
      if (renumberTo is int start)
      {
        for (var i = 0; i < order.Count; i++) targets[order[i]] = (uint)(start + i);
        var taken = targets.Where(t => t.Key != t.Value && byNumber.ContainsKey(t.Value)).Select(t => t.Value).ToList();
        if (taken.Count > 0) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Point numbers {SurveyInterpreter.Ranges(taken)} are taken. Nothing was changed.");
      }
      var rows = new List<Dictionary<string, object?>>();
      foreach (var n in order)
      {
        var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, byNumber[n], OpenMode.ForRead);
        if (p.IsLocked && !dryRun) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"COGO point {n} is locked. Nothing was changed.");
        var before = new Dictionary<string, object?> { ["x"] = Math.Round(p.Easting, 4), ["y"] = Math.Round(p.Northing, 4), ["z"] = Math.Round(p.Elevation, 4), ["description"] = p.RawDescription, ["layer"] = p.Layer };
        if (!dryRun)
        {
          p.UpgradeOpen();
          if (description != null) p.RawDescription = description;
          if (elevation != null) p.Elevation = elevation.Value;
          if (x != null) p.Easting = x.Value;
          if (y != null) p.Northing = y.Value;
          if (applyKeys) p.ApplyDescriptionKeys();
          if (targets.TryGetValue(n, out var to) && to != p.PointNumber) p.PointNumber = to;   // C129: not the number it has
        }
        var after = dryRun
          ? new Dictionary<string, object?> { ["x"] = Math.Round(x ?? p.Easting, 4), ["y"] = Math.Round(y ?? p.Northing, 4), ["z"] = Math.Round(elevation ?? p.Elevation, 4), ["description"] = description ?? p.RawDescription, ["layer"] = p.Layer }
          : new Dictionary<string, object?> { ["x"] = Math.Round(p.Easting, 4), ["y"] = Math.Round(p.Northing, 4), ["z"] = Math.Round(p.Elevation, 4), ["description"] = p.RawDescription, ["layer"] = p.Layer };
        rows.Add(new Dictionary<string, object?> { ["number"] = n, ["newNumber"] = targets.TryGetValue(n, out var nn) && nn != n ? nn : null, ["before"] = before, ["after"] = after });
      }

      // point groups whose number list held an old number get the new one
      var groups = new List<Dictionary<string, object?>>();
      var moved = targets.Where(t => t.Key != t.Value).ToDictionary(t => t.Key, t => t.Value);
      if (moved.Count > 0)
        foreach (ObjectId gid in civilDoc.PointGroups)
        {
          if (gid.IsNull || gid.IsErased) continue;
          var g = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, gid, OpenMode.ForRead);
          if (g.IsAllPointsGroup || g.GetQuery() is not StandardPointGroupQuery q) continue;
          var list = SurveyInterpreter.ParseRanges(q.IncludeNumbers);
          if (list == null || !moved.Keys.Any(list.Contains)) continue;
          var hit = moved.Where(m => list.Contains(m.Key)).ToList();
          if (updateGroups)
          {
            foreach (var (from, to) in hit) { list.Remove(from); list.Add(to); }
            if (!dryRun)
            {
              g.UpgradeOpen();
              q.IncludeNumbers = SurveyInterpreter.Ranges(list);
              g.SetQuery(q);
              g.Update();
            }
          }
          groups.Add(new Dictionary<string, object?> { ["group"] = g.Name, ["numbers"] = hit.Select(h => $"{h.Key} -> {h.Value}").ToList(), ["updated"] = updateGroups && !dryRun, ["includeNumbers"] = SurveyInterpreter.Ranges(list) });
        }
      return new Dictionary<string, object?>
      {
        ["count"] = rows.Count, ["points"] = rows, ["groups"] = groups, ["dryRun"] = dryRun,
        ["warnings"] = !updateGroups && groups.Count > 0 ? new[] { "Renumbered points left point groups whose number list held the old number (updateGroups false)." } : null,
      };
    }

    return dryRun ? CivilExecution.ReadAsync<object?>(Body) : CivilExecution.WriteAsync<object?>(Body);
  }

  public static Task<object?> ListPointGroupsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var groups = new List<Dictionary<string, object?>>();
      foreach (ObjectId objectId in civilDoc.PointGroups)
      {
        if (objectId.IsNull || objectId.IsErased) continue;
        var group = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, objectId, OpenMode.ForRead);
        var query = group.GetQuery() as StandardPointGroupQuery;
        groups.Add(new Dictionary<string, object?>
        {
          ["name"] = group.Name,
          ["description"] = group.Description,
          ["pointCount"] = group.PointsCount,
          ["includePattern"] = query?.IncludeNumbers,
          ["excludePattern"] = query?.ExcludeNumbers,
        });
      }

      return new Dictionary<string, object?>
      {
        ["groups"] = groups,
      };
    });
  }

  private static IEnumerable<CogoPoint> EnumeratePoints(CivilDocument civilDoc, Transaction transaction)
  {
    foreach (ObjectId objectId in civilDoc.CogoPoints)
    {
      yield return CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, objectId, OpenMode.ForRead);
    }
  }

  private static CogoPoint FindPointByNumber(CivilDocument civilDoc, Transaction transaction, uint pointNumber, OpenMode openMode)
  {
    foreach (ObjectId objectId in civilDoc.CogoPoints)
    {
      var point = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, objectId, openMode);
      if (point.PointNumber == pointNumber)
      {
        return point;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"COGO point '{pointNumber}' was not found.");
  }

  /// <summary>C244: the point numbers of a point group (OBJECT_NOT_FOUND when there is none).</summary>
  internal static HashSet<uint> PointNumbersForGroup(CivilDocument civilDoc, Transaction transaction, string groupName) =>
    TryGetPointNumbersForGroup(civilDoc, transaction, groupName)!;

  private static HashSet<uint>? TryGetPointNumbersForGroup(CivilDocument civilDoc, Transaction transaction, string groupName)
  {
    foreach (ObjectId objectId in civilDoc.PointGroups)
    {
      if (objectId.IsNull || objectId.IsErased) continue;
      var group = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, objectId, OpenMode.ForRead);
      if (!string.Equals(group.Name, groupName, StringComparison.OrdinalIgnoreCase))
      {
        continue;
      }

      return new HashSet<uint>(group.GetPointNumbers());
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Point group '{groupName}' was not found.");
  }
}
