// NameHints.cs - picks the names closest to one that isn't in the drawing, for the "not found" answers
// (LookupUtils.NotFound), and matches the simple * and ? patterns listCogoPoints takes. No Autodesk types, so
// tests/FileBoundaryHarness tests it. Idea from the review of other Civil 3D servers, 2026-12-29.
using System.Text.RegularExpressions;

namespace Civil3DMcpPlugin;

/// <summary>Closest names and simple name patterns.</summary>
internal static class NameHints
{
  /// <summary>Up to this many names are all listed; with more, only the closest <see cref="Closest"/>.</summary>
  private const int ListAllUpTo = 25;
  private const int Closest = 8;

  /// <summary>
  /// What there is instead of <paramref name="name"/>: "Available: ..." with every name (closest first) when there are
  /// at most 25, else the 8 closest and how many there are in all, or "There are none."
  /// </summary>
  internal static string Describe(string name, IEnumerable<string> available)
  {
    var names = available.Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    if (names.Count == 0) return "There are none.";
    var ranked = names.Select((item, index) => (item, index, distance: Distance(name, item)))
      .OrderBy(entry => entry.distance).ThenBy(entry => entry.index).Select(entry => entry.item).ToList();
    return names.Count <= ListAllUpTo
      ? $"Available: {string.Join(", ", ranked)}."
      : $"Closest of {names.Count}: {string.Join(", ", ranked.Take(Closest))}.";
  }

  /// <summary>
  /// How far apart two names are, 0 for the same letters and digits (case, spaces and punctuation don't count). A name
  /// that holds the other comes before one that is only spelled alike.
  /// </summary>
  internal static double Distance(string left, string right)
  {
    var (a, b) = (Plain(left), Plain(right));
    if (a == b) return 0;
    if (a.Length == 0 || b.Length == 0) return 2;
    var longest = Math.Max(a.Length, b.Length);
    if (a.Contains(b) || b.Contains(a)) return 0.5 * Math.Abs(a.Length - b.Length) / longest;
    return 0.5 + (double)Edits(a, b) / longest;
  }

  /// <summary>
  /// True when <paramref name="text"/> matches one of the comma-separated <paramref name="patterns"/>, whole and
  /// ignoring case; * stands for any characters and ? for one.
  /// </summary>
  internal static bool Matches(string patterns, string? text) =>
    patterns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(pattern =>
      Regex.IsMatch((text ?? string.Empty).Trim(), "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1)));

  /// <summary>True for a name with the number Civil 3D adds when a name is taken: "EG (1)". Its own numbering, "Pipe - (1)",
  /// isn't one.</summary>
  internal static bool LooksRenamed(string name) => Regex.IsMatch(name, @"[^\s-] \([1-9]\d*\)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

  private static string Plain(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

  /// <summary>The fewest single-letter changes that turn one text into the other (Levenshtein).</summary>
  private static int Edits(string a, string b)
  {
    var previous = Enumerable.Range(0, b.Length + 1).ToArray();
    for (var i = 1; i <= a.Length; i++)
    {
      var current = new int[b.Length + 1];
      current[0] = i;
      for (var j = 1; j <= b.Length; j++)
      {
        current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
      }

      previous = current;
    }

    return previous[b.Length];
  }
}
