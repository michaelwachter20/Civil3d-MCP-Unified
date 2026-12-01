// Guards the job's Job Lessons folder (src/tools/jobLessons.ts, projectNotes.ts): lessons for one job kept as Markdown
// documents in <shared folder>\projects\<slug>\Job Lessons\ - listing, reading, writing (old version backed up), refusing
// paths and other kinds of file, showing them in overview, list, search and the briefing, and that User Knowledge's
// "files elsewhere" doesn't count them. Uses a copy of tests/fixtures/fixture.db in temp folders.

import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  listProjectFiles, listProjectLessons, listProjectNotes, projectNotesOnce, projectOverview, readProjectLesson, resetProjectNotesAnnouncements,
  searchProject, setActiveDrawingResolverForTesting, writeProjectLesson,
} from "../src/tools/projectNotes.js";
import { invalidateJobIndex } from "../src/tools/projectDb.js";
import { lessonFile, lessonTitle } from "../src/tools/jobLessons.js";
import { buildServerInstructions } from "../src/serverInstructions.js";
import { SCRIPTING_DOMAIN_DEFINITION } from "../src/tools/domains/scriptingDomain.js";

const FIXTURES = join(import.meta.dirname, "fixtures");
const ELM = "Elm Street Drainage";
const ELM_DRAWING = "C:\\Jobs\\Elm Street\\Drawings\\C-104.dwg";
const LESSON = "# Culvert headwall sheets\n\nUse the headwall detail from C-104 and label each headwall with its MH-3 style name.\n";

describe("job lessons (the job's Job Lessons folder)", () => {
  let root: string;
  let drawing: string | undefined;
  const previous = process.env.PROJECT_KNOWLEDGE_DIR;
  const projects = () => join(root, "projects");
  const jobDir = () => join(projects(), "elm-street-drainage");
  const lessons = () => join(jobDir(), "Job Lessons");

  beforeEach(() => {
    root = mkdtempSync(join(tmpdir(), "civil3d-job-lessons-"));
    process.env.PROJECT_KNOWLEDGE_DIR = root;
    mkdirSync(projects(), { recursive: true });
    copyFileSync(join(FIXTURES, "fixture.db"), join(projects(), "elm-street-drainage.db"));
    drawing = undefined;
    setActiveDrawingResolverForTesting(async () => drawing);
    invalidateJobIndex();
    resetProjectNotesAnnouncements();
  });

  afterEach(() => {
    setActiveDrawingResolverForTesting(undefined);
    invalidateJobIndex();
    if (previous === undefined) delete process.env.PROJECT_KNOWLEDGE_DIR; else process.env.PROJECT_KNOWLEDGE_DIR = previous;
    rmSync(root, { recursive: true, force: true });
  });

  it("creates the empty folder when listed and says how to use it", async () => {
    const listed = await listProjectLessons(ELM);
    expect(listed.jobLessonsFolder).toBe(lessons());
    expect(existsSync(lessons())).toBe(true);
    expect(listed.lessons).toEqual([]);
    expect(listed.hint).toMatch(/lesson_write/);
    expect(listed.hint).toMatch(/don't also make a general lesson or skill/);
  });

  it("writes, lists and reads a lesson; replacing it keeps the old version", async () => {
    const created = await writeProjectLesson("Headwall sheets", LESSON, ELM);
    expect(created).toMatchObject({ success: true, file: "Headwall sheets.md", title: "Culvert headwall sheets", action: "created" });
    expect(readFileSync(join(lessons(), "Headwall sheets.md"), "utf8")).toBe(LESSON);

    const listed = await listProjectLessons(ELM);
    expect(listed.lessons.map((lesson) => [lesson.file, lesson.title])).toEqual([["Headwall sheets.md", "Culvert headwall sheets"]]);

    const read = await readProjectLesson("<job lessons>\\Headwall sheets.md", ELM);
    expect(read).toMatchObject({ project: ELM, file: "Headwall sheets.md", title: "Culvert headwall sheets", truncated: false });
    expect(read.text).toBe(LESSON);
    const piece = await readProjectLesson("Headwall sheets", ELM, { offset: 2, maxChars: 7 });
    expect(piece).toMatchObject({ text: "Culvert", truncated: true, nextOffset: 9 });

    const replaced = await writeProjectLesson("Headwall sheets.md", "# Culvert headwall sheets\r\n\r\nRevised: use C-105.", ELM);
    expect(replaced.action).toBe("replaced");
    expect(replaced.previousVersion).toBeTruthy();
    expect(readFileSync(replaced.previousVersion!, "utf8")).toBe(LESSON);
    expect(readFileSync(join(lessons(), "Headwall sheets.md"), "utf8")).toBe("# Culvert headwall sheets\n\nRevised: use C-105.\n");
    // The backups folder is not a lesson.
    expect((await listProjectLessons(ELM)).lessons.map((lesson) => lesson.file)).toEqual(["Headwall sheets.md"]);
  });

  it("refuses folders, other kinds of file and empty lessons, and names the lessons there are", async () => {
    for (const name of ["..\\secret.md", "sub/lesson.md", "C:\\temp\\x.md", "a:b.md", "lesson.md.", "notes.docx"]) {
      await expect(writeProjectLesson(name, LESSON, ELM)).rejects.toMatchObject({ code: "CIVIL3D.INVALID_INPUT" });
    }
    await expect(writeProjectLesson("blank", "  \n", ELM)).rejects.toMatchObject({ code: "CIVIL3D.INVALID_INPUT" });
    await writeProjectLesson("Headwall sheets", LESSON, ELM);
    await expect(readProjectLesson("Pond outlet", ELM)).rejects.toMatchObject({ code: "CIVIL3D.OBJECT_NOT_FOUND", message: expect.stringMatching(/Headwall sheets\.md/) });
    // Nothing was written outside the folder, and nothing but the one lesson inside it.
    expect(readdirSync(jobDir()).filter((name) => !["Job Lessons", "User Knowledge"].includes(name))).toEqual([]);
    expect(readdirSync(lessons())).toEqual(["Headwall sheets.md"]);
  });

  it("names lessons from their first heading, else the first line", () => {
    expect(lessonTitle("\uFEFF\n## Pond outlet\ntext", "x")).toBe("Pond outlet");
    expect(lessonTitle("plain first line\nmore", "x")).toBe("plain first line");
    expect(lessonTitle("", "fallback")).toBe("fallback");
    expect(lessonFile("C:\\L", "Notes.txt")).toBe(join("C:\\L", "Notes.txt"));
  });

  it("shows lessons in list, overview, search and the first briefing; User Knowledge doesn't count them", async () => {
    await writeProjectLesson("Headwall sheets", LESSON, ELM);
    writeFileSync(join(lessons(), "~$Headwall sheets.md"), "lock");

    expect((await listProjectNotes(ELM)).jobLessons).toEqual([expect.objectContaining({ file: "Headwall sheets.md" })]);
    const overview = await projectOverview(ELM);
    expect(overview.jobLessons).toMatchObject({ folder: lessons(), lessons: [{ file: "Headwall sheets.md", title: "Culvert headwall sheets" }] });

    const found = await searchProject("headwall detail", ELM);
    expect(found.hits[0]).toMatchObject({ path: "<job lessons>\\Headwall sheets.md", part: "Culvert headwall sheets", jobLesson: true });
    expect(found.jobLessonsHint).toMatch(/lesson_read/);

    const files = await listProjectFiles(ELM);
    expect(files.elsewhere ?? []).toEqual([]);

    drawing = ELM_DRAWING;
    const briefing = await projectNotesOnce();
    expect(briefing?.jobLessons).toEqual({ count: 1, lessons: [{ file: "Headwall sheets.md", title: "Culvert headwall sheets" }] });
    expect(briefing?.hint).toMatch(/jobLessons are this job's own lessons/);
  });

  it("is in the tool and the server instructions", () => {
    const tool = SCRIPTING_DOMAIN_DEFINITION.exposures.find((exposure) => exposure.toolName === "civil3d_project_notes")!;
    expect(tool.resolveAction({ action: "lesson_write", file: "x", content: "y" }).action).toBe("project_lesson_write");
    expect(tool.supportedActions).toEqual(expect.arrayContaining(["project_lessons", "project_lesson_read", "project_lesson_write"]));
    expect(tool.description).toMatch(/Job Lessons/);
    expect(buildServerInstructions()).toMatch(/Job Lessons folder/);
  });
});
