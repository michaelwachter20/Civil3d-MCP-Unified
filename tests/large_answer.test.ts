// Guards src/tools/largeAnswer.ts (fitAnswer, trimToBudget): an answer over the inline budget keeps its shape, its
// longest lists are cut to a prefix that fits, every cut is listed with kept/total (a cut list must never read as
// complete), and the note says how to read the rest. Pure unit test.

import { afterEach, describe, expect, it } from "vitest";
import { fitAnswer, MAX_INLINE_BYTES, maxInlineBytes, trimToBudget } from "../src/tools/largeAnswer.js";

afterEach(() => {
  delete process.env.CIVIL3D_MAX_INLINE_KB;
});

describe("fitAnswer", () => {
  it("leaves an answer that fits alone", () => {
    const result = { name: "Elm Street", points: [1, 2, 3] };
    const serialized = JSON.stringify(result);
    expect(fitAnswer(result, serialized)).toEqual({ result, text: serialized });
  });

  it("cuts the long list of a huge answer to a prefix, says what it kept, and keeps the plain values", () => {
    const entities = Array.from({ length: 60000 }, (_, index) => ({ index, startStation: index * 10.5, type: "tangent", grade: 0.012345 }));
    const result = { name: "Elm Street EG", entityCount: entities.length, entities };
    const serialized = JSON.stringify(result, null, 2);
    expect(Buffer.byteLength(serialized)).toBeGreaterThan(MAX_INLINE_BYTES);

    const fitted = fitAnswer(result, serialized, "civil3d://reports/1");
    expect(Buffer.byteLength(fitted.text)).toBeLessThan(MAX_INLINE_BYTES);
    const answer = fitted.result as { truncated: boolean; cutLists: Array<{ path: string; kept: number; total: number }>; answer: { name: string; entityCount: number; entities: Array<{ index: number }> } };
    expect(answer.truncated).toBe(true);
    expect(answer.answer.name).toBe("Elm Street EG");
    expect(answer.answer.entityCount).toBe(60000);
    expect(Array.isArray(answer.answer.entities)).toBe(true);
    expect(answer.answer.entities[0].index).toBe(0);
    expect(answer.cutLists).toEqual([{ path: "/entities", kept: answer.answer.entities.length, total: 60000 }]);
    expect(answer.answer.entities.length).toBeGreaterThan(100);
    expect(fitted.text).toContain("civil3d_report action=page uri=civil3d://reports/1");
  });

  it("says to ask for less when the whole answer couldn't be kept", () => {
    const result = { rows: Array.from({ length: 80000 }, () => "x".repeat(100)) };
    const fitted = fitAnswer(result, JSON.stringify(result));
    expect(fitted.text).toContain("Ask for less");
    expect(fitted.text).not.toContain("civil3d_report");
  });

  it("cuts a very long string", () => {
    const result = { report: "line\n".repeat(600000) };
    const fitted = fitAnswer(result, JSON.stringify(result));
    expect(Buffer.byteLength(fitted.text)).toBeLessThan(10000);
    expect(fitted.text).toContain("3000000 characters");
  });

  it("takes its budget from CIVIL3D_MAX_INLINE_KB, never below 16 KB", () => {
    process.env.CIVIL3D_MAX_INLINE_KB = "64";
    expect(maxInlineBytes()).toBe(64 * 1024);
    process.env.CIVIL3D_MAX_INLINE_KB = "1";
    expect(maxInlineBytes()).toBe(MAX_INLINE_BYTES);
  });
});

describe("trimToBudget", () => {
  it("cuts the biggest list first and names nested lists by JSON pointer", () => {
    const value = {
      networks: [{ name: "Storm", pipes: Array.from({ length: 5000 }, (_, index) => ({ name: `P-${index}`, length: 12.5 })) }],
      structures: Array.from({ length: 10 }, (_, index) => ({ name: `MH-${index}` })),
    };
    const { value: trimmed, cut } = trimToBudget(value, 20000);
    expect(Buffer.byteLength(JSON.stringify(trimmed))).toBeLessThanOrEqual(20000);
    expect(cut.map((entry) => entry.path)).toEqual(["/networks/0/pipes"]);
    expect((trimmed as typeof value).structures).toHaveLength(10);
  });

  it("doesn't change the value it was given", () => {
    const value = { rows: Array.from({ length: 1000 }, (_, index) => index) };
    trimToBudget(value, 100);
    expect(value.rows).toHaveLength(1000);
  });
});
