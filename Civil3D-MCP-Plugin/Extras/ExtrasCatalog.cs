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
  SectionAdd,
  SectionRemove,
  SectionLabels,
  ProfileAdd,
  ProfileRemove,
  ProfileLabels,
  Attach,
  Unattached,
  BoundaryLink,
  BoundaryUpdate,
  BoundaryEdit,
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
    new ExtrasTool("Sections", "Add\nObjects", "C3DSECTIONADD",
      "Shows points, blocks, 3D polylines, feature lines, survey figures and solids in section views. Select them once: each " +
      "goes into every section view whose sample line it is near, with no window to answer per view.",
      ExtrasIcon.SectionAdd),
    new ExtrasTool("Sections", "Remove\nObjects", "C3DSECTIONREMOVE",
      "Takes added objects out of section views, with their labels. Select them in a view, select the object itself in plan to " +
      "remove it from every view, or select whole views. The objects themselves stay in the drawing.",
      ExtrasIcon.SectionRemove),
    new ExtrasTool("Sections", "Object\nLabels", "C3DSECTIONLABELS",
      "Adds, restyles or removes the labels of added objects in section views, also for objects off the sample line, which " +
      "Civil 3D doesn't label by itself.",
      ExtrasIcon.SectionLabels),
    new ExtrasTool("Profiles", "Add\nObjects", "C3DPROFILEADD",
      "Shows points, blocks, 3D polylines, feature lines, survey figures and solids in profile views. Select them once: each " +
      "goes into every profile view whose alignment it is near, with no window to answer per view.",
      ExtrasIcon.ProfileAdd),
    new ExtrasTool("Profiles", "Remove\nObjects", "C3DPROFILEREMOVE",
      "Takes added objects out of profile views, with their labels. Select them in a view, select the object itself in plan to " +
      "remove it from every view, or select whole views. The objects themselves stay in the drawing.",
      ExtrasIcon.ProfileRemove),
    new ExtrasTool("Profiles", "Object\nLabels", "C3DPROFILELABELS",
      "Adds, restyles or removes the labels of added objects in profile views, for many objects at once. Civil 3D has no " +
      "labels for feature lines and survey figures there.",
      ExtrasIcon.ProfileLabels),
    new ExtrasTool("Dimensions", "Attach\nDimensions", "C3DDIMATTACH",
      "Attaches dimensions to the lines and polylines they sit on, so they follow when those change. Only where a dimension is " +
      "exactly on an end or corner already; the rest are listed, never guessed. What a dimension measures doesn't change.",
      ExtrasIcon.Attach),
    new ExtrasTool("Dimensions", "Check\nDimensions", "C3DDIMCHECK",
      "Finds and selects the dimensions on this tab that aren't attached to anything, so they would stay behind when the drawing " +
      "changes. Changes nothing.",
      ExtrasIcon.Unattached),
    new ExtrasTool("Surfaces", "Link\nBoundary", "C3DBOUNDARYLINK",
      "Makes a closed polyline or feature line a surface's boundary and remembers which one it was, so Update Boundaries can " +
      "read it again later. A boundary already made from that outline is linked as it is.",
      ExtrasIcon.BoundaryLink),
    new ExtrasTool("Surfaces", "Update\nBoundaries", "C3DBOUNDARYUPDATE",
      "Reads the linked outlines again and gives each boundary its outline's new shape, in the same place in the surface's " +
      "definition, and rebuilds those surfaces. Civil 3D doesn't rebuild a surface by itself when an outline changes.",
      ExtrasIcon.BoundaryUpdate),
    new ExtrasTool("Surfaces", "Change\nBoundary", "C3DBOUNDARYEDIT",
      "Changes a boundary to outer, hide, show or data clip, or moves it first or last in the surface's definition. A hide " +
      "boundary that is last also covers edits made after it.",
      ExtrasIcon.BoundaryEdit),
    new ExtrasTool("About", "What's\nin Here", "C3DEXTRAS",
      "This list.",
      ExtrasIcon.List),
  };
}
