using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// Surface editing used when patching a ground model from point cloud data:
/// paste a helper surface, simplify, build options, and a gap check (long TIN edges).
/// </summary>
public static class SurfaceEditCommands
{
  public static Task<object?> PasteSurfaceAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var sourceName = PluginRuntime.GetRequiredString(parameters, "sourceSurfaceName");
    if (string.Equals(surfaceName, sourceName, StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "A surface cannot be pasted into itself.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var target = RequireTin(CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForWrite));
      var source = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, sourceName, OpenMode.ForRead);
      // C97 (live 2026-10-10): a new, empty target has no properties to read (Civil 3D throws); 0 points then. Pasting
      // surfaces into an empty one is the usual way to build a combined surface.
      var before = SurfaceCommands.PointCount(target);

      target.PasteSurface(source.ObjectId);
      target.Rebuild();

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = target.Name,
        ["pastedSurface"] = source.Name,
        ["pointsBefore"] = before,
        ["pointsAfter"] = SurfaceCommands.PointCount(target),
        ["copyDeletedDependentObjects"] = target.BuildOptions.CopyDeletedDependentObjects,
      };
    });
  }

  /// <summary>
  /// C258 (2026-12-02): raise or lower a whole TIN surface by a fixed amount (Civil 3D's Raise/Lower Surface edit,
  /// TinSurface.RaiseSurface). With pasteSurface this gives an exact offset copy of a ground model, keeping its own
  /// triangles and breaklines (a backfill surface "existing ground - 0.10 m"); rebuilding from a point subset or a grid
  /// re-triangulates across kerbs instead.
  /// </summary>
  public static Task<object?> RaiseSurfaceAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var delta = PluginRuntime.GetRequiredDouble(parameters, "deltaElevation");
    if (double.IsNaN(delta) || double.IsInfinity(delta) || Math.Abs(delta) > 1000)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "deltaElevation must be a finite number of metres (|delta| <= 1000).");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var tin = RequireTin(CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForWrite));
      var before = tin.GetGeneralProperties();
      tin.RaiseSurface(delta);
      tin.Rebuild();
      var after = tin.GetGeneralProperties();
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = tin.Name,
        ["deltaElevation"] = delta,
        ["minElevationBefore"] = before.MinimumElevation,
        ["maxElevationBefore"] = before.MaximumElevation,
        ["minElevationAfter"] = after.MinimumElevation,
        ["maxElevationAfter"] = after.MaximumElevation,
        ["points"] = after.NumberOfPoints,
      };
    });
  }

  public static Task<object?> SimplifySurfaceAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var methodName = PluginRuntime.GetOptionalString(parameters, "method") ?? "point_removal";
    var method = methodName switch
    {
      "point_removal" => SurfaceSimplifyType.PointRemoval,
      "edge_contraction" => SurfaceSimplifyType.EdgeContraction,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unknown simplify method '{methodName}'. Use point_removal or edge_contraction."),
    };
    var maxChange = PluginRuntime.GetRequiredDouble(parameters, "maxElevationChange");
    if (maxChange <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "maxElevationChange must be greater than zero.");
    }

    var region = ParseOptionalRing(parameters, "region");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var tin = RequireTin(CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForWrite));
      var before = tin.GetGeneralProperties().NumberOfPoints;

      var options = new SurfaceSimplifyOptions(method)
      {
        UseMaximumChangeInElevation = true,
        MaximumChangeInElevation = maxChange,
      };
      if (region == null)
      {
        options.SetSurfaceBorderAsRegion();
      }
      else
      {
        options.UserSpecifiedPolygonRegion = ToClosedPoint3dCollection(region);
      }

      tin.SimplifySurface(options);
      tin.Rebuild();
      var after = tin.GetGeneralProperties().NumberOfPoints;

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = tin.Name,
        ["method"] = methodName,
        ["maxElevationChange"] = maxChange,
        ["region"] = region == null ? "surface border" : "polygon",
        ["pointsBefore"] = before,
        ["pointsAfter"] = after,
        ["pointsRemoved"] = before - after,
      };
    });
  }

  public static Task<object?> SetSurfaceBuildOptionsAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var copyDeleted = PluginRuntime.GetOptionalBool(parameters, "copyDeletedDependentObjects");
    var useMaxLength = PluginRuntime.GetOptionalBool(parameters, "useMaximumTriangleLength");
    var maxLength = PluginRuntime.GetOptionalDouble(parameters, "maximumTriangleLength");
    if (copyDeleted == null && useMaxLength == null && maxLength == null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give at least one build option. Nothing was changed.");
    }

    if (maxLength is <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "maximumTriangleLength must be greater than zero.");
    }

    // A length without an explicit switch means "use it".
    useMaxLength ??= maxLength != null ? true : null;

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForWrite);
      // C97: build options on a surface without data (before pasting into it); nothing to rebuild then.
      var empty = SurfaceCommands.GeneralPropertiesOrNull(surface) == null;
      try
      {
        var options = surface.BuildOptions;
        if (copyDeleted != null) options.CopyDeletedDependentObjects = copyDeleted.Value;
        if (maxLength != null) options.MaximumTriangleLength = maxLength.Value;
        if (useMaxLength != null) options.UseMaximumTriangleLength = useMaxLength.Value;
        if (!empty) surface.Rebuild();
      }
      catch (InvalidOperationException ex) when (empty)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{surface.Name}' has no data yet and Civil 3D does not take build options for it ({ex.Message}); add data first (paste, points, breaklines). Nothing was changed.");
      }

      var readBack = surface.BuildOptions;
      if ((copyDeleted != null && readBack.CopyDeletedDependentObjects != copyDeleted.Value)
        || (useMaxLength != null && readBack.UseMaximumTriangleLength != useMaxLength.Value)
        || (maxLength != null && Math.Abs(readBack.MaximumTriangleLength - maxLength.Value) > 1e-9))
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.TRANSACTION_FAILED",
          $"Build options for '{surface.Name}' did not persist (read back differs from the request).");
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["copyDeletedDependentObjects"] = readBack.CopyDeletedDependentObjects,
        ["useMaximumTriangleLength"] = readBack.UseMaximumTriangleLength,
        ["maximumTriangleLength"] = readBack.MaximumTriangleLength,
        ["numberOfTriangles"] = SurfaceCommands.TriangleCount(surface),
        ["empty"] = empty,
      };
    });
  }

  public static Task<object?> FindSurfaceGapsAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var minEdge = PluginRuntime.GetOptionalDouble(parameters, "minEdgeLength") ?? 10.0;
    var maxClusters = PluginRuntime.GetOptionalInt(parameters, "maxClusters") ?? 50;
    if (minEdge <= 0 || maxClusters <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "minEdgeLength and maxClusters must be greater than zero.");
    }

    var region = ParseOptionalRing(parameters, "region");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var tin = RequireTin(CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead));
      var scanned = 0;
      var longOnes = new List<GapMath.Triangle>();
      foreach (TinSurfaceTriangle triangle in tin.GetTriangles(false))
      {
        scanned++;
        var a = triangle.Vertex1.Location;
        var b = triangle.Vertex2.Location;
        var c = triangle.Vertex3.Location;
        var t = new GapMath.Triangle((a.X, a.Y), (b.X, b.Y), (c.X, c.Y));
        if (GapMath.MaxEdge(t) >= minEdge)
        {
          longOnes.Add(t);
        }
      }

      var all = GapMath.FindGaps(longOnes, minEdge, region, int.MaxValue);
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = tin.Name,
        ["minEdgeLength"] = minEdge,
        ["trianglesScanned"] = scanned,
        ["longTriangles"] = all.Sum(g => g.TriangleCount),
        ["gapCount"] = all.Count,
        ["gaps"] = all.Take(maxClusters).Select(g => new Dictionary<string, object?>
        {
          ["triangleCount"] = g.TriangleCount,
          ["area"] = Math.Round(g.Area, 1),
          ["maxEdge"] = Math.Round(g.MaxEdge, 2),
          ["minX"] = Math.Round(g.MinX, 2),
          ["minY"] = Math.Round(g.MinY, 2),
          ["maxX"] = Math.Round(g.MaxX, 2),
          ["maxY"] = Math.Round(g.MaxY, 2),
          ["centroidX"] = Math.Round(g.CentroidX, 2),
          ["centroidY"] = Math.Round(g.CentroidY, 2),
        }).ToList(),
      };
    });
  }

  /// <summary>
  /// C259 (2026-12-03): the definition of a surface operation by operation (Surface.Operations): index, type, enabled,
  /// and for a pasted surface the source. A TIN built from laser data keeps all its source points in its definition (and
  /// in the drawing's .mms side file), so a simplify edit on top makes the file larger, not smaller; this shows what
  /// the definition holds before it is slimmed with removeSurfaceOperations.
  /// </summary>
  public static Task<object?> GetSurfaceDefinitionAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var maxOperations = PluginRuntime.GetOptionalInt(parameters, "maxOperations") ?? 200;
    if (maxOperations <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "maxOperations must be greater than zero.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead);
      var operations = surface.Operations;
      var listed = new List<Dictionary<string, object?>>();
      var byType = new SortedDictionary<string, int>(StringComparer.Ordinal);
      for (var i = 0; i < operations.Count; i++)
      {
        var described = DescribeOperation(operations[i], i, transaction);
        var type = (string)described["type"]!;
        byType[type] = byType.TryGetValue(type, out var n) ? n + 1 : 1;
        if (listed.Count < maxOperations) listed.Add(described);
      }

      var options = surface.BuildOptions;
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["surfaceType"] = surface.GetType().Name,
        ["operationCount"] = operations.Count,
        ["operationsByType"] = byType,
        ["operations"] = listed,
        ["operationsTruncated"] = operations.Count > listed.Count,
        ["numberOfPoints"] = SurfaceCommands.PointCount(surface),
        ["numberOfTriangles"] = SurfaceCommands.TriangleCount(surface),
        ["copyDeletedDependentObjects"] = options.CopyDeletedDependentObjects,
        ["useMaximumTriangleLength"] = options.UseMaximumTriangleLength,
        ["maximumTriangleLength"] = options.MaximumTriangleLength,
      };
    });
  }

  /// <summary>
  /// C259 (2026-12-03): removes operations from a surface definition (SurfaceOperationCollection.RemoveAt), by index or
  /// all of them, then rebuilds. With pasteSurface this replaces the heavy definition of a ground model while the surface
  /// object stays, so surface profiles, pipe networks and labels that refer to it keep working: paste the surface into a
  /// helper, simplify the helper, remove every operation from the original, paste the helper back, delete the helper
  /// (copyDeletedDependentObjects on). dryRun lists what would go.
  /// </summary>
  public static Task<object?> RemoveSurfaceOperationsAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var all = PluginRuntime.GetOptionalBool(parameters, "all") ?? false;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    var indicesNode = PluginRuntime.GetParameter(parameters, "indices") as JsonArray;
    if (all == (indicesNode is { Count: > 0 }))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give either indices (a non-empty list) or all: true. Nothing was changed.");
    }

    var indices = indicesNode?.Select(node => node is JsonValue value && value.TryGetValue<int>(out var index)
        ? index
        : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Every index must be an integer. Nothing was changed."))
      .Distinct()
      .ToList();

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForWrite);
      var operations = surface.Operations;
      var before = operations.Count;
      var targets = all ? Enumerable.Range(0, before).ToList() : indices!;
      var outside = targets.Where(i => i < 0 || i >= before).ToList();
      if (outside.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Index {string.Join(", ", outside)} is outside 0..{before - 1} ('{surface.Name}' has {before} operations). Nothing was changed.");
      }

      var removed = targets.OrderBy(i => i).Select(i => DescribeOperation(operations[i], i, transaction)).ToList();
      var pointsBefore = SurfaceCommands.PointCount(surface);
      if (dryRun)
      {
        return new Dictionary<string, object?>
        {
          ["surfaceName"] = surface.Name,
          ["dryRun"] = true,
          ["operationsBefore"] = before,
          ["wouldRemove"] = removed,
          ["pointsBefore"] = pointsBefore,
        };
      }

      foreach (var index in targets.OrderByDescending(i => i))
      {
        operations.RemoveAt(index);
      }

      string? rebuildError = null;
      try
      {
        surface.Rebuild();
      }
      catch (Exception ex) when (ex is InvalidOperationException or Autodesk.AutoCAD.Runtime.Exception)
      {
        // A surface left without operations may refuse a rebuild; pasting into it rebuilds it anyway.
        rebuildError = ex.Message;
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["dryRun"] = false,
        ["operationsBefore"] = before,
        ["operationsAfter"] = surface.Operations.Count,
        ["removed"] = removed,
        ["pointsBefore"] = pointsBefore,
        ["pointsAfter"] = SurfaceCommands.PointCount(surface),
        ["empty"] = SurfaceCommands.GeneralPropertiesOrNull(surface) == null,
        ["rebuildError"] = rebuildError,
      };
    });
  }

  /// <summary>
  /// C259b (2026-12-03): moves one operation in a surface definition (SurfaceOperation.MoveToTop/MoveToBottom/MoveUp/
  /// MoveDown), then rebuilds. Civil applies the definition in order, so an outer boundary only clips data added before
  /// it; after replacing a point file with AddVertices the original boundary has to be moved last again. Answers the
  /// definition after the move.
  /// </summary>
  public static Task<object?> MoveSurfaceOperationAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var index = PluginRuntime.GetOptionalInt(parameters, "index")
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "index (0-based operation index) is required. Nothing was changed.");
    var to = PluginRuntime.GetOptionalString(parameters, "to") ?? "bottom";
    if (to is not ("top" or "bottom" or "up" or "down"))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "to must be top, bottom, up or down. Nothing was changed.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForWrite);
      var operations = surface.Operations;
      if (index < 0 || index >= operations.Count)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Index {index} is outside 0..{operations.Count - 1}. Nothing was changed.");
      }

      var operation = operations[index];
      var moved = DescribeOperation(operation, index, transaction);
      switch (to)
      {
        case "top": operation.MoveToTop(); break;
        case "bottom": operation.MoveToBottom(); break;
        case "up": operation.MoveUp(); break;
        default: operation.MoveDown(); break;
      }

      surface.Rebuild();
      var after = surface.Operations;
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["moved"] = moved,
        ["to"] = to,
        ["operations"] = Enumerable.Range(0, after.Count).Select(i => DescribeOperation(after[i], i, transaction)).ToList(),
        ["numberOfPoints"] = SurfaceCommands.PointCount(surface),
        ["numberOfTriangles"] = SurfaceCommands.TriangleCount(surface),
      };
    });
  }

  /// <summary>
  /// C259d (2026-12-03): adds a point file to a TIN definition as data (SurfaceDefinitionPointFiles.AddPointFile with a
  /// Civil point file format, default "ENZ (space delimited)"), optionally moved to the top, then rebuilds. addSurfacePoints
  /// adds an AddVertices edit instead, and Civil applies boundaries only to data: a boundary after an edit fails
  /// ("SurfaceException: Failure") and an outer boundary moved below the edit left the surface empty (befmh 12-03).
  /// </summary>
  public static Task<object?> AddSurfacePointFileAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var path = FileBoundary.ResolveLocalReadPath(PluginRuntime.GetRequiredString(parameters, "path"), ".csv", ".xyz", ".txt");
    var formatName = PluginRuntime.GetOptionalString(parameters, "format") ?? "ENZ (space delimited)";
    var moveToTop = PluginRuntime.GetOptionalBool(parameters, "moveToTop") ?? false;

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var tin = RequireTin(CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForWrite));
      var formats = PointFileFormatCollection.GetPointFileFormats(database);
      PointFileFormat? format = null;
      var names = new List<string>();
      foreach (PointFileFormat candidate in formats)
      {
        names.Add(candidate.Name);
        if (format == null && string.Equals(candidate.Name, formatName, StringComparison.OrdinalIgnoreCase)) format = candidate;
      }

      if (format == null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"No point file format '{formatName}'. Formats: {string.Join("; ", names)}. Nothing was changed.");
      }

      var before = SurfaceCommands.PointCount(tin);
      var operation = tin.PointFilesDefinition.AddPointFile(path, format);
      if (moveToTop) operation.MoveToTop();
      tin.Rebuild();
      var after = tin.Operations;
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = tin.Name,
        ["path"] = path,
        ["format"] = format.Name,
        ["pointsBefore"] = before,
        ["pointsAfter"] = SurfaceCommands.PointCount(tin),
        ["numberOfTriangles"] = SurfaceCommands.TriangleCount(tin),
        ["operations"] = Enumerable.Range(0, after.Count).Select(i => DescribeOperation(after[i], i, transaction)).ToList(),
      };
    });
  }

  /// <summary>
  /// C259e (2026-12-03): points an AddPointFile operation at another file (SurfaceOperationAddPointFile.PointFileName),
  /// with rebuild: true then rebuilds from it. Civil 3D re-reads the point file on every rebuild (FileNotFound when it is
  /// gone, befmh 12-03), so the file has to stay where the operation points; this moves it to the project folder.
  /// </summary>
  public static Task<object?> SetSurfacePointFileNameAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var index = PluginRuntime.GetOptionalInt(parameters, "index")
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "index (0-based operation index) is required. Nothing was changed.");
    var path = FileBoundary.ResolveLocalReadPath(PluginRuntime.GetRequiredString(parameters, "path"), ".csv", ".xyz", ".txt");
    var rebuild = PluginRuntime.GetOptionalBool(parameters, "rebuild") ?? true;

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var tin = RequireTin(CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForWrite));
      var operations = tin.Operations;
      if (index < 0 || index >= operations.Count || operations[index] is not SurfaceOperationAddPointFile pointFile)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Operation {index} of '{tin.Name}' is not an AddPointFile. Nothing was changed.");
      }

      var before = pointFile.PointFileName;
      pointFile.PointFileName = path;
      if (rebuild) tin.Rebuild();
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = tin.Name,
        ["index"] = index,
        ["pointFileBefore"] = before,
        ["pointFileAfter"] = pointFile.PointFileName,
        ["rebuilt"] = rebuild,
        ["numberOfPoints"] = SurfaceCommands.PointCount(tin),
        ["numberOfTriangles"] = SurfaceCommands.TriangleCount(tin),
      };
    });
  }

  private static Dictionary<string, object?> DescribeOperation(SurfaceOperation operation, int index, Transaction transaction)
  {
    var described = new Dictionary<string, object?>
    {
      ["index"] = index,
      ["type"] = operation.GetType().Name.Replace("SurfaceOperation", string.Empty),
    };
    try { described["enabled"] = operation.Enabled; } catch (Exception) { described["enabled"] = null; }
    try { described["guid"] = operation.Guid.ToString(); } catch (Exception) { described["guid"] = null; }
    if (operation is SurfaceOperationAddPointFile file)
    {
      try { described["pointFileName"] = file.PointFileName; } catch (Exception) { described["pointFileName"] = null; }
    }

    if (operation is SurfaceOperationAddBoundary boundary)
    {
      // C259c (2026-12-03): type, trimming and the polygons of a boundary, so it can be read and re-added last
      // after the data it should clip has been replaced.
      try { described["boundaryType"] = boundary.BoundaryType.ToString(); } catch (Exception) { described["boundaryType"] = null; }
      try { described["isTrimmed"] = boundary.IsTrimmed; } catch (Exception) { described["isTrimmed"] = null; }
      try { described["midOrdinateDistance"] = boundary.MidOrdinateDistance; } catch (Exception) { described["midOrdinateDistance"] = null; }
      try { described["boundaryName"] = boundary.Name; } catch (Exception) { described["boundaryName"] = null; }
      try
      {
        var polygons = new List<object?>();
        foreach (SurfaceBoundary polygon in boundary)
        {
          var vertices = polygon.Vertices;
          var points = new List<double[]>(vertices.Count);
          foreach (Point3d vertex in vertices)
          {
            points.Add(new[] { Math.Round(vertex.X, 4), Math.Round(vertex.Y, 4), Math.Round(vertex.Z, 4) });
          }

          polygons.Add(new Dictionary<string, object?>
          {
            ["boundaryType"] = polygon.BoundaryType.ToString(),
            ["vertexCount"] = points.Count,
            ["vertices"] = points,
          });
        }

        described["polygons"] = polygons;
      }
      catch (Exception ex)
      {
        described["polygonsError"] = ex.Message;
      }
    }

    if (operation is SurfaceOperationPasteSurface paste)
    {
      var source = !paste.SurfaceId.IsNull && !paste.SurfaceId.IsErased
        ? transaction.GetObject(paste.SurfaceId, OpenMode.ForRead) as Autodesk.Civil.DatabaseServices.Surface
        : null;
      described["pastedSurface"] = source?.Name;
      described["pastedSurfaceErased"] = source == null;
    }

    return described;
  }

  private static TinSurface RequireTin(Autodesk.Civil.DatabaseServices.Surface surface) =>
    surface as TinSurface ?? throw new JsonRpcDispatchException(
      "CIVIL3D.INVALID_INPUT",
      $"Surface '{surface.Name}' is a {surface.GetType().Name}; this action needs a TIN surface.");

  private static List<(double X, double Y)>? ParseOptionalRing(JsonObject? parameters, string name)
  {
    if (PluginRuntime.GetParameter(parameters, name) is not JsonArray array)
    {
      return null;
    }

    var ring = new List<(double X, double Y)>();
    foreach (var node in array)
    {
      if (node is not JsonObject point)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} must be a list of {{x, y}} points.");
      }

      ring.Add((
        point["x"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing x."),
        point["y"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing y.")));
    }

    if (ring.Count < 3)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} needs at least three points.");
    }

    return ring;
  }

  private static Point3dCollection ToClosedPoint3dCollection(IReadOnlyList<(double X, double Y)> ring)
  {
    var points = new Point3dCollection();
    foreach (var (x, y) in ring)
    {
      points.Add(new Point3d(x, y, 0));
    }

    if (ring[0] != ring[^1])
    {
      points.Add(new Point3d(ring[0].X, ring[0].Y, 0));
    }

    return points;
  }
}
