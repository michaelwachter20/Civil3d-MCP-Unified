// Sends one JSON-RPC request straight to the plugin (bypasses the MCP server and approval flow).
// Usage: node scripts/try-rpc.mjs <method> ['<json params>']
// A developer's debugging aid, run by hand only: Civil 3D must be open with the AI connection on. It uses the session
// the compiled server would (build/utils/sessionRegistry.js: the only running session, or CIVIL3D_PORT; run
// npm run build first) and sends that session's key, as the MCP server does. Because it skips the MCP server, nothing
// asks for approval: a write method changes the drawing at once (still one undo step, through the plugin's host gate).
// Use read methods unless the drawing is disposable. Prints the first complete JSON response, then closes.
import net from "node:net";
import { resolveTarget } from "../build/utils/sessionRegistry.js";

const [method, params = "{}"] = process.argv.slice(2);
if (!method) {
  console.error("Usage: node scripts/try-rpc.mjs <method> ['<json params>']");
  process.exit(2);
}

const target = resolveTarget();
const socket = net.connect(target.port, target.host, () =>
  socket.write(JSON.stringify({ jsonrpc: "2.0", id: 1, method, params: JSON.parse(params), ...(target.key ? { auth: target.key } : {}) })));
let data = "";
socket.on("data", (chunk) => {
  data += chunk;
  try {
    console.log(JSON.stringify(JSON.parse(data), null, 2));
    socket.end();
  } catch {
    // Wait for the rest of the response.
  }
});
socket.on("error", (error) => {
  console.error(error.message);
  process.exit(1);
});
