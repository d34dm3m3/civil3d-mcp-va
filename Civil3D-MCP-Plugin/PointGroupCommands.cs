using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for Civil 3D Point Group management and point export/transform.
///
/// Uses the documented PointGroup and StandardPointGroupQuery managed APIs.
/// </summary>
public static class PointGroupCommands
{
  // -------------------------------------------------------------------------
  // createPointGroup
  // -------------------------------------------------------------------------

  public static Task<object?> CreatePointGroupAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var description = PluginRuntime.GetOptionalString(parameters, "description") ?? string.Empty;
    var includeNumbers = PluginRuntime.GetOptionalString(parameters, "includeNumbers");
    var excludeNumbers = PluginRuntime.GetOptionalString(parameters, "excludeNumbers");
    var includeDescriptions = PluginRuntime.GetOptionalString(parameters, "includeDescriptions");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var newGroupId = civilDoc.PointGroups.Add(name);
      var newGroup = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, newGroupId, OpenMode.ForWrite);
      newGroup.Description = description;
      ApplyStandardQuery(newGroup, includeNumbers, excludeNumbers, includeDescriptions);

      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["handle"] = CivilObjectUtils.GetHandle(newGroup),
        ["created"] = true,
      };
    });
  }

  // -------------------------------------------------------------------------
  // updatePointGroup
  // -------------------------------------------------------------------------

  /// <summary>updatePointGroup {name, description?, includeNumbers?, excludeNumbers?, includeDescriptions?, C250:
  /// pointStyle?, labelStyle? (the group's styles), overridePointStyle?, overrideLabelStyle? (the group's style drawn
  /// whatever the points have; default true when the style is given), dryRun?}. Use case (analysis point 3, 2026-11-25):
  /// the plugin read a group's override (C244) but could not set it; the styles are checked before anything changes.</summary>
  public static Task<object?> UpdatePointGroupAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var includeNumbers = PluginRuntime.GetOptionalString(parameters, "includeNumbers");
    var excludeNumbers = PluginRuntime.GetOptionalString(parameters, "excludeNumbers");
    var includeDescriptions = PluginRuntime.GetOptionalString(parameters, "includeDescriptions");
    var pointStyle = PluginRuntime.GetOptionalString(parameters, "pointStyle");
    var labelStyle = PluginRuntime.GetOptionalString(parameters, "labelStyle");
    var overridePoint = PluginRuntime.GetOptionalBool(parameters, "overridePointStyle") ?? (pointStyle != null ? true : null);
    var overrideLabel = PluginRuntime.GetOptionalBool(parameters, "overrideLabelStyle") ?? (labelStyle != null ? true : null);
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;

    Dictionary<string, object?> Body(Autodesk.AutoCAD.ApplicationServices.Document doc, Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database, Transaction transaction)
    {
      var group = FindPointGroupByName(civilDoc, transaction, name, OpenMode.ForRead);
      ObjectId ps = ObjectId.Null, ls = ObjectId.Null;
      if (pointStyle != null)
      {
        var index = SurveyCommands.StyleIndex(civilDoc.Styles.PointStyles.Cast<ObjectId>(), transaction);
        ps = index.TryGetValue(pointStyle, out var id) ? id : throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No point style '{pointStyle}'. Point styles: {string.Join(", ", index.Keys.Take(40))}. Nothing was changed.");
      }
      if (labelStyle != null)
      {
        var index = SurveyCommands.StyleIndex(SurveyCommands.PointLabelStyleIds(civilDoc), transaction);
        ls = index.TryGetValue(labelStyle, out var id) ? id : throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No point label style '{labelStyle}'. Point label styles: {string.Join(", ", index.Keys.Take(40))}. Nothing was changed.");
      }
      string? Name(ObjectId id) => id.IsNull ? null : (transaction.GetObject(id, OpenMode.ForRead) as Autodesk.Civil.DatabaseServices.Styles.StyleBase)?.Name;
      Dictionary<string, object?> State() => new()
      {
        ["pointStyle"] = Name(group.PointStyleId), ["overridePointStyle"] = group.IsPointStyleOverridden,
        ["labelStyle"] = Name(group.PointLabelStyleId), ["overrideLabelStyle"] = group.IsPointLabelStyleOverridden,
      };
      var before = State();
      if (!dryRun)
      {
        group.UpgradeOpen();
        if (description != null) group.Description = description;
        ApplyStandardQuery(group, includeNumbers, excludeNumbers, includeDescriptions);
        if (pointStyle != null) group.PointStyleId = ps;
        if (labelStyle != null) group.PointLabelStyleId = ls;
        if (overridePoint != null) group.IsPointStyleOverridden = overridePoint.Value;
        if (overrideLabel != null) group.IsPointLabelStyleOverridden = overrideLabel.Value;
      }
      var after = dryRun ? new Dictionary<string, object?>
      {
        ["pointStyle"] = pointStyle ?? before["pointStyle"], ["overridePointStyle"] = overridePoint ?? before["overridePointStyle"],
        ["labelStyle"] = labelStyle ?? before["labelStyle"], ["overrideLabelStyle"] = overrideLabel ?? before["overrideLabelStyle"],
      } : State();
      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["updated"] = !dryRun,
        ["dryRun"] = dryRun,
        ["styles"] = new Dictionary<string, object?> { ["before"] = before, ["after"] = after },
        ["pointCount"] = group.PointsCount,
      };
    }

    return dryRun ? CivilExecution.ReadAsync<object?>(Body) : CivilExecution.WriteAsync<object?>(Body);
  }

  // -------------------------------------------------------------------------
  // deletePointGroup
  // -------------------------------------------------------------------------

  public static Task<object?> DeletePointGroupAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var group = FindPointGroupByName(civilDoc, transaction, name, OpenMode.ForRead);
      // C253: removed through the collection; Erase left a null id in PointGroups (listPointGroups failed after it)
      civilDoc.PointGroups.Remove(group.ObjectId);

      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["deleted"] = true,
      };
    });
  }

  // -------------------------------------------------------------------------
  // exportCogoPoints
  // -------------------------------------------------------------------------

  /// <summary>
  /// exportCogoPoints {format? (pnezd), groupName? | group?, pointNumbers?, delimiter? (","), decimals? (4), header?
  /// (csv: a header row), output? (a .csv/.txt/.xyz file in the export roots), overwrite?}. C245 (N11, 2026-11-25):
  /// "pnezd" wrote the easting before the northing and "penz" the elevation before the northing, the numbers followed
  /// the thread's culture (a Swedish decimal comma against a comma separator) and nothing was written to a file. Now:
  /// pnezd = number, northing, easting, elevation, description; penzd (= penz) = number, easting, northing, elevation,
  /// description; pnez without description; xyzd/xyz = easting, northing, elevation (description); csv = number, name,
  /// easting, northing, elevation, description (quoted when it holds the delimiter); invariant numbers with the given
  /// decimals, points by number.
  /// </summary>
  public static Task<object?> ExportCogoPointsAsync(JsonObject? parameters)
  {
    var format = (PluginRuntime.GetOptionalString(parameters, "format") ?? "pnezd").Trim().ToLowerInvariant();
    var groupName = PluginRuntime.GetOptionalString(parameters, "groupName") ?? PluginRuntime.GetOptionalString(parameters, "group");
    var numbersNode = PluginRuntime.GetParameter(parameters, "pointNumbers") as JsonArray;
    var delimiter = PluginRuntime.GetOptionalString(parameters, "delimiter") ?? ",";
    var decimals = PluginRuntime.GetOptionalInt(parameters, "decimals") ?? 4;
    var header = PluginRuntime.GetOptionalBool(parameters, "header") ?? false;
    var output = PluginRuntime.GetOptionalString(parameters, "output");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    if (format is not ("pnezd" or "penzd" or "penz" or "pnez" or "xyzd" or "xyz" or "csv"))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unsupported export format: {format} (pnezd, penzd, penz, pnez, xyzd, xyz, csv).");
    if (decimals is < 0 or > 8) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "decimals must be 0-8.");
    if (delimiter.Length == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "delimiter may not be empty.");
    var outPath = string.IsNullOrWhiteSpace(output) ? null : FileBoundary.ResolveLocalExportPath(output!, overwrite, ".csv", ".txt", ".xyz");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      HashSet<uint>? allowedNumbers = null;

      if (!string.IsNullOrWhiteSpace(groupName))
      {
        var group = FindPointGroupByName(civilDoc, transaction, groupName!, OpenMode.ForRead);
        allowedNumbers = new HashSet<uint>(group.GetPointNumbers());
      }

      if (numbersNode != null && numbersNode.Count > 0)
      {
        var explicit_ = new HashSet<uint>(numbersNode.Select(n => (uint)(n?.GetValue<int>() ?? 0)).Where(n => n > 0));
        allowedNumbers = allowedNumbers == null ? explicit_ : new HashSet<uint>(allowedNumbers.Intersect(explicit_));
      }

      var culture = System.Globalization.CultureInfo.InvariantCulture;
      var f = "F" + decimals.ToString(culture);
      string N(double v) => v.ToString(f, culture);
      const string Quote = "\"";
      string D(string? text)
      {
        var t = text ?? "";
        if (format == "csv" && (t.Contains(delimiter, StringComparison.Ordinal) || t.Contains(Quote, StringComparison.Ordinal))) return Quote + t.Replace(Quote, Quote + Quote) + Quote;
        return t;
      }
      const string Eol = "\r\n";
      var sb = new StringBuilder();
      if (header && format == "csv") sb.Append(string.Join(delimiter, "Point", "Name", "Easting", "Northing", "Elevation", "Description")).Append(Eol);
      var points = new List<CogoPoint>();
      foreach (ObjectId objectId in civilDoc.CogoPoints)
      {
        var point = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, objectId, OpenMode.ForRead);
        if (allowedNumbers != null && !allowedNumbers.Contains(point.PointNumber)) continue;
        points.Add(point);
      }
      foreach (var point in points.OrderBy(p => p.PointNumber))
      {
        string P = point.PointNumber.ToString(culture), E = N(point.Easting), No = N(point.Northing), Z = N(point.Elevation);
        var fields = format switch
        {
          "pnezd" => new[] { P, No, E, Z, D(point.RawDescription) },
          "pnez" => new[] { P, No, E, Z },
          "penzd" or "penz" => new[] { P, E, No, Z, D(point.RawDescription) },
          "xyzd" => new[] { E, No, Z, D(point.RawDescription) },
          "xyz" => new[] { E, No, Z },
          _ => new[] { P, D(point.PointName), E, No, Z, D(point.RawDescription) },
        };
        sb.Append(string.Join(delimiter, fields)).Append(Eol);
      }
      var text = sb.ToString();
      var result = new Dictionary<string, object?>
      {
        ["format"] = format,
        ["exportedCount"] = points.Count,
        ["columns"] = format switch
        {
          "pnezd" => "number, northing, easting, elevation, description",
          "pnez" => "number, northing, easting, elevation",
          "penzd" or "penz" => "number, easting, northing, elevation, description",
          "xyzd" => "easting, northing, elevation, description",
          "xyz" => "easting, northing, elevation",
          _ => "number, name, easting, northing, elevation, description",
        },
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
      if (outPath != null)
      {
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        FileBoundary.WriteAllTextAtomic(outPath, text, new UTF8Encoding(false), overwrite, ".csv", ".txt", ".xyz");
        result["output"] = outPath;
        result["bytes"] = new FileInfo(outPath).Length;
        result["encoding"] = "utf-8";
        result["preview"] = text.Split(Eol).Take(3).ToList();
      }
      else result["data"] = text;
      return result;
    });
  }

  // -------------------------------------------------------------------------
  // transformCogoPoints
  // -------------------------------------------------------------------------

  public static Task<object?> TransformCogoPointsAsync(JsonObject? parameters)
  {
    var numbersNode = PluginRuntime.GetParameter(parameters, "pointNumbers") as JsonArray;
    var translateX = PluginRuntime.GetOptionalDouble(parameters, "translateX") ?? 0;
    var translateY = PluginRuntime.GetOptionalDouble(parameters, "translateY") ?? 0;
    var translateZ = PluginRuntime.GetOptionalDouble(parameters, "translateZ") ?? 0;
    var rotateRadians = PluginRuntime.GetOptionalDouble(parameters, "rotateRadians") ?? 0;
    var scaleFactor = PluginRuntime.GetOptionalDouble(parameters, "scaleFactor") ?? 1.0;
    var groupName = PluginRuntime.GetOptionalString(parameters, "groupName");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      HashSet<uint>? targetNumbers = null;

      if (numbersNode != null && numbersNode.Count > 0)
      {
        targetNumbers = new HashSet<uint>(numbersNode.Select(n => (uint)(n?.GetValue<int>() ?? 0)).Where(n => n > 0));
      }
      else if (!string.IsNullOrWhiteSpace(groupName))
      {
        var group = FindPointGroupByName(civilDoc, transaction, groupName!, OpenMode.ForRead);
        targetNumbers = new HashSet<uint>(group.GetPointNumbers());
      }

      var transformedCount = 0;
      var sinRot = Math.Sin(rotateRadians);
      var cosRot = Math.Cos(rotateRadians);

      foreach (ObjectId objectId in civilDoc.CogoPoints)
      {
        var point = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, objectId, OpenMode.ForRead);
        if (targetNumbers != null && !targetNumbers.Contains(point.PointNumber)) continue;

        var writablePoint = transaction.GetObject(objectId, OpenMode.ForWrite) as CogoPoint;
        if (writablePoint == null) continue;

        var x = writablePoint.Location.X;
        var y = writablePoint.Location.Y;
        var z = writablePoint.Location.Z;

        // Scale around origin
        x *= scaleFactor;
        y *= scaleFactor;

        // Rotate around origin
        if (rotateRadians != 0)
        {
          var rx = x * cosRot - y * sinRot;
          var ry = x * sinRot + y * cosRot;
          x = rx;
          y = ry;
        }

        // Translate
        x += translateX;
        y += translateY;
        z += translateZ;

        SetPointCoordinate(writablePoint, x, y, z);
        transformedCount++;
      }

      return new Dictionary<string, object?>
      {
        ["transformedCount"] = transformedCount,
        ["translateX"] = translateX,
        ["translateY"] = translateY,
        ["translateZ"] = translateZ,
        ["rotateRadians"] = rotateRadians,
        ["scaleFactor"] = scaleFactor,
      };
    });
  }

  // -------------------------------------------------------------------------
  // addPointGroupToSurface (C255)
  // -------------------------------------------------------------------------

  /// <summary>
  /// C255 (2026-11-25): addPointGroupToSurface {surface, group, excludeCodes? [words], derivedGroup?, rebuild? (true),
  /// dryRun?}. Use case (analysis point 8): a project took the RS4 points into the TIN with addSurfacePoints in blocks of
  /// vertices, which the surface does not remember; a point group in the surface's definition follows the group. With
  /// excludeCodes (inverts, bottoms, crowns: "vg", "botten", "gh") a derived group (default "{group} utan {codes}")
  /// takes the group's points without the descriptions holding those words (raw description patterns "w", "w *",
  /// "* w", "* w *", any case); its members are checked against the plugin's own word test, and when Civil 3D's
  /// matching differs the derived group gets the plain number list instead (mode numbers). A group already in the
  /// surface's definition is not added again.
  /// </summary>
  public static Task<object?> AddPointGroupToSurfaceAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surface");
    var groupName = PluginRuntime.GetRequiredString(parameters, "group");
    var exclude = (PluginRuntime.GetParameter(parameters, "excludeCodes") as JsonArray)?.Select(n => n is JsonValue v && v.TryGetValue<string>(out var t) ? t.Trim().ToLowerInvariant() : null)
      .OfType<string>().Where(t => t.Length > 0).Distinct().ToList() ?? new List<string>();
    if (exclude.Any(w => w.Any(c => !char.IsLetterOrDigit(c))))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "excludeCodes are words (letters and digits), e.g. [vg, botten]. Nothing was changed.");
    var derivedName = PluginRuntime.GetOptionalString(parameters, "derivedGroup")?.Trim();
    var rebuild = PluginRuntime.GetOptionalBool(parameters, "rebuild") ?? true;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;

    Dictionary<string, object?> Body(Autodesk.AutoCAD.ApplicationServices.Document doc, Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database, Transaction transaction)
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead) as TinSurface
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Surface '{surfaceName}' is not a TIN surface. Nothing was changed.");
      var source = FindPointGroupByName(civilDoc, transaction, groupName, OpenMode.ForRead);
      var sourceNumbers = new HashSet<uint>(source.GetPointNumbers());
      var descriptions = new Dictionary<uint, string>();
      foreach (ObjectId id in civilDoc.CogoPoints)
      {
        var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, id, OpenMode.ForRead);
        if (sourceNumbers.Contains(p.PointNumber)) descriptions[p.PointNumber] = p.RawDescription ?? "";
      }
      var spaces = new[] { ' ', '\t' };
      bool Excluded(string d) => d.Trim().ToLowerInvariant().Split(spaces, StringSplitOptions.RemoveEmptyEntries).Any(exclude.Contains);
      var keep = descriptions.Where(kv => !Excluded(kv.Value)).Select(kv => kv.Key).ToHashSet();
      var excludedNumbers = descriptions.Keys.Where(n => !keep.Contains(n)).OrderBy(n => n).ToList();

      PointGroup target = source;
      Dictionary<string, object?>? derived = null;
      if (exclude.Count > 0)
      {
        var name = string.IsNullOrEmpty(derivedName) ? $"{source.Name} utan {string.Join(" ", exclude)}" : derivedName!;
        var patterns = string.Join(",", exclude.SelectMany(w => { var a = SurveyCodeTable.AnyCase(w); return new[] { a, a + " *", "* " + a, "* " + a + " *" }; }));
        PointGroup? existing = null;
        foreach (ObjectId gid in civilDoc.PointGroups)
        {
          if (gid.IsNull || gid.IsErased) continue;
          var g = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, gid, OpenMode.ForRead);
          if (string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)) { existing = g; break; }
        }
        string action = existing == null ? (dryRun ? "wouldCreate" : "created") : (dryRun ? "wouldUpdate" : "updated");
        string mode = "query";
        List<uint>? mismatch = null;
        if (!dryRun)
        {
          var g = existing ?? CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, civilDoc.PointGroups.Add(name), OpenMode.ForRead);
          g.UpgradeOpen();
          g.Description = $"{source.Name} without the descriptions holding {string.Join(", ", exclude)} (addPointGroupToSurface, surface {surface.Name})";
          var q = new StandardPointGroupQuery();
          q.PointGroups.Add(source.Name);
          q.ExcludeRawDescriptions = patterns;
          g.SetQuery(q);
          g.Update();
          var got = new HashSet<uint>(g.GetPointNumbers());
          if (!got.SetEquals(keep))
          {
            mismatch = got.Except(keep).Concat(keep.Except(got)).OrderBy(n => n).ToList();
            mode = "numbers";
            g.SetQuery(new StandardPointGroupQuery { IncludeNumbers = SurveyInterpreter.Ranges(keep) });
            g.Update();
          }
          target = g;
        }
        derived = new Dictionary<string, object?>
        {
          ["name"] = name, ["action"] = action, ["mode"] = mode, ["excludeRawDescriptions"] = patterns,
          ["pointCount"] = keep.Count, ["excluded"] = SurveyInterpreter.Ranges(excludedNumbers), ["excludedCount"] = excludedNumbers.Count,
          ["queryMismatch"] = mismatch == null ? null : SurveyInterpreter.Ranges(mismatch),
        };
      }

      var already = false;
      var ops = surface.Operations;
      for (var i = 0; i < ops.Count; i++)
        if (ops[i] is SurfaceOperationAddPointGroup add && !target.ObjectId.IsNull && add.PointGroupId == target.ObjectId) { already = true; break; }
      int? before = null, after = null;
      try { before = surface.GetGeneralProperties().NumberOfPoints; } catch (Exception e) when (e is Autodesk.AutoCAD.Runtime.Exception or InvalidOperationException) { before = 0; }
      if (!dryRun && !already)
      {
        surface.UpgradeOpen();
        surface.PointGroupsDefinition.AddPointGroup(target.ObjectId);
        if (rebuild) surface.Rebuild();
      }
      try { after = surface.GetGeneralProperties().NumberOfPoints; } catch (Exception e) when (e is Autodesk.AutoCAD.Runtime.Exception or InvalidOperationException) { after = 0; }
      return new Dictionary<string, object?>
      {
        ["surface"] = surface.Name, ["group"] = source.Name, ["sourcePointCount"] = sourceNumbers.Count,
        ["addedGroup"] = derived?["name"] ?? source.Name, ["derivedGroup"] = derived,
        ["action"] = already ? "alreadyInSurface" : dryRun ? "wouldAdd" : "added", ["rebuilt"] = !dryRun && rebuild && !already,
        ["surfacePointsBefore"] = before, ["surfacePointsAfter"] = dryRun ? null : after, ["dryRun"] = dryRun,
      };
    }

    return dryRun ? CivilExecution.ReadAsync<object?>(Body) : CivilExecution.WriteAsync<object?>(Body);
  }

  // -------------------------------------------------------------------------
  // Private helpers
  // -------------------------------------------------------------------------

  private static PointGroup FindPointGroupByName(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction,
    string name,
    OpenMode mode)
  {
    foreach (ObjectId objectId in civilDoc.PointGroups)
    {
      if (objectId.IsNull || objectId.IsErased) continue;
      var group = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, objectId, mode);
      if (string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return group;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Point group '{name}' was not found.");
  }

  private static void ApplyStandardQuery(
    PointGroup group,
    string? includeNumbers,
    string? excludeNumbers,
    string? includeDescriptions)
  {
    if (includeNumbers == null && excludeNumbers == null && includeDescriptions == null)
    {
      return;
    }

    var existingQuery = group.GetQuery();
    if (existingQuery is not null && existingQuery is not StandardPointGroupQuery)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.CONFLICT",
        $"Point group '{group.Name}' uses a custom query. Standard filters were not applied because doing so would discard its existing QueryString criteria.");
    }

    var query = existingQuery as StandardPointGroupQuery ?? new StandardPointGroupQuery();
    if (includeNumbers != null) query.IncludeNumbers = includeNumbers;
    if (excludeNumbers != null) query.ExcludeNumbers = excludeNumbers;
    if (includeDescriptions != null) query.IncludeRawDescriptions = includeDescriptions;
    group.SetQuery(query);
    group.Update();
  }

  private static void SetPointCoordinate(CogoPoint point, double x, double y, double z)
  {
    try
    {
      point.Easting = x;
      point.Northing = y;
      point.Elevation = z;
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.API_ERROR",
        $"COGO point {point.PointNumber} could not be moved: {exception.Message}");
    }
  }
}
