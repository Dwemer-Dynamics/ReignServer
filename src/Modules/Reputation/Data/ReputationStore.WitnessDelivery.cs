using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static void ApplyOrdinaryWitnessNewsSchema(ReignDbConnection c) =>
            ReignDatabase.ExecuteSql(c, @"ALTER TABLE witness_incidents ADD COLUMN IF NOT EXISTS addressee_id TEXT NOT NULL DEFAULT '';
ALTER TABLE witness_delivery_intents ADD COLUMN IF NOT EXISTS group_scope TEXT NOT NULL DEFAULT '';
CREATE TABLE IF NOT EXISTS witness_group_origins(
 incident_no BIGINT PRIMARY KEY REFERENCES witness_incidents(incident_no),
 timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, world_time DOUBLE PRECISION NOT NULL,
 kind TEXT NOT NULL, event_key TEXT NOT NULL, payload_json TEXT NOT NULL, seed BOOLEAN NOT NULL);
CREATE INDEX IF NOT EXISTS ix_witness_group_ready ON witness_group_origins(world_time,incident_no) WHERE seed;
CREATE TABLE IF NOT EXISTS witness_group_dispatches(
 timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, incident_no BIGINT NOT NULL REFERENCES witness_group_origins(incident_no),
 world_time DOUBLE PRECISION NOT NULL, routes_json TEXT NOT NULL, PRIMARY KEY(timeline_id,incident_no));
CREATE INDEX IF NOT EXISTS ix_witness_group_dispatch_incident ON witness_group_dispatches(incident_no);");

        internal static void StoreWitnessOrigin(ReignDbConnection c, Dictionary<string, object> p,
            ReputationService.WitnessNewsOrigin origin, string addressee)
        {
            p["addressee"] = addressee;
            if (addressee.Length > 0)
                ReignDatabase.ExecuteSql(c, "UPDATE witness_incidents SET addressee_id=$addressee WHERE incident_no=$incident;", p);
            if (origin == null) return;
            p["groupKind"] = origin.Kind; p["groupEvent"] = origin.Event;
            p["groupPayload"] = Json.Serialize(new
            {
                kind = origin.Kind, eventKey = origin.Event, settlement = origin.Settlement, realm = origin.Realm,
                clan = origin.Clan, realms = origin.Realms, x = origin.X, y = origin.Y, own = origin.Own,
                opposition = origin.Opposition, odds = origin.Odds, seed = origin.Seed,
                officeReport = origin.OfficeReport == null ? null : new
                {
                    governor = origin.OfficeReport.Governor, leader = origin.OfficeReport.ClanLeader,
                    repeatKey = origin.OfficeReport.RepeatKey,
                    due = ReputationService.OfficeNewsDue(origin, Convert.ToDouble(p["time"]))
                }
            });
            p["groupSeed"] = origin.Seed;
            ReignDatabase.ExecuteSql(c, @"INSERT INTO witness_group_origins(incident_no,timeline_id,seq,world_time,kind,event_key,payload_json,seed)
VALUES($incident,$timeline,$seq,$time,$groupKind,$groupEvent,$groupPayload,$groupSeed);", p);
        }

        private const string PendingWitnessGroups = @", pending_group AS (
 SELECT o.* FROM witness_group_origins o JOIN visible v ON v.owner=o.timeline_id AND v.through_seq>=o.seq
 WHERE o.seed AND o.kind<>'local_security' AND o.world_time>=$time-30 AND NOT EXISTS(
 SELECT 1 FROM witness_group_dispatches d JOIN visible dv ON dv.owner=d.timeline_id AND dv.through_seq>=d.seq
 WHERE d.incident_no=o.incident_no)) ";

        internal static List<Dictionary<string, object>> DueWitnessGroups(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.QuerySql(c, WitnessScope + PendingWitnessGroups + @"SELECT o.*,i.subject_id,i.second_subject,
i.policy_version,i.origin_realm,i.origin_clan,i.addressee_id,i.base_delta,i.seriousness
FROM pending_group o JOIN witness_incidents i USING(incident_no)
WHERE o.world_time+1.0/24<=$time ORDER BY o.world_time,o.event_key,o.incident_no LIMIT 8;", p);

        internal static void CompleteWitnessGroup(ReignDbConnection c, Dictionary<string, object> p, object routes)
        {
            p["groupRoutes"] = Json.Serialize(routes);
            ReignDatabase.ExecuteSql(c, @"INSERT INTO witness_group_dispatches(timeline_id,seq,incident_no,world_time,routes_json)
VALUES($timeline,$seq,$incident,$time,$groupRoutes) ON CONFLICT DO NOTHING;", p);
        }

        internal static Dictionary<string, object> ReadWitnessGroupFirstRecipient(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.QuerySql(c, WitnessScope + @"SELECT d.recipient_id,d.due_time,d.recipient_realm FROM witness_delivery_intents d
JOIN witness_group_origins o USING(incident_no) JOIN visible v ON v.owner=d.timeline_id AND v.through_seq>=d.seq
WHERE o.kind=$groupKind AND o.event_key=$groupEvent AND d.audience=$groupRoute AND d.group_scope=$groupScope
AND d.sender_id='' ORDER BY d.intent_id LIMIT 1;", p).FirstOrDefault();

        internal static HashSet<string> WitnessGroupKnownPeople(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.QuerySql(c, WitnessScope + @"SELECT k.observer_id AS id FROM witness_knowledge k
JOIN visible v ON v.owner=k.timeline_id AND v.through_seq>=k.seq WHERE k.incident_no=$incident
UNION SELECT d.recipient_id AS id FROM witness_delivery_intents d
JOIN visible v ON v.owner=d.timeline_id AND v.through_seq>=d.seq WHERE d.incident_no=$incident AND d.version=1;", p)
                .Select(row => (string)row["id"]).ToHashSet(StringComparer.Ordinal);

        internal static void ApplyWitnessArrivalSchema(ReignDbConnection c) =>
            ReignDatabase.ExecuteSql(c, @"ALTER TABLE witness_incidents ADD COLUMN IF NOT EXISTS origin_realm TEXT NOT NULL DEFAULT '';
ALTER TABLE witness_incidents ADD COLUMN IF NOT EXISTS origin_clan TEXT NOT NULL DEFAULT '';
ALTER TABLE witness_incidents ADD COLUMN IF NOT EXISTS second_origin_clan TEXT NOT NULL DEFAULT '';
ALTER TABLE witness_delivery_intents ADD COLUMN IF NOT EXISTS scheduled_at DOUBLE PRECISION;
ALTER TABLE witness_delivery_intents ADD COLUMN IF NOT EXISTS recipient_realm TEXT NOT NULL DEFAULT '';
CREATE INDEX IF NOT EXISTS ix_witness_intent_reach ON witness_delivery_intents(incident_no,audience,recipient_realm);
CREATE INDEX IF NOT EXISTS ix_witness_result_intent ON witness_delivery_results(intent_id,timeline_id);
CREATE TABLE IF NOT EXISTS witness_delivery_deferrals(timeline_id TEXT NOT NULL,seq BIGINT NOT NULL,intent_id BIGINT NOT NULL
 REFERENCES witness_delivery_intents(intent_id),observed_time DOUBLE PRECISION NOT NULL,retry_time DOUBLE PRECISION NOT NULL,
 PRIMARY KEY(timeline_id,intent_id,seq));
CREATE INDEX IF NOT EXISTS ix_witness_deferral_intent ON witness_delivery_deferrals(intent_id,timeline_id,seq DESC);
CREATE TABLE IF NOT EXISTS witness_arrival_queue(timeline_id TEXT NOT NULL,intent_id BIGINT NOT NULL REFERENCES witness_delivery_intents(intent_id),
 ready_time DOUBLE PRECISION NOT NULL,PRIMARY KEY(timeline_id,intent_id));
CREATE INDEX IF NOT EXISTS ix_witness_arrival_queue_due ON witness_arrival_queue(timeline_id,ready_time,intent_id);
INSERT INTO witness_arrival_queue(timeline_id,intent_id,ready_time)
SELECT d.timeline_id,d.intent_id,d.due_time FROM witness_delivery_intents d
WHERE NOT EXISTS(SELECT 1 FROM witness_delivery_results r WHERE r.timeline_id=d.timeline_id AND r.intent_id=d.intent_id)
ON CONFLICT DO NOTHING;");

        internal static void InheritWitnessQueue(ReignDbConnection c,ReignDbTransaction tx,string parent,string child) =>
            ReignDatabase.ExecuteSql(c,@"INSERT INTO witness_arrival_queue(timeline_id,intent_id,ready_time,confirming_witness)
SELECT $child,intent_id,ready_time,confirming_witness FROM witness_arrival_queue WHERE timeline_id=$parent ON CONFLICT DO NOTHING;",
                new() { ["parent"]=parent, ["child"]=child },tx);

        internal static void StampWitnessLocation(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"UPDATE witness_incidents SET origin_realm=$realm,origin_clan=$clan,
second_origin_clan=$secondClan,policy_version=$policy
WHERE incident_no=$incident AND timeline_id=$timeline AND seq=$seq;",p);

        internal static double? NextWitnessArrival(ReignDbConnection c, string timeline, double day = 0)
        {
            var row = ReignDatabase.QuerySql(c, WitnessScope + PendingWitnessGroups + @"SELECT LEAST(
(SELECT ready_time FROM witness_arrival_queue WHERE timeline_id=$timeline ORDER BY ready_time,intent_id LIMIT 1),
(SELECT MIN(world_time)+1.0/24 FROM pending_group)) AS ready_time;",
                new() {["timeline"]=timeline, ["time"]=day}).FirstOrDefault();
            return row == null || row["ready_time"] == null || row["ready_time"] == DBNull.Value ? null : Convert.ToDouble(row["ready_time"]);
        }

        internal static List<Dictionary<string,object>> DueWitnessArrivals(ReignDbConnection c, Dictionary<string,object> p)
        {
            var rows = ReignDatabase.QuerySql(c,WitnessScope + @"SELECT d.intent_id,d.incident_no,d.version,d.sender_id,
d.recipient_id,d.audience,q.ready_time,q.confirming_witness,i.subject_id,i.second_subject,i.conduct,i.author_id,i.origin_realm,i.origin_clan,i.policy_version,
COALESCE(d.operation_day,i.world_time) AS origin_time,d.operation_day,i.seriousness,i.base_delta AS original_base,i.summary AS original_summary,i.evidence AS original_evidence,
z.base_delta,z.evidence,z.reason,z.summary,i.source_kind,i.source_key,i.addressee_id,o.payload_json AS group_payload,
(pledge.observer_id IS NOT NULL) AS personal_visit_obligation
FROM (SELECT * FROM witness_arrival_queue WHERE timeline_id=$timeline AND ready_time<=$time ORDER BY ready_time,intent_id LIMIT 24) q
JOIN witness_delivery_intents d USING(intent_id)
LEFT JOIN witness_visit_obligations pledge ON pledge.incident_no=d.incident_no AND pledge.observer_id=d.recipient_id
JOIN witness_incidents i ON i.incident_no=d.incident_no JOIN witness_versions z
 ON z.incident_no=d.incident_no AND z.version=d.version JOIN visible v ON v.owner=z.timeline_id AND z.seq<=v.through_seq
LEFT JOIN witness_group_origins o ON o.incident_no=i.incident_no
ORDER BY q.ready_time,d.intent_id;",p);
            ReadHistoricalNobleJudgments(c,rows);
            foreach (var row in rows.Where(r => ReadBool(r,"historical_noble_judgment",false)))
            {
                // A queued letter may still carry the ruling. Receiving it supplies no evidence of an offense.
                row["conduct"]="public_accusation"; row["base_delta"]=0; row["original_base"]=0; row["seriousness"]=0d;
            }
            return rows;
        }

        internal static bool HasRecentCommercialReaction(ReignDbConnection c, Dictionary<string, object> p, string repeatKey, double transactionDay) =>
            ReignDatabase.QuerySql(c, WitnessScope + @"SELECT 1 FROM witness_reactions r
JOIN visible v ON v.owner=r.timeline_id AND v.through_seq>=r.seq
JOIN witness_group_origins o ON o.incident_no=r.incident_no
WHERE r.observer_id=$recipient AND r.subject_id=$subject AND r.version=1 AND NOT r.confirmation
AND r.desired<>0 AND r.incident_no<>$incident AND o.world_time>$transactionDay-7 AND o.world_time<$transactionDay+7
AND COALESCE(CAST(o.payload_json AS jsonb)#>>'{officeReport,repeatKey}',
             CAST(o.payload_json AS jsonb)#>>'{commercial,repeatKey}')=$repeatKey LIMIT 1;",
                new Dictionary<string, object>(p) { ["repeatKey"] = repeatKey, ["transactionDay"] = transactionDay }).Count != 0;

        internal static int HighestKnownWitnessVersion(ReignDbConnection c, Dictionary<string,object> p) =>
            Convert.ToInt32(ReignDatabase.QuerySql(c,WitnessScope + @"SELECT COALESCE(MAX(k.version),0) AS version FROM witness_knowledge k
JOIN visible v ON v.owner=k.timeline_id AND k.seq<=v.through_seq WHERE k.incident_no=$incident AND k.observer_id=$recipient;",p).Single()["version"]);

        internal static List<Dictionary<string,object>> PriorWitnessCredits(ReignDbConnection c,long incident,string observer) =>
            ReignDatabase.QuerySql(c,@"SELECT subject_id,desired FROM witness_opinion_credits
WHERE incident_no=$incident AND observer_id=$observer;",new() {["incident"]=incident,["observer"]=observer});

        internal static long CountDueWitnessArrivals(ReignDbConnection c,string timeline,double day) =>
            Convert.ToInt64(ReignDatabase.QuerySql(c,"SELECT COUNT(*) AS n FROM witness_arrival_queue WHERE timeline_id=$timeline AND ready_time<=$time;",
                new(){["timeline"]=timeline,["time"]=day}).Single()["n"]);

        internal static List<Dictionary<string,object>> WitnessBroadContacts(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,WitnessScope + @", own AS (SELECT * FROM identity_roster WHERE hero_id=$sender),
eligible(id) AS (SELECT value FROM jsonb_array_elements_text(CAST($eligible AS jsonb))),
ties(id,affinity) AS (
 SELECT hero_b_id,affinity_a_to_b FROM relationship_pair_chemistry WHERE hero_a_id=$sender
 UNION ALL SELECT hero_a_id,affinity_b_to_a FROM relationship_pair_chemistry WHERE hero_b_id=$sender),
personal AS (SELECT n.hero_id AS id,n.clan_id,n.kingdom_id,COALESCE(t.affinity,0) AS affinity,
 COALESCE(t.affinity>=30,false) AS friend,own.clan_id<>'' AND own.clan_id=n.clan_id AS house,
 EXISTS (SELECT 1 FROM acquaintances a WHERE a.observer_id=$sender AND a.subject_id=n.hero_id
 AND a.identity_state IN ('verified','claimed')) AS known,
 own.kingdom_id AS own_realm FROM eligible e JOIN identity_roster n ON n.hero_id=e.id CROSS JOIN own LEFT JOIN ties t ON t.id=n.hero_id
 WHERE n.hero_id<>$sender AND n.is_alive=1 AND n.is_adult=1 AND (n.is_lord=1 OR n.is_notable=1 OR n.is_player=1)
 AND NOT EXISTS(SELECT 1 FROM witness_knowledge k JOIN visible v ON v.owner=k.timeline_id AND k.seq<=v.through_seq
   WHERE k.incident_no=$incident AND k.observer_id=n.hero_id AND k.version>=$version)
 AND NOT EXISTS(SELECT 1 FROM witness_delivery_intents d JOIN visible v ON v.owner=d.timeline_id AND d.seq<=v.through_seq
   WHERE d.incident_no=$incident AND d.recipient_id=n.hero_id AND d.version=$version)),
ranked AS (
 SELECT p.*,CASE WHEN p.kingdom_id<>'' AND $realm<>'' AND p.kingdom_id<>$realm THEN CASE WHEN p.kingdom_id IN
   (SELECT value FROM jsonb_array_elements_text(CAST($allies AS jsonb))) THEN 'allies' ELSE 'further' END
 WHEN friend THEN 'friends' WHEN house THEN 'clan' ELSE 'kingdom' END AS reach FROM personal p WHERE friend OR house OR known)
SELECT id,kingdom_id,reach,affinity FROM (SELECT r.*,row_number() OVER(PARTITION BY reach ORDER BY affinity DESC,id) rn FROM ranked r) x
WHERE rn<=8 ORDER BY reach,rn;",p);

        internal static List<string> WitnessAlliedRealms(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,@"SELECT DISTINCT CASE WHEN actor_kingdom_id=$realm THEN target_kingdom_id ELSE actor_kingdom_id END AS realm
FROM ruler_agreement_history WHERE campaign_id=$campaign AND timeline_id=$timeline AND kind='alliance' AND is_active=1
AND created_day<=$time AND (expire_day<=0 OR expire_day>=$time) AND (actor_kingdom_id=$realm OR target_kingdom_id=$realm);",p)
            .Select(row=>(string)row["realm"]).ToList();

        internal static bool WitnessWiderReachAvailable(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,WitnessScope + @", wider AS (
 SELECT DISTINCT i.incident_no,i.subject_id,i.second_subject FROM witness_incidents i
 JOIN visible v ON v.owner=i.timeline_id AND i.seq<=v.through_seq WHERE i.world_time BETWEEN $time-30 AND $time
 AND (i.subject_id=$subject OR i.second_subject=$subject OR ($second<>'' AND (i.subject_id=$second OR i.second_subject=$second)))
 AND EXISTS(SELECT 1 FROM witness_delivery_intents d JOIN visible s ON s.owner=d.timeline_id AND d.seq<=s.through_seq
 WHERE d.incident_no=i.incident_no AND d.audience IN ('kingdom','allies','further')))
SELECT 1 WHERE EXISTS(SELECT 1 FROM wider WHERE incident_no=$incident) OR
 ((SELECT count(*) FROM wider WHERE subject_id=$subject OR second_subject=$subject)<2
 AND ($second='' OR (SELECT count(*) FROM wider WHERE subject_id=$second OR second_subject=$second)<2));",p).Count>0;

        internal static string WitnessOuterRealm(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,WitnessScope + @"SELECT d.recipient_realm FROM witness_delivery_intents d JOIN visible v
ON v.owner=d.timeline_id AND d.seq<=v.through_seq WHERE d.incident_no=$incident AND d.audience='further'
ORDER BY d.intent_id LIMIT 1;",p).FirstOrDefault()?["recipient_realm"] as string ?? "";

        internal static void EnqueueWitnessContact(ReignDbConnection c, Dictionary<string,object> p)
        {
            p.TryAdd("operationDay",DBNull.Value);
            p.TryAdd("groupScope","");
            ReignDatabase.ExecuteSql(c,@"WITH added AS (INSERT INTO witness_delivery_intents(timeline_id,seq,incident_no,version,sender_id,recipient_id,
audience,due_time,scheduled_at,recipient_realm,operation_day,group_scope) VALUES($timeline,$seq,$incident,$version,$sender,$recipient,$audience,$due,$time,$recipientRealm,$operationDay,$groupScope)
ON CONFLICT DO NOTHING RETURNING intent_id) INSERT INTO witness_arrival_queue(timeline_id,intent_id,ready_time)
SELECT $timeline,intent_id,$due FROM added;",p);
        }

        internal static void FinishWitnessDelivery(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"WITH done AS (INSERT INTO witness_delivery_results(timeline_id,seq,intent_id,world_time,outcome)
VALUES($timeline,$seq,$intent,$time,$outcome) RETURNING intent_id)
DELETE FROM witness_arrival_queue q USING done WHERE q.timeline_id=$timeline AND q.intent_id=done.intent_id;",p);

        internal static void DeferWitnessDelivery(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"WITH deferred AS (INSERT INTO witness_delivery_deferrals(timeline_id,seq,intent_id,observed_time,retry_time)
VALUES($timeline,$seq,$intent,$time,$time+0.25) RETURNING intent_id,retry_time)
UPDATE witness_arrival_queue q SET ready_time=d.retry_time FROM deferred d WHERE q.timeline_id=$timeline AND q.intent_id=d.intent_id;",p);
    }
}
