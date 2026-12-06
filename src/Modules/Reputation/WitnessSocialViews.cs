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
            string observer, string subject, double day, int limit, bool forConversation = false,
            IReadOnlyList<string> topicTerms = null)
        {
            if (string.IsNullOrWhiteSpace(observer)) return new();
            var parameters = new Dictionary<string,object> { ["timeline"]=timeline, ["observer"]=observer,
                ["subject"]=subject, ["to"]=day, ["limit"]=limit };
            if (topicTerms!=null) parameters["topicTerms"]=Json.Serialize(topicTerms);
            return ReputationStore.KnownWitnessIncidents(c, parameters, forConversation, IsOfficeReportTopic(topicTerms))
                .Select(row => new Dictionary<string,object> {
                ["number"]=row["incident_no"], ["version"]=row["version"], ["description"]=row["summary"],
                ["subjectId"]=row["subject_id"], ["secondSubjectId"]=row["second_subject"],
                ["conduct"]=row["conduct"], ["authorId"]=ReadString(row,"conduct","")=="public_accusation" && ReadString(row,"source_kind","")=="public_court_record"
                    ? "" : row["author_id"], ["sourceKind"]=row["source_kind"],
                ["knownDay"]=row["learned_day"], ["evidence"]=ReadString(row,"evidence",""),
                ["label"]=ReadBool(row,"historical_noble_judgment",false) && ReadInt(row,"version",0)==1
                    ? "Historical court ruling" : WitnessEvidenceLabel(ReadString(row,"evidence",""),ReadString(row,"reason","")) }).ToList();
        }

        private static string WitnessEvidenceLabel(string evidence, string reason) => reason=="retracted" ? "Retracted" :
            reason=="mitigated" ? "Circulation challenged" : reason=="correction" ? "Corrected" : evidence switch
        {
            "own" => "Your deed", "firsthand" => "Witnessed", "corroborated" => "Corroborated",
            "authoritative" or "public_record" => "Public record", "office" => "Intelligence report",
            "credible_report" => "Heard report", _ => "Unconfirmed report"
        };

        private static bool IsOfficeReportTopic(IReadOnlyList<string> terms) =>
            terms?.Any(term => term is "workshop" or "workshops" or "caravan" or "caravans" or "business" or "businesses" or "trade"
                or "bandit" or "bandits" or "looter" or "looters" or "deserter" or "deserters") == true;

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
            var tokens = DialogueService.MemoryQueryTerms(topic);
            return KnownAccounts(c,timeline,observer,"",day,24,forConversation:true,
                topicTerms:IsOfficeReportTopic(tokens) ? tokens : null).Select(row => {
                string description=ActionPipelineService.NormalizeLookup(ReadString(row,"description",""));
                string claim=KnownAccountLine(row);
                double confidence=ReadString(row,"evidence","") switch
                {
                    "own" or "firsthand" or "authoritative" or "public_record" => 1d, "corroborated" => .75d,
                    "credible_report" => .4d, _ => .2d
                };
                return new Dictionary<string,object> { ["belief_id"]="witness_" + row["number"] + "_v" + row["version"],
                    ["claim"]=claim, ["source"]="witness_account", ["confidence"]=confidence,
                    ["ts"]=(long)(ReadDouble(row,"knownDay",0)*86400d), ["memory_lane"]="beliefs_and_rumors",
                    ["visibility"]="learned_by_observer", ["packetScore"]=tokens.Any(token =>
                        ActionPipelineService.ContainsNormalizedPhrase(description,ActionPipelineService.NormalizeLookup(token))) ? 75d : 5d };
            }).ToList();
        }
    }
}
