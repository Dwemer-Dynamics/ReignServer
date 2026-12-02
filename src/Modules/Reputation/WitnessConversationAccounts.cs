using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReignBetaServer
{
    internal static partial class ReputationService
    {
        private static readonly Regex InquiryStart = new(
            @"^(?:(?:please|so|well|now)[,\s]+)*(?:who|what|where|when|which|why|how|tell me|have you|did you|do you|can you|could you|would you|is there|any (?:word|news|reports?|rumou?rs?|gossip)|(?:word|news|reports?|rumou?rs?|gossip) (?:of|about)|i(?:'d| would) like to (?:hear|know)|i want to (?:hear|know))\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex InquiryReference = new(
            @"\b(?:about|of|regarding|concerning)\s+(?:him|her|them)\b|\b(?:his|her|their)\s+(?:rule|reputation|conduct|deeds)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex InquiryWord = new(@"[\p{L}\p{M}\p{Nd}]+(?:['’\-][\p{L}\p{M}\p{Nd}]+)*");

        internal static string WitnessInquiryTopic(string speech)
        {
            if (string.IsNullOrWhiteSpace(speech)) return "";
            var questions = new List<string>();
            string previous = "";
            foreach (Match match in Regex.Matches(speech,@"[^.!?;\r\n]+[.!?;]?"))
            {
                string sentence = match.Value.Trim();
                string clause = sentence, preceding = previous;
                // A new question after a comma can change subjects in the middle of a sentence.
                if (!InquiryStart.IsMatch(clause))
                    foreach (Match pause in Regex.Matches(sentence,@"[,—–:]\s*"))
                    {
                        string next = sentence[(pause.Index+pause.Length)..];
                        if (!InquiryStart.IsMatch(next)) continue;
                        preceding = sentence[..pause.Index];
                        clause = next;
                        break;
                    }
                if (clause.EndsWith('?') || InquiryStart.IsMatch(clause))
                {
                    if (preceding.Length>0 && InquiryReference.IsMatch(clause)) questions.Add(preceding);
                    questions.Add(clause);
                }
                previous = sentence;
            }
            return string.Join(" . ",questions);
        }

        // Supply exact words and contiguous names from the player's current utterance. A phrase never
        // crosses a sentence or a comma. The database resolves names before it reads any accounts.
        private static HashSet<string> InquiryNamePhrases(string text)
        {
            var matches = InquiryWord.Matches(text);
            var words = matches.Count<=128 ? matches.Cast<Match>().ToArray()
                : matches.Cast<Match>().Take(64).Concat(matches.Cast<Match>().TakeLast(64)).ToArray();
            var phrases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int start=0; start<words.Length; start++)
            {
                var name = new StringBuilder();
                for (int i=start; i<words.Length && i<start+6; i++)
                {
                    if (i>start)
                    {
                        var last = words[i-1];
                        if (!string.IsNullOrWhiteSpace(text[(last.Index+last.Length)..words[i].Index])) break;
                        name.Append(' ');
                    }
                    string word = words[i].Value;
                    if (word.EndsWith("'s",StringComparison.OrdinalIgnoreCase) || word.EndsWith("’s",StringComparison.OrdinalIgnoreCase))
                        word = word[..^2];
                    name.Append(word);
                    if (name.Length>=2) phrases.Add(name.ToString());
                }
            }
            return phrases;
        }

        internal static bool AppendWitnessInquiry(StringBuilder prompt, HashSet<string> subjects, ReignDbConnection c,
            string campaign, string observer, string player, Dictionary<string,object> payload, string text)
        {
            double day = ReadDouble(payload,"worldDay",-1);
            if (!double.IsFinite(day) || day<0) return false;
            string timeline = ReadString(payload,"timelineId","");
            if (string.IsNullOrWhiteSpace(timeline)) timeline = WorldSimulationService.ActiveWorldHistoryTimeline(c);
            if (string.IsNullOrWhiteSpace(timeline)) timeline = "main";
            if (!RelationshipsService.WitnessOpinionsActive(c,campaign,timeline)) return false;
            var names = ReputationStore.NamedInquirySubjects(c,InquiryNamePhrases(text));
            var lines = new List<string>();
            var questionWords = DialogueService.MemoryQueryTerms(text);
            foreach (var person in names)
            {
                string id = ReadString(person,"hero_id","");
                string name = ReadString(person,"label","");
                if (id.Length==0)
                {
                    if (names.Any(n => ReadString(n,"hero_id","").Length>0
                        && ReadString(n,"label","").StartsWith(name+" ",StringComparison.OrdinalIgnoreCase))) continue;
                    lines.Add(name+" — the name is ambiguous. Ask whom the player means before attributing a story.");
                    continue;
                }
                if (id.Equals(observer,StringComparison.OrdinalIgnoreCase)
                    || id.Equals(player,StringComparison.OrdinalIgnoreCase) || !subjects.Add(id)) continue;
                var terms = questionWords.Except(InquiryWord.Matches(name).Select(w=>w.Value),StringComparer.OrdinalIgnoreCase)
                    .Where(w => w is not ("know" or "heard" or "hear" or "tell" or "anything" or "think" or "rumor" or "rumour" or "gossip"))
                    .Take(12).ToArray();
                var accounts = KnownAccounts(c,timeline,observer,id,day,3,forConversation:true,topicTerms:terms);
                lines.Add(name + (accounts.Count==0 ? " — you have no report to share." : ":"));
                foreach (var row in accounts)
                {
                    string role = ReadString(row,"conduct","") switch
                    {
                        "public_familiarity" or "sovereign_humiliation" or "public_accusation" or "public_commendation"
                            => id==ReadString(row,"authorId","") ? " (said by this person)" : " (said to or about this person)",
                        _ => ""
                    };
                    lines.Add("  " + row["label"] + role + " — " + row["description"]);
                }
                if (subjects.Count==3) break;
            }
            if (lines.Count>0)
            {
                prompt.AppendLine("PEOPLE THE PLAYER ASKED ABOUT");
                foreach (string line in lines) prompt.AppendLine(line);
                prompt.AppendLine("You can answer in your own words. A report can be about someone you have never met. Attribute hearsay as something you heard. Only describe seeing an event when you witnessed it. Respect corrections, your loyalties, and who can hear your reply. You may be discreet. When you have no account to share, draw on ordinary knowledge or say so. Never invent gossip, a source, or a personal meeting.");
            }
            return lines.Count>0;
        }
    }
}
