# Civil 3D MCP {{VERSION}}: installation

Requires **Autodesk Civil 3D 2027** on Windows. Everything below runs locally on your PC.

> **Tested only with Civil 3D 2027.1.1 (English), build 13.9.1579 / AutoCAD R26.0.156, .NET 10.0.15, on
> Windows 11.** It has not been tested with any other Civil 3D version, update, language or build, or with
> plain AutoCAD. Civil 3D 2026 and earlier can't load it. On any other setup, try it on a copy of a drawing first.

| In this zip | What it is |
|---|---|
| `Install-Civil3DPlugin.cmd` | Installs (or updates) the Civil 3D plugin so it loads automatically |
| `Uninstall-Civil3DPlugin.cmd` | Removes the plugin again |
| `Civil3DMcpPlugin.bundle\` | The Civil 3D plugin (Autodesk auto-load bundle) |
| `civil3d-mcp-{{VERSION}}.mcpb` | One-click install for the **Claude Desktop** app |
| `mcp-server\` | The same MCP server, for **Claude Code**, Cursor and other MCP clients |

## 1. Install the Civil 3D plugin (everyone)

1. Extract the whole zip to a folder (for example `Documents\civil3d-mcp`). Don't run anything from inside the zip.
2. Close Civil 3D if you're updating an older version of this plugin.
3. Double-click **`Install-Civil3DPlugin.cmd`**. It copies the plugin to
   `%APPDATA%\Autodesk\ApplicationPlugins\Civil3DMcpPlugin.bundle` and adds "Civil 3D MCP plugin" to
   **Windows Settings → Apps → Installed apps**. No admin rights are needed; it only affects your Windows user.
4. Start Civil 3D 2027. Two tabs appear on the ribbon, **Civil 3D MCP** and **Civil 3D Extras**; no
   `NETLOAD` needed. If Civil 3D asks whether to load the plugin, choose **Always Load**.

**Civil 3D Extras** comes in the same plugin, so there is nothing more to install. Its tools work without an AI app and with the
AI connection off: overlapping labels, objects in section and profile views, surface boundaries and attached dimensions.
**What's in Here** on that tab (`C3DEXTRAS`) lists them.

## Turning the AI connection on and off (per Civil 3D session)

The AI connection is **off** every time Civil 3D starts. AI assistants can only work in a session after you turn it on.

- **Ribbon:** on the **Civil 3D MCP** tab, click **AI Connection** to switch it on or off. Under the button,
  a green dot with the session number and port means it is on, and a red dot means **Off**. **Details** shows what it's doing.
- **Commands:** `C3DMCPSTART` (on), `C3DMCPSTOP` (off), `C3DMCPSTATUS` (show state), `C3DMCPFOLLOW` (turn
  "the view follows the AI's changes" on or off), `C3DMCPABOUT` (version, maintainer, credits and licence; also the
  ribbon's **About** button).
- `MCPRUN` / `MCPSCRIPTS` run and list saved scripts, and work with the connection off.
- **AI Permissions** on the same tab sets what the AI may do: **Read only**, **Edit** (the dedicated tools, but no
  C# that writes and no AutoCAD commands), **Edit + C#** (everything, the default), or **Pause**.

Prefer the old behavior (on as soon as Civil 3D starts)? Set the Windows environment variable
`CIVIL3D_MCP_AUTOSTART=true`.

Several Civil 3D windows can have the connection on at once: each is a numbered session on its own port (Session 1
on 8080, Session 2 on 8081, up to 8089), shown on its ribbon tab. With one, the AI uses it automatically; with
several, it asks you which session number to work in. AI tools act on the drawing that is active in that window.

## Uninstalling

Close Civil 3D, then either double-click **`Uninstall-Civil3DPlugin.cmd`**, or go to **Windows Settings → Apps →
Installed apps → Civil 3D MCP plugin → Uninstall**. This removes the plugin, its Apps entry, and the Civil 3D
tools from Claude Desktop if the installer added them (restart Claude Desktop afterwards). Your saved
scripts (`Documents\Project Knowledge\civil3d\scripts`) and the log (`%LOCALAPPDATA%\Civil3DMcpPlugin`) are kept; delete them by
hand if you no longer want them. To remove the AI side, uninstall the extension in Claude Desktop or run
`claude mcp remove civil3d-mcp` for Claude Code.

## 2. Connect your AI app (pick one)

**Claude Desktop (automatic):** the installer from step 1 asks *"Add the Civil 3D tools to Claude Desktop
now?"*. Answer **Y**, quit Claude Desktop when asked, and reopen it: the Civil 3D tools are there. It needs
[Node.js](https://nodejs.org) 22.15 or newer, keeps a copy of the server in `%LOCALAPPDATA%\civil3d-mcp`, and
backs up Claude's settings file before adding the one `civil3d-mcp` entry.

**Claude Desktop (manual, no Node.js needed):** open **Settings → Extensions → Advanced settings → Install
Extension**, select `civil3d-mcp-{{VERSION}}.mcpb`, and accept the defaults. It finds the Civil 3D sessions by
itself.
The extension runs on the Node.js built into Claude Desktop (Node 24 in current versions), which has everything the
project notes need. If you turned off **Use Built-in Node.js for MCP** in Claude Desktop's extension settings, it
uses the Node.js installed on your PC instead, which then has to be 22.15 or newer.

**Claude Code:** needs Node.js 22.15 or newer. To make it available only in one project folder, run this inside
that folder (use `--scope user` instead to have it in every project):

```
claude mcp add --scope project civil3d-mcp -- node "C:\path\to\extracted\mcp-server\server\index.js"
```

In a session, `/mcp` lets you disable or re-enable it.

**Other MCP clients (Cursor, Cline, …):** add a stdio server with command `node` and argument
`C:\path\to\extracted\mcp-server\server\index.js`.

## 3. Try it

With a drawing open in Civil 3D, ask your AI app to run `civil3d_health`, or something like
"what surfaces and alignments are in this drawing?".

## Good to know

- Risky changes (deleting, writing files, C# and AutoCAD commands) ask for approval first, and each change the AI
  makes is a single `UNDO` step.
- The assistant learns as you work. With your OK it saves, under `Documents\Project Knowledge\civil3d`: your
  preferences and rules (`preferences.json`, read by the AI at the start of every chat), lessons about the Civil 3D API
  (`memory\lessons.jsonl`), skills (`skills\`) and scripts (`scripts\`, runnable in Civil 3D with `MCPRUN`). Nothing
  is thrown away: older versions of skills and scripts go to an `_archive` folder. These are plain files you can open and edit, and updates never
  overwrite them.
- Each job also gets a **User Knowledge** folder, `Documents\Project Knowledge\projects\<job>\User Knowledge`,
  for your own documents about that job: proposal guidelines, building-type requirements, client standards, design
  manuals, code books (subfolders are fine). The assistant lists, searches and reads them, follows the ones that
  apply and names them, and tells you when one conflicts with the drawings. It reads text, Word, Excel and PowerPoint
  files itself; PDFs and scans need [Project Analyzer](https://github.com/michaelwachter20/project-analyzer).
- Civil 3D MCP works on its own. If Project Analyzer or TBC MCP are installed on the same PC, they share the
  `Project Knowledge` folder automatically: no setup, and their versions don't have to match.
- Already have a `Documents\Civil3DMcp-KnowledgeBase` folder from an earlier version? It keeps working as it is, and
  this version moves its own files into a `civil3d` subfolder. Once every suite tool you use is updated, you can
  close them and rename the folder to `Project Knowledge`; they find it there on their next start.
- The plugin log is at `%LOCALAPPDATA%\Civil3DMcpPlugin\plugin.log`.
- Don't also `NETLOAD` the plugin from another folder into the same Civil 3D; use one copy or the other.
- Full documentation: {{URL}}
