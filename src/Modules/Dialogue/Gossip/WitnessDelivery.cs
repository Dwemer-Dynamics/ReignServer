using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        internal static bool WitnessFamily(Dictionary<string, object> a, Dictionary<string, object> b) => GossipFamily(a, b);

        internal static ReputationService.WitnessContact WitnessTravelContact(Dictionary<string,object> sender,
            Dictionary<string,object> recipient,string audience)
        {
            bool local=GossipLocal(sender,recipient);
            if (!local && (!ReadBool(sender,"positionKnown",false) || !ReadBool(recipient,"positionKnown",false))) return null;
            double dx=ReadDouble(sender,"positionX",double.NaN)-ReadDouble(recipient,"positionX",double.NaN);
            double dy=ReadDouble(sender,"positionY",double.NaN)-ReadDouble(recipient,"positionY",double.NaN);
            // Normal overland travel in NPC Life uses four map units per hour.
            double days=Math.Sqrt(dx*dx+dy*dy)/96d;
            if (!local && !(double.IsFinite(days) && days>0)) return null;
            return new(GossipHeroId(recipient),audience,local,local ? 0 : days,ReadString(recipient,"kingdomId",""));
        }

        private static int DeliverWitnessedNews(string campaign, Dictionary<string,object> payload)
        {
            string timeline=GossipTimeline(payload), epoch=ReadString(payload,"gossipClockEpoch","");
            double day=ReadDouble(payload,"worldDay",-1);
            using var scope=WorldSimulationService.EnterWorldHistoryTimelineScope(campaign);
            using var c=ReignDatabase.OpenCampaignConnection(campaign);
            if (epoch.Length==0 || epoch!=GossipClockEpoch(c) || WorldSimulationService.ActiveWorldHistoryTimeline(c)!=timeline) return 0;
            var p=GossipFields("timeline",timeline,"time",day,"campaign",campaign);
            var pending=ReputationStore.DueWitnessArrivals(c,p);
            if (pending.Count==0) return 0;
            var people=ReadDictionaryList(ReadDictionary(payload,"gossipPresence"),"people")
                .Where(row=>GossipHeroId(row).Length>0).GroupBy(GossipHeroId,StringComparer.Ordinal)
                .ToDictionary(g=>g.Key,g=>g.First(),StringComparer.Ordinal);
            var ids=pending.SelectMany(row=>new[]{ "recipient_id","subject_id","second_subject" }.Select(k=>ReadString(row,k,"")))
                .Where(id=>id.Length>0).Distinct(StringComparer.Ordinal);
            var files=RelationshipsService.RelationshipFileSnapshot.Capture(campaign,timeline,ids);
            var captured=pending.Select(row=>Convert.ToInt64(row["intent_id"])).ToHashSet();
            using var write=PersistenceService.EnterCampaignWorkLock(RelationshipsService.CampaignRelationshipWriteLock(campaign));
            using var standing=new RelationshipsService.RelationshipStandingContext(c,campaign,timeline,files,deferPublication:true);
            using var suppress=new ReignDatabase.SqlStatementRetrySuppression(c);
            using var tx=c.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);
            if (epoch!=GossipClockEpoch(c) || WorldSimulationService.ActiveWorldHistoryTimeline(c)!=timeline) return 0;
            p["seq"]=ReputationStore.NextWitnessSequence(c,p);
            int count=0;
            var available=people.Values.Where(GossipCommunicationAvailable).Select(GossipHeroId).ToList();
            p["eligible"]=Json.Serialize(available);
            string player=ReadString(payload,"playerHeroStringId","");
            var due = ReputationStore.DueWitnessArrivals(c,p).Where(r=>captured.Contains(Convert.ToInt64(r["intent_id"]))).ToList();
            var superseded = ReputationStore.SupersededWitnessMessages(c,timeline,day,due);
            var updatedSenders = new Dictionary<(string,long),int>();
            foreach (var row in due)
            {
                long incident=Convert.ToInt64(row["incident_no"]);
                int version=ReadInt(row,"version",1);
                string recipient=ReadString(row,"recipient_id",""), sender=ReadString(row,"sender_id","");
                p["intent"]=row["intent_id"]; p["incident"]=incident; p["version"]=version; p["sender"]=sender; p["recipient"]=recipient;
                p["subject"]=row["subject_id"]; p["second"]=row["second_subject"]; p["realm"]=row["origin_realm"];
                p["policy"]=row["policy_version"];
                p["operationDay"]=row["operation_day"];
                if (ReadString(row,"confirming_witness","").Length>0)
                {
                    if (ResolveLocalConfirmation(c,campaign,timeline,p,row,people,player,day)) count++;
                    continue;
                }
                if (superseded.Contains(Convert.ToInt64(row["intent_id"])) ||
                    (updatedSenders.TryGetValue((sender,incident),out int corrected) && corrected>version))
                    p["outcome"]="sender_received_correction";
                else if (day-ReadDouble(row,"origin_time",day)>30) p["outcome"]="expired";
                else if (!people.TryGetValue(recipient,out var person) || !ReadBool(person,"isAlive",false)) p["outcome"]="recipient_absent";
                else if (!GossipCommunicationAvailable(person))
                {
                    ReputationStore.DeferWitnessDelivery(c,p);
                    continue;
                }
                else if (ReputationStore.HighestKnownWitnessVersion(c,p)>=version) p["outcome"]="already_known";
                else
                {
                    string seed=string.Join("|","witness.arrival.v1",campaign,timeline,incident,version,recipient);
                    var traits=files.Document(recipient,"traits.json");
                    var judgments=WitnessHearsayStakes(c,timeline,row,recipient,person,people,traits,out double bond);
                    bool harmful=ReadInt(row,"base_delta",0)<0 || ReadString(row,"conduct","")=="public_accusation";
                    double seriousness=ReadDouble(row,"seriousness",0),loyalty=GossipTrait(traits,"loyalty")/100;
                    double silence=harmful ? ReputationService.ProtectiveSilenceChance(bond,loyalty,seriousness) : 0;
                    double draw=ReputationService.DeterministicSocialRoll(seed+"|silence");
                    double inclination=Math.Clamp(ReputationService.WitnessInclination(traits)-
                        (harmful ? .20*Math.Clamp(bond/100,0,1)*loyalty : 0),0,1);
                    string revisionReason=ReadString(row,"reason","");
                    p["evidence"]=revisionReason switch { "correction" or "retracted" or "mitigated"=>"corrected",
                        "embellished"=>"allegation", _=>"credible_report" };
                    p["knowledge"]=Json.Serialize(new[]{GossipFields("observer",recipient,"sender",sender,"route",row["audience"],
                        "silent",draw<silence ? 1 : 0,"chance",silence,"roll",draw,"inclination",inclination)});
                    ReputationStore.InsertWitnessKnowledge(c,p);
                    ReputationService.ApplyWitnessReactions(c,campaign,timeline,p,judgments);
                    p["outcome"]=draw<silence ? "delivered_confidential" : "delivered";
                    ReputationStore.FinishWitnessDelivery(c,p);
                    count++;
                    ScheduleLocalConfirmation(c,p,row,people,player,day);
                    if (revisionReason is "correction" or "retracted" or "mitigated") updatedSenders[(recipient,incident)]=version;
                    if (draw>=silence && revisionReason is not ("retracted" or "mitigated"))
                        ForwardWitnessNews(c,p,row,person,people,seed,inclination,seriousness,day);
                    continue;
                }
                ReputationStore.FinishWitnessDelivery(c,p);
            }
            tx.Commit();
            if (count>0) RelationshipsService.InvalidateRelationshipPairStateCache(campaign);
            return count;
        }

        private static List<Dictionary<string,object>> WitnessHearsayStakes(ReignDbConnection c,string timeline,Dictionary<string,object> source,string recipient,
            Dictionary<string,object> person,Dictionary<string,Dictionary<string,object>> people,Dictionary<string,object> traits,out double bond)
        {
            bond=0;
            var records=new List<Dictionary<string,object>>();
            bool embellished=ReadString(source,"reason","")=="embellished";
            var original = ReadString(source,"reason","") is "correction" or "mitigated" or "retracted"
                ? ReputationStore.EarliestWitnessJudgments(c,timeline,Convert.ToInt64(source["incident_no"]),new[]{recipient}) : null;
            var previous=embellished ? ReputationStore.PriorWitnessCredits(c,Convert.ToInt64(source["incident_no"]),recipient)
                .ToDictionary(r=>(string)r["subject_id"],r=>ReadInt(r,"desired",0),StringComparer.Ordinal) : null;
            var subjects=new[]{ReadString(source,"subject_id",""),ReadString(source,"second_subject","")}
                .Where(id=>id.Length>0 && id!=recipient).Distinct(StringComparer.Ordinal).ToList();
            var pairs=RelationshipsStore.ReadPromptAudiencePairs(c,subjects.Select(id=>RelationshipsService.AmbientPairKey(id,recipient)).ToList())
                .ToDictionary(r=>(string)r["pair_key"],StringComparer.Ordinal);
            foreach (string subject in subjects)
            {
                pairs.TryGetValue(RelationshipsService.AmbientPairKey(recipient,subject),out var pair);
                int affinity=pair==null ? 0 : ReputationService.EffectiveDirectionalAffinity(pair,ReadString(pair,"hero_a_id","")==recipient);
                bond=Math.Max(bond,affinity);
                people.TryGetValue(subject,out var other);
                bool family=other!=null && GossipFamily(person,other);
                bool invested=GossipSameId(ReadString(person,"kingdomId",""),ReadString(source,"origin_realm","")) || Math.Abs(affinity)>=30;
                double stake=family || ReadInt(pair,"lover_active",0)!=0 ? 1.25 : invested ? 1 : .5;
                string conduct=ReadString(source,"conduct","");
                double temperament=WitnessTemperament(conduct,traits,family);
                double evidence=conduct=="public_accusation" ? 0 : .40;
                int basis=ReadInt(source,"base_delta",0);
                if (conduct=="repeated_house_visit" && ReadBool(source,"personal_visit_obligation",false) && original==null)
                    basis+=-18-ReadInt(source,"original_base",-4);
                int wanted=ReputationService.WitnessedChange(basis,evidence,stake,temperament);
                if (original != null)
                {
                    original.TryGetValue((recipient,subject),out var first);
                    wanted = ReputationService.CorrectedWitnessCredit(ReadInt(source,"base_delta",0),first);
                    evidence = ReadDouble(first,"evidence_weight",0);
                }
                if (embellished && previous.TryGetValue(subject,out int originalCredit))
                    wanted=originalCredit+ReputationService.WitnessedChange(ReadInt(source,"base_delta",0)-ReadInt(source,"original_base",0),
                        evidence,stake,temperament);
                records.Add(GossipFields("observer",recipient,"subject",subject,"weight",evidence,"stake",stake,"basis",basis,
                    "temperament",temperament,"desired",wanted,"prior",0,"actual",0,"status",wanted==0 ? "zero_change" : "awaiting_cutover"));
            }
            return records;
        }

        internal static double WitnessTemperament(string conduct,Dictionary<string,object> traits,bool family)
        {
            double Trait(string name)=>GossipTrait(traits,name)/100;
            if (conduct is "sovereign_humiliation" or "abuse_of_office" or "public_ruling" or "treason"
                or "government_success" or "government_failure" or "oath_kept" or "treaty_breach")
                return .5+(Trait("loyalty")+Trait("authorityRespect"))/2;
            if (conduct is "retreat" or "rout" or "arena_win" or "duel_win" or "duel_loss" or "command_defeat"
                or "field_victory" or "siege_victory" or "siege_relief" or "siege_loss" or "war_victory" or "war_loss")
                return .5+(Trait("courage")+Trait("honor"))/2;
            return .5+(Trait("honor")+Trait("traditionalism")+(family ? Trait("jealousy") : Trait("tact")))/3;
        }

        internal static List<ReputationService.WitnessContact> SpyWitnessContacts(ReignDbConnection c,
            Dictionary<string,object> p,Dictionary<string,object> presence,string agent,string sourceContact,int reach,bool informedOnly=false)
        {
            var people=ReadDictionaryList(presence,"people").Where(GossipCommunicationAvailable)
                .GroupBy(GossipHeroId,StringComparer.Ordinal).Where(g=>g.Key.Length>0)
                .ToDictionary(g=>g.Key,g=>g.First(),StringComparer.Ordinal);
            p["eligible"]=Json.Serialize(people.Keys.Where(id=>id!=(string)p["target"] && !ReadBool(people[id],"isPlayer",false)));
            p["allies"]=Json.Serialize(WorldSimulationService.TableExists(c,"ruler_agreement_history") ?
                ReputationStore.WitnessAlliedRealms(c,p) : new List<string>());
            string[] circles={"friends","clan","kingdom","allies","further"};
            string outer=reach==4 ? ReputationStore.WitnessOuterRealm(c,p) : "";
            var chosen=new List<ReputationService.WitnessContact>();
            void Send(string sender,string who,ReputationService.WitnessContact contact)
            {
                chosen.Add(contact);
                double unit=ReputationService.DeterministicSocialRoll(p["mission"]+"|"+who);
                p["due"]=(double)p["time"]+(sender==who ? 0 : contact.Local ? (1+2*unit)/24d : contact.TravelDays*(.45+.20*unit));
                p["sender"]=sender;p["recipient"]=who;p["audience"]=contact.Audience;p["recipientRealm"]=contact.Realm;
                ReputationStore.EnqueueWitnessContact(c,p);
            }
            if (informedOnly)
            {
                // An agent may contact the office's existing informant directly. Counterstatements
                // never introduce the scandal to a stranger or reveal everyone who heard it.
                var informed=ReputationStore.InformedSpyContacts(c,p);
                p["eligible"]=Json.Serialize(informed.ToArray());
                if (people.TryGetValue(agent,out var origin))
                    foreach (string who in new[]{agent,sourceContact}.Distinct(StringComparer.Ordinal))
                        if (informed.Contains(who) && people.TryGetValue(who,out var receiver))
                        {
                            var contact=who==agent ? new ReputationService.WitnessContact(who,"friends",true,0,ReadString(origin,"kingdomId",""))
                                : WitnessTravelContact(origin,receiver,"friends");
                            if (contact!=null) Send(agent,who,contact);
                        }
            }
            foreach (string senderId in new[]{sourceContact,agent}.Distinct(StringComparer.Ordinal))
            {
                if (!people.TryGetValue(senderId,out var sender)) continue;
                p["sender"]=senderId;
                foreach (var row in ReputationStore.WitnessBroadContacts(c,p))
                {
                    string who=(string)row["id"],circle=(string)row["reach"];
                    if (circle!=circles[reach] || !people.TryGetValue(who,out var recipient)) continue;
                    var contact=WitnessTravelContact(sender,recipient,circle);
                    if (contact==null || (reach==4 && outer.Length!=0 && outer!=contact.Realm)) continue;
                    if (outer.Length==0 && reach==4) outer=contact.Realm;
                    if (chosen.Any(existing=>existing.Hero==who)) continue;
                    Send(senderId,who,contact);
                    if (chosen.Count==3) return chosen;
                }
            }
            return chosen;
        }

        private static void ForwardWitnessNews(ReignDbConnection c,Dictionary<string,object> p,Dictionary<string,object> source,
            Dictionary<string,object> sender,Dictionary<string,Dictionary<string,object>> people,string seed,double inclination,double seriousness,double day)
        {
            p["sender"]=GossipHeroId(sender);
            var allied=WorldSimulationService.TableExists(c,"ruler_agreement_history") ? ReputationStore.WitnessAlliedRealms(c,p) : new();
            p["allies"]=Json.Serialize(allied);
            var contacts=ReputationStore.WitnessBroadContacts(c,p).Select(r=>people.TryGetValue((string)r["id"],out var person) ?
                    WitnessTravelContact(sender,person,(string)r["reach"]) : null).Where(r=>r!=null).ToList();
            bool wider=contacts.Any(r=>r.Audience is "kingdom" or "allies" or "further") && ReputationStore.WitnessWiderReachAvailable(c,p);
            string outer=contacts.Any(r=>r.Audience=="further") ? ReputationStore.WitnessOuterRealm(c,p) : "";
            // The same observer can have a friend and a court contact. Decide once for
            // each social circle on this arrival, and send to one actual contact per successful circle.
            foreach (var circle in contacts.GroupBy(r=>r.Audience).OrderBy(g=>g.Key,StringComparer.Ordinal))
            {
                if (!wider && (circle.Key is "kingdom" or "allies" or "further")) continue;
                double multiplier=circle.Key switch {"friends"=>1,"clan"=>.9,"kingdom"=>.75,"allies"=>.5,"further"=>.2,_=>0};
                double chance=Math.Min(.95,.05+.75*inclination+.15*seriousness)*multiplier;
                if (ReputationService.DeterministicSocialRoll(seed+"|tell|"+circle.Key)>=chance) continue;
                var contact=circle.Where(r=>r.Audience!="further" || outer.Length==0 || outer==r.Realm)
                    .OrderBy(r=>ReputationService.DeterministicSocialRoll(seed+"|person|"+r.Hero)).FirstOrDefault();
                if (contact==null) continue;
                double delay=ReputationService.DeterministicSocialRoll(seed+"|delay|"+contact.Hero);
                p["due"]=day+(contact.Local ? (1+2*delay)/24 : contact.TravelDays*(.45+.20*delay));
                p["recipient"]=contact.Hero;p["audience"]=circle.Key;p["recipientRealm"]=contact.Realm;
                ReputationStore.EnqueueWitnessContact(c,p);
            }
        }
    }
}
