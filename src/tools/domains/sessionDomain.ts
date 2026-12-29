// Session domain: the `civil3d_session` tool, listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts) as its own
// definition under the "plugin" domain, so compact mode shows it next to civil3d_health. Each Civil 3D window that turns
// the AI connection on is a numbered session with its own port and key (the plugin's SessionAccess.cs writes a session
// file; src/utils/sessionRegistry.ts reads them). list shows the running sessions; use pins this server's calls to one,
// which is how the AI works in the window the user names when several are on. Neither changes a drawing, so neither
// needs approval; the keys are never shown.
import { z } from "zod";
import type { DomainToolDefinition } from "../domainRuntime.js";
import { chooseSession, chosenSession, describeSession, listSessions, rememberGrant, resolveTarget, sessionsDirectory } from "../../utils/sessionRegistry.js";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";

const GenericResponseSchema = z.object({}).passthrough();
const ListArgs = z.object({ action: z.literal("session_list") });
const UseArgs = z.object({ action: z.literal("session_use"), sessionNumber: z.number().int().min(1).max(100) });
const UnlockArgs = z.object({ action: z.literal("session_unlock"), password: z.string().min(1).max(128) });

export const SESSION_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "plugin",
  actions: {
    session_list: {
      action: "session_list", inputSchema: ListArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query", "inspect"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async () => {
        const sessions = listSessions();
        const chosen = chosenSession();
        return {
          sessions: sessions.map(describeSession),
          chosenSessionNumber: chosen?.sessionNumber ?? null,
          inUse: chosen ? (chosen.closed ? null : chosen.sessionNumber) : sessions.length === 1 ? sessions[0].sessionNumber : null,
          sessionsFolder: sessionsDirectory(),
          note: sessions.length === 0
            ? "No Civil 3D window has the AI connection on. Ask the user to turn it on (Civil 3D MCP ribbon tab, or C3DMCPSTART)."
            : chosen?.closed
              ? `The Civil 3D window chosen as session ${chosen.sessionNumber} has closed or turned its AI connection off; a session with that number now is another window. Ask the user which one to use, then action=use.`
            : sessions.length > 1 && chosen === undefined
              ? "Several Civil 3D windows have the AI connection on: ask the user which session number to work in (it's on the Civil 3D MCP ribbon tab), then action=use."
              : null,
        };
      },
    },
    session_use: {
      action: "session_use", inputSchema: UseArgs, responseSchema: GenericResponseSchema,
      capabilities: ["manage"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => ({ using: describeSession(chooseSession(args.sessionNumber as number)) }),
    },
    // unlock (unlockSession, SessionPassword.cs): proves the password the user set on the ribbon and keeps the grant
    // the session answers, in this server's memory only; the password itself is neither kept nor shown.
    session_unlock: {
      action: "session_unlock", inputSchema: UnlockArgs, responseSchema: GenericResponseSchema,
      capabilities: ["manage"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["unlockSession"],
      execute: async (args) => {
        const target = resolveTarget();
        const answer = await withApplicationConnection((client) => client.sendCommand("unlockSession", { password: args.password }));
        const grant = answer && typeof answer === "object" ? (answer as { grant?: unknown }).grant : undefined;
        if (!target.key || typeof grant !== "string") {
          throw Object.assign(new Error("The session didn't answer a grant; turn the AI connection off and on in Civil 3D and try again."),
            { code: "CIVIL3D.API_ERROR" });
        }

        rememberGrant(target.key, grant);
        return { unlocked: true, sessionNumber: target.sessionNumber ?? null, note: "Unlocked for this chat's server until Civil 3D turns the connection off or the password changes. Don't write the password anywhere." };
      },
    },
  },
  exposures: [
    {
      toolName: "civil3d_session",
      displayName: "Civil 3D Session",
      description:
        "Chooses which Civil 3D window to work in. Every Civil 3D window that turns the AI connection on is a numbered " +
        "session (shown on its Civil 3D MCP ribbon tab: 'Session 2 - port 8081'). action=list shows the running sessions " +
        "and which one is in use; action=use (sessionNumber) makes every later call go to that window, until it closes " +
        "(then ask the user again, even when another window has its number). With one session " +
        "it's used automatically; with several, calls are refused until the user says which, so ask them. When a session " +
        "has a password (set by the user on its ribbon tab; calls then answer CIVIL3D.PASSWORD_REQUIRED), ask the user " +
        "for it and call action=unlock (password) once; never write the password into notes, skills, files or other tools. " +
        "Changes nothing in any drawing.",
      inputShape: {
        action: z.enum(["list", "use", "unlock"]),
        sessionNumber: z.number().int().min(1).max(100).optional().describe("action=use: the session number from the ribbon."),
        password: z.string().min(1).max(128).optional().describe("action=unlock: the password the user gave you for this session."),
      },
      supportedActions: ["session_list", "session_use", "session_unlock"],
      // The names a caller sends, for the catalog and civil3d_orchestrate (2026-12-10, from the server audit: the
      // catalog's session_list was sent as session_session_list).
      operations: ["list", "use", "unlock"],
      resolveAction: (rawArgs) => {
        const action = `session_${String(rawArgs.action ?? "")}`;
        return { action, args: { ...rawArgs, action } };
      },
    },
  ],
};
