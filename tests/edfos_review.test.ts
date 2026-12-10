// Guards the fixes from the review of ed-fos/autocad-mcp (Apache-2.0; ideas taken, nothing copied), checked in the
// plugin's source (no Civil 3D here):
// - a sheet viewport gets the annotation scale matching its scale (labels at their plotted size);
// - drawing info says when a drawing is open read-only (changes only kept with Save As), and the safety skill says so;
// - insert_block places centred, right-justified and multi-line attributes; mass_save_as says FILEDIA is put back;
// - SECUREREMOTEACCESS is a protected system variable;
// - acad_command and write scripts report the system variables they changed, and put the dialog switches back when
//   a command fails or is left waiting;
// - a C# error names the Autodesk call that threw.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const root = join(import.meta.dirname, "..");
const plugin = (file: string) => readFileSync(join(root, "Civil3D-MCP-Plugin", file), "utf8");
const skill = (path: string) => readFileSync(join(root, "skills", path), "utf8");

describe("ed-fos/autocad-mcp review fixes", () => {
  it("sets a sheet viewport's annotation scale with its scale, on create and on set_scale", () => {
    const commands = plugin("PlanProductionCommands.cs");
    expect(commands).toContain("annotationScale = SetAnnotationScale(database, viewport, scaleSet.Value.CustomScale, scaleSet.Value.Means);");
    expect(commands).toContain("annotationScale = SetAnnotationScale(database, viewport, customScale, means);");
    expect(commands).toMatch(/viewport\.AnnotationScale = match;/);
    // The set-scale answer's schema keeps the field (zod strips unknown keys; seen live 2026-12-04).
    const domain = readFileSync(join(import.meta.dirname, "..", "src", "tools", "domains", "planProductionDomain.ts"), "utf8");
    expect(domain).toContain("annotationScale: z.string().nullable().optional(), locked: z.boolean().optional(), updated: z.boolean()");
  });

  it("reports a read-only drawing in drawing info and tells the AI what that means", () => {
    expect(plugin("DrawingCommands.cs")).toContain('["readOnly"] = doc.IsReadOnly,');
    const schema = readFileSync(join(root, "src", "tools", "domains", "drawingRuntimeDomain.ts"), "utf8");
    expect(schema).toContain("readOnly: z.boolean().optional()");
    expect(skill("basics/working_safely_in_civil3d.skill.md")).toMatch(/readOnly: true[\s\S]*saving it under a new name/);
  });

  it("fixes the two skills", () => {
    const insert = skill("blocks/insert_block.skill.md");
    expect(insert.indexOf("attribute.AdjustAlignment(Database);")).toBeGreaterThan(insert.indexOf("Transaction.AddNewlyCreatedDBObject(attribute, true);"));
    expect(insert).toContain("attribute.UpdateMTextAttribute();");
    expect(skill("drawing/mass_save_as.skill.md")).toMatch(/puts\s+FILEDIA back itself/);
  });

  it("protects SECUREREMOTEACCESS in acad_command and in C#", () => {
    expect(plugin("AcadCommandGuard.cs")).toContain('["SECUREREMOTEACCESS"] = "decides');
    expect(plugin("ScriptSandbox.cs")).toMatch(/SetSystemVariable[^\n]*SECUREREMOTEACCESS/);
  });

  it("reports changed system variables and restores the dialog switches on failure", () => {
    const watch = plugin("SystemVariableWatch.cs");
    expect(watch).toContain('private static readonly string[] DialogSwitches = { "FILEDIA", "CMDDIA", "ATTDIA", "ATTREQ", "EXPERT", "NOMUTT" };');
    const commands = plugin("ScriptCommands.cs");
    expect(commands).toContain("var restored = watch.RestoreDialogSwitches();");
    expect(commands).toContain('answer["systemVariablesRestored"] = restoredWhileWaiting;');
    expect(commands).toContain('result["systemVariablesChanged"] = run.SystemVariablesChanged;');
    const engine = plugin("ScriptEngine.cs");
    expect(engine).toContain("SystemVariablesChanged = watch?.Changed()");
    expect(engine).toMatch(/catch \(JsonRpcDispatchException failure\) when \(watch\?\.RestoreDialogSwitches\(\) is \{ \} restored\)/);
  });

  it("names the Autodesk call that threw in a script error", () => {
    const engine = plugin("ScriptEngine.cs");
    expect(engine).toContain('builder.Append(", thrown by ").Append(call);');
    // The call the script made (outermost Autodesk frame), not AutoCAD's Interop.ThrowExceptionForErrorStatus.
    expect(engine).toContain("if (frame != null) break;");
    // The same pattern the plugin uses, on a real stack-trace line.
    const frame = /at (Autodesk\.[\w.`]+)\.(\w+)\(/.exec("   at Autodesk.AutoCAD.DatabaseServices.Viewport.set_On(Boolean value)\n   at Submission#0.<<Initialize>>d__0.MoveNext() in script.csx:line 3");
    expect(frame?.[1]).toBe("Autodesk.AutoCAD.DatabaseServices.Viewport");
    expect(frame?.[2]).toBe("set_On");
  });
});