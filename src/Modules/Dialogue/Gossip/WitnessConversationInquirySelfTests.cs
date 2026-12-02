using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private static void CheckNamedWitnessConversation(ReignDbConnection c, string campaign, Action<string,bool,object> check)
        {
            const string timeline="inquiry_test", observer="inquiry_listener", outsider="inquiry_outsider",
                subject="inquiry_ruler", other="inquiry_other", protectedListener="inquiry_discreet";
            const string report="A familiar address in public — “Love, would you stay for the next dance?”";
            long incident;
            var listener = new ReputationService.WitnessExposure(observer,"clan",0,0,0,
                Array.Empty<ReputationService.WitnessStake>(),Array.Empty<ReputationService.WitnessContact>());
            var fact = new ReputationService.WitnessedFact(campaign,timeline,100,"accepted_public_words","court-word",
                "court-receipt","court-hash","public_familiarity",subject,other,subject,report,-4,.5,"credible_report");
            using (var tx=c.BeginTransaction())
            {
                ReputationStore.RecordWitnessPolicyActivation(c,timeline,"inquiry_contract");
                ReputationStore.InheritWitnessStream(c,tx,timeline,"inquiry_before_report");
                foreach (var (id,name) in new[] {(subject,"Rhagaea"),(other,"Arelion"),("inquiry_a","Samir"),
                    ("inquiry_b","Samir the Weaver"),("inquiry_c","Mara the Tanner")})
                    DialogueSelfTestStore.ExecuteSql(c,"INSERT INTO identity_roster(hero_id,canonical_name) VALUES($id,$name);",
                        GossipFields("id",id,"name",name),tx);
                incident=ReputationService.RecordWitnessedFact(c,fact,new[]{listener,listener with {Hero=protectedListener}});
                // Replay a previously persisted decision so the result is independent of the random seed.
                DialogueSelfTestStore.ExecuteSql(c,@"UPDATE witness_knowledge SET protective_silence=1
WHERE incident_no=$incident AND observer_id=$observer;",GossipFields("incident",incident,"observer",protectedListener),tx);
                for (int i=0;i<27;i++)
                {
                    var recent=fact with { Day=101+i/10d, Key="news"+i, Receipt="news"+i, Author="another_winner",
                        Subject=i<5 ? subject : "another_winner",SecondSubject="",Conduct="arena_win",
                        Summary="Another tournament victory.", Base=2 };
                    ReputationService.RecordWitnessedFact(c,recent,new[]{listener});
                }
                var order = fact with { Day=105, Kind="public_court_record", Key="inquiry_order", Receipt="order-entry",
                    Conduct="public_accusation", Subject=other, SecondSubject="", Summary="A court charge concerned the missing seal." };
                var witnesses = new[]{listener,listener with {Hero=outsider}};
                ReputationService.RecordWitnessedFact(c,order,witnesses);
                ReputationService.CorrectCourtFinding(c,order with {Day=106,Key="inquiry_amendment",Receipt="order-amendment",
                    Summary="The court withdrew its charge over the missing seal."},order.Key,new[]{listener});
                tx.Commit();
            }
            Dictionary<string,object> Ask(string who, string words, string mode="dialogue", double day=104,
                string branch=timeline, string whisper="")
            {
                var payload=GossipFields("mode",mode,"playerText",words,"worldDay",day,"timelineId",branch,
                    "playerHeroStringId","inquiry_player","activeHeroIds",new[]{who},
                    "skipSharedRelationshipHistoryGeneration",true,"actionResolutionIndex",GossipFields(),
                    "privateAudienceHeroStringId",whisper);
                return RelationshipsService.BuildNpcRelationshipPromptContext(campaign,who,payload);
            }
            string Words(Dictionary<string,object> result)=>ReadString(result,"block","");
            const string question="What have you heard about Rhagaea calling someone love at court?";
            var heard=Ask(observer,question);
            var unaware=Ask(outsider,question);
            check("open_question_can_surface_a_scandal_among_repeated_newer_victories",
                Words(Ask(observer,"Have you heard of Rhagaea?")).Contains(report),null);
            check("asked_absent_ruler_resolves_in_compact_chat_and_finds_old_specific_hearsay",
                ReadStringList(heard,"inquirySubjectIds").SequenceEqual(new[]{subject})
                && Words(heard).Contains(report) && Words(heard).Contains("Heard report (said by this person)")
                && !Words(heard).Contains("#"+incident) && ReadInt(heard,"targetCount",-1)==0,Words(heard));
            check("asking_neither_grants_the_listener_knowledge_nor_exposes_another_speakers_story",
                Words(unaware).Contains("Rhagaea — you have no report to share.") && !Words(unaware).Contains(report)
                && ReputationStore.KnownWitnessIncidents(c,GossipFields("timeline",timeline,"observer",outsider,
                    "subject",subject,"to",104d,"limit",4)).Count==0,Words(unaware));
            check("same_inquiry_uses_only_the_current_social_speaker_and_private_audience",
                Words(Ask(observer,question,"social_event")).Contains(report)
                && !Words(Ask(outsider,question,"social_event")).Contains(report)
                && !Words(Ask(observer,question,"party_chat",whisper:outsider)).Contains(report),null);
            check("known_named_report_respects_time_branch_and_secondary_subject_role",
                !Words(Ask(observer,question,day:99)).Contains(report)
                && !Words(Ask(observer,question,branch:"inquiry_before_report")).Contains(report)
                && Words(Ask(observer,"Have you heard of Arelion?")).Contains("Heard report (said to or about this person)")
                && Words(Ask(observer,"Have you heard of Arelion?")).Contains(report),null);
            const string sealQuestion="What have you heard about Arelion and the missing seal?";
            check("named_inquiry_reports_the_latest_version_each_speaker_actually_heard",
                Words(Ask(observer,sealQuestion,day:107)).Contains("withdrew its charge")
                && !Words(Ask(observer,sealQuestion,day:107)).Contains("charge concerned")
                && Words(Ask(outsider,sealQuestion,day:107)).Contains("charge concerned")
                && !Words(Ask(outsider,sealQuestion,day:107)).Contains("withdrew its charge"),null);
            check("protective_silence_keeps_detail_out_of_both_conversation_reads",
                !Words(Ask(protectedListener,question)).Contains(report)
                && !ReputationService.LoadKnownSocialContextCandidates(c,campaign,timeline,protectedListener,104,question)
                    .Any(row=>ReadString(row,"claim","").Contains(report))
                && ReputationStore.KnownWitnessIncidents(c,GossipFields("timeline",timeline,"observer",protectedListener,
                    "subject",subject,"to",104d,"limit",4)).Any(row=>Convert.ToInt64(row["incident_no"])==incident),null);
            check("ambiguous_names_and_substrings_cannot_select_an_absent_person",
                Words(Ask(observer,"Do you know Samir?")).Contains("the name is ambiguous")
                && ReadStringList(Ask(observer,"Tell me about Samir the Weaver"),"inquirySubjectIds").SequenceEqual(new[]{"inquiry_b"})
                && !ReadBool(Ask(observer,"Do you know Arhagaean?"),"namedWitnessInquiry",false)
                && ReadStringList(Ask(observer,"Any news of mara?"),"inquirySubjectIds").SequenceEqual(new[]{"inquiry_c"}),null);
            check("private_stage_direction_is_not_a_spoken_question_about_the_ruler",
                !Words(Ask(observer,"*I wonder what Rhagaea said at court.* What is for supper?")).Contains(report),null);
            check("incidental_named_statement_does_not_change_the_subject_of_the_question",
                !ReadBool(Ask(observer,"I met Rhagaea yesterday. Where are the stables?"),"namedWitnessInquiry",false)
                && !ReadBool(Ask(observer,"I met Rhagaea yesterday, where are the stables?"),"namedWitnessInquiry",false)
                && Words(Ask(observer,"I met Rhagaea yesterday. What have you heard about her?")).Contains(report),null);
            CheckNamedWitnessPromptMessages(campaign,timeline,observer,outsider,question,report,check);
        }
    }
}
