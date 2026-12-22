// Guards the fixes found by building the "test everything" drawing live (2026-12-03): arguments an action doesn't take
// are named in the answer instead of silently dropped, add_structure/add_pipe take the names their get_* actions use,
// create tools fall back to the drawing's own Civil 3D defaults (styles, object layers) instead of the first style,
// add_pvi handles the start of a profile, and create_subassembly hooks onto the previous subassembly; and the gaps it
// found are filled (corridor create, site create, pressure parts lists in catalog_list). Plugin parts are checked as
// source text (no Civil 3D); the TypeScript parts run.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { z } from "zod";
import { captureDomainToolHandlers, ignoredArgumentNames, keepVerification, withIgnoredArguments, type DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { QC_DOMAIN_DEFINITION } from "../src/tools/domains/qcDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";
import { getToolHandler } from "../src/tools/toolHandlerRegistry.js";
import { PIPE_DOMAIN_DEFINITION } from "../src/tools/domains/pipeDomain.js";
import { ASSEMBLY_DOMAIN_DEFINITION } from "../src/tools/domains/assemblyDomain.js";
import { PROFILE_DOMAIN_DEFINITION } from "../src/tools/domains/profileDomain.js";
import { CORRIDOR_DOMAIN_DEFINITION } from "../src/tools/domains/corridorDomain.js";
import { PARCEL_DOMAIN_DEFINITION } from "../src/tools/domains/parcelDomain.js";

const PLUGIN_FOLDER = join(import.meta.dirname, "..", "Civil3D-MCP-Plugin");
const plugin = (file: string) => readFileSync(join(PLUGIN_FOLDER, file), "utf8");

describe("arguments an action doesn't take are named, not silently dropped", () => {
  it("lists the unknown names and leaves out the runtime's own and undefined ones", () => {
    const sent = { action: "add", name: "a", structureName: "MH-1", approvalToken: "t", idempotencyKey: "k", extra: undefined };
    expect(ignoredArgumentNames(sent, { action: "add", name: "a" })).toEqual(["structureName"]);
    expect(ignoredArgumentNames(sent, "not an object")).toEqual([]);
  });

  it("adds them to an object answer only", () => {
    expect(withIgnoredArguments({ ok: 1 }, [])).toEqual({ ok: 1 });
    expect(withIgnoredArguments([1], ["x"])).toEqual([1]);
    expect(withIgnoredArguments({ ok: 1 }, ["x"])).toMatchObject({ ok: 1, ignoredArguments: { names: ["x"] } });
  });

  it("reports them in a real call's answer", async () => {
    const definition: DomainToolDefinition = {
      domain: "drawing",
      actions: {
        add: {
          action: "add", inputSchema: z.object({ action: z.literal("add"), name: z.string().optional() }), capabilities: ["query"],
          requiresActiveDrawing: false, safeForRetry: true,
          execute: async (args) => ({ named: args.name ?? null }),
        },
      },
      exposures: [{
        toolName: "test_ignored_arguments", displayName: "t", description: "t", inputShape: {}, supportedActions: ["add"],
        resolveAction: (raw) => ({ action: "add", args: raw }),
      }],
    };
    captureDomainToolHandlers(definition);
    const result = await getToolHandler("test_ignored_arguments")!({ action: "add", structureName: "MH-1" }) as {
      structuredContent: { result: { named: string | null; ignoredArguments?: { names: string[] } } };
    };
    expect(result.structuredContent.result.named).toBeNull();
    expect(result.structuredContent.result.ignoredArguments?.names).toEqual(["structureName"]);
  });
});

describe("pipe actions take the names their get_* actions use", () => {
  it("add_structure takes structureName and add_pipe takes pipeName", () => {
    const structure = PIPE_DOMAIN_DEFINITION.actions.add_structure.inputSchema as z.ZodTypeAny;
    expect(structure.parse({ action: "add_structure", networkName: "N", x: 0, y: 0, partName: "P", structureName: "MH-1" }))
      .toMatchObject({ structureName: "MH-1" });
    const pipe = PIPE_DOMAIN_DEFINITION.actions.add_pipe.inputSchema as z.ZodTypeAny;
    expect(pipe.parse({ action: "add_pipe", networkName: "N", startStructure: "A", endStructure: "B", partName: "P", pipeName: "P-1" }))
      .toMatchObject({ pipeName: "P-1" });
  });

  it("says add_structure's sumpDepth is the rim-to-sump height", () => {
    const structure = PIPE_DOMAIN_DEFINITION.actions.add_structure.inputSchema as z.ZodObject<z.ZodRawShape>;
    expect(structure.shape.sumpDepth.description).toContain("rim down to the sump");
  });
});

describe("create tools use the drawing's Civil 3D defaults", () => {
  it("looks up the settings' default style before the first one", () => {
    const code = plugin("LookupUtils.cs");
    expect(code).toContain("SettingsAlignment>().StyleSettings.AlignmentStyle.Value");
    expect(code).toContain("SettingsProfile>().StyleSettings.ProfileStyle.Value");
    expect(code).toContain("SettingsProfileView>().Styles.ProfileViewStyle.Value");
    expect(code).toContain("SettingsSurface>().Styles.SurfaceStyleId.Value");
    expect(code).toContain("SettingsSectionView>().Styles.SectionViewStyleId.Value");
    expect(code).toContain("public static ObjectId GetObjectLayerId(");
    // A missing default layer is never created: the current layer is used instead.
    expect(code).toContain(": database.Clayer;");
  });

  it("puts new alignments, profiles and profile views on the drawing's object layers", () => {
    expect(plugin("AlignmentCommands.cs")).toContain("SettingsObjectLayerType.Alignment");
    expect(plugin("ProfileCommands.cs").match(/SettingsObjectLayerType\.Profile\)/g)?.length).toBe(2);
    expect(plugin("ProfileEditCommands.cs")).toContain("SettingsObjectLayerType.ProfileView");
    expect(plugin("ProfileEditCommands.cs")).toContain("GetDefaultProfileViewBandSetId");
    const viewCreate = PROFILE_DOMAIN_DEFINITION.actions.view_create.inputSchema as z.ZodTypeAny;
    expect(viewCreate.parse({ action: "view_create", alignmentName: "A", profileViewName: "V", insertX: 0, insertY: 0, layer: "L" }))
      .toMatchObject({ layer: "L" });
  });
});

describe("add_pvi handles the ends of a profile", () => {
  it("prepends before the first PVI and checks duplicates against the geometry's ends", () => {
    const code = plugin("ProfileEditCommands.cs");
    expect(code).toContain("profile.Entities.AddFixedTangent(");
    expect(code).toContain("PviPoints(profile)");
    expect(code).toContain("catch (ArgumentException exception)");
  });
});

describe("gaps the test drawing found are filled", () => {
  it("civil3d_corridor creates a corridor and rebuilds it after the commit", () => {
    const create = CORRIDOR_DOMAIN_DEFINITION.actions.create;
    expect(create.pluginMethods).toEqual(["createCorridor"]);
    expect(create.capabilities).toEqual(["create"]);
    expect(CORRIDOR_DOMAIN_DEFINITION.exposures[0].supportedActions).toContain("create");
    const schema = create.inputSchema as z.ZodTypeAny;
    expect(() => schema.parse({ action: "create", name: "C", alignmentName: "A", profileName: "P" })).toThrow();
    expect(schema.parse({ action: "create", name: "C", alignmentName: "A", profileName: "P", assemblyName: "S", targetSurface: "EG" }))
      .toMatchObject({ targetSurface: "EG" });
    const code = plugin("CorridorEditingCommands.cs");
    const body = code.slice(code.indexOf("public static async Task<object?> CreateCorridorAsync("), code.indexOf("private static ObjectId FindAssemblyId("));
    // The rebuild that sticks starts after the write's await; inside it, a build only to get link codes for the surface.
    expect(body.indexOf("await CorridorCommands.RebuildCorridorAsync(")).toBeGreaterThan(body.indexOf("await CivilExecution.WriteAsync"));
    expect(body.indexOf("corridor.Rebuild();")).toBeLessThan(body.indexOf("corridor.CorridorSurfaces.Add("));
  });

  it("civil3d_parcel creates a site", () => {
    const createSite = PARCEL_DOMAIN_DEFINITION.actions.create_site;
    expect(createSite.pluginMethods).toEqual(["createSite"]);
    expect(PARCEL_DOMAIN_DEFINITION.exposures[0].supportedActions).toContain("create_site");
    expect(plugin("ParcelEditingCommands.cs")).toContain("Site.Create(civilDoc, siteName)");
  });

  it("catalog_list also lists the pressure parts lists", () => {
    expect(plugin("PipeNetworkCommands.cs")).toContain('["pressurePartsLists"] = pressureLists');
  });
});

describe("ideas from HorizunGroup/horizun-civil3d-mcp", () => {
  it("civil3d_qc audits the whole drawing", () => {
    const audit = QC_DOMAIN_DEFINITION.actions.audit_drawing;
    expect(audit.pluginMethods).toEqual(["qcAuditDrawing"]);
    expect(audit.capabilities).toEqual(["query", "analyze"]);
    const code = plugin("QcCommands.cs");
    expect(code).toContain("IsReferenceStale");
    expect(code).toContain("GetHostDwgXrefGraph");
  });

  it("civil3d_surface deviation_check takes the built side exactly one way", () => {
    const schema = SURFACE_DOMAIN_DEFINITION.actions.deviation_check.inputSchema as z.ZodTypeAny;
    expect(schema.parse({ action: "deviation_check", designSurface: "FG", pointGroup: "SHOTS", tolerance: 0.1 })).toMatchObject({ pointGroup: "SHOTS" });
    expect(schema.parse({ action: "deviation_check", designSurface: "FG", points: [{ x: 1, y: 2, z: 3 }], tolerance: 0.1 })).toBeTruthy();
    expect(() => schema.parse({ action: "deviation_check", designSurface: "FG", builtSurface: "AB", tolerance: 0.1 })).toThrow();
    expect(() => schema.parse({ action: "deviation_check", designSurface: "FG", pointGroup: "S", points: [{ x: 1, y: 2, z: 3 }], tolerance: 0.1 })).toThrow();
    expect(() => schema.parse({ action: "deviation_check", designSurface: "FG", pointGroup: "S" })).toThrow();
  });

  it("keeps the plugin's post-commit verification through a strict response schema", () => {
    expect(keepVerification({ a: 1, verified: { status: "partial" }, verificationWarning: "w" }, { a: 1 }))
      .toEqual({ a: 1, verified: { status: "partial" }, verificationWarning: "w" });
    expect(keepVerification({ a: 1 }, { a: 1 })).toEqual({ a: 1 });
    const execution = plugin("CivilExecution.cs");
    expect(execution).toContain("PostCommitVerification.Begin();");
    expect(execution.indexOf("transaction.Commit();")).toBeLessThan(execution.indexOf("PostCommitVerification.Finish(database, result)"));
    expect(plugin("PipeNetworkCommands.cs")).toContain("\"rim elevation\"");
  });

  it("enforces the user's ribbon permission level in the plugin, for AI requests only", () => {
    const permissions = plugin("AiPermissions.cs");
    expect(permissions).toContain("if (!PluginRuntime.InAiRequest) return;");
    // A damaged settings file must never widen access.
    expect(permissions).toContain("_level = AiPermissionLevel.ReadOnly;");
    expect(plugin("CivilExecution.cs")).toContain("if (write) AiPermissions.RequireDrawingWrite();");
    expect(plugin("ScriptCommands.cs").match(/AiPermissions\.RequireCodeWrite\(/g)?.length).toBeGreaterThanOrEqual(3);
    expect(plugin("PluginRuntime.cs")).toContain("AiPermissions.RequestRefusal(method)");
    expect(plugin("McpRibbon.cs")).toContain("\"AI Permissions\"");
  });

  it("the known-answer checker refuses to run without the disposable-drawing confirmation", () => {
    const script = readFileSync(join(import.meta.dirname, "..", "scripts", "live-fixture-check.mjs"), "utf8");
    expect(script).toContain('process.env.CIVIL3D_LIVE_SMOKE_CONFIRM !== "DISPOSABLE_DRAWING"');
    expect(script).toContain("2500 / 3");
  });
});

describe("create_subassembly hooks onto the previous subassembly", () => {
  it("attaches to the outer point by default and names readably", () => {
    const code = plugin("AssemblyCreationCommands.cs");
    expect(code).toContain("assembly.AddSubassembly(subassemblyId, hook.Value.Point);");
    expect(code).toContain("OuterHookPoint(assembly, transaction, sideValue)");
    expect(code).not.toContain("Guid.NewGuid()");
    const schema = ASSEMBLY_DOMAIN_DEFINITION.actions.create_subassembly.inputSchema as z.ZodTypeAny;
    expect(schema.parse({ action: "create_subassembly", assemblyName: "A", subassemblyType: "BasicLane", side: "Both", attach: "baseline" }))
      .toMatchObject({ attach: "baseline" });
    expect(() => schema.parse({ action: "create_subassembly", assemblyName: "A", subassemblyType: "BasicLane", side: "Both", attach: "x" }))
      .toThrow();
  });
});
