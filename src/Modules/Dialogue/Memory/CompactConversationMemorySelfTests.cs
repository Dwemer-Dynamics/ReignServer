using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        // No payload or setting can request this isolated, provider-free control.
        private static readonly System.Threading.AsyncLocal<bool> CompareUnrankedHistory = new();

        private static void RunCompactWriterChecks(Action<string, bool, object> check)
        {
            if (!IsIsolatedMemoryValidation) throw new InvalidOperationException("Compact writer tests require isolated storage.");
            RunConversationCapacitySelfTests(check);
            const string model = "synthetic-writer", endpoint = "https://example.invalid/chat";
            var settings = TestDict("llmProvider", "openai_compatible", "dialogueModel", model, "eventsModel", model,
                "enableSemanticMemory", false, "enableMinime", false, "memorySelectionMode", "off",
                "useMemoryLlmForConsolidation", false, "memoryPrecisionMode", "precision");
            var messages = new List<Dictionary<string, object>> { TestDict("role", "user", "content", "The full current question.") };
            var body = TestDict("messages", messages, "max_tokens", 2400, "model", model);
            var probe = TestDict("requestType", "correspondence");
            var unknown = BuildContinuityProviderPreflight(settings, probe, body, endpoint, model);
            var certificate = TestDict("endpoint", endpoint, "model", model, "contextTokens", 12288, "maxOutputTokens", 4096,
                "source", "offline fixture", "validUntilUtc", DateTimeOffset.UtcNow.AddHours(2).ToString("o"));
            settings["verifiedConversationContextWindows"] = TestDict(ReadString(unknown, "routeKey", ""), certificate);
            var small = BuildContinuityProviderPreflight(settings, probe, body, endpoint, model);
            check("compact_lower_window_and_unverified_fallback", ReadInt(small, "inputAllowance", -1) == 12288 - 2400 - WriterMargin
                && ReadInt(unknown, "inputAllowance", 0) == 48000 && ConversationProviderPreflightAllowsDispatch(small), small);
            body["tools"] = new string('x', 36000);
            foreach (string route in new[] { "dialogue", "social_event", "party_chat", "npc_approach", "party_banter", "correspondence", "dialogue_integrity_repair" })
            {
                var p = TestDict("requestType", route);
                string original = Json.Serialize(body);
                var result = BuildContinuityProviderPreflight(settings, p, body, endpoint, model);
                check("compact_late_tools_" + route, NeedsContinuityProviderPreflight(settings, p, route, false)
                    && !ConversationProviderPreflightAllowsDispatch(result) && original == Json.Serialize(body), result);
            }
            body.Remove("tools");
            body["max_tokens"] = 6000;
            check("compact_lower_output_cap", !ConversationProviderPreflightAllowsDispatch(
                BuildContinuityProviderPreflight(settings, probe, body, endpoint, model)), null);
            settings.Remove("verifiedConversationContextWindows");
            var input = TestDict("requestType", "dialogue", "maxTokens", 16000, "promptEnvelope", TestDict("continuityPreflight", TestDict()));
            var shortRequest = LlmProviderService.BuildChatRequestBody(settings, input, messages, model);
            check("compact_short_writer_keeps_allowance", ReadInt(shortRequest, "max_tokens", 0) == 16000, null);
            var ploofySettings = TestDict("llmProvider", LlmProviderService.PloofyProvider, "dialogueModel", "swift");
            var ploofyShort = LlmProviderService.BuildChatRequestBody(ploofySettings, input, messages, "swift");
            check("compact_ploofy_short_keeps_allowance", ploofyShort.Count == 4 && ReadInt(ploofyShort, "max_tokens", 0) == 16000, null);
            messages[0]["content"] = string.Concat(Enumerable.Repeat(" day", 47000));
            var large = LlmProviderService.BuildChatRequestBody(settings, input, messages, model);
            var bounded = BuildContinuityProviderPreflight(settings, input, large, endpoint, model);
            check("compact_adaptive_output_and_overhead", ReadInt(large, "max_tokens", 0) == 8192
                && ReadBool(bounded, "outputReserveAdjusted", false) && ConversationProviderPreflightAllowsDispatch(bounded)
                && ReadLong(bounded, "estimatedTotalWithReserve", long.MaxValue) <= WriterWindow, bounded);
            var ploofyLarge = LlmProviderService.BuildChatRequestBody(ploofySettings, input, messages, "swift");
            var ploofyBounded = BuildContinuityProviderPreflight(ploofySettings, input, ploofyLarge, LlmProviderService.PloofyChatUrl, "swift");
            check("compact_ploofy_adapts_before_serialization", ploofyLarge.Count == 4 && ReadInt(ploofyLarge, "max_tokens", 0) == 8192
                && ReadInt(ploofyBounded, "inputAllowance", 0) == 48000 && ReadBool(ploofyBounded, "outputReserveAdjusted", false)
                && ConversationProviderPreflightAllowsDispatch(ploofyBounded)
                && ReadLong(ploofyBounded, "estimatedTotalWithReserve", long.MaxValue) <= WriterWindow, ploofyBounded);
            var limited = new Dictionary<string, object>(input) { ["extra"] = TestDict("max_tokens", 1024) };
            var ploofyLimited = LlmProviderService.BuildChatRequestBody(ploofySettings, limited, messages, "swift");
            check("compact_ploofy_operator_ceiling", ReadInt(ploofyLimited, "max_tokens", 0) == 1024, null);
            messages[0]["content"] = new string('\u754c', 24000);
            check("compact_unicode_protected_overflow", !ConversationProviderPreflightAllowsDispatch(
                BuildContinuityProviderPreflight(settings, input, large, endpoint, model)), null);
            check("compact_nonwriter_unchanged", !NeedsContinuityProviderPreflight(settings, TestDict(), "character_generation", false), null);

            var claim = TestDict("text", "The recipient never answered the dispatch.", "sourceEvidence",
                TestDict("speakerId", "npc", "turnId", "witness", "quote", "I sent it yesterday.", "evidenceType", "spoken_statement"));
            AttachConversationWriteEvidence(new[] { claim }, new List<Dictionary<string, object>> {
                TestDict("speakerId", "npc", "turnId", "witness", "text", "I sent it yesterday.") }, "npc", "event", true);
            check("compact_sender_cannot_certify_recipient", ReadString(claim, "status", "") == "audit_only"
                && !ReadBool(ReadDictionary(claim, "semanticAdmission"), "nativeFactVerified", true), null);

            string campaign = "compact_writer_" + Guid.NewGuid().ToString("N");
            var previous = LlmProviderService.CodexPerformanceSettings.Value;
            try
            {
                LlmProviderService.CodexPerformanceSettings.Value = settings;
                const string terms = "Only after the third bell, never before. The eastern crossing is closed.";
                const string answer = "At the glassworks I accepted the ivory spindle on those conditions.";
                const string later = "I returned the ivory spindle at the glassworks after the third bell.";
                const string condition = "Keep the blue thread until the crocuses bloom.";
                const string other = "The amber tile belongs to the dyer, not the potter.";
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    DialogueSelfTestStore.InsertConversationSessions21(connection, TestDict("id", "archive", "campaign", campaign, "ts", 20));
                    void Turn(int order, string role, string exchange, string text, int day = 6,
                        string audience = "[\"npc\",\"player\"]", string timeline = "recall_main") =>
                        DialogueSelfTestStore.InsertConversationTurns4(connection, TestDict("id", "compact_" + order, "session", "archive",
                            "order", order, "exchange", exchange, "role", role, "speaker", role == "player" ? "player" : "npc",
                            "text", text, "day", day, "ts", order + 1, "audience", audience, "payload", Json.Serialize(TestDict("timelineId", timeline))));
                    Turn(0, "player", "terms", terms);
                    Turn(1, "npc", "terms", answer);
                    Turn(2, "player", "outcome", "Was the glassworks errand finished?");
                    Turn(3, "npc", "outcome", later, 7);
                    Turn(4, "player", "tile", other, 8);
                    Turn(5, "npc", "tile", "The kiln mark settles it.", 8);
                    Turn(6, "player", "hidden", "Glassworks ivory spindle SECRET-WHISPER.", 9, "[\"stranger\"]");
                    Turn(7, "player", "future", "Glassworks ivory spindle FUTURE-WORD.", 60);
                    Turn(8, "player", "other", "Glassworks ivory spindle OTHER-BRANCH.", 5, timeline: "other");
                    Turn(10, "player", "scene", "The wind died by the alabaster fountain.", 10);
                    Turn(11, "npc", "scene", "I can hear the larks now.", 10);
                    Turn(12, "player", "instruction", condition, 10);
                    Turn(13, "npc", "instruction", "I shall wait until then.", 10);
                    for (int i = 14; i < 132; i++)
                        Turn(i, i % 2 == 0 ? "player" : "npc", "road_" + i / 2,
                            i % 2 == 0 ? "The workshop bell rings across the valley. The west road is clear."
                            : string.Concat(Enumerable.Repeat("The road passes the workshop. Rain is gathering over the old stones. ", i < 102 ? 155 : 17)), 12);
                    IndexMemoryRecallFixtureSources(campaign, connection, settings);
                }
                foreach (var scenario in new[] {
                    (Route: "in_person", Question: "After we left the workshop road, what conditions did I set on the glassworks spindle and what happened later?", Expected: new[] { terms, answer, later }),
                    (Route: "scene", Question: "What did I tell you by the alabaster fountain?", Expected: new[] { condition, "I shall wait until then." }),
                    (Route: "party_chat", Question: "Who owns the amber tile with the kiln mark?", Expected: new[] { other }),
                    (Route: "social_event", Question: "Which crossing was closed when you accepted the ivory spindle?", Expected: new[] { terms, answer }),
                    (Route: "correspondence", Question: "When did you return the spindle to the glassworks?", Expected: new[] { later }) })
                {
                    string mode = scenario.Route == "scene" ? "in_person" : scenario.Route, question = scenario.Question;
                    bool group = mode is "party_chat" or "social_event";
                    Dictionary<string, object> Prepare(bool unranked)
                    {
                        CompareUnrankedHistory.Value = unranked;
                        try
                        {
                            return PrepareRequest();
                        }
                        finally { CompareUnrankedHistory.Value = false; }
                    }
                    Dictionary<string, object> PrepareRequest()
                    {
                        var p = PromptParityPayload(mode, false);
                        p["officialMemoryFirewall"] = false;
                        p["timelineId"] = "recall_main";
                        p["worldDay"] = 30d;
                        p["playerHeroStringId"] = "player";
                        p["heroStringId"] = "npc";
                        p["conversationSessionId"] = "today";
                        p["mode"] = mode;
                        p["playerText"] = question;
                        var profile = PromptParityProfile();
                        profile["heroStringId"] = "npc";
                        var lines = new List<Dictionary<string, object>>();
                        if (group) lines.Add(TestDict("turnId", "today_other", "speakerHeroStringId", "visitor", "speaker", "Visitor",
                            "role", "npc", "text", "The shutters are open."));
                        PromptEnvelope envelope;
                        if (mode == "correspondence")
                        {
                            p["interactionMode"] = "correspondence";
                            p["deferContinuityAllocation"] = true;
                            var packet = BuildNpcMemoryPacket(campaign, "npc", "player", "", question, 1200, p, settings);
                            p["memoryPrecisionEvidence"] = ReadDictionary(packet, "precisionEvidence");
                            envelope = BuildCorrespondencePromptEnvelope(campaign, "npc", "Sera", "player", "Traveler", 30, question,
                                profile, PromptParityCharacteristics(), TestDict(), ReadString(packet, "memoryPacket", ""), p);
                        }
                        else envelope = group
                            ? BuildEventPromptEnvelope(campaign, "market", "npc", "Sera", "Traveler", "Traveler", question, "At the market.", p,
                                profile, PromptParityCharacteristics(), TestDict(), TestDict(), TestDict(), lines, new(), new(), new(), PromptParityIdentity())
                            : BuildDialoguePromptEnvelope(campaign, "npc", "Sera", "Traveler", "Traveler", question, "At the market.", profile,
                                PromptParityCharacteristics(), TestDict(), TestDict(), TestDict(), lines, new(), new(), new(), PromptParityIdentity(), p);
                        var request = mode == "correspondence" ? TestDict("requestType", mode, "maxTokens", 2400, "messages", envelope.Messages,
                            "promptEnvelope", envelope.Diagnostics, "temperature", 0.65d, "promptCacheEligible", true,
                            "response_format", TestDict("type", "json_object")) : BuildConversationGenerationRequest(settings, envelope, campaign, "", "npc", question, group, "market");
                        request["model"] = model;
                        request["hero"] = profile;
                        request["campaignId"] = campaign;
                        request["heroStringId"] = "npc";
                        return CaptureMemoryReplayProviderRequest(request, settings);
                    }
                    Dictionary<string, object> Selection(Dictionary<string, object> prepared) =>
                        ReadDictionary(ReadDictionary(ReadDictionary(ReadDictionary(prepared, "promptEnvelope"), "continuityPreflight"),
                            "memoryPrecisionEvidence"), "historySelection");
                    Dictionary<string, object> Policy(Dictionary<string, object> captured) =>
                        ReadDictionary(ReadDictionary(captured, "providerPreflight"), "continuity");
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    var control = Prepare(true);
                    long controlMs = timer.ElapsedMilliseconds;
                    timer.Restart();
                    var controlWire = ReadDictionary(control, "providerWireCapture");
                    var compact = Prepare(false);
                    timer.Stop();
                    var capture = ReadDictionary(compact, "providerWireCapture");
                    var policy = Policy(capture);
                    var history = Selection(compact);
                    var wire = ReadString(capture, "requestJson", "");
                    string delivered = string.Join("\n", ReadDictionaryList(TryParseJsonObject(wire), "messages").Select(m => ReadString(m, "content", "")));
                    var missing = scenario.Expected.Where(t => !delivered.Contains(t, StringComparison.Ordinal)).ToArray();
                    int before = ReadInt(Selection(control), "packetEstimatedTokens", 0), after = ReadInt(history, "packetEstimatedTokens", 0);
                    int priorInput = ReadInt(Policy(controlWire), "inputTokenEstimate", 0), finalInput = ReadInt(policy, "inputTokenEstimate", 0);
                    var metrics = TestDict("route", scenario.Route, "requestCharacters", wire.Length, "missingCount", missing.Length,
                        "priorMs", controlMs, "selectedMs", timer.ElapsedMilliseconds,
                        "currentQuestion", delivered.Contains(question), "groupLine", delivered.Contains("The shutters are open."),
                        "priorInput", priorInput, "priorCharacters", ReadString(controlWire, "requestJson", "").Length,
                        "inputEstimate", finalInput, "output", ReadInt(policy, "outputReserve", 0),
                        "priorPacketEstimate", before, "packetEstimate", after, "selected", ReadInt(history, "retainedCandidates", ReadInt(history, "eligibleRecords", 0)),
                        "eligible", ReadInt(history, "eligibleRecords", 0), "status", ReadString(capture, "status", ""),
                        "missingSourceCount", ReadStringList(policy, "missingSourceIds").Count);
                    Console.Error.WriteLine("Isolated writer comparison " + Json.Serialize(metrics));
                    check("compact_production_" + scenario.Route, missing.Length == 0 && delivered.Contains(question)
                        && (scenario.Route != "in_person" || before > after && after > 0 && priorInput > finalInput && ReadBool(history, "compacted", false))
                        && (!group || delivered.Contains("The shutters are open."))
                        && !new[] { "SECRET-WHISPER", "FUTURE-WORD", "OTHER-BRANCH" }.Any(delivered.Contains)
                        && ReadString(capture, "status", "") == "captured" && ReadInt(capture, "providerCalls", -1) == 0
                        && ReadLong(policy, "estimatedTotalWithReserve", long.MaxValue) <= WriterWindow,
                        metrics);
                }
            }
            finally
            {
                LlmProviderService.CodexPerformanceSettings.Value = previous;
                ReignPostgreSqlStorage.DropCampaign(campaign);
                PersistenceService.TryDeleteDirectory(PersistenceService.StrictCampaignDirectory(campaign));
            }
        }
    }
}
