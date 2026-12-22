// Guards the fixes from the full audit of 2026-12-22 on the Node.js side: what a pipe that can't be big enough is
// called, profile totals over the reported range, surfaces without a figure, the request size limit, the outcome of a
// call that only looked things up, the orchestrator's action choice, names with dots, job names, URLs in lessons, and
// two backups in one second. No Civil 3D: the plugin connection is a fake, and files live in temporary folders.

import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { z } from "zod";

const fake = vi.hoisted(() => ({
  send: async (_method: string, _params: unknown): Promise<unknown> => ({}),
}));
vi.mock("../src/utils/ConnectionManager.js", () => ({
  withApplicationConnection: async (operation: (client: { sendCommand: (method: string, params?: unknown) => Promise<unknown> }) => Promise<unknown>) =>
    await operation({ sendCommand: async (method, params = {}) => await fake.send(method, params) }),
}));

import { routeIntent } from "../src/orchestration/IntentRouter.js";
import { executeCivil3DOrchestrate } from "../src/tools/civil3d_orchestrate.js";
import { TOOL_CATALOG } from "../src/orchestration/ToolCatalog.js";
import { PIPE_DOMAIN_DEFINITION } from "../src/tools/domains/pipeDomain.js";
import { PROFILE_DOMAIN_DEFINITION } from "../src/tools/domains/profileDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";
import { jobDataProblems, jobNames } from "../src/tools/generalKnowledge.js";
import { invalidateJobIndex } from "../src/tools/projectDb.js";
import { addProjectNote, seriesKey, seriesKeyOfStem, setActiveDrawingResolverForTesting, typedStem } from "../src/tools/projectNotes.js";
import { openDrawingByName, setOpenDrawingHooksForTesting } from "../src/tools/openDrawing.js";
import { findManifestAction } from "../src/tools/toolManifest.js";
import { keepBackup } from "../src/utils/atomicFiles.js";
import { outcomeOf } from "../src/utils/callOutcome.js";
import { markRequestSent, requestSent, runAside, runWithRequestId } from "../src/utils/requestContext.js";
import { ApplicationClientConnection } from "../src/utils/SocketClient.js";

afterEach(() => {
  fake.send = async () => ({});
});

describe("pipes", () => {
  const network = (parts: { parts: string[]; pipeParts?: string[] }) => {
    const resized: unknown[] = [];
    fake.send = async (method, params) => {
      if (method === "getPipeNetwork") {
        return { name: "Storm", partsList: "standard", units: "feet", pipes: [{ name: "P-1", diameter: 1, slope: 0.01, slopePercent: 1, partSizeName: "12 inch Concrete Pipe", length: 100 }] };
      }
      if (method === "listPipePartsCatalog") return { partsLists: [{ name: "Standard", ...parts }] };
      if (method === "resizePipeInNetwork") { resized.push(params); return { resized: true }; }
      return {};
    };
    return resized;
  };
  const size = async (flow: number) => {
    const action = PIPE_DOMAIN_DEFINITION.actions.size_network;
    return await action.execute(action.inputSchema.parse({ action: "size_network", networkName: "Storm", defaultDesignFlow: flow, applyChanges: true }));
  };

  it("a flow no pipe in the list can carry is 'undersized' and nothing is swapped", async () => {
    const resized = network({ parts: ["12 inch Concrete Pipe", "15 inch Concrete Pipe"] });
    expect(JSON.stringify(await size(500))).toContain("\"undersized\"");
    expect(resized).toEqual([]);
  });

  it("sizes from the pipes alone, never from a structure in the same list", async () => {
    const resized = network({ parts: ["12 inch Concrete Pipe", "36 inch Concrete Pipe", "24 inch Round Structure"], pipeParts: ["12 inch Concrete Pipe", "36 inch Concrete Pipe"] });
    await size(15);
    expect(resized).toHaveLength(1);
    expect(JSON.stringify(resized)).toContain("36 inch Concrete Pipe");
  });

  it("a pressure pipe needs its elevations", () => {
    const schema = PIPE_DOMAIN_DEFINITION.actions.add_pressure_pipe.inputSchema;
    const args = { action: "add_pressure_pipe", networkName: "Water", partName: "8 in", startPoint: { x: 0, y: 0 }, endPoint: { x: 10, y: 0 } };
    expect(schema.safeParse(args).success).toBe(false);
    expect(schema.safeParse({ ...args, startPoint: { x: 0, y: 0, z: 90 }, endPoint: { x: 10, y: 0, z: 90 } }).success).toBe(true);
  });
});

describe("surfaces and profiles", () => {
  it("a grid volume surface is listed", () => {
    const schema = SURFACE_DOMAIN_DEFINITION.actions.list.responseSchema as z.ZodTypeAny;
    const problems = (type: string) => schema.safeParse({ surfaces: [{ name: "Cut", handle: "1A", type }] }).error?.issues.filter((issue) => issue.path.at(-1) === "type") ?? [];
    expect(problems("GridVolume")).toEqual([]);
    expect(problems("Nonsense")).toHaveLength(1);
  });

  it("add_curve offers only the curve Civil 3D's API can add", () => {
    const schema = PROFILE_DOMAIN_DEFINITION.actions.add_curve.inputSchema;
    const args = { action: "add_curve", alignmentName: "A", profileName: "FG", pviStation: 100, station: 100, length: 50, curveLength: 50 };
    expect(schema.safeParse({ ...args, curveType: "symmetric_parabola" }).success).toBe(true);
    expect(schema.safeParse({ ...args, curveType: "asymmetric_parabola" }).success).toBe(false);
  });
});

describe("what reached Civil 3D", () => {
  it("a lookup that goes with a call doesn't count as the call being sent", async () => {
    await runWithRequestId("aside", async () => {
      await runAside(async () => { markRequestSent(); });
      expect(requestSent()).toBe(false);
      markRequestSent();
      expect(requestSent()).toBe(true);
    });
  });

  it("a request over the plugin's limit is refused here, unsent", async () => {
    const connection = new ApplicationClientConnection("127.0.0.1", 1);
    const written: string[] = [];
    connection.isConnected = true;
    connection.socket.write = ((text: string) => { written.push(text); return true; }) as never;
    await runWithRequestId("big", async () => {
      const error = await connection.sendCommand("executeCode", { code: "é".repeat(600_000) }).catch((caught: unknown) => caught) as Error & { code?: string };
      expect(error.code).toBe("CIVIL3D.INVALID_INPUT");
      expect(outcomeOf(error)).toBe("not_started");
      expect(requestSent()).toBe(false);
    });
    expect(written).toEqual([]);
    connection.socket.destroy();
  });
});

describe("civil3d_orchestrate", () => {
  it("a named tool gets the action its words ask for", () => {
    const route = (request: string) => { const { match } = routeIntent(request); return `${match.toolName} ${match.action}`; };
    expect(route("civil3d_surface statistics")).toBe("civil3d_surface get_statistics");
    expect(route("run civil3d_surface delete EG")).toBe("civil3d_surface delete");
    expect(route("civil3d_alignment create")).toBe("civil3d_alignment create");
    expect(route("compare volume between surfaces")).toMatch(/^civil3d_surface_volume_calculate /);
  });

  it("never waits for a field the action doesn't take", () => {
    const wrong = TOOL_CATALOG.flatMap((entry) => {
      const shape = (findManifestAction(entry.toolName, entry.action)?.actionDefinition.inputSchema as { shape?: object } | undefined)?.shape;
      return shape ? entry.requiredFields.filter((field) => !(field in shape)).map((field) => `${entry.toolName} ${entry.action}: ${field}`) : [];
    });
    expect(wrong).toEqual([]);
  });

  it("runs nothing when nothing in the request matched a tool", async () => {
    const sent: string[] = [];
    fake.send = async (method) => { sent.push(method); return {}; };
    const answer = await executeCivil3DOrchestrate({ request: "check k values", execute: true });
    expect(answer.status).toBe("needs_input");
    expect(answer.canExecute).toBe(false);
    expect(sent).toEqual([]);
  });
});

// Found live on 2026-12-22; the plugin can't run here, so these keep the fixes from being taken out unnoticed.
describe("found while testing in Civil 3D", () => {
  const plugin = (file: string) => readFileSync(join(process.cwd(), "Civil3D-MCP-Plugin", file), "utf8");

  it("a measurement puts the drawing's unsaved mark back, after its transaction is closed", () => {
    const code = plugin("CivilExecution.cs");
    const measure = code.slice(code.indexOf("Task<T> MeasureAsync<T>"), code.indexOf("Task<T> WithDocumentLockAsync<T>"));
    expect(measure).toMatch(/ModifiedMarkGuard\.Remember[\s\S]*try\s*\{[\s\S]*using var transaction[\s\S]*\}\s*finally\s*\{\s*markGuard\.RestoreIfNothingKept\(\);/);
  });

  it("a script may read a type's name and nothing else of reflection", () => {
    const check = plugin("ScriptSymbolCheck.cs");
    expect(check).toContain('typeName == "System." + "Reflection.MemberInfo" && member == "Name"');
    expect(check).toContain('new("System." + "Reflection.", null, "reflection or dynamic loading")');
  });
});

describe("knowledge files", () => {
  let root: string;
  const previous = process.env.PROJECT_KNOWLEDGE_DIR;

  beforeEach(() => {
    root = mkdtempSync(join(tmpdir(), "civil3d-audit-"));
    process.env.PROJECT_KNOWLEDGE_DIR = root;
    mkdirSync(join(root, "projects"));
    writeFileSync(join(root, "projects", "elm-street-drainage.db"), readFileSync(join(import.meta.dirname, "fixtures", "fixture.db")));
    setActiveDrawingResolverForTesting(async () => undefined);
    invalidateJobIndex();
  });

  afterEach(() => {
    if (previous === undefined) delete process.env.PROJECT_KNOWLEDGE_DIR; else process.env.PROJECT_KNOWLEDGE_DIR = previous;
    setActiveDrawingResolverForTesting(undefined);
    setOpenDrawingHooksForTesting(undefined);
    invalidateJobIndex();
    rmSync(root, { recursive: true, force: true });
  });

  it("a web address isn't a network path, a share still is", () => {
    expect(jobDataProblems("See https://help.autodesk.com/view/CIV3D/2027/ENG/", [])).toEqual([]);
    expect(jobDataProblems("Templates are on //fileserver/standards", [])[0]).toMatch(/network path/);
    expect(jobDataProblems("Folder:\\\\fileserver\\standards", [])[0]).toMatch(/network path/);
  });

  it("checks a long unbroken text quickly", () => {
    const started = performance.now();
    jobDataProblems("a".repeat(100_000), []);
    expect(performance.now() - started).toBeLessThan(2_000);
  });

  it("another program's .json in the projects folder doesn't become a job name", () => {
    writeFileSync(join(root, "projects", "settings.json"), JSON.stringify({ theme: "dark" }));
    writeFileSync(join(root, "projects", "oak-ridge.json"), JSON.stringify({ name: "Oak Ridge Estates", folders: [] }));
    invalidateJobIndex();
    expect(jobNames()).toContain("Oak Ridge Estates");
    expect(jobNames()).not.toContain("settings");
  });

  it("a typed name with a dot in it keeps what follows the dot", () => {
    expect(typedStem("Grading 2.5 ft")).toBe("Grading 2.5 ft");
    expect(typedStem("Drawings\\C-104.dwg")).toBe("C-104");
    expect(seriesKeyOfStem(typedStem("C-104 Rev B.dwg"))).toBe(seriesKey("C-104 Rev B.dwg"));
    expect(seriesKeyOfStem(typedStem("Grading 2.5 ft"))).toBe(seriesKey("Grading 2.5 ft.dwg"));
  });

  it("a misspelled job is an error, not another job's open drawing", async () => {
    const calls: string[] = [];
    setOpenDrawingHooksForTesting({
      open: async () => [{ name: "C-104.dwg", path: "Q:\\Northside\\C-104.dwg", active: false }],
      plugin: async (method) => { calls.push(method); return {}; },
    });
    await expect(openDrawingByName({ name: "C-104", project: "Elm Stret" })).rejects.toThrow(/No job database is named/);
    expect(calls).toEqual([]);
  });

  it("a correction is recorded even when its text is already a note", async () => {
    const first = await addProjectNote("Pipe P-2 is 18 inch.", "Elm Street Drainage");
    const again = await addProjectNote("Pipe P-2 is 18 inch.", "Elm Street Drainage", { supersedes: "fact-5" });
    expect(again).toMatchObject({ action: "supersedes_added", note: { id: first.note.id, supersedes: "fact-5" } });
    expect((await addProjectNote("Pipe P-2 is 18 inch.", "Elm Street Drainage", { supersedes: "fact-5" })).action).not.toBe("supersedes_added");
  });

  it("two changes in one second keep the copy from before the first", () => {
    vi.useFakeTimers({ now: new Date("2026-12-22T10:00:00"), toFake: ["Date"] });
    try {
      const file = join(root, "preferences.json");
      writeFileSync(file, "before");
      const copy = keepBackup(file)!;
      writeFileSync(file, "after one");
      expect(keepBackup(file)).toBe(copy);
      expect(readFileSync(copy, "utf8")).toBe("before");
    } finally {
      vi.useRealTimers();
    }
  });
});
