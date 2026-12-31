// FieldMath.cs - the geometry behind the field helpers, with no Autodesk types so tests/FileBoundaryHarness can check it:
// survey shots joined into breaklines by their code (SurfaceBuildCommands.cs, breaklines_from_points) and the nearest
// spot on a design line to a shot (CorridorFieldCommands.cs, edge_check). Reads numbers only; nothing here moves a point.
// Ideas from the 2026-12-29 review of nezolder/civil3d-mcp-roslyn (MIT); written fresh.
namespace Civil3DMcpPlugin;

/// <summary>One survey shot as the helpers see it.</summary>
public sealed record FieldShot(uint Number, string Description, double X, double Y, double Z);

/// <summary>Shots in the order they are joined, under the code they share (EP1).</summary>
public sealed record ShotString(string Code, IReadOnlyList<FieldShot> Shots);

/// <summary>The spot on a line nearest a shot in plan. PastEnd: the shot lies beyond the line's end, not beside it.</summary>
public sealed record NearestSpot(double X, double Y, double Z, double Distance, bool PastEnd, int Line, int Segment, double Along);

public static class FieldMath
{
  /// <summary>
  /// Joins shots into strings: the first word of a description is the code, and it belongs to one of
  /// <paramref name="codes"/> when it is that code or the code with a number after it (EP takes EP, EP1 and EP2, each its
  /// own string, but not EPX). Shots go in point-number order. A new string of the same code starts where the next shot
  /// is farther than <paramref name="maxGap"/> in plan, at a shot whose other words have <paramref name="beginWord"/>,
  /// and after one with <paramref name="endWord"/>. Two shots at one spot in plan are one vertex (the first). Strings of
  /// one shot can't be a line and come back in <c>Alone</c>.
  /// </summary>
  public static (List<ShotString> Strings, List<FieldShot> Alone) JoinByCode(
    IEnumerable<FieldShot> shots, IReadOnlyCollection<string> codes, double? maxGap, string? beginWord, string? endWord)
  {
    var strings = new List<ShotString>();
    var alone = new List<FieldShot>();
    var byCode = shots.Select(shot => (Shot: shot, Words: Words(shot.Description)))
      .Where(item => item.Words.Length > 0 && codes.Any(code => IsCode(item.Words[0], code)))
      .GroupBy(item => item.Words[0], StringComparer.OrdinalIgnoreCase)
      .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);
    foreach (var group in byCode)
    {
      var current = new List<FieldShot>();
      void Close()
      {
        if (current.Count > 1) strings.Add(new ShotString(group.Key.ToUpperInvariant(), current));
        else alone.AddRange(current);
        current = new List<FieldShot>();
      }

      foreach (var (shot, words) in group.OrderBy(item => item.Shot.Number))
      {
        var distance = current.Count > 0 ? Distance(current[^1].X, current[^1].Y, shot.X, shot.Y) : 0;
        if (current.Count > 0 && (maxGap is { } most && distance > most || Has(words, beginWord))) Close();
        if (current.Count == 0 || distance > 1e-6 || Distance(current[^1].X, current[^1].Y, shot.X, shot.Y) > 1e-6) current.Add(shot);
        if (Has(words, endWord)) Close();
      }

      Close();
    }

    return (strings, alone);
  }

  /// <summary>The spot nearest (x, y) in plan on any of <paramref name="lines"/>, or null when none has two points. A gap
  /// between two lines is a gap: nothing is measured across it.</summary>
  public static NearestSpot? Nearest(IReadOnlyList<IReadOnlyList<(double X, double Y, double Z)>> lines, double x, double y)
  {
    NearestSpot? best = null;
    for (var line = 0; line < lines.Count; line++)
    {
      var points = lines[line];
      for (var index = 1; index < points.Count; index++)
      {
        var (ax, ay, az) = points[index - 1];
        var (bx, by, bz) = points[index];
        double dx = bx - ax, dy = by - ay;
        var square = dx * dx + dy * dy;
        var raw = square < 1e-18 ? 0 : ((x - ax) * dx + (y - ay) * dy) / square;
        var along = Math.Clamp(raw, 0, 1);
        double px = ax + along * dx, py = ay + along * dy;
        var distance = Distance(px, py, x, y);
        if (best != null && distance >= best.Distance - 1e-12) continue;
        // Only past the line's own two ends; at a bend in the middle the vertex is a fair nearest spot.
        var length = Math.Sqrt(square);
        var past = index == 1 && raw * length < -1e-6 || index == points.Count - 1 && (raw - 1) * length > 1e-6;
        best = new NearestSpot(px, py, az + along * (bz - az), distance, past, line, index - 1, along);
      }
    }

    return best;
  }

  private static double Distance(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

  private static string[] Words(string description) => (description ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

  /// <summary>Whether a shot's first word is <paramref name="code"/>: EP takes EP, EP1 and EP12; EP1 takes only EP1, not
  /// EP10.</summary>
  private static bool IsCode(string word, string code) =>
    word.StartsWith(code, StringComparison.OrdinalIgnoreCase)
    && (word.Length == code.Length || !char.IsDigit(code[^1]) && word.Skip(code.Length).All(char.IsDigit));

  /// <summary>Whether the first word of a raw description is one of <paramref name="codes"/>, with or without a line number.</summary>
  public static bool HasCode(string description, IReadOnlyList<string> codes) =>
    Words(description) is { Length: > 0 } words && codes.Any(code => IsCode(words[0], code));

  private static bool Has(string[] words, string? word) =>
    !string.IsNullOrWhiteSpace(word) && words.Skip(1).Any(item => string.Equals(item, word.Trim(), StringComparison.OrdinalIgnoreCase));
}
