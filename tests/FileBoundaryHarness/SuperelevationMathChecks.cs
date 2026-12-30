// Harness checks for the superelevation calculation (Civil3D-MCP-Plugin/SuperelevationMath.cs), with answers worked out
// by hand on a made-up criteria file (round numbers, not a real standard). Called once from Program.cs; throws
// InvalidOperationException on the first failure.

using Civil3DMcpPlugin;
using Curve = Civil3DMcpPlugin.SuperelevationMath.Curve;
using Road = Civil3DMcpPlugin.SuperelevationMath.Road;
using Table = Civil3DMcpPlugin.SuperelevationMath.Table;

/// <summary>The checks, in one method so Program.cs needs a single line to run them.</summary>
internal static class SuperelevationMathChecks
{
  private const string File = """
    <?xml version="1.0"?>
    <Civil3DRoadwayDesignStandards xmlns="urn:made-up"><Units><Imperial speedUnit="milesPerHour" /></Units><Alignments>
      <SuperelevationAttainmentMethods>
        <SuperelevationAttainmentMethod name="Crowned"><TransitionStyleStandard>
          <TransitionFormula type="LCtoFS" formula="{t}" /><TransitionFormula type="LCtoBC" formula="{p}*{t}" />
          <TransitionFormula type="NCtoLC" formula="{t}*{c}/{e}" /><TransitionFormula type="LCtoRC" formula="{t}*{c}/{e}" />
          <TransitionFormula type="NStoNC" formula="{t}*({s}-{c})/{e}" />
        </TransitionStyleStandard></SuperelevationAttainmentMethod>
        <SuperelevationAttainmentMethod name="Planar"><TransitionStylePlanar /></SuperelevationAttainmentMethod>
      </SuperelevationAttainmentMethods>
      <SuperelevationTables>
        <SuperelevationTable name="Made up 8%"><SuperelevationTypeByTable>
          <SuperelevationDesignSpeed speed="50"><SuperelevationRate radius="5000" eRate="NC" /><SuperelevationRate radius="4000" eRate="RC" />
            <SuperelevationRate radius="2000" eRate="4.0" /><SuperelevationRate radius="1000" eRate="7.8" /><SuperelevationRate radius="1000" eRate="8.0" /></SuperelevationDesignSpeed>
          <TransitionLengthTables><TransitionLengthTable name="2 Lane"><TransitionLengthTypeByTable>
            <TransitionLengthDesignSpeed speed="50"><TransitionLength radius="5000" tLength="50" /><TransitionLength radius="4000" tLength="50" />
              <TransitionLength radius="2000" tLength="100" /><TransitionLength radius="1000" tLength="195" /><TransitionLength radius="1000" tLength="200" /></TransitionLengthDesignSpeed>
          </TransitionLengthTypeByTable></TransitionLengthTable></TransitionLengthTables>
        </SuperelevationTypeByTable></SuperelevationTable>
        <SuperelevationTable name="By formula"><SuperelevationTypeByFormula /></SuperelevationTable>
      </SuperelevationTables>
    </Alignments></Civil3DRoadwayDesignStandards>
    """;

  public static void Run()
  {
    // The file: what it offers, and the row each radius takes.
    var file = SuperelevationCriteria.Parse(new StringReader(File));
    Is(file.Imperial && file.RateTables.Single() == "Made up 8%" && file.CrownedMethods.Single() == "Crowned", "Only what can be used is offered.");
    Is(file.TransitionTables("made up 8%").Single() == "2 Lane", "Names match whatever their case.");
    SuperelevationRate Rate(double radius, double speed = 50) => file.Rate("Made up 8%", "2 Lane", speed, radius, 2);
    Is(Rate(6000).NormalCrown && Rate(5000).NormalCrown, "A flat curve keeps its normal crown.");
    Is(Rate(4999) is { NormalCrown: false, Percent: 2, TransitionLength: 50, TableRadius: 4000 }, "RC is the normal crown's own slope.");
    Is(Rate(3999) is { Percent: 4, TransitionLength: 100 }, "Between two rows, the steeper one.");
    Is(Rate(1000) is { Percent: 8, TransitionLength: 200 } && Rate(999.9999999) is { Percent: 8 }, "A radius on a row takes that row, the steeper of two alike.");
    Is(file.Rate("Made up 8%", "2 Lane", 50, 2000, 5).Percent == 5, "Never flatter than the normal crown.");
    Refused(() => Rate(999), "smallest");
    Refused(() => Rate(2000, 45), "it lists 50");
    Refused(() => file.Rate("Other", "2 Lane", 50, 2000, 2), "Made up 8%");
    Refused(() => SuperelevationCriteria.Parse(new StringReader("<Other />")), "isn't a Civil 3D roadway");
    Refused(() => SuperelevationCriteria.Parse(new StringReader("not xml")), "can't be read");

    // Formulas, as the criteria files write them.
    var letters = new Dictionary<char, double> { ['t'] = 200, ['c'] = 2, ['e'] = 8, ['s'] = 5, ['p'] = 0.6 };
    double Worked(string formula) => SuperelevationCriteria.Evaluate(formula, letters);
    Is(Near(Worked("{t}*{c}/{e}"), 50) && Near(Worked("{t}*({s}-{c})/{e}"), 75) && Near(Worked("{t}-{t}*{c}/{e}"), 150), "Times and divide go first, left to right.");
    Is(Near(Worked("3*{c}^2/-{e} + 1.5"), 0) && Near(Worked("{t}*({p}-{c}/{e})"), 70), "Powers, minus signs and brackets.");
    foreach (var bad in new[] { "", "{x}", "{t", "2+", "(2", "2)", "sqrt(4)", "1/0" }) Refused(() => Worked(bad), "can't be worked out");

    // One right-hand curve from 1000 to 2000 at 8 %, runoff 200 with 60 % of it ahead of the curve, crown 2 %, shoulders 5 %.
    // Level crown 1000 - 120 = 880; normal crown 50 before it; reverse crown 50 after it; full super at 1080; the high
    // shoulder starts up 75 before the normal crown ends; the low one is met at 5/8 of the runoff.
    Table Worked2(Road road, params Curve[] curves) => SuperelevationMath.Stations(road, curves, (curve, share) => file.Lengths("Crowned",
      new Dictionary<char, double> { ['t'] = curve.TransitionLength, ['c'] = road.NormalCrown, ['s'] = road.Shoulder, ['e'] = curve.Rate, ['p'] = share }));
    var road = new Road(0, 3000, 2, 5, true, true);
    var one = Worked2(road, new Curve(1, 1000, 2000, true, 8, 200, 0.6, 0.6));
    Is(one.Problems.Count == 0 && one.Warnings.Count == 0, "Nothing stands in the way of one curve.");
    Rows(one,
      "0 BeginAlignment -2 -2 -5 -5", "755 EndNormalShoulder -2 -2 -5 -5", "830 EndNormalCrown -2 -2 -2 -5", "880 LevelCrown 0 -2 0 -5",
      "930 ReverseCrown 2 -2 2 -5", "1005 LowShoulderMatch 5 -5 5 -5", "1080 BeginFullSuper 8 -8 8 -8", "1920 EndFullSuper 8 -8 8 -8",
      "1995 LowShoulderMatch 5 -5 5 -5", "2070 ReverseCrown 2 -2 2 -5", "2120 LevelCrown 0 -2 0 -5", "2170 BeginNormalCrown -2 -2 -2 -5",
      "2245 BeginNormalShoulder -2 -2 -5 -5", "3000 EndAlignment -2 -2 -5 -5");
    Is(one.Rows[1].Entry == true && one.Rows[7].Entry == false && one.Rows[0].Entry == null, "Each station knows its transition.");

    // The other hand swaps the sides; shoulders left alone stay put; at reverse crown the full rate is the crown itself.
    var left = Worked2(road with { HighShoulderMatches = false, LowShoulderFollows = false }, new Curve(1, 1000, 2000, false, 2, 50, 1, 1));
    Rows(left, "0 BeginAlignment -2 -2 -5 -5", "900 EndNormalCrown -2 -2 -5 -5", "950 LevelCrown -2 0 -5 -5", "1000 BeginFullSuper -2 2 -5 -5",
      "2000 EndFullSuper -2 2 -5 -5", "2050 LevelCrown -2 0 -5 -5", "2100 BeginNormalCrown -2 -2 -5 -5", "3000 EndAlignment -2 -2 -5 -5");

    // A reverse curve 300 on: each needs 170 of tangent, so they overlap and turn straight from 8 % to 8 % the other way.
    // 1920 to 2380 is 460, more than the 400 two runoffs take. At 100 it is 260: faster than the tables, said but not refused.
    var lanes = road with { End = 4000, HighShoulderMatches = false, LowShoulderFollows = false };
    var reverse = Worked2(lanes, new Curve(1, 1000, 2000, true, 8, 200, 0.6, 0.6), new Curve(2, 2300, 3300, false, 8, 200, 0.6, 0.6));
    Is(reverse.Problems.Count == 0 && !reverse.Warnings.Single().Contains("faster") && reverse.Rows.Count == 12, "The stations between the two are left out.");
    Is(Said(reverse, 5) == "1920 EndFullSuper 8 -8 -5 -5" && Said(reverse, 6) == "2380 BeginFullSuper -8 8 -5 -5", "Full super to full super.");
    var close = Worked2(lanes, new Curve(1, 1000, 2000, true, 8, 200, 0.6, 0.6), new Curve(2, 2100, 3100, false, 8, 200, 0.6, 0.6));
    Is(close.Problems.Count == 0 && close.Warnings.Single().Contains("over 260") && close.Warnings[0].Contains("need 400"), "A quick turn is said, with what it needs.");

    // Two curves the same way, touching, 8 % then 4 %: the rate changes over what is left of both runoffs, 80 + 40.
    var compound = Worked2(lanes, new Curve(1, 1000, 2000, true, 8, 200, 0.6, 0.6), new Curve(2, 2000, 3000, true, 4, 100, 0.6, 0.6));
    Is(compound.Problems.Count == 0 && !compound.Warnings.Single().Contains("faster"), "4 % over 120 is slower than the tables' 4 % in 100.");
    Is(Said(compound, 5) == "1920 EndFullSuper 8 -8 -5 -5" && Said(compound, 6) == "2040 BeginFullSuper 4 -4 -5 -5", "One rate to the other.");
    Is(Worked2(lanes, new Curve(1, 1000, 2000, true, 8, 200, 1, 1), new Curve(2, 2000, 3000, false, 8, 200, 1, 1)).Problems.Single().Contains("no room"), "All of it on the tangent leaves no room.");

    // Room for the lanes (30 apart) but not for the shoulders: the transitions still cross, so they are left out as well.
    foreach (var right in new[] { true, false })
    {
      var near = Worked2(road with { End = 4000 }, new Curve(1, 1000, 2000, true, 8, 200, 0.6, 0.6), new Curve(2, 2370, 3370, right, 8, 200, 0.6, 0.6));
      Is(near.Problems.Count == 0 && near.Warnings.Single().Contains("over 530") && !near.Warnings[0].Contains("faster"), "530 is more than two runoffs, and it is said.");
      Is(Said(near, 7) == "1920 EndFullSuper 8 -8 8 -8" && Said(near, 8) == (right ? "2450 BeginFullSuper 8 -8 8 -8" : "2450 BeginFullSuper -8 8 -8 8"), "Full super to full super, shoulders too.");
    }

    var apart = Worked2(road with { End = 4000 }, new Curve(1, 1000, 2000, true, 8, 200, 0.6, 0.6), new Curve(2, 2491, 3491, false, 8, 200, 0.6, 0.6));
    Is(apart.Warnings.Count == 0 && Said(apart, 12) == "2245 BeginNormalShoulder -2 -2 -5 -5" && Said(apart, 13) == "2246 EndNormalShoulder -2 -2 -5 -5", "With room for both, each keeps its own.");

    // What can't be: a curve shorter than its transitions, and one too near an end of the alignment.
    Is(Worked2(road, new Curve(1, 1000, 1150, true, 8, 200, 0.6, 0.6)).Problems.Single().Contains("too short"), "Full super must be reached.");
    Is(Worked2(road, new Curve(1, 200, 1000, true, 8, 200, 0.6, 0.6)).Problems.Single().Contains("before the alignment"), "Not before the start.");
    Is(Worked2(road, new Curve(1, 1000, 2900, true, 8, 200, 0.6, 0.6)).Problems.Single().Contains("past the alignment"), "Not past the end.");
  }

  private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;

  private static string Said(Table table, int index)
  {
    var row = table.Rows[index];
    return FormattableString.Invariant($"{R(row.Station)} {row.Type} {R(row.LeftLane)} {R(row.RightLane)} {R(row.LeftShoulder)} {R(row.RightShoulder)}");
    static double R(double value) => Math.Round(value, 4) + 0.0;
  }

  private static void Rows(Table table, params string[] wanted)
  {
    var got = Enumerable.Range(0, table.Rows.Count).Select(index => Said(table, index)).ToArray();
    Is(got.SequenceEqual(wanted), $"Expected\n{string.Join("\n", wanted)}\ngot\n{string.Join("\n", got)}");
  }

  private static void Refused(Action action, string words)
  {
    try
    {
      action();
    }
    catch (JsonRpcDispatchException refusal) when (refusal.Message.Contains(words, StringComparison.Ordinal))
    {
      return;
    }

    throw new InvalidOperationException($"Superelevation: should have been refused saying '{words}'.");
  }

  private static void Is(bool holds, string what)
  {
    if (!holds) throw new InvalidOperationException($"Superelevation: {what}");
  }
}
