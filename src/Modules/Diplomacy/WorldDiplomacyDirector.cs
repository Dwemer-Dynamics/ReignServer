using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Reign.Core.Contracts.Diplomacy;

namespace ReignServer
{
    internal static partial class DiplomacyService
    {
        private const int DirectorCampaignDaysPerYear = 126;
        private const int DirectorEvaluationIntervalDays = 3;
        private const double AutonomousWorldStartupGraceDays = 5d;
        private const double DirectorOpposedBaseline = 0.005d;
        private const double DirectorNeutralBaseline = 0.015d;
        private const double DirectorAlignedBaseline = 0.03d;
        private const double DirectorOpportunityCeiling = 0.06d;
        private const double DirectorPeaceCeiling = 0.12d;
        private static readonly string[] DirectorCourtVirtueKeys =
        {
            "compassion", "boldness", "honor", "loyalty", "responsibility", "courage", "judgment"
        };
        internal static readonly HashSet<string> DirectorSupportedCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "declare_war", "make_peace", "offer_tribute_peace", "record_promise", "demand_reparations_peace",
            "demand_settlement_peace", "demand_surrender_peace", "sign_trade_agreement", "sign_non_aggression_pact",
            "sign_alliance", "sign_defensive_pact", "break_treaty", "exchange_prisoners", "ransom_package",
            "hostage_guarantee", "war_indemnity", "recognize_conquest", "return_occupied_settlement",
            "demilitarized_border", "caravan_protection_agreement", "supply_agreement", "loan_or_subsidy", "pay_to_stay_neutral",
            "pay_to_join_war", "guarantee_independence", "protectorate_or_vassalage", "diplomatic_package"
        };

        private static readonly HashSet<string> DirectorUnilateralCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "declare_war", "break_treaty"
        };

        private static readonly Dictionary<string, HashSet<string>> DirectorIntentCommands = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["expansion"] = new HashSet<string>(new[] { "declare_war", "break_treaty", "demand_reparations_peace", "demand_settlement_peace", "demand_surrender_peace", "war_indemnity", "pay_to_join_war", "protectorate_or_vassalage", "diplomatic_package" }, StringComparer.OrdinalIgnoreCase),
            ["prosperity"] = new HashSet<string>(new[] { "sign_trade_agreement", "caravan_protection_agreement", "supply_agreement", "loan_or_subsidy", "pay_to_stay_neutral", "ransom_package", "diplomatic_package" }, StringComparer.OrdinalIgnoreCase),
            ["security"] = new HashSet<string>(new[] { "record_promise", "sign_non_aggression_pact", "sign_alliance", "sign_defensive_pact", "hostage_guarantee", "guarantee_independence", "diplomatic_package" }, StringComparer.OrdinalIgnoreCase),
            ["peace"] = new HashSet<string>(new[] { "make_peace", "offer_tribute_peace", "demand_reparations_peace", "demand_settlement_peace", "demand_surrender_peace", "exchange_prisoners", "ransom_package", "war_indemnity", "recognize_conquest", "return_occupied_settlement", "demilitarized_border", "diplomatic_package" }, StringComparer.OrdinalIgnoreCase)
        };

        internal static Dictionary<string, object> EvaluateWorldDiplomacy(Dictionary<string, object> payload)
        {
            payload = payload ?? new Dictionary<string, object>();
            string campaignId = ReadString(payload, "campaignId", "default");
            string timelineId = ReadString(payload, "timelineId", "main");
            double worldDay = ReadDouble(payload, "worldDay", 0d);
            int day = (int)Math.Floor(worldDay);
            Dictionary<string, object> startupGrace = BuildAutonomousWorldStartupGrace(payload);
            if (ReadBool(startupGrace, "locked", false))
            {
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["status"] = "startup_grace_period",
                    ["worldDay"] = worldDay,
                    ["startupGrace"] = startupGrace
                };
            }
            bool retryFailedEvaluation = ReadBool(payload, "retryFailedEvaluation", false);
            bool debugInitiativeTest = ReadBool(payload, "debugInitiativeTest", false);
            string debugCommandId = debugInitiativeTest ? ReadFirstString(payload, "commandId", "debugCommandId") : string.Empty;
            string playerKingdomId = ReadString(payload, "playerKingdomId", "");
            List<Dictionary<string, object>> kingdoms = ReadDictionaryList(payload, "kingdoms");
            IngestNativeDiplomacyRelationshipState(payload);
            if (kingdoms.Count < 2)
            {
                return DirectorError("World diplomacy requires at least two live kingdoms in the snapshot.");
            }
            AttachDirectorRulerAttitudes(campaignId, timelineId, worldDay, kingdoms);

            Dictionary<string, object> settings = SettingsService.LoadSettings();
            string diplomacyApiUrl = LlmProviderService.LlmApiUrl(settings);
            bool localDiplomacyEndpoint = diplomacyApiUrl.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) >= 0
                || diplomacyApiUrl.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) >= 0;
            if (string.IsNullOrWhiteSpace(diplomacyApiUrl) || string.IsNullOrWhiteSpace(ActionPipelineService.ModelForRequest(settings, "diplomacy")))
            {
                return DirectorError("The diplomacy AI route is not configured. Check the API URL and Diplomacy Model in the Reign server control center.");
            }
            if (!LlmProviderService.UsesCodexSubscription(settings) && !localDiplomacyEndpoint && !SettingsService.ProviderKeyConfigured(settings, SettingsService.LlmApiKeySlot(settings)))
            {
                return DirectorError("The main LLM API key is not configured. Add the key in DwemerDistro Global API Keys, then run Test LLM Key in the Reign Control Center.");
            }

            Dictionary<string, object> state;
            lock (Program.FileLock)
            {
                state = ReadDirectorState(campaignId);
                int lastEvaluatedDay = ReadInt(state, "lastEvaluatedDay", int.MinValue);
                if (!debugInitiativeTest && lastEvaluatedDay == day && !retryFailedEvaluation)
                {
                    return new Dictionary<string, object> { ["ok"] = true, ["status"] = "already_evaluated", ["worldDay"] = worldDay };
                }

                if (!debugInitiativeTest) state["lastEvaluatedDay"] = day;
                UpdateDirectorWarStates(state, payload, worldDay);
                WriteDirectorState(campaignId, state);
            }
            payload["recentDiplomaticEvents"] = ReadDiplomaticEventQueue(campaignId)
                .Where(IsPublicDirectorAnnouncement)
                .OrderByDescending(x => ReadDouble(x, "worldDay", 0d))
                .Take(30)
                .Select(x => (object)PublicDirectorEventMemory(x))
                .ToList();
            payload["nationalPowerAssessments"] = BuildNationalPowerAssessments(payload, state);

            if (!debugInitiativeTest && ReadInt(state, "lastResolvedDay", int.MinValue) == day)
            {
                return new Dictionary<string, object> { ["ok"] = true, ["status"] = "daily_event_cap_reached", ["worldDay"] = worldDay };
            }

            Dictionary<string, object> relationshipSelected =
                !debugInitiativeTest && !ReadBool(payload, "skipRelationshipOpportunity", false)
                    ? SelectRulerDiplomacyOpportunity(campaignId, timelineId,
                        worldDay, kingdoms, state)
                    : null;

            int lastInitiativeEvaluationDay = ReadInt(state, "lastInitiativeEvaluationDay", int.MinValue);
            bool normalEvaluationDue = debugInitiativeTest || retryFailedEvaluation
                || lastInitiativeEvaluationDay == int.MinValue
                || day - lastInitiativeEvaluationDay >= DirectorEvaluationIntervalDays;
            Dictionary<string, object> politicalPressureSelected =
                relationshipSelected == null && !debugInitiativeTest && normalEvaluationDue
                    ? SelectPoliticalPressureOpportunity(campaignId, timelineId,
                        worldDay, kingdoms, state)
                    : null;
            if (relationshipSelected == null && politicalPressureSelected == null
                && !debugInitiativeTest && !retryFailedEvaluation && !normalEvaluationDue)
            {
                return new Dictionary<string, object> { ["ok"] = true, ["status"] = "waiting_for_evaluation_window", ["worldDay"] = worldDay };
            }
            if (!debugInitiativeTest && relationshipSelected == null)
            {
                state["lastInitiativeEvaluationDay"] = day;
                SaveDirectorState(campaignId, state);
            }

            List<Dictionary<string, object>> eligibleKingdoms = kingdoms
                .Where(x => !ReadBool(x, "isPlayerKingdom", false))
                .Where(x => !string.Equals(ReadString(x, "kingdomId", ""), playerKingdomId, StringComparison.OrdinalIgnoreCase))
                .Where(x => !string.IsNullOrWhiteSpace(ReadString(x, "leaderHeroId", "")))
                .ToList();
            if (debugInitiativeTest)
            {
                string selectedRulerId = ReadString(payload, "debugSelectedRulerId", "");
                eligibleKingdoms = eligibleKingdoms
                    .Where(x => string.Equals(ReadString(x, "leaderHeroId", ""), selectedRulerId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            List<Dictionary<string, object>> initiativeAttempts;
            Dictionary<string, object> selected;
            if (relationshipSelected != null)
            {
                selected = relationshipSelected;
                initiativeAttempts = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["source"] = "ruler_relationship_breakthrough",
                        ["opportunityId"] = ReadString(selected, "relationshipOpportunityId", ""),
                        ["polarity"] = ReadString(selected, "relationshipPolarity", ""),
                        ["threshold"] = ReadInt(selected, "relationshipThreshold", 0),
                        ["passed"] = true
                    }
                };
            }
            else if (politicalPressureSelected != null)
            {
                selected = politicalPressureSelected;
                initiativeAttempts = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["source"] = "political_pressure",
                        ["directionId"] = ReadString(selected,
                            "politicalPressureId", ""),
                        ["polarity"] = ReadString(selected,
                            "politicalPressurePolarity", ""),
                        ["pressure"] = ReadInt(selected,
                            "politicalPressureValue", 0),
                        ["channel"] = ReadString(selected,
                            "politicalPressureChannel", ""),
                        ["chance"] = ReadDouble(selected, "finalChance", 0d),
                        ["roll"] = ReadDouble(selected, "roll", 0d),
                        ["passed"] = true
                    }
                };
            }
            else
            {
                selected = SelectDirectorRuler(campaignId, day, worldDay,
                    eligibleKingdoms, payload, state,
                    debugInitiativeTest ? debugCommandId : string.Empty,
                    out initiativeAttempts);
            }
            if (selected == null)
            {
                Dictionary<string, object> noInitiative = new Dictionary<string, object> { ["ok"] = true, ["status"] = debugInitiativeTest ? "no_initiative" : "no_ruler_eligible", ["worldDay"] = worldDay };
                if (debugInitiativeTest)
                {
                    Dictionary<string, object> testedRuler = eligibleKingdoms.FirstOrDefault();
                    noInitiative["debugInitiativeTest"] = true;
                    noInitiative["idempotent"] = false;
                    noInitiative["actorKingdomName"] = ReadString(testedRuler, "name", "Unknown realm");
                    noInitiative["rulerName"] = ReadString(testedRuler, "leaderName", "Unknown ruler");
                    noInitiative["initiativeAttempts"] = initiativeAttempts;
                }
                WorldSimulationService.RecordWorldTestDiplomacyEvaluation(campaignId, timelineId, day,
                    ReadString(noInitiative, "status", "no_ruler_eligible"),
                    initiativeAttempts.Count, false, false);
                return noInitiative;
            }

            Dictionary<string, object> ruler = ReadDictionary(selected, "ruler") ?? new Dictionary<string, object>();
            string mode = ReadString(selected, "mode", "expansion");
            string fixedTargetId = ReadString(selected, "targetKingdomId", "");
            string relationshipOpportunityId = ReadString(selected,
                "relationshipOpportunityId", "");
            string relationshipPolarity = ReadString(selected,
                "relationshipPolarity", "");
            string politicalPressureId = ReadString(selected,
                "politicalPressureId", "");
            string politicalPressurePolarity = ReadString(selected,
                "politicalPressurePolarity", "");
            if (!string.IsNullOrWhiteSpace(relationshipOpportunityId))
            {
                payload["requiredRelationshipPolarity"] = relationshipPolarity;
                payload["relationshipOpportunityId"] = relationshipOpportunityId;
            }
            if (!string.IsNullOrWhiteSpace(politicalPressureId))
            {
                payload["requiredPoliticalPressurePolarity"] = politicalPressurePolarity;
                payload["politicalPressureId"] = politicalPressureId;
                payload["politicalPressureValue"] = ReadInt(selected,
                    "politicalPressureValue", 0);
                payload["politicalPressureChannel"] = ReadString(selected,
                    "politicalPressureChannel", "");
            }
            Dictionary<string, object> rulerState = GetDirectorRulerState(state, ruler, worldDay);
            Dictionary<string, object> traits = LoadDirectorTraits(campaignId, ruler);
            Dictionary<string, object> decision = AskRulerForDiplomaticDecision(campaignId, payload, ruler, traits, rulerState, mode, fixedTargetId);
            if (!ReadBool(decision, "ok", false))
            {
                Dictionary<string, object> failure = DirectorModelFailure(decision,
                    "The diplomacy model did not return a usable decision.", debugInitiativeTest);
                if (ReadString(failure, "status", "") != LlmProviderService.ProviderQueueTimeoutCode)
                    WorldSimulationService.RecordWorldTestDiplomacyEvaluation(campaignId, timelineId, day,
                        "model_failure", initiativeAttempts.Count, true, true,
                        new Dictionary<string, object> { ["intent"] = mode });
                return failure;
            }

            Dictionary<string, object> parsed = ReadDictionary(decision, "decision");
            UpdateDirectorAgenda(rulerState, parsed, worldDay);
            string decisionKind = ReadString(parsed, "decision", "none").Trim().ToLowerInvariant();
            if (decisionKind == "none")
            {
                if (!string.IsNullOrWhiteSpace(relationshipOpportunityId))
                {
                    FinishRelationshipOpportunity(campaignId, timelineId,
                        relationshipOpportunityId, worldDay, "consumed",
                        "no_credible_action", "");
                }
                if (!string.IsNullOrWhiteSpace(politicalPressureId))
                {
                    Dictionary<string, object> pressureTarget = FindDirectorKingdom(
                        payload, fixedTargetId);
                    RecordPoliticalPressureNoAction(campaignId, timelineId,
                        worldDay, ruler, pressureTarget, politicalPressureId,
                        "The ruler found no credible action matching the court's political pressure.");
                }
                rulerState["lastConsideredDay"] = worldDay;
                SaveDirectorState(campaignId, state);
                WorldSimulationService.RecordWorldTestDiplomacyEvaluation(campaignId, timelineId, day,
                    "ruler_chose_no_action", initiativeAttempts.Count, true, false,
                    new Dictionary<string, object>
                    {
                        ["intent"] = mode,
                        ["actorKingdom"] = ReadString(ruler, "kingdomId", ReadString(ruler, "name", ""))
                    });
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["status"] = "ruler_chose_no_action",
                    ["rulerId"] = ReadString(ruler, "leaderHeroId", ""),
                    ["rulerName"] = ReadString(ruler, "leaderName", ""),
                    ["actorKingdomName"] = ReadString(ruler, "name", ""),
                    ["debugInitiativeTest"] = debugInitiativeTest,
                    ["initiativeAttempts"] = initiativeAttempts
                };
            }

            Dictionary<string, object> candidate = BuildDirectorCandidate(parsed, ruler);
            candidate["timelineId"] = timelineId;
            candidate["intentFamily"] = mode;
            if (!string.IsNullOrWhiteSpace(relationshipOpportunityId))
            {
                candidate["relationshipOpportunityId"] = relationshipOpportunityId;
                candidate["requiredPolarity"] = relationshipPolarity;
                candidate["relationshipThreshold"] = ReadInt(selected,
                    "relationshipThreshold", 0);
            }
            if (!string.IsNullOrWhiteSpace(politicalPressureId))
            {
                candidate["politicalPressureId"] = politicalPressureId;
                candidate["politicalPressureValue"] = ReadInt(selected,
                    "politicalPressureValue", 0);
                candidate["politicalPressureChannel"] = ReadString(selected,
                    "politicalPressureChannel", "");
                candidate["requiredPolarity"] = politicalPressurePolarity;
            }
            candidate["initiativeDiagnostics"] = new Dictionary<string, object>
            {
                ["family"] = mode,
                ["traitGroupScore"] = ReadDouble(selected, "traitGroupScore", 50d),
                ["traitGroupInputs"] = ReadDictionary(selected, "traitGroupInputs") ?? new Dictionary<string, object>(),
                ["personalityBaseline"] = ReadDouble(selected, "personalityBaseline", 0d),
                ["opportunity"] = ReadDouble(selected, "opportunity", 0d),
                ["finalChance"] = ReadDouble(selected, "finalChance", 0d),
                ["roll"] = ReadDouble(selected, "roll", 0d),
                ["priority"] = ReadDouble(selected, "priority", 0d)
            };
            List<string> errors = ValidateDirectorCandidate(candidate, payload, playerKingdomId, mode, fixedTargetId);
            if (ShouldFallbackPoliticalPressurePeace(candidate, mode, errors))
            {
                candidate = BuildPoliticalPressurePeaceFallback(candidate, ruler,
                    FindDirectorKingdom(payload, fixedTargetId));
                errors = ValidateDirectorCandidate(candidate, payload,
                    playerKingdomId, mode, fixedTargetId);
            }
            string proposedTargetId = ReadFirstString(candidate, "targetKingdomId", "targetKingdomStringId");
            Dictionary<string, object> pairCooldowns = ReadDictionary(rulerState, "pairCooldowns") ?? new Dictionary<string, object>();
            if (ReadDouble(pairCooldowns, proposedTargetId, 0d) > worldDay)
            {
                errors.Add("the ruler-target pair is still on diplomatic cooldown");
            }
            if (errors.Count > 0)
            {
                WriteDirectorAudit(campaignId, "candidate_rejected", ruler, candidate, errors);
                if (!string.IsNullOrWhiteSpace(relationshipOpportunityId))
                {
                    FinishRelationshipOpportunity(campaignId, timelineId,
                        relationshipOpportunityId, worldDay, "consumed",
                        "no_credible_action", "");
                }
                if (!string.IsNullOrWhiteSpace(politicalPressureId))
                {
                    Dictionary<string, object> pressureTarget = FindDirectorKingdom(
                        payload, fixedTargetId);
                    RecordPoliticalPressureNoAction(campaignId, timelineId,
                        worldDay, ruler, pressureTarget, politicalPressureId,
                        "No executable action matched the pressure and current strategic constraints.");
                }
                return DirectorRejected("invalid_candidate_ignored", errors);
            }

            string command = ReadString(candidate, "command", "");
            Dictionary<string, object> target = FindDirectorKingdom(payload, ReadString(candidate, "targetKingdomId", ""));
            ApplyDirectorTargetIdentity(candidate, target);
            candidate["actorEffectiveAttitude"] =
                FindDirectorRulerAttitude(ruler, target);
            candidate["targetEffectiveAttitude"] =
                FindDirectorRulerAttitude(target, ruler);
            bool targetIsPlayer = ReadBool(target, "isPlayerKingdom", false)
                || string.Equals(ReadString(target, "kingdomId", ""), playerKingdomId, StringComparison.OrdinalIgnoreCase);
            bool accepted = DirectorUnilateralCommands.Contains(command);
            string targetReason = string.Empty;
            string targetStatement = string.Empty;
            string initiatorStatement = string.Empty;
            Dictionary<string, object> finalCandidate = candidate;
            Dictionary<string, object> executionCandidate = candidate;
            Dictionary<string, object> executingRuler = ruler;
            string initiatorAnswerReason = string.Empty;
            string counterofferFailure = string.Empty;
            string negotiationOutcome = accepted ? "unilateral" : "refused";

#if REIGN_EXCLUDE_COURT
            if (!DirectorUnilateralCommands.Contains(command) && targetIsPlayer)
            {
                return DirectorRejected("player_target_excluded_without_court", new List<string> { "Player-kingdom diplomacy proposals require the excluded Court system." });
            }
#else
            if (!DirectorUnilateralCommands.Contains(command) && targetIsPlayer)
            {
                Dictionary<string, object> normalizationPayload = BuildDirectorNormalizationPayload(payload, ruler);
                Dictionary<string, object> pendingAction = ActionPipelineService.NormalizeActionCommand(candidate, campaignId, out errors, normalizationPayload, ReadString(candidate, "publicReason", ""));
                if (pendingAction == null || errors.Count > 0)
                {
                    WriteDirectorAudit(campaignId, "player_proposal_normalization_failed", ruler, candidate, errors);
                    return DirectorValidationRejected("player_proposal_normalization_failed", errors);
                }
                pendingAction["source"] = "player_court_diplomacy_proposal";
                pendingAction["requiresAcceptance"] = false;
                string matterId = QueuePlayerDiplomacyCourtMatter(campaignId, payload, ruler, target, candidate, pendingAction);
                ApplyDirectorCooldowns(state, rulerState, candidate, false, worldDay);
                state["lastResolvedDay"] = day;
                SaveDirectorState(campaignId, state);
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["status"] = "proposal_queued_for_player_court",
                    ["matterId"] = matterId,
                    ["accepted"] = false,
                    ["outcome"] = "awaiting_player"
                };
            }
#endif

            if (!DirectorUnilateralCommands.Contains(command))
            {
                Dictionary<string, object> response = AskRulerToRespond(
                    campaignId, payload, ruler, target, candidate, mode, false,
                    deferOnProviderQueueTimeout: true);
                if (!ReadBool(response, "ok", false))
                {
                    return DirectorModelFailure(response, "The responding diplomacy model failed.", debugInitiativeTest);
                }

                Dictionary<string, object> answer = ReadDictionary(response, "response");
                string answerKind = ReadString(answer, "response", "refuse").Trim().ToLowerInvariant();
                targetReason = RequirePublicReason(answer, ReadString(target, "leaderName", "The responding ruler") + " declined without offering a public explanation.");
                if (answerKind != "counter")
                {
                    string reportedAnswerKind = answerKind;
                    accepted = ResolveAllianceAcceptance(campaignId, worldDay, payload, ruler, target, candidate, answer, false, out Dictionary<string, object> acceptanceAudit);
                    AddAllianceAcceptanceAudit(candidate, acceptanceAudit);
                    answerKind = accepted ? "accept" : "refuse";
                    negotiationOutcome = accepted ? "accepted" : "deterministic_willingness_failed";
                    targetStatement = SelectDiplomaticOutcomeReason(answer, reportedAnswerKind, accepted, "", "");
                    targetReason = SelectDiplomaticOutcomeReason(answer, reportedAnswerKind,
                        accepted,
                        ReadString(target, "leaderName", "The responding ruler") + " accepted after weighing the relationship, strategy, and executable terms.",
                        IsDirectorAllianceProposal(candidate)
                            ? "The balance of power and the offered terms did not justify an alliance."
                            : ReadString(target, "leaderName", "The responding ruler") + " declined after the final willingness roll did not support an agreement.");
                }
                if (answerKind == "counter")
                {
                    finalCandidate = ApplyCounteroffer(candidate, answer);
                    targetReason = ReadString(finalCandidate, "counterPublicReason", "");
                    targetStatement = RequirePublicReason(answer, "");
                    errors = ValidateDirectorCounteroffer(finalCandidate, ruler, target,
                        payload, playerKingdomId, mode, fixedTargetId, out executionCandidate);
                    if (!ReferenceEquals(executionCandidate, finalCandidate))
                        executingRuler = target;
                    if (errors.Count > 0)
                    {
                        accepted = false;
                        negotiationOutcome = "counteroffer_invalid";
                        counterofferFailure = InvalidCounterofferPublicReason(finalCandidate, errors);
                    }
                    else
                    {
                        Dictionary<string, object> finalResponse =
                            AskRulerToRespond(campaignId, payload, target,
                                ruler, executionCandidate, mode, true,
                                deferOnProviderQueueTimeout: true,
                                tributeInOpening: HasDirectorRecurringTribute(candidate));
                        if (!ReadBool(finalResponse, "ok", false))
                        {
                            return DirectorModelFailure(finalResponse,
                                "The initiating ruler could not answer the counteroffer.", debugInitiativeTest);
                        }

                        Dictionary<string, object> finalAnswer =
                            ReadDictionary(finalResponse, "response");
                        string reportedFinalAnswerKind = ReadString(finalAnswer,
                            "response", "refuse").Trim().ToLowerInvariant();
                        accepted = ResolveAllianceAcceptance(campaignId,
                            worldDay, payload, target, ruler,
                            finalCandidate, finalAnswer, true,
                            out Dictionary<string, object> acceptanceAudit);
                        AddAllianceAcceptanceAudit(finalCandidate,
                            acceptanceAudit);
                        negotiationOutcome = accepted
                            ? "counteroffer_accepted" : "counteroffer_refused";
                        initiatorStatement = SelectDiplomaticOutcomeReason(finalAnswer,
                            reportedFinalAnswerKind, accepted, "", "");
                        initiatorAnswerReason =
                            SelectDiplomaticOutcomeReason(finalAnswer,
                                reportedFinalAnswerKind, accepted,
                                ReadString(ruler, "leaderName",
                                    "The proposing ruler")
                                    + " accepted the revised terms.",
                                ReadString(ruler, "leaderName",
                                    "The proposing ruler")
                                    + " declined the revised terms after the final willingness roll.");
                    }
                }
            }

            string actionId = string.Empty;
            Dictionary<string, object> normalized = null;
            if (accepted)
            {
                string actionReason = ReferenceEquals(executingRuler, ruler) && initiatorAnswerReason.Length > 0
                    ? initiatorAnswerReason
                    : ReadString(executionCandidate, "publicReason", "A ruler-driven diplomatic decision.");
                Dictionary<string, object> normalizationPayload = BuildDirectorNormalizationPayload(payload, executingRuler);
                normalized = ActionPipelineService.NormalizeActionCommand(executionCandidate, campaignId,
                    out errors, normalizationPayload, actionReason);
                if (normalized == null || errors.Count > 0)
                {
                    WriteDirectorAudit(campaignId, "normalization_failed", executingRuler, executionCandidate, errors);
                    return DirectorValidationRejected("accepted_action_normalization_failed", errors);
                }

                normalized["source"] = "world_diplomacy_director";
                if (ReadDictionary(ReadDictionary(finalCandidate, "terms"), "marriageTerms") != null)
                    normalized[RelationshipsService.DiplomaticMarriageOriginTimelineField] = timelineId;
                normalized["reason"] = actionReason;
                normalized["requiresAcceptance"] = false;
                normalized["serverActionId"] = ReadString(normalized, "actionId", Guid.NewGuid().ToString("N"));
                actionId = ReadString(normalized, "serverActionId", "");
            }

            Dictionary<string, object> diplomaticEvent = BuildDiplomaticEvent(
                campaignId, worldDay, ruler, target, candidate, finalCandidate,
                accepted, negotiationOutcome, targetReason, actionId, initiatorAnswerReason,
                counterofferFailure, !ReferenceEquals(executionCandidate, finalCandidate),
                targetStatement, initiatorStatement, payload);
            if (debugInitiativeTest)
            {
                diplomaticEvent["debugCommandId"] = debugCommandId;
                diplomaticEvent["debugMcmTest"] = true;
            }
            // Put the pending dispatch on file before the client can report its action.
            QueueDiplomaticEvent(campaignId, diplomaticEvent);
            if (normalized != null) ActionPipelineService.QueueAction(campaignId, normalized);
            RecordRulerDiplomacyEventActivity(campaignId, diplomaticEvent,
                "proposal_response", accepted ? "accepted" : "refused");
            if (!accepted && string.IsNullOrWhiteSpace(politicalPressureId))
                ApplyDiplomaticRefusalRelationshipFeedback(campaignId, diplomaticEvent);
            if (!string.IsNullOrWhiteSpace(relationshipOpportunityId))
                FinishRelationshipOpportunity(campaignId, timelineId,
                    relationshipOpportunityId, worldDay, "consumed",
                    accepted ? "action_resolved" : "proposal_refused", actionId);
            if (!string.IsNullOrWhiteSpace(politicalPressureId))
                CompletePoliticalPressureDiplomacy(campaignId, timelineId,
                    worldDay, ruler, target, politicalPressureId, accepted,
                    actionId, ReadString(diplomaticEvent, "eventId", ""),
                    negotiationOutcome);
            ApplyDirectorCooldowns(state, rulerState, finalCandidate, accepted, worldDay);
            state["lastResolvedDay"] = day;
            SaveDirectorState(campaignId, state);
            Dictionary<string, object> result = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["status"] = accepted ? "action_queued" : "proposal_refused",
                ["eventId"] = ReadString(diplomaticEvent, "eventId", ""),
                ["actionId"] = actionId,
                ["accepted"] = accepted,
                ["outcome"] = negotiationOutcome
            };
            if (debugInitiativeTest)
            {
                result["debugInitiativeTest"] = true;
                result["idempotent"] = false;
                result["command"] = ReadString(finalCandidate, "command", "");
                result["actionLabel"] = DirectorEventTitle(ReadString(finalCandidate, "command", ""), accepted);
                result["actorKingdomName"] = ReadString(ruler, "name", "");
                result["targetKingdomName"] = ReadString(target, "name", "");
                result["rulerName"] = ReadString(ruler, "leaderName", "");
                result["initiativeAttempts"] = initiativeAttempts;
                if (normalized != null) result["record"] = normalized;
            }
            WorldSimulationService.RecordWorldTestDiplomacyEvaluation(campaignId, timelineId, day,
                ReadString(result, "status", ""), initiativeAttempts.Count, true, false,
                new Dictionary<string, object>
                {
                    ["intent"] = mode,
                    ["command"] = ReadString(finalCandidate, "command", ""),
                    ["outcome"] = negotiationOutcome,
                    ["actorKingdom"] = ReadString(ruler, "kingdomId", ReadString(ruler, "name", "")),
                    ["targetKingdom"] = ReadString(target, "kingdomId", ReadString(target, "name", ""))
                });
            return result;
        }

        internal static Dictionary<string, object> BuildAutonomousWorldStartupGrace(
            Dictionary<string, object> payload)
        {
            payload = payload ?? new Dictionary<string, object>();
            double worldDay = ReadDouble(payload, "worldDay", 0d);
            double originDay = ReadDouble(payload, "campaignStartDay", -1d);
            bool hasOrigin = originDay >= 0d && originDay <= worldDay + 0.0001d;
            double elapsed = hasOrigin
                ? Math.Max(0d, worldDay - originDay)
                : AutonomousWorldStartupGraceDays;
            return new Dictionary<string, object>
            {
                ["policy"] = "reign_autonomous_world_day_5",
                ["originWorldDay"] = hasOrigin ? originDay : -1d,
                ["unlockWorldDay"] = hasOrigin
                    ? originDay + AutonomousWorldStartupGraceDays : worldDay,
                ["elapsedCampaignDays"] = elapsed,
                ["graceDays"] = AutonomousWorldStartupGraceDays,
                ["locked"] = hasOrigin && elapsed + 0.0001d
                    < AutonomousWorldStartupGraceDays,
                ["legacyCompatible"] = !hasOrigin
            };
        }

        private static void AttachDirectorRulerAttitudes(string campaignId,
            string timelineId, double worldDay, List<Dictionary<string, object>> kingdoms)
        {
            using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
            {
                RelationshipsService.EnsureMbtiRelationshipSchema(connection);
                RelationshipsService.EnsureWorldRelationshipSchema(connection);
                var rulers = kingdoms.Select(k=>ReadString(k,"leaderHeroId","")).Where(id=>id.Length>0).ToArray();
                var houseDecisions = new ReputationService.HouseDecisionContext(connection,campaignId,timelineId,worldDay,rulers,false,
                    targets: rulers.SelectMany(observer=>kingdoms.Where(k=>ReadString(k,"leaderHeroId","")!=observer)
                        .Select(k=>new ReputationService.HouseDecisionTarget(observer,ReadString(k,"rulingClanId",""),ReadString(k,"leaderHeroId","")))));
                foreach (Dictionary<string, object> observer in kingdoms)
                {
                    string observerHeroId = ReadString(observer,
                        "leaderHeroId", "");
                    ArrayList attitudes = new ArrayList();
                    foreach (Dictionary<string, object> target in kingdoms)
                    {
                        if (ReferenceEquals(observer, target)) continue;
                        string targetHeroId = ReadString(target,
                            "leaderHeroId", "");
                        if (string.IsNullOrWhiteSpace(observerHeroId)
                            || string.IsNullOrWhiteSpace(targetHeroId))
                            continue;
                        Dictionary<string, object> attitude =
                            RelationshipsService.ResolveRulerDiplomaticAttitude(connection, campaignId,
                                timelineId, observerHeroId, targetHeroId,
                                "world_diplomacy");
                        attitude["targetKingdomId"] =
                            ReadString(target, "kingdomId", "");
                        attitude["allianceHouseAdjustment"] = houseDecisions.Adjustment(observerHeroId,
                            ReadString(target,"rulingClanId",""),targetHeroId);
                        attitudes.Add(attitude);
                    }
                    observer["rulerAttitudes"] = attitudes;
                }
            }
        }

        private static Dictionary<string, object> FindDirectorRulerAttitude(
            Dictionary<string, object> observer,
            Dictionary<string, object> target)
        {
            string targetId = ReadString(target, "kingdomId", "");
            return ReadDictionaryList(observer, "rulerAttitudes")
                .FirstOrDefault(item => ReadString(item, "targetKingdomId", "")
                    .Equals(targetId, StringComparison.OrdinalIgnoreCase))
                ?? new Dictionary<string, object>
                {
                    ["hasPair"] = false,
                    ["personalAffinity"] = 0,
                    ["targetPublicStanding"] = 0,
                    ["effectiveAttitude"] = 0,
                    ["publicStandingRevision"] = 0
                };
        }

        private static Dictionary<string, object> SelectDirectorRuler(string campaignId, int day, double worldDay, List<Dictionary<string, object>> kingdoms, Dictionary<string, object> payload, Dictionary<string, object> state, string rollSalt, out List<Dictionary<string, object>> attempts)
        {
            List<Dictionary<string, object>> candidates = new List<Dictionary<string, object>>();
            attempts = new List<Dictionary<string, object>>();
            foreach (Dictionary<string, object> ruler in kingdoms)
            {
            Dictionary<string, object> rulerState = GetDirectorRulerState(state, ruler, worldDay);
                rulerState["agendaNeedsRefresh"] = ReadBool(rulerState, "agendaNeedsRefresh", false) || worldDay - ReadDouble(rulerState, "agendaUpdatedDay", -1000d) >= 30d;
                if (worldDay < ReadDouble(rulerState, "cooldownUntilDay", 0d))
                {
                    continue;
                }

                Dictionary<string, object> traits = LoadDirectorTraits(campaignId, ruler);
                Dictionary<string, object> peaceAssessment = DirectorIntentAssessment("peace", traits);
                double peaceBaseline = DirectorPersonalityBaseline(ReadDouble(peaceAssessment, "score", 50d));
                foreach (string enemyId in ReadStringList(ruler, "enemies"))
                {
                    Dictionary<string, object> war = GetDirectorWarState(state, ReadString(ruler, "kingdomId", ""), enemyId);
                    double effectiveFatigue = EffectiveWarFatigue(ReadDouble(war, "fatigue", 0d));
                    double fatiguePressure = EconomyPeacePressure(effectiveFatigue, CurrentEconomicStress(ruler, worldDay),
                        string.Equals(ReadString(ruler, "civilWarOpponentKingdomId", ""), enemyId, StringComparison.OrdinalIgnoreCase));
                    double peaceChance = BlendDirectorChance(peaceBaseline, DirectorPeaceCeiling, fatiguePressure);
                    double roll = StableDirectorRoll(campaignId, day, ReadString(ruler, "leaderHeroId", "") + "|peace|" + enemyId + "|" + (rollSalt ?? string.Empty));
                    attempts.Add(DirectorInitiativeAttempt(ruler, "peace", enemyId, peaceAssessment, peaceBaseline, fatiguePressure, peaceChance, roll));
                    if (roll < peaceChance)
                    {
                        candidates.Add(new Dictionary<string, object>
                        {
                            ["ruler"] = ruler,
                            ["mode"] = "peace",
                            ["targetKingdomId"] = enemyId,
                            ["traitGroupScore"] = ReadDouble(peaceAssessment, "score", 50d),
                            ["traitGroupInputs"] = ReadDictionary(peaceAssessment, "contributors") ?? new Dictionary<string, object>(),
                            ["personalityBaseline"] = peaceBaseline,
                            ["opportunity"] = fatiguePressure,
                            ["finalChance"] = peaceChance,
                            ["roll"] = roll,
                            ["priority"] = DirectorCandidatePriority(peaceChance, DirectorPeaceCeiling, fatiguePressure, roll)
                        });
                    }
                }

                foreach (string family in new[] { "expansion", "prosperity", "security" })
                {
                    double opportunity = DirectorStrategicOpportunity(family, ruler, ReadDictionaryList(payload, "kingdoms"), payload);
                    if (opportunity < 0d) continue;
                    Dictionary<string, object> assessment = DirectorIntentAssessment(family, traits);
                    double baseline = DirectorPersonalityBaseline(ReadDouble(assessment, "score", 50d));
                    double chance = BlendDirectorChance(baseline, DirectorOpportunityCeiling, opportunity);
                    double roll = StableDirectorRoll(campaignId, day, ReadString(ruler, "leaderHeroId", "") + "|" + family + "|" + (rollSalt ?? string.Empty));
                    attempts.Add(DirectorInitiativeAttempt(ruler, family, string.Empty, assessment, baseline, opportunity, chance, roll));
                    if (roll < chance)
                    {
                        candidates.Add(new Dictionary<string, object>
                        {
                            ["ruler"] = ruler,
                            ["mode"] = family,
                            ["targetKingdomId"] = string.Empty,
                            ["traitGroupScore"] = ReadDouble(assessment, "score", 50d),
                            ["traitGroupInputs"] = ReadDictionary(assessment, "contributors") ?? new Dictionary<string, object>(),
                            ["personalityBaseline"] = baseline,
                            ["opportunity"] = opportunity,
                            ["finalChance"] = chance,
                            ["roll"] = roll,
                            ["priority"] = DirectorCandidatePriority(chance, DirectorOpportunityCeiling, opportunity, roll)
                        });
                    }
                }
            }

            return candidates.OrderByDescending(x => ReadDouble(x, "priority", 0d)).FirstOrDefault();
        }

        private static Dictionary<string, object> DirectorInitiativeAttempt(Dictionary<string, object> ruler, string family, string targetKingdomId,
            Dictionary<string, object> assessment, double baseline, double opportunity, double chance, double roll)
        {
            return new Dictionary<string, object>
            {
                ["rulerId"] = ReadString(ruler, "leaderHeroId", ""),
                ["rulerName"] = ReadString(ruler, "leaderName", ""),
                ["kingdomId"] = ReadString(ruler, "kingdomId", ""),
                ["family"] = family,
                ["targetKingdomId"] = targetKingdomId ?? string.Empty,
                ["traitGroupScore"] = ReadDouble(assessment, "score", 50d),
                ["traitGroupInputs"] = ReadDictionary(assessment, "contributors") ?? new Dictionary<string, object>(),
                ["personalityBaseline"] = baseline,
                ["opportunity"] = opportunity,
                ["finalChance"] = chance,
                ["roll"] = roll,
                ["passed"] = roll < chance
            };
        }

        private static double DirectorPersonalityBaseline(double score)
        {
            score = Clamp(0d, 100d, score);
            return score <= 50d
                ? DirectorOpposedBaseline + (DirectorNeutralBaseline - DirectorOpposedBaseline) * score / 50d
                : DirectorNeutralBaseline + (DirectorAlignedBaseline - DirectorNeutralBaseline) * (score - 50d) / 50d;
        }

        private static double DirectorIntentScore(string family, Dictionary<string, object> traits)
        {
            return ReadDouble(DirectorIntentAssessment(family, traits), "score", 50d);
        }

        private static Dictionary<string, object> DirectorIntentAssessment(string family, Dictionary<string, object> virtues)
        {
            Dictionary<string, object> contributors = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            double score = 0d;
            Action<string, double, bool> add = (key, weight, inverse) =>
            {
                double value = DirectorVirtue(virtues, key);
                double effectiveValue = inverse ? 100d - value : value;
                double contribution = weight * effectiveValue;
                score += contribution;
                contributors[key] = new Dictionary<string, object>
                {
                    ["value"] = value,
                    ["inverse"] = inverse,
                    ["effectiveValue"] = effectiveValue,
                    ["weight"] = weight,
                    ["contribution"] = contribution
                };
            };

            switch ((family ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "expansion":
                    add("compassion", 0.60d, true);
                    add("boldness", 0.20d, false);
                    add("courage", 0.20d, false);
                    break;
                case "prosperity":
                    add("judgment", 0.40d, false);
                    add("responsibility", 0.35d, false);
                    add("loyalty", 0.15d, false);
                    add("boldness", 0.10d, false);
                    break;
                case "security":
                    add("loyalty", 0.35d, false);
                    add("judgment", 0.30d, false);
                    add("responsibility", 0.25d, false);
                    add("honor", 0.10d, false);
                    break;
                default:
                    add("compassion", 0.45d, false);
                    add("judgment", 0.30d, false);
                    add("responsibility", 0.15d, false);
                    add("honor", 0.10d, false);
                    break;
            }

            return new Dictionary<string, object>
            {
                ["family"] = string.IsNullOrWhiteSpace(family) ? "peace" : family,
                ["score"] = Clamp(0d, 100d, score),
                ["contributors"] = contributors
            };
        }

        private static double BlendDirectorChance(double baseline, double ceiling, double opportunity)
        {
            return baseline + (ceiling - baseline) * Clamp(0d, 1d, opportunity);
        }

        private static double DirectorCandidatePriority(double chance, double ceiling, double opportunity, double roll)
        {
            double chanceStrength = ceiling <= 0d ? 0d : chance / ceiling;
            double rollMargin = chance <= 0d ? 0d : Clamp(0d, 1d, (chance - roll) / chance);
            return 0.45d * chanceStrength + 0.35d * Clamp(0d, 1d, opportunity) + 0.20d * rollMargin;
        }

        private static double DirectorStrategicOpportunity(string family, Dictionary<string, object> ruler, List<Dictionary<string, object>> kingdoms, Dictionary<string, object> world)
        {
            string rulerId = ReadString(ruler, "kingdomId", "");
            HashSet<string> enemies = new HashSet<string>(ReadStringList(ruler, "enemies"), StringComparer.OrdinalIgnoreCase);
            List<Dictionary<string, object>> peacefulTargets = kingdoms.Where(x => !string.Equals(ReadString(x, "kingdomId", ""), rulerId, StringComparison.OrdinalIgnoreCase) && !enemies.Contains(ReadString(x, "kingdomId", ""))).ToList();
            if (peacefulTargets.Count == 0) return -1d;

            double strength = Math.Max(1d, ReadDouble(ruler, "strength", 1d));
            double treasury = Math.Max(0d, ReadDouble(ruler, "treasury", 0d));
            double income = ReadDouble(ruler, "dailyGoldChange", 0d);
            if (family == "expansion")
            {
                List<Dictionary<string, object>> eligibleWarTargets = peacefulTargets.Where(target => DirectorCanDeclareAdditionalWar(world, ruler, target)).ToList();
                if (eligibleWarTargets.Count == 0) return 0d;
                return (1d - CurrentEconomicStress(ruler, ReadDouble(world, "worldDay", -1))) * eligibleWarTargets.Max(target =>
                {
                    double targetStrength = Math.Max(1d, ReadDouble(target, "strength", 1d));
                    double advantage = Clamp(0d, 1d, (strength / targetStrength - 0.85d) / 1.15d);
                    double riches = Clamp(0d, 1d, ReadDouble(target, "treasury", 0d) / Math.Max(50000d, treasury + ReadDouble(target, "treasury", 0d)));
                    bool border = DirectorRelation(world, rulerId, ReadString(target, "kingdomId", ""), "sharesBorder") > 0d;
                    return Clamp(0d, 1d, 0.55d * advantage + 0.25d * riches + (border ? 0.20d : 0d));
                });
            }
            if (family == "prosperity")
            {
                double economicNeed = Clamp(0d, 1d, (-income / Math.Max(100d, Math.Abs(income) + 100d)) + (treasury < 50000d ? 0.25d : 0d));
                double bestPartner = peacefulTargets.Max(target => Clamp(0d, 1d, 0.35d + ReadDouble(target, "townCount", 0d) * 0.1d + (DirectorRelation(world, rulerId, ReadString(target, "kingdomId", ""), "sharesBorder") > 0d ? 0.2d : 0d)));
                return Clamp(0d, 1d, 0.55d * bestPartner + 0.45d * economicNeed);
            }

            int wars = enemies.Count;
            double exposure = Clamp(0d, 1d, wars * 0.35d + (ReadInt(ruler, "fiefCount", 0) <= 2 ? 0.25d : 0d));
            double trustedPartner = peacefulTargets.Max(target => Clamp(0d, 1d,
                0.45d + ReadDouble(FindDirectorRulerAttitude(ruler, target),
                    "effectiveAttitude", 0d) / 200d));
            return Clamp(0d, 1d, 0.55d * trustedPartner + 0.45d * exposure);
        }

        private static double CurrentEconomicStress(Dictionary<string, object> ruler, double worldDay)
        {
            var stress = ReadDictionary(ruler, "economicStress");
            if (stress == null || ReadInt(stress, "schemaVersion", 0) < 2) return 0;
            double observed = ReadDouble(stress, "observedDay", -1);
            double value = ReadDouble(stress, "maximum", 0);
            if (!double.IsFinite(worldDay) || !double.IsFinite(observed) || !double.IsFinite(value)
                || worldDay < 0 || observed < 0 || Math.Abs(worldDay - observed) > 1) return 0;
            return Clamp(0, 1, value);
        }

        private static double EconomyPeacePressure(double effectiveFatigue, double stress, bool civilWar)
        {
            double fatigue = Math.Pow(effectiveFatigue / 100d, 2d);
            return civilWar ? fatigue : Math.Max(fatigue, Math.Pow(stress, 2));
        }

        private static double DirectorRelation(Dictionary<string, object> world, string firstId, string secondId, string field)
        {
            Dictionary<string, object> relation = ReadDictionaryList(world, "relations").FirstOrDefault(x =>
                (string.Equals(ReadString(x, "kingdomAId", ""), firstId, StringComparison.OrdinalIgnoreCase) && string.Equals(ReadString(x, "kingdomBId", ""), secondId, StringComparison.OrdinalIgnoreCase))
                || (string.Equals(ReadString(x, "kingdomAId", ""), secondId, StringComparison.OrdinalIgnoreCase) && string.Equals(ReadString(x, "kingdomBId", ""), firstId, StringComparison.OrdinalIgnoreCase)));
            if (relation == null) return 0d;
            return field == "sharesBorder" ? (ReadBool(relation, field, false) ? 1d : 0d) : ReadDouble(relation, field, 0d);
        }

        private static bool DirectorCanDeclareAdditionalWar(Dictionary<string, object> world, Dictionary<string, object> actor, Dictionary<string, object> proposedTarget)
        {
            List<string> enemyIds = ReadStringList(actor, "enemies").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (enemyIds.Count == 0) return true;

            double opposingStrength = Math.Max(0d, ReadDouble(proposedTarget, "strength", 0d));
            foreach (string enemyId in enemyIds)
            {
                Dictionary<string, object> enemy = FindDirectorKingdom(world, enemyId);
                if (enemy == null) return false;
                opposingStrength += Math.Max(0d, ReadDouble(enemy, "strength", 0d));
            }
            return ReadDouble(actor, "strength", 0d) > opposingStrength;
        }

        private static double EffectiveWarFatigue(double fatigue)
        {
            return Clamp(0d, 100d, fatigue);
        }

        private static void UpdateDirectorWarStates(Dictionary<string, object> state, Dictionary<string, object> payload, double worldDay)
        {
            Dictionary<string, object> warStates = ReadDictionary(state, "wars") ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            state["wars"] = warStates;
            HashSet<string> activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Dictionary<string, object> war in ReadDictionaryList(payload, "wars"))
            {
                string aId = ReadString(war, "kingdomAId", "");
                string bId = ReadString(war, "kingdomBId", "");
                string key = DirectorPairKey(aId, bId);
                activeKeys.Add(key);
                Dictionary<string, object> a = FindDirectorKingdom(payload, aId);
                Dictionary<string, object> b = FindDirectorKingdom(payload, bId);
                if (!(warStates.TryGetValue(key, out object value) && value is Dictionary<string, object> record))
                {
                    record = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["kingdomAId"] = aId,
                        ["kingdomBId"] = bId,
                        ["startedDay"] = ReadDouble(war, "startedDay", worldDay),
                        ["baselineStrengthA"] = ReadDouble(a, "strength", 1d),
                        ["baselineStrengthB"] = ReadDouble(b, "strength", 1d),
                        ["baselineTreasuryA"] = ReadDouble(a, "treasury", 1d),
                        ["baselineTreasuryB"] = ReadDouble(b, "treasury", 1d),
                        ["baselineFiefsA"] = ReadInt(a, "fiefCount", 0),
                        ["baselineFiefsB"] = ReadInt(b, "fiefCount", 0)
                    };
                    warStates[key] = record;
                }

                record["active"] = true;
                record["lastObservedDay"] = worldDay;
                record["fatigueA"] = CalculateObjectiveFatigue(record, war, a, b, true, worldDay);
                record["fatigueB"] = CalculateObjectiveFatigue(record, war, b, a, false, worldDay);
            }

            foreach (KeyValuePair<string, object> pair in warStates.ToList())
            {
                if (pair.Value is Dictionary<string, object> record && !activeKeys.Contains(pair.Key))
                {
                    record["active"] = false;
                    if (!record.ContainsKey("closedDay")) record["closedDay"] = worldDay;
                }
            }
        }

        private static double CalculateObjectiveFatigue(Dictionary<string, object> baseline, Dictionary<string, object> war, Dictionary<string, object> side, Dictionary<string, object> enemy, bool isA, double worldDay)
        {
            double startedDay = ReadDouble(baseline, "startedDay", worldDay);
            double warDays = Math.Max(0d, worldDay - startedDay);
            double baselineStrength = Math.Max(1d, ReadDouble(baseline, isA ? "baselineStrengthA" : "baselineStrengthB", 1d));
            double baselineTreasury = Math.Max(1d, ReadDouble(baseline, isA ? "baselineTreasuryA" : "baselineTreasuryB", 1d));
            int baselineFiefs = ReadInt(baseline, isA ? "baselineFiefsA" : "baselineFiefsB", ReadInt(side, "fiefCount", 0));
            double strength = Math.Max(0d, ReadDouble(side, "strength", 0d));
            double enemyStrength = Math.Max(1d, ReadDouble(enemy, "strength", 1d));
            double treasury = Math.Max(0d, ReadDouble(side, "treasury", 0d));
            int currentFiefs = ReadInt(side, "fiefCount", 0);
            int lost = Math.Max(0, baselineFiefs - currentFiefs);
            int gained = Math.Max(0, currentFiefs - baselineFiefs);
            int casualties = ReadInt(war, isA ? "casualtiesA" : "casualtiesB", 0);
            int sufferedRaids = ReadInt(war, isA ? "raidsB" : "raidsA", 0);
            int concurrentWars = ReadStringList(side, "enemies").Count;
            double casualtyPressure = 20d * Clamp(0d, 1d, casualties / baselineStrength);
            double disadvantage = 15d * Clamp(0d, 1d, 1d - strength / enemyStrength);
            double treasuryStress = 10d * Clamp(0d, 1d, 1d - treasury / baselineTreasury);
            double fatigue = 0.35d * warDays
                + 8d * lost
                - 4d * gained
                + 2d * sufferedRaids
                + 3d * Math.Max(0, ReadInt(side, "capturedNobleCount", 0))
                + (ReadBool(side, "rulerIsPrisoner", false) ? 12d : 0d)
                + 10d * Math.Max(0, concurrentWars - 1)
                + casualtyPressure
                + disadvantage
                + treasuryStress;
            return Clamp(0d, 100d, fatigue);
        }

        private static Dictionary<string, object> AskRulerForDiplomaticDecision(string campaignId, Dictionary<string, object> world, Dictionary<string, object> ruler, Dictionary<string, object> traits, Dictionary<string, object> rulerState, string mode, string fixedTargetId)
        {
            string system = "You are the strict Bannerlord Reign world diplomacy director. Decide only for the named NPC ruler and only within the supplied intent family. Personality and persistent agenda govern motives, but live strategic facts and legal actions constrain the result. You may send a non-unilateral proposal to the player kingdom, but you never answer, counter, accept, reject, or execute on the player's behalf; code queues that proposal for the player's royal court. For alliances, compare nationalPowerAssessments; a weaker proposer should use an executable diplomatic_package with treatyKind alliance_package and sufficient consideration, using only listed allianceMarriageOptions for marriage terms. Gold alliance packages must fit the payer leaderGold balance, including counteroffers; treasury is combined realm wealth and cannot fund a ruler payment. Missing leaderGold means no paid package. Gold alliance packages require explicit goldFromHeroStringId and goldToHeroStringId; settlements require settlementFromKingdomId and settlementToKingdomId. Return JSON only. Never invent IDs or resources. Return no action when no credible move exists. Public reasons are what the ruler announces; decisionFactors are short structured audit factors, never hidden chain-of-thought.";
            Dictionary<string, object> compactWorld = CompactDirectorWorld(
                world, ReadString(ruler, "kingdomId", ""), fixedTargetId, mode);
            string rulerKingdomId = ReadString(ruler, "kingdomId", "");
            bool fixedTargetIsCivilWar = !string.IsNullOrWhiteSpace(fixedTargetId)
                && IsDirectorCivilWarPair(world, rulerKingdomId,
                    fixedTargetId);
            List<string> eligibleWarTargetIds = ReadDictionaryList(world, "kingdoms")
                .Where(x => !string.Equals(ReadString(x, "kingdomId", ""), ReadString(ruler, "kingdomId", ""), StringComparison.OrdinalIgnoreCase))
                .Where(x => !ReadStringList(ruler, "enemies").Contains(ReadString(x, "kingdomId", ""), StringComparer.OrdinalIgnoreCase))
                .Where(x => DirectorCanDeclareAdditionalWar(world, ruler, x))
                .Select(x => ReadString(x, "kingdomId", ""))
                .ToList();
            Dictionary<string, object> schema = new Dictionary<string, object>
            {
                ["decision"] = "none|unilateral|proposal",
                ["command"] = "one supported command or empty",
                ["targetKingdomId"] = "real kingdom id or empty; player kingdom is allowed as the recipient of an NPC action or proposal",
                ["targetSettlementId"] = "real settlement id when required",
                ["terms"] = new Dictionary<string, object>(),
                ["publicReason"] = "the words you send with your opening envoy or give to the herald before acting",
                ["decisionFactors"] = new ArrayList { "personality:...", "strategy:...", "memory:..." },
                ["confidence"] = 0.0,
                ["agenda"] = new Dictionary<string, object>
                {
                    ["priorities"] = new ArrayList(), ["preferredTargets"] = new ArrayList(), ["redLines"] = new ArrayList(), ["obligations"] = new ArrayList(), ["grievances"] = new ArrayList()
                }
            };
            string rulerHeroId = ReadString(ruler, "leaderHeroId", "");
            Dictionary<string, object> rulerProfile = CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaignId, rulerHeroId, "profile.json"));
            string rulerMbti = RelationshipsService.BuildCharacterMbtiPromptBlock(campaignId, rulerHeroId, rulerProfile,
                CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaignId, rulerHeroId, "traits.json")));
            List<Dictionary<string, object>> legalActionCatalog =
                ActionPipelineService.CompactActionCatalog(ActionPipelineService.ActionCatalog()).Where(x =>
                        DirectorCommandAllowedForIntent(mode,
                            ReadString(x, "command", ""))
                        && !(fixedTargetIsCivilWar
                            && IsDirectorPeaceCommand(ReadString(x,
                                "command", ""))))
                    .ToList();
            string rulerJson = DirectorRulerPromptJson(ruler);
            string traitsJson = Json.Serialize(traits);
            string stateJson = Json.Serialize(rulerState);
            string actionCatalogJson = Json.Serialize(legalActionCatalog);
            string worldJson = Json.Serialize(compactWorld);
            string schemaJson = Json.Serialize(schema);
            string prompt = "RULER:\n" + rulerJson
                + "\n\nRULER MBTI:\n" + rulerMbti
                + "\n\nCOURT VIRTUE GROUPS (0..100; additional numeric personality inputs):\n" + traitsJson
                + "\n\nPERSISTENT STATE:\n" + stateJson
                + "\n\nINTENT FAMILY: " + mode + ". Choose only an action in this family's catalog; multipart terms must support this intent."
                + (mode == "expansion" ? "\nLEGAL NEW-WAR TARGET IDS: " + Json.Serialize(eligibleWarTargetIds) + ". A declaration of war may target only one of these IDs." : "")
                + (string.IsNullOrWhiteSpace(fixedTargetId) ? "" : "\nFIXED TARGET: " + fixedTargetId)
                + (fixedTargetIsCivilWar
                    ? "\nCIVIL-WAR SAFETY: Generic peace and surrender commands are unavailable for this pair. Only the dedicated deterministic rebellion-recognition process can end this civil war without a leadership victory."
                    : "")
                + (string.IsNullOrWhiteSpace(ReadString(world, "requiredRelationshipPolarity", "")) ? ""
                    : "\nRELATIONSHIP BREAKTHROUGH: This is a bonus opportunity fixed to "
                        + ReadString(world, "requiredRelationshipPolarity", "")
                        + " polarity. Choose only an action of that polarity toward the fixed target. Mixed or ambiguous packages are forbidden. Return none if no matching action credibly benefits the kingdom.")
                + (string.IsNullOrWhiteSpace(ReadString(world, "requiredPoliticalPressurePolarity", "")) ? ""
                    : "\nPOLITICAL PRESSURE: The ruler's court is pressing for a "
                        + ReadString(world, "requiredPoliticalPressurePolarity", "")
                        + " diplomatic action toward the fixed target. Current signed pressure is "
                        + ReadInt(world, "politicalPressureValue", 0).ToString(CultureInfo.InvariantCulture)
                        + " through the " + ReadString(world, "politicalPressureChannel", "general")
                        + " channel. Choose only an action of that polarity that is legal and benefits the kingdom. A command that ends an active war remains positive even when its reparations, tribute, surrender, or settlement terms are harsh; term harshness affects negotiation willingness, not diplomatic polarity. Mixed or ambiguous packages are forbidden. Return none when no credible matching action exists.")
                + "\n\nPUBLIC WORDS FOR THE HERALD:" + DispatchVoicingPrompt
                + "\n\nSUPPORTED ACTION CATALOG:\n" + actionCatalogJson
                + "\n\nWORLD:\n" + worldJson
                + "\n\nOUTPUT SHAPE:\n" + schemaJson;
            Dictionary<string, object> promptSections =
                new Dictionary<string, object>
                {
                    ["system"] = system.Length,
                    ["ruler"] = rulerJson.Length,
                    ["mbti"] = rulerMbti.Length,
                    ["traits"] = traitsJson.Length,
                    ["persistentState"] = stateJson.Length,
                    ["actionCatalog"] = actionCatalogJson.Length,
                    ["world"] = worldJson.Length,
                    ["outputShape"] = schemaJson.Length,
                    ["totalRequestCharacters"] = system.Length + prompt.Length
                };
            Dictionary<string, object> llmRequest = new Dictionary<string, object>
            {
                ["campaignId"] = campaignId,
                ["requestType"] = "diplomacy",
                ["heroStringId"] = ReadString(ruler, "leaderHeroId", ""),
                ["messages"] = new ArrayList
                {
                    new Dictionary<string, object> { ["role"] = "system", ["content"] = system },
                    new Dictionary<string, object> { ["role"] = "user", ["content"] = prompt }
                },
                ["temperature"] = 0.35d,
                ["maxTokens"] = 2000,
                ["response_format"] = new Dictionary<string, object> { ["type"] = "json_object" },
                ["seed"] = StableDirectorSeed(campaignId, (int)ReadDouble(world, "worldDay", 0d), ReadString(ruler, "leaderHeroId", "")),
                ["promptSections"] = promptSections
            };
            OperationsService.LogOperational("diplomacy.prompt_sections", new Dictionary<string, object>
            {
                ["campaignId"] = campaignId,
                ["rulerHeroId"] = rulerHeroId,
                ["intent"] = mode,
                ["fixedTargetId"] = fixedTargetId,
                ["fixedTargetIsCivilWar"] = fixedTargetIsCivilWar,
                ["sectionCharacters"] = promptSections
            });
            Dictionary<string, object> llm = LlmProviderService.ChatWithLlm(llmRequest);
            if (!ReadBool(llm, "ok", false))
                return DiplomacyProviderFailure(llm, "Diplomacy model unavailable.");

            llm = ConversationResponseService.RetryMalformedStructuredResponse(llm, llmRequest, campaignId,
                OperationsService.EnsureCorrelationId(llmRequest), "diplomacy_decision", rulerHeroId, "",
                deferOnProviderQueueTimeout: true);
            return FinishDiplomacyModelOutput(llm, llmRequest, campaignId, rulerHeroId, "decision");
        }

        internal static Dictionary<string, object> AskRulerToRespond(
            string campaignId,
            Dictionary<string, object> world,
            Dictionary<string, object> proposer,
            Dictionary<string, object> responder,
            Dictionary<string, object> candidate,
            string mode,
            bool finalCounterDecision,
            bool deferOnProviderQueueTimeout = false,
            bool tributeInOpening = false)
        {
            Dictionary<string, object> traits = LoadDirectorTraits(campaignId, responder);
            Dictionary<string, object> allianceLeverage = BuildAllianceLeverage(world, proposer, responder, candidate);
            string role = finalCounterDecision
                ? "You are the original proposing NPC ruler answering one counteroffer. Accept or refuse it immediately."
                : "You are the target NPC ruler answering a diplomatic proposal. Accept, refuse, or make one counteroffer.";
            string responderHeroId = ReadString(responder, "leaderHeroId", "");
            Dictionary<string, object> responderProfile = CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaignId, responderHeroId, "profile.json"));
            string responderMbti = RelationshipsService.BuildCharacterMbtiPromptBlock(campaignId, responderHeroId, responderProfile,
                CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaignId, responderHeroId, "traits.json")));
            bool courtReferral = !finalCounterDecision && ReadBool(world, "courtReferral", false)
                && ReadString(world, "source", "") == "resident_ambassador_referral";
            List<string> counterCommands = courtReferral
                ? new List<string> { ReadString(candidate, "command", "") }
                : DirectorIntentCommands.TryGetValue(mode, out HashSet<string> legalCommands)
                    ? legalCommands.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
                    : new List<string>();
            bool worldDirectorNegotiation = ReadString(candidate, "source", "") == "world_diplomacy_director"
                && !courtReferral;
            if (worldDirectorNegotiation)
                counterCommands.RemoveAll(DirectorUnilateralCommands.Contains);
            string prompt = role
                + " Personality and strategic reality must govern the answer. Return JSON only. Never invent IDs or assets.\n\nRESPONDER:\n" + DirectorRulerPromptJson(responder)
                + "\n\nRESPONDER MBTI:\n" + responderMbti
                + "\n\nRESPONDER COURT VIRTUE GROUPS (0..100):\n" + Json.Serialize(traits)
                + "\n\nPROPOSER:\n" + DirectorRulerPromptJson(proposer)
                + DirectorResponseProposalText(candidate, proposer, responder, world, worldDirectorNegotiation, tributeInOpening)
                + (string.IsNullOrWhiteSpace(ReadString(candidate,
                        "requiredPolarity", ""))
                    ? ""
                    : "\n\nBINDING DIPLOMATIC PURPOSE: Any counteroffer must remain "
                        + ReadString(candidate, "requiredPolarity", "")
                        + ". Do not reverse a conciliatory opportunity into a hostile demand or a hostile opportunity into a conciliatory agreement.")
                + (IsDirectorAllianceProposal(candidate) ? "\n\nBINDING ALLIANCE LEVERAGE:\n" + Json.Serialize(allianceLeverage) + "\nBase willingness must exclude relationship, power, and consideration because deterministic code applies them. If consideration is below requiredConsideration, counter with an executable alliance_package that meets it or refuse. Gold and item counters require explicit fromHeroStringId and toHeroStringId; settlement counters require settlementFromKingdomId and settlementToKingdomId; marriage counters require two explicit IDs from allianceMarriageOptions." : "\nBase willingness must exclude deterministic relationship modifiers.")
                + "\n\nWORLD:\n" + Json.Serialize(CompactDirectorWorld(
                    world,
                    ReadString(responder, "kingdomId", ""),
                    ReadString(proposer, "kingdomId", ""), mode))
                + (finalCounterDecision ? "" : "\n\nA counteroffer is a complete executable replacement, never a patch. Its command must be one of: "
                    + Json.Serialize(counterCommands)
                    + (courtReferral
                        ? ". Keep the referred command, already named captive, and settlement target. Give the complete exact revised terms, including all unchanged material terms. For a Court settlement carried as a promise, keep the original promise text, visibility, and duration if you repeat them."
                        : ". Include only the replacement command's own targetSettlementId and terms; omit assets, payments, treaties, and prisoners that are not part of the replacement."))
                + (worldDirectorNegotiation
                    ? (finalCounterDecision
                        ? "\n\nFor directional peace terms, read actorKingdomStringId and targetKingdomStringId as the executable roles. In an offer of tribute the actor pays the target. In a demand for reparations, settlements, or surrender the target yields the listed terms to the actor."
                        : "\n\nFor a recurring tribute counter, choose the command from the paying realm's identity. "
                            + "Use offer_tribute_peace if your realm will pay the original proposer. "
                            + "Use demand_reparations_peace if you require the original proposer to pay your realm, including when you ask them to increase the tribute they already offered. "
                            + "A demand for settlements or surrender also makes the original proposer yield to your realm. "
                            + "For recurring tribute, put the positive integer gold per day in terms.dailyTribute and the positive integer number of campaign days in terms.durationDays. Use those exact field names.")
                    : "")
                + (worldDirectorNegotiation ? "\n\nPUBLIC WORDS FOR THE HERALD:" + DispatchVoicingPrompt : "")
                + "\n\nReturn {\"response\":\"accept|refuse" + (finalCounterDecision ? "" : "|counter")
                + "\",\"command\":\"" + (finalCounterDecision
                    ? "empty"
                    : "required legal replacement command when response is counter; otherwise empty")
                + "\",\"targetSettlementId\":\"real settlement id only when required by replacement command; otherwise empty\",\"baseWillingness\":\"0..100 excluding power and payment\",\"acceptReason\":\"public explanation if the authoritative roll accepts\",\"refuseReason\":\"public explanation if the authoritative roll refuses\",\"publicReason\":\"counteroffer explanation only\",\"terms\":{},\"decisionFactors\":[\"short audit factors\"]}. The server makes the final accept/refuse roll, so both outcome reasons must match their named result.";
            Dictionary<string, object> llmRequest = new Dictionary<string, object>
            {
                ["campaignId"] = campaignId,
                ["requestType"] = "diplomacy",
                ["heroStringId"] = ReadString(responder, "leaderHeroId", ""),
                ["system"] = "Act only for the responding Bannerlord ruler. Output strict JSON and no prose outside it.",
                ["prompt"] = prompt,
                ["temperature"] = 0.3d,
                ["maxTokens"] = 1200,
                ["response_format"] = new Dictionary<string, object> { ["type"] = "json_object" }
            };
            Dictionary<string, object> llm = LlmProviderService.ChatWithLlm(llmRequest);
            if (!ReadBool(llm, "ok", false))
                return DiplomacyProviderFailure(llm, "Diplomacy responder unavailable.");

            llm = ConversationResponseService.RetryMalformedStructuredResponse(llm, llmRequest, campaignId,
                OperationsService.EnsureCorrelationId(llmRequest), "diplomacy_response", responderHeroId, "",
                deferOnProviderQueueTimeout: deferOnProviderQueueTimeout);
            return FinishDiplomacyModelOutput(llm, llmRequest, campaignId, responderHeroId, "response", finalCounterDecision);
        }

        private static string DirectorResponseProposalText(Dictionary<string, object> candidate,
            Dictionary<string, object> proposer, Dictionary<string, object> responder,
            Dictionary<string, object> world, bool worldDirectorNegotiation, bool tributeInOpening = false)
        {
            if (!worldDirectorNegotiation || (!tributeInOpening && !HasDirectorRecurringTribute(candidate)))
                return "\n\nPROPOSAL:\n" + Json.Serialize(candidate);

            // The final responder must judge the executable counter, without the previous ruler's
            // potentially contradictory explanation. The opening response uses the same projection.
            var proposal = new Dictionary<string, object>
            {
                ["command"] = ReadString(candidate, "command", ""),
                ["actorKingdomStringId"] = ReadString(candidate, "actorKingdomStringId", ""),
                ["targetKingdomStringId"] = ReadString(candidate, "targetKingdomStringId", ""),
                ["targetSettlementId"] = ReadString(candidate, "targetSettlementId", ""),
                ["terms"] = ReadDictionary(candidate, "terms")
            };
            string terms = DirectorDispatchTerms(candidate, proposer, responder, world);
            return "\n\nPROPOSAL:\n" + Json.Serialize(proposal)
                + (terms.Length == 0 ? "" : "\n\nPROPOSAL TERMS: " + terms + ".");
        }

        private static Dictionary<string, object> FinishDiplomacyModelOutput(
            Dictionary<string, object> llm, Dictionary<string, object> request,
            string campaignId, string rulerHeroId, string field, bool finalCounterDecision = false)
        {
            Dictionary<string, object> result = ParseDiplomacyModelOutput(llm, field, finalCounterDecision);
            if (ReadBool(result, "formatFallback", false))
            {
                OperationsService.WriteAudit(campaignId, OperationsService.EnsureCorrelationId(request), "server", "diplomacy",
                    "diplomacy.format_fallback", rulerHeroId, "", "", "failed", 0,
                    ReadString(result, "error", ""), new Dictionary<string, object>
                    {
                        ["stage"] = finalCounterDecision ? "counteroffer_response" : field,
                        ["providerErrorCode"] = ReadString(llm, "errorCode", "")
                    });
            }
            return result;
        }

        private static Dictionary<string, object> ParseDiplomacyModelOutput(
            Dictionary<string, object> llm, string field, bool finalCounterDecision = false)
        {
            if (!ReadBool(llm, "ok", false)
                && ReadString(llm, "errorCode", "") == LlmProviderService.ProviderQueueTimeoutCode)
                return DiplomacyProviderFailure(llm, "The diplomacy model is waiting for provider capacity.");

            Dictionary<string, object> parsed = ReadBool(llm, "ok", false)
                ? TryParseJsonObject(ReadString(llm, "content", "")) : null;
            string choice = ReadString(parsed, field, "").Trim().ToLowerInvariant();
            bool usable = field == "decision"
                ? choice == "none" || choice == "unilateral" || choice == "proposal"
                : choice == "accept" || choice == "refuse" || (!finalCounterDecision && choice == "counter");
            if (usable)
            {
                parsed[field] = choice;
                return new Dictionary<string, object> { ["ok"] = true, [field] = parsed };
            }

            return new Dictionary<string, object>
            {
                ["ok"] = false,
                ["formatFallback"] = true,
                ["error"] = "The diplomacy model did not return a usable ruler " + field + "."
            };
        }

        private static Dictionary<string, object> DiplomacyProviderFailure(
            Dictionary<string, object> llm, string defaultError) => new Dictionary<string, object>
        {
            ["ok"] = false,
            ["error"] = ReadString(llm, "error", defaultError),
            ["errorCode"] = ReadString(llm, "errorCode", "")
        };

        private static Dictionary<string, object> DirectorModelFailure(
            Dictionary<string, object> model, string defaultError, bool debugInitiativeTest)
        {
            string error = ReadString(model, "error", defaultError);
            if (ReadString(model, "errorCode", "") == LlmProviderService.ProviderQueueTimeoutCode)
            {
                // This evaluation made no ruler choice. Let the campaign retry when a slot opens.
                return new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["status"] = LlmProviderService.ProviderQueueTimeoutCode,
                    ["error"] = error
                };
            }
            if (!ReadBool(model, "formatFallback", false)) return DirectorError(error);

            // The evaluation completed without a ruler choice. Keep its normal schedule;
            // the client's paused/failed path would immediately schedule more model calls.
            return new Dictionary<string, object>
            {
                ["ok"] = !debugInitiativeTest,
                ["status"] = "model_output_unusable",
                ["formatFallback"] = true,
                ["error"] = error
            };
        }
    }
}
