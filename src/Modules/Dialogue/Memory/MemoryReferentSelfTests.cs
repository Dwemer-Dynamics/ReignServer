using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        private static void RunReferentWriterChecks(string campaign, Dictionary<string, object> settings, string model,
            Action<string, bool, object> check)
        {
            if (!IsIsolatedMemoryValidation) throw new InvalidOperationException("Referent tests require isolated storage.");
            var executed = new List<string>();
            void Verify(string name, bool ok, object data = null)
            {
                executed.Add(name);
                check("referent_" + name, ok, data);
            }
            const string direct = "*I look into her eyes*";
            const string shared = "*I smile quietly and nod to them*";
            const string factual = "*I nod* Someone who promised to pay Ira should return.";
            string[] actors = { "npc", "second", "third" };
            Dictionary<string, object> Scene(bool group, string observer, string text)
            {
                var mode = group ? "party_chat" : "in_person";
                var p = PromptParityPayload(mode, false);
                var roster = new List<Dictionary<string, object>> {
                    TestDict("heroStringId", "player", "name", "Traveler", "role", "player") };
                foreach (string id in actors.Take(group ? 3 : 1))
                    roster.Add(TestDict("heroStringId", id, "name", id == "npc" ? "Sera" : id == "second" ? "Ira" : "Toma",
                        "role", "npc", "isFemale", id != "third"));
                p["mode"] = mode;
                p["officialMemoryFirewall"] = false;
                p["playerHeroStringId"] = "player";
                p["heroStringId"] = observer;
                p["worldDay"] = 30d;
                p["timelineId"] = "recall_main";
                p["conversationSessionId"] = "today";
                p["sceneTurnId"] = "gesture_beat";
                p["playerText"] = text;
                p["conversationSceneState"] = TestDict("participants", roster);
                p["sceneParticipants"] = roster;
                p["activeHeroIds"] = actors.Take(group ? 3 : 1).ToList();
                p["identityView"] = TestDict("knowsIdentity", true);
                return p;
            }

            foreach (var item in new[] {
                ("private_thought", "*I remember her smile*", false),
                ("past", "*Yesterday I looked at her*", false),
                ("conditional", "*I would nod at her*", false),
                ("speech", "Did she return?", false),
                ("mixed", direct + " Did she promise anything?", false),
                ("reported", "*I tell her about the debt*", false),
                ("quoted", "*I read the words \"I nod at her\"*", false),
                ("outside_quote", "\"*I nod at her*\"", false),
                ("past_prefix", "Yesterday, *I nod at her*", false),
                ("unbalanced", "*I nod at her", false),
                ("absent", "*I look at her portrait*", false),
                ("absent_speech", "The visitor is gone. *I look at her*", false),
                ("group_singular", direct, true),
                ("singular_group", shared, false),
                ("private_group", "*I think about them*", true),
                ("other_target", "*I nod at her and watch him*", false)
            })
            {
                var p = Scene(item.Item3, "npc", item.Item2);
                Verify("scene_" + item.Item1, PlanWriterReferent(p, "npc", "player", item.Item2,
                    item.Item3 ? "party_chat" : "dialogue") == ReferentReview.Uncertain);
            }
            void Reject(string reason, Action<Dictionary<string, object>> change)
            {
                var p = Scene(false, "npc", direct);
                change(p);
                Verify("scene_" + reason, PlanWriterReferent(p, "npc", "player", direct, "dialogue") == ReferentReview.Uncertain);
            }
            Reject("withheld", p => p["privatePlayerInputForSpeaker"] = true);
            Reject("hidden", p => ReadDictionaryList(p, "sceneParticipants")[1]["hidden"] = true);
            Reject("departed", p => ReadDictionaryList(p, "sceneParticipants")[1]["present"] = false);
            Reject("conflicting_roster", p => p["activeHeroIds"] = actors);
            Reject("no_scene", p => { p.Remove("sceneParticipants"); p.Remove("conversationSceneState"); });
            Reject("official", p => p["officialMemoryFirewall"] = true);
            Reject("room_conflict", p => p["localPresence"] = TestDict("schema", "reign-local-presence-v1", "worldDay", 30d,
                "people", new[] { TestDict("heroStringId", "npc", "roomPresence", "absent") }));
            Reject("other_witness", p => p["localPresence"] = TestDict("schema", "reign-local-presence-v1", "worldDay", 30d,
                "people", new[] { TestDict("heroStringId", "visitor", "conversationWitness", true) }));
            Reject("wrong_target", p => ReadDictionaryList(p, "sceneParticipants")[1]["isFemale"] = false);
            Reject("remote", p => p["conversationMode"] = "correspondence");
            const string maleCue = "*I take his hand*";
            var male = Scene(false, "npc", maleCue);
            ReadDictionaryList(male, "sceneParticipants")[1]["isFemale"] = false;
            Verify("scene_male_gesture", PlanWriterReferent(male, "npc", "player", maleCue, "dialogue") == ReferentReview.PairGesture);
            var named = PlanMemoryQuery("npc", "player", "Did she tell Ira?", Scene(true, "npc", "Did she tell Ira?"));
            var missing = new List<string>();
            ResolvePrecisionAmbiguity(named, new(), missing, TestDict());
            Verify("scene_third_name", named.ExplicitEntities.Contains("second") && missing.Contains("referent"));

            var absentRoles = Scene(false, "npc", direct);
            var reviewed = TestDict("mode", "precision", "observer", "npc", "queryNeeds", new[] { "referent", "chronology" },
                "referentReview", ReferentReview.PairGesture.ToString(),
                "unresolvedNeeds", new[] { "referent", "chronology" });
            absentRoles["memoryPrecisionEvidence"] = reviewed;
            var rules = TestDict("content", "Rules");
            BindWriterReferent(absentRoles, "npc", direct, false, "No visible role map.", true, rules);
            Verify("scene_missing_role_map", ReadString(rules, "content", "").Contains(ReferentCue)
                && ReadStringList(reviewed, "unresolvedNeeds").SequenceEqual(new[] { "referent", "chronology" }));

            var beatKeys = new List<string>();
            void Writer(string id, bool group, int actor, string query, bool expectVisible)
            {
                string observer = actors[actor];
                string name = actor == 0 ? "Sera" : actor == 1 ? "Ira" : "Toma";
                var payload = Scene(group, observer, query);
                var profile = PromptParityProfile();
                profile["heroStringId"] = observer;
                profile["name"] = name;
                profile["isFemale"] = actor != 2;
                var lines = new List<Dictionary<string, object>>();
                if (group)
                    for (int i = 0; i < actor; i++)
                        lines.Add(TestDict("turnId", "today_" + i, "speakerHeroStringId", actors[i], "speaker", i == 0 ? "Sera" : "Ira",
                            "sessionId", "today", "exchangeId", "gesture_beat", "role", "npc", "text", "I heard the market bell " + i + "."));
                var identity = PromptParityIdentity();
                identity["knowsIdentity"] = true;
                var envelope = group
                    ? BuildEventPromptEnvelope(campaign, "market", observer, name, "Traveler", "Traveler", query, "At the market.", payload,
                        profile, PromptParityCharacteristics(), TestDict(), TestDict(), TestDict(), lines, new(), new(), new(), identity)
                    : BuildDialoguePromptEnvelope(campaign, observer, name, "Traveler", "Traveler", query, "At the market.", profile,
                        PromptParityCharacteristics(), TestDict(), TestDict(), TestDict(), lines, new(), new(), new(), identity, payload);
                var request = BuildConversationGenerationRequest(settings, envelope, campaign, "", observer, query, group, "market");
                request["model"] = model;
                request["hero"] = profile;
                request["campaignId"] = campaign;
                request["heroStringId"] = observer;
                var captured = ReadDictionary(CaptureMemoryReplayProviderRequest(request, settings), "providerWireCapture");
                var policy = ReadDictionary(ReadDictionary(captured, "providerPreflight"), "continuity");
                var messages = ReadDictionaryList(TryParseJsonObject(ReadString(captured, "requestJson", "")), "messages");
                string delivered = string.Join("\n", messages.Select(m => ReadString(m, "content", "")));
                var audit = ReadDictionary(ReadDictionary(envelope.Diagnostics, "continuityPreflight"), "memoryPrecisionEvidence");
                string disposition = ReadString(audit, "referentDisposition", "");
                bool uncertain = ReadStringList(audit, "unresolvedNeeds").Contains("referent");
                int notices = messages.Count(m => ReadString(m, "role", "") == "system" && ReadString(m, "content", "").Contains(ReferentCue));
                if (group && expectVisible) beatKeys.Add(ReadString(audit, "referentContributionKey", ""));
                Verify("writer_" + id, disposition == (expectVisible ? group ? "visible_group_gesture" : "visible_interlocutor_gesture" : "uncertain")
                    && uncertain == !expectVisible && notices == (expectVisible ? 0 : 1)
                    && !delivered.Contains("Unresolved evidence needs: referent")
                    && ReadStringList(audit, "queryNeeds").Contains("referent")
                    && (id != "pair_gaze" || ReadStringList(audit, "queryNeeds").Contains("chronology"))
                    && (!expectVisible || ReadStringList(audit, "unresolvedNeeds").Count > 0 || ReadInt(audit, "targetedExpansions", -1) == 0)
                    && ReadInt(audit, "helperCalls", -1) == 0
                    && messages.Count(m => ReadString(m, "content", "").StartsWith(LatestPlayerTurnPrefix, StringComparison.Ordinal)
                        && ReadString(m, "content", "").EndsWith("\n" + query, StringComparison.Ordinal)) == 1
                    && !new[] { "SECRET-WHISPER", "FUTURE-WORD", "OTHER-BRANCH" }.Any(delivered.Contains)
                    && ReadBool(policy, "requiredSourceCoverageComplete", false) && ReadBool(policy, "dispatchAllowed", false)
                    && ReadString(captured, "status", "") == "captured" && ReadInt(captured, "providerCalls", -1) == 0
                    && ReadInt(policy, "inputTokenEstimate", int.MaxValue) <= WriterInputGoal,
                    TestDict("observerIndex", actor, "disposition", disposition, "uncertain", uncertain, "notices", notices,
                        "status", ReadString(captured, "status", ""), "inputEstimate", ReadInt(policy, "inputTokenEstimate", 0)));
            }
            Writer("group_first", true, 0, shared, true);
            Writer("group_second", true, 1, shared, true);
            Writer("group_third", true, 2, shared, true);
            Writer("pair_gaze", false, 0, direct + " I remember the market before the rain.", true);
            Writer("pair_multiple", false, 0, "*I take her hands and meet her eyes* The rain has stopped. *I smile at her* Come inside.", true);
            Writer("factual_named", true, 0, factual, false);
            Writer("factual_self", true, 1, factual, false);
            Writer("mixed", false, 0, direct + " Did she agree to pay?", false);
            Verify("writer_one_beat", beatKeys.Count == 3 && beatKeys.Distinct().Count() == 1 && beatKeys[0].Length > 0);
            string[] expected = {
                "scene_private_thought", "scene_past", "scene_conditional", "scene_speech", "scene_mixed", "scene_reported",
                "scene_quoted", "scene_outside_quote", "scene_past_prefix", "scene_unbalanced", "scene_absent", "scene_absent_speech", "scene_group_singular", "scene_singular_group", "scene_private_group",
                "scene_other_target", "scene_withheld", "scene_hidden", "scene_departed", "scene_conflicting_roster", "scene_no_scene",
                "scene_official", "scene_room_conflict", "scene_other_witness", "scene_wrong_target", "scene_remote", "scene_male_gesture", "scene_third_name", "scene_missing_role_map",
                "writer_group_first", "writer_group_second", "writer_group_third", "writer_pair_gaze", "writer_pair_multiple",
                "writer_factual_named", "writer_factual_self", "writer_mixed", "writer_one_beat"
            };
            check("referent_scene_coverage", executed.Count == 38 && executed.SequenceEqual(expected), executed);
        }
    }
}
