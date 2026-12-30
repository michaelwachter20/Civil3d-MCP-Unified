// Guards the safe tab switch (LayoutTabs.cs): switching sheets from inside a viewport can freeze Civil 3D for good
// (found live 2026-12-23), so every switch the plugin makes goes through one place that steps out to paper space first,
// and scripts can't go around it. Reads the plugin's source; no Civil 3D. The command check itself runs in the .NET
// harness (tests/FileBoundaryHarness/ScriptToolChecks.cs).

import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const folder = join(process.cwd(), "Civil3D-MCP-Plugin");
const plugin = (file: string) => readFileSync(join(folder, file), "utf8");

describe("switching tabs", () => {
  it("happens in one place, after leaving the viewport", () => {
    const setters = readdirSync(folder, { recursive: true, encoding: "utf8" })
      .filter((file) => file.endsWith(".cs") && !/^(bin|obj)[\\/]/.test(file))
      .filter((file) => /\.CurrentLayout\s*=(?!=)|SetCurrentLayoutId\(|SetSystemVariable\("(CTAB|TILEMODE)"/.test(plugin(file)));
    expect(setters).toEqual(["LayoutTabs.cs"]);
    expect(plugin("LayoutTabs.cs")).toMatch(/LeaveViewport\(document\);\s*manager\.CurrentLayout = layoutName;/);
  });

  it("scripts can't set the tab directly", () => {
    const check = plugin("ScriptSymbolCheck.cs");
    expect(check).toContain("RefuseRawTabSwitch(typeName, member, name);");
    expect(check).toContain('member == "CurrentLayout" && IsAssignedTo(name)');
    expect(plugin("ScriptSandbox.cs")).toContain("(CTAB|TILEMODE)");
  });

  it("scripts can't delete a layout, and nothing in the plugin does it that way", () => {
    // A rolled-back DeleteLayout leaves the tab without its sheet, and the sheet returns on reopening (2026-12-30).
    expect(plugin("ScriptSymbolCheck.cs")).toContain("RefuseLayoutDelete(typeName, member, name, model);");
    const callers = readdirSync(folder, { recursive: true, encoding: "utf8" })
      .filter((file) => file.endsWith(".cs") && !/^(bin|obj)[\\/]/.test(file))
      .filter((file) => /\.DeleteLayout\s*\(/.test(plugin(file)));
    expect(callers).toEqual([]);
  });

  it("acad_command leaves the viewport before it runs the command", () => {
    const code = plugin("ScriptCommands.cs");
    const step = code.indexOf("if (AcadCommandGuard.SwitchesTab(tokens)) LayoutTabs.LeaveViewport(document);");
    expect(step).toBeGreaterThan(0);
    expect(step).toBeLessThan(code.indexOf("await document.Editor.CommandAsync(answers);"));
  });
});
