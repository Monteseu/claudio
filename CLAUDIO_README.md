# Claudio — Desktop Pet AI Agent

A transparent desktop pet (Unity 6, macOS) that is also an autonomous desktop agent
powered by Gemini (`gemini-3.5-flash`). Left-click the pet to give it a task; it
screenshots the screen, reasons, and drives the mouse/keyboard/windows to do it,
narrating its steps above its head.

## Architecture (Phases 0–5)

```
AgentManager (on the pet GameObject)         Assets/AgentManager.cs
 ├─ PetInteractionController  tap/double/right gestures   Assets/Scripts/UI/
 ├─ InputBubble / ThoughtBubble  runtime uGUI UI          Assets/Scripts/UI/
 ├─ AgentLoop  ReAct loop + abort                         Assets/Scripts/Agent/
 │   ├─ GeminiClient  function-calling + vision           Assets/Scripts/Gemini/
 │   ├─ ToolRegistry  screenshot/click/type/windows/…     Assets/Scripts/Agent/
 │   └─ MemoryStore  session transcript + persistence     Assets/Scripts/Memory/
 ├─ IDesktopController → MacDesktopController             Assets/Scripts/Native/
 │   └─ ClaudioNative.bundle (CoreGraphics/AX/AppKit)     Assets/Plugins/macOS/
 └─ Json  zero-dep JSON model                             Assets/Scripts/Json/
```

## Setup

### 1. Gemini API key
On first run a config template is written to:
`~/Library/Application Support/<company>/<product>/claudio/agentconfig.json`
Open it and set `"apiKey"`. (Or set the `GEMINI_API_KEY` env var, which overrides the file.)
The model defaults to `gemini-3.5-flash`; `temperature`, `maxToolIterations`, and
`screenshotMaxEdge` are tunable there.

### 2. macOS permissions
The agent needs two TCC permissions, granted in **System Settings → Privacy & Security**:
- **Screen Recording** — REQUIRED to see other apps. Without it, macOS blanks every other
  app's window from screenshots (you'll only capture the wallpaper + the pet).
- **Accessibility** — for synthetic mouse/keyboard events, window move/resize, and the global hotkey.

After enabling either one you must **fully quit and relaunch** the app — macOS only applies
TCC grants on relaunch. Confirm via right-click → **Get Log**: the startup line should read
`screen=True accessibility=True`.

### 2a. Make permissions persist across rebuilds (code signing)
Unity produces an **unsigned** `.app`, and macOS treats every rebuild as a brand-new app — so
your Screen Recording / Accessibility grants are forgotten each build. To keep them, sign every
build with a **stable self-signed certificate** (one-time setup):

1. Open **Keychain Access** → menu **Keychain Access → Certificate Assistant → Create a Certificate…**
2. Name: **`Claudio Self-Signed`**, Identity Type: **Self-Signed Root**, Certificate Type: **Code Signing** → Create.
3. (Keep the default "login" keychain.)

Now the post-build hook ([ClaudioPostBuild.cs](Assets/Scripts/Editor/ClaudioPostBuild.cs)) signs each
macOS build with that identity automatically. Grant the two permissions once and they persist across
rebuilds. To use a different cert / Developer ID, set the `CLAUDIO_SIGN_IDENTITY` env var.

Also keep a **stable Bundle Identifier** (Player Settings → Identification) — TCC keys on
bundle id + signing identity.

To sign an existing build without rebuilding:
```sh
codesign --force --deep --sign "Claudio Self-Signed" Builds/<YourApp>.app
```

The Editor attaches permissions to Unity itself (flaky); prefer testing a signed `.app`.

### 3. Rebuild the native plugin (only if you edit `NativePlugin/ClaudioNative.m`)
```sh
./NativePlugin/build.sh
```
Produces a universal (arm64 + x86_64) `Assets/Plugins/macOS/ClaudioNative.bundle`.

## Using the pet
- **Left-click** the pet → prompt box appears; type a task, press **Enter**.
- **Left-drag** → move the pet (window drag, via UniWindowController).
- **Double-click** the pet, or press **Esc** → abort the running task.
- **Right-click** the pet → show/hide.
- **Hidden?** Re-show via the **menu-bar bird icon** or the **⌘⇧P** global hotkey.

## Editor smoke tests
`Tools → Claudio →` Check Permissions / Capture Main Display / List Windows / Type 'hello'.

## MCP servers (e.g. Slack)
Claudio can connect to **MCP servers** and expose their tools to the agent alongside the
built-in ones — far more reliable than screen-clicking for apps that have an API. Configure
them in `agentconfig.json` under `mcpServers` (Claude-Desktop-style). Each server's tools are
prefixed with its key (e.g. `slack_conversations_history`) and a JSON-Schema→Gemini bridge
adapts their parameters automatically. Connection happens in the background at launch
(right-click → Get Log shows `[mcp]` lines; a bubble confirms "Connected slack (N tools)").

**Important:** a GUI `.app` has a minimal `PATH`, so use **absolute** command paths.

### Slack via korotovsky/slack-mcp-server (user token — reads your own DMs)
Add to `agentconfig.json`:
```json
"mcpServers": {
  "slack": {
    "command": "/Users/paupinto/.nvm/versions/node/v22.4.0/bin/npx",
    "args": ["-y", "slack-mcp-server@latest", "--transport", "stdio"],
    "env": {
      "SLACK_MCP_XOXC_TOKEN": "xoxc-...",
      "SLACK_MCP_XOXD_TOKEN": "xoxd-...",
      "SLACK_MCP_ADD_MESSAGE_TOOL": "true"
    }
  }
}
```
- **`xoxc` / `xoxd` tokens** come from your logged-in Slack web session (browser): `xoxc-…` is the
  workspace token, `xoxd-…` is the `d` cookie. (Alternatively use a single `SLACK_MCP_XOXP_TOKEN`
  = `xoxp-…` user OAuth token.) See the server's README for extraction steps.
- `SLACK_MCP_ADD_MESSAGE_TOOL=true` enables posting (`conversations_add_message`); omit it for read-only.
- Tools exposed (prefixed `slack_`): `conversations_history`, `conversations_replies`,
  `conversations_add_message`, `channels_list`, `conversations_unreads`, `users_search`.

The agent is told to prefer these `slack_…` tools over clicking the Slack UI. Restart the app
after editing `mcpServers`.

## Agent tools
`take_screenshot, list_windows, focus_window, move_window, resize_window, move_mouse,
click, drag, scroll, type_text, press_keys, wait, finish`.
Coordinates are pixels within the most recent screenshot (the tool layer rescales them
to OS points using each display's Retina factor).

## Notes / next steps
- Fully autonomous by design (no per-action confirmation); abort is double-click or Esc.
- Multi-display: tools default to display 0. Per-display targeting is plumbed but not yet exposed in the UI.
- Cost control: screenshots are downscaled to `screenshotMaxEdge`; the memory window is capped (`MaxTurns`).
- Windows backend: implement `IDesktopController` with Win32 and add to `DesktopControllerFactory`.
