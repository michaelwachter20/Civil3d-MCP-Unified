# Other AutoCAD / Civil 3D MCP servers: what we reviewed and took

We study other MCP servers for AutoCAD and Civil 3D one at a time and adopt only what they do **better** than this
repository, re-implemented for our code (not copied), crediting the idea in a code comment. Check this list before
reviewing a repository, so none is done twice. Update it when a review ends.

How a review goes: clone into a scratch folder outside this repository (never run its scripts or install its
dependencies), read it end to end, compare with ours, list what is better, implement only the items the user
approves, test, commit, then delete the clone.

## Reviewed

### nezolder/civil3d-mcp-roslyn - done 2026-12-03

- <https://github.com/nezolder/civil3d-mcp-roslyn>, MIT, reviewed at its `main` of 2026-12-03 (Civil 3D 2025). Same
  lineage as ours (barbosaihan/civil3d-mcp): three tools (execute, query, skills) over Roslyn code execution.
- **Adopted** (our own implementations; commits 62a5633, fdcf6a0, c50c007, 66ae3eb, 0c71dff):
  - no commit after a script's time limit or once the caller has gone (`ScriptEngine.ThrowIfPastDeadline`)
  - `await` refused in scripts (`ScriptLoopGuard.ThrowIfAwait`)
  - per-call `timeoutSeconds`, with the server waiting to match (`SocketClient.commandTimeoutMs`)
  - `outcome` (not_started / failed / unknown) on every error (`src/utils/callOutcome.ts`)
  - the running call's stage in health (`PluginRuntime.SetOperationStage`)
  - compile-error hints from Roslyn symbols (`ScriptCompileHints.cs`)
  - `requireSaved` / `backup` / command-line echo before writes (`WriteSafety.cs`)
  - API lookup from Roslyn symbols (`ScriptApiLookup.cs`, `civil3d_script action=api`)
  - change list of a write (`ScriptChangeList.cs`), `preview: true`
  - pictures of the drawing for the AI (`ViewImageCommands.cs`, `civil3d_drawing action=view_image`)
  - putting DBMOD back after requests that keep nothing (`ModifiedMarkGuard`; their native `acdbSetDbmod` lookup at
    first, AutoCAD's managed `Autodesk.AutoCAD.Internal.Utils.SetDbmod` since 3.3.0)
  - the per-session key idea, grown into our own sessions + optional password design (c09cf0a, 4d10c96)
- **Not taken:** the write journal (our plugin log covers it), plugin-side idempotency keys (our single-use approval
  tokens cover it), the modal-command route into Civil 3D (a different way to the same goal; risky to switch),
  C3DMCPRESET (can't stop a running script), multi-instance discovery as they built it (we did our own), their PDF
  plotting skill (we have `PdfPublisher` and jobs).

### ctrlxbruce/Autocad-Civil3D-MCP - done 2026-12-03

- <https://github.com/ctrlxbruce/Autocad-Civil3D-MCP>, MIT, reviewed at commit 0f545b4 (2026-11-23, Civil 3D 2025).
  Python MCP server + C# plugin, 175 tools, a router that wraps every tool in one transaction.
- **Adopted** (our own implementations; commits c614c84, a72d6cf, ca35c3a, c76d962):
  - `acad_command` checks every word, blocks the external commands and aliases of the `acad.pgp` Civil 3D uses
    (DEL, DIR, NOTEPAD, ...), and the code-trust system variables (`AcadCommandGuard.cs`, `AcadPgpFile.cs`)
  - "busy" within 1.5 s while any modal window is open (`WaitingDialog.ModalBlocker`)
  - undo that takes back only the AI's own steps and treats palette or grip edits as the user's work (`UndoGuard.cs`)
  - search mode for a smaller tool list (`CIVIL3D_TOOL_MODE=search`, `src/tools/toolSearch.ts`)
- **Not taken:** preview of every tool (the user decided it isn't needed: `civil3d_execute` already previews, and
  making it airtight for tools that act outside the drawing is large), the per-drawing lock (our approval tokens
  already bind every real write to the drawing and session), their token file (we have keys, sessions and a
  password), the change log (already adopted from nezolder), the MCPTEST self-test command, their tool set (ours is
  larger, plus C#).

### HorizunGroup/horizun-civil3d-mcp - built 2026-12-03 (both passes)

- <https://github.com/HorizunGroup/horizun-civil3d-mcp>, Apache-2.0, reviewed at commit c002a86 (2026-11-03, Civil 3D
  2025 first). C# MCP server + plugin over a named pipe; 28 tools / 163 actions; typed writes that dry-run, confirm
  and re-read.
- **Adopted** (our own implementations): post-commit re-read verification (`PostCommitVerification.cs`,
  `VerificationChecks.cs`), AI Permissions on the ribbon with Pause (`AiPermissions.cs`), `civil3d_qc audit_drawing`,
  `civil3d_surface deviation_check` (`DeviationMath.cs`), approval refusals that name the broken binding,
  `npm run test:live-fixture` (known-answer fixture).
- **Second pass** (all 38 command files read), built: sections computed inside the write that makes them, one "can
  this be edited?" check (data-shortcut references, locked layers, xrefs, block definitions), label text overrides
  through text components (`label_set_text`), breaklines/boundaries from drawing objects, elevation/slope analysis
  bands, paste surface, sampling that keeps off-surface rows, a copy save that doesn't move the drawing, data-shortcut
  publish checks, point group `addNumbers`, feature-line elevations from a surface, corridor targets by index or
  subassembly and on feature lines/polylines, per-PI radii with a tangent-fit check (`StationMath.CurveFitProblems`),
  offset EG profiles, alignment-aligned sheet viewports (and turning a viewport on from another tab), a georeference
  report (`GeoMath.cs`). Its API gotchas became general lessons in the user's knowledge base, each marked confirmed
  on 2027 or reported on 2025.
- **Second pass, built 2026-12-31:** slope, contour, note and segment labels (`LabelMoreCommands.cs`), block attributes
  (`TextCommands.cs`); a new corridor's stations default to where alignment and profile overlap, whether a style is used,
  part sizes with their units (`includeSizes`), cut and fill factors on `surface_volume`.
- **Not taken:** dry run before every write (declined in survey 2), named pipe, their undo_last (they disabled it),
  C# channel (ours richer), LandXML writer (lines/curves only; maybe later, carefully), geometric grading engine
  (later), editable COGO CSV (edits points), Revit terrain, ChatGPT tunnel.

### Jjo37/new-acad - built 2026-12-03

- <https://github.com/Jjo37/new-acad>, MIT, reviewed at commit 2139fcc (2026-11-30, v1.18.3, Civil 3D/AutoCAD
  2025-2027). An in-app AI palette with its own LLM agent, plus an MCP server (274 tools); server and plugin are both
  forks of Sacred-G/Civil3D-mcp, like ours, with the plugin grown to 99 files.
- **It showed bugs in ours** (checked): time of concentration (tr55_sheet, nrcs_lag) 60 times too small; label sets
  set through a `LabelSetId` that Alignment and Profile don't have on 2027; parcel perimeter and vertices always empty
  (no `Perimeter`/`BaseCurve` on 2027); signed pipe minimum-slope check; arguments accepted but never read by the
  plugin; 12 README tool names that don't exist; open/new drawing with no drawing open (to verify live).
- **Built** (our own implementations): every bug above, plus surface contours from drawing objects
  (`add_contours_from_objects`), station label groups at an increment (`station_labels`), batch PVIs (`add_pvis`,
  `StationMath.PviBatchProblems`), corridor surfaces from link codes (`surface_add`), a byte-capped drawing summary
  (`summarizeDrawing`), cut-to-fit answers with `cutLists` and `civil3d_report` paging, lessons and repeat notes on
  failed calls (`failureAdvice.ts`), the sent-versus-read argument test and the README tool-name test.
- **Later, after measuring on 2027:** committing regenerating writes from App.Idle (their corridor-surface timing),
  AI-written SAC subassemblies. Balance points (`EarthworkMath.Balance`) and the font check (`check_fonts`) were built
  2026-12-31.
- **Not better:** grading optimisation (slope checked only along grid axes, erases a same-named surface), decimal-comma
  import, their undo journal and replay, lenient parameter coercion, plain-AutoCAD support, the in-app agent.

### shtirlitsDva/cad-mcp - done 2026-12-03 (bugs fixed; no license: ideas only)

- <https://github.com/shtirlitsDva/cad-mcp>, **no license** (README: "TBD"), so nothing may be copied: ideas only,
  written fresh. Reviewed at commit a70bba4 (2026-10-23, v3.2.0, AutoCAD/Civil 3D 2025+, plus Revit). Roslyn C# in a
  persistent session over a named pipe, a script palette, and a batch runner over many drawings.
- **It showed bugs in ours** (checked): the selection answer stops at 100 with no total and names dynamic blocks
  `*Uxx`; a read can start while a modal dialog is open in its first 1.5 s; a script's `Console` output is lost;
  property sets probably unreachable from scripts until AutoCAD loads their assembly.
- **Fixed** (our own code, nothing copied): all four bugs above.
- **Not built, on purpose:** a batch over many drawings, block attributes in results, built-in result shapes, an AI
  activity list. The user decided these are things to ask for when needed (C# does them), not features to keep.
- **Not better:** the persistent script session, the propose-to-palette flow, user-editable serializers run unsandboxed
  at load, retry after a broken pipe (can run a call twice).

### arihov/civil3d-mcp-bridge - built 2026-12-03

- <https://github.com/arihov/civil3d-mcp-bridge>, MIT, reviewed at commit dd7f0a7 (2026-10-30, Civil 3D 2025-2027).
  Python MCP server over HTTP to a C# plugin, 128 tools, offline AASHTO calculators. Its plugin code is thin (writes
  aren't one undo step, arguments ignored, mass haul a stub), but its AASHTO arithmetic is right and showed bugs in ours.
- **It showed bugs in ours** (all checked; fixed and tested live on 2027):
  - our minimum radius was about twice AASHTO's
  - grouped alignment entities read as radius 0
  - profile `maxGrade` was a fraction the AI was never told about
  - station equations reversed on an ordinary overlap
  - a volume method only echoed
  - `earthwork_summary` failed on every call (it always sent an interval the plugin refuses)
  - corridor surfaces had no outer boundary
  - point numbers weren't checked before setting
  - DMS showed 59'60"
  - azimuths and the offset sign weren't told to the AI
  - stopping distance had no grade limit
  - a Claude Desktop config backup was overwritten
  - stale comments

  Live testing found one more: superelevation `set_station` couldn't add the region-dependent station types.
- **Built** (our own implementations):
  - AASHTO 2018 limits in `DesignMath`
  - alignment and profile design checks in `GeometricDesignChecks.cs`: broken-back curves, short reverse tangents,
    grade breaks without a curve, minimum grade, minimum vertical curve length
  - superelevation runoff and tangent runout checks (Eq. 3-23 and 3-24)
  - average-end-area earthwork along an alignment with mass ordinates (`earthwork_by_sections`, `EarthworkMath.cs`)
- **Not built, on purpose** (things to ask for when needed; C# does them):
  - slope-band areas
  - block insertion at a station and offset
  - polyline lengths and areas by layer
  - an alignment from a polyline that keeps its arcs
  - setting design speeds
  - a point group as surface data
  - Bowditch traverse adjustment
  - section views laid out in a grid
  - offline calculators
- **Not better:**
  - their threading
  - `Origin: null` accepted
  - autostart
  - points created without asking and CSV imported by hand
  - blind `UNDO n`
  - "saved" reported before the save
  - CSV written to any path
  - K computed from unrounded SSD (2-7 % low)
  - silent session choice
  - swapped roundabout offsets
  - culvert size match

### medmonie/civil3d-mcp - done 2026-12-04 (noncommercial license: ideas only)

- <https://github.com/medmonie/civil3d-mcp>, **PolyForm Noncommercial 1.0.0** (commercial use needs the author's
  permission), so nothing was copied: ideas only, written fresh. Reviewed at commit 36a345e (2026-12-02, v0.27.0,
  Civil 3D 2024/2025/2027). Python MCP server over TCP to a C# plugin: one tool, reads and edits sent as one
  transaction per batch, a Yes/No window per drawing before the first edit, SewerGEMS / WaterGEMS import, plan and
  profile sheets from an office template. No C# execution.
- **Fixed in ours, each checked live on Civil 3D 2027.1.1:**
  - **Grade points past the rollback.** Their notes said PVI edits survive a rolled-back transaction. Ours: a
    read-only `civil3d_query` added a grade point and changed another's elevation, and a preview through a profile
    opened for read added one its change list didn't show. The sandbox now refuses Civil 3D changes in a query, and
    sub-object changes (grade points, segments) in a preview (`ScriptSymbolCheck.RefuseCivilChange`).
  - **Sheet viewport scale** was 1/scale whatever the units (1:500 on a metric sheet came out 1000 times too small)
    and never explained; now read as people say it from the sheet's and the drawing's units, and described.
  - **The point window** opened again at once when the AI retried after "Don't allow"; now a 30 s pause.
  - **An older plugin than the server** answered "not implemented yet"; health now compares the versions and the
    error says to install the matching plugin.
- **Taken since:** pipe network topology check, cover sampled along the whole pipe, plan and profile sheets from a
  template layout, and a progress heartbeat with the plugin's stage (`progressHeartbeat.ts`, 2026-12-31).
- **Not better:** the per-drawing grant (our permissions are finer), the batch edit model, 2024/2025 builds.
- **Viewports on a layout that isn't the current tab** (their notes said changes can be lost), checked live: a
  scale set there came back as the old one when the layout was opened, and on a never-opened layout the viewport
  `sheet_view_create` added became the layout's own paper-space viewport (1:1, paper size) plus a default viewport
  from Civil 3D, while the answer said the scale asked for. Now a never-opened layout is set up first
  (`Layout.Initialize`), the viewport is turned on last, and a scale is changed with its layout open.

### LuiccianDev/autocad-mcp - done 2026-12-04

- <https://github.com/LuiccianDev/autocad-mcp>, Apache-2.0 (from 2.3.0; MIT before), so code may be reused with its
  copyright line and a note of our changes; nothing was copied this time. Reviewed at commit 6fa580e (2026-11-27,
  v2.7.0, AutoCAD / Civil 3D 2027). Python or .NET MCP server over loopback HTTP with a token to a .NET 10 plugin that
  works from AutoCAD's Idle event; 90 tools, mostly plain AutoCAD (layouts, viewports, title block, PDF, images,
  AutoLISP); 11 thin Civil 3D tools.
- **Fixed in ours:**
  - **Approvals survived a user's edit** that added or removed nothing (the fingerprint was file, units, the unsaved
    flag and object counts; seen live: a viewport scale change left it unchanged). getDrawingInfo now reports
    `userEdits`, the user's own changes to drawing content counted by UndoGuard, and the fingerprint includes it.
  - **PDF publishing** checks every layout, the plot style and the output folder before the plot starts (a wrong
    layout late in the list stopped it halfway, an unknown plot style gave a raw error), and `paperSize` takes the
    paper with the layout's orientation when part of a name matches several. Save As and new sheet sets refuse a
    missing folder too.
- **Taken 2026-12-31:** layout creation and page setup with US papers (`PageSetupCommands.cs`), an image placed from its
  world file (`WorldFile.cs`, `ImageCommands.cs`). Taken before: the command-line state after `acad_command`
  (`completed: false`, `stillRunning`) and four more system variables the AI never changes (APPAUTOLOAD, DEMANDLOAD,
  SAVEFILEPATH, LOGFILEPATH).
- **Not better:** Edit Guard, fire-and-forget command strings, AutoLISP, signed page cursors, screen-copy screenshots,
  drawn title blocks, ISO-only paper, older DWG versions, its Civil 3D tools.

### bimwright/dwg-mcp and desarrolloteambimcivil/tbc_mcp_autocad - done 2026-12-04

- <https://github.com/bimwright/dwg-mcp>, Apache-2.0, reviewed at commit 6409dd4 (2026-12-02, v2.5.2), and
  <https://github.com/desarrolloteambimcivil/tbc_mcp_autocad>, Apache-2.0, a declared fork of it (NOTICE; forked at
  dwg-mcp 2.1.1, reviewed at commit 3e011b8, v2.2.0) that adds readable text and lets Civil 3D load the bundle. Code
  may be reused with the copyright line; nothing was copied this time. .NET MCP server over TCP or a named pipe to a
  plugin built for AutoCAD 2022-2027; 54-78 tools of plain AutoCAD, no Civil 3D objects.
- **Fixed in ours:**
  - **Claude Code cut our server instructions at 4,096 characters** (seen live: they were 5,060 before the user's
    preferences and 13,000 with them, so the REFERENCE ONLY and keep-it-general rules, the preferences, practices
    and skill list never reached the AI). The instructions are now the core rules (about 2.6 KB, 3,900 at most, in a
    test); the user's preferences, practices and own skills come in `forThisUser` with the
    `working_safely_in_civil3d` skill, which the instructions say to read first.
  - **A big key-value map in an answer** (a result keyed by layer or handle) couldn't be cut, so the last resort
    blanked every value, a write's `success` and `verified` included. Maps of 8 keys or more are halved like lists
    (cutLists `kind: "map"`), the last resort keeps small values, and `civil3d_report` pages a map by entry.
  - **UndoGuard** now holds the database whose events it counts, so the user-edit count behind approvals can't stop
    when the managed object is collected.
- **Not taken:** Roslyn in its own load context (Civil 3D 2027 ships Roslyn 4.10, we load 5.0; scripts have compiled
  all day on 2027.1.1, so only if that ever fails; their IsolatedScriptRuntime is a good base). Taken
  2026-12-31: a findings window with clickable objects (`FindingsWindow.cs`), a stale-report note, "did you mean" for
  argument names (`argumentHints.ts`), the drawing window of every view picture.
- **Not better:** target binding, signed cursors, disk spill of big answers, change history in SQLite, atomic batches,
  ToolBaker, toasts, older AutoCAD years, text translation, plain-AutoCAD tools.

### ed-fos/autocad-mcp - done 2026-12-04

- <https://github.com/ed-fos/autocad-mcp>, Apache-2.0 (NOTICE: Copyright 2026 Ed Foster), reviewed at commit 97284ee
  (2026-11-03, v0.3.2, AutoCAD 2027 and AutoCAD Architecture 2027). Code may be reused with the copyright line;
  nothing was copied. Thin .NET MCP server over loopback HTTP with a session token to an add-in that owns 159 tools:
  80 plain AutoCAD (blocks, annotation, layouts, sheets and PDF, solids, C#, LISP) and 79 Architecture; no Civil 3D
  objects, no approvals. Its drafting lessons, each measured in a real drawing session, were the useful part.
- **Fixed in ours:** a sheet viewport gets the annotation scale matching its scale (labels at plotted size); drawing
  info reports `readOnly` and the safety skill says edits to such a drawing are only kept with Save As (flagged, not
  refused, so editing a read-only go-by and saving a copy still works); insert_block places justified and multi-line
  attributes; mass_save_as relies on FILEDIA being put back; SECUREREMOTEACCESS is protected; acad_command and write
  scripts report `systemVariablesChanged` and put the dialog switches back when a command fails or is left waiting
  (SystemVariableWatch); a C# error names the Autodesk call that threw ("thrown by setting Viewport.On").
- **Not taken:** viewports in separate commits (they measured AutoCAD 2027 crashing about 1 run in 4 when one commit
  makes and turns on a viewport; ours runs in command context and made viewports all day on 2027.1.1 without a
  crash, so only if one is seen), a title-block skill (the user didn't want it), a picture of a named layout,
  cancelling a command the AI left waiting, vector PDF reading, linework checks (their DraftingChecks is a good base).
- **Not better:** Idle-queue threading in application context, receipts stored in the drawing, LISP and raw command
  strings, the CLI fallback, AutoCAD's own Roslyn, Architecture and solid tools, architectural drafting symbols.

### puran-water/autocad-mcp - done 2026-12-10

- <https://github.com/puran-water/autocad-mcp>, MIT ("Copyright (c) 2024 AutoCAD MCP Server Contributors"), reviewed
  at commit 5bf5c7d (2026-12-05, v3.2.0, AutoCAD LT 2024-2027). Code may be reused with that copyright line and the
  MIT notice; nothing was copied. Python MCP server, 8 tools, plain AutoCAD only, talking to AutoCAD LT through JSON
  files read by a resident AutoLISP loop; most of its work is about never losing track of a request when AutoCAD is
  slow, busy or restarted (claim or provable cancellation, a fence after an uncertain timeout, no retries).
- **Fixed in ours:** a workflow that makes several changes reports a refused later step as `failed` (finished steps
  stay), not `not_started`: project_startup made the template drawing, then its save was refused and the AI was told
  nothing ran (callOutcome.ts markStepsMayHaveRun); a PDF answer gives the paper each page went on; a layout whose paper DWG To PDF names
  differently goes on the PDF paper of the same size (it went on 11x17), a size it lacks on the smallest paper
  it fits on, with a warning; each page reports its plot scale and its size read back from the PDF, with warnings
  when a sheet isn't full size; a call that ends after the server
  stopped waiting is kept with how it ended (completed, error, cancelled) and shown by civil3d_health as
  `finishedAfterCallerLeft`, which the "outcome unknown" advice points to.
- **Taken since:** a check that a published PDF draws something (our own); a warning when a layout's plot style isn't on
  this PC (`PdfPublisher.cs`, 2026-12-31).
- **Not better:** file IPC with claim/cancel folders and a pending fence (our serialized TCP queue already never runs
  late work and never retries), stopping after any failed request, expected old values on every edit (our approvals
  bind parameters and drawing), journals on disk, the AI clicking dialog buttons, launching its own AutoCAD
  process, session expiry, build-hash qualification, LISP, the DXF backend and P&ID tools.

### Lisson87/Civil3D-mcp - done 2026-12-10

- <https://github.com/Lisson87/Civil3D-mcp>, MIT ("Copyright (c) 2025 lisiting01"), reviewed at commit 80b3a0c
  (2026-12-10, Civil 3D 2026). Nothing was copied. A fork of Sacred-G/Civil3D-mcp (our own starting point) that adds
  about 170 plain-AutoCAD drafting tools, kept volume surfaces, sheets from polyline frames, multi-request batch
  transactions and a multi-method `run_script`.
- **Fixed in ours:** sheet viewports are locked once their scale is set (sheet_view_create, sheet_view_set_scale), so a
  zoom inside one can't change its scale.
- **Not taken:** tuple-free input schemas (our `z.tuple` fields go out as draft-07 tuples, which Claude accepts).
- **Not better:** batch transactions held open between requests, `run_script` over plugin methods, an approval
  fingerprint without the drawing's state, the 120 s stuck refusal (ours is 60 s), unadjusted volume surfaces, sheets
  from frames, the drafting, solid and building tools.

### KevinGriffin-new/civil3d-mcp - done 2026-12-10

- <https://github.com/KevinGriffin-new/civil3d-mcp>, MIT ("Copyright (c) 2026 Kevin Griffin"), reviewed at commit
  ee18777 (2026-07-08, Civil 3D 2026). Nothing was copied. Python MCP server, 55 tools, over unauthenticated localhost
  HTTP to a one-file C# bridge: COGO points, lines by bearing, styles, surfaces and volumes, parcels, and a large
  survey-database part through COM, with its own FBK parser.
- **Fixed in ours:** `setup_add` takes the instrument height and the backsight circle reading (without the height,
  elevations from vertical angles left it out); `contour_interval_set` says it changed the style and lists the other
  surfaces using it; new `volume_to_elevation` (cut and fill against a flat elevation through Civil 3D's bounded
  volumes, with no temporary surface; theirs builds and erases one).
- **Not taken:** the text a blocking dialog shows, in the busy message.
- **Not better:** their FBK parser (Import Survey Data does the whole format), the AI clicking dialogs, raw command
  strings and LISP, free point edits, hot reload, style creation.

### hmertkaramann/aec-pilot-mcp - done 2026-12-10 (proprietary: ideas only)

- <https://github.com/hmertkaramann/aec-pilot-mcp>, **proprietary** ("All rights reserved"; viewing only), so ideas
  only, written fresh. Reviewed at commit cfde627 (2026-11-28). Not server source: the public overview of a commercial
  product (closed bridge and add-ins for nine Autodesk apps); the repository holds READMEs, client configs, a launcher
  and one "work safely in a live model" skill.
- **Fixed in ours:** when nothing in Civil 3D answers, the failure note tells the AI to ask the user to open Civil 3D
  and turn the AI connection on, not to retry (it said trying again "once Civil 3D is free" can work).
- **Not taken:** skill lines on units and rounding in what is told to the user.
- **Not better:** one config entry per app copy (our numbered sessions), an on/off for the code tool (our AI Permissions
  levels), safety by skill text only (our approvals and verification), usage statistics sent to the vendor.

### lianzheduohuanxi/acad-mcp-loop - done 2026-12-10

- <https://github.com/lianzheduohuanxi/acad-mcp-loop>, MIT ("Copyright (c) 2026 cad-loop contributors"), reviewed at
  commit 5b5cea3 (2026-09-27, AutoCAD / Plant 3D 2019-2024). Nothing was copied. A developer tool that builds an
  add-in, reloads it into the running AutoCAD, runs one whitelisted test command and grades its logs in one call.
- **Fixed in ours:** `sheet_view_create` without a centre put the viewport at paper 0,0, the corner of the printable
  area (three quarters of it didn't plot); it now goes in the middle of the sheet (the layout's limits) and the answer
  warns when a viewport runs off the sheet; civil3d_health gives the loaded plugin DLL's SHA-256 (`pluginFile`), and
  the four live tests stop when it isn't the build of this source (scripts/live-plugin-guard.mjs).
- **Not taken:** the plugin frame where an internal error was thrown, in the error message (the log has it).
- **Not better:** hot reload of the add-in, the iteration ledger, Esc injection and dialog auto-clicking (including
  "Always Load" on security dialogs), launching AutoCAD, Plant 3D tools.

### antonhofstader/Civil3D-mcp-python-COM - done 2026-12-10

- <https://github.com/antonhofstader/Civil3D-mcp-python-COM>, MIT ("Copyright (c) 2026 Fabian Anton Muñoz"), reviewed
  at commit af872ce (2026-04-08, Civil 3D 2023-2026). Nothing was copied. A small research Python server, 19 tools,
  driving Civil 3D from outside through COM, with no approvals, undo grouping or busy handling.
- **Fixed in ours:** new surface `definition_get`: what a surface is built from (point groups, breaklines, boundaries,
  files, edits) in order.
- **Not better:** COM from outside the process (no permissions, no idle wait, slow, not on 2027), writes without a
  transaction or undo mark, COGO points made and deleted without asking, its read tools.
### DaniGhosy/civil3d-mcp-civil3d-mcp - done 2026-12-10

- <https://github.com/DaniGhosy/civil3d-mcp-civil3d-mcp>, MIT ("Copyright (c) 2025 lisiting01"; package.json says
  ISC), reviewed at commit 10b1900 (2026-10-04, Civil 3D 2025-2026). Nothing was copied. A descendant of
  Sacred-G/Civil3D-mcp (our own starting point) that adds a bulk pressure network import from a JSON file, a Toolspace
  settings reader/writer, view frame and match line reads, and plan-reading tools.
- **Fixed in ours:** pressure pipe cover was read from names Civil 3D 2027 doesn't have, so it was always null; it now
  reads MinimumCover / MaximumCover (`minimumCover`, `maximumCover`; `coverDepth` is the least). New
  `build_pressure_network`: a network and all its pipes in one call, every row checked first, one transaction (theirs
  commits partial results).
- **Taken since:** a view frame read with station ranges and gaps (`view_frames_list`); joining pipes at shared points in
  the builder.
- **Not better:** their pressure code (our older base, before our fixes), partial commits with an error file, sheet
  sets by reflection, the settings writer, an environment switch that turns approvals off, the OCR tools.

### xuantinhnbs-rgb/civil3d-mcp - done 2026-12-10

- <https://github.com/xuantinhnbs-rgb/civil3d-mcp>, MIT ("Copyright (c) 2026 Xuân Tình"), reviewed at commit ca2f6a3
  (2026-09-19, Civil 3D 2026). Nothing was copied. Python MCP server, 58 tools, driving Civil 3D from outside through
  COM for as-built research with CSV / Markdown reports.
- **Fixed in ours:** `deviation_check` compares two surfaces on a grid over where both are (`gridSpacing`, `inset`,
  `boundary`; points off either surface are left out and counted; DeviationMath.Grid, harness-tested); new
  civil3d_profile `compare`: an as-built profile against the design, station by station, with the same statistics.
- **Taken since:** structural-layer quantities from the corridor's own shapes (`shape_quantities`), the 95th percentile;
  2026-12-31: check shots read from a file and several tolerances at once in `deviation_check`.
- **Not better:** COM from outside the process, retrying a whole tool (writes included) after a busy error, a confirm
  flag instead of approvals, launching Civil 3D, CSV written to any path.
### ADN-DevTech/acad-api-skill - done 2026-12-10

- <https://github.com/ADN-DevTech/acad-api-skill>, MIT ("Copyright (c) 2026 ADN-DevTech"), reviewed at commit d7543f9
  (2026-10-31). Not an MCP server: Autodesk developer support's skills for building AutoCAD, Civil 3D and Plant 3D
  .NET 10 plugins. Our plugin matches its guidance point by point (threading, document lock, csproj, bundle,
  deps.json, assembly attributes, 2027 plot calls).
- **Fixed in ours:** data shortcut references gave an empty source drawing and every object "not published" (property
  names 2027 doesn't have); the source now comes from `GetReferenceInfo().SourceDrawing`, published from the
  project's list; the surface list's `sourcePath` likewise.
- **Taken since:** a developer script checking the plugin's late-bound property names against the 2027 DLLs
  (`npm run check:late-bound`); compiling the plugin in CI from Autodesk's NuGet packages (`Civil3DFromNuGet`,
  2026-12-31; it found three calls that plain 2027 without updates doesn't have). **Not taken yet:** drafted general API
  lessons for the skills library (the user approves each lesson).

### Ligorote72/civil3d-mcp - done 2026-12-10

- <https://github.com/Ligorote72/civil3d-mcp>, MIT ("Copyright (c) 2026 AgentesDev"), reviewed at commit cd5ed66
  (2026-12-03). Nothing was copied. Python server, 64 tools, over unauthenticated HTTP to a thin plugin; writes
  outside command context, no undo grouping or approvals; a LiDAR DEM / contour / control-point check.
- **Fixed in ours:** `extract_contours` drew every major contour twice and counted both.
- **Taken since:** the slope at a point; a 95 % accuracy figure (1.96 x RMSE) in `deviation_check`.
- **Not better:** one build per Civil 3D version, its HTTP listener starting by itself, writes without approvals.

### hellojessieluo-svg/civil3dfactory - done 2026-12-10

- <https://github.com/hellojessieluo-svg/civil3dfactory>, Apache-2.0 (no NOTICE), reviewed at commit 71e142c
  (2026-11-14). Nothing was copied. Not an MCP server: task JSON run through a C# engine in accoreconsole, about 200
  corridor, sample line, QTO, view and style operations, and exe tools for title blocks and batch plotting.
- **Fixed in ours:** yes/no parameters of stock subassemblies (`ParamsBool`) were never listed or set.
- **Taken since:** Compute Materials (`compute_materials`); a check for a corridor that is built but empty; which sources
  a sample line group samples (`includeSources`, 2026-12-31).
- **Not better:** the headless accoreconsole runtime, its plotting.

### datatodecisions2026/civil3d-mcp - done 2026-12-10 (no license: ideas only)

- <https://github.com/datatodecisions2026/civil3d-mcp>, no license, so ideas only. Reviewed at commit 71bc7b9
  (2026-11-05). A Node server over HTTP with a token to a .NET 10 plugin that reloads its tools DLL; 15 tools, almost
  all reads; a web viewer for cut/fill and mass curves.
- **Taken since:** a read-only corridor design section at a station (`section_at`); 2026-12-31: earthwork against a
  corridor code with no corridor surface (`earthwork_by_code`), a volume clipped to a station range (`StationStrip.cs`).
- **Not better:** its threading, hot reload, the plan view as raw vertices, the web pages, a COGO point made without
  asking.

### Five smaller Civil 3D projects - done 2026-12-10

- rafaelcruzmartins/mcp-civil3d-2027 (no license; a thin in-process server with no approvals),
  andyluu98/vn-civil3d-mcp (MIT; COM from outside, never run against Civil 3D per its README),
  ajayabnave-ctrl/AJ_Civil_3D_MCP_AI (MIT; a copy of Sacred-G 1.2.1 plus an AutoCAD 2024 add-in),
  beka-tchigladze/Civil3D-AI-CoPilot (no license; a proof of concept whose "clear model" erases every alignment and
  corridor), hebackus/c3d-api-plugin (no license; Civil 3D API reference skills for plugin writers). None is better
  than ours for driving a live drawing; nothing was copied.
- **Taken since:** `volume_by_region` from Civil 3D's own bounded volumes (a temporary volume surface) instead of sampled
  cells; child label styles found by name. Civil 3D 2027 also installs Autodesk's own "AutoCAD MCP Server" bundle: plain
  AutoCAD, not Civil 3D objects; the README says how the two sit side by side.
### Andy-rba30/civil3d-mcp - done 2026-12-10 (no license: ideas only)

- <https://github.com/Andy-rba30/civil3d-mcp>, no license (no LICENSE file), so ideas only, written fresh. Reviewed at
  commit d8a9b97 (2026-12-08, Civil 3D 2027, 501 commits). A .NET 10 plugin with an HTTP listener (a token file made
  at each start) and a Python bridge; 79 tools in Spanish for road design: PI tables, superelevation, roadway edges,
  intersections, corridors, assemblies and .pkt files, volumes, LandXML, Peruvian DG-2018 code checks. Every write is
  read back and compared.
- **Checked live, not a problem for us:** their 2027 test notes (Restauraciones.cs) say UNDO and Ctrl+Z don't take
  back `BaselineRegion.SetTargets`. Ours does: `target_mapping_set` (one write, rebuilt inside it), then the AI's undo,
  put the target back and left the corridor up to date (2026-12-10).
- **Built 2026-12-10 (ideas only, written fresh):** curb returns as connected alignments
  (`civil3d_alignment create_curb_return`, `Alignment.CreateConnectedAlignment`); LandXML export of alignments and
  profiles, read back (`export_landxml`); a refusal in `civil3d_execute` of code that writes to an object opened for
  read without `UpgradeOpen` (ScriptSymbolCheck); a PI table (`pi_table`, spiral groups and angle points worked out
  from the geometry); `target_mapping_set` returns the targets it replaced.
- **Already ours:** reading style ids from write-only redeclarations (`Civil3DCompatibility.ReadableProperty`), the
  unsigned `AddWidening` distance, sample line names prefixed with the group's name, empty superelevation curves not
  counted as designed (`hasSuperelevation`).
- **Not better:** HTTP with a token file, a code tool that is off by default, a recipe store in the bridge, and
  geometry optimisation and orthophoto comparison bound to one national code.

### solomonkalema/civil3d-vehicle-tracking-mcp - done 2026-12-10 (no license: ideas only)

- <https://github.com/solomonkalema/civil3d-vehicle-tracking-mcp>, no license, so ideas only. Reviewed at commit
  084b557 (2026-11-14, Civil 3D 2027 Metric + Vehicle Tracking 2027). A Python server driving Civil 3D from outside
  through COM, LISP and window automation: swept paths, kerb returns, sight splays, road drafting and PDF sheet checks.
- **Built 2026-12-10 (ideas only, written fresh):** a read-only clearance check (`civil3d_qc clearance_check`): the
  least plan distance from objects on path layers (default `ATR*`) to obstacle layers, blocks and custom objects
  measured through their exploded linework. **Not taken:** checks of a published PDF.
- **Not better:** the AI clicking dialogs and typing picks into DRIVEFOLLOW, launching and quitting Civil 3D, COPY +
  EXPLODE to read paths, its own swept-path kinematics.

### hjlrosales/Civil3D_MCP - done 2026-12-10

- <https://github.com/hjlrosales/Civil3D_MCP>, MIT, reviewed at commit bf2ff6e (2026-08-09, Civil 3D 2025). Nothing was
  copied. A TypeScript server and a .NET 8 bridge over a named pipe limited to the current user. Read tools, pipe
  edits and eight report workflows (drawing health, design validation, quantities, cut/fill, LandXML).
- **Not better:** its health and validation rules (duplicate names, missing descriptions, unused alignment or corridor
  styles; our QC and readiness audits go further), the named pipe (our loopback port has session keys and an optional
  password), its report scaffolding.

### SantosSjba/mcp-to-c3d - done 2026-12-10

- <https://github.com/SantosSjba/mcp-to-c3d>, MIT, reviewed at commit 6a77cfb (2026-06-24, Civil 3D 2025). Nothing was
  copied. Same family as nezolder/civil3d-mcp-roslyn (same file names): 10 meta-tools over Roslyn code, 25 skill
  templates.
- **Not better:** sessions that keep a transaction and the document lock open between requests with no expiry, a
  regex detector of destructive code with `confirmed: true`, three sandbox modes, and the skill templates.

### Seven smaller ones - done 2026-12-10

- 7pka111223-jpg/C3D (Apache-2.0; an older copy of hellojessieluo-svg/civil3dfactory, same author, 228 of its 267
  files identical), kmezacivil-byte/civil3d-mcp (no license; 3 tools, one commit), lpochettino-gis/CIVIL3D-MCP (no
  license; 10 COM tools, raw Python execution), Aaradhya-Dev-Tamrakar/autocad-mcp (no license; 5 COM tools, a port
  registry), zymorel/autocad-mcp-community (the README says MIT but there's no LICENSE file, so ideas only; 80 COM
  tools; its "parcels" are plain polylines, with an approximate setback offset and area split),
  peakoshi/civil3d-ai-starter (MIT; not a server: a kit for writing your own commands with Claude, with a loader that
  registers them through `Utils.AddCommand` and reloads on MYRELOAD), phamduybill2005-creator/CH-M-I-M-AGENT (MIT;
  NLSkillBench, an agent benchmark that grades the application's state after the run, with hard gates for claimed
  success the state contradicts and for deletes without confirmation, and a "live-inert" negative control; Civil 3D is
  one simulated case). None is better than ours for driving a live drawing; nothing was copied.
- **Built 2026-12-10:** a small AI test set in the NLSkillBench style (`tests/evals/cases.json`, `npm run eval:ai`):
  graded on the drawing's state, a hard failure for claimed success the state contradicts, and a control run on the
  untouched drawing where every state check must fail.
- **Not better:** COM from outside the process, raw commands and LISP, hot reload.

### mohdyus1990-source/autocad-mcp - done 2026-12-10

- <https://github.com/mohdyus1990-source/autocad-mcp>, MIT ("Copyright (c) 2026 Mohd Yusuf"), reviewed at commit
  0eaad1b (2026-12-08, tested on AutoCAD 2021). Nothing was copied. One Python file (about 50 KB) driving plain AutoCAD
  from outside through COM, plus a LISP file of user-only commands (MCPALLOW, MCPPAUSE, MCPPRIVATE, MCPSTATUS) and a
  ribbon. About 20 tools: reads, dry runs, and fixed drafting step types (no raw commands, no LISP). Every write waits for
  a Windows message box in AutoCAD (No is the default) that the AI can't answer; `preview_and_approve` draws the
  change, shows erased objects in red, zooms to it and asks Keep or Undo.
- **Taken 2026-12-31,** as the ribbon's AI Limits: "Ask me first", a window in Civil 3D before every AI write
  (`ChangeConsent.cs`), since our approval token is requested by the AI itself; "Hide text and pictures"
  (`HiddenText.cs`); "Only this drawing". **Not taken:** a Keep / Undo window after each change (asking before does it).
- **Not better:** COM from outside the process, session expiry and idle timeout, flag files as switches, a backup
  copy before every write (ours is `backup: true` on request), checking layer and extents of each object again before
  applying (our approval fingerprint counts the user's edits), its drafting step types.

### woodystory/cad-mcp-for-autocad - done 2026-12-10

- <https://github.com/woodystory/cad-mcp-for-autocad>, Apache-2.0 (no NOTICE), reviewed at commit 6376e01 (2026-12-10,
  v1.0.1, AutoCAD 2025-2027). Nothing was copied. C# MCP server (.NET 8) over a named pipe to a bridge inside
  AutoCAD, 56 tools of plain AutoCAD, 187 tests.
- **Not better:** its pipe (no ACL and no token in PipeTransportServer.cs; ours has session keys and an optional
  password), target binding and the JOB_TIMEOUT / EXECUTION_TIMEOUT split (our `outcome` and the active-drawing check
  in CivilExecution), a read-only policy flag (our AI Permissions), "per-handle rollback" (BatchExecutor.cs only
  points the AI to UNDO; nothing reads the stored handles), its bootstrap (BridgeTrust.cs adds the whole
  ApplicationPlugins folder and its subfolders to TRUSTEDPATHS in every profile, which lets any DLL there load).

### capskov/cad-agent-foundation - done 2026-12-10

- <https://github.com/capskov/cad-agent-foundation>, Apache-2.0 (its own additions and a modified copy of
  bimwright/dwg-mcp, kept under Apache-2.0 with notices; earlier material MIT), reviewed at commit 50b4de7
  (2026-12-09, 1.2.0-beta.3, AutoCAD 2026). Nothing was copied. A Python CLI and MCP layer over a pinned
  bimwright/dwg-mcp host (reviewed above): working copies instead of the source drawing, requests stored before they
  are sent and looked up after an unclear answer, fresh object digests before edits, save checked on disk.
- **Not better:** working copies of every drawing, digests on every edit (our approval fingerprint counts the user's
  edits), its request journal and fences (our `outcome` and `finishedAfterCallerLeft`), save_copy only from a saved
  drawing (ours copies what is open, as asked), a self-signed certificate for its own DLLs.

### meococ/765T-Forge - done 2026-12-10

- <https://github.com/meococ/765T-Forge>, MIT ("Copyright (c) 2026 765T"), reviewed at commit 2784d08 (2026-12-09,
  AutoCAD 2021-2026). Code may be reused with that copyright line and the MIT notice; nothing was copied. C# MCP
  server over a named pipe (current-user ACL plus a shared token) to a plugin; 125 typed tools for issue sets
  (inspect, fix, preflight, publish, verify), about 19 shown by default.
- **Checking an undo after it ran** and PROXYNOTICE are taken since; MCP elicitation isn't (the ribbon's "Ask me first"
  asks in Civil 3D, whatever the chat app supports). What they had: checking an undo after it ran (Forge.Shared/UndoVerifier.cs: the AI's step records the handles it
  added, erased and changed and the system variables it touched; after U the added ones must be gone, the erased ones
  back and the variables as before, else MREDO and the step is marked dirty; ours queues UNDO and answers before it
  runs); MCP elicitation for a confirmation the user answers in the chat app (ForgeToolRunner.cs,
  ForgeElicitationGate: only for overwrite / discard / bulk refusals, and without client support the refusal stands);
  ScopedSysvar.cs, PROXYNOTICE set to 0 and put back around loading another drawing, so the proxy dialog can't block
  the queue.
- **Not better:** a regex denylist for open commands (SafetyPolicy.cs: PURGE, ERASE ALL, OVERKILL, SAVEAS, QUIT; ours
  is AcadCommandGuard plus approvals and levels), a backup before every write, a JSONL audit of every call (our plugin
  log), headless accoreconsole runs, its toolsets, the publish and linework tools.
- **Found in ours by this review (confirmed):** `acad_command` doesn't refuse SAVEAS, WBLOCK, DXFOUT or EXPORT, so it
  can write files outside FileBoundary's roots (network shares too), and the `mass_save_as` skill tells the AI to do so
  for other folders. The C# scripts already refuse `Save`, `SaveAs`, `DxfOut` and `Wblock` for that reason.
  **Fixed 2026-12-10:** those commands now open the same Allow / Don't allow window as the points question first,
  showing the command and the path (FileWriteGate, ConsentWindow).

### Autodesk Product Help MCP Server - connected 2026-12-29

- <https://help.autodesk.com/view/ADSKMCP/ENU/?guid=ADSKMCP_ProductHelpMcp_autodesk_product_help_mcp_server_html>,
  Autodesk's own hosted server (no source; public, read-only, no sign-in), two tools: the product list and a search of
  the online help and support articles of 110+ products. Asked by the user to be added.
- **Built:** `civil3d_help action=search_online` asks it (`src/help/onlineHelp.ts`), with Civil 3D or AutoCAD as the
  product. Our local search stays first: it works offline and has the images and videos.

## Second look at ten of them - done 2026-12-29 (F1-F10 and N1-N12 built for v4.0.0)

Checked again for what is new since the reviews above. No code change: antonhofstader (af872ce), DaniGhosy (10b1900),
HorizunGroup (a43ebbe: README only, the community edition is frozen at 0.9.7). Sacred-G (9e437a3) and barbosaihan
(344ad15) have nothing we don't already build on. Read again: nezolder at cb27fd8 (131 commits since; measured on Civil
3D 2025.2.6), Jjo37/new-acad at 80d8b15 (v1.21 / Hank 1.0.1), arihov at 1206337 (v0.5.0), medmonie at 2d52856 (v0.33.0,
**noncommercial license: ideas only**). New: thanhvannguyendiy-tech/civil3d-mcp-server at 9615a56 (v1.2.0, MIT,
"Copyright (c) 2026 thanhvannguyendiy-tech", 36 tools, Civil 3D 2022-2024).

"Read" = the gap was confirmed in our code. "Live" = whether it happens on 2027 needs a test on a throwaway drawing.

**Wrong or risky in ours**

- **F1** Missing subassembly files (a .pkt on an unreachable drive): a rebuild drops those parts without an error and the
  corridor reads up to date. We never read `Subassembly.Status` before `Corridor.Rebuild()`. nezolder. Read; live.
- **F2** `size_network` judges velocity as flow over the full pipe area, so a steep, part-full pipe is upsized for
  nothing and its velocity reported too low. PipeMath already has the part-full math. arihov. Read.
- **F3** Undo that only changed existing objects answers `ok: true` though nothing was checked (UndoGuard.RunCheck);
  undoing a change to an existing TIN surface crashed 2025 or left the change in place. nezolder. Read; crash live.
- **F4** Profile view bands: `view_band_set` and `view_create` never set which profiles the bands show and report
  success; medmonie saw labels off and empty rows on 2027. medmonie, arihov. Read; symptom live.
- **F5** Script calls that ended Civil 3D and that we don't refuse: `Profile.IsEditable`, `Feature.IsEditableFeature`,
  `Point.IsHidden` on a subassembly opened for read, `QTOUtility.GenerateXMLReport`, looping over the triangles of an
  empty TIN (three of our skills loop without checking `Count`), display components of an assembly or intersection style
  opened for read. nezolder, medmonie. Read.
- **F6** The preview's walk over `GetAllObjects()` (ScriptChangeList.cs) leaves wrappers finalized on another thread;
  theirs led to crashes and unreadable corridors until `GC.SuppressFinalize` was called on each. nezolder. Read; live.
- **F7** `requireSaved` / `backup` treat a changed sheet viewport (DBMOD bit 8) as saved. nezolder. Read.
- **F8** Shape quantities at a station shared by two regions use one region's section for both; `section_at` gives
  offset-assembly points in the assembly's own system. nezolder. Read; live.
- **F9** A changed subassembly parameter answers without saying the corridors need a rebuild, and a rebuild in the same
  transaction built the old values. medmonie. Read; live.
- **F10** Smaller: `LockToStation` survives a preview; the superelevation maximum check passes an alignment never
  designed; a region added between others is accepted with an overlap up to 0.001; a moved 3D polyline target can be
  ignored by a rebuild. nezolder. Read; live.

**Worth offering**

- **N1** Pipes and structures drawn in the profile view, with labels (`Part.AddToProfileView`). arihov.
- **N2** Edit an existing corridor region: frequency, stations, at sample lines. medmonie, nezolder.
- **N3** Change a design profile's grade points in place (raise, move, replace). nezolder.
- **N4** "Not found" answers that name the closest matches; feature lines by handle when unnamed. new-acad.
- **N5** Point groups' full rules and the point list filtered by raw description, elevation or area (read only). thanhvan.
- **N6** Change a pipe's inverts or slope holding one end; maximum cover. arihov (its own math is half a diameter off).
- **N7** Many corridor regions from a table with one rebuild. new-acad.
- **N8** Corridor transitions (lane width or slope by station). arihov, nezolder.
- **N9** Find and replace text across a drawing, with a preview; missing-font check. new-acad.
- **N10** Surface build options (maximum triangle length). medmonie.
- **N11** Stakeout list; built edge against target check; breaklines from shots by code; section sheet helpers. nezolder.
- **N12** Import an assembly or .pkt; per-station corridor overrides; LandXML of surfaces and pipes. medmonie, new-acad.

N6 to N12 were built 2026-12-31 on the user's go-ahead (`PipeInvertCommands.cs`, `CorridorTransitionCommands.cs`,
`TextCommands.cs`, `SurfaceBuildCommands.cs`, `CorridorFieldCommands.cs`, `AssemblyCreationCommands.cs`); section sheets
(`SectionSheetCommands.cs`) and per-station corridor overrides (`CorridorOverrideCommands.cs`) followed the same day.
LandXML already wrote surfaces and gravity pipe networks.

**Not better, or not carried over:** holding garbage collection after every write (nezolder; F6 is the likelier cause),
corridor targets surviving an undo (ours were put back on 2027), thanhvan's dry run and unit guards, COGO points made
without asking (thanhvan), bulk COGO edits (medmonie), the fixed-shape typical-section generator (new-acad).
## Queue (found 2026-12-03 by GitHub search "civil 3d mcp", "civil3d mcp", "autocad mcp"; forks and empty repos skipped)

Civil 3D focused, in planned order. "Ideas only" = no license or one that doesn't allow reuse: re-implement ideas,
never copy code.

Found 2026-12-10 by a second search ("civil3d", "civil 3d", "c3d", "autocad" with mcp, claude, ai agent, llm,
copilot; names, descriptions, topics and READMEs). Every repository found then has been reviewed (the last, queue
items 18 and 19, on 2026-12-10).

Found 2026-12-10 by a third search, not yet reviewed (licenses as GitHub reports them, to be checked).
Searches: "civil3d mcp", "civil 3d mcp", "c3d mcp", "autocad mcp", "dwg mcp", "civil3d claude", "autocad claude",
"civil3d in:readme mcp" (sort=updated, first 50 each; "autocad mcp" had 373 hits, "autocad claude" 149, "dwg mcp" 95,
so older ones past the first 50 were not seen). Descriptions from description/README only; not reviewed.

Civil 3D, most promising first:

1. fcocarrascob/AutoDesk_MCP - Python stdio server driving Civil 3D 2025 from outside via COM; typed tools, sandboxed scripts, a registry of verified functions, API-doc search. License NOASSERTION. Pushed 2026-11-25. Maybe: COM-from-outside (judged not better before), but the verified-function registry and API-doc search may hold ideas.
2. CrisHoa/MCP-SUBBASEMBLY-For-Civil-3D - Python MCP for creating/editing/validating SAC subassemblies (.pkt). Proprietary ("All rights reserved"). Pushed 2026-11-27. Maybe: ideas only; touches our "AI-written SAC subassemblies" later item.
3. rnd-firstoption/C3dDevMCP - .NET MCP server + HTTP host add-in in Civil 3D with hot reload and an enforced add-in dev cycle for Claude Code. No license. Pushed 2026-09-16. Maybe: developer tool (like lianzheduohuanxi/peakoshi), ideas only.
4. Brianless/engineering-platform - C# MCP gateway + in-process plugin (.NET 4.8/8, Roslyn) for AutoCAD/Civil 3D/HintCAD/CASS/ZWCAD/GstarCAD, JTG D20 route solver. NOASSERTION. Pushed 2026-11-26. Maybe: large, Chinese road tooling; Roslyn + Civil 3D could overlap ours.
5. SantiBargas/civil3D-mcp-itza - copy of Sacred-G/Civil3D-mcp (our starting point), TS + plugin. MIT. Pushed 2026-12-03. Maybe: only if it adds much over Sacred-G (check the diff first).
6. orcosto-lab/civil3d2021-mcp - Python COM (pywin32), Civil 3D 2021. No license. Pushed 2026-10-08. No: COM from outside, small.
7. rsantiagojarah/MCP_Autocad2021 - local MCP + C# plugins for AutoCAD/Civil 3D 2021, 89 mostly drafting tools (linetypes, fonts, hatches). No license. Pushed 2026-11-11. No: plain drafting.
8. RAEN-DT/PyNetBridge - Python execution layer for many BIM apps incl. Civil 3D. MIT. Pushed 2026-12-03. No: generic multi-app.
9. Venkatchavan/OpenAEC-MCP - plan/approve/transaction MCP platform; only a synthetic adapter so far. Apache-2.0. Pushed 2026-09-02. No: no Civil 3D adapter yet.
10. 3mr10aa/Continuum - one MCP over Autodesk Design Automation (cloud, headless). NOASSERTION. Pushed 2026-12-10. No: not a live drawing.
11. WillSevedge/Nexus - named-pipe agents in Revit/AutoCAD/Civil 3D/Plant 3D + hub; MCP a later phase. No license. Pushed 2026-12-08. No: no MCP yet.
12. soravisAmn/Subassembly-WebViewer - localhost web app compiling subassembly .cs against a simulated Civil 3D 2027 API. No license. Pushed 2026-11-30. No: not MCP.
13. Hieusecond/kade-standalone - DLL-only Civil 3D/AutoCAD suite + skills + SAC MCP. No license. Pushed 2026-12-07. No: no source.
14. No (not servers / installers / other): gowtham-sivarajan/civkit (Apache-2.0, calc core), MAGtelligent/MAGAIConnector (installer), Muhammad-208/BIM-Hub (agent team), jhersgarciaguillen-bit/ia-mcp (Ollama web, early), Phucnguyentpbd/CivilHandbook (notes), dashy2004/CDCRD-Digital (building code), steve-trantn/Steve-AI-Connect (ADSCivil/ZWCAD), felipemotelewicz-prog/instalador-civil3d-ia (course installer), shtirlitsDva/UiMCP (research only), shtirlitsDva/DevReload (hot reload, MIT), RaulZapata360/MCP-CIVIL3D and civil3d-mcp-lab (no README, no license).
15. Skipped empty or release-only: chuchosanches207-hash/Civil3D-MCP, ng-tcce/mcp-civil-3d, sajadsarlak1361/Civil3D-MCP, projectsweboost/Civil-3D-MCP, kekero1004/Civil3D-and-Claude, engnatansilva-debug/civil3d-mcp-releases, Lashapor/gcon-civil3d-mcp-release, maozwe/mcp-msproject-release, maozwe/Aotocad-AI-releases, Altorrg/cadagent-mcp-showcase.

AutoCAD only, most promising first:

16. OrygnsCode/autocad-mcp - in-process server using each toolset's own API (Plant 3D 2027 first). NOASSERTION. Pushed 2026-12-09. Maybe: toolset approach.
17. PKU-l/cad-mcp - AutoCAD 2025 plugin bridge: structured reads incl. blocks/xrefs, PNG rendering, transactional batch, undo. MIT. Pushed 2026-11-19. Maybe.
18. SagingalievOmar/AcadMCP - .NET API plugin: draw/edit/tables/dims, commands, LISP, screenshots. MIT. Pushed 2026-11-26. Maybe.
19. MuhammadAbbasi/cadbridge-mcp - live DWG edits in AutoCAD 2021-2026 / CAD&PILLAR, no COM. MIT. Pushed 2026-11-26. Maybe.
20. erik-blasko/autocad-mcp - local stdio server + AutoCAD plugin: layers, blocks, layouts, PDF. No license. Pushed 2026-12-06. Maybe (ideas only).
21. dimitrovakulenko/cad-control-claude-plugin - Claude Code plugin driving live AutoCAD (query, edit, layouts, PDF). NOASSERTION. Pushed 2026-11-28. Maybe.
22. dvdobrovolskiy/AutoGAD - local MCP, changes the user approves, built-in chat; AutoCAD 2025/2026. AGPL-3.0. Pushed 2026-12-04. Maybe: ideas only (AGPL).
23. No: alephhq-tech/aleph-connector (Apache-2.0, download-first), moisesbritez92/autocad-mcp (Node + HTTP plugin + accoreconsole, no license), paulkotov/autocad-mcp-server (Node + WebSocket plugin, AutoCAD 2024, no license), dcc-mcp/dcc-mcp-autocad (COM/accoreconsole, MIT), goswinr/Caddis (F# in AutoCAD, MIT), Ximaz/autocad-mcp (offline Ollama, MIT), General-Soju/BimOnMcp, nmad25051997-cyber/autocad-mcp, truongbang/vn-autocad-claude and HuuPhucGL/HP-MCP-Autocad (appear derived from puran-water, LT file IPC), okanbskn/autocad-mac-mcp (Mac AutoLISP), kirpajeet12/autocad-mcp (ezdxf), 2ez4gcx/autocad-mcp, QianZe0628/tianzheng-ai-cad-workflow, luomufanye-cloud/draftseal, VMG-Emjan/cad-cizim-istasyonu, and DWG/DXF-file tools that don't drive AutoCAD.


Not on the list on purpose: Sacred-G/Civil3D-mcp and barbosaihan/civil3d-mcp (already merged into this repository),
forks, release-only or empty repositories, and CAD tools other than AutoCAD/Civil 3D.
