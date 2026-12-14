// Guards the fixes from the review of LuiccianDev/autocad-mcp (Apache-2.0; ideas taken, no code copied):
// - PDF publishing checks every layout and the output folder before the plot starts (a misspelled layout further down
//   the list failed halfway); the plot style and paper matching went with the plot engine in 3.4.1 (AutoCAD's PUBLISH
//   uses each sheet's Page Setup);
// - Save As and a new sheet set file refuse a folder that doesn't exist instead of failing in Civil 3D;
// - the approval fingerprint counts the user's own edits (getDrawingInfo's userEdits), so an edit that adds or removes
//   nothing no longer leaves an approval valid (seen live 2026-12-04: a viewport scale change kept the fingerprint).
// No Civil 3D: the plugin changes are checked in its source.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const plugin = (file: string) => readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", file), "utf8");

describe("PDF publishing checks everything before it plots", () => {
  const publisher = plugin("PdfPublisher.cs");

  // Since 3.4.1 AutoCAD's PUBLISH plots each sheet with its own Page Setup, so there is no plot style or paper to
  // match any more (both are refused); the folder and every layout are still checked before anything runs.
  it("checks the folder and every layout before the batch plot starts", () => {
    const checks = publisher.indexOf("FileBoundary.RequireExistingFolder(outputPath);");
    const layouts = publisher.indexOf("RequirePlottableLayout(LayoutManager.Current, name)");
    const command = publisher.indexOf("await RunPublishCommandAsync(sheetList);");
    expect(checks).toBeGreaterThan(0);
    expect(layouts).toBeGreaterThan(checks);
    expect(command).toBeGreaterThan(layouts);
  });
});

describe("a missing output folder", () => {
  it("is refused before Civil 3D writes, for PDFs, Save As and new sheet sets, and nothing is created", () => {
    const boundary = plugin("FileBoundary.cs");
    expect(boundary).toMatch(/public static void RequireExistingFolder\(string path\)[\s\S]*?Directory\.Exists\(folder\)/);
    expect(boundary.slice(boundary.indexOf("public static void RequireExistingFolder"), boundary.indexOf("public static void RequireExistingFolder") + 600))
      .not.toMatch(/CreateDirectory/);
    expect(plugin("DrawingCommands.cs")).toContain("if (!string.IsNullOrWhiteSpace(saveAs)) FileBoundary.RequireExistingFolder(targetPath);");
    expect(plugin("PlanProductionCommands.cs")).toContain("FileBoundary.RequireExistingFolder(outputPath);");
  });
});

describe("the approval fingerprint", () => {
  it("includes the user's own edits, counted apart from the AI's runs, tab switches and zooms", () => {
    const guard = plugin("UndoGuard.cs");
    expect(guard).toContain("if (IsDrawingContent(changed)) state.UserEdits++;");
    // Counted only after the AI-run checks, so the AI's own changes (and Civil 3D's updates right after them) don't count.
    expect(guard.indexOf("if (IsDrawingContent(changed)) state.UserEdits++;"))
      .toBeGreaterThan(guard.indexOf("if (PluginRuntime.AiActiveWithin(TimeSpan.FromSeconds(2))) return;"));
    expect(guard).toMatch(/Viewport => false,\s*AbstractViewTableRecord => false,/);
    // The database whose events are counted is held, so the subscriptions can't be lost to garbage collection.
    expect(guard).toContain("state.Watched = database;");
    expect(plugin("DrawingCommands.cs")).toContain('["userEdits"] = UndoGuard.UserEditCount(doc),');
    const policy = readFileSync(join(import.meta.dirname, "..", "src", "tools", "approvalPolicy.ts"), "utf8");
    expect(policy).toContain('client.sendCommand("getDrawingInfo", {})');
    expect(policy).toMatch(/`userEdits`/);
  });
});

describe("system variables the AI never changes", () => {
  it("include plug-in and add-in loading, the autosave folder and the command log, in acad_command and in C#", () => {
    const guard = plugin("AcadCommandGuard.cs");
    const sandbox = plugin("ScriptSandbox.cs");
    for (const variable of ["SECURELOAD", "TRUSTEDPATHS", "APPAUTOLOAD", "DEMANDLOAD", "SAVEFILEPATH", "LOGFILEPATH"]) {
      expect(guard, variable).toContain(`["${variable}"] = "decides`);
      expect(sandbox, variable).toMatch(new RegExp(`SetSystemVariable[^\\n]*${variable}`));
    }
  });
});
