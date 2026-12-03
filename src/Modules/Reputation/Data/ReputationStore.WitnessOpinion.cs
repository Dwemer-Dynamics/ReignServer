using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static void ApplyWitnessOpinionSchema(ReignDbConnection connection) =>
            ReignDatabase.ExecuteSql(connection, @"ALTER TABLE witness_incidents ADD COLUMN IF NOT EXISTS policy_version INTEGER NOT NULL DEFAULT 0;
CREATE TABLE IF NOT EXISTS witness_opinion_directions (
 observer_id TEXT NOT NULL, subject_id TEXT NOT NULL, pair_key TEXT NOT NULL, initial_direct INTEGER NOT NULL,
 last_direct INTEGER NOT NULL, effective INTEGER NOT NULL, position BIGINT NOT NULL DEFAULT 0,
 revision BIGINT NOT NULL DEFAULT 0, last_news_day DOUBLE PRECISION NOT NULL DEFAULT 0,
 PRIMARY KEY(observer_id,subject_id), CHECK(observer_id<>subject_id), CHECK(effective BETWEEN -100 AND 100));
CREATE INDEX IF NOT EXISTS ix_witness_opinion_pair ON witness_opinion_directions(pair_key);
CREATE TABLE IF NOT EXISTS witness_opinion_steps (
 observer_id TEXT NOT NULL, subject_id TEXT NOT NULL, position BIGINT NOT NULL, incident_no BIGINT,
 version INTEGER NOT NULL, credit INTEGER NOT NULL, shift INTEGER NOT NULL DEFAULT 0,
 low_bound INTEGER NOT NULL DEFAULT -100, high_bound INTEGER NOT NULL DEFAULT 100,
 PRIMARY KEY(observer_id,subject_id,position), CHECK(low_bound<=high_bound));
CREATE INDEX IF NOT EXISTS ix_witness_opinion_source ON witness_opinion_steps(observer_id,subject_id,incident_no,position DESC);
CREATE TABLE IF NOT EXISTS witness_opinion_credits (
 observer_id TEXT NOT NULL, subject_id TEXT NOT NULL, incident_no BIGINT NOT NULL, version INTEGER NOT NULL,
 desired INTEGER NOT NULL, PRIMARY KEY(observer_id,subject_id,incident_no));");

        // Save Sync copies physical tables and indexes. On cold open after a restore
        // the campaign marker is present, but PostgreSQL functions and triggers may need rebuilding.
        internal static void RestoreWitnessOpinionHooks(ReignDbConnection connection)
        {
            if (!HasWitnessOpinionPolicy(connection)) return;
            InstallWitnessOpinionHooks(connection);
        }

        internal static bool HasWitnessOpinionPolicy(ReignDbConnection connection) =>
            ReignDatabase.QuerySql(connection, "SELECT 1 FROM schema_meta WHERE key='witness_opinion_policy' AND value='1';").Count != 0;

        internal static void InstallWitnessOpinionHooks(ReignDbConnection connection)
        {
            if (ReignDatabase.QuerySql(connection, @"SELECT 1 WHERE to_regprocedure('reign_witness_credit(text,text,text,bigint,integer,integer,double precision,boolean)') IS NOT NULL
AND 2=(SELECT COUNT(*) FROM pg_trigger WHERE tgrelid=to_regclass('relationship_pair_chemistry') AND tgenabled='O'
 AND tgname IN ('witness_opinion_prepare','witness_opinion_direct'));").Count != 0) return;

            ReignDatabase.ExecuteSql(connection, OpinionDirectFunctions);
            ReignDatabase.ExecuteSql(connection, OpinionCreditFunction);
            ReignDatabase.ExecuteSql(connection, @"DROP TRIGGER IF EXISTS witness_opinion_prepare ON relationship_pair_chemistry;
CREATE TRIGGER witness_opinion_prepare BEFORE INSERT OR UPDATE OF affinity_a_to_b,affinity_b_to_a,
social_modifier_a_to_b,social_modifier_b_to_a,effective_affinity_a_to_b,effective_affinity_b_to_a
ON relationship_pair_chemistry FOR EACH ROW EXECUTE FUNCTION reign_witness_prepare_pair();
DROP TRIGGER IF EXISTS witness_opinion_direct ON relationship_pair_chemistry;
CREATE TRIGGER witness_opinion_direct AFTER INSERT OR UPDATE OF affinity_a_to_b,affinity_b_to_a
ON relationship_pair_chemistry FOR EACH ROW EXECUTE FUNCTION reign_witness_accept_pair();");
        }

        // Caller holds the campaign restore fence and a transaction. The receipt is
        // the verified rollback checkpoint selected by the conversion coordinator.
        internal static void RecordWitnessPolicyActivation(ReignDbConnection c, string timeline, string checkpoint)
        {
            if (string.IsNullOrWhiteSpace(checkpoint)) throw new ArgumentException("A rollback checkpoint is required.",nameof(checkpoint));
            var p = new Dictionary<string,object> { ["timeline"]=timeline, ["checkpoint"]=checkpoint };
            ReignDatabase.ExecuteSql(c, "INSERT INTO witness_streams(timeline_id,head) VALUES($timeline,0) ON CONFLICT DO NOTHING;", p);
            ReignDatabase.QuerySql(c, "SELECT head FROM witness_streams WHERE timeline_id=$timeline FOR UPDATE;", p);
            var prior = ReignDatabase.QuerySql(c, WitnessScope + @"SELECT m.checkpoint_receipt FROM witness_policy_markers m
JOIN visible v ON v.owner=m.timeline_id AND m.seq<=v.through_seq WHERE m.policy_version=1 LIMIT 1;", p).FirstOrDefault();
            if (prior != null)
            {
                if (!string.Equals((string)prior["checkpoint_receipt"],checkpoint,StringComparison.Ordinal))
                    throw new InvalidOperationException("The visible witness policy is bound to another rollback checkpoint.");
                return;
            }
            p["seq"]=NextWitnessSequence(c,p);
            ReignDatabase.ExecuteSql(c,@"INSERT INTO witness_policy_markers(timeline_id,seq,policy_version,checkpoint_receipt)
VALUES($timeline,$seq,1,$checkpoint) ON CONFLICT DO NOTHING;
INSERT INTO schema_meta(key,value) VALUES('witness_opinion_policy','1') ON CONFLICT(key) DO UPDATE SET value=EXCLUDED.value;",p);
            InstallWitnessOpinionHooks(c);
        }

        internal static void AlignWitnessPolicyAfterVerifiedFork(ReignDbConnection c, string timeline)
        {
            bool visible = WitnessPolicyActive(c, timeline);
            bool installed = HasWitnessOpinionPolicy(c);
            if (visible)
            {
                if (!installed) ReignDatabase.ExecuteSql(c, @"INSERT INTO schema_meta(key,value) VALUES('witness_opinion_policy','1')
ON CONFLICT(key) DO UPDATE SET value=EXCLUDED.value;");
                InstallWitnessOpinionHooks(c);
            }
            else if (installed)
                ReignDatabase.ExecuteSql(c, @"DELETE FROM schema_meta WHERE key='witness_opinion_policy';
DROP TRIGGER IF EXISTS witness_opinion_prepare ON relationship_pair_chemistry;
DROP TRIGGER IF EXISTS witness_opinion_direct ON relationship_pair_chemistry;");
        }

        // BEFORE INSERT can run even on an upsert that becomes UPDATE. It only projects.
        // Only AFTER the database accepts a direct change may it extend a clamp segment.
        private const string OpinionDirectFunctions = @"
CREATE OR REPLACE FUNCTION reign_witness_prepare_pair() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE d record;
BEGIN
 NEW.effective_affinity_a_to_b := NEW.affinity_a_to_b;
 NEW.effective_affinity_b_to_a := NEW.affinity_b_to_a;
 FOR d IN SELECT observer_id,last_direct,effective FROM witness_opinion_directions WHERE pair_key=NEW.pair_key LOOP
  IF d.observer_id=NEW.hero_a_id THEN
   NEW.effective_affinity_a_to_b := GREATEST(-100,LEAST(100,d.effective+NEW.affinity_a_to_b-d.last_direct));
  ELSE
   NEW.effective_affinity_b_to_a := GREATEST(-100,LEAST(100,d.effective+NEW.affinity_b_to_a-d.last_direct));
  END IF;
 END LOOP;
 NEW.social_modifier_a_to_b := NEW.effective_affinity_a_to_b-NEW.affinity_a_to_b;
 NEW.social_modifier_b_to_a := NEW.effective_affinity_b_to_a-NEW.affinity_b_to_a;
 RETURN NEW;
END $$;
CREATE OR REPLACE FUNCTION reign_witness_accept_pair() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE d record; actual_direct integer; difference integer;
BEGIN
 IF TG_OP='UPDATE' THEN
  IF NEW.affinity_a_to_b=OLD.affinity_a_to_b AND NEW.affinity_b_to_a=OLD.affinity_b_to_a THEN RETURN NULL; END IF;
 END IF;
 FOR d IN SELECT * FROM witness_opinion_directions WHERE pair_key=NEW.pair_key ORDER BY observer_id FOR UPDATE LOOP
  actual_direct := CASE WHEN d.observer_id=NEW.hero_a_id THEN NEW.affinity_a_to_b ELSE NEW.affinity_b_to_a END;
  difference := actual_direct-d.last_direct;
  IF difference=0 THEN CONTINUE; END IF;
  UPDATE witness_opinion_steps SET
   low_bound=GREATEST(-100,LEAST(100,low_bound+difference)),
   high_bound=GREATEST(-100,LEAST(100,high_bound+difference)),
   shift=CASE WHEN GREATEST(-100,LEAST(100,low_bound+difference))=GREATEST(-100,LEAST(100,high_bound+difference))
     THEN 0 ELSE shift+difference END
   WHERE observer_id=d.observer_id AND subject_id=d.subject_id AND position=d.position;
  UPDATE witness_opinion_directions SET last_direct=actual_direct,
   effective=GREATEST(-100,LEAST(100,d.effective+difference)),revision=revision+1
   WHERE observer_id=d.observer_id AND subject_id=d.subject_id;
 END LOOP;
 RETURN NULL;
END $$;";

        // A stronger account contributes the difference where it was heard. On a correction,
        // remove this source's newest contributions first and fold every intervening direct segment.
        // Common deliveries append once. Only an actual correction rereads this direction's steps.
        private const string OpinionCreditFunction = @"
CREATE OR REPLACE FUNCTION reign_witness_credit(
 who text, about text, chemistry_pair text, source_no bigint, news_version integer, wanted integer, heard_day double precision, confirming boolean)
RETURNS TABLE(prior_credit integer, actual_change integer, disposition text) LANGUAGE plpgsql AS $$
DECLARE prior_version integer; prior integer; starting integer; current_value integer; old_value integer;
 current_position bigint; to_remove integer; removed integer; retained integer; extra integer; s record;
BEGIN
 SELECT x.version,x.desired INTO prior_version,prior FROM witness_opinion_credits x
 WHERE x.observer_id=who AND x.subject_id=about AND x.incident_no=source_no;
 prior := COALESCE(prior,0);
 IF news_version<COALESCE(prior_version,0) OR (news_version=prior_version AND NOT confirming) THEN
  RETURN QUERY SELECT prior,0,'known_version'::text; RETURN;
 END IF;
 IF wanted=0 AND prior=0 THEN RETURN QUERY SELECT 0,0,'zero_change'::text; RETURN; END IF;
 INSERT INTO witness_opinion_credits(observer_id,subject_id,incident_no,version,desired,confirmed) VALUES(who,about,source_no,news_version,wanted,confirming)
 ON CONFLICT(observer_id,subject_id,incident_no) DO UPDATE SET version=EXCLUDED.version,desired=EXCLUDED.desired,confirmed=EXCLUDED.confirmed
 WHERE witness_opinion_credits.version<EXCLUDED.version OR
  (witness_opinion_credits.version=EXCLUDED.version AND confirming AND NOT witness_opinion_credits.confirmed);
 IF NOT FOUND THEN RETURN QUERY SELECT prior,0,'known_version'::text; RETURN; END IF;
 SELECT CASE WHEN p.hero_a_id=who THEN p.affinity_a_to_b ELSE p.affinity_b_to_a END INTO starting
 FROM relationship_pair_chemistry p WHERE p.pair_key=chemistry_pair;
 starting := COALESCE(starting,0);
 INSERT INTO witness_opinion_directions(observer_id,subject_id,pair_key,initial_direct,last_direct,effective)
 VALUES(who,about,chemistry_pair,starting,starting,starting) ON CONFLICT DO NOTHING;
 IF FOUND THEN
  INSERT INTO witness_opinion_steps(observer_id,subject_id,position,version,credit) VALUES(who,about,0,0,0);
 END IF;
 SELECT d.initial_direct,d.effective,d.position INTO starting,current_value,current_position
 FROM witness_opinion_directions d WHERE d.observer_id=who AND d.subject_id=about FOR UPDATE;
 old_value := current_value;
 retained := CASE WHEN sign(prior)=sign(wanted) THEN sign(prior)::integer*LEAST(abs(prior),abs(wanted)) ELSE 0 END;
 to_remove := abs(prior-retained);
 IF to_remove>0 THEN
  FOR s IN SELECT position,credit FROM witness_opinion_steps WHERE observer_id=who AND subject_id=about
   AND incident_no=source_no AND sign(credit)=sign(prior) ORDER BY position DESC LOOP
   removed := LEAST(to_remove,abs(s.credit));
   UPDATE witness_opinion_steps SET credit=credit-sign(s.credit)::integer*removed
   WHERE observer_id=who AND subject_id=about AND position=s.position;
   to_remove := to_remove-removed;
   EXIT WHEN to_remove=0;
  END LOOP;
  IF to_remove<>0 THEN RAISE EXCEPTION 'Witness opinion credit has no matching source steps'; END IF;
  current_value := starting;
  FOR s IN SELECT credit,shift,low_bound,high_bound FROM witness_opinion_steps WHERE observer_id=who AND subject_id=about ORDER BY position LOOP
   current_value := GREATEST(-100,LEAST(100,current_value+s.credit));
   current_value := GREATEST(s.low_bound,LEAST(s.high_bound,current_value+s.shift));
  END LOOP;
 END IF;
 extra := wanted-retained;
 IF extra<>0 THEN
  current_position := current_position+1;
  INSERT INTO witness_opinion_steps(observer_id,subject_id,position,incident_no,version,credit)
  VALUES(who,about,current_position,source_no,news_version,extra);
  current_value := GREATEST(-100,LEAST(100,current_value+extra));
 END IF;
 UPDATE witness_opinion_directions SET effective=current_value,position=current_position,revision=revision+1,last_news_day=heard_day
 WHERE observer_id=who AND subject_id=about;
 RETURN QUERY SELECT prior,current_value-old_value,
  CASE WHEN wanted=prior THEN 'unchanged_credit' WHEN current_value=old_value THEN 'at_bound' ELSE 'applied' END;
END $$;";

        internal static List<Dictionary<string, object>> ApplyWitnessCredits(ReignDbConnection connection, Dictionary<string,object> parameters) =>
            ReignDatabase.QuerySql(connection, @"SELECT r.observer,r.subject,v.prior_credit,v.actual_change,v.disposition
FROM (SELECT * FROM jsonb_to_recordset(CAST($reactions AS jsonb)) AS j(observer text,subject text,pair text,desired int)
 ORDER BY pair,observer) r CROSS JOIN LATERAL
reign_witness_credit(r.observer,r.subject,r.pair,$incident::bigint,$version::integer,r.desired,$time::double precision,$confirmation::boolean) v;", parameters);

        internal static List<Dictionary<string,object>> RefreshWitnessMaterializedPairs(ReignDbConnection c, IEnumerable<string> pairKeys) =>
            ReignDatabase.QuerySql(c, @"UPDATE relationship_pair_chemistry SET effective_affinity_a_to_b=affinity_a_to_b,
effective_affinity_b_to_a=affinity_b_to_a,state_revision=state_revision+1,updated_ts=$ts
WHERE pair_key IN (SELECT value FROM jsonb_array_elements_text(CAST($pairs AS jsonb))) RETURNING *;",
                new() { ["pairs"]=Json.Serialize(pairKeys.Distinct(StringComparer.Ordinal)), ["ts"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds() });

        internal static Dictionary<string,object> ReadWitnessDirection(ReignDbConnection c,string observer,string subject) =>
            ReignDatabase.QuerySql(c,@"SELECT last_direct,effective,revision,last_news_day FROM witness_opinion_directions
WHERE observer_id=$observer AND subject_id=$subject;",new() {["observer"]=observer,["subject"]=subject}).FirstOrDefault();

        internal static List<Dictionary<string,object>> ReadWitnessDirections(ReignDbConnection c,IEnumerable<string> ids) =>
            ReignDatabase.QuerySql(c,@"WITH heroes(id) AS MATERIALIZED (
 SELECT value FROM jsonb_array_elements_text(CAST($heroes AS jsonb)))
SELECT d.observer_id,d.subject_id,d.last_direct,d.effective,d.revision,d.last_news_day FROM heroes a
JOIN witness_opinion_directions d ON d.observer_id=a.id JOIN heroes b ON b.id=d.subject_id;",
                new() { ["heroes"]=Json.Serialize(ids) });
    }
}
