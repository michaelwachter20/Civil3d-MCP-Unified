// CommandLineText.cs - which command-line lines a command printed: the lines after it compared with those before
// (ScriptCommands.RunAcadCommandAsync). No Autodesk types, so tests/FileBoundaryHarness checks it.
namespace Civil3DMcpPlugin;

internal static class CommandLineText
{
  /// <summary>
  /// The lines of <paramref name="after"/> that weren't in <paramref name="before"/>, both oldest first and cut to the same
  /// number of newest lines. The last line before is the prompt the command was typed at and changes in place, so it isn't
  /// used to find where the old lines end. When the old lines are gone altogether, everything is new.
  /// </summary>
  public static List<string> New(IReadOnlyList<string> before, IReadOnlyList<string> after)
  {
    var known = before.Take(Math.Max(0, before.Count - 1)).ToList();
    if (known.Count == 0) return Printed(after);
    for (var kept = Math.Min(known.Count, after.Count); kept > 0; kept--)
    {
      // The newest `kept` old lines against the start of what is there now.
      if (Enumerable.Range(0, kept).All(i => known[known.Count - kept + i] == after[i])) return Printed(after.Skip(kept));
    }

    return Printed(after);
  }

  private static List<string> Printed(IEnumerable<string> lines) => lines.Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
}