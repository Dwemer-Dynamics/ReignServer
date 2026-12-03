using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationService
    {
        private const string PlayerLogSchema = "reign-player-reputation-log-v1";

        internal static Dictionary<string,object> PlayerReputationLog(Dictionary<string,object> payload)
        {
            string campaign=ReadString(payload,"campaignId",""), timeline=ReadString(payload,"timelineId",""),
                generation=ReadString(payload,"restoreGeneration",""), side=ReadString(payload,"side","both");
            Dictionary<string,object> Error(string reason) => new() { ["ok"]=false,["schema"]=PlayerLogSchema,["error"]=reason };
            if (string.IsNullOrWhiteSpace(campaign) || string.IsNullOrWhiteSpace(timeline) || !payload.ContainsKey("restoreGeneration") ||
                side is not ("both" or "positive" or "negative"))
                return Error("The campaign or log page is unavailable.");
            long before=long.MaxValue;
            string cursor=ReadString(payload,"before","");
            if (cursor.Length>0 && (!long.TryParse(cursor,NumberStyles.None,CultureInfo.InvariantCulture,out before) || before<=0 || side=="both"))
                return Error("Reopen the log to refresh its pages.");
            using var connection=ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(campaign,initializeInfrastructure:false);
            if (connection==null) return Error("The campaign is unavailable.");
            using var tx=connection.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
            WorldSimulationStore.Set(connection,transaction:tx);
            if (WorldSimulationService.ActiveWorldHistoryTimeline(connection)!=timeline ||
                ReadString(DialogueService.ReadMemoryPrecisionState(connection),"restore_generation","")!=generation)
                return Error("The campaign has changed. Reopen the log.");
            if (!ReputationStore.WitnessPolicyActive(connection,timeline)) return Error("This campaign has not begun keeping the log.");
            var player=ReputationStore.PlayerLogIdentity(connection);
            if (player==null) return Error("The player’s campaign identity is unavailable.");
            string realm=ReadString(player,"kingdom_id","");
            var result=new Dictionary<string,object> { ["schema"]=PlayerLogSchema,["ok"]=true,["campaignId"]=campaign,
                ["timelineId"]=timeline,["restoreGeneration"]=generation };
            int size=Math.Clamp(ReadInt(payload,"pageSize",8),1,20);
            foreach (string page in new[]{"positive","negative"}.Where(x=>side=="both" || x==side))
            {
                var args=new Dictionary<string,object> { ["timeline"]=timeline,["player"]=player["hero_id"],["side"]=page,
                    ["realm"]=realm,
                    ["before"]=before,["limit"]=size+1 };
                var rows=ReputationStore.PlayerLogEntries(connection,args);
                var entries=rows.Take(size).Select(LogEntry).ToList();
                result[page]=new Dictionary<string,object> { ["entries"]=entries,
                    ["next"]=rows.Count>size ? Convert.ToString(entries[^1]["number"],CultureInfo.InvariantCulture) : "" };
            }
            return result;
        }

        private static Dictionary<string,object> LogEntry(Dictionary<string,object> row)
        {
            string source=ReadString(row,"label",""), route=ReadString(row,"route","");
            string evidence=WitnessEvidenceLabel(source,ReadString(row,"reason",""));
            string reach=route switch { "clan"=>"Reported within your clan", "kingdom"=>"Reported within your kingdom",
                "public_record"=>"On public record in your kingdom", _=>"Reach unknown" };
            return new() { ["number"]=row["incident_no"],["version"]=row["version"],["description"]=row["summary"],
                ["knownDay"]=row["learned_day"],["evidence"]=evidence,["reach"]=reach };
        }
    }
}
