import { join } from "node:path";
import { tmpdir } from "node:os";
import { defineConfig } from "vitest/config";

export default defineConfig({
  test: {
    include: ["tests/**/*.test.ts"],
    fileParallelism: false,
    // GitHub's Windows runners are slow now and then: a 173 ms test passed CI twice and then ran past the default 5 s
    // in the Release run of the same commit (v3.0.1, 2026-12-04). On CI (GitHub sets CI=true) a test gets 30 s; here
    // it keeps 5 s, so a test that really got slow still shows.
    testTimeout: process.env.CI ? 30_000 : 5_000,
    env: {
      // Tests never find a real Civil 3D session (sessionRegistry.ts): an open Civil 3D on this PC writes its session
      // file into %LOCALAPPDATA%, and a test must not talk to the user's live drawing. Tests that need sessions point
      // this at a folder of their own.
      CIVIL3D_SESSIONS_DIR: join(tmpdir(), "civil3d-mcp-tests-no-sessions"),
    },
  },
});
