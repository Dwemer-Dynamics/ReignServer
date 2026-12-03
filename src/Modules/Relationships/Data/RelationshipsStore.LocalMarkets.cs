using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class RelationshipsStore
    {
        // The caller supplies only observer/trader pairs requested by native settlement activity.
        // Missing pairs intentionally count as neutral. No profile creation or relationship writes.
        internal static List<Dictionary<string,object>> ReadLocalMarketOpinions(ReignDbConnection c, List<Dictionary<string,object>> pairs) =>
            ReignDatabase.QuerySql(c, @"WITH requested AS MATERIALIZED (
SELECT DISTINCT x.observer,x.trader,x.pair FROM jsonb_to_recordset(CAST($pairs AS jsonb)) AS x(observer text,trader text,pair text))
SELECT q.observer,q.trader,COALESCE(w.effective,CASE WHEN p.hero_a_id=q.observer THEN p.affinity_a_to_b
WHEN p.hero_b_id=q.observer THEN p.affinity_b_to_a END,0) AS opinion,COALESCE(p.state_revision,0) AS revision
FROM requested q LEFT JOIN relationship_pair_chemistry p ON p.pair_key=q.pair
LEFT JOIN witness_opinion_directions w ON w.observer_id=q.observer AND w.subject_id=q.trader;",
                new Dictionary<string,object> { ["pairs"] = Json.Serialize(pairs) });
    }
}
