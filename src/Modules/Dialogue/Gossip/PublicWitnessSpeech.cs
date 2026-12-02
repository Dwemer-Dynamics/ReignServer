using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private sealed record DirectWitnessWords(string Conduct, string Quote, string SubjectName);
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
            @"|,\s*(?:my\s+)?love[.!?]?$", WitnessWordOptions);
        private static readonly Regex QualifiedWitnessWords = new(
            @"\b(?:if|unless|suppose|supposing|pretend(?:ing)?|rehears(?:e|al|ing)|reenact(?:ment|ing)?|in jest|for example|as an example)\b" +
            @"|,\s*(?:said|says|asked)\b|[?!.]\s+(?:he|she|they) (?:said|asked|repeated)\b|\bthat (?:is|was) what .{1,50}? (?:said|asked)\b",
            WitnessWordOptions);
        private static readonly Regex CourtInterior = new(
            @"\b(?:lords?['’]?\s+hall|throne room|audience chamber|great hall)\b", WitnessWordOptions);
        private static readonly Regex PossiblePublicAct = new(
            @"\bI\s+(?:(?:hereby|publicly)\s+)?(?:accuse|charge|commend|praise)\s|\blove,\s|,\s*(?:my\s+)?love(?:[.!?]|$)",
            WitnessWordOptions);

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

        private static DirectWitnessWords DirectPublicWords(string raw, string counterpart,
            Dictionary<string,Dictionary<string,object>> people)
        {
            if (!MightContainDirectWitnessWords(raw)) return null;
            string span=DirectWitnessSpan(raw);
            if (span.Length==0) return null;
            string clause=span;
            var address=WitnessAddress.Match(span);
            string addressee=address.Success ? SpokenWitnessSubject(address.Groups["who"].Value,people.Values) : "";
            if (addressee.Length>0)
                clause=span[address.Length..];
            if (span.Length<=480 && !Regex.IsMatch(clause.TrimEnd('.','!'),@"[.;:!?\r\n]"))
            {
                var claim=WitnessClaim.Match(clause);
                if (claim.Success && !Regex.IsMatch(claim.Groups["basis"].Value,@"^(?:nothing|no\b|neither\b)",WitnessWordOptions))
                    return new(claim.Groups["charge"].Success ? "public_accusation":"public_commendation",
                    span,claim.Groups["who"].Value.Trim());
            }
            if (addressee.Length>0 && !GossipSameId(addressee,counterpart)) return null;
            int end=clause.IndexOfAny(new[]{'.','!','?','\r','\n'});
            string sentence=(end<0 ? clause : clause[..(end+1)]).Trim();
            return sentence.Length is >0 and <=480 && CourtVocative.IsMatch(sentence)
                ? new("public_familiarity",sentence,"") : null;
        }

        private static bool FormalCourtAddress(AcceptedConversationUnit unit, string author, string counterpart,
            Dictionary<string,Dictionary<string,object>> people, Dictionary<string,Dictionary<string,object>> present)
        {
            if (!present.TryGetValue(author,out var a) || !present.TryGetValue(counterpart,out var b)
                || GossipSameId(author,counterpart) || !people.TryGetValue(author,out var first)
                || !people.TryGetValue(counterpart,out var second) || GossipFamily(first,second)
                || GossipSameId(ReadString(a,"clanId",""),ReadString(b,"clanId",""))
                || ReadDouble(a,"age",0)<18 || ReadDouble(b,"age",0)<18
                || !(ReadBool(a,"isRuler",false) || ReadBool(b,"isRuler",false))) return false;
            string realmA=ReadString(a,"kingdomId",""), realmB=ReadString(b,"kingdomId","");
            bool foreign=realmA.Length>0 && realmB.Length>0 && !GossipSameId(realmA,realmB);
            bool LivingSpouse(Dictionary<string,object> person) =>
                people.TryGetValue(ReadString(person,"spouseId",""),out var spouse) && ReadBool(spouse,"isAlive",false);
            if (!foreign && !LivingSpouse(first) && !LivingSpouse(second)) return false;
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
            if (ReadDictionaryList(unit.Payload,"groupTurnResponses")
                .Any(row=>GossipSameId(ReadFirstString(row,"heroStringId","speakerHeroStringId"),reaction))) return reaction;
            return addressed.Count==1 && GossipSameId(addressed[0],author) ? unit.Player : "";
        }

        private static string ExactPublicClaimSubject(Dictionary<string,object> signal, string quote, string raw,
            string counterpart, bool addressedHere, Dictionary<string,Dictionary<string,object>> people, DirectWitnessWords direct=null)
        {
            string conduct=ReadString(signal,"conduct","");
            if (direct!=null && direct.Conduct is "public_accusation" or "public_commendation")
            {
                if (direct.Conduct!=conduct || !direct.Quote.Contains(quote,StringComparison.Ordinal)) return "";
                if (direct.SubjectName.Equals("you",StringComparison.OrdinalIgnoreCase)) return addressedHere ? counterpart : "";
                return SpokenWitnessSubject(direct.SubjectName,people.Values);
            }
            // Other declarative allegations and commendations need the existing writer's judgment.
            // Its subject hint must be the directly named subject of the exact public clause.
            string span=DirectWitnessSpan(raw);
            if (span.Length==0 || quote.Length==0 || quote.Contains('?')) return "";
            var address=WitnessAddress.Match(span);
            if (address.Success && SpokenWitnessSubject(address.Groups["who"].Value,people.Values).Length>0)
            {
                if (quote.StartsWith(address.Value,StringComparison.Ordinal)) quote=quote[address.Length..];
                span=span[address.Length..];
            }
            if (quote.Length==0 || !span.StartsWith(quote,StringComparison.Ordinal)
                || (span.Length!=quote.Length && !".!".Contains(quote[^1]))) return "";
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
