/**
 * The report domain: `civil3d_report`, for answers too big to send whole. domainRuntime.ts keeps big and report-like
 * answers for an hour (reportResourceStore.ts, `civil3d://reports/{id}`) and largeAnswer.ts cuts what is sent; most MCP
 * clients don't let the AI open resources by itself, so this tool reads them back: `list` the kept answers, `page`
 * through one list inside an answer by JSON pointer (offset, limit), the way new-acad pages bulk reads (idea from
 * Jjo37/new-acad, written for this repo). Node only: no plugin call, no drawing needed, nothing changes.
 */
import { z } from "zod";
import type { DomainToolDefinition } from "../domainRuntime.js";
import { getReportResource, listReportResources, reportAge } from "../reportResourceStore.js";

const GenericResponseSchema = z.object({}).passthrough();
const MAX_PAGE = 1000;

const ReportListArgs = z.object({ action: z.literal("list") });
const ReportPageArgs = z.object({
  action: z.literal("page"),
  uri: z.string().min(1).describe("The answer's resourceUri (civil3d://reports/...) or just its id."),
  path: z.string().optional().describe("JSON pointer to the list or map to page, as the answer's cutLists name it (e.g. /samples, /networks/0/pipes or /result/byLayer); the whole answer when left out."),
  offset: z.number().int().nonnegative().optional(),
  limit: z.number().int().positive().max(MAX_PAGE).optional(),
});

/** The value at a JSON pointer ("" or "/" is the whole value); undefined when the path leads nowhere. */
export function atPointer(value: unknown, pointer: string): unknown {
  if (pointer === "" || pointer === "/") return value;
  let node: unknown = value;
  for (const raw of pointer.replace(/^\//, "").split("/")) {
    const key = raw.replace(/~1/g, "/").replace(/~0/g, "~");
    if (Array.isArray(node)) {
      const index = Number(key);
      if (!Number.isInteger(index) || index < 0 || index >= node.length) return undefined;
      node = node[index];
    } else if (node && typeof node === "object" && key in (node as object)) {
      node = (node as Record<string, unknown>)[key];
    } else {
      return undefined;
    }
  }
  return node;
}

/** What is at a level of an answer: each key with its kind and, for lists, how long (to choose a path). */
function describeKeys(value: object): Array<{ key: string; kind: string; length?: number }> {
  return Object.entries(value).map(([key, item]) => Array.isArray(item)
    ? { key, kind: "list", length: item.length }
    : { key, kind: item === null ? "null" : typeof item });
}

/** One page of the list (items) or map (entries, 8 keys or more) at `path` of kept answer `uri`. */
export function pageReport(uri: string, path = "", offset = 0, limit = 100): Record<string, unknown> {
  const id = uri.replace(/^civil3d:\/\/reports\//, "");
  const report = getReportResource(id);
  if (!report) {
    throw Object.assign(new Error(`No kept answer ${uri}: answers are kept for an hour, and only while the server runs. Run the call again.`), {
      code: "CIVIL3D.OBJECT_NOT_FOUND",
    });
  }

  const target = atPointer(JSON.parse(report.text), path);
  if (target === undefined) {
    throw Object.assign(new Error(`Nothing at ${path} in ${report.uri}. Page with no path to see the answer's top-level keys.`), {
      code: "CIVIL3D.INVALID_INPUT",
    });
  }

  // A key-value map (a result keyed by layer or handle) pages by entry, as a list pages by item: largeAnswer.ts cuts
  // maps of 8 keys or more and reports them in cutLists with kind "map" (2026-12-04).
  if (target && typeof target === "object" && !Array.isArray(target) && Object.keys(target).length >= 8) {
    const entries = Object.entries(target).slice(offset, offset + limit);
    const total = Object.keys(target).length;
    const next = offset + entries.length;
    return {
      uri: report.uri,
      ...reportAge(report),
      path: path || "/",
      kind: "map",
      total,
      offset,
      returned: entries.length,
      nextOffset: next < total ? next : null,
      entries: Object.fromEntries(entries),
    };
  }

  if (!Array.isArray(target)) {
    return {
      uri: report.uri,
      ...reportAge(report),
      path: path || "/",
      kind: target && typeof target === "object" ? "object" : typeof target,
      keys: target && typeof target === "object" ? describeKeys(target) : undefined,
      value: target && typeof target === "object" ? undefined : target,
      note: "Not a list: give path as one of the lists above to page through it.",
    };
  }

  const items = target.slice(offset, offset + limit);
  const next = offset + items.length;
  return {
    uri: report.uri,
    ...reportAge(report),
    path: path || "/",
    total: target.length,
    offset,
    returned: items.length,
    nextOffset: next < target.length ? next : null,
    items,
  };
}

export const REPORT_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "report",
  actions: {
    list: {
      action: "list",
      inputSchema: ReportListArgs,
      responseSchema: GenericResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: false,
      safeForRetry: true,
      pluginMethods: [],
      execute: async () => ({
        reports: listReportResources().map((report) => ({
          uri: report.uri,
          name: report.name,
          bytes: report.size,
          ...reportAge(report),
          expiresAt: new Date(report.expiresAt).toISOString(),
        })),
      }),
    },
    page: {
      action: "page",
      inputSchema: ReportPageArgs,
      responseSchema: GenericResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: false,
      safeForRetry: true,
      pluginMethods: [],
      execute: async (args) => pageReport(args.uri as string, (args.path as string | undefined) ?? "", (args.offset as number | undefined) ?? 0, (args.limit as number | undefined) ?? 100),
    },
  },
  exposures: [
    {
      toolName: "civil3d_report",
      displayName: "Civil 3D Report",
      description: "Reads back answers that were too big to send whole (kept an hour as civil3d://reports/...): list them, or page through one list (items) or key-value map (entries) in an answer by JSON pointer (the cutLists of a truncated answer name them, kind map for a map), offset and limit.",
      inputShape: {
        action: z.enum(["list", "page"]),
        uri: z.string().optional(),
        path: z.string().optional(),
        offset: z.number().int().nonnegative().optional(),
        limit: z.number().int().positive().max(MAX_PAGE).optional(),
      },
      supportedActions: ["list", "page"],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
  ],
};
