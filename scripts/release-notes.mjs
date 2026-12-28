// Prints the CHANGELOG.md section for a version (default: package.json version) as release notes, followed by how to
// install and the line asking for a GitHub star (kept on every release at the maintainer's request).
//   node scripts/release-notes.mjs [x.y.z] > notes.md
// Used by .github/workflows/release.yml and publish-release.mjs. Read-only: it only
// reads package.json and CHANGELOG.md and writes to stdout; exits 1 when the version has no "## vX.Y.Z" section.
import { readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const version = process.argv[2] ?? JSON.parse(readFileSync(path.join(root, "package.json"), "utf8")).version;
const changelog = readFileSync(path.join(root, "CHANGELOG.md"), "utf8").replace(/\r\n/g, "\n");
const start = changelog.search(new RegExp(`^## v?${version.replace(/\./g, "\\.")}\\b.*$`, "m"));
if (start < 0) {
  console.error(`CHANGELOG.md has no "## v${version}" section.`);
  process.exit(1);
}
const next = changelog.indexOf("\n## ", start + 1);
const section = changelog.slice(changelog.indexOf("\n", start) + 1, next < 0 ? undefined : next).trim();
const install = `**Install:** download \`civil3d-mcp-unified-${version}.zip\`, unzip it, and follow \`INSTALL.md\`.`;
// GitHub's :star: code, not the character: the Release workflow pipes this through PowerShell, which can garble it.
const star = ":star: If Civil 3D MCP Unified saves you time, please [star it on GitHub](https://github.com/michaelwachter20/civil3d-mcp-unified). It helps other Civil 3D users find it.";
process.stdout.write(`${section}\n\n${install}\n\n${star}\n`);
