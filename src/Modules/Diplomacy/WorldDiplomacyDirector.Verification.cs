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
#if !REIGN_EXCLUDE_VERIFICATION
        internal static Dictionary<string, object> RunWorldDiplomacySelfTests()
        {
            List<Dictionary<string, object>> tests = new List<Dictionary<string, object>>();
            Action<string, bool, string> add = (name, passed, detail) => tests.Add(new Dictionary<string, object> { ["name"] = name, ["passed"] = passed, ["detail"] = detail });
            var stressActor = new Dictionary<string, object> { ["economicStress"] = new Dictionary<string, object>
                { ["schemaVersion"] = 2, ["observedDay"] = 100d, ["maximum"] = .8d } };
            add("war_economy_fresh_stress", CurrentEconomicStress(stressActor, 100d) == .8d, "Current versioned stress is used.");
            add("war_economy_stale_stress", CurrentEconomicStress(stressActor, 102d) == 0d, "Stale evidence does not influence diplomacy.");
            add("war_economy_invalid_day", CurrentEconomicStress(stressActor, double.NaN) == 0d, "Non-finite evidence is rejected.");
            add("war_economy_pressure_is_maximum", Math.Abs(EconomyPeacePressure(50, .8, false) - .64) < .000001, "Economic pressure and fatigue are never added twice.");
            add("war_economy_civil_war_preserved", EconomyPeacePressure(50, 1, true) == .25, "Civil-war resolution retains its own authority.");
            add("war_economy_fatigue_preserved", EconomyPeacePressure(90, .3, false) == .81, "Existing greater fatigue pressure remains effective.");
            var payerActor = TestDirectorKingdom("payer_a", false);
            var payerTarget = TestDirectorKingdom("payer_b", false);
            payerActor["treasury"] = 2000000;
            payerActor["leaderGold"] = 100000;
            var paymentTerms = new Dictionary<string, object>
            {
                ["treatyKind"] = "alliance_package", ["durationDays"] = 84,
                ["gold"] = 650000, ["goldFromHeroStringId"] = "payer_a_ruler",
                ["goldToHeroStringId"] = "payer_b_ruler"
            };
            var payment = new Dictionary<string, object> { ["command"] = "diplomatic_package", ["terms"] = paymentTerms };
            Func<List<string>> paymentErrors = () =>
            {
                var errors = new List<string>();
                ValidateDirectorTerms(payment, new Dictionary<string, object>(), payerActor, payerTarget, errors);
                return errors;
            };
            add("package_rejects_rich_realm_poor_ruler", paymentErrors().Any(e => e.Contains("cannot afford")), "650000 cannot be paid from 100000 personal gold despite 2000000 realm wealth");
            paymentTerms["gold"] = 100000;
            add("package_accepts_exact_payer_balance", paymentErrors().Count == 0, "exact balance is executable");
            paymentTerms["gold"] = 100001;
            add("package_rechecks_raised_counteroffer", paymentErrors().Any(e => e.Contains("cannot afford")), "revised payment is checked again");
            payerActor.Remove("leaderGold");
            add("package_missing_payer_balance_fails_closed", paymentErrors().Any(e => e.Contains("unavailable")), "old snapshots cannot authorize money");
            paymentTerms["gold"] = 0;
            add("package_no_payment_needs_no_balance", paymentErrors().Count == 0, "unpaid alliance stays available");
            paymentTerms["gold"] = 100001;
            paymentTerms["goldFromHeroStringId"] = "payer_b_ruler";
            paymentTerms["goldToHeroStringId"] = "payer_a_ruler";
            add("package_reverse_payment_checks_target", paymentErrors().Any(e => e.StartsWith("target cannot afford")), "explicit reverse payment checks the actual payer");
            Dictionary<string, object> aggressive = TestDirectorVirtues(0d, 100d, 50d, 50d, 50d, 100d, 50d);
            Dictionary<string, object> peaceful = TestDirectorVirtues(100d, 0d, 100d, 100d, 100d, 0d, 100d);
            double aggressiveExpansion = DirectorPersonalityBaseline(DirectorIntentScore("expansion", aggressive));
            double peacefulExpansion = DirectorPersonalityBaseline(DirectorIntentScore("expansion", peaceful));
            double peacefulProsperity = DirectorPersonalityBaseline(DirectorIntentScore("prosperity", peaceful));
            add("aligned_family_baseline", Math.Abs(aggressiveExpansion - DirectorAlignedBaseline) < 0.00001d, aggressiveExpansion.ToString("0.0000"));
            add("opposed_family_baseline", Math.Abs(peacefulExpansion - DirectorOpposedBaseline) < 0.00001d, peacefulExpansion.ToString("0.0000"));
            add("auth_error_is_safe_for_game_ui",
                DiplomacyErrorForDisplay("{\"error\":{\"message\":\"Invalid Authentication\",\"code\":\"missing_api_key\",\"status\":401}}")
                    == "The main LLM API key is missing or rejected. Add the key in DwemerDistro Global API Keys, then run Test LLM Key in the Reign Control Center.",
                "provider JSON is replaced with an actionable local diagnostic");
            add("provider_gateway_error_is_retryable",
                LlmProviderService.IsTransientLlmFailure("{\"error\":{\"message\":\"Invalid request parameters. Please check your input and try again.\",\"type\":\"invalid_request_error\",\"code\":\"provider_error\"}}"),
                "The provider's generic gateway rejection is retried before diplomacy is paused.");
            Dictionary<string, object> validationRejection = DirectorValidationRejected("accepted_action_normalization_failed", new List<string> { "missing clan" });
            add("validation_failure_does_not_pause_ai",
                ReadBool(validationRejection, "ok", false)
                    && ReadString(validationRejection, "status", "") == "accepted_action_normalization_failed"
                    && ReadString(validationRejection, "failureClass", "") == "validation_failed"
                    && !ReadBool(validationRejection, "retryable", true),
                "world-data validation failures are recorded without masquerading as an AI-service outage");
            AddDiplomacyModelOutputSelfTests(add);
            AddPoliticalPressureTraitSelectorTests(add);
            Dictionary<string, object> dualOutcomeReasons = new Dictionary<string, object>
            {
                ["publicReason"] = "I accept these terms.",
                ["acceptReason"] = "These terms serve us well.",
                ["refuseReason"] = "These terms do not serve us."
            };
            add("authoritative_refusal_uses_refusal_narration",
                SelectDiplomaticOutcomeReason(dualOutcomeReasons, "accept", false,
                    "accepted fallback", "refused fallback") == "These terms do not serve us.",
                "a failed deterministic roll cannot publish acceptance narration");
            add("authoritative_acceptance_uses_acceptance_narration",
                SelectDiplomaticOutcomeReason(dualOutcomeReasons, "refuse", true,
                    "accepted fallback", "refused fallback") == "These terms serve us well.",
                "a passed deterministic roll cannot publish refusal narration");
            add("legacy_mismatched_narration_fails_closed",
                SelectDiplomaticOutcomeReason(new Dictionary<string, object>
                    { ["publicReason"] = "I accept these terms." }, "accept", false,
                    "accepted fallback", "refused fallback") == "refused fallback",
                "legacy publicReason is ignored when its reported outcome contradicts the authoritative roll");
            Dictionary<string, object> acknowledgedAnnouncement =
                new Dictionary<string, object>
                {
                    ["delivered"] = false, ["acknowledged"] = false
                };
            MarkDiplomaticEventAcknowledged(acknowledgedAnnouncement, 1234L);
            add("acknowledged_announcement_is_delivered",
                ReadBool(acknowledgedAnnouncement, "delivered", false)
                    && ReadBool(acknowledgedAnnouncement, "acknowledged", false)
                    && ReadLong(acknowledgedAnnouncement,
                        "deliveredTs", 0L) == 1234L,
                "client acknowledgement closes both delivery states instead of leaving a permanent false undelivered warning");
            ArrayList excessiveMarriageOptions = new ArrayList();
            for (int targetIndex = 0; targetIndex < 3; targetIndex++)
            {
                for (int optionIndex = 0; optionIndex < 20; optionIndex++)
                {
                    excessiveMarriageOptions.Add(new Dictionary<string, object>
                    {
                        ["kingdomAId"] = "perspective",
                        ["kingdomBId"] = "target_" + targetIndex.ToString(CultureInfo.InvariantCulture),
                        ["heroAId"] = "a_" + targetIndex.ToString(CultureInfo.InvariantCulture) + "_" + optionIndex.ToString(CultureInfo.InvariantCulture),
                        ["heroBId"] = "b_" + targetIndex.ToString(CultureInfo.InvariantCulture) + "_" + optionIndex.ToString(CultureInfo.InvariantCulture)
                    });
                }
            }
            excessiveMarriageOptions.Add(new Dictionary<string, object>
            {
                ["kingdomAId"] = "unrelated_a", ["kingdomBId"] = "unrelated_b",
                ["heroAId"] = "unrelated_hero_a", ["heroBId"] = "unrelated_hero_b"
            });
            Dictionary<string, object> compactMarriageWorld = CompactDirectorWorld(
                new Dictionary<string, object> { ["allianceMarriageOptions"] = excessiveMarriageOptions },
                "perspective");
            List<Dictionary<string, object>> compactMarriageRows = ReadDictionaryList(compactMarriageWorld, "allianceMarriageOptions");
            add("marriage_prompt_uses_one_server_selected_pair_per_counterparty",
                compactMarriageRows.Count == 3
                    && compactMarriageRows.All(x => DirectorMarriageOptionInvolvesKingdom(x, "perspective")),
                compactMarriageRows.Count.ToString(CultureInfo.InvariantCulture) + " ideal pairs selected from " + excessiveMarriageOptions.Count.ToString(CultureInfo.InvariantCulture));
            Dictionary<string, object> counterpartMarriageWorld = CompactDirectorWorld(
                new Dictionary<string, object> { ["allianceMarriageOptions"] = excessiveMarriageOptions },
                "perspective",
                "target_1");
            add("responder_marriage_options_are_pair_scoped",
                ReadDictionaryList(counterpartMarriageWorld, "allianceMarriageOptions").Count == 1
                    && ReadDictionaryList(counterpartMarriageWorld, "allianceMarriageOptions")
                        .All(x => DirectorMarriageOptionInvolvesKingdom(x, "target_1")),
                "Responder prompts include only the two negotiating kingdoms.");
            Dictionary<string, object> idealCandidateWorld = new Dictionary<string, object>
            {
                ["allianceMarriageCandidates"] = new ArrayList
                {
                    new Dictionary<string, object> { ["heroId"] = "ordinary_a", ["heroName"] = "Ordinary A", ["kingdomId"] = "a", ["clanId"] = "clan_a", ["age"] = 30d, ["isFemale"] = false, ["clanTier"] = 4 },
                    new Dictionary<string, object> { ["heroId"] = "dynastic_a", ["heroName"] = "Dynastic A", ["kingdomId"] = "a", ["clanId"] = "clan_a", ["age"] = 25d, ["isFemale"] = false, ["clanTier"] = 4, ["isRulerChild"] = true, ["successionRank"] = 2 },
                    new Dictionary<string, object> { ["heroId"] = "ordinary_b", ["heroName"] = "Ordinary B", ["kingdomId"] = "b", ["clanId"] = "clan_b", ["age"] = 29d, ["isFemale"] = true, ["clanTier"] = 4 },
                    new Dictionary<string, object> { ["heroId"] = "dynastic_b", ["heroName"] = "Dynastic B", ["kingdomId"] = "b", ["clanId"] = "clan_b", ["age"] = 24d, ["isFemale"] = true, ["clanTier"] = 4, ["isRulerChild"] = true, ["successionRank"] = 2 }
                }
            };
            Dictionary<string, object> idealCandidatePair = SelectIdealDirectorMarriageOption(idealCandidateWorld, "a", "b");
            add("server_selects_highest_value_dynastic_couple",
                ReadString(idealCandidatePair, "heroAId", "") == "dynastic_a"
                    && ReadString(idealCandidatePair, "heroBId", "") == "dynastic_b"
                    && DirectorMarriageOptionExists(idealCandidateWorld, "a", "b", "dynastic_a", "dynastic_b"),
                Json.Serialize(idealCandidatePair));
            add("peaceful_ruler_favors_prosperity", peacefulProsperity > peacefulExpansion, peacefulProsperity.ToString("0.0000") + " > " + peacefulExpansion.ToString("0.0000"));
            add("neutral_family_baseline", Math.Abs(DirectorPersonalityBaseline(50d) - DirectorNeutralBaseline) < 0.00001d, DirectorPersonalityBaseline(50d).ToString("0.0000"));
            add("zero_score_baseline", Math.Abs(DirectorPersonalityBaseline(0d) - DirectorOpposedBaseline) < 0.00001d, DirectorPersonalityBaseline(0d).ToString("0.0000"));
            add("hundred_score_baseline", Math.Abs(DirectorPersonalityBaseline(100d) - DirectorAlignedBaseline) < 0.00001d, DirectorPersonalityBaseline(100d).ToString("0.0000"));
            Dictionary<string, object> weighted = TestDirectorVirtues(20d, 80d, 10d, 30d, 40d, 40d, 70d);
            add("expansion_exact_weights", Math.Abs(DirectorIntentScore("expansion", weighted) - 72d) < 0.00001d, DirectorIntentScore("expansion", weighted).ToString("0.00"));
            add("prosperity_exact_weights", Math.Abs(DirectorIntentScore("prosperity", weighted) - 54.5d) < 0.00001d, DirectorIntentScore("prosperity", weighted).ToString("0.00"));
            add("security_exact_weights", Math.Abs(DirectorIntentScore("security", weighted) - 42.5d) < 0.00001d, DirectorIntentScore("security", weighted).ToString("0.00"));
            add("peace_exact_weights", Math.Abs(DirectorIntentScore("peace", weighted) - 37d) < 0.00001d, DirectorIntentScore("peace", weighted).ToString("0.00"));
            Dictionary<string, object> onlyCompassionChanged = TestDirectorVirtues(80d, 80d, 10d, 30d, 40d, 40d, 70d);
            add("expansion_inverts_compassion", Math.Abs(DirectorIntentScore("expansion", weighted) - DirectorIntentScore("expansion", onlyCompassionChanged) - 36d) < 0.00001d, "raising Compassion by 60 lowers Expansion by 36");
            Dictionary<string, object> assessment = DirectorIntentAssessment("expansion", weighted);
            Dictionary<string, object> contributors = ReadDictionary(assessment, "contributors") ?? new Dictionary<string, object>();
            add("initiative_uses_only_main_groups", contributors.Count == 3 && contributors.Keys.All(DirectorCourtVirtueKeys.Contains), string.Join(",", contributors.Keys));
            Dictionary<string, object> missingProfile = LoadDirectorTraits("__director_self_test_missing_campaign__", new Dictionary<string, object> { ["leaderHeroId"] = "__director_self_test_missing_hero__" });
            add("missing_profile_is_neutral", missingProfile.Count == DirectorCourtVirtueKeys.Length && DirectorCourtVirtueKeys.All(x => Math.Abs(ReadDouble(missingProfile, x, -1d) - 50d) < 0.00001d), Json.Serialize(missingProfile));
            add("defensive_war_not_expansion", DirectorIntentCommands["expansion"].Contains("declare_war") && !DirectorIntentCommands["security"].Contains("declare_war"), "Security cannot emit a conquest declaration");
            add("opportunity_blends_to_six_percent", Math.Abs(BlendDirectorChance(DirectorOpposedBaseline, DirectorOpportunityCeiling, 1d) - DirectorOpportunityCeiling) < 0.00001d, DirectorOpportunityCeiling.ToString("0.0000"));
            add("peace_curve_is_nonlinear", Math.Abs(BlendDirectorChance(DirectorNeutralBaseline, DirectorPeaceCeiling, Math.Pow(0.5d, 2d)) - 0.04125d) < 0.00001d, "50 fatigue yields 4.125 percent");
            add("war_fatigue_remains_strategic", Math.Abs(EffectiveWarFatigue(50d) - 50d) < 0.00001d, "personality is applied through the Peace score, not folded into objective fatigue");
            add("retired_actions_excluded", !DirectorSupportedCommands.Contains("sign_temporary_truce") && !DirectorSupportedCommands.Contains("trade_embargo") && DirectorSupportedCommands.Contains("caravan_protection_agreement"), "Only temporary truce and trade embargo remain retired; caravan protection is supported.");
            add("stable_roll", Math.Abs(StableDirectorRoll("campaign", 10, "ruler") - StableDirectorRoll("campaign", 10, "ruler")) < double.Epsilon, "seeded result repeats");
            add("supported_commands_map_to_actions", DirectorSupportedCommands.All(x => !string.IsNullOrWhiteSpace(ActionPipelineService.MapCommandToActionType(x))), "all " + DirectorSupportedCommands.Count + " supported commands map to action types");
            add("harsh_peace_terms_remain_positive",
                ClassifyRulerDiplomacyPolarity(new Dictionary<string, object>
                    { ["command"] = "demand_reparations_peace" }) == "positive"
                && ClassifyRulerDiplomacyPolarity(new Dictionary<string, object>
                    { ["command"] = "demand_settlement_peace" }) == "positive"
                && ClassifyRulerDiplomacyPolarity(new Dictionary<string, object>
                    { ["command"] = "demand_surrender_peace" }) == "positive",
                "Ending an active war is conciliatory for opportunity routing while harsh terms remain part of willingness and counteroffer logic.");
            AddRandomDiplomacyDebugSelfTests(add);

            Dictionary<string, object> weakPowerKingdom = TestDirectorKingdom("weak", false);
            Dictionary<string, object> strongPowerKingdom = TestDirectorKingdom("strong", false);
            Dictionary<string, object> nordPowerKingdom = TestDirectorKingdom("nords", false);
            weakPowerKingdom["strength"] = 500d; weakPowerKingdom["fiefCount"] = 1; weakPowerKingdom["settlementProsperity"] = 2000d; weakPowerKingdom["garrisonStrength"] = 200d; weakPowerKingdom["clanCount"] = 2; weakPowerKingdom["dailyGoldChange"] = -500d;
            strongPowerKingdom["strength"] = 2000d; strongPowerKingdom["fiefCount"] = 6; strongPowerKingdom["settlementProsperity"] = 18000d; strongPowerKingdom["garrisonStrength"] = 1800d; strongPowerKingdom["clanCount"] = 8; strongPowerKingdom["dailyGoldChange"] = 1000d;
            nordPowerKingdom["strength"] = 1200d; nordPowerKingdom["fiefCount"] = 3; nordPowerKingdom["settlementProsperity"] = 7000d; nordPowerKingdom["garrisonStrength"] = 700d; nordPowerKingdom["clanCount"] = 4; nordPowerKingdom["dailyGoldChange"] = 200d;
            Dictionary<string, object> powerWorld = new Dictionary<string, object> { ["kingdoms"] = new ArrayList { weakPowerKingdom, strongPowerKingdom, nordPowerKingdom }, ["settlements"] = new ArrayList(), ["allianceMarriageOptions"] = new ArrayList() };
            powerWorld["nationalPowerAssessments"] = BuildNationalPowerAssessments(powerWorld, new Dictionary<string, object>());
            add("custom_nords_receive_power_assessment", ReadDictionaryList(powerWorld, "nationalPowerAssessments").Any(x => ReadString(x, "kingdomId", "") == "nords"), "dynamic nords kingdom included");
            add("composite_power_rewards_full_strength", DirectorPowerScore(powerWorld, "strong", 0d) > DirectorPowerScore(powerWorld, "weak", 0d), "military, territory, economy, and clans contribute");
            double nordReadyPower = DirectorPowerScore(powerWorld, "nords", 0d);
            nordPowerKingdom["enemies"] = new ArrayList { "strong" };
            nordPowerKingdom["rulerIsPrisoner"] = true;
            nordPowerKingdom["dailyGoldChange"] = -5000d;
            Dictionary<string, object> burdenedState = new Dictionary<string, object> { ["wars"] = new Dictionary<string, object> { ["nords|strong"] = new Dictionary<string, object> { ["active"] = true, ["kingdomAId"] = "nords", ["kingdomBId"] = "strong", ["fatigueA"] = 80d, ["fatigueB"] = 10d } } };
            powerWorld["nationalPowerAssessments"] = BuildNationalPowerAssessments(powerWorld, burdenedState);
            add("war_readiness_reduces_power", DirectorPowerScore(powerWorld, "nords", 0d) < nordReadyPower, "war, fatigue, captivity, and negative income reduce usable power");
            nordPowerKingdom["enemies"] = new ArrayList(); nordPowerKingdom["rulerIsPrisoner"] = false; nordPowerKingdom["dailyGoldChange"] = 200d;

            powerWorld["nationalPowerAssessments"] = new ArrayList
            {
                new Dictionary<string, object> { ["kingdomId"] = "weak", ["score"] = 0.60d },
                new Dictionary<string, object> { ["kingdomId"] = "strong", ["score"] = 1.00d },
                new Dictionary<string, object> { ["kingdomId"] = "nords", ["score"] = 1.60d }
            };
            Dictionary<string, object> bareAlliance = new Dictionary<string, object> { ["command"] = "sign_alliance", ["actorKingdomStringId"] = "weak", ["terms"] = new Dictionary<string, object>() };
            Dictionary<string, object> weakLeverage = BuildAllianceLeverage(powerWorld, weakPowerKingdom, strongPowerKingdom, bareAlliance);
            Dictionary<string, object> strongLeverage = BuildAllianceLeverage(powerWorld, nordPowerKingdom, strongPowerKingdom, bareAlliance);
            add("much_weaker_alliance_modifier", ReadInt(weakLeverage, "powerModifier", 0) == -15 && ReadInt(weakLeverage, "requiredConsideration", 0) == 20, "0.60 ratio requires major consideration");
            add("bare_weak_alliance_fails_consideration", !ReadBool(weakLeverage, "considerationRequirementMet", true), "bare weak offer cannot pass");
            add("dominant_alliance_modifier", ReadInt(strongLeverage, "powerModifier", 0) == 15 && ReadInt(strongLeverage, "requiredConsideration", -1) == 0, "1.60 ratio gains 15 points");
            Dictionary<string, object> weakAssessment = ReadDictionaryList(powerWorld, "nationalPowerAssessments").First(x => ReadString(x, "kingdomId", "") == "weak");
            bool bandsExact = true;
            foreach (Tuple<double, int, int> bandCase in new[] { Tuple.Create(0.66d, -15, 20), Tuple.Create(0.67d, -8, 10), Tuple.Create(0.85d, 0, 0), Tuple.Create(1.15d, 8, 0), Tuple.Create(1.50d, 15, 0) })
            {
                weakAssessment["score"] = bandCase.Item1;
                Dictionary<string, object> band = BuildAllianceLeverage(powerWorld, weakPowerKingdom, strongPowerKingdom, bareAlliance);
                bandsExact &= ReadInt(band, "powerModifier", 999) == bandCase.Item2 && ReadInt(band, "requiredConsideration", 999) == bandCase.Item3;
            }
            add("alliance_ratio_boundaries", bandsExact, "0.67, 0.85, 1.15, and 1.50 boundaries are exact");
            weakAssessment["score"] = 0.60d;
            Dictionary<string, object> marriageTerms = new Dictionary<string, object> { ["treatyKind"] = "alliance_package", ["marriageHero1StringId"] = "weak_spare", ["marriageHero2StringId"] = "strong_spare" };
            powerWorld["allianceMarriageOptions"] = new ArrayList { new Dictionary<string, object> { ["kingdomAId"] = "weak", ["kingdomBId"] = "strong", ["heroAId"] = "weak_spare", ["heroBId"] = "strong_spare" } };
            Dictionary<string, object> marriageAlliance = new Dictionary<string, object> { ["command"] = "diplomatic_package", ["actorKingdomStringId"] = "weak", ["terms"] = marriageTerms };
            Dictionary<string, object> marriageLeverage = BuildAllianceLeverage(powerWorld, weakPowerKingdom, strongPowerKingdom, marriageAlliance);
            add("marriage_satisfies_major_consideration", Math.Abs(ReadDouble(marriageLeverage, "considerationValue", 0d) - 20d) < 0.001d && ReadBool(marriageLeverage, "considerationRequirementMet", false), "valid marriage contributes 20 points");
            marriageTerms["guaranteeIndependence"] = true; marriageTerms["militaryCommitment"] = true;
            add("consideration_value_caps_at_thirty", Math.Abs(ReadDouble(BuildAllianceLeverage(powerWorld, weakPowerKingdom, strongPowerKingdom, marriageAlliance), "considerationValue", 0d) - 30d) < 0.001d, "compound consideration capped at 30");
            marriageTerms.Remove("guaranteeIndependence"); marriageTerms.Remove("militaryCommitment");
            ResolveAllianceAcceptance("test", 5d, powerWorld, weakPowerKingdom, strongPowerKingdom, marriageAlliance, new Dictionary<string, object> { ["baseWillingness"] = 50d }, false, out Dictionary<string, object> allianceAudit);
            add("alliance_final_chance_formula", Math.Abs(ReadDouble(allianceAudit, "finalChance", 0d) - 55d) < 0.001d, "50 base - 15 power + 20 marriage = 55");

            Dictionary<string, object> kingdomA = TestDirectorKingdom("a", false, "b");
            Dictionary<string, object> kingdomB = TestDirectorKingdom("b", false, "a");
            kingdomA["civilWarOpponentKingdomId"] = "b";
            kingdomB["civilWarOpponentKingdomId"] = "a";
            Dictionary<string, object> playerKingdom = TestDirectorKingdom("player", true);
            Dictionary<string, object> testWorld = new Dictionary<string, object>
            {
                ["playerKingdomId"] = "player",
                ["kingdoms"] = new ArrayList { kingdomA, kingdomB, playerKingdom },
                ["clans"] = new ArrayList
                {
                    new Dictionary<string, object> { ["clanId"] = "clan_a", ["name"] = "Clan A", ["leaderHeroId"] = ReadString(kingdomA, "leaderHeroId", ""), ["kingdomId"] = "a" },
                    new Dictionary<string, object> { ["clanId"] = "clan_b", ["name"] = "Clan B", ["leaderHeroId"] = ReadString(kingdomB, "leaderHeroId", ""), ["kingdomId"] = "b" }
                },
                ["settlements"] = new ArrayList(),
                ["agreements"] = new ArrayList()
            };
            Dictionary<string, object> normalizationPayload = BuildDirectorNormalizationPayload(testWorld, kingdomA);
            Dictionary<string, object> normalizationIndex = ReadDictionary(normalizationPayload, "actionResolutionIndex") ?? new Dictionary<string, object>();
            add("normalization_carries_clan_index",
                ReadDictionaryList(normalizationIndex, "clans").Count == 2,
                "diplomacy validation receives the authoritative native clan records");
            Dictionary<string, object> ransomCandidate = BuildDirectorCandidate(
                new Dictionary<string, object>
                {
                    ["command"] = "ransom_package",
                    ["targetKingdomId"] = "b",
                    ["terms"] = new Dictionary<string, object>
                    {
                        ["gold"] = 20000
                    },
                    ["publicReason"] = "a ruler offered b ruler a broad ransom for captive nobles."
                }, kingdomA);
            ApplyDirectorTargetIdentity(ransomCandidate, kingdomB);
            Dictionary<string, object> ransomNormalizationWorld =
                new Dictionary<string, object>(testWorld,
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["settlements"] = new ArrayList
                    {
                        new Dictionary<string, object>
                        {
                            ["settlementId"] = "town_a",
                            ["name"] = "Town A",
                            ["ownerKingdomId"] = "a"
                        }
                    }
                };
            Dictionary<string, object> normalizedRansom = ActionPipelineService.NormalizeActionCommand(
                ransomCandidate, "director_ransom_selftest",
                out List<string> ransomErrors,
                BuildDirectorNormalizationPayload(ransomNormalizationWorld,
                    kingdomA),
                ReadString(ransomCandidate, "publicReason", ""));
            Dictionary<string, object> normalizedRansomTerms = normalizedRansom == null
                ? new Dictionary<string, object>()
                : Json.Deserialize<Dictionary<string, object>>(
                    ReadString(normalizedRansom, "termsJson", "{}"))
                    ?? new Dictionary<string, object>();
            add("autonomous_ransom_keeps_ruler_and_prisoner_roles_separate",
                normalizedRansom != null && ransomErrors.Count == 0
                && ReadString(normalizedRansom, "actorHeroStringId", "")
                    == "a_ruler"
                && ReadString(normalizedRansom, "targetHeroStringId", "")
                    == "b_ruler"
                && !normalizedRansomTerms.ContainsKey("prisonerHeroStringId"),
                "A broad ruler-to-ruler ransom cannot infer a named prisoner from its public explanation or overwrite the responding ruler identity.");
            Dictionary<string, object> playerCandidate = new Dictionary<string, object>
            {
                ["command"] = "sign_trade_agreement", ["actorKingdomStringId"] = "a", ["targetKingdomStringId"] = "player",
                ["publicReason"] = "test", ["confidence"] = 1d, ["terms"] = new Dictionary<string, object>()
            };
            add("player_proposal_target_allowed", !ValidateDirectorCandidate(playerCandidate, testWorld, "player", "prosperity", "").Any(x => x.Contains("player kingdom") || x.Contains("cannot decide for the player")), "NPC proposal may target the player court");
            Dictionary<string, object> playerWarCandidate = new Dictionary<string, object>(playerCandidate, StringComparer.OrdinalIgnoreCase)
            {
                ["command"] = "declare_war"
            };
            add("player_unilateral_target_allowed",
                !ValidateDirectorCandidate(playerWarCandidate, testWorld, "player", "expansion", "").Any(x =>
                    x.Contains("cannot target the player kingdom")),
                "NPC unilateral diplomacy may target the player while the player remains excluded as an autonomous actor.");
            Dictionary<string, object> playerActorCandidate = new Dictionary<string, object>(playerCandidate, StringComparer.OrdinalIgnoreCase)
            {
                ["actorKingdomStringId"] = "player", ["targetKingdomStringId"] = "a"
            };
            add("player_actor_never_autonomous", ValidateDirectorCandidate(playerActorCandidate, testWorld, "player", "prosperity", "").Any(x => x.Contains("cannot decide for the player")), "director never answers or acts for player ruler");
            Dictionary<string, object> civilWarPeaceCandidate =
                new Dictionary<string, object>
                {
                    ["command"] = "demand_surrender_peace",
                    ["actorKingdomStringId"] = "a",
                    ["targetKingdomStringId"] = "b",
                    ["publicReason"] = "test", ["confidence"] = 1d,
                    ["terms"] = new Dictionary<string, object>
                    {
                        ["allTargetFortifications"] = true
                    }
                };
            add("generic_civil_war_peace_is_rejected",
                IsDirectorCivilWarPair(testWorld, "a", "b")
                && ValidateDirectorCandidate(civilWarPeaceCandidate, testWorld,
                    "player", "peace", "b").Any(x =>
                        x.Contains("explicit negotiated political result")),
                "A normal diplomacy action cannot end a civil war; only the dedicated recognition settlement can do so.");

            ((ArrayList)testWorld["agreements"]).Add(new Dictionary<string, object> { ["kind"] = "non_aggression_pact", ["actorKingdomId"] = "a", ["targetKingdomId"] = "b" });
            Dictionary<string, object> pactCandidate = new Dictionary<string, object>
            {
                ["command"] = "declare_war", ["actorKingdomStringId"] = "a", ["targetKingdomStringId"] = "b",
                ["publicReason"] = "test", ["confidence"] = 1d, ["terms"] = new Dictionary<string, object>()
            };
            kingdomA["enemies"] = new ArrayList();
            kingdomB["enemies"] = new ArrayList();
            add("war_atomically_breaks_incompatible_pacts", !ValidateDirectorCandidate(pactCandidate, testWorld, "player", "expansion", "").Any(x => x.Contains("pact")), "native declaration records and penalizes every incompatible agreement breach");
            TreatyBreachPenalties("trade_agreement", out int tradeBetrayed, out int tradeBreaker);
            TreatyBreachPenalties("non_aggression_pact", out int napBetrayed, out int napBreaker);
            TreatyBreachPenalties("defensive_pact", out int defenseBetrayed, out int defenseBreaker);
            add("treaty_breach_relationship_values", tradeBetrayed == -20 && tradeBreaker == -5
                && napBetrayed == -40 && napBreaker == -10 && defenseBetrayed == -50 && defenseBreaker == -10,
                "trade, non-aggression, and defensive breach directions use approved penalties");
            add("war_breach_transaction_cap", Math.Max(-100, -50 + napBetrayed + defenseBetrayed) == -100
                && Math.Max(-100, -10 + napBreaker + defenseBreaker) == -30,
                "declaration consequences stack per agreement and clamp at -100 per direction");
            Dictionary<string, object> tradeCandidate = new Dictionary<string, object>(pactCandidate, StringComparer.OrdinalIgnoreCase) { ["command"] = "sign_trade_agreement" };
            add("intent_rejects_wrong_action_family", ValidateDirectorCandidate(tradeCandidate, testWorld, "player", "expansion", "").Any(x => x.Contains("intent family")), "trade rejected from expansion evaluation");

            Dictionary<string, object> multiWarActor = TestDirectorKingdom("multi", false, "enemy");
            Dictionary<string, object> existingEnemy = TestDirectorKingdom("enemy", false, "multi");
            Dictionary<string, object> proposedEnemy = TestDirectorKingdom("proposed", false);
            existingEnemy["strength"] = 1000d;
            proposedEnemy["strength"] = 600d;
            Dictionary<string, object> multiWarWorld = new Dictionary<string, object>
            {
                ["kingdoms"] = new ArrayList { multiWarActor, existingEnemy, proposedEnemy },
                ["settlements"] = new ArrayList(), ["agreements"] = new ArrayList()
            };
            Dictionary<string, object> secondWarCandidate = new Dictionary<string, object>
            {
                ["command"] = "declare_war", ["actorKingdomStringId"] = "multi", ["targetKingdomStringId"] = "proposed",
                ["publicReason"] = "test", ["confidence"] = 1d, ["terms"] = new Dictionary<string, object>()
            };
            multiWarActor["strength"] = 1600d;
            add("equal_combined_power_blocks_second_war", ValidateDirectorCandidate(secondWarCandidate, multiWarWorld, "", "expansion", "").Any(x => x.Contains("stronger than all existing enemies")), "1600 cannot attack combined strength 1600");
            multiWarActor["strength"] = 1601d;
            add("greater_combined_power_allows_second_war", !ValidateDirectorCandidate(secondWarCandidate, multiWarWorld, "", "expansion", "").Any(x => x.Contains("stronger than all existing enemies")), "1601 may attack combined strength 1600");
            Dictionary<string, object> wrongPolarityPressureCandidate =
                new Dictionary<string, object>(secondWarCandidate,
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["targetKingdomStringId"] = "enemy",
                    ["targetKingdomId"] = "enemy",
                    ["politicalPressureId"] = "multi->enemy",
                    ["requiredPolarity"] = "positive"
                };
            List<string> wrongPolarityErrors = ValidateDirectorCandidate(
                wrongPolarityPressureCandidate, multiWarWorld, "", "peace",
                "enemy");
            Dictionary<string, object> pressureFallback =
                BuildPoliticalPressurePeaceFallback(
                    wrongPolarityPressureCandidate, multiWarActor,
                    existingEnemy);
            add("political_pressure_gets_one_clean_peace_fallback",
                ShouldFallbackPoliticalPressurePeace(
                    wrongPolarityPressureCandidate, "peace",
                    wrongPolarityErrors)
                && ReadString(pressureFallback, "command", "")
                    == "make_peace"
                && ValidateDirectorCandidate(pressureFallback,
                    multiWarWorld, "", "peace", "enemy").Count == 0,
                "A polarity-invalid pressure selection retries once as an executable clean-peace proposal.");

            Dictionary<string, object> baseline = new Dictionary<string, object>
            {
                ["startedDay"] = 0d, ["baselineStrengthA"] = 1000d, ["baselineStrengthB"] = 1000d,
                ["baselineTreasuryA"] = 100000d, ["baselineTreasuryB"] = 100000d,
                ["baselineFiefsA"] = 4, ["baselineFiefsB"] = 4
            };
            Dictionary<string, object> quietWar = new Dictionary<string, object> { ["casualtiesA"] = 0, ["casualtiesB"] = 0, ["raidsA"] = 0, ["raidsB"] = 0 };
            Dictionary<string, object> costlyWar = new Dictionary<string, object> { ["casualtiesA"] = 800, ["casualtiesB"] = 0, ["raidsA"] = 0, ["raidsB"] = 5 };
            Dictionary<string, object> stableSide = TestDirectorKingdom("a", false, "b");
            stableSide["strength"] = 1000d; stableSide["treasury"] = 100000; stableSide["fiefCount"] = 4;
            Dictionary<string, object> stressedSide = new Dictionary<string, object>(stableSide, StringComparer.OrdinalIgnoreCase) { ["strength"] = 300d, ["treasury"] = 10000, ["fiefCount"] = 2, ["rulerIsPrisoner"] = true, ["capturedNobleCount"] = 2 };
            double quietFatigue = CalculateObjectiveFatigue(baseline, quietWar, stableSide, kingdomB, true, 30d);
            double costlyFatigue = CalculateObjectiveFatigue(baseline, costlyWar, stressedSide, kingdomB, true, 30d);
            add("war_losses_raise_fatigue", costlyFatigue > quietFatigue, costlyFatigue.ToString("0.0") + " > " + quietFatigue.ToString("0.0"));

            Dictionary<string, object> original = new Dictionary<string, object>
            {
                ["command"] = "demand_settlement_peace",
                ["actorKingdomStringId"] = "multi",
                ["targetKingdomId"] = "enemy",
                ["targetKingdomStringId"] = "enemy",
                ["targetSettlementId"] = "town_old",
                ["targetSettlementStringId"] = "town_old",
                ["terms"] = new Dictionary<string, object>
                {
                    ["settlementIds"] = new ArrayList { "town_old" },
                    ["reparationsGold"] = 1000
                }
            };
            Dictionary<string, object> counter = new Dictionary<string, object>
            {
                ["command"] = "make_peace",
                ["targetSettlementId"] = "",
                ["terms"] = new Dictionary<string, object>(),
                ["publicReason"] = "No land changes hands."
            };
            Dictionary<string, object> replacement = ApplyCounteroffer(original,
                counter);
            add("counteroffer_is_complete_replacement",
                ReadString(replacement, "command", "") == "make_peace"
                    && string.IsNullOrWhiteSpace(ReadString(replacement,
                        "targetSettlementId", ""))
                    && (ReadDictionary(replacement, "terms")
                        ?? new Dictionary<string, object>()).Count == 0,
                "ordinary peace cannot inherit the original settlement or payment");
            Dictionary<string, object> missingCommandCounter =
                ApplyCounteroffer(original, new Dictionary<string, object>
                {
                    ["terms"] = new Dictionary<string, object>(),
                    ["publicReason"] = "A vague revision."
                });
            add("counteroffer_without_command_fails_closed",
                ValidateDirectorCandidate(missingCommandCounter, multiWarWorld,
                    "", "peace", "enemy").Any(x =>
                        x.StartsWith("unsupported command",
                            StringComparison.OrdinalIgnoreCase)),
                "a counter must identify its executable replacement command");
            add("invalid_counteroffer_narrates_polarity_failure",
                InvalidCounterofferPublicReason(missingCommandCounter,
                    new List<string>
                    {
                        "relationship bonus requires positive polarity but the proposed action is negative"
                    }).IndexOf("reversed the purpose",
                        StringComparison.OrdinalIgnoreCase) >= 0,
                "a safely rejected polarity reversal receives a specific public explanation");

            Dictionary<string, object> emptySettlementPeace =
                new Dictionary<string, object>(replacement,
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["command"] = "demand_settlement_peace"
                };
            add("settlement_peace_requires_asset",
                ValidateDirectorCandidate(emptySettlementPeace, multiWarWorld,
                    "", "peace", "enemy").Any(x =>
                        x.Contains("at least one explicit settlement")),
                "an empty territorial demand is rejected");
            Dictionary<string, object> emptyReparations =
                new Dictionary<string, object>(replacement,
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["command"] = "demand_reparations_peace"
                };
            add("reparations_require_value",
                ValidateDirectorCandidate(emptyReparations, multiWarWorld,
                    "", "peace", "enemy").Any(x =>
                        x.Contains("positive reparationsGold")),
                "an empty financial demand is rejected");
            Dictionary<string, object> emptyRansom =
                new Dictionary<string, object>(replacement,
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["command"] = "ransom_package"
                };
            add("ransom_requires_payment",
                ValidateDirectorCandidate(emptyRansom, multiWarWorld,
                    "", "peace", "enemy").Any(x =>
                        x.Contains("requires positive gold")),
                "an empty ransom package is rejected");

            AddDirectorPeaceCounterofferSelfTests(add);
            AddDirectorRecurringTributeDispatchSelfTests(add);

            Dictionary<string, object> compactScopeWorld =
                new Dictionary<string, object>
                {
                    ["kingdoms"] = new ArrayList
                    {
                        TestDirectorKingdom("scope_a", false),
                        TestDirectorKingdom("scope_b", false),
                        TestDirectorKingdom("scope_c", false)
                    },
                    ["settlements"] = new ArrayList(),
                    ["wars"] = new ArrayList(), ["agreements"] = new ArrayList(),
                    ["relations"] = new ArrayList(), ["prisoners"] = new ArrayList(),
                    ["recentDiplomaticEvents"] = new ArrayList(),
                    ["nationalPowerAssessments"] = new ArrayList(),
                    ["allianceMarriageOptions"] = new ArrayList()
                };
            ArrayList scopeSettlements = (ArrayList)compactScopeWorld["settlements"];
            foreach (string owner in new[] { "scope_a", "scope_b", "scope_c" })
            {
                for (int index = 0; index < 12; index++)
                    scopeSettlements.Add(new Dictionary<string, object>
                    {
                        ["settlementId"] = owner + "_" + index,
                        ["ownerKingdomId"] = owner,
                        ["isFortification"] = index < 6,
                        ["garrison"] = 100 + index,
                        ["loyalty"] = 50d, ["prosperity"] = 1000d - index
                    });
            }
            Dictionary<string, object> pairScope = CompactDirectorWorld(
                compactScopeWorld, "scope_a", "scope_b", "peace");
            add("response_prompt_is_bilateral",
                ReadDictionaryList(pairScope, "kingdoms").Count == 2
                    && ReadDictionaryList(pairScope, "settlements").All(x =>
                        !ReadString(x, "ownerKingdomId", "").Equals("scope_c",
                            StringComparison.OrdinalIgnoreCase))
                    && ReadDictionaryList(pairScope,
                        "allianceMarriageOptions").Count == 0,
                "responses carry only the two kingdoms and intent-relevant data");
            Dictionary<string, object> broadScope = CompactDirectorWorld(
                compactScopeWorld, "scope_a", "", "expansion");
            add("initial_prompt_bounds_settlement_summaries",
                ReadDictionaryList(broadScope, "settlements").Count <= 14
                    && ReadDictionaryList(broadScope,
                        "allianceMarriageOptions").Count == 0,
                "perspective assets are capped at eight and each possible target at three");

            // A grown government must not turn a compact diplomacy world back into
            // an oversized request through the separately serialized ruler rows.
            var governmentPromptRuler = TestDirectorKingdom("prompt_realm", false);
            governmentPromptRuler["leaderGold"] = 73000;
            var detailedPeople = new ArrayList(Enumerable.Range(0, 64).Select(index =>
                (object)new Dictionary<string, object>
                {
                    ["memberHeroId"] = "member_" + index,
                    ["name"] = "Public member " + index + " " + new string('x', 120),
                    ["optionId"] = "approve", ["weight"] = 1.25d,
                    ["eligible"] = true
                }).ToList());
            var detailedMatters = new ArrayList(Enumerable.Range(0, 24).Select(index =>
                (object)new Dictionary<string, object>
                {
                    ["businessId"] = "matter_" + index, ["status"] = "presented",
                    ["title"] = "A complete diplomatic motion " + index,
                    ["summary"] = "The exact tariff cost, fixed expiry and beneficiary remain part of this proposal.",
                    ["targetKingdomId"] = "other_realm", ["petitionerHeroId"] = "petitioner",
                    ["sponsorHeroId"] = "sponsor", ["options"] = new ArrayList
                    {
                        new Dictionary<string, object> { ["id"] = "approve", ["description"] = "A 42-day trial with a 15% tariff loss." }
                    },
                    ["participants"] = detailedPeople, ["ballots"] = detailedPeople,
                    ["publicPositions"] = detailedPeople,
                    ["forecast"] = new Dictionary<string, object>
                    {
                        ["isFinal"] = false, ["crownWeight"] = 25,
                        ["undecidedWeight"] = 35d, ["decisionDay"] = 91154d,
                        ["options"] = new ArrayList
                        {
                            new Dictionary<string, object>
                            {
                                ["optionId"] = "approve", ["weight"] = 65d,
                                ["names"] = new ArrayList(Enumerable.Range(0, 64)
                                    .Select(index => (object)("Public voter " + index)).ToList())
                            }
                        }
                    }
                }).ToList());
            governmentPromptRuler["government"] = new Dictionary<string, object>
            {
                ["available"] = true, ["authorityLevel"] = 4, ["crownVotingWeight"] = 25,
                ["decisionRule"] = "Largest frozen share wins without a later veto.",
                ["parties"] = new ArrayList { new Dictionary<string, object> { ["partyId"] = "trade", ["planks"] = new ArrayList { "Trade", "Revenue" } } },
                ["activeResolutions"] = new ArrayList { new Dictionary<string, object> { ["resolutionId"] = "obligation", ["requiredAmount"] = 400, ["currentValue"] = 120 } },
                ["governmentBusiness"] = detailedMatters
            };
            string unprojectedRulerJson = Json.Serialize(governmentPromptRuler);
            string projectedRulerJson = DirectorRulerPromptJson(governmentPromptRuler);
            var projectedGovernment = ReadDictionary(TryParseJsonObject(projectedRulerJson), "government");
            var projectedMatters = ReadDictionaryList(projectedGovernment, "governmentBusiness");
            var projectedForecast = ReadDictionary(projectedMatters[0], "forecast");
            var projectedShare = ReadDictionaryList(projectedForecast, "options")[0];
            add("ruler_government_prompt_has_growth_headroom",
                unprojectedRulerJson.Length > 240000 && projectedRulerJson.Length < 40000
                    && Json.Serialize(new Dictionary<string, object> { ["content"] = projectedRulerJson }).Length < 80000,
                "Full government input " + unprojectedRulerJson.Length + " characters; projected ruler " + projectedRulerJson.Length + "; unchanged request ceiling 240000.");
            add("ruler_government_prompt_preserves_all_matters_and_terms",
                projectedMatters.Count == 24 && projectedMatters.Select((matter, index) =>
                    ReadString(matter, "businessId", "") == "matter_" + index
                    && ReadString(matter, "summary", "").Contains("exact tariff cost")
                    && ReadString(matter, "targetKingdomId", "") == "other_realm"
                    && ReadString(ReadDictionaryList(matter, "options")[0], "description", "") == "A 42-day trial with a 15% tariff loss.").All(value => value),
                "No matter, complete term, beneficiary summary or diplomatic target is clipped.");
            add("ruler_government_prompt_preserves_authority_and_vote_totals",
                ReadInt(projectedGovernment, "authorityLevel", 0) == 4
                    && ReadInt(projectedGovernment, "crownVotingWeight", 0) == 25
                    && ReadInt(projectedMatters[0], "ballotsCount", 0) == 64
                    && ReadInt(projectedMatters[0], "participantsCount", 0) == 64
                    && ReadInt(projectedMatters[0], "publicPositionsCount", 0) == 64
                    && ReadDouble(projectedShare, "weight", 0d) == 65d
                    && ReadInt(projectedShare, "namedVoterCount", 0) == 64
                    && ReadDouble(projectedForecast, "undecidedWeight", 0d) == 35d
                    && ReadDouble(projectedForecast, "decisionDay", 0d) == 91154d
                    && !ReadBool(projectedForecast, "isFinal", true)
                    && ReadInt(TryParseJsonObject(projectedRulerJson), "leaderGold", 0) == 73000
                    && ReadDictionaryList(projectedGovernment, "activeResolutions").Count == 1
                    && ReadDictionaryList(projectedGovernment, "parties").Count == 1,
                "Political structure, pending delivery, actual ruler funds, dates and numerical shares retain their meaning.");
            add("ruler_government_prompt_does_not_mutate_authoritative_rows",
                Json.Serialize(governmentPromptRuler) == unprojectedRulerJson
                    && DirectorRulerPromptJson(governmentPromptRuler) == projectedRulerJson
                    && !projectedMatters[0].ContainsKey("ballots")
                    && !projectedMatters[0].ContainsKey("publicPositions")
                    && !projectedShare.ContainsKey("names"),
                "Projection is repeatable; the full saved individual evidence remains unchanged outside the prompt.");

            int totalSimulatedEvents = 0;
            const int simulatedCampaigns = 200;
            for (int campaign = 0; campaign < simulatedCampaigns; campaign++)
            {
                Dictionary<string, int> cooldownUntil = Enumerable.Range(0, 8).ToDictionary(x => "ruler" + x, x => 0);
                for (int simulatedDay = 1; simulatedDay <= DirectorCampaignDaysPerYear; simulatedDay += DirectorEvaluationIntervalDays)
                {
                    bool resolved = false;
                    foreach (string rulerId in cooldownUntil.Keys.ToList())
                    {
                        if (simulatedDay < cooldownUntil[rulerId]) continue;
                        foreach (string family in new[] { "expansion", "prosperity", "security" })
                        {
                            if (StableDirectorRoll("simulated_campaign_" + campaign, simulatedDay, rulerId + "|" + family) >= DirectorNeutralBaseline) continue;
                            totalSimulatedEvents++;
                            cooldownUntil[rulerId] = simulatedDay + 15;
                            resolved = true;
                            break;
                        }
                        if (resolved) break;
                    }
                }
            }
            double meanSimulatedEvents = totalSimulatedEvents / (double)simulatedCampaigns;
            double meanEventInterval = DirectorCampaignDaysPerYear / meanSimulatedEvents;
            add("reign_calendar_year_length", DirectorCampaignDaysPerYear == 126, DirectorCampaignDaysPerYear + " campaign days per Reign year");
            add("three_day_evaluation_cadence", DirectorEvaluationIntervalDays == 3, "evaluates every " + DirectorEvaluationIntervalDays + " days");
            add("seeded_year_pacing", meanEventInterval >= 9d && meanEventInterval <= 11d, meanSimulatedEvents.ToString("0.00") + " events; one every " + meanEventInterval.ToString("0.00") + " days");
            tests.AddRange(RunClanAccordSelfTests());
            tests.AddRange(RunClanAccordServerSelfTests());
            bool passedAll = tests.All(x => ReadBool(x, "passed", false));
            return new Dictionary<string, object> { ["passed"] = passedAll, ["count"] = tests.Count, ["tests"] = tests };
        }

        private static void AddPoliticalPressureTraitSelectorTests(Action<string, bool, string> add)
        {
            var incident = PoliticalPressureCatalog.First(x => x.Polarity == "hostile");
            var origin = TestDict("strength", 200d, "leaderHeroId", "origin_ruler");
            var target = TestDict("strength", 100d, "leaderHeroId", "target_ruler");
            var request = BuildPoliticalPressureTraitRequest("fixture", "incident", incident, "minor",
                origin, target, new List<string> { "A" }, new List<string> { "B" });
            string system = ReadString(request, "system", "");
            var settings = TestDict("llmProvider", LlmProviderService.OpenRouterProvider, "reasoningMode", "selective");
            const string model = "z-ai/glm-5.3";
            var body = LlmProviderService.BuildChatRequestBody(settings, request, new List<Dictionary<string, object>>
            {
                TestDict("role", "system", "content", system),
                TestDict("role", "user", "content", request["prompt"])
            }, model);
            DialogueService.ConfigureReasoningRouting(settings, request, body, LlmProviderService.OpenRouterChatUrl,
                model, ReadString(request, "requestType", ""));
            add("pressure_selector_completion_budget",
                ReadBool(request, "reasoningDisabled", false) && ReadString(ReadDictionary(body, "reasoning"), "effort", "") == "low"
                && ReadInt(body, "max_tokens", 0) == 1024 && ReadDouble(body, "temperature", -1) == 0
                && ReadString(ReadDictionary(body, "response_format"), "type", "") == "json_object",
                "Mandatory reasoning and six trait explanations share one completion budget.");
            add("pressure_selector_prompt",
                ReadString(request, "requestType", "") == "political_pressure_trait_selector"
                && ReadString(request, "correlationId", "") == "incident:traits"
                && PoliticalPressureVirtues.SequenceEqual(DirectorCourtVirtueKeys) && PoliticalPressureVirtues.All(system.Contains)
                && system.Contains("id, highFavors, reason") && system.Contains("support_lords") && system.Contains("preserve_relations"),
                "The request identifies the incident and names the accepted fields, court virtues and directions.");

            const string complete = """
                {"origin":{"traits":[
                    {"id":"responsibility","highFavors":"preserve_relations","reason":"Protect the realm."},
                    {"id":"honor","highFavors":"preserve_relations","reason":"Respect commitments."},
                    {"id":"judgment","highFavors":"preserve_relations","reason":"Avoid escalation."}]},
                 "target":{"traits":[
                    {"id":"compassion","highFavors":"preserve_relations","reason":"Avoid suffering."},
                    {"id":"loyalty","highFavors":"support_lords","reason":"Stand by petitioners."},
                    {"id":"judgment","highFavors":"preserve_relations","reason":"Limit risk."}]}}
                """;
            var fallback = DefaultPoliticalPressureTraitRoutes(incident, origin, target);
            string Judgment(string side) => ReadString(ReadDictionaryList(ReadDictionary(fallback, side), "traits")
                .Single(t => ReadString(t, "id", "") == "judgment"), "highFavors", "");
            add("pressure_selector_hostile_fallback", Judgment("origin") == "support_lords" && Judgment("target") == "preserve_relations",
                "The fallback still accounts for the strategic position of each ruler.");
            Dictionary<string, object> ReadRoutes(string content, out string status, string finish = "stop", bool ok = true) =>
                ReadPoliticalPressureTraitRoutes(TestDict("ok", ok, "finishReason", finish,
                    "content", DialogueService.SanitizeReasoningContent(content)), fallback, out status);
            var accepted = ReadRoutes(complete, out string source);
            add("pressure_selector_complete", source == "llm" && CanonicalJson(accepted) == CanonicalJson(TryParseJsonObject(complete)),
                "All six selected virtues, directions and reasons survive a complete response.");
            string varied = complete.Replace("loyalty", "Loyalty").Replace("support_lords", "SUPPORT_LORDS");
            var mixed = ReadRoutes("```json\n" + varied + "\n```", out source);
            add("pressure_selector_normalization", source == "llm" && CanonicalJson(mixed) == CanonicalJson(accepted),
                "A whole JSON fence and case differences do not change the selected routes.");
            add("pressure_selector_length_empty", ReferenceEquals(ReadRoutes("{}", out source, "length"), fallback) && source == "invalid_fallback",
                "A capped completion that returns an empty object cannot supply either ruler's route.");
            add("pressure_selector_unavailable", ReferenceEquals(ReadRoutes(complete, out source, ok: false), fallback) && source == "unavailable_fallback",
                "Failed provider calls never supply a route, even with usable-looking content.");
            foreach (var (name, invalid) in new[]
            {
                ("partial", complete[..^4]),
                ("unknown_id", complete.Replace("loyalty", "wisdom")),
                ("duplicate_id", complete.Replace("loyalty", "Judgment")),
                ("unknown_stance", complete.Replace("support_lords", "declare_war")),
                ("missing_id", complete.Replace("\"id\":\"loyalty\"", "\"trait\":\"loyalty\"")),
                ("missing_side", complete.Replace("\"target\"", "\"other\"")),
                ("short_side", complete.Replace("{\"id\":\"loyalty\",\"highFavors\":\"support_lords\",\"reason\":\"Stand by petitioners.\"},", "")),
                ("extra_trait", complete.Replace("]}}", ",{\"id\":\"honor\",\"highFavors\":\"support_lords\"}]}}")),
                ("extra_entry", complete.Replace("]}}", ",null]}}"))
            })
                add("pressure_selector_" + name, ReferenceEquals(ReadRoutes(invalid, out source), fallback) && source == "invalid_fallback",
                    "Invalid output uses the entire deterministic fallback without mixing sides.");
        }

        private static void AddDiplomacyModelOutputSelfTests(Action<string, bool, string> add)
        {
            Dictionary<string, object> Output(string content, bool ok = true) =>
                new Dictionary<string, object> { ["ok"] = ok, ["content"] = content };

            foreach (var (stage, field, finalCounterDecision) in new[]
            {
                ("initiative", "decision", false),
                ("proposal", "response", false),
                ("counteroffer", "response", true)
            })
            {
                var queued = Output("{\"" + field + "\":\"accept\"}", false);
                queued["errorCode"] = LlmProviderService.ProviderQueueTimeoutCode;
                queued["error"] = "Provider priority queue timed out.";
                var admissionFailure = DirectorModelFailure(DiplomacyProviderFailure(queued, ""), "", false);
                string auditMode = field == "decision" ? "diplomacy_decision" : "diplomacy_response";
                int recoveryAttempts = 0;
                var recovered = ConversationResponseService.RetryMalformedStructuredResponse(Output("{}"),
                    new Dictionary<string, object>(), "diplomacy_contract", "diplomacy_queue_" + stage,
                    auditMode, "", "", _ => { recoveryAttempts++; return queued; },
                    deferOnProviderQueueTimeout: true);
                var recoveryFailure = DirectorModelFailure(ParseDiplomacyModelOutput(recovered, field, finalCounterDecision), "", false);
                add(stage + "_provider_queue_timeout_defers_evaluation",
                    recoveryAttempts == 1 && new[] { admissionFailure, recoveryFailure }.All(result => !ReadBool(result, "ok", true)
                        && ReadString(result, "status", "") == LlmProviderService.ProviderQueueTimeoutCode
                        && !result.ContainsKey(field) && !result.ContainsKey("actionId") && !result.ContainsKey("eventId")),
                    "Provider queue admission and recovery keep the evaluation pending without producing a ruler choice.");
                queued.Remove("errorCode");
                var providerFailure = DirectorModelFailure(DiplomacyProviderFailure(queued, ""), "", false);
                add(stage + "_provider_failure_without_queue_code_still_pauses",
                    !ReadBool(providerFailure, "ok", true) && ReadString(providerFailure, "status", "") == "paused",
                    "A provider failure without the queue code still reaches the outage path, regardless of its message.");

                foreach (var (kind, content) in new[]
                {
                    ("malformed", "{\"" + field + "\":"),
                    ("null", "null"),
                    ("missing_choice", "{}"),
                    ("null_choice", "{\"" + field + "\":null}")
                })
                {
                    Dictionary<string, object> result = ParseDiplomacyModelOutput(Output(content), field, finalCounterDecision);
                    Dictionary<string, object> evaluation = DirectorModelFailure(result, "", false);
                    add(stage + "_" + kind + "_has_no_ruler_choice",
                        !ReadBool(result, "ok", true) && !result.ContainsKey(field)
                            && ReadBool(evaluation, "ok", false)
                            && ReadString(evaluation, "status", "") == "model_output_unusable"
                            && !evaluation.ContainsKey("actionId") && !evaluation.ContainsKey("eventId"),
                        "Unusable output cannot enter the political outcome path or trigger the client outage retry.");
                }
            }

            int legacyRecoveryAttempts = 0;
            var legacyRecovery = ConversationResponseService.RetryMalformedStructuredResponse(Output("{}"),
                new Dictionary<string, object>(), "diplomacy_contract", "diplomacy_referral_queue",
                "diplomacy_response", "", "", _ =>
                {
                    legacyRecoveryAttempts++;
                    return new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["errorCode"] = LlmProviderService.ProviderQueueTimeoutCode
                    };
                });
            var referralFailure = ParseDiplomacyModelOutput(legacyRecovery, "response");
            add("resident_ambassador_recovery_exhaustion_remains_technical_failure",
                legacyRecoveryAttempts == 2 && !ReadBool(referralFailure, "ok", true)
                    && ReadBool(referralFailure, "formatFallback", false)
                    && !referralFailure.ContainsKey("response"),
                "Callers keeping the existing recovery policy still receive a technical format failure after bounded exhaustion.");

            Dictionary<string, object> noAction = ParseDiplomacyModelOutput(Output("{\"decision\":\"none\"}"), "decision");
            add("initiative_explicit_no_action_remains_a_choice",
                ReadBool(noAction, "ok", false) && ReadString(ReadDictionary(noAction, "decision"), "decision", "") == "none",
                "A usable, explicit no-action decision can still consume an opportunity.");

            Dictionary<string, object> secondCounter = ParseDiplomacyModelOutput(Output("{\"response\":\"counter\"}"), "response", true);
            Dictionary<string, object> firstCounter = ParseDiplomacyModelOutput(Output("{\"response\":\"counter\"}"), "response");
            add("negotiation_allows_only_one_counteroffer",
                ReadBool(firstCounter, "ok", false) && !ReadBool(secondCounter, "ok", true)
                    && !secondCounter.ContainsKey("response"),
                "The final reply requires an explicit acceptance or refusal and cannot extend the negotiation.");

            Dictionary<string, object> exhausted = ParseDiplomacyModelOutput(Output("{\"response\":\"refuse\"}", false), "response");
            add("failed_recovery_cannot_supply_a_ruler_choice",
                !ReadBool(exhausted, "ok", true) && !exhausted.ContainsKey("response")
                    && !ReadBool(DirectorModelFailure(exhausted, "", true), "ok", true),
                "Content retained by a failed recovery is ignored and the debug initiative reports the technical error.");

            Dictionary<string, object> proposer = TestDirectorKingdom("proposer", false);
            Dictionary<string, object> responder = TestDirectorKingdom("responder", false);
            Dictionary<string, object> candidate = new Dictionary<string, object> { ["command"] = "make_peace" };
            foreach (bool counter in new[] { false, true })
            {
                foreach (var (choice, willingness, expected) in new[] { ("refuse", 0, false), ("accept", 100, true) })
                {
                    string content = "{\"response\":\"" + choice + "\",\"baseWillingness\":"
                        + willingness.ToString(CultureInfo.InvariantCulture) + "}";
                    Dictionary<string, object> output = ParseDiplomacyModelOutput(Output(content), "response", counter);
                    Dictionary<string, object> answer = ReadDictionary(output, "response");
                    string stage = counter ? "counteroffer" : "proposal";
                    bool canResolve = ReadBool(output, "ok", false) && ReadString(answer, "response", "") == choice;
                    bool accepted = canResolve && ResolveAllianceAcceptance("diplomacy_contract", 70d,
                        new Dictionary<string, object>(), proposer, responder, candidate, answer, counter, out _);
                    add(stage + "_explicit_" + choice + "_retains_willingness_roll", canResolve && accepted == expected,
                        "Usable responses still yield the authoritative willingness outcome.");
                }
            }
        }
#endif

#if !REIGN_EXCLUDE_VERIFICATION
        private static void AddDirectorRecurringTributeDispatchSelfTests(Action<string, bool, string> add)
        {
            const string openingTerms = "Khuzaits to pay northern Empire 150 denars each day for 360 days";
            const string demand = "Khuzaits to pay northern Empire 300 denars each day for 360 days";
            const string offer = "northern Empire to pay Khuzaits 300 denars each day for 360 days";
            const string inconsistentCounter = "Let him send a richer purse, and I will grant him his silence.";
            const string inconsistentRefusal = "I will not fill Imperial coffers.";
            var khuzaits = TestDirectorKingdom("khuzait", false, "empire");
            khuzaits["name"] = "Khuzaits";
            khuzaits["leaderName"] = "Monchug";
            var empire = TestDirectorKingdom("empire", false, "khuzait");
            empire["name"] = "northern Empire";
            empire["leaderName"] = "Lucon";
            var world = new Dictionary<string, object>
            {
                ["kingdoms"] = new ArrayList { khuzaits, empire },
                ["clans"] = new ArrayList
                {
                    new Dictionary<string, object> { ["clanId"] = "khuzait_clan", ["kingdomId"] = "khuzait" },
                    new Dictionary<string, object> { ["clanId"] = "empire_clan", ["kingdomId"] = "empire" }
                },
                ["settlements"] = new ArrayList
                {
                    new Dictionary<string, object> { ["settlementId"] = "town_khuzait", ["ownerKingdomId"] = "khuzait" }
                }
            };
            var opening = BuildDirectorCandidate(new Dictionary<string, object>
            {
                ["command"] = "offer_tribute_peace", ["targetKingdomId"] = "empire",
                ["terms"] = new Dictionary<string, object> { ["dailyTribute"] = 150, ["durationDays"] = 360 },
                ["publicReason"] = "Let the Imperials take their silver and their silence."
            }, khuzaits);
            ApplyDirectorTargetIdentity(opening, empire);
            string openingPrompt = DirectorResponseProposalText(opening, khuzaits, empire, world, true);
            add("peace_tribute_opening_prompt_names_payer_and_excludes_generated_reason",
                openingPrompt.Contains(openingTerms) && !openingPrompt.Contains("their silence"),
                "The first responder sees Monchug's exact tribute terms independently of his generated explanation.");

            foreach (var (command, exactTerms, oppositeTerms, actionType, quote) in new[]
            {
                ("offer_tribute_peace", offer, demand, "DiplomacyOfferTributePeace", "My realm will pay the tribute if we make peace."),
                ("demand_reparations_peace", demand, offer, "DiplomacyDemandReparationsPeace", "If you want peace, your realm must pay the tribute."),
                ("make_peace", "peace without reparations or tribute", offer, "DiplomacyMakePeace", "Let there be peace without tribute.")
            })
            {
                bool tribute = command != "make_peace";
                var counter = ApplyCounteroffer(opening, new Dictionary<string, object>
                {
                    ["command"] = command, ["publicReason"] = inconsistentCounter,
                    ["terms"] = tribute
                        ? new Dictionary<string, object> { ["dailyTribute"] = 300, ["durationDays"] = 360 }
                        : new Dictionary<string, object>()
                });
                var issues = ValidateDirectorCounteroffer(counter, khuzaits, empire, world, "", "peace", "empire", out var execution);
                string replyPrompt = DirectorResponseProposalText(execution, empire, khuzaits, world, true, tributeInOpening: true);
                var normalized = ActionPipelineService.NormalizeActionCommand(execution, "peace_tribute_dispatch_selftest",
                    out var normalizationIssues, BuildDirectorNormalizationPayload(world, tribute ? empire : khuzaits), "");
                var executionTerms = TryParseJsonObject(ReadString(normalized, "termsJson", "{}"));
                var declined = BuildDiplomaticEvent("test", 91169.68481854862, khuzaits, empire, opening, counter, false,
                    "counteroffer_refused", inconsistentCounter, "", inconsistentRefusal, "", tribute, inconsistentCounter, inconsistentRefusal, world);
                var accepted = BuildDiplomaticEvent("test", 91169.68481854862, khuzaits, empire, opening, counter, true,
                    "counteroffer_accepted", inconsistentCounter, "action", inconsistentRefusal, "", tribute, inconsistentCounter, inconsistentRefusal, world);
                bool pendingIsPrivate = !IsPublicDirectorAnnouncement(accepted);
                accepted["executionStatus"] = "completed";
                accepted["announcementReady"] = true;
                bool completed = TryFinalizeDirectorDispatch(accepted);
                string declinedText = JoinDirectorDispatchReport(declined);
                string acceptedText = JoinDirectorDispatchReport(accepted);
                add("peace_tribute_response_and_dispatch_" + command,
                    issues.Count == 0 && normalizationIssues.Count == 0
                    && ReadString(normalized, "type", "") == actionType
                    && ReadString(normalized, "actorKingdomStringId", "") == (tribute ? "empire" : "khuzait")
                    && ReadString(normalized, "targetKingdomStringId", "") == (tribute ? "khuzait" : "empire")
                    && ReadInt(executionTerms, "dailyTribute", 0) == (tribute ? 300 : 0)
                    && ReadInt(executionTerms, "durationDays", 0) == (tribute ? 360 : 0)
                    && replyPrompt.Contains(exactTerms) && !replyPrompt.Contains(inconsistentCounter)
                    && ReadString(declined, "executionStatus", "") == "not_required"
                    && ReadString(declined, "actionId", "") == ""
                    && declinedText.Contains("without an accord") && declinedText.Contains(openingTerms)
                    && declinedText.Contains("Lucon's counter called for " + exactTerms)
                    && declinedText.Contains("Lucon answered, \u201c" + quote + "\u201d")
                    && acceptedText.Contains("Lucon answered, \u201c" + quote + "\u201d")
                    && pendingIsPrivate && completed && acceptedText.Contains("The agreement calls for " + exactTerms)
                    && !declinedText.Contains(oppositeTerms) && !acceptedText.Contains(oppositeTerms)
                    && !declinedText.Contains(inconsistentCounter) && !declinedText.Contains(inconsistentRefusal)
                    && !acceptedText.Contains(inconsistentCounter) && !acceptedText.Contains(inconsistentRefusal),
                    string.Join("; ", issues.Concat(normalizationIssues).DefaultIfEmpty(
                        "The reply, normalized action and Herald use the command's payer and duration; a refusal has no action.")));
            }
        }

        private static void AddDirectorPeaceCounterofferSelfTests(Action<string, bool, string> add)
        {
            const string openingReason = "The Aserai offer a clean peace.";
            const string counterReason = "The Aserai must pay us 150,000 gold for peace.";
            const string finalReason = "I would put my seal to terms that let my riders go home.";
            const string publicCounter = "I will ask my nobles to put up their swords when our losses are acknowledged.";
            const double worldDay = 91120d;
            var aserai = TestDirectorKingdom("aserai", false, "empire_s");
            var empire = TestDirectorKingdom("empire_s", false, "aserai");
            aserai["name"] = "Aserai";
            aserai["leaderName"] = "Unqid";
            aserai["leaderGold"] = 224915;
            empire["name"] = "Southern Empire";
            empire["leaderName"] = "Rhagaea";
            empire["leaderGold"] = 127346;
            var world = new Dictionary<string, object>
            {
                ["kingdoms"] = new ArrayList { aserai, empire },
                ["clans"] = new ArrayList
                {
                    new Dictionary<string, object> { ["clanId"] = "aserai_clan", ["kingdomId"] = "aserai" },
                    new Dictionary<string, object> { ["clanId"] = "empire_s_clan", ["kingdomId"] = "empire_s" }
                },
                ["settlements"] = new ArrayList
                {
                    new Dictionary<string, object> { ["settlementId"] = "town_aserai", ["ownerKingdomId"] = "aserai" }
                }
            };
            var opening = BuildDirectorCandidate(new Dictionary<string, object>
            {
                ["command"] = "make_peace", ["targetKingdomId"] = "empire_s",
                ["publicReason"] = openingReason
            }, aserai);
            ApplyDirectorTargetIdentity(opening, empire);
            opening["requiredPolarity"] = "positive";

            List<string> ValidateCounter(Dictionary<string, object> proposal, out Dictionary<string, object> execution,
                string player = "", string mode = "peace", string fixedTarget = "empire_s") =>
                ValidateDirectorCounteroffer(proposal, aserai, empire, world, player, mode, fixedTarget, out execution);

            var terms = new Dictionary<string, object> { ["reparationsGold"] = 150000, ["durationDays"] = 252 };
            var answer = new Dictionary<string, object>
            {
                ["command"] = "demand_reparations_peace", ["terms"] = terms, ["publicReason"] = counterReason,
                ["actorKingdomStringId"] = "foreign_actor", ["targetKingdomId"] = "foreign_target"
            };
            var counter = ApplyCounteroffer(opening, answer);
            List<string> issues = ValidateCounter(counter, out var executable);
            Dictionary<string, object> normalized = ActionPipelineService.NormalizeActionCommand(executable,
                "director_peace_counteroffer_selftest", out List<string> normalizationIssues,
                BuildDirectorNormalizationPayload(world, empire), counterReason);
            var normalizedTerms = TryParseJsonObject(ReadString(normalized, "termsJson", "{}"));
            add("peace_counter_demand_debits_original_proposer", issues.Count == 0 && normalizationIssues.Count == 0
                && ReadString(normalized, "type", "") == "DiplomacyDemandReparationsPeace"
                && ReadString(normalized, "actorKingdomStringId", "") == "empire_s"
                && ReadString(normalized, "targetKingdomStringId", "") == "aserai"
                && ReadString(normalized, "actorHeroStringId", "") == "empire_s_ruler"
                && ReadString(normalized, "targetHeroStringId", "") == "aserai_ruler"
                && ReadString(normalized, "actorClanStringId", "") == "empire_s_clan"
                && ReadString(normalized, "targetClanStringId", "") == "aserai_clan"
                && ReadInt(normalizedTerms, "reparationsGold", 0) == 150000
                && ReadInt(normalizedTerms, "durationDays", 0) == 252,
                string.Join("; ", issues.Concat(normalizationIssues).DefaultIfEmpty(
                    "Reparations queue Southern Empire as demanding actor and Aserai as the paying target.")));

            var acceptedEvent = BuildDiplomaticEvent("test", worldDay, aserai, empire, opening, counter,
                true, "counteroffer_accepted", counterReason, "action", finalReason, "", true, publicCounter, finalReason);
            bool pendingIsPrivate = !IsPublicDirectorAnnouncement(acceptedEvent)
                && ReadString(acceptedEvent, "summary", "") == "";
            acceptedEvent["executionStatus"] = "completed";
            acceptedEvent["announcementReady"] = true;
            bool dispatchCompleted = TryFinalizeDirectorDispatch(acceptedEvent);
            add("peace_counter_receipt_preserves_each_rulers_words", pendingIsPrivate && dispatchCompleted
                && ReadString(acceptedEvent, "actorHeroId", "") == "aserai_ruler"
                && ReadString(acceptedEvent, "targetHeroId", "") == "empire_s_ruler"
                && ReadString(ReadDictionary(acceptedEvent, "originalProposal"), "command", "") == "make_peace"
                && ReadString(acceptedEvent, "actorPublicReason", "") == openingReason
                && ReadString(acceptedEvent, "summary", "").Contains("Unqid replied, \u201c" + finalReason + "\u201d")
                && ReadString(acceptedEvent, "initiatorAnswerReason", "") == finalReason
                && ReadString(acceptedEvent, "targetPublicReason", "") == counterReason
                && ReadString(acceptedEvent, "termsText", "").Contains("Aserai to pay Southern Empire 150,000 denars"),
                "Original terms and final decision are attributed to the initiator and revised terms to the countering ruler.");

            aserai["leaderGold"] = 149999;
            List<string> unaffordable = ValidateCounter(counter, out _);
            string failure = InvalidCounterofferPublicReason(counter, unaffordable);
            var refusedEvent = BuildDiplomaticEvent("test", worldDay, aserai, empire, opening, counter,
                false, "counteroffer_invalid", counterReason, "", "", failure, true);
            add("peace_counter_rejects_unfunded_actual_payer", unaffordable.Any(x => x.Contains("target cannot afford"))
                && ReadString(refusedEvent, "summary", "").Contains(failure)
                && ReadString(refusedEvent, "actorPublicReason", "") == openingReason
                && ReadString(refusedEvent, "targetPublicReason", "") == counterReason
                && ReadString(refusedEvent, "actionId", "").Length == 0,
                "Unaffordable terms are discarded and the system explanation appears outside both rulers' quotes.");
            aserai.Remove("leaderGold");
            add("peace_counter_missing_payer_balance_fails_closed",
                ValidateCounter(counter, out _).Any(x => x.Contains("balance is unavailable")), "Recipient wealth cannot stand in for the actual payer's balance.");
            aserai["leaderGold"] = 224915;

            var tribute = ApplyCounteroffer(opening, new Dictionary<string, object>
            {
                ["command"] = "offer_tribute_peace",
                ["terms"] = new Dictionary<string, object> { ["dailyTribute"] = 100, ["durationDays"] = 30 }
            });
            List<string> tributeIssues = ValidateCounter(tribute, out var tributeExecution);
            var cleanPeace = BuildDirectorCounterofferExecutionCandidate(
                ApplyCounteroffer(opening, new Dictionary<string, object> { ["command"] = "make_peace" }), aserai, empire);
            var alliance = ApplyCounteroffer(opening, new Dictionary<string, object>
            {
                ["command"] = "diplomatic_package",
                ["terms"] = new Dictionary<string, object>
                {
                    ["treatyKind"] = "alliance_package", ["goldFromHeroStringId"] = "empire_s_ruler",
                    ["goldToHeroStringId"] = "aserai_ruler", ["gold"] = 1000
                }
            });
            add("peace_counter_only_projects_directional_commands",
                ReadString(tributeExecution, "actorKingdomStringId", "") == "empire_s"
                && tributeIssues.Count == 0
                && ReadString(cleanPeace, "actorKingdomStringId", "") == "aserai"
                && ReferenceEquals(alliance, BuildDirectorCounterofferExecutionCandidate(alliance, aserai, empire)),
                "Tribute offers pay from their author. Clean peace and explicitly directed alliance packages keep established roles.");

            var territorialCounter = ApplyCounteroffer(opening, new Dictionary<string, object>
            {
                ["command"] = "demand_settlement_peace", ["targetSettlementId"] = "town_aserai", ["terms"] = terms
            });
            add("peace_counter_validates_land_and_gold_against_executing_roles",
                ValidateCounter(territorialCounter, out _).Count == 0,
                "A settlement-and-gold counteroffer checks holdings and the ruler balance of the kingdom yielding both.");
            var unilateral = ApplyCounteroffer(opening, new Dictionary<string, object> { ["command"] = "break_treaty" });
            add("peace_counter_preserves_negotiation_safety_gates",
                ValidateCounter(counter, out _, fixedTarget: "other").Any(x => x.Contains("evaluated war"))
                && ValidateCounter(counter, out _, player: "empire_s").Any(x => x.Contains("player kingdom"))
                && ValidateCounter(unilateral, out _).Any(x => x.Contains("polarity"))
                && ValidateCounter(unilateral, out _, mode: "expansion").Any(x => x.Contains("bilateral")),
                "Execution roles cannot change the fixed pair, authorize a player action or bypass intent and polarity.");

            const string tributeReason = "The Aserai must pay the Empire 600 gold a day for 120 days.";
            var tributeAnswer = ReadDictionary(ParseDiplomacyModelOutput(new Dictionary<string, object>
            {
                ["ok"] = true,
                ["content"] = "{\"response\":\"counter\",\"command\":\"demand_reparations_peace\","
                    + "\"publicReason\":\"" + tributeReason + "\",\"terms\":{\"tributeDays\":120,\"dailyTribute\":600}}"
            }, "response"), "response");
            var recurringCounter = ApplyCounteroffer(opening, tributeAnswer);
            List<string> recurringIssues = ValidateCounter(recurringCounter, out var recurringExecution);
            var recurringRecord = ActionPipelineService.NormalizeActionCommand(recurringExecution,
                "director_tribute_counteroffer_selftest", out List<string> recurringNormalizationIssues,
                BuildDirectorNormalizationPayload(world, empire), tributeReason);
            var recurringTerms = TryParseJsonObject(ReadString(recurringRecord, "termsJson", "{}"));
            var recurringReceipt = BuildDiplomaticEvent("test", worldDay, aserai, empire, opening, recurringCounter,
                false, "counteroffer_refused", tributeReason, "", finalReason, "", true);
            add("peace_counter_normalizes_observed_tribute_duration", recurringIssues.Count == 0
                && recurringNormalizationIssues.Count == 0
                && ReadString(recurringRecord, "type", "") == "DiplomacyDemandReparationsPeace"
                && ReadString(recurringRecord, "actorKingdomStringId", "") == "empire_s"
                && ReadString(recurringRecord, "targetKingdomStringId", "") == "aserai"
                && ReadInt(recurringTerms, "dailyTribute", 0) == 600
                && ReadInt(recurringTerms, "durationDays", 0) == 120
                && !recurringTerms.ContainsKey("tributeDays")
                && ReadInt(ReadDictionary(recurringReceipt, "terms"), "durationDays", 0) == 120
                && ReadString(recurringReceipt, "termsText", "").Contains("Aserai to pay Southern Empire 600 denars each day for 120 days")
                && ReadInt(ReadDictionary(ApplyCounteroffer(opening, tributeAnswer), "terms"), "tributeDays", 0) == 120,
                "The exact provider JSON authorizes Aserai-to-Empire tribute for 120 days; the shared replacement keeps its source values.");

            Dictionary<string, object> TributeCounter(string replacement, params (string Key, object Value)[] duration)
            {
                var proposedTerms = new Dictionary<string, object> { ["dailyTribute"] = 600 };
                foreach (var term in duration) proposedTerms[term.Key] = term.Value;
                return ApplyCounteroffer(opening, new Dictionary<string, object>
                    { ["command"] = replacement, ["terms"] = proposedTerms });
            }

            const string demandTribute = "demand_reparations_peace";
            var matchingDuration = TributeCounter(demandTribute, ("durationDays", 120), ("tributeDays", 120));
            var offeredDuration = TributeCounter("offer_tribute_peace", ("tributeDays", 120));
            add("peace_counter_matching_and_offered_tribute_durations",
                ValidateCounter(matchingDuration, out var matchingExecution).Count == 0
                && ReadInt(ReadDictionary(matchingExecution, "terms"), "durationDays", 0) == 120
                && !ReadDictionary(matchingExecution, "terms").ContainsKey("tributeDays")
                && ValidateCounter(offeredDuration, out var offeredExecution).Count == 0
                && ReadString(offeredExecution, "actorKingdomStringId", "") == "empire_s"
                && ReadInt(ReadDictionary(offeredExecution, "terms"), "durationDays", 0) == 120,
                "Equal fields collapse to one canonical duration, and tribute offered by the countering ruler still pays toward the original proposer.");

            var conflictingDuration = TributeCounter(demandTribute, ("durationDays", 90), ("tributeDays", 120));
            List<string> conflictingIssues = ValidateCounter(conflictingDuration, out _);
            add("peace_counter_missing_conflicting_and_malformed_tribute_durations_fail_closed",
                conflictingIssues.Any(x => x.Contains("same duration"))
                && InvalidCounterofferPublicReason(conflictingDuration, conflictingIssues).Contains("single valid duration")
                && ValidateCounter(TributeCounter(demandTribute), out _).Any(x => x.Contains("durationDays"))
                && ValidateCounter(TributeCounter(demandTribute, ("durationDays", "120 days"), ("tributeDays", 120)),
                    out _).Any(x => x.Contains("positive integer durationDays"))
                && new object[] { null, false, 0, -120, 120.5m, 2147483648L, "120" }.All(badValue =>
                    ValidateCounter(TributeCounter(demandTribute, ("durationDays", 120), ("tributeDays", badValue)),
                        out _).Any(x => x.Contains("positive integer durationDays"))),
                "A missing, contradictory, non-integer, nonpositive or overflowing duration cannot supply a payable term.");

            var excessiveTribute = TributeCounter(demandTribute, ("tributeDays", 120));
            ReadDictionary(excessiveTribute, "terms")["dailyTribute"] = 5000001;
            add("peace_counter_tribute_duration_does_not_bypass_amount_ceiling",
                ValidateCounter(excessiveTribute, out _).Any(x => x.Contains("dailyTribute exceeds")),
                "A valid duration does not authorize a recurring payment above the diplomacy safety ceiling.");

            Dictionary<string, object> DailyGoldCounter(string command, object amount, params (string Key, object Value)[] extra)
            {
                var payment = new Dictionary<string, object> { ["dailyGold"] = amount, ["tributeDays"] = 120 };
                foreach (var term in extra) payment[term.Key] = term.Value;
                return ApplyCounteroffer(opening, new Dictionary<string, object>
                    { ["command"] = command, ["terms"] = payment, ["publicReason"] = tributeReason });
            }
            var aliasCounter = DailyGoldCounter(demandTribute, 600);
            var aliasIssues = ValidateCounter(aliasCounter, out var aliasExecution);
            var aliasRecord = ActionPipelineService.NormalizeActionCommand(aliasExecution,
                "director_daily_gold_counteroffer_selftest", out List<string> aliasNormalizationIssues,
                BuildDirectorNormalizationPayload(world, empire), tributeReason);
            var aliasTerms = TryParseJsonObject(ReadString(aliasRecord, "termsJson", "{}"));
            const string counterSpeech = "My people have borne the cost of this war. I ask the Aserai to share that burden.";
            var aliasNotice = ProjectDiplomaticAnnouncement(BuildDiplomaticEvent("test", worldDay, aserai, empire,
                opening, aliasCounter, false, "counteroffer_refused", tributeReason, "", finalReason, "", true,
                counterSpeech, finalReason), false);
            add("peace_counter_daily_gold_canonical_execution_and_herald", aliasIssues.Count == 0
                && aliasNormalizationIssues.Count == 0
                && ReadString(aliasRecord, "actorKingdomStringId", "") == "empire_s"
                && ReadString(aliasRecord, "targetKingdomStringId", "") == "aserai"
                && ReadInt(aliasTerms, "dailyTribute", 0) == 600 && ReadInt(aliasTerms, "durationDays", 0) == 120
                && !aliasTerms.ContainsKey("dailyGold") && !aliasTerms.ContainsKey("tributeDays")
                && ReadInt(aliasTerms, "reparationsGold", 0) == 0
                && ReadString(aliasNotice, "termsText", "").Contains("Rhagaea's counter called for Aserai to pay Southern Empire 600 denars each day for 120 days.")
                && ReadString(aliasNotice, "summary", "").Contains("Rhagaea answered, \u201cIf you want peace, your realm must pay the tribute.\u201d")
                && ReadString(aliasNotice, "summary", "").Contains("Unqid replied, \u201cMy seal will not be set to these terms.\u201d")
                && !ReadString(aliasNotice, "summary", "").Contains(counterSpeech)
                && !ReadString(aliasNotice, "summary", "").Contains(tributeReason)
                && DirectorDispatchStatement(tributeReason) == "",
                "The Herald attributes the counter to the responding ruler and reports the executable daily amount and duration.");
            var dual = DailyGoldCounter("offer_tribute_peace", 600, ("dailyTribute", 600), ("durationDays", 120));
            var dualIssues = ValidateCounter(dual, out var dualExecution);
            var dualTerms = ReadDictionary(dualExecution, "terms");
            var mixed = DailyGoldCounter(demandTribute, 600, ("reparationsGold", 2000));
            add("peace_counter_daily_gold_agreement_and_reparations", dualIssues.Count == 0
                && ReadInt(dualTerms, "dailyTribute", 0) == 600 && !dualTerms.ContainsKey("dailyGold")
                && ReadString(dualExecution, "actorKingdomStringId", "") == "empire_s"
                && ReadString(dualExecution, "command", "") == "offer_tribute_peace"
                && ValidateCounter(mixed, out var mixedExecution).Count == 0
                && ReadInt(ReadDictionary(mixedExecution, "terms"), "reparationsGold", 0) == 2000
                && ReadInt(ReadDictionary(mixedExecution, "terms"), "dailyTribute", 0) == 600,
                "Matching aliases count once. Tribute offered by the responder and one-time reparations stay distinct.");
            add("peace_counter_daily_gold_rejects_conflicts_and_invalid_amounts",
                ValidateCounter(DailyGoldCounter(demandTribute, 700, ("dailyTribute", 600)), out _)
                    .Any(error => error.Contains("same amount"))
                && ValidateCounter(DailyGoldCounter(demandTribute, 600, ("durationDays", 90)), out _)
                    .Any(error => error.Contains("same duration"))
                && ValidateCounter(DailyGoldCounter(demandTribute, 5000001), out _)
                    .Any(error => error.Contains("dailyTribute exceeds"))
                && new object[] { null, false, 0, -1, 1.5m, 2147483648L, "600" }.All(value =>
                    ValidateCounter(DailyGoldCounter(demandTribute, value, ("dailyTribute", 600)), out _)
                        .Any(error => error.Contains("positive integer dailyTribute"))),
                "A contradictory, malformed or excessive recurring charge cannot authorize execution.");

            AddDirectorDispatchSelfTests(add, aserai, empire, recurringCounter);

            var aseraiState = new Dictionary<string, object>();
            var empireState = new Dictionary<string, object>();
            var state = new Dictionary<string, object>
            {
                ["rulers"] = new Dictionary<string, object> { ["aserai"] = aseraiState, ["empire_s"] = empireState }
            };
            ApplyDirectorCooldowns(state, aseraiState, counter, false, worldDay);
            add("peace_counter_preserves_initiator_and_pair_cooldowns",
                ReadDouble(aseraiState, "lastInitiativeDay", 0) == worldDay
                && !empireState.ContainsKey("lastInitiativeDay")
                && ReadDouble(ReadDictionary(aseraiState, "pairCooldowns"), "empire_s", 0) == worldDay + 15d
                && ReadDouble(ReadDictionary(empireState, "pairCooldowns"), "aserai", 0) == worldDay + 15d,
                "Both sides receive the same pair cooldown and the author of the counter has not spent a separate initiative.");
        }

        private static void AddDirectorDispatchSelfTests(Action<string, bool, string> add,
            Dictionary<string, object> aserai, Dictionary<string, object> empire, Dictionary<string, object> counter)
        {
            const string unqid = "I have no quarrel with the folk who till the Empire's fields. Let me bring my riders home while there is still a home for them to defend.";
            const string rhagaea = "A crown that forgets the cost of its peace will pay it twice. My court has buried enough sons to know the worth of a promise.";
            const string closing = "My tents are open to another embassy, but I will send no such promise back with this one.";
            var initial = BuildDirectorCandidate(new Dictionary<string, object>
                { ["command"] = "make_peace", ["targetKingdomId"] = "empire_s", ["publicReason"] = unqid }, aserai);
            var dispatch = BuildDiplomaticEvent("test", 91120, aserai, empire, initial, counter, false,
                "counteroffer_refused", "Untrusted reason with internal_hero", "", "Fallback reason", "",
                true, rhagaea, closing);
            var popup = ProjectDiplomaticAnnouncement(dispatch, false);
            var history = PublicDiplomaticAnnouncements(new List<Dictionary<string, object>> { dispatch }, 10).Single();
            string RenderView(Dictionary<string, object> view) =>
                Reign.Core.Contracts.World.ReignNewsCopy.AnnouncementReport(
                    ReadString(view, "summary", ""), ReadString(view, "termsText", ""),
                    ReadString(view, "actorName", ""), ReadString(view, "actorPublicReason", ""),
                    ReadString(view, "targetName", ""), ReadString(view, "targetPublicReason", ""), false);
            string popupText = RenderView(popup);
            string speech = ReadString(popup, "summary", "");
            const string openingWords = "Unqid sent word, \u201cLet there be peace without tribute.";
            const string counterWords = "Rhagaea answered, \u201cIf you want peace, your realm must pay the tribute.";
            const string refusalWords = "Unqid replied, \u201cMy seal will not be set to these terms.";
            int start = speech.IndexOf(openingWords, StringComparison.Ordinal);
            int answer = speech.IndexOf(counterWords, StringComparison.Ordinal);
            int reply = speech.IndexOf(refusalWords, StringComparison.Ordinal);
            add("herald_dispatch_uses_consistent_tribute_words_across_views",
                start >= 0 && answer > start && reply > answer
                && !speech.Contains(unqid) && !speech.Contains(rhagaea) && !speech.Contains(closing)
                && speech.Contains("The envoys departed without an accord.")
                && popupText.Contains("Rhagaea's counter called for Aserai to pay Southern Empire 600 denars each day for 120 days.")
                && popupText == RenderView(history)
                && ReadString(popup, "actorPublicReason", "").Length == 0
                && ReadString(popup, "targetPublicReason", "").Length == 0
                && !popup.ContainsKey("dispatchDraft") && !popup.ContainsKey("terms")
                && !popupText.Contains("internal_hero"),
                "Both surfaces preserve the sequence of speakers and state the same exact tribute terms.");

            var pending = BuildDiplomaticEvent("test", 91120, aserai, empire, initial, counter, true,
                "counteroffer_accepted", "", "action", "", "", true, rhagaea, closing);
            var failed = new Dictionary<string, object>(pending) { ["executionStatus"] = "failed" };
            var debug = new Dictionary<string, object>(dispatch) { ["debugMcmTest"] = true };
            bool noPrematureReport = !TryFinalizeDirectorDispatch(pending) && !TryFinalizeDirectorDispatch(failed)
                && PublicDiplomaticAnnouncements(new List<Dictionary<string, object>> { pending, failed, debug }, 10).Count == 0;
            pending["executionStatus"] = "completed";
            pending["announcementReady"] = true;
            add("herald_dispatch_finalizes_only_at_public_disposition",
                noPrematureReport && TryFinalizeDirectorDispatch(pending) && !TryFinalizeDirectorDispatch(pending)
                && IsPublicDirectorAnnouncement(pending)
                && ReadString(pending, "summary", "").Contains("The two realms have made peace.")
                && ReadString(pending, "termsText", "").StartsWith("Unqid's opening offer", StringComparison.Ordinal)
                && ReadString(pending, "termsText", "").Contains("The agreement calls for Aserai to pay Southern Empire"),
                "A pending, failed or debug event cannot enter public history or new director memory; a terminal dispatch renders once.");

            var govt = BuildDiplomaticEvent("test", 91120, aserai, empire, initial, counter, true,
                "counteroffer_accepted", "", "action", "", "", true, rhagaea, closing);
            govt["executionStatus"] = "rejected";
            govt["governmentResolution"] = "government_authorization_refused";
            govt["governmentResolutionMessage"] = "debugMessage internal vote numbers";
            govt["announcementReady"] = true;
            bool governmentFinalized = TryFinalizeDirectorDispatch(govt);
            var governmentPublic = ProjectDiplomaticAnnouncement(govt, true);
            string governmentText = RenderView(governmentPublic);
            add("herald_dispatch_uses_public_government_narration",
                governmentFinalized && !TryFinalizeDirectorDispatch(govt)
                && governmentText.Contains("No agreement took effect.")
                && governmentText.Contains(counterWords, StringComparison.Ordinal)
                && !governmentText.Contains("Unqid replied", StringComparison.Ordinal)
                && !governmentText.Contains("debugMessage", StringComparison.Ordinal)
                && !governmentPublic.ContainsKey("governmentResolutionMessage"),
                "A court's refusal is narrated and earlier counterterms stay proposals; no debug failure or apparent signature is published.");

            string generatedFallback = SelectDiplomaticOutcomeReason(new Dictionary<string, object>(), "accept", false, "", "");
            add("herald_dispatch_rejects_unattributed_or_private_speech",
                generatedFallback == "" && DirectorDispatchStatement(unqid) == unqid
                && new[] { "My base willingness is 62.", "I sent them to empire_s.", "I have signed the treaty.",
                    "In confidence, our treasury balance is slipping.", "I would pay 800 denars." }
                    .All(reason => DirectorDispatchStatement(reason) == ""),
                "Missing model words are omitted. Numeric, internal or falsely executed assertions cannot become a public quote.");

            var legacy = new Dictionary<string, object> { ["announcementReady"] = true,
                ["summary"] = "Saved notice", ["termsText"] = "Saved terms", ["actorPublicReason"] = "Saved reason" };
            var legacyPublic = ProjectDiplomaticAnnouncement(legacy, true);
            add("herald_dispatch_keeps_legacy_public_notice_text",
                !TryFinalizeDirectorDispatch(legacy)
                && ReadString(legacyPublic, "summary", "") == "Saved notice"
                && ReadString(legacyPublic, "termsText", "") == "Saved terms"
                && ReadString(legacyPublic, "actorPublicReason", "") == "Saved reason",
                "Saved pre-dispatch entries replay with their original published fields.");
        }
#endif

        private static Dictionary<string, object> TestDirectorKingdom(string id, bool player, params string[] enemies)
        {
            return new Dictionary<string, object>
            {
                ["kingdomId"] = id,
                ["name"] = id,
                ["leaderHeroId"] = id + "_ruler",
                ["leaderName"] = id + " ruler",
                ["rulingClanId"] = id + "_clan",
                ["isPlayerKingdom"] = player,
                ["strength"] = 1000d,
                ["treasury"] = 100000,
                ["leaderGold"] = 100000,
                ["fiefCount"] = 4,
                ["enemies"] = new ArrayList(enemies ?? new string[0])
            };
        }

        private static Dictionary<string, object> TestDirectorVirtues(double compassion, double boldness, double honor, double loyalty, double responsibility, double courage, double judgment)
        {
            return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["compassion"] = compassion,
                ["boldness"] = boldness,
                ["honor"] = honor,
                ["loyalty"] = loyalty,
                ["responsibility"] = responsibility,
                ["courage"] = courage,
                ["judgment"] = judgment
            };
        }
    }
}
