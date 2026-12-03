using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class SpymasterService
    {
        private static bool CurrentSpyPresence(Dictionary<string,object> payload,double day,out Dictionary<string,object> presence)
        {
            presence=ReadDictionary(payload,"gossipPresence");
            double observed=ReadDouble(presence,"worldDay",-2);
            return ReadBool(presence,"rosterComplete",false) && double.IsFinite(observed) && Math.Abs(observed-day)<=.25
                && ReadString(presence,"timelineId","")==ReadString(payload,"timelineId","");
        }

        private static void ResolveWitnessFabrication(ReignDbConnection c, Dictionary<string,object> p,
            Dictionary<string,object> answer, Dictionary<string,object> presence,string allegation)
        {
            string id=(string)p["mission"],target=(string)p["target"],agent=(string)p["agent"];
            double day=(double)p["day"];
            var person=ReadDictionaryList(presence,"people").FirstOrDefault(row=>ReadFirstString(row,"heroStringId","heroId","id")==target);
            int baseline=(string)p["type"] switch { "fabricate_positive"=>18, "fabricate_severe"=>-36, _=>-18 };
            string account="An unverified report claims: "+allegation;
            var fact=new ReputationService.WitnessedFact((string)p["campaign"],(string)p["timeline"],day,"fabrication",id,
                "spymaster:"+id,(string)p["terms"],"unverified_report",target,"",agent,account,baseline,Math.Abs(baseline)/60d,
                "fabricated",ReadString(person,"kingdomId",""),ReadString(person,"clanId",""));
            var origin=new ReputationService.WitnessExposure(agent,"office",0,0,0,Array.Empty<ReputationService.WitnessStake>(),
                Array.Empty<ReputationService.WitnessContact>());
            long number=ReputationService.RecordWitnessedFact(c,fact,new[]{origin});
            p["seq"]=ReputationStore.NextWitnessSequence(c,p);
            p["incident"]=number; p["version"]=1; p["time"]=day; p["operationDay"]=day;
            p["subject"]=target; p["second"]=""; p["realm"]=fact.Realm;
            var contacts=DialogueService.SpyWitnessContacts(c,p,presence,agent,agent,0);
            if (contacts.Count==0) contacts=DialogueService.SpyWitnessContacts(c,p,presence,agent,agent,1);
            answer["number"]=number; answer["version"]=1; answer["deliveries"]=contacts.Count;
            answer["summary"]=contacts.Count==0 ? "The agent found no contact willing to carry the invented account." :
                "The agent put the unverified account #"+number+" into circulation through "+contacts.Count+" contact(s).";
        }

        private static void ResolveWitnessMitigation(ReignDbConnection c,Dictionary<string,object> p,
            Dictionary<string,object> answer,Dictionary<string,object> presence,Dictionary<string,object> lead)
        {
            bool falseSource=ReadString(lead,"source_kind","")=="fabrication";
            bool embellished=ReadString(lead,"reason","")=="embellished";
            p["realm"]=lead["origin_realm"];p["subject"]=lead["subject_id"];p["second"]=lead["second_subject"];
            p["version"]=ReadInt(lead,"version",0)+1;p["time"]=p["day"];p["operationDay"]=p["day"];
            p["reason"]=falseSource ? "retracted" : embellished ? "correction" : "mitigated";
            p["evidence"]="corrected";p["base"]=falseSource ? 0 : ReadInt(lead,"original_base",0);
            p["summary"]=falseSource ? "The source has withdrawn the unverified claim. Earlier report: "+lead["original_summary"]
                : (embellished ? "The added allegation was withdrawn. " : "The office challenged further circulation. ")+lead["original_summary"];
            p["receipt"]="spymaster:"+p["mission"];
            var contacts=DialogueService.SpyWitnessContacts(c,p,presence,(string)p["agent"],ReadString(lead,"contact_id",""),
                ReadInt(lead,"reach",0),informedOnly:true);
            if (contacts.Count>0) ReputationStore.InsertWitnessVersion(c,p);
            answer["number"]=p["incident"]; answer["version"]=contacts.Count>0 ? p["version"] : lead["version"]; answer["deliveries"]=contacts.Count;
            answer["summary"]=contacts.Count==0 ? "The agent could not reach anyone who knew the account. Its circulation continues." :
                "The office sent a counterstatement about #"+p["incident"]+" to "+contacts.Count+" informed contact(s).";
        }
    }
}
