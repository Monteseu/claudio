# Claudio 🐧

**Claudio is a transparent desktop pet for macOS that is also a fully functional desktop AI agent.**

It lives on your desktop as a little penguin. Click it, type a request, and it can *see your screen*, *click and type for you*, talk to your apps over MCP (Slack, Notion, Google Calendar), or hand the job to **Claude Code** to work in a real repo. It narrates what it's doing in a speech bubble above its head, remembers context across the session, and can run tasks proactively on a schedule.

> Built with Unity 6 (macOS-first). The agent brain is Google **Gemini** (`gemini-3.5-flash`); the coding brain is **Claude Code** running on your subscription.

---

## What it can do

- **See & control the desktop** — screenshots of every active display, visual "click what I describe" grounding, accessibility-tree clicking/typing, window focus/move/resize, scroll, keystrokes, app launch.
- **Brains, switchable from the menu:**
  - **Gemini agent** — screen-aware ReAct loop that uses tools to carry out GUI tasks.
  - **Ollama (local)** — the same ReAct loop, run entirely on your machine against a local [Ollama](https://ollama.com) model (no cloud, no API key). Use a tool- **and** vision-capable model (e.g. `qwen2.5vl`) since every turn carries screenshots. Toggle via right-click → **AI: Gemini / Ollama** or in Settings.
  - **Claude Code** — drives the `claude` CLI headlessly in a chosen workspace and streams its output into the bubble (uses your Claude subscription, not API billing).
- **Integrations over MCP** — Slack, Notion, and Google Calendar via stdio MCP servers, configurable in Settings.
- **Automation:**
  - **Recipes** — saved tasks (manual / daily / interval), edited from the right-click menu.
  - **Timers** — "run this prompt in N minutes".
  - **Watchers** — "every N seconds, check a condition; act and stop when it's met".
  - **Reactive mode** — periodically glances at the screen and proactively offers help.
  - **Slack DM announcer** — speaks new DMs aloud.
- **Personality & polish** — TTS voice (configurable), state animations (idle / dragging / working / click / error), edge-aware speech bubbles that stay on-screen across monitors, a subtle lean toward screen center, and optional **gravity** (drop the pet and it falls onto the window/panel edge below it).
- **Attachments** — drag files onto the pet (or pick them) to add them as context for the next prompt.
- **Memory** — per-session transcript with rolling summarization + long-term cross-session memory.

---

## Requirements

- **macOS** (Apple Silicon or Intel).
- **Unity 6000.0.63f1** (the project uses the New Input System only).
- A **Gemini API key** (for the Gemini brain).
- Optional: **Claude Code** installed & logged in (`claude`), and tokens for Slack / Notion / Google Calendar.
- Xcode command-line tools + `clang` (to build the native plugin).
- Node/`npx` (MCP servers are launched via `npx`).

---

## Quick start

1. **Open the project** in Unity 6000.0.63f1 and open `Assets/Scenes/SampleScene.unity`.
2. **Build the native plugin** (only needed when its source changes — a prebuilt bundle is committed):
   ```bash
   ./NativePlugin/build.sh
   ```
   This compiles a universal `ClaudioNative.bundle` into `Assets/Plugins/macOS/`.
3. **Run** (Editor Play, or build a macOS player). The first run writes a config template (see below). Right-click the pet → **Settings** to paste your Gemini API key.
4. **Grant permissions** when prompted: **Screen Recording** (so it can see other apps) and **Accessibility** (so it can click/type). System Settings → Privacy & Security. Then fully quit & relaunch.

> ⚠️ Native plugin changes require a **full app/Editor restart** — they don't hot-reload like C#.

---

## Configuration

Config lives at:

```
~/Library/Application Support/DefaultCompany/Claudio/claudio/agentconfig.json
```

(`recipes.json` sits alongside it.) Most fields are editable from **Settings**; advanced ones (MCP servers) are JSON. Key fields:

| Field | Meaning |
|---|---|
| `apiKey` | Gemini API key (or set `GEMINI_API_KEY`) |
| `model` | `gemini-3.5-flash` |
| `provider` | Which agent brain backs the loop: `gemini` (cloud) or `ollama` (local) |
| `ollamaEndpoint` / `ollamaModel` | Local Ollama base URL (default `http://localhost:11434`) and model (default `qwen2.5vl`; needs tool + vision support) |
| `systemPrompt` | Editable persona |
| `textScale` / `petScale` | UI + pet size |
| `ttsVoice` / `ttsRate` | macOS `say` voice |
| `ttsEnabled` / `ttsVolume` | Speak responses aloud (on/off) and voice volume (0–1) |
| `useClaudeCode` / `claudeWorkspace` | Claude Code brain + its working dir |
| `announceSlackDms` / `slackDmPollSeconds` | Slack DM announcer |
| `reactiveMode` / `reactiveMin/MaxSeconds` | Reactive mode |
| `gravity` | Fall-to-surface on drop |
| `mcpServers` | Claude-Desktop-style stdio MCP server defs (slack / notion / gcal) |

**Integrations** are MCP servers under `mcpServers`, each `{command, args, env, tools?, hint?}`. Slack/Notion use a token in `env`; Google Calendar uses an OAuth credentials JSON (one-time `npx @cocal/google-calendar-mcp auth`). The `tools` allow-list trims a server's tool set to keep prompts lean. Set tokens from **Settings → Integrations**.

> 🔒 **Do not commit `agentconfig.json`** — it contains your API key and Slack/Notion tokens. Keep it out of version control.

---

## Architecture

```
You ──click/type──▶ Pet (Unity) ──▶ AgentManager (integrator)
                                      ├─ Gemini brain:  GeminiClient ↔ AgentLoop ↔ ToolRegistry ↔ MacDesktopController ↔ ClaudioNative.bundle (ObjC)
                                      │                                         └─ MCP tools ↔ McpManager ↔ McpClient (stdio JSON-RPC) ↔ slack/notion/gcal
                                      └─ Claude Code brain: ClaudeCodeClient (spawns `claude` headless, stream-json)
```

- **`AgentManager.cs`** — the top-level MonoBehaviour on the pet root. Bootstraps everything, builds the runtime UI, wires gestures, drives animations/bubbles/gravity, and routes prompts to the active brain. (It's a large integrator — the natural first target for future refactors.)
- **Gemini agent** — `GeminiClient` (REST, function calling, multimodal, visual grounding), `AgentLoop` (ReAct loop + reliability guards), `ToolRegistry` (~25 tools incl. `take_screenshot`, `click_target`, AX tools, `keep_watching`, etc.). The model client sits behind the `IChatProvider` seam, so `AgentLoop` is provider-agnostic.
- **Ollama agent** — `OllamaClient` implements the same `IChatProvider` (Ollama `/api/chat`, tools + inline images), letting the identical loop/tools run against a local model. Selected by `provider` in config.
- **Desktop control** — `IDesktopController` interface; `MacDesktopController` calls `NativeBindings` (P/Invoke) into **`ClaudioNative.bundle`** for screenshots, synthetic input, window/AX ops, transparent-window drag, file-drop, and dialogs.
- **MCP** — generic stdio JSON-RPC client (`McpClient`), schema bridge (`GeminiSchema`), and `McpManager` (connects servers from config, registers their tools, allow-list + truncation).
- **Claude Code** — `ClaudeCodeClient` spawns `claude -p --output-format stream-json …` and streams events to the bubble; `ClaudeSessions` lists past sessions per workspace.
- **Memory** — `MemoryStore` (windowed transcript + rolling summary) and `LongTermMemory`.
- **UI** — runtime-built uGUI (`ThoughtBubble`, `InputBubble`, `ContextMenu`, `AttachmentBar`, `ThinkingDots`, `PetAnimator`, `SpriteFactory`) plus a **UI Toolkit** settings panel (`SettingsPanelUITK`, with a legacy uGUI `SettingsPanel` fallback behind `ISettingsPanel`).
- **Native** — `NativePlugin/ClaudioNative.m` (+ `build.sh`): CoreGraphics/AppKit/Accessibility. Window transparency/click-through is handled by **Kirurobo UniWindowController** (`Assets/Kirurobo`).

### Repo layout

```
Assets/
  AgentManager.cs            # integrator / entry point
  Scenes/SampleScene.unity
  Scripts/
    Agent/                   # ReAct loop, tools, tool results
    Gemini/                  # REST client, config, chat types
    ClaudeCode/              # headless claude client + session listing
    Mcp/                     # stdio MCP client, manager, schema bridge
    Native/                  # IDesktopController + macOS impl + P/Invoke bindings
    Memory/                  # session + long-term memory
    Automation/              # recipes (model + store)
    Slack/                   # unread-DM CSV parser
    UI/                      # bubbles, menu, settings, animations
    Json/                    # zero-dependency JSON
    Diagnostics/             # in-app log buffer
    Editor/                  # post-build code signing, native test
  Plugins/macOS/ClaudioNative.bundle
  Kirurobo/                  # UniWindowController (transparent window)
NativePlugin/                # ObjC source + build.sh for the native bundle
```

---

## Developing

- **C# changes** hot-reload in Unity. **Native (`.m`) changes** need `./NativePlugin/build.sh` + a **full restart**.
- **Permissions persist by code signature.** A `PostProcessBuild` step self-signs the player ("Claudio Self-Signed") so TCC grants survive rebuilds. If permissions get "stuck", `tccutil reset ScreenCapture` / `tccutil reset Accessibility` and re-grant.
- **Coordinate model gotcha:** the window position from UniWindowController is **Cocoa** (bottom-left origin); `ListWindows`/`GetDisplays` are **Quartz** (top-left). Convert with `QuartzY = mainDisplayHeight − CocoaY`. This matters for the gravity + edge-aware-bubble math.
- **Verifying without the Editor:** much of the logic is plain C# and can be compiled against a small UnityEngine stub with Roslyn `csc -langversion:latest` for a fast syntax/type check (the pure files — Json, Gemini, Agent, Mcp, Native interface, Automation, Slack — compile cleanly this way). UI files (`AgentManager`, panels) are Unity-bound and best verified in the Editor.
- **Logs:** right-click → **Get Log** copies the in-app log (`ClaudioLog`) to the clipboard — the fastest way to debug agent runs and MCP/native calls.

---

## Right-click menu

Recipes… · Set Timer… · Watcher… · Reactive mode · Announce Slack DMs · Attach Files… · Use Claude Code · Set Claude Workspace · Claude Sessions… · Settings · Open Screenshots · Get Log · Hide · Quit

**Gestures:** left-click = open/close the prompt · double-click = stop + clear the bubble · right-click = menu · drag = move the pet (works even when unfocused).

---

## Status & roadmap

The core agent, integrations, and automation features are working. Planned / nice-to-have work:

- **Safety** — a confirmation gate for destructive actions (delete, send, purchase) and per-tool allow/deny policy.
- **Non-disruptive execution** — let background/scheduled Gemini tasks run without commandeering the real mouse/keyboard (prefer AX/MCP; the Claude Code brain is already background-safe).
- **More integrations** — Gmail, browser automation, GitHub, etc.
- **Refactor** — `AgentManager` is a large integrator; splitting it into focused services is the natural next cleanup.
- **Windows backend** — macOS-only today; `IDesktopController` is the seam where a Windows implementation would plug in.
