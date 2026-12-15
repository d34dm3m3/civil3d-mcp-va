using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Civil3DMcpPlugin;

/// <summary>One surveyed point read from a file: its row, the receiver's name (point number as text), coordinates,
/// description and every attribute field as text.</summary>
public sealed record SurveyRecord(int Row, string Name, double X, double Y, double Z, string Description,
  IReadOnlyDictionary<string, string> Fields, string? Problem = null);

/// <summary>What SurveyFileReader read: the format, encoding, coordinate system of the .prj, the fields, which field
/// gave which value (name, x, y, z, description, solution, rms), the records and warnings.</summary>
public sealed class SurveyFile
{
  public string Path { get; init; } = "";
  public string Format { get; init; } = "";
  public int? ShapeType { get; set; }
  public string Encoding { get; set; } = "";
  public string? Separator { get; set; }
  public string? PrjPath { get; set; }
  public string? Wkt { get; set; }
  public string? CoordinateSystem { get; set; }
  public string? VerticalSystem { get; set; }
  /// <summary>C245: where the coordinate system came from: prj, lok (a PXY's SBG .lok beside it), csName (the CSV's
  /// CS name field, filled by the command).</summary>
  public string? CoordinateSystemFrom { get; set; }
  /// <summary>C245: the entry read from a .zip (null for a plain file).</summary>
  public string? Entry { get; set; }
  /// <summary>C245: the date in a PXY header ("XYZ-COORD-FILE ,V1.00,2026-04-24").</summary>
  public string? HeaderDate { get; set; }
  /// <summary>C245: the zip entry's time (the group name's date when the file has none).</summary>
  public DateTime? Modified { get; set; }
  public List<string> Fields { get; } = new();
  public Dictionary<string, string?> Columns { get; } = new(StringComparer.Ordinal);
  public List<SurveyRecord> Records { get; } = new();
  public List<string> Warnings { get; } = new();

  public string? Value(SurveyRecord r, string role) =>
    Columns.TryGetValue(role, out var f) && f != null && r.Fields.TryGetValue(f, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
}

/// <summary>
/// C242 (2026-11-25): reads GNSS survey points without new dependencies. A point shapefile (shape types 1 Point, 11
/// PointZ, 21 PointM) with its .dbf (character, numeric, float, logical and date fields; encoding from the .cpg, else
/// the language driver byte, else UTF-8 when valid, else Windows-1252) and .prj (the coordinate system's name and the
/// vertical system are reported), or a delimited text file (.csv/.txt, comma, semicolon or tab, a header row, or
/// headerless PNEZD/PENZD). Emlid Flow writes both: the shapefile (Name, Desc, Easting, Northing, Elevation, Solution,
/// RMS E, RMS N, Elev RMS, ...) and the CSV (Name, Description, Easting RMS, Solution status, ...). Use case: the RS4
/// survey reached Civil 3D through three project scripts (all on geopandas or pandas). Pure .NET: checked standalone by tools/surveymath_check.
/// </summary>
public static class SurveyFileReader
{
  private static readonly (string Role, string[] Names)[] Aliases =
  {
    ("name", new[] { "Name", "Point", "Punkt", "Nr", "Number", "Point number", "Punktnummer", "PNr", "Id" }),
    ("x", new[] { "Easting", "East", "E", "Öst", "Ost", "X" }),
    ("y", new[] { "Northing", "North", "N", "Nord", "Y" }),
    ("z", new[] { "Elevation", "Elev", "Height", "Höjd", "Hojd", "H", "Z" }),
    ("description", new[] { "Desc", "Description", "Beskrivning", "Kod", "Code" }),
    ("solution", new[] { "Solution", "Solution status", "Status", "Lösning" }),
    ("rmsE", new[] { "RMS E", "Easting RMS" }),
    ("rmsN", new[] { "RMS N", "Northing RMS" }),
    ("rmsZ", new[] { "Elev RMS", "Elevation RMS", "Vertical RMS", "RMS Z", "RMS H" }),
    ("date", new[] { "Avg start", "Averaging start", "Date", "Datum", "Time" }),
    ("device", new[] { "Dev type", "Device type" }),
    ("csName", new[] { "CS name" }),
    // C246 (N1): the quality fields of Emlid Flow's export (one survey had two antenna heights, 4.095 and 5.095, in one file)
    ("antennaHeight", new[] { "Antenna ht", "Antenna height", "Antennhöjd", "Ant ht", "Ant height" }),
    ("tilt", new[] { "Tilt angle", "Tilt", "Lutning" }),
    ("samples", new[] { "Samples", "Epochs" }),
    ("baseline", new[] { "Baseline", "Baslinje" }),
  };

  /// <summary>The roles a file's fields are read for (columns {role: field}).</summary>
  public static IEnumerable<string> Roles => Aliases.Select(a => a.Role);

  /// <summary>Reads a .shp (with .dbf beside it), a .csv/.txt, a GeoPad/SBG .pxy (C245) or a .zip holding one .pxy,
  /// .csv or .txt (entry names it when there are several). descriptionField, when given, must exist; columns maps a role
  /// (name, x, y, z, description, solution, rmsE, rmsN, rmsZ, antennaHeight, tilt, samples, baseline ...) to a field
  /// name; format for text files: auto (header when the first row is not numeric), header, pnezd, penzd, pnez, penz,
  /// xyzd, xyz, nezd or pxy.</summary>
  public static SurveyFile Read(string path, string? descriptionField = null, IReadOnlyDictionary<string, string>? columns = null, string? format = null, string? entry = null)
  {
    var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
    SurveyFile file;
    if (ext == ".shp") file = ReadShapefile(path);
    else if (ext == ".zip") file = ReadZip(path, format, entry);
    else
    {
      var (text, enc) = Decode(File.ReadAllBytes(path));
      if (IsPxy(ext, text, format))
      {
        file = ReadPxy(text, path, enc);
        var dir = System.IO.Path.GetDirectoryName(path) ?? ".";
        var loks = Directory.GetFiles(dir, "*.lok", SearchOption.TopDirectoryOnly);
        if (loks.Length == 1) ApplyLok(file, Decode(File.ReadAllBytes(loks[0])).Text, loks[0]);
        else file.Warnings.Add(loks.Length == 0 ? "No .lok beside the .pxy: the coordinate system is unknown." : $"{loks.Length} .lok files beside the .pxy: the coordinate system was not read.");
      }
      else file = ParseText(text, path, enc, format);
    }
    ResolveColumns(file, descriptionField, columns);
    if (file.Format == "shp") CheckGeometryAgainstFields(file);
    else BuildTextRecords(file);
    return file;
  }

  /// <summary>C245 (N11): point rows given as text (importCogoPoints data): the same parsing as a .csv/.txt file
  /// (separator by the first row, decimal comma when the separator is not a comma, the rest of a row as the
  /// description), format as for Read.</summary>
  public static SurveyFile ReadData(string data, string? format)
  {
    var file = IsPxy("", data, format) ? ReadPxy(data, "(data)", "string") : ParseText(data, "(data)", "string", format);
    ResolveColumns(file, null, null);
    BuildTextRecords(file);
    return file;
  }

  // ------------------------------------------------------------------ zip and PXY (C245)

  private static bool IsPxy(string ext, string text, string? format) =>
    ext == ".pxy" || string.Equals(format, "pxy", StringComparison.OrdinalIgnoreCase) || text.TrimStart().StartsWith("XYZ-COORD-FILE", StringComparison.OrdinalIgnoreCase);

  /// <summary>C245: a .zip read without unpacking (GeoPad's project backup): entry names
  /// the file inside (full name or file name); otherwise the one .pxy, else the one .csv/.txt. A .lok in the zip gives
  /// the coordinate system.</summary>
  private static SurveyFile ReadZip(string zipPath, string? format, string? entry)
  {
    using var zip = ZipFile.OpenRead(zipPath);
    var files = zip.Entries.Where(e => e.Name.Length > 0).ToList();
    ZipArchiveEntry? chosen;
    if (!string.IsNullOrWhiteSpace(entry))
    {
      chosen = files.FirstOrDefault(e => string.Equals(e.FullName, entry, StringComparison.OrdinalIgnoreCase))
        ?? files.FirstOrDefault(e => string.Equals(e.Name, entry, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidDataException($"{zipPath} has no entry '{entry}'. Entries: {string.Join(", ", files.Select(e => e.FullName).Take(40))}.");
    }
    else
    {
      var pxy = files.Where(e => e.Name.EndsWith(".pxy", StringComparison.OrdinalIgnoreCase)).ToList();
      var text = files.Where(e => e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)).ToList();
      var list = pxy.Count > 0 ? pxy : text;
      if (list.Count != 1)
      {
        var shp = files.Any(e => e.Name.EndsWith(".shp", StringComparison.OrdinalIgnoreCase));
        throw new InvalidDataException(list.Count == 0
          ? $"{zipPath} holds no .pxy, .csv or .txt{(shp ? " (a shapefile in a zip is not read: unpack it and give the .shp or its folder)" : "")}. Entries: {string.Join(", ", files.Select(e => e.FullName).Take(40))}."
          : $"{zipPath} holds {list.Count} candidate files ({string.Join(", ", list.Select(e => e.FullName))}); give entry.");
      }
      chosen = list[0];
    }
    var ext = System.IO.Path.GetExtension(chosen.Name).ToLowerInvariant();
    if (ext is not (".pxy" or ".csv" or ".txt"))
      throw new InvalidDataException($"{chosen.FullName} in {zipPath} is not a .pxy, .csv or .txt{(ext == ".shp" ? " (a shapefile in a zip is not read: unpack it)" : "")}.");
    string body, enc;
    using (var s = chosen.Open())
    using (var ms = new MemoryStream())
    {
      s.CopyTo(ms);
      (body, enc) = Decode(ms.ToArray());
    }
    var file = IsPxy(ext, body, format) ? ReadPxy(body, zipPath, enc) : ParseText(body, zipPath, enc, format);
    file.Entry = chosen.FullName;
    file.Modified = chosen.LastWriteTime.DateTime;
    if (file.Format == "pxy")
    {
      var folder = chosen.FullName.Contains('/') ? chosen.FullName[..(chosen.FullName.LastIndexOf('/') + 1)] : "";
      var loks = files.Where(e => e.Name.EndsWith(".lok", StringComparison.OrdinalIgnoreCase)).ToList();
      var near = loks.Where(e => e.FullName.StartsWith(folder, StringComparison.OrdinalIgnoreCase)).ToList();
      var lok = near.Count == 1 ? near[0] : loks.Count == 1 ? loks[0] : null;
      if (lok != null)
      {
        using var ls = lok.Open();
        using var lm = new MemoryStream();
        ls.CopyTo(lm);
        ApplyLok(file, Decode(lm.ToArray()).Text, zipPath + "|" + lok.FullName);
      }
      else file.Warnings.Add(loks.Count == 0 ? "No .lok in the zip: the coordinate system is unknown." : $"{loks.Count} .lok files in the zip: the coordinate system was not read.");
    }
    return file;
  }

  private static readonly Regex PxyRow = new(@"^\s*(\d+)\s+(-?\d+\.\d+)\s+(-?\d+\.\d+)\s+(-?\d+\.\d+)\s*(.*?)\s*,?\s*$");

  /// <summary>C245: a GeoPad/SBG coordinate file ("XYZ-COORD-FILE"): per row the point number, X = northing, Y =
  /// easting, Z and the code and remark up to the closing comma, which become the description with the spaces folded
  /// ("vav        lh" becomes "vav lh"), as the earlier Python PXY reader read it. Numbers start again in every survey
  /// session, so a file may give the same number twice (the command decides what to do).</summary>
  private static SurveyFile ReadPxy(string text, string path, string encName)
  {
    var file = new SurveyFile { Path = path, Format = "pxy", Encoding = encName, Separator = "fixed" };
    file.Fields.AddRange(new[] { "Name", "Northing", "Easting", "Elevation", "Description" });
    var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
    var skipped = 0;
    for (var i = 0; i < lines.Count; i++)
    {
      var line = lines[i];
      if (line.Trim().Trim(',').Trim().Length == 0) continue;
      if (line.TrimStart().StartsWith("XYZ-COORD-FILE", StringComparison.OrdinalIgnoreCase))
      {
        var d = Regex.Match(line, @"\d{4}-\d{2}-\d{2}");
        if (d.Success) file.HeaderDate = d.Value;
        continue;
      }
      var m = PxyRow.Match(line);
      if (!m.Success) { skipped++; continue; }
      var desc = string.Join(" ", m.Groups[5].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
      file.Records.Add(new SurveyRecord(i + 1, "", 0, 0, 0, "", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
      {
        ["Name"] = m.Groups[1].Value, ["Northing"] = m.Groups[2].Value, ["Easting"] = m.Groups[3].Value, ["Elevation"] = m.Groups[4].Value, ["Description"] = desc,
      }));
    }
    if (file.Records.Count == 0) throw new InvalidDataException($"{path} has no PXY point rows (number, X north, Y east, Z, code).");
    if (skipped > 0) file.Warnings.Add($"{skipped} lines are not PXY point rows and were skipped.");
    file.Warnings.Add("PXY: X is the northing and Y the easting (GeoPad); the code and remark make the description.");
    return file;
  }

  /// <summary>C245: the coordinate system of an SBG .lok ("Sweref 99 13 30 / RH2000 (SWEN17)" on its first line that
  /// is not a comment or a number); the vertical system is the part after the slash.</summary>
  private static void ApplyLok(SurveyFile file, string lokText, string lokPath)
  {
    var name = lokText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal) && l.Any(char.IsLetter))
      ?? System.IO.Path.GetFileNameWithoutExtension(lokPath.Split('|').Last());
    var parts = name.Split('/', 2);
    file.CoordinateSystem = parts[0].Trim();
    if (parts.Length > 1) file.VerticalSystem = parts[1].Trim();
    else
    {
      var v = Regex.Match(name, @"RH\s?(2000|70|00)", RegexOptions.IgnoreCase);
      if (v.Success) { file.VerticalSystem = v.Value; file.CoordinateSystem = name[..v.Index].Trim(); }
    }
    file.CoordinateSystemFrom = "lok";
    file.PrjPath = lokPath;
  }

  // ------------------------------------------------------------------ shapefile

  private static SurveyFile ReadShapefile(string shpPath)
  {
    var file = new SurveyFile { Path = shpPath, Format = "shp" };
    var dbfPath = Sibling(shpPath, ".dbf") ?? throw new InvalidDataException($"No .dbf beside {shpPath}: the attributes (description, solution) are in the .dbf.");
    var shp = File.ReadAllBytes(shpPath);
    if (shp.Length < 100 || BigInt(shp, 0) != 9994)
      throw new InvalidDataException($"{shpPath} is not a shapefile (file code is not 9994).");
    var type = BitConverter.ToInt32(shp, 32);
    if (type is not (1 or 11 or 21 or 0))
      throw new InvalidDataException($"{shpPath} has shape type {type}; only point shapefiles (1 Point, 11 PointZ, 21 PointM) are read.");
    file.ShapeType = type;
    var geometry = new List<(double X, double Y, double? Z)?>();
    var at = 100;
    while (at + 12 <= shp.Length)
    {
      var words = BigInt(shp, at + 4);
      var content = at + 8;
      var t = BitConverter.ToInt32(shp, content);
      if (t == 0) geometry.Add(null);
      else if (t is 1 or 21) geometry.Add((BitConverter.ToDouble(shp, content + 4), BitConverter.ToDouble(shp, content + 12), null));
      else if (t == 11) geometry.Add((BitConverter.ToDouble(shp, content + 4), BitConverter.ToDouble(shp, content + 12), BitConverter.ToDouble(shp, content + 20)));
      else throw new InvalidDataException($"Record {geometry.Count + 1} of {shpPath} has shape type {t}, not a point.");
      at = content + words * 2;
    }

    var (fields, rows, deleted, encoding) = ReadDbf(dbfPath, Sibling(shpPath, ".cpg"));
    file.Encoding = encoding;
    file.Fields.AddRange(fields);
    if (rows.Count != geometry.Count)
      file.Warnings.Add($"The .shp has {geometry.Count} records and the .dbf {rows.Count}; the first {Math.Min(rows.Count, geometry.Count)} are read.");
    var prj = Sibling(shpPath, ".prj");
    if (prj != null)
    {
      file.PrjPath = prj;
      file.Wkt = File.ReadAllText(prj).Trim();
      var m = Regex.Match(file.Wkt, @"^\s*(?:PROJCS|GEOGCS|PROJCRS|GEOGCRS|COMPD_CS|COMPOUNDCRS)\[\s*""([^""]+)""");
      file.CoordinateSystem = m.Success ? m.Groups[1].Value : null;
      var v = Regex.Match(file.Wkt, @"(?:VERTCS|VERT_CS|VERTCRS)\[\s*""([^""]+)""");
      file.VerticalSystem = v.Success ? v.Groups[1].Value : null;
      file.CoordinateSystemFrom = "prj";
    }
    else file.Warnings.Add("No .prj beside the shapefile: the coordinate system is unknown.");

    for (var i = 0; i < Math.Min(rows.Count, geometry.Count); i++)
    {
      if (deleted[i]) continue;
      var g = geometry[i];
      file.Records.Add(new SurveyRecord(i + 1, "", g?.X ?? double.NaN, g?.Y ?? double.NaN, g?.Z ?? double.NaN, "", rows[i],
        g == null ? "null geometry" : null));
    }
    return file;
  }

  private static int BigInt(byte[] b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];

  private static string? Sibling(string path, string ext)
  {
    var dir = System.IO.Path.GetDirectoryName(path) ?? ".";
    var stem = System.IO.Path.GetFileNameWithoutExtension(path);
    var exact = System.IO.Path.Combine(dir, stem + ext);
    if (File.Exists(exact)) return exact;
    return Directory.EnumerateFiles(dir, stem + ".*").FirstOrDefault(f => string.Equals(System.IO.Path.GetExtension(f), ext, StringComparison.OrdinalIgnoreCase));
  }

  private static (List<string> Fields, List<Dictionary<string, string>> Rows, List<bool> Deleted, string Encoding) ReadDbf(string dbfPath, string? cpgPath)
  {
    var b = File.ReadAllBytes(dbfPath);
    if (b.Length < 32) throw new InvalidDataException($"{dbfPath} is too short for a dBASE file.");
    var count = BitConverter.ToInt32(b, 4);
    int headerLength = BitConverter.ToUInt16(b, 8), recordLength = BitConverter.ToUInt16(b, 10);
    var ldid = b[29];
    var defs = new List<(string Name, char Type, int Length)>();
    for (var at = 32; at + 32 <= headerLength && b[at] != 0x0D; at += 32)
    {
      var raw = b.AsSpan(at, 11);
      var end = raw.IndexOf((byte)0);
      defs.Add((System.Text.Encoding.ASCII.GetString(end < 0 ? raw : raw[..end]).Trim(), (char)b[at + 11], b[at + 16]));
    }

    Encoding? enc = null;
    string encName;
    if (cpgPath != null)
    {
      var cpg = File.ReadAllText(cpgPath).Trim();
      enc = EncodingFromCpg(cpg);
      encName = enc != null ? $"{enc.WebName} (.cpg {cpg})" : "";
      if (enc == null) encName = $"unknown .cpg '{cpg}'";
    }
    else encName = "";
    if (enc == null)
    {
      var cp = ldid switch { 0x01 => 437, 0x02 => 850, 0x03 => 1252, 0x57 => 1252, 0x58 => 1252, 0x59 => 1252, 0x64 => 852, 0x65 => 865, 0x66 => 865, 0x13 => 932, 0xC8 => 1250, 0xC9 => 1251, 0xCB => 1253, _ => 0 };
      if (cp != 0)
      {
        enc = CodePage(cp);
        encName = $"{enc.WebName} (language driver 0x{ldid:X2})";
      }
      else
      {
        var body = b.AsSpan(Math.Min(headerLength, b.Length), Math.Max(0, Math.Min(b.Length - headerLength, count * recordLength)));
        try { new UTF8Encoding(false, true).GetString(body); enc = new UTF8Encoding(false); encName = "utf-8 (valid, no .cpg)"; }
        catch (DecoderFallbackException) { enc = CodePage(1252); encName = "windows-1252 (not UTF-8, no .cpg)"; }
      }
    }

    var rows = new List<Dictionary<string, string>>();
    var deleted = new List<bool>();
    for (var r = 0; r < count; r++)
    {
      var at = headerLength + r * recordLength;
      if (at + recordLength > b.Length) break;
      deleted.Add(b[at] == (byte)'*');
      var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      var o = at + 1;
      foreach (var (name, type, length) in defs)
      {
        var text = enc.GetString(b, o, length).Trim().TrimEnd('\0');
        o += length;
        row[name] = type switch
        {
          'L' => text is "T" or "t" or "Y" or "y" ? "true" : text is "F" or "f" or "N" or "n" ? "false" : "",
          'D' when text.Length == 8 => $"{text[..4]}-{text[4..6]}-{text[6..]}",
          _ => text,
        };
      }
      rows.Add(row);
    }
    return (defs.Select(d => d.Name).ToList(), rows, deleted, encName);
  }

  private static Encoding CodePage(int cp) => CodePagesEncodingProvider.Instance.GetEncoding(cp) ?? System.Text.Encoding.GetEncoding(cp);

  private static Encoding? EncodingFromCpg(string cpg)
  {
    var c = cpg.ToUpperInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");
    if (c is "UTF8" or "65001") return new UTF8Encoding(false);
    if (c is "ISO88591" or "88591" or "28591" or "LATIN1") return System.Text.Encoding.Latin1;
    var digits = Regex.Match(c, @"(\d{3,5})$");
    if (digits.Success && int.TryParse(digits.Groups[1].Value, out var cp))
    {
      try { return CodePage(cp); } catch (Exception e) when (e is ArgumentException or NotSupportedException) { return null; }
    }
    return null;
  }

  // ------------------------------------------------------------------ delimited text

  /// <summary>Text from bytes: a UTF-8 or UTF-16 byte order mark, else UTF-8 when valid, else Windows-1252 (GeoPad's
  /// PXY files are Windows-1252).</summary>
  private static (string Text, string Encoding) Decode(byte[] bytes)
  {
    if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return (new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3), "utf-8 (BOM)");
    if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return (System.Text.Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), "utf-16le");
    try { return (new UTF8Encoding(false, true).GetString(bytes), "utf-8"); }
    catch (DecoderFallbackException) { return (CodePage(1252).GetString(bytes), "windows-1252"); }
  }

  /// <summary>C245: the column orders of headerless rows; the columns after them are the description.</summary>
  private static readonly Dictionary<string, string[]> HeaderlessOrders = new(StringComparer.OrdinalIgnoreCase)
  {
    ["pnezd"] = new[] { "Name", "Northing", "Easting", "Elevation" }, ["pnez"] = new[] { "Name", "Northing", "Easting", "Elevation" },
    ["penzd"] = new[] { "Name", "Easting", "Northing", "Elevation" }, ["penz"] = new[] { "Name", "Easting", "Northing", "Elevation" },
    ["xyzd"] = new[] { "Easting", "Northing", "Elevation" }, ["xyz"] = new[] { "Easting", "Northing", "Elevation" },
    ["enzd"] = new[] { "Easting", "Northing", "Elevation" }, ["enz"] = new[] { "Easting", "Northing", "Elevation" },
    ["nezd"] = new[] { "Northing", "Easting", "Elevation" }, ["nez"] = new[] { "Northing", "Easting", "Elevation" },
  };

  private static SurveyFile ParseText(string text, string path, string encName, string? format)
  {
    var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
    if (lines.Count == 0) throw new InvalidDataException($"{path} is empty.");
    var first = lines[0];
    var sep = new[] { ';', '\t', ',' }.OrderByDescending(c => CountOutsideQuotes(first, c)).First();
    if (CountOutsideQuotes(first, sep) == 0) sep = ' ';
    var file = new SurveyFile { Path = path, Format = "csv", Encoding = encName, Separator = sep == '\t' ? "tab" : sep == ' ' ? "space" : sep.ToString() };
    var rows = lines.Select(l => SplitRow(l, sep)).ToList();
    var commaDecimal = sep != ',';
    var fmt = (format ?? "auto").ToLowerInvariant();
    var headerless = HeaderlessOrders.ContainsKey(fmt) || (fmt == "auto" && rows[0].Count >= 3 && IsNum(rows[0][1], commaDecimal) && IsNum(rows[0][2], commaDecimal));
    if (headerless)
    {
      if (!HeaderlessOrders.ContainsKey(fmt)) fmt = "pnezd";
      var order = HeaderlessOrders[fmt];
      file.Fields.AddRange(order.Append("Description"));
      file.Warnings.Add($"No header row: read as {fmt.ToUpperInvariant()} ({string.Join(", ", order.Select(o => o == "Name" ? "point" : o.ToLowerInvariant()))}, the rest of the row as the description).");
      // C245 (N11): the description is every column after the coordinates (before, only the fifth: "snb vg pp"
      // separated by spaces kept "snb"); joined with the separator it was split on
      var join = sep == ' ' ? " " : sep.ToString();
      for (var i = 0; i < rows.Count; i++)
      {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var k = 0; k < order.Length; k++) d[order[k]] = k < rows[i].Count ? rows[i][k] : "";
        d["Description"] = string.Join(join, rows[i].Skip(order.Length)).Trim();
        file.Records.Add(new SurveyRecord(i + 1, "", 0, 0, 0, "", d));
      }
    }
    else
    {
      if (fmt is not ("auto" or "header")) throw new ArgumentException($"format '{format}' is not auto, header, pxy or one of {string.Join(", ", HeaderlessOrders.Keys)}.");
      var header = rows[0].Select(h => h.Trim()).ToList();
      file.Fields.AddRange(header);
      for (var i = 1; i < rows.Count; i++)
      {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var k = 0; k < header.Count; k++) d[header[k]] = k < rows[i].Count ? rows[i][k] : "";
        file.Records.Add(new SurveyRecord(i + 1, "", 0, 0, 0, "", d));
      }
    }
    if (commaDecimal) file.Columns["_commaDecimal"] = "true";
    return file;
  }

  private static int CountOutsideQuotes(string line, char c)
  {
    var n = 0; var q = false;
    foreach (var ch in line) { if (ch == '"') q = !q; else if (ch == c && !q) n++; }
    return n;
  }

  private static List<string> SplitRow(string line, char sep)
  {
    if (sep == ' ') return line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).ToList();
    var list = new List<string>(); var sb = new StringBuilder(); var q = false;
    for (var i = 0; i < line.Length; i++)
    {
      var ch = line[i];
      if (ch == '"') { if (q && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = !q; }
      else if (ch == sep && !q) { list.Add(sb.ToString().Trim()); sb.Clear(); }
      else sb.Append(ch);
    }
    list.Add(sb.ToString().Trim());
    return list;
  }

  public static bool TryNum(string? s, bool commaDecimal, out double v)
  {
    v = 0;
    if (string.IsNullOrWhiteSpace(s)) return false;
    var t = s.Trim().Replace(" ", "").Replace(" ", "");
    if (commaDecimal && !t.Contains('.')) t = t.Replace(',', '.');
    return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);
  }

  private static bool IsNum(string s, bool commaDecimal) => TryNum(s, commaDecimal, out _);

  // ------------------------------------------------------------------ columns and records

  private static void ResolveColumns(SurveyFile file, string? descriptionField, IReadOnlyDictionary<string, string>? columns)
  {
    string? Find(IEnumerable<string> names) => names.Select(n => file.Fields.FirstOrDefault(f => string.Equals(f.Trim(), n, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(f => f != null);
    foreach (var (role, names) in Aliases)
    {
      string? field;
      if (columns != null && columns.TryGetValue(role, out var given))
      {
        field = Find(new[] { given }) ?? throw new ArgumentException($"columns.{role} names '{given}', which is not a field of the file. Fields: {string.Join(", ", file.Fields)}.");
      }
      else if (role == "description" && !string.IsNullOrWhiteSpace(descriptionField))
      {
        field = Find(new[] { descriptionField! }) ?? throw new ArgumentException($"descriptionField '{descriptionField}' is not a field of the file. Fields: {string.Join(", ", file.Fields)}.");
      }
      else field = Find(names);
      file.Columns[role] = field;
    }
  }

  private static void CheckGeometryAgainstFields(SurveyFile file)
  {
    var mismatches = 0; var largest = 0.0;
    for (var i = 0; i < file.Records.Count; i++)
    {
      var r = file.Records[i];
      var name = file.Value(r, "name") ?? r.Row.ToString(CultureInfo.InvariantCulture);
      var desc = file.Value(r, "description") ?? "";
      double x = r.X, y = r.Y, z = r.Z;
      string? problem = r.Problem;
      bool hx = TryNum(file.Value(r, "x"), false, out var fx), hy = TryNum(file.Value(r, "y"), false, out var fy), hz = TryNum(file.Value(r, "z"), false, out var fz);
      if (problem == "null geometry" && hx && hy) { x = fx; y = fy; problem = null; }
      if (double.IsNaN(z) && hz) z = fz;
      if (double.IsNaN(z) && problem == null) problem = "no elevation (shape type without Z and no elevation field)";
      if (problem == null && hx && hy)
      {
        var d = Math.Max(Math.Abs(fx - x), Math.Abs(fy - y));
        if (hz && !double.IsNaN(r.Z)) d = Math.Max(d, Math.Abs(fz - r.Z));
        if (d > 0.001) { mismatches++; largest = Math.Max(largest, d); }
      }
      file.Records[i] = r with { Name = name, Description = desc, X = x, Y = y, Z = z, Problem = problem };
    }
    if (mismatches > 0)
      file.Warnings.Add($"The geometry and the coordinate fields differ at {mismatches} points (largest {largest:0.000} m); the geometry is used.");
  }

  private static void BuildTextRecords(SurveyFile file)
  {
    var comma = file.Columns.TryGetValue("_commaDecimal", out var c) && c == "true";
    file.Columns.Remove("_commaDecimal");
    if (file.Columns["x"] == null || file.Columns["y"] == null || file.Columns["z"] == null)
      throw new ArgumentException($"The file has no easting, northing or elevation column (looked for Easting/East/E/X, Northing/North/N/Y, Elevation/Height/H/Z). Fields: {string.Join(", ", file.Fields)}. Name them with columns {{x, y, z}}.");
    for (var i = 0; i < file.Records.Count; i++)
    {
      var r = file.Records[i];
      var ok = TryNum(file.Value(r, "x"), comma, out var x) & TryNum(file.Value(r, "y"), comma, out var y) & TryNum(file.Value(r, "z"), comma, out var z);
      file.Records[i] = r with
      {
        Name = file.Value(r, "name") ?? r.Row.ToString(CultureInfo.InvariantCulture),
        Description = file.Value(r, "description") ?? "",
        X = ok ? x : double.NaN, Y = ok ? y : double.NaN, Z = ok ? z : double.NaN,
        Problem = ok ? null : "the coordinates are not numbers",
      };
    }
  }
}

// =====================================================================================================================

/// <summary>A survey point as surveyStructures takes it: a COGO point (number) or a point given directly.</summary>
public sealed record SurveyPoint(int? Number, string Name, double X, double Y, double Z, string Description);

/// <summary>An existing structure the survey can be tied to: a pipe network structure or a block insert (a P109
/// symbol, the VA map's Markörsymbol), with what is known about its system (s, d, v, dr) and type (nb, sb, rb, tb, db
/// ...). Links: the pipes connected to a network structure.</summary>
public sealed class SurveyCandidate
{
  public string Kind = "block";
  public string? Name, Block, Network, Type, System, SystemFrom, PartFamily;
  public string Handle = "", Layer = "", Source = "drawing";
  public double X, Y;
  public double? Rim, Sump;
  public Dictionary<string, string>? Attributes;
  public List<SurveyLink> Links = new();
}

/// <summary>A pipe or a line at a structure: the end at the structure (X, Y, Z), the bearing from that end along the
/// line (to the next vertex, as the Python did; for a pipe to its other end), the far end, and for a network pipe its
/// name, invert at the structure and the structure at the far end.</summary>
public sealed class SurveyLink
{
  public string Kind = "line";
  public string Handle = "", Layer = "", Source = "drawing";
  public string? Network, Name, System, FarName;
  public double X, Y, Z, BearingDeg, FarX, FarY;
  public double? Invert, DiameterMm;
  /// <summary>C247: a network pipe's inner diameter in metres (a crown point's invert = crown - this).</summary>
  public double? InnerDiameterM;
}

public sealed class SurveyOptions
{
  public double Radius = 1.5, MatchRadius = 2.5, EndTolerance = 0.8, OtherEndTolerance = 1.5, AngleTolerance = 60, SystemTolerance = 0.3;
  public HashSet<string>? Codes;           // null: the default code pattern
  public Dictionary<string, (string System, string Type)> CodeMap = new(StringComparer.OrdinalIgnoreCase);
  public string[] InvertWords = { "vg", "botten" };
  public string[] BottomWords = { "botten" };
  public string[] RimWords = { "lh", "lock" };
  /// <summary>C247 (N10): crown points (e.g. "SSB INKOMMANDE SSERV HJ"); the invert follows from the pipe's
  /// inner diameter.</summary>
  public string[] CrownWords = { "gh", "hj", "hjässa" };
  /// <summary>C248: ground points (whole word), kept apart from the structures' points.</summary>
  public string[] GroundWords = { "mark" };
  /// <summary>C248: a type's category (well, valve, other) from the code table; the built-in lists otherwise.</summary>
  public Dictionary<string, string> Categories = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>C247: the points grouped for one structure: the code, the group's id ("snb 112": code and first point),
/// system, type, first point and every point with its role (invert, bottom, crown, rim, ground, other).</summary>
public sealed class SurveyCluster
{
  public string Code = "", Id = "";
  public string? System, Type;
  public SurveyPoint First = null!;
  public List<(SurveyPoint P, string Role)> Points = new();
}

/// <summary>
/// C243 (2026-11-25): the survey interpreted per structure, the algorithm of the original Python survey
/// interpretation without the GDB: points grouped per structure by the description's code (first
/// word: snb, dnb, stb, ssb, dsb, vsv ...) within radius of the group's first point, the group tied to the nearest
/// existing structure of the same system within matchRadius, and each invert point ("vg", "botten") tied to the
/// connected pipe whose direction from the structure's centre is closest to the point's (within angleTolerance).
/// </summary>
public static class SurveyInterpreter
{
  private static readonly Regex DefaultCode = new(@"^(s|d|v)(nb|sb|tb|rb|db|dk|mb|pu|fa|oa|sv|av|bp|sp|sk)$", RegexOptions.IgnoreCase);
  private static readonly HashSet<string> WellTypes = new(StringComparer.OrdinalIgnoreCase) { "nb", "sb", "rb", "tb", "db", "dk", "mb", "pu", "fa", "oa", "sk", "ib" };
  private static readonly HashSet<string> ValveTypes = new(StringComparer.OrdinalIgnoreCase) { "sv", "av", "bp", "sp", "lu", "tö" };
  public static readonly HashSet<string> KnownTypes = new(WellTypes.Concat(ValveTypes).Append("di"), StringComparer.OrdinalIgnoreCase);

  /// <summary>The code, system, type and role (invert, bottom, rim, other) of a description.</summary>
  public static (string? Code, string? System, string? Type, string Role) Parse(string description, SurveyOptions o)
  {
    var tokens = Regex.Split(description.Trim().ToLowerInvariant(), @"[\s,]+").Where(t => t.Length > 0).ToList();
    string? code = null, sys = null, type = null;
    if (tokens.Count > 0)
    {
      var t0 = tokens[0];
      if (o.CodeMap.TryGetValue(t0, out var map)) { code = t0; sys = map.System; type = map.Type; }
      else if (o.Codes != null ? o.Codes.Contains(t0) : DefaultCode.IsMatch(t0)) { code = t0; sys = t0[..1]; type = t0[1..]; }
    }
    var words = code != null ? tokens.Skip(1).ToList() : tokens;
    return (code, sys, type, RoleOf(words, o));
  }

  private static string RoleOf(IReadOnlyList<string> words, SurveyOptions o) =>
    words.Any(w => o.BottomWords.Any(w.StartsWith)) ? "bottom"
      : words.Any(w => o.InvertWords.Any(w.StartsWith)) ? "invert"
      : words.Any(w => o.CrownWords.Any(w.StartsWith)) ? "crown"
      : words.Any(w => o.RimWords.Any(r => w == r || w.StartsWith(r))) ? "rim"
      : words.Any(w => o.GroundWords.Contains(w)) ? "ground" : "other";

  private static readonly Regex SizeToken = new(@"^(\d{2,4})(?:mm)?(?:_?([iy]))?$", RegexOptions.IgnoreCase);

  /// <summary>C247 (N10): a dimension in the description: the first number token of 2-4 digits ("stb 400 vg", "vg
  /// 150_i utg", "DNB vg 300_I BTG"); before the role word it is the structure's size, after it the pipe's; "_i" =
  /// inner diameter, "_y" or nothing = outer/nominal.</summary>
  public static (double? SizeMm, string? Of, bool Inner) ParseSize(string description, SurveyOptions o)
  {
    var tokens = Regex.Split(description.Trim().ToLowerInvariant(), @"[\s,]+").Where(t => t.Length > 0).ToList();
    var roleAt = tokens.FindIndex(w => o.BottomWords.Any(w.StartsWith) || o.InvertWords.Any(w.StartsWith) || o.CrownWords.Any(w.StartsWith) || o.RimWords.Any(w.StartsWith));
    for (var i = 0; i < tokens.Count; i++)
    {
      var m = SizeToken.Match(tokens[i]);
      if (!m.Success) continue;
      var of = roleAt < 0 ? "unknown" : i < roleAt ? "structure" : "pipe";
      return (double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), of, m.Groups[2].Value == "i");
    }
    return (null, null, false);
  }

  public static string Category(string? type, SurveyOptions? o = null) =>
    type == null ? "unknown"
      : o != null && o.Categories.TryGetValue(type, out var c) ? c
      : WellTypes.Contains(type) ? "well" : ValveTypes.Contains(type) ? "valve" : "other";

  /// <summary>C247: the points grouped per structure: a point with a code joins the first group of the same code whose
  /// first point lies within radius, else starts a group; points without a code are returned apart.</summary>
  public static (List<SurveyCluster> Clusters, List<SurveyPoint> Unclustered) Group(IReadOnlyList<SurveyPoint> points, SurveyOptions o)
  {
    var clusters = new List<SurveyCluster>();
    var unclustered = new List<SurveyPoint>();
    foreach (var p in points)
    {
      var (code, sys, type, role) = Parse(p.Description, o);
      if (code == null) { unclustered.Add(p); continue; }
      var k = clusters.FirstOrDefault(k => k.Code == code && Dist(k.First.X, k.First.Y, p.X, p.Y) < o.Radius);
      if (k == null)
      {
        k = new SurveyCluster { Code = code, System = sys, Type = type, First = p, Id = $"{code} {(p.Number?.ToString(CultureInfo.InvariantCulture) ?? p.Name)}" };
        clusters.Add(k);
      }
      k.Points.Add((p, role));
    }
    return (clusters, unclustered);
  }

  public static bool SameType(string? a, string? b) =>
    a != null && b != null && (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || (a is "sb" or "rb" && b is "sb" or "rb"));

  /// <summary>The medium a layer, network or block name tells: Spill/S → s, Dag/D → d, Vatten/V → v, Drän → dr; a VA
  /// map code as the first part (SNB, STRY, VSERV ...); null when the name tells nothing (BK_Bef_VA_Brunn).</summary>
  public static string? SystemFromName(string? name)
  {
    if (string.IsNullOrWhiteSpace(name)) return null;
    var n = name![(name.LastIndexOf('|') + 1)..].ToLowerInvariant();
    var tokens = Regex.Split(n, @"[^\p{L}\p{N}]+").Where(t => t.Length > 0).ToList();
    foreach (var t in tokens)
    {
      if (t.StartsWith("spill")) return "s";
      if (t.StartsWith("dag")) return "d";
      if (t.StartsWith("drän") || t.StartsWith("dran") || t is "drä" or "dra" or "dr") return "dr";
      if (t.StartsWith("vatten")) return "v";
    }
    foreach (var t in tokens)
    {
      if (Regex.IsMatch(t, @"^dr(ä|a)?$")) return "dr";
      if (Regex.IsMatch(t, @"^(s|d|v)(nb|sb|tb|rb|db|dk|mb|pu|fa|oa|sv|av|bp|sp|sk|di|serv|try|tryserv|ls)?$")) return t[..1];
    }
    return null;
  }

  /// <summary>A structure type from a block name (_NB, _RB, xref|_TB) or a layer code (SNB - Nedstigningsbrunn).</summary>
  public static string? TypeFromName(string? name)
  {
    if (string.IsNullOrWhiteSpace(name)) return null;
    var n = name![(name.LastIndexOf('|') + 1)..].Trim().TrimStart('_').ToLowerInvariant();
    var first = Regex.Split(n, @"[^\p{L}\p{N}]+").FirstOrDefault(t => t.Length > 0) ?? "";
    if (KnownTypes.Contains(first)) return first;
    var m = Regex.Match(first, @"^(s|d|v)(nb|sb|tb|rb|db|dk|mb|pu|fa|oa|sv|av|bp|sp|sk|di)$");
    return m.Success ? m.Groups[2].Value : null;
  }

  /// <summary>A structure type from a pipe network part family (Nedstigningsbrunn → nb ...).</summary>
  public static string? TypeFromFamily(string? family)
  {
    if (string.IsNullOrWhiteSpace(family)) return null;
    var f = family!.ToLowerInvariant();
    if (f.Contains("nedstig")) return "nb";
    if (f.Contains("spol") || f.Contains("rens")) return "rb";
    if (f.Contains("tillsyn")) return "tb";
    if (f.Contains("dagvattenbrunn") || f.Contains("ränn") || f.Contains("gatubrunn") || f.Contains("kupol")) return "db";
    if (f.Contains("pump")) return "pu";
    if (f.Contains("ventil")) return "sv";
    return TypeFromName(family);
  }

  /// <summary>A block without a system from its layer gets the system of the nearest line end within tolerance (the
  /// VA map's line ends lie on the structure point; 0.3 by default, not endTolerance: in one project a spolbrunn without a
  /// pipe of its own lies 0.69 m from a D manhole's line end and would have become d), else d for gullies (db, dk).</summary>
  public static void InferBlockSystems(List<SurveyCandidate> candidates, List<SurveyLink> ends, double endTolerance)
  {
    foreach (var c in candidates.Where(c => c.System == null))
    {
      var best = ends.Where(e => e.System != null).Select(e => (e, d: Math.Sqrt((e.X - c.X) * (e.X - c.X) + (e.Y - c.Y) * (e.Y - c.Y))))
        .Where(t => t.d < endTolerance).OrderBy(t => t.d).FirstOrDefault();
      if (best.e != null) { c.System = best.e.System; c.SystemFrom = "lines"; }
      else if (c.Type is "db" or "dk") { c.System = "d"; c.SystemFrom = "type"; }
    }
  }

  /// <summary>The two ends of a line (its vertices in order): at each end the bearing toward the next vertex more than
  /// 1 mm away (as the Python original: cs[0] to cs[1]) and the far end.</summary>
  public static List<SurveyLink> LineEnds(IReadOnlyList<(double X, double Y, double Z)> v, string handle, string layer, string source, string? system)
  {
    var ends = new List<SurveyLink>();
    if (v.Count < 2) return ends;
    foreach (var atStart in new[] { true, false })
    {
      var seq = atStart ? v.ToList() : v.Reverse().ToList();
      var a = seq[0];
      var ni = seq.FindIndex(1, q => Math.Abs(q.X - a.X) + Math.Abs(q.Y - a.Y) > 0.001);
      if (ni < 0) break;
      var next = seq[ni];
      var far = seq[^1];
      ends.Add(new SurveyLink
      {
        Kind = "line", Handle = handle, Layer = layer, Source = source, System = system, X = a.X, Y = a.Y, Z = a.Z,
        FarX = far.X, FarY = far.Y, BearingDeg = Math.Atan2(next.Y - a.Y, next.X - a.X) * 180 / Math.PI,
      });
    }
    return ends;
  }

  private static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
  private static double AngleDiff(double a, double b) => Math.Abs(((a - b + 180) % 360 + 360) % 360 - 180);
  private static double R(double v, int d = 3) => Math.Round(v, d);
  private static bool SystemFits(string? want, string? have) => want == null || have == null || want == have;

  /// <summary>Groups the points and ties each group to the candidates and lines. Returns the structures (one per
  /// group, in the order of each group's first point), the points without a code and warnings.</summary>
  public static (List<Dictionary<string, object?>> Structures, List<Dictionary<string, object?>> Unclustered, List<string> Warnings) Interpret(
    IReadOnlyList<SurveyPoint> points, IReadOnlyList<SurveyCandidate> candidates, IReadOnlyList<SurveyLink> lineEnds, SurveyOptions o)
  {
    var (clusters, loose) = Group(points, o);
    var unclustered = loose.Select(p => new Dictionary<string, object?> { ["number"] = p.Number, ["name"] = p.Name, ["description"] = p.Description, ["x"] = R(p.X), ["y"] = R(p.Y), ["z"] = R(p.Z) }).ToList();

    var warnings = new List<string>();
    var matchOf = new Dictionary<SurveyCluster, SurveyCandidate?>();
    var centre = new Dictionary<SurveyCluster, (double X, double Y)>();
    var nearestOf = new Dictionary<SurveyCluster, (SurveyCandidate? C, double D)>();
    foreach (var k in clusters)
    {
      double mx = k.Points.Average(t => t.P.X), my = k.Points.Average(t => t.P.Y);
      var cat = Category(k.Type, o);
      var fits = candidates.Where(c => SystemFits(k.System, c.System) && (cat == "unknown" || Category(c.Type, o) is var cc && (cc == "unknown" || cc == cat)))
        .Select(c => (c, d: Dist(c.X, c.Y, mx, my))).OrderBy(t => t.d).FirstOrDefault();
      nearestOf[k] = (fits.c, fits.c == null ? double.NaN : fits.d);
      var m = fits.c != null && fits.d < o.MatchRadius ? fits.c : null;
      matchOf[k] = m;
      centre[k] = m != null ? (m.X, m.Y) : (mx, my);
    }
    var byCandidate = clusters.Where(k => matchOf[k] != null).GroupBy(k => matchOf[k]!).Where(g => g.Count() > 1).ToList();
    foreach (var g in byCandidate)
      warnings.Add($"{string.Join(" and ", g.Select(k => k.Id))} are tied to the same structure ({g.Key.Name ?? g.Key.Block} {g.Key.Handle}).");

    SurveyCandidate? FarStructure(SurveyLink l, SurveyCandidate? self)
    {
      var near = candidates.Where(c => c != self && SystemFits(l.System, c.System)).Select(c => (c, d: Dist(c.X, c.Y, l.FarX, l.FarY))).Where(t => t.d < o.OtherEndTolerance).ToList();
      var wells = near.Where(t => Category(t.c.Type, o) is "well" or "unknown").ToList();
      return (wells.Count > 0 ? wells : near).OrderBy(t => t.d).Select(t => t.c).FirstOrDefault();
    }
    Dictionary<string, object?>? Describe(SurveyCandidate? c)
    {
      if (c == null) return null;
      var tied = clusters.Where(k => matchOf[k] == c).Select(k => k.Id).ToList();
      return new()
      {
        ["kind"] = c.Kind, ["name"] = c.Name, ["block"] = c.Block, ["network"] = c.Network, ["handle"] = c.Handle, ["layer"] = c.Layer, ["source"] = c.Source,
        ["type"] = c.Type, ["system"] = c.System, ["x"] = R(c.X), ["y"] = R(c.Y), ["surveyed"] = tied.Count == 0 ? null : tied,
      };
    }

    var structures = new List<Dictionary<string, object?>>();
    foreach (var k in clusters)
    {
      var m = matchOf[k];
      var (cx, cy) = centre[k];
      var kWarn = new List<string>();
      // the pipes at the structure: a network structure's own pipes, else line ends near the centre
      var links = m is { Kind: "structure" }
        ? m.Links
        : lineEnds.Where(e => SystemFits(k.System, e.System) && Dist(e.X, e.Y, cx, cy) < o.EndTolerance).ToList();
      var linkInfo = links.Select(l =>
      {
        var far = l.Kind == "pipe" ? candidates.FirstOrDefault(c => c.Kind == "structure" && c.Network == l.Network && c.Name == l.FarName) : FarStructure(l, m);
        return (l, far);
      }).ToList();

      var rimPts = k.Points.Where(t => t.Role == "rim").ToList();
      double? rim = rimPts.Count > 0 ? rimPts.Average(t => t.P.Z) : null;
      var assigned = new Dictionary<SurveyLink, List<int?>>();
      var rowLink = new List<(Dictionary<string, object?> Pipe, SurveyLink Link, int? Number)>();
      var inverts = new List<(double Z, Dictionary<string, object?> Row)>();
      var aboveRim = new List<int?>();
      foreach (var (p, role) in k.Points.Where(t => t.Role is "invert" or "bottom" or "crown"))
      {
        var bearing = Math.Atan2(p.Y - cy, p.X - cx) * 180 / Math.PI;
        var best = linkInfo.Select(t => (t.l, t.far, a: AngleDiff(t.l.BearingDeg, bearing))).OrderBy(t => t.a).FirstOrDefault();
        var (sizeMm, sizeOf, sizeInner) = ParseSize(p.Description, o);
        // C247 (N10): a crown point's invert = crown - the pipe's inner diameter (the tied network pipe's, else a
        // pipe size in the description: "_i" inner, else the nominal size as an approximation)
        double? effective = p.Z;
        string? crownBasis = null;
        if (role == "crown")
        {
          var tiedInner = best.l != null && best.a < o.AngleTolerance ? best.l.InnerDiameterM : null;
          if (tiedInner is double di) { effective = p.Z - di; crownBasis = "pipe"; }
          else if (sizeMm is double sm && sizeOf is "pipe" or "unknown") { effective = p.Z - sm / 1000.0; crownBasis = sizeInner ? "description (inner)" : "description (nominal, approximate)"; }
          else { effective = null; kWarn.Add($"Crown point {p.Number?.ToString(CultureInfo.InvariantCulture) ?? p.Name}: the pipe's dimension is unknown, so is the invert."); }
        }
        Dictionary<string, object?>? pipe = null, nearest = null;
        if (best.l != null)
        {
          var info = new Dictionary<string, object?>
          {
            ["kind"] = best.l.Kind, ["network"] = best.l.Network, ["name"] = best.l.Name, ["handle"] = best.l.Handle, ["layer"] = best.l.Layer, ["source"] = best.l.Source,
            ["system"] = best.l.System, ["bearingDeg"] = R(best.l.BearingDeg, 1), ["angleError"] = Math.Round(best.a, 0),
            ["otherStructure"] = best.l.Kind == "pipe" && best.far == null && best.l.FarName != null ? new Dictionary<string, object?> { ["kind"] = "structure", ["name"] = best.l.FarName, ["network"] = best.l.Network } : Describe(best.far),
            ["otherEnd"] = new[] { R(best.l.FarX), R(best.l.FarY) },
          };
          if (best.l.Kind == "line" && Math.Abs(best.l.Z) > 0.001) { info["lineZ"] = R(best.l.Z); }
          if (best.l.Invert is double inv) { info["invertDrawing"] = R(inv); info["invertDiff"] = effective is double ez ? R(ez - inv) : null; }
          if (best.l.DiameterMm is double dm) info["diameterMm"] = dm;
          if (best.a < o.AngleTolerance)
          {
            pipe = info;
            if (!assigned.TryGetValue(best.l, out var list)) assigned[best.l] = list = new List<int?>();
            list.Add(p.Number);
            rowLink.Add((info, best.l, p.Number));
          }
          else nearest = info;
        }
        var row = new Dictionary<string, object?>
        {
          ["number"] = p.Number, ["name"] = p.Name, ["description"] = p.Description, ["z"] = R(effective ?? p.Z), ["role"] = role,
          ["distanceFromCentre"] = R(Dist(p.X, p.Y, cx, cy), 2), ["bearingDeg"] = R(bearing, 1), ["pipe"] = pipe,
        };
        if (role == "crown") { row["crown"] = R(p.Z); row["invertFromCrown"] = effective is double ef ? R(ef) : null; row["invertFromCrownBasis"] = crownBasis; if (effective == null) row["z"] = null; }
        if (sizeMm != null) { row["sizeMm"] = sizeMm; row["sizeOf"] = sizeOf; if (sizeInner) row["sizeInner"] = true; }
        if (nearest != null) row["nearestPipe"] = nearest;
        if (role == "bottom" && m?.Sump is double sump) { row["sumpDrawing"] = R(sump); row["sumpDiff"] = R(p.Z - sump); }
        // C247 (N9): an invert at or above the measured lid is a misread code or a wrong pole height
        if (rim is double rz && effective is double iz && iz >= rz)
        {
          aboveRim.Add(p.Number);
          kWarn.Add($"Invert {p.Number?.ToString(CultureInfo.InvariantCulture) ?? p.Name} ({R(iz)}) is not below the rim ({R(rz)}).");
        }
        inverts.Add((effective ?? p.Z, row));
      }
      foreach (var (l, nums) in assigned.Where(a => a.Value.Count > 1))
        kWarn.Add($"Invert points {string.Join(", ", nums)} are tied to the same pipe ({l.Name ?? l.Layer} {l.Handle}).");
      foreach (var (pd, l, number) in rowLink)
        if (assigned[l].Count > 1) pd["sharedWith"] = assigned[l].Where(n => n != number).ToList();

      var connected = linkInfo.Select(t => new Dictionary<string, object?>
      {
        ["kind"] = t.l.Kind, ["network"] = t.l.Network, ["name"] = t.l.Name, ["handle"] = t.l.Handle, ["layer"] = t.l.Layer, ["source"] = t.l.Source,
        ["bearingDeg"] = R(t.l.BearingDeg, 1), ["otherStructure"] = t.l.Kind == "pipe" && t.far == null && t.l.FarName != null
          ? new Dictionary<string, object?> { ["kind"] = "structure", ["name"] = t.l.FarName, ["network"] = t.l.Network } : Describe(t.far),
        ["invertDrawing"] = t.l.Invert is double iv ? R(iv) : null,
        ["surveyed"] = assigned.TryGetValue(t.l, out var n) ? n : new List<int?>(),
      }).ToList();
      if (linkInfo.Count == 0 && m != null && inverts.Count > 0) kWarn.Add("No pipe or line ends at the structure (check against.layers / networks).");

      var (nc, nd) = nearestOf[k];
      var entry = new Dictionary<string, object?>
      {
        ["id"] = k.Id, ["code"] = k.Code, ["system"] = k.System, ["type"] = k.Type,
        ["points"] = k.Points.Select(t => t.P.Number?.ToString(CultureInfo.InvariantCulture) ?? t.P.Name).ToList(),
        ["x"] = R(cx, 3), ["y"] = R(cy, 3),
        ["measured"] = new[] { R(k.Points.Average(t => t.P.X)), R(k.Points.Average(t => t.P.Y)) },
        ["match"] = m == null ? null : new Dictionary<string, object?>
        {
          ["kind"] = m.Kind, ["name"] = m.Name, ["block"] = m.Block, ["network"] = m.Network, ["handle"] = m.Handle, ["layer"] = m.Layer, ["source"] = m.Source,
          ["type"] = m.Type, ["typeMatches"] = SameType(k.Type, m.Type), ["system"] = m.System, ["systemFrom"] = m.SystemFrom, ["partFamily"] = m.PartFamily,
          ["x"] = R(m.X), ["y"] = R(m.Y), ["distance"] = R(nd, 2), ["attributes"] = m.Attributes,
        },
        ["nearest"] = m == null && nc != null ? new Dictionary<string, object?> { ["distance"] = R(nd, 2), ["kind"] = nc.Kind, ["name"] = nc.Name, ["block"] = nc.Block, ["handle"] = nc.Handle, ["x"] = R(nc.X), ["y"] = R(nc.Y) } : null,
        ["rim"] = rim is double rv ? R(rv) : null,
        ["rimPoints"] = rimPts.Select(t => new Dictionary<string, object?> { ["number"] = t.P.Number, ["description"] = t.P.Description, ["z"] = R(t.P.Z) }).ToList(),
        ["rimAt"] = rimPts.Count > 0 ? new[] { R(rimPts.Average(t => t.P.X)), R(rimPts.Average(t => t.P.Y)) } : null,
        ["inverts"] = inverts.OrderBy(t => t.Z).Select(t => t.Row).ToList(),
        ["invertAboveRim"] = aboveRim.Count > 0 ? aboveRim : null,
        ["connected"] = connected,
        // C247 (N5): the pipes or lines at the structure without a surveyed invert
        ["connectedNotSurveyed"] = linkInfo.Count > 0 ? linkInfo.Count(t => !assigned.ContainsKey(t.l)) : null,
        ["otherPoints"] = k.Points.Where(t => t.Role is "other" or "ground").Select(t => new Dictionary<string, object?> { ["number"] = t.P.Number, ["description"] = t.P.Description, ["z"] = R(t.P.Z) }).ToList(),
        ["warnings"] = kWarn,
      };
      if (m?.Rim is double rd) { entry["rimDrawing"] = R(rd); entry["rimDiff"] = rim is double rr ? R(rr - rd) : null; }
      if (m?.Sump is double sd) entry["sumpDrawing"] = R(sd);
      if (m != null && !SameType(k.Type, m.Type) && m.Type != null) kWarn.Add($"Surveyed as {k.Code}, the structure is a {m.Type}.");
      structures.Add(entry);
    }
    return (structures, unclustered, warnings);
  }

  /// <summary>Point numbers as ranges, "101-110,112".</summary>
  public static string Ranges(IEnumerable<uint> numbers)
  {
    var list = numbers.Distinct().OrderBy(n => n).ToList();
    var parts = new List<string>();
    for (var i = 0; i < list.Count;)
    {
      var j = i;
      while (j + 1 < list.Count && list[j + 1] == list[j] + 1) j++;
      parts.Add(i == j ? list[i].ToString(CultureInfo.InvariantCulture) : $"{list[i]}-{list[j]}");
      i = j + 1;
    }
    return string.Join(",", parts);
  }

  /// <summary>The numbers in a range string ("101-110,112"; spaces allowed); null when it holds anything else.</summary>
  public static HashSet<uint>? ParseRanges(string? text)
  {
    var set = new HashSet<uint>();
    if (string.IsNullOrWhiteSpace(text)) return set;
    foreach (var part in text!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      var m = Regex.Match(part, @"^(\d+)\s*(?:-\s*(\d+))?$");
      if (!m.Success) return null;
      var a = uint.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
      var b = m.Groups[2].Success ? uint.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : a;
      if (b < a || b - a > 1_000_000) return null;
      for (var n = a; n <= b; n++) set.Add(n);
    }
    return set;
  }
}

// =====================================================================================================================

/// <summary>
/// C246 (analysis point 7, 2026-11-25): plausibility checks on the points of one import, reported (never refused):
/// duplicates (two points within duplicateM of each other in plan and height: a point measured twice; the lid and the
/// bottom of a small structure share the plan position but not the height), an invert at or above the lid of the same
/// structure (grouped as surveyStructures groups them), a structure with inverts but no lid, and elevation RMS over
/// maxRmsZ. Use case: "50,72 is the ground level" (a GDB level) and a wrong pole height show up only in a drawing.
/// </summary>
public static class SurveyChecks
{
  private static double R(double v, int d = 3) => Math.Round(v, d);

  public static Dictionary<string, object?> Run(IReadOnlyList<SurveyPoint> points, IReadOnlyDictionary<int, double>? rmsZ, SurveyOptions o, double duplicateM, double? maxRmsZ)
  {
    string Id(SurveyPoint p) => p.Number?.ToString(CultureInfo.InvariantCulture) ?? p.Name;
    var duplicates = new List<Dictionary<string, object?>>();
    if (duplicateM > 0)
    {
      var grid = new Dictionary<(long, long), List<int>>();
      (long, long) Key(SurveyPoint p) => ((long)Math.Floor(p.X / duplicateM), (long)Math.Floor(p.Y / duplicateM));
      for (var i = 0; i < points.Count; i++)
      {
        var k = Key(points[i]);
        if (!grid.TryGetValue(k, out var list)) grid[k] = list = new List<int>();
        list.Add(i);
      }
      for (var i = 0; i < points.Count; i++)
      {
        var a = points[i];
        var (kx, ky) = Key(a);
        for (var dx = -1; dx <= 1; dx++)
          for (var dy = -1; dy <= 1; dy++)
          {
            if (!grid.TryGetValue((kx + dx, ky + dy), out var list)) continue;
            foreach (var j in list)
            {
              if (j <= i) continue;
              var b = points[j];
              var plan = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
              var dz = b.Z - a.Z;
              var d3 = Math.Sqrt(plan * plan + dz * dz);
              if (d3 > duplicateM) continue;
              duplicates.Add(new()
              {
                ["numbers"] = new[] { Id(a), Id(b) }, ["descriptions"] = new[] { a.Description, b.Description },
                ["distance"] = R(d3), ["planDistance"] = R(plan), ["dz"] = R(dz),
                ["sameDescription"] = string.Equals(a.Description.Trim(), b.Description.Trim(), StringComparison.OrdinalIgnoreCase),
              });
            }
          }
      }
    }

    var (clusters, _) = SurveyInterpreter.Group(points, o);
    var aboveRim = new List<Dictionary<string, object?>>();
    var withoutRim = new List<Dictionary<string, object?>>();
    foreach (var k in clusters)
    {
      var rims = k.Points.Where(t => t.Role == "rim").ToList();
      var inverts = k.Points.Where(t => t.Role is "invert" or "bottom").ToList();
      if (inverts.Count == 0) continue;
      if (rims.Count == 0)
      {
        withoutRim.Add(new() { ["structure"] = k.Id, ["code"] = k.Code, ["points"] = k.Points.Select(t => Id(t.P)).ToList() });
        continue;
      }
      var rim = rims.Average(t => t.P.Z);
      foreach (var (p, role) in inverts.Where(t => t.P.Z >= rim))
        aboveRim.Add(new() { ["structure"] = k.Id, ["number"] = Id(p), ["description"] = p.Description, ["z"] = R(p.Z), ["rim"] = R(rim), ["overBy"] = R(p.Z - rim) });
    }

    var rmsOver = new List<Dictionary<string, object?>>();
    if (maxRmsZ is double lim && rmsZ != null)
      foreach (var p in points)
        if (p.Number is int n && rmsZ.TryGetValue(n, out var v) && v > lim + 1e-9)
          rmsOver.Add(new() { ["number"] = Id(p), ["description"] = p.Description, ["rmsZ"] = R(v), ["limit"] = lim });

    var problems = duplicates.Count + aboveRim.Count + withoutRim.Count + rmsOver.Count;
    return new Dictionary<string, object?>
    {
      ["ok"] = problems == 0, ["checked"] = points.Count, ["structures"] = clusters.Count,
      ["duplicateM"] = duplicateM, ["maxRmsZ"] = maxRmsZ,
      ["duplicates"] = duplicates, ["invertAboveRim"] = aboveRim, ["invertWithoutRim"] = withoutRim, ["rmsZOver"] = rmsOver,
    };
  }
}

// =====================================================================================================================

/// <summary>
/// C248 (2026-11-25): the survey code table of the rule profile (sbvt_profil.json bas.inmatning) as the commands'
/// parameters: codes (koder: code -> system, type), role words (matstorheter: vg, botten, lh, gh, mark with their
/// words), type categories (objekttyper), the layer and label style per code, the layers with colour and on/off
/// (system: S red 1, D green 3, V blue 5, 2026-11-25; lid and crown off on their own layers), the coloured
/// copies of the source label style with their own text layers (first made by hand: PUNKT-INM-S-TEXT, PUNKT-INM-D-TEXT)
/// and the description keys. Use case: the code list stood twice in SurveyMath.cs and once per project script, the colours
/// were set by hand after every import. Pure (JSON in, JSON out), checked by tools/surveymath_check.
/// </summary>
public static class SurveyCodeTable
{
  private static JsonObject? Obj(JsonNode? n, string key) => (n as JsonObject)?[key] as JsonObject;
  private static string? Str(JsonNode? n, string key) => (n as JsonObject)?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
  private static int? Int(JsonNode? n, string key) => (n as JsonObject)?[key] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) ? (int)d : null) : null;
  private static bool Bool(JsonNode? n, string key) => (n as JsonObject)?[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
  private static List<string> Strs(JsonNode? n, string key) =>
    (n as JsonObject)?[key] is JsonArray a ? a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim().ToLowerInvariant() : null).OfType<string>().Where(s => s.Length > 0).ToList() : new List<string>();

  private static IEnumerable<(string Key, JsonObject Value)> Entries(JsonObject? o) =>
    o == null ? Enumerable.Empty<(string, JsonObject)>() : o.Where(kv => kv.Value is JsonObject).Select(kv => (kv.Key, (JsonObject)kv.Value!));

  /// <summary>[{code, system, type}] for surveyStructures' codes (the code map, tried before the built-in pattern).</summary>
  public static JsonArray Codes(JsonObject inm)
  {
    var list = new JsonArray();
    foreach (var (code, v) in Entries(Obj(inm, "koder")))
      list.Add(new JsonObject { ["code"] = code.ToLowerInvariant(), ["system"] = (Str(v, "system") ?? code[..1]).ToLowerInvariant(), ["type"] = (Str(v, "typ") ?? code[1..]).ToLowerInvariant() });
    return list;
  }

  /// <summary>The words per role (invert, bottom, rim, crown, ground) from matstorheter.</summary>
  public static Dictionary<string, List<string>> Words(JsonObject inm)
  {
    var words = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    foreach (var (_, v) in Entries(Obj(inm, "matstorheter")))
    {
      var role = Str(v, "roll");
      if (role == null) continue;
      if (!words.TryGetValue(role, out var list)) words[role] = list = new List<string>();
      list.AddRange(Strs(v, "ord").Where(w => !list.Contains(w)));
    }
    return words;
  }

  /// <summary>{type: well|valve|other} from objekttyper's kategori (brunn, ventil, annat).</summary>
  public static JsonObject Categories(JsonObject inm)
  {
    var o = new JsonObject();
    foreach (var (type, v) in Entries(Obj(inm, "objekttyper")))
      o[type.ToLowerInvariant()] = (Str(v, "kategori") ?? "").ToLowerInvariant() switch { "brunn" or "well" => "well", "ventil" or "valve" => "valve", _ => "other" };
    return o;
  }

  /// <summary>The coloured copy of the source label style for a system: etikettstil.namnmall ("{kalla} {SYSTEM}").</summary>
  public static string? LabelStyleName(JsonObject inm, string system)
  {
    var et = Obj(inm, "etikettstil");
    var source = Str(et, "kalla");
    if (source == null) return null;
    var pattern = Str(et, "namnmall") ?? "{kalla} {SYSTEM}";
    return pattern.Replace("{kalla}", source).Replace("{SYSTEM}", system.ToUpperInvariant()).Replace("{system}", system.ToLowerInvariant()).Trim();
  }

  private static string? SystemLayer(JsonObject inm, string system) => Str(Obj(Obj(inm, "system"), system.ToLowerInvariant()), "lager");

  /// <summary>importSurveyPoints' styleByPrefix: per code {layer (the system's), labelStyle (the system's copy)}; per
  /// word of a measurement with its own layer ("*lh", "*gh") {layer}, which wins over the code's layer.</summary>
  public static JsonObject StyleByPrefix(JsonObject inm)
  {
    var rules = new JsonObject();
    foreach (var (code, v) in Entries(Obj(inm, "koder")))
    {
      var sys = (Str(v, "system") ?? code[..1]).ToLowerInvariant();
      var r = new JsonObject();
      if (SystemLayer(inm, sys) is string layer) r["layer"] = layer;
      if (Obj(Obj(inm, "system"), sys) != null && LabelStyleName(inm, sys) is string label) r["labelStyle"] = label;
      if (r.Count > 0) rules[code.ToLowerInvariant()] = r;
    }
    foreach (var (_, v) in Entries(Obj(inm, "matstorheter")))
    {
      var layer = Str(v, "lager");
      if (layer == null) continue;
      foreach (var w in Strs(v, "ord")) rules["*" + w] = new JsonObject { ["layer"] = layer };
    }
    return rules;
  }

  /// <summary>The layers the table names with their colour and on/off: {name: {color, on, plot, description}}.</summary>
  public static JsonObject Layers(JsonObject inm)
  {
    var layers = new JsonObject();
    foreach (var (sys, v) in Entries(Obj(inm, "system")))
    {
      var color = Int(v, "farg");
      var name = (Str(v, "namn") ?? sys.ToUpperInvariant()).ToLowerInvariant();
      if (Str(v, "lager") is string l) layers[l] = new JsonObject { ["color"] = color, ["description"] = $"Surveyed points, {name}" };
      if (Str(v, "textLager") is string t) layers[t] = new JsonObject { ["color"] = color, ["description"] = $"Surveyed points, {name}, labels" };
    }
    foreach (var (key, v) in Entries(Obj(inm, "matstorheter")))
    {
      if (Str(v, "lager") is not string l) continue;
      var off = Bool(v, "slackt");
      layers[l] = new JsonObject { ["color"] = Int(v, "farg") ?? 8, ["on"] = !off, ["plot"] = !off, ["description"] = $"Surveyed points, {Str(v, "namn") ?? key}" };
    }
    return layers;
  }

  /// <summary>[{system, name, from, layer}]: the coloured copies of the source label style.</summary>
  public static JsonArray LabelStyleCopies(JsonObject inm)
  {
    var list = new JsonArray();
    var source = Str(Obj(inm, "etikettstil"), "kalla");
    if (source == null) return list;
    foreach (var (sys, v) in Entries(Obj(inm, "system")))
    {
      var name = LabelStyleName(inm, sys);
      if (name == null) continue;
      list.Add(new JsonObject { ["system"] = sys.ToLowerInvariant(), ["name"] = name, ["from"] = source, ["layer"] = Str(v, "textLager") });
    }
    return list;
  }

  /// <summary>A wildcard code that matches any case: each letter as [xX] (AutoCAD/Civil wildcards).</summary>
  public static string AnyCase(string text) =>
    string.Concat(text.Select(c => char.IsLetter(c) && char.ToLowerInvariant(c) != char.ToUpperInvariant(c) ? $"[{char.ToLowerInvariant(c)}{char.ToUpperInvariant(c)}]" : c.ToString()));

  private static IEnumerable<string> Forms(string text) =>
    new[] { text.ToLowerInvariant(), text.ToUpperInvariant(), text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant() : text }.Distinct(StringComparer.Ordinal);

  /// <summary>
  /// The description keys of the table: per code a key "code*" with the system's layer, the point style and the
  /// system's label style. caseMode: anycase ([sS][nN][bB]*, one key per code; Civil 3D's wildcards, verified live
  /// 2026-11-25: "SNB vg" and "Dsb vg" matched) or variants (snb*, SNB*, Snb*). Civil 3D matches a key against the
  /// first word of the raw description only (the rest are the key's parameters $1, $2 ...): a "snb lh*" key never won
  /// in the live test, so lid and crown points get the system's layer through the keys; their own layers come from
  /// importSurveyPoints (styleByPrefix "*lh").
  /// </summary>
  public static JsonArray DescriptionKeys(JsonObject inm, string caseMode)
  {
    var keys = new List<JsonObject>();
    var pointStyle = Str(inm, "punktstil");
    var any = !string.Equals(caseMode, "variants", StringComparison.OrdinalIgnoreCase);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    void Add(string code, string? layer, string? label, string source)
    {
      if (!seen.Add(code)) return;
      var k = new JsonObject { ["code"] = code, ["source"] = source };
      if (layer != null) k["layer"] = layer;
      if (pointStyle != null) k["pointStyle"] = pointStyle;
      if (label != null) k["labelStyle"] = label;
      keys.Add(k);
    }
    foreach (var (code, v) in Entries(Obj(inm, "koder")))
    {
      var c = code.ToLowerInvariant();
      var sys = (Str(v, "system") ?? c[..1]).ToLowerInvariant();
      var layer = SystemLayer(inm, sys);
      var label = Obj(Obj(inm, "system"), sys) != null ? LabelStyleName(inm, sys) : null;
      if (any) Add(AnyCase(c) + "*", layer, label, c);
      else foreach (var cf in Forms(c)) Add(cf + "*", layer, label, c);
    }
    var array = new JsonArray();
    foreach (var k in keys.OrderBy(k => (string)k["code"]!, StringComparer.Ordinal)) array.Add(k);
    return array;
  }
}
