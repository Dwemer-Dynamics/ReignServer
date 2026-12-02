using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private static void CheckPublicSpeechSources(Action<string,bool,object> check)
        {
            string campaign="__gossip_test_speech_"+Guid.NewGuid().ToString("N");
            const string timeline="public_floor", player="salon_player", amenon="salon_host", caribos="salon_guest",
                ruler="salon_ruler", listener="salon_listener", outsider="salon_outside";
            const string salon="Amenon, hear me. I accuse Rhagaea of putting the court's feasts ahead of the town's grain stores.";
            const string defense="You speak of grain and feasts as though they occupy the same ledger, stranger.";
            const string mild="Amenon speaks of the court's necessity, and he is not wrong about that.";
            const string address="Love, would you stay for the next dance?";
            const string header="1084 Autumn 15 Afternoon 17:56 — in the town of Zeonica\n\n";
            var people=new[]{(player,"Adram"),(amenon,"Amenon"),(caribos,"Caribos"),(ruler,"Rhagaea"),
                    (listener,"Nera"),(outsider,"Dovoc")}
                .ToDictionary(x=>x.Item1,x=>
                {
                    var person=GossipTestHero(x.Item1,x.Item1==ruler || x.Item1==outsider ? "remote" : "town");
                    person["name"]=x.Item2; person["age"]=32; person["role"]=x.Item1==player ? "player" : "npc";
                    person["isRuler"]=x.Item1==ruler; person["kingdomId"]=x.Item1==player ? "foreign" : "empire";
                    return person;
                },StringComparer.OrdinalIgnoreCase);
            try
            {
                using var c=ReignDatabase.OpenCampaignConnection(campaign);
                string generation=ReadString(ReadMemoryPrecisionState(c),"restore_generation","");
                EnsureAcceptedConversationUnitSchema(c); EnsureConversationAgencySchema(c); EnsureIntoxicationSchema(c);
                EnsurePersonalGossipSchema(c); EnsureConversationSceneStateSchema(c); EnsureConversationContinuitySchema(c);
                CharactersService.EnsureIdentitySchema(c); ReputationService.EnsureSocialReputationSchema(c);
                RelationshipsService.EnsureMbtiRelationshipSchema(c); RelationshipsService.EnsureConversationRelationshipSchema(c);
                ReputationStore.RecordWitnessPolicyActivation(c,timeline,"public_speech_contract");
                DialogueSelfTestStore.ExecuteSql(c,"INSERT INTO identity_roster(hero_id,canonical_name) VALUES($id,$name);",
                    GossipFields("id",ruler,"name","Rhagaea"));

                AcceptedConversationUnit Unit(string beat,string actor,string playerWords,string reply,Dictionary<string,object> metadata=null)
                {
                    var present=people.Values.Where(p=>ReadString(p,"settlementId","")=="town").ToList();
                    var ids=present.Select(GossipHeroId).ToArray();
                    var payload=GossipFields("campaignId",campaign,"timelineId",timeline,"worldDay",110d,"mode","social_event",
                        "sceneTurnId",beat,"eventId","public_salon","groupTurnId",beat,"conversationSessionId","speech_session",
                        "playerHeroStringId",player,"heroStringId",actor,"playerText",playerWords,"participants",ids,
                        "sceneParticipants",present,"attendees",present,"conversationSceneState",GossipFields("current",present),
                        "opportunitySnapshot",GossipFields("scene",GossipFields("private",false,"witnessIds",ids)),
                        "groupTurnPlan",GossipFields("addressedHeroStringIds",new[]{actor==ruler ? ruler : amenon}),
                        "gossipPresence",GossipFields("schema","reign-gossip-presence-v1","rosterComplete",true,
                            "timelineId",timeline,"worldDay",110d,"people",people.Values.ToList()));
                    var parsed=metadata ?? GossipFields(); parsed["reply"]=reply;
                    return new AcceptedConversationUnit { Campaign=campaign, Hero=actor, Player=player, Location="town",
                        PlayerName=ReadString(people[player],"name",""), HeroName=ReadString(people[actor],"name",""), EventId=beat+"_"+actor,
                        EventType="social_event_turn", SceneMode="social_event", PlayerText=playerWords, Reply=reply, Timestamp=100L,
                        Generation=generation, Payload=payload, Motive=GossipFields(), Profile=people[actor], Characteristics=GossipFields(),
                        Parsed=parsed, PublishScene=true, Memories=new(), Beliefs=new(), Relationships=new(), Obligations=new(),
                        Comprehensions=new(), Continuity=new() };
                }
                Dictionary<string,object> Publish(AcceptedConversationUnit unit)
                {
                    var exchange=PublishAcceptedConversationUnit(unit,accept=>StoreSocialEventConversationExchange(campaign,unit.Payload,
                        unit.Hero,player,unit.PlayerName,unit.HeroName,unit.PlayerText,unit.Reply,unit.EventId,"public_salon",unit.Timestamp,accept));
                    return ReadDictionary(exchange,"acceptedUnit");
                }
                Dictionary<string,object> Bounds(long number=0) => GossipFields("timeline",timeline,"incident",number,
                    "observer","","result","","from",0d,"to",111d,"limit",100,"offset",0);
                List<Dictionary<string,object>> Incidents() => ReputationStore.RecentWitnessIncidents(c,Bounds());
                var first=Unit("salon_allegation",amenon,salon,header+defense);
                var published=Publish(first);
                var firstRow=Incidents().Single();
                long number=ReadLong(firstRow,"incident_no",0);
                string sourceId=ReadStringList(published,"sourceIds").Single(id=>id.EndsWith("_player",StringComparison.Ordinal));
                var source=DialogueSelfTestStore.SelectConversationTurns32(c,GossipFields("id",sourceId)).Single();
                check("salon_missing_signal_records_exact_player_source_absent_subject_zero",number>0
                    && ReadString(firstRow,"conduct","")=="public_accusation" && ReadString(firstRow,"author_id","")==player
                    && ReadString(firstRow,"subject_id","")==ruler && ReadString(firstRow,"second_subject","")==""
                    && ReadString(firstRow,"source_key","")==sourceId && ReadString(firstRow,"source_receipt","")==sourceId
                    && ReadString(firstRow,"source_hash","")==ReadString(PublicGossipSource(source),"projectionHash","")
                    && ReadInt(firstRow,"base_delta",-1)==0 && ReadString(firstRow,"summary","")=="An accusation voiced in public — “"+salon+"”",firstRow);
                var generic=GossipFields("topic","conversation","evidenceQuote",mild,"salience",25,"confidence",.9,
                    "privacy","public","existencePrivacy","public","promisedSecrecy",false);
                var second=Unit("salon_allegation",caribos,salon,header+mild,GossipFields("publicWitnessSignals",new[]{generic}));
                var other=Publish(second);
                var replay=Publish(first);
                var details=ReputationStore.WitnessIncidentReceipts(c,Bounds(number));
                var heard=details.Where(r=>ReadString(r,"kind","")=="knowledge").Select(r=>ReadString(r,"person","")).ToHashSet();
                check("salon_second_responder_and_replay_keep_one_number_and_actual_audience",
                    Incidents().Count==1 && ReadStringList(other,"sourceIds").Contains(sourceId)
                    && ReadBool(replay,"idempotentReplay",false) && heard.SetEquals(new[]{player,amenon,caribos,listener}),heard);
                string Ask(string observer,string usableName,string questionText="What have you heard about Rhagaea?")
                {
                    var text=new StringBuilder();
                    var payload=GossipFields("worldDay",111d,"timelineId",timeline,
                        "identityView",GossipFields("usableName",usableName,"safeLabel","a visiting fighter"));
                    ReputationService.AppendWitnessInquiry(text,new HashSet<string>(),c,campaign,observer,player,payload,questionText);
                    return text.ToString();
                }
                string known=Ask(listener,"Adram"),unknown=Ask(listener,""),outside=Ask(outsider,"Adram");
                check("salon_inquiry_attributes_allegation_to_observer_known_speaker_without_disclosing_identity",
                    known.Contains(salon) && known.Contains("The original speaker was Adram.") && unknown.Contains(salon)
                    && unknown.Contains("The original speaker was a visiting fighter.") && !unknown.Contains("Adram")
                    && outside.Contains("you have no report to share") && !outside.Contains(salon),null);

                const string asserted="Rhagaea diverted the promised relief to the feast.";
                var allegation=new Dictionary<string,object>(generic) { ["source"]="reply",["conduct"]="public_accusation",
                    ["subjectName"]="Rhagaea",["evidenceQuote"]=asserted };
                Publish(Unit("speaker_allegation",caribos,"What is your charge?",header+asserted,
                    GossipFields("publicWitnessSignals",new[]{allegation})));
                const string praised="I commend Rhagaea for sending relief to the town.";
                Publish(Unit("speaker_praise",amenon,"What did you think?",header+praised));
                var rows=Incidents();
                check("public_npc_declarative_claim_and_direct_commendation_bind_their_own_authors",rows.Any(r=>
                    ReadString(r,"author_id","")==caribos && ReadString(r,"conduct","")=="public_accusation"
                    && ReadString(r,"subject_id","")==ruler && ReadString(r,"summary","").Contains(asserted))
                    && rows.Any(r=>ReadString(r,"author_id","")==amenon && ReadString(r,"conduct","")=="public_commendation"
                    && ReadString(r,"subject_id","")==ruler && ReadInt(r,"base_delta",-1)==0),null);
                var privacy=new Dictionary<string,object>(generic) { ["evidenceQuote"]=salon,["privacy"]="secret" };
                var secret=Unit("protected",amenon,salon,defense,GossipFields("gossipSignals",new[]{privacy}));
                int before=rows.Count; Publish(secret);
                var incomplete=Unit("incomplete",amenon,salon,defense);
                ReadDictionary(incomplete.Payload,"gossipPresence")["rosterComplete"]=false;
                var privateUnit=Unit("private",amenon,salon,defense); privateUnit.PrivateWhisper=true;
                var speechOnly=Unit("delimited",amenon,salon,defense); speechOnly.DelimitedSpeechOnly=true;
                check("public_claim_preserves_private_incomplete_and_speech_only_boundaries",Incidents().Count==before
                    && PrepareWitnessHearing(incomplete)==null && PrepareWitnessHearing(privateUnit)==null
                    && PrepareWitnessHearing(speechOnly)==null,null);
                people["namesake"]=GossipTestHero("namesake","remote"); people["namesake"]["name"]="Rhagaea of Poros";
                Publish(Unit("ambiguous",amenon,salon,defense));
                bool ambiguous=Incidents().Count==before; people.Remove("namesake");
                const string quote="I accuse Rhagaea of diverting relief.";
                check("public_claim_rejects_namesakes_quotations_negations_hypotheticals_and_reenactments",ambiguous
                    && new[]{"He said, “"+quote+"”","‘"+quote+"’","Do I accuse Rhagaea of diverting relief?",
                        "I do not accuse Rhagaea of diverting relief.","I accuse Rhagaea of nothing.","If I accuse Rhagaea of anything, it is kindness.",
                        "Repeat after me. "+quote,"*She recites the play.* "+quote,"*She whispers.* "+quote,
                        "I love my people."}.All(raw=>DirectPublicWords(raw,amenon,people)==null)
                    && ExactPublicClaimSubject(allegation,"Rhagaea said the stores were empty.","Rhagaea said the stores were empty.",
                        player,true,people)=="" && ExactPublicClaimSubject(allegation,asserted,"Caribos said: “"+asserted+"”",
                            player,true,people)=="",null);

                people[ruler]["settlementId"]="town";
                people[ruler]["nativeLocationDescription"]="in the town of Lycaron, in the Lords Hall";
                var court=Unit("public_court",ruler,"Shall we speak here?",header+"*She nods.* "+address);
                Publish(court);
                var familiarity=Incidents().Single(r=>ReadString(r,"conduct","")=="public_familiarity");
                check("widowed_sovereign_public_vocative_binds_only_minor_familiarity_to_author",
                    ReadString(familiarity,"author_id","")==ruler && ReadString(familiarity,"subject_id","")==ruler
                    && ReadString(familiarity,"second_subject","")=="" && ReadInt(familiarity,"base_delta",0)==-4
                    && ReadString(familiarity,"summary","").EndsWith("“"+address+"”",StringComparison.Ordinal),familiarity);
                bool Risk()=>FormalCourtAddress(court,ruler,player,people,people);
                people[ruler]["spouseId"]=player; bool spouseSafe=!Risk(); people[ruler]["spouseId"]="";
                people[player]["motherId"]=ruler; bool kinSafe=!Risk(); people[player]["motherId"]="";
                people[player]["age"]=14; bool childSafe=!Risk(); people[player]["age"]=32;
                people[ruler]["nativeLocationDescription"]="by the common well"; bool informalSafe=!Risk();
                check("public_endearment_excludes_family_spouse_child_informal_meetings_and_reported_words",
                    spouseSafe && kinSafe && childSafe && informalSafe
                    && new[]{"I love my people.","She called him ‘love’.","I would never call you love.",
                        "*She whispers.* "+address,"“"+address+"”","In the play she says, "+address}
                        .All(raw=>DirectPublicWords(raw,player,people)==null),null);

                people[player]["name"]="Michael"; people[player]["clanId"]="Howarton"; people[player]["kingdomId"]="";
                people[ruler]["clanId"]="Pethros"; people[ruler]["nativeLocationClass"]="formal";
                people[listener]["name"]="Matha of Erebulos"; people[caribos]["name"]="Mina";
                AcceptedConversationUnit Feast(string beat,string words,string reaction="")
                {
                    var turn=Unit(beat,ruler,"The table has my thanks.",header+words,
                        GossipFields("reactionTargetHeroStringId",reaction));
                    turn.Payload["templateId"]="feast_empire";
                    ReadDictionary(turn.Payload,"groupTurnPlan")["addressedHeroStringIds"]=Array.Empty<string>();
                    turn.Payload["groupTurnResponses"]=new[] {GossipFields("heroStringId",caribos,"reply","We heard the toast.")};
                    return turn;
                }
                bool PublishedWords(string words) => Incidents().Any(r=>ReadString(r,"conduct","")=="public_familiarity"
                    && ReadString(r,"author_id","")==ruler && ReadString(r,"subject_id","")==ruler && ReadString(r,"second_subject","")==""
                    && ReadInt(r,"base_delta",0)==-4 && ReadString(r,"summary","").EndsWith("“"+words+"”",StringComparison.Ordinal));
                const string chew="And you, love — chew.";
                const string defended="And you, love — you have defended my evening more thoroughly than any garrison I have ever posted.";
                const string course="Eat the next course slowly, love.";
                const string farewell="Michael, love.";
                const string glance="*A glance sideways at Michael, dry over the rim, and not one denar of it hidden.* ";
                var defendedTurn=Feast("toast","We have heard the table. "+glance+defended+" Chew.",caribos);
                var acceptedToast=Publish(defendedTurn);
                var toastFact=Incidents().SingleOrDefault(r=>ReadString(r,"summary","").EndsWith("“"+defended+"”",StringComparison.Ordinal)) ?? GossipFields();
                var listeners=ReputationStore.WitnessIncidentReceipts(c,Bounds(ReadLong(toastFact,"incident_no",0)))
                    .Where(r=>ReadString(r,"kind","")=="knowledge").Select(r=>ReadString(r,"person","")).ToHashSet();
                check("historical_feast_visible_named_gaze_overrides_overall_reply_and_preserves_actual_words",
                    PublishedWords(defended) && ReadStringList(acceptedToast,"sourceIds").Contains(ReadString(toastFact,"source_key",""))
                    && listeners.Contains(listener) && !listeners.Contains(outsider)
                    && DirectPublicWords(defendedTurn.Reply,caribos,people,true,true)?.Addressee==player,toastFact);

                Publish(Feast("arrival","There is room at the table. *A glance sideways at Michael, dry and warm both.* "+chew));
                Publish(Feast("side_talk","The table has earned this. *She sets her cup down, her eyes returning to him.* "+course,player));
                Publish(Feast("farewells","Safe roads, all of you. *A small bow toward the benches.* The plates are done. "+farewell,player));
                check("historical_feast_distinct_open_medial_and_final_vocatives_bind_named_or_actual_player_reply",
                    PublishedWords(chew) && PublishedWords(course) && PublishedWords(farewell),null);

                int beforeControl=Incidents().Count;
                var ambiguousFloor=Feast("group_change","The hall is full. *A dry glance down the table.* Eat, all of you. Chew, love.",caribos);
                Publish(ambiguousFloor);
                foreach (string words in new[]{"*A glance sideways at Michael.* “"+chew+"”",
                    "*She reenacts the toast before the table.* "+farewell,
                    "Once she said: "+farewell,"A toast to the day. *She whispers for his ears only.* "+farewell,
                    "Aurelia, love.","She said Michael, love.","“The evening ends. *She nods.* "+farewell+" *She smiles.* Tomorrow.”",
                    "I love the old songs.","Faith, love, and hope endure.","In a story, she says: Michael, love.",
                    "The old saying is that love endures.","*Michael, love.* Good evening.",
                    "Michael, love. *She mouths the words without a sound.*","Love, would you stay? *An unfinished direction"})
                    Publish(Feast("unsafe_"+PromptHash(words).Substring(0,10),words,player));
                check("historical_feast_ambiguous_group_story_private_narration_and_ordinary_speech_stay_unpublished",
                    Incidents().Count==beforeControl,null);

                bool AtFeast()=>FormalCourtAddress(defendedTurn,ruler,player,people,people);
                bool explicitIndependent=AtFeast();
                people[player].Remove("kingdomId"); bool missingKingdom=!AtFeast();
                people[player]["kingdomId"]=""; people[player].Remove("clanId"); bool missingClan=!AtFeast();
                people[player]["clanId"]="Howarton"; people[player]["kingdomId"]="Howarton"; bool ownMapFaction=AtFeast();
                check("independent_feast_visitor_requires_native_clan_or_affiliation_without_assuming_kinship",
                    explicitIndependent && missingKingdom && missingClan && ownMapFaction,null);

                const string oath="Stand beside me, love.";
                var classified=new Dictionary<string,object>(generic) {["source"]="reply",["conduct"]="public_familiarity",["evidenceQuote"]=oath};
                AcceptedConversationUnit Guild(string beat,Dictionary<string,object> metadata=null)=>Unit(beat,amenon,
                    "The guild is assembled.",header+"*He steps forward at the guild's public oath ceremony.* "+oath,metadata);
                beforeControl=Incidents().Count;
                Publish(Guild("nonroyal_unclassified"));
                bool discretion=Incidents().Count==beforeControl;
                Publish(Guild("nonroyal_classified",GossipFields("publicWitnessSignals",new[]{classified})));
                bool qualified=Incidents().Count==beforeControl+1 && Incidents().Any(r=>
                    ReadString(r,"author_id","")==amenon && ReadString(r,"conduct","")=="public_familiarity"
                    && ReadString(r,"summary","").EndsWith("“"+oath+"”",StringComparison.Ordinal));
                people[amenon]["motherId"]=player;
                Publish(Guild("nonroyal_related",GossipFields("publicWitnessSignals",new[]{classified})));
                people[amenon]["motherId"]="";
                var secrecy=new Dictionary<string,object>(classified) {["existencePrivacy"]="private"};
                Publish(Guild("nonroyal_private",GossipFields("publicWitnessSignals",new[]{classified},"gossipSignals",new[]{secrecy})));
                check("public_etiq_nonroyal_model_classification_respects_kinship_secrecy_and_ordinary_uncharged_turns",
                    discretion && qualified && Incidents().Count==beforeControl+1,null);

                const string praisedClause="Rhagaea returned the relief to the town.";
                var approval=new Dictionary<string,object>(allegation) {["conduct"]="public_commendation",["evidenceQuote"]=praisedClause};
                const string multiple="I have read the public accounts. *He sets the ledger on the table.* ";
                beforeControl=Incidents().Count;
                Publish(Unit("linked_multispan",amenon,"What did the accounts say?",header+multiple+praisedClause+" The clerk is ready.",
                    GossipFields("publicWitnessSignals",new[]{approval})));
                bool linked=Incidents().Any(r=>ReadString(r,"conduct","")=="public_commendation" && ReadString(r,"subject_id","")==ruler
                    && ReadString(r,"author_id","")==amenon && ReadString(r,"summary","").EndsWith("“"+praisedClause+"”",StringComparison.Ordinal));
                var hidden=new Dictionary<string,object>(approval) {["promisedSecrecy"]=true};
                Publish(Unit("linked_private",amenon,"What did she do?",header+multiple+praisedClause,
                    GossipFields("publicWitnessSignals",new[]{approval},"gossipSignals",new[]{hidden})));
                check("classified_public_claim_binds_unique_complete_spoken_clause_and_honors_other_privacy_signal",
                    Incidents().Count==beforeControl+1 && linked
                    && ExactPublicClaimSubject(approval,praised,multiple+praised,amenon,true,people)==ruler
                    && ExactPublicClaimSubject(approval,praisedClause,multiple+praisedClause+" "+praisedClause,amenon,true,people)==""
                    && ExactPublicClaimSubject(approval,praisedClause,multiple+"I heard that "+praisedClause,amenon,true,people)==""
                    && ExactPublicClaimSubject(approval,praisedClause,multiple+"“"+praisedClause+"”",amenon,true,people)=="",null);

                const string namedWords = "I accuse Rhagaea of diverting the town's flour.";
                const string occasion = "Artisan Salon";
                const string question = "What have you heard about Rhagaea and the Artisan Salon?";
                var named = Unit("named_venue", amenon, namedWords, header + defense);
                named.Payload["conversationSessionId"] = "social_event_public_salon";
                named.Payload["templateId"] = "fair_empire";
                named.Payload["displayName"] = occasion;
                var namedPublished = Publish(named);
                string namedId = ReadStringList(namedPublished,"sourceIds").Single(id => id.EndsWith("_player",StringComparison.Ordinal));
                var namedSource = DialogueSelfTestStore.SelectConversationTurns(c,GossipFields("id",namedId)).Single();
                var namedRow = Incidents().Single(r => ReadString(r,"source_key","") == namedId);
                string namedSummary = "An accusation voiced in public at “" + occasion + "” — “" + namedWords + "”";
                check("public_words_carry_the_native_gathering_on_their_exact_accepted_version",
                    ReadString(namedRow,"summary","") == namedSummary && ReadString(namedRow,"author_id","") == player
                    && ReadString(namedRow,"subject_id","") == ruler && ReadInt(namedRow,"base_delta",-1) == 0
                    && ReadString(namedRow,"source_hash","") == ReadString(PublicGossipSource(namedSource),"projectionHash","")
                    && ReadString(Incidents().Single(r => ReadLong(r,"incident_no",0) == number),"summary","")
                        == "An accusation voiced in public — “" + salon + "”",namedRow);

                var persistedRows = new List<Dictionary<string,object>> { namedSource };
                bool With(string key,string value)
                {
                    object saved = named.Payload[key];
                    named.Payload[key] = value;
                    try { return PublicWitnessGathering(named,persistedRows) != ""; }
                    finally { named.Payload[key] = saved; }
                }
                named.PrivateWhisper = true;
                bool privateOmitted = PublicWitnessGathering(named,persistedRows) == "";
                named.PrivateWhisper = false;
                var mixed = new List<Dictionary<string,object>> { namedSource, GossipFields("channel","social_event","session_id","other") };
                check("public_gathering_requires_the_same_committed_session_and_a_named_public_event",
                    privateOmitted && PublicWitnessGathering(named,persistedRows) == occasion
                    && !With("eventId","other_event") && !With("templateId","generated_wilderness") && !With("templateId","party_chat")
                    && !With("templateId","") && !With("displayName","") && !With("displayName","Artisan\nSalon")
                    && PublicWitnessGathering(named,mixed) == "",null);

                string firsthand = Ask(listener,"Adram",question);
                string uninformed = Ask(outsider,"",question);
                var relay = GossipFields("timeline",timeline, "incident",ReadLong(namedRow,"incident_no",0), "time",110.5d,
                    "version",1, "evidence","credible_report", "knowledge",Json.Serialize(new[]{
                        GossipFields("observer",outsider,"sender",listener,"route","friends","silent",0,"chance",0d,"roll",.5d,"inclination",.5d) }));
                relay["seq"] = ReputationStore.NextWitnessSequence(c,relay);
                ReputationStore.InsertWitnessKnowledge(c,relay);
                string secondhand = Ask(outsider,"",question);
                check("named_gathering_inquiry_distinguishes_witness_telling_and_uninformed_outsider",
                    firsthand.Contains("Witnessed (said to or about this person) — " + namedSummary)
                    && uninformed.Contains("you have no report to share") && !uninformed.Contains(occasion)
                    && secondhand.Contains("Heard report (said to or about this person) — " + namedSummary)
                    && secondhand.Contains("Its audience and onward circulation are unspecified.")
                    && secondhand.Contains("The original speaker was a visiting fighter.") && !secondhand.Contains("Witnessed (")
                    && secondhand.Contains("Identify a teller, other listeners or further spread only when your sources name them."),null);
            }
            catch (Exception ex) { check("public_speech_source_fixture_completed",false,ex.ToString()); }
            finally { ReignPostgreSqlStorage.DropCampaign(campaign); }
        }
    }
}
