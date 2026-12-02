using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReignBetaServer
{
    internal static partial class RelationshipsService
    {
        private static readonly int[] DisclosureAffinity = { 10, 30, 50, 70, 85 };
        private static readonly int[] DisclosureDays = { 1, 3, 6, 10, 16 };
        private static readonly int[] DisclosureElapsed = { 0, 3, 7, 14, 28 };

        internal static int EarnedDisclosureStage(int affinity, int contacts, int elapsed, double socialTrust, bool privateAudience)
        {
            double openness = Math.Clamp((socialTrust - 50) / 50, -1, 1);
            double pace = 1 - .25 * openness;
            int shift = (int)Math.Round(openness * 8, MidpointRounding.AwayFromZero);
            int stage = 0;
            for (int i = 0; i < DisclosureAffinity.Length; i++)
            {
                bool secret = i == 4;
                int trust = secret ? 85 : DisclosureAffinity[i] - shift;
                int days = (int)Math.Ceiling(DisclosureDays[i] * pace);
                int age = (int)Math.Ceiling(DisclosureElapsed[i] * pace);
                if (secret && (!privateAudience || contacts < 12 || elapsed < 21)) break;
                if (affinity < trust || contacts < days || elapsed < age) break;
                stage = i + 1;
            }
            return stage;
        }

        internal static List<string> DisclosureListeners(string owner, string peer, Dictionary<string,object> payload,
            IEnumerable<string> participants, bool letter, out bool privateAudience)
        {
            string whisper = ReadString(payload, "privateAudienceHeroStringId", "");
            if (whisper.Length > 0 || letter)
            {
                privateAudience = letter || whisper == owner;
                return privateAudience && !string.IsNullOrWhiteSpace(peer) && owner != peer ? new List<string> {peer} : new List<string>();
            }
            var scene = DialogueService.ConversationSceneSnapshot(ReadString(payload,"mode","dialogue"),payload);
            privateAudience = ReadBool(scene,"private",false) && !ReadBool(scene,"coercive",false);
            var listeners = ReadStringList(scene,"witnessIds").Append(peer)
                .Concat(participants ?? Enumerable.Empty<string>())
                .Concat(ReadDictionaryList(ReadDictionary(payload,"conversationSceneState"),"current")
                    .Select(p=>ReadFirstString(p,"heroStringId","heroId")));
            if (!privateAudience)
                listeners = listeners.Concat(ReadDictionaryList(payload,"sceneParticipants")
                    .Select(p=>ReadFirstString(p,"heroStringId","heroId")));
            return listeners.Where(id=>!string.IsNullOrWhiteSpace(id) && !id.Equals(owner,StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(52).ToList();
        }

        internal static int AudienceDisclosureStage(string campaign,string owner,string peer,double day,
            Dictionary<string,object> characteristics,Dictionary<string,object> context,List<string> listeners,bool privateAudience)
        {
            if (string.IsNullOrWhiteSpace(campaign) || string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(peer)
                || !double.IsFinite(day) || day < 0 || listeners.Count == 0 || listeners.Count > 51
                || ReadBool(context,"officialMemoryFirewall",false) || ReadString(context,"conversationMode","") == "ambassador_official")
                return 0;
            using var connection = ReignDatabase.OpenCampaignConnection(campaign);
            var rows = RelationshipsStore.ReadDisclosureAudience(connection,DialogueService.ContinuityTimeline(context),owner,listeners,day);
            double trust = RelationshipTraitPercent(ReadDictionary(characteristics,"traits"),"socialTrust");
            if (rows.Count != listeners.Count) return 0;
            return rows.Min(r => EarnedDisclosureStage(ReadInt(r,"direct_affinity",0), ReadInt(r,"contact_days",0),
                (int)Math.Floor(day)-ReadInt(r,"first_day",(int)Math.Floor(day)),trust,privateAudience));
        }

        internal static string BondDescription(Dictionary<string,object> facts)
        {
            var descriptions = new List<string>();
            if (ReadInt(facts,"party_days",0) >= 2) descriptions.Add("you have traveled in the same party on several days");
            switch (ReadString(facts,"development",""))
            {
                case "mutual_affection": descriptions.Add("the two of you have declared your love to each other"); break;
                case "withdrawn_affection": descriptions.Add("one of you explicitly ended the romantic bond"); break;
            }
            return string.Join(", ",descriptions);
        }

        // Require a direct declaration in an accepted spoken sentence. Reported
        // quotations, quoted questions, stage directions and conditionals are
        // deliberately insufficient to change the pair's durable history.
        private static bool Declares(IReadOnlyList<string> spans, string expression) =>
            spans.SelectMany(span => Regex.Split(span, @"(?<=[.!?])\s+|\r?\n"))
                .Any(line => Regex.IsMatch(line.Trim(), expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

        internal static string AcceptedBondDevelopment(IReadOnlyList<string> player, IReadOnlyList<string> npc)
        {
            const string withdrawn = @"^I (?:no longer love you|do not love you anymore|am ending our relationship)[.!]?$";
            const string affection = @"^I(?: am in love with you| love you)(?:,? (?:too|as well|with all my heart))?[.!]?$";
            if (Declares(player,withdrawn) || Declares(npc,withdrawn)) return "withdrawn_affection";
            return Declares(player,affection) && Declares(npc,affection) ? "mutual_affection" : "";
        }

        internal static void AcceptDisclosureContact(ReignDbConnection c, DialogueService.AcceptedConversationUnit unit,
            List<Dictionary<string,object>> rows)
        {
            double day = ReadDouble(unit.Payload,"worldDay",-1);
            if (!unit.CommitEffects || !unit.RetrievalEligible || !double.IsFinite(day) || day < 0
                || string.IsNullOrWhiteSpace(unit.Player) || string.IsNullOrWhiteSpace(unit.Hero) || unit.Player == unit.Hero
                || ReadBool(unit.Payload,"officialMemoryFirewall",false) || ReadString(unit.Payload,"conversationMode","") == "ambassador_official"
                || unit.EventType is not ("dialogue_turn" or "party_chat_turn" or "social_event_turn")) return;
            if (unit.GroupConversation && !unit.PrivateWhisper && !ReadStringList(unit.Parsed,"addressedHeroStringIds").Contains(unit.Player)
                && ReadString(unit.Parsed,"reactionTargetHeroStringId","") != unit.Player) return;
            Dictionary<string,object> Source(string who, string role, string words) => rows.FirstOrDefault(row =>
                ReadString(row,"event_id","")==unit.EventId && ReadString(row,"status","")=="active"
                && ReadString(row,"role","")==role && ReadString(row,"speaker_id","")==who && ReadString(row,"text","")==words);
            var player = Source(unit.Player,"player",unit.PlayerText);
            var npc = Source(unit.Hero,"npc",unit.Reply);
            if (player == null || npc == null || ReadString(player,"exchange_id","") != ReadString(npc,"exchange_id","")
                || ReadString(player,"session_id","") != ReadString(npc,"session_id","")) return;
            var playerWords = DialogueService.AcceptedRelationshipSpeech(unit.PlayerText);
            var npcWords = DialogueService.AcceptedRelationshipSpeech(unit.Reply);
            if (playerWords.Count == 0 || npcWords.Count == 0) return;
            var party = ReadDictionary(unit.Payload,"partyContext");
            bool together = ReadString(party,"schema","")=="reign-party-context-v2" && ReadBool(party,"complete",false)
                && ReadString(party,"source","")=="native_main_party_rosters" && Math.Abs(ReadDouble(party,"worldDay",-2)-day) < .01
                && ReadDictionaryList(party,"members").Any(m=>ReadString(m,"heroStringId","")==unit.Hero);
            var args = new Dictionary<string,object> { ["timeline"]=DialogueService.ContinuityTimeline(unit.Payload),
                ["pair"]=AmbientPairKey(unit.Hero,unit.Player), ["day"]=(int)Math.Floor(day), ["time"]=day, ["ts"]=unit.Timestamp,
                ["source"]=unit.EventId, ["party"]=together?1:0, ["playerTurn"]=ReadString(player,"turn_id",""), ["npcTurn"]=ReadString(npc,"turn_id","") };
            RelationshipsStore.RecordContactDay(c,args);
            if (!unit.GroupConversation || unit.PrivateWhisper)
            {
                string development=AcceptedBondDevelopment(playerWords,npcWords);
                if (development.Length > 0)
                {
                    args["development"]=development;
                    RelationshipsStore.RecordBondDevelopment(c,args);
                }
            }
        }
    }
}
