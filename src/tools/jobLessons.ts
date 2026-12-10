// A job's Job Lessons folder (<shared folder>\projects\<slug>\Job Lessons): lessons that hold for ONE job only - how
// this job does a deliverable, the user's method and decisions for it - kept as readable Markdown documents the user can
// open and edit. Used by projectNotes.ts (civil3d_project_notes lessons, lesson_read, lesson_write, overview, search
// and the briefing on code results). Unlike User Knowledge (the user's own documents, never written by this tool), this
// folder is written here: one document per topic, replaced whole, the previous version kept in
// <name>.backups\ (keepBackup), under a lock so two AI apps don't lose each other's change. Job data is allowed here
// (that is the point); general how-to belongs in lessons and skills, which refuse job data. Never calls the plugin.
import { existsSync, mkdirSync, readFileSync, readdirSync, statSync } from "node:fs";
import path from "node:path";
import { isWindowsDeviceName, keepBackup, withFileLock, writeAtomically } from "../utils/atomicFiles.js";
import { jobDirectoryOf, longPath } from "./userKnowledge.js";

/**
 * Job lessons: lessons for one job, as Markdown documents in <shared folder>\projects\<slug>\Job Lessons\ (next to
 * User Knowledge). The AI reads the ones that apply before working on the job and writes them when the user wants a
 * lesson kept for this job only (instead of a general lesson or skill, and instead of short notes in the job database).
 *
 *   jobLessonsDirectoryOf, ensureJobLessonsDirectory   where they live (the folder is created when missing)
 *   listJobLessons                                     the documents, each with its title (first heading or line)
 *   lessonFile                                         a lesson's path from the name the AI gives, refusing anything else
 *   readJobLesson, writeJobLesson                      read one; create or replace one (old version kept)
 */

/** The folder's name inside the job's <slug>\ folder. */
export const JOB_LESSONS = "Job Lessons";
/** How a lesson's path is written in search hits. */
export const JOB_LESSONS_PREFIX = "<job lessons>\\";
/** Kinds of document a lesson can be. */
const LESSON_EXTENSIONS = new Set([".md", ".txt"]);
/** Largest lesson this tool writes or reads whole (200 000 characters). */
export const MAX_LESSON_CHARS = 200_000;
/** Largest lesson file read at all (listing titles, lesson_read, search): four bytes per character at most. */
const MAX_LESSON_BYTES = MAX_LESSON_CHARS * 4;
/** Older versions kept of each lesson. */
const KEEP_VERSIONS = 10;

/** <shared folder>\projects\<slug>\Job Lessons for a job database <slug>.db (not created here). */
export const jobLessonsDirectoryOf = (databaseFile: string) => path.join(jobDirectoryOf(databaseFile), JOB_LESSONS);

/** Creates the Job Lessons folder when it doesn't exist and returns it. */
export function ensureJobLessonsDirectory(databaseFile: string): string {
  const dir = jobLessonsDirectoryOf(databaseFile);
  if (!existsSync(longPath(dir))) mkdirSync(longPath(dir), { recursive: true });
  return dir;
}

/** One lesson document. */
export interface JobLesson {
  file: string;
  absolute: string;
  title: string;
  size: number;
  modified: string;
}

/** The first Markdown heading, else the first non-empty line, of a lesson's text (at most 200 characters). */
export function lessonTitle(text: string, fallback: string): string {
  const lines = text.replace(/^﻿/, "").split(/\r?\n/).map((line) => line.trim()).filter(Boolean);
  const heading = lines.find((line) => line.startsWith("#"));
  const title = (heading ?? lines[0] ?? "").replace(/^#+\s*/, "").trim();
  return (title || fallback).slice(0, 200);
}

/** The lesson documents directly in the folder (.md and .txt; backups folders and other files left out), by name. */
export function listJobLessons(folder: string): JobLesson[] {
  let entries;
  try {
    entries = readdirSync(longPath(folder), { withFileTypes: true });
  } catch {
    return [];
  }
  const lessons: JobLesson[] = [];
  for (const entry of entries) {
    if (!entry.isFile() || entry.name.startsWith("~$") || entry.name.startsWith(".")) continue;
    if (!LESSON_EXTENSIONS.has(path.extname(entry.name).toLowerCase())) continue;
    const absolute = path.join(folder, entry.name);
    try {
      const stat = statSync(longPath(absolute));
      const text = stat.size <= MAX_LESSON_BYTES ? readFileSync(longPath(absolute), "utf8") : "";
      lessons.push({ file: entry.name, absolute, title: lessonTitle(text, path.parse(entry.name).name), size: stat.size, modified: stat.mtime.toISOString() });
    } catch { /* removed or locked while listing */ }
  }
  return lessons.sort((a, b) => a.file.localeCompare(b.file));
}

const FORBIDDEN = /[<>:"/\\|?*\u0000-\u001f]/;

/**
 * The absolute path of the lesson named `name` (a file name, '.md' added when it has no extension, the
 * '<job lessons>\' prefix allowed) in `folder`. Throws for a path, a name Windows can't use, or another kind of file:
 * lessons are .md or .txt documents directly in the folder.
 */
export function lessonFile(folder: string, name: string): string {
  let wanted = name.trim();
  if (wanted.toLowerCase().startsWith(JOB_LESSONS_PREFIX)) wanted = wanted.slice(JOB_LESSONS_PREFIX.length);
  if (!wanted || FORBIDDEN.test(wanted) || wanted === "." || wanted === ".." || /[. ]$/.test(wanted)) {
    throw invalid(`'${name}' isn't a lesson file name: give a plain name such as "Daily field import.md" (no folders, none of < > : " / \\ | ? *).`);
  }
  // 2026-12-10, from the server audit: a Windows device name ("con") made a file nothing can open or remove, and a
  // name starting with "." or "~$" was saved but never listed or searched (listJobLessons skips those as hidden or
  // Office's temporary files).
  if (isWindowsDeviceName(wanted) || wanted.startsWith(".") || wanted.startsWith("~$")) {
    throw invalid(`'${name}' can't be a lesson's name: it is reserved by Windows or starts with "." or "~$", which are hidden. Give a plain name such as "Daily field import.md".`);
  }
  const extension = path.extname(wanted).toLowerCase();
  if (!extension) wanted = `${wanted}.md`;
  else if (!LESSON_EXTENSIONS.has(extension)) throw invalid(`Job lessons are .md or .txt documents; '${name}' is not.`);
  return path.join(folder, wanted);
}

function invalid(message: string) {
  const error = new Error(message) as Error & { code: string };
  error.code = "CIVIL3D.INVALID_INPUT";
  return error;
}

/** A lesson's text, in pieces when long (offset, maxChars). Throws OBJECT_NOT_FOUND naming the lessons there are. */
export function readJobLesson(folder: string, name: string, options: { maxChars?: number; offset?: number } = {}) {
  const absolute = lessonFile(folder, name);
  if (!existsSync(longPath(absolute))) {
    const names = listJobLessons(folder).map((lesson) => lesson.file);
    const error = new Error(`No job lesson '${path.basename(absolute)}' in ${folder}.${names.length ? ` There are: ${names.join("; ")}.` : " There are none yet."}`) as Error & { code: string };
    error.code = "CIVIL3D.OBJECT_NOT_FOUND";
    throw error;
  }
  // Sized before reading, with the listing's limit (2026-12-10, from the server audit): a very large file dropped into
  // the folder was read whole on lesson_read and on every search, blocking the server; search skips it (it throws).
  const stat = statSync(longPath(absolute));
  if (stat.size > MAX_LESSON_BYTES) {
    throw invalid(`'${path.basename(absolute)}' is ${stat.size} bytes, more than a job lesson can be (${MAX_LESSON_BYTES}); open it outside Civil 3D MCP or split it.`);
  }
  const text = readFileSync(longPath(absolute), "utf8").replace(/^﻿/, "");
  const maxChars = Math.max(1, Math.floor(options.maxChars ?? 50_000));
  const offset = Math.max(0, Math.floor(options.offset ?? 0));
  const end = offset + maxChars;
  return {
    file: path.basename(absolute), path: absolute, title: lessonTitle(text, path.parse(absolute).name), modified: stat.mtime.toISOString(),
    chars: text.length, offset, text: text.slice(offset, end), truncated: end < text.length, ...(end < text.length ? { nextOffset: end } : {}),
  };
}

/**
 * Creates or replaces a whole lesson document (UTF-8). A lesson that already exists is first copied to
 * <name>.backups\ (the newest 10 kept), so a replacement can be undone by hand. Runs under the file's lock.
 */
export async function writeJobLesson(folder: string, name: string, content: string) {
  const absolute = lessonFile(folder, name);
  const text = content.replace(/\r\n/g, "\n");
  if (!text.trim()) throw invalid("The lesson is empty; give its whole text in content (Markdown).");
  if (text.length > MAX_LESSON_CHARS) throw invalid(`The lesson is ${text.length} characters; split it into lessons of at most ${MAX_LESSON_CHARS}.`);
  mkdirSync(longPath(folder), { recursive: true });
  return withFileLock(absolute, () => {
    const existed = existsSync(longPath(absolute));
    const backup = existed ? keepBackup(absolute, KEEP_VERSIONS) : undefined;
    writeAtomically(absolute, text.endsWith("\n") ? text : `${text}\n`);
    return { file: path.basename(absolute), path: absolute, title: lessonTitle(text, path.parse(absolute).name), action: existed ? "replaced" : "created", ...(backup ? { previousVersion: backup } : {}) };
  });
}
