// Live known-answer check: builds a small test drawing whose right answers are worked out by hand, through the MCP
// tools themselves (a real MCP client over stdio, every write through civil3d_request_approval as a client would),
// then checks each answer against those numbers. It proves the tools are right, not only that they ran.
//
//   CIVIL3D_LIVE_SMOKE_CONFIRM=DISPOSABLE_DRAWING npm run test:live-fixture
//
// What it builds, in a NEW untitled drawing (never saved; close it without saving afterwards):
//   FX-EG   TIN plane z = 100 + 0.02x + 0.01y over a 10-unit grid on [0,100]^2 (121 points, area 10000, z 100..103)
//   FX-FG   TIN plane z = 101 over the same grid
//   FX-CL   straight alignment (0,50) -> (100,50), length 100; its EG profile from FX-EG
// and checks: surface statistics; elevations at known points (and a point off the surface); cut/fill between the two
// planes (d = FG - EG = 1 - 0.02x - 0.01y: fill 833.333, cut 5833.333 exactly, so within 0.5%); the as-built check
// (shots 0.05 above FX-FG: mean 0.05, RMSE 0.05, standard deviation 0; a shot off the surface makes "all within
// tolerance" unknown); alignment length and station -> point; profile elevation; that writes come back verified;
// approval refusals (a replayed token, changed arguments); ignored arguments; the drawing audit; a cropped picture;
// the pressure parts lists. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0, Fixture.cs + verify_live.py),
// written for this server and its tools.
//
// Safety: refuses to start unless CIVIL3D_LIVE_SMOKE_CONFIRM=DISPOSABLE_DRAWING, works only in the new drawing it
// opens, and saves nothing. Needs Civil 3D 2027 open with the AI connection on (permission level Edit or higher) and
// a person at the machine; automated sessions must not run it. CIVIL3D_LIVE_FIXTURE_REPORT=<path.json> also writes
// the results to a file.
import { writeFileSync } from "node:fs";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { withApplicationConnection as connectForGuard } from "../build/utils/ConnectionManager.js";
import { requireCurrentPlugin } from "./live-plugin-guard.mjs";

// Stop first when the plugin in Civil 3D isn't the one built from this source (scripts/live-plugin-guard.mjs).
await requireCurrentPlugin(() => connectForGuard(async (client) => client.sendCommand("getCivil3DHealth", {})));

if (process.env.CIVIL3D_LIVE_SMOKE_CONFIRM !== "DISPOSABLE_DRAWING") {
  throw new Error("Refusing to change Civil 3D. Set CIVIL3D_LIVE_SMOKE_CONFIRM=DISPOSABLE_DRAWING (it opens and fills a new drawing).");
}

const transport = new StdioClientTransport({
  command: process.execPath,
  args: ["./build/index.js"],
  cwd: process.cwd(),
  // Every tool listed directly (search mode hides most of them behind civil3d_tools_call).
  env: { ...process.env, CIVIL3D_TOOL_MODE: "" },
  stderr: "pipe",
});
const client = new Client({ name: "civil3d-live-fixture", version: "1.0.0" });
const results = [];

/** Records one check and prints PASS/FAIL. */
function check(name, ok, detail) {
  results.push({ name, pass: Boolean(ok), detail: ok ? undefined : detail });
  console.log(`${ok ? "PASS" : "FAIL"} ${name}${ok ? "" : `  -> ${JSON.stringify(detail)?.slice(0, 400)}`}`);
  return Boolean(ok);
}

const near = (a, b, tolerance) => typeof a === "number" && Math.abs(a - b) <= tolerance;

/** The answer's text parsed as JSON, or the text. */
function body(result) {
  const text = result?.content?.find((item) => item.type === "text")?.text ?? "";
  try {
    return JSON.parse(text);
  } catch {
    return text;
  }
}

/** A tool call; returns { ok, data } where data is the action's result (or the error text). */
async function call(name, args) {
  const result = await client.callTool({ name, arguments: args }, undefined, { timeout: 180_000 });
  const parsed = body(result);
  const data = result.structuredContent?.result ?? parsed?.result ?? parsed;
  return { ok: !result.isError, data, raw: parsed };
}

/** Gets a single-use approval for exactly these arguments, then makes the call with it. Returns the call and token. */
async function approved(name, args) {
  const grant = await call("civil3d_request_approval", { toolName: name, action: args.action, parameters: args });
  const token = grant.raw?.approvalToken ?? grant.data?.approvalToken;
  if (!token) throw new Error(`No approval for ${name} ${args.action}: ${JSON.stringify(grant.raw)}`);
  return { ...(await call(name, { ...args, approvalToken: token })), token };
}

const egZ = (x, y) => 100 + 0.02 * x + 0.01 * y;
const grid = (z) => {
  const points = [];
  for (let x = 0; x <= 100; x += 10) for (let y = 0; y <= 100; y += 10) points.push({ x, y, z: z(x, y) });
  return points;
};

try {
  await client.connect(transport);

  const health = await call("civil3d_health", {});
  check("health answers", health.ok, health.data);

  const opened = await approved("civil3d_drawing", { action: "new" });
  if (!check("a new drawing is opened for the fixture", opened.ok, opened.data)) throw new Error("No fixture drawing.");

  const audit0 = await call("civil3d_qc", { action: "audit_drawing" });
  check("audit of the empty drawing finds no problems", audit0.ok && audit0.data?.problemCount === 0, audit0.data);

  // ---- surfaces with known answers ----
  for (const [name, z] of [["FX-EG", egZ], ["FX-FG", () => 101]]) {
    const created = await approved("civil3d_surface", { action: "create", name });
    check(`${name} created and verified`, created.ok && created.data?.verified?.status === "match", created.data);
    const added = await approved("civil3d_surface", { action: "add_points", name, points: grid(z) });
    check(`${name}: 121 points added and verified`, added.ok && added.data?.pointsAdded === 121 && added.data?.verified?.status === "match", added.data);
  }

  const stats = await call("civil3d_surface", { action: "get_statistics", name: "FX-EG" });
  check("FX-EG statistics: 121 points, area 10000, z 100..103",
    stats.ok && stats.data?.numberOfPoints === 121 && near(stats.data?.area2d, 10000, 1e-6)
      && near(stats.data?.minimumElevation, 100, 1e-6) && near(stats.data?.maximumElevation, 103, 1e-6), stats.data);

  const at = await call("civil3d_surface", { action: "get_elevation", name: "FX-EG", x: 37, y: 61 });
  check("FX-EG elevation at (37, 61) is 101.35", at.ok && near(at.data?.elevation, egZ(37, 61), 1e-6), at.data);

  const off = await call("civil3d_surface", { action: "get_elevation", name: "FX-EG", x: 150, y: 50 });
  check("an elevation off the surface is refused or null, never a number", !off.ok || off.data?.elevation == null, off.data);

  const volume = await call("civil3d_surface", { action: "compute_volume", baseSurface: "FX-EG", comparisonSurface: "FX-FG" });
  check("cut/fill between the planes: fill 833.333, cut 5833.333 (0.5%)",
    volume.ok && near(volume.data?.fillVolume, 2500 / 3, 2500 / 3 * 0.005) && near(volume.data?.cutVolume, 17500 / 3, 17500 / 3 * 0.005), volume.data);

  // ---- as-built check ----
  const shots = [10, 30, 50, 70, 90].map((x) => ({ x, y: x, z: 101.05 }));
  const deviation = await call("civil3d_surface", { action: "deviation_check", designSurface: "FX-FG", points: shots, tolerance: 0.1 });
  check("as-built: shots 0.05 above design give mean 0.05, RMSE 0.05, std 0, all within",
    deviation.ok && near(deviation.data?.mean, 0.05, 1e-9) && near(deviation.data?.rmse, 0.05, 1e-9)
      && near(deviation.data?.standardDeviation, 0, 1e-9) && deviation.data?.allWithinTolerance === true, deviation.data);
  const withOff = await call("civil3d_surface", { action: "deviation_check", designSurface: "FX-FG", points: [...shots, { x: 150, y: 50, z: 101 }], tolerance: 0.1 });
  check("as-built: a shot off the design leaves 'all within tolerance' unknown",
    withOff.ok && withOff.data?.missing === 1 && withOff.data?.allWithinTolerance === null, withOff.data);

  // ---- alignment and profile ----
  const alignment = await approved("civil3d_alignment", { action: "create", name: "FX-CL", points: [{ x: 0, y: 50 }, { x: 100, y: 50 }] });
  check("FX-CL created and verified (name, geometry, layer, style)", alignment.ok && alignment.data?.verified?.status === "match", alignment.data);
  const alignmentGet = await call("civil3d_alignment", { action: "get", name: "FX-CL" });
  check("FX-CL is 100 long", alignmentGet.ok && near(alignmentGet.data?.length, 100, 1e-6), alignmentGet.data);
  const point = await call("civil3d_alignment", { action: "station_to_point", name: "FX-CL", station: 25 });
  check("station 25 of FX-CL is (25, 50)", point.ok && near(point.data?.x, 25, 1e-6) && near(point.data?.y, 50, 1e-6), point.data);

  const profile = await approved("civil3d_profile", { action: "create_from_surface", alignmentName: "FX-CL", profileName: "FX-CL EG", surfaceName: "FX-EG" });
  check("EG profile created", profile.ok, profile.data);
  const profileZ = await call("civil3d_profile", { action: "get_elevation", alignmentName: "FX-CL", profileName: "FX-CL EG", station: 50 });
  check("EG profile at station 50 is 101.5", profileZ.ok && near(profileZ.data?.elevation, egZ(50, 50), 1e-6), profileZ.data);

  // ---- safety behaviour ----
  const reuse = await call("civil3d_alignment", { action: "create", name: "FX-CL", points: [{ x: 0, y: 50 }, { x: 100, y: 50 }], approvalToken: alignment.token });
  check("a used approval is refused as already used", !reuse.ok && /already used/i.test(JSON.stringify(reuse.raw)), reuse.raw);
  const grant = await call("civil3d_request_approval", { toolName: "civil3d_surface", action: "create", parameters: { action: "create", name: "FX-X" } });
  const changed = await call("civil3d_surface", { action: "create", name: "FX-Y", approvalToken: grant.raw?.approvalToken });
  check("changed arguments are refused and named", !changed.ok && /changed name/i.test(JSON.stringify(changed.raw)), changed.raw);
  const ignored = await call("civil3d_surface", { action: "get_statistics", name: "FX-EG", structureName: "nothing" });
  check("an unused argument is reported as ignored", ignored.ok && ignored.data?.ignoredArguments?.names?.includes("structureName"), ignored.data);

  const audit1 = await call("civil3d_qc", { action: "audit_drawing" });
  check("audit counts the fixture's surfaces and alignment", audit1.ok && audit1.data?.types?.surface?.count === 2 && audit1.data?.types?.alignment?.count === 1, audit1.data);

  const picture = await call("civil3d_drawing", { action: "view_image", area: "window", window: { minX: 0, minY: 40, maxX: 90, maxY: 70 }, maxPixels: 1200 });
  const ratio = picture.data?.image?.width / picture.data?.image?.height;
  check("a 3:1 window gives a picture about 3:1", picture.ok && near(ratio, 3, 0.2), picture.data?.image);

  const catalog = await call("civil3d_pipe", { action: "catalog_list" });
  check("the catalog lists pressure parts lists", catalog.ok && Array.isArray(catalog.data?.pressurePartsLists), catalog.data?.pressurePartsLists);
} finally {
  const failed = results.filter((result) => !result.pass);
  console.log(`\n${results.length - failed.length}/${results.length} passed.${failed.length ? " Failed: " + failed.map((f) => f.name).join("; ") : ""}`);
  console.log("The fixture drawing is untitled and unsaved: close it without saving.");
  if (process.env.CIVIL3D_LIVE_FIXTURE_REPORT) {
    writeFileSync(process.env.CIVIL3D_LIVE_FIXTURE_REPORT, JSON.stringify({ when: new Date().toISOString(), results }, null, 2));
  }
  await client.close().catch(() => undefined);
  await transport.close().catch(() => undefined);
  if (failed.length > 0) process.exitCode = 1;
}
