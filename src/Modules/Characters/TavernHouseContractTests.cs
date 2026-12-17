using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIPortraits;
using Reign.Shared.Characters;

namespace ReignServer
{
    internal static partial class CharactersService
    {
        internal static List<Dictionary<string, object>> RunTavernHouseContractTests()
        {
            var results = new List<Dictionary<string, object>>();
            void Check(string name, Action test)
            {
                try { test(); results.Add(new Dictionary<string, object> { ["ok"] = true, ["passed"] = true, ["caseId"] = "tavern_house_" + name, ["summary"] = name }); }
                catch (Exception ex) { results.Add(new Dictionary<string, object> { ["ok"] = true, ["passed"] = false, ["caseId"] = "tavern_house_" + name, ["summary"] = ex.Message }); }
            }
            void Require(bool value, string failure) { if (!value) throw new InvalidOperationException(failure); }
            bool Rejects(Action test) { try { test(); return false; } catch (InvalidDataException) { return true; } catch (OverflowException) { return true; } }
            Dictionary<string, object> Hero(string id, string name, double age = 23) => new Dictionary<string, object> {
                ["heroStringId"] = id, ["name"] = name, ["age"] = age, ["isAvailable"] = true };
            var roster = new List<Dictionary<string, object>> { Hero("madam", "Aelia Varro", 29), Hero("worker-a", "Mira Cassia"), Hero("worker-b", "Tavian Corvus") };
            Dictionary<string, object> Charge(string id, object gold, string evidence) => new Dictionary<string, object> { ["heroId"] = id, ["gold"] = gold, ["evidence"] = evidence };
            Check("current_house_role_in_character_prompt_and_legacy_biography", () =>
            {
                var hero = Hero("worker-a", "Mira Cassia");
                const string oldBio = "Mira Cassia kept a wine seller's stock before choosing to work at the town's tavern house.";
                const string extra = "A Danustica tavern woman, formerly a tavern keeper in Poros.";
                var house = TestDict("identityId", "identity-worker-a", "heroStringId", "worker-a", "townId", "town_ES1",
                    "active", true, "madam", false, "biography", oldBio);
                hero["tavernHouse"] = house;
                hero["occupation"] = "Special";
                hero["nativeEncyclopediaText"] = oldBio;
                var background = TestDict("version", 5, "nativeEncyclopediaText", oldBio,
                    "encyclopediaText", oldBio + "\n\n" + extra);
                EnsureEncyclopediaText(background, hero);
                string corrected = ReadPublicEncyclopediaText(background);
                Require(corrected.StartsWith("Mira Cassia is a brothel worker.") && !corrected.Contains("tavern woman")
                    && corrected.Contains("formerly a tavern keeper in Poros") && corrected.Contains("wine seller's stock"),
                    "The current job changes in both paragraphs while past work remains.");
                EnsureEncyclopediaText(background, hero);
                Require(ReadPublicEncyclopediaText(background) == corrected, "A second refresh changed or duplicated the biography.");
                string currentBio = CurrentTavernHouseBiography(hero);
                string projected = TavernHouseDescriptions.JoinPublicBiography(currentBio, oldBio, oldBio + "\n\n" + extra, TavernHouseDescriptions.Worker);
                Require(projected == corrected, "A late client encyclopedia response must keep the same corrected prefix and suffix.");

                var voice = TestDict("speechStyle", "plainspoken", "socialMask", "a tavern keeper", "tells", "folds her hands");
                string foundation = DialogueService.BuildStableCharacterPrompt("worker-a", "Mira Cassia", hero, TestDict("voice", voice));
                Require(foundation.Contains("Role: brothel worker") && foundation.Contains("plainspoken")
                    && !foundation.Contains("a tavern keeper") && ReadString(voice, "socialMask", "") == "a tavern keeper"
                    && ReadString(hero, "occupation", "") == "Special",
                    "Speaker canon must win without changing native occupation or the saved voice.");
                Require(ReadString(NarrativeReadableFacts(hero), "occupation", "") == "brothel worker", "Character construction uses the same role.");
                house["madam"] = true;
                Require(PromptOccupation(hero) == "madam", "Promotion must be reflected immediately.");
                house["active"] = false;
                Require(PromptOccupation(hero) == "former brothel worker", "A departed worker must retain the past role, not an active one.");
                house["heroStringId"] = "someone-else";
                hero["occupation"] = "Innkeeper";
                Require(PromptOccupation(hero) == "Innkeeper", "A different identity must retain its genuine occupation.");
            });
            Check("invitation_native_roster_and_renown_boundaries", () =>
            {
                var hero = Hero("worker-a", "Mira Cassia");
                var house = TestDict("identityId", "identity-worker-a", "heroStringId", "worker-a", "townId", "town_ES1",
                    "active", true, "madam", false);
                hero["tavernHouse"] = house;
                Require(CanUseTavernHouseInvitation(hero, "worker-a", "town_ES1")
                    && !CanUseTavernHouseInvitation(hero, "worker-b", "town_ES1")
                    && !CanUseTavernHouseInvitation(hero, "worker-a", "town_ES2"),
                    "Only a matching adult worker at their own venue may receive the cue.");
                hero["age"] = 17;
                Require(!CanUseTavernHouseInvitation(hero, "worker-a", "town_ES1"), "A minor cannot receive the cue.");
                hero["age"] = 28;
                house["madam"] = true;
                Require(!CanUseTavernHouseInvitation(hero, "worker-a", "town_ES1"), "The madam cannot receive the worker cue.");
                house["madam"] = false;
                house["active"] = false;
                Require(!CanUseTavernHouseInvitation(hero, "worker-a", "town_ES1"), "Former staff cannot receive the cue.");
                Require(new[] { -1d, 0d, 99d, 100d, 500d, 1000d, 1499d, 1500d, 9000d, double.NaN,
                        double.NegativeInfinity, double.PositiveInfinity }.Select(TavernHouseRules.SocialInvitationChance)
                    .SequenceEqual(new[] { 25, 25, 25, 26, 30, 35, 39, 40, 40, 25, 25, 25 }),
                    "The renown formula or default for invalid renown drifted.");
                Require(!TavernHouseRules.CanRollSocialInvitation(0, 0, 1)
                    && !TavernHouseRules.CanRollSocialInvitation(1, 0, 0)
                    && TavernHouseRules.CanRollSocialInvitation(1, 0, 1)
                    && !TavernHouseRules.CanRollSocialInvitation(1, 1, 1)
                    && TavernHouseRules.CanRollSocialInvitation(2, 1, 1),
                    "Only unused event progress with an open seat may trigger another roll.");
            });
            Check("structured_turn_never_extracts_recruitment_from_speech", () => {
                var state = new Dictionary<string, object> { ["structuredActionProtocolVersion"] = Reign.Core.Contracts.Actions.ActionNegotiation.ProtocolVersion };
                var response = new Dictionary<string, object> { ["reply"] = "I will join your clan permanently for 100 denars." };
                FinalizeTavernHouseTerms(state, response, "worker-a", "explicit-turn", true);
                Require(!response.ContainsKey("recruitmentAgreement") && !response.ContainsKey("termsError"), "Structured conversation attempted legacy recruitment extraction.");
            });
            Check("exact_visible_terms", () => {
                const string speech = "I offer Mira Cassia for 120 denars. Tavian Corvus is free of charge. I offer Aelia Varro for 450 denars.";
                var charges = ValidateTavernHouseQuoteCharges(new List<Dictionary<string, object>> {
                    Charge("worker-a", 120, "I offer Mira Cassia for 120 denars."), Charge("worker-b", 0, "Tavian Corvus is free of charge."), Charge("madam", 450, "I offer Aelia Varro for 450 denars.") }, roster, speech);
                Require(charges.Count == 3 && charges.Sum(x => ReadInt(x, "gold", 0)) == 570, "Visible individual prices did not produce the exact total.");
                Require(ReadString(charges[0], "displayName", "") == "Mira Cassia", "Display name was not resolved from the native identity.");
            });
            Check("unproven_and_changed_terms_rejected", () => {
                var valid = Charge("worker-a", 120, "Mira Cassia for 120 denars.");
                Require(Rejects(() => ValidateTavernHouseQuoteCharges(new List<Dictionary<string, object>> { valid }, roster, "I refuse.")), "Old terms survived a current refusal.");
                foreach (object price in new object[] { -1, 12.5, 0, 12, 1200 })
                    Require(Rejects(() => ValidateTavernHouseQuoteCharges(new List<Dictionary<string, object>> { Charge("worker-a", price, "Mira Cassia for 120 denars.") }, roster, "Mira Cassia for 120 denars.")), "A mismatched or invalid price passed.");
                foreach (string uncertain in new[] { "Perhaps Mira Cassia for 120 denars.", "Mira Cassia for 120 denars?", "Mira Cassia for 120 denars if her sister agrees.", "I cannot offer Mira Cassia for 120 denars." })
                    Require(Rejects(() => ValidateTavernHouseQuoteCharges(new List<Dictionary<string, object>> { Charge("worker-a", 120, uncertain) }, roster, uncertain)), "Conditional/questioned/refused evidence passed: " + uncertain);
                Require(Rejects(() => ValidateTavernHouseQuoteCharges(new List<Dictionary<string, object>> { valid, valid }, roster, "Mira Cassia for 120 denars.")), "Duplicate participant passed.");
                Require(Rejects(() => ValidateTavernHouseQuoteCharges(new List<Dictionary<string, object>> { Charge("unknown", 120, "Mira Cassia for 120 denars.") }, roster, "Mira Cassia for 120 denars.")), "Unknown identity passed.");
                var childRoster = new List<Dictionary<string, object>> { Hero("worker-a", "Mira Cassia", 17) };
                Require(Rejects(() => ValidateTavernHouseQuoteCharges(new List<Dictionary<string, object>> { valid }, childRoster, "Mira Cassia for 120 denars.")), "Minor passed quote validation.");
                var dead = Hero("worker-a", "Mira Cassia"); dead["isAlive"] = false;
                Require(Rejects(() => ValidateTavernHouseQuoteCharges(new List<Dictionary<string, object>> { valid }, new List<Dictionary<string, object>> { dead }, "Mira Cassia for 120 denars.")), "A deceased participant passed native availability validation.");
                Require(Rejects(() => ValidateTavernHouseQuoteCharges(Enumerable.Repeat(valid, 5).ToList(), roster, "Mira Cassia for 120 denars.")), "A fifth participant was silently dropped.");
            });
            Check("receipt_replay_is_exact", () => {
                var a = new Dictionary<string, object> { ["visitId"] = "visit", ["agreementId"] = "quote", ["paidGold"] = 120, ["startedDay"] = 42d, ["participantHeroIds"] = new[] { "worker-a" } };
                var b = new Dictionary<string, object>(a); Require(TavernHouseReceiptMatches(a, b), "Exact receipt retry failed.");
                b["paidGold"] = 0; Require(!TavernHouseReceiptMatches(a, b), "Changed payment reused a receipt.");
                b = new Dictionary<string, object>(a); b["participantHeroIds"] = new[] { "madam" }; Require(!TavernHouseReceiptMatches(a, b), "Participant substitution reused a receipt.");
                b = new Dictionary<string, object>(a); b["startedDay"] = 43d; Require(!TavernHouseReceiptMatches(a, b), "Changed campaign day reused a receipt.");
            });
            Check("confirm_returns_immutable_exact_pending_turn_and_validates_current_day", () => {
                var receipt = new Dictionary<string, object> { ["visitId"] = "paid", ["startedDay"] = 10d, ["paidGold"] = 120, ["participantHeroIds"] = new[] { "worker-a", "worker-b" } };
                var state = new Dictionary<string, object> { ["campaignId"] = "campaign", ["timelineId"] = "timeline", ["townId"] = "town", ["conversationSessionId"] = "venue",
                    ["status"] = "visiting", ["playerHeroStringId"] = "player", ["transcriptRevision"] = 3, ["receipt"] = receipt, ["transcript"] = new List<Dictionary<string, object>>() };
                var chat = new Dictionary<string, object> { ["conversationSessionId"] = "venue_visit", ["sceneTurnId"] = "original-beat", ["playerTurnId"] = "original-beat",
                    ["speakerHeroStringId"] = "worker-b", ["playerText"] = "Tell me about your travels." };
                string hash = TavernHouseHash(Json.Serialize(new[] { "Tell me about your travels.", "worker-b", "original-beat" }));
                DispatchTavernHouseDialogue(state, "original-beat_1", hash, chat, () => null, _ => null, () => { });
                state = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(state)); receipt = ReadDictionary(state, "receipt");
                string saved = Json.Serialize(ReadDictionary(state, "pendingDialogue"));
                var first = BuildTavernHouseConfirmationResponse(state, receipt, false); var retry = BuildTavernHouseConfirmationResponse(state, receipt, true);
                var metadata = ReadDictionary(first, "pendingTurn");
                Require(Json.Serialize(metadata) == Json.Serialize(ReadDictionary(retry, "pendingTurn")), "First and repeated confirmation returned different recovery identities.");
                Require(new HashSet<string>(metadata.Keys).SetEquals(new[] { "requestId", "playerTurnId", "sceneTurnId", "speakerHeroStringId", "playerText", "playerRecordedInTranscript" }), "Confirmation exposed internal or unrelated pending request data.");
                Require(ReadString(metadata, "requestId", "") == "original-beat_1" && ReadString(metadata, "playerTurnId", "") == "original-beat"
                    && ReadString(metadata, "sceneTurnId", "") == "original-beat" && ReadString(metadata, "speakerHeroStringId", "") == "worker-b"
                    && ReadString(metadata, "playerText", "") == "Tell me about your travels." && !ReadBool(metadata, "playerRecordedInTranscript", true), "Recovery changed the pending request rather than resuming it.");
                metadata["requestId"] = "caller-change";
                Require(Json.Serialize(ReadDictionary(state, "pendingDialogue")) == saved, "Editing response metadata mutated the durable request marker.");
                state["transcript"] = new List<Dictionary<string, object>> { new Dictionary<string, object> { ["role"] = "player", ["phase"] = "visit", ["heroId"] = "player", ["playerTurnId"] = "other-beat" } };
                Require(!ReadBool(ReadDictionary(BuildTavernHouseConfirmationResponse(state, receipt, true), "pendingTurn"), "playerRecordedInTranscript", true), "A different input ID suppressed recovery of the pending player line.");
                ReadDictionaryList(state, "transcript").Single()["playerTurnId"] = "original-beat";
                Require(ReadBool(ReadDictionary(BuildTavernHouseConfirmationResponse(state, receipt, true), "pendingTurn"), "playerRecordedInTranscript", false), "The exact recorded player turn was duplicated after reload.");
                foreach (string key in new[] { "campaignId", "timelineId", "townId", "conversationSessionId", "phaseSessionId", "speakerId", "sceneTurnId", "requestHash" })
                {
                    var other = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(state)); ReadDictionary(other, "pendingDialogue")[key] = "other";
                    Require(Rejects(() => BuildTavernHouseConfirmationResponse(other, ReadDictionary(other, "receipt"), true)), "A mismatched pending scope/identity was returned: " + key);
                }
                state["transcriptRevision"] = 4;
                Require(Rejects(() => BuildTavernHouseConfirmationResponse(state, receipt, true)), "A stale pending revision was returned as resumable.");
                Require(ValidateTavernHouseConfirmationDay(new Dictionary<string, object> { ["worldDay"] = 13d }, 10d) == 13d && ReadDouble(receipt, "startedDay", 0) == 10d, "Delayed confirmation reused or changed the original payment day.");
                foreach (double invalid in new[] { 9d, double.NaN, double.PositiveInfinity, -1d })
                    Require(Rejects(() => ValidateTavernHouseConfirmationDay(new Dictionary<string, object> { ["worldDay"] = invalid }, 10d)), "An invalid or invented native confirmation day passed.");
                Require(Rejects(() => ValidateTavernHouseConfirmationDay(new Dictionary<string, object>(), 10d)), "A missing current native day fell back to the payment day.");
            });
            Check("tavern_sightings_remain_player_visible_but_never_feed_later_prompts", () => {
                var state = TestDict("playerHeroStringId", "player", "player", TestDict("name", "Player"));
                var speaker = Hero("worker-b", "Mira");
                AppendTavernHouseTranscript(state, "visit", "regular", "regular_npc", speaker, "How is the harvest?",
                    TestDict("reply", "The crops are good."), false);
                AppendTavernHouseTranscript(state, "visit", "public_sighting", "sighting_one", speaker, "Where is Lena?",
                    TestDict("reply", "Last I heard, she was east of Marunath."), true);
                AppendTavernHouseTranscript(state, "visit", "private_sighting", "sighting_two", speaker, "*I whisper* Where is Ira?",
                    TestDict("reply", "I heard she was in Pen Cannoc.", "privateAudienceHeroStringId", "worker-b"), true);
                AppendTavernHouseTranscript(state, "negotiation", "greet", "greet_npc", speaker, "",
                    TestDict("reply", "Welcome."), false);
                var playerHistory = ReadDictionaryList(state, "transcript");
                Require(playerHistory.Count == 7 && playerHistory.Count(row => ReadString(row, "privateAudienceHeroStringId", "") == "worker-b") == 2,
                    "The player's stored exchange lost content or the whisper audience.");
                string visitPrompt = Json.Serialize(TavernHousePromptTranscript(state, "visit"));
                string scenePrompt = Json.Serialize(TavernHousePromptTranscript(state));
                Require(visitPrompt.Contains("The crops are good.") && !visitPrompt.Contains("Welcome.")
                    && scenePrompt.Contains("Welcome.") && !scenePrompt.Contains("Marunath") && !scenePrompt.Contains("Pen Cannoc")
                    && !scenePrompt.Contains("Where is Lena?") && !scenePrompt.Contains("Where is Ira?"),
                    "Tavern prompt history exposed a current sighting, hidden utterance, or unrelated phase.");
            });
            Check("restored_picked_sighting_recovers_without_id_or_second_dispatch", () => {
                var state = TestDict("campaignId", "campaign", "timelineId", "timeline", "townId", "town",
                    "conversationSessionId", "venue", "status", "visiting", "playerHeroStringId", "player",
                    "transcriptRevision", 4, "transcript", new List<Dictionary<string, object>>());
                const string text = "Have you seen Lena lately?", speaker = "worker-b", turn = "beat", request = "beat_worker_b";
                var chat = TestDict("conversationSessionId", "venue_visit", "sceneTurnId", turn,
                    "playerTurnId", turn, "speakerHeroStringId", speaker, "playerText", text, "pickedLocalSightingSubjectId", "lena");
                string sourceHash = TavernHouseHash(Json.Serialize(new[] { text, speaker, turn }));
                int dispatches = 0, recoveries = 0;
                var original = DispatchTavernHouseDialogue(state, request, "picked_hash", chat,
                    () => { dispatches++; return TestDict("ok", false); }, _ => null, () => { }, sourceHash);
                Require(!ReadBool(original, "ok", true) && dispatches == 1, "The original marker was not established.");
                var receipt = TestDict("participantHeroIds", new[] { speaker });
                var restored = ReadDictionary(BuildTavernHouseConfirmationResponse(state, receipt, true), "pendingTurn");
                Require(ReadString(restored, "playerText", "") == text && !restored.ContainsKey("pickedLocalSightingSubjectId")
                    && !restored.ContainsKey("sightingSourceHash"), "The resumed UI received internal picked sighting state.");
                chat.Remove("pickedLocalSightingSubjectId");
                var recovered = DispatchTavernHouseDialogue(state, request, sourceHash, chat,
                    () => { dispatches++; return null; }, _ => { recoveries++; return TestDict("ok", true, "reply", "The name is familiar."); }, () => { });
                Require(ReadBool(recovered, "ok", false) && dispatches == 1 && recoveries == 1,
                    "The restored exact contribution did not recover, or called the writer again.");
                chat["playerText"] = "Have you seen Ira lately?";
                var rejected = DispatchTavernHouseDialogue(state, request, sourceHash, chat,
                    () => { dispatches++; return null; }, _ => { recoveries++; return recovered; }, () => { });
                Require(ReadString(rejected, "code", "") == "pending_dialogue" && dispatches == 1 && recoveries == 1,
                    "Edited text was allowed to enter picked-identity recovery.");
            });
            Check("permanent_recruitment_requires_own_current_consent", () => {
                Require(TavernHouseHasPermanentRecruitmentConsent("I will join your clan as a companion for 100 denars."), "Clear paid permanent consent was rejected.");
                Require(TavernHouseHasPermanentRecruitmentConsent("I agree. I join your clan as your companion, freely."), "Clear free permanent consent was rejected.");
                foreach (string text in new[] {
                    "I will join you in the bedroom for 100 denars.", "I will join your clan if my sister agrees.",
                    "Perhaps I will join your clan as a companion.", "I would join your clan as a companion.",
                    "I will not join your clan as a companion.", "I join your clan. No, I changed my mind.",
                    "*I join your clan as a companion.*", "Mira will join your clan as a companion for 100 denars.",
                    "You said you would join my clan. I agree to spend time together." })
                    Require(!TavernHouseHasPermanentRecruitmentConsent(text), "Visit/conditional/refused/other-person consent passed: " + text);
            });
            Check("dialogue_membership_is_private_and_receipt_bound", () => {
                var state = new Dictionary<string, object> { ["status"] = "negotiating", ["madamId"] = "madam", ["roster"] = roster };
                Require(TavernHousePresentProfiles(state).Select(CampaignFileService.CharacterIdFrom).SequenceEqual(new[] { "madam" }), "Workers overheard the private negotiation.");
                state["status"] = "visiting"; state["receipt"] = new Dictionary<string, object> { ["participantHeroIds"] = new[] { "worker-b", "worker-a" } };
                Require(TavernHousePresentProfiles(state).Select(CampaignFileService.CharacterIdFrom).SequenceEqual(new[] { "worker-b", "worker-a" }), "A worker was omitted or the unselected madam was present.");
                state["status"] = "closed"; Require(Rejects(() => TavernHousePresentProfiles(state)), "A closed visit remained usable.");
            });
            Check("initial_madam_greeting_uses_server_owned_opening_and_replay", () => {
                var state = new Dictionary<string, object> { ["status"] = "negotiating", ["madamId"] = "madam", ["transcriptRevision"] = 0, ["transcript"] = new List<Dictionary<string, object>>() };
                var chat = new Dictionary<string, object> { ["speakerHeroStringId"] = "madam", ["playerText"] = "", ["sceneContext"] = "Private visit." };
                Require(ApplyTavernHouseOpening(state, chat) && ReadBool(chat, "approachOpening", false) && ReadString(chat, "turnType", "") == "npc_approach_opening" && ReadBool(chat, "suppressPlayerTranscript", false), "Initial greeting failed the existing NPC-opening input contract.");
                Require(ReadString(chat, "playerText", "") == "" && ReadDictionaryList(state, "transcript").Count == 0, "The greeting fabricated a player utterance.");
                chat["speakerHeroStringId"] = "worker-a"; Require(Rejects(() => ApplyTavernHouseOpening(state, chat)), "An unselected worker opened the negotiation.");
                chat["speakerHeroStringId"] = "madam";
                state["transcript"] = new List<Dictionary<string, object>> { new Dictionary<string, object> { ["phase"] = "negotiation", ["role"] = "npc", ["text"] = "Welcome." } };
                state["transcriptRevision"] = 1;
                Require(Rejects(() => ApplyTavernHouseOpening(state, chat)), "A completed greeting allowed another blank opening.");
                var cached = new Dictionary<string, object> { ["requestHash"] = "opening-hash", ["visiting"] = false, ["termsPending"] = false,
                    ["response"] = new Dictionary<string, object> { ["ok"] = true, ["reply"] = "Welcome.", ["transcriptRevision"] = 1 } };
                var replay = ReplayTavernHouseCompletedTurn(state, cached, "opening-hash", _ => { throw new InvalidOperationException("Opening was generated twice."); }, () => { });
                Require(ReadString(replay, "reply", "") == "Welcome." && ReadDictionaryList(state, "transcript").Count == 1, "Retry did not reuse the completed greeting.");
                chat["playerText"] = "Hello."; chat["approachOpening"] = true; chat["turnType"] = "npc_approach_opening"; chat["castleOpening"] = true;
                Require(!ApplyTavernHouseOpening(state, chat) && !ReadBool(chat, "approachOpening", true) && ReadString(chat, "turnType", "") == "player_reply" && !chat.ContainsKey("castleOpening"), "Caller flags promoted a later message to an opening.");
                state["status"] = "visiting"; state["transcript"] = new List<Dictionary<string, object>>(); chat["playerText"] = "";
                Require(Rejects(() => ApplyTavernHouseOpening(state, chat)), "A paid visit bypassed the initial-madam-only opening rule.");
            });
            Check("pending_terms_disk_failure_and_replay", () => {
                string fixture = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "reign_tavern_contract_" + Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(fixture);
                try
                {
                    string path = Path.Combine(fixture, "session.json");
                    var state = new Dictionary<string, object> { ["schema"] = "reign-tavern-house-session-v1", ["status"] = "negotiating", ["transcriptRevision"] = 1,
                        ["transcript"] = new List<Dictionary<string, object>> { new Dictionary<string, object> { ["role"] = "npc", ["text"] = "A completed reply." } } };
                    var response = new Dictionary<string, object> { ["ok"] = true, ["reply"] = "A completed reply.", ["transcriptRevision"] = 1 };
                    var pending = new Dictionary<string, object> { ["requestHash"] = "hash", ["termsPending"] = true, ["visiting"] = false, ["response"] = response };
                    state["responses"] = new List<Dictionary<string, object>> { pending }; SaveTavernHouseSession(path, state);
                    int extractions = 0;
                    Action<Dictionary<string, object>> extract = result => { extractions++; result["quote"] = new Dictionary<string, object> { ["agreementId"] = "same-offer" }; };
                    bool diskFailure = false;
                    try { ReplayTavernHouseCompletedTurn(state, pending, "hash", extract, () => { throw new IOException("Injected unavailable volume."); }); }
                    catch (IOException) { diskFailure = true; }
                    Require(diskFailure, "The injected write failure was swallowed.");
                    state = ReadTavernHouseSession(path); pending = ReadDictionaryList(state, "responses").Single();
                    Require(ReadBool(pending, "termsPending", false) && ReadDictionaryList(state, "transcript").Count == 1, "Disk failure destroyed the completed dialogue checkpoint.");
                    var retried = ReplayTavernHouseCompletedTurn(state, pending, "hash", extract, () => SaveTavernHouseSession(path, state));
                    ReplayTavernHouseCompletedTurn(state, pending, "hash", extract, () => SaveTavernHouseSession(path, state));
                    Require(extractions == 2 && ReadDictionaryList(state, "transcript").Count == 1 && ReadString(retried, "reply", "") == "A completed reply.", "Recovery repeated an NPC turn or extracted already-completed terms again.");
                    Require(ReadString(ReplayTavernHouseCompletedTurn(state, pending, "different", extract, () => { }), "code", "") == "receipt_conflict", "Reusing a turn ID with different input was accepted.");
                    state["transcriptRevision"] = 2;
                    var historical = ReplayTavernHouseCompletedTurn(state, pending, "hash", extract, () => { });
                    Require(!historical.ContainsKey("quote") && ReadBool(historical, "historicalReplay", false), "Historical replay revived a superseded offer.");
                    File.WriteAllText(path, "{damaged"); Require(Rejects(() => ReadTavernHouseSession(path)), "Corrupt saved state silently created an empty/new session.");
                }
                finally
                {
                    string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (!fixture.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(fixture).StartsWith("reign_tavern_contract_", StringComparison.Ordinal))
                        throw new InvalidDataException("Fixture cleanup escaped its exact temporary directory.");
                    Directory.Delete(fixture, true);
                }
            });
            Check("first_venue_checkpoint_failure_recovers_exact_exchange_without_provider_replay", () => {
                string fixture = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "reign_tavern_dispatch_" + Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(fixture);
                try
                {
                    string path = Path.Combine(fixture, "session.json");
                    var state = new Dictionary<string, object> { ["schema"] = "reign-tavern-house-session-v1", ["status"] = "negotiating", ["campaignId"] = "campaign",
                        ["timelineId"] = "timeline", ["conversationSessionId"] = "venue", ["transcriptRevision"] = 0, ["transcript"] = new List<Dictionary<string, object>>() };
                    var chat = new Dictionary<string, object> { ["campaignId"] = "campaign", ["timelineId"] = "timeline", ["conversationSessionId"] = "venue_negotiation",
                        ["sceneTurnId"] = "beat", ["speakerHeroStringId"] = "madam", ["playerText"] = "" };
                    SaveTavernHouseSession(path, state);
                    int providerCalls = 0;
                    Func<Dictionary<string, object>> provider = () => { providerCalls++; return new Dictionary<string, object> { ["ok"] = true, ["reply"] = "Welcome." }; };
                    try { DispatchTavernHouseDialogue(state, "request", "hash", chat, provider, _ => null, () => { throw new IOException("Marker volume unavailable."); }); }
                    catch (IOException) { }
                    Require(providerCalls == 0, "Dialogue dispatched before its durable marker was saved.");
                    state = ReadTavernHouseSession(path);
                    var response = DispatchTavernHouseDialogue(state, "request", "hash", chat, provider, _ => null, () => SaveTavernHouseSession(path, state));
                    Require(providerCalls == 1 && ReadString(response, "reply", "") == "Welcome.", "Initial provider dispatch failed.");
                    // The generic exchange is committed, but the first completed venue write fails.
                    var exchange = new Dictionary<string, object> { ["text"] = "Welcome.", ["payload_json"] = Json.Serialize(DialogueService.BuildConversationTurnStoragePayload(chat)) };
                    state.Remove("pendingDialogue");
                    try { Action failingCompletion = () => { throw new IOException("Completed venue checkpoint unavailable."); }; failingCompletion(); }
                    catch (IOException) { }
                    state = ReadTavernHouseSession(path);
                    response = DispatchTavernHouseDialogue(state, "request", "hash", chat, provider, pending => RecoverTavernHouseDialogueRow(state, pending, exchange), () => SaveTavernHouseSession(path, state));
                    Require(providerCalls == 1 && ReadString(response, "reply", "") == "Welcome." && ReadBool(response, "recoveredDialogue", false), "Recovery repeated the provider or changed the committed reply.");
                    Require(!DialogueService.IsDelimitedSpeechOnlyResponse(response), "A legacy venue exchange acquired a new disposition.");
                    exchange["accepted_output_contract"] = DialogueService.OllamaDelimitedSpeechContract;
                    var recoveredSpeech = DispatchTavernHouseDialogue(state, "request", "hash", chat, provider,
                        pending => RecoverTavernHouseDialogueRow(state, pending, exchange), () => SaveTavernHouseSession(path, state));
                    Require(providerCalls == 1 && DialogueService.IsDelimitedSpeechOnlyResponse(recoveredSpeech)
                        && ReadString(recoveredSpeech, "reply", "") == "Welcome.", "Venue recovery lost the speech-only receipt or repeated generation.");
                    exchange["accepted_output_contract"] = DialogueService.LocalSightingTranscriptContract;
                    exchange["event_id"] = "accepted_sighting";
                    exchange["local_sighting_acceptance"] = Json.Serialize(TestDict(
                        "result", "familiar", "sceneTurnId", "beat", "questionDigest", "digest", "receiptId", "accepted_sighting"));
                    var recoveredSighting = DispatchTavernHouseDialogue(state, "request", "hash", chat, provider,
                        pending => RecoverTavernHouseDialogueRow(state, pending, exchange), () => SaveTavernHouseSession(path, state));
                    Require(providerCalls == 1 && !TavernHouseDialogueAllowsTerms(recoveredSighting)
                        && ReadString(ReadDictionary(recoveredSighting, "localSightingAcceptance"), "receiptId", "") == "accepted_sighting",
                        "Venue recovery discarded the sighting disposition or attempted to renegotiate.");
                    Require(!TavernHouseDialogueAllowsTerms(TestDict("ok", true, "localSightingTranscriptOnly", true)),
                        "A live sighting can trigger venue terms.");
                    string privateSession = "venue_negotiation_whisper_madam_beat", privateTurn = "beat_whisper_madam";
                    var privateSource = CloneDictionary(chat);
                    privateSource["conversationSessionId"] = privateSession;
                    privateSource["sceneTurnId"] = privateTurn;
                    exchange["payload_json"] = Json.Serialize(DialogueService.BuildConversationTurnStoragePayload(privateSource));
                    var recoveredWhisper = RecoverTavernHouseDialogueRow(state, ReadDictionary(state, "pendingDialogue"), exchange,
                        privateSession, privateTurn);
                    Require(ReadString(recoveredWhisper, "privateAudienceHeroStringId", "") == "madam"
                        && !TavernHouseDialogueAllowsTerms(recoveredWhisper),
                        "A recovered whisper lost its exact audience or transcript-only disposition.");
                    Require(Rejects(() => RecoverTavernHouseDialogueRow(state, ReadDictionary(state, "pendingDialogue"), exchange)),
                        "A whisper was recoverable as a public response.");
                    exchange["payload_json"] = Json.Serialize(DialogueService.BuildConversationTurnStoragePayload(chat));
                    Require(ReadDictionaryList(state, "transcript").Count == 0, "Recovery fabricated a player turn before the completed response is checkpointed.");
                    var unknown = DispatchTavernHouseDialogue(state, "request", "hash", chat, provider, _ => null, () => SaveTavernHouseSession(path, state));
                    Require(providerCalls == 1 && ReadString(unknown, "code", "") == "uncertain_dialogue", "An uncertain provider outcome was repeated.");
                    Require(ReadString(DispatchTavernHouseDialogue(state, "request", "changed", chat, provider, _ => exchange, () => { }), "code", "") == "pending_dialogue", "Different request content reused an in-flight marker.");
                    foreach (string key in new[] { "campaignId", "timelineId", "conversationSessionId", "sceneTurnId", "speakerHeroStringId" })
                    {
                        var other = new Dictionary<string, object>(chat); other[key] = "other";
                        exchange["payload_json"] = Json.Serialize(DialogueService.BuildConversationTurnStoragePayload(other));
                        Require(Rejects(() => RecoverTavernHouseDialogueRow(state, ReadDictionary(state, "pendingDialogue"), exchange)), "Recovery accepted another exchange identity: " + key);
                    }
                }
                finally
                {
                    string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (!fixture.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(fixture).StartsWith("reign_tavern_dispatch_", StringComparison.Ordinal))
                        throw new InvalidDataException("Dispatch fixture cleanup escaped its exact temporary directory.");
                    Directory.Delete(fixture, true);
                }
            });
            Check("definite_dialogue_failure_retries_without_repaying_and_uncertainty_stays_pending", () => {
                var chat = new Dictionary<string, object> { ["conversationSessionId"] = "venue_visit", ["sceneTurnId"] = "beat", ["speakerHeroStringId"] = "worker-a", ["playerText"] = "Hello." };
                foreach (string stage in new[] { "llm", "character_construction" })
                {
                    var state = new Dictionary<string, object> { ["status"] = "visiting", ["transcriptRevision"] = 3,
                        ["receipt"] = new Dictionary<string, object> { ["visitId"] = "paid-visit", ["paidGold"] = 120 } };
                    string durable = ""; int calls = 0;
                    Action save = () => durable = Json.Serialize(state);
                    var failed = new Dictionary<string, object> { ["ok"] = false, ["stage"] = stage, ["llm"] = new Dictionary<string, object> { ["ok"] = false, ["error"] = "Provider unavailable." } };
                    var result = DispatchTavernHouseDialogue(state, "request", "hash", chat, () => { calls++; return failed; }, _ => null, save);
                    state = Json.Deserialize<Dictionary<string, object>>(durable);
                    Require(ReadBool(result, "retryable", false) && !state.ContainsKey("pendingDialogue") && ReadInt(ReadDictionary(state, "receipt"), "paidGold", 0) == 120, "A known pre-completion failure stranded or changed the paid visit: " + stage);
                    result = DispatchTavernHouseDialogue(state, "request", "hash", chat, () => { calls++; return new Dictionary<string, object> { ["ok"] = true, ["reply"] = "Welcome." }; }, _ => null, save);
                    Require(calls == 2 && ReadBool(result, "ok", false) && ReadString(ReadDictionary(state, "receipt"), "visitId", "") == "paid-visit", "The same paid visit could not retry a definite failed response.");
                }
                foreach (var ambiguous in new[] {
                    new Dictionary<string, object> { ["ok"] = false },
                    new Dictionary<string, object> { ["ok"] = false, ["stage"] = "llm" },
                    new Dictionary<string, object> { ["ok"] = false, ["stage"] = "llm", ["llm"] = new Dictionary<string, object> { ["ok"] = true } },
                    new Dictionary<string, object> { ["ok"] = false, ["stage"] = "character_construction", ["reply"] = "An existing reply." },
                    new Dictionary<string, object> { ["ok"] = false, ["stage"] = "character_construction", ["conversationExchange"] = new Dictionary<string, object> { ["sessionId"] = "saved" } } })
                    Require(!TavernHouseDefiniteDialogueFailure(ambiguous), "An unknown or completed outcome was classified as safe to repeat.");
                var uncertain = new Dictionary<string, object> { ["status"] = "visiting" }; string checkpoint = ""; int attempts = 0;
                Action persist = () => checkpoint = Json.Serialize(uncertain);
                try { DispatchTavernHouseDialogue(uncertain, "request", "hash", chat, () => { attempts++; throw new IOException("Unknown provider outcome."); }, _ => null, persist); }
                catch (IOException) { }
                uncertain = Json.Deserialize<Dictionary<string, object>>(checkpoint);
                var blocked = DispatchTavernHouseDialogue(uncertain, "request", "hash", chat, () => { attempts++; return null; }, _ => null, persist);
                Require(attempts == 1 && ReadString(blocked, "code", "") == "uncertain_dialogue", "A thrown or unknown outcome lost its durable marker and repeated the provider.");
            });
            Check("authored_native_foundation_enters_normal_narrative", () => {
                var hero = Hero("tavern-native", "Aelia Varro", 25);
                const string biography = "Aelia kept accounts before choosing work at the tavern house. Warm and observant, she remembers small kindnesses.";
                hero["nativeEncyclopediaText"] = biography;
                hero["traits"] = new Dictionary<string, object> { ["honor"] = -1, ["calculating"] = 1, ["mercy"] = 0, ["valor"] = 1, ["generosity"] = -1 };
                hero["skills"] = new Dictionary<string, object> { ["charm"] = 210, ["roguery"] = 205 };
                var traits = BuildTraitDocument(hero); var facts = NarrativeReadableFacts(hero);
                Require(ReadInt(ReadDictionary(traits, "visibleBannerlordTraits"), "honor", 0) == -1 && ReadInt(ReadDictionary(traits, "nativeSkills"), "charm", 0) == 210, "Authored native traits/skills were replaced.");
                Require(ReadString(facts, "nativeEncyclopediaText", "") == biography && ReadString(traits, "nativeDescriptionEvidence", "") == biography, "Authored biography/personality was lost before narrative construction.");
                Require(ReadDictionary(traits, "courtVirtues")?.ContainsKey("judgment") == true, "Normal derived Judgment is unavailable.");
            });
            Check("reference_membership_player_and_selected_only", () => {
                var state = new Dictionary<string, object> { ["player"] = Hero("player", "Player"), ["playerHeroStringId"] = "player", ["roster"] = roster,
                    ["receipt"] = new Dictionary<string, object> { ["participantHeroIds"] = new[] { "worker-b", "worker-a" } } };
                var refs = PortraitsService.TavernHouseSceneProfiles(state);
                Require(refs.Select(CampaignFileService.CharacterIdFrom).SequenceEqual(new[] { "player", "worker-b", "worker-a" }), "Reference identities/order leaked the unselected madam or omitted the player.");
                ReadDictionary(state, "receipt")["participantHeroIds"] = new[] { "worker-a", "missing" };
                Require(Rejects(() => PortraitsService.TavernHouseSceneProfiles(state)), "A missing reference identity was silently omitted.");
            });
            Check("native_tavern_full_outfit_selector_is_identity_bound", () => {
                var snapshot = new Dictionary<string, object> { ["schema"] = "reign-native-portrait-snapshot-v1", ["campaignId"] = "campaign", ["heroStringId"] = "worker-a", ["portraitSourceProfile"] = PortraitsService.ResidentOutfitRenderContract };
                var payload = new Dictionary<string, object> { ["campaignId"] = "campaign", ["heroStringId"] = "worker-a", ["nativeCharacterSnapshot"] = snapshot };
                Require(PortraitsService.PreserveResidentClothing(payload), "Explicit tavern source selector failed to preserve the worn outfit.");
                Require(!snapshot.ContainsKey("encounteredResident"), "The full-outfit selector requires fabricated resident metadata.");
                Require(PortraitsService.BuildResidentPortraitPrompt(payload).Contains("Retain exactly the clothes"), "Selected portrait prompt changes the native outfit.");
                snapshot["portraitSourceProfile"] = "unknown"; Require(!PortraitsService.PreserveResidentClothing(payload), "An unknown selector changed portrait behavior.");
                snapshot["portraitSourceProfile"] = PortraitsService.ResidentOutfitRenderContract; snapshot["heroStringId"] = "other";
                Require(!PortraitsService.PreserveResidentClothing(payload), "A different identity supplied the outfit selector.");
                snapshot["heroStringId"] = "worker-a"; snapshot["campaignId"] = "other";
                Require(!PortraitsService.PreserveResidentClothing(payload), "A different campaign supplied the outfit selector.");
                snapshot["campaignId"] = "campaign"; payload["promptPurpose"] = "tavern_house_scene";
                Require(!PortraitsService.PreserveResidentClothing(payload), "A scene request inherited single-character portrait framing.");
            });
            Check("tavern_portrait_uses_only_the_editable_wardrobe_prompt", () => {
                var tavern = new Dictionary<string, object> { ["schema"] = 1, ["heroStringId"] = "worker-a",
                    ["castId"] = "reign_tavern_town_EW2_01", ["madam"] = false };
                var snapshot = new Dictionary<string, object> { ["schema"] = "reign-native-portrait-snapshot-v1",
                    ["campaignId"] = "campaign", ["heroStringId"] = "worker-a", ["age"] = 25,
                    ["portraitSourceProfile"] = PortraitsService.ResidentOutfitRenderContract, ["tavernHouse"] = tavern };
                var payload = new Dictionary<string, object> { ["campaignId"] = "campaign", ["heroStringId"] = "worker-a",
                    ["nativeCharacterSnapshot"] = snapshot, ["promptPurpose"] = "portrait", ["gender"] = "male",
                    ["ageYears"] = 25, ["physicalConfidence"] = new Dictionary<string, object> { ["score"] = 10 } };
                Require(PortraitsService.IsTavernHousePortrait(payload) && PortraitsService.PreserveResidentClothing(payload)
                    && !PortraitsService.UsesAdultPortraitClothingEdit(payload), "A Tavern worker attempted a separate clothing pass.");
                string workerPrompt = PortraitsService.BuildPortraitPrompt(payload, "Unrelated wardrobe instruction");
                Require(workerPrompt.Contains("TAVERN HOUSE worker")
                    && !workerPrompt.Contains("[TAVERN ROLE]") && !workerPrompt.Contains("Retain exactly the clothes")
                    && !workerPrompt.Contains("Unrelated wardrobe instruction"),
                    "The Tavern wardrobe prompt was missing or combined with another clothing instruction.");
                tavern["madam"] = true;
                Require(PortraitsService.BuildPortraitPrompt(payload, "").Contains("TAVERN HOUSE madam"),
                    "The same prompt did not identify the madam.");
                snapshot["age"] = 17;
                Require(!PortraitsService.UsesAdultPortraitClothingEdit(payload), "A minor entered the Tavern clothing edit.");
                snapshot["age"] = 25; tavern["heroStringId"] = "other";
                Require(!PortraitsService.UsesAdultPortraitClothingEdit(payload), "An unrelated Tavern identity entered the clothing edit.");
                tavern["heroStringId"] = "worker-a"; payload["promptPurpose"] = "tavern_house_scene";
                Require(!PortraitsService.UsesAdultPortraitClothingEdit(payload), "A scene request entered the portrait clothing edit.");
            });
            Check("reference_sheet_preserves_every_cell", () => {
                byte[] Solid(byte r, byte g, byte b) { var pixels = new byte[8 * 16 * 4]; for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = r; pixels[i + 1] = g; pixels[i + 2] = b; pixels[i + 3] = 255; } return PngEncoder.EncodeRgba(pixels, 8, 16); }
                byte[] red = Solid(255, 0, 0), blue = Solid(0, 0, 255);
                byte[] rgba = PngReencode.DecodeToRgba(PortraitsService.TavernHouseReferenceSheet(new List<byte[]> { red, blue }), out int w, out int h);
                Require(w == 640 && h == 448, "Sheet geometry is incorrect.");
                Require(rgba[(224 * w + 160) * 4] == 255 && rgba[(224 * w + 480) * 4 + 2] == 255, "Reference source order changed or a cell was empty.");
                Require(Rejects(() => PortraitsService.TavernHouseReferenceSheet(new List<byte[]> { red })), "Sheet omitted the player's companion.");
                byte[] square = PortraitsService.NormalizeTavernHouseSquare(red); PngReencode.DecodeToRgba(square, out w, out h);
                Require(w == 1024 && h == 1024, "Scene did not fit the registered square aperture.");
            });
            Check("editable_prompt_pack_and_fixed_boundary", () => {
                var defaults = TavernHousePromptDefaults(); Require(defaults.Count == 5 && defaults.Values.All(x => !string.IsNullOrWhiteSpace(x)), "An editable prompt is missing.");
                Require(defaults["tavern_house_look_again_summary.txt"].Contains("complete attributed conversation"), "Summary default truncates or ignores full conversation.");
                Require(defaults["tavern_house_look_again_image.txt"].Contains("{summary}") && defaults["tavern_house_arrival_image.txt"].Contains("{participants}"), "Image prompt lost summary/identity placeholders.");
                Require(defaults["tavern_house_portrait_clothing.txt"].Contains("[TAVERN ROLE]"), "Tavern clothing prompt lost its role token.");
                var meta = PromptService.PromptMetadataByName()["tavern_house_portrait_clothing.txt"];
                Require(ReadBool(meta, "visible", false) && ReadString(meta, "category", "") == "image"
                    && ReadString(meta, "label", "") == "Tavern House: Portrait Clothing",
                    "Tavern clothing prompt is not visible in the WebUI image prompt library.");
                Require(PortraitsService.TavernHouseImageBoundary.Contains("Everyone remains clothed") && PortraitsService.TavernHouseImageBoundary.Contains("include the player visibly") && PortraitsService.TavernHouseImageBoundary.Contains("Never depict sexual acts"), "Runtime scene boundary or player identity is missing.");
            });
            Check("look_again_uses_configured_adult_event_profile_with_safe_scene_contract", () => {
                var state = new Dictionary<string, object> { ["campaignId"] = "campaign", ["timelineId"] = "timeline" };
                var settings = new Dictionary<string, object> { ["adultSceneryProvider"] = "OpenRouter", ["adultSceneryOpenRouterImageModel"] = "selected-adult-event-model",
                    ["sceneryProvider"] = "NanoGPT", ["sceneryNanoGptImageModel"] = "selected-normal-event-model" };
                foreach (string kind in new[] { "arrival", "look_again" })
                {
                    var request = PortraitsService.BuildTavernHouseImageRequest(state, kind, "scene-key", "A quiet clothed conversation.", new byte[] { 1, 2 });
                    var profile = PortraitsService.ResolveImageGenerationProfile(settings, ReadString(request, "promptPurpose", ""));
                    if (kind == "look_again") Require(profile.Name == "adultScenery" && profile.Provider == "OpenRouter" && profile.OpenRouterModel == "selected-adult-event-model", "Look Again bypassed the configured adult event provider or model.");
                    else Require(profile.Name == "scenery" && profile.Provider == "NanoGPT" && profile.NanoGptModel == "selected-normal-event-model", "Arrival bypassed the normal event provider or model.");
                    Require(ReadString(request, "prompt", "").EndsWith(PortraitsService.TavernHouseImageBoundary, StringComparison.Ordinal), "Changing image profiles removed the fixed non-explicit scene contract.");
                    Require(ReadString(request, "sceneInterface", "") == "tavern_house" && ReadString(request, "cacheKey", "") == "tavern_scene_scene-key" && ReadString(request, "outputSize", "") == "1024x1024", "Image routing lost the tavern interface, cache namespace, or scene aperture.");
                }
                Require(Rejects(() => PortraitsService.BuildTavernHouseImageRequest(state, "unknown", "key", "", new byte[] { 1 })), "An unknown scene kind silently chose a provider profile.");
            });
            Dictionary<string, object> BookingState() => TestDict("campaignId", "campaign", "timelineId", "timeline", "townId", "town",
                "conversationSessionId", "session", "playerHeroStringId", "player", "madamId", "madam", "status", "negotiating",
                "structuredActionProtocolVersion", Reign.Core.Contracts.Actions.ActionNegotiation.ProtocolVersion, "roster", roster);
            Reign.Core.Contracts.Actions.ActionAgreement Booking(Dictionary<string, object> state)
            {
                var scope = TavernVisitContext(state);
                var a = new Reign.Core.Contracts.Actions.ActionAgreement { Id = "exact-booking", PlayerId = "player", NpcId = "madam", ProposerId = "player",
                    ConversationId = "conversation", State = Reign.Core.Contracts.Actions.AgreementState.Offered };
                var c = new Reign.Core.Contracts.Actions.ActionClause { ActionId = Reign.Core.Contracts.Actions.TavernHouseVisitAction.Id, ActorId = "player", RecipientId = "madam" };
                Reign.Core.Contracts.Actions.TavernHouseVisitAction.Bind(c, scope); c.Arguments["participant1"] = "worker-a"; c.Arguments["price1"] = "120"; c.Arguments["totalGold"] = "120";
                a.Clauses.Add(c); a.PlayerAcceptedHash = a.TermsHash(); return a;
            }
            Dictionary<string, object> BookingChat(Reign.Core.Contracts.Actions.ActionAgreement a) => Json.Deserialize<Dictionary<string, object>>(Json.Serialize(TestDict(
                "structuredActionProtocolVersion", Reign.Core.Contracts.Actions.ActionNegotiation.ProtocolVersion, "playerHeroStringId", "player", "speakerHeroStringId", "madam",
                "worldDay", 1, "structuredActionContext", TestDict("playerId", "player", "npcId", "madam", "conversationId", "conversation", "proposal", a))));
            Dictionary<string, object> BookingDecision(Reign.Core.Contracts.Actions.ActionAgreement a, string kind) => Json.Deserialize<Dictionary<string, object>>(Json.Serialize(TestDict(
                "reply", "We agree to those exact terms; payment will be confirmed by the house.", "structuredActionDecision", new Reign.Core.Contracts.Actions.ActionDecision {
                    Kind = kind, ProposalId = kind == "none" ? "" : a.Id, Revision = kind == "none" ? 0 : a.Revision, TermsHash = kind == "none" ? "" : a.TermsHash() })));
            Check("visit_action_catalog_and_schema_hidden_outside_tavern", () => {
                using var scope = new TavernActionScopeLease(null);
                Require(!DialogueService.StructuredActionFixedPrompt().Contains(Reign.Core.Contracts.Actions.TavernHouseVisitAction.Id) && TavernVisitActionPrompt() == "", "Tavern action leaked into global prompt.");
                var templates = CodexConversationSchemas.TemplateNames(CodexConversationContractKind.Group).ToDictionary(name => name, name => "built-in fixture " + name);
                var protocol = TestDict("structuredActionProtocolVersion", Reign.Core.Contracts.Actions.ActionNegotiation.ProtocolVersion);
                var generic = CodexConversationSchemas.Select(CodexConversationContractKind.Group, templates, templates, protocol);
                Require(generic.BuiltInContract && Json.Serialize(generic.Schema).Contains("give.gold"), "The fixture did not enable the built-in structured action schema.");
                Require(!Json.Serialize(generic.Schema).Contains(Reign.Core.Contracts.Actions.TavernHouseVisitAction.Id), "Global schema contains tavern action.");
                using var active = new TavernActionScopeLease(TavernVisitContext(BookingState()));
                Require(TavernVisitActionPrompt().Contains(Reign.Core.Contracts.Actions.TavernHouseVisitAction.Id), "Dedicated prompt omitted action.");
                Require(Json.Serialize(CodexConversationSchemas.Select(CodexConversationContractKind.Group, templates, templates, protocol).Schema).Contains(Reign.Core.Contracts.Actions.TavernHouseVisitAction.Id), "Dedicated schema omitted action.");
            });
            Check("visit_action_forged_generic_and_visiting_contexts_rejected", () => {
                using var scope = new TavernActionScopeLease(null);
                foreach (string scene in new[] { "individual", "party_chat", "castle", "correspondence", "tavern_house" })
                {
                    var a = Booking(BookingState()); var chat = BookingChat(a); chat["sceneInterface"] = scene;
                    DialogueService.CaptureStructuredActionDecision(chat, BookingDecision(a, "accept"));
                    Require(!ReadBool(ReadDictionary(chat, "validatedStructuredActionDecision"), "valid", true), "Caller sceneInterface forged tavern scope: " + scene);
                }
            });
            Check("developer_visit_prepares_only_exact_terms_and_leaves_no_dialogue_or_consent", () => {
                var state = BookingState();
                var agreement = Booking(state);
                Require(Rejects(() => PrepareTavernDeveloperAgreement(state, agreement)),
                    "An ordinary proposal entered the developer preparation.");
                agreement.Origin = Reign.Core.Contracts.Actions.ActionOrigin.Developer;
                agreement.State = Reign.Core.Contracts.Actions.AgreementState.Accepted;
                agreement.PlayerAcceptedHash = "";
                agreement.ConversationId = "";
                var prepared = PrepareTavernDeveloperAgreement(state, agreement);
                Require(ReadBool(prepared, "developer", false) && !agreement.HasBothConsents
                    && ReadString(prepared, "termsHash", "") == agreement.TermsHash(),
                    "Preparation must bind the operator's exact terms without NPC consent.");
                Require(ReferenceEquals(prepared, PrepareTavernDeveloperAgreement(state, agreement))
                    && ReadDictionaryList(state, "preparedVisits").Count == 1
                    && !state.ContainsKey("transcript") && !state.ContainsKey("receipt"),
                    "Preparing the same visit twice produced another booking, payment or conversation.");
                var receipt = TestDict("agreementId", agreement.Id, "actionTermsHash", agreement.TermsHash(),
                    "preparationId", ReadString(prepared, "preparationId", ""), "payeeHeroId", "madam", "paymentState", "paid");
                var quote = ValidateTavernPreparedReceipt(state, receipt, out bool developer);
                Require(developer && ReadInt(quote, "totalGold", -1) == 120,
                    "Confirmation did not derive Dev Mode from the bound preparation.");
                string brief = TavernHouseVisitDialogueBrief(TestDict("developer", true, "agreementId", agreement.Id));
                Require(!brief.Contains(agreement.Id) && !brief.Contains("Native payment") && !brief.Contains("developer"),
                    "A subsequent private conversation exposed a developer booking.");
                agreement.Clauses[0].Arguments["price1"] = "99";
                agreement.Clauses[0].Arguments["totalGold"] = "99";
                Require(Rejects(() => PrepareTavernDeveloperAgreement(state, agreement)),
                    "Changed terms reused the original preparation.");
            });
            Check("visit_action_typed_accept_prepares_exact_receipt_without_payment", () => {
                var state = BookingState(); var a = Booking(state); var chat = BookingChat(a);
                using var scope = new TavernActionScopeLease(TavernVisitContext(state));
                DialogueService.CaptureStructuredActionDecision(chat, BookingDecision(a, "accept"));
                var response = TestDict("ok", true, "structuredActionDecision", ReadDictionary(chat, "validatedStructuredActionDecision"));
                PrepareTavernVisitAction(state, chat, response);
                var prepared = ReadDictionary(response, "preparedVisit");
                Require(ReadString(prepared, "termsHash", "") == a.TermsHash() && ReadInt(ReadDictionary(prepared, "quote"), "totalGold", -1) == 120, "Typed accepted terms were not prepared.");
                PrepareTavernVisitAction(state, chat, response);
                Require(ReadDictionaryList(state, "preparedVisits").Count == 1 && !state.ContainsKey("receipt"), "Preparation repeated a payment or created duplicate operations.");
                var receipt = TestDict("agreementId", a.Id, "actionTermsHash", a.TermsHash(), "preparationId", ReadString(prepared, "preparationId", ""), "payeeHeroId", "madam", "paymentState", "paid");
                Require(ReadInt(ValidateTavernPreparedReceipt(state, receipt), "totalGold", -1) == 120, "Exact native receipt cannot confirm prepared quote.");
                foreach (string key in new[] { "agreementId", "actionTermsHash", "preparationId", "payeeHeroId", "paymentState" })
                {
                    var forged = new Dictionary<string, object>(receipt); forged[key] = "changed"; bool blocked = false;
                    try { ValidateTavernPreparedReceipt(state, forged); } catch (InvalidOperationException) { blocked = true; }
                    Require(blocked, "Changed receipt binding passed: " + key);
                }
            });
            Check("visit_action_speech_rejection_provider_failure_and_stale_roster_never_prepare", () => {
                var state = BookingState(); var a = Booking(state); var chat = BookingChat(a);
                using var scope = new TavernActionScopeLease(TavernVisitContext(state));
                foreach (var response in new[] { TestDict("reply", "Paid and agreed."), TestDict("ok", false), TestDict("structuredActionDecision", TestDict("valid", false)) })
                    PrepareTavernVisitAction(state, chat, response);
                DialogueService.CaptureStructuredActionDecision(chat, BookingDecision(a, "reject"));
                PrepareTavernVisitAction(state, chat, TestDict("structuredActionDecision", ReadDictionary(chat, "validatedStructuredActionDecision")));
                Require(ReadDictionaryList(state, "preparedVisits").Count == 0, "Speech or failed/rejected output prepared a visit.");
                var changed = BookingState(); changed["roster"] = roster.Concat(new[] { Hero("new-worker", "New Worker") }).ToList();
                using var updated = new TavernActionScopeLease(TavernVisitContext(changed));
                DialogueService.CaptureStructuredActionDecision(chat, BookingDecision(a, "accept"));
                Require(!ReadBool(ReadDictionary(chat, "validatedStructuredActionDecision"), "valid", true), "Old roster was accepted.");
            });
            Check("visit_action_npc_offer_requires_saved_fingerprint_and_both_consents", () => {
                var state = BookingState(); var a = Booking(state); a.ProposerId = "madam"; a.PlayerAcceptedHash = "";
                a.NpcAcceptedHash = a.TermsHash(); a.PlayerAcceptedHash = a.TermsHash();
                var chat = BookingChat(a); using var scope = new TavernActionScopeLease(TavernVisitContext(state));
                DialogueService.CaptureStructuredActionDecision(chat, BookingDecision(a, "none"));
                var response = TestDict("structuredActionDecision", ReadDictionary(chat, "validatedStructuredActionDecision"));
                PrepareTavernVisitAction(state, chat, response); Require(!response.ContainsKey("preparedVisit"), "An unrecorded NPC offer was accepted.");
                state["structuredVisitOffer"] = Reign.Core.Contracts.Actions.TavernHouseVisitAction.Fingerprint(a);
                PrepareTavernVisitAction(state, chat, response); Require(response.ContainsKey("preparedVisit"), "A recorded, mutually signed NPC offer could not prepare.");
            });
            Check("visit_action_consumes_offer_once_and_blocks_legacy_bypass", () => {
                var state = BookingState(); var a = Booking(state); var chat = BookingChat(a);
                using var scope = new TavernActionScopeLease(TavernVisitContext(state));
                DialogueService.CaptureStructuredActionDecision(chat, BookingDecision(a, "accept"));
                PrepareTavernVisitAction(state, chat, TestDict("structuredActionDecision", ReadDictionary(chat, "validatedStructuredActionDecision")));
                Require(ReadDictionaryList(state, "preparedVisits").Count == 1 && !state.ContainsKey("structuredVisitOffer"), "Offer not consumed once.");
                var second = Booking(state); second.Id = "second-booking"; second.PlayerAcceptedHash = second.TermsHash();
                var secondChat = BookingChat(second); DialogueService.CaptureStructuredActionDecision(secondChat, BookingDecision(second, "accept"));
                var response = TestDict("structuredActionDecision", ReadDictionary(secondChat, "validatedStructuredActionDecision"));
                PrepareTavernVisitAction(state, secondChat, response);
                Require(response.ContainsKey("preparedVisitError") && !response.ContainsKey("preparedVisit") && ReadDictionaryList(state, "preparedVisits").Count == 1, "A second identity reused one session's payment preparation.");
                bool blocked = false; try { ValidateTavernPreparedReceipt(state, TestDict("agreementId", a.Id)); } catch (InvalidOperationException) { blocked = true; }
                Require(blocked, "Omitting the action hash bypassed a structured preparation.");
                var upgraded = BookingState(); upgraded["visitActionProtocolVersion"] = 1; blocked = false;
                try { ValidateTavernPreparedReceipt(upgraded, TestDict()); } catch (InvalidOperationException) { blocked = true; }
                Require(blocked && ValidateTavernPreparedReceipt(BookingState(), TestDict()) == null, "Legacy paid recovery boundary changed.");
            });
            Check("visit_action_npc_proposal_stores_canonical_offer_without_transient_ids", () => {
                var state = BookingState(); var a = Booking(state); var chat = BookingChat(a);
                ReadDictionary(chat, "structuredActionContext").Remove("proposal");
                var clause = a.Clauses.Single();
                var proposal = new Reign.Core.Contracts.Actions.ActionDecision { Kind = "propose", Clauses = new List<Reign.Core.Contracts.Actions.ActionProposedTerm> {
                    new Reign.Core.Contracts.Actions.ActionProposedTerm { ActionId = clause.ActionId, ActorId = clause.ActorId, RecipientId = clause.RecipientId,
                        Arguments = clause.Arguments.Select(kv => new Reign.Core.Contracts.Actions.ActionArgument { Key = kv.Key, Value = kv.Value }).ToList() } } };
                var parsed = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(TestDict("reply", "Worker A for 120 denars.", "structuredActionDecision", proposal)));
                using var scope = new TavernActionScopeLease(TavernVisitContext(state)); DialogueService.CaptureStructuredActionDecision(chat, parsed);
                var response = TestDict("structuredActionDecision", ReadDictionary(chat, "validatedStructuredActionDecision"));
                PrepareTavernVisitAction(state, chat, response);
                Require(ReadString(state, "structuredVisitOffer", "") == Reign.Core.Contracts.Actions.TavernHouseVisitAction.Fingerprint(a)
                    && !response.ContainsKey("preparedVisit"), "NPC offer was not bound independently of local IDs or granted player consent.");
            });
            Check("visit_action_historical_reply_cannot_activate_old_payment", () => {
                var state = TestDict("transcriptRevision", 2, "status", "negotiating");
                var previous = TestDict("requestHash", "hash", "response", TestDict("transcriptRevision", 1, "preparedVisit", TestDict("agreementId", "old"),
                    "structuredActionDecision", TestDict("valid", true)), "visiting", false);
                var replay = ReplayTavernHouseCompletedTurn(state, previous, "hash", _ => { }, () => { });
                Require(ReadBool(replay, "historicalReplay", false) && !replay.ContainsKey("preparedVisit") && !replay.ContainsKey("structuredActionDecision"), "Historical response retained executable metadata.");
            });

            results.AddRange(RunTavernHouseRosterTests());
            results.AddRange(PortraitsService.RunPreparedTavernPortraitSourceTests());
            return results;
        }
    }
}
