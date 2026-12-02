using System.Collections.Generic;

namespace ReignBetaServer
{
    internal static partial class RelationshipsStore
    {
        internal static void ApplyDisclosureSchema(ReignDbConnection connection)
        {
            RelationshipsSchema.CreateRelationshipPairChemistry(connection);
            ReignDatabase.ExecuteSql(connection, @"CREATE TABLE IF NOT EXISTS relationship_contact_days (
 timeline_id TEXT NOT NULL, pair_key TEXT NOT NULL, world_day INTEGER NOT NULL,
 first_time DOUBLE PRECISION NOT NULL, source_id TEXT NOT NULL, shared_party INTEGER NOT NULL DEFAULT 0,
 PRIMARY KEY(timeline_id,pair_key,world_day));
CREATE TABLE IF NOT EXISTS relationship_bond_events (
 timeline_id TEXT NOT NULL, pair_key TEXT NOT NULL, source_id TEXT NOT NULL, world_time DOUBLE PRECISION NOT NULL,
 recorded_ts BIGINT NOT NULL, development TEXT NOT NULL, player_turn TEXT NOT NULL, npc_turn TEXT NOT NULL,
 PRIMARY KEY(timeline_id,pair_key,source_id));
CREATE INDEX IF NOT EXISTS relationship_bond_latest ON relationship_bond_events(timeline_id,pair_key,world_time DESC,recorded_ts DESC,source_id DESC);");
            // Older accepted, in-person exchanges can prove familiarity. A legacy
            // transcript, a one-sided greeting or a remembered name cannot.
            if (ReignDatabase.QuerySql(connection,@"SELECT 1 WHERE to_regclass('conversation_accepted_units') IS NOT NULL
 AND to_regclass('conversation_turns') IS NOT NULL AND to_regclass('conversation_sessions') IS NOT NULL;").Count==0) return;
            ReignDatabase.ExecuteSql(connection, @"INSERT INTO relationship_contact_days(timeline_id,pair_key,world_day,first_time,source_id)
 SELECT DISTINCT ON (timeline,pair,contact_day) timeline,pair,contact_day,at_time,source FROM (
  SELECT COALESCE(NULLIF(n.payload_json::jsonb->>'timelineId',''),'main') timeline,
   CASE WHEN lower(s.npc_id) COLLATE ""C"" < lower(s.player_id) COLLATE ""C""
    THEN s.npc_id||'|'||s.player_id ELSE s.player_id||'|'||s.npc_id END pair,
   floor(n.world_day)::integer AS contact_day,n.world_day AS at_time,u.unit_id AS source
  FROM conversation_accepted_units u JOIN conversation_turns n ON n.event_id=u.unit_id AND n.role='npc'
  JOIN conversation_sessions s ON s.session_id=n.session_id
  JOIN conversation_turns p ON p.session_id=n.session_id AND p.exchange_id=n.exchange_id AND p.role='player'
  WHERE s.legacy_inferred=0 AND n.channel IN ('in_person','private_whisper') AND p.channel=n.channel
   AND n.status='active' AND p.status='active' AND n.speaker_id=s.npc_id AND p.speaker_id=s.player_id
   AND n.speaker_id<>p.speaker_id AND s.npc_id<>'' AND s.player_id<>'' AND p.event_id=n.event_id
   AND n.world_day>=0 AND n.world_day=p.world_day AND trim(n.text)<>'' AND trim(p.text)<>''
   AND u.receipt_json::jsonb->>'ok'='true' AND u.receipt_json::jsonb->>'status'='committed'
   AND COALESCE(u.receipt_json::jsonb->>'outputContract','')<>'ollama_delimited_speech'
   AND u.receipt_json::jsonb->'sourceIds' @> jsonb_build_array(n.turn_id,p.turn_id)
   AND jsonb_array_length(n.participants_json::jsonb)=2
 ) verified ORDER BY timeline,pair,contact_day,at_time,source ON CONFLICT DO NOTHING;");
        }

        internal static void RecordContactDay(ReignDbConnection c, Dictionary<string, object> args) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO relationship_contact_days(timeline_id,pair_key,world_day,first_time,source_id,shared_party)
 VALUES($timeline,$pair,$day,$time,$source,$party) ON CONFLICT(timeline_id,pair_key,world_day) DO UPDATE
 SET shared_party=1 WHERE excluded.shared_party=1 AND relationship_contact_days.shared_party=0;", args);

        internal static void RecordBondDevelopment(ReignDbConnection c, Dictionary<string, object> args) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO relationship_bond_events
 (timeline_id,pair_key,source_id,world_time,recorded_ts,development,player_turn,npc_turn)
 SELECT $timeline,$pair,$source,$time,$ts,$development,$playerTurn,$npcTurn
 WHERE $development<>'withdrawn_affection' OR (SELECT development FROM relationship_bond_events
 WHERE timeline_id=$timeline AND pair_key=$pair ORDER BY world_time DESC,recorded_ts DESC,source_id DESC LIMIT 1)='mutual_affection'
 ON CONFLICT DO NOTHING;", args);

        internal static List<Dictionary<string, object>> ReadDisclosureAudience(ReignDbConnection c,
            string timeline, string owner, IReadOnlyList<string> audience, double asOf)
        {
            var pairs = new List<Dictionary<string,object>>();
            foreach (string id in audience)
                pairs.Add(new Dictionary<string,object> { ["id"] = id, ["pair"] = RelationshipsService.AmbientPairKey(owner,id) });
            return ReignDatabase.QuerySql(c, @"SELECT a.id,
 COALESCE(CASE WHEN p.hero_a_id=$owner THEN p.affinity_a_to_b ELSE p.affinity_b_to_a END,0) AS direct_affinity,
 d.contact_days,d.first_day,d.party_days,b.development
 FROM jsonb_to_recordset(CAST($list AS jsonb)) AS a(id text,pair text)
 LEFT JOIN relationship_pair_chemistry p ON p.pair_key=a.pair
 CROSS JOIN LATERAL (SELECT COUNT(*) AS contact_days,MIN(world_day) AS first_day,
 COUNT(*) FILTER(WHERE shared_party=1) AS party_days FROM relationship_contact_days
 WHERE timeline_id=$timeline AND pair_key=a.pair AND first_time<=$asOf) d
 LEFT JOIN LATERAL (SELECT development FROM relationship_bond_events WHERE timeline_id=$timeline
 AND pair_key=a.pair AND world_time<=$asOf ORDER BY world_time DESC,recorded_ts DESC,source_id DESC LIMIT 1) b ON TRUE;",
                new Dictionary<string,object> { ["timeline"]=timeline, ["owner"]=owner, ["list"]=Json.Serialize(pairs), ["asOf"]=asOf });
        }

        internal static void InheritDisclosureAtFork(ReignDbConnection c, ReignDbTransaction tx, string parent, string child, double time) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO relationship_contact_days(timeline_id,pair_key,world_day,first_time,source_id,shared_party)
 SELECT $child,pair_key,world_day,first_time,source_id,shared_party FROM relationship_contact_days
 WHERE timeline_id=$parent AND first_time<=$time ON CONFLICT DO NOTHING;
 INSERT INTO relationship_bond_events(timeline_id,pair_key,source_id,world_time,recorded_ts,development,player_turn,npc_turn)
 SELECT $child,pair_key,source_id,world_time,recorded_ts,development,player_turn,npc_turn FROM relationship_bond_events
 WHERE timeline_id=$parent AND world_time<=$time ON CONFLICT DO NOTHING;",
                new Dictionary<string,object> { ["parent"]=parent, ["child"]=child, ["time"]=time }, tx);
    }
}
