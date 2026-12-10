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
import { existsSync, readFileSync, statSync, writeFileSync, unlinkSync } from "node:fs";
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
const OVERLAY_ALIVE = path.join(OVERLAY_DIR, "overlay.alive");
const CANCEL_FLAG = path.join(OVERLAY_DIR, "cancel.flag");
const AGENT_NAME = "DeepSeek Harness";
const IDLE_SECONDS = 8;
const CALL_TIMEOUT_MS = 20000;
// The overlay rewrites overlay.alive about once a second while it runs.
const HEARTBEAT_STALE_MS = 5000;
// A lock younger than this may belong to an overlay that is still starting up.
const LOCK_GRACE_MS = 3000;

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

function pidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === "EPERM"; }
}

/**
 * "running": lock held by a live overlay with a fresh heartbeat.
 * "starting": lock is too young to judge.
 * "stale": lock left behind by an overlay that was killed or hung.
 * "stopped": no lock.
 */
function overlayState() {
  let lockStat;
  try { lockStat = statSync(OVERLAY_LOCK); } catch { return "stopped"; }
  let pid = NaN;
  try { pid = Number.parseInt(readFileSync(OVERLAY_LOCK, "utf8").trim(), 10); } catch { /* racing a write */ }
  let beatFresh = false;
  try { beatFresh = Date.now() - statSync(OVERLAY_ALIVE).mtimeMs < HEARTBEAT_STALE_MS; } catch { /* no heartbeat */ }
  if (pidAlive(pid) && beatFresh) return "running";
  if (Date.now() - lockStat.mtimeMs < LOCK_GRACE_MS) return "starting";
  return "stale";
}

/** True only for a live overlay; a stale lock is cleared so a new one can start. */
function overlayRunning() {
  const state = overlayState();
  if (state === "stale") {
    try { unlinkSync(OVERLAY_LOCK); } catch { /* already gone */ }
    try { unlinkSync(OVERLAY_ALIVE); } catch { /* already gone */ }
    return false;
  }
  return state === "running";
}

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

// ---------------------------------------------------------------- argument checks
// Models sometimes send 512.5 or "512" for an integer. Round what is clearly a
// number and reject everything else, so a bad value can never become a click
// at (0,0).
function num(a, key, { required = false, min = -1e6, max = 1e6, def, round = true } = {}) {
  let v = a[key];
  if (v === undefined || v === null || v === "") {
    if (required) throw new Error(`${key} is required`);
    return def;
  }
  if (typeof v === "string" && /^\s*-?\d+(\.\d+)?\s*$/.test(v)) v = Number(v);
  if (typeof v !== "number" || !Number.isFinite(v)) throw new Error(`${key} must be a number, got ${JSON.stringify(a[key])}`);
  if (round) v = Math.round(v);
  else if (!Number.isInteger(v)) throw new Error(`${key} must be an integer, got ${JSON.stringify(a[key])}`);
  if (v < min || v > max) throw new Error(`${key} must be between ${min} and ${max}, got ${v}`);
  return v;
}

const BUTTONS = new Set(["left", "right", "middle"]);
function button(a) {
  const b = a.button ?? "left";
  if (!BUTTONS.has(b)) throw new Error(`button must be left, right or middle, got ${JSON.stringify(b)}`);
  return b;
}

// ---------------------------------------------------------------- coordinate spaces
// Screenshots are usually downscaled (maxw) and window captures start at the
// window's corner, so pixels read off a PNG are not screen pixels. The last
// capture is remembered so callers can pass space:"image" and let the server
// convert.
let lastShot = null;   // { x, y, w, h, srcW, srcH }

const SPACE_PROP = {
  type: "string", enum: ["screen", "image"],
  description: "screen (default): physical screen pixels. image: pixels of the most recent gui_screenshot PNG; the server converts them.",
};

function space(a) {
  const s = a.space ?? "screen";
  if (s !== "screen" && s !== "image") throw new Error(`space must be screen or image, got ${JSON.stringify(s)}`);
  return s;
}

/** Read a coordinate pair and return it in physical screen pixels. */
function point(a, kx, ky, sp, required = true) {
  const x = num(a, kx, { required });
  const y = num(a, ky, { required });
  if (x === undefined && y === undefined) return null;
  if (x === undefined || y === undefined) throw new Error(`give both ${kx} and ${ky}, or neither`);
  if (sp === "screen") return [x, y];
  if (!lastShot) throw new Error("space:image needs a gui_screenshot first");
  const s = lastShot;
  if (x < 0 || y < 0 || x >= s.w || y >= s.h) {
    throw new Error(`(${kx},${ky})=(${x},${y}) is outside the last screenshot (${s.w}x${s.h})`);
  }
  // Map to the centre of the source pixels covered by this image pixel.
  return [
    s.x + Math.min(s.srcW - 1, Math.floor((x + 0.5) * s.srcW / s.w)),
    s.y + Math.min(s.srcH - 1, Math.floor((y + 0.5) * s.srcH / s.h)),
  ];
}

/** Window selector shared by focus and screenshot: "hwnd <n>" or "title <b64>". */
function windowSelector(a) {
  if (a.hwnd !== undefined) return ["hwnd", String(num(a, "hwnd", { round: false, min: 1, max: Number.MAX_SAFE_INTEGER }))];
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

def("gui_screenshot", "Save a PNG screenshot and return its path, the captured screen rectangle and the scale. The PNG is usually downscaled and window captures start at the window corner, so to click something you see in it pass space:\"image\" with the PNG's pixel coordinates (or convert: screen = origin + png * scale).", {
  type: "object",
  properties: {
    out: { type: "string", description: "Absolute path of the PNG to write." },
    hwnd: { type: "integer", description: "Window handle to capture instead of the whole screen." },
    title: { type: "string", description: "Part of a window title to capture instead of the whole screen." },
    maxw: { type: "integer", description: "Downscale so the PNG is at most this many pixels wide; 0 keeps full size. Default 1600, which keeps text readable while costing far fewer tokens." },
  },
  required: ["out"], additionalProperties: false,
}, async (a) => {
  if (typeof a.out !== "string" || !a.out.toLowerCase().endsWith(".png")) throw new Error("out must end with .png");
  const maxw = num(a, "maxw", { def: 1600, min: 0, max: 100000 });
  const args = ["screenshot", b64(a.out), ...windowSelector(a)];
  if (maxw > 0) args.push("maxw", String(maxw));
  const r = await helper(args);
  if ([r.x, r.y, r.w, r.h, r.srcW, r.srcH].every(Number.isFinite) && r.w > 0 && r.h > 0) {
    lastShot = { x: r.x, y: r.y, w: r.w, h: r.h, srcW: r.srcW, srcH: r.srcH };
    r.origin = [r.x, r.y];
    r.scale = Math.round((r.srcW / r.w) * 10000) / 10000;
    r.coords = r.scale === 1 && r.x === 0 && r.y === 0
      ? "PNG pixels equal screen pixels"
      : `PNG pixels are not screen pixels: pass space:"image" to gui_click/gui_drag/gui_scroll, or use screen = origin + png*${r.scale}`;
  }
  if (existsSync(a.out)) r.bytes = statSync(a.out).size;
  return r;
});

def("gui_click", "Glide the pointer to a pixel and click. Use space:\"image\" for coordinates read off the last gui_screenshot PNG; the default is physical screen pixels (gui_screen, gui_windows rects).", {
  type: "object",
  properties: {
    x: { type: "integer", description: "x in pixels of the chosen space." },
    y: { type: "integer", description: "y in pixels of the chosen space." },
    space: SPACE_PROP,
    button: { type: "string", enum: ["left", "right", "middle"], description: "left (default), right or middle." },
    count: { type: "integer", description: "Number of clicks (1-10), e.g. 2 for a double click." },
  },
  required: ["x", "y"], additionalProperties: false,
}, async (a) => {
  const [x, y] = point(a, "x", "y", space(a));
  const count = num(a, "count", { def: 1, min: 1, max: 10 });
  const r = await helper(["click", String(x), String(y), button(a), String(count)]);
  return a.space === "image" ? { ...r, from: [num(a, "x"), num(a, "y")], space: "image" } : r;
});

def("gui_drag", "Press at one pixel, glide to another and release. For sliders, drag-and-drop, selection rectangles, faders and clips. Use space:\"image\" for coordinates read off the last gui_screenshot PNG.", {
  type: "object",
  properties: {
    x1: { type: "integer", description: "Start x." },
    y1: { type: "integer", description: "Start y." },
    x2: { type: "integer", description: "End x." },
    y2: { type: "integer", description: "End y." },
    space: SPACE_PROP,
    button: { type: "string", enum: ["left", "right", "middle"], description: "left (default), right or middle." },
  },
  required: ["x1", "y1", "x2", "y2"], additionalProperties: false,
}, async (a) => {
  const sp = space(a);
  const [x1, y1] = point(a, "x1", "y1", sp);
  const [x2, y2] = point(a, "x2", "y2", sp);
  return helper(["drag", String(x1), String(y1), String(x2), String(y2), button(a)]);
});

def("gui_scroll", "Turn the mouse wheel, optionally placing the pointer first. One notch is 120; negative scrolls down.", {
  type: "object",
  properties: {
    delta: { type: "integer", description: "Wheel delta; one notch is 120, negative scrolls down." },
    x: { type: "integer", description: "x to place the pointer at first (give y too)." },
    y: { type: "integer", description: "y to place the pointer at first (give x too)." },
    space: SPACE_PROP,
  },
  required: ["delta"], additionalProperties: false,
}, async (a) => {
  const delta = num(a, "delta", { required: true, min: -120 * 50, max: 120 * 50 });
  if (delta === 0) throw new Error("delta must not be 0");
  const at = point(a, "x", "y", space(a), false);
  // One wheel event is clamped to a single notch by most applications, so a
  // large delta has to be delivered as several separate events.
  const notches = Math.max(1, Math.round(Math.abs(delta) / 120));
  const step = delta < 0 ? -120 : 120;
  for (let i = 0; i < notches; i++) {
    const args = ["scroll", String(step)];
    if (i === 0 && at) args.push(String(at[0]), String(at[1]));
    await helper(args);
  }
  return at ? { ok: true, delta, notches, at } : { ok: true, delta, notches };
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
  if (typeof a.text !== "string" || !a.text) throw new Error("text is empty");
  const mode = a.method || "auto";
  if (!["auto", "keys", "clipboard"].includes(mode)) throw new Error(`method must be auto, keys or clipboard, got ${JSON.stringify(mode)}`);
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
    repeat: { type: "integer", description: "How many times to press the combination (1-100)." },
  },
  required: ["combo"], additionalProperties: false,
}, async (a) => {
  if (typeof a.combo !== "string" || !a.combo.trim()) throw new Error("combo is empty");
  const repeat = num(a, "repeat", { def: 1, min: 1, max: 100 });
  return helper(["key", b64(a.combo), String(repeat)]);
});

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
      serverInfo: { name: "dsh-gui", version: "1.4.0" },
      instructions:
        "Control the Windows desktop. Typical loop: gui_windows (or gui_focus) to pick a target, " +
        "gui_screenshot to look at it, then gui_click / gui_drag / gui_type / gui_key, then " +
        "gui_screenshot again to check the result. Coordinates default to physical screen pixels; " +
        "screenshots are usually downscaled, so when clicking something seen in the last screenshot " +
        "pass space:\"image\" with the PNG's pixel coordinates.",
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
