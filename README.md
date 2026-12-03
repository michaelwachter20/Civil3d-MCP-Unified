<div align="center">
  <h1>Civil 3D MCP Unified</h1>

  <p><strong>Let an AI assistant drive a live Autodesk Civil 3D 2027 drawing with the full AutoCAD and Civil 3D .NET API.</strong></p>
  <p>200+ tested tools for everyday work, live C# for everything else, and saved scripts for the tasks you repeat.</p>

  [![Node.js](https://img.shields.io/badge/Node.js-22.15%2B-339933?logo=nodedotjs&logoColor=white)](https://nodejs.org)
  [![TypeScript](https://img.shields.io/badge/TypeScript-5.8-3178C6?logo=typescript&logoColor=white)](https://www.typescriptlang.org)
  [![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
  [![MCP SDK](https://img.shields.io/badge/MCP%20SDK-1.32-blueviolet)](https://modelcontextprotocol.io)
  [![Civil 3D](https://img.shields.io/badge/Civil%203D-2027-0696D7?logo=autodesk&logoColor=white)](https://www.autodesk.com/products/civil-3d)
  [![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com)

  <p>
    <a href="#quick-start">Quick Start</a> •
    <a href="#code-execution-and-saved-scripts">Code Execution</a> •
    <a href="#working-alongside-the-ai">Working Alongside the AI</a> •
    <a href="#installation">Installation</a> •
    <a href="./docs/tools.generated.md">Tool Reference</a> •
    <a href="./docs/ARCHITECTURE.md">Architecture</a>
  </p>

</div>

---

## What Is This?

An [MCP](https://modelcontextprotocol.io) server and Civil 3D plugin that connect
AI assistants (Claude Code, Claude Desktop, Cursor, Cline…) to the drawing you
have open in **Civil 3D 2027**. The AI can read the drawing, run calculations, and
make changes while you watch.

It merges two open-source projects:

| From | What it contributes |
| --- | --- |
| [Sacred-G/Civil3D-mcp](https://github.com/Sacred-G/Civil3D-mcp) (base of this fork) | The MCP server, the Civil 3D plugin, 200+ fixed tools (alignments, surfaces, corridors, pipes, grading, QC, plan production, hydrology…), approvals for destructive actions, a serialized host queue, jobs, logging, and the HTTP bridge. |
| [barbosaihan/civil3d-mcp](https://github.com/barbosaihan/civil3d-mcp) | The Roslyn engine that compiles and runs AI-written C# inside Civil 3D, plus a library of C# templates. |

So the AI has three ways to get work done, from safest to most flexible:

1. **Fixed tools** for common, well-tested operations.
2. **Code execution**: C# with access to effectively the entire .NET API.
3. **Raw commands** (`acad_command`) for native command-line commands.

When a piece of C# proves useful, the AI can save it as a **named, parameterized
script** that it, or you through `MCPRUN`, can rerun later.

> [!IMPORTANT]
> **Tested only with Autodesk Civil 3D 2027 (English), Civil 3D build 13.9.1308 / AutoCAD R26.0.118,
> .NET runtime 10.0.12, on Windows 11.** It has not been tested with any other Civil 3D version, update,
> language pack or build, or with plain AutoCAD. Civil 3D 2026 and earlier can't load it (they use .NET 8).
> If you run it elsewhere, try it on a copy of a drawing first, and please report what you find.

```text
MCP client  <-- stdio ----------->  civil3d-mcp (Node.js)
HTTP client <-- HTTP :3000 ------>  civil3d-mcp (Node.js)
civil3d-mcp <-- JSON-RPC/TCP :8080 --> Civil3DMcpPlugin.dll --> Civil 3D 2027 API (+ Roslyn C#)
```

How the two halves work inside is in [docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md); the guide for changing the code
is [CLAUDE.md](./CLAUDE.md).

### What this fork adds

- **Civil 3D 2027 / .NET 10**: retargeted and rebuilt (2027 won't load 2025/2026 plugins).
- **Code execution**: `civil3d_execute` (write, approval-gated), `civil3d_query`
  (read-only), `acad_command`, `civil3d_skills`, and `civil3d_script`. See
  [Code Execution and Saved Scripts](#code-execution-and-saved-scripts).
- **A knowledge base that grows with use**: `civil3d_preferences` (your standing rules), `civil3d_memory`
  (lessons about the API), and skills and scripts the assistant can learn and version. See
  [Learning on the job](#learning-on-the-job).
- **Knows the job**: `civil3d_project_notes` reads the suite's project database, which Project Analyzer fills from
  the whole job folder, and adds notes to it; `civil3d_practices` holds the engineering practice shared with Project
  Analyzer and TBC MCP.
- **Saved scripts** stored as editable `.csx` files, runnable by the AI or by you with `MCPRUN`.
- **One AI change = one undo**: each write is a single `UNDO` step, and reads
  never add steps to your undo history.
- **The view follows the work**: after a change, Civil 3D pans to show it, so
  nothing happens off screen.
- **Several drawings at once**: scripts can read another open drawing or a `.dwg` on disk (read only), e.g. a
  finished "go-by", and `civil3d_drawing` can list and switch drawing tabs.
- **It can see what you're doing**: `civil3d_drawing action=command_line` returns the command line and recent
  commands, and AI requests never hang behind a running command.
- **Safer undo and crash guards**: UNDO refuses to revert your own work, and API calls known to crash Civil 3D
  are blocked in scripts in favor of safe helpers.

Everything else from upstream still applies: the compact tool surface (43 public
tools by default), local Autodesk help search (`civil3d_help`), native workflow
handlers, Claude Code and Claude Desktop installers, and the generated inventory in
[`docs/tools.generated.md`](./docs/tools.generated.md).

### Works on its own, better together

Civil 3D MCP is one of three tools that can share what they know about a job:
[Project Analyzer](https://github.com/michaelwachter20/project-analyzer) (reads a whole job folder) and TBC MCP
(Trimble Business Center). Each is installed, updated and used on its own: none needs another one installed,
running, or at a matching version. When they are on the same PC they meet in one shared folder
(`Documents\Project Knowledge`) and share it with no setup. No tool owns it: each keeps its own know-how in its own
subfolder (`civil3d\`, `tbc\`).

| Installed | What you get |
| --- | --- |
| Civil 3D MCP alone | All its Civil 3D tools; project notes in the job's project database (it creates the database when you link a job); good practices; the job's [User Knowledge](#user-knowledge-your-documents-for-a-job) documents in text, Word, Excel and PowerPoint, read directly |
| + Project Analyzer | Also every job document and every User Knowledge document (PDFs and scans too) searchable and readable, plus the people, timeline, checks and references the analyzer found, and `locate` for paths in a copied job folder |
| + TBC MCP | Notes either tool adds are seen by the other; good practices are shared |

---

## Code Execution and Saved Scripts

The 200+ fixed tools cover common Civil 3D work. Everything else the AutoCAD and
Civil 3D .NET APIs can do is reachable by letting the AI write C# that runs inside
Civil 3D. The Roslyn execution engine and the skills library come from
[barbosaihan/civil3d-mcp](https://github.com/barbosaihan/civil3d-mcp) (MIT) and run on
this repo's serialized host queue, approval flow, and logging.

| Tool | What it does | Approval |
| --- | --- | --- |
| `civil3d_query` | Runs **read-only** C#: the transaction is always rolled back, and commands, saves, commits, and file writes are blocked. | Not required |
| `civil3d_execute` | Runs C# with **write** access. Commits on success, rolls back on any exception, and groups all changes into **one undo step**. | Required |
| `acad_command` | Runs a native command with its prompt responses, e.g. `["_.-LAYER","_M","C-ROAD",""]`. | Required |
| `civil3d_skills` | Lists, searches, and reads skills (built-in ones in [`skills/`](./skills), plus the user's own); `write`, `append_version_section` and `retire` let the assistant learn new ones. | Not required |
| `civil3d_preferences` | `list` / `add` / `update` / `remove` the user's standing rules, which are sent with every new chat. | remove |
| `civil3d_memory` | `record` / `search` / `remove` lessons tagged with API topics; matching lessons come back with code results. | remove |
| `civil3d_project_notes` | What is known about the drawing's job: `overview` / `search` / `file` / `entity` / `timeline` / `locate` / `latest` / `checks` / `changes` read the project database; `list` / `link` / `unlink` / `add` / `update` / `remove` / `files` manage Civil 3D MCP's own notes and folders. | remove |
| `civil3d_practices` | `list` / `search` / `add` / `update` / `remove` good practices shared by the suite (`practices.json`), sent with every new chat. | remove |
| `civil3d_script` | `save` / `list` / `get` / `run` / `delete` reusable scripts, `compile` to check code without running it, and `status`. | save, run, delete |

**Script globals:** `Document`, `CivilDoc`, `Database`, `Transaction`, `Editor`,
`ModelSpace`, `Args` (typed accessors for the call's `args` object), `Print(obj)`,
`Get<T>(id)`, `AddToModelSpace(entity)`, `FromHandle(hex)`, `IsWriteMode`,
`CancellationToken`. The common AutoCAD and Civil 3D namespaces are imported automatically. End a
script with `return new { ... };` to send results back as JSON.

**Script helpers:**

| Helper | What it does |
| --- | --- |
| `OpenDrawings` | The drawings open in this Civil 3D window (name, path, active). |
| `Reference(nameOrPath)` | Opens another open drawing, or a `.dwg` read in the background, **read only** (its transaction is always rolled back); `.Get<T>(id)`, `.ModelSpace`, `.CivilDoc`, `.Database`. Changes still go to the active drawing. |
| `FocusOn(min, max)` / `FocusOn(points)` / `FocusOn(ids)` | Names the area a write worked on; after the change the view zooms there (in or out). |
| `RemovePointGroup(name)` | Deletes a point group through the collection (`PointGroup.Erase()` leaves an empty slot in the display order). |
| `SectionSources(groupId)` | Reads a sample line group's sources safely (write mode). |
| `SetSectionSources(groupId, names, styleId)` | Turns sampling on for the named sources (write mode). Sample lines that existed before get no sections through the API, so they are recreated with their views by default. |

```csharp
// civil3d_query with args: { "layer": "C-TOPO*" }
var filter = new SelectionFilter(new[] { new TypedValue((int)DxfCode.LayerName, Args.GetString("layer")) });
var result = Editor.SelectAll(filter);
return new { count = result.Status == PromptStatus.OK ? result.Value.Count : 0 };
```

### Learning on the job

The assistant keeps what it learns on your PC, in the suite's shared folder (`Documents\Project Knowledge` by
default, or `PROJECT_KNOWLEDGE_DIR`), so it improves with use instead of waiting for a new release. Knowledge comes in
three kinds, and each has its place:

- **How to drive Civil 3D** (true for this program on any job): preferences, lessons, skills and saved scripts.
  Only Civil 3D MCP uses them.
- **This job** (true only here): project notes, in the suite's **project database**, one SQLite file per job, shared
  with [Project Analyzer](https://github.com/michaelwachter20/project-analyzer) (which reads the whole job folder:
  every file's text, references, people, timeline and checks) and TBC MCP.
- **Engineering practice** (true on every job, in any program): good practices, shared by the same three tools.

| What | Where (in the shared folder) | How it grows |
| --- | --- | --- |
| **Preferences**: your standing rules for working in Civil 3D ("we plot at 1\" = 30'", "the hide group is Secondary Points") | `civil3d\preferences.json` | `civil3d_preferences action=add / update / remove` |
| **Lessons**: short, non-obvious facts about the Civil 3D API, tagged with the API names they're about (general, never project-specific) | `civil3d\memory\lessons.jsonl` | `civil3d_memory action=record / search` |
| **Skills**: how to do a task (when to use it, your rules, pitfalls, and the script) | `civil3d\skills\` | `civil3d_skills action=write` after a task works; `append_version_section`, `retire` |
| **Saved scripts**: ready-to-run programs | `civil3d\scripts\` | `civil3d_script action=save`; also runnable in Civil 3D with `MCPRUN` |
| **Project knowledge**: everything about one job: what Project Analyzer read from the job folder, and notes the tools add (what its point groups are for, which drawing is the go-by, decisions made), matched to the job by folder | `projects\<job>.db` | `civil3d_project_notes action=overview / search / file / entity / timeline / locate` to read; `link / add / update / remove` for Civil 3D MCP's own notes |
| **User knowledge**: your own documents for one job (proposal guidelines, building-type requirements, a client's standards, design manuals, code books; subfolders are fine) | `projects\<job>\User Knowledge\` | Drop files in; `civil3d_project_notes action=files / read`, and `search` and `overview` include them. See [below](#user-knowledge-your-documents-for-a-job) |
| **Job lessons**: lessons for one job only (how its deliverable is built, the method and your corrections), one Markdown document per topic | `projects\<job>\Job Lessons\` | `civil3d_project_notes action=lessons / lesson_read / lesson_write`. See [below](#job-lessons-lessons-for-one-job) |
| **Good practices**: engineering and company practice for every job ("storm pipe minimum slope is 0.5%", "label structures MH-n") | `practices.json` | `civil3d_practices action=add / update / remove` |

- **Know-how stays general.** Every preference, lesson, skill, script and practice is checked before it's saved, and
  refused when it names a job (by its name or its folders), a drawing or survey file (`C-104.dwg`), an absolute or
  network path, or a folder in your profile. Facts about a job go in its project notes instead. A test runs the same
  check over every skill and lesson shipped in `skills\`. The check finds names and paths, not meaning: "the client
  wants a 6 ft fence" has no name in it, so read what the assistant wants to save before you say yes.

- **Every new chat starts informed.** Your preferences, the good practices and the list of your own skills are sent
  with the server's instructions, and the assistant first reads the built-in `working_safely_in_civil3d` skill.
- **The job comes to the assistant.** The first code result of a session in a drawing that belongs to a known job
  carries a short overview (key facts, high-severity checks, missing referenced files), and
  `civil3d_project_notes action=overview` shows the rest: newest facts, open questions, rules, people and
  practices. `search` finds words and codes (`MH-3`, `12+50`, `C-104`) in the text of every file Project Analyzer
  read; `file`, `entity` and `timeline` show one file, one person/structure/sheet/document, or the job's events.
- **Copied job folders.** Job folders are usually copies of a project kept elsewhere, so paths written in drawings
  (xrefs, images) still point at the original place. `civil3d_project_notes action=locate` says where such a file is
  in the copy, from the references Project Analyzer resolved, or that it isn't known.
- **The latest version of a file.** `civil3d_project_notes action=latest` (file: a name such as `C-101`; optional
  `near`) lists a file's versions in the job folder and their full paths, the latest last. It's built by Project
  Analyzer (table `intel_series`), and the go-by skills use it for "look at C-101 and do what we did there".
- **What to look at, and what changed.** `civil3d_project_notes action=checks` lists what Project Analyzer found
  worth a look (missing referenced files, RFIs without a reply, amounts that don't add up), high first, with their
  files; `severity`, `kind` and `limit` narrow it. `action=changes` lists requirement changes found in emails and
  documents ("going forward", "revised spec") and the file changes an update of the job folder found, newest first:
  the last 30 days by default, or `since` a date, or for one `file`.
- **Shared safely.** Reading the job's database opens it read-only; only `link`, `unlink` and the note actions write.
  While Project Analyzer is writing, a call waits a few seconds (the server keeps answering), then says the database
  is busy. A damaged database is never written: the answer says how to restore a backup (`python analyze.py restore`,
  or the newest copy in `projects\<job>.backups\`). For a job database Civil 3D MCP made itself, a checked copy is
  kept there before the first change of each day (the newest 3).
- **Each tool changes only its own.** Civil 3D MCP adds, changes and retires only its own notes, folders and
  practices; a fact from Project Analyzer or TBC MCP is corrected by adding a note that supersedes it. Removing
  retires an entry (hidden, kept, its id never reused). Nothing is deleted.
- **General and project knowledge stay apart.** Lessons, skills, scripts and practices are written to help on any
  project; a practice that names a job, its folders or its files is refused. Facts about one job go in its project
  database, which stays on your computer. No tool keeps copies of the job's files.
- **Lessons find themselves.** When the assistant runs code with `civil3d_execute` or `civil3d_query`, lessons whose topics
  appear in that code come back with the result (`relatedLessons`), and reading a skill returns the lessons related
  to it. The release ships with a set of seed lessons learned on real drawings.
- **Add, never delete.** Improving a skill or re-saving a script archives the previous version (`skills\_archive`,
  `scripts\_archive` in `civil3d\`), and saved scripts carry a `script_version` that goes up on each save. Retiring a skill or
  deleting a script moves it to the archive.
- **Versions are tracked.** Skills record the Civil 3D releases they were verified on (`civil3d_versions`), and lessons
  record the release they were learned on (the release only, never the licensee name). On a different release the
  assistant gets a note to verify before trusting them. A skill verified on another release is never overwritten:
  the new release's steps are added as their own section (`append_version_section`).
- **Your versions win.** A skill you write with the same name as a built-in one replaces it for you; retiring yours
  brings the built-in one back. Updates never overwrite your files.
- The assistant **asks before** saving, changing or removing anything. Learning only changes these files, never a
  drawing, so it doesn't use the drawing approval flow (removing a preference, lesson, note or practice still asks
  for approval).
- Everything except the project databases is plain text: open the files in Notepad to review or edit them. The
  databases use Node's built-in SQLite (Node.js 22.15 or newer); Project Analyzer's `kb.py` reads, exports and
  merges them.
- **Which folder.** The shared folder is the first of: `PROJECT_KNOWLEDGE_DIR`; `CIVIL3D_KNOWLEDGE_DIR` (its earlier
  name, still honoured); `Documents\Project Knowledge` if it exists; an earlier default that exists, used as it is
  (`Documents\Civil3DMcp-KnowledgeBase`, then `Documents\Civil3DMcp`); else `Documents\Project Knowledge`. No tool
  renames or moves it, because an older tool on the same PC would then lose it. An existing folder keeps working
  under its old name; to rename it, update every suite tool you use, close them, and rename the folder to
  `Project Knowledge`. Each tool finds it there on its next start.
- Until 2.4.0 Civil 3D MCP kept `preferences.json`, `memory\`, `skills\` and `scripts\` directly in the shared
  folder. On its first start after updating it moves each of them into `civil3d\` when `civil3d\` doesn't have it
  yet. Something it can't move (a file in use) is used where it is and moved on a later start. When both exist,
  `civil3d\` is used and the old one is left alone (`civil3d_health` and the server instructions mention it).
  Nothing is deleted.
- Until 2.4.0 reference files for a job went directly in `projects\<job>\`. They aren't read any more:
  `civil3d_project_notes action=files` lists them under `elsewhere`; move them into `projects\<job>\User Knowledge\`.
- Until 2.3.0 project notes were kept in `projects\<project>.json`. The first time a job is opened after updating,
  its notes, folders and name move into `projects\<project>.db` (each note keeps who wrote it and when) and the JSON
  file is renamed to `<project>.json.imported`.
- Keep the shared folder on a local disk: SQLite databases can't safely be shared over a network folder. To share
  a job with someone, use Project Analyzer's `kb.py export` / `merge`. To share saved scripts with a team, point the
  plugin's `CIVIL3D_SCRIPTS_DIR` at a shared folder; scripts run code inside Civil 3D, so only people you trust
  should be able to write there.

#### User knowledge: your documents for a job

Each job has a **User Knowledge** folder, `<shared folder>\projects\<job>\User Knowledge\`, for documents that
say how *this* job must be done: proposal guidelines, requirements for the building type, the client's standards,
design manuals, code books. Subfolders are fine. They aren't the job's files (those stay in the job folder).

- The folder is created, empty, the first time a tool lists or opens the job (`civil3d_project_notes action=list`,
  `overview`, `files`, `read`, or `link`). That is the only thing any tool writes there; nothing in it is ever
  changed, moved or deleted.
- `action=files` lists each document with `readByAnalyzer` (Project Analyzer has read it as it is now) and
  `readableHere` (Civil 3D MCP can read it itself). `action=read` (file, optional `maxChars`, default 20,000, and
  `offset`) returns its text: the text Project Analyzer stored, else read straight from the file (plain text, Word
  `.docx`, Excel `.xlsx`, PowerPoint `.pptx`), else a note that Project Analyzer reads it
  (`python analyze.py knowledge --project "<job>"`) or that the AI app can open the file itself. That last case is
  PDFs, scans, drawings and older Office formats.
- `search` covers them (hits marked `userKnowledge`), including documents Project Analyzer hasn't read yet that
  Civil 3D MCP can read itself; `overview` and the first code result of a session list them.
- The assistant follows a document that applies to the task and names it. When one conflicts with a fact, a
  practice or the drawings, it tells you rather than choosing.

#### Job lessons: lessons for one job

Some lessons hold for one job only: how this job's deliverable is built, the method you settled on, your
corrections to it. They are too long for one-line notes in the job database, they aren't your documents (User
Knowledge), and you don't want them as general lessons or skills. They go in the job's **Job Lessons** folder,
`<shared folder>\projects\<job>\Job Lessons\`, one Markdown document per topic that you can open and edit.

- `civil3d_project_notes action=lessons` lists them (file and title), `lesson_read` (file, optional `maxChars`,
  `offset`) returns one, and `lesson_write` (file: a plain name such as `Daily field import.md`; content: the whole
  document) creates or replaces one. Replacing keeps the previous version in `<name>.backups\` (the newest 10).
- `overview`, `list`, `search` (hits marked `jobLesson`) and the first code result of a session list them, and the
  assistant reads the ones that apply before working on the job. When one conflicts with what you say now, it asks.
- The assistant asks before writing one, updates the topic's document instead of adding pieces, and doesn't also make
  a general lesson or skill from it unless you ask. Job data is allowed here; it never goes in lessons or skills.

### Saved scripts for repetitive tasks

When a snippet works and the task is likely to come up again, the AI saves it with
`civil3d_script action=save` and gives it a name, description, mode (`write` or
`read`), and typed parameters. Scripts are compile-checked before they are saved,
and each one is stored as a plain, editable `.csx` file in
`Documents\Project Knowledge\civil3d\scripts` (override this with `CIVIL3D_SCRIPTS_DIR`). Later, the AI
reruns a script with `civil3d_script action=run`, or **you** run it from the Civil 3D
command line:

| Command | Purpose |
| --- | --- |
| `MCPRUN` | Prompts for a saved script name and its parameters (point parameters are picked in the drawing), then runs it. |
| `MCPSCRIPTS` | Lists the saved scripts. |

### Safety model

- Write operations use the protected-action flow: `civil3d_preview_action`, then
  `civil3d_request_approval`, then a retry with `approvalToken`. For a local
  sandbox only, `CIVIL3D_APPROVAL_MODE=disabled` removes those extra steps.
- A source-pattern sandbox blocks processes, networking, reflection, P/Invoke,
  the registry, file deletion, and calls into plugin internals.
  `acad_command` blocks SHELL, NETLOAD, AutoLISP, and similar commands in every word it sends (not just the first),
  the external commands of the `acad.pgp` Civil 3D uses (DEL, DIR, NOTEPAD, ... run Windows programs) and aliases of
  blocked commands; neither it nor a script may change the variables that decide which code Civil 3D trusts
  (SECURELOAD, TRUSTEDPATHS, ...). **This is a guardrail, not a security boundary**, so work on copies of important
  drawings.
- Calls known to **crash Civil 3D** are refused before the script runs, in every mode, with a pointer to the safe
  helper. Today that's `SampleLineGroup.GetSectionSources()`, which updates the group and crashes Civil 3D
  (`eNotOpenForWrite`) on a group opened for read; use `SectionSources` / `SetSectionSources`.
- **Points come in through Civil 3D's own importer.** `civil3d_point action=import_file` imports a point file with
  a Civil 3D point file format (`list_formats`), as Import Points does by hand. Any other way of making points
  (`create`, `import` with typed-in data, C# or a saved script that adds points, the CREATEPOINTS commands) first
  opens a window in Civil 3D that only you can answer; no answer in 50 seconds counts as no.
  `CIVIL3D_POINT_CREATION=off` refuses them without asking.
- **A misspelled style, layer or site name is refused**, with the names the drawing has, instead of quietly using the
  first style or the current layer.
- **Easy mistakes are guarded.** `civil3d_point action=transform` with no point numbers or group needs
  `allPoints: true`, and writing a report to a file (`civil3d_parcel action=export_report`, `civil3d_qc
  action=generate_report`) needs approval like any export.
- Scripts time out after 110 seconds (`CIVIL3D_SCRIPT_TIMEOUT_SECONDS`), or after the call's own `timeoutSeconds`
  (1 to 1800) for a known long job such as plotting many sheets; the server then waits that long too. Every loop in
  a script checks `CancellationToken` by itself, so the timeout stops a tight one. It can't stop recursion, one long
  call into Civil 3D, or a loop in a class the script declares; those can still freeze Civil 3D until the call
  returns. Even then a write that ran past its limit is **rolled back, never committed late**, so the AI isn't told
  "failed" about a change that lands afterwards. Files or plots it wrote stay.
- **`await` is refused** in scripts: they run on Civil 3D's main thread, where awaiting can freeze it for good.
- **A failed call says whether it ran** (`outcome`): `not_started` (nothing happened), `failed` (Civil 3D answered
  with an error and rolled the change back) or `unknown` (no answer came back: check the drawing before anything
  else, never just resend).
- **`civil3d_health` says what a running call is doing** (`currentStage`): waiting for Civil 3D to be idle, running
  the script, committing, plotting sheet 3 of 12. So a call that looks frozen can be told apart from one waiting for
  a command you have open.
- **Compile errors come with hints**: the closest member names when one is misspelt, and the namespace to add when a
  type isn't found.
- **Before a long or risky write**, the AI can pass `requireSaved: true` (nothing runs while the drawing has unsaved
  changes, so a freeze can't cost unsaved work) and `backup: true` (the saved DWG is copied to
  `%LOCALAPPDATA%\Civil3DMcpPlugin\backups` first; the newest 5 copies per drawing are kept). The AI's one-line
  description of a write appears on the command line as `[AI] ...` before it runs.
- **Writes are checked after the commit**: the dedicated tools re-read what they promised (a structure's rim, an
  alignment's style and layer, a pipe's connections) and say `verified: match`, or warn when the drawing differs.
- **You decide what the AI may do**: the ribbon's AI Permissions panel sets Read only, Edit (dedicated tools, no C#
  writes or AutoCAD commands) or Edit + C#, and Pause AI stops everything but its health check.
- **Every write says what it changed** (`changes`: added, modified, erased, read back from the drawing), and
  `preview: true` runs a write and rolls it back to show what it *would* change, with no approval needed.
- **The AI can see the drawing**: `civil3d_drawing action=view_image` sends it a picture of the current tab (the view,
  the extents or a window), for checking label overlaps and where things landed, cropped to the area asked for.
  Nothing in the drawing changes.
- **`civil3d_script action=api`** looks up the real Autodesk types and members (`query="Alignment StationOffset"`), so
  the AI doesn't have to guess an API name.

---

## Working Alongside the AI

The plugin is designed so you can keep Civil 3D open, and even keep working, while
the AI makes changes.

### Turning the AI connection on and off

The AI connection is **off** whenever Civil 3D starts; AI assistants can only reach a session after you turn
it on there.

- **Ribbon:** the **Civil 3D MCP** tab has an **AI Connection: ON / OFF** toggle, and under it a status line
  with a green dot and the session (**Session 1 - port 8080**) or a red dot (**Off**). **Details** shows what it's
  doing. **About** shows the version, who maintains it, what it is built on and the MIT license.
- **Commands:** `C3DMCPSTART` (on), `C3DMCPSTOP` (off), `C3DMCPSTATUS` (state), `C3DMCPABOUT` (about).
- Set `CIVIL3D_MCP_AUTOSTART=true` in the environment that launches Civil 3D to turn it on automatically
  whenever the plugin loads (the old behavior).
- On the AI side, Claude Desktop extensions can be switched off in **Settings → Extensions**, and Claude Code
  servers with `/mcp`.

### While it's on

- **No focus needed.** Requests arrive over a local socket, so Civil 3D can be
  behind other windows or minimized.
- **It acts on the active drawing** of the Civil 3D session that loaded the plugin.
  If you switch drawings while a request is queued, the request fails instead of
  writing to the wrong file.
- **Several Civil 3D windows.** Each window that turns the connection on is a numbered session on its own port
  (Session 1 on 8080, Session 2 on 8081, ... up to 10), shown on its ribbon tab. With one session the AI uses it
  automatically; with several it asks you which number to work in (`civil3d_session action=use`). That also lets a
  test copy of the plugin run in a second Civil 3D next to your working one.
- **Only the MCP server can drive it.** Turning the connection on makes a random session key, saved in a session
  file in your own Windows profile (`%LOCALAPPDATA%\Civil3DMcpPlugin\sessions`); every request must carry it, and the
  MCP server reads it by itself. Other programs and other Windows users on the PC that can't read your profile can't
  connect (a program running under your own account still could; nothing local can stop that). Turning the
  connection off deletes the key. The approval step is separate: it stops the AI changing the drawing by accident.
- **Optional password.** The ribbon's **Password (optional)** panel has a text box: type a password and press
  Enter (the box empties at once), and the line below shows **Password: ••••** with **Show/Hide**; **Clear** removes
  it. With a password set, an AI must unlock the session once with it (you give it the password; it calls
  `civil3d_session action=unlock`) before it can work in that Civil 3D; five wrong tries block unlocking for a minute.
  The password is kept encrypted for your Windows user (DPAPI) in `%LOCALAPPDATA%\Civil3DMcpPlugin`, so it stays set
  after Civil 3D restarts. Without a password, everything works as before. Note that a password you type into a chat
  stays in that chat's history.
- **You see when an AI starts.** The command line says `[AI] An AI assistant is working in this Civil 3D (session 1).`
  when one starts after a quiet spell (15 minutes), and notes unlocks and wrong passwords.
- **One change = one undo.** Each write from the AI (a fixed tool, `civil3d_execute`,
  or a saved script) is recorded as one undo group, so `UNDO 1` reverts exactly that change.
- **Reads leave no trace.** Read-only requests run on Civil 3D's main thread
  outside command context, so they don't add steps to your undo history.
  Set `CIVIL3D_READ_CONTEXT=command` to restore the old behavior.
- **Your commands come first.** If you're in the middle of a command (for example
  `LINE` waiting for a point), AI requests wait until you finish or cancel it. After
  `CIVIL3D_IDLE_WAIT_SECONDS` (default 30) they fail with `CIVIL3D.HOST_BUSY` instead of hanging, and work that
  never started is cancelled so it can't run later.
- **It can see the command line.** `civil3d_drawing action=command_line` returns the last command-line lines
  (oldest first, like F2), active commands, and recent command history, even while a request is stuck.
- **UNDO won't eat your work.** `civil3d_drawing action=undo` takes back only the AI's own changes (`steps` counts
  them) and says which. It refuses when you worked in the drawing after them: a command, Ctrl+Z, or an edit made
  without a command (the Properties palette, grips, the layer palette). It also refuses a change that ran AutoCAD
  commands, whose undo effect isn't known. `force=true` overrides once you agree.
- **Several drawings.** `civil3d_drawing action=list_open` lists the open drawings and `action=switch` changes the
  active tab. Scripts can read the others with `Reference(name)`, e.g. to compare against a finished go-by, while
  every change goes to the active drawing.
- **"Open C-101" opens the one you mean.** `civil3d_drawing action=open` (name, or a full path) looks in this order:
  1. **A drawing already open** that matches becomes the active tab, since you've usually opened what matters.
  2. **Otherwise the latest version** from the job's database: the DWG modified last, with or without "rev N", dates
     or "current" in its name. It's opened read-only when someone else has it open (the result says who).

  The result names the file and the older versions. If an open drawing isn't the newest on the drive, it says so
  once. When one name is used in several folders for different drawings (each phase's package), words about the
  folder pick one (`near: "phase 2 area b"`); otherwise the AI asks. The file must be inside the allowed folders:
  add the job folder to `CIVIL3D_FILE_ROOTS`.
- **The view follows the work.** After each write, the view pans to show what
  changed, and zooms out only if it doesn't fit. A script that names its area with `FocusOn(...)` zooms to that
  area instead, in or out. It doesn't move if the change is already visible. It's model space only. Type
  `C3DMCPFOLLOW` to turn it on or off, or set `CIVIL3D_FOLLOW_VIEW=false`.

---

## Autodesk Help in Chat

Agents can now answer Civil 3D how-to questions from the Autodesk Offline Help
installed on the user's machine. The `civil3d_help` tool auto-discovers Civil 3D
help under Program Files, builds a local search index, and returns:

- cleaned, version-matched Autodesk topic text with a canonical citation;
- useful screenshots and diagrams directly in the chat response;
- the best matching Autodesk tutorial video as a player resource;
- a direct MP4 link when the chat client cannot embed the player.

For example, an agent can search for grading guidance:

```json
{
  "action": "search",
  "query": "how do I create grading criteria?",
  "version": "2027"
}
```

Or request only matching videos:

```json
{
  "action": "search_videos",
  "query": "create grading criteria",
  "maxVideos": 2
}
```

The bundled 2027 catalog currently contains 47 Civil 3D tutorial videos. See the
[Autodesk grading-criteria video](https://help.autodesk.com/videos/hmdXBmbDrmD4RJG46g4xxLXnNrBqHIIC/video.mp4)
for an example. Topic and image retrieval remains local and works without the
Civil 3D drawing plugin; Autodesk-hosted video playback requires internet access.

The first topic query creates a compressed cache under
`%LOCALAPPDATA%\Civil3DMcp\help-index`. Later queries reuse that cache and full
topic retrieval is effectively immediate. See [Local Autodesk help search](#local-autodesk-help-search)
for configuration and additional examples.

---

## Quick Start

### Install from a release (no build tools needed)

Download `civil3d-mcp-unified-<version>.zip` from the
[Releases page](https://github.com/michaelwachter20/civil3d-mcp-unified/releases), extract it, and follow
its `INSTALL.md`. In short:

1. **Civil 3D plugin:** double-click `Install-Civil3DPlugin.cmd`. It installs the plugin as an Autodesk
   bundle in `%APPDATA%\Autodesk\ApplicationPlugins`, so Civil 3D 2027 loads it automatically (no `NETLOAD`)
   and shows a **Civil 3D MCP** ribbon tab. It also appears in **Windows Settings → Apps**; remove it there or
   with `Uninstall-Civil3DPlugin.cmd` (saved scripts and logs are kept). No admin rights needed.
2. **AI app:**
   - **Claude Desktop:** the installer offers to add the tools for you (needs Node.js 22.15+). Or install
     `civil3d-mcp-<version>.mcpb` via Settings → Extensions → Advanced settings → Install Extension: that needs no
     Node.js, because the extension runs on the Node.js built into Claude Desktop (Node 24 in current versions).
   - **Claude Code:** `claude mcp add --scope project civil3d-mcp -- node "<extracted>\mcp-server\server\index.js"`.
   - **Other MCP clients:** a stdio server running `node <extracted>\mcp-server\server\index.js`.
3. **Turn the AI connection on** when you want it: click **AI Connection** on the **Civil 3D MCP** ribbon tab
   (or type `C3DMCPSTART`). It's **off** every time Civil 3D starts. See
   [Turning the AI connection on and off](#turning-the-ai-connection-on-and-off).
4. Ask your AI app to run `civil3d_health`.

Maintainers build that zip with `npm run package:release` (needs the .NET 10 SDK and Civil 3D 2027 for the
plugin references). The command refuses to finish if any file contains the builder's user name or a local
user-profile path.

**Publishing a release** (push a tag, GitHub does the rest):

1. Bump the version: `npm version <x.y.z> --no-git-tag-version`, then `npm run version:sync`.
2. Add a `## v<x.y.z>` section to `CHANGELOG.md`; it becomes the release notes.
3. On the PC with Civil 3D, run `npm run plugin:prebuild`. GitHub's machines don't have Civil 3D, so the plugin is
   compiled here and committed in `prebuilt/Civil3DMcpPlugin` (this project's DLL and its open-source dependencies
   only; Autodesk's DLLs never leave your PC).
4. Commit and push, then push a tag `v<x.y.z>`. In GitHub Desktop: **History**, right-click the commit,
   **Create Tag...**, then **Push origin**.

The [Release workflow](.github/workflows/release.yml) then runs the tests, builds the zip with the prebuilt
plugin, runs the privacy and Autodesk-DLL checks, and publishes the GitHub Release with the zip attached. It stops
if the tag doesn't match `package.json` or the prebuilt plugin doesn't match the plugin source (step 3 skipped).

Alternatively, `npm run release:publish` builds and publishes from your PC using the
[GitHub CLI](https://cli.github.com/).

### Install from source (Claude Code / development)

1. Clone and build the Node side:

   ```bash
   git clone https://github.com/<your-account>/civil3d-mcp-unified.git
   cd civil3d-mcp-unified
   npm install
   npm run build
   ```

2. Build and `NETLOAD` the Civil 3D plugin:

   ```powershell
   dotnet build .\Civil3D-MCP-Plugin\Civil3DMcpPlugin.csproj -c Release
   ```

   The project finds the Autodesk DLLs in a default Civil 3D 2027 install
   (`C:\Program Files\Autodesk\AutoCAD 2027`, plus its `C3D` and `ACA`
   subfolders). For a different location, pass `/p:Civil3DInstallPath=...`.

3. Register Claude Code for this repo:

   ```powershell
   npm run claude:add
   ```

4. Open Civil 3D, load the plugin, and start asking for real work:
   - "Audit this drawing before design starts."
   - "Create a grading surface from this feature line."
   - "Delineate the watershed and estimate runoff."
   - "Publish the plan/profile sheets to PDF."

---

## Features

- **Live C# execution and saved scripts** covering effectively the entire AutoCAD and Civil 3D .NET API
- **Compact default MCP surface** with 43 public tools; every registered
  route remains internally callable or available as an opt-in alias
- **Local Autodesk help in chat** — version-matched topics, screenshots,
  diagrams, citations, and playable Civil 3D tutorial videos
- **Native workflow execution** for corridor QC, surface comparison, project startup, grading conversion, plan publish, data shortcuts, and hydrology pipelines
- **Full road design pipeline** — alignments, profiles, corridors, cross-sections, superelevation
- **Surface analysis** — elevation bands, slope distribution, aspect, watershed, cut/fill volumes
- **Pipe & pressure network** design, validation, and hydraulic analysis
- **Plan production** — sheet sets, Plan/Profile sheets, PDF export
- **QC checks** — alignment, profile, corridor, surface, pipe network, drawing standards
- **Quantity takeoff** — earthwork, corridor materials, pipe lengths, parcel areas, CSV export
- **Cost estimation** — pay items, material costs, construction estimates
- **Hydrology** — flow path tracing, watershed delineation, Rational Method runoff, time of concentration
- **Grading** — feature lines and grading criteria (Civil 3D's API doesn't reach grading groups)
- **COGO/Survey** — inverse, traverse, curve solve, survey databases, networks, points, setups, observations and figures
- **Storm & Sanitary Analysis (SSA)** integration and detention basin sizing
- **Intersection design** and corridor target mapping
- **Sight distance** calculations and AASHTO stopping sight distance checks
- **Assembly/subassembly** creation and editing

### Protected action flow

Destructive, file-writing, import/export, and other non-retryable drawing
mutations use a three-step policy flow:

1. Call `civil3d_preview_action` with the target `toolName`, `action`, and the
   exact parameters to validate the operation and learn whether approval is required.
2. If required, call `civil3d_request_approval` with the same values. It issues
   a short-lived, single-use token bound to the active drawing and those exact parameters.
3. Retry the target tool call with `approvalToken`. Changing the drawing,
   action, or parameters invalidates the token.

Set `CIVIL3D_APPROVAL_MODE=disabled` only for isolated local development or
test environments; production deployments should retain the default policy.

### Canonical tools and aliases

Aliases do not unlock extra Civil 3D capabilities. They are narrower convenience
names for actions already available through a canonical domain tool.

| Surface | Exposed tools | How to call an operation |
|---|---:|---|
| Default MCP client | 43 | Call a canonical domain tool and provide `action`. |
| MCP client with aliases enabled | 200+ | Use either canonical tools or specialized alias names. |
| HTTP `/execute` and orchestration | 200+ | All registered routes remain internally callable in either mode. |

For example, these calls are equivalent:

```json
{
  "tool": "civil3d_surface",
  "parameters": {
    "action": "volume_calculate",
    "baseSurface": "Existing Ground",
    "comparisonSurface": "Finished Grade"
  }
}
```

```json
{
  "tool": "civil3d_surface_volume_calculate",
  "parameters": {
    "baseSurface": "Existing Ground",
    "comparisonSurface": "Finished Grade"
  }
}
```

The compact default is recommended because it gives the model fewer overlapping
tool descriptions while preserving every operation. To expose all specialized
aliases, set this variable in the environment that starts the MCP server, then
restart the client connection:

```powershell
$env:CIVIL3D_ENABLE_TOOL_ALIASES = "true"
npm run start
```

For a client-managed server, put the variable in its MCP configuration:

```json
{
  "mcpServers": {
    "civil3d-mcp": {
      "command": "node",
      "args": ["C:/path/to/civil3d-mcp/build/index.js"],
      "env": {
        "CIVIL3D_ENABLE_TOOL_ALIASES": "true"
      }
    }
  }
}
```

Discover operations through the `civil3d://catalog/tools` MCP resource or
[`docs/tools.generated.md`](./docs/tools.generated.md). Canonical rows list
their supported actions; alias rows provide the corresponding convenience name.
Approval requirements are identical for canonical and alias calls.

---

## Architecture

```mermaid
flowchart LR
    Client["MCP Client\n(Claude / Cline / Cursor)"] <-->|"MCP stdio"| Server["civil3d-mcp\nNode.js"]
    HttpClient["Local HTTP Client"] -->|"HTTP :3000"| Server
    Server <-->|"JSON-RPC/TCP :8080"| Plugin

    subgraph Civil3D ["Autodesk Civil 3D"]
        Plugin["Civil3DMcpPlugin.dll\nTCP Listener"]
        Queue["Bounded Host Queue"]
        Write["Writes: command context\n+ undo group + doc lock"]
        Read["Reads: main-thread dispatcher\n(no undo step, no lock)"]
        Roslyn["Roslyn C# scripts"]
        API["Civil 3D 2027 .NET API"]

        Plugin --> Queue
        Queue --> Write --> API
        Queue --> Read --> API
        Roslyn -.-> Write
        Roslyn -.-> Read
    end
```

Every request goes through one bounded, serialized host gate, so only one
operation touches the drawing at a time. Writes run in Autodesk command context
with a document lock, one transaction, and an undo group, then the view moves to
show the result. Reads run on the AutoCAD main thread outside command context, so
they leave no undo history. They fall back to command context while a user command is
active. Nothing in Node.js touches the drawing directly.

---

## Requirements

| Component | Version |
|---|---|
| Node.js | 22.15+ (built-in SQLite and zstd for project notes). Not needed for the Claude Desktop extension (`.mcpb`), which uses Claude Desktop's own Node.js |
| Civil 3D | 2027 (AutoCAD 2027 requires .NET 10 plugins; 2025/2026 builds will not load). Tested only on 2027 English build 13.9.1308 |
| .NET SDK | 10.0, only to build the plugin from source (releases ship it prebuilt) |
| Civil 3D API refs | Licensed local installation or untracked reference directory |
| Visual Studio | 2026 (optional; VS 2022 cannot target AutoCAD 2027) |

---

## Installation

### 1 — Build the MCP Server (TypeScript)

```bash
git clone https://github.com/michaelwachter20/civil3d-mcp-unified.git
cd civil3d-mcp-unified
npm install
npm run build
```

### 1.5 — One-Line Claude Code Setup

From the repo root on Windows, this project-scoped command adds the MCP server to Claude Code and creates the repo `.mcp.json` entry automatically:

```powershell
claude mcp add --scope project --transport stdio civil3d-mcp -- powershell -NoProfile -ExecutionPolicy Bypass -File "$PWD\scripts\claude-bootstrap-and-run.ps1"
```

The registered launcher will automatically install npm dependencies and build the Node server the first time Claude starts it.

If you want a wrapper that does the install, build, and `claude mcp add` step for you immediately, run:

```powershell
npm run claude:add
```

Useful variants:

```powershell
npm run claude:add:user
npm run claude:print-add
```

### 1.6 — Claude Desktop Extension Package

Current Claude Desktop releases install MCP extensions from `.mcpb` files. The
former DXT format was renamed to MCPB, so the packaging command also emits a
byte-for-byte `.dxt` compatibility copy for older releases:

```powershell
npm run package:claude
```

Generated files are written to `dist/claude-desktop/` and include SHA-256
checksums. Install the `.mcpb` from **Claude Desktop > Settings > Extensions >
Advanced settings > Install Extension**. The package exposes installer fields
for the Civil 3D host and plugin port, alias mode, log level, and the local HTTP
bridge port (default `3000`).

### 2 — Build & Load the C# Plugin

**Prerequisites:** Civil 3D 2027, the .NET 10 SDK, and licensed local Civil 3D
managed API assemblies. This repository intentionally does not track or publish
Autodesk binaries.

```powershell
dotnet build .\Civil3D-MCP-Plugin\Civil3DMcpPlugin.csproj -c Release
# Output: Civil3D-MCP-Plugin\bin\Release\net10.0-windows\Civil3DMcpPlugin.dll
```

Each Autodesk DLL is resolved independently, and the first match wins:

1. `/p:Civil3DReferencesPath=<folder>`: one folder that holds all six DLLs.
2. `/p:Civil3DInstallPath=<folder>`: the AutoCAD install root, which defaults to
   `C:\Program Files\Autodesk\AutoCAD 2027`. The root, `C3D\`, and `ACA\`
   subfolders are all searched.
3. An untracked `C_References` folder next to the plugin project.

Keep the whole `bin\Release\net10.0-windows` folder together when you `NETLOAD`,
because the Roslyn (`Microsoft.CodeAnalysis*`) DLLs next to the plugin are required.

**Rebuilding while Civil 3D is open:** .NET can't unload a plugin, so Civil 3D
locks the DLL until it closes. To test a change without closing it, build into a
new folder and `NETLOAD` that copy in a fresh Civil 3D session:

```powershell
dotnet build .\Civil3D-MCP-Plugin\Civil3DMcpPlugin.csproj -c Release -o .\Civil3D-MCP-Plugin\bin\Release-test2
```

The required DLLs are:

```text
accoremgd.dll
AcDbMgd.dll
acmgd.dll
AecBaseMgd.dll
AeccDbMgd.dll
AeccPressurePipesMgd.dll
```

**Load into Civil 3D:**

| Method | Steps |
|---|---|
| **Bundle (recommended)** | `npm run package:release`, then run `Install-Civil3DPlugin.cmd` from the zip. Civil 3D loads it at startup and shows the **Civil 3D MCP** ribbon tab |
| **Manual (NETLOAD)** | Open Civil 3D → type `NETLOAD` → browse to `Civil3DMcpPlugin.dll` |

Loading the plugin does **not** turn the AI connection on; use the ribbon toggle or `C3DMCPSTART`
(or set `CIVIL3D_MCP_AUTOSTART=true`). These commands are available in the Civil 3D command line:

| Command | Description |
|---|---|
| `C3DMCPSTART` | Turn the AI connection on for this session (starts the JSON-RPC listener on port 8080) |
| `C3DMCPSTOP` | Turn the AI connection off |
| `C3DMCPSTATUS` | Show whether it's on, and what it's doing |
| `C3DMCPFOLLOW` | Toggle whether the view moves to show AI changes (on by default) |
| `C3DMCPABOUT` | Show the version, the maintainer, what it is built on and the MIT license (the ribbon's **About** button) |
| `MCPRUN` | Run a saved script by name, prompting for its parameters |
| `MCPSCRIPTS` | List saved scripts |

### 3 — Configure Your AI Client

**Recommended for Claude Code**

```powershell
npm run claude:add
```

That command registers the bootstrap launcher in Claude Code and keeps the repo self-contained. Use `npm run claude:print-add` if you want to inspect the exact `claude mcp add` command without modifying config.

**Claude Desktop** — install the generated `.mcpb` package. For source-based
development, `claude_desktop_config.json` remains supported:

```json
{
  "mcpServers": {
    "civil3d-mcp": {
      "command": "node",
      "args": ["C:/path/to/civil3d-mcp-unified/build/index.js"]
    }
  }
}
```

**Claude Code** — add via CLI:

```powershell
claude mcp add --scope project --transport stdio civil3d-mcp -- powershell -NoProfile -ExecutionPolicy Bypass -File "$PWD\scripts\claude-bootstrap-and-run.ps1"
```

Restart your client. When you see the **hammer icon**, the MCP connection is live.

> For Docker, npm publishing, environment variables, and alternate deployment paths see **[docs/DEPLOYMENT.md](./docs/DEPLOYMENT.md)**.

---

## Example Conversations

> *"What alignments are in this drawing and how long is each one?"*
> → `civil3d_alignment` → returns names, station ranges, lengths

> *"Run a full QC check on the corridor and give me a report."*
> → `civil3d_workflow` with `action: "corridor_qc_report"`

> *"Trace the flow path from coordinate (5000, 3200) and estimate the peak runoff using the Rational Method."*
> → `civil3d_hydrology` with `action: "watershed_runoff_workflow"`

> *"Publish the existing Plan Production sheet set to PDF."*
> → `civil3d_workflow` with `action: "plan_production_publish"`

> *"Size the storm drain network for a 10-year storm and check all pipe velocities."*
> → `civil3d_pipe` with `action: "size_network"`, then `action: "hydraulic_analysis"`

> *"Move every polyline on C-TOPO-MINR to C-TOPO-MAJR if its elevation is a multiple of 5, and save that as a script."*
> → no fixed tool does this, so the AI writes C#, tests it with `civil3d_query`,
> runs it with `civil3d_execute`, then saves it with `civil3d_script action=save`.
> Next time, it's `MCPRUN` → `relayer-index-contours`.

> *"Calculate cut/fill volumes between the existing ground and proposed surface."*
> → `civil3d_surface` with `action: "volume_calculate"`, then `action: "volume_report"`

---

## Tool Reference (215 catalog entries)

The generated, release-checked inventory is [docs/tools.generated.md](./docs/tools.generated.md).
It includes both canonical tools and specialized aliases. Canonical rows list
one or more operations; alias rows show an em dash in the **Operations** column.

<details>
<summary><strong>Drawing Info & Context (8 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `get_drawing_info` | Retrieves basic information about the active Civil 3D drawing |
| `list_civil_object_types` | Lists major Civil 3D object types present in the current drawing |
| `get_selected_civil_objects_info` | Gets properties of currently selected Civil 3D objects |
| `civil3d_health` | Reports Civil 3D connection and plugin status |
| `civil3d_drawing` | Manages drawing state, document info, save/undo operations; `summary` gives a whole-drawing picture within a byte budget |
| `civil3d_report` | Reads back answers too big to send whole: lists the kept answers and pages through one of their lists |
| `civil3d_job` | Checks status of long-running async operations or requests cancellation |
| `list_tool_capabilities` | Lists domain and capability metadata for the full MCP tool catalog |

</details>

<details>
<summary><strong>Drawing Primitives (6 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `create_cogo_point` | Creates a single COGO point |
| `create_line_segment` | Creates a simple line segment |
| `acad_create_polyline` | Creates an AutoCAD 2D polyline in model space |
| `acad_create_3dpolyline` | Creates an AutoCAD 3D polyline in model space |
| `acad_create_text` | Creates AutoCAD DBText in model space |
| `acad_create_mtext` | Creates AutoCAD MText in model space |

</details>

<details>
<summary><strong>Alignment (9 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_alignment` | Reads alignments, converts stationing, create/delete |
| `civil3d_alignment_report` | Builds structured alignment geometry report |
| `civil3d_alignment_get_station_offset` | Returns station/offset of an XY point relative to an alignment |
| `civil3d_alignment_add_tangent` | Appends a fixed tangent entity to an alignment |
| `civil3d_alignment_add_spiral` | Appends a spiral (transition curve) to an alignment |
| `civil3d_alignment_delete_entity` | Deletes a tangent/curve/spiral entity by index |
| `civil3d_alignment_offset_create` | Creates a new offset alignment at a constant distance |
| `civil3d_alignment_set_station_equation` | Adds a station equation to an alignment (`direction` after it, increasing by default) |
| `civil3d_alignment_widen_transition` | Creates a variable-offset widening/narrowing transition region |

</details>

<details>
<summary><strong>Profile (10 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_profile` | Reads profiles, create/delete; PVIs one at a time or in a checked batch with vertical curves (`add_pvis`) |
| `civil3d_profile_report` | Builds structured profile report with station/elevation sampling |
| `civil3d_profile_get_elevation` | Samples elevation and grade at a given station |
| `civil3d_profile_add_pvi` | Adds a PVI to a layout profile |
| `civil3d_profile_add_curve` | Adds a parabolic vertical curve at an existing PVI |
| `civil3d_profile_delete_pvi` | Deletes the PVI nearest to a specified station |
| `civil3d_profile_set_grade` | Sets the grade of a tangent entity |
| `civil3d_profile_check_k_values` | Validates K-values against AASHTO minimums for design speed |
| `civil3d_profile_view_create` | Creates a profile view at a specified insertion point |
| `civil3d_profile_view_band_set` | Applies a band set style to an existing profile view |

</details>

<details>
<summary><strong>Superelevation (4 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_superelevation_get` | Retrieve superelevation design data for an alignment |
| `civil3d_superelevation_set` | Apply superelevation using AASHTO attainment method |
| `civil3d_superelevation_design_check` | Checks lane slopes against a maximum, and runoff and tangent runout lengths against AASHTO 2018 (with `laneWidth`) |
| `civil3d_superelevation_report` | Generate formatted superelevation report |

</details>

<details>
<summary><strong>Surface (15 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_surface` | Reads surface data, create/delete; contours, breaklines and boundaries from drawing objects, paste, elevation/slope analysis bands, as-built deviation check |
| `civil3d_surface_edit` | Modifies surface data: points, breaklines, boundaries, contours |
| `civil3d_surface_statistics_get` | Comprehensive statistics: elevation range, area, point/triangle count |
| `civil3d_surface_contour_interval_set` | Set minor and major contour display intervals |
| `civil3d_surface_sample_elevations` | Sample elevations at grid points, discrete points, or transect |
| `civil3d_surface_analyze_elevation` | Elevation band distribution (area and percentage per band) |
| `civil3d_surface_analyze_slope` | Slope distribution (area and percentage per slope range) |
| `civil3d_surface_analyze_directions` | Aspect/facing direction breakdown by cardinal sectors |
| `civil3d_surface_volume_calculate` | Calculate cut/fill volumes between two surfaces |
| `civil3d_surface_volume_by_region` | Cut/fill volumes within a polygon region |
| `civil3d_surface_volume_report` | Formatted human-readable cut/fill volume report |
| `civil3d_surface_comparison_workflow` | Structured two-surface comparison with cut/fill volumes |
| `civil3d_surface_create_from_dem` | Create TIN surface from DEM file (.dem, .tif, .asc, .flt) |
| `civil3d_surface_watershed_add` | Add watershed analysis: drainage basins and flow paths |
| `civil3d_surface_drainage_workflow` | Surface drainage workflow: flow path, elevation sampling, runoff estimate |

</details>

<details>
<summary><strong>Corridor (6 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_corridor` | Creates corridors (alignment, profile, assembly, daylight surface, Top surface), reads corridor data, rebuild, volume operations, corridor surfaces from chosen link codes (`surface_add`) |
| `civil3d_corridor_summary` | Builds corridor summary with surfaces and volume analysis |
| `civil3d_corridor_target_mapping_get` | Retrieve subassembly target mappings for a corridor |
| `civil3d_corridor_target_mapping_set` | Set/update subassembly target mappings (surfaces, alignments, profiles, feature lines, polylines; by name, subassembly or index) |
| `civil3d_corridor_region_add` | Add a new region to a corridor baseline |
| `civil3d_corridor_region_delete` | Delete a region from a corridor baseline |

</details>

<details>
<summary><strong>Sections & Section Views (6 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_section` | Reads section data, sample line creation |
| `civil3d_section_view_create` | Create section views for a sample line group |
| `civil3d_section_view_list` | List section views in the drawing |
| `civil3d_section_view_update_style` | Update display/band set style on existing section views |
| `civil3d_section_view_group_create` | Create section views using the drawing's draft-placement settings |
| `civil3d_section_view_export` | Export section station, source, offset, and elevation data to CSV |

</details>

<details>
<summary><strong>Intersection Design (2 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_intersection_list` | List all intersections in the drawing |
| `civil3d_intersection_get` | Get detailed properties of an intersection |

</details>

<details>
<summary><strong>Grading & Feature Lines (5 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_grading` | Canonical grading domain tool for groups, gradings, criteria, and feature-line actions (including draping a feature line on a surface) |
| `civil3d_feature_line` | Reads feature lines and exports them as 3D polylines |
| `civil3d_feature_line_create` | Create a new feature line from 3D points |
| `civil3d_grading_group_list` | Counts the gradings in the drawing (Civil 3D's API doesn't reach grading groups or gradings; use the Grading Creation Tools for those) |
| `civil3d_grading_criteria_list` | List all available grading criteria sets |

</details>

<details>
<summary><strong>Points & Point Groups (6 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_point` | Reads, creates, imports, deletes COGO points and point groups |
| `civil3d_point_export` | Export COGO points to text/CSV (PNEZD, PENZ, XYZD, XYZ, CSV) |
| `civil3d_point_transform` | Transform points by translation, rotation, and/or scale |
| `civil3d_point_group_create` | Create a new point group with filter criteria |
| `civil3d_point_group_update` | Update filter criteria and description of a point group |
| `civil3d_point_group_delete` | Delete a point group (points are NOT deleted) |

</details>

<details>
<summary><strong>COGO & Survey (8 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_cogo_inverse` | Calculate bearing and distance between two coordinate pairs |
| `civil3d_cogo_direction_distance` | Project a point from start coordinate given bearing and distance |
| `civil3d_cogo_curve_solve` | Solve a horizontal curve given any two curve elements |
| `civil3d_cogo_traverse` | Solve a traverse from start point through bearing/distance courses |
| `civil3d_coordinate_system` | Coordinate system info, coordinate transformations, and a georeference report (convergence, grid, elevation and combined factors) |
| `civil3d_survey_database_list` | List all survey databases |
| `civil3d_survey_figure_list` | List all survey figures |
| `civil3d_survey_figure_get` | Get 3D vertex data for a specific survey figure |

</details>

<details>
<summary><strong>Pipe Networks — Gravity (3 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_pipe_catalog` | Lists available pipe parts lists and part names |
| `civil3d_pipe_network` | Reads pipe network data: networks, pipes, structures |
| `civil3d_pipe_network_edit` | Creates and modifies pipe networks, pipes, and structures |

</details>

<details>
<summary><strong>Pressure Networks (15 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_pressure_network_list` | List all pressure networks |
| `civil3d_pressure_network_create` | Create a new pressure network |
| `civil3d_pressure_network_get_info` | Get detailed info about a pressure network |
| `civil3d_pressure_network_delete` | Delete a pressure network and all components |
| `civil3d_pressure_network_assign_parts_list` | Assign a parts list to a network |
| `civil3d_pressure_network_set_cover` | Set minimum cover depth for pipes in a network |
| `civil3d_pressure_network_validate` | Validate a network for cover violations and disconnections |
| `civil3d_pressure_network_export` | Export pressure network data as structured JSON |
| `civil3d_pressure_network_connect` | Connect two pressure networks by merging |
| `civil3d_pressure_pipe_add` | Add a pressure pipe segment |
| `civil3d_pressure_pipe_get_properties` | Get properties of a pressure pipe |
| `civil3d_pressure_pipe_resize` | Change pressure pipe size to a different catalog entry |
| `civil3d_pressure_fitting_add` | Add a pressure fitting (elbow, tee, reducer, cap) |
| `civil3d_pressure_fitting_get_properties` | Get properties of a pressure fitting |
| `civil3d_pressure_appurtenance_add` | Add a pressure appurtenance (valve, hydrant, meter) |

</details>

<details>
<summary><strong>Plan Production / Sheets (11 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_sheet_set_list` | List all Plan Production sheet sets |
| `civil3d_sheet_set_create` | Create a new Plan Production sheet set |
| `civil3d_sheet_set_get_info` | Get detailed info about a sheet set |
| `civil3d_sheet_set_export` | Export all sheets to a multi-page PDF |
| `civil3d_sheet_set_title_block` | Set or update title block template on a sheet |
| `civil3d_sheet_add` | Add a new sheet to an existing sheet set |
| `civil3d_sheet_get_properties` | Get full properties of a specific sheet |
| `civil3d_sheet_publish_pdf` | Publish sheet layouts to a PDF file |
| `civil3d_sheet_view_create` | Create a viewport/view on a sheet layout |
| `civil3d_sheet_view_set_scale` | Update the scale of a viewport |
| `civil3d_plan_profile_sheet_update_alignment` | Update alignment and/or profile on an existing sheet |

</details>

<details>
<summary><strong>QC Checks (8 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_qc_check_alignment` | QC alignment: zero-length pieces, curve radii against AASHTO 2018's minimum, broken-back curves, short reverse tangents |
| `civil3d_qc_check_profile` | QC profile (grades in percent): max and min grade, K-values, minimum curve length, grade breaks without a curve |
| `civil3d_qc_check_corridor` | QC corridor: invalid regions, missing targets, assembly gaps, rebuild errors |
| `civil3d_qc_check_pipe_network` | QC pipe network: cover depth, slope, velocity, connectivity |
| `civil3d_qc_check_surface` | QC TIN surface: elevation spikes, flat triangles, crossing breaklines |
| `civil3d_qc_check_labels` | Check labels for missing labels and style standard violations |
| `civil3d_qc_check_drawing_standards` | Audit drawing: layer naming, lineweights, colors |
| `civil3d_qc_report_generate` | Run full QC pass and write consolidated report to disk |

</details>

<details>
<summary><strong>Workflow Automation (12 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_workflow` | Canonical workflow tool for multi-step QC, grading, pipe-design, standards, and publishing |
| `civil3d_workflow_corridor_qc_report` | Run corridor QC and optionally generate a consolidated QC report |
| `civil3d_workflow_grading_surface_volume` | Calculate grading cut/fill volume between base and comparison surfaces |
| `civil3d_workflow_surface_comparison_report` | Run a structured surface comparison and follow it with a volume report |
| `civil3d_workflow_data_shortcut_publish_sync` | Publish a data shortcut and immediately synchronize it |
| `civil3d_workflow_data_shortcut_reference_sync` | Reference a project data shortcut and immediately synchronize it |
| `civil3d_workflow_project_startup` | Check Civil 3D health, inspect drawing readiness, and optionally create/save a startup drawing |
| `civil3d_workflow_project_reference_setup` | Reference one or more project data shortcuts, sync them, and optionally save |
| `civil3d_workflow_drawing_readiness_audit` | Check health, drawing state, selection context, and standards readiness in one audit |
| `civil3d_workflow_pipe_network_design` | Size a gravity pipe network and optionally run hydraulic analysis |
| `civil3d_workflow_plan_production_publish` | Publish a sheet set or explicit layout list to PDF output |
| `civil3d_workflow_qc_fix_and_verify` | Audit drawing standards, apply fixes, and verify the result |

</details>

<details>
<summary><strong>Quantity Takeoff (9 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_qty_surface_volume` | Cut/fill volumes between surfaces (with corridor or region scope) |
| `civil3d_qty_earthwork_summary` | Whole-surface cut/fill between two surfaces (TIN volume) |
| `civil3d_qty_earthwork_by_sections` | Average-end-area cut/fill along an alignment with mass ordinates, no sample lines needed |
| `civil3d_qty_pipe_network_lengths` | Total pipe lengths for a gravity pipe network |
| `civil3d_qty_pressure_network_lengths` | Total pipe lengths for a pressure network |
| `civil3d_qty_alignment_lengths` | Total length for one or more alignments |
| `civil3d_qty_parcel_areas` | Area, perimeter, and address data for parcels |
| `civil3d_qty_point_count_by_group` | Count COGO points per point group |
| `civil3d_qty_export_to_csv` | Export consolidated quantity takeoff report to CSV |

</details>

<details>
<summary><strong>Hydrology (7 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_hydrology` | Canonical hydrology tool for surface drainage, catchments, Tc, SSA, and multi-step workflows |
| `civil3d_catchment` | Manages catchments and catchment groups, including properties, flow paths, and boundaries |
| `civil3d_time_of_concentration` | Calculates Tc using supported methods and generates hydrographs |
| `civil3d_stm` | Opens interactive STM import/export and Storm and Sanitary Analysis dialogs |
| `civil3d_hydrology_watershed_runoff_workflow` | Runs low-point or outlet-based watershed delineation through runoff estimation |
| `civil3d_hydrology_runoff_detention_workflow` | Runs runoff estimation through detention sizing and optional stage-storage output |
| `civil3d_hydrology_runoff_pipe_workflow` | Runs runoff estimation through gravity pipe HGL and hydraulic analysis |

</details>

<details>
<summary><strong>Pipe Hydraulics (3 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_pipe_network_hgl_calculate` | Calculate Hydraulic Grade Line (HGL) for gravity pipe networks |
| `civil3d_pipe_hydraulic_analysis` | Perform full hydraulic capacity analysis on pipe networks |
| `civil3d_pipe_structure_properties` | Retrieve detailed properties of individual pipe structures |

</details>

<details>
<summary><strong>Pipe Design Automation (2 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_pipe_network_size` | Size gravity-network pipes from Manning full-flow capacity with catalog part selection |
| `civil3d_pipe_profile_view_automation` | Automate gravity-pipe profile-view setup with EG profile creation |

</details>

<details>
<summary><strong>Assembly Creation (3 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_assembly_create` | Create a new Civil 3D assembly at a specified model-space location |
| `civil3d_subassembly_create` | Add a subassembly from the Civil 3D catalog to an existing assembly |
| `civil3d_assembly_edit` | Inspect or modify an existing Civil 3D assembly (list, update, delete subassemblies) |

</details>

<details>
<summary><strong>Sight Distance (2 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_sight_distance_calculate` | Calculate AASHTO stopping, passing, or decision sight distance for design speed |
| `civil3d_stopping_distance_check` | Check stopping sight distance compliance along an alignment at station intervals |

</details>

<details>
<summary><strong>Detention & Stormwater (2 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_detention_basin_size_calculate` | Size a detention basin to reduce peak stormwater runoff |
| `civil3d_detention_stage_storage` | Generate stage-storage-discharge table for a detention basin surface |

</details>

<details>
<summary><strong>Slope Analysis (1 tool)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_slope_geometry_calculate` | Calculate daylight line coordinates and slope geometry for cut/fill sections |

</details>

<details>
<summary><strong>Cost Estimation (2 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_pay_items_export` | Extract Civil 3D quantities and export as structured pay item schedule to CSV/Excel |
| `civil3d_material_cost_estimate` | Generate construction cost estimate by combining quantities with unit prices |

</details>

<details>
<summary><strong>Survey Processing (1 tool)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_survey_observation_list` | List survey observations from a survey database |

</details>

<details>
<summary><strong>Data Shortcuts (4 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_data_shortcut_create` | Create data shortcuts for Civil 3D objects |
| `civil3d_data_shortcut_promote` | Promote data shortcut references to full editable objects |
| `civil3d_data_shortcut_reference` | Reference existing data shortcuts into the current drawing |
| `civil3d_data_shortcut_sync` | Synchronize outdated data shortcut references |

</details>

<details>
<summary><strong>Parcel Editing (4 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_parcel_create` | Create parcels from polylines, feature lines, or vertex lists |
| `civil3d_parcel_edit` | Edit parcel properties (name, style, label style, description) |
| `civil3d_parcel_lot_line_adjust` | Adjust lot lines to achieve a target area |
| `civil3d_parcel_report` | Generate parcel reports with coordinate and unit settings |

</details>

<details>
<summary><strong>Standards & Miscellaneous (7 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_standards_lookup` | Looks up Civil 3D standards, template governance, layer/style guidance, and labeling conventions |
| `civil3d_assembly` | Lists and inspects assemblies and subassemblies |
| `civil3d_label` | Manages labels on Civil 3D objects |
| `civil3d_style` | Lists and inspects Civil 3D styles |
| `civil3d_parcel` | Reads parcel and site data, creates sites and parcels |
| `civil3d_data_shortcut` | Manages data shortcuts: listing, syncing, creating references |
| `civil3d_orchestrate` | Routes natural-language Civil 3D requests to the best tool |

</details>

---

## Civil 3D Version Compatibility

| Civil 3D Version | Status | Notes |
|---|---|---|
| 2023 | Not currently validated | Requires a separate compatibility review and a build against matching licensed assemblies. |
| 2024 | Not currently validated | Requires a separate compatibility review and a build against matching licensed assemblies. |
| 2025 | Not currently validated | Requires a separate compatibility review and a build against matching licensed assemblies. |
| 2026 | Validated upstream (Sacred-G/Civil3D-mcp) | This fork targets .NET 10, so 2026 needs the upstream .NET 8 build. |
| 2027 | Target of this fork | Builds against the 2027 install by default. Live-tested **only** on Civil 3D 2027 English, build 13.9.1308 (AutoCAD R26.0.118, .NET 10.0.12, Windows 11): code execution, saved scripts, `MCPRUN`, `acad_command`, undo grouping, read context, and view following. Other 2027 updates, languages and builds are untested. The upstream fixed tools haven't been fully re-validated on 2027 yet; report issues with your plugin log. |

For startup-suite and autoload registry details, use the version-specific guidance in [docs/DEPLOYMENT.md](./docs/DEPLOYMENT.md).

---

## Environment Variables

The Node MCP server reads the following variables at startup. All are optional; defaults are shown in the **Default** column and are suitable for a local Civil 3D plus Copilot install.

### Plugin connection (Node → Civil 3D plugin)

| Variable | Default | Purpose |
|---|---|---|
| `CIVIL3D_HOST` | `localhost` | Host the Civil 3D plugin's JSON-RPC TCP server binds to. |
| `CIVIL3D_PORT` | *(unset)* | Forces the port the MCP server connects to. Unset, the server finds the running Civil 3D sessions and their keys in the session files (one is used automatically; with several, `civil3d_session action=use`). |
| `CIVIL3D_MCP_PORT` | *(unset)* | In Civil 3D's environment: a fixed port for the plugin instead of the first free one of 8080-8089. |
| `CIVIL3D_MCP_REQUIRE_KEY` | `1` | In Civil 3D's environment: `0` accepts requests without the session key (only for an MCP server older than the session key). |
| `CIVIL3D_SESSIONS_DIR` | `%LOCALAPPDATA%\Civil3DMcpPlugin\sessions` | Where the MCP server looks for session files (tests). |
| `MCP_HTTP_ENABLED` | *(unset)* | `true` starts the local HTTP bridge. It is off by default: nothing in the normal setup uses it. |
| `CIVIL3D_TOOL_MODE` | *(unset)* | `search` lists only the everyday tools (health, session, drawing, query, execute, skills, script, approval, help) plus `civil3d_tools` (find, describe, run read-only actions) and `civil3d_tools_call` (run anything, with the usual approval). The tool list then costs about 9,000 tokens per chat instead of about 45,000; every tool stays usable. |
| `CIVIL3D_CONNECT_TIMEOUT` | `5000` | Milliseconds the server waits for a TCP connection to the plugin before giving up. |
| `CIVIL3D_COMMAND_TIMEOUT` | `120000` | Milliseconds any single JSON-RPC command may run before the Node side rejects the call. Increase for heavy corridor rebuilds. |
| `CIVIL3D_MAX_RESPONSE_BYTES` | `8388608` | Maximum buffered response size accepted from the Civil 3D plugin. |
| `CIVIL3D_LOG_LEVEL` | `info` | One of `debug`, `info`, `warn`, `error`. Logs are written to stderr. |

### MCP tool surface and policy

| Variable | Default | Purpose |
|---|---|---|
| `CIVIL3D_ENABLE_TOOL_ALIASES` | `false` | Set to `true` before the MCP server starts to expose all specialized aliases instead of the compact 43-tool surface. |
| `CIVIL3D_APPROVAL_MODE` | enforced | Set to `disabled` only in an isolated disposable test environment; production should retain parameter-bound approvals. |
| `CIVIL3D_SKILLS_DIR` | bundled `skills/` | Optional folder of replacement built-in `*.skill.md` C# templates for `civil3d_skills`. |
| `PROJECT_KNOWLEDGE_DIR` | `Documents\Project Knowledge` | The suite's shared folder: `practices.json` and `projects\<job>.db` (one project database per job), shared with Project Analyzer and TBC MCP, plus Civil 3D MCP's own `civil3d\` folder. Keep it on a local disk. When it isn't set and `Documents\Project Knowledge` doesn't exist, an existing earlier folder (`Documents\Civil3DMcp-KnowledgeBase`, then `Documents\Civil3DMcp`) is used as it is. |
| `CIVIL3D_KNOWLEDGE_DIR` | | Earlier name of `PROJECT_KNOWLEDGE_DIR`, still honoured when that isn't set. |
| `CIVIL3D_MCP_KNOWLEDGE_DIR` | `<shared folder>\civil3d` | Civil 3D MCP's own know-how: `preferences.json`, `memory\lessons.jsonl`, `skills\` (learned skills, which replace built-in skills of the same name) and `scripts\`. Set it where Civil 3D is launched too, so `MCPRUN` finds the scripts. |
| `CIVIL3D_USER_SKILLS_DIR` | `<civil3d folder>\skills` | Optional override for the learned-skills folder only. |
| `CIVIL3D_RELEASE` | asked from the plugin, else `2027` | Civil 3D release used to stamp skills and lessons when Civil 3D can't be reached. |

### Code execution (set where Civil 3D is launched)

| Variable | Default | Purpose |
|---|---|---|
| `CIVIL3D_SCRIPTS_DIR` | `<civil3d folder>\scripts` | Folder for saved `.csx` scripts used by `civil3d_script` and `MCPRUN`. Without it the plugin finds the shared folder the same way the server does, and uses the earlier `<shared folder>\scripts` while `civil3d\scripts` doesn't exist yet. |
| `CIVIL3D_SCRIPT_TIMEOUT_SECONDS` | `110` | Maximum run time per script when the call sets no `timeoutSeconds`. Keep it below `CIVIL3D_COMMAND_TIMEOUT` on the Node side (a call's own `timeoutSeconds` extends the Node wait by itself). |
| `CIVIL3D_SCRIPT_UNDO_GROUP` | `true` | Wraps each write run in `UNDO BEGIN/END` so a single undo reverts it. |
| `CIVIL3D_READ_CONTEXT` | `application` | Read-only requests run outside command context so they don't add empty `EXECUTEFUNCTION` undo steps. Set to `command` to restore the old behavior. Reads fall back to command context while a command is active. |
| `CIVIL3D_FOLLOW_VIEW` | `true` | After any MCP write (fixed tools or scripts), pans the model-space view to show what changed, zooming out only if it doesn't fit. Toggle at runtime with `C3DMCPFOLLOW`. |
| `CIVIL3D_POINT_CREATION` | `ask` | How points made any way other than `import_file` are handled: `ask` opens a window in Civil 3D that only the user can answer, `off` refuses them, `allow` skips the window (unattended test setups only). |
| `CIVIL3D_SCRIPT_SANDBOX` | enforced | `disabled` skips the host-protection patterns (processes, network, reflection...). Read-only rules for `civil3d_query` always apply. |

### Local Autodesk help search

`civil3d_help` indexes the Autodesk Offline Help already installed with Civil 3D. It can search engineer phrasing such as “balance cut and fill” or “grading optimization,” return a cleaned Markdown topic, and attach the topic's useful screenshots and diagrams as MCP image content and `civil3d://help/images/...` resources. Matching Autodesk tutorial videos are returned as playable `civil3d://help/videos/...` player resources plus direct MP4 links. Decorative navigation icons are excluded. The drawing plugin does not need to be running for help searches.

The first query builds a compressed local index under `%LOCALAPPDATA%\Civil3DMcp\help-index`; later starts reuse it until the Autodesk help files change. By default the server discovers folders named `Offline Help for Civil 3D <year> - <language>\Help` under Program Files and prefers 2027, falling back to the newest installed version.

| Variable | Default | Purpose |
|---|---|---|
| `CIVIL3D_HELP_ROOT` | Auto-discovered | Optional absolute path to a Civil 3D Offline Help `Help` folder. |
| `CIVIL3D_HELP_VERSION` | `2027` | Preferred installed documentation version. |
| `CIVIL3D_HELP_CACHE_ROOT` | Local AppData | Override the generated search-index directory. |
| `CIVIL3D_ENABLE_HELP_REINDEX` | `false` | Set to `true` to allow the tool's explicit `reindex` action. Automatic cache refresh remains enabled. |
| `CIVIL3D_HELP_MAX_IMAGE_BYTES` | `6291456` | Maximum total bytes of inline image content returned by one topic request. |
| `CIVIL3D_VIDEO_CATALOG` | Bundled 2027 catalog | Optional path to a refreshed JSON catalog produced by `scripts/scrape_autodesk_videos.py`. |

The normal `search` and `get_topic` actions include the best matching video by default. Use `includeVideos: false` to suppress it, `maxVideos` to change the limit, or `search_videos` for a video-only lookup. Autodesk hosts these Civil 3D videos online, so playback requires internet access even though topic and image search remains local.

Example calls:

```json
{ "action": "search", "query": "how do I use grading optimization?", "version": "2027" }
```

```json
{ "action": "get_topic", "id": "<id from search>", "version": "2027", "includeImages": true }
```

```json
{ "action": "search_videos", "query": "create grading criteria", "maxVideos": 2 }
```

### HTTP bridge (Copilot / local HTTP clients → Node)

| Variable | Default | Purpose |
|---|---|---|
| `MCP_HTTP_HOST` | `127.0.0.1` | Interface the HTTP bridge binds to. Keep this on loopback unless you know what you're doing. |
| `MCP_HTTP_PORT` | `3000` | Port the HTTP bridge listens on. |
| `MCP_HTTP_TOKEN` | *(unset)* | Optional shared secret. When set, every request to the bridge must include `Authorization: Bearer <token>` or `X-MCP-Token: <token>`. Leave unset to keep the loopback-only open mode. |
| `MCP_HTTP_MAX_BODY_BYTES` | `1048576` | Maximum accepted `POST /execute` body size in bytes. Requests exceeding this receive `413 Payload Too Large`. |
| `MCP_HTTP_ALLOWED_ORIGINS` | *(unset)* | Comma-separated browser origins allowed to call the bridge. Requests without an `Origin` header, such as native clients, are unaffected. |
| `MCP_HTTP_ALLOWED_HOSTS` | Loopback hostnames | Comma-separated HTTP `Host` names accepted by the bridge. Required with `MCP_HTTP_TOKEN` for non-loopback binds. Ports are ignored during comparison. |

The bridge refuses to start on a non-loopback host unless `MCP_HTTP_TOKEN` is
configured. Docker Compose also requires this token and publishes the bridge on
the host loopback interface by default.

### Plugin filesystem boundaries

Set these variables in the environment that launches Civil 3D. Roots are
semicolon-separated on Windows; every caller-supplied path is canonicalized and
must stay beneath an allowed root. If no roots are configured, the plugin uses
the current user's Documents folder.

| Variable | Default | Purpose |
|---|---|---|
| `CIVIL3D_FILE_ROOTS` | User Documents | Shared fallback roots for imports and exports. |
| `CIVIL3D_IMPORT_ROOTS` | `CIVIL3D_FILE_ROOTS` | Optional import-only roots for templates, DEM files, LandXML, STM, and other source artifacts. |
| `CIVIL3D_EXPORT_ROOTS` | `CIVIL3D_FILE_ROOTS` | Optional export-only roots for drawings and generated reports. |

Import/export tools enforce operation-specific extensions. Generated text and
CSV artifacts are written to a temporary file in the destination directory and
then atomically moved into place. Existing files are rejected unless the tool
call explicitly supplies `overwrite: true`.

### Plugin logging

The native plugin writes a rotating log to
`%LOCALAPPDATA%\Civil3DMcpPlugin\plugin.log` (5 MiB per file, three backups).
Set `CIVIL3D_MCP_LOG_DIR` or `CIVIL3D_MCP_LOG_LEVEL` before launching Civil 3D
to override its directory or minimum level. Plugin health reports
`logFilePath`, `fileLoggingHealthy`, and `fileLoggingError`, so a file-write
failure cannot remain silent.

### HTTP bridge endpoints

| Method | Path | Notes |
|---|---|---|
| `GET` | `/health` | Cheap liveness (bridge status + registered tool count). Does **not** touch the Civil 3D plugin. |
| `GET` | `/health/live` | Explicit alias for cheap bridge liveness. |
| `GET` | `/health?deep=1` | Runs the `civil3d_health` tool, which round-trips to the plugin. Use when you need to know Civil 3D is actually reachable. |
| `GET` | `/health/ready` | Readiness across the bridge, plugin connection, and bounded host queue; returns `503` when unavailable or full. |
| `GET` | `/health/plugin` | Native plugin health and drawing telemetry. |
| `GET` | `/health/queue` | Host queue and background-job health. |
| `GET` | `/health/version` | Package, MCP SDK, and Node dependency versions without probing Civil 3D. |
| `GET` | `/tools` | Full internal route catalog (217 names), independent of compact MCP exposure. |
| `POST` | `/execute` | `{ "tool": "<name>", "parameters": { ... } }` — invokes any registered tool or legacy alias. |

### Example: enable the shared-secret token

```powershell
$env:MCP_HTTP_TOKEN = "change-me-to-a-long-random-string"
npm run start
```

Then from the Copilot or any client:

```http
POST /execute HTTP/1.1
Host: 127.0.0.1:3000
Authorization: Bearer change-me-to-a-long-random-string
Content-Type: application/json

{ "tool": "civil3d_health", "parameters": {} }
```

### Verify the live Civil 3D plugin

With Civil 3D open, a drawing active, and `C3DMCPSTATUS` reporting port 8080,
run this read-only P0 smoke check:

```powershell
npm run test:live-plugin
```

The full opt-in host suite creates disposable drawings and covers query,
concurrency, document switching, create/undo, temporary volume-surface
rollback, delete, job completion, and cancellation. It is guarded to prevent
accidental mutations:

```powershell
$env:CIVIL3D_LIVE_SMOKE_CONFIRM = "DISPOSABLE_DRAWING"
$env:CIVIL3D_LIVE_SMOKE_QC_PATH = "$env:USERPROFILE\Documents\civil3d-mcp-live-qc.txt"
npm run test:live-host
```

To validate the richer contracts through a spawned production stdio MCP client
(typed tools, annotations, progress, resources, health, and drawing context), run:

```powershell
npm run test:live-mcp-client
```

For safe-to-retry actions, clients may provide an `idempotencyKey` (maximum 128
characters). Identical calls share the in-flight or recent result for two
minutes; reusing the key with different parameters returns `CIVIL3D.CONFLICT`.

It calls `getCivil3DHealth` and retrieves drawing context without mutating the
open drawing. Set `CIVIL3D_HOST` and `CIVIL3D_PORT` first if the plugin does not
use the default loopback endpoint.

---

## Troubleshooting

**"Cannot connect to Civil 3D plugin"**
- Civil 3D must be open with a drawing loaded
- Type `C3DMCPSTATUS` in Civil 3D — confirm the server shows as running on port 8080
- Check Windows Firewall is not blocking `localhost:8080`
- If you moved the plugin to a non-default port, set `CIVIL3D_PORT` on the Node side to match

**"No active document"**
- Open a `.dwg` file in Civil 3D before making any tool calls

**"Alignment/Surface not found"**
- Names are case-insensitive but must otherwise match exactly
- Use the corresponding list tool first (e.g. `civil3d_alignment` → `list` action)

**"I cannot see a specialized alias in my MCP client"**
- This is expected with the recommended compact 43-tool surface
- Call the canonical domain tool with its `action`, or set `CIVIL3D_ENABLE_TOOL_ALIASES=true` in the MCP server configuration
- Restart the MCP client connection after changing the environment; changing an unrelated terminal does not update an already-running client-managed server
- Use `civil3d://catalog/tools` or [tools.generated.md](./docs/tools.generated.md) to map aliases to canonical actions

**"Request timed out" while you're using Civil 3D**
- AI requests wait while a command is active. Finish or cancel the command (Esc) and they continue.

**The build fails with "file is locked" / "being used by another process"**
- Civil 3D has the plugin loaded. Close it, or build to a new folder with `-o` (see [Build & Load the C# Plugin](#2--build--load-the-c-plugin)).

**Antivirus flags `FileBoundaryHarness.exe` while tests run**
- `npm run test:p2-boundaries` compiles and runs a small, unsigned test program that
  writes temporary files and opens loopback sockets. Antivirus tools sometimes scan
  it. Excluding the repo's `bin` folders avoids the popups.

**Plugin won't load**
- This fork targets Civil 3D 2027 (.NET 10). It won't load in 2026 or earlier.
- Verify the DLL targets the correct Civil 3D version
- Ensure Civil 3D and Visual Studio are running as the same Windows user (no elevation mismatch)
- Check the DLL path passed to `NETLOAD` has no spaces or special characters

---

## Documentation

| Doc | Description |
|---|---|
| [ARCHITECTURE.md](./docs/ARCHITECTURE.md) | How it works inside: request path, domains, plugin, knowledge, errors |
| [CLAUDE.md](./CLAUDE.md) | Guide for AI assistants and developers changing the code: layout, checks, rules |
| [DEPLOYMENT.md](./docs/DEPLOYMENT.md) | Full deployment: Docker, npm, env vars, registry autoload |
| [tools.generated.md](./docs/tools.generated.md) | Release-checked canonical and alias catalog generated from the runtime manifest |
| [tools.md](./docs/tools.md) | Extended parameter and workflow reference |
| [CHANGELOG.md](./CHANGELOG.md) | Release history |
| [ROADMAP.md](./ROADMAP.md) | Phases, live-validation evidence and what needs working on |
| [LIVE-TEST-PLAN.md](./docs/LIVE-TEST-PLAN.md) | Every test for a day at Civil 3D, on a made-up job |

---

## Contributing

This is a personal fork. Changes to the fixed tools that would benefit everyone
belong upstream in [Sacred-G/Civil3D-mcp](https://github.com/Sacred-G/Civil3D-mcp).
Work on this fork happens on feature branches and is merged into this repo's `main`.

Before committing, run `npm test`, `npm run docs:check`, `npm run version:check`,
and `dotnet build .\Civil3D-MCP-Plugin\Civil3DMcpPlugin.csproj -c Release`. The
tests enforce a few repo rules: plugin methods must match the dispatcher,
reflection stays in `Civil3DCompatibility.cs`, and file writes go through `FileBoundary.cs`.

---

## License

[MIT](./LICENSE). This is a fork of
[Sacred-G/Civil3D-mcp](https://github.com/Sacred-G/Civil3D-mcp) by Steven Bouldin that
incorporates [barbosaihan/civil3d-mcp](https://github.com/barbosaihan/civil3d-mcp)
(Copyright lisiting01). The fork is maintained by Michael Wachter. All original copyright
notices are kept in [LICENSE](./LICENSE) and [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md).
