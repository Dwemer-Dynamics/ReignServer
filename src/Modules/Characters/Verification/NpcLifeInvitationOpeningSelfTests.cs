using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Reign.Shared.Characters;

namespace ReignServer
{
    internal static partial class CharactersService
    {
        private static List<Dictionary<string, object>> RunNpcLifeInvitationOpeningSelfTests(string campaign)
        {
            var results = new List<Dictionary<string, object>>();
            void Check(string id, bool pass) => results.Add(TestDict("caseId", "npc_invitation_" + id, "passed", pass, "summary", id));
            const string hero = "invitation_npc", session = "invitation_opening_session", timeline = "invitation_opening";
            var state = new NpcLivesState { CampaignId = campaign, TimelineId = timeline };
            var story = new NpcStoryInstance { Id = "invitation_story", HeroId = hero, Revision = 1, Status = "invited",
                ProposalId = "invitation_proposal", LocationName = "Zeonica", Definition = new NpcStoryDefinition {
                    Title = "An unfinished verse", Category = "brief", Phases = new List<NpcStoryPhase> {
                        new NpcStoryPhase { Title = "An unfinished verse", Prompt = "Offer a rough verse and invite a fitting line." } } } };
            state.Stories.Add(story);
            var source = TestDict("campaignId", campaign, "timelineId", timeline, "playerId", "player", "heroId", hero,
                "worldDay", 20d, "conversationSessionId", session, "npcLifeContext", "in_person",
                "npcLifeAudienceIds", new[] { "player", hero }, "npcLifeInvitationEntry", true,
                "npcLifeRequestId", story.Id, "npcStoryId", story.Id, "npcLivesRevision", 1);
            var options = new NpcLivesOptions();
            var initialOff = new NpcLivesOptions(k => k != NpcLivesOptions.InitialApproachKey, _ => null);
            var invitation = ResolveNpcLifeInvitationOpening(state, source, hero, initialOff);
            Check("explicit_owned_offer_has_its_own_feature_gate", invitation != null && NpcOpeningEnabled(initialOff, invitation)
                && !NpcOpeningEnabled(initialOff, null));
            foreach (string disabled in new[] { NpcLivesOptions.MasterKey, "npcLivesStoriesEnabled", "npcLivesBriefEnabled" })
                Check("respects_" + disabled, ResolveNpcLifeInvitationOpening(state, source, hero,
                    new NpcLivesOptions(k => k != disabled, _ => null)) == null);
            foreach (string mutation in new[] { "ordinary", "foreign_owner", "foreign_story", "stale_revision", "public_audience", "already_accepted" })
            {
                var p = DeepCloneProfileDictionary(source);
                var copy = Json.Deserialize<NpcLivesState>(Json.Serialize(state));
                if (mutation == "ordinary") p.Remove("npcLifeInvitationEntry");
                if (mutation == "foreign_owner") copy.Stories[0].HeroId = "other";
                if (mutation == "foreign_story") p["npcStoryId"] = "other";
                if (mutation == "stale_revision") p["npcLivesRevision"] = 2;
                if (mutation == "public_audience") p["npcLifeAudienceIds"] = new[] { "player", hero, "bystander" };
                if (mutation == "already_accepted") copy.Stories[0].Status = "active";
                Check("no_authority_for_" + mutation, ResolveNpcLifeInvitationOpening(copy, p, hero, options) == null);
            }
            var leave = new NpcPersonalLeave { Id = "invitation_leave", HeroId = hero, Revision = 1,
                Status = "discussing", Purpose = "Visit the seed market", ProposalId = "leave_proposal" };
            state.Leaves.Add(leave);
            var leaveSource = DeepCloneProfileDictionary(source); leaveSource["npcLifeRequestId"] = leave.Id; leaveSource["npcStoryId"] = "";
            Check("leave_introduces_the_saved_purpose_without_changing_terms",
                ResolveNpcLifeInvitationOpening(state, leaveSource, hero, initialOff)?.Reference.Contains(leave.Purpose) == true
                && !leave.DepartureDay.HasValue && !leave.ReturnDay.HasValue);
            state.Leaves.Remove(leave);

            using var c = ReignDatabase.OpenCampaignConnection(campaign);
            string generation = NpcLivesGeneration(c);
            var encounter = NpcEncounter(state, "player", hero, source);
            encounter.LastAcceptedDay = 20; encounter.SessionId = session;
            WriteNpcLives(c, state);
            CharactersSelfTestStore.InsertConversationSessions(c, TestDict("session", session, "campaign", campaign, "hero", hero, "audience", Json.Serialize(new[] { "player", hero }),
                    "payload", Json.Serialize(TestDict("timelineId", timeline))));
            var oldProvider = NpcOpeningTestProvider;
            using var release = new ManualResetEventSlim();
            int calls = 0;
            try
            {
                NpcOpeningTestProvider = (request, _) => {
                    Interlocked.Increment(ref calls);
                    if (!release.Wait(TimeSpan.FromSeconds(10))) return TestDict("ok", false);
                    return TestDict("ok", true, "content", Json.Serialize(TestDict("reply", "Would you hear the verse I have been trying to finish?",
                        "activity", "considering a verse", "receptiveness", "receptive")));
                };
                var opened = NpcLivesOpenApi("open", DeepCloneProfileDictionary(source), initialOff);
                bool called = SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 1, 2000);
                var reopened = NpcLivesOpenApi("open", DeepCloneProfileDictionary(source), initialOff);
                Check("new_invitation_bypasses_recent_greeting_but_reuses_its_pending_job", called
                    && ReadString(opened, "status", "") == "pending" && ReadString(reopened, "status", "") == "pending"
                    && ReadString(opened, "operationId", "") == ReadString(reopened, "operationId", "") && Volatile.Read(ref calls) == 1);
                release.Set();
                bool completed = SpinWait.SpinUntil(() => !ReadNpcLives(c, campaign, timeline).Encounters.Single().OpeningPending, 10000);
                var settled = ReadNpcLives(c, campaign, timeline);
                var intro = settled.Encounters.Single();
                Check("accepted_intro_has_one_turn_and_no_consent_progress_or_rewards", completed
                    && intro.OpeningText.Contains("verse") && intro.LastAcceptedDay == 20
                    && settled.OperationReceipts.TryGetValue(invitation.ReceiptKey, out var receipt) && receipt == intro.OpeningOperationId
                    && CharactersSelfTestStore.SelectConversationTurns(c, TestDict("session", session)).Count == 1
                    && settled.Stories[0].Status == "invited" && settled.Stories[0].Evidence.Count == 0 && settled.Effects.Count == 0);
                var replay = NpcLivesOpenApi("open", DeepCloneProfileDictionary(source), initialOff);
                var ordinary = DeepCloneProfileDictionary(source); ordinary.Remove("npcLifeInvitationEntry");
                var ordinaryResume = NpcLivesOpenApi("open", ordinary, options);
                Check("saved_receipt_and_clock_keep_both_reopen_routes_silent", ReadString(replay, "status", "") == "resume"
                    && ReadString(ordinaryResume, "status", "") == "resume" && Volatile.Read(ref calls) == 1
                    && Json.Deserialize<NpcLivesState>(Json.Serialize(settled)).OperationReceipts.ContainsKey(invitation.ReceiptKey));

                var poll = DeepCloneProfileDictionary(source);
                poll["generation"] = generation; poll["operationId"] = intro.OpeningOperationId;
                var finalPoll = NpcLivesOpenApi("opening", poll, initialOff);
                poll["operationId"] = "unrelated_operation";
                Check("committed_intro_remains_pollable_only_by_its_operation_with_greetings_off",
                    ReadString(finalPoll, "status", "") == "opened"
                    && ReadString(NpcLivesOpenApi("opening", poll, initialOff), "status", "") == "superseded");

                // A private answer does not accept the action. The next session
                // still carries the offer identity even after the greeting interval.
                var discussion = DeepCloneProfileDictionary(source);
                discussion["worldDay"] = 20.5d; discussion["conversationMode"] = "in_person";
                RecordAcceptedNpcLives(c, new DialogueService.AcceptedConversationUnit {
                    Campaign = campaign, Hero = hero, Player = "player", Payload = discussion,
                    Reply = "That settles the last line.", Parsed = TestDict()
                }, new List<Dictionary<string, object>> {
                    TestDict("turn_id", "verse_answer", "role", "player", "speaker_id", "player", "text", "End it on the journey home."),
                    TestDict("turn_id", "verse_reply", "role", "npc", "speaker_id", hero, "text", "That settles the last line.")
                });
                const string laterSession = "invitation_return_session";
                CharactersSelfTestStore.InsertConversationSessions(c, TestDict("session", laterSession, "campaign", campaign,
                    "hero", hero, "audience", Json.Serialize(new[] { "player", hero }), "payload", Json.Serialize(TestDict("timelineId", timeline))));
                var later = DeepCloneProfileDictionary(source);
                later["worldDay"] = 24d; later["conversationSessionId"] = laterSession;
                Check("delivered_offer_resumes_after_cooldown_when_greetings_off",
                    ReadString(NpcLivesOpenApi("open", DeepCloneProfileDictionary(later), initialOff), "status", "") == "resume"
                    && Volatile.Read(ref calls) == 1);

                release.Reset();
                Dictionary<string, object> greeting = null;
                NpcOpeningTestProvider = (request, _) => {
                    greeting = request;
                    Interlocked.Increment(ref calls);
                    if (!release.Wait(TimeSpan.FromSeconds(10))) return TestDict("ok", false);
                    return TestDict("ok", true, "content", Json.Serialize(TestDict("reply", "Good morning.", "activity", "packing")));
                };
                var next = NpcLivesOpenApi("open", DeepCloneProfileDictionary(later), options);
                bool started = SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 2, 2000);
                var retry = NpcLivesOpenApi("open", DeepCloneProfileDictionary(later), options);
                later["operationId"] = ReadString(next, "operationId", ""); later["generation"] = generation;
                var pendingPoll = NpcLivesOpenApi("opening", DeepCloneProfileDictionary(later), options);
                var waiting = ReadNpcLives(c, campaign, timeline);
                Check("delayed_approach_reuses_ordinary_job_despite_attached_offer", started
                    && ReadString(next, "status", "") == "pending" && ReadString(pendingPoll, "status", "") == "pending"
                    && ReadString(next, "operationId", "") == ReadString(retry, "operationId", "")
                    && ReadString(next, "operationId", "") == ReadString(pendingPoll, "operationId", "")
                    && waiting.Encounters.Single().LastAcceptedDay == 20.5d && Volatile.Read(ref calls) == 2);
                string arrival = greeting == null ? "" : NpcApproachInstructions(greeting)
                    + NpcLivesPromptBody(waiting, hero, "player", greeting, options);
                Check("return_omits_intro_and_activity_but_explicit_review_keeps_terms",
                    greeting != null && arrival.Contains(NpcLifeArrivalCue) && !arrival.Contains("NPC-INITIATED PERSONAL INVITATION")
                    && !arrival.Contains("Describe your request in speech")
                    && !arrival.Contains(story.Definition.Phases[0].Prompt) && !arrival.Contains("PENDING PERSONAL INVITATION")
                    && !greeting.ContainsKey("npcStoryId") && !greeting.ContainsKey("npcLifeInvitationEntry")
                    && NpcLivesPromptBody(waiting, hero, "player", discussion, options).Contains(story.Definition.Phases[0].Prompt));
                release.Set();
                bool published = SpinWait.SpinUntil(() => !ReadNpcLives(c, campaign, timeline).Encounters.Single().OpeningPending, 10000);
                var saved = ReadNpcLives(c, campaign, timeline);
                Check("ordinary_greeting_preserves_intro_source_and_pending_consent", published
                    && saved.Encounters.Single().OpeningText == "Good morning."
                    && saved.OperationReceipts.TryGetValue(invitation.ReceiptKey, out var original) && original == intro.OpeningOperationId
                    && saved.Encounters.Single().AcceptedTurns.Contains("verse_reply")
                    && CharactersSelfTestStore.SelectConversationTurns(c, TestDict("session", laterSession)).Count == 1
                    && Json.Serialize(saved.Stories.Single()) == Json.Serialize(settled.Stories.Single()) && saved.Effects.Count == 0);
                saved.Stories.Single().Revision++;
                later["npcLivesRevision"] = saved.Stories.Single().Revision;
                Check("next_story_revision_can_still_introduce", ResolveNpcLifeInvitationOpening(saved, later, hero, initialOff) != null);
            }
            finally { release.Set(); NpcOpeningTestProvider = oldProvider; }

            foreach (string mutation in new[] { "revision", "declined", "disabled", "missing_draft", "already_delivered" })
            {
                var copy = Json.Deserialize<NpcLivesState>(Json.Serialize(state));
                var pending = copy.Encounters.Single();
                pending.BeginOpening("obsolete_invitation_" + mutation, 20, 1, freshInvitation: true);
                pending.OpeningDay = 20; pending.OpeningGeneration = generation;
                pending.OpeningPayload = Json.Serialize(source);
                var payload = CreateNpcApproachPayload(copy, pending, source, "player", hero, pending.OpeningOperationId, 20, invitation);
                string instructions = NpcApproachInstructions(payload);
                Check("intro_is_scoped_not_a_continuing_activity_" + mutation, instructions.Contains("NPC-INITIATED PERSONAL INVITATION")
                    && instructions.Contains(story.Definition.Phases[0].Prompt) && instructions.Contains("still optional and unaccepted")
                    && !NpcApproachInstructions(DeepCloneProfileDictionary(payload)).Contains("NPC-INITIATED PERSONAL INVITATION"));
                var draft = SealNpcApproachDraft(payload, TestDict("reply", "Would you like to hear my verse?", "activity", "considering a verse"));
                if (mutation == "revision") copy.Stories[0].Revision++;
                if (mutation == "declined") copy.Stories[0].Status = "declined";
                if (mutation == "already_delivered") copy.OperationReceipts[invitation.ReceiptKey] = "earlier_intro";
                var currentOptions = mutation == "disabled" ? new NpcLivesOptions(k => k != "npcLivesStoriesEnabled", _ => null) : options;
                CompleteNpcOpening(c, copy, pending, TestDict(), mutation == "missing_draft" ? TestDict() : draft, generation, currentOptions);
                Check("obsolete_or_failed_intro_cannot_publish_" + mutation, !pending.OpeningPending && pending.LastAcceptedDay == 20
                    && (mutation == "already_delivered" ? copy.OperationReceipts[invitation.ReceiptKey] == "earlier_intro"
                        : !copy.OperationReceipts.ContainsKey(invitation.ReceiptKey))
                    && CharactersSelfTestStore.SelectConversationTurns(c, TestDict("session", session)).Count == 1);
            }
            return results;
        }
    }
}
