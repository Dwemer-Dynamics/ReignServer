using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static Dictionary<string,object> CourtRevisionSource(ReignDbConnection c, Dictionary<string,object> p)
        {
            var rows = ReignDatabase.QuerySql(c,WitnessScope + @" SELECT i.incident_no,i.conduct,i.base_delta,i.evidence,i.policy_version,
i.source_key,i.source_kind,i.subject_id,i.second_subject,i.author_id,i.evidence AS original_evidence,i.summary AS original_summary,i.base_delta AS original_base,
(SELECT MAX(z.version) FROM witness_versions z JOIN visible v ON v.owner=z.timeline_id AND z.seq<=v.through_seq
 WHERE z.incident_no=i.incident_no) AS latest,
EXISTS(SELECT 1 FROM witness_versions z JOIN visible v ON v.owner=z.timeline_id AND z.seq<=v.through_seq
 WHERE z.incident_no=i.incident_no AND z.source_receipt=$receipt) AS repeated
FROM witness_incidents i JOIN visible v ON v.owner=i.timeline_id AND i.seq<=v.through_seq
WHERE i.source_kind='public_court_record' AND i.source_key=$sourceKey AND i.subject_id=$subject LIMIT 1;",p);
            ReadHistoricalNobleJudgments(c,rows);
            var source = rows.FirstOrDefault();
            if (ReadBool(source,"historical_noble_judgment",false)) source["base_delta"]=0;
            return source;
        }

        internal static Dictionary<(string Observer,string Subject),Dictionary<string,object>> EarliestWitnessJudgments(
            ReignDbConnection c,string timeline,long incident,IEnumerable<string> observers)
        {
            var p = new Dictionary<string,object> { ["timeline"]=timeline,["incident"]=incident,["observers"]=Json.Serialize(observers.Distinct().ToArray()) };
            return ReignDatabase.QuerySql(c,WitnessScope + @" SELECT DISTINCT ON (r.observer_id,r.subject_id) r.observer_id,r.subject_id,
r.version,r.desired,r.evidence_weight,r.stake,r.temperament FROM jsonb_array_elements_text(CAST($observers AS jsonb)) o(id)
JOIN witness_reactions r ON r.observer_id=o.id AND r.incident_no=$incident JOIN visible v ON v.owner=r.timeline_id AND r.seq<=v.through_seq
ORDER BY r.observer_id,r.subject_id,r.version,r.confirmation DESC,r.seq;",p).ToDictionary(r=>((string)r["observer_id"],(string)r["subject_id"]));
        }
    }
}
