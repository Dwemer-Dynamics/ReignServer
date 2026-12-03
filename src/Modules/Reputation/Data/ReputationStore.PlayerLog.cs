using System.Collections.Generic;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static void ApplyPlayerLogIndexes(ReignDbConnection c) =>
            ReignDatabase.ExecuteSql(c, @"CREATE INDEX IF NOT EXISTS ix_witness_log_subject ON witness_incidents(subject_id,incident_no DESC);
CREATE INDEX IF NOT EXISTS ix_witness_log_second ON witness_incidents(second_subject,incident_no DESC) WHERE second_subject<>'';
CREATE INDEX IF NOT EXISTS ix_witness_log_versions ON witness_versions(incident_no,version DESC);
ALTER TABLE witness_spymaster_discoveries ADD COLUMN IF NOT EXISTS reported_to TEXT NOT NULL DEFAULT '';
CREATE INDEX IF NOT EXISTS ix_witness_log_intelligence ON witness_spymaster_discoveries(reported_to,incident_no) WHERE reported_to<>'';");

        internal static Dictionary<string,object> PlayerLogIdentity(ReignDbConnection c) =>
            ReignDatabase.QuerySql(c, @"SELECT hero_id,kingdom_id,is_ruler FROM identity_roster
WHERE is_player=1 AND is_alive=1 AND hero_id<>'' LIMIT 2;") is { Count: 1 } rows ? rows[0] : null;

        // Only consider versions the player could identify. Selecting the globally newest
        // version first would reveal an undisclosed correction or embellishment.
        internal static List<Dictionary<string,object>> PlayerLogEntries(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c, WitnessScope + @"
SELECT i.incident_no,z.version,z.summary,z.reason,k.label,k.route,k.learned_day
FROM witness_incidents i JOIN visible vi ON vi.owner=i.timeline_id AND i.seq<=vi.through_seq
CROSS JOIN LATERAL (
 SELECT x.version,x.label,x.route,x.learned_day FROM (
   SELECT n.version,n.evidence AS label,n.route,n.world_time AS learned_day,2 AS priority
   FROM witness_knowledge n JOIN visible v ON v.owner=n.timeline_id AND n.seq<=v.through_seq
   WHERE n.incident_no=i.incident_no AND n.observer_id=$player
   UNION ALL
   SELECT 1,'own','firsthand',i.world_time,1
   WHERE i.author_id=$player AND i.evidence IN ('firsthand','authoritative')
     AND i.conduct<>'public_accusation' AND i.source_kind<>'fabrication'
   UNION ALL
   SELECT pv.version,'public_record','public_record',pv.world_time,3
   FROM witness_versions pv JOIN visible v ON v.owner=pv.timeline_id AND pv.seq<=v.through_seq
   WHERE pv.incident_no=i.incident_no AND i.source_kind='public_court_record' AND pv.evidence='authoritative'
     AND i.origin_realm=$realm AND $realm<>''
   UNION ALL
   SELECT d.version,'office','office',d.world_time,4
   FROM witness_spymaster_discoveries d JOIN visible v ON v.owner=d.timeline_id AND d.seq<=v.through_seq
   WHERE d.incident_no=i.incident_no AND d.reported_to=$player AND d.reported_to<>''
 ) x ORDER BY x.version DESC,x.priority,x.learned_day DESC LIMIT 1
) k
JOIN witness_versions z ON z.incident_no=i.incident_no AND z.version=k.version
JOIN visible vz ON vz.owner=z.timeline_id AND z.seq<=vz.through_seq
WHERE i.incident_no<$before AND (i.subject_id=$player OR (i.second_subject<>'' AND i.second_subject=$player))
  AND (CASE WHEN COALESCE(NULLIF(z.base_delta,0),i.base_delta)>0 THEN 'positive' ELSE 'negative' END)=$side
ORDER BY i.incident_no DESC LIMIT $limit;",p);
    }
}
