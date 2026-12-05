using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static void ApplyWitnessedReputationSchema(ReignDbConnection c)
        {
            ReignDatabase.ExecuteSql(c, @"CREATE TABLE IF NOT EXISTS witness_streams (
timeline_id TEXT PRIMARY KEY, head BIGINT NOT NULL CHECK(head >= 0));
CREATE TABLE IF NOT EXISTS witness_inherited_streams (
timeline_id TEXT NOT NULL, source_timeline TEXT NOT NULL, through_seq BIGINT NOT NULL,
PRIMARY KEY(timeline_id,source_timeline), CHECK(timeline_id <> source_timeline));
CREATE TABLE IF NOT EXISTS witness_incidents (
incident_no BIGSERIAL PRIMARY KEY, timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, world_time DOUBLE PRECISION NOT NULL,
source_kind TEXT NOT NULL, source_key TEXT NOT NULL, source_receipt TEXT NOT NULL, source_hash TEXT NOT NULL,
conduct TEXT NOT NULL, subject_id TEXT NOT NULL, second_subject TEXT NOT NULL, author_id TEXT NOT NULL,
evidence TEXT NOT NULL, summary TEXT NOT NULL, base_delta INTEGER NOT NULL, seriousness DOUBLE PRECISION NOT NULL,
UNIQUE(timeline_id,source_kind,source_key));
CREATE INDEX IF NOT EXISTS ix_witness_incident_source ON witness_incidents(source_kind,source_key);
CREATE INDEX IF NOT EXISTS ix_witness_incident_subject ON witness_incidents(subject_id,world_time DESC,incident_no DESC);
CREATE INDEX IF NOT EXISTS ix_witness_incident_time ON witness_incidents(timeline_id,world_time DESC,incident_no DESC);
CREATE TABLE IF NOT EXISTS witness_versions (
incident_no BIGINT NOT NULL REFERENCES witness_incidents(incident_no), timeline_id TEXT NOT NULL, seq BIGINT NOT NULL,
version INTEGER NOT NULL CHECK(version>0), source_receipt TEXT NOT NULL, reason TEXT NOT NULL, summary TEXT NOT NULL,
evidence TEXT NOT NULL, base_delta INTEGER NOT NULL, world_time DOUBLE PRECISION NOT NULL,
PRIMARY KEY(timeline_id,incident_no,version), UNIQUE(timeline_id,incident_no,source_receipt));
CREATE TABLE IF NOT EXISTS witness_knowledge (
incident_no BIGINT NOT NULL REFERENCES witness_incidents(incident_no), timeline_id TEXT NOT NULL, seq BIGINT NOT NULL,
version INTEGER NOT NULL, observer_id TEXT NOT NULL, world_time DOUBLE PRECISION NOT NULL, learned_from TEXT NOT NULL,
route TEXT NOT NULL, evidence TEXT NOT NULL, protective_silence INTEGER NOT NULL, silence_chance DOUBLE PRECISION NOT NULL,
silence_roll DOUBLE PRECISION NOT NULL, gossip_inclination DOUBLE PRECISION NOT NULL,
PRIMARY KEY(timeline_id,incident_no,version,observer_id));
CREATE INDEX IF NOT EXISTS ix_witness_knowledge_observer ON witness_knowledge(observer_id,world_time DESC,incident_no DESC);
CREATE INDEX IF NOT EXISTS ix_witness_knowledge_incident ON witness_knowledge(incident_no,observer_id,version DESC);
CREATE INDEX IF NOT EXISTS ix_witness_knowledge_time ON witness_knowledge(timeline_id,world_time);
CREATE TABLE IF NOT EXISTS witness_gossip_rolls (
timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, incident_no BIGINT NOT NULL REFERENCES witness_incidents(incident_no),
version INTEGER NOT NULL, observer_id TEXT NOT NULL, rank INTEGER NOT NULL, chance DOUBLE PRECISION NOT NULL,
roll DOUBLE PRECISION NOT NULL, selected INTEGER NOT NULL, PRIMARY KEY(timeline_id,incident_no,version,rank));
CREATE TABLE IF NOT EXISTS witness_reactions (
reaction_id BIGSERIAL PRIMARY KEY, timeline_id TEXT NOT NULL, seq BIGINT NOT NULL,
incident_no BIGINT NOT NULL REFERENCES witness_incidents(incident_no), version INTEGER NOT NULL,
observer_id TEXT NOT NULL, subject_id TEXT NOT NULL, world_time DOUBLE PRECISION NOT NULL, evidence_weight DOUBLE PRECISION NOT NULL,
stake DOUBLE PRECISION NOT NULL, temperament DOUBLE PRECISION NOT NULL, desired INTEGER NOT NULL,
prior_credit INTEGER NOT NULL, actual INTEGER NOT NULL, status TEXT NOT NULL,
UNIQUE(timeline_id,incident_no,version,observer_id,subject_id));
CREATE INDEX IF NOT EXISTS ix_witness_reaction_pair ON witness_reactions(observer_id,subject_id,incident_no,version DESC);
CREATE INDEX IF NOT EXISTS ix_witness_reaction_time ON witness_reactions(timeline_id,world_time);
CREATE INDEX IF NOT EXISTS ix_witness_reaction_incident ON witness_reactions(incident_no,observer_id);
CREATE TABLE IF NOT EXISTS witness_delivery_intents (
intent_id BIGSERIAL PRIMARY KEY, timeline_id TEXT NOT NULL, seq BIGINT NOT NULL,
incident_no BIGINT NOT NULL REFERENCES witness_incidents(incident_no), version INTEGER NOT NULL,
sender_id TEXT NOT NULL, recipient_id TEXT NOT NULL, audience TEXT NOT NULL, due_time DOUBLE PRECISION NOT NULL,
UNIQUE(timeline_id,incident_no,version,recipient_id));
CREATE INDEX IF NOT EXISTS ix_witness_intent_due ON witness_delivery_intents(timeline_id,due_time,intent_id);
CREATE TABLE IF NOT EXISTS witness_delivery_results (
timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, intent_id BIGINT NOT NULL REFERENCES witness_delivery_intents(intent_id),
world_time DOUBLE PRECISION NOT NULL, outcome TEXT NOT NULL, PRIMARY KEY(timeline_id,intent_id));
CREATE TABLE IF NOT EXISTS witness_spymaster_discoveries (
timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, office_id TEXT NOT NULL, mission_id TEXT NOT NULL,
incident_no BIGINT NOT NULL REFERENCES witness_incidents(incident_no), version INTEGER NOT NULL,
contact_id TEXT NOT NULL, source_receipt TEXT NOT NULL, world_time DOUBLE PRECISION NOT NULL,
PRIMARY KEY(timeline_id,office_id,mission_id,incident_no));
CREATE INDEX IF NOT EXISTS ix_witness_office ON witness_spymaster_discoveries(office_id,incident_no,version);");
        }

        // Every row in the stream is immutable. The verified physical restore freezes
        // its parent's cursor. A sibling's rows and a later parent suffix are invisible.
        internal const string WitnessScope = @"WITH visible(owner,through_seq) AS (
 SELECT timeline_id,head FROM witness_streams WHERE timeline_id=$timeline
 UNION ALL SELECT source_timeline,through_seq FROM witness_inherited_streams WHERE timeline_id=$timeline) ";

        internal static void ApplyCourtAttentionSchema(ReignDbConnection c) =>
            ReignDatabase.ExecuteSql(c, @"CREATE TABLE IF NOT EXISTS witness_policy_markers(
timeline_id TEXT NOT NULL,seq BIGINT NOT NULL,policy_version INTEGER NOT NULL,checkpoint_receipt TEXT NOT NULL,
PRIMARY KEY(timeline_id,policy_version));
CREATE TABLE IF NOT EXISTS court_attention_exchanges(
timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, ruler_id TEXT NOT NULL, favorite_id TEXT NOT NULL, exchange_id TEXT NOT NULL,
ordinal BIGINT NOT NULL CHECK (ordinal>0), world_day DOUBLE PRECISION NOT NULL,
PRIMARY KEY(timeline_id,ruler_id,favorite_id,exchange_id), UNIQUE(timeline_id,ruler_id,favorite_id,ordinal));
CREATE TABLE IF NOT EXISTS court_attention_rolls(
timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, ruler_id TEXT NOT NULL, favorite_id TEXT NOT NULL, exchange_id TEXT NOT NULL,
observer_id TEXT NOT NULL, target_id TEXT NOT NULL, world_day DOUBLE PRECISION NOT NULL, jealousy DOUBLE PRECISION NOT NULL,
ambition DOUBLE PRECISION NOT NULL, last_contact DOUBLE PRECISION, neglect DOUBLE PRECISION NOT NULL, chance DOUBLE PRECISION NOT NULL,
draw DOUBLE PRECISION NOT NULL, requested INTEGER NOT NULL, actual INTEGER NOT NULL,
PRIMARY KEY(timeline_id,ruler_id,favorite_id,exchange_id,observer_id,target_id));
CREATE INDEX IF NOT EXISTS ix_court_attention_observer ON court_attention_rolls(timeline_id,world_day,observer_id);
CREATE INDEX IF NOT EXISTS ix_witness_roll_incident ON witness_gossip_rolls(incident_no,timeline_id);
CREATE INDEX IF NOT EXISTS ix_witness_delivery_incident ON witness_delivery_intents(incident_no,timeline_id);");

        internal static bool WitnessPolicyActive(ReignDbConnection c, string timeline) => WitnessPolicyReceipt(c,timeline).Length != 0;

        internal static string WitnessPolicyReceipt(ReignDbConnection c, string timeline) =>
            ReignDatabase.QuerySql(c, WitnessScope + @"SELECT m.checkpoint_receipt FROM witness_policy_markers m JOIN visible v
ON v.owner=m.timeline_id AND m.seq<=v.through_seq WHERE m.policy_version=1 LIMIT 1;",
                new() { ["timeline"] = timeline }).Select(row => row["checkpoint_receipt"] as string).FirstOrDefault() ?? "";

        internal static (long Count, HashSet<string> Seen) ReadAttentionProgress(ReignDbConnection c, Dictionary<string,object> p)
        {
            var rows = ReignDatabase.QuerySql(c, WitnessScope + @", branch(owner) AS (SELECT owner FROM visible UNION SELECT $timeline),
prior AS (SELECT COALESCE(MAX(a.ordinal),0) n FROM court_attention_exchanges a JOIN visible v ON v.owner=a.timeline_id AND a.seq<=v.through_seq
WHERE a.ruler_id=$ruler AND a.favorite_id=$favorite),
legacy AS (SELECT COALESCE(MAX(x.exchange_count),0) n FROM court_player_favoring_exchanges x JOIN branch b ON b.owner=x.timeline_id
WHERE x.campaign_id=$campaign AND x.ruler_id=$ruler AND x.favorite_id=$favorite)
SELECT s.id,GREATEST(prior.n,legacy.n) AS ordinal,
(EXISTS(SELECT 1 FROM court_attention_exchanges a JOIN visible v ON v.owner=a.timeline_id AND a.seq<=v.through_seq
WHERE a.ruler_id=$ruler AND a.favorite_id=$favorite AND a.exchange_id=s.id)
 OR EXISTS(SELECT 1 FROM court_player_favoring_exchange_receipts x JOIN branch b ON b.owner=x.timeline_id
WHERE x.campaign_id=$campaign AND x.ruler_id=$ruler AND x.favorite_id=$favorite AND x.exchange_id=s.id)) AS seen
FROM jsonb_array_elements_text(CAST($exchanges AS jsonb)) s(id) CROSS JOIN prior CROSS JOIN legacy;", p);
            return (rows.Count == 0 ? 0 : Convert.ToInt64(rows[0]["ordinal"]),
                rows.Where(r => Convert.ToBoolean(r["seen"])).Select(r => (string)r["id"]).ToHashSet(StringComparer.Ordinal));
        }

        internal static List<Dictionary<string, object>> ReadCourtAttentionNobles(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c, WitnessScope + @", branch(owner) AS (SELECT owner FROM visible UNION SELECT $timeline)
SELECT n.hero_id, (SELECT MAX(sc.world_day) FROM court_ruler_favor_contact_receipts sc JOIN branch b ON b.owner=sc.timeline_id
 WHERE sc.campaign_id=$campaign AND sc.ruler_id=$ruler AND sc.favorite_id=n.hero_id AND sc.world_day<=$day) AS last_contact
FROM identity_roster r JOIN identity_roster n ON n.kingdom_id=r.kingdom_id AND n.kingdom_id<>''
WHERE r.hero_id=$ruler AND r.is_player=1 AND r.is_ruler=1 AND r.is_alive=1 AND n.is_lord=1
AND n.is_alive=1 AND n.is_adult=1 AND n.is_player=0 AND n.is_mercenary_clan=0
AND n.hero_id<>$ruler AND n.hero_id<>$favorite ORDER BY n.hero_id;", p);

        internal static void SaveCourtAttentionExchange(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO court_attention_exchanges(timeline_id,seq,ruler_id,favorite_id,exchange_id,ordinal,world_day)
VALUES($timeline,$seq,$ruler,$favorite,$exchange,$ordinal,$day);", p);

        internal static void SaveCourtAttentionRolls(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO court_attention_rolls(timeline_id,seq,ruler_id,favorite_id,exchange_id,world_day,observer_id,
target_id,jealousy,ambition,last_contact,neglect,chance,draw,requested,actual)
SELECT $timeline,$seq,$ruler,$favorite,$exchange,$day,roll.observer,roll.target,roll.jealousy,roll.ambition,roll.contact,roll.neglect,
roll.chance,roll.draw,roll.requested,roll.actual FROM jsonb_to_recordset(CAST($rolls AS jsonb)) AS roll(observer text,target text,
jealousy double precision,ambition double precision,contact double precision,neglect double precision,chance double precision,
draw double precision,requested integer,actual integer);", p);

        internal static void InheritWitnessStream(ReignDbConnection c, ReignDbTransaction tx, string parent, string child)
        {
            ReignDatabase.ExecuteSql(c, WitnessScope + @"INSERT INTO witness_inherited_streams(timeline_id,source_timeline,through_seq)
SELECT $child,owner,through_seq FROM visible WHERE through_seq>0 ON CONFLICT DO NOTHING;",
                new Dictionary<string, object> { ["timeline"] = parent, ["child"] = child }, tx);
        }

        internal static long NextWitnessSequence(ReignDbConnection c, Dictionary<string, object> p) =>
            Convert.ToInt64(ReignDatabase.QuerySql(c, @"INSERT INTO witness_streams(timeline_id,head) VALUES($timeline,1)
ON CONFLICT(timeline_id) DO UPDATE SET head=witness_streams.head+1 RETURNING head;", p).Single()["head"]);

        internal static Dictionary<string, object> FindWitnessSource(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.QuerySql(c, WitnessScope + @"SELECT i.incident_no,i.conduct,i.subject_id,i.base_delta FROM witness_incidents i
JOIN visible v ON v.owner=i.timeline_id AND v.through_seq>=i.seq
WHERE i.source_kind=$sourceKind AND i.source_key=$sourceKey LIMIT 1;", p).FirstOrDefault();

        internal static long InsertWitnessIncident(ReignDbConnection c, Dictionary<string, object> p) =>
            Convert.ToInt64(ReignDatabase.QuerySql(c, @"INSERT INTO witness_incidents
(timeline_id,seq,world_time,source_kind,source_key,source_receipt,source_hash,conduct,subject_id,second_subject,
author_id,evidence,summary,base_delta,seriousness) VALUES($timeline,$seq,$time,$sourceKind,$sourceKey,$receipt,$hash,
$conduct,$subject,$second,$author,$evidence,$summary,$base,$seriousness) RETURNING incident_no;", p).Single()["incident_no"]);

        internal static void InsertWitnessVersion(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO witness_versions(incident_no,timeline_id,seq,version,source_receipt,
reason,summary,evidence,base_delta,world_time) VALUES($incident,$timeline,$seq,$version,$receipt,$reason,$summary,$evidence,$base,$time);", p);

        internal static List<Dictionary<string, object>> ReadWitnessContacts(ReignDbConnection c,
            IEnumerable<string> senders, IEnumerable<string> eligible)
        {
            var p = new Dictionary<string, object> { ["senders"] = Json.Serialize(senders.ToArray()),
                ["eligible"] = Json.Serialize(eligible.ToArray()) };
            // Both legs seek on the existing directional pair indexes. Exclude current listeners
            // before ranking so a large audience cannot crowd all useful contacts out.
            return ReignDatabase.QuerySql(c, @"WITH available AS MATERIALIZED (
SELECT value AS id FROM jsonb_array_elements_text(CAST($eligible AS jsonb)))
SELECT s.id AS sender,t.id AS recipient,t.reach FROM jsonb_array_elements_text(CAST($senders AS jsonb)) AS s(id)
CROSS JOIN LATERAL (
 SELECT a.id, CASE WHEN k.affinity>=30 THEN 'friends' ELSE 'clan' END AS reach
 FROM (SELECT hero_b_id AS id,affinity_a_to_b AS affinity FROM relationship_pair_chemistry WHERE hero_a_id=s.id
       UNION ALL SELECT hero_a_id,affinity_b_to_a FROM relationship_pair_chemistry WHERE hero_b_id=s.id) k
 JOIN available a ON a.id=k.id
 LEFT JOIN identity_roster sender ON sender.hero_id=s.id
 LEFT JOIN identity_roster recipient ON recipient.hero_id=a.id
 WHERE k.affinity>=30 OR (sender.clan_id<>'' AND sender.clan_id=recipient.clan_id)
 ORDER BY k.affinity DESC,a.id LIMIT 6) t;", p);
        }

        internal static void InsertWitnessKnowledge(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO witness_knowledge(incident_no,timeline_id,seq,version,observer_id,
world_time,learned_from,route,evidence,protective_silence,silence_chance,silence_roll,gossip_inclination)
SELECT $incident,$timeline,$seq,$version,k.observer,$time,k.sender,k.route,$evidence,k.silent,k.chance,k.roll,k.inclination
FROM jsonb_to_recordset(CAST($knowledge AS jsonb)) AS k(observer text,sender text,route text,silent int,
chance double precision,roll double precision,inclination double precision);", p);

        internal static void InsertWitnessGossipRoll(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO witness_gossip_rolls
(timeline_id,seq,incident_no,version,observer_id,rank,chance,roll,selected) VALUES($timeline,$seq,$incident,$version,$observer,$rank,$chance,$roll,$chosen);", p);

        internal static void InsertWitnessReaction(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO witness_reactions
(timeline_id,seq,incident_no,version,observer_id,subject_id,world_time,evidence_weight,stake,temperament,desired,prior_credit,actual,status,confirmation,judged_base)
SELECT $timeline,$seq,$incident,$version,r.observer,r.subject,$time,r.weight,r.stake,r.temperament,r.desired,r.prior,r.actual,r.status,$confirmation,r.basis
FROM jsonb_to_recordset(CAST($reactions AS jsonb)) AS r(observer text,subject text,weight double precision,stake double precision,
temperament double precision,desired int,prior int,actual int,status text,basis int);", p);

        internal static void InsertWitnessDelivery(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO witness_delivery_intents
(timeline_id,seq,incident_no,version,sender_id,recipient_id,audience,due_time)
VALUES($timeline,$seq,$incident,$version,$sender,$recipient,$audience,$due) ON CONFLICT DO NOTHING;", p);

        internal static double LatestWitnessSourceDay(ReignDbConnection c, string timeline) =>
            Convert.ToDouble(ReignDatabase.QuerySql(c, WitnessScope + @"SELECT COALESCE(MAX(i.day),0) AS day FROM visible v
CROSS JOIN LATERAL (SELECT world_time AS day FROM witness_incidents WHERE timeline_id=v.owner AND seq<=v.through_seq
ORDER BY world_time DESC,incident_no DESC LIMIT 1) i;", new() { ["timeline"] = timeline }).Single()["day"]);

        internal static Dictionary<string, object> ReadWitnessTotals(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.QuerySql(c, WitnessScope + @"SELECT
(SELECT COUNT(*) FROM witness_incidents i JOIN visible v ON v.owner=i.timeline_id AND v.through_seq>=i.seq
 WHERE i.world_time BETWEEN $from AND $to) AS incidents,
(SELECT COUNT(*) FROM witness_knowledge k JOIN visible v ON v.owner=k.timeline_id AND v.through_seq>=k.seq
 WHERE k.world_time BETWEEN $from AND $to) AS learned,
(SELECT COUNT(*) FROM witness_knowledge k JOIN visible v ON v.owner=k.timeline_id AND v.through_seq>=k.seq
 WHERE k.world_time BETWEEN $from AND $to AND k.protective_silence=1 AND NOT k.confirmation) AS silent,
(SELECT COUNT(*) FROM witness_reactions r JOIN visible v ON v.owner=r.timeline_id AND v.through_seq>=r.seq
 WHERE r.world_time BETWEEN $from AND $to AND r.actual<>0) AS applied;", p).Single();

        // These are states at the time of each immutable receipt. A later result does not rewrite its schedule or retry.
        // Schedules created before scheduled_at was recorded retain the original incident day as their fallback.
        private const string WitnessDeliveryReceipts = @", deliveries(kind,person,day,owner,seq,incident_no,result,payload) AS NOT MATERIALIZED (
SELECT 'delivery',d.recipient_id,COALESCE(d.scheduled_at,i.world_time),d.timeline_id,d.seq,d.incident_no,'pending',to_jsonb(d)
 FROM witness_delivery_intents d JOIN witness_incidents i USING(incident_no)
UNION ALL SELECT 'delivery_deferral',d.recipient_id,f.observed_time,f.timeline_id,f.seq,d.incident_no,'blocked',to_jsonb(f)
 FROM witness_delivery_deferrals f JOIN witness_delivery_intents d USING(intent_id)
UNION ALL SELECT 'delivery_result',d.recipient_id,r.world_time,r.timeline_id,r.seq,d.incident_no,r.outcome,to_jsonb(r)
 FROM witness_delivery_results r JOIN witness_delivery_intents d USING(intent_id)) ";

        internal static List<Dictionary<string, object>> RecentWitnessIncidents(ReignDbConnection c, Dictionary<string, object> p)
        {
            if (p["result"] is string { Length: > 0 })
                return ReignDatabase.QuerySql(c, WitnessScope + WitnessDeliveryReceipts + @", matching(incident_no) AS (
SELECT r.incident_no FROM witness_reactions r JOIN visible v ON v.owner=r.timeline_id AND v.through_seq>=r.seq
 WHERE r.status=$result AND r.world_time BETWEEN $from AND $to AND ($observer='' OR r.observer_id=$observer)
UNION SELECT d.incident_no FROM deliveries d JOIN visible v ON v.owner=d.owner AND v.through_seq>=d.seq
 WHERE d.result=$result AND d.day BETWEEN $from AND $to AND ($observer='' OR d.person=$observer))
SELECT i.* FROM matching m JOIN witness_incidents i USING(incident_no) JOIN visible v ON v.owner=i.timeline_id AND v.through_seq>=i.seq
ORDER BY i.world_time DESC,i.incident_no DESC LIMIT $limit OFFSET $offset;", p);

            return ReignDatabase.QuerySql(c, WitnessScope + @"SELECT i.* FROM witness_incidents i
JOIN visible v ON v.owner=i.timeline_id AND v.through_seq>=i.seq WHERE i.world_time BETWEEN $from AND $to
AND ($observer='' OR EXISTS (SELECT 1 FROM witness_knowledge k JOIN visible s ON s.owner=k.timeline_id AND s.through_seq>=k.seq
 WHERE k.observer_id=$observer AND k.incident_no=i.incident_no AND k.world_time<=$to))
ORDER BY i.world_time DESC,i.incident_no DESC LIMIT $limit OFFSET $offset;", p);
        }

        internal static List<Dictionary<string, object>> WitnessIncidentReceipts(ReignDbConnection c, Dictionary<string, object> p)
        {
            string ordinarySources = WorldSimulationService.TableExists(c, "witness_group_origins") ? @"
UNION ALL SELECT 'ordinary_witness_source','',world_time,timeline_id,seq,payload_json::jsonb
 FROM witness_group_origins WHERE incident_no=$incident
UNION ALL SELECT 'ordinary_witness_routes','',world_time,timeline_id,seq,jsonb_build_object('routes',routes_json::jsonb)
 FROM witness_group_dispatches WHERE incident_no=$incident" : "";
            return ReignDatabase.QuerySql(c, WitnessScope + WitnessDeliveryReceipts + @", events(kind,person,day,owner,seq,payload) AS (
SELECT 'version','',world_time,timeline_id,seq,to_jsonb(z) FROM witness_versions z WHERE incident_no=$incident
UNION ALL SELECT 'knowledge',observer_id,world_time,timeline_id,seq,to_jsonb(k) FROM witness_knowledge k WHERE incident_no=$incident
UNION ALL SELECT 'reaction',observer_id,world_time,timeline_id,seq,to_jsonb(r) FROM witness_reactions r WHERE incident_no=$incident
UNION ALL SELECT 'gossip_roll',g.observer_id,i.world_time,g.timeline_id,g.seq,to_jsonb(g)
 FROM witness_gossip_rolls g JOIN witness_incidents i USING(incident_no) WHERE g.incident_no=$incident
UNION ALL SELECT d.kind,d.person,d.day,d.owner,d.seq,d.payload || jsonb_build_object('status',d.result)
 FROM deliveries d WHERE d.incident_no=$incident
UNION ALL SELECT 'spymaster_discovery',d.contact_id,d.world_time,d.timeline_id,d.seq,to_jsonb(d)
 FROM witness_spymaster_discoveries d WHERE d.incident_no=$incident
UNION ALL SELECT 'confirmation_roll',d.recipient_id,a.world_time,a.timeline_id,a.seq,to_jsonb(a)
 FROM witness_confirmation_attempts a JOIN witness_delivery_intents d USING(intent_id) WHERE d.incident_no=$incident
UNION ALL SELECT 'confirmation_result',d.recipient_id,a.world_time,a.timeline_id,a.seq,to_jsonb(a)
 FROM witness_confirmation_results a JOIN witness_delivery_intents d USING(intent_id) WHERE d.incident_no=$incident"
                + ordinarySources + @")
SELECT kind,person,day,payload::text AS record FROM events e
JOIN visible v ON v.owner=e.owner AND v.through_seq>=e.seq WHERE e.day BETWEEN $from AND $to
AND ($observer='' OR e.person=$observer OR kind IN ('version','ordinary_witness_source','ordinary_witness_routes'))
AND ($result='' OR COALESCE(payload->>'status',payload->>'outcome','')=$result)
ORDER BY day,seq,kind,person,payload::text LIMIT $limit OFFSET $offset;", p);
        }

        internal static List<Dictionary<string, object>> KnownWitnessIncidents(ReignDbConnection c, Dictionary<string, object> p,
            bool forConversation = false, bool officeTopic = false)
        {
            // Clan access is conversation recall only. It does not manufacture a delivery or a reaction.
            bool clanRecall = forConversation && (officeTopic || ReadString(p, "subject", "").Length != 0);
            string clanAccounts = clanRecall ? @"
UNION ALL
SELECT o.incident_no,1,'credible_report',
 CASE WHEN o.kind='local_security' THEN 'local_security_clan_record' ELSE 'commercial_clan_record' END,
 terms.due,0
FROM identity_roster observer
JOIN witness_group_origins o ON o.seed AND o.kind IN ('workshop','caravan','local_security')
JOIN visible ancestry ON ancestry.owner=o.timeline_id AND ancestry.through_seq>=o.seq
JOIN witness_incidents source ON source.incident_no=o.incident_no
CROSS JOIN LATERAL jsonb_to_record(CAST(o.payload_json AS jsonb)) origin(clan text,""officeReport"" jsonb,commercial jsonb)
CROSS JOIN LATERAL jsonb_to_record(CASE WHEN jsonb_typeof(origin.""officeReport"")='object' THEN origin.""officeReport""
                                       WHEN jsonb_typeof(origin.commercial)='object' THEN origin.commercial END)
 terms(governor text,leader text,due double precision)
WHERE observer.hero_id=$observer AND observer.clan_id<>'' AND observer.clan_id=origin.clan
AND observer.hero_id<>terms.governor AND observer.hero_id<>terms.leader AND terms.due<=$to
AND ($subject='' OR source.subject_id=$subject)
AND NOT EXISTS(SELECT 1 FROM direct_knowledge k WHERE k.incident_no=o.incident_no)
" : "";
            var rows = ReignDatabase.QuerySql(c, WitnessScope + @", direct_knowledge AS (
SELECT DISTINCT ON (k.incident_no) k.incident_no,k.version,k.evidence AS learned_evidence,k.route,k.world_time AS learned_day,k.protective_silence FROM witness_knowledge k
JOIN visible vis ON vis.owner=k.timeline_id AND vis.through_seq>=k.seq
JOIN witness_incidents source ON source.incident_no=k.incident_no
 WHERE k.observer_id=$observer AND k.world_time<=$to AND source.source_kind<>'accepted_personal_reaction'
AND ($subject='' OR source.subject_id=$subject OR source.second_subject=$subject)
ORDER BY k.incident_no,k.version DESC,k.confirmation DESC,k.seq DESC), known AS (
SELECT * FROM direct_knowledge " + clanAccounts + @"), accounts AS (
SELECT i.incident_no,i.source_kind,i.source_key,i.conduct,i.subject_id,i.second_subject,i.author_id,i.world_time,
 i.base_delta AS original_base,i.summary AS original_summary,i.evidence AS original_evidence,z.version,z.summary,z.reason,k.learned_evidence AS evidence,k.route,k.learned_day,z.base_delta
FROM known k JOIN witness_incidents i ON i.incident_no=k.incident_no
JOIN witness_versions z ON z.incident_no=k.incident_no AND z.version=k.version
JOIN visible v ON v.owner=z.timeline_id AND v.through_seq>=z.seq "
                + (forConversation ? "WHERE k.protective_silence=0 AND k.route<>'office' AND k.learned_evidence<>'office' " : "")
                + (p.ContainsKey("topicTerms") ? @"), scored AS (
 SELECT a.*, (SELECT count(*) FROM jsonb_array_elements_text(CAST($topicTerms AS jsonb)) q
 WHERE q.value=ANY(regexp_split_to_array(lower(a.summary),'[^[:alnum:]]+'))) AS relevance FROM accounts a
), ranked AS (
 SELECT s.*,row_number() OVER(PARTITION BY conduct ORDER BY relevance DESC, learned_day DESC, incident_no DESC) AS within_kind
 FROM scored s)
SELECT * FROM ranked ORDER BY relevance DESC, within_kind, learned_day DESC, incident_no DESC LIMIT $limit;"
                    : ") SELECT * FROM accounts ORDER BY learned_day DESC,incident_no DESC LIMIT $limit;"), p);
            ReadHistoricalNobleJudgments(c,rows);
            return rows;
        }

        // Old ordinary court records conflated the documented winner's case with misconduct.
        // Keep their numbers, learned versions and completed orders. Only this retired producer's
        // original court finding has this matter key, conduct, base, subject-author and source text.
        internal static void ReadHistoricalNobleJudgments(ReignDbConnection c, List<Dictionary<string,object>> rows)
        {
            var candidates = new Dictionary<long,(string Code,string Name)>();
            foreach (var row in rows)
            {
                string subject = ReadString(row,"subject_id",""), key = ReadString(row,"source_key","");
                if (ReadString(row,"source_kind","") != "public_court_record" || subject.Length == 0
                    || ReadString(row,"author_id","") != subject || ReadString(row,"second_subject","") != ""
                    || !key.StartsWith("noble_judgment|noble_matter_",StringComparison.Ordinal)) continue;
                string[] parts = key.Split('|');
                if (parts.Length != 3 || parts[2] != subject || !Guid.TryParseExact(parts[1].Substring("noble_matter_".Length),"N",out var matter)
                    || matter == Guid.Empty || parts[1] != "noble_matter_" + matter.ToString("N")) continue;
                string text = ReadString(row,"original_summary","");
                var (code, name) = LegacyCourtClaim(ReadString(row,"conduct",""),ReadInt(row,"original_base",0),text);
                string expectedEvidence = code == "witness_court_accusation" ? "allegation" : "authoritative";
                if (code.Length > 0 && ReadString(row,"original_evidence","") == expectedEvidence)
                    candidates[ReadLong(row,"incident_no",0)] = (code,name);
            }
            if (candidates.Count == 0) return;
            // When history exists, a different or independently documented source wins over the old
            // surface signature. A pruned receipt leaves only that precisely identifiable ruling.
            if (WorldSimulationService.TableExists(c,"world_history_events"))
            {
                var events = ReignDatabase.QuerySql(c,@"SELECT i.incident_no,e.source,e.event_type,e.phase,e.is_complete,
 e.timeline_id=i.timeline_id AND e.correlation_id=i.source_key AND e.summary=i.summary AS linked,
 CAST(e.payload_json AS jsonb)->>'archetypeId' AS archetype,
 CAST(e.payload_json AS jsonb)->>'subjectId'=i.subject_id AND
  CAST(e.payload_json AS jsonb)->>'sourceEventId'=i.source_key AND
  CAST(e.payload_json AS jsonb)->>'publicMatterId'=split_part(i.source_key,'|',2) AND
  CAST(e.payload_json AS jsonb)#>>'{witnessOutcome,access}'='official_result' AND
  CAST(e.payload_json AS jsonb)->>'publicFindingEvidence'=CASE WHEN i.conduct='public_accusation' THEN '' ELSE 'authoritative' END AND
  NOT jsonb_exists(CAST(e.payload_json AS jsonb),'publicSignedCharge') AS old_packet
FROM witness_incidents i JOIN world_history_events e ON e.event_id=i.source_receipt
WHERE i.incident_no IN (SELECT CAST(value AS bigint) FROM jsonb_array_elements_text(CAST($ids AS jsonb)));",
                    new() { ["ids"]=Json.Serialize(candidates.Keys.ToArray()) });
                foreach (var source in events)
                {
                    long number = ReadLong(source,"incident_no",0);
                    if (ReadString(source,"source","") != "reign_social" || ReadString(source,"event_type","") != "social_outcome"
                        || ReadString(source,"phase","") != "completed" || ReadInt(source,"is_complete",0) != 1
                        || !ReadBool(source,"linked",false) || !ReadBool(source,"old_packet",false)
                        || ReadString(source,"archetype","") != candidates[number].Code) candidates.Remove(number);
                }
            }
            foreach (var row in rows)
            {
                if (!candidates.TryGetValue(ReadLong(row,"incident_no",0),out var old)) continue;
                row["historical_noble_judgment"] = true;
                row["author_id"] = "";
                string ruling = "An earlier court record lists " + old.Name + " in connection with a ruling. It supplies no independent proof of misconduct.";
                string reason = ReadString(row,"reason","");
                row["summary"] = reason switch {
                    "embellished" => "A later telling alleged more serious misconduct. " + ruling,
                    "mitigated" => "The office challenged further circulation. " + ruling,
                    "correction" => "The court withdrew its earlier ruling. " + ruling,
                    "retracted" or "disproved" => "The earlier report was withdrawn or disproved. " + ruling,
                    _ => ruling };
            }
        }

        private static (string Code,string Name) LegacyCourtClaim(string conduct, int originalBase, string original)
        {
            var (code,charge) = (conduct,originalBase) switch {
                ("treason",-60) => ("witness_court_treason","treason"),
                ("abuse_of_office",-36) => ("witness_court_abuse","abuse of office"),
                ("false_accusation",-36) => ("witness_court_deception","a damaging false accusation"),
                _ => ("","") };
            if (code.Length > 0)
            {
                string prefix = "The court heard public evidence of " + charge + " by ";
                if (original.StartsWith(prefix,StringComparison.Ordinal) && original.EndsWith(".",StringComparison.Ordinal)
                    && original.Length > prefix.Length + 1) return (code,original.Substring(prefix.Length,original.Length-prefix.Length-1));
            }
            const string named = "The court publicly named ";
            if (conduct == "public_accusation" && originalBase == 0 && original.StartsWith(named,StringComparison.Ordinal))
                foreach (string previous in new[] { "treason", "abuse of office", "a damaging false accusation" })
                {
                    string suffix = " in its ruling on " + previous + ".";
                    if (original.EndsWith(suffix,StringComparison.Ordinal) && original.Length > named.Length + suffix.Length)
                        return ("witness_court_accusation",original.Substring(named.Length,original.Length-named.Length-suffix.Length));
                }
            return ("","");
        }

        // Operator profile only. Conversation and memory readers never call the old archive.
        internal static List<Dictionary<string,object>> ArchivedSubjectHistory(ReignDbConnection c,
            string campaign, string timeline, string subject)
            => ReignDatabase.QuerySql(c, @"SELECT label,description,day FROM (
SELECT 'Former rumor' AS label,t.description AS description,o.world_day AS day,o.occurrence_id AS item
FROM rumor_subject_tags t JOIN rumor_occurrences o ON t.occurrence_id=o.occurrence_id
WHERE o.campaign_id=$campaign AND o.timeline_id=$timeline AND t.subject_id=$subject
UNION ALL SELECT 'Former reputation',r.description,r.acquired_day,r.tag_id FROM character_reputations r
WHERE r.campaign_id=$campaign AND r.timeline_id=$timeline AND r.subject_id=$subject) h
ORDER BY day DESC,item DESC,label,description LIMIT 32;", new() { ["campaign"]=campaign,["timeline"]=timeline,["subject"]=subject });
    }
}
