using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        private static List<Dictionary<string, object>> RunSinglePassConversationSelfTests()
        {
            var rows = new List<Dictionary<string, object>>();
            void Check(string id, bool ok) => rows.Add(TestDict("caseId", "single_pass_" + id, "passed", ok, "summary", id));
            const string speech = "I'll put it to each of them. If the caravan stands, would you go?";
            LlmProviderService.CheckDialogueRetryCache(Check, content =>
                PrepareSinglePassConversationResponse(TestDict("ok", true, "content", content), "dialogue"));
            const string placeholder = "legacy compatibility only; prefer actionGate for normal gameplay";
            var mixed = PrepareSinglePassConversationResponse(TestDict("ok", true, "content",
                Json.Serialize(TestDict("reply", speech, "suggestedActions", new[]
                {
                    TestDict("command", "first"), TestDict("command", placeholder),
                    TestDict("command", placeholder + "!"), TestDict("command", "last")
                }))), "dialogue");
            var mixedReply = TryParseJsonObject(ReadString(mixed, "content", ""));
            Check("exact_legacy_example_only", ReadBool(mixed, "ok", false)
                && ReadInt(ReadDictionary(mixed, "conversationDelivery"), "discardedActionExamples", 0) == 1
                && ReadDictionaryList(mixedReply, "suggestedActions").Select(a => ReadString(a, "command", ""))
                    .SequenceEqual(new[] { "first", placeholder + "!", "last" }));
            int configuredLimit = SettingsService.CheckNpcReplyLimitSettings(Check);
            foreach (string mode in new[] { "dialogue", "party_chat", "social_event", "castle_chat", "court_life", "family_chambers", "royal_council" })
            {
                int calls = 0;
                var payload = TestDict("worldDay", 20.25d);
                var result = GenerateSinglePassConversation(TestDict(), payload, mode, responder: _ =>
                {
                    calls++;
                    return TestDict("ok", true, "content", Json.Serialize(TestDict("reply", speech,
                        "emotion", "thoughtful", "memoryWrites", new[] { TestDict("text", "They discussed the caravan.") })));
                });
                var parsed = TryParseJsonObject(ReadString(result, "content", ""));
                Check(mode + "_one_call_missing_optional_metadata_delivers", calls == 1 && ReadBool(result, "ok", false)
                    && ReadString(parsed, "reply", "") == speech && !parsed.ContainsKey("structuredActionDecision"));
                string final = speech;
                parsed["repairStatus"] = TestDict("allChecksCleared", false);
                Check(mode + "_no_late_semantic_veto", FinalizeConversationGrounding(payload, "npc", parsed, ref final) && final == speech);
                string envelopeBeforeDelivery = Json.Serialize(parsed);
                const string prefix = "The tavern\n\n";
                const string suffix = "\n\n" + ConversationResponseService.DialogueActionFailureNotice;
                final = prefix + speech + suffix;
                Check(mode + "_npc_reply_target_keeps_full_reply_and_delivery_hash",
                    speech.Length > configuredLimit && FinalizeConversationGrounding(payload, "npc", parsed, ref final)
                    && final == prefix + speech + suffix && Json.Serialize(parsed) == envelopeBeforeDelivery
                    && ReadString(ReadDictionary(payload, "conversationGrounding"), "replyHash", "") == ConversationExactTextHash(final));
                Check(mode + "_clone_keeps_server_policy", IsSinglePassConversation(CloneDictionary(payload)));
                Check(mode + "_no_time_charge", IntoxicationWorldHour(payload) == 486d && ReadDouble(payload, "worldDay", 0) == 20.25d);
            }
            Check("npc_reply_target_appears_in_the_prompt",
                ConversationReplyLengthInstruction(0) == ""
                && ConversationReplyLengthInstruction(configuredLimit).Contains("33 characters", StringComparison.Ordinal)
                && ConversationReplyLengthInstruction(1000, partyPlayerExchange: true).Contains("1000 characters", StringComparison.Ordinal));
            var forged = TestDict("conversationDeliveryPolicy", "single_pass", "singlePass", true);
            Check("serialized_flags_have_no_authority", !IsSinglePassConversation(forged));
            var transport = TestDict("ok", false, "content", Json.Serialize(TestDict("reply", speech)), "error", "connection failed");
            Check("real_transport_failure_not_promoted", !ReadBool(PrepareSinglePassConversationResponse(transport, "dialogue"), "ok", true));
            foreach (string content in new[] { "{}", "", "{\"reply\":{\"text\":\"secret\"}}", "{\"reply\":12}", "{\"private\":{\"reply\":\"secret\"}}", "{\"reply\":\"first\",\"reply\":\"second\"}", "{\"reply\":\"unfinished", "{\"reply\":\"first\"} {\"reply\":\"second\"}" })
                Check("no_invented_reply_" + PromptHash(content).Substring(0, 8), !ReadBool(PrepareSinglePassConversationResponse(TestDict("ok", true, "content", content), "dialogue"), "ok", true));
            var partial = PrepareSinglePassConversationResponse(TestDict("ok", true,
                "content", "{\"structuredActionDecision\":{\"kind\":\"accept\"},\"reply\":\"Keep talking.\",\"drinkActions\":["), "dialogue");
            var partialParsed = TryParseJsonObject(ReadString(partial, "content", ""));
            Check("truncated_tail_keeps_only_closed_outer_speech", ReadBool(partial, "ok", false)
                && ReadString(partialParsed, "reply", "") == "Keep talking." && !partialParsed.ContainsKey("structuredActionDecision")
                && !partialParsed.ContainsKey("drinkActions"));
            var quiet = PrepareSinglePassConversationResponse(TestDict("ok", true, "content", "{\"participation\":\"quiet\",\"reply\":\"\"}"), "party_chat", true);
            Check("intentional_quiet_survives", ReadBool(quiet, "ok", false));
            foreach (string bad in new[] { "not JSON", "{\"reply\":\"first\",\"reply\":\"second\"}" })
                Check("malformed_group_is_failure_" + PromptHash(bad).Substring(0, 8), !ReadBool(
                    PrepareSinglePassConversationResponse(TestDict("ok", true, "content", bad), "party_chat", true), "ok", true));
            Check("unnamed_private_text_is_never_promoted", !ReadBool(PrepareSinglePassConversationResponse(TestDict("ok", true,
                "content", "{\"\":\"private thought\",\"privateAssessment\":\"secret\",\"decisionBrief\":{}}"), "dialogue"), "ok", true));
            var letter = GenerateSinglePassConversation(TestDict(), TestDict(), "correspondence", responder: _ =>
                TestDict("ok", true, "content", "{\"body\":\"I received your letter.\"}"));
            Check("letter_delivered_without_repairs", ReadBool(letter, "ok", false)
                && ReadString(PrepareCorrespondenceDelivery(letter), "body", "") == "I received your letter.");
            Check("letter_can_decline_reply", ReadBool(PrepareSinglePassConversationResponse(TestDict("ok", true,
                "content", "{\"shouldReply\":false,\"body\":\"\"}"), "correspondence"), "ok", false));
            Check("truncated_letter_is_not_regenerated", !ReadBool(PrepareSinglePassConversationResponse(TestDict("ok", true,
                "content", "{\"body\":\"I received it.\",\"privateAssessment\":["), "correspondence"), "ok", true));
            var actionPayload = TestDict("structuredActionProtocolVersion", Reign.Core.Contracts.Actions.ActionNegotiation.ProtocolVersion,
                "playerHeroStringId", "player", "heroStringId", "npc", "structuredActionContext", TestDict("playerId", "player", "npcId", "npc", "conversationId", "session"));
            var actionResult = GenerateSinglePassConversation(TestDict(), actionPayload, "dialogue", responder: _ => TestDict("ok", true,
                "content", Json.Serialize(TestDict("reply", speech, "structuredActionDecision", TestDict("kind", "accept", "proposalId", "forged", "revision", 99, "termsHash", "wrong", "clauses", new object[0])))));
            var actionParsed = TryParseJsonObject(ReadString(actionResult, "content", ""));
            CaptureStructuredActionDecision(actionPayload, actionParsed);
            string actionSpeech = speech;
            var actionDecision = ReadDictionary(actionParsed, "structuredActionDecision");
            Check("npc_reply_target_keeps_speech_and_structured_action_decision",
                FinalizeConversationGrounding(actionPayload, "npc", actionParsed, ref actionSpeech)
                && actionSpeech == speech
                && ReferenceEquals(actionDecision, ReadDictionary(actionParsed, "structuredActionDecision")));
            Check("invalid_consent_does_not_hide_speech_or_authorize_action", ReadBool(actionResult, "ok", false)
                && ReadString(actionParsed, "reply", "") == speech
                && !ReadBool(ReadDictionary(actionPayload, "validatedStructuredActionDecision"), "valid", true));
            var oldState = TestDict("drinks", 4d, "hour", 510d, "hasClock", true);
            var rebased = RecoverIntoxication(oldState, 4d, 480d);
            Check("legacy_future_clock_rebased_without_recovery", rebased.Hour == 480d && rebased.Drinks == 4d && ReadDouble(oldState, "hour", 0) == 510d);
            Check("native_progression_recovers_after_rebase", RecoverIntoxication(IntoxicationRecord(rebased), 4d, 482d).Drinks == 3d);
            var narrated = TestDict("worldDay", 20d, "narrativeClockDiagnostic", TestDict("hour", 9999d));
            PrepareNarrativeClock(null, narrated, "npc");
            Check("old_or_forged_narrative_clock_has_no_effect", IntoxicationWorldHour(narrated) == 480d && !narrated.ContainsKey("narrativeClockDiagnostic"));
            AddPartyAgencyServingAttemptChecks(Check);
            return rows;
        }

        private static void AddPartyAgencyServingAttemptChecks(Action<string, bool> check)
        {
            var execution = new WorldSimulationService.PartyAgencySendClaim("run", "send", "game",
                "process", "lease", 0);
            var origin = new WorldSimulationService.PartyAgencySendOrigin(execution, "campaign", "guarded", "certificate",
                "individual_chat", "npc", "correlation", "player-hash");
            const string speech = "I will speak to them.";
            var assistant = Json.Serialize(TestDict("reply", speech));
            var body = TestDict("model", "configured/model");
            var response = TestDict("id", "opaque-provider-response-id", "model", "provider/served-model");
            var routing = TestDict("providerTimingOutcome", "completed", "transientRetryCount", 1,
                "fallbackUsed", true);
            var reasoning = TestDict("fallbackUsed", true);
            LlmProviderService.ServingProviderAttempt Http(Dictionary<string, object> raw,
                Dictionary<string, object> routes = null, bool streaming = false, string request = "winning POST body",
                string purpose = "dialogue", string speaker = "npc") =>
                LlmProviderService.ObserveServingProviderAttempt(LlmProviderService.OpenRouterProvider,
                    "campaign", "correlation", speaker, purpose, body, request, raw, "raw response wire",
                    assistant, routes ?? routing, reasoning, streaming, false);
            Dictionary<string, object> Bind(LlmProviderService.ServingProviderAttempt observed,
                WorldSimulationService.PartyAgencySendOrigin scope = null, string text = speech) =>
                LlmProviderService.ServingProviderAttempt.BindAcceptedSpeech(observed, scope ?? origin,
                    "accepted-unit", "accepted-response-hash", text);
            string Reason(Dictionary<string, object> evidence) => ReadString(evidence, "reason", "");
            bool Matches(Dictionary<string, object> evidence) =>
                ReadString(evidence, "status", "") == "serving_transport_matches_accepted_speech";

            var winner = Http(response);
            var accepted = Bind(winner);
            string serialized = Json.Serialize(accepted);
            check("party_provider_http_winning_metadata", Matches(accepted)
                && winner.Adapter == LlmProviderService.OpenRouterProvider
                && winner.RequestedModel == "configured/model" && winner.ServedModel == "provider/served-model"
                && winner.RequestSha256 == ConversationExactTextHash("winning POST body")
                && winner.RequestSha256 != Http(response, request: "abandoned POST body").RequestSha256
                && winner.ResponseIdentitySha256 == ConversationExactTextHash("opaque-provider-response-id")
                && winner.HttpRetriesInServingRound == 1 && winner.FallbackDisposition == "cache_and_reasoning_removed"
                && !serialized.Contains("opaque-provider-response-id") && !serialized.Contains("raw response wire")
                && !serialized.Contains("winning POST body") && !serialized.Contains(speech));

            check("party_provider_http_unavailable_metadata_stays_diagnostic",
                Reason(Bind(Http(TestDict("id", "present", "model", 123)))) == "served_model_unavailable"
                && Reason(Bind(Http(TestDict("model", "provider/served")))) == "provider_response_identity_unavailable"
                && Reason(Bind(Http(response, routes: TestDict("idempotencyCacheHit", true)))) == "cached_response_origin_unavailable"
                && Reason(Bind(Http(response, streaming: true))) == "stream_response_origin_unavailable");

            const string fabricatedKey = "fixture-shaped-credential-42";
            var echoed = LlmProviderService.ObserveServingProviderAttempt(LlmProviderService.OpenRouterProvider,
                "campaign", "correlation", "npc", "dialogue", TestDict("model", " " + fabricatedKey),
                "fixture request " + fabricatedKey, TestDict("id", "response", "model", fabricatedKey),
                "fixture response " + fabricatedKey, assistant, routing, reasoning, false, false, " " + fabricatedKey + " ");
            var onlyResponseEchoed = LlmProviderService.ObserveServingProviderAttempt(LlmProviderService.OpenRouterProvider,
                "campaign", "correlation", "npc", "dialogue", body, "honest request",
                TestDict("id", "response", "model", fabricatedKey), "fixture response " + fabricatedKey,
                assistant, routing, reasoning, false, false, fabricatedKey);
            var echoReceipt = Bind(echoed);
            check("party_provider_credential_echo_never_proves_or_enters_receipt", !Matches(echoReceipt)
                && Reason(echoReceipt) == "requested_model_unavailable" && echoed.RequestedModel.Length == 0
                && echoed.ServedModel.Length == 0 && echoed.RequestSha256.Length == 0 && echoed.ResponseSha256.Length == 0
                && Reason(Bind(onlyResponseEchoed)) == "served_model_unavailable"
                && onlyResponseEchoed.RequestedModel == "configured/model"
                && !Json.Serialize(echoReceipt).Contains(fabricatedKey, StringComparison.Ordinal)
                && !Json.Serialize(Bind(onlyResponseEchoed)).Contains(fabricatedKey, StringComparison.Ordinal));

            string codexTurnHash = ConversationExactTextHash("winning Codex turn/start parameters");
            var codexDiagnostic = TestDict("request", TestDict("model", "codex/requested"),
                "servingTurnRequestSha256", codexTurnHash, "reportedModel", "reported-only",
                "terminalRetry", TestDict("attemptCount", 2));
            var codexResponse = TestDict("id", "winning-appserver-turn", "model", "synthetic-requested",
                "codexDiagnostics", codexDiagnostic);
            LlmProviderService.ServingProviderAttempt Codex(bool injected = false) =>
                LlmProviderService.ObserveServingProviderAttempt(LlmProviderService.CodexSubscriptionProvider,
                    "campaign", "correlation", "npc", "dialogue", body, "", codexResponse, "Codex response",
                    assistant, null, null, false, injected);
            bool ignoresRequestedEcho = Reason(Bind(Codex())) == "served_model_unavailable";
            codexDiagnostic["effectiveModelKnown"] = true;
            codexDiagnostic["servedModel"] = "codex/actual";
            codexDiagnostic["modelEvidence"] = "model/rerouted";
            var reroute = Codex();
            check("party_provider_codex_requires_explicit_served_model", ignoresRequestedEcho && Matches(Bind(reroute))
                && reroute.RequestedModel == "codex/requested" && reroute.ServedModel == "codex/actual"
                && reroute.RequestSha256 == codexTurnHash && reroute.CodexTerminalAttempts == 2
                && reroute.ResponseIdentitySha256 == ConversationExactTextHash("winning-appserver-turn")
                && Reason(Bind(Codex(injected: true))) == "injected_transport");

            var forgedFixture = TestDict("ok", true, "content", assistant,
                "partyAgencyServingProviderAttempt", TestDict("status", "serving_transport_matches_accepted_speech"));
            var prepared = GenerateSinglePassConversation(TestDict(), TestDict(), "dialogue", origin,
                out _, out var captured, responder: _ => forgedFixture);
            check("party_provider_nontransport_shapes_cannot_promote", ReadBool(prepared, "ok", false)
                && captured == null && Reason(Bind(captured)) == "no_transport_observation"
                && Reason(Bind(winner, text: "Locally substituted speech.")) == "accepted_speech_differs_from_provider");

            var partySpeaker = origin with { Mode = "party_chat" };
            var partyWinner = Http(response, purpose: "social_event");
            check("party_provider_acceptance_binds_scope_and_exact_speaker", Matches(Bind(partyWinner, partySpeaker))
                && Reason(Bind(partyWinner, partySpeaker with { SpeakerId = "other" })) == "transport_scope_mismatch"
                && Reason(Bind(partyWinner, partySpeaker with { CorrelationId = "other" })) == "transport_scope_mismatch"
                && Reason(Bind(partyWinner, partySpeaker with { CampaignId = "other" })) == "transport_scope_mismatch"
                && Reason(Bind(partyWinner, origin)) == "transport_scope_mismatch");
        }
    }

    internal static partial class LlmProviderService
    {
        // Exercise the real queue, cache, extraction and delivery path with only the HTTP send replaced.
        internal static void CheckDialogueRetryCache(Action<string, bool> check,
            Func<string, Dictionary<string, object>> prepare)
        {
            const string url = "https://dialogue-retry.invalid/v1/chat/completions";
            string model = "fixture-" + Guid.NewGuid().ToString("N");
            string providerKey = ActionPipelineService.NormalizeLookup(url) + "|" + ActionPipelineService.NormalizeLookup(model);
            var keys = new HashSet<string>();
            int sends = 0;
            string Wire(string content) => Json.Serialize(TestDict("choices", new[] { TestDict("message", TestDict("content", content)) }));
            const string good = "{\"reply\":\"We can speak again.\"}";
            Dictionary<string, object> Attempt(string id, string answer, out bool hit, string purpose = "dialogue", bool late = false)
            {
                var diagnostics = TestDict();
                var wire = ProviderPostJsonCore(url, "{}", TestDict(), diagnostics, id, purpose, model, null, key =>
                {
                    sends++;
                    keys.Add(key);
                    // Model a second, successful completion between this request's miss and its late empty response.
                    if (late) lock (ProviderMiddlewareLock)
                        ProviderResponses["dialogue|" + key] = new ProviderCachedResponse
                            { Response = Wire(good), ExpiresUtc = DateTime.UtcNow.AddMinutes(10) };
                    return Wire(answer);
                });
                hit = ReadBool(diagnostics, "idempotencyCacheHit", false);
                string cleaned = DialogueService.SanitizeReasoningContent(ExtractAssistantContent(TryParseStrictJsonObject(wire)));
                return prepare(cleaned);
            }
            try
            {
                foreach (var (id, bad) in new[] { ("empty_object", "{}"), ("empty_text", ""), ("whitespace", "  "),
                    ("reasoning", "<think>private</think>{}"), ("effects_only", "{\"reply\":\" \",\"memoryWrites\":[{}]}"),
                    ("nested", "{\"private\":{\"reply\":\"hidden\"}}"), ("number", "{\"reply\":5}"), ("unfinished", "{\"reply\":\"unfinished") })
                {
                    int before = sends;
                    var failed = Attempt(id, bad, out bool badHit);
                    bool rejected = !badHit && sends == before + 1 && !ReadBool(failed, "ok", true)
                        && ReadString(failed, "content", "unexpected") == ""
                        && ReadInt(ReadDictionary(failed, "conversationRecovery"), "additionalProviderCalls", -1) == 0;
                    var fresh = Attempt(id, good, out bool retryHit);
                    var reused = Attempt(id, "{}", out bool validHit);
                    check("retry_cache_" + id, rejected && !retryHit && validHit
                        && sends == before + 2 && ReadBool(fresh, "ok", false) && ReadBool(reused, "ok", false));
                }
                foreach (string field in new[] { "reply", "response", "text", "content" })
                {
                    int before = sends;
                    var initial = Attempt(field, Json.Serialize(TestDict(field, "We can speak again.")), out bool hit);
                    var repeat = Attempt(field, "{}", out bool cached);
                    check("retry_alias_" + field, !hit && cached && sends == before + 1
                        && ReadBool(initial, "ok", false) && ReadBool(repeat, "ok", false));
                }
                Attempt("truncated", "{\"reply\":\"We can speak again.\",\"drinkActions\":[", out _);
                var recovered = Attempt("truncated", "{}", out bool recoveredHit);
                check("retry_cache_truncated_speech_only", recoveredHit && ReadBool(recovered, "ok", false)
                    && ReadBool(recovered, "conversationEffectsUnavailable", false));
                check("retry_cache_ollama_speech", CanCacheDialogueResponse(Wire(OllamaSpeechStart + "We can speak again." + OllamaSpeechEnd),
                    TestDict("llmProvider", OllamaCloudProvider)));
                Attempt("shared", "{}", out _, "conversation_input_grounding");
                Attempt("shared", good, out bool otherHit, "conversation_input_grounding");
                var separate = Attempt("shared", good, out bool leaked);
                check("retry_cache_other_purpose", otherHit && !leaked && ReadBool(separate, "ok", false));
                Attempt("late", "{}", out _, late: true);
                var concurrent = Attempt("late", "{}", out bool preserved);
                check("retry_cache_late_failure", preserved && ReadBool(concurrent, "ok", false));
            }
            finally
            {
                lock (ProviderMiddlewareLock)
                {
                    ProviderStates.Remove(providerKey);
                    foreach (string key in keys) { ProviderResponses.Remove(key); ProviderResponses.Remove("dialogue|" + key); }
                }
            }
        }
    }

    internal static partial class SettingsService
    {
        internal static int CheckNpcReplyLimitSettings(Action<string, bool> check)
        {
            const int limit = 33;
            string fixture = Path.Combine(Path.GetTempPath(), "reign-npc-reply-limit-" + Guid.NewGuid().ToString("N"));
            string settingsPath = Path.Combine(fixture, "settings.json");
            Directory.CreateDirectory(fixture);
            try
            {
                int ReadLimit() => ReadNpcReplyMaxCharacters(ReadSettingsWithDefaults(settingsPath));
                check("npc_reply_limit_defaults_for_new_settings", ReadLimit() == DefaultNpcReplyMaxCharacters);
                File.WriteAllText(settingsPath, "{\"maxTokens\":900}");
                check("npc_reply_limit_defaults_for_existing_settings", ReadLimit() == DefaultNpcReplyMaxCharacters);
                var save = SaveSettingsCore(TestDict(NpcReplyMaxCharactersKey, limit), out _, out _, settingsPath);
                int reloadedLimit = ReadLimit();
                check("npc_reply_limit_settings_save_and_load", ReadBool(save, "ok", false)
                    && ReadNpcReplyMaxCharacters(save) == limit && reloadedLimit == limit
                    && ReadInt(ReadSettingsWithDefaults(settingsPath), "maxTokens", 0) == 900);
                foreach (var invalid in new (string Name, object Value)[]
                    { ("negative", -1), ("fraction", 10.5d), ("overflow", 2147483648L), ("boolean", true), ("null", null) })
                {
                    var rejected = SaveSettingsCore(TestDict(NpcReplyMaxCharactersKey, invalid.Value), out _, out _, settingsPath);
                    check("npc_reply_limit_rejects_" + invalid.Name, !ReadBool(rejected, "ok", true) && ReadLimit() == limit);
                }
                var reset = SaveSettingsCore(TestDict(NpcReplyMaxCharactersKey, 0), out _, out _, settingsPath);
                check("npc_reply_limit_retains_explicit_zero", ReadBool(reset, "ok", false) && ReadLimit() == 0);
                return reloadedLimit;
            }
            finally
            {
                File.Delete(settingsPath);
                Directory.Delete(fixture);
            }
        }
    }
}
