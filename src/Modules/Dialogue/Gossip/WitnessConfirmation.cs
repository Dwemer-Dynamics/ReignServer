using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private static Dictionary<string,object> LocalConfirmationWitness(ReignDbConnection c,Dictionary<string,object> p,
            Dictionary<string,Dictionary<string,object>> people,string player,string required=null)
        {
            if (!people.TryGetValue((string)p["recipient"],out var listener) || !GossipCommunicationAvailable(listener)) return null;
            foreach (var row in ReputationStore.ConfirmationWitnesses(c,p))
            {
                string id=(string)row["observer_id"];
                if ((required!=null && required!=id) || id==player || !people.TryGetValue(id,out var witness)
                    || ReadBool(witness,"isPlayer",false) || !GossipCommunicationAvailable(witness) || !GossipLocal(listener,witness)) continue;
                if (ReadInt(row,"bond",0)>=30 || GossipSameId(ReadString(witness,"clanId",""),ReadString(listener,"clanId",""))) return row;
            }
            return null;
        }

        private static void ScheduleLocalConfirmation(ReignDbConnection c,Dictionary<string,object> p,Dictionary<string,object> report,
            Dictionary<string,Dictionary<string,object>> people,string player,double day)
        {
            // An office message carries its own provenance. A relayed report never
            // carries somebody else's independent confirmation to the next listener.
            if (ReadInt(report,"version",0)!=1 || ReadString(report,"reason","")!="accepted_source"
                || ReadString(report,"evidence","")!="firsthand" || ReadDouble(report,"operation_day",-1)>=0) return;
            var witness=LocalConfirmationWitness(c,p,people,player);
            if (witness==null) return;
            string id=(string)witness["observer_id"];
            string seed=string.Join("|","witness.confirm.v1",p["campaign"],p["timeline"],report["source_kind"],report["source_key"],p["recipient"],id);
            p["origin"]=witness["initial_witness"];
            p["confirming"]=id;
            p["confirmChance"]=Math.Min(.95,.05+.75*ReadDouble(witness,"gossip_inclination",0)+.15*ReadDouble(report,"seriousness",0));
            p["confirmDraw"]=ReputationService.DeterministicSocialRoll(seed+"|tell");
            p["confirmDue"]=day+(1+2*ReputationService.DeterministicSocialRoll(seed+"|delay"))/24;
            ReputationStore.TryScheduleWitnessConfirmation(c,p);
        }

        private static bool ResolveLocalConfirmation(ReignDbConnection c,string campaign,string timeline,Dictionary<string,object> p,
            Dictionary<string,object> report,Dictionary<string,Dictionary<string,object>> people,string player,double day)
        {
            string id=ReadString(report,"confirming_witness","");
            p["confirming"]=id;
            bool eligible=day-ReadDouble(report,"origin_time",day)<=30 && LocalConfirmationWitness(c,p,people,player,id)!=null;
            bool confirmed=eligible && ReputationStore.LearnWitnessConfirmation(c,p);
            if (confirmed)
            {
                var reactions=new List<Dictionary<string,object>>();
                foreach (var earlier in ReputationStore.OriginalWitnessStakes(c,p))
                {
                    int basis=ReadInt(earlier,"judged_base",ReadInt(report,"base_delta",0));
                    double stake=ReadDouble(earlier,"stake",0),temperament=ReadDouble(earlier,"temperament",1);
                    int desired=ReputationService.WitnessedChange(basis,.75,stake,temperament);
                    reactions.Add(GossipFields("observer",p["recipient"],"subject",earlier["subject_id"],"weight",.75,"basis",basis,
                        "stake",stake,"temperament",temperament,"desired",desired,"prior",0,"actual",0,
                        "status",desired==0 ? "zero_change" : "awaiting_cutover"));
                }
                ReputationService.ApplyWitnessReactions(c,campaign,timeline,p,reactions,confirmation:true);
            }
            p["outcome"]=confirmed ? "confirmed_independently" : eligible ? "already_recorded" : "confirmation_unavailable";
            ReputationStore.FinishWitnessConfirmation(c,p);
            return confirmed;
        }
    }
}
