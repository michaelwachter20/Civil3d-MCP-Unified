# Third-Party Notices

civil3d-mcp-unified is a fork of Sacred-G/Civil3D-mcp, maintained by Michael Wachter,
that incorporates code from barbosaihan/civil3d-mcp. Both are MIT-licensed; their
copyright notices are kept in [LICENSE](./LICENSE) and below.

## Sacred-G/Civil3D-mcp

The base of this repository: the Node MCP server, the Civil 3D plugin, 200+ tools, the approval policy, and host execution.
Author: Steven Bouldin. Source: https://github.com/Sacred-G/Civil3D-mcp.
License: MIT. Its LICENSE file carries the notice "Copyright (c) 2025 lisiting01"; this repository's
LICENSE keeps that notice and adds "Copyright (c) 2026 Steven Bouldin (Sacred-G)" and
"Copyright (c) 2026 Michael Wachter" for their work on the fork.

## barbosaihan/civil3d-mcp

The Roslyn C# execution engine (adapted into `Civil3D-MCP-Plugin/ScriptEngine.cs`,
`ScriptContext.cs` and `ScriptSandbox.cs`), the code-execution tool design, and the
original templates in `skills/`.
Source: https://github.com/barbosaihan/civil3d-mcp

```
MIT License

Copyright (c) 2025 lisiting01

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Packages that ship with a release

**In the Civil 3D plugin:** the Roslyn C# compiler, `Microsoft.CodeAnalysis*.dll` (https://github.com/dotnet/roslyn).
Copyright (c) .NET Foundation and Contributors. MIT License, the text above.

**In the MCP server:** the npm packages listed under `dependencies` in `package.json` and the packages they need, such as
`@modelcontextprotocol/sdk`, `zod`, `minisearch`, `parse5` and `css-select`. All are under the MIT, ISC, BSD-2-Clause or
BSD-3-Clause license. Each one's own license and copyright notice is in its folder under `node_modules/`.
