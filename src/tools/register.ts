// Registration order for everything the MCP server offers, called once by src/index.ts at startup: the manifest
// domains (toolManifest.ts, which also captures every handler for the HTTP bridge), the approval tools
// (approvalTool.ts), civil3d_help (helpTool.ts), and the MCP resources (mcpResources.ts, plus the help resources). With
// CIVIL3D_TOOL_MODE=search only the everyday tools are listed, plus civil3d_tools / civil3d_tools_call (toolSearch.ts).
// Registering touches no drawing and needs no Civil 3D.
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { registerApprovalTool } from "./approvalTool.js";
import { registerManifestTools } from "./toolManifest.js";
import { registerMcpResources } from "./mcpResources.js";
import { registerHelpResources, registerHelpTool } from "./helpTool.js";
import { registerToolSearch, toolMode } from "./toolSearch.js";

/** Registers every tool and resource on `server`. */
export async function registerTools(server: McpServer) {
  // Manifest-driven domains: every entry of MIGRATED_DOMAIN_DEFINITIONS (alignment, surface, ..., workflow, plugin,
  // docs, scripting). Add new migrated domains to toolManifest.ts, not here.
  const core: Parameters<typeof registerToolSearch>[1] = [];
  const hidden = registerManifestTools(server, core);
  // Search mode: civil3d_tools / civil3d_tools_call find and run the tools that aren't listed (toolSearch.ts), and run
  // the listed core tools too.
  if (toolMode() === "search") registerToolSearch(server, hidden, core);
  registerApprovalTool(server);
  registerHelpTool(server);
  registerMcpResources(server);
  registerHelpResources(server);
}
