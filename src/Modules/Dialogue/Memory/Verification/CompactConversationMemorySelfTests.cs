using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        // No payload or setting can request this isolated, provider-free control.
        private static readonly System.Threading.AsyncLocal<bool> CompareUnrankedHistory = new();

        private static void RunLateWriterSelectionChecks(Action<string, bool, object> check)
        {
            const string model = "z-ai/glm-5.3";
            var settings = TestDict("llmProvider", LlmProviderService.NanoGptProvider, "dialogueModel", model,
                "conversationInputTokenLimit", 120000, "reasoningMode", "off");
            var catalog = new ConversationCapacityCatalog(() => Json.Serialize(TestDict("data", new[] {
                TestDict("id", model, "context_length", 1048576, "max_output_tokens", 131072) })), () => DateTimeOffset.UtcNow);
            var request = TestDict("requestType", "dialogue", "maxTokens", 16000, "continuityOutputReserve", 16000);
            var policy = ResolveConversationPromptCapacity(request, "dialogue", settings, catalog);
            string Tokens(int n) => string.Concat(Enumerable.Repeat(" day", Math.Max(0, n)));
            string Record(int i, int n) => RenderContinuityRecord("memory_" + i, "reported_exchange", "npc", "local",
                5, 100, i < 52, "Payment depends on inspection " + i + Tokens(n), i);
            var blocks = Enumerable.Range(0, 65).Select(i => Record(i, i < 52 ? 0 : 255)).ToList();
            var reference = TestDict("role", "user", "content", string.Join("\n\n", blocks.Take(52)));
            var rules = TestDict("role", "system", "content", "");
            var messages = new List<Dictionary<string, object>> { rules, reference, TestDict("role", "user", "content", "Which terms?") };
            int Core() => WriterRequestEstimate(TestDict("messages", messages));
            rules["content"] = Tokens(56406 - Core());
            int floor = Core();
            reference["content"] = string.Join("\n\n", blocks);
            blocks[64] = Record(64, 255 + 60704 - Core());
            string context = string.Join("\n\n", blocks);
            reference["content"] = context;
            int allocated = Core();
            rules["content"] = (string)rules["content"] + Tokens(3700);
            int assembled = Core();
            var evidence = TestDict("mode", "precision", "records", blocks.Select((text, i) => TestDict("required", i < 52,
                "alias", "m" + i, "textHash", PromptHash(text), "rendered", text)).ToList());
            request["memoryPrecisionEvidence"] = evidence;
            request["promptEnvelope"] = TestDict("continuityPreflight", TestDict("memoryPrecisionEvidence", evidence));
            var body = LlmProviderService.BuildChatRequestBody(settings, request, messages, model);
            body["tools"] = "";
            body["tools"] = new string('t', 3 * Math.Max(0, 64558 - WriterRequestEstimate(body)));
            Dictionary<string, object> Inspect() => BuildContinuityProviderPreflight(settings, request, body,
                PortraitsService.NanoGptChatCompletionsUrl, model, catalog);
            var original = Inspect();
            var selected = new PromptLiveTurnBudgetResult { ContextPullText = context };
            var wireReference = ReadDictionaryList(body, "messages")[1];
            TrimOptionalWriterRecords(wireReference, selected, evidence, WriterInputGoal, WriterRequestEstimate(body), text => text);
            var final = Inspect();
            string retained = ReadString(wireReference, "content", "");
            check("writer_late_adapter_64558_whole_optional_only", floor == 56406 && allocated == 60704 && allocated + 3264 == 63968
                && assembled == 64404 && ReadInt(original, "inputTokenEstimate", 0) == 64558 && ConversationProviderPreflightAllowsDispatch(original)
                && ConversationProviderPreflightAllowsDispatch(final) && ReadInt(final, "inputTokenEstimate", 99999) <= WriterInputGoal
                && ReadInt(final, "inputTokenEstimate", 0) == ReadInt(selected.Diagnostics, "lateFinalEstimate", -1)
                && ReadInt(final, "outputReserve", 0) == 16000 && blocks.Take(53).All(b => retained.Contains(b))
                && !retained.Contains("memory_64") && ReadString(messages.Last(), "content", "") == "Which terms?",
                TestDict("floor", floor, "allocated", allocated, "assembled", assembled, "before", original, "after", final));
            wireReference["content"] = retained.Replace(blocks[0], "");
            check("writer_late_required_content_loss_refused", !ConversationProviderPreflightAllowsDispatch(Inspect()), null);
            reference["content"] = context;
            selected = new PromptLiveTurnBudgetResult { ContextPullText = context };
            FitLateWriterContext(messages, 1, selected, request, policy, "dialogue", settings, text => text);
            check("writer_late_real_adapter_preview", ReadBool(selected.Diagnostics, "lateTargetMet", false)
                && ReadInt(selected.Diagnostics, "lateOmittedRecords", 0) > 0
                && blocks.Take(52).All(b => ReadString(reference, "content", "").Contains(b)), selected.Diagnostics);
        }

        private static void RunWriterInputPressureChecks(Action<string, bool, object> check)
        {
            RunLateWriterSelectionChecks(check);
            const string model = "synthetic-pressure";
            var settings = TestDict("llmProvider", "openai_compatible", "dialogueModel", model,
                "eventsModel", model, "conversationInputTokenLimit", 120000, "recentRawConversationTurns", 36);
            var request = TestDict("requestType", "dialogue", "maxTokens", 16000, "continuityOutputReserve", 16000);
            Dictionary<string, object> Inspect(Dictionary<string, object> body) =>
                BuildContinuityProviderPreflight(settings, request, body, "https://fixture.invalid/chat", model);
            var messages = new List<Dictionary<string, object>> { TestDict("role", "user", "content", "") };
            var boundary = LlmProviderService.BuildChatRequestBody(settings, request, messages, model);
            var user = ReadDictionaryList(boundary, "messages").Last();
            user["content"] = string.Concat(Enumerable.Repeat(" day", 64000 - WriterRequestEstimate(boundary)));
            var exact = Inspect(boundary);
            var policy = ResolveConversationPromptCapacity(request, "dialogue", settings);
            check("writer_input_boundary_separate_output", ReadInt(policy, "inputAllowance", 0) == 120000 && ReadInt(policy, "allocationTarget", 0) == 64000
                && ReadInt(exact, "inputTokenEstimate", 0) == 64000 && ReadInt(exact, "outputReserve", 0) == 16000
                && ReadLong(exact, "estimatedTotalWithReserve", 0) == 82048 && !ReadBool(exact, "capacityVerified", true)
                && ConversationProviderPreflightAllowsDispatch(exact), exact);
            foreach (string route in new[] { "dialogue", "social_event", "party_chat", "npc_approach", "party_banter",
                "correspondence", "generated_wilderness_event", "dialogue_integrity_repair" })
            {
                request["requestType"] = route;
                string previous = ReadString(user, "content", "");
                user["content"] = previous + " day";
                var over = Inspect(boundary);
                check("writer_final_input_plus_one_" + route, ReadInt(over, "inputTokenEstimate", 0) == 64001
                    && ConversationProviderPreflightAllowsDispatch(over) && ReadBool(over, "writerGoalExceeded", false) && ReadInt(boundary, "max_tokens", 0) == 16000, over);
                user["content"] = previous;
            }
            request["requestType"] = "dialogue";
            settings["conversationInputTokenLimit"] = 42000;
            var lower = Inspect(boundary);
            check("writer_operator_limit", ReadInt(lower, "inputAllowance", 0) == 42000 && !ConversationProviderPreflightAllowsDispatch(lower), lower);
            settings["conversationInputTokenLimit"] = 120000;
            var certificate = TestDict("endpoint", "https://fixture.invalid/chat", "model", model, "contextTokens", 65536,
                "maxOutputTokens", 16000, "source", "synthetic", "validUntilUtc", DateTimeOffset.UtcNow.AddHours(1).ToString("o"));
            settings["verifiedConversationContextWindows"] = TestDict(ReadString(exact, "routeKey", ""), certificate);
            var shared = Inspect(boundary);
            check("writer_smaller_shared_window", ReadInt(shared, "inputAllowance", 0) == 65536 - 16000 - 2048
                && !ConversationProviderPreflightAllowsDispatch(shared), shared);
            certificate["contextTokens"] = 18048;
            var empty = Inspect(boundary);
            check("writer_verified_zero_remaining_is_binding", ReadInt(empty, "inputAllowance", -1) == 0
                && ReadBool(empty, "hasHardInputLimit", false) && !ConversationProviderPreflightAllowsDispatch(empty), empty);
            certificate["contextTokens"] = 82048;
            check("writer_shared_window_exact", ConversationProviderPreflightAllowsDispatch(Inspect(boundary)), null);
            certificate["maxOutputTokens"] = 15999;
            check("writer_smaller_output_ceiling", !ConversationProviderPreflightAllowsDispatch(Inspect(boundary)), null);
            settings.Remove("verifiedConversationContextWindows");

            // No original requests were retained. Reconstruct the measured
            // protected floor, record mix and final wire cost without a provider.
            const string prose = "The caravan rested beside the bridge while the western merchants counted the barley. ";
            string Fill(int count) => count <= 0 ? "" : string.Concat(Enumerable.Repeat(prose, count / prose.Length + 1)).Substring(0, count);
            string Tokens(int count) => string.Concat(Enumerable.Repeat(" day", Math.Max(0, count)));
            const string player = "Which goods were promised at the crossing and on what conditions of payment?";
            const string template = "dialogue_live_turn_template.txt";
            const string relationship = "You are a cautious old friend. Keep the payment conditional on inspection.";
            const string scene = "The bridge.";
            const string terms = "Only after inspection, never before the third bell.";
            string campaign = "writer_pressure_" + Guid.NewGuid().ToString("N");
            var context = TestDict("campaignId", campaign, "timelineId", "review_timeline", "worldDay", 5d, "locationId", "town",
                "playerHeroStringId", "player", "conversationSessionId", "review_session", "playerText", player);
            var people = Enumerable.Range(1, 50).Select(i => TestDict("heroStringId", "local_hero_" + i, "name", "Visitor " + i,
                "roomPresence", i < 5 ? "present" : "unknown", "settlementPresence", "present", "prisoner", i == 4,
                "alive", true, "conversationWitness", i < 4)).ToList();
            context["localPresence"] = TestDict("schema", "reign-local-presence-v1", "settlementId", "town", "worldDay", 5d, "people", people);
            string roster = BuildLocalPresenceContinuityPrompt(context, true);
            check("writer_presence_visibility", Enumerable.Range(1, 4).All(i => roster.Contains("[local_hero_" + i + "]"))
                && !roster.Contains("[local_hero_5]") && roster.Contains("prisoner=yes") && roster.Contains("prisoner=no"), null);
            string Prefix(bool compact) => BuildDialogueGlobalPrefix(false, true, new(), structuredActions: true, compactStyle: compact);
            string global = Prefix(false), reduced = Prefix(true);
            string custom = PromptService.LoadPromptTemplate("world_tone.txt") + "\nPreserve the local festival.";
            check("writer_preserve_custom_rules_and_actions", ConversationPromptPolicy.ConversationStyle("world_tone.txt", custom, true) == ScopeConversationTone(custom)
                && global.Length - reduced.Length > 12500 && reduced.Contains(NormalizePromptSegment(StructuredActionFixedPrompt())) && reduced.Contains("126 campaign days")
                && reduced.Contains("relationshipAssessments") && reduced.Contains("structuredActionDecision")
                && reduced.Contains("PRIVATE DECISION POLICY"), null);
            check("writer_short_path_no_compaction", !WriterFramingPressure(template, "priorDialogueText",
                new() { ["playerText"] = player }, scene, "Roles", "Audience", relationship, global, "Profile", policy), null);
            try
            {
                ConversationStartApi(TestDict("campaignId", campaign, "timelineId", "review_timeline", "sessionId", "review_session",
                    "npcId", "npc", "playerId", "player", "worldDay", 5d, "ts", 1L));
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign)) EnsureConversationContinuitySchema(connection);
                foreach (int target in new[] { 69083, 68733 })
                {
                    var records = new List<MemoryEvidence>();
                    int originalCount = target == 69083 ? 62 : 61, turn = 0;
                    for (int i = 0; i < 40; i++)
                    {
                        var record = new MemoryEvidence { SourceId = "cargo_" + i.ToString("D2"), Owner = "npc", Day = 5,
                            Session = "review_session", Kind = i < 36 ? "reported_exchange" : "episode", Required = i < 36, Score = 121 };
                        int count = i < 30 ? 1 : i < 35 ? 5 : i == 35 ? originalCount - turn : 0;
                        int cost = i < 35 ? 620 : i == 35 ? 634 : i == 36 ? 2050 : 210;
                        if (i >= 36) { record.SelectionRank = i - 36; record.SelectionRelevance = 0.9; }
                        int available = 3 * cost - RenderMemoryEvidence(record, "m" + (i + 1)).Length;
                        for (int j = 0; j < count; j++)
                        {
                            string id = "crossing_" + turn++, who = turn % 2 == 0 ? "npc" : "player";
                            string head = "- [Day 5] [source=" + id + " role=" + who + "] " + who + ": " + terms;
                            string line = head + Fill((available - record.Text.Length - 1) / (count - j) - head.Length);
                            record.Text += (j == 0 ? "" : "\n") + line;
                            record.SourceTurns.Add(TestDict("id", id, "hash", PromptHash(line), "speakerId", who, "text", line));
                        }
                        if (count == 0) record.Text = Fill(available);
                        record.SourceHash = PromptHash(record.Text);
                        records.Add(record);
                    }
                    var plan = PlanMemoryQuery("npc", "player", player, context);
                    var packet = SelectPrecisionEvidence(records, 4000, plan.SuppliedSources);
                    string mandatoryMemory = SelectPrecisionEvidence(records.Where(r => r.Required)).Text;
                    context["memoryPrecisionEvidence"] = PrecisionEvidenceAudit(packet, plan, "precision");
                    CaptureRequiredPromptEvidence(context, "selectedContextAndMemory", packet.Text);
                    string Continuity(Func<string, bool> pressure = null) => BuildProtectedConversationContinuity(campaign,
                        "npc", context, TestDict(), packet.Text, structuredMessages: true, framingPressure: pressure);
                    string unchanged = Continuity();
                    string commitments = string.Join("\n", Enumerable.Range(0, 13).Select(i =>
                        RenderContinuityRecord("obligation_" + i, i < 10 ? "active_commitment" : "commitment_source_context",
                            "npc", "review_session", 5, 121, true, terms + Fill(i < 10 ? 470 : 1460))));
                    string role = commitments + "\n" + Fill(75623 - unchanged.Length - commitments.Length - 3);
                    Dictionary<string, string> Values(string memory) => new() { ["playerText"] = player,
                        ["contextPullText"] = memory, ["priorDialogueText"] = "" };
                    string baseline = AssembleConversationLiveTurn(template, Values(mandatoryMemory), scene, role + "\n\n" + unchanged, relationship);
                    string profile = "A cautious merchant";
                    Dictionary<string, object> Wire(PromptEnvelope envelope)
                    {
                        var copy = envelope.Messages.Select(m => new Dictionary<string, object>(m)).ToList();
                        ApplyPrivateReasoningPolicyToMessages(copy);
                        var body = LlmProviderService.BuildChatRequestBody(settings, request, copy, model);
                        ConfigurePromptCacheRouting(settings, request, body, "https://fixture.invalid/chat", model, "dialogue");
                        ConfigureReasoningRouting(settings, request, body, "https://fixture.invalid/chat", model, "dialogue");
                        return body;
                    }
                    PromptEnvelope Control(string suffix) => CreatePromptEnvelope("dialogue", "noble", global, profile, baseline + suffix);
                    int Core(PromptEnvelope e) => WriterRequestEstimate(TestDict("messages", e.Messages));
                    // Calibrate only the synthetic background and late overlay. The compact
                    // run keeps both, even if the allocator restores some optional records.
                    profile += Tokens(target - 2798 - Core(Control("")));
                    int floor = Core(Control(""));
                    string late = Tokens(target - WriterRequestEstimate(Wire(Control(""))));
                    var control = Control(late);
                    int before = WriterRequestEstimate(Wire(control));
                    bool pressure = false;
                    string linked = Continuity(text => pressure = WriterFramingPressure(template, "priorDialogueText",
                        Values(packet.Text), scene, role, text, relationship, global, profile, policy));
                    string prefix = pressure ? reduced : global;
                    var budget = BuildBudgetedConversationLiveTurn(template, "priorDialogueText", Values(packet.Text), scene,
                        role + "\n\n" + linked, relationship, prefix, profile, capacity: policy);
                    var envelope = CreatePromptEnvelope("dialogue", "noble", prefix, profile, budget.LiveTurn + late);
                    FinalizeContinuityPromptBudget(envelope, context, policy);
                    request["promptEnvelope"] = envelope.Diagnostics;
                    var body = Wire(envelope);
                    var final = Inspect(body);
                    int after = ReadInt(final, "inputTokenEstimate", int.MaxValue);
                    var sent = ReadDictionaryList(body, "messages");
                    string delivered = string.Join("\n", sent.Select(m => ReadString(m, "content", "")));
                    var metrics = TestDict("target", target, "before", before, "floor", floor, "adapter", before - Core(control),
                        "after", after, "reply", ReadInt(body, "max_tokens", 0), "roleChars", role.Length + unchanged.Length + 2,
                        "roleSaved", unchanged.Length - linked.Length, "globalChars", global.Length, "globalSaved", global.Length - prefix.Length,
                        "memoryChars", mandatoryMemory.Length, "sources", turn, "selected", packet.Selected.Count,
                        "memoryEstimate", packet.Tokens, "protectedEstimate", packet.ProtectedTokens,
                        "missing", ReadStringList(final, "missingSourceIds").Count, "allTerms", delivered.Contains(NormalizePromptSegment(commitments)),
                        "allTurns", Enumerable.Range(0, turn).All(i => delivered.Contains("[source=crossing_" + i + " role=")),
                        "allPeople", Enumerable.Range(1, 50).All(i => delivered.Contains("[local_hero_" + i + "]")));
                    Console.Error.WriteLine("Isolated Writer pressure " + Json.Serialize(metrics));
                    check("writer_reconstructed_" + target, before == target && floor == target - 2798 && before - Core(control) > 0
                        && pressure && after <= 64000 && packet.Tokens == 25014 && packet.ProtectedTokens == 22334
                        && packet.Selected.Count == 40 && packet.Selected.Count(r => r.Required) == 36 && turn == originalCount
                        && linked.Contains(PublicWitnessSignalContract) && linked.Contains("confidenceOwnerIds") && linked.Contains(NewQuestionContract)
                        && !linked.Contains("question_answer_bundle") && ConversationProviderPreflightAllowsDispatch(final)
                        && ReadInt(body, "max_tokens", 0) == 16000 && delivered.Contains(relationship) && delivered.Contains(player)
                        && delivered.Contains(NormalizePromptSegment(commitments)) && Enumerable.Range(1, 50).All(i => delivered.Contains("[local_hero_" + i + "]"))
                        && Enumerable.Range(0, turn).All(i => delivered.Contains("[source=crossing_" + i + " role=")), metrics);
                    foreach (var m in sent) m["content"] = ReadString(m, "content", "").Replace(terms, "altered speech");
                    body["messages"] = sent;
                    check("writer_late_quote_loss_" + target, !ConversationProviderPreflightAllowsDispatch(Inspect(body)), null);
                }
            }
            finally { ReignPostgreSqlStorage.DropCampaign(campaign); }
        }

        private static void RunCompactWriterChecks(Action<string, bool, object> check)
        {
            if (!IsIsolatedMemoryValidation) throw new InvalidOperationException("Compact writer tests require isolated storage.");
            RunConversationCapacitySelfTests(check);
            RunWriterInputPressureChecks(check);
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
            check("compact_lower_window_and_unknown_capacity", ReadInt(small, "inputAllowance", -1) == 12288 - 2400 - WriterMargin
                && !ReadBool(unknown, "hasHardInputLimit", true) && ConversationProviderPreflightAllowsDispatch(small), small);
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
            messages[0]["content"] = string.Concat(Enumerable.Repeat(" day", 47000));
            var large = LlmProviderService.BuildChatRequestBody(settings, input, messages, model);
            var bounded = BuildContinuityProviderPreflight(settings, input, large, endpoint, model);
            check("compact_unknown_generic_keeps_reply", ReadInt(large, "max_tokens", 0) == 16000
                && !ReadBool(bounded, "outputReserveAdjusted", true) && ConversationProviderPreflightAllowsDispatch(bounded)
                && !ReadBool(bounded, "hasHardInputLimit", true), bounded);
            messages[0]["content"] = new string('\u754c', 24000);
            check("compact_unicode_protected_overflow", ConversationProviderPreflightAllowsDispatch(
                BuildContinuityProviderPreflight(settings, input, large, endpoint, model)), null);
            check("compact_nonwriter_unchanged", !NeedsContinuityProviderPreflight(settings, TestDict(), "character_generation", false), null);

            var claim = TestDict("text", "The recipient never answered the dispatch.", "sourceEvidence",
                TestDict("speakerId", "npc", "turnId", "witness", "quote", "I sent it yesterday.", "evidenceType", "spoken_statement"));
            AttachConversationWriteEvidence(new[] { claim }, new List<Dictionary<string, object>> {
                TestDict("speakerId", "npc", "turnId", "witness", "text", "I sent it yesterday.") }, "npc", "event", true);
            check("compact_sender_cannot_certify_recipient", ReadString(claim, "status", "") == "audit_only"
                && !ReadBool(ReadDictionary(claim, "semanticAdmission"), "nativeFactVerified", true), null);

            var splitModels = TestDict("llmProvider", LlmProviderService.PloofyProvider,
                "dialogueModel", "swift", "eventsModel", "novelist");
            string Prefix(bool group) => BuildDialogueGlobalPrefix(group, false, new(), writerSettings: splitModels);
            check("compact_ploofy_per_route_output", !Prefix(false).Contains("minified JSON")
                && Prefix(true).Contains("minified JSON"), null);
            splitModels["dialogueModel"] = "sage";
            check("compact_ploofy_sage_output", Prefix(false).Contains("minified JSON"), null);
            splitModels["llmProvider"] = "openai_compatible";
            check("compact_other_provider_output", !Prefix(false).Contains("minified JSON"), null);

            // A valid opening field can still be followed by a rejected action payload.
            var pendingTurn = TestDict();
            var signals = new List<string>();
            ConversationPreviews.Add(pendingTurn, signals.Add);
            var preview = CreateSpeechPreview(pendingTurn);
            const string opening = "{\"reply\":\"A promise that must stay private\",";
            const string invalid = "\"drinkActions\":[],\"drinkActions\":[]}";
            preview(opening);
            preview(invalid);
            ConversationPreviews.Remove(pendingTurn);
            var rejected = PrepareSinglePassConversationResponse(TestDict("ok", true, "content", opening + invalid), "dialogue", false);
            check("rejected_reply_only_signals_activity", signals.Count == 1 && signals[0] == "…"
                && !ReadBool(rejected, "ok", false) && CreateSpeechPreview(pendingTurn) == null, null);

            var mixed = PrepareSinglePassConversationResponse(TestDict("ok", true, "content", Json.Serialize(
                TestDict("reply", "Agreed.", "suggestedActions", new[] { TestDict("command", LegacyActionExample),
                    TestDict("command", "keep_this_command") }))), "dialogue", false);
            var commands = ReadDictionaryList(TryParseJsonObject(ReadString(mixed, "content", "")), "suggestedActions");
            check("compact_reject_only_literal_action_example", commands.Count == 1
                && ReadString(commands[0], "command", "") == "keep_this_command", null);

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
                RunReferentWriterChecks(campaign, settings, model, check);
                foreach (var scenario in new[] {
                    (Route: "in_person", Question: "After we left the workshop road, what conditions did I set on the glassworks spindle and what happened later?", Expected: new[] { terms, answer, later }),
                    (Route: "scene", Question: "What did I tell you by the alabaster fountain?", Expected: new[] { condition, "I shall wait until then." }),
                    (Route: "party_chat", Question: "Who owns the amber tile with the kiln mark?", Expected: new[] { other }),
                    (Route: "social_event", Question: "Which crossing was closed when you accepted the ivory spindle?", Expected: new[] { terms, answer }),
                    (Route: "correspondence", Question: "When did you return the spindle to the glassworks?", Expected: new[] { later }),
                    (Route: "first_meeting", Question: "Hello!", Expected: new[] { "ACTION ROUTING BOUNDARY", "CHARACTER FOUNDATION" }),
                    (Route: "everyday", Question: "Good morning!", Expected: new[] { "ACTION ROUTING BOUNDARY", "CHARACTER FOUNDATION", "gossipSignals" }),
                    (Route: "companion", Question: "How are you?", Expected: new[] { "CURRENT CHARACTER STATE", "privacy", "proposalDecisions" }),
                    (Route: "negotiation", Question: "I offer you 500 denars. Will you join my party?", Expected: new[] { "NPC RESOLVE AND NEGOTIATION", "actionGate" }),
                    (Route: "council", Question: "Will you support my council vote for peace?", Expected: new[] { "NOBLE PROMPT", "ACTION GATE RULES" }) })
                foreach (bool usePloofy in new[] { false, true })
                {
                    var writerSettings = usePloofy ? CloneDictionary(settings) : settings;
                    if (usePloofy)
                    {
                        writerSettings["llmProvider"] = LlmProviderService.PloofyProvider;
                        writerSettings["dialogueModel"] = writerSettings["eventsModel"] = "swift";
                    }
                    LlmProviderService.CodexPerformanceSettings.Value = writerSettings;
                    string mode = scenario.Route is "party_chat" or "social_event" or "correspondence" ? scenario.Route : "in_person";
                    string question = scenario.Question;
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
                        p["worldDay"] = scenario.Route == "first_meeting" ? 1d : 30d;
                        p["playerHeroStringId"] = "player";
                        p["heroStringId"] = "npc";
                        p["conversationSessionId"] = "today";
                        p["mode"] = mode;
                        p["playerText"] = question;
                        var profile = PromptParityProfile();
                        profile["heroStringId"] = "npc";
                        if (scenario.Route == "companion") profile["currentPartyId"] = "player_party";
                        if (scenario.Route == "council") profile["isLord"] = true;
                        var lines = new List<Dictionary<string, object>>();
                        if (group) lines.Add(TestDict("turnId", "today_other", "speakerHeroStringId", "visitor", "speaker", "Visitor",
                            "role", "npc", "text", "The shutters are open."));
                        PromptEnvelope envelope;
                        if (mode == "correspondence")
                        {
                            p["interactionMode"] = "correspondence";
                            p["deferContinuityAllocation"] = true;
                            var packet = BuildNpcMemoryPacket(campaign, "npc", "player", "", question, 1200, p, writerSettings);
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
                            "response_format", TestDict("type", "json_object")) : BuildConversationGenerationRequest(writerSettings, envelope, campaign, "", "npc", question, group, "market");
                        request["model"] = usePloofy ? "swift" : model;
                        request["hero"] = profile;
                        request["campaignId"] = campaign;
                        request["heroStringId"] = "npc";
                        return CaptureMemoryReplayProviderRequest(request, writerSettings);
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
                    var sampleStart = DateTimeOffset.UtcNow;
                    var compact = Prepare(false);
                    timer.Stop();
                    var sampleEnd = DateTimeOffset.UtcNow;
                    var capture = ReadDictionary(compact, "providerWireCapture");
                    var policy = Policy(capture);
                    var history = Selection(compact);
                    var wire = ReadString(capture, "requestJson", "");
                    var outbound = TryParseJsonObject(wire);
                    string delivered = string.Join("\n", ReadDictionaryList(outbound, "messages").Select(m => ReadString(m, "content", "")));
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
                    var budget = ReadDictionary(ReadDictionary(compact, "promptEnvelope"), "promptBudgetCompaction");
                    string scope = ReadString(budget, "conversationScope", "");
                    metrics["scope"] = scope;
                    metrics["preferred"] = ReadInt(budget, "preferredWriterTokens", 0);
                    metrics["startUtc"] = sampleStart.ToString("O");
                    metrics["endUtc"] = sampleEnd.ToString("O");
                    metrics["sectionSizes"] = ReadDictionary(ReadDictionary(compact, "promptEnvelope"), "sectionSizes");
                    metrics["provider"] = ReadString(capture, "provider", "");
                    metrics["model"] = ReadString(outbound, "model", "");
                    Console.Error.WriteLine((usePloofy ? "Isolated Ploofy comparison " : "Isolated writer comparison ") + Json.Serialize(metrics));
                    string expectedScope = scenario.Route switch
                    {
                        "first_meeting" or "everyday" => "Everyday", "companion" => "Companion", "negotiation" => "Negotiation",
                        "council" => "Full", "correspondence" => "", _ => "Recall"
                    };
                    bool providerContract = !usePloofy || (ReadString(capture, "provider", "") == LlmProviderService.PloofyProvider
                        && ReadString(capture, "apiUrl", "") == LlmProviderService.PloofyChatUrl
                        && outbound?.Count == 4 && ReadString(outbound, "model", "") == "swift"
                        && !ReadBool(outbound, "stream", true) && ReadInt(outbound, "max_tokens", 0) > 0
                        && finalInput > 0 && finalInput <= 32000
                        && (scenario.Route == "correspondence" || delivered.Contains("Write reply first")
                            && !delivered.Contains(LegacyActionExample))
                        && ReadBool(ReadDictionary(capture, "providerPreflight"), "dispatchAllowed", false));
                    check((usePloofy ? "compact_ploofy_" : "compact_production_") + scenario.Route,
                        providerContract && missing.Length == 0 && delivered.Contains(question)
                        && scope == expectedScope && ReadStringList(policy, "missingSourceIds").Count == 0
                        && (scenario.Route != "first_meeting" || !delivered.Contains("The workshop bell rings"))
                        && (scenario.Route != "in_person" || before > after && after > 0 && priorInput > finalInput && ReadBool(history, "compacted", false))
                        && (!group || delivered.Contains("The shutters are open."))
                        && !new[] { "SECRET-WHISPER", "FUTURE-WORD", "OTHER-BRANCH" }.Any(delivered.Contains)
                        && ReadString(capture, "status", "") == "captured" && ReadInt(capture, "providerCalls", -1) == 0
                        && ReadInt(policy, "inputTokenEstimate", int.MaxValue) <= WriterInputGoal,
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
