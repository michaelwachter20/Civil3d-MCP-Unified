import { join } from "node:path";
import { tmpdir } from "node:os";
import { defineConfig } from "vitest/config";

export default defineConfig({
  test: {
    include: ["tests/**/*.test.ts"],
    fileParallelism: false,
    env: {
      // Tests never find a real Civil 3D session (sessionRegistry.ts): an open Civil 3D on this PC writes its session
      // file into %LOCALAPPDATA%, and a test must not talk to the user's live drawing. Tests that need sessions point
      // this at a folder of their own.
      CIVIL3D_SESSIONS_DIR: join(tmpdir(), "civil3d-mcp-tests-no-sessions"),
    },
  },
});
