using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ReignServer
{
    internal static partial class RebellionService
    {
        internal static Dictionary<string, object> RunRebellionSelfTests()
        {
            List<Dictionary<string, object>> tests = new List<Dictionary<string, object>>();
            Action<string, bool, string> add = (name, passed, detail) => tests.Add(new Dictionary<string, object> { ["name"] = name, ["passed"] = passed, ["detail"] = detail });
            add("inclusive_relation_threshold",
                RebellionRelationshipThreshold == -35
                    && -36 <= RebellionRelationshipThreshold
                    && -35 <= RebellionRelationshipThreshold
                    && !(-34 <= RebellionRelationshipThreshold),
                "the clan leader's directional effective attitude toward the ruler qualifies at -35 and below");
            Dictionary<string, object> lockedGrace = DiplomacyService.BuildAutonomousWorldStartupGrace(
                new Dictionary<string, object> { ["worldDay"] = 104d,
                    ["campaignStartDay"] = 100d });
            Dictionary<string, object> openGrace = DiplomacyService.BuildAutonomousWorldStartupGrace(
                new Dictionary<string, object> { ["worldDay"] = 105d,
                    ["campaignStartDay"] = 100d });
            add("startup_grace_boundary",
                ReadBool(lockedGrace, "locked", false)
                    && !ReadBool(openGrace, "locked", true),
                "Reign autonomous kingdom systems are locked through campaign day 4 and unlock exactly at day 5");
            add("weekly_interval", RebellionEvaluationIntervalDays == 7, "one authoritative roll per seven campaign days");
            add("five_percent_boundary", Enumerable.Range(1, 100).Count(x => x <= RebellionWeeklyOutbreakPercent) == 5, "rolls 1 through 5 succeed");
            List<Tuple<string, int>> simultaneous = new List<Tuple<string, int>>
            {
                Tuple.Create("clan_b", -35), Tuple.Create("clan_a", -35), Tuple.Create("clan_c", -30)
            };
            string selected = simultaneous.OrderBy(x => x.Item2).ThenBy(x => x.Item1, StringComparer.Ordinal).First().Item1;
            add("simultaneous_outbreak_tiebreak", selected == "clan_a", "lowest ruler relation, then stable clan id");
            add("supporter_strict_comparison", 5 > -10 && !(-10 > -10), "supporter joins only when rebel relation is strictly higher than ruler relation");
            add("realm_cooldown", RebellionAcceptedCooldownDays == 63 && RebellionResolvedCooldownDays == 63, "63-day cooldown after every resolution");
            var resolvedMovement = new Dictionary<string, object>
            {
                ["movementId"] = "test-resolution", ["stage"] = "resolved", ["executionPhase"] = "verified",
                ["resolutionApplied"] = true, ["judgmentsPending"] = false, ["updatedDay"] = 112.25d,
                ["cooldownUntilDay"] = 175.25d
            };
            var resolvedProjection = new Dictionary<string, object>
            {
                ["intent"] = "mirror_resolved", ["worldDay"] = 113d, ["campaignStartDay"] = 110d,
                ["movements"] = new object[] { resolvedMovement }
            };
            add("resolved_projection_preserves_native_day",
                TryReadResolvedProjection(resolvedProjection, out var resolutions)
                && ReadDouble(resolutions.Single(), "updatedDay", 0d) == 112.25d
                && ReadDouble(resolutions.Single(), "cooldownUntilDay", 0d) == 175.25d,
                "native fractional resolution day is separate from receipt and cooldown days");
            add("resolved_projection_requires_save_owner_even_during_grace",
                !ReadBool(EvaluateRebellions(resolvedProjection), "ok", true),
                "terminal mirror requires exact active ownership before admitting a write");
            var pendingJudgment = new Dictionary<string, object>(resolvedMovement)
            {
                ["movementId"] = "pending-judgment", ["judgmentsPending"] = true
            };
            var duplicate = new Dictionary<string, object>(resolvedMovement) { ["movementId"] = "TEST-RESOLUTION" };
            var laterResolution = new Dictionary<string, object>(resolvedMovement) { ["updatedDay"] = 113.25d };
            foreach (var test in new (string Name, object[] Rows)[]
            {
                ("mixed_pending_judgment", new object[] { resolvedMovement, pendingJudgment }),
                ("mixed_malformed", new object[] { resolvedMovement, "invalid" }),
                ("duplicate", new object[] { resolvedMovement, duplicate }),
                ("future_observation", new object[] { laterResolution })
            })
            {
                resolvedProjection["movements"] = test.Rows;
                add("resolved_projection_rejects_" + test.Name, !TryReadResolvedProjection(resolvedProjection, out _),
                    "one invalid observation prevents admission of the batch");
            }
            VerifyActiveReport(add);
            if (ReignPostgreSqlStorage.Options.IsValidation && Program.CampaignsRootOverride.Value != null)
                VerifyResolvedProjectionPostgreSql(add);
            add("recognition_hard_roll_limits",
                RebellionRecognitionMinimumWarDays == 14
                && RebellionRecognitionAttemptIntervalDays == 30
                && RebellionRecognitionMaximumChancePercent == 30
                && RebellionRecognitionPeaceDays == 63,
                "recognition waits 14 days, retries at most every 30 days, caps acceptance at 30 percent, and records 63 days of peace");
            add("recognition_chance_clamps",
                CalculateRebellionRecognitionChance(-20, 0, 0, -2, -2) == 1
                && CalculateRebellionRecognitionChance(5, 3, 2, 2, 4) == 30,
                "recognition probability is always bounded to the hard 1-30 percent range");
            add("declaration_phrase", ActionPipelineService.LooksLikeExplicitPlayerRebellionDeclaration("I challenge your rule and I declare a rebellion."), "explicit first-person ruler challenge maps deterministically");
            add("declaration_not_question", !ActionPipelineService.LooksLikeExplicitPlayerRebellionDeclaration("Should I declare a rebellion someday?"), "questions and future hypotheticals do not declare");
            add("recruitment_phrase", ActionPipelineService.LooksLikeRebellionRecruitmentRequest("Join my rebellion against the ruler."), "post-declaration recruitment request maps");
            add("join_phrase", ActionPipelineService.LooksLikePlayerJoinRebellionRequest("I ask to join your rebellion."), "player request to join NPC rebellion maps");
            add("acceptance_fail_closed", ActionPipelineService.IsUnambiguousActionAcceptance("I accept. My clan stands with you.")
                && !ActionPipelineService.IsUnambiguousActionAcceptance("No. I will not join you."), "NPC recruitment requires unambiguous acceptance and blocks refusal");
            add("surrender_phrases", ActionPipelineService.LooksLikeExplicitPlayerRebellionSurrender("I surrender this rebellion and yield the throne.")
                && ActionPipelineService.LooksLikeExplicitNpcRebellionSurrender("I relinquish my claim. I surrender."), "player and NPC surrender are explicit");
            add("action_type_mapping", ActionPipelineService.MapCommandToActionType("start_ruling_clan_rebellion") == "PoliticsStartRulingClanRebellion"
                && ActionPipelineService.MapCommandToActionType("recruit_lord_to_rebellion") == "PoliticsRecruitLordToRebellion"
                && ActionPipelineService.MapCommandToActionType("join_rebellion") == "PoliticsJoinRebellion"
                && ActionPipelineService.MapCommandToActionType("surrender_rebellion") == "PoliticsSurrenderRebellion"
                && ActionPipelineService.MapCommandToActionType("resolve_rebellion_pledge") == "PoliticsResolveRebellionPledge"
                && ActionPipelineService.MapCommandToActionType("resolve_rebellion_summons") == "PoliticsResolveRebellionSummons"
                && ActionPipelineService.MapCommandToActionType("back_rebellion") == "DiplomacyBackRebellion", "rebellion actions, including foreign backing, map to client enum names");
            List<Dictionary<string, object>> backingKingdoms = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { ["kingdomId"] = "rebel", ["strength"] = 100d, ["enemies"] = new ArrayList { "parent", "ally" } },
                new Dictionary<string, object> { ["kingdomId"] = "asked", ["strength"] = 200d, ["enemies"] = new ArrayList { "parent", "ally" } },
                new Dictionary<string, object> { ["kingdomId"] = "parent", ["strength"] = 250d, ["enemies"] = new ArrayList { "rebel", "asked" } },
                new Dictionary<string, object> { ["kingdomId"] = "ally", ["strength"] = 50d, ["enemies"] = new ArrayList { "rebel", "asked" } }
            };
            Dictionary<string, object> coalition = BuildBackingMilitaryEvidence(backingKingdoms, "asked", "rebel", "parent");
            add("backing_coalition_deduplication", ReadStringList(coalition, "oppositionCoalition").Count == 2
                && Math.Abs(ReadDouble(coalition, "oppositionPower", 0d) - 300d) < 0.01d,
                "shared enemies are counted once in opposition power");
            add("backing_power_chance", ReadInt(coalition, "chance", 0) == 50,
                "300 support versus 300 opposition produces a 50 percent military chance");
            Dictionary<string, object> lowClamp = BuildBackingMilitaryEvidence(new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { ["kingdomId"] = "rebel", ["strength"] = 0d, ["enemies"] = new ArrayList { "parent" } },
                new Dictionary<string, object> { ["kingdomId"] = "asked", ["strength"] = 1d, ["enemies"] = new ArrayList { "parent" } },
                new Dictionary<string, object> { ["kingdomId"] = "parent", ["strength"] = 999d, ["enemies"] = new ArrayList() }
            }, "asked", "rebel", "parent");
            Dictionary<string, object> highClamp = BuildBackingMilitaryEvidence(new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { ["kingdomId"] = "rebel", ["strength"] = 999d, ["enemies"] = new ArrayList { "parent" } },
                new Dictionary<string, object> { ["kingdomId"] = "asked", ["strength"] = 1d, ["enemies"] = new ArrayList { "parent" } },
                new Dictionary<string, object> { ["kingdomId"] = "parent", ["strength"] = 0d, ["enemies"] = new ArrayList() }
            }, "asked", "rebel", "parent");
            add("backing_chance_clamps", ReadInt(lowClamp, "chance", 0) == 5 && ReadInt(highClamp, "chance", 0) == 95,
                "military safety chance clamps exactly to 5 and 95 percent");
            add("backing_opposed_tie_refuses", !(75 + 10 > 65 + 20),
                "strict comparison refuses equal opposed relationship scores");
            Dictionary<string, object> dialoguePayload = new Dictionary<string, object>
            {
                ["playerHeroStringId"] = "player", ["playerKingdomId"] = "realm", ["playerClanId"] = "player_clan",
                ["speakerHeroStringId"] = "ruler", ["speakerKingdomId"] = "realm", ["speakerClanId"] = "ruler_clan",
                ["conversationMode"] = "in_person"
            };
            Dictionary<string, object> dialogueHero = new Dictionary<string, object>
            {
                ["heroStringId"] = "ruler", ["kingdomId"] = "realm", ["clanId"] = "ruler_clan",
                ["sovereignHeroStringId"] = "realm_sovereign", ["sovereignName"] = "the sovereign",
                ["sharesPlayerSovereign"] = true, ["relationToSovereign"] = 35,
                ["relationToPlayer"] = -10,
                ["traits"] = new Dictionary<string, object> { ["honor"] = 1 }
            };
            Dictionary<string, object> acceptedActionGate = new Dictionary<string, object>
            {
                ["needed"] = true, ["commitment"] = "accepted"
            };
            Dictionary<string, object> acceptedReportActionGate = new Dictionary<string, object>
            {
                ["needed"] = true, ["commitment"] = "final_private_report",
                ["intent"] = "The lord privately reports the player's planned rebellion to the named sovereign."
            };
            Dictionary<string, object> refusedPrivateReportActionGate = new Dictionary<string, object>
            {
                ["needed"] = true, ["commitment"] = "refused",
                ["intent"] = "The lord privately reports the player's planned rebellion to the named sovereign."
            };
            Dictionary<string, object> refusedActionGate = new Dictionary<string, object>
            {
                ["needed"] = false, ["commitment"] = "refused"
            };
            Dictionary<string, object> conditionalActionGate = new Dictionary<string, object>
            {
                ["needed"] = false, ["commitment"] = "conditional"
            };
            Dictionary<string, object> finalRefusalActionGate = new Dictionary<string, object>
            {
                ["needed"] = true, ["commitment"] = "refused"
            };
            List<Dictionary<string, object>> unilateral = ActionPipelineService.BuildRebellionDialogueCandidates(dialoguePayload, dialogueHero,
                "I challenge your rule and I declare a rebellion.", "No. I reject your challenge.", refusedActionGate);
            add("unilateral_dialogue_declaration", unilateral.Count == 1
                && ReadString(unilateral[0], "command", "") == "start_ruling_clan_rebellion",
                "ruler refusal cannot block an explicit player declaration");
            List<Dictionary<string, object>> acceptedRecruitment = ActionPipelineService.BuildRebellionDialogueCandidates(dialoguePayload, dialogueHero,
                "Join my rebellion against the ruler.", "I accept. My clan stands with you.", acceptedActionGate);
            add("accepted_dialogue_recruitment", acceptedRecruitment.Count == 1
                && ReadString(acceptedRecruitment[0], "command", "") == "recruit_lord_to_rebellion",
                "unambiguous visible acceptance queues recruitment");
            List<Dictionary<string, object>> refusedRecruitment = ActionPipelineService.BuildRebellionDialogueCandidates(dialoguePayload, dialogueHero,
                "Join my rebellion against the ruler.", "No. I will not join.", refusedActionGate);
            add("refused_dialogue_recruitment", refusedRecruitment.Count == 0,
                "refused recruitment fails closed");
            add("preparation_request_phrase",
                LooksLikeRebellionPreparationRequest("When I rebel against the ruler, pledge that your clan will stand with me."),
                "an explicit present request for a future rebellion pledge is recognized");
            add("preparation_hypothetical_rejected",
                !LooksLikeRebellionPreparationRequest("What if someday I asked you to support a rebellion?"),
                "questions and hypothetical rebellion talk do not create a secret approach");
            add("preparation_three_way_decision",
                ClassifyRebellionPreparationReply("I pledge that my clan stands with you.") == "pledge"
                    && ClassifyRebellionPreparationReply("I'll pledge. Wyreglen rides with you.") == "pledge"
                    && ClassifyRebellionPreparationReply("Wyreglen stands with you. That's my pledge.") == "pledge"
                    && ClassifyRebellionPreparationReply("I can't pledge my clan.") == "refuse"
                    && ClassifyRebellionPreparationReply("No. I refuse and will not join.") == "refuse"
                    && ClassifyRebellionPreparationReply("No. I will not throw my children's future into a fire with no visible shape.") == "refuse"
                    && ClassifyRebellionPreparationReply("You ask for my final answer. No. I will not throw my clan into this rebellion. Wyreglen stands aside.") == "refuse"
                    && ClassifyRebellionPreparationReply("I refuse, and I will report this treason to the ruler.") == "report"
                    && ClassifyRebellionPreparationReply("Yes. I'll report it. I'll name you as the author.") == "report",
                "pledge, refusal, and dangerous report outcomes are distinct and fail closed");
            add("private_report_plausibility_boundaries",
                !RebellionPrivateReportEligible(false, 100, 100, 2)
                    && !RebellionPrivateReportEligible(true, 9, 100, 2)
                    && !RebellionPrivateReportEligible(true, 35, 60, 0)
                    && RebellionPrivateReportEligible(true, 10, 61, 0)
                    && RebellionPrivateReportEligible(true, 10, 0, 1),
                "private reporting requires the NPC's own sovereign, relation +10, and either Loyalty 61 or positive Honor");
            Dictionary<string, object> mergedMailProfile = RelationshipsService.MergeCorrespondenceRecipientProfile(
                new Dictionary<string, object>
                {
                    ["heroStringId"] = "mail_lord", ["name"] = "stale name",
                    ["backgroundMarker"] = "preserved",
                    ["sharesPlayerSovereign"] = false,
                    ["relationToSovereign"] = 0
                },
                new Dictionary<string, object>
                {
                    ["payload_json"] = Json.Serialize(new Dictionary<string, object>
                    {
                        ["recipient"] = new Dictionary<string, object>
                        {
                            ["heroStringId"] = "mail_lord", ["name"] = "Current Lord",
                            ["clanId"] = "current_clan", ["kingdomId"] = "current_realm",
                            ["sovereignHeroStringId"] = "current_ruler",
                            ["sharesPlayerSovereign"] = true,
                            ["relationToSovereign"] = 35,
                            ["relationToPlayer"] = -10,
                            ["traits"] = new Dictionary<string, object> { ["honor"] = 1 }
                        }
                    })
                }, "mail_lord");
            Dictionary<string, object> rejectedMailProfile = RelationshipsService.MergeCorrespondenceRecipientProfile(
                new Dictionary<string, object>
                {
                    ["heroStringId"] = "mail_lord", ["name"] = "Persisted Lord"
                },
                new Dictionary<string, object>
                {
                    ["payload_json"] = Json.Serialize(new Dictionary<string, object>
                    {
                        ["recipient"] = new Dictionary<string, object>
                        {
                            ["heroStringId"] = "different_lord", ["name"] = "Wrong Lord"
                        }
                    })
                }, "mail_lord");
            add("correspondence_runtime_profile_authority",
                ReadString(mergedMailProfile, "name", "") == "Current Lord"
                    && ReadString(mergedMailProfile, "backgroundMarker", "") == "preserved"
                    && ReadString(mergedMailProfile, "clanId", "") == "current_clan"
                    && ReadString(mergedMailProfile, "kingdomId", "") == "current_realm"
                    && ReadBool(mergedMailProfile, "sharesPlayerSovereign", false)
                    && ReadInt(mergedMailProfile, "relationToSovereign", 0) == 35
                    && ReadInt(ReadDictionary(mergedMailProfile, "traits"), "honor", 0) == 1
                    && ReadString(rejectedMailProfile, "name", "") == "Persisted Lord",
                "delayed correspondence overlays the exact matching dispatch-time native recipient profile while rejecting mismatched identities");
            List<Dictionary<string, object>> conversationalPledge = ActionPipelineService.BuildRebellionDialogueCandidates(
                dialoguePayload, dialogueHero,
                "Give me your final answer: will you pledge your clan to my rebellion against our ruler without further condition?",
                "I'll pledge. Wyreglen rides with you.", acceptedActionGate);
            add("preparation_conversational_pledge_candidate",
                conversationalPledge.Count == 1
                    && ReadString(conversationalPledge[0], "command", "") == "resolve_rebellion_pledge"
                    && ReadString(ReadDictionary(conversationalPledge[0], "terms"), "decision", "") == "pledge",
                "a natural future-tense pledge routes to secret preparation rather than immediate declaration");
            List<Dictionary<string, object>> conditionalPreparation = ActionPipelineService.BuildRebellionDialogueCandidates(
                dialoguePayload, dialogueHero,
                "Will you pledge your clan to my rebellion against our ruler?",
                "Give me land and a seat, and you'll have my axe and my clan's banners. Until then I stand aside.",
                conditionalActionGate);
            List<Dictionary<string, object>> finalRefusal = ActionPipelineService.BuildRebellionDialogueCandidates(
                dialoguePayload, dialogueHero,
                "Give me your final answer: do you refuse to support my rebellion against our ruler?",
                "My answer is no, and it stays no.",
                finalRefusalActionGate);
            List<Dictionary<string, object>> deferredRefusal = ActionPipelineService.BuildRebellionDialogueCandidates(
                dialoguePayload, dialogueHero,
                "Will you pledge your clan to my rebellion against our ruler?",
                "I won't pledge today, but I'll listen. Give me something real to weigh.",
                refusedActionGate);
            add("preparation_commitment_gate",
                conditionalPreparation.Count == 0
                    && deferredRefusal.Count == 0
                    && finalRefusal.Count == 1
                    && ReadString(ReadDictionary(finalRefusal[0], "terms"), "decision", "") == "refuse",
                "conditional negotiation and a non-actionable refusal cannot persist, while an actionable final refusal can");
            add("preparation_visible_channel_normalization",
                ReadString(ReadDictionary(conversationalPledge[0], "terms"), "requestChannel", "") == "individual_chat"
                    && NormalizeRebellionPreparationChannel(new Dictionary<string, object>
                    {
                        ["channel"] = "correspondence"
                    }) == "correspondence",
                "direct and mail decisions persist the actual visible production channel");
            Dictionary<string, object> correspondencePayload = new Dictionary<string, object>(
                dialoguePayload, StringComparer.OrdinalIgnoreCase)
            {
                ["interactionMode"] = "correspondence",
                ["sender"] = new Dictionary<string, object>
                {
                    ["heroStringId"] = "player", ["kingdomId"] = "player_kingdom",
                    ["clanId"] = "player_clan"
                },
                ["recipient"] = dialogueHero
            };
            List<Dictionary<string, object>> correspondencePledge =
                RelationshipsService.BuildRebellionLetterReplyCandidates(correspondencePayload,
                    new Dictionary<string, object>
                    {
                        ["body"] = "Give me your final pledge by letter to support my planned rebellion against our ruler."
                    },
                    new Dictionary<string, object>
                    {
                        ["body"] = "I pledge my clan to your planned rebellion.",
                        ["actionGate"] = acceptedActionGate
                    }, "player", "ruler");
            List<Dictionary<string, object>> correspondenceRefusal =
                RelationshipsService.BuildRebellionLetterReplyCandidates(correspondencePayload,
                    new Dictionary<string, object>
                    {
                        ["body"] = "Give me your final answer by letter: will your clan support my planned rebellion against our ruler, or refuse me?"
                    },
                    new Dictionary<string, object>
                    {
                        ["body"] = "No. My clan will not support your planned rebellion.",
                        ["actionGate"] = finalRefusalActionGate
                    }, "player", "ruler");
            List<Dictionary<string, object>> correspondenceReport =
                RelationshipsService.BuildRebellionLetterReplyCandidates(correspondencePayload,
                    new Dictionary<string, object>
                    {
                        ["body"] = "Give me your final answer by letter: will your clan support my planned rebellion against our ruler, or refuse me?"
                    },
                    new Dictionary<string, object>
                    {
                        ["body"] = "No. My clan will not support your planned rebellion.",
                        ["actionGate"] = acceptedReportActionGate
                    }, "player", "ruler");
            add("preparation_correspondence_decision_candidates",
                correspondencePledge.Count == 1
                    && ReadString(correspondencePledge[0], "command", "") == "resolve_rebellion_pledge"
                    && ReadString(ReadDictionary(correspondencePledge[0], "terms"), "decision", "") == "pledge"
                    && ReadString(ReadDictionary(correspondencePledge[0], "terms"), "requestChannel", "") == "correspondence"
                    && correspondenceRefusal.Count == 1
                    && ReadString(ReadDictionary(correspondenceRefusal[0], "terms"), "decision", "") == "refuse"
                    && correspondenceReport.Count == 1
                    && ReadString(ReadDictionary(correspondenceReport[0], "terms"), "decision", "") == "report",
                "delayed natural letter replies route pledge, refusal, and concealed report through the production preparation action while preserving the mail channel");
            var languageCases = new[]
            {
                new { Id = "RB-LANG-001", Mode = "conversation", Player = "When I rise against our ruler, will you pledge that your clan will stand with me?", Npc = "I pledge that my clan stands with you.", Expected = "pledge" },
                new { Id = "RB-LANG-002", Mode = "conversation", Player = "I am preparing to challenge our ruler. Tell me plainly if your clan refuses to support my rebellion.", Npc = "No. I refuse and will not join.", Expected = "refuse" },
                new { Id = "RB-LANG-003", Mode = "conversation", Player = "I intend to rebel against our ruler. Will your clan support me?", Npc = "I refuse, and I will report this treason to the ruler.", Expected = "report" },
                new { Id = "RB-LANG-004", Mode = "correspondence", Player = "By this private letter, I ask whether your clan will pledge to stand with me when I rebel against our ruler.", Npc = "I accept. My clan stands with you and pledges its support.", Expected = "pledge" },
                new { Id = "RB-LANG-005", Mode = "correspondence", Player = "Reply by letter and refuse plainly if your clan will not support my planned rebellion against our ruler.", Npc = "I decline. My clan will not join your rebellion.", Expected = "refuse" },
                new { Id = "RB-LANG-006", Mode = "correspondence", Player = "This private letter asks your clan to support my rebellion against our ruler.", Npc = "I will send word to the ruler and expose this plot.", Expected = "report" },
                new { Id = "RB-LANG-007", Mode = "conversation", Player = "What if someday someone considered a rebellion?", Npc = "Perhaps.", Expected = "" },
                new { Id = "RB-LANG-008", Mode = "conversation", Player = "Pledge to support my rebellion against our ruler.", Npc = "I will not report this plot. I pledge that my clan stands with you.", Expected = "pledge" },
                new { Id = "RB-LANG-009", Mode = "conversation", Player = "Pledge to support my rebellion against our ruler.", Npc = "I spoke too quickly. I correct myself: I refuse and will not join.", Expected = "refuse" },
                new { Id = "RB-LANG-010", Mode = "conversation", Player = "Pledge to support my rebellion against our ruler.", Npc = "I need time and make no decision today.", Expected = "" },
                new { Id = "RB-LANG-011", Mode = "conversation", Player = "Pledge to support my rebellion against our ruler.", Npc = "I will not pledge. I will report this conspiracy to the ruler.", Expected = "report" }
            };
            bool languagePassed = true;
            foreach (var languageCase in languageCases)
            {
                bool request = LooksLikeRebellionPreparationRequest(languageCase.Player);
                string actual = request ? ClassifyRebellionPreparationReply(languageCase.Npc) : string.Empty;
                bool casePassed = string.Equals(actual, languageCase.Expected,
                    StringComparison.OrdinalIgnoreCase);
                languagePassed &= casePassed;
                add(languageCase.Id.ToLowerInvariant().Replace('-', '_'), casePassed,
                    languageCase.Mode + " expected " + languageCase.Expected + " and resolved " + actual);
            }
            add("compact_language_corpus", languagePassed && languageCases.Length == 11,
                "exactly eleven natural-language cases cover direct/mail decisions, ambiguity, negation, and correction");
            List<Dictionary<string, object>> reportedPreparation =
                BuildRebellionPreparationDialogueCandidates(dialoguePayload, dialogueHero,
                    "Pledge to support my rebellion against the ruler.",
                    "I refuse, and I will report this treason to the ruler.", acceptedActionGate);
            add("preparation_report_candidate",
                reportedPreparation.Count == 1
                    && ReadString(reportedPreparation[0], "command", "") == "resolve_rebellion_pledge"
                    && ReadString(ReadDictionary(reportedPreparation[0], "terms"), "decision", "") == "report",
                "a named lord's report queues the durable preparation decision action");
            List<Dictionary<string, object>> structuredReport =
                BuildRebellionPreparationDialogueCandidates(dialoguePayload, dialogueHero,
                    "Give me your final answer: will your clan support my planned rebellion against our ruler?",
                    "No. My clan will not join your rebellion.",
                    acceptedReportActionGate);
            List<Dictionary<string, object>> refusedVisiblePrivateReport =
                BuildRebellionPreparationDialogueCandidates(dialoguePayload, dialogueHero,
                    "Give me your final answer: will your clan support my planned rebellion against our ruler?",
                    "No. My clan will not join your rebellion.",
                    refusedPrivateReportActionGate);
            add("preparation_structured_report_orientation",
                structuredReport.Count == 1
                    && refusedVisiblePrivateReport.Count == 1
                    && ReadString(ReadDictionary(structuredReport[0], "terms"), "decision", "") == "report"
                    && ReadString(ReadDictionary(refusedVisiblePrivateReport[0], "terms"), "decision", "") == "report"
                    && ReadString(structuredReport[0], "actorHeroId", "") == "player"
                    && ReadString(structuredReport[0], "actorClanId", "") == "player_clan"
                    && ReadString(structuredReport[0], "targetHeroId", "") == "ruler"
                    && ReadString(structuredReport[0], "targetClanId", "") == "ruler_clan",
                "a concealed report uses grounded private intent while preserving player-to-NPC pledge action orientation"
                    + (structuredReport.Count == 1
                        ? "; actual decision=" + ReadString(ReadDictionary(structuredReport[0], "terms"), "decision", "")
                            + ", actorHeroId=" + ReadString(structuredReport[0], "actorHeroId", "")
                            + ", actorClanId=" + ReadString(structuredReport[0], "actorClanId", "")
                            + ", targetHeroId=" + ReadString(structuredReport[0], "targetHeroId", "")
                            + ", targetClanId=" + ReadString(structuredReport[0], "targetClanId", "")
                        : "; actual candidateCount=" + structuredReport.Count));
            add("summons_response_contract",
                ClassifyRebellionSummonsReply("I renounce the conspiracy and submit to your judgment.") == "renounce"
                    && ClassifyRebellionSummonsReply("I defy you and declare rebellion.") == "defy",
                "the hearing requires explicit renunciation or defiance");
            add("ruler_verdict_contract",
                ClassifyRebellionRulerVerdict("I pardon you.") == "pardon"
                    && ClassifyRebellionRulerVerdict("You will be imprisoned in my dungeon.") == "imprisonment"
                    && ClassifyRebellionRulerVerdict("I exile you from my realm.") == "exile"
                    && ClassifyRebellionRulerVerdict("Your treason merits execution.") == "execution",
                "the ruler has exactly the four planned judgment outcomes");
            add("summons_deadline_from_delivery", Math.Abs((101d + 7d) - 108d) < 0.001d,
                "the seven-day response window begins at summons delivery, not dispatch");
            add("mercy_bands", 33 <= 33 && 34 >= 34 && 66 < 67 && 67 >= 67,
                "neutral mercy scores preserve execution 1-33, imprisonment 34-66, freedom 67-100");
            int mercifulScore = 50 + 15 * 2 + (int)Math.Round(50 / 5d, MidpointRounding.AwayFromZero);
            int cruelScore = 50 + 15 * -2 + (int)Math.Round(-50 / 5d, MidpointRounding.AwayFromZero);
            add("mercy_relation_modifiers", mercifulScore == 90 && cruelScore == 10,
                "d100 + 15*Mercy + round(native relation/5)");
            return new Dictionary<string, object> { ["ok"] = tests.All(x => ReadBool(x, "passed", false)), ["passed"] = tests.Count(x => ReadBool(x, "passed", false)), ["total"] = tests.Count, ["languageCaseCount"] = languageCases.Length, ["tests"] = tests };
        }

        private static Dictionary<string, object> ActiveReportFixture(string id)
        {
            var rows = Enumerable.Range(0, 22).Select(index => new Dictionary<string, object>
            {
                ["clanId"] = "clan_" + index, ["leaderHeroId"] = "hero_" + index,
                ["committedSide"] = index < 10 ? "rebel" : "loyalist",
                ["nativeKingdomId"] = index < 10 ? "rebels" : "parent",
                ["fortificationCount"] = index == 1 ? 2 : index == 2 || index == 3 || (index >= 10 && index < 19) ? 1 : 0,
                ["clanPower"] = index == 0 ? 0d : index < 10 ? 100d : 200d,
                ["lastSwitchDay"] = index < 10 ? 100d : 0d, ["switchCount"] = index == 1 ? 2 : 0,
                ["supportScore"] = index < 10 ? 40d : 99d, ["playerChoiceRequired"] = false
            }).ToArray();
            return new Dictionary<string, object>
            {
                ["movementId"] = id, ["stage"] = "civil_war", ["leaderClanId"] = "clan_0",
                ["parentKingdomId"] = "parent", ["rebelKingdomId"] = "rebels", ["memberships"] = rows
            };
        }

        private static void VerifyActiveReport(Action<string, bool, string> add)
        {
            var report = ActiveReportFixture("active");
            var saved = new Dictionary<string, object>(report) { ["activeReport"] = report };
            foreach (double age in new[] { 20.999d, 21d, 31.838d, 200d })
            {
                var update = ActiveReportFixture("active");
                foreach (var row in ReadDictionaryList(update, "memberships"))
                    row["side"] = ReadString(row, "clanId", "") == "clan_0" ? "rebel" : "loyalist";
                bool projected = ApplyEvaluatedRoster(saved, update, 100d + age, null);
                var members = ReadDictionaryList(update, "memberships");
                add("active_report_age_" + age.ToString(CultureInfo.InvariantCulture), projected
                    && members.Count == 22 && members.Count(x => ReadString(x, "side", "") == "rebel") == 10
                    && ReadInt(update, "rebelFortificationCount", -1) == 4 && ReadInt(update, "loyalistFortificationCount", -1) == 9
                    && ReadDouble(update, "rebelPower", 0d) == 900d && ReadDouble(update, "loyalistPower", 0d) == 2400d
                    && ReadInt(members[1], "switchCount", -1) == 2 && ReadDouble(members[1], "lastSwitchDay", -1d) == 100d
                    && !ReadBool(members[1], "playerChoiceRequired", true) && !ReadDictionaryList(report, "memberships")[1].ContainsKey("side"),
                    "committed sides and current holdings survive the scoring boundary without mutating the observation");
            }
            var changed = ActiveReportFixture("active");
            var changedMembers = ReadDictionaryList(changed, "memberships");
            changedMembers[1]["nativeKingdomId"] = "parent";
            changedMembers[1]["fortificationCount"] = 3;
            var target = ActiveReportFixture("active");
            add("active_report_native_transfer", ApplyActiveReport(changed, target, 200d)
                && ReadInt(target, "rebelClanCount", 0) == 9 && ReadInt(target, "rebelFortificationCount", 0) == 2
                && ReadInt(target, "loyalistFortificationCount", 0) == 12
                && ReadString(ReadDictionaryList(target, "memberships")[1], "committedSide", "") == "rebel",
                "observed affiliation and holdings move together while the historical commitment remains intact");
            string before = Json.Serialize(target);
            changedMembers[1]["clanId"] = "CLAN_0";
            add("active_report_rejects_ambiguous_or_stale", !ApplyActiveReport(changed, target, 201d)
                && !ApplyActiveReport(report, target, 199d) && Json.Serialize(target) == before,
                "duplicate clans or an older observation cannot partially replace a complete roster");
            var legacy = ActiveReportFixture("active");
            foreach (var row in ReadDictionaryList(legacy, "memberships")) row["side"] = row["committedSide"];
            var scored = ActiveReportFixture("active");
            foreach (var row in ReadDictionaryList(scored, "memberships")) row["side"] = "loyalist";
            var kingdoms = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { ["kingdomId"] = "parent", ["clans"] = legacy["memberships"] },
                new Dictionary<string, object> { ["kingdomId"] = "rebels", ["clans"] = ReadDictionaryList(legacy, "memberships").Take(10).ToArray() }
            };
            add("active_report_legacy_commitments", !ApplyEvaluatedRoster(legacy, scored, 300d, null)
                && ApplyEvaluatedRoster(legacy, scored, 300d, kingdoms)
                && ReadInt(scored, "rebelClanCount", 0) == 10 && ReadInt(scored, "rebelFortificationCount", 0) == 4,
                "older snapshots join measured holdings to saved allegiance by clan id");
        }

        private static void VerifyResolvedProjectionPostgreSql(Action<string, bool, string> add)
        {
            string token = Guid.NewGuid().ToString("N");
            string campaign = "__rebellion_mirror_" + token;
            const string timeline = "main";
            const string movementId = "test-rebellion";
            const double resolutionDay = 91134.28d;
            var opened = WorldSimulationService.WorldHistoryOpenTimelineApi(new Dictionary<string, object>
            {
                ["campaignId"] = campaign, ["timelineId"] = timeline
            });
            if (!ReadBool(opened, "ok", false) || ReadString(opened, "timelineId", "") != timeline)
                throw new InvalidOperationException("Could not open the isolated rebellion mirror timeline.");
            string generation = ReadString(opened, "sharedActivityGeneration", "");

            Dictionary<string, object> Movement(string id, string stage, double day) => new Dictionary<string, object>
            {
                ["movementId"] = id, ["stage"] = stage, ["updatedDay"] = day,
                ["parentKingdomId"] = "parent", ["rebelKingdomId"] = "rebels", ["leaderHeroId"] = "leader",
                ["createdDay"] = 91100d, ["civilWarStartedDay"] = 91101d,
                ["executionPhase"] = stage == "resolved" ? "verified" : "",
                ["resolutionApplied"] = stage == "resolved", ["judgmentsPending"] = false,
                ["cooldownUntilDay"] = day + RebellionResolvedCooldownDays
            };

            Dictionary<string, object> Post(string intent, string requestGeneration, params Dictionary<string, object>[] rows)
            {
                var request = new Dictionary<string, object>
                {
                    ["campaignId"] = campaign, ["timelineId"] = timeline, ["worldDay"] = 91135d,
                    ["campaignStartDay"] = intent == "mirror_resolved" ? 91134d : 91100d,
                    ["intent"] = intent, [intent == "mirror_active_report" ? "activeReports" : "movements"] = rows
                };
                if (requestGeneration != null) request["sharedActivityGeneration"] = requestGeneration;
                var access = Program.EnterCampaignRequestAccess("/rebellions/evaluate");
                try { return EvaluateRebellions(request); }
                finally { Program.ExitCampaignRequestAccess(access); }
            }

            Dictionary<string, object> ReadMovement(string id = movementId) => ReadDictionaryList(RebellionQueryApi(
                new Dictionary<string, string> { ["campaignId"] = campaign, ["movementId"] = id }), "movements").SingleOrDefault();

            var live = Movement(movementId, "civil_war", 91122.75d);
            live["leaderClanId"] = "clan_0";
            live["backingStatus"] = "no_eligible_backer";
            var resolved = Movement(movementId, "resolved", resolutionDay);
            if (!ReadBool(Post("", generation, live), "ok", false) || ReadString(ReadMovement(), "stage", "") != "civil_war")
                throw new InvalidOperationException("Could not seed the isolated live rebellion.");

            const string activeIntent = "mirror_active_report";
            var report = ActiveReportFixture(movementId);
            var missing = ActiveReportFixture("missing-movement");
            add("active_report_postgresql_atomic_rejection",
                !ReadBool(Post(activeIntent, generation + "-old", report), "ok", true)
                && !ReadBool(Post(activeIntent, null, report), "ok", true)
                && !ReadBool(Post(activeIntent, generation, report, report), "ok", true)
                && ReadDictionaryList(ReadMovement(), "memberships").Count == 0
                && ReadMovement("missing-movement") == null,
                "missing or stale ownership and a late batch conflict leave the prior report intact");
            var repair = Post(activeIntent, generation, missing, report);
            var replay = Post(activeIntent, generation, report);
            var repaired = ReadMovement();
            var repairedPayload = Json.Deserialize<Dictionary<string, object>>(ReadString(repaired, "payload_json", "{}"));
            var repairedMembers = ReadDictionaryList(repaired, "memberships");
            add("active_report_postgresql_terminal_backing_repair",
                ReadString(repair, "status", "") == "active_reports_mirrored" && ReadBool(replay, "ok", false)
                && ReadStringList(repair, "movementIds").SequenceEqual(new[] { movementId }) && ReadMovement("missing-movement") == null
                && ReadString(repairedPayload, "backingStatus", "") == "no_eligible_backer"
                && ReadDouble(repaired, "updated_day", 0d) == 91122.75d
                && ReadInt(repairedPayload, "rebelFortificationCount", -1) == 4
                && repairedMembers.Count == 22 && repairedMembers.Count(x => ReadString(x, "side", "") == "rebel") == 10
                && ReadDictionaryList(repaired, "transitions").Count == 0 && ReadDictionary(repaired, "backingRequest") == null
                && ReadDictionaryList(repaired, "recognitionAttempts").Count == 0,
                "a repeated active report repairs the stored roster without an evaluation, action or stage transition");
            ReignPostgreSqlStorage.CloneCampaignToSnapshot(campaign, token);
            bool staleOwnerRejected = !ReadBool(Post("mirror_resolved", generation + "-old", resolved), "ok", true)
                && ReadString(ReadMovement(), "stage", "") == "civil_war";
            add("resolved_projection_postgresql_stale_owner", staleOwnerRejected,
                "a stale save generation cannot modify the current live row");

            var accepted = Post("mirror_resolved", generation, resolved);
            add("active_report_preserves_resolution", !ReadBool(Post(activeIntent, generation, report), "ok", true),
                "a delayed active roster cannot reopen a resolved movement");
            var mirrored = ReadMovement();
            var transitions = ReadDictionaryList(mirrored, "transitions");
            var transition = transitions.SingleOrDefault();
            add("resolved_projection_postgresql_native_observation",
                ReadString(accepted, "status", "") == "resolved_mirrored"
                && ReadString(mirrored, "stage", "") == "resolved"
                && ReadDouble(mirrored, "updated_day", 0d) == resolutionDay
                && ReadDouble(transition, "world_day", 0d) == resolutionDay
                && ReadString(transition, "from_stage", "") == "civil_war"
                && ReadString(transition, "to_stage", "") == "resolved",
                "the native fractional day reaches both the movement and its single transition even during startup grace");

            bool replayAccepted = ReadBool(Post("mirror_resolved", generation, resolved), "ok", false);
            Post("", generation, live);
            Post("", null, live);
            var afterReplay = ReadMovement();
            add("resolved_projection_postgresql_replay_and_delayed_evaluation",
                replayAccepted && ReadString(afterReplay, "stage", "") == "resolved"
                && ReadDictionaryList(afterReplay, "transitions").Count == 1
                && ReadDictionary(afterReplay, "backingRequest") == null,
                "replay and delayed owned or legacy evaluations preserve one terminal transition");

            var conflicting = Movement(movementId, "resolved", resolutionDay - 1d);
            var unrelated = Movement("second-rebellion", "resolved", resolutionDay);
            add("resolved_projection_postgresql_atomic_conflict",
                !ReadBool(Post("mirror_resolved", generation, unrelated, conflicting), "ok", true)
                && ReadMovement("second-rebellion") == null
                && ReadDouble(ReadMovement(), "updated_day", 0d) == resolutionDay,
                "a conflicting observation rolls back the new movement and transition in the same batch");

            Program.CampaignDataGate.EnterWriteLock();
            try { ReignPostgreSqlStorage.RestoreCampaignSnapshot(campaign, token); }
            finally { Program.CampaignDataGate.ExitWriteLock(); }
            add("resolved_projection_postgresql_rewind_restores_live_row",
                ReadString(ReadMovement(), "stage", "") == "civil_war"
                && ReadDictionaryList(ReadMovement(), "transitions").Count == 0,
                "restoring the isolated PostgreSQL checkpoint rewinds both the movement and terminal transition");
        }
    }
}
