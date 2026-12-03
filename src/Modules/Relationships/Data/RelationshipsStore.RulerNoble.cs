using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class RelationshipsStore
    {
        internal static void ApplyRulerWeekSchema(ReignDbConnection c) =>
            ReignDatabase.ExecuteSql(c, @"CREATE TABLE IF NOT EXISTS ruler_noble_week_inputs(
timeline_id TEXT NOT NULL,seq BIGINT NOT NULL,week_key INTEGER NOT NULL,days_per_week INTEGER NOT NULL,
source_day INTEGER NOT NULL,pairs_json TEXT NOT NULL,PRIMARY KEY(timeline_id,days_per_week,week_key));
CREATE TABLE IF NOT EXISTS ruler_noble_rolls(timeline_id TEXT NOT NULL,seq BIGINT NOT NULL,week_key INTEGER NOT NULL,
days_per_week INTEGER NOT NULL,world_day INTEGER NOT NULL,ruler_id TEXT NOT NULL,noble_id TEXT NOT NULL,
observer_id TEXT NOT NULL,target_id TEXT NOT NULL,mbti_chance INT NOT NULL,political_basis TEXT NOT NULL,political_score DOUBLE PRECISION NOT NULL,
chance INT NOT NULL,roll INT NOT NULL,sides INT NOT NULL,requested INT NOT NULL,prior_affinity INT NOT NULL,applied INT NOT NULL,
PRIMARY KEY(timeline_id,days_per_week,week_key,observer_id,target_id));
CREATE INDEX IF NOT EXISTS ix_ruler_noble_roll_time ON ruler_noble_rolls(timeline_id,world_day,observer_id);");

        internal static Dictionary<string, object> ReadRulerWeek(ReignDbConnection c, string timeline, int day, bool loadPairs = false) =>
            ReignDatabase.QuerySql(c, ReputationStore.WitnessScope + @"SELECT w.week_key,w.days_per_week,w.source_day,
CASE WHEN $load AND w.source_day=$day THEN w.pairs_json ELSE '[]' END AS pairs_json FROM ruler_noble_week_inputs w
JOIN visible v ON v.owner=w.timeline_id AND v.through_seq>=w.seq
WHERE w.source_day<=$day AND w.week_key=FLOOR(CAST($day AS numeric)/w.days_per_week)
ORDER BY w.source_day LIMIT 1;", new() { ["timeline"] = timeline, ["day"] = day, ["load"] = loadPairs }).FirstOrDefault();

        internal static void SaveRulerWeek(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO ruler_noble_week_inputs(timeline_id,seq,week_key,days_per_week,source_day,pairs_json)
VALUES($timeline,$seq,$week,$days,$day,$pairs) ON CONFLICT DO NOTHING;", p);

        internal static bool WeekHasRulerRolls(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.QuerySql(c, ReputationStore.WitnessScope + @"SELECT 1 FROM ruler_noble_rolls r
JOIN visible v ON v.owner=r.timeline_id AND v.through_seq>=r.seq
WHERE r.days_per_week=$days AND r.week_key=$week LIMIT 1;", p).Count != 0;

        internal static void InsertRulerRolls(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.ExecuteSql(c, @"INSERT INTO ruler_noble_rolls(timeline_id,seq,week_key,days_per_week,world_day,ruler_id,noble_id,
observer_id,target_id,mbti_chance,political_basis,political_score,chance,roll,sides,requested,prior_affinity,applied)
SELECT $timeline,$seq,$week,$days,$day,r.ruler,r.noble,r.observer,r.target,r.mbti,r.basis,r.score,r.chance,r.roll,r.sides,r.requested,r.prior,r.applied
FROM jsonb_to_recordset(CAST($rolls AS jsonb)) AS r(ruler text,noble text,observer text,target text,mbti int,basis text,score double precision,
chance int,roll int,sides int,requested int,prior int,applied int);", p);

        internal static Dictionary<string, object> ReadCourtRuleTotals(ReignDbConnection c, Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c, ReputationStore.WitnessScope + @"SELECT
(SELECT COUNT(*) FROM ruler_noble_rolls r JOIN visible v ON v.owner=r.timeline_id AND r.seq<=v.through_seq
 WHERE r.world_day BETWEEN $from AND $to) AS weekly_rolls,
(SELECT COUNT(*) FROM ruler_noble_rolls r JOIN visible v ON v.owner=r.timeline_id AND r.seq<=v.through_seq
 WHERE r.world_day BETWEEN $from AND $to AND r.political_basis='missing') AS missing_politics,
(SELECT COUNT(*) FROM court_attention_rolls r JOIN visible v ON v.owner=r.timeline_id AND r.seq<=v.through_seq
 WHERE r.world_day BETWEEN $from AND $to) AS attention_rolls,
(SELECT COUNT(*) FROM court_attention_rolls r JOIN visible v ON v.owner=r.timeline_id AND r.seq<=v.through_seq
 WHERE r.world_day BETWEEN $from AND $to AND r.actual<0) AS attention_losses;", p).Single();

        internal static List<Dictionary<string, object>> ReadCourtRuleReceipts(ReignDbConnection c, Dictionary<string,object> p, bool weekly)
        {
            string select = weekly
                ? "SELECT r.world_day,r.observer_id,r.target_id,r.week_key,r.political_basis,r.political_score,r.mbti_chance,r.chance,r.roll,r.requested,r.applied,r.prior_affinity FROM ruler_noble_rolls r"
                : "SELECT r.world_day,r.observer_id,r.target_id,r.exchange_id,r.jealousy,r.ambition,r.last_contact,r.neglect,r.chance,r.draw,r.requested,r.actual FROM court_attention_rolls r";
            string outcome = weekly ? "r.applied" : "r.actual";
            return ReignDatabase.QuerySql(c, ReputationStore.WitnessScope + select + @"
 JOIN visible v ON v.owner=r.timeline_id AND r.seq<=v.through_seq WHERE r.world_day BETWEEN $from AND $to
 AND ($observer='' OR r.observer_id=$observer OR r.target_id=$observer)
 AND ($result='' OR (CASE WHEN " + outcome + ">0 THEN 'gain' WHEN " + outcome + @"<0 THEN 'loss' ELSE 'zero_change' END)=$result)
 ORDER BY r.world_day DESC,r.seq DESC,r.observer_id,r.target_id," + (weekly ? "r.week_key" : "r.exchange_id") +
                " LIMIT $limit OFFSET $offset;", p);
        }

        internal static List<Dictionary<string, object>> ApplyRulerPairChanges(ReignDbConnection c, Dictionary<string, object> p) =>
            ReignDatabase.QuerySql(c, @"UPDATE relationship_pair_chemistry t SET affinity_a_to_b=r.ab,affinity_b_to_a=r.ba,
effective_affinity_a_to_b=r.eab,effective_affinity_b_to_a=r.eba,tag_a_to_b=r.tagab,tag_b_to_a=r.tagba,
state_revision=t.state_revision+1,last_day=GREATEST(t.last_day,$day),updated_ts=$ts
FROM jsonb_to_recordset(CAST($changes AS jsonb)) AS r(pair text,ab int,ba int,eab int,eba int,tagab text,tagba text,revision bigint)
WHERE t.pair_key=r.pair AND t.state_revision=r.revision RETURNING t.*;", p);
    }
}
