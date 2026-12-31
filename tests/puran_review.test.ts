// Guards the fix from the review of puran-water/autocad-mcp (MIT; ideas taken, nothing copied): a workflow that makes
// several changes in one call reports a refused later step as failed (finished steps stay), never not_started
// ("nothing ran"). Found in review: project_startup made the template drawing, then its save was refused
// (CIVIL3D.CONFLICT) and the AI was told nothing ran, inviting a resend that would make a second drawing.
// Also from that review (plugin changes checked in its source; no Civil 3D here):
// - a PDF page says which paper it went on; a layout whose paper DWG To PDF doesn't name goes on the device's paper of
//   the same size (Letter is ANSI_A; seen live 2026-12-10, it went on 11x17), with a warning only when none fits;
// - each page reports its plot scale, and the page sizes are read back from the finished PDF (warnings when a sheet is
//   scaled, not full size, or a page isn't its paper's size; the paper math is tested in the .NET harness);
// - a call that ends after the server stopped waiting is kept (how it ended) and shown by health.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { markStepsMayHaveRun, outcomeOf, outcomeOfExecuteError } from "../src/utils/callOutcome.js";
import { WORKFLOW_DOMAIN_DEFINITION } from "../src/tools/domains/workflowDomain.js";

const coded = (code: string) => Object.assign(new Error("refused"), { code });

describe("markStepsMayHaveRun", () => {
  it("makes a coded answer from Civil 3D failed once something was sent, even a code that alone means nothing ran", () => {
    const error = markStepsMayHaveRun(coded("CIVIL3D.CONFLICT"), true);
    expect(outcomeOf(error)).toBe("failed");
    expect(outcomeOfExecuteError(error)).toBe("failed");
  });

  it("leaves errors from before sending, uncoded transport errors, cancellations and marked errors alone", () => {
    expect(outcomeOf(markStepsMayHaveRun(coded("CIVIL3D.CONFLICT"), false))).toBeUndefined();
    expect(outcomeOf(markStepsMayHaveRun(new Error("socket closed"), true))).toBeUndefined();
    expect(outcomeOf(markStepsMayHaveRun(coded("CIVIL3D.CANCELLED"), true))).toBeUndefined();
    const unknown = Object.assign(coded("CIVIL3D.TIMEOUT"), { outcome: "unknown" });
    expect(outcomeOf(markStepsMayHaveRun(unknown, true))).toBe("unknown");
  });
});

describe("workflows with several changes", () => {
  it("pass their errors through markStepsMayHaveRun", async () => {
    for (const name of ["project_startup", "project_reference_setup", "feature_line_to_grading", "survey_import_adjust_figures"]) {
      const action = WORKFLOW_DOMAIN_DEFINITION.actions[name];
      expect(action, name).toBeDefined();
      expect(action.execute.toString(), name).toContain("markStepsMayHaveRun");
    }
    // A read-only workflow is left as it was.
    expect(WORKFLOW_DOMAIN_DEFINITION.actions.drawing_readiness_audit.execute.toString()).not.toContain("markStepsMayHaveRun");
  });
});

const read = (...parts: string[]) => readFileSync(join(import.meta.dirname, "..", ...parts), "utf8");

describe("PDF publishing says which paper each page went on", () => {
  // Since 3.4.1 AutoCAD's PUBLISH puts each sheet on its own Page Setup's paper; the plugin no longer chooses one.
  it("returns each layout's own paper and plot scale per page", () => {
    const publisher = read("Civil3D-MCP-Plugin", "PdfPublisher.cs");
    expect(publisher).toContain('pages.Add(new Dictionary<string, object?> { ["layout"] = sheet.Layout, ["paper"] = sheet.Paper, ["plotScale"] = sheet.Scale.Text, ["plotStyle"] = sheet.PlotStyle.Length > 0 ? sheet.PlotStyle : null });');
    expect(publisher).toContain("new(drawing, layout.LayoutName, layout.CanonicalMediaName ?? string.Empty, (layout.PlotPaperSize.X, layout.PlotPaperSize.Y), ScaleOf(layout), layout.CurrentStyleSheet ?? string.Empty);");
    const commands = read("Civil3D-MCP-Plugin", "PlanProductionCommands.cs");
    expect(commands.match(/\["pages"\] = pdf\.Pages,/g)).toHaveLength(2);
    expect(commands.match(/\["warnings"\] = pdf\.Warnings\.Count > 0 \? pdf\.Warnings : null,/g)).toHaveLength(2);
    // The publish answer used to keep only three fields; the pages and warnings must reach the AI.
    expect(read("src", "tools", "domains", "planProductionDomain.ts"))
      .toContain("responseSchema: z.object({ outputPath: z.string(), sheetsPublished: z.number(), published: z.boolean() }).passthrough(),");
  });
});

describe("a call that ends after the server stopped waiting", () => {
  it("is kept with how it ended and shown by health, and the unknown advice points there", () => {
    const runtime = read("Civil3D-MCP-Plugin", "PluginRuntime.cs");
    expect(runtime).toMatch(/if \(cancellationToken\.IsCancellationRequested\)\s*\{\s*NoteFinishedAfterCallerLeft\(method, CurrentRequestId\.Value, timer\.ElapsedMilliseconds, ended, endCode\);/);
    expect(runtime).toContain('(ended, endCode) = ("error", ex.Code);');
    expect(runtime).toContain('(ended, endCode) = ("cancelled", "CIVIL3D.CANCELLED");');
    expect(runtime).toContain("while (LateFinishes.Count > LateFinishesKept) LateFinishes.Dequeue();");
    expect(read("Civil3D-MCP-Plugin", "DrawingCommands.cs")).toContain('["finishedAfterCallerLeft"] = PluginRuntime.FinishedAfterCallerLeft(),');
    expect(read("src", "utils", "callOutcome.ts")).toContain("finishedAfterCallerLeft");
    // The id as text, not with its JSON quotes.
    expect(runtime).toContain('["requestId"] = requestId?.Trim(\'"\'),');
  });
});

describe("every published PDF is checked for sheet size and scale", () => {
  it("reports each page's plot scale and its size in the PDF, and warns when either is off", () => {
    const publisher = read("Civil3D-MCP-Plugin", "PdfPublisher.cs");
    expect(publisher).toContain('["plotScale"] = sheet.Scale.Text');
    expect(publisher).toContain("if (sheet.Scale.FitToPaper)");
    expect(publisher).toMatch(/else if \(sheet\.Scale\.Ratio is \{ \} ratio && Math\.Abs\(ratio - 1\) > 1e-6\)/);
    expect(publisher).toContain("var pdfPages = ReadPdfPageSizes(outputPath);");
    expect(publisher).toContain('pages[index]["pdfPageInches"]');
    // Against the sheet's own paper size, either way round.
    expect(publisher).toContain("!SameSize((width * 25.4 / 72, height * 25.4 / 72), expected)");
    expect(publisher).toContain("var expected = sheets[index].SizeMm;");
    // The paper math has no AutoCAD types, so the .NET harness tests it.
    const paperMath = read("Civil3D-MCP-Plugin", "PaperMath.cs");
    expect(paperMath).not.toMatch(/Autodesk\./);
    expect(read("tests", "FileBoundaryHarness", "Program.cs")).toContain("PaperMathChecks.Run();");
  });
});

describe("sheets on different papers, and a PDF Civil 3D still holds", () => {
  // The plot engine took one paper and rotation per PDF (Letter and Arch D sheets failed at BeginPage, 2026-12-10);
  // AutoCAD's PUBLISH writes mixed papers into one multi-sheet PDF, so since 3.4.1 a mix isn't refused.
  it("doesn't refuse a mix of papers any more, and reads the PDF back shared", () => {
    const publisher = read("Civil3D-MCP-Plugin", "PdfPublisher.cs");
    expect(publisher).not.toContain("one PDF from Civil 3D holds one paper and one rotation");
    // A plain read failed while Civil 3D still held the file.
    expect(publisher).toContain("FileShare.ReadWrite | FileShare.Delete");
  });
});

describe("a paper or plot style asked for", () => {
  // Until 3.4.0 the plugin chose a paper from paperSize (by name and the sheet's way round) and set plotStyleTable.
  // AutoCAD's PUBLISH uses each sheet's Page Setup, so both are refused, saying where to change them.
  it("is refused before anything runs, pointing at Page Setup", () => {
    const publisher = read("Civil3D-MCP-Plugin", "PdfPublisher.cs");
    const refusal = publisher.indexOf("paperSize and plotStyleTable can't override them");
    expect(refusal).toBeGreaterThan(0);
    expect(refusal).toBeLessThan(publisher.indexOf("await RunPublishCommandAsync(sheetList);"));
    expect(publisher).toContain("change the layouts' Page Setup (with the user's OK)");
  });
});
