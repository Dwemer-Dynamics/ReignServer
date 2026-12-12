using System.Collections.Generic;
using System.Linq;

namespace ReignServer
{
    /// <summary>
    /// The registered chat providers in selection order. The Codex subscription provider is chosen whenever the
    /// settings select it. Named Ploofy requires its fixed endpoint. Other HTTP providers use the endpoint
    /// (OpenRouter, Ollama Cloud, or the OpenAI-compatible fallback that also serves NanoGPT and custom endpoints).
    /// </summary>
    internal static class LlmProviders
    {
        internal static readonly IReadOnlyList<ILlmProvider> All = new ILlmProvider[]
        {
            new CodexSubscriptionChatProvider(),
            new PloofyChatProvider(),
            new OpenRouterChatProvider(),
            new OllamaCloudChatProvider(),
            new OpenAiCompatibleChatProvider()
        };

        internal static ILlmProvider Select(Dictionary<string, object> settings, string apiUrl)
            => All.First(provider => provider.Handles(settings, apiUrl));
    }
}
