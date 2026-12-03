// Guards the bugs the review of shtirlitsDva/cad-mcp (no license: ideas only, nothing copied) showed in our code: the
// selection answer cut at 100 without a total (and dynamic blocks named *Uxx), a read that could start inside an open
// modal dialog, a script's Console output lost, and property sets unreachable from scripts until AutoCAD loads their
// assembly. Plugin parts are checked as source text (no Civil 3D).

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const PLUGIN_FOLDER = join(import.meta.dirname, "..", "Civil3D-MCP-Plugin");
const plugin = (file: string) => readFileSync(join(PLUGIN_FOLDER, file), "utf8");

describe("bugs the cad-mcp review showed", () => {
  it("says how many objects are selected and names blocks by their real block", () => {
    const drawing = plugin("DrawingCommands.cs");
    expect(drawing).toContain("[\"truncated\"] = rows.Count < total,");
    expect(drawing).toContain("block.IsDynamicBlock ? block.DynamicBlockTableRecord : block.BlockTableRecord");
    expect(drawing).toContain("[\"selectedTotal\"] = total,");
  });

  it("doesn't start a read while a modal dialog has the main window disabled", () => {
    expect(plugin("CivilExecution.cs")).toContain("IsCommandActive() || WaitingDialog.MainWindowBlocked()");
    expect(plugin("WaitingDialog.cs")).toContain("public static bool MainWindowBlocked()");
  });

  it("keeps a script's console output and puts the console back", () => {
    const engine = plugin("ScriptEngine.cs");
    expect(engine).toContain("Console.SetOut(consoleWriter);");
    expect(engine).toContain("Console.SetOut(previousOut);");
  });

  it("loads the property set assembly before a script's references are built", () => {
    const compatibility = plugin("Civil3DCompatibility.cs");
    expect(compatibility).toContain("Path.Combine(folder, \"ACA\", \"AecPropDataMgd.dll\")");
    expect(compatibility.indexOf("EnsurePropertyDataLoaded();")).toBeLessThan(compatibility.indexOf("return AppDomain.CurrentDomain.GetAssemblies()\n      .Where(assembly => !assembly.IsDynamic)".replace("\n", compatibility.includes("\r\n") ? "\r\n" : "\n")));
  });
});
