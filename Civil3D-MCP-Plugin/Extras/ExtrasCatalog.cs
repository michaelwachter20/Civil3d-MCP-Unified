// ExtrasCatalog.cs - the list of everything on the "Civil 3D Extras" ribbon tab. The ribbon's buttons (ExtrasRibbon) and
// the "What's in here" window (ExtrasWindow) are both built from it, so a new tool shows up in both by adding one entry
// here, next to its command in ExtrasCommands. tests/extras.test.ts checks that every entry has its command.
namespace Civil3DMcpPlugin.Extras;

/// <summary>One button: the panel it is on, its text (a line break splits it over two lines), its command, what it does
/// in a sentence or two, and the letter pair drawn as its icon.</summary>
internal sealed record ExtrasTool(string Panel, string Text, string Command, string Description, ExtrasIcon Icon);

/// <summary>Icons are drawn in code (ExtrasRibbon), so no image files ship with the plugin.</summary>
internal enum ExtrasIcon
{
  Check,
  Fix,
  Boxes,
  Size,
  List,
}

internal static class ExtrasCatalog
{
  public const string TabTitle = "Civil 3D Extras";

  /// <summary>What the tab is, for the top of the window.</summary>
  public const string About =
    "Tools for things Civil 3D doesn't do itself. They install with Civil 3D MCP but are separate from it: " +
    "they work with the AI connection off, and no AI is involved.";

  public static readonly IReadOnlyList<ExtrasTool> Tools = new[]
  {
    new ExtrasTool("Labels", "Check\nLabels", "C3DLABELCHECK",
      "Lists every label that overlaps another label, a leader, other notes or the viewport's edge, as it will plot. " +
      "Checks the viewport you are in, or every viewport when you are on the sheet itself. Click a line to zoom to it. Changes nothing.",
      ExtrasIcon.Check),
    new ExtrasTool("Labels", "Fix\nLabels", "C3DLABELFIX",
      "Moves overlapping point labels to the nearest clear spot. Only labels move, never the points. " +
      "Labels you placed by hand stay if the other one can move; pinned labels always stay. One Undo takes it all back.",
      ExtrasIcon.Fix),
    new ExtrasTool("Labels", "Show\nBoxes", "C3DLABELBOXES",
      "Turns outlines around every label on or off: red where a label overlaps something, green where it is clear. " +
      "They are only on screen: they don't plot and aren't saved.",
      ExtrasIcon.Boxes),
    new ExtrasTool("Labels", "Label\nSize", "C3DLABELSIZE",
      "Pick a label or a point: shows how big its label prints and where it is.",
      ExtrasIcon.Size),
    new ExtrasTool("About", "What's\nin Here", "C3DEXTRAS",
      "This list.",
      ExtrasIcon.List),
  };
}
