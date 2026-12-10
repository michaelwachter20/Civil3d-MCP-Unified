// Live-test guard: stops a live test when the plugin running in Civil 3D isn't the one built from this source, so a
// test can't "confirm" a fix on an old install (review of lianzheduohuanxi/acad-mcp-loop, 2026-12-10; it happened
// here too when an install missed a file). Compares civil3d_health's pluginFile.sha256 (the loaded DLL) with the DLL
// in Civil3D-MCP-Plugin/bin/Release/net10.0-windows, and says when that build is older than the newest plugin source
// file. Imported by the four live scripts (verify-live-plugin, live-host-smoke, live-mcp-client-smoke,
// live-fixture-check). Read-only. CIVIL3D_LIVE_ALLOW_OTHER_PLUGIN=1 runs anyway (on purpose against another build).
import { createHash } from "node:crypto";
import { readdir, readFile, stat } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";

const repositoryRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const pluginRoot = path.join(repositoryRoot, "Civil3D-MCP-Plugin");
const builtDll = path.join(pluginRoot, "bin", "Release", "net10.0-windows", "Civil3DMcpPlugin.dll");

/** The newest write time of the plugin's source files (.cs/.csproj/.props/.targets), skipping bin/ and obj/. */
async function newestSourceTime(dir = pluginRoot) {
  let newest = 0;
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      if (!["bin", "obj"].includes(entry.name.toLowerCase())) newest = Math.max(newest, await newestSourceTime(full));
    } else if (/\.(cs|csproj|props|targets)$/i.test(entry.name)) {
      newest = Math.max(newest, (await stat(full)).mtimeMs);
    }
  }
  return newest;
}

/**
 * Why the running plugin isn't this source's build, or undefined when it is: `health` is getCivil3DHealth's answer.
 * Exported for the tests; requireCurrentPlugin throws with this text.
 */
export async function pluginMismatch(health) {
  const running = health?.pluginFile?.sha256;
  if (!running) {
    return "Civil 3D's plugin doesn't say which build it is (no pluginFile in health): it is older than this source. Install the plugin built from this source (close Civil 3D first).";
  }
  let built;
  try {
    built = createHash("sha256").update(await readFile(builtDll)).digest("hex");
  } catch {
    return `No plugin built from this source at ${builtDll}: run dotnet build -c Release on Civil3D-MCP-Plugin first.`;
  }
  if ((await stat(builtDll)).mtimeMs < await newestSourceTime()) {
    return "The plugin build in bin/Release is older than its source: build it again, install it, then run the live test.";
  }
  if (running !== built) {
    return "The plugin running in Civil 3D isn't the one built from this source: install bin/Release into the plugin bundle (close Civil 3D first), then run the live test again.";
  }
  return undefined;
}

/**
 * Throws when the plugin in Civil 3D isn't this source's build, unless CIVIL3D_LIVE_ALLOW_OTHER_PLUGIN=1. `readHealth`
 * returns getCivil3DHealth's answer (each script reads it its own way: socket, MCP client or HTTP bridge).
 */
export async function requireCurrentPlugin(readHealth) {
  if (process.env.CIVIL3D_LIVE_ALLOW_OTHER_PLUGIN === "1") return;
  const problem = await pluginMismatch(await readHealth());
  if (problem) throw new Error(`${problem} (Set CIVIL3D_LIVE_ALLOW_OTHER_PLUGIN=1 to run against another build on purpose.)`);
}
