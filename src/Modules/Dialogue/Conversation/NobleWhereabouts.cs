using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Shared.Dialogue;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        // Run after audience projection. Keep the raw receipt out of memory,
        // reference lookup, cached character prefixes and other writers' inputs.
        private static string TakeNobleInquiry(Dictionary<string, object> payload, string observer, string speech,
            List<Dictionary<string, object>> lines, ref List<Dictionary<string, object>> pulls,
            ref List<Dictionary<string, object>> bundles)
        {
            var request = ReadDictionary(payload, "nobleInquiry");
            if (request == null) return "";
            payload.Remove("nobleInquiry");
            if (observer.Length == 0 || observer != ReadString(request, "observerId", "")
                || ReadBool(payload, "officialMemoryFirewall", false)
                || ReadString(payload, "conversationMode", "") == "ambassador_official"
                || ReadBool(payload, "partyChatWait", false)) return "";

            string words = NobleInquiry.Normalize(speech);
            bool follow = ReadBool(request, "followUp", false);
            bool alternate = ReadBool(request, "alternative", false);
            bool ambiguous = ReadBool(request, "ambiguous", false);
            string name = ReadString(request, "name", "");
            string target = ReadString(request, "targetId", "");
            if (follow || alternate)
            {
                if (follow ? !NobleInquiry.FollowUp(words) : !NobleInquiry.Alternative(words) && !NobleInquiry.Clarifying(words)) return "";
                // Do not bind a whispered or intervening subject to a public pronoun.
                bool anchored = false;
                foreach (var line in (lines ?? new()).Where(x => ReadString(x, "role", "") == "player").Reverse().Take(4))
                {
                    string prior = NobleInquiry.Normalize(ReadString(line, "text", ""));
                    if (NobleInquiry.FollowUp(prior)) continue;
                    anchored = (NobleInquiry.Asked(prior) || NobleInquiry.Alternative(prior) || NobleInquiry.Clarifying(prior))
                        && (!follow || NobleInquiry.Mentions(prior, name));
                    break;
                }
                if (!anchored) return "";
            }
            else if (!NobleInquiry.Asked(words)) return "";
            if (!ambiguous && (target.Length == 0 || observer == target || target == ReadFirstString(payload, "playerHeroStringId", "mainHeroStringId")
                || !SafeReportName(name) || (!follow && !NobleInquiry.AsksAbout(NobleInquiry.SubjectWords(words), name)))) return "";

            bool Keep(Dictionary<string, object> item) =>
                !NobleInquiry.UnsafePull(ReadFirstString(item, "id", "pullId", "type"));
            pulls = pulls?.Where(Keep).ToList();
            bundles = bundles?.Where(Keep).ToList();
            const string rule = "WHEREABOUTS. Use only this lead for the location question. Never infer a present location, route or destination from a seat, fief, party, earlier dialogue or other context. Give no coordinates. ";
            if (ambiguous) return rule + "Ask which person they mean, perhaps by asking for a clan. Offer no location.";
            var present = ReadDictionaryList(CurrentContinuityPresence(payload), "people")
                .Any(x => ReadString(x, "heroStringId", "") == target &&
                    (ReadBool(x, "conversationWitness", false) || ReadString(x, "roomPresence", "") == "present"));
            if (present) return rule + name + " is here in the scene. Acknowledge their presence naturally.";

            string unknown = rule + "You have no reliable recent word to share about " + name
                + ". Say so in character without guessing or confirming a suggestion.";
            var source = ReadDictionary(request, "arrival");
            var speaker = ReadDictionary(payload, "speaker") ?? ReadDictionary(payload, "hero");
            if (source == null || !ReadBool(speaker, "isLord", false) || !ReadBool(speaker, "isAlive", false)
                || ReadBool(speaker, "isChild", true) || ReadBool(speaker, "isPrisoner", true)
                || ReadString(speaker, "heroStringId", "") != observer) return unknown;
            var entry = new NobleReports.Arrival
            {
                Hero = target, Clan = ReadString(source, "clanId", ""), Kingdom = ReadString(source, "kingdomId", ""),
                Minute = ReadLong(source, "minute", -1), Place = ReadString(source, "settlementId", "")
            };
            string place = ReadString(source, "settlement", "");
            string campaign = ReadString(payload, "campaignId", "");
            string clan = ReadString(speaker, "clanId", "");
            bool kin = clan == entry.Clan;
            long now = NobleReports.Minute(ReadDouble(payload, "worldDay", -1));
            if (campaign.Length == 0 || clan.Length == 0 || entry.Clan.Length == 0 || entry.Kingdom.Length == 0
                || entry.Kingdom != ReadString(speaker, "kingdomId", "") || entry.Place.Length == 0
                || !SafeReportName(place) || !NobleReports.Timely(now, entry.Minute, kin)
                || !NobleReports.Heard(campaign, observer, entry, kin)) return unknown;
            long age = now - entry.Minute;
            string when = age < NobleReports.Day ? "less than a day ago"
                : age < 1.5 * NobleReports.Day ? "about a day ago"
                : "about " + Math.Round(age / (double)NobleReports.Day, MidpointRounding.AwayFromZero) + " days ago";
            return rule + "The last word you heard was that " + name + " entered " + place + " " + when
                + ". In your own voice give the place and rough age as hearsay. You did not witness it. They may have moved on."
                + (age >= 3 * NobleReports.Day ? " Warn that the news is getting old." : "");
        }

        private static bool SafeReportName(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 100
            && !text.Any(char.IsControl) && text.IndexOfAny(new[] { '<', '>', '{', '}', '[', ']', '\x60' }) < 0;
    }
}
