using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Shared;

namespace ReignServer
{
    internal static partial class RelationshipsService
    {
        private static List<Dictionary<string, object>> RunPlayerApproachSelfTests()
        {
            var results = new List<Dictionary<string, object>>();
            void Check(string id, bool passed, string detail) => results.Add(TestDict("ok", true, "passed", passed,
                "suite", "relationship_system", "caseId", "player_approach_" + id, "name", id, "summary", detail, "durationMs", 0));
            var defaults = SettingsService.ReadPlayerApproachOptions(TestDict());
            Check("options_legacy_defaults", defaults.TrackAttention && new[] { "shared", "keep", "patrol", "battle_rescue", "prison_rescue" }.All(defaults.Allows),
                "Old settings without any approach fields retain every enabled feature.");
            bool strictBooleans = true;
            foreach (string key in PlayerApproachOptions.SettingKeys)
                foreach (object invalid in new object[] { "false", 0, 1, null, TestDict() })
                    strictBooleans &= SettingsService.ValidatePlayerApproachOptions(TestDict(key, invalid)).Length > 0;
            Check("options_strict_boolean_validation", strictBooleans && SettingsService.ValidatePlayerApproachOptions(TestDict(PlayerApproachOptions.MasterKey, false)).Length == 0,
                "Every supplied switch requires a real JSON boolean; partial updates remain valid.");
            var savedOptions = SettingsService.DefaultSettings();
            LlmProviderService.MergeProviderSettings(savedOptions, TestDict(PlayerApproachOptions.JealousyKey, false, PlayerApproachOptions.PatrolKey, false));
            LlmProviderService.MergeProviderSettings(savedOptions, TestDict(PlayerApproachOptions.MasterKey, false));
            var publicOptions = SettingsService.PlayerApproachOptionsForClient(TryParseJsonObject(Json.Serialize(savedOptions)));
            LlmProviderService.MergeProviderSettings(savedOptions, TestDict(PlayerApproachOptions.MasterKey, true));
            var resumed = SettingsService.ReadPlayerApproachOptions(savedOptions);
            Check("options_partial_save_roundtrip", publicOptions.Count == 7 && publicOptions.Values.All(value => value is bool)
                && !ReadBool(publicOptions, PlayerApproachOptions.MasterKey, true) && !ReadBool(publicOptions, PlayerApproachOptions.JealousyKey, true)
                && !resumed.Allows("shared") && !resumed.Allows("patrol") && resumed.Allows("keep") && resumed.TrackAttention,
                "Partial merges and JSON persistence preserve independent child choices; the public projection contains only seven booleans.");
            Check("independent_rivals", PlayerApproachPolicy.NeglectScore(new[] { 4, 4 }, 50, 50) == 5
                && PlayerApproachPolicy.NeglectScore(new[] { 8 }, 50, 50) == 8,
                "Four witnessed days for each of two people cause moderate neglect; eight for one cause strong neglect.");
            Check("traits_and_bounds", PlayerApproachPolicy.SharedDayInterval(100, 0) == 2
                && PlayerApproachPolicy.SharedDayInterval(0, 100) == 10
                && PlayerApproachPolicy.NeglectRefusalPenalty(4, 100, 0) == 8
                && PlayerApproachPolicy.NeglectRefusalPenalty(1, 0, 100) == 1
                && PlayerApproachPolicy.NeglectApproachChance(100, 0, 100, 4, 100, 5) == 40
                && PlayerApproachPolicy.NeglectApproachChance(100, 0, 100, 0, 100, 3) == 0, "Trait extremes, zero neglect and mechanical caps are enforced.");
            Check("keep_and_patrol_percentages", PlayerApproachPolicy.KeepApproachChance(19, 0) == 0
                && PlayerApproachPolicy.KeepApproachChance(19, 250) == 4
                && PlayerApproachPolicy.KeepApproachChance(95, 9999) == 100
                && new[] { 0, 19, 50, 99, 100, 200 }.Select(PlayerApproachPolicy.PatrolApproachChance).SequenceEqual(new[] { 20, 20, 20, 20, 25, 25 }),
                "Keep invitations still consider renown. Patrol chance changes only at 100 healthy members.");
            var brief = TestDict("severityLevel", 2, "primaryRival", TestDict("heroId", "rival", "name", "Caladog"),
                "rivals", new[] { TestDict("heroId", "rival", "name", "Caladog", "days", 4) });
            var opening = TestDict("authoritativeApproachOpening", true, "authoritativeApproachBrief", brief);
            var valid = TestDict("reply", "You have been giving Caladog your time while overlooking me. I miss your company.",
                "approachOpeningEvidence", TestDict("primaryRivalId", "rival", "severityLevel", 2, "rivalDays", TestDict("rival", 4)));
            Check("opening_contract", ApproachOpeningViolations(valid, opening).Count == 0
                && ApproachOpeningViolations(TestDict("reply", "Greetings. What do you need?"), opening).Count > 0,
                "A generic greeting cannot satisfy an NPC-first jealousy invitation; the primary rival and correct severity are required.");
            var wrong = CloneDictionary(valid); wrong["approachOpeningEvidence"] = TestDict("primaryRivalId", "rival", "severityLevel", 4, "rivalDays", TestDict("rival", 8));
            Check("wrong_counts_and_severity", ApproachOpeningViolations(wrong, opening).Count >= 2, "Wrong severity and pooled/unsupported rival counts fail independently.");
            var wrongSpokenDays = CloneDictionary(valid); wrongSpokenDays["reply"] = "You gave Caladog eight days of attention and overlooked me.";
            Check("spoken_days_not_hidden_by_proof", ApproachOpeningViolations(wrongSpokenDays, opening).Count > 0,
                "Correct hidden evidence cannot authorize a different day count in spoken dialogue.");
            var missingProof = CloneDictionary(valid); missingProof.Remove("approachOpeningEvidence");
            Check("named_rival_without_hidden_evidence_is_rejected", ApproachOpeningViolations(missingProof, opening).Count >= 2,
                "Naming the rival does not substitute for the required hidden evidence, as in the Temurtai repair failure.");
            var politicalOpening = CloneDictionary(opening); politicalOpening["authoritativeApproachKind"] = "keep";
            Check("political_approach_retains_its_reason", ApproachOpeningViolations(TestDict("reply", "Your recent standing has caught my interest. May we discuss supporting my cause?"), politicalOpening).Count == 0,
                "A keep invitation keeps its political purpose even if that noble has also witnessed neglected attention.");
            var legacyPatrol = PatrolBrief(TestDict("heroId", "lord", "known", true, "rivals", new[] { brief }, "severity", "huge", "lastContact", brief));
            var patrolOpening = TestDict("authoritativeApproachOpening", true, "authoritativeApproachKind", "patrol", "authoritativeApproachBrief", legacyPatrol);
            var routine = TestDict("reply", "Good day, traveler. Where are you bound?", "approachOpeningEvidence", TestDict("reason", "routine_check"));
            var badPatrolOpening = CloneDictionary(routine); badPatrolOpening["reply"] = "You are bandits, every one of you.";
            var wrongPatrolOpening = CloneDictionary(routine); wrongPatrolOpening["approachOpeningEvidence"] = TestDict("reason", "courtesy");
            Check("patrol_opening_evidence_and_legacy_projection", ApproachOpeningViolations(routine, patrolOpening).Count == 0
                && ApproachOpeningViolations(badPatrolOpening, patrolOpening).Count > 0
                && ApproachOpeningViolations(wrongPatrolOpening, patrolOpening).Count > 0
                && ApproachOpeningViolations(TestDict("reply", "Where are you bound?"), patrolOpening).Count > 0
                && !ReadBool(legacyPatrol, "known", true) && !legacyPatrol.ContainsKey("rivals") && !legacyPatrol.ContainsKey("severity")
                && !legacyPatrol.ContainsKey("lastContact") && PatrolOpeningInstructions(legacyPatrol).Contains("Party size and renown are not evidence"),
                "Legacy patrols get a safe routine reason. The opening binds the saved reason and rejects clear party accusations and unrelated jealousy evidence.");
            int repairCalls = 0;
            var repaired = EnforceApproachOpening(TestDict("ok", true, "content", Json.Serialize(TestDict("reply", "Hello."))), TestDict(), opening,
                _ => { repairCalls++; return TestDict("ok", true, "content", Json.Serialize(valid)); });
            var failed = EnforceApproachOpening(TestDict("ok", true, "content", Json.Serialize(TestDict("reply", "Hello."))), TestDict(), opening,
                _ => TestDict("ok", true, "content", "{\"reply\":\"Hello again.\"}"));
            Check("bounded_repair", repairCalls == 1 && ReadBool(repaired, "ok", false) && !ReadBool(failed, "ok", true),
                "One isolated repair can recover an invalid opening; exhausted failure publishes no speech and applies no contact reset.");
            bool repairContractDelivered = false;
            var contractRepair = EnforceApproachOpening(TestDict("ok", true, "content", Json.Serialize(missingProof)), TestDict(), opening,
                repairRequest => {
                    string instructions = ReadString(ReadDictionaryList(repairRequest, "messages").Last(), "content", "");
                    repairContractDelivered = instructions.Contains("approachOpeningEvidence") && instructions.Contains("primaryRivalId")
                        && instructions.Contains("severityLevel") && instructions.Contains("rivalDays") && instructions.Contains("Caladog")
                        && instructions.Contains(IndividualNpcOpeningCue) && instructions.Contains("never inside reply or decisionBrief");
                    return TestDict("ok", true, "content", Json.Serialize(valid));
                });
            Check("repair_delivers_explicit_hidden_output_contract", repairContractDelivered && ReadBool(contractRepair, "ok", false),
                "The one repair receives the complete opening instructions and exact additional top-level evidence shape.");
            Check("exhausted_repair_retains_actual_rejection_reasons", ReadStringList(failed, "approachOpeningViolations").Count >= 2
                && DialogueService.LlmFailureForDisplay(failed).Contains("NPC's approach") && !DialogueService.LlmFailureForDisplay(failed).Contains("provider"),
                "Operational failure retains specific approach violations instead of losing the reason behind a generic provider message.");
            var unsafeRepair = EnforceApproachOpening(TestDict("ok", true, "content", Json.Serialize(missingProof)), TestDict(), opening,
                _ => TestDict("ok", true, "content", Json.Serialize(valid)), _ => false);
            Check("opening_repair_cannot_bypass_ordinary_conversation_checks", !ReadBool(unsafeRepair, "ok", true),
                "Correct jealousy evidence cannot bypass failed ordinary conversation validation.");
            var rescue = TestDict("rescueOpening", true, "rescueContext", TestDict("eventId", "rescued", "kind", "prison_rescue"));
            Check("rescue_specific_opening", ApproachOpeningViolations(TestDict("reply", "Thank you for helping me escape that prison.",
                "rescueOpeningEvidence", TestDict("eventId", "rescued", "kind", "prison_rescue")), rescue).Count == 0
                && ApproachOpeningViolations(TestDict("reply", "Thank you for winning the battle.", "rescueOpeningEvidence", TestDict("eventId", "rescued", "kind", "battle_rescue")), rescue).Count > 0,
                "Prison rescue cannot be described as battle help or bind another event.");
            const string agreedKind = Reign.Core.Contracts.Actions.ReignNegotiatedRelease.OpeningKind;
            var signedRelease = TestDict("rescueOpening", true, "rescueContext", TestDict("eventId", "terms:clause:0", "kind", agreedKind));
            Check("negotiated_release_opening", ApproachOpeningViolations(TestDict("reply", "You spoke for me when nobody else would.",
                "rescueOpeningEvidence", TestDict("eventId", "terms:clause:0", "kind", agreedKind)), signedRelease).Count == 0
                && ApproachOpeningViolations(TestDict("reply", "You won the battle.", "rescueOpeningEvidence",
                    TestDict("eventId", "terms:clause:0", "kind", "battle_rescue")), signedRelease).Count > 0,
                "A signed release identifies the agreement and cannot stand in for a prison break or battlefield rescue.");
            string campaign = "__player_approach_test_" + Guid.NewGuid().ToString("N");
            try
            {
                var people = new[] { TestDict("heroId", "npc", "alive", true, "scopes", new[] { "settlement:town" }),
                    TestDict("heroId", "observer", "alive", true, "scopes", new[] { "settlement:town" }),
                    TestDict("heroId", "absent", "alive", true, "scopes", new[] { "settlement:other" }) };
                DialogueService.AcceptedConversationUnit Unit(string hero, string exchange, int day) => new DialogueService.AcceptedConversationUnit
                {
                    Campaign = campaign, Hero = hero, HeroName = hero, Player = "player", Reply = "A successful spoken response.", Location = "town",
                    Payload = TestDict("campaignId", campaign, "timelineId", "attention_test", "playerHeroStringId", "player", "channel", "in_person",
                        "sceneTurnId", exchange, "worldDay", (double)day, "playerAttentionPresence", people)
                };
                List<Dictionary<string, object>> Sources(string hero, string id) => new List<Dictionary<string, object>> { TestDict("speaker_id", hero, "turn_id", id) };
                using (var c = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    EnsurePlayerApproachSchema(c);
                    var individualBrief = CloneDictionary(brief); individualBrief["heroId"] = "npc"; individualBrief["name"] = "Mira";
                    var invitation = TestDict("requestId", "individual_invitation", "playerId", "player", "kind", "shared", "status", "accepted",
                        "heroes", new[] { individualBrief }, "heard", new List<string>());
                    PutApproachState(c, "individual_opening_test", "request:individual_invitation", invitation);
                    var individualOpening = TestDict("campaignId", campaign, "timelineId", "individual_opening_test", "playerHeroStringId", "player",
                        "channel", "in_person", "worldDay", 8d, "playerText", "", "approachOpening", true,
                        "approachRequestId", "individual_invitation", "playerAttentionPresence", people);
                    Check("individual_npc_first_preparation", PrepareIndividualNpcOpening(campaign, "npc", individualOpening)
                        && ReadString(individualOpening, "playerText", "missing") == "" && ReadBool(individualOpening, "suppressPlayerTranscript", false)
                        && ReadString(individualOpening, "turnType", "") == "npc_approach_opening"
                        && ReadString(ReadDictionary(ReadDictionary(individualOpening, "authoritativeApproachBrief"), "primaryRival"), "heroId", "") == "rival",
                        "An accepted individual invitation permits an empty player contribution and binds the saved opening brief without manufacturing player speech.");
                    // Reproduce the empty immutable original that replaced the old
                    // playerText cue, then exercise real prompt packing and message separation.
                    DialogueService.ApplyPlayerInputAudienceToPayload(individualOpening, "npc", allowInterpretation: false);
                    string emptyOriginal = DialogueService.ProjectCurrentPlayerPromptText(IndividualNpcOpeningCue, "npc", individualOpening);
                    string attentionPrompt = PlayerAttentionPrompt(campaign, "npc", individualOpening);
                    var packed = DialogueService.BuildBudgetedConversationLiveTurn("dialogue_live_turn_template.txt", "priorDialogueText",
                        new Dictionary<string, string> { ["playerText"] = emptyOriginal, ["contextPullText"] = attentionPrompt,
                            ["priorDialogueText"] = "" }, "Current camp.", "Speak for yourself.", "", "Rules.", "Profile.",
                        targetOverride: 1000, capacity: TestDict("inputAllowance", 990976, "outputFits", true, "capacityVerified", true));
                    var packedEnvelope = DialogueService.CreatePromptEnvelope("dialogue", "test", "Rules.", "Profile.", packed.LiveTurn);
                    DialogueService.StructureConversationMessages(packedEnvelope, packed.Structure, "", new(), DialogueService.FormatDialogueForPrompt,
                        "npc", "Player", emptyOriginal, false, text => text);
                    string outbound = string.Join("\n", packedEnvelope.Messages.Select(message => ReadString(message, "content", "")));
                    Check("saved_brief_and_cue_survive_empty_original_and_budget_pressure", emptyOriginal == ""
                        && outbound.Contains(IndividualNpcOpeningCue) && outbound.Contains("Caladog")
                        && outbound.Contains("approachOpeningEvidence") && outbound.Contains("rivalDays")
                        && packed.ContextPullText.Contains("required=true") && ReadString(individualOpening, "playerText", "missing") == "",
                        "Required saved authority and NPC-first instructions reach the outbound messages despite an empty player source and a full working budget.");
                    var protectedRecords = DialogueService.ContinuityPromptRecords(attentionPrompt, false).Where(record => record.Required).ToList();
                    Check("frozen_approach_brief_is_one_complete_required_record", protectedRecords.Count == 1
                        && protectedRecords[0].Text.Contains(Json.Serialize(individualBrief))
                        && protectedRecords[0].Text.Contains(JealousyOpeningInstructions(individualBrief)),
                        "All individual rival counts, severity and hidden-field instructions remain together as protected authority.");
                    foreach (string invalid in new[] { "missing_request", "wrong_player", "wrong_hero", "wrong_timeline", "unaccepted", "forged_flags" })
                    {
                        var attempt = CloneDictionary(individualOpening);
                        if (invalid == "missing_request") attempt["approachRequestId"] = "missing";
                        if (invalid == "wrong_player") attempt["playerHeroStringId"] = "other";
                        if (invalid == "wrong_timeline") attempt["timelineId"] = "sibling";
                        if (invalid == "unaccepted")
                        { var pending = CloneDictionary(invitation); pending["status"] = "pending"; PutApproachState(c, "individual_opening_test", "request:individual_invitation", pending); }
                        if (invalid == "forged_flags")
                        { attempt.Remove("approachRequestId"); attempt["authoritativeApproachOpening"] = true; }
                        bool refused = false;
                        try { refused = !PrepareIndividualNpcOpening(campaign, invalid == "wrong_hero" ? "other" : "npc", attempt); }
                        catch (InvalidOperationException) { refused = true; }
                        Check("individual_opening_rejects_" + invalid, refused, "Only the exact saved accepted speaker/player/timeline can initiate an NPC-first individual opening.");
                        PutApproachState(c, "individual_opening_test", "request:individual_invitation", invitation);
                    }
                    var ordinary = CloneDictionary(individualOpening); ordinary["playerText"] = "Hello.";
                    Check("individual_player_reply_stays_player_reply", !PrepareIndividualNpcOpening(campaign, "npc", ordinary)
                        && ReadString(ordinary, "playerText", "") == "Hello.", "A real player contribution cannot be promoted into NPC-first speech.");
                    var openingUnit = new DialogueService.AcceptedConversationUnit { Campaign = campaign, Hero = "npc", Player = "player", HeroName = "Mira", PlayerName = "Player",
                        EventId = "individual_opening_accepted", EventType = "dialogue_turn", PlayerText = "", Reply = ReadString(valid, "reply", ""), Timestamp = 8,
                        Generation = ReadString(DialogueService.ReadMemoryPrecisionState(c), "restore_generation", ""), Payload = individualOpening, Parsed = valid,
                        Memories = new(), Beliefs = new(), Relationships = new(), Obligations = new(), Comprehensions = new(), Continuity = new() };
                    var acceptedOpening = DialogueService.PublishAcceptedConversationUnit(openingUnit, accept => DialogueService.StoreConversationExchange(campaign, individualOpening,
                        "npc", "player", "Player", "Mira", "", openingUnit.Reply, openingUnit.EventId, 8, acceptance: accept));
                    string openingSession = ReadString(acceptedOpening, "sessionId", "");
                    Check("individual_opening_only_npc_source_and_heard_receipt", ReadBool(acceptedOpening, "ok", false)
                        && RelationshipsSelfTestStore.SelectConversationTurns(c, TestDict("session", openingSession)).Count == 0
                        && RelationshipsSelfTestStore.SelectConversationTurns2(c, TestDict("session", openingSession)).Count == 1
                        && ReadStringList(ApproachState(c, "individual_opening_test", "request:individual_invitation"), "heard").Contains("npc"),
                        "Accepted opening speech and the heard/contact receipt commit together with no empty player source.");
                    Check("individual_heard_opening_cannot_restart", !PrepareIndividualNpcOpening(campaign, "npc", CloneDictionary(individualOpening)),
                        "A heard invitation cannot reauthorize an empty NPC-first opening.");
                    const string lordQuestion = "Have you seen Lena lately?";
                    var lordReply = CloneDictionary(individualOpening);
                    lordReply["playerText"] = lordQuestion;
                    lordReply["approachOpening"] = false;
                    lordReply["authoritativeApproachOpening"] = false;
                    lordReply["turnType"] = "player_reply";
                    lordReply["worldDay"] = 15d;
                    lordReply["sceneTurnId"] = "lord_reply";
                    string witness = Enumerable.Range(0, 100).Select(i => "l_" + i).First(key =>
                        Reign.Shared.Dialogue.LocalSightingInquiry.Draw(campaign, key, "lena", 21600) == 1);
                    var sample = TestDict("observerId", "npc", "campaignId", campaign, "version", 1, "distance", 15,
                        "sampleMinute", 21600, "result", "partial", "questionDigest", Reign.Shared.Dialogue.LocalSightingInquiry.Digest(lordQuestion),
                        "timelineId", "individual_opening_test", "sceneTurnId", "lord_reply", "subjectId", "lena",
                        "witnessKey", witness, "name", "Lena", "status", "leading_party");
                    bool allowedSighting = AcceptsApproachSightingReply(campaign, "npc", lordReply);
                    string fieldLead = DialogueService.LocalSightingSpeech(lordReply, sample, lordQuestion, campaign, "npc",
                        "player", allowedSighting ? 15 : -1, out var seal, pickedSubject: "lena");
                    Check("accepted_lord_reply_retains_approach_id_and_current_sighting", allowedSighting
                        && seal != null && fieldLead.Contains("leading a company") && !AcceptsApproachSightingReply(campaign, "other", lordReply),
                        "The exact heard invitation may retain its ID on a player reply, but may not authorize a different speaker.");
                    lordReply["approachOpening"] = true;
                    Check("lord_opener_still_rejects_sighting", !AcceptsApproachSightingReply(campaign, "npc", lordReply),
                        "A retained invitation cannot authorize a sighting during the opener.");
                    RunJealousyAttentionSelfTests(c, campaign, openingSession, people, Check);
                    RelationshipsSelfTestStore.DeletePlayerAttentionEvents(c);
                    foreach (string key in new[] { PlayerApproachOptions.AttentionKey, PlayerApproachOptions.MasterKey })
                    {
                        var disabled = new PlayerApproachOptions(field => field != key);
                        var tracking = RecordAcceptedPlayerAttention(c, Unit("npc", "tracking_off_" + key, 9), Sources("npc", "off_source"), disabled);
                        Check("tracking_off_" + key, ReadBool(tracking, "trackingDisabled", false) && RelationshipsSelfTestStore.SelectPlayerAttentionEvents(c).Count == 0
                            && ReadInt(ApproachState(c, "attention_test", "contact:player:npc"), "day", 0) == 9,
                            "Disabling tracking inserts no observation while successful player contact still clears stale neglect.");
                    }
                    RecordAcceptedPlayerAttention(c, Unit("npc", "first", 10), Sources("npc", "source1"));
                    RecordAcceptedPlayerAttention(c, Unit("npc", "again", 10), Sources("npc", "source2"));
                    Check("daily_observer_deduplication", RelationshipsSelfTestStore.SelectPlayerAttentionEvents(c).Count == 1,
                        "Two successful conversations create one generic event for the present observer and none for the absent observer.");
                    var historyInput = TestDict("campaignId", campaign, "timelineId", "attention_test", "playerId", "player", "heroStringId", "observer");
                    var visibleHistory = DialogueService.DialogueHistory(historyInput);
                    Check("saved_attention_never_appears_in_visible_conversation_history", PlayerAttentionHistory(campaign, "observer", historyInput).Count == 1
                        && ReadDictionaryList(visibleHistory, "lines").All(line => ReadString(line, "channel", "") != "witnessed_player_attention")
                        && PlayerAttentionPrompt(campaign, "observer", Unit("observer", "prompt", 10).Payload).Contains("spent time talking"),
                        "Already saved attention remains available to internal prompts while the visible history endpoint excludes it.");
                    var newcomer = people.Concat(new[] { TestDict("heroId", "newcomer", "alive", true, "scopes", new[] { "settlement:town" }) }).ToList();
                    var afterArrival = Unit("npc", "new-arrival", 10); afterArrival.Payload["playerAttentionPresence"] = newcomer;
                    RecordAcceptedPlayerAttention(c, afterArrival, Sources("npc", "source3"));
                    Check("newcomer_observes_same_day", RelationshipsSelfTestStore.SelectPlayerAttentionEvents2(c).Count == 1,
                        "Per-observer deduplication preserves same-day observation by a newly arrived character.");
                    string baselineBeforeFailure = CanonicalJson(ApproachState(c, "attention_test", "contact:player:npc"));
                    bool noticesExcluded = true;
                    foreach (string failure in new[] { "action_verification", "continuity_evidence", "memory_rewrite", "dialogue_validation" })
                    {
                        var notice = Unit("npc", "failure_" + failure, 11);
                        notice.Reply = ReadString(DialogueService.VisibleFailedRepairWithoutEffects(TestDict("reply", "An unverified attempted response."), failure), "reply", "");
                        noticesExcluded &= ReadString(RecordAcceptedPlayerAttention(c, notice, Sources("npc", "bad_" + failure)), "status", "") == "excluded";
                    }
                    var letter = Unit("npc", "letter", 11); letter.Payload["channel"] = "correspondence";
                    RecordAcceptedPlayerAttention(c, letter, Sources("npc", "mail"));
                    Check("failed_and_remote_excluded", noticesExcluded
                        && RelationshipsSelfTestStore.SelectPlayerAttentionEvents3(c).Count == 0
                        && CanonicalJson(ApproachState(c, "attention_test", "contact:player:npc")) == baselineBeforeFailure,
                        "Technical notices and letters neither observe attention nor reset a successful-contact baseline.");
                    RelationshipsSelfTestStore.Begin(c);
                    RecordAcceptedPlayerAttention(c, Unit("npc", "rollback", 12), Sources("npc", "rollback_source"));
                    RelationshipsSelfTestStore.Rollback(c);
                    Check("accepted_transaction_rollback", RelationshipsSelfTestStore.SelectPlayerAttentionEvents4(c).Count == 0,
                        "An accepted-source transaction rollback also removes attention and its contact effects.");
                    RecordAcceptedPlayerAttention(c, Unit("observer", "group", 13), Sources("observer", "group_a"));
                    RecordAcceptedPlayerAttention(c, Unit("npc", "group", 13), Sources("npc", "group_b"));
                    var contact = ApproachState(c, "attention_test", "contact:player:observer");
                    var live = RelationshipsSelfTestStore.SelectPlayerAttentionEvents5(c, TestDict("sequence", ReadLong(contact, "sequence", 0), "exchange", ReadString(contact, "exchange", "")));
                    Check("group_participants_not_neglected", live.Count == 0, "Later speakers in the same successful group exchange do not artificially neglect an earlier speaker.");
                    var request = TestDict("requestId", "accepted_request", "playerId", "player", "kind", "shared", "status", "accepted", "heroes", new[] { TestDict("heroId", "observer", "name", "Observer", "severityLevel", 2) }, "heard", new List<string>());
                    PutApproachState(c, "attention_test", "request:accepted_request", request);
                    var alreadyHeard = Unit("observer", "approach", 14); alreadyHeard.Payload["approachRequestId"] = "accepted_request";
                    alreadyHeard.EventType = "dialogue_turn"; alreadyHeard.Payload["authoritativeApproachOpening"] = true;
                    RecordAcceptedPlayerAttention(c, alreadyHeard, Sources("observer", "approach_source"));
                    Check("saved_brief_survives_contact_reset", ReadDictionaryList(ApproachState(c, "attention_test", "request:accepted_request"), "heroes")[0].ContainsKey("severityLevel")
                        && ReadStringList(ApproachState(c, "attention_test", "request:accepted_request"), "heard").Contains("observer"), "The frozen approach reason survives contact reset and remembers its accepted opening.");
                    EnsureMbtiRelationshipSchema(c);
                    var nobles = Enumerable.Range(0, 5).Select(i => TestDict("heroId", "noble_" + i, "name", "Noble " + i,
                        "alive", true, "adult", true, "free", true, "coPresent", true, "isLord", true, "known", false, "nativeRelation", 100)).ToList();
                    foreach (var noble in nobles)
                    {
                        string nobleId = ReadString(noble, "heroId", "");
                        RelationshipsSelfTestStore.SeedApproachTestPair(c, TestDict("pair", AmbientPairKey(nobleId, "player"),
                            "a", nobleId, "b", "player", "ab", 100, "ba", 0));
                    }
                    foreach (var scope in new[] { (kind: "shared", key: PlayerApproachOptions.JealousyKey), (kind: "keep", key: PlayerApproachOptions.KeepKey), (kind: "patrol", key: PlayerApproachOptions.PatrolKey) })
                    {
                        foreach (string offKey in new[] { scope.key, PlayerApproachOptions.MasterKey })
                        {
                            string isolated = "options_" + scope.kind + "_" + offKey;
                            var disabled = new PlayerApproachOptions(field => field != offKey);
                            var evaluate = TestDict("campaignId", campaign, "timelineId", isolated, "playerId", "player", "worldDay", 18d,
                                "kind", scope.kind, "candidates", nobles);
                            var offResult = PlayerApproachEvaluateApi(evaluate, disabled);
                            Check("disabled_evaluation_" + isolated, ReadString(offResult, "status", "") == "disabled"
                                && RelationshipsSelfTestStore.SelectPlayerApproachState(c, TestDict("timeline", isolated)).Count == 0,
                                "Disabled evaluation consumes no roll, cadence, daily quota or cooldown and returns no request.");
                            string requestKey = "off_request";
                            PutApproachState(c, isolated, "request:" + requestKey, TestDict("requestId", requestKey, "playerId", "player", "kind", scope.kind,
                                "status", "pending", "heroes", new[] { TestDict("heroId", "noble_0", "lastContact", TestDict(), "penalty", 8) }));
                            var refuse = TestDict("campaignId", campaign, "timelineId", isolated, "playerId", "player", "requestId", requestKey, "choice", "refuse");
                            var cancelled = PlayerApproachDecisionApi(refuse, disabled);
                            var replayed = PlayerApproachDecisionApi(refuse, new PlayerApproachOptions());
                            Check("disabled_decision_" + isolated, ReadString(ReadDictionary(cancelled, "request"), "status", "") == "cancelled"
                                && ReadDictionaryList(ReadDictionary(cancelled, "request"), "receipts").Count == 0
                                && ReadBool(replayed, "idempotent", false)
                                && ReadInt(RelationshipsSelfTestStore.SelectRelationshipPairChemistry(c, TestDict("pair", AmbientPairKey("noble_0", "player"))).Single(), "affinity_a_to_b", 0) == 100,
                                "A pending disabled invitation cancels without affinity loss or native receipts; re-enabling cannot replay it.");
                            PutApproachState(c, isolated, "request:off_accept", TestDict("requestId", "off_accept", "playerId", "player", "kind", scope.kind,
                                "status", "pending", "heroes", new[] { TestDict("heroId", "noble_0", "lastContact", TestDict(), "penalty", 8) }));
                            refuse["requestId"] = "off_accept"; refuse["choice"] = "accept";
                            Check("disabled_accept_" + isolated, ReadString(ReadDictionary(PlayerApproachDecisionApi(refuse, disabled), "request"), "status", "") == "cancelled",
                                "A click racing a settings change cannot accept a disabled pending invitation.");
                        }
                    }
                    RunPatrolApproachSelfTests(c, campaign, Check);
                    var keepInput = TestDict("campaignId", campaign, "timelineId", "attention_test", "playerId", "player", "worldDay", 20d,
                        "kind", "keep", "playerRenown", 0d, "candidates", nobles);
                    var keep = PlayerApproachEvaluateApi(keepInput);
                    var invited = ReadDictionaryList(keep, "requests").Single();
                    var invitedHeroes = ReadDictionaryList(invited, "heroes");
                    Check("four_noble_group_and_daily_replay", invitedHeroes.Count == 4
                        && invitedHeroes.Select(h => ReadString(h, "heroId", "")).Distinct().Count() == 4
                        && ReadDictionaryList(PlayerApproachEvaluateApi(keepInput), "requests").Count == 0,
                        "Five guaranteed passing nobles select exactly four distinct invitees; re-entering a keep cannot reroll or create another daily group.");
                    string invitationId = ReadString(invited, "requestId", "");
                    var decline = TestDict("campaignId", campaign, "timelineId", "attention_test", "playerId", "player", "worldDay", 20d,
                        "requestId", invitationId, "choice", "refuse");
                    var firstDecline = PlayerApproachDecisionApi(decline);
                    var secondDecline = PlayerApproachDecisionApi(decline);
                    Check("refusal_atomic_replay", ReadBool(firstDecline, "ok", false) && ReadBool(secondDecline, "idempotent", false)
                        && invitedHeroes.All(h => ReadInt(RelationshipsSelfTestStore.SelectRelationshipPairChemistry(c, TestDict("pair", AmbientPairKey(ReadString(h, "heroId", ""), "player"))).Single(), "affinity_a_to_b", 0) == 100 - ReadInt(h, "penalty", 0))
                        && ReadDictionaryList(ReadDictionary(firstDecline, "request"), "receipts").Count == 4,
                        "A repeated decline applies each saved 1d5 penalty once and returns the same four native receipt identities.");
                    var effect = ReadDictionaryList(ReadDictionary(firstDecline, "request"), "receipts")[0];
                    int requested = ReadInt(effect, "nativeRelationDelta", 0);
                    var observation = TestDict("receiptId", ReadString(effect, "receiptId", ""), "subjectId", ReadString(effect, "heroId", ""),
                        "targetId", "player", "requestedDelta", requested, "priorNativeRelation", -100, "nativeRelation", -100,
                        "observedDelta", 0, "measurementStatus", "observed_before_and_after");
                    var acknowledgment = CloneDictionary(decline); acknowledgment["choice"] = "acknowledge"; acknowledgment["nativeObservations"] = new[] { observation };
                    var firstAck = PlayerApproachDecisionApi(acknowledgment);
                    var secondAck = PlayerApproachDecisionApi(acknowledgment, new PlayerApproachOptions(key => key != PlayerApproachOptions.MasterKey));
                    Check("native_cap_observation_replay", ReadBool(firstAck, "ok", false) && ReadBool(secondAck, "ok", false)
                        && ReadDictionaryList(ReadDictionary(secondAck, "request"), "nativeObservations").Count == 1,
                        "Observed native clamping is retained separately from requested loss, and retry acknowledgment cannot duplicate the effect.");
                    observation["nativeRelation"] = -99; observation["observedDelta"] = 1;
                    Check("native_observation_immutable", !ReadBool(PlayerApproachDecisionApi(acknowledgment), "ok", true), "A retained native observation cannot be replaced by different before/after values.");
                    var cadenceInput = TestDict("campaignId", campaign, "timelineId", "cadence_test", "playerId", "player", "worldDay", 1d,
                        "kind", "shared", "candidates", new[] { TestDict("heroId", "observer", "alive", true, "adult", true, "free", true,
                            "coPresent", true, "known", true, "isLord", false, "nativeRelation", 100) });
                    var witnessedAttention = Unit("npc", "witnessed_before_contact", 0);
                    witnessedAttention.Payload["timelineId"] = "cadence_test";
                    RecordAcceptedPlayerAttention(c, witnessedAttention, Sources("npc", "witnessed_before_contact_source"));
                    var noContact = PlayerApproachEvaluateApi(cadenceInput);
                    Check("shared_approach_requires_direct_contact", ReadBool(noContact, "ok", false)
                        && ReadDictionaryList(noContact, "checks").Count == 0 && ReadDictionaryList(noContact, "requests").Count == 0
                        && ApproachState(c, "cadence_test", "cadence:player:observer").Count == 0,
                        "A native-known observer who witnessed the player's attention still has no jealousy cadence, roll or invitation without prior contact.");

                    const string preContactRequest = "old_request_without_contact";
                    PutApproachState(c, "cadence_test", "request:" + preContactRequest,
                        TestDict("requestId", preContactRequest, "playerId", "player", "kind", "shared", "status", "pending",
                            "heroes", new[] { TestDict("heroId", "observer", "lastContact", TestDict(), "penalty", 8) }));
                    var preContactDecline = CloneDictionary(decline);
                    preContactDecline["timelineId"] = "cadence_test";
                    preContactDecline["requestId"] = preContactRequest;
                    var cancelledPreContactRequest = ReadDictionary(PlayerApproachDecisionApi(preContactDecline), "request");
                    Check("legacy_unmet_jealousy_invitation_cancels", ReadString(cancelledPreContactRequest, "status", "") == "cancelled"
                        && ReadDictionaryList(cancelledPreContactRequest, "receipts").Count == 0,
                        "Refusing a queued legacy invitation without contact cancels it without a relationship penalty.");

                    var firstConversation = Unit("observer", "cadence_first_contact", 0);
                    firstConversation.Payload["timelineId"] = "cadence_test";
                    RecordAcceptedPlayerAttention(c, firstConversation, Sources("observer", "cadence_contact_source"));
                    bool SkipsJealousyCadence()
                    {
                        var result = PlayerApproachEvaluateApi(cadenceInput);
                        return ReadBool(result, "ok", false) && ReadDictionaryList(result, "checks").Count == 0
                            && ReadDictionaryList(result, "requests").Count == 0
                            && ReadInt(ApproachState(c, "cadence_test", "cadence:player:observer"), "sharedDays", 0) == 0;
                    }
                    void SetObserverAffinity(int affinity, int reverseAffinity) =>
                        RelationshipsSelfTestStore.SeedApproachTestPair(c, TestDict("pair", AmbientPairKey("observer", "player"),
                            "a", "observer", "b", "player", "ab", affinity, "ba", reverseAffinity));
                    Check("missing_directional_affinity_blocks_jealousy", SkipsJealousyCadence(),
                        "Native relation 100 cannot substitute for missing directional affinity after successful contact.");
                    SetObserverAffinity(14, 100);
                    Check("affinity_14_blocks_jealousy", SkipsJealousyCadence(),
                        "A notable at +14 cannot start jealousy cadence even if the reverse affinity and native relation are both 100.");
                    SetObserverAffinity(15, -100);
                    PlayerApproachEvaluateApi(cadenceInput); PlayerApproachEvaluateApi(cadenceInput);
                    int sameDayCount = ReadInt(ApproachState(c, "cadence_test", "cadence:player:observer"), "sharedDays", 0);
                    cadenceInput["worldDay"] = 8d; PlayerApproachEvaluateApi(cadenceInput);
                    Check("shared_days_pause_and_resume", sameDayCount == 1 && ReadInt(ApproachState(c, "cadence_test", "cadence:player:observer"), "sharedDays", 0) == 2,
                        "A notable at exactly +15 qualifies for cadence even with negative reverse affinity. Same-day checks count once and absent days add no credit.");
                    void Witness(string hero, int day, string exchange)
                    {
                        var turn = Unit(hero, exchange, day);
                        turn.Payload["timelineId"] = "cadence_test";
                        turn.Payload["playerAttentionPresence"] = people.Concat(new[] {
                            TestDict("heroId", "second", "alive", true, "scopes", new[] { "settlement:town" }) }).ToList();
                        RecordAcceptedPlayerAttention(c, turn, Sources(hero, exchange + "_npc"), new PlayerApproachOptions());
                    }
                    int nextDay = 9;
                    int NextDueChance()
                    {
                        for (int i = 0; i < 10; i++)
                        {
                            cadenceInput["worldDay"] = (double)nextDay++;
                            var evaluation = PlayerApproachEvaluateApi(cadenceInput, new PlayerApproachOptions());
                            var due = ReadDictionaryList(evaluation, "checks").SingleOrDefault();
                            if (due == null) continue;
                            int chance = ReadInt(due, "chance", -1);
                            if (chance == 0 && ReadDictionaryList(evaluation, "requests").Count != 0) return -1;
                            if (ReadInt(ApproachState(c, "cadence_test", "cadence:player:observer"), "sharedDays", -1) != 0
                                || ReadDictionaryList(PlayerApproachEvaluateApi(cadenceInput, new PlayerApproachOptions()), "checks").Count != 0) return -1;
                            return chance;
                        }
                        return -1;
                    }
                    Witness("npc", 2, "first_day"); Witness("npc", 2, "repeat"); Witness("npc", 5, "second_day");
                    Witness("second", 5, "different_rival");
                    int shortChance = NextDueChance();
                    Witness("npc", nextDay, "third_day");
                    Check("three_days_one_rival", shortChance == 0 && NextDueChance() > 0,
                        "Pre-contact evidence, same-day repeats and another rival cannot supply the third day. Each due check consumes one interval.");
                    var savedContact = ApproachState(c, "cadence_test", "contact:player:observer");
                    Dictionary<string, object> ResolvePendingJealousy(string id, string choice, int savedAffinity, int primaryDays = 3)
                    {
                        PutApproachState(c, "cadence_test", "request:" + id, TestDict("requestId", id, "playerId", "player",
                            "kind", "shared", "status", "pending", "heroes", new[] { TestDict("heroId", "observer",
                                "lastContact", savedContact, "primaryRival", TestDict("heroId", "npc", "days", primaryDays),
                                "affinity", savedAffinity, "penalty", 8) }));
                        return ReadDictionary(PlayerApproachDecisionApi(TestDict("campaignId", campaign, "timelineId", "cadence_test",
                            "playerId", "player", "requestId", id, "choice", choice)), "request");
                    }
                    var exactMinimum = ResolvePendingJealousy("exact_minimum", "accept", 15);
                    var tooFewDays = ResolvePendingJealousy("old_two_day_request", "refuse", 15, 2);
                    Check("legacy_short_jealousy_cancels", ReadString(tooFewDays, "status", "") == "cancelled"
                        && ReadDictionaryList(tooFewDays, "receipts").Count == 0,
                        "An unanswered legacy two-day request cancels without a refusal penalty.");
                    var oldLowAffinity = ResolvePendingJealousy("old_low_affinity", "refuse", 14);
                    SetObserverAffinity(14, 100);
                    var cooledOff = ResolvePendingJealousy("cooled_off", "accept", 15);
                    Check("pending_jealousy_rechecks_directional_affinity", ReadString(exactMinimum, "status", "") == "accepted"
                        && ReadString(oldLowAffinity, "status", "") == "cancelled" && ReadDictionaryList(oldLowAffinity, "receipts").Count == 0
                        && ReadString(cooledOff, "status", "") == "cancelled" && ReadDictionaryList(cooledOff, "receipts").Count == 0,
                        "Exact +15 can be accepted. A pending invitation that had or now has too little affinity cancels without an effect.");
                    SetObserverAffinity(15, -100);
                    var stale = TestDict("requestId", "stale", "playerId", "player", "kind", "shared", "status", "pending",
                        "heroes", new[] { TestDict("heroId", "observer", "lastContact", TestDict("exchange", "older_contact"),
                            "primaryRival", TestDict("heroId", "npc", "days", 3), "affinity", 15, "penalty", 8) });
                    PutApproachState(c, "attention_test", "request:stale", stale);
                    var staleDecision = CloneDictionary(decline); staleDecision["requestId"] = "stale";
                    Check("contact_resolves_queued_neglect", ReadString(ReadDictionary(PlayerApproachDecisionApi(staleDecision), "request"), "status", "") == "cancelled",
                        "A successful conversation after an invitation was queued cancels its stale neglect reason without a refusal consequence.");
                    Check("timeline_history_isolation", PlayerAttentionHistory(campaign, "observer", TestDict("timelineId", "another_timeline", "playerId", "player")).Count == 0,
                        "Public attention history cannot cross campaign timeline boundaries.");
                }
                long savedEvents, savedSequence; string savedRequest;
                using (var c = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    savedEvents = ReadLong(RelationshipsSelfTestStore.CountPlayerAttentionEvents(c).Single(), "count", 0);
                    savedSequence = ReadLong(RelationshipsSelfTestStore.SelectPlayerAttentionEvents6(c).Single(), "sequence", 0);
                    savedRequest = CanonicalJson(ApproachState(c, "attention_test", "request:accepted_request"));
                }
                ReignPostgreSqlStorage.CloneCampaignToSnapshot(campaign, "approach_checkpoint");
                using (var c = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    RelationshipsSelfTestStore.DeletePlayerAttentionEvents2(c);
                    PutApproachState(c, "attention_test", "request:accepted_request", TestDict("status", "changed_after_save"));
                }
                ReignPostgreSqlStorage.RestoreCampaignSnapshot(campaign, "approach_checkpoint");
                using (var c = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    bool restored = ReadLong(RelationshipsSelfTestStore.CountPlayerAttentionEvents(c).Single(), "count", 0) == savedEvents
                        && CanonicalJson(ApproachState(c, "attention_test", "request:accepted_request")) == savedRequest;
                    RecordAcceptedPlayerAttention(c, Unit("npc", "after_restore", 30), Sources("npc", "restored_source"));
                    Check("snapshot_restore_and_sequence", restored
                        && ReadLong(RelationshipsSelfTestStore.SelectPlayerAttentionEvents6(c).Single(), "sequence", 0) > savedSequence,
                        "A real isolated PostgreSQL Save Sync schema snapshot restores attention and frozen requests, then preserves monotonic accepted-source ordering.");
                    var individualContact = Unit("observer", "", 31); individualContact.Payload.Remove("sceneTurnId"); individualContact.EventId = "individual_contact";
                    RecordAcceptedPlayerAttention(c, individualContact, Sources("observer", "individual_contact_source"));
                    var individualRival = Unit("npc", "", 32); individualRival.Payload.Remove("sceneTurnId"); individualRival.EventId = "individual_rival";
                    RecordAcceptedPlayerAttention(c, individualRival, Sources("npc", "individual_rival_source"));
                    var individualBaseline = ApproachState(c, "attention_test", "contact:player:observer");
                    Check("individual_exchange_identity", ReadString(individualBaseline, "exchange", "") == "individual_contact"
                        && RelationshipsSelfTestStore.SelectPlayerAttentionEvents5(c, TestDict("sequence", ReadLong(individualBaseline, "sequence", 0), "exchange", ReadString(individualBaseline, "exchange", ""))).Count == 1,
                        "Individual dialogue uses its accepted event identity when no group turn key exists; later individual rival attention remains visible.");
                }
            }
            catch (Exception ex) { Check("persistence_fixture", false, ex.ToString()); }
            finally
            {
                try { ReignPostgreSqlStorage.DropCampaign(campaign); }
                catch (Exception ex) { Check("fixture_cleanup", false, ex.Message); }
                PersistenceService.TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaign));
            }
            return results;
        }

        private static void RunJealousyAttentionSelfTests(ReignDbConnection c, string campaign, string session,
            Dictionary<string, object>[] people, Action<string, bool, string> check)
        {
            const string timeline = "individual_opening_test", id = "individual_invitation";
            var options = new PlayerApproachOptions();
            List<string> Observations() => RelationshipsStore.SelectPlayerAttentionEvents3(c,
                TestDict("timeline", timeline, "player", "player", "hero", "observer")).Select(r => ReadString(r, "source_id", "")).ToList();
            void Speak(string source, string actualSession, int day, string requestId = "", bool opening = false, string kind = "")
            {
                var payload = TestDict("timelineId", timeline, "channel", "in_person", "playerHeroStringId", "player",
                    "playerAttentionPresence", people, "worldDay", (double)day, "sceneTurnId", source);
                if (requestId.Length > 0) payload["approachRequestId"] = requestId;
                if (kind.Length > 0) payload["authoritativeApproachKind"] = kind;
                if (opening) payload["authoritativeApproachOpening"] = true;
                var turn = new DialogueService.AcceptedConversationUnit { Campaign = campaign, Hero = "npc", HeroName = "Mira",
                    Player = "player", EventType = "dialogue_turn", PlayerText = opening ? "" : "Go on.", Reply = "Of course.", Payload = payload };
                RecordAcceptedPlayerAttention(c, turn, new() { TestDict("speaker_id", "npc", "turn_id", source, "session_id", actualSession) }, options);
            }

            var saved = ApproachState(c, timeline, "request:" + id);
            check("jealousy_opening_resets_without_witnesses", Observations().Count == 0
                && ReadString(saved, "openingSourceId", "") == "individual_opening_accepted_npc"
                && ReadInt(ApproachState(c, timeline, "contact:player:npc"), "day", -1) == 8,
                "The actual NPC-first turn binds its accepted source and resets contact without making a rival day.");
            PutApproachState(c, timeline, "cadence:player:npc", TestDict("day", 8, "sharedDays", 2));
            for (int i = 1; i <= 8; i++)
                Speak("follow_" + i, session, i < 5 ? 8 : 9, i == 6 ? "" : i == 7 ? "expired" : id,
                    kind: i == 6 ? "" : i == 7 ? "keep" : "shared");
            check("jealousy_whole_session", Observations().Count == 0
                && ReadString(ApproachState(c, timeline, "contact:player:npc"), "exchange", "") == "follow_8"
                && ReadInt(ApproachState(c, timeline, "cadence:player:npc"), "sharedDays", -1) == 0,
                "All eight follow-ups, even across days or with absent or stale metadata, preserve successful contact without reciprocal neglect.");

            var legacy = CloneDictionary(saved); legacy.Remove("openingSourceId");
            PutApproachState(c, timeline, "request:" + id, legacy);
            Speak("legacy_follow", session, 9);
            PutApproachState(c, timeline, "request:" + id, saved);
            Speak("ordinary", "new_session", 9, id, kind: "shared");
            Speak("ordinary_repeat", "new_session", 9);
            Speak("later_follow", session, 9);
            check("jealousy_same_day_ordinary", Observations().SequenceEqual(new[] { "ordinary" }),
                "The saved legacy opening still identifies its session. An ordinary same-day conversation counts once even with a stale invitation ID.");

            foreach (string field in new[] { "status", "playerId", "heroes", "kind", "missing" })
            {
                var other = CloneDictionary(legacy); other["requestId"] = field; other["heard"] = new List<string>();
                if (field == "status") other["status"] = "pending";
                if (field == "playerId") other["playerId"] = "someone_else";
                if (field == "heroes") other["heroes"] = new[] { TestDict("heroId", "someone_else") };
                if (field == "kind") other["kind"] = "keep";
                if (field != "missing") PutApproachState(c, timeline, "request:" + field, other);
                Speak("ordinary_" + field, "session_" + field, 10 + Observations().Count, field, true, "shared");
                check("jealousy_authority_" + field, Observations().Contains("ordinary_" + field),
                    "A caller's shared flag cannot suppress ordinary attention without the exact accepted invitation and participants.");
            }
        }

        private static void RunPatrolApproachSelfTests(ReignDbConnection c, string campaign, Action<string, bool, string> check)
        {
            const string timeline = "patrol_test";
            var options = new PlayerApproachOptions();
            Dictionary<string, object> Candidate(string hero, string party, double distance) => TestDict(
                "heroId", hero, "name", hero, "partyId", party, "distance", distance, "anchorDistance", 15d,
                "alive", true, "adult", true, "free", true, "coPresent", true, "isLord", true,
                "hostile", false, "protected", false, "patrolling", true, "nativeRelation", 100, "known", true, "anchor", "Lageta");
            Dictionary<string, object> Evaluate(double day, int roll, int healthy, double renown, params Dictionary<string, object>[] candidates) =>
                PlayerApproachEvaluateApi(TestDict("campaignId", campaign, "timelineId", timeline, "playerId", "player",
                    "kind", "patrol", "worldDay", day, "healthyPartyMembers", healthy, "playerRenown", renown, "candidates", candidates), options, () => roll);
            Dictionary<string, object> Decision(Dictionary<string, object> request, string choice, double day,
                Dictionary<string, object> contact = null, string scope = timeline) => PlayerApproachDecisionApi(TestDict(
                    "campaignId", campaign, "timelineId", scope, "playerId", "player", "requestId", ReadString(request, "requestId", ""),
                    "choice", choice, "worldDay", day, "patrolContact", contact), options);
            Dictionary<string, object> Contact(string hero, string party, double day, double distance = 1.5d) =>
                TestDict("heroId", hero, "partyId", party, "day", day, "distance", distance);
            bool HasNoCooldown(string hero) => ApproachState(c, timeline, "patrol-last:" + hero).Count == 0;
            var hostile = Candidate("enemy", "enemy-party", 1d); hostile["hostile"] = true;
            var protectedGuest = Candidate("guest", "guest-party", 1d); protectedGuest["protected"] = true;
            var noPatrol = Candidate("traveler", "traveler-party", 1d); noPatrol["patrolling"] = false;
            var missingFlag = Candidate("unsafe", "unsafe-party", 1d); missingFlag.Remove("hostile");
            var outOfRange = Candidate("far", "far-party", 15.01d);
            var badAnchor = Candidate("far-anchor", "far-anchor-party", 1d); badAnchor["anchorDistance"] = 15.01d;
            var rejected = Evaluate(30d, 1, 100, 0d, hostile, protectedGuest, noPatrol, missingFlag, outOfRange, badAnchor);
            check("patrol_ineligible_and_ranges_do_not_roll", ReadDictionaryList(rejected, "requests").Count == 0
                && ReadDictionaryList(rejected, "checks").Count == 6
                && ReadDictionaryList(rejected, "checks").All(row => !row.ContainsKey("roll"))
                && RelationshipsSelfTestStore.SelectPlayerApproachState(c, TestDict("timeline", timeline)).Count == 0,
                "Hostile, protected, inactive and incomplete candidates fail closed. Both exact radii are checked before any roll or write.");

            var near = Candidate("noble_0", "a-party", 4d);
            var tied = Candidate("noble_1", "b-party", 4d);
            var far = Candidate("noble_2", "c-party", 15d);
            var miss = Evaluate(30.01d, 21, 99, 9999d, far);
            var repeated = Evaluate(30.1d, 1, 100, 0d, far);
            check("patrol_roll_ignores_renown_and_does_not_repeat", ReadDictionaryList(miss, "requests").Count == 0
                && ReadInt(ReadDictionaryList(miss, "checks").Single(), "chance", 0) == 20
                && ReadString(ReadDictionaryList(repeated, "checks").Single(), "status", "") == "already_rolled",
                "Even high renown cannot increase 20%. The first in-range evaluation spends the noble's daily roll.");
            var fartherWinner = Candidate("noble_3", "0-party", 15d);
            var first = ReadDictionaryList(Evaluate(30.2d, 25, 100, 0d, fartherWinner, far, tied, near), "requests").Single();
            var firstBrief = ReadDictionaryList(first, "heroes").Single();
            check("patrol_chooses_nearest_with_stable_tie_and_quota", ReadString(firstBrief, "partyId", "") == "a-party"
                && ReadString(firstBrief, "reason", "") == "routine_check" && !ReadBool(firstBrief, "known", true)
                && !firstBrief.ContainsKey("rivals") && !firstBrief.ContainsKey("lastContact") && !first.ContainsKey("playerRenown")
                && ReadString(Evaluate(30.3d, 1, 100, 0d, far), "status", "") == "daily_pursuit_used" && HasNoCooldown("noble_0"),
                "The 25% passing boundary, nearest-party stable tie, daily quota and routine brief are independent of renown, raw familiarity and pursuit cooldown.");
            var cancelled = ReadDictionary(Decision(first, "cancel", 30.46d), "request");
            var late = Decision(first, "contact", 30.47d, Contact("noble_0", "a-party", 30.4d));
            check("patrol_timeout_spends_day_without_cooldown", ReadString(cancelled, "status", "") == "cancelled"
                && ReadBool(late, "idempotent", false) && HasNoCooldown("noble_0")
                && ReadString(Evaluate(30.47d, 1, 100, 0d, far), "status", "") == "daily_pursuit_used",
                "A timed-out pursuit retains today's quota and a late notification cannot claim a cooldown.");

            PutApproachState(c, timeline, "contact:player:noble_0", TestDict("exchange", "actual_prior_conversation"));
            var contacted = ReadDictionaryList(Evaluate(31.9d, 1, 100, 0d, near), "requests").Single();
            var courtesy = ReadDictionaryList(contacted, "heroes").Single();
            check("patrol_courtesy_uses_recorded_contact", ReadString(courtesy, "reason", "") == "courtesy" && ReadBool(courtesy, "known", false)
                && ReadString(courtesy, "anchor", "") == "Lageta" && PatrolOpeningInstructions(courtesy).Contains("remember speaking"),
                "Courtesy requires recorded contact and positive relation, and gives the writer a grounded anchor.");
            check("patrol_contact_rejects_scope_identity_and_bounds", !ReadBool(Decision(contacted, "contact", 32.05d, Contact("noble_0", "a-party", 32.05d), "wrong_scope"), "ok", true)
                && !ReadBool(Decision(contacted, "contact", 32.05d, Contact("noble_0", "b-party", 32.05d)), "ok", true)
                && !ReadBool(Decision(contacted, "contact", 32.05d, Contact("noble_2", "a-party", 32.05d)), "ok", true)
                && !ReadBool(Decision(contacted, "contact", 32.05d, Contact("noble_0", "a-party", 32.05d, 1.51d)), "ok", true)
                && !ReadBool(Decision(contacted, "contact", 32.2d, Contact("noble_0", "a-party", 32.2d)), "ok", true) && HasNoCooldown("noble_0"),
                "A different timeline, party, speaker or out-of-window/range observation creates no cooldown.");
            var arrival = Decision(contacted, "contact", 32.05d, Contact("noble_0", "a-party", 32.05d));
            var replay = Decision(contacted, "contact", 32.07d, Contact("noble_0", "a-party", 32.07d));
            check("patrol_contact_is_immutable_across_midnight", ReadBool(arrival, "ok", false)
                && ReadString(ReadDictionary(arrival, "request"), "status", "") == "pending"
                && ReadDouble(ApproachState(c, timeline, "patrol-last:noble_0"), "day", 0d) == 32.05d
                && ReadDouble(ReadDictionary(ReadDictionary(replay, "request"), "patrolContact"), "day", 0d) == 32.05d,
                "A real arrival can cross midnight. Replay cannot extend the first recorded contact or its cooldown.");
            var closed = ReadDictionary(Decision(contacted, "cancel", 32.06d), "request");
            var cooling = Evaluate(35.04d, 1, 100, 0d, near);
            var afterCooldown = ReadDictionaryList(Evaluate(35.05d, 1, 100, 0d, near), "requests").Single();
            check("patrol_cancel_after_contact_retains_exact_three_day_cooldown", ReadString(closed, "status", "") == "cancelled"
                && ReadString(ReadDictionaryList(cooling, "checks").Single(), "status", "") == "contact_cooldown"
                && ReadString(ReadDictionaryList(afterCooldown, "heroes").Single(), "reason", "") == "courtesy",
                "Closing after contact does not remove cooldown. The noble is available at the exact three-day boundary.");
            var closeContact = Contact("noble_0", "a-party", 35.1d);
            var declined = ReadDictionary(Decision(afterCooldown, "refuse", 35.1d, closeContact), "request");
            var repeatDecline = Decision(afterCooldown, "refuse", 35.1d, closeContact);
            check("patrol_polite_pass_retains_native_and_directional_relation", ReadString(declined, "status", "") == "refused"
                && ReadDictionaryList(declined, "receipts").Count == 0 && ReadBool(repeatDecline, "idempotent", false)
                && DirectionalApproachAffinity(c, "noble_0", "player") == 100,
                "Nod and pass closes an actual patrol contact without recording a native or server relation penalty.");

            var switchedOff = ReadDictionaryList(Evaluate(36d, 1, 100, 0d, tied), "requests").Single();
            var disabledReport = PlayerApproachDecisionApi(TestDict("campaignId", campaign, "timelineId", timeline, "playerId", "player",
                "requestId", ReadString(switchedOff, "requestId", ""), "choice", "contact", "worldDay", 36.1d,
                "patrolContact", Contact("noble_1", "b-party", 36.1d)), new PlayerApproachOptions(key => key != PlayerApproachOptions.PatrolKey));
            check("patrol_disabled_does_not_record_new_contact", ReadString(ReadDictionary(disabledReport, "request"), "status", "") == "cancelled"
                && HasNoCooldown("noble_1"), "Disabling patrols before the native arrival report prevents both new contact and cooldown.");

            PutApproachState(c, timeline, "patrol-last:noble_1", TestDict("day", 40d));
            PutApproachState(c, timeline, "patrol-start:player:40", TestDict("requestId", "old_start"));
            var legacy = TestDict("requestId", "old_start", "playerId", "player", "kind", "patrol", "status", "cancelled", "heroes", new[] { tied });
            PutApproachState(c, timeline, "request:old_start", legacy);
            bool legacyCancelled = !PatrolContactOnCooldown(c, timeline, "player", "noble_1", 41d);
            legacy["status"] = "accepted";
            PutApproachState(c, timeline, "request:old_start", legacy);
            check("patrol_legacy_cooldown_requires_resolved_contact", legacyCancelled && PatrolContactOnCooldown(c, timeline, "player", "noble_1", 41d),
                "Legacy pursuit-only cooldown entries are preserved as data but apply only when a matching accepted or refused request establishes contact.");
        }
    }
}
