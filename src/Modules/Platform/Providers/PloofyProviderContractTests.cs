using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ReignServer
{
    internal static partial class LlmProviderService
    {
        private sealed class PreviewGateReader : StringReader
        {
            private readonly int boundary;
            private readonly Action beforeTail;
            private int offset;

            internal PreviewGateReader(string first, string rest, Action beforeTail) : base(first + rest)
            {
                boundary = first.Length;
                this.beforeTail = beforeTail;
            }

            public override int Read()
            {
                if (offset++ == boundary) beforeTail();
                return base.Read();
            }
        }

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
            string SpeechEvent(string part) => "data: " + Json.Serialize(TestDict("choices", new[] {
                TestDict("delta", TestDict("content", part, "reasoning_content", "hidden")) })) + "\n\n";
            var previews = new List<string>();
            string early = SpeechEvent("{\"reply\":\"Welcome. ");
            string tail = SpeechEvent("Stay a while, caf\\u00e9!\",\"decisionBrief\":{\"private\":\"hidden\"}}") + stop + end;
            bool sawBeforeTail = false;
            using (var reader = new PreviewGateReader(early, tail,
                () => sawBeforeTail = previews.SequenceEqual(new[] { "Welcome." })))
            {
                string result = new NanoDialogueStream(previews.Add).Read(reader, null);
                Check("preview_before_final", sawBeforeTail
                    && previews.SequenceEqual(new[] { "Welcome.", "Welcome. Stay a while, café!" })
                    && ExtractAssistantContent(TryParseStrictJsonObject(result)).Contains("decisionBrief")
                    && previews.All(text => !text.Contains("hidden")));
            }

            var ordered = new List<Dictionary<string, object>> { TestDict("role", "system", "content",
                "Return complete JSON: decisionBrief, reply, required structuredActionDecision and drinkActions, then metadata.") };
            var writerBody = BuildChatRequestBody(TestDict(), TestDict(), ordered, "fixture");
            var wireMessages = ReadDictionaryList(writerBody, "messages");
            Check("preview_speech_first_prompt", UseSpeechFirstWriterOrder(wireMessages)
                && ReadString(ReadDictionaryList(TryParseStrictJsonObject(Json.Serialize(writerBody)), "messages")[0],
                    "content", "").StartsWith("Return complete JSON: reply first", StringComparison.Ordinal)
                && !UseSpeechFirstWriterOrder(wireMessages));

            previews.Clear();
            var duplicate = new NanoDialogueStream(previews.Add);
            duplicate.Observe("{\"reply\":\"Welcome.\",\"reply\":\"Hidden.\"}");
            Check("preview_duplicate_cannot_publish", previews.Count == 0
                && TryParseStrictJsonObject("{\"reply\":\"Welcome.\",\"reply\":\"Hidden.\"}") == null);

            previews.Clear();
            var characterSplit = new NanoDialogueStream(previews.Add);
            foreach (char value in "{\"reply\":\"She said \\\"hello\\\". Next is \\ud83d\\ude00!\"}")
                characterSplit.Observe(value.ToString());
            Check("preview_escapes_and_unicode", previews.SequenceEqual(new[] { "She said \"hello\".", "She said \"hello\". Next is 😀!" }));

            foreach (string bad in new[] { "{\"response\":\"Hidden.\"}", "{\"wrapper\":{\"reply\":\"Hidden.\"}}",
                "{\"decisionBrief\":\"Hidden.\",\"reply\":\"Hidden.\"}", "{\"reply\":\"bad\\x. \"}",
                "{\"reply\":\"bad\\ud800. \"}", "{\"reply\":\"unfinished", "{\"reply\":{}", "junk{\"reply\":\"Hidden.\"}" })
            {
                previews.Clear();
                new NanoDialogueStream(previews.Add).Observe(bad);
                Check("preview_closed_" + DialogueService.PromptHash(bad).Substring(0, 8), previews.Count == 0);
            }

            previews.Clear();
            new NanoDialogueStream(previews.Add).ReadComplete(new StringReader(
                Json.Serialize(TestDict("choices", new[] { TestDict("finish_reason", "stop",
                    "message", TestDict("content", "{\"reply\":\"Buffered.\"}")) }))), null);
            Check("preview_plain_json_fallback", previews.Count == 0);

            using (var reader = new PreviewGateReader(early, tail, () => { }))
            {
                bool canceled = false;
                previews.Clear();
                try { new NanoDialogueStream(previews.Add).Read(reader, () => previews.Count > 0); }
                catch (OperationCanceledException) { canceled = true; }
                Check("preview_cancel_no_final", canceled && previews.SequenceEqual(new[] { "Welcome." }));
            }

            using (var framedWire = new MemoryStream())
            {
                var stream = new Program.DialoguePreviewStream(framedWire);
                stream.WritePreview("Welcome.");
                stream.WritePreview("Welcome.");
                stream.WritePreview("Different.");
                stream.WritePreview("Welcome. Take a seat.");
                var final = TestDict("ok", true, "reply", "Welcome. Take a seat.", "conversationExchange",
                    TestDict("exchangeId", "fixture"), "queuedDialogueActions", new[] { TestDict("id", "fixture_action") },
                    "actionGate", TestDict("status", "accepted"), "decisionBrief", "hidden", "llm", TestDict("content", "raw"));
                stream.WriteFinal(200, Program.ProjectDialogueStreamFinal(final));
                stream.WriteFinal(200, TestDict("reply", "duplicate"));
                stream.WritePreview("Welcome. Take a seat. late");
                string body = Encoding.UTF8.GetString(framedWire.ToArray()).Split("\r\n\r\n")[1];
                var events = body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(TryParseStrictJsonObject).ToList();
                Check("preview_http_frames", events.Count == 3 && ReadInt(events[0], "seq", 0) == 1
                    && ReadInt(events[1], "seq", 0) == 2 && ReadString(events[2], "type", "") == "final");
                var actual = events.Count == 3 ? ReadDictionary(events[2], "body") : null;
                var expected = CloneDictionary(final);
                expected.Remove("decisionBrief");
                expected.Remove("llm");
                Check("preview_final_preserves_gameplay_payload", actual != null && CanonicalJson(actual) == CanonicalJson(expected)
                    && !body.Contains("hidden") && !body.Contains("duplicate") && !body.Contains("late"));
            }

            var ordinary = TestDict("viewInsertionReceipt", "reign-individual-view-insertion-v1", "conversationMode",
                "in_person", "channel", "in_person");
            ordinary["sceneParticipants"] = new[] { TestDict("heroStringId", "fixture_npc") };
            ordinary["heroStringId"] = "fixture_npc";
            ordinary["playerHeroStringId"] = "fixture_player";
            ordinary["mcmTestMode"] = false;
            ordinary["playerPromptLabel"] = "";
            ordinary["structuredActionContext"] = TestDict("playerId", "fixture_player", "npcId", "fixture_npc",
                "channel", 0, "conversationId", "fixture_context", "adultParticipant", true,
                "npcOfferGuide", TestDict("available", true));
            const string ordinaryText = "Welcome to town.";
            Check("preview_scope_ordinary", DialogueService.CanPreviewIndividualDialogue(ordinary, ordinaryText));
            const string freeTextRequest = "Please bring me to town.";
            Check("preview_scope_unmarked_action_request", !DialogueService.CanPreviewIndividualDialogue(ordinary, freeTextRequest));
            foreach (var actionSignal in TestDict("currentRequestCue", true,
                "namedTargets", new[] { TestDict("id", "fixture_town", "kind", "settlement", "name", "Town") },
                "priorNpcOffer", TestDict("revision", 1, "playerPerspective", "We agree on a price.")))
            {
                var actionTurn = CloneDictionary(ordinary);
                var actionContext = CloneDictionary(ReadDictionary(ordinary, "structuredActionContext"));
                actionContext[actionSignal.Key] = actionSignal.Value;
                actionTurn["structuredActionContext"] = actionContext;
                Check("preview_scope_action_" + actionSignal.Key,
                    !DialogueService.CanPreviewIndividualDialogue(actionTurn, ordinaryText));
            }
            var fixtureNpc = TestDict("heroStringId", "fixture_npc");
            var fixtureIdentity = TestDict("knowsIdentity", true, "canonicalNameAllowed", true, "usableName", "Player");
            foreach (var scenario in new[] {
                (Name: "success", Tail: "Please sit!\",\"decisionBrief\":{\"memo\":\"DO_NOT_SHOW\"}}", Stop: stop, Accepted: true),
                (Name: "duplicate", Tail: "Do not show this either!\",\"reply\":\"DO_NOT_SHOW\"}", Stop: stop, Accepted: false),
                (Name: "malformed", Tail: "Whoops\\x, DO_NOT_SHOW\"}", Stop: stop, Accepted: false),
                (Name: "invalid_unicode_key", Tail: "\",\"\\ud800\":\"DO_NOT_SHOW\"}", Stop: stop, Accepted: false),
                (Name: "invalid_unicode_value", Tail: "\\ud800 DO_NOT_SHOW\"}", Stop: stop, Accepted: false),
                (Name: "quiet", Tail: "\",\"participation\":\"quiet\",\"decisionBrief\":{\"memo\":\"DO_NOT_SHOW\"}}", Stop: stop, Accepted: true),
                (Name: "guarded_text", Tail: "[Bannerlord Reign action queued: DO_NOT_SHOW]\"}", Stop: stop, Accepted: false),
                (Name: "refused", Tail: "", Stop: stop.Replace("\"delta\":{}", "\"delta\":{\"refusal\":\"DO_NOT_SHOW\"}"), Accepted: false)
            })
            {
                using var output = new MemoryStream();
                var writer = new Program.DialoguePreviewStream(output);
                bool visibleBeforeTail = false;
                string OutputText() => Encoding.UTF8.GetString(output.ToArray());
                var publish = writer.Bind(text => DialogueService.IsStablePublicDialoguePreview(
                    text, ordinary, fixtureNpc, "Player", fixtureIdentity));
                string providerTail = scenario.Tail.Length == 0 ? "" : SpeechEvent(scenario.Tail);
                using var reader = new PreviewGateReader(early, providerTail + scenario.Stop + end,
                    () => visibleBeforeTail = OutputText().Contains("\"text\":\"Welcome.\"") && !OutputText().Contains("\"type\":\"final\""));
                Dictionary<string, object> transport;
                try
                {
                    string bodyJson = new NanoDialogueStream(publish).Read(reader, null);
                    transport = TestDict("ok", true, "content", ExtractAssistantContent(TryParseStrictJsonObject(bodyJson)));
                }
                catch (InvalidDataException)
                {
                    transport = TestDict("ok", false, "error", "fixture unavailable");
                }
                var accepted = DialogueService.GenerateSinglePassConversation(TestDict(), CloneDictionary(ordinary),
                    "dialogue", responder: _ => transport);
                bool ok = ReadBool(accepted, "ok", false);
                // Count and inspect frames before completing the request. Final
                // canonical speech is a separate authority and outside this test's preview assertions.
                string current = OutputText();
                int expectedPreviews = scenario.Name == "success" ? 2 : 1;
                Check("preview_delayed_" + scenario.Name, visibleBeforeTail
                    && current.Split("\"type\":\"preview\"", StringSplitOptions.None).Length == expectedPreviews + 1
                    && !current.Contains("DO_NOT_SHOW", StringComparison.Ordinal)
                    && ok == scenario.Accepted);
                writer.WriteFinal(200, TestDict("ok", ok, "error", ok ? "" : "fixture unavailable"));
                Check("preview_delayed_final_" + scenario.Name, OutputText().Contains("\"type\":\"final\"")
                    && OutputText().Contains(ok ? "\"ok\":true" : "\"ok\":false"));
            }
            foreach (var item in TestDict("conversationMode", "party_chat", "channel", "ambassador_official",
                "privateAudienceHeroStringId", "npc", "privatePlayerInputForSpeaker", true,
                "publicPlayerText", "", "retryOfCorrelationId", "old", "structuredActionContext",
                TestDict("proposal", TestDict()), "governmentPrivateContext", TestDict("enabled", true)))
            {
                var scoped = CloneDictionary(ordinary);
                scoped[item.Key] = item.Value;
                Check("preview_scope_" + item.Key, !DialogueService.CanPreviewIndividualDialogue(scoped, "Welcome to town."));
            }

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
