using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private static List<Dictionary<string, object>> RunTemporaryGuestDialogueSelfTests()
        {
            var results = new List<Dictionary<string, object>>();
            Action<string, bool, object> check = (id, passed, data) => results.Add(
                TestDict("caseId", "temporary_guest_dialogue_" + id, "passed", passed, "summary", id, "data", data));
            const string heroId = "fixture_speaker";
            var release = TestDict("kind", Reign.Core.Contracts.Actions.ReignNegotiatedRelease.OpeningKind,
                "heroId", heroId, "playerId", "player", "eventId", "accepted-release");
            var releasePayload = TestDict("heroStringId", heroId, "playerId", "player", "rescueContext", release);
            var invitation = TestDict("termKind", "open_ended", "durationDays", 40, "deferStart", true);
            BindTemporaryGuestActionTerms("accept_temporary_party_guest", invitation, releasePayload, TestDict());
            check("release_binds_term_without_creating_consent", ReadInt(invitation, "durationDays", 0) == 15
                && ReadString(invitation, "termKind", "") == "fixed" && !ReadBool(invitation, "deferStart", true)
                && !invitation.ContainsKey("consentConfirmed"), invitation);
            releasePayload["heroStringId"] = "other";
            var ordinary = TestDict("termKind", "open_ended");
            BindTemporaryGuestActionTerms("accept_temporary_party_guest", ordinary, releasePayload, TestDict());
            check("release_term_cannot_follow_another_speaker", ordinary.Count == 1 && ReadString(ordinary, "termKind", "") == "open_ended", ordinary);
            var proposal = new Reign.Core.Contracts.Actions.ActionAgreement { NpcId = "captor", PlayerId = "player",
                Channel = Reign.Core.Contracts.Actions.AgreementChannel.InPerson };
            var clause = new Reign.Core.Contracts.Actions.ActionClause { ActorId = "captor", RecipientId = "player" };
            bool exact = Reign.Core.Contracts.Actions.ReignNegotiatedRelease.ValidParties(proposal, clause);
            proposal.Channel = Reign.Core.Contracts.Actions.AgreementChannel.Correspondence;
            check("release_requires_present_captor_and_same_imprisonment", exact
                && !Reign.Core.Contracts.Actions.ReignNegotiatedRelease.ValidParties(proposal, clause)
                && Reign.Core.Contracts.Actions.ReignNegotiatedRelease.SameCaptivity("dungeon:A", "dungeon:A", "8.25", "8.25")
                && !Reign.Core.Contracts.Actions.ReignNegotiatedRelease.SameCaptivity("dungeon:A", "party:A", "8.25", "8.25")
                && !Reign.Core.Contracts.Actions.ReignNegotiatedRelease.SameCaptivity("dungeon:A", "dungeon:A", "8.25", "13.5"), null);
            var native = TestDict("schema", "reign-temporary-guest-dialogue-v1", "enabled", true,
                "heroId", heroId, "agreementId", "guest_fixture_agreement", "purpose", "One-day Phycaon outing",
                "termKind", "Fixed", "phase", "Active", "startedDay", 110d, "reviewDueDay", 111d,
                "inMainParty", true, "observedWorldDay", 110.1d, "agreementRevision", 3);
            var payload = PromptParityPayload("in_person", false);
            payload["heroStringId"] = heroId;
            payload["worldDay"] = 110.1d;
            payload["temporaryPartyGuest"] = native;
            payload["playerText"] = "*I stand to say farewell.* I appreciate the time, I am sure I will be back around this way not too long from now, I expect you to still have the horse too.";
            var uncommitted = TestDict("needed", false, "commitment", "roleplay_only", "intent", "Farewell only");
            var accepted = TestDict("needed", true, "commitment", "accepted", "intent", "end_temporary_party_guest: the speaker chooses to end this outing now.");
            Func<string, Dictionary<string, object>, Dictionary<string, object>> reply = (text, gate) =>
                TestDict("reply", text, "actionGate", gate, "emotion", "neutral", "intent", "farewell",
                    "relationshipSignal", new Dictionary<string, object>(), "relationshipAssessments", new List<Dictionary<string, object>>(),
                    "decisionBrief", new Dictionary<string, object>(), "participation", "speak");
            Func<string, Dictionary<string, object>, bool> flagged = (text, gate) =>
                FindTemporaryGuestDepartureViolations(reply(text, gate), payload, heroId).Count > 0;
            const string captured = "Go, then. Come back through the western gate when you do. *She sits back down at the boards and does not watch him leave.*";
            check("captured_farewell_requires_reconciliation", flagged(captured, uncommitted), null);
            payload["playerText"] = "*She agreed to leave my party, I head off to other things*";
            check("captured_second_turn_requires_reconciliation", flagged("*She stays seated with her ledger.* *She does not watch him go.*", uncommitted), null);
            check("player_narration_alone_does_not_grant_consent", !flagged("We should discuss how long this outing will last.", uncommitted)
                && !ActionPipelineService.ActionGateShouldPlan(uncommitted), null);
            check("ordinary_goodbye_keeps_party", !flagged("Goodbye for now. I will remain with your party.", uncommitted), null);
            check("refusal_is_not_departure", !flagged("I won't leave your party.", TestDict("needed", false, "commitment", "refused")), null);
            check("future_condition_is_not_present_departure", !flagged("If we reach Phycaon, I will return home.", uncommitted), null);
            check("current_choice_requires_action", flagged("I will leave your party.", uncommitted), null);
            check("accepted_choice_can_reach_executor", !flagged("I will leave your party.", accepted) && ActionPipelineService.ActionGateShouldPlan(accepted), null);
            check("accepted_gate_cannot_contradict_refusal", flagged("I won't leave your party.", accepted), null);
            check("accepted_gate_cannot_promote_condition", flagged("If we reach Phycaon, I will return home.", accepted), null);
            check("cannot_claim_removal_before_execution", flagged("I have already left your party.", accepted), null);
            var fallback = ActionPipelineService.BuildAcceptedTemporaryPartyGuestFallbackAction(accepted, payload, PromptParityProfile(),
                ReadString(payload, "playerText", ""), "I will leave your party.", new HashSet<string> { "end_temporary_party_guest" });
            check("accepted_end_command_preserved", ActionPipelineService.TemporaryPartyGuestCandidateToPreserve(accepted, "Farewell.") == "end_temporary_party_guest"
                && ReadString(fallback, "command", "") == "end_temporary_party_guest", fallback);
            check("fallback_binds_actual_speaker", Json.Serialize(fallback).Contains(heroId), fallback);
            check("current_departure_outranks_historical_invitation", ActionPipelineService.TemporaryPartyGuestCandidateToPreserve(accepted,
                "You agreed to join my party earlier; can we part now?") == "end_temporary_party_guest", null);
            check("initial_join_keeps_future_departure_safeguard", ActionPipelineService.TemporaryPartyGuestCandidateToPreserve(
                TestDict("needed", true, "commitment", "accepted", "intent", "I agree to join the player party; a later end_temporary_party_guest may end the arrangement."),
                "Join my party with a thirty-day review.") == "accept_temporary_party_guest", null);
            check("refused_gate_cannot_preserve_action", ActionPipelineService.TemporaryPartyGuestCandidateToPreserve(uncommitted, "leave my party") == "", null);
            check("native_context_serialization_roundtrip", BuildTemporaryGuestDialoguePromptBlock(TryParseJsonObject(Json.Serialize(payload)), heroId)
                .Contains("guest_fixture_agreement"), null);
            check("other_speaker_has_no_guest_context", BuildTemporaryGuestDialoguePromptBlock(payload, "fixture_other") == "", null);
            check("old_client_without_context_supported", BuildTemporaryGuestDialoguePromptBlock(TestDict("worldDay", 110.1d), heroId) == "", null);
            native["observedWorldDay"] = 109d;
            check("stale_native_context_rejected", BuildTemporaryGuestDialoguePromptBlock(payload, heroId) == "", null);
            native["observedWorldDay"] = double.NaN;
            check("invalid_clock_rejected", BuildTemporaryGuestDialoguePromptBlock(payload, heroId) == "", null);
            native["observedWorldDay"] = 110.1d;
            foreach (string phase in new[] { "Departing", "Returning", "Completed" })
            {
                native["phase"] = phase;
                check("no_duplicate_departure_" + phase, flagged("I will leave your party.", accepted), null);
            }
            native["phase"] = "Active";

            var routingPayload = ReadDictionary(VerificationService.DefaultActionTestSnapshot(), "payload");
            var routingHero = ReadDictionary(routingPayload, "hero");
            routingPayload["speakerHeroStringId"] = heroId;
            routingPayload["heroStringId"] = heroId;
            routingHero["heroStringId"] = heroId;
            routingHero["currentPartyId"] = "player_party";
            routingPayload["worldDay"] = 110.1d;
            routingPayload["temporaryPartyGuest"] = native;
            var settings = new Dictionary<string, object>(SettingsService.LoadSettings()) { ["enableMinimeMemoryWorker"] = false };
            const string capturedRenewal = "I feel we are getting to the end of our search, Ive heard no reports of him falling, I used Northern Empire contacts and he isnt a prisoner, theres a very good chance hes alive and nearby. It means a great deal to have you with me. Lets talk again in another 20 days and see if you still feel the same about me as I do you. Your scouting and advise has been invaluable.";
            var renewalGate = TestDict("needed", true, "commitment", "accepted", "intent",
                "Hulara renews her traveling companion commitment to Michael's party for 20 more days, contingent on Michael answering her contingency plan question before she scouts ahead.");
            native["phase"] = "ReviewDue";
            var lifecycleAllowed = new HashSet<string> { "accept_temporary_party_guest", "renew_temporary_party_guest", "end_temporary_party_guest" };
            foreach (string utterance in new[] { capturedRenewal, "Stay another 20 days as my traveling companion.",
                "Extend our scout arrangement by 20 more days.", "Renew our arrangement for 20 additional days." })
            {
                var gate = CloneDictionary(renewalGate);
                check("renewal_survives_continuity_" + results.Count,
                    !NormalizeAlreadySatisfiedContinuityGate(gate, routingPayload, routingHero), gate);
                var choices = ActionPipelineService.BuildAllowedActionPlannerChoices(settings, routingPayload, routingHero, gate,
                    utterance, "I agree to twenty more days.", 10);
                check("renewal_not_initial_join_" + results.Count,
                    choices.Any(x => ReadString(x, "command", "") == "renew_temporary_party_guest")
                    && !choices.Any(x => ReadString(x, "command", "") == "accept_temporary_party_guest"), choices);
                var renewal = ActionPipelineService.BuildAcceptedTemporaryPartyGuestFallbackAction(gate, routingPayload, routingHero,
                    utterance, "I agree to twenty more days.", lifecycleAllowed);
                var terms = ReadDictionary(renewal, "terms");
                check("renewal_exact_twenty_and_identity_" + results.Count,
                    ReadString(renewal, "command", "") == "renew_temporary_party_guest"
                    && ReadDouble(terms, "durationDays", 0d) == 20d
                    && ReadString(terms, "termKind", "") == "fixed"
                    && ReadBool(terms, "consentConfirmed", false)
                    && ReadString(terms, "agreementId", "") == "guest_fixture_agreement"
                    && ReadInt(terms, "expectedAgreementRevision", -1) == 3
                    && ReadDouble(terms, "expectedReviewDueDay", 0d) == 111d, renewal);
                var planned = TestDict("command", "renew_temporary_party_guest", "terms", TestDict(
                    "agreementId", "invented", "expectedReviewDueDay", 999d, "purpose", "Scouting", "termKind", "fixed", "durationDays", 20));
                CompleteConversationActionTerms(planned, routingPayload, routingHero, utterance);
                check("planner_terms_bound_to_native_" + results.Count,
                    ReadString(ReadDictionary(planned, "terms"), "agreementId", "") == "guest_fixture_agreement"
                    && ReadInt(ReadDictionary(planned, "terms"), "expectedAgreementRevision", -1) == 3
                    && ReadDouble(ReadDictionary(planned, "terms"), "expectedReviewDueDay", 0d) == 111d
                    && ReadDouble(ReadDictionary(planned, "terms"), "durationDays", 0d) == 20d
                    && ReadString(ReadDictionary(planned, "terms"), "purpose", "") == "Scouting", planned);
            }
            foreach (string commitment in new[] { "refused", "conditional", "considering", "roleplay_only" })
            {
                var gate = CloneDictionary(renewalGate);
                gate["commitment"] = commitment;
                check("renewal_does_not_invent_consent_" + commitment,
                    ActionPipelineService.TemporaryPartyGuestCandidateToPreserve(gate, capturedRenewal, routingPayload, routingHero) == ""
                    && ActionPipelineService.BuildAcceptedTemporaryPartyGuestFallbackAction(gate, routingPayload, routingHero,
                        capturedRenewal, "We need to discuss it.", lifecycleAllowed) == null, null);
            }
            foreach (string intent in new[] { "The speaker agrees to stay for twenty more days.",
                "The speaker extends the scout arrangement by 20 additional days.",
                "The travelling companion accepts another 20 days of service." })
            {
                var gate = TestDict("needed", true, "commitment", "accepted", "intent", intent);
                var renewal = ActionPipelineService.BuildAcceptedTemporaryPartyGuestFallbackAction(gate, routingPayload, routingHero,
                    "Do you agree?", intent, lifecycleAllowed);
                check("renewal_variant_" + results.Count, ReadString(renewal, "command", "") == "renew_temporary_party_guest"
                    && ReadDouble(ReadDictionary(renewal, "terms"), "durationDays", 0) == 20, renewal);
            }
            var missingTermGate = TestDict("needed", true, "commitment", "accepted", "intent", "The speaker renews the scout arrangement.");
            check("unrelated_renewed_friendship_not_guest_renewal", ActionPipelineService.TemporaryPartyGuestCandidateToPreserve(
                TestDict("needed", true, "commitment", "accepted", "intent", "The speaker renews a friendship."),
                "I appreciate your friendship.", routingPayload, routingHero) == "", null);
            check("missing_extension_term_not_invented", ActionPipelineService.BuildAcceptedTemporaryPartyGuestFallbackAction(missingTermGate,
                routingPayload, routingHero, "Stay longer?", "I will stay a little longer.", lifecycleAllowed) == null, null);
            var openRenewal = ActionPipelineService.BuildAcceptedTemporaryPartyGuestFallbackAction(missingTermGate, routingPayload, routingHero,
                "Renew our arrangement with no fixed end date, reviewed every thirty days.", "I agree.", lifecycleAllowed);
            check("explicit_open_ended_renewal_preserved", ReadString(ReadDictionary(openRenewal, "terms"), "termKind", "") == "open_ended"
                && ReadInt(ReadDictionary(openRenewal, "terms"), "reviewIntervalDays", 0) == 30, openRenewal);
            var transportPayload = ReadDictionary(VerificationService.DefaultActionTestSnapshot(), "payload");
            var transportHero = ReadDictionary(transportPayload, "hero");
            string transportHeroId = ReadString(transportHero, "heroStringId", "");
            var transportNative = CloneDictionary(native);
            transportNative["heroId"] = transportHeroId;
            transportPayload["speakerHeroStringId"] = transportHeroId;
            transportPayload["temporaryPartyGuest"] = transportNative;
            transportPayload["worldDay"] = 110.1d;
            var transportAction = ActionPipelineService.BuildAcceptedTemporaryPartyGuestFallbackAction(renewalGate, transportPayload, transportHero,
                capturedRenewal, "I agree to twenty more days.", lifecycleAllowed);
            var transportRecord = ActionPipelineService.NormalizeActionCommand(transportAction, "guest_dialogue_transport_" + Guid.NewGuid().ToString("N"),
                out var transportErrors, transportPayload, capturedRenewal);
            var transportTerms = TryParseJsonObject(ReadString(transportRecord, "termsJson", ""));
            check("native_action_transport_keeps_exact_terms_and_revision", transportErrors.Count == 0
                && ReadString(transportRecord, "type", "") == "RegularRenewTemporaryPartyGuest"
                && ReadString(transportRecord, "actorHeroStringId", "") == transportHeroId
                && ReadString(transportTerms, "agreementId", "") == "guest_fixture_agreement"
                && ReadInt(transportTerms, "expectedAgreementRevision", -1) == 3
                && ReadDouble(transportTerms, "durationDays", 0) == 20d,
                TestDict("record", transportRecord, "errors", transportErrors));
            foreach (string phase in new[] { "Returning", "Completed", "Departing", "AwaitingStart" })
            {
                native["phase"] = phase;
                check("renewal_not_eligible_" + phase,
                    !DialoguePlannerCandidateEligible("renew_temporary_party_guest", routingPayload, routingHero, renewalGate, capturedRenewal), null);
            }
            native["phase"] = "ReviewDue";
            native["inMainParty"] = false;
            check("absent_guest_cannot_renew", !DialoguePlannerCandidateEligible("renew_temporary_party_guest",
                routingPayload, routingHero, renewalGate, capturedRenewal), null);
            native["inMainParty"] = true;
            native["observedWorldDay"] = 109d;
            check("stale_context_cannot_renew", !DialoguePlannerCandidateEligible("renew_temporary_party_guest",
                routingPayload, routingHero, renewalGate, capturedRenewal), null);
            native["observedWorldDay"] = 110.1d;
            native["reviewActionStatus"] = "Failed";
            native["reviewActionMessage"] = "This noble already has an active temporary-party agreement.";
            check("native_failure_grounded_in_next_turn", BuildTemporaryGuestDialoguePromptBlock(routingPayload, heroId)
                .Contains("This noble already has an active temporary-party agreement."), null);
            native["phase"] = "Active";

            string campaign = "guest_dialogue_test_" + Guid.NewGuid().ToString("N");
            CharactersService.UpsertCharacterProfile(campaign, new Dictionary<string, object>(PromptParityProfile()) { ["heroStringId"] = heroId });
            var empty = new Dictionary<string, object>();
            var lines = new List<Dictionary<string, object>>();
            var dialogueEnvelope = BuildDialoguePromptEnvelope(campaign, heroId, "Fixture Speaker", "Traveler", "Traveler",
                "Farewell.", "Phycaon", PromptParityProfile(), PromptParityCharacteristics(), PromptParityState(), empty, empty,
                lines, lines, lines, lines, PromptParityIdentity(), payload, "", "");
            string dialoguePrompt = Json.Serialize(dialogueEnvelope.Messages);
            check("production_dialogue_envelope_has_native_agreement", dialoguePrompt.Contains("guest_fixture_agreement")
                && dialoguePrompt.Contains("end_temporary_party_guest"), null);
            payload["mode"] = "party_chat";
            var motive = TestDict("sanitizedState", PromptParityState(), "prompt", "", "relationshipNpcToTarget", empty, "relationshipNpcToSpouse", empty);
            var eventEnvelope = BuildEventPromptEnvelope(campaign, "fixture_party", heroId, "Fixture Speaker", "Traveler", "Traveler",
                "Farewell.", "Phycaon", payload, PromptParityProfile(), PromptParityCharacteristics(), PromptParityState(), empty, empty,
                lines, lines, lines, lines, PromptParityIdentity(), "", "", motive);
            check("production_party_envelope_has_native_agreement", Json.Serialize(eventEnvelope.Messages).Contains("guest_fixture_agreement"), null);
            native["heroId"] = "fixture_other";
            var foreignEnvelope = BuildEventPromptEnvelope(campaign, "fixture_party", heroId, "Fixture Speaker", "Traveler", "Traveler",
                "Farewell.", "Phycaon", payload, PromptParityProfile(), PromptParityCharacteristics(), PromptParityState(), empty, empty,
                lines, lines, lines, lines, PromptParityIdentity(), "", "", motive);
            check("production_party_envelope_excludes_other_guest", !Json.Serialize(foreignEnvelope.Messages).Contains("guest_fixture_agreement"), null);
            native["heroId"] = heroId;

            int repairCalls = 0;
            bool repairHasNative = false;
            Func<Dictionary<string, object>, Dictionary<string, object>> acceptedRepair = request =>
            {
                repairCalls++;
                repairHasNative = Json.Serialize(ReadDictionaryList(request, "messages")).Contains("guest_fixture_agreement");
                return TestDict("ok", true, "content", Json.Serialize(reply("I will leave your party. Thank you for the outing.", accepted)));
            };
            var requestStub = TestDict("requestType", "dialogue", "maxTokens", 3000);
            var original = reply(captured, uncommitted);
            var repaired = RetryRoleplayContinuityViolation(TestDict("ok", true, "content", Json.Serialize(original)), requestStub,
                payload, PromptParityIdentity(), lines, campaign, "guest-accepted", "dialogue", heroId, "Fixture Speaker", "Traveler", "", acceptedRepair);
            var repairedParsed = TryParseJsonObject(ReadString(repaired, "content", ""));
            check("real_repair_is_bounded_and_native_informed", repairCalls == 1 && repairHasNative, repaired);
            check("real_repair_opens_departure_gate", ReadBool(repaired, "ok", false)
                && ActionPipelineService.ActionGateShouldPlan(ReadDictionary(repairedParsed, "actionGate")), repaired);
            var clarified = RetryRoleplayContinuityViolation(TestDict("ok", true, "content", Json.Serialize(original)), requestStub,
                payload, PromptParityIdentity(), lines, campaign, "guest-clarified", "party_chat", heroId, "Fixture Speaker", "Traveler", "",
                request => TestDict("ok", true, "content", Json.Serialize(reply("I will remain with your party. We can speak again later.", uncommitted))));
            check("real_repair_may_clarify_without_departure", ReadBool(clarified, "ok", false)
                && !ActionPipelineService.ActionGateShouldPlan(ReadDictionary(TryParseJsonObject(ReadString(clarified, "content", "")), "actionGate")), clarified);
            var unresolved = RetryRoleplayContinuityViolation(TestDict("ok", true, "content", Json.Serialize(original)), requestStub,
                payload, PromptParityIdentity(), lines, campaign, "guest-unresolved", "dialogue", heroId, "Fixture Speaker", "Traveler", "",
                request => TestDict("ok", true, "content", Json.Serialize(original)));
            var unresolvedVisible = TryParseJsonObject(ReadString(unresolved, "content", ""));
            check("unresolved_mechanical_contradiction_marked_without_departure", ReadBool(unresolved, "ok", false)
                && ReadBool(unresolved, "visibleRepairFailure", false)
                && ReadString(unresolvedVisible, "reply", "").EndsWith(".,", StringComparison.Ordinal)
                && !ActionPipelineService.ActionGateShouldPlan(ReadDictionary(unresolvedVisible, "actionGate"))
                && ReadDictionaryList(unresolvedVisible, "continuityWrites").Count == 0
                && !ReadBool(ReadDictionary(unresolvedVisible, "conversationAgencyReceipt"), "ok", true), unresolved);
            // The existing Lab owns this unique fixture campaign and isolated storage lifecycle.
            return results;
        }
    }
}
