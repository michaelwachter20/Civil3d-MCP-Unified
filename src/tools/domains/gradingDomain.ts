/**
 * The grading domain: `civil3d_grading` (grading groups, gradings, criteria, feature lines), the `civil3d_feature_line`
 * alias (its own `list` / `get` / `export_as_polyline` operations, mapped onto the `feature_line_*` actions) and one
 * alias per offered action (`civil3d_grading_group_list`, `civil3d_feature_line_create`, ...). The plugin side is
 * GradingCommands.cs; domainRuntime.ts turns the definition into validated, approval-checked MCP tools. Every action
 * forwards to one plugin method; nothing is worked out in Node.
 *
 * Civil 3D's API doesn't reach grading groups or gradings already made, so `group_list` only counts gradings, and the
 * other group and grading actions (group_get, group_create, group_delete, group_volume, group_surface_create, list, get,
 * delete) are in no exposure and declared `unsupported` (refused with CIVIL3D.API_ERROR, no approval, no plugin call,
 * if the orchestrator ever reaches one). `create` works: the plugin runs Civil 3D's own Create Grading command with every
 * answer given and reads back what came of it (GradingCreator.cs). Criteria and feature lines work. Coordinates are in
 * drawing units.
 *
 * Approval (approvalPolicy.ts): group_list, criteria_list and the feature line reads need none. feature_line_create,
 * create, feature_line_export_as_polyline and feature_line_elevations_from_surface write the drawing and need an approvalToken.
 */
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/** Why the grading group actions but group_list, and get, are unsupported (GradingCommands.cs's OutOfReach). */
const GRADING_OUT_OF_REACH =
  "Civil 3D's API doesn't reach grading groups in .NET or COM; the user works with them in Civil 3D. civil3d_grading action=create " +
  "makes a grading along a feature line, or a changed one in place of an old one (replaceHandle); list and delete work on gradings already made. A group's " +
  "surface is an ordinary surface, so the surface tools can read it and its volumes.";

/** A point the plugin answers with, in drawing units; a missing elevation reads as 0. For answers only. */
const Point3DSchema = z.object({
  x: z.number(),
  y: z.number(),
  z: z.number().optional().default(0),
});

/**
 * A point of a feature line to create. The elevation is required: the plugin refuses a point without z rather than
 * assume elevation 0 (GradingCommands.cs), and a default here would hide that by sending 0 for the caller.
 */
const FeatureLinePointSchema = z.object({
  x: z.number(),
  y: z.number(),
  z: z.number().describe("Elevation in drawing units. Required: elevation 0 is never assumed."),
});

// nullish, not optional (2026-12-10, from the server audit): the plugin's list sends a null style for a feature line
// without one (GradingCommands.cs GetFeatureLineStyleName), and a null failed the whole feature_line_list.
const FeatureLineSummarySchema = z.object({
  name: z.string().nullish(),
  handle: z.string().optional(),
  layer: z.string().nullish(),
  style: z.string().nullish(),
}).passthrough();

const FeatureLineListResponseSchema = z.object({
  featureLines: z.array(FeatureLineSummarySchema),
});

/** One feature line with its vertices; lengths and elevations are in the drawing units that `units` names. */
const FeatureLineDetailResponseSchema = z.object({
  name: z.string(),
  handle: z.string(),
  layer: z.string(),
  style: z.string(),
  length: z.number(),
  vertexCount: z.number(),
  vertices: z.array(Point3DSchema),
  minElevation: z.number(),
  maxElevation: z.number(),
  units: z.string(),
});

const GenericGradingResponseSchema = z.object({}).passthrough();

/** What a grading along a feature line needs; `create`'s own arguments, and the same ones in the canonical shape. */
const gradingCreateShape = {
  featureLineName: z.string().describe("create: the feature line to grade from (name or handle); it must be in a site"),
  side: z.enum(["left", "right", "inside", "outside"]).describe("create: which side of it, looking along the line; inside or outside for a closed one"),
  target: z.enum(["distance", "elevation", "relative_elevation", "surface"]).describe("create: what to grade to. surface needs surfaceName; Civil 3D uses the target surface last set in its Grading Creation Tools, and a grading that ends on another one is taken back"),
  surfaceName: z.string().optional().describe("create, surface: the surface to grade to"),
  value: z.number().optional().describe("create: the distance out, the elevation, or how far above (minus: below) the line; none for surface"),
  slope: z.number().optional().describe("create: horizontal run to one of rise, 2 for 2:1. For a distance, minus grades down"),
  cutSlope: z.number().positive().optional().describe("create, elevation or surface: the slope in cut when it differs from slope"),
  fillSlope: z.number().positive().optional().describe("create, elevation or surface: the slope in fill when it differs from slope"),
  criteriaName: z.string().optional().describe("create: a grading criteria from criteria_list, when not the first that fits the target"),
  replaceHandle: z.string().optional().describe("create: the grading (handle from list) to take away first, to change its slope or target; it is put back when the new one fails"),
};

/**
 * Every argument any `civil3d_grading` action takes, all optional except `action`: the one input schema MCP clients
 * see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
const canonicalGradingInputShape = {
  // The group and grading actions Civil 3D's API can't reach are left out on purpose (they are `unsupported`).
  action: z.enum([
    "group_list",
    "list",
    "create",
    "delete",
    "criteria_list",
    "feature_line_list",
    "feature_line_get",
    "feature_line_export_as_polyline",
    "feature_line_create",
    "feature_line_elevations_from_surface",
  ]),
  handle: z.string().optional().describe("delete: the grading, from list"),
  ...gradingCreateShape,
  featureLineName: gradingCreateShape.featureLineName.optional(),
  side: gradingCreateShape.side.optional(),
  target: gradingCreateShape.target.optional(),
  name: z.string().optional(),
  targetLayer: z.string().optional(),
  points: z.array(FeatureLinePointSchema).optional(),
  layer: z.string().optional(),
  site: z.string().optional().describe("feature_line_create: the site to put it in; left out, the feature line is siteless (a feature line in a site can split its parcels and share elevation points)"),
  surfaceName: z.string().optional().describe("feature_line_elevations_from_surface: the surface to drape the feature line on."),
  includeIntermediate: z.boolean().optional().describe(
    "feature_line_elevations_from_surface: add an elevation point wherever the line crosses a triangle edge (default true), so it follows the ground between its PIs.",
  ),
};

const GradingGroupListArgsSchema = z.object({
  action: z.literal("group_list"),
});

const GradingGroupGetArgsSchema = z.object({
  action: z.literal("group_get"),
  name: z.string(),
});

const GradingGroupCreateArgsSchema = z.object({
  action: z.literal("group_create"),
  name: z.string(),
  description: z.string().optional(),
  useProjection: z.boolean().optional(),
});

const GradingGroupDeleteArgsSchema = z.object({
  action: z.literal("group_delete"),
  name: z.string(),
});

const GradingGroupVolumeArgsSchema = z.object({
  action: z.literal("group_volume"),
  name: z.string(),
});

/** `surfaceName` optional. The plugin currently refuses this action (see the file header). */
const GradingGroupSurfaceCreateArgsSchema = z.object({
  action: z.literal("group_surface_create"),
  name: z.string(),
  surfaceName: z.string().optional(),
});

const GradingListArgsSchema = z.object({
  action: z.literal("list"),
});

const GradingGetArgsSchema = z.object({
  action: z.literal("get"),
  groupName: z.string(),
  handle: z.string(),
});

/** A grading along the whole side of a feature line. Civil 3D puts it in the site's grading group. */
const GradingCreateArgsSchema = z.object({ action: z.literal("create"), ...gradingCreateShape });

/** What createGrading answers: the grading read back, with the line its slope ends on. */
const GradingCreateResponseSchema = z.object({
  created: z.boolean(),
  handle: z.string(),
  criteria: z.string().nullish(),
  outerLine: z.object({ handle: z.string(), minElevation: z.number(), maxElevation: z.number() }).passthrough().nullish(),
}).passthrough();

const GradingDeleteArgsSchema = z.object({
  action: z.literal("delete"),
  handle: z.string(),
});

const GradingCriteriaListArgsSchema = z.object({
  action: z.literal("criteria_list"),
});

const FeatureLineListArgsSchema = z.object({
  action: z.literal("feature_line_list"),
});

const FeatureLineGetArgsSchema = z.object({
  action: z.literal("feature_line_get"),
  name: z.string(),
});

const FeatureLineExportArgsSchema = z.object({
  action: z.literal("feature_line_export_as_polyline"),
  name: z.string(),
  targetLayer: z.string().optional(),
});

/** A new feature line through at least two points, in order, on layer "0" unless `layer` says otherwise. */
const FeatureLineCreateArgsSchema = z.object({
  action: z.literal("feature_line_create"),
  points: z.array(FeatureLinePointSchema).min(2),
  name: z.string().optional(),
  layer: z.string().optional(),
  site: z.string().optional().describe("feature_line_create: the site to put it in; left out, the feature line is siteless (a feature line in a site can split its parcels and share elevation points)"),
});

/** Drapes an existing feature line on a surface (Civil 3D's Elevations From Surface). */
const FeatureLineElevationsFromSurfaceArgsSchema = z.object({
  action: z.literal("feature_line_elevations_from_surface"),
  name: z.string(),
  surfaceName: z.string(),
  includeIntermediate: z.boolean().optional(),
});

/**
 * The grading domain: `civil3d_grading` (grading groups, gradings, grading criteria, feature lines, and a surface
 * or volume from a grading group) and its aliases. Every action is one call to GradingCommands.cs (create:
 * GradingCreator.cs, with list and delete); every group method except listGradingGroups, and get, throws CIVIL3D.API_ERROR at
 * once, so those actions are declared `unsupported` and never sent; the criteria and feature line methods do real work. Listed in toolManifest.ts;
 * exposures[0] is the canonical tool.
 */
export const GRADING_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "grading",
  actions: {
    group_list: {
      action: "group_list",
      inputSchema: GradingGroupListArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listGradingGroups"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listGradingGroups", {}),
      ),
    },
    group_get: {
      action: "group_get",
      inputSchema: GradingGroupGetArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getGradingGroup"],
      unsupported: GRADING_OUT_OF_REACH,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getGradingGroup", { name: args.name }),
      ),
    },
    group_create: {
      action: "group_create",
      inputSchema: GradingGroupCreateArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createGradingGroup"],
      unsupported: GRADING_OUT_OF_REACH,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createGradingGroup", {
          name: args.name,
          description: args.description ?? "",
          useProjection: args.useProjection ?? false,
        }),
      ),
    },
    group_delete: {
      action: "group_delete",
      inputSchema: GradingGroupDeleteArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["delete", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deleteGradingGroup"],
      unsupported: GRADING_OUT_OF_REACH,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("deleteGradingGroup", { name: args.name }),
      ),
    },
    // Meant to give the grading group's cut and fill; unsupported like every group and grading action except group_list.
    group_volume: {
      action: "group_volume",
      inputSchema: GradingGroupVolumeArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getGradingGroupVolume"],
      unsupported: GRADING_OUT_OF_REACH,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getGradingGroupVolume", { name: args.name }),
      ),
    },
    group_surface_create: {
      action: "group_surface_create",
      inputSchema: GradingGroupSurfaceCreateArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["create", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSurfaceFromGradingGroup"],
      unsupported: GRADING_OUT_OF_REACH,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSurfaceFromGradingGroup", {
          name: args.name,
          surfaceName: args.surfaceName ?? null,
        }),
      ),
    },
    list: {
      action: "list",
      inputSchema: GradingListArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listGradings"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listGradings", {}),
      ),
    },
    get: {
      action: "get",
      inputSchema: GradingGetArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getGrading"],
      unsupported: GRADING_OUT_OF_REACH,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getGrading", {
          groupName: args.groupName,
          handle: args.handle,
        }),
      ),
    },
    create: {
      action: "create",
      inputSchema: GradingCreateArgsSchema,
      responseSchema: GradingCreateResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createGrading"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createGrading", {
          featureLineName: args.featureLineName,
          side: args.side,
          target: args.target,
          surfaceName: args.surfaceName,
          value: args.value,
          slope: args.slope,
          cutSlope: args.cutSlope,
          fillSlope: args.fillSlope,
          criteriaName: args.criteriaName,
          replaceHandle: args.replaceHandle,
        }),
      ),
    },
    delete: {
      action: "delete",
      inputSchema: GradingDeleteArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["delete", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deleteGrading"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("deleteGrading", { handle: args.handle }),
      ),
    },
    criteria_list: {
      action: "criteria_list",
      inputSchema: GradingCriteriaListArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listGradingCriteria"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listGradingCriteria", {}),
      ),
    },
    feature_line_list: {
      action: "feature_line_list",
      inputSchema: FeatureLineListArgsSchema,
      responseSchema: FeatureLineListResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listFeatureLines"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listFeatureLines", {}),
      ),
    },
    feature_line_get: {
      action: "feature_line_get",
      inputSchema: FeatureLineGetArgsSchema,
      responseSchema: FeatureLineDetailResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getFeatureLine"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getFeatureLine", { name: args.name }),
      ),
    },
    // "Export" means into the drawing: the plugin adds a 3D polyline through the feature line's vertices to model
    // space (on `targetLayer`, else the feature line's layer) and leaves the feature line as it is. No file is written,
    // so it is declared a `create` (the `export` capability means a file); non-retryable, so approval-gated.
    feature_line_export_as_polyline: {
      action: "feature_line_export_as_polyline",
      inputSchema: FeatureLineExportArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["query", "create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["exportFeatureLineAsPolyline"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("exportFeatureLineAsPolyline", {
          name: args.name,
          targetLayer: args.targetLayer,
        }),
      ),
    },
    feature_line_create: {
      action: "feature_line_create",
      inputSchema: FeatureLineCreateArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createFeatureLine"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createFeatureLine", {
          points: args.points,
          name: args.name ?? null,
          layer: args.layer ?? "0",
          site: args.site ?? null,
        }),
      ),
    },
    // Changes the feature line's elevations; points off the surface keep theirs and are counted in the answer.
    feature_line_elevations_from_surface: {
      action: "feature_line_elevations_from_surface",
      inputSchema: FeatureLineElevationsFromSurfaceArgsSchema,
      responseSchema: GenericGradingResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setFeatureLineElevationsFromSurface"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setFeatureLineElevationsFromSurface", {
          name: args.name,
          surfaceName: args.surfaceName,
          includeIntermediate: args.includeIntermediate ?? true,
        }),
      ),
    },
  },
  // The canonical tool first; the rest are aliases, listed to MCP clients only with CIVIL3D_ENABLE_TOOL_ALIASES=true.
  exposures: [
    {
      toolName: "civil3d_grading",
      displayName: "Civil 3D Grading",
      description: "Works with Civil 3D feature lines, grading criteria and gradings. create grades one side of a feature line to a distance, an elevation, a height above or below it, or a surface, as Civil 3D's Create Grading does, and answers the elevations of the line the slope ends on: check them. To change a grading already made, find it with list (by its extents; the API gives no slope or feature line) and call create on the same feature line and side with replaceHandle: the old one goes and the new one is made in one undo step. delete takes one away. Civil 3D's API doesn't reach grading groups: group_list only counts gradings, and the user makes a surface from their group in Civil 3D.",
      inputShape: canonicalGradingInputShape,
      supportedActions: [
        "group_list",
        "list",
        "create",
        "delete",
        "criteria_list",
        "feature_line_list",
        "feature_line_get",
        "feature_line_export_as_polyline",
        "feature_line_create",
        "feature_line_elevations_from_surface",
      ],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "civil3d_feature_line",
      displayName: "Civil 3D Feature Line",
      description: "Reads Civil 3D feature lines and exports one as a 3D polyline (the feature line stays; an arc in it becomes the straight chord between its ends) on targetLayer, which must exist, or on the feature line's layer.",
      inputShape: {
        action: z.enum(["list", "get", "export_as_polyline"]),
        name: z.string().optional(),
        targetLayer: z.string().optional(),
      },
      supportedActions: ["feature_line_list", "feature_line_get", "feature_line_export_as_polyline"],
      operations: ["list", "get", "export_as_polyline"],
      // Anything other than list or get becomes the export; the `action` enum above is what keeps other values out.
      resolveAction: (rawArgs) => ({
        action:
          rawArgs.action === "list"
            ? "feature_line_list"
            : rawArgs.action === "get"
              ? "feature_line_get"
              : "feature_line_export_as_polyline",
        args: rawArgs.action === "list"
          ? { action: "feature_line_list" }
          : rawArgs.action === "get"
            ? { action: "feature_line_get", name: rawArgs.name }
            : {
              action: "feature_line_export_as_polyline",
              name: rawArgs.name,
              targetLayer: rawArgs.targetLayer,
            },
      }),
    },
    {
      toolName: "civil3d_grading_group_list",
      displayName: "Civil 3D Grading Group List",
      description: "Counts the gradings in the drawing (Civil 3D's API doesn't list grading groups).",
      inputShape: {},
      supportedActions: ["group_list"],
      resolveAction: () => ({ action: "group_list", args: { action: "group_list" } }),
    },
    {
      toolName: "civil3d_grading_create",
      displayName: "Civil 3D Grading Create",
      description: "Grades one side of a feature line (in a site) to a distance, an elevation, a height above or below it, or a surface, at the given slope.",
      inputShape: gradingCreateShape,
      supportedActions: ["create"],
      resolveAction: (rawArgs) => ({ action: "create", args: { ...rawArgs, action: "create" } }),
    },
    // The other group and grading actions Civil 3D's API can't reach have no alias: they are kept only as `unsupported`
    // actions, so nothing offers them.
    {
      toolName: "civil3d_grading_criteria_list",
      displayName: "Civil 3D Grading Criteria List",
      description: "Lists the available Civil 3D grading criteria sets and criteria names.",
      inputShape: {},
      supportedActions: ["criteria_list"],
      resolveAction: () => ({ action: "criteria_list", args: { action: "criteria_list" } }),
    },
    {
      toolName: "civil3d_feature_line_create",
      displayName: "Civil 3D Feature Line Create",
      description: "Creates a new Civil 3D feature line from an ordered list of 3D points.",
      inputShape: {
        points: z.array(FeatureLinePointSchema).min(2),
        name: z.string().optional(),
        layer: z.string().optional(),
        site: z.string().optional().describe("feature_line_create: the site to put it in; left out, the feature line is siteless (a feature line in a site can split its parcels and share elevation points)"),
      },
      supportedActions: ["feature_line_create"],
      resolveAction: (rawArgs) => ({
        action: "feature_line_create",
        args: {
          action: "feature_line_create",
          points: rawArgs.points,
          name: rawArgs.name,
          layer: rawArgs.layer,
          site: rawArgs.site,
        },
      }),
    },
  ],
};
