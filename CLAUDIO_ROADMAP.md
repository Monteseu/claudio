# Claudio — Roadmap to a Professional Desktop Agent

A checkpoint of where we are and a prioritized plan (refactors + additions) to make Claudio
reliable, capable, safe, and shippable.

## Where we are (works today)
- **Native macOS plugin** (CoreGraphics + Accessibility + AppKit): display & per-window
  screenshots, synthetic mouse/keyboard, scroll, window list/move/resize/focus/quit, open app,
  TTS (`say`), menu-bar item, global hotkey, native window drag, accepts-first-mouse.
- **Code signing** post-build (self-signed) so TCC permissions persist across rebuilds.
- **Desktop control C# API** (`IDesktopController`) with Retina pixel→point mapping; window
  capture across Spaces/monitors.
- **Gemini client** (`gemini-3.5-flash`): function calling, multimodal, thought-signatures,
  thinking-part filtering, degenerate-output nudge.
- **Agent loop** (ReAct) + tool registry (~14 tools) + memory (session transcript, turn
  windowing on a valid boundary, single-screenshot pruning, JSON persistence).
- **UI**: transparent pet, prompt bubble (custom keyboard capture + paste), scrollable thought
  bubble, thinking dots, right-click context menu, settings card, screenshot saving, internal log.
- **MCP integration**: generic stdio JSON-RPC client + JSON-Schema→Gemini bridge + per-server
  usage hints; Slack live via korotovsky (xoxp).

## Known weaknesses (observed this session)
1. **Model reliability** — gemini-3.5-flash periodically emits degenerate output (`0000`, `75`)
   or stalls; multi-step web tasks are flaky.
2. **Grounding** — clicking by guessed pixel coordinates from screenshots is error-prone; "can't
   see the app" issues; clicks land wrong.
3. **Tool-output bloat** — e.g. Slack `channels_me` returns ~1391-row CSV; inflates tokens/latency.
4. **No safety gate** — fully autonomous; abort only via Esc/double-click.
5. **Context cost** — whole history + screenshot resent each call; no summarization or caching.
6. **Architecture** — `AgentManager` is a god-object; Gemini is hardcoded; tools are hand-built.
7. **Secrets** — API key stored in plaintext JSON.
8. **No tests/CI**; macOS-only (Windows backend stubbed).

---

## Workstreams

### A. Agent reliability & loop quality  [P0]
- Centralized **retry/backoff** in the LLM client: HTTP 429/5xx, timeouts, empty/blocked, and
  degenerate completions (extend the nudge into a real policy).
- **Validate tool args** against each tool's schema before dispatch; return actionable errors.
- **Configurable model / temperature / thinking budget**; lower default temperature (~0.3);
  optionally a stronger model (e.g. a pro tier) for a planning pass.
- **Stuck-loop detection**: break (with explanation) on repeated identical tool calls.
- **Plan→act option** for complex tasks: a short plan step, then execution.

### B. Perception & grounding — the big capability leap  [P0]
- **Accessibility (AX) tree tools** (native): enumerate the focused window's elements
  (role, label, value, frame, available actions). New tools: `list_ui_elements`,
  `click_element`, `set_text`, `press_element`. Deterministic interaction instead of pixel-guessing.
- **Hybrid model**: vision to decide *what*, AX to reliably *act*.
- **OCR fallback** (macOS Vision framework) for text not exposed via AX.
- "Find on screen / find element by label" helper; element-relative clicking.

### C. Tooling expansion  [P1] — ✅ DONE (browser MCP deferred)
Shipped: clipboard read/write, file read/list/open (`~`-aware), `wait_for_change` (screen-diff),
MCP output truncation (Slack CSV). Deferred: Playwright/browser MCP.
- **Browser automation via a Playwright/Chrome MCP** → web tasks become API-reliable instead of
  clicking around Firefox (directly addresses the "goose images" failure).
- Clipboard read/write; sandboxed file read/list/open; "wait until screen changes" (screenshot
  diff) instead of fixed `wait`.
- Truncate/paginate large tool outputs (cap MCP results, summarize CSVs).
- More MCP servers (filesystem, calendar, etc.) — config-driven.

### D. Memory & context  [P1] — ✅ DONE
Shipped: rolling summarization (folds old turns into a kept summary), long-term cross-session
memory (`remember` tool + `memory.json`, injected into the system prompt).
- **Conversation manager** with rolling summarization of old turns to cut tokens.
- **Long-term memory**: persist user facts/preferences; recall across sessions; optional
  "continue last session".
- Compress/limit tool outputs in-context.

### E. Cost, latency, streaming  [P1]
- **Streaming** responses (SSE) → live thoughts/steps, faster perceived response.
- **Context caching** (Gemini) for the system prompt + tool declarations.
- Send screenshots only when the screen changed; smarter downscale.
- Per-task token budget with a visible warning/stop.

### F. Safety & control  [P1]
- **Confirmation gate** (configurable) for risky actions: sending messages, deletions, purchases,
  terminal commands, app quits. Read-only mode.
- Action **allow/block lists**; on-screen "agent is controlling" indicator; hard global stop.
- Formalize the **audit log**; redact secrets from logs/screenshots.

### G. UX / UI polish  [P1/P2]
- Pet **states/animations** (idle / dragging / acting / click / error) using the Quirky anims. ✅ DONE
  - Body layer: Idle_A (idle) / Fly (dragging) / Lay (working) / Spin (click, one-shot).
  - Face layer: Eyes_Blink (idle) / Eyes_Excited (working) / Eyes_Trauma (error, one-shot).
  - Driven by `PetAnimator` via `CrossFadeInFixedTime` (no transitions); wired from `AgentManager`.
- **Conversation/transcript view**; history scrollback.
- Settings: add model/temperature/iterations, **MCP management UI**, permission status, voice
  picker, multi-monitor picker; store key in **Keychain** (not plaintext).
- **First-run onboarding** (permissions + key + signing check).

### H. Architecture & code health (refactors)  [ongoing]
- Split **`AgentManager` god-object** → composition root + services (`PermissionService`,
  `WindowService`, `UiController`, `AgentController`).
- **`ILlmClient` abstraction** (Gemini behind it) so providers are swappable; keep `ChatContent` neutral.
- **Declarative tools** (attribute- or builder-based) to cut registry boilerplate.
- **Assembly definitions** (asmdef) to modularize (Core / Native / Llm / Mcp / UI) for faster,
  clearer builds.
- Secrets → **Keychain** via Security framework.
- Keep the zero-dep JSON lib (works) — add unit tests instead.

### I. Extensibility  [P2]
- **Windows backend** (Win32) implementing `IDesktopController`.
- Multi-provider LLM; user **skills/macros** (saved tool sequences); MCP management UI.

### J. Distribution & ops  [P2]
- **Notarization** + hardened runtime for sharing; auto-update; crash/error reporting; versioning.

### K. Testing & CI  [P1]
- EditMode unit tests: JSON, memory windowing, schema bridge, coordinate mapping.
- **Mock `IDesktopController` + mock LLM** to test the agent loop deterministically.
- Native plugin smoke tests; CI that compiles + runs tests.

---

## Suggested milestones
- **M1 — Make it reliably work:** A (reliability) + B (AX grounding) + K (test basics).
- **M2 — Real capabilities:** C (browser MCP, clipboard/files) + D (memory) + F (safety gate).
- **M3 — Feel professional:** E (streaming/caching) + G (UX, settings, Keychain) + H (refactors).
- **M4 — Ship it:** I (Windows, skills) + J (notarize, auto-update).

**Recommended first step:** M1 — it directly fixes the reliability/grounding pain we keep hitting.
Within M1, the highest-leverage single item is **B: the Accessibility-tree tools** (deterministic
clicking), paired with **A: retry/validation/stuck-loop guards**.
