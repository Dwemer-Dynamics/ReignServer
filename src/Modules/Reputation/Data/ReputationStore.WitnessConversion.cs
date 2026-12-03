using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static bool HasAppliedWitnessCredit(ReignDbConnection c) =>
            WorldSimulationService.TableExists(c, "witness_opinion_credits") &&
            ReignDatabase.QuerySql(c, "SELECT 1 FROM witness_opinion_credits WHERE desired<>0 LIMIT 1;").Count > 0;

        internal static bool LegacyOutcomeWorkPending(ReignDbConnection c, string campaign, string timeline)
        {
            var p = new Dictionary<string,object> { ["campaign"] = campaign, ["timeline"] = timeline };
            // Some earlier saves never opened these optional social features.
            if (WorldSimulationService.TableExists(c,"social_subject_work_queue") &&
                ReignDatabase.QuerySql(c, @"SELECT 1 FROM social_subject_work_queue q WHERE campaign_id=$campaign AND timeline_id=$timeline
AND (status IN ('pending','processing') OR COALESCE((to_jsonb(q)->>'needs_finalize')::integer,0)<>0) LIMIT 1;",p).Count != 0) return true;
            if (WorldSimulationService.TableExists(c,"social_outcome_receipts") &&
                ReignDatabase.QuerySql(c, @"SELECT 1 FROM social_outcome_receipts WHERE campaign_id=$campaign AND timeline_id=$timeline
AND completed=0 LIMIT 1;",p).Count != 0) return true;
            return WorldSimulationService.TableExists(c,"reputation_reason_jobs") &&
                ReignDatabase.QuerySql(c, @"SELECT 1 FROM reputation_reason_jobs WHERE campaign_id=$campaign
AND status IN ('queued','pending','running','processing') LIMIT 1;",p).Count != 0;
        }

        internal static int RetireLegacyProjection(ReignDbConnection c, string campaign, string timeline, double day)
        {
            int changed = 0;
            string cursor = "";
            using var standing = new RelationshipsService.RelationshipStandingContext(c, campaign, timeline,
                RelationshipsService.RelationshipFileSnapshot.Refusing(campaign,timeline), deferPublication:true);
            while (true)
            {
                var rows = ReignDatabase.QuerySql(c, @"SELECT pair_key FROM relationship_pair_chemistry WHERE pair_key>$cursor
AND (social_modifier_a_to_b<>0 OR social_modifier_b_to_a<>0 OR effective_affinity_a_to_b<>affinity_a_to_b
 OR effective_affinity_b_to_a<>affinity_b_to_a) ORDER BY pair_key LIMIT 256;",
                    new() { ["cursor"]=cursor });
                if (rows.Count == 0) break;
                var keys = rows.Select(row => (string)row["pair_key"]).ToList();
                var pairs = RefreshWitnessMaterializedPairs(c, keys);
                RelationshipsService.RefreshEffectivePairProjectionsBulk(c, campaign, timeline, pairs, day, "witness_policy_cutover");
                changed += pairs.Count;
                cursor = keys[keys.Count - 1];
            }
            return changed;
        }
    }
}
