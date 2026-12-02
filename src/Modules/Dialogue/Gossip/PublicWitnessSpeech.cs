using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private sealed record DirectWitnessWords(string Conduct, string Quote, string SubjectName, string Addressee = "");
        private sealed record WitnessClause(string Words, string LeadingAction, bool FirstInSpan);
        private const RegexOptions WitnessWordOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const string WitnessNamePattern = @"[\p{L}\p{M}][\p{L}\p{M}\p{N}'’ -]{0,78}?[\p{L}\p{M}\p{N}]";
        private static readonly Regex WitnessClaim = new(
            @"^I\s+(?:(?:hereby|publicly)\s+)?(?:(?<charge>accuse)\s+(?<who>" + WitnessNamePattern +
            @")\s+of|(?<charge>charge)\s+(?<who>" + WitnessNamePattern +
            @")\s+with|(?<praise>commend|praise)\s+(?<who>" + WitnessNamePattern +
            @")\s+for)\s+(?<basis>\S.*)$", WitnessWordOptions);
        private static readonly Regex WitnessAddress = new(@"^(?<who>" + WitnessNamePattern +
            @"),\s*(?:(?:hear me|listen(?: to me)?)[.!]\s*)?", WitnessWordOptions);
        private static readonly Regex CourtVocative = new(
            @"^(?:my\s+)?love,\s+(?:(?:would|could|can|will|shall) you\b|you\b|your\b|I\b|we\b|let\b|take\b|tell\b|look\b|stay\b|come\b|listen\b|please\b)" +
            @"|,\s*(?:my\s+)?love[.!?]?$|,\s*(?:my\s+)?love\s*[,—–]\s*(?:(?:would|could|can|will|shall) you\b|you\b|your\b|please\b|chew\b|stay\b|come\b|tell\b|listen\b|look\b)", WitnessWordOptions);
        private static readonly Regex QualifiedWitnessWords = new(
            @"\b(?:if|unless|suppose|supposing|pretend(?:ing)?|rehears(?:e|al|ing)|reenact(?:ment|ing)?|in jest|for example|as an example)\b" +
            @"|,\s*(?:said|says|asked)\b|[?!.]\s+(?:he|she|they) (?:said|asked|repeated)\b|\bthat (?:is|was) what .{1,50}? (?:said|asked)\b",
            WitnessWordOptions);
        private static readonly Regex CourtInterior = new(
            @"\b(?:lords?['’]?\s+hall|throne room|audience chamber|great hall)\b", WitnessWordOptions);
        private static readonly Regex PossiblePublicAct = new(
            @"\bI\s+(?:(?:hereby|publicly)\s+)?(?:accuse|charge|commend|praise)\s|\blove,\s|,\s*(?:my\s+)?love(?:\s*[,—–]|[.!?]|$)",
            WitnessWordOptions);
        private static readonly Regex WitnessSpeechFrame = new(
            @"\b(?:recit(?:e|es|ed|ing)|quot(?:e|es|ed|ing)|reenact(?:s|ed|ing)?|re-enact(?:s|ed|ing)?|impersonat(?:e|es|ed|ing)|repeat after me|in (?:the|a|my|his|her|their) (?:play|story|tale|song)|in character|rehears(?:e|es|ed|ing|al)|silently|mouth(?:s|ed|ing) the words)\b" +
            @"|\b(?:said|says|asked|called|told|used to say|would say)(?:\s+to\s+[^.!?]{1,40})?\s*[,;:]" +
            @"|\b(?:used to say|would say|said these words|said this|repeat the following|read(?:s|ing)? from|imitat(?:e|es|ed|ing)|mimic(?:s|ked|king)?)\b", WitnessWordOptions);
        private static readonly Regex WitnessGaze = new(
            @"^(?:a (?:quick |brief |dry )?glance|(?:I|he|she|they) (?:glances?|looks?|turns?))" +
            @"(?: (?:sideways|back|directly))? (?:at|to|towards?) (?<who>[\p{L}\p{M}][\p{L}\p{M}\p{N}'’ -]{0,78})(?:[,.;:]|$)", WitnessWordOptions);

        private static bool MightContainDirectWitnessWords(string text) => !string.IsNullOrWhiteSpace(text)
            && text.Length<=12000 && PossiblePublicAct.IsMatch(text);

        // Resolve only the complete name actually spoken. A titled namesake can make a short
        // name ambiguous without granting that alias permission to identify anyone.
        private static string SpokenWitnessSubject(string name, IEnumerable<Dictionary<string,object>> people)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length>80) return "";
            string found="";
            foreach (var person in people)
            {
                string full=ReadString(person,"name","").Trim();
                if (full.StartsWith(name+" ",StringComparison.OrdinalIgnoreCase)) return "";
                if (!full.Equals(name,StringComparison.OrdinalIgnoreCase)) continue;
                string id=GossipHeroId(person);
                if (id.Length==0 || (found.Length>0 && !GossipSameId(found,id))) return "";
                found=id;
            }
            return found;
        }

        private static bool QuotedOrQualifiedWitnessWords(string text) =>
            text.IndexOfAny(new[]{'"','“','”','‘','«','»'})>=0
            || Regex.IsMatch(text,@"(?:^|\s)'[^']|['’](?:[.,!;:]|\s|$)",RegexOptions.CultureInvariant)
            || QualifiedWitnessWords.IsMatch(text);

        // An unclassified act needs independently intelligible current words. A surrounding
        // performance, an ambiguous stage direction, or a phrase embedded in a story cannot qualify.
        private static string DirectWitnessSpan(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Length>12000) return "";
            var spans=PublicGossipSpeechSpans(raw);
            if (spans.Count!=1 || QuotedOrQualifiedWitnessWords(spans[0])) return "";
            if (!raw.Trim().Equals(spans[0],StringComparison.Ordinal))
            {
                var actions=InputNarrationBlocks(raw);
                if (actions.Count==0 || actions.Any(a=>!Regex.IsMatch(ReadString(a,"text","").Trim(),
                    @"^(?:(?:she|he|they|I)\s+)?(?:nods?|smiles?|inclines? (?:her|his|their|my) head|lifts? (?:her|his|their|my) chin)\.?$",
                    WitnessWordOptions))) return "";
            }
            return spans[0];
        }

        private static DirectWitnessWords DirectClaim(string span,Dictionary<string,Dictionary<string,object>> people)
        {
            if (span.Length==0 || span.Length>480) return null;
            string clause=span;
            var address=WitnessAddress.Match(span);
            string addressee=address.Success ? SpokenWitnessSubject(address.Groups["who"].Value,people.Values) : "";
            if (addressee.Length>0)
                clause=span[address.Length..];
            if (!Regex.IsMatch(clause.TrimEnd('.','!'),@"[.;:!?\r\n]"))
            {
                var claim=WitnessClaim.Match(clause);
                if (claim.Success && !Regex.IsMatch(claim.Groups["basis"].Value,@"^(?:nothing|no\b|neither\b)",WitnessWordOptions))
                    return new(claim.Groups["charge"].Success ? "public_accusation":"public_commendation",
                    span,claim.Groups["who"].Value.Trim());
            }
            return null;
        }

        private static DirectWitnessWords DirectPublicWords(string raw, string counterpart,
            Dictionary<string,Dictionary<string,object>> people, bool npcReply=false, bool sharedFloor=false)
        {
            if (!MightContainDirectWitnessWords(raw)) return null;
            var claim=DirectClaim(DirectWitnessSpan(raw),people);
            if (claim!=null) return claim;
            DirectWitnessWords found = null;
            foreach (var spoken in PublicWitnessClauses(raw))
            {
                string words = spoken.Words;
                if (!CourtVocative.IsMatch(words)) continue;
                var named = WitnessAddress.Match(words);
                string name = named.Success ? named.Groups["who"].Value : "";
                string namedId = SpokenWitnessSubject(name,people.Values);
                if (name.Length>0 && namedId.Length==0)
                {
                    bool namesake=people.Values.Any(p=>ReadString(p,"name","").Equals(name,StringComparison.OrdinalIgnoreCase)
                        || ReadString(p,"name","").StartsWith(name+" ",StringComparison.OrdinalIgnoreCase));
                    // “Michael, love” names someone. An unknown or ambiguous name does
                    // not become the floor's previous speaker. “Chew, love” does not name anyone.
                    bool unidentified=Regex.IsMatch(name,@"^\p{Lu}[\p{L}'’-]+(?: (?:of|the|\p{Lu}[\p{L}'’-]+))*$")
                        && Regex.IsMatch(words[named.Length..],@"^(?:my\s+)?love\b",WitnessWordOptions)
                        && !Regex.IsMatch(name,@"^(?:chew|eat|listen|look|stay|wait|speak|come|go|please|thanks|thank you|goodbye)$",WitnessWordOptions);
                    if (namesake || unidentified) continue;
                }
                var gaze = WitnessGaze.Match(spoken.FirstInSpan ? spoken.LeadingAction : "");
                string seenId = gaze.Success ? SpokenWitnessSubject(gaze.Groups["who"].Value.Trim(),people.Values) : "";
                if (gaze.Success && !npcReply && !spoken.LeadingAction.StartsWith("I ",StringComparison.OrdinalIgnoreCase)) continue;
                if (gaze.Success && (seenId.Length==0 || namedId.Length>0 && !GossipSameId(namedId,seenId))) continue;
                // A response to one person can address the whole table, then turn to another.
                // A later sentence on that floor needs its own named or visible direction.
                string target = FirstNonEmpty(namedId,spoken.FirstInSpan ? seenId : "",
                    !sharedFloor || spoken.FirstInSpan ? counterpart : "");
                if (target.Length==0 || found!=null) return null;
                found = new("public_familiarity",words,"",target);
            }
            return found;
        }

        // Use one complete, attributable spoken sentence. Narration can identify a visible
        // addressee but can never supply the reported words. A private projection has no spans.
        private static IEnumerable<WitnessClause> PublicWitnessClauses(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Length>12000 || WitnessSpeechFrame.IsMatch(raw)) yield break;
            var directions = new List<string>();
            var spans = PublicGossipSpeechSpans(raw,directions);
            if (spans.Count!=directions.Count || InputNarrationBlocks(raw).Any(b=>!ReadBool(b,"closed",false)
                || Regex.IsMatch(ReadString(b,"text",""),@"\b(?:just|only) for (?:her|him|them|you)|\b(?:without (?:a )?sound|lips? (?:form|shape)s?|inaudibl[ey])\b",WitnessWordOptions))) yield break;
            if (spans.Any(s=>s.Count(c=>c=='"')%2!=0 || s.Count(c=>c=='“')!=s.Count(c=>c=='”')
                || s.Count(c=>c=='«')!=s.Count(c=>c=='»') || s.Contains('‘') && s.LastIndexOf('’')<s.LastIndexOf('‘'))) yield break;
            for (int i=0;i<spans.Count;i++)
            {
                string span=spans[i];
                // An open quote can carry a reported voice across sentence boundaries.
                if (span.IndexOfAny(new[]{'"','“','”','‘','«','»'})>=0
                    || Regex.IsMatch(span,@"(?:^|\s)'[^']|['’](?:[.,!;:]|\s|$)",RegexOptions.CultureInvariant)) continue;
                bool first=true;
                foreach (Match sentence in Regex.Matches(span,@"[^.!?\r\n]+[.!?]*",RegexOptions.CultureInvariant))
                {
                    string words=sentence.Value.Trim();
                    if (words.Length==0) continue;
                    if (words.Length<=480 && !QuotedOrQualifiedWitnessWords(words)
                        && !Regex.IsMatch(words,@"\b(?:said|says|saying|called|calls|told|asked|wrote|sang)\b",WitnessWordOptions))
                        yield return new(words,directions[i],first);
                    first=false;
                }
            }
        }

        private static bool UnrelatedAdultWitnessPair(string author, string counterpart,
            Dictionary<string,Dictionary<string,object>> people, Dictionary<string,Dictionary<string,object>> present)
        {
            return present.TryGetValue(author,out var a) && present.TryGetValue(counterpart,out var b)
                && !GossipSameId(author,counterpart) && people.TryGetValue(author,out var first)
                && people.TryGetValue(counterpart,out var second) && !GossipFamily(first,second) && !GossipFamily(a,b)
                && !GossipSameId(ReadString(a,"clanId",""),ReadString(b,"clanId",""))
                && ReadDouble(a,"age",0)>=18 && ReadDouble(b,"age",0)>=18;
        }

        private static bool FormalCourtAddress(AcceptedConversationUnit unit, string author, string counterpart,
            Dictionary<string,Dictionary<string,object>> people, Dictionary<string,Dictionary<string,object>> present)
        {
            if (!UnrelatedAdultWitnessPair(author,counterpart,people,present)) return false;
            var a=present[author]; var b=present[counterpart];
            if (!(ReadBool(a,"isRuler",false) || ReadBool(b,"isRuler",false))) return false;
            // Detailed native profiles may give an independent clan as the map faction.
            // Other profiles explicitly give no kingdom. Confirm that representation in
            // the same native presence snapshot before using the identified clan.
            string Affiliation(Dictionary<string,object> profile,Dictionary<string,object> person)
            {
                if (!profile.TryGetValue("kingdomId",out var value) || value is not string realm) return "";
                if (!string.IsNullOrWhiteSpace(realm)) return realm;
                return person.TryGetValue("kingdomId",out var registered) && registered is ""
                    ? ReadString(profile,"clanId","") : "";
            }
            string realmA=Affiliation(a,people[author]), realmB=Affiliation(b,people[counterpart]);
            bool foreign=realmA.Length>0 && realmB.Length>0 && !GossipSameId(realmA,realmB);
            bool LivingSpouse(Dictionary<string,object> person) =>
                people.TryGetValue(ReadString(person,"spouseId",""),out var spouse) && ReadBool(spouse,"isAlive",false);
            if (!foreign && !LivingSpouse(people[author]) && !LivingSpouse(people[counterpart])) return false;
            bool royalRoom=CourtInterior.IsMatch(ReadString(a,"nativeLocationDescription",""))
                || CourtInterior.IsMatch(ReadString(b,"nativeLocationDescription",""));
            string template=ReadString(unit.Payload,"templateId","");
            bool hostedFeast=unit.EventType=="social_event_turn" && template.StartsWith("feast_",StringComparison.Ordinal)
                && (ReadString(a,"nativeLocationClass","")=="formal" || ReadString(b,"nativeLocationClass","")=="formal");
            return royalRoom || hostedFeast;
        }

        private static bool WitnessPrivacyVeto(Dictionary<string,object> parsed, string quote) =>
            new[]{"publicWitnessSignals","gossipSignals"}.SelectMany(key=>ReadDictionaryList(parsed,key))
                .Any(signal=>
                {
                    string cited=ReadString(signal,"evidenceQuote","").Trim();
                    return cited.Length>0 && (quote.Contains(cited,StringComparison.Ordinal) || cited.Contains(quote,StringComparison.Ordinal))
                        && (ReadBool(signal,"promisedSecrecy",false)
                            || ReadString(signal,"privacy","public")!="public" || ReadString(signal,"existencePrivacy","public")!="public");
                });

        private static string CurrentWitnessCounterpart(AcceptedConversationUnit unit, string author)
        {
            if (!unit.GroupConversation && unit.EventType!="social_event_turn")
                return GossipSameId(author,unit.Player) ? unit.Hero : unit.Player;
            var addressed=ReadStringList(ReadDictionary(unit.Payload,"groupTurnPlan"),"addressedHeroStringIds");
            if (GossipSameId(author,unit.Player)) return addressed.Count==1 ? addressed[0] : "";
            string reaction=ReadString(unit.Parsed,"reactionTargetHeroStringId","");
            if (GossipSameId(reaction,unit.Player) && !string.IsNullOrWhiteSpace(unit.PlayerText)
                && GossipSameId(unit.Player,ReadFirstString(unit.Payload,"playerHeroStringId","mainHeroStringId"))) return unit.Player;
            if (ReadDictionaryList(unit.Payload,"groupTurnResponses")
                .Any(row=>GossipSameId(ReadFirstString(row,"heroStringId","speakerHeroStringId"),reaction))) return reaction;
            return addressed.Count==1 && GossipSameId(addressed[0],author) ? unit.Player : "";
        }

        private static string ExactPublicClaimSubject(Dictionary<string,object> signal, string quote, string raw,
            string counterpart, bool addressedHere, Dictionary<string,Dictionary<string,object>> people, DirectWitnessWords direct=null)
        {
            string conduct=ReadString(signal,"conduct","");
            string DirectSubject(DirectWitnessWords claim)
            {
                if (claim.Conduct!=conduct || !claim.Quote.Contains(quote,StringComparison.Ordinal)) return "";
                if (claim.SubjectName.Equals("you",StringComparison.OrdinalIgnoreCase)) return addressedHere ? counterpart : "";
                return SpokenWitnessSubject(claim.SubjectName,people.Values);
            }
            if (direct!=null && direct.Conduct is "public_accusation" or "public_commendation") return DirectSubject(direct);
            // Other declarative allegations and commendations need the existing writer's judgment.
            // Its subject hint must be the directly named subject of the exact public clause.
            if (quote.Length==0 || quote.Contains('?')) return "";
            var matching=PublicWitnessClauses(raw).Where(c=>c.Words.Contains(quote,StringComparison.Ordinal)).Take(2).ToList();
            if (matching.Count!=1) return "";
            string span=matching[0].Words;
            var address=WitnessAddress.Match(span);
            if (address.Success && SpokenWitnessSubject(address.Groups["who"].Value,people.Values).Length>0)
            {
                if (quote.StartsWith(address.Value,StringComparison.Ordinal)) quote=quote[address.Length..];
                span=span[address.Length..];
            }
            if (quote.Length==0 || !span.TrimEnd('.','!').Equals(quote.TrimEnd('.','!'),StringComparison.Ordinal)) return "";
            var explicitClaim=DirectClaim(span,people);
            if (explicitClaim!=null) return DirectSubject(explicitClaim);
            string named=ReadString(signal,"subjectName","").Trim();
            if (named.Length==0)
            {
                if (addressedHere && Regex.IsMatch(quote,@"^you(?:r|'ve|'re|’ve|’re)?\b",WitnessWordOptions)
                    && GossipMentionedIds(quote,GossipFields(),GossipFields(),people.Values).Count==0) return counterpart;
                // Older writers omit the subject hint. Preserve a directly named, unique
                // grammatical subject and never substitute the ordinary conversation partner.
                named=people.Values.Select(p=>ReadString(p,"name","").Trim())
                    .Where(n=>n.Length>1 && quote.StartsWith(n+" ",StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(n=>n.Length).FirstOrDefault() ?? "";
                if (named.Length==0) return "";
            }
            if (!quote.StartsWith(named+" ",StringComparison.OrdinalIgnoreCase)) return "";
            string predicate=quote[(named.Length+1)..];
            // A reported, disputed, quoted or conditional claim needs a distinct source; it
            // is not the present speaker's accusation about the person who relayed it.
            if (Regex.IsMatch(predicate,@"^(?:said|says|asked|asks|heard|reported|reports|quoted|recounted|repeated|claims?|claimed|was accused|is accused|was praised|is praised|denied|denies|might|may|could|would|allegedly|supposedly|never|(?:did|does|has|is|was)\s+not|\S+n['’]t)\b",WitnessWordOptions))
                return "";
            return SpokenWitnessSubject(named,people.Values);
        }
    }
}
