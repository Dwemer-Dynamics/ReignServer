using System.Collections.Generic;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static void ApplyWitnessInquiryIndex(ReignDbConnection connection) =>
            ReignDatabase.ExecuteSql(connection, @"CREATE INDEX IF NOT EXISTS ix_identity_roster_inquiry_name
ON identity_roster (lower(split_part(btrim(canonical_name),' ',1)));");

        // Use the public roster to disambiguate a spoken name, never as evidence of what the speaker knows.
        // A short name is safe only if it identifies exactly one person, including absent namesakes.
        internal static List<Dictionary<string,object>> NamedInquirySubjects(ReignDbConnection connection,
            IReadOnlyCollection<string> phrases) => ReignDatabase.QuerySql(connection, @"
WITH phrases AS (SELECT DISTINCT lower(value) AS name FROM jsonb_array_elements_text(CAST($phrases AS jsonb))),
candidates AS (
 SELECT r.hero_id, btrim(r.canonical_name) AS full_name, split_part(btrim(r.canonical_name),' ',1) AS short_name
 FROM phrases p JOIN identity_roster r ON lower(split_part(btrim(r.canonical_name),' ',1))=p.name
), matches AS (
 SELECT c.hero_id, c.short_name AS label FROM candidates c
 UNION SELECT c.hero_id, c.full_name FROM candidates c JOIN phrases p ON p.name=lower(c.full_name)
)
SELECT min(label) AS label, CASE WHEN count(DISTINCT hero_id)=1 THEN min(hero_id) ELSE '' END AS hero_id
FROM matches GROUP BY lower(label)
ORDER BY length(lower(label)) DESC, lower(label) LIMIT 12;", new() { ["phrases"]=Json.Serialize(phrases) });

        // The caller supplies only original versions already known and shareable by this speaker.
        // Project findings from the matching publication; its private audience and contact graph stay in history.
        internal static List<Dictionary<string,object>> NamedInquiryGovernmentFindings(ReignDbConnection connection,
            string campaign, IReadOnlyCollection<long> knownOriginals) =>
            knownOriginals.Count==0 || !WorldSimulationService.TableExists(connection,"world_history_events")
                ? new() : ReignDatabase.QuerySql(connection, @"
WITH reports AS MATERIALIZED (
 SELECT i.incident_no,i.conduct,i.subject_id,i.source_key,CAST(e.payload_json AS jsonb) AS facts
 FROM witness_incidents i JOIN world_history_events e
   ON e.event_id=i.source_receipt AND e.timeline_id=i.timeline_id AND e.correlation_id=i.source_key
 WHERE i.incident_no IN (SELECT CAST(value AS bigint) FROM jsonb_array_elements_text(CAST($known AS jsonb)))
   AND i.source_kind='public_court_record' AND i.source_key ~ '[|](food|security)[|][0-9]+$'
   AND e.campaign_id=$campaign AND e.source='reign_social'
   AND e.event_type='social_outcome' AND e.phase='completed' AND e.is_complete=1 AND e.summary=i.summary
)
SELECT incident_no, facts->>'archetypeId' AS archetype,
 facts->'broadSupply'='true'::jsonb AS broad_supply, facts->'broadOrder'='true'::jsonb AS broad_order,
 facts->'recovery'='true'::jsonb AS recovery, facts->'anyFiveDayStarvation'='true'::jsonb AS starvation,
 facts->'critical'='true'::jsonb AS critical_security,
 jsonb_typeof(facts->'widespreadCriticalShare')='number' AND facts->'widespreadCriticalShare'>='0.25'::jsonb AS low_supply,
 jsonb_typeof(facts->'lowShare')='number' AND facts->'lowShare'>='0.25'::jsonb AS low_security
FROM reports WHERE facts->>'role'='ruler' AND facts->>'subjectId'=subject_id
 AND facts->>'sourceEventId'=source_key AND facts#>>'{witnessOutcome,access}'='official_result'
 AND jsonb_typeof(facts->'eligibleFiefs')='number' AND facts->'eligibleFiefs'>'0'::jsonb
 AND ((conduct='government_success' AND facts->>'archetypeId' IN ('provider_of_the_realm','keeper_of_order'))
   OR (conduct='government_failure' AND facts->>'archetypeId' IN ('starving_crown','lawless_crown')));",
                new() { ["campaign"]=campaign, ["known"]=Json.Serialize(knownOriginals) });
    }
}
