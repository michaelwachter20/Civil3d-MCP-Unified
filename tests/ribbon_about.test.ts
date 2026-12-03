// Guards the "Civil 3D MCP" ribbon tab's About window and centred rows. The About window carries the MIT license word for
// word, so it must stay the same as the repository's LICENSE; the rows must keep going through the centring helper.
// Plugin parts are checked as source text (no Civil 3D).

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const ROOT = join(import.meta.dirname, "..");
const plugin = (file: string) => readFileSync(join(ROOT, "Civil3D-MCP-Plugin", file), "utf8");

/** The value of a C# const string built from "..." + "..." pieces, with \n and \" turned back into text. */
function csharpConstString(source: string, name: string): string {
  const start = source.indexOf(`const string ${name} =`);
  expect(start, `${name} not found`).toBeGreaterThan(-1);
  const end = source.indexOf(";", start);
  const pieces = source.slice(start, end).match(/"(?:[^"\\]|\\.)*"/g) ?? [];
  return pieces.map((piece) => piece.slice(1, -1).replace(/\\n/g, "\n").replace(/\\"/g, "\"")).join("");
}

describe("ribbon About window", () => {
  it("shows the repository's LICENSE word for word", () => {
    const license = readFileSync(join(ROOT, "LICENSE"), "utf8").replace(/\r\n/g, "\n");
    expect(csharpConstString(plugin("AboutWindow.cs"), "LicenseText")).toBe(license);
  });

  it("names the maintainer and the projects it is built on", () => {
    const about = plugin("AboutWindow.cs");
    expect(csharpConstString(about, "Maintainer")).toBe("Michael Wachter");
    expect(about).toContain("Sacred-G/Civil3D-mcp by Steven Bouldin");
    expect(about).toContain("barbosaihan/civil3d-mcp by lisiting01");
  });

  it("opens from the ribbon and from the C3DMCPABOUT command", () => {
    expect(plugin("PluginEntry.cs")).toContain("[CommandMethod(\"C3DMCPABOUT\")]");
    expect(plugin("McpRibbon.cs")).toContain("new ActionCommand(AboutWindow.Show)");
  });
});

describe("ribbon rows", () => {
  it("are added through AddRow and centred again whenever their text changes", () => {
    const ribbon = plugin("McpRibbon.cs");
    expect(ribbon.match(/AddRow\(/g)?.length ?? 0).toBeGreaterThanOrEqual(9);
    expect(ribbon).not.toMatch(/\.Items\.Add\(_(toggle|status|passwordLabel|readOnly|pauseButton)/);
    const refresh = ribbon.slice(ribbon.indexOf("public static void Refresh()"), ribbon.indexOf("private static double TextWidth"));
    expect(refresh).toContain("Center();");
  });

  it("gives a label with a dot room for its dot, its gap and its text, so the text never wraps", () => {
    const ribbon = plugin("McpRibbon.cs");
    expect(ribbon).toContain("private const double DotWidth = 16 + 3;");
    expect(ribbon).toContain("label.Width = DotWidth + TextWidth(label.Text) + DotLabelSlack;");
  });
});
