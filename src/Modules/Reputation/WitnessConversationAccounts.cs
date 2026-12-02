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

        private static string GovernmentReportFinding(Dictionary<string,object> row)
        {
            var findings = new List<string>(2);
            switch (ReadString(row,"archetype",""))
            {
                case "provider_of_the_realm":
                    if (ReadBool(row,"broad_supply",false)) findings.Add("Most holdings covered by the report had food in store.");
                    if (ReadBool(row,"recovery",false)) findings.Add("Food supplies recovered after a spell of hunger in at least one surveyed fief.");
                    break;
                case "keeper_of_order":
                    if (ReadBool(row,"broad_order",false)) findings.Add("Good order held in most of the holdings covered by the report.");
                    if (ReadBool(row,"recovery",false)) findings.Add("Security recovered in at least one surveyed fief where it had been low.");
                    break;
                case "starving_crown":
                    if (ReadBool(row,"starvation",false)) findings.Add("At least one surveyed fief ran out of food for several days.");
                    if (ReadBool(row,"low_supply",false)) findings.Add("The survey found critically low and falling food stocks in part of the realm.");
                    break;
                case "lawless_crown":
                    if (ReadBool(row,"critical_security",false)) findings.Add("At least one surveyed fief endured critically low security for several days.");
                    if (ReadBool(row,"low_security",false)) findings.Add("Some surveyed fiefs had low security and several days without improvement.");
                    break;
            }
            return string.Join(" ",findings);
        }

        internal static bool AppendWitnessInquiry(StringBuilder prompt, HashSet<string> subjects, ReignDbConnection c,
            string campaign, string observer, string player, Dictionary<string,object> payload, string text,
            List<Dictionary<string,object>> publicSubjects = null)
        {
            double day = ReadDouble(payload,"worldDay",-1);
            if (!double.IsFinite(day) || day<0) return false;
            string timeline = ReadString(payload,"timelineId","");
            if (string.IsNullOrWhiteSpace(timeline)) timeline = WorldSimulationService.ActiveWorldHistoryTimeline(c);
            if (string.IsNullOrWhiteSpace(timeline)) timeline = "main";
            if (!RelationshipsService.WitnessOpinionsActive(c,campaign,timeline)) return false;
            var names = ReputationStore.NamedInquirySubjects(c,InquiryNamePhrases(text));
            // Keep the disambiguated labels from this listener's audible question. Public recall
            // may cover several named people even when the personal-account block reaches its cap.
            publicSubjects?.AddRange(names.Where(person => ReadString(person,"hero_id","").Length > 0));
            var lines = new List<(string Text, long OriginalGovernmentReport, string PublicAuthor)>();
            var questionWords = DialogueService.MemoryQueryTerms(text);
            foreach (var person in names)
            {
                string id = ReadString(person,"hero_id","");
                string name = ReadString(person,"label","");
                if (id.Length==0)
                {
                    if (names.Any(n => ReadString(n,"hero_id","").Length>0
                        && ReadString(n,"label","").StartsWith(name+" ",StringComparison.OrdinalIgnoreCase))) continue;
                    lines.Add((name+" — the name is ambiguous. Ask whom the player means before attributing a story.",0,""));
                    continue;
                }
                if (id.Equals(observer,StringComparison.OrdinalIgnoreCase)
                    || id.Equals(player,StringComparison.OrdinalIgnoreCase) || !subjects.Add(id)) continue;
                var terms = questionWords.Except(InquiryWord.Matches(name).Select(w=>w.Value),StringComparer.OrdinalIgnoreCase)
                    .Where(w => w is not ("know" or "heard" or "hear" or "tell" or "anything" or "think" or "rumor" or "rumour" or "gossip"))
                    .Take(12).ToArray();
                var accounts = KnownAccounts(c,timeline,observer,id,day,3,forConversation:true,topicTerms:terms);
                lines.Add((name + (accounts.Count==0 ? " — you have no report to share." : ":"),0,""));
                foreach (var row in accounts)
                {
                    string role = ReadString(row,"conduct","") switch
                    {
                        "public_accusation" when ReadString(row,"sourceKind","")=="public_court_record"
                            => " (the court's ruling about this person)",
                        "public_familiarity" or "sovereign_humiliation" or "public_accusation" or "public_commendation"
                            => id==ReadString(row,"authorId","") ? " (said by this person)" : " (said to or about this person)",
                        _ => ""
                    };
                    long original = ReadInt(row,"version",0)==1 && ReadString(row,"conduct","") is ("government_success" or "government_failure")
                        ? ReadLong(row,"number",0) : 0;
                    string author=ReadInt(row,"version",0)==1 && ReadString(row,"sourceKind","")=="accepted_public_words"
                        && ReadString(row,"conduct","") is ("public_accusation" or "public_commendation")
                        ? ReadString(row,"authorId","") : "";
                    string telling = ReadString(row,"sourceKind","")=="accepted_public_words"
                        && ReadString(row,"evidence","")=="credible_report"
                        ? " You heard this account later. Its audience and onward circulation are unspecified." : "";
                    lines.Add(("  " + row["label"] + role + " — " + row["description"] + telling,original,author));
                }
                if (subjects.Count==3) break;
            }
            if (lines.Count>0)
            {
                prompt.AppendLine("PEOPLE THE PLAYER ASKED ABOUT");
                var originals = lines.Select(line => line.OriginalGovernmentReport).Where(number => number>0).Distinct().ToArray();
                var findings = ReputationStore.NamedInquiryGovernmentFindings(c,campaign,originals)
                    .ToDictionary(row => ReadLong(row,"incident_no",0),GovernmentReportFinding);
                // Read only this observer's established identity for authors of accounts already selected.
                // An audible allegation identifies its named subject, not an unknown accuser.
                var authors=lines.Select(line=>line.PublicAuthor).Where(id=>id.Length>0 && id!=observer && id!=player)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var knownAuthors=CharactersService.ReadAudienceAcquaintances(c,observer,authors);
                foreach (var (line, number, author) in lines)
                {
                    findings.TryGetValue(number,out var finding);
                    string attribution="";
                    if (author.Length>0)
                    {
                        var identity=ReadDictionary(payload,"identityView");
                        if (author==observer) attribution=" You were the original speaker.";
                        else
                        {
                            string speaker=author==player ? ReadFirstString(identity,"usableName","safeLabel") : "";
                            if (knownAuthors.TryGetValue(author,out var known))
                            {
                                var view=CharactersService.BuildIdentityView(known,new());
                                speaker=ReadFirstString(view,"usableName","safeLabel");
                            }
                            attribution=" The original speaker was "+(speaker.Length==0 ? "an unidentified speaker" : speaker)+".";
                        }
                    }
                    prompt.AppendLine(line + (string.IsNullOrEmpty(finding) ? "" : " " + finding) + attribution);
                }
                prompt.AppendLine("Speak in your own words. You can be discreet, give your opinion, decline to share, or say which details never reached you. A report can be about someone you have never met. Attribute what you heard, what you witnessed and what was publicly announced to their respective sources. A gathering named in an account places the original remark there. Identify a teller, other listeners or further spread only when your sources name them.");
                prompt.AppendLine("Keep each public decision with the ruler or assembly the announcement names. A remark on this floor establishes what its speaker said. Attribute the claim to that speaker even if someone repeats it. Repetition supplies no independent confirmation.");
                prompt.AppendLine("Each account gives the extent of its information. If only the topic is known, leave its findings unknown. A public announcement elsewhere in your memory can supply public news even when you have no personal report. Keep who did or said what, the direction and scope of the finding, and whether anything remained pending, unresolved, corrected or withdrawn. When a ruling settles one question but leaves a wider dispute open, preserve that distinction. Use the recorded words for a direct quotation. You may speak of ordinary custom as custom. Illustrations, style examples and unrelated facts supply no evidence about this person.");
                prompt.AppendLine("The version you know sets the level of detail. Keep qualifiers such as one, some or most with the claim. Give a particular place, participant, action or cause only when an account you know supports it. One remark establishes one occasion. You may voice suspicions about its meaning as your own opinion.");
            }
            return lines.Count>0;
        }
    }
}
