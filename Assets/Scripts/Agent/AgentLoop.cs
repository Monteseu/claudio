using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Claudio.Gemini;
using Claudio.Json;
using Claudio.Memory;

namespace Claudio.Agent
{
    /// <summary>Streaming callbacks for the agent's progress (drives the thought bubble).</summary>
    public interface IAgentObserver
    {
        void OnThought(string text);                  // model's natural-language reasoning
        void OnAction(string toolName, string detail); // a tool about to run
        void OnToolResult(string toolName, ToolResult result);
        void OnFinal(string summary);                 // task complete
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
        private readonly GeminiClient _client;
        private readonly ToolRegistry _tools;
        private readonly MemoryStore _memory;
        private readonly GeminiConfig _cfg;
        private readonly string _systemPrompt;

        public bool IsRunning { get; private set; }

        public AgentLoop(GeminiClient client, ToolRegistry tools, MemoryStore memory, GeminiConfig cfg, string systemPrompt)
        {
            _client = client; _tools = tools; _memory = memory; _cfg = cfg; _systemPrompt = systemPrompt;
        }

        public async Task RunAsync(string userPrompt, byte[] initialScreenshot, IAgentObserver obs, CancellationToken ct)
        {
            if (IsRunning) { obs.OnError("Agent is already working."); return; }
            IsRunning = true;
            try
            {
                var user = ChatContent.User();
                user.Add(ChatPart.MakeText(userPrompt));
                if (initialScreenshot != null && initialScreenshot.Length > 0)
                    user.Add(ChatPart.MakeImage(initialScreenshot));
                _memory.Add(user);

                int maxIter = Math.Max(1, _cfg.maxToolIterations);
                for (int iter = 0; iter < maxIter; iter++)
                {
                    if (ct.IsCancellationRequested) { obs.OnAborted(); return; }

                    var resp = await _client.GenerateAsync(_systemPrompt, _memory.Contents(), _tools.Declarations());
                    if (ct.IsCancellationRequested) { obs.OnAborted(); return; }

                    if (!resp.Ok) { obs.OnError(resp.Error); return; }

                    // Echo the model turn back into memory (text + any function calls).
                    var modelTurn = ChatContent.Model();
                    foreach (var p in resp.Parts) modelTurn.Add(p);
                    if (modelTurn.Parts.Count > 0) _memory.Add(modelTurn);

                    string thought = resp.GetText();
                    if (!string.IsNullOrWhiteSpace(thought)) obs.OnThought(thought);

                    var calls = resp.GetFunctionCalls();
                    if (calls.Count == 0)
                    {
                        obs.OnFinal(string.IsNullOrWhiteSpace(thought) ? "Done." : thought);
                        return;
                    }

                    // Run every requested tool; collect responses (+images) into one user turn.
                    var toolTurn = ChatContent.User();
                    bool finishRequested = false;
                    string finishSummary = null;

                    foreach (var call in calls)
                    {
                        if (ct.IsCancellationRequested) { obs.OnAborted(); return; }
                        obs.OnAction(call.FunctionName, Describe(call.FunctionArgs));

                        var result = await _tools.Dispatch(call.FunctionName, call.FunctionArgs);
                        toolTurn.Add(ChatPart.MakeFunctionResponse(call.FunctionName, result.Response));
                        if (result.Image != null && result.Image.Length > 0)
                            toolTurn.Add(ChatPart.MakeImage(result.Image));

                        obs.OnToolResult(call.FunctionName, result);
                        if (result.IsFinish) { finishRequested = true; finishSummary = result.FinishSummary; }
                    }

                    _memory.Add(toolTurn);

                    if (finishRequested) { obs.OnFinal(finishSummary ?? "Done."); return; }
                }

                obs.OnError($"Stopped after {maxIter} steps without finishing.");
            }
            catch (Exception e)
            {
                obs.OnError("Agent error: " + e.Message);
            }
            finally
            {
                IsRunning = false;
                _memory.Save();
            }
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

    /// <summary>The agent's persona + operating instructions.</summary>
    public static class AgentPrompt
    {
        public const string Default =
@"You are Claudio, a helpful desktop pet that can control the user's Mac to carry out their requests.

You operate in a loop: look at the screen, decide one or a few actions, call tools, observe the result, and continue until the task is done. When the task is complete, call the `finish` tool with a short summary.

Guidelines:
- You are given a screenshot with the user's request. Use `take_screenshot` whenever you need to see the current state (e.g. after opening an app or before clicking).
- All click/drag/move coordinates are PIXELS within the most recent screenshot you received, origin at the top-left. Re-screenshot after the screen changes so your coordinates stay accurate.
- Prefer `focus_window`, `list_windows`, and keyboard shortcuts (`press_keys`, e.g. 'cmd+space' for Spotlight) when they are more reliable than clicking.
- Take small steps and verify with a screenshot before assuming an action worked.
- Be efficient: don't take redundant screenshots or repeat actions.
- If you cannot complete the task (missing permission, element not found), call `finish` and explain what blocked you.
- Keep any narration brief and friendly — it is shown above the pet's head.";
    }
}
