#!/usr/bin/env node
/**
 * GUI control MCP server (stdio, zero dependencies).
 *
 * Exposes screen capture, window management, mouse and keyboard input as MCP
 * tools. All real work happens in gui-helper.exe next to this file, kept alive
 * as a worker process (one command per stdin line, one JSON reply per stdout
 * line) so an action costs a pipe round-trip instead of a process start-up.
 *
 * Transport: newline-delimited JSON-RPC 2.0 on stdin/stdout.
 */
import { execFileSync, spawn } from "node:child_process";
import { existsSync, statSync, writeFileSync, unlinkSync } from "node:fs";
import { randomUUID } from "node:crypto";
import { fileURLToPath } from "node:url";
import os from "node:os";
import path from "node:path";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const HELPER = path.join(HERE, "gui-helper.exe");
const OVERLAY = path.join(HERE, "gui-overlay.exe");
const OVERLAY_DIR = process.env.DSH_OVERLAY_DIR || path.join(os.homedir(), ".dsh", "gui-overlay");
const OVERLAY_LOCK = path.join(OVERLAY_DIR, "overlay.lock");
const OVERLAY_TOUCH = path.join(OVERLAY_DIR, "overlay.touch");
const CANCEL_FLAG = path.join(OVERLAY_DIR, "cancel.flag");
const AGENT_NAME = "DeepSeek Harness";
const IDLE_SECONDS = 8;
const CALL_TIMEOUT_MS = 20000;

const b64 = (s) => Buffer.from(String(s), "utf8").toString("base64");

// ------------------------------------------------------------ helper worker
// One long-lived gui-helper.exe. Calls are serialised through a queue because
// the worker handles one command line at a time.
let worker = null;
let workerBuf = "";
let pending = null;
let pendingTimer = null;
let queue = Promise.resolve();

function killWorker() {
  const w = worker;
  worker = null;
  workerBuf = "";
  if (!w) return;
  try { w.stdin.end(); } catch { /* already gone */ }
  try { w.kill(); } catch { /* already gone */ }
}

function spawnWorker() {
  const child = spawn(HELPER, ["serve"], { windowsHide: true, stdio: ["pipe", "pipe", "ignore"] });
  child.stdout.setEncoding("utf8");
  child.stdout.on("data", (chunk) => {
    workerBuf += chunk;
    let nl;
    while ((nl = workerBuf.indexOf("\n")) >= 0) {
      const line = workerBuf.slice(0, nl).trim();
      workerBuf = workerBuf.slice(nl + 1);
      if (!line) continue;
      const p = pending;
      pending = null;
      if (pendingTimer) { clearTimeout(pendingTimer); pendingTimer = null; }
      if (!p) continue;
      let parsed = null;
      try { parsed = JSON.parse(line); } catch {
        p.reject(new Error(`gui-helper sent a malformed reply: ${line.slice(0, 200)}`));
        continue;
      }
      if (parsed.ok === false) p.reject(new Error(parsed.error || "gui-helper reported a failure"));
      else p.resolve(parsed);
    }
  });
  child.on("error", () => { /* surfaced by the next call */ });
  child.on("exit", () => {
    if (worker === child) { worker = null; workerBuf = ""; }
    const p = pending;
    pending = null;
    if (pendingTimer) { clearTimeout(pendingTimer); pendingTimer = null; }
    if (p) p.reject(new Error("gui-helper exited unexpectedly"));
  });
  return child;
}

function send(cmd, timeoutMs = CALL_TIMEOUT_MS) {
  return new Promise((resolve, reject) => {
    if (!existsSync(HELPER)) {
      reject(new Error(`gui-helper.exe is missing at ${HELPER}`));
      return;
    }
    if (!worker) worker = spawnWorker();
    pending = { resolve, reject };
    pendingTimer = setTimeout(() => {
      const p = pending;
      pending = null;
      pendingTimer = null;
      killWorker();
      if (p) p.reject(new Error(`gui-helper did not answer within ${timeoutMs} ms`));
    }, timeoutMs);
    try {
      worker.stdin.write(cmd + "\n");
    } catch {
      const p = pending;
      pending = null;
      killWorker();
      if (p) p.reject(new Error("gui-helper pipe is closed"));
    }
  });
}

/** Queue one command; retry once if the worker had died between calls. */
function helper(parts, timeoutMs = CALL_TIMEOUT_MS) {
  const cmd = parts.join(" ");
  const run = queue.then(() => send(cmd, timeoutMs).catch((e) => {
    if (!/exited unexpectedly|pipe is closed/.test(e.message)) throw e;
    killWorker();
    return send(cmd, timeoutMs);
  }));
  queue = run.then(() => { }, () => { });
  return run;
}

process.on("exit", killWorker);
for (const sig of ["SIGINT", "SIGTERM", "SIGHUP"]) {
  try { process.on(sig, () => { killWorker(); process.exit(0); }); } catch { /* not all signals exist */ }
}

// ------------------------------------------------------------ overlay session
const sleepMs = (ms) => new Promise((r) => setTimeout(r, ms));

const overlayRunning = () => existsSync(OVERLAY_LOCK);

function touchOverlay() {
  try { writeFileSync(OVERLAY_TOUCH, new Date().toISOString()); } catch { /* overlay already gone */ }
}

let armingPromise = null;

/**
 * Show the "an agent is driving this computer" overlay and keep it awake.
 * If the user pressed Escape, refuse instead of silently resuming: a cancelled
 * session must not be restarted by the next tool call.
 */
async function armOverlay() {
  if (existsSync(CANCEL_FLAG)) {
    try { unlinkSync(CANCEL_FLAG); } catch { }
    try { if (overlayRunning()) unlinkSync(OVERLAY_LOCK); } catch { }
    throw new Error("The user pressed ESC and cancelled GUI control. Stop and ask the user how to proceed; do not retry.");
  }
  if (!existsSync(OVERLAY)) return;
  if (!overlayRunning()) {
    if (!armingPromise) {
      armingPromise = (async () => {
        try {
          const child = spawn(OVERLAY, ["start", "--idle", String(IDLE_SECONDS), "--agent", AGENT_NAME],
            { detached: true, stdio: "ignore", windowsHide: true });
          child.on("error", () => { /* overlay is optional */ });
          child.unref();
          for (let i = 0; i < 40 && !overlayRunning(); i++) await sleepMs(20);
        } finally {
          armingPromise = null;
        }
      })();
    }
    await armingPromise;
  }
  touchOverlay();
}

/** Desktop-acting tools mark the session active; read-only ones do not. */
const ARMING = new Set(["gui_focus", "gui_click", "gui_drag", "gui_scroll", "gui_type", "gui_key"]);

const tools = [];
const def = (name, description, inputSchema, handler) =>
  tools.push({ name, description, inputSchema, handler });

/**
 * Type text by putting it on the clipboard and pressing Ctrl+V.
 * Needed for non-ASCII text: an active input method intercepts Unicode key
 * events and turns them into composition garbage, while ASCII types cleanly.
 */
function pasteViaClipboard(text) {
  const tmp = path.join(os.tmpdir(), `dsh-gui-${randomUUID()}.txt`);
  writeFileSync(tmp, text, "utf8");
  try {
    const safeTmp = tmp.replace(/'/g, "''");
    execFileSync("powershell.exe",
      ["-NoProfile", "-NonInteractive", "-Command",
        `Get-Content -LiteralPath '${safeTmp}' -Raw -Encoding UTF8 | Set-Clipboard`],
      { windowsHide: true, timeout: 20000, stdio: "ignore" });
    return helper(["key", b64("ctrl+v")]).then((r) => ({ ...r, method: "clipboard" }));
  } finally {
    try { unlinkSync(tmp); } catch { /* temp file may already be gone */ }
  }
}

/** Window selector shared by focus and screenshot: "hwnd <n>" or "title <b64>". */
function windowSelector(a) {
  if (a.hwnd !== undefined) return ["hwnd", String(a.hwnd)];
  if (a.title) return ["title", b64(a.title)];
  return [];
}

// ---------------------------------------------------------------- tools
def("gui_screen", "Primary screen size in pixels and the current pointer position. Call it before clicking so coordinates are grounded in the real display.", {
  type: "object", properties: {}, additionalProperties: false,
}, async () => helper(["screen"]));

def("gui_windows", "List top-level windows with hwnd, title, class, process and screen rect. Use it to find a window before focusing or capturing it.", {
  type: "object",
  properties: {
    filter: { type: "string", description: "Only windows whose title, process or class contains this text." },
    includeHidden: { type: "boolean", description: "Also include untitled and invisible windows." },
  },
  additionalProperties: false,
}, async (a) => {
  const args = ["windows"];
  if (a.filter || a.includeHidden) args.push(a.filter ? b64(a.filter) : b64(""));
  if (a.includeHidden) args.push("all");
  return helper(args);
});

def("gui_focus", "Bring a window to the foreground (restoring it if minimised) so later keys reach it. Identify it by hwnd or by part of its title.", {
  type: "object",
  properties: {
    hwnd: { type: "integer", description: "Window handle from gui_windows." },
    title: { type: "string", description: "Part of the window title, used when no hwnd is given." },
  },
  additionalProperties: false,
}, async (a) => {
  const sel = windowSelector(a);
  if (sel.length === 0) throw new Error("give either hwnd or title");
  return helper(["focus", ...sel]);
});

def("gui_screenshot", "Save a PNG screenshot and return its absolute path plus the captured rectangle. Read the returned path with the image reader to actually see the screen.", {
  type: "object",
  properties: {
    out: { type: "string", description: "Absolute path of the PNG to write." },
    hwnd: { type: "integer", description: "Window handle to capture instead of the whole screen." },
    title: { type: "string", description: "Part of a window title to capture instead of the whole screen." },
    maxw: { type: "integer", description: "Downscale so the PNG is at most this many pixels wide; 0 keeps full size. Default 1600, which keeps text readable while costing far fewer tokens." },
  },
  required: ["out"], additionalProperties: false,
}, async (a) => {
  if (!a.out.toLowerCase().endsWith(".png")) throw new Error("out must end with .png");
  const maxw = a.maxw === undefined ? 1600 : a.maxw;
  const args = ["screenshot", b64(a.out), ...windowSelector(a)];
  if (maxw > 0) args.push("maxw", String(maxw));
  const r = await helper(args);
  if (existsSync(a.out)) r.bytes = statSync(a.out).size;
  return r;
});

def("gui_click", "Glide the pointer to a screen pixel and click. Coordinates are physical pixels from gui_screen and gui_screenshot.", {
  type: "object",
  properties: {
    x: { type: "integer", description: "Screen x in pixels." },
    y: { type: "integer", description: "Screen y in pixels." },
    button: { type: "string", enum: ["left", "right", "middle"], description: "left (default), right or middle." },
    count: { type: "integer", description: "Number of clicks, e.g. 2 for a double click." },
  },
  required: ["x", "y"], additionalProperties: false,
}, async (a) => helper(["click", String(a.x), String(a.y), a.button || "left", String(a.count ?? 1)]));

def("gui_drag", "Press at one pixel, glide to another and release. For sliders, drag-and-drop, selection rectangles, faders and clips.", {
  type: "object",
  properties: {
    x1: { type: "integer", description: "Start screen x." },
    y1: { type: "integer", description: "Start screen y." },
    x2: { type: "integer", description: "End screen x." },
    y2: { type: "integer", description: "End screen y." },
    button: { type: "string", enum: ["left", "right", "middle"], description: "left (default), right or middle." },
  },
  required: ["x1", "y1", "x2", "y2"], additionalProperties: false,
}, async (a) => helper(["drag", String(a.x1), String(a.y1), String(a.x2), String(a.y2), a.button || "left"]));

def("gui_scroll", "Turn the mouse wheel, optionally placing the pointer first. One notch is 120; negative scrolls down.", {
  type: "object",
  properties: {
    delta: { type: "integer", description: "Wheel delta; one notch is 120, negative scrolls down." },
    x: { type: "integer", description: "Screen x to place the pointer at first." },
    y: { type: "integer", description: "Screen y to place the pointer at first." },
  },
  required: ["delta"], additionalProperties: false,
}, async (a) => {
  // One wheel event is clamped to a single notch by most applications, so a
  // large delta has to be delivered as several separate events.
  const notches = Math.max(1, Math.round(Math.abs(a.delta) / 120));
  const step = a.delta < 0 ? -120 : 120;
  for (let i = 0; i < notches; i++) {
    const args = ["scroll", String(step)];
    if (i === 0 && a.x !== undefined && a.y !== undefined) args.push(String(a.x), String(a.y));
    await helper(args);
  }
  return { ok: true, delta: a.delta, notches };
});

def("gui_type", "Type text into the focused window; focus it first with gui_focus. Plain ASCII is sent as keystrokes, anything else is pasted through the clipboard because an input method corrupts non-ASCII keystrokes.", {
  type: "object",
  properties: {
    text: { type: "string", description: "The exact text to type." },
    method: {
      type: "string",
      enum: ["auto", "keys", "clipboard"],
      description: "auto (default) picks keystrokes for ASCII and clipboard otherwise; keys forces keystrokes; clipboard forces a paste.",
    },
  },
  required: ["text"], additionalProperties: false,
}, async (a) => {
  if (!a.text) throw new Error("text is empty");
  const mode = a.method || "auto";
  const asciiOnly = /^[\x20-\x7e]*$/.test(a.text);
  if (mode === "clipboard" || (mode === "auto" && !asciiOnly)) {
    return { ...(await pasteViaClipboard(a.text)), length: a.text.length };
  }
  return { ...(await helper(["type", b64(a.text)])), method: "keys" };
});

def("gui_key", "Press a key combination in the focused window, such as ctrl+s, alt+f4, enter, shift+tab or ctrl+shift+z.", {
  type: "object",
  properties: {
    combo: { type: "string", description: "Keys joined with +, for example ctrl+s." },
    repeat: { type: "integer", description: "How many times to press the combination." },
  },
  required: ["combo"], additionalProperties: false,
}, async (a) => helper(["key", b64(a.combo), String(a.repeat ?? 1)]));

def("gui_overlay", "Show or hide the desktop indicator that tells the user an agent is driving their computer (animated blue frame, banner with a cancel hint). It appears automatically on the first input action; use this tool only to check or change it explicitly. After the user presses ESC, input tools refuse to run until the user is asked.", {
  type: "object",
  properties: {
    action: { type: "string", enum: ["show", "hide", "status"], description: "show arms the overlay, hide dismisses it, status reports it." },
  },
  required: ["action"], additionalProperties: false,
}, async (a) => {
  if (a.action === "hide") {
    try { if (overlayRunning()) unlinkSync(OVERLAY_LOCK); } catch { }
    return { ok: true, running: false };
  }
  if (a.action === "show") {
    await armOverlay();
    return { ok: true, running: true };
  }
  return { ok: true, running: overlayRunning(), cancelled: existsSync(CANCEL_FLAG) };
});

// Any tool that touches the desktop arms the overlay first and refreshes it
// afterwards, so the indicator disappears a few seconds after the agent stops.
for (const t of tools) {
  if (!ARMING.has(t.name)) continue;
  const inner = t.handler;
  t.handler = async (args) => {
    await armOverlay();
    try {
      return await inner(args);
    } finally {
      touchOverlay();
    }
  };
}

// ---------------------------------------------------------------- MCP protocol
// The client advertises its newest revision first, but its server-side
// validation rejects that draft being echoed back, so answer with the newest
// legacy revision it is known to accept.
const LEGACY_PROTOCOLS = ["2025-06-18", "2025-03-26", "2024-11-05"];
const PREFERRED_PROTOCOL = "2025-06-18";

const negotiateProtocol = (asked) => (LEGACY_PROTOCOLS.includes(asked) ? asked : PREFERRED_PROTOCOL);
const sendMsg = (msg) => process.stdout.write(JSON.stringify(msg) + "\n");

async function handleRequest(req) {
  const { id, method, params } = req;
  const reply = (result) => sendMsg({ jsonrpc: "2.0", id, result });
  const fail = (code, message) => sendMsg({ jsonrpc: "2.0", id, error: { code, message } });

  if (method === "initialize") {
    // Warm the worker now so the first real action is already a pipe round-trip
    // instead of paying the process start-up cost.
    if (existsSync(HELPER)) helper(["ping"]).catch(() => { });
    return reply({
      protocolVersion: negotiateProtocol(params?.protocolVersion),
      capabilities: { tools: { listChanged: false } },
      serverInfo: { name: "dsh-gui", version: "1.3.0" },
      instructions:
        "Control the Windows desktop. Typical loop: gui_windows (or gui_focus) to pick a target, " +
        "gui_screenshot to look at it, then gui_click / gui_drag / gui_type / gui_key, then " +
        "gui_screenshot again to check the result. Coordinates are physical screen pixels.",
    });
  }
  if (method === "tools/list") {
    return reply({ tools: tools.map((t) => ({ name: t.name, description: t.description, inputSchema: t.inputSchema })) });
  }
  if (method === "tools/call") {
    const name = params?.name;
    const tool = tools.find((t) => t.name === name);
    if (!tool) return fail(-32602, `unknown tool: ${name}`);
    try {
      const result = await tool.handler(params?.arguments ?? {});
      return reply({ content: [{ type: "text", text: JSON.stringify(result) }] });
    } catch (e) {
      return reply({ content: [{ type: "text", text: `ERROR: ${e.message}` }], isError: true });
    }
  }
  if (method === "ping") return reply({});
  if (method && method.startsWith("notifications/")) return;
  if (method === "resources/list") return reply({ resources: [] });
  if (method === "prompts/list") return reply({ prompts: [] });
  return fail(-32601, `method not supported: ${method}`);
}

let buffer = "";
let inflight = 0;
let stdinEnded = false;
const maybeExit = () => { if (stdinEnded && inflight === 0) { killWorker(); process.exit(0); } };

process.stdin.setEncoding("utf8");
process.stdin.on("data", (chunk) => {
  buffer += chunk;
  let nl;
  while ((nl = buffer.indexOf("\n")) >= 0) {
    const line = buffer.slice(0, nl).trim();
    buffer = buffer.slice(nl + 1);
    if (!line) continue;
    let msg;
    try { msg = JSON.parse(line); } catch { continue; }
    if (msg.id === undefined) continue;
    inflight++;
    handleRequest(msg)
      .catch((e) => sendMsg({ jsonrpc: "2.0", id: msg.id, error: { code: -32603, message: String(e?.message || e) } }))
      .finally(() => { inflight--; maybeExit(); });
  }
});
process.stdin.on("end", () => { stdinEnded = true; maybeExit(); });
process.stdin.on("close", () => { stdinEnded = true; maybeExit(); });
