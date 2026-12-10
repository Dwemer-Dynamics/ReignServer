using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignServer
{
    internal static partial class LlmProviderService
    {
        private static List<Dictionary<string, object>> RunOpenRouterProviderContractTests()
        {
            var rows = new List<Dictionary<string, object>>();
            Action<string, bool> check = (id, passed) => rows.Add(new Dictionary<string, object> {
                ["id"] = "openrouter_" + id, ["passed"] = passed, ["summary"] = id });
            var settings = new Dictionary<string, object> { ["llmProvider"] = "openai_compatible",
                ["apiUrl"] = PortraitsService.NanoGptChatCompletionsUrl, ["dialogueModel"] = "legacy-dialogue",
                ["selectorModel"] = "legacy-selector", ["actionPlannerModel"] = "legacy-planner", ["actionRouterModel"] = "legacy-router" };
            // Keys come only from Global API Keys: each chat slot resolves its own fixture global key.
            using var keys = SettingsService.FixtureGlobalKeysForTests(settings, ("nanoGptApiKey", "fixture-nano"), ("openRouterApiKey", "fixture-router"));
            check("migration", NormalizeLlmProviderSettings(settings) && LlmApiUrl(settings) == PortraitsService.NanoGptChatCompletionsUrl
                && LlmApiKey(settings) == "fixture-nano" && ReadString(settings, "llmProvider", "") == NanoGptProvider
                && !settings.ContainsKey("openRouterApiKey") && !NormalizeLlmProviderSettings(settings));
            var legacyModels = ChatModelProfile(settings, "");
            MergeProviderSettings(settings, new Dictionary<string, object> { ["llmProvider"] = "openrouter", ["openRouterApiKey"] = "typed-router" });
            check("switch_endpoint_key_models", LlmApiUrl(settings) == OpenRouterChatUrl && LlmApiKey(settings) == "fixture-router"
                && !settings.ContainsKey("openRouterApiKey")
                && LlmProviderConfigured(settings) && ChatModelKeys.All(k => ReadString(settings, k, "")
                    == "openai/gpt-5.5"));
            settings["enableMinimeMemoryWorker"] = true; settings["minimeRerankUrl"] = "http://fixture-local.invalid/rerank";
            var activeModels = ChatModelProfile(settings, "");
            var oldFields = RetiredMemorySettings.ToDictionary(k => k, k => (object)(k.EndsWith("Model") ? "obsolete-model" : "obsolete-setting"));
            oldFields["highMemoryMode"] = true;
            oldFields["memoryFinalCheckEnabled"] = true;
            MergeProviderSettings(settings, oldFields);
            check("retired_memory_settings_removed_without_model_changes", RetiredMemorySettings.All(k => !settings.ContainsKey(k))
                && CanonicalJson(activeModels) == CanonicalJson(ChatModelProfile(settings, "")));
            check("active_local_background_config_preserved", ReadBool(settings, "enableMinimeMemoryWorker", false)
                && ReadString(settings, "minimeRerankUrl", "") == "http://fixture-local.invalid/rerank"
                && !ChatModelKeys.Contains("selectorModel"));
            foreach (var profile in ReadDictionary(settings, "llmModelProfiles").Values.OfType<Dictionary<string, object>>())
            {
                profile["memoryEvidenceModel"] = "obsolete-analyst";
                profile["memoryCheckerModel"] = "obsolete-checker"; profile["selectorModel"] = "obsolete-selector";
            }
            settings["highMemoryMode"] = true;
            check("saved_profile_retirement_is_idempotent", NormalizeLlmProviderSettings(settings)
                && !RetiredMemorySettings.Any(settings.ContainsKey)
                && ReadDictionary(settings, "llmModelProfiles").Values.OfType<Dictionary<string, object>>()
                    .All(p => !p.ContainsKey("memoryEvidenceModel") && !p.ContainsKey("memoryCheckerModel") && !p.ContainsKey("selectorModel"))
                && !NormalizeLlmProviderSettings(settings));
            check("normal_memory_summary_model_remains_independent", ChatModelKeys.Contains("memoryModel")
                && !ChatModelKeys.Contains("memoryCheckerModel") && !ChatModelKeys.Contains("memoryEvidenceModel")
                && ReadString(settings, "memoryModel", "") == "openai/gpt-5.5");
            var edits = ChatModelKeys.ToDictionary(k => k, k => (object)("openai/fixture-" + k));
            MergeProviderSettings(settings, edits);
            settings = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(settings));
            NormalizeLlmProviderSettings(settings);
            foreach (string destination in new[] { NanoGptProvider, CodexSubscriptionProvider, OpenRouterProvider })
            {
                MergeProviderSettings(settings, new Dictionary<string, object> { ["llmProvider"] = destination });
                check("restore_" + destination, destination == NanoGptProvider
                    ? ChatModelKeys.All(k => ReadString(settings, k, "") == ReadString(legacyModels, k, "")) && LlmApiKey(settings) == "fixture-nano"
                    : destination == OpenRouterProvider ? ChatModelKeys.All(k => ReadString(settings, k, "") == ReadString(edits, k, ""))
                    : UsesCodexSubscription(settings));
            }
            foreach (object typed in new object[] { "", "  ", "************", null, "typed-value" })
            {
                MergeProviderSettings(settings, new Dictionary<string, object> { ["nanoGptApiKey"] = typed, ["openRouterApiKey"] = typed });
                check("typed_key_ignored_" + rows.Count, !settings.ContainsKey("nanoGptApiKey") && !settings.ContainsKey("openRouterApiKey")
                    && LlmApiKey(settings) == "fixture-router");
            }
            var ui = SettingsService.SettingsForUi(settings);
            string uiJson = Json.Serialize(ui);
            check("ui_holds_no_key", !uiJson.Contains("fixture-nano") && !uiJson.Contains("fixture-router")
                && ReadBool(ui, "openRouterApiKeyBound", false) && ReadBool(ui, "nanoGptApiKeyBound", false));
            ReadDictionary(settings, "globalKeyBindings").Remove("openRouterApiKey");
            NormalizeLlmProviderSettings(settings);
            check("unbound_slot_has_no_fallback", LlmApiKey(settings) == "" && !LlmProviderConfigured(settings)
                && SettingsService.ProviderSecret(settings, "nanoGptApiKey", PortraitsService.NanoGptChatCompletionsUrl) == "fixture-nano");
            var custom = new Dictionary<string, object> { ["apiUrl"] = "https://custom.invalid/v1/chat/completions", ["apiKey"] = "fixture-custom", ["dialogueModel"] = "custom-model" };
            NormalizeLlmProviderSettings(custom);
            check("custom_migration", LlmApiUrl(custom).StartsWith("https://custom.invalid/") && LlmApiKey(custom) == ""
                && !custom.ContainsKey("nanoGptApiKey") && !custom.ContainsKey("openRouterApiKey"));
            check("host_boundary", IsOpenRouterApiUrl(OpenRouterChatUrl) && !IsOpenRouterApiUrl("https://openrouter.ai.attacker.invalid/api/v1")
                && !IsOpenRouterApiUrl("http://openrouter.ai/api/v1") && NormalizeLlmProvider("OpenRouter") == OpenRouterProvider);
            var payload = new Dictionary<string, object> { ["maxTokens"] = 3600,
                ["response_format"] = new Dictionary<string, object> { ["type"] = "json_object" } };
            var messages = new List<Dictionary<string, object>> { new Dictionary<string, object> { ["role"] = "user", ["content"] = "Unicode 雪 😀" } };
            var body = BuildChatRequestBody(settings, payload, messages, "openai/gpt-5.5");
            check("chat_wire_contract", ReadString(body, "model", "") == "openai/gpt-5.5" && ReadInt(body, "max_tokens", 0) == 3600
                && !ReadBool(body, "stream", true) && ReadDictionary(body, "response_format") != null
                && ReadString(ReadDictionaryList(Json.Deserialize<Dictionary<string, object>>(Json.Serialize(body)), "messages")[0], "content", "") == "Unicode 雪 😀");
            settings["reasoningMode"] = "selective"; settings["reasoningEffort"] = "medium";
            foreach (string type in new[] { "dialogue", "action_router" })
            {
                var b = new Dictionary<string, object>();
                var route = DialogueService.ConfigureReasoningRouting(settings, new Dictionary<string, object>(), b, OpenRouterChatUrl, "openai/gpt-5.5", type);
                var reasoning = ReadDictionary(b, "reasoning");
                check("reasoning_" + type, ReadBool(route, "providerControlsApplied", false) && ReadBool(reasoning, "exclude", false)
                    && ReadString(reasoning, "effort", "") == (type == "dialogue" ? "medium" : "none"));
            }
            body["caching"] = true; body["stickyprovider"] = true;
            DialogueService.ConfigurePromptCacheRouting(settings, payload, body, OpenRouterChatUrl, "openai/gpt-5.5", "dialogue");
            check("no_nano_cache_flags", !body.ContainsKey("caching") && !body.ContainsKey("stickyprovider"));
            var drafts = new Dictionary<string, object> { [NanoGptProvider] = new Dictionary<string, object> { ["dialogueModel"] = "draft-nano" },
                [OpenRouterProvider] = new Dictionary<string, object> { ["dialogueModel"] = "openai/draft-router" } };
            MergeProviderSettings(settings, new Dictionary<string, object> { ["llmModelProfiles"] = drafts, ["dialogueModel"] = "openai/draft-router" });
            MergeProviderSettings(settings, new Dictionary<string, object> { ["llmProvider"] = NanoGptProvider });
            check("inactive_draft_preserved", ReadString(settings, "dialogueModel", "") == "draft-nano");
            check("nano_cache_probe_allowed", DialogueService.SupportsPromptCacheProbe(settings));
            settings["llmProvider"] = OpenRouterProvider;
            check("router_cache_probe_blocked", !DialogueService.SupportsPromptCacheProbe(settings));
            settings["llmProvider"] = CodexSubscriptionProvider;
            check("codex_cache_probe_blocked", !DialogueService.SupportsPromptCacheProbe(settings));
            return rows;
        }
    }
}
