// SuperelevationMath.cs - works out an alignment's superelevation the way Civil 3D's wizard does: the full rate and the
// transition length come from a Civil 3D design criteria file (SuperelevationCriteria), the critical stations from that
// file's attainment formulas, and the lane and shoulder slopes at each of them from the stations (SuperelevationMath).
// For an undivided crowned road turning about its centerline. SuperelevationCommands (calculateSuperelevation) reads the
// curves from the drawing and writes the stations; nothing here touches Civil 3D, so tests/FileBoundaryHarness checks it
// against hand-worked numbers. No standard is built in: the numbers are the file's, and the caller names the file and tables.
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Civil3DMcpPlugin;

/// <summary>What a rate table says about one curve: normal crown (no superelevation), or a full rate in percent and the
/// transition length that goes with it. <c>TableRadius</c> is the row used.</summary>
public sealed record SuperelevationRate(bool NormalCrown, double Percent, double TransitionLength, double TableRadius);

/// <summary>A Civil 3D roadway design criteria file (the XML files under "Corridor Design Standards").</summary>
public sealed class SuperelevationCriteria
{
  private const double RadiusTolerance = 0.001;
  private readonly XElement _root;

  private SuperelevationCriteria(XElement root) => _root = root;

  /// <summary>Reads a criteria file. CIVIL3D.INVALID_INPUT when it isn't one (a rail file, another XML).</summary>
  public static SuperelevationCriteria Parse(TextReader text)
  {
    XElement? root;
    try
    {
      using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
      root = XDocument.Load(reader).Root;
    }
    catch (XmlException exception)
    {
      throw Invalid($"The design criteria file can't be read: {exception.Message}");
    }

    if (root?.Name.LocalName != "Civil3DRoadwayDesignStandards")
    {
      throw Invalid("That file isn't a Civil 3D roadway design criteria file.");
    }

    return new SuperelevationCriteria(root);
  }

  /// <summary>True for a file in feet and miles per hour, false for metres and km/h.</summary>
  public bool Imperial => Below(_root, "Units").SelectMany(units => Below(units, "Imperial")).Any();

  /// <summary>The rate tables with rows, by name. A rate "by formula" isn't offered: it has no minimum radius.</summary>
  public IReadOnlyList<string> RateTables => Tables().Select(Name).ToList();

  /// <summary>The transition length tables of one rate table ("2 Lane", "4 Lane").</summary>
  public IReadOnlyList<string> TransitionTables(string rateTable) => LengthTables(rateTable).Select(Name).ToList();

  /// <summary>The attainment methods for a crowned road.</summary>
  public IReadOnlyList<string> CrownedMethods => Methods().Select(Name).ToList();

  /// <summary>
  /// The full rate and transition length for a curve. The row is the one with the largest radius that isn't more than the
  /// curve's, so a radius between two rows takes the steeper rate and longer transition. "RC" is
  /// <paramref name="normalCrown"/> itself, and no rate comes out flatter than that. CIVIL3D.INVALID_INPUT for a speed
  /// the table doesn't list or a radius under its smallest.
  /// </summary>
  public SuperelevationRate Rate(string rateTable, string transitionTable, double speed, double radius, double normalCrown)
  {
    var table = Find(Tables(), rateTable, "rate table");
    var row = Row(Below(table, "SuperelevationTypeByTable"), "SuperelevationDesignSpeed", "SuperelevationRate", speed, radius, $"rate table '{Name(table)}'");
    var text = row.Attribute("eRate")?.Value.Trim() ?? "";
    var tableRadius = Number(row, "radius");
    if (text.Equals("NC", StringComparison.OrdinalIgnoreCase)) return new SuperelevationRate(true, 0, 0, tableRadius);

    var percent = text.Equals("RC", StringComparison.OrdinalIgnoreCase) ? normalCrown : Number(row, "eRate");
    var lengths = Find(LengthTables(rateTable), transitionTable, "transition length table");
    var length = Row(Below(lengths, "TransitionLengthTypeByTable"), "TransitionLengthDesignSpeed", "TransitionLength", speed, radius, $"transition length table '{Name(lengths)}'");
    return new SuperelevationRate(false, Math.Max(percent, normalCrown), Number(length, "tLength"), tableRadius);
  }

  /// <summary>The lengths an attainment method gives, by formula type (LCtoFS, LCtoBC, NCtoLC, LCtoRC, NStoNC).</summary>
  public Func<string, double> Lengths(string method, IReadOnlyDictionary<char, double> variables)
  {
    var formulas = Below(Find(Methods(), method, "attainment method"), "TransitionStyleStandard").SelectMany(style => Below(style, "TransitionFormula"))
      .GroupBy(formula => formula.Attribute("type")?.Value ?? "").ToDictionary(group => group.Key, group => group.First().Attribute("formula")?.Value ?? "");
    return type => formulas.TryGetValue(type, out var formula)
      ? Evaluate(formula, variables)
      : throw Invalid($"Attainment method '{method}' has no {type} formula.");
  }

  /// <summary>Works out a criteria file's formula: numbers, {letters}, + - * / ^ and brackets. Anything else is refused.</summary>
  public static double Evaluate(string formula, IReadOnlyDictionary<char, double> variables)
  {
    var at = 0;
    var value = Sum();
    if (Peek() != '\0' || !double.IsFinite(value)) throw Bad();
    return value;

    JsonRpcDispatchException Bad() => Invalid($"The criteria file's formula '{formula}' can't be worked out.");

    char Peek()
    {
      while (at < formula.Length && char.IsWhiteSpace(formula[at])) at++;
      return at < formula.Length ? formula[at] : '\0';
    }

    bool Take(char wanted)
    {
      if (Peek() != wanted) return false;
      at++;
      return true;
    }

    double Sum()
    {
      var total = Product();
      while (true)
      {
        if (Take('+')) total += Product();
        else if (Take('-')) total -= Product();
        else return total;
      }
    }

    double Product()
    {
      var total = Signed();
      while (true)
      {
        if (Take('*')) total *= Signed();
        else if (Take('/')) total /= Signed();
        else return total;
      }
    }

    double Signed() => Take('-') ? -Signed() : Power();

    double Power()
    {
      var number = Single();
      return Take('^') ? Math.Pow(number, Signed()) : number;
    }

    double Single()
    {
      if (Take('('))
      {
        var inside = Sum();
        return Take(')') ? inside : throw Bad();
      }

      if (Take('{'))
      {
        var letter = Peek();
        at++;
        return Take('}') && variables.TryGetValue(char.ToLowerInvariant(letter), out var value) ? value : throw Bad();
      }

      Peek();
      var start = at;
      while (at < formula.Length && (char.IsDigit(formula[at]) || formula[at] == '.')) at++;
      return double.TryParse(formula.AsSpan(start, at - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var read) ? read : throw Bad();
    }
  }

  private static XElement Row(IEnumerable<XElement> tables, string speedName, string rowName, double speed, double radius, string what)
  {
    var speeds = tables.SelectMany(table => Below(table, speedName)).ToList();
    var atSpeed = speeds.FirstOrDefault(item => Math.Abs(Number(item, "speed") - speed) < 1e-6)
      ?? throw Invalid($"The {what} has no rows for design speed {speed}; it lists {string.Join(", ", speeds.Select(item => item.Attribute("speed")?.Value))}.");
    var rows = Below(atSpeed, rowName).OrderByDescending(item => Number(item, "radius")).ToList();
    if (rows.Count == 0) throw Invalid($"The {what} has no rows for design speed {speed}.");
    // Some tables list a small radius twice, rounded, the steeper row last: that one.
    var reached = rows.FirstOrDefault(item => Number(item, "radius") <= radius + RadiusTolerance);
    return rows.LastOrDefault(item => reached != null && Number(item, "radius") == Number(reached, "radius"))
      ?? throw Invalid($"Radius {Math.Round(radius, 3)} is under the smallest in {what} at design speed {speed}, {Number(rows[^1], "radius")}.");
  }

  private IEnumerable<XElement> Alignments(string list, string item) =>
    Below(_root, "Alignments").SelectMany(alignments => Below(alignments, list)).SelectMany(tables => Below(tables, item));

  private IEnumerable<XElement> Tables() =>
    Alignments("SuperelevationTables", "SuperelevationTable").Where(table => Below(table, "SuperelevationTypeByTable").Any());

  private IEnumerable<XElement> LengthTables(string rateTable) =>
    Find(Tables(), rateTable, "rate table").Descendants().Where(item => item.Name.LocalName == "TransitionLengthTable" && Below(item, "TransitionLengthTypeByTable").Any());

  private IEnumerable<XElement> Methods() =>
    Alignments("SuperelevationAttainmentMethods", "SuperelevationAttainmentMethod").Where(method => Below(method, "TransitionStyleStandard").Any());

  private static XElement Find(IEnumerable<XElement> items, string name, string what)
  {
    var list = items.ToList();
    return list.FirstOrDefault(item => Name(item).Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
      ?? throw Invalid($"The criteria file has no {what} '{name}'. It has: {string.Join("; ", list.Select(Name))}.");
  }

  private static IEnumerable<XElement> Below(XElement parent, string name) => parent.Elements().Where(item => item.Name.LocalName == name);

  private static string Name(XElement item) => item.Attribute("name")?.Value.Trim() ?? "";

  private static double Number(XElement item, string attribute) =>
    double.TryParse(item.Attribute(attribute)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
      ? value
      : throw Invalid($"The criteria file has a {item.Name.LocalName} row without a number for {attribute}.");

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);
}

/// <summary>Critical stations and slopes for the curves of one alignment. Slopes are percent, negative down from the crown.</summary>
public static class SuperelevationMath
{
  /// <summary>Stations closer than this are one (drawing units).</summary>
  public const double Tolerance = 0.01;

  /// <summary>One arc. <c>EntryShare</c> and <c>ExitShare</c> are the part of the transition ahead of the arc (0 to 1).</summary>
  public sealed record Curve(int Number, double Start, double End, bool TurnsRight, double Rate, double TransitionLength, double EntryShare, double ExitShare);

  /// <summary>The road: slopes as positive percents. A high shoulder that matches is raised to the lane's slope before the
  /// lane turns and then follows it; a low shoulder that follows does so once the lane is steeper than it. Either stays at
  /// its normal slope otherwise.</summary>
  public sealed record Road(double Start, double End, double NormalCrown, double Shoulder, bool HighShoulderMatches, bool LowShoulderFollows);

  /// <summary>A critical station and the four slopes there. <c>Entry</c> is null at the alignment's own ends.</summary>
  public sealed record Row(double Station, string Type, bool? Entry, int? Curve, double LeftLane, double RightLane, double LeftShoulder, double RightShoulder);

  /// <summary>The table, what stops it from being used, and what the engineer should look at.</summary>
  public sealed record Table(IReadOnlyList<Row> Rows, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings);

  private sealed record Mark(double Station, string Type, bool Entry, int Curve, double High, double Low, double HighShoulder, double LowShoulder);

  /// <summary>
  /// The critical stations of every curve given (in station order, none of them normal crown), with
  /// <paramref name="lengths"/> giving a curve's attainment lengths by formula type, for the share of the transition
  /// ahead of the arc. Where one curve's way out runs into
  /// the next one's way in, shoulders included, the stations between their full super stations are left out and the road
  /// turns straight from one to the other, as the wizard does when it resolves overlap: Civil 3D reads the slopes between
  /// crossing transitions wrong (seen live 2026-12-30). A warning says so, and when that is faster than the tables allow.
  /// </summary>
  public static Table Stations(Road road, IReadOnlyList<Curve> curves, Func<Curve, double, Func<string, double>> lengths)
  {
    var problems = new List<string>();
    var warnings = new List<string>();
    var ways = curves.Select(curve => (Curve: curve, In: Way(road, curve, true, lengths(curve, curve.EntryShare)), Out: Way(road, curve, false, lengths(curve, curve.ExitShare)))).ToList();

    foreach (var (curve, way, exit) in ways)
    {
      if (way[^1].Station > exit[0].Station - Tolerance)
      {
        problems.Add($"Curve {curve.Number} is too short: full superelevation would start at {Text(way[^1].Station)} and have to end at {Text(exit[0].Station)}.");
      }
    }

    for (var index = 1; index < ways.Count; index++)
    {
      var (before, after) = (ways[index - 1], ways[index]);
      var (leaves, arrives) = (before.Out[0], after.In[^1]);
      if (before.Out[^1].Station < after.In[0].Station + Tolerance) continue;

      before.Out.RemoveRange(1, before.Out.Count - 1);
      after.In.RemoveRange(0, after.In.Count - 1);
      var length = arrives.Station - leaves.Station;
      var names = $"curves {before.Curve.Number} and {after.Curve.Number}";
      if (length < Tolerance)
      {
        problems.Add($"There is no room between {names}: the first is still at full superelevation at {Text(leaves.Station)}, where the second must already be ({Text(arrives.Station)}).");
        continue;
      }

      var turned = before.Curve.TurnsRight == after.Curve.TurnsRight ? Math.Abs(after.Curve.Rate - before.Curve.Rate) : after.Curve.Rate + before.Curve.Rate;
      var allowed = Math.Max(before.Curve.Rate / before.Curve.TransitionLength, after.Curve.Rate / after.Curve.TransitionLength);
      warnings.Add($"The transitions of {names} overlap, so the road turns straight from one to the other over {Text(length)}, without its normal crown in between" +
        (turned / length > allowed * 1.001 ? $". That is faster than the tables allow (they need {Text(turned / allowed)})." : "."));
    }

    foreach (var (curve, way, exit) in ways)
    {
      if (way[0].Station < road.Start + Tolerance)
      {
        problems.Add($"Curve {curve.Number}'s transition would have to start at {Text(way[0].Station)}, before the alignment does ({Text(road.Start)}).");
      }

      if (exit[^1].Station > road.End - Tolerance)
      {
        problems.Add($"Curve {curve.Number}'s transition would end at {Text(exit[^1].Station)}, past the alignment's end ({Text(road.End)}).");
      }
    }

    // Each lane and shoulder on its own, as (station, slope) corners; every critical station then reads all four.
    var normal = (Lane: -road.NormalCrown, Shoulder: -road.Shoulder);
    var corners = new List<(double Station, double Slope)>[4];
    for (var part = 0; part < 4; part++) corners[part] = [(road.Start, part < 2 ? normal.Lane : normal.Shoulder)];
    foreach (var (curve, way, exit) in ways)
    {
      var high = curve.TurnsRight ? 0 : 1;
      foreach (var mark in way.Concat(exit))
      {
        corners[high].Add((mark.Station, mark.High));
        corners[1 - high].Add((mark.Station, mark.Low));
        corners[2 + high].Add((mark.Station, mark.HighShoulder));
        corners[3 - high].Add((mark.Station, mark.LowShoulder));
      }
    }

    for (var part = 0; part < 4; part++) corners[part] = corners[part].Append((road.End, part < 2 ? normal.Lane : normal.Shoulder)).OrderBy(corner => corner.Item1).ToList();

    Row At(double station, string type, bool? entry, int? curve) =>
      new(station, type, entry, curve, Slope(corners[0], station), Slope(corners[1], station), Slope(corners[2], station), Slope(corners[3], station));

    var rows = new List<Row> { At(road.Start, "BeginAlignment", null, null) };
    foreach (var mark in ways.SelectMany(way => way.In.Concat(way.Out)).OrderBy(mark => mark.Station))
    {
      if (mark.Station > rows[^1].Station + Tolerance) rows.Add(At(mark.Station, mark.Type, mark.Entry, mark.Curve));
    }

    rows.Add(At(road.End, "EndAlignment", null, null));
    return new Table(rows, problems, warnings);
  }

  /// <summary>One transition, in station order: the way into the curve, or the way out as its mirror image.</summary>
  private static List<Mark> Way(Road road, Curve curve, bool entry, Func<string, double> length)
  {
    var (crown, rate, shoulder) = (road.NormalCrown, curve.Rate, road.Shoulder);
    var runoff = length("LCtoFS");
    var reverse = length("LCtoRC");
    var full = curve.Rate > crown + 1e-6;
    if (!(runoff > 0) || (full && !(reverse > 0 && reverse < runoff)))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"The criteria file's formulas give curve {curve.Number} no usable transition (runoff {Text(runoff)}, level to reverse crown {Text(reverse)}).");
    }

    // Distances from the level crown station, forward into the curve.
    var marks = new List<(double At, string Type, double High, double Low)> { (-length("NCtoLC"), entry ? "EndNormalCrown" : "BeginNormalCrown", -crown, -crown), (0, "LevelCrown", 0, -crown) };
    if (full) marks.Add((reverse, "ReverseCrown", crown, -crown));
    if (road.LowShoulderFollows && rate > shoulder + 1e-6 && shoulder > crown + 1e-6)
    {
      marks.Add((reverse + (shoulder - crown) / (rate - crown) * (runoff - reverse), "LowShoulderMatch", shoulder, -shoulder));
    }

    marks.Add((runoff, entry ? "BeginFullSuper" : "EndFullSuper", rate, -rate));
    if (road.HighShoulderMatches && shoulder > crown + 1e-6)
    {
      marks.Insert(0, (marks[0].At - length("NStoNC"), entry ? "EndNormalShoulder" : "BeginNormalShoulder", -crown, -crown));
    }

    var toCurve = length("LCtoBC");
    var made = marks.Select(mark => new Mark(
      entry ? curve.Start - toCurve + mark.At : curve.End + toCurve - mark.At, mark.Type, entry, curve.Number, mark.High, mark.Low,
      mark.Type.EndsWith("NormalShoulder", StringComparison.Ordinal) || !road.HighShoulderMatches ? -shoulder : mark.High,
      road.LowShoulderFollows ? Math.Min(-shoulder, mark.Low) : -shoulder)).ToList();
    if (!entry) made.Reverse();
    return made;
  }

  private static double Slope(List<(double Station, double Slope)> corners, double station)
  {
    var after = corners.FindIndex(corner => corner.Station >= station - 1e-9);
    if (after <= 0) return corners[after < 0 ? ^1 : 0].Slope;
    var (from, to) = (corners[after - 1], corners[after]);
    return to.Station - from.Station < 1e-9 ? to.Slope : from.Slope + (to.Slope - from.Slope) * Math.Min(1, (station - from.Station) / (to.Station - from.Station));
  }

  private static string Text(double value) => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
}
