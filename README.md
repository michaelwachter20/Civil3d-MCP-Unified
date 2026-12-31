<div align="center">
  <h1>Civil 3D MCP Unified</h1>

  <p><strong>Let an AI assistant such as Claude work in the drawing you have open in Autodesk Civil 3D 2027.</strong></p>

  [![Node.js](https://img.shields.io/badge/Node.js-22.15%2B-339933?logo=nodedotjs&logoColor=white)](https://nodejs.org)
  [![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
  [![Civil 3D](https://img.shields.io/badge/Civil%203D-2027-0696D7?logo=autodesk&logoColor=white)](https://www.autodesk.com/products/civil-3d)
  [![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com)

  <p>
    <a href="#quick-start">Quick Start</a> •
    <a href="#staying-in-control">Staying in control</a> •
    <a href="#tools-at-a-glance">Tools</a> •
    <a href="#troubleshooting">Troubleshooting</a> •
    <a href="#configuration-reference">Configuration</a> •
    <a href="#for-developers">Developers</a>
  </p>

</div>

---

## What it does for you

Civil 3D MCP connects an AI app (Claude Desktop, Claude Code, or another [MCP](https://modelcontextprotocol.io)
client) to the Civil 3D session on your own PC. You ask in plain words; the AI reads the drawing, runs checks and
calculations, and, when you allow it, makes the change while you watch. Typical requests:

- "What alignments are in this drawing, and how long is each one?"
- "Check the profile on Main Street against a 40 mph design speed and tell me what fails."
- "Earthwork between EG and FG along this alignment every 25 ft, with mass ordinates."
- "Trace the flow path from this point and estimate the peak runoff with the Rational Method."
- "Size the storm network for a 10-year storm and check the velocities."
- "Publish the plan/profile sheets to PDF."
- "Move the point labels so they don't overlap, and save that as a script I can rerun."

It has three ways to get work done, from the most guarded to the most flexible:

1. **Dedicated tools** for everyday Civil 3D work: alignments, profiles, surfaces, corridors, sections, pipes,
   grading, points, survey, parcels, QC, quantities, hydrology, plan production.
2. **C# code** that the AI writes and runs inside Civil 3D, for anything the AutoCAD and Civil 3D .NET APIs can do.
3. **AutoCAD commands** (`acad_command`) with their prompt answers.

Work that proves useful can be saved as a **named script** that the AI, or you with `MCPRUN`, reruns later.

> [!IMPORTANT]
> **Tested only with Autodesk Civil 3D 2027.1.1 (English), build 13.9.1579 / AutoCAD R26.0.156, .NET runtime 10.0.15,
> on Windows 11.** It has not been tested with any other Civil 3D version, update, language pack or build, or with
> plain AutoCAD. Civil 3D 2026 and earlier can't load it (they use .NET 8). On any other setup, try it on a copy of a
> drawing first, and please report what you find.

```text
AI app --stdio (MCP)--> civil3d-mcp (Node.js) --JSON-RPC over TCP, 127.0.0.1:8080-8089--> Civil3DMcpPlugin.dll (inside Civil 3D)
```

Nothing leaves your PC except what your AI app itself sends to its model. How the two halves work inside is in
[docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md).

---

## Quick Start

You need Civil 3D 2027 on Windows and an AI app. Download `civil3d-mcp-unified-<version>.zip` from the
[Releases page](https://github.com/michaelwachter20/civil3d-mcp-unified/releases) and extract the whole zip to a
folder (for example `Documents\civil3d-mcp`). Its `INSTALL.md` has the same steps in more detail.

1. **Install the Civil 3D plugin.** Close Civil 3D, then double-click `Install-Civil3DPlugin.cmd`. It installs the
   plugin as an Autodesk bundle in `%APPDATA%\Autodesk\ApplicationPlugins` (no admin rights, no `NETLOAD`) and adds
   it to **Windows Settings → Apps**. Start Civil 3D: two ribbon tabs appear, **Civil 3D MCP** and
   [**Civil 3D Extras**](#the-civil-3d-extras-tab), both from this one plugin. If Civil 3D asks whether to load it, choose
   **Always Load**.
2. **Connect your AI app** (pick one):
   - **Claude Desktop:** the installer offers to add the tools for you (needs Node.js 22.15 or newer). Or, with no
     Node.js needed, install `civil3d-mcp-<version>.mcpb` from **Settings → Extensions → Advanced settings →
     Install Extension**; it runs on the Node.js built into Claude Desktop.
   - **Claude Code** (needs Node.js 22.15+), inside your project folder:
     `claude mcp add --scope project civil3d-mcp -- node "<extracted>\mcp-server\server\index.js"`
     (`--scope user` makes it available in every folder).
   - **Other MCP clients:** a stdio server with command `node` and argument `<extracted>\mcp-server\server\index.js`.

   Connect it **once** per app. Two `civil3d-mcp` entries in one app (say, the `.mcpb` extension and a `claude mcp add`)
   load the tools twice under one name, and an approval asked from one is then refused by the other.
3. **Turn the AI connection on** in Civil 3D: click **AI Connection** on the **Civil 3D MCP** ribbon tab, or type
   `C3DMCPSTART`. It is **off** every time Civil 3D starts, and the AI can't reach Civil 3D until you turn it on.
4. **Try it.** With a drawing open, ask your AI app "run civil3d_health" or "what surfaces and alignments are in this
   drawing?".

**Updating:** close Civil 3D and run the new zip's `Install-Civil3DPlugin.cmd`; reinstall the `.mcpb` or point your
client at the new `mcp-server` folder, then restart your AI app. Update both parts together: with
different versions `civil3d_health` shows a warning, and requests the older plugin doesn't know are refused. Your preferences, skills, scripts and notes are kept. What changed between
versions, including any folder moves, is in [CHANGELOG.md](./CHANGELOG.md); coming from 2.x, read its "Upgrading from
2.x" list first.

**Uninstalling:** close Civil 3D and run `Uninstall-Civil3DPlugin.cmd`, or remove "Civil 3D MCP plugin" in
**Windows Settings → Apps**. It also removes the Claude Desktop entry if the installer added it. Saved scripts, the
shared knowledge folder and the log are kept; delete them by hand if you want. Remove the AI side in Claude Desktop's
extension settings or with `claude mcp remove civil3d-mcp`.

Building from source is under [For developers](#for-developers).

---

## Working in Civil 3D with the AI

### The ribbon tab and commands

The **Civil 3D MCP** ribbon tab has:

- **AI Connection: ON / OFF** with a status line under it: a green dot and the session (**Session 1 - port 8080**),
  or a red dot (**Off**). **Details** shows what it is doing.
- **AI Permissions**: Read only, Edit, Edit + C#, and Pause (see [Staying in control](#staying-in-control)).
- **AI Limits**: Ask me first, Only this drawing, Hide text and pictures (same section). All off by default.
- **Password (optional)**: type a password and press Enter; **Show/Hide** and **Clear** next to it.
- **About**: the version, the maintainer, what it is built on and the MIT licence, with clickable links.

| Command | What it does |
|---|---|
| `C3DMCPSTART` | Turns the AI connection on for this Civil 3D window |
| `C3DMCPSTOP` | Turns it off (and deletes the session key) |
| `C3DMCPSTATUS` | Shows whether it is on, its session and port, and what it is doing |
| `C3DMCPFOLLOW` | Turns "the view follows the AI's changes" on or off (on by default) |
| `C3DMCPABOUT` | Shows the About window (same as the ribbon's **About** button) |
| `MCPRUN` | Runs a saved script by name, prompting for its parameters (works with the connection off) |
| `MCPSCRIPTS` | Lists the saved scripts |

### The Civil 3D Extras tab

A second tab, **Civil 3D Extras**, holds tools for things Civil 3D doesn't do itself. It installs with Civil 3D MCP but
is separate from it: it works with the AI connection off, and no AI is involved. **What's in Here** lists the tools.

The first set finds labels that overlap **as they will plot**. Civil 3D has no way to ask how big a point's label is
drawn on a sheet; these tools measure it, with its style, text, rotation, drag and the viewport's annotation scale.

| Button | Command | What it does |
|---|---|---|
| **Check Labels** | `C3DLABELCHECK` | Lists every point label and other Civil 3D label that overlaps another label, a leader, other notes or the viewport's edge. Click a line to zoom to it. Changes nothing |
| **Fix Labels** | `C3DLABELFIX` | Moves overlapping point labels to the nearest clear spot, up to about half an inch on the sheet. One Undo takes it back |
| **Show Boxes** | `C3DLABELBOXES` | Outlines every label on screen, red where it overlaps something. Not plotted or saved |
| **Label Size** | `C3DLABELSIZE` | Pick a label: how big it prints and where it is |
| **Add Objects** | `C3DSECTIONADD` | Shows points, blocks, 3D polylines, feature lines, survey figures and solids in every section view they belong in. Select them once; there is no window to answer per view |
| **Remove Objects** | `C3DSECTIONREMOVE` | Takes them out again, with their labels. Select them in a view, or the object itself in plan to remove it from every view |
| **Object Labels** | `C3DSECTIONLABELS` | Adds, restyles or removes their labels, also for objects off the sample line, which Civil 3D doesn't label |
| **Add Objects** (Profiles) | `C3DPROFILEADD` | The same for profile views: each object goes into every profile view whose alignment it is near |
| **Remove Objects** (Profiles) | `C3DPROFILEREMOVE` | Takes them out of one profile view, or of every one when you select the object itself in plan |
| **Object Labels** (Profiles) | `C3DPROFILELABELS` | Adds, restyles or removes their labels in profile views |
| **Attach Dimensions** | `C3DDIMATTACH` | Attaches dimensions to the lines and polylines they sit on, so they follow when those change |
| **Check Dimensions** | `C3DDIMCHECK` | Finds and selects the dimensions that aren't attached to anything. Changes nothing |
| **Link Boundary** | `C3DBOUNDARYLINK` | Makes a closed polyline or feature line a surface's boundary and remembers which one it was |
| **Update Boundaries** | `C3DBOUNDARYUPDATE` | Reads the linked outlines again and gives each boundary its outline's new shape, in the same place, and rebuilds those surfaces |
| **Change Boundary** | `C3DBOUNDARYEDIT` | Changes a boundary to outer, hide, show or data clip, or moves it first or last in the surface's definition |
| **What's in Here** | `C3DEXTRAS` | The list of tools |

- Double-click into a viewport to check just that one, or stay on the sheet to check every viewport on it. On the model
  tab it checks what is on screen, at the current annotation scale.
- **Points never move, only their labels.** A label you placed by hand stays if the other one can move; pinned labels and
  labels on locked layers always stay. What has no clear spot nearby stays in the list. In a tight
  cluster a label may move out with its leader crossing labels that are still stuck there.
- A point's label has one place for all sheets. A move never causes a new overlap in the viewports checked with it; after
  a fix, check the other sheets that show the same points.
- Lines, alignments and feature lines count when you tick the box in the window. Surfaces, blocks and xrefs aren't checked.

**Sections.** A point or block goes into a section view when it is beside the view's sample line, no farther from it than the
distance you give, and inside the view's offsets; a line goes in where it crosses the sample line. What a view already shows
isn't added twice. A click on an object's label counts as a click on its mark. Removing takes only the mark out of the view: the object itself stays where it is, a COGO point included.
A COGO point or feature line on a locked layer can't be added; Civil 3D doesn't allow it. For COGO points and feature lines
the screen jumps to each mark for a moment while it is removed, then back. An object above or below a view
with a fixed elevation range is left out, and the command says how many; an automatic range grows to fit.

**Profiles.** An object goes into a profile view when any part of it is within the distance you give of the view's alignment
and inside the view's stations. The rest works as for section views, but Civil 3D has no labels for feature lines and survey
figures in profile views. It also shows a line only where the line has a corner (or a feature line an elevation point) inside
the view, and not the part that leads past an end of the alignment; the command says when that happens. Taking an object out of one profile view
leaves it in the others (select in one view at a time); the screen jumps to the mark for a moment then too, and also while COGO points are labeled.

**Dimensions.** Linear, aligned and ordinate dimensions can be attached to lines and polylines in the same space. A
dimension is attached only when its points are exactly on an end or corner already, so what it measures doesn't change;
the others are listed with the reason and selected. It is AutoCAD's own attachment, so it stays with the drawing and works
without this plugin.

Scripts and other .NET plugins get the same label measurements: `point.GetLabelExtents()`, `label.GetLabelExtents(viewportId)`
(`Civil3DMcpPlugin.Extras`), and `LabelWatch` for a notice when labels change. Call them from a command, `MCPRUN` or
`civil3d_execute`; Civil 3D doesn't draw labels for a read-only `civil3d_query`.

To have the connection turn on whenever the plugin loads, set `CIVIL3D_MCP_AUTOSTART=true` in the environment that
starts Civil 3D. On the AI side, Claude Desktop extensions are switched off in **Settings → Extensions**, and Claude
Code servers with `/mcp`.

### Sessions: several Civil 3D windows

Each Civil 3D window that turns the connection on is a numbered session on its own port (Session 1 on 8080,
Session 2 on 8081, up to Session 10 on 8089), shown on its ribbon tab. The MCP server finds the sessions by itself
from their session files: with one, it is used automatically; with several, the AI asks you which number to work in
and calls `civil3d_session action=use`. The choice sticks to that window: when it closes, the AI asks again, even if
another window now has the same number. It wins over a `CIVIL3D_PORT` set for the server. A test copy of
the plugin can run in a second Civil 3D next to your working one.

### While it works

- **It acts on the active drawing** of that session. If you switch drawings while a request waits, the request
  fails rather than writing to the wrong file. `civil3d_drawing action=list_open` / `switch` change tabs, and
  `action=open` opens a drawing by name: an open one first, else the latest version from the job's database.
- **No focus needed.** Civil 3D can be behind other windows or minimized.
- **Your commands come first.** While you are inside a command (say `LINE` waiting for a point), AI requests wait
  until you finish or press Esc. After `CIVIL3D_IDLE_WAIT_SECONDS` (30 s) they fail with `CIVIL3D.HOST_BUSY` instead
  of hanging, and work that never started is dropped so it can't run later.
- **You see when an AI starts.** The command line shows `[AI] An AI assistant is working in this Civil 3D
  (session 1).` after a quiet spell, and each write's one-line description appears as `[AI] ...` before it runs.
- **One change = one undo.** Each write (a tool, `civil3d_execute` or a saved script) is one undo group, so `UNDO 1`
  reverts exactly that change. Reads leave no undo steps. `civil3d_drawing action=undo` takes back only the AI's own
  changes, and refuses when you worked in the drawing after them unless you agree (`force=true`). One exception: undoing a
  change to a surface that was already there closed Civil 3D 2025 or left the change in place (Ctrl+Z does the same), so
  the AI asks first (`undoSurfaceEdits=true`). In Civil 3D 2027 it worked each time we tried it, but save before letting
  the AI edit a surface.
- **The view follows the work.** After a write the model-space view pans to what changed, zooming out only if it
  doesn't fit. `C3DMCPFOLLOW` or `CIVIL3D_FOLLOW_VIEW=false` turns that off.
- **It can see what you see.** `civil3d_drawing action=command_line` returns the command line and recent commands;
  `action=view_image` sends the AI a picture of the view, the extents or a window (nothing changes in the drawing).
- **Units it is told.** Lengths, areas and volumes are in the drawing's units as Civil 3D's Drawing Settings set them
  (Feet or Meters; INSUNITS only refines them, such as US survey feet or millimetres), and every answer names them.
  COGO directions are azimuths in decimal degrees clockwise from north. A positive offset is right of the alignment
  looking up-station. Profile grades in the QC checks are in percent. A pipe's `slope` (a ratio) and `slopePercent`
  are both the fall toward its end: positive downhill.

---

## Staying in control

Several independent layers decide what the AI may do. The first two are yours, on the ribbon.

- **The connection** is off until you turn it on, per Civil 3D window. Turning it on makes a random session key,
  kept in a session file in your Windows profile (`%LOCALAPPDATA%\Civil3DMcpPlugin\sessions`); every request must
  carry it. Other Windows users can't read it; a program running under your own account still could.
- **AI Permissions** (ribbon), enforced inside the plugin so no approval or client setting gets around it:
  - **Read only**: the AI may read; nothing may change a drawing or a sheet set.
  - **Edit**: the dedicated tools may change drawings; C# that writes (`civil3d_execute`, a saved write script) and
    raw AutoCAD commands (`acad_command`) are refused.
  - **Edit + C#**: everything (the default).
  - **Pause**: everything stops except the health check (and unlocking), until you resume.

  With Read only or Edit, C# queries and previews still run, but they can't keep anything: commits, their own
  transactions, document locks, commands, saves and file writes are refused by a check at compile time, and scripts
  can't use the plugin's own internals. Pause and level changes apply to work already queued. Your own `MCPRUN`
  and the ribbon are never limited. The setting is kept per Windows user; a damaged settings file falls back to
  Read only.
- **AI Limits** (ribbon), three switches on top of the level, also enforced inside the plugin:
  - **Ask me first**: before each change Civil 3D shows a window with what the AI wants to run and with what values.
    Only you can answer it; no answer in 50 s counts as no, and nothing changes. Moving the view isn't a change.
  - **Only this drawing**: the AI may change the drawing that is active when you click it, and only read the others,
    until you click it again or close Civil 3D.
  - **Hide text and pictures**: the AI gets no pictures of the view and no words out of the drawing's texts, labels and
    block attributes (they come back as `[hidden]`), and can't run C# or AutoCAD commands, which could read them. Names of
    objects, layers and files, and numbers, are still sent.
- **Optional password.** With a password set on the ribbon, an AI must unlock the session once
  (`civil3d_session action=unlock`, with the password you give it) before it can work; five wrong tries block
  unlocking for a minute. It is stored encrypted for your Windows user (DPAPI). A password typed into a chat stays in
  that chat's history.
- **Approval for risky actions.** Deleting, exporting and importing files, writing C#, AutoCAD commands and other
  changes that can't safely be retried need an approval: the AI calls `civil3d_preview_action` (what would happen,
  and whether approval is needed), then `civil3d_request_approval`, and retries with the single-use `approvalToken`.
  The token is short-lived and bound to the tool, the action, the exact parameters and the drawing and session;
  changing any of them makes it invalid. Your AI app shows these calls, so you see what is asked.
- **Previews and checks.** `preview: true` runs a write and rolls it back, showing what it would change. Every write
  reports what it added, changed and erased, and dedicated tools re-read what they promised (`verified: match`, or a
  `verificationWarning` the AI must tell you about). When Civil 3D logs a warning during an AI change, its event window
  (Panorama) stays closed and the AI tells you the warning instead (`civil3dWarnings`). Before a long or risky write the AI can ask for
  `requireSaved: true` (nothing runs with unsaved changes) and `backup: true` (the saved DWG is copied to
  `%LOCALAPPDATA%\Civil3DMcpPlugin\backups` first; the newest 5 per drawing are kept).
- **A failed call says whether it ran** (`outcome`): `not_started`, `failed` (rolled back) or `unknown` (no answer
  came back: check the drawing before anything else, never just resend).
- **Guardrails in code.** A source check blocks processes, networking, reflection, P/Invoke, the registry and file
  deletion in C#; `acad_command` blocks SHELL, NETLOAD, AutoLISP, the external commands in `acad.pgp` and the
  variables that decide which code Civil 3D trusts. Calls known to crash Civil 3D are refused with a pointer to a
  safe helper, and `await` is refused (scripts run on Civil 3D's main thread). Scripts stop after 110 s, or the
  call's own `timeoutSeconds` (up to 1800); a write that runs past its limit is rolled back, never committed late.
  **These are guardrails, not a security boundary**: work on copies of important drawings.
- **Points and names.** Points from a file come in only through Civil 3D's own importer
  (`civil3d_point action=import_file`). Making points any other way first opens a window in Civil 3D that only you
  can answer (no answer in 50 s counts as no). A misspelled style, layer or site name is refused with the names the
  drawing has, instead of quietly using another one.

---

## Tools at a glance

By default an AI app sees one tool per job area, each with an `action` parameter, plus the code, knowledge, approval
and help tools. That list (45 tools at the time of writing; `tests/server_startup.test.ts` counts it) is:

| Job area | Default tools |
|---|---|
| Connection and drawing | `civil3d_health`, `civil3d_session`, `civil3d_drawing`, `civil3d_report`, `civil3d_job` |
| Alignments and roads | `civil3d_alignment`, `civil3d_profile`, `civil3d_superelevation`, `civil3d_intersection`, `civil3d_sight_distance`, `civil3d_corridor`, `civil3d_assembly`, `civil3d_section` |
| Surfaces and grading | `civil3d_surface`, `civil3d_grading`, `civil3d_slope_analysis` |
| Points, survey and COGO | `civil3d_point`, `civil3d_survey`, `civil3d_geometry`, `civil3d_coordinate_system` |
| Pipes and drainage | `civil3d_pipe`, `civil3d_hydrology`, `civil3d_detention` |
| Land | `civil3d_parcel` |
| Checks, quantities and cost | `civil3d_qc`, `civil3d_quantity_takeoff`, `civil3d_cost_estimation`, `civil3d_standards` |
| Sheets and project | `civil3d_plan_production`, `civil3d_project`, `civil3d_workflow` |
| Code and saved scripts | `civil3d_query`, `civil3d_execute`, `acad_command`, `civil3d_script`, `civil3d_skills` |
| Knowledge | `civil3d_preferences`, `civil3d_memory`, `civil3d_project_notes`, `civil3d_practices` |
| Approval, help and routing | `civil3d_preview_action`, `civil3d_request_approval`, `civil3d_help`, `civil3d_docs`, `civil3d_orchestrate` |

`civil3d_orchestrate` turns a plain-language request into a tool, an action and its parameters (filling names from
the selection), and can run it.

**Tool modes.** Each job-area tool also has narrower aliases (`civil3d_surface_volume_calculate` is
`civil3d_surface action=volume_calculate`); they unlock nothing extra and have the same approvals. Set
`CIVIL3D_ENABLE_TOOL_ALIASES=true` to list them all. For clients that load every tool into every chat, set
`CIVIL3D_TOOL_MODE=search`: the client then sees only `civil3d_health`, `civil3d_session`, `civil3d_drawing`,
`civil3d_query`, `civil3d_execute`, `civil3d_skills`, `civil3d_script` and `civil3d_report`, the approval tools and
`civil3d_help`, plus `civil3d_tools` (search, describe, run read-only actions) and `civil3d_tools_call` (run any
action of any tool, the listed ones included, with the usual approval). Every tool stays usable.

**Engineering checks.** The design checks follow AASHTO's *Green Book* (2018) and say which criterion and basis they
used; your project's own criteria govern. `civil3d_qc action=check_alignment` checks curve radii against the minimum
from the side-friction table for the design speed and `maxSuperelevation`, broken-back curves and short reverse
tangents. `check_profile` checks grades (in percent) against maximum and minimum, K-values, the minimum vertical curve
length (0.6V m / 3V ft) and grade breaks without a curve. `civil3d_superelevation action=calculate` works out the
superelevation of an undivided crowned road from the Civil 3D design criteria file, rate table and design speed you name
(`dryRun` shows the table first), and `design_check` checks runoff
and tangent runout lengths (with `laneWidth`). `civil3d_quantity_takeoff action=earthwork_by_sections` computes
average-end-area earthwork between two surfaces along an alignment, with mass ordinates and no sample lines needed.

**Big answers.** An answer over about 48 KB (`CIVIL3D_MAX_INLINE_KB`) is cut to fit and the whole answer is kept;
`civil3d_report action=list` / `page` reads the rest.

**MCP resources.** `civil3d://catalog/tools` (every tool and action), `civil3d://docs/safety-and-approval`,
`civil3d://standards/framework`, generated reports, and the help topics, images and videos.

### Every tool, by job area

The complete list, generated from the code and checked on every build, is
[docs/tools.generated.md](./docs/tools.generated.md). Your AI app gets each tool's parameters from the server itself.
In each table below the first row is the job-area tool listed by default; the others are its aliases.

<details>
<summary><strong>Connection & Drawing (8 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_health` | Connection, plugin and queue status, AI permissions, what a running call is doing (`currentStage`) |
| `civil3d_session` | Lists the Civil 3D sessions with the connection on, picks one (`use`), unlocks one with its password (`unlock`) |
| `civil3d_drawing` | Drawing info, new, open, save, undo/redo and what is on those lists (`history`), settings, reading or setting the selection (`select`), open drawings and switching, command line, a picture of the view (`view_image`), a whole-drawing `summary` within a byte budget; find and replace text with a preview (`find_text`, `replace_text`), missing fonts (`check_fonts`), block attributes (`block_attributes`, `set_block_attributes`); an aerial or scan placed where its world file says (`attach_image`); a window listing findings you click to zoom to (`show_findings`) |
| `civil3d_report` | Reads back answers too big to send whole: lists the kept answers and pages through one of their lists |
| `civil3d_job` | Starts, checks or cancels a long-running job |
| `get_drawing_info` | Basic information about the active drawing |
| `list_civil_object_types` | The Civil 3D object types present in the drawing |
| `get_selected_civil_objects_info` | Properties of the selected Civil 3D objects |

</details>

<details>
<summary><strong>Code, Scripts & Knowledge (9 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_query` | Runs read-only C# (always rolled back) |
| `civil3d_execute` | Runs C# that may change the drawing, as one undo step (approval) |
| `acad_command` | Runs an AutoCAD command with its prompt answers and says how it ended and what it printed (approval) |
| `civil3d_script` | Saves, lists, reads, runs and deletes saved scripts; `compile` checks code, `api` looks up real Autodesk types and members, `status` |
| `civil3d_skills` | Lists, searches and reads skills; `write`, `append_version_section` and `retire` to learn |
| `civil3d_preferences` | Your standing rules for working in Civil 3D; the AI gets them with the `working_safely_in_civil3d` skill it reads first in every chat |
| `civil3d_memory` | Lessons about the Civil 3D API, tagged with API topics |
| `civil3d_project_notes` | What is known about the drawing's job: the suite's project database, User Knowledge and Job Lessons |
| `civil3d_practices` | Engineering and company practice shared by the suite (`practices.json`) |

</details>

<details>
<summary><strong>Help & Routing (4 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_help` | Searches Autodesk's online help and support articles, or the Autodesk Offline Help installed with Civil 3D, with images and tutorial videos |
| `civil3d_docs` | The tool catalog (`list_tool_capabilities`) and the request router (`orchestrate`) |
| `civil3d_orchestrate` | Routes a plain-language Civil 3D request to a tool and action, plans it, optionally runs it |
| `list_tool_capabilities` | Domain and capability metadata for the whole tool catalog |

</details>

<details>
<summary><strong>Geometry & COGO (11 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_geometry` | COGO calculations (inverse, direction/distance, traverse, curve solve) and AutoCAD lines, polylines, 3D polylines, text and MText |
| `create_line_segment` | Creates a line segment |
| `acad_create_polyline` | Creates a 2D polyline in model space |
| `acad_create_3dpolyline` | Creates a 3D polyline in model space |
| `acad_create_text` | Creates single-line text in model space |
| `acad_create_mtext` | Creates MText in model space |
| `civil3d_cogo_inverse` | Direction (azimuth) and distance between two points |
| `civil3d_cogo_direction_distance` | A point from a start point, direction (azimuth) and distance |
| `civil3d_cogo_curve_solve` | Solves a horizontal curve from any two of its elements |
| `civil3d_cogo_traverse` | Solves a traverse from a start point through direction/distance courses |
| `civil3d_coordinate_system` | Coordinate system info, coordinate transformations, and a georeference report (convergence, grid, elevation and combined factors) |

</details>

<details>
<summary><strong>Points & Point Groups (7 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_point` | Lists (by group, raw description, elevation or area), reads, imports (`import_file` with a Civil 3D point file format), creates, deletes, exports and transforms COGO points; point groups and their rules |
| `create_cogo_point` | Creates one COGO point (asks you in Civil 3D first) |
| `civil3d_point_export` | Exports COGO points to a text/CSV file |
| `civil3d_point_transform` | Moves, rotates and scales points (all points only with `allPoints: true`) |
| `civil3d_point_group_create` | Creates a point group with filter criteria |
| `civil3d_point_group_update` | Updates a point group's criteria and description |
| `civil3d_point_group_delete` | Deletes a point group (its points stay) |

</details>

<details>
<summary><strong>Survey (5 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_survey` | Survey databases, networks, points, setups, observations and figures; a least-squares check of a network that changes nothing (`network_check`); the points of a LandXML file (`landxml_points`); adds survey data to the drawing |
| `civil3d_survey_database_list` | Lists the survey databases |
| `civil3d_survey_figure_list` | Lists survey figures |
| `civil3d_survey_figure_get` | 3D vertices of one survey figure |
| `civil3d_survey_observation_list` | Lists the observations in a survey database |

</details>

<details>
<summary><strong>Alignment (9 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_alignment` | Lists, reads, creates and deletes alignments; station/point conversion; reports; tangents, curves, spirals, station equations, offsets and widenings; the PI table (`pi_table`); curb returns between two roads (`create_curb_return`); LandXML export of alignments and profiles, surfaces and pipe networks (`export_landxml`) |
| `civil3d_alignment_report` | Structured alignment geometry report |
| `civil3d_alignment_get_station_offset` | Station and offset of a point (positive = right, looking up-station) |
| `civil3d_alignment_add_tangent` | Appends a fixed tangent |
| `civil3d_alignment_add_spiral` | Appends a spiral |
| `civil3d_alignment_delete_entity` | Deletes a tangent, curve or spiral by index |
| `civil3d_alignment_offset_create` | Creates an offset alignment at a constant distance |
| `civil3d_alignment_set_station_equation` | Adds a station equation (`direction` after it, increasing by default) |
| `civil3d_alignment_widen_transition` | Creates a widening or narrowing transition region |

</details>

<details>
<summary><strong>Profile (10 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_profile` | Lists, reads, samples, creates (from a surface or as a layout) and deletes profiles; PVIs one at a time or in a checked batch with vertical curves (`add_pvis`); existing PVIs raised, lowered or moved in place (`edit_pvis`); grades, K-value check, as-built vs design comparison (`compare`), profile views |
| `civil3d_profile_report` | Structured profile report with station/elevation sampling |
| `civil3d_profile_get_elevation` | Elevation and grade at a station |
| `civil3d_profile_add_pvi` | Adds a PVI to a layout profile |
| `civil3d_profile_add_curve` | Adds a parabolic vertical curve at a PVI |
| `civil3d_profile_delete_pvi` | Deletes the PVI nearest a station |
| `civil3d_profile_set_grade` | Sets the grade of a tangent |
| `civil3d_profile_check_k_values` | Checks K-values against AASHTO minimums for the design speed |
| `civil3d_profile_view_create` | Creates a profile view at an insertion point |
| `civil3d_profile_view_band_set` | Applies a band set to a profile view and sets the profiles its bands show |

</details>

<details>
<summary><strong>Superelevation (4 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_superelevation` | Calculates superelevation from a design criteria file (undivided crowned roads); reads and reports it; sets values station by station; AASHTO 2018 design check |
| `civil3d_superelevation_get` | Superelevation data for an alignment |
| `civil3d_superelevation_design_check` | Checks lane slopes against a maximum, and runoff and tangent runout lengths against AASHTO 2018 (with `laneWidth`) |
| `civil3d_superelevation_report` | Formatted superelevation report |

</details>

<details>
<summary><strong>Intersections (3 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_intersection` | Lists intersections, reads one, or makes one where two roads cross or meet in a T: edges, curb returns, profiles and a corridor (`create`) |
| `civil3d_intersection_list` | Lists the intersections in the drawing |
| `civil3d_intersection_get` | Properties of one intersection |

</details>

<details>
<summary><strong>Sight Distance (3 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_sight_distance` | AASHTO sight distances and stopping sight distance checks along an alignment |
| `civil3d_sight_distance_calculate` | Stopping, passing or decision sight distance for a design speed |
| `civil3d_stopping_distance_check` | Checks stopping sight distance along an alignment at a station interval |

</details>

<details>
<summary><strong>Surface (15 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_surface` | Lists, reads, creates and deletes surfaces; elevations; points, breaklines, boundaries and contours (also from drawing objects); paste; analysis bands; volumes, also against a flat elevation; what a surface is built from; edge swaps, and which stored ones no longer do anything (`check_edge_swaps`); boundaries changed in place or linked to their outline; build options such as maximum triangle length (`build_options_set`); breaklines joined from survey shots by code (`breaklines_from_points`); as-built deviation check (at points, on a grid or from a points file, for one or several tolerances, with 95 % accuracy figures); slope and downhill direction at a point |
| `civil3d_surface_edit` | Adds points, breaklines and boundaries, extracts contours, computes a volume |
| `civil3d_surface_statistics_get` | Elevation range, area, point and triangle counts |
| `civil3d_surface_contour_interval_set` | Sets minor and major contour intervals (on the surface's style: lists the other surfaces using it) |
| `civil3d_surface_sample_elevations` | Elevations at grid points, points, or along a line |
| `civil3d_surface_analyze_elevation` | Area and percentage per elevation band |
| `civil3d_surface_analyze_slope` | Area and percentage per slope range |
| `civil3d_surface_analyze_directions` | Aspect (facing direction) by sector |
| `civil3d_surface_volume_calculate` | Cut/fill between two surfaces |
| `civil3d_surface_volume_by_region` | Cut/fill inside a polygon (exact, Civil 3D's bounded volume) |
| `civil3d_surface_volume_report` | Readable cut/fill report |
| `civil3d_surface_comparison_workflow` | Two-surface comparison with cut/fill |
| `civil3d_surface_create_from_dem` | Creates a TIN surface from a DEM file (.dem, .tif, .asc, .flt) |
| `civil3d_surface_watershed_add` | Adds watershed analysis |
| `civil3d_surface_drainage_workflow` | Flow path, elevation sampling and runoff estimate |

</details>

<details>
<summary><strong>Corridor (6 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_corridor` | Creates corridors (alignment, profile, assembly, daylight surface, Top surface), reads, rebuilds, volumes, summaries, targets, regions (`region_edit` changes stations and section spacing, `regions_add` adds a table of them), transitions of a lane's width or slope (`transitions_set`), a stakeout list (`stakeout_list`), survey shots against a design line (`edge_check`), corridor surfaces from chosen link codes (`surface_add`); the design section at a station (`section_at`, with `exactStation` also between the stations the corridor was built at); shape quantities such as pavement and base (`shape_quantities`); earthwork against one link code without a corridor surface (`earthwork_by_code`); volumes for a station range; a subassembly value changed at single stations (`overrides_get`, `overrides_set`) |
| `civil3d_corridor_summary` | Corridor summary with surfaces and volumes |
| `civil3d_corridor_target_mapping_get` | Subassembly target mappings |
| `civil3d_corridor_target_mapping_set` | Sets target mappings (surfaces, alignments, profiles, feature lines, polylines) |
| `civil3d_corridor_region_add` | Adds a region to a baseline |
| `civil3d_corridor_region_delete` | Deletes a region from a baseline |

</details>

<details>
<summary><strong>Assembly (4 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_assembly` | Lists and reads assemblies; creates assemblies, adds subassemblies, edits them; brings in a Subassembly Composer .pkt (`import_subassembly`) or an assembly from another drawing (`import_assembly`) |
| `civil3d_assembly_create` | Creates an assembly at a model-space location |
| `civil3d_subassembly_create` | Adds a subassembly from the catalog to an assembly |
| `civil3d_assembly_edit` | Inspects or changes an assembly (list, update, delete subassemblies) |

</details>

<details>
<summary><strong>Sections & Section Views (6 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_section` | Sample lines and what they sample (`includeSources`), section data, section views |
| `civil3d_section_view_create` | Creates section views for a sample line group |
| `civil3d_section_view_list` | Lists section views |
| `civil3d_section_view_update_style` | Changes the style or band set of section views |
| `civil3d_section_view_group_create` | Creates section views with the drawing's placement settings |
| `civil3d_section_view_export` | Exports station, source, offset and elevation to CSV |

</details>

<details>
<summary><strong>Grading & Feature Lines (6 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_grading` | Gradings (make, list, replace, delete), criteria and feature lines, including draping a feature line on a surface |
| `civil3d_feature_line` | Lists and reads feature lines, exports them as 3D polylines |
| `civil3d_feature_line_create` | Creates a feature line from 3D points |
| `civil3d_grading_create` | Grades one side of a feature line to a distance, an elevation, a height above or below it, or a surface |
| `civil3d_grading_group_list` | Counts the gradings (Civil 3D's API doesn't reach grading groups) |
| `civil3d_grading_criteria_list` | Lists grading criteria sets |

</details>

<details>
<summary><strong>Parcels (5 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_parcel` | Sites and parcels: list, read, create, edit, reports |
| `civil3d_parcel_create` | Creates parcels from polylines, feature lines or vertices |
| `civil3d_parcel_edit` | Changes name, style, label style, description |
| `civil3d_parcel_lot_line_adjust` | Slides the straight lot line two lots share, or swings it around one end, until a lot has a target area |
| `civil3d_parcel_report` | Parcel report, or writes it to a file (`export_report`, approval) |

</details>

<details>
<summary><strong>Gravity Pipe Networks (9 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_pipe` | Gravity and pressure networks: read, create (a pressure network with all its pipes in one step), add pipes and structures, interference, catalog, HGL, hydraulics, sizing, profile views and the pipe run drawn in them (`add_to_profile_view`), pressure pipe runs at a set cover (`add_pressure_run`, `set_pressure_cover`), merging pressure networks (`connect_pressure_networks`), Storm Sewers .stm export (`export_storm_sewers`), a pipe's inverts or slope (`set_pipe_inverts`) |
| `civil3d_pipe_catalog` | Parts lists and part names |
| `civil3d_pipe_network` | Reads networks, pipes and structures; interference check |
| `civil3d_pipe_network_edit` | Creates networks, adds pipes and structures |
| `civil3d_pipe_network_hgl_calculate` | Hydraulic grade line for a gravity network |
| `civil3d_pipe_hydraulic_analysis` | Hydraulic capacity analysis |
| `civil3d_pipe_structure_properties` | Properties of a structure |
| `civil3d_pipe_network_size` | Smallest catalog part that carries each pipe's flow (Manning), with the depth and velocity it runs at |
| `civil3d_pipe_profile_view_automation` | Profile view setup for a gravity run, with an EG profile and, if asked, the pipes |

</details>

<details>
<summary><strong>Pressure Networks (13 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_pressure_network_list` | Lists pressure networks |
| `civil3d_pressure_network_create` | Creates a pressure network |
| `civil3d_pressure_network_get_info` | Details of a pressure network |
| `civil3d_pressure_network_delete` | Deletes a pressure network and its parts |
| `civil3d_pressure_network_assign_parts_list` | Assigns a parts list |
| `civil3d_pressure_network_validate` | Finds pipe ends joined to nothing and, with the cover limits you give, pipes that are too shallow or too deep |
| `civil3d_pressure_network_export` | Exports network data as JSON |
| `civil3d_pressure_pipe_add` | Adds a pressure pipe |
| `civil3d_pressure_pipe_get_properties` | Properties of a pressure pipe |
| `civil3d_pressure_pipe_resize` | Changes a pressure pipe's size |
| `civil3d_pressure_fitting_add` | Adds a fitting (elbow, tee, reducer, cap) |
| `civil3d_pressure_fitting_get_properties` | Properties of a fitting |
| `civil3d_pressure_appurtenance_add` | Adds an appurtenance (valve, hydrant, meter) |

</details>

<details>
<summary><strong>Hydrology (7 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_hydrology` | Flow paths, low points, watersheds, runoff, catchments, time of concentration, hydrographs, STM/SSA, multi-step workflows |
| `civil3d_catchment` | Catchments and catchment groups: properties, flow paths, boundaries |
| `civil3d_time_of_concentration` | Tc by the supported methods, and hydrographs |
| `civil3d_stm` | STM export/import and Storm and Sanitary Analysis (waits while you work in its dialogs) |
| `civil3d_hydrology_watershed_runoff_workflow` | Watershed delineation through runoff |
| `civil3d_hydrology_runoff_detention_workflow` | Runoff through detention sizing and stage-storage |
| `civil3d_hydrology_runoff_pipe_workflow` | Runoff through gravity pipe HGL and hydraulics |

</details>

<details>
<summary><strong>Detention & Slopes (5 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_detention` | Detention basin sizing and stage-storage |
| `civil3d_detention_basin_size_calculate` | Sizes a basin to reduce peak runoff |
| `civil3d_detention_stage_storage` | Stage-storage-discharge table from a basin surface |
| `civil3d_slope_analysis` | Daylight and slope geometry for cut/fill sections |
| `civil3d_slope_geometry_calculate` | Daylight line coordinates and slope geometry |

</details>

<details>
<summary><strong>Plan Production (11 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_plan_production` | Sheet sets, sheets, views and scales, PDF publishing, changes to a viewport or layout tab already there (`sheet_view_edit`, `layout_edit`), points between drawing and sheet (`sheet_points`), view frames and their coverage (`view_frames_list`), Civil 3D's own view frames along a road (`view_frames_create`), sheets along a road from a template (`plan_profile_sheet_create`), sheets of section views (`section_sheets_create`), new layouts and page setups by paper name such as ARCH D (`layout_create`, `page_setup_edit`), another title block on sheets (`sheet_set_title_block`) |
| `civil3d_sheet_set_list` | Lists sheet sets |
| `civil3d_sheet_set_create` | Creates a sheet set |
| `civil3d_sheet_set_get_info` | Details of a sheet set |
| `civil3d_sheet_set_export` | Exports all sheets to one PDF, also when they are in several drawings |
| `civil3d_sheet_add` | Adds a sheet to a sheet set |
| `civil3d_sheet_get_properties` | Properties of a sheet |
| `civil3d_sheet_publish_pdf` | Publishes layouts to PDF, each on the paper of its size; reports each page's paper, plot scale and size read back from the PDF |
| `civil3d_sheet_view_create` | Creates a locked viewport on a layout (in the middle of the sheet unless placed) |
| `civil3d_plan_profile_sheet_create` | Makes plan, profile, or plan and profile sheets along an alignment from a template's layout |
| `civil3d_sheet_view_set_scale` | Changes a viewport's scale (and locks it) |

</details>

<details>
<summary><strong>Project & Data Shortcuts (6 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_project` | Data shortcuts: list, create, reference, sync, promote |
| `civil3d_data_shortcut` | Lists and syncs data shortcuts, creates references |
| `civil3d_data_shortcut_create` | Creates data shortcuts |
| `civil3d_data_shortcut_promote` | Promotes a reference to the drawing's own object |
| `civil3d_data_shortcut_reference` | References data shortcuts into the drawing |
| `civil3d_data_shortcut_sync` | Synchronizes out-of-date references and checks they are up to date |

</details>

<details>
<summary><strong>Standards, Labels & Styles (7 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_standards` | Labels (list, add, change text with `label_set_text`, styles; also surface slopes and contours, alignment and line segments, notes), styles, standards lookup, label and drawing-standards checks and fixes |
| `civil3d_standards_lookup` | Standards, template governance, layer and style guidance, labeling conventions |
| `civil3d_label` | Lists and adds labels, lists label styles |
| `civil3d_style` | Lists and reads styles |
| `civil3d_qc_check_labels` | Alignments without labels; alignments, surfaces and corridors without a style |
| `civil3d_qc_check_drawing_standards` | Layer names, lineweights, colors |
| `civil3d_qc_fix_drawing_standards` | Fixes what the drawing-standards check found |

</details>

<details>
<summary><strong>QC Checks (7 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_qc` | Drawing audit and checks of alignments, profiles, corridors, pipe networks and surfaces; a QC report file; clearance from swept paths (or any path layers) to obstacles (`clearance_check`) |
| `civil3d_qc_check_alignment` | Zero-length pieces, curve radii against AASHTO 2018's minimum (with `maxSuperelevation`), broken-back curves, short reverse tangents |
| `civil3d_qc_check_profile` | Grades in percent: maximum and minimum grade, K-values, minimum curve length, grade breaks without a curve |
| `civil3d_qc_check_corridor` | Out of date, invalid regions, missing assemblies, and corridors built but empty (no stations, no links, empty corridor surfaces) |
| `civil3d_qc_check_pipe_network` | Cover, slope, velocity, connections |
| `civil3d_qc_check_surface` | Spikes, flat triangles, crossing breaklines |
| `civil3d_qc_report_generate` | Runs the QC checks and writes one report file (approval) |

</details>

<details>
<summary><strong>Quantity Takeoff (12 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_quantity_takeoff` | Earthwork (by sections with balance points), volume between two surfaces (whole, in a polygon or along stations, with cut and fill factors), corridor volumes and materials (also Compute Materials for earthwork, `compute_materials`), pipe and alignment lengths, parcel areas, point counts, CSV export |
| `civil3d_qty_surface_volume` | Cut/fill between surfaces (with corridor or region scope) |
| `civil3d_qty_earthwork_summary` | Whole-surface cut/fill (TIN volume) |
| `civil3d_qty_earthwork_by_sections` | Average-end-area cut/fill between two surfaces along an alignment, with mass ordinates, no sample lines needed |
| `civil3d_qty_corridor_volumes` | Corridor volumes |
| `civil3d_qty_material_lists` | Corridor material lists |
| `civil3d_qty_pipe_network_lengths` | Pipe lengths of a gravity network |
| `civil3d_qty_pressure_network_lengths` | Pipe lengths of a pressure network |
| `civil3d_qty_alignment_lengths` | Lengths of alignments |
| `civil3d_qty_parcel_areas` | Parcel areas, perimeters and addresses |
| `civil3d_qty_point_count_by_group` | COGO points per point group |
| `civil3d_qty_export_to_csv` | Writes a quantity report to CSV |

</details>

<details>
<summary><strong>Cost Estimation (3 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_cost_estimation` | Pay item schedules and cost estimates |
| `civil3d_pay_items_export` | Quantities as a pay item schedule (CSV/Excel) |
| `civil3d_material_cost_estimate` | Cost estimate from quantities and unit prices |

</details>

<details>
<summary><strong>Workflows (12 tools)</strong></summary>

| Tool | Description |
|------|-------------|
| `civil3d_workflow` | Multi-step QC, grading, pipe design, standards, data shortcut and publishing workflows |
| `civil3d_workflow_corridor_qc_report` | Corridor QC, optionally with a report |
| `civil3d_workflow_grading_surface_volume` | Grading cut/fill between two surfaces |
| `civil3d_workflow_surface_comparison_report` | Surface comparison followed by a volume report |
| `civil3d_workflow_data_shortcut_publish_sync` | Publishes a data shortcut and syncs it |
| `civil3d_workflow_data_shortcut_reference_sync` | References a data shortcut and syncs it |
| `civil3d_workflow_project_startup` | Health, drawing readiness, optionally a new saved drawing |
| `civil3d_workflow_project_reference_setup` | References several data shortcuts, syncs, optionally saves |
| `civil3d_workflow_drawing_readiness_audit` | Health, drawing state, selection and standards in one audit |
| `civil3d_workflow_pipe_network_design` | Sizes a gravity network, optionally with hydraulics |
| `civil3d_workflow_plan_production_publish` | Publishes a sheet set or layouts to PDF |
| `civil3d_workflow_qc_fix_and_verify` | Audits drawing standards, fixes, and checks again |

</details>

---

## Code execution and saved scripts

When no dedicated tool fits, the AI writes C# that runs inside Civil 3D, with the AutoCAD and Civil 3D .NET APIs.
The engine comes from [barbosaihan/civil3d-mcp](https://github.com/barbosaihan/civil3d-mcp) and runs on this
project's host queue, permissions, approvals and logging.

| Tool | What it does | Approval |
|---|---|---|
| `civil3d_query` | Read-only C#: the transaction is always rolled back; commits, commands, saves and file writes are refused | No |
| `civil3d_execute` | C# that may change the drawing: commits on success, rolls back on any error, one undo step | Yes |
| `acad_command` | A native command with its prompt answers, e.g. `["_.-LAYER","_M","C-ROAD",""]`; objects are given by handle (`{"handle":"5687F"}` for an object prompt, `{"handles":[...]}` then `""` for Select objects), so no click is needed; `dialog: {title, press}` presses that button in that dialog during the command | Yes |
| `civil3d_script` | `save` / `list` / `get` / `run` / `delete` saved scripts; `compile` checks code without running it; `api` looks up real Autodesk types and members; `status` | save, run, delete |

Before writing new code the AI looks for a saved script (`civil3d_script action=list`) and a proven skill
(`civil3d_skills action=search`). Compile errors come with hints (the closest member name, the missing namespace).

**Script globals:** `Document`, `CivilDoc`, `Database`, `Transaction`, `Editor`, `ModelSpace`, `Args` (typed access
to the call's `args`), `Print(obj)`, `Get<T>(id)`, `AddToModelSpace(entity)`, `FromHandle(hex)`, `IsWriteMode`,
`CancellationToken`. Common AutoCAD and Civil 3D namespaces are imported. End with `return new { ... };` to send
results back as JSON.

| Helper | What it does |
|---|---|
| `OpenDrawings` | The drawings open in this Civil 3D window (name, path, active) |
| `Reference(nameOrPath)` | Opens another open drawing, or a `.dwg` read in the background, **read only** (e.g. a finished go-by); changes still go to the active drawing |
| `FocusOn(min, max)` / `FocusOn(points)` / `FocusOn(ids)` | Names the area a write worked on; the view zooms there afterwards |
| `RemovePointGroup(name)` | Deletes a point group safely |
| `SectionSources(groupId)` / `SetSectionSources(groupId, names, styleId)` | Reads and sets a sample line group's sources without the call that crashes Civil 3D |
| `SwitchTab(name)` | Switches to a sheet or `"Model"` from paper space; switching from inside a sheet viewport can freeze Civil 3D, so the direct ways are refused |

Scripts can't delete sheets (`LayoutManager.DeleteLayout`): a preview or a failed run can't take that back whole, and the
sheets return when the drawing is reopened. The AI uses AutoCAD's own command instead:
`acad_command ["_.-LAYOUT","_Delete","<sheet name>"]`.

```csharp
// civil3d_query with args: { "layer": "C-TOPO*" }
var filter = new SelectionFilter(new[] { new TypedValue((int)DxfCode.LayerName, Args.GetString("layer")) });
var result = Editor.SelectAll(filter);
return new { count = result.Status == PromptStatus.OK ? result.Value.Count : 0 };
```

**Saved scripts.** When code works and the task will come up again, the AI (with your OK) saves it with
`civil3d_script action=save`: a name, description, mode (`read` or `write`) and typed parameters. Scripts are
compile-checked before saving and stored as plain `.csx` files in `<shared folder>\civil3d\scripts`
(`CIVIL3D_SCRIPTS_DIR` to change it). The AI reruns one with `action=run`; you run one with `MCPRUN` (point
parameters are picked in the drawing) and list them with `MCPSCRIPTS`. Re-saving archives the previous version.

---

## Learning on the job, knowing the job

The assistant keeps what it learns on your PC, in the suite's shared folder (`Documents\Project Knowledge` by
default, or `PROJECT_KNOWLEDGE_DIR`), so it improves with use. Knowledge comes in three kinds, each in its place, and
the assistant asks before saving, changing or removing any of it.

| Kind | What | Where (in the shared folder) | Tool |
|---|---|---|---|
| How to drive Civil 3D | **Preferences**: your standing rules ("we plot at 1\" = 30'") | `civil3d\preferences.json` | `civil3d_preferences` |
| | **Lessons**: short, non-obvious facts about the Civil 3D API, tagged with API names | `civil3d\memory\lessons.jsonl` | `civil3d_memory` |
| | **Skills**: how to do a task (when, rules, pitfalls, the script) | `civil3d\skills\` | `civil3d_skills` |
| | **Saved scripts** | `civil3d\scripts\` | `civil3d_script`, `MCPRUN` |
| This job | **Project knowledge**: what Project Analyzer read from the job folder, plus notes the tools add | `projects\<job>.db` | `civil3d_project_notes` |
| | **User Knowledge**: your own documents for the job (guidelines, client standards, code books) | `projects\<job>\User Knowledge\` | `civil3d_project_notes action=files / read` |
| | **Job Lessons**: lessons for this job only, one Markdown document per topic | `projects\<job>\Job Lessons\` | `civil3d_project_notes action=lessons / lesson_read / lesson_write` |
| Every job | **Good practices**: engineering and company practice ("storm pipe minimum slope is 0.5%") | `practices.json` | `civil3d_practices` |

- **Every new chat starts informed**: the server's instructions tell the assistant to read the built-in
  `working_safely_in_civil3d` skill first, and that skill's answer brings your preferences, the good practices and
  the list of your skills. (They used to be in the instructions themselves, but Claude Code keeps only the first 4,096
  characters of those.)
- **Know-how stays general.** Preferences, lessons, skills, scripts and practices are refused when they name a job,
  a drawing file, an absolute or network path, or a folder in your profile; facts about a job go in its project
  notes. The check finds names and paths, not meaning, so read what the assistant wants to save before you say yes.
- **Lessons find themselves.** Lessons whose topics appear as whole words in code the AI runs come back with the
  result, and with a failed call when its message names two of their topics. Skills and lessons record the Civil 3D
  release they were verified on; on another release the AI is told to verify.
- **Add, never delete.** Improving a skill or re-saving a script archives the previous version (`_archive`);
  removing a note, lesson or practice retires it. Your skill with a built-in skill's name replaces it for you, and
  updates never overwrite your files. Everything except the project databases is plain text you can edit.
- **Knowing the job.** When the drawing belongs to a known job (matched by folder), the first code result of a
  session carries a short overview. `civil3d_project_notes` then offers `overview`, `search` (words and codes such as
  `MH-3`, `12+50`, `C-104` in every file Project Analyzer read), `file`, `entity`, `timeline`, `latest` (the newest
  version of a file), `checks` (what Project Analyzer found worth a look), `changes` (requirement and file changes),
  and `locate` (where a path written in a drawing is in a copied job folder). `list`, `link`, `unlink`, `add`,
  `update`, `remove` manage Civil 3D MCP's own notes and folders.
- **User Knowledge.** The folder is created empty the first time a tool opens the job; nothing in it is ever changed.
  The assistant reads text, Word, Excel and PowerPoint itself; PDFs and scans need Project Analyzer. It follows a
  document that applies and names it, and tells you when one conflicts with the drawings rather than choosing.
- **Shared safely.** The job database is opened read-only to read; Civil 3D MCP writes only its own notes and folders,
  waits while Project Analyzer writes, and never writes a damaged database. Keep the shared folder on a local disk.
  To share scripts with a team, point `CIVIL3D_SCRIPTS_DIR` (where Civil 3D starts) at a folder only trusted people
  can write to.
- **Which folder.** The first of `PROJECT_KNOWLEDGE_DIR`, `CIVIL3D_KNOWLEDGE_DIR` (its earlier name),
  `Documents\Project Knowledge` if it exists, an earlier default that exists (`Documents\Civil3DMcp-KnowledgeBase`,
  then `Documents\Civil3DMcp`), else `Documents\Project Knowledge`. No tool renames it.

### Works on its own, better together

Civil 3D MCP is one of three tools that can share what they know about a job:
[Project Analyzer](https://github.com/michaelwachter20/project-analyzer) (reads a whole job folder) and TBC MCP
(Trimble Business Center). Each installs, updates and works on its own; on the same PC they meet in the shared folder
with no setup.

| Installed | What you get |
|---|---|
| Civil 3D MCP alone | All its Civil 3D tools; project notes in the job's project database (created when you link a job); good practices; User Knowledge documents in text, Word, Excel and PowerPoint |
| + Project Analyzer | Every job and User Knowledge document searchable and readable (PDFs and scans too), the people, timeline, checks and references it found, and `locate` for copied job folders |
| + TBC MCP | Notes either tool adds are seen by the other; good practices are shared |

Civil 3D 2027 also installs Autodesk's own **AutoCAD MCP Server**. It is a separate program for plain AutoCAD; Civil 3D
MCP neither needs nor uses it. Connect your AI to one of the two while it changes a drawing, so it doesn't mix them up.

---

## Autodesk help in chat

`civil3d_help` answers how-to questions. A plain `search` asks **Autodesk's online help** first; when that can't answer (no
internet, turned off, nothing found) it searches the Autodesk Offline Help installed with Civil 3D by itself and says why.
It adds the best matching Autodesk tutorial video (a player, plus a direct MP4 link). It doesn't need Civil 3D running.

```json
{ "action": "search", "query": "how do I create grading criteria?", "version": "2027" }
```

**Autodesk's online help** (`search_online` asks only this) is Autodesk's own public
[Product Help MCP server](https://help.autodesk.com/view/ADSKMCP/ENU/?guid=ADSKMCP_ProductHelpMcp_autodesk_product_help_mcp_server_html),
with the product documentation and the support articles: error messages, known problems and fixes. No sign-in is needed.
It is the only part of this server that calls the internet,
and it sends Autodesk the search words, the language, the product and the release, nothing about your drawing; a query
that names one of your jobs, a drawing file or a folder is refused before anything is sent. `CIVIL3D_ONLINE_HELP=false`
turns it off, and every search then stays on your computer.

**The installed help** (`search_installed` asks only this) is found under Program Files and indexed on the first search
(`%LOCALAPPDATA%\Civil3DMcp\help-index`). It works without internet, and `get_topic` returns a whole topic with its
citation, screenshots and diagrams.

Other actions: `get_topic` (one topic by id, `includeImages`), `search_videos` (`maxVideos`), `status`, and
`reindex` (only with `CIVIL3D_ENABLE_HELP_REINDEX=true`). `includeVideos: false` leaves the video out.

---

## Known limits

- Civil 3D 2027 only, tested on the English build named above. Not plain AutoCAD.
- Civil 3D's API doesn't reach grading groups. The AI can make, replace, list and delete gradings along a feature line;
  you make a surface from their group in Civil 3D. In a drawing
  with several surfaces you may have to choose the target surface once in the Grading Creation Tools; a grading that
  ends on another surface is taken back.
- The AI's sheets along a road are ordinary layouts, not from Civil 3D view frames: if the road moves, they are made
  again. It can make view frames too, but turning those into sheets is Civil 3D's Create Sheets, which you run.
- Some actions open Civil 3D dialogs (STM, Storm and Sanitary Analysis, data shortcut sync) and wait until you close
  them (`CIVIL3D_DIALOG_TIMEOUT`, 30 minutes).
- The view follower works in model space only. `view_image` pictures the active viewport.
- A script that recurses, or makes one long call into Civil 3D, can't be stopped by the timeout and can freeze
  Civil 3D until it returns.
- The code guardrails are not a security boundary. Approvals stop accidents, not a determined program running under
  your Windows account.
- What still needs live validation and work is in [ROADMAP.md](./ROADMAP.md).

---

## Troubleshooting

**"No Civil 3D window has the AI connection on" / cannot connect**
- The connection is off: click **AI Connection** on the **Civil 3D MCP** ribbon tab or type `C3DMCPSTART`. It is off
  every time Civil 3D starts.
- `C3DMCPSTATUS` shows the session number and port (8080-8089). If you set `CIVIL3D_PORT` on the server, it must
  match; usually it is better left unset.
- No ribbon tab: the plugin didn't load. Rerun `Install-Civil3DPlugin.cmd` with Civil 3D closed, and answer
  **Always Load** when Civil 3D asks. 2026 and earlier can't load it.

**`CIVIL3D.PERMISSION_DENIED`**: the AI Permissions level on the ribbon doesn't allow that (Read only, or Edit for
C# writes and AutoCAD commands). Nothing ran. Raise the level if you want the change; the AI is told not to work
around it.

**`CIVIL3D.PAUSED`**: you paused the AI on the ribbon. Nothing ran. Resume it there.

**`CIVIL3D.PASSWORD_REQUIRED`**: the session has a password. Give it to the AI, which calls
`civil3d_session action=unlock`, or clear the password on the ribbon.

**`CIVIL3D.SESSION_REQUIRED`**: several Civil 3D windows have the connection on. Tell the AI which session number
(shown on the ribbon tab) to use; it calls `civil3d_session action=use`.

**`CIVIL3D.HOST_BUSY` or "Request timed out" while you use Civil 3D**: AI requests wait while you are inside a
command. Finish or press Esc.

**`CIVIL3D.APPROVAL_REQUIRED`**: the action needs an approval token; the AI should preview and request approval.
A token stops working when the parameters, the drawing or the session change.

**"No active document"**: open a drawing first.

**"Alignment/Surface not found"**: names are case-insensitive but must otherwise match; ask the AI to list them.

**A tool name isn't in my client's list**: expected; aliases are hidden by default. Use the job-area tool with
`action`, or set `CIVIL3D_ENABLE_TOOL_ALIASES=true` and restart the client's connection.

**An answer says it was cut**: the rest is kept; the AI reads it with `civil3d_report`.

**Where to look**: `civil3d_health`, `C3DMCPSTATUS`, and the plugin log `%LOCALAPPDATA%\Civil3DMcpPlugin\plugin.log`.

---

## Configuration reference

Everything is optional; the defaults suit a normal local setup. Variables for the **MCP server** go in the AI app's
server settings (the `env` block of its MCP configuration). Variables for the **plugin** go in the Windows environment
that starts Civil 3D (a user environment variable, then restart Civil 3D). A few are read by both.

### MCP server (Node.js)

| Variable | Default | Purpose |
|---|---|---|
| `CIVIL3D_HOST` | `localhost` | Where the server connects to the plugin |
| `CIVIL3D_PORT` | *(unset)* | Forces one port. Unset, the server finds the sessions from their session files; `civil3d_session action=use` wins over it |
| `CIVIL3D_SESSIONS_DIR` | `%LOCALAPPDATA%\Civil3DMcpPlugin\sessions` | Where the session files are read (tests) |
| `CIVIL3D_CONNECT_TIMEOUT` | `5000` | Milliseconds to wait for the TCP connection |
| `CIVIL3D_COMMAND_TIMEOUT` | `120000` | Milliseconds one call may take (script calls get their own limit plus a margin) |
| `CIVIL3D_DIALOG_TIMEOUT` | `1800000` | Milliseconds for calls that wait while you work in a Civil 3D dialog |
| `CIVIL3D_MAX_RESPONSE_BYTES` | `8388608` | Largest answer accepted from the plugin |
| `CIVIL3D_MAX_INLINE_KB` | `48` | Answers larger than this are cut and kept for `civil3d_report` |
| `CIVIL3D_ENABLE_TOOL_ALIASES` | `false` | `true` lists every alias as well |
| `CIVIL3D_TOOL_MODE` | *(unset)* | `search` lists only the everyday tools plus `civil3d_tools` / `civil3d_tools_call` |
| `CIVIL3D_APPROVAL_MODE` | enforced | `disabled` skips approvals; only for a disposable test setup |
| `CIVIL3D_LOG_LEVEL` | `info` | `debug`, `info`, `warn` or `error`; logs go to stderr |
| `CIVIL3D_RELEASE` | asked from the plugin, else `2027` | Release stamped on skills and lessons when Civil 3D can't be reached |
| `CIVIL3D_SKILLS_DIR` | bundled `skills/` | Replacement folder for the built-in skills |
| `CIVIL3D_USER_SKILLS_DIR` | `<civil3d folder>\skills` | Folder for learned skills only |
| `CIVIL3D_HELP_ROOT` | found automatically | A Civil 3D Offline Help `Help` folder |
| `CIVIL3D_HELP_VERSION` | `2027` | Preferred help version |
| `CIVIL3D_HELP_CACHE_ROOT` | `%LOCALAPPDATA%\Civil3DMcp\help-index` | Help index folder |
| `CIVIL3D_ENABLE_HELP_REINDEX` | `false` | Allows `civil3d_help action=reindex` |
| `CIVIL3D_HELP_MAX_IMAGE_BYTES` | `6291456` | Most image bytes in one help answer |
| `CIVIL3D_ONLINE_HELP` | on | `false` turns off Autodesk's online help; `civil3d_help` then searches only the installed help |
| `CIVIL3D_VIDEO_CATALOG` | bundled catalog | A refreshed video catalog (`scripts/scrape_autodesk_videos.py`) |
| `CIVIL3D_DEBUG_PATHS` | `false` | `true` shows local help paths in answers |
| `MCP_HTTP_ENABLED` | *(unset)* | `true` starts the local HTTP bridge (see [HTTP bridge](#http-bridge)) |
| `MCP_HTTP_HOST`, `MCP_HTTP_PORT`, `MCP_HTTP_TOKEN`, `MCP_HTTP_MAX_BODY_BYTES`, `MCP_HTTP_ALLOWED_ORIGINS`, `MCP_HTTP_ALLOWED_HOSTS` | see [HTTP bridge](#http-bridge) | Only when the bridge is on |

### Civil 3D plugin

| Variable | Default | Purpose |
|---|---|---|
| `CIVIL3D_MCP_AUTOSTART` | `false` | `true` turns the AI connection on when the plugin loads |
| `CIVIL3D_MCP_PORT` | first free of 8080-8089 | A fixed port for this Civil 3D |
| `CIVIL3D_MCP_REQUIRE_KEY` | `1` | `0` accepts requests without the session key (only for an older MCP server) |
| `CIVIL3D_FILE_ROOTS` | your Documents folder | Semicolon-separated folders the plugin may read from and write to; add job folders here |
| `CIVIL3D_IMPORT_ROOTS` / `CIVIL3D_EXPORT_ROOTS` | `CIVIL3D_FILE_ROOTS` | Import-only / export-only folders |
| `CIVIL3D_READ_CONTEXT` | `application` | `command` runs reads in command context (they then add undo steps) |
| `CIVIL3D_SCRIPT_UNDO_GROUP` | `true` | Wraps each write in one undo group |
| `CIVIL3D_SCRIPT_SANDBOX` | enforced | `disabled` skips the code guardrails (the read-only rules always apply) |
| `CIVIL3D_FOLLOW_VIEW` | `true` | `false` keeps the view where it is after writes (`C3DMCPFOLLOW` at runtime) |
| `CIVIL3D_POINT_CREATION` | `ask` | `off` refuses points made other than by `import_file`; `allow` skips the window (unattended tests only) |
| `CIVIL3D_FILE_WRITE_COMMANDS` | `ask` | AutoCAD commands that write files (SAVEAS, WBLOCK, EXPORT, ...): `ask` shows a window in Civil 3D that only you can answer, `off` refuses them, `allow` skips the window (unattended tests only) |
| `CIVIL3D_BACKUP_KEEP` | `5` | DWG backups kept per drawing for `backup: true` |
| `CIVIL3D_MCP_LOG_DIR` | `%LOCALAPPDATA%\Civil3DMcpPlugin` | Folder of the rotating `plugin.log` |
| `CIVIL3D_MCP_LOG_LEVEL` | `info` | Plugin log level |

### Read by both

| Variable | Default | Purpose |
|---|---|---|
| `PROJECT_KNOWLEDGE_DIR` | `Documents\Project Knowledge` | The suite's shared folder (`CIVIL3D_KNOWLEDGE_DIR` is its earlier name) |
| `CIVIL3D_MCP_KNOWLEDGE_DIR` | `<shared folder>\civil3d` | Civil 3D MCP's own preferences, lessons, skills and scripts |
| `CIVIL3D_SCRIPTS_DIR` | `<civil3d folder>\scripts` | Saved scripts, for `civil3d_script` and `MCPRUN`; set it in both places |
| `CIVIL3D_SCRIPT_TIMEOUT_SECONDS` | `110` | Script time limit when a call sets no `timeoutSeconds` |
| `CIVIL3D_IDLE_WAIT_SECONDS` | `30` | How long a request waits for a running command before `CIVIL3D.HOST_BUSY` |

The server reads the last two only to know how long to wait for the plugin; set them where Civil 3D starts and, if
you change them, for the server too. The live test variables are under [For developers](#for-developers).

---

## For developers

How the code is laid out, the repository rules and how to add a tool are in [CLAUDE.md](./CLAUDE.md); how it works
inside is in [docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md).

### Build from source

Needs Node.js 22.15+, and for the plugin the .NET 10 SDK and a licensed Civil 3D 2027 installation (the Autodesk
DLLs are referenced from it and never copied into the repository). Visual Studio 2026 is optional; 2022 can't target
AutoCAD 2027.

```powershell
git clone https://github.com/michaelwachter20/civil3d-mcp-unified.git
cd civil3d-mcp-unified
npm install
npm run build
dotnet build .\Civil3D-MCP-Plugin\Civil3DMcpPlugin.csproj -c Release
```

The plugin build finds `accoremgd.dll`, `AcDbMgd.dll`, `acmgd.dll`, `AecBaseMgd.dll`, `AeccDbMgd.dll` and
`AeccPressurePipesMgd.dll` in `/p:Civil3DReferencesPath=<folder>`, else under `/p:Civil3DInstallPath=<folder>`
(default `C:\Program Files\Autodesk\AutoCAD 2027`, with its `C3D` and `ACA` subfolders), else in an untracked
`C_References` folder. Load the output with `NETLOAD`, keeping the whole `bin\Release\net10.0-windows` folder
together (the Roslyn DLLs are needed). Civil 3D locks a loaded plugin until it closes: build into a new folder with
`-o` and `NETLOAD` that copy in a fresh Civil 3D. Without Civil 3D, `/p:Civil3DFromNuGet=true` compiles against
Autodesk's NuGet packages instead: a compile check only (CI runs it), not a build to install. Don't load a development copy and the installed bundle in the same
Civil 3D.

Register the source build with Claude Code: `npm run claude:add` (project scope; `claude:add:user` for every
project, `claude:print-add` to only print the command). For Claude Desktop from source, add a server with command
`node` and argument `<repo>\build\index.js`, or build the extension with `npm run package:claude` (writes the `.mcpb`
and checksums to `dist/claude-desktop/`). More on packaging and npm is in
[docs/DEPLOYMENT.md](./docs/DEPLOYMENT.md).

### Checks

Offline, no Civil 3D needed: `npm run build`, `npm test`, `npm run docs:check` (fails when
`docs/tools.generated.md` doesn't match the manifest; regenerate with `npm run docs:generate`), `npm run
version:check`, and after a plugin change the `dotnet build` above. `npm run test:startup` starts the built server
once; `npm run test:p2-boundaries` builds and runs the .NET file-boundary harness (antivirus may scan the small
unsigned program it builds; excluding the repo's `bin` folders avoids that). `npm test` needs Windows, because job
paths are Windows paths.

### Live suites (a person at Civil 3D)

They need Civil 3D open with a drawing and the AI connection on. An automated session must not start Civil 3D.

| Command | What it does |
|---|---|
| `npm run test:live-plugin` | Read-only check of the plugin: health and drawing context |
| `npm run test:live-mcp-client` | Runs the built server as a real MCP client would: tools, annotations, progress, resources |
| `npm run test:live-host` | Query, concurrency, document switching, create/undo, delete, jobs and cancellation on disposable drawings |
| `npm run test:live-fixture` | Builds a drawing with hand-worked answers (planar surfaces, a straight alignment) through the tools and checks every answer |
| `npm run test:live-all` | The plugin, client and host suites in a row |

`test:live-host` and `test:live-fixture` change drawings only when `CIVIL3D_LIVE_SMOKE_CONFIRM=DISPOSABLE_DRAWING`
is set. `test:live-host` also needs the MCP server already running with `MCP_HTTP_ENABLED=true`, and
`CIVIL3D_LIVE_SMOKE_QC_PATH` set to a `.txt` path in an allowed folder (the QC report it writes). The suites stop unless
the plugin in Civil 3D is the one built from this source (`CIVIL3D_LIVE_ALLOW_OTHER_PLUGIN=1` skips that check). The
day-at-Civil-3D test plan is [docs/LIVE-TEST-PLAN.md](./docs/LIVE-TEST-PLAN.md).

### Release

1. `npm version <x.y.z> --no-git-tag-version`, then `npm run version:sync` and `npm run docs:generate` (the generated
   docs name the version, and CI checks them).
2. Add a `## v<x.y.z>` section to `CHANGELOG.md`; it becomes the release notes.
3. On the PC with Civil 3D, `npm run plugin:prebuild`, and commit `prebuilt/` (GitHub's machines have no Civil 3D;
   Autodesk's DLLs never leave your PC).
4. Commit, push, and push a tag `v<x.y.z>`.

The [Release workflow](.github/workflows/release.yml) runs the tests, builds the zip with the prebuilt plugin, runs
the privacy and Autodesk-DLL checks and publishes the release. It stops if the tag doesn't match `package.json` or
the prebuilt plugin doesn't match the source. `npm run package:release` builds the same zip locally (it refuses to
finish if a file contains the builder's user name or profile path); `npm run release:publish` publishes from your PC
with the GitHub CLI.

### HTTP bridge

Off unless `MCP_HTTP_ENABLED=true`; nothing in the normal setup uses it. It exposes the same tools to local HTTP
clients, with the same validation and approvals.

| Variable | Default | Purpose |
|---|---|---|
| `MCP_HTTP_HOST` | `127.0.0.1` | Bind address; a non-loopback address needs `MCP_HTTP_TOKEN` and `MCP_HTTP_ALLOWED_HOSTS` |
| `MCP_HTTP_PORT` | `3000` | Port |
| `MCP_HTTP_TOKEN` | *(unset)* | Shared secret: `Authorization: Bearer <token>` or `X-MCP-Token: <token>` |
| `MCP_HTTP_MAX_BODY_BYTES` | `1048576` | Largest `POST /execute` body |
| `MCP_HTTP_ALLOWED_ORIGINS` | *(unset)* | Browser origins allowed to call it |
| `MCP_HTTP_ALLOWED_HOSTS` | loopback names | Accepted `Host` headers |

Endpoints: `GET /health` (the bridge only), `/health/live`, `/health?deep=1` (runs `civil3d_health`),
`/health/ready` (503 until bridge, plugin and queue are ready), `/health/plugin`, `/health/queue`, `/health/version`,
`GET /tools` (every registered name, aliases included), and `POST /execute` with
`{ "tool": "<name>", "parameters": { ... } }`. Safe-to-retry calls may carry an `idempotencyKey` (up to 128
characters): identical calls share the result for two minutes, and the same key with other parameters is refused
with `CIVIL3D.CONFLICT`.

### Contributing

Work happens on feature branches merged into `main`. Run the offline checks before committing, keep job data out of
the repository (CLAUDE.md, rule 1), and add user-visible changes to [CHANGELOG.md](./CHANGELOG.md). Other MCP servers
reviewed, and the ideas taken from them, are in [docs/OTHER-MCP-SERVERS.md](./docs/OTHER-MCP-SERVERS.md).

| Doc | What it is |
|---|---|
| [CLAUDE.md](./CLAUDE.md) | Guide for changing the code: layout, checks, rules |
| [docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md) | How it works inside |
| [docs/DEPLOYMENT.md](./docs/DEPLOYMENT.md) | Other ways to deploy the server |
| [docs/tools.generated.md](./docs/tools.generated.md) | Every tool and action, generated from the code |
| [CHANGELOG.md](./CHANGELOG.md) | Release history and upgrade notes |
| [ROADMAP.md](./ROADMAP.md) | What needs working on |

---

## Credits and licence

Built on [Sacred-G/Civil3D-mcp](https://github.com/Sacred-G/Civil3D-mcp) by Steven Bouldin (the MCP server, the
Civil 3D plugin and the dedicated tools) and [barbosaihan/civil3d-mcp](https://github.com/barbosaihan/civil3d-mcp) by
lisiting01 (the Roslyn C# engine and templates). Maintained by Michael Wachter. Ideas adopted from other MCP servers
are credited in [docs/OTHER-MCP-SERVERS.md](./docs/OTHER-MCP-SERVERS.md).

[MIT](./LICENSE), with the copyright lines of all three in [LICENSE](./LICENSE); third-party components are listed in
[THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md). Autodesk, AutoCAD and Civil 3D are trademarks of Autodesk, Inc.;
this project is not affiliated with Autodesk.
