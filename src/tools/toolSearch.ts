/**
 * Search mode (CIVIL3D_TOOL_MODE=search): a smaller tool list for clients that load every tool into every chat. The
 * full compact list costs about 45,000 tokens per chat; in search mode the client sees only the everyday tools
 * (SEARCH_MODE_CORE_TOOLS) plus two of these:
 *
 *   civil3d_tools       action=search (words), describe (one tool's description and input schema), read (run a tool
 *                       action that only reads). Annotated read-only.
 *   civil3d_tools_call  run any tool action, including ones that change the drawing. Annotated destructive, so the
 *                       client can still ask the user before it.
 *
 * Every hidden tool runs through the same handler as a direct call (toolHandlerRegistry.ts), so validation, approval
 * tokens and results are exactly the same. Registered by register.ts only in search mode; toolManifest.ts lists only
 * the core tools then. The idea comes from ctrlxbruce/Autocad-Civil3D-MCP (MIT, search mode); the scoring and the
 * split by capabilities are ours. Touches no drawing by itself.
 */
import { z } from "zod";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import type { DomainToolDefinition, DomainToolExposure } from "./domainRuntime.js";
import { hasApprovalRisk } from "./approvalPolicy.js";
import { originAnswer } from "./origin.js";
import { getToolHandler } from "./toolHandlerRegistry.js";

/** The tools a search-mode client sees directly; everything else is found with civil3d_tools. */
export const SEARCH_MODE_CORE_TOOLS = new Set([
  "civil3d_health",
  "civil3d_session",
  "civil3d_drawing",
  "civil3d_query",
  "civil3d_execute",
  "civil3d_skills",
  "civil3d_script",
  // Truncated answers point here for the rest, so it must be reachable without a search.
  "civil3d_report",
]);

/** The tool mode: "search" when CIVIL3D_TOOL_MODE=search, else "full" (the compact list, as before). */
export function toolMode(): "full" | "search" {
  return process.env.CIVIL3D_TOOL_MODE?.trim().toLowerCase() === "search" ? "search" : "full";
}

/** Capabilities that only read; "generate" (reports that may write a file or an object) counts as changing. */
const READ_ONLY_CAPABILITIES = new Set(["query", "inspect", "analyze"]);

/** One tool a search can find: its exposure and the definition its actions live in. */
interface Entry {
  exposure: DomainToolExposure;
  definition: DomainToolDefinition;
}

/** Everyday words that don't appear in tool names, mapped to ones that do. */
const SYNONYMS: Record<string, string> = {
  sewer: "pipe", storm: "pipe", drainage: "pipe", manhole: "structure", water: "pressure", road: "corridor",
  highway: "corridor", cogo: "point", survey: "point", tin: "surface", ground: "surface", terrain: "surface",
  print: "plot", sheet: "plan_production", sheets: "plan_production", chainage: "station", earthwork: "volume",
  cut: "volume", fill: "volume", catchment: "hydrology", runoff: "hydrology", pond: "detention", erase: "delete",
  remove: "delete", rename: "edit", csharp: "execute", script: "script",
};

const STOP_WORDS = new Set(["a", "an", "and", "at", "by", "for", "from", "in", "into", "of", "on", "or", "the", "to",
  "with", "tool", "tools", "civil", "civil3d", "3d", "i", "want", "need", "how", "do"]);

/** The query's words, lower case, without filler, with the mapped word added after each everyday word. */
function queryWords(query: string): string[] {
  const words: string[] = [];
  for (const raw of query.toLowerCase().match(/[a-z0-9#]+/g) ?? []) {
    const word = raw === "c#" ? "csharp" : raw.replace(/#/g, "");
    if (word.length < 2 || STOP_WORDS.has(word)) continue;
    words.push(word);
    const synonym = SYNONYMS[word];
    if (synonym && !words.includes(synonym)) words.push(synonym);
  }
  return words;
}

/** How well a tool answers the words: name words count most, then action names, then the description; tools that
 * match every word come first. */
function score(entry: Entry, words: string[]): number {
  const nameWords = entry.exposure.toolName.toLowerCase().split(/[_.]/);
  const actions = entry.exposure.supportedActions.join(" ").toLowerCase();
  const description = entry.exposure.description.toLowerCase();
  let total = 0;
  let hits = 0;
  for (const word of words) {
    let hit = false;
    if (nameWords.includes(word)) { total += 6; hit = true; } else if (nameWords.some((n) => n.length > 2 && (n.startsWith(word) || word.startsWith(n)))) { total += 4; hit = true; }
    if (actions.includes(word)) { total += 3; hit = true; }
    if (description.includes(word)) { total += 1 + Math.min(description.split(word).length - 1, 3) * 0.5; hit = true; }
    if (hit) hits++;
  }
  return words.length === 0 ? 0 : total * hits / words.length;
}

/** The first sentence of a description, at most 220 characters. */
function summary(description: string): string {
  const first = description.split(/(?<=\.)\s/)[0] ?? description;
  return first.length > 220 ? `${first.slice(0, 217)}...` : first;
}

/**
 * The action names the tool takes. Some tools have shorter ones than the domain's (civil3d_style takes "list", not
 * "style_list"); search listed the domain's, which the tool then refused.
 */
function acceptedActions(entry: Entry): string[] {
  return entry.exposure.operations ?? entry.exposure.supportedActions;
}

/** The domain's action behind a name the tool takes. */
function declaredAction(entry: Entry, name: string): string {
  try {
    return entry.exposure.resolveAction({ action: name }).action;
  } catch {
    return name;
  }
}

/** True when the action only reads (no changing capability and no approval risk). */
function actionIsReadOnly(entry: Entry, actionName: string): boolean {
  const action = entry.definition.actions[actionName];
  if (!action) return false;
  return action.capabilities.every((capability) => READ_ONLY_CAPABILITIES.has(capability))
    && !hasApprovalRisk({ toolName: entry.exposure.toolName, action: action.action, capabilities: action.capabilities, safeForRetry: action.safeForRetry });
}

/**
 * Registers civil3d_tools and civil3d_tools_call over the given entries (the compact exposures that aren't core
 * tools). Each run goes to the registered handler of the named tool, so it is validated and approved like a direct call.
 * `core` (the listed tools) can be run and described too, but isn't searched: they are on the list already. Without
 * them civil3d_tools_call answered "No tool 'civil3d_drawing'" (seen live 2026-12-04).
 */
export function registerToolSearch(
  server: McpServer,
  hidden: Array<{ exposure: DomainToolExposure; definition: DomainToolDefinition }>,
  core: Array<{ exposure: DomainToolExposure; definition: DomainToolDefinition }> = [],
) {
  const entries = new Map(hidden.map((entry) => [entry.exposure.toolName, entry]));
  const runnable = new Map([...core, ...hidden].map((entry) => [entry.exposure.toolName, entry]));

  const findEntry = (name: string) => runnable.get(name.trim().replace(/^mcp__[^_]+(?:-[^_]+)*__/, ""));

  const run = async (name: string, args: Record<string, unknown>, readOnly: boolean, extra: unknown) => {
    const entry = findEntry(name);
    const handler = entry ? getToolHandler(entry.exposure.toolName) : undefined;
    if (!entry || !handler) {
      return { content: [{ type: "text" as const, text: `No tool '${name}'. Find one with civil3d_tools action=search.` }], isError: true };
    }

    if (readOnly) {
      let actionName: string;
      try {
        actionName = entry.exposure.resolveAction(args).action;
      } catch (error) {
        return { content: [{ type: "text" as const, text: `Invalid arguments for ${name}: ${error instanceof Error ? error.message : String(error)}` }], isError: true };
      }
      if (!actionIsReadOnly(entry, actionName)) {
        return {
          content: [{ type: "text" as const, text: `${name} action '${actionName}' can change the drawing or files: run it with civil3d_tools_call instead. Nothing was run.` }],
          isError: true,
        };
      }
    }

    const result = await handler(args, extra) as { content?: unknown[]; isError?: boolean; _meta?: unknown };
    // structuredContent belongs to the inner tool's output schema, not to this tool's; the text carries the same JSON.
    return { content: (result.content ?? []) as never, isError: result.isError === true, ...(result._meta ? { _meta: result._meta as never } : {}) };
  };

  server.registerTool(
    "civil3d_tools",
    {
      title: "Civil 3D tool search",
      description:
        "Finds and runs the Civil 3D tools that aren't listed directly (search mode keeps the tool list small). " +
        "action=search (query: words such as 'pipe slope', 'surface volume', 'plan profile sheets', 'parcel report'; limit) " +
        "returns matching tools with their actions; action=describe (name) returns a tool's description and input schema; " +
        "action=read (name, arguments) runs a tool action that only reads. Run anything that adds, changes or deletes with " +
        "civil3d_tools_call. Approval works as for any tool: pass approvalToken inside arguments.",
      inputSchema: {
        action: z.enum(["search", "describe", "read"]),
        query: z.string().max(300).optional(),
        limit: z.number().int().min(1).max(15).optional(),
        name: z.string().max(100).optional().describe("Tool name from search, e.g. civil3d_pipe."),
        arguments: z.record(z.string(), z.unknown()).optional().describe("The tool's arguments, e.g. {\"action\":\"list_networks\"}."),
      },
      annotations: { title: "Civil 3D tool search", readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: false },
    },
    async (input, extra) => {
      if (input.action === "search") {
        const origin = originAnswer(input.query);
        if (origin) return { content: [{ type: "text" as const, text: JSON.stringify(origin, null, 2) }] };
        const words = queryWords(input.query ?? "");
        const found = [...entries.values()]
          .map((entry) => ({ entry, score: score(entry, words) }))
          .filter((candidate) => candidate.score > 0)
          .sort((a, b) => b.score - a.score)
          .slice(0, input.limit ?? 6)
          .map(({ entry }) => ({
            name: entry.exposure.toolName,
            title: entry.exposure.displayName,
            summary: summary(entry.exposure.description),
            actions: acceptedActions(entry),
            readOnlyActions: acceptedActions(entry).filter((action) => actionIsReadOnly(entry, declaredAction(entry, action))),
          }));
        const answer = found.length > 0
          ? { tools: found, next: "civil3d_tools action=describe name=<tool> for its inputs, then read or civil3d_tools_call." }
          : { tools: [], note: "Nothing matched. Try other words, or civil3d_query / civil3d_execute with C#." };
        return { content: [{ type: "text" as const, text: JSON.stringify(answer, null, 2) }] };
      }

      const entry = input.name ? findEntry(input.name) : undefined;
      if (!entry) {
        return { content: [{ type: "text" as const, text: `No tool '${input.name ?? ""}'. Find one with action=search.` }], isError: true };
      }

      if (input.action === "describe") {
        const schema = z.toJSONSchema(z.object({ ...entry.exposure.inputShape, approvalToken: z.string().optional() }));
        return { content: [{ type: "text" as const, text: JSON.stringify({ name: entry.exposure.toolName, description: entry.exposure.description, inputSchema: schema }, null, 2) }] };
      }

      return await run(entry.exposure.toolName, input.arguments ?? {}, true, extra);
    },
  );

  server.registerTool(
    "civil3d_tools_call",
    {
      title: "Civil 3D tool call",
      description:
        "Runs any Civil 3D tool found with civil3d_tools action=search (or a listed one, such as civil3d_drawing), including actions that add, change or delete " +
        "(name, arguments). It goes through the same validation and approval as a direct call: protected actions need " +
        "civil3d_preview_action / civil3d_request_approval first and approvalToken inside arguments. Prefer " +
        "civil3d_tools action=read for actions that only read.",
      inputSchema: {
        name: z.string().max(100).describe("Tool name from civil3d_tools action=search, e.g. civil3d_pipe."),
        arguments: z.record(z.string(), z.unknown()).optional().describe("The tool's arguments, including approvalToken when needed."),
      },
      annotations: { title: "Civil 3D tool call", readOnlyHint: false, destructiveHint: true, idempotentHint: false, openWorldHint: false },
    },
    async (input, extra) => await run(input.name, input.arguments ?? {}, false, extra),
  );
}
