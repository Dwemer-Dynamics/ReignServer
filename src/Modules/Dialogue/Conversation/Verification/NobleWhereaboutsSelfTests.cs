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

            try
            {
                foreach (string route in new[] { "in_person", "party_chat", "social_event" })
                {
                    var payload = PromptParityPayload(route, route == "party_chat");
                    foreach (var item in Payload()) payload[item.Key] = item.Value;
                    payload["officialMemoryFirewall"] = false;
                    payload["playerText"] = question;
                    payload["mode"] = route;
                    payload["speaker"] = profile;
                    payload["actionResolutionIndex"] = TestDict("heroes", new[] {
                        TestDict("heroStringId", target, "currentSettlementId", "HIDDEN_CURRENT_PLACE") });
                    var empty = TestDict();
                    var lines = new List<Dictionary<string, object>>();
                    var leaks = new List<Dictionary<string, object>> {
                        TestDict("id", "nearby_lord_parties", "data", TestDict("name", "HIDDEN_PARTY")),
                        TestDict("id", "verify_world_history", "data", TestDict("summary", "HIDDEN_LOCATION")) };
                    var motive = TestDict("sanitizedState", empty, "prompt", "", "relationshipNpcToTarget", empty, "relationshipNpcToSpouse", empty);
                    var envelope = route == "in_person"
                        ? BuildDialoguePromptEnvelope(campaign, known, "Speaker", "Traveler", "Traveler", question, "A quiet street.",
                            profile, PromptParityCharacteristics(), empty, empty, empty, lines, leaks, leaks, lines, PromptParityIdentity(), payload, "", "")
                        : BuildEventPromptEnvelope(campaign, "test_event", known, "Speaker", "Traveler", "Traveler", question, "A quiet street.",
                            payload, profile, PromptParityCharacteristics(), empty, empty, empty, lines, leaks, leaks, lines, PromptParityIdentity(), "", "", motive);
                    string content = string.Join("\n", envelope.Messages.Select(m => ReadString(m, "content", "")));
                    Check("final_prompt_" + route, content.Contains("Lena entered Marunath about 2 days ago")
                        && content.Contains("hearsay") && !payload.ContainsKey("nobleInquiry"));
                    Check("hide_roster_" + route, !content.Contains("Lena [lord_2]"));
                    Check("hide_pulls_" + route, !content.Contains("HIDDEN_PARTY") && !content.Contains("HIDDEN_LOCATION"));
                    Check("hide_coordinates_" + route, !content.Contains("HIDDEN_COORDINATE"));
                    Check("hide_action_location_" + route, !content.Contains("HIDDEN_CURRENT_PLACE"));
                    if (route == "in_person")
                        Check("action_validation_retained", ReadStringList(ReadDictionary(payload, "conversationAgencyContext"),
                            "objectIds").Contains("HIDDEN_CURRENT_PLACE"));
                }
            }
            catch (Exception e) { add("noble_whereabouts_prompt_exception", false, LimitText(e.ToString(), 1500)); }
            finally { ReignPostgreSqlStorage.DropCampaign(campaign); }
        }
    }
}
