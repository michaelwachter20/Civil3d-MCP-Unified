// Pay-item quantities and a preliminary cost estimate from the drawing: earthwork between two surfaces, pipe network
// lengths and structure counts, priced with the caller's unit prices.
// JSON-RPC methods (CommandDispatcher): exportPayItems, calculateMaterialCostEstimate. Called by
// src/tools/domains/costEstimationDomain.ts (civil3d_cost_estimation).
// Both run in CivilExecution.MeasureAsync: earthwork needs a temporary TIN volume surface, which is created in a
// transaction that is never committed (the drawing keeps nothing; the lock leaves one blank undo step). The CSV is
// written only through FileBoundary.WriteAllTextAtomic (allowed roots, .csv only, no overwrite unless asked). Pipe
// network access is late-bound through CivilObjectUtils. Corridor material quantities come from the corridor's QTO
// material lists (QuantityCommands.CorridorMaterialLists); when there are none the estimate goes on with a note. CSV
// fields are RFC 4180 quoted by DesignMath; lengths and volumes are labelled in the drawing's units (LF/CY or M/M3).
using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using TinVolumeSurface = Autodesk.Civil.DatabaseServices.TinVolumeSurface;

namespace Civil3DMcpPlugin;

/// <summary>
/// Pay item export and construction cost estimation commands.
/// Pulls quantities from Civil 3D (earthwork, corridor layers, pipes, structures)
/// and combines them with user-supplied unit prices to generate cost estimates.
/// </summary>
public static class CostEstimationCommands
{
  // ─── exportPayItems ──────────────────────────────────────────────────────────

  /// <summary>
  /// exportPayItems: writes a quantity CSV to <c>outputPath</c> (required) and returns its lines. Includes earthwork
  /// cut/fill when <c>includeEarthwork</c> (default true) and both <c>baseSurface</c> and <c>designSurface</c> are
  /// given, pipe network lengths (<c>includePipeLengths</c>), structure counts by part family and size
  /// (<c>includeStructureCounts</c>). Optional <c>payItems</c> (<c>{code, description, unit, unitPrice}</c>) add price
  /// columns when a line matches by code (both non-empty) or description and the units agree (a mismatch is skipped
  /// with a note); <c>alignmentName</c> limits nothing (a note says so); <c>overwrite</c> allows replacing the file. With
  /// <c>corridorName</c> and <c>includeCorridorMaterials</c> (default true) each QTO material list of the corridor
  /// (QuantityCommands.CorridorMaterialLists) adds a cut and a fill line; when there is none, or Civil 3D can't compute
  /// one, the estimate goes on without it and <c>notes</c> says why. Lengths are LF in a feet drawing and M in meters,
  /// volumes CY or M3. Doesn't change the drawing; writes one file (RFC 4180 CSV). Throws CIVIL3D.API_ERROR when
  /// volumes are needed and the drawing units aren't feet or meters, CIVIL3D.OBJECT_NOT_FOUND / INVALID_INPUT for the
  /// surfaces or the corridor, and FileBoundary's path errors (e.g. CIVIL3D.PATH_NOT_ALLOWED).
  /// </summary>
  public static Task<object?> ExportPayItemsAsync(JsonObject? parameters)
  {
    var outputPath = PluginRuntime.GetRequiredString(parameters, "outputPath");
    var corridorName = PluginRuntime.GetOptionalString(parameters, "corridorName");
    var baseSurface = PluginRuntime.GetOptionalString(parameters, "baseSurface");
    var designSurface = PluginRuntime.GetOptionalString(parameters, "designSurface");
    var alignmentName = PluginRuntime.GetOptionalString(parameters, "alignmentName");
    var includeEarthwork = PluginRuntime.GetOptionalBool(parameters, "includeEarthwork") ?? true;
    var includeCorridorMaterials = PluginRuntime.GetOptionalBool(parameters, "includeCorridorMaterials") ?? true;
    var includePipeLengths = PluginRuntime.GetOptionalBool(parameters, "includePipeLengths") ?? true;
    var includeStructureCounts = PluginRuntime.GetOptionalBool(parameters, "includeStructureCounts") ?? true;
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;

    // Parse pay items from parameters
    var payItemsNode = parameters?["payItems"] as JsonArray;
    var payItems = ParsePayItems(payItemsNode);

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var quantityLines = new List<Dictionary<string, object?>>();
      var notes = new List<string>();
      AddAlignmentNote(alignmentName, notes);
      if (includeEarthwork) AddOneSurfaceNote(baseSurface, designSurface, notes);
      if (includePipeLengths) AddPressureNetworkNote(civilDoc, notes);

      // Earthwork volumes
      if (includeEarthwork && !string.IsNullOrWhiteSpace(baseSurface) && !string.IsNullOrWhiteSpace(designSurface))
      {
        var (cut, fill, unit) = GetEarthworkVolumes(civilDoc, database, transaction, baseSurface!, designSurface!);
        quantityLines.Add(MakeLine("203.01", "Unclassified Excavation (Cut)", unit, Math.Round(cut, 1), payItems, notes));
        quantityLines.Add(MakeLine("203.02", "Embankment (Fill)", unit, Math.Round(fill, 1), payItems, notes));
      }

      // Civil 3D keeps corridor material totals in the QTO material lists of the sample-line groups, not on the corridor.
      if (includeCorridorMaterials && !string.IsNullOrWhiteSpace(corridorName))
      {
        foreach (var (description, unit, quantity) in CorridorMaterialQuantities(civilDoc, database, transaction, corridorName!, notes))
        {
          quantityLines.Add(MakeLine(string.Empty, description, unit, quantity, payItems, notes));
        }
      }

      // Pipe network lengths
      if (includePipeLengths)
      {
        var lengthUnit = DesignMath.LengthPayUnit(CivilObjectUtils.LinearUnits(database));
        var pipeNetworks = GetAllPipeNetworkLengths(civilDoc, transaction, notes);
        foreach (var (netName, length) in pipeNetworks)
        {
          quantityLines.Add(MakeLine(string.Empty, $"Pipe Network '{netName}' — Total Length", lengthUnit, Math.Round(length, 1), payItems, notes));
        }
      }

      // Structure counts
      if (includeStructureCounts)
      {
        var structureCounts = GetStructureCounts(civilDoc, transaction, notes);
        foreach (var (typeName, count) in structureCounts)
        {
          quantityLines.Add(MakeLine(string.Empty, typeName, "EA", count, payItems, notes));
        }
      }

      // Write CSV
      var csvContent = BuildCsv(quantityLines, payItems.Count > 0);
      var canonicalOutputPath = FileBoundary.WriteAllTextAtomic(
        outputPath, csvContent, Encoding.UTF8, overwrite, ".csv");

      return new Dictionary<string, object?>
      {
        ["outputPath"] = canonicalOutputPath,
        ["lineItemCount"] = quantityLines.Count,
        ["hasPricing"] = payItems.Count > 0,
        ["quantityLines"] = quantityLines,
        ["notes"] = notes,
        ["exported"] = true,
      };
    });
  }

  // ─── calculateMaterialCostEstimate ───────────────────────────────────────────

  /// <summary>
  /// calculateMaterialCostEstimate: prices the drawing's quantities (earthwork when <c>baseSurface</c> and
  /// <c>designSurface</c> are given, every pipe network's length, structure counts) with <c>payItems</c> (required, at
  /// least one with a description), adds <c>mobilizationPercent</c> (default 5) and <c>contingencyPercent</c> (default
  /// 0), and returns line items, totals and the pay items that matched nothing. <c>corridorName</c> adds the cut and
  /// fill of each of the corridor's QTO material lists as in exportPayItems (skipped with a <c>notes</c> entry when
  /// there are none or Civil 3D can't compute them). Lengths are LF in a feet drawing and M in meters. With
  /// <c>outputPath</c> also writes an RFC 4180 CSV (<c>overwrite</c> optional). Doesn't change the drawing. Throws
  /// CIVIL3D.INVALID_INPUT without pay items, CIVIL3D.API_ERROR for volumes in unsupported units, plus surface,
  /// corridor and FileBoundary errors.
  /// </summary>
  public static Task<object?> CalculateMaterialCostEstimateAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetOptionalString(parameters, "corridorName");
    var baseSurface = PluginRuntime.GetOptionalString(parameters, "baseSurface");
    var designSurface = PluginRuntime.GetOptionalString(parameters, "designSurface");
    var alignmentName = PluginRuntime.GetOptionalString(parameters, "alignmentName");
    var contingencyPct = PluginRuntime.GetOptionalDouble(parameters, "contingencyPercent") ?? 0.0;
    var mobilizationPct = PluginRuntime.GetOptionalDouble(parameters, "mobilizationPercent") ?? 5.0;
    var outputPath = PluginRuntime.GetOptionalString(parameters, "outputPath");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;

    var payItemsNode = parameters?["payItems"] as JsonArray;
    var payItems = ParsePayItems(payItemsNode);

    if (payItems.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "At least one pay item with a unit price is required to generate a cost estimate.");
    }

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var lineItems = new List<Dictionary<string, object?>>();
      var matched = new HashSet<PayItem>();
      var notes = new List<string>();
      AddAlignmentNote(alignmentName, notes);
      AddOneSurfaceNote(baseSurface, designSurface, notes);
      AddPressureNetworkNote(civilDoc, notes);
      double subtotal = 0;

      // Earthwork
      if (!string.IsNullOrWhiteSpace(baseSurface) && !string.IsNullOrWhiteSpace(designSurface))
      {
        var (cut, fill, unit) = GetEarthworkVolumes(civilDoc, database, transaction, baseSurface!, designSurface!);
        AddCostLine(lineItems, payItems, matched, "203.01", "Unclassified Excavation (Cut)", unit, Math.Round(cut, 1), notes, ref subtotal);
        AddCostLine(lineItems, payItems, matched, "203.02", "Embankment (Fill)", unit, Math.Round(fill, 1), notes, ref subtotal);
      }

      // Corridor materials, from the QTO material lists (see exportPayItems)
      if (!string.IsNullOrWhiteSpace(corridorName))
      {
        foreach (var (description, unit, quantity) in CorridorMaterialQuantities(civilDoc, database, transaction, corridorName!, notes))
        {
          AddCostLine(lineItems, payItems, matched, string.Empty, description, unit, quantity, notes, ref subtotal);
        }
      }

      // Pipe lengths
      var lengthUnit = DesignMath.LengthPayUnit(CivilObjectUtils.LinearUnits(database));
      var pipeNetworks = GetAllPipeNetworkLengths(civilDoc, transaction, notes);
      foreach (var (netName, length) in pipeNetworks)
      {
        AddCostLine(lineItems, payItems, matched, string.Empty, $"Pipe Network '{netName}'", lengthUnit, Math.Round(length, 1), notes, ref subtotal);
      }

      // Structure counts
      var structs = GetStructureCounts(civilDoc, transaction, notes);
      foreach (var (typeName, count) in structs)
      {
        AddCostLine(lineItems, payItems, matched, string.Empty, typeName, "EA", count, notes, ref subtotal);
      }

      // A quantity no pay item prices adds nothing to the total. It read as unitPrice 0, a real price of nothing, so an
      // estimate missing half its lines looked complete (audit 2026-12-22).
      var unpriced = lineItems.Where(line => line["unitPrice"] == null).Select(line => line["description"]).ToList();
      if (unpriced.Count > 0)
      {
        notes.Add($"{unpriced.Count} of {lineItems.Count} quantities have no matching pay item and are NOT in the total (see unpricedLines).");
      }

      double mobilizationCost = subtotal * mobilizationPct / 100.0;
      double contingencyCost = (subtotal + mobilizationCost) * contingencyPct / 100.0;
      double total = subtotal + mobilizationCost + contingencyCost;

      var result = new Dictionary<string, object?>
      {
        ["lineItems"] = lineItems,
        ["subtotal"] = Math.Round(subtotal, 2),
        ["mobilizationPercent"] = mobilizationPct,
        ["mobilizationCost"] = Math.Round(mobilizationCost, 2),
        ["contingencyPercent"] = contingencyPct,
        ["contingencyCost"] = Math.Round(contingencyCost, 2),
        ["totalEstimatedCost"] = Math.Round(total, 2),
        // Invariant (2026-12-03 review): on a German PC N2 wrote "$1.234,56".
        ["totalFormatted"] = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"${total:N2}"),
        ["unpricedLines"] = unpriced,
        ["unmatchedPayItems"] = payItems.Where(item => !matched.Contains(item)).Select(item => item.Description).ToList(),
        ["notes"] = notes,
        ["note"] = "Estimate is preliminary. Field verification of quantities required for bid documents. "
          + "Pay items are prices: each is matched to a quantity from the drawing by code or description, and one that matches nothing adds nothing.",
      };

      if (!string.IsNullOrWhiteSpace(outputPath))
      {
        var csv = BuildCostCsv(lineItems, subtotal, mobilizationCost, contingencyCost, total);
        result["outputPath"] = FileBoundary.WriteAllTextAtomic(
          outputPath!, csv, Encoding.UTF8, overwrite, ".csv");
        result["exported"] = true;
      }

      return (object?)result;
    });
  }

  // ─── Private helpers ─────────────────────────────────────────────────────────

  private sealed record PayItem(string Code, string Description, string Unit, double UnitPrice);

  /// <summary>
  /// 2026-12-03 review: <c>alignmentName</c> was read and silently ignored, so an estimate "for alignment X" was really
  /// for the whole drawing. It isn't refused (civil3d_orchestrate fills it from the selection), but the answer now
  /// says plainly that it limited nothing.
  /// </summary>
  private static void AddAlignmentNote(string? alignmentName, List<string> notes)
  {
    if (string.IsNullOrWhiteSpace(alignmentName)) return;
    notes.Add($"alignmentName '{alignmentName}' was not applied: quantities are earthwork between the two surfaces, the corridor's material lists and every gravity pipe network and structure in the drawing, not limited to one alignment.");
  }

  /// <summary>Earthwork needs both surfaces; with only one it was left out without a word.</summary>
  private static void AddOneSurfaceNote(string? baseSurface, string? designSurface, List<string> notes)
  {
    if (string.IsNullOrWhiteSpace(baseSurface) == string.IsNullOrWhiteSpace(designSurface)) return;
    notes.Add($"Earthwork was left out: it needs both baseSurface and designSurface, and only {(string.IsNullOrWhiteSpace(baseSurface) ? "designSurface" : "baseSurface")} was given.");
  }

  /// <summary>Only gravity networks are measured; pressure networks in the drawing are named as missing.</summary>
  private static void AddPressureNetworkNote(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, List<string> notes)
  {
    var count = PressureNetworkCommands.GetPressureNetworkIds(civilDoc).Count();
    if (count > 0) notes.Add($"{count} pressure network(s) in the drawing aren't counted here: civil3d_quantity_takeoff action=pressure_network_lengths gives their lengths.");
  }

  /// <summary>The caller's pay items; entries without a description are dropped and a bad unitPrice counts as 0.</summary>
  private static List<PayItem> ParsePayItems(JsonArray? node)
  {
    var items = new List<PayItem>();
    if (node == null) return items;
    foreach (var item in node)
    {
      if (item is not JsonObject obj) continue;
      var code = obj["code"]?.GetValue<string>() ?? string.Empty;
      var desc = obj["description"]?.GetValue<string>() ?? string.Empty;
      var unit = obj["unit"]?.GetValue<string>() ?? string.Empty;
      double price = 0;
      try { price = obj["unitPrice"]?.GetValue<double>() ?? 0; } catch { }
      if (!string.IsNullOrWhiteSpace(desc))
        items.Add(new PayItem(code, desc, unit, price));
    }
    return items;
  }

  /// <summary>
  /// A quantity line for exportPayItems, priced when a pay item matches its code (both non-empty) or exact description
  /// and its unit (<see cref="FindMatch"/>).
  /// </summary>
  private static Dictionary<string, object?> MakeLine(string code, string description, string unit, double quantity, List<PayItem> payItems, List<string> notes)
  {
    // 2026-12-03 review: a pay item with code "" used to match every line with no code (every pipe network and
    // structure line), so its price was applied to all of them; codes now match only when both are given.
    var match = FindMatch(payItems, code, description, unit, notes, p => string.Equals(p.Description, description, StringComparison.OrdinalIgnoreCase));
    return new Dictionary<string, object?>
    {
      ["payItemCode"] = !string.IsNullOrEmpty(code) ? code : (match?.Code ?? string.Empty),
      ["description"] = description,
      ["unit"] = unit,
      ["quantity"] = quantity,
      ["unitPrice"] = match?.UnitPrice,
      ["totalCost"] = match != null ? Math.Round(match.UnitPrice * quantity, 2) : (object?)null,
    };
  }

  /// <summary>
  /// Adds a priced line for the estimate: matched by code, or by either description containing the other. Adds the
  /// line total to <paramref name="subtotal"/> and records the pay item as matched.
  /// </summary>
  private static void AddCostLine(List<Dictionary<string, object?>> lineItems, List<PayItem> payItems, HashSet<PayItem> matched,
    string code, string description, string unit, double quantity, List<string> notes, ref double subtotal)
  {
    // A line with no code matches on its description alone: two empty codes aren't a match.
    var match = FindMatch(payItems, code, description, unit, notes, p =>
      description.IndexOf(p.Description, StringComparison.OrdinalIgnoreCase) >= 0
      || p.Description.IndexOf(description, StringComparison.OrdinalIgnoreCase) >= 0);

    var lineTotal = match != null ? match.UnitPrice * quantity : 0;
    subtotal += lineTotal;
    if (match != null) matched.Add(match);

    lineItems.Add(new Dictionary<string, object?>
    {
      ["payItemCode"] = !string.IsNullOrEmpty(code) ? code : (match?.Code ?? string.Empty),
      ["description"] = description,
      ["unit"] = unit,
      ["quantity"] = quantity,
      ["unitPrice"] = match?.UnitPrice,
      ["lineTotal"] = match != null ? Math.Round(lineTotal, 2) : (object?)null,
    });
  }

  /// <summary>
  /// The first pay item that matches a drawing line by code (only when both codes are non-empty) or by
  /// <paramref name="describes"/>, and whose unit agrees with the line's (a pay item with no unit agrees with any).
  /// 2026-12-03 review: a price per CY was applied to a quantity in M3, or per LF to EA; a pay item that matches but is
  /// in another unit is now skipped with a note instead.
  /// </summary>
  private static PayItem? FindMatch(List<PayItem> payItems, string code, string description, string unit, List<string> notes, Func<PayItem, bool> describes)
  {
    var candidates = payItems.Where(p =>
      (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(p.Code) && string.Equals(p.Code.Trim(), code.Trim(), StringComparison.OrdinalIgnoreCase))
      || describes(p)).ToList();
    var match = candidates.FirstOrDefault(p => string.IsNullOrWhiteSpace(p.Unit) || NormalizedUnit(p.Unit) == NormalizedUnit(unit));
    if (match == null && candidates.Count > 0)
    {
      var other = candidates[0];
      notes.Add($"Pay item '{other.Description}' ({other.Unit}) matched '{description}' but the drawing gives that quantity in {unit}, so it wasn't priced: give the pay item in {unit}.");
    }

    return match;
  }

  /// <summary>A pay-item unit in one spelling, so "ea", "EACH" and "EA" agree, as do "LF", "FT" and "L.F.".</summary>
  private static string NormalizedUnit(string unit)
  {
    var key = unit.Trim().ToUpperInvariant().Replace(".", string.Empty).Replace(" ", string.Empty);
    return key switch
    {
      "EACH" or "EA" => "EA",
      "LF" or "FT" or "LFT" or "LINFT" => "LF",
      "M" or "LM" or "LINM" => "M",
      "CY" or "CUYD" or "YD3" => "CY",
      "M3" or "CUM" => "M3",
      _ => key,
    };
  }

  /// <summary>
  /// Unadjusted cut and fill between two named surfaces from a temporary TIN volume surface (only valid inside
  /// MeasureAsync's uncommitted transaction): M3 in a meters drawing, CY (cubic feet / 27) in a feet or survey-feet
  /// drawing. CIVIL3D.API_ERROR for other units; surface lookups and RequireDifferentSurfaces throw their own codes.
  /// </summary>
  private static (double Cut, double Fill, string Unit) GetEarthworkVolumes(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database, Transaction transaction, string baseSurface, string designSurface)
  {
    var baseSurf = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, baseSurface, OpenMode.ForRead);
    var desSurf = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, designSurface, OpenMode.ForRead);
    CivilObjectUtils.RequireDifferentSurfaces(baseSurf, desSurf);
    var temporaryName = $"MCP_TMP_COST_VOLUME_{Guid.NewGuid():N}";
    var volumeSurfaceId = TinVolumeSurface.Create(temporaryName, baseSurf.ObjectId, desSurf.ObjectId);
    var volumeSurface = CivilObjectUtils.GetRequiredObject<TinVolumeSurface>(transaction, volumeSurfaceId, OpenMode.ForRead);
    var properties = volumeSurface.GetVolumeProperties();
    var (factor, unit) = PayVolumeUnit(database);
    return (properties.UnadjustedCutVolume * factor, properties.UnadjustedFillVolume * factor, unit);
  }

  /// <summary>How a volume in the drawing's cubic units becomes a pay quantity: M3 as is in a meters drawing, CY (cubic
  /// feet / 27) in a feet or survey-feet drawing. CIVIL3D.API_ERROR for other units.</summary>
  private static (double Factor, string Unit) PayVolumeUnit(Database database)
  {
    return CivilObjectUtils.LinearUnits(database) switch
    {
      "meters" => (1.0, "M3"),
      "feet" => (1.0 / 27.0, "CY"),
      _ => throw new JsonRpcDispatchException(
        "CIVIL3D.API_ERROR",
        $"Cannot convert drawing units '{CivilObjectUtils.UnitsName(database)}' to cubic yards or cubic meters for cost estimation."),
    };
  }

  /// <summary>
  /// Pay quantities from corridor <paramref name="corridorName"/>'s QTO material lists (QuantityCommands
  /// .CorridorMaterialLists): a cut and a fill line per list, in CY or M3. Never fails the estimate for what Civil 3D
  /// can't give: no material list, or a list it can't compute, adds a line to <paramref name="notes"/> instead. An
  /// unknown corridor is still CIVIL3D.OBJECT_NOT_FOUND (a wrong name should be fixed, not skipped).
  /// </summary>
  private static List<(string Description, string Unit, double Quantity)> CorridorMaterialQuantities(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database, Transaction transaction, string corridorName, List<string> notes)
  {
    var lines = new List<(string, string, double)>();
    var lists = QuantityCommands.CorridorMaterialLists(civilDoc, transaction, corridorName, withVolumes: true);
    if (lists.Count == 0)
    {
      notes.Add(QuantityCommands.NoMaterialListNote(corridorName) + " Corridor materials were left out of this estimate.");
      return lines;
    }

    var (factor, unit) = PayVolumeUnit(database);
    foreach (var list in lists)
    {
      if (list.Error != null || list.CutVolume is null || list.FillVolume is null)
      {
        notes.Add($"Material list '{list.MaterialList}' ({list.SampleLineGroup}) was left out: {list.Error ?? "it has no sample-line results"}");
        continue;
      }

      lines.Add(($"Corridor '{corridorName}' {list.MaterialList} — Cut", unit, Math.Round(list.CutVolume.Value * factor, 1)));
      lines.Add(($"Corridor '{corridorName}' {list.MaterialList} — Fill", unit, Math.Round(list.FillVolume.Value * factor, 1)));
    }

    return lines;
  }

  /// <summary>
  /// Total pipe length (3D, else 2D, else Length) per gravity pipe network, in drawing units, read late-bound; networks
  /// with no length are left out. A network that can't be read, or a pipe with no readable length, is named in
  /// <paramref name="notes"/>: skipping it silently made the estimate too low.
  /// </summary>
  private static List<(string NetworkName, double Length)> GetAllPipeNetworkLengths(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, List<string> notes)
  {
    var results = new List<(string, double)>();
    foreach (ObjectId id in civilDoc.GetPipeNetworkIds())
    {
      if (id == ObjectId.Null) continue;
      var networkName = "Unknown";
      try
      {
        var network = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Network>(transaction, id, OpenMode.ForRead);
        networkName = network.Name;
        double totalLength = 0;
        var unread = 0;
        foreach (ObjectId pipeId in network.GetPipeIds())
        {
          if (pipeId == ObjectId.Null) continue;
          var pipe = CivilObjectUtils.GetRequiredObject<DBObject>(transaction, pipeId, OpenMode.ForRead);
          var length = CivilObjectUtils.GetPropertyValue<double?>(pipe, "Length3D")
                    ?? CivilObjectUtils.GetPropertyValue<double?>(pipe, "Length2D")
                    ?? CivilObjectUtils.GetPropertyValue<double?>(pipe, "Length");
          if (length is { } value) totalLength += value;
          else unread++;
        }

        if (unread > 0) notes.Add($"Pipe network '{networkName}': {unread} pipe(s) have no readable length and aren't in its total.");
        if (totalLength > 0) results.Add((networkName, totalLength));
      }
      catch (Exception exception) when (exception is not OperationCanceledException)
      {
        notes.Add($"Pipe network '{networkName}' couldn't be read ({exception.Message}), so its pipes aren't counted.");
      }
    }

    return results;
  }

  /// <summary>
  /// Structure counts across all pipe networks by part family and size (else description), read late-bound. A network
  /// whose structures can't all be read is named in <paramref name="notes"/>. 2026-12-03 review: grouping by PartType put
  /// every manhole of every size in one line, which a pay item can't price.
  /// </summary>
  private static List<(string TypeName, double Count)> GetStructureCounts(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, List<string> notes)
  {
    var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (ObjectId netId in civilDoc.GetPipeNetworkIds())
    {
      if (netId == ObjectId.Null) continue;
      var networkName = "Unknown";
      try
      {
        var network = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Network>(transaction, netId, OpenMode.ForRead);
        networkName = network.Name;
        foreach (ObjectId sId in network.GetStructureIds())
        {
          if (sId.IsNull || sId.IsErased) continue;
          if (transaction.GetObject(sId, OpenMode.ForRead, false) is not DBObject structure) continue;
          var family = CivilObjectUtils.GetStringProperty(structure, "PartFamilyName");
          var size = CivilObjectUtils.GetStringProperty(structure, "PartSizeName");
          var typeName = !string.IsNullOrWhiteSpace(size) && !string.IsNullOrWhiteSpace(family) && !size.Contains(family, StringComparison.OrdinalIgnoreCase)
                      ? $"{family} — {size}"
                      : !string.IsNullOrWhiteSpace(size) ? size
                      : !string.IsNullOrWhiteSpace(family) ? family
                      : CivilObjectUtils.GetStringProperty(structure, "PartDescription") ?? "Structure";
          counts[typeName] = counts.GetValueOrDefault(typeName) + 1;
        }
      }
      catch (Exception exception) when (exception is not OperationCanceledException)
      {
        notes.Add($"Structures of pipe network '{networkName}' couldn't all be read ({exception.Message}), so the structure counts are too low.");
      }
    }

    return counts.Select(kv => ($"{kv.Key} (Structure)", (double)kv.Value)).ToList();
  }

  /// <summary>The pay-item CSV text, with price columns only when pay items were given. Every field is RFC 4180 quoted
  /// when it needs it and numbers use a dot (DesignMath.CsvLine).</summary>
  private static string BuildCsv(List<Dictionary<string, object?>> lines, bool hasPricing)
  {
    var sb = new StringBuilder();
    sb.AppendLine(hasPricing
      ? "Pay Item Code,Description,Unit,Quantity,Unit Price,Total Cost"
      : "Pay Item Code,Description,Unit,Quantity");

    foreach (var line in lines)
    {
      sb.AppendLine(hasPricing
        ? DesignMath.CsvLine([line["payItemCode"], line["description"], line["unit"], line["quantity"], line["unitPrice"], line["totalCost"]])
        : DesignMath.CsvLine([line["payItemCode"], line["description"], line["unit"], line["quantity"]]));
    }
    return sb.ToString();
  }

  /// <summary>The cost-estimate CSV text: line items, then subtotal, mobilization, contingency and total rows, quoted
  /// and formatted like <see cref="BuildCsv"/>.</summary>
  private static string BuildCostCsv(List<Dictionary<string, object?>> lineItems, double subtotal, double mob, double contingency, double total)
  {
    var sb = new StringBuilder();
    sb.AppendLine("Pay Item Code,Description,Unit,Quantity,Unit Price,Line Total");
    foreach (var item in lineItems)
      sb.AppendLine(DesignMath.CsvLine([item["payItemCode"], item["description"], item["unit"], item["quantity"], item["unitPrice"], item["lineTotal"]]));
    sb.AppendLine();
    sb.AppendLine(DesignMath.CsvLine([null, null, null, null, "Subtotal", Math.Round(subtotal, 2)]));
    sb.AppendLine(DesignMath.CsvLine([null, null, null, null, "Mobilization", Math.Round(mob, 2)]));
    sb.AppendLine(DesignMath.CsvLine([null, null, null, null, "Contingency", Math.Round(contingency, 2)]));
    sb.AppendLine(DesignMath.CsvLine([null, null, null, null, "TOTAL", Math.Round(total, 2)]));
    return sb.ToString();
  }
}
