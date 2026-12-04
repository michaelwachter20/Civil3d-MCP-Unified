/**
 * Keeps big answers from flooding the AI's context or ending the session. An MCP client drops the whole connection when
 * a single message passes its limit (10 MiB in the SDK), and a message carries the answer twice, as text and as
 * structured content; long before that, a few hundred KB of rows costs the AI most of its context. Past the inline
 * budget (CIVIL3D_MAX_INLINE_KB, default 48 KB: Claude Code refuses a tool answer over about 25,000 tokens, and a cut
 * answer of 146,000 characters was refused live) the answer keeps its shape, but its longest lists are cut to a
 * prefix that fits, and `truncated` says exactly which lists were cut and how many items each kept and had, so a cut list never
 * reads as complete (idea from Jjo37/new-acad's ResultSummarizer, written for this repo). The whole answer is kept as a
 * report (reportResourceStore.ts) when it can be, and civil3d_report pages through it.
 * Called by domainRuntime.ts for every tool result, after the result was offered to reportResourceStore.ts.
 */

/** The most an answer may take inline, in bytes. */
export function maxInlineBytes(): number {
  const kilobytes = Number(process.env.CIVIL3D_MAX_INLINE_KB);
  return Number.isFinite(kilobytes) && kilobytes >= 16 ? Math.floor(kilobytes * 1024) : MAX_INLINE_BYTES;
}

/** The default inline budget, in bytes. */
export const MAX_INLINE_BYTES = 48 * 1024;
const LONGEST_STRING = 2000;
const NESTED_ITEMS_WALKED = 20;

/** One list that was cut: where it is (a JSON pointer such as /samples or /networks/0/pipes), what it kept and had.
 * `kind` "map" marks a key-value map (its first keys kept), which civil3d_report pages by entry. */
export interface CutList {
  path: string;
  kept: number;
  total: number;
  kind?: "map";
}

/** An object with at least this many keys counts as a map that can be cut, like a list; fewer keys is a record. */
const MAP_KEYS = 8;
/** In the last resort, a value up to this size is kept as it is. */
const SMALL_VALUE_BYTES = 2048;

/** Every map (a plain object with MAP_KEYS keys or more, not the answer itself) with its JSON pointer, largest first. */
function mapsBySize(value: unknown): Array<{ path: string; map: Record<string, unknown>; bytes: number }> {
  const found: Array<{ path: string; map: Record<string, unknown>; bytes: number }> = [];
  const walk = (node: unknown, pointer: string, depth: number) => {
    if (Array.isArray(node)) {
      node.slice(0, NESTED_ITEMS_WALKED).forEach((item, index) => walk(item, `${pointer}/${index}`, depth + 1));
    } else if (node && typeof node === "object") {
      const entries = Object.entries(node);
      if (depth > 0 && entries.length >= MAP_KEYS) {
        found.push({ path: pointer, map: node as Record<string, unknown>, bytes: Buffer.byteLength(JSON.stringify(node) ?? "", "utf8") });
      }
      for (const [key, item] of entries.slice(0, depth > 0 && entries.length >= MAP_KEYS ? NESTED_ITEMS_WALKED : entries.length)) {
        walk(item, `${pointer}/${key.replace(/~/g, "~0").replace(/\//g, "~1")}`, depth + 1);
      }
    }
  };
  walk(value, "", 0);
  return found.sort((a, b) => b.bytes - a.bytes);
}

/**
 * The last resort for an answer still too big: small values (the facts: success, verified, verificationWarning,
 * counts, names) kept, big ones looked into a few levels down, and only what is still big left out. It used to blank
 * every top-level value, so a write's answer lost even whether it worked (2026-12-04, from the review of
 * bimwright/dwg-mcp).
 */
function keepSmallValues(node: unknown, depth = 0): unknown {
  if (!node || typeof node !== "object" || Array.isArray(node)) return "(left out: too big to send)";
  return Object.fromEntries(Object.entries(node).map(([key, item]) => {
    if (Buffer.byteLength(JSON.stringify(item) ?? "", "utf8") <= SMALL_VALUE_BYTES) return [key, item];
    return [key, depth < 3 ? keepSmallValues(item, depth + 1) : "(left out: too big to send)"];
  }));
}

/** Every array in `value` with its JSON pointer, largest serialized first. */
function arraysBySize(value: unknown, path = ""): Array<{ path: string; array: unknown[]; bytes: number }> {
  const found: Array<{ path: string; array: unknown[]; bytes: number }> = [];
  const walk = (node: unknown, pointer: string) => {
    if (Array.isArray(node)) {
      found.push({ path: pointer || "/", array: node, bytes: Buffer.byteLength(JSON.stringify(node) ?? "", "utf8") });
      // Lists inside the first items only: a list of 100,000 vertices would otherwise be walked item by item every
      // round, and the long outer list is the one that gets cut anyway.
      node.slice(0, NESTED_ITEMS_WALKED).forEach((item, index) => walk(item, `${pointer}/${index}`));
    } else if (node && typeof node === "object") {
      for (const [key, item] of Object.entries(node)) walk(item, `${pointer}/${key.replace(/~/g, "~0").replace(/\//g, "~1")}`);
    }
  };
  walk(value, path);
  return found.sort((a, b) => b.bytes - a.bytes);
}

/** The value at a JSON pointer ("/result/byLayer"), or undefined. */
function pointerIn(value: unknown, pointer: string): unknown {
  let node: unknown = value;
  for (const part of pointer.split("/").slice(1)) {
    if (node === null || typeof node !== "object") return undefined;
    node = (node as Record<string, unknown>)[part.replace(/~1/g, "/").replace(/~0/g, "~")];
  }
  return node;
}

/** Long strings cut short, everywhere in the answer. */
function shortenStrings(value: unknown): unknown {
  if (typeof value === "string") {
    return value.length > LONGEST_STRING ? `${value.slice(0, LONGEST_STRING)}... (${value.length} characters)` : value;
  }
  if (Array.isArray(value)) return value.map(shortenStrings);
  if (value && typeof value === "object") {
    return Object.fromEntries(Object.entries(value).map(([key, item]) => [key, shortenStrings(item)]));
  }
  return value;
}

/**
 * The answer cut to fit `budget` bytes: lists and maps keep their shape, the largest is halved until the answer fits
 * (a list never below one item, a map never below one key while another can still give), and every cut is listed. A
 * key-value map (a result keyed by layer or handle) used to be uncuttable, so the whole answer was blanked (2026-12-04,
 * from the review of bimwright/dwg-mcp). A deep copy; `value` isn't changed.
 */
export function trimToBudget(value: unknown, budget: number): { value: unknown; cut: CutList[] } {
  let copy = shortenStrings(JSON.parse(JSON.stringify(value ?? null)));
  const totals = new Map<string, number>();
  const mapTotals = new Map<string, number>();
  const size = () => Buffer.byteLength(JSON.stringify(copy) ?? "", "utf8");
  for (let round = 0; round < 200 && size() > budget; round++) {
    const list = arraysBySize(copy).find((entry) => entry.array.length > 1);
    const map = mapsBySize(copy).find((entry) => Object.keys(entry.map).length > 1);
    if (!list && !map) break;
    // The bigger of the largest cuttable list and map gives first.
    if (list && (!map || list.bytes >= map.bytes)) {
      if (!totals.has(list.path)) totals.set(list.path, list.array.length);
      list.array.splice(Math.max(1, Math.floor(list.array.length / 2)));
    } else if (map) {
      const keys = Object.keys(map.map);
      if (!mapTotals.has(map.path)) mapTotals.set(map.path, keys.length);
      for (const key of keys.slice(Math.max(1, Math.floor(keys.length / 2)))) delete map.map[key];
    }
  }

  // A list inside a list that was cut away is gone, not cut: only lists still in the answer are reported.
  const present = new Map(arraysBySize(copy).map((entry) => [entry.path, entry.array.length]));
  const presentMaps = new Map(mapsBySize(copy).map((entry) => [entry.path, Object.keys(entry.map).length]));
  const cut: CutList[] = [
    ...[...totals.entries()]
      .filter(([path]) => present.has(path))
      .map(([path, total]) => ({ path, kept: present.get(path)!, total })),
    ...[...mapTotals.entries()]
      .map(([path, total]) => ({ path, kept: presentMaps.get(path) ?? Object.keys((pointerIn(copy, path) as object) ?? {}).length, total, kind: "map" as const }))
      .filter((entry) => pointerIn(copy, entry.path) !== undefined),
  ]
    .filter((entry) => entry.kept < entry.total)
    .sort((a, b) => a.path.localeCompare(b.path));
  if (size() > budget) {
    // Still too big with every list and map at one entry (a huge single value): keep the small values, the facts.
    copy = keepSmallValues(copy);
  }

  return { value: copy, cut };
}

/**
 * What to send for an answer: itself when it fits, otherwise the answer trimmed to the budget with `truncated`
 * (true), `cutLists`, the size, and how to get the rest (the kept report's URI, read with civil3d_report).
 * `result` is what structured content carries, `text` the same as text.
 */
export function fitAnswer(result: unknown, serialized: string, resourceUri?: string): { result: unknown; text: string } {
  const bytes = Buffer.byteLength(serialized, "utf8");
  const budget = maxInlineBytes();
  if (bytes <= budget) {
    return { result, text: serialized };
  }

  // Trimmed against compact JSON, and the cut answer is sent compact too: indenting added about a third.
  const { value, cut } = trimToBudget(result, Math.floor(budget * 0.85));
  const kilobytes = Math.round(bytes / 1024);
  const shortened = {
    truncated: true,
    answerBytes: bytes,
    cutLists: cut,
    note: `This answer is ${kilobytes} KB, more than is sent at once (${Math.round(budget / 1024)} KB). `
      + (cut.length > 0 ? `These lists were cut to their first items: ${cut.map((entry) => `${entry.path} (${entry.kept} of ${entry.total})`).join(", ")}. ` : "")
      + (resourceUri
        ? `Read the rest with civil3d_report action=page uri=${resourceUri} (path, offset, limit), or ask for less (a limit, a wider interval, one object).`
        : "Ask for less: a limit, a wider interval, one object."),
    ...(resourceUri ? { resourceUri } : {}),
    answer: value,
  };
  return { result: shortened, text: JSON.stringify(shortened) };
}
