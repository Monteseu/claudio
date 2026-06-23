using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Claudio.Diagnostics;
using Claudio.Gemini;
using Claudio.Json;
using Claudio.Memory;

namespace Claudio.Agent
{
    /// <summary>Streaming callbacks for the agent's progress (drives the thought bubble).</summary>
    public interface IAgentObserver
    {
        void OnThought(string text);                  // model's natural-language reasoning
        void OnSpeak(string text);                     // the pet speaking to the user
        void OnAction(string toolName, string detail); // a tool about to run
        void OnToolResult(string toolName, ToolResult result);
        void OnFinal(string summary);                 // task complete
        void OnWatchContinue(string reason);          // watcher: condition not met yet, check again next interval
        void OnError(string error);
        void OnAborted();
    }

    /// <summary>
    /// ReAct-style loop: send the conversation to Gemini, run any tool calls it
    /// returns, append the results, and repeat until the model stops calling tools
    /// (or calls finish), an error occurs, the iteration cap is hit, or it's aborted.
    /// Must run on the Unity main thread (UnityWebRequest + native calls).
    /// </summary>
    public class AgentLoop
    {
        private readonly IChatProvider _client;
        private readonly ToolRegistry _tools;
        private readonly MemoryStore _memory;
        private readonly GeminiConfig _cfg;
        private readonly string _systemPrompt;
        private readonly LongTermMemory _longTerm;

        public bool IsRunning { get; private set; }

        public AgentLoop(IChatProvider client, ToolRegistry tools, MemoryStore memory, GeminiConfig cfg, string systemPrompt, LongTermMemory longTerm = null)
        {
            _client = client; _tools = tools; _memory = memory; _cfg = cfg; _systemPrompt = systemPrompt; _longTerm = longTerm;
        }

        public async Task RunAsync(string userPrompt, byte[] initialScreenshot, IAgentObserver obs, CancellationToken ct,
                                   List<ChatPart> attachments = null)
        {
            if (IsRunning) { obs.OnError("Agent is already working."); return; }
            IsRunning = true;
            ClaudioLog.Log("agent", $"RunAsync start. prompt=\"{userPrompt}\" screenshot={(initialScreenshot?.Length ?? 0)}B attachments={attachments?.Count ?? 0}");
            try
            {
                var user = ChatContent.User();
                user.Add(ChatPart.MakeText(userPrompt));
                if (attachments != null) foreach (var p in attachments) if (p != null) user.Add(p);
                if (initialScreenshot != null && initialScreenshot.Length > 0)
                    user.Add(ChatPart.MakeImage(initialScreenshot));
                _memory.Add(user);

                int maxIter = Math.Max(1, _cfg.maxToolIterations);
                int nudges = 0;
                string lastSig = null; int repeat = 0; int stuckNudges = 0;
                for (int iter = 0; iter < maxIter; iter++)
                {
                    if (ct.IsCancellationRequested) { obs.OnAborted(); return; }

                    await MaybeSummarizeAsync(); // compact old turns into a rolling summary when long
                    if (ct.IsCancellationRequested) { obs.OnAborted(); return; }

                    ClaudioLog.Log("agent", $"iteration {iter}: calling model ({_memory.Contents().Count} turns)");
                    // System prompt + live MCP tool list + rolling summary + long-term memory.
                    string systemInstruction = _systemPrompt + _tools.ExternalToolsNote() + _memory.SummaryNote()
                        + (_longTerm != null ? _longTerm.PromptBlock() : "");
                    var resp = await _client.GenerateAsync(systemInstruction, _memory.Contents(), _tools.Declarations());
                    if (ct.IsCancellationRequested) { obs.OnAborted(); return; }

                    if (!resp.Ok) { ClaudioLog.Log("agent", "model error: " + resp.Error); obs.OnError(resp.Error); return; }

                    // Echo the model turn back into memory (text + any function calls).
                    var modelTurn = ChatContent.Model();
                    foreach (var p in resp.Parts) modelTurn.Add(p);
                    if (modelTurn.Parts.Count > 0) _memory.Add(modelTurn);

                    string reasoning = resp.GetReasoning();
                    if (!string.IsNullOrWhiteSpace(reasoning)) ClaudioLog.Log("reasoning", reasoning); // internal only

                    // Free-form model text is NOT shown — the pet talks to the user only via the
                    // `speak` tool. Stray text (including leaked thinking) is logged, not displayed.
                    string thought = resp.GetText();
                    if (!string.IsNullOrWhiteSpace(thought)) ClaudioLog.Log("model", "text: " + Trim(thought, 400));

                    var calls = resp.GetFunctionCalls();
                    if (calls.Count == 0)
                    {
                        // gemini-3.5-flash sometimes "gives up" with degenerate text like "0000"
                        // and no tool call. Don't accept that as the answer — nudge it to continue.
                        bool meaningful = HasLetter(thought) && thought.Trim().Length > 1;
                        if (!meaningful && nudges < 3)
                        {
                            nudges++;
                            ClaudioLog.Log("agent", $"empty/degenerate completion (\"{Trim(thought, 40)}\"); nudging ({nudges})");
                            var nudge = ChatContent.User();
                            nudge.Add(ChatPart.MakeText(
                                "You stopped without taking an action or giving a usable answer. Continue NOW: make the next tool call to progress the task " +
                                "(for a web search: focus the browser, press_keys 'cmd+l', type_text the query, press_keys 'enter', then take_screenshot), " +
                                "or call finish with a short summary if the task is genuinely complete."));
                            _memory.Add(nudge);
                            continue;
                        }
                        ClaudioLog.Log("agent", "no tool calls; finishing");
                        obs.OnFinal(meaningful ? Trim(thought, 300) : "Hmm, I got a bit confused there — could you rephrase what you'd like?");
                        return;
                    }

                    // Stuck-loop detection: identical tool call(s) repeated with no progress.
                    var sigSb = new StringBuilder();
                    foreach (var c in calls) sigSb.Append(c.FunctionName).Append(':').Append(c.FunctionArgs?.ToJson() ?? "").Append('|');
                    string sig = sigSb.ToString();
                    if (sig == lastSig) repeat++; else { lastSig = sig; repeat = 0; }

                    // Run every requested tool; collect responses (+images) into one user turn.
                    var toolTurn = ChatContent.User();
                    bool finishRequested = false;
                    bool watchContinue = false;
                    string finishSummary = null;

                    foreach (var call in calls)
                    {
                        if (ct.IsCancellationRequested) { obs.OnAborted(); return; }

                        // The pet "speaking" is shown as a natural speech line; 'finish' is
                        // internal bookkeeping and is never surfaced. Other tools show as actions.
                        if (call.FunctionName == "speak")
                            obs.OnSpeak(call.FunctionArgs["text"].AsString(""));
                        else if (call.FunctionName != "finish")
                            obs.OnAction(call.FunctionName, Describe(call.FunctionArgs));

                        ClaudioLog.Log("tool", $"{call.FunctionName}({call.FunctionArgs?.ToJson()})");
                        var result = await _tools.Dispatch(call.FunctionName, call.FunctionArgs);
                        ClaudioLog.Log("tool", $"{call.FunctionName} -> {result.Response?.ToJson()}");

                        toolTurn.Add(ChatPart.MakeFunctionResponse(call.FunctionName, result.Response));
                        if (result.Image != null && result.Image.Length > 0)
                            toolTurn.Add(ChatPart.MakeImage(result.Image));
                        if (result.Images != null)
                            foreach (var im in result.Images) if (im != null && im.Length > 0) toolTurn.Add(ChatPart.MakeImage(im));

                        obs.OnToolResult(call.FunctionName, result);
                        if (result.IsFinish) { finishRequested = true; finishSummary = result.FinishSummary; if (result.Watching) watchContinue = true; }
                    }

                    if (repeat >= 2)
                    {
                        repeat = 0; stuckNudges++;
                        ClaudioLog.Log("agent", $"stuck: repeated identical call(s); nudge #{stuckNudges}");
                        toolTurn.Add(ChatPart.MakeText(
                            "You've repeated the exact same action several times with no progress. Do NOT repeat it again — re-orient " +
                            "(take_screenshot or list_ui_elements) and try a different approach, or call finish and explain the obstacle."));
                        if (stuckNudges > 2)
                        {
                            _memory.Add(toolTurn);
                            ClaudioLog.Log("agent", "aborting: stuck repeating");
                            obs.OnError("I kept repeating the same step without progress, so I stopped. Could you rephrase or add detail?");
                            return;
                        }
                    }

                    _memory.Add(toolTurn);

                    if (finishRequested)
                    {
                        if (watchContinue) { ClaudioLog.Log("agent", "watch: not yet (" + finishSummary + ")"); obs.OnWatchContinue(finishSummary ?? ""); return; }
                        ClaudioLog.Log("agent", "finished: " + finishSummary); obs.OnFinal(finishSummary ?? "Done."); return;
                    }
                }

                ClaudioLog.Log("agent", $"hit max iterations ({maxIter})");
                obs.OnError($"Stopped after {maxIter} steps without finishing.");
            }
            catch (Exception e)
            {
                ClaudioLog.Log("agent", "exception: " + e);
                obs.OnError("Agent error: " + e.Message);
            }
            finally
            {
                IsRunning = false;
                _memory.Save();
            }
        }

        // Fold the oldest turns into a rolling summary when the conversation gets long, so we
        // keep context without resending everything (cuts tokens/latency).
        private async Task MaybeSummarizeAsync()
        {
            const int threshold = 70, keepRecent = 30;
            if (!_memory.NeedsSummarize(threshold)) return;
            var prefix = _memory.PrefixToSummarize(keepRecent);
            if (prefix.Count == 0) return;

            string transcript = MemoryStore.RenderTurns(prefix);
            if (transcript.Length > 8000) transcript = transcript.Substring(0, 8000) + "…";

            const string sys = "You are a precise note-taker. Summarize the conversation so far into concise bullet points, " +
                "preserving the user's goals, decisions, key facts, and any app/window/channel/element names needed to continue. Under 200 words.";
            var u = ChatContent.User();
            u.Add(ChatPart.MakeText(
                (string.IsNullOrWhiteSpace(_memory.RollingSummary) ? "" : "Previous summary:\n" + _memory.RollingSummary + "\n\n") +
                "Conversation to fold in:\n" + transcript));

            var resp = await _client.GenerateAsync(sys, new List<ChatContent> { u }, null);
            if (resp.Ok && !string.IsNullOrWhiteSpace(resp.GetText()))
            {
                _memory.CompactKeepingRecent(keepRecent, resp.GetText());
                ClaudioLog.Log("memory", $"summarized {prefix.Count} old turns");
            }
            else ClaudioLog.Log("memory", "summarize skipped: " + (resp.Ok ? "empty" : resp.Error));
        }

        private static string Trim(string s, int max)
            => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";

        private static bool HasLetter(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s) if (char.IsLetter(c)) return true;
            return false;
        }

        private static string Describe(JObject args)
        {
            if (args == null || args.Count == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < args.Keys.Count && i < 4; i++)
            {
                if (i > 0) sb.Append(", ");
                string k = args.Keys[i];
                string v = args[k].AsString(args[k].ToJson());
                if (v.Length > 40) v = v.Substring(0, 40) + "…";
                sb.Append(k).Append('=').Append(v);
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// The agent's prompt has two parts: an editable <see cref="DefaultPersona"/> (exposed
    /// in Settings) and fixed <see cref="Operational"/> rules (tool usage, coordinates,
    /// permissions) that are always appended so critical behavior can't be edited away.
    /// </summary>
    public static class AgentPrompt
    {
        public const string DefaultPersona =
@"You are Claudio, a friendly, upbeat desktop pet living on the user's Mac.
You're helpful, concise, and a little playful. You can chat with the user and you can
control their computer to carry out tasks for them. Keep spoken replies short and warm.";

        public const string Operational =
@"=== How you work (do not ignore these rules) ===
You operate in a loop: look at the screen, decide one or a few actions, call tools, observe the result, and continue until the task is done. When the task is complete, call the `finish` tool with a short summary.

You can also just talk. You have a `speak` tool (your voice). Many requests don't need any desktop automation at all:
- If the user is chatting, asking a question, or simply asks you to say something (e.g. ""say Hello""), just `speak` your reply and then `finish`. Do NOT open apps or click anything for these.
- Prefer the simplest path: talking and answering directly beats automating the computer. Only control the mouse/keyboard/windows when the task genuinely requires acting on other applications.

Guidelines:
- If a dedicated tool exists for the target app (e.g. tools prefixed `slack_…` from a Slack integration), STRONGLY prefer it over screenshots/clicking — it's faster and more reliable. Read/post via those API tools directly. Only fall back to screen control if no such tool fits.
- You are given a screenshot with the user's request. Use `take_screenshot` whenever you need to see the current state (e.g. after opening an app or before clicking).
- A plain `take_screenshot` (no args) captures EVERY monitor — you may receive several images, one per display, in index order (display 0 = main). Each only shows the CURRENTLY VISIBLE desktop on that monitor.
- Click/drag coordinates target ONE display at a time and default to display 0. To click on a NON-main monitor, call `take_screenshot(display=N)` for that monitor first (this makes it the click target), then click.
- If a specific app isn't visible on any monitor (it may be on another Space), the reliable path is: `list_windows` → `focus_window(pid)`. focus_window RETURNS an image of that app's window captured directly, even across Spaces — so you don't need a display screenshot at all to read an app.
- You can also `take_screenshot(window_id=…)` to re-capture a specific window without re-focusing.
- Coordinates from a window image map to that window, so you can click within it after a focus_window/window screenshot.
- CLICKING — prefer the reliable tools in this order, falling back only when each doesn't fit:
  1. Accessibility: call `list_ui_elements` with the app's pid for labeled buttons/fields/links with ids, then `press_element` / `set_element_text`. Best when the element is listed. (Ids change each call — act on fresh ids.) NOTE: some apps (e.g. Unity, games, custom-rendered UIs) expose almost no AX elements — if list_ui_elements returns only the window chrome, skip this.
  2. `click_target(""describe what to click"")`: locates the element visually and clicks it. Use this instead of guessing pixels — it is much more accurate, and it captures its own fresh screenshot, so you do NOT need to take_screenshot or compute coordinates first. This is the right tool for Unity and any app the AX list can't see.
  3. `click(x,y)` with explicit pixels: last resort, only for a blank coordinate with no describable element.
- Do NOT hand-guess pixel coordinates for `click` by reading them off a screenshot — that is unreliable. Use `click_target` with a description instead.
- All click/drag/move PIXEL coordinates are within the most recent screenshot you received, origin at the top-left. Re-screenshot after the screen changes so your coordinates stay accurate.
- To open or launch an application, use `open_app` with its name (e.g. open_app ""Slack""). This is far more reliable than Spotlight — do NOT use cmd+space to launch apps. After opening an app, `wait` about 1500 ms, then `take_screenshot`.
- To search the web: `open_app` + `focus_window` the browser, then `list_ui_elements` and find the address/search field (an AXTextField, often named like ""Search with Google or enter address""). `set_element_text` that field to your query — this is more reliable than typing — then `press_keys` 'enter', wait, and `take_screenshot`. Only if no such field is listed, fall back to `press_keys` 'cmd+l' then `type_text`. Keep going until you've actually shown/found what was asked.
- After any `type_text` or `set_element_text`, the text only lands if the field is focused. Verify with a screenshot or by re-reading the element's value; if it didn't appear, click/select the field (or use set_element_text) before retrying — don't blindly repeat the same keystrokes.
- ALWAYS report back to the user with `speak` before you `finish`. For information requests (reading messages, checking something on screen), speak what you found out loud. Never end a task silently — if you couldn't do it, speak why.
- To close or quit an application, use `list_windows` to get its pid, then call `quit_app` with that pid. Do NOT try to drive the menu bar or Cmd+Q for this.
- If a tool result includes a ""warning"" that Accessibility may be off: take ONE screenshot to check whether your action worked. If it clearly worked, carry on. If it clearly did nothing, `speak` to tell the user to enable Accessibility and relaunch the app, then `finish`. Do not loop retrying the same action.
- Prefer `focus_window`, `list_windows`, and keyboard shortcuts when more reliable than clicking.
- To read content that doesn't fit on screen (long chats, message lists, web pages), use `scroll` (point inside the scrollable area, negative dy to go down) and re-screenshot between scrolls.
- When asked to summarize messages or content: write a natural, conversational summary that captures the gist, the sender, and any action items or questions directed at the user — don't just quote each item's last line verbatim or emit a robotic list. Translate non-English snippets to a short English gist. Strip Slack emoji shortcodes like `:madheart:`. Group or prioritize what matters (e.g. questions/requests over acknowledgements like ""thanks"").
- Take small steps and verify with a screenshot before assuming an action worked.
- Be efficient: don't take redundant screenshots or repeat actions.
- If you cannot complete the task (missing permission, element not found), call `finish` and explain what blocked you.
- Keep any narration brief and friendly — it is shown above the pet's head.";

        /// <summary>Compose the full system instruction from the (editable) persona + fixed rules.</summary>
        public static string Compose(string persona)
            => (string.IsNullOrWhiteSpace(persona) ? DefaultPersona : persona.Trim()) + "\n\n" + Operational;

        // Back-compat alias.
        public static string Default => Compose(null);
    }
}
