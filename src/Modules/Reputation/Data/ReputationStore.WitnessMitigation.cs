using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationStore
    {
        internal static HashSet<string> InformedSpyContacts(ReignDbConnection c,Dictionary<string,object> p) =>
            ReignDatabase.QuerySql(c,WitnessScope+@"SELECT DISTINCT k.observer_id
FROM witness_knowledge k JOIN visible v ON v.owner=k.timeline_id AND v.through_seq>=k.seq
JOIN jsonb_array_elements_text(CAST($eligible AS jsonb)) a ON a.value=k.observer_id
WHERE k.incident_no=$incident AND k.world_time<=$time AND k.version<$version;",p)
                .Select(row=>(string)row["observer_id"]).ToHashSet(StringComparer.Ordinal);

        internal static HashSet<long> SupersededWitnessMessages(ReignDbConnection c,string timeline,double day,
            List<Dictionary<string,object>> due)
        {
            var messages = due.Select(row=>new Dictionary<string,object> {["intent"]=row["intent_id"],["sender"]=row["sender_id"],
                ["incident"]=row["incident_no"],["version"]=row["version"]}).ToArray();
            return ReignDatabase.QuerySql(c,WitnessScope+@"SELECT DISTINCT m.intent
FROM jsonb_to_recordset(CAST($messages AS jsonb)) m(intent bigint,sender text,incident bigint,version int)
JOIN witness_knowledge k ON k.observer_id=m.sender AND k.incident_no=m.incident AND k.version>m.version
JOIN visible v ON v.owner=k.timeline_id AND v.through_seq>=k.seq
JOIN witness_versions z ON z.incident_no=k.incident_no AND z.version=k.version
JOIN visible s ON s.owner=z.timeline_id AND s.through_seq>=z.seq
WHERE k.world_time<=$day AND z.reason IN ('correction','retracted','mitigated');",
                new(){["timeline"]=timeline,["day"]=day,["messages"]=Json.Serialize(messages)})
                .Select(row=>Convert.ToInt64(row["intent"])).ToHashSet();
        }
    }
}
