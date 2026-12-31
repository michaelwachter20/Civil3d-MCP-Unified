// Guards the actions built from the forum idea list on 2026-12-31: undo history (named history: a name with undo always asks for approval) and selection (civil3d_drawing), editing
// sheet viewports and layout tabs (civil3d_plan_production), the survey network check and LandXML points (civil3d_survey)
// and the corridor section at an exact station. What reads must not ask for approval, what writes must. Pure unit test.
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { hasApprovalRisk } from "../src/tools/approvalPolicy.js";
import { outcomeAdvice } from "../src/utils/callOutcome.js";
import type { DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { CORRIDOR_DOMAIN_DEFINITION } from "../src/tools/domains/corridorDomain.js";
import { GRADING_DOMAIN_DEFINITION as GRADING } from "../src/tools/domains/gradingDomain.js";
import { DRAWING_RUNTIME_DOMAIN_DEFINITION as DRAWING } from "../src/tools/domains/drawingRuntimeDomain.js";
import { PLAN_PRODUCTION_DOMAIN_DEFINITION as PLAN } from "../src/tools/domains/planProductionDomain.js";
import { SURVEY_DOMAIN_DEFINITION as SURVEY } from "../src/tools/domains/surveyDomain.js";

const asks = (definition: DomainToolDefinition, action: string) => {
  const { capabilities, safeForRetry } = definition.actions[action]!;
  return hasApprovalRisk({ toolName: definition.exposures[0]!.toolName, action, capabilities, safeForRetry });
};
const takes = (definition: DomainToolDefinition, action: string, args: object) =>
  definition.actions[action]!.inputSchema.safeParse({ action, ...args }).success;

describe("forum list actions, 2026-12-31", () => {
  const cases: Array<[string, DomainToolDefinition, boolean]> = [
    ["history", DRAWING, false],
    ["select", DRAWING, false],
    ["sheet_points", PLAN, false],
    ["sheet_view_edit", PLAN, true],
    ["layout_edit", PLAN, true],
    ["network_check", SURVEY, false],
    ["landxml_points", SURVEY, true],
    ["create", GRADING, true],
    ["plan_profile_sheet_create", PLAN, true],
  ];
  it.each(cases)("%s is offered, and asks for approval only when it writes", (action, definition, writes) => {
    expect(definition.exposures[0]!.supportedActions).toContain(action);
    expect(asks(definition, action)).toBe(writes);
  });

  it("takes only handles to select, and an empty list to clear", () => {
    expect(takes(DRAWING, "select", { handles: ["5687F"] })).toBe(true);
    expect(takes(DRAWING, "select", { handles: [] })).toBe(true);
    expect(takes(DRAWING, "select", { handles: ["EG"] })).toBe(false);
    expect(takes(DRAWING, "select", {})).toBe(false);
  });

  it("wants whole points and something to change", () => {
    expect(takes(PLAN, "sheet_view_edit", { layoutName: "C-101", worldX: 5 })).toBe(false);
    expect(takes(PLAN, "sheet_view_edit", { layoutName: "C-101", worldX: 5, worldY: 6, twistDegrees: 30 })).toBe(true);
    expect(takes(PLAN, "layout_edit", { layoutName: "C-101" })).toBe(false);
    expect(takes(PLAN, "layout_edit", { layoutName: "C-101", position: 1 })).toBe(true);
    expect(takes(PLAN, "sheet_points", { layoutName: "C-101", points: [] })).toBe(false);
  });

  it("presses Esc for a waiting command only when asked, and names points it skips", () => {
    const plugin = (file: string) => readFileSync(new URL(`../Civil3D-MCP-Plugin/${file}`, import.meta.url), "utf8");
    expect(plugin("ScriptCommands.cs")).toContain("if (cancelIfWaiting) document.SendStringToExecute(\"\\x03\\x03\", true, false, false);");
    expect(plugin("SurveyCommands.cs")).toContain("named.Contains(point.Name.Trim())");
    // The one place that switches tabs also puts a lost paper view back on the sheet.
    expect(plugin("LayoutTabs.cs")).toMatch(/manager\.CurrentLayout = layoutName;\s+ShowSheet\(document, manager\);/);
  });

  it("asks nothing for a dry run of the sheets, and never saves or writes a file for them", () => {
    const sheets = PLAN.actions.plan_profile_sheet_create!;
    expect(sheets.readOnlyWhen!({ dryRun: true })).toBe(true);
    expect(sheets.readOnlyWhen!({})).toBe(false);
    const plugin = readFileSync(new URL("../Civil3D-MCP-Plugin/PlanSheetCommands.cs", import.meta.url), "utf8");
    expect(plugin).not.toMatch(/SaveAs|QSAVE|File\.(Write|Copy|Create)/);
  });

  it("keeps the grading toolbar open until the grading is made", () => {
    // Closed just before, Create Grading ends at once and its answers run as commands (seen live 2026-12-31).
    const plugin = readFileSync(new URL("../Civil3D-MCP-Plugin/GradingCreator.cs", import.meta.url), "utf8");
    expect(plugin.indexOf("toolbar.CloseOpened()")).toBeGreaterThan(plugin.indexOf("CommandAsync(answers.ToArray())"));
    // The undo group is closed after the command has really ended: before, the command took the UNDO End as an answer.
    expect(plugin.indexOf("TryRunUndoAsync(document, \"_END\")")).toBeGreaterThan(plugin.indexOf("}, async () =>"));
    expect(plugin).toContain("Give surfaceName, the surface to grade to");
  });

  it("says a command that stopped may have left something, not that it was rolled back", () => {
    expect(outcomeAdvice("failed", "CIVIL3D.COMMAND_FAILED")).toMatch(/stays in the drawing/);
    expect(outcomeAdvice("failed", "CIVIL3D.COMMAND_FAILED", "It closed its window. Everything it had made was taken back.")).toBeUndefined();
    expect(outcomeAdvice("failed", "CIVIL3D.CONFLICT")).toMatch(/rolled back/);
  });

  it("keeps the real network adjustment out of reach and the corridor's exact station a read", () => {
    expect(SURVEY.exposures[0]!.supportedActions).not.toContain("network_adjust");
    expect(asks(CORRIDOR_DOMAIN_DEFINITION, "section_at")).toBe(false);
    expect(takes(CORRIDOR_DOMAIN_DEFINITION, "section_at", { corridorName: "Road", name: "Road", station: 105, exactStation: true })).toBe(true);
  });
});
