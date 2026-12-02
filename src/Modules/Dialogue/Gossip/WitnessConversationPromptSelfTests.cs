using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Reign.Core.Contracts.World;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private const string BattlefieldRuling = "Halthdar has ruled in favor of Skylfing. Hrafnvik leaves court embittered, and the feud between the houses remains unresolved.";
        private const string MineRuling = "Raganvad has ruled in favor of Isyaroving. Svarovich leaves court embittered, and the feud between the houses remains unresolved.";
        private const string CouncilGrant = "The recorded decision: Give the village a relief grant.";
        private const string TournamentWin = "Halthdar won the tournament at Thronderlag.";
        private const string SalonClaim = "I have heard of his decisions — the mine dispute, the grant to the Sturgian village — but the particulars of his rule, the way he governs the people between the proclamations, has not come to me.";
        private const string SalonRepeat = "As for the rest, I have heard of the mine dispute, the village grant, and that Caladog was taken and then released.";

        private static void CheckNamedWitnessPromptMessages(string campaign, string timeline, string observer,
            string outsider, string question, string report, Action<string, bool, object> check)
        {
            const string archiveId = "inquiry_optional_archive";
            const string publicWords = "The evening is quiet.";
            const string absence = "Rhagaea — you have no report to share.";
            const string questionAboutReports = "What have you heard about Ildra's food and security reports, Rhagaea calling someone love, and Arelion's missing seal?";
            const string verdict = "Ildra ruled in favor of the eastern house.";
            const string aftermath = "The feud between the two houses remains unresolved.";
            const string foodFinding = "Most holdings covered by the report had food in store.";
            const string orderFinding = "Good order held in most of the holdings covered by the report.";
            const string topicOnly = "Ildra became the subject of an earlier kingdom-wide food report.";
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
                SeedNamedInquiryReports(campaign, timeline, observer, topicOnly, verdict, aftermath);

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

                    var informedReports = Writer(observer, questionAboutReports, group, includePublicHistory: true);
                    var outsideReports = Writer(outsider, questionAboutReports, group, includePublicHistory: true);
                    string mode = group ? "social_event" : "dialogue";
                    check("named_inquiry_final_writer_preserves_findings_and_speaker_version_" + mode,
                        informedReports.Budgeted && outsideReports.Budgeted && informedReports.Latest.Contains(questionAboutReports)
                        && informedReports.Reference.Contains(foodFinding) && informedReports.Reference.Contains(orderFinding)
                        && informedReports.Reference.Split('\n').Any(line => line.TrimEnd().EndsWith(topicOnly, StringComparison.Ordinal))
                        && informedReports.Reference.Contains(attributed)
                        && informedReports.Reference.Contains("The court withdrew its charge over the missing seal.")
                        && !informedReports.Reference.Contains("A court charge concerned the missing seal.")
                        && outsideReports.Reference.Contains("Ildra — you have no report to share.")
                        && outsideReports.Reference.Contains("A court charge concerned the missing seal.")
                        && !outsideReports.Reference.Contains("The court withdrew its charge over the missing seal.")
                        && !outsideReports.All.Contains(foodFinding) && !outsideReports.All.Contains(orderFinding)
                        && !outsideReports.All.Contains(report),
                        TestDict("informed", PromptHash(informedReports.Reference), "outside", PromptHash(outsideReports.Reference)));
                    check("named_inquiry_final_writer_keeps_report_scope_and_distinguishes_speculation_" + mode,
                        new[] { informedReports, outsideReports }.All(writer => writer.Budgeted
                            && writer.Reference.Contains("Keep qualifiers such as one, some or most with the claim.")
                            && writer.Reference.Contains("place, participant, action or cause only when an account you know supports it.")
                            && writer.Reference.Contains("One remark establishes one occasion.")
                            && writer.Reference.Contains("as your own opinion.")),
                        TestDict("informed", PromptHash(informedReports.Reference), "outside", PromptHash(outsideReports.Reference)));
                    check("named_inquiry_final_writer_keeps_public_verdict_and_unresolved_aftermath_" + mode,
                        new[] { informedReports, outsideReports }.All(writer => writer.Budgeted
                            && writer.Reference.Contains("Public announcement: House ruling: " + verdict)
                            && writer.Reference.Contains(aftermath) && writer.Reference.Contains("If only the topic is known")
                            && writer.Reference.Contains("decline to share") && writer.Reference.Contains("corrected or withdrawn")
                            && writer.Reference.Contains("style examples and unrelated facts supply no evidence")),
                        TestDict("informed", PromptHash(informedReports.Reference), "outside", PromptHash(outsideReports.Reference)));

                    const string single = "What reports, if any, have reached you about Halthdar’s rule, and what did they say?";
                    const string both = "What have you heard about the rulings of Halthdar and Raganvad?";
                    var publicQuestion = Writer(outsider, single, group, includePublicHistory: true, legacyMemory: !group);
                    var twoPeople = Writer(outsider, both, group, includePublicHistory: true);
                    var generalNews = Writer(outsider, "What news has reached the court?", group, includePublicHistory: true);
                    check("named_inquiry_public_news_matches_the_deciding_person_" + mode,
                        publicQuestion.Budgeted && publicQuestion.Reference.Contains("Halthdar — you have no report to share.")
                        && publicQuestion.Reference.Contains(BattlefieldRuling) && publicQuestion.Reference.Contains(TournamentWin)
                        && !publicQuestion.All.Contains(MineRuling) && !publicQuestion.All.Contains(CouncilGrant)
                        && !publicQuestion.All.Contains("salon_raganvad_mine") && !publicQuestion.All.Contains("salon_veche_grant"),
                        TestDict("reference", PromptHash(publicQuestion.Reference), "legacyMemory", !group,
                            "budgeted", publicQuestion.Budgeted,
                            "packetHasRuling", publicQuestion.Memory.Contains(BattlefieldRuling),
                            "packetHasTournament", publicQuestion.Memory.Contains(TournamentWin),
                            "writerHasRuling", publicQuestion.Reference.Contains(BattlefieldRuling),
                            "writerHasTournament", publicQuestion.Reference.Contains(TournamentWin),
                            "writerHasPersonalReportAbsence", publicQuestion.Reference.Contains("Halthdar — you have no report to share."),
                            "writerHasUnrelatedNews", publicQuestion.All.Contains(MineRuling) || publicQuestion.All.Contains(CouncilGrant)
                                || publicQuestion.All.Contains("salon_raganvad_mine") || publicQuestion.All.Contains("salon_veche_grant")));
                    check("named_inquiry_multiple_rulers_keep_both_public_sources_" + mode,
                        twoPeople.Budgeted && twoPeople.Reference.Contains(BattlefieldRuling) && twoPeople.Reference.Contains(MineRuling)
                        && !twoPeople.All.Contains(CouncilGrant), TestDict("reference", PromptHash(twoPeople.Reference)));
                    check("ordinary_news_retains_other_ruler_and_council_bulletins_" + mode,
                        generalNews.Budgeted && generalNews.Reference.Contains(MineRuling) && generalNews.Reference.Contains(CouncilGrant)
                        && !generalNews.Reference.Contains("PEOPLE THE PLAYER ASKED ABOUT"), TestDict("reference", PromptHash(generalNews.Reference)));

                    if (group)
                    {
                        var floor = Writer(outsider, single, true, includePublicHistory: true, floorLines: new()
                        {
                            FloorLine("salon_amenon", "lord_1_35", "Amenon", SalonClaim),
                            FloorLine("salon_byram", "CharacterObject_2657", "Byram of the Forest People", SalonRepeat)
                        });
                        bool Original(string turn, string speaker, string quote) => floor.OtherSpeakers.Any(message =>
                            message.Contains("\"turnId\":\"" + turn + "\"") && message.Contains("\"actor\":\"witness_" + PromptHash(speaker)[..16] + "\"")
                            && message.Contains(quote));
                        check("named_inquiry_floor_repetition_keeps_its_sources_without_corroboration",
                            floor.Budgeted && Original("salon_amenon", "lord_1_35", SalonClaim)
                            && Original("salon_byram", "CharacterObject_2657", SalonRepeat)
                            && floor.Reference.Contains(BattlefieldRuling) && !floor.All.Contains(MineRuling) && !floor.All.Contains(CouncilGrant)
                            && floor.Reference.Contains("Repetition supplies no independent confirmation."),
                            TestDict("reference", PromptHash(floor.Reference), "floor", floor.OtherSpeakers.Select(PromptHash).ToArray()));
                    }
                }
                var winter = Writer(observer, "What have you heard about Ildra's winter reports?", false, worldDay: 110d);
                check("named_inquiry_final_writer_preserves_adverse_report_scope", winter.Budgeted
                    && winter.Reference.Contains("At least one surveyed fief ran out of food for several days.")
                    && winter.Reference.Contains("Some surveyed fiefs had low security and several days without improvement."),
                    TestDict("reference", PromptHash(winter.Reference)));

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

            Dictionary<string,object> FloorLine(string turn, string id, string name, string words) =>
                TestDict("turnId", turn, "role", "npc", "speakerHeroStringId", id, "speaker", name, "text", words,
                    "exchangeId", turn, "sessionId", "inquiry_writer", "worldDay", 106d, "visibility", "public");

            (string Reference, string Latest, string All, bool Budgeted, string[] OtherSpeakers, string Memory) Writer(
                string hero, string input, bool group, bool includePublicHistory = false, double worldDay = 104d,
                bool legacyMemory = false, List<Dictionary<string,object>> floorLines = null)
            {
                var speaker = hero == observer ? informed : uninformed;
                string mode = group ? "social_event" : "dialogue";
                string name = ReadString(speaker, "name", "");
                var payload = TestDict("campaignId", campaign, "timelineId", timeline, "worldDay", includePublicHistory ? 107d : worldDay,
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
                string memoryText = "";
                if (includePublicHistory)
                {
                    var offline = TestDict("legacyMemoryMode", legacyMemory, "enableSemanticMemory", false,
                        "enableMinimeMemoryWorker", false, "enableMinimeMemoryReranking", false);
                    var memory = BuildNpcMemoryPacket(campaign, hero, "inquiry_player", "", words, 2500, payload, offline);
                    memoryText = ReadString(memory, "memoryPacket", "");
                    archive = memoryText + "\n\n" + archive;
                }
                // An oversized optional memory isolates the allocator. The named material always
                // comes from this speaker's actual campaign rows through the production reader.
                var envelope = group
                    ? BuildEventPromptEnvelope(campaign, "inquiry_event", hero, name, "Traveler", "Traveler", words,
                        scene, payload, speaker, PromptParityCharacteristics(), PromptParityState(), empty, empty,
                        floorLines ?? lines, lines, lines, lines, PromptParityIdentity(), archive, "")
                    : BuildDialoguePromptEnvelope(campaign, hero, name, "Traveler", "Traveler", words,
                        scene, speaker, PromptParityCharacteristics(), PromptParityState(), empty, empty,
                        lines, lines, lines, lines, PromptParityIdentity(), payload, archive, "");
                var request = BuildConversationGenerationRequest(settings, envelope, campaign, "inquiry_writer", hero,
                    words, group, group ? "inquiry_event" : "");
                var body = LlmProviderService.BuildChatRequestBody(settings, request, ReadDictionaryList(request, "messages"),
                    ActionPipelineService.ModelForRequest(settings, mode));
                var messages = ReadDictionaryList(body, "messages");
                var contents = messages.Select(m => ReadString(m, "content", "")).ToList();
                var budget = ReadDictionary(envelope.Diagnostics, "promptBudgetCompaction");
                bool evicted = ReadDictionaryList(budget, "actions").Any(a => ReadString(a, "sourceId", "") == archiveId
                    && !ReadBool(a, "retained", true));
                string wireText = string.Join("\n", contents);
                bool budgeted = evicted && !wireText.Contains(archiveId)
                    && ReadBool(ReadDictionary(envelope.Diagnostics, "continuityPreflight"), "requiredSourceCoverageComplete", false);
                return (contents.SingleOrDefault(s => s.StartsWith("REFERENCE CONTEXT —", StringComparison.Ordinal)) ?? "",
                    contents.SingleOrDefault(s => s.StartsWith("LATEST PLAYER TURN ", StringComparison.Ordinal)) ?? "",
                    wireText, budgeted, messages.Where(m => ReadString(m, "role", "") == "user").Select(m => ReadString(m, "content", ""))
                        .Where(content => content.StartsWith("HISTORICAL OTHER CHARACTER / NARRATOR ", StringComparison.Ordinal)).ToArray(), memoryText);
            }
        }

        private static void SeedNamedInquiryReports(string campaign, string timeline, string observer, string topicOnly,
            string verdict, string aftermath)
        {
            const string ruler = "inquiry_weekly_ruler";
            using var c = ReignDatabase.OpenCampaignConnection(campaign);
            WorldSimulationService.EnsureWorldHistorySchema(c);
            var files = RelationshipsService.RelationshipFileSnapshot.Capture(campaign, timeline, new[] { ruler, observer });
            using var tx = c.BeginTransaction();
            DialogueSelfTestStore.ExecuteSql(c, "INSERT INTO identity_roster(hero_id,canonical_name) VALUES($id,'Ildra');",
                TestDict("id", ruler), tx);
            var entries = new List<Dictionary<string,object>>();
            foreach (var (domain, archetype, flag, worldDay) in new[] { ("food", "provider_of_the_realm", "", 97),
                ("food", "provider_of_the_realm", "broadSupply", 102), ("security", "keeper_of_order", "broadOrder", 102),
                ("food", "starving_crown", "anyFiveDayStarvation", 109), ("security", "lawless_crown", "lowShare", 109) })
            {
                string key = "realm|" + ruler + "|90|" + domain + "|" + worldDay / 7;
                string receipt = "inquiry_weekly_" + domain + "_" + worldDay;
                string summary = flag.Length == 0 ? topicOnly : "Ildra became the subject of a "
                    + (worldDay == 109 ? "winter " : "kingdom-wide ") + domain + " report.";
                var witness = TestDict("schema", Reign.Core.Contracts.Relationships.ReignWitnessOutcomeRules.Schema,
                    "source", key, "subject", ruler, "access", "official_result", "listeners", new[] { observer },
                    "people", new[] { GossipTestHero(ruler), GossipTestHero(observer) });
                var data = TestDict("sourceEventId", key, "subjectId", ruler, "role", "ruler", "archetypeId", archetype,
                    "provenanceSummary", summary, "eligibleFiefs", 4, "recovery", false, "witnessOutcome", witness);
                if (flag.Length > 0) data[flag] = flag == "lowShare" ? 0.5d : (object)true;
                var entry = TestDict("eventId", receipt, "eventType", "social_outcome", "source", "reign_social",
                    "sequence", 100 + entries.Count, "worldDay", worldDay, "correlationId", key, "summary", summary, "payload", data);
                entries.Add(entry);
                if (ReputationService.AcceptNativeWitnessOutcome(c, campaign, timeline, data, receipt, worldDay, files) <= 0)
                    throw new InvalidOperationException("Native inquiry fixture did not register the " + domain + " report.");
            }
            // The ruling predates the six-item ambient public-news window. Both writers have to
            // retrieve the archived public projection independently of their private witness accounts.
            for (int i = 0; i <= 7; i++)
            {
                var article = new ReignNewsArticle { Id = "inquiry_bulletin_" + i, Category = ReignNewsCategories.ClanRulings,
                    WorldDay = 90 + i, PublicationDay = 90 + i, Title = i == 0 ? "House ruling" : "Market bulletin",
                    Body = i == 0 ? verdict : "The weekly market opened.", Consequences = i == 0 ? aftermath : "" };
                entries.Add(TestDict("eventId", article.Id, "sequence", 80 + i, "worldDay", article.PublicationDay,
                    "eventType", "public_announcement", "source", "reign_public_news", "disseminationClass", "major_world",
                    "summary", article.Text, "payload", ReignPublicNews.Snapshot(article),
                    "entities", i == 0 ? new[] { TestDict("entityId", ruler, "entityType", "hero", "name", "Ildra",
                        "role", "announcement subject") } : Array.Empty<Dictionary<string,object>>()));
            }
            // Reproduce the competing public offices on the Zeonica salon's original final wire.
            // The native clan notice records both disputants under actor/target, while its text names the arbiter.
            const string halthdar = "salon_halthdar", raganvad = "salon_raganvad";
            foreach (var (id, name) in new[] { (halthdar, "Halthdar"), (raganvad, "Raganvad") })
                DialogueSelfTestStore.ExecuteSql(c, "INSERT INTO identity_roster(hero_id,canonical_name) VALUES($id,$name);",
                    TestDict("id", id, "name", name), tx);
            var notices = new[]
            {
                new ReignNewsArticle { Id = "salon_halthdar_order", Category = ReignNewsCategories.ClanRulings,
                    Title = "News from the Royal Court", Body = "Halthdar of Nords has heard a dispute between Skylfing and Hrafnvik. Two commanders dispute responsibility for a costly battlefield order.",
                    Consequences = BattlefieldRuling, ActorId = "skylfing_leader", ActorName = "Skylfing", TargetId = "hrafnvik_leader", TargetName = "Hrafnvik" },
                new ReignNewsArticle { Id = "salon_raganvad_mine", Category = ReignNewsCategories.ClanRulings,
                    Title = "News from the Royal Court", Body = "Raganvad of Sturgians has heard a dispute between Isyaroving and Svarovich. The clans dispute their shares of revenue from a productive mine.",
                    Consequences = MineRuling, ActorId = "isyaroving_leader", ActorName = "Isyaroving", TargetId = "svarovich_leader", TargetName = "Svarovich" },
                new ReignNewsArticle { Id = "salon_veche_grant", Category = ReignNewsCategories.Government,
                    Title = "The Reign Herald", Body = "Sturgia — Grand Veche. DECIDED — Relieve an impoverished village. " + CouncilGrant,
                    ActorId = raganvad, ActorName = "Raganvad" }
            };
            for (int i = 0; i < notices.Length; i++)
            {
                var article = notices[i];
                article.PublicationDay = article.WorldDay = 101 + i;
                var participants = new[] { (article.ActorId, article.ActorName), (article.TargetId, article.TargetName) }
                    .Where(person => person.Item1.Length > 0).Select(person => TestDict("entityId", person.Item1,
                        "entityType", "hero", "name", person.Item2, "role", "announcement subject")).ToArray();
                entries.Add(TestDict("eventId", article.Id, "sequence", 91 + i, "worldDay", article.PublicationDay,
                    "eventType", "public_announcement", "source", "reign_public_news", "disseminationClass", "major_world",
                    "summary", article.Text, "payload", ReignPublicNews.Snapshot(article), "entities", participants));
            }
            entries.Add(TestDict("eventId", "salon_thronderlag_result", "sequence", 94, "worldDay", 100d,
                "eventType", "tournament_finished", "source", "bannerlord_native", "disseminationClass", "ordinary",
                "summary", TournamentWin, "entities", new[] { TestDict("entityId", halthdar, "entityType", "hero", "name", "Halthdar", "role", "winner") }));
            var events = entries.Select(entry => PersistenceService.PrepareWorldHistoryEvent(entry,
                DateTimeOffset.UtcNow.ToString("O"))).ToList();
            if (PersistenceService.InsertWorldHistoryPostgreSqlBulk(c, tx, campaign, timeline, events) != events.Count)
                throw new InvalidOperationException("Named inquiry fixture history did not persist its exact source records.");
            tx.Commit();
        }
    }
}
