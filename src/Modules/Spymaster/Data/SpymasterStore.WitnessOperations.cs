using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class SpymasterStore
    {
        internal static void ApplyWitnessOperationSchema(ReignDbConnection connection) =>
            ReignDatabase.ExecuteSql(connection, @"CREATE TABLE IF NOT EXISTS witness_spy_orders (
timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, mission_id TEXT NOT NULL, office_id TEXT NOT NULL,
agent_id TEXT NOT NULL, target_id TEXT NOT NULL, operation TEXT NOT NULL, source_mission TEXT NOT NULL,
incident_no BIGINT, version INTEGER NOT NULL, wider BOOLEAN NOT NULL, terms_hash TEXT NOT NULL,
admitted_day DOUBLE PRECISION NOT NULL, due_day DOUBLE PRECISION NOT NULL,
PRIMARY KEY(timeline_id,mission_id));
CREATE INDEX IF NOT EXISTS ix_witness_spy_order ON witness_spy_orders(mission_id,timeline_id);
CREATE INDEX IF NOT EXISTS ix_witness_spy_competing ON witness_spy_orders(incident_no,version,operation,office_id);
CREATE TABLE IF NOT EXISTS witness_spy_dispatches(timeline_id TEXT NOT NULL,seq BIGINT NOT NULL,mission_id TEXT NOT NULL,
 PRIMARY KEY(timeline_id,mission_id));
CREATE TABLE IF NOT EXISTS witness_spy_outcomes(timeline_id TEXT NOT NULL, seq BIGINT NOT NULL,
mission_id TEXT NOT NULL, outcome_hash TEXT NOT NULL, world_time DOUBLE PRECISION NOT NULL, response_json TEXT NOT NULL,
PRIMARY KEY(timeline_id,mission_id));
CREATE INDEX IF NOT EXISTS ix_witness_spy_result ON witness_spy_outcomes(mission_id,timeline_id);
CREATE INDEX IF NOT EXISTS ix_witness_spy_orders_time ON witness_spy_orders(timeline_id,admitted_day,seq);
CREATE INDEX IF NOT EXISTS ix_witness_spy_outcomes_time ON witness_spy_outcomes(timeline_id,world_time,seq);
CREATE INDEX IF NOT EXISTS ix_witness_spy_discovery_time ON witness_spymaster_discoveries(timeline_id,world_time,seq);
ALTER TABLE witness_spymaster_discoveries ADD COLUMN IF NOT EXISTS contact_evidence TEXT NOT NULL DEFAULT '';
ALTER TABLE witness_delivery_intents ADD COLUMN IF NOT EXISTS operation_day DOUBLE PRECISION;");

        internal static void ApplyFundedOfficeSchema(ReignDbConnection c) =>
            ReignDatabase.ExecuteSql(c,@"ALTER TABLE witness_incidents ADD COLUMN IF NOT EXISTS second_origin_clan TEXT NOT NULL DEFAULT '';
ALTER TABLE witness_spy_dispatches ADD COLUMN IF NOT EXISTS funded_day DOUBLE PRECISION;
CREATE INDEX IF NOT EXISTS ix_witness_spy_dispatch_time ON witness_spy_dispatches(timeline_id,funded_day,seq);");

        internal static string WitnessOffice(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,@"SELECT r.kingdom_id FROM court_office_history o JOIN identity_roster r
ON r.is_player=1 AND r.is_ruler=1 AND r.is_alive=1 AND r.kingdom_id<>'' JOIN identity_roster spy
ON spy.hero_id=o.hero_id AND spy.is_alive=1 AND spy.is_adult=1
WHERE o.campaign_id=$campaign AND o.timeline_id=$timeline AND o.office='spymaster' AND o.status='active'
AND o.hero_id=$agent AND o.assigned_day<=$day ORDER BY o.assigned_day DESC LIMIT 1;",p)
                .FirstOrDefault()?["kingdom_id"] as string ?? "";

        internal static Dictionary<string,object> WitnessOrder(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope + @"SELECT o.* FROM witness_spy_orders o JOIN visible v
ON v.owner=o.timeline_id AND o.seq<=v.through_seq WHERE o.mission_id=$mission LIMIT 1;",p).FirstOrDefault();

        internal static Dictionary<string,object> WitnessOfficeCounts(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope+@"SELECT
 (SELECT COUNT(*) FROM witness_spy_orders o JOIN visible v ON o.timeline_id=v.owner AND o.seq<=v.through_seq WHERE o.admitted_day BETWEEN $from AND $to) AS orders,
 (SELECT COUNT(*) FROM witness_spy_dispatches d JOIN visible v ON d.timeline_id=v.owner AND d.seq<=v.through_seq WHERE d.funded_day BETWEEN $from AND $to) AS funded,
 (SELECT COUNT(*) FROM witness_spy_outcomes r JOIN visible v ON r.timeline_id=v.owner AND r.seq<=v.through_seq WHERE r.world_time BETWEEN $from AND $to) AS resolved,
 (SELECT COUNT(*) FROM witness_spymaster_discoveries d JOIN visible v ON d.timeline_id=v.owner AND d.seq<=v.through_seq WHERE d.world_time BETWEEN $from AND $to) AS discoveries;",p).Single();

        internal static List<Dictionary<string,object>> WitnessOfficeActivity(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope+@", events AS (
SELECT 'issued' AS status,o.mission_id,o.office_id,o.target_id,o.agent_id,o.incident_no,o.version,o.operation,o.admitted_day AS world_day,'' AS summary
FROM witness_spy_orders o JOIN visible v ON v.owner=o.timeline_id AND o.seq<=v.through_seq WHERE o.admitted_day BETWEEN $from AND $to
UNION ALL SELECT 'funded',o.mission_id,o.office_id,o.target_id,o.agent_id,o.incident_no,o.version,o.operation,d.funded_day,''
FROM witness_spy_dispatches d JOIN visible v ON v.owner=d.timeline_id AND d.seq<=v.through_seq
JOIN witness_spy_orders o ON o.mission_id=d.mission_id JOIN visible s ON s.owner=o.timeline_id AND o.seq<=s.through_seq
WHERE d.funded_day BETWEEN $from AND $to
UNION ALL SELECT 'resolved',o.mission_id,o.office_id,o.target_id,o.agent_id,
COALESCE(CAST(r.response_json::jsonb->>'number' AS bigint),o.incident_no),COALESCE(CAST(r.response_json::jsonb->>'version' AS integer),o.version),
o.operation,r.world_time,r.response_json::jsonb->>'summary'
FROM witness_spy_outcomes r JOIN visible v ON v.owner=r.timeline_id AND r.seq<=v.through_seq JOIN witness_spy_orders o ON o.mission_id=r.mission_id
JOIN visible s ON s.owner=o.timeline_id AND o.seq<=s.through_seq WHERE r.world_time BETWEEN $from AND $to
UNION ALL SELECT 'discovered',d.mission_id,d.office_id,i.subject_id,d.contact_id,d.incident_no,d.version,'person_rumors',d.world_time,z.summary
FROM witness_spymaster_discoveries d JOIN visible v ON v.owner=d.timeline_id AND d.seq<=v.through_seq JOIN witness_incidents i USING(incident_no)
JOIN witness_versions z ON z.incident_no=d.incident_no AND z.version=d.version JOIN visible s ON s.owner=z.timeline_id AND z.seq<=s.through_seq
WHERE d.world_time BETWEEN $from AND $to)
SELECT * FROM events WHERE ($observer='' OR agent_id=$observer OR target_id=$observer) AND ($result='' OR status=$result)
AND ($incident=0 OR incident_no=$incident) ORDER BY world_day DESC,mission_id,status,incident_no LIMIT $limit OFFSET $offset;",p);

        internal static Dictionary<string,object> WitnessOutcome(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope + @"SELECT o.* FROM witness_spy_outcomes o JOIN visible v
ON v.owner=o.timeline_id AND o.seq<=v.through_seq WHERE o.mission_id=$mission LIMIT 1;",p).FirstOrDefault();

        internal static bool WitnessOrderPending(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope+@"SELECT 1 FROM witness_spy_orders o
JOIN visible v ON v.owner=o.timeline_id AND o.seq<=v.through_seq WHERE o.mission_id<>$mission AND o.incident_no=$incident
 AND o.version=$version AND o.operation=$type AND o.office_id=$office
 AND ($type='embellish_known_rumor' OR o.wider=$wider)
 AND (o.admitted_day+.25>=$time OR (o.due_day+1>=$time AND EXISTS(SELECT 1 FROM witness_spy_dispatches d
 JOIN visible s ON s.owner=d.timeline_id AND d.seq<=s.through_seq WHERE d.mission_id=o.mission_id)))
 AND NOT EXISTS(SELECT 1 FROM witness_spy_outcomes r JOIN visible t ON t.owner=r.timeline_id AND r.seq<=t.through_seq
 WHERE r.mission_id=o.mission_id) LIMIT 1;",p).Count>0;

        internal static bool WitnessDispatched(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope+@"SELECT 1 FROM witness_spy_dispatches d JOIN visible v
 ON v.owner=d.timeline_id AND d.seq<=v.through_seq WHERE d.mission_id=$mission LIMIT 1;",p).Count>0;

        internal static void ConfirmWitnessDispatch(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,ReputationStore.WitnessScope+@"INSERT INTO witness_spy_dispatches(timeline_id,seq,mission_id,funded_day)
 SELECT $timeline,$seq,$mission,$day WHERE NOT EXISTS(SELECT 1 FROM witness_spy_dispatches d JOIN visible v
 ON v.owner=d.timeline_id AND d.seq<=v.through_seq WHERE d.mission_id=$mission) ON CONFLICT DO NOTHING;",p);

        internal static void SaveWitnessOrder(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"INSERT INTO witness_spy_orders(timeline_id,seq,mission_id,office_id,agent_id,target_id,
operation,source_mission,incident_no,version,wider,terms_hash,admitted_day,due_day)
VALUES($timeline,$seq,$mission,$office,$agent,$target,$type,$source,NULLIF($incident,0),$version,$wider,$terms,$day,$due);",p);

        internal static void SaveWitnessOutcome(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"INSERT INTO witness_spy_outcomes(timeline_id,seq,mission_id,outcome_hash,world_time,response_json)
VALUES($timeline,$seq,$mission,$resultHash,$time,$response);",p);

        // Restrict sources before selecting a story: a silent witness, the target's own
        // knowledge and intelligence available only to the player cannot grant a lead.
        internal static List<Dictionary<string,object>> DiscoverWitnessReports(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope + @", subjects AS (
 SELECT incident_no FROM witness_incidents i JOIN visible v ON v.owner=i.timeline_id AND i.seq<=v.through_seq
 WHERE (i.subject_id=$target OR i.second_subject=$target) AND i.policy_version=1 AND i.world_time<=$time),
leads AS (SELECT k.*,CASE WHEN k.evidence IN ('firsthand','authoritative') THEN 8 WHEN k.evidence='corroborated' THEN 4 ELSE 0 END AS quality
 FROM subjects s JOIN witness_knowledge k USING(incident_no) JOIN visible v ON v.owner=k.timeline_id AND k.seq<=v.through_seq
 JOIN identity_roster n ON n.hero_id=k.observer_id JOIN identity_roster spy ON spy.hero_id=$agent
 WHERE k.protective_silence=0 AND k.world_time<=$time AND n.is_alive=1 AND n.is_adult=1 AND n.is_player=0 AND n.hero_id<>$target
 AND (n.hero_id=$agent OR (n.clan_id<>'' AND n.clan_id=spy.clan_id) OR EXISTS(SELECT 1 FROM acquaintances a
 WHERE a.observer_id=$agent AND a.subject_id=n.hero_id AND a.identity_state IN ('claimed','verified'))
 OR EXISTS(SELECT 1 FROM relationship_pair_chemistry r WHERE
 (r.hero_a_id=$agent AND r.hero_b_id=n.hero_id AND r.affinity_a_to_b>=30) OR
 (r.hero_b_id=$agent AND r.hero_a_id=n.hero_id AND r.affinity_b_to_a>=30)))),
sources AS (
 SELECT incident_no,version,observer_id,evidence,quality,world_time FROM leads
 UNION ALL SELECT i.incident_no,z.version,'court_record',z.evidence,8,z.world_time FROM subjects s JOIN witness_incidents i USING(incident_no)
 JOIN witness_versions z USING(incident_no) JOIN visible v ON v.owner=z.timeline_id AND z.seq<=v.through_seq
 WHERE i.source_kind='public_court_record' AND i.origin_realm=$realm AND z.evidence='authoritative' AND z.world_time<=$time),
chosen AS (SELECT DISTINCT ON (incident_no) * FROM sources ORDER BY incident_no,version DESC,quality DESC,world_time,observer_id)
INSERT INTO witness_spymaster_discoveries(timeline_id,seq,office_id,mission_id,incident_no,version,contact_id,source_receipt,world_time,contact_evidence,reported_to)
SELECT $timeline,$seq,$office,$mission,n.incident_no,n.version,n.observer_id,z.source_receipt,$time,n.evidence,
 (SELECT hero_id FROM identity_roster WHERE is_player=1 AND is_ruler=1 AND is_alive=1 AND kingdom_id=$realm)
FROM chosen n JOIN witness_versions z ON z.incident_no=n.incident_no AND z.version=n.version
JOIN visible v ON v.owner=z.timeline_id AND z.seq<=v.through_seq
ORDER BY n.world_time DESC,n.incident_no LIMIT 12
RETURNING incident_no,version;",p);

        // List only versions learned by this office. No replacement version or later
        // correction is disclosed by the operation picker without an investigation.
        internal static List<Dictionary<string,object>> WitnessIntelligence(ReignDbConnection c, Dictionary<string,object> p, bool currentOnly)
        {
            var parameters = new Dictionary<string,object>(p);
            List<Dictionary<string,object>> ReadPage(int skip)
            {
                parameters["skip"]=skip;
                return ReignDatabase.QuerySql(c,ReputationStore.WitnessScope + @", owned AS (
 SELECT DISTINCT ON (d.incident_no,d.version) d.* FROM witness_spymaster_discoveries d JOIN visible v
 ON v.owner=d.timeline_id AND d.seq<=v.through_seq JOIN witness_incidents i USING(incident_no)
 WHERE d.office_id=$office AND (i.subject_id=$target OR i.second_subject=$target) AND d.world_time<=$time
 AND ($source='' OR d.mission_id=$source) AND ($incident=0 OR d.incident_no=$incident)
 ORDER BY d.incident_no,d.version,d.world_time,d.mission_id)
SELECT d.incident_no,d.version,d.mission_id,d.world_time,z.summary,z.base_delta,z.reason,z.evidence,
 d.contact_id,d.contact_evidence,i.origin_realm,i.origin_clan,i.subject_id,i.second_subject,i.conduct,
 i.source_kind,i.source_key,i.author_id,i.evidence AS original_evidence,i.base_delta AS original_base,i.summary AS original_summary,
 COALESCE((SELECT MAX(CASE e.audience WHEN 'friends' THEN 0 WHEN 'clan' THEN 1 WHEN 'kingdom' THEN 2 WHEN 'allies' THEN 3 WHEN 'further' THEN 4 ELSE 0 END)
 FROM witness_delivery_intents e JOIN visible q ON q.owner=e.timeline_id AND e.seq<=q.through_seq WHERE e.incident_no=d.incident_no),0) AS reach,
 EXISTS(SELECT 1 FROM witness_versions prior JOIN visible q ON q.owner=prior.timeline_id AND prior.seq<=q.through_seq
 WHERE prior.incident_no=d.incident_no AND prior.reason='embellished') AS embellished
FROM owned d JOIN witness_incidents i USING(incident_no) JOIN witness_versions z ON z.incident_no=d.incident_no AND z.version=d.version
JOIN visible v ON v.owner=z.timeline_id AND z.seq<=v.through_seq " + (currentOnly ? @"
WHERE z.base_delta<0 AND z.reason NOT IN ('correction','disproved','retracted','mitigated') AND z.evidence<>'disproved'
AND ($mitigation OR (i.source_kind<>'fabrication' AND z.evidence<>'fabricated')) AND NOT EXISTS(SELECT 1 FROM witness_versions newer JOIN visible q ON q.owner=newer.timeline_id AND newer.seq<=q.through_seq
 WHERE newer.incident_no=d.incident_no AND newer.version>d.version)" : "") +
                " ORDER BY d.world_time DESC,d.incident_no DESC,d.version DESC LIMIT 48 OFFSET $skip;",parameters);
            }
            var result = new List<Dictionary<string,object>>();
            for (int skip=0; result.Count<48; skip+=48)
            {
                var page = ReadPage(skip);
                ReputationStore.ReadHistoricalNobleJudgments(c,page);
                result.AddRange(page.Where(row => !currentOnly || !ReadBool(row,"historical_noble_judgment",false)).Take(48-result.Count));
                if (page.Count<48) break;
            }
            return result;
        }
    }
}
