using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Reign.Core.Contracts.Actions
{
    // Discovery only. A match can supply relevant names to the writer, never
    // select an actor, create a decision or sign an agreement.
    public static class ActionProposalCues
    {
        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex Quoted = new Regex(
            @"\*[^*]*(?:\*|$)|[""“][^""”]*(?:[""”]|$)|(?<!\w)['‘].*?['’](?!\w)|\x60[^\x60]*(?:\x60|$)", Options);
        private static readonly Regex Indirect = new Regex(
            @"\b(?:no|not|never|don['’]t|won['’]t|wouldn['’]t|can['’]t|cannot|already|yesterday|perhaps|maybe|might|suppose|imagine|pretend|hypothetically|if|unless|instead of|story|tale|once upon|used to|said|told|asked|quoted|joking|example|or|someone|somewhere|something)\b"
            + @"|\b(?:give|send|bring|hand over|offer)\s+(?:me\s+|you\s+)?(?:(?:it|that|them|this)(?:\s+to\s+(?:you|me))?$|(?:my|a|an|your)\s+(?:smile|nod|thanks|word|hand|advice|regards|apologies|greetings)\b)", Options);
        private static readonly Regex Request = new Regex(
            @"^(?:please[,\s]+)?(?:(?:would|will|can|could)\s+you\s+(?:please\s+)?|I\s+(?:want|need|ask|would like)\s+you\s+to\s+|I['’]d\s+like\s+you\s+to\s+|I(?:['’]ll|\s+will)?\s+|let(?:['’]s|\s+us)\s+)?"
            + @"(?:offer|propose|pay|give|hand over|lend|trade|sell|buy|transfer|return|join|ride with|travel with|stay with|renew|come with|serve|hire|recruit|release|free|summon|invite|bring|meet|send|escort|follow|take me|guide|show me|go to|travel to|move to|wait at|defend|guard|patrol|scout|relieve|support|endorse|sponsor|back|vote for|pledge|make peace|sign|marry|arrange|challenge|duel)\s+\S", Options);
        private static readonly Regex Resume = new Regex(
            @"^(?:put|make|send|write|draw up|offer|propose|name|give me|show me)\b.{0,90}\b(?:offer|terms|price|bargain|agreement|as agreed|we agreed|we discussed|in writing|official)\b"
            + @"|^as (?:we )?agreed[,\s]+(?:please\s+)?(?:offer|propose|join|ride|pay|give|send|bring|escort|sign)\b", Options);

        public static string UnquotedSpeech(string text) => Quoted.Replace(text ?? "", " ");

        public static string CurrentRequest(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 16000 || text.TrimStart().StartsWith("@", StringComparison.Ordinal))
                return "";
            string speech = UnquotedSpeech(text);
            if (Regex.IsMatch(speech, @"^\s*(?:imagine|suppose|pretend|hypothetically|what if|in (?:a|the|my) story|for example)\b", Options)) return "";
            foreach (string part in Regex.Split(speech, @"[.!?;\r\n]+"))
            {
                string clause = part.Trim();
                if (clause.Length == 0 || Indirect.IsMatch(clause)) continue;
                if (Request.IsMatch(clause) || Resume.IsMatch(clause)) return clause;
            }
            return "";
        }

        // Only exact native labels from the supplied index. Never resolve a
        // namesake by array order, or treat a partial label as a second target.
        public static IEnumerable<(string Kind, string Name, string Id)> NamedTargets(string request,
            IEnumerable<(string Kind, string Name, string Id)> candidates)
        {
            if (string.IsNullOrWhiteSpace(request)) yield break;
            var matches = candidates.Where(row => !string.IsNullOrWhiteSpace(row.Id)
                    && ActionPromptScope.MentionsName(request, row.Name))
                .GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Key.Length).ThenBy(group => group.Key, StringComparer.Ordinal)
                .ToList();
            int count = 0;
            foreach (var group in matches)
            {
                if (matches.Any(other => other.Key.Length > group.Key.Length
                    && ActionPromptScope.MentionsName(other.Key, group.Key))) continue;
                var identities = group.Select(row => (row.Kind, row.Id)).Distinct().Take(2).ToList();
                yield return identities.Count == 1 ? group.First() : ("ambiguous", group.Key, "");
                if (++count == 6) yield break;
            }
        }
    }
}
