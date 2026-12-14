using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using static ReignServer.DialogueService;

namespace ReignServer
{
    internal static class CompactConversationMemory
    {
        // Source selection operates on eligible observer views, never on raw archive text.
        // In particular the common-audience and identity projections precede ranking.
        internal const string CompactContinuityGuidance =
            "Preserve the speaker's voice through choices, attitude and rhythm. Vary openings, gestures and metaphors. "
            + "Do not echo a recent catchphrase or proverb by habit. Keep private facts with their original audience. "
            + "A promise records the earlier intent. Check later dated accounts, refusals and corrections before proposing it again. "
            + "A reported in-story outcome can settle that story without proving an engine action. Sending, delivery, reading and reply are separate. "
            + "Missing evidence leaves each unknown. Do not turn silence, speculation or an absent person's presumed knowledge into a memory or a new obligation.";

        private static readonly Regex OutcomeLanguage = new(
            @"\b(?:instead|correct(?:ed|ion)?|withdrawn|cancelled|canceled|refused|declined|already|fulfilled|completed|settled|returned|delivered|sent|wrote|went out|received|answered|paid|repaid|no longer|not yet)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        // A preceding NPC callback may be the only rare lexical hit. Rejoin the
        // other side of its real exchange, even when neither line was a question.
        // No guessed adjacency, no cross-session joins and no wider audience.
        internal static List<Dictionary<string, object>> CompleteRecallExchanges(ReignDbConnection connection,
            List<Dictionary<string, object>> rows, DialogueService.KnowledgeAccessContext access,
            ILookup<(string, string), Dictionary<string, object>> exchanges = null)
        {
            var result = new List<Dictionary<string, object>>(rows);
            foreach (var group in rows.GroupBy(r => (Session: ReadString(r, "session_id", ""), Exchange: ReadString(r, "exchange_id", "")))
                .Where(g => g.Key.Session.Length > 0 && g.Key.Exchange.Length > 0 && g.Count() == 1))
            {
                var anchor = group.First();
                var linked = exchanges?.Contains(group.Key) == true ? exchanges[group.Key]
                    : ConversationRecallStore.ActiveExchange(connection, group.Key.Session, group.Key.Exchange);
                foreach (var other in linked)
                {
                    if (ReadString(other, "turn_id", "") == ReadString(anchor, "turn_id", "")) continue;
                    if (PrecisionTurnVisible(other, access.NpcId, access, connection)) result.Add(other);
                }
            }
            return result.DistinctBy(r => ReadString(r, "turn_id", "")).OrderBy(r => ReadLong(r, "turn_order", 0)).ToList();
        }

        // A scene cue often occurs just before the exchange containing the
        // answer. For the strongest explicit callbacks read one next exchange
        // in the same session. Stop at the first audience/time discontinuity.
        internal static void AppendRecallContinuation(ReignDbConnection connection, List<Dictionary<string, object>> rows,
            DialogueService.KnowledgeAccessContext access)
        {
            var last = rows.MaxBy(t => ReadLong(t, "turn_order", 0));
            if (last == null || ReadString(last, "role", "") != "npc") return;
            string session = ReadString(last, "session_id", "");
            long start = ReadLong(last, "turn_order", 0) + 1;
            var next = ConversationRecallStore.ActiveWindow(connection, session, start, start).FirstOrDefault();
            if (next == null) return;
            string id = ReadString(next, "exchange_id", "");
            if (id.Length == 0 || id == ReadString(last, "exchange_id", "")
                || ReadString(next, "role", "") != "player" || !PrecisionTurnVisible(next, access.NpcId, access, connection)) return;
            var continuation = ConversationRecallStore.ActiveExchange(connection, session, id);
            if (continuation.Count < 2 || !continuation.Any(t => ReadString(t, "role", "") == "npc")) return;
            foreach (var line in continuation)
                if (ReadLong(line, "turn_order", -1) != start++ || !PrecisionTurnVisible(line, access.NpcId, access, connection)) return;
            rows.AddRange(continuation);
        }

        internal static List<MemoryEvidence> SelectCompactHistory(List<MemoryEvidence> candidates, MemoryQueryPlan plan,
            Dictionary<string, object> diagnostics, bool useUnrankedHistory)
        {
            var visible = DistinctMemoryBundles(candidates, plan.SuppliedSources);
            // Keep all authoritative records and the original recent window.
            // The search pool is not itself a set of mandatory facts.
            bool OptionalHistory(MemoryEvidence e) => e.Kind is "recent_summary" or "native_confirmed"
                || e.Kind == "reported_exchange" && e.Score != 121 && (e.Score >= 80 || !e.Required);
            var pool = visible.Where(OptionalHistory).ToList();
            int chars = visible.Sum(e => e.Text.Length + 144);
            var audit = TestDict("policy", "observer_exchange_64k_v1", "eligibleRecords", visible.Count,
                "candidateCharactersWithEstimatedHeaders", chars, "rankedHistory", pool.Count, "compacted", false);
            diagnostics["historySelection"] = audit;
            if (pool.Count == 0 || pool.Count <= 16 && (chars <= 36000 || pool.Sum(e => e.Text.Length) <= 16000)
                || useUnrankedHistory) return visible;

            // Score distinct terms, once per bundle. A repeated word in a long
            // monologue cannot win by frequency. Give the current topic priority.
            var current = MemoryRecallTerms(plan.Query).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var terms = current.Concat(plan.Terms).Where(s => s.Length > 1)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(48).ToArray();
            var matches = pool.ToDictionary(e => e, e =>
            {
                string text = e.RankingText.Length > 0 ? e.RankingText : e.Text;
                var words = Regex.Matches(text, @"[\p{L}\p{N}]+").Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return terms.Where(words.Contains).ToArray();
            });
            // Each bundle contributes at most once per cue. Cache only inside
            // this observer projection, never across requests or restored saves.
            var frequencies = matches.Values.SelectMany(set => set).GroupBy(t => t)
                .ToDictionary(group => group.Key, group => group.Count());
            var weights = terms.ToDictionary(t => t, t => (current.Contains(t) ? 1.0 : 0.28)
                * Math.Log(1 + (double)(pool.Count + 1) / (1 + frequencies.GetValueOrDefault(t))));
            var scores = matches.ToDictionary(pair => pair.Key, pair => pair.Value.Sum(t => weights[t]));
            double Relevance(MemoryEvidence e) => scores[e];
            long Sequence(MemoryEvidence e) => e.SourceTurns.Select(t => ReadLong(t, "acceptedSequence", 0)).DefaultIfEmpty().Max();
            // A rare term from a previous topic must not outrank a direct match on the current question.
            bool CurrentMatch(MemoryEvidence e) => matches[e].Any(current.Contains);
            var ranked = pool.OrderByDescending(e => e.RecallAnswerAnchor != false)
                .ThenByDescending(CurrentMatch).ThenByDescending(Relevance)
                .ThenByDescending(e => e.Kind == "reported_exchange").ThenByDescending(e => e.Day)
                .ThenByDescending(Sequence).ThenByDescending(e => e.Score).ThenBy(e => e.SourceId, StringComparer.Ordinal).ToList();
            var chosen = new List<MemoryEvidence>();
            var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var originals = ranked.Where(e => e.Kind == "reported_exchange" && e.RecallAnswerAnchor != false && Relevance(e) > 0).ToList();
            var supporting = new HashSet<MemoryEvidence>();
            // Include the best direct source, then prefer a later correction or
            // outcome on the same topic. It is still speech, never a game receipt.
            var best = originals.FirstOrDefault();
            if (best != null)
            {
                chosen.Add(best);
                covered.UnionWith(matches[best]);
                var outcome = originals.Where(e => e != best && (e.Day > best.Day || e.Day == best.Day && Sequence(e) > Sequence(best))
                    && matches[e].Intersect(matches[best]).Any(current.Contains) && OutcomeLanguage.IsMatch(e.Text))
                    .OrderByDescending(e => e.Day).ThenByDescending(Sequence).FirstOrDefault();
                if (outcome != null) chosen.Add(outcome);
                foreach (var item in originals.Where(e => !chosen.Contains(e)))
                {
                    if (chosen.Count >= 4) break;
                    if (!matches[item].Any(t => current.Contains(t) && !covered.Contains(t))) continue;
                    covered.UnionWith(matches[item]);
                    chosen.Add(item);
                }
            }
            // A compound question may mention the subject only once while its
            // answer spans several widely separated episodes. Preserve up to two
            // distinct answer-bearing anchors per uncommon cue, including the
            // earliest mention. Repeated lookup attempts cannot crowd them out.
            var answers = originals.Where(e => e.RecallAnswerAnchor == true).ToList();
            var resolutions = new List<MemoryEvidence>();
            foreach (string term in terms.Where(t => current.Contains(t) && t.Length >= 4).OrderByDescending(t => weights[t]))
            {
                var linked = answers.Where(e => matches[e].Contains(term)).ToList();
                if (linked.Count == 0 || linked.Count > Math.Max(6, pool.Count / 3)) continue;
                // Keep the original terms together with the latest explicit
                // resolution, even when a repeated older claim has more keyword hits.
                var earliest = linked.OrderBy(e => e.Day).ThenBy(Sequence).First();
                var latestOutcome = linked.Where(e => e != earliest && OutcomeLanguage.IsMatch(e.Text))
                    .OrderByDescending(e => e.Day).ThenByDescending(Sequence).FirstOrDefault();
                if (latestOutcome != null) resolutions.Add(latestOutcome);
                foreach (var link in new[] { earliest, linked[0] })
                {
                    if (chosen.Count >= 8 && !chosen.Contains(link)) continue;
                    if (!chosen.Contains(link)) chosen.Add(link);
                    supporting.Add(link);
                }
            }
            // Resolutions fill spare slots only. Never displace an existing cue.
            foreach (var resolution in resolutions.Distinct())
            {
                if (chosen.Count >= 8 && !chosen.Contains(resolution)) continue;
                if (!chosen.Contains(resolution)) chosen.Add(resolution);
                supporting.Add(resolution);
            }
            // Keep a bounded set of candidates for semantic-only matches and
            // the existing optional local ranker. Only exact high-value evidence
            // is promoted above the ordinary whole-record budget.
            var retained = visible.Where(e => !OptionalHistory(e)).ToList();
            int rank = 0;
            // A probe can contain a useful reply. Prefer corrections to repeated
            // questions, but keep whole exchanges available as fallback evidence.
            var history = ranked.Where(e => e.Kind == "reported_exchange");
            if (answers.Any(CurrentMatch))
                history = history.OrderBy(e => e.RecallAnswerAnchor == false && !e.Required
                    && !e.RelationshipFoundation && !OutcomeLanguage.IsMatch(e.Text));
            foreach (var source in chosen.Concat(history.Take(12))
                .Concat(ranked.Where(e => e.RelationshipFoundation).Take(2))
                .Concat(ranked.Where(e => e.Kind == "native_confirmed" && Relevance(e) > 0).Take(4))
                .Concat(ranked.Where(e => e.Kind == "recent_summary").Take(2)).Distinct())
            {
                var item = CopyMemoryEvidence(source);
                item.Required = supporting.Contains(source) || source.RelationshipFoundation && source.Required
                    || chosen.Contains(source) && (plan.ExactWording || plan.Needs.Contains("commitment")
                        || matches[source].Count(current.Contains) >= 2);
                item.SelectionRank = ++rank;
                if (item.Kind == "recent_summary" && !item.Text.StartsWith(RecentSummaryPromptPolicy, StringComparison.Ordinal))
                    item.Text = RecentSummaryPromptPolicy + "\n" + item.Text;
                retained.Add(item);
            }
            audit["compacted"] = true;
            audit["retainedCandidates"] = retained.Count;
            audit["promotedExchanges"] = retained.Count(e => e.Required && e.SelectionRank.HasValue);
            audit["omittedBeforeAllocation"] = visible.Count - retained.Count;
            return retained;
        }
    }
}
