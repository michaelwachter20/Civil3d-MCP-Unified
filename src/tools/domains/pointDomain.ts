// Point domain: `civil3d_point` and its aliases, listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts). Each action
// is one call to PointCommands.cs or PointGroupCommands.cs. Safety: COGO points are survey data, so every write here
// (create, import, import_file, delete, group_*, transform) needs an approvalToken (approvalPolicy.ts), create and
// typed-in import are also confirmed by the user inside Civil 3D, and transform refuses to move every point unless
// allPoints: true is given (the one check done in Node). Export also needs approval (its name, "export", matches
// approvalPolicy's name rule) although it only returns text. Details per schema and action are in the comments below.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/**
 * The point domain: `civil3d_point` for COGO points and point groups, and its aliases (`create_cogo_point`,
 * `civil3d_point_group_create` / `_update` / `_delete`, `civil3d_point_export`, `civil3d_point_transform`). The plugin
 * side is PointCommands.cs (list, get, create, import, import_file, list_formats, delete) and PointGroupCommands.cs
 * (groups, export, transform); domainRuntime.ts turns these definitions into validated, approval-checked MCP tools.
 *
 * Every action forwards to one plugin method; nothing is worked out in Node. Points are usually survey data, so the
 * ways of making them differ on purpose: `import_file` goes through Civil 3D's own importer, while `create` and
 * `import` (typed-in text) make the plugin ask the user in Civil 3D first (PointCreationGate.cs).
 */

/** One point to create: easting (x), northing (y), elevation (z) in drawing units, and an optional raw description. */
const PointCreateSchema = z.object({
  x: z.number(),
  y: z.number(),
  z: z.number(),
  description: z.string().nullable().optional(),
});

const PointMutationResponseSchema = z.object({}).passthrough();

/** A COGO point as listCogoPoints / getCogoPoint return it: x is the easting, y the northing, in drawing units. */
const PointSchema = z.object({
  number: z.number(),
  name: z.string().nullable(),
  x: z.number(),
  y: z.number(),
  z: z.number(),
  rawDescription: z.string(),
  fullDescription: z.string(),
});

const PointListResponseSchema = z.object({
  totalCount: z.number(),
  returnedCount: z.number(),
  points: z.array(PointSchema),
  units: z.string(),
});

const PointGroupSchema = z.object({
  name: z.string(),
  description: z.string().nullable(),
  pointCount: z.number(),
  includePattern: z.string().nullable(),
  excludePattern: z.string().nullable(),
  // Optional from here: a plugin older than 4.0 doesn't send them.
  rules: z.object({}).passthrough().nullable().optional(),
  isOutOfDate: z.boolean().optional(),
  isLocked: z.boolean().optional(),
  isAllPointsGroup: z.boolean().optional(),
  overridesElevation: z.boolean().optional(),
  overridesRawDescription: z.boolean().optional(),
});

/** list: only the points that match, all filters together. */
const PointListFilterShape = {
  rawDescriptionMatch: z.string().optional().describe("list: only points whose raw description matches one of these comma-separated patterns, * and ? allowed, case ignored (e.g. \"EP*, CL\")"),
  minElevation: z.number().optional().describe("list: only points at or above this elevation"),
  maxElevation: z.number().optional().describe("list: only points at or below this elevation"),
  area: z.object({ minX: z.number(), minY: z.number(), maxX: z.number(), maxY: z.number() }).optional().describe("list: only points inside this box (x easting, y northing, drawing units)"),
};

const PointGroupsResponseSchema = z.object({
  groups: z.array(PointGroupSchema),
});

/**
 * Which points `transform` moves: the listed numbers and the members of the point group (both when both are given). With
 * neither, the plugin moves every point in the drawing, so the action asks for allPoints: true then.
 */
const PointTransformSelectionShape = {
  pointNumbers: z.array(z.number().int().positive()).optional(),
  groupName: z.string().optional(),
  allPoints: z.boolean().optional().describe("transform: true to move every point in the drawing (needed when no pointNumbers or groupName is given)"),
};

const BASE_POINT_DESCRIPTION = "transform: base point (drawing coordinates) the scale/rotation turns about; required when scaleFactor != 1 or rotateRadians != 0";

/** The base point `transform` scales and rotates about. */
const PointTransformBaseShape = {
  baseX: z.number().optional().describe(BASE_POINT_DESCRIPTION),
  baseY: z.number().optional().describe(BASE_POINT_DESCRIPTION),
};

/**
 * Every argument any `civil3d_point` action takes, all optional except `action`: the one input schema MCP clients
 * see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
const canonicalPointInputShape = {
  action: z.enum([
    "list",
    "get",
    "create",
    "list_groups",
    "import",
    "import_file",
    "list_formats",
    "delete",
    "group_create",
    "group_update",
    "group_delete",
    "export",
    "transform",
  ]),
  groupName: z.string().optional(),
  limit: z.number().optional(),
  offset: z.number().optional(),
  ...PointListFilterShape,
  pointNumber: z.number().int().positive().optional(),
  points: z.array(PointCreateSchema).optional(),
  startNumber: z.number().int().positive().optional(),
  format: z.enum(["pnezd", "penz", "xyzd", "xyz", "csv"]).optional(),
  data: z.string().optional(),
  allPoints: z.boolean().optional().describe("transform: true to move every point in the drawing"),
  path: z.string().optional().describe("import_file: the point file, inside the import roots"),
  fileFormat: z.string().optional().describe("import_file: a Civil 3D point file format name, e.g. \"PNEZD (comma delimited)\" (list_formats)"),
  ifNumberExists: z.enum(["renumber", "merge", "overwrite"]).optional().describe("import_file: what to do with a point number already in use; left out, renumber (the drawing's own setting is never used, so existing points are never changed unasked)"),
  pointGroup: z.string().optional().describe("import_file: put the imported points in this point group (created when missing)"),
  targetSurface: z.string().optional(),
  keepPointNumbers: z.boolean().optional().describe("import: keep each point's number from the file when it is free in the drawing (default true)"),
  pointNumbers: z.array(z.number().int().positive()).optional(),
  name: z.string().optional(),
  description: z.string().optional(),
  includeNumbers: z.string().optional().describe("group_create / group_update: the include list; on group_update it REPLACES the list (use addNumbers to add)"),
  addNumbers: z.string().optional().describe("group_update: numbers or ranges added to the include list, keeping its members"),
  excludeNumbers: z.string().optional(),
  includeDescriptions: z.string().optional(),
  delimiter: z.string().optional(),
  translateX: z.number().optional(),
  translateY: z.number().optional(),
  translateZ: z.number().optional(),
  rotateRadians: z.number().optional(),
  scaleFactor: z.number().positive().optional(),
  ...PointTransformBaseShape,
  easting: z.number().optional(),
  northing: z.number().optional(),
  elevation: z.number().optional(),
  rawDescription: z.string().optional(),
};

const PointListArgsSchema = z.object({
  action: z.literal("list"),
  groupName: z.string().optional(),
  limit: z.number().optional(),
  offset: z.number().optional(),
  ...PointListFilterShape,
});

const PointGetArgsSchema = z.object({
  action: z.literal("get"),
  pointNumber: z.number().int().positive(),
});

const PointCreateArgsSchema = z.object({
  action: z.literal("create"),
  points: z.array(PointCreateSchema).min(1),
  startNumber: z.number().int().positive().optional(),
});

const PointListGroupsArgsSchema = z.object({
  action: z.literal("list_groups"),
});

/**
 * `import`: points typed in as text (`data`, one point per line in `format`; pnezd is number, northing, easting,
 * elevation, description). Not for files: a file goes through `import_file`. The plugin asks the user first.
 */
const PointImportArgsSchema = z.object({
  action: z.literal("import"),
  format: z.enum(["pnezd", "penz", "xyzd", "xyz"]),
  data: z.string(),
  targetSurface: z.string().optional(),
  keepPointNumbers: z.boolean().optional(),
});

const PointImportFileArgsSchema = z.object({
  action: z.literal("import_file"),
  path: z.string(),
  fileFormat: z.string(),
  pointGroup: z.string().optional(),
  ifNumberExists: z.enum(["renumber", "merge", "overwrite"]).optional(),
});

const PointListFormatsArgsSchema = z.object({
  action: z.literal("list_formats"),
});

const PointDeleteArgsSchema = z.object({
  action: z.literal("delete"),
  pointNumbers: z.array(z.number().int().positive()).min(1),
});

/**
 * `group_create`: a point group with Civil 3D's standard query. `includeNumbers` / `excludeNumbers` are range
 * strings ("1-100,205") and `includeDescriptions` a raw-description pattern ("MH*"); with none of them the group is
 * created empty.
 */
const PointGroupCreateArgsSchema = z.object({
  action: z.literal("group_create"),
  name: z.string(),
  description: z.string().optional(),
  includeNumbers: z.string().optional(),
  excludeNumbers: z.string().optional(),
  includeDescriptions: z.string().optional(),
});

const PointGroupUpdateArgsSchema = z.object({
  action: z.literal("group_update"),
  name: z.string(),
  description: z.string().optional(),
  includeNumbers: z.string().optional().describe("group_update: REPLACES the include list; use addNumbers to add points"),
  addNumbers: z.string().optional().describe("group_update: point numbers or ranges (e.g. 120-125,130) added to the include list, keeping its members"),
  excludeNumbers: z.string().optional(),
  includeDescriptions: z.string().optional(),
});

const PointGroupDeleteArgsSchema = z.object({
  action: z.literal("group_delete"),
  name: z.string(),
});

/**
 * `export`: the points as text in the answer (`data`), not a file. A group and a number list together export only
 * the points in both; with neither, every point. Columns come back in the order `import` reads them.
 */
const PointExportArgsSchema = z.object({
  action: z.literal("export"),
  format: z.enum(["pnezd", "penz", "xyzd", "xyz", "csv"]).optional(),
  groupName: z.string().optional(),
  pointNumbers: z.array(z.number().int().positive()).optional(),
  delimiter: z.string().optional(),
});

/**
 * `transform`: moves points in place. The plugin scales, then rotates (radians, counter-clockwise), both about the
 * base point (baseX, baseY; required when it scales or rotates), then translates; elevations are only translated.
 */
const PointTransformArgsSchema = z.object({
  action: z.literal("transform"),
  ...PointTransformSelectionShape,
  translateX: z.number().optional(),
  translateY: z.number().optional(),
  translateZ: z.number().optional(),
  rotateRadians: z.number().optional(),
  scaleFactor: z.number().positive().optional(),
  ...PointTransformBaseShape,
}).refine((value) => {
  const turns = (value.scaleFactor !== undefined && value.scaleFactor !== 1) || (value.rotateRadians !== undefined && value.rotateRadians !== 0);
  return !turns || (value.baseX !== undefined && value.baseY !== undefined);
}, {
  message: "A scale or rotation turns about a base point: give baseX and baseY (drawing coordinates).",
  path: ["baseX"],
});

/**
 * The point domain: `civil3d_point` (COGO points: list, get, create, import, delete, export, transform) and point
 * groups, with their aliases. Points are survey data: the server instructions tell the AI never to move or edit
 * them unless the user asks. Every action is one call to PointCommands.cs or PointGroupCommands.cs; import, export
 * and delete are approval-gated. `import` takes the point data as text (`data`, with its `format`); `import_file` takes a
 * file.
 * Listed in toolManifest.ts; exposures[0] is the canonical tool.
 */
export const POINT_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "point",
  // Action -> plugin method. Read-only: list (listCogoPoints, paged, 500 by default), get (getCogoPoint), list_groups
  // (listPointGroups), list_formats (listPointFileFormats). Writes, each one undo step in the plugin and each needing
  // approval: create (createCogoPoints), import (importCogoPoints), import_file (importPointFile), delete
  // (deleteCogoPoints), group_create / group_update / group_delete (createPointGroup / updatePointGroup /
  // deletePointGroup; deleting a group keeps its points), transform (transformCogoPoints). export (exportCogoPoints)
  // reads only (declared query/inspect) but is approval-gated by its name.
  actions: {
    list: {
      action: "list",
      inputSchema: PointListArgsSchema,
      responseSchema: PointListResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listCogoPoints"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listCogoPoints", {
          groupName: args.groupName,
          // Every point of a real job is hundreds of KB. totalCount says how many there are; limit and offset page them.
          limit: args.limit ?? 500,
          offset: args.offset,
          rawDescriptionMatch: args.rawDescriptionMatch,
          minElevation: args.minElevation,
          maxElevation: args.maxElevation,
          area: args.area,
        }),
      ),
    },
    get: {
      action: "get",
      inputSchema: PointGetArgsSchema,
      responseSchema: PointSchema.passthrough(),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCogoPoint"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCogoPoint", {
          pointNumber: args.pointNumber,
        }),
      ),
    },
    create: {
      action: "create",
      inputSchema: PointCreateArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createCogoPoints"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createCogoPoints", {
          points: args.points,
          startNumber: args.startNumber,
        }),
      ),
    },
    list_groups: {
      action: "list_groups",
      inputSchema: PointListGroupsArgsSchema,
      responseSchema: PointGroupsResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listPointGroups"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listPointGroups", {}),
      ),
    },
    import: {
      action: "import",
      inputSchema: PointImportArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["create", "import"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["importCogoPoints"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("importCogoPoints", {
          format: args.format,
          data: args.data,
          targetSurface: args.targetSurface,
          keepPointNumbers: args.keepPointNumbers,
        }),
      ),
    },
    // Civil 3D's own importer (CogoPoints.ImportPoints), the way points from a file come in: no question in Civil 3D.
    // create, import (typed-in data) and scripts that add points ask the user there first (PointCreationGate.cs).
    import_file: {
      action: "import_file",
      inputSchema: PointImportFileArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["create", "import"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["importPointFile"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("importPointFile", {
          path: args.path,
          format: args.fileFormat,
          ifNumberExists: args.ifNumberExists,
          pointGroup: args.pointGroup,
        }),
      ),
    },
    list_formats: {
      action: "list_formats",
      inputSchema: PointListFormatsArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listPointFileFormats"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listPointFileFormats", {}),
      ),
    },
    delete: {
      action: "delete",
      inputSchema: PointDeleteArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["delete"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deleteCogoPoints"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("deleteCogoPoints", {
          pointNumbers: args.pointNumbers,
        }),
      ),
    },
    group_create: {
      action: "group_create",
      inputSchema: PointGroupCreateArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createPointGroup"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createPointGroup", {
          name: args.name,
          description: args.description ?? "",
          includeNumbers: args.includeNumbers ?? null,
          excludeNumbers: args.excludeNumbers ?? null,
          includeDescriptions: args.includeDescriptions ?? null,
        }),
      ),
    },
    group_update: {
      action: "group_update",
      inputSchema: PointGroupUpdateArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["updatePointGroup"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("updatePointGroup", {
          name: args.name,
          description: args.description ?? null,
          includeNumbers: args.includeNumbers ?? null,
          addNumbers: args.addNumbers ?? null,
          excludeNumbers: args.excludeNumbers ?? null,
          includeDescriptions: args.includeDescriptions ?? null,
        }),
      ),
    },
    group_delete: {
      action: "group_delete",
      inputSchema: PointGroupDeleteArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["delete", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deletePointGroup"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("deletePointGroup", {
          name: args.name,
        }),
      ),
    },
    // Returns the points as text and writes no file, so it is declared a read (`export` means a file). Its name is
    // "export", so approvalPolicy's name rule still asks for a token.
    export: {
      action: "export",
      inputSchema: PointExportArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["exportCogoPoints"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("exportCogoPoints", {
          format: args.format ?? "pnezd",
          groupName: args.groupName ?? null,
          pointNumbers: args.pointNumbers ?? null,
          delimiter: args.delimiter ?? ",",
        }),
      ),
    },
    // The plugin moves every point in the drawing when given no pointNumbers or groupName, so that needs allPoints: true.
    transform: {
      action: "transform",
      inputSchema: PointTransformArgsSchema,
      responseSchema: PointMutationResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["transformCogoPoints"],
      // Without pointNumbers or groupName the plugin moves every point in the drawing; that has to be asked for
      // in so many words (allPoints: true), so a forgotten selection can't move all the survey data. allPoints is
      // also sent: the plugin refuses a whole-drawing transform without it.
      execute: async (args) => {
        const named = Array.isArray(args.pointNumbers) && args.pointNumbers.length > 0;
        if (!named && !args.groupName && args.allPoints !== true) {
          throw new Error("Name the points to move (pointNumbers or groupName), or pass allPoints: true to move every point in the drawing.");
        }
        return await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("transformCogoPoints", {
          pointNumbers: args.pointNumbers ?? null,
          groupName: args.groupName ?? null,
          allPoints: args.allPoints === true,
          translateX: args.translateX ?? 0,
          translateY: args.translateY ?? 0,
          translateZ: args.translateZ ?? 0,
          rotateRadians: args.rotateRadians ?? 0,
          scaleFactor: args.scaleFactor ?? 1.0,
          baseX: args.baseX ?? null,
          baseY: args.baseY ?? null,
        }),
        );
      },
    },
  },
  exposures: [
    {
      toolName: "civil3d_point",
      displayName: "Civil 3D Point",
      description: "Reads, creates, imports, transforms, exports, and deletes Civil 3D COGO points and point groups through a single domain tool. Points from a file: always import_file (Civil 3D's own importer; list_formats gives the format names). create, and import with typed-in data, ask the user in Civil 3D first (a window they answer, a no after 50 s) and are only for points the user asked for, never survey data.",
      inputShape: canonicalPointInputShape,
      supportedActions: ["list", "get", "create", "list_groups", "import", "import_file", "list_formats", "delete", "group_create", "group_update", "group_delete", "export", "transform"],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "create_cogo_point",
      displayName: "Create COGO Point",
      description: "Creates a single new COGO point in the Civil 3D drawing.",
      inputShape: {
        easting: z.number(),
        northing: z.number(),
        // Required: createCogoPoints needs a z, and filling a missing one with 0 made a point at elevation 0 that looked
        // surveyed.
        elevation: z.number().describe("the point's elevation, drawing units (required: a point isn't given 0 for you)"),
        rawDescription: z.string().optional(),
      },
      supportedActions: ["create"],
      resolveAction: (rawArgs) => ({
        action: "create",
        args: {
          action: "create",
          points: [{
            x: rawArgs.easting,
            y: rawArgs.northing,
            z: rawArgs.elevation,
            description: rawArgs.rawDescription,
          }],
        },
      }),
    },
    {
      toolName: "civil3d_point_group_create",
      displayName: "Civil 3D Point Group Create",
      description: "Creates a new Civil 3D point group with optional filter criteria.",
      inputShape: {
        name: z.string(),
        description: z.string().optional(),
        includeNumbers: z.string().optional(),
        excludeNumbers: z.string().optional(),
        includeDescriptions: z.string().optional(),
      },
      supportedActions: ["group_create"],
      resolveAction: (rawArgs) => ({
        action: "group_create",
        args: {
          action: "group_create",
          name: rawArgs.name,
          description: rawArgs.description,
          includeNumbers: rawArgs.includeNumbers,
          excludeNumbers: rawArgs.excludeNumbers,
          includeDescriptions: rawArgs.includeDescriptions,
        },
      }),
    },
    {
      toolName: "civil3d_point_group_update",
      displayName: "Civil 3D Point Group Update",
      description: "Updates filter criteria and description of an existing Civil 3D point group.",
      inputShape: {
        name: z.string(),
        description: z.string().optional(),
        includeNumbers: z.string().optional(),
        addNumbers: z.string().optional(),
        excludeNumbers: z.string().optional(),
        includeDescriptions: z.string().optional(),
      },
      supportedActions: ["group_update"],
      resolveAction: (rawArgs) => ({
        action: "group_update",
        args: {
          action: "group_update",
          name: rawArgs.name,
          description: rawArgs.description,
          includeNumbers: rawArgs.includeNumbers,
          addNumbers: rawArgs.addNumbers,
          excludeNumbers: rawArgs.excludeNumbers,
          includeDescriptions: rawArgs.includeDescriptions,
        },
      }),
    },
    {
      toolName: "civil3d_point_group_delete",
      displayName: "Civil 3D Point Group Delete",
      description: "Deletes a Civil 3D point group without deleting the underlying COGO points.",
      inputShape: {
        name: z.string(),
      },
      supportedActions: ["group_delete"],
      resolveAction: (rawArgs) => ({
        action: "group_delete",
        args: {
          action: "group_delete",
          name: rawArgs.name,
        },
      }),
    },
    {
      toolName: "civil3d_point_export",
      displayName: "Civil 3D Point Export",
      description: "Exports Civil 3D COGO points to text or CSV using optional group or point-number filters.",
      inputShape: {
        format: z.enum(["pnezd", "penz", "xyzd", "xyz", "csv"]).optional(),
        groupName: z.string().optional(),
        pointNumbers: z.array(z.number().int().positive()).optional(),
        delimiter: z.string().optional(),
      },
      supportedActions: ["export"],
      resolveAction: (rawArgs) => ({
        action: "export",
        args: {
          action: "export",
          format: rawArgs.format,
          groupName: rawArgs.groupName,
          pointNumbers: rawArgs.pointNumbers,
          delimiter: rawArgs.delimiter,
        },
      }),
    },
    {
      toolName: "civil3d_point_transform",
      displayName: "Civil 3D Point Transform",
      description: "Transforms Civil 3D COGO points by translation, rotation, and/or scaling.",
      inputShape: {
        ...PointTransformSelectionShape,
        translateX: z.number().optional(),
        translateY: z.number().optional(),
        translateZ: z.number().optional(),
        rotateRadians: z.number().optional(),
        scaleFactor: z.number().optional(),
        ...PointTransformBaseShape,
      },
      supportedActions: ["transform"],
      resolveAction: (rawArgs) => ({
        action: "transform",
        args: {
          action: "transform",
          pointNumbers: rawArgs.pointNumbers,
          groupName: rawArgs.groupName,
          allPoints: rawArgs.allPoints,
          translateX: rawArgs.translateX,
          translateY: rawArgs.translateY,
          translateZ: rawArgs.translateZ,
          rotateRadians: rawArgs.rotateRadians,
          scaleFactor: rawArgs.scaleFactor,
          baseX: rawArgs.baseX,
          baseY: rawArgs.baseY,
        },
      }),
    },
  ],
};
