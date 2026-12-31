/**
 * The assembly domain: `civil3d_assembly` (corridor assemblies and their subassemblies) and its aliases
 * `civil3d_assembly_create`, `civil3d_subassembly_create` and `civil3d_assembly_edit`. The plugin side is
 * AssemblyCreationCommands.cs, which uses only the documented Civil 3D API; domainRuntime.ts turns the definition into
 * validated, approval-checked MCP tools. Every action forwards to one plugin method; Node only splits `insertionPoint`
 * into the plugin's `insertX` / `insertY` and refuses an edit that asks for a change without naming the subassembly.
 *
 * Assemblies are found by name, subassemblies by name within their assembly. corridorDomain.ts uses an assembly by
 * name when it adds a corridor region.
 *
 * Approval (approvalPolicy.ts): list (listAssemblies) and get (getAssembly) are reads; create (createAssembly),
 * create_subassembly (createSubassembly) and edit (editAssembly) change the drawing and need an approvalToken.
 */
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const GenericAssemblyResponseSchema = z.object({}).passthrough();

/** edit's subassemblyName is what turns a listing into a change; said on every schema that has it. */
const EDIT_SUBASSEMBLY_NOTE = "edit: the subassembly to change; required with delete or parameters (without it, edit only lists the assembly's subassemblies)";

/** A subassembly parameter value: a number (in the units the subassembly's own help gives), text or a flag. */
const AssemblyParameterValueSchema = z.union([z.number(), z.string(), z.boolean()]);

const AssemblySummarySchema = z.object({
  name: z.string(),
  handle: z.string(),
  subassemblyCount: z.number(),
  type: z.string().optional(),
  usedByCorridors: z.array(z.string()),
});

const AssemblyListResponseSchema = z.object({
  assemblies: z.array(AssemblySummarySchema),
});

const SubassemblySchema = z.object({
  name: z.string(),
  handle: z.string().optional(),
  side: z.enum(["left", "right", "none"]),
  className: z.string(),
  parameters: z.record(z.string(), AssemblyParameterValueSchema),
});

const AssemblyDetailResponseSchema = z.object({
  name: z.string(),
  handle: z.string(),
  style: z.string(),
  type: z.string().optional(),
  subassemblyCount: z.number().optional(),
  subassemblies: z.array(SubassemblySchema),
  usedByCorridors: z.array(z.string()),
});

/**
 * Every argument any `civil3d_assembly` action takes, all optional except `action`: the one input schema MCP clients
 * see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call. Note the two
 * spellings of side: answers use lowercase ("left"), the create argument is capitalised ("Left").
 */
const canonicalAssemblyInputShape = {
  action: z.enum(["list", "get", "create", "create_subassembly", "edit", "import_subassembly", "import_assembly"]),
  name: z.string().optional(),
  insertionPoint: z.object({
    x: z.number(),
    y: z.number(),
  }).optional(),
  description: z.string().optional(),
  assemblyType: z.enum(["UndividedCrownedRoad", "UndividedPlanarRoad", "DividedCrownedRoad", "DividedPlanarRoad", "Other", "Railway"]).optional(),
  assemblyName: z.string().optional(),
  subassemblyType: z.string().optional(),
  side: z.enum(["Left", "Right", "Both"]).optional(),
  attach: z.enum(["outer", "baseline"]).optional(),
  parameters: z.record(z.string(), AssemblyParameterValueSchema).optional(),
  subassemblyName: z.string().optional().describe(EDIT_SUBASSEMBLY_NOTE),
  delete: z.boolean().optional(),
  filePath: z.string().optional().describe("import_subassembly: the .pkt file; import_assembly: the .dwg or .dwt with the assembly. Also the ones Civil 3D installs (C:\\ProgramData\\Autodesk\\C3D 2027\\enu\\Subassemblies and Assemblies)"),
  sourceAssembly: z.string().optional().describe("import_assembly: the assembly's name in that file (not needed when it has one)"),
};

const AssemblyListArgsSchema = z.object({
  action: z.literal("list"),
});

const AssemblyGetArgsSchema = z.object({
  action: z.literal("get"),
  name: z.string(),
});

/** An empty assembly (no subassemblies yet) of the given Civil 3D assembly type, at a model-space point. */
const AssemblyCreateArgsSchema = z.object({
  action: z.literal("create"),
  name: z.string(),
  insertionPoint: z.object({
    x: z.number(),
    y: z.number(),
  }),
  assemblyType: z.enum(["UndividedCrownedRoad", "UndividedPlanarRoad", "DividedCrownedRoad", "DividedPlanarRoad", "Other", "Railway"]),
  description: z.string().optional(),
});

/**
 * Imports a stock subassembly (`subassemblyType`, as Civil 3D's stock catalog names it) and attaches it to the
 * assembly; "Both" makes two, one per side. Like clicking the marker in Civil 3D, it hooks onto the outer top point
 * of the last subassembly already on that side (a ditch after a lane); `attach: "baseline"` (or a side with none yet)
 * starts a new group at the assembly's baseline point. Each is named "<type> - <side>" (" (2)" ... when taken) and
 * gets the given parameters. The plugin refuses (and commits nothing) when the subassembly has no writable Side
 * parameter.
 */
const AssemblyCreateSubassemblyArgsSchema = z.object({
  action: z.literal("create_subassembly"),
  assemblyName: z.string(),
  subassemblyType: z.string(),
  side: z.enum(["Left", "Right", "Both"]),
  attach: z.enum(["outer", "baseline"]).optional(),
  parameters: z.record(z.string(), AssemblyParameterValueSchema).optional(),
});

/** A Subassembly Composer part (.pkt) hooked onto an assembly the way create_subassembly hooks a stock one. */
const AssemblyImportSubassemblyArgsSchema = z.object({
  action: z.literal("import_subassembly"),
  filePath: z.string().min(1),
  assemblyName: z.string().min(1),
  side: z.enum(["Left", "Right"]),
  name: z.string().min(1).optional(),
  attach: z.enum(["outer", "baseline"]).optional(),
  parameters: z.record(z.string(), AssemblyParameterValueSchema).optional(),
});

/** A whole assembly copied out of another drawing or template, which is only read. */
const AssemblyImportAssemblyArgsSchema = z.object({
  action: z.literal("import_assembly"),
  filePath: z.string().min(1),
  sourceAssembly: z.string().min(1).optional(),
  name: z.string().min(1).optional(),
  insertionPoint: z.object({ x: z.number(), y: z.number() }),
});

/**
 * Three things in one action: without `subassemblyName` it lists the assembly's subassemblies; with it and
 * `delete: true` it erases that subassembly; otherwise it writes `parameters` to it, refusing the whole edit (nothing
 * committed) if any parameter isn't writable. `delete` or `parameters` without `subassemblyName` is refused by
 * `execute` (editWithoutTarget): the plugin would only list, and the caller would think the change was made.
 */
const AssemblyEditArgsSchema = z.object({
  action: z.literal("edit"),
  assemblyName: z.string(),
  subassemblyName: z.string().optional().describe(EDIT_SUBASSEMBLY_NOTE),
  parameters: z.record(z.string(), AssemblyParameterValueSchema).optional(),
  delete: z.boolean().optional(),
});

/**
 * The refusal for an edit that asks to change something (delete, parameters) without naming the subassembly, or null
 * when the call is fine. Checked in `execute` rather than as a schema refine so that the approval check, which parses
 * the same schema, still sees such a call as a write (approval_calls.test.ts); the plugin is never reached with it.
 */
export function editWithoutTarget(args: { subassemblyName?: unknown; parameters?: unknown; delete?: unknown }): Error | null {
  const named = String(args.subassemblyName ?? "").trim() !== "";
  if (named || (args.delete !== true && args.parameters === undefined)) return null;
  return Object.assign(new Error(
    "Invalid input: subassemblyName is required with delete or parameters (without it the edit only lists the assembly's subassemblies, so nothing would change). Use get or edit with only assemblyName to see their names.",
  ), { code: "CIVIL3D.INVALID_INPUT" });
}

/**
 * The assembly domain: `civil3d_assembly` (list and inspect assemblies, create assemblies and subassemblies, edit)
 * and its aliases. Every action is one call to AssemblyCreationCommands.cs. Listed in toolManifest.ts;
 * exposures[0] is the canonical tool.
 */
export const ASSEMBLY_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "assembly",
  actions: {
    list: {
      action: "list",
      inputSchema: AssemblyListArgsSchema,
      responseSchema: AssemblyListResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listAssemblies"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listAssemblies", {}),
      ),
    },
    get: {
      action: "get",
      inputSchema: AssemblyGetArgsSchema,
      responseSchema: AssemblyDetailResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getAssembly"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getAssembly", {
          name: args.name,
        }),
      ),
    },
    create: {
      action: "create",
      inputSchema: AssemblyCreateArgsSchema,
      responseSchema: GenericAssemblyResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createAssembly"],
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const insertionPoint = args.insertionPoint as { x: number; y: number };
        return await appClient.sendCommand("createAssembly", {
          name: args.name,
          insertX: insertionPoint.x,
          insertY: insertionPoint.y,
          assemblyType: args.assemblyType,
          description: args.description ?? "",
        });
      }),
    },
    create_subassembly: {
      action: "create_subassembly",
      inputSchema: AssemblyCreateSubassemblyArgsSchema,
      responseSchema: GenericAssemblyResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSubassembly"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSubassembly", {
          assemblyName: args.assemblyName,
          subassemblyType: args.subassemblyType,
          side: args.side,
          attach: args.attach,
          parameters: args.parameters ?? {},
        }),
      ),
    },
    import_subassembly: {
      action: "import_subassembly",
      inputSchema: AssemblyImportSubassemblyArgsSchema,
      responseSchema: GenericAssemblyResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["importSubassembly"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("importSubassembly", {
          filePath: args.filePath,
          assemblyName: args.assemblyName,
          side: args.side,
          name: args.name,
          attach: args.attach,
          parameters: args.parameters ?? {},
        }),
      ),
    },
    import_assembly: {
      action: "import_assembly",
      inputSchema: AssemblyImportAssemblyArgsSchema,
      responseSchema: GenericAssemblyResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["importAssembly"],
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const insertionPoint = args.insertionPoint as { x: number; y: number };
        return await appClient.sendCommand("importAssembly", {
          filePath: args.filePath,
          sourceAssembly: args.sourceAssembly,
          name: args.name,
          insertX: insertionPoint.x,
          insertY: insertionPoint.y,
        });
      }),
    },
    // Declared with `delete` because it can erase a subassembly, so a call that names a subassembly needs approval.
    // Without subassemblyName (and with no parameters or delete) the plugin only lists, through a read, so that call
    // needs none (readOnlyWhen).
    edit: {
      action: "edit",
      inputSchema: AssemblyEditArgsSchema,
      responseSchema: GenericAssemblyResponseSchema,
      capabilities: ["inspect", "edit", "delete"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["editAssembly"],
      readOnlyWhen: (args) => !String(args.subassemblyName ?? "").trim() && args.parameters === undefined && args.delete !== true,
      execute: async (args) => {
        const refusal = editWithoutTarget(args);
        if (refusal) throw refusal;
        return await withApplicationConnection(
          async (appClient) => await appClient.sendCommand("editAssembly", {
            assemblyName: args.assemblyName,
            subassemblyName: args.subassemblyName ?? null,
            parameters: args.parameters ?? null,
            delete: args.delete ?? false,
          }),
        );
      },
    },
  },
  // The canonical tool first; the rest are aliases, listed to MCP clients only with CIVIL3D_ENABLE_TOOL_ALIASES=true.
  exposures: [
    {
      toolName: "civil3d_assembly",
      displayName: "Civil 3D Assembly",
      description: "Lists, inspects, creates, and edits Civil 3D assemblies and subassemblies through a single domain tool. create_subassembly hooks a new subassembly onto the outer edge of the last one on that side (a ditch after a lane), like clicking the marker in Civil 3D; attach=baseline starts a new group at the assembly point instead. import_subassembly brings in a Subassembly Composer .pkt file and hooks it on the same way; import_assembly copies a whole assembly out of another drawing or template, which is only read.",
      inputShape: canonicalAssemblyInputShape,
      supportedActions: ["list", "get", "create", "create_subassembly", "edit", "import_subassembly", "import_assembly"],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "civil3d_assembly_create",
      displayName: "Civil 3D Assembly Create",
      description: "Creates a new Civil 3D assembly at a specified model-space location.",
      inputShape: {
        name: z.string(),
        insertionPoint: z.object({
          x: z.number(),
          y: z.number(),
        }),
        assemblyType: z.enum(["UndividedCrownedRoad", "UndividedPlanarRoad", "DividedCrownedRoad", "DividedPlanarRoad", "Other", "Railway"]),
        description: z.string().optional(),
      },
      supportedActions: ["create"],
      resolveAction: (rawArgs) => ({
        action: "create",
        args: {
          action: "create",
          name: rawArgs.name,
          insertionPoint: rawArgs.insertionPoint,
          assemblyType: rawArgs.assemblyType,
          description: rawArgs.description,
        },
      }),
    },
    {
      toolName: "civil3d_subassembly_create",
      displayName: "Civil 3D Subassembly Create",
      description: "Adds a subassembly from the Civil 3D catalog to an existing assembly.",
      inputShape: {
        assemblyName: z.string(),
        subassemblyType: z.string(),
        side: z.enum(["Left", "Right", "Both"]),
        attach: z.enum(["outer", "baseline"]).optional(),
        parameters: z.record(z.string(), AssemblyParameterValueSchema).optional(),
      },
      supportedActions: ["create_subassembly"],
      resolveAction: (rawArgs) => ({
        action: "create_subassembly",
        args: {
          action: "create_subassembly",
          assemblyName: rawArgs.assemblyName,
          subassemblyType: rawArgs.subassemblyType,
          side: rawArgs.side,
          attach: rawArgs.attach,
          parameters: rawArgs.parameters,
        },
      }),
    },
    {
      toolName: "civil3d_assembly_edit",
      displayName: "Civil 3D Assembly Edit",
      description: "Inspects or modifies an existing Civil 3D assembly, including subassembly parameter edits and deletion.",
      inputShape: {
        assemblyName: z.string(),
        subassemblyName: z.string().optional().describe(EDIT_SUBASSEMBLY_NOTE),
        parameters: z.record(z.string(), AssemblyParameterValueSchema).optional(),
        delete: z.boolean().optional(),
      },
      supportedActions: ["edit"],
      resolveAction: (rawArgs) => ({
        action: "edit",
        args: {
          action: "edit",
          assemblyName: rawArgs.assemblyName,
          subassemblyName: rawArgs.subassemblyName,
          parameters: rawArgs.parameters,
          delete: rawArgs.delete,
        },
      }),
    },
  ],
};
