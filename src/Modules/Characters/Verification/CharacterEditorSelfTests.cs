using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ReignServer
{
    internal static partial class CharactersService
    {
        internal static List<Dictionary<string, object>> RunCharacterEditorHistoryProjectionSelfTests()
        {
            var checks = new List<Dictionary<string, object>>();
            void Check(string id, bool passed, string summary) => checks.Add(new Dictionary<string, object>
                { ["id"] = "character_editor_" + id, ["suite"] = "character_editor", ["passed"] = passed, ["summary"] = summary });
#if !REIGN_EXCLUDE_VERIFICATION
            VerifyEditorSummaryTextCompareAndSwap(Check);
#endif
            string campaign = "ce_history_" + Guid.NewGuid().ToString("N");
            const string hero = "editor_a", other = "editor_b", listener = "listener", player = "player";
            const long sameSecond = 120;
            try
            {
                string sharedPlayerTurn = "";
                Dictionary<string, object> Seed(string eventId, string speaker, string timeline, bool shared)
                {
                    var audience = shared ? new List<string> { speaker, player, listener } : new List<string> { speaker, player };
                    var context = new Dictionary<string, object>
                    {
                        ["sceneTurnId"] = "beat_" + eventId, ["timelineId"] = timeline,
                        ["worldDay"] = 5d, ["participants"] = audience
                    };
                    // The ordinary writer starts a canonical session when no session ID is supplied.
                    if (shared) context["conversationSessionId"] = "session_" + eventId;
                    string text = "Meet beside the orchard.";
                    var exchange = shared
                        ? DialogueService.StorePartyConversationExchange(campaign, context, speaker, player, "Player", speaker, "Where?", text, eventId, sameSecond)
                        : DialogueService.StoreConversationExchange(campaign, context, speaker, player, "Player", speaker, "Where?", text, eventId, sameSecond);
                    var turnIds = ReadStringList(exchange, "turnIds");
                    if (eventId == "source_shared") sharedPlayerTurn = turnIds[0];
                    DialogueService.StoreTurnMemoryLayers(campaign, eventId, shared ? "party_chat_turn" : "dialogue_turn", speaker, player,
                        "town", "Where?", text, new List<Dictionary<string, object>> { new Dictionary<string, object>
                            { ["memoryId"] = "result_" + eventId, ["text"] = text, ["evidenceQuote"] = text } },
                        null, null, null, null, "conversation", sameSecond, audience, continuityPayload: context);
                    return new Dictionary<string, object>
                    {
                        ["id"] = "row_" + eventId, ["sourceTurnId"] = turnIds[1],
                        ["sessionId"] = ReadString(exchange, "sessionId", ""), ["exchangeId"] = ReadString(exchange, "exchangeId", ""),
                        ["eventId"] = "displayed_event_" + eventId,
                        ["role"] = "npc", ["speakerHeroStringId"] = speaker, ["ts"] = sameSecond, ["text"] = text
                    };
                }

                var shared = Seed("source_shared", hero, "main", true);
                var sharedPlayer = new Dictionary<string, object>(shared)
                {
                    ["id"] = "row_shared_player", ["role"] = "player", ["speakerHeroStringId"] = player,
                    ["sourceTurnId"] = sharedPlayerTurn, ["text"] = "Where?"
                };
                var separateHero = Seed("source_other_hero", other, "main", false);
                var otherEvent = Seed("source_same_hero", hero, "main", false);
                var olderExact = Seed("source_older_exact", hero, "main", false);
                olderExact.Remove("sourceTurnId");
                var wrongBranch = Seed("source_other_branch", hero, "older_branch", false);
                var publicLine = Seed("source_public_with_whisper", hero, "main", true);
                var legacy = new Dictionary<string, object>
                    { ["id"] = "legacy_row", ["ts"] = sameSecond, ["eventId"] = "source_shared", ["role"] = "npc", ["text"] = "Legacy line." };

                string aEvents = CampaignFileService.CharacterFile(campaign, hero, "history", "events.jsonl");
                string aDialogue = CampaignFileService.CharacterFile(campaign, hero, "history", "dialogue.jsonl");
                string bHistory = CampaignFileService.CharacterFile(campaign, other, "history", "dialogue.jsonl");
                string malformed = "{ignored legacy bytes}  \r\n";
                string spacedOther = "  " + Json.Serialize(otherEvent) + "  \r\n";
                string spacedLegacy = "  " + Json.Serialize(legacy) + "    \n";
                Directory.CreateDirectory(Path.GetDirectoryName(aEvents));
                Directory.CreateDirectory(Path.GetDirectoryName(bHistory));
                File.WriteAllText(aEvents, Json.Serialize(sharedPlayer) + "\n" + Json.Serialize(shared)
                    + "\n" + malformed + spacedOther + spacedLegacy + Json.Serialize(separateHero));
                string guardedDialogue = Json.Serialize(wrongBranch) + "\r\n  " + Json.Serialize(publicLine);
                File.WriteAllText(aDialogue, Json.Serialize(olderExact) + "\r\n" + guardedDialogue);
                File.WriteAllText(bHistory, "  " + Json.Serialize(separateHero) + "\r\n", new UTF8Encoding(true));
                byte[] bOriginal = File.ReadAllBytes(bHistory);

                var whisper = new Dictionary<string, object>
                {
                    ["campaignId"] = campaign, ["sessionId"] = "private_whisper_session", ["npcId"] = hero,
                    ["playerId"] = player, ["channel"] = "private_whisper", ["timelineId"] = "main", ["ts"] = sameSecond
                };
                string whisperSession = ReadString(DialogueService.ConversationStartApi(whisper), "sessionId", "");
                if (whisperSession != "private_whisper_session")
                    throw new InvalidOperationException("The private-whisper fixture did not start its exact session.");
                using var c = ReignDatabase.OpenCampaignConnection(campaign);
                DialogueService.InsertConversationTurn(c, "private_whisper_npc", whisperSession, "source_public_with_whisper", 0,
                    "private_whisper_exchange", "npc", hero, hero, "Only you should hear this.", "private_whisper",
                    5d, sameSecond, "town", new List<string> { hero, player }, whisper);
                CharactersStore.UpdateDynamic(c, "conversation_turns", "status='superseded'", "turn_id",
                    new Dictionary<string, object> { ["id"] = "private_whisper_npc" });
                var canonical = new Dictionary<string, object> { ["id"] = "source_shared" };
                var turnKey = new Dictionary<string, object> { ["id"] = ReadString(shared, "sourceTurnId", "") };
                string Originals() => CanonicalJson(new object[]
                {
                    CharactersStore.SelectDynamic(c, "events", "event_id", canonical).Single(),
                    CharactersStore.SelectDynamic(c, "conversation_turns", "turn_id", turnKey).Single()
                });
                string originals = Originals();
                List<Dictionary<string, object>> Memories(string id) => CharactersStore.SelectEditorHistoryMemories(c,
                    new Dictionary<string, object> { ["event"] = id });
                string OtherMemories() => CanonicalJson(new[] { "source_other_hero", "source_same_hero", "source_other_branch", "source_public_with_whisper" }
                    .Select(id => Memories(id).OrderBy(row => ReadString(row, "memory_id", "")).ToList()));
                string unrelated = OtherMemories();
                bool IsSharedPlayerProjection(Dictionary<string, object> row) =>
                    ReadString(row, "source", "") == EditorHistoryProjectionSource
                    && ReadString(TryParseJsonObject(ReadString(row, "payload_json", "")), "sourceTurnId", "") == sharedPlayerTurn;

                var sameSource = Memories("source_shared").Single(row =>
                    ReadString(TryParseJsonObject(ReadString(row, "payload_json", "{}")), "observerScope", "") == "observable_source_spans");
                Check("shared_source_fixture", DialogueService.TextListFromJson(ReadString(sameSource, "known_by_json", "[]")).Contains(listener),
                    "The production conversation writer deliberately shares its exact observer projection.");

                Dictionary<string, object> HistoryEdit(Dictionary<string, object> load, string group, string id, string text = null)
                {
                    var basis = ReadDictionary(ReadDictionary(load, "historyEditBasis"), group);
                    return new Dictionary<string, object>
                    {
                        ["group"] = group, ["id"] = id, ["basis"] = ReadString(basis, id, ""),
                        [text == null ? "delete" : "text"] = text == null ? (object)true : text
                    };
                }

                var loaded = CharacterEditorLoadApi(new Dictionary<string, object> { ["campaignId"] = campaign, ["heroStringId"] = hero });
                var history = ReadDictionary(loaded, "history");
                var edits = ReadDictionaryList(history, "dialogue").Select(row => HistoryEdit(loaded, "dialogue", EditorHistoryRowId(row), "Meet beside the vineyard."))
                    .Concat(ReadDictionaryList(history, "events").Where(row =>
                        EditorHistoryRowId(row) != "row_source_same_hero" && EditorHistoryRowId(row) != "row_shared_player")
                        .Select(row => HistoryEdit(loaded, "events", EditorHistoryRowId(row), "Meet beside the vineyard."))).ToList();
                var request = new Dictionary<string, object>
                {
                    ["campaignId"] = campaign, ["heroStringId"] = hero, ["section"] = "history",
                    ["revisionToken"] = ReadString(loaded, "revisionToken", ""), ["historyEdits"] = edits, ["records"] = ReadDictionary(loaded, "records")
                };
                var saved = CharacterEditorSaveApi(request);
                var issues = ReadDictionaryList(saved, "historyProjectionIssues");
                var memory = Memories("source_shared");
                Check("history_exact_shared_rebuild", ReadBool(saved, "ok", false)
                    && memory.Any(row => ReadString(row, "memory_id", "") == ReadString(sameSource, "memory_id", "")
                        && ReadString(row, "status", "") == "superseded")
                    && memory.Any(row => ReadString(row, "memory_id", "") == "result_source_shared" && ReadString(row, "status", "") == "superseded")
                    && memory.Any(row => ReadString(row, "owner_id", "") == listener && ReadString(row, "source", "") == EditorHistoryProjectionSource
                        && ReadString(row, "status", "") == "active" && ReadString(row, "summary", "").Contains("vineyard"))
                    && !memory.Any(row => ReadString(row, "owner_id", "") == other && ReadString(row, "source", "") == EditorHistoryProjectionSource),
                    "Only proven observers of the shared accepted source get corrected memory.");
                Check("history_shared_other_side_retained",
                    memory.Count(row => IsSharedPlayerProjection(row) && ReadString(row, "status", "") == "active"
                        && ReadString(row, "owner_id", "") == listener && ReadString(row, "summary", "").Contains("Where?")) == 1,
                    "Editing the NPC line carries the unchanged player line to the existing listener exactly once.");
                Check("history_unrelated_same_second", OtherMemories() == unrelated && Originals() == originals
                    && File.ReadAllBytes(bHistory).SequenceEqual(bOriginal)
                    && File.ReadAllText(aEvents).EndsWith(malformed + spacedOther + spacedLegacy + Json.Serialize(separateHero), StringComparison.Ordinal),
                    "Same-second memories, canonical event and turn originals, other-hero files and opaque or unmatched JSONL bytes are preserved.");
                var issueIds = issues.Select(row => ReadString(row, "rowId", "")).ToHashSet(StringComparer.Ordinal);
                Check("history_legacy_and_timeline_diagnostics",
                    issueIds.SetEquals(new[] { "legacy_row", "row_source_other_hero", "row_source_other_branch", "row_source_public_with_whisper" })
                    && File.ReadAllText(aDialogue).EndsWith(guardedDialogue, StringComparison.Ordinal),
                    "Legacy event IDs, wrong owners or branches, and public/private ambiguity are reported and preserved. Skipped rows "
                    + string.Join(", ", issueIds.OrderBy(id => id, StringComparer.Ordinal)) + ".");
                Check("history_legacy_exact_exchange",
                    Memories("source_older_exact").Any(row => ReadString(row, "source", "") == EditorHistoryProjectionSource
                        && ReadString(row, "summary", "").Contains("vineyard")),
                    "An older ordinary history row resolves through its exact persisted session, exchange and role.");

                var current = CharacterEditorLoadApi(new Dictionary<string, object> { ["campaignId"] = campaign, ["heroStringId"] = hero });
                request["historyEdits"] = new List<Dictionary<string, object>>
                {
                    HistoryEdit(current, "events", "row_source_shared"),
                    HistoryEdit(current, "events", "row_shared_player", "Which grove?")
                };
                request["records"] = ReadDictionary(current, "records");
                request["revisionToken"] = ReadString(current, "revisionToken", "");
                var deleted = CharacterEditorSaveApi(request);
                var afterDelete = Memories("source_shared").Where(row => ReadString(row, "status", "") == "active").ToList();
                Check("history_exact_delete", ReadBool(deleted, "ok", false) && ReadDictionaryList(deleted, "historyProjectionIssues").Count == 0
                    && afterDelete.Any(row => ReadString(row, "owner_id", "") == listener)
                    && afterDelete.All(row => IsSharedPlayerProjection(row) && ReadString(row, "summary", "").Contains("Which grove?"))
                    && OtherMemories() == unrelated && Originals() == originals,
                    "Deleting the NPC line retains the separately edited player line and the canonical originals.");

                var rollback = CharacterEditorRollbackApi(new Dictionary<string, object>
                    { ["campaignId"] = campaign, ["heroStringId"] = hero, ["revisionId"] = ReadString(deleted, "revisionId", "") });
                var listenerAfterRollback = Memories("source_shared").Where(row =>
                    ReadString(row, "status", "") == "active" && ReadString(row, "owner_id", "") == listener).ToList();
                Check("history_exact_rollback", ReadBool(rollback, "ok", false) && ReadDictionaryList(rollback, "historyProjectionIssues").Count == 0
                    && listenerAfterRollback.Count == 2 && listenerAfterRollback.Any(row => ReadString(row, "summary", "").Contains("vineyard"))
                    && listenerAfterRollback.Any(row => IsSharedPlayerProjection(row) && ReadString(row, "summary", "").Contains("Where?"))
                    && OtherMemories() == unrelated && Originals() == originals,
                    "Rollback restores both exact lines once for the original observer and preserves unrelated history.");
                var redo = CharacterEditorRollbackApi(new Dictionary<string, object>
                    { ["campaignId"] = campaign, ["heroStringId"] = hero, ["revisionId"] = ReadString(rollback, "revisionId", "") });
                Check("history_exact_redo", ReadBool(redo, "ok", false) && ReadDictionaryList(redo, "historyProjectionIssues").Count == 0
                    && Memories("source_shared").Any(row => IsSharedPlayerProjection(row) && ReadString(row, "status", "") == "active"
                        && ReadString(row, "summary", "").Contains("Which grove?"))
                    && !ReadDictionaryList(ReadEditorHistory(Path.GetDirectoryName(aEvents)), "events").Any(row => EditorHistoryRowId(row) == "row_source_shared"),
                    "Undoing a rollback reapplies exactly the history changes it made.");

                string decisions = CampaignFileService.CharacterFile(campaign, hero, "history", "decisions.jsonl");
                void AddDecision(string id, string text) => CampaignFileService.AppendJsonLineToPath(decisions,
                    new Dictionary<string, object> { ["id"] = id, ["text"] = text });
                AddDecision("edit_target", "old edit");
                AddDecision("delete_target", "old deletion");
                AddDecision("removed_target", "old removal");
                string profilePath = CampaignFileService.CharacterFile(campaign, hero, "profile.json");
                CampaignFileService.WriteJsonObject(profilePath, new Dictionary<string, object> { ["heroStringId"] = hero, ["name"] = "Editor Fixture" });
                var profileLoad = CharacterEditorLoadApi(new Dictionary<string, object> { ["campaignId"] = campaign, ["heroStringId"] = hero });
                AddDecision("late", "new dialogue decision");
                byte[] beforeProfileSave = File.ReadAllBytes(decisions);
                var newProfile = new Dictionary<string, object> { ["description"] = "Fixture profile change" };
                var profileSaved = CharacterEditorSaveApi(new Dictionary<string, object>
                {
                    ["campaignId"] = campaign, ["heroStringId"] = hero, ["section"] = "profile",
                    ["revisionToken"] = ReadString(profileLoad, "revisionToken", ""),
                    ["profileEdit"] = new Dictionary<string, object> { ["basis"] = ReadString(profileLoad, "profileEditBasis", ""), ["fields"] = newProfile },
                    ["nativeChanges"] = newProfile
                });
                Check("history_profile_only_preserves_append", ReadBool(profileSaved, "ok", false)
                    && ReadString(CampaignFileService.ReadJsonObject(profilePath), "description", "") == "Fixture profile change"
                    && File.ReadAllBytes(decisions).SequenceEqual(beforeProfileSave),
                    "Saving a profile draft after dialogue appends a decision preserves the exact history bytes.");

                var stale = CharacterEditorLoadApi(new Dictionary<string, object> { ["campaignId"] = campaign, ["heroStringId"] = hero });
                var staleEdits = new List<Dictionary<string, object>>
                {
                    HistoryEdit(stale, "decisions", "edit_target", "stale edit"),
                    HistoryEdit(stale, "decisions", "delete_target"),
                    HistoryEdit(stale, "decisions", "removed_target", "stale resurrection")
                };
                File.WriteAllText(decisions, File.ReadAllText(decisions).Replace("old edit", "live edit", StringComparison.Ordinal)
                    .Replace("old deletion", "live deletion target", StringComparison.Ordinal));
                File.WriteAllLines(decisions, File.ReadAllLines(decisions).Where(line => !line.Contains("removed_target", StringComparison.Ordinal)));
                byte[] beforeStaleAttempt = File.ReadAllBytes(decisions);
                var staleResult = CharacterEditorSaveApi(new Dictionary<string, object>
                {
                    ["campaignId"] = campaign, ["heroStringId"] = hero, ["section"] = "history",
                    ["revisionToken"] = ReadString(stale, "revisionToken", ""), ["historyEdits"] = staleEdits
                });
                var staleIssues = ReadDictionaryList(staleResult, "historyProjectionIssues");
                Check("history_rejects_stale_edit_delete_and_restore", ReadBool(staleResult, "ok", false)
                    && staleIssues.Count == 3 && staleIssues.All(row => ReadString(row, "reason", "") == "history_row_changed_after_load")
                    && File.ReadAllBytes(decisions).SequenceEqual(beforeStaleAttempt),
                    "Changed edit and delete targets, and a missing edit target, reject stale preimages without altering bytes.");

                var revisionBefore = BuildCharacterEditorSnapshot(campaign, hero, c);
                AddDecision("between_snapshots", "unrelated append");
                var revisionAfter = BuildCharacterEditorSnapshot(campaign, hero, c);
                var emptyHistoryDelta = new EditorHistoryDelta();
                revisionBefore[EditorHistoryDeltaKey] = emptyHistoryDelta.Before;
                revisionAfter[EditorHistoryDeltaKey] = emptyHistoryDelta.After;
                const string unrelatedRevision = "other_resource_with_history_append";
                CharactersStore.InsertCharacterEditorRevisions(c, new Dictionary<string, object>
                {
                    ["revision"] = unrelatedRevision, ["hero"] = hero, ["section"] = "profile", ["description"] = "Fixture with a concurrent append",
                    ["before"] = Json.Serialize(revisionBefore), ["after"] = Json.Serialize(revisionAfter), ["native"] = "{}", ["reconcile"] = "{}",
                    ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                });
                var unrelatedUndo = CharacterEditorRollbackApi(new Dictionary<string, object>
                    { ["campaignId"] = campaign, ["heroStringId"] = hero, ["revisionId"] = unrelatedRevision });
                var unrelatedRedo = CharacterEditorRollbackApi(new Dictionary<string, object>
                    { ["campaignId"] = campaign, ["heroStringId"] = hero, ["revisionId"] = ReadString(unrelatedUndo, "revisionId", "") });
                Check("history_empty_revision_preserves_concurrent_append", ReadBool(unrelatedUndo, "ok", false)
                    && ReadBool(unrelatedRedo, "ok", false) && ReadDictionaryList(ReadEditorHistory(Path.GetDirectoryName(decisions)), "decisions")
                        .Any(row => EditorHistoryRowId(row) == "between_snapshots"),
                    "Undo and redo use the empty history delta even when the full snapshots differ because of live history.");
            }
            catch (Exception ex)
            {
                Check("history_projection_fixture", false, ex.ToString());
            }
            finally
            {
                ReignPostgreSqlStorage.DropCampaign(campaign);
                PersistenceService.TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaign));
            }
            return checks;
        }

#if !REIGN_EXCLUDE_VERIFICATION
        private static void VerifyNativeEditorReportRecovery(Action<string, bool, string> add)
        {
            if (!ReignPostgreSqlStorage.Options.IsValidation) return;
            string campaign = "ce_native_" + Guid.NewGuid().ToString("N");
            const string hero = "fixture_hero", commandId = "fixture_command", timelineId = "main";
            try
            {
                var opened = WorldSimulationService.WorldHistoryOpenTimelineApi(TestDict("campaignId", campaign, "timelineId", timelineId));
                if (!ReadBool(opened, "ok", false)) throw new InvalidOperationException("Fixture timeline unavailable.");
                using var connection = ReignDatabase.OpenCampaignConnection(campaign);
                EnsureCharacterEditorSchema(connection);
                string generation = ReadString(DialogueService.ReadMemoryPrecisionState(connection), "restore_generation", "");
                var owner = TestDict("campaignId", campaign, "timelineId", timelineId, "sharedActivityGeneration", generation);
                string profile = CampaignFileService.CharacterFile(campaign, hero, "profile.json");
                CampaignFileService.WriteJsonObject(profile, TestDict("heroStringId", hero, "name", "Before", "clanId", "keep"));
                CharactersStore.InsertCharacterEditorNativeCommands(connection,
                    TestDict("id", commandId, "revision", "fixture_revision", "hero", hero, "changes", "{\"name\":\"After\"}",
                        "inverse", "{}", "dangerous", 0, "confirmation", "", "ts", 1L));
                var claim = ReadDictionaryList(CharacterEditorNativePollApi(owner), "commands").Single();
                var report = new Dictionary<string, object>(owner)
                {
                    ["commandId"] = commandId, ["claimId"] = ReadString(claim, "claimId", ""),
                    ["status"] = "completed", ["applied"] = new List<string> { "name" }
                };
                Dictionary<string, object> Command() => CharactersStore.SelectCharacterEditorNativeCommands5(connection,
                    TestDict("id", commandId)).Single();

                var stale = new Dictionary<string, object>(report) { ["sharedActivityGeneration"] = generation + "_old" };
                var wrong = new Dictionary<string, object>(report) { ["claimId"] = "another_claim" };
                add("native_report_requires_restore_owner_and_claim",
                    ReadString(CharacterEditorNativeReportApi(stale), "status", "") == "ownership_mismatch"
                    && ReadString(CharacterEditorNativeReportApi(wrong), "status", "") == "claim_mismatch"
                    && ReadDictionaryList(CharacterEditorNativePollApi(owner), "commands").Count == 0
                    && ReadString(Command(), "status", "") == "claimed",
                    "An obsolete generation or different claim cannot resolve a command, and a later poll cannot claim it again.");

                ReignDatabase.ExecuteSql(connection, "ALTER TABLE character_editor_native_commands "
                    + "ADD CONSTRAINT fixture_editor_completion CHECK (status <> 'completed') NOT VALID;");
                bool rejected = false;
                try { CharacterEditorNativeReportApi(report); }
                catch (Npgsql.PostgresException ex) when (ex.ConstraintName == "fixture_editor_completion") { rejected = true; }
                bool retained = ReadString(Command(), "status", "") == "reconciling"
                    && ReadString(CampaignFileService.ReadJsonObject(profile), "name", "") == "After";
                string acceptedJournal = ReadString(Command(), "result_json", "");
                RelationshipsStore.UpdateCharacterEditorNativeCommands(connection,
                    TestDict("id", commandId, "ts", 9L, "result", "{}"));
                retained = retained && ReadString(Command(), "result_json", "") == acceptedJournal;
                ReignDatabase.ExecuteSql(connection, "ALTER TABLE character_editor_native_commands DROP CONSTRAINT fixture_editor_completion;");

                // No second call to the native report is needed after recovery resumes.
                bool redispatched = ReadDictionaryList(CharacterEditorNativePollApi(owner), "commands").Count > 0;
                var accepted = Command();
                add("native_report_recovery_finishes_without_redispatch",
                    rejected && retained && !redispatched && ReadString(accepted, "status", "") == "completed"
                    && ReadString(CampaignFileService.ReadJsonObject(profile), "clanId", "") == "keep",
                    "A final status failure retains the native report, and polling resumes profile and index reconciliation without applying the command again.");

                var different = new Dictionary<string, object>(report) { ["status"] = "failed" };
                add("native_report_terminal_outcome_is_immutable",
                    ReadBool(CharacterEditorNativeReportApi(report), "ok", false)
                    && ReadString(CharacterEditorNativeReportApi(different), "status", "") == "report_conflict"
                    && ReadString(Command(), "result_json", "") == ReadString(accepted, "result_json", ""),
                    "A retry acknowledges the same terminal report and a conflicting report preserves its result.");

                const string secondId = "fixture_second_command";
                CharactersStore.InsertCharacterEditorNativeCommands(connection,
                    TestDict("id", secondId, "revision", "fixture_revision", "hero", hero, "changes", "{\"name\":\"Deferred\"}",
                        "inverse", "{}", "dangerous", 0, "confirmation", "", "ts", 2L));
                var nextClaim = ReadDictionaryList(CharacterEditorNativePollApi(owner), "commands").Single();
                var second = new Dictionary<string, object>(report)
                {
                    ["commandId"] = secondId, ["claimId"] = ReadString(nextClaim, "claimId", "")
                };
                ReignDatabase.ExecuteSql(connection, "ALTER TABLE character_editor_native_commands "
                    + "ADD CONSTRAINT fixture_editor_completion CHECK (status <> 'completed') NOT VALID;");
                try { CharacterEditorNativeReportApi(second); }
                catch (Npgsql.PostgresException ex) when (ex.ConstraintName == "fixture_editor_completion") { }
                var intervening = CampaignFileService.ReadJsonObject(profile);
                intervening["name"] = "Newer native observation";
                CampaignFileService.WriteJsonObject(profile, intervening);
                ReignDatabase.ExecuteSql(connection, "ALTER TABLE character_editor_native_commands DROP CONSTRAINT fixture_editor_completion;");
                var retry = CharacterEditorNativePollApi(owner);
                var held = CharactersStore.SelectCharacterEditorNativeCommands5(connection, TestDict("id", secondId)).Single();
                add("native_report_recovery_preserves_intervening_profile",
                    ReadDictionaryList(retry, "commands").Count == 0 && ReadString(held, "status", "") == "projection_conflict"
                    && ReadString(CampaignFileService.ReadJsonObject(profile), "name", "") == "Newer native observation",
                    "Recovery preserves a field that changed after the accepted report and records a conflict for review.");

                VerifyLegacyNativeEditorOriginFence(add, connection, owner);
            }
            catch (Exception ex) { add("native_report_recovery_fixture", false, ex.ToString()); }
            finally
            {
                ReignPostgreSqlStorage.DropCampaign(campaign);
                PersistenceService.TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaign));
            }
        }

        private static void VerifyLegacyNativeEditorOriginFence(Action<string, bool, string> add,
            ReignDbConnection connection, Dictionary<string, object> owner)
        {
            const string pending = "legacy_fence_manual_pending", stale = "legacy_fence_automatic_claimed",
                reconciling = "legacy_fence_partial_reconciling", completed = "legacy_fence_typed_completed",
                legacy = "legacy_fence_empty_origin";
            const string oldClaim = "legacy_shaped_held_claim";
            string campaign = ReadString(owner, "campaignId", "");
            if (!CharactersSchema.NativeEditorOwnershipShapeReady(connection))
                throw new InvalidOperationException("The fixture needs the migrated typed origin columns.");

            void Seed(string id) => CharactersStore.InsertCharacterEditorNativeCommands(connection,
                TestDict("id", id, "revision", id + "_revision", "hero", id,
                    "changes", "{\"name\":\"Settled name\"}", "inverse", "{}", "dangerous", 0, "confirmation", "", "ts", 1L));
            Dictionary<string, object> Stored(string id) =>
                CharactersStore.SelectCharacterEditorNativeCommands5(connection, TestDict("id", id)).Single();
            Dictionary<string, object> Report(string id, string claim) =>
                new(owner) { ["commandId"] = id, ["claimId"] = claim, ["status"] = "completed",
                    ["applied"] = new[] { "name" } };

            foreach (string id in new[] { pending, stale, reconciling, completed, legacy }) Seed(id);
            ReignDatabase.ExecuteSql(connection, @"UPDATE character_editor_native_commands SET
manual_origin_json=$origin WHERE command_id IN ($pending,$completed);",
                TestDict("origin", Json.Serialize(TestDict("schema", EditorNativeCommandOriginSchema, "recorded", true)),
                    "pending", pending, "completed", completed));
            var retainedClaim = TestDict("claimId", oldClaim, "timelineId", ReadString(owner, "timelineId", ""),
                "sharedActivityGeneration", ReadString(owner, "sharedActivityGeneration", ""));
            ReignDatabase.ExecuteSql(connection, @"UPDATE character_editor_native_commands SET status='claimed',
claimed_ts=1,result_json=$claim,automatic_origin_json=$origin WHERE command_id=$id;",
                TestDict("id", stale, "claim", Json.Serialize(retainedClaim),
                    "origin", Json.Serialize(TestDict("schema", AutomaticNotableOriginSchema, "recorded", true))));
            var settledReport = Report(completed, oldClaim);
            ReignDatabase.ExecuteSql(connection, @"UPDATE character_editor_native_commands SET status='completed',
resolved_ts=1,result_json=$journal WHERE command_id=$id;",
                TestDict("id", completed, "journal", Json.Serialize(TestDict("report", settledReport))));

            string reconcilePath = CampaignFileService.CharacterFile(campaign, reconciling, "profile.json");
            CampaignFileService.WriteJsonObject(reconcilePath, TestDict("heroStringId", reconciling, "name", "Keep existing"));
            string reconcileBytes = PersistenceService.FileSha256(reconcilePath);
            var heldReport = Report(reconciling, oldClaim);
            var journal = TestDict("report", heldReport, "fields", TestDict("name", "Must not publish"),
                "basis", TestDict("name", EditorProfileValueHash("Keep existing")), "settledAt", 1L);
            ReignDatabase.ExecuteSql(connection, @"UPDATE character_editor_native_commands SET status='reconciling',
manual_origin_timeline_id=$timeline,result_json=$journal WHERE command_id=$id;",
                TestDict("id", reconciling, "timeline", ReadString(owner, "timelineId", ""), "journal", Json.Serialize(journal)));

            string[] heldIds = { pending, stale, reconciling, completed };
            var heldRows = heldIds.Select(id => CanonicalJson(Stored(id))).ToArray();
            bool staleRefused = ReadString(CharacterEditorNativeReportApi(Report(stale, oldClaim)), "status", "") == "unknown_command";
            bool reconcilingRefused = ReadString(CharacterEditorNativeReportApi(heldReport), "status", "") == "unknown_command";
            bool terminalRefused = ReadString(CharacterEditorNativeReportApi(settledReport), "status", "") == "unknown_command";
            var claims = ReadDictionaryList(CharacterEditorNativePollApi(owner), "commands");
            var admitted = claims.FirstOrDefault(row => ReadString(row, "command_id", "") == legacy);
            add("legacy_editor_delivery_holds_all_persisted_typed_and_partial_origins",
                staleRefused && reconcilingRefused && terminalRefused && claims.Count == 1
                && heldRows.SequenceEqual(heldIds.Select(id => CanonicalJson(Stored(id))))
                && PersistenceService.FileSha256(reconcilePath) == reconcileBytes,
                "Typed pending and stale claims remain unchanged, partial typed reconciliation cannot project, and an exact typed terminal repeat has no legacy admission.");

            string profile = CampaignFileService.CharacterFile(campaign, legacy, "profile.json");
            CampaignFileService.WriteJsonObject(profile, TestDict("heroStringId", legacy, "name", "Before"));
            bool ordinaryClaimed = ReadString(admitted, "command_id", "") == legacy
                && ReadString(Stored(legacy), "status", "") == "claimed";
            var ordinaryReport = Report(legacy, ReadString(admitted, "claimId", ""));
            bool ordinaryCompleted = ordinaryClaimed && ReadBool(CharacterEditorNativeReportApi(ordinaryReport), "ok", false)
                && ReadString(Stored(legacy), "status", "") == "completed"
                && ReadString(CampaignFileService.ReadJsonObject(profile), "name", "") == "Settled name";
            add("legacy_editor_empty_origin_keeps_ordinary_claim_and_report",
                ordinaryCompleted && ReadBool(CharacterEditorNativeReportApi(ordinaryReport), "ok", false),
                "A genuine empty-origin command shares this PostgreSQL table and still claims, applies its projection and acknowledges the same report twice.");
        }

        private static void VerifyCharacterEditorReconciliationTransaction(Action<string, bool, string> add)
        {
            if (!ReignPostgreSqlStorage.Options.IsValidation) return;
            string campaign = "ce_reconcile_" + Guid.NewGuid().ToString("N");
            const string hero = "editor_reconciliation_fixture";
            const string rejectedJob = "editor_reconciliation_expected_failure";
            const string acceptedJob = "editor_reconciliation_expected_success";
            try
            {
                using var writer = ReignDatabase.OpenCampaignConnection(campaign);
                EnsureCharacterEditorSchema(writer);
                DialogueService.InsertMemoryFts(writer, "fixture_memory", "earlier memory", new(), new());
                DialogueService.InsertSummaryFts(writer, "fixture_summary", "earlier summary", new(), new());
                DialogueStore.InsertConversationTurnFts(writer, TestDict("id", "fixture_turn", "text", "earlier turn",
                    "speaker", "Fixture", "participants", "", "channel", "in_person"));

                // Reject the final status transition, after all three rebuilds
                // have performed writes on the same PostgreSQL connection.
                ReignDatabase.ExecuteSql(writer, "ALTER TABLE character_editor_reconciliation "
                    + "ADD CONSTRAINT fixture_projection_completion CHECK (status <> 'completed') NOT VALID;");
                string failure = ReconcileCharacterEditor(writer, hero, "profile", rejectedJob, "fixture_revision");
                using var reader = ReignDatabase.OpenCampaignConnection(campaign);

                List<Dictionary<string, object>> ProjectionRows() => ReignDatabase.QuerySql(reader,
                    "SELECT text FROM memory_fts WHERE memory_id='fixture_memory' "
                    + "UNION ALL SELECT text FROM summary_fts WHERE summary_id='fixture_summary' "
                    + "UNION ALL SELECT text FROM conversation_turn_fts WHERE turn_id='fixture_turn';");
                Dictionary<string, object> Job(string id) => ReignDatabase.QuerySql(reader,
                    "SELECT status, result_json FROM character_editor_reconciliation WHERE job_id=$job;",
                    TestDict("job", id)).SingleOrDefault();

                var failedJob = Job(rejectedJob);
                add("reconciliation_failure_keeps_prior_projections",
                    failure == "failed" && ReadString(failedJob, "status", "") == "failed"
                    && ReadString(failedJob, "result_json", "").Contains("fixture_projection_completion", StringComparison.Ordinal)
                    && ProjectionRows().Select(row => ReadString(row, "text", "")).OrderBy(text => text, StringComparer.Ordinal)
                        .SequenceEqual(new[] { "earlier memory", "earlier summary", "earlier turn" }),
                    "Failure after the PostgreSQL rebuild keeps all three prior projections and a durable failure status.");

                ReignDatabase.ExecuteSql(writer,
                    "ALTER TABLE character_editor_reconciliation DROP CONSTRAINT fixture_projection_completion;");
                string completed = ReconcileCharacterEditor(writer, hero, "profile", acceptedJob, "fixture_revision");
                add("reconciliation_completion_commits_projection_replacement",
                    completed == "completed" && ReadString(Job(acceptedJob), "status", "") == "completed"
                    && ProjectionRows().Count == 0,
                    "A successful rebuild publishes the new projections together with its completed status.");
            }
            catch (Exception ex)
            {
                add("reconciliation_transaction_fixture", false, ex.ToString());
            }
            finally
            {
                ReignPostgreSqlStorage.DropCampaign(campaign);
                PersistenceService.TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaign));
            }
        }

        private static void VerifyCharacterEditorMetadataTransaction(Action<string, bool, string> add)
        {
            string campaign = "ce_meta_" + Guid.NewGuid().ToString("N");
            const string hero = "editor_metadata_hero";
            const string originalRevision = "editor_revision_original";
            const string originalCommand = "editor_command_original";
            const string originalToken = "editor_token_original";
            const string nativeChanges = "{\"name\":\"Fixture\"}";

            Dictionary<string, object> Revision(string id, bool rollback)
            {
                var row = new Dictionary<string, object>
                {
                    [rollback ? "id" : "revision"] = id, ["hero"] = hero, ["description"] = "Metadata fixture",
                    ["before"] = "{}", ["after"] = "{}", ["native"] = nativeChanges, ["reconcile"] = "{}", ["ts"] = 1L
                };
                if (rollback) row["rollback"] = originalRevision;
                else row["section"] = "profile";
                return row;
            }

            Dictionary<string, object> Command(string id, string revision, bool rollback)
            {
                var row = new Dictionary<string, object>
                {
                    ["id"] = id, ["revision"] = revision, ["hero"] = hero, ["changes"] = nativeChanges, ["ts"] = 1L
                };
                if (!rollback)
                {
                    row["inverse"] = "{}";
                    row["dangerous"] = 0;
                    row["confirmation"] = string.Empty;
                }
                return row;
            }

            Dictionary<string, object> Head(string revision, string token) =>
                new Dictionary<string, object> { ["hero"] = hero, ["revision"] = revision, ["token"] = token, ["ts"] = 1L };

            Dictionary<string, object> ReadRevision(ReignDbConnection connection, string id) =>
                CharactersStore.SelectCharacterEditorRevisions2(connection,
                    new Dictionary<string, object> { ["revision"] = id, ["hero"] = hero }).SingleOrDefault();

            Dictionary<string, object> ReadCommand(ReignDbConnection connection, string id) =>
                CharactersStore.SelectCharacterEditorNativeCommands5(connection,
                    new Dictionary<string, object> { ["id"] = id }).SingleOrDefault();

            bool HeadMatches(ReignDbConnection connection, string revision, string token)
            {
                var head = CharactersStore.SelectCharacterEditorHeads(connection,
                    new Dictionary<string, object> { ["id"] = hero }).SingleOrDefault();
                return ReadString(head, "latest_revision_id", "") == revision
                    && ReadString(head, "revision_token", "") == token;
            }

            try
            {
                using var writer = ReignDatabase.OpenCampaignConnection(campaign);
                EnsureCharacterEditorSchema(writer);
                CommitEditorRevisionMetadata(writer, Revision(originalRevision, false),
                    Command(originalCommand, originalRevision, false), Head(originalRevision, originalToken));

                using var reader = ReignDatabase.OpenCampaignConnection(campaign);
                bool Committed(string revision, string command, string token, string section)
                {
                    var revisionRow = ReadRevision(reader, revision);
                    var commandRow = ReadCommand(reader, command);
                    return ReadString(revisionRow, "section", "") == section
                        && ReadString(revisionRow, "native_changes_json", "") == nativeChanges
                        && ReadString(commandRow, "revision_id", "") == revision
                        && ReadString(commandRow, "changes_json", "") == nativeChanges
                        && ReadString(commandRow, "status", "") == "pending"
                        && HeadMatches(reader, revision, token);
                }

                add("metadata_save_commits_together", Committed(originalRevision, originalCommand, originalToken, "profile"),
                    "A new connection sees the save revision, its pending native command, and its new head together.");

                foreach (bool rollback in new[] { false, true })
                {
                    string mode = rollback ? "rollback" : "save";
                    string revision = "editor_revision_rejected_" + mode;
                    string command = "editor_command_rejected_" + mode;
                    bool rejectedAtHead = false;
                    try
                    {
                        // The existing head schema rejects SQL NULL after both preceding inserts.
                        CommitEditorRevisionMetadata(writer, Revision(revision, rollback),
                            Command(command, revision, rollback), Head(revision, null), rollback);
                    }
                    catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.NotNullViolation
                        && ex.TableName == "character_editor_heads" && ex.ColumnName == "revision_token")
                    {
                        rejectedAtHead = true;
                    }
                    add("metadata_" + mode + "_head_failure_rolls_back",
                        rejectedAtHead && ReadRevision(reader, revision) == null && ReadCommand(reader, command) == null
                        && Committed(originalRevision, originalCommand, originalToken, "profile"),
                        "A PostgreSQL head failure removes the staged revision and command and preserves the original committed trio.");
                }

                const string rollbackRevision = "editor_revision_rollback";
                const string rollbackCommand = "editor_command_rollback";
                const string rollbackToken = "editor_token_rollback";
                CommitEditorRevisionMetadata(writer, Revision(rollbackRevision, true),
                    Command(rollbackCommand, rollbackRevision, true), Head(rollbackRevision, rollbackToken), isRollback: true);
                add("metadata_rollback_commits_together",
                    Committed(rollbackRevision, rollbackCommand, rollbackToken, "rollback")
                    && ReadString(ReadRevision(reader, rollbackRevision), "rollback_of", "") == originalRevision,
                    "A later successful rollback links to the original revision and commits its revision, native command, and head together.");
            }
            catch (Exception ex)
            {
                add("metadata_transaction_fixture", false, ex.ToString());
            }
            finally
            {
                ReignPostgreSqlStorage.DropCampaign(campaign);
                PersistenceService.TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaign));
            }
        }
#endif

        internal static List<Dictionary<string, object>> RunCharacterEditorSubsystemSelfTests()
        {
            List<Dictionary<string, object>> rows=new List<Dictionary<string, object>>();Action<string,bool,string> add=(id,pass,summary)=>rows.Add(new Dictionary<string, object>{{"id","character_editor_"+id},{"suite","character_editor"},{"passed",pass},{"summary",summary}});
            Dictionary<string, object> sample=new Dictionary<string, object>{{"documents",new Dictionary<string, object>{{"profile",new Dictionary<string, object>{{"heroStringId","hero_a"},{"name","A"},{"age",30}}}}}};add("revision_token",ComputeEditorToken(sample)==ComputeEditorToken(sample),"Equal snapshots produce equal optimistic revision tokens.");
            Dictionary<string, object> inverse=BuildNativeInverse(sample,new Dictionary<string, object>{{"name","B"},{"age",31}});add("native_inverse",ReadString(inverse,"name","")=="A"&&ReadInt(inverse,"age",0)==30,"Native rollback values are captured from the pre-save profile.");
            Dictionary<string,object> unknownWealth=UnknownWealth(new Dictionary<string,object>{{"isLord",true},{"clanTier",6},{"clanFiefCount",4}});
            add("missing_wealth_is_unknown",
                ReadString(unknownWealth,"dataState","")=="unknown"
                &&unknownWealth["gold"]==null
                &&ReadString(unknownWealth,"personalWealthTier","")=="unknown"
                &&!ReadBool(unknownWealth,"economicCapacityKnown",true),
                "Missing native finance evidence remains unknown instead of becoming zero or destitute.");
            add("document_contract",EditorDocumentNames.Length==17&&EditorDocumentNames.Contains("traits")&&EditorDocumentNames.Contains("hidden_history"),"The editor covers all character construction and runtime documents.");
            rows.AddRange(RunCharacterEditorHistoryProjectionSelfTests());
#if !REIGN_EXCLUDE_VERIFICATION
            VerifyCharacterEditorMetadataTransaction(add);
            VerifyCharacterEditorReconciliationTransaction(add);
            VerifyNativeEditorReportRecovery(add);
            VerifyEditorNativeRevisionBasis(add);
            VerifyEditorRevisionRecovery(add);
#endif
            string portraitFixture=Path.Combine(Path.GetTempPath(),"reign_character_editor_portraits_"+Guid.NewGuid().ToString("N"));
            try
            {
                string shared=Path.Combine(portraitFixture,"shared"),campaignOverride=Path.Combine(portraitFixture,"campaign"),serverOverride=Path.Combine(portraitFixture,"server");Directory.CreateDirectory(shared);Directory.CreateDirectory(campaignOverride);Directory.CreateDirectory(serverOverride);
                File.WriteAllBytes(Path.Combine(shared,"portrait.png"),new byte[]{1,2,3});File.WriteAllBytes(Path.Combine(shared,"portrait_chest.png"),new byte[]{4,5,6});File.WriteAllBytes(Path.Combine(shared,"source.png"),new byte[]{7});File.WriteAllBytes(Path.Combine(campaignOverride,"source.png"),new byte[]{8,9});File.WriteAllBytes(Path.Combine(campaignOverride,"zoom.png"),new byte[]{10,11,12});
                List<Dictionary<string,object>> portraitRows=CharacterEditorPortraitInventoryFromLocations("campaign_a","hero_a",new List<KeyValuePair<string,string>>{new KeyValuePair<string,string>("shared",shared),new KeyValuePair<string,string>("campaign",campaignOverride),new KeyValuePair<string,string>("server",serverOverride)});
                Dictionary<string,object> sourceRow=portraitRows.FirstOrDefault(x=>ReadString(x,"variant","")=="source");
                add("portrait_shared_merge",
                    portraitRows.Any(x=>ReadString(x,"variant","")=="portrait")
                    &&portraitRows.Any(x=>ReadString(x,"variant","")=="portrait_chest")
                    &&portraitRows.Any(x=>ReadString(x,"variant","")=="zoom")
                    &&sourceRow!=null&&ReadString(sourceRow,"origin","")=="campaign"&&ReadInt(sourceRow,"bytes",0)==2,
                    "The Portraits tab keeps every shared visual asset while campaign files override only matching variants.");
                add("portrait_png_detection",
                    Path.GetFileName(FindCharacterEditorPortraitFile(shared,"portrait_chest"))=="portrait_chest.png"
                    &&Path.GetFileName(FindCharacterEditorPortraitFile(campaignOverride,"zoom"))=="zoom.png",
                    "Every PNG portrait derivative remains independently addressable from the merged inventory.");
            }
            catch(Exception ex)
            {
                add("portrait_shared_merge_fixture",false,ex.ToString());
            }
            finally
            {
                PersistenceService.TryDeleteDirectory(portraitFixture);
            }
            string campaign="ce_"+Guid.NewGuid().ToString("N").Substring(0,12);
            try
            {
                Dictionary<string,Dictionary<string,object>> shippedProfiles=LoadCharacterProfileLibrary();
                KeyValuePair<string,Dictionary<string,object>> shippedEntry=shippedProfiles.FirstOrDefault(pair=>ReadString(pair.Value,"source","").Equals("native_sandbox",StringComparison.OrdinalIgnoreCase));
                string shippedHeroId=shippedEntry.Key??"";
                if(!string.IsNullOrWhiteSpace(shippedHeroId))
                {
                    Directory.CreateDirectory(CampaignFileService.CharacterFile(campaign,shippedHeroId,"memory"));
                    CampaignFileService.EnsureFile(CampaignFileService.CharacterFile(campaign,shippedHeroId,"memory","memories.jsonl"));
                    Dictionary<string,object> shippedFacts=ReadDictionary(shippedEntry.Value,"sourceFacts")??new Dictionary<string,object>();
                    Dictionary<string,object> listResult=CharacterEditorListApi(new Dictionary<string,object>{{"campaignId",campaign}});
                    Dictionary<string,object> listRow=ReadDictionaryList(listResult,"characters").FirstOrDefault(item=>ReadString(item,"heroStringId","").Equals(shippedHeroId,StringComparison.OrdinalIgnoreCase));
                    add("sparse_canonical_visible",
                        listRow!=null
                        &&ReadString(listRow,"name","")==ReadString(shippedFacts,"name",shippedHeroId)
                        &&ReadString(listRow,"constructionStatus","")=="canonical_ready"
                        &&ReadString(listRow,"profilePackVersion","")==CharacterProfilePackVersion,
                        "A shipped noble remains fully identified in the editor when campaign storage contains only sparse relationship data.");
                    add("roster_is_text_only",
                        listRow!=null&&!listRow.ContainsKey("portraitUrl"),
                        "The lightweight character roster does not resolve or return portrait URLs.");
                    Dictionary<string,object> loaded=CharacterEditorLoadApi(new Dictionary<string,object>{{"campaignId",campaign},{"heroStringId",shippedHeroId}});
                    Dictionary<string,object> loadedDocuments=ReadDictionary(loaded,"documents")??new Dictionary<string,object>();
                    Dictionary<string,object> loadedProfile=ReadDictionary(loadedDocuments,"profile")??new Dictionary<string,object>();
                    Dictionary<string,object> loadedFoundation=ReadDictionary(loaded,"profileLibrary")??new Dictionary<string,object>();
                    add("sparse_canonical_materialized",
                        ReadBool(loaded,"ok",false)
                        &&ReadString(loadedProfile,"name","")==ReadString(shippedFacts,"name",shippedHeroId)
                        &&ReadString(loadedFoundation,"packVersion","")==CharacterProfilePackVersion
                        &&ReadString(ReadDictionary(loadedDocuments,"constructed"),"status","")=="canonical_ready",
                        "Opening a sparse shipped noble materializes the canonical profile without player knowledge or an LLM call.");
                }
                else
                {
                    add("sparse_canonical_fixture",false,"No native shipped profile was available for the sparse-record test.");
                }

                Dictionary<string,object> heroA=new Dictionary<string,object>{{"heroStringId","editor_a"},{"name","Editor A"},{"mainHeroStringId","main_hero"},{"relationToPlayer",12}};
                Dictionary<string,object> heroB=new Dictionary<string,object>{{"heroStringId","editor_b"},{"name","Editor B"}};
                CampaignFileService.WriteJsonObject(CampaignFileService.CharacterFile(campaign,"editor_a","profile.json"),heroA);
                CampaignFileService.WriteJsonObject(CampaignFileService.CharacterFile(campaign,"editor_b","profile.json"),heroB);
                CampaignFileService.WriteJsonObject(CampaignFileService.CharacterFile(campaign,"editor_a","wealth.json"),UnknownWealth(heroA));
                Dictionary<string,object> financeResult=PersistFinanceSnapshotIndex(campaign,new List<Dictionary<string,object>>
                {
                    new Dictionary<string,object>
                    {
                        ["heroStringId"]="editor_a",["name"]="Editor A",["clanId"]="clan_a",
                        ["wealth"]=new Dictionary<string,object>
                        {
                            ["gold"]=456789,["clanGold"]=456789,["personalWealthTier"]="great wealth",
                            ["clanWealthTier"]="great wealth",["partyInventoryValue"]=8000,["clanTier"]=6,
                            ["clanRenown"]=2400d,["clanFiefCount"]=4,["observedWorldDay"]=25d
                        }
                    }
                },25d);
                Dictionary<string,object> resolvedFinance=ResolveWealthDocument(campaign,"editor_a",heroA);
                add("finance_census_resolves_unknown_cache",
                    ReadBool(financeResult,"captured",false)
                    &&ReadInt(resolvedFinance,"gold",0)==456789
                    &&ReadString(resolvedFinance,"dataState","")=="observed"
                    &&ReadBool(resolvedFinance,"economicCapacityKnown",false),
                    "One atomic native finance census supplies authoritative wealth without per-character daily writes.");
                CampaignFileService.WriteJsonObject(CampaignFileService.CharacterFile(campaign,"main_hero","profile.json"),new Dictionary<string,object>{{"heroStringId","main_hero"},{"name","Player"}});
                CampaignFileService.WriteJsonObject(CampaignFileService.CharacterFile(campaign,"editor_a","traits.json"),new Dictionary<string,object>{{"foundationTraits",new Dictionary<string,object>{{"assertiveness",2},{"sociability",1},{"pragmatism",1}}}});
                CampaignFileService.WriteJsonObject(CampaignFileService.CharacterFile(campaign,"editor_b","traits.json"),new Dictionary<string,object>{{"foundationTraits",new Dictionary<string,object>{{"empathy",1},{"patience",1},{"loyalty",2}}}});
                using(ReignDbConnection connection=ReignDatabase.OpenCampaignConnection(campaign))
                {
                    RelationshipsService.EnsureMbtiRelationshipSchema(connection);
                    long ts=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    string pair=RelationshipsService.AmbientPairKey("editor_a","editor_b");
                    CharactersStore.InsertRelationshipPairChemistry(connection, new Dictionary<string,object>{{"pair",pair},{"ts",ts}});
                    CharactersStore.InsertRelationshipPairLifecycle(connection, new Dictionary<string,object>{{"pair",pair},{"ts",ts}});
                    List<Dictionary<string,object>> network=BuildCharacterEditorRelationshipNetwork(campaign,"editor_a",connection,heroA);
                    Dictionary<string,object> npc=network.FirstOrDefault(item=>ReadString(item,"otherHeroId","")=="editor_b");
                    Dictionary<string,object> player=network.FirstOrDefault(item=>ReadString(item,"relationshipKind","")=="player");
                    add("relationship_network_exposes_mbti_and_directional_levels",
                        npc!=null&&ReadString(npc,"observerMbti","")=="ENTJ"
                        &&ReadString(npc,"otherMbti","")=="ISFJ"
                        &&ReadInt(npc,"directionalAffinity",0)==74
                        &&ReadInt(npc,"reverseAffinity",0)==41
                        &&ReadInt(npc,"nativeRelation",0)==58,
                        "The Relationships tab exposes MBTI, both directional opinions, and projected native relation for every met NPC pair.");
                    add("relationship_network_exposes_player_and_tags",
                        player!=null&&ReadInt(player,"nativeRelation",0)==12
                        &&npc!=null&&ReadStringList(npc,"tags").Contains("lovers"),
                        "The Relationships tab includes the player's standing and persistent lifecycle tags.");
                }
            }
            catch(Exception ex)
            {
                add("relationship_network_fixture",false,ex.ToString());
            }
            finally
            {
                PersistenceService.TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaign));
            }
            return rows;
        }
    }
}
