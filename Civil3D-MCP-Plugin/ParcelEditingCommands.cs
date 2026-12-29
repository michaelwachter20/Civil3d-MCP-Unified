// Site and parcel handlers for civil3d_parcel (src/tools/domains/parcelDomain.ts).
// JSON-RPC methods: listParcelSites, createSite, listParcels, getParcel, reportParcels (reads, CivilExecution.ReadAsync: main
// thread, no undo step); editParcel and createSite (CivilExecution.WriteAsync: command context, document lock, one
// transaction, one undo step); createParcel (CivilExecution.WithDocumentLockAsync plus a COM undo mark: the .NET API can't create a
// parcel, so parcel lines are added to the site through COM (LandCom) and the result is one undo step);
// adjustParcelLotLine (WriteAsync: slides or swings the line two lots share by its grips until a lot has the area;
// LotLineMath.cs).
// reportParcels' optional CSV goes through FileBoundary.WriteAllTextAtomic. Late-bound reads go through
// CivilObjectUtils / Civil3DCompatibility.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for civil3d_parcel_* editing tools.
///
/// Civil 3D API notes:
///   Sites and parcels are read through the typed API (GetSiteIds, Site.GetParcelIds); a few late-bound member
///   names are still tried as a fallback when listing a site's parcels, and the perimeter and boundary are read by
///   property name. Creating a parcel needs COM (LandCom), since .NET has no call for it.
/// </summary>
public static class ParcelEditingCommands
{
  // -------------------------------------------------------------------------
  // listParcelSites
  // -------------------------------------------------------------------------

  /// <summary>listParcelSites (read-only, no parameters): every site with name, handle and parcelCount.</summary>
  public static Task<object?> ListParcelSitesAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var rows = new List<Dictionary<string, object?>>();
      foreach (ObjectId sid in EnumerateSiteIds(civilDoc))
      {
        var site = CivilObjectUtils.GetRequiredObject<Site>(transaction, sid, OpenMode.ForRead);
        rows.Add(new Dictionary<string, object?>
        {
          ["name"] = site.Name,
          ["handle"] = CivilObjectUtils.GetHandle(site),
          ["parcelCount"] = EnumerateParcelIds(site, transaction).Count(),
        });
      }

      return new Dictionary<string, object?>
      {
        ["sites"] = rows,
      };
    });
  }

  // -------------------------------------------------------------------------
  // createSite
  // -------------------------------------------------------------------------

  /// <summary>
  /// createSite (changes the drawing, one undo step): a new site <c>siteName</c> (required), for parcels, feature lines
  /// and gradings. A drawing made from a template often has none, and createParcel needs one. Returns the name and
  /// handle. Throws CIVIL3D.CONFLICT when a site of that name (ignoring case) is already there.
  /// </summary>
  public static Task<object?> CreateSiteAsync(JsonObject? parameters)
  {
    var siteName = PluginRuntime.GetRequiredString(parameters, "siteName");
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      foreach (ObjectId sid in EnumerateSiteIds(civilDoc))
      {
        var existing = CivilObjectUtils.GetRequiredObject<Site>(transaction, sid, OpenMode.ForRead);
        if (string.Equals(existing.Name, siteName, StringComparison.OrdinalIgnoreCase))
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"A site named '{existing.Name}' is already in this drawing.");
        }
      }

      var site = CivilObjectUtils.GetRequiredObject<Site>(transaction, Site.Create(civilDoc, siteName), OpenMode.ForRead);
      PostCommitVerification.ExpectText<Site>(site.ObjectId, "site name", siteName, s => s.Name, exactCase: true);
      return new Dictionary<string, object?>
      {
        ["siteName"] = site.Name,
        ["handle"] = CivilObjectUtils.GetHandle(site),
        ["created"] = true,
      };
    });
  }

  // -------------------------------------------------------------------------
  // listParcels
  // -------------------------------------------------------------------------

  /// <summary>listParcels (read-only): the parcels of site <c>siteName</c> (required, ignoring case) with name,
  /// handle, number, area, perimeter and style, plus the drawing's area and length units. Throws
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown site.</summary>
  public static Task<object?> ListParcelsAsync(JsonObject? parameters)
  {
    var siteName = PluginRuntime.GetRequiredString(parameters, "siteName");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var site = FindSiteByName(civilDoc, transaction, siteName);
      var parcels = new List<Dictionary<string, object?>>();

      foreach (ObjectId pid in EnumerateParcelIds(site, transaction))
      {
        var parcel = CivilObjectUtils.GetRequiredObject<Parcel>(transaction, pid, OpenMode.ForRead);
        parcels.Add(new Dictionary<string, object?>
        {
          ["name"] = parcel.Name,
          ["handle"] = CivilObjectUtils.GetHandle(parcel),
          ["number"] = GetParcelNumber(parcel),
          ["area"] = parcel.Area,
          ["perimeter"] = GetParcelPerimeter(parcel),
          ["style"] = CivilObjectUtils.GetStringProperty(parcel.StyleId.IsNull ? null : transaction.GetObject(parcel.StyleId, OpenMode.ForRead), "Name"),
        });
      }

      return new Dictionary<string, object?>
      {
        ["siteName"] = siteName,
        ["parcels"] = parcels,
        ["units"] = new Dictionary<string, object?>
        {
          ["area"] = $"{CivilObjectUtils.LinearUnits(database)}²",
          ["length"] = CivilObjectUtils.LinearUnits(database),
        },
      };
    });
  }

  // -------------------------------------------------------------------------
  // getParcel
  // -------------------------------------------------------------------------

  /// <summary>getParcel (read-only): one parcel by <c>siteName</c> and <c>parcelName</c> (both required, ignoring
  /// case), with handle, number, area, perimeter and style. Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown site or
  /// parcel.</summary>
  public static Task<object?> GetParcelAsync(JsonObject? parameters)
  {
    var siteName = PluginRuntime.GetRequiredString(parameters, "siteName");
    var parcelName = PluginRuntime.GetRequiredString(parameters, "parcelName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var site = FindSiteByName(civilDoc, transaction, siteName);
      var parcel = FindParcelByName(site, transaction, parcelName, OpenMode.ForRead);

      return new Dictionary<string, object?>
      {
        ["siteName"] = siteName,
        ["name"] = parcel.Name,
        ["handle"] = CivilObjectUtils.GetHandle(parcel),
        ["number"] = GetParcelNumber(parcel),
        ["area"] = parcel.Area,
        ["perimeter"] = GetParcelPerimeter(parcel),
        ["style"] = CivilObjectUtils.GetStringProperty(parcel.StyleId.IsNull ? null : transaction.GetObject(parcel.StyleId, OpenMode.ForRead), "Name"),
      };
    });
  }

  // -------------------------------------------------------------------------
  // createParcel
  // -------------------------------------------------------------------------

  /// <summary>
  /// Makes parcels from an entity or a list of corners. It adds parcel lines to the site (LandCom), and Civil 3D forms
  /// a parcel wherever they close a loop, so a line across an existing parcel splits it in two. The new parcels are the
  /// ones that weren't there before. All of it is one undo step, and lines that formed no parcel are taken out again.
  /// <para>
  /// createParcel (changes the drawing). Reads <c>siteName</c> (required), then either <c>sourceHandle</c> (a closed
  /// entity's hex handle) or <c>points</c> ([[x, y], ...], at least 3 corners), and optionally <c>name</c> (used only
  /// when exactly one parcel forms), <c>style</c> and <c>areaLabelStyle</c>. Returns siteName, created, parcelCount
  /// and parcels (name, handle, area, perimeter). Throws CIVIL3D.INVALID_INPUT with neither source or a sourceHandle
  /// that isn't hexadecimal,
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown site, handle or style, and CIVIL3D.API_ERROR when the lines close no
  /// area; on any failure the added lines are deleted again.
  /// </para>
  /// </summary>
  public static Task<object?> CreateParcelAsync(JsonObject? parameters)
  {
    var siteName = PluginRuntime.GetRequiredString(parameters, "siteName");
    var parcelName = PluginRuntime.GetOptionalString(parameters, "name");
    var sourceHandle = PluginRuntime.GetOptionalString(parameters, "sourceHandle");
    var style = PluginRuntime.GetOptionalString(parameters, "style");
    var areaLabelStyle = PluginRuntime.GetOptionalString(parameters, "areaLabelStyle");
    var corners = CornersOf(PluginRuntime.GetParameter(parameters, "points") as JsonArray);

    if (string.IsNullOrWhiteSpace(sourceHandle) && corners.Count < 3)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "createParcel requires either a sourceHandle (entity handle) or a points array with ≥3 vertices.");
    }

    // A handle is hexadecimal ("2A3F"); anything else is the caller's mistake, not an internal error.
    long sourceHandleValue = 0;
    if (!string.IsNullOrWhiteSpace(sourceHandle)
        && !long.TryParse(sourceHandle.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out sourceHandleValue))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"sourceHandle '{sourceHandle}' isn't an entity handle: send the hexadecimal handle of a closed entity, e.g. \"2A3F\".");
    }

    return CivilExecution.WithDocumentLockAsync<object?>((doc, civilDoc) =>
    {
      var database = doc.Database;
      HashSet<ObjectId> before;
      object? sourceEntity = null;
      using (var transaction = database.TransactionManager.StartOpenCloseTransaction())
      {
        before = EnumerateParcelIds(FindSiteByName(civilDoc, transaction, siteName), transaction).ToHashSet();
        if (!string.IsNullOrWhiteSpace(sourceHandle))
        {
          if (!database.TryGetObjectId(new Handle(sourceHandleValue), out var entityId) || entityId.IsNull)
          {
            throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Entity with handle '{sourceHandle}' was not found.");
          }

          sourceEntity = transaction.GetObject(entityId, OpenMode.ForRead).AcadObject;
        }
      }

      // The read transaction above is closed before COM runs: COM opens the objects itself and fails on ones a
      // transaction still holds open (CivilExecution.WithDocumentLockAsync).
      var segments = LandCom.FindSite(siteName).ParcelSegments;
      var added = new List<dynamic>();
      dynamic document = Autodesk.AutoCAD.ApplicationServices.DocumentExtension.GetAcadDocument(doc);
      document.StartUndoMark();
      try
      {
        if (sourceEntity != null)
        {
          added.Add(segments.AddFromEntity((dynamic)sourceEntity, false));
        }
        else
        {
          for (var index = 0; index < corners.Count; index++)
          {
            var (from, to) = (corners[index], corners[(index + 1) % corners.Count]);
            added.Add(segments.AddLine(from.X, from.Y, to.X, to.Y));
          }
        }

        using var transaction = database.TransactionManager.StartTransaction();
        var site = FindSiteByName(civilDoc, transaction, siteName);
        var created = EnumerateParcelIds(site, transaction).Where(id => !before.Contains(id)).ToList();
        if (created.Count == 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
            "Parcel was not created: these lines close no area. Check that the boundary is closed and forms a valid area.");
        }

        var rows = new List<Dictionary<string, object?>>();
        foreach (var id in created)
        {
          var parcel = CivilObjectUtils.GetRequiredObject<Parcel>(transaction, id, OpenMode.ForWrite);
          if (!string.IsNullOrWhiteSpace(style)) ApplyStyleToParcel(parcel, style, civilDoc, transaction);
          if (!string.IsNullOrWhiteSpace(areaLabelStyle)) ApplyLabelStyleToParcel(parcel, areaLabelStyle, civilDoc, transaction);
          if (created.Count == 1 && !string.IsNullOrWhiteSpace(parcelName)) CivilObjectUtils.TrySetName(parcel, parcelName);
          rows.Add(new Dictionary<string, object?>
          {
            ["name"] = parcel.Name,
            ["handle"] = CivilObjectUtils.GetHandle(parcel),
            ["area"] = parcel.Area,
            ["perimeter"] = GetParcelPerimeter(parcel),
          });
        }

        transaction.Commit();
        return new Dictionary<string, object?>
        {
          ["siteName"] = siteName,
          ["created"] = true,
          ["parcelCount"] = rows.Count,
          ["parcels"] = rows,
          ["warning"] = string.IsNullOrWhiteSpace(parcelName) ? null
            : created.Count > 1 ? $"These lines made {created.Count} parcels, so none was named '{parcelName}': name them with action=edit."
            : string.Equals(rows[0]["name"] as string, parcelName, StringComparison.Ordinal) ? null
            : $"Civil 3D named the parcel '{rows[0]["name"]}', not '{parcelName}'.",
        };
      }
      catch
      {
        for (var index = added.Count - 1; index >= 0; index--)
        {
          added[index].Delete();
        }

        throw;
      }
      finally
      {
        document.EndUndoMark();
      }
    });
  }

  /// <summary>Corners from [x, y] pairs, without repeats: a list that ends where it began has no extra closing corner.</summary>
  private static List<Point2d> CornersOf(JsonArray? pointsNode)
  {
    var corners = new List<Point2d>();
    foreach (var node in pointsNode ?? [])
    {
      if (node is not JsonArray pair || pair.Count < 2) continue;
      if (pair[0] is not JsonValue xValue || !xValue.TryGetValue<double>(out var x)
          || pair[1] is not JsonValue yValue || !yValue.TryGetValue<double>(out var y))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points: each corner must be [x, y] numbers, got {pair.ToJsonString()}.");
      }

      var corner = new Point2d(x, y);
      if (corners.Count == 0 || !corners[^1].IsEqualTo(corner)) corners.Add(corner);
    }

    if (corners.Count > 1 && corners[0].IsEqualTo(corners[^1])) corners.RemoveAt(corners.Count - 1);
    return corners;
  }

  // -------------------------------------------------------------------------
  // editParcel
  // -------------------------------------------------------------------------

  /// <summary>editParcel (changes the drawing, one undo step): finds <c>parcelName</c> in <c>siteName</c> (both
  /// required) and sets whichever of <c>newName</c>, <c>style</c>, <c>areaLabelStyle</c>, <c>description</c> are given.
  /// Returns siteName, name, handle, area, updated and, when Civil 3D didn't take the new name, a warning. Throws
  /// CIVIL3D.INVALID_INPUT when none of the four is given and CIVIL3D.OBJECT_NOT_FOUND for an unknown site, parcel or
  /// style.</summary>
  public static Task<object?> EditParcelAsync(JsonObject? parameters)
  {
    var siteName = PluginRuntime.GetRequiredString(parameters, "siteName");
    var parcelName = PluginRuntime.GetRequiredString(parameters, "parcelName");
    var newName = PluginRuntime.GetOptionalString(parameters, "newName");
    var style = PluginRuntime.GetOptionalString(parameters, "style");
    var areaLabelStyle = PluginRuntime.GetOptionalString(parameters, "areaLabelStyle");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    if (new[] { newName, style, areaLabelStyle, description }.All(string.IsNullOrWhiteSpace))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "Nothing to change: give newName, style, areaLabelStyle or description.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var site = FindSiteByName(civilDoc, transaction, siteName);
      var parcel = FindParcelByName(site, transaction, parcelName, OpenMode.ForWrite);

      if (!string.IsNullOrWhiteSpace(newName)) CivilObjectUtils.TrySetName(parcel, newName);
      if (!string.IsNullOrWhiteSpace(style)) ApplyStyleToParcel(parcel, style, civilDoc, transaction);
      if (!string.IsNullOrWhiteSpace(areaLabelStyle)) ApplyLabelStyleToParcel(parcel, areaLabelStyle, civilDoc, transaction);
      if (!string.IsNullOrWhiteSpace(description))
      {
        parcel.Description = description;
      }

      return new Dictionary<string, object?>
      {
        ["siteName"] = siteName,
        ["name"] = parcel.Name,
        ["handle"] = CivilObjectUtils.GetHandle(parcel),
        ["area"] = parcel.Area,
        ["updated"] = true,
        ["warning"] = string.IsNullOrWhiteSpace(newName) || string.Equals(parcel.Name, newName, StringComparison.Ordinal)
          ? null : $"Civil 3D didn't take the name '{newName}': the parcel is still '{parcel.Name}'.",
      };
    });
  }

  // -------------------------------------------------------------------------
  // adjustParcelLotLine
  // -------------------------------------------------------------------------

  /// <summary>
  /// adjustParcelLotLine (changes the drawing, one undo step): slides the straight lot line that <c>parcelName</c> in
  /// <c>siteName</c> (both required) shares with one other lot, staying parallel, until the lot has <c>targetAreaSqFt</c>
  /// (required, square feet, also in a drawing in meters) within <c>tolerance</c> (square feet, default 1). The other lot
  /// gives or takes the difference. With <c>pivot</c> {x, y}, at or near one of the line's ends, the line swings around that
  /// end instead. <c>lotLineHandle</c> says which line; without it the lot must have only one such line.
  /// The ends follow the lots' other lines (LotLineMath). There is no call for this in .NET or COM, but a lot line has
  /// grips, and moving them resizes the lots and keeps their names (seen live 2026-12-29). Lots made one at a time each have
  /// their own copy of the line: one stays (the one with labels) and slides, the others are deleted, and the answer says so
  /// (duplicateLinesRemoved). Civil 3D's area is checked,
  /// and anything but the two lots changing as planned takes it all back. Returns both lots' areas before and after, in
  /// the drawing's square units, and how far the line moved (degrees when it swung).
  /// </summary>
  public static Task<object?> AdjustParcelLotLineAsync(JsonObject? parameters)
  {
    var siteName = PluginRuntime.GetRequiredString(parameters, "siteName");
    var parcelName = PluginRuntime.GetRequiredString(parameters, "parcelName");
    var targetSqFt = PluginRuntime.GetRequiredDouble(parameters, "targetAreaSqFt");
    var lineHandle = PluginRuntime.GetOptionalString(parameters, "lotLineHandle")?.Trim();
    var toleranceSqFt = PluginRuntime.GetOptionalDouble(parameters, "tolerance") ?? 1.0;
    LotLineMath.Spot? pivot = PluginRuntime.GetParameter(parameters, "pivot") is JsonObject at
      ? new(PluginRuntime.GetRequiredDouble(at, "x"), PluginRuntime.GetRequiredDouble(at, "y")) : null;
    if (!(targetSqFt > 0) || !(toleranceSqFt > 0))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "targetAreaSqFt and tolerance must be above 0.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var site = FindSiteByName(civilDoc, transaction, siteName);
      var lot = FindParcelByName(site, transaction, parcelName, OpenMode.ForRead);
      var linearUnits = CivilObjectUtils.LinearUnits(database);
      var sqFtPerUnit = DesignMath.ConvertArea(1, linearUnits, "sqft");
      var (target, tolerance) = (targetSqFt / sqFtPerUnit, toleranceSqFt / sqFtPerUnit);

      var lots = EnumerateParcelIds(site, transaction).ToDictionary(id => id, id => BoundaryPieces((Parcel)transaction.GetObject(id, OpenMode.ForRead)));
      var shared = SharedLines(database, transaction, lots, lot.ObjectId);
      if (!string.IsNullOrEmpty(lineHandle)) shared = shared.Where(one => one.Copies.Any(copy => string.Equals(copy.Handle.ToString(), lineHandle, StringComparison.OrdinalIgnoreCase))).ToList();
      string Named(ObjectId id) => ((Parcel)transaction.GetObject(id, OpenMode.ForRead)).Name;
      if (shared.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          (string.IsNullOrEmpty(lineHandle) ? $"'{lot.Name}' has no lot line that can slide" : $"Lot line {lineHandle} can't slide for '{lot.Name}'")
          + ": it has to be one straight lot line that is the whole boundary between this lot and one other. Nothing was changed.");
      }

      if (shared.Count > 1)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{lot.Name}' has {shared.Count} lot lines that can slide. Ask the user which one, then send its lotLineHandle: "
          + string.Join("; ", shared.Select(one => $"{one.Copies[0].Handle} (shared with '{Named(one.Neighbor)}', {one.From.To(one.To):0.##} long)")) + ". Nothing was changed.");
      }

      var (copies, neighborId, from, to) = shared[0];
      if (pivot is { } around)
      {
        // The end meant has to be clearly the nearer one.
        if (Math.Min(from.To(around), to.To(around)) > from.To(to) / 4)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"pivot must be at one end of the lot line, {from.X:0.###},{from.Y:0.###} or {to.X:0.###},{to.Y:0.###}. Nothing was changed.");
        }

        // The end that stays put comes first.
        if (to.To(around) < from.To(around)) (from, to) = (to, from);
      }

      var neighbor = (Parcel)transaction.GetObject(neighborId, OpenMode.ForRead);
      var (lotBefore, neighborBefore, count) = (lot.Area, neighbor.Area, lots.Count);
      var (lotName, neighborName, moved, removed) = (lot.Name, neighbor.Name, 0.0, 0);
      if (Math.Abs(target - lotBefore) > tolerance)
      {
        foreach (var line in copies)
        {
          CivilObjectUtils.RequireEditable(line, transaction);
          line.UpgradeOpen();
        }

        if (copies.Count > 1)
        {
          // Moved one after the other, the strip between the copies is a lot of its own for a moment, and joining it back
          // can cost the neighbor its name and labels (seen live, moving left). One copy bounds both lots just as well.
          var labeled = Labeled(database, transaction, copies);
          if (labeled.Count > 1)
          {
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
              $"{copies.Count} lot lines lie on each other between '{lotName}' and '{neighborName}', and more than one has labels ({string.Join(", ", labeled.Select(line => line.Handle))}). They can't slide together: ask the user which one to delete. Nothing was changed.");
          }

          var kept = labeled.Count == 1 ? labeled[0] : copies[0];
          foreach (var line in copies.Where(line => line != kept)) line.Erase();
          removed = copies.Count - 1;
          copies = new List<ParcelSegment> { kept };
        }

        // Planned from the lots' lines, then checked against Civil 3D's own area: curves need a second, tiny slide.
        for (var pass = 0; pass < 6 && Math.Abs(target - lot.Area) > Math.Min(tolerance, target * 1e-7); pass++)
        {
          var slid = pivot == null
            ? LotLineMath.Slide(BoundaryPieces(lot), BoundaryPieces(neighbor), from, to, target - lot.Area, SameSpot)
            : LotLineMath.Swing(BoundaryPieces(lot), BoundaryPieces(neighbor), from, to, target - lot.Area, SameSpot);
          if (slid is not { Reached: true })
          {
            var most = slid == null ? null : $" The area it can reach that way is about {(lot.Area + Math.Sign(target - lot.Area) * slid.Gained) * sqFtPerUnit:N0} sq ft.";
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
              $"'{lot.Name}' can't get to {targetSqFt:N0} sq ft by {(pivot == null ? "sliding" : "swinging")} this line: its ends run out of lot line to follow, or it meets another one.{most} Nothing was changed.");
          }

          foreach (var line in copies)
          {
            if (pivot == null) MoveEnd(line, from, slid.Start);
            MoveEnd(line, to, slid.End);
          }

          (from, to, moved) = (slid.Start, slid.End, moved + slid.Distance * Math.Sign(target - lotBefore));
          if (lot.IsErased || neighbor.IsErased) break;
        }

        var whole = lotBefore + neighborBefore;
        if (lot.IsErased || neighbor.IsErased || EnumerateParcelIds(site, transaction).Count() != count
            || lot.Name != lotName || neighbor.Name != neighborName
            || Math.Abs(lot.Area - target) > tolerance || Math.Abs(lot.Area + neighbor.Area - whole) > Math.Max(tolerance, whole * 1e-6))
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
            $"Civil 3D didn't resize the two lots as planned, so the line was put back and nothing was changed. Use Parcel Layout Tools ({(pivot == null ? "Slide Line" : "Swing Line")}) for '{lotName}'.");
        }

        PostCommitVerification.ExpectNumber<Parcel>(lot.ObjectId, $"area of '{lotName}'", target, parcel => parcel.Area, tolerance);
        PostCommitVerification.ExpectNumber<Parcel>(neighborId, $"area of '{neighborName}'", whole - target, parcel => parcel.Area, tolerance * 2);
      }
      else
      {
        // So an undo of "the last change" doesn't count this one.
        CivilExecution.MarkRunKeptNothing();
      }

      return new Dictionary<string, object?>
      {
        ["siteName"] = site.Name,
        ["parcelName"] = lotName,
        ["adjusted"] = moved != 0,
        ["areaUnits"] = DesignMath.NativeAreaUnit(linearUnits),
        ["targetArea"] = target,
        ["previousArea"] = lotBefore,
        ["area"] = lot.Area,
        ["neighbor"] = new Dictionary<string, object?> { ["name"] = neighborName, ["previousArea"] = neighborBefore, ["area"] = neighbor.Area },
        ["lotLine"] = new Dictionary<string, object?>
        {
          ["handle"] = copies[0].Handle.ToString(),
          ["moved"] = pivot == null ? Math.Abs(moved) : null,
          ["swungDegrees"] = pivot == null ? null : Math.Abs(moved) * 180 / Math.PI,
          ["start"] = new Dictionary<string, object?> { ["x"] = from.X, ["y"] = from.Y },
          ["end"] = new Dictionary<string, object?> { ["x"] = to.X, ["y"] = to.Y },
        },
        ["duplicateLinesRemoved"] = removed > 0 ? removed : null,
        ["note"] = moved == 0 ? "The lot already has this area, within the tolerance: nothing was changed."
          : removed > 0 ? "Another lot line lay exactly on this one (lots drawn separately each have their own). It was deleted: one line bounds both lots. Tell the user."
          : null,
      };
    });
  }

  /// <summary>How close two lot corners must be to be the same one (drawing units).</summary>
  private const double SameSpot = 1e-4;

  /// <summary>The straight lot lines that are the whole boundary between the lot and exactly one other, with that other.
  /// Lines lying on each other are one line with several copies.</summary>
  private static List<(List<ParcelSegment> Copies, ObjectId Neighbor, LotLineMath.Spot From, LotLineMath.Spot To)> SharedLines(
    Database database, Transaction transaction, Dictionary<ObjectId, List<LotLineMath.Piece>> lots, ObjectId lot)
  {
    var found = new List<(List<ParcelSegment> Copies, ObjectId Neighbor, LotLineMath.Spot From, LotLineMath.Spot To)>();
    var lineClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(ParcelSegment));
    foreach (ObjectId id in (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead))
    {
      if (!id.ObjectClass.IsDerivedFrom(lineClass)) continue;
      var line = (ParcelSegment)transaction.GetObject(id, OpenMode.ForRead);
      if (BoundaryPieces(line) is not [{ IsStraight: true } only]) continue;
      if (!lots[lot].Any(piece => LotLineMath.IsLine(piece, only.Start, only.End, SameSpot))) continue;
      var others = lots.Where(other => other.Key != lot && other.Value.Any(piece => LotLineMath.IsLine(piece, only.Start, only.End, SameSpot))).ToList();
      if (others.Count != 1) continue;
      var same = found.FirstOrDefault(one => LotLineMath.IsLine(only, one.From, one.To, SameSpot));
      if (same.Copies != null) same.Copies.Add(line);
      else found.Add((new List<ParcelSegment> { line }, others[0].Key, only.Start, only.End));
    }

    return found;
  }

  /// <summary>Which of the lines have a label.</summary>
  private static List<ParcelSegment> Labeled(Database database, Transaction transaction, List<ParcelSegment> lines)
  {
    var labelClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Label));
    var owners = ((BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead)).Cast<ObjectId>()
      .Where(id => id.ObjectClass.IsDerivedFrom(labelClass)).Select(id => ((Label)transaction.GetObject(id, OpenMode.ForRead)).FeatureId).ToHashSet();
    return lines.Where(line => owners.Contains(line.ObjectId)).ToList();
  }

  /// <summary>The lines and arcs of a lot's boundary, or of a lot line, one per parameter.</summary>
  private static List<LotLineMath.Piece> BoundaryPieces(Curve curve)
  {
    var pieces = new List<LotLineMath.Piece>();
    LotLineMath.Spot At(double parameter)
    {
      var point = curve.GetPointAtParameter(Math.Min(parameter, curve.EndParam));
      return new(point.X, point.Y);
    }

    try
    {
      for (var parameter = curve.StartParam; parameter < curve.EndParam - 1.0e-9; parameter += 1)
      {
        var piece = new LotLineMath.Piece(At(parameter), At(parameter + 0.5), At(parameter + 1));
        if (piece.Chord > SameSpot) pieces.Add(piece);
      }
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      // A boundary that can't be walked shares no line, so its lot is left alone.
      pieces.Clear();
    }

    return pieces;
  }

  /// <summary>Moves the grip at one end of a lot line; the lots on both sides follow.</summary>
  private static void MoveEnd(ParcelSegment line, LotLineMath.Spot from, LotLineMath.Spot to)
  {
    var grips = new Point3dCollection();
    line.GetGripPoints(grips, new IntegerCollection(), new IntegerCollection());
    var nearest = Enumerable.Range(0, grips.Count).MinBy(index => new LotLineMath.Spot(grips[index].X, grips[index].Y).To(from));
    line.MoveGripPointsAt(new IntegerCollection { nearest }, new Vector3d(to.X - grips[nearest].X, to.Y - grips[nearest].Y, 0));
  }

  // -------------------------------------------------------------------------
  // reportParcels
  // -------------------------------------------------------------------------

  /// <summary>
  /// reportParcels (read-only on the drawing): the parcels of <c>siteName</c> (required), optionally only those in
  /// <c>parcelNames</c>, with area in <c>units</c> (sqft, acres, sqm, ha, converted from the drawing's own square
  /// units by DesignMath.ConvertArea; left out, the drawing's own: sqft in feet, sqm in meters), perimeter, style and,
  /// with <c>includeCoordinates</c>, the boundary vertices. With <c>outputPath</c> it also writes a .csv (name, area,
  /// units, perimeter, style, plus the vertices as "x y;x y;..." with <c>includeCoordinates</c>; RFC 4180 quoting)
  /// through FileBoundary, refusing to replace a file unless <c>overwrite</c> is true. Returns siteName, parcelCount,
  /// parcels and the written outputPath. Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown site, CIVIL3D.INVALID_INPUT for
  /// an unknown <c>units</c> or a conversion in a drawing in neither feet nor meters, and FileBoundary's errors for
  /// the path.
  /// </summary>
  public static Task<object?> ReportParcelsAsync(JsonObject? parameters)
  {
    var siteName = PluginRuntime.GetRequiredString(parameters, "siteName");
    var parcelNamesNode = PluginRuntime.GetParameter(parameters, "parcelNames") as JsonArray;
    var outputPath = PluginRuntime.GetOptionalString(parameters, "outputPath");
    var includeCoordinates = PluginRuntime.GetOptionalBool(parameters, "includeCoordinates") ?? false;
    var requestedUnits = PluginRuntime.GetOptionalString(parameters, "units");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;

    var filterNames = QuantityCommands.RequestedNames(parameters, "parcelNames");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var site = FindSiteByName(civilDoc, transaction, siteName);
      var rows = new List<Dictionary<string, object?>>();
      var linearUnits = CivilObjectUtils.LinearUnits(database);
      var units = requestedUnits ?? DesignMath.NativeAreaUnit(linearUnits);

      foreach (ObjectId pid in EnumerateParcelIds(site, transaction))
      {
        var parcel = CivilObjectUtils.GetRequiredObject<Parcel>(transaction, pid, OpenMode.ForRead);
        if (filterNames != null && !filterNames.Contains(parcel.Name)) continue;

        var areaInUnits = requestedUnits == null ? parcel.Area : DesignMath.ConvertArea(parcel.Area, linearUnits, units);

        var row = new Dictionary<string, object?>
        {
          ["name"] = parcel.Name,
          ["handle"] = CivilObjectUtils.GetHandle(parcel),
          ["area"] = areaInUnits,
          ["areaUnits"] = units,
          ["perimeter"] = GetParcelPerimeter(parcel),
          ["style"] = CivilObjectUtils.GetStringProperty(
            parcel.StyleId.IsNull ? null : transaction.GetObject(parcel.StyleId, OpenMode.ForRead), "Name"),
        };

        if (includeCoordinates)
        {
          row["vertices"] = ParcelVertices(parcel)
            .Select(point => new Dictionary<string, object?> { ["x"] = point.X, ["y"] = point.Y })
            .ToList();
        }

        rows.Add(row);
      }

      // Before the file is written: a misspelt name wrote a CSV with only its header and called it a success.
      var notFound = QuantityCommands.NamesNotFound(filterNames, rows, $"parcel in site '{siteName}'");

      if (!string.IsNullOrWhiteSpace(outputPath))
      {
        outputPath = WriteCsv(outputPath, rows, includeCoordinates, overwrite);
      }

      return new Dictionary<string, object?>
      {
        ["siteName"] = siteName,
        ["parcelCount"] = rows.Count,
        ["parcels"] = rows,
        ["notFound"] = notFound,
        ["outputPath"] = outputPath,
      };
    });
  }

  // -------------------------------------------------------------------------
  // Helpers
  // -------------------------------------------------------------------------

  /// <summary>The site named <paramref name="siteName"/> (ignoring case), open for read; CIVIL3D.OBJECT_NOT_FOUND
  /// otherwise.</summary>
  private static Site FindSiteByName(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction, string siteName)
  {
    foreach (ObjectId sid in EnumerateSiteIds(civilDoc))
    {
      var site = CivilObjectUtils.GetRequiredObject<Site>(transaction, sid, OpenMode.ForRead);
      if (string.Equals(site.Name, siteName, StringComparison.OrdinalIgnoreCase)) return site;
    }
    throw LookupUtils.NotFound("Site", siteName, LookupUtils.NamesOf(transaction, EnumerateSiteIds(civilDoc)), "in this drawing (create_site makes a new one)");
  }

  /// <summary>The parcel named <paramref name="parcelName"/> (ignoring case) in the site, opened in
  /// <paramref name="mode"/>; CIVIL3D.OBJECT_NOT_FOUND otherwise.</summary>
  private static Parcel FindParcelByName(Site site, Transaction transaction, string parcelName, OpenMode mode)
  {
    foreach (ObjectId pid in EnumerateParcelIds(site, transaction))
    {
      // 2026-12-03 review: search with each parcel open for read, upgrade only the match (was: every parcel for write).
      var parcel = CivilObjectUtils.GetRequiredObject<Parcel>(transaction, pid, OpenMode.ForRead);
      if (string.Equals(parcel.Name, parcelName, StringComparison.OrdinalIgnoreCase))
      {
        if (mode == OpenMode.ForWrite) parcel.UpgradeOpen();
        return parcel;
      }
    }
    throw LookupUtils.NotFound("Parcel", parcelName, LookupUtils.NamesOf(transaction, EnumerateParcelIds(site, transaction)), $"in site '{site.Name}'");
  }

  /// <summary>A parcel's corners. The parcel itself is the boundary curve (Civil 3D 2027 has no BaseCurve or
  /// Perimeter, which the earlier late-bound reads looked for, so corners and perimeters were always empty), with one
  /// parameter per segment; the closing point is left out. Arc segments give only their end points.</summary>
  private static List<Point2d> ParcelVertices(Parcel parcel)
  {
    var points = new List<Point2d>();
    try
    {
      for (var parameter = parcel.StartParam; parameter < parcel.EndParam - 1.0e-9; parameter += 1)
      {
        var point = parcel.GetPointAtParameter(parameter);
        points.Add(new Point2d(point.X, point.Y));
      }
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      // A parcel whose boundary can't be walked gives no corners rather than failing the whole answer.
    }

    return points;
  }

  /// <summary>Sets the parcel's style by name (LookupUtils; CIVIL3D.OBJECT_NOT_FOUND for an unknown style).</summary>
  private static void ApplyStyleToParcel(Parcel parcel, string styleName,
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction)
  {
    parcel.StyleId = LookupUtils.GetParcelStyleId(civilDoc, transaction, styleName);
  }

  /// <summary>Sets the parcel's area label style by name (LookupUtils; CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// style).</summary>
  private static void ApplyLabelStyleToParcel(Parcel parcel, string labelStyleName,
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction)
  {
    parcel.AreaSelectionLabelStyleId = LookupUtils.GetParcelAreaLabelStyleId(civilDoc, transaction, labelStyleName);
  }

  private static IEnumerable<ObjectId> EnumerateSiteIds(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc)
  {
    foreach (ObjectId objectId in civilDoc.GetSiteIds())
    {
      if (objectId != ObjectId.Null)
        yield return objectId;
    }
  }

  /// <summary>The site's parcel ids (Site.GetParcelIds). The guesses at other members that followed it are gone: Civil 3D
  /// 2027, the only version this runs in, has none of them.</summary>
  private static IEnumerable<ObjectId> EnumerateParcelIds(Site site, Transaction transaction) =>
    site.GetParcelIds().Cast<ObjectId>().Where(objectId => objectId != ObjectId.Null).Distinct();

  /// <summary>The parcel's perimeter: the length of its boundary curve (the parcel itself), arcs included. Civil 3D
  /// 2027 has no Perimeter property, so the old read was always null. Null when the curve can't be measured.</summary>
  internal static double? GetParcelPerimeter(Parcel parcel)
  {
    try
    {
      var length = parcel.GetDistanceAtParameter(parcel.EndParam) - parcel.GetDistanceAtParameter(parcel.StartParam);
      return length > 0 && double.IsFinite(length) ? length : null;
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      return null;
    }
  }

  private static int GetParcelNumber(Parcel parcel)
  {
    return parcel.Number;
  }

  /// <summary>Writes the report rows as UTF-8 CSV through FileBoundary.WriteAllTextAtomic (.csv only, export roots,
  /// no overwrite unless asked) and returns the full path written. Every field is RFC 4180 quoted when it needs it and
  /// numbers use a dot (DesignMath.CsvLine); with <paramref name="includeCoordinates"/> a Vertices column holds the
  /// boundary as "x y;x y;...".</summary>
  private static string WriteCsv(
    string outputPath,
    List<Dictionary<string, object?>> rows,
    bool includeCoordinates,
    bool overwrite)
  {
    var csv = new System.Text.StringBuilder();
    csv.AppendLine(includeCoordinates ? "Name,Area,AreaUnits,Perimeter,Style,Vertices" : "Name,Area,AreaUnits,Perimeter,Style");
    foreach (var row in rows)
    {
      var fields = new List<object?>
      {
        row.GetValueOrDefault("name"), row.GetValueOrDefault("area"),
        row.GetValueOrDefault("areaUnits"), row.GetValueOrDefault("perimeter"),
        row.GetValueOrDefault("style"),
      };
      if (includeCoordinates)
      {
        var vertices = row.GetValueOrDefault("vertices") as IEnumerable<Dictionary<string, object?>> ?? [];
        fields.Add(DesignMath.VertexList(vertices.Select(vertex => ((double)vertex["x"]!, (double)vertex["y"]!))));
      }

      csv.AppendLine(DesignMath.CsvLine(fields));
    }

    return FileBoundary.WriteAllTextAtomic(
      outputPath, csv.ToString(), System.Text.Encoding.UTF8, overwrite, ".csv");
  }
}
