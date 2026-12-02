using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private static void CheckNamedWitnessPromptMessages(string campaign, string timeline, string observer,
            string outsider, string question, string report, Action<string, bool, object> check)
        {
            const string archiveId = "inquiry_optional_archive";
            const string publicWords = "The evening is quiet.";
            const string absence = "Rhagaea — you have no report to share.";
            string attributed = "Heard report (said by this person) — " + report;
            string aside = "*I whisper to Doran* " + question + " *I face the group* " + publicWords;
            var informed = NativeSpeaker(observer, "Mira");
            var uninformed = NativeSpeaker(outsider, "Doran");
            var speakers = new[] { informed, uninformed };
            var directories = speakers.Select(s => CampaignFileService.CharacterDirectory(campaign,
                CampaignFileService.CharacterIdFrom(s))).ToArray();
            if (directories.Any(Directory.Exists))
                throw new InvalidOperationException("The named inquiry fixture requires fresh speaker directories.");
            var priorSettings = LlmProviderService.CodexPerformanceSettings.Value;
            var settings = new Dictionary<string, object>(SettingsService.LoadSettings())
            {
                ["conversationInputTokenLimit"] = 32000
            };
            LlmProviderService.CodexPerformanceSettings.Value = settings;
            try
            {
                var sync = CharactersService.PoliticalProfilesSync(TestDict("campaignId", campaign,
                    "timelineId", timeline, "worldDay", 104d, "heroes", speakers));
                if (!ReadBool(sync, "ok", false) || ReadDictionaryList(sync, "profiles").Count != speakers.Length)
                    throw new InvalidOperationException("Both named inquiry speakers need their native political profiles.");

                foreach (bool group in new[] { false, true })
                {
                    var knows = Writer(observer, question, group);
                    var unaware = Writer(outsider, question, group);
                    check("named_inquiry_reaches_only_informed_writer_after_budget_" + (group ? "social_event" : "dialogue"),
                        knows.Budgeted && unaware.Budgeted && knows.Reference.Contains(attributed)
                        && !knows.All.Contains(absence) && unaware.Reference.Contains(absence) && !unaware.All.Contains(report)
                        && knows.Latest.Contains(question) && unaware.Latest.Contains(question),
                        TestDict("informedBudgeted", knows.Budgeted, "uninformedBudgeted", unaware.Budgeted,
                            "informedReference", PromptHash(knows.Reference), "uninformedReference", PromptHash(unaware.Reference)));
                }

                // Mira heard the report but cannot hear the question whispered to Doran.
                // Doran hears the question and can answer only from his own accounts.
                var bystander = Writer(observer, aside, true);
                var recipient = Writer(outsider, aside, true);
                check("named_inquiry_final_event_messages_scope_private_question_and_accounts",
                    bystander.Budgeted && recipient.Budgeted && bystander.Latest.Contains(publicWords)
                    && !bystander.All.Contains(question) && !bystander.All.Contains("PEOPLE THE PLAYER ASKED ABOUT")
                    && !bystander.All.Contains(report) && recipient.Latest.Contains(question) && recipient.Latest.Contains(publicWords)
                    && recipient.Reference.Contains(absence) && !recipient.All.Contains(report),
                    TestDict("bystanderBudgeted", bystander.Budgeted, "recipientBudgeted", recipient.Budgeted,
                        "bystanderLatest", bystander.Latest, "recipientLatest", recipient.Latest));
            }
            finally
            {
                LlmProviderService.CodexPerformanceSettings.Value = priorSettings;
                foreach (string directory in directories)
                    if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }

            Dictionary<string, object> NativeSpeaker(string id, string name)
            {
                var profile = PromptParityProfile();
                profile["heroStringId"] = id;
                profile["name"] = name;
                profile["campaignId"] = campaign;
                profile["politicalTimelineId"] = timeline;
                return profile;
            }

            (string Reference, string Latest, string All, bool Budgeted) Writer(string hero, string input, bool group)
            {
                var speaker = hero == observer ? informed : uninformed;
                string mode = group ? "social_event" : "dialogue";
                string name = ReadString(speaker, "name", "");
                var payload = TestDict("campaignId", campaign, "timelineId", timeline, "worldDay", 104d,
                    "mode", mode, "heroStringId", hero, "speakerHeroStringId", hero, "speaker", speaker,
                    "playerHeroStringId", "inquiry_player", "playerText", input, "conversationSessionId", "inquiry_writer",
                    "attendees", group ? new[] { informed, uninformed } : new[] { speaker },
                    "activeHeroIds", group ? new[] { observer, outsider } : new[] { hero },
                    "skipSharedRelationshipHistoryGeneration", true, "actionResolutionIndex", TestDict());
                ApplyPlayerInputAudienceToPayload(payload, hero, allowInterpretation: false);
                string words = ReadString(payload, "playerText", "");
                payload["precomputedNpcRelationshipPrompt"] =
                    RelationshipsService.BuildNpcRelationshipPromptContext(campaign, hero, payload);

                var lines = new List<Dictionary<string, object>>();
                var empty = TestDict();
                const string scene = "A quiet market courtyard.";
                string archive = RenderContinuityRecord(archiveId, "reported_exchange", hero, "older", 1d,
                    1, false, new string('x', 96000));
                // An oversized optional memory isolates the allocator. The named material always
                // comes from this speaker's actual campaign rows through the production reader.
                var envelope = group
                    ? BuildEventPromptEnvelope(campaign, "inquiry_event", hero, name, "Traveler", "Traveler", words,
                        scene, payload, speaker, PromptParityCharacteristics(), PromptParityState(), empty, empty,
                        lines, lines, lines, lines, PromptParityIdentity(), archive, "")
                    : BuildDialoguePromptEnvelope(campaign, hero, name, "Traveler", "Traveler", words,
                        scene, speaker, PromptParityCharacteristics(), PromptParityState(), empty, empty,
                        lines, lines, lines, lines, PromptParityIdentity(), payload, archive, "");
                var request = BuildConversationGenerationRequest(settings, envelope, campaign, "inquiry_writer", hero,
                    words, group, group ? "inquiry_event" : "");
                var body = LlmProviderService.BuildChatRequestBody(settings, request, ReadDictionaryList(request, "messages"),
                    ActionPipelineService.ModelForRequest(settings, mode));
                var contents = ReadDictionaryList(body, "messages").Select(m => ReadString(m, "content", "")).ToList();
                var budget = ReadDictionary(envelope.Diagnostics, "promptBudgetCompaction");
                bool evicted = ReadDictionaryList(budget, "actions").Any(a => ReadString(a, "sourceId", "") == archiveId
                    && !ReadBool(a, "retained", true));
                string wireText = string.Join("\n", contents);
                bool budgeted = evicted && !wireText.Contains(archiveId)
                    && ReadBool(ReadDictionary(envelope.Diagnostics, "continuityPreflight"), "requiredSourceCoverageComplete", false);
                return (contents.SingleOrDefault(s => s.StartsWith("REFERENCE CONTEXT —", StringComparison.Ordinal)) ?? "",
                    contents.SingleOrDefault(s => s.StartsWith("LATEST PLAYER TURN ", StringComparison.Ordinal)) ?? "",
                    wireText, budgeted);
            }
        }
    }
}
