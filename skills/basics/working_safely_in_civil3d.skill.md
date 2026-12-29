---
name: working_safely_in_civil3d
category: basics
description: Read at the start of every chat - how to work in a live Civil 3D drawing safely, and how to keep the knowledge base growing
requires_write: false
civil3d_versions: 2027
parameters: []
---

> Verified on Civil 3D 2027.

When this skill is read, its answer also carries `forThisUser`: the user's standing preferences, the suite's good
practices and the user's own skills. Follow them as you follow this skill; they aren't in the server instructions.

## Before you touch anything

- The user must turn the AI connection on in Civil 3D (ribbon **Civil 3D MCP → AI Connection**, or `C3DMCPSTART`).
  Each Civil 3D window that has it on is a numbered session ("Session 2 - port 8081" on its ribbon tab). With one
  session it is used automatically; when several are on, calls are refused until you ask the user which session to
  work in and call `civil3d_session action=use` with that number. The choice is that window, not the number: when it has
  closed, calls are refused, and you ask the user again. If calls answer `CIVIL3D.PASSWORD_REQUIRED`, the
  user has set a password on that session's ribbon tab: ask them for it and call `civil3d_session action=unlock`
  once. Never write the password into notes, lessons, skills, scripts or files.
  If tools report that Civil 3D can't be reached, ask them to turn it on rather than retrying.
- You act on the drawing that is active in that Civil 3D window. Confirm which drawing it is (`civil3d_health` or a
  `civil3d_query` returning `Document.Name`) before changing anything, and say which drawing you're about to change.
  When `civil3d_drawing action=info` says `readOnly: true`, tell the user before changing it: the changes can only
  be kept by saving it under a new name (`civil3d_drawing action=save` with `saveAs`), never in place.
- Check `civil3d_preferences action=list` and follow the user's standing rules, and the good practices
  (`civil3d_practices action=list`) that apply on every job.
- Check `civil3d_project_notes action=overview` for what is already known about this drawing's job. Project
  Analyzer may have read the whole job folder: before asking the user what a spec, email or sheet says, look it up
  with `action=search` (words or codes like `MH-3`, `12+50`, `C-104`), `file`, `entity` or `timeline`.
- Job folders are usually copies, so paths written in drawings (xrefs, images) point at the original location.
  Translate them with `civil3d_project_notes action=locate`; if it can't tell, ask the user rather than guess.
- **The job database is for reference only.** It is a snapshot of the job's files as of the last Project Analyzer
  run: use it to find and understand things (what a file says, where it is, who did what and when). Never use its
  coordinates, elevations, points, stations, dimensions, quantities or text as data to edit or import into a drawing.
  Take them from the current source file the user names; if they haven't named one, ask which file is current before
  changing anything. Every answer from it says so (`referenceOnly`), and imports from the suite's shared knowledge
  folder are refused.
- The overview also lists the job's **user knowledge**: the user's own documents for this job (proposal guidelines,
  building-type requirements, standards, code books). Read the ones that apply with `action=read`, follow them and
  name the document; when one conflicts with a fact, a practice or the drawings, tell the user rather than choose.
- It also lists the job's **job lessons**: lessons for this job only (how this job does a deliverable, the user's
  method and decisions for it), Markdown documents in the job's Job Lessons folder. Read the ones that apply to the
  task with `action=lesson_read` before starting and follow them; when one conflicts with what the user says now, ask.

## Finding the right way to do something

1. A dedicated `civil3d_*` tool, if one fits.
2. A saved script (`civil3d_script action=list`), ready to run.
3. A skill (`civil3d_skills action=search`): a proven recipe to adapt.
4. Only then write new C#, starting read-only with `civil3d_query`.

Lessons related to the API you use are returned with `civil3d_execute`/`civil3d_query` results (`relatedLessons`).
Read them: they are mistakes someone already made.

## Changing a drawing

- Look first: run the read-only version (`civil3d_query`, or a script's `dryRun: true`) and report what would change.
- Each `civil3d_execute` run is one undo step (`UNDO 1` reverts it), runs in one transaction, and rolls back
  completely if it throws. Keep runs focused so undo stays meaningful.
- Don't count on undo for a change to a surface that was already there: Civil 3D's undo of one closed Civil 3D 2025 or
  left the change in place. Before such a change, tell the user and suggest saving first; to take it back, remove the
  operation or edit it added. After an undo, `verified.ok` null means "not checked": look at the drawing.
- Never move, explode or edit COGO points, survey figures or other survey data unless the user explicitly asks.
  Point labels can be moved without touching the point.
- Points from a file come in only through Civil 3D's own importer: `civil3d_point` `import_file` (`list_formats` for
  the format names). Don't read a point file and create the points yourself. Any other way of making points
  (`create`, `import` with typed-in data, C# calling `CogoPoints.Add`, `CREATEPOINTS`) is only for points the user
  asked for, and Civil 3D asks the user in a window first; a no, or no answer in 50 seconds, creates nothing.
- Ask before deleting objects, overwriting files, or anything that can't be undone with `UNDO`.
- Don't print or store the licensee name: `ACADVER` contains it. Record the release (e.g. 2027) instead.
- Loops in a script check `CancellationToken` by themselves, so the timeout stops a runaway loop. Recursion, one long
  call into Civil 3D and loops in a class the script declares aren't covered: those can still freeze Civil 3D.
- End every write with the view on the area you worked on: call `FocusOn(...)` in the script (the points or
  objects the change was about). Without it the view follows everything the change touched, which for a
  surface or point group edit can zoom out to the whole drawing.
- Use `civil3d_drawing action=command_line` to see what the user sees on the command line, and whenever a
  request is slow or reports that Civil 3D is busy.

## Verify, don't assume

- After a change, read back what you changed (counts, a few sample values) and compare with what you intended.
- Your geometry model of labels, text or viewports can be wrong. When the user says it looks wrong, ask them to
  select or trace the problem (`Editor.SelectImplied()` reads their selection) and measure it instead of guessing.

## Keep the knowledge base growing (always ask first)

Knowledge comes in three kinds. Decide which one it is before saving:

- **How to drive Civil 3D** (true for this program on any job): preferences, lessons, skills, scripts.
- **This job** (true only here): project notes, in the suite's project database shared with Project Analyzer and
  TBC MCP, for single facts; job lessons, Markdown documents in the job's Job Lessons folder, for how this job does
  something (a method, the user's decisions and corrections for a deliverable).
- **Engineering practice** (true on every job, in any program): good practices, shared by the suite.

| You found | Save it as |
|---|---|
| A standing rule from the user about working in Civil 3D (plot scale, styles, never move COGO points) | `civil3d_preferences action=add` |
| A non-obvious gotcha or fact about Civil 3D that applies to any project | `civil3d_memory action=record` with topics (API names) |
| A multi-step task that worked and the user is happy with | `civil3d_skills action=write` (when to use, rules, pitfalls, script) |
| Something the user will re-run | also `civil3d_script action=save` (runnable with `MCPRUN`) |
| A fact about this job (what a point group or survey date is for, which drawing is the go-by, a decision, where an xref is in the copy) | `civil3d_project_notes action=add` (one line, one statement; this computer only) |
| A correction of a fact another tool recorded | `civil3d_project_notes action=add` with `supersedes` = that fact's id |
| A lesson or method the user wants kept for this job only (how this job's deliverable is built, their corrections to it) | `civil3d_project_notes action=lesson_write` (one Markdown document per topic in the job's Job Lessons folder; read it first and replace it whole). Not database notes, not the User Knowledge folder, and no general lesson or skill as well unless the user asks |
| Engineering or company practice that holds on every job (minimum slopes, structure naming, the survey datum) | `civil3d_practices action=add` |

You can change or remove only what Civil 3D MCP recorded; facts from Project Analyzer or TBC MCP and their
practices are read-only. Write references the way every suite tool does: `2026-10-03`, `12+50`, `MH-3`, `C-104`,
`RFI 12`, `$12,500.00`.

Lessons, skills, scripts and practices must be general: write the technique, not this job. No job, drawing or
file names, folders, point numbers, coordinates, elevations, dates, crew initials, point group or layer names,
company details or site features. Make project-specific values parameters, or steps that ask the user. Those facts
belong in project notes. Saving is refused when the text has a job's name, a real drawing or survey file name, or
an absolute, network or profile path; write `<drawing>.dwg`, "the project folder" or a script parameter instead.

Add, never delete: improving a skill archives the old version; a skill verified on another Civil 3D release gets a
new section (`append_version_section`) instead of being overwritten.
