using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationService
    {
        internal static void ApplyWitnessReactions(ReignDbConnection connection, string campaign, string timeline,
            Dictionary<string, object> parameters, List<Dictionary<string, object>> reactions, bool confirmation = false)
        {
            if (reactions.Count == 0) return;
            parameters["confirmation"] = confirmation;
            if (ReadInt(parameters, "policy", 0) == 1 && RelationshipsService.WitnessOpinionsActive(connection,campaign,timeline))
            {
                foreach (var reaction in reactions)
                    reaction["pair"] = RelationshipsService.AmbientPairKey((string)reaction["observer"], (string)reaction["subject"]);
                parameters["reactions"] = Json.Serialize(reactions);
                var results = ReputationStore.ApplyWitnessCredits(connection,parameters)
                    .ToDictionary(row => ((string)row["observer"],(string)row["subject"]));
                foreach (var reaction in reactions)
                {
                    var result = results[((string)reaction["observer"],(string)reaction["subject"])];
                    reaction["prior"] = result["prior_credit"];
                    reaction["actual"] = result["actual_change"];
                    reaction["status"] = result["disposition"];
                }
                var changed = reactions.Where(row => ReadInt(row,"actual",0) != 0)
                    .Select(row => (string)row["pair"]).Distinct(StringComparer.Ordinal).ToList();
                if (changed.Count > 0)
                {
                    var pairs = ReputationStore.RefreshWitnessMaterializedPairs(connection,changed);
                    RelationshipsService.RefreshEffectivePairProjectionsBulk(connection,campaign,timeline,pairs,
                        ReadDouble(parameters,"time",0),"witnessed_incident");
                }
            }
            parameters["reactions"] = Json.Serialize(reactions);
            ReputationStore.InsertWitnessReaction(connection,parameters);
        }
    }
}
