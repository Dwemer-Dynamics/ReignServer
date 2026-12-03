using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        // The actual booking proves a visit. An ordinary marriage vow alone cannot
        // establish what occurred behind a closed door.
        private static readonly Regex PrivateVisitPromise = new(
            @"^I\s+(?:(?:promise|swear|pledge)(?:\s+to\s+you|\s+you)?\s+(?:(?:that\s+)?I\s+(?:will\s+never|will\s+not|won['’]t|shall\s+not)|never\s+to|not\s+to)|give\s+you\s+my\s+word\s+(?:that\s+)?I\s+(?:will\s+never|will\s+not|won['’]t)|will\s+never|will\s+not|won['’]t)\s+(?:visit|enter|return\s+to|go\s+to)\s+(?:(?:a|any|another|the)\s+)?(?:brothels?|madam(?:['’]s\s+house)?|tavern\s+house|pleasure\s+house)(?:\s+(?:again|ever\s+again|anymore))?[.!]?$",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

        internal static bool BindsPrivateVisitVow(string quote,string spoken) =>
            PrivateVisitPromise.IsMatch((quote??"").Trim()) && ExplicitPromiseClauses(spoken??"")
                .Any(clause=>string.Equals(clause.Trim().TrimEnd('.','!'),quote.Trim().TrimEnd('.','!'),StringComparison.Ordinal));

        internal static Dictionary<string,string> PrivateVisitVowHolders(ReignDbConnection c,string timeline,string subject,double day)
        {
            var holders=new Dictionary<string,string>(StringComparer.Ordinal);
            if (!WorldSimulationService.TableExists(c,"memory_restored_sources")) return holders;
            var player=WorldSimulationService.TableExists(c,"identity_roster") ? ReputationStore.PlayerLogIdentity(c) : null;
            string playerId=ReadString(player,"hero_id","");
            var rows=DialogueStore.ActivePrivateVisitPromises(c,MemorySourceTimelineSql("obligations"),
                TestDict("timeline",timeline,"subject",subject,"playerAlias",subject==playerId ? "player" : subject,"day",day));
            foreach (var row in rows)
            {
                string beneficiary=ReadString(row,"owed_to","");
                string observer=beneficiary=="player" ? playerId : beneficiary;
                if (observer.Length==0 || observer==subject || holders.ContainsKey(observer)) continue;
                var access=BuildKnowledgeAccessContext(observer,playerId,"",TestDict("timelineId",timeline,"worldDay",day));
                if (!KnowledgeRowVisibleToNpc("obligations",row,access,c)) continue;
                var data=TryParseJsonObject(ReadString(row,"payload_json","{}"));
                var evidence=ReadDictionary(data,"sourceEvidence");
                string speaker=ReadString(evidence,"speakerId","");
                string quote=ReadString(evidence,"quote","");
                if ((speaker!=subject && !(speaker=="player" && subject==playerId)) || !PrivateVisitPromise.IsMatch(quote.Trim())) continue;
                var audience=new List<KnowledgeAccessContext>{access};
                var anchor=ResolveCommitmentSourceTurn(c,evidence,audience);
                if (anchor==null || !BindsPrivateVisitVow(quote,CommitmentVisibleSourceText(anchor,access))) continue;
                bool accepted=ReadDictionaryList(data,"sourceEvidenceSpans").Any(span=>
                    ReadString(span,"status","")=="supported_span" && ReadString(span,"speakerId","")==beneficiary &&
                    AcceptedVisitVowResponse(c,span,audience));
                if (accepted) holders.Add(observer,ReadString(row,"obligation_id",""));
            }
            return holders;
        }

        private static bool AcceptedVisitVowResponse(ReignDbConnection c,Dictionary<string,object> span,List<KnowledgeAccessContext> audience)
        {
            string quote=ReadString(span,"quote","").Trim();
            if (!Regex.IsMatch(quote,@"^(?:I accept (?:your|that|this) (?:promise|pledge|vow|word)|I(?: will|['’]ll) hold you to (?:your word|that|it))[.!]?$",
                RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)) return false;
            var response=ResolveCommitmentSourceTurn(c,span,audience);
            if (response==null) return false;
            string spoken=Regex.Replace(CommitmentVisibleSourceText(response,audience[0]),@"\*[^*]*\*"," ");
            var sentences=Regex.Split(spoken,@"(?<=[.!?])\s+|[\r\n]+").Select(sentence=>sentence.Trim()).Where(sentence=>sentence.Length>0).ToList();
            return sentences.Any(sentence=>sentence.TrimEnd('.','!')==quote.TrimEnd('.','!')) && !sentences.Any(CommitmentConditionContinuation);
        }
    }
}
