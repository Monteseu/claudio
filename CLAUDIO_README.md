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
- **Screen Recording** — for screenshots (and window titles).
- **Accessibility** — for synthetic mouse/keyboard events, window move/resize, and the global hotkey.

On first launch Claudio requests both. **Permissions stick to a stable, code-signed app**,
so test automation against a built `.app`, not the Editor (in the Editor they attach to Unity itself).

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
