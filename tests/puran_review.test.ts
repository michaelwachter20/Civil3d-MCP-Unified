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
  it("returns the paper per layout, matches by size, and warns only when it fell back", () => {
    const publisher = read("Civil3D-MCP-Plugin", "PdfPublisher.cs");
    expect(publisher).toContain('pages.Add(new Dictionary<string, object?> { ["layout"] = layoutNames[index], ["paper"] = paper, ["plotScale"] = scale.Text });');
    expect(publisher).toContain("if (SameSizeMedia(media, layoutSizeMm) is { } sameSize) return (sameSize, false);");
    expect(publisher).toContain("if (fit != null && fallback && !scale.FitToPaper)");
    const paperMath = read("Civil3D-MCP-Plugin", "PaperMath.cs");
    expect(paperMath).toContain('"the sheet is bigger than that paper, so part of it may be cut off"');
    expect(paperMath).toContain('"the whole sheet is on it, with blank paper around it"');
    // No paper of the sheet's size: the smallest one it fits on (a 32x24 sheet on 36x24), before 11x17.
    expect(publisher).toContain("if (SmallestHolding(media, layoutSizeMm, settings.PlotPaperUnits != PlotPaperUnit.Millimeters) is { } holding) return (holding, true);");
    expect(publisher.indexOf("SmallestHolding(media, layoutSizeMm)")).toBeLessThan(publisher.indexOf('name.Contains("ANSI_B"'));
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
    expect(publisher).toContain('["plotScale"] = scale.Text');
    expect(publisher).toContain("if (scale.FitToPaper && fit != null)");
    expect(publisher).toMatch(/else if \(!scale\.FitToPaper && scale\.Ratio is \{ \} ratio && Math\.Abs\(ratio - 1\) > 1e-6\)/);
    expect(publisher).toContain("var pdfPages = ReadPdfPageSizes(outputPath);");
    expect(publisher).toContain('pages[index]["pdfPageInches"]');
    expect(publisher).toContain("!SameSize((width * 25.4 / 72, height * 25.4 / 72), expected)");
    // The paper math has no AutoCAD types, so the .NET harness tests it.
    const paperMath = read("Civil3D-MCP-Plugin", "PaperMath.cs");
    expect(paperMath).not.toMatch(/Autodesk\./);
    expect(read("tests", "FileBoundaryHarness", "Program.cs")).toContain("PaperMathChecks.Run();");
  });
});

describe("sheets on different papers, and a PDF Civil 3D still holds", () => {
  it("checks every sheet's paper before plotting, refusing a mix, and reads the PDF back shared", () => {
    const publisher = read("Civil3D-MCP-Plugin", "PdfPublisher.cs");
    // Seen live 2026-12-10: Letter and Arch D sheets in one PDF failed at BeginPage (eInvalidPlotInfo).
    const check = publisher.indexOf("var byPaper = planned.GroupBy(sheet => sheet.Paper).ToList();");
    expect(check).toBeGreaterThan(0);
    expect(check).toBeLessThan(publisher.indexOf("using var engine = PlotFactory.CreatePublishEngine();"));
    expect(publisher).toContain("one PDF from Civil 3D holds one paper and one rotation");
    // Seen live 2026-12-10: the same paper rotated 90 degrees on one layout and 0 on another failed too.
    expect(publisher).toContain('planned.Add((name, setup.Rotation == PlotRotation.Degrees000 ? setup.Paper : $"{setup.Paper} rotated {RotationDegrees(setup.Rotation)} degrees"));');
    expect(publisher).toContain("can''t be plotted to PDF".replace("''", "'"));
    // A plain read failed while Civil 3D still held the file.
    expect(publisher).toContain("FileShare.ReadWrite | FileShare.Delete");
    // A sheet set to Fit to paper gets the scaling warning only.
    expect(publisher).toContain("if (fit != null && fallback && !scale.FitToPaper)");
  });
});

describe("a paper named in part, and a paper smaller than the sheet", () => {
  it("takes the sheet's own way round from its size, and warns when an asked-for paper cuts a sheet off", () => {
    const publisher = read("Civil3D-MCP-Plugin", "PdfPublisher.cs");
    // Seen live 2026-12-10: "ARCH_D" put upright plotter sheets (no size in their paper names) on sideways ARCH D.
    expect(publisher).toContain("?? (layoutSizeMm.Width > 0 && layoutSizeMm.Height > 0 ? layoutSizeMm.Width >= layoutSizeMm.Height : true);");
    expect(publisher).toContain("give paperSize as one full paper name (e.g. {byPaper[0].Key.Split(' ')[0]})");
    // Fit is set whenever the paper isn't the sheet's size, asked for or not.
    expect(publisher).toContain("ownSize ? null : DescribeFit(layoutSize, MediaSizeMm(paper))");
    expect(publisher).toContain('if (fit != null && !fallback && !scale.FitToPaper && fit.Contains("cut off", StringComparison.Ordinal))');
  });
});
