using System.Collections.Generic;
using System.Threading.Tasks;

namespace Claudio.Gemini
{
    /// <summary>
    /// The agent "brain" seam: a chat model that does function calling + multimodal input and,
    /// optionally, single-shot visual grounding. Both the cloud <see cref="GeminiClient"/> and the
    /// local <see cref="Claudio.Ollama.OllamaClient"/> implement this, so <see cref="Claudio.Agent.AgentLoop"/>
    /// is provider-agnostic. The conversation/response types (<see cref="ChatContent"/>,
    /// <see cref="GeminiResponse"/>, …) are the shared currency regardless of provider.
    /// </summary>
    public interface IChatProvider
    {
        /// <summary>True when the provider has everything it needs to run (key / endpoint / model).</summary>
        bool IsConfigured { get; }

        /// <summary>Human-readable reason shown when <see cref="IsConfigured"/> is false.</summary>
        string NotConfiguredError { get; }

        /// <summary>One agent turn: send the conversation + tool declarations, get back text/tool-calls.</summary>
        Task<GeminiResponse> GenerateAsync(
            string systemInstruction,
            List<ChatContent> contents,
            List<ToolDeclaration> tools);

        /// <summary>Locate a UI target in a screenshot and return its normalized 0..1000 click point.</summary>
        Task<GroundResult> GroundAsync(byte[] png, string mime, int imgW, int imgH, string description);
    }
}
