# Civil 3D MCP for Claude Desktop

This extension starts the Civil 3D MCP Node.js server automatically when Claude
Desktop enables it. It is self-contained and does not run `npm install` on the
user's machine.

## Required Civil 3D setup

The extension installs the Claude-side MCP server. Autodesk Civil 3D 2027 must
be open with `Civil3DMcpPlugin.dll` loaded separately:

1. Close Civil 3D and run `Install-Civil3DPlugin.cmd` from the release zip.
2. Start Civil 3D. On the **Civil 3D MCP** ribbon tab, click **AI Connection**
   (it is off every time Civil 3D starts).

The extension finds the running Civil 3D by itself; there is no port to enter.

## Autodesk help

The `civil3d_help` tool searches Autodesk's public online help first (turn off **Search
Autodesk's online help** to keep every search on this computer) and, when that can't
answer, Autodesk Civil 3D Offline Help, which the extension finds under Program Files.
From the installed help it can return the matching
screenshots, diagrams, and Autodesk tutorial videos with each topic. Video-aware
clients receive a player and all clients receive a direct MP4 fallback. The
installed help works even when Civil 3D is not open or the machine is offline;
video playback requires internet access. If help is stored elsewhere, set the
optional **Civil 3D offline help folder** setting to its `Help` directory.

## Claude Desktop installation

1. Open **Claude Desktop > Settings > Extensions**.
2. Open **Advanced settings** and select **Install Extension**.
3. Select the versioned `.mcpb` file.
4. Accept the default connection settings for a standard local installation.
5. Start Civil 3D, turn on **AI Connection**, and ask Claude to run
   `civil3d_health`.

The `.dxt` file produced beside the `.mcpb` is a byte-for-byte legacy
compatibility copy for older Claude Desktop releases. Current releases use the
`.mcpb` filename.

Source, native plugin build instructions, and troubleshooting:
https://github.com/michaelwachter20/civil3d-mcp-unified
