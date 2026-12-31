// TextReplaceMath.cs - finding and replacing words in AutoCAD text (TextCommands.cs), with no Autodesk types so the .NET
// harness (tests/FileBoundaryHarness) can check it. The hard part is multiline text: its contents carry format codes
// (\fArial|b1; \H2.5x; \P {...}) mixed in with the words, so a plain string replace of "f" or "H2" would break the
// format, and a word whose letters are split by a code can't be replaced without losing that code. Words are therefore
// changed only between codes, and the caller is told how many matches a code splits.
// Both kinds of text also have symbol codes (%%c a diameter, %%d a degree, %%u underline on and off, \U+00B0): their letters
// aren't words either, unless the words looked for have a %% code themselves.
// Idea of a drawing-wide find and replace with a preview: Jjo37/new-acad (MIT; review of 2026-12-29); written fresh.
using System.Text;

namespace Civil3DMcpPlugin;

/// <summary>Find and replace in single-line text and in multiline text with its format codes left alone.</summary>
public static class TextReplaceMath
{
  /// <summary>Codes that are one letter after the backslash; the rest of the known ones run to a semicolon.</summary>
  private const string SingleLetterCodes = "PpNXLlOoKk~";
  private const string CodesToSemicolon = "ACcFfHQTWS";

  /// <summary>
  /// <paramref name="text"/> with every <paramref name="find"/> replaced, and how many there were. <paramref name="wholeWord"/>
  /// needs something other than a letter, digit or underscore on both sides, so "MH-1" isn't found inside "MH-12".
  /// </summary>
  public static (string Text, int Count) Replace(string text, string find, string replacement, bool matchCase, bool wholeWord) =>
    Replace(text, find, replacement, matchCase, wholeWord, "", "");

  /// <summary>As above, with the letter on each side of <paramref name="text"/> (across a format code) for the whole-word test.</summary>
  private static (string Text, int Count) Replace(string text, string find, string replacement, bool matchCase, bool wholeWord, string before, string after)
  {
    if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(find)) return (text ?? "", 0);
    var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    var marks = Marks(text);
    var wantsCodes = find.Contains("%%", StringComparison.Ordinal) || find.Contains("\\U+", StringComparison.Ordinal);
    var result = new StringBuilder(text.Length);
    var count = 0;
    var from = 0;
    while (from <= text.Length - find.Length)
    {
      var at = text.IndexOf(find, from, comparison);
      if (at < 0) break;
      var inCode = !wantsCodes && Array.FindIndex(marks, at, find.Length, mark => mark != Mark.Word) >= 0;
      if (inCode || wholeWord && !StandsAlone(text, marks, at, find.Length, before, after))
      {
        result.Append(text, from, at - from + 1);
        from = at + 1;
        continue;
      }

      result.Append(text, from, at - from).Append(replacement);
      from = at + find.Length;
      count++;
    }

    result.Append(text, from, text.Length - from);
    return (result.ToString(), count);
  }

  /// <summary>
  /// The same for multiline text <paramref name="contents"/> (codes and all): only the words between codes change, and
  /// the new words are written so they can't turn into codes (a backslash or brace is escaped, a line break becomes \P).
  /// </summary>
  public static (string Contents, int Count) ReplaceInMText(string contents, string find, string replacement, bool matchCase, bool wholeWord)
  {
    if (string.IsNullOrEmpty(contents) || string.IsNullOrEmpty(find)) return (contents ?? "", 0);
    var escapedFind = Escape(find);
    var escapedReplacement = Escape(replacement);
    var result = new StringBuilder(contents.Length);
    var count = 0;
    var runs = Runs(contents);
    for (var index = 0; index < runs.Count; index++)
    {
      var (text, isCode) = runs[index];
      if (isCode)
      {
        result.Append(text);
        continue;
      }

      // A word can go on across a code ("MH-1", a colour code, then "2"), so the letter on each side counts too.
      var changed = Replace(text, escapedFind, escapedReplacement, matchCase, wholeWord, NextTo(runs, index, -1), NextTo(runs, index, 1));
      result.Append(changed.Text);
      count += changed.Count;
    }

    return (result.ToString(), count);
  }

  /// <summary>The words of multiline text as a reader sees them: codes gone, \P a line break, escapes undone.</summary>
  public static string PlainText(string contents)
  {
    var result = new StringBuilder(contents.Length);
    foreach (var (text, isCode) in Runs(contents))
    {
      if (isCode)
      {
        if (text is "\\P" or "\\N" or "\\X") result.Append('\n');
        else if (text == "\\~") result.Append(' ');
        else if (text.StartsWith("\\S", StringComparison.Ordinal)) result.Append(text[2..].TrimEnd(';').Replace('^', '/').Replace('#', '/'));
        else if (text.StartsWith("\\U+", StringComparison.Ordinal)
                 && int.TryParse(text.AsSpan(3), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var code))
        {
          result.Append((char)code);
        }

        continue;
      }

      result.Append(Symbols(text, escaped: true));
    }

    return result.ToString();
  }

  /// <summary>Single-line text as a reader sees it: %%c a diameter sign, %%d a degree sign, %%u and the like gone.</summary>
  public static string PlainLine(string text) => Symbols(text, escaped: false);

  private static string Symbols(string text, bool escaped)
  {
    var marks = Marks(text);
    var result = new StringBuilder(text.Length);
    for (var index = 0; index < text.Length; index++)
    {
      if (marks[index] == Mark.Word)
      {
        if (escaped && text[index] == '\\' && index + 1 < text.Length) index++;
        result.Append(text[index]);
        continue;
      }

      var length = CodeLength(text, index);
      if (marks[index] == Mark.Symbol)
      {
        result.Append(char.ToLowerInvariant(text[index + 2]) switch
        {
          _ when text[index] == '\\' => (char)int.Parse(text.AsSpan(index + 3, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture),
          'c' => '\u2300',
          'd' => '\u00B0',
          'p' => '\u00B1',
          '%' => '%',
          _ => (char)int.Parse(text.AsSpan(index + 2, 3), System.Globalization.CultureInfo.InvariantCulture),
        });
      }

      index += length - 1;
    }

    return result.ToString();
  }

  /// <summary>What a letter of the text is part of: a word, a code that draws a symbol, or one that only switches
  /// underline, overline or strikethrough on or off.</summary>
  private enum Mark : byte { Word, Symbol, Switch }

  private static Mark[] Marks(string text)
  {
    var marks = new Mark[text.Length];
    for (var index = 0; index < text.Length; index++)
    {
      var length = CodeLength(text, index);
      if (length == 0) continue;
      Array.Fill(marks, text[index] == '%' && "uokUOK".Contains(text[index + 2]) ? Mark.Switch : Mark.Symbol, index, length);
      index += length - 1;
    }

    return marks;
  }

  /// <summary>How long the symbol code starting at <paramref name="at"/> is, or 0 when none does.</summary>
  private static int CodeLength(string text, int at)
  {
    if (text[at] == '\\')
    {
      return at + 6 < text.Length && text[at + 1] == 'U' && text[at + 2] == '+' && (at == 0 || text[at - 1] != '\\')
        && text.AsSpan(at + 3, 4).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0 ? 7 : 0;
    }

    if (text[at] != '%' || at + 2 >= text.Length || text[at + 1] != '%') return 0;
    if ("cdpuokCDPUOK%".Contains(text[at + 2])) return 3;
    return at + 4 < text.Length && char.IsAsciiDigit(text[at + 2]) && char.IsAsciiDigit(text[at + 3]) && char.IsAsciiDigit(text[at + 4]) ? 5 : 0;
  }

  /// <summary>The font names written into multiline text itself (\fArial|b0|i0; and \Fromans.shx;), which a text style's
  /// font says nothing about.</summary>
  public static IEnumerable<string> InlineFonts(string contents)
  {
    foreach (var (text, isCode) in Runs(contents))
    {
      if (!isCode || !(text.StartsWith("\\f", StringComparison.Ordinal) || text.StartsWith("\\F", StringComparison.Ordinal))) continue;
      var name = text[2..].TrimEnd(';').Split('|')[0].Trim();
      if (name.Length > 0) yield return name;
    }
  }

  /// <summary>The contents cut into words and codes. Escaped characters (\\ \{ \}) are words; the braces that group are codes.</summary>
  private static List<(string Text, bool IsCode)> Runs(string contents)
  {
    var runs = new List<(string, bool)>();
    var words = new StringBuilder();
    void Code(string code)
    {
      if (words.Length > 0) runs.Add((words.ToString(), false));
      words.Clear();
      runs.Add((code, true));
    }

    for (var index = 0; index < contents.Length; index++)
    {
      var letter = contents[index];
      if (letter is '{' or '}')
      {
        Code(letter.ToString());
        continue;
      }

      if (letter != '\\' || index + 1 >= contents.Length)
      {
        words.Append(letter);
        continue;
      }

      var next = contents[index + 1];
      if (next is '\\' or '{' or '}')
      {
        words.Append(letter).Append(next);
        index++;
        continue;
      }

      if (next == 'U' && index + 6 < contents.Length && contents[index + 2] == '+')
      {
        Code(contents.Substring(index, 7));
        index += 6;
        continue;
      }

      // \p is a paragraph code that runs to a semicolon (\pi1,l2;); \P is a line break on its own.
      if (CodesToSemicolon.Contains(next) || next == 'p')
      {
        var end = contents.IndexOf(';', index + 2);
        if (end < 0) end = contents.Length - 1;
        Code(contents.Substring(index, end - index + 1));
        index = end;
        continue;
      }

      if (SingleLetterCodes.Contains(next))
      {
        Code(contents.Substring(index, 2));
        index++;
        continue;
      }

      words.Append(letter);
    }

    if (words.Length > 0) runs.Add((words.ToString(), false));
    return runs;
  }

  /// <summary>The letter touching run <paramref name="index"/> across the codes on one side, or nothing where a line
  /// break, a stack or the end of the text is in between.</summary>
  private static string NextTo(List<(string Text, bool IsCode)> runs, int index, int step)
  {
    for (var at = index + step; at >= 0 && at < runs.Count; at += step)
    {
      var (text, isCode) = runs[at];
      if (!isCode)
      {
        // The run's own letter at that end; a symbol there is no letter, and a run of switches only is looked past.
        var marks = Marks(text);
        var spot = step > 0 ? 0 : text.Length - 1;
        while (spot >= 0 && spot < text.Length && marks[spot] == Mark.Switch) spot += step;
        if (spot < 0 || spot >= text.Length) continue;
        return marks[spot] == Mark.Symbol ? "" : text[spot].ToString();
      }

      if (text is "\\P" or "\\N" or "\\X" or "\\~" || text.StartsWith("\\S", StringComparison.Ordinal) || text.StartsWith("\\U", StringComparison.Ordinal)) return "";
    }

    return "";
  }

  /// <summary>Plain words written as multiline text contents, so none of them reads as a code.</summary>
  public static string ToMText(string words) => Escape(words);

  private static string Escape(string words) => words
    .Replace("\\", "\\\\").Replace("{", "\\{").Replace("}", "\\}")
    .Replace("\r\n", "\\P").Replace("\n", "\\P");

  /// <summary>Whether the match touches no letter, digit or underscore. A switch (%%u) isn't seen, so the letter past it
  /// counts; a symbol is no letter.</summary>
  private static bool StandsAlone(string text, Mark[] marks, int at, int length, string before, string after)
  {
    static bool Part(char letter) => char.IsLetterOrDigit(letter) || letter == '_';
    bool Touches(int spot, int step, string beyond)
    {
      while (spot >= 0 && spot < text.Length && marks[spot] == Mark.Switch) spot += step;
      if (spot < 0 || spot >= text.Length) return beyond.Length > 0 && Part(beyond[0]);
      return marks[spot] == Mark.Word && Part(text[spot]);
    }

    return (!Part(text[at]) || !Touches(at - 1, -1, before)) && (!Part(text[at + length - 1]) || !Touches(at + length, 1, after));
  }
}
