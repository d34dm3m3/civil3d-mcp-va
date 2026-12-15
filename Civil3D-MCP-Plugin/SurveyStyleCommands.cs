using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;

namespace Civil3DMcpPlugin;

/// <summary>
/// C248-C251 (2026-11-25): what the survey code table of the rule profile (bas.inmatning) puts in a drawing besides the
/// points: layers with colour and on/off (S red 1, D green 3, V blue 5, lid and crown off on their own layers,
/// 2026-11-25), the coloured copies of the source point label style with their own text layers (first done by hand,
/// 2026-11-25: "Punkt- Nummer Höjd Kod S" on PUNKT-INM-S-TEXT) and a description key set, so that points the user adds in
/// Civil 3D get the same layer and styles. Shared by importSurveyPoints (C248), ensureSurveyLabelStyles (C251)
/// and syncDescriptionKeys (C249).
/// </summary>
public static partial class SurveyCommands
{
  /// <summary>A layer to create: ACI colour, on, plot and description (null: AutoCAD's default).</summary>
  internal sealed record LayerSpec(short? Color, bool? On, bool? Plot, string? Description)
  {
    public Dictionary<string, object?> Describe() => new() { ["color"] = Color, ["on"] = On ?? true, ["plot"] = Plot ?? true, ["description"] = Description };
  }

  /// <summary>A coloured copy of a point label style: name, the style it is copied from, its label layer.</summary>
  internal sealed record LabelCopy(string Name, string From, string? Layer, string? System);

  /// <summary>layers {name: {color?: 1-255, on?, plot?, description?}}: how new layers are made.</summary>
  internal static Dictionary<string, LayerSpec> ReadLayerSpecs(JsonObject? parameters)
  {
    var specs = new Dictionary<string, LayerSpec>(StringComparer.OrdinalIgnoreCase);
    if (PluginRuntime.GetParameter(parameters, "layers") is not JsonObject o) return specs;
    foreach (var (name, v) in o)
    {
      if (v is not JsonObject s) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"layers.{name} must be {{color?, on?, plot?, description?}}. Nothing was changed.");
      short? color = null;
      if (s["color"] is JsonValue cv)
      {
        if (cv.TryGetValue<int>(out var c) && c is >= 1 and <= 255) color = (short)c;
        else if (cv.TryGetValue<double>(out var d) && d is >= 1 and <= 255 && Math.Abs(d - Math.Round(d)) < 1e-9) color = (short)d;
        else throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"layers.{name}.color must be an ACI number 1-255. Nothing was changed.");
      }
      specs[name.Trim()] = new LayerSpec(color, s["on"]?.GetValue<bool>(), s["plot"]?.GetValue<bool>(), s["description"]?.GetValue<string>());
    }
    return specs;
  }

  /// <summary>labelStyleCopies [{name, from, layer?, system?}].</summary>
  internal static List<LabelCopy> ReadLabelStyleCopies(JsonObject? parameters)
  {
    var list = new List<LabelCopy>();
    if (PluginRuntime.GetParameter(parameters, "labelStyleCopies") is not JsonArray a) return list;
    foreach (var n in a)
    {
      if (n is not JsonObject o || o["name"]?.GetValue<string>() is not string name || string.IsNullOrWhiteSpace(name) || o["from"]?.GetValue<string>() is not string from || string.IsNullOrWhiteSpace(from))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "labelStyleCopies lists {name, from, layer?} (from: the point label style to copy). Nothing was changed.");
      list.Add(new LabelCopy(name.Trim(), from.Trim(), o["layer"]?.GetValue<string>()?.Trim(), o["system"]?.GetValue<string>()));
    }
    return list;
  }

  /// <summary>The layer, created from its spec when missing (added before the properties are set: the description
  /// lives with the database). Existing layers are not changed.</summary>
  internal static ObjectId GetOrCreateLayer(Database database, Transaction transaction, string name, IReadOnlyDictionary<string, LayerSpec> specs, List<Dictionary<string, object?>> created)
  {
    var table = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
    if (table.Has(name)) return table[name];
    try { SymbolUtilityServices.ValidateSymbolName(name, false); }
    catch (Autodesk.AutoCAD.Runtime.Exception) { throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{name}' is not a valid layer name. Nothing was changed."); }
    table.UpgradeOpen();
    var record = new LayerTableRecord { Name = name };
    var id = table.Add(record);
    transaction.AddNewlyCreatedDBObject(record, true);
    specs.TryGetValue(name, out var spec);
    if (spec?.Color is short c) record.Color = Color.FromColorIndex(ColorMethod.ByAci, c);
    if (spec?.Plot == false) record.IsPlottable = false;
    if (spec?.On == false) record.IsOff = true;
    if (!string.IsNullOrWhiteSpace(spec?.Description)) record.Description = spec!.Description;
    created.Add(new Dictionary<string, object?> { ["name"] = name, ["action"] = "created", ["color"] = spec?.Color, ["on"] = spec?.On ?? true, ["plot"] = spec?.Plot ?? true, ["description"] = spec?.Description });
    return id;
  }

  private static Color? TextColor(Autodesk.AutoCAD.DatabaseServices.DBObject component) => component switch
  {
    LabelStyleTextComponent t => t.Text.Color.Value,
    LabelStyleReferenceTextComponent r => r.Text.Color.Value,
    LabelStyleTextForEachComponent f => f.Text.Color.Value,
    _ => null,
  };

  private static void SetTextColor(Autodesk.AutoCAD.DatabaseServices.DBObject component, Color color)
  {
    switch (component)
    {
      case LabelStyleTextComponent t: t.Text.Color.Value = color; break;
      case LabelStyleReferenceTextComponent r: r.Text.Color.Value = color; break;
      case LabelStyleTextForEachComponent f: f.Text.Color.Value = color; break;
    }
  }

  /// <summary>
  /// C248/C251: the coloured copies of point label styles: a missing copy is made from its source (CopyAsSibling) and
  /// gets the label layer (created from its spec when missing); text components with a fixed colour get ByLayer
  /// (componentColor "ByLayer"), so the text takes the layer's colour. An existing copy is changed only with
  /// updateExisting (otherwise its differences are reported, action "differs").
  /// </summary>
  internal static List<Dictionary<string, object?>> EnsureLabelStyleCopies(CivilDocument civilDoc, Database database, Transaction transaction,
    IReadOnlyList<LabelCopy> copies, IReadOnlyDictionary<string, LayerSpec> layerSpecs, List<Dictionary<string, object?>> layersCreated,
    bool updateExisting, string componentColor, bool dryRun)
  {
    var report = new List<Dictionary<string, object?>>();
    if (copies.Count == 0) return report;
    var index = StyleIndex(PointLabelStyleIds(civilDoc), transaction);
    var byLayer = Color.FromColorIndex(ColorMethod.ByLayer, 256);
    foreach (var c in copies)
    {
      var changes = new List<string>();
      string action;
      var exists = index.TryGetValue(c.Name, out var id);
      ObjectId sourceId = ObjectId.Null;
      if (!exists && !index.TryGetValue(c.From, out sourceId))
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No point label style '{c.From}' to copy as '{c.Name}'. Point label styles: {string.Join(", ", index.Keys.Take(40))}. Nothing was changed.");
      var mayEdit = !dryRun && (!exists || updateExisting);
      if (!exists && !dryRun)
      {
        var source = (LabelStyle)transaction.GetObject(sourceId, OpenMode.ForWrite);
        try { id = source.CopyAsSibling(c.Name); }
        catch (ArgumentException ex) { throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Civil 3D refused the label style name '{c.Name}': {ex.Message} Nothing was changed."); }
        index[c.Name] = id;
      }
      action = exists ? "unchanged" : dryRun ? "wouldCreate" : "created";
      var inspectId = !id.IsNull ? id : sourceId;
      var style = (LabelStyle)transaction.GetObject(inspectId, mayEdit ? OpenMode.ForWrite : OpenMode.ForRead);
      if (c.Layer != null)
      {
        var current = style.Properties.Label.Layer.Value;
        if (!string.Equals(current, c.Layer, StringComparison.OrdinalIgnoreCase))
        {
          changes.Add($"Label.Layer {current} -> {c.Layer}");
          if (mayEdit)
          {
            GetOrCreateLayer(database, transaction, c.Layer, layerSpecs, layersCreated);
            style.Properties.Label.Layer.Value = c.Layer;
          }
        }
        else if (mayEdit) GetOrCreateLayer(database, transaction, c.Layer, layerSpecs, layersCreated);
      }
      if (string.Equals(componentColor, "ByLayer", StringComparison.OrdinalIgnoreCase))
        foreach (var part in LabelStyleTextCommands.TextParts(style, transaction))
        {
          var comp = transaction.GetObject(part.Id, OpenMode.ForRead);
          if (TextColor(comp) is not Color col || col.IsByLayer || col.IsByBlock) continue;
          changes.Add($"{part.Name} colour {LabelStylePropertyCommands.ColorText(col)} -> ByLayer");
          if (mayEdit)
          {
            comp.UpgradeOpen();
            SetTextColor(comp, byLayer);
          }
        }
      if (exists && changes.Count > 0) action = !updateExisting ? "differs" : dryRun ? "wouldUpdate" : "updated";
      report.Add(new Dictionary<string, object?> { ["name"] = c.Name, ["from"] = c.From, ["system"] = c.System, ["layer"] = c.Layer, ["action"] = action, ["changes"] = changes });
    }
    return report;
  }

  /// <summary>C251: ensureSurveyLabelStyles {profile: true | labelStyleCopies [{name, from, layer?}], layers?,
  /// updateExisting=true, componentColor=ByLayer|keep, dryRun?}: the coloured copies of the point label style made or
  /// brought in line (label layer, text colour ByLayer) and their text layers created with the table's colour.</summary>
  public static Task<object?> EnsureSurveyLabelStylesAsync(JsonObject? parameters)
  {
    var copies = ReadLabelStyleCopies(parameters);
    var specs = ReadLayerSpecs(parameters);
    var updateExisting = PluginRuntime.GetOptionalBool(parameters, "updateExisting") ?? true;
    var componentColor = PluginRuntime.GetOptionalString(parameters, "componentColor") ?? "ByLayer";
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    if (componentColor is not ("ByLayer" or "keep")) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "componentColor must be ByLayer or keep. Nothing was changed.");
    if (copies.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give labelStyleCopies [{name, from, layer}] or profile: true (the code table's coloured copies). Nothing was changed.");
    var exec = dryRun ? (Func<Func<Document, CivilDocument, Database, Transaction, object?>, Task<object?>>)CivilExecution.ReadAsync<object?> : CivilExecution.WriteAsync<object?>;
    return exec((doc, civilDoc, database, transaction) =>
    {
      var layersCreated = new List<Dictionary<string, object?>>();
      var report = EnsureLabelStyleCopies(civilDoc, database, transaction, copies, specs, layersCreated, updateExisting, componentColor, dryRun);
      if (dryRun)
      {
        var table = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        layersCreated.AddRange(copies.Select(c => c.Layer).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Where(l => !table.Has(l))
          .Select(l => new Dictionary<string, object?> { ["name"] = l, ["action"] = "wouldCreate", ["spec"] = specs.TryGetValue(l, out var s) ? s.Describe() : null }));
      }
      return new Dictionary<string, object?>
      {
        ["dryRun"] = dryRun, ["updateExisting"] = updateExisting, ["componentColor"] = componentColor,
        ["styles"] = report, ["layers"] = layersCreated,
        ["created"] = report.Count(r => (string?)r["action"] == "created"), ["updated"] = report.Count(r => (string?)r["action"] == "updated"),
      };
    });
  }

  // ------------------------------------------------------------------ C249 description keys

  private sealed record WantedKey(string Code, string? Layer, string? PointStyle, string? LabelStyle, string Format, string? Source);

  /// <summary>
  /// C249: syncDescriptionKeys {profile: true (keys from the code table) | keys [{code, layer?, pointStyle?, labelStyle?,
  /// format? ("$*")}], name? ("Survey points"), caseMode? (anycase: [sS][nN][bB]*, variants: snb*, SNB*, Snb*),
  /// layers?, labelStyleCopies?, searchOrder? (first|keep), prune? (false), dryRun?}. The key set is made when missing;
  /// a key whose code exists is updated in place; keys of the set that the list lacks are kept (and listed) unless
  /// prune. Styles must exist or be among the label style copies (made here when missing). Civil 3D applies the keys
  /// to points created with description keys on (Civil's own point commands; createCogoPoints and importSurveyPoints
  /// with useDescriptionKeys) and on ApplyDescriptionKeys (setCogoPoints applyDescriptionKeys); it matches the first
  /// word of the raw description only (live 2026-11-25).
  /// </summary>
  public static Task<object?> SyncDescriptionKeysAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetOptionalString(parameters, "name")?.Trim() is { Length: > 0 } n ? n : "Survey points";
    var searchOrder = PluginRuntime.GetOptionalString(parameters, "searchOrder") ?? "first";
    var prune = PluginRuntime.GetOptionalBool(parameters, "prune") ?? false;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    var caseMode = PluginRuntime.GetOptionalString(parameters, "caseMode");
    if (searchOrder is not ("first" or "keep")) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "searchOrder must be first or keep. Nothing was changed.");
    var copies = ReadLabelStyleCopies(parameters);
    var specs = ReadLayerSpecs(parameters);
    var wanted = new List<WantedKey>();
    if (PluginRuntime.GetParameter(parameters, "keys") is JsonArray keys)
      foreach (var k in keys)
      {
        if (k is not JsonObject o || o["code"]?.GetValue<string>() is not string code || string.IsNullOrWhiteSpace(code))
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "keys lists {code, layer?, pointStyle?, labelStyle?, format?}. Nothing was changed.");
        wanted.Add(new WantedKey(code.Trim(), o["layer"]?.GetValue<string>(), o["pointStyle"]?.GetValue<string>(), o["labelStyle"]?.GetValue<string>(), o["format"]?.GetValue<string>() ?? "$*", o["source"]?.GetValue<string>()));
      }
    if (wanted.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give keys [{code, layer, pointStyle, labelStyle}] or profile: true (the code table's keys). Nothing was changed.");
    var dup = wanted.GroupBy(k => k.Code, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
    if (dup.Count > 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"keys gives the code {string.Join(", ", dup)} twice. Nothing was changed.");

    var exec = dryRun ? (Func<Func<Document, CivilDocument, Database, Transaction, object?>, Task<object?>>)CivilExecution.ReadAsync<object?> : CivilExecution.WriteAsync<object?>;
    return exec((doc, civilDoc, database, transaction) =>
    {
      var layersCreated = new List<Dictionary<string, object?>>();
      var pointStyles = StyleIndex(civilDoc.Styles.PointStyles.Cast<ObjectId>(), transaction);
      var labelStyles = StyleIndex(PointLabelStyleIds(civilDoc), transaction);
      var planned = copies.Where(c => !labelStyles.ContainsKey(c.Name)).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
      var missing = wanted.SelectMany(k => new[] { ("pointStyle", k.PointStyle, pointStyles.ContainsKey(k.PointStyle ?? "")), ("labelStyle", k.LabelStyle, labelStyles.ContainsKey(k.LabelStyle ?? "") || planned.Contains(k.LabelStyle ?? "")) })
        .Where(x => x.Item2 != null && !x.Item3).Select(x => $"{x.Item1} '{x.Item2}'").Distinct().ToList();
      if (missing.Count > 0)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No {string.Join(", ", missing)} in the drawing. Point styles: {string.Join(", ", pointStyles.Keys.Take(30))}; point label styles: {string.Join(", ", labelStyles.Keys.Take(30))}. Nothing was changed.");

      var copyReport = EnsureLabelStyleCopies(civilDoc, database, transaction, copies, specs, layersCreated, updateExisting: false, componentColor: "ByLayer", dryRun: dryRun);
      if (!dryRun)
        foreach (ObjectId sid in PointLabelStyleIds(civilDoc))
          if (transaction.GetObject(sid, OpenMode.ForRead) is StyleBase s && !labelStyles.ContainsKey(s.Name)) labelStyles[s.Name] = sid;
      var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
      var layerIds = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
      foreach (var l in wanted.Select(k => k.Layer).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
      {
        if (layerTable.Has(l)) layerIds[l] = layerTable[l];
        else if (dryRun) layersCreated.Add(new Dictionary<string, object?> { ["name"] = l, ["action"] = "wouldCreate", ["spec"] = specs.TryGetValue(l, out var sp) ? sp.Describe() : null });
        else layerIds[l] = GetOrCreateLayer(database, transaction, l, specs, layersCreated);
      }

      var sets = PointDescriptionKeySetCollection.GetPointDescriptionKeySets(database);
      ObjectId setId = ObjectId.Null;
      var setNames = new List<string>();
      foreach (ObjectId sid in sets)
      {
        var s = (PointDescriptionKeySet)transaction.GetObject(sid, OpenMode.ForRead);
        setNames.Add(s.Name);
        if (setId.IsNull && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) setId = sid;
      }
      var setAction = !setId.IsNull ? "existing" : dryRun ? "wouldCreate" : "created";
      if (setId.IsNull && !dryRun) setId = sets.Add(name);
      var set = setId.IsNull ? null : (PointDescriptionKeySet)transaction.GetObject(setId, dryRun ? OpenMode.ForRead : OpenMode.ForWrite);

      var have = new Dictionary<string, ObjectId>(StringComparer.Ordinal);
      if (set != null)
        foreach (ObjectId kid in set.GetPointDescriptionKeyIds())
          if (transaction.GetObject(kid, OpenMode.ForRead) is PointDescriptionKey pk) have[pk.Code] = kid;
      string? StyleName(ObjectId id) => id.IsNull ? null : (transaction.GetObject(id, OpenMode.ForRead) as StyleBase)?.Name;
      string? LayerName(ObjectId id) => id.IsNull ? null : (transaction.GetObject(id, OpenMode.ForRead) as LayerTableRecord)?.Name;
      int created = 0, updated = 0, unchanged = 0;
      var details = new List<Dictionary<string, object?>>();
      foreach (var w in wanted)
      {
        var isNew = !have.TryGetValue(w.Code, out var kid);
        var diffs = new List<string>();
        PointDescriptionKey? key = null;
        if (!isNew)
        {
          key = (PointDescriptionKey)transaction.GetObject(kid, OpenMode.ForRead);
          if (w.Layer != null && (!key.ApplyLayerId || !string.Equals(LayerName(key.LayerId), w.Layer, StringComparison.OrdinalIgnoreCase))) diffs.Add($"layer {(key.ApplyLayerId ? LayerName(key.LayerId) : "(off)")} -> {w.Layer}");
          if (w.PointStyle != null && (!key.ApplyStyleId || !string.Equals(StyleName(key.StyleId), w.PointStyle, StringComparison.OrdinalIgnoreCase))) diffs.Add($"pointStyle {(key.ApplyStyleId ? StyleName(key.StyleId) : "(off)")} -> {w.PointStyle}");
          if (w.LabelStyle != null && (!key.ApplyLabelStyleId || !string.Equals(StyleName(key.LabelStyleId), w.LabelStyle, StringComparison.OrdinalIgnoreCase))) diffs.Add($"labelStyle {(key.ApplyLabelStyleId ? StyleName(key.LabelStyleId) : "(off)")} -> {w.LabelStyle}");
          if (!string.Equals(key.Format, w.Format, StringComparison.Ordinal)) diffs.Add($"format {key.Format} -> {w.Format}");
        }
        if (isNew) created++; else if (diffs.Count > 0) updated++; else unchanged++;
        details.Add(new Dictionary<string, object?> { ["code"] = w.Code, ["source"] = w.Source, ["action"] = isNew ? (dryRun ? "wouldCreate" : "created") : diffs.Count > 0 ? (dryRun ? "wouldUpdate" : "updated") : "unchanged", ["changes"] = diffs.Count > 0 ? diffs : null, ["layer"] = w.Layer, ["pointStyle"] = w.PointStyle, ["labelStyle"] = w.LabelStyle });
        if (dryRun || (!isNew && diffs.Count == 0)) continue;
        if (isNew) kid = set!.Add(w.Code);
        key = (PointDescriptionKey)transaction.GetObject(kid, OpenMode.ForWrite);
        if (w.Layer != null) { key.LayerId = layerIds[w.Layer]; key.ApplyLayerId = true; }
        if (w.PointStyle != null) { key.StyleId = pointStyles[w.PointStyle]; key.ApplyStyleId = true; }
        if (w.LabelStyle != null) { key.LabelStyleId = labelStyles[w.LabelStyle]; key.ApplyLabelStyleId = true; }
        key.Format = w.Format;
      }
      var extra = have.Keys.Where(c => !wanted.Any(w => w.Code == c)).OrderBy(c => c, StringComparer.Ordinal).ToList();
      if (prune && !dryRun)
        foreach (var c in extra) set!.Remove(have[c]);

      // search order: the set first, so its keys win over the template's
      List<string> Order(ObjectIdCollection ids) => ids.Cast<ObjectId>().Select(i => (transaction.GetObject(i, OpenMode.ForRead) as PointDescriptionKeySet)?.Name ?? i.Handle.ToString()).ToList();
      var before = Order(sets.SearchOrder);
      var after = before;
      if (searchOrder == "first" && !setId.IsNull)
      {
        var current = sets.SearchOrder.Cast<ObjectId>().ToList();
        if (current.Count == 0 || current[0] != setId)
        {
          var order = new ObjectIdCollection { setId };
          foreach (var i in current.Where(i => i != setId)) order.Add(i);
          if (!dryRun) sets.SearchOrder = order;
          after = Order(order);
        }
      }
      else if (searchOrder == "first" && dryRun) after = new[] { name }.Concat(before).ToList();

      return new Dictionary<string, object?>
      {
        ["name"] = name, ["action"] = setAction, ["dryRun"] = dryRun, ["caseMode"] = caseMode,
        ["keys"] = wanted.Count, ["created"] = created, ["updated"] = updated, ["unchanged"] = unchanged,
        ["extraKeys"] = extra, ["pruned"] = prune && !dryRun ? extra.Count : 0,
        ["searchOrderBefore"] = before, ["searchOrder"] = after, ["keySets"] = setNames,
        ["details"] = details, ["layersCreated"] = layersCreated, ["labelStyleCopies"] = copyReport,
      };
    });
  }
}
