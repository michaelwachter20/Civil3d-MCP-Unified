// Project domain (Civil 3D data shortcuts, not the suite's job database): `civil3d_project` and its
// `civil3d_data_shortcut*` aliases, listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts). Each action is one call
// to DataShortcutCommands.cs. Only data_shortcut_list is read-only; create, promote, reference, sync and
// create_reference change the drawing or the data-shortcut project and are non-retryable (promote and sync also match
// approvalPolicy's name rule), so all of them need an approvalToken. Details are in the comment block below.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/**
 * The project domain file: `civil3d_project` (Civil 3D data shortcuts) and its aliases `civil3d_data_shortcut`,
 * `civil3d_data_shortcut_create`, `_promote`, `_reference` and `_sync`. The plugin side is DataShortcutCommands.cs;
 * domainRuntime.ts turns these definitions into validated, approval-checked MCP tools. Not the suite's job database
 * (`civil3d_project_notes`, scriptingDomain.ts).
 *
 * Every action forwards to one plugin method. Create and reference finish in the plugin, through Civil 3D's
 * DataShortcutManager, with no window: `projectFolder` is a project in the working folder, or a full path, and create
 * makes it if it's new. Create_reference references an object straight from a saved drawing, with no project. Sync
 * runs SynchronizeReferences inside the request, reads the references again and answers status "synchronized", or
 * "not_confirmed" with stillOutOfDate. Promote has no call in Civil 3D, so it answers
 * "manual_step_required" with the Toolspace steps; the AI must pass that on rather than report it as done.
 */

/** Object types Civil 3D can share as data shortcuts. */
const DataShortcutObjectTypeSchema = z.enum([
  "surface",
  "alignment",
  "profile",
  "pipe_network",
  "pressure_network",
  "corridor",
  "section_view_group",
]);

/** A data shortcut reference already in this drawing; `isSynced` false means its source has changed since. */
const IncomingDataShortcutSchema = z.object({
  objectName: z.string(),
  // pressure_network and corridor too (DataShortcutCommands.cs). 2026-12-10, from the server audit: the shorter list
  // failed the whole data_shortcut_list on a drawing that references a corridor or a pressure network.
  objectType: z.enum(["surface", "alignment", "profile", "pipe_network", "pressure_network", "corridor"]),
  sourceFilePath: z.string(),
  isSynced: z.boolean(),
  isValid: z.boolean(),
});

/** One of this drawing's own objects that could be published as a data shortcut, and whether it already is. */
const ExportableDataShortcutSchema = z.object({
  objectName: z.string(),
  objectType: z.string(),
  isExported: z.boolean(),
});

const DataShortcutListResponseSchema = z.object({
  workingFolder: z.string().optional(),
  currentProject: z.string().optional(),
  published: z.array(z.object({}).passthrough()).optional(),
  incoming: z.array(IncomingDataShortcutSchema),
  exportable: z.array(ExportableDataShortcutSchema),
});

const GenericProjectResponseSchema = z.object({}).passthrough();

/**
 * Every argument any `civil3d_project` action takes, all optional except `action`: the one input schema MCP clients
 * see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
const canonicalProjectInputShape = {
  action: z.enum([
    "data_shortcut_list",
    "data_shortcut_create",
    "data_shortcut_promote",
    "data_shortcut_reference",
    "data_shortcut_sync",
    "data_shortcut_create_reference",
  ]),
  sourceFilePath: z.string().optional(),
  objectName: z.string().optional(),
  objectType: DataShortcutObjectTypeSchema.optional(),
  projectFolder: z.string().optional(),
  shortcutName: z.string().optional(),
  shortcutType: DataShortcutObjectTypeSchema.optional(),
  newName: z.string().optional(),
  layer: z.string().optional(),
  shortcutNames: z.array(z.string()).optional(),
  dryRun: z.boolean().optional(),
};

const DataShortcutListArgsSchema = z.object({
  action: z.literal("data_shortcut_list"),
});

const DataShortcutCreateArgsSchema = z.object({
  action: z.literal("data_shortcut_create"),
  objectType: DataShortcutObjectTypeSchema,
  objectName: z.string(),
  projectFolder: z.string().optional(),
});

const DataShortcutPromoteArgsSchema = z.object({
  action: z.literal("data_shortcut_promote"),
  shortcutName: z.string(),
  shortcutType: z.enum(["surface", "alignment", "profile", "pipe_network", "pressure_network", "corridor"]),
  newName: z.string().optional(),
});

const DataShortcutReferenceArgsSchema = z.object({
  action: z.literal("data_shortcut_reference"),
  projectFolder: z.string(),
  shortcutName: z.string(),
  shortcutType: DataShortcutObjectTypeSchema,
  layer: z.string().optional(),
});

/**
 * `data_shortcut_sync`: lists the references that look out of date and, unless `dryRun`, runs Civil 3D's
 * SynchronizeReferences inside the request (status "synchronized"), which covers every reference in the drawing: `projectFolder` and
 * `shortcutNames` only filter what is reported.
 */
const DataShortcutSyncArgsSchema = z.object({
  action: z.literal("data_shortcut_sync"),
  projectFolder: z.string().optional(),
  shortcutNames: z.array(z.string()).optional(),
  dryRun: z.boolean().optional(),
});

const DataShortcutCreateReferenceArgsSchema = z.object({
  action: z.literal("data_shortcut_create_reference"),
  sourceFilePath: z.string(),
  objectName: z.string(),
  objectType: z.enum(["surface", "alignment", "profile", "pipe_network"]),
});

/**
 * The project domain: `civil3d_project`, Civil 3D data shortcuts (list, create, promote, reference, sync) and its
 * aliases. Every action is one call to DataShortcutCommands.cs. Not to be confused with civil3d_project_notes (the
 * suite's job database, scriptingDomain.ts). Listed in toolManifest.ts; exposures[0] is the canonical tool.
 */
export const PROJECT_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "project",
  // Action -> plugin method: data_shortcut_list (listDataShortcuts, read-only), data_shortcut_create
  // (createDataShortcut), data_shortcut_promote (promoteDataShortcut, answers manual_step_required),
  // data_shortcut_reference (referenceDataShortcut), data_shortcut_sync (syncDataShortcuts; a dryRun only reports, so
  // it needs no approval: readOnlyWhen), data_shortcut_create_reference (createDataShortcutReference). All but the
  // list and a dry-run sync need approval.
  actions: {
    data_shortcut_list: {
      action: "data_shortcut_list",
      inputSchema: DataShortcutListArgsSchema,
      responseSchema: DataShortcutListResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listDataShortcuts"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listDataShortcuts", {}),
      ),
    },
    data_shortcut_create: {
      action: "data_shortcut_create",
      inputSchema: DataShortcutCreateArgsSchema,
      responseSchema: GenericProjectResponseSchema,
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createDataShortcut"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createDataShortcut", {
          objectType: args.objectType,
          objectName: args.objectName,
          projectFolder: args.projectFolder ?? null,
        }),
      ),
    },
    data_shortcut_promote: {
      action: "data_shortcut_promote",
      inputSchema: DataShortcutPromoteArgsSchema,
      responseSchema: GenericProjectResponseSchema,
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["promoteDataShortcut"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("promoteDataShortcut", {
          shortcutName: args.shortcutName,
          shortcutType: args.shortcutType,
          newName: args.newName ?? null,
        }),
      ),
    },
    data_shortcut_reference: {
      action: "data_shortcut_reference",
      inputSchema: DataShortcutReferenceArgsSchema,
      responseSchema: GenericProjectResponseSchema,
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["referenceDataShortcut"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("referenceDataShortcut", {
          projectFolder: args.projectFolder,
          shortcutName: args.shortcutName,
          shortcutType: args.shortcutType,
          layer: args.layer ?? null,
        }),
      ),
    },
    data_shortcut_sync: {
      action: "data_shortcut_sync",
      inputSchema: DataShortcutSyncArgsSchema,
      responseSchema: GenericProjectResponseSchema,
      capabilities: ["manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["syncDataShortcuts"],
      readOnlyWhen: (args) => args.dryRun === true,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("syncDataShortcuts", {
          projectFolder: args.projectFolder ?? null,
          shortcutNames: args.shortcutNames ?? null,
          dryRun: args.dryRun ?? false,
        }),
      ),
    },
    data_shortcut_create_reference: {
      action: "data_shortcut_create_reference",
      inputSchema: DataShortcutCreateReferenceArgsSchema,
      responseSchema: GenericProjectResponseSchema,
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createDataShortcutReference"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createDataShortcutReference", {
          sourceFilePath: args.sourceFilePath,
          objectName: args.objectName,
          objectType: args.objectType,
        }),
      ),
    },
  },
  exposures: [
    {
      toolName: "civil3d_project",
      displayName: "Civil 3D Project",
      description: "Manages Civil 3D project collaboration workflows including data-shortcut listing, publishing, referencing, promotion, and synchronization through a single domain tool.",
      inputShape: canonicalProjectInputShape,
      supportedActions: [
        "data_shortcut_list",
        "data_shortcut_create",
        "data_shortcut_promote",
        "data_shortcut_reference",
        "data_shortcut_sync",
        "data_shortcut_create_reference",
      ],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    // Older combined alias: `operations` list / sync / create_reference map to the data_shortcut_* actions. Its sync
    // takes no filters or dryRun, so it always runs SynchronizeReferences.
    {
      toolName: "civil3d_data_shortcut",
      displayName: "Civil 3D Data Shortcut",
      description: "Lists, synchronizes, and creates data-shortcut references.",
      inputShape: {
        action: z.enum(["list", "sync", "create_reference"]),
        sourceFilePath: z.string().optional(),
        objectName: z.string().optional(),
        objectType: z.enum(["surface", "alignment", "profile", "pipe_network"]).optional(),
      },
      supportedActions: ["data_shortcut_list", "data_shortcut_sync", "data_shortcut_create_reference"],
      operations: ["list", "sync", "create_reference"],
      resolveAction: (rawArgs) => ({
        action:
          rawArgs.action === "list"
            ? "data_shortcut_list"
            : rawArgs.action === "sync"
              ? "data_shortcut_sync"
              : "data_shortcut_create_reference",
        args: rawArgs.action === "list"
          ? { action: "data_shortcut_list" }
          : rawArgs.action === "sync"
            ? { action: "data_shortcut_sync" }
            : {
              action: "data_shortcut_create_reference",
              sourceFilePath: rawArgs.sourceFilePath,
              objectName: rawArgs.objectName,
              objectType: rawArgs.objectType,
            },
      }),
    },
    {
      toolName: "civil3d_data_shortcut_create",
      displayName: "Civil 3D Data Shortcut Create",
      description: "Publishes a Civil 3D object as a project data shortcut.",
      inputShape: {
        objectType: DataShortcutObjectTypeSchema,
        objectName: z.string(),
        projectFolder: z.string().optional(),
      },
      supportedActions: ["data_shortcut_create"],
      resolveAction: (rawArgs) => ({
        action: "data_shortcut_create",
        args: {
          action: "data_shortcut_create",
          objectType: rawArgs.objectType,
          objectName: rawArgs.objectName,
          projectFolder: rawArgs.projectFolder,
        },
      }),
    },
    {
      toolName: "civil3d_data_shortcut_promote",
      displayName: "Civil 3D Data Shortcut Promote",
      description: "Says how to promote a data shortcut reference to a local object in Toolspace: Civil 3D has no call for it, so nothing is changed (status manual_step_required).",
      inputShape: {
        shortcutName: z.string(),
        shortcutType: z.enum(["surface", "alignment", "profile", "pipe_network", "pressure_network", "corridor"]),
        newName: z.string().optional(),
      },
      supportedActions: ["data_shortcut_promote"],
      resolveAction: (rawArgs) => ({
        action: "data_shortcut_promote",
        args: {
          action: "data_shortcut_promote",
          shortcutName: rawArgs.shortcutName,
          shortcutType: rawArgs.shortcutType,
          newName: rawArgs.newName,
        },
      }),
    },
    {
      toolName: "civil3d_data_shortcut_reference",
      displayName: "Civil 3D Data Shortcut Reference",
      description: "References an existing project data shortcut into the current drawing.",
      inputShape: {
        projectFolder: z.string(),
        shortcutName: z.string(),
        shortcutType: DataShortcutObjectTypeSchema,
        layer: z.string().optional(),
      },
      supportedActions: ["data_shortcut_reference"],
      resolveAction: (rawArgs) => ({
        action: "data_shortcut_reference",
        args: {
          action: "data_shortcut_reference",
          projectFolder: rawArgs.projectFolder,
          shortcutName: rawArgs.shortcutName,
          shortcutType: rawArgs.shortcutType,
          layer: rawArgs.layer,
        },
      }),
    },
    {
      toolName: "civil3d_data_shortcut_sync",
      displayName: "Civil 3D Data Shortcut Sync",
      description: "Synchronizes outdated Civil 3D data shortcut references.",
      inputShape: {
        projectFolder: z.string().optional(),
        shortcutNames: z.array(z.string()).optional(),
        dryRun: z.boolean().optional(),
      },
      supportedActions: ["data_shortcut_sync"],
      resolveAction: (rawArgs) => ({
        action: "data_shortcut_sync",
        args: {
          action: "data_shortcut_sync",
          projectFolder: rawArgs.projectFolder,
          shortcutNames: rawArgs.shortcutNames,
          dryRun: rawArgs.dryRun,
        },
      }),
    },
  ],
};
