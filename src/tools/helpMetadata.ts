// The catalog entry for civil3d_help, which helpTool.ts registers directly rather than through the manifest, so
// tool_catalog.ts adds it by hand. Keep `operations` in step with helpTool.ts's actions. The description is catalog
// text (civil3d_docs, the orchestrator); change it on purpose only.
import type { ToolCatalogEntry } from "./toolMetadata.js";

/** civil3d_help: read-only search of the installed Offline Help, Autodesk's online help and the tutorial video catalog. */
export const HELP_TOOL_CATALOG_ENTRY: ToolCatalogEntry = {
  toolName: "civil3d_help",
  displayName: "Civil 3D Help",
  description: "Search Autodesk's online help and support articles (the default; the installed help answers when they can't), or search the installed Civil 3D offline help and retrieve cited topics with renderable images.",
  domain: "help",
  capabilities: ["query"],
  operations: ["search", "search_online", "search_installed", "search_videos", "get_topic", "status", "reindex"],
  requiresActiveDrawing: false,
  safeForRetry: true,
  status: "implemented",
};
