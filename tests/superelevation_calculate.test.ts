// Guards civil3d_superelevation action=calculate on the server's side: what it sends, that a dry run needs no approval,
// and that every input it offers is read by the plugin (it sends its inputs as they are, which
// sent_arguments_parity.test.ts can't follow). ConnectionManager is mocked; the arithmetic itself is tested in
// tests/FileBoundaryHarness/SuperelevationMathChecks.cs.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { beforeEach, describe, expect, it, vi } from "vitest";

const { sendCommandMock } = vi.hoisted(() => ({ sendCommandMock: vi.fn() }));

vi.mock("../src/utils/ConnectionManager.js", () => ({
  withApplicationConnection: async <T>(operation: (client: { sendCommand: typeof sendCommandMock }) => Promise<T>) =>
    await operation({ sendCommand: sendCommandMock }),
}));

import { SUPERELEVATION_DOMAIN_DEFINITION } from "../src/tools/domains/superelevationDomain.js";

const calculate = SUPERELEVATION_DOMAIN_DEFINITION.actions.calculate;
const parse = (args: Record<string, unknown>) => calculate.inputSchema.parse({ action: "calculate", alignmentName: "CL", ...args }) as never;
const inputs = Object.keys((calculate.inputSchema as unknown as { shape: Record<string, unknown> }).shape).filter((name) => name !== "action");

describe("superelevation calculate", () => {
  beforeEach(() => {
    sendCommandMock.mockReset();
    sendCommandMock.mockResolvedValue({});
  });

  it("sends what it was given and nothing it assumed", async () => {
    await calculate.execute(parse({ rateTable: "Made up 8%", designSpeed: 50, dryRun: true }));
    expect(sendCommandMock).toHaveBeenCalledWith("calculateSuperelevation", { alignmentName: "CL", rateTable: "Made up 8%", designSpeed: 50, dryRun: true });
  });

  it("needs approval, except for a dry run", () => {
    expect(calculate.capabilities).toContain("edit");
    expect(calculate.readOnlyWhen!(parse({ dryRun: true }))).toBe(true);
    expect(calculate.readOnlyWhen!(parse({ dryRun: false }))).toBe(false);
    expect(calculate.readOnlyWhen!(parse({}))).toBe(false);
  });

  it("offers every input on the main tool, and the plugin reads each one", () => {
    const plugin = readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", "SuperelevationCommands.cs"), "utf8");
    const handler = plugin.slice(plugin.indexOf("CalculateSuperelevationAsync("), plugin.indexOf("SetSuperelevationStationAsync("));
    const tool = SUPERELEVATION_DOMAIN_DEFINITION.exposures.find((exposure) => exposure.toolName === "civil3d_superelevation")!;
    expect(tool.supportedActions).toContain("calculate");
    expect(inputs.length).toBeGreaterThan(10);
    for (const input of inputs) {
      expect(tool.inputShape, input).toHaveProperty(input);
      expect(handler, input).toContain(`parameters, "${input}"`);
    }
  });

  it("no longer lists the set action, which could only refuse", () => {
    expect(SUPERELEVATION_DOMAIN_DEFINITION.actions).not.toHaveProperty("set");
  });
});
