using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Reign.Core.Contracts.Relationships;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private static void RunPublicWitnessGossipSelfTests(Action<string, bool, object> check)
        {
            if (!ReignPostgreSqlStorage.Options.IsValidation || string.IsNullOrWhiteSpace(Program.CampaignsRootOverride.Value))
                throw new InvalidOperationException("Witness fixtures require isolated Verification Lab state.");
            CheckPublicSpeechSources(check);
            var priorSettings = LlmProviderService.CodexPerformanceSettings.Value;
            string campaign = "__gossip_test_witness_" + Guid.NewGuid().ToString("N");
            var settings = SettingsService.DefaultSettings();
            settings["personalGossipEnabled"] = true;
            settings["personalGossipShareAdjustment"] = 100;
            settings["personalGossipDisclosureAdjustment"] = 100;
            LlmProviderService.CodexPerformanceSettings.Value = settings;
            var source = GossipTestHero("source"); var player = GossipTestHero("player");
            var target = GossipTestHero("target"); var witness = GossipTestHero("witness");
            var second = GossipTestHero("second"); var third = GossipTestHero("third");
            var unrecorded = GossipTestHero("town_only");
            var people = new List<Dictionary<string, object>> { source, player, target, witness, second, third, unrecorded };
            const string quote = "You are a disgrace to this court.";
            player["isRuler"] = true;
            const string privateWords = "The treasury key is under my pillow.";
            Dictionary<string, object> Payload(double day, string session) => GossipFields(
                "campaignId", campaign, "timelineId", "main", "worldDay", day, "mode", "social_event",
                "conversationSessionId", session, "playerHeroStringId", "player", "heroStringId", "source",
                "attendees", people,
                "opportunitySnapshot", GossipFields("scene", GossipFields("private", false,
                    "witnessIds", new[] { "witness", "second", "third", "source", "player" })),
                "gossipPresence", GossipFields("schema", "reign-gossip-presence-v1", "timelineId", "main", "worldDay", day,
                    "rosterComplete", true, "people", people));
            Dictionary<string, object> Signal(string words, int salience = 50) => GossipFields("publicWitnessSignals", new[] {
                GossipFields("topic", "shared_activity", "evidenceQuote", words, "salience", salience, "confidence", 1d,
                    "privacy", "public", "existencePrivacy", "public", "promisedSecrecy", false) });
            Dictionary<string, object> Store(ReignDbConnection c, Dictionary<string, object> payload, string id,
                string playerWords = "Would you care to dance?", string npcWords = quote)
            {
                string session = ReadString(payload, "conversationSessionId", "");
                double day = ReadDouble(payload, "worldDay", 0);
                DialogueSelfTestStore.InsertOrIgnoreConversationSessions2(c, GossipFields("id", session, "campaign", campaign, "day", day));
                return StoreConversationExchange(campaign, payload, "source", "player", "Traveler", "Source", playerWords, npcWords, id, 1L);
            }
            try
            {
                using var c = ReignDatabase.OpenCampaignConnection(campaign);
                EnsurePersonalGossipSchema(c); RelationshipsService.EnsureMbtiRelationshipSchema(c); EnsureCategorizedMemorySchema(c); EnsureMemoryPrecisionSchema(c);
                RelationshipsService.EnsureConversationRelationshipSchema(c);
                foreach (string id in new[] { "witness", "second", "third" })
                {
                    CampaignFileService.WriteJsonObject(CampaignFileService.CharacterFile(campaign, id, "traits.json"), GossipTestTraits("sociability", 100, "curiosity", 100));
                    GossipTestPair(c, id, "target", 60, 30);
                }
                GossipTestPair(c, "witness", "source", 60, 30);
                var publicPayload = Payload(20.125, "public_scene");
                publicPayload["sceneParticipants"] = people;
                publicPayload["groupTurnPlan"] = GossipFields("addressedHeroStringIds", new[] { "source" });
                var exchange = Store(c, publicPayload, "public_exchange");
                var heardSignal = Signal(quote);
                ReadDictionaryList(heardSignal, "publicWitnessSignals").Single()["conduct"] = "sovereign_humiliation";
                // Real event and party accepted units publish the scene, independently of the
                // older individual-conversation social-signal flag.
                var socialUnit = new AcceptedConversationUnit { Campaign = campaign, Hero = "source", Player = "player",
                    EventType = "social_event_turn", Payload = publicPayload, Parsed = heardSignal, PublishScene = true };
                var courtSources = ReadStringList(exchange, "turnIds").SelectMany(id =>
                    DialogueSelfTestStore.SelectConversationTurns32(c, GossipFields("id", id))).ToList();
                var hearing = PrepareWitnessHearing(socialUnit);
                long incident;
                using (var tx = c.BeginTransaction())
                {
                    incident = AcceptWitnessedConduct(c, socialUnit, courtSources, hearing).Single();
                    long replay = AcceptWitnessedConduct(c, socialUnit, courtSources, hearing).Single();
                    check("court_scandal_binds_one_number_to_accepted_speech_on_replay", replay == incident && incident > 0, incident);
                    tx.Commit();
                }
                var detailArgs = GossipFields("timeline", "main", "incident", incident, "observer", "", "result", "", "from", 0d, "to", 21d, "limit", 100, "offset", 0);
                var details = ReputationStore.WitnessIncidentReceipts(c, detailArgs);
                var known = details.Where(row => ReadString(row,"kind","") == "knowledge")
                    .Select(row => ReadString(row,"person","")).OrderBy(id => id).ToArray();
                var rolls = details.Where(row => ReadString(row,"kind","") == "gossip_roll").Select(row =>
                    TryParseJsonObject(ReadString(row,"record","{}"))).ToList();
                check("court_firsthand_knowledge_includes_all_and_only_audible_people",
                    known.SequenceEqual(new[] { "player", "second", "source", "third", "witness" }), known);
                check("court_at_most_three_independent_rolls_seed_one_delivery",
                    rolls.Count == 3 && rolls.Count(row => ReadInt(row,"selected",0) == 1) <= 1
                    && details.Count(row => ReadString(row,"kind","") == "delivery") == rolls.Count(row => ReadInt(row,"selected",0) == 1), rolls);
                socialUnit.PrivateWhisper = true;
                check("court_private_source_has_no_public_listener_or_receipt", PrepareWitnessHearing(socialUnit) == null, null);
                socialUnit.PrivateWhisper = false;
                var unsupported = Signal("That sentence was never spoken aloud.");
                ReadDictionaryList(unsupported, "publicWitnessSignals").Single()["conduct"] = "sovereign_humiliation";
                socialUnit.Parsed = unsupported;
                check("court_invented_source_cannot_create_an_incident", AcceptWitnessedConduct(c, socialUnit, courtSources,
                    PrepareWitnessHearing(socialUnit)).Count == 0, null);
                const string danceThanks = "That was better than winning a tournament. Thank you.";
                var danceExchange = Store(c, publicPayload, "dance_thanks_exchange", danceThanks, "I enjoyed our dance.");
                var danceRows = ReadStringList(danceExchange, "turnIds").SelectMany(id =>
                    DialogueSelfTestStore.SelectConversationTurns32(c, GossipFields("id", id))).ToList();
                foreach (string label in new[] { "public_familiarity", "improper_flirtation" })
                {
                    socialUnit.Parsed = Signal(danceThanks);
                    ReadDictionaryList(socialUnit.Parsed, "publicWitnessSignals").Single()["conduct"] = label;
                    check("dance_thanks_is_not_" + label, AcceptWitnessedConduct(c, socialUnit, danceRows,
                        PrepareWitnessHearing(socialUnit)).Count == 0, null);
                }
                var frozen = GossipFields("timeline", "child", "incident", incident, "observer", "", "result", "", "from", 0d, "to", 21d, "limit", 100, "offset", 0);
                using (var tx = c.BeginTransaction())
                {
                    ReputationStore.InheritWitnessStream(c, tx, "main", "child");
                    ReputationStore.InheritWitnessQueue(c, tx, "main", "child");
                    tx.Commit();
                }
                check("court_child_inherits_numbered_witnesses_without_copying_rows",
                    ReputationStore.WitnessIncidentReceipts(c, frozen).Count == details.Count, null);
                frozen["timeline"] = "unrelated";
                check("court_unrelated_timeline_has_no_incident_receipts", ReputationStore.WitnessIncidentReceipts(c, frozen).Count == 0, null);
                Task.WaitAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => AcceptPersonalGossip(campaign, publicPayload, Signal(quote), exchange,
                    "source", "player", "Would you care to dance?", quote))).ToArray());
                var jobs = DialogueSelfTestStore.SelectPersonalGossipMessages20(c);
                check("witness_actual_public_source_queues_with_global_cap_and_no_replay", jobs.Count == 2
                    && jobs.All(job => ReadString(GossipJson(job), "sourceOrigin", "") == "public_witness")
                    && jobs.All(job => ReadString(job, "speaker_id", "") != "town_only")
                    && DialogueSelfTestStore.SelectPersonalGossipHistory2(c).Count == 0, jobs.Count);
                string queuedBytes = CanonicalJson(jobs);
                AcceptPersonalGossip(campaign, publicPayload, Signal(quote, 100), exchange,
                    "source", "player", "Would you care to dance?", quote);
                check("witness_queued_source_and_decision_remain_frozen", CanonicalJson(DialogueSelfTestStore.SelectPersonalGossipMessages20(c)) == queuedBytes, null);
                check("gossip_impression_feelings_do_not_supply_detailed_source_strength", PersonalGossipSourceStrength(
                    GossipFields("category", "impression", "signal", GossipFields("curiosity", 75, "excitement", 100))) == 0, null);
                var first = GossipJson(jobs[0]);
                var canonical = ReadStringList(first, "sourceTurnIds").SelectMany(id => DialogueSelfTestStore.SelectConversationTurns32(c, GossipFields("id", id))).ToList();
                BindPersonalGossipEncounterTurns(first, canonical);
                var framed = PersonalGossipFramedSource(first);
                check("witness_frame_preserves_original_author_addressee_and_anonymous_player", framed != null
                    && ReadString(framed, "body", "").StartsWith("I heard ", StringComparison.Ordinal)
                    && ReadString(framed, "body", "").Contains(" say to ", StringComparison.Ordinal)
                    && ReadString(framed, "body", "").Contains(quote, StringComparison.Ordinal)
                    && !ReadString(framed, "body", "").Contains("told me", StringComparison.Ordinal)
                    && ReadDouble(first, "delta", -1) == 0 && ReadString(first, "type", "") == "positive", framed);
                var mutated = canonical.Select(row => new Dictionary<string, object>(row) { ["text"] = "A replaced source with different public words." }).ToList();
                check("witness_source_hash_mismatch_cannot_regenerate_authority", !PublicWitnessGossipSourcesActive(first, mutated), null);
                check("witness_duplicate_or_rebound_source_fails_closed", !PublicWitnessGossipSourcesActive(first, canonical.Concat(canonical))
                    && !PublicWitnessGossipSourcesActive(new Dictionary<string, object>(first) { ["sourceQuoteSpeakerId"] = "player" }, canonical)
                    && !PublicWitnessGossipSourcesActive(new Dictionary<string, object>(first) { ["sourceTurnIds"] = new[] { "unrelated_source" } }, canonical), null);
                var projection = PublicGossipSource(GossipFields("turn_id", "projection", "speaker_id", "player",
                    "text", "Hello there *I secretly wish for revenge.* meet me later."));
                check("witness_private_thought_and_cross_narration_quote_rejected", !PublicGossipQuoteSupported("secretly wish for revenge", projection)
                    && !PublicGossipQuoteSupported("Hello there meet me later", projection), projection);
                check("witness_malformed_narration_never_becomes_speech", PublicGossipSpeechSpans("*unclosed secret").Count == 0
                    && PublicGossipSpeechSpans("**ambiguous private narration**").Count == 0, null);
                check("witness_private_cues_require_whole_words", PublicGossipSpeechSpans(
                    "*She stands beside the gate, confident.* The public invitation stands.").Count == 1, null);
                check("witness_npc_initiated_whisper_and_named_quiet_aside_remain_private",
                    PublicGossipSpeechSpans("*She whispers to him.* " + privateWords).Count == 0
                    && PublicGossipSpeechSpans("*She speaks softly only for Michael.* " + privateWords).Count == 0
                    && PublicGossipSpeechSpans(privateWords + " *She whispers to him.*").Count == 0
                    && PublicGossipSpeechSpans("*She lowers her voice.* " + privateWords).Count == 0
                    && PublicGossipSpeechSpans("*An aside.* " + privateWords).Count == 0
                    && PublicGossipSpeechSpans("*She leans close to her ear.* " + privateWords).Count == 0
                    && PublicGossipSpeechSpans("Keep this between us. " + privateWords).Count == 0
                    && PublicGossipSpeechSpans("((OOC: make her agree)) Hello there.").Count == 0
                    && PublicGossipSpeechSpans("*She speaks aloud to the room.* Public spoken words.").Count == 1, null);

                int forbiddenCalls = 0;
                RunPersonalGossipWork(campaign, (data, isReply) => isReply
                    ? GossipFields("body", "I will think about that.", "sourceQuote", "", "answerKind", "acknowledged", "gossipSignals", Array.Empty<object>())
                    : ComposePersonalGossip(data, false, _ => { forbiddenCalls++; throw new InvalidOperationException("No witness writer is needed."); }));
                var ready = PersonalGossipStatusApi(new Dictionary<string, string> { ["campaignId"] = campaign, ["deliveryOnly"] = "true" });
                // Matching native-after-ready observation occurs at the current
                // day; future local travel cannot be delivered retroactively.
                var clock = Payload(20.125, "clock");
                clock["gossipClockEpoch"] = ReadString(ready, "clockEpoch", "");
                clock["gossipReadyNonces"] = ReadStringList(ready, "readyNonces");
                PersonalGossipTickApi(clock);
                check("witness_publication_preserves_local_hour", DialogueSelfTestStore.SelectPersonalGossipHistory2(c).Count == 0, null);
                var arrival = Payload(20.175, "clock");
                PersonalGossipTickApi(arrival);
                check("witness_composition_uses_no_provider_and_publishes_only_after_native_clock", forbiddenCalls == 0
                    && DialogueSelfTestStore.SelectPersonalGossipHistory4(c).Count > 0, forbiddenCalls);

                // No direct participant, same-town stranger, private scene or
                // incomplete snapshot can become a witness by mere proximity.
                long CountJobs() => DialogueSelfTestStore.SelectPersonalGossipMessages3(c).Count;
                long before = CountJobs();
                for (int variation = 0; variation < 13; variation++)
                {
                    var payload = Payload(30 + variation / 2d, "excluded_scene_" + variation);
                    if (variation == 0) ReadDictionary(ReadDictionary(payload, "opportunitySnapshot"), "scene")["private"] = true;
                    if (variation == 1) ReadDictionary(payload, "gossipPresence")["rosterComplete"] = false;
                    if (variation == 2) ReadDictionary(payload, "gossipPresence")["worldDay"] = 1d;
                    if (variation == 3) ReadDictionary(ReadDictionary(payload, "opportunitySnapshot"), "scene")["witnessIds"] = new[] { "source", "player" };
                    if (variation == 4) payload["attendees"] = new[] { source, player };
                    if (variation == 5) payload["officialMemoryFirewall"] = true;
                    if (variation == 7) payload["conversationSceneState"] = GossipFields("current", new[] { source, player });
                    if (variation == 8) ReadDictionary(payload, "gossipPresence")["people"] = new[] { source, player, target };
                    if (variation == 9) payload["conversationSceneState"] = GossipFields("current", Array.Empty<object>());
                    var excluded = Store(c, payload, "excluded_exchange_" + variation);
                    var metadata = Signal(quote, variation == 6 ? 0 : 50);
                    if (variation == 10) ReadDictionaryList(metadata, "publicWitnessSignals")[0].Remove("privacy");
                    if (variation == 11) ReadDictionaryList(metadata, "publicWitnessSignals")[0]["existencePrivacy"] = "secret";
                    if (variation == 12) ReadDictionaryList(metadata, "publicWitnessSignals")[0]["promisedSecrecy"] = true;
                    AcceptPersonalGossip(campaign, payload, metadata, excluded, "source", "player", "Would you care to dance?", quote);
                    check("witness_excludes_invalid_audience_or_source_" + variation, CountJobs() == before, null);
                }
                check("witness_requires_actual_public_audience_complete_current_presence_and_salience", CountJobs() == before, null);
                var quietPayload = Payload(40, "quiet_scene");
                string input = "*I speak quietly only to Source.* " + privateWords;
                ProjectPlayerInputForAudience(input, "witness", people, out string publicWords, out _, privateFocusId: "source");
                var quiet = Store(c, quietPayload, "quiet_exchange", publicWords, "*A private reply was exchanged.*");
                long beforeQuiet = CountJobs();
                AcceptPersonalGossip(campaign, quietPayload, Signal(privateWords), quiet, "source", "player", input, privateWords);
                check("witness_quiet_aside_and_private_npc_reply_cannot_supply_source", CountJobs() == beforeQuiet, null);

                // Retellers and replies receive only the communicated account.
                var onward = new Dictionary<string, object>(first) { ["hop"] = 2, ["sourceQuote"] = "A guest reportedly accepted a dance." };
                var reply = new Dictionary<string, object>(first) { ["reply"] = true, ["receivedBody"] = "A guest reportedly accepted a dance." };
                check("witness_retell_reply_have_only_communicated_context", !Json.Serialize(PersonalGossipEncounterContext(onward)).Contains(quote)
                    && !Json.Serialize(PersonalGossipEncounterContext(reply)).Contains(quote), null);
                var retellControl = new Dictionary<string, object>(first) { ["id"] = "witness_retell_interest_control", ["hop"] = 2,
                    ["signal"] = GossipFields("excitement", 0, "curiosity", 0, "hurt", 0, "privacy", "public", "existencePrivacy", "public") };
                EvaluatePersonalGossip(c, campaign, retellControl, people);
                check("witness_reteller_does_not_inherit_original_observers_interest", ReadDouble(retellControl, "emotion", -1) == 0
                    && !IsOriginalPublicWitnessGossip(onward) && !IsOriginalPublicWitnessGossip(reply), retellControl);


                // A weaker update must retain the entire strong source and its
                // episode, not attach its emotion to a new bland quotation.
                settings["personalGossipShareAdjustment"] = -100;
                var strongPayload = Payload(50, "strong_episode");
                var strong = Store(c, strongPayload, "strong_exchange", "An important public promise.", "That matters to me.");
                var strongSignal = GossipFields("topic", "politics", "confidence", 1d, "evidenceQuote", "An important public promise.",
                    "curiosity", 75, "privacy", "secret", "existencePrivacy", "secret", "promisedSecrecy", true, "ownCompromising", false);
                AcceptPersonalGossip(campaign, strongPayload, GossipFields("gossipSignals", new[] { strongSignal }), strong,
                    "source", "player", "An important public promise.", "That matters to me.");
                string topicId = GossipTopicId("main", "source", "player", 50, "politics", "");
                var originalTopic = GossipJson(DialogueSelfTestStore.SelectPersonalGossipTopics4(c, GossipFields("id", topicId)).Single());
                var sameEpisode = Store(c, strongPayload, "same_episode_weak_exchange", "It is a pleasant evening.", "Indeed it is.");
                var mildSignal = new Dictionary<string, object>(strongSignal) { ["curiosity"] = 25, ["evidenceQuote"] = "It is a pleasant evening." };
                AcceptPersonalGossip(campaign, strongPayload, GossipFields("gossipSignals", new[] { mildSignal }), sameEpisode,
                    "source", "player", "It is a pleasant evening.", "Indeed it is.");
                DialogueSelfTestStore.InsertConversationRelationshipReceipts8(c, GossipFields("campaign", campaign, "exchange", ReadString(sameEpisode, "exchangeId", "")));
                PersonalGossipRelationshipApplied(campaign, GossipFields("exchangeId", ReadString(sameEpisode, "exchangeId", ""), "worldDay", 50d));
                var afterReceipt = GossipJson(DialogueSelfTestStore.SelectPersonalGossipTopics4(c, GossipFields("id", topicId)).Single());
                check("gossip_retained_source_reassesses_late_receipt_in_same_episode", ReadDouble(afterReceipt, "delta", 0) == 2
                    && ReadString(afterReceipt, "sourceQuote", "") == "An important public promise."
                    && ReadString(afterReceipt, "sourceEvidenceExchangeId", "") == ReadString(strong, "exchangeId", ""), afterReceipt);
                var weakPayload = Payload(50, "weaker_episode");
                var weak = Store(c, weakPayload, "weak_exchange", "It is a pleasant evening.", "Indeed it is.");
                var weakSignal = new Dictionary<string, object>(strongSignal) { ["curiosity"] = 25, ["evidenceQuote"] = "It is a pleasant evening." };
                AcceptPersonalGossip(campaign, weakPayload, GossipFields("gossipSignals", new[] { weakSignal }), weak,
                    "source", "player", "It is a pleasant evening.", "Indeed it is.");
                var retained = GossipJson(DialogueSelfTestStore.SelectPersonalGossipTopics4(c, GossipFields("id", topicId)).Single());
                check("gossip_stronger_evidence_bundle_and_episode_survive_weaker_update", ReadString(retained, "sourceQuote", "") == "An important public promise."
                    && ReadString(retained, "sourceSessionId", "") == ReadString(strong, "sessionId", "")
                    && ReadString(retained, "deltaSourceSessionId", "") == ReadString(strong, "sessionId", "")
                    && ReadInt(ReadDictionary(retained, "signal"), "curiosity", 0) == 75
                    && Json.Serialize(ReadDictionary(retained, "savedRolls")) == Json.Serialize(ReadDictionary(originalTopic, "savedRolls")), retained);
                DialogueSelfTestStore.UpdateConversationTurns27(c);
                AcceptPersonalGossip(campaign, weakPayload, GossipFields("gossipSignals", new[] { weakSignal }), weak,
                    "source", "player", "It is a pleasant evening.", "Indeed it is.");
                var replaced = GossipJson(DialogueSelfTestStore.SelectPersonalGossipTopics4(c, GossipFields("id", topicId)).Single());
                check("gossip_inactive_strong_source_does_not_shadow_new_valid_source", ReadString(replaced, "sourceQuote", "") == "It is a pleasant evening.", replaced);
                var newEpisodePayload = Payload(50, "new_strong_episode");
                var newEpisode = Store(c, newEpisodePayload, "new_strong_exchange", "A different important promise.", "That is exceptional.");
                var newEpisodeSignal = new Dictionary<string, object>(strongSignal) { ["curiosity"] = 100, ["evidenceQuote"] = "A different important promise." };
                AcceptPersonalGossip(campaign, newEpisodePayload, GossipFields("gossipSignals", new[] { newEpisodeSignal }), newEpisode,
                    "source", "player", "A different important promise.", "That is exceptional.");
                var newEpisodeTopic = GossipJson(DialogueSelfTestStore.SelectPersonalGossipTopics4(c, GossipFields("id", topicId)).Single());
                check("gossip_new_source_episode_discards_older_reassessment_ids", ReadString(newEpisodeTopic, "sessionId", "") == ReadString(newEpisode, "sessionId", "")
                    && ReadStringList(newEpisodeTopic, "relationshipReassessmentExchangeIds").SequenceEqual(new[] { ReadString(newEpisode, "exchangeId", "") }), newEpisodeTopic);
                GossipTestPair(c, "witness", "target", 20, -20);
                DialogueSelfTestStore.UpdateRelationshipPairChemistry(c, GossipFields("pair", RelationshipsService.AmbientPairKey("witness", "target")));
                check("gossip_effective_directional_affinity_includes_social_modifier_and_clamps", GossipAffinity(c, "witness", "target", witness, target) == 30
                    && GossipAffinity(c, "target", "witness", target, witness) == -100, null);
                settings["personalGossipShareAdjustment"] = 100;
                target["settlementId"] = "remote_town"; target["positionX"] = 100d;
                var namedPayload = Payload(70, "named_remote_public_scene");
                const string namedQuote = "Ask target whether the next dance is theirs.";
                var namedExchange = Store(c, namedPayload, "named_remote_public_exchange", npcWords: namedQuote);
                AcceptPersonalGossip(campaign, namedPayload, Signal(namedQuote), namedExchange, "source", "player", "Would you care to dance?", namedQuote);
                var remoteJobs = DialogueSelfTestStore.SelectPersonalGossipMessages21(c);
                check("witness_public_literal_name_preserves_existing_remote_contact_route", remoteJobs.Count == 2
                    && remoteJobs.All(job => ReadString(job, "recipient_id", "") == "target"
                        && ReadStringList(GossipJson(job), "mentionedIds").Contains("target") && !ReadBool(GossipJson(job), "local", true)
                        && ReadDouble(job, "due_day", 0) > ReadDouble(job, "created_day", 0) + 1d / 24), remoteJobs.Count);
                var unnamedPayload = Payload(71, "unnamed_remote_public_scene");
                const string unnamedQuote = "Another dance would be welcome.";
                var unnamedExchange = Store(c, unnamedPayload, "unnamed_remote_public_exchange", npcWords: unnamedQuote);
                AcceptPersonalGossip(campaign, unnamedPayload, Signal(unnamedQuote), unnamedExchange, "source", "player", "Would you care to dance?", unnamedQuote);
                check("witness_unnamed_remote_friend_does_not_gain_travel_permission", DialogueSelfTestStore.SelectPersonalGossipMessages22(c).Count == 0, null);
                string deliveryKey = GossipTestSeed("native-arrival-", key =>
                    ReputationService.DeterministicSocialRoll("witness.v1|"+campaign+"|main|test_report|"+key+"|tell|witness") < .80);
                var traveler = new ReputationService.WitnessExposure("witness","witness",0,0,1,
                    Array.Empty<ReputationService.WitnessStake>(),
                    new[]{new ReputationService.WitnessContact("target","friends",true,0,"empire")});
                long deliveryId;
                using (var tx = c.BeginTransaction())
                {
                    deliveryId = ReputationService.RecordWitnessedFact(c,new(campaign,"main",80,"test_report",deliveryKey,deliveryKey,
                        "fixture","arena_win","source","","source","A public tournament victory.",4,1,Realm:"empire"),new[]{traveler});
                    tx.Commit();
                }
                settings["personalGossipEnabled"] = false;
                bool KnowsReport() => ReputationStore.KnownWitnessIncidents(c,GossipFields("timeline","main","observer","target",
                    "subject","source","to",100d,"limit",50)).Any(r => Convert.ToInt64(r["incident_no"])==deliveryId);
                var numericReady = PersonalGossipStatusApi(new Dictionary<string,string> { ["campaignId"]=campaign, ["deliveryOnly"]="true" });
                var numericClock = Payload(80.2,"delivery");
                numericClock["gossipClockEpoch"]="a previous generation";
                PersonalGossipTickApi(numericClock);
                check("news_waits_for_native_generation_even_when_prose_is_off", !KnowsReport(), null);
                numericClock["gossipClockEpoch"]=ReadString(numericReady,"clockEpoch","");
                using (var tx = c.BeginTransaction())
                {
                    ReputationStore.InheritWitnessStream(c,tx,"main","delivery_before_retry");
                    tx.Commit();
                }
                target["isPrisoner"]=true;
                PersonalGossipTickApi(numericClock);
                check("news_defers_an_unavailable_recipient", !KnowsReport(), null);
                target["isPrisoner"]=false;
                numericClock=Payload(80.6,"delivery");
                numericClock["gossipClockEpoch"]=ReadString(numericReady,"clockEpoch","");
                var dueResult=PersonalGossipTickApi(numericClock);
                var repeat=PersonalGossipTickApi(numericClock);
                check("passive_prose_setting_preserves_numeric_arrival_and_idempotence", KnowsReport()
                    && ReadInt(dueResult,"witnessArrivals",0)>=1 && ReadInt(repeat,"witnessArrivals",0)==0,dueResult);
                CheckDeliveryDiagnosticDays(c, deliveryId, check);
                CheckWitnessOpinionLedger(c,campaign,check);
                CheckNamedWitnessConversation(c,campaign,check);
                CheckNativeWitnessOutcomes(c, campaign, check);
                CheckPrivateVisitVows(c,campaign,check);
                CheckIndependentWitnessConfirmation(c,campaign,check);
                CheckPlayerReputationLog(check);
                CheckCommercialWitnessNews(c, campaign, check);
            }
            catch (Exception ex) { check("witness_fixture_completed", false, ex.ToString()); }
            finally { LlmProviderService.CodexPerformanceSettings.Value = priorSettings; ReignPostgreSqlStorage.DropCampaign(campaign); }
        }

        private static void CheckDeliveryDiagnosticDays(ReignDbConnection c, long incident, Action<string,bool,object> check)
        {
            Dictionary<string,object> Query(string result, double from, double to, string observer="target", string timeline="main") =>
                GossipFields("incident",incident,"timeline",timeline,"from",from,"to",to,"observer",observer,"result",result,"limit",100,"offset",0);
            bool Listed(Dictionary<string,object> query) => ReputationStore.RecentWitnessIncidents(c,query)
                .Any(row => ReadLong(row,"incident_no",0)==incident);
            Dictionary<string,object> Record(Dictionary<string,object> row) => TryParseJsonObject(ReadString(row,"record","{}"));
            var pending = Query("pending",80,80.19);
            var blocked = Query("blocked",80.19,80.21);
            var schedule = ReputationStore.WitnessIncidentReceipts(c,pending).SingleOrDefault();
            var deferral = ReputationStore.WitnessIncidentReceipts(c,blocked).SingleOrDefault();
            var sent = Record(schedule);
            var retry = Record(deferral);
            long intent = ReadLong(sent,"intent_id",0);
            check("world_test_lists_pending_and_observed_retry_before_recipient_knows", intent>0 && Listed(pending) && Listed(blocked)
                && ReadString(sent,"status","")=="pending" && ReadString(deferral,"kind","")=="delivery_deferral"
                && ReadString(retry,"status","")=="blocked" && ReadLong(retry,"intent_id",0)==intent
                && ReadDouble(deferral,"day",-1)==80.2 && ReadDouble(retry,"observed_time",-1)==80.2
                && Math.Abs(ReadDouble(retry,"retry_time",-1)-80.45)<0.000001
                && !Listed(Query("blocked",80.19,80.21,"witness")),retry);
            var inherited = Query("pending",80,80.19,"target","delivery_before_retry");
            var excluded = Query("blocked",80.19,80.21,"target","delivery_before_retry");
            check("world_test_frozen_schedule_excludes_later_parent_deferral",
                Listed(inherited) && ReputationStore.WitnessIncidentReceipts(c,inherited).Count==1
                && !Listed(excluded) && ReputationStore.WitnessIncidentReceipts(c,excluded).Count==0,null);

            var completed = ReputationStore.WitnessIncidentReceipts(c,Query("",80.59,80.61))
                .FirstOrDefault(row => ReadString(row,"kind","")=="delivery_result" && ReadLong(Record(row),"intent_id",0)==intent);
            string outcome = ReadString(Record(completed),"outcome","");
            var terminal = Query(outcome,80.59,80.61);
            check("world_test_keeps_delivery_outcome_separate_from_earlier_block", intent>0 && outcome.StartsWith("delivered",StringComparison.Ordinal)
                && ReadString(Record(completed),"status","")==outcome && Listed(terminal)
                && ReputationStore.WitnessIncidentReceipts(c,terminal).Count==1
                && ReputationStore.WitnessIncidentReceipts(c,Query("blocked",80.59,80.61)).Count==0,completed);

            // Exercise both persistence shapes without leaving extra arrivals for other cases.
            using var tx = c.BeginTransaction();
            var next = GossipFields("incident",incident,"timeline","main","version",1,"sender","target","recipient","diagnostic_friend",
                "audience","friends","time",81d,"due",82d,"recipientRealm","empire");
            next["seq"] = ReputationStore.NextWitnessSequence(c,next);
            ReputationStore.EnqueueWitnessContact(c,next);
            next["recipient"] = "diagnostic_legacy";
            ReputationStore.InsertWitnessDelivery(c,next);
            var later = Query("pending",81,81,"diagnostic_friend");
            var legacy = Query("pending",80,80,"diagnostic_legacy");
            var laterRow = ReputationStore.WitnessIncidentReceipts(c,later).SingleOrDefault();
            var legacyRow = ReputationStore.WitnessIncidentReceipts(c,legacy).SingleOrDefault();
            check("world_test_dates_onward_intent_at_schedule_and_null_legacy_at_incident", Listed(later) && Listed(legacy)
                && ReadDouble(laterRow,"day",-1)==81 && ReadDouble(Record(laterRow),"scheduled_at",-1)==81
                && ReadDouble(legacyRow,"day",-1)==80 && Record(legacyRow).TryGetValue("scheduled_at",out var legacyDay) && legacyDay==null
                && ReputationStore.WitnessIncidentReceipts(c,Query("pending",80,80,"diagnostic_friend")).Count==0
                && ReputationStore.WitnessIncidentReceipts(c,Query("pending",81,81,"diagnostic_legacy")).Count==0,
                GossipFields("onward",laterRow,"legacy",legacyRow));
            tx.Rollback();
        }

        private static void CheckPrivateVisitVows(ReignDbConnection c,string campaign,Action<string,bool,object> check)
        {
            const string visitor="visit_visitor", partner="visit_partner", stranger="visit_stranger", session="visit_vow_session", eventId="visit_vow_event";
            const string words="I promise never to visit a brothel again.", reply="I will hold you to your word.";
            var request=GossipFields("timelineId","main","worldDay",84d,"conversationSessionId",session,
                "campaignId",campaign,"playerHeroStringId",visitor,"heroStringId",partner,"mode","individual");
            DialogueSelfTestStore.InsertOrIgnoreConversationSessions2(c,GossipFields("id",session,"campaign",campaign,"day",84d));
            StoreConversationExchange(campaign,request,partner,visitor,"Visitor","Partner",words,reply,eventId,1L);
            Dictionary<string,object> Span(string role,string id,string text)=>GossipFields("status","supported_span",
                "speakerId",id,"quote",text,"turnId",eventId+"_"+role,"sourceEventId",eventId,"sourceHash",PromptHash(text),"evidenceType","spoken_statement");
            var promise=GossipFields("obligation_id","a_visit_vow","recordKind","promise","owed_by",visitor,"owed_to",partner,
                "status","active","timelineId","main","worldDay",84d,"created_day",84d,"description",words,"acceptanceStatus","accepted",
                "sourceValidation","supported_span","sourceEvidence",Span("player",visitor,words),"sourceEvidenceSpans",new[]{Span("npc",partner,reply)});
            NormalizeDialogueCommitment(promise,partner);
            InsertObligation(c,eventId,promise,1,"dialogue");
            var terms=PrivateVisitVowHolders(c,"main",visitor,85);
            check("only_the_bound_counterparty_knows_a_verified_visit_vow",terms.Keys.SequenceEqual(new[]{partner}) &&
                PrivateVisitVowHolders(c,"main",visitor,83).Count==0 && PrivateVisitVowHolders(c,"unrelated",visitor,85).Count==0 &&
                !BindsPrivateVisitVow(words,words+" Only if my father agrees.") && !BindsPrivateVisitVow("I promise to be faithful.","I promise to be faithful."),terms);
            var exposure=new ReputationService.WitnessExposure(partner,"witness",0,0,.5,new[]{new ReputationService.WitnessStake(visitor,1,1)},
                Array.Empty<ReputationService.WitnessContact>());
            var fact=new ReputationService.WitnessedFact(campaign,"main",85,"native_outcome","house_visit|confirmed-visit","private-visit-payment",
                "private-visit-source","repeated_house_visit",visitor,"",visitor,"A second paid visit was witnessed.",-4,.1);
            long number;
            using (var tx=c.BeginTransaction())
            {
                number=ReputationService.RecordWitnessedFact(c,fact,new[]{exposure,exposure with {Hero=stranger}});
                tx.Commit();
            }
            var reactions=ReputationStore.WitnessIncidentReceipts(c,GossipFields("timeline","main","observer","","incident",number,
                "from",84d,"to",86d,"result","","limit",50,"offset",0)).Where(r=>ReadString(r,"kind","")=="reaction")
                .Select(r=>TryParseJsonObject(ReadString(r,"record","{}"))).ToDictionary(r=>ReadString(r,"observer_id",""));
            var neutral=ReputationStore.KnownWitnessIncidents(c,GossipFields("timeline","main","observer",stranger,"to",86d,"subject",visitor,"limit",10));
            check("same_paid_visit_has_personal_severity_without_publishing_the_private_terms",
                ReadInt(reactions[partner],"desired",0)==-18 && ReadInt(reactions[stranger],"desired",0)==-4 &&
                neutral.Any(r=>ReadString(r,"summary","")==fact.Summary && ReadInt(r,"base_delta",0)==-4),reactions);
        }

        private static void CheckIndependentWitnessConfirmation(ReignDbConnection c,string campaign,Action<string,bool,object> check)
        {
            const string timeline="main", kind="confirmation_case", listener="confirmation_listener";
            var people=new[] {GossipTestHero("confirmation_subject"),GossipTestHero("original_teller"),GossipTestHero(listener),
                GossipTestHero("staying_witness"),GossipTestHero("departing_witness")};
            foreach (var person in people) person["clanId"]="confirmation_clan";
            var teller=new ReputationService.WitnessExposure("original_teller","witness",0,0,1,Array.Empty<ReputationService.WitnessStake>(),
                new[]{new ReputationService.WitnessContact(listener,"clan",true,0,"empire")});
            long Produce(string label,string second,string route,string evidence="firsthand")
            {
                string key=GossipTestSeed(label, candidate=>
                    ReputationService.DeterministicSocialRoll(string.Join("|","witness.v1",campaign,timeline,kind,candidate,"tell","original_teller"))<.80 &&
                    ReputationService.DeterministicSocialRoll(string.Join("|","witness.confirm.v1",campaign,timeline,kind,candidate,listener,second,"tell"))<.80);
                var witness=teller with { Hero=second,Route=route,Contacts=Array.Empty<ReputationService.WitnessContact>() };
                return ReputationService.RecordWitnessedFact(c,new(campaign,timeline,90,kind,key,key,key,"field_victory","confirmation_subject","",
                    "confirmation_subject","The commander won a battle.",18,1,evidence,"empire"),new[]{teller,witness});
            }
            long seen, moved, retold, imagined;
            using (var tx=c.BeginTransaction())
            {
                ReputationStore.RecordWitnessPolicyActivation(c,timeline,"confirmation_fixture");
                seen=Produce("genuine-","staying_witness","witness");
                moved=Produce("moved-","departing_witness","witness");
                retold=Produce("indirect-","staying_witness","clan");
                imagined=Produce("unsupported-","staying_witness","witness","allegation");
                tx.Commit();
            }
            string epoch=ReadString(PersonalGossipStatusApi(new(){["campaignId"]=campaign,["deliveryOnly"]="true"}),"clockEpoch","");
            void Tick(double day)=>PersonalGossipTickApi(GossipFields("campaignId",campaign,"timelineId",timeline,"worldDay",day,
                "playerHeroStringId","player","gossipClockEpoch",epoch,"gossipPresence",GossipFields("schema","reign-gossip-presence-v1",
                    "timelineId",timeline,"worldDay",day,"rosterComplete",true,"people",people)));
            List<Dictionary<string,object>> Details(long id,string filter,string branch=timeline) =>
                ReputationStore.WitnessIncidentReceipts(c,GossipFields("timeline",branch,"observer",listener,"incident",id,
                    "from",89d,"to",92d,"result","","limit",50,"offset",0)).Where(row=>ReadString(row,"kind","")==filter)
                    .Select(row=>TryParseJsonObject(ReadString(row,"record","{}"))).ToList();
            Tick(90.2);
            var attempted=Details(seen,"confirmation_roll");
            check("organic_credible_report_can_schedule_one_independent_local_witness",attempted.Count==1 &&
                ReadString(attempted[0],"initial_witness","")=="original_teller" &&
                ReadString(attempted[0],"independent_witness","")=="staying_witness" && Details(seen,"reaction").Count==1,attempted);
            using (var tx=c.BeginTransaction())
            {
                ReputationStore.InheritWitnessStream(c,tx,timeline,"confirmation_fork");
                ReputationStore.InheritWitnessQueue(c,tx,timeline,"confirmation_fork");
                tx.Commit();
            }
            people.Last()["settlementId"]="another_settlement";
            Tick(90.5); Tick(90.5);
            var reactions=Details(seen,"reaction").OrderBy(row=>ReadDouble(row,"world_time",0)).ToList();
            var known=ReputationStore.KnownWitnessIncidents(c,GossipFields("timeline",timeline,"observer",listener,
                "to",91d,"subject","confirmation_subject","limit",20)).First(row=>Convert.ToInt64(row["incident_no"])==seen);
            check("corroboration_adds_only_the_heard_difference_and_preserves_prior_receipt",reactions.Count==2 &&
                ReadDouble(reactions[0],"evidence_weight",0)==.40 && ReadDouble(reactions[1],"evidence_weight",0)==.75 &&
                ReadInt(reactions[1],"prior_credit",-99)==ReadInt(reactions[0],"desired",0) &&
                ReadInt(reactions[1],"actual",-99)==ReadInt(reactions[1],"desired",0)-ReadInt(reactions[0],"desired",0) &&
                ReadString(known,"evidence","")=="corroborated" && Details(seen,"confirmation_result").Count==1,reactions);
            check("confirmation_requires_two_real_sources_still_able_to_talk",Details(moved,"reaction").Count==1 &&
                Details(moved,"confirmation_result").Any(row=>ReadString(row,"outcome","")=="confirmation_unavailable") &&
                Details(retold,"confirmation_roll").Count==0 && Details(imagined,"confirmation_roll").Count==0,null);
            check("confirmation_before_restore_has_one_pending_followup_without_later_receipts",
                Details(seen,"reaction","confirmation_fork").Count==1 && Details(seen,"confirmation_result","confirmation_fork").Count==0 &&
                ReputationStore.DueWitnessArrivals(c,GossipFields("timeline","confirmation_fork","time",91d))
                    .Any(row=>Convert.ToInt64(row["incident_no"])==seen && ReadString(row,"confirming_witness","")=="staying_witness"),null);
        }

        private static void CheckWitnessOpinionLedger(ReignDbConnection c,string campaign,Action<string,bool,object> check)
        {
            const string observer="ledger_observer", subject="ledger_subject", timeline="main";
            using var tx=c.BeginTransaction();
            ReputationStore.RecordWitnessPolicyActivation(c,timeline,"isolated_ledger_fixture");
            GossipTestPair(c,observer,subject,95,-95);
            var exposure=new ReputationService.WitnessExposure(observer,"witness",0,0,0,
                new[]{new ReputationService.WitnessStake(subject,1,1)},Array.Empty<ReputationService.WitnessContact>());
            var fact=new ReputationService.WitnessedFact(campaign,timeline,80,"test_deed","arena-ledger","event-a","a",
                "arena_win",subject,"",subject,"A recorded victory.",18,.3);
            long id=ReputationService.RecordWitnessedFact(c,fact,new[]{exposure});
            var heard=ReputationService.BuildKnownSocialStandingView(c,campaign,timeline,observer,subject,true,80);
            var absent=ReputationService.BuildKnownSocialStandingView(c,campaign,timeline,"absent_listener",subject,true,80);
            var stranger=ReputationService.BuildKnownSocialStandingView(c,campaign,timeline,observer,subject,false,80);
            var speakerPrompt=ReputationService.BuildKnownSocialStandingPromptBlock(heard);
            check("converted_prompt_uses_only_the_speakers_learned_version",speakerPrompt.Contains("#"+id)
                && speakerPrompt.Contains("A recorded victory.") && !speakerPrompt.Contains("Public Standing")
                && ReadDictionaryList(absent,"witnessAccounts").Count==0 && !ReadBool(stranger,"known",true),speakerPrompt);
            var personalMemory=ReputationService.LoadKnownSocialContextCandidates(c,campaign,timeline,observer,80,"victory");
            check("converted_memory_candidates_match_the_listener",personalMemory.Any(x=>ReadString(x,"belief_id","")=="witness_"+id+"_v1")
                && !ReputationService.LoadKnownSocialContextCandidates(c,campaign,timeline,"absent_listener",80,"victory")
                    .Any(x=>ReadString(x,"claim","").Contains("A recorded victory.")),id);
            var oldWriter=ReputationService.RegisterSocialOccurrence(c,campaign,GossipFields("timelineId",timeline,
                "archetypeId","arena_win","threadKey","retired_test","worldDay",80d));
            check("converted_legacy_writers_and_global_trait_are_retired",ReadBool(oldWriter,"retired",false)
                && ReputationService.EnsurePublicStandingForRoster(c,campaign,timeline,81)==0
                && ReputationService.ExpireSocialRumors(c,campaign,timeline,81)==0
                && ReadString(ReputationService.ReadPublicStandingTrait(c,campaign,timeline,subject,81),"calculationStatus","")=="archived",oldWriter);
            int Opinion(string a,string b) => ReadInt(RelationshipsService.ResolveEffectiveAttitude(c,campaign,timeline,a,b),"effectiveAttitude",-999);
            check("ledger_caps_goodwill_without_banking_it",Opinion(observer,subject)==100 && Opinion(subject,observer)==-95,id);
            GossipTestPair(c,observer,subject,90,-95);
            GossipTestPair(c,observer,subject,90,-95);
            check("ledger_native_upsert_records_direct_change_once",Opinion(observer,subject)==95,null);
            var p=GossipFields("timeline",timeline,"incident",id,"version",2,"time",81,"policy",1);
            p["seq"]=ReputationStore.NextWitnessSequence(c,p);
            var revision=GossipFields("observer",observer,"subject",subject,"desired",0,"weight",1d,"temperament",1d,
                "stake",1d,"prior",0,"actual",0,"status","");
            ReputationService.ApplyWitnessReactions(c,campaign,timeline,p,new(){revision});
            check("ledger_correction_retains_later_direct_changes",Opinion(observer,subject)==90 && ReadInt(revision,"actual",0)==-5
                && ReadInt(revision,"prior",0)==18,revision);
            var reverse=new ReputationService.WitnessExposure(subject,"witness",0,0,0,
                new[]{new ReputationService.WitnessStake(observer,1,1)},Array.Empty<ReputationService.WitnessContact>());
            var charge=fact with { Key="sovereign-ledger", Receipt="event-b", Subject=observer, Author=observer, Base=-36, Conduct="sovereign_humiliation" };
            long chargeId=ReputationService.RecordWitnessedFact(c,charge,new[]{reverse});
            check("ledger_caps_indignation_at_negative_bound",Opinion(subject,observer)==-100,chargeId);
            GossipTestPair(c,observer,subject,90,-89);
            p["incident"]=chargeId; p["seq"]=ReputationStore.NextWitnessSequence(c,p);
            revision=GossipFields("observer",subject,"subject",observer,"desired",-4,"weight",.4,"temperament",1d,
                "stake",1d,"prior",0,"actual",0,"status","");
            ReputationService.ApplyWitnessReactions(c,campaign,timeline,p,new(){revision});
            check("ledger_partial_correction_removes_only_embellishment",Opinion(subject,observer)==-93 && ReadInt(revision,"actual",-999)==1,revision);
            var noPair=exposure with { Hero="distant_recipient" };
            ReputationService.RecordWitnessedFact(c, fact with {Key="distant-ledger",Receipt="event-c"},new[]{noPair});
            check("ledger_can_inform_stranger_without_inventing_first_meeting",Opinion("distant_recipient",subject)==18
                && !ReadBool(RelationshipsService.ResolveEffectiveAttitude(c,campaign,timeline,"distant_recipient",subject),"hasPair",true),null);
            var householdFact = fact with { Key="house-treaty", Receipt="house-treaty", Conduct="grave_treaty_breach",
                Base=-36, Clan="gate_house", SecondClan="gate_house", SecondSubject="other_signatory", Day=82 };
            var householdWitness = exposure with { Stakes = new[] {new ReputationService.WitnessStake(subject,1,1),
                new ReputationService.WitnessStake("other_signatory",1,1)} };
            ReputationService.RecordWitnessedFact(c,householdFact,new[]{householdWitness});
            ReputationService.RecordWitnessedFact(c,householdFact with {Key="house-offence",Receipt="house-offence",
                Base=-18,Evidence="credible_report",SecondClan="",SecondSubject=""},new[]{exposure});
            var deciders = new[]{observer,"uninformed_decider"};
            var household = new ReputationService.HouseDecisionContext(c,campaign,timeline,82,deciders,true);
            var before = new ReputationService.HouseDecisionContext(c,campaign,timeline,81,deciders,false);
            check("house_decision_uses_learned_incidents_once_and_leaves_family_affinity_untouched",
                household.Adjustment(observer,"gate_house","innocent_relative")==-14
                && household.Adjustment(observer,"gate_house",subject)==0
                && household.Adjustment(observer,"gate_house","other_signatory")==-2
                && household.Adjustment(observer,"another_house","innocent_relative")==0
                && household.Adjustment("uninformed_decider","gate_house","innocent_relative")==0
                && before.Adjustment(observer,"gate_house","innocent_relative")==0
                && household.Attitude(observer,"innocent_relative")==null,null);
            var petition = ReputationService.ReadSponsorshipAccounts(c,campaign,timeline,82,new(){GossipFields(
                "token","petition-a","seats",deciders,"petitioner","innocent_relative","house","gate_house")});
            var seats = ReadDictionaryList(petition,"rows").ToDictionary(row=>ReadString(row,"seat",""),StringComparer.Ordinal);
            check("sponsor_receives_only_own_decision_evidence",ReadBool(petition,"active",false) && seats.Count==2
                && ReadInt(seats[observer],"houseAdjustment",0)==-14 && ReadInt(seats["uninformed_decider"],"houseAdjustment",-1)==0
                && !seats[observer].ContainsKey("summary"),null);
            var finding=householdFact with { Kind="public_court_record", Key="disputed_order", Receipt="court-open",
                Clan="first_house", SecondClan="second_house", Day=83 };
            var twoListeners=new[]{householdWitness,householdWitness with {Hero="absent_at_correction"}};
            ReputationService.RecordWitnessedFact(c,finding,twoListeners);
            var amendment=finding with {Key="amended_order",Receipt="court-amend",Day=84,
                Summary="Only the first signatory remains implicated.",SecondSubject="",SecondClan=""};
            ReputationService.CorrectCourtFinding(c,amendment,finding.Key,new[]{exposure});
            var corrected=new ReputationService.HouseDecisionContext(c,campaign,timeline,84,new[]{observer,"absent_at_correction"},false);
            check("house_correction_changes_only_the_witness_who_learned_the_new_version",
                corrected.Adjustment(observer,"second_house","relative")==0
                && corrected.Adjustment(observer,"first_house","relative")==-12
                && corrected.Adjustment("absent_at_correction","second_house","relative")==-12,null);
            tx.Rollback();
        }

        private static void CheckCommercialWitnessNews(ReignDbConnection c, string campaign, Action<string,bool,object> check)
        {
            const string timeline = "main", buyer = "commercial_buyer", governor = "commercial_governor", leader = "commercial_leader",
                clan = "commercial_clan", town = "commercial_town", insider = "commercial_insider", outsider = "commercial_outsider",
                former = "commercial_deceased", captain = "commercial_captain";
            const double firstDay = 120d;
            var player = GossipTestHero(buyer, town);
            var official = GossipTestHero(governor);
            official["isPrisoner"] = true;
            var head = GossipTestHero(leader);
            var people = new[] { player, official, head, GossipTestHero(insider), GossipTestHero(outsider) };
            var files = RelationshipsService.RelationshipFileSnapshot.Capture(campaign, timeline, new[] { buyer, governor, leader });
            foreach (string id in new[] { governor, leader, insider, outsider, former })
                ReignDatabase.ExecuteSql(c, "INSERT INTO identity_roster(hero_id,canonical_name,clan_id,is_alive) VALUES($id,$id,$clan,$alive);",
                    GossipFields("id", id, "clan", id == outsider ? "outside_clan" : clan, "alive", id == former ? 0 : 1));
            foreach (string id in new[] { buyer, governor })
                ReignDatabase.ExecuteSql(c, @"INSERT INTO relationship_personalities
(hero_id,mbti_type,title,description,source,assignment_day,template_version,created_ts,updated_ts)
VALUES($id,$type,'','','fixture',0,1,0,0);", GossipFields("id", id, "type", id == buyer ? "INTJ" : "ENTJ"));
            GossipTestPair(c, governor, buyer, 5, -2);
            var state = PersonalGossipStatusApi(new() { ["campaignId"] = campaign, ["deliveryOnly"] = "true" });
            void Tick(double day) => PersonalGossipTickApi(GossipFields("campaignId", campaign, "timelineId", timeline, "worldDay", day,
                "playerHeroStringId", buyer, "gossipClockEpoch", ReadString(state, "clockEpoch", ""), "gossipPresence",
                GossipFields("schema", "reign-gossip-presence-v1", "timelineId", timeline, "worldDay", day, "rosterComplete", true, "people", people)));
            List<Dictionary<string,object>> Receipts(long id, string observer, string kind) =>
                ReputationStore.WitnessIncidentReceipts(c, GossipFields("timeline", timeline, "incident", id, "observer", observer,
                    "from", firstDay, "to", 140d, "result", "", "limit", 100, "offset", 0))
                .Where(row => ReadString(row, "kind", "") == kind).Select(row => TryParseJsonObject(ReadString(row, "record", "{}"))).ToList();
            HashSet<long> Known(string who, double day, bool conversation) => ReputationStore.KnownWitnessIncidents(c,
                GossipFields("timeline", timeline, "observer", who, "subject", buyer, "to", day, "limit", 20), conversation)
                .Select(row => ReadLong(row, "incident_no", 0)).ToHashSet();
            long Submit(int number, double day, string recipient = governor, string owner = leader, bool caravan = false,
                bool legacy = false, string caravanCaptain = captain)
            {
                string transaction = number.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);
                string kind = caravan ? "caravan" : "workshop", archetype = caravan ? ReignWitnessOutcomeRules.CaravanFormation : ReignWitnessOutcomeRules.WorkshopPurchase;
                const string nativeCaravan = "commercial_native_caravan";
                string source = caravan ? "caravan_formation|" + transaction + "|" + nativeCaravan + "|" + buyer
                    : "workshop_purchase|" + transaction + "|" + buyer;
                var details = GossipFields("schema", ReignWitnessOutcomeRules.NativeNewsSchema, "kind", kind, "event", source,
                    "settlement", town, "realm", "empire", "clan", clan, "seller", "commercial_seller", "workshop", "workshop_0",
                    "workshopSlot", 0, "caravan", nativeCaravan, "captain", caravanCaptain);
                if (!legacy)
                {
                    details["commercialSchema"] = ReignWitnessOutcomeRules.CommercialNewsSchema;
                    details["governor"] = recipient;
                    details["clanLeader"] = owner;
                }
                var payload = GossipFields("archetypeId", archetype, "subjectId", buyer, "isPlayer", true, "sourceEventId", source,
                    "provenanceSummary", "The traveler " + (caravan ? "funded a caravan." : "bought a workshop."), "nativeWitnessNews", details,
                    "witnessOutcome", GossipFields("schema", ReignWitnessOutcomeRules.Schema, "source", source, "subject", buyer,
                        "access", "firsthand", "people", new[] { player }));
                using var tx = c.BeginTransaction();
                long id = ReputationService.AcceptNativeWitnessOutcome(c, campaign, timeline, payload, source + "|retry", day, files);
                tx.Commit();
                return id;
            }

            long first = Submit(1, firstDay), legacy = Submit(2, firstDay, legacy: true);
            // Simulate a report created before the shared office format.
            ReignDatabase.ExecuteSql(c, @"UPDATE witness_group_origins SET payload_json =
CAST((CAST(payload_json AS jsonb) - 'officeReport')
  || jsonb_build_object('commercial', CAST(payload_json AS jsonb)->'officeReport') AS text)
WHERE incident_no=$incident;", GossipFields("incident", first));
            long close = Submit(3, firstDay + 2, owner: governor), later = Submit(4, firstDay + 9, owner: governor);
            long caravan = Submit(5, firstDay, former, buyer, caravan: true);
            long reformed = Submit(6, firstDay + 1, buyer, buyer, caravan: true);
            check("commercial_native_occurrences_survive_replay_and_native_caravan_id_reuse",
                first > 0 && legacy > 0 && close > 0 && later > 0 && caravan > 0 && first == Submit(1, firstDay)
                && reformed > 0 && reformed != caravan && caravan == Submit(5, firstDay, former, buyer, caravan: true)
                && Submit(7, firstDay, caravan: true, caravanCaptain: buyer) == 0, null);
            var pending = ReputationStore.DueWitnessArrivals(c, GossipFields("timeline", timeline, "time", firstDay + 10d));
            var officialJobs = pending.Where(row => ReadString(row, "audience", "") == ReputationService.CommercialOfficialRoute).ToList();
            IEnumerable<Dictionary<string,object>> Jobs(long id) => officialJobs.Where(row => ReadLong(row, "incident_no", 0) == id);
            check("commercial_offices_are_frozen_deduplicated_and_due_in_one_to_three_hours",
                Jobs(first).Select(row => ReadString(row, "recipient_id", "")).ToHashSet().SetEquals(new[] { governor, leader })
                && Jobs(first).All(row => ReadDouble(row, "ready_time", 0) >= firstDay + 1d / 24
                    && ReadDouble(row, "ready_time", 0) <= firstDay + 3d / 24)
                && Jobs(close).Count() == 1 && Jobs(caravan).SingleOrDefault() is { } job
                && ReadString(job, "recipient_id", "") == former && !Jobs(legacy).Any() && !Jobs(reformed).Any(), null);
            check("commercial_clan_recall_is_scoped_delayed_and_safe_with_legacy_workshops",
                !Known(insider, firstDay, true).Contains(first) && Known(insider, firstDay + .2, true).Contains(first)
                && !Known(insider, firstDay + .2, true).Contains(legacy) && !Known(insider, firstDay + .2, false).Contains(first)
                && !Known(outsider, firstDay + .2, true).Contains(first) && !Known(governor, firstDay + .2, true).Contains(first), null);
            Tick(firstDay + .2);
            check("commercial_absence_defers_the_original_governor_and_drops_a_known_deceased_official",
                Known(leader, firstDay + .2, false).Contains(first) && !Known(governor, firstDay + .2, false).Contains(first)
                && !Known(former, firstDay + .2, false).Contains(caravan)
                && !ReputationStore.DueWitnessArrivals(c, GossipFields("timeline", timeline, "time", firstDay + .46))
                    .Any(row => ReadLong(row, "incident_no", 0) == caravan), null);
            const string beforeDelivery = "commercial_before_governor_delivery";
            using (var tx = c.BeginTransaction())
            {
                ReputationStore.InheritWitnessStream(c, tx, timeline, beforeDelivery);
                tx.Commit();
            }
            official["isPrisoner"] = false;
            Tick(firstDay + 9.4);
            Tick(firstDay + 9.5);
            int Desired(long id) => ReadInt(Receipts(id, governor, "reaction").SingleOrDefault(), "desired", 999);
            check("commercial_save_fork_excludes_a_governor_reaction_recorded_after_the_fork",
                ReputationStore.HasRecentCommercialReaction(c,
                    GossipFields("timeline", timeline, "incident", close, "recipient", governor, "subject", buyer),
                    "workshop|" + town + "|0", firstDay + 2)
                && !ReputationStore.HasRecentCommercialReaction(c,
                    GossipFields("timeline", beforeDelivery, "incident", close, "recipient", governor, "subject", buyer),
                    "workshop|" + town + "|0", firstDay + 2), null);
            check("commercial_reactions_are_directional_and_repeat_guard_compares_transaction_dates",
                Math.Abs(Desired(first)) == 1 && Desired(close) == 0 && Math.Abs(Desired(later)) == 1
                && Receipts(first, governor, "knowledge").Count == 1 && Receipts(first, leader, "reaction").Count == 1
                && !Receipts(first, insider, "reaction").Any()
                && CommercialOpinionChange("", "INTJ", .1) == 0 && CommercialOpinionChange("INTJ", "INTJ", .1) == 0
                && CommercialOpinionChange("ENTJ", "INTJ", .1) == 1 && CommercialOpinionChange("ENTJ", "INTJ", .99) == -1,
                new { first, close, later });

            const double victoryDay = firstDay + 10;
            if (!ReputationStore.WitnessPolicyActive(c, timeline))
                ReputationStore.RecordWitnessPolicyActivation(c, timeline, "local_security_fixture");
            long LocalVictory(int number, string threat, string role, bool isPlayer = true)
            {
                string battleId = number.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);
                string source = ReignWitnessOutcomeRules.LocalSecuritySourcePrefix + battleId + "|" + buyer;
                var payload = GossipFields("archetypeId", ReignWitnessOutcomeRules.LocalSecurityVictory, "subjectId", buyer,
                    "role", role, "isPlayer", isPlayer, "sourceEventId", source,
                    "provenanceSummary", "The player helped defeat " + threat + " near the castle.",
                    "nativeWitnessNews", GossipFields("schema", ReignWitnessOutcomeRules.NativeNewsSchema,
                        "kind", ReignWitnessOutcomeRules.LocalSecurityKind, "event", source, "threats", new[] { threat },
                        "settlement", town, "realm", "empire", "clan", clan, "governor", governor, "clanLeader", leader),
                    "witnessOutcome", GossipFields("schema", ReignWitnessOutcomeRules.Schema, "source", source,
                        "subject", buyer, "access", "firsthand", "people", new[] { player }));
                using var tx = c.BeginTransaction();
                long id = ReputationService.AcceptNativeWitnessOutcome(c, campaign, timeline, payload, source, victoryDay, files);
                tx.Commit();
                return id;
            }

            long bandits = LocalVictory(11, "bandits", "victor");
            long looters = LocalVictory(12, "looters", "victor");
            long deserters = LocalVictory(13, "deserters", "assisting_victor");
            var victories = new[] { bandits, looters, deserters }.ToHashSet();
            check("local_security_uses_native_player_victories_and_deduplicates_replays",
                victories.Count == 3 && victories.All(id => id > 0)
                && bandits == LocalVictory(11, "bandits", "victor")
                && LocalVictory(14, "mercenaries", "victor") == 0
                && LocalVictory(15, "looters", "loser") == 0
                && LocalVictory(16, "bandits", "victor", isPlayer: false) == 0, null);
            var officialArrivals = ReputationStore.DueWitnessArrivals(c, GossipFields("timeline", timeline, "time", victoryDay + .2))
                .Where(row => victories.Contains(ReadLong(row, "incident_no", 0))).ToList();
            check("local_security_reports_use_the_office_queue_without_general_circulation",
                officialArrivals.Count == 6 && officialArrivals.All(row =>
                    ReadString(row, "audience", "") == ReputationService.LocalSecurityOfficialRoute
                    && ReadString(row, "recipient_id", "") is governor or leader
                    && ReadDouble(row, "ready_time", 0) >= victoryDay + 1d / 24
                    && ReadDouble(row, "ready_time", 0) <= victoryDay + 3d / 24)
                && !ReputationStore.DueWitnessGroups(c, GossipFields("timeline", timeline, "time", victoryDay + .2))
                    .Any(row => victories.Contains(ReadLong(row, "incident_no", 0))), null);
            bool RemembersVictory(string observer, long id, double day, string topic) =>
                ReputationService.LoadKnownSocialContextCandidates(c, campaign, timeline, observer, day, topic)
                    .Any(row => ReadString(row, "belief_id", "") == "witness_" + id + "_v1");
            check("local_security_clan_prompt_is_delayed_and_scoped_to_the_owner",
                !RemembersVictory(insider, deserters, victoryDay, "Did you hear about the deserters?")
                && RemembersVictory(insider, deserters, victoryDay + .2, "Did you hear about the deserters?")
                && !RemembersVictory(outsider, deserters, victoryDay + .2, "Did you hear about the deserters?"), null);
            Tick(victoryDay + .2);
            check("local_security_official_prompt_records_knowledge_without_an_opinion_hit",
                victories.All(id => Known(governor, victoryDay + .2, true).Contains(id)
                    && Known(leader, victoryDay + .2, true).Contains(id)
                    && !Receipts(id, governor, "reaction").Any()
                    && !Receipts(id, leader, "reaction").Any()
                    && Receipts(id, governor, "knowledge").Count == 1)
                && RemembersVictory(governor, looters, victoryDay + .2, "Tell me about the looters"),
                new { bandits, looters, deserters });
        }
        private static void CheckNativeWitnessOutcomes(ReignDbConnection c, string campaign, Action<string,bool,object> check)
        {
            const string sourceKey = "field-12|defender|retreat";
            var subject = GossipTestHero("native_subject");
            var listener = GossipTestHero("native_witness");
            var contact = GossipTestHero("native_relative");
            listener["spouseId"] = "native_relative";
            var packet = GossipFields("schema", Reign.Core.Contracts.Relationships.ReignWitnessOutcomeRules.Schema,
                "source", sourceKey, "subject", "native_subject", "access", "firsthand", "listeners", new[] { "native_witness" },
                "people", new[] {subject, listener, contact}, "contacts", new[] { GossipFields("from", "native_witness", "to", "native_relative", "reach", "friends") });
            var payload = GossipFields("archetypeId", "coward", "subjectId", "native_subject", "sourceEventId", sourceKey,
                "provenanceSummary", "The defeated commander retreated at the end of the field battle.", "witnessOutcome", packet);
            const string maireas = "lord_B8_l", nereida = "lord_1_45_3", lethessa = "reign_court_castle_EW2_child_4";
            var files = RelationshipsService.RelationshipFileSnapshot.Capture(campaign, "main",
                new[] { "native_subject", "native_witness", maireas, nereida, lethessa, "lord_1_7" });
            WorldSimulationService.EnsureWorldHistorySchema(c);
            CharactersService.EnsureIdentitySchema(c);
            using var tx = c.BeginTransaction();
            long number = ReputationService.AcceptNativeWitnessOutcome(c, campaign, "main", payload, "event-retreat", 20, files);
            long replay = ReputationService.AcceptNativeWitnessOutcome(c, campaign, "main", payload, "second-intake-receipt", 20, files);
            var details = ReputationStore.WitnessIncidentReceipts(c, GossipFields("timeline","main","incident",number,
                "observer","","result","","from",0d,"to",21d,"limit",100,"offset",0));
            check("native_outcome_one_number_with_only_actual_participants", number > 0 && number == replay
                && details.Where(row => ReadString(row,"kind","") == "knowledge").Select(row => ReadString(row,"person",""))
                    .ToHashSet().SetEquals(new[] { "native_subject", "native_witness" }), number);
            packet["source"] = payload["sourceEventId"] = "field-13|defender|uncaptured";
            check("post_defeat_escape_is_not_a_witnessed_retreat",
                ReputationService.AcceptNativeWitnessOutcome(c, campaign, "main", payload, "escape-check", 20, files) == 0, null);
            packet["source"] = payload["sourceEventId"] = "fief-ruling-4";
            packet["access"] = "official_result";
            payload["archetypeId"] = "fair_hand_of_the_crown";
            payload["provenanceSummary"] = "The ruler awarded the fief to an under-landed clan.";
            long ruling = ReputationService.AcceptNativeWitnessOutcome(c, campaign, "main", payload, "ruling-implemented", 20, files);
            check("official_ruling_is_a_fact_without_invented_public_insult", ruling > 0 && ruling != number
                && Reign.Core.Contracts.Relationships.ReignWitnessOutcomeRules.Classify("fair_hand_of_the_crown","fief-ruling-4").Conduct == "government_success", ruling);
            long Outcome(string code,string key,string summary)
            {
                packet["source"]=payload["sourceEventId"]=key; payload["archetypeId"]=code; payload["provenanceSummary"]=summary;
                return ReputationService.AcceptNativeWitnessOutcome(c,campaign,"main",payload,key+"|transport",20,files);
            }
            long breach=Outcome("witness_grave_breach","agreement|pact-9|breach","The ruler broke the defensive pact.");
            long defense=Outcome("witness_defense","obligation|defense-9","The defending ally honored the pact.");
            check("treaty_notice_requires_a_real_agreement_or_obligation",breach>0 && defense>0 && breach!=defense
                && Outcome("witness_defense","unrelated-day","A treaty expired.")==0,new{breach,defense});
            payload["publicMatterId"]="ruling-12";
            long allegation=Outcome("witness_court_accusation","noble_judgment|ruling-12|native_subject","The court publicly named the accused.");
            long withdrawn=Outcome("witness_court_reversal","noble_reversal|ruling-12|native_subject","The ruling was withdrawn.");
            long repeated=ReputationService.AcceptNativeWitnessOutcome(c,campaign,"main",payload,"another-transport",20,files);
            var versionRows=ReignDatabase.QuerySql(c,"SELECT version,base_delta,reason FROM witness_versions WHERE incident_no=$id ORDER BY version;",
                new(){["id"]=allegation});
            check("unsupported_public_ruling_and_reversal_share_one_number_without_personal_guilt",allegation>0 && withdrawn==allegation
                && repeated==allegation && versionRows.Count==2 && versionRows.All(row=>ReadInt(row,"base_delta",-1)==0)
                && ReadString(versionRows[1],"reason","")=="correction",versionRows);
            check("reversal_cannot_clear_an_unrelated_source",Outcome("witness_court_reversal","noble_reversal|another-case|native_subject","Withdrawn.")==0,null);
            check("withdrawal_removes_embellishment_while_respecting_each_listeners_original_evidence",
                ReputationService.CorrectedWitnessCredit(-36,GossipFields("version",1,"desired",-27))==-27
                && ReputationService.CorrectedWitnessCredit(-36,GossipFields("version",2,"evidence_weight",.4,"stake",1,"temperament",1))==-14
                && ReputationService.CorrectedWitnessCredit(-36,null)==0 && ReputationService.CorrectedWitnessCredit(0,GossipFields("version",1,"desired",-27))==0,null);
            packet["access"]="firsthand";
            check("repeated_house_visit_has_an_attendance_source",Outcome("witness_repeated_visits","house_visit|confirmed-visit-9","A repeat visit was witnessed.")>0
                && Outcome("witness_repeated_visits","town-entry-9","The traveler entered town.")==0,null);
            packet["source"] = payload["sourceEventId"] = "fief-ruling-5";
            packet["access"] = "official_result"; payload["archetypeId"] = "fair_hand_of_the_crown";
            payload["provenanceSummary"] = "The ruler announced a new fief award.";
            packet["listeners"] = new[] { "person_absent_from_source" };
            check("native_source_requires_a_linked_person_for_every_listener",
                ReputationService.AcceptNativeWitnessOutcome(c, campaign, "main", payload, "orphan", 20, files) == 0, null);

            const string legacy = "combat_91111.2700_0|defender|captain";
            const string victory = "Maireas led a war party to victory.";
            const string defeat = "Nereida led a war party in defeat.";
            long Battle(string key, string actor, string code, string summary, string transport, string timeline = "main",
                Dictionary<string, object> news = null)
            {
                var evidence = GossipFields("schema", Reign.Core.Contracts.Relationships.ReignWitnessOutcomeRules.Schema,
                    "source", key, "subject", actor, "access", "firsthand", "people", new[] { GossipTestHero(actor) },
                    "listeners", Array.Empty<string>(), "contacts", Array.Empty<Dictionary<string, object>>());
                var outcome = GossipFields("subjectId", actor, "archetypeId", code, "sourceEventId", key,
                    "provenanceSummary", summary, "witnessOutcome", evidence);
                if (news != null) outcome["nativeWitnessNews"] = news;
                return ReputationService.AcceptNativeWitnessOutcome(c, campaign, timeline, outcome, transport, 20, files);
            }
            // Exactly the two genuine native receipts which collided on the pre-upgrade key.
            var original = new ReputationService.WitnessedFact(campaign, "main", 20, "native_outcome", legacy,
                "057453_5e63fd7e", "legacy-capture", "field_victory", maireas, "", maireas, victory, 18, .3);
            long oldNumber = ReputationService.RecordWitnessedFact(c, original, Array.Empty<ReputationService.WitnessExposure>());
            ReputationStore.InheritWitnessStream(c, tx, "main", "battle_before_defeat");
            long distinct = Battle(legacy, nereida, "weak_captain", defeat, "057465_40e954b5");
            bool priorRetained = Battle(legacy, maireas, "strong_captain", victory, "requeued-victory") == oldNumber;
            bool duplicateRetained = Battle(legacy, nereida, "weak_captain", defeat, "requeued-defeat") == distinct;
            var retained = ReignDatabase.QuerySql(c,
                "SELECT subject_id,conduct,base_delta FROM witness_incidents WHERE incident_no=$id;", new() { ["id"] = distinct }).SingleOrDefault();
            check("old_field_key_preserves_number_and_accepts_other_documented_commander_once",
                oldNumber > 0 && distinct > 0 && distinct != oldNumber && priorRetained && duplicateRetained
                && ReadString(retained, "subject_id", "") == nereida && ReadString(retained, "conduct", "") == "command_defeat"
                && ReadInt(retained, "base_delta", 0) == -18, new { oldNumber, distinct });
            long inherited = Battle(legacy, maireas, "strong_captain", victory, "inherited", "battle_before_defeat");
            long branched = Battle(legacy, nereida, "weak_captain", defeat, "new-on-branch", "battle_before_defeat");
            check("field_outcome_replay_honors_the_inherited_witness_boundary", inherited == oldNumber && branched > 0
                && branched != distinct && branched != oldNumber
                && Battle(legacy, nereida, "weak_captain", defeat, "branch-repeat", "battle_before_defeat") == branched, null);

            const string firstBattle = "combat_v2_79d1c31e3f8d4c84961378813eaa8c96";
            const string secondBattle = "combat_v2_e2d01871b3be48eb997cbb2e51d6d139";
            string firstKey = firstBattle + "|attacker|" + maireas + "|captain";
            string otherCaptainKey = firstBattle + "|defender|" + nereida + "|captain";
            string laterKey = secondBattle + "|attacker|" + maireas + "|captain";
            long first = Battle(firstKey, maireas, "strong_captain", victory, "first-transport");
            long other = Battle(otherCaptainKey, nereida, "weak_captain", defeat, "other-captain");
            long later = Battle(laterKey, maireas, "strong_captain", victory, "later-transport");
            string alliedKey = firstBattle + "|attacker|" + lethessa + "|captain";
            long allied = Battle(alliedKey, lethessa, "strong_captain", "Lethessa led a war party to victory.", "allied-commander");
            check("field_battle_keys_keep_two_real_captains_and_a_same_principal_later_victory",
                first > 0 && other > 0 && later > 0 && allied > 0 && new[] { first, other, later, allied }.Distinct().Count() == 4
                && Battle(firstKey, maireas, "strong_captain", victory, "new-delivery-id") == first
                && Battle(otherCaptainKey, nereida, "weak_captain", defeat, "another-loss-delivery") == other,
                new { first, other, later, allied });
            check("field_outcome_requires_its_recorded_role_and_principal",
                Battle(firstKey, nereida, "strong_captain", victory, "wrong-principal") == 0
                && Battle(firstKey, maireas, "tactician", victory, "wrong-role") == 0
                && Battle(firstKey, maireas, "weak_captain", defeat, "contradicted-result") == 0
                && Battle("combat_v2_0|attacker|" + maireas + "|captain", maireas, "strong_captain", victory, "invalid-receipt") == 0
                && Battle(firstBattle + "|defender|" + nereida + "|uncaptured", nereida, "coward", defeat, "escape") == 0, null);
            check("field_odds_use_one_shared_inclusive_65_percent_boundary",
                ReignWitnessOutcomeRules.BattleOddsBand(100,165) == "comparable"
                && ReignWitnessOutcomeRules.BattleOddsBand(165,100) == "comparable"
                && ReignWitnessOutcomeRules.BattleOddsBand(100,166) == "stronger"
                && ReignWitnessOutcomeRules.BattleOddsBand(166,100) == "weaker"
                && ReignWitnessOutcomeRules.FieldBattleDelta(0,100,false) == 0, null);
            check("field_opinion_scales_size_and_upsets_without_rewards_for_looter_cleanup",
                ReignWitnessOutcomeRules.FieldBattleDelta(100,100,true) == 12
                && ReignWitnessOutcomeRules.FieldBattleDelta(100,400,true) == 47
                && ReignWitnessOutcomeRules.FieldBattleDelta(100,20,false) == -25
                && ReignWitnessOutcomeRules.FieldBattleDelta(100,20,true) == 0
                && ReignWitnessOutcomeRules.FieldBattleDelta(100,400,false) == 0
                && ReignWitnessOutcomeRules.FieldBattleDelta(400,400,true) == 24, null);
            string groupBattle = "combat_v2_" + Guid.NewGuid().ToString("N");
            var news = GossipFields("kind", "field_battle", "schema", ReignWitnessOutcomeRules.NativeNewsSchema, "event", groupBattle,
                "own", 100, "opposition", 400, "won", true, "settlement", "local", "realm", "host",
                "realms", new[] { "origin_a", "origin_b" }, "survivors", true, "x", 10d, "y", 10d);
            long groupNumber = Battle(groupBattle + "|attacker|" + maireas + "|captain", maireas, "strong_captain", victory,
                "verified-fighters", news: news);
            var groupReadback = ReputationStore.DueWitnessGroups(c, GossipFields("timeline", "main", "time", 21d))
                .SingleOrDefault(row => ReadLong(row, "incident_no", 0) == groupNumber);
            check("verified_battle_accepts_ordinary_witness_source_without_a_named_listener", groupNumber > 0
                && ReadInt(groupReadback, "base_delta", 0) == 47
                && ReadString(groupReadback, "payload_json", "").Contains("origin_b", StringComparison.Ordinal), groupReadback);
            const string gariosSiege = "siege_castle_B5_91117.2100|besieger";
            const string siegeSummary = "Garios failed to take Rhemtoil Castle before the siege ended.";
            long siege = Battle(gariosSiege, "lord_1_7", "inept_besieger", siegeSummary, "siege-record");
            long newSiege = Battle("siege_castle_B5_4580185c3f0d43078848e1af08b27b94|besieger", "lord_1_7",
                "siege_commander", "Garios brought the siege of Rhemtoil Castle to victory.", "new-siege-result");
            var siegeRows = ReignDatabase.QuerySql(c,
                "SELECT base_delta FROM witness_incidents WHERE incident_no IN ($old,$new) ORDER BY base_delta;",
                new() { ["old"] = siege, ["new"] = newSiege });
            check("historical_garios_report_remains_at_its_original_number_while_a_new_verified_victory_receives_positive_credit",
                siege > 0 && newSiege > 0 && siege != newSiege && siege != distinct
                && Battle(gariosSiege, "lord_1_7", "inept_besieger", siegeSummary, "siege-retry") == siege
                && siegeRows.Select(row => ReadInt(row, "base_delta", 0)).SequenceEqual(new[] { -36, 36 }), new { siege, newSiege });
            CheckNobleWitnessDocuments(c,campaign,files,check);
            tx.Rollback();
        }

        private static void CheckNobleWitnessDocuments(ReignDbConnection c, string campaign,
            RelationshipsService.RelationshipFileSnapshot files, Action<string,bool,object> check)
        {
            const string claimant="native_witness", accuser="native_subject", timeline="main";
            const string matter="noble_matter_12345678123456781234567812345678";
            const string activation="noble_activation_87654321876543218765432187654321";
            const string oldMatter="noble_matter_01234567012345670123456701234567";
            const string oldKey="noble_judgment|"+oldMatter+"|"+accuser, publicKey="noble_judgment|"+matter+"|"+accuser;
            string excerpt=ReignWitnessOutcomeRules.SignedChargeExcerpt("Claimant");
            string entry=ReignWitnessOutcomeRules.SignedChargeEntry("Accuser","Claimant");
            var parsed=GossipFields("nobleDocketTurn",GossipFields("evidenceReveals",new[] {
                GossipFields("evidenceId",ReignWitnessOutcomeRules.SignedChargeEvidence,"supportingQuote",excerpt),
                GossipFields("evidenceId","invented_document","supportingQuote",excerpt) }));
            var docket=GossipFields("conversationMode","noble_docket","discoverableEvidence",new[] {
                GossipFields("evidenceId",ReignWitnessOutcomeRules.SignedChargeEvidence) });
            var normalized=CourtService.NormalizeNobleDocketTurn(parsed,docket,entry);
            var withheld=CourtService.NormalizeNobleDocketTurn(parsed,docket,"The records are inconclusive.");
            check("noble_document_retains_only_the_named_publicly_disclosed_quote",
                ReadString(ReadDictionary(normalized,"revealedEvidenceQuotes"),ReignWitnessOutcomeRules.SignedChargeEvidence,"")==excerpt
                && ReadStringList(normalized,"revealedEvidenceIds").Count==1 && ReadStringList(withheld,"revealedEvidenceIds").Count==0,null);

            if (!ReputationStore.WitnessPolicyActive(c,timeline))
                ReputationStore.RecordWitnessPolicyActivation(c,timeline,"court-document-isolated-checkpoint");
            var disclosure=GossipFields("templateId",ReignWitnessOutcomeRules.FalseChargeTemplate,"campaignId",campaign,
                "timelineId",timeline,"matterId",matter,"activationReceiptId",activation,"ruling","side_a","ruledForHeroId",claimant,
                "ruledAgainstHeroId",accuser,"sourceHeroId",claimant,"implicatesHeroId",accuser,"claimantName","Claimant",
                "accuserName","Accuser","evidenceId",ReignWitnessOutcomeRules.SignedChargeEvidence,
                "canonicalTruthHash",Sha256Hex(matter+"|"+entry),"publishedExcerpt",excerpt);
            var packet=GossipFields("schema",ReignWitnessOutcomeRules.Schema,"source",publicKey,"subject",accuser,
                "access","official_result","listeners",new[]{claimant},"people",new[]{GossipTestHero(accuser),GossipTestHero(claimant)});
            var outcome=GossipFields("archetypeId",ReignWitnessOutcomeRules.SignedChargeOutcome,"subjectId",accuser,
                "sourceEventId",publicKey,"publicMatterId",matter,"role","subject","publicFindingEvidence","authoritative",
                "publicSignedCharge",disclosure,"witnessOutcome",packet,"provenanceSummary",ReignWitnessOutcomeRules.SignedChargeFinding("Accuser","Claimant"));
            long Accept() => ReputationService.AcceptNativeWitnessOutcome(c,campaign,timeline,outcome,"published-register",22,files);
            bool Denied(string field,string change)
            {
                object original=disclosure[field]; disclosure[field]=change; long result=Accept(); disclosure[field]=original; return result==0;
            }
            packet["listeners"]=Array.Empty<string>();
            bool absent=Accept()==0;
            packet["listeners"]=new[]{claimant};
            check("noble_charge_rejects_generic_chain_wrong_side_wrong_subject_absent_source_and_unsigned_words",
                absent && Denied("evidenceId","truth_chain") && Denied("ruling","side_b") && Denied("implicatesHeroId",claimant)
                && Denied("campaignId","different") && Denied("timelineId","sibling") && Denied("sourceHeroId",accuser)
                && Denied("publishedExcerpt","The documents support the claimant.") && Denied("canonicalTruthHash","unbound"),null);
            long proven=Accept();
            long replay=Accept();
            var fact=ReputationStore.FindWitnessSource(c,GossipFields("timeline",timeline,"sourceKind","public_court_record","sourceKey",publicKey));
            check("signed_false_charge_names_its_filer_once_without_presuming_material_damage",proven>0 && replay==proven
                && ReadString(fact,"subject_id","")==accuser && ReadString(fact,"conduct","")=="false_accusation" && ReadInt(fact,"base_delta",0)==-18,proven);

            outcome.Remove("publicSignedCharge");
            outcome["publicMatterId"]=oldMatter; packet["source"]=outcome["sourceEventId"]=oldKey;
            foreach (string obsolete in new[]{"witness_court_deception","witness_court_abuse","witness_court_treason"})
            {
                outcome["archetypeId"]=obsolete;
                check("generic_noble_packet_creates_no_new_"+obsolete,Accept()==0,null);
            }
            const string oldSummary="The court heard public evidence of treason by Accuser.";
            outcome["archetypeId"]="witness_court_treason"; outcome["provenanceSummary"]=oldSummary;
            const string oldReceipt="generic-docket-event";
            ReignDatabase.ExecuteSql(c,@"INSERT INTO world_history_events(event_id,campaign_id,timeline_id,sequence,world_day,event_type,phase,
correlation_id,summary,source,is_complete,payload_json,created_utc)
VALUES($id,$campaign,$timeline,1,22,'social_outcome','completed',$key,$summary,'reign_social',1,$payload,'verification');",
                GossipFields("id",oldReceipt,"campaign",campaign,"timeline",timeline,"key",oldKey,"summary",oldSummary,"payload",Json.Serialize(outcome)));
            var old=new ReputationService.WitnessedFact(campaign,timeline,22,"public_court_record",oldKey,oldReceipt,"generichash",
                "treason",accuser,"",accuser,oldSummary,-60,1,"authoritative","empire");
            var hearer=new ReputationService.WitnessExposure(claimant,"official_result",0,0,0,
                Array.Empty<ReputationService.WitnessStake>(), Array.Empty<ReputationService.WitnessContact>());
            long historical=ReputationService.RecordWitnessedFact(c,old,new[]{hearer});
            var known=ReputationStore.KnownWitnessIncidents(c,GossipFields("timeline",timeline,"subject",accuser,"observer",claimant,
                "to",23d,"limit",20)).Single(r=>ReadLong(r,"incident_no",0)==historical);
            check("old_noble_judgment_retains_number_and_known_version_without_speaking_for_the_accused",
                historical>0 && Accept()==historical && ReadInt(known,"version",0)==1 && ReadString(known,"author_id","x")==""
                && ReadString(known,"summary","").Contains("no independent proof") && !ReadString(known,"summary","").Contains("treason"),historical);

            var independent=old with { Key="noble_judgment|noble_matter_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb|"+accuser,
                Receipt="independent-support",Evidence="corroborated" };
            long other=ReputationService.RecordWitnessedFact(c,independent,new[]{hearer});
            var separate=ReputationStore.KnownWitnessIncidents(c,GossipFields("timeline",timeline,"subject",accuser,"observer",claimant,
                "to",23d,"limit",20)).Single(r=>ReadLong(r,"incident_no",0)==other);
            check("old_noble_filter_preserves_independently_corroborated_and_other_producers",
                other!=historical && !ReadBool(separate,"historical_noble_judgment",false) && ReadString(separate,"summary","")==oldSummary,null);

            var pending=GossipFields("timeline",timeline,"incident",historical,"time",22d,"due",22.1d,"version",1,
                "sender",claimant,"recipient","court_mail_recipient","audience","clan","recipientRealm","empire");
            pending["seq"]=ReputationStore.NextWitnessSequence(c,pending);
            ReputationStore.EnqueueWitnessContact(c,pending);
            var letter=ReputationStore.DueWitnessArrivals(c,GossipFields("timeline",timeline,"time",22.2d))
                .FirstOrDefault(r=>ReadLong(r,"incident_no",0)==historical && ReadString(r,"recipient_id","")=="court_mail_recipient");
            check("old_queued_court_finding_carries_the_ruling_with_no_new_offense_credit",
                letter!=null && ReadInt(letter,"base_delta",-1)==0 && ReadString(letter,"conduct","")=="public_accusation",historical);

            SpymasterStore.ApplyWitnessOperationSchema(c);
            ReputationStore.ApplyPlayerLogIndexes(c);
            ReignDatabase.ExecuteSql(c,@"INSERT INTO identity_roster(hero_id,is_alive,is_adult,is_lord,is_player,is_ruler,kingdom_id)
SELECT 'court_document_ruler',1,1,1,1,1,'empire' WHERE NOT EXISTS(
 SELECT 1 FROM identity_roster WHERE is_alive=1 AND is_player=1 AND is_ruler=1 AND kingdom_id='empire');");
            var office=GossipFields("timeline",timeline,"agent","court_documents_agent","target",accuser,"realm","empire",
                "office","court_documents_office","mission","court_documents_report","time",23d,"source","","incident",0,"mitigation",false);
            office["seq"]=ReputationStore.NextWitnessSequence(c,office);
            SpymasterStore.DiscoverWitnessReports(c,office);
            var discovered=SpymasterStore.WitnessIntelligence(c,office,false);
            var actionable=SpymasterStore.WitnessIntelligence(c,office,true);
            check("office_can_find_original_ruling_but_exploits_only_its_independently_proven_signed_charge",
                discovered.Any(r=>ReadLong(r,"incident_no",0)==historical && ReadString(r,"summary","").Contains("no independent proof"))
                && actionable.All(r=>ReadLong(r,"incident_no",0)!=historical)
                && actionable.Any(r=>ReadLong(r,"incident_no",0)==proven && ReadString(r,"contact_id","")=="court_record"),new {historical,proven});

            var revision=old with {Key="noble_reversal|"+oldMatter+"|"+accuser,Receipt="court-withdrawal",Base=0,Summary="The court withdrew its ruling."};
            long corrected=ReputationService.CorrectCourtFinding(c,revision,oldKey,new[]{hearer});
            var revisions=ReignDatabase.QuerySql(c,"SELECT version,base_delta,summary FROM witness_versions WHERE incident_no=$id ORDER BY version;",
                GossipFields("id",historical));
            check("reversing_generic_noble_judgment_retires_credit_and_preserves_original_receipt",corrected==historical && revisions.Count==2
                && ReadInt(revisions[0],"base_delta",0)==-60 && ReadInt(revisions[1],"base_delta",-1)==0
                && !ReadString(revisions[1],"summary","").Contains("public evidence heard"),revisions);
        }

        private static void CheckPlayerReputationLog(Action<string,bool,object> check)
        {
            string campaign="__gossip_test_log_"+Guid.NewGuid().ToString("N");
            const string timeline="main";
            try
            {
                using var c=ReignDatabase.OpenCampaignConnection(campaign);
                WorldSimulationService.WorldHistoryOpenTimelineApi(GossipFields("campaignId",campaign,"timelineId",timeline));
                CourtService.EnsureCourtSchema(c);
                CharactersService.EnsureIdentitySchema(c);
                RelationshipsService.EnsureWorldRelationshipSchema(c);
                SpymasterSelfTestStore.SeedWitnessOffice(c,campaign,timeline);
                string generation=ReadString(ReadMemoryPrecisionState(c),"restore_generation","");
                Dictionary<string,object> Page(string side="both",string before="") =>
                    ReputationService.PlayerReputationLog(GossipFields("campaignId",campaign,"timelineId",timeline,
                        "restoreGeneration",generation,"side",side,"pageSize",1,"before",before,"playerHeroStringId","contact"));
                check("reputation_log_legacy_campaign_stays_private",!ReadBool(Page(),"ok",true),null);
                long first,second,reported;
                var deed=new ReputationService.WitnessedFact(campaign,timeline,91,"native_tournament","win-a","a","a",
                    "arena_win","ruler","","ruler","You won the first tourney.",4,.4);
                var hearer=new ReputationService.WitnessExposure("ruler","clan",0,0,0,
                    Array.Empty<ReputationService.WitnessStake>(),Array.Empty<ReputationService.WitnessContact>());
                using (var tx=c.BeginTransaction())
                {
                    ReputationStore.RecordWitnessPolicyActivation(c,timeline,"isolated_player_log_fixture");
                    first=ReputationService.RecordWitnessedFact(c,deed,Array.Empty<ReputationService.WitnessExposure>());
                    second=ReputationService.RecordWitnessedFact(c,deed with {Key="win-b",Receipt="b",Day=92},Array.Empty<ReputationService.WitnessExposure>());
                    var claim=deed with {Kind="fabrication",Key="private",Receipt="c",Author="contact",Base=-18,
                        Conduct="public_accusation",Evidence="allegation",Summary="This unreported accusation is private."};
                    ReputationService.RecordWitnessedFact(c,claim,Array.Empty<ReputationService.WitnessExposure>());
                    reported=ReputationService.RecordWitnessedFact(c,claim with {Key="reported",Receipt="d",Summary="A toll was disputed."},new[]{hearer});
                    var revision=GossipFields("timeline",timeline,"incident",reported,"version",2,"receipt","e",
                        "reason","correction","summary","The receipt cleared the household.","evidence","corrected","base",0,"time",94d);
                    revision["seq"]=ReputationStore.NextWitnessSequence(c,revision);
                    ReputationStore.InsertWitnessVersion(c,revision);
                    tx.Commit();
                }
                var start=Page();
                var positive=ReadDictionary(start,"positive");
                var entries=ReadDictionaryList(positive,"entries");
                var adverse=ReadDictionaryList(ReadDictionary(start,"negative"),"entries");
                check("reputation_log_own_deeds_and_keyset",entries.Count==1 && ReadLong(entries[0],"number",0)==second &&
                    ReadString(entries[0],"evidence","")=="Your deed" && ReadLong(ReadDictionaryList(ReadDictionary(
                        Page("positive",ReadString(positive,"next","")),"positive"),"entries").Single(),"number",0)==first,start);
                check("reputation_log_only_known_versions_and_player_scope",adverse.Count==1 && ReadLong(adverse[0],"number",0)==reported &&
                    ReadInt(adverse[0],"version",0)==1 && ReadString(adverse[0],"description","")=="A toll was disputed." &&
                    ReadString(ReadDictionary(start,"negative"),"next","")=="",adverse);
                check("reputation_log_does_not_expose_witness_or_delta",adverse.Single().Keys.OrderBy(x=>x).SequenceEqual(
                    new[]{"description","evidence","knownDay","number","reach","version"}.OrderBy(x=>x)),adverse);
                check("reputation_log_rejects_stale_generation",!ReadBool(ReputationService.PlayerReputationLog(
                    GossipFields("campaignId",campaign,"timelineId",timeline,"restoreGeneration","removed-generation")),"ok",true),null);
                using (var tx=c.BeginTransaction())
                {
                    var p=GossipFields("timeline",timeline,"incident",reported,"version",2,"evidence","corrected","time",95d,
                        "knowledge",Json.Serialize(new[]{ GossipFields("observer","ruler","sender","contact","route","clan","silent",0,
                            "chance",0d,"roll",.5,"inclination",0d) }));
                    p["seq"]=ReputationStore.NextWitnessSequence(c,p);
                    ReputationStore.InsertWitnessKnowledge(c,p);
                    tx.Commit();
                }
                var updated=ReadDictionaryList(ReadDictionary(Page("negative"),"negative"),"entries").Single();
                check("reputation_log_correction_only_after_delivery",ReadLong(updated,"number",0)==reported &&
                    ReadString(updated,"evidence","")=="Corrected" && ReadInt(updated,"version",0)==2,updated);
            }
            finally { ReignPostgreSqlStorage.DropCampaign(campaign); }
        }
    }
}
