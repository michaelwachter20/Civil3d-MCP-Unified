// Guards the cutting of big key-value answers (src/tools/largeAnswer.ts) and their paging (civil3d_report,
// reportDomain.ts). A C# result keyed by layer or handle couldn't be cut: only lists were halved, so the last resort
// blanked every top-level value, and a write's answer lost even success and verified (2026-12-04, from the review of
// bimwright/dwg-mcp). Maps of 8 keys or more are now halved like lists and named in cutLists with kind "map", the last
// resort keeps the small values, and civil3d_report pages a map by entry. No Civil 3D.

import { afterEach, describe, expect, it } from "vitest";
import { trimToBudget } from "../src/tools/largeAnswer.js";
import { pageReport } from "../src/tools/domains/reportDomain.js";
import { clearReportResourcesForTesting, maybeStoreReportResource } from "../src/tools/reportResourceStore.js";

afterEach(() => clearReportResourcesForTesting());

/** An execute answer whose bulk is a map keyed by handle. */
function byHandle(count: number) {
  return {
    action: "execute",
    result: {
      success: true,
      committed: true,
      verified: { status: "match", checks: 1 },
      verificationWarning: "1 object differs",
      result: Object.fromEntries(Array.from({ length: count }, (_, index) => [`9${index.toString(16).padStart(4, "0")}`, { layer: `L-${index % 7}`, length: index * 1.5 }])),
    },
  };
}

describe("a big key-value answer", () => {
  it("is cut like a list: first keys kept, the cut named as a map, and the facts beside it kept", () => {
    const { value, cut } = trimToBudget(byHandle(5000), 20_000);
    const result = (value as ReturnType<typeof byHandle>).result;
    expect(result.success).toBe(true);
    expect(result.committed).toBe(true);
    expect(result.verified).toEqual({ status: "match", checks: 1 });
    expect(result.verificationWarning).toBe("1 object differs");
    const kept = Object.keys(result.result);
    expect(kept.length).toBeGreaterThan(0);
    expect(kept.length).toBeLessThan(5000);
    expect(kept[0]).toBe("90000");
    expect(cut).toEqual([{ path: "/result/result", kept: kept.length, total: 5000, kind: "map" }]);
    expect(Buffer.byteLength(JSON.stringify(value), "utf8")).toBeLessThanOrEqual(20_000);
  });

  it("leaves a record with a few fields alone and keeps small values even in the last resort", () => {
    const huge = { action: "query", result: { success: true, note: "x".repeat(10), blob: { a: "y".repeat(1500), b: "y".repeat(1500), c: "y".repeat(1500) } } };
    const { value } = trimToBudget(huge, 2_000);
    const result = (value as typeof huge).result as Record<string, unknown>;
    expect(result.success).toBe(true);
    expect(result.note).toBe("x".repeat(10));
  });

  it("can be paged by entry from the kept report", () => {
    const answer = byHandle(2500);   // big enough to be kept as a report
    const kept = maybeStoreReportResource("execute", JSON.stringify(answer))!;
    const page = pageReport(kept.uri, "/result/result", 100, 100);
    expect(page).toMatchObject({ kind: "map", total: 2500, offset: 100, returned: 100, nextOffset: 200 });
    expect(Object.keys(page.entries as object)[0]).toBe(Object.keys(answer.result.result)[100]);
    expect(pageReport(kept.uri, "/result/result", 2450, 100)).toMatchObject({ returned: 50, nextOffset: null });
    // A small object is still described, so a path can be chosen.
    expect(pageReport(kept.uri, "/result")).toMatchObject({ kind: "object" });
  });
});