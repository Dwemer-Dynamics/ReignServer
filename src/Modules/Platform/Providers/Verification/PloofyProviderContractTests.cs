using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ReignServer
{
    internal static partial class LlmProviderService
    {
        private static List<Dictionary<string, object>> RunPloofyProviderContractTests()
        {
            var results = new List<Dictionary<string, object>>();
            void Check(string name, bool ok) => results.Add(TestDict("id", "ploofy_" + name, "passed", ok, "summary", name));
            bool Rejects(Action action, string code)
            {
                try { action(); return false; }
                catch (PloofyChatProvider.PloofyException ex) { return ex.Code == code && !ex.Message.Contains("private-fixture"); }
            }

            var settings = TestDict("llmProvider", OpenAiCompatibleProvider, "apiUrl", PloofyChatUrl,
                "dialogueModel", "existing-custom", "portraitProvider", "OpenRouter");
            NormalizeLlmProviderSettings(settings);
            Check("legacy_custom_unchanged", !UsesPloofy(settings) && ReadString(settings, "dialogueModel", "") == "existing-custom"
                && LlmProviders.Select(settings, PloofyChatUrl).Id == OpenAiCompatibleProvider && !NormalizeLlmProviderSettings(settings));
            using var keys = SettingsService.FixtureGlobalKeysForTests(settings,
                ("apiKey", "fixture-custom"), ("openRouterApiKey", "fixture-router"), ("ploofyApiKey", "fixture-ploofy"));
            MergeProviderSettings(settings, TestDict("llmProvider", " Ploofy ", "ploofyApiKey", "typed-value"));
            var payload = TestDict("apiKey", "override", "apiUrl", "https://foreign.invalid/chat");
            Check("fixed_named_route", LlmApiUrl(settings) == "https://ploofy.ai/llm/v1/chat/completions"
                && LlmRequestApiUrl(settings, payload) == PloofyChatUrl && LlmRequestApiKey(settings, payload) == "fixture-ploofy"
                && LlmProviders.Select(settings, PloofyChatUrl).Id == "ploofy" && LlmProviderConfigured(settings)
                && ChatModelKeys.All(key => ReadString(settings, key, "") == "swift"));
            var request = CreateProviderRequest(PloofyChatUrl, LlmApiKey(settings), settings, "application/json");
            Check("bearer_no_redirect", request.Headers["Authorization"] == "Bearer fixture-ploofy" && !request.AllowAutoRedirect
                && SettingsService.ProviderSecret(settings, "ploofyApiKey", "https://ploofy.ai.invalid/") == "");
            var ui = SettingsService.SettingsForUi(settings);
            Check("binding_only", ReadBool(ui, "ploofyApiKeyBound", false) && !settings.ContainsKey("ploofyApiKey")
                && !Json.Serialize(ui).Contains("fixture-ploofy") && !Json.Serialize(settings).Contains("typed-value")
                && SettingsService.SettingsFingerprint(settings).Contains("llmProvider=ploofy|apiUrl=" + PloofyChatUrl));
            MergeProviderSettings(settings, TestDict("dialogueModel", "sage", "memoryModel", "novelist", "actionRouterModel", "bard"));
            settings = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(settings));
            MergeProviderSettings(settings, TestDict("llmProvider", OpenAiCompatibleProvider,
                "banterProvider", PloofyProvider, "npcLivesApproachProvider", PloofyProvider));
            Check("preserve_other_profiles", LlmApiKey(settings) == "fixture-custom" && ReadString(settings, "dialogueModel", "") == "existing-custom"
                && ReadString(settings, "portraitProvider", "") == "OpenRouter");
            foreach (string route in new[] { "party_banter", "npc_approach" })
            {
                var alternate = SettingsService.BanterProviderSettings(TestDict("requestType", route), settings);
                Check(route, UsesPloofy(alternate) && LlmApiKey(alternate) == "fixture-ploofy"
                    && ActionPipelineService.ModelForRequest(alternate, route) == "sage");
            }
            MergeProviderSettings(settings, TestDict("llmProvider", PloofyProvider));
            Check("restore_roles", ActionPipelineService.ModelForRequest(settings, "dialogue") == "sage"
                && ActionPipelineService.ModelForRequest(settings, "memory") == "novelist"
                && ActionPipelineService.ModelForRequest(settings, "action_router") == "bard");
            var messages = new List<Dictionary<string, object>> { TestDict("role", "user", "content", "Return JSON. 雪") };
            var input = TestDict("maxTokens", 24, "response_format", TestDict("type", "json_object"), "tools", new object[0],
                "extra", TestDict("model", "foreign", "stream", true, "max_tokens", 9000, "reasoning", true, "provider", "foreign"));
            var wire = BuildChatRequestBody(settings, input, messages, "sage");
            DialogueService.ConfigurePromptCacheRouting(settings, input, wire, PloofyChatUrl, "sage", "dialogue");
            var routing = DialogueService.ConfigureReasoningRouting(settings, input, wire, PloofyChatUrl, "sage", "dialogue");
            Check("text_wire_and_budget", wire.Count == 4 && ReadString(wire, "model", "") == "sage" && ReadInt(wire, "max_tokens", 0) == 24
                && !ReadBool(wire, "stream", true) && Json.Serialize(wire["messages"]) == Json.Serialize(messages)
                && !ReadBool(routing, "providerControlsApplied", true));
            Check("lower_output_limit", ReadInt(BuildChatRequestBody(settings, TestDict("maxTokens", 100,
                "extra", TestDict("max_tokens", 30)), messages, "sage"), "max_tokens", 0) == 30);
            var invalid = ChatWithLlm(TestDict("requestType", "diagnostics", "model", "Invalid model"), null, null, settings);
            Check("invalid_model_no_dispatch", ReadString(invalid, "errorCode", "") == "ploofy_model_invalid"
                && ReadInt(invalid, "providerCallCount", -1) == 0);
            Check("model_validation", !PloofyChatProvider.ValidPloofyModel("") && !PloofyChatProvider.ValidPloofyModel("Two Words") && PloofyChatProvider.ValidPloofyModel("future-id"));
            ReadDictionary(settings, "globalKeyBindings").Remove("ploofyApiKey");
            var missing = ChatWithLlm(payload, null, null, settings);
            Check("missing_key_no_fallback", !LlmProviderConfigured(settings) && LlmRequestApiKey(settings, payload) == ""
                && ReadString(missing, "errorCode", "") == "api_key_missing" && ReadInt(missing, "providerCallCount", -1) == 0);
            Check("access_and_limits", PloofyChatProvider.PloofyHttpFailure(401).Message.Contains("key") && PloofyChatProvider.PloofyHttpFailure(403).Message.Contains("access")
                && PloofyChatProvider.PloofyHttpFailure(422).Message.Contains("context") && PloofyChatProvider.PloofyHttpFailure(429).Message.Contains("weekly")
                && PloofyChatProvider.PloofyHttpFailure(503).Code == "ploofy_http_503");

            const string fragment = "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\n";
            var chunks = new StringBuilder();
            string answer = ReadProviderStream(new StringReader("data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\n\n"
                + fragment + "data: {\"choices\":[],\"usage\":{\"completion_tokens\":1}}\n\ndata: [DONE]\n\n" + fragment),
                text => chunks.Append(text), null, true);
            PloofyChatProvider.ValidatePloofyReply(answer);
            var parsed = TryParseJsonObject(answer);
            Check("stream_text_and_usage", ExtractAssistantContent(parsed) == "hello" && chunks.ToString() == "hello"
                && ReadInt(ReadDictionary(parsed, "usage"), "completion_tokens", 0) == 1);
            Check("stream_refuses_partial", Rejects(() => ReadProviderStream(new StringReader(fragment), _ => { }, null, true), "ploofy_incomplete_stream")
                && Rejects(() => ReadProviderStream(new StringReader(fragment + "data: {\"error\":\"private-fixture\"}\n\n"), _ => { }, null, true), "ploofy_stream_error"));
            Check("reject_malformed_stream", Rejects(() => ReadProviderStream(new StringReader(
                "data: {\"choices\":[{\"delta\":{\"content\":true}}]}\n\ndata: [DONE]\n\n"), _ => { }, null, true), "ploofy_stream_error"));
            Check("reject_error_and_empty", Rejects(() => PloofyChatProvider.ValidatePloofyReply("{\"error\":\"private-fixture\"}"), "ploofy_response_error")
                && Rejects(() => PloofyChatProvider.ValidatePloofyReply("invalid"), "ploofy_response_error")
                && Rejects(() => PloofyChatProvider.ValidatePloofyReply("{\"choices\":[]}"), "ploofy_empty_reply")
                && Rejects(() => PloofyChatProvider.ValidatePloofyReply("{\"choices\":[{\"finish_reason\":\"length\"}]}"), "ploofy_output_limit"));
            return results;
        }
    }
}
