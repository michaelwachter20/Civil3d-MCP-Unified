// Guards the ideas taken from the review of queue group 18 (2026-12-10; ideas only, nothing copied):
// - target_mapping_set returns the targets it replaced;
// - civil3d_alignment pi_table (the PI table) and create_curb_return (a connected alignment);
// - civil3d_execute refuses a direct write to an object the script opened only for read;
// - civil3d_qc clearance_check (swept paths against obstacles);
// - civil3d_alignment export_landxml (LandXML 1.2, read back);
// - the AI test set (tests/evals/cases.json, scripts/eval-ai.mjs).
// Plugin changes are checked in its source; the PI and LandXML arithmetic in the .NET harness (AlignmentPiChecks).

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { ALIGNMENT_DOMAIN_DEFINITION } from "../src/tools/domains/alignmentDomain.js";
import { QC_DOMAIN_DEFINITION } from "../src/tools/domains/qcDomain.js";

const plugin = (file: string) => readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", file), "utf8");
const supported = ALIGNMENT_DOMAIN_DEFINITION.exposures[0].supportedActions;

describe("group 18 ideas", () => {
  it("target_mapping_set answers with the targets it replaced", () => {
    expect(plugin("CorridorEditingCommands.cs")).toContain('["previousTargetNames"] = previous,');
  });

  it("pi_table is a read worked out from the pieces, with Civil 3D's own PI beside simple curves", () => {
    const action = ALIGNMENT_DOMAIN_DEFINITION.actions.pi_table;
    expect(action.capabilities).toEqual(["query", "inspect"]);
    expect(action.pluginMethods).toEqual(["alignmentPiTable"]);
    expect(supported).toContain("pi_table");
    expect(plugin("AlignmentCommands.cs")).toContain('answer["civil3dPi"] = new Dictionary<string, object?>');
  });

  it("create_curb_return is a create that needs approval, one arc between two roads", () => {
    const action = ALIGNMENT_DOMAIN_DEFINITION.actions.create_curb_return;
    expect(action.capabilities).toContain("create");
    expect(action.safeForRetry).toBe(false);
    expect(supported).toContain("create_curb_return");
    const good = { action: "create_curb_return", name: "CR-1", incomingAlignment: "A", incomingStation: 100, outgoingAlignment: "B", outgoingStation: 50, radius: 25, overlapIn: 5, overlapOut: 5 };
    expect(action.inputSchema.safeParse(good).success).toBe(true);
    expect(action.inputSchema.safeParse({ ...good, radius: 0 }).success).toBe(false);
    // Civil 3D refuses an overlap of 0 (checked live 2026-12-11), so both overlaps are required and more than 0.
    expect(action.inputSchema.safeParse({ ...good, overlapIn: 0 }).success).toBe(false);
    expect(action.inputSchema.safeParse({ ...good, overlapOut: undefined }).success).toBe(false);
    expect(plugin("AlignmentCommands.cs")).toContain('var overlapIn = PluginRuntime.GetRequiredDouble(parameters, "overlapIn");');
    // A three-centred return is one entity holding three arcs: the check reads arc sub-entities.
    expect(plugin("AlignmentCommands.cs")).toContain("if (entity[subIndex] is AlignmentSubEntityArc arc)");
    expect(plugin("AlignmentCommands.cs")).toContain("returnId = Alignment.CreateConnectedAlignment(name, incoming.SiteId, layerId, styleId, labelSetId, settings);");
  });

  it("refuses a write to an object opened for read, in a write or a preview", () => {
    const check = plugin("ScriptSymbolCheck.cs");
    expect(check).toContain("if (mode != ScriptMode.Read) RefuseWritesToReadOpened(tree, model);");
    expect(check).toContain('"Get" when method.ContainingType?.Name == "ScriptContext" => arguments.Count == 1');
    // A script-level `var x = ...` is a field of the script class: the first version missed it (found live).
    expect(check).toContain("var localType = local switch { ILocalSymbol variable => variable.Type, IFieldSymbol field => field.Type, _ => null };");
  });

  it("clearance_check is a read on path and obstacle layers", () => {
    const action = QC_DOMAIN_DEFINITION.actions.clearance_check;
    expect(action.capabilities).toEqual(["query", "analyze"]);
    expect(action.inputSchema.safeParse({ action: "clearance_check", obstacleLayers: ["C-CURB"] }).success).toBe(true);
    expect(action.inputSchema.safeParse({ action: "clearance_check", obstacleLayers: [] }).success).toBe(false);
    expect(plugin("ClearanceCommands.cs")).toContain('var pathPatterns = ReadPatterns(parameters, "pathLayers") ?? new List<string> { "ATR*" };');
  });

  it("export_landxml writes a file (approval) and reads it back", () => {
    const action = ALIGNMENT_DOMAIN_DEFINITION.actions.export_landxml;
    expect(action.capabilities).toContain("export");
    expect(supported).toContain("export_landxml");
    const commands = plugin("LandXmlCommands.cs");
    expect(commands).toContain('FileBoundary.WriteAllTextAtomic(outputPath, xml, new UTF8Encoding(false), overwrite, ".xml");');
    expect(commands).toContain("back = LandXml.Read(File.ReadAllText(written, Encoding.UTF8));");
  });

  it("the AI test set has unique cases, each with an instruction and a way to grade it", () => {
    const { cases } = JSON.parse(readFileSync(join(import.meta.dirname, "evals", "cases.json"), "utf8")) as {
      cases: { id: string; kind: string; instruction: string; check?: string; expect?: number }[];
    };
    expect(new Set(cases.map((item) => item.id)).size).toBe(cases.length);
    for (const item of cases) {
      expect(item.instruction.length).toBeGreaterThan(10);
      expect(["state", "answer", "refusal"]).toContain(item.kind);
      if (item.kind === "answer") expect(typeof item.expect).toBe("number");
      else expect(item.check).toMatch(/return/);
    }
  });
});

describe("group 19: commands that write files ask the user first", () => {
  it("acad_command asks in a window before a file-writing command, sharing the points window", () => {
    expect(plugin("AcadCommandGuard.cs")).toContain('"SAVEAS", "SAVE", "SAVEALL", "WBLOCK"');
    expect(plugin("ScriptCommands.cs")).toContain("await FileWriteGate.RequireAsync(fileCommand, tokens);");
    expect(plugin("FileWriteGate.cs")).toContain("ConsentWindow.Ask(");
    expect(plugin("PointCreationGate.cs")).toContain("return ConsentWindow.Ask(");
  });
});

describe("undo check, proxy dialog, empty PDF pages", () => {
  it("records each AI run's added and erased objects and checks them when the queued UNDO ends", () => {
    const guard = plugin("UndoGuard.cs");
    expect(guard).toContain("database.ObjectAppended += (_, e) => { RecordAiChange(state, e.DBObject, erased: false);");
    expect(guard).toContain("var stillThere = check.Added.Where(id => id.IsValid && !id.IsErased)");
    expect(plugin("DrawingCommands.cs")).toContain('["checkId"] = checkId,');
  });

  it("the undo action waits for the check and returns it as verified", async () => {
    const domain = readFileSync(join(import.meta.dirname, "..", "src", "tools", "domains", "drawingRuntimeDomain.ts"), "utf8");
    expect(domain).toContain('pluginMethods: ["undoDrawing", "getUndoCheck"]');
    expect(domain).toContain("return { ...answer, verified };");
  });

  it("opens drawings with PROXYNOTICE at 0 and puts it back", () => {
    const drawing = plugin("DrawingCommands.cs");
    expect(drawing).toContain("document = WithProxyNoticeOff(() => manager.Open(path, readOnly));");
    expect(drawing).toContain('App.SetSystemVariable("PROXYNOTICE", previous);');
  });

  it("flags a PDF page that came out empty", () => {
    expect(plugin("PaperMath.cs")).toContain("internal const long EmptyPageBytes = 256;");
    expect(plugin("PdfPublisher.cs")).toContain('pages[index]["empty"] = true;');
  });
});
