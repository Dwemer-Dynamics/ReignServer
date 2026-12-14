using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace ReignServer
{
    internal sealed class PloofyChatProvider : HttpChatProvider
    {
        public override string Id => LlmProviderService.PloofyProvider;

        public override bool Handles(Dictionary<string, object> settings, string apiUrl) =>
            apiUrl == LlmProviderService.PloofyChatUrl && LlmProviderService.UsesPloofy(settings);

        // Suggestions are not an access list. Account availability and context limits vary.
        internal static bool ValidPloofyModel(string model) =>
            !string.IsNullOrWhiteSpace(model) && model.Length <= 200
            && !model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || char.IsUpper(c));

        internal sealed class PloofyException(string code, string message) : InvalidOperationException(message)
        {
            internal string Code { get; } = code;
        }

        // Never surface an upstream error body. It may echo the Authorization header or a private prompt.
        internal static PloofyException PloofyHttpFailure(int status) => new PloofyException(
            status > 0 ? "ploofy_http_" + status : "ploofy_connection",
            (status > 0 ? "Ploofy HTTP " + status + ". " : "Could not reach Ploofy. ") + (status switch
            {
                401 or 403 => "Check the Ploofy key, subscription and model access.",
                400 or 422 => "Check the model ID and reduce history or output to fit the model context window.",
                404 => "Check whether the selected model is available to your key.",
                429 => "Check the five-hour and weekly limits in your Ploofy account. Wait for the reset before retrying.",
                _ => "Check the model status in your Ploofy account and try again later."
            }));

        internal static PloofyException PloofyTransportFailure(WebException ex)
        {
            using var response = ex.Response;
            return PloofyHttpFailure(response is HttpWebResponse http ? (int)http.StatusCode : 0);
        }

        internal static void ValidatePloofyReply(string body)
        {
            var raw = TryParseJsonObject(body);
            if (raw == null || raw.GetValueOrDefault("error") != null)
                throw new PloofyException("ploofy_response_error", "Ploofy returned an invalid response. Check the model and account status.");
            if (ChatResponse.ExtractFinishReason(raw) == "length")
                throw new PloofyException("ploofy_output_limit", "Ploofy reached the output limit before completing the reply.");
            if (raw.GetValueOrDefault("choices") is not System.Collections.IList { Count: > 0 } choices
                || choices[0] is not Dictionary<string, object> choice
                || ReadDictionary(choice, "message")?.GetValueOrDefault("content") is not string content
                || string.IsNullOrWhiteSpace(DialogueService.SanitizeReasoningContent(content)))
                throw new PloofyException("ploofy_empty_reply", "Ploofy returned no visible assistant text.");
        }
    }

    internal static partial class LlmProviderService
    {
        internal const string PloofyProvider = "ploofy";
        internal const string PloofyChatUrl = "https://ploofy.ai/llm/v1/chat/completions";
        private const string DefaultPloofyModel = "swift";

        internal static bool UsesPloofy(Dictionary<string, object> settings) =>
            NormalizeLlmProvider(ReadString(settings, "llmProvider", "")) == PloofyProvider;
    }
}
