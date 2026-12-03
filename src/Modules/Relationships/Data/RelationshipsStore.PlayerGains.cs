using System.Collections.Generic;

namespace ReignBetaServer
{
    internal static partial class RelationshipsStore
    {
        internal static void ApplyNativePlayerAwardSchema(ReignDbConnection c) =>
            ReignDatabase.ExecuteSql(c,@"CREATE TABLE IF NOT EXISTS native_player_relation_receipts (
timeline_id TEXT NOT NULL,seq BIGINT NOT NULL,event_id TEXT NOT NULL,observer_id TEXT NOT NULL,player_id TEXT NOT NULL,
world_time DOUBLE PRECISION NOT NULL,native_before INTEGER NOT NULL,native_after INTEGER NOT NULL,
requested INTEGER NOT NULL,applied INTEGER NOT NULL,PRIMARY KEY(timeline_id,event_id));
CREATE INDEX IF NOT EXISTS ix_native_player_relation_event ON native_player_relation_receipts(event_id,timeline_id);
CREATE INDEX IF NOT EXISTS ix_native_player_relation_day ON native_player_relation_receipts(timeline_id,world_time DESC,seq DESC);");

        internal static bool NativePlayerAwardRecorded(ReignDbConnection c,string timeline,string eventId) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope+@"SELECT 1 FROM native_player_relation_receipts r JOIN visible v
ON v.owner=r.timeline_id AND r.seq<=v.through_seq WHERE r.event_id=$event LIMIT 1;",new(){["timeline"]=timeline,["event"]=eventId}).Count>0;

        internal static void RecordNativePlayerAward(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"INSERT INTO native_player_relation_receipts(timeline_id,seq,event_id,observer_id,player_id,
 world_time,native_before,native_after,requested,applied) VALUES($timeline,$seq,$event,$observer,$player,$time,$before,$after,$requested,$applied);",p);

        internal static List<Dictionary<string,object>> ReadNativePlayerAwards(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,ReputationStore.WitnessScope+@"SELECT r.event_id,r.observer_id,r.player_id,r.world_time,
 r.native_before,r.native_after,r.requested,r.applied FROM native_player_relation_receipts r JOIN visible v ON v.owner=r.timeline_id
AND r.seq<=v.through_seq WHERE r.world_time>=$from AND r.world_time<($to+1) ORDER BY r.world_time DESC,r.seq DESC LIMIT 20;",p);

        // A claim already in flight cannot certify the native slot after another award.
        internal static void RecheckNativeAwardProjection(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"WITH pending AS (
UPDATE relationship_pair_chemistry x SET native_action_pending=1,native_action_id='native_target:'||x.pair_key
WHERE x.pair_key=$pair AND (x.projected_native_relation<>$after OR x.native_action_pending=1 OR
EXISTS(SELECT 1 FROM relationship_native_targets t WHERE t.pair_key=x.pair_key))
RETURNING x.pair_key,x.hero_a_id,x.hero_b_id,x.projected_native_relation)
INSERT INTO relationship_native_targets(pair_key,hero_a_id,hero_b_id,target_relation,observed_relation,status,world_day,
 last_sync_day,attempt_count,claimed_ts,last_error,updated_ts,revision,requires_observation)
SELECT pair_key,hero_a_id,hero_b_id,projected_native_relation,$after,'pending',$time,-1000,0,0,'',$ts,1,1 FROM pending
ON CONFLICT(pair_key) DO UPDATE SET target_relation=excluded.target_relation,observed_relation=excluded.observed_relation,
status='pending',world_day=excluded.world_day,attempt_count=0,claimed_ts=0,last_error='',updated_ts=excluded.updated_ts,
revision=relationship_native_targets.revision+1,requires_observation=1;",p);

        internal static void ApplyPlayerRelationshipGainSchema(ReignDbConnection connection)
        {
            ReignDatabase.ExecuteSql(connection, @"CREATE TABLE IF NOT EXISTS player_relationship_gain_receipts (
source_id TEXT PRIMARY KEY, timeline_id TEXT NOT NULL, observer_id TEXT NOT NULL,
player_id TEXT NOT NULL, world_day INTEGER NOT NULL, world_time REAL NOT NULL, source TEXT NOT NULL,
requested_gain INTEGER NOT NULL, budgeted_gain INTEGER NOT NULL, applied_gain INTEGER NOT NULL,
prior_affinity INTEGER NOT NULL, prior_applied_gain INTEGER NOT NULL, daily_allowance INTEGER NOT NULL,
used_large_gain INTEGER NOT NULL CHECK(used_large_gain IN (0, 1)),
CHECK(requested_gain > 0 AND applied_gain >= 0 AND applied_gain <= budgeted_gain AND budgeted_gain <= requested_gain));
CREATE INDEX IF NOT EXISTS idx_player_relationship_gain_direction
    ON player_relationship_gain_receipts(observer_id,player_id,world_day);
CREATE INDEX IF NOT EXISTS idx_player_relationship_gain_diagnostic
    ON player_relationship_gain_receipts(world_day DESC,world_time DESC,source_id);
CREATE TABLE IF NOT EXISTS player_relationship_gain_inheritance (
timeline_id TEXT NOT NULL, source_id TEXT NOT NULL REFERENCES player_relationship_gain_receipts(source_id) ON DELETE CASCADE,
PRIMARY KEY(timeline_id,source_id));");
        }

        private const string PlayerGainInScope = @"(r.timeline_id=$timeline OR EXISTS
(SELECT 1 FROM player_relationship_gain_inheritance i WHERE i.timeline_id=$timeline AND i.source_id=r.source_id))";

        internal static List<Dictionary<string, object>> ReadPlayerGainTotals(ReignDbConnection connection, Dictionary<string, object> p)
            => ReignDatabase.QuerySql(connection, @"SELECT COALESCE(SUM(applied_gain),0) AS gain,
COALESCE(MAX(CASE WHEN used_large_gain=1 THEN daily_allowance ELSE 0 END),0) AS large_allowance
FROM player_relationship_gain_receipts r WHERE observer_id=$observer AND player_id=$player
AND world_day=$day AND " + PlayerGainInScope + ";", p);

        internal static bool HasDirectPlayerGain(ReignDbConnection connection, string timeline, string id,
            string cause, string observer, string player, int day)
            => ReignDatabase.QuerySql(connection, @"SELECT 1 FROM player_relationship_gain_receipts WHERE source_id=$id
UNION ALL SELECT 1 FROM player_relationship_gain_receipts r
JOIN player_relationship_gain_inheritance i ON i.source_id=r.source_id AND i.timeline_id=$timeline
WHERE r.observer_id=$observer AND r.player_id=$player AND r.world_day=$day AND r.source_id=$cause || r.timeline_id
LIMIT 1;", new Dictionary<string, object> { ["id"] = id, ["timeline"] = timeline, ["cause"] = cause,
                    ["observer"] = observer.ToLowerInvariant(), ["player"] = player.ToLowerInvariant(), ["day"] = day }).Count != 0;

        internal static void RecordPlayerGain(ReignDbConnection connection, Dictionary<string, object> p)
            => ReignDatabase.ExecuteSql(connection, @"INSERT INTO player_relationship_gain_receipts
(source_id,timeline_id,observer_id,player_id,world_day,world_time,source,requested_gain,budgeted_gain,applied_gain,
 prior_affinity,prior_applied_gain,daily_allowance,used_large_gain)
VALUES($id,$timeline,$observer,$player,$day,$worldTime,$source,$requested,$budgeted,$applied,$prior,$previous,$allowance,$large);", p);

        internal static List<Dictionary<string, object>> ReadPlayerGainDiagnosticTotals(ReignDbConnection connection, Dictionary<string, object> p)
            => ReignDatabase.QuerySql(connection, @"SELECT COUNT(*) AS decisions,
COALESCE(SUM(CASE WHEN requested_gain>budgeted_gain THEN 1 ELSE 0 END),0) AS reduced,
COALESCE(SUM(CASE WHEN budgeted_gain>applied_gain THEN 1 ELSE 0 END),0) AS capacity_limited,
COALESCE(SUM(used_large_gain),0) AS major FROM player_relationship_gain_receipts r
WHERE world_day BETWEEN $from AND $to AND " + PlayerGainInScope + ";", p);

        internal static List<Dictionary<string, object>> ReadRecentPlayerGains(ReignDbConnection connection, Dictionary<string, object> p)
            => ReignDatabase.QuerySql(connection, @"SELECT source_id,timeline_id,observer_id,player_id,world_day,source,
requested_gain,budgeted_gain,applied_gain,prior_affinity,prior_applied_gain,daily_allowance,used_large_gain
FROM player_relationship_gain_receipts r WHERE world_day BETWEEN $from AND $to AND " + PlayerGainInScope
                + " ORDER BY world_day DESC,world_time DESC,source_id LIMIT 20;", p);

        // Materialize only receipt identities from the verified physical checkpoint. Later
        // writes to a retained parent (including the same day) cannot enter its child's budget.
        internal static void InheritPlayerGainsAtFork(ReignDbConnection connection, ReignDbTransaction transaction,
            string parent, string child, double savedTime, int savedDay)
            => ReignDatabase.ExecuteSql(connection, @"INSERT INTO player_relationship_gain_inheritance(timeline_id,source_id)
SELECT $child,r.source_id FROM player_relationship_gain_receipts r WHERE r.world_day BETWEEN $from AND $to
AND r.world_time <= $time AND " + PlayerGainInScope + " ON CONFLICT DO NOTHING;",
                new Dictionary<string, object> { ["child"] = child, ["timeline"] = parent,
                    ["from"] = savedDay - 29, ["to"] = savedDay, ["time"] = savedTime }, transaction);
    }
}
