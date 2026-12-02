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
    }
}
