using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static void ApplyWitnessConfirmationSchema(ReignDbConnection c)
        {
            ReignDatabase.ExecuteSql(c, @"ALTER TABLE witness_arrival_queue ADD COLUMN IF NOT EXISTS confirming_witness TEXT NOT NULL DEFAULT '';
ALTER TABLE witness_opinion_credits ADD COLUMN IF NOT EXISTS confirmed BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE witness_knowledge ADD COLUMN IF NOT EXISTS confirmation BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE witness_reactions ADD COLUMN IF NOT EXISTS confirmation BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE witness_reactions ADD COLUMN IF NOT EXISTS judged_base INTEGER;
DO $$ DECLARE old_key name; BEGIN
 IF EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='witness_knowledge'::regclass AND contype='p' AND cardinality(conkey)=4) THEN
  ALTER TABLE witness_knowledge DROP CONSTRAINT witness_knowledge_pkey;
  ALTER TABLE witness_knowledge ADD PRIMARY KEY(timeline_id,incident_no,version,observer_id,confirmation);
 END IF;
 SELECT conname INTO old_key FROM pg_constraint WHERE conrelid='witness_reactions'::regclass AND contype='u'
  AND pg_get_constraintdef(oid)='UNIQUE (timeline_id, incident_no, version, observer_id, subject_id)';
 IF old_key IS NOT NULL THEN
  EXECUTE format('ALTER TABLE witness_reactions DROP CONSTRAINT %I',old_key);
  ALTER TABLE witness_reactions ADD CONSTRAINT witness_reaction_per_hearing UNIQUE(timeline_id,incident_no,version,observer_id,subject_id,confirmation);
 END IF;
END $$;
CREATE TABLE IF NOT EXISTS witness_confirmation_attempts(
 timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, intent_id BIGINT NOT NULL REFERENCES witness_delivery_intents(intent_id),
 world_time DOUBLE PRECISION NOT NULL, initial_witness TEXT NOT NULL, independent_witness TEXT NOT NULL,
 chance DOUBLE PRECISION NOT NULL, roll DOUBLE PRECISION NOT NULL, due_time DOUBLE PRECISION NOT NULL,
 PRIMARY KEY(timeline_id,intent_id));
CREATE INDEX IF NOT EXISTS ix_confirmation_attempt_intent ON witness_confirmation_attempts(intent_id,timeline_id);
CREATE TABLE IF NOT EXISTS witness_confirmation_results(
 timeline_id TEXT NOT NULL, seq BIGINT NOT NULL, intent_id BIGINT NOT NULL REFERENCES witness_delivery_intents(intent_id),
 world_time DOUBLE PRECISION NOT NULL, independent_witness TEXT NOT NULL, outcome TEXT NOT NULL,
 PRIMARY KEY(timeline_id,intent_id));
CREATE INDEX IF NOT EXISTS ix_confirmation_result_intent ON witness_confirmation_results(intent_id,timeline_id);
CREATE TABLE IF NOT EXISTS witness_visit_obligations(incident_no BIGINT NOT NULL REFERENCES witness_incidents(incident_no),
 observer_id TEXT NOT NULL,obligation_id TEXT NOT NULL,PRIMARY KEY(incident_no,observer_id));
CREATE INDEX IF NOT EXISTS ix_witness_promisor_day ON obligations(owed_by,created_day)
 WHERE status IN ('active','open','unresolved','pending');");
            if (HasWitnessOpinionPolicy(c)) InstallWitnessOpinionHooks(c);
        }

        internal static void RecordVisitObligations(ReignDbConnection c,long incident,Dictionary<string,string> obligations) =>
            ReignDatabase.ExecuteSql(c,@"INSERT INTO witness_visit_obligations(incident_no,observer_id,obligation_id)
SELECT $incident,person,obligation FROM jsonb_each_text(CAST($terms AS jsonb)) m(person,obligation);",
                new(){["incident"]=incident,["terms"]=Json.Serialize(obligations)});

        // Organic first-version reports have exactly one elected source. A person who
        // merely passed it on, or heard an official proclamation, cannot be a second source.
        internal static List<Dictionary<string,object>> ConfirmationWitnesses(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,WitnessScope+@", origin AS (
 SELECT g.observer_id FROM witness_gossip_rolls g JOIN visible v ON v.owner=g.timeline_id AND g.seq<=v.through_seq
 WHERE g.incident_no=$incident AND g.version=1 AND g.selected=1)
SELECT k.observer_id,origin.observer_id AS initial_witness,k.gossip_inclination,
 COALESCE(CASE WHEN b.hero_a_id=k.observer_id THEN b.affinity_a_to_b ELSE b.affinity_b_to_a END,0) AS bond
FROM origin JOIN witness_knowledge k ON k.incident_no=$incident AND k.version=1
JOIN visible v ON v.owner=k.timeline_id AND k.seq<=v.through_seq
JOIN witness_incidents i ON i.incident_no=k.incident_no
LEFT JOIN relationship_pair_chemistry b ON (b.hero_a_id=k.observer_id AND b.hero_b_id=$recipient)
 OR (b.hero_b_id=k.observer_id AND b.hero_a_id=$recipient)
WHERE k.route='witness' AND k.evidence='firsthand' AND k.protective_silence=0 AND i.evidence='firsthand'
 AND i.conduct<>'public_accusation' AND k.observer_id NOT IN (origin.observer_id,$recipient,$sender,i.author_id)
 AND NOT EXISTS (SELECT 1 FROM witness_versions z JOIN visible vz ON vz.owner=z.timeline_id AND z.seq<=vz.through_seq
   WHERE z.incident_no=k.incident_no AND z.version>1 AND z.reason IN ('correction','mitigated','retracted'))
 AND NOT EXISTS (SELECT 1 FROM witness_knowledge newer JOIN visible vn ON vn.owner=newer.timeline_id AND newer.seq<=vn.through_seq
   WHERE newer.incident_no=k.incident_no AND newer.observer_id IN (k.observer_id,$recipient) AND newer.version>1)
ORDER BY k.gossip_inclination DESC,k.observer_id LIMIT 50;",p);

        internal static void TryScheduleWitnessConfirmation(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"WITH added AS (
INSERT INTO witness_confirmation_attempts(timeline_id,seq,intent_id,world_time,initial_witness,independent_witness,chance,roll,due_time)
VALUES($timeline,$seq,$intent,$time,$origin,$confirming,$confirmChance,$confirmDraw,$confirmDue)
ON CONFLICT DO NOTHING RETURNING intent_id)
INSERT INTO witness_arrival_queue(timeline_id,intent_id,ready_time,confirming_witness)
SELECT $timeline,intent_id,$confirmDue,$confirming FROM added WHERE $confirmDraw<$confirmChance;",p);

        internal static bool LearnWitnessConfirmation(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,WitnessScope+@"INSERT INTO witness_knowledge(incident_no,timeline_id,seq,version,observer_id,
world_time,learned_from,route,evidence,protective_silence,silence_chance,silence_roll,gossip_inclination,confirmation)
SELECT $incident,$timeline,$seq,$version,$recipient,$time,$confirming,'corroboration','corroborated',k.protective_silence,
 k.silence_chance,k.silence_roll,k.gossip_inclination,TRUE FROM witness_knowledge k JOIN visible v ON v.owner=k.timeline_id AND k.seq<=v.through_seq
WHERE k.incident_no=$incident AND k.version=$version AND k.observer_id=$recipient AND k.evidence='credible_report'
 AND NOT EXISTS (SELECT 1 FROM witness_knowledge prior JOIN visible vp ON vp.owner=prior.timeline_id AND prior.seq<=vp.through_seq
   WHERE prior.incident_no=$incident AND prior.version=$version AND prior.observer_id=$recipient AND prior.confirmation)
LIMIT 1 ON CONFLICT DO NOTHING RETURNING observer_id;",p).Count==1;

        internal static List<Dictionary<string,object>> OriginalWitnessStakes(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,WitnessScope+@"SELECT r.observer_id,r.subject_id,r.stake,r.temperament,r.judged_base
FROM witness_reactions r JOIN visible v ON v.owner=r.timeline_id AND r.seq<=v.through_seq
WHERE r.incident_no=$incident AND r.version=$version AND r.observer_id=$recipient AND NOT r.confirmation;",p);

        internal static void FinishWitnessConfirmation(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.ExecuteSql(c,@"INSERT INTO witness_confirmation_results(timeline_id,seq,intent_id,world_time,independent_witness,outcome)
VALUES($timeline,$seq,$intent,$time,$confirming,$outcome) ON CONFLICT DO NOTHING;
DELETE FROM witness_arrival_queue WHERE timeline_id=$timeline AND intent_id=$intent AND confirming_witness=$confirming;",p);
    }
}
