// Guards the Civil 3D Extras tab (Civil3D-MCP-Plugin/Extras): every tool listed has its command, the part stays separate
// from the MCP side, points are never moved, and scripts can use the label measurements but nothing else of it. Reads the
// plugin's source as text; the geometry itself runs in the .NET harness (tests/FileBoundaryHarness/LabelMathChecks.cs).

import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const folder = join(import.meta.dirname, "..", "Civil3D-MCP-Plugin");
const extras = readdirSync(join(folder, "Extras")).filter((file) => file.endsWith(".cs"));
const plugin = (file: string) => readFileSync(join(folder, file), "utf8");
/** Source without its comments, so a rule named in a comment doesn't count. */
const code = (file: string) => plugin(file).replace(/^\s*\/\/.*$/gm, "");

describe("Civil 3D Extras", () => {
  it("lists every command it has, and has every command it lists", () => {
    const listed = [...plugin("Extras/ExtrasCatalog.cs").matchAll(/new ExtrasTool\("[^"]+", "[^"]+", "(\w+)"/g)].map((match) => match[1]).sort();
    const source = ["ExtrasCommands", "SectionCommands", "ProfileCommands", "DimensionCommands", "BoundaryCommands"].map((file) => plugin(`Extras/${file}.cs`)).join("\n");
    const commands = [...source.matchAll(/\[CommandMethod\("(\w+)"\)\]/g)].map((match) => match[1]).sort();
    expect(listed.length).toBeGreaterThan(0);
    expect(commands).toEqual(listed);
    expect(plugin("Extras/ExtrasCommands.cs")).toContain("[assembly: CommandClass(typeof(Civil3DMcpPlugin.Extras.ExtrasCommands))]");
  });

  it("has its own tab, started next to the MCP one", () => {
    expect(plugin("PluginEntry.cs")).toMatch(/McpRibbon\.Initialize\(\);[\s\S]{0,200}Extras\.ExtrasRibbon\.Initialize\(\);/);
    expect(plugin("McpRibbon.cs")).not.toContain("Extras");
  });

  it("works without the AI side", () => {
    for (const file of extras) {
      expect(code(`Extras/${file}`), file).not.toMatch(/\b(PluginRuntime|RpcTcpServer|CommandDispatcher|CivilExecution|AiPermissions|SessionAccess|ScriptEngine)\b/);
    }
  });

  it("moves labels only, in one file, and checks the point stayed put", () => {
    // SectionObjects, ProfileObjects, DimensionLinks and SurfaceBoundaries write other things: the next tests say what.
    const writes = ["LabelFix.cs", "SectionObjects.cs", "ProfileObjects.cs", "DimensionLinks.cs", "SurfaceBoundaries.cs"];
    for (const file of extras) {
      const source = code(`Extras/${file}`);
      expect(source, file).not.toMatch(/\.(Easting|Northing|Elevation|Location|PointNumber|RawDescription)\s*=(?!=)/);
      if (writes.includes(file)) continue;
      // The other two writes: layers unlocked while measuring, in a transaction that is always rolled back, and a view or
      // label hidden for the moment of a pick (next tests).
      const others: Record<string, string> = {
        "LabelPieces.cs": "((LayerTableRecord)rolledBack.GetObject(id, OpenMode.ForWrite)).IsLocked = false;",
        "ViewObjects.cs": "transaction.GetObject(id, OpenMode.ForWrite, false, true);\n    entity.Visible = visible;",
      };
      const rest = others[file] ? source.replace(/\r\n/g, "\n").replace(others[file], "") : source;
      expect(rest, file).not.toMatch(/OpenMode\.ForWrite|UpgradeOpen|LabelLocation\s*=(?!=)|ResetLabelLocation/);
    }
    expect(plugin("Extras/LabelFix.cs")).toContain("if (!point.Location.IsEqualTo(location)) throw");
    expect(plugin("Extras/LabelFix.cs")).toMatch(/point\.ResetLabelLocation\(\);\s*point\.LabelLocation = spot;/);
  });

  it("changes only what is shown in section views, never the objects themselves", () => {
    const source = code("Extras/SectionObjects.cs");
    // Two writes: a label's style, and erasing. Erase gets the shown objects' ids and their labels' ids, not the sources'.
    expect(source.match(/UpgradeOpen\(\)|OpenMode\.ForWrite/g)).toEqual(["UpgradeOpen()", "UpgradeOpen()"]);
    expect(source).toMatch(/label\.UpgradeOpen\(\);\s*label\.StyleId = style;/);
    expect(source).toMatch(/entity\.UpgradeOpen\(\);\s*entity\.Erase\(\);/);
    expect(source).toContain("Erase(transaction, LabelsOf(transaction, shown))");
    // COGO points and feature lines have no separate object in a view: what shows them is the point itself (seen live).
    expect(source).toContain("Erase(transaction, shown.Where(one => one.Mark == null).Select(one => one.Id))");
    expect(source).toMatch(/if \(entity is not \(SectionProjection or Autodesk\.Civil\.DatabaseServices\.Label\)\) throw[\s\S]{0,400}entity\.Erase\(\);/);
    expect(code("Extras/SectionCommands.cs")).not.toMatch(/\.Erase\(/);
    // A window around marks catches the section view too (seen live), so that must not mean "everything in the view".
    expect(plugin("Extras/SectionCommands.cs")).toMatch(/return shown\.Count > 0 \? \(shown, false\) : /);
  });

  it("changes only what is shown in profile views, never the objects themselves", () => {
    const source = code("Extras/ProfileObjects.cs");
    expect(source.match(/UpgradeOpen\(\)|OpenMode\.ForWrite/g)).toEqual(["UpgradeOpen()", "UpgradeOpen()"]);
    expect(source).toMatch(/label\.UpgradeOpen\(\);\s*label\.StyleId = style;/);
    expect(source.match(/\.Erase\(\)/g)).toHaveLength(1);
    expect(source).toMatch(/if \(entity is not \(ProfileProjection or ProfileProjectionLabel\)\) throw[\s\S]{0,300}entity\.Erase\(\);/);
    // One ProfileProjection draws an object in every view it is in (seen live): erased only when it is to go from all of them.
    expect(source).toMatch(/if \(!everywhere\.TryGetValue\(id, out var all\) \|\| !all\.IsSubsetOf\(from\)\) continue;/);
    expect(code("Extras/ProfileCommands.cs")).not.toMatch(/\.Erase\(/);
    expect(plugin("Extras/ProfileCommands.cs")).toMatch(/return shown\.Count > 0 \? \(shown, false\) : /);
  });

  it("takes a mark out of one view only with a pick that can't hit another mark, and shows the user's view again", () => {
    for (const file of ["SectionMarks.cs", "ProfileMarks.cs", "MarkPicker.cs"]) expect(code(`Extras/${file}`), file).not.toMatch(/OpenMode\.ForWrite|UpgradeOpen|\.Erase\(|\.Commit\(/);
    const picker = code("Extras/MarkPicker.cs");
    expect(picker).toContain("if (hits.Any(hit => hit.Meant == false)) continue;");
    // Seen live: a point's dot is under its label and the grid, and the command then waited for a click. It runs only once a
    // pick is sure to hit, and what was hidden for that is shown again whatever happens.
    expect(picker).toMatch(/!meant\.Contains\(top\);[\s\S]*return false;[\s\S]*\.Command\(command, at\);\s*return true;\s*\}\s*finally\s*\{\s*foreach \(var id in hidden\) ViewObjects\.Show\(document\.Database, id, true\);/);
    expect(picker.match(/\.Command\(/g)).toHaveLength(1);
    expect(code("Extras/ViewObjects.cs")).toMatch(/is not \(ProfileView or SectionView or Autodesk\.Civil\.DatabaseServices\.Label\)\) return false;[\s\S]*OpenMode\.ForWrite/);
    expect(picker).toMatch(/finally\s*\{\s*editor\.SetCurrentView\(before\);/);
    expect(code("Extras/SectionMarks.cs")).toContain("IsMark(one) ? wanted.Contains(one.ObjectId) : one.ObjectId.ObjectClass.IsDerivedFrom(ProjectionClass) ? false : null");
    expect(code("Extras/ProfileMarks.cs")).toContain("IsMark(one) || Own(one.ObjectId) ? IsMark(one) && wanted.Contains(one.ObjectId) : null");
  });

  it("takes an object out of the one view it was picked in, never guessing which", () => {
    // Civil 3D gives a mark's number but no place (seen live): taking that for "every view" emptied them all.
    const commands = code("Extras/SectionCommands.cs");
    expect(commands).toContain("if (one.GraphicsSystemMarkerPtr != IntPtr.Zero && isMark(one)) marks[one.ObjectId] = one.GraphicsSystemMarkerPtr;");
    expect(commands).toMatch(/if \(meant\.Count == 0\) throw new InvalidOperationException\(/);
    expect(commands).toContain("shown.AddRange(Meant(document, picked, marks.Key, marks,");
    expect(code("Extras/ProfileCommands.cs")).toContain("SelectMany(marks => Meant(document, picked, marks.Key, marks,");
  });

  it("takes a click on a label for its object in that view, but not a label a window caught", () => {
    // Seen live: a point's dot lies under its own label. A neighbor's long label can cross a window around something else.
    const commands = code("Extras/SectionCommands.cs");
    expect(commands).toContain("if (one.SelectionMethod is not (SelectionMethod.Window or SelectionMethod.Crossing or SelectionMethod.Fence)) clicked.Add(one.ObjectId);");
    expect(commands).toContain("SectionObjects.LabeledBy(transaction, views, picked.Clicked)");
    expect(commands).toContain("labeled.Contains((mark.View, mark.Source))");
    const profiles = code("Extras/ProfileCommands.cs");
    expect(profiles).toContain("ProfileObjects.LabeledBy(document, picked.Clicked)");
    expect(profiles).toContain("labeled.Contains((mark.View, mark.Shows))");
  });

  it("leaves out what is above or below a view, because Civil 3D stops to ask about it", () => {
    // Seen live: the window waits for the user, and a point outside the view leaves a label at 0,0 behind.
    for (const file of ["SectionObjects.cs", "ProfileObjects.cs"]) expect(code(`Extras/${file}`), file).toMatch(/view\.ElevationMin - 1e-6[^\n]*view\.ElevationMax \+ 1e-6\)\) fits\.Add\(source\);\s*else outside\+\+;/);
    // What still gets through (a block drawn away from its insertion point) leaves nothing unseen in the drawing.
    expect(code("Extras/ProfileObjects.cs")).toMatch(/ViewObjects\.Add\(document, Command, WindowTitle, plan\);\s*RemoveUnseen\(document, Added\(document\)\.Except\(before\)/);
    // A view with automatic elevations grows to fit instead, and doesn't ask (seen live).
    expect(code("Extras/SectionObjects.cs")).toContain("if (view.IsElevationRangeAutomatic || beside.Any(");
    expect(code("Extras/ProfileObjects.cs")).toMatch(/grows = view\.ElevationRangeMode == ElevationRangeType\.Automatic;[\s\S]*if \(grows \|\| beside\.Any\(/);
    expect(code("Extras/ViewObjects.cs")).toMatch(/Start\(LimitsTitle, LimitsButton, 1\)\)\s*using \(DialogButtonPresser\.Start\(windowTitle, "OK", 1\)\)/);
  });

  it("says which lines a profile view can't show, instead of counting them as added", () => {
    // Seen live: Civil 3D draws a line only from a corner inside the view, and not to a corner past the alignment's end.
    const source = code("Extras/ProfileObjects.cs");
    expect(source).toContain("Where(i => inside[i] || inside[i + 1])");
    expect(source).toMatch(/if \(inside\.Count > 0 && !pieces\.Any\(Whole\)\)\s*\{\s*through\+\+;\s*continue;/);
    expect(source).toMatch(/!pieces\.All\(Whole\)\) cut\+\+;\s*bool Whole\(int i\) => along\.Corners\[i\] != null && along\.Corners\[i \+ 1\] != null;/);
    const commands = code("Extras/ProfileCommands.cs");
    expect(commands).toContain("if (missing.Through > 0)");
    expect(commands).toContain("if (missing.Cut > 0)");
  });

  it("attaches a dimension only where it already is, and leaves nothing half done", () => {
    const source = code("Extras/DimensionLinks.cs");
    expect(source).toContain("private const double SameSpot = 1e-6;");
    // It opens the dimension for write: one on a locked layer stopped the whole command (seen live).
    expect(source).not.toContain(".FormatMeasurement(");
    expect(source).not.toMatch(/(XLine[12]Point|DefiningPoint|DimLinePoint|LeaderEndPoint|DimensionText)\s*=(?!=|>)/);
    expect(source).toMatch(/catch\s*\{[\s\S]{0,250}OpenMode\.ForWrite\)\.Erase\(\);[\s\S]{0,80}throw;/);
  });

  it("changes a surface's boundaries and nothing else, and puts a changed one back in its place", () => {
    const source = code("Extras/SurfaceBoundaries.cs");
    // Written: the surface (one place, after its checks) and the links kept on it. Outlines are only read.
    expect(source.match(/UpgradeOpen\(\)/g)).toHaveLength(1);
    expect(source).toMatch(/IsReferenceObject\) throw[\s\S]{0,200}OnLockedLayer\(transaction, surface\)\) throw[\s\S]{0,120}surface\.UpgradeOpen\(\);/);
    for (const line of source.split("\n").filter((one) => one.includes("OpenMode.ForWrite"))) expect(line).toMatch(/surface\.ExtensionDictionary|LinksKey/);
    expect(source).toContain("surface.Operations.Remove(oldGuid);");
    expect(source).toMatch(/operation\.MoveUp\(\);\s*if \(surface\.Operations\[place\]\.Guid != operation\.Guid\) throw/);
    expect(source).not.toMatch(/AddVert|DeleteVert|DeleteLine|PointGroupsDefinition/);
  });

  it("answers Civil 3D's window before it is drawn, and never leaves it hidden", () => {
    const presser = plugin("DialogButtonPresser.cs");
    expect(presser).toMatch(/SetCloak\(sent\.Window, true\)[\s\S]{0,120}PressChild\(sent\.Window, mustBeVisible: false\)/);
    expect(presser).toContain("ShowAgain(HiddenAtMost);");
    expect(presser).toMatch(/public void Dispose\(\)\s*\{\s*if \(_hook != IntPtr\.Zero\) UnhookWindowsHookEx\(_hook\);[\s\S]{0,250}ShowAgain\(TimeSpan\.Zero\);/);
  });

  it("never keeps a transaction it measured in, because measuring leaves hidden blocks in the drawing", () => {
    // Seen live: one fix of 500 labels left 324,000 blocks and 7 GB of memory.
    for (const file of extras) {
      const measuring = code(`Extras/${file}`)
        .split(/(?=using (?:var|\()[^\n]*StartTransaction\(\))/)
        .slice(1)
        .map((part) => part.split(/\n {2}(?:public|private|internal|\/\/\/)/)[0])
        .filter((part) => /LabelPieces\.Read\(|Scene\.Read\(|scene\.Draw\(/.test(part));
      for (const part of measuring) expect(part, file).not.toContain(".Commit()");
    }
    // The fix shares one transaction between many tries (rolling back each cost more than the try): it only ever ends
    // by being disposed, also after Esc or an error, and before going to another viewport.
    const fix = plugin("Extras/LabelFix.cs");
    expect(fix).toMatch(/_tries \?\?= _document\.TransactionManager\.StartTransaction\(\);[\s\S]*scene\.Draw\(point\);/);
    expect(fix).not.toMatch(/_tries\??\.Commit/);
    expect(fix).toMatch(/finally\s*\{\s*fix\.RollBackTries\(\);/);
    expect(fix).toMatch(/RollBackTries\(\);\s*_visit\.Enter\(/);
    expect(fix.match(/_visit\.Enter\(/g)).toHaveLength(1);
    expect(plugin("Extras/LabelRun.cs")).toMatch(/using var rolledBack = [\s\S]*Scene\.Read\(/);
    expect(plugin("Extras/LabelExtents.cs")).toMatch(/using var rolledBack = [\s\S]*LabelPieces\.Read\(/);
  });

  it("measures labels on locked layers too, but never moves them", () => {
    // Seen live: Civil 3D gives no pieces for a label on a locked layer, so it got no box and overlaps with it were missed.
    for (const file of ["LabelRun.cs", "LabelExtents.cs"]) {
      expect(plugin(`Extras/${file}`), file).toMatch(/using var rolledBack = [^\n]*StartTransaction\(\);\s*LabelPieces\.UnlockLayers\(document\.Database, rolledBack\);/);
    }
    // The fix asks whether a layer is locked, so its own transactions must see the real locks.
    expect(code("Extras/LabelFix.cs")).not.toContain("UnlockLayers");
    expect(plugin("Extras/LabelFix.cs")).toContain("var may = !point.IsLabelPinned && !layer.IsLocked;");
  });

  it("lets a label clash with nothing new in the sheet's other viewports", () => {
    // Seen live: fewer overlaps in all, but two labels cleared in one viewport put on top of each other by the next.
    expect(plugin("Extras/LabelFix.cs").match(/ClashesOf\(item, scene\.Items\)\.IsSubsetOf\(before\)/g)).toHaveLength(2);
  });

  it("opens no window when the AI runs a command", () => {
    const commands = plugin("Extras/ExtrasCommands.cs");
    expect(commands).toContain("if (!WithoutWindows) ExtrasWindow.Show();");
    expect(commands).toContain("if (!WithoutWindows || LabelCheckWindow.IsOpen) LabelCheckWindow.Show(result);");
    expect(plugin("ScriptCommands.cs")).toMatch(
      /WithoutWindows = true;[^\n]*\s*try\s*\{\s*await document\.Editor\.CommandAsync\(answers\);[\s\S]*?finally\s*\{\s*Extras\.ExtrasCommands\.WithoutWindows = false;/,
    );
  });

  it("steps out of the viewport before it zooms, so a viewport's scale never changes", () => {
    const window = plugin("Extras/LabelCheckWindow.cs");
    const leave = window.indexOf("LayoutTabs.LeaveViewport(document)");
    expect(leave).toBeGreaterThan(0);
    expect(leave).toBeLessThan(window.indexOf("editor.SetCurrentView(view)"));
  });

  it("lets scripts measure labels and use nothing else of it", () => {
    const allowed = [...plugin("ScriptSymbolCheck.cs").matchAll(/"Civil3DMcpPlugin\.Extras\.(\w+)"/g)].map((match) => match[1]);
    expect(allowed).toEqual(["LabelExtents", "LabelExtentsExtensions"]);
    expect(plugin("ScriptEngine.cs")).toContain('"Civil3DMcpPlugin.Extras",');
  });
});
