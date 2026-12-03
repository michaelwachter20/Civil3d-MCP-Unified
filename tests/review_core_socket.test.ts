// Review fixes in src/utils/SocketClient.ts: a script method with no limit of its own is waited on as long as the
// plugin may take (its default script limit plus the reply margin), and a timeout setting that isn't a positive number
// falls back to the default instead of becoming NaN (about 1 ms in setTimeout). No Civil 3D, no sockets.

import { afterEach, describe, expect, it, vi } from "vitest";

afterEach(() => {
  vi.unstubAllEnvs();
  vi.resetModules();
});

/** A fresh SocketClient module, so its module-level settings read the stubbed environment. */
async function loadSocketClient() {
  vi.resetModules();
  return await import("../src/utils/SocketClient.js");
}

describe("script waits", () => {
  it("waits the plugin's default script limit plus the margin for a script with no limit", async () => {
    vi.stubEnv("CIVIL3D_COMMAND_TIMEOUT", "120000");
    vi.stubEnv("CIVIL3D_SCRIPT_TIMEOUT_SECONDS", "");
    vi.stubEnv("CIVIL3D_IDLE_WAIT_SECONDS", "");
    const { commandTimeoutMs, SCRIPT_REPLY_MARGIN_MS } = await loadSocketClient();
    for (const method of ["executeCode", "queryCode", "scriptRun"]) {
      expect(commandTimeoutMs(method, {})).toBe(110_000 + SCRIPT_REPLY_MARGIN_MS);
    }
    expect(commandTimeoutMs("listAlignments", {})).toBe(120_000);
  });

  it("follows CIVIL3D_SCRIPT_TIMEOUT_SECONDS and a longer idle wait", async () => {
    vi.stubEnv("CIVIL3D_COMMAND_TIMEOUT", "120000");
    vi.stubEnv("CIVIL3D_SCRIPT_TIMEOUT_SECONDS", "300");
    vi.stubEnv("CIVIL3D_IDLE_WAIT_SECONDS", "90");
    const { commandTimeoutMs, SCRIPT_REPLY_MARGIN_MS } = await loadSocketClient();
    expect(commandTimeoutMs("executeCode", {})).toBe(300_000 + SCRIPT_REPLY_MARGIN_MS + 60_000);
    expect(commandTimeoutMs("executeCode", { timeoutSeconds: 600 })).toBe(600_000 + SCRIPT_REPLY_MARGIN_MS + 60_000);
  });

  it("ignores a script limit setting that isn't a positive number", async () => {
    vi.stubEnv("CIVIL3D_COMMAND_TIMEOUT", "120000");
    vi.stubEnv("CIVIL3D_SCRIPT_TIMEOUT_SECONDS", "soon");
    vi.stubEnv("CIVIL3D_IDLE_WAIT_SECONDS", "-5");
    const { commandTimeoutMs, SCRIPT_REPLY_MARGIN_MS } = await loadSocketClient();
    expect(commandTimeoutMs("scriptRun", {})).toBe(110_000 + SCRIPT_REPLY_MARGIN_MS);
  });
});

describe("CIVIL3D_COMMAND_TIMEOUT", () => {
  for (const bad of ["two minutes", "0", "-1", "NaN"]) {
    it(`falls back to two minutes for '${bad}'`, async () => {
      vi.stubEnv("CIVIL3D_COMMAND_TIMEOUT", bad);
      const { commandTimeoutMs } = await loadSocketClient();
      expect(commandTimeoutMs("listAlignments")).toBe(120_000);
    });
  }

  it("still takes a valid value", async () => {
    vi.stubEnv("CIVIL3D_COMMAND_TIMEOUT", "300000");
    const { commandTimeoutMs } = await loadSocketClient();
    expect(commandTimeoutMs("listAlignments")).toBe(300_000);
  });
});
