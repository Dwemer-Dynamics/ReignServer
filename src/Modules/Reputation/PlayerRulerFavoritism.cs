using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationService
    {
        private const int CourtAttentionInterval = 6;

        internal static double CourtAttentionNeglect(double day, double? contact) =>
            !contact.HasValue ? 1 : .25 + .75 * Math.Clamp((day - contact.Value) / 14, 0, 1);

        internal static Dictionary<string, object> RecordPlayerRulerAttention(ReignDbConnection c, string campaign, string timeline,
            string ruler, string favorite, IReadOnlyList<(string Id, double Day)> exchanges)
        {
            if (exchanges.Count == 0 || ruler == favorite) return null;
            using var scope = WorldSimulationService.EnterWorldHistoryTimelineScope(campaign);
            if (WorldSimulationService.ActiveWorldHistoryTimeline(c) != timeline) return null;
            var rulerProfile = CourtConversationParticipant(c, ruler);
            if (!ReadBool(rulerProfile, "isPlayer", false) || !ReadBool(rulerProfile, "isRuler", false)
                || CourtConversationParticipant(c, favorite) == null) return null;
            var p = new Dictionary<string, object> { ["campaign"]=campaign, ["timeline"]=timeline, ["ruler"]=ruler,
                ["favorite"]=favorite, ["day"]=exchanges.Max(e => e.Day), ["exchanges"]=Json.Serialize(exchanges.Select(e => e.Id).ToList()) };
            string generation = CharactersService.NpcLivesGeneration(c);
            RelationshipsService.RelationshipFileSnapshot files = null;
            HashSet<string> captured = new(StringComparer.Ordinal);
            while (true)
            {
                using (PersistenceService.EnterCampaignWorkLock(RelationshipsService.CampaignRelationshipWriteLock(campaign)))
                using (var publication = new RelationshipsService.RelationshipStandingContext(c, campaign, timeline, files, deferPublication: true))
                using (var suppress = new ReignDatabase.SqlStatementRetrySuppression(c))
                using (var tx = c.BeginTransaction(System.Data.IsolationLevel.ReadCommitted))
                {
                    if (WorldSimulationService.ActiveWorldHistoryTimeline(c) != timeline || CharactersService.NpcLivesGeneration(c) != generation) return null;
                    p["seq"] = ReputationStore.NextWitnessSequence(c, p);
                    var (previous, seen) = ReputationStore.ReadAttentionProgress(c, p);
                    var fresh = exchanges.Where(e => !seen.Contains(e.Id)).DistinctBy(e => e.Id, StringComparer.Ordinal).ToList();
                    if (fresh.Count == 0) return null;
                    bool due = previous / CourtAttentionInterval != (previous + fresh.Count) / CourtAttentionInterval;
                    var candidates = due ? ReputationStore.ReadCourtAttentionNobles(c, p) : new();
                    if (!due || (files != null && candidates.All(r => captured.Contains((string)r["hero_id"]))))
                    {
                        long ordinal = previous;
                        int checks = 0, losses = 0;
                        foreach (var e in fresh)
                        {
                            p["ordinal"] = ++ordinal; p["exchange"] = e.Id; p["day"] = e.Day;
                            ReputationStore.SaveCourtAttentionExchange(c, p);
                            if (ordinal % CourtAttentionInterval != 0) continue;
                            // Each threshold uses the latest contact as of that exchange, including sessions spanning midnight.
                            var eligible = ReputationStore.ReadCourtAttentionNobles(c, p);
                            var rolls = RollPlayerCourtAttention(c, tx, files, campaign, timeline, ruler, favorite, e.Id, e.Day, eligible);
                            p["rolls"] = Json.Serialize(rolls);
                            ReputationStore.SaveCourtAttentionRolls(c, p);
                            checks += rolls.Count;
                            losses += rolls.Count(r => ReadInt(r,"actual",0) < 0);
                        }
                        tx.Commit();
                        if (losses > 0) RelationshipsService.InvalidateRelationshipPairStateCache(campaign);
                        return new() { ["source"]="player_ruler_attention", ["newExchanges"]=fresh.Count,
                            ["totalExchanges"]=ordinal, ["directionalRolls"]=checks, ["appliedLosses"]=losses };
                    }
                    captured = candidates.Select(r => (string)r["hero_id"]).Append(ruler).Append(favorite).ToHashSet(StringComparer.Ordinal);
                    // Disposal rolls back the provisional sequence and releases the campaign write lock before file reads.
                }
                files = RelationshipsService.RelationshipFileSnapshot.Capture(campaign, timeline, captured);
            }
        }

        private static List<Dictionary<string, object>> RollPlayerCourtAttention(ReignDbConnection c, ReignDbTransaction tx,
            RelationshipsService.RelationshipFileSnapshot files, string campaign, string timeline, string ruler, string favorite,
            string exchange, double day, List<Dictionary<string, object>> eligible)
        {
            var result = new List<Dictionary<string, object>>(eligible.Count * 2);
            var keys = eligible.SelectMany(r => new[] {ruler, favorite}.Select(target =>
                RelationshipsService.AmbientPairKey((string)r["hero_id"], target))).ToList();
            var prior = RelationshipsStore.ReadPromptAudiencePairs(c, keys).ToDictionary(r => (string)r["pair_key"], StringComparer.Ordinal);
            foreach (var noble in eligible)
            {
                string observer = (string)noble["hero_id"];
                var traits = files.Document(observer, "traits.json");
                double jealousy = RelationshipsService.RelationshipTraitPercent(traits, "jealousy") / 100d;
                double ambition = RelationshipsService.RelationshipTraitPercent(traits, "ambition") / 100d;
                double? contact = noble["last_contact"] is null or DBNull ? null : Convert.ToDouble(noble["last_contact"]);
                double neglect = CourtAttentionNeglect(day, contact);
                foreach (string target in new[] {ruler, favorite})
                {
                    double chance = (target == ruler ? .55 : .50 * ambition) * jealousy * neglect;
                    double draw = DeterministicSocialRoll(string.Join("|","court_attention.v1",campaign,timeline,ruler,favorite,exchange,observer,target));
                    int requested = draw < chance ? -1 : 0, actual = 0;
                    if (requested != 0)
                    {
                        string key = RelationshipsService.AmbientPairKey(observer,target);
                        prior.TryGetValue(key, out var row);
                        int before = ReadInt(row, ReadString(row,"hero_a_id","") == observer ? "affinity_a_to_b" : "affinity_b_to_a", 0);
                        RelationshipsService.ApplyAuthoritativeRelationshipDeltaInTransaction(c,tx,campaign,timeline,observer,target,
                            requested,day,"player_ruler_attention");
                        actual = before <= -100 ? 0 : -1;
                    }
                    result.Add(new() { ["observer"]=observer, ["target"]=target, ["jealousy"]=jealousy, ["ambition"]=ambition,
                        ["contact"]=contact, ["neglect"]=neglect, ["chance"]=chance, ["draw"]=draw, ["requested"]=requested, ["actual"]=actual });
                }
            }
            return result;
        }
    }
}
