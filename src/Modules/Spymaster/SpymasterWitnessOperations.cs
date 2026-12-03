using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ReignShared.Spymaster;

namespace ReignBetaServer
{
    internal static partial class SpymasterService
    {
        private const string WitnessSpySchema="reign-witness-intelligence-v1";
        private static readonly string[] WitnessCircles={"friends","clan","kingdom","allies","further"};

        private static Dictionary<string,object> SpyWitnessError(string message) =>
            new() { ["ok"]=false, ["schema"]=WitnessSpySchema, ["error"]=message };

        private static int SpyEvidenceDiscount(Dictionary<string,object> discovery) =>
            ReadString(discovery,"contact_evidence","") switch { "firsthand" or "authoritative"=>8, "corroborated"=>4, _=>0 };

        private static int StrongerAllegation(int original) =>
            original>=0 ? original : original>=-4 ? -18 : original>=-18 ? -36 : original>-60 ? -60 : original;

        private static bool MatchesMitigation(string operation, Dictionary<string,object> report)
        {
            if (!ReignSpymasterCore.IsMitigation(operation)) return true;
            int severity=ReadInt(report,"base_delta",0);
            return severity<0 && (severity<=-36)==operation.EndsWith("_reputation",StringComparison.Ordinal);
        }

        private static List<Dictionary<string,object>> PublicIntelligence(List<Dictionary<string,object>> rows,string type)
        {
            var items=new List<Dictionary<string,object>>();
            foreach (var row in rows)
            {
                if (!MatchesMitigation(type,row)) continue;
                string key=row["incident_no"]+":"+row["version"]+":"+row["mission_id"];
                int reach=ReadInt(row,"reach",0);
                if (type=="embellish_known_rumor" && (ReadBool(row,"embellished",false) ||
                    StrongerAllegation(ReadInt(row,"base_delta",0))==ReadInt(row,"base_delta",0))) continue;
                items.Add(new() { ["id"]=key,["number"]=row["incident_no"],["version"]=row["version"],
                    ["description"]=row["summary"],["sourceMission"]=row["mission_id"],["reach"]=reach,
                    ["audience"]=WitnessCircles[reach],["widerAudience"]=reach<4 ? WitnessCircles[reach+1] : "",
                    ["discount"]=SpyEvidenceDiscount(row) });
            }
            return items;
        }

        internal static Dictionary<string,object> WitnessSpyApi(Dictionary<string,object> payload)
        {
            string action=ReadString(payload,"action",""),campaign=ReadString(payload,"campaignId",""),
                timeline=ReadString(payload,"timelineId","");
            if (campaign.Length==0 || timeline.Length==0 || action is not ("list" or "issue" or "assign" or "dispatch" or "resolve"))
                return SpyWitnessError("Incomplete intelligence request.");
            using var fence=WorldSimulationService.EnterWorldHistoryTimelineScope(campaign);
            using var c=ReignDatabase.OpenCampaignConnection(campaign);
            using var suppress=new ReignDatabase.SqlStatementRetrySuppression(c);
            using var tx=c.BeginTransaction();
            if (action!="list") AcquirePostgreSqlTransactionMutationLock(c,tx);
            if (WorldSimulationService.ActiveWorldHistoryTimeline(c)!=timeline || !payload.ContainsKey("restoreGeneration") ||
                ReadString(payload,"restoreGeneration","")!=ReadString(DialogueService.ReadMemoryPrecisionState(c),"restore_generation",""))
                return SpyWitnessError("The campaign has changed. Reopen the intelligence report.");
            if (!ReputationStore.WitnessPolicyActive(c,timeline))
                return new() { ["ok"]=true,["schema"]=WitnessSpySchema,["legacy"]=true };

            var mission=ReadDictionary(payload,"mission") ?? new();
            string type=SocialMissionString(mission,"MissionType"),id=SocialMissionString(mission,"MissionId"),
                target=SocialMissionString(mission,"TargetStringId"),agent=SocialMissionString(mission,"SpymasterHeroStringId");
            double started=SocialMissionNumber(mission,"StartedDay",-1), day=ReadDouble(payload,"worldDay",-1);
            if (target.Length==0 || agent.Length==0 || !double.IsFinite(day) || day<0 ||
                (type!="person_rumors" && !ReignSpymasterCore.UsesKnownRumor(type) && !ReignSpymasterCore.IsMitigation(type)
                    && !ReignSpymasterCore.IsFabrication(type)))
                return SpyWitnessError("The target, agent or operation is unavailable.");
            var p=new Dictionary<string,object> {["campaign"]=campaign,["timeline"]=timeline,["mission"]=id,["target"]=target,
                ["agent"]=agent,["type"]=type,["day"]=day,["time"]=day,["incident"]=0L,["version"]=0,["source"]=""};
            bool mitigation=ReignSpymasterCore.IsMitigation(type), fabricated=ReignSpymasterCore.IsFabrication(type);
            if (mitigation)
            {
                string player=ReadString(ReputationStore.PlayerLogIdentity(c),"hero_id","");
                if (player.Length==0 || (player==target)!=type.StartsWith("mitigate_own_",StringComparison.Ordinal))
                    return SpyWitnessError("Choose the subject who belongs to this operation.");
            }
            p["mitigation"]=mitigation;
            string office=SpymasterStore.WitnessOffice(c,p);
            if (office.Length==0) return SpyWitnessError("The Spymaster no longer holds this office.");
            p["office"]="spymaster:"+office;
            p["realm"]=office;
            var answer=new Dictionary<string,object> {["ok"]=true,["schema"]=WitnessSpySchema,["missionId"]=id,
                ["campaignId"]=campaign,["timelineId"]=timeline,["officeId"]=p["office"],["targetId"]=target,["operation"]=type};
            if (action=="list")
            {
                answer["items"]=PublicIntelligence(SpymasterStore.WitnessIntelligence(c,p,true),type);
                return answer;
            }
            if (id.Length==0 || SocialMissionString(mission,"TargetType")!="person" || !double.IsFinite(started) ||
                started<0 || started>day+.001) return SpyWitnessError("The intelligence order has invalid terms.");
            bool known=ReignSpymasterCore.UsesKnownRumor(type) || mitigation;
            string item=SocialMissionString(mission,"SocialItemId");
            bool wider=ReadBool(mission,"ExpandRumorAudience",false);
            int reach=(int)SocialMissionNumber(mission,"WitnessReach",0),discount=(int)SocialMissionNumber(mission,"RumorEvidenceDiscount",0);
            if ((mitigation || fabricated) && (wider || discount!=0)) return SpyWitnessError("This operation uses the normal office quote.");
            string text=fabricated ? SocialMissionString(mission,"FabricatedText").Trim() : "";
            if (fabricated && (text.Length==0 || text.Length>2400)) return SpyWitnessError("An invented report needs between 1 and 2,400 characters.");
            if (known)
            {
                string[] parts=item.Split(new[]{':'},3);
                if (parts.Length!=3 || !long.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out long incident) || incident<1 ||
                    !int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out int version) || version<1 ||
                    parts[2].Length==0 || parts[2]==id || reach<0 || reach>4 ||
                    SocialMissionString(mission,"WitnessOfficeId")!=(string)p["office"])
                    return SpyWitnessError("Select a report from a completed investigation by this office.");
                p["incident"]=incident;p["version"]=version;p["source"]=parts[2];
            }
            double due=SocialMissionNumber(mission,"DueDay",-1);
            int skill=(int)SocialMissionNumber(mission,"Roguery",-1), tier=(int)SocialMissionNumber(mission,"ClanTier",-1);
            bool ruler=ReadBool(mission,"TargetIsRuler",false);
            var quote=ReignSpymasterCore.Quote(type,skill,tier,ruler,wider,discount);
            if (skill<0 || tier<0 || !double.IsFinite(due) || Math.Abs(started+quote.DurationDays-due)>.002 ||
                SocialMissionNumber(mission,"GoldCost",-1)!=quote.GoldCost ||
                Math.Abs(SocialMissionNumber(mission,"SuccessChance",-1)-quote.SuccessChance)>.001 ||
                Math.Abs(SocialMissionNumber(mission,"DetectionChance",-1)-quote.DetectionChance)>.001)
                return SpyWitnessError("The quoted terms changed. Request the intelligence quote again.");
            // The active branch is checked separately. Inherited operations retain their terms after a verified fork.
            p["terms"]=CourtService.CourtHash(Json.Serialize(new object[]{WitnessSpySchema,campaign,p["office"],agent,id,type,target,
                item,wider,reach,discount,skill,tier,ruler,started,due,quote.GoldCost}));
            if (fabricated) p["terms"]=CourtService.CourtHash((string)p["terms"]+"|"+text);
            p["due"]=due;p["wider"]=wider;
            answer["terms"]=p["terms"];answer["gold"]=quote.GoldCost;answer["item"]=item;
            var order=SpymasterStore.WitnessOrder(c,p);
            if (order!=null && ReadString(order,"terms_hash","")!=(string)p["terms"]) return SpyWitnessError("This order ID belongs to different terms.");
            if (action!="resolve")
            {
                if ((action=="assign")==known || SocialMissionNumber(mission,"State",-1)!=0)
                    return SpyWitnessError("An active native assignment is required.");
                if (action=="dispatch")
                {
                    if (order==null) return SpyWitnessError("The office has no matching admission.");
                    if (!SpymasterStore.WitnessDispatched(c,p))
                    {
                        p["seq"]=ReputationStore.NextWitnessSequence(c,p);
                        SpymasterStore.ConfirmWitnessDispatch(c,p);
                    }
                    tx.Commit();
                    return answer;
                }
                if (action=="issue" && (day-started>.25 || SpymasterStore.WitnessOrderPending(c,p)))
                    return SpyWitnessError("The quote expired or the office already has this work in progress.");
                if (known && !SpyLeadEligible(c,p,started,type,reach,wider,discount,true,out _))
                    return SpyWitnessError("This report or its quoted audience is no longer available.");
                if (order==null)
                {
                    p["seq"]=ReputationStore.NextWitnessSequence(c,p);
                    p["day"]=started;
                    SpymasterStore.SaveWitnessOrder(c,p);
                    if (action=="assign") SpymasterStore.ConfirmWitnessDispatch(c,p);
                }
                tx.Commit();
                return answer;
            }
            double resolved=SocialMissionNumber(mission,"ResolvedDay",-1),roll=SocialMissionNumber(mission,"OutcomeRoll",-1);
            if (order==null || SocialMissionNumber(mission,"State",-1)!=1 || !double.IsFinite(roll) || roll<0 || roll>=quote.SuccessChance ||
                !double.IsFinite(resolved) || resolved<due-.001 || resolved>day+.001)
                return SpyWitnessError("A matching successful native mission is required.");
            p["resultHash"]=CourtService.CourtHash(Json.Serialize(new object[]{p["terms"],resolved,roll}));
            var existing=SpymasterStore.WitnessOutcome(c,p);
            if (existing!=null)
            {
                if (ReadString(existing,"outcome_hash","")!=(string)p["resultHash"]) return SpyWitnessError("The recorded mission outcome differs.");
                var replay=TryParseJsonObject(ReadString(existing,"response_json",""));
                replay["timelineId"]=timeline;
                return replay;
            }
            if (known && !SpymasterStore.WitnessDispatched(c,p))
                return SpyWitnessError("The office is waiting for the funded native assignment.");
            p["time"]=resolved;
            p["seq"]=ReputationStore.NextWitnessSequence(c,p);
            if (fabricated)
            {
                if (!CurrentSpyPresence(payload,day,out var presence)) return SpyWitnessError("A current native contact roster is required.");
                ResolveWitnessFabrication(c,p,answer,presence,text);
            }
            else if (!known)
            {
                SpymasterStore.DiscoverWitnessReports(c,p);
                p["source"]=id;
                var items=PublicIntelligence(SpymasterStore.WitnessIntelligence(c,p,false),type);
                answer["items"]=items;
                answer["summary"]=items.Count==0 ? "The investigation found no informed contact willing to confirm a report." :
                    string.Join(" ",items.Select(i=>"#"+i["number"]+" (v"+i["version"]+"): "+i["description"]));
            }
            else if (!SpyLeadEligible(c,p,started,type,reach,wider,discount,false,out var lead))
                answer["summary"]="The report changed before the operation concluded. No account was circulated.";
            else if (mitigation)
            {
                if (!CurrentSpyPresence(payload,day,out var presence)) return SpyWitnessError("A current native contact roster is required.");
                ResolveWitnessMitigation(c,p,answer,presence,lead);
            }
            else
            {
                if (!CurrentSpyPresence(payload,day,out var presence))
                    return SpyWitnessError("A current native contact roster is required.");
                int baseline=ReadInt(lead,"base_delta",0);
                bool embellish=type=="embellish_known_rumor";
                if (embellish) p["version"]=ReadInt(lead,"version",0)+1;
                p["realm"]=lead["origin_realm"];p["subject"]=lead["subject_id"];p["second"]=lead["second_subject"];
                // The messengers depart when the game supplies a real contact roster, including after an interrupted response.
                p["operationDay"]=day;p["time"]=day;
                var recipients=DialogueService.SpyWitnessContacts(c,p,presence,agent,ReadString(lead,"contact_id",""),reach);
                if (recipients.Count>0 && embellish)
                {
                    p["receipt"]="spymaster:"+id;p["reason"]="embellished";p["evidence"]="allegation";
                    p["base"]=StrongerAllegation(baseline);
                    string original=ReadString(lead,"summary","");
                    p["summary"]=ReadString(lead,"conduct","")=="retreat" ? "An agent alleges the retreat was a rout. Original account: "+original :
                        "An agent alleges more serious misconduct than the original report established. Original account: "+original;
                    ReputationStore.InsertWitnessVersion(c,p);
                }
                answer["version"]=p["version"];answer["deliveries"]=recipients.Count;
                answer["summary"]=recipients.Count==0 ? "The agent found no reachable new contact in the agreed audience. No account was circulated." :
                    "The agent sent "+(embellish ? "an explicitly unverified, stronger telling" : "the discovered report")+
                    " of #"+p["incident"]+" through "+recipients.Count+" contact(s) among "+WitnessCircles[reach]+".";
            }
            p["time"]=resolved;
            p["response"]=Json.Serialize(answer);
            SpymasterStore.SaveWitnessOutcome(c,p);
            tx.Commit();
            return answer;
        }

        private static bool SpyLeadEligible(ReignDbConnection c,Dictionary<string,object> p,
            double started,string type,int reach,bool wider,int discount,bool verifyReach,out Dictionary<string,object> lead)
        {
            lead=SpymasterStore.WitnessIntelligence(c,p,true).FirstOrDefault(r=>ReadInt(r,"version",0)==(int)p["version"] &&
                ReadDouble(r,"world_time",double.PositiveInfinity)<=started && (ReignSpymasterCore.IsMitigation(type) ? discount==0 : SpyEvidenceDiscount(r)==discount));
            if (lead==null || !MatchesMitigation(type,lead)) return false;
            if (type=="embellish_known_rumor" && (ReadBool(lead,"embellished",false) ||
                StrongerAllegation(ReadInt(lead,"base_delta",0))==ReadInt(lead,"base_delta",0))) return false;
            return !verifyReach || reach==ReadInt(lead,"reach",0)+(wider ? 1 : 0);
        }
    }
}
