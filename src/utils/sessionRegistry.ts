/**
 * Which Civil 3D sessions this server can talk to, and which one it uses. Each Civil 3D window that turns the AI
 * connection on writes a session file (the plugin's SessionAccess.cs) into the Windows user's own profile,
 * %LOCALAPPDATA%\Civil3DMcpPlugin\sessions\<process id>.json, with its session number, port and a random key that every
 * request must carry. ConnectionManager.ts asks `resolveTarget` for the host, port and key of each call.
 *
 * Choosing: CIVIL3D_PORT forces one port (as before; the key is taken from the session on that port when there is
 * one). Otherwise a session chosen with civil3d_session action=use is used; with none chosen, the only running session
 * is used, and with several the call is refused (CIVIL3D.SESSION_REQUIRED, listing them) so the AI asks the user
 * which. With no session file at all the old default, 127.0.0.1:8080 without a key, is tried (an older plugin).
 * Reads files only; never writes. CIVIL3D_SESSIONS_DIR overrides the folder (tests).
 */
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { Civil3DRpcError } from "./SocketClient.js";
import { withOutcome } from "./callOutcome.js";

/** One running Civil 3D session, as its session file describes it. */
export interface Civil3DSession {
  sessionNumber: number;
  host: string;
  port: number;
  processId: number;
  key: string;
  startedAtUtc?: string;
  pluginVersion?: string;
  keyRequired?: boolean;
  passwordRequired?: boolean;
}

/** Where a call goes: host, port, the key to send (undefined for an older plugin without sessions), and the grant
 * from unlocking a session that has a password (civil3d_session action=unlock). */
export interface ConnectionTarget {
  host: string;
  port: number;
  key?: string;
  grant?: string;
  sessionNumber?: number;
}

let chosenSessionNumber: number | undefined;

/** Grants from unlocking password-protected sessions, by session key; in memory only, gone when the server stops. */
const grants = new Map<string, string>();

/** Keeps the grant a session gave after a right password, for every later call to that session. */
export function rememberGrant(sessionKey: string, grant: string): void {
  grants.set(sessionKey, grant);
}

/** Drops a session's grant (it answered CIVIL3D.PASSWORD_REQUIRED: the password changed or the connection restarted). */
export function forgetGrant(sessionKey: string | undefined): void {
  if (sessionKey) grants.delete(sessionKey);
}

/** Adds the stored grant of the target's session, if any. */
function withGrant(target: ConnectionTarget): ConnectionTarget {
  const grant = target.key ? grants.get(target.key) : undefined;
  return grant ? { ...target, grant } : target;
}

/** The folder of the session files (CIVIL3D_SESSIONS_DIR, else %LOCALAPPDATA%\Civil3DMcpPlugin\sessions). */
export function sessionsDirectory(): string {
  const configured = process.env.CIVIL3D_SESSIONS_DIR?.trim();
  if (configured) return configured;
  const localAppData = process.env.LOCALAPPDATA ?? join(process.env.USERPROFILE ?? "", "AppData", "Local");
  return join(localAppData, "Civil3DMcpPlugin", "sessions");
}

/** True when a process with this id is running (a session file a crashed Civil 3D left behind is skipped). */
function isRunning(processId: number): boolean {
  try {
    process.kill(processId, 0);
    return true;
  } catch (error) {
    // EPERM: it exists but belongs to someone else; still running.
    return (error as NodeJS.ErrnoException).code === "EPERM";
  }
}

/** The running sessions, by session number. Unreadable or malformed files are skipped. */
export function listSessions(): Civil3DSession[] {
  let names: string[];
  try {
    names = readdirSync(sessionsDirectory()).filter((name) => /^\d+\.json$/i.test(name));
  } catch {
    return [];
  }

  const sessions: Civil3DSession[] = [];
  for (const name of names) {
    try {
      const data = JSON.parse(readFileSync(join(sessionsDirectory(), name), "utf8")) as Record<string, unknown>;
      const session: Civil3DSession = {
        sessionNumber: Number(data.sessionNumber),
        host: typeof data.host === "string" ? data.host : "127.0.0.1",
        port: Number(data.port),
        processId: Number(data.processId),
        key: String(data.key ?? ""),
        startedAtUtc: typeof data.startedAtUtc === "string" ? data.startedAtUtc : undefined,
        pluginVersion: typeof data.pluginVersion === "string" ? data.pluginVersion : undefined,
        keyRequired: data.keyRequired !== false,
        passwordRequired: data.passwordRequired === true,
      };
      if (Number.isInteger(session.port) && session.port > 0 && Number.isInteger(session.processId)
        && /^[0-9a-f]{64}$/.test(session.key) && isRunning(session.processId)) {
        sessions.push(session);
      }
    } catch {
      // A file being written right now, or not one of ours.
    }
  }

  return sessions.sort((a, b) => a.sessionNumber - b.sessionNumber);
}

/** What the AI sees of a session: everything but the key. */
export function describeSession(session: Civil3DSession) {
  return {
    sessionNumber: session.sessionNumber,
    port: session.port,
    processId: session.processId,
    startedAtUtc: session.startedAtUtc,
    pluginVersion: session.pluginVersion,
    passwordRequired: session.passwordRequired ?? false,
    // Only meaningful while a password is set; a grant kept from before a Clear says nothing.
    unlocked: (session.passwordRequired ?? false) && grants.has(session.key),
    chosen: session.sessionNumber === chosenSessionNumber,
  };
}

/** Pins this server's calls to one session (civil3d_session action=use). CIVIL3D.OBJECT_NOT_FOUND when it isn't running. */
export function chooseSession(sessionNumber: number): Civil3DSession {
  const session = listSessions().find((candidate) => candidate.sessionNumber === sessionNumber);
  if (!session) {
    const running = listSessions().map((candidate) => candidate.sessionNumber);
    throw Object.assign(new Error(
      `Civil 3D session ${sessionNumber} isn't running. Running: ${running.length ? running.join(", ") : "none"}. ` +
      "The session number is on the Civil 3D MCP ribbon tab of each Civil 3D window."), { code: "CIVIL3D.OBJECT_NOT_FOUND" });
  }

  chosenSessionNumber = sessionNumber;
  return session;
}

/** The chosen session number, if any (tests and civil3d_session action=list). */
export function chosenSession(): number | undefined {
  return chosenSessionNumber;
}

/** Forgets the chosen session and every grant (tests). */
export function resetChosenSession(): void {
  chosenSessionNumber = undefined;
  grants.clear();
}

/**
 * Where the next call goes. Throws CIVIL3D.SESSION_REQUIRED (nothing sent) when several sessions run and none was
 * chosen, and CIVIL3D.UNAVAILABLE when the chosen one has closed.
 */
export function resolveTarget(): ConnectionTarget {
  return withGrant(resolveSessionTarget());
}

function resolveSessionTarget(): ConnectionTarget {
  const forcedPort = process.env.CIVIL3D_PORT ? parseInt(process.env.CIVIL3D_PORT, 10) : undefined;
  const host = process.env.CIVIL3D_HOST ?? "localhost";
  const sessions = listSessions();

  // A session the user chose (civil3d_session action=use) comes before a fixed CIVIL3D_PORT: the Claude Desktop
  // extension used to set CIVIL3D_PORT=8080 always, which pinned it to session 1 whatever the user picked.
  if (chosenSessionNumber === undefined && forcedPort !== undefined && Number.isInteger(forcedPort)) {
    const session = sessions.find((candidate) => candidate.port === forcedPort);
    return { host, port: forcedPort, key: session?.key, sessionNumber: session?.sessionNumber };
  }

  if (chosenSessionNumber !== undefined) {
    const session = sessions.find((candidate) => candidate.sessionNumber === chosenSessionNumber);
    if (!session) {
      throw withOutcome(new Civil3DRpcError(
        `The chosen Civil 3D session ${chosenSessionNumber} has closed or turned its AI connection off. ` +
        `Running sessions: ${sessions.map((candidate) => candidate.sessionNumber).join(", ") || "none"}. ` +
        "Ask the user which one to use (civil3d_session action=use).",
        "CIVIL3D.UNAVAILABLE", -32001), "not_started");
    }

    return { host: session.host, port: session.port, key: session.key, sessionNumber: session.sessionNumber };
  }

  if (sessions.length === 1) {
    const [session] = sessions;
    return { host: session.host, port: session.port, key: session.key, sessionNumber: session.sessionNumber };
  }

  if (sessions.length > 1) {
    throw withOutcome(new Civil3DRpcError(
      `${sessions.length} Civil 3D windows have the AI connection on (sessions ${sessions.map((s) => s.sessionNumber).join(", ")}). ` +
      "Ask the user which one to work in - the number is on the Civil 3D MCP ribbon tab - then call civil3d_session " +
      "action=use with that sessionNumber. Nothing was sent.",
      "CIVIL3D.SESSION_REQUIRED", -32002), "not_started");
  }

  // No session file: an older plugin (no keys), or the connection is off (the call then fails to connect).
  return { host, port: 8080 };
}
