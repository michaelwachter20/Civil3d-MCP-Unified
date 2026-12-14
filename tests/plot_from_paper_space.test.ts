// Guards the fix for Civil 3D crashing during PDF publishes (2026-12-14): the publisher switches layouts to plot them,
// and switching layouts while a layout viewport was active (model space inside a sheet, CVPORT above 1) hung Civil 3D
// and took it down. The same single-sheet plot from paper space worked. PdfPublisher must leave the viewport for paper
// space before its first layout switch and around every switch, and put the user back afterwards. Checked as source
// text (no Civil 3D).

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const publisher = readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", "PdfPublisher.cs"), "utf8");

describe("PDF publishing switches layouts only from paper space", () => {
  it("leaves an active layout viewport only on a layout tab, never on Model", () => {
    const helper = publisher.slice(publisher.indexOf("internal static short? EnsurePaperSpace("));
    const body = helper.slice(0, helper.search(/\r?\n  }\r?\n/));
    expect(body).toContain('GetSystemVariable("TILEMODE")) != 0) return null;');
    expect(body).toContain('GetSystemVariable("CVPORT")');
    expect(body).toContain("SwitchToPaperSpace()");
  });

  it("goes to paper space before the first layout switch of a publish", () => {
    const publish = publisher.slice(publisher.indexOf("public static Result Publish("));
    const guard = publish.indexOf("var previousViewport = EnsurePaperSpace(document);");
    expect(guard).toBeGreaterThan(0);
    expect(guard).toBeLessThan(publish.indexOf("PlotInfoFor(document,"));
  });

  it("goes to paper space before and after every layout switch", () => {
    const plotInfo = publisher.slice(publisher.indexOf("PlotInfoFor(Document document,"));
    const sw = plotInfo.indexOf("manager.CurrentLayout = layoutName;");
    expect(sw).toBeGreaterThan(0);
    expect(plotInfo.lastIndexOf("EnsurePaperSpace(document);", sw)).toBeGreaterThan(0);
    expect(plotInfo.indexOf("EnsurePaperSpace(document);", sw)).toBeGreaterThan(sw);
  });

  it("every layout switch in the publisher goes through the guard", () => {
    const switches = [...publisher.matchAll(/manager\.CurrentLayout = /g)].length;
    // One in PlotInfoFor (guarded both sides) and the restore in finally (after the last guarded switch).
    expect(switches).toBe(2);
    expect(publisher).toMatch(/manager\.CurrentLayout = previousLayout;\r?\n\s*RestoreViewport\(document, previousViewport\);/);
  });
});
