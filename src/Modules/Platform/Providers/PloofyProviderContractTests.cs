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
                catch (PloofyException ex) { return ex.Code == code && !ex.Message.Contains("private-fixture"); }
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
            Check("model_validation", !ValidPloofyModel("") && !ValidPloofyModel("Two Words") && ValidPloofyModel("future-id"));
            ReadDictionary(settings, "globalKeyBindings").Remove("ploofyApiKey");
            var missing = ChatWithLlm(payload, null, null, settings);
            Check("missing_key_no_fallback", !LlmProviderConfigured(settings) && LlmRequestApiKey(settings, payload) == ""
                && ReadString(missing, "errorCode", "") == "api_key_missing" && ReadInt(missing, "providerCallCount", -1) == 0);
            Check("access_and_limits", PloofyHttpFailure(401).Message.Contains("key") && PloofyHttpFailure(403).Message.Contains("access")
                && PloofyHttpFailure(422).Message.Contains("context") && PloofyHttpFailure(429).Message.Contains("weekly")
                && PloofyHttpFailure(503).Code == "ploofy_http_503");

            // Same transport as the optional NanoGPT pilot, with independent
            // framing and no provider, sockets, action dispatch or credentials.
            string frame = "data: {\"id\":\"opaque\",\"model\":\"test\",\"choices\":[{\"delta\":{\"content\":\"yes\"}}]}\r\n\r\n";
            string stop = "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n";
            string end = "data: [DONE]\n\n";
            string usageEvent = "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":91}}\n\n";
            string Speak(string input) => new NanoDialogueStream().Read(new StringReader(input), null);
            var nano = TryParseJsonObject(Speak(": ping\n\n" + frame + frame.Replace("yes", " — café")
                + stop + usageEvent + end));
            Check("foreground_stream", ExtractAssistantContent(nano) == "yes — café"
                && ReadInt(ReadDictionary(nano, "usage"), "prompt_tokens", 0) == 91
                && ReadString(nano, "model", "") == "test" && ReadString(nano, "id", "") == "opaque");
            string full = Json.Serialize(nano);
            string Whole(string text) => new NanoDialogueStream().ReadComplete(new StringReader(text), null);
            Check("foreground_plain", Whole(full) == full);
            bool rejected = false;
            try { Whole(full.Replace("stop", "length")); } catch (InvalidDataException) { rejected = true; }
            Check("foreground_plain_truncation", rejected);
            string structured = "{\"reply\":\"Hello, \\\"traveller\\\"!\"}";
            var data = new StringBuilder();
            foreach (string part in new[] { structured.Substring(0, 14), structured.Substring(14) })
                data.Append("data: ").Append(Json.Serialize(TestDict("choices", new[] {
                    TestDict("delta", TestDict("content", part, "reasoning_content", "hidden")) }))).Append("\n\n");
            var split = TryParseJsonObject(Speak(data.ToString() + stop + end));
            Check("foreground_escaped", ExtractAssistantContent(split) == structured && !Json.Serialize(split).Contains("hidden"));
            foreach (var fixture in new Dictionary<string,string> {
                ["truncated"] = frame + stop, ["no_stop"] = frame + end,
                ["length"] = frame + stop.Replace("stop", "length") + end,
                ["tools"] = frame.Replace("\"content\":\"yes\"", "\"tool_calls\":[{}]") + stop + end,
                ["malformed"] = "data: {bad}\n\n" + frame + stop + end,
                ["identity"] = frame + frame.Replace("opaque", "another") + stop + end,
                ["oversize"] = "data: " + new string('a', 262145),
                ["error"] = frame + "data: {\"error\":{}}\n\n" + stop + end })
            {
                bool refused = false;
                try { Speak(fixture.Value); } catch (InvalidDataException) { refused = true; }
                Check("foreground_refuse_" + fixture.Key, refused);
            }

            const string fragment = "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\n";
            var chunks = new StringBuilder();
            string answer = ReadProviderStream(new StringReader("data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\n\n"
                + fragment + "data: {\"choices\":[],\"usage\":{\"completion_tokens\":1}}\n\ndata: [DONE]\n\n" + fragment),
                text => chunks.Append(text), null, true);
            ValidatePloofyReply(answer);
            var parsed = TryParseJsonObject(answer);
            Check("stream_text_and_usage", ExtractAssistantContent(parsed) == "hello" && chunks.ToString() == "hello"
                && ReadInt(ReadDictionary(parsed, "usage"), "completion_tokens", 0) == 1);
            Check("stream_refuses_partial", Rejects(() => ReadProviderStream(new StringReader(fragment), _ => { }, null, true), "ploofy_incomplete_stream")
                && Rejects(() => ReadProviderStream(new StringReader(fragment + "data: {\"error\":\"private-fixture\"}\n\n"), _ => { }, null, true), "ploofy_stream_error"));
            Check("reject_malformed_stream", Rejects(() => ReadProviderStream(new StringReader(
                "data: {\"choices\":[{\"delta\":{\"content\":true}}]}\n\ndata: [DONE]\n\n"), _ => { }, null, true), "ploofy_stream_error"));
            Check("reject_error_and_empty", Rejects(() => ValidatePloofyReply("{\"error\":\"private-fixture\"}"), "ploofy_response_error")
                && Rejects(() => ValidatePloofyReply("invalid"), "ploofy_response_error")
                && Rejects(() => ValidatePloofyReply("{\"choices\":[]}"), "ploofy_empty_reply")
                && Rejects(() => ValidatePloofyReply("{\"choices\":[{\"finish_reason\":\"length\"}]}"), "ploofy_output_limit"));
            return results;
        }
    }
}
