// Know-how on driving Civil 3D: where the suite's shared folder is, preferences.json and memory\lessons.jsonl
// (civil3d_preferences, civil3d_memory), the running Civil 3D release, and knowledgeError, the error every knowledge
// tool throws. Used by scriptingDomain.ts (the tools), knowledgeBriefing.ts (what comes with the
// working_safely_in_civil3d skill), pluginDomain.ts (civil3d_health), index.ts (temp-file sweep) and the other knowledge modules
// (projectDb, practices, skillsLibrary, projectNotes, openDrawing). Writes only under the shared folder on this PC,
// under a lock with a backup and an atomic rename (utils/atomicFiles.ts); every saved text passes the job-data check
// (generalKnowledge.ts). Asks the plugin only for the release (getCivil3DHealth). Details in the block below.
import { copyFileSync, existsSync, mkdirSync, readFileSync, renameSync, statSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { keepBackup, localStamp, sweepTemporaryFiles, withFileLock, writeAtomically } from "../utils/atomicFiles.js";
import { withApplicationConnection } from "../utils/ConnectionManager.js";
import { checkGeneral } from "./generalKnowledge.js";

/**
 * The assistant's knowledge base: everything it learns while working, kept as plain files so the next chat, or a
 * colleague's assistant pointed at the same folder, starts out experienced. It lives in the suite's shared folder
 * (project-analyzer's docs/suite-knowledge.md, "Where"; sharedRoot below), next to what Project Analyzer and TBC MCP
 * keep there:
 *
 *   practices.json              good practices shared by the suite (practices.ts)
 *   projects\<slug>.db          one database per job (projectDb.ts)
 *   civil3d\                    Civil 3D's own know-how (CIVIL3D_MCP_KNOWLEDGE_DIR overrides it):
 *     preferences.json          standing rules from the user, given with the working_safely_in_civil3d skill
 *     memory\lessons.jsonl      gotchas and facts, each stamped with the Civil 3D release; shown when relevant
 *     skills\**\*.skill.md      verified step-by-step recipes (see skillsLibrary.ts)
 *     scripts\*.csx             reusable scripts (managed by the Civil 3D plugin)
 *
 * Rule: add, never delete. Knowledge from another Civil 3D release is kept; new releases add to it.
 * Rule: general only. Every preference, lesson, skill and script is checked for job data before it is saved
 * (generalKnowledge.ts); facts about one job go in the project database.
 * Built-in seed lessons ship with the server (skills\lessons.seed.jsonl) and can't be removed.
 * Writing: every read-modify-write of preferences and lessons holds <file>.lock and first keeps the file as it was in
 * <stem>.backups\ next to it, the newest 3 (utils/atomicFiles.ts); a bad lessons line is skipped, not fatal; a
 * preferences file that doesn't parse is never rewritten.
 */

const moduleDirectory = path.dirname(fileURLToPath(import.meta.url));

/** The shared folder's name in Documents. */
export const SHARED_FOLDER_NAME = "Project Knowledge";
/** Earlier default names, used as they are when they exist (nothing renames them; the user may). */
export const EARLIER_SHARED_FOLDER_NAMES = ["Civil3DMcp-KnowledgeBase", "Civil3DMcp"] as const;
/** Civil 3D MCP's own subfolder of the shared folder. */
export const KNOW_HOW_FOLDER_NAME = "civil3d";
/** What Civil 3D MCP kept directly in the shared folder before 2.4.0, and now keeps in civil3d\. */
export const KNOW_HOW_ITEMS = ["preferences.json", "memory", "skills", "scripts"] as const;
type KnowHowItem = (typeof KNOW_HOW_ITEMS)[number];

const isDirectory = (candidate: string) => {
  try {
    return statSync(candidate).isDirectory();
  } catch {
    return false;
  }
};

/**
 * The suite's shared folder: PROJECT_KNOWLEDGE_DIR, else CIVIL3D_KNOWLEDGE_DIR (its earlier name), else
 * Documents\Project Knowledge if it exists, else an earlier default that exists (Documents\Civil3DMcp-KnowledgeBase,
 * then Documents\Civil3DMcp) as it is, else Documents\Project Knowledge. Nothing is created, renamed or moved here:
 * a tool of an older version on the same PC would lose a moved folder. `documents` is for tests.
 */
export function sharedRoot(documents = path.join(os.homedir(), "Documents")): string {
  for (const variable of ["PROJECT_KNOWLEDGE_DIR", "CIVIL3D_KNOWLEDGE_DIR"]) {
    const configured = process.env[variable]?.trim();
    if (configured) return configured;
  }
  for (const name of [SHARED_FOLDER_NAME, ...EARLIER_SHARED_FOLDER_NAMES]) {
    if (isDirectory(path.join(documents, name))) return path.join(documents, name);
  }
  return path.join(documents, SHARED_FOLDER_NAME);
}

/** Civil 3D MCP's own know-how folder: CIVIL3D_MCP_KNOWLEDGE_DIR, else <shared>\civil3d. */
export function knowHowRoot(): string {
  return process.env.CIVIL3D_MCP_KNOWLEDGE_DIR?.trim() || path.join(sharedRoot(), KNOW_HOW_FOLDER_NAME);
}

/** Items whose own variable points elsewhere are neither moved nor looked for at the top of the shared folder. */
const OWN_VARIABLES: Partial<Record<KnowHowItem, string>> = { skills: "CIVIL3D_USER_SKILLS_DIR", scripts: "CIVIL3D_SCRIPTS_DIR" };
const managedHere = (item: KnowHowItem) =>
  !process.env.CIVIL3D_MCP_KNOWLEDGE_DIR?.trim() && !process.env[OWN_VARIABLES[item] ?? ""]?.trim();

const movesChecked = new Set<string>();

/**
 * Moves the know-how Civil 3D MCP kept at the top of the shared folder before 2.4.0 into <shared>\civil3d, once:
 * each item is renamed when civil3d\<item> doesn't exist yet. An item that can't be moved (in use) stays where it is
 * and is used from there, and the move is tried again on the next start; when both exist, civil3d\ is used and the
 * top-level one is left alone. Nothing is deleted. Nothing happens when CIVIL3D_MCP_KNOWLEDGE_DIR is set.
 */
export function moveKnowHowIntoOwnFolder(shared = sharedRoot()) {
  const result = { moved: [] as string[], notMoved: [] as string[] };
  if (process.env.CIVIL3D_MCP_KNOWLEDGE_DIR?.trim()) return result;
  const own = path.join(shared, KNOW_HOW_FOLDER_NAME);
  for (const item of KNOW_HOW_ITEMS) {
    const top = path.join(shared, item);
    if (!managedHere(item) || !existsSync(top) || existsSync(path.join(own, item))) continue;
    try {
      mkdirSync(own, { recursive: true });
      renameSync(top, path.join(own, item));
      result.moved.push(item);
    } catch {
      result.notMoved.push(item);   // in use or not allowed: used from the top this time, tried again next start
    }
  }
  return result;
}

/** Moves the know-how into civil3d\ the first time this process uses a shared folder. */
function checkMoveOnce(shared: string) {
  if (movesChecked.has(shared)) return;
  movesChecked.add(shared);
  moveKnowHowIntoOwnFolder(shared);
}

/** Where one know-how item is: civil3d\<item>, or the top-level one while it couldn't be moved yet. */
export function knowHowPath(item: KnowHowItem): string {
  const shared = sharedRoot();
  checkMoveOnce(shared);
  const own = path.join(knowHowRoot(), item);
  if (managedHere(item) && !existsSync(own) && existsSync(path.join(shared, item))) return path.join(shared, item);
  return own;
}

/**
 * Where the knowledge is, for the instructions and civil3d_health: the shared folder, Civil 3D's own folder, and
 * know-how still at the top of the shared folder (not moved yet, or left there because civil3d\ has its own).
 */
export function knowledgeStatus() {
  const shared = sharedRoot();
  checkMoveOnce(shared);
  const own = knowHowRoot();
  const atTop = KNOW_HOW_ITEMS.filter((item) => managedHere(item) && existsSync(path.join(shared, item)));
  const leftAtTop = atTop.filter((item) => existsSync(path.join(own, item)));
  const notMovedYet = atTop.filter((item) => !leftAtTop.includes(item));
  const notes = [
    ...(notMovedYet.length ? [`Not moved into ${own} yet (in use?), used from the shared folder until the next start: ${notMovedYet.join(", ")}.`] : []),
    ...(leftAtTop.length
      ? [`${leftAtTop.join(", ")} also at the top of ${shared}, from an earlier version; not used, since ${own} has its own. Nothing was deleted: the user can compare and tidy them.`]
      : []),
  ];
  return { sharedFolder: shared, civil3dFolder: own, ...(notes.length ? { notes } : {}) };
}

/** Path of preferences.json (civil3d\ or, while not moved yet, the top of the shared folder). May not exist yet. */
export function preferencesFile(): string {
  return knowHowPath("preferences.json");
}

/** Path of the learned lessons file, memory\lessons.jsonl. May not exist yet. */
export function lessonsFile(): string {
  return path.join(knowHowPath("memory"), "lessons.jsonl");
}

/** The built-in seed lessons: build\skills (copied by scripts/copy-static-assets.mjs) or the repository's skills\. */
function seedLessonsFile(): string | undefined {
  return [
    path.resolve(moduleDirectory, "..", "skills", "lessons.seed.jsonl"),
    path.resolve(moduleDirectory, "..", "..", "skills", "lessons.seed.jsonl"),
  ].find((candidate) => existsSync(candidate));
}

export { writeAtomically };

/**
 * Removes temp files a crashed or killed write left behind (older than an hour) in Civil 3D's know-how folder and at
 * the top of the shared folder (practices.json's); once at startup. Never throws.
 */
export function sweepKnowledgeTemporaryFiles(): string[] {
  try {
    return [...sweepTemporaryFiles(knowHowRoot()), ...sweepTemporaryFiles(sharedRoot(), { depth: 0 })];
  } catch {
    return [];
  }
}

/**
 * An Error carrying a CIVIL3D.* code, thrown by every knowledge tool (they never reach the plugin); domainRuntime.ts
 * reports the code as the result's errorCode, like a plugin error.
 */
export function knowledgeError(code:"CIVIL3D.INVALID_INPUT" | "CIVIL3D.OBJECT_NOT_FOUND" | "CIVIL3D.CONFLICT", message: string) {
  const error = new Error(message) as Error & { code: string };
  error.code = code;
  return error;
}

// ---------------------------------------------------------------- Civil 3D release

// AutoCAD release numbers (ACADVER) to the Civil 3D product year.
const RELEASE_YEARS: Record<string, string> = {
  "23.0": "2019", "23.1": "2020", "24.0": "2021", "24.1": "2022", "24.2": "2023", "24.3": "2024",
  "25.0": "2025", "25.1": "2026", "26.0": "2027",
};

/** "26.0s (Company Name)" -> "2027". Only the release is kept: ACADVER can include the licensee's company. */
export function releaseFromAcadver(acadver?: string | null): string | undefined {
  const match = /^(\d+\.\d+)/.exec(String(acadver ?? "").trim());
  if (!match) return undefined;
  return RELEASE_YEARS[match[1]] ?? `R${match[1]}`;
}

let releaseCache: { value: string; detected: boolean; at: number } | undefined;

/** The running Civil 3D release (e.g. "2027"), asked from the plugin once; falls back to CIVIL3D_RELEASE or 2027. */
export async function currentRelease(): Promise<string> {
  if (releaseCache && (releaseCache.detected || Date.now() - releaseCache.at < 60_000)) return releaseCache.value;
  try {
    const health = await withApplicationConnection(async (client) =>
      await client.sendCommand("getCivil3DHealth", {})) as { civil3dVersion?: string } | undefined;
    const detected = releaseFromAcadver(health?.civil3dVersion);
    if (detected) {
      releaseCache = { value: detected, detected: true, at: Date.now() };
      return detected;
    }
  } catch {
    // Civil 3D closed or the AI connection is off: use the fallback without caching it for long.
  }
  const fallback = process.env.CIVIL3D_RELEASE?.trim() || "2027";
  releaseCache = { value: fallback, detected: false, at: Date.now() };
  return fallback;
}

/** The release as last detected, without asking the plugin (CIVIL3D_RELEASE or 2027 until one was): for advice on a
 * failed call, which must not call Civil 3D again. */
export function cachedRelease(): string {
  return releaseCache?.value ?? (process.env.CIVIL3D_RELEASE?.trim() || "2027");
}

/** For tests. */
export function setReleaseForTesting(release: string | undefined) {
  releaseCache = release ? { value: release, detected: true, at: Date.now() } : undefined;
}

// ---------------------------------------------------------------- preferences

/** One standing rule from the user, stored in preferences.json as { preferences: Preference[] }. id is "pref-<n>". */
export interface Preference {
  id: string;
  rule: string;
  added: string;
  updated?: string;
}

/**
 * The well-formed entries of a preferences file (none when it doesn't exist). Throws CIVIL3D.CONFLICT when the file
 * isn't JSON, so a broken file is never treated as empty and overwritten.
 */
function readPreferences(file: string): Preference[] {
  return readPreferenceDocument(file).entries.filter(isPreference);
}

/** An entry this code can use: a string `id` and a string `rule`. */
function isPreference(entry: unknown): entry is Preference {
  return !!entry && typeof entry === "object"
    && typeof (entry as Preference).id === "string" && typeof (entry as Preference).rule === "string";
}

/**
 * The whole preferences file: its top-level object and every entry of its `preferences` list, recognised or not.
 * Throws CIVIL3D.CONFLICT when the file isn't JSON.
 */
function readPreferenceDocument(file: string): { document: Record<string, unknown>; entries: unknown[] } {
  if (!existsSync(file)) return { document: {}, entries: [] };
  let parsed: unknown;
  try {
    parsed = JSON.parse(readFileSync(file, "utf8").replace(/^﻿/, ""));
  } catch (error) {
    throw knowledgeError("CIVIL3D.CONFLICT", `${file} doesn't parse (${(error as Error).message}); it isn't rewritten. Fix it by hand (it is plain JSON).`);
  }
  const document = parsed && typeof parsed === "object" && !Array.isArray(parsed) ? parsed as Record<string, unknown> : {};
  return { document, entries: Array.isArray(document.preferences) ? document.preferences as unknown[] : [] };
}

/** The user's preferences (civil3d_preferences action=list, and knowledgeBriefing.ts). Throws if the file is broken. */
export function listPreferences(): Preference[] {
  return readPreferences(preferencesFile());
}

/** A copy of a file that doesn't parse (<file>.unreadable-<date> <time>), kept before refusing to change it. */
function keepUnreadableCopy(file: string): string | undefined {
  try {
    const { date, time } = localStamp();
    const copy = `${file}.unreadable-${date} ${time}`;
    copyFileSync(file, copy);
    return copy;
  } catch {
    return undefined;
  }
}

/** Re-reads preferences.json under its lock, applies the change and writes it back (the version before kept). */
function changePreferences<T>(work: (preferences: Preference[]) => { result: T; save?: Preference[] }): Promise<T> {
  const file = preferencesFile();
  return withFileLock(file, () => {
    let read: { document: Record<string, unknown>; entries: unknown[] };
    try {
      read = readPreferenceDocument(file);
    } catch (error) {
      const copy = keepUnreadableCopy(file);
      throw knowledgeError("CIVIL3D.CONFLICT", `${(error as Error).message}${copy ? ` A copy of it is kept at ${copy}.` : ""}`);
    }
    const preferences = read.entries.filter(isPreference);
    const { result, save } = work(preferences);
    if (save) {
      // Entries this code doesn't recognise (a numeric id, `text` instead of `rule`) and other top-level keys are kept
      // where they were (2026-12-10, from the server audit: they were dropped without a word on the next change, as
      // practices.ts never did). `save` holds the same objects as `preferences`, so a kept one stays in its place.
      const kept = new Set<unknown>(save);
      const entries = read.entries.filter((entry) => !isPreference(entry) || kept.has(entry));
      entries.push(...save.filter((preference) => !read.entries.includes(preference)));
      keepBackup(file);
      writeAtomically(file, `${JSON.stringify({ ...read.document, preferences: entries }, null, 2)}\n`);
    }
    return result;
  });
}

const oneLine = (value: string) => value.replace(/[\r\n]+/g, " ").trim();

type PreferenceResult = { success: boolean; action: string; preference: Preference; note?: string; path?: string };

/**
 * Adds a preference as "pref-<next>" (newlines folded to one line). Same rule again (any case) is "unchanged".
 * Throws INVALID_INPUT when empty or not general (job data). Writes preferences.json.
 */
export async function addPreference(rule: string) {
  const text = oneLine(rule);
  if (!text) throw knowledgeError("CIVIL3D.INVALID_INPUT", "The preference is empty.");
  checkGeneral("preference", text);
  return changePreferences<PreferenceResult>((preferences) => {
    const duplicate = preferences.find((preference) => preference.rule.toLowerCase() === text.toLowerCase());
    if (duplicate) return { result: { success: true, action: "unchanged", preference: duplicate, note: "That preference already exists." } };
    const next = Math.max(0, ...preferences.map((preference) => Number(preference.id.replace(/\D/g, "")) || 0)) + 1;
    const preference: Preference = { id: `pref-${next}`, rule: text, added: new Date().toISOString() };
    return { result: { success: true, action: "added", preference, path: preferencesFile() }, save: [...preferences, preference] };
  });
}

/** Rewrites one preference's rule and stamps `updated`. Throws INVALID_INPUT (empty, job data) or OBJECT_NOT_FOUND. */
export async function updatePreference(id: string, rule: string) {
  const text = oneLine(rule);
  if (!text) throw knowledgeError("CIVIL3D.INVALID_INPUT", "The preference is empty.");
  checkGeneral("preference", text);
  return changePreferences<PreferenceResult>((preferences) => {
    const preference = preferences.find((candidate) => candidate.id === id);
    if (!preference) throw knowledgeError("CIVIL3D.OBJECT_NOT_FOUND", `No preference with id '${id}'. Use action=list to see them.`);
    preference.rule = text;
    preference.updated = new Date().toISOString();
    return { result: { success: true, action: "updated", preference }, save: preferences };
  });
}

/**
 * Removes one preference from preferences.json (the version before is kept in preferences.backups\). Preferences are
 * the user's own rules, so unlike lessons they can be removed (the AI is told to ask the user first).
 */
export async function removePreference(id: string) {
  return changePreferences<PreferenceResult>((preferences) => {
    const preference = preferences.find((candidate) => candidate.id === id);
    if (!preference) throw knowledgeError("CIVIL3D.OBJECT_NOT_FOUND", `No preference with id '${id}'. Use action=list to see them.`);
    return { result: { success: true, action: "removed", preference }, save: preferences.filter((candidate) => candidate.id !== id) };
  });
}

// ---------------------------------------------------------------- lessons

/** One lesson: a line of lessons.jsonl ("lesson-<n>") or of the seed file shipped in skills\ (source "seed"). */
export interface Lesson {
  id: string;
  lesson: string;
  /** API names, tools or subjects this lesson is about (e.g. "CogoPoint.LabelLocation", "labels"). */
  topics: string[];
  civil3d_release: string;
  added: string;
  source: "seed" | "learned";
}

interface LessonLine { text: string; lesson?: Lesson }

/** Every non-empty line of a lessons file, each with its lesson when it is one (a bad line is kept as text, not fatal). */
function readLessonLines(file: string | undefined, source: Lesson["source"]): LessonLine[] {
  if (!file || !existsSync(file)) return [];
  return readFileSync(file, "utf8").replace(/^﻿/, "").split(/\r?\n/)
    .filter((line) => line.trim())
    .map((text) => {
      try {
        const parsed = JSON.parse(text) as Partial<Lesson> | null;
        if (!parsed || typeof parsed !== "object" || typeof parsed.id !== "string" || typeof parsed.lesson !== "string") return { text };
        const topics = Array.isArray(parsed.topics) ? parsed.topics.filter((topic): topic is string => typeof topic === "string") : [];
        return { text, lesson: { ...parsed, topics, civil3d_release: String(parsed.civil3d_release ?? ""), added: String(parsed.added ?? ""), source } as Lesson };
      } catch {
        return { text };
      }
    });
}

const readJsonl = (file: string | undefined, source: Lesson["source"]): Lesson[] =>
  readLessonLines(file, source).flatMap((line) => (line.lesson ? [line.lesson] : []));

/** Seed lessons first, then the learned ones; lines that aren't lessons are skipped. */
export function allLessons(): Lesson[] {
  return [...readJsonl(seedLessonsFile(), "seed"), ...readJsonl(lessonsFile(), "learned")];
}

/** How many lines of the learned lessons file aren't lessons (skipped when reading; never removed). */
export function badLessonLines(): number {
  try {
    return readLessonLines(lessonsFile(), "learned").filter((line) => !line.lesson).length;
  } catch {
    return 0;
  }
}

const badLinesNote = (count: number) => (count
  ? { note: `${count} line${count === 1 ? "" : "s"} of ${lessonsFile()} ${count === 1 ? "isn't a lesson" : "aren't lessons"} (not JSON); skipped, and kept in the file.` }
  : {});

/** A warning for a lesson learned on another Civil 3D release (kept, but it may no longer apply). */
function versionNote(release: string, current: string) {
  return release === current ? undefined : `Learned on Civil 3D ${release}; you're running ${current}. Check it still applies.`;
}

function present(lesson: Lesson, current: string) {
  const note = versionNote(lesson.civil3d_release, current);
  return { ...lesson, ...(note ? { version_note: note } : {}) };
}

/**
 * Appends a lesson (civil3d_memory action=record) stamped with `release`. Needs at least one topic so it can surface
 * when relevant; the same text again (any case) is "unchanged". Throws INVALID_INPUT when empty, without topics or not
 * general. Rewrites lessons.jsonl whole (previous text + the new line) under its lock, after a backup.
 */
export async function recordLesson(lesson: string, topics: string[], release: string) {
  const text = oneLine(lesson);
  if (!text) throw knowledgeError("CIVIL3D.INVALID_INPUT", "The lesson is empty.");
  const cleanTopics = [...new Set(topics.map((topic) => oneLine(topic)).filter(Boolean))];
  if (cleanTopics.length === 0) {
    throw knowledgeError("CIVIL3D.INVALID_INPUT", "Give at least one topic (an API name, tool or subject) so the lesson can surface when relevant.");
  }
  checkGeneral("lesson", text, cleanTopics.join(" "));
  const file = lessonsFile();
  // Read again under the lock: another server may have added a lesson since (its id is then taken).
  return withFileLock(file, () => {
    const existing = allLessons();
    const duplicate = existing.find((candidate) => candidate.lesson.toLowerCase() === text.toLowerCase());
    if (duplicate) return { success: true, action: "unchanged", lesson: duplicate, note: "That lesson is already recorded." };
    const learned = existing.filter((candidate) => candidate.source === "learned");
    const next = Math.max(0, ...learned.map((candidate) => Number(candidate.id.replace(/\D/g, "")) || 0)) + 1;
    const entry = { id: `lesson-${next}`, lesson: text, topics: cleanTopics, civil3d_release: release, added: new Date().toISOString() };
    const previous = existsSync(file) ? readFileSync(file, "utf8") : "";
    keepBackup(file);
    writeAtomically(file, `${previous}${previous && !previous.endsWith("\n") ? "\n" : ""}${JSON.stringify(entry)}\n`);
    return { success: true, action: "recorded", lesson: { ...entry, source: "learned" as const }, path: file, ...badLinesNote(badLessonLines()) };
  });
}

/**
 * civil3d_memory action=search: scores each lesson by query words found in its topics (3 points) and its text (1),
 * best first, at most 50; no query returns every lesson. Each comes with a version note when from another release.
 */
export function searchLessons(query: string | undefined, current: string) {
  const terms = String(query ?? "").toLowerCase().split(/\s+/).filter(Boolean);
  const lessons = allLessons()
    .map((lesson) => {
      const topics = lesson.topics.join(" ").toLowerCase();
      const body = lesson.lesson.toLowerCase();
      const score = terms.length === 0 ? 1 : terms.reduce((total, term) => total + (topics.includes(term) ? 3 : 0) + (body.includes(term) ? 1 : 0), 0);
      return { lesson, score };
    })
    .filter((entry) => entry.score > 0)
    .sort((left, right) => right.score - left.score);
  return {
    query: query ?? null, count: lessons.length, lessons: lessons.slice(0, 50).map((entry) => present(entry.lesson, current)), ...badLinesNote(badLessonLines()),
  };
}

/**
 * Lessons whose topics appear in the given text (C# code about to run, or a failure's message), the ones naming the
 * most topics first. A topic counts only as a whole word (a plural "s" allowed): "Scale" inside
 * ScaleObjectsFromOtherDrawings, or "TargetType" in a pipe refusal's targetType, pulled in unrelated lessons (seen
 * live 2026-12-04). `minTopics` > 1 asks for a stronger match, as a failure's plain words need.
 */
export function lessonsRelevantTo(text: string, current: string, limit = 6, minTopics = 1) {
  const escape = (value: string) => value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  return allLessons()
    .map((lesson, index) => ({
      lesson,
      index,
      matches: new Set(lesson.topics
        .filter((topic) => topic.length >= 3 && new RegExp(`(?<![A-Za-z0-9_])${escape(topic)}s?(?![A-Za-z0-9_])`, "i").test(text))
        .map((topic) => topic.toLowerCase())).size,
    }))
    .filter((entry) => entry.matches >= minTopics)
    .sort((left, right) => right.matches - left.matches || left.index - right.index)
    .slice(0, limit)
    .map((entry) => present(entry.lesson, current));
}

/** Only lessons learned on the running release can be removed; seed lessons and other releases' lessons are kept. */
export async function removeLesson(id: string, current: string) {
  const file = lessonsFile();
  return withFileLock(file, () => {
    const lesson = allLessons().find((candidate) => candidate.id === id);
    if (!lesson) throw knowledgeError("CIVIL3D.OBJECT_NOT_FOUND", `No lesson with id '${id}'.`);
    if (lesson.source === "seed") throw knowledgeError("CIVIL3D.CONFLICT", "Built-in lessons can't be removed. Record a new lesson that corrects it.");
    if (lesson.civil3d_release !== current) {
      throw knowledgeError("CIVIL3D.CONFLICT", `This lesson was learned on Civil 3D ${lesson.civil3d_release} and is kept for that release. Record a new lesson for ${current} instead.`);
    }
    // Every other line stays as it was, lines that aren't lessons included.
    const remaining = readLessonLines(file, "learned").filter((line) => line.lesson?.id !== id).map((line) => line.text).join("\n");
    keepBackup(file);
    writeAtomically(file, remaining ? `${remaining}\n` : "");
    return { success: true, action: "removed", id };
  });
}
