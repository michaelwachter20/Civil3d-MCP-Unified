// Guards how PDFs are published since 3.4.1: with AutoCAD's own batch plot (-PUBLISH on a sheet list the plugin
// writes), in the background, without opening a viewer. The plugin's own plot engine made every layout current inside
// its write transaction and command group, and that crashed Civil 3D on 2026-12-14 (in AutoCAD Map at the commit, and
// in Civil 3D's AeccLand seconds after an 8-sheet publish had finished; WinDbg on the crash dumps), also after 3.4.0
// stepped out of the layout viewport first. AutoCAD's -PLOT from the same state worked. Checked as source text (no
// Civil 3D).

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const plugin = (file: string) => readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", file), "utf8");
const publisher = plugin("PdfPublisher.cs");
const commands = plugin("PlanProductionCommands.cs");

describe("PDFs are published with AutoCAD's PUBLISH, not the plugin's own plot engine", () => {
  it("never switches layouts or drives the plot engine itself", () => {
    expect(publisher).not.toMatch(/CurrentLayout\s*=/);
    expect(publisher).not.toContain("CreatePublishEngine");
    expect(publisher).not.toContain("BeginPage(");
  });

  it("runs -PUBLISH in command context keeping nothing, outside any write transaction", () => {
    expect(publisher).toContain("CivilExecution.ExecuteKeepingNothingAsync<object?>(async () =>");
    expect(publisher).toContain('await document.Editor.CommandAsync("_.-PUBLISH", sheetList);');
    expect(publisher).not.toContain("StartTransaction");
    // Both callers publish after their read, not inside a WriteAsync.
    expect(commands).toContain("await PdfPublisher.PublishAsync(layoutNames, outputPath, paperSize, plotStyleTable);");
    expect(commands).toContain("await PdfPublisher.PublishAsync(wanted, outputPath, paperSize, plotStyleTable);");
    expect(commands).not.toContain("PdfPublisher.Publish(doc, transaction");
  });

  it("publishes in the background and puts BACKGROUNDPLOT, FILEDIA and the modified mark back", () => {
    expect(publisher).toContain("private const short PublishInBackground = 2;");
    const run = publisher.slice(publisher.indexOf("private static Task RunPublishCommandAsync("));
    const command = run.indexOf('CommandAsync("_.-PUBLISH"');
    expect(run.indexOf('App.SetSystemVariable("BACKGROUNDPLOT", PublishInBackground);')).toBeLessThan(command);
    expect(run.indexOf('App.SetSystemVariable("FILEDIA", (short)0);')).toBeLessThan(command);
    const restore = run.slice(run.indexOf("finally"));
    expect(restore).toContain('App.SetSystemVariable("BACKGROUNDPLOT", previousBackground);');
    expect(restore).toContain('App.SetSystemVariable("FILEDIA", previousFileDialogs);');
    expect(restore).toContain("markGuard.RestoreIfNothingKept();");
  });

  it("writes a multi-sheet PDF sheet list that asks for no file name and opens no viewer", () => {
    expect(publisher).toContain("private const int MultiSheetPdf = 6;");
    expect(publisher).toContain('Line($"Type={MultiSheetPdf}");');
    expect(publisher).toContain('Line("ViewFile=FALSE");');
    expect(publisher).toContain('Line("PromptForDwfName=FALSE");');
    expect(publisher).toContain('Line("Setup=");');
    // Through FileBoundary's temp folder, removed afterwards.
    expect(publisher).toContain('FileBoundary.WriteTemporaryFile(Encoding.UTF8.GetBytes(SheetList(sheets.Select(sheet => (sheet.Drawing, sheet.Layout)).ToList(), outputPath)), ".dsd");');
    expect(publisher).toContain("FileBoundary.DeleteTemporaryFile(sheetList);");
  });

  it("checks everything before the command runs, and refuses page overrides it can't honour", () => {
    const publish = publisher.slice(publisher.indexOf("public static async Task<Result> PublishAsync("));
    const overrides = publish.indexOf("paperSize and plotStyleTable can't override them");
    const folder = publish.indexOf("FileBoundary.RequireExistingFolder(outputPath);");
    const layouts = publish.indexOf("RequirePlottableLayout(LayoutManager.Current, name)");
    const command = publish.indexOf("await RunPublishCommandAsync(sheetList);");
    expect(overrides).toBeGreaterThan(0);
    expect(folder).toBeGreaterThan(overrides);
    expect(layouts).toBeGreaterThan(folder);
    expect(command).toBeGreaterThan(layouts);
    // Background publishing reads the saved file: a drawing never saved is refused, unsaved changes are said.
    expect(publish).toContain("This drawing has never been saved");
    expect(publisher).toContain("Background publishing plots the file as last saved");
  });

  it("takes a sheet set's sheets from the drawings they are in, read from their saved files without changing them", () => {
    const saved = publisher.slice(publisher.indexOf("Dictionary<string, Sheet> SavedLayouts("), publisher.indexOf("internal static string SheetList("));
    expect(saved).toContain('FileBoundary.ResolveReferencePath(drawing, ".dwg")');
    expect(saved).toContain("FileOpenMode.OpenForReadAndAllShare");
    expect(saved).not.toContain("ForWrite");
    expect(saved).not.toContain("SaveAs");
    // Two drawings of one name can't give two sheets one name.
    expect(publisher).toContain("for (var number = 2; !used.Add(name); number++)");
    expect(commands).not.toContain("only the active drawing");
  });

  it("waits off the main thread for the finished PDF, and says so instead of failing when the job is still running", () => {
    expect(publisher).toContain("private static readonly TimeSpan FinishWait = TimeSpan.FromSeconds(100);");
    expect(publisher).toContain("if (!file.Exists || file.LastWriteTimeUtc < started || file.Length == 0 || IsHeldOpen(outputPath)) continue;");
    expect(publisher).toContain("AutoCAD is still publishing in the background");
    expect(commands).toContain('["published"] = pdf.Finished,');
    // An old PDF goes first, so a file found afterwards is this job's.
    expect(publisher.indexOf("FileBoundary.DeleteFileWithinDirectory(")).toBeLessThan(publisher.indexOf("await RunPublishCommandAsync(sheetList);"));
  });

  it("stops and says so when -PUBLISH is left waiting at a prompt", () => {
    expect(publisher).toContain("if (ScriptCommands.StillRunningCommands() is { Count: > 0 } running)");
    expect(publisher).toContain("Ask the user to press Esc in Civil 3D.");
  });

  it("still keeps PUBLISH out of acad_command (its dialog can tie Civil 3D up)", () => {
    expect(plugin("AcadCommandGuard.cs")).toMatch(/"CUI", "PUBLISH"/);
  });
});
