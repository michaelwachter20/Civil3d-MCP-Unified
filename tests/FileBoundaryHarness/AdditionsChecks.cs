// Harness checks for the math behind the additions of 2026-12-31, with answers worked out by hand: a pipe's inverts
// (PipeMath.InvertsAfter), find and replace in text with format codes (TextReplaceMath.cs), shots joined by code and the
// nearest spot on a design line (FieldMath.cs), and balance points of a mass diagram (EarthworkMath.Balance).
// Called once from Program.cs; throws InvalidOperationException on the first failure.

using Civil3DMcpPlugin;

/// <summary>The checks, in one method so Program.cs needs a single line to run them.</summary>
internal static class AdditionsChecks
{
  public static void Run()
  {
    Inverts();
    Text();
    Shots();
    Nearest();
    Balance();
  }

  private static void Must(bool holds, string what)
  {
    if (!holds) throw new InvalidOperationException($"Additions check failed: {what}.");
  }

  private static bool Near(double one, double other) => Math.Abs(one - other) < 1e-9;

  private static void Inverts()
  {
    // A 200 ft pipe from 100.00 down to 98.00 (1 %).
    void Is(double? start, double? end, double? slope, string? hold, double wantStart, double wantEnd, string what)
    {
      var (gotStart, gotEnd, problem) = PipeMath.InvertsAfter(200, 100, 98, start, end, slope, hold);
      Must(problem == null && Near(gotStart, wantStart) && Near(gotEnd, wantEnd), $"{what}: got {gotStart}, {gotEnd}, {problem}");
    }

    Is(null, null, 2, "start", 100, 96, "2 % holding the start drops the end 4 ft");
    Is(null, null, 2, "end", 102, 98, "2 % holding the end lifts the start to 102");
    Is(null, null, -0.5, "start", 100, 101, "a negative slope rises toward the end");
    Is(101, null, null, null, 101, 98, "one invert leaves the other end");
    Is(null, 97, null, "start", 100, 97, "an end invert holding the start");
    Is(101, null, 1.5, null, 101, 98, "start invert and slope set the end");
    Is(null, 95, 0.5, null, 96, 95, "end invert and slope set the start");
    Is(99, 97.5, null, null, 99, 97.5, "both inverts");

    void Refused(double? start, double? end, double? slope, string? hold, string what) =>
      Must(PipeMath.InvertsAfter(200, 100, 98, start, end, slope, hold).Problem != null, what + " should be refused");
    Refused(null, null, null, null, "nothing");
    Refused(null, null, 1, null, "a slope with no end held");
    Refused(100, 98, 1, null, "both inverts and a slope");
    Refused(100, null, null, "start", "moving the end that is held");
    Refused(null, null, 1, "middle", "an unknown end");
    Refused(double.NaN, null, null, null, "not a number");
    Must(PipeMath.InvertsAfter(0, 100, 98, null, null, 1, "start").Problem != null, "a vertical pipe has no slope");
  }

  private static void Text()
  {
    Must(TextReplaceMath.Replace("MH-1 and MH-12", "MH-1", "MH-3", false, true) is ("MH-3 and MH-12", 1), "whole word leaves MH-12");
    Must(TextReplaceMath.Replace("MH-1 and MH-12", "mh-1", "MH-3", false, false) is ("MH-3 and MH-32", 2), "any case, any place");
    Must(TextReplaceMath.Replace("Elm elm", "elm", "Oak", true, false) is ("Elm Oak", 1), "match case");
    Must(TextReplaceMath.Replace("aaaa", "aa", "a", true, false) is ("aa", 2), "a replacement isn't searched again");
    Must(TextReplaceMath.Replace("abc", "abc", "", true, false) is ("", 1), "words taken out");

    // f, H2 and P are letters of codes here, not words.
    const string styled = "{\\fArial|b1|i0|c0|p34;PHASE 1}\\P\\H2.5x;f 12";
    Must(TextReplaceMath.ReplaceInMText(styled, "f", "g", true, false) is ("{\\fArial|b1|i0|c0|p34;PHASE 1}\\P\\H2.5x;g 12", 1), "a code's letters are left alone");
    Must(TextReplaceMath.ReplaceInMText(styled, "PHASE 1", "PHASE 2", true, true) is ("{\\fArial|b1|i0|c0|p34;PHASE 2}\\P\\H2.5x;f 12", 1), "words inside a font code");
    Must(TextReplaceMath.PlainText(styled) == "PHASE 1\nf 12", "the words as read");
    // The word goes on after a colour code, so MH-1 is part of MH-12 there.
    Must(TextReplaceMath.ReplaceInMText("MH-1\\C1;2", "MH-1", "MH-3", true, true).Count == 0, "a word that goes on across a code");
    Must(TextReplaceMath.ReplaceInMText("MH-1\\C1; 2", "MH-1", "MH-3", true, true).Count == 1, "a word that ends before a code");
    // Split by a code: nothing is changed, though a reader sees the words.
    Must(TextReplaceMath.ReplaceInMText("EL\\C1;M", "ELM", "OAK", true, false) is ("EL\\C1;M", 0) && TextReplaceMath.PlainText("EL\\C1;M") == "ELM", "words split by a code stay");
    // New words can't turn into codes.
    var path = TextReplaceMath.ReplaceInMText("SEE X", "X", "C:\\Plans {A}\nB", true, false).Contents;
    Must(path == "SEE C:\\\\Plans \\{A\\}\\PB" && TextReplaceMath.PlainText(path) == "SEE C:\\Plans {A}\nB", "a path as a replacement");
    Must(TextReplaceMath.PlainText("90\\U+00B0 \\S1/2;\\~x") == "90\u00B0 1/2 x", "symbols, stacks and hard spaces");
    Must(TextReplaceMath.InlineFonts("{\\fArial Narrow|b0;a}\\Fromans.shx;b").SequenceEqual(new[] { "Arial Narrow", "romans.shx" }), "fonts written into the text");
    // Symbol codes: %%c, %%d, %%u and \U+ aren't words.
    Must(TextReplaceMath.Replace("%%uSTORM PROFILE", "STORM", "SEWER", false, true) is ("%%uSEWER PROFILE", 1), "a word after an underline code");
    Must(TextReplaceMath.Replace("8%%cPVC", "CP", "CTRL PT", false, false) is ("8%%cPVC", 0), "a code's letter isn't the start of a word");
    Must(TextReplaceMath.Replace("8%%cPVC", "PVC", "DIP", false, true) is ("8%%cDIP", 1), "a word after a diameter sign");
    Must(TextReplaceMath.Replace("AB%%uCD", "CD", "X", false, true).Count == 0 && TextReplaceMath.Replace("AB%%uCD", "ABCD", "X", false, false).Count == 0, "a word that goes on across an underline code");
    Must(TextReplaceMath.Replace("8%%c PVC", "%%C", " DIA", false, false) is ("8 DIA PVC", 1), "a code asked for by name");
    Must(TextReplaceMath.Replace("90\\U+00B0 B", "B", "X", false, false) is ("90\\U+00B0 X", 1), "a Unicode code's letters");
    Must(TextReplaceMath.Replace("50%% D", "D", "X", false, false) is ("50%% X", 1), "two percent signs and a space are no code");
    Must(TextReplaceMath.PlainLine("%%u8%%c 90%%d %%p1 5%%% %%065%%u") == "8\u2300 90\u00B0 \u00B11 5% A", "single-line symbols as read");
    Must(TextReplaceMath.ReplaceInMText("8%%c\\H1x;PVC %%d", "PVC", "DIP", false, true) is ("8%%c\\H1x;DIP %%d", 1) && TextReplaceMath.PlainText("8%%c\\~x") == "8\u2300 x", "symbols in multiline text");
    Must(TextReplaceMath.ReplaceInMText("tail\\", "tail", "x", true, false).Contents == "x\\", "a lone backslash at the end");
  }

  private static void Shots()
  {
    static FieldShot Shot(uint number, string description, double x, double y = 0) => new(number, description, x, y, 100);
    var shots = new[]
    {
      Shot(3, "EP1", 20), Shot(1, "EP1 BEG", 0), Shot(2, "ep1", 10), Shot(4, "EP2", 0, 30), Shot(5, "EP2", 10, 30),
      Shot(6, "EPX", 5), Shot(7, "TREE", 5), Shot(8, "EP1", 200), Shot(9, "EP1", 210), Shot(10, "EP1", 210), Shot(11, "", 0),
    };
    var (strings, alone) = FieldMath.JoinByCode(shots, new[] { "EP" }, 50, "BEG", "END");
    Must(alone.Count == 0 && strings.Count == 3, $"three lines, got {strings.Count}");
    Must(strings[0].Code == "EP1" && strings[0].Shots.Select(shot => shot.Number).SequenceEqual(new uint[] { 1, 2, 3 }), "EP1 in point order");
    Must(strings[1].Shots.Select(shot => shot.Number).SequenceEqual(new uint[] { 8, 9 }), "a new line after a gap over 50; a repeated spot is one vertex");
    Must(strings[2].Code == "EP2" && strings[2].Shots.Count == 2, "EP2 is a line of its own");
    Must(FieldMath.JoinByCode(shots, new[] { "EP" }, null, null, null).Strings[0].Shots.Count == 5, "no gap limit joins them all");

    var words = new[] { Shot(1, "TC BEG", 0), Shot(2, "TC", 5), Shot(3, "TC END", 10), Shot(4, "TC", 15), Shot(5, "TC BEG", 20), Shot(6, "TC", 25) };
    var numbered = new[] { "EP1", "EP10", "EP1", "ep10", "EP", "EP1 X" }.Select((text, index) => Shot((uint)index + 1, text, index * 10)).ToList();
    var (only, _) = FieldMath.JoinByCode(numbered, new[] { "EP1" }, null, null, null);
    Must(only.Count == 1 && only[0].Shots.Select(shot => shot.Number).SequenceEqual(new uint[] { 1, 3, 6 }), "EP1 takes EP1 only, not EP10");
    Must(FieldMath.HasCode("ep12 beg", new[] { "EP" }) && !FieldMath.HasCode("EPX", new[] { "EP" }) && !FieldMath.HasCode("", new[] { "EP" }), "which shots have a code");
    var (parts, single) = FieldMath.JoinByCode(words, new[] { "TC" }, null, "beg", "end");
    Must(parts.Count == 2 && parts[0].Shots.Count == 3 && parts[1].Shots.Count == 2 && single.Single().Number == 4, "begin and end words cut the line");
  }

  private static void Nearest()
  {
    var lines = new IReadOnlyList<(double, double, double)>[] { new[] { (0.0, 0.0, 100.0), (100.0, 0.0, 102.0) }, new[] { (0.0, 24.0, 100.0), (100.0, 24.0, 102.0) } };
    var beside = FieldMath.Nearest(lines, 25, 2)!;
    Must(Near(beside.X, 25) && Near(beside.Y, 0) && Near(beside.Z, 100.5) && Near(beside.Distance, 2) && !beside.PastEnd && beside.Line == 0 && Near(beside.Along, 0.25), "beside the first line");
    Must(FieldMath.Nearest(lines, 50, 23)!.Line == 1, "the nearer of two lines");
    Must(FieldMath.Nearest(lines, 103, 4) is { PastEnd: true } past && Near(past.Distance, 5), "past the end");
    var bent = new IReadOnlyList<(double, double, double)>[] { new[] { (0.0, 0.0, 10.0), (10.0, 0.0, 10.0), (10.0, 10.0, 20.0) } };
    Must(FieldMath.Nearest(bent, 13, -4) is { PastEnd: false } corner && Near(corner.Distance, 5) && Near(corner.Z, 10), "outside a corner isn't past the end");
    Must(FieldMath.Nearest(new[] { (IReadOnlyList<(double, double, double)>)new[] { (0.0, 0.0, 0.0) } }, 1, 1) == null, "one point is no line");
  }

  private static void Balance()
  {
    static List<EarthworkRow> Rows(params (double Station, double Cut, double Fill)[] areas) =>
      EarthworkMath.AverageEndArea(areas.Select(item => new StationAreas(item.Station, item.Cut, item.Fill)).ToList());

    // 100 sq ft of cut for 100 ft, then 100 of fill for 100 ft: 5,000 up to 0+50.., back to zero at the end.
    var even = Rows((0, 100, 0), (100, 100, 0), (100.0001, 0, 100), (200.0001, 0, 100));
    var (points, loops) = EarthworkMath.Balance(even);
    Must(points.Count == 1 && Math.Abs(points[0] - 200.0001) < 1e-6 && loops.Count == 1 && loops[0].Balanced && loops[0].Peak > 10000 - 1e-6, "a cut that fills the next stretch balances at its end");

    // Ordinates 0, 1000, -1000: zero halfway, then 1,000 short at the end.
    var short_ = new List<EarthworkRow> { new(0, 0, 0, 0, 0, 0, 0, 0), new(100, 0, 0, 0, 0, 0, 0, 1000), new(200, 0, 0, 0, 0, 0, 0, -1000) };
    (points, loops) = EarthworkMath.Balance(short_);
    Must(points.Count == 1 && Near(points[0], 150), "the crossing is halfway");
    Must(loops.Count == 2 && loops[0] is { Balanced: true, From: 0, Peak: 1000, PeakStation: 100 } && Near(loops[0].To, 150)
      && loops[1] is { Balanced: false, To: 200, Peak: -1000 }, "one loop up-station, one open loop short of material");
    Must(loops[0] is { Moved: 1000, LeftOver: 0 } && loops[1] is { Moved: 0, LeftOver: -1000 }, "a loop that only fills moves nothing: it is short");
    static List<EarthworkRow> Ordinates(params double[] values) => values.Select((value, index) => new EarthworkRow(index * 100, 0, 0, 0, 0, 0, 0, value)).ToList();
    Must(EarthworkMath.Balance(Ordinates(0, 1000, 300, 900, 0)).Loops is [{ Balanced: true, Moved: 1600, Peak: 1000, LeftOver: 0 }], "two humps: 1,000 and 600 moved");
    Must(EarthworkMath.Balance(Ordinates(0, 2000, 5000)).Loops is [{ Balanced: false, Moved: 0, LeftOver: 5000 }], "all cut: nothing is moved, all is left over");
    Must(EarthworkMath.Balance(Ordinates(0, -800, -300)).Loops is [{ Balanced: false, Moved: 500, LeftOver: -300, Peak: -800 }], "part of the fill is met from later cut");
    Must(EarthworkMath.Balance(Rows((0, 0, 0), (50, 0, 0), (100, 0, 0))) is { BalancePoints.Count: 0, Loops.Count: 0 }, "no earth, no balance points");
  }
}
