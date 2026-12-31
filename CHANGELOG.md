# Changelog

## v4.0.1 — 2026-12-31

Installation texts only; the tools are the same as in 4.0.0.

- The install guide and the installer's last message name both ribbon tabs: Civil 3D Extras comes with the same plugin as
  Civil 3D MCP, and nobody was told to look for it.

## v4.0.0 — 2026-12-31

The biggest update so far, which is why the number goes from 3.4.7 to 4.0.0: ways around limits of Civil 3D itself
(intersections, view frames, finished gradings, title blocks, cover on pressure pipes), and fixes and additions from a second look at other Civil 3D and AutoCAD servers and from our own list of ideas for Autodesk: things
Civil 3D itself can't do or only does by hand. New actions: `civil3d_plan_production` `plan_profile_sheet_create`,
`sheet_view_edit`, `layout_edit` and `sheet_points`, `civil3d_grading` `create`, `civil3d_survey` `network_check` and
`landxml_points`, `civil3d_drawing` `history` and `select`, `civil3d_pipe` `add_to_profile_view` and
`export_storm_sewers`, `civil3d_profile` `edit_pvis`, `civil3d_corridor` `region_edit`, `civil3d_surface` `swap_edges`, `check_edge_swaps`, `edit_boundary` and `update_boundaries`,
`civil3d_superelevation` `calculate`, and those for pipe inverts, finding and replacing text, fonts, block attributes, corridor
transitions, stakeout, surface build options and assemblies from files (under **New**); working for the first time: `civil3d_parcel` `lot_line_adjust`, `civil3d_pipe`
`validate_pressure_network` and `connect_pressure_networks`, `civil3d_project` `data_shortcut_promote`. The plugin changed
too, so install both parts.

**Fixed**

- **The screen no longer goes blank after the AI makes a pipe network.** A network that is still empty has no place yet, and
  the view was zoomed out to it; it stayed there, and pictures of the view came out empty. Such objects are now skipped,
  and a view that is already lost comes back with the next change.
- `add_points` says why Civil 3D left out points: two at one spot, or a lone point far off the edge.
- **A corridor rebuild no longer drops parts without a word.** When Civil 3D can't find a subassembly's .pkt file (a drive
  that isn't connected), a rebuild leaves that part out and reports nothing. Every action that rebuilds a corridor now
  checks first and refuses, naming the files; `allowMissingSubassemblyFiles=true` goes on anyway. Corridor reads list
  them as `missingSubassemblyFiles`.
- **`size_network` sizes for flow, not for velocity.** It judged velocity as flow over the full pipe, so a steep, part-full
  pipe was upsized for nothing. It now takes the smallest part that carries the flow, reports the depth, the percent of
  capacity and the velocity the water really runs at, and warns (`velocityWarning`) outside the wanted range.
  `maxDepthRatio` keeps the flow below a depth, e.g. 0.8 for 80 % full. **Recommended sizes can differ from before.**
- **An undo that couldn't be checked says so.** When the AI's change only touched objects that were already there, the
  check answered ok; it now answers "not checked". Undoing a change to a surface that was already there asks first
  (`undoSurfaceEdits`): Civil 3D's own undo of one closed Civil 3D 2025 or left the change in place.
- **Profile view bands show their profiles.** A band set applied through the API showed the alignment's first profile as
  both the ground and the design, and lost its labels when applied a second time. `view_create` and `view_band_set` now
  set the ground and design profile, keep the labels on where the band set has them, and list the bands;
  `bandGroundProfile` and `bandDesignProfile` name the profiles when the alignment has several, and the answer says when
  it couldn't tell which one.
- **Scripts that would close Civil 3D are refused**, with what to use instead: `IsEditable` and `IsEditableFeature`,
  `IsHidden` of a subassembly's points opened for read, `QTOUtility.GenerateXMLReport`, `GetAllObjects`, and a loop over a
  TIN surface's triangles that doesn't check `Triangles.Count` first. **A saved script with such a loop needs that check
  added**; the three built-in skills that had one are fixed.
- **Deleted sheets no longer come back.** When the AI tried a sheet delete as a preview first, taking it back left each
  tab without its sheet; the real delete then removed only the tabs, and the drawing reopened with the old sheets as
  Layout1, Layout2 and so on. Scripts can't delete layouts any more; the AI uses AutoCAD's own layout command, which
  removes both. **A saved script that calls `DeleteLayout` needs changing.**
- **A change on a sheet counts as unsaved.** `requireSaved` and the backup took a drawing for saved when only a sheet's
  viewport had changed.
- **Corridor quantities at a region boundary** use each region's own section, and `section_at` says when a station is
  shared and places an offset assembly's points where they are.
- **A changed subassembly parameter names the corridors to rebuild.**
- **A ground profile that comes out empty says so.** Where the surface isn't under the alignment, `create_from_surface`
  answered "created" for a profile without heights; it now warns, and `automate_profile_view` passes the warning on.
- **Section views keep the offsets and the place asked for.** `civil3d_section` `view_create` ignored `leftOffset` and
  `rightOffset`: the views took the sample lines' full width. `SetSectionSources` and the two built-in skills that make
  section views set a view's offset range after its place, which moved it sideways when the range differed from the
  sample line's width. **A saved script that copies a section view's offsets needs `Location` set last too.**
- **A surface that is also in an attached xref is sampled once.** Naming a surface in `create_sample_lines` or
  `SetSectionSources` sampled the xref's surface of the same name too, so sections had its line twice. The drawing's own
  surface is used now; an xref's is used when the drawing has none by that name.
- **`SetSectionSources` no longer damages a sample line group when a script is taken back.** Calling it twice for one
  group, or after making new lines in it, and then a preview or an error left lines renamed "(1)" and erased lines still
  listed, so `list_sample_lines` failed. That order is now refused before anything changes, and the message says what to
  do: name every surface in one call or, for a style per surface, pass `rebuildExistingLines: false` in all but the last.
- **New pipe, structure and profile station labels go on the drawing's label layers** instead of the current layer.
- **Detention outlets are sized to the right head.** The head on an orifice was measured from the bottom of the opening
  instead of its center, so `civil3d_detention` made the opening too small and showed too much flow in the stage-storage
  table. The diameter and its head are now worked out together, and when no single opening under the water passes the
  flow the answer says so. **Orifice sizes and discharges differ from before; check any you used.**
- **Answers say when a number isn't the whole story.** A design speed past the end of AASHTO's K or passing distance table
  used the table's last row without a word; the answer now says so. A catchment or watershed that runs past the search
  distance was cut off in silence, and the runoff with it; it now says the area is probably too small and what to raise.
  Decision sight distance is marked as a rough stand-in.
- **Read only covers sheet sets too.** The AI could still create a sheet set file or add a sheet to one with AI
  Permissions on Read only.
- **The session you choose is a window, not a number.** When the chosen Civil 3D window closed and another one took its
  number, calls went on in the other window. Now they are refused, and the AI asks which one to use. After restarting a
  Civil 3D you had chosen, choose it again.
- **Labels no longer go on the wrong object when a name repeats.** `label_add` and `label_list` took the first profile,
  pipe or structure with the name. They now list where each one is and ask; `objectHandle` says which.
- **Scripts can no longer open the Duplicate Point Number window**, which held up everything until someone answered it.
  `CogoPoints.SetPointNumber` and `ImportPoints` are refused in a script: set the point's own `PointNumber` (a plain error
  when the number is taken) and bring files in with `civil3d_point import_file`.
- **An undo after undoing a lot takes back the right change.** Civil 3D adds an empty undo step of its own after a lot or lot
  line is undone, so the next undo took back nothing.
- **A save under a new name no longer warns about unsaved changes.** Civil 3D leaves its own mark on after one, though the
  file has everything; publishing right after such a save warned too.
- **A PDF that comes out short says why** when a layout has no printer or paper in its Page Setup: AutoCAD leaves it out
  without a word.
- **Adding points or a breakline no longer replaces the surface's own description.** A breakline's description goes on the
  breakline; added points have none in Civil 3D, and the answer says so.
- **Four built-in skills that measure labels no longer leave hidden blocks in the drawing** (about four per label measured),
  and they no longer miss labels on locked layers: those are kept clear of but never moved. **A saved script that explodes labels to measure them needs the same
  change:** explode inside a transaction that is rolled back.
- **Civil 3D's window no longer flashes** when the AI runs a command that opens one and has its button pressed
  (`acad_command` with `dialog`): the window is answered before it is drawn. If that ever fails, it is shown as usual.
- **A lot line can be slid to an area.** `civil3d_parcel` `lot_line_adjust` always refused. It now slides the straight line
  two lots share, staying parallel, until the lot has the area asked for; the other lot gives or takes the difference.
  Civil 3D's own area is checked, and when the lot can't get there nothing changes and the answer says how far it could go.
  When two lot lines lie exactly on each other (lots drawn separately), one is deleted, and the answer says so.
- **A sheet set over several drawings exports to one PDF.** `sheet_set_export` refused a set with sheets in other drawings.
  Each sheet is now plotted from its own drawing's saved file, and none of them has to be open. It warns about an open
  drawing with changes that aren't saved.
- **The pressure network check works.** `validate_pressure_network` always refused. It lists pipe ends joined to nothing,
  ends that meet but aren't joined and, with `minCoverDepth` or `maxCoverDepth`, pipes outside those limits. It says what
  it didn't check, and never that a network is "valid".
- **Tools that could only refuse are no longer listed:** superelevation `set` (`calculate` does it now) and
  `plan_profile_sheet_update_alignment` (`view_frames_create` with `replaceGroup` does it now).
- **"Create a corridor" creates one.** `civil3d_orchestrate` answered with advice on what a corridor needs. It now asks for
  what is missing and creates it; "what do I need for a corridor" still gives the advice.
- **Newer packages**, one of them with a security fix (a build tool; it was never part of the release).
- **Smaller corridor fixes:** a new region takes its neighbour's exact boundary when it is within 0.001; `rebuild` has
  `rereadTargets` for a 3D polyline target that was moved; the superelevation check refuses an alignment whose
  superelevation was never designed, and `get` no longer says a road without curves has some; a script that sets a sample line's `LockToStation` is refused in a preview, where it
  couldn't be taken back.
- **An AutoCAD command that doesn't exist is no longer a success.** `acad_command` now fails with "Unknown command", and says
  when leftover answers were run as commands.
- **Starting a background job answers with its job id again.** `civil3d_job` `start` (sheet PDFs, DEM import, QC report) started
  the job but gave back an answer the AI couldn't use, since 3.4.4.
- **New sample lines count only sections that show something.** `create_sample_lines` counted a section as having points
  (`sectionsWithPoints`) even where its surface has no data.
- **Superelevation `set_station` gives a station to its own curve.** One ahead of a second curve went to the curve before it,
  so `design_check` couldn't match them. `design_check` no longer fails lengths taken from AASHTO's own tables, which are
  rounded to the whole foot or metre.
- **The number of gradings.** The plain area inside every closed feature line of a site was counted as a grading too.
- **Putting a label's own text back works.** `label_set_text` with `clear` always failed, because Civil 3D refuses a blank text.
- **A resized pressure pipe keeps its ends.** Civil 3D left both at 0,0,0, so `validate_pressure_network` gave open ends there.
- **Referencing by a drawing's path, with no shortcut project current,** names the action that takes a project folder. It asked for an input this one doesn't have.
- **Undoing an AI change that brought in blocks or a sheet** was reported as not taking everything back when it had.
- **An AutoCAD command that stopped with an error was said to be rolled back.** What it had done before stays in the
  drawing, and the answer now says so.
- **A sheet opened by the AI for the first time no longer looks empty.** AutoCAD kept the model's view for it, so the
  sheet was a speck far off the screen. It is now zoomed to the sheet; a view you left yourself isn't touched.
- `civil3d_qc` standards fixes with `dryRun` no longer open the drawing for writing.
- On Civil 3D 2027 without its updates, reading a catchment's flow path or curve number failed; it now reads what that
  version has, and setting a curve number says the update is needed.
- `civil3d_hydrology` `open_storm_sanitary_analysis` opened no window: it stopped at the command line's "Select a pipe
  network" and answered as if it were done. It now opens the window with the networks and waits until you close it.

**Changed**

- **Civil 3D's event window (Panorama) no longer pops up during an AI change.** The warnings Civil 3D logs come back to the AI
  as `civil3dWarnings`, for it to tell you, and stay in the Event Viewer; when the change fails, they are in the error
  message. A window you have open or docked stays as it is, and its new warnings reach the AI too.
  When another drawing comes to the front first, the AI is told so, and the window opens once you go back.
- **Help searches ask Autodesk's online help first.** `civil3d_help` `search` uses the help installed on the computer only
  when the online help can't answer, and says why. `search_installed` stays on the computer; so does everything when
  **Search Autodesk's online help** is off.
- **AutoCAD commands say how they went.** `acad_command` answers which commands ended, were cancelled or failed, and what
  they printed. File windows stay shut while it runs. With `cancelIfWaiting=true` a command that is still asking when the
  answers run out gets an Esc, instead of holding up Civil 3D until you press it; so does one that fails at a prompt.
- **`command_line` says a command is active while it waits at a prompt.** It said no.
- **No silent renames.** When a name is taken, Civil 3D gives the new object another one ("EG (1)") without a word. The
  tools that create alignments, profiles, profile views, sample line groups and feature lines now refuse instead and leave
  nothing behind; data references and scripts warn. A data reference also warns when the drawing then has two
  surfaces of one name, which Civil 3D allows.
- **Errors from Civil 3D name the call that was refused.**
- **The Storm Sewers and network analysis windows answer `closed`, not `completed`.** Civil 3D reports the same thing whether
  the user went through with it or pressed Esc.
- **Overrides where two regions meet.** Civil 3D has one section there for both regions, made by the first one's assembly.
  `overrides_set` changed that section when asked for the second region's; it now says whose section it is and names
  the second region's nearest own station.
- **An unknown command's message points to the full name.** Project Explorer's commands run only with `Aecc` in front
  (`AeccRunProjectExplorerActions`), not under the short name in Autodesk's help.
- **The Docker files are gone.** Nobody had run the server that way with Civil 3D, and a container can't reach the plugin.
- **Requests that end up changing nothing no longer leave a step that undo has to go through** (superelevation without
  curves, an unchanged corridor region, a standards check without a change).
- **A corridor rebuild says how long the last one took**, since Civil 3D gives no progress.
- **Survey answers say that the data is on disk**, where Undo doesn't reach, and that GPS vectors can't be read.

**New**

- **AI Limits on the ribbon**, three switches of your own, all off by default and enforced inside the plugin:
  - **Ask me first**: Civil 3D shows what the AI wants to change and waits for your Allow. No answer in 50 s counts as no,
    and Allow only works after a second, so a quick click can't approve the next question.
  - **Only this drawing**: the AI may change one drawing and only read the others.
  - **Hide text and pictures**: no pictures of the view and no words out of texts, labels and block attributes; C# and
    AutoCAD commands, which could read them, are refused.
- **Ways around limits of Civil 3D itself:**
  - **Pressure pipe at a set cover.** `civil3d_pipe` `add_pressure_run` lays a pipe run along points or a polyline at the cover
    you name below the reference surface; `set_pressure_cover` moves runs already there to another cover and has them follow
    the ground. Every pipe's cover is read back, with a warning where uneven ground leaves less.
  - **Change a grading already made.** `civil3d_grading` `list` finds the gradings, `create` with `replaceHandle` makes a new
    one in place of an old one in one undo step (the old one is put back when the new one fails), `delete` takes one away.
  - **Swap a title block.** `civil3d_plan_production` `sheet_set_title_block` puts another block of the drawing, or of a .dwg
    or .dwt, in the place of the title block on any number of layouts. Attributes with the same tag keep their words and
    fields; words with no place in the new one are listed.
  - **Both sides of a joint between road regions.** `civil3d_corridor` `overrides_set` takes `nextToJoint` with a
    `regionIndex`: the change goes on a section just inside that region, added when there is none.
  - **Make an intersection.** `civil3d_intersection` `create` makes one where two roads cross or meet in a T: edges, curb
    returns, their profiles and a corridor. Civil 3D has no other way in than its wizard, so the AI fills that in out of
    sight. Civil 3D bends the side road's design profile to meet the main road; the answer shows it before and after.
  - **Make view frames, or move them to another alignment.** `civil3d_plan_production` `view_frames_create` does it the same
    way; `replaceGroup` takes the old frames away and makes new ones on the alignment you name, in one undo step.
  - **Whether you finished or pressed Esc.** After the Storm Sewers import and network analysis windows close, the answer
    says whether anything in the drawing changed, and what.
- `civil3d_drawing` `attach_image` puts an aerial or scan where its world file says; `show_findings` opens a window with a
  list you click through, zooming to each place.
- `civil3d_plan_production` `layout_create` and `page_setup_edit` set up layouts by paper name ("ARCH D", "24x36", "A1");
  `section_sheets_create` puts the section views of a sample line group on sheets made from a template's layout.
- `page_setup_edit` with a named page setup failed every time; it works now.
- Publishing warns when a layout's plot style file isn't on this PC, and answers which one each page used.
- Every picture says which window of the drawing it shows. Style lists can say whether a style is used.
- Volumes for a station range: `civil3d_quantity_takeoff` `surface_volume` and `civil3d_corridor` `compute_volumes` take
  stations and widths along an alignment. `surface_volume` also takes `cutFactor` and `fillFactor`.
- `civil3d_corridor` `earthwork_by_code`: average-end-area cut and fill against one link code (such as Datum), with no
  corridor surface needed. `overrides_get` and `overrides_set` read and change a subassembly's value at single stations.
- A new corridor without stations now runs where its alignment and profile overlap, instead of past the profile's end.
- `civil3d_surface` `deviation_check` reads shots from a text file (`pointsFile`) and counts passes for several
  `tolerances` at once. `civil3d_section` lists what a sample line group samples (`includeSources`); the pipe catalog lists
  part sizes with their units (`includeSizes`).
- A misspelled argument name comes back with the closest real one (`didYouMean`).
- Long calls keep reporting what Civil 3D is doing, when the AI app shows progress.
- A kept answer says how old it is and warns when the drawing was changed after it.
- **A second ribbon tab, Civil 3D Extras**, for tools that have nothing to do with the AI. The first set finds labels that
  overlap as they will plot: **Check Labels** lists them and zooms to each, **Fix Labels** moves point labels (never the
  points) to the nearest clear spot, **Show Boxes** outlines every label, and **Label Size** measures one. Civil 3D can't
  say how big a point's label is drawn on a sheet; scripts and other plugins can now ask with `point.GetLabelExtents()`.
- **Objects in section views without the clicking** (Civil 3D Extras). **Add Objects** shows points, blocks, 3D polylines,
  feature lines, survey figures and solids in every section view they belong in, from one selection. **Remove Objects**
  takes them out again: select them in a view, or the object itself in plan. **Object Labels** adds, restyles or removes
  their labels, also for objects off the sample line, which Civil 3D doesn't label. The objects themselves never change.
  Where a view's elevation range is fixed, what lies above or below it is left out and counted, so Civil 3D doesn't stop
  at a question.
- **Objects in profile views too** (Civil 3D Extras, Profiles panel). The same three buttons for every profile view whose
  alignment the objects are near; an object can leave one view and stay in the others. Civil 3D has no labels for feature
  lines and survey figures in profile views, and shows no line that runs through a view without a corner in it: the
  command says so instead of counting it.
- **Dimensions that follow** (Civil 3D Extras). **Attach Dimensions** attaches linear, aligned and ordinate dimensions to
  the lines and polylines they sit on, which .NET has no call for. **Check Dimensions** finds the ones that aren't attached.
- **Pipes in a profile view:** `civil3d_pipe` `add_to_profile_view` draws a run (from one structure to another), named
  parts or the whole network in a profile view, with labels, as one undo step. `automate_profile_view` does it too when
  told which parts.
- **Edit grade points in place:** `civil3d_profile` `edit_pvis` raises, lowers or moves PVIs of a design profile. The
  profile stays the same object, so its labels, views and corridors stay connected. Curves keep their length or K, the
  whole layout is checked first, and the answer names the corridors to rebuild.
- **Autodesk's online help:** `civil3d_help` `search_online` searches Autodesk's own public help server, support articles
  and known problems included, with no sign-in. Only the search words, language, product and release are sent; a query
  that names a job, a drawing file or a folder is refused first. `CIVIL3D_ONLINE_HELP=false` turns it off.
- **Edit a corridor region:** `civil3d_corridor` `region_edit` changes its stations and section spacing and adds sections,
  also at a sample line group's stations.
- **"Not found" answers name the closest matches**, for alignments, profiles, surfaces, corridors, pipes, point groups,
  feature lines and more. A feature line without a name can be given by its handle.
- **Points:** `list_groups` shows each group's full rules and whether it is out of date; `list` can be narrowed by raw
  description, elevation and area. Both only read.
- **Swap surface edges by pointing at them.** `civil3d_surface` `swap_edges` takes a spot on each edge. Every swap is planned
  first; when one can't be done (the surface's border, two triangles that bend inward, a breakline) nothing changes and the
  answer says which and why.
- **Change a surface boundary in place** (Civil 3D Extras, Surfaces panel: **Change Boundary**; `edit_boundary`): its type,
  its place in the surface's definition, its name or its shape. Civil 3D lets nothing but the name be changed, so it is
  added again and put back where it was.
- **Boundaries linked to their outline** (**Link Boundary** and **Update Boundaries**; `add_boundary_from_object` with
  `link`, `update_boundaries`). After you edit the polylines, one click updates the boundaries and rebuilds those
  surfaces: Civil 3D neither rebuilds the surface by itself nor marks it out of date.
- **Swing a lot line to an area.** `civil3d_parcel` `lot_line_adjust` with `pivot` turns the shared line around one end.
- **Surfaces and pipe networks to LandXML**, without Civil 3D's window: `civil3d_alignment` `export_landxml` with
  `surfaceNames` and `pipeNetworkNames`. The file is read back and compared with the drawing. LandXML's units now name
  everything its rules ask for.
- **Merge pressure networks.** `civil3d_pipe` `connect_pressure_networks` moves one network's parts into another in one undo
  step. Civil 3D only does this through its own command, so the plugin runs that, answers its two windows without showing
  them and checks every part afterwards.
- **Promote a data reference.** `civil3d_project` `data_shortcut_promote` now makes a reference the drawing's own object
  (before, it only said how to do it by hand). Corridors can't be promoted in Civil 3D.
- **Storm Sewers export.** `civil3d_pipe` `export_storm_sewers` writes gravity networks to an .stm file at the path you name.
- **Superelevation is calculated.** `civil3d_superelevation` `calculate` works out every curve of an undivided crowned road
  from a Civil 3D design criteria file (the installed AASHTO ones or your own): full rate, transition lengths, critical
  stations, lane and shoulder slopes. Overlapping transitions turn straight from one curve to the next; it says where, and
  when that is faster than the tables allow. `dryRun` shows it all first; writing it is one undo step. Before, the user had to run
  Civil 3D's wizard.
- **Which edge swaps no longer do anything.** `civil3d_surface` `check_edge_swaps` tries a surface with and without its
  stored edge swaps (taken back afterwards) and lists the ones that changed nothing.
- **A corridor section at any station.** `civil3d_corridor` `section_at` with `exactStation=true` works the section out at
  that very station in a trial rebuild that is taken back, so the corridor doesn't gain a station.
- **Sheet viewports and layout tabs can be changed.** `civil3d_plan_production` `sheet_view_edit` turns a viewport on or
  off, aims it at a point, twists, scales, moves, resizes or locks it and freezes layers in it only; `layout_edit` renames
  or moves a tab; `sheet_points` converts points between the drawing and the sheet.
- **A survey network check.** `civil3d_survey` `network_check` works out a horizontal least-squares adjustment: how far
  each point would move, how good it is, and which measurements miss most. It changes nothing and doesn't replace Civil
  3D's own Network Adjustment, which only a person can run.
- **Points from a LandXML file into a survey database.** `civil3d_survey` `landxml_points`, with a `dryRun`. Setups,
  observations and figures still need Import Survey Data in the Survey tab.
- **Sheets along a road.** `civil3d_plan_production` `plan_profile_sheet_create` copies a layout from your own template or
  one of Civil 3D's for every stretch of an alignment, turns the plan level along the road and the north arrow with it,
  adds a profile view of the same stations, and draws match lines that name the next sheet. Plan and profile, plan only,
  profile only, or two on a sheet. `dryRun` lists the sheets first. It never saves and writes no file. The sheets are
  ordinary layouts, not Civil 3D view frames, and the title blocks' fields are yours to fill in.
- **Gradings along a feature line.** `civil3d_grading` `create` grades one side of a feature line to a distance, an
  elevation, a height above or below it, or a surface, with Civil 3D's own Create Grading, and answers the elevations it
  ends on. The line must be in a site. A grading that ends on another surface than the one asked for is taken back: with
  several surfaces you may have to set the target surface once in the Grading Creation Tools.
- **The undo and redo lists, and the selection.** `civil3d_drawing` `history` shows what is on Civil 3D's undo and redo
  lists and which steps are the AI's; `select` leaves objects selected for you.
- **A pipe's inverts and slope** (`civil3d_pipe` `set_pipe_inverts`): set the start and end inverts, or a slope that holds
  one end. No other pipe moves; the answer lists the other pipes at its structures and says when Civil 3D raised a rim or
  moved a sump to fit the pipe, or the pipe now runs the other way. `check_pipe_network` also takes `maxCover`.
- **Find and replace text** (`civil3d_drawing` `find_text`, `replace_text`) in text, multiline text, multileaders,
  dimension overrides, tables and block attributes, in model space and every layout, with a preview of what each would
  become. Format codes are kept; fields, locked layers, xrefs, points and Civil 3D labels are left alone, and what was
  skipped is listed.
- **Missing fonts** (`check_fonts`): fonts the drawing uses that this PC doesn't have, with the text styles that use them.
- **Block attributes** (`block_attributes`, `set_block_attributes`): read them for every insert, change them by handle or
  for every insert of a block.
- **Corridor transitions** (`civil3d_corridor` `transitions_get`, `transitions_set`): a lane's width or slope changing from
  one station to another.
- **Many corridor regions from a table** (`regions_add`) with one rebuild, all or nothing.
- **Stakeout list** (`stakeout_list`): northing, easting and elevation of the design points of chosen codes by station,
  also as a CSV. It makes no points.
- **Built edge against design** (`edge_check`): survey shots compared with a corridor's design line, sideways and in height.
- **Surface build options** (`civil3d_surface` `build_options_get`, `build_options_set`): maximum triangle length and angle,
  elevation limits, crossing breaklines, with the area and triangles before and after.
- **Breaklines from survey shots** (`breaklines_from_points`): shots joined by field code (EP1 with EP1), with a dry run
  that lists the lines first. Points are only read.
- **Assemblies from files** (`civil3d_assembly` `import_subassembly` for a .pkt, `import_assembly` out of another drawing).
- **More labels** (`civil3d_standards` `label_add`): surface slope and contour labels, tangent, curve and spiral labels of an
  alignment, segment labels on lines, arcs, polylines, feature lines and lot lines, and notes.
  A lot outline that is one closed line can't be labeled through Civil 3D's API, and the answer says so.
- **Balance points**: `earthwork_by_sections` also gives the stations where cut and fill balance, and how much moves which
  way between them.

Ideas from nezolder/civil3d-mcp-roslyn, arihov/civil3d-mcp-bridge, Jjo37/new-acad and
thanhvannguyendiy-tech/civil3d-mcp-server (all MIT) and medmonie's server (ideas only); written fresh for this project.

## v3.4.7 — 2026-12-24

Finds the latest version of a drawing more reliably. No new tools; the plugin inside Civil 3D does the same as in 3.4.6.

- **Six digits in a file name are a date only when they read as one** (031226, 260312). "Parcel 100200" and "Parcel
  100300", or "330500 Pipe" and "334100 Pipe", counted as versions of one drawing when looking for the latest. The same
  rule as Project Analyzer and TBC MCP; a job's version list follows it once Project Analyzer has read the job again.
- `project-db.sql` and the test fixture updated from project-analyzer: three indexes more, which a write adds to an
  older database.
- **Security:** `civil3d_help` reads the Autodesk help pages with `parse5` and `css-select` directly instead of through
  `cheerio`, which has no release that works with the fixed `domutils` and `css-what` (GHSA-42h4-gpjh-8xhf,
  GHSA-67qx-9g9r-35qr and others). It gives the same pages as before, and only ever read the help installed with
  Civil 3D, so the risk was low.

## v3.4.6 — 2026-12-23

Fixes a freeze when switching sheets, and a rare lost job status. No new tools.

- **Switching sheets no longer freezes Civil 3D.** Changing the layout tab while a sheet viewport was active could hang
  Civil 3D 2027.1.1 for good. Traced live on 2026-12-23: AutoCAD's layout switch loops forever when a Map 3D viewport
  element (seen on sheets with a Map 3D north arrow) asks for a regeneration halfway through. Every switch the plugin
  makes now steps out to paper space first. Checked live on the drawing that froze: 120 switches in a row, 119 of them
  started inside a viewport. Clicking a sheet tab by hand doesn't go through the plugin, so this doesn't cover it.
- **Scripts switch with the new `SwitchTab(name)`** (`"Model"` or a sheet) in `civil3d_execute`. Setting
  `LayoutManager.CurrentLayout`, `CTAB` or `TILEMODE` directly is refused, with a message naming `SwitchTab`; a saved
  script that does it needs that one line changed.
- **`acad_command`** steps out before a tab switch (`LAYOUT`, `CTAB`, `TILEMODE`) and refuses a call that enters a
  viewport and then switches.
- **A background job can't be forgotten the moment it finishes.** Clearing out old jobs could read a finishing job's
  end time half-written, take it for expired and drop it, so `civil3d_job` answered "not found". Rare, and only the
  status was lost, not the work.
- **Security:** `hono` (used by the MCP SDK) is now 4.13.28, which fixes GHSA-fchq-xxfc-3c5m. Advisories published for
  `domutils` and `css-what`, which `cheerio` uses to read the Autodesk help pages, stay open: no `cheerio` release
  works with the fixed versions yet. They are about pages built to be extremely deep or wide, and the tool only reads
  the help files installed with Civil 3D, so the risk is low.

## v3.4.5 — 2026-12-22

A small security update. No new tools.

- **Security:** `parse5`, the package that reads the Autodesk help pages for `civil3d_help`, is now 8.1.1, which fixes
  a published advisory (GHSA-wp8c-jm64-5g84): a page with certain broken characters could make it throw an error. The
  tool only reads the help files installed with Civil 3D, so the risk was low.

## v3.4.4 — 2026-12-22

A full audit of the code, documentation and performance (2026-12-22). No new tools. Most of the changes that need
a drawing were run on a test drawing in Civil 3D 2027; the shortcut sync, the section view and annotation clash skills
and the layer check with referenced drawings were checked offline only.

**Wrong answers fixed**

- **Vertical curves:** a curve designed exactly at the minimum K no longer fails by a rounding error. A profile or range
  with no vertical curves answers "nothing to check" (`compliant: null`) instead of a pass, and a stopping distance
  check over a range that is reversed or off the alignment is refused instead of passing.
- **Storm pipes:** the hydraulic grade line never sits below the water in the pipe, so a pipe carrying more than its
  capacity now reads as surcharged. `size_network` picks only from pipe sizes (it could pick a structure), and a pipe
  no size can carry is `undersized` and left alone. Pressure pipes, fittings and appurtenances need their elevations: a
  missing `z` was taken as 0.
- **Surfaces:** grid volume surfaces are listed (they were refused as a wrong answer), and a figure a surface doesn't
  have is null, not 0, in a comparison.
- **Profile report:** its totals cover the reported stations, not the whole profile. `add_curve` no longer offers
  asymmetric curves, which Civil 3D's API can't add.
- **Cost estimate and quantities:** what isn't counted or priced is said (`unpricedLines`, notes) instead of counting
  as 0.
- **Quality checks:** interference and clearance say what couldn't be checked or measured; layers of referenced drawings
  are left out of the layer check and fix; the shortcut sync checks its result again.

**Safety**

- **Short command names ask too:** `acad_command` asked before commands that write files, but not for their acad.pgp
  aliases (`W` for WBLOCK, `EXP` for EXPORT).
- A permission lowered on the ribbon while a request waited in the queue now applies to that request.
- A misspelled `project` in `civil3d_drawing action=open` is an error; it was ignored, and another job's open drawing of
  the same name could be made active.
- A correction (`supersedes`) added to the job notes is recorded even when its text is already there, and two changes in
  one second no longer overwrite the backup from before the first.

**Server**

- `civil3d_orchestrate` passes the `approvalToken` and pictures through, never waits for a field the action doesn't take
  (13 did), and picks the action the words ask for when a tool is named ("civil3d_surface statistics").
- `civil3d_tools action=search` lists the action names a tool accepts. A request over the plugin's 1 MB limit is refused
  before it is sent, with what to do. A call that failed its own argument check no longer reads "outcome unknown".
- Lessons and skills may cite web addresses (they were refused as network paths). Drawing names with a dot ("Grading
  2.5 ft") are found. The topics listed as related to a help topic can be opened.

**Found while testing in Civil 3D**

- **A saved drawing stays saved:** a volume, clearance, quantity or stage-storage check left the drawing marked as having
  unsaved changes, though nothing changed. The mark is now put back.
- **Scripts may read a type's name** (`x.GetType().Name`): the script sandbox refused it as reflection, so four shipped skills
  couldn't run (`select_objects`, `change_surface_boundary_type`, `compare_to_goby`, `convert_drawing_from_goby`). The
  rest of reflection stays blocked.
- `sheet_publish_pdf` answers `sheetsPublished` with the pages really in the PDF, not the number asked for.
- `civil3d_orchestrate` with `execute` runs nothing when nothing in the request matched a tool (it ran drawing info).
- An undo that can take back only some of the changes says when an AutoCAD command (such as a PDF publish) is why.

**Speed**

- Large answers are parsed once instead of after every chunk, the help index is built once when several calls ask for
  it together, profile checks read the saved PVIs once, and the job-data check no longer slows down on long text.

**Documentation and skills**

- README, architecture, deployment, installation and live test documents, tool descriptions and code comments corrected
  against the code; `docs/tools.md` is marked as historical.
- Skills: `declutter_point_labels` records where every dragged label was before it moves it, `list_cogo_points` uses its point group,
  `section_views_from_template` keeps a column of anchors together, `clear_annotation_clashes` runs without a leader
  pair, and four descriptions now say what the script does.

## v3.4.3 — 2026-12-21

- **Claude Desktop loads `civil3d_section`, `civil3d_parcel` and their aliases again** (GitHub issue 5): their
  `[x, y]` points (`insertionPoint`, parcel `points`) were declared as tuples, which became the old draft-07 schema
  form `"items": [...]`. Claude Desktop checks tool schemas against JSON Schema 2020-12 and dropped every tool with it:
  `civil3d_section`, `civil3d_section_view_create`, `civil3d_section_view_group_create`, `civil3d_parcel` and
  `civil3d_parcel_create`. The points are now arrays of exactly two numbers; calls look the same as before. A new test
  lists every tool, aliases included, and fails on any draft-07 tuple form.

## v3.4.2 — 2026-12-18

- **`civil3d_drawing action=view_image` with `area=window` no longer comes back blank on the model tab:** the plot
  reads a window in the view's display coordinates, which differ from the drawing's by the view's target point as
  well as its twist. Only the twist was handled (and refused), so in a drawing whose view target sat far from 0,0 every
  window pictured empty ground (seen live 2026-12-18: target about 745607,772970, a white page every time). The window
  is now converted through the view's target, direction and twist before plotting; a twisted view is pictured as the
  box around the window instead of being refused. Confirmed live by passing the converted window by hand.

## v3.4.1 — 2026-12-14

- **PDF publishing now uses AutoCAD's own batch plot, in the background:** `civil3d_plan_production
  action=sheet_publish_pdf` and `sheet_set_export` (and the publish job and workflow) write a sheet list and run
  AutoCAD's `-PUBLISH` with background publishing on, then wait for the finished PDF and check it as before (page
  count, each page's size against its sheet's paper, empty pages, sheets not at 1:1). No PDF viewer opens. Civil 3D is
  free again as soon as the job is queued, and a job still running after about 100 s is answered with
  `published: false` and a note saying where the PDF will be, not an error.
- **Why:** 3.4.0 did not fix the crashes. The plugin's own plot engine made each layout current inside its write
  transaction and command group; with 3.4.0 an 8-sheet publish finished its PDF and Civil 3D died seconds later in its
  own Land module, and an earlier crash was in AutoCAD Map during the plugin's commit (read from the crash dumps with
  WinDbg). The viewport was not the cause. AutoCAD's PUBLISH plots each sheet without switching tabs: tested live from
  inside a plan viewport, 8 sheets and a single sheet, with Civil 3D still responsive afterwards and the tab, viewport,
  BACKGROUNDPLOT, FILEDIA and the drawing's modified mark left as they were.
- **Changed behaviour:** the PDF is plotted from the drawing as saved on disk; unsaved changes aren't in it and the
  answer says so (a drawing never saved is refused). Each sheet uses its own Page Setup, as the batch plot does, so
  `paperSize` and `plotStyleTable` are refused (they used to override the paper and plot style); sheets on different
  papers now go into one PDF instead of being refused.

## v3.4.0 — 2026-12-14

Note: the fix below did not stop the crashes; see v3.4.1.

- **PDF publishing no longer crashes Civil 3D when a sheet's viewport is active:** `civil3d_plan_production
  action=sheet_publish_pdf` switches layouts to plot them, and switching while a layout viewport was active (model space
  inside a sheet, e.g. left there after measuring labels at the sheet's scale) hung Civil 3D and took it down, for a
  single sheet as well as a batch (seen live three times on 2026-12-14). The publisher now steps out to paper space
  before each layout switch and puts the user back in their viewport afterwards. Tested live: the same 8-sheet batch,
  started from inside a plan viewport, now publishes. `civil3d_drawing action=view_image` plots the current tab
  without switching layouts and was tested from inside a viewport too: it works, so it is left as it is.

## v3.3.0 — 2026-12-11

Found while checking a list of Civil 3D API limits against the installed 2027 API and in Civil 3D itself; every item
was tried live in a test drawing. What was looked at and deliberately left as it is is listed in ROADMAP.md ("Left as
they are, on purpose").

- **DEM import takes the file's coordinate system:** `civil3d_surface action=create_from_dem` with `coordinateSystem`
  (e.g. LL83) now has Civil 3D transform the grid into the drawing's coordinate system. It was refused on the belief
  that `AddDEMFile` can't take one; its four-argument form can (seen live: a latitude/longitude grid came in at the right
  place). An unknown code, or a drawing without a coordinate system, gets a clear message.
- **Three-centred curb returns:** `create_curb_return` takes `curveType: "three_centered"` with `radiusIn`, `radiusOut`,
  `arcInLength` and `arcOutLength` (`radius` is the middle arc). It said only Civil 3D's dialog could make them.
- **Curb return overlaps are required:** `overlapIn` and `overlapOut` defaulted to 0, which Civil 3D refuses
  ("ConnectionOverlapLengthIn should be greater than 0"), so a curb return without them always failed. Both are now
  required and more than 0. The check after a three-centred return also counted its arcs wrongly (it looked for whole
  arc entities, and the three arcs are one entity), so it warned about a return that was right.
- **Section view layout by group plot style:** `civil3d_section action=view_create` takes `plotStyle`, as
  `view_group_create` did, and both now ask Civil 3D to lay the views out by it (the views move when the change is
  committed). Rows and gaps are refused with a message that points to the group plot style instead of saying the API
  can't lay views out.
- **Pipe slope fallback:** when a pipe's end points can't be read, the hydraulics took Civil 3D's `Pipe.Slope` (a
  ratio) as a percent, 100 times too small. Comments now say what `Pipe.Slope` is: the absolute value (seen live).
- **Preview refusals** of changes to parts of an object (a surface's definition, the drawing's settings) no longer
  speak only of a profile's grade points.
- **Pressure networks join their pipes:** `build_pressure_network` connects two pipe ends that meet
  (`PressurePipe.ConnectToPipe`; `connectEnds`, default true) and lists each join with its angle. Three or more ends at
  one point need a tee or cross, so they are listed in `notConnected`. It said the API couldn't join them.
- **Catchment curve numbers are the ones runoff uses:** a catchment's curve number belongs to its runoff method
  (`SCSRunoffData`, `SBUHRunoffData` or SWMM's `CurveNumberData`). `set_catchment_properties` could fall back to the
  obsolete `Catchment.CurveNumber`, a separate stored value runoff ignores (seen live: setting it left the SCS curve
  number unchanged), and reported it as changed. Now the runoff method's curve number is set and read back; a method
  without one (rational, time of concentration) is refused with what to change first, and the answers show
  `runoffMethod`. Groups, catchments and the other properties use the typed API instead of reflection, and a refused
  Manning's n gives Civil 3D's reason.
- **Putting the unsaved mark back** after a request that kept nothing uses AutoCAD's managed `SetDbmod`, not a native
  export looked up by its decorated name in a DLL whose name changes with every release.
- **Skill `mass_save_as`:** says which `Database.SaveAs` writes only a copy (the two-argument form) instead of all of
  them.

## v3.2.0 — 2026-12-10

- **Undo checks itself:** after the AI's undo, `civil3d_drawing undo` waits for Civil 3D to finish it and says
  (`verified`) whether everything the AI's changes added is gone and everything they erased is back (idea from
  meococ/765T-Forge, MIT, written fresh).
- **No proxy dialog stalls the AI:** opening or creating a drawing holds PROXYNOTICE at 0 and puts your setting back
  after, so a drawing with objects of an application that isn't loaded doesn't wait on a dialog.
- **Empty PDF pages are flagged:** publishing reads each page's drawing content back from the file and warns about a
  page that came out empty (a viewport showing nothing, frozen layers, an empty layout).
- **Commands that write files now ask you first:** `acad_command` runs SAVEAS, SAVE, WBLOCK, EXPORT, DXFOUT, PLOT,
  ETRANSMIT and the other file-writing commands only after you click Allow in a window in Civil 3D that shows the
  command and the path, like the window before points are made. They wrote anywhere, outside the allowed folders and
  on network shares too (found by the review of queue group 19). QSAVE, saving the open drawing in place, doesn't ask.
- **Ideas from the review of queue group 18 (ideas only, nothing copied):**
  - **PI table:** `civil3d_alignment action=pi_table` gives each PI's station, coordinates, deflection, radius, tangent
    and PC/PT, worked out from the alignment's pieces (spiral groups and angle points too), with Civil 3D's own PI
    beside it for simple curves.
  - **Curb returns:** `civil3d_alignment action=create_curb_return` makes a curb return between two roads as Civil 3D's
    connected alignment (one arc, offsets and overlaps), tied to both roads. The API can't create intersections.
  - **LandXML export:** `civil3d_alignment action=export_landxml` writes alignments (lines, arcs, spirals) and their
    profiles as LandXML 1.2 without a dialog, then reads the file back and says whether it matches the drawing.
  - **Clearance check:** `civil3d_qc action=clearance_check` measures the least plan distance from objects on path
    layers (Vehicle Tracking's swept paths, `ATR*`) to obstacle layers and lists every path closer than a limit.
  - **Scripts:** `civil3d_execute` refuses, before running, code that writes to an object it opened only for read.
    Civil 3D applies such a change straight to the drawing, outside the transaction: a preview kept an alignment's new
    description (seen live), so neither a preview nor a failed run could take it back.
  - **Corridor targets:** `target_mapping_set` answers with the targets it replaced.
  - **AI test set:** `tests/evals/cases.json` and `npm run eval:ai` grade the AI on the drawing's state after a task,
    with a control run on the untouched drawing where every check must fail.
- **Ideas from the 2026-12-10 reviews, built:**
  - **Slope at a point:** `civil3d_surface action=get_elevation` also gives the slope there (ratio and percent, Civil
    3D's own) and which way the ground falls (`downhillAzimuth`, degrees clockwise from north).
  - **95 % accuracy:** the as-built checks (`deviation_check`, `civil3d_profile action=compare`) add `accuracy95`
    (1.96 x RMSE, the NSSDA / ASPRS vertical figure) and `percentile95Absolute` (95 % of the samples are within it).
  - **Empty corridors:** `check_corridor` finds a corridor that is built but holds nothing: no baseline, a baseline
    with no region, a region with no stations or whose assembly drew no links, a corridor surface with no points.
  - **Design section at a station:** `civil3d_corridor action=section_at` gives the corridor's points (codes, offset,
    elevation), links and shapes (with areas) at a station, at the nearest one Civil 3D processed.
  - **Compute Materials:** `civil3d_quantity_takeoff action=compute_materials` adds an earthwork material list
    (existing ground against a design surface, both sampled in the alignment's sample-line group) and gives Civil
    3D's cut and fill, with the areas at each sample line. Corridor shape materials aren't offered: Civil 3D 2027
    refused them through the API.
  - **Corridor shape quantities:** `civil3d_corridor action=shape_quantities` gives each shape code's volume
    (pavement, base, curb...) by average end area of the corridor's own shape areas, region by region. Civil 3D's
    QTO refuses corridor shapes through the API on 2027, so this reads the corridor itself.
  - **View frames:** `civil3d_plan_production action=view_frames_list` lists view frame groups, their frames (station
    ranges, sheets) and match lines, and says where frames leave gaps or the alignment's ends uncovered. Civil 3D makes
    view frames only with its wizard.
  - **Volume by region is exact:** Civil 3D's own bounded volume replaces the grid estimate (0.03 % off on the test
    surface); the cut and fill areas still come from the grid and are marked approximate.
  - **Undo after publishing a PDF:** "undo the last change" took back the publish (which changes nothing) instead of
    the change before it.
  - **Late-bound name check:** `npm run check:late-bound` looks up every member the plugin reads by name in Civil 3D
    2027's DLLs. It found two that exist nowhere: a corridor's build date (now plainly null) and a structure's
    barrel count (always reported as 1; removed).
  - **The AI's undo stopped one change short after a preview or a view image:** both left a blank undo step in
    Civil 3D that the undo guard didn't know of. They now run in command context, where that step is counted and
    skipped (seen live: undo 2 after a preview took back only one change).
  - **Corridor volumes were always empty for lists made through the API:** Civil 3D gives QTO totals only in a write
    context, so `corridor_volumes`, the CSV export and the cost estimate read them in a rolled-back one now; a list
    with no results says so instead of showing empty volumes.
- **From two code audits (TypeScript server and C# plugin) and five more reviews, 2026-12-10:**
  - **Hydraulic grade line walked downhill again:** it ran uphill (upstream and downstream swapped), so the top
    structure was the outfall and pipes showed surcharged.
  - **Safety:** the "ask before COGO points" window now also catches the points collection reached through any
    expression, erasing while looping over it, and every CREATEPOINT... command; read-only scripts can't write a DXF
    (`DxfOut`, `Wblock`); an approval for `civil3d_pipe_network_edit` now covers the pipe or structure name.
  - **Answers that were wrong:** QC's corridor and velocity checks (read from properties 2027 doesn't have) now
    report; a write to one surface, profile or corridor no longer fails because an earlier one is on a locked layer;
    a sheet view keeps its scale when a saved view is also given; volume by region works on long thin areas; data
    shortcut sources and "published" are read correctly; the publish workflow reports what happened; each major
    contour is drawn once; yes/no subassembly parameters can be set; short vertical curves between sample stations
    are checked; metric stopping distance matches AASHTO at 90 and 110 km/h; the watershed trace no longer skips
    grid columns; survey lists work while a database is open.
  - **What the AI is told:** the orchestrator keeps the real outcome of the call it ran and picks a selected object
    of the right type; `size_network` and `automate_profile_view` no longer say "nothing ran" after earlier changes;
    station notes, empty-surface notes and corridor surface ids reach the AI; surface statistics, data shortcut and
    feature line lists accept volume surfaces, referenced corridors and unstyled feature lines.
  - **Found while checking them in Civil 3D:** extracted contours sit at round elevations (100, 102, ...) as the
    surface style draws them; they started at the surface's lowest point (99.21, 101.21, ...). Child label styles are
    found by name and listed with their parent; one under "Station and Offset" was "not in this drawing".
  - **Stability:** loops a caller's number could make endless are capped (sample lines, stage-storage steps, flow
    traces, as-built grids); ribbon buttons and a failed autostart can't throw into Civil 3D.
  - **Knowledge files:** network paths in more forms are refused, `preferences.json` keeps entries it doesn't know,
    Windows device names and hidden job lesson names are refused, big job lessons are sized before reading.
- **From the reviews of DaniGhosy/civil3d-mcp and xuantinhnbs-rgb/civil3d-mcp (MIT; ideas taken, nothing copied):**
  - **Pressure pipe cover works on Civil 3D 2027.** It was read from names 2027 doesn't have, so it was always empty;
    pipe data now gives `minimumCover` and `maximumCover` (and `coverDepth`, the least).
  - **`build_pressure_network`:** a pressure network and all its pipes in one call: one approval, one undo step, every
    row checked first, and nothing left behind if a row fails.
  - **`deviation_check` can compare two surfaces on a grid** (`gridSpacing`, optional `inset` and `boundary`) instead of
    a list of points; grid points off either surface are left out and counted.
  - **`civil3d_profile` `compare`:** an as-built profile against the design profile, station by station, with
    tolerance, RMSE and the worst stations.

- **From the reviews of five more servers (Lisson87, KevinGriffin-new, hmertkaramann, lianzheduohuanxi,
  antonhofstader; ideas taken, nothing copied):**
  - **A sheet viewport made without a centre goes in the middle of the sheet.** It used to go at paper 0,0, the corner
    of the printable area, where three quarters of it didn't plot. The answer warns when a viewport runs off the sheet.
  - **Sheet viewports are locked** once their scale is set, so a zoom inside one can't change its scale.
  - **Survey setups take the instrument height and the backsight circle reading** (`setup_add`: `instrumentHeight`,
    `backsightCircleDegrees`); without the height, elevations from vertical angles left it out.
  - **`contour_interval_set` says it changed the surface's style**, and lists the other surfaces using that style.
  - **When Civil 3D doesn't answer at all**, the AI is told to ask you to open it and turn the AI connection on, not to
    keep retrying.
  - **civil3d_health shows which plugin build is running** (`pluginFile`: the DLL's SHA-256), and the live tests stop
    when it isn't the build of this source.
  - **New surface reads:** `volume_to_elevation` (the volume above and below a flat elevation, in a boundary or the whole
    surface, with no temporary surface) and `definition_get` (what a surface is built from, in order).
  - **Found in the live check:** a new sheet view's annotation scale was refused (it was set before the viewport was
    in the drawing), so it kept 1" = 1'; a survey setup's points were stored without its instrument height; an undo
    listed survey steps as undone although their data stays in the survey database on disk (now `keptOnDisk`).
- **From the review of puran-water/autocad-mcp (MIT; ideas taken, nothing copied):**
  - **A workflow that makes several changes no longer says "nothing ran" when a later step is refused.** It says
    `failed`, and that the steps already done stay: project_startup made the template drawing, then its save was
    refused (file exists) and the AI was told nothing happened, inviting a resend that would make a second drawing.
  - **PDF publishing says which paper each page went on** (`pages`). A layout set up for a paper DWG To PDF names
    differently (a plotter's Letter) now goes on the PDF paper of the same size (ANSI_A) instead of 11x17; a size
    DWG To PDF doesn't have (32 x 24) goes on the smallest paper it fits on (36 x 24, no margins), with a warning; only
    a sheet bigger than every PDF paper still goes on 11x17, with a warning that it is cut off.
  - **Every published PDF is checked for sheet size and scale.** Each page reports its layout's plot scale (`1:1`,
    `fit to paper`) and its size read back from the finished PDF (`pdfPageInches`). A sheet set to Fit to paper that
    went on another paper, a sheet not plotted at 1:1, a page that isn't its paper's size, or a PDF with a different
    page count gives a warning, so a report's scale bars can be trusted.
  - **Sheets on different paper sizes or plot rotations are refused before anything plots**, with each group listed:
    one PDF from Civil 3D holds one paper and one rotation, and a Letter and an Arch D sheet (or one rotated 90° next to one at 0°) together failed halfway with
    `eInvalidPlotInfo`, naming no sheet and leaving the unfinished PDF open. A sheet whose Page Setup can't plot is
    named. A fallback paper is in the sheet's own units first (Arch E2 goes on an inch paper, not ISO B1). A paper
    named in part (`ARCH_D`) is taken the sheet's own way round, from its size when its paper name doesn't say; a
    sheet set to Fit to paper on any other size, or bigger than the paper asked for, gets a warning. The layouts'
    own page setups are never changed: each plot uses a copy.
  - **A call that ends after the server stopped waiting is remembered**: `civil3d_health` shows the last five as
    `finishedAfterCallerLeft` (completed, error or cancelled), so after "outcome unknown" the AI can tell whether a
    long change went in instead of guessing.

- **From the review of ed-fos/autocad-mcp (Apache-2.0; ideas taken, nothing copied):**
  - **Sheet viewports get the matching annotation scale** (`annotationScale` in the answer), so Civil 3D labels and
    annotative text come out at their plotted size; only the drawing scale used to be set.
  - **A drawing open read-only is reported** (`civil3d_drawing action=info`: `readOnly`), and the AI is told its
    changes can only be kept with Save As under a new name.
  - **System variables a run changed are reported** (`systemVariablesChanged`) by `acad_command` and write scripts,
    since they aren't undone with the drawing; when a command fails or is left waiting, the dialog switches
    (FILEDIA, CMDDIA, ATTDIA, ...) are put back, so you aren't left without file dialogs.
  - **C# errors name the call that threw** ("thrown by setting Viewport.On"), not only the script line.
  - `SECUREREMOTEACCESS` is protected like the other code-trust variables; the `insert_block` skill places centred,
    right-justified and multi-line attributes; `mass_save_as` checks FILEDIA at the end.

- **From the review of bimwright/dwg-mcp and its fork tbc_mcp_autocad (Apache-2.0; ideas taken, nothing copied):**
  - **Your preferences reach the AI again.** Claude Code keeps only the first 4,096 characters of a server's
    instructions; ours were 13,000 with your preferences, practices and skill list, so all of that, and the rules
    that job data is reference only and know-how stays general, was cut off (seen live). The instructions are now the
    core rules (about 2.6 KB, kept under 3,900 by a test), and your preferences, practices and own skills come with
    the `working_safely_in_civil3d` skill (`forThisUser`), which the AI reads first in every chat.
  - **Big key-value answers are cut, not blanked.** A result keyed by layer or handle couldn't be shortened, so the
    last resort blanked everything, even a write's `success` and `verified`. Such maps are now halved like lists and
    named in `cutLists` (`kind: "map"`), the facts are kept, and `civil3d_report` pages a map by entry.
  - **The edit count behind approvals can't quietly stop:** the plugin holds the drawing's database whose events it
    counts.

- **Four more system variables the AI never changes** (idea from LuiccianDev/autocad-mcp): `APPAUTOLOAD` (which
  plug-ins load at startup), `DEMANDLOAD` (when add-ins load by themselves), `SAVEFILEPATH` (where autosaves go) and
  `LOGFILEPATH` (where the command log is written), in `acad_command` and in C#, beside the code-trust variables.
  You still change them yourself in Civil 3D.

## v3.1.1 — 2026-12-04

Fixes from two reviews of other Civil 3D MCP servers, each checked live on Civil 3D 2027.1.1. One is a safety fix:
read-only code could change a profile's grade points without approval. Update the plugin and the MCP server
together as usual (`INSTALL.md`), then restart Claude.

**What can behave differently:**
- A `civil3d_query` (read-only C#) refuses Civil 3D calls and property assignments that change data, and a preview
  refuses changes to grade points and profile segments. Do such changes with `civil3d_execute` (approval).
- Sheet viewport `scale` on a metric sheet is now a ratio: 500 is 1:500 (a metres drawing on a millimetre sheet came out 1000 times too small). On an inch
  sheet of a feet drawing nothing changes: 40 is 1" = 40'.
- An approval is cancelled by any edit you make in the drawing before it is used; ask for it again.

- **From the review of LuiccianDev/autocad-mcp (Apache-2.0; ideas taken, nothing copied):**
  - **Approvals no longer survive your edits.** An approval is tied to the drawing's state, which was the file,
    units, the unsaved flag and object counts; in a drawing with unsaved changes, an edit that added or removed
    nothing (a move, a property, a viewport scale: seen live) left an approved change valid. The plugin now counts
    your own edits to the drawing's content (not the AI's, not tab switches or zooms), and that count is part of it.
  - **PDF publishing checks before it plots:** every layout, the plot style (an unknown one lists the ones Civil 3D
    has) and the output folder, instead of failing halfway or with a raw error. `paperSize` given as part of a name
    ("ANSI_D") takes the paper with the layout's orientation, landscape by default; it took the first match.
  - **A missing folder** is refused before Civil 3D is asked to write a PDF, a Save As or a new sheet set file;
    nothing is created.
  - **`acad_command` says when its command didn't finish.** It reported success even when the command was still
    waiting at a prompt (answers that ran out, or a prompt they didn't expect), so the AI built on a command that never
    ended. The answer now has `completed: false`, `stillRunning` (the command) and `lastCommandLines` (which can lag
    one prompt behind), and tells the AI to let you finish it or press Esc.

- **From the review of medmonie/civil3d-mcp (noncommercial license: ideas only), each checked live on Civil 3D
  2027.1.1:**
  - **Read-only code could change profiles.** Civil 3D applies edits to a profile's grade points made through a
    profile opened for read straight to the drawing, past the rollback: a `civil3d_query` added a grade point and
    changed another's elevation, and a preview added one its change list didn't show. A query now refuses every Civil
    3D call or property assignment that changes data, and a preview refuses changes to sub-objects such as grade
    points and segments (changes to whole objects opened for write still preview, and roll back).
  - **Sheet viewport scale** is read as people say it: 40 is 1" = 40' on an inch sheet of a feet drawing, 500 is 1:500
    anywhere else (a metres drawing on a millimetre sheet was 1000 times too small). The answer's `scaleMeans` says
    how it was read; a new viewport's default size follows the sheet's units.
  - **The point window** isn't opened again for 30 s after "Don't allow"; the AI is told to ask in the chat.
  - **Plugin and server versions:** `civil3d_health` shows the server's version and warns when the plugin in Civil 3D
    is a different release; a request an older plugin doesn't know says to install the matching plugin.
  - **Sheet viewports on a layout that isn't the current tab** (*live*): on a layout never opened, the viewport
    `sheet_view_create` added became the layout's own paper-space viewport (1:1, the paper's size) and Civil 3D added
    a default viewport, while the answer said 1" = 40'; and a scale set with `sheet_view_set_scale` on a layout that
    wasn't the current tab came back as the old one when the layout was opened. A never-opened layout is now set up
    first, the new viewport is turned on last, and a scale is changed with its layout open (your tab is put back).

## v3.1.0 — 2026-12-04

Commands that ask you to click an object, or that open a settings dialog, can now run without your clicks. Update
the plugin and the MCP server together as usual (`INSTALL.md`), then fully quit Claude (the tray icon too) and reopen
it: a server that is still running from before drops the new `dialog` option silently.

- **`acad_command` answers object prompts with the object itself:** `{"handle":"5687F"}` answers a prompt such as
  "Select a sample line or a section view", and `{"handles":[...]}` followed by `""` answers "Select objects". They
  go to Civil 3D as the objects (an ObjectId and a selection set), as a click would, so the object doesn't have to be
  on screen. A typed point at such a prompt was refused or missed, which left the AI asking the user to click, e.g.
  once per section view when projecting points (`PROJECTOBJECTSTOSECT`). A handle that isn't a live object of the
  active drawing is refused before the command runs.
- **`acad_command` can press a dialog's button:** `dialog: {"title": "Project Objects To Section View", "press": "OK"}`
  makes the plugin press that button in the window with exactly that title while that one command runs (Windows UI
  Automation, or for classic Win32 dialogs the button's own "clicked" notice to the dialog, which works while Civil 3D
  isn't the active window), up to `times` times (default 1). It never presses anything in another window or after the
  command ends, and the title and button are part of what the user approves. The answer's
  `dialog.pressed` says how often it pressed; 0 means nothing matched and the user answered the dialog. Together with
  the handles above, projecting points to section views now runs with no clicks: live-tested on Civil 3D 2027
  (PROJECTOBJECTSTOSECT, six points to one section view in 0.6 s, every projection at its point's offset and elevation).

## v3.0.1 — 2026-12-04

- **Dependencies:** patched versions of three packages that come with the MCP SDK: `cross-spawn` 7.1.2 (critical:
  command injection on Windows), `hono` 4.13.23 and `@hono/node-server` 2.1.11 (moderate). The server itself uses
  none of them (it talks over stdio, and its HTTP bridge is Node's own and off by default), but the 3.0.0 zip shipped
  the old versions. Nothing else changed; update the server and the plugin together as usual.

## v3.0.0 — 2026-12-04

A major release: several Civil 3D windows at once, a session key, search mode, an undo that takes back only the AI's
changes, a whole-repository bug review with every fix checked live in Civil 3D 2027, and features from a survey of
other Civil 3D MCP servers.

**Upgrading from 2.x** (what can change for an existing setup):
- **Update the plugin and the MCP server together.** Since the session key, a 2.x server can't drive a 3.0 plugin and
  the other way round. Close Civil 3D, install both from the zip (`INSTALL.md`), then restart Claude.
- **Ports 8080-8089.** Each Civil 3D window with the AI connection on is a numbered session on the first free port;
  with more than one, the AI asks which (`civil3d_session`).
- **The HTTP bridge is off by default.** Set `MCP_HTTP_ENABLED=true` if something of yours called it.
- **Read-only C# is stricter.** `civil3d_query` and previews refuse commits, own transactions or locks, commands,
  saves, file writes, reflection, blocking waits and the plugin's own classes. A saved script that did any of these in
  read mode must be saved as a write script.
- **Data shortcut folders** must be inside the allowed export roots (publish) or import roots (reference): a shortcut
  folder on a network share needs `CIVIL3D_EXPORT_ROOTS`.
- **Units come from Civil 3D's drawing units**, not AutoCAD's INSUNITS: a drawing where the two disagree now reports
  Civil 3D's unit.
- **Pipe data's `slope`** is the fall toward the end as a ratio, the same sign as `slopePercent` (it was Civil 3D's
  `Pipe.Slope`, positive uphill).
- **Point import without `ifNumberExists`** always renumbers a point whose number is taken; it never overwrites or
  merges.

- **Small fixes from the 2026-12-04 live checks:**
  - The undo answer lists a measurement (stage storage, cost estimate, volumes: run and never committed) as "a
    measurement, nothing kept", not "failed". Stage storage is declared read-only, so `civil3d_tools` read runs it.
  - Pipe data's `slope` is now the same fall as `slopePercent` (a ratio, positive downhill toward the end). It was
    Civil 3D's `Pipe.Slope`, positive uphill, so one answer gave +0.094 next to -9.41. Sizing's fallback for an
    older plugin treats `slope` as the ratio it is (it was read as percent, 100 times too small).
  - Lessons come with a run or an error only when a topic appears as a whole word: "Group" inside
    `GetCatchmentGroups` or "TargetType" in a pipe refusal pulled in unrelated lessons. An error needs two topics.
  - Catchment edit (`set_catchment_properties`) *live*-checked on a temporary catchment: runoff coefficient saved,
    area 10,000 ft² for a 100 ft square.

- **Units follow Civil 3D's own drawing units (2026-12-04, *live*).** Every answer's units, the feet-only formulas
  (Manning k = 1.486, mph, cubic yards) and the design-limit scale used to come from AutoCAD's INSUNITS. A feet drawing
  with INSUNITS set to Unitless answered `"other"` and took the metric branch. Now Civil 3D's Drawing Settings unit
  (Feet or Meters) decides, and INSUNITS only refines it (US survey feet; mm, cm, dm, km in a metres drawing).
- **A refusal from the server's own checks says nothing ran.** An argument check that throws before anything is sent
  to Civil 3D used to be reported as "This call may still have run in Civil 3D". The server now records whether a call
  reached the plugin, and such an error is `not_started`.
- **Stage storage says why a table is all zeros.** A basin point with no closed contour around it (such as a low point
  on the surface's edge) now gets a note saying so. Checked live against hand-worked pits: 8,533.33 ft³ for one pit
  with `basinX`/`basinY`, 17,066.67 ft³ for both without.
- **Pipe slopes:** the `civil3d_pipe` description says `slopePercent` (fall toward the end) and `slope` (Civil 3D's
  ratio, rise toward the end) have opposite signs.
- **Live-checked (2026-12-04):** parcel edit, adding a structure and a pipe, creating and deleting a point (each
  object opened for read, only the match upgraded to write), and cost-estimate grouping of structures by family and
  size. Unlinking a job folder deletes this tool's own `folders` row, now written into the suite contract as the one
  exception to "nothing is deleted".

- **Three small fixes found while live-testing the review (2026-12-04):**
  - `civil3d_data_shortcut` publish checks that the drawing has the object before it chooses or makes the project. A
    misspelled name used to leave a new, empty project folder behind.
  - `civil3d_tools_call` and `civil3d_tools` (search mode) also run and describe the listed core tools, such as
    `civil3d_drawing`. They used to answer "No tool".
  - Pipe `check_interference` with a surface target takes `minCoverDepth` as the cover limit when `minClearance` isn't
    given. It used to be ignored. Between pipe networks it is refused, and two different values are refused.

- **Whole-repository bug review (2026-12-03).** Seven reviewers read the server, the plugin and the docs. Every fix
  below was checked against the code, and the ones marked *live* were tested in Civil 3D 2027.
  - **Corridor volumes had cut and fill swapped** (*live*: now 121,740 ft³ cut / 13,569 ft³ fill, matching the
    earthwork summary, average end area and a grid check).
  - **C# could get around the AI permission levels** (*live*: all refused now). In a query or a preview, a commit,
    an own transaction or lock, a command, a save or a file write is refused by what the code refers to, not by
    how it is spelled. Scripts may not use the plugin's own classes, reflection or blocking waits. Pause and level
    changes now also stop work already queued.
  - **Approvals:** tokens were refused through `civil3d_tools_call`, the HTTP bridge and the orchestrator for any
    action with a default value or an idempotency key. A token is no longer used up when Civil 3D can't be asked.
  - **Claude Desktop extension:** it was pinned to Session 1 (it forced `CIVIL3D_PORT`). A chosen session now
    wins.
  - **Detention basin depth was wrong for most volumes** (*live*: 18,000 ft³ → 9.03 ft, was 1.0). Stage storage
    can measure just the basin (`basinX`/`basinY`).
  - **Points:**
    - Point import without `ifNumberExists` always renumbers; the drawing's Overwrite or Merge setting changed
      existing points.
    - Inserting survey data asks before making points.
    - `acad_command` asks for any point-making command word, not just the first.
  - **Units and defaults the AI was given wrong:**
    - pipe QC slopes (percent now)
    - `set_grade` (a fraction)
    - pipe sizing velocities in metric drawings
    - text rotation (radians)
    - slope-analysis half width
    - signed section-view offsets
    - layer renames by `layerPrefix`
    - `export_to_csv` writing an empty file
  - **Also fixed:**
    - Cost estimates: an empty pay-item code matched everything; units now have to match.
    - Searches opened every object for write.
    - The orchestrator named a profile "from".
    - Practice topics skipped the job-data check.
    - An unsaved drawing matched the server folder's job.
    - Stray .json files became job databases.
    - An unreadable password opened the connection.
    - 8.3 short names and data streams in file paths.
    - NaN in an answer failed a committed write.
    - Undo counted blank steps as AI changes.
    - A few error codes.
  - **Second round (2026-12-04), not yet tested live:**
    - **Storm sewer:** STM export and import and Analyze Gravity Network use 2027's real command names
      (`_AeccExportStormSewerData`, `_AeccImportStormSewerData`, `_AeccAnalyzeNetwork`). The old ones don't exist
      in 2027.
    - **Deletes:**
      - Deleting a profile used by a corridor is refused.
      - Deleting an alignment that a corridor targets, or that has offset alignments, is refused.
      - A surface's dependents now include volume surfaces, pastes and sample line groups.
    - **Feature lines** are siteless unless a `site` is named.
    - **Corridors:**
      - A profile target name used on two alignments needs `alignmentName`.
      - New regions are checked for station order and overlap and get an unused name.
      - Erased targets are skipped.
      - A call whose targets all resolve to nothing is refused.
    - **Caps:**
      - surface sampling 100,000 points
      - point lists 10,000
      - contour levels 2,000
      - point export 50,000
      - hydrology grids, which can also be cancelled
    - **Hydrology:** the automatic watershed outlet moves down to the pit.
    - **Pipes:**
      - Box and elliptical pipes use their real height.
      - The interference list is capped at 500.
      - Diameters match within 0.1 %.
      - A network style that wasn't applied says so.
    - **Drawings and files:**
      - Saving in place is refused for read-only drawings and for files that aren't .dwg.
      - A data shortcut `projectFolder` goes through the file checks; the user's project is put back when a call
        fails.
      - Sheet sets the user has open are left open.
      - An old PDF no longer counts as published, and `plan_production_publish` takes `overwrite`.
    - **Results that weren't true:**
      - Drape verification can now fail.
      - `set_station` with no slope written is refused.
      - Catchments take `groupName` when a name is used in two groups.
      - Design limits scale to millimetre drawings.
      - Station arguments are documented as raw, with a `stationNote` where an alignment has equations.
      - Two new drawings from one template no longer share an identity.
      - Large shortened answers pass every tool's output check.

- **From the review of arihov/civil3d-mcp-bridge (MIT): bugs it showed, fixed, and its design checks, built.**
  - **Minimum radius:** `civil3d_qc check_alignment` used a "rough" radius with e + f fixed at 0.118, about twice too
    strict (80 km/h: 427 m against AASHTO's 229 m), so good curves were flagged. It now uses AASHTO 2018's side
    friction table and `maxSuperelevation` (percent, default 8).
  - **Grouped alignment entities:** the alignment check now reads every piece (spiral-curve-spiral,
    curve-line-curve, ...) per sub-entity, so a group no longer reads as radius 0.
  - **New alignment checks:** with `designSpeed`, broken-back curves (a tangent between same-direction curves shorter
    than `brokenBackSeconds`, default 6, of travel). With `minReverseTangent`, short tangents between reverse curves.
  - **Profile grades are in percent:** `check_profile`'s `maxGrade` was a fraction, which nothing told the AI, so 6
    for 6 % found nothing. It is now percent.
  - **New profile checks:**
    - `minGrade` (drainage)
    - AASHTO's minimum vertical curve length with `designSpeed`
    - grade breaks with no vertical curve above `maxGradeBreak` (default 0.5 %), skipped on ground profiles
  - **Results say what was checked:** each check's answer carries `criteria`, with what was checked and on what basis.
  - **Station equations:** they were set "decreasing" whenever the ahead station was lower than the back one, so an
    ordinary overlap equation made stationing count down. The direction is now explicit (`direction`, default
    increasing), and the equations are read back in the answer and in `civil3d_alignment get`.
  - **Superelevation runoff:** `design_check` checked only the maximum slope and refused the length checks. With
    `laneWidth` (and `lanesRotated`) it now checks each transition's runoff against AASHTO 2018 Eq. 3-23 and its
    tangent runout against Eq. 3-24, using the critical stations Civil 3D calculated. Leaving the switches out no
    longer throws.
  - **Superelevation set_station:** it couldn't add normal crown, level crown, reverse crown or full super stations,
    because Civil 3D needs to know whether each belongs to the curve's entry or exit (found while testing live). It
    now takes `region` (entry or exit).
  - **Average end area:** new `civil3d_quantity_takeoff earthwork_by_sections` computes cut and fill along an
    alignment between two surfaces, with no sample lines.
    - Sections are sampled exactly at every triangle edge and split where ground and design cross.
    - Answers include volumes, cumulative totals and mass ordinates, with cut and fill factors.
  - **Volume method:** `volume_calculate` accepted `average_end_area` and `prismoidal`, then answered with the TIN
    volume under that name. Those methods are now refused, naming the new action.
  - **Earthwork summary:** `earthwork_summary` sent a station interval of 50 when none was given, which the plugin
    refuses, so every call failed. It is now sent only when given.
  - **Corridor surfaces:** new corridor surfaces get an outer boundary at the corridor's extents, so their areas and
    volumes no longer include ground across the gaps.
  - **Point numbers:** creating points with a `startNumber` now checks every number is free first, before you are
    asked, and refuses with `CIVIL3D.CONFLICT` instead of a raw Civil 3D error. An entry that isn't an object is
    refused rather than skipped.
  - **DMS text:** azimuths printed as DMS could show 59'60.0" and 360°; seconds now carry and 360 wraps to 000.
  - **Units the AI is now told:**
    - COGO directions are azimuths in decimal degrees clockwise from north.
    - A positive offset is to the right (checked live).
  - **Stopping sight distance:** grades beyond ±20 % are refused; at -34.8 % the formula divided by zero and then
    went negative.
  - **Claude Desktop config backup:** the installer's backup from before the first install is no longer overwritten
    by later installs.
  - **Stale comments:** comments that said only one Civil 3D window can connect are corrected.

- **Ribbon: centred rows and an About button.** Every row of the Civil 3D MCP tab is now centred in its panel (the
  ribbon has no alignment setting, so each row gets an empty spacer of half the spare width, worked out again when a
  row's text changes). A label with a status dot is given room for the dot, its gap and its text, so "AI may: Edit +
  C#" no longer wraps. The new **About** button (and the `C3DMCPABOUT` command) shows the version, the maintainer,
  the projects it is built on and the MIT license word for word; a test keeps that text the same as `LICENSE`. The
  project names and the repository address are links that open in the browser.

- **From the review of shtirlitsDva/cad-mcp (no license: ideas only, nothing copied): bugs it showed, fixed.**
  - `civil3d_drawing selected_objects_info` cut the selection at 100 without a word, so 500 selected read as 100. It
    now answers `{ objects, total, returned, truncated }`, each row with its layer, and a block reference is named by
    its block (a dynamic block by its real name, not `*U12`). The orchestrator's context also carries `selectedTotal`.
  - A read could start while a modal dialog was open (in the first 1.5 s, with no command running) and run inside the
    dialog; it now waits, and refuses after 1.5 s naming the dialog, as before.
  - A script's `Console.Write`/`WriteLine` output was lost; it now comes back with `Print` output.
  - Property sets (`Autodesk.Aec.PropertyData`) can be used in scripts: the assembly, which Civil 3D loads late, is
    loaded before a script compiles.

- **From the review of Jjo37/new-acad (MIT): bugs it showed in our code, fixed.**
  - Time of concentration: `tr55_sheet` and `nrcs_lag` were 60 times too small (the formulas give hours; they were
    reported as minutes and divided by 60 again).
  - Label sets never applied: Civil 3D 2027 has no `LabelSetId` on alignments or profiles. An alignment's label set is
    now imported; a profile's is built item by item as label groups in each of its profile views. `label_add
    labelType=station_labels` adds major (and minor) station labels every `increment`. The QC "no label set" check
    flagged every alignment; `label_list` now also finds profile and surface labels.
  - Parcel perimeters and corners were always empty (no `Perimeter`/`BaseCurve` on 2027): the perimeter is now the
    parcel's own curve length, arcs included.
  - The pipe minimum-slope check failed every pipe drawn against the flow (it compared the signed slope).
  - Arguments accepted and silently ignored: an offset alignment's `labelSet` is now applied; the earthwork summary
    refuses `stationInterval` with its other station options; sight distance refuses standards other than AASHTO
    (only AASHTO values are built in); detention basin `surfaceName` and data shortcut `description` are reported as
    ignored. A new test checks that every argument sent to the plugin is read there.
  - The README named 12 tools that don't exist; a new test keeps its tool names and section counts honest.
  - Opening or starting a drawing with none open waited 30 s and then said a command was running; it now works, and
    other requests with no drawing open fail at once with `CIVIL3D.NO_DRAWING`.
  - Smaller: duplicate assembly and pressure network names refused with `CIVIL3D.CONFLICT`; a rim on a non-junction
    structure explained; pressure network parts no longer double counted; the plain-language router no longer reads
    labels inside other words ("alignmentName:", "stop", "comparison surface"); an error answer Civil 3D couldn't tie
    to a request no longer waits out the timeout; a read for a caller that has gone is skipped; answers keep "°", "<"
    and accented names instead of `\u` escapes; the generic property reader never reads `IsEditable` (it crashes
    Civil 3D on a profile).
- **From the same review: features worth having, written for this repository.**
  - `civil3d_surface add_contours_from_objects`: contour polylines (by handle) as surface data; objects at elevation 0
    are left out and listed.
  - `civil3d_profile add_pvis`: several PVIs with vertical curves in one undo step, every row checked first.
  - `civil3d_corridor surface_add`: a corridor surface from chosen link codes (with a warning for "every code", whose
    area means nothing).
  - `civil3d_drawing summary`: a whole-drawing picture (types, layers, Civil 3D objects, xrefs, layouts) within a byte
    budget, listing what was trimmed.
  - Big answers: at most about 48 KB inline (`CIVIL3D_MAX_INLINE_KB`; it was 2 MiB, and Claude Code refuses a tool answer over about 25,000 tokens); longer lists are cut to a
    prefix and `cutLists` says what each kept and had. The new `civil3d_report` lists kept answers and pages through
    them.
  - A failed call carries the lessons its message mentions, and a note when the same call keeps failing the same way.

- **Second pass over HorizunGroup/horizun-civil3d-mcp: our own bugs it showed, fixed.**
  - Geometry edits of a data-shortcut reference (surface points, breaklines, boundaries; alignment tangents, curves,
    spirals, station equations; profile PVIs) are refused with `CIVIL3D.READ_ONLY_OBJECT` and a plain reason: the
    edit would be lost at the next sync. Any object opened for write is first checked for a locked layer or an owner
    that is an xref or a block definition, instead of failing with Civil 3D's eOnLockedLayer.
  - Labels: `civil3d_standards label_list` shows each label's text components, and the new `label_set_text` sets or
    clears a component's text override (it was read late-bound and came back empty). Adding a label opens the
    labelled object only for read, so labelling a data-shortcut reference works.
  - `civil3d_point group_update` takes `addNumbers`, which adds to the include list and keeps the members;
    `includeNumbers` replaces it (and the answer now says what it was before).
  - Sample lines made by `civil3d_section` get section data: the sources are set to update dynamically and each new
    section is computed inside the same write; the answer counts sections with points.
  - Sampling a surface (`get_elevation_along`, sample points, transects, grids) keeps the samples off the surface
    as rows with `status: "outside_surface"` and counts them, instead of failing or dropping them.
  - `civil3d_drawing save` with `copy` writes a copy without renaming the drawing or clearing its unsaved mark, and
    every save is checked on disk.
  - Data shortcut publish associates the drawing with the working project first and reports published only after
    checking it is there.
  - `civil3d_plan_production sheet_view_create` turns the new viewport on even when its layout isn't the current tab
    (Civil 3D refused with eNotInPaperspace and the viewport stayed off).
  - `civil3d_health` shows `aiPermissions` and `passwordRequired`: its response schema dropped them, so the AI never
    saw the ribbon's permission level.
- **Second pass: features worth having, written for this repository.**
  - `civil3d_surface`: `add_breaklines_from_objects` (drawing objects by handle; standard, proximity or
    non-destructive), `add_boundary_from_object` (a closed outline; outer, hide, show or data clip), `paste` (refuses
    itself, volume surfaces and loops) and `set_analysis` (elevation or slope bands by ranges or a count, slopes in
    percent or ratio; warns when the style hides them).
  - `civil3d_grading feature_line_elevations_from_surface`: drapes a feature line on a surface, adding points where
    it crosses triangle edges by default; points off the surface keep their elevations and are counted.
  - `civil3d_corridor target_mapping_set`: targets can be feature lines (by name) and polylines (by handle; "polyline"
    was offered before but never found), a target can be picked by `targetIndex` or narrowed by `subassemblyName`
    (a name shared by the left and right lanes set both), and a target object of the wrong kind is refused.
  - `civil3d_alignment create` takes `radii` (one per interior point, null for none) or one `radius`; the curves are
    checked to fit their tangents before anything is drawn, and added as free curves.
  - `civil3d_profile create_from_surface` takes `offset` and a station range: an EG profile along a ditch or edge.
  - `civil3d_plan_production sheet_view_create` takes `alignmentName` and `station`: the viewport is centred on that
    station and twisted so the alignment runs left to right (`rotateToAlignment: false` keeps north up).
  - `civil3d_coordinate_system georeference_report`: longitude and latitude, convergence, grid scale factor,
    elevation factor and combined factor at a drawing point (`geoidSeparation` for the exact elevation factor).

- **From the review of HorizunGroup/horizun-civil3d-mcp (Apache-2.0), written for this repository:**
  - **Writes are re-read after the commit.** A write registers what it promised (`PostCommitVerification.cs`), and
    after the commit the plugin re-reads it in a new transaction: the answer gets `verified` (match / partial /
    mismatch, every check with requested and actual values; no checks is "unverified", never a pass) and
    `verificationWarning` when the drawing doesn't hold what was asked (seen live: a manhole asked for rim 108.99
    kept 112.26). Wired into structures (rim, depth, name), pipes (name, connections, size), alignments (name,
    geometry, layer, style), PVIs, surfaces (name, point count), corridors, subassemblies and sites; any answer that
    names a `handle` is checked to still exist.
  - **AI Permissions on the ribbon:** Read only / Edit / Edit + C# and Pause AI, enforced in the plugin for the AI's
    requests only (`AiPermissions.cs`). Read only refuses every drawing change; Edit refuses C# that writes, saved
    write scripts and `acad_command` (previews and reads still run); Pause leaves only health. Default Edit + C# (as
    before). Saved for the Windows user; a damaged settings file falls back to Read only. Health shows `aiPermissions`.
  - **`civil3d_qc action=audit_drawing`:** units, coordinate system, unresolved xrefs, stale or broken data-shortcut
    references and out-of-date surfaces and corridors, for every Civil 3D object kind; unreadable parts are reported as
    unknown, never as fine.
  - **`civil3d_surface action=deviation_check`:** as-built versus design: built minus design at each sample, pass/fail
    against a tolerance, mean, MAE, RMSE, standard deviation and the worst samples. The built side is a built surface,
    a COGO point group (only read) or shots typed in; samples off a surface are counted as missing with the reason.
  - **Approval refusals say which binding broke:** already used (spent tokens are remembered), expired, issued for
    another action, which arguments were added, left out or changed, or another drawing.
  - **`npm run test:live-fixture`:** builds a drawing with hand-worked answers (two planar surfaces, a straight
    alignment, its profile) through the tools, then checks every answer: statistics, elevations, cut/fill (fill 833.333,
    cut 5833.333), the as-built check, verification, approval refusals, ignored arguments, the audit and the picture.

- **Gaps the test drawing found, filled:**
  - `civil3d_corridor action=create`: a corridor along an alignment and its profile with one region of an assembly
    (default the whole alignment, every 25 units); `targetSurface` aims every daylight target at a surface,
    `corridorSurface` adds a corridor surface from the Top links (`surfaceLinkCode`). It commits the corridor, then
    starts the rebuild job (a rebuild inside the creating transaction left a new corridor out of date with an empty
    surface); the answer has the job id.
  - `civil3d_parcel action=create_site`: parcels need a site, and a drawing from a template often has none; the
    "site not found" message now says so.
  - `civil3d_pipe action=catalog_list` also lists the pressure parts lists (`pressurePartsLists`, with the pipe,
    fitting and appurtenance names the pressure actions take); before, "Water" could only be found with C#.
  - `civil3d_drawing view_image` picks the picture size that gives the area the most pixels and crops the blank page
    around it: a 3:1 window came back as a mostly white 1.3:1 picture.

- **Fixes from building a "test everything" drawing live** (every object kind, through the dedicated tools first):
  - Create tools use the drawing's own Civil 3D defaults when no style or layer is named: the style its feature
    settings name (alignment "Proposed", its label set, profile, profile view and band set, surface, section view)
    and the object layer of its drawing settings (C-ROAD, C-ROAD-PROF, C-ROAD-PROF-VIEW) when that layer exists.
    Before, the first style in the list was taken (an alignment came out "Intersection Basic" on layer 0).
    `civil3d_profile view_create` takes `layer`.
  - `civil3d_assembly create_subassembly` hooks a new subassembly onto the outer top point of the last one on that
    side, like clicking the marker in Civil 3D (a ditch after a lane); before, every one started at the baseline and
    they overlapped. `attach: "baseline"` keeps the old behaviour. Names read "BasicLane - Left" instead of carrying a
    GUID.
  - `civil3d_profile add_pvi` adds a PVI before the profile's first one (Civil 3D refuses those) by prepending a
    tangent, finds a duplicate at the profile's start (Civil 3D's PVI list can lag right after a change), and turns
    Civil 3D's "Value does not fall within the expected range" into a message that says why.
  - Arguments an action doesn't take are named in the answer (`ignoredArguments`) instead of being dropped without a
    word. `civil3d_pipe add_structure` takes `structureName` and `add_pipe` takes `pipeName` (the names their get_*
    actions use; `structureName` was ignored and the manhole got Civil 3D's default name), and the schema says
    add_structure's `sumpDepth` is the rim-to-sump height.
  - The change list of a write counts the parts of other objects (dimension, table and pipe-part graphics, block
    definitions, vertices, attributes) as `inside` and new anonymous blocks as bookkeeping, instead of listing them as
    added: a 7-dimension edit showed 66 "added" lines.
  - A compile error from a namespace hiding a type (CS0118, e.g. `Subassembly`) gets a hint with the type's full name.
  - A mismatched approval token says it is now used up and that every argument counts.

- **Search mode for a smaller tool list** (idea from ctrlxbruce/Autocad-Civil3D-MCP, MIT; `src/tools/toolSearch.ts`):
  with `CIVIL3D_TOOL_MODE=search` the server lists only the everyday tools plus `civil3d_tools` (search by words,
  describe a tool's inputs, run read-only actions; annotated read-only) and `civil3d_tools_call` (run any action;
  annotated destructive, so the client can still ask). Measured: 12 tools and about 9,000 tokens per chat instead of 44
  tools and about 45,000. Hidden tools run through the same handlers, so validation and approval are unchanged. Off by
  default.

- **The AI's undo takes back only the AI's own changes** (approach from ctrlxbruce/Autocad-Civil3D-MCP, MIT,
  `UndoGuard.cs`): every AI run in command context is recorded as one undo step per drawing. The list ends, and
  `civil3d_drawing action=undo` refuses, when the user worked after it: a command, Ctrl+Z, or now also an edit made
  without a command (Properties palette, grips, layer palette), which the old check missed. It also refuses a change
  that ran AutoCAD commands (unknown undo effect) and more changes than the AI made, and it counts a failed run's
  empty undo step. `steps` now counts the AI's changes, and the answer says which ones were undone.

- **"Busy" within about 1.5 s while a dialog is open** (idea from ctrlxbruce/Autocad-Civil3D-MCP, MIT): any modal
  window (Win32, WinForms or WPF) disables Civil 3D's main window, which the plugin now checks
  (`WaitingDialog.ModalBlocker`). A request waiting for Civil 3D is refused with `CIVIL3D.HOST_BUSY` naming the window
  after 1.5 s instead of after the 30 s idle wait, and work that never started is taken back so it can't run later.
  Health's `waitingDialog` sees these windows too.

- **`acad_command` closes three holes** (idea from ctrlxbruce/Autocad-Civil3D-MCP, MIT): it checks every word it
  sends, not only the command name (once a command ends, later answers run as new commands); it refuses the external
  commands of the `acad.pgp` Civil 3D uses (DEL deletes files; DIR, EDIT, TYPE, NOTEPAD, EXPLORER, ... run Windows
  programs) and aliases of blocked commands, read from that file; and neither it nor a script may change SECURELOAD,
  TRUSTEDPATHS, TRUSTEDDOMAINS, LEGACYCODESEARCH or ACADLSPASDOC (`AcadCommandGuard.cs`, `AcadPgpFile.cs`).

- **Session key: only the MCP server can drive Civil 3D.** Turning the AI connection on now makes a random key and a
  session file in the Windows user's own profile (`%LOCALAPPDATA%\Civil3DMcpPlugin\sessions`, the plugin's
  `SessionAccess.cs`). Every request must carry the key; without it the plugin answers only a limited health reply
  (`CIVIL3D.AUTH_REQUIRED` for anything else). The MCP server reads the file by itself. Before, any program or
  Windows user on the PC could send C# to Civil 3D on port 8080. `CIVIL3D_MCP_REQUIRE_KEY=0` turns it off for an old
  server.
- **Several Civil 3D windows at once.** Each window that turns the connection on takes the first free port of
  8080-8089 and is a numbered session, shown on the ribbon ("Session 2 - port 8081") and in `civil3d_health`. New
  `civil3d_session` (`list`, `use`): one session is used automatically; with several the call is refused, nothing
  sent, until the AI asks the user which. Approval tokens are bound to the session as well as the drawing.
- **Optional password on the ribbon.** A **Password (optional)** panel: a text box (Enter sets it and empties the
  box), **Password: ••••** with **Show/Hide**, and **Clear**. With a password set, an AI must unlock the session once
  (`civil3d_session action=unlock`, plugin method `unlockSession`); the session answers a grant the server sends with
  every later request. Five wrong tries block unlocking for a minute; changing or clearing the password, or turning the
  connection off, revokes every grant. Kept encrypted for the Windows user (DPAPI). Without one, nothing changes.
- **The command line shows AI activity**: `[AI] An AI assistant is working in this Civil 3D (session N).` after a
  quiet spell, plus unlocks and wrong passwords.
- **The local HTTP bridge is off by default** (`MCP_HTTP_ENABLED=true` starts it); nothing in the normal setup uses it.

- **Long runs are safer** (ideas from a survey of other Civil 3D MCP servers, chiefly nezolder/civil3d-mcp-roslyn,
  MIT; re-implemented for this code):
  - A `civil3d_execute` run (or a saved write script run) that goes past its time limit, or whose caller has gone,
    is rolled back right before the commit, even when one long Civil 3D call kept the script from stopping sooner.
    Before, it committed after the AI had already been told it timed out, so a retry ran the change twice.
  - `civil3d_execute`, `civil3d_query` and `civil3d_script action=run` take `timeoutSeconds` (1 to 1800) for a known
    long job; the server waits that long plus 45 s, so the answer is the plugin's, not a timeout of its own.
  - `await` in a script is refused before anything runs: on Civil 3D's main thread it can freeze Civil 3D for good.
  - Every failed tool call carries `outcome`: `not_started`, `failed` (Civil 3D answered with an error; a single
    change is rolled back) or `unknown` (no answer). For a drawing change the message says what to do next, and for
    `unknown` to check the drawing and never just resend.
  - `civil3d_health` (and `C3DMCPSTATUS`, and the long-call log lines) show `currentStage` of the running call:
    waiting for Civil 3D to be idle, waiting for the command to start, running script, committing, plotting sheet
    N of M.
  - Compile errors list hints: the closest members of the type for a misspelt member, the namespace that declares a
    type the script didn't import, and the closest Autodesk type names for a misspelt type.
- **Safety switches for writes**: `civil3d_execute` and `civil3d_script action=run` take `requireSaved` (refuse with
  `CIVIL3D.DRAWING_NOT_SAVED`, nothing run, while the drawing has unsaved changes; zooming doesn't count) and `backup`
  (copy the saved DWG to `%LOCALAPPDATA%\Civil3DMcpPlugin\backups` first, never next to the drawing; an unchanged file
  isn't copied again; newest 5 copies per drawing kept, `CIVIL3D_BACKUP_KEEP`). The answer's `safety` block names the
  backup. A write's `description` is shown on the Civil 3D command line (`[AI] ...`) before it runs.
- **What a write changed**: `civil3d_execute` and saved write-script runs return `changes`: the objects added,
  modified and erased, counted by type and the first ones named (handle, type, layer, name; `changeItems` 0-100,
  default 10), read back from the drawing after the commit, so a script that says "done" but changed nothing shows.
  Tables, dictionaries, layout blocks and draw-order lists are counted apart as bookkeeping.
- **Requests that keep nothing no longer mark the drawing modified**: AutoCAD raised DBMOD after a rolled-back
  `civil3d_query` or preview and after a `view_image` plot (seen live: 0, then 1, then 5), so the drawing asked to be
  saved and `requireSaved` refused. The plugin now puts the mark back to its earlier value when nothing new is left
  (`ModifiedMarkGuard`, through AutoCAD's own `acdbSetDbmod`, looked up in `Civil3DCompatibility`).
- **Preview**: `civil3d_execute` with `preview: true` runs the code with write access and rolls everything back; no
  approval needed. `changes` lists what it would add, modify and erase. Commands, saves, file writes, opening drawings
  and system variables are refused in a preview, as in `civil3d_query`.
- **The AI can look at the drawing**: `civil3d_drawing action=view_image` returns a PNG of the current tab (what the
  view shows, the extents, or a window), plotted through `PublishToWeb PNG.pc3` with the PDF publisher's safeguards,
  sent as an MCP image. It changes nothing and adds no undo step.
- **API lookup**: `civil3d_script action=api` lists the Autodesk types and members a script can call, from the script
  engine's own compiler symbols (`query="Alignment StationOffset"`, `type`, `inherited`, `limit`), so the AI can check a
  member without trial compiles; scripts can't use reflection to find this out.

- **Job lessons.** Lessons for one job only (how its deliverable is built, the user's method and corrections) now
  live as Markdown documents in the job's `Job Lessons` folder, `<shared folder>\projects\<job>\Job Lessons\`,
  instead of one-line notes in the job database or the User Knowledge folder. `civil3d_project_notes` gains
  `lessons`, `lesson_read` and `lesson_write` (the previous version of a replaced lesson is kept in
  `<name>.backups\`); `overview`, `list`, `search` and the first-result briefing list them. The server instructions
  and `working_safely_in_civil3d` tell the assistant to read the ones that apply, to save a job-only lesson there, and
  not to also make a general lesson or skill from it unless the user asks.

## v2.5.0 — 2026-11-12

v2.4.1 (below) was never released on its own; this release includes it.

- **Six bugs found by a full read of the code and reproduced in Civil 3D 2027 on a blank drawing:**
  - `civil3d_point group_delete` erased the point group object, which left a null slot in the drawing's point groups:
    `list_groups` and every lookup of a group by name then failed with `eNullObjectId` until the drawing was
    reopened. It now removes the group through the collection, and the group walks skip such a slot.
  - `civil3d_workflow pipe_network_design` sized pipes without the default Manning's n and velocities (n was NaN) and
    reported the existing size as large enough: 8 cfs at 1% in a 12 inch pipe came back as "no change" instead of 18
    inch. The defaults now apply to a workflow call too, and sizing refuses an n that isn't a positive number.
  - `civil3d_grading feature_line_create` filled in elevation 0 for a point without `z`, although the plugin refuses
    such a point on purpose. `z` is now required.
  - `civil3d_surface volume_report` (detailed) said "Cut exceeds fill" for a positive net volume. Net is fill minus
    cut, so it now says "Fill exceeds cut".
  - `civil3d_orchestrate` computed "45 mph" as 45 km/h (180 ft of stopping sight distance instead of 360 ft). The
    unit a request names is passed on; with none, the drawing's units decide. Its detention route no longer sends a
    10 by 1 basin bottom and freeboard whatever the drawing's units.
  - The `add_contour_labels_in_clear_spots` skill's script never tested a spot against its obstacles, so labels
    landed on linework and other annotation. The test is back.

- **Bug pass from the code review (plugin and server).** Highlights:
  - Safety: `civil3d_point transform` with no point numbers or group refuses unless `allPoints: true`; scale and
    rotation turn about `baseX`/`baseY` (required). Point numbers must be positive integers. Exports can't write into
    the shared knowledge folder; held export folders can no longer be swapped for a link. Data shortcut sync and the
    Storm and Sanitary Analysis dialogs run inside the host gate (one undo step, the call waits; new
    `CIVIL3D_DIALOG_TIMEOUT`, default 30 min). A dry run of `project_reference_setup` no longer saves.
  - Approval follows what a call does: dry runs, `applyChanges` off and calls without `outputPath` need no token;
    file-writing `material_cost_estimate`, `corridor_qc_report` and `open_storm_sanitary_analysis` do. New error codes
    `CIVIL3D.APPROVAL_REQUIRED` / `CIVIL3D.APPROVAL_INVALID`; bad arguments and unknown actions are
    `CIVIL3D.INVALID_INPUT` with a readable message. Actions Civil 3D 2027 can't do are refused with
    `CIVIL3D.API_ERROR` before approval; the grading group/grading tools and `feature_line_to_grading` are removed.
  - New: `civil3d_alignment add_curve`, `civil3d_superelevation design_check`, quantity takeoff `corridor_volumes`
    and `material_lists`; `cogo_curve_solve` takes any two of radius, delta, length, tangent, chord.
  - Units: metric drawings get metric answers and defaults (detention, parcels, cost, QC design speed, pipe
    hydraulics, K values, sight distance). The HGL follows the network's branches to each outfall.
  - Fixes: surface QC no longer flags every surface "rebuild required"; profile entity numbers match `get` (by
    station); profile station labels, pressure pipe resize by `newDiameter`, sheet view scale picks a model viewport;
    endless loops on a zero interval/spacing refused; empty sample lists no longer give Infinity; corridor region
    `frequencyAtKneePoints` replaced by `frequencyAlongProfileCurves` (+ `frequencyAlongSpirals`);
    `civil3d_sheet_set_create` takes `outputPath`; `civil3d_surface_volume_calculate` offers only working methods.
  - Server: orchestrator sends names filled from the selection; skills are written under a lock; unknown
    `CIVIL3D_LOG_LEVEL` falls back to info; schema tests use the real schemas.

- **The daily import ends with a paste-in:** the `daily_field_import` skill's last step gives a ready-to-paste summary
  of the day's work for the job's daily field report, every time, worded like the latest filled-in reports; the job's
  own wording lives in its project notes.

- **A job's overview counts removed files as removed:** files no longer in the job folder (props `gone` on them, or
  on the file they were found in) are counted as `gone` in `civil3d_project_notes action=overview`, not under the
  status they kept. A deleted folder of files the analyzer never read showed as tens of thousands "pending".

- **Section points are only the ones drawn:** Civil 3D also hands back points past a section's real ends that are never
  drawn, across the whole sample line, and even on a section where the surface has no data at all (17 points on one
  real section that draws nothing). `get_section_data` and `view_export` now keep only the points between the
  section's left and right offsets, which matched the sampled surface and the drawn section exactly on real drawings,
  and a section with no data gives none. The export says how many sections had no data.

- **Saving no longer moves the view:** a save touches objects all over the drawing, and the view then zoomed out to
  show them all, undoing the zoom to the area just worked on. Once that took in something at 0,0 the view went
  1.9 million ft wide. `civil3d_drawing action=save` now leaves the view where it is.

- **The "create points?" window says more:** under the short summary, a collapsed "Details" section shows the drawing
  the points would go into and what the AI is doing: for a saved script its description, the values it was run with
  and its code; for code written on the spot its description, values and code; for points typed in, the first 25 of
  them. The summary line stays as it was.

- **The window says "delete points" when the AI deletes points:** a script that deleted points and added group ids to
  a list asked "create points?", because any `.Add(` in a script that used CogoPoints counted. Now an Add or a Remove
  counts only on the point collection itself (or a variable holding it), handing the collection to other code still
  asks, erasing a CogoPoint counts as deleting, and the window's title and wording say create, delete, or both.

## v2.4.1 — 2026-11-01

From a review of the code against Project Analyzer and Civil 3D's own API list, then a day of live testing in Civil 3D
2027 (docs/LIVE-TEST-PLAN.md), which found most of what follows.

- **Tools that failed on every use now work:** a named style or parts list was always refused, because style names read
  as empty; volumes between two surfaces, and so earthwork and cost, failed for want of a document lock; listing pipe
  networks failed; the parts catalog was empty; `sample_elevations` couldn't get past its own schema; a second sample
  line group on an alignment always failed; profile views, offset alignments, labels, stock subassemblies, viewport
  scale and corridor region add, region delete and targets didn't work.

- **Three tools that said Civil 3D couldn't, and it can:** data shortcuts now publish and reference through
  `DataShortcutManager` with no window, and can make a new project. `stage_storage` measures the surface's contours and
  stops at the rim. `resize_pressure_pipe` swaps the part.

- **Long ground profiles no longer freeze Civil 3D:** a ground profile has a piece for every surface triangle it crosses,
  and `stopping_distance_check` re-read them all at each station: 20 minutes frozen on a 6.5 mile road, which looked like
  a crash, and now 1.1 s. `check_profile` went from 34 s to under a second and `sample_elevations` from 6 s to 0.6 s.
  `check_profile` now reports a steep tangent once, not at both ends. A timeout says Civil 3D may still be working.

- **What a real job drawing found:** tried on a 105 MB drawing with an 852,000 point volume surface, ten surfaces and 1,463
  points, every read took under a second but one 11 s volume. `check_surface` failed on an empty surface, and volumes with
  one said only "Fail to create a surface": both now say what's wrong. Volume surfaces report their triangles. One
  station's section came to 197,000 characters, so `get_section_data` returns 200 points per surface unless told
  otherwise, and `point list` 500. `assembly list` said no assembly was used by any corridor. A section whose source
  surface had been removed lost the whole station's answer, and a volume between surfaces that don't overlap said only
  "Fail to create a surface"; both are handled. `civil3d_health` names a window Civil 3D is waiting on.

- **Corridor targets are proven:** a lane set to follow an offset alignment moved from 12 ft to exactly 20 ft.

- **A long call can't look like a crash:** native Civil 3D calls can't be stopped, so a long one can't be cut short, but it
  no longer goes unexplained. `civil3d_health` answers within seconds during a freeze, where it used to hang, and says
  what's running. New requests are refused at once while a call has run past a minute, naming it, rather than timing out
  behind it. The plugin log notes a long call every 30 s, with the memory left. New work is refused when under 300 MB of
  commit stays that low for 6 s, because running out is what took the PC down before; a brief dip is only Windows about
  to grow its page file.

- **One huge answer can't end the session:** an answer sent as text and as structured content could pass the client's
  10 MiB limit, which drops the connection. Past 2 MiB the caller gets the answer's shape and where the rest is kept.
  `profile get` lists the first 500 entities unless told otherwise, in station order.

- **Curve types were wrong:** every symmetric parabola was reported as asymmetric, because "ParabolaSymmetric" has
  "asymmetric" in it, and every circular curve as a tangent.

- **Survey is real now:** the old tools called something that doesn't exist, so they said "not initialized" even with
  survey data there. `civil3d_survey` now goes through Civil 3D's survey COM interface: make a database in feet, survey
  feet or metres, networks, control and non-control points, setups with their shots, figures, and insert a figure or
  network into the drawing as one undo step. Lengths and coordinates are in the database's units (COM holds metres, so a
  foot entered as it stands landed 3.28 feet out), and a read no longer misses the write before it. Network adjustment
  and LandXML import have no call in the interface and stay in the Survey tab.

- **More tools that said Civil 3D couldn't:** `coordinate_system transform` works between any two systems by code, and
  `info` gives the projection's numbers, matching a hand calculation of Florida East to 0.00003 ft. `get_catchment_flow_path`
  reads the path and its segments. Pipe data has real inverts. `sheet_set_list` finds the .dst files beside the drawing,
  and `sheet_get_properties` reads one. `data_shortcut_create_reference` is real, and `superelevation set_station` enters
  a reviewed table one critical station at a time. `sheet_set_title_block` and `plan_profile_sheet_update_alignment` now
  say why they can't, rather than looking for sheet sets inside the drawing.

- **Shortcuts right after a start:** a remembered project wasn't loaded until another drawing was opened, so publishing
  failed with "Unknown error". Setting the working folder loads it. `coordinate_system info` no longer fails on a drawing
  with no coordinate system (Civil 3D answers "."), and `list_pressure_networks` no longer counts everything twice.

- **Grading groups say what's true:** neither .NET nor COM reaches them, so `group_list` found none and the others said
  "not found" even with groups in the drawing. `group_list` now counts gradings, and the rest refuse and name what to use.

- **Answers checked by hand:** tools were run on objects solved on paper, in feet and in metres. Stopping sight distance
  used an old friction formula (842 ft at 70 mph; AASHTO's is 730), and passing was six times stopping (5,054 ft; AASHTO's
  is 1,200): both now match the published tables. Every catchment tool found nothing, because it called a method that
  doesn't exist. Metric cost estimates converted to cubic yards, so a price per cubic metre came out 31% high.
  `calculate` follows the drawing's units when given none. `drawing new` accepts Civil 3D's own template folder.

- **A sweep of every tool (about 500 calls on a live drawing):** `watershed_add` now runs Civil 3D's analysis, through
  COM, and lists the regions. `sheet_set_create` makes a real `.dst` with a sheet for each layout,
  `sheet_add` adds one, `sheet_set_get_info` reads a set back by path, and `sheet_set_export` publishes it to one PDF in
  order. A set with sheets in other drawings is refused by name, since only the active drawing can be plotted. Fixed: `create_3dpolyline` failed on every call; every named band set
  failed; `pressure_network_lengths` and pipe length failed on every pressure pipe; `parcel_areas` had no perimeter;
  QC called every spiral-curve-spiral invalid twice over; slope analysis failed where a profile stops short of its
  alignment; a volume between a surface and itself gave a raw error; a second network of a name became `Name (1)`; a
  zero-length pressure pipe was accepted; `data_shortcut_create` opened a window that stopped every request, and did
  so from a dry run too; the data shortcut workflows reported success for a window nobody had answered, and for a
  shortcut that didn't exist. Unmatched pay items are now listed, and two empty codes no longer count as a match. Approvals
  take the action names tools show (`run`), not only the inside ones (`script_run`).

- **Parcels can be made:** `create` works, through Civil 3D's COM interface, since the .NET API has no call for it. It
  takes corners, a polyline, or a line across a parcel to split it. It's one undo step, and lines that close no area
  are taken out again. `lot_line_adjust` said "attempted" with nothing changed; it now says Civil 3D has no API for it.

- **The point window closes after 50 seconds, not 60:** an unanswered window lost the race with the client's own
  60-second limit, and the AI saw a bare "Request timed out" rather than the refusal.

- **`stopping_distance_check` checked nothing:** it looked for "curve" in a class name, and Civil 3D's are
  `ProfileParabolaSymmetric` and `ProfileCircular`, so every profile came back compliant. It also read mph as km/h, held
  sags to the crest limit and worked K 100 times too small. A speed with no units now follows the drawing.

- **Wrong answers put right:** sight distance K (3.7 and 8.5 at 30 mph, now 19 and 37), tangents QC called zero-length,
  pipe inverts (they were centerlines), pipe cover (0 for every pipe), K in profile QC, point totals, surface profiles
  called layouts, entities out of station order, superelevation reported on curves with none.

- **Safer:** a duplicate point number no longer opens a window that stalls every request (`ifNumberExists` decides, and
  a window waiting for an answer is named in health, command_line and busy errors); UTF-8 point files keep their
  characters; an alignment a corridor uses can't be deleted; the script sandbox blocks reflection on any receiver; a
  misspelled layer is refused everywhere; a surface name in use is refused rather than made "EG (1)".

- **Redo works:** reads now use open-close transactions, which leave Civil 3D's redo list alone. A script run between
  undo and redo still empties it. An approval now covers a call whose points leave z to its default. `new` starts from
  the normal template, not an empty one. Errors Civil 3D raises say "Civil 3D refused this" and give its reason.

- **Pipes where they belong:** `add_pipe` between structures laid the pipe at rim height, and the connection dragged the
  structures to it. Its invert now sits on each sump, and the structures stay put. A rim you give holds on a network with
  a reference surface. `add_pipe` and `add_structure` take a `name`.

- **The sandbox reads what a script compiles to,** so `using F = System.IO.File;` can't step around it. Every skill's
  template now compiles.

- **More tools that do what they say:** `add_spiral` builds a spiral-curve-spiral between two tangents (it now takes
  their indexes, the radius and the lengths), `widen_transition` an offset alignment that widens between two stations,
  `set_grade` moves the PVI down station, and `sheet_publish_pdf` plots layouts and answers once the file exists.

- **Pipe hydraulics at the real depth:** velocity and Froude number come from the part-full depth, not the full area, so a
  lightly loaded pipe no longer fails a minimum velocity it meets. `minCoverDepth` is checked. Surface delete refuses a
  surface in use, and `get` lists what uses it. A new viewport looks at the drawing, not the origin.

- **Still refused, because Civil 3D's API has no way:** grading groups, parcel creation, running a watershed analysis.

- **New scripts no longer eat Civil 3D's memory.** Every new C# script kept about 460 MB until a day's testing reached 19
  GB and ran a 7 GB computer out of memory. Half was the loaded assemblies read again because each script changed their
  count; half was 532 assemblies Roslyn found on its own and read again for every compile. Each is now read once (24 new
  scripts added 31 MB after the first), compiling takes about 0.1 s instead of 2 s, and at most 16 compiled scripts are
  kept. Found and proven live in Civil 3D 2027.

- **A script's timeout now stops a tight loop.** Every loop in a script checks the cancellation token by itself
  (`ScriptLoopGuard`), so `while (true) { }` ends at the timeout instead of freezing Civil 3D. Recursion, one long call
  into Civil 3D and loops in a class the script declares aren't covered.

- **One folder, one job.** `link` refuses a folder that belongs to another job; it could quietly take the job's drawings
  to a new, empty database. A drawing never saved has no folder to link.

- **Open asks before it opens, and tells the truth about newer files.** The same name in different areas (each phase's
  C-109) is asked about first; dated delivery folders are versions, and the latest opens. A newer version is reported
  only if it's on the drive and was really saved later. A job named with `project` limits open drawings too. A newer .dxf
  doesn't replace the .dwg. A full path picks the right one of two open drawings with one name.

- **The job's database:** a rebuild in progress or stopped is said in every answer, so "none found" isn't believed; a
  damaged job is named when a drawing can't be matched; `file` says when a file moved or is gone, and finds files inside
  archives; `locate` shows every file a relative path can mean; a superseded fact can be said again and search marks it;
  a job on a drive's root works. Revisions by letter or after an underscore are one series, as in Project Analyzer.

- **K values were wrong by a factor of 100,** and the table was too low. `check_k_values` now uses percent, AASHTO's
  stopping sight distance tables, and the drawing's units: mph and K in feet in a foot drawing, km/h and K in metres in
  a metre drawing. Results now say which.

- **Smaller fixes:** `save` on a drawing never saved refuses instead of overwriting its template; `redo steps=n` really
  redoes n (MREDO); `delete_pvi` and `add_curve` refuse a station with no PVI within 1 unit, instead of the nearest one;
  `extract_contours` needs approval; quantity CSV flags match their names; pipe sizes read Ø18in and Ø450mm, not Ø2mm
  and Ø0mm; drawing settings, parcels, and grid or volume surfaces no longer fail their own schema when a value is null;
  `transform` refuses a scale of zero or less; `startNumber` must be a positive whole number; the report's end station
  can't round past the alignment's end.

- **Skills** take their values from `Args` instead of placeholders such as `SURFACE_NAME_HERE`.

- **CI:** the tool-docs check ignores line endings; the plugin workflow is manual-only, since no machine runs it; the
  Actions are on current versions.

## v2.4.0 — 2026-10-27

- **Points from a file go through Civil 3D's own importer; any other point-making asks you in Civil 3D.**
  `civil3d_point` `import_file` imports a point file with `CogoPoints.ImportPoints` and a Civil 3D point file format
  by name (`list_formats`), as Import Points does by hand. Creating points any other way (`create`, `import` with
  typed-in data, C# or a saved script that adds points, the CREATEPOINTS commands) first opens a window in Civil 3D
  that only the user can answer (`PointCreationGate`); no answer in 50 s counts as no, so nothing is made after the
  request has timed out. `CIVIL3D_POINT_CREATION=off` refuses them without asking. The server instructions and
  `working_safely_in_civil3d` say so; the daily field import skill (which applies duplicate offsets itself) asks
  once per run.

- **A misspelled style, layer or site name is refused** with the names the drawing has, instead of quietly using
  the first style or the current layer (create and edit commands, `label_add`'s `labelStyle`). With no name the
  default is used as before.

- **Smaller fixes:** text with characters such as "±" or "°" is no longer garbled when a large answer arrives in
  pieces; sample lines and profile samples every interval keep the end station (it could be lost to rounding),
  and sample line names use a dot for decimals on any PC (`StationMath`); a standards lookup that matches no rule
  returns none instead of the top-weighted rules; help topics are filed by whole words ("tin" no longer matches
  "existing"); a saved script ending at its `// ---` line loads; the drawing settings' DIMSCALE value is reported
  as `dimensionScale` (it was `scaleFactor`, which reads like the grid scale factor).

- **Guards on actions that could do harm by mistake.** `civil3d_point` `transform` with no `pointNumbers` or
  `groupName` used to move every point in the drawing; that now takes `allPoints: true`. The parcel report only reads;
  writing it to a CSV is the new `civil3d_parcel` `export_report`, which needs approval like any export, and so does
  `civil3d_qc` `generate_report`, which writes a file. Profile sampling (`sample_elevations`) refuses an interval of
  zero or less, which made the plugin loop forever and freeze Civil 3D, and any interval giving over 100,000 samples.

- **Point import and export: easting and northing were swapped.** `pnezd` read the northing as X; `penz` read the
  elevation as Y and the northing as Z; the export wrote the same way, so files from it were wrong in other programs.
  Now X is the easting and Y the northing in every format, both ways (`PointText`). Numbers are read and written with
  a dot for decimals whatever the PC's regional settings, a description keeps its spaces ("EP 12"), and a bad line
  creates no points. Points keep their numbers from the file when free in the drawing (`keepPointNumbers`, default
  true); the answer lists any renumbered.

- **Pipe sizing (`size_network`) in the drawing's units.** Catalog sizes ("15 inch", "375 mm") are converted to drawing
  units, Manning's uses k = 1.486 in feet and 1 in meters, and each pipe's slope comes from its ends (`PipeMath`; Civil
  3D's own `Pipe.Slope` isn't documented as a percent or a ratio). Applying swaps only the pipes whose part isn't the
  chosen one, and sends the part only: before, every pipe with a design flow was swapped, then resized to the number in
  the part name (inches) as if it were drawing units. Nothing is changed in a drawing whose units aren't feet or meters.
  The hydraulics checks (`hydraulic_analysis`, `calculate_hgl`) use the same slope, Manning's, head loss and gravity
  in the drawing's units, and say which units their numbers are in.

- **Interference check (`check_interference`) works.** It used to check the names and always answer "no conflicts".
  Against a pipe network: the clearance between pipe outsides for every pair; against a surface: the cover over each
  pipe, sampled along it (`minClearance`, `sampleSpacing`). Pipes only; structures aren't checked.

- **Surface QC:** the triangle count is read from a TIN surface's TIN properties; it was read where Civil 3D keeps none,
  so every surface with points was reported as having no triangles.

- **Fixing drawing standards:** `colorIndex` and `lineweight` go to the layers that break the check's color or
  lineweight rule (or every layer with `applyToAllLayers`), not to every layer; xref layers are left alone, and a layer
  that already has the value isn't listed as changed.

- **The user's own standards stay usable:** a drawing in a job's User Knowledge folder can be read as a go-by
  (`Reference(name)`), used as a template or title block, or opened read-only (`FileBoundary.ResolveReferencePath`).
  Data imports (points, surfaces, LandXML) and drawings opened to edit are still refused from anywhere in the shared
  folder.

- **More than one folder per job** (project-analyzer's `docs/suite-knowledge.md`, "More than one folder per job"):
  a job's other folders (`meta.job_folders`, files under `<job folder: NAME>\`) count for finding a drawing's job;
  `locate`, `latest` and `file` (new `onDisk`) give each file's place in its own folder, and `file` also takes a path
  on this computer in any of them (`projectDb.onDisk`, `storedPath`). The tool description explains the
  `<job folder: …>\`, `<outlook>\` and `<user knowledge>\` paths.
- **The job's database is for reference only** (project-analyzer's `docs/suite-knowledge.md`, "Reference only"): it
  is a snapshot of the job's files for finding and understanding things, never a source of coordinates, elevations,
  points, quantities or text for editing or importing. Those come from the current file the user names, and with
  none named the AI asks which file is current. The rule is in the server instructions, the `civil3d_project_notes`
  description and the `working_safely_in_civil3d` skill; every read answer carries it as `referenceOnly`, with the
  date of the last Project Analyzer run. The plugin refuses to import or open files inside the suite's shared
  folder (job databases, backups, User Knowledge): `FileBoundary.ResolveImportPath`, using the shared-folder lookup
  now in `SharedFolder.cs`.
- **The job's database is opened the way the suite contract now says** (project-analyzer's
  `docs/suite-knowledge.md`, "Opening"; `project-db.sql` and the test fixture updated from project-analyzer):
  - **Read actions open it read-only.** Only `link`, `unlink` and the note actions open it read-write; the job list
    reads read-only too. A read changes nothing: WAL is set only when a database is created or written, and nothing
    is created or imported.
  - **The readers' indexes:** a write adds the schema's `CREATE INDEX IF NOT EXISTS` indexes an older database lacks
    (paths, series keys and entity names case-insensitively, the timeline by date and by file, story steps).
  - **Busy:** SQLite waits 2 s at a time instead of 30 s, and the server waits between tries on a timer, so it keeps
    answering. After about 10 s it says "The job's database is busy (Project Analyzer is probably writing to it); try
    again in a moment." instead of "database is locked".
  - **Damaged:** a database SQLite can't read, or whose `PRAGMA quick_check` isn't ok, is never written or made again
    from the schema (an unreadable `meta` no longer counts as a new database). The error says how to restore a
    backup: `python analyze.py restore --project "<job>"`, or the newest copy in `projects\<job>.backups\`. The job
    stays in the list with a `note`, and sections no longer come back silently empty from a damaged file.
  - **Backups of the databases it makes:** before the first write of each day to a job database Civil 3D MCP made
    itself (no `source_root`), a copy goes to `projects\<job>.backups\<job> <date> <time>.db` (Project Analyzer's
    naming), checked with `PRAGMA quick_check`; the newest 3 are kept. A failed backup never stops the write.
- **`civil3d_project_notes action=checks`:** what Project Analyzer found worth a look, high first, then medium and
  info, by kind and title, with up to 10 file paths each and the counts by severity and kind. Optional `severity`,
  `kind`, `limit` (default 50).
- **`civil3d_project_notes action=changes`:** requirement changes (events of kind `change`) and the file changes an
  update found (`file_changes`), newest first. The last 30 days by default; optional `since` (YYYY[-MM[-DD]]),
  `file`, `limit`.
- **Faster on big jobs, same answers:** `entity` finds the name and its stories in SQLite instead of reading every
  entity and story; each answer looks up its file paths in one query; `file`, `locate` and `latest` use the
  case-insensitive indexes; `latest` reads all its series in one query; `search` keeps the blocks it decompressed;
  the job-data check on every save of know-how no longer reopens databases that didn't change.
- **Knowledge files several programs share:**
  - `preferences.json`, `memory\lessons.jsonl` and `practices.json` are changed under a lock file (`<file>.lock`,
    holding the process id): two AI apps adding at the same moment no longer lose one of the two. A lock whose process
    is gone, or older than a minute, is taken over; after 5 s of waiting the error names the lock file.
  - Before each change the file as it was goes to `<name>.backups\` next to it (the newest 3).
  - Writes go through a temp file that never stays behind, and the rename is retried while Windows holds the file
    (virus scanner, indexer). Temp files a crash left (older than an hour) are removed at startup.
  - A line of `lessons.jsonl` that isn't a lesson is skipped and reported, and kept in the file, instead of breaking
    every lesson. A `preferences.json` that doesn't parse gives an error naming it and is never rewritten; a copy of
    it is kept next to it when a change is refused.
- **User Knowledge paths longer than Windows' limit** are listed and read (the `\\?\` form); a document or folder that
  can't be read is left out and named under `unreadable` in `action=files`.
- **The plugin finds the same shared folder as the server** when Documents is redirected (OneDrive):
  `%USERPROFILE%\Documents`, not the shell's Documents folder. The uninstaller's "Kept" message matches. Prebuilt
  plugin rebuilt (still 2.4.0).
- Tests: the three contract copies (`project-db.sql`, `fixture.db`, `fixture-practices.json`) are checked against
  their recorded SHA-256 always, and against project-analyzer's `schema\` when it is checked out next to this
  repository.

- **`civil3d_project_notes action=entity` stays a readable size:** at most 10 story lines of 30 steps each (as TBC
  MCP), with `stepsTotal` when a story has more. On a real job one RFI's answer was 143,000 characters; it is now
  26,000.
- **`civil3d_project_notes action=timeline` and `entity` ask SQLite for just the events they show,** instead of
  reading every event and filtering them here. On a real job a timeline went from 1.5 s to 15 ms and an entity from
  about 1 s to 0.1–0.3 s, with the same answers.

- **`civil3d_drawing action=open`** opens a drawing the way the user means it:
  - **A drawing already open** that matches the name comes first: with or without `.dwg`, or the same name without
    "rev N", dates or "current". It becomes the active tab.
  - **Otherwise the latest version** in the job's database: the DWG modified last (`civil3d_project_notes
    action=latest`).
  - **`near`** gives words about the folder, for one name used for different drawings in several folders.
  - The result names the file, why it was chosen, its older versions, and a newer version on the drive when an open
    drawing was used. Several matches give `choices` to ask about.
  - The plugin's new `openDrawing` opens a path inside the allowed folders (`CIVIL3D_FILE_ROOTS`). It opens
    read-only when asked or when someone else has the file open, and names them from the `.dwl` lock file. A drawing
    already open becomes the active tab.
- **`civil3d_project_notes action=latest`** (file, optional near): a file's versions in the job folder, the latest
  last, with full paths, title-block date and revision. It is read from Project Analyzer's `intel_series` (schema
  updated).
- **The go-by skills** (`compare_to_goby`, `convert_drawing_from_goby`) find the go-by by name. They try an open
  drawing first, then its latest version. They say which file they used, and ask when the folders look like different
  areas.

- **The shared folder is `Documents\Project Knowledge`, and no tool owns it** (project-analyzer's
  `docs/suite-knowledge.md`, "Where"). The folder is the first of `PROJECT_KNOWLEDGE_DIR`; `CIVIL3D_KNOWLEDGE_DIR`
  (its earlier name, still honoured); `Documents\Project Knowledge` if it exists; an earlier default that exists,
  used as it is (`Documents\Civil3DMcp-KnowledgeBase`, then `Documents\Civil3DMcp`); else
  `Documents\Project Knowledge`. `practices.json` and `projects\` stay at its top.
  - Nothing renames or moves the shared folder any more (the 2.2.0 rename from `Documents\Civil3DMcp` is gone, in
    the server and in the plugin): an older tool on the same PC would lose it. An existing folder keeps working; to
    rename it, update every suite tool, close them and rename it to `Project Knowledge`.
  - Civil 3D's own know-how moves into `<shared>\civil3d\` (new `CIVIL3D_MCP_KNOWLEDGE_DIR` overrides it):
    `preferences.json`, `memory\`, `skills\` (`CIVIL3D_USER_SKILLS_DIR` still overrides) and `scripts\`. On the first
    start each of them still at the top of the shared folder is renamed into `civil3d\` when `civil3d\` doesn't have
    it yet. One that can't be moved (in use) is used where it is and moved on a later start. When both exist,
    `civil3d\` is used and the old one is left alone. Nothing is deleted. Nothing is moved into a folder set with
    `CIVIL3D_MCP_KNOWLEDGE_DIR`, nor skills or scripts whose own variable is set.
  - `civil3d_health` returns `knowledge` (`sharedFolder`, `civil3dFolder`, and `notes` about know-how still at the
    top); the server instructions name both folders and carry the same notes.
  - The plugin's `MCPRUN` / `MCPSCRIPTS` scripts folder is `CIVIL3D_SCRIPTS_DIR`, else
    `CIVIL3D_MCP_KNOWLEDGE_DIR\scripts`, else `<shared>\civil3d\scripts`, found the same way, using the earlier
    `<shared>\scripts` while `civil3d\scripts` doesn't exist yet. Prebuilt plugin rebuilt (still 2.4.0).
  - `project-db.sql` updated from project-analyzer (header comment only). README, INSTALL.md, the installer's
    uninstall message and the tool descriptions say `Documents\Project Knowledge` / `<shared folder>`.
- **User knowledge per job.** Each job has a `User Knowledge` folder,
  `<shared folder>\projects\<job>\User Knowledge\`, for the user's own documents about that job: proposal
  guidelines, building-type requirements, a client's standards, design manuals, code books (subfolders are fine).
  It is created, empty, when the job is listed, opened or linked; Civil 3D MCP never writes anything else there.
  Project Analyzer reads it into the job's database (paths `<user knowledge>\...`); Civil 3D MCP uses that text
  when the database has the document as it is now, and otherwise reads text, Word (`.docx`), Excel (`.xlsx`) and
  PowerPoint (`.pptx`) documents itself with Node's built-ins.
  - `civil3d_project_notes action=files` now lists that folder: each document's size, modified time,
    `readByAnalyzer` and `readableHere`. Files earlier versions kept directly in `projects\<job>\` are listed under
    `elsewhere`, with a suggestion to move them into `User Knowledge`.
  - New `action=read` (file, optional `maxChars`, default 20,000, and `offset`) returns a document's text in pieces,
    or says that Project Analyzer reads it (`python analyze.py knowledge --project "<job>"`) or that the AI app can
    open it itself (PDFs, scans, drawings, older Office formats). Paths outside the folder are refused.
  - `search` marks user-knowledge hits (`userKnowledge: true`) and also searches the folder's documents the database
    doesn't have yet, when Civil 3D MCP can read them. `overview` counts job files without user knowledge and lists
    the documents under `userKnowledge`; the session briefing names them too.
  - The tool description, the server instructions and the `working_safely_in_civil3d` skill tell the assistant to
    follow a document that applies to the task and name it, and to tell the user when one conflicts with a fact, a
    practice or the drawings.
- `link`, `list` and `files` return `userKnowledgeFolder` (was `filesFolder`).
- README: "Works on its own, better together" (what Civil 3D MCP does alone, with Project Analyzer and with TBC MCP)
  and the User Knowledge folder; also described in the release's INSTALL.md.
- **No job data in Civil 3D's know-how, checked on every save.** Before 2.4.0 only practices were checked. Now every
  preference, lesson (and its topics), skill (name, category, description, content, parameters), skill section and
  saved script (name, description, code, parameters) is refused when it contains:
  - an absolute path outside `C:\Program Files`, `C:\ProgramData` and `C:\Windows`, also escaped in C# code;
  - a network path (`\\server\share`), also escaped;
  - a path inside the user's profile;
  - the name of a job in `<shared>\projects` (its name, its slug, or the last folder name of its folders; generic
    names such as `Survey` left out), read without changing anything (`jobIdentities`);
  - a drawing or survey file named for real (`C-104.dwg`, `Elm St.vce`; `<drawing>.dwg`, `*.dwg` and `.dwg` are
    fine).

  The rules are TBC MCP's (`knowledge.job_data_problems`), so both tools refuse the same things
  (`src/tools/generalKnowledge.ts`). The refusal says what was found and points to `civil3d_project_notes`.
  Practices keep their stricter rules (no path or file name at all) and get the job-name check by slug and folder.
- **Audit test for the shipped know-how** (`tests/knowledge_audit.test.ts`): every file under `skills\` that git
  tracks, `lessons.seed.jsonl` included, is checked line by line with the same rules, against the jobs on the PC
  running the tests. All 38 pass.

## v2.3.1 — 2026-10-27

- **Security updates for the server's dependencies**, so CI's `npm audit` passes again: zod 3 → 4 (zod 3 had a
  memory-exhaustion advisory with no fix in 3.x), plus fixed versions of `@modelcontextprotocol/sdk`, body-parser,
  undici and fast-uri. Tool parameter schemas updated for zod 4 (`z.record` names its key type); the job tools'
  `createdAt` / `completedAt` are described as strings (they always arrive from the plugin as ISO text).

## v2.3.0 — 2026-10-26

- **Project notes moved to the suite's project database.** Each job now has one SQLite database,
  `<knowledge dir>\projects\<job>.db`, shared with Project Analyzer (which reads the whole job folder into it:
  every file's text, compressed, plus references, people, events and checks) and TBC MCP. It replaces
  `projects\<job>.json`. A note is a fact owned by Civil 3D MCP: one line, a duplicate check, ids `fact-N`, a source
  (the active drawing or the user), optional topics, and `supersedes` to correct another tool's fact. Civil 3D MCP
  changes only its own notes and folders; `remove` retires a note (kept, hidden, id never reused). Saving no longer
  drops fields written by other tools.
- The first time a job is opened, its old `<job>.json` is imported once (name, folders, and each note with its
  author tool and times) and renamed to `<job>.json.imported`.
- A drawing's job is found by the job folder Project Analyzer read (`source_root`) and every linked folder, deepest
  folder wins, case-insensitive.
- New `civil3d_project_notes` read actions: `overview` (key and newest facts, open questions, rules, high-severity
  checks, people, practices), `search` (full text of every file, codes such as `MH-3`, `12+50`, `C-104` kept
  together, plus facts), `file`, `entity`, `timeline` and `locate` (where a path written in a file, such as an xref,
  is in a copied job folder). The first code result of a session now carries a short overview of the job (key facts,
  high-severity checks, missing referenced files).
- New tool `civil3d_practices`: good practices shared by the suite in `<knowledge dir>\practices.json` (list,
  search, add, update, remove = retire; only entries added by Civil 3D MCP can be changed; practices naming a job,
  folder or file are refused). Current practices are sent with the server instructions next to the preferences.
- The server instructions, tool descriptions and the `working_safely_in_civil3d` skill explain the three kinds of
  knowledge: how to drive Civil 3D (preferences, lessons, skills, scripts), this job (project notes) and engineering
  practice (practices).
- **Requires Node.js 22.15 or newer** (was 18.17): the project database uses Node's built-in `node:sqlite` and zstd,
  no native packages. Only project notes need it; the rest of the server still starts on an older Node.js. The
  Docker image is now based on `node:22-alpine`.
- The knowledge folder should stay on a local disk (SQLite databases can't be shared safely over a network folder);
  share a job with Project Analyzer's `kb.py export` / `merge`.

## v2.2.4 — 2026-10-22

- New skill `add_points_to_schedule_table`: add a point group's points to a model-space coordinate schedule table in
  station order, mirror the rows into the companion spreadsheet (sorted, formatting kept with each row), give each
  point a station/offset label like its neighbours and place the labels clear on their plan sheets.
- Label placement uses exact in-memory Explode geometry (`declutter_point_labels` v4 with annotation obstacles). New
  skill `clear_annotation_clashes`: per-sheet clash check (box vs box, leader lines vs boxes, MLeaders whose leader
  runs through their own text, labels running off their sheet unless another sheet shows them in full) and a
  uniform fix. Explode follows the active viewport's twist and annotation scale, so each twist group is checked from
  a viewport like it; Civil 3D labels explode only in the write context.
- `points_by_segment_report`: the day is reported combined, not per crew; job numbers matched from a read-only
  request tracker in a table headed by the field date; edge tie-in shots go to the main work's job; a COMPLETE /
  IN PROGRESS status column (complete only when the whole area is covered and both edges are shot).
- Fix: `selected_objects_info` failed on objects without a name or description.
## v2.2.3 — 2026-10-20

- New skill `mass_save_as`: Save As several open drawings to new names so the open tabs become the new files.
  Checks every target first and never overwrites. It switches to each drawing and runs SAVEAS, because
  `Database.SaveAs` from a script only writes a copy and the tab keeps its old file.
- New skill `sheet_station_titles`: sets each sheet's station-range subtitle to what its plan viewport shows, to the
  nearest foot, chained page to page with the smaller station first. A read-only plan flags gaps, overlaps and
  sheets with two alignments for the user; apply mode only replaces the station text.

## v2.2.2 — 2026-10-20

- The knowledge base folder is now `Documents\Civil3DMcp-KnowledgeBase` (was `Documents\Civil3DMcp`): preferences,
  lessons, project notes, skills and saved scripts. The MCP server and the plugin each move the old folder on first
  use when the new one doesn't exist. `CIVIL3D_KNOWLEDGE_DIR` and `CIVIL3D_SCRIPTS_DIR` still override it.
- Project files folder: `projects\<project>\` next to `<project>.json`, for PDFs, spreadsheets, images or anything else
  the user wants read for that project (subfolders included). Created with the project; `civil3d_project_notes
  action=files` lists it, and the first code result of a session names it with its files.
- New skills: `daily_field_import` (import a day's checked field files into an all-points drawing: a layer and a
  point group per crew, duplicate point numbers offset by a fixed step, point data exactly as in the file, field files
  read only) and `points_by_segment_report` (shot types, segment and station range to the nearest +25 ft per group).
- README brought up to date with 2.1.0 (several drawings, command line, HOST_BUSY, UNDO refusal, script helpers, crash
  guard) and garbled characters (bullets, dashes, arrows) fixed in README.md and docs/DEPLOYMENT.md.
- Release tags v2.2.0 and v2.2.1 did not publish (the tag didn't match package.json); this is the first 2.2 release.

## v2.1.0 — 2026-10-19

> Tested only with Autodesk Civil 3D 2027 (English) on Windows 11, like v2.0.0.

### Working with several drawings

- Scripts can read other drawings: `OpenDrawings` lists the open tabs and `Reference(nameOrPath)` opens
  another open drawing, or reads a `.dwg` in the background. Reads only: the transaction is always aborted,
  and changes still go to the active drawing. Useful for comparing a drawing against a finished "go-by".
- `civil3d_drawing` actions `list_open` and `switch` (changes the active tab; no approval needed).
- New skill `compare_to_goby`.

### Seeing what Civil 3D is doing, and never hanging

- `civil3d_drawing action=command_line` returns the last command-line lines (oldest first, like F2), active
  commands and the recent command history. It works even while a request is stuck.
- Reads no longer fall back to `ExecuteInCommandContextAsync` while a command is active. That call could stay
  pending forever and block every later request. Reads now retry until Civil 3D is idle and fail with
  `CIVIL3D.HOST_BUSY` after `CIVIL3D_IDLE_WAIT_SECONDS` (default 30).
- Writes are queued in command context from the main thread. If one hasn't started in time, it is cancelled
  atomically, so it never runs after its caller gave up.
- Health reports active commands, and the Civil 3D version without the licensee name.

### Safer edits

- `civil3d_drawing undo` refuses when the user ran commands after the AI's last change, because UNDO would revert
  the user's work. `force=true` overrides it once the user agrees.
- Scripts: `RemovePointGroup(name)` deletes a point group through the collection. `PointGroup.Erase()` leaves an
  empty slot that breaks reordering in the Point Groups dialog.
- Scripts: `FocusOn(min,max | points | ids)` names the area a write worked on, and the view zooms there after the
  change instead of to everything it touched.
- Scripts: `SampleLineGroup.GetSectionSources()` is blocked in every mode. It updates the group, and on a group
  opened for read it crashes Civil 3D (`eNotOpenForWrite`). The new `SectionSources(groupId)` helper (write mode)
  opens the group for write first and returns a copy of the sources; `SetSectionSources(groupId, names, styleId)` turns sampling on for named sources.
- Scripts no longer fail when Civil 3D has loaded an assembly with a malformed `InternalsVisibleTo` attribute.
  Such assemblies are left out of the script references and logged.

### Knowledge

- New tool `civil3d_project_notes` (list/link/unlink/add/update/remove) for facts about one project. They are
  stored on this computer in `<knowledge dir>\projects\<project>.json`, matched to the active drawing by folder
  (a project can have several folders), and returned with the first code result of a session.
- Lessons, skills and scripts are kept general. The server instructions and the `working_safely_in_civil3d`
  skill say to keep project specifics in project notes instead.
- New skill `swap_edges_to_follow_lines`: make a TIN surface follow top/toe lines using edge swaps only.
- Skill `declutter_point_labels` v3:
  - each display group's labels go on their own side;
  - close shots stack in the points' order on the sheet;
  - labels in crowded spots move a little or switch sides to the closest clear spot instead of going far away;
  - shots with protected codes are never hidden, and hand-placed labels stay where they are;
  - label size is checked against the user's own hand placements;
  - a workflow for refining the result with the user.

## v2.0.0 — 2026-10-14: civil3d-mcp-unified

> Tested only with Autodesk Civil 3D 2027 (English), build 13.9.1308 / AutoCAD R26.0.118, .NET 10.0.12,
> on Windows 11. Not tested with any other Civil 3D version, update, language or build, or with plain AutoCAD.

### Knowledge base that grows with use

- New tools `civil3d_preferences` (standing user rules, sent with every chat's instructions) and
  `civil3d_memory` (lessons tagged with API topics). Lessons that match the code are returned with
  `civil3d_execute` / `civil3d_query` results and with `civil3d_skills action=read`. The release includes seed lessons.
- `civil3d_skills` can now `write`, `append_version_section` and `retire` skills. Skills record the Civil 3D
  releases they were verified on, replaced versions are archived, and a skill from another release gets a new
  section instead of being overwritten.
- Saved scripts carry a `script_version`. Re-saving archives the previous version to `scripts\_archive`, and
  deleting retires the script to the archive.
- New built-in skill `working_safely_in_civil3d`, read at the start of each chat.
- The knowledge base lives in `CIVIL3D_KNOWLEDGE_DIR` (default `Documents\Civil3DMcp`). This replaces
  `CIVIL3D_KNOWLEDGE_FILE`.

### Release packaging and AI connection control

- `npm run package:release` builds one zip: the Civil 3D plugin as an Autodesk auto-load bundle with a
  one-click installer, the Claude Desktop `.mcpb`, the MCP server for other clients, and `INSTALL.md`.
  It fails if any file contains the builder's user name or a user-profile path.
- The AI connection is opt-in per Civil 3D session: loading the plugin no longer starts the listener.
  Turn it on from the new **Civil 3D MCP** ribbon tab (ON/OFF toggle with a green/red status line) or
  `C3DMCPSTART`. `CIVIL3D_MCP_AUTOSTART=true` restores the old behavior.
- The listener claims port 8080 exclusively. Only one Civil 3D window can have the AI connection on; turning it
  on in a second window reports that the port is in use and leaves the first one working.
- Local build paths are no longer embedded in the plugin DLL/PDB.

### Civil 3D 2027

- Retargeted the plugin to `net10.0-windows`, as AutoCAD 2027 requires. 2025 and 2026
  builds are not binary compatible.
- Autodesk references now resolve per DLL from the default 2027 install
  (root, `C3D\`, and `ACA\`), from `Civil3DReferencesPath`, or from `C_References`.
- CI now targets .NET 10 and a `Civil3D-2027` runner. Help search prefers 2027 docs.

### Code execution (merged from barbosaihan/civil3d-mcp)

- Added the `civil3d_execute` (write, approval-gated) and `civil3d_query` (read-only)
  tools, which run Roslyn C# against the full AutoCAD and Civil 3D .NET API.
  They use the serialized host queue, drawing-identity checks, and cancellation.
- Compilation happens off the AutoCAD main thread and is cached by SHA-256.
  Diagnostics include line and column numbers, and runtime errors report the
  script line.
- Each write run is grouped into one undo step (`UNDO BEGIN/END`).
- A result serializer turns ObjectId, Point3d, Extents3d, and entity values into
  compact JSON instead of walking their full property graphs.
- The sandbox has host-protection rules plus strict read-only rules for queries.
- Added the `acad_command` tool for native commands with prompt responses.
  Dangerous commands and AutoLISP are blocked.
- Added the `civil3d_skills` tool: 16 C# templates (11 from barbosaihan, 5 new
  Args-based templates) with a CRLF-safe parser.
- Added the `civil3d_script` tool for saved, parameterized, compile-checked `.csx`
  scripts, with save/list/get/run/delete/compile/status actions.
- Added the `MCPRUN` and `MCPSCRIPTS` commands, which run saved scripts from the
  Civil 3D command line with interactive parameter prompts.

### Working alongside the user

- Read-only requests run on the AutoCAD main thread outside command context and
  without a document lock, so they no longer add empty `EXECUTEFUNCTION` (or
  blank) undo steps. `CIVIL3D_READ_CONTEXT=command` restores the old behavior.
- After a write, the view pans to the changed objects, zooming out only if they
  don't fit. Toggle it with `C3DMCPFOLLOW` or `CIVIL3D_FOLLOW_VIEW=false`.

### Proven scripts in the skill library

- Added `declutter_point_labels` (saved script `declutter-labels`): de-overlaps COGO point labels on a
  layout sheet (labels only), with hide-group thinning. Proven on a live Civil 3D 2027 drawing.
- Added `reset_declutter_run` to revert a declutter run without UNDO.
- Scripts are compiled in Release mode (Debug-mode script code crashed the .NET 10 runtime in Civil 3D 2027).
- Tool descriptions now warn about `DBObject` ambiguity, unsupported `dynamic`, and dragged-label
  `LabelLocation` behavior.

### Fixes and housekeeping

- Whole-number script arguments are no longer rejected as "not a number".
- `version:check` no longer fails on Windows checkouts with CRLF line endings.
- `npm audit fix` patched vulnerable transitive dependencies.
- Refreshed the bundled Autodesk video catalog from the 2027 help.
- API-limit error messages no longer name a specific Civil 3D version.
- Removed an unused drawing template, an empty `README!.md`, and two scripts for
  an external project (`Civil3D-AI-CoPilot`) that isn't part of this repository.
- Attribution: credited both upstream projects in the README, notices, package
  metadata, and Claude Desktop manifest; pointed URLs at this fork; removed the
  upstream banner image.

## v1.2.1 — 2026-07-14

### Production readiness

- Added a self-contained Claude Desktop MCPB package, a byte-identical legacy
  DXT compatibility artifact, installer configuration, checksum generation, and
  official manifest validation through `npm run package:claude`.
- Added a compact 33-tool default MCP surface while keeping 216 manifest-backed
  canonical and alias routes available internally; set
  `CIVIL3D_ENABLE_TOOL_ALIASES=true` to expose the full 218-tool MCP surface.
- Added first-class MCP output schemas, structured content, annotations,
  resources, progress notifications, and report-resource retrieval.
- Added parameter-bound, drawing-bound approval receipts, bounded serialized
  host execution, disconnect cancellation, idempotency, and stable errors.
- Added bounded background jobs for publishing, imports, corridor rebuilds, and
  bulk QC, with terminal retention and cancellation telemetry.
- Added liveness, readiness, plugin, queue, and version endpoints on the local
  HTTP bridge at port 3000.
- Added rotating native plugin logs with file-health and last-error telemetry.
- Added CI, generated tool documentation, manifest/dispatcher parity, package
  inspection, startup smoke, and opt-in live Civil 3D host validation.
- Removed tracked Autodesk assemblies; Release builds resolve licensed Civil 3D
  2026 references through `Civil3DReferencesPath`.

### Live validation

- Validated plugin 1.2.1.0 against Civil 3D 2026 on port 8080.
- Validated the spawned stdio MCP client, HTTP registration and routing,
  approvals, concurrency, document switching, create/undo/delete, temporary
  TIN-volume rollback, job cancellation/completion, and response limits.

## v1.1.0 — 2026-03-17

### Summary

Adds 12 new tools across 3 categories (parcel editing, survey processing, data shortcut management) to bring the total MCP tool count to 162.

---

### MCP Server (TypeScript)

**New tools (+12):**

| Category | New Tools | Actions |
|---|---|---|
| Parcel Editing | 4 | create, edit, lot-line-adjust, report |
| Survey Processing | 4 | observation-list, network-adjust, figure-create, landxml-import |
| Data Shortcut Management | 4 | create, promote, reference, sync |

**New files:**
- `src/tools/civil3d_parcel_editing.ts` — parcel CRUD and lot-line adjustment
- `src/tools/civil3d_survey_processing.ts` — survey observation, network adjustment, LandXML import
- `src/tools/civil3d_data_shortcut_mgmt.ts` — data shortcut lifecycle management
- `tests/parcel_survey_shortcuts.test.ts` — 34 schema-level tests

**Deferred:** gravity pipe HGL solver and APS 3D viewer (high complexity, no operational demand).

---

## v1.0.0 — 2026-03-17

### Summary

First stable release of the Civil3D MCP Ecosystem: a 150-tool MCP server for Autodesk Civil 3D paired with an AI CoPilot WPF plugin and a full hydrology analysis engine.

---

### MCP Server (TypeScript)

**150 tools across 16 categories:**

| Category | Tools | Highlights |
|---|---|---|
| Alignment | 22 | Create, edit, stationing, offsets, superelevation, widening |
| Surface | 18 | TIN create/edit, breaklines, contours, volume analysis, sampling |
| Corridor | 12 | Create, rebuild, extract solids, edit frequency, targets |
| Profile | 14 | Surface profiles, layout profiles, PVI edit, design speeds |
| Pipe Networks | 10 | Pipes, structures, network analysis, interference |
| Grading | 8 | Feature lines, grading objects, volume balance |
| COGO / Points | 10 | Import/export, groups, inverse, traverse, intersection |
| Plan Production | 12 | Sheet sets, view frames, match lines, north arrows |
| QC | 18 | Design standard checks, clearance, slope, cross-fall |
| Quantity Takeoff | 10 | Cut/fill volumes, earthwork reports, material summary |
| Hydrology | 5 | Flow paths, low point, watershed delineation, catchment, rational method |
| Sample Lines | 4 | Group creation, section views, material table |
| Data Shortcuts | 4 | Create, reference, synchronize, export |
| Labels / Styles | 4 | Apply label sets, import/export styles |
| Utilities | 9 | Drawing context, layer management, export formats |

**Architecture:**
- MCP protocol over HTTP POST `/execute`
- Tool registry with per-tool Zod validation
- `civil3d_hydrology` tool handles 5 hydrological analysis actions

---

### AI CoPilot Plugin (C#)

**Command routing (all 150 categories):**
- `IsMcpDirectCommand()` — routes `civil3d_*` and `create_cogo_point` to MCP async handler
- `IsHydrologyCommand()` — routes hydrology commands to async MCP → CAD draw pipeline
- `CommandRouter.Execute()` — synchronous CAD transaction handler for 14 draw command types
- `HandleMcpDirectCommandAsync()` — async MCP caller with formatted JObject result display

**Hydrology integration:**
- `HydrologyDrawer.cs` — draws flow paths (cyan), watershed boundaries (yellow), outlet markers (red)
- `McpClient.cs` — typed async methods for all 5 hydrology tools with result model classes
- Sequential workflow support: `lastHydroOutlet` chains `FindLowPoint` → `DelineateWatershed`

**AI providers supported:** Gemini, OpenAI, Anthropic

---

### Integration Tests

- 13 test files, **372 tests**, all passing
- End-to-end workflow tests covering alignment → surface → corridor → profile pipeline
- Hydrology workflow tests covering flow path → low point → watershed → catchment → runoff

---

### Bug Fixes

- **JFS-15**: Fixed structural C# compile error — hydrology methods were accidentally placed outside the `McpClient` class body
- **JFS-15**: Made `ExecuteMcpToolAsync` public (was private) to enable direct MCP command routing

---

### Known Limitations

- Civil 3D API calls require an active drawing session — no headless mode
- Hydrology delineation uses grid sampling (not DEM-optimized); large surfaces may be slow
- C# plugin targets .NET Framework 4.8 (AutoCAD/Civil 3D requirement)
