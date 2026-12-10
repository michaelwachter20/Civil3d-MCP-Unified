// Plugin domain: the `civil3d_health` tool (one action, `health`). Listed in MIGRATED_DOMAIN_DEFINITIONS
// (toolManifest.ts). Read-only, no approval.
// It calls getCivil3DHealth (DrawingCommands.cs: connection, queue state, current operation, memory, jobs, log
// file) and adds `knowledge` from knowledgeBase.ts (where the shared folder and civil3d\ know-how folder are).
// A failure reading the knowledge folders is swallowed so the health check itself never fails on them; a plugin
// that isn't reachable still fails the call with the connection error (SocketClient.ts).
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import { knowledgeStatus } from "../knowledgeBase.js";
import { APP_VERSION } from "../../version.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const HealthResponseSchema = z.object({
  connected: z.boolean(),
  /** Which Civil 3D session answered (the number on its ribbon tab) and its port; see civil3d_session. */
  authorized: z.boolean().optional(),
  sessionNumber: z.number().optional(),
  port: z.number().optional(),
  protocol: z.number().optional(),
  /** The session has a password set on its ribbon (see civil3d_session). */
  passwordRequired: z.boolean().optional(),
  /** What the user lets the AI do, from the ribbon's AI Permissions (AiPermissions.cs): level and whether paused. */
  aiPermissions: z.object({}).passthrough().optional(),
  civil3dVersion: z.string().optional(),
  pluginVersion: z.string().optional(),
  /** The loaded plugin DLL's SHA-256 and write time: which build is running (the version is the same for every build of a release). */
  pluginFile: z.object({}).passthrough().optional(),
  /** Added by the server: its own version, and a warning when the plugin in Civil 3D is a different one. */
  serverVersion: z.string().optional(),
  versionWarning: z.string().optional(),
  drawingLoaded: z.boolean(),
  operationInProgress: z.boolean(),
  currentOperation: z.string().nullable(),
  queueDepth: z.number(),
  queueCapacity: z.number(),
  currentOperationStartedAtUnixMs: z.number().nullable(),
  currentRequestId: z.string().nullable(),
  currentOperationDurationMs: z.number().nullable(),
  /** The last calls (up to 5) that ended after this server stopped waiting for them, and how: ended completed (its
   * change is in the drawing), error (code; a single change rolled back) or cancelled. The answer to "outcome unknown". */
  finishedAfterCallerLeft: z.array(z.object({}).passthrough()).optional(),
  /** What the running call is doing now ("waiting for Civil 3D to be idle", "running script", "plotting sheet 3 of 12"). */
  currentStage: z.string().nullable().optional(),
  currentStageDurationMs: z.number().nullable().optional(),
  memoryUsageMb: z.number(),
  freeCommitMb: z.number().optional(),
  activeCommands: z.string().optional(),
  waitingDialog: z.string().nullable().optional(),
  mainThreadResponsive: z.boolean().optional(),
  note: z.string().nullable().optional(),
  logFilePath: z.string(),
  fileLoggingHealthy: z.boolean(),
  fileLoggingError: z.string().nullable(),
  jobs: z.object({
    total: z.number(),
    running: z.number(),
    completed: z.number(),
    failed: z.number(),
    cancelled: z.number(),
    capacity: z.number(),
    terminalRetentionMinutes: z.number(),
  }),
  /** Added by the server: where the knowledge is, and notes about know-how still at the top of the shared folder. */
  knowledge: z.object({
    sharedFolder: z.string(),
    civil3dFolder: z.string(),
    notes: z.array(z.string()).optional(),
  }).optional(),
  // Fields the plugin adds later pass through instead of vanishing, as aiPermissions and passwordRequired did.
}).passthrough();

/**
 * A warning when the plugin in Civil 3D ("3.1.0.0") and this server ("3.1.0") are different releases, else undefined.
 * An older plugin answered a newer request "not implemented yet", which looked like a missing feature rather than an
 * update to install (2026-12-04, from medmonie/civil3d-mcp's notes). Only major.minor.patch are compared.
 */
export function pluginVersionWarning(pluginVersion: unknown, serverVersion: string = APP_VERSION): string | undefined {
  if (typeof pluginVersion !== "string" || !pluginVersion.trim()) return undefined;
  const release = (value: string) => value.trim().split(/[+-]/)[0].split(".").slice(0, 3).map((part) => Number.parseInt(part, 10) || 0);
  const plugin = release(pluginVersion);
  const server = release(serverVersion);
  if (plugin.every((part, index) => part === server[index])) return undefined;
  const older = (plugin[0] - server[0] || plugin[1] - server[1] || plugin[2] - server[2]) < 0;
  return `The plugin in Civil 3D is ${plugin.join(".")} and this MCP server is ${server.join(".")}. ` + (older
    ? "Install the plugin that came with this server (close Civil 3D first, run Install-Civil3DPlugin.cmd), then start Civil 3D again; until then newer requests are refused."
    : "Update the MCP server to the plugin's release (install the same release's server or .mcpb) and restart the AI app.");
}

export const PLUGIN_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "plugin",
  actions: {
    /** Plugin health plus the server's knowledge folder status (the latter only when it can be read). */
    health: {
      action: "health",
      inputSchema: z.object({ action: z.literal("health") }),
      responseSchema: HealthResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: false,
      safeForRetry: true,
      pluginMethods: ["getCivil3DHealth"],
      execute: async () => {
        const health = await withApplicationConnection(
          async (appClient) => await appClient.sendCommand("getCivil3DHealth", {}),
        );
        // A session that didn't accept this server's key answers only who it is (SessionAccess.LimitedHealth).
        if (health && typeof health === "object" && (health as { authorized?: unknown }).authorized === false) {
          throw Object.assign(new Error(String((health as { note?: unknown }).note ??
            "This Civil 3D session didn't accept the session key; turn the AI connection off and on in Civil 3D.")),
            { code: "CIVIL3D.AUTH_REQUIRED" });
        }
        let knowledge: ReturnType<typeof knowledgeStatus> | undefined;
        try {
          knowledge = knowledgeStatus();
        } catch {
          // The health check never fails on the knowledge folders.
        }
        if (!health || typeof health !== "object") return health;
        const versionWarning = pluginVersionWarning((health as { pluginVersion?: unknown }).pluginVersion);
        return { ...health, serverVersion: APP_VERSION, ...(versionWarning ? { versionWarning } : {}), ...(knowledge ? { knowledge } : {}) };
      },
    },
  },
  exposures: [
    {
      toolName: "civil3d_health",
      displayName: "Civil 3D Health",
      description: "Reports the status of the Civil 3D connection and plugin, and where the knowledge folders are.",
      inputShape: {},
      supportedActions: ["health"],
      resolveAction: () => ({ action: "health", args: { action: "health" } }),
    },
  ],
};
