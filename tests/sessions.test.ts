// Guards the session key and multi-session connection (src/utils/sessionRegistry.ts, ConnectionManager.ts,
// SocketClient.ts, civil3d_session in sessionDomain.ts, and the plugin's SessionAccess.cs / PluginRuntime.cs as source
// text). Session files are written into a temporary folder of this test (CIVIL3D_SESSIONS_DIR); no Civil 3D.

import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createServer, type AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { chooseSession, listSessions, resetChosenSession, resolveTarget } from "../src/utils/sessionRegistry.js";
import { withApplicationConnection } from "../src/utils/ConnectionManager.js";
import { SESSION_DOMAIN_DEFINITION } from "../src/tools/domains/sessionDomain.js";

const PLUGIN_FOLDER = join(import.meta.dirname, "..", "Civil3D-MCP-Plugin");
const plugin = (file: string) => readFileSync(join(PLUGIN_FOLDER, file), "utf8");
const key = (digit: string) => digit.repeat(64);

let folder: string;

function writeSession(sessionNumber: number, port: number, processId = process.pid, sessionKey = key(String(sessionNumber))) {
  writeFileSync(join(folder, `${processId}${sessionNumber > 1 ? sessionNumber : ""}.json`), JSON.stringify({
    protocol: 1, sessionNumber, host: "127.0.0.1", port, processId, key: sessionKey, keyRequired: true,
  }));
}

beforeEach(() => {
  folder = mkdtempSync(join(tmpdir(), "civil3d-sessions-"));
  vi.stubEnv("CIVIL3D_SESSIONS_DIR", folder);
  vi.stubEnv("CIVIL3D_PORT", "");
  delete process.env.CIVIL3D_PORT;
  resetChosenSession();
});

afterEach(() => {
  vi.unstubAllEnvs();
  resetChosenSession();
  rmSync(folder, { recursive: true, force: true });
});

describe("finding Civil 3D sessions", () => {
  it("falls back to 8080 without a key when no session file exists (older plugin)", () => {
    const target = resolveTarget();
    expect(target.port).toBe(8080);
    expect(target.key).toBeUndefined();
  });

  it("uses the only running session, with its key", () => {
    writeSession(1, 8080);
    expect(resolveTarget()).toEqual({ host: "127.0.0.1", port: 8080, key: key("1"), sessionNumber: 1 });
  });

  it("skips a session file whose process is gone, or whose key is malformed", () => {
    writeSession(1, 8080, 999_999_9);
    writeFileSync(join(folder, "123.json"), JSON.stringify({ sessionNumber: 3, port: 8082, processId: process.pid, key: "short" }));
    expect(listSessions()).toEqual([]);
  });

  it("refuses, sending nothing, when several sessions run and none was chosen", () => {
    writeSession(1, 8080);
    writeSession(2, 8081);
    expect(() => resolveTarget()).toThrow(/sessions 1, 2/);
    try { resolveTarget(); } catch (error) { expect(error).toMatchObject({ code: "CIVIL3D.SESSION_REQUIRED", outcome: "not_started" }); }
  });

  it("uses the chosen session, and says so when it has closed", () => {
    writeSession(1, 8080);
    writeSession(2, 8081, process.ppid);
    chooseSession(2);
    expect(resolveTarget()).toMatchObject({ port: 8081, key: key("2") });
    rmSync(join(folder, `${process.ppid}2.json`));
    expect(() => resolveTarget()).toThrow(/session 2 has closed/);
  });

  it("never moves on to another window that took the chosen number", async () => {
    writeSession(2, 8081, process.ppid);
    chooseSession(2);
    rmSync(join(folder, `${process.ppid}2.json`));
    writeSession(2, 8081, process.pid, key("9"));
    expect(() => resolveTarget()).toThrow(/session 2 running now is a different Civil 3D window/);
    try { resolveTarget(); } catch (error) { expect(error).toMatchObject({ code: "CIVIL3D.UNAVAILABLE", outcome: "not_started" }); }
    const list = await SESSION_DOMAIN_DEFINITION.actions.session_list.execute({ action: "session_list" }) as { inUse: number | null; note: string; sessions: { chosen: boolean }[] };
    expect(list.inUse).toBeNull();
    expect(list.note).toMatch(/another window/);
    expect(list.sessions[0].chosen).toBe(false);
    chooseSession(2);
    expect(resolveTarget()).toMatchObject({ key: key("9") });
  });

  it("follows the chosen window when its connection restarts under another number", () => {
    writeSession(2, 8081, process.ppid);
    chooseSession(2);
    rmSync(join(folder, `${process.ppid}2.json`));
    writeSession(1, 8080, process.ppid, key("5"));
    expect(resolveTarget()).toMatchObject({ port: 8080, key: key("5"), sessionNumber: 1 });
  });

  it("lets CIVIL3D_PORT force a port and still sends that session's key", () => {
    writeSession(1, 8080);
    writeSession(2, 8081);
    vi.stubEnv("CIVIL3D_PORT", "8081");
    expect(resolveTarget()).toMatchObject({ port: 8081, key: key("2") });
  });
});

describe("civil3d_session", () => {
  it("lists sessions without their keys and pins one", async () => {
    writeSession(1, 8080);
    writeSession(2, 8081);
    const list = await SESSION_DOMAIN_DEFINITION.actions.session_list.execute({ action: "session_list" }) as { sessions: object[]; note: string };
    expect(JSON.stringify(list)).not.toContain(key("1"));
    expect(list.sessions).toHaveLength(2);
    expect(list.note).toMatch(/ask the user/);
    const used = await SESSION_DOMAIN_DEFINITION.actions.session_use.execute({ action: "session_use", sessionNumber: 2 }) as { using: { port: number } };
    expect(used.using.port).toBe(8081);
    await expect(SESSION_DOMAIN_DEFINITION.actions.session_use.execute({ action: "session_use", sessionNumber: 7 })).rejects.toThrow(/isn't running/);
  });

  it("is a read and a manage action that need no approval", () => {
    expect(SESSION_DOMAIN_DEFINITION.actions.session_list.capabilities).toEqual(["query", "inspect"]);
    expect(SESSION_DOMAIN_DEFINITION.actions.session_use.safeForRetry).toBe(true);
  });
});

describe("the key travels with every request", () => {
  it("sends the session's key as the envelope's auth member", async () => {
    const received: Record<string, unknown>[] = [];
    const server = createServer((socket) => {
      socket.on("data", (chunk) => {
        const request = JSON.parse(chunk.toString("utf8"));
        received.push(request);
        socket.end(JSON.stringify({ jsonrpc: "2.0", id: request.id, result: { ok: true } }));
      });
    });
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    const port = (server.address() as AddressInfo).port;
    try {
      mkdirSync(folder, { recursive: true });
      writeSession(1, port);
      vi.stubEnv("CIVIL3D_HOST", "127.0.0.1");
      await withApplicationConnection((client) => client.sendCommand("getCivil3DHealth", {}));
      expect(received[0]).toMatchObject({ method: "getCivil3DHealth", auth: key("1") });
    } finally {
      server.close();
    }
  });
});

describe("the plugin checks the key", () => {
  it("refuses every request without the key before dispatch, except a limited health answer", () => {
    const runtime = plugin("PluginRuntime.cs");
    const check = runtime.indexOf("if (!SessionAccess.IsAuthorized(request))");
    expect(check).toBeGreaterThan(0);
    expect(check).toBeLessThan(runtime.indexOf("CommandDispatcher.DispatchAsync(method, parameters"));
    expect(runtime).toContain("SessionAccess.LimitedHealth()");
  });

  it("makes a random key, compares in constant time and writes the file through FileBoundary", () => {
    const access = plugin("SessionAccess.cs");
    expect(access).toContain("RandomNumberGenerator.GetBytes(32)");
    expect(access).toContain("CryptographicOperations.FixedTimeEquals");
    expect(access).toContain("FileBoundary.WriteFileWithinDirectoryAtomic(SessionsDirectory");
    expect(access).toContain("Environment.SpecialFolder.LocalApplicationData");
  });

  it("takes the first free port of 8080-8089 and numbers the session from it", () => {
    const runtime = plugin("PluginRuntime.cs");
    expect(runtime).toContain("Enumerable.Range(BasePort, MaxSessions)");
    expect(runtime).toContain("SessionAccess.Open(port, port - BasePort + 1);");
  });
});

describe("the optional password", () => {
  async function fakePlugin(answer: (request: Record<string, unknown>) => unknown) {
    const received: Record<string, unknown>[] = [];
    const server = createServer((socket) => {
      socket.on("data", (chunk) => {
        const request = JSON.parse(chunk.toString("utf8"));
        received.push(request);
        socket.end(JSON.stringify({ jsonrpc: "2.0", id: request.id, ...(answer(request) as object) }));
      });
    });
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    vi.stubEnv("CIVIL3D_HOST", "127.0.0.1");
    writeSession(1, (server.address() as AddressInfo).port);
    return { received, close: () => server.close() };
  }

  it("unlocks once, keeps the grant out of the answer and sends it with every later request", async () => {
    const plugin = await fakePlugin((request) => request.method === "unlockSession"
      ? { result: { unlocked: true, grant: "g".repeat(64) } }
      : { result: { ok: true } });
    try {
      const unlocked = await SESSION_DOMAIN_DEFINITION.actions.session_unlock.execute({ action: "session_unlock", password: "secret-1" });
      expect(JSON.stringify(unlocked)).not.toContain("g".repeat(64));
      expect(JSON.stringify(unlocked)).not.toContain("secret-1");
      await withApplicationConnection((client) => client.sendCommand("getDrawingInfo", {}));
      expect(plugin.received[0]).toMatchObject({ method: "unlockSession", params: { password: "secret-1" }, auth: key("1") });
      expect(plugin.received[1]).toMatchObject({ method: "getDrawingInfo", auth: key("1"), grant: "g".repeat(64) });
    } finally {
      plugin.close();
    }
  });

  it("drops the grant when the session asks for the password again", async () => {
    let refuse = false;
    const plugin = await fakePlugin((request) => request.method === "unlockSession"
      ? { result: { unlocked: true, grant: "h".repeat(64) } }
      : refuse
        ? { error: { code: -32000, message: "password", data: { code: "CIVIL3D.PASSWORD_REQUIRED" } } }
        : { result: { ok: true } });
    try {
      await SESSION_DOMAIN_DEFINITION.actions.session_unlock.execute({ action: "session_unlock", password: "pw-1234" });
      refuse = true;
      await expect(withApplicationConnection((client) => client.sendCommand("getDrawingInfo", {}))).rejects.toMatchObject({ code: "CIVIL3D.PASSWORD_REQUIRED" });
      refuse = false;
      await withApplicationConnection((client) => client.sendCommand("getDrawingInfo", {}));
      expect(plugin.received.at(-1)).not.toHaveProperty("grant");
    } finally {
      plugin.close();
    }
  });

  it("checks the password in the plugin: constant time, lockout, DPAPI, before dispatch", () => {
    const password = plugin("SessionPassword.cs");
    expect(password).toContain("CryptographicOperations.FixedTimeEquals");
    expect(password).toContain("DataProtectionScope.CurrentUser");
    expect(password).toContain("private const int MaxFailures = 5;");
    expect(password).toContain("FileBoundary.WriteFileWithinDirectoryAtomic(Folder, FileName");
    const runtime = plugin("PluginRuntime.cs");
    const gate = runtime.indexOf("!SessionPassword.IsUnlocked(request)");
    expect(gate).toBeGreaterThan(runtime.indexOf("if (!SessionAccess.IsAuthorized(request))"));
    expect(gate).toBeLessThan(runtime.indexOf("CommandDispatcher.DispatchAsync(method, parameters"));
  });

  it("empties the ribbon's password box as soon as Enter sets it, and shows dots until Show", () => {
    const ribbon = plugin("McpRibbon.cs");
    expect(ribbon).toContain("if (box != null) box.TextValue = string.Empty;");
    expect(ribbon).toContain("_passwordShown ? password : new string('\\u2022'");
  });
});
