// Review fixes in the local HTTP bridge (src/httpBridge.ts): settings that aren't numbers fall back to the defaults
// (a NaN body limit used to turn the limit off), a JSON null body or array parameters are the caller's mistake (400,
// not 500), the user's permission, pause, session and password refusals get their own statuses, and either valid
// credential (Bearer or X-MCP-Token) is accepted. The tool registry and orchestrator are mocked: no plugin.

import { afterEach, describe, expect, it, vi } from "vitest";
import type { AddressInfo } from "node:net";
import type { Server } from "node:http";

const { hasToolHandlerMock, executeRegisteredToolMock, listRegisteredToolNamesMock } = vi.hoisted(() => ({
  hasToolHandlerMock: vi.fn<(name: string) => boolean>(),
  executeRegisteredToolMock: vi.fn<(name: string, params: Record<string, unknown>) => Promise<unknown>>(),
  listRegisteredToolNamesMock: vi.fn<() => string[]>(() => []),
}));

vi.mock("../src/tools/toolHandlerRegistry.js", () => ({
  hasToolHandler: hasToolHandlerMock,
  executeRegisteredTool: executeRegisteredToolMock,
  listRegisteredToolNames: listRegisteredToolNamesMock,
}));

vi.mock("../src/tools/civil3d_orchestrate.js", () => ({
  executeToolCallViaOrchestrator: vi.fn(),
}));

import { resolveConfig, startHttpBridge, statusForDomainCode } from "../src/httpBridge.js";
import { Civil3DRpcError } from "../src/utils/SocketClient.js";

let server: Server | null = null;

afterEach(async () => {
  vi.unstubAllEnvs();
  hasToolHandlerMock.mockReset();
  executeRegisteredToolMock.mockReset();
  if (server) {
    const closing = server;
    server = null;
    await new Promise<void>((resolve) => closing.close(() => resolve()));
  }
});

/** Starts the bridge on a free loopback port and returns its base URL. */
async function launch(options: Parameters<typeof startHttpBridge>[0] = {}): Promise<string> {
  server = startHttpBridge({ port: 0, host: "127.0.0.1", ...options });
  await new Promise<void>((resolve, reject) => {
    server!.once("listening", () => resolve());
    server!.once("error", reject);
  });
  return `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
}

/** POSTs a raw body to /execute and returns the status and parsed answer. */
async function execute(baseUrl: string, body: string, headers: Record<string, string> = {}) {
  const response = await fetch(`${baseUrl}/execute`, { method: "POST", body, headers: { "Content-Type": "application/json", ...headers } });
  return { status: response.status, body: await response.json() as { error?: { code: string } } };
}

describe("settings from the environment", () => {
  it("keeps the default body limit and port when the values aren't numbers", () => {
    vi.stubEnv("MCP_HTTP_MAX_BODY_BYTES", "1MB");
    vi.stubEnv("MCP_HTTP_PORT", "http");
    const config = resolveConfig({ host: "127.0.0.1" });
    expect(config.maxBodyBytes).toBe(1048576);
    expect(config.port).toBe(3000);
  });

  it("refuses a port out of range and takes a valid one", () => {
    vi.stubEnv("MCP_HTTP_PORT", "70000");
    expect(resolveConfig({ host: "127.0.0.1" }).port).toBe(3000);
    vi.stubEnv("MCP_HTTP_PORT", "3100");
    vi.stubEnv("MCP_HTTP_MAX_BODY_BYTES", "2048");
    const config = resolveConfig({ host: "127.0.0.1" });
    expect(config.port).toBe(3100);
    expect(config.maxBodyBytes).toBe(2048);
  });

  it("still enforces the body limit after a bad MCP_HTTP_MAX_BODY_BYTES", async () => {
    vi.stubEnv("MCP_HTTP_MAX_BODY_BYTES", "lots");
    const baseUrl = await launch();
    const result = await execute(baseUrl, JSON.stringify({ tool: "civil3d_health", parameters: { pad: "x".repeat(1_100_000) } }));
    expect(result.status).toBe(413);
    expect(executeRegisteredToolMock).not.toHaveBeenCalled();
  });
});

describe("POST /execute body checks", () => {
  it("answers 400 for a JSON null, array or scalar body", async () => {
    const baseUrl = await launch();
    for (const body of ["null", "[]", "42", "\"civil3d_health\""]) {
      const result = await execute(baseUrl, body);
      expect(result.status, body).toBe(400);
      expect(result.body.error?.code).toBe("CIVIL3D.INVALID_INPUT");
    }
  });

  it("answers 400 for parameters that aren't an object", async () => {
    hasToolHandlerMock.mockReturnValue(true);
    const baseUrl = await launch();
    for (const parameters of [["EG"], "EG", 5]) {
      const result = await execute(baseUrl, JSON.stringify({ tool: "civil3d_surface", parameters }));
      expect(result.status, JSON.stringify(parameters)).toBe(400);
    }
    expect(executeRegisteredToolMock).not.toHaveBeenCalled();
  });

  it("still takes missing or null parameters as none", async () => {
    hasToolHandlerMock.mockReturnValue(true);
    executeRegisteredToolMock.mockResolvedValue({ ok: true });
    const baseUrl = await launch();
    expect((await execute(baseUrl, JSON.stringify({ tool: "civil3d_health" }))).status).toBe(200);
    expect((await execute(baseUrl, JSON.stringify({ tool: "civil3d_health", parameters: null }))).status).toBe(200);
    expect(executeRegisteredToolMock).toHaveBeenLastCalledWith("civil3d_health", {});
  });
});

describe("statuses for the user's refusals", () => {
  it("maps permission, pause, session and password codes", () => {
    expect(statusForDomainCode("CIVIL3D.PERMISSION_DENIED")).toBe(403);
    expect(statusForDomainCode("CIVIL3D.PAUSED")).toBe(423);
    expect(statusForDomainCode("CIVIL3D.SESSION_REQUIRED")).toBe(409);
    for (const code of ["CIVIL3D.PASSWORD_REQUIRED", "CIVIL3D.PASSWORD_WRONG", "CIVIL3D.PASSWORD_LOCKED"]) {
      expect(statusForDomainCode(code)).toBe(401);
    }
    expect(statusForDomainCode("CIVIL3D.SOMETHING_NEW")).toBe(500);
  });

  it("answers a tool's PERMISSION_DENIED with 403", async () => {
    hasToolHandlerMock.mockReturnValue(true);
    executeRegisteredToolMock.mockRejectedValue(new Civil3DRpcError("Read only.", "CIVIL3D.PERMISSION_DENIED", -32003));
    const baseUrl = await launch();
    const result = await execute(baseUrl, JSON.stringify({ tool: "civil3d_surface", parameters: { action: "create", name: "EG" } }));
    expect(result.status).toBe(403);
    expect(result.body.error?.code).toBe("CIVIL3D.PERMISSION_DENIED");
  });
});

describe("token headers", () => {
  it("accepts the right X-MCP-Token next to an unrelated Bearer header, and still refuses wrong tokens", async () => {
    hasToolHandlerMock.mockReturnValue(true);
    executeRegisteredToolMock.mockResolvedValue({ ok: true });
    const baseUrl = await launch({ authToken: "test-token-123" });
    const body = JSON.stringify({ tool: "civil3d_health" });
    expect((await execute(baseUrl, body, { Authorization: "Bearer other", "X-MCP-Token": "test-token-123" })).status).toBe(200);
    expect((await execute(baseUrl, body, { Authorization: "Bearer test-token-123", "X-MCP-Token": "wrong" })).status).toBe(200);
    expect((await execute(baseUrl, body, { Authorization: "Bearer other", "X-MCP-Token": "wrong" })).status).toBe(401);
    expect((await execute(baseUrl, body, { Authorization: "Bearer other" })).status).toBe(401);
    expect((await execute(baseUrl, body)).status).toBe(401);
  });
});
