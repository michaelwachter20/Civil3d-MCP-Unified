/**
 * "Did you mean": for argument names an action doesn't take, the names it does take that are closest. domainRuntime.ts
 * adds them to `ignoredArguments` and to the error when a required argument is missing because it was misspelled. The
 * plugin does the same for names in the drawing (NameHints.cs). Idea from the review of other AutoCAD and Civil 3D
 * servers (docs/OTHER-MCP-SERVERS.md).
 */
import { z } from "zod";

const plain = (name: string): string => name.toLowerCase().replace(/[^a-z0-9]/g, "");

/** The fewest single-letter changes that turn one text into the other (Levenshtein). */
function edits(a: string, b: string): number {
  let previous = Array.from({ length: b.length + 1 }, (_, index) => index);
  for (let i = 1; i <= a.length; i++) {
    const current = [i];
    for (let j = 1; j <= b.length; j++) {
      current[j] = Math.min(current[j - 1]! + 1, previous[j]! + 1, previous[j - 1]! + (a[i - 1] === b[j - 1] ? 0 : 1));
    }
    previous = current;
  }
  return previous[b.length]!;
}

/**
 * The name in `known` that `name` was most likely meant to be, or undefined when none is close: the same letters
 * (dry_run, dryRun), one name holding the other (structureName, name), or about a third of the letters off.
 */
export function closestArgument(name: string, known: Iterable<string>): string | undefined {
  const sent = plain(name);
  let best: { name: string; distance: number } | undefined;
  for (const candidate of known) {
    const own = plain(candidate);
    if (sent.length < 2 || own.length < 2) continue;
    const longest = Math.max(sent.length, own.length);
    const contained = Math.min(sent.length, own.length) >= 3 && (sent.includes(own) || own.includes(sent));
    const distance = sent === own ? 0 : contained ? 0.5 * Math.abs(sent.length - own.length) / longest : 0.5 + edits(sent, own) / longest;
    if (distance <= 0.85 && (!best || distance < best.distance)) best = { name: candidate, distance };
  }
  return best?.name;
}

/** The argument names an action's schema takes, `action` left out; none when the schema isn't a plain object. */
export function argumentNames(schema: unknown): string[] {
  return schema instanceof z.ZodObject ? Object.keys(schema.shape).filter((name) => name !== "action") : [];
}

/** For each of `names`, the closest of `known` that wasn't sent already; undefined when no name has one. */
export function suggestArguments(names: string[], known: Iterable<string>, sent: Iterable<string>): Record<string, string> | undefined {
  const taken = new Set(sent);
  const free = [...known].filter((name) => !taken.has(name));
  const pairs = names.map((name) => [name, closestArgument(name, free)] as const).filter((pair): pair is [string, string] => pair[1] !== undefined);
  return pairs.length > 0 ? Object.fromEntries(pairs) : undefined;
}
