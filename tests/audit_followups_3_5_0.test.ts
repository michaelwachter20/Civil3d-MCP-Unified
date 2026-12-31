// Guards the fixes made after the 2026-12-22 audit that the .NET harness can't reach: Read only covers sheet set files, a
// surface keeps its own description, the skills measure labels in a transaction that is rolled back, and a catchment's
// "cut short" note gets through to the AI. Reads sources and skills as text; the numbers (orifice, tables) are in the harness.

import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { HYDROLOGY_DOMAIN_DEFINITION } from "../src/tools/domains/hydrologyDomain.js";
import { STANDARDS_DOMAIN_DEFINITION } from "../src/tools/domains/standardsDomain.js";

const root = join(import.meta.dirname, "..");
const plugin = (file: string) => readFileSync(join(root, "Civil3D-MCP-Plugin", file), "utf8").replaceAll("\r\n", "\n");
/** One method's source: from its signature to the next doc comment. */
const method = (file: string, signature: string) => plugin(file).split(signature)[1]?.split("\n  /// <summary>")[0] ?? "";

describe("Read only covers sheet set files", () => {
  it.each(["CreateSheetSetAsync(", "AddSheetAsync("])("%s asks before it starts and again when its turn comes", (name) => {
    const source = method("PlanProductionCommands.cs", `Task<object?> ${name}`);
    expect(source).toMatch(/^[^\n]*\n {2}\{\n {4}AiPermissions\.RequireEditLevel\(\);/);
    // "Ask me first" comes once the arguments are known to be good, before the call waits its turn.
    expect(source).toMatch(/await AiPermissions\.RequireDrawingWriteAsync\(\);\n {4}return await CivilExecution\.OnActiveDocumentAsync/);
    expect(source).toMatch(/OnActiveDocumentAsync<object\?>\(doc =>\n {4}\{\n {6}AiPermissions\.RequireDrawingWrite\(\);/);
  });

  it("no other handler writes a sheet set", () => {
    expect(plugin("PlanProductionCommands.cs").match(/SheetSetCom\.(Create|AddSheet)\(/g)).toHaveLength(2);
  });
});

describe("a surface keeps its own description", () => {
  it.each(["AddSurfacePointsAsync(", "AddSurfaceBreaklineAsync("])("%s doesn't write it", (name) => {
    const source = method("SurfaceCommands.cs", `Task<object?> ${name}`);
    expect(source).toContain("description");
    expect(source).not.toMatch(/surface\.Description\s*=|SetSurfaceDescription/i);
  });
});

describe("label measuring in skills", () => {
  it("rolls back every Explode, so no hidden blocks stay in the drawing", () => {
    const skills = readdirSync(join(root, "skills"), { recursive: true, encoding: "utf8" }).filter((file) => file.endsWith(".skill.md"));
    let measuring = 0;
    for (const file of skills) {
      const text = readFileSync(join(root, "skills", file), "utf8").replaceAll("\r\n", "\n");
      for (const [, code] of text.matchAll(/```csharp\n([\s\S]*?)\n```/g)) {
        if (!code.includes(".Explode(")) continue;
        measuring++;
        expect(code, file).toContain("void RolledBack(System.Action measure) { using (var undone = Database.TransactionManager.StartTransaction())");
        expect(code, file).not.toContain("undone.Commit");
        // Called directly or as the start of a walk; what a walk explodes further down is inside the same call.
        expect(code.match(/RolledBack\(\(\) =>/g)?.length ?? 0, file).toBeGreaterThan(0);
        for (const label of code.matchAll(/^.*\b(?:sl|ml|pe|pl0)\.Explode\(.*$/gm)) expect(label[0], file).toMatch(/RolledBack\(\(\) => (\{ )?\w+\.Explode\(/);
      }
    }
    expect(measuring).toBeGreaterThanOrEqual(6);
  });

  it("asks which object to label when several have the name", () => {
    const labels = readFileSync(join(root, "Civil3D-MCP-Plugin/LabelCommands.cs"), "utf8");
    // Every object found is collected, then one is picked or the call is refused; nothing returns the first one found.
    expect(labels.match(/found\.Add\(\(/g)).toHaveLength(2);
    expect(labels.match(/return OnlyMatch\(transaction, /g)).toHaveLength(2);
    expect(labels.match(/ResolveTargetObject\(civilDoc, transaction, objectType, objectName, OpenMode\.ForRead, objectHandle\)/g)).toHaveLength(2);
  });

  it("passes objectHandle on to the plugin from both label tools", () => {
    const both = ["civil3d_standards", "civil3d_label"].map((name) => STANDARDS_DOMAIN_DEFINITION.exposures.find((exposure) => exposure.toolName === name)!);
    const args = { objectType: "profile", objectName: "EG", objectHandle: "1A2B", labelType: "label_set" };
    for (const [exposure, list, add] of [[both[0], "label_list", "label_add"], [both[1], "list", "add"]] as const) {
      for (const action of [list, add]) {
        const resolved = exposure.resolveAction({ ...args, action });
        const parsed = STANDARDS_DOMAIN_DEFINITION.actions[resolved.action].inputSchema.parse(resolved.args) as { objectHandle?: string };
        expect(parsed.objectHandle).toBe("1A2B");
      }
    }
    expect(() => STANDARDS_DOMAIN_DEFINITION.actions.label_add.inputSchema.parse({ ...args, action: "label_add", objectHandle: "EG" })).toThrow(/hexadecimal/);
  });

  it("never picks a label on a locked layer to move", () => {
    // Measuring now sees those labels; opening one for writing fails and takes the whole run back.
    const skill = (name: string) => readFileSync(join(root, "skills/workflows", `${name}.skill.md`), "utf8");
    expect(skill("clear_annotation_clashes")).toContain("if (Locked(it[i].id)) {");
    expect(skill("clear_annotation_clashes")).toContain("pair.Any(i => i >= 0 && Locked(it[i].id))");
    expect(skill("declutter_point_labels")).toContain("Fixed = Locked(id) ||");
    expect(skill("plan_point_labels")).toContain("if (Locked(id)) keep.Add(p.PointNumber);");
    expect(skill("plan_point_labels")).toContain("!Locked(g.Ml)");
  });
});

describe("a catchment cut short by its search distance", () => {
  it.each(["delineate_watershed", "calculate_catchment_area"])("%s keeps the note", (action) => {
    const shape = (HYDROLOGY_DOMAIN_DEFINITION.actions[action].responseSchema as unknown as { shape: Record<string, { parse: (value: unknown) => unknown }> }).shape;
    expect(shape.note.parse("larger")).toBe("larger");
    expect(shape.note.parse(null)).toBeNull();
    expect(shape.note.parse(undefined)).toBeUndefined();
  });

  it("the runoff workflow passes it on", () => {
    expect(plugin("HydrologyCommands.cs")).toContain('["note"] = catchment["note"] is string cutShort ?');
  });
});
