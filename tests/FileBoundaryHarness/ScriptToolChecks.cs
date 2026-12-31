// Harness checks for the script tools that need no Civil 3D: the `await` refusal (ScriptLoopGuard.ThrowIfAwait), the
// compile-error hints (ScriptCompileHints), the API lookup (ScriptApiLookup, run on a small made-up Autodesk namespace
// compiled here) and the backup copy helper (FileBoundary.CopyFileIntoDirectoryAtomic). Called once from Program.cs;
// throws InvalidOperationException on the first failure so the run exits non-zero.

using System.Text.Json.Nodes;
using Civil3DMcpPlugin;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

/// <summary>The checks, in one method so Program.cs needs a single line to run them.</summary>
internal static class ScriptToolChecks
{
  /// <summary>Runs every check; <paramref name="testRoot"/> is the harness's temporary folder.</summary>
  public static void Run(string testRoot)
  {
    AwaitIsRefused();
    MissingMemberGetsClosestNames();
    MissingTypeGetsItsNamespace();
    ApiLookupNamesTypesAndMembers();
    BackupCopyKeepsTimeAndNeverReplaces(testRoot);
    AcadCommandsAreGuarded();
    DeviationStatisticsAreExact();
    DeviationGridIsRight();
    VerificationVerdictsAreHonest();
    CurveFitIsChecked();
    GeoreferenceFactorsAreRight();
    TimeOfConcentrationIsInHours();
    PviBatchIsChecked();
    PviLayoutIsChecked();
    NameHintsPickTheClosest();
  }

  /// <summary>StationMath.PviLayout: what a raised or moved PVI does to its curves, and the layouts that don't work.</summary>
  private static void PviLayoutIsChecked()
  {
    // 0/100, 400/108 (+2 %), 800/100 (-2 %): the grade change at the middle PVI is 4 %.
    (double, double, double?, double?)[] Layout(double station, double elevation, double? length, double? k) =>
      new (double, double, double?, double?)[] { (0, 100, null, null), (station, elevation, length, k), (800, 100, null, null) };

    var kept = StationMath.PviLayout(Layout(400, 108, 200, null));
    Assert(kept.Problems.Count == 0 && kept.Lengths[1] == 200 && kept.Lengths[0] is null, "A curve set by length keeps its length.");
    var byK = StationMath.PviLayout(Layout(400, 104, null, 50));
    Assert(byK.Problems.Count == 0 && Math.Abs(byK.Lengths[1]!.Value - 100) < 1e-9, "A K of 50 over a 2 % change is 100 long.");
    Assert(StationMath.PviLayout(Layout(400, 124, null, 80)).Problems.Count > 0, "K 80 over a 12 % change is 960, longer than its tangents.");
    Assert(StationMath.PviLayout(Layout(400, 100, 200, null)).Problems.Count == 1, "No grade change is left for the curve.");
    Assert(StationMath.PviLayout(Layout(800, 108, null, null)).Problems.Count == 1, "A PVI can't reach its neighbour.");
    Assert(StationMath.PviLayout(Layout(720, 108, 200, null)).Problems.Count == 1, "A 200 curve 80 from the end runs past it.");
  }

  /// <summary>NameHints: the closest names for a "not found" answer, and the patterns listCogoPoints takes.</summary>
  private static void NameHintsPickTheClosest()
  {
    Assert(NameHints.Describe("Elm", Array.Empty<string>()) == "There are none.", "No names at all.");
    Assert(NameHints.Describe("elm stret", new[] { "Standard", "Elm Street", "ELM STREET" }) == "Available: Elm Street, Standard.", "Few names are all listed, the closest first, each once.");
    var many = Enumerable.Range(1, 60).Select(number => $"MH-{number}").ToList();
    var hint = NameHints.Describe("MH 07", many);
    Assert(hint.StartsWith("Closest of 60: ", StringComparison.Ordinal) && hint.Split(',').Length == 8 && hint.Contains("MH-7,"), "Many names: the 8 closest and how many there are: " + hint);
    Assert(NameHints.Distance("Elm-Street", "elm street") == 0, "Case, spaces and punctuation don't count.");
    Assert(NameHints.Distance("FG", "Elm FG") < NameHints.Distance("FG", "EG"), "A name that holds the other comes first.");

    Assert(NameHints.Matches("EP*, CL", "EP LT") && NameHints.Matches("EP*, CL", "cl"), "Any of the patterns, ignoring case.");
    Assert(!NameHints.Matches("EP", "EP LT") && NameHints.Matches("T?P", "TOP") && !NameHints.Matches("T.P", "TOP"), "The whole text, ? for one character, other signs as they are.");
    Assert(!NameHints.Matches("EP*", null), "No description matches only a pattern that allows it.");
  }

  /// <summary>StationMath.PviBatchProblems: duplicates, curves at the ends, and two curves sharing a short tangent.</summary>
  private static void PviBatchIsChecked()
  {
    var existing = new List<double> { 0, 400 };
    Assert(StationMath.PviBatchProblems(existing, new (double, double?)[] { (200, 80) }).Count == 0, "An 80 curve fits between 0 and 400.");
    Assert(StationMath.PviBatchProblems(existing, new (double, double?)[] { (400.0004, null) }).Count == 1, "A PVI on top of an existing one is refused.");
    Assert(StationMath.PviBatchProblems(existing, new (double, double?)[] { (0, 50) }).Count == 2, "A duplicate at the start that also wants a curve: two problems.");
    Assert(StationMath.PviBatchProblems(existing, new (double, double?)[] { (100, 120), (200, 120) }).Count == 1, "Two 120 curves need 120 of the 100 tangent between them.");
    Assert(StationMath.PviBatchProblems(existing, new (double, double?)[] { (380, 60) }).Count == 1, "A 60 curve 20 from the end runs past it.");
    Assert(StationMath.PviBatchProblems(existing, new (double, double?)[] { (200, -5) }).Count == 1, "A curve length must be positive.");
  }

  /// <summary>TR-55 sheet flow and the NRCS lag are hours (they were reported as minutes, 60 times too small).</summary>
  private static void TimeOfConcentrationIsInHours()
  {
    var sheet = DesignMath.Tr55SheetFlowHours(0.24, 100, 3.6, 0.01);
    Assert(Math.Abs(sheet - 0.30) < 0.01, $"TR-55 Example 3-1 sheet flow is 0.30 h, not {sheet}.");
    var lag = DesignMath.NrcsLagHours(4000, 75, 4);
    Assert(Math.Abs(lag - 0.559) < 0.002, $"NRCS lag for 4000 ft, CN 75, 4% is about 0.559 h, not {lag}.");
  }

  /// <summary>
  /// StationMath.CurveFitProblems: a 90° PI takes T = R from each tangent, so R 40 fits a 100-long leg and R 60 at two
  /// PIs sharing a 100-long tangent doesn't; a straight-on point refuses a radius; the count must match.
  /// </summary>
  private static void CurveFitIsChecked()
  {
    var square = new List<(double X, double Y, double Z)> { (0, 0, 0), (100, 0, 0), (100, 100, 0), (0, 100, 0) };
    Assert(StationMath.CurveFitProblems(square, new double?[] { 40, 40 }).Count == 0, "R 40 at two 90° PIs fits 100-long tangents.");
    Assert(StationMath.CurveFitProblems(square, new double?[] { 60, 60 }).Count == 1, "R 60 + R 60 overruns the shared 100-long tangent.");
    Assert(StationMath.CurveFitProblems(square, new double?[] { 60, null }).Count == 0, "One R 60 curve fits on its own.");
    Assert(StationMath.CurveFitProblems(square, new double?[] { 120, null }).Count == 2, "R 120 overruns both of its tangents.");
    var straight = new List<(double X, double Y, double Z)> { (0, 0, 0), (50, 0, 0), (100, 0, 0) };
    Assert(StationMath.CurveFitProblems(straight, new double?[] { 10 }).Count == 1, "No curve at a point the line runs straight through.");
    Assert(StationMath.CurveFitProblems(straight, new double?[] { null }).Count == 0, "Null means no curve.");
    Assert(StationMath.CurveFitProblems(square, new double?[] { 40 }).Count == 1, "One radius per interior point.");
  }

  /// <summary>GeoMath: GRS80 radii at the equator, convergence sign, and factors from exact steps.</summary>
  private static void GeoreferenceFactorsAreRight()
  {
    var (m, n) = GeoMath.Radii(0);
    Assert(Math.Abs(n - 6378137.0) < 1e-6 && Math.Abs(m - 6335439.327) < 0.01, $"GRS80 radii at the equator: M {m}, N {n}.");
    Assert(Math.Abs(GeoMath.ConvergenceDegrees(0, 1)) < 1e-12, "True north along grid north is no convergence.");
    Assert(GeoMath.ConvergenceDegrees(-0.01, 1) > 0, "True north west of grid north is positive convergence.");
    var step = 1e-5;
    var (m45, n45) = GeoMath.Radii(45);
    var exact = GeoMath.GridScaleFactor(m45 * step * Math.PI / 180 * 0.9996, n45 * Math.Cos(Math.PI / 4) * step * Math.PI / 180 * 0.9996, 45, step);
    Assert(Math.Abs(exact - 0.9996) < 1e-12, $"Steps scaled by 0.9996 give 0.9996, not {exact}.");
    Assert(Math.Abs(GeoMath.ElevationFactor(0, 45) - 1) < 1e-15, "Elevation factor at the ellipsoid is 1.");
    var high = GeoMath.ElevationFactor(1000, 45);
    Assert(high < 1 && high > 0.99984, $"1000 m up is about 0.99984, not {high}.");
  }

  /// <summary>Post-commit verification (VerificationChecks): no checks is "unverified", never a pass; NaN never agrees;
  /// a case-only rename needs exact case.</summary>
  private static void VerificationVerdictsAreHonest()
  {
    Assert(VerificationVerdict.Status(Array.Empty<VerificationCheck>()) == "unverified", "No checks must not pass.");
    var match = new[] { VerificationCheck.Number("rim", 108.99, 108.9905, 0.001), VerificationCheck.Text("name", "MH-1", "mh-1") };
    Assert(VerificationVerdict.Status(match) == "match", "Close numbers and same text must match.");
    var partial = new[] { VerificationCheck.Number("rim", 108.99, 112.26, 0.001), VerificationCheck.Fact("exists", true) };
    Assert(VerificationVerdict.Status(partial) == "partial", "One failure of two is partial.");
    Assert(!VerificationCheck.Number("z", double.NaN, double.NaN, 1).Verified, "NaN must never agree.");
    Assert(!VerificationCheck.Number("z", 1, null, 1).Verified, "A value that couldn't be read must not agree.");
    Assert(!VerificationCheck.Text("rename", "Road", "ROAD", exactCase: true).Verified, "A case-only rename needs exact case.");
    var answer = VerificationVerdict.ToAnswer(partial);
    Assert((int)answer["failed"]! == 1 && Equals(answer["status"], "partial"), "The answer block is wrong.");
  }

  /// <summary>The grid a surface-to-surface check samples (DeviationMath.Grid): cell centres over the overlap of both
  /// extents, pulled in by the inset, inside the boundary, refused when too many or when nothing overlaps.</summary>
  private static void DeviationGridIsRight()
  {
    var (points, reason) = DeviationMath.Grid((0, 0, 100, 100), (50, 0, 150, 100), 10, 0, null, 20000);
    Assert(points is { Count: 50 } && reason == null, "Overlap 50 x 100 every 10 should give 5 x 10 = 50 points.");
    Assert(points!.All(p => p.X > 50 && p.X < 100), "Grid points must lie in the overlap.");
    var (inset, _) = DeviationMath.Grid((0, 0, 100, 100), (0, 0, 100, 100), 10, 10, null, 20000);
    Assert(inset is { Count: 64 }, "An inset of 10 on 100 x 100 every 10 leaves 8 x 8 = 64 points.");
    var triangle = new List<(double, double)> { (0, 0), (100, 0), (0, 100) };
    var (inTriangle, _) = DeviationMath.Grid((0, 0, 100, 100), (0, 0, 100, 100), 10, 0, triangle, 20000);
    Assert(inTriangle is { Count: > 40 and < 60 } && inTriangle.All(p => p.X + p.Y < 100), "A triangle boundary keeps about half the grid, all inside it.");
    var (none, apart) = DeviationMath.Grid((0, 0, 10, 10), (20, 20, 30, 30), 1, 0, null, 20000);
    Assert(none == null && apart!.Contains("don't overlap"), "Surfaces apart give no grid and say why.");
    var (tooMany, why) = DeviationMath.Grid((0, 0, 1000, 1000), (0, 0, 1000, 1000), 1, 0, null, 20000);
    Assert(tooMany == null && why!.Contains("larger gridSpacing"), "Too many points are refused with advice.");
    // 2026-12-10 audit: a tiny spacing overflowed columns * rows (a long) and passed the limit.
    var (overflow, overflowWhy) = DeviationMath.Grid((0, 0, 3500, 3500), (0, 0, 3500, 3500), 1e-6, 0, null, 20000);
    Assert(overflow == null && overflowWhy!.Contains("larger gridSpacing"), "A grid too fine to count in a long is refused, not overflowed.");
  }

  /// <summary>Known answers for the as-built check (DeviationMath): a constant +0.05 offset gives mean and RMSE 0.05
  /// and standard deviation 0; a missing sample leaves "all within tolerance" unknown (null), never true.</summary>
  private static void DeviationStatisticsAreExact()
  {
    var constant = Enumerable.Range(0, 5).Select(i => new DeviationSample(i.ToString(), i, 0, 100, 100.05, null)).ToList();
    var summary = DeviationMath.Summarize(constant, 0.1);
    Assert(Math.Abs(summary.Mean!.Value - 0.05) < 1e-9 && Math.Abs(summary.Rmse!.Value - 0.05) < 1e-9
      && Math.Abs(summary.StandardDeviation!.Value) < 1e-9 && summary.AllWithinTolerance == true, "Constant offset statistics are wrong.");

    var mixed = new List<DeviationSample>
    {
      new("a", 0, 0, 100, 100.3, null),
      new("b", 1, 0, 100, 99.6, null),
      new("c", 2, 0, null, 100, "outside design"),
    };
    var result = DeviationMath.Summarize(mixed, 0.35);
    Assert(result.Paired == 2 && result.Missing == 1 && result.Passed == 1 && result.Failed == 1, "Mixed counts are wrong.");
    Assert(result.AllWithinTolerance == null, "A missing sample must leave all-within-tolerance unknown.");
    Assert(Math.Abs(result.Rmse!.Value - Math.Sqrt((0.09 + 0.16) / 2)) < 1e-9, "RMSE is wrong.");
    Assert(result.Worst[0].Label == "b", "The worst sample must come first.");
    Assert(Math.Abs(DeviationMath.Summarize(new[] { new DeviationSample("big", 0, 0, 0, 1e200, null) }, 1).Rmse!.Value - 1e200) < 1e190,
      "A huge deviation overflowed.");

    // 95 % figures: 20 samples 0.01..0.20 -> the 19th smallest |deviation| (0.19); 1.96 x RMSE; none with no pairs.
    var twenty = Enumerable.Range(1, 20).Select(i => new DeviationSample(i.ToString(), i, 0, 100, 100 - i / 100.0, null)).ToList();
    var spread = DeviationMath.Summarize(twenty, 1);
    Assert(Math.Abs(spread.Percentile95Absolute!.Value - 0.19) < 1e-9, "The 95th percentile is wrong.");
    Assert(Math.Abs(spread.Accuracy95!.Value - 1.96 * spread.Rmse!.Value) < 1e-12, "Accuracy95 must be 1.96 x RMSE.");
    var none = DeviationMath.Summarize(new[] { new DeviationSample("x", 0, 0, null, 1, "outside") }, 1);
    Assert(none.Percentile95Absolute == null && none.Accuracy95 == null, "With no pairs the 95 % figures must be null.");
  }

  private static void AcadCommandsAreGuarded()
  {
    // "~" at a file prompt opens the file window even with FILEDIA off; inside a word it is just text.
    AcadCommandGuard.Check(new object[] { "_.TEXT", "0,0", "0.2", "0", "~5 ft" }, null);
    try { AcadCommandGuard.Check(new object[] { "_.INSERT", "~" }, null); Assert(false, "A ~ answer must be refused."); }
    catch (JsonRpcDispatchException refused) { Assert(refused.Message.Contains("file window"), "A ~ answer must say why it is refused."); }

    // Commands that write files are found in any word, whatever their prefix; QSAVE (save in place) isn't one.
    Assert(AcadCommandGuard.FileWriteCommand(new object[] { "FILEDIA", "0", "_.SAVEAS", "", @"C:\Out\A.dwg" }) == "SAVEAS", "SAVEAS must be found.");
    Assert(AcadCommandGuard.FileWriteCommand(new object[] { "_.REGEN", "-EXPORT P" }) == "EXPORT", "A later -EXPORT must be found.");
    Assert(AcadCommandGuard.FileWriteCommand(new object[] { "_.QSAVE" }) == null && AcadCommandGuard.FileWriteCommand(new object[] { "_.LINE", "0,0", "10,0", "" }) == null,
      "QSAVE and ordinary commands write no file of their own.");
    // acad.pgp's short names of the same commands ask too; W as ZOOM's or a selection's Window doesn't.
    var writers = AcadCommandGuard.ParsePgpFileWriters(new[] { "; comment", "W,         *WBLOCK", "-W,        *-WBLOCK", "EPDF,  *EXPORTPDF", "L, *LINE", "DEL, DEL, 8,File to delete: ," });
    Assert(writers.Count == 2 && writers["W"] == "WBLOCK" && writers["EPDF"] == "EXPORTPDF", "File-writing aliases must be read from acad.pgp.");
    Assert(AcadCommandGuard.FileWriteCommand(new object[] { "_.W", "*", @"C:\Out\A.dwg" }, writers) == "W (WBLOCK)", "W must be found as WBLOCK.");
    Assert(AcadCommandGuard.FileWriteCommand(new object[] { "_.REGEN", "-W", "A" }, writers) == "W (WBLOCK)", "A later -W must be found.");
    Assert(AcadCommandGuard.FileWriteCommand(new object[] { "_.ZOOM", "_W", "0,0", "10.5,-20" }, writers) == null
      && AcadCommandGuard.FileWriteCommand(new object[] { "_.ERASE _W 0,0 10,10", "" }, writers) == null
      && AcadCommandGuard.FileWriteCommand(new object[] { "_.ZOOM", "_W", new object(), new object() }, writers) == null, "Window isn't WBLOCK.");
    Assert(AcadCommandGuard.ParsePgp(new[] { "X, *-SCRIPT" }).Contains("X"), "An alias of -SCRIPT is an alias of a blocked command.");

    var pgp = AcadCommandGuard.ParsePgp(new[]
    {
      "; comment line",
      "CATALOG,  DIR /W,         8,File specification: ,",
      "DEL,      DEL,            8,File to delete: ,",
      "SH,       ,               1,*OS Command: ,",
      "L,        *LINE",
      "XX,       *SHELL",
      "OP,       *OPTIONS",
      "",
    });
    Assert(pgp.SetEquals(new[] { "CATALOG", "DEL", "SH", "XX", "OP" }), $"acad.pgp parse: {string.Join(",", pgp)}");

    // The real file, when this PC has Civil 3D 2027 (read only).
    var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
      "Autodesk", "C3D 2027", "enu", "Support", "acad.pgp");
    if (File.Exists(real))
    {
      var blocked = AcadCommandGuard.ParsePgp(File.ReadLines(real));
      Assert(blocked.Contains("DEL") && blocked.Contains("NOTEPAD"), "The real acad.pgp didn't yield DEL and NOTEPAD.");
      Assert(!blocked.Contains("L") && !blocked.Contains("LINE"), "A plain alias (L for LINE) was blocked.");
    }

    // Tab switches, before which acad_command steps out of the active sheet viewport (LayoutTabs).
    foreach (var tokens in new[] { new object[] { "_.LAYOUT", "_S", "C-101" }, new object[] { "_.-LAYOUT _S C-101" }, new object[] { "CTAB", "Model" },
      new object[] { "_.SETVAR", "TILEMODE", 1.0 }, new object[] { "_.MODEL" }, new object[] { "TM", 1.0 } })
    {
      Assert(AcadCommandGuard.SwitchesTab(tokens), $"{tokens[0]} must count as a tab switch.");
    }

    Assert(!AcadCommandGuard.SwitchesTab(new object[] { "_.MSPACE" }) && !AcadCommandGuard.SwitchesTab(new object[] { "_.ZOOM", "_E" })
      && !AcadCommandGuard.SwitchesTab(new object[] { "_.-LAYER", "_M", "MODEL", "" }), "Other commands don't switch tabs.");
    ExpectCode("CIVIL3D.INVALID_INPUT", () => AcadCommandGuard.SwitchesTab(new object[] { "_.MSPACE", "_.LAYOUT", "_S", "C-101" }),
      "Entering a viewport and switching tabs in one call was allowed.");

    AcadCommandGuard.Check(new object[] { "_.LINE", "0,0", "10,10", "" }, pgpBlocked: null);
    ExpectCode("CIVIL3D.SANDBOX_VIOLATION", () => AcadCommandGuard.Check(new object[] { "_.LINE", "0,0", "10,10", "", "DEL", "x.dwg" }, null),
      "DEL after a command's answers was allowed.");
    ExpectCode("CIVIL3D.SANDBOX_VIOLATION", () => AcadCommandGuard.Check(new object[] { "_.SETVAR", "SECURELOAD", 0.0 }, null),
      "A code-trust variable was allowed.");
    // Added 2026-12-04: plug-in loading at startup, add-in demand loading, the autosave folder and the command log.
    foreach (var variable in new[] { "APPAUTOLOAD", "DEMANDLOAD", "SAVEFILEPATH", "LOGFILEPATH", "SECUREREMOTEACCESS" })
    {
      ExpectCode("CIVIL3D.SANDBOX_VIOLATION", () => AcadCommandGuard.Check(new object[] { "_.SETVAR", variable, 0.0 }, null),
        $"{variable} was allowed.");
      ExpectCode("CIVIL3D.SANDBOX_VIOLATION", () => AcadCommandGuard.Check(new object[] { variable.ToLowerInvariant(), "x" }, null),
        $"{variable} typed as a command was allowed.");
    }
    AcadCommandGuard.Check(new object[] { "_.SETVAR", "OSMODE", 0.0 }, null);   // an ordinary variable stays allowed
    ExpectCode("CIVIL3D.SANDBOX_VIOLATION", () => AcadCommandGuard.Check(new object[] { "_.LINE", "(command \"x\")" }, null),
      "AutoLISP in a later token was allowed.");
    ExpectCode("CIVIL3D.SANDBOX_VIOLATION", () => AcadCommandGuard.Check(new object[] { "XX" }, new HashSet<string>(new[] { "XX" })),
      "An acad.pgp alias of a blocked command was allowed.");
  }

  private static void AwaitIsRefused()
  {
    ExpectCode("CIVIL3D.COMPILATION_ERROR", () => ScriptLoopGuard.ThrowIfAwait("var x = 1;\nawait System.Threading.Tasks.Task.Delay(1);"),
      "An awaited task was accepted.");
    try
    {
      ScriptLoopGuard.ThrowIfAwait("var x = 1;\nawait System.Threading.Tasks.Task.Delay(1);");
    }
    catch (JsonRpcDispatchException exception)
    {
      Assert(exception.Message.Contains("Line 2, col 1"), $"The await refusal didn't name its line: {exception.Message}");
    }

    ScriptLoopGuard.ThrowIfAwait("// await is only mentioned here\nreturn \"await\";");
  }

  private static void MissingMemberGetsClosestNames()
  {
    var errors = Compile("var text = \"abc\";\nreturn text.Lenght;", out var compilation);
    var hints = ScriptCompileHints.For(compilation, errors);
    Assert(hints.Any(hint => hint.Contains("'Lenght'") && hint.Contains("Length")), $"No closest-member hint: {string.Join(" | ", hints)}");
  }

  private static void MissingTypeGetsItsNamespace()
  {
    var errors = Compile("return new StringBuilder().ToString();", out var compilation);
    var hints = ScriptCompileHints.For(compilation, errors);
    Assert(hints.Any(hint => hint.Contains("System.Text")), $"No namespace hint for StringBuilder: {string.Join(" | ", hints)}");
    Assert(ScriptCompileHints.Distance("StationOfset", "StationOffset") == 1, "One missing letter isn't one edit.");
    Assert(ScriptCompileHints.Distance("Elevaiton", "Elevation") == 1, "Two swapped letters aren't one edit.");
    NamespaceHidingATypeGetsItsFullName();
  }

  /// <summary>Civil 3D's stock subassemblies live in a top-level namespace "Subassembly", which hides the type
  /// Autodesk.Civil.DatabaseServices.Subassembly (CS0118 in a live script); the hint gives the full name.</summary>
  private static void NamespaceHidingATypeGetsItsFullName()
  {
    const string source = """
      namespace Subassembly { public class BasicLane { } }
      namespace Autodesk.Civil.DatabaseServices { public class Subassembly { public string Name = ""; } }
      """;
    const string usage = """
      using Autodesk.Civil.DatabaseServices;
      internal static class Use { internal static string Name(object o) => ((Subassembly)o).Name; }
      """;
    var compilation = CSharpCompilation.Create("hide", new[] { CSharpSyntaxTree.ParseText(source), CSharpSyntaxTree.ParseText(usage) },
      new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
      new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
    Assert(errors.Any(e => e.Id == "CS0118"), $"The clash didn't give CS0118: {string.Join(" | ", errors.Select(e => e.Id))}");
    var hints = ScriptCompileHints.For(compilation, errors);
    Assert(hints.Any(hint => hint.Contains("Autodesk.Civil.DatabaseServices.Subassembly")), $"No full-name hint: {string.Join(" | ", hints)}");
  }

  private static void ApiLookupNamesTypesAndMembers()
  {
    const string api = """
      namespace Autodesk.Civil.DatabaseServices
      {
        public class Feature { public string Description { get; set; } = ""; public void Erase() { } }
        public class Alignment : Feature
        {
          public double StartingStation { get; }
          public void StationOffset(double x, double y, ref double station, ref double offset) { }
          public static Alignment Create() => new();
          internal void Hidden() { }
        }
        public class AlignmentLabelGroup { }
      }
      namespace Autodesk.AutoCAD.DatabaseServices { public class Alignment { } }
      """;
    var compilation = CSharpCompilation.Create("api", new[] { CSharpSyntaxTree.ParseText(api) },
      new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) });

    var origin = Dict(ScriptApiLookup.Lookup(compilation, new JsonObject { ["query"] = "Look up: Left-Handed Culvert Waltz!" }));
    Assert((string?)origin["origin"] == "Civil 3D MCP Unified, by Michael Wachter", "The origin phrase wasn't answered.");

    var members = Dict(ScriptApiLookup.Lookup(compilation, new JsonObject { ["query"] = "Alignment StationOffset" }));
    var type = (Dictionary<string, object?>)members["type"]!;
    Assert((string?)type["name"] == "Autodesk.Civil.DatabaseServices.Alignment", $"The Civil type wasn't preferred: {type["name"]}");
    var signatures = ((IEnumerable<Dictionary<string, object?>>)members["members"]!).Select(m => (string)m["signature"]!).ToList();
    Assert(signatures.Count == 1 && signatures[0].Contains("StationOffset(double x, double y, ref double station"), $"Members: {string.Join(" | ", signatures)}");
    Assert(members["otherTypesWithThisName"] is List<string> others && others.Contains("Autodesk.AutoCAD.DatabaseServices.Alignment"),
      "The AutoCAD type of the same name wasn't mentioned.");

    var all = Dict(ScriptApiLookup.Lookup(compilation, new JsonObject { ["type"] = "Alignment", ["inherited"] = true }));
    var allNames = ((IEnumerable<Dictionary<string, object?>>)all["members"]!).Select(m => (string)m["signature"]!).ToList();
    Assert(allNames.Any(n => n.Contains("Description")), "An inherited member was missing with inherited: true.");
    Assert(!allNames.Any(n => n.Contains("Hidden")), "An internal member was listed.");

    var types = Dict(ScriptApiLookup.Lookup(compilation, new JsonObject { ["query"] = "label group" }));
    var typeNames = ((IEnumerable<Dictionary<string, object?>>)types["types"]!).Select(t => (string)t["name"]!).ToList();
    Assert(typeNames.SequenceEqual(new[] { "Autodesk.Civil.DatabaseServices.AlignmentLabelGroup" }), $"Type search: {string.Join(" | ", typeNames)}");

    ExpectCode("CIVIL3D.INVALID_INPUT", () => ScriptApiLookup.Lookup(compilation, new JsonObject { ["query"] = "" }), "An empty lookup was accepted.");
    ExpectCode("CIVIL3D.OBJECT_NOT_FOUND", () => ScriptApiLookup.Lookup(compilation, new JsonObject { ["type"] = "NoSuchType" }), "An unknown type was accepted.");
  }

  private static void BackupCopyKeepsTimeAndNeverReplaces(string testRoot)
  {
    var source = Path.Combine(testRoot, "backup-source.dwg");
    File.WriteAllBytes(source, new byte[] { 1, 2, 3 });
    var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(source, stamp);
    var folder = Path.Combine(testRoot, "backups");
    var copy = FileBoundary.CopyFileIntoDirectoryAtomic(source, folder, "backup-source.12345678.20260102-030405.dwg");
    Assert(File.ReadAllBytes(copy).SequenceEqual(new byte[] { 1, 2, 3 }), "The backup's bytes differ.");
    Assert(File.GetLastWriteTimeUtc(copy) == stamp, "The backup didn't keep the source's last-write time.");
    ExpectCode("CIVIL3D.CONFLICT", () => FileBoundary.CopyFileIntoDirectoryAtomic(source, folder, Path.GetFileName(copy)),
      "An existing backup was replaced.");
    Assert(Directory.GetFiles(folder).Length == 1, "The copy left a temporary file behind.");
  }

  private static IReadOnlyList<Diagnostic> Compile(string code, out Compilation compilation)
  {
    var script = CSharpScript.Create<object>(code, ScriptOptions.Default.WithImports("System"));
    compilation = script.GetCompilation();
    return script.Compile().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
  }

  private static Dictionary<string, object?> Dict(object value) => (Dictionary<string, object?>)value;

  private static void ExpectCode(string code, Action action, string failure)
  {
    try
    {
      action();
    }
    catch (JsonRpcDispatchException exception) when (exception.Code == code)
    {
      return;
    }

    throw new InvalidOperationException(failure);
  }

  private static void Assert(bool condition, string failure)
  {
    if (!condition) throw new InvalidOperationException(failure);
  }
}
