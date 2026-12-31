// SectionCommands.cs - sample lines, sections and section views (civil3d_section, src/tools/domains/sectionDomain.ts).
// Methods (CommandDispatcher.cs): listSampleLineGroups, getSectionData, createSampleLines, createSectionViews,
// listSectionViews, updateSectionViewStyles, createSectionViewGroup, exportSectionData. Reads (list/get/export) run in
// CivilExecution.ReadAsync (no undo step); creating and restyling run in CivilExecution.WriteAsync (one transaction,
// one undo step). The CSV export is the only file write and goes through FileBoundary. Station lists and sample line
// names come from StationMath; late-bound calls (GetSampleLineGroupIds) go through CivilObjectUtils. Quirk to keep:
// SampleLineGroup.GetSectionSources() needs the group open for write, or Civil 3D crashes.
using System.Text.Json.Nodes;
using System.IO;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using System.Linq;
using System.Globalization;
using System.Text;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods behind civil3d_section (src/tools/domains/sectionDomain.ts): sample line groups and sample lines
/// along an alignment, section views and section view groups, and a CSV export of the sampled section points. The
/// dispatcher names are <c>listSampleLineGroups</c>, <c>createSampleLines</c>, <c>getSectionData</c>,
/// <c>createSectionViews</c>, <c>listSectionViews</c>, <c>updateSectionViewStyles</c>, <c>createSectionViewGroup</c>
/// and <c>exportSectionData</c>.
/// <para>
/// Alignments, sample line groups and styles are found by name (case-insensitive). Stations, offsets and elevations
/// are in the drawing's own units; the answers name them (<c>CivilObjectUtils.LinearUnits</c>). Section view layout
/// (rows, gaps) comes from the drawing's draft placement settings, because the .NET API doesn't take it per call, so
/// asking for it is refused rather than silently ignored.
/// </para>
/// </summary>
public static class SectionCommands
{
  /// <summary>
  /// Lists the sample line groups of one alignment (<c>alignmentName</c>, required) with each group's name, handle,
  /// sample line count and the stations of its sample lines. Read only. <c>includeSources</c> true also lists what each
  /// group can sample (surfaces, corridors, pipe networks, xref ones included) and whether it does; Civil 3D gives that
  /// only for a group opened for a change, so that call runs in a trial that is taken back (idea from the review of
  /// hellojessieluo-svg/civil3dfactory).
  /// </summary>
  public static Task<object?> ListSampleLineGroupsAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var includeSources = PluginRuntime.GetOptionalBool(parameters, "includeSources") ?? false;
    return includeSources ? CivilExecution.MeasureAsync<object?>(List) : CivilExecution.ReadAsync<object?>(List);

    object? List(Autodesk.AutoCAD.ApplicationServices.Document doc, Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database, Transaction transaction)
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var sampleLineGroups = new List<Dictionary<string, object?>>();
      var groupIds = CivilObjectUtils.InvokeMethod(alignment, "GetSampleLineGroupIds") as ObjectIdCollection;

      if (groupIds != null)
      {
        foreach (ObjectId groupId in groupIds)
        {
          var group = CivilObjectUtils.GetRequiredObject<SampleLineGroup>(transaction, groupId, OpenMode.ForRead);
          var stations = new List<double>();
          foreach (ObjectId sampleLineId in group.GetSampleLineIds())
          {
            var sampleLine = CivilObjectUtils.GetRequiredObject<SampleLine>(transaction, sampleLineId, OpenMode.ForRead);
            stations.Add(sampleLine.Station);
          }

          var listed = new Dictionary<string, object?>
          {
            ["name"] = group.Name,
            ["handle"] = CivilObjectUtils.GetHandle(group),
            ["sampleLineCount"] = stations.Count,
            ["stations"] = stations,
          };
          if (includeSources)
          {
            CivilObjectUtils.RequireEditable(group, transaction);
            group.UpgradeOpen();
            listed["sources"] = group.GetSectionSources().Cast<SectionSource>().Select(source => new Dictionary<string, object?>
            {
              ["name"] = source.SourceName,
              ["type"] = source.SourceType.ToString(),
              ["sampled"] = source.IsSampled,
              ["updateMode"] = source.IsSampled ? source.UpdateMode.ToString() : null,
              ["fromXref"] = !source.SourceId.IsNull && source.SourceId.Database != database,
            }).ToList();
          }

          sampleLineGroups.Add(listed);
        }
      }

      return new Dictionary<string, object?>
      {
        ["sampleLineGroups"] = sampleLineGroups,
      };
    }
  }

  /// <summary>
  /// The section sources meant by <paramref name="names"/>. A group's sources include those of attached xrefs, under the
  /// same plain names, so a surface that is in the drawing and in an xref was sampled twice and its section drawn twice
  /// (live 2026-12-29): the drawing's own object is taken, and an xref's only when the drawing has none by that name.
  /// </summary>
  internal static HashSet<ObjectId> SourcesToSample(IEnumerable<ObjectId> sourceIds, Func<ObjectId, string?> nameOf, IReadOnlySet<string> names, Database drawing)
  {
    var matches = sourceIds.Where(id => !id.IsNull)
      .Select(id => (Id: id, Name: nameOf(id), Own: id.Database == drawing))
      .Where(match => match.Name != null && names.Contains(match.Name))
      .ToList();
    var ownNames = matches.Where(match => match.Own).Select(match => match.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
    return matches.Where(match => match.Own || !ownNames.Contains(match.Name!)).Select(match => match.Id).ToHashSet();
  }

  /// <summary>
  /// Creates a new sample line group <c>groupName</c> on <c>alignmentName</c> and one sample line per station, each
  /// a straight line from <c>leftWidth</c> left of the alignment to <c>rightWidth</c> right of it (drawing units,
  /// both positive). Stations come from <c>stations</c> (an array, duplicates dropped, sorted) or else every
  /// <c>interval</c> from the alignment's start; with neither it refuses with CIVIL3D.INVALID_INPUT. <c>surfaces</c>
  /// (optional names) limits which section sources are sampled (see <see cref="SourcesToSample"/> for a name an xref has
  /// too); without it every source is sampled. Sample lines are
  /// named after the group plus "SL-" and the station (e.g. "Elm SLG SL-1250", StationMath.SampleLineName(group,
  /// station)). Writes to the drawing in one undo step. Throws CIVIL3D.OBJECT_NOT_FOUND (alignment, or a named surface
  /// that isn't a section source), CIVIL3D.INVALID_INPUT (no width, neither stations nor interval, a station off the
  /// alignment).
  /// </summary>
  public static Task<object?> CreateSampleLinesAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var groupName = PluginRuntime.GetRequiredString(parameters, "groupName");
    var leftWidth = PluginRuntime.GetRequiredDouble(parameters, "leftWidth");
    var rightWidth = PluginRuntime.GetRequiredDouble(parameters, "rightWidth");
    var interval = PluginRuntime.GetOptionalDouble(parameters, "interval");
    var stationsNode = PluginRuntime.GetParameter(parameters, "stations") as JsonArray;

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var groupId = SampleLineGroup.Create(groupName, alignment.ObjectId);
      // Open for write before GetSectionSources(): it updates the group and crashes Civil 3D on a group open for read.
      var group = CivilObjectUtils.GetRequiredObject<SampleLineGroup>(transaction, groupId, OpenMode.ForWrite);
      CivilObjectUtils.RequireAskedName(group, groupName, "sample line group");
      var sectionSources = group.GetSectionSources();
      var requestedSurfaces = (PluginRuntime.GetParameter(parameters, "surfaces") as JsonArray)?.Select(node => node?.GetValue<string>()).Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

      var sourceNames = new List<string>();
      string? NameOf(ObjectId id) => CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead));
      var wanted = SourcesToSample(sectionSources.Cast<SectionSource>().Select(source => source.SourceId), NameOf, requestedSurfaces, database);
      foreach (SectionSource source in sectionSources)
      {
        var sourceName = NameOf(source.SourceId);
        source.IsSampled = requestedSurfaces.Count == 0 || wanted.Contains(source.SourceId);
        if (source.IsSampled)
        {
          // Dynamic, so the sections follow later surface edits instead of staying as first sampled.
          try { source.UpdateMode = SectionUpdateType.Dynamic; } catch (Exception) { }
        }
        if (sourceName != null)
        {
          sourceNames.Add(sourceName);
        }
      }

      // Unrefused, a misspelled surface gives a group that samples nothing.
      foreach (var requested in requestedSurfaces)
      {
        if (!sourceNames.Contains(requested, StringComparer.OrdinalIgnoreCase))
        {
          throw LookupUtils.NotFound("Surface", requested, sourceNames);
        }
      }

      if (leftWidth <= 0 && rightWidth <= 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "A sample line needs a width on at least one side.");
      }

      var stations = new List<double>();
      if (stationsNode != null && stationsNode.Count > 0)
      {
        // 2026-12-03 review: a null or non-numeric entry became station 0, a sample line nobody asked for (or a
        // refusal naming a station the caller never sent).
        for (var index = 0; index < stationsNode.Count; index++)
        {
          if (stationsNode[index] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number))
          {
            stations.Add(number);
            continue;
          }

          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"stations[{index}] is not a number. Send raw (measured) stations as numbers. Nothing was created.");
        }
      }
      else if (interval.HasValue && interval.Value > 0)
      {
        // Every sample line is made in one write on the main thread: interval 0.01 on 2,000 ft asked for 200,001
        // (plugin audit 2026-12-10).
        if ((alignment.EndingStation - alignment.StartingStation) / interval.Value > 5000)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"An interval of {interval.Value} gives more than 5,000 sample lines along '{alignment.Name}'; use a larger one. Nothing was created.");
        }

        stations.AddRange(StationMath.IntervalStations(alignment.StartingStation, alignment.EndingStation, interval.Value));
        if (alignment.EndingStation - stations[^1] > 0.001)
        {
          stations.Add(alignment.EndingStation);
        }
      }
      else
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "createSampleLines requires either stations or interval.");
      }

      var createdStations = new List<double>();
      var newLines = new List<ObjectId>();
      foreach (var station in stations.Distinct().OrderBy(value => value))
      {
        AlignmentCommands.RequireStation(alignment, station);
        double x1 = 0;
        double y1 = 0;
        double x2 = 0;
        double y2 = 0;
        alignment.PointLocation(station, -leftWidth, ref x1, ref y1);
        alignment.PointLocation(station, rightWidth, ref x2, ref y2);
        var points = new Point2dCollection
        {
          new(x1, y1),
          new(x2, y2),
        };
        var lineId = SampleLine.Create(StationMath.SampleLineName(group.Name, station), groupId, points);
        createdStations.Add(station);
        newLines.Add(lineId);
      }

      // Compute every new section here, in the write that is committed: a section left pending and first opened for
      // read later can abort Civil 3D, and points computed in an aborted (read) transaction are thrown away
      // (HorizunGroup/horizun-civil3d-mcp's live findings on 2025).
      var sectionsWithPoints = 0;
      var sectionCount = 0;
      foreach (var lineId in newLines)
      {
        var line = CivilObjectUtils.GetRequiredObject<SampleLine>(transaction, lineId, OpenMode.ForRead);
        foreach (ObjectId sectionId in line.GetSectionIds())
        {
          sectionCount++;
          try
          {
            var section = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Section>(transaction, sectionId, OpenMode.ForWrite);
            // Reading them computes the section; only drawn ones count (one past the surface's end has points that aren't).
          if (section.SectionPoints.Count > 0 && DrawnSectionPoints(section).Count > 0) sectionsWithPoints++;
          }
          catch (Exception exception)
          {
            PluginLog.Warn("SectionCommands", $"Section {sectionId.Handle} didn't compute: {exception.Message}");
          }
        }
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["sampleLineGroupName"] = group.Name,
        ["created"] = createdStations.Count,
        ["stations"] = createdStations,
        ["sections"] = sectionCount,
        ["sectionsWithPoints"] = sectionsWithPoints,
      };
    });
  }

  /// <summary>
  /// Most points to return per surface unless asked: one real station came to 197,000 characters, enough to fill an AI's
  /// whole working memory. Evenly spread, so breaks between them can be missed: `thinned` says when, and maxPoints gets all.
  /// </summary>
  private const int DefaultSectionPoints = 200;

  /// <summary>
  /// What a section was cut from. When that surface has since been removed, Civil 3D throws on being asked, though the
  /// section's own points are all there: 137 of 2,170 on one real drawing. So one of those mustn't lose the whole station.
  /// </summary>
  private static string SectionSource(Autodesk.Civil.DatabaseServices.Section section)
  {
    try
    {
      return section.SourceName;
    }
    catch (Autodesk.Civil.CivilException)
    {
      return $"{section.Name} (its source surface is gone)";
    }
  }

  /// <summary>
  /// The points a section actually draws, left to right. <c>SectionPoints</c> also holds points past the section's real
  /// ends that are never drawn, across the whole sample line and even on a section whose surface has no data there, so
  /// only points between <c>LeftOffset</c> and <c>RightOffset</c> are kept. Those two throw when the section has no
  /// data; that gives no points. On real drawings this matched <c>SampleElevations</c> and the drawn section exactly.
  /// </summary>
  private static List<Point3d> DrawnSectionPoints(Autodesk.Civil.DatabaseServices.Section section)
  {
    double left, right;
    try
    {
      left = section.LeftOffset;
      right = section.RightOffset;
    }
    catch (System.Exception)
    {
      return new List<Point3d>();
    }

    const double tolerance = 0.001;
    return section.SectionPoints.Cast<SectionPoint>()
      .Select(point => point.Location)
      .Where(location => location.X >= left - tolerance && location.X <= right + tolerance)
      .OrderBy(location => location.X)
      .ToList();
  }

  /// <summary>
  /// <c>getSectionData</c>: finds the sample line at <c>station</c> (within 0.0001) in sample line group
  /// <c>sampleLineGroupName</c> of <c>alignmentName</c> (all required) and returns its station, each section's source
  /// name with its drawn offsets and elevations (at most <c>maxPoints</c> per section, default 200, evenly thinned;
  /// <c>thinned</c> says so) and the drawing's units. CIVIL3D.OBJECT_NOT_FOUND when the alignment has no groups, the
  /// group isn't there or no sample line is at that station. Read only.
  /// </summary>
  public static Task<object?> GetSectionDataAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var sampleLineGroupName = PluginRuntime.GetRequiredString(parameters, "sampleLineGroupName");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var maxPoints = PluginRuntime.GetOptionalInt(parameters, "maxPoints") ?? DefaultSectionPoints;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var groupIds = CivilObjectUtils.InvokeMethod(alignment, "GetSampleLineGroupIds") as ObjectIdCollection;
      if (groupIds == null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No sample line groups exist for alignment '{alignmentName}'.");
      }

      foreach (ObjectId groupId in groupIds)
      {
        var group = CivilObjectUtils.GetRequiredObject<SampleLineGroup>(transaction, groupId, OpenMode.ForRead);
        if (!string.Equals(group.Name, sampleLineGroupName, StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }

        var sampleLine = group.GetSampleLineIds()
          .Cast<ObjectId>()
          .Select(id => CivilObjectUtils.GetRequiredObject<SampleLine>(transaction, id, OpenMode.ForRead))
          .FirstOrDefault(line => Math.Abs(line.Station - station) < 0.0001);

        if (sampleLine == null)
        {
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Sample line at station {station} was not found.");
        }

        var surfaces = new List<Dictionary<string, object?>>();
        foreach (ObjectId sectionId in sampleLine.GetSectionIds())
        {
          var section = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Section>(transaction, sectionId, OpenMode.ForRead);
          var offsets = new List<double>();
          var elevations = new List<double>();
          foreach (var location in DrawnSectionPoints(section))
          {
            offsets.Add(location.X);
            elevations.Add(location.Y);
          }

          var kept = StationMath.EvenIndices(offsets.Count, maxPoints);
          surfaces.Add(new Dictionary<string, object?>
          {
            ["surfaceName"] = SectionSource(section),
            ["pointCount"] = offsets.Count,
            ["thinned"] = kept.Count < offsets.Count,
            ["offsets"] = kept.Select(index => offsets[index]).ToList(),
            ["elevations"] = kept.Select(index => elevations[index]).ToList(),
          });
        }

        return new Dictionary<string, object?>
        {
          ["station"] = sampleLine.Station,
          ["surfaces"] = surfaces,
          ["units"] = new Dictionary<string, object?>
          {
            ["horizontal"] = CivilObjectUtils.LinearUnits(database),
            ["vertical"] = CivilObjectUtils.LinearUnits(database),
          },
        };
      }

      throw LookupUtils.NotFound("Sample line group", sampleLineGroupName, LookupUtils.NamesOf(transaction, groupIds), $"on alignment '{alignment.Name}'");
    });
  }

  // -------------------------------------------------------------------------
  // createSectionViews
  // -------------------------------------------------------------------------

  /// <summary>
  /// Creates a section view group for every sample line of <c>sampleLineGroupName</c> on <c>alignmentName</c>,
  /// placed from (<c>insertionX</c>, <c>insertionY</c>) by the drawing's draft placement settings, and applies the
  /// optional section view <c>style</c> and <c>bandSetStyle</c> to every new view. <c>leftOffset</c> /
  /// <c>rightOffset</c> (together, left less than right) set the offset range; <c>stationStart</c> /
  /// <c>stationEnd</c> limit the station range (default: the whole alignment). <c>plotStyle</c> names a group plot
  /// style, which sets how the views are laid out (rows, columns, gaps). <c>rows</c> and <c>gapBetweenViews</c> are
  /// refused with CIVIL3D.INVALID_INPUT, pointing to <c>plotStyle</c>: Civil 3D lays a group out only from its group plot
  /// style (GroupPlotStyle MaximumInRow/MaximumInColumn, SpaceRow/SpaceColumn), and how its counts map onto rows wasn't
  /// confirmed live. Writes to the drawing.
  /// </summary>
  public static Task<object?> CreateSectionViewsAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var sampleLineGroupName = PluginRuntime.GetRequiredString(parameters, "sampleLineGroupName");
    var insertionX = PluginRuntime.GetRequiredDouble(parameters, "insertionX");
    var insertionY = PluginRuntime.GetRequiredDouble(parameters, "insertionY");
    var style = PluginRuntime.GetOptionalString(parameters, "style");
    var bandSetStyle = PluginRuntime.GetOptionalString(parameters, "bandSetStyle");
    var leftOffset = PluginRuntime.GetOptionalDouble(parameters, "leftOffset");
    var rightOffset = PluginRuntime.GetOptionalDouble(parameters, "rightOffset");
    var stationStart = PluginRuntime.GetOptionalDouble(parameters, "stationStart");
    var stationEnd = PluginRuntime.GetOptionalDouble(parameters, "stationEnd");
    var plotStyle = PluginRuntime.GetOptionalString(parameters, "plotStyle");
    var rows = PluginRuntime.GetOptionalInt(parameters, "rows");
    var gapBetweenViews = PluginRuntime.GetOptionalDouble(parameters, "gapBetweenViews");

    if (rows.HasValue || gapBetweenViews.HasValue)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", LayoutByPlotStyleMessage);
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var group = FindSampleLineGroup(alignment, transaction, sampleLineGroupName);
      var styleId = LookupUtils.GetSectionViewStyleId(civilDoc, transaction, style);
      var bandSetId = LookupUtils.GetSectionViewBandSetId(civilDoc, transaction, bandSetStyle);
      var plotStyleId = LookupUtils.GetGroupPlotStyleId(civilDoc, transaction, plotStyle);
      var insertionPoint = new Point3d(insertionX, insertionY, 0);

      var createdGroup = CreateSectionViewGroup(
        alignment,
        group,
        insertionPoint,
        leftOffset,
        rightOffset,
        stationStart,
        stationEnd);
      ApplyGroupPlotStyle(createdGroup, plotStyleId);
      var createdViews = OpenSectionViews(createdGroup, transaction, OpenMode.ForWrite).ToList();
      ApplySectionViewStyles(createdViews, styleId, bandSetId, applyToAll: true);

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["sampleLineGroupName"] = group.Name,
        ["created"] = createdViews.Count,
        ["layoutSource"] = LayoutSource(transaction, createdGroup),
        ["insertionPoint"] = new Dictionary<string, object?>
        {
          ["x"] = insertionPoint.X,
          ["y"] = insertionPoint.Y,
        },
      };
    });
  }

  // -------------------------------------------------------------------------
  // listSectionViews
  // -------------------------------------------------------------------------

  /// <summary>
  /// Lists section views (name, handle, style, alignment and sample line group) for one alignment or, without
  /// <c>alignmentName</c>, every alignment, optionally only in <c>sampleLineGroupName</c>. Finding none is an error
  /// (CIVIL3D.OBJECT_NOT_FOUND), not an empty list. Read only.
  /// </summary>
  public static Task<object?> ListSectionViewsAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetOptionalString(parameters, "alignmentName");
    var sampleLineGroupName = PluginRuntime.GetOptionalString(parameters, "sampleLineGroupName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      List<Dictionary<string, object?>> result = new();
      var alignments = new List<Alignment>();
      if (string.IsNullOrWhiteSpace(alignmentName))
      {
        alignments.AddRange(
          civilDoc.GetAlignmentIds()
            .Cast<ObjectId>()
            .Select(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead)));
      }
      else
      {
        alignments.Add(CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName));
      }

      foreach (var alignment in alignments)
      {
        foreach (var group in ListSampleLineGroups(alignment, transaction, sampleLineGroupName))
        {
          foreach (var view in EnumerateSectionViews(group, transaction))
          {
            result.Add(MapSectionViewSummary(view, group, alignment));
          }
        }
      }

      if (result.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "No section views found for the requested filters.");
      }

      return new Dictionary<string, object?>
      {
        ["sectionViews"] = result,
        ["count"] = result.Count,
      };
    });
  }

  // -------------------------------------------------------------------------
  // updateSectionViewStyles
  // -------------------------------------------------------------------------

  /// <summary>
  /// Sets the section view <c>style</c> and/or imports the band set <c>bandSetStyle</c> (at least one required,
  /// CIVIL3D.INVALID_INPUT otherwise) on the section views of <c>sampleLineGroupName</c>. <c>applyToAll</c>
  /// (default true) false changes only the first view. Returns how many views changed. Writes to the drawing.
  /// </summary>
  public static Task<object?> UpdateSectionViewStylesAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var sampleLineGroupName = PluginRuntime.GetRequiredString(parameters, "sampleLineGroupName");
    var style = PluginRuntime.GetOptionalString(parameters, "style");
    var bandSetStyle = PluginRuntime.GetOptionalString(parameters, "bandSetStyle");
    var applyToAll = PluginRuntime.GetOptionalBool(parameters, "applyToAll") ?? true;

    if (style == null && bandSetStyle == null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "updateSectionViewStyles requires 'style' or 'bandSetStyle'.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var group = FindSampleLineGroup(alignment, transaction, sampleLineGroupName);
      var styleId = string.IsNullOrWhiteSpace(style) ? ObjectId.Null : LookupUtils.GetSectionViewStyleId(civilDoc, transaction, style);
      var bandSetId = LookupUtils.GetSectionViewBandSetId(civilDoc, transaction, bandSetStyle);

      var sectionViews = EnumerateSectionViews(group, transaction).ToList();
      if (sectionViews.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No section views exist for sample line group '{sampleLineGroupName}'.");
      }

      var styleUpdated = ApplySectionViewStyles(sectionViews, styleId, bandSetId, applyToAll);

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["sampleLineGroupName"] = group.Name,
        ["updated"] = styleUpdated,
      };
    });
  }

  // -------------------------------------------------------------------------
  // createSectionViewGroup
  // -------------------------------------------------------------------------

  /// <summary>
  /// Like <see cref="CreateSectionViewsAsync"/> over the whole alignment, but also sets the group's
  /// <c>plotStyle</c> (group plot style name, which lays the views out) and takes no band set or ranges. Refuses
  /// <c>rows</c>, <c>columns</c>, <c>gapX</c> and <c>gapY</c> with CIVIL3D.INVALID_INPUT, pointing to <c>plotStyle</c>
  /// (see <see cref="CreateSectionViewsAsync"/>). Writes to the drawing.
  /// </summary>
  public static Task<object?> CreateSectionViewGroupAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var sampleLineGroupName = PluginRuntime.GetRequiredString(parameters, "sampleLineGroupName");
    var insertionX = PluginRuntime.GetRequiredDouble(parameters, "insertionX");
    var insertionY = PluginRuntime.GetRequiredDouble(parameters, "insertionY");
    var style = PluginRuntime.GetOptionalString(parameters, "style");
    var plotStyle = PluginRuntime.GetOptionalString(parameters, "plotStyle");
    var rows = PluginRuntime.GetOptionalInt(parameters, "rows");
    var columns = PluginRuntime.GetOptionalInt(parameters, "columns");
    var gapX = PluginRuntime.GetOptionalDouble(parameters, "gapX");
    var gapY = PluginRuntime.GetOptionalDouble(parameters, "gapY");

    if (rows.HasValue || columns.HasValue || gapX.HasValue || gapY.HasValue)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", LayoutByPlotStyleMessage);
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var group = FindSampleLineGroup(alignment, transaction, sampleLineGroupName);
      var styleId = LookupUtils.GetSectionViewStyleId(civilDoc, transaction, style);
      var plotStyleId = LookupUtils.GetGroupPlotStyleId(civilDoc, transaction, plotStyle);
      var insertionPoint = new Point3d(insertionX, insertionY, 0);

      var createdGroup = CreateSectionViewGroup(
        alignment,
        group,
        insertionPoint,
        null,
        null,
        null,
        null);
      ApplyGroupPlotStyle(createdGroup, plotStyleId);
      var createdViews = OpenSectionViews(createdGroup, transaction, OpenMode.ForWrite).ToList();
      ApplySectionViewStyles(createdViews, styleId, ObjectId.Null, applyToAll: true);

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["sampleLineGroupName"] = group.Name,
        ["created"] = createdViews.Count,
        ["layoutSource"] = LayoutSource(transaction, createdGroup),
        ["insertionPoint"] = new Dictionary<string, object?>
        {
          ["x"] = insertionPoint.X,
          ["y"] = insertionPoint.Y,
        },
      };
    });
  }

  // -------------------------------------------------------------------------
  // exportSectionData
  // -------------------------------------------------------------------------

  /// <summary>
  /// Writes a CSV of every drawn section point of every sample line in <c>sampleLineGroupName</c> (optionally only
  /// between <c>stationStart</c> and <c>stationEnd</c>): station, section source name, offset and, unless
  /// <c>includeElevations</c> is false, elevation, in drawing units with invariant-culture numbers. The file goes to
  /// <c>outputPath</c> through <c>FileBoundary.WriteAllTextAtomic</c> (allowed roots, <c>.csv</c> only, no overwrite
  /// without <c>overwrite: true</c>). <c>includeMaterials</c> is refused (CIVIL3D.INVALID_INPUT) before anything is
  /// written. Reads the drawing only; the one side effect is the file.
  /// </summary>
  public static Task<object?> ExportSectionDataAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var sampleLineGroupName = PluginRuntime.GetRequiredString(parameters, "sampleLineGroupName");
    var outputPath = PluginRuntime.GetRequiredString(parameters, "outputPath");
    var includeElevations = PluginRuntime.GetOptionalBool(parameters, "includeElevations") ?? true;
    var includeMaterials = PluginRuntime.GetOptionalBool(parameters, "includeMaterials") ?? false;
    var stationStart = PluginRuntime.GetOptionalDouble(parameters, "stationStart");
    var stationEnd = PluginRuntime.GetOptionalDouble(parameters, "stationEnd");

    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    if (includeMaterials)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        "Section material quantities are not exposed by this export path. Set includeMaterials=false; no file was written.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var group = FindSampleLineGroup(alignment, transaction, sampleLineGroupName);
      var csv = new StringBuilder("Station,Source,Offset");
      if (includeElevations) csv.Append(",Elevation");
      csv.AppendLine();
      var rowsWritten = 0;
      var sectionsWithoutData = 0;

      foreach (ObjectId sampleLineId in group.GetSampleLineIds())
      {
        var sampleLine = CivilObjectUtils.GetRequiredObject<SampleLine>(transaction, sampleLineId, OpenMode.ForRead);
        if (stationStart.HasValue && sampleLine.Station < stationStart.Value) continue;
        if (stationEnd.HasValue && sampleLine.Station > stationEnd.Value) continue;

        foreach (ObjectId sectionId in sampleLine.GetSectionIds())
        {
          var section = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Section>(transaction, sectionId, OpenMode.ForRead);
          var points = DrawnSectionPoints(section);
          if (points.Count == 0) sectionsWithoutData++;
          var source = points.Count == 0 ? string.Empty : EscapeCsv(SectionSource(section));
          foreach (var location in points)
          {
            csv.Append(sampleLine.Station.ToString("G17", CultureInfo.InvariantCulture))
              .Append(',').Append(source)
              .Append(',').Append(location.X.ToString("G17", CultureInfo.InvariantCulture));
            if (includeElevations)
              csv.Append(',').Append(location.Y.ToString("G17", CultureInfo.InvariantCulture));
            csv.AppendLine();
            rowsWritten++;
          }
        }
      }

      var canonicalPath = FileBoundary.WriteAllTextAtomic(
        outputPath, csv.ToString(), Encoding.UTF8, overwrite, ".csv");
      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["sampleLineGroupName"] = group.Name,
        ["outputPath"] = canonicalPath,
        ["rowsWritten"] = rowsWritten,
        ["sectionsWithoutData"] = sectionsWithoutData,
        ["includeElevations"] = includeElevations,
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
    });
  }

  /// <summary>Quotes a CSV field that holds a comma, quote or line break, doubling any quotes inside.</summary>
  private static string EscapeCsv(string value)
  {
    if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
      return $"\"{value.Replace("\"", "\"\"")}\"";
    return value;
  }

  /// <summary>The alignment's sample line group by name (case-insensitive), open for read; CIVIL3D.OBJECT_NOT_FOUND
  /// when the alignment has none or none has that name.</summary>
  internal static SampleLineGroup FindSampleLineGroup(Alignment alignment, Transaction transaction, string sampleLineGroupName)
  {
    var groupIds = alignment.GetSampleLineGroupIds();
    if (groupIds.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No sample line groups exist for alignment '{alignment.Name}'.");
    }

    foreach (ObjectId groupId in groupIds)
    {
      var group = CivilObjectUtils.GetRequiredObject<SampleLineGroup>(transaction, groupId, OpenMode.ForRead);
      if (string.Equals(group.Name, sampleLineGroupName, StringComparison.OrdinalIgnoreCase))
      {
        return group;
      }
    }

    throw LookupUtils.NotFound("Sample line group", sampleLineGroupName, LookupUtils.NamesOf(transaction, groupIds), $"on alignment '{alignment.Name}'");
  }

  /// <summary>The alignment's sample line groups, or only the one named (empty when none match).</summary>
  private static IEnumerable<SampleLineGroup> ListSampleLineGroups(Alignment alignment, Transaction transaction, string? sampleLineGroupName = null)
  {
    var groupIds = alignment.GetSampleLineGroupIds();
    if (groupIds.Count == 0)
    {
      return Enumerable.Empty<SampleLineGroup>();
    }

    var result = new List<SampleLineGroup>();
    foreach (ObjectId groupId in groupIds)
    {
      var group = CivilObjectUtils.GetRequiredObject<SampleLineGroup>(transaction, groupId, OpenMode.ForRead);
      if (string.IsNullOrWhiteSpace(sampleLineGroupName) || string.Equals(group.Name, sampleLineGroupName, StringComparison.OrdinalIgnoreCase))
      {
        result.Add(group);
      }
    }

    return result;
  }

  /// <summary>Every section view in every section view group of the sample line group, open for read.</summary>
  private static IEnumerable<SectionView> EnumerateSectionViews(SampleLineGroup group, Transaction transaction)
  {
    foreach (SectionViewGroup sectionViewGroup in group.SectionViewGroups)
    {
      foreach (var sectionView in OpenSectionViews(sectionViewGroup, transaction, OpenMode.ForRead))
      {
        yield return sectionView;
      }
    }
  }

  /// <summary>The views of one section view group, opened in <paramref name="openMode"/> (null ids skipped).</summary>
  internal static IEnumerable<SectionView> OpenSectionViews(SectionViewGroup group, Transaction transaction, OpenMode openMode)
  {
    foreach (ObjectId viewId in group.GetSectionViewIds())
    {
      if (viewId != ObjectId.Null)
      {
        yield return CivilObjectUtils.GetRequiredObject<SectionView>(transaction, viewId, openMode);
      }
    }
  }

  /// <summary>Why rows, columns and gaps aren't call parameters, and what to use instead.</summary>
  private const string LayoutByPlotStyleMessage =
    "Civil 3D lays section views out from the section view group's plot style (Group Plot Style: views per row and " +
    "column, space between them), not from call parameters. Pass plotStyle with the name of a group plot style set up " +
    "the way you want; leave rows, columns and gaps out.";

  /// <summary>
  /// Gives the new group plot style <paramref name="plotStyleId"/> (nothing when null) and asks Civil 3D to lay the
  /// views out again. Seen live 2026-12-11: the views move to the style's layout once the run commits; read in the same
  /// run they still sit where they were.
  /// </summary>
  private static void ApplyGroupPlotStyle(SectionViewGroup createdGroup, ObjectId plotStyleId)
  {
    if (plotStyleId.IsNull) return;
    createdGroup.PlotStyleId = plotStyleId;
    createdGroup.UpdateLayout();
  }

  /// <summary>Where the views' layout comes from: the group plot style's name, for the answer.</summary>
  private static string LayoutSource(Transaction transaction, SectionViewGroup createdGroup)
  {
    var name = createdGroup.PlotStyleId.IsNull
      ? null
      : CivilObjectUtils.GetName(transaction.GetObject(createdGroup.PlotStyleId, OpenMode.ForRead));
    return name == null ? "the drawing's default group plot style" : $"group plot style '{name}' (applied when the change is committed)";
  }

  /// <summary>
  /// Adds a section view group to <paramref name="group"/> with draft placement at <paramref name="insertionPoint"/>,
  /// over the given station range (default: the alignment's start and end) and, when both are given, offset range.
  /// Refuses one offset without the other, or left not less than right, with CIVIL3D.INVALID_INPUT.
  /// </summary>
  private static SectionViewGroup CreateSectionViewGroup(
    Alignment alignment,
    SampleLineGroup group,
    Point3d insertionPoint,
    double? leftOffset,
    double? rightOffset,
    double? stationStart,
    double? stationEnd)
  {
    if (leftOffset.HasValue != rightOffset.HasValue)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "leftOffset and rightOffset must be supplied together.");
    }
    if (leftOffset.HasValue && leftOffset.Value >= rightOffset!.Value)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "leftOffset must be less than rightOffset for Civil 3D section-view ranges.");
    }

    using var rangeOptions = new SectionViewGroupCreationRangeOptions(group.ObjectId);
    if (leftOffset.HasValue)
    {
      rangeOptions.UseUserSpecifiedOffset = true; // without it Civil 3D takes the range and ignores it (seen on 2027)
      rangeOptions.SetOffsetRange(leftOffset.Value, rightOffset!.Value);
    }
    var placementOptions = new SectionViewGroupCreationPlacementOptions();
    placementOptions.UseDraftPlacement();
    var start = stationStart ?? alignment.StartingStation;
    var end = stationEnd ?? alignment.EndingStation;
    return group.SectionViewGroups.Add(insertionPoint, start, end, rangeOptions, placementOptions);
  }

  /// <summary>
  /// Sets the style and/or imports the band set (either may be <c>ObjectId.Null</c> to leave it) on every view, or
  /// only the first when <paramref name="applyToAll"/> is false, opening views for write as needed. Returns how many
  /// views changed.
  /// </summary>
  private static int ApplySectionViewStyles(
    IReadOnlyList<SectionView> sectionViews,
    ObjectId styleId,
    ObjectId bandSetStyleId,
    bool applyToAll)
  {
    int updated = 0;
    var stylesToProcess = applyToAll ? sectionViews : sectionViews.Take(1);
    foreach (var view in stylesToProcess)
    {
      if (!view.IsWriteEnabled)
      {
        view.UpgradeOpen();
      }

      var changed = false;
      if (styleId != ObjectId.Null)
      {
        view.StyleId = styleId;
        changed = true;
      }

      if (bandSetStyleId != ObjectId.Null)
      {
        view.Bands.ImportBandSetStyle(bandSetStyleId);
        changed = true;
      }

      if (changed)
      {
        updated++;
      }
    }

    return updated;
  }

  /// <summary>One listSectionViews row: alignment, group, view name, handle and style name.</summary>
  private static Dictionary<string, object?> MapSectionViewSummary(SectionView view, SampleLineGroup group, Alignment alignment)
  {
    return new Dictionary<string, object?>
    {
      ["alignmentName"] = alignment.Name,
      ["sampleLineGroupName"] = group.Name,
      ["name"] = view.Name,
      ["handle"] = CivilObjectUtils.GetHandle(view),
      ["style"] = view.StyleName,
    };
  }

}
