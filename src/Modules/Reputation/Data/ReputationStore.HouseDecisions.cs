using System.Collections.Generic;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        // Use the evidence each observer actually received, including their own
        // corrections. An unpublished revision cannot affect their choice.
        internal static List<Dictionary<string,object>> HouseDecisionAccounts(ReignDbConnection c,
            string timeline, double day, string observers, string selectedHouses) => ReignDatabase.QuerySql(c, WitnessScope + @",
requested AS (SELECT DISTINCT value AS id FROM jsonb_array_elements_text(CAST($observers AS jsonb))),
houses AS (SELECT DISTINCT h.observer,h.house FROM jsonb_to_recordset(CAST($houses AS jsonb)) AS h(observer text,house text)),
known AS (
 SELECT DISTINCT ON (k.observer_id,k.incident_no) k.observer_id,k.incident_no,k.version
 FROM requested q JOIN witness_knowledge k ON k.observer_id=q.id
 JOIN visible v ON v.owner=k.timeline_id AND v.through_seq>=k.seq
 JOIN witness_incidents i ON i.incident_no=k.incident_no AND i.policy_version=1
 WHERE k.world_time<=$day AND ($allHouses OR EXISTS (SELECT 1 FROM houses h WHERE h.observer=q.id
 AND h.house IN (i.origin_clan,i.second_origin_clan)))
 ORDER BY k.observer_id,k.incident_no,k.version DESC,k.confirmation DESC,k.seq DESC),
learned AS (
 SELECT DISTINCT ON (r.observer_id,r.incident_no,r.subject_id)
 r.observer_id,r.incident_no,r.subject_id,r.version,r.evidence_weight,r.stake,r.desired,
 i.subject_id AS first_subject,i.second_subject,
 CASE WHEN r.subject_id=i.subject_id THEN i.origin_clan ELSE i.second_origin_clan END AS house
 FROM known k JOIN witness_reactions r USING(observer_id,incident_no,version)
 JOIN visible v ON v.owner=r.timeline_id AND v.through_seq>=r.seq
 JOIN witness_incidents i ON i.incident_no=r.incident_no AND i.policy_version=1
 WHERE r.world_time<=$day
 ORDER BY r.observer_id,r.incident_no,r.subject_id,r.confirmation DESC,r.seq DESC)
SELECT l.observer_id,l.incident_no,l.house,l.first_subject,l.second_subject,l.evidence_weight,l.stake,z.base_delta
FROM learned l JOIN witness_versions z ON z.incident_no=l.incident_no AND z.version=l.version
JOIN visible v ON v.owner=z.timeline_id AND v.through_seq>=z.seq
WHERE l.house<>'' AND z.base_delta<=-18 AND l.evidence_weight>0 AND (z.reason<>'correction' OR l.desired<0)
AND ($allHouses OR EXISTS(SELECT 1 FROM houses h WHERE h.observer=l.observer_id AND h.house=l.house));",
                new() { ["timeline"]=timeline, ["day"]=day, ["observers"]=observers,
                    ["houses"]=selectedHouses ?? "[]", ["allHouses"]=selectedHouses==null });

        internal static List<Dictionary<string,object>> HouseDecisionAttitudes(ReignDbConnection c, double day, string observers,
            string possibleSubjects) => ReignDatabase.QuerySql(c,@"WITH requested AS (SELECT DISTINCT value AS id FROM jsonb_array_elements_text(CAST($observers AS jsonb))),
subjects AS (SELECT DISTINCT value AS id FROM jsonb_array_elements_text(CAST($subjects AS jsonb))),
directions AS (
 SELECT q.id AS observer,p.hero_b_id AS target,p.affinity_a_to_b AS affinity
 FROM requested q JOIN relationship_pair_chemistry p ON p.hero_a_id=q.id JOIN subjects s ON s.id=p.hero_b_id
 UNION ALL SELECT q.id,p.hero_a_id,p.affinity_b_to_a FROM requested q JOIN relationship_pair_chemistry p ON p.hero_b_id=q.id JOIN subjects s ON s.id=p.hero_a_id)
SELECT d.observer,d.target,COALESCE(w.effective,d.affinity) AS attitude FROM directions d
LEFT JOIN witness_opinion_directions w ON w.observer_id=d.observer AND w.subject_id=d.target AND w.last_news_day<=$day
UNION ALL SELECT q.id,w.subject_id,w.effective FROM requested q JOIN witness_opinion_directions w ON w.observer_id=q.id
JOIN subjects s ON s.id=w.subject_id WHERE w.last_news_day<=$day AND NOT EXISTS(SELECT 1 FROM relationship_pair_chemistry p WHERE p.pair_key=w.pair_key);",
                new() { ["observers"]=observers, ["subjects"]=possibleSubjects, ["day"]=day });

        internal static List<Dictionary<string,object>> SpecificDecisionAttitudes(ReignDbConnection c,double day,string requestedPairs) =>
            ReignDatabase.QuerySql(c,@"WITH requested AS (SELECT DISTINCT q.observer,q.subject,q.pair
 FROM jsonb_to_recordset(CAST($pairs AS jsonb)) AS q(observer text,subject text,pair text))
SELECT q.observer,q.subject AS target,COALESCE(w.effective,CASE WHEN p.hero_a_id=q.observer
 THEN p.affinity_a_to_b ELSE p.affinity_b_to_a END) AS attitude FROM requested q
LEFT JOIN relationship_pair_chemistry p ON p.pair_key=q.pair
LEFT JOIN witness_opinion_directions w ON w.observer_id=q.observer AND w.subject_id=q.subject AND w.last_news_day<=$day
WHERE p.pair_key IS NOT NULL OR w.observer_id IS NOT NULL;",new(){["pairs"]=requestedPairs,["day"]=day});
    }
}
