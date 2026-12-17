using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Shared.Dialogue;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        private static void CheckNobleWhereabouts(Action<string, bool, object> add)
        {
            void Check(string id, bool pass) => add("noble_whereabouts_" + id, pass, null);
            const long day = NobleReports.Day, then = 10 * day;
            const string target = "lord_2", clan = "house", kingdom = "realm";
            string campaign = "noble_inquiry_test_" + Guid.NewGuid().ToString("N");
            var records = new NobleReports();
            records.Record(target, clan, kingdom, "town_a", then);
            NobleReports.Arrival Recall(string observer, long at, string house = clan, string realm = kingdom) =>
                records.Recall(campaign, observer, house, realm, target, clan, kingdom, at);
            string[] listeners = Enumerable.Range(0, 2048).Select(i => "lord_test_" + i).ToArray();
            int Count(string house) => listeners.Count(x =>
                records.Recall("distribution", x, house, kingdom, target, clan, kingdom, then + day) != null);
            int kin = Count(clan), peers = Count("other");
            // Pin the cross-platform hash as well as its distribution. A hash
            // change would silently change who heard pre-existing reports.
            Check("stable_distribution", kin == 1729 && peers == 1136);
            var known = listeners.First(x => Recall(x, then + day, "other") != null);
            var miss = listeners.First(x => Recall(x, then + day) == null);
            Check("delays_and_expiry", Recall(known, then - 1) == null && Recall(known, then + 359) == null
                && Recall(known, then + 360) != null && Recall(known, then + 719, "other") == null
                && Recall(known, then + 720, "other") != null && Recall(known, then + 7 * day - 1) != null
                && Recall(known, then + 7 * day) == null && NobleReports.Minute(double.NaN) < 0);
            Check("outsiders", Recall(known, then + day, clan, "") == null && Recall(known, then + day, clan, "foreign") == null
                && Recall(target, then + day) == null && Recall(known, then + day, "") == null
                && records.Recall(campaign, known, clan, kingdom, target, "new_clan", kingdom, then + day) == null);
            var saved = records.Save(then + day);
            records = new NobleReports();
            records.Load(null);
            records.Load(new() { "visit\tbad", "future_format\t100\t?", null });
            Check("old_or_damaged_save", Recall(known, then + day) == null);
            records.Load(saved);
            Check("reload_preserves_both_answers", Enumerable.Range(1, 6).All(n =>
                Recall(known, then + n * day)?.Place == "town_a" && Recall(miss, then + n * day) == null));
            var second = new NobleReports.Arrival { Hero = target, Place = "town_b", Minute = then + day };
            string both = listeners.First(x => Recall(x, then + day) != null && NobleReports.Heard(campaign, x, second, true));
            string first = listeners.First(x => Recall(x, then + day) != null && !NobleReports.Heard(campaign, x, second, true));
            records.Record(target, clan, kingdom, "town_b", then + day);
            records.Record(target, clan, kingdom, "town_a", then);
            Check("replace_only_when_heard", Recall(both, then + day + 359)?.Place == "town_a"
                && Recall(both, then + day + 360)?.Place == "town_b"
                && Recall(first, then + 2 * day)?.Place == "town_a" && records.Save(then + 2 * day).Count == 2);
            records.ChangeAllegiance(known, false, then + 2 * day);
            records.Load(records.Save(then + 2 * day));
            Check("listener_moved", Recall(known, then + 3 * day) == null);
            records.ChangeAllegiance(clan, true, then + 2 * day);
            Check("clan_defection", records.Save(then + 2 * day).All(x => x.StartsWith("change")));
            records.Load(saved);
            records.ChangeAllegiance(target, false, then + day);
            Check("target_moved", Recall(known, then + 2 * day) == null);
            records.Load(saved);
            records.Forget(target);
            Check("capture_or_death", Recall(known, then + day) == null);
            records.Load(saved);
            Check("expired_pruned", records.Save(then + 7 * day).Count == 0);

            var index = new NobleNames<string>();
            index.Add("a", "Léna"); index.Add("b", "Léna");
            List<string> Resolve(string q) => index.Resolve(NobleInquiry.Normalize(q), _ => "Léna", x => x == "a" ? "Hawk" : "Fox");
            Check("namesakes", Resolve("Where's Lady Léna?").Count == 2
                && Resolve("Do you know where Léna of Clan Hawk is?").SequenceEqual(new[] { "a" })
                && Resolve("Where is Mélénara?").Count == 0);
            index.Add("c", "Siga");
            var addressed = index.Resolve("léna where is siga", x => x == "c" ? "Siga" : "Léna", _ => "");
            Check("addressee_is_not_target", addressed.SequenceEqual(new[] { "c" }));
            Check("focused_intent", NobleInquiry.Asked("where is lena") && NobleInquiry.Asked("do you know where lena went")
                && NobleInquiry.Asked("have you seen lena lately") && NobleInquiry.Asked("i am looking for lena")
                && NobleInquiry.Asked("when did you last see lena") && NobleInquiry.Asked("seen lena lately")
                && !NobleInquiry.AsksAbout("where is lena s horse", "Lena") && !NobleInquiry.AsksAbout("where was lena born", "Lena")
                && !NobleInquiry.Asked("i saw lena riding by") && !NobleInquiry.Asked("tell me about lena"));

            const string question = "Where is Lady Lena?";
            var profile = TestDict("heroStringId", known, "name", "Speaker", "clanId", clan, "kingdomId", kingdom,
                "isLord", true, "isAlive", true, "isPrisoner", false, "isChild", false, "occupation", "Lord");
            Dictionary<string, object> Request() => TestDict("observerId", known, "name", "Lena", "targetId", target,
                "arrival", TestDict("clanId", clan, "kingdomId", kingdom, "minute", then, "settlementId", "town_a",
                    "settlement", "Marunath", "positionX", "HIDDEN_COORDINATE"));
            Dictionary<string, object> Payload(double now = 12) => TestDict("campaignId", campaign, "worldDay", now,
                "playerHeroStringId", "player", "hero", profile, "nobleInquiry", Request(), "timelineId", "main",
                "localPresence", TestDict("schema", "reign-local-presence-v1", "worldDay", now,
                    "people", new[] { TestDict("heroStringId", target, "name", "Lena", "settlementPresence", "present",
                        "roomPresence", "unknown", "source", "native_settlement") }));
            string Guidance(Dictionary<string, object> p, string speech = question, string prior = "")
            {
                List<Dictionary<string, object>> pulls = new(), bundles = new();
                return TakeNobleInquiry(p, known, speech, new() { TestDict("role", "player", "text", prior) }, ref pulls, ref bundles);
            }
            Check("stale_warning", Guidance(Payload(13)).Contains("getting old") && !Guidance(Payload(12)).Contains("getting old"));
            Check("no_future_or_expired", Guidance(Payload(9)).Contains("no reliable") && !Guidance(Payload(17)).Contains("Marunath"));
            var none = Payload(); ReadDictionary(none, "nobleInquiry").Remove("arrival");
            Check("absence_is_not_confirmation", Guidance(none).Contains("no reliable"));
            var ambiguous = Payload(); ReadDictionary(ambiguous, "nobleInquiry")["ambiguous"] = true;
            Check("clarify", Guidance(ambiguous).Contains("Ask which"));
            var wrong = Payload(); ReadDictionary(wrong, "nobleInquiry")["observerId"] = "someone_else";
            Check("wrong_speaker", Guidance(wrong).Length == 0);
            var other = Payload(); other["hero"] = new Dictionary<string, object>(profile) { ["kingdomId"] = "other" };
            Check("realm_rechecked", !Guidance(other).Contains("Marunath"));
            var hidden = Payload();
            hidden["attendees"] = new[] { profile, TestDict("heroStringId", "other", "name", "Ira") };
            string projected = ProjectCurrentPlayerPromptText("*I whisper to Ira* Where is Lady Lena?", known, hidden);
            Check("private_speech", Guidance(hidden, projected).Length == 0);
            var follow = Payload(); ReadDictionary(follow, "nobleInquiry")["followUp"] = true;
            var unanchored = CloneDictionary(follow);
            Check("follow_up", Guidance(follow, "Is she still there?", question).Contains("Marunath")
                && Guidance(unanchored, "When was that?", "How is the harvest?").Length == 0);
            var clarified = Payload(); ReadDictionary(clarified, "nobleInquiry")["alternative"] = true;
            Check("clarification_follow_up", Guidance(clarified, "Lena of Clan Hawk.", question).Contains("Marunath"));
            var captive = Payload(); captive["hero"] = new Dictionary<string, object>(profile) { ["isPrisoner"] = true };
            Check("unavailable_observer", !Guidance(captive).Contains("Marunath"));
            var here = Payload(); ReadDictionary(here, "localPresence")["people"] =
                new[] { TestDict("heroStringId", target, "roomPresence", "present") };
            Check("room_beats_hearsay", Guidance(here).Contains("here in the scene"));
            Check("no_unrelated_injection", Guidance(Payload(), "How do you know Lena?").Length == 0);

            CheckLocalSighting(Check);
        }

        private static void CheckLocalSighting(Action<string, bool> check)
        {
            const string questionText = "Have you seen Lena lately?";
            const string roleplay = "*I take a breath.* They have some clue as to what is going on. I dropped the seal in the fire. *I step back.*";
            var ordinary = new[]
            {
                roleplay, "We discussed her whereabouts before supper.", "If I needed to find Lena, I would ask her sister.",
                "Where is Lena?", questionText, "Any word where she went?", "Who told you?",
                "Edric is still staying with us.",
                "I said \"Have you seen Lena lately?\"", "*Have you seen Lena lately?*", "Welcome to town."
            };
            for (int index = 0; index < ordinary.Length; index++)
            {
                var turn = TestDict("playerText", ordinary[index], "viewInsertionReceipt", "reign-individual-view-insertion-v1",
                    "conversationMode", "in_person", "channel", "in_person", "heroStringId", "npc", "playerHeroStringId", "player");
                check("ordinary_dialogue_route_" + index, !IsLocalSightingTurn(turn));
                if (index == 0 || index == 4 || index == ordinary.Length - 1)
                    check("ordinary_preview_" + index, CanPreviewIndividualDialogue(turn, ordinary[index]));
            }
            var formerAntecedent = TestDict("npc", TestDict("subjectId", "lena", "antecedentReceiptId", "prior"));
            check("typed_follow_up_with_record_is_ordinary",
                !IsLocalSightingTurn(TestDict("playerText", "Where exactly?", "localSightingInquiries", formerAntecedent)));
            check("typed_picker_with_record_is_ordinary",
                !IsLocalSightingTurn(TestDict("playerText", questionText, "localSightingInquiries", formerAntecedent)));
            check("attached_picker_routes_without_fact",
                IsLocalSightingTurn(TestDict("playerText", questionText, PickedLocalSightingSubjectField, "lena")));
            check("attached_localized_picker_routes",
                IsLocalSightingTurn(TestDict("playerText", LocalSightingInquiry.PickerQuestion("Лена", russian: true),
                    PickedLocalSightingSubjectField, "lena")));
            check("attachment_does_not_authorize_follow_up_quotes_or_malformed_id",
                !IsLocalSightingTurn(TestDict("playerText", "Where exactly?", PickedLocalSightingSubjectField, "lena"))
                && !IsLocalSightingTurn(TestDict("playerText", "\"" + questionText + "\"", PickedLocalSightingSubjectField, "lena"))
                && !IsLocalSightingTurn(TestDict("playerText", "*" + questionText + "*", PickedLocalSightingSubjectField, "lena"))
                && !IsLocalSightingTurn(TestDict("playerText", questionText, PickedLocalSightingSubjectField, 42)));
            const long minute = 14402;
            const string campaign = "sighting_test", speaker = "npc", target = "lena";
            var payload = TestDict("worldDay", minute / 1440d, "sceneTurnId", "turn", "timelineId", "main");
            string Key(int tier) => Enumerable.Range(1, 1000).Select(i => "npc_" + i)
                .First(key => LocalSightingInquiry.Draw(campaign, key, target, minute) == tier);
            Dictionary<string, object> Record(string result, int tier) => TestDict(
                "observerId", speaker, "campaignId", campaign, "version", 1, "distance", 15,
                "sampleMinute", NobleReports.Minute(ReadDouble(payload, "worldDay", -1)), "result", result,
                "questionDigest", LocalSightingInquiry.Digest(questionText), "timelineId", "main", "sceneTurnId", "turn",
                "subjectId", target, "witnessKey", Key(tier), "name", "Lena");
            string Speak(Dictionary<string, object> record, int radius = 15, string question = questionText) =>
                LocalSightingSpeech(payload, record, question, campaign, speaker, "player", radius, out _, pickedSubject: target);
            var familiar = Record("familiar", 0);
            var partial = Record("partial", 1);
            partial["status"] = "leading_party";
            var precise = Record("precise", 2);
            precise["status"] = "leading_party";
            precise["landmark"] = "Marunath";
            precise["relation"] = "near";
            precise["bearing"] = "east";
            check("permitted_tiers", Speak(familiar).Contains("name around here") && Speak(partial).Contains("leading a company")
                && Speak(precise).Contains("east of Marunath"));
            string unknown = Speak(null);
            check("legacy_and_setting_mismatch", unknown.Contains("nothing") || unknown.Contains("anything certain"));
            check("unknown_and_clarification_cannot_confirm_a_guess",
                ValidateLocalSightingSpeech(TestDict("reply", "Sorry, traveler. No word."), null, "unknown", false).Length > 0
                && ValidateLocalSightingSpeech(TestDict("reply", "No word. They were there."), null, "unknown", false).Length == 0
                && ValidateLocalSightingSpeech(TestDict("reply", "Who do you mean? They were there."),
                    null, "unclear", false).Length == 0);
            check("distance_and_freshness", Speak(precise, 16) == unknown);
            check("leading_question_bound_to_exact_input", Speak(precise, question: "Is Lena at Pravend?") == unknown);
            check("unanchored_follow_up_no_lead", !Speak(precise, question: "Where exactly?").Contains("Marunath"));
            var overbroad = CloneDictionary(partial);
            overbroad["landmark"] = "Marunath";
            var stale = CloneDictionary(precise);
            stale["sampleMinute"] = ReadLong(precise, "sampleMinute", -1) - 1;
            var wrongDraw = CloneDictionary(precise);
            wrongDraw["witnessKey"] = Key(1);
            check("exact_fields_stamp_draw", Speak(overbroad) == unknown && Speak(stale) == unknown && Speak(wrongDraw) == unknown);
            string fact = Speak(precise);
            check("fresh_roleplay_paraphrase",
                ValidateLocalSightingSpeech(TestDict("reply", "Well, I heard they were commanding a party near Marunath, just east of it."),
                    precise, "precise", false).Length > 0);
            string pickerQuestion = LocalSightingInquiry.PickerQuestion("Lena");
            var picked = CloneDictionary(precise);
            picked["questionDigest"] = LocalSightingInquiry.Digest(pickerQuestion);
            check("picker_contract", LocalSightingInquiry.IsPickerQuestion(pickerQuestion, "Lena")
                && !LocalSightingInquiry.IsPickerQuestion(pickerQuestion, "Ira")
                && !LocalSightingInquiry.IsPickerQuestion("I asked: " + pickerQuestion, "Lena")
                && LocalSightingSpeech(payload, picked, pickerQuestion, campaign, speaker, "player", 15, out _,
                    pickedSubject: target).Contains("Marunath")
                && !LocalSightingSpeech(payload, picked, pickerQuestion, campaign, speaker, "player", 15, out _,
                    pickedSubject: "another_lena").Contains("Marunath"));
            check("partial_cannot_add_speaker_ownership",
                ValidateLocalSightingSpeech(TestDict("reply", "I heard they were leading a company. I command their party."),
                    partial, "partial", false).Length == 0);
            check("author_boundary", ValidateLocalSightingSpeech(TestDict("reply", "Aye, friend. " + fact), precise, "precise", false).Length > 0
                && ValidateLocalSightingSpeech(TestDict("reply", "Aye, friend, she is in Pravend. " + fact), precise, "precise", false).Length == 0
                && ValidateLocalSightingSpeech(TestDict("reply", fact + " She is heading toward Pravend."), precise, "precise", false).Length == 0
                && ValidateLocalSightingSpeech(TestDict("reply", fact, "action", "move"), precise, "precise", false).Length == 0
                && ValidateLocalSightingSpeech(TestDict("reply", fact.Replace("Marunath", "Pravend")), precise, "precise", false).Length == 0);
            check("natural_low_tier_phrasing",
                ValidateLocalSightingSpeech(TestDict("reply", "Honestly, I’ve no reliable news for you."), null, "unknown", false).Length > 0
                && ValidateLocalSightingSpeech(TestDict("reply", "Nothing reliable has reached my ears."), null, "unknown", false).Length > 0
                && ValidateLocalSightingSpeech(TestDict("reply", "Which clan do they belong to?"), null, "unclear", false).Length > 0
                && ValidateLocalSightingSpeech(TestDict("reply", "I know the name, but nothing more."), familiar, "familiar", false).Length > 0
                && ValidateLocalSightingSpeech(TestDict("reply", "Увы, до меня никаких вестей не дошло."), null, "unknown", true).Length > 0);
            Dictionary<string, object> Writer(string reply) =>
                TestDict("ok", true, "content", Json.Serialize(TestDict("reply", reply)));
            const string natural = "I’ve no reliable news for you.";
            check("successful_natural_reply_preserved",
                SelectLocalSightingReply(Writer(natural), unknown, null, "unknown", false, "same-turn") == natural);
            check("failed_transport_does_not_render", SelectLocalSightingReply(
                TestDict("ok", false, "content", "{\"reply\":\"No word.\"}"), unknown, null, "unknown", false, "same-turn").Length == 0);
            var failedUnknown = Writer("No word. They were there in Pravend.");
            var unknownVariants = Enumerable.Range(0, 32).Select(i => SelectLocalSightingReply(
                failedUnknown, unknown, null, "unknown", false, "turn_" + i)).Distinct().ToList();
            check("invalid_author_renders_varied_safe_unknown", unknownVariants.Count >= 3
                && unknownVariants.All(x => ValidateLocalSightingSpeech(TestDict("reply", x), null, "unknown", false).Length > 0)
                && !unknownVariants.Any(x => x.Contains("Pravend") || x.Contains("were there")));
            var badPrecise = Writer(fact.Replace("Marunath", "Pravend"));
            var preciseVariants = Enumerable.Range(0, 32).Select(i => SelectLocalSightingReply(
                badPrecise, fact, precise, "precise", false, "turn_" + i)).Distinct().ToList();
            check("invalid_author_renders_same_precise_facts", preciseVariants.Count >= 3
                && preciseVariants.All(x => x.Contains("leading a company") && x.Contains("east of Marunath")
                    && !x.Contains("Pravend") && ValidateLocalSightingSpeech(TestDict("reply", x), precise, "precise", false).Length > 0)
                && SelectLocalSightingReply(badPrecise, fact, precise, "precise", false, "same-turn") ==
                    SelectLocalSightingReply(badPrecise, fact, precise, "precise", false, "same-turn"));
            var laterPayload = CloneDictionary(payload);
            laterPayload["worldDay"] = (minute + 100) / 1440d;
            laterPayload["sceneTurnId"] = "later";
            var laterPartial = CloneDictionary(partial);
            laterPartial["sceneTurnId"] = "later";
            laterPartial["sampleMinute"] = NobleReports.Minute(ReadDouble(laterPayload, "worldDay", -1));
            string laterFact = LocalSightingSpeech(laterPayload, laterPartial, questionText, campaign, speaker, "player", 15, out _, pickedSubject: target);
            string laterReply = SelectLocalSightingReply(Writer("I heard they were leading a company in Pravend."),
                laterFact, laterPartial, "partial", false, "later");
            check("same_day_partial_stays_partial", laterFact == Speak(partial) && laterReply.Contains("leading a company")
                && !laterReply.Contains("Pravend") && !laterReply.Contains("Marunath"));
            check("deterministic_three_way_distribution", Enumerable.Range(0, 30000)
                .GroupBy(i => LocalSightingInquiry.Draw(campaign, "witness_" + i, target, minute))
                .Select(g => g.Count()).OrderBy(x => x).ToArray() is var counts
                && counts.Length == 3 && counts.All(count => count >= 9600 && count <= 10500)
                && LocalSightingInquiry.Draw(campaign, Key(2), target, minute + 100) == 2
                && LocalSightingInquiry.Draw(campaign, "", target, minute) == -1);
        }
    }
}
