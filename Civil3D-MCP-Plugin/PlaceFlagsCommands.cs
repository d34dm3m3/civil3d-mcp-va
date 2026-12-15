using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;
using AcEntity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin;

/// <summary>
/// C241 placeFlags (F9, 2026-11-25): flags (multileaders without arrow, framed and masked, text level on the sheet)
/// placed free of texts, network parts and each other, as one rerunnable call. Use case: the original Python text
/// layout and the projects' plan and profile flag scripts (9 scripts, about 1 600 lines) read the obstacles, scored candidate positions in Python and wrote the flags one at a time with
/// a Python-side guard for hand-moved flags).
///
/// The placement is FlagPlacer (FlagPlacementMath.cs, the Python algorithm ported and checked against it on the same
/// cases). The flags are drawn with drawEntities (C223) under idPrefix, so a flag the user moved by hand is left as it
/// is (drawEntities' rule), and its box and leader are obstacles for the others; flags of the prefix that no item
/// names are erased (eraseStale). Flags written by the earlier Python flag class (idData {beraknad: computed text point, pil: arrow, manuell: manual}) count
/// as hand-moved when their text lies more than tolerance from the position Python computed, as there.
/// </summary>
public static class PlaceFlagsCommands
{
  private sealed record FlagItem(int Index, string Id, double X, double Y, string Text, List<(double X, double Y)> Extra, List<double>? Directions,
    string? Layer, (double X, double Y)? Fixed, List<string> CrossPipes, double Weight);

  /// <summary>Attach: the side the text grows to from its text point (ML: to the right); Leaders: the leader lines as
  /// drawn, each arrow, last vertex, landing's end (C262).</summary>
  private sealed record OldFlag(string Id, string Handle, bool Manual, string Reason, double TextX, double TextY, List<(double X, double Y)> Arrows,
    string? Contents, JsonObject? Data, bool HasState, bool Locked, string Attach, List<List<(double X, double Y)>> Leaders);

  /// <summary>Sizes: the texts' measured width, height and descent of the last line (model units) by their MText
  /// contents; GapPerH and DoglegPerH: the landing gap and dogleg length addMLeader will draw with, in text heights;
  /// LeftAttach and RightAttach: the style's text attachment for a leader from the left and from the right (C262).</summary>
  private sealed record Scene(List<(double X, double Y)> Area, double Rotation, double? Scale, string? ViewportHandle, List<OldFlag> Old,
    List<List<(double X, double Y)>> Soft, List<FlagScene.ScenePipe> Pipes, List<FlagScene.SceneStructure> Structures,
    List<(List<(double X, double Y)> Pts, double R, bool Closed, string What)> Hard, Dictionary<string, int> Counts, List<string> Notes,
    Dictionary<string, (double W, double H, double Descent)> Sizes, double GapPerH, double DoglegPerH, string? Style, string? LeftAttach, string? RightAttach);

  private static string AsContents(string text) => text.Replace("\r\n", "\\P").Replace("\n", "\\P");

  /// <summary>C262: a multileader's leader lines as drawn: arrow, last vertex and, with a landing, its end (the last
  /// vertex moved the dogleg length along the dogleg direction).</summary>
  private static List<List<(double X, double Y)>> LeaderLines(MLeader ml, Matrix3d xf)
  {
    var lines = new List<List<(double X, double Y)>>();
    foreach (var li in ml.GetLeaderIndexes())
    {
      Vector3d? dogleg = null;
      try
      {
        if (ml.EnableDogleg && ml.GetDoglegLength((int)li) is var dl && dl > 0 && ml.GetDogleg((int)li) is var dv && dv.Length > 1e-12) dogleg = dv.GetNormal() * dl;
      }
      catch (Autodesk.AutoCAD.Runtime.Exception) { }
      foreach (var ln in ml.GetLeaderLineIndexes((int)li))
      {
        var a = ml.GetFirstVertex((int)ln).TransformBy(xf);
        var pts = new List<(double X, double Y)> { (a.X, a.Y) };
        try
        {
          var last = ml.GetLastVertex((int)ln);
          var b = last.TransformBy(xf);
          pts.Add((b.X, b.Y));
          if (dogleg is { } d) { var e = (last + d).TransformBy(xf); pts.Add((e.X, e.Y)); }
        }
        catch (Autodesk.AutoCAD.Runtime.Exception) { var t = ml.TextLocation.TransformBy(xf); pts.Add((t.X, t.Y)); }
        lines.Add(pts);
      }
    }
    return lines;
  }

  private static double Num(JsonNode? n, string what) =>
    n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d
    : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{what} must be a number. Nothing was changed.");

  private static (double X, double Y) XYOf(JsonNode? n, string what) => n switch
  {
    JsonObject o when o["x"] != null && o["y"] != null => (Num(o["x"], what + ".x"), Num(o["y"], what + ".y")),
    JsonArray a when a.Count >= 2 => (Num(a[0], what + "[0]"), Num(a[1], what + "[1]")),
    _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{what} must be {{x, y}} or [x, y]. Nothing was changed."),
  };

  private static List<string> Strings(JsonNode? n) => (n as JsonArray)?.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null)
    .OfType<string>().Where(s => s.Length > 0).ToList() ?? new List<string>();

  /// <summary>C241: {idPrefix, layout? (its plan viewport: viewport? handle, else the one showing most anchors) | area?
  /// ([[x, y], ...] model polygon or {minX, minY, maxX, maxY}) with twist? (the viewport twist, degrees; the text runs
  /// along -twist), items: [{id, anchor {x, y}, text, extraAnchors?: [{x, y}], directions?: [degrees on the sheet,
  /// counterclockwise from its x axis], layer?, fixed?: {x, y} (text position given, no search)}], textHeight (model)
  /// | textHeightMm (paper, with layout or scale), obstacles?: {networks (["*"]), layerContains ([]: hard objects on
  /// layers containing any), includeXrefs (false), softLines (true: lines and polylines on visible layers count as
  /// lines under a box), texts (true: texts, mtexts and multileaders are hard), clearance (0.15 x h), structureClearance
  /// (0.1 x h), textClearance (0.1 x h), reserve (0.35 x h), flagClearance (0.4 x h: least distance between two flags'
  /// frames), leaderClearance (0.12 x h: least distance between a leader and another flag's frame)}, keepManual (true),
  /// eraseStale (true), manualText keep|update, tolerance (0.05), layer ("NOT-FLAGGA"), frame (true), mask (true),
  /// arrowhead ("none"), drawOrderTop (true), margin (1.0 x h, from the area's edge), inset (0: anchors inside the area
  /// shrunk by inset), dryRun?}.
  /// C262 (2026-12-08): the box that is tested is the frame that is drawn. Each text is measured as an MText in the
  /// multileader style's text style (ActualWidth, ActualHeight), the frame's distance from the text and the landing's
  /// length come from the style (LandingGap, DoglegLength, scaled as addMLeader scales them), a candidate is the
  /// leader's last vertex, and the answer gives per flag (searched, fixed and hand-moved) attach, box (the frame's four
  /// corners) and leader (arrow, last vertex, landing's end) in model coordinates, plus flagModel with the measures used.</summary>
  public static async Task<object?> PlaceFlagsAsync(JsonObject? parameters, CancellationToken cancellationToken)
  {
    var idPrefix = PluginRuntime.GetRequiredString(parameters, "idPrefix").Trim();
    if (idPrefix.Length == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "idPrefix must not be empty. Nothing was changed.");
    var layoutName = PluginRuntime.GetOptionalString(parameters, "layout")?.Trim();
    var vpHandle = PluginRuntime.GetOptionalString(parameters, "viewport")?.Trim();
    var areaNode = PluginRuntime.GetParameter(parameters, "area");
    if (string.IsNullOrEmpty(layoutName) == (areaNode == null))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give layout (its plan viewport is the area) or area (a model polygon), not both. Nothing was changed.");
    var twistGiven = PluginRuntime.GetOptionalDouble(parameters, "twist");
    var keepManual = PluginRuntime.GetOptionalBool(parameters, "keepManual") ?? true;
    var eraseStale = PluginRuntime.GetOptionalBool(parameters, "eraseStale") ?? true;
    var manualText = (PluginRuntime.GetOptionalString(parameters, "manualText") ?? "keep").Trim().ToLowerInvariant();
    if (manualText is not ("keep" or "update")) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "manualText must be keep or update. Nothing was changed.");
    var tolerance = PluginRuntime.GetOptionalDouble(parameters, "tolerance") ?? 0.05;
    var defLayer = PluginRuntime.GetOptionalString(parameters, "layer") ?? "NOT-FLAGGA";
    var frame = PluginRuntime.GetOptionalBool(parameters, "frame") ?? true;
    var mask = PluginRuntime.GetOptionalBool(parameters, "mask") ?? true;
    var arrowhead = PluginRuntime.GetOptionalString(parameters, "arrowhead") ?? "none";
    var drawOrderTop = PluginRuntime.GetOptionalBool(parameters, "drawOrderTop") ?? true;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    var hGiven = PluginRuntime.GetOptionalDouble(parameters, "textHeight");
    var hMm = PluginRuntime.GetOptionalDouble(parameters, "textHeightMm");
    var scaleGiven = PluginRuntime.GetOptionalDouble(parameters, "scale");
    if (hGiven == null && hMm == null) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give textHeight (model units) or textHeightMm (paper mm, with layout or scale). Nothing was changed.");
    var ob = PluginRuntime.GetParameter(parameters, "obstacles") as JsonObject ?? new JsonObject();
    var networks = ob["networks"] is JsonArray ? Strings(ob["networks"]) : new List<string> { "*" };
    var hardLayers = Strings(ob["layerContains"]);
    var includeXrefs = ob["includeXrefs"]?.GetValue<bool>() ?? false;
    var softLines = ob["softLines"]?.GetValue<bool>() ?? true;
    var texts = ob["texts"]?.GetValue<bool>() ?? true;
    // C265: what lies on the sheet itself over the plan viewport (north arrow, legend, notes) is in the way too
    var paperObjects = ob["paperObjects"]?.GetValue<bool>() ?? true;
    var search = PluginRuntime.GetParameter(parameters, "search") as JsonObject ?? new JsonObject();
    var sceneFile = PluginRuntime.GetOptionalString(parameters, "sceneFile")?.Trim();
    if (!string.IsNullOrEmpty(sceneFile) && (!Path.IsPathFullyQualified(sceneFile) || !Directory.Exists(Path.GetDirectoryName(sceneFile))))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"sceneFile must be a full path in a folder that exists ('{sceneFile}'). Nothing was changed.");
    if (!string.IsNullOrEmpty(sceneFile)) sceneFile = FileBoundary.ResolveExportPath(sceneFile, true, ".json");   // C267: refused before anything is read

    if (PluginRuntime.GetParameter(parameters, "items") is not JsonArray itemList)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "items must be a list of {id, anchor {x, y}, text}. Nothing was changed.");
    var items = itemList.Select((n, i) =>
    {
      var w = $"items[{i}]";
      if (n is not JsonObject o) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{w} must be an object. Nothing was changed.");
      var id = o["id"] is JsonValue iv && iv.TryGetValue<string>(out var s) ? s.Trim() : "";
      if (id.Length == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{w} needs an id. Nothing was changed.");
      if (id.StartsWith(idPrefix, StringComparison.Ordinal)) id = id[idPrefix.Length..];
      var (x, y) = XYOf(o["anchor"], w + ".anchor");
      var text = o["text"] is JsonValue tv && tv.TryGetValue<string>(out var t) && t.Length > 0 ? t
        : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{w} ({id}) needs text. Nothing was changed.");
      var extra = (o["extraAnchors"] as JsonArray)?.Select((q, k) => XYOf(q, $"{w}.extraAnchors[{k}]")).ToList() ?? new List<(double X, double Y)>();
      var dirs = (o["directions"] as JsonArray)?.Select((q, k) => Num(q, $"{w}.directions[{k}]")).ToList();
      (double X, double Y)? fixedAt = o["fixed"] != null ? XYOf(o["fixed"], w + ".fixed") : null;
      return new FlagItem(i, id, x, y, text, extra, dirs, o["layer"] is JsonValue lv && lv.TryGetValue<string>(out var l) && l.Trim().Length > 0 ? l.Trim() : null, fixedAt,
        Strings(o["crossPipes"]), o["weight"] != null ? Num(o["weight"], w + ".weight") : 1.0);
    }).ToList();
    foreach (var dup in items.GroupBy(it => it.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"id '{dup.Key}' is given {dup.Count()} times. Nothing was changed.");

    // ---- read: the area, the existing flags of the prefix, the obstacles
    var scene = await CivilExecution.ReadAsync((doc, civilDoc, database, transaction) =>
    {
      var notes = new List<string>();
      List<(double X, double Y)> area;
      double rotation;
      double? scale = scaleGiven;
      string? usedVp = null;
      Viewport? viewport = null;
      ObjectId sheetId = ObjectId.Null, paperVpId = ObjectId.Null;
      if (!string.IsNullOrEmpty(layoutName))
      {
        var layout = LayoutCommands.FindLayout(database, transaction, layoutName!);
        sheetId = layout.BlockTableRecordId;
        var paperVp = ViewportCommands.PaperViewportId(layout, transaction);
        paperVpId = paperVp;
        var cands = new List<(Viewport Vp, List<double[]> Poly)>();
        foreach (ObjectId id in (BlockTableRecord)transaction.GetObject(layout.BlockTableRecordId, OpenMode.ForRead))
          if (id != paperVp && transaction.GetObject(id, OpenMode.ForRead) is Viewport vp && ViewportCommands.ModelPolygon(vp) is { } poly)
            if (vpHandle == null || string.Equals(vp.Handle.ToString(), vpHandle, StringComparison.OrdinalIgnoreCase)) cands.Add((vp, poly));
        if (cands.Count == 0)
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", vpHandle == null ? $"Layout '{layoutName}' has no viewport with a view. Nothing was changed."
            : $"Layout '{layoutName}' has no viewport {vpHandle}. Nothing was changed.");
        var pick = cands.OrderByDescending(c => items.Count(it => ViewportCommands.InPolygon(c.Poly, it.X, it.Y))).ThenByDescending(c => c.Vp.Width * c.Vp.Height).First();
        viewport = pick.Vp;
        area = pick.Poly.Select(p => (p[0], p[1])).ToList();
        rotation = -pick.Vp.TwistAngle * 180 / Math.PI;
        scale ??= 1000.0 / pick.Vp.CustomScale;
        usedVp = pick.Vp.Handle.ToString();
      }
      else
      {
        area = areaNode switch
        {
          JsonArray a when a.Count >= 3 => a.Select((q, k) => XYOf(q, $"area[{k}]")).ToList(),
          JsonObject b => new List<(double X, double Y)>
          {
            (Num(b["minX"], "area.minX"), Num(b["minY"], "area.minY")), (Num(b["maxX"], "area.maxX"), Num(b["minY"], "area.minY")),
            (Num(b["maxX"], "area.maxX"), Num(b["maxY"], "area.maxY")), (Num(b["minX"], "area.minX"), Num(b["maxY"], "area.maxY")),
          },
          _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "area must be a polygon [[x, y], ...] (3 or more) or {minX, minY, maxX, maxY}. Nothing was changed."),
        };
        rotation = -(twistGiven ?? 0);
      }
      var h = hGiven ?? (scale is double sc ? hMm!.Value * sc / 1000.0
        : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "textHeightMm needs layout or scale. Nothing was changed."));
      double minX = area.Min(p => p.X) - 5 * h, maxX = area.Max(p => p.X) + 5 * h, minY = area.Min(p => p.Y) - 5 * h, maxY = area.Max(p => p.Y) + 5 * h;
      bool Near(Extents3d e) => !(e.MaxPoint.X < minX || e.MinPoint.X > maxX || e.MaxPoint.Y < minY || e.MinPoint.Y > maxY);

      // layers that do not show: off or frozen in the drawing, frozen in the viewport
      var hidden = new HashSet<ObjectId>();
      var hiddenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      var lt = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      foreach (ObjectId lid in lt)
        if (transaction.GetObject(lid, OpenMode.ForRead) is LayerTableRecord l && (l.IsOff || l.IsFrozen)) { hidden.Add(lid); hiddenNames.Add(l.Name); }
      var hiddenOnSheet = new HashSet<ObjectId>(hidden);   // the sheet's own objects: a viewport freeze does not hide them
      if (viewport != null)
        foreach (ObjectId lid in viewport.GetFrozenLayers())
        {
          hidden.Add(lid);
          if (transaction.GetObject(lid, OpenMode.ForRead) is LayerTableRecord l) hiddenNames.Add(l.Name);
        }

      // ---- the prefix's flags and whether they were moved by hand
      var old = new List<OldFlag>();
      foreach (var ex in DrawEntitiesCommands.ReadExisting(database, transaction, idPrefix, null, tolerance))
      {
        if (!database.TryGetObjectId(new Handle(Convert.ToInt64(ex.Handle, 16)), out var oid) || transaction.GetObject(oid, OpenMode.ForRead) is not MLeader ml
            || ml.ContentType != ContentType.MTextContent) continue;
        var arrows = new List<(double X, double Y)>();
        foreach (var li in ml.GetLeaderIndexes())
          foreach (var ln in ml.GetLeaderLineIndexes((int)li)) { var v = ml.GetFirstVertex((int)ln); arrows.Add((v.X, v.Y)); }
        string? contents;
        using (var mt = ml.MText) contents = mt?.Contents;
        var data = ex.ItemData as JsonObject;
        var manual = false; var reason = "";
        if (ex.HasState)
        {
          if (ex.ChangedByHand) { manual = true; reason = $"changed by hand since placeFlags wrote it (moved {ex.Moved?.ToString("0.###", CultureInfo.InvariantCulture) ?? "?"} m or text edited)"; }
          else if (data?["manual"]?.GetValue<bool>() == true) { manual = true; reason = "kept as hand-moved (earlier run)"; }
        }
        else if (ex.RawData is { Length: > 0 } raw && raw[0] == '{')
        {
          // a flag of the earlier Python flag class: {beraknad: [x, y] (computed), pil (arrow), manuell (manual)}
          try
          {
            if (JsonNode.Parse(raw) is JsonObject py)
            {
              if (py["manuell"]?.GetValue<bool>() == true) { manual = true; reason = "marked manual by the earlier Python flag tool"; }
              else if (py["beraknad"] is JsonArray b && b.Count >= 2)
              {
                var d = Math.Sqrt(Math.Pow(ml.TextLocation.X - b[0]!.GetValue<double>(), 2) + Math.Pow(ml.TextLocation.Y - b[1]!.GetValue<double>(), 2));
                if (d > tolerance) { manual = true; reason = $"moved {d:0.###} m from the position the earlier Python flag tool computed"; }
              }
            }
          }
          catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException) { }
        }
        old.Add(new OldFlag(ex.Id[idPrefix.Length..], ex.Handle, manual && keepManual, reason, ml.TextLocation.X, ml.TextLocation.Y, arrows, contents, data, ex.HasState, ex.Locked,
          ml.TextAlignmentType == TextAlignmentType.RightAlignment ? "MR" : "ML", LeaderLines(ml, Matrix3d.Identity)));
      }

      // ---- C262: the multileader style addMLeader draws with (the current one, else Standard): the landing gap (the
      // frame's distance from the text) and the dogleg in text heights, and the texts' real size in its text style.
      // Before, the width was taken as 0.68 x h per character and the height from the line count; the real width is
      // 0.50-0.80 x h per character and accents and descenders add up to 0.6 x h to a line.
      var counts0 = new Dictionary<string, int>();
      var styleId = database.MLeaderstyle;
      if (styleId.IsNull)
      {
        var styles = (DBDictionary)transaction.GetObject(database.MLeaderStyleDictionaryId, OpenMode.ForRead);
        if (styles.Contains("Standard")) styleId = styles.GetAt("Standard");
      }
      double gapPerH = 0.4, doglegPerH = 1.0;
      var textStyleId = ObjectId.Null;
      string? styleName = null, leftAttach = null, rightAttach = null;
      if (!styleId.IsNull && transaction.GetObject(styleId, OpenMode.ForRead) is MLeaderStyle mls)
      {
        styleName = mls.Name;
        textStyleId = mls.TextStyleId;
        var factor = mls.TextHeight > 0 ? h / mls.TextHeight : 1.0;
        gapPerH = mls.LandingGap * factor / h;
        doglegPerH = mls.DoglegLength * factor / h;
        leftAttach = mls.GetTextAttachmentType(LeaderDirectionType.LeftLeader).ToString();
        rightAttach = mls.GetTextAttachmentType(LeaderDirectionType.RightLeader).ToString();
      }
      var sizes = new Dictionary<string, (double W, double H, double Descent)>(StringComparer.Ordinal);
      var unmeasured = new HashSet<string>(StringComparer.Ordinal);
      string? measureError = null;
      void Measure(string? text)
      {
        if (string.IsNullOrEmpty(text)) return;
        var key = AsContents(text);
        if (sizes.ContainsKey(key) || unmeasured.Contains(key)) return;
        try
        {
          using var mt = new MText();
          mt.SetDatabaseDefaults(database);
          if (!textStyleId.IsNull) mt.TextStyleId = textStyleId;
          mt.Contents = key;
          mt.TextHeight = h;
          mt.Attachment = AttachmentPoint.TopLeft;
          mt.Location = Point3d.Origin;
          double w = mt.ActualWidth, hh = mt.ActualHeight;
          // the descent of the last line decides where the landing meets the text (FlagPlacer.LandingDrops)
          double de;
          try { de = mt.Descent; } catch (Autodesk.AutoCAD.Runtime.Exception) { de = double.NaN; }
          if (!(de >= 0 && de <= hh)) de = double.NaN;
          if (w > 0 && hh > 0 && double.IsFinite(w) && double.IsFinite(hh)) sizes[key] = (w, hh, de);
          else unmeasured.Add(key);
        }
        catch (Autodesk.AutoCAD.Runtime.Exception ex) { unmeasured.Add(key); measureError = ex.Message; }
      }
      foreach (var it in items) Measure(it.Text);
      foreach (var o in old.Where(o => o.Manual)) Measure(o.Contents);
      if (unmeasured.Count > 0)
        notes.Add($"{unmeasured.Count} text(s) could not be measured{(measureError == null ? "" : $" ({measureError})")}: their size is estimated from the character count");
      counts0["textsMeasured"] = sizes.Count;
      counts0["textsEstimated"] = unmeasured.Count;
      var oldHandles = old.Select(o => o.Handle).ToHashSet(StringComparer.OrdinalIgnoreCase);

      // ---- networks: pipes (soft x 10, hard, reserved) and structure bodies (hard). C265: read with what their styles
      // draw in plan (a pipe's walls, a structure's symbol and its size), and the parts on the line (valves, hydrants)
      // too, so that FlagRun can test the body that is drawn. Before, a pipe was its centre line and a structure a
      // circle of its inner diameter, and a valve was no obstacle at all.
      var pipes = new List<FlagScene.ScenePipe>();
      var structures = new List<FlagScene.SceneStructure>();
      bool Shown(Autodesk.Civil.DatabaseServices.Styles.DisplayStyle ds) => ds.Visible && !(ds.Layer is { Length: > 0 } ln && hiddenNames.Contains(ln));
      static double Try(Func<double> f) { try { var v = f(); return double.IsFinite(v) ? v : 0; } catch (Exception) { return 0; } }
      var pipeStyles = new Dictionary<ObjectId, (bool In, bool Out, string? Type, string? Units, double Inner, double Outer, string? Name)>();
      (bool In, bool Out, string? Type, string? Units, double Inner, double Outer, string? Name) PipeStyleOf(ObjectId id)
      {
        if (pipeStyles.TryGetValue(id, out var v)) return v;
        v = (false, false, null, null, 0, 0, null);
        try
        {
          if (!id.IsNull && transaction.GetObject(id, OpenMode.ForRead) is PipeStyle ps)
          {
            var po = ps.PlanOption;
            v = (Shown(ps.GetDisplayStylePlan(PipeDisplayStylePlanType.InsideWalls)), Shown(ps.GetDisplayStylePlan(PipeDisplayStylePlanType.OutsideWalls)),
              po.WallSizeType.ToString(), po.WallSizeOptions.ToString(), po.InnerDiameter, po.OuterDiameter, ps.Name);
          }
        }
        catch (Exception e) when (e is Autodesk.AutoCAD.Runtime.Exception or InvalidOperationException or ArgumentException) { }
        pipeStyles[id] = v;
        return v;
      }
      // a symbol block's extents in its own units, and whether its outline is a circle (a circle as wide as the block)
      var blockExtents = new Dictionary<string, (double[]? Box, bool Round)>(StringComparer.OrdinalIgnoreCase);
      (double[]? Box, bool Round) BlockExtentsOf(string? name)
      {
        if (string.IsNullOrEmpty(name)) return (null, false);
        if (blockExtents.TryGetValue(name, out var found)) return found;
        double[]? box = null;
        var widest = 0.0;
        try
        {
          var bt = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
          if (bt.Has(name))
            foreach (ObjectId eid in (BlockTableRecord)transaction.GetObject(bt[name], OpenMode.ForRead))
              if (transaction.GetObject(eid, OpenMode.ForRead) is AcEntity en && en is not AttributeDefinition)
                try
                {
                  var x = en.GeometricExtents;
                  box = box == null ? new[] { x.MinPoint.X, x.MinPoint.Y, x.MaxPoint.X, x.MaxPoint.Y }
                    : new[] { Math.Min(box[0], x.MinPoint.X), Math.Min(box[1], x.MinPoint.Y), Math.Max(box[2], x.MaxPoint.X), Math.Max(box[3], x.MaxPoint.Y) };
                  if (en is Circle circle) widest = Math.Max(widest, 2 * circle.Radius);
                }
                catch (Autodesk.AutoCAD.Runtime.Exception) { }
        }
        catch (Autodesk.AutoCAD.Runtime.Exception) { }
        var info = (box, box != null && widest >= 0.95 * Math.Max(box[2] - box[0], box[3] - box[1]));
        blockExtents[name] = info;
        return info;
      }
      var structureStyles = new Dictionary<ObjectId, (FlagScene.SceneSymbol? Symbol, string? Name)>();
      (FlagScene.SceneSymbol? Symbol, string? Name) StructureStyleOf(ObjectId id)
      {
        if (structureStyles.TryGetValue(id, out var v)) return v;
        v = (null, null);
        try
        {
          if (!id.IsNull && transaction.GetObject(id, OpenMode.ForRead) is StructureStyle ss)
          {
            var po = ss.PlanOption;
            var (blockBox, blockRound) = BlockExtentsOf(po.SymbolBlockName);
            v = (new FlagScene.SceneSymbol(Shown(ss.GetDisplayStylePlan(StructureDisplayStylePlanType.Structure)), po.PlanViewOptions.ToString(), po.SymbolBlockName,
              blockBox, po.SizeType.ToString(), po.Size, po.SymbolBlockXScale, po.SymbolBlockYScale, blockRound), ss.Name);
          }
        }
        catch (Exception e) when (e is Autodesk.AutoCAD.Runtime.Exception or InvalidOperationException or ArgumentException) { }
        structureStyles[id] = v;
        return v;
      }
      var names = PipeNetworkCommands.ListPipeNetworkNames(civilDoc, transaction).Where(n => networks.Any(p => PipeNetworkCommands.NetworkNameMatch(p, n))).ToList();
      foreach (var nn in names)
      {
        var net = PipeNetworkCommands.FindPipeNetworkByName(civilDoc, transaction, nn, OpenMode.ForRead);
        foreach (ObjectId pid in net.GetPipeIds())
          if (transaction.GetObject(pid, OpenMode.ForRead) is Pipe p && !hidden.Contains(p.LayerId))
          {
            var a = (p.StartPoint.X, p.StartPoint.Y); var b = (p.EndPoint.X, p.EndPoint.Y);
            if (Math.Sqrt(Math.Pow(a.Item1 - b.Item1, 2) + Math.Pow(a.Item2 - b.Item2, 2)) > 0.05
                && !(Math.Max(a.Item1, b.Item1) < minX || Math.Min(a.Item1, b.Item1) > maxX || Math.Max(a.Item2, b.Item2) < minY || Math.Min(a.Item2, b.Item2) > maxY))
            {
              var st = PipeStyleOf(p.StyleId);
              pipes.Add(new FlagScene.ScenePipe(p.Name, nn, a, b, Try(() => p.InnerDiameterOrWidth), Try(() => p.OuterDiameterOrWidth), st.In, st.Out, st.Type, st.Units,
                st.Inner, st.Outer, st.Name));
            }
          }
        foreach (ObjectId sid in net.GetStructureIds())
          if (transaction.GetObject(sid, OpenMode.ForRead) is Structure s && !hidden.Contains(s.LayerId)
              && s.Location.X >= minX && s.Location.X <= maxX && s.Location.Y >= minY && s.Location.Y <= maxY)
          {
            var family = s.PartFamilyName ?? "";
            double r;
            try { r = Math.Max(s.InnerDiameterOrWidth / 2, 0.1); } catch (Exception) { r = 0.2; }
            string? shape = null;
            try { shape = s.BoundingShape.ToString(); } catch (Exception) { }
            var (symbol, partStyle) = StructureStyleOf(s.StyleId);
            structures.Add(new FlagScene.SceneStructure(s.Name, nn, family, s.Location.X, s.Location.Y, r, PipeNetworkCommands.InlineFamilies.Contains(family),
              Try(() => s.Rotation), shape, Try(() => s.DiameterOrWidth), Try(() => s.Length), partStyle, symbol));
          }
      }

      // ---- other objects: soft lines, hard objects on the given layers, texts
      var soft = new List<List<(double X, double Y)>>();
      var hard = new List<(List<(double X, double Y)> Pts, double R, bool Closed, string What)>();
      var counts = new Dictionary<string, int>(counts0)
      {
        ["networks"] = names.Count, ["pipes"] = pipes.Count, ["structures"] = structures.Count(s => !s.Inline), ["inlineParts"] = structures.Count(s => s.Inline),
      };
      bool HardLayer(string layer) => hardLayers.Any(s => layer.Contains(s, StringComparison.OrdinalIgnoreCase));
      var step = Math.Max(0.25 * h, 0.05);
      List<(double X, double Y)> Sample(Curve c, Matrix3d xf)
      {
        var list = new List<(double X, double Y)>();
        void Add(Point3d q) { var t = q.TransformBy(xf); list.Add((t.X, t.Y)); }
        if (c is Polyline pl)
        {
          var n = pl.Closed ? pl.NumberOfVertices : pl.NumberOfVertices - 1;
          if (pl.NumberOfVertices > 0) Add(pl.GetPoint3dAt(0));
          for (var i = 0; i < n; i++)
          {
            if (Math.Abs(pl.GetBulgeAt(i)) > 1e-9)
            {
              var seg = pl.GetArcSegmentAt(i);
              var k = Math.Clamp((int)Math.Ceiling(seg.Radius * Math.Abs(seg.EndAngle - seg.StartAngle) / step), 2, 200);
              for (var m = 1; m < k; m++) Add(pl.GetPointAtParameter(i + (double)m / k));
            }
            Add(pl.GetPoint3dAt((i + 1) % pl.NumberOfVertices));
          }
        }
        else if (c is Line ln) { Add(ln.StartPoint); Add(ln.EndPoint); }
        else if (c is Polyline2d or Polyline3d) { for (var t = c.StartParam; t <= c.EndParam + 1e-9; t += 1) Add(c.GetPointAtParameter(Math.Min(t, c.EndParam))); }
        else
        {
          var length = c.GetDistanceAtParameter(c.EndParam) - c.GetDistanceAtParameter(c.StartParam);
          var k = Math.Clamp((int)Math.Ceiling(length / step), 8, 2000);
          for (var m = 0; m <= k; m++) Add(c.GetPointAtDist(length * m / k));
        }
        return list;
      }
      List<(double X, double Y)> Box(Extents3d e) => new() { (e.MinPoint.X, e.MinPoint.Y), (e.MaxPoint.X, e.MinPoint.Y), (e.MaxPoint.X, e.MaxPoint.Y), (e.MinPoint.X, e.MaxPoint.Y) };
      var textR = (ob["textClearance"]?.GetValue<double>() ?? 0.1) * (ob["textClearance"] == null ? h : 1);
      var clr = (ob["clearance"]?.GetValue<double>() ?? 0.15) * (ob["clearance"] == null ? h : 1);
      void Collect(BlockTableRecord space, Matrix3d xf, int depth, string source)
      {
        foreach (ObjectId oid in space)
        {
          if (transaction.GetObject(oid, OpenMode.ForRead) is not AcEntity e || e is Viewport) continue;
          if (depth == 0 && oldHandles.Contains(e.Handle.ToString())) continue;
          if (hidden.Contains(e.LayerId)) continue;
          if (e is Pipe or Structure) continue;   // networks are read above
          Extents3d ext;
          try { ext = e.GeometricExtents; if (depth > 0) ext.TransformBy(xf); } catch (Exception) { continue; }
          if (!Near(ext)) continue;
          var isHard = HardLayer(e.Layer);
          try
          {
            switch (e)
            {
              case BlockReference br:
              {
                var btr = (BlockTableRecord)transaction.GetObject(br.BlockTableRecord, OpenMode.ForRead);
                if (btr.IsFromExternalReference)
                {
                  if (includeXrefs && depth < 4 && btr.IsResolved) Collect(btr, xf * br.BlockTransform, depth + 1, "xref:" + btr.Name);
                  continue;
                }
                if (isHard) { hard.Add((Box(ext), clr, true, "block")); counts["hardBlocks"] = counts.GetValueOrDefault("hardBlocks") + 1; }
                break;
              }
              case MText mt when texts || isHard:
              {
                var pts = mt.GetBoundingPoints();
                var list = new List<(double X, double Y)>();
                foreach (Point3d q in pts) { var t = q.TransformBy(xf); list.Add((t.X, t.Y)); }
                // GetBoundingPoints: top left, top right, bottom left, bottom right
                if (list.Count == 4) list = new() { list[2], list[3], list[1], list[0] };
                hard.Add((list, textR, true, "mtext"));
                counts["texts"] = counts.GetValueOrDefault("texts") + 1;
                break;
              }
              case DBText when texts || isHard:
                hard.Add((Box(ext), textR, true, "text"));
                counts["texts"] = counts.GetValueOrDefault("texts") + 1;
                break;
              case MLeader ml when texts || isHard:
              {
                // C262: a framed multileader's frame lies the landing gap outside its text, and its leader runs to the
                // last vertex and along the landing (before: the text's box alone, and the arrow to the text point)
                var grow = textR + (ml.EnableFrameText ? Math.Max(0, ml.LandingGap) : 0);
                if (ml.ContentType == ContentType.MTextContent)
                  using (var mt = ml.MText)
                  {
                    try
                    {
                      var bp = mt.GetBoundingPoints();
                      var list = new List<(double X, double Y)>();
                      foreach (Point3d q in bp) { var t = q.TransformBy(xf); list.Add((t.X, t.Y)); }
                      if (list.Count == 4) hard.Add((new() { list[2], list[3], list[1], list[0] }, grow, true, "mleader"));
                    }
                    catch (Exception) { hard.Add((Box(ext), textR, true, "mleader")); }
                  }
                foreach (var line in LeaderLines(ml, xf)) hard.Add((line, textR, false, "leader"));
                counts["texts"] = counts.GetValueOrDefault("texts") + 1;
                break;
              }
              case Circle c when isHard:
              {
                var q = c.Center.TransformBy(xf);
                hard.Add((new() { (q.X, q.Y) }, c.Radius + clr, false, "circle"));
                counts["hardObjects"] = counts.GetValueOrDefault("hardObjects") + 1;
                break;
              }
              case DBPoint p when isHard:
              {
                var q = p.Position.TransformBy(xf);
                hard.Add((new() { (q.X, q.Y) }, clr, false, "point"));
                counts["hardObjects"] = counts.GetValueOrDefault("hardObjects") + 1;
                break;
              }
              case Curve c when (isHard && c is Line or Polyline or Polyline2d or Polyline3d or Arc or Spline or Ellipse) || (softLines && c is Line or Polyline or Polyline2d or Polyline3d or Arc):
              {
                var pts = Sample(c, xf);
                if (pts.Count < 2) break;
                if (isHard) { hard.Add((pts, clr, false, "line")); counts["hardObjects"] = counts.GetValueOrDefault("hardObjects") + 1; }
                else { soft.Add(pts); counts["softLines"] = counts.GetValueOrDefault("softLines") + 1; }
                break;
              }
            }
          }
          catch (Autodesk.AutoCAD.Runtime.Exception ex) { if (notes.Count < 20) notes.Add($"{source} {e.Handle}: {ex.Message}"); }
        }
      }
      Collect((BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead), Matrix3d.Identity, 0, "model");

      // ---- C265: what lies on the sheet itself over the plan viewport (north arrow, legend, notes, another viewport)
      // hides the plan as a text in the model does: hard, as its box taken to the model. Before, only model space was
      // read, and a flag could land on the north arrow (on a test sheet a flag lay 0.4 mm into it).
      if (paperObjects && viewport != null && !sheetId.IsNull)
      {
        var mc = ViewportCommands.ModelCenter(viewport);
        double tw = -viewport.TwistAngle, cs = Math.Cos(tw), sn = Math.Sin(tw), k = viewport.CustomScale;
        double cx = viewport.CenterPoint.X, cy = viewport.CenterPoint.Y, hw = viewport.Width / 2, hv = viewport.Height / 2;
        (double X, double Y) OnModel(double px, double py)
        {
          double dx = (px - cx) / k, dy = (py - cy) / k;
          return (mc.X + dx * cs - dy * sn, mc.Y + dx * sn + dy * cs);
        }
        var paperR = (ob["paperClearance"]?.GetValue<double>() ?? 0.4) * (ob["paperClearance"] == null ? h : 1);
        foreach (ObjectId oid in (BlockTableRecord)transaction.GetObject(sheetId, OpenMode.ForRead))
        {
          if (oid == paperVpId || oid == viewport.ObjectId) continue;
          if (transaction.GetObject(oid, OpenMode.ForRead) is not AcEntity e || hiddenOnSheet.Contains(e.LayerId)) continue;
          if (e is not (BlockReference or DBText or MText or MLeader or Viewport or Hatch or Solid or Wipeout or RasterImage)) continue;
          Extents3d ext;
          try { ext = e.GeometricExtents; } catch (Exception) { continue; }
          double x0 = Math.Max(ext.MinPoint.X, cx - hw), x1 = Math.Min(ext.MaxPoint.X, cx + hw), y0 = Math.Max(ext.MinPoint.Y, cy - hv), y1 = Math.Min(ext.MaxPoint.Y, cy + hv);
          if (x1 <= x0 || y1 <= y0) continue;   // not over the viewport
          // the sheet's frame, a title block around the view or a mask under it covers the view without hiding it
          if ((x1 - x0) * (y1 - y0) > 0.25 * viewport.Width * viewport.Height) { counts["paperObjectsSkipped"] = counts.GetValueOrDefault("paperObjectsSkipped") + 1; continue; }
          hard.Add((new() { OnModel(x0, y0), OnModel(x1, y0), OnModel(x1, y1), OnModel(x0, y1) }, paperR, true, "paper:" + e.GetType().Name + ":" + e.Layer));
          counts["paperObjects"] = counts.GetValueOrDefault("paperObjects") + 1;
        }
      }
      return new Scene(area, rotation, scale, usedVp, old, soft, pipes, structures, hard, counts, notes, sizes, gapPerH, doglegPerH, styleName, leftAttach, rightAttach);
    });

    var hModel = hGiven ?? hMm!.Value * scene.Scale!.Value / 1000.0;
    var margin = PluginRuntime.GetOptionalDouble(parameters, "margin") ?? 1.0 * hModel;
    var inset = PluginRuntime.GetOptionalDouble(parameters, "inset") ?? 0.0;

    // ---- place. C265: the scene as plain data and the run in FlagRun (FlagPlacementRun.cs), so that the same run can be
    // replayed outside Civil 3D on the scene written to sceneFile (tools/flagplacement_replay)
    var byId = scene.Old.GroupBy(o => o.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    var fs = new FlagScene
    {
      Layout = layoutName, IdPrefix = idPrefix, Rotation = scene.Rotation, Area = scene.Area, Scale = scene.Scale, H = hModel, Margin = margin, Inset = inset,
      GapPerH = scene.GapPerH, DoglegPerH = scene.DoglegPerH, Style = scene.Style, LeftAttach = scene.LeftAttach, RightAttach = scene.RightAttach,
      Pipes = scene.Pipes, Structures = scene.Structures, Soft = scene.Soft,
      Hard = scene.Hard.Select(x => new FlagScene.SceneHard(x.Pts, x.R, x.Closed, x.What)).ToList(), Sizes = scene.Sizes,
    };
    foreach (var key in FlagRun.ClearKeys)
      if (ob[key] is JsonNode n) fs.Clear[key] = Num(n, "obstacles." + key);
    foreach (var kv in search)
    {
      if (!FlagRun.SearchDefaults.ContainsKey(kv.Key))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"search.{kv.Key} is not known (known: {string.Join(", ", FlagRun.SearchDefaults.Keys)}). Nothing was changed.");
      fs.Search[kv.Key] = kv.Value is JsonValue bv && bv.TryGetValue<bool>(out var flag) ? (flag ? 1 : 0) : Num(kv.Value, "search." + kv.Key);
    }
    foreach (var it in items) fs.Items.Add(new FlagScene.SceneItem(it.Id, it.X, it.Y, it.Text, it.Extra, it.Directions, it.Fixed, it.CrossPipes, it.Weight));
    // hand-moved flags stay where the user put them and the others keep clear of them
    foreach (var it in items)
      if (byId.TryGetValue(it.Id, out var o) && o.Manual)
      {
        var a = o.Arrows.Count > 0 ? o.Arrows[0] : (it.X, it.Y);
        // C262: the text it shows after this run, on the side it has in the drawing, with its leaders as drawn
        var shown = manualText == "update" ? it.Text : o.Contents ?? it.Text;
        fs.Manuals.Add(new FlagScene.SceneManual(it.Id, a.Item1, a.Item2, o.TextX, o.TextY, shown, o.Attach, o.Leaders));
      }
    string? sceneWritten = null;
    if (!string.IsNullOrEmpty(sceneFile))
    {
      // C267: through FileBoundary (export roots, local disk, atomic) like every other file the plugin writes
      sceneWritten = FileBoundary.WriteAllTextAtomic(sceneFile, fs.ToJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
        new System.Text.UTF8Encoding(false), true, ".json");
    }
    var run = FlagRun.Run(fs);
    var placer = run.Placer;
    var landingMeasured = run.LandingMeasured;
    var result = run.Flags.ToDictionary(f => f.Id, StringComparer.Ordinal);
    static double[][] Rounded(FlagPlacer.Pt[] pts) => pts.Select(q => new[] { Math.Round(q.X, 4), Math.Round(q.Y, 4) }).ToArray();

    var manualOut = new List<Dictionary<string, object?>>();
    foreach (var it in items)
      if (byId.TryGetValue(it.Id, out var o) && o.Manual && result.TryGetValue(it.Id, out var m))
        manualOut.Add(new Dictionary<string, object?>
        {
          ["id"] = it.Id, ["handle"] = o.Handle, ["text"] = new[] { Math.Round(o.TextX, 3), Math.Round(o.TextY, 3) }, ["reason"] = o.Reason,
          ["textDiffers"] = !string.Equals(o.Contents, AsContents(it.Text), StringComparison.Ordinal),
          ["attach"] = m.Attach, ["box"] = Rounded(m.Box), ["leader"] = Rounded(m.Leader), ["measured"] = m.Measured,
        });

    var placed = new List<Dictionary<string, object?>>();
    var noFree = new List<string>();
    var outside = new List<string>();
    var drawItems = new JsonArray();
    JsonObject Item(FlagItem it, double ax, double ay, double tx, double ty, string text, List<(double X, double Y)> extra, JsonObject? data)
    {
      var o = new JsonObject
      {
        ["id"] = it.Id, ["type"] = "mleader", ["x"] = ax, ["y"] = ay, ["textX"] = tx, ["textY"] = ty, ["text"] = text, ["height"] = hModel,
        ["rotation"] = Math.Round(scene.Rotation, 9), ["layer"] = it.Layer ?? defLayer, ["frame"] = frame, ["arrowhead"] = arrowhead,
      };
      if (mask) o["backgroundColor"] = 0;
      if (extra.Count > 0) o["extraPoints"] = new JsonArray(extra.Select(q => (JsonNode?)new JsonObject { ["x"] = q.X, ["y"] = q.Y }).ToArray());
      if (data != null) o["data"] = data;
      return o;
    }
    foreach (var it in items)
    {
      if (byId.TryGetValue(it.Id, out var o) && o.Manual)
      {
        // as written last time (the stored spec), else where it lies now
        var at = o.Data?["at"] as JsonArray;
        double ax, ay, tx, ty;
        if (at is { Count: 4 }) (ax, ay, tx, ty) = (at[0]!.GetValue<double>(), at[1]!.GetValue<double>(), at[2]!.GetValue<double>(), at[3]!.GetValue<double>());
        else
        {
          var a = o.Arrows.Count > 0 ? o.Arrows[0] : (it.X, it.Y);
          (ax, ay, tx, ty) = (Math.Round(a.Item1, 4), Math.Round(a.Item2, 4), Math.Round(o.TextX, 4), Math.Round(o.TextY, 4));
        }
        var text = manualText == "update" ? it.Text : o.Data?["text"]?.GetValue<string>() ?? o.Contents ?? it.Text;
        var extra = o.Data?["at"] is JsonArray ? it.Extra : o.Arrows.Skip(1).ToList();
        drawItems.Add(Item(it, ax, ay, tx, ty, text, extra, new JsonObject { ["manual"] = true, ["at"] = new JsonArray(ax, ay, tx, ty), ["text"] = text }));
        continue;
      }
      var p = result[it.Id];
      if (it.Fixed is { } fx)
      {
        drawItems.Add(Item(it, it.X, it.Y, fx.X, fx.Y, it.Text, it.Extra, null));
        placed.Add(new Dictionary<string, object?>
        {
          ["id"] = it.Id, ["anchor"] = new[] { it.X, it.Y }, ["text"] = new[] { fx.X, fx.Y }, ["fixed"] = true, ["free"] = null,
          ["attach"] = p.Attach, ["box"] = Rounded(p.Box), ["leader"] = Rounded(p.Leader), ["measured"] = p.Measured,
        });
        continue;
      }
      if (p.Kind == "outside") { outside.Add(it.Id); continue; }
      var (txr, tyr) = (Math.Round(p.TextX, 4), Math.Round(p.TextY, 4));
      drawItems.Add(Item(it, it.X, it.Y, txr, tyr, it.Text, it.Extra, null));
      if (!p.Free) noFree.Add(it.Id);
      // C262: box = the frame's corners and leader = arrow, last vertex, landing's end (model), so a script can check
      // the placement against the plot; measured = the text's size was measured (false: estimated)
      var row = new Dictionary<string, object?>
      {
        ["id"] = it.Id, ["anchor"] = new[] { it.X, it.Y }, ["text"] = new[] { txr, tyr }, ["free"] = p.Free, ["score"] = Math.Round(p.Score, 3),
        ["attach"] = p.Attach, ["distance"] = Math.Round(p.Distance, 3), ["angleDeg"] = p.AngleDeg, ["candidates"] = p.Candidates,
        ["box"] = Rounded(p.Box), ["leader"] = Rounded(p.Leader), ["measured"] = p.Measured,
      };
      // C265: the rules a flag without a free position breaks where it was put
      if (p.Breaks is { Count: > 0 }) row["breaks"] = p.Breaks;
      placed.Add(row);
    }

    var warnings = new List<string>(scene.Notes);
    if (run.Notes != null) warnings.AddRange(run.Notes);
    if (!landingMeasured)
      warnings.Add($"multileader style '{scene.Style}' attaches the text as {scene.LeftAttach} / {scene.RightAttach}: the landing's height is known only for AttachmentBottomOfTop and AttachmentBottomOfTopLine and is taken as {placer.LandingDrop.ToString(CultureInfo.InvariantCulture)} text heights below the text's top");
    var replace = eraseStale;
    if (eraseStale && drawItems.Count == 0 && scene.Old.Count > 0)
    {
      replace = false;
      warnings.Add($"no flag was written but {scene.Old.Count} exist under '{idPrefix}': nothing erased (as the Python flag scripts did)");
    }
    var answer = new Dictionary<string, object?>
    {
      ["idPrefix"] = idPrefix, ["dryRun"] = dryRun, ["layout"] = layoutName, ["viewport"] = scene.ViewportHandle,
      ["area"] = scene.Area.Select(q => new[] { Math.Round(q.X, 3), Math.Round(q.Y, 3) }).ToList(), ["twist"] = Math.Round(-scene.Rotation, 6), ["textRotation"] = Math.Round(scene.Rotation, 6),
      ["scale"] = scene.Scale, ["textHeight"] = Math.Round(hModel, 4), ["placed"] = placed, ["manual"] = manualOut, ["noFreeSpot"] = noFree, ["skippedOutside"] = outside,
      ["obstacles"] = scene.Counts, ["warnings"] = warnings,
      ["flagModel"] = new Dictionary<string, object?>
      {
        ["style"] = scene.Style, ["frameGap"] = Math.Round(placer.FrameGap * hModel, 4), ["dogleg"] = Math.Round(placer.Dogleg * hModel, 4),
        ["landingDrop"] = landingMeasured ? "measured" : Math.Round(placer.LandingDrop * hModel, 4), ["attachmentLeft"] = scene.LeftAttach, ["attachmentRight"] = scene.RightAttach,
        ["flagClearance"] = Math.Round(placer.FlagGap * hModel, 4),
        ["leaderClearance"] = Math.Round(placer.LeaderGap * hModel, 4),
      },
      ["counts"] = new Dictionary<string, int> { ["placed"] = placed.Count, ["manual"] = manualOut.Count, ["noFreeSpot"] = noFree.Count, ["skippedOutside"] = outside.Count },
    };
    if (run.Search != null) answer["search"] = run.Search;
    if (sceneWritten != null) answer["sceneFile"] = sceneWritten;
    if (dryRun)
    {
      var stale = scene.Old.Where(o => items.All(i => i.Id != o.Id)).Select(o => o.Id).ToList();
      answer["wouldErase"] = replace ? stale : new List<string>();
      return answer;
    }

    var drawn = await DrawEntitiesCommands.DrawEntitiesAsync(new JsonObject
    {
      ["idPrefix"] = idPrefix, ["items"] = drawItems, ["replace"] = replace, ["keepManual"] = keepManual, ["tolerance"] = tolerance,
    }, cancellationToken) as Dictionary<string, object?>;
    var handles = drawn?.GetValueOrDefault("handles") as Dictionary<string, string> ?? new Dictionary<string, string>();

    // hand-moved flags whose text drawEntities left as it was: the new text in place, geometry untouched
    var textUpdated = new List<string>();
    if (manualText == "update")
    {
      var keptByDraw = (drawn?.GetValueOrDefault("manual") as IEnumerable<string>)?.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>();
      var todo = items.Where(it => keptByDraw.Contains(idPrefix + it.Id) && handles.ContainsKey(idPrefix + it.Id)).ToList();
      if (todo.Count > 0)
        await CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
        {
          foreach (var it in todo)
            if (database.TryGetObjectId(new Handle(Convert.ToInt64(handles[idPrefix + it.Id], 16)), out var oid) && transaction.GetObject(oid, OpenMode.ForWrite) is MLeader ml
                && ml.ContentType == ContentType.MTextContent)
            {
              var mt = ml.MText;
              var want = it.Text.Replace("\r\n", "\\P").Replace("\n", "\\P");
              if (mt == null || mt.Contents == want) { mt?.Dispose(); continue; }
              var loc = ml.TextLocation;
              mt.Contents = want;
              ml.MText = mt;
              ml.TextLocation = loc;
              mt.Dispose();
              textUpdated.Add(it.Id);
            }
          return null;
        });
    }
    if (drawOrderTop && handles.Count > 0)
      try
      {
        await CommandDispatcher.DispatchAsync("setDrawOrder", new JsonObject { ["handles"] = new JsonArray(handles.Values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()), ["position"] = "top" }, cancellationToken);
      }
      catch (JsonRpcDispatchException ex) { warnings.Add("draw order: " + ex.Message); }
    answer["manualTextUpdated"] = textUpdated;
    answer["drawn"] = drawn == null ? null : new Dictionary<string, object?>
    {
      ["counts"] = drawn.GetValueOrDefault("counts"), ["created"] = drawn.GetValueOrDefault("created"), ["updated"] = drawn.GetValueOrDefault("updated"),
      ["unchanged"] = drawn.GetValueOrDefault("unchanged"), ["erased"] = drawn.GetValueOrDefault("erased"), ["manual"] = drawn.GetValueOrDefault("manual"),
      ["erasedManual"] = drawn.GetValueOrDefault("erasedManual"), ["skipped"] = drawn.GetValueOrDefault("skipped"), ["handles"] = handles,
    };
    return answer;
  }
}
