using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationService
    {
        private static Dictionary<string,object> LegacySocialReadOnly() =>
            new() { ["ok"]=false, ["policy"]="witnessed", ["error"]="This campaign keeps numbered witness accounts. Its earlier social records are read-only." };

        private static bool LegacySocialWritesClosed(ReignDbConnection c, string campaign, string timeline)
        {
            if (RelationshipsService.WitnessOpinionsActive(c,campaign,timeline)) return true;
            string active = WorldSimulationService.ActiveWorldHistoryTimeline(c);
            return !string.IsNullOrEmpty(active) && active != timeline && RelationshipsService.WitnessOpinionsActive(c,campaign,active);
        }

        private static List<Dictionary<string,object>> KnownAccounts(ReignDbConnection c, string timeline,
            string observer, string subject, double day, int limit)
        {
            if (string.IsNullOrWhiteSpace(observer)) return new();
            return ReputationStore.KnownWitnessIncidents(c, new() { ["timeline"]=timeline, ["observer"]=observer,
                ["subject"]=subject, ["to"]=day, ["limit"]=limit }).Select(row => new Dictionary<string,object> {
                ["number"]=row["incident_no"], ["version"]=row["version"], ["description"]=row["summary"],
                ["subjectId"]=row["subject_id"], ["secondSubjectId"]=row["second_subject"],
                ["knownDay"]=row["learned_day"], ["evidence"]=ReadString(row,"evidence",""),
                ["label"]=WitnessEvidenceLabel(ReadString(row,"evidence",""),ReadString(row,"reason","")) }).ToList();
        }

        private static string WitnessEvidenceLabel(string evidence, string reason) => reason=="retracted" ? "Retracted" :
            reason=="mitigated" ? "Circulation challenged" : reason=="correction" ? "Corrected" : evidence switch
        {
            "own" => "Your deed", "firsthand" => "Witnessed", "corroborated" => "Corroborated",
            "authoritative" or "public_record" => "Public record", "office" => "Intelligence report",
            "credible_report" => "Heard report", _ => "Unconfirmed report"
        };

        private static string KnownAccountLine(Dictionary<string,object> row) =>
            "#" + row["number"] + " (" + row["label"] + ") " + row["description"];

        private static Dictionary<string,object> WitnessProfile(ReignDbConnection c, string campaign, string timeline,
            string subject, double day)
        {
            string player = ReadString(ReputationStore.PlayerLogIdentity(c),"hero_id","");
            return new() { ["policy"]="witnessed", ["timelineId"]=timeline, ["worldDay"]=day,
                ["knownToCharacter"]=KnownAccounts(c,timeline,subject,"",day,32),
                ["knownToPlayer"]=KnownAccounts(c,timeline,player,subject,day,32),
                ["archive"]=ReputationStore.ArchivedSubjectHistory(c,campaign,timeline,subject) };
        }

        private static List<Dictionary<string,object>> WitnessMemoryCandidates(ReignDbConnection c, string timeline,
            string observer, double day, string topic)
        {
            var tokens = ActionPipelineService.NormalizeLookup(topic).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(word => word.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return KnownAccounts(c,timeline,observer,"",day,24).Select(row => {
                string claim=KnownAccountLine(row);
                double confidence=ReadString(row,"evidence","") switch
                {
                    "firsthand" or "authoritative" or "public_record" => 1d, "corroborated" => .75d,
                    "credible_report" => .4d, _ => .2d
                };
                return new Dictionary<string,object> { ["belief_id"]="witness_" + row["number"] + "_v" + row["version"],
                    ["claim"]=claim, ["source"]="witness_account", ["confidence"]=confidence,
                    ["ts"]=(long)(ReadDouble(row,"knownDay",0)*86400d), ["memory_lane"]="beliefs_and_rumors",
                    ["visibility"]="learned_by_observer", ["packetScore"]=tokens.Any(token => claim.Contains(token,StringComparison.OrdinalIgnoreCase)) ? 75d : 5d };
            }).ToList();
        }
    }
}
