# GUI Control for DeepSeek Harness

English | [简体中文](README.zh-CN.md)

A zero-dependency MCP plugin bundle that gives a [DeepSeek Harness](https://github.com/deepseek-ai) (DSH) agent
eyes and hands on a Windows desktop: screen capture, window discovery and focus, mouse
click / drag / scroll, text entry, and key combinations.

While the agent is in control, the screen edge glows with an animated blue frame, a banner
names the agent driving the machine, and any custom `.ani` cursor set placed in `cursors\`
is applied automatically. Pressing **ESC** hands control straight back to the user.

The bundle is plain Node.js plus two single-file C# Win32 helpers compiled with Windows'
built-in .NET Framework 4.x compiler: **no npm install, no network access, no third-party dependencies.**

## Tools

| Tool | What it does |
| --- | --- |
| `gui_screen` | Primary screen size and current pointer position. |
| `gui_windows` | List top-level windows (hwnd, title, class, process, screen rect); optional substring filter. |
| `gui_focus` | Bring a window to the foreground, restoring it if minimised. |
| `gui_screenshot` | Capture the screen or a single window to a PNG; `maxw` downscales to save tokens. Returns `origin` and `scale` for mapping PNG pixels to the screen. |
| `gui_click` | Glide the pointer to a pixel and click (`left` / `right` / `middle`, 1–10 clicks). Accepts `space: "image"`. |
| `gui_drag` | Press, glide, release — for sliders, drag-and-drop, selection rectangles, and clips. |
| `gui_scroll` | Turn the wheel, optionally placing the pointer first. |
| `gui_type` | Type text into the focused window; plain single-line ASCII as keystrokes, everything else via clipboard. |
| `gui_key` | Send a key combination such as `ctrl+s`, `alt+f4`, or `ctrl+shift+z`. |
| `gui_overlay` | Show, hide, or query the on-screen indicator. |

Design details:

- **Human-like pointer motion.** Movement follows a cubic ease-in-out velocity curve (slow start,
  fast middle, slow landing) with a distance-adaptive duration of 90–420 ms, so clicks look
  natural rather than teleporting.
- **Instant response.** `gui-helper.exe` stays resident as a worker process, so an action
  costs one pipe round-trip instead of a process start-up: about 90 ms for the first call
  (including spawn) and about 1 ms for subsequent calls.
- **Token-friendly output.** Compact tool descriptions, single-line JSON results, and
  screenshots downscaled to 1600 px wide by default (`maxw: 0` keeps native resolution).
- **Non-blocking indicator.** The overlay uses layered, click-through windows, so it never
  steals focus or swallows clicks.
- **Interruptible.** ESC is observed globally without consuming the key; pressing it stops
  further GUI tool calls and restores the original pointer. Escape keys sent by the agent itself
  (for example `gui_key esc` to close a dialog) are tagged and do not cancel the session.
- **Strict arguments.** Coordinates such as `512.5` or `"512"` are rounded; anything that is not
  a number is rejected instead of silently becoming `0`, so a bad value can never click the
  screen corner. `count` is limited to 1–10 and `repeat` to 1–100.

## Requirements

- Windows 10 or 11 (x64). The indicator is drawn on the primary monitor only.
- .NET Framework 4.x (built into Windows 10/11) — used by `build.ps1` to compile the two `.exe` helpers locally (or use pre-built binaries from GitHub Releases).
- Node.js 18 or newer (the DSH runtime is sufficient; `install.ps1` locates it automatically).
- A DSH profile that can load local bundles.

## Installation

### Option A: From source (recommended)

This repository keeps source code only (no pre-compiled `.exe` binaries committed to Git).
Running the installer compiles both Win32 helpers locally in ~1 second using Windows'
built-in `csc.exe`.

1. Clone or unzip this repository into a **permanent** location (do not leave it in a temporary
   folder that a cleaner may delete).
2. Compile the helpers and generate the machine-specific plugin config. Double-click `install.cmd`,
   or run in PowerShell:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
   ```

   `install.ps1` automatically runs `build.ps1` if `gui-helper.exe` or `gui-overlay.exe` is
   missing (pass `-Rebuild` to force a clean compile), locates your Node runtime, and writes
   `cordis.patch.yml` pointing at this folder. Pass `-NodePath 'C:\path\to\node.exe'` to force
   a specific runtime.

   `cordis.patch.yml` is machine-specific and **git-ignored**. See `cordis.patch.yml.example`
   for the expected format.

3. Enable the bundle in DSH, either via **Settings → Plugins → `@local/gui-control`**,
   or by asking the agent to call `plugin_manager`:

   ```
   plugin_manager install_bundle  target: "link:<absolute path to this folder>"
   plugin_manager set_bundle      target: "@local/gui-control"  enabled: true
   ```

4. Trigger any input action from the agent. The blue frame at the screen edge indicates
   the plugin is active.

### Option B: Pre-built GitHub Release

Download `DSH-GUI-Control-1.4.0-win-x64.zip` from **Releases**, extract it to a permanent folder,
and run `install.cmd` (or `install.ps1`) to generate `cordis.patch.yml`, then enable the bundle
in DSH as shown above.

## Usage

The agent normally runs a loop such as:

```
gui_windows    →  pick a target window
gui_focus      →  bring it to the front
gui_screenshot →  look at the current state
gui_click / gui_drag / gui_type / gui_key
gui_screenshot →  verify the result
```

### Coordinates

`gui_click`, `gui_drag` and `gui_scroll` take a `space` argument:

- `space: "screen"` (default): physical screen pixels, as reported by `gui_screen` and the
  `rect` of `gui_windows`.
- `space: "image"`: pixels of the **most recent** `gui_screenshot` PNG. The server converts them
  to screen pixels, accounting for downscaling and for window captures that start at the
  window's corner. Points outside the PNG are rejected.

Screenshots are downscaled to 1600 px wide by default, so on a 2880 × 1800 display one PNG pixel
is 1.8 screen pixels. Each screenshot result carries `origin` and `scale`
(`screen = origin + png × scale`) plus a short `coords` hint.

## Cancelling and idle timeout

- **ESC** immediately removes the indicator, restores the pointer, and makes the next GUI
  input tool return *the user cancelled*. The cancellation is one-shot: the agent must stop and
  ask the user before doing anything else, and must not silently retry.
- An Escape pressed by the agent through `gui_key` or `gui_type` does not cancel anything.
- If the overlay process is killed or crashes, its leftover lock is detected (dead PID or a
  heartbeat older than 5 s) and the next action starts a fresh overlay, so the frame and the
  ESC kill switch come back on their own. Only one overlay runs per state directory.
- The indicator hides itself 8 seconds after the last action. The next action re-arms it.

## Pointer skins (optional)

Any `.ani` files placed in `cursors\` are applied while the indicator is visible and reverted
afterwards. If `cursors\` has no `.ani` files, the system pointer is left untouched.

- Supported filenames include `Normal.ani`, `Text.ani`, `Link.ani`, `Busy.ani`, `Working.ani`,
  `Precision.ani`, `Unavailable.ani`, `Move.ani`, plus `Horizontal`, `Vertical`, `Diagonal1`,
  `Diagonal2`, `Alternate`, `Help`, `Pin`, `Person`, and `HandWriting` (see `cursors/README.md`).
- To skip custom cursors even when `.ani` files are present, start the overlay with `--no-cursor`.
- Each cursor id is loaded with its own `LoadCursorFromFile` call because `CopyIcon` flattens
  animation to the first frame — keep that detail when editing `overlay.cs`.

## Configuration

| Setting | Effect |
| --- | --- |
| `DSH_OVERLAY_DIR` | Directory for the overlay lock (`overlay.lock`), heartbeat (`overlay.alive`), and cancel flag. Defaults to `%USERPROFILE%\.dsh\gui-overlay`. |
| `DSH_OVERLAY_DEBUG` | Set to `1` to write first-paint diagnostics into `overlay.log`. |
| `--idle <seconds>` | Idle time before the indicator hides itself (default `8`). |
| `--agent <name>` | Agent name shown in the banner. |
| `--no-cursor` | Do not swap the system pointer. |

## Safety & Security

- This plugin grants full local mouse/keyboard input and screen capture permissions to the agent.
- All communication stays local over MCP `stdio` — there is no network server or telemetry.
- Use it under supervision, avoid leaving sensitive or privileged prompts unattended, and press **ESC** at any time to immediately halt GUI actions.

## Limitations

- Multiline text or text containing non-ASCII characters is pasted through the clipboard, which replaces the current clipboard contents.
- With an input method active, Unicode keystrokes can be intercepted, so non-ASCII text takes the clipboard path.
- Screenshots use GDI capture and cannot capture exclusive-fullscreen game output.
- On multi-monitor setups only the primary monitor gets the indicator frame, and coordinates use primary-monitor pixels.
- Windows-only by design.

## Rebuilding the helpers

Run the included build script:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

Or compile manually with the .NET Framework 4.x compiler:

```powershell
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:exe /optimize+ /out:gui-helper.exe  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll gui-helper.cs
& $csc /nologo /target:exe /optimize+ /out:gui-overlay.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll overlay.cs
```

## Repository layout

```
server.mjs                MCP server (stdio JSON-RPC, 10 tools, manages the resident helper)
gui-helper.cs             Source of gui-helper.exe (input and capture backend)
overlay.cs                Source of gui-overlay.exe (frame, banner, ESC cancel, cursor skinning)
build.ps1                 Compiles gui-helper.exe and gui-overlay.exe via built-in csc.exe
install.ps1, install.cmd  Installer: builds helpers if needed, resolves Node, writes cordis.patch.yml
cordis.patch.yml.example  Template for the DSH plugin row
cursors/README.md         Guide for optional custom .ani pointer skins
locale/*.json             English and Chinese UI strings
icon.svg                  Bundle icon
LICENSE                   MIT License
README.md, README.zh-CN.md
```

## Changes in 1.4.0

- New `space: "image"` for `gui_click`, `gui_drag` and `gui_scroll`; screenshots report
  `origin` and `scale`. Fixes clicks landing in the wrong place on screens wider than 1600 px.
- The agent's own Escape no longer cancels its session (input from `gui-helper.exe` is tagged).
- A killed overlay no longer leaves the indicator and ESC kill switch disabled; the overlay
  writes a heartbeat and is single-instance.
- Numeric arguments are validated in both `server.mjs` and `gui-helper.exe`; invalid values
  return an error instead of acting at (0,0).

## License

Released under the [MIT License](LICENSE).
