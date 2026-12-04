// SlopeAnalysisCommands.cs - read-only cut/fill slope geometry along an alignment. Methods (CommandDispatcher.cs):
// calculateSlopeGeometry (called by src/tools/domains/slopeAnalysisDomain.ts, civil3d_slope_analysis) and
// checkSlopeStability (dispatched, but no TS action calls it; it always refuses). Runs in CivilExecution.ReadAsync
// (main thread, no undo step); never changes the drawing. The catch-point offsets are a planning estimate from the
// profile, the surface and the given slope ratios, not a grading or corridor model.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>
/// Slope geometry and stability analysis commands.
/// Calculates daylight line catch-points; the stability check refuses rather than guess (see
/// <see cref="CheckSlopeStabilityAsync"/>).
/// </summary>
public static class SlopeAnalysisCommands
{
  /// <summary>Most stations one calculateSlopeGeometry samples: a tiny interval would hold the host queue.</summary>
  private const int MaxStations = 100_000;

  // ─── calculateSlopeGeometry ──────────────────────────────────────────────────

  /// <summary>
  /// <c>calculateSlopeGeometry</c>: for each station every <c>stationInterval</c> (default 10) between
  /// <c>stationStart</c>/<c>stationEnd</c> (clipped to the profile's range), the design elevation, the ground elevation
  /// under the alignment, cut/fill depth, and the catch-point offset: <c>roadwayWidth</c> (used as a half width, default
  /// 0) plus height x ratio (<c>cutSlopeRatio</c> default 2, <c>fillSlopeRatio</c> default 3), with benches of
  /// <c>benchWidth</c> every <c>benchHeightInterval</c> (default 20). <c>alignmentName</c>, <c>profileName</c> and
  /// <c>surfaceName</c> are optional: without them the first alignment, a profile named like "FG"/"Design" (else the
  /// first) and the first surface are used. Read-only. Throws CIVIL3D.OBJECT_NOT_FOUND (no alignment / named alignment,
  /// profile or surface missing, the profile error listing the alignment's profiles / no profile or surface),
  /// CIVIL3D.INVALID_INPUT (range outside the profile, an interval that isn't positive), CIVIL3D.API_ERROR (a sample
  /// failed).
  /// </summary>
  public static Task<object?> CalculateSlopeGeometryAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetOptionalString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetOptionalString(parameters, "profileName");
    var surfaceName = PluginRuntime.GetOptionalString(parameters, "surfaceName");
    var cutSlopeRatio = PluginRuntime.GetOptionalDouble(parameters, "cutSlopeRatio") ?? 2.0;
    var fillSlopeRatio = PluginRuntime.GetOptionalDouble(parameters, "fillSlopeRatio") ?? 3.0;
    var benchWidth = PluginRuntime.GetOptionalDouble(parameters, "benchWidth") ?? 0.0;
    var benchHeightInterval = PluginRuntime.GetOptionalDouble(parameters, "benchHeightInterval") ?? 20.0;
    var stationStart = PluginRuntime.GetOptionalDouble(parameters, "stationStart");
    var stationEnd = PluginRuntime.GetOptionalDouble(parameters, "stationEnd");
    var stationInterval = PluginRuntime.GetOptionalDouble(parameters, "stationInterval") ?? 10.0;
    var roadwayHalfWidth = PluginRuntime.GetOptionalDouble(parameters, "roadwayWidth") ?? 0.0;
    if (!(stationInterval > 0) || double.IsInfinity(stationInterval))
    {
      // Zero or less never moves along the alignment, so the loop below would not end.
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"stationInterval must be a positive distance in drawing units (e.g. 10), not {stationInterval}.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // Resolve alignment
      Alignment? alignment = null;
      if (!string.IsNullOrWhiteSpace(alignmentName))
        alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName!);

      if (alignment == null)
        alignment = GetFirstAlignment(civilDoc, transaction);

      if (alignment == null)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "No alignment found in drawing.");

      // Resolve profile. A name that isn't found is an error: falling back to another profile would answer about a
      // profile the caller didn't ask for.
      Profile? profile = null;
      if (!string.IsNullOrWhiteSpace(profileName))
      {
        profile = FindProfileByName(alignment, transaction, profileName!)
          ?? throw new JsonRpcDispatchException(
            "CIVIL3D.OBJECT_NOT_FOUND",
            $"Alignment '{alignment.Name}' has no profile '{profileName}'. Its profiles: {ProfileNames(alignment, transaction)}");
      }

      if (profile == null)
        profile = GetFirstProfile(alignment, transaction, preferFinishedGrade: true);

      // Resolve surface
      CivilSurface? surface = null;
      if (!string.IsNullOrWhiteSpace(surfaceName))
        surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName!, OpenMode.ForRead);

      if (surface == null)
        surface = GetFirstSurface(civilDoc, transaction);

      if (profile == null || surface == null)
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "Could not resolve profile or surface.");

      var alignLen = alignment.Length;
      // A profile often stops short of its alignment, and has no elevation past its ends.
      var startSta = Math.Max(stationStart ?? alignment.StartingStation, profile.StartingStation);
      var endSta = Math.Min(stationEnd ?? (alignment.StartingStation + alignLen), profile.EndingStation);
      if (startSta > endSta)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Profile '{profile.Name}' runs from {profile.StartingStation:F2} to {profile.EndingStation:F2}: nothing to check in that range.");
      }

      if ((endSta - startSta) / stationInterval > MaxStations)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"stationInterval {stationInterval} gives more than {MaxStations} stations from {startSta:F2} to {endSta:F2}: use a larger interval or a shorter range.");
      }

      var rows = new List<Dictionary<string, object?>>();
      double maxCutHeight = 0, maxFillHeight = 0;

      for (double sta = startSta; sta <= endSta + 0.01; sta += stationInterval)
      {
        var clampedSta = Math.Min(sta, endSta);

        // Get design elevation at station
        double designElev = GetProfileElevationAtStation(profile, clampedSta);

        // Get XY of station on alignment
        var (ptX, ptY) = GetAlignmentPointAtStation(alignment, clampedSta);

        // Get ground elevation at that XY
        double groundElev = GetSurfaceElevation(surface, ptX, ptY);

        double cutFill = designElev - groundElev; // positive = fill, negative = cut
        bool isCut = cutFill < 0;
        double height = Math.Abs(cutFill);

        double slopeRatio = isCut ? cutSlopeRatio : fillSlopeRatio;

        // Calculate catch-point offset including benching
        double catchOffset = roadwayHalfWidth + CalculateCatchOffset(height, slopeRatio, benchWidth, benchHeightInterval);

        if (isCut) maxCutHeight = Math.Max(maxCutHeight, height);
        else maxFillHeight = Math.Max(maxFillHeight, height);

        rows.Add(new Dictionary<string, object?>
        {
          ["station"] = Math.Round(clampedSta, 2),
          ["designElevation"] = Math.Round(designElev, 3),
          ["groundElevation"] = Math.Round(groundElev, 3),
          ["cutFillDepth"] = Math.Round(cutFill, 3),
          ["condition"] = isCut ? "CUT" : (Math.Abs(cutFill) < 0.05 ? "MATCH" : "FILL"),
          ["slopeRatio"] = Ratio(slopeRatio),
          ["slopeHeight"] = Math.Round(height, 3),
          ["catchPointOffset"] = Math.Round(catchOffset, 2),
          ["benchCount"] = benchWidth > 0 && height > 0 ? (int)(height / benchHeightInterval) : 0,
        });

        if (clampedSta >= endSta) break;
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["surfaceName"] = surface.Name,
        ["cutSlopeRatio"] = Ratio(cutSlopeRatio),
        ["fillSlopeRatio"] = Ratio(fillSlopeRatio),
        ["benchWidth"] = benchWidth,
        ["stationCount"] = rows.Count,
        ["maximumCutHeight"] = Math.Round(maxCutHeight, 2),
        ["maximumFillHeight"] = Math.Round(maxFillHeight, 2),
        ["stations"] = rows,
      };
    });
  }

  // ─── checkSlopeStability ─────────────────────────────────────────────────────

  /// <summary><c>checkSlopeStability</c>: always throws CIVIL3D.API_ERROR. A stability verdict needs geotechnical
  /// parameters and a factor-of-safety method from an engineer, so none is made up. Reads nothing; changes nothing.</summary>
  public static Task<object?> CheckSlopeStabilityAsync(JsonObject? parameters)
  {
    throw new JsonRpcDispatchException(
      "CIVIL3D.API_ERROR",
      "Slope stability cannot be determined from surface slope and a soil-type label. A valid check requires explicit cut/fill geometry plus engineer-approved geotechnical parameters and a factor-of-safety method. No result was generated.");
  }

  // ─── Private helpers ─────────────────────────────────────────────────────────

  /// <summary>"3.5:1" with a dot decimal whatever the Windows culture (2026-12-03 review: a comma-decimal system
  /// answered "3,5:1").</summary>
  private static string Ratio(double slopeRatio) =>
    string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{slopeRatio}:1");

  /// <summary>Horizontal run of a slope of <paramref name="height"/> at <paramref name="slopeRatio"/>:1, plus one
  /// bench width for each full bench interval climbed (no benches when width or interval isn't positive).</summary>
  private static double CalculateCatchOffset(double height, double slopeRatio, double benchWidth, double benchInterval)
  {
    if (benchWidth <= 0 || benchInterval <= 0 || height <= 0)
      return height * slopeRatio;

    int benches = (int)(height / benchInterval);
    double remaining = height - benches * benchInterval;
    return (benches * benchInterval * slopeRatio) + (benches * benchWidth) + (remaining * slopeRatio);
  }

  // The three samplers below turn a Civil 3D exception into CIVIL3D.API_ERROR naming the object and station/point.

  /// <summary>The profile's elevation at a station.</summary>
  private static double GetProfileElevationAtStation(Profile profile, double station)
  {
    try
    {
      return profile.ElevationAt(station);
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.API_ERROR",
        $"Could not read profile '{profile.Name}' at station {station}: {exception.Message}");
    }
  }

  /// <summary>The alignment's XY at a station, offset 0.</summary>
  private static (double X, double Y) GetAlignmentPointAtStation(Alignment alignment, double station)
  {
    try
    {
      double x = 0;
      double y = 0;
      alignment.PointLocation(station, 0, ref x, ref y);
      return (x, y);
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.API_ERROR",
        $"Could not locate alignment '{alignment.Name}' at station {station}: {exception.Message}");
    }
  }

  /// <summary>The surface elevation at XY (throws outside the surface).</summary>
  private static double GetSurfaceElevation(CivilSurface surface, double x, double y)
  {
    try
    {
      return surface.FindElevationAtXY(x, y);
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.API_ERROR",
        $"Could not sample surface '{surface.Name}' at ({x}, {y}): {exception.Message}");
    }
  }

  /// <summary>The drawing's first alignment, or null.</summary>
  private static Alignment? GetFirstAlignment(CivilDocument civilDoc, Transaction transaction)
  {
    foreach (ObjectId id in civilDoc.GetAlignmentIds())
    {
      return CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead);
    }

    return null;
  }

  /// <summary>The drawing's first surface, or null.</summary>
  private static CivilSurface? GetFirstSurface(CivilDocument civilDoc, Transaction transaction)
  {
    foreach (ObjectId id in civilDoc.GetSurfaceIds())
    {
      return CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, id, OpenMode.ForRead);
    }

    return null;
  }

  /// <summary>The alignment's profile with this name (case-insensitive), or null.</summary>
  private static Profile? FindProfileByName(Alignment alignment, Transaction transaction, string name)
  {
    foreach (ObjectId id in alignment.GetProfileIds())
    {
      var profile = CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead);
      if (string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return profile;
      }
    }

    return null;
  }

  /// <summary>The alignment's profile names, quoted and comma-separated, or "none." for an error message.</summary>
  private static string ProfileNames(Alignment alignment, Transaction transaction)
  {
    var names = new List<string>();
    foreach (ObjectId id in alignment.GetProfileIds())
    {
      names.Add($"'{CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead).Name}'");
    }

    return names.Count == 0 ? "none." : string.Join(", ", names) + ".";
  }

  /// <summary>The first profile whose name contains "FG" or "Design" (when preferred), else the first profile, else null.</summary>
  private static Profile? GetFirstProfile(Alignment alignment, Transaction transaction, bool preferFinishedGrade)
  {
    Profile? first = null;
    foreach (ObjectId id in alignment.GetProfileIds())
    {
      var profile = CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead);
      first ??= profile;
      if (preferFinishedGrade && (profile.Name.Contains("FG", StringComparison.OrdinalIgnoreCase)
        || profile.Name.Contains("Design", StringComparison.OrdinalIgnoreCase)))
      {
        return profile;
      }
    }

    return first;
  }
}
