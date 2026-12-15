using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;

namespace Civil3DMcpPlugin;

/// <summary>
/// C242 importSurveyPoints and C244 setCogoPointsStyle / COGO point styles (2026-11-25). Use case: the user surveys existing
/// manholes with an Emlid Reach RS4 (RTK FIX, SWEREF 99 13 30 + RH 2000) and every project took the export into the
/// drawing with its own Python script:
/// read the shapefile or CSV with geopandas, check FIX, number = the receiver's number + 100, refuse when the numbers
/// exist, createCogoPoints + createPointGroup. 2026-11-25: S points red and D points green needed the
/// points' layers and styles set by hand afterwards, and the plugin could neither read nor set a point's style.
/// C245 (2026-11-25): GeoPad/SBG PXY files (.pxy, also inside a .zip) as the earlier Python PXY reader read them; numbers a PXY
/// gives twice get the next free number. C246: a coordinate or height system that differs is a conflict (allowCsMismatch
/// lets it through), the quality fields (antenna height, tilt, samples, baseline, RMS) are summarised and maxTilt
/// rejects, and plausibility checks are answered. C248: profile: true takes the code table of the rule profile
/// (bas.inmatning: layers with colour and on/off, the coloured label style copies, number offset, group name).
/// </summary>
public static partial class SurveyCommands
{
  private const double SameTolerance = 0.001;

  private sealed record Look(string? Layer, string? PointStyle, string? LabelStyle);

  /// <summary>C242: {path (.shp, a folder holding one .shp, .csv/.txt, .pxy or a .zip holding one .pxy/.csv/.txt),
  /// entry?, numberOffset=100, startNumber?, duplicateNumbers? (error|next; next for PXY), group? ("" none; default
  /// groupTemplate "Survey {device} {date}" from the file), groupTemplate?, groupDescription?, descriptionField="Desc",
  /// columns?, format?, requireFix=true, fixValues=["FIX"], maxRms? (number or {horizontal, vertical}), maxTilt?,
  /// expectVertical?, allowCsMismatch=false, layer?, createLayer=true, layers? ({name: {color, on, plot,
  /// description}} for new layers), pointStyle?, labelStyle?, styleByPrefix?, layerByPrefix?, labelStyleCopies?,
  /// applyToExisting=false, checks? ({duplicateM=0.05, maxRmsZ?} or false), codes/words/radius (as surveyStructures,
  /// for the checks), tolerance=0.001, dryRun?}.</summary>
  public static Task<object?> ImportSurveyPointsAsync(JsonObject? parameters)
  {
    var rawPath = PluginRuntime.GetRequiredString(parameters, "path");
    var entry = PluginRuntime.GetOptionalString(parameters, "entry");
    var offset = PluginRuntime.GetOptionalInt(parameters, "numberOffset") ?? 100;
    var startNumber = PluginRuntime.GetOptionalInt(parameters, "startNumber");
    var groupGiven = PluginRuntime.GetParameter(parameters, "group") is JsonNode;
    var groupName = PluginRuntime.GetOptionalString(parameters, "group");
    var groupTemplate = PluginRuntime.GetOptionalString(parameters, "groupTemplate");
    var groupDescription = PluginRuntime.GetOptionalString(parameters, "groupDescription");
    var descriptionField = PluginRuntime.GetOptionalString(parameters, "descriptionField");
    var format = PluginRuntime.GetOptionalString(parameters, "format");
    var requireFix = PluginRuntime.GetOptionalBool(parameters, "requireFix") ?? true;
    var fixValues = (PluginRuntime.GetParameter(parameters, "fixValues") as JsonArray)?.Select(n => n?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
      ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "FIX" };
    double? maxH = null, maxV = null;
    switch (PluginRuntime.GetParameter(parameters, "maxRms"))
    {
      case JsonValue v: maxH = maxV = v.GetValue<double>(); break;
      case JsonObject o: maxH = o["horizontal"]?.GetValue<double>(); maxV = o["vertical"]?.GetValue<double>(); break;
    }
    var maxTilt = PluginRuntime.GetOptionalDouble(parameters, "maxTilt");
    var expectVertical = PluginRuntime.GetOptionalString(parameters, "expectVertical");
    var allowCsMismatch = PluginRuntime.GetOptionalBool(parameters, "allowCsMismatch") ?? false;
    var duplicateMode = PluginRuntime.GetOptionalString(parameters, "duplicateNumbers")?.Trim().ToLowerInvariant();
    if (duplicateMode is not (null or "error" or "next"))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "duplicateNumbers must be error or next. Nothing was imported.");
    var layer = PluginRuntime.GetOptionalString(parameters, "layer");
    var createLayer = PluginRuntime.GetOptionalBool(parameters, "createLayer") ?? true;
    var layerSpecs = ReadLayerSpecs(parameters);
    var pointStyle = PluginRuntime.GetOptionalString(parameters, "pointStyle");
    var labelStyle = PluginRuntime.GetOptionalString(parameters, "labelStyle");
    var rules = ReadLookRules(parameters);
    var copies = ReadLabelStyleCopies(parameters);
    var applyToExisting = PluginRuntime.GetOptionalBool(parameters, "applyToExisting") ?? false;
    var useKeys = PluginRuntime.GetOptionalBool(parameters, "useDescriptionKeys") ?? false;
    var tolerance = PluginRuntime.GetOptionalDouble(parameters, "tolerance") ?? SameTolerance;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    var columns = (PluginRuntime.GetParameter(parameters, "columns") as JsonObject)?.Where(kv => kv.Value is JsonValue)
      .ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>(), StringComparer.Ordinal);
    var checksNode = PluginRuntime.GetParameter(parameters, "checks");
    var runChecks = checksNode is not JsonValue cv || !cv.TryGetValue<bool>(out var cb) || cb;
    var duplicateM = (checksNode as JsonObject)?["duplicateM"]?.GetValue<double>() ?? 0.05;
    var checkRmsZ = (checksNode as JsonObject)?["maxRmsZ"]?.GetValue<double>();
    var surveyOptions = ReadSurveyOptions(parameters);
    if (startNumber is <= 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "startNumber must be positive.");
    if (maxTilt is <= 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "maxTilt must be positive (degrees).");

    var path = ResolveSurveyPath(rawPath);
    SurveyFile file;
    try { file = SurveyFileReader.Read(path, descriptionField, columns, format, entry); }
    catch (Exception e) when (e is InvalidDataException or ArgumentException or IOException)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{path}: {e.Message} Nothing was imported.");
    }
    var warnings = new List<string>(file.Warnings);
    duplicateMode ??= file.Format == "pxy" ? "next" : "error";

    // C246 (N7): the CSV's "CS name" (Emlid: "SWEREF99 / 13 30 + RH2000 height") when the file has no .prj or .lok
    var csNames = file.Columns["csName"] != null ? file.Records.Select(r => file.Value(r, "csName")).Where(v => v != null).Distinct().ToList() : new List<string?>();
    if (file.CoordinateSystem == null && csNames.Count > 0)
    {
      var parts = csNames[0]!.Split('+', 2);
      file.CoordinateSystem = parts[0].Trim();
      if (parts.Length > 1) file.VerticalSystem = System.Text.RegularExpressions.Regex.Replace(parts[1], @"\s*height\s*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
      file.CoordinateSystemFrom = "csName";
      if (csNames.Count > 1) warnings.Add($"The file's CS name field has {csNames.Count} different values ({string.Join("; ", csNames.Take(4))}); the first was checked.");
    }

    // ---- which points are accepted and their numbers
    var rejected = new List<Dictionary<string, object?>>();
    var accepted = new List<(SurveyRecord R, uint Number)>();
    if (requireFix && file.Columns["solution"] == null) warnings.Add("The file has no solution field (Solution, Solution status): requireFix was not applied.");
    if ((maxH != null && (file.Columns["rmsE"] == null || file.Columns["rmsN"] == null)) || (maxV != null && file.Columns["rmsZ"] == null))
      warnings.Add("The file lacks an RMS field (RMS E, RMS N, Elev RMS): maxRms was applied to the fields there are.");
    if (maxTilt != null && file.Columns["tilt"] == null) warnings.Add("The file has no tilt field (Tilt angle): maxTilt was not applied.");
    double? Num(SurveyRecord r, string role) => SurveyFileReader.TryNum(file.Value(r, role), false, out var v) ? v : null;
    var nextNumber = startNumber;
    foreach (var r in file.Records)
    {
      string? Reason()
      {
        if (r.Problem != null) return r.Problem;
        var sol = file.Value(r, "solution");
        if (requireFix && file.Columns["solution"] != null && (sol == null || !fixValues.Contains(sol))) return $"solution {sol ?? "(empty)"}, not {string.Join("/", fixValues)}";
        if (maxH != null)
        {
          var h = new[] { "rmsE", "rmsN" }.Select(k => Num(r, k)).Where(v => v != null).Select(v => v!.Value).DefaultIfEmpty(0).Max();
          if (h > maxH.Value + 1e-9) return $"horizontal RMS {h:0.000} over {maxH.Value:0.000}";
        }
        if (maxV != null && Num(r, "rmsZ") is double z && z > maxV.Value + 1e-9) return $"elevation RMS {z:0.000} over {maxV.Value:0.000}";
        if (maxTilt != null && Num(r, "tilt") is double t && t > maxTilt.Value + 1e-9) return $"tilt {t:0.0} degrees over {maxTilt.Value:0.0}";
        return null;
      }
      var reason = Reason();
      if (reason == null)
      {
        uint? number = null;
        if (nextNumber != null) number = (uint)nextNumber++;
        else if (long.TryParse(r.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n + offset > 0 && n + offset <= uint.MaxValue) number = (uint)(n + offset);
        else reason = $"the name '{r.Name}' is not a whole number (give startNumber to number the points in file order)";
        if (number != null) { accepted.Add((r, number.Value)); continue; }
      }
      rejected.Add(new()
      {
        ["row"] = r.Row, ["name"] = r.Name, ["description"] = r.Description, ["reason"] = reason, ["solution"] = file.Value(r, "solution"),
        ["rmsE"] = file.Value(r, "rmsE"), ["rmsN"] = file.Value(r, "rmsN"), ["rmsZ"] = file.Value(r, "rmsZ"), ["tilt"] = file.Value(r, "tilt"),
      });
    }
    // C245: a number given twice (PXY: every survey session starts at 1 again): an error, or (duplicateNumbers next)
    // the first keeps it and the others get the next free number in the drawing
    var dupGroups = accepted.GroupBy(a => a.Number).Where(g => g.Count() > 1).ToList();
    var toRenumber = new List<(SurveyRecord R, uint Wanted, int FirstRow)>();
    if (dupGroups.Count > 0)
    {
      if (duplicateMode == "error")
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"The file gives the same number twice: {SurveyInterpreter.Ranges(dupGroups.Select(g => g.Key))} (names {string.Join(", ", dupGroups.SelectMany(g => g).Select(a => a.R.Name).Take(10))}). Give duplicateNumbers: \"next\" (the later ones get the next free numbers) or startNumber. Nothing was imported.");
      foreach (var g in dupGroups)
        foreach (var a in g.Skip(1)) toRenumber.Add((a.R, a.Number, g.First().R.Row));
      var later = toRenumber.Select(t => t.R).ToHashSet();
      accepted = accepted.Where(a => !later.Contains(a.R)).ToList();
    }

    // C246 (N1): the quality fields over the readable points, in file order
    var quality = Quality(file, accepted.ToDictionary(a => a.R.Row, a => a.Number), maxTilt, warnings);

    if (!groupGiven) groupName = DefaultGroupName(file, groupTemplate);
    if (string.IsNullOrWhiteSpace(groupName)) groupName = null;

    var exec = dryRun ? (Func<Func<Document, CivilDocument, Database, Transaction, object?>, Task<object?>>)CivilExecution.ReadAsync<object?> : CivilExecution.WriteAsync<object?>;
    return exec((doc, civilDoc, database, transaction) =>
    {
      // ---- C246 (N7): coordinate and height system against the drawing and expectVertical, before anything else
      var drawingCs = civilDoc.Settings.DrawingSettings.UnitZoneSettings.CoordinateSystemCode;
      string? csCheck = null;
      if (file.CoordinateSystem != null && !string.IsNullOrWhiteSpace(drawingCs))
      {
        string a = NormName(file.CoordinateSystem), b = NormName(drawingCs);
        csCheck = a == b || a.Contains(b) || b.Contains(a) ? "same" : "differs";
      }
      else if (file.CoordinateSystem == null) warnings.Add("The file does not tell its coordinate system (no .prj, .lok or CS name): not checked against the drawing.");
      else warnings.Add("The drawing has no coordinate system: the file's was not checked.");
      string? verticalCheck = null;
      if (!string.IsNullOrWhiteSpace(expectVertical))
      {
        if (file.VerticalSystem == null) { verticalCheck = "unknown"; warnings.Add($"The file does not tell its height system; expected {expectVertical}."); }
        else
        {
          string a = NormName(file.VerticalSystem), b = NormName(expectVertical);
          verticalCheck = a == b || a.Contains(b) || b.Contains(a) ? "same" : "differs";
        }
      }
      var csConflict = !allowCsMismatch && (csCheck == "differs" || verticalCheck == "differs");
      if (csCheck == "differs") warnings.Add($"The file's coordinate system '{file.CoordinateSystem}' ({file.CoordinateSystemFrom}) and the drawing's '{drawingCs}' differ{(allowCsMismatch ? " (allowCsMismatch: imported anyway)" : "")}.");
      if (verticalCheck == "differs") warnings.Add($"The file's height system '{file.VerticalSystem}' is not {expectVertical}{(allowCsMismatch ? " (allowCsMismatch: imported anyway)" : "")}.");

      // ---- the drawing's points: by number, and by position for points imported under other numbers
      var byNumber = new Dictionary<uint, CogoPoint>();
      foreach (ObjectId id in civilDoc.CogoPoints)
      {
        var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, id, OpenMode.ForRead);
        byNumber[p.PointNumber] = p;
      }
      var grid = byNumber.Values.GroupBy(p => (Math.Floor(p.Easting), Math.Floor(p.Northing))).ToDictionary(g => g.Key, g => g.ToList());
      bool Same(CogoPoint p, SurveyRecord r) =>
        Math.Abs(p.Easting - r.X) <= tolerance && Math.Abs(p.Northing - r.Y) <= tolerance && Math.Abs(p.Elevation - r.Z) <= tolerance
        && string.Equals((p.RawDescription ?? "").Trim(), r.Description.Trim(), StringComparison.OrdinalIgnoreCase);
      CogoPoint? AtPosition(SurveyRecord r, ICollection<uint>? notThese = null)
      {
        for (var dx = -1; dx <= 1; dx++)
          for (var dy = -1; dy <= 1; dy++)
            if (grid.TryGetValue((Math.Floor(r.X) + dx, Math.Floor(r.Y) + dy), out var list))
              foreach (var p in list) if (Same(p, r) && (notThese == null || !notThese.Contains(p.PointNumber))) return p;
        return null;
      }
      Dictionary<string, object?> Pt(SurveyRecord r) => new() { ["name"] = r.Name, ["x"] = Math.Round(r.X, 4), ["y"] = Math.Round(r.Y, 4), ["z"] = Math.Round(r.Z, 4), ["description"] = r.Description };

      // ---- C245: the later of a doubled number: the same point already in the drawing keeps its number (a rerun),
      // else the next number above the file's that is free in the drawing and in this import
      var renumbered = new List<Dictionary<string, object?>>();
      if (toRenumber.Count > 0)
      {
        var used = new HashSet<uint>(accepted.Select(a => a.Number));
        var next = used.Count > 0 ? used.Max() + 1 : (uint)Math.Max(1, offset + 1);
        foreach (var (r, wanted, firstRow) in toRenumber)
        {
          var at = AtPosition(r, used);
          uint n;
          if (at != null) n = at.PointNumber;
          else
          {
            while (byNumber.ContainsKey(next) || used.Contains(next)) next++;
            n = next++;
          }
          used.Add(n);
          accepted.Add((r, n));
          renumbered.Add(new() { ["row"] = r.Row, ["name"] = r.Name, ["fileNumber"] = wanted, ["number"] = n, ["firstRow"] = firstRow, ["existing"] = at != null, ["description"] = r.Description });
        }
        warnings.Add($"The file gives {toRenumber.Count} numbers again ({SurveyInterpreter.Ranges(toRenumber.Select(t => t.Wanted))}); they got {SurveyInterpreter.Ranges(renumbered.Select(x => (uint)x["number"]!))} (renumbered: file number -> point number).");
      }

      var existingSame = new List<(SurveyRecord R, uint Number, CogoPoint P)>();
      var toCreate = new List<(SurveyRecord R, uint Number)>();
      var collisions = new List<Dictionary<string, object?>>();
      var elsewhere = new List<Dictionary<string, object?>>();
      foreach (var (r, n) in accepted)
      {
        if (byNumber.TryGetValue(n, out var p))
        {
          if (Same(p, r)) existingSame.Add((r, n, p));
          else collisions.Add(new()
          {
            ["number"] = n, ["file"] = Pt(r),
            ["existing"] = new Dictionary<string, object?> { ["x"] = Math.Round(p.Easting, 4), ["y"] = Math.Round(p.Northing, 4), ["z"] = Math.Round(p.Elevation, 4), ["description"] = p.RawDescription },
          });
          continue;
        }
        var other = AtPosition(r);
        if (other != null) elsewhere.Add(new() { ["number"] = n, ["existingNumber"] = other.PointNumber, ["file"] = Pt(r) });
        else toCreate.Add((r, n));
      }

      // ---- layers and styles (checked before anything is written); C248: the coloured label style copies the
      // profile names are created when missing, so they count as there
      var pointStyles = StyleIndex(civilDoc.Styles.PointStyles.Cast<ObjectId>(), transaction);
      var labelStyles = StyleIndex(PointLabelStyleIds(civilDoc), transaction);
      var plannedCopies = copies.Where(c => !labelStyles.ContainsKey(c.Name)).ToList();
      var missingSources = plannedCopies.Where(c => !labelStyles.ContainsKey(c.From)).Select(c => c.From).Distinct().ToList();
      if (missingSources.Count > 0)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No point label style {string.Join(", ", missingSources.Select(s => $"'{s}'"))} to copy (labelStyleCopies). Point label styles: {string.Join(", ", labelStyles.Keys.Take(30))}. Nothing was imported.");
      Look LookOf(SurveyRecord r)
      {
        var d = (r.Description ?? "").Trim().ToLowerInvariant();
        var tokens = System.Text.RegularExpressions.Regex.Split(d, @"[\s,]+").Where(t => t.Length > 0).ToHashSet();
        var matching = rules.Where(x => x.Word ? tokens.Contains(x.Key) : d.StartsWith(x.Key, StringComparison.Ordinal))
          .OrderByDescending(x => x.Word).ThenByDescending(x => x.Key.Length).ToList();
        return new Look(matching.Select(x => x.Look.Layer).FirstOrDefault(v => v != null) ?? layer,
          matching.Select(x => x.Look.PointStyle).FirstOrDefault(v => v != null) ?? pointStyle,
          matching.Select(x => x.Look.LabelStyle).FirstOrDefault(v => v != null) ?? labelStyle);
      }
      var styled = toCreate.Select(t => (t.R, t.Number, P: (CogoPoint?)null)).Concat(applyToExisting ? existingSame.Select(t => (t.R, t.Number, P: (CogoPoint?)t.P)) : Enumerable.Empty<(SurveyRecord, uint, CogoPoint?)>())
        .Select(t => (t.Item1, t.Item2, t.Item3, Look: LookOf(t.Item1))).ToList();
      var missingStyles = styled.SelectMany(t => new[] { ("pointStyle", t.Look.PointStyle, pointStyles), ("labelStyle", t.Look.LabelStyle, labelStyles) })
        .Where(x => x.Item2 != null && !x.Item3.ContainsKey(x.Item2) && !(x.Item1 == "labelStyle" && plannedCopies.Any(c => string.Equals(c.Name, x.Item2, StringComparison.OrdinalIgnoreCase))))
        .Select(x => $"{x.Item1} '{x.Item2}'").Distinct().ToList();
      if (missingStyles.Count > 0)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No {string.Join(", ", missingStyles)} in the drawing. Point styles: {string.Join(", ", pointStyles.Keys.Take(30))}; point label styles: {string.Join(", ", labelStyles.Keys.Take(30))}. Nothing was imported.");
      var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      var missingLayers = styled.Select(t => t.Look.Layer).Where(l => l != null && !layerTable.Has(l)).Distinct(StringComparer.OrdinalIgnoreCase).Cast<string>().ToList();
      if (missingLayers.Count > 0 && !createLayer)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No layer {string.Join(", ", missingLayers)} (createLayer false). Nothing was imported.");

      // ---- C246 (N7): far from what the drawing has (its COGO points; else its extents when they hold real-world
      // coordinates): a wrong coordinate system or offset shows here
      Dictionary<string, object?>? outside = null;
      {
        double x0, y0, x1, y1;
        string basis;
        if (byNumber.Count > 0)
        {
          x0 = byNumber.Values.Min(p => p.Easting); x1 = byNumber.Values.Max(p => p.Easting); y0 = byNumber.Values.Min(p => p.Northing); y1 = byNumber.Values.Max(p => p.Northing); basis = "COGO points";
        }
        else { x0 = database.Extmin.X; y0 = database.Extmin.Y; x1 = database.Extmax.X; y1 = database.Extmax.Y; basis = "extents"; }
        var usable = x0 <= x1 && y0 <= y1 && x1 - x0 < 1e6 && y1 - y0 < 1e6 && !(basis == "extents" && x0 <= 1000 && y0 <= 1000);
        if (usable && accepted.Count > 0)
        {
          const double Far = 2000;
          var n = accepted.Count(a => a.R.X < x0 - Far || a.R.X > x1 + Far || a.R.Y < y0 - Far || a.R.Y > y1 + Far);
          outside = new() { ["count"] = n, ["distanceM"] = Far, ["basis"] = basis };
          if (n > 0) warnings.Add($"{n} points lie more than {Far:0} m from the drawing's {basis}: check the coordinate system.");
        }
      }

      var conflict = collisions.Count > 0 || elsewhere.Count > 0 || csConflict;
      var status = conflict ? "conflict" : dryRun ? "dryRun" : toCreate.Count == 0 ? "exists" : "created";
      var created = new List<uint>();
      var styleCounts = new Dictionary<string, int> { ["layer"] = 0, ["pointStyle"] = 0, ["labelStyle"] = 0 };
      var restyled = 0;
      var layersCreated = new List<Dictionary<string, object?>>();
      List<Dictionary<string, object?>> labelCopies;
      if (!conflict && !dryRun)
      {
        labelCopies = EnsureLabelStyleCopies(civilDoc, database, transaction, copies, layerSpecs, layersCreated, updateExisting: false, componentColor: "ByLayer", dryRun: false);
        foreach (ObjectId id in PointLabelStyleIds(civilDoc))
          if (transaction.GetObject(id, OpenMode.ForRead) is StyleBase s && !labelStyles.ContainsKey(s.Name)) labelStyles[s.Name] = id;
        foreach (var l in missingLayers) GetOrCreateLayer(database, transaction, l, layerSpecs, layersCreated);
        var createdIds = new Dictionary<uint, ObjectId>();
        foreach (var (r, n) in toCreate)
        {
          // C249: the three-argument Add takes useNextPointNumSetting; the five-argument one applies description keys
          var id = useKeys ? civilDoc.CogoPoints.Add(new Point3d(r.X, r.Y, r.Z), r.Description, true, false, true) : civilDoc.CogoPoints.Add(new Point3d(r.X, r.Y, r.Z), r.Description, true);
          var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, id, OpenMode.ForWrite);
          if (p.PointNumber != n) p.PointNumber = n;   // C129: setting the number it already has throws
          created.Add(n);
          createdIds[n] = id;
        }
        foreach (var (r, n, existing, look) in styled)
        {
          var p = existing ?? CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, createdIds[n], OpenMode.ForWrite);
          var changed = false;
          if (look.Layer != null && !string.Equals(p.Layer, look.Layer, StringComparison.OrdinalIgnoreCase)) { if (!p.IsWriteEnabled) p.UpgradeOpen(); p.Layer = look.Layer; styleCounts["layer"]++; changed = true; }
          if (look.PointStyle != null && p.StyleId != pointStyles[look.PointStyle]) { if (!p.IsWriteEnabled) p.UpgradeOpen(); p.StyleId = pointStyles[look.PointStyle]; styleCounts["pointStyle"]++; changed = true; }
          if (look.LabelStyle != null && p.LabelStyleId != labelStyles[look.LabelStyle]) { if (!p.IsWriteEnabled) p.UpgradeOpen(); p.LabelStyleId = labelStyles[look.LabelStyle]; styleCounts["labelStyle"]++; changed = true; }
          if (changed && existing != null) restyled++;
        }
      }
      else labelCopies = plannedCopies.Select(c => new Dictionary<string, object?> { ["name"] = c.Name, ["from"] = c.From, ["layer"] = c.Layer, ["action"] = conflict ? "none" : "wouldCreate" }).ToList();

      // ---- the point group
      object? group = null;
      var allNumbers = toCreate.Select(t => t.Number).Concat(existingSame.Select(t => t.Number)).ToList();
      if (groupName != null && !conflict && allNumbers.Count > 0)
      {
        PointGroup? g = null;
        foreach (ObjectId id in civilDoc.PointGroups)
        {
          if (id.IsNull || id.IsErased) continue;
          var pg = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, id, OpenMode.ForRead);
          if (string.Equals(pg.Name, groupName, StringComparison.OrdinalIgnoreCase)) { g = pg; break; }
        }
        var include = SurveyInterpreter.Ranges(allNumbers);
        string action;
        if (g == null)
        {
          action = dryRun ? "wouldCreate" : "created";
          if (!dryRun)
          {
            g = CivilObjectUtils.GetRequiredObject<PointGroup>(transaction, civilDoc.PointGroups.Add(groupName), OpenMode.ForWrite);
            g.Description = groupDescription ?? $"{Path.GetFileName(path)}{(file.Entry != null ? $" ({file.Entry})" : "")}: {(requireFix ? "FIX, " : "")}{(startNumber != null ? $"numbered from {startNumber}" : $"receiver number + {offset}")} (importSurveyPoints)";
            g.SetQuery(new StandardPointGroupQuery { IncludeNumbers = include });
            g.Update();
          }
        }
        else
        {
          if (created.Count > 0) { g.UpgradeOpen(); g.Update(); }
          var inGroup = new HashSet<uint>(g.GetPointNumbers());
          var q = g.GetQuery() as StandardPointGroupQuery;
          var had = q != null ? SurveyInterpreter.ParseRanges(q.IncludeNumbers) : null;
          // in a dry run the new points are not there yet: the group's number list decides
          var missing = allNumbers.Where(n => !inGroup.Contains(n) && !(had?.Contains(n) ?? false)).ToList();
          if (missing.Count == 0) action = "unchanged";
          else if (q != null && had != null)
          {
            action = dryRun ? "wouldExtend" : "extended";
            if (!dryRun)
            {
              if (!g.IsWriteEnabled) g.UpgradeOpen();
              had.UnionWith(allNumbers);
              q.IncludeNumbers = SurveyInterpreter.Ranges(had);
              g.SetQuery(q);
              g.Update();
            }
          }
          else
          {
            action = "notExtended";
            warnings.Add($"Point group '{groupName}' exists with a query that is not a plain number list; {SurveyInterpreter.Ranges(missing)} were not added to it.");
          }
          if (!dryRun && groupDescription != null && g.Description != groupDescription) { if (!g.IsWriteEnabled) g.UpgradeOpen(); g.Description = groupDescription; }
        }
        group = new Dictionary<string, object?>
        {
          ["name"] = groupName, ["action"] = action, ["includeNumbers"] = include,
          ["pointCount"] = g != null && !dryRun ? g.PointsCount : null,
        };
      }
      else if (groupName != null) group = new Dictionary<string, object?> { ["name"] = groupName, ["action"] = "none" };

      // ---- C246 (analysis 7): plausibility of the points as they stand in the drawing after the import
      object? checks = null;
      if (runChecks)
      {
        var final = accepted.Where(a => !collisions.Any(c => (uint)c["number"]! == a.Number)).ToList();
        var pts = final.Select(a => new SurveyPoint((int)a.Number, a.R.Name, a.R.X, a.R.Y, a.R.Z, a.R.Description)).ToList();
        var rmsZ = final.Select(a => (a.Number, V: Num(a.R, "rmsZ"))).Where(t => t.V != null).ToDictionary(t => (int)t.Number, t => t.V!.Value);
        var c = SurveyChecks.Run(pts, rmsZ, surveyOptions, duplicateM, checkRmsZ);
        checks = c;
        if (c["ok"] is false)
          warnings.Add($"Checks: {((System.Collections.ICollection)c["duplicates"]!).Count} duplicates within {duplicateM:0.00} m, {((System.Collections.ICollection)c["invertAboveRim"]!).Count} inverts not below the lid, {((System.Collections.ICollection)c["invertWithoutRim"]!).Count} structures with inverts but no lid, {((System.Collections.ICollection)c["rmsZOver"]!).Count} points over the elevation RMS limit (see checks).");
      }

      var answer = new Dictionary<string, object?>
      {
        ["path"] = path, ["entry"] = file.Entry, ["format"] = file.Format, ["shapeType"] = file.ShapeType, ["encoding"] = file.Encoding, ["separator"] = file.Separator,
        ["coordinateSystem"] = new Dictionary<string, object?> { ["name"] = file.CoordinateSystem, ["vertical"] = file.VerticalSystem, ["from"] = file.CoordinateSystemFrom, ["prj"] = file.PrjPath, ["csNameField"] = csNames.Count == 0 ? null : csNames },
        ["drawingCoordinateSystem"] = string.IsNullOrWhiteSpace(drawingCs) ? null : drawingCs, ["coordinateSystemCheck"] = csCheck,
        ["expectVertical"] = expectVertical, ["verticalCheck"] = verticalCheck, ["allowCsMismatch"] = allowCsMismatch, ["outsideDrawing"] = outside,
        ["fields"] = file.Fields, ["columns"] = file.Columns,
        ["status"] = status, ["dryRun"] = dryRun,
        ["records"] = file.Records.Count, ["accepted"] = accepted.Count, ["rejectedCount"] = rejected.Count, ["rejected"] = rejected,
        ["numberOffset"] = startNumber == null ? offset : null, ["startNumber"] = startNumber,
        ["numbers"] = SurveyInterpreter.Ranges(accepted.Select(a => a.Number)),
        ["duplicateNumbers"] = duplicateMode, ["renumbered"] = renumbered,
        ["created"] = created.Count, ["createdNumbers"] = SurveyInterpreter.Ranges(created),
        ["wouldCreate"] = dryRun && !conflict ? SurveyInterpreter.Ranges(toCreate.Select(t => t.Number)) : null,
        ["existing"] = existingSame.Count, ["existingNumbers"] = SurveyInterpreter.Ranges(existingSame.Select(t => t.Number)),
        ["collisions"] = collisions, ["existsUnderOtherNumber"] = elsewhere,
        ["group"] = group,
        ["layersCreated"] = !conflict && !dryRun ? layersCreated.Select(l => l["name"]).ToList() : new List<object?>(),
        // C248: the new layers with their colour and on/off (a dry run: the ones it would make)
        ["newLayers"] = !conflict && !dryRun ? layersCreated : missingLayers.Concat(plannedCopies.Select(c => c.Layer).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase).Where(l => !layerTable.Has(l))
          .Select(l => new Dictionary<string, object?> { ["name"] = l, ["action"] = conflict ? "none" : "wouldCreate", ["spec"] = layerSpecs.TryGetValue(l, out var sp) ? sp.Describe() : null }).ToList(),
        ["labelStyleCopies"] = labelCopies,
        ["styled"] = styleCounts, ["restyledExisting"] = restyled,
        ["quality"] = quality, ["checks"] = checks,
        ["warnings"] = warnings,
      };
      if (conflict)
      {
        var why = new List<string>();
        if (csConflict) why.Add(csCheck == "differs" ? $"the file's coordinate system '{file.CoordinateSystem}' is not the drawing's '{drawingCs}'" : $"the file's height system '{file.VerticalSystem}' is not {expectVertical}");
        if (collisions.Count > 0) why.Add($"{collisions.Count} numbers are taken by other points ({SurveyInterpreter.Ranges(collisions.Select(c => (uint)c["number"]!))})");
        if (elsewhere.Count > 0) why.Add($"{elsewhere.Count} points are already in the drawing under other numbers (another numberOffset?)");
        answer["message"] = $"Nothing was imported: {string.Join("; ", why)}{(csConflict ? " (allowCsMismatch: true imports anyway)" : "")}.";
      }
      if (dryRun || accepted.Count <= 2000)
        answer["points"] = accepted.OrderBy(a => a.Number).Select(a =>
        {
          var look = LookOf(a.R);
          var d = new Dictionary<string, object?>
          {
            ["number"] = a.Number, ["name"] = a.R.Name, ["x"] = Math.Round(a.R.X, 4), ["y"] = Math.Round(a.R.Y, 4), ["z"] = Math.Round(a.R.Z, 4), ["description"] = a.R.Description,
            ["layer"] = look.Layer, ["pointStyle"] = look.PointStyle, ["labelStyle"] = look.LabelStyle,
          };
          if (Num(a.R, "antennaHeight") is double ah) d["antennaHeight"] = ah;
          if (Num(a.R, "tilt") is double tl) d["tilt"] = tl;
          return d;
        }).ToList();
      return answer;
    });
  }

  private static string NormName(string? s) => new string((s ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

  /// <summary>C246 (N1): antenna heights (value: count) and where they change in file order, the largest tilt, the
  /// fewest samples, the longest baseline and the RMS, over the points with coordinates. A change of antenna height
  /// within one file is warned: a wrong pole height moves every invert by the difference (e.g. 4.095 m and 5.095 m in one file).</summary>
  private static Dictionary<string, object?>? Quality(SurveyFile file, IReadOnlyDictionary<int, uint> numberOfRow, double? maxTilt, List<string> warnings)
  {
    var rows = file.Records.Where(r => r.Problem == null).ToList();
    double? N(SurveyRecord r, string role) => SurveyFileReader.TryNum(file.Value(r, role), false, out var v) ? v : null;
    object? NumberOf(SurveyRecord r) => numberOfRow.TryGetValue(r.Row, out var n) ? n : null;
    var q = new Dictionary<string, object?>();
    if (file.Columns["antennaHeight"] != null)
    {
      var heights = new SortedDictionary<string, int>(StringComparer.Ordinal);
      var changes = new List<Dictionary<string, object?>>();
      double? last = null;
      foreach (var r in rows)
      {
        if (N(r, "antennaHeight") is not double h) continue;
        var key = h.ToString("0.000", CultureInfo.InvariantCulture);
        heights[key] = heights.GetValueOrDefault(key) + 1;
        if (last is double l && Math.Abs(l - h) > 0.0005)
          changes.Add(new() { ["fromRow"] = r.Row, ["fromName"] = r.Name, ["fromNumber"] = NumberOf(r), ["from"] = l, ["to"] = h });
        last = h;
      }
      q["antennaHeights"] = heights;
      q["antennaHeightChanges"] = changes;
      if (changes.Count > 0)
        warnings.Add($"The antenna height changes within the file: {string.Join("; ", changes.Select(c => $"{c["from"]:0.000} -> {c["to"]:0.000} from point {c["fromName"]}{(c["fromNumber"] != null ? $" (number {c["fromNumber"]})" : "")}"))}. Check the pole height of each part: an error moves every height by it.");
    }
    if (file.Columns["tilt"] != null)
    {
      var tilts = rows.Select(r => (r, t: N(r, "tilt"))).Where(x => x.t != null).ToList();
      if (tilts.Count > 0)
      {
        var worst = tilts.OrderByDescending(x => x.t).First();
        q["maxTilt"] = new Dictionary<string, object?> { ["value"] = worst.t, ["name"] = worst.r.Name, ["number"] = NumberOf(worst.r) };
        if (maxTilt != null) q["tiltOver"] = tilts.Count(x => x.t > maxTilt.Value + 1e-9);
      }
    }
    if (file.Columns["samples"] != null && rows.Select(r => N(r, "samples")).Where(v => v != null).DefaultIfEmpty().Min() is double s) q["minSamples"] = s;
    if (file.Columns["baseline"] != null && rows.Select(r => N(r, "baseline")).Where(v => v != null).DefaultIfEmpty().Max() is double b) q["maxBaseline"] = Math.Round(b, 3);
    var rmsH = rows.Select(r => new[] { N(r, "rmsE"), N(r, "rmsN") }.Where(v => v != null).Select(v => v!.Value).DefaultIfEmpty(double.NaN).Max()).Where(v => !double.IsNaN(v)).ToList();
    var rmsV = rows.Select(r => N(r, "rmsZ")).Where(v => v != null).Select(v => v!.Value).ToList();
    if (rmsH.Count > 0 || rmsV.Count > 0)
      q["rms"] = new Dictionary<string, object?>
      {
        ["maxHorizontal"] = rmsH.Count > 0 ? Math.Round(rmsH.Max(), 4) : null,
        ["maxVertical"] = rmsV.Count > 0 ? Math.Round(rmsV.Max(), 4) : null,
        ["meanVertical"] = rmsV.Count > 0 ? Math.Round(rmsV.Average(), 4) : null,
      };
    return q.Count == 0 ? null : q;
  }

  private sealed record LookRule(string Key, bool Word, Look Look);

  /// <summary>styleByPrefix {key: {layer?, pointStyle?, labelStyle?}} and layerByPrefix {key: layer}. A key is matched
  /// against the start of the description (case-insensitive, the longest key wins); a key starting with * is a word
  /// anywhere in it ("*lh": the rim points) and wins over prefixes. Each property is taken from the first rule that
  /// sets it.</summary>
  private static List<LookRule> ReadLookRules(JsonObject? parameters)
  {
    var rules = new List<LookRule>();
    void Add(string key, Look look)
    {
      var k = key.Trim().ToLowerInvariant();
      var word = k.StartsWith('*');
      if (word) k = k[1..].Trim();
      if (k.Length == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "styleByPrefix/layerByPrefix keys may not be empty.");
      rules.Add(new LookRule(k, word, look));
    }
    if (PluginRuntime.GetParameter(parameters, "styleByPrefix") is JsonObject s)
      foreach (var (k, v) in s)
      {
        if (v is not JsonObject o) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"styleByPrefix.{k} must be {{layer?, pointStyle?, labelStyle?}}.");
        Add(k, new Look(o["layer"]?.GetValue<string>(), o["pointStyle"]?.GetValue<string>(), o["labelStyle"]?.GetValue<string>()));
      }
    if (PluginRuntime.GetParameter(parameters, "layerByPrefix") is JsonObject l)
      foreach (var (k, v) in l)
        Add(k, new Look(v?.GetValue<string>(), null, null));
    return rules;
  }

  /// <summary>C243/C248: the grouping options shared by surveyStructures and the import's checks: radius, matchRadius,
  /// endTolerance, otherEndTolerance, angleTolerance, systemTolerance, invertWords, bottomWords, rimWords, crownWords,
  /// groundWords, codes ([code | {code, system?, type?}]) and categories ({type: well|valve|other}).</summary>
  internal static SurveyOptions ReadSurveyOptions(JsonObject? parameters)
  {
    var o = new SurveyOptions
    {
      Radius = PluginRuntime.GetOptionalDouble(parameters, "radius") ?? 1.5,
      MatchRadius = PluginRuntime.GetOptionalDouble(parameters, "matchRadius") ?? 2.5,
      EndTolerance = PluginRuntime.GetOptionalDouble(parameters, "endTolerance") ?? 0.8,
      OtherEndTolerance = PluginRuntime.GetOptionalDouble(parameters, "otherEndTolerance") ?? 1.5,
      AngleTolerance = PluginRuntime.GetOptionalDouble(parameters, "angleTolerance") ?? 60,
      SystemTolerance = PluginRuntime.GetOptionalDouble(parameters, "systemTolerance") ?? 0.3,
    };
    string[]? Words(string key) => (PluginRuntime.GetParameter(parameters, key) as JsonArray)?.Select(n => n?.GetValue<string>()?.Trim().ToLowerInvariant()).Where(s => !string.IsNullOrEmpty(s)).Cast<string>().ToArray();
    o.InvertWords = Words("invertWords") ?? o.InvertWords;
    o.BottomWords = Words("bottomWords") ?? o.BottomWords;
    o.RimWords = Words("rimWords") ?? o.RimWords;
    o.CrownWords = Words("crownWords") ?? o.CrownWords;
    o.GroundWords = Words("groundWords") ?? o.GroundWords;
    // the bottom words count as inverts too (botten = vg), as in the built-in lists
    if (Words("invertWords") != null && Words("bottomWords") is { } bw) o.InvertWords = o.InvertWords.Concat(bw).Distinct().ToArray();
    if (PluginRuntime.GetParameter(parameters, "codes") is JsonArray codes)
    {
      var plain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var c in codes)
      {
        if (c is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length >= 2) plain.Add(s.Trim().ToLowerInvariant());
        else if (c is JsonObject co && co["code"]?.GetValue<string>() is string code)
          o.CodeMap[code.Trim().ToLowerInvariant()] = ((co["system"]?.GetValue<string>() ?? code[..1]).ToLowerInvariant(), (co["type"]?.GetValue<string>() ?? code[1..]).ToLowerInvariant());
        else throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "codes lists codes (\"snb\": system the first letter, type the rest) or {code, system?, type?}.");
      }
      // a code list (plain codes and the code map, the profile's table) replaces the built-in pattern
      o.Codes = plain;
    }
    if (PluginRuntime.GetParameter(parameters, "categories") is JsonObject cats)
      foreach (var (type, v) in cats)
        if (v is JsonValue cv && cv.TryGetValue<string>(out var cat) && cat is "well" or "valve" or "other") o.Categories[type] = cat;
        else throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"categories.{type} must be well, valve or other.");
    return o;
  }

  /// <summary>The default group name: groupTemplate ("Survey {device} {date}"; {file} = the file name without
  /// extension) with the device's last word (Dev type "Emlid Reach RS4" gives RS4) and the date of the first point
  /// (Avg start), else the PXY header's date, else the file's time.</summary>
  private static string DefaultGroupName(SurveyFile file, string? template)
  {
    var date = file.Records.Select(r => file.Value(r, "date")).FirstOrDefault(v => v != null && v.Length >= 10 && char.IsDigit(v[0]))?[..10]
      ?? file.HeaderDate
      ?? (file.Modified ?? File.GetLastWriteTime(file.Path)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    var device = file.Records.Select(r => file.Value(r, "device")).FirstOrDefault(v => v != null);
    var shortDevice = device?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
    var stem = Path.GetFileNameWithoutExtension(file.Entry ?? file.Path);
    var name = (template ?? "Survey {device} {date}").Replace("{device}", shortDevice).Replace("{date}", date).Replace("{file}", stem);
    return System.Text.RegularExpressions.Regex.Replace(name, @"\s+", " ").Trim();
  }

  /// <summary>A .shp, .csv, .txt, .pxy or .zip, or a folder with exactly one .shp (Emlid's "name.shp" export is a
  /// folder holding Points.shp). Checked against the read roots before the file system is asked.</summary>
  private static string ResolveSurveyPath(string rawPath)
  {
    string? folder = null;
    try { folder = FileBoundary.ResolveLocalReadDirectory(rawPath); }
    catch (JsonRpcDispatchException e) when (e.Code == "CIVIL3D.OBJECT_NOT_FOUND") { }
    if (folder == null) return FileBoundary.ResolveLocalReadPath(rawPath, ".shp", ".csv", ".txt", ".pxy", ".zip");
    var shps = Directory.GetFiles(folder, "*.shp", SearchOption.TopDirectoryOnly);
    if (shps.Length == 1) return FileBoundary.ResolveLocalReadPath(shps[0], ".shp");
    throw new JsonRpcDispatchException(shps.Length == 0 ? "CIVIL3D.OBJECT_NOT_FOUND" : "CIVIL3D.INVALID_INPUT",
      shps.Length == 0 ? $"No .shp in {folder}." : $"{folder} holds {shps.Length} shapefiles ({string.Join(", ", shps.Select(Path.GetFileName))}); give the file.");
  }

  // ------------------------------------------------------------------ C244 styles of COGO points

  internal static Dictionary<string, ObjectId> StyleIndex(IEnumerable<ObjectId> ids, Transaction transaction)
  {
    var map = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
    foreach (var id in ids)
      if (transaction.GetObject(id, OpenMode.ForRead) is StyleBase s && !map.ContainsKey(s.Name)) map[s.Name] = id;
    return map;
  }

  internal static IEnumerable<ObjectId> PointLabelStyleIds(CivilDocument civilDoc)
  {
    var collection = civilDoc.Styles.LabelStyles.PointLabelStyles.LabelStyles;
    var seen = new HashSet<ObjectId>();
    foreach (ObjectId id in collection) if (seen.Add(id)) yield return id;
    foreach (ObjectId id in collection.GetDescendantIds()) if (seen.Add(id)) yield return id;
  }

  /// <summary>C244: a point's layer and styles for listCogoPoints/getCogoPoint: pointStyle and labelStyle are the
  /// point's own (&lt;default&gt; = taken from its point group), pointStyleOverride/labelStyleOverride a point group's
  /// override when one is set, effectivePointStyle/effectiveLabelStyle what is drawn (override, else own, else the
  /// primary point group's).</summary>
  internal static void AddStyleData(Dictionary<string, object?> data, CogoPoint point, Transaction transaction, Dictionary<ObjectId, string?> names)
  {
    string? Name(ObjectId id)
    {
      if (id.IsNull) return null;
      if (names.TryGetValue(id, out var n)) return n;
      try { n = transaction.GetObject(id, OpenMode.ForRead) is StyleBase s ? s.Name : null; }
      catch (Autodesk.AutoCAD.Runtime.Exception) { n = null; }
      return names[id] = n;
    }
    ObjectId Try(Func<ObjectId> f) { try { return f(); } catch (Autodesk.AutoCAD.Runtime.Exception) { return ObjectId.Null; } catch (InvalidOperationException) { return ObjectId.Null; } }
    var own = Try(() => point.StyleId);
    var ownLabel = Try(() => point.LabelStyleId);
    var over = Try(() => point.StyleIdOverride);
    var overLabel = Try(() => point.LabelStyleIdOverride);
    ObjectId groupStyle = ObjectId.Null, groupLabel = ObjectId.Null;
    string? primary = null;
    var pg = Try(() => point.PrimaryPointGroupId);
    if (!pg.IsNull && transaction.GetObject(pg, OpenMode.ForRead) is PointGroup g)
    {
      primary = g.Name;
      groupStyle = Try(() => g.PointStyleId);
      groupLabel = Try(() => g.PointLabelStyleId);
    }
    data["layer"] = point.Layer;
    data["pointStyle"] = own.IsNull ? "<default>" : Name(own);
    data["labelStyle"] = ownLabel.IsNull ? "<default>" : Name(ownLabel);
    if (!over.IsNull && over != own) data["pointStyleOverride"] = Name(over);
    if (!overLabel.IsNull && overLabel != ownLabel) data["labelStyleOverride"] = Name(overLabel);
    data["effectivePointStyle"] = Name(!over.IsNull ? over : !own.IsNull ? own : groupStyle);
    data["effectiveLabelStyle"] = Name(!overLabel.IsNull ? overLabel : !ownLabel.IsNull ? ownLabel : groupLabel);
    data["primaryPointGroup"] = primary;
  }

  /// <summary>C244: {numbers?: [int] | group?: string, pointStyle?, labelStyle? ("&lt;default&gt;": back to the point
  /// group's), dryRun?}. All numbers and styles are checked first; nothing changes when one is missing.</summary>
  public static Task<object?> SetCogoPointsStyleAsync(JsonObject? parameters)
  {
    var numbers = (PluginRuntime.GetParameter(parameters, "numbers") as JsonArray)?.Select(n => n?.GetValue<int>() ?? 0).ToList();
    var groupName = PluginRuntime.GetOptionalString(parameters, "group");
    var pointStyle = PluginRuntime.GetOptionalString(parameters, "pointStyle");
    var labelStyle = PluginRuntime.GetOptionalString(parameters, "labelStyle");
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    if ((numbers == null || numbers.Count == 0) == string.IsNullOrWhiteSpace(groupName))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give numbers (point numbers) or group (a point group name), one of them. Nothing was changed.");
    if (numbers != null && numbers.Any(n => n <= 0)) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "numbers must be positive. Nothing was changed.");
    if (pointStyle == null && labelStyle == null) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give pointStyle, labelStyle or both. Nothing was changed.");
    const string Default = "<default>";

    var exec = dryRun ? (Func<Func<Document, CivilDocument, Database, Transaction, object?>, Task<object?>>)CivilExecution.ReadAsync<object?> : CivilExecution.WriteAsync<object?>;
    return exec((doc, civilDoc, database, transaction) =>
    {
      var wanted = numbers != null ? numbers.Select(n => (uint)n).Distinct().ToList() : PointCommands.PointNumbersForGroup(civilDoc, transaction, groupName!).OrderBy(n => n).ToList();
      var byNumber = new Dictionary<uint, ObjectId>();
      foreach (ObjectId id in civilDoc.CogoPoints)
      {
        var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, id, OpenMode.ForRead);
        if (wanted.Contains(p.PointNumber)) byNumber[p.PointNumber] = id;
      }
      var missing = wanted.Where(n => !byNumber.ContainsKey(n)).ToList();
      if (missing.Count > 0) throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No COGO points {SurveyInterpreter.Ranges(missing)}. Nothing was changed.");
      ObjectId Resolve(string? name, Dictionary<string, ObjectId> index, string what)
      {
        if (name == null || name == Default) return ObjectId.Null;
        return index.TryGetValue(name, out var id) ? id
          : throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No {what} '{name}'. {what}s: {string.Join(", ", index.Keys.Take(40))}. Nothing was changed.");
      }
      var ps = Resolve(pointStyle, StyleIndex(civilDoc.Styles.PointStyles.Cast<ObjectId>(), transaction), "point style");
      var ls = Resolve(labelStyle, StyleIndex(PointLabelStyleIds(civilDoc), transaction), "point label style");
      int changed = 0, unchanged = 0;
      var overridden = new List<uint>();
      foreach (var n in wanted)
      {
        var p = CivilObjectUtils.GetRequiredObject<CogoPoint>(transaction, byNumber[n], OpenMode.ForRead);
        var c = false;
        if (pointStyle != null && p.StyleId != ps) { if (!dryRun) { p.UpgradeOpen(); p.StyleId = ps; } c = true; }
        if (labelStyle != null && p.LabelStyleId != ls) { if (!dryRun) { if (!p.IsWriteEnabled) p.UpgradeOpen(); p.LabelStyleId = ls; } c = true; }
        if (c) changed++; else unchanged++;
        try
        {
          if ((pointStyle != null && !p.StyleIdOverride.IsNull && p.StyleIdOverride != ps) || (labelStyle != null && !p.LabelStyleIdOverride.IsNull && p.LabelStyleIdOverride != ls)) overridden.Add(n);
        }
        catch (Autodesk.AutoCAD.Runtime.Exception) { }
      }
      var warnings = new List<string>();
      if (overridden.Count > 0) warnings.Add($"A point group overrides the style of {SurveyInterpreter.Ranges(overridden)}: what is drawn is the group's (point group properties, Overrides).");
      return new Dictionary<string, object?>
      {
        ["numbers"] = SurveyInterpreter.Ranges(wanted), ["count"] = wanted.Count, ["pointStyle"] = pointStyle, ["labelStyle"] = labelStyle,
        ["changed"] = changed, ["unchanged"] = unchanged, ["dryRun"] = dryRun, ["overridden"] = SurveyInterpreter.Ranges(overridden), ["warnings"] = warnings,
      };
    });
  }
}
