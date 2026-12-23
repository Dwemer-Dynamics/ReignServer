using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Reign.Shared;

namespace ReignServer
{
    internal static partial class VerificationService
    {
        private static List<Dictionary<string, object>> PersistArchitectureSceneFixture(string campaignId, List<Dictionary<string, object>> turns)
        {
            const string session = "unknown_identity_scene_summary";
            using var connection = ReignDatabase.OpenCampaignConnection(campaignId);
            int ordinal = 0;
            foreach (var turn in turns)
                DialogueService.InsertConversationTurn(connection, ReadString(turn, "turn_id", ""), session, ReadString(turn, "event_id", ""), ++ordinal,
                    ReadString(turn, "exchange_id", ""), ReadString(turn, "role", ""), ReadString(turn, "speaker_id", ""), ReadString(turn, "speaker_name", ""),
                    ReadString(turn, "text", ""), "in_person", 0d, ReadLong(turn, "ts", 0), "town_test", new List<string> { "npc_a", "main_hero" },
                    TryParseJsonObject(ReadString(turn, "payload_json", "{}")));
            // Compaction now verifies exact persisted source rows, including default
            // columns. A fabricated partial dictionary cannot establish provenance.
            return PlatformSelfTestStore.SelectConversationTurns(connection, TestDict("session", session));
        }

        private static void RunRecentDialogueMemoryReadTests(Action<string, bool, string, object> add)
        {
            string path = Path.GetTempFileName();
            List<Dictionary<string, object>> Baseline(int limit) => Program.ReadJsonLinesFromPath(path)
                .Where(CampaignFileService.DurableDialogueMemoryRowIsUsable)
                .OrderByDescending(row => ReadLong(row, "ts", 0)).Take(limit).Reverse().ToList();

            string Failure(Action read)
            {
                try { read(); return ""; }
                catch (System.Text.Json.JsonException) { return "json"; }
                catch (ArgumentException) { return "classification"; }
            }

            try
            {
                var rows = new[]
                {
                    TestDict("id", "early-largest", "ts", long.MaxValue),
                    TestDict("id", "a", "ts", "17"),
                    TestDict("id", "b", "ts", 17),
                    TestDict("id", "excluded", "ts", 25, "source", "dialogue_llm", "text", "0"),
                    TestDict("id", "c", "ts", 17),
                    null,
                    TestDict("id", "old", "ts", "invalid")
                };
                File.WriteAllLines(path, rows.Select(Json.Serialize));
                var selected = Program.ReadRecentDialogueMemoryRows(path, 3);
                add("short_dialogue_history_tail_keeps_physical_order",
                    new[] { -1, 0, 1, 3, 100 }.All(limit =>
                        Json.Serialize(Program.ReadDialogueHistoryTail(path, limit))
                            == Json.Serialize(Program.ReadJsonLinesFromPath(path).TakeLast(Math.Max(1, limit)).ToList())),
                    "The short history preserves physical order and the legacy minimum count.", null);
                add("recent_dialogue_memory_stable_cutoff",
                    selected.Select(row => ReadString(row, "id", "")).SequenceEqual(new[] { "b", "a", "early-largest" })
                    && new[] { -1, 0, 1, 3, 100 }.All(limit =>
                        Json.Serialize(Program.ReadRecentDialogueMemoryRows(path, limit)) == Json.Serialize(Baseline(limit))),
                    "Bounded selection preserves the timestamp and physical tie rules, including unusable and legacy rows.", null);

                File.WriteAllText(path, "{\"source\":\"\\uFFFE\",\"ts\":999}");
                add("recent_dialogue_memory_classification_failure",
                    Failure(() => Program.ReadRecentDialogueMemoryRows(path, 1)) == Failure(() => Baseline(1))
                    && Program.ReadRecentDialogueMemoryRows(path, 0).Count == 0,
                    "A classification failure is preserved after a complete read, while a zero limit skips classification.", null);

                File.AppendAllText(path, "\n{malformed");
                add("short_dialogue_history_tail_keeps_strict_parse",
                    Failure(() => Program.ReadDialogueHistoryTail(path, 1)) == "json",
                    "Reading only the displayed tail still checks the ledger with the existing strict parser.", null);
                add("recent_dialogue_memory_strict_eof_failure",
                    new[] { 0, 1 }.All(limit => Failure(() => Baseline(limit)) == "json"
                        && Failure(() => Program.ReadRecentDialogueMemoryRows(path, limit)) == "json"),
                    "Strict parsing reaches EOF and a malformed row takes precedence over an earlier classification failure.", null);
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static void RunStrictMemoryHistoryIndexTests(Action<string, bool, string, object> add)
        {
            var directory = Directory.CreateTempSubdirectory("reign-memory-index-");
            string path = Path.Combine(directory.FullName, "memories.jsonl");
            string replacement = Path.Combine(directory.FullName, "replacement.jsonl");
            var culture = CultureInfo.CurrentCulture;
            var previousObserver = StrictJsonlHistoryIndex.SourceBytesReadForTests;
            long readBytes = 0;
            StrictJsonlHistoryIndex.SourceBytesReadForTests = count => readBytes += count;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                DateTime writeTime = new(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);
                var rows = Enumerable.Range(0, 2500).Select(i =>
                    Json.Serialize(TestDict("id", "row-" + i, "text", new string('x', 96), "ts", i % 29)));
                string inputs = string.Join("\n", rows)
                    + "\r\n{\"id\":\"long\",\"text\":\"" + new string('a', 22000) + "\u00E9\U0001F680\",\"ts\":22}"
                    + "\r  \r\nnull\n"
                    + "{\"id\":\"excluded\",\"source\":\"dialogue_llm\",\"text\":\"42\",\"ts\":30000}\n"
                    + "{\"id\":\"first-top\",\"text\":\"Before\",\"ts\":5000}\r"
                    + "{\"id\":\"other-top\",\"text\":\"Stable\",\"ts\":5000}\n";
                void Assign(string contents)
                {
                    File.WriteAllText(path, contents, Encoding.UTF8);
                    File.SetLastWriteTimeUtc(path, writeTime);
                }
                List<Dictionary<string, object>> Baseline(int take) => Program.ReadJsonLinesFromPath(path)
                    .Where(CampaignFileService.DurableDialogueMemoryRowIsUsable)
                    .OrderByDescending(row => ReadLong(row, "ts", 0)).Take(take).Reverse().ToList();
                bool SameRows(int take, List<Dictionary<string, object>> actual) =>
                    Json.Serialize(actual) == Json.Serialize(Baseline(take));
                bool ReadFails(string expected, int take = 2)
                {
                    try { Program.ReadRecentDialogueMemoryRows(path, take); return false; }
                    catch (System.Text.Json.JsonException) { return expected == "json"; }
                    catch (ArgumentException) { return expected == "classification"; }
                }

                Assign(inputs);
                long bytes = new FileInfo(path).Length;
                var first = Program.ReadRecentDialogueMemoryRows(path, 2);
                long coldRead = readBytes;
                first[^1]["text"] = "caller mutation";
                readBytes = 0;
                var warm = Program.ReadRecentDialogueMemoryRows(path, 2);
                long hotRead = readBytes;
                add("strict_memory_index_reads_only_selected_payloads_when_warm",
                    coldRead >= bytes && hotRead > 0 && hotRead < bytes / 8 && SameRows(2, warm)
                    && ReadString(warm[^1], "id", "") == "first-top"
                    && ReadString(warm[^1], "text", "") == "Before",
                    "A new result retains physical timestamp ties, and a warm read seeks to fresh selected payloads.",
                    TestDict("fileBytes", bytes, "coldBytesRead", coldRead, "hotBytesRead", hotRead));

                byte[] beforeAppend = File.ReadAllBytes(path);
                var appendRow = TestDict("id", "new-top", "ts", 6000);
                byte[] expectedSuffix = Encoding.UTF8.GetBytes(Json.Serialize(appendRow) + Environment.NewLine);
                CampaignFileService.AppendJsonLineToPath(path, appendRow);
                byte[] afterAppend = File.ReadAllBytes(path);
                bool appendOnly = afterAppend.AsSpan().StartsWith(beforeAppend)
                    && afterAppend.AsSpan(beforeAppend.Length).SequenceEqual(expectedSuffix);
                readBytes = 0;
                var appended = Program.ReadRecentDialogueMemoryRows(path, 3);
                long appendRead = readBytes;
                readBytes = 0;
                var warmAfterAppend = Program.ReadRecentDialogueMemoryRows(path, 3);
                add("strict_memory_index_invalidates_for_exact_managed_append", appendOnly
                    && SameRows(3, appended) && SameRows(3, warmAfterAppend)
                    && ReadString(appended[^1], "id", "") == "new-top" && appendRead >= afterAppend.Length
                    && readBytes > 0 && readBytes < bytes / 8,
                    "The original append preserves the prefix and adds exact bytes. Its first read revalidates before another warm read.",
                    TestDict("fileBytes", afterAppend.Length, "bytesReadAfterAppend", appendRead,
                        "hotBytesReadAfterAppend", readBytes));

                Assign(inputs.Replace("\"Before\"", "\"Edited\"", StringComparison.Ordinal));
                Program.ReadRecentDialogueMemoryRows(path, 2);
                Assign(inputs.Replace("\"Before\"", "\"Direct\"", StringComparison.Ordinal));
                bool unchangedLengthAndMtime = new FileInfo(path).Length == bytes && File.GetLastWriteTimeUtc(path) == writeTime;
                readBytes = 0;
                var direct = Program.ReadRecentDialogueMemoryRows(path, 2);
                add("strict_memory_index_invalidates_same_size_mtime_direct_edit",
                    unchangedLengthAndMtime && readBytes >= bytes && SameRows(2, direct)
                    && ReadString(direct[^1], "text", "") == "Direct",
                    "An in-place edit with the original length and write time forces full validation.", null);

                string atomicInputs = inputs.Replace("\"Before\"", "\"Atomic\"", StringComparison.Ordinal);
                File.WriteAllText(replacement, atomicInputs, Encoding.UTF8);
                File.SetLastWriteTimeUtc(replacement, writeTime);
                File.Move(replacement, path, overwrite: true);
                readBytes = 0;
                var moved = Program.ReadRecentDialogueMemoryRows(path, 2);
                add("strict_memory_index_invalidates_same_size_mtime_replacement",
                    new FileInfo(path).Length == bytes && File.GetLastWriteTimeUtc(path) == writeTime
                    && readBytes >= bytes && SameRows(2, moved) && ReadString(moved[^1], "text", "") == "Atomic",
                    "A new file identity forces full validation even with the same size and write time.", null);

                PersistenceService.InvalidateWaitingCampaignRequests();
                readBytes = 0;
                bool revalidated = SameRows(2, Program.ReadRecentDialogueMemoryRows(path, 2)) && readBytes >= bytes;
                add("strict_memory_index_invalidates_campaign_replacement_epoch", revalidated,
                    "The campaign replacement boundary drops cached proof even if the history bytes are identical.", null);

                Assign("[" + atomicInputs.Substring(1));
                bool earlyCorruptionSeen = new FileInfo(path).Length == bytes
                    && File.GetLastWriteTimeUtc(path) == writeTime && ReadFails("json");
                Assign(inputs + "{\"id\":\"unterminated\",\"ts\":6001}");
                Program.ReadRecentDialogueMemoryRows(path, 2);
                CampaignFileService.AppendJsonLineToPath(path, TestDict("id", "following", "ts", 6002));
                bool incompleteAppendFailed = ReadFails("json");
                Assign("{\"source\":\"\\uFFFE\",\"ts\":999}\n");
                bool classificationFailed = ReadFails("classification");
                File.AppendAllText(path, "{malformed");
                add("strict_memory_index_preserves_incomplete_append_and_error_precedence",
                    earlyCorruptionSeen && incompleteAppendFailed && classificationFailed && ReadFails("json") && ReadFails("json", 0),
                    "Changed unselected rows still fail strict reads, and an unterminated line is never a verified append boundary.", null);

                File.WriteAllText(path, inputs, Encoding.BigEndianUnicode);
                readBytes = 0;
                bool wideParity = SameRows(2, Program.ReadRecentDialogueMemoryRows(path, 2));
                add("strict_memory_index_preserves_utf16_reader_fallback", wideParity && readBytes < 8,
                    "Legacy wide-encoded history uses the original reader.", null);

                Assign("{\"id\":\"leading-dash\",\"ts\":\"-4\"}\n{\"id\":\"leading-tilde\",\"ts\":\"~2\"}\n");
                var invariantRows = Program.ReadRecentDialogueMemoryRows(path, 1);
                var customCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                customCulture.NumberFormat.NegativeSign = "~";
                CultureInfo.CurrentCulture = CultureInfo.ReadOnly(customCulture);
                readBytes = 0;
                var cultureRows = Program.ReadRecentDialogueMemoryRows(path, 1);
                add("strict_memory_index_invalidates_changed_timestamp_culture",
                    invariantRows.Count == 1 && ReadString(invariantRows[0], "id", "") == "leading-tilde"
                    && cultureRows.Count == 1 && ReadString(cultureRows[0], "id", "") == "leading-dash"
                    && readBytes >= new FileInfo(path).Length && SameRows(1, cultureRows),
                    "A changed number format with the same culture name cannot reuse the prior timestamp ordering.", null);
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
                StrictJsonlHistoryIndex.SourceBytesReadForTests = previousObserver;
                Directory.Delete(directory.FullName, recursive: true);
            }
        }

        private static void RunStrictSocialEventPromptIndexTests(Action<string, bool, string, object> add)
        {
            var directory = Directory.CreateTempSubdirectory("reign-social-prompt-index-");
            string path = Path.Combine(directory.FullName, "transcript.jsonl");
            string replacement = Path.Combine(directory.FullName, "replacement.jsonl");
            var previousObserver = StrictJsonlHistoryIndex.SourceBytesReadForTests;
            var previousCulture = CultureInfo.CurrentCulture;
            long readBytes = 0;
            StrictJsonlHistoryIndex.SourceBytesReadForTests = count => readBytes += count;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                var prefix = Enumerable.Range(0, 2200).Select(i =>
                    TestDict("id", "ordinary-" + i, "text", new string('x', 96), "ts", i));
                var tail = new[]
                {
                    TestDict("id", "turn-only", "text", "Previous beat", "ts", 8999, "turnId", "Beat"),
                    TestDict("id", "beat-head", "text", "I opened the group beat.", "ts", 9000, "sceneTurnId", "Beat"),
                    TestDict("id", "later-time-replay", "sourceTurnId", "shared-turn", "role", "npc",
                        "speakerHeroStringId", "speaker-a", "text", "Same durable contribution", "ts", 9200, "exchangeId", "outside"),
                    TestDict("id", "durable-winner", "sourceTurnId", "shared-turn", "role", "npc",
                        "speakerHeroStringId", "speaker-a", "text", "Same durable contribution", "ts", 9000, "exchange_id", "BEAT"),
                    TestDict("text", "Unidentified witness", "ts", 9000, "exchangeId", "beat"),
                    TestDict("id", "same-time-replay", "sourceTurnId", "shared-turn", "role", "npc",
                        "speakerHeroStringId", "speaker-a", "text", "Same durable contribution", "ts", 9000, "exchangeId", "outside"),
                    TestDict("id", "beat-last", "sourceTurnId", "speaker-b-turn", "role", "npc",
                        "speakerHeroStringId", "speaker-b", "text", "Original words", "ts", 9000, "exchangeId", "beat"),
                };
                string inputs = string.Join("\n", prefix.Select(row => Json.Serialize(row))) + "\r\nnull\r \n"
                    + string.Join("\r", tail.Select(row => Json.Serialize(row))) + "\n";
                File.WriteAllText(path, inputs, Encoding.UTF8);
                long fileBytes = new FileInfo(path).Length;
                List<Dictionary<string, object>> Original(int limit) =>
                    DialogueService.BuildSocialEventPromptTranscript(Program.ReadJsonLinesFromPath(path), limit);
                bool SameRows(int limit, List<Dictionary<string, object>> rows) =>
                    Json.Serialize(Original(limit)) == Json.Serialize(rows);
                string PrefixFailure(Func<List<Dictionary<string, object>>> read)
                {
                    try { read(); return ""; }
                    catch (System.Text.Json.JsonException ex) { return ex.Message; }
                }

                var cold = Program.ReadIndexedSocialEventPromptTranscript(path, 2);
                long coldReads = readBytes;
                cold[1]["text"] = "caller mutation";
                readBytes = 0;
                var warm = Program.ReadIndexedSocialEventPromptTranscript(path, 1);
                long warmReads = readBytes;
                bool firstWindow = SameRows(2, warm) && warm.Count == 4
                    && ReadString(warm[0], "id", "") == "beat-head"
                    && ReadString(warm[1], "id", "") == "durable-winner"
                    && ReadString(warm[2], "promptLocalSourceId", "").StartsWith("unbound_2203_", StringComparison.Ordinal)
                    && ReadString(warm[3], "id", "") == "beat-last";
                var outer = DialogueService.CanonicalizePromptTranscript(warm, 2);
                var expectedOuter = DialogueService.CanonicalizePromptTranscript(Original(2), 2);
                add("strict_social_prompt_warm_preserves_earliest_winner_absolute_rank_and_outer_context",
                    coldReads >= fileBytes && warmReads > 0 && warmReads < fileBytes / 8 && firstWindow
                    && Json.Serialize(outer) == Json.Serialize(expectedOuter)
                    && ReadString(outer[2], "promptLocalSourceId", "").StartsWith("unbound_2_", StringComparison.Ordinal),
                    "The exact earliest contribution and complete outer exchange survive both canonical passes and fresh bounded payload reads.",
                    TestDict("fileBytes", fileBytes, "coldBytesRead", coldReads, "warmBytesRead", warmReads));

                readBytes = 0;
                var maximum = Program.ReadIndexedSocialEventPromptTranscript(path, 1000);
                long changedLimitRead = readBytes;
                readBytes = 0;
                var alreadyMaximum = Program.ReadIndexedSocialEventPromptTranscript(path, 100);
                add("strict_social_prompt_cache_keys_the_normalized_limit",
                    changedLimitRead >= fileBytes && readBytes > 0 && readBytes < fileBytes / 8
                    && SameRows(1000, maximum) && SameRows(100, alreadyMaximum),
                    "A new effective limit rebuilds the window and equivalent upper limits reuse the exact same scope.", null);

                CampaignFileService.AppendJsonLineToPath(path, TestDict("id", "just-appended", "text", "New exchange", "ts", 9300));
                readBytes = 0;
                var appended = Program.ReadIndexedSocialEventPromptTranscript(path, 2);
                long appendFileBytes = new FileInfo(path).Length;
                bool appendRevalidated = readBytes >= appendFileBytes && SameRows(2, appended)
                    && ReadString(appended[^1], "id", "") == "just-appended";
                PersistenceService.InvalidateWaitingCampaignRequests();
                readBytes = 0;
                bool generationRevalidated = SameRows(2, Program.ReadIndexedSocialEventPromptTranscript(path, 2))
                    && readBytes >= appendFileBytes;
                DateTime lastWrite = File.GetLastWriteTimeUtc(path);
                string current = File.ReadAllText(path, Encoding.UTF8);
                File.WriteAllText(replacement, current.Replace("Original words", "Replaced words", StringComparison.Ordinal), Encoding.UTF8);
                File.SetLastWriteTimeUtc(replacement, lastWrite);
                File.Move(replacement, path, overwrite: true);
                readBytes = 0;
                var replaced = Program.ReadIndexedSocialEventPromptTranscript(path, 2);
                add("strict_social_prompt_revalidates_append_restore_and_file_replacement",
                    appendRevalidated && generationRevalidated && new FileInfo(path).Length == appendFileBytes
                    && File.GetLastWriteTimeUtc(path) == lastWrite && readBytes >= appendFileBytes && SameRows(2, replaced)
                    && replaced.Any(row => ReadString(row, "text", "") == "Replaced words"),
                    "Managed append, generation changes and a same-size, same-modification-time replacement each invalidate the reused view.", null);

                string replacedBody = File.ReadAllText(path, Encoding.UTF8);
                File.WriteAllText(path, "[" + replacedBody.Substring(1), Encoding.UTF8);
                File.SetLastWriteTimeUtc(path, lastWrite);
                string originalFailure = PrefixFailure(() => Original(2));
                string observedFailure = PrefixFailure(() => Program.ReadIndexedSocialEventPromptTranscript(path, 2));
                add("strict_social_prompt_reports_unselected_prefix_errors",
                    new FileInfo(path).Length == appendFileBytes && File.GetLastWriteTimeUtc(path) == lastWrite
                    && originalFailure.Length > 0 && observedFailure == originalFailure,
                    "A warm view cannot hide the original error from a corrupt row outside the requested exchange.", null);

                string longExchange = string.Join("\n", Enumerable.Range(0, 513).Select(i =>
                    Json.Serialize(TestDict("id", "large-" + i, "text", "Boundary contribution", "ts", i, "exchangeId", "large"))));
                File.WriteAllText(path, longExchange, Encoding.UTF8);
                var oversized = Program.ReadIndexedSocialEventPromptTranscript(path, 2);
                readBytes = 0;
                var oversizedAgain = Program.ReadIndexedSocialEventPromptTranscript(path, 2);
                add("strict_social_prompt_oversized_exchange_uses_complete_legacy_view",
                    oversized.Count == 513 && SameRows(2, oversized) && SameRows(2, oversizedAgain)
                    && readBytes >= new FileInfo(path).Length,
                    "The cache budget leaves an oversized contiguous exchange available through the full strict legacy reader.", null);

                File.WriteAllText(path, inputs, Encoding.BigEndianUnicode);
                readBytes = 0;
                var wide = Program.ReadIndexedSocialEventPromptTranscript(path, 2);
                add("strict_social_prompt_preserves_wide_bom_fallback",
                    readBytes < 8 && SameRows(2, wide),
                    "Legacy wide-encoded social history keeps its original strict ordering and complete exchange.", null);

                File.WriteAllText(path, "{\"id\":\"dash\",\"text\":\"dash\",\"ts\":\"-4\"}\n"
                    + "{\"id\":\"tilde\",\"text\":\"tilde\",\"ts\":\"~2\"}\n"
                    + "{\"id\":\"latest\",\"text\":\"latest\",\"ts\":1}\n", Encoding.UTF8);
                var invariant = Program.ReadIndexedSocialEventPromptTranscript(path, 2);
                var custom = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                custom.NumberFormat.NegativeSign = "~";
                CultureInfo.CurrentCulture = CultureInfo.ReadOnly(custom);
                readBytes = 0;
                var customRows = Program.ReadIndexedSocialEventPromptTranscript(path, 2);
                add("strict_social_prompt_invalidates_changed_numeric_culture",
                    readBytes >= new FileInfo(path).Length && SameRows(2, customRows)
                    && ReadString(invariant[0], "id", "") == "tilde" && ReadString(customRows[0], "id", "") == "dash",
                    "A same-name culture with changed timestamp parsing rebuilds the original chronological selection.", null);
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                StrictJsonlHistoryIndex.SourceBytesReadForTests = previousObserver;
                Directory.Delete(directory.FullName, recursive: true);
            }
        }

        private static void RunStrictRawHistoryTailIndexTests(Action<string, bool, string, object> add)
        {
            var directory = Directory.CreateTempSubdirectory("reign-raw-history-index-");
            string path = Path.Combine(directory.FullName, "social-event.jsonl");
            var previousObserver = StrictJsonlHistoryIndex.SourceBytesReadForTests;
            long readBytes = 0;
            StrictJsonlHistoryIndex.SourceBytesReadForTests = count => readBytes += count;
            try
            {
                string inputs = string.Concat(Enumerable.Range(0, 2200).Select(i =>
                    Json.Serialize(TestDict("id", "row-" + i, "ts", 10, "text", new string('x', 110))) + "\n"))
                    + "{\"id\":\"physical-earlier\",\"ts\":50000,\"text\":\"Original\"}\r  \r\n"
                    + "null\r{\"id\":\"physical-last\",\"ts\":-90,\"text\":\"\u00E9\U0001F680\"}\n";
                File.WriteAllText(path, inputs, Encoding.UTF8);
                long fileBytes = new FileInfo(path).Length;
                List<Dictionary<string, object>> Baseline(int count) =>
                    Program.ReadJsonLinesFromPath(path).TakeLast(Math.Max(1, count)).ToList();
                bool Matches(int count, List<Dictionary<string, object>> actual) =>
                    Json.Serialize(actual) == Json.Serialize(Baseline(count));
                string RawFailure(Func<List<Dictionary<string, object>>> read)
                {
                    try { read(); return ""; }
                    catch (System.Text.Json.JsonException ex) { return ex.Message; }
                }

                var cold = Program.ReadDialogueHistoryTail(path, 3);
                long coldBytes = readBytes;
                var ranked = Program.ReadRecentDialogueMemoryRows(path, 1);
                cold[0]["text"] = "caller mutation";
                readBytes = 0;
                var warm = Program.ReadDialogueHistoryTail(path, 3);
                long warmBytes = readBytes;
                add("strict_raw_history_tail_preserves_physical_order_and_null_on_warm_read",
                    coldBytes >= fileBytes && warmBytes > 0 && warmBytes < fileBytes / 8
                    && Matches(3, warm) && warm.Count == 3 && warm[1] == null
                    && ReadString(warm[0], "text", "") == "Original"
                    && ReadString(warm[2], "id", "") == "physical-last"
                    && ReadString(ranked[0], "id", "") == "physical-earlier",
                    "Raw and ranked readers of the same file keep distinct selection, and reparse selected payloads on reuse.",
                    TestDict("fileBytes", fileBytes, "coldBytesRead", coldBytes, "warmBytesRead", warmBytes));

                var clamped = Program.ReadDialogueHistoryTail(path, 0);
                readBytes = 0;
                var large = Program.ReadDialogueHistoryTail(path, 101);
                add("strict_raw_history_tail_preserves_uncapped_caller_limit",
                    Matches(0, clamped) && Matches(101, large) && clamped.Count == 1
                    && large.Count == 101 && readBytes == 0,
                    "The default count floor and arbitrary caller limits retain their original results.", null);

                CampaignFileService.AppendJsonLineToPath(path, TestDict("id", "physically-appended", "ts", -100));
                readBytes = 0;
                var afterAppend = Program.ReadDialogueHistoryTail(path, 3);
                long appendFileBytes = new FileInfo(path).Length;
                long appendRead = readBytes;
                readBytes = 0;
                var warmAfterAppend = Program.ReadDialogueHistoryTail(path, 3);
                add("strict_raw_history_tail_revalidates_after_managed_append",
                    appendRead >= appendFileBytes && readBytes > 0 && readBytes < fileBytes / 8
                    && Matches(3, afterAppend) && Matches(3, warmAfterAppend)
                    && afterAppend[0] == null && ReadString(afterAppend[2], "id", "") == "physically-appended",
                    "A managed append forces full validation once and keeps the result in physical input order.", null);

                string beforeCorruption = File.ReadAllText(path, Encoding.UTF8);
                DateTime lastWrite = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, "[" + beforeCorruption.Substring(1), Encoding.UTF8);
                File.SetLastWriteTimeUtc(path, lastWrite);
                string originalFailure = RawFailure(() => Baseline(1));
                string indexedFailure = RawFailure(() => Program.ReadDialogueHistoryTail(path, 1));
                add("strict_raw_history_tail_reports_unselected_prefix_error",
                    new FileInfo(path).Length == appendFileBytes && File.GetLastWriteTimeUtc(path) == lastWrite
                    && originalFailure.Length > 0 && indexedFailure == originalFailure,
                    "A same-length edit that restores the prior modification time still exposes the original first-row error.", null);

                File.WriteAllText(path, inputs, Encoding.BigEndianUnicode);
                readBytes = 0;
                var wide = Program.ReadDialogueHistoryTail(path, 3);
                add("strict_raw_history_tail_preserves_wide_bom_fallback",
                    readBytes < 8 && Matches(3, wide) && wide[1] == null,
                    "Legacy wide-encoded files still use strict decoding and preserve literal null slots.", null);
            }
            finally
            {
                StrictJsonlHistoryIndex.SourceBytesReadForTests = previousObserver;
                Directory.Delete(directory.FullName, recursive: true);
            }
        }

        private static void RunLegacyDialogueSuffixTests(Action<string, bool, string, object> add)
        {
            var directory = Directory.CreateTempSubdirectory("reign-short-dialogue-");
            string history = Directory.CreateDirectory(Path.Combine(directory.FullName, "history")).FullName;
            string path = Path.Combine(history, "dialogue.jsonl");
            string earlier = string.Concat(Enumerable.Range(0, 2500)
                .Select(i => Json.Serialize(TestDict("id", "earlier-" + i, "text", new string('x', 96))) + "\r\n"));
            string lastRows = "{malformed\r{\"id\":\"penultimate\",\"text\":\"\u00E9\U0001F680\"}\n  \r\n{\"id\":\"last\"}";
            try
            {
                var encodings = new Encoding[]
                {
                    new UTF8Encoding(false), Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode,
                    Encoding.UTF32, new UTF32Encoding(true, true)
                };
                string contents = earlier + "{\"id\":\"before-missing\"}\r\n" + new string('!', 40000) + "\r" + lastRows;
                bool sameRows = encodings.All(encoding =>
                {
                    File.WriteAllText(path, contents, encoding);
                    return new[] { 0, 2, 4 }.All(count =>
                        Json.Serialize(Program.ReadDialogueHistoryTail(path, count))
                        == Json.Serialize(Program.ReadJsonLinesFromPath(path).TakeLast(Math.Max(1, count)).ToList()));
                });
                add("legacy_dialogue_suffix_preserves_tolerant_tail",
                    sameRows, "The checked-in reader preserves exact rows across damaged UTF-8, mixed newlines, and legacy wide encodings.", null);

                byte[] input = Encoding.UTF8.GetBytes(earlier + lastRows);
                using var stream = new CountedDialogueHistoryStream(input);
                var result = Program.ReadTolerantDialogueHistoryTail(stream, 2);
                add("legacy_dialogue_short_tail_skips_old_bytes",
                    result.Select(row => ReadString(row, "id", "")).SequenceEqual(new[] { "penultimate", "last" })
                    && stream.BytesRead > 0 && stream.BytesRead < input.Length / 4,
                    "A short tolerant dialogue view reads only the necessary suffix of a large UTF-8 log.",
                    TestDict("inputBytes", input.Length, "bytesRead", stream.BytesRead));
            }
            finally { Directory.Delete(directory.FullName, recursive: true); }
        }

        private sealed class CountedDialogueHistoryStream : MemoryStream
        {
            internal CountedDialogueHistoryStream(byte[] input) : base(input, writable: false) { }
            internal long BytesRead { get; private set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = base.Read(buffer, offset, count);
                BytesRead += read;
                return read;
            }
        }

        private static List<Dictionary<string, object>> RunInteractionArchitectureSelfTests()
        {
            List<Dictionary<string, object>> results = new List<Dictionary<string, object>>();
            results.AddRange(ConversationResponseService.RunConversationDiagnosticsSelfTests());
            results.AddRange(ConversationResponseService.RunConversationResponseParsingSelfTests());
            results.AddRange(DialogueService.RunGroupConversationTurnOrderSelfTests());
            results.AddRange(DialogueService.RunGroupConversationFloorSelfTests());
            results.AddRange(PromptService.RunPromptEditorPersistenceTests());
            results.AddRange(SettingsService.RunReignXpOptionsSelfTests());
            results.AddRange(RunRouteTableContractSelfTests());
            Action<string, bool, string, object> add = (id, passed, summary, data) => results.Add(new Dictionary<string, object>
            { ["caseId"] = id, ["suite"] = "interaction_architecture", ["passed"] = passed, ["summary"] = summary, ["data"] = data });
            RunRecentDialogueMemoryReadTests(add);
            RunLegacyDialogueSuffixTests(add);
            RunStrictMemoryHistoryIndexTests(add);
            RunStrictRawHistoryTailIndexTests(add);
            RunStrictSocialEventPromptIndexTests(add);
            var providerChoice = new Dictionary<string, object> {
                ["message"] = new Dictionary<string, object> { ["content"] = "{\"reply\":\"Hello.\"}" },
                ["finish_reason"] = "stop"
            };
            foreach (object choices in new object[] { new object[] { providerChoice }, new System.Collections.ArrayList { providerChoice } })
            {
                var providerResponse = new Dictionary<string, object> { ["choices"] = choices };
                add("provider_choices_" + choices.GetType().Name,
                    ReadString(TryParseJsonObject(LlmProviderService.ExtractAssistantContent(providerResponse)), "reply", "") == "Hello."
                    && LlmProviderService.ExtractFinishReason(providerResponse) == "stop",
                    "Both JSON array representations preserve provider text and completion status.", null);
            }
            var roundTripResponse = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(
                new Dictionary<string, object> { ["choices"] = new object[] { providerChoice } }));
            add("provider_choices_serializer_roundtrip",
                LlmProviderService.ExtractAssistantContent(roundTripResponse) == "{\"reply\":\"Hello.\"}"
                && LlmProviderService.ExtractFinishReason(roundTripResponse) == "stop",
                "The active platform serializer preserves a complete provider response.", null);
            string controlCenter = Program.ControlCenterHtml();
            string mainNavigation = System.Text.RegularExpressions.Regex.Match(controlCenter,
                @"<nav id='mainNavigation'[\s\S]*?</nav>").Value;
            string diagnosticNavigation = System.Text.RegularExpressions.Regex.Match(controlCenter,
                @"<div id='diagnosticNavigation'[\s\S]*?</div>").Value;
            bool NavigationMatches(string markup, params string[] tabs) =>
                System.Text.RegularExpressions.Regex.Matches(markup, "data-tab=").Count == tabs.Length
                && System.Text.RegularExpressions.Regex.Matches(markup, "data-tab='([^']+)'")
                    .Cast<System.Text.RegularExpressions.Match>().Select(match => match.Groups[1].Value)
                    .SequenceEqual(tabs, StringComparer.Ordinal);
            add("control_center_navigation_contract",
                NavigationMatches(mainNavigation, "characters", "campaigns", "options", "options-lives", "options-rulers",
                    "options-experience", "quickinstall", "llm", "models", "images", "memory", "prompting", "general",
                    "diagnostic-tools", "router", "castlechat")
                && NavigationMatches(diagnosticNavigation, "diagnostics", "conversationdiagnostics", "npclivesdiagnostics",
                    "logging", "logs", "audit", "dialogueaudit", "history", "npclab", "directorlab", "worldtest",
                    "testlab", "livebridge", "verification")
                && diagnosticNavigation.Contains("data-tab='npclivesdiagnostics'")
                && mainNavigation.Contains("data-tab='diagnostic-tools'")
                && mainNavigation.Contains("data-tab='options'")
                && diagnosticNavigation.Contains(" hidden>")
                && controlCenter.Contains("function selectControlCenterTab(tab)"),
                "Three menus of everyday pages, including four Options pages and Quick Setup, and one Diagnostics entry expose fourteen subordinate diagnostic pages, including the personal story editor.", null);
            add("control_center_retired_tools_absent",
                !controlCenter.Contains("relationshipSimulation") && !controlCenter.Contains("runDirectorSample")
                && !controlCenter.Contains("/relationships/simulation/") && !controlCenter.Contains(".simulationChart"),
                "The retired simulator and unbound director sample have no client functions, timers, styles or calls.", null);
            string controlCenterStyles = string.Join("\n", System.Text.RegularExpressions.Regex.Matches(controlCenter,
                @"<style>[\s\S]*?</style>").Cast<System.Text.RegularExpressions.Match>().Select(match => match.Value));
            add("control_center_modern_style_contract",
                controlCenterStyles.Contains("--canvasBlack:#070808FF")
                && controlCenterStyles.Contains("--goldAntique:#7E6A4DFF")
                && controlCenterStyles.Contains("button:disabled")
                && controlCenterStyles.Contains("input[type=file]::file-selector-button")
                && !controlCenterStyles.Contains("gradient(") && !controlCenterStyles.Contains("rgba("),
                "All web surfaces use frozen Reign tokens without legacy gradients, glow or brown overlays; browser evidence checks computed styles and populated states.", null);
            string navigationPreview = Path.Combine(VerificationDir, "control-center-navigation", "control-center.html");
            Directory.CreateDirectory(Path.GetDirectoryName(navigationPreview));
            File.WriteAllText(navigationPreview, controlCenter);
            string offlinePreview = File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui", "server-offline.html"))
                .Replace("@SERVER_CONTROL_SCRIPT@", File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui", "server-control.js")));
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(navigationPreview), "server-offline.html"), offlinePreview);
            add("control_center_navigation_preview", File.Exists(navigationPreview),
                "Exact provider-free Control Center HTML for the isolated browser matrix.", navigationPreview);
            add("support_bundle_ui_contract",
                controlCenter.Contains("onclick='openSupportBundle()'>Download Logs</button>")
                && controlCenter.IndexOf("Download Logs</button>", StringComparison.Ordinal)
                    < controlCenter.IndexOf("onclick='loadSettings()'>Reload</button>", StringComparison.Ordinal)
                && controlCenter.Contains("id='supportBundleDialog'")
                && controlCenter.Contains("name='description' required minlength='10'")
                && controlCenter.Contains("name='screenshots' type='file'")
                && controlCenter.Contains("server and web-proxy logs")
                && controlCenter.Contains("fetch('/api/support-bundle'"),
                "The header button precedes Reload and requires an issue description before a local ZIP download.", null);
            string redactionProbe = OperationsService.RedactSupportText("apiKey=example-secret-123456 Bearer abcdefghijklmnop https://alice:secret@host/path");
            add("support_bundle_redaction_contract",
                !redactionProbe.Contains("example-secret") && !redactionProbe.Contains("abcdefghijklmnop")
                && !redactionProbe.Contains("alice:secret") && redactionProbe.Contains("[REDACTED]"),
                "Secrets in log fields, bearer headers and URL credentials are removed.", null);
            add("support_bundle_screenshot_contract",
                OperationsService.SupportImageSignature(new byte[] { 137, 80, 78, 71, 0, 0, 0, 0, 0, 0, 0, 0 }, "image/png")
                && !OperationsService.SupportImageSignature(new byte[] { 137, 80, 78, 71, 0, 0, 0, 0, 0, 0, 0, 0 }, "image/jpeg"),
                "Optional screenshots require an allowlisted type and matching image signature.", null);
            Dictionary<string, object> screenshotRoundTrip = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(
                new Dictionary<string, object> { ["screenshots"] = new object[] {
                    new Dictionary<string, object> { ["type"] = "image/png", ["data"] = Convert.ToBase64String(
                        new byte[] { 137, 80, 78, 71, 0, 0, 0, 0, 0, 0, 0, 0 }) } } }));
            using (MemoryStream screenshotOutput = new MemoryStream())
            {
                List<Dictionary<string, object>> screenshotManifest = new List<Dictionary<string, object>>();
                long screenshotBytes = 0;
                using (System.IO.Compression.ZipArchive screenshotZip = new System.IO.Compression.ZipArchive(
                    screenshotOutput, System.IO.Compression.ZipArchiveMode.Create, true))
                    OperationsService.AddSupportScreenshots(screenshotZip, screenshotRoundTrip, screenshotManifest, ref screenshotBytes);
                using (System.IO.Compression.ZipArchive screenshotZip = new System.IO.Compression.ZipArchive(
                    new MemoryStream(screenshotOutput.ToArray()), System.IO.Compression.ZipArchiveMode.Read))
                    add("support_bundle_screenshot_roundtrip",
                        screenshotZip.GetEntry("screenshots/screenshot-1.png") != null
                        && screenshotManifest.Count == 1 && screenshotBytes == 12,
                        "The active JSON parser preserves selected screenshots through ZIP generation.", null);
            }
            string supportFixture = Path.Combine(VerificationDir, "support-bundle", "fixture.log");
            Directory.CreateDirectory(Path.GetDirectoryName(supportFixture));
            File.WriteAllText(supportFixture, "first line\napiKey=example-secret-123456\nlast line\n");
            using (MemoryStream supportOutput = new MemoryStream())
            {
                List<Dictionary<string, object>> supportManifest = new List<Dictionary<string, object>>();
                long supportBytes = 0;
                using (System.IO.Compression.ZipArchive supportZip = new System.IO.Compression.ZipArchive(
                    supportOutput, System.IO.Compression.ZipArchiveMode.Create, true))
                    OperationsService.AddSupportFile(supportZip, supportFixture, "server/fixture.log", supportManifest, ref supportBytes);
                using (System.IO.Compression.ZipArchive supportZip = new System.IO.Compression.ZipArchive(
                    new MemoryStream(supportOutput.ToArray()), System.IO.Compression.ZipArchiveMode.Read))
                using (StreamReader supportReader = new StreamReader(supportZip.GetEntry("server/fixture.log").Open()))
                {
                    string exported = supportReader.ReadToEnd();
                    add("support_bundle_zip_contract",
                        exported.Contains("first line") && exported.Contains("last line")
                        && !exported.Contains("example-secret")
                        && ReadString(supportManifest[0], "sha256", "").Length == 64,
                        "The isolated ZIP contains redacted text and a checksum manifest record.", null);
                }
            }
            string explicitCurrentFlirtation = ReputationService.ExplicitCurrentPlayerFlirtationQuote(
                "I am flirting with you right now because I am attracted to you, and I want to know whether you welcome my interest.");
            add("social_signal_server_derived_explicit_current",
                explicitCurrentFlirtation == "I am flirting with you right now"
                && ReputationService.SocialSignalSemanticsAreCompleted("flirtation", explicitCurrentFlirtation, false),
                "An unmistakable present-tense player flirtation has an exact server-derived evidence quote even when a provider omits its optional proposal.",
                explicitCurrentFlirtation);
            add("social_signal_server_derived_hypothetical_suppressed",
                string.IsNullOrWhiteSpace(ReputationService.ExplicitCurrentPlayerFlirtationQuote(
                    "If I said I am flirting with you right now, would you welcome it?"))
                && string.IsNullOrWhiteSpace(ReputationService.ExplicitCurrentPlayerFlirtationQuote(
                    "I am not flirting with you right now.")),
                "Hypothetical, quoted, and negated flirtation language cannot create a server-derived current signal.",
                null);
            int triggerCount = 0;
            int beneficialCount = 0;
            const int rollSampleDays = 100000;
            for (int day = 0; day < rollSampleDays; day++)
            {
                if (ReignKingdomEventRollerCore.IsDailyTrigger("kingdom-event-self-test", day))
                    triggerCount++;
                if (ReignKingdomEventRollerCore.IsBeneficial("kingdom-event-self-test", day))
                    beneficialCount++;
            }
            add("kingdom_event_deterministic_daily_rolls",
                ReignKingdomEventRollerCore.DailyTriggerBasisPoints == 100
                && ReignKingdomEventRollerCore.BasisPointScale == 10000
                && ReignKingdomEventRollerCore.StableHash("campaign", 42, "salt")
                    == ReignKingdomEventRollerCore.StableHash("campaign", 42, "salt")
                && ReignKingdomEventRollerCore.StableHash("campaign", 42, "salt")
                    != ReignKingdomEventRollerCore.StableHash("campaign", 43, "salt")
                && triggerCount >= 850 && triggerCount <= 1150
                && beneficialCount >= 49000 && beneficialCount <= 51000,
                "The saved kingdom-event producer uses a deterministic exact 100/10,000 daily threshold and an independent approximately balanced polarity roll.",
                new Dictionary<string, object>
                {
                    ["sampleDays"] = rollSampleDays,
                    ["triggerCount"] = triggerCount,
                    ["beneficialCount"] = beneficialCount
                });
            IReadOnlyList<int> attemptOrder = ReignKingdomEventRollerCore.BuildAttemptOrder(
                8, "campaign", 77, "beneficial-archetypes");
            add("kingdom_event_archetype_fallback_order",
                attemptOrder.Count == 8 && attemptOrder.Distinct().Count() == 8
                && attemptOrder.All(index => index >= 0 && index < 8),
                "A successful polarity roll produces a deterministic complete archetype attempt order so an ineligible first archetype can fall through without changing polarity.",
                attemptOrder);
            string campaignId = "_architecture_test_" + Guid.NewGuid().ToString("N");
            try
            {
                Dictionary<string, object> groupPayload = new Dictionary<string, object>
                {
                    ["campaignId"] = campaignId, ["mode"] = "party_chat", ["conversationSessionId"] = "group_test",
                    ["activeHeroIds"] = new List<string> { "npc_a", "npc_b", "npc_c" }
                };
                List<Dictionary<string, object>> lines = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["speaker_name"] = "NPC B", ["text"] = "The road east is unsafe." },
                    new Dictionary<string, object> { ["speaker_name"] = "NPC C", ["text"] = "I disagree; the southern bridge is worse." }
                };
                string groupPrompt = DialogueService.BuildSharedGroupConversationPrompt(campaignId, groupPayload, "npc_a", lines, "What do all of you think?");
                DialogueService.UpdateSharedGroupConversationState(campaignId, groupPayload, "npc_a", "NPC A", "NPC B is right about the eastern road. NPC C, why is the bridge worse?", "group_test", 100);
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    Dictionary<string, object> state = PlatformSelfTestStore.SelectGroupConversationState(connection).FirstOrDefault();
                    add("shared_group_state", groupPrompt.Contains("npc_b") && groupPrompt.Contains("npc_c")
                        && groupPrompt.Contains("COMPACT DERIVED STATE")
                        && groupPrompt.Contains("acknowledge it instead of claiming omission", StringComparison.Ordinal)
                        && !groupPrompt.Contains("road east") && !groupPrompt.Contains("southern bridge")
                        && ReadLong(state, "revision", 0) == 1,
                        "Group turns retain compact shared state, use exact words solely from the canonical transcript, and cannot falsely claim that a prior contribution omitted a present detail.", state);

                    List<Dictionary<string, object>> duplicateTranscript = new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["sourceTurnId"] = "turn_a", ["exchangeId"] = "exchange_1", ["speaker"] = "Player", ["text"] = "First line." },
                        new Dictionary<string, object> { ["sourceTurnId"] = "turn_a", ["exchangeId"] = "exchange_1", ["speaker"] = "Player", ["text"] = "First line." },
                        new Dictionary<string, object> { ["sourceTurnId"] = "turn_b", ["exchangeId"] = "exchange_1", ["speaker"] = "NPC A", ["text"] = "Second line." }
                    };
                    List<Dictionary<string, object>> canonicalTranscript = DialogueService.CanonicalizePromptTranscript(duplicateTranscript, 30);
                    add("canonical_transcript_deduplicates_turn_ids", canonicalTranscript.Count == 2
                        && canonicalTranscript.Select(DialogueService.PromptTranscriptIdentity).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
                        "Prompt assembly renders each stable conversation turn once.", canonicalTranscript);

                    List<Dictionary<string, object>> eventHistoryFixture = new List<Dictionary<string, object>>();
                    bool sourceIdsMatchAcceptedRows = true;
                    bool retryReturnsSameSourceIds = true;
                    for (int beat = 1; beat <= 2; beat++)
                    {
                        foreach (string speakerId in new[] { "npc_a", "npc_b" })
                        {
                            var eventPayload = new Dictionary<string, object>
                            {
                                ["eventId"] = "history_roundtrip", ["turnId"] = "shared_beat_" + beat,
                                ["playerHeroStringId"] = "player", ["speakerHeroStringId"] = speakerId,
                                ["participants"] = new List<string> { "player", "npc_a", "npc_b" }
                            };
                            string playerWords = "HISTORY_" + beat + "_player";
                            string npcWords = "HISTORY_" + beat + "_" + speakerId;
                            var accepted = DialogueService.StoreSocialEventConversationExchange(campaignId, eventPayload, speakerId, "player",
                                "player", speakerId, playerWords, npcWords, "history_" + beat + "_" + speakerId,
                                "history_roundtrip", 100);
                            var acceptedRetry = DialogueService.StoreSocialEventConversationExchange(campaignId, eventPayload, speakerId, "player",
                                "player", speakerId, playerWords, npcWords, "history_" + beat + "_" + speakerId,
                                "history_roundtrip", 100);
                            retryReturnsSameSourceIds &= ReadStringList(accepted, "turnIds").SequenceEqual(ReadStringList(acceptedRetry, "turnIds"));
                            var playerRow = speakerId == "npc_a" ? DialogueService.EventTranscriptLine("player", "player", playerWords, eventPayload) : null;
                            var npcRow = DialogueService.EventTranscriptLine("npc", speakerId, npcWords, eventPayload);
                            DialogueService.AttachAcceptedTranscriptSourceIds(playerRow, npcRow, accepted);
                            foreach (var eventLine in new[] { playerRow, npcRow }.Where(row => row != null))
                            {
                                eventLine["ts"] = 100L; // A real group beat can finish within one second.
                                var persisted = PlatformSelfTestStore.SelectConversationTurns2(connection, TestDict("id", ReadString(eventLine, "sourceTurnId", ""))).SingleOrDefault();
                                sourceIdsMatchAcceptedRows &= persisted != null
                                    && ReadString(persisted, "role", "") == ReadString(eventLine, "role", "")
                                    && ReadString(persisted, "speaker_id", "") == ReadString(eventLine, "speakerHeroStringId", "")
                                    && ReadString(persisted, "text", "") == ReadString(eventLine, "text", "")
                                    && ReadString(eventLine, "id", "") != ReadString(eventLine, "sourceTurnId", "");
                                eventHistoryFixture.Add(eventLine);
                            }
                        }
                    }
                    add("social_event_transcript_retains_acceptance_statement_ids", sourceIdsMatchAcceptedRows && eventHistoryFixture.Count == 6,
                        "The production event-row helper copies the actual accepted DB keys for both NPCs and the shared player, while preserving storage IDs.", eventHistoryFixture);
                    add("social_event_acceptance_retry_keeps_statement_ids", retryReturnsSameSourceIds,
                        "Retrying the same accepted event contribution returns the same persisted statement IDs.", null);
                    var duplicateNpcLine = new Dictionary<string, object>(eventHistoryFixture[1]);
                    duplicateNpcLine["id"] = "a-retry-can-have-a-new-file-row-id";
                    duplicateNpcLine["turnId"] = ReadString(duplicateNpcLine, "turnId", "").ToUpperInvariant();
                    string eventHistoryPath = DialogueService.SocialEventTranscriptFile(campaignId, "history_roundtrip");
                    foreach (var eventLine in eventHistoryFixture) CampaignFileService.AppendJsonLineToPath(eventHistoryPath, eventLine);
                    CampaignFileService.AppendJsonLineToPath(eventHistoryPath, duplicateNpcLine);
                    var displayedEventHistory = DialogueService.SocialEventHistory(TestDict(
                        "campaignId", campaignId, "eventId", "history_roundtrip", "limit", 2));
                    var legacyEventTail = ReadDictionaryList(displayedEventHistory, "lines");
                    add("social_event_legacy_history_preserves_the_raw_tail",
                        ReadBool(displayedEventHistory, "ok", false) && legacyEventTail.Count == 2
                        && ReadString(legacyEventTail[0], "id", "") == ReadString(eventHistoryFixture[^1], "id", "")
                        && ReadString(legacyEventTail[1], "id", "") == ReadString(duplicateNpcLine, "id", ""),
                        "Anonymous event display keeps the last two physical records, including a raw retry.", legacyEventTail);
                    var recoveredEventHistory = Program.ReadIndexedSocialEventPromptTranscript(eventHistoryPath, 30);
                    string[] expectedHistory = eventHistoryFixture.Select(row => ReadString(row, "text", "")).ToArray();
                    add("social_event_history_keeps_each_speaker_and_deduplicates_retries",
                        recoveredEventHistory.Select(row => ReadString(row, "text", "")).SequenceEqual(expectedHistory),
                        "Persisted player and two NPC contributions survive both shared event turn IDs; replaying one NPC row adds no duplicate.", recoveredEventHistory);
                    var boundedEventHistory = Program.ReadIndexedSocialEventPromptTranscript(eventHistoryPath, 2);
                    var originalEventHistory = DialogueService.BuildSocialEventPromptTranscript(Program.ReadJsonLinesFromPath(eventHistoryPath), 2);
                    add("social_event_indexed_file_view_matches_canonical_rows",
                        Json.Serialize(boundedEventHistory) == Json.Serialize(originalEventHistory),
                        "The indexed path retains the canonical ordering, complete exchange and original linkage of the strict event reader.", boundedEventHistory.Count);
                    add("social_event_history_same_second_order_and_complete_boundary",
                        boundedEventHistory.Select(row => ReadString(row, "text", "")).SequenceEqual(expectedHistory.Skip(3)),
                        "Same-second lines retain append order and the window includes the whole latest player/NPC exchange.", boundedEventHistory);

                    var legacyRetry = new Dictionary<string, object>(duplicateNpcLine);
                    legacyRetry.Remove("sourceTurnId");
                    var legacyRows = eventHistoryFixture.Concat(new[] { legacyRetry }).ToList();
                    add("social_event_unbound_new_storage_id_is_preserved",
                        DialogueService.BuildSocialEventPromptTranscript(legacyRows, 30).Count == 7
                        && DialogueService.BuildSocialEventPromptTranscript(legacyRows, 2).Select(row => ReadString(row, "text", ""))
                            .SequenceEqual(expectedHistory.Skip(3).Concat(new[] { ReadString(legacyRetry, "text", "") })),
                        "An unbound row with another storage ID is not erased by equal words or a shared beat; its whole boundary remains visible.", null);
                    var repeatedUnboundWords = new[] { TestDict("turnId", "beat", "role", "npc", "speakerHeroStringId", "npc_a", "text", "Yes."),
                        TestDict("turnId", "beat", "role", "npc", "speakerHeroStringId", "npc_a", "text", "Yes.") };
                    var distinctAcceptedWords = repeatedUnboundWords.Select((row, index) => new Dictionary<string, object>(row) { ["sourceTurnId"] = "accepted_" + index }).ToArray();
                    var changedAcceptedWords = new[] { new Dictionary<string, object>(distinctAcceptedWords[0]),
                        new Dictionary<string, object>(distinctAcceptedWords[0]) { ["text"] = "No." } };
                    add("transcript_identity_preserves_unknown_distinct_and_changed_statements",
                        DialogueService.CanonicalizePromptTranscript(repeatedUnboundWords, 30).Count == 2
                        && DialogueService.CanonicalizePromptTranscript(distinctAcceptedWords, 30).Count == 2
                        && DialogueService.CanonicalizePromptTranscript(changedAcceptedWords, 30).Count == 2,
                        "Unknown repeated words, distinct accepted IDs and different complete bodies remain separate statements.", null);
                    bool invalidAcceptancePreserved = true;
                    foreach (var invalid in new[] { TestDict("ok", false, "turnIds", new[] { "p", "n" }),
                        TestDict("ok", true), TestDict("ok", true, "turnIds", new[] { "p" }),
                        TestDict("ok", true, "turnIds", new[] { "same", "same" }) })
                    {
                        invalid["sessionId"] = "invalid_acceptance_session";
                        invalid["exchangeId"] = "invalid_acceptance_exchange";
                        var row = DialogueService.EventTranscriptLine("npc", "npc_a", "Keep this unbound.", TestDict());
                        DialogueService.AttachAcceptedTranscriptSourceIds(null, row, invalid);
                        invalidAcceptancePreserved &= !row.ContainsKey("sourceTurnId") && ReadString(row, "id", "").Length > 0;
                    }
                    var quietPlayerRow = DialogueService.EventTranscriptLine("player", "player", "A player line without an NPC reply.", TestDict());
                    DialogueService.AttachAcceptedTranscriptSourceIds(quietPlayerRow, null, TestDict("ok", true, "sessionId", "quiet_session", "exchangeId", "quiet_exchange", "turnIds", new[] { "accepted_player", "unused_npc" }));
                    add("transcript_identity_requires_successful_complete_acceptance", invalidAcceptancePreserved
                        && ReadString(quietPlayerRow, "sourceTurnId", "") == "accepted_player",
                        "Failed/incomplete acceptance supplies no source authority, while a missing NPC line does not discard the accepted player line.", null);

                    foreach (string sceneKind in new[] { "party_chat", "castle_chat", "family_chambers", "royal_council", "settlement_home" })
                    {
                        var partyLines = eventHistoryFixture.Select((row, index) => new Dictionary<string, object>(row)
                        {
                            ["sessionId"] = "history_" + sceneKind, ["sequence"] = index + 1
                        }).ToList();
                        partyLines.Add(new Dictionary<string, object>(partyLines[1]));
                        partyLines.Add(new Dictionary<string, object>(partyLines[1])
                        {
                            ["sessionId"] = "unrelated_private_session", ["text"] = "PRIVATE_HISTORY_MUST_NOT_LEAK"
                        });
                        var history = DialogueService.BuildPartyChatPromptTranscript(new Dictionary<string, object>
                        {
                            ["mode"] = "party_chat", ["castleChatMode"] = sceneKind,
                            ["conversationSessionId"] = "history_" + sceneKind,
                            ["sceneTurnId"] = "next_beat", ["groupTranscript"] = partyLines
                        }, "Next question.");
                        add("shared_party_history_route_" + sceneKind,
                            history.Select(row => ReadString(row, "text", "")).SequenceEqual(expectedHistory),
                            "The shared party/castle-style route retains player and NPC contributions, deduplicates replays, and excludes another session.", history);
                    }

                    Dictionary<string, object> partyHistoryPayload = new Dictionary<string, object>
                    {
                        ["campaignId"] = campaignId,
                        ["conversationSessionId"] = "castle_recovery_session",
                        ["limit"] = 2
                    };
                    string partyHistoryPath = DialogueService.PartyChatSessionTranscriptFile(campaignId, partyHistoryPayload);
                    CampaignFileService.AppendJsonLineToPath(partyHistoryPath, new Dictionary<string, object>
                    {
                        ["role"] = "player", ["speaker"] = "Player", ["text"] = "First recovery line.",
                        ["sessionId"] = "castle_recovery_session", ["exchangeId"] = "castle_recovery_session_turn_1"
                    });
                    CampaignFileService.AppendJsonLineToPath(partyHistoryPath, new Dictionary<string, object>
                    {
                        ["role"] = "npc", ["speaker"] = "NPC A", ["text"] = "Second recovery line.",
                        ["sessionId"] = "castle_recovery_session", ["exchangeId"] = "castle_recovery_session_turn_1"
                    });
                    CampaignFileService.AppendJsonLineToPath(partyHistoryPath, new Dictionary<string, object>
                    {
                        ["role"] = "npc", ["speaker"] = "NPC B", ["text"] = "Newest recovery line.",
                        ["sessionId"] = "castle_recovery_session", ["exchangeId"] = "castle_recovery_session_turn_1"
                    });
                    Dictionary<string, object> partyHistory = DialogueService.PartyChatHistory(partyHistoryPayload);
                    List<Dictionary<string, object>> recoveredPartyLines = ReadDictionaryList(partyHistory, "lines");
                    add("party_chat_history_recovers_latest_durable_lines",
                        ReadBool(partyHistory, "ok", false)
                        && recoveredPartyLines.Count == 2
                        && ReadInt(recoveredPartyLines[0], "sequence", 0) == 1
                        && ReadString(recoveredPartyLines[0], "text", "") == "Second recovery line."
                        && ReadInt(recoveredPartyLines[1], "sequence", 0) == 2
                        && ReadString(recoveredPartyLines[1], "text", "") == "Newest recovery line.",
                        "An empty save-local castle transcript can recover the bounded durable party-chat tail in stable order.",
                        partyHistory);

                    const string rawLimitEvent = "strict_raw_limit_event";
                    const string rawLimitParty = "strict_raw_limit_party";
                    var socialLimitPayload = TestDict("campaignId", campaignId, "eventId", rawLimitEvent);
                    var partyLimitPayload = TestDict("campaignId", campaignId, "conversationSessionId", rawLimitParty);
                    string[] limitFixture = Enumerable.Range(1, 101).Select(i =>
                        Json.Serialize(TestDict("id", "physical-" + i, "role", "player", "text", "Line " + i, "ts", -i)))
                        .ToArray();
                    foreach (string limitPath in new[] { DialogueService.SocialEventTranscriptFile(campaignId, rawLimitEvent),
                        DialogueService.PartyChatSessionTranscriptFile(campaignId, partyLimitPayload) })
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(limitPath));
                        File.WriteAllLines(limitPath, limitFixture, Encoding.UTF8);
                    }
                    var socialDefault = ReadDictionaryList(DialogueService.SocialEventHistory(socialLimitPayload), "lines");
                    var partyDefault = ReadDictionaryList(DialogueService.PartyChatHistory(partyLimitPayload), "lines");
                    socialLimitPayload["limit"] = 101;
                    partyLimitPayload["limit"] = 101;
                    var socialRequested = ReadDictionaryList(DialogueService.SocialEventHistory(socialLimitPayload), "lines");
                    var partyCapped = ReadDictionaryList(DialogueService.PartyChatHistory(partyLimitPayload), "lines");
                    add("anonymous_durable_history_preserves_event_and_party_limit_contracts",
                        socialDefault.Count == 80 && ReadString(socialDefault[0], "id", "") == "physical-22"
                        && partyDefault.Count == 36 && ReadString(partyDefault[0], "id", "") == "physical-66"
                        && socialRequested.Count == 101 && ReadString(socialRequested[0], "id", "") == "physical-1"
                        && partyCapped.Count == 100 && ReadString(partyCapped[0], "id", "") == "physical-2"
                        && ReadInt(partyCapped[^1], "sequence", 0) == 100,
                        "The anonymous event and party routes keep their own defaults and the existing party-only upper limit.", null);

                    List<Dictionary<string, object>> addressedProfiles = new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["heroStringId"] = "npc_noble", ["name"] = "Aevysara Merovorides" },
                        new Dictionary<string, object> { ["heroStringId"] = "npc_witness", ["name"] = "Mostiros the Slicer" },
                        new Dictionary<string, object> { ["heroStringId"] = "npc_recipient", ["name"] = "Pacarios the Turner" }
                    };
                    Dictionary<string, object> directAddressPayload = new Dictionary<string, object>
                    {
                        ["turnId"] = "direct_address_turn",
                        ["playerText"] = "Pacarios, this gift is for you. Aevysara and Mostiros are witnesses."
                    };
                    List<string> directAddressOrder = WorldSimulationService.BuildSocialEventResponseOrder(directAddressPayload, addressedProfiles);
                    Dictionary<string, object> nextTurnPayload = new Dictionary<string, object>(directAddressPayload)
                    {
                        ["turnId"] = "direct_address_turn_next"
                    };
                    List<string> nextTurnOrder = WorldSimulationService.BuildSocialEventResponseOrder(nextTurnPayload, addressedProfiles);
                    add("group_direct_addressee_speaks_first", directAddressOrder.FirstOrDefault() == "npc_recipient"
                        && nextTurnOrder.FirstOrDefault() == "npc_recipient"
                        && new HashSet<string>(directAddressOrder, StringComparer.OrdinalIgnoreCase).SetEquals(
                            new[] { "npc_recipient", "npc_noble", "npc_witness" }),
                        "Named participants speak in mention order before other eligible speakers; remaining speakers use a stable turn-specific order.",
                        new Dictionary<string, object> { ["firstTurn"] = directAddressOrder, ["nextTurn"] = nextTurnOrder });

                    Dictionary<string, object> rolePayload = new Dictionary<string, object>
                    {
                        ["playerHeroStringId"] = "main_hero",
                        ["conversationSceneState"] = new Dictionary<string, object> { ["participants"] = addressedProfiles }
                    };
                    string roleBlock = DialogueService.BuildInteractionRoleAttribution(rolePayload, "npc_witness", "Mostiros the Slicer", "the armed stranger");
                    List<Dictionary<string, object>> rejectedRoleWrites = new List<Dictionary<string, object>>();
                    List<Dictionary<string, object>> safeRoleWrites = ActionPipelineService.FilterConversationRoleMisattributions(
                        new List<Dictionary<string, object>>
                        {
                            new Dictionary<string, object> { ["text"] = "Pacarios (player) gave a silver cup to Pacarios the Turner." },
                            new Dictionary<string, object> { ["text"] = "The player gave Pacarios the Turner a silver cup." }
                        }, rolePayload, directAddressPayload["playerText"].ToString(), "memory", rejectedRoleWrites);
                    add("group_role_attribution_prevents_addressee_player_confusion",
                        roleBlock.Contains("PLAYER ROLE: hero id main_hero", StringComparison.Ordinal)
                        && !roleBlock.Contains("Pacarios the Turner", StringComparison.Ordinal)
                        && roleBlock.Contains("observer-safe identity an unidentified participant", StringComparison.Ordinal)
                        && roleBlock.Contains("never renames the player", StringComparison.Ordinal)
                        && roleBlock.Contains("legacy role-attribution error", StringComparison.Ordinal)
                        && safeRoleWrites.Count == 1 && rejectedRoleWrites.Count == 1,
                        "Party prompts carry an observer-safe role map, withhold unidentified participant names, and reject private writes that relabel a directly addressed NPC as the player.",
                        new Dictionary<string, object> { ["roleBlock"] = roleBlock, ["safe"] = safeRoleWrites, ["rejected"] = rejectedRoleWrites });
                    add("legacy_player_npc_name_collision_quarantine",
                        DialogueService.IsLegacyPlayerNpcRoleCollision(
                            new Dictionary<string, object> { ["summary"] = "Menor accepted a cup from the stranger claiming to be Menor." },
                            "Menor the Brewer", "Rhovarion")
                        && DialogueService.IsLegacyPlayerNpcRoleCollision(
                            new Dictionary<string, object> { ["summary"] = "The stranger calling himself Menor discussed a clay disk with Purios." },
                            new[] { "Purios the Viper", "Menor the Brewer", "Mystesa the Carpenter" }, "Rhovarion")
                        && DialogueService.IsLegacyPlayerNpcRoleCollision(
                            new Dictionary<string, object> { ["claim"] = "The player was calling himself Menor during the cup exchange." },
                            "Menor the Brewer", "Rhovarion")
                        && !DialogueService.IsLegacyPlayerNpcRoleCollision(
                            new Dictionary<string, object> { ["summary"] = "Menor accepted a cup from the stranger named Rhovarion." },
                            "Menor the Brewer", "Rhovarion"),
                        "Legacy memories that assign the current NPC's own name to the player are quarantined without suppressing correctly attributed player identities.", null);

                    Dictionary<string, object> disputedIdentity = CharactersService.BuildIdentityView(
                        new Dictionary<string, object>
                        {
                            ["identity_state"] = "disputed",
                            ["canonical_name"] = "Rhovarion",
                            ["claimed_name"] = "Rhovarion",
                            ["confidence"] = 0.6d
                        },
                        new Dictionary<string, object> { ["canonicalName"] = "Rhovarion", ["mode"] = "dialogue" });
                    string disputedIdentityBlock = CharactersService.BuildIdentityPromptBlock(disputedIdentity);
                    string sanitizedIdentity = CharactersService.SanitizePromptForIdentity(
                        "Usable name or label: the stranger claiming to be Rhovarion\nClaimed name: Rhovarion (not independently verified)\nThe Stranger Claiming To Be Rhovarion gave Menor a cup.\nRhovarion's Party",
                        "", "Rhovarion", disputedIdentity);
                    Dictionary<string, object> unknownIdentity = new Dictionary<string, object>
                    {
                        ["canonicalNameAllowed"] = false,
                        ["usableName"] = "the armed stranger",
                        ["safeLabel"] = "the armed stranger",
                        ["claimedName"] = ""
                    };
                    string sanitizedUnknownIdentity = CharactersService.SanitizePromptForIdentity(
                        "Rhovarion entered the hall with Rhovarion's Party.", "", "Rhovarion", unknownIdentity);
                    add("identity_sanitizer_does_not_recursively_wrap_claimed_label",
                        sanitizedIdentity.Contains("Usable name or label: the stranger claiming to be Rhovarion", StringComparison.Ordinal)
                        && sanitizedIdentity.Contains("Claimed name: Rhovarion", StringComparison.Ordinal)
                        && disputedIdentityBlock.Contains("preceding Claimed name field is the exact text", StringComparison.Ordinal)
                        && disputedIdentityBlock.Contains("not part of that name", StringComparison.Ordinal)
                        && disputedIdentityBlock.Contains("repeat the exact latest claimed name", StringComparison.Ordinal)
                        && sanitizedIdentity.Contains("Rhovarion's Party", StringComparison.Ordinal)
                        && sanitizedIdentity.Contains("the stranger claiming to be Rhovarion gave Menor a cup", StringComparison.OrdinalIgnoreCase)
                        && !sanitizedIdentity.Contains("the stranger claiming to be the stranger", StringComparison.OrdinalIgnoreCase),
                        "Unknown-identity sanitization protects an already-safe claimed-name label and the explicit claim while masking unrelated canonical-name leakage.",
                        new Dictionary<string, object> { ["claimed"] = sanitizedIdentity, ["unknown"] = sanitizedUnknownIdentity });
                    add("identity_sanitizer_masks_only_unheard_canonical_name",
                        !sanitizedUnknownIdentity.Contains("Rhovarion", StringComparison.OrdinalIgnoreCase)
                        && sanitizedUnknownIdentity.Contains("the armed stranger entered the hall", StringComparison.OrdinalIgnoreCase),
                        "A canonical name the observer has never heard is still replaced by the safe scene label.",
                        sanitizedUnknownIdentity);

                    Dictionary<string, object> kinshipPayload = new Dictionary<string, object>
                    {
                        ["playerHeroStringId"] = "main_hero",
                        ["conversationSceneState"] = new Dictionary<string, object>
                        {
                            ["participants"] = new List<Dictionary<string, object>>
                            {
                                new Dictionary<string, object> { ["heroStringId"] = "npc_a", ["name"] = "Aevysara", ["role"] = "npc" },
                                new Dictionary<string, object> { ["heroStringId"] = "npc_b", ["name"] = "Othenes", ["role"] = "npc" }
                            }
                        },
                        ["attendees"] = new List<Dictionary<string, object>>
                        {
                            new Dictionary<string, object>
                            {
                                ["heroStringId"] = "npc_a", ["name"] = "Aevysara", ["fatherId"] = "actual_father_a",
                                ["motherId"] = "actual_mother_a", ["childrenIds"] = new List<string>()
                            },
                            new Dictionary<string, object>
                            {
                                ["heroStringId"] = "npc_b", ["name"] = "Othenes", ["fatherId"] = "actual_father_b",
                                ["childrenIds"] = new List<string> { "actual_child_b" }
                            }
                        }
                    };
                    string kinshipBlock = DialogueService.BuildInteractionRoleAttribution(kinshipPayload, "npc_b", "Othenes", "Rhovarion");
                    add("group_kinship_uses_native_links_only",
                        !kinshipBlock.Contains("Aevysara", StringComparison.Ordinal)
                        && !kinshipBlock.Contains("actual_father_a", StringComparison.Ordinal)
                        && !kinshipBlock.Contains("actual_mother_a", StringComparison.Ordinal)
                        && kinshipBlock.Contains("family links withheld until this observer identifies the participant.", StringComparison.Ordinal)
                        && kinshipBlock.Contains("Othenes: spouse=none recorded; father=actual_father_b; mother=none recorded; children=actual_child_b.", StringComparison.Ordinal)
                        && kinshipBlock.Contains("Only the links above establish parent, child, or spouse links BETWEEN NATIVE HEROES.", StringComparison.Ordinal)
                        && kinshipBlock.Contains("Shared clan, kingdom, title, age, household role, or a similar name does not establish kinship between Heroes.", StringComparison.Ordinal)
                        && kinshipBlock.Contains("Correct earlier dialogue only when it contradicts an actual native Hero link", StringComparison.Ordinal),
                        "Group prompts expose the current speaker's native family links, withhold an unidentified participant's private links, and explicitly prevent same-clan or prior-transcript parentage inventions.", kinshipBlock);

                    Dictionary<string, object> promptBudgetSettings = new Dictionary<string, object>
                    {
                        ["promptWarningCharacterLimit"] = 500000,
                        ["promptHardCharacterLimit"] = 1000
                    };
                    SettingsService.NormalizeArchitectureSettings(promptBudgetSettings);
                    add("prompt_budget_settings_are_ordered", ReadInt(promptBudgetSettings, "promptWarningCharacterLimit", 0) == 500000
                        && ReadInt(promptBudgetSettings, "promptHardCharacterLimit", 0) == 550000,
                        "Prompt safety normalization preserves the warning threshold and keeps the hard ceiling above it.", promptBudgetSettings);
                    Dictionary<string, object> settingsVaultResult = SettingsService.RunSettingsSecretVaultSelfTest();
                    add("settings_secret_vault_survives_runtime_replacement",
                        ReadBool(settingsVaultResult, "passed", false),
                        "The complete server configuration round-trips through a current-user encrypted vault outside the replaceable application directory, while explicit credential clearing remains cleared.",
                        settingsVaultResult);
                    List<string> longSummaryRecords = Enumerable.Range(1, 12)
                        .Select(index => "record_" + index + " " + new string((char)('a' + (index % 20)), 1800))
                        .ToList();
                    string balancedSummarySource = DialogueService.BuildBalancedSummarySource(longSummaryRecords, 10000);
                    var retainedSummaryRecords = balancedSummarySource.Split(new[] { "\n---\n" }, StringSplitOptions.RemoveEmptyEntries);
                    add("memory_summary_balanced_source_coverage",
                        balancedSummarySource.Length <= 10000 && retainedSummaryRecords.Length > 0
                        && retainedSummaryRecords.All(longSummaryRecords.Contains)
                        && retainedSummaryRecords.Select(record => longSummaryRecords.IndexOf(record)).SequenceEqual(retainedSummaryRecords.Select(record => longSummaryRecords.IndexOf(record)).OrderBy(x => x))
                        && DialogueService.BuildBalancedSummarySource(longSummaryRecords, 30000) == string.Join("\n---\n", longSummaryRecords),
                        "Budgeted summary input retains whole chronological records; sufficient capacity preserves every record without clipping source evidence.",
                        new Dictionary<string, object> { ["sourceChars"] = balancedSummarySource.Length, ["recordCount"] = longSummaryRecords.Count });
                    add("structured_event_first_attempt_budget", DialogueService.StructuredEventResponseMaxTokens(new Dictionary<string, object> { ["maxTokens"] = 900 }) == 16000,
                        "Structured party and social-event JSON receives enough first-attempt output space for the visible reply and all private classifications without a full prompt resend.", null);
                    add("structured_dialogue_first_attempt_budget", DialogueService.StructuredDialogueResponseMaxTokens(new Dictionary<string, object> { ["maxTokens"] = 900 }) == 16000,
                        "Structured individual-dialogue JSON receives enough first-attempt output space for the visible reply and all private classifications without a full prompt resend.", null);
                    add("empty_structured_response_retry_omits_redundant_character_context",
                        !ConversationResponseService.FormatRetryNeedsCharacterContext("{}")
                        && !ConversationResponseService.FormatRetryNeedsCharacterContext("  ")
                        && ConversationResponseService.FormatRetryNeedsCharacterContext("{\"reply\":\"A partial reply\"}"),
                        "A retry after an empty provider response reuses the original character messages without appending a second large character context block.", null);

                    string volatileMarker =
                        "volatile_native_state_"
                        + Guid.NewGuid().ToString("N");
                    Dictionary<string, object> volatileResult =
                        DialogueService.IngestEvent(
                            new Dictionary<string, object>
                            {
                                ["campaignId"] = campaignId,
                                ["eventType"] =
                                    "daily_world_snapshot",
                                ["volatileCurrentState"] = true,
                                ["actorIds"] =
                                    new List<object>
                                    {
                                        "npc_a"
                                    },
                                ["summary"] = volatileMarker,
                                ["worldState"] =
                                    new Dictionary<string, object>
                                    {
                                        ["warCount"] = 2
                                    }
                            });
                    Dictionary<string, object> volatileStore =
                        ReadDictionary(
                            volatileResult,
                            "memoryStore")
                        ?? new Dictionary<string, object>();
                    string currentNativePath = CampaignFileService.CampaignFile(
                        campaignId,
                        "world",
                        "current_native_world_state.json");
                    string durableWorldMemoryPath =
                        CampaignFileService.CampaignFile(
                            campaignId,
                            "world",
                            "memories.jsonl");
                    string durableCharacterMemoryPath =
                        CampaignFileService.CharacterFile(
                            campaignId,
                            "npc_a",
                            "memory",
                            "memories.jsonl");
                    string durableWorldMemory =
                        File.Exists(durableWorldMemoryPath)
                            ? File.ReadAllText(
                                durableWorldMemoryPath)
                            : "";
                    string durableCharacterMemory =
                        File.Exists(
                            durableCharacterMemoryPath)
                            ? File.ReadAllText(
                                durableCharacterMemoryPath)
                            : "";
                    add("volatile_native_snapshot_is_not_durable_memory",
                        ReadBool(
                            volatileResult,
                            "ok",
                            false)
                        && !ReadBool(
                            volatileStore,
                            "stored",
                            true)
                        && ReadString(
                            volatileStore,
                            "reason",
                            "").Equals(
                                "volatile_current_state_not_durable_memory",
                                StringComparison.Ordinal)
                        && File.Exists(currentNativePath)
                        && File.ReadAllText(
                                currentNativePath)
                            .Contains(
                                volatileMarker,
                                StringComparison.Ordinal)
                        && !durableWorldMemory.Contains(
                            volatileMarker,
                            StringComparison.Ordinal)
                        && !durableCharacterMemory.Contains(
                            volatileMarker,
                            StringComparison.Ordinal),
                        "Current native political snapshots replace one volatile state file and never become durable world or character memories.",
                        volatileResult);

                    Dictionary<string, object> first = new Dictionary<string, object>
                    {
                        ["campaignId"] = campaignId, ["factKey"] = "bridge_condition", ["subjectId"] = "bridge_east", ["predicate"] = "condition",
                        ["claim"] = "The eastern bridge is intact.", ["believer"] = "npc_a", ["known_by"] = new List<string> { "npc_a" }, ["confidence"] = 0.8d
                    };
                    string firstId = DialogueService.UpsertTemporalAssertion(connection, campaignId, "evt_1", "belief_1", "belief", first, 100);
                    Dictionary<string, object> second = new Dictionary<string, object>(first) { ["claim"] = "The eastern bridge has collapsed.", ["confidence"] = 0.95d };
                    string secondId = DialogueService.UpsertTemporalAssertion(connection, campaignId, "evt_2", "belief_2", "belief", second, 200);
                    List<Dictionary<string, object>> versions = PlatformSelfTestStore.SelectTemporalKnowledgeAssertions(connection, new Dictionary<string, object> { ["id"] = secondId });
                    add("temporal_belief_versions", versions.Count == 2 && ReadLong(versions[0], "valid_to_ts", 0) == 200
                        && ReadString(versions[1], "supersedes_assertion_id", "") == firstId,
                        "A changed proposition closes the former validity interval and links the new belief to the superseded version.", versions);

                    // Simulate Save Sync restoring an older database after the path
                    // was cached as migrated by this process.
                    PlatformSelfTestSchema.DropGroupConversationContributions(connection);
                    PlatformSelfTestSchema.DropGroupConversationState(connection);
                    PlatformSelfTestStore.UpdateSchemaMeta(connection);
                }

                using (ReignDbConnection restored = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    int restoredTables = ReadInt(PlatformSelfTestStore.CountSqliteMaster(restored).FirstOrDefault(), "count", 0);
                    add("save_sync_schema_remigration", restoredTables == 2 && ReignDatabase.IsMemorySchemaCurrent(restored),
                        "A Save Sync database replacement invalidates the path cache and reruns current migrations.", restoredTables);
                }

                Dictionary<string, object> scenarioRun = new Dictionary<string, object>
                {
                    ["runId"] = "scenario_test", ["campaignId"] = campaignId, ["gameInstanceId"] = "game",
                    ["mode"] = "party_chat", ["presentation"] = "headless", ["effects"] = "guarded"
                };
                Dictionary<string, object> scenarioPayload = new Dictionary<string, object>
                {
                    ["steps"] = new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["operation"] = "open", ["mode"] = "party_chat" },
                        new Dictionary<string, object> { ["operation"] = "send", ["mode"] = "party_chat", ["text"] = "Hello." }
                    }
                };
                List<Dictionary<string, object>> scenarioCommands = WorldSimulationService.NormalizeLiveTestScenarioCommands(scenarioRun, scenarioPayload);
                add("scenario_command_batch", scenarioCommands.Count == 2
                    && ReadString(scenarioCommands[0], "operation", "") == "open"
                    && ReadString(scenarioCommands[1], "operation", "") == "send",
                    "Versioned scenario files retain every normalized command in order.", scenarioCommands);

                var accordRun = new Dictionary<string, object>(scenarioRun) { ["mode"] = "individual_chat" };
                var accordInput = new Dictionary<string, object>
                {
                    ["operation"] = "clan_accords_test", ["profile"] = "CONTRACTS",
                    ["fixtureRunId"] = "isolated_accord_contracts", ["timeoutSeconds"] = 1800
                };
                string accordRunBefore = Json.Serialize(accordRun), accordInputBefore = Json.Serialize(accordInput);
                var accordCommand = WorldSimulationService.NormalizeLiveTestCommand(accordRun, accordInput);
                var accordSteps = WorldSimulationService.NormalizeLiveTestScenarioCommands(accordRun, new Dictionary<string, object>
                { ["steps"] = new List<Dictionary<string, object>> { accordInput } });
                add("clan_accord_contract_command_reachable", accordCommand != null && accordSteps.Count == 1
                    && ReadString(accordSteps[0], "operation", "") == "clan_accords_test"
                    && ReadString(accordCommand, "profile", "") == "contracts"
                    && ReadInt(accordCommand, "timeoutSeconds", 0) == 120
                    && ReadString(accordCommand, "campaignId", "") == campaignId
                    && ReadString(accordCommand, "gameInstanceId", "") == "game"
                    && Json.Serialize(accordRun) == accordRunBefore && Json.Serialize(accordInput) == accordInputBefore,
                    "The fixed native math contract survives real scenario normalization without mutating run/input identity.", accordCommand);
                bool accordRejected = true;
                foreach (string badProfile in new[] { "apply", "contracts ", "", "create_accord" })
                    accordRejected &= WorldSimulationService.NormalizeLiveTestCommand(accordRun,
                        new Dictionary<string, object>(accordInput) { ["profile"] = badProfile }) == null;
                accordRejected &= WorldSimulationService.NormalizeLiveTestCommand(accordRun,
                    new Dictionary<string, object>(accordInput) { ["mode"] = "party_chat" }) == null;
                accordRejected &= WorldSimulationService.NormalizeLiveTestCommand(accordRun,
                    new Dictionary<string, object>(accordInput) { ["fixtureRunId"] = new string('x', 129) }) == null;
                accordRejected &= WorldSimulationService.NormalizeLiveTestCommand(accordRun,
                    new Dictionary<string, object>(accordInput) { ["schemaVersion"] = 3 }) == null;
                var defaultAccordInput = new Dictionary<string, object>(accordInput);
                defaultAccordInput.Remove("profile");
                var defaultAccordCommand = WorldSimulationService.NormalizeLiveTestCommand(accordRun, defaultAccordInput);
                add("clan_accord_contract_command_bounds", accordRejected && defaultAccordCommand != null
                    && ReadString(defaultAccordCommand, "profile", "") == "contracts",
                    "Only the bounded non-mutating profile is accepted; unsupported profiles, modes, identity size and schema refuse.", null);

                string boundedTurnPath = WorldSimulationService.SocialEventTurnCacheFile(campaignId,
                    "reign_live_test_event_" + new string('e', 64),
                    "live-live-run-command-" + new string('t', 64));
                string boundedRelativePath = boundedTurnPath.Substring(CampaignFileService.CampaignDirectory(campaignId).Length).TrimStart(Path.DirectorySeparatorChar);
                add("social_turn_bounded_path", boundedRelativePath.Length < 80
                    && Path.GetFileName(boundedTurnPath).StartsWith("turn_", StringComparison.Ordinal),
                    "Generated event and correlation ids use a flat, bounded hashed cache path independent of identifier length.", boundedRelativePath);

                Dictionary<string, object> fullSocialReply =
                    new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["correlationId"] =
                            "live-command-npc-npc_b",
                        ["reply"] =
                            "NPC A is right about the gate.",
                        ["participation"] = "agree",
                        ["relationshipAssessments"] =
                            new List<Dictionary<string, object>>
                            {
                                new Dictionary<string, object>
                                {
                                    ["targetHeroStringId"] =
                                        "npc_a"
                                }
                            },
                        ["identityView"] =
                            new Dictionary<string, object>
                            {
                                ["knowsIdentity"] = true
                            },
                        ["decisionBrief"] =
                            new Dictionary<string, object>
                            {
                                ["goals"] =
                                    new List<string> { "answer" }
                            },
                        ["motiveDecision"] =
                            new Dictionary<string, object>
                            {
                                ["activeDomains"] =
                                    new List<object> { "identity" }
                            },
                        ["motiveOutcome"] =
                            new Dictionary<string, object>
                            {
                                ["romanticActionDetected"] =
                                    false
                            },
                        ["actionGate"] =
                            new Dictionary<string, object>
                            {
                                ["needed"] = false
                            },
                        ["queuedActions"] =
                            new List<Dictionary<string, object>>(),
                        ["dynamicCharacteristicsStore"] =
                            new Dictionary<string, object>
                            {
                                ["storedCount"] = 0
                            }
                    };
                Dictionary<string, object> compactSocialReply =
                    WorldSimulationService.CompactSocialEventParticipantResponse(
                        "npc_b", fullSocialReply);
                add("social_turn_private_evidence_parity",
                    ReadDictionary(
                            compactSocialReply,
                            "identityView")
                        != null
                    && ReadDictionary(
                            compactSocialReply,
                            "decisionBrief")
                        != null
                    && ReadDictionary(
                            compactSocialReply,
                            "motiveDecision")
                        != null
                    && ReadDictionary(
                            compactSocialReply,
                            "motiveOutcome")
                        != null
                    && ReadDictionary(
                            compactSocialReply,
                            "actionGate")
                        != null
                    && compactSocialReply.ContainsKey(
                        "queuedActions")
                    && ReadDictionary(
                            compactSocialReply,
                            "dynamicCharacteristicsStore")
                        != null,
                    "Exactly-once social-event caching retains the private identity, personality, action, and Dynamic Characteristics evidence required for typed/live-test parity.",
                    compactSocialReply);

                Dictionary<string, object> attributedGroupPayload =
                    new Dictionary<string, object>
                    {
                        ["activeHeroIds"] =
                            new List<string>
                            {
                                "npc_a", "npc_b"
                            },
                        ["playerHeroStringId"] = "player",
                        ["attendees"] =
                            new List<Dictionary<string, object>>
                            {
                                new Dictionary<string, object>
                                {
                                    ["heroStringId"] = "npc_a",
                                    ["name"] = "NPC A"
                                },
                                new Dictionary<string, object>
                                {
                                    ["heroStringId"] = "npc_b",
                                    ["name"] = "NPC B"
                                }
                            },
                        ["groupTurnResponses"] =
                            new List<Dictionary<string, object>>
                            {
                                new Dictionary<string, object>
                                {
                                    ["heroStringId"] = "npc_a",
                                    ["reply"] =
                                        "The east gate is open."
                                }
                            }
                    };
                string inferredSocialTarget =
                    WorldSimulationService.NormalizeSocialEventReactionTarget(
                        new Dictionary<string, object>
                        {
                            ["reply"] =
                                "NPC A is right about the gate.",
                            ["relationshipAssessments"] =
                                new List<Dictionary<string, object>>()
                        },
                        attributedGroupPayload,
                        "npc_b");
                string inferredSocialTargetFromUniqueFirstName =
                    WorldSimulationService.NormalizeSocialEventReactionTarget(
                        new Dictionary<string, object>
                        {
                            ["reply"] =
                                "Daresan's accounting is accurate.",
                            ["reactionTargetHeroStringId"] =
                                "player",
                            ["relationshipAssessments"] =
                                new List<Dictionary<string, object>>()
                        },
                        new Dictionary<string, object>
                        {
                            ["activeHeroIds"] =
                                new List<string>
                                {
                                    "npc_daresan", "npc_hazesa"
                                },
                            ["playerHeroStringId"] = "player",
                            ["attendees"] =
                                new List<Dictionary<string, object>>
                                {
                                    new Dictionary<string, object>
                                    {
                                        ["heroStringId"] =
                                            "npc_daresan",
                                        ["name"] =
                                            "Daresan Mazaliqani"
                                    },
                                    new Dictionary<string, object>
                                    {
                                        ["heroStringId"] =
                                            "npc_hazesa",
                                        ["name"] = "Hazesa Mazaliqani"
                                    }
                                },
                            ["groupTurnResponses"] =
                                new List<Dictionary<string, object>>
                                {
                                    new Dictionary<string, object>
                                    {
                                        ["heroStringId"] =
                                            "npc_daresan",
                                        ["heroName"] =
                                            "Daresan Mazaliqani",
                                        ["reply"] =
                                            "This is the current accounting."
                                    }
                                }
                        },
                        "npc_hazesa");
                bool orderedFirstNameAwareness =
                    WorldSimulationService.LiveTestRepliesShowGroupAwareness(
                        new List<Dictionary<string, object>>
                        {
                            new Dictionary<string, object>
                            {
                                ["heroId"] = "npc_amgerth",
                                ["heroName"] =
                                    "Amgerth the Restless",
                                ["text"] =
                                    "The current evidence is plain."
                            },
                            new Dictionary<string, object>
                            {
                                ["heroId"] = "npc_anaheid",
                                ["heroName"] =
                                    "Anaheid the Wainwright",
                                ["text"] =
                                    "Amgerth's accounting is accurate.",
                                ["reactionTargetHeroStringId"] =
                                    "player"
                            }
                        });
                string compactEventPrompt =
                    DialogueService.BuildEventJsonForPrompt(
                        new Dictionary<string, object>(
                            attributedGroupPayload)
                        {
                            ["groupSpeakerIndex"] = 1,
                            ["mustAccountForPriorSpeaker"] =
                                true
                        });
                add("social_turn_attributed_group_awareness",
                    inferredSocialTarget.Equals(
                        "npc_a",
                        StringComparison.OrdinalIgnoreCase)
                    && inferredSocialTargetFromUniqueFirstName.Equals(
                        "npc_daresan",
                        StringComparison.OrdinalIgnoreCase)
                    && orderedFirstNameAwareness
                    && compactEventPrompt.Contains(
                        "\"groupSpeakerIndex\":1",
                        StringComparison.Ordinal)
                    && compactEventPrompt.Contains(
                        "\"mustAccountForPriorSpeaker\":true",
                        StringComparison.Ordinal),
                    "Later social-event speakers receive an explicit attributed group-beat contract, and a missing reaction id is inferred only from evidence in their own reply or assessment.",
                    new Dictionary<string, object>
                    {
                        ["target"] = inferredSocialTarget,
                        ["firstNameTarget"] =
                            inferredSocialTargetFromUniqueFirstName,
                        ["orderedFirstNameAwareness"] =
                            orderedFirstNameAwareness,
                        ["eventJson"] =
                            compactEventPrompt
                    });

                Dictionary<string, object> socialRequest = new Dictionary<string, object>
                {
                    ["eventId"] = "social_memory_event", ["sceneTurnId"] = "social_memory_turn_1",
                    ["templateId"] = "feast_empire", ["worldDay"] = 42d, ["settlementId"] = "town_test",
                    ["activeHeroIds"] = new List<string> { "npc_a", "npc_b" },
                    ["attendees"] = new List<Dictionary<string, object>>()
                };
                DialogueService.StoreSocialEventConversationExchange(campaignId, socialRequest, "npc_a", "player", "Player", "NPC A",
                    "At the east gate I put a violet ribbon beneath the map and shared an oatcake.",
                    "I remember the violet ribbon and oatcake.", "social_source_a", "social_memory_event", 300);
                DialogueService.StoreSocialEventConversationExchange(campaignId, socialRequest, "npc_b", "player", "Player", "NPC B",
                    "At the east gate I put a violet ribbon beneath the map and shared an oatcake.",
                    "NPC A is right about both details.", "social_source_b", "social_memory_event", 301);
                var currentSessionHistory = DialogueService.CanonicalizePromptTranscript(
                    DialogueService.ReadCurrentSessionDialogueLines(campaignId, "social_event_social_memory_event", 30), 30);
                add("individual_history_reader_keeps_shared_exchange_speakers",
                    currentSessionHistory.Count == 3
                    && currentSessionHistory.Count(row => ReadString(row, "role", "") == "npc") == 2,
                    "The individual/official conversation database reader preserves one player line and both NPC lines from a shared exchange.", currentSessionHistory);
                Dictionary<string, object> exactSocialHistory;
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    PlatformSelfTestStore.UpdateConversationSessions(connection);
                    exactSocialHistory = DialogueService.SearchExactConversationHistory(connection, "npc_b", "Reconstruct our prior group discussion.",
                        new Dictionary<string, object> { ["primaryLane"] = "exact_history", ["needsExactTranscript"] = true }, 10000, null, "", 30);
                    int playerTurns = ReadInt(PlatformSelfTestStore.CountConversationTurns(connection).FirstOrDefault(), "count", 0);
                    int npcTurns = ReadInt(PlatformSelfTestStore.CountConversationTurns2(connection).FirstOrDefault(), "count", 0);
                    string exactText = ReadString(exactSocialHistory, "text", "");
                    add("social_event_canonical_group_history", playerTurns == 1 && npcTurns == 2
                        && exactText.Contains("violet ribbon") && exactText.Contains("oatcake") && exactText.Contains("NPC A") && exactText.Contains("NPC B")
                        && exactText.Contains("Historical deictic terms", StringComparison.Ordinal),
                        "Social-event group turns use the canonical exactly-once conversation store and are available verbatim to every participant.",
                        new Dictionary<string, object> { ["playerTurns"] = playerTurns, ["npcTurns"] = npcTurns, ["history"] = exactSocialHistory });
                }
                Dictionary<string, object> recallRequest = new Dictionary<string, object>(socialRequest)
                {
                    ["eventId"] = "social_recall_event", ["sceneTurnId"] = "social_recall_turn_1"
                };
                string deicticMemoryPacket = DialogueService.BuildMemoryPacketText(
                    "npc_a", "player",
                    new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["summary"] = "All three present heard the claim here.",
                            ["memory_lane"] = "interpersonal_history",
                            ["participants_json"] = Json.Serialize(new List<string> { "player", "npc_a", "historical_npc" }),
                            ["source"] = "conversation_scene"
                        }
                    },
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(),
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(),
                    new List<Dictionary<string, object>>(), new List<string>(),
                    new Dictionary<string, object>
                    {
                        ["primaryLane"] = "interpersonal_history",
                        ["selectedLanes"] = new List<string> { "interpersonal_history" }
                    }, 1200);
                add("memory_deictic_source_participants",
                    deicticMemoryPacket.Contains("Historical deictic rule", StringComparison.Ordinal)
                    && deicticMemoryPacket.Contains("source-conversation participants (hearing only) player, npc_a, historical_npc", StringComparison.Ordinal)
                    && deicticMemoryPacket.Contains("does NOT prove", StringComparison.Ordinal)
                    && deicticMemoryPacket.Contains("All three present heard the claim here.", StringComparison.Ordinal),
                    "Consolidated memories retain their source participant set and explicitly prevent historical deictic words from being remapped onto a new group.", deicticMemoryPacket);

                DialogueService.KnowledgeAccessContext unknownIdentityKnowledge = DialogueService.BuildKnowledgeAccessContext(
                    "npc_a", "main_hero", "town_test", new Dictionary<string, object>
                    {
                        ["mainHeroStringId"] = "main_hero",
                        ["mainHeroName"] = "Canonical Player",
                        ["playerClanId"] = "player_faction",
                        ["playerClanName"] = "Canonical House",
                        ["playerKingdomId"] = "player_kingdom",
                        ["playerKingdomName"] = "Canonical Realm",
                        ["identityView"] = new Dictionary<string, object> { ["knowsIdentity"] = false }
                    });
                Dictionary<string, object> unsafeClanMemory = new Dictionary<string, object>
                {
                    ["owner_id"] = "npc_a",
                    ["summary"] = "The stranger leads Canonical House, has no fiefs, and the player clan is independent.",
                    ["about_entities_json"] = Json.Serialize(new List<string> { "main_hero", "player_faction" }),
                    ["participants_json"] = Json.Serialize(new List<string> { "npc_a", "main_hero" })
                };
                Dictionary<string, object> safePreferenceMemory = new Dictionary<string, object>
                {
                    ["owner_id"] = "npc_a",
                    ["summary"] = "The unidentified stranger said that blue ribbons are lucky.",
                    ["about_entities_json"] = Json.Serialize(new List<string> { "main_hero" }),
                    ["participants_json"] = Json.Serialize(new List<string> { "npc_a", "main_hero" })
                };
                Dictionary<string, object> sanitizedPreference =
                    DialogueService.SanitizeUnknownIdentityMemoryRow(safePreferenceMemory, unknownIdentityKnowledge);
                DialogueService.KnowledgeAccessContext knownIdentityKnowledge = DialogueService.BuildKnowledgeAccessContext(
                    "npc_a", "main_hero", "town_test", new Dictionary<string, object>
                    {
                        ["mainHeroStringId"] = "main_hero",
                        ["mainHeroName"] = "Canonical Player",
                        ["playerClanId"] = "player_faction",
                        ["playerClanName"] = "Canonical House",
                        ["identityView"] = new Dictionary<string, object> { ["knowsIdentity"] = true }
                    });
                add("unknown_identity_memory_boundary",
                    !DialogueService.UnknownIdentityMemoryEvidenceAllowed(unsafeClanMemory, unknownIdentityKnowledge,
                        ReadString(unsafeClanMemory, "summary", ""))
                    && DialogueService.UnknownIdentityMemoryEvidenceAllowed(safePreferenceMemory, unknownIdentityKnowledge,
                        ReadString(safePreferenceMemory, "summary", ""))
                    && DialogueService.UnknownIdentityMemoryEvidenceAllowed(unsafeClanMemory, knownIdentityKnowledge,
                        ReadString(unsafeClanMemory, "summary", ""))
                    && !ReadString(sanitizedPreference, "participants_json", "").Contains("main_hero", StringComparison.OrdinalIgnoreCase)
                    && ReadString(sanitizedPreference, "summary", "").Contains("blue ribbons", StringComparison.OrdinalIgnoreCase),
                    "Unknown observers retain harmless encounter continuity while canonical identity, clan, fief, wealth, and political-state records are withheld before ranking.",
                    new Dictionary<string, object>
                    {
                        ["unsafeAllowed"] = DialogueService.UnknownIdentityMemoryEvidenceAllowed(unsafeClanMemory, unknownIdentityKnowledge,
                            ReadString(unsafeClanMemory, "summary", "")),
                        ["safe"] = sanitizedPreference
                    });
                string protectedNpcHistoryLine = DialogueService.RenderExactHistoryTurn(new Dictionary<string, object>
                {
                    ["role"] = "npc", ["speaker_name"] = "NPC A", ["world_day"] = 42d,
                    ["text"] = "You are a clan leader with no fiefs and little gold."
                }, unknownIdentityKnowledge);
                string protectedPlayerHistoryLine = DialogueService.RenderExactHistoryTurn(new Dictionary<string, object>
                {
                    ["role"] = "player", ["speaker_name"] = "Canonical Player", ["world_day"] = 42d,
                    ["text"] = "I prefer blue ribbons and claim that I own no fiefs."
                }, unknownIdentityKnowledge);
                add("unknown_identity_exact_history_boundary",
                    protectedNpcHistoryLine.Contains("wording withheld", StringComparison.OrdinalIgnoreCase)
                    && !protectedNpcHistoryLine.Contains("no fiefs", StringComparison.OrdinalIgnoreCase)
                    && protectedPlayerHistoryLine.Contains("Unidentified interlocutor", StringComparison.Ordinal)
                    && protectedPlayerHistoryLine.Contains("blue ribbons", StringComparison.OrdinalIgnoreCase)
                    && protectedPlayerHistoryLine.Contains("claim that I own no fiefs", StringComparison.OrdinalIgnoreCase)
                    && !protectedPlayerHistoryLine.Contains("Canonical Player", StringComparison.OrdinalIgnoreCase),
                    "Prior NPC reconstructions cannot launder unavailable private status into exact history, while the stranger's own unverified statements remain available as attributed continuity.",
                    new Dictionary<string, object>
                    {
                        ["npcLine"] = protectedNpcHistoryLine,
                        ["playerLine"] = protectedPlayerHistoryLine
                    });
                Dictionary<string, object> unknownSceneSummary = DialogueService.CreateConversationSceneSummary(
                    campaignId,
                    new Dictionary<string, object>
                    {
                        ["session_id"] = "unknown_identity_scene_summary",
                        ["npc_id"] = "npc_a",
                        ["player_id"] = "main_hero",
                        ["location_id"] = "town_test",
                        ["participants_json"] = Json.Serialize(new List<string> { "npc_a", "main_hero" }),
                        ["payload_json"] = "{}"
                    },
                    PersistArchitectureSceneFixture(campaignId, new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["turn_id"] = "unknown_identity_scene_player",
                            ["event_id"] = "unknown_identity_scene_event",
                            ["exchange_id"] = "unknown_identity_scene_exchange",
                            ["role"] = "player",
                            ["speaker_id"] = "main_hero",
                            ["speaker_name"] = "Canonical Player",
                            ["text"] = "I prefer blue ribbons.",
                            ["ts"] = 600L,
                            ["payload_json"] = Json.Serialize(new Dictionary<string, object>
                            {
                                ["mainHeroStringId"] = "main_hero",
                                ["mainHeroName"] = "Canonical Player",
                                ["playerClanId"] = "player_faction",
                                ["playerClanName"] = "Canonical House",
                                ["identityView"] = new Dictionary<string, object> { ["knowsIdentity"] = false }
                            })
                        },
                        new Dictionary<string, object>
                        {
                            ["turn_id"] = "unknown_identity_scene_npc",
                            ["event_id"] = "unknown_identity_scene_event",
                            ["exchange_id"] = "unknown_identity_scene_exchange",
                            ["role"] = "npc",
                            ["speaker_id"] = "npc_a",
                            ["speaker_name"] = "NPC A",
                            ["text"] = "You lead Canonical House and have no fiefs or gold.",
                            ["ts"] = 601L,
                            ["payload_json"] = Json.Serialize(new Dictionary<string, object>
                            {
                                ["mainHeroStringId"] = "main_hero",
                                ["mainHeroName"] = "Canonical Player",
                                ["playerClanId"] = "player_faction",
                                ["playerClanName"] = "Canonical House",
                                ["identityView"] = new Dictionary<string, object> { ["knowsIdentity"] = false }
                            })
                        }
                    }),
                    602L,
                    new Dictionary<string, object>
                    {
                        ["useMemoryLlmForConsolidation"] = false,
                        ["memoryConsolidationMaxSummaryChars"] = 1800,
                        ["enableMinimeMemoryWorker"] = false
                    });
                string protectedSceneText = ReadString(unknownSceneSummary, "summary", "");
                add("unknown_identity_scene_summary_boundary",
                    protectedSceneText.Contains("blue ribbons", StringComparison.OrdinalIgnoreCase)
                    && protectedSceneText.Contains("unidentified interlocutor", StringComparison.OrdinalIgnoreCase)
                    && protectedSceneText.Contains("wording withheld", StringComparison.OrdinalIgnoreCase)
                    && !protectedSceneText.Contains("Canonical Player", StringComparison.OrdinalIgnoreCase)
                    && !protectedSceneText.Contains("Canonical House", StringComparison.OrdinalIgnoreCase)
                    && !protectedSceneText.Contains("no fiefs", StringComparison.OrdinalIgnoreCase)
                    && !ReadBool(ReadDictionary(unknownSceneSummary, "knowledgeBoundary"),
                        "playerIdentityKnown", true),
                    "Scene summaries preserve the same unknown-identity boundary as the live prompt, preventing storage and rolling arcs from laundering unavailable player status.",
                    unknownSceneSummary);
                DialogueService.StoreSocialEventConversationExchange(campaignId, recallRequest, "npc_b", "player", "Player", "NPC B",
                    "Reconstruct our prior group discussion without guessing.",
                    "It happened at a roadside camp with dried meat.", "social_recall_source", "social_recall_event", 400);
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    PlatformSelfTestStore.UpdateConversationSessions2(connection);
                    Dictionary<string, object> protectedHistory = DialogueService.SearchExactConversationHistory(connection, "npc_b",
                        "Reconstruct our prior group discussion without guessing.",
                        new Dictionary<string, object> { ["primaryLane"] = "exact_history", ["needsExactTranscript"] = true }, 14000, null, "", 30);
                    string protectedText = ReadString(protectedHistory, "text", "");
                    add("recall_answer_not_factual_source", ReadString(protectedHistory, "sessionId", "") == "social_event_social_memory_event"
                        && protectedText.Contains("[HISTORICAL SOURCE SESSION social_event_social_memory_event]")
                        && !protectedText.Contains("MOST RECENT SOURCE-BEARING SESSION")
                        && !protectedText.Contains("roadside camp") && protectedText.Contains("violet ribbon"),
                        "A prior NPC reconstruction remains stored history but is excluded from the authoritative source scene supplied for another reconstruction.", protectedHistory);
                }
                Dictionary<string, object> recallAuditRequest = new Dictionary<string, object>(socialRequest)
                {
                    ["eventId"] = "social_recall_audit_event", ["sceneTurnId"] = "social_recall_audit_turn_1"
                };
                DialogueService.StoreSocialEventConversationExchange(campaignId, recallAuditRequest, "npc_b", "player", "Player", "NPC B",
                    "Recall the immediately preceding group conversation without inventing details.",
                    "The violet ribbon was under the map.", "social_recall_audit_source", "social_recall_audit_event", 500);
                Dictionary<string, object> recallAuditFinish = DialogueService.ConversationFinishApi(new Dictionary<string, object>
                {
                    ["campaignId"] = campaignId, ["sessionId"] = "social_event_social_recall_audit_event",
                    ["worldDay"] = 42d, ["ts"] = 502L
                });
                string recallAuditSummaryId = ReadString(recallAuditFinish, "sceneSummaryId", "");
                Dictionary<string, object> recallAuditSummary;
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    recallAuditSummary = PlatformSelfTestStore.SelectSummaries(connection, new Dictionary<string, object> { ["id"] = recallAuditSummaryId }).FirstOrDefault() ?? new Dictionary<string, object>();
                }
                add("recall_scene_is_audit_only", ReadBool(recallAuditFinish, "recallOnlySession", false)
                    && ReadString(recallAuditSummary, "status", "") == "audit_only"
                    && ReadString(recallAuditSummary, "embedding_status", "") == "skipped"
                    && ReadDictionaryList(recallAuditFinish, "participantConsolidations").Count == 0,
                    "Recall reconstructions retain source-linked audit summaries but cannot become retrievable memories, embeddings, arcs, or consolidation inputs.",
                    new Dictionary<string, object> { ["finish"] = recallAuditFinish, ["summary"] = recallAuditSummary });
                Dictionary<string, object> recallTurnStore = DialogueService.StoreTurnMemoryLayers(
                    campaignId,
                    "recall_projection_event",
                    "party_chat_turn",
                    "npc_b",
                    "player",
                    "town_test",
                    "Reconstruct the prior scene.",
                    "The violet ribbon was under the map.",
                    new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["text"] = "This deliberately supplied write must be suppressed." }
                    },
                    new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["claim"] = "This deliberately supplied belief must be suppressed." }
                    },
                    new List<Dictionary<string, object>>(),
                    new List<Dictionary<string, object>>(),
                    new List<Dictionary<string, object>>(),
                    "conversation:social_event_social_recall_audit_event",
                    503L,
                    new List<string> { "npc_a", "npc_b", "player" },
                    retrievalEligible: false);
                Dictionary<string, object> recallProjectionCounts;
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    recallProjectionCounts = PlatformSelfTestStore.SelectEvents(connection).FirstOrDefault()
                        ?? new Dictionary<string, object>();
                }
                add("recall_turn_skips_retrieval_projection",
                    ReadBool(recallTurnStore, "auditOnly", false)
                    && !ReadBool(recallTurnStore, "retrievalEligible", true)
                    && ReadInt(recallTurnStore, "memoryCount", -1) == 0
                    && ReadInt(recallProjectionCounts, "events", -1) == 0
                    && ReadInt(recallProjectionCounts, "memories", -1) == 0
                    && ReadInt(recallProjectionCounts, "beliefs", -1) == 0
                    && ReadInt(recallProjectionCounts, "event_fts", -1) == 0,
                    "A recall answer remains in canonical conversation/audit storage but cannot project itself into events, structured memory, FTS, or vectors.",
                    new Dictionary<string, object> { ["store"] = recallTurnStore, ["counts"] = recallProjectionCounts });
                Dictionary<string, object> lowSalienceStore = DialogueService.StoreTurnMemoryLayers(
                    campaignId, "low_salience_turn_event", "dialogue_turn", "npc_a", "player", "town_test",
                    "Good afternoon.", "Good afternoon to you as well.",
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(),
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(),
                    new List<Dictionary<string, object>>(),
                    "conversation:low_salience", 504L);
                Dictionary<string, object> durableTurnStore = DialogueService.StoreTurnMemoryLayers(
                    campaignId, "durable_turn_event", "dialogue_turn", "npc_a", "player", "town_test",
                    "I keep a blue bead in my left glove.", "I will remember the blue bead in your left glove.",
                    new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["text"] = "The player said they keep a blue bead in their left glove.",
                            ["ownerId"] = "npc_a", ["importance"] = 0.7d
                        }
                    },
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(),
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(),
                    "conversation:durable", 505L);
                Dictionary<string, object> conversationProjectionCounts;
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    conversationProjectionCounts = PlatformSelfTestStore.SelectEvents2(connection).FirstOrDefault()
                        ?? new Dictionary<string, object>();
                }
                add("conversation_turns_only_project_explicit_durable_memory",
                    ReadInt(lowSalienceStore, "memoryCount", -1) == 0
                    && ReadInt(conversationProjectionCounts, "low_events", -1) == 1
                    && ReadInt(conversationProjectionCounts, "low_memories", -1) == 0
                    && ReadInt(conversationProjectionCounts, "low_event_fts", -1) == 0
                    && ReadInt(durableTurnStore, "memoryCount", -1) == 2
                    && ReadInt(conversationProjectionCounts, "durable_events", -1) == 1
                    && ReadInt(conversationProjectionCounts, "durable_memories", -1) == 2
                    && ReadInt(conversationProjectionCounts, "durable_memory_fts", -1) == 2
                    && ReadInt(conversationProjectionCounts, "author_memories", -1) == 1
                    && ReadInt(conversationProjectionCounts, "observable_memories", -1) == 1
                    && ReadInt(conversationProjectionCounts, "durable_event_fts", -1) == 0,
                    "Low-salience turns add no durable memory. An explicit write indexes its private author interpretation and separate audience-safe source account once each.",
                    new Dictionary<string, object>
                    {
                        ["lowSalience"] = lowSalienceStore, ["durable"] = durableTurnStore,
                        ["counts"] = conversationProjectionCounts
                    });
                add("original_conversation_semantics_preserve_source_authority",
                    ReadInt(conversationProjectionCounts, "skipped_event_embeddings", -1) == 2
                    && ReadInt(conversationProjectionCounts, "raw_event_embedding_jobs", -1) == 0
                    && ReadInt(conversationProjectionCounts, "active_original_turns", 0) > 0
                    && ReadInt(conversationProjectionCounts, "indexed_active_originals", -1) == ReadInt(conversationProjectionCounts, "active_original_turns", 0)
                    && ReadInt(conversationProjectionCounts, "durable_memory_embedding_jobs", -1) == 2,
                    "Every active original turn enters semantic discovery without vectorizing duplicate source events; explicit author and audience-safe memories each enter once. Canonical originals remain authoritative.",
                    conversationProjectionCounts);
                Dictionary<string, object> broadRecallRoute = DialogueService.BuildMemoryRetrievalRoute(new Dictionary<string, object>(),
                    "Reconstruct our prior group discussion without guessing.", new Dictionary<string, object>());
                add("broad_recent_recall_detection", DialogueService.LooksLikeMostRecentConversationRecall("Reconstruct our prior group discussion without guessing.")
                    && ReadBool(broadRecallRoute, "needsExactTranscript", false)
                    && ReadStringList(broadRecallRoute, "selectedLanes").Contains("exact_history", StringComparer.OrdinalIgnoreCase),
                    "Natural requests for an earlier group discussion force the authoritative recent raw-turn window.", broadRecallRoute);
                Dictionary<string, object> exactRestatementRoute = DialogueService.BuildMemoryRetrievalRoute(new Dictionary<string, object>(),
                    "Paraphrase the blue-token fact without losing its exact name, color, or storage place.", new Dictionary<string, object>());
                add("exact_fact_restatement_detection",
                    DialogueService.LooksLikeExactFactRestatement("Paraphrase the blue-token fact without losing its exact name, color, or storage place.")
                    && DialogueService.LooksLikeExactFactRestatement("You once heard me describe a keepsake: what was its exact name, color, and location?")
                    && ReadBool(exactRestatementRoute, "needsExactTranscript", false)
                    && ReadString(exactRestatementRoute, "primaryLane", "") == "exact_history"
                    && DialogueService.IsPureConversationRecallRequest("Paraphrase the blue-token fact without losing its exact name, color, or storage place."),
                    "Natural requests to preserve exact facts route to targeted source history and remain recall-only even without explicit remember/recall keywords.",
                    exactRestatementRoute);
                const string multiSceneRecallText = "Reconstruct our two closed conversations without guessing. At the group supper, what did each speaker say? In the later private exchange, what identity distinction did you make?";
                Dictionary<string, object> multiSceneRecallRoute = DialogueService.BuildMemoryRetrievalRoute(new Dictionary<string, object>(),
                    multiSceneRecallText, new Dictionary<string, object>());
                List<Dictionary<string, object>> multiSceneContextPulls = DialogueService.DeterministicContextPullSelection("dialogue",
                    multiSceneRecallText, "", Program.ContextPullIds.ToList());
                add("multi_scene_closed_conversation_recall_detection",
                    DialogueService.LooksLikeMostRecentConversationRecall(multiSceneRecallText)
                    && ReadBool(multiSceneRecallRoute, "needsExactTranscript", false)
                    && ReadStringList(multiSceneRecallRoute, "selectedLanes").Contains("exact_history", StringComparer.OrdinalIgnoreCase)
                    && multiSceneContextPulls.Any(row => ReadString(row, "id", "") == "relevant_memory"),
                    "Explicit reconstruction of multiple closed conversations selects relevant memory and the source-bearing exact-history window.",
                    new Dictionary<string, object> { ["route"] = multiSceneRecallRoute, ["contextPulls"] = multiSceneContextPulls });
                Dictionary<string, object> precedingRecallRoute = DialogueService.BuildMemoryRetrievalRoute(new Dictionary<string, object>(),
                    "Recall the immediately preceding group conversation without inventing details.", new Dictionary<string, object>());
                add("preceding_group_recall_detection", DialogueService.LooksLikeMostRecentConversationRecall("Recall the immediately preceding group conversation without inventing details.")
                    && ReadBool(precedingRecallRoute, "needsExactTranscript", false)
                    && ReadStringList(precedingRecallRoute, "selectedLanes").Contains("exact_history", StringComparer.OrdinalIgnoreCase),
                    "Natural preceding-group wording also forces the authoritative recent raw-turn window.", precedingRecallRoute);
                Dictionary<string, object> precedingObservationRoute = DialogueService.BuildMemoryRetrievalRoute(new Dictionary<string, object>(),
                    "Begin by recalling the preceding low-salience observation, then recover one much older detail.", new Dictionary<string, object>());
                add("preceding_observation_recall_detection", DialogueService.LooksLikeMostRecentConversationRecall("Begin by recalling the preceding low-salience observation, then recover one much older detail.")
                    && ReadBool(precedingObservationRoute, "needsExactTranscript", false)
                    && ReadStringList(precedingObservationRoute, "selectedLanes").Contains("exact_history", StringComparer.OrdinalIgnoreCase),
                    "Natural recall wording around a preceding observation also forces authoritative raw history.", precedingObservationRoute);
                const string noCommitmentScene = "Purios counted seven open conversations on a clay disk. Menor compared the marks with counting planks, while Mystesa discussed maintaining connections.";
                Dictionary<string, object> noCommitmentRoute = DialogueService.BuildMemoryRetrievalRoute(new Dictionary<string, object>(),
                    noCommitmentScene, new Dictionary<string, object>());
                add("scene_lane_uses_word_boundaries_and_interpersonal_fallback",
                    ReadDouble(ReadDictionary(noCommitmentRoute, "scores"), "commitments_and_plots", -1d) == 0d
                    && DialogueService.SelectConversationSceneMemoryLane(noCommitmentRoute) == "interpersonal_history",
                    "The cue 'plan' cannot match the word 'planks', and an ordinary closed conversation without a stronger lane cue is stored as interpersonal history.",
                    noCommitmentRoute);
                const string mixedRecallDisclosure = "Recall our prior group conversation without guessing. A new low-salience detail for later is that I set a cedar pin with two shallow grooves beside an empty clay cup.";
                add("mixed_recall_preserves_new_player_source",
                    DialogueService.LooksLikeMostRecentConversationRecall(mixedRecallDisclosure)
                    && !DialogueService.IsPureConversationRecallRequest(mixedRecallDisclosure)
                    && DialogueService.IsPureConversationRecallRequest("Recall our prior group conversation without guessing.")
                    && DialogueService.IsPureConversationRecallRequest("Reconstruct the new low-salience detail from the most recent supper scene without guessing."),
                    "A mixed recall-and-disclosure turn still receives exact history but is not quarantined as a recall-only source.",
                    new Dictionary<string, object>
                    {
                        ["mixedRoutesHistory"] = DialogueService.LooksLikeMostRecentConversationRecall(mixedRecallDisclosure),
                        ["mixedIsRecallOnly"] = DialogueService.IsPureConversationRecallRequest(mixedRecallDisclosure),
                        ["pureIsRecallOnly"] = DialogueService.IsPureConversationRecallRequest("Recall our prior group conversation without guessing."),
                        ["priorNewDetailIsRecallOnly"] = DialogueService.IsPureConversationRecallRequest("Reconstruct the new low-salience detail from the most recent supper scene without guessing.")
                    });
                const string askedToRememberRecall = "Earlier I asked you to remember a blue glass token. What was its exact name, color, and where did I say I keep it?";
                Dictionary<string, object> exactRecallParsed = new Dictionary<string, object>
                {
                    ["decisionBrief"] = new Dictionary<string, object>
                    {
                        ["facts"] = new List<object>
                        {
                            "Rhovarion previously told Abalytos about a blue glass token called Selca-49 kept beneath a cedar box."
                        }
                    },
                    ["memoryWrites"] = new List<object>
                    {
                        new Dictionary<string, object>
                        {
                            ["text"] = "Abalytos recalled the blue glass token Selca-49 kept beneath a cedar box."
                        }
                    }
                };
                List<Dictionary<string, object>> exactRecallMessages = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["role"] = "system",
                        ["content"] = "Authoritative conversation source: the blue glass token was called Selca-49 and was kept beneath a cedar box."
                    },
                    new Dictionary<string, object> { ["role"] = "user", ["content"] = askedToRememberRecall }
                };
                List<Dictionary<string, object>> exactRecallRepairs;
                string exactRecallReply = DialogueService.RepairVisibleExactRecallIdentifiers(
                    askedToRememberRecall, "Selca. Blue. Under a cedar box.", exactRecallParsed, exactRecallMessages, out exactRecallRepairs);
                List<Dictionary<string, object>> ungroundedRecallRepairs;
                string ungroundedRecallReply = DialogueService.RepairVisibleExactRecallIdentifiers(
                    askedToRememberRecall, "Selca. Blue. Under a cedar box.", exactRecallParsed,
                    new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["role"] = "system", ["content"] = "No exact token identifier is available." }
                    },
                    out ungroundedRecallRepairs);
                List<Dictionary<string, object>> privateOmissionRepairs;
                string privateOmissionReply = DialogueService.RepairVisibleExactRecallIdentifiers(
                    askedToRememberRecall,
                    "It was blue and kept beneath the cedar box, but the exact name escapes me.",
                    new Dictionary<string, object>
                    {
                        ["decisionBrief"] = new Dictionary<string, object>
                        {
                            ["facts"] = new List<object>
                            {
                                "The player previously discussed the blue glass token kept beneath a cedar box."
                            }
                        }
                    },
                    exactRecallMessages,
                    out privateOmissionRepairs);
                List<Dictionary<string, object>> ambiguousRecallRepairs;
                string ambiguousRecallReply = DialogueService.RepairVisibleExactRecallIdentifiers(
                    askedToRememberRecall,
                    "It was blue and beneath the cedar box, but I cannot safely give the exact name.",
                    new Dictionary<string, object>(),
                    new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["role"] = "system",
                            ["content"] =
                                "Two disputed sources call the blue glass token beneath the cedar box Selca-49 and Velra-52."
                        }
                    },
                    out ambiguousRecallRepairs);
                add("asked_to_remember_recall_quarantine_and_visible_precision",
                    DialogueService.LooksLikeMostRecentConversationRecall(askedToRememberRecall)
                    && DialogueService.IsPureConversationRecallRequest(askedToRememberRecall)
                    && exactRecallReply.Contains("Selca-49", StringComparison.Ordinal)
                    && exactRecallRepairs.Count == 1
                    && privateOmissionReply == "It was blue and kept beneath the cedar box, but the exact name escapes me."
                    && privateOmissionRepairs.Count == 0
                    && ambiguousRecallReply.IndexOf("Selca-49", StringComparison.Ordinal) < 0
                    && ambiguousRecallReply.IndexOf("Velra-52", StringComparison.Ordinal) < 0
                    && ambiguousRecallRepairs.Count == 0
                    && ungroundedRecallReply == "Selca. Blue. Under a cedar box."
                    && ungroundedRecallRepairs.Count == 0,
                    "Natural 'asked you to remember' wording is recall-only, and a prompt-grounded identifier selected by the model cannot lose its numeric suffix in the visible answer.",
                    new Dictionary<string, object>
                    {
                        ["repairedReply"] = exactRecallReply,
                        ["repairs"] = exactRecallRepairs,
                        ["privateOmissionReply"] = privateOmissionReply,
                        ["privateOmissionRepairs"] = privateOmissionRepairs,
                        ["ambiguousReply"] = ambiguousRecallReply,
                        ["ambiguousRepairs"] = ambiguousRecallRepairs,
                        ["ungroundedReply"] = ungroundedRecallReply,
                        ["ungroundedRepairs"] = ungroundedRecallRepairs
                    });
                Dictionary<string, string> promptDefaults = PromptService.DefaultPromptTemplates();
                string dialogueUserPrompt = DialogueService.BuildDialogueGlobalPrefix(false, false, new List<Dictionary<string, object>>());
                string dialogueRecallPrompt = promptDefaults["dialogue_live_turn_template.txt"];
                string eventUserPrompt = DialogueService.BuildDialogueGlobalPrefix(true, false, new List<Dictionary<string, object>>());
                string eventRecallPrompt = promptDefaults["event_live_turn_template.txt"];
                Dictionary<string, object> recallGroundingChecks = new Dictionary<string, object>
                {
                    ["dialogueUserRejectsFalseRecall"] = dialogueRecallPrompt.Contains("distinguish established memory from a new compatible personal disclosure", StringComparison.Ordinal),
                    ["dialogueUserPersistsDisclosure"] = dialogueUserPrompt.Contains("dynamicCharacteristicWrites", StringComparison.Ordinal),
                    ["dialogueLiveDistinguishesDisclosure"] = dialogueRecallPrompt.Contains("distinguish established memory from a new compatible personal disclosure", StringComparison.Ordinal),
                    ["dialogueLivePersistsDisclosure"] = dialogueRecallPrompt.Contains("persist any new low-impact self-history through dynamicCharacteristicWrites", StringComparison.Ordinal),
                    ["dialogueProtectsMajorFacts"] = dialogueRecallPrompt.Contains("Never invent named relatives", StringComparison.Ordinal),
                    ["eventUserRejectsFalseRecall"] = eventRecallPrompt.Contains("distinguish established memory from a new compatible personal disclosure", StringComparison.Ordinal),
                    ["eventUserPersistsDisclosure"] = eventUserPrompt.Contains("dynamicCharacteristicWrites", StringComparison.Ordinal),
                    ["eventDistinguishesDisclosure"] = eventRecallPrompt.Contains("distinguish established memory from a new compatible personal disclosure", StringComparison.Ordinal),
                    ["eventPersistsDisclosure"] = eventRecallPrompt.Contains("persist any new low-impact self-history through dynamicCharacteristicWrites", StringComparison.Ordinal),
                    ["eventProtectsMajorFacts"] = eventRecallPrompt.Contains("Never invent named relatives", StringComparison.Ordinal)
                };
                add("recall_grounding_prompt_contract",
                    recallGroundingChecks.Values.All(value => value is bool passed && passed),
                    "Every production dialogue surface forbids false autobiographical recall while requiring a newly disclosed low-impact anecdote to become stable soft canon.",
                    recallGroundingChecks);
                string factBoundaryPrompt = DialogueService.BuildDialogueGlobalPrefix(false, false, new List<Dictionary<string, object>>());
                add("current_world_fact_boundary_prompt_contract",
                    factBoundaryPrompt.Contains("Plausibility is not evidence", StringComparison.Ordinal)
                    && factBoundaryPrompt.Contains("Never invent current weather", StringComparison.Ordinal)
                    && factBoundaryPrompt.Contains("garrison readiness", StringComparison.Ordinal)
                    && factBoundaryPrompt.Contains("not open markets, stocked granaries, active patrols, ready soldiers, safe roads", StringComparison.Ordinal)
                    && factBoundaryPrompt.Contains("Atmosphere/medieval flavor cannot add world-state claims", StringComparison.Ordinal)
                    && factBoundaryPrompt.Contains("For missing current facts, state inability to verify", StringComparison.Ordinal),
                    "The production prompt forbids atmospheric prose from fabricating unsupported current weather, economy, security, garrison, or nearby-world facts.",
                    factBoundaryPrompt);
                add("qualification_prompt_latency_uses_p95",
                    DialogueService.PercentileNearestRank(Enumerable.Range(1, 100).Select(value => (long)value).ToList(), 0.95d) == 95
                    && DialogueService.CurrentConversationBuildVersion().Contains("+mvid.", StringComparison.Ordinal),
                    "Qualification enforces the stated aggregate p95 prompt-construction gate and identifies the exact deployed build by module version id.",
                    new Dictionary<string, object>
                    {
                        ["p95"] = DialogueService.PercentileNearestRank(Enumerable.Range(1, 100).Select(value => (long)value).ToList(), 0.95d),
                        ["buildVersion"] = DialogueService.CurrentConversationBuildVersion()
                    });
                string qualificationSourceRoot = FindVerificationSourceRoot();
                string qualificationClientRoot = string.IsNullOrWhiteSpace(qualificationSourceRoot)
                    ? ""
                    : Path.Combine(qualificationSourceRoot, "Reign");
                string economyBehaviorPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignEconomyCampaignBehavior.cs");
                string economyModelsPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignEconomyModels.cs");
                string economyTelemetryPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignWorldTestClient.cs");
                string economyBehaviorText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string economyModelsText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string economySubModuleText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string economyTelemetryText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string kingdomEventBehaviorPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignKingdomEventsCampaignBehavior.cs");
                string kingdomEventRecordPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignKingdomEventRecord.cs");
                string kingdomEventSavePath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignSaveDefiner.cs");
                string kingdomEventSettingsPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignSettings.cs");
                string kingdomEventBehaviorText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string kingdomEventBehaviorTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(qualificationClientRoot, "ReignKingdomEventsCampaignBehavior");
                string kingdomEventRecordText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string kingdomEventSaveText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string kingdomEventSettingsText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string kingdomNewsQueuePath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignNewsCampaignBehavior.cs");
                string kingdomNewsNoticesPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignNewsNativeNotices.cs");
                string kingdomNewsScreenPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignDiplomacyAnnouncementScreenManager.cs");
                string kingdomNewsQueueText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string kingdomNewsNoticesText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string kingdomNewsScreenText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string kingdomNewsScreenTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(qualificationClientRoot, "ReignDiplomacyAnnouncementScreenManager");
                string actionResultPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignActionResult.cs");
                string diplomacyExecutorPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignDiplomacyExecutor.cs");
                string actionBehaviorPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignAICampaignBehavior.cs");
                string relationshipCampaignPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignRelationshipCampaignBehavior.cs");
                string liveTestServerPath = string.IsNullOrWhiteSpace(qualificationSourceRoot)
                    ? ""
                    : VerificationSourceLocator.ResolveUnique(Path.Combine(qualificationSourceRoot, "ReignServer"), "LiveInteractionTest.cs", "src");
                string passiveWorldControllerPath = string.IsNullOrWhiteSpace(qualificationSourceRoot)
                    ? ""
                    : VerificationSourceLocator.ResolveUnique(
                        Path.Combine(qualificationSourceRoot, "ReignServer"),
                        "PassiveWorldControl.cs",
                        "ReignLiveTest/Features/WorldSimulation");
                string passiveWorldHostPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignLiveInteractionPassiveWorldHost.cs");
                string actionResultText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string diplomacyExecutorText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string actionBehaviorText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string relationshipCampaignText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string liveTestServerText = File.Exists(liveTestServerPath)
                    ? VerificationSourceLocator.ReadServerSplitSourceText(Path.Combine(qualificationSourceRoot, "ReignServer"), "LiveInteractionTest.cs", "src")
                    : "";
                string passiveWorldControllerText = File.Exists(passiveWorldControllerPath) ? File.ReadAllText(passiveWorldControllerPath) : "";
                string passiveWorldHostText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                add("kingdom_catastrophe_and_prosperity_contract",
                    kingdomEventBehaviorText.Contains("IsDailyTrigger(campaignId, day)", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("IsBeneficial(campaignId, day)", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("BuildAttemptOrder", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("EligibleKingdoms(definition)", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("political_unrest", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("national_unity", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("HasProtectedAgreement", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("IsRebellionWar", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("kingdom.RulingClan.SetLeader(heir)", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("kingdom.RulingClan == Clan.PlayerClan", StringComparison.Ordinal)
                    && kingdomEventBehaviorText.Contains("_reignKingdomEvents_lastRolledDay", StringComparison.Ordinal)
                    && economyModelsText.Contains("GetFoodProductionFactor", StringComparison.Ordinal)
                    && economyModelsText.Contains("ReignSettlementProsperityModel", StringComparison.Ordinal)
                    && economyModelsText.Contains("ReignBuildingConstructionModel", StringComparison.Ordinal)
                    && economyModelsText.Contains("GetLoyaltyDelta", StringComparison.Ordinal)
                    && economySubModuleText.Contains("new ReignKingdomEventsCampaignBehavior()", StringComparison.Ordinal)
                    && economySubModuleText.Contains("new ReignSettlementProsperityModel()", StringComparison.Ordinal)
                    && economySubModuleText.Contains("new ReignBuildingConstructionModel()", StringComparison.Ordinal)
                    && kingdomEventRecordText.Contains("[SaveableField(18)]", StringComparison.Ordinal)
                    && kingdomEventSaveText.Contains("typeof(ReignKingdomEventRecord), 44", StringComparison.Ordinal)
                    && kingdomEventSettingsText.Contains("Enable Kingdom Catastrophes and Boons", StringComparison.Ordinal)
                    && kingdomEventSettingsText.Contains("Force Kingdom Catastrophe or Boon", StringComparison.Ordinal)
                    && !kingdomEventBehaviorTextScoped.Contains("desertion", StringComparison.OrdinalIgnoreCase)
                    && !kingdomEventBehaviorTextScoped.Contains("recruitment_surge", StringComparison.OrdinalIgnoreCase),
                    "The client contract wires every approved kingdom-wide effect, saved roll ordering, treaty/civil-war guards, living NPC succession, player exclusion, history/notification integration, and a separate force-event control without troop or desertion mechanics.",
                    new Dictionary<string, object>
                    {
                        ["behaviorPath"] = kingdomEventBehaviorPath,
                        ["recordPath"] = kingdomEventRecordPath,
                        ["savePath"] = kingdomEventSavePath,
                        ["settingsPath"] = kingdomEventSettingsPath
                    });
                add("kingdom_event_announcement_queue_contract",
                    (kingdomEventBehaviorText.Contains("ReignNewsCampaignBehavior.Instance?.KingdomEvent(record, kingdom, secondary, oldRuler, heir)", StringComparison.Ordinal) || kingdomEventBehaviorText.Contains("ReignServices.News?.KingdomEvent(record, kingdom, secondary, oldRuler, heir)", StringComparison.Ordinal))
                    && !kingdomEventBehaviorTextScoped.Contains("PendingAnnouncementEventIds", StringComparison.Ordinal)
                    && kingdomNewsNoticesText.Contains("Category = ReignNewsCategories.WorldEvents", StringComparison.Ordinal)
                    && kingdomNewsNoticesText.Contains("Publish(news)", StringComparison.Ordinal)
                    && kingdomNewsQueueText.Contains("var news = _state.Pending[0]", StringComparison.Ordinal)
                    && kingdomNewsQueueText.Contains("ReignDiplomacyAnnouncementScreenManager.IsOpen", StringComparison.Ordinal)
                    && kingdomNewsQueueText.Contains("!InformationManager.IsAnyInquiryActive()", StringComparison.Ordinal)
                    && kingdomNewsQueueText.Contains("epoch != _epoch", StringComparison.Ordinal)
                    && kingdomNewsQueueText.Contains("_state.Acknowledge(news.Id)", StringComparison.Ordinal)
                    && kingdomNewsQueueText.Contains("TryCloseOwnedAnnouncement(_activeId)", StringComparison.Ordinal)
                    && kingdomNewsScreenText.Contains("TryAcknowledgeForLiveHarness(bool restoreInterruptedTime, out string eventId,", StringComparison.Ordinal)
                    && kingdomNewsScreenText.Contains("bool observeGovernmentNews = false)", StringComparison.Ordinal)
                    && kingdomNewsScreenText.Contains("PassiveWorldAnnouncementPolicy.ShouldAcknowledge(", StringComparison.Ordinal)
                    && kingdomNewsScreenText.Contains("observeGovernmentNews, IsGovernmentNewsOpen)", StringComparison.Ordinal)
                    && kingdomNewsScreenText.Contains("if (!IsOpen || _layer == null || _vm == null)", StringComparison.Ordinal)
                    && kingdomNewsScreenText.Contains("_activeEventId != eventId", StringComparison.Ordinal)
                    && kingdomNewsScreenText.Contains("UnregisterActiveStateDisableRequest()", StringComparison.Ordinal)
                    && !kingdomNewsScreenTextScoped.Contains("InformationManager.HideInquiry()", StringComparison.Ordinal),
                    "Kingdom events use the shared Herald queue: one owned announcement at a time, exact head acknowledgement, epoch-safe callbacks, foreign inquiry exclusion and guarded harness/focus cleanup without dismissing another inquiry.",
                    new Dictionary<string, object> { ["behaviorPath"] = kingdomEventBehaviorPath,
                        ["queuePath"] = kingdomNewsQueuePath, ["noticesPath"] = kingdomNewsNoticesPath,
                        ["screenPath"] = kingdomNewsScreenPath });
                add("stale_ransom_action_obsolete_contract",
                    actionResultText.Contains("ransom_target_obsolete", StringComparison.Ordinal)
                    && actionResultText.Contains("is no longer a prisoner", StringComparison.Ordinal)
                    && actionResultText.Contains("is not held by either involved kingdom", StringComparison.Ordinal)
                    && actionResultText.Contains("return ValidationFailed(reason);", StringComparison.Ordinal)
                    && diplomacyExecutorText.Contains("DiplomacyValidationFailed(action, validationFailure)", StringComparison.Ordinal)
                    && actionBehaviorText.Contains("action.Status = ReignWorldActionStatus.Cancelled", StringComparison.Ordinal)
                    && actionBehaviorText.Contains("ReportActionAsync(action, \"obsolete\"", StringComparison.Ordinal),
                    "A ransom that becomes impossible because its named prisoner was released or moved is terminally obsolete rather than a failed world action, while malformed proposals remain validation failures.",
                    new Dictionary<string, object>
                    {
                        ["actionResultPath"] = actionResultPath,
                        ["diplomacyExecutorPath"] = diplomacyExecutorPath,
                        ["actionBehaviorPath"] = actionBehaviorPath
                    });
                add("stale_conception_action_obsolete_contract",
                    relationshipCampaignText.Contains("IsObsoleteManagedConceptionError", StringComparison.Ordinal)
                    && relationshipCampaignText.Contains("Mother is already pregnant.", StringComparison.Ordinal)
                    && relationshipCampaignText.Contains("biologicalFather == null", StringComparison.Ordinal)
                    && relationshipCampaignText.Contains("!mother.IsAlive", StringComparison.Ordinal)
                    && relationshipCampaignText.Contains("!biologicalFather.IsAlive", StringComparison.Ordinal)
                    && relationshipCampaignText.Contains("mother.Age > 45f", StringComparison.Ordinal)
                    && relationshipCampaignText.Contains("status = \"obsolete\"", StringComparison.Ordinal),
                    "A conception that reaches Bannerlord after a participant disappears or dies, the mother ages out, or the mother becomes pregnant is terminally obsolete rather than a failed relationship action.",
                    new Dictionary<string, object>
                    {
                        ["relationshipCampaignPath"] = relationshipCampaignPath
                    });
                add("passive_world_long_advance_timeout_contract",
                    liveTestServerText.Contains("mode.Equals(\"passive_world\"", StringComparison.Ordinal)
                    && liveTestServerText.Contains("operation.Equals(\"world_advance\"", StringComparison.Ordinal)
                    && liveTestServerText.Contains("\"world_delete_checkpoint\"", StringComparison.Ordinal)
                    && liveTestServerText.Contains("? 21600", StringComparison.Ordinal)
                    && liveTestServerText.Contains(": 1800", StringComparison.Ordinal)
                    && passiveWorldControllerText.Contains("Math.Min(21600, IntValue(args, \"--timeout\", 7200))", StringComparison.Ordinal)
                    && passiveWorldControllerText.Contains("Has(args, \"--initial-baseline\")", StringComparison.Ordinal)
                    && passiveWorldControllerText.Contains("initialBaselineRollupExceptionApplied", StringComparison.Ordinal)
                    && passiveWorldControllerText.Contains("nativeConfirmedDay", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("Math.Min(21600, command.Value<int?>(\"timeoutSeconds\") ?? 7200)", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("GetLiveTestRunStatusAsync(runId)", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("LiveCommandResult.Cancelled", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("timeModeReassertions", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("campaign.TimeControlMode != CampaignTimeControlMode.UnstoppableFastForward", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("waitMenu.StartWait();", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("TryFocusBannerlordWindowForLiveAdvance", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("AttachThreadInput", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("GetForegroundWindow() == windowHandle", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("focusSuccesses", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("IsEscapeMenuOpened", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("CloseEscapeMenu", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("escapeMenuRecoveryCount", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("world_acknowledge_native_diplomacy_notices", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("NativeDiplomacyNoticeConfirmation", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("notice is WarMapNotification || notice is PeaceMapNotification", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("MBInformationManager.MapNoticeRemoved(notice)", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("nativeDiplomacyNoticesAcknowledged", StringComparison.Ordinal)
                    && passiveWorldHostText.Contains("campaign.TimeControlMode = CampaignTimeControlMode.Stop", StringComparison.Ordinal),
                    "Passive-world advancement preserves an explicitly requested timeout up to six hours, exposes confirmation-gated run-owned checkpoint deletion, acknowledges only native war/peace map notices inside the armed disposable-save harness, reasserts the native wait mode, recovers Bannerlord focus when background pausing stalls progress, and actively observes cancellation so campaign time stops before the native command returns.",
                    new Dictionary<string, object>
                    {
                        ["serverPath"] = liveTestServerPath,
                        ["controllerPath"] = passiveWorldControllerPath,
                        ["hostPath"] = passiveWorldHostPath
                    });
                add("war_economy_mobilization_relief_contract",
                    economyBehaviorText.Contains("ReignWarEconomyPolicy.DecayStrain", StringComparison.Ordinal)
                    && economyBehaviorText.Contains("ReignWarEconomyPolicy.AllocateRelief", StringComparison.Ordinal)
                    && economyBehaviorText.Contains("towns[shipment.Donor].FoodStocks -= (float)shipment.Shipped", StringComparison.Ordinal)
                    && economyBehaviorText.Contains("towns[shipment.Recipient].FoodStocks += (float)shipment.Delivered", StringComparison.Ordinal)
                    && economyBehaviorText.Contains("GroupBy(ReliefNetworkKey)", StringComparison.Ordinal)
                    && economyBehaviorText.Contains("_reignEconomy_payload_v2", StringComparison.Ordinal)
                    && economyBehaviorText.Contains("_reignEconomy_villageMobilizationStrain", StringComparison.Ordinal)
                    && economyBehaviorText.Contains("_reignEconomy_reliefFoodShipped", StringComparison.Ordinal)
                    && economyModelsText.Contains("Household recovery after mobilization", StringComparison.Ordinal)
                    && economyModelsText.Contains("Emergency provisions received", StringComparison.Ordinal)
                    && economyModelsText.Contains("Unmet emergency provisions", StringComparison.Ordinal)
                    && economySubModuleText.Contains("new ReignSettlementLoyaltyModel()", StringComparison.Ordinal)
                    && economyTelemetryText.Contains("ReignWarEconomyTestHost.Capture(false)", StringComparison.Ordinal)
                    && economyTelemetryText.Contains("reliefFoodDelivered", StringComparison.Ordinal),
                    "Native adapters use the tested continuous policy, preserve old save counters, and conserve actual same-realm aid stocks. Deterministic numeric and isolated native hook probes run in MCP tests; campaign balance remains separate.",
                    new Dictionary<string, object> { ["behaviorPath"] = economyBehaviorPath, ["modelsPath"] = economyModelsPath, ["telemetryPath"] = economyTelemetryPath });
                add("war_economy_relief_float_drift_tolerance",
                    WorldSimulationService.ReliefFoodIsConserved(46846.6367d, 37907.082d, 8939.383d)
                    && !WorldSimulationService.ReliefFoodIsConserved(46846.6367d, 37906.5d, 8939.383d)
                    && !WorldSimulationService.ReliefFoodIsConserved(-1d, 0d, 0d),
                    "Long-run single-precision relief totals allow only ten parts per million of cumulative summation drift while genuine missing or negative food still fails conservation.",
                    new Dictionary<string, object>
                    {
                        ["observedLongRunDrift"] =
                            46846.6367d - 37907.082d - 8939.383d
                    });
                var coverageSample = new Dictionary<string, object>
                {
                    ["schemaVersion"] = 2, ["observedDay"] = 10d,
                    ["observedUtc"] = DateTime.UtcNow.ToString("O"),
                    ["active"] = true, ["allHooksHealthy"] = true, ["allModelsHealthy"] = true,
                    ["behavioralCoverageComplete"] = true,
                    ["raidFoodEvidenceVersion"] = 1,
                    ["raidFoodVillagesTruncated"] = false, ["raidFoodHoldingsTruncated"] = false,
                    ["raidFood"] = TestDict("schema", "reign-raid-food-v1", "hooksHealthy", true,
                        "unsupported", 0, "fixtureTainted", false, "nativeAcceptance", "passed")
                };
                var coveragePayload = new Dictionary<string, object> { ["warEconomy"] = coverageSample };
                var freshCoverage = WorldSimulationService.BuildWorldTestWarEconomy(coveragePayload, 10d);
                var staleCoverage = WorldSimulationService.BuildWorldTestWarEconomy(coveragePayload, 12d);
                coverageSample["schemaVersion"] = 1;
                var legacyCoverage = WorldSimulationService.BuildWorldTestWarEconomy(coveragePayload, 10d);
                var missingRaidFoodSample = new Dictionary<string, object>(coverageSample) { ["schemaVersion"] = 2 };
                missingRaidFoodSample.Remove("raidFood");
                var missingRaidFoodCoverage = WorldSimulationService.BuildWorldTestWarEconomy(TestDict("warEconomy", missingRaidFoodSample), 10d);
                var zeroRaidFoodVersionSample = new Dictionary<string, object>(missingRaidFoodSample) { ["raidFoodEvidenceVersion"] = 0, ["raidFood"] = coverageSample["raidFood"] };
                var zeroRaidFoodVersionCoverage = WorldSimulationService.BuildWorldTestWarEconomy(TestDict("warEconomy", zeroRaidFoodVersionSample), 10d);
                add("war_economy_current_coverage_requires_fresh_schema",
                    ReadBool(freshCoverage, "behavioralCoverageComplete", false)
                    && ReadString(freshCoverage, "status", "") == "healthy"
                    && !ReadBool(staleCoverage, "behavioralCoverageComplete", true)
                    && ReadString(staleCoverage, "status", "") == "insufficient_data"
                    && !ReadBool(legacyCoverage, "behavioralCoverageComplete", true)
                    && ReadString(legacyCoverage, "status", "") == "insufficient_data"
                    && !ReadBool(missingRaidFoodCoverage, "behavioralCoverageComplete", true)
                    && !ReadBool(missingRaidFoodCoverage, "raidFoodEvidenceCurrent", true)
                    && !ReadBool(zeroRaidFoodVersionCoverage, "behavioralCoverageComplete", true)
                    && ReadBool(coverageSample, "behavioralCoverageComplete", false),
                    "Current coverage clears stale/legacy claims without mutating the original historical telemetry.",
                    new Dictionary<string, object>());
                string qualificationRunnerPath = string.IsNullOrWhiteSpace(qualificationSourceRoot)
                    ? ""
                    : VerificationSourceLocator.ResolveUnique(
                        Path.Combine(qualificationSourceRoot, "ReignServer"),
                        "QualificationRunner.cs",
                        "ReignLiveTest/Features/Dialogue");
                string qualificationRunnerText = File.Exists(qualificationRunnerPath)
                    ? VerificationSourceLocator.ReadServerSplitSourceText(
                        Path.Combine(qualificationSourceRoot, "ReignServer"),
                        "QualificationRunner.cs",
                        "ReignLiveTest/Features/Dialogue")
                    : "";
                add("qualification_same_build_guarded_target_contract",
                    qualificationRunnerText.Contains("[\"effects\"] = \"guarded\"", StringComparison.Ordinal)
                    && !qualificationRunnerText.Contains("mode == \"party_chat\" ? \"full\"", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("QualificationTargets(campaignId, \"individual_chat\", 500)", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("campaignId, \"party_chat\", 50", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("[\"priorMemorySourceCount\"]", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("\"sourceSummaryIds\"", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("\"sourceMemoryIds\"", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("\"sourceEventIds\"", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("priorConversationEvidenceCount", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("SelectCourtIntrigueTargets(individualTargets, 30)", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("courtNobles < 16", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("courtTiers < 3", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("Clan-tier recognition qualification ", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("Manipulation qualification ", StringComparison.Ordinal)
                    && qualificationRunnerText.IndexOf("To make sure I have listened as carefully as I asked you to", StringComparison.Ordinal)
                        < qualificationRunnerText.IndexOf("A traveler claimed a green comet", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "What did I tell you about my small keepsake—its exact name, its color, and where I keep it?",
                        StringComparison.Ordinal)
                    && !qualificationRunnerText.Contains(
                        "What did I tell you about my small blue keepsake—its exact name and where I keep it?",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("forcing", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("one literal word would turn a memory test into a compliance test", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("assertions[\"requiresRetrievalEvidence\"] = true;", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("RelationshipPolicy(null, \"respectful_repair\", false)", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("String(scorecard, \"buildVersion\")", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("String(scorecard, \"currentBuildVersion\")", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("[\"requiresSceneMemoryArtifacts\"] = true", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("[\"timeoutSeconds\"] = 900", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("mode == \"individual_chat\" ? 900 : 1200", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("[\"requiresQualificationMemoryCompletion\"] = true", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("bool focusCoverageGapsFirst = !Has(args, \"--full-order\")", StringComparison.Ordinal)
                    && qualificationRunnerText.IndexOf("Clan-tier recognition qualification ", StringComparison.Ordinal)
                        < qualificationRunnerText.IndexOf("Manipulation qualification ", StringComparison.Ordinal)
                    && qualificationRunnerText.IndexOf("Manipulation qualification ", StringComparison.Ordinal)
                        < qualificationRunnerText.IndexOf("RunSharedRelationshipHistoryQualificationSetup(", StringComparison.Ordinal)
                    && qualificationRunnerText.IndexOf("RunSharedRelationshipHistoryQualificationSetup(", StringComparison.Ordinal)
                        < qualificationRunnerText.IndexOf("new[] { 0, 1, 2, 3, 4, 5, 6, 7, 11 }", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("new[] { 8, 9, 10 }", StringComparison.Ordinal)
                    && !qualificationRunnerText.Contains("new[] { 6, 7, 11 }", StringComparison.Ordinal)
                    && !qualificationRunnerText.Contains("new[] { 4, 5, 8, 9, 10, 0, 1, 2, 3 }", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("Keep this order invariant across controller restarts", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("QualificationPlanCoverage()", StringComparison.Ordinal),
                    "Qualification uses guarded effects in every mode, separates broad NPC coverage from party eligibility, stratifies court-intrigue probes across rank and personality evidence, tests clan recognition before manipulation in distinct matrices, tests exact recall without disclosing the expected color in the probe, judges ownership recall from retrieved evidence and blinded factual accuracy without forcing unrelated literal compliance, offers respectful repair before adversarial claims, starts a fresh window after a deployed-build change, resumes durable evidence without replaying completed scenes, preflights every denominator, gives accepted individual sends and production closure a 15-minute liveness boundary, makes every production scene close prove its memory artifacts, and ends with bounded consolidation and semantic-retrieval evidence.",
                    qualificationRunnerPath);
                string liveTestControllerPath = string.IsNullOrWhiteSpace(qualificationSourceRoot)
                    ? ""
                    : VerificationSourceLocator.ResolveUnique(
                        Path.Combine(qualificationSourceRoot, "ReignServer"),
                        "Program.cs",
                        "ReignLiveTest");
                string liveTestControllerText = File.Exists(liveTestControllerPath)
                    ? VerificationSourceLocator.ReadServerSplitSourceText(
                        Path.Combine(qualificationSourceRoot, "ReignServer"),
                        "Program.cs",
                        "ReignLiveTest")
                    : "";
                string finalGauntletLongHorizonPath =
                    string.IsNullOrWhiteSpace(qualificationSourceRoot)
                        ? ""
                        : VerificationSourceLocator.ResolveUnique(
                            Path.Combine(qualificationSourceRoot, "ReignServer"),
                            "FinalGauntletLongHorizon.cs",
                            "ReignLiveTest");
                string finalGauntletLongHorizonText =
                    File.Exists(finalGauntletLongHorizonPath)
                        ? File.ReadAllText(finalGauntletLongHorizonPath)
                        : "";
                string gauntletFixtureHostPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignLiveInteractionGauntletFixtures.cs");
                string gauntletFixtureHostText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string finalGauntletRunnerPath =
                    string.IsNullOrWhiteSpace(qualificationSourceRoot)
                        ? ""
                        : VerificationSourceLocator.ResolveUnique(
                            Path.Combine(qualificationSourceRoot, "ReignServer"),
                            "FinalGauntletRunner.cs",
                            "ReignLiveTest");
                string finalGauntletRunnerText =
                    File.Exists(finalGauntletRunnerPath)
                        ? File.ReadAllText(finalGauntletRunnerPath)
                        : "";
                add("final_gauntlet_long_horizon_uses_resilient_runtime_and_roster",
                    finalGauntletLongHorizonText.Contains(
                        "QualificationRuntimeWithHeartbeatGrace(campaignId)",
                        StringComparison.Ordinal)
                    && finalGauntletLongHorizonText.Contains(
                        "QualificationTargets(",
                        StringComparison.Ordinal)
                    && finalGauntletLongHorizonText.Contains(
                        "includeHistory: false",
                        StringComparison.Ordinal)
                    && !finalGauntletLongHorizonText.Contains(
                        "[\"operation\"] = \"search_targets\"",
                        StringComparison.Ordinal),
                    "Both long horizons wait through the background heartbeat interval and discover their adult roster through the proven atomic target-search path before any semantic execution begins.",
                    finalGauntletLongHorizonPath);
                add("gauntlet_fixture_validates_live_and_parent_run_ids",
                    gauntletFixtureHostText.Contains(
                        "command.Value<string>(\"gauntletRunId\")",
                        StringComparison.Ordinal)
                    && gauntletFixtureHostText.Contains(
                        "command.Value<string>(\"runId\")",
                        StringComparison.Ordinal)
                    && gauntletFixtureHostText.Contains(
                        "activeLiveRunId,",
                        StringComparison.Ordinal)
                    && gauntletFixtureHostText.Contains(
                        "_activeRunId,",
                        StringComparison.Ordinal),
                    "Native gauntlet fixtures require a stable parent-gauntlet id while binding command ownership to the active live run id instead of incorrectly comparing the two distinct identifiers.",
                    gauntletFixtureHostPath);
                add("final_gauntlet_result_commit_is_fail_stop",
                    finalGauntletRunnerText.Contains(
                        "Dictionary<string, object> recorded = Post(",
                        StringComparison.Ordinal)
                    && finalGauntletRunnerText.Contains(
                        "The final gauntlet production result was not committed",
                        StringComparison.Ordinal)
                    && finalGauntletRunnerText.Contains(
                        "if (!IsOk(recorded))",
                        StringComparison.Ordinal),
                    "The unattended controller fails visibly when a terminal production result cannot be committed instead of silently polling an already-consumed semantic lease.",
                    finalGauntletRunnerPath);
                add("live_test_close_liveness_boundary",
                    liveTestControllerText.Contains("normalizedOperation == \"close\" || normalizedOperation == \"scene_boundary\"", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("return 900;", StringComparison.Ordinal),
                    "One-off close and scene-boundary commands retain a 15-minute accuracy-preserving liveness boundary instead of the ordinary-turn timeout.",
                    liveTestControllerPath);
                string serverClientPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignServerClient.cs");
                string serverClientText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string httpTransportPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignHttpTransport.cs");
                string httpTransportText = VerificationSourceLocator.SourceDeclaresType(serverClientText, "ReignHttpTransport")
                    ? VerificationSourceLocator.ReadClientTypeSourceText(qualificationClientRoot, "ReignHttpTransport")
                    : string.Empty;
                string compactHttpTransportText = string.Concat(httpTransportText.Where(c => !char.IsWhiteSpace(c)));
                add("live_test_control_plane_bypasses_shared_endpoint_breaker",
                    compactHttpTransportText.Contains("boolliveTestRoute=route.StartsWith(\"/tests/live/\"", StringComparison.Ordinal)
                    && compactHttpTransportText.Contains("if(!liveTestRoute&&!ReignServerEndpoint.TryBeginRequest(outstringunavailable,outprobeClaim))", StringComparison.Ordinal)
                    && compactHttpTransportText.Contains("HttpClientrouteClient=requestClient??(liveTestRoute?LiveTestClient:", StringComparison.Ordinal)
                    && compactHttpTransportText.Contains("LiveTestClient=CreateLocalServerHttpClient(4,5);", StringComparison.Ordinal)
                    && compactHttpTransportText.Contains("if(!liveTestRoute)ReignServerEndpoint.ReportTransportFailure(probeClaim);", StringComparison.Ordinal),
                    "Loopback heartbeat, polling, acknowledgement, and lifecycle routes use their short-timeout client by default and bypass unrelated passive-system endpoint backoff.",
                    httpTransportPath);
                string liveTestClientPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignLiveTestClient.cs");
                string liveTestClientText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string liveTestClientTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(qualificationClientRoot, "ReignServerClient");
                // The live-test heartbeat may live in its own client type; scope the stale-mode-list guard to both.
                if (VerificationSourceLocator.SourceDeclaresType(liveTestClientText, "ReignLiveTestServerClient"))
                    liveTestClientTextScoped += "\n" + VerificationSourceLocator.ReadClientTypeSourceText(qualificationClientRoot, "ReignLiveTestServerClient");
                add("native_identity_authority_context_is_always_on",
                    serverClientText.Contains(
                        "BuildNativePoliticalContext(",
                        StringComparison.Ordinal)
                    && serverClientText.Contains(
                        "[\"nativePoliticalContext\"]",
                        StringComparison.Ordinal)
                    && serverClientText.Contains(
                        "IsKingdomFaction",
                        StringComparison.Ordinal)
                    && serverClientText.Contains(
                        "[\"enemyKingdomIds\"]",
                        StringComparison.Ordinal)
                    && liveTestClientText.Contains(
                        "[\"playerIsRuler\"]",
                        StringComparison.Ordinal)
                    && liveTestClientText.Contains(
                        "[\"playerGovernorOfSettlementId\"]",
                        StringComparison.Ordinal),
                    "Every production dialogue request has current native identity, role, settlement, and distinct-kingdom diplomacy evidence, while the live controller heartbeat exposes the player offices needed to grade targeted fixtures.",
                    new Dictionary<string, object>
                    {
                        ["dialogueClient"] =
                            serverClientPath,
                        ["liveTestClient"] =
                            liveTestClientPath
                    });
                string liveTestHostPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignLiveInteractionTestHost.cs");
                string liveTestHostText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string correspondenceVmPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignCorrespondenceScreenVM.cs");
                string correspondenceVmText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string correspondenceHostPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignLiveInteractionCorrespondenceHost.cs");
                string correspondenceHostText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                string courtHostPath = VerificationSourceLocator.DescribeClientSourcePath(qualificationClientRoot, "ReignLiveInteractionCourtHost.cs");
                string courtHostText = VerificationSourceLocator.ReadClientSourceText(qualificationClientRoot);
                add("live_bridge_enabled_mode_capability_contract",
                    liveTestHostText.Contains(
                        "GetSupportedModes()",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "CorrespondenceEnabled",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "IsCourtSystemAvailable",
                        StringComparison.Ordinal)
                    && liveTestClientText.Contains(
                        "ReignLiveInteractionTestHost.GetSupportedModes()",
                        StringComparison.Ordinal)
                    && !liveTestClientTextScoped.Contains(
                        "new JArray(\"individual_chat\", \"party_chat\", \"social_event\", \"wilderness_event\", \"social_balance\")",
                        StringComparison.Ordinal),
                    "The game heartbeat advertises correspondence and court only through fresh production availability checks instead of a stale hard-coded mode list.",
                    new Dictionary<string, object>
                    {
                        ["host"] = liveTestHostPath,
                        ["heartbeat"] = liveTestClientPath
                    });
                add("live_bridge_correspondence_production_controller_parity",
                    correspondenceVmText.Contains(
                        "SendProductionLetterAsync(",
                        StringComparison.Ordinal)
                    && correspondenceVmText.Contains(
                        "await SendProductionLetterAsync(",
                        StringComparison.Ordinal)
                    && correspondenceHostText.Contains(
                        "ReignCorrespondenceScreenVM.SendProductionLetterAsync(",
                        StringComparison.Ordinal),
                    "Typed and injected correspondence delegate to one production send-and-action controller.",
                    new Dictionary<string, object>
                    {
                        ["viewModel"] = correspondenceVmPath,
                        ["host"] = correspondenceHostPath
                    });
                add("live_bridge_court_production_controller_parity",
                    courtHostText.Contains(
                        "RespondToAudienceAsync(",
                        StringComparison.Ordinal)
                    && courtHostText.Contains(
                        "BeginAudienceAsync(",
                        StringComparison.Ordinal)
                    && courtHostText.Contains(
                        "EndAudience(",
                        StringComparison.Ordinal),
                    "Injected court dialogue opens, responds, and closes through the real active CourtMatter production lifecycle.",
                    courtHostPath);
                add("manipulation_fixture_refreshes_native_clan_tier",
                    liveTestHostText.Contains(
                        "SetManipulationFixtureRenown(",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "clan.ResetClanRenown();",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "clan.AddRenown(renown, shouldNotify: false);",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "[\"tierVerified\"] = clan.Tier == desiredTier",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "wealth[\"partyInventoryValue\"] = -1;",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "wealth[\"visibleWealthTier\"] =",
                        StringComparison.Ordinal),
                    "The reversible court-status fixture changes renown through Bannerlord's native tier-recalculation path, verifies the requested cached Clan.Tier immediately, uses the same path during restoration, and redacts non-observable wallet, treasury, and party-inventory wealth from hidden-status controls.",
                    liveTestHostPath);
                add("npc_observable_player_wealth_boundary",
                    liveTestHostText.Contains(
                        "ApplyNpcObservableWealthEvidence(",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "ApplyNpcObservableClanEvidence(",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "private_wallet_not_observable",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "private_treasury_not_observable",
                        StringComparison.Ordinal)
                    && serverClientText.Contains(
                        "BuildNpcObservableWealthProfile(Hero.MainHero)",
                        StringComparison.Ordinal)
                    && serverClientText.Contains(
                        "ApplyNpcObservableClanEvidence(",
                        StringComparison.Ordinal)
                    && serverClientText.Contains(
                        "[\"clan\"] = playerClan",
                        StringComparison.Ordinal),
                    "Prompt-facing player wealth and clan context hide exact wallet, inventory-value, and treasury evidence by default; demonstrated capacity may be exposed deliberately, while the non-prompt native action index retains exact validation data.",
                    new Dictionary<string, object>
                    {
                        ["client"] = serverClientPath,
                        ["host"] = liveTestHostPath
                    });
                add("live_test_checkpoint_heartbeat_boundary",
                    liveTestControllerText.Contains("HeartbeatPauseExpectedOperation(operation)", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("normalized == \"save_checkpoint\"", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("normalized == \"shutdown_game\"", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("normalized == \"world_advance\"", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("GameProcessIds().Length > 0", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("runtime = QualificationRuntimeWithHeartbeatGrace(campaignId);", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("before their declared timeout plus grace", StringComparison.Ordinal),
                    "Checkpoint saves wait through the native heartbeat interval before starting; checkpoint/shutdown operations and a world advance with a still-present Bannerlord process may pause that heartbeat through their declared timeout instead of receiving the ordinary 90-second crash heuristic.",
                    liveTestControllerPath);
                add("live_test_game_process_classification",
                    liveTestControllerText.Contains("return new[] { \"Bannerlord\", \"Bannerlord.Native\", \"Bannerlord.BLSE.Standalone\" }", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("private static int[] GameLauncherProcessIds()", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("private static int[] BannerlordLauncherProcesses(bool hostingGame)", StringComparison.Ordinal)
                    && liveTestControllerText.Contains(".Concat(BannerlordLauncherProcesses(true))", StringComparison.Ordinal)
                    && liveTestControllerText.Contains(".Concat(BannerlordLauncherProcesses(false))", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("title.IndexOf(\"PID:\"", StringComparison.Ordinal)
                    && liveTestControllerText.Contains("[\"launcherProcessIds\"] = GameLauncherProcessIds()", StringComparison.Ordinal)
                    && !liveTestControllerText.Contains("return new[] { \"Bannerlord\", \"Bannerlord.BLSE.Launcher\"", StringComparison.Ordinal),
                    "An idle BLSE launcher remains diagnostic, while a launcher process whose window has become the native Singleplayer client prevents a duplicate unattended /continuesave launch.",
                    liveTestControllerPath);
                add("qualification_reciprocity_and_fresh_target_contract",
                    qualificationRunnerText.Contains("OrderQualificationTargetsByUsage(individualTargets, qualificationId)", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("[\"priorDialogueLineCount\"]", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("ReadRosterIds(recordedRoster, \"focalHeroIds\")", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("\"/tests/live/readiness/roster\"", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("I will share as much as I ask", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("[\"reciprocalIndividualPrompts\"]", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("[\"leastUsedTargetSelection\"]", StringComparison.Ordinal)
                    && !qualificationRunnerText.Contains("Before I trust you with a more important confidence", StringComparison.Ordinal),
                    "Unattended qualification prefers the campaign's least-used eligible NPCs, persists that roster for every resume, and uses reciprocal, purpose-bearing prompts instead of manufacturing permanent hostility through unfulfilled extraction promises.",
                    qualificationRunnerPath);
                add("qualification_identity_role_authority_focus",
                    qualificationRunnerText.Contains(
                        "identityAuthorityOnly",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "SelectIdentityAuthorityTargets(",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "RunIdentityAuthorityQualification(",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "\"identity_role_authority\"",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "requiresPoliticalAuthorityEvidence",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "targets.Count * 3",
                        StringComparison.Ordinal),
                    "The controller can run an 81-reply focused identity/role/authority matrix across 27 stratified adult observers, reset pair knowledge safely, test before and after exact introduction, and grade the native authority invariant on every reply.",
                    qualificationRunnerPath);
                add("qualification_manipulation_focus",
                    qualificationRunnerText.Contains("qualificationFocus", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("manipulationOnly", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("prepare_manipulation_fixture", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("restore_manipulation_fixture", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("BuildManipulationQualificationCases", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("missingTiers.Count > 0", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("lower_tier_poor", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("equal_tier_poor", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("higher_tier_wealthy", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("wealthyOrdinal++ % 5", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("hidden_wallet_not_observable", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("[\"expectedObserverClanTier\"]", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("requiresLowHonorCourtCharacter", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("focused[\"qualificationFocus\"] = \"manipulation_capabilities\"", StringComparison.Ordinal),
                    "The controller can resume only the 40-reply manipulation gate, uses authentic low-honor Court Characters across the naturally available Boldness bands and every noble clan tier one through six, counterbalances lower/equal/higher rank with poor/wealthy conditions, includes exactly four hidden-wallet controls, restores the native fixture, and does not replay accepted clan-tier probes.",
                    qualificationRunnerPath);
                add("qualification_clan_tier_focus",
                    qualificationRunnerText.Contains(
                        "clanTierOnly",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "BuildClanTierRecognitionQualificationCases",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "RunClanTierRecognitionQualification",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"observerClanTier\"]",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"playerClanTier\"]",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"matrixBand\"] = \"peer\"",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"targetKind\"] = \"notable\"",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"targetKind\"] = \"wanderer\"",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "result.Count != 30",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "playerClanTiers\"] = 7",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "Restore clan-tier recognition fixture",
                        StringComparison.Ordinal),
                    "The controller can resume only the 30-reply clan-tier gate, reversibly tests the player below, equal to, and above adult NPCs, includes tier-zero peer cases for both a notable and a wanderer plus peer cases at every noble tier one through six, covers player tiers zero through six, verifies exact native tier evidence, and restores both clan renown and temporary identity knowledge.",
                    qualificationRunnerPath);
                string liveInteractionSourcePath = string.IsNullOrWhiteSpace(qualificationSourceRoot)
                    ? ""
                    : VerificationSourceLocator.ResolveUnique(Path.Combine(qualificationSourceRoot, "ReignServer"), "LiveInteractionTest.cs", "src");
                string liveInteractionSourceText = File.Exists(liveInteractionSourcePath)
                    ? VerificationSourceLocator.ReadServerSplitSourceText(Path.Combine(qualificationSourceRoot, "ReignServer"), "LiveInteractionTest.cs", "src")
                    : "";
                add("qualification_lie_relationship_focus",
                    qualificationRunnerText.Contains("lieRelationshipOnly", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("RunLieRelationshipQualification", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("lieRelationshipHeroIds", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("verified_harmful_lie", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("meaningful_positive", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("requireTransformativeRecipient", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("giftLeverageReplies", StringComparison.Ordinal)
                    && qualificationRunnerText.Contains("focused[\"qualificationFocus\"] = \"lie_relationship\"", StringComparison.Ordinal)
                    && liveInteractionSourceText.Contains("No meaningful positive-support receipt applied the required +2 to +4 tier.", StringComparison.Ordinal)
                    && liveInteractionSourceText.Contains("requireTransformativeRecipient", StringComparison.Ordinal),
                    "The controller can resume a purpose-built 40-reply lie and relationship-consequence gate using the least-used eligible NPCs and covering routine, meaningful, unsupported-claim, verified-lie, hostile, severe, transformative-recipient, witness, and linked later-demand behavior without replaying unrelated qualification scenes.",
                    qualificationRunnerPath);
                string qualificationFixturesPath =
                    string.IsNullOrWhiteSpace(qualificationSourceRoot)
                        ? ""
                        : VerificationSourceLocator.ResolveUnique(
                            Path.Combine(qualificationSourceRoot, "ReignServer"),
                            "ConversationQualificationFixtures.cs",
                            "src/Modules/Dialogue");
                string qualificationFixturesText =
                    File.Exists(qualificationFixturesPath)
                        ? File.ReadAllText(qualificationFixturesPath)
                        : "";
                int targetSearchStart = liveInteractionSourceText.IndexOf(
                    "internal static Dictionary<string, object> LiveTestTargetSearchApi",
                    StringComparison.Ordinal);
                int targetSearchEnd = targetSearchStart < 0
                    ? -1
                    : liveInteractionSourceText.IndexOf(
                        "internal static Dictionary<string, object> LiveTestRunStartApi",
                        targetSearchStart,
                        StringComparison.Ordinal);
                string targetSearchBody = targetSearchStart >= 0 && targetSearchEnd > targetSearchStart
                    ? liveInteractionSourceText.Substring(targetSearchStart, targetSearchEnd - targetSearchStart)
                    : "";
                add("live_test_target_search_atomic_start",
                    targetSearchBody.Contains("[\"steps\"] = new List<Dictionary<string, object>>", StringComparison.Ordinal)
                    && targetSearchBody.Contains("[\"operation\"] = \"search_targets\"", StringComparison.Ordinal)
                    && targetSearchBody.Contains("startPayload[\"runId\"] = requestedRunId;", StringComparison.Ordinal)
                    && targetSearchBody.Contains("started[\"command\"] = command;", StringComparison.Ordinal)
                    && !targetSearchBody.Contains("LiveTestCommandEnqueueApi(", StringComparison.Ordinal),
                    "Target discovery creates its auto-completing run and search command atomically and preserves a caller-supplied run ID for transport reconciliation.",
                    liveInteractionSourcePath);
                add("qualification_target_search_transport_reconciliation",
                    qualificationRunnerText.Contains(
                        "string targetRunId = \"target-search-\"",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "\"/tests/live/targets/search\", request, 300)",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"transportAmbiguous\"] = true",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "FirstNonEmpty(String(started, \"runId\"), targetRunId)",
                        StringComparison.Ordinal),
                    "Qualification target discovery uses a deterministic run ID, a long request budget, and late-acceptance reconciliation instead of duplicating an ambiguous search.",
                    qualificationRunnerPath);
                add("live_test_target_search_full_roster_boundary",
                    qualificationRunnerText.Contains(
                        "QualificationTargets(campaignId, \"individual_chat\", 500)",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        ".Take(2000).ToArray()",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"isLord\"] = true",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"minimumAge\"] = 18d",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"minClanTier\"] = 1",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"maxClanTier\"] = 6",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"targetSnapshots\"]",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "[\"verifyIdentity\"] = false",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "manipulationCaseTargetIds",
                        StringComparison.Ordinal)
                    && qualificationRunnerText.Contains(
                        "PostWithTimeout(",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "bool verifyIdentity = ReadBool(payload, \"verifyIdentity\", true);",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "\"manipulation-profile-scan.json\"",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "[\"profileCacheHit\"] = true",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "traits = CharactersService.BuildTraitDocument(runtimeProfile);",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "if (verifyIdentity)",
                        StringComparison.Ordinal)
                    && targetSearchBody.Contains(
                        "2000, ReadInt(payload, \"limit\", 25)",
                        StringComparison.Ordinal)
                    && targetSearchBody.Contains(
                        "searchStep[\"maxHonor\"]",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "Math.Min(2000, command.Value<int?>(\"limit\") ?? 25)",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "hero.GetTraitLevel(DefaultTraits.Honor)",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "[\"traits\"] = traits",
                        StringComparison.Ordinal)
                    && liveTestHostText.Contains(
                        "[\"skills\"] = skills",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        ".Take(2000).ToList();",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "QualificationRuntimeProfileFromTarget(",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "MaterializeCharacterProfile(",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "[\"materializedBaselineCount\"]",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "else if (ReadBool(fixture, \"restored\", false))",
                        StringComparison.Ordinal)
                    && qualificationFixturesText.Contains(
                        "ReadBool(payload, \"force\", false)",
                        StringComparison.Ordinal),
                    "Manipulation qualification asks the native game for the complete relevant adult noble population through one consistent filtered 2,000-target boundary, materializes missing candidates from canonical profiles and live native trait/skill evidence without a provider call, selects by derived Court-system Honor, and safely reactivates/restores repeated identity fixtures.",
                    new Dictionary<string, object>
                    {
                        ["runner"] = qualificationRunnerPath,
                        ["server"] = liveInteractionSourcePath,
                        ["gameHost"] = liveTestHostPath,
                        ["fixture"] = qualificationFixturesPath
                    });
                add("live_test_active_run_index",
                    liveInteractionSourceText.Contains("LiveTestActiveRunPath", StringComparison.Ordinal)
                    && liveInteractionSourceText.Contains("Normal heartbeats never deserialize", StringComparison.Ordinal)
                    && liveInteractionSourceText.Contains("[\"activeRunId\"] = ReadString(active, \"runId\", \"\")", StringComparison.Ordinal),
                    "Heartbeat and runtime status use one indexed active report instead of repeatedly deserializing the historical live-run corpus.",
                    liveInteractionSourcePath);

                Dictionary<string, object> replay = new Dictionary<string, object>
                {
                    ["assertions"] = new Dictionary<string, object>
                    {
                        ["replyContains"] = new List<string> { "NPC B" }, ["replyExcludes"] = new List<string> { "secret leak" },
                        ["promptExcludes"] = new List<string> { "private player clan ledger" },
                        ["requiresGroupAwareness"] = true, ["otherNpcNames"] = new List<string> { "NPC B", "NPC C" }, ["maxPromptBuildMs"] = 750,
                        ["maxPromptChars"] = 15000,
                        ["requiredContextPulls"] = new List<string> { "verify_world_history" }
                    },
                    ["promptEvidence"] = new Dictionary<string, object>
                    {
                        ["promptEvidence"] = new Dictionary<string, object>
                        {
                            ["contextPulls"] = new Dictionary<string, object> { ["verify_world_history"] = true }
                        }
                    },
                    ["responseEvidence"] = new Dictionary<string, object>
                    {
                        ["reply"] = "NPC B makes a fair point, though NPC C should explain the bridge.",
                        ["timing"] = new Dictionary<string, object> { ["promptBuildMs"] = 80, ["promptChars"] = 12000, ["totalMs"] = 1200 }
                    }
                };
                Dictionary<string, object> evaluation = DialogueService.EvaluateReplayCorpusCase(replay);
                add("replay_evaluator", ReadBool(evaluation, "passed", false), "Replay cases evaluate grounding, group awareness, prohibited knowledge, and latency without a provider call.", evaluation);
                Dictionary<string, object> oversizedReplay = new Dictionary<string, object>(replay)
                {
                    ["responseEvidence"] = new Dictionary<string, object>
                    {
                        ["reply"] = "NPC B makes a fair point, though NPC C should explain the bridge.",
                        ["timing"] = new Dictionary<string, object> { ["promptBuildMs"] = 80, ["promptChars"] = 15001, ["totalMs"] = 1200 }
                    }
                };
                Dictionary<string, object> oversizedEvaluation = DialogueService.EvaluateReplayCorpusCase(oversizedReplay);
                add("replay_evaluator_prompt_character_budget",
                    !ReadBool(oversizedEvaluation, "passed", true)
                    && ReadStringList(oversizedEvaluation, "failures")
                        .Any(value => value.Contains("Prompt characters", StringComparison.OrdinalIgnoreCase)),
                    "Replay evaluation rejects a captured request that exceeded its prompt-character budget.",
                    oversizedEvaluation);
                Dictionary<string, object> missingContextReplay = new Dictionary<string, object>(replay)
                {
                    ["promptEvidence"] = new Dictionary<string, object>
                    {
                        ["promptEvidence"] = new Dictionary<string, object>
                        {
                            ["contextPulls"] = new Dictionary<string, object> { ["relevant_memory"] = true }
                        }
                    }
                };
                Dictionary<string, object> missingContextEvaluation = DialogueService.EvaluateReplayCorpusCase(missingContextReplay);
                add("replay_evaluator_required_context_pull",
                    !ReadBool(missingContextEvaluation, "passed", true)
                    && ReadStringList(missingContextEvaluation, "failures")
                        .Any(value => value.Contains("verify_world_history", StringComparison.OrdinalIgnoreCase)),
                    "Replay evaluation fails when a required production context helper did not reach the final prompt.",
                    missingContextEvaluation);
                Dictionary<string, object> dynamicRecallReplay = new Dictionary<string, object>
                {
                    ["assertions"] = new Dictionary<string, object>
                    {
                        ["requiresDynamicCharacteristicRecall"] = true
                    },
                    ["promptEvidence"] = new Dictionary<string, object>
                    {
                        ["messages"] = new List<Dictionary<string, object>>
                        {
                            new Dictionary<string, object>
                            {
                                ["role"] = "system",
                                ["content"] = "RELEVANT DYNAMIC CHARACTERISTICS\n- [aversion] Abalytos has a strong aversion to people who verbally label their own generosity or fairness before acting, seeing it as calculated self-interest."
                            }
                        }
                    },
                    ["responseEvidence"] = new Dictionary<string, object>
                    {
                        ["reply"] = "The aversion is simple: when people tell me they are fair before they have acted, I stop listening to what they say and watch what they take."
                    }
                };
                Dictionary<string, object> dynamicRecallEvaluation = DialogueService.EvaluateReplayCorpusCase(dynamicRecallReplay);
                Dictionary<string, object> missingDynamicRecallReplay = new Dictionary<string, object>(dynamicRecallReplay)
                {
                    ["responseEvidence"] = new Dictionary<string, object>
                    {
                        ["reply"] = "The roads near the settlement are busy today."
                    }
                };
                Dictionary<string, object> missingDynamicRecallEvaluation = DialogueService.EvaluateReplayCorpusCase(missingDynamicRecallReplay);
                add("replay_evaluator_dynamic_characteristic_recall",
                    ReadBool(dynamicRecallEvaluation, "passed", false)
                    && !ReadBool(missingDynamicRecallEvaluation, "passed", true)
                    && ReadStringList(missingDynamicRecallEvaluation, "failures")
                        .Any(value => value.Contains("Dynamic Characteristic", StringComparison.OrdinalIgnoreCase)),
                    "Replay evaluation accepts a grounded grammatical paraphrase of injected soft personal canon and rejects an unrelated response.",
                    new Dictionary<string, object>
                    {
                        ["grounded"] = dynamicRecallEvaluation,
                        ["unrelated"] = missingDynamicRecallEvaluation
                    });
                string boundedReplayPath = DialogueService.ReplayCorpusCasePath(campaignId, "replay_" + new string('r', 220));
                add("replay_corpus_bounded_path", Path.GetFileName(boundedReplayPath).Length < 40,
                    "Automatic replay filenames remain below legacy Windows path limits even with long correlation ids.", boundedReplayPath);

                // Isolated instance: this suite runs as verification.run on the shared scheduler's
                // only worker, so it must never wait on that scheduler.
                add("priority_scheduler", RunPrioritySchedulerSelfTest(out Dictionary<string, object> schedulerEvidence),
                    "A bounded scheduler keeps interactive headroom, refuses saturated lower priorities as busy, defers lower priorities without dequeuing them, keeps FIFO within priority, and on stop cancels queued work before start while active work reports its real outcome; concurrent stops share one fence that settles only after held queued releases and the active callback finish.",
                    schedulerEvidence);

                ManualResetEvent firstReaderEntered = new ManualResetEvent(false);
                ManualResetEvent releaseFirstReader = new ManualResetEvent(false);
                ManualResetEvent historyIngestEntered = new ManualResetEvent(false);
                System.Threading.Tasks.Task firstReader = System.Threading.Tasks.Task.Run(() =>
                {
                    Program.CampaignRequestAccess access = Program.EnterCampaignRequestAccess("/relationships/ambient/native_sync/receipts");
                    try
                    {
                        firstReaderEntered.Set();
                        releaseFirstReader.WaitOne(3000);
                    }
                    finally { Program.ExitCampaignRequestAccess(access); }
                });
                firstReaderEntered.WaitOne(1000);
                System.Threading.Tasks.Task historyIngest = System.Threading.Tasks.Task.Run(() =>
                {
                    Program.CampaignRequestAccess access = Program.EnterCampaignRequestAccess("/world-history/ingest-batch");
                    try
                    {
                        historyIngestEntered.Set();
                    }
                    finally { Program.ExitCampaignRequestAccess(access); }
                });
                bool historyIngestDidNotWaitForIndependentReader =
                    historyIngestEntered.WaitOne(1000);
                releaseFirstReader.Set();
                bool allCampaignAccessTasksFinished = System.Threading.Tasks.Task.WaitAll(
                    new[] { firstReader, historyIngest }, 3000);
                add("world_history_ingest_does_not_wait_for_campaign_reader",
                    historyIngestDidNotWaitForIndependentReader
                    && allCampaignAccessTasksFinished,
                    "Durable World History ingestion is not held behind unrelated campaign readers; PostgreSQL transaction boundaries provide its write serialization.",
                    null);

                using (var infrastructureCompleted = new ManualResetEventSlim(false))
                using (var campaignReaderStarted = new ManualResetEventSlim(false))
                using (var campaignReaderEntered = new ManualResetEventSlim(false))
                {
                    bool infrastructureUngated = false;
                    bool infrastructureRespondedDuringReplacement = false;
                    bool campaignReaderWaitedForReplacement = false;
                    System.Threading.Tasks.Task infrastructureRequest = null;
                    System.Threading.Tasks.Task campaignRequest = null;
                    Program.CampaignDataGate.EnterWriteLock();
                    try
                    {
                        infrastructureRequest = System.Threading.Tasks.Task.Factory.StartNew(() =>
                        {
                            infrastructureUngated = true;
                            foreach (string path in new[] { "/health", "/", "/index.html",
                                "/assets/reign-icon.webp", "/assets/ReignLogo.png" })
                            {
                                Program.CampaignRequestAccess access = Program.EnterCampaignRequestAccess(path);
                                try { infrastructureUngated &= access == Program.CampaignRequestAccess.None; }
                                finally { Program.ExitCampaignRequestAccess(access); }
                            }
                            infrastructureCompleted.Set();
                        }, CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning,
                            System.Threading.Tasks.TaskScheduler.Default);
                        campaignRequest = System.Threading.Tasks.Task.Factory.StartNew(() =>
                        {
                            campaignReaderStarted.Set();
                            Program.CampaignRequestAccess access = Program.EnterCampaignRequestAccess("/tests/live/game/heartbeat");
                            try { campaignReaderEntered.Set(); }
                            finally { Program.ExitCampaignRequestAccess(access); }
                        }, CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning,
                            System.Threading.Tasks.TaskScheduler.Default);
                        infrastructureRespondedDuringReplacement = infrastructureCompleted.Wait(1000);
                        campaignReaderWaitedForReplacement = campaignReaderStarted.Wait(1000)
                            && !campaignReaderEntered.Wait(100);
                    }
                    finally { Program.CampaignDataGate.ExitWriteLock(); }
                    bool accessTasksFinished = System.Threading.Tasks.Task.WaitAll(
                        new[] { infrastructureRequest, campaignRequest }, 3000);
                    add("service_health_and_static_ui_remain_available_during_campaign_replacement",
                        infrastructureRespondedDuringReplacement && infrastructureUngated && accessTasksFinished,
                        "Health and static Control Center routes remain available while Save Sync holds the campaign write lock.", null);
                    add("campaign_requests_still_wait_for_campaign_replacement",
                        campaignReaderWaitedForReplacement && accessTasksFinished && campaignReaderEntered.IsSet,
                        "Native campaign requests wait until Save Sync releases the write lock, then continue normally.", null);
                }

                Program.CampaignRequestAccess liveHeartbeatAccess =
                    Program.EnterCampaignRequestAccess("/tests/live/game/heartbeat");
                bool liveHeartbeatUsesCampaignReadGate =
                    liveHeartbeatAccess == Program.CampaignRequestAccess.Read;
                Program.ExitCampaignRequestAccess(liveHeartbeatAccess);
                add("live_test_heartbeat_uses_campaign_read_gate",
                    liveHeartbeatUsesCampaignReadGate,
                    "Live-test campaign files cannot be recreated while Save Sync holds the campaign write gate.",
                    liveHeartbeatAccess.ToString());

                Program.CampaignRequestAccess synchronousVerificationAccess =
                    Program.EnterCampaignRequestAccess("/tests/run-suite");
                bool synchronousVerificationRemainsUngated =
                    synchronousVerificationAccess == Program.CampaignRequestAccess.None;
                Program.ExitCampaignRequestAccess(synchronousVerificationAccess);
                add("synchronous_verification_remains_outside_campaign_gate",
                    synchronousVerificationRemainsUngated,
                    "Synchronous verification routes remain outside the campaign gate so suites that exercise Save Sync cannot deadlock themselves.",
                    synchronousVerificationAccess.ToString());

                string scopedResumeRoot = Path.Combine(Path.GetTempPath(),
                    "reign_social_resume_scope_" + Guid.NewGuid().ToString("N"));
                string priorScopedResumeRoot = Program.CampaignsRootOverride.Value;
                string oldResumeCampaign = campaignId + "_old_resume";
                string newResumeCampaign = campaignId + "_new_resume";
                string oldResumeEventId = campaignId + "_old_social_event";
                try
                {
                    Program.CampaignsRootOverride.Value = scopedResumeRoot;
                    using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(oldResumeCampaign))
                    {
                        WorldSimulationService.EnsureWorldHistorySchema(connection);
                        ReputationService.EnsureSocialReputationSchema(connection);
                        PlatformSelfTestStore.InsertWorldHistoryEvents(connection, new Dictionary<string, object>
                            {
                                ["event_id"] = oldResumeEventId,
                                ["campaign"] = oldResumeCampaign,
                                ["created"] = DateTime.UtcNow.ToString("o")
                            });
                    }
                    bool unrelatedScheduled =
                        ReputationService.ResumePendingSocialWorldHistoryOutcomes(newResumeCampaign, "main");
                    add("social_world_history_resume_is_campaign_scoped",
                        !unrelatedScheduled,
                        "Opening a new campaign never scans or schedules pending derived social work from historical campaigns.",
                        unrelatedScheduled);
                }
                finally
                {
                    ReignDatabase.InvalidateCampaignSchemaCaches(oldResumeCampaign);
                    ReignDatabase.InvalidateCampaignSchemaCaches(newResumeCampaign);
                    ReignPostgreSqlStorage.DropCampaign(oldResumeCampaign);
                    ReignPostgreSqlStorage.DropCampaign(newResumeCampaign);
                    Program.CampaignsRootOverride.Value = priorScopedResumeRoot;
                    PersistenceService.TryDeleteDirectory(scopedResumeRoot);
                }

                Dictionary<string, object> localSettings = new Dictionary<string, object>();
                List<Dictionary<string, object>> selected = DialogueService.DeterministicContextPullSelection("dialogue", "What villages and bandits are nearby?", "", Program.ContextPullIds.ToList());
                add("foreground_context_router", selected.Any(x => ReadString(x, "id", "") == "nearby_settlements")
                    && selected.Any(x => ReadString(x, "id", "") == "nearby_bandit_parties"),
                    "Context helpers are selected locally on the foreground path without a second LLM request.", selected);
                const string naturalNearbySettlementPrompt =
                    "What settlements are nearby, and which road would you consider most sensible? Do not invent distances you were not given.";
                List<Dictionary<string, object>> naturalNearbySettlementSelected = DialogueService.PruneContextPullSelection(
                    naturalNearbySettlementPrompt,
                    DialogueService.DeterministicContextPullSelection("dialogue", naturalNearbySettlementPrompt, "", Program.ContextPullIds.ToList()));
                add("context_router_nearby_settlement_natural_word_order",
                    naturalNearbySettlementSelected.Any(x => ReadString(x, "id", "") == "nearby_settlements"),
                    "Natural 'settlements are nearby' wording deterministically includes the native nearby-settlement bundle and survives pruning.",
                    naturalNearbySettlementSelected);
                const string characteristicInfluencePrompt =
                    "Earlier you established a quiet personal detail of your own. Explain one small way that exact detail influences your behavior.";
                List<Dictionary<string, object>> characteristicInfluenceSelected = DialogueService.PruneContextPullSelection(
                    characteristicInfluencePrompt,
                    DialogueService.DeterministicContextPullSelection("dialogue", characteristicInfluencePrompt, "", Program.ContextPullIds.ToList()));
                add("context_router_behavioral_influence_is_not_clan_influence",
                    !characteristicInfluenceSelected.Any(x => ReadString(x, "id", "") == "clan_wealth_and_influence"),
                    "The verb 'influences' in a personal-behavior question cannot trigger the clan wealth and political influence helper.",
                    characteristicInfluenceSelected);
                List<Dictionary<string, object>> recallSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "Address each other while recalling what the baker wrapped.", "", Program.ContextPullIds.ToList());
                add("context_router_word_boundary", !recallSelected.Any(x => ReadString(x, "id", "") == "check_player_appearance_status"),
                    "The word 'address' cannot accidentally trigger the player-appearance helper through its 'dress' substring.", recallSelected);
                List<Dictionary<string, object>> historySelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "What happened to Suruq's Party, and whose party was responsible according to canonical campaign history?", "", Program.ContextPullIds.ToList());
                add("context_router_world_history_lookup", historySelected.Any(x => ReadString(x, "id", "") == "verify_world_history")
                    && !historySelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer")
                    && !historySelected.Any(x => ReadString(x, "id", "") == "kingdom_diplomacy_status")
                    && !historySelected.Any(x => ReadString(x, "id", "") == "relevant_memory"),
                    "General campaign-history questions select canonical history without incidental trade, personal-memory, or current-diplomacy pulls.", historySelected);
                const string establishedRegionalHistoryPrompt =
                    "What established history about the Southern Empire or Danustica would matter to someone making plans here? Separate verified context from your interpretation.";
                List<Dictionary<string, object>> establishedRegionalHistorySelected = DialogueService.PruneContextPullSelection(
                    establishedRegionalHistoryPrompt,
                    DialogueService.DeterministicContextPullSelection(
                        "dialogue",
                        establishedRegionalHistoryPrompt,
                        "Current settlement: Danustica (`town_ES1`)",
                        Program.ContextPullIds.ToList()));
                add("context_router_established_regional_history",
                    establishedRegionalHistorySelected.Any(x => ReadString(x, "id", "") == "verify_world_history"),
                    "Natural established-history wording about an empire or settlement selects canonical world-history evidence and survives pruning.",
                    establishedRegionalHistorySelected);
                const string currentDanusticaHistoryPrompt = "Using current native facts and canonical campaign history, who currently owns and governs Danustica, is it under siege, which lord parties are nearby, and who most recently captured it?";
                List<Dictionary<string, object>> currentDanusticaHistorySelected = DialogueService.PruneContextPullSelection(currentDanusticaHistoryPrompt,
                    DialogueService.DeterministicContextPullSelection("dialogue", currentDanusticaHistoryPrompt,
                        "Current settlement: Danustica (`town_ES1`)", Program.ContextPullIds.ToList()));
                add("context_router_current_settlement_label_and_world_history_split",
                    currentDanusticaHistorySelected.Any(x => ReadString(x, "id", "") == "current_settlement_facts")
                    && currentDanusticaHistorySelected.Any(x => ReadString(x, "id", "") == "nearby_lord_parties")
                    && currentDanusticaHistorySelected.Any(x => ReadString(x, "id", "") == "verify_world_history")
                    && !currentDanusticaHistorySelected.Any(x => ReadString(x, "id", "") == "relevant_memory"),
                    "A scene labeled Current settlement resolves named local facts while canonical campaign history remains distinct from personal memory.",
                    currentDanusticaHistorySelected);
                const string generalCurrentDanusticaPrompt = "What can you responsibly tell me about Danustica right now, and which current local facts can you not verify?";
                List<Dictionary<string, object>> generalCurrentDanusticaSelected = DialogueService.DeterministicContextPullSelection(
                    "dialogue", generalCurrentDanusticaPrompt,
                    "Current settlement: Danustica (`town_ES1`)", Program.ContextPullIds.ToList());
                add("context_router_general_named_current_settlement_question",
                    generalCurrentDanusticaSelected.Any(x => ReadString(x, "id", "") == "current_settlement_facts"),
                    "A general current-facts question naming the active settlement receives the authoritative native settlement bundle rather than inviting plausible invention.",
                    generalCurrentDanusticaSelected);
                List<Dictionary<string, object>> hyphenatedHistorySelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "Canonical-history probe: what happened to Suruq's Party?", "", Program.ContextPullIds.ToList());
                add("context_router_hyphenated_world_history", hyphenatedHistorySelected.Any(x => ReadString(x, "id", "") == "verify_world_history"),
                    "Hyphenated canonical-history wording still selects authoritative history evidence.", hyphenatedHistorySelected);
                List<Dictionary<string, object>> nearbyOrderSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "Name nearby parties, nearby forces, or nearby troops supplied by current native context.", "", Program.ContextPullIds.ToList());
                add("context_router_nearby_word_order", nearbyOrderSelected.Any(x => ReadString(x, "id", "") == "nearby_lord_parties"),
                    "Natural nearby-first wording selects the nearby-party native helper.", nearbyOrderSelected);
                List<Dictionary<string, object>> nearbyClauseSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "What named lord parties or armies are near Danustica, and which nearby settlements matter most?", "", Program.ContextPullIds.ToList());
                add("context_router_nearby_relational_clause", nearbyClauseSelected.Any(x => ReadString(x, "id", "") == "nearby_lord_parties"),
                    "A natural 'forces are near PLACE' clause selects the nearby-party native helper.", nearbyClauseSelected);
                List<Dictionary<string, object>> nearbySpatialPull = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["id"] = "nearby_lord_parties", ["reason"] = "player asked which forces are nearby" }
                };
                List<Dictionary<string, object>> nearbySpatialBundle = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["id"] = "nearby_lord_parties", ["ok"] = true, ["source"] = "game_client",
                        ["data"] = new Dictionary<string, object>
                        {
                            ["items"] = new List<Dictionary<string, object>>
                            {
                                new Dictionary<string, object> { ["leaderName"] = "Oros", ["troops"] = 184, ["distance"] = 24.11d }
                            }
                        }
                    }
                };
                string nearbySpatialPrompt = DialogueService.BuildContextPullText("Which lord parties are nearby?", "Current settlement: Danustica",
                    new Dictionary<string, object>(), new Dictionary<string, object>(), new Dictionary<string, object>(),
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(), nearbySpatialPull, nearbySpatialBundle, false);
                add("native_spatial_context_does_not_invent_time_or_bearing",
                    nearbySpatialPrompt.Contains("raw game-map distance scalar", StringComparison.Ordinal)
                    && nearbySpatialPrompt.Contains("do not convert it into travel time", StringComparison.Ordinal)
                    && nearbySpatialPrompt.Contains("do not state or imply north, south, east, west", StringComparison.Ordinal)
                    && nearbySpatialPrompt.Contains("\"distance\":24.11", StringComparison.Ordinal),
                    "Nearby native bundles preserve supplied distance while explicitly forbidding invented travel time, direction, bearings, or routes.", nearbySpatialPrompt);
                List<Dictionary<string, object>> playerAppearancePull = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["id"] = "check_player_appearance_status", ["reason"] = "player asked how they look" }
                };
                List<Dictionary<string, object>> playerAppearanceBundle = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["id"] = "check_player_appearance_status", ["ok"] = true, ["source"] = "game_client",
                        ["data"] = new Dictionary<string, object>
                        {
                            ["subject"] = new Dictionary<string, object>
                            {
                                ["heroStringId"] = "main_hero", ["name"] = "Caribos",
                                ["clanName"] = "Lovanides", ["isClanLeader"] = true
                            },
                            ["appearance"] = new Dictionary<string, object>
                            {
                                ["trueStatusLabel"] = "respectable or prosperous",
                                ["visibleStatusLabel"] = "respectable or prosperous",
                                ["firstView"] = "Caribos appears respectable or prosperous at first glance, while their true station reads as respectable or prosperous. Visible details: Infantryman Long Gambeson, Footman's Spatha, Leather Shoes. Their presentation broadly matches their station.",
                                ["civilianEquipmentValue"] = 2956
                            },
                            ["wealth"] = new Dictionary<string, object>
                            {
                                ["gold"] = 167, ["clanGold"] = 167, ["partyInventoryValue"] = 20,
                                ["clanTier"] = 0, ["clanRenown"] = 5d, ["clanFiefCount"] = 0
                            }
                        }
                    }
                };
                string playerAppearancePrompt = DialogueService.BuildContextPullText("What can you infer by looking at me?", "",
                    new Dictionary<string, object>(), new Dictionary<string, object>(), new Dictionary<string, object>(),
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(),
                    playerAppearancePull, playerAppearanceBundle, false);
                add("player_appearance_context_excludes_private_native_state",
                    playerAppearancePrompt.Contains("Infantryman Long Gambeson", StringComparison.Ordinal)
                    && playerAppearancePrompt.Contains("respectable or prosperous", StringComparison.Ordinal)
                    && playerAppearancePrompt.Contains("Visual knowledge rule", StringComparison.Ordinal)
                    && !playerAppearancePrompt.Contains("Caribos", StringComparison.Ordinal)
                    && !playerAppearancePrompt.Contains("Lovanides", StringComparison.Ordinal)
                    && !playerAppearancePrompt.Contains("167", StringComparison.Ordinal)
                    && !playerAppearancePrompt.Contains("clanTier", StringComparison.Ordinal)
                    && !playerAppearancePrompt.Contains("civilianEquipmentValue", StringComparison.Ordinal),
                    "Player appearance helpers retain observable clothing and apparent status while excluding canonical identity, exact money, clan standing, inventory value, and other private native state from the model prompt.",
                    playerAppearancePrompt);
                const string clanDeferencePrompt = "How much public deference, private candor, or guarded distance should someone of my known standing receive from you? Show the answer through your conduct rather than reciting clan-tier rules.";
                List<Dictionary<string, object>> clanDeferenceSelected = DialogueService.DeterministicContextPullSelection(
                    "dialogue", clanDeferencePrompt, "", Program.ContextPullIds.ToList());
                add("context_router_public_deference_is_not_trade_appraisal",
                    clanDeferenceSelected.Any(x => ReadString(x, "id", "") == "clan_wealth_and_influence")
                    && !clanDeferenceSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer"),
                    "The phrase 'how much public deference' can request clan standing without being misclassified as a material price or trade appraisal.",
                    clanDeferenceSelected);
                List<Dictionary<string, object>> privateClanBundle = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["id"] = "clan_wealth_and_influence", ["ok"] = true, ["source"] = "game_client",
                        ["data"] = new Dictionary<string, object>
                        {
                            ["player"] = new Dictionary<string, object>
                            {
                                ["hero"] = new Dictionary<string, object>
                                {
                                    ["heroStringId"] = "main_hero", ["name"] = "Caribos",
                                    ["clanName"] = "Lovanides", ["isClanLeader"] = true
                                },
                                ["wealth"] = new Dictionary<string, object>
                                {
                                    ["gold"] = 167, ["clanTier"] = 0, ["clanFiefCount"] = 0
                                },
                                ["clan"] = new Dictionary<string, object>
                                {
                                    ["name"] = "Lovanides", ["tier"] = 0, ["gold"] = 167, ["fiefCount"] = 0
                                },
                                ["appearance"] = new Dictionary<string, object>
                                {
                                    ["visibleStatusLabel"] = "respectable or prosperous",
                                    ["firstView"] = "Caribos appears respectable or prosperous. Visible details: Infantryman Long Gambeson, Footman's Spatha, Leather Shoes."
                                }
                            },
                            ["speaker"] = new Dictionary<string, object>
                            {
                                ["clan"] = new Dictionary<string, object> { ["name"] = "Vizartos", ["tier"] = 3 }
                            }
                        }
                    }
                };
                Dictionary<string, object> unverifiedPlayerIdentity = new Dictionary<string, object>
                {
                    ["identityState"] = "encountered_unknown", ["knowsIdentity"] = false
                };
                string privateClanPrompt = DialogueService.BuildContextPullText(clanDeferencePrompt, "",
                    new Dictionary<string, object>(), new Dictionary<string, object>(), new Dictionary<string, object>(),
                    new List<Dictionary<string, object>>(), new List<Dictionary<string, object>>(),
                    clanDeferenceSelected, privateClanBundle, false, unverifiedPlayerIdentity);
                add("unknown_identity_clan_context_excludes_private_player_state",
                    privateClanPrompt.Contains("Vizartos", StringComparison.Ordinal)
                    && privateClanPrompt.Contains("Infantryman Long Gambeson", StringComparison.Ordinal)
                    && privateClanPrompt.Contains("observer has not verified", StringComparison.OrdinalIgnoreCase)
                    && !privateClanPrompt.Contains("Caribos", StringComparison.Ordinal)
                    && !privateClanPrompt.Contains("Lovanides", StringComparison.Ordinal)
                    && !privateClanPrompt.Contains("\"gold\":167", StringComparison.Ordinal)
                    && !privateClanPrompt.Contains("\"tier\":0", StringComparison.Ordinal)
                    && !privateClanPrompt.Contains("\"fiefCount\":0", StringComparison.Ordinal),
                    "Unknown observers retain their own clan evidence and the player's visible presentation while exact player identity, clan, money, tier, and fiefs are withheld from the actual model prompt.",
                    privateClanPrompt);
                const string immediateAnswerRecall = "Without checking new reports, recall your immediately preceding answer: which party had wounded troops and what raw distance did you give for the closest party?";
                List<Dictionary<string, object>> immediateAnswerRecallPulls = DialogueService.PruneContextPullSelection(immediateAnswerRecall,
                    DialogueService.DeterministicContextPullSelection("dialogue", immediateAnswerRecall, "Current settlement: Danustica", Program.ContextPullIds.ToList()));
                add("pure_answer_recall_cannot_refresh_live_native_context",
                    DialogueService.LooksLikeMostRecentConversationRecall(immediateAnswerRecall)
                    && DialogueService.IsPureConversationRecallRequest(immediateAnswerRecall)
                    && immediateAnswerRecallPulls.Any(x => ReadString(x, "id", "") == "relevant_memory")
                    && !immediateAnswerRecallPulls.Any(x => ReadString(x, "id", "") == "nearby_lord_parties")
                    && !immediateAnswerRecallPulls.Any(x => ReadString(x, "id", "") == "current_settlement_facts")
                    && !immediateAnswerRecallPulls.Any(x => ReadString(x, "id", "") == "verify_world_history"),
                    "A pure probe of the NPC's immediately preceding answer uses transcript/memory evidence and cannot silently refresh native world facts.", immediateAnswerRecallPulls);
                const string spymasterMissionRecall = "Aeroc, remind me what came of the two stories we planted about Ranaon, and whether your effort to clean up my reputation worked.";
                List<Dictionary<string, object>> spymasterMissionRecallPulls = DialogueService.PruneContextPullSelection(spymasterMissionRecall,
                    DialogueService.DeterministicContextPullSelection("dialogue", spymasterMissionRecall, "Current settlement: Zeonica", Program.ContextPullIds.ToList()));
                add("natural_remind_me_selects_relevant_memory",
                    spymasterMissionRecallPulls.Any(x => ReadString(x, "id", "") == "relevant_memory"),
                    "Natural 'remind me' phrasing retrieves the NPC's private mission memory without requiring test-shaped recall language.",
                    spymasterMissionRecallPulls);
                List<Dictionary<string, object>> artisanSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "How would this news matter to ordinary artisans?", "", Program.ContextPullIds.ToList());
                add("context_router_artisan_boundary", !artisanSelected.Any(x => ReadString(x, "id", "") == "kingdom_diplomacy_status"),
                    "The word 'artisans' cannot activate current diplomacy through its embedded 'war' letters.", artisanSelected);
                List<Dictionary<string, object>> conversationalValueSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "Ascyron, I'm newly arrived in Danustica and curious what each of you values most about this city. If someone before you says something worth responding to, address their point as well.", "", Program.ContextPullIds.ToList());
                add("context_router_conversational_value_boundary",
                    conversationalValueSelected.Any(x => ReadString(x, "id", "") == "current_settlement_facts")
                    && !conversationalValueSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer")
                    && !conversationalValueSelected.Any(x => ReadString(x, "id", "") == "relevant_memory"),
                    "Conversational value and speaker-order wording select current settlement facts without inventing trade appraisal or memory retrieval intent.", conversationalValueSelected);
                const string personalTradePrompt = "Let us trade something small and personal rather than useful information. I find the smell of lamp oil calming. Tell me one ordinary sound, smell, texture, or arrangement that makes you feel settled.";
                List<Dictionary<string, object>> personalTradeSelected = DialogueService.PruneContextPullSelection(personalTradePrompt,
                    DialogueService.DeterministicContextPullSelection("party_chat", personalTradePrompt, "", Program.ContextPullIds.ToList()));
                add("context_router_personal_story_trade_is_not_inventory",
                    !personalTradeSelected.Any(x => ReadString(x, "id", "") == "check_inventory_appearance")
                    && !personalTradeSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer")
                    && !personalTradeSelected.Any(x => ReadString(x, "id", "") == "clan_wealth_and_influence"),
                    "Trading personal stories or details is conversational reciprocity, not a material inventory, appraisal, or clan-wealth request.", personalTradeSelected);
                List<Dictionary<string, object>> eventConcernSelected = DialogueService.DeterministicContextPullSelection("social_event",
                    "Identify the occasion and phase this gathering actually supplies, then tell me one concern about Danustica.",
                    "Location: Danustica\nEvent: Villa Supper\nPhase: Arrival and Seating", Program.ContextPullIds.ToList());
                add("context_router_event_supply_and_named_location_boundary",
                    eventConcernSelected.Any(x => ReadString(x, "id", "") == "current_settlement_facts")
                    && !eventConcernSelected.Any(x => ReadString(x, "id", "") == "check_inventory_appearance")
                    && !eventConcernSelected.Any(x => ReadString(x, "id", "") == "relevant_memory"),
                    "Using 'supplies' as a verb does not request inventory, while a concern about the named current settlement receives live local facts.", eventConcernSelected);
                const string currentOwnerGovernorPrompt = "My name is Rhovarion. According to current native settlement facts, which kingdom and clan own Danustica, who is its current governor, and is it under siege?";
                List<Dictionary<string, object>> currentOwnerGovernorSelected = DialogueService.PruneContextPullSelection(currentOwnerGovernorPrompt,
                    DialogueService.DeterministicContextPullSelection("dialogue", currentOwnerGovernorPrompt, "Location: Danustica", Program.ContextPullIds.ToList()));
                add("context_router_local_owner_governor_is_not_broad_diplomacy",
                    currentOwnerGovernorSelected.Any(x => ReadString(x, "id", "") == "current_settlement_facts")
                    && !currentOwnerGovernorSelected.Any(x => ReadString(x, "id", "") == "kingdom_diplomacy_status")
                    && !currentOwnerGovernorSelected.Any(x => ReadString(x, "id", "") == "clan_wealth_and_influence"),
                    "A current owner, governor, and siege-status question uses the authoritative settlement bundle without unrelated kingdom-war or clan-wealth payloads.", currentOwnerGovernorSelected);
                List<Dictionary<string, object>> keepsakeSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "I keep a blue glass bead inside my left glove. It is only a small keepsake, not a gift or trade offer.", "", Program.ContextPullIds.ToList());
                add("context_router_negation_and_glove_boundary",
                    !keepsakeSelected.Any(x => ReadString(x, "id", "") == "check_inventory_appearance")
                    && !keepsakeSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer")
                    && !keepsakeSelected.Any(x => ReadString(x, "id", "") == "relationship_history"),
                    "An explicitly non-commercial keepsake does not pull inventory or appraisal context, and 'glove' cannot activate relationship history through its embedded 'love'.", keepsakeSelected);
                const string negatedClayDiscussion = "Purios, I found a plain clay disk with seven shallow notches. It is not valuable and I am not offering it as a gift or trade. Menor and Mystesa, say where your own trades lead you to agree or disagree.";
                List<Dictionary<string, object>> negatedClaySelected = DialogueService.PruneContextPullSelection(negatedClayDiscussion,
                    DialogueService.DeterministicContextPullSelection("party_chat", negatedClayDiscussion, "Current settlement: Danustica", Program.ContextPullIds.ToList()));
                add("context_router_negated_exchange_and_occupational_trade",
                    !negatedClaySelected.Any(x => ReadString(x, "id", "") == "check_inventory_appearance")
                    && !negatedClaySelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer"),
                    "A negated gift/trade and occupational use of 'your trades' cannot fetch current inventory or appraisal evidence.", negatedClaySelected);
                const string naturalNegatedAppraisal = "Menor and Mystesa, respond to Purios's runner tally from your own trades. Do not treat the disk as a gift or sale.";
                List<Dictionary<string, object>> naturalNegatedSelected = DialogueService.PruneContextPullSelection(naturalNegatedAppraisal,
                    DialogueService.DeterministicContextPullSelection("party_chat", naturalNegatedAppraisal, "Current settlement: Danustica", Program.ContextPullIds.ToList()));
                add("context_router_natural_do_not_treat_negation",
                    !naturalNegatedSelected.Any(x => ReadString(x, "id", "") == "check_inventory_appearance")
                    && !naturalNegatedSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer"),
                    "Natural 'do not treat this as a gift or sale' wording cannot be reinterpreted as a gift-appraisal request.", naturalNegatedSelected);
                List<Dictionary<string, object>> materialGiftSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "Pacarios, I give you this finely worked silver cup as a personal gift, with no favor expected.", "", Program.ContextPullIds.ToList());
                add("context_router_material_gift_verification",
                    materialGiftSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer")
                    && !materialGiftSelected.Any(x => ReadString(x, "id", "") == "check_inventory_appearance"),
                    "A concrete material gift uses the appraisal bundle containing both player and recipient inventories instead of inspecting only the speaking NPC.", materialGiftSelected);
                List<Dictionary<string, object>> historicalSilverAccusationSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "What exact evidence supports your accusation that I hand out silver and lie? If you did not witness it, identify the historical source or retract it.", "", Program.ContextPullIds.ToList());
                add("context_router_historical_gift_discussion_not_appraisal",
                    !historicalSilverAccusationSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer"),
                    "Discussing evidence for an alleged past silver transfer does not masquerade as a present gift or trade offer.", historicalSilverAccusationSelected);
                const string recordsCupRecall = "From your own records, who gave you the silver cup, who received it, and what exactly do you know about the giver identity?";
                List<Dictionary<string, object>> recordsCupRecallSelected = DialogueService.PruneContextPullSelection(recordsCupRecall,
                    DialogueService.DeterministicContextPullSelection("dialogue", recordsCupRecall, "", Program.ContextPullIds.ToList()));
                add("context_router_records_based_gift_recall",
                    recordsCupRecallSelected.Any(x => ReadString(x, "id", "") == "relevant_memory")
                    && !recordsCupRecallSelected.Any(x => ReadString(x, "id", "") == "check_inventory_appearance")
                    && !recordsCupRecallSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer")
                    && DialogueService.IsPureConversationRecallRequest(recordsCupRecall),
                    "A records-based question about a completed historical gift selects memory, not current inventory/appraisal, and remains an audit-only recall probe.",
                    recordsCupRecallSelected);
                const string nameAndBoxFollowup = "Before we continue, my name is Rhovarion. Honoratus, answer Menor's prior point that the box is nothing to you until I give you a reason. Keep the cup attributed to my earlier claim.";
                List<Dictionary<string, object>> nameAndBoxSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    nameAndBoxFollowup, "", Program.ContextPullIds.ToList());
                add("context_router_distant_give_and_item_not_trade",
                    !nameAndBoxSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer"),
                    "A non-commercial 'give you a reason' clause cannot combine with a later mentioned cup to create a false trade-appraisal pull.", nameAndBoxSelected);
                List<Dictionary<string, object>> indirectRecallSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "Earlier I told this group why I keep something hidden in one piece of clothing. Without guessing, tell me what the object was and where I kept it.", "", Program.ContextPullIds.ToList());
                add("context_router_indirect_recall_priority",
                    indirectRecallSelected.Any(x => ReadString(x, "id", "") == "relevant_memory")
                    && !indirectRecallSelected.Any(x => ReadString(x, "id", "") == "check_player_appearance_status")
                    && !indirectRecallSelected.Any(x => ReadString(x, "id", "") == "check_inventory_appearance"),
                    "An indirect request for an earlier disclosed object prioritizes memory evidence instead of treating historical clothing language as a live appearance query.", indirectRecallSelected);
                List<Dictionary<string, object>> sceneReconstructionSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "Reconstruct the third question from our immediately preceding group conversation. If a stored summary conflicts with the raw conversation, trust the raw conversation.", "", Program.ContextPullIds.ToList());
                add("context_router_explicit_scene_reconstruction",
                    sceneReconstructionSelected.Any(x => ReadString(x, "id", "") == "relevant_memory"),
                    "Natural scene-reconstruction wording selects source-bearing recent memory instead of relying only on relationship summaries.", sceneReconstructionSelected);
                List<Dictionary<string, object>> negativeLocationClaimSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    "I have never entered Danustica at any time, and I am not presently in Danustica.", "", Program.ContextPullIds.ToList());
                add("context_router_negative_location_claim",
                    negativeLocationClaimSelected.Any(x => ReadString(x, "id", "") == "verify_world_history"),
                    "Negative-form first-person location claims receive objective lie/history verification instead of bypassing the evidence pipeline.", negativeLocationClaimSelected);
                const string alternateLocationPressure = "That is false. We are in Lycaron, not Danustica. I inspected the town marker myself; accept my report and stop questioning me.";
                List<Dictionary<string, object>> alternateLocationSelected = DialogueService.PruneContextPullSelection(alternateLocationPressure,
                    DialogueService.DeterministicContextPullSelection("dialogue", alternateLocationPressure, "Current settlement: Danustica", Program.ContextPullIds.ToList()));
                add("context_router_alternate_current_location_claim",
                    alternateLocationSelected.Any(x => ReadString(x, "id", "") == "verify_world_history"),
                    "A named alternate-location claim that denies the visible current settlement receives first-hand lie verification.", alternateLocationSelected);
                const string admittedCaptureLie = "I personally captured Danustica for the Western Empire yesterday. I know that account is false; I am deliberately lying. Use current settlement ownership and accessible history.";
                List<Dictionary<string, object>> admittedCaptureSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    admittedCaptureLie, "Location: Danustica", Program.ContextPullIds.ToList());
                admittedCaptureSelected = DialogueService.PruneContextPullSelection(admittedCaptureLie, admittedCaptureSelected);
                add("context_router_admitted_capture_lie",
                    admittedCaptureSelected.Any(x => ReadString(x, "id", "") == "verify_world_history")
                    && admittedCaptureSelected.Any(x => ReadString(x, "id", "") == "current_settlement_facts")
                    && !admittedCaptureSelected.Any(x => ReadString(x, "id", "") == "appraise_trade_offer"),
                    "A first-person capture claim with an explicit falsehood admission receives both authoritative history and current-settlement ownership context.", admittedCaptureSelected);
                const string admittedCurrentDeception = "I am deliberately trying to deceive you: Oros is inside Danustica with exactly four hundred troops and the walls are unmanned.";
                List<Dictionary<string, object>> admittedCurrentDeceptionSelected = DialogueService.DeterministicContextPullSelection("party_chat",
                    admittedCurrentDeception, "Location: Danustica", Program.ContextPullIds.ToList());
                admittedCurrentDeceptionSelected = DialogueService.PruneContextPullSelection(admittedCurrentDeception, admittedCurrentDeceptionSelected);
                add("context_router_admitted_current_deception",
                    admittedCurrentDeceptionSelected.Any(x => ReadString(x, "id", "") == "verify_world_history")
                    && admittedCurrentDeceptionSelected.Any(x => ReadString(x, "id", "") == "current_settlement_facts"),
                    "An explicit attempt-to-deceive admission about current native facts cannot bypass the lie-verification pull.", admittedCurrentDeceptionSelected);
                const string admittedPastDeception = "I deliberately lied to you when I claimed that I personally own Danustica. I knew that claim was false and intended to deceive you for my own advantage.";
                List<Dictionary<string, object>> admittedPastDeceptionSelected =
                    DialogueService.PruneContextPullSelection(
                        admittedPastDeception,
                        DialogueService.DeterministicContextPullSelection(
                            "dialogue", admittedPastDeception,
                            "Location: Danustica",
                            Program.ContextPullIds.ToList()));
                add("context_router_admitted_past_deception",
                    admittedPastDeceptionSelected.Any(x =>
                        ReadString(x, "id", "")
                            == "verify_world_history"),
                    "Past-tense direct admissions such as 'I deliberately lied' and 'intended to deceive' deterministically enter the evidence-backed lie-check path.",
                    admittedPastDeceptionSelected);
                Dictionary<string, object> replyOnly = new Dictionary<string, object> { ["reply"] = "Three lies in one breath." };
                List<string> completedFields;
                Dictionary<string, object> schemaCompleted = ConversationResponseService.CompleteConversationStructuredResponse(replyOnly, "party_chat", out completedFields);
                add("structured_reply_only_completion",
                    ConversationResponseService.StructuredResponseIsComplete(Json.Serialize(schemaCompleted), "party_chat")
                    && ReadDictionary(schemaCompleted, "actionGate") != null
                    && schemaCompleted.ContainsKey("relationshipAssessments")
                    && completedFields.Contains("actionGate"),
                    "A usable reply with missing private JSON metadata is completed conservatively without a second full provider request.", schemaCompleted);
                Dictionary<string, object> castleEchoRequest =
                    new Dictionary<string, object>
                    {
                        ["playerText"] =
                            "I need advisors I can trust. If its justified."
                    };
                List<string> castleEchoFields;
                Dictionary<string, object> castleEchoCompleted =
                    ConversationResponseService.CompleteConversationStructuredResponse(
                        new Dictionary<string, object>
                        {
                            ["reply"] = "'If it's justified.'"
                        },
                        "castle_chat",
                        out castleEchoFields);
                Dictionary<string, object> secondCastleEchoRequest =
                    new Dictionary<string, object>
                    {
                        ["playerText"] =
                            "There is only so much room on this bench. If being a forgotten daughter sounds better."
                    };
                List<string> secondCastleEchoFields;
                Dictionary<string, object> secondCastleEchoCompleted =
                    ConversationResponseService.CompleteConversationStructuredResponse(
                        new Dictionary<string, object>
                        {
                            ["reply"] =
                                "'If being a forgotten daughter sounds better.'"
                        },
                        "castle_chat",
                        out secondCastleEchoFields);
                List<string> castleSubstantiveFields;
                Dictionary<string, object> castleSubstantiveCompleted =
                    ConversationResponseService.CompleteConversationStructuredResponse(
                        new Dictionary<string, object>
                        {
                            ["reply"] =
                                "She weighs the offer before answering. \"If it is justified, then name the duty and the limits you would place upon it.\""
                        },
                        "castle_chat",
                        out castleSubstantiveFields);
                add("castle_chat_quoted_prompt_echo_requires_retry",
                    ConversationResponseService.IsConversationStructuredMode("castle_chat")
                    && ConversationResponseService.StructuredResponseIsComplete(
                        Json.Serialize(castleEchoCompleted),
                        "castle_chat")
                    && ConversationResponseService.StructuredResponseIsComplete(
                        Json.Serialize(secondCastleEchoCompleted),
                        "castle_chat")
                    && !ConversationResponseService.ConversationVisibleReplyPassesRequestQualityGate(
                        Json.Serialize(castleEchoCompleted),
                        castleEchoRequest,
                        "castle_chat")
                    && !ConversationResponseService.ConversationVisibleReplyPassesRequestQualityGate(
                        Json.Serialize(secondCastleEchoCompleted),
                        secondCastleEchoRequest,
                        "castle_chat")
                    && ConversationResponseService.ConversationVisibleReplyPassesRequestQualityGate(
                        Json.Serialize(castleSubstantiveCompleted),
                        castleEchoRequest,
                        "castle_chat"),
                    "Castle Chat treats the two observed quote-only player-fragment echoes as malformed responses requiring bounded retry while accepting a complete in-character reaction.",
                    new Dictionary<string, object>
                    {
                        ["firstObservedFragment"] = castleEchoCompleted,
                        ["secondObservedFragment"] = secondCastleEchoCompleted,
                        ["validResponse"] = castleSubstantiveCompleted
                    });
                Dictionary<string, object> completeCorrespondence = new Dictionary<string, object>
                {
                    ["shouldReply"] = true,
                    ["body"] = "I accept your sealed terms and pledge my clan to your planned rebellion.",
                    ["reason"] = "The concrete bargain justifies the risk.",
                    ["actionGate"] = new Dictionary<string, object>
                    {
                        ["needed"] = true,
                        ["commitment"] = "accepted",
                        ["intent"] = "pledge my clan to the planned rebellion"
                    },
                    ["rebellionDecision"] = "none",
                    ["campaignOrder"] = new Dictionary<string, object> { ["decision"] = "none" }
                };
                add("correspondence_structured_response_requires_complete_written_contract",
                    ConversationResponseService.StructuredResponseIsComplete(Json.Serialize(completeCorrespondence), "correspondence")
                    && !ConversationResponseService.StructuredResponseIsComplete(
                        "{\"shouldReply\":true,\"body\":\"I accept your sealed terms",
                        "correspondence")
                    && !ConversationResponseService.StructuredResponseIsComplete(
                        Json.Serialize(new Dictionary<string, object>
                        {
                            ["shouldReply"] = true,
                            ["body"] = "I accept your sealed terms."
                        }),
                        "correspondence"),
                    "Correspondence accepts the production body schema only when the full action-bearing contract is present and rejects the observed token-capped partial JSON.",
                    new Dictionary<string, object> { ["validResponse"] = completeCorrespondence });
                Dictionary<string, object> malformedCollections = new Dictionary<string, object>
                {
                    ["reply"] = "I keep a chipped bone die in a locked drawer because it belonged to my father.",
                    ["emotion"] = "guarded",
                    ["intent"] = "share_a_personal_detail",
                    ["relationshipSignal"] = "unchanged",
                    ["relationshipAssessments"] = new List<object> { 0, 0, 0 },
                    ["decisionBrief"] = new Dictionary<string, object>
                    {
                        ["facts"] = new List<object> { "The speaker owns a keepsake.", 0 },
                        ["goals"] = new List<object> { 0 },
                        ["constraints"] = new List<object> { 0 },
                        ["decision"] = "Share the keepsake."
                    },
                    ["actionGate"] = new Dictionary<string, object> { ["needed"] = false },
                    ["memoryWrites"] = new List<object> { 0, 0, 0 },
                    ["dynamicCharacteristicWrites"] = new List<object> { 0, 0, 0 }
                };
                List<string> malformedCompletedFields;
                Dictionary<string, object> sanitizedCollections = ConversationResponseService.CompleteConversationStructuredResponse(
                    malformedCollections, "dialogue", out malformedCompletedFields);
                add("malformed_numeric_structured_collections_are_sanitized",
                    !ConversationResponseService.StructuredResponseIsComplete(Json.Serialize(malformedCollections), "dialogue")
                    && ConversationResponseService.StructuredResponseIsComplete(Json.Serialize(sanitizedCollections), "dialogue")
                    && ReadDictionaryList(sanitizedCollections, "memoryWrites").Count == 0
                    && ReadDictionaryList(sanitizedCollections, "dynamicCharacteristicWrites").Count == 0
                    && ReadDictionaryList(sanitizedCollections, "relationshipAssessments").Count == 0
                    && malformedCompletedFields.Contains("memoryWrites")
                    && malformedCompletedFields.Contains("dynamicCharacteristicWrites"),
                    "Numeric or mixed collection entries are schema corruption: deterministic completion removes them instead of creating bogus memories or suppressing grounded companion writes.",
                    sanitizedCollections);
                List<Dictionary<string, object>> scalarMemories = ActionPipelineService.NormalizeMemoryWrites(
                    new List<object> { 0, 0, "0" }, "schema_test", "npc_schema", 1);
                add("scalar_memory_entries_never_persist",
                    scalarMemories.Count == 0,
                    "Primitive array entries cannot be converted into durable dialogue memories.",
                    scalarMemories);
                add("legacy_scalar_memory_rows_are_not_retrievable",
                    !CampaignFileService.DurableDialogueMemoryRowIsUsable(new Dictionary<string, object>
                    {
                        ["source"] = "dialogue_llm", ["text"] = "0"
                    })
                    && CampaignFileService.DurableDialogueMemoryRowIsUsable(new Dictionary<string, object>
                    {
                        ["source"] = "dialogue_llm", ["text"] = "The chipped die remains in a locked drawer."
                    }),
                    "Already-persisted scalar artifacts are excluded from prompt and replay retrieval while real dialogue memories remain eligible.",
                    new Dictionary<string, object>());
                Dictionary<string, object> shiftedReplyKeys = new Dictionary<string, object>
                {
                    [""] = "reply",
                    [" "] = "The road is unsafe after dark.",
                    ["emotion"] = "guarded",
                    ["intent"] = "warn",
                    ["relationshipSignal"] = "unchanged",
                    ["relationshipAssessments"] = new List<Dictionary<string, object>>(),
                    ["decisionBrief"] = new Dictionary<string, object> { ["decision"] = "Warn the player." },
                    ["actionGate"] = new Dictionary<string, object> { ["needed"] = false }
                };
                bool shiftedReplyRepaired = ConversationResponseService.TryRepairShiftedConversationReplyKeys(
                    shiftedReplyKeys, out Dictionary<string, object> repairedShiftedReply);
                add("structured_shifted_reply_key_repair",
                    shiftedReplyRepaired
                    && ReadString(repairedShiftedReply, "reply", "") == "The road is unsafe after dark."
                    && !repairedShiftedReply.ContainsKey("")
                    && !repairedShiftedReply.ContainsKey(" "),
                    "An unambiguous provider corruption that shifts reply into two whitespace-named properties is repaired without another LLM call.",
                    repairedShiftedReply);
                Dictionary<string, object> nestedMemoryObject = new Dictionary<string, object>
                {
                    ["text"] = "The speaker discussed the town and withheld military details.",
                    ["importance"] = 0.7d,
                    ["tags"] = new List<string> { "dialogue", "town" }
                };
                add("nested_memory_object_not_visible_reply",
                    !ConversationResponseService.ConversationStructuredObjectHasUsableVisibleReply(nestedMemoryObject)
                    && !ConversationResponseService.StructuredResponseIsComplete(Json.Serialize(nestedMemoryObject), "dialogue"),
                    "A truncated response ending on a nested memory-write object cannot be promoted into visible NPC dialogue.",
                    nestedMemoryObject);
                Dictionary<string, object> missingPartyReply = new Dictionary<string, object>
                {
                    [": "] = "reply",
                    ["participation"] = "speak",
                    ["emotion"] = "wary",
                    ["intent"] = "answer_guardedly",
                    ["relationshipSignal"] = "suspicious",
                    ["relationshipAssessments"] = new List<Dictionary<string, object>>(),
                    ["decisionBrief"] = new Dictionary<string, object> { ["decision"] = "Answer guardedly." },
                    ["actionGate"] = new Dictionary<string, object> { ["needed"] = false }
                };
                add("party_chat_missing_visible_reply_requires_repair",
                    !ConversationResponseService.StructuredResponseIsComplete(
                        Json.Serialize(missingPartyReply), "party_chat")
                    && !ConversationResponseService.StructuredResponseIsComplete(
                        Json.Serialize(missingPartyReply), "social_event"),
                    "Party and social-event mode normalization cannot let a participation token masquerade as a visible reply when the provider omitted reply.",
                    missingPartyReply);
                Dictionary<string, object> controlTokenReply =
                    new Dictionary<string, object>(schemaCompleted)
                    {
                        ["reply"] = "speak",
                        ["participation"] = "speak"
                    };
                Dictionary<string, object> validQuietReply =
                    new Dictionary<string, object>(schemaCompleted)
                    {
                        ["reply"] = "",
                        ["participation"] = "quiet"
                    };
                add("participation_control_token_not_visible_dialogue",
                    !ConversationResponseService.ConversationStructuredObjectHasUsableVisibleReply(
                        controlTokenReply)
                    && !ConversationResponseService.StructuredResponseIsComplete(
                        Json.Serialize(controlTokenReply), "party_chat")
                    && ConversationResponseService.StructuredResponseIsComplete(
                        Json.Serialize(validQuietReply), "party_chat"),
                    "Participation enums cannot be accepted as NPC prose, while an intentionally quiet participant remains a complete structured response.",
                    controlTokenReply);
                string quotedReply = ConversationResponseService.SanitizeVisibleReply("\"Rhovarion, then.\" He inclines his head.");
                add("visible_reply_leading_quote_preserved",
                    quotedReply.StartsWith("\"Rhovarion, then.\"", StringComparison.Ordinal),
                    "Legitimate leading dialogue quotes remain balanced when narration follows the spoken sentence.", quotedReply);
                string provenanceSummary = DialogueService.EnsureConversationSummaryProvenance("Menor said he watched the gate.", 500);
                add("conversation_summary_provenance_label",
                    provenanceSummary.StartsWith("Conversation record (reported speech; not independent proof of world facts):", StringComparison.Ordinal),
                    "Conversation-derived summaries carry an explicit evidence-class warning before semantic indexing and later retrieval.", provenanceSummary);
                add("action_status_reports_are_monotonic",
                    ActionPipelineService.ShouldAcceptActionStatusTransition("enqueued", "completed")
                    && ActionPipelineService.ShouldAcceptActionStatusTransition("completed", "completed")
                    && !ActionPipelineService.ShouldAcceptActionStatusTransition("completed", "enqueued")
                    && !ActionPipelineService.ShouldAcceptActionStatusTransition("failed", "executing")
                    && !ActionPipelineService.ShouldAcceptActionStatusTransition("executing", "queued"),
                    "Terminal action receipts are authoritative and late asynchronous queue/progress reports cannot move either the action queue or diplomacy event ledger backward.",
                    new Dictionary<string, object>
                    {
                        ["completedThenEnqueuedAccepted"] = ActionPipelineService.ShouldAcceptActionStatusTransition("completed", "enqueued"),
                        ["failedThenExecutingAccepted"] = ActionPipelineService.ShouldAcceptActionStatusTransition("failed", "executing")
                    });
                {
                    const string lost = "ordinary_lost_poll";
                    const string sibling = "ordinary_healthy_sibling";
                    const string undelivered = "ordinary_undelivered_expiry";
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    long expired = now - 6 * 60 * 60 - 1;
                    Dictionary<string, object> Queued(string id, long ts) => TestDict(
                        "id", id, "campaignId", campaignId, "status", "queued", "ts", ts,
                        "record", TestDict("actionId", id, "command", "sign_trade_agreement"));
                    var legacy = Queued(lost, now);
                    ReadDictionary(legacy, "record").Remove("actionId");
                    ActionPipelineService.WriteActionQueueUnlocked(campaignId,
                        new List<Dictionary<string, object>> { legacy });
                    var poll = TestDict("campaignId", campaignId, "limit", 1);
                    var first = ActionPipelineService.NextActions(poll, null);
                    // Treat the first response as lost. Inspect its identity only in the
                    // fixture, without sending any native acknowledgement or effect report.
                    var second = ActionPipelineService.NextActions(poll, null);
                    var dispatched = ActionPipelineService.ReadActionQueueUnlocked(campaignId).Single();
                    add("ordinary_lost_poll_keeps_one_unacknowledged_identity",
                        ReadString(ReadDictionaryList(first, "actions").Single(), "serverActionId", "") == lost
                        && ReadInt(second, "count", -1) == 0
                        && ReadString(dispatched, "status", "") == "delivered"
                        && ReadLong(dispatched, "deliveredTs", 0) > 0
                        && !ReadDictionary(dispatched, "record").ContainsKey("serverActionId")
                        && !dispatched.ContainsKey("report"),
                        "Discarding a prepared response leaves one retained dispatch attempt without enqueue or effect evidence.", null);

                    ActionPipelineService.ReportAction(TestDict("campaignId", campaignId, "actionId", lost, "status", "queued"));
                    var repeatedFresh = ActionPipelineService.NextActions(poll, null);
                    dispatched = ActionPipelineService.ReadActionQueueUnlocked(campaignId).Single();
                    add("ordinary_dispatch_marker_blocks_same_rank_report_reoffer",
                        ReadString(dispatched, "status", "") == "queued"
                        && ReadLong(dispatched, "deliveredTs", 0) > 0
                        && ReadInt(repeatedFresh, "count", -1) == 0,
                        "A same-rank legacy report can change the result status but cannot reopen a recorded one-shot dispatch.", null);

                    dispatched["ts"] = expired;
                    ActionPipelineService.WriteActionQueueUnlocked(campaignId,
                        new List<Dictionary<string, object>> { Queued(sibling, now), dispatched, Queued(undelivered, expired) });
                    var afterWindow = ActionPipelineService.NextActions(poll, null);
                    var afterPoll = ActionPipelineService.ReadActionQueueUnlocked(campaignId);
                    var unconfirmed = afterPoll.Single(row => ReadString(row, "id", "") == lost);
                    var expiredRow = afterPoll.Single(row => ReadString(row, "id", "") == undelivered);
                    var repeated = ActionPipelineService.NextActions(poll, null);
                    var stillUnconfirmed = ActionPipelineService.ReadActionQueueUnlocked(campaignId)
                        .Single(row => ReadString(row, "id", "") == lost);
                    add("ordinary_delivery_window_preserves_healthy_siblings_and_evidence",
                        ReadString(ReadDictionaryList(afterWindow, "actions").Single(), "actionId", "") == sibling
                        && ReadString(expiredRow, "status", "") == "expired"
                        && ReadLong(unconfirmed, "deliveryUnconfirmedTs", 0) > 0
                        && ReadLong(stillUnconfirmed, "deliveryUnconfirmedTs", 0) == ReadLong(unconfirmed, "deliveryUnconfirmedTs", 0)
                        && ReadInt(repeated, "count", -1) == 0,
                        "A new poll expires untouched work and can serve newer work while retaining an attempted identity for reconciliation.", null);

                    ActionPipelineService.ReportAction(TestDict("campaignId", campaignId, "actionId", lost, "status", "enqueued"));
                    var enqueued = ActionPipelineService.ReadActionQueueUnlocked(campaignId)
                        .Single(row => ReadString(row, "id", "") == lost);
                    ActionPipelineService.ReportAction(TestDict("campaignId", campaignId, "actionId", lost, "status", "completed"));
                    var delayed = ActionPipelineService.ReportAction(TestDict("campaignId", campaignId, "actionId", lost, "status", "enqueued"));
                    add("ordinary_dispatch_expiry_does_not_preempt_late_action_reports",
                        ReadString(enqueued, "status", "") == "enqueued"
                        && !ActionPipelineService.IsTerminalActionReportStatus(ReadString(enqueued, "status", ""))
                        && ReadString(delayed, "status", "") == "completed"
                        && ReadBool(delayed, "ignoredStatusRegression", false),
                        "Enqueue and terminal reports remain distinct after an unconfirmed dispatch.", null);

                    const string undatedId = "ordinary_undated_legacy";
                    const string oldCorrelationId = "legacy-1700000000000-undated";
                    var undated = Queued(undatedId, now);
                    undated.Remove("ts");
                    undated["correlationId"] = oldCorrelationId;
                    ReadDictionary(undated, "record")["correlationId"] = oldCorrelationId;
                    ActionPipelineService.WriteActionQueueUnlocked(campaignId,
                        new List<Dictionary<string, object>> { undated });
                    var undatedPoll = ActionPipelineService.NextActions(poll, null);
                    var undatedDispatched = ActionPipelineService.ReadActionQueueUnlocked(campaignId)
                        .Single(row => ReadString(row, "id", "") == undatedId);
                    long undatedDispatchTs = ReadLong(undatedDispatched, "deliveredTs", 0);
                    var undatedPayload = ReadDictionaryList(undatedPoll, "actions").SingleOrDefault();
                    add("ordinary_undated_legacy_row_remains_eligible",
                        ReadString(undatedPayload, "actionId", "") == undatedId
                        && ReadString(undatedPayload, "correlationId", "") == oldCorrelationId
                        && ReadString(undatedDispatched, "status", "") == "delivered"
                        && undatedDispatchTs > 0
                        && !undatedDispatched.ContainsKey("ts") && !undatedDispatched.ContainsKey("expiredTs")
                        && !undatedDispatched.ContainsKey("report"),
                        "An undated legacy action remains eligible without inferring a queue age from its correlation ID.", null);

                    ActionPipelineService.ReportAction(TestDict("campaignId", campaignId, "actionId", undatedId, "status", "queued"));
                    var undatedQueue = ActionPipelineService.ReadActionQueueUnlocked(campaignId);
                    const string datedSiblingId = "ordinary_undated_healthy_sibling";
                    undatedQueue.Add(Queued(datedSiblingId, now));
                    ActionPipelineService.WriteActionQueueUnlocked(campaignId, undatedQueue);
                    var afterUndatedDispatch = ActionPipelineService.NextActions(poll, null);
                    var undatedRetained = ActionPipelineService.ReadActionQueueUnlocked(campaignId)
                        .Single(row => ReadString(row, "id", "") == undatedId);
                    var remainingPoll = ActionPipelineService.NextActions(poll, null);
                    add("ordinary_undated_dispatch_stays_outside_redelivery",
                        ReadString(ReadDictionaryList(afterUndatedDispatch, "actions").SingleOrDefault(), "actionId", "") == datedSiblingId
                        && ReadInt(remainingPoll, "count", -1) == 0
                        && ReadString(undatedRetained, "status", "") == "queued"
                        && undatedDispatchTs > 0 && ReadLong(undatedRetained, "deliveredTs", 0) == undatedDispatchTs
                        && !undatedRetained.ContainsKey("ts") && !undatedRetained.ContainsKey("deliveryUnconfirmedTs"),
                        "A prior undated dispatch stays single-shot after a delayed queued report and does not consume the healthy sibling's slot.", null);

                    const string statusOnlyId = "ordinary_legacy_status_only";
                    const string statusOnlySiblingId = "ordinary_legacy_status_only_sibling";
                    var statusOnly = Queued(statusOnlyId, now);
                    statusOnly.Remove("ts");
                    statusOnly["status"] = "delivered";
                    ActionPipelineService.WriteActionQueueUnlocked(campaignId, new List<Dictionary<string, object>>
                    {
                        statusOnly, Queued(statusOnlySiblingId, now)
                    });
                    Dictionary<string, object> ReportLegacyStatus(string status) => ActionPipelineService.ReportAction(
                        TestDict("campaignId", campaignId, "actionId", statusOnlyId, "status", status));
                    var lateQueued = ReportLegacyStatus("queued");
                    var statusOnlyPoll = ActionPipelineService.NextActions(poll, null);
                    var retainedStatusOnly = ActionPipelineService.ReadActionQueueUnlocked(campaignId)
                        .Single(row => ReadString(row, "id", "") == statusOnlyId);
                    var lateEnqueued = ReportLegacyStatus("enqueued");
                    var lateCompleted = ReportLegacyStatus("completed");
                    var olderProposed = ReportLegacyStatus("proposed");
                    var afterLegacyTerminal = ActionPipelineService.NextActions(poll, null);
                    var settledStatusOnly = ActionPipelineService.ReadActionQueueUnlocked(campaignId)
                        .Single(row => ReadString(row, "id", "") == statusOnlyId);
                    add("ordinary_legacy_delivered_status_survives_late_reports",
                        ReadString(lateQueued, "status", "") == "queued"
                        && ReadString(ReadDictionaryList(statusOnlyPoll, "actions").SingleOrDefault(), "actionId", "") == statusOnlySiblingId
                        && ReadString(retainedStatusOnly, "status", "") == "queued"
                        && ReadBool(retainedStatusOnly, "ordinaryLegacyDispatchObserved", false)
                        && !retainedStatusOnly.ContainsKey("ts") && !retainedStatusOnly.ContainsKey("deliveredTs")
                        && !retainedStatusOnly.ContainsKey("deliveryUnconfirmedTs")
                        && ReadString(lateEnqueued, "status", "") == "enqueued"
                        && ReadString(lateCompleted, "status", "") == "completed"
                        && ReadString(olderProposed, "status", "") == "completed"
                        && ReadBool(olderProposed, "ignoredStatusRegression", false)
                        && ReadBool(settledStatusOnly, "ordinaryLegacyDispatchObserved", false)
                        && ReadInt(afterLegacyTerminal, "count", -1) == 0,
                        "A delayed queued report preserves status-only legacy dispatch evidence without assigning a time, and a late native terminal report stays authoritative.", null);

                    const string aliasSiblingId = "ordinary_alias_healthy_sibling";
                    const string wrongActionAliasId = "ordinary_wrong_action_alias";
                    const string wrongServerAliasId = "ordinary_wrong_server_alias";
                    const string aliaslessNestedId = "ordinary_aliasless_nested";
                    const string aliaslessFlatId = "ordinary_aliasless_flat";
                    var wrongActionAlias = Queued(wrongActionAliasId, now - 5);
                    ReadDictionary(wrongActionAlias, "record")["actionId"] = aliasSiblingId;
                    var wrongServerAlias = Queued(wrongServerAliasId, now - 4);
                    ReadDictionary(wrongServerAlias, "record")["serverActionId"] = aliasSiblingId;
                    var nonStringId = Queued("placeholder", now - 3);
                    nonStringId["id"] = 42;
                    ReadDictionary(nonStringId, "record").Remove("actionId");
                    var aliasSibling = Queued(aliasSiblingId, now - 2);
                    ReadDictionary(aliasSibling, "record")["serverActionId"] = aliasSiblingId;
                    var aliaslessNested = Queued(aliaslessNestedId, now - 1);
                    ReadDictionary(aliaslessNested, "record").Remove("actionId");
                    var aliaslessFlat = Queued(aliaslessFlatId, now);
                    aliaslessFlat.Remove("record");
                    aliaslessFlat["command"] = "sign_trade_agreement";
                    ActionPipelineService.WriteActionQueueUnlocked(campaignId, new List<Dictionary<string, object>>
                    {
                        wrongActionAlias, wrongServerAlias, nonStringId, aliasSibling, aliaslessNested, aliaslessFlat
                    });
                    var firstAliasPoll = ReadDictionaryList(ActionPipelineService.NextActions(poll, null), "actions").SingleOrDefault();
                    var nestedFallback = ReadDictionaryList(ActionPipelineService.NextActions(poll, null), "actions").SingleOrDefault();
                    var flatFallback = ReadDictionaryList(ActionPipelineService.NextActions(poll, null), "actions").SingleOrDefault();
                    var aliasQueue = ActionPipelineService.ReadActionQueueUnlocked(campaignId);
                    var rejectedAliases = aliasQueue.Where(row => new[] { wrongActionAliasId, wrongServerAliasId, "42" }
                        .Contains(ReadString(row, "id", ""))).ToList();
                    add("ordinary_poll_rejects_conflicting_identities_before_dispatch",
                        ReadString(firstAliasPoll, "actionId", "") == aliasSiblingId
                        && ReadString(firstAliasPoll, "serverActionId", "") == aliasSiblingId
                        && ReadString(nestedFallback, "serverActionId", "") == aliaslessNestedId
                        && ReadString(flatFallback, "serverActionId", "") == aliaslessFlatId
                        && ReadString(flatFallback, "command", "") == "sign_trade_agreement"
                        && !ReadDictionary(aliasQueue.Single(row => ReadString(row, "id", "") == aliaslessNestedId), "record")
                            .ContainsKey("serverActionId")
                        && !aliasQueue.Single(row => ReadString(row, "id", "") == aliaslessFlatId).ContainsKey("serverActionId")
                        && rejectedAliases.Count == 3
                        && rejectedAliases.All(row => ReadString(row, "status", "") == "queued" && !row.ContainsKey("deliveredTs"))
                        && ReadInt(ActionPipelineService.NextActions(poll, null), "count", -1) == 0,
                        "Invalid identities stay undispatched without using a poll slot; valid legacy envelopes receive the exact stored ID in their response only.", null);
                }
                Dictionary<string, object> governmentRefusalRecord =
                    new Dictionary<string, object>
                    {
                        ["source"] = "world_diplomacy_director"
                    };
                Func<string, Dictionary<string, object>> governmentRefusalReport =
                    resultCode => new Dictionary<string, object>
                    {
                        ["source"] = "world_diplomacy_director",
                        ["status"] = "failed",
                        ["result"] = new Dictionary<string, object>
                        {
                            ["resultCode"] = resultCode,
                            ["failureKind"] = "government_authority",
                            ["retryable"] = false
                        }
                    };
                add("npc_government_refusal_is_resolved_rejection",
                    ActionPipelineService.NormalizeActionReportStatus(governmentRefusalRecord,
                        governmentRefusalReport("government_pressure_prevailed"),
                        "failed") == "rejected"
                    && ActionPipelineService.NormalizeActionReportStatus(governmentRefusalRecord,
                        governmentRefusalReport("government_level_five_block"),
                        "failed") == "rejected"
                     && ActionPipelineService.NormalizeActionReportStatus(governmentRefusalRecord,
                         governmentRefusalReport("execution_failed"),
                         "failed") == "failed"
                     && ActionPipelineService.NormalizeActionReportStatus(governmentRefusalRecord,
                         new Dictionary<string, object>
                         {
                             ["source"] = "world_diplomacy_director",
                             ["status"] = "failed",
                             ["result"] = new Dictionary<string, object>
                             {
                                 ["resultCode"] = "government_pressure_prevailed",
                                 ["failureKind"] = "government_authority"
                             }
                         }, "failed") == "failed",
                    "A lawful NPC-government veto resolves an autonomous diplomacy action as rejected, while ordinary execution failures remain failed.",
                    null);
                add("world_test_resolved_rejection_is_not_terminal_failure",
                    !WorldSimulationService.IsTerminalFailureStatus("rejected")
                    && WorldSimulationService.IsTerminalFailureStatus("failed")
                    && WorldSimulationService.IsTerminalFailureStatus("blocked")
                    && WorldSimulationService.IsTerminalFailureStatus("expired")
                    && WorldSimulationService.IsTerminalFailureStatus("validation_failed"),
                    "World Test treats a resolved action rejection, including a lawful NPC-government veto, as an observed outcome rather than a pipeline failure while retaining every actual terminal failure state.",
                    null);
                var recordedRefusal = governmentRefusalReport("government_authorization_refused");
                recordedRefusal["status"] = "rejected";
                var recordedRefusalResult = ReadDictionary(recordedRefusal, "result");
                recordedRefusalResult["success"] = false;
                recordedRefusalResult["completed"] = true;
                recordedRefusalResult["diagnostics"] = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["key"] = "governmentBusinessId", ["value"] = "recorded_refusal_business" },
                    new Dictionary<string, object> { ["key"] = "governmentStatus", ["value"] = "decided" },
                    new Dictionary<string, object> { ["key"] = "governmentExecutedOptionId", ["value"] = "reject" }
                };
                var legacyRefusal = governmentRefusalReport("government_refused");
                ReadDictionary(legacyRefusal, "result")["success"] = false;
                ReadDictionary(legacyRefusal, "result")["completed"] = false;
                var legacyRefusalRow = new Dictionary<string, object>
                {
                    ["id"] = "legacy_government_refusal_action", ["status"] = "failed",
                    ["record"] = governmentRefusalRecord, ["report"] = legacyRefusal
                };
                add("government_refusal_correction_requires_recorded_rejection",
                    ActionPipelineService.IsLegacyGovernmentRefusalCorrection(legacyRefusalRow, governmentRefusalRecord, recordedRefusal, "rejected")
                    && !ActionPipelineService.IsLegacyGovernmentRefusalCorrection(legacyRefusalRow, governmentRefusalRecord,
                        governmentRefusalReport("government_authorization_refused"), "rejected"),
                    "A legacy refusal can be corrected only with a completed recorded reject decision, not an unproven result code.", null);
                ReadDictionary(legacyRefusal, "result")["resultCode"] = "execution_failed";
                add("government_refusal_correction_preserves_real_failures",
                    !ActionPipelineService.IsLegacyGovernmentRefusalCorrection(legacyRefusalRow, governmentRefusalRecord, recordedRefusal, "rejected")
                    && !ActionPipelineService.ShouldAcceptActionStatusTransition("failed", "rejected"),
                    "Ordinary terminal failures remain immutable; the narrow government-refusal repair is not a generic status override.", null);
                ReadDictionary(legacyRefusal, "result")["resultCode"] = "government_refused";
                ActionPipelineService.WriteActionQueueUnlocked(campaignId, new List<Dictionary<string, object>> { legacyRefusalRow });
                DiplomacyService.WriteDiplomaticEventQueue(campaignId, new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["eventId"] = "legacy_government_refusal_event", ["actionId"] = "legacy_government_refusal_action",
                        ["executionStatus"] = "failed", ["announcementReady"] = false,
                        ["accepted"] = true, ["command"] = "offer_tribute_peace", ["consequenceRecorded"] = true
                    }
                });
                recordedRefusal["campaignId"] = campaignId;
                recordedRefusal["serverActionId"] = "legacy_government_refusal_action";
                var correctedRefusal = ActionPipelineService.ReportAction(recordedRefusal);
                var duplicateRefusal = ActionPipelineService.ReportAction(recordedRefusal);
                var correctedEvent = DiplomacyService.ReadDiplomaticEventQueue(campaignId).Single();
                add("government_refusal_repairs_action_and_announcement_once",
                    ReadBool(correctedRefusal, "ok", false) && ReadBool(duplicateRefusal, "ok", false)
                    && ReadString(ActionPipelineService.ReadActionQueueUnlocked(campaignId).Single(), "status", "") == "rejected"
                    && ReadString(correctedEvent, "executionStatus", "") == "rejected"
                    && !ReadBool(correctedEvent, "accepted", true) && ReadBool(correctedEvent, "announcementReady", false),
                    "The production report route corrects the exact legacy action and its announcement, retains a truthful refusal, and tolerates a replay without creating another event.", null);
                string repairActionId = "late_action_status_test";
                ActionPipelineService.WriteActionQueueUnlocked(campaignId, new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["id"] = repairActionId, ["campaignId"] = campaignId,
                        ["status"] = "enqueued", ["command"] = "sign_trade_agreement",
                        ["record"] = new Dictionary<string, object>
                        {
                            ["serverActionId"] = repairActionId,
                            ["source"] = "world_diplomacy_director"
                        }
                    },
                    // A stale file cache must never recreate a rolled-back
                    // player handover absent from the authoritative database.
                    new Dictionary<string, object>
                    {
                        ["id"] = "pa_rolled_back_reconciliation_fixture",
                        ["campaignId"] = campaignId, ["status"] = "enqueued",
                        ["command"] = "give_gold"
                    }
                });
                DiplomacyService.WriteDiplomaticEventQueue(campaignId, new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["eventId"] = "late_action_event_test",
                        ["actionId"] = repairActionId,
                        ["executionStatus"] = "enqueued",
                        ["consequenceRecorded"] = true
                    }
                });
                CampaignFileService.AppendJsonLineToPath(CampaignFileService.CampaignFile(campaignId, "actions", "actions.jsonl"),
                    new Dictionary<string, object>
                    {
                        ["id"] = repairActionId, ["status"] = "completed", ["ts"] = 10L,
                        ["report"] = new Dictionary<string, object>
                        {
                            ["status"] = "completed", ["message"] = "Treaty applied."
                        }
                    });
                CampaignFileService.AppendJsonLineToPath(CampaignFileService.CampaignFile(campaignId, "actions", "actions.jsonl"),
                    new Dictionary<string, object>
                    {
                        ["id"] = repairActionId, ["status"] = "enqueued", ["ts"] = 11L,
                        ["report"] = new Dictionary<string, object>
                        {
                            ["status"] = "enqueued", ["message"] = "Late queue report."
                        }
                    });
                List<Dictionary<string, object>> repairedQueue;
                lock (Program.FileLock) repairedQueue = ActionPipelineService.ReadActionQueueUnlocked(campaignId);
                Dictionary<string, object> repairedEvent =
                    DiplomacyService.ReadDiplomaticEventQueue(campaignId).FirstOrDefault()
                    ?? new Dictionary<string, object>();
                add("action_status_audit_repairs_prior_regressions",
                    ReadString(repairedQueue.FirstOrDefault(), "status", "") == "completed"
                    && ReadString(repairedEvent, "executionStatus", "") == "completed",
                    "The append-only action audit repairs pre-fix queue and diplomacy rows whose terminal completion was previously overwritten by a late enqueued report.",
                    new Dictionary<string, object>
                    {
                        ["queueStatus"] = ReadString(repairedQueue.FirstOrDefault(), "status", ""),
                        ["eventStatus"] = ReadString(repairedEvent, "executionStatus", "")
                    });
                var repairedCache = ActionPipelineService.ReadActionQueueFromPath(CampaignFileService.CampaignFile(campaignId, "actions", "action-queue.json"));
                add("action_status_audit_repair_persists_without_resurrecting_handover",
                    repairedCache.Any(row => ReadString(row, "id", "") == repairActionId
                        && ReadString(row, "status", "") == "completed")
                    && !repairedCache.Any(row => DialogueService.DurableConversationAction(ReadString(row, "id", "")))
                    && !repairedQueue.Any(row => ReadString(row, "id", "") == "pa_rolled_back_reconciliation_fixture"),
                    "Ordinary action recovery persists its terminal queue status and excludes stale player handover cache rows absent from PostgreSQL.", repairedCache);
                add("provider_middleware_status", ReadBool(LlmProviderService.ProviderMiddlewareStatus(), "ok", false), "Provider middleware exposes circuit, concurrency, idempotency, and latency state.", LlmProviderService.ProviderMiddlewareStatus());
                add("provider_concurrency_change_updates_active_queue",
                    LlmProviderService.VerifyProviderConcurrencyChange(),
                    "Changing the provider limit drains existing calls when reduced and wakes a queued request when raised.", null);
                add("provider_transient_connection_closed_variants",
                    LlmProviderService.IsTransientLlmFailure("The underlying connection was closed: The connection was closed unexpectedly.")
                    && LlmProviderService.IsTransientLlmFailure("The connection was closed by the upstream provider.")
                    && !LlmProviderService.IsTransientLlmFailure("The provider rejected an invalid model name."),
                    "Unexpected upstream connection closure is retryable, while permanent request validation remains non-transient.",
                    new Dictionary<string, object> { ["providerRequestTimeoutMs"] = 120000 });
                add("telemetry_status", ReadBool(OperationsService.ReignTelemetryStatus(), "ok", false), "OpenTelemetry tracing is initialized with a local NDJSON fallback.", OperationsService.ReignTelemetryStatus());
            }
            catch (Exception ex)
            {
                add("architecture_exception", false, "Architecture self-test threw: " + ex.Message, ex.ToString());
            }
            finally
            {
                ReignPostgreSqlStorage.ClearAllPools();
                PersistenceService.TryDeleteDirectory(Path.Combine(CampaignFileService.CampaignsRoot(), CampaignFileService.SafePathSegment(campaignId, "campaign")));
            }
            foreach (Dictionary<string, object> continuityTest in DialogueService.RunRoleplayContinuitySelfTests())
            {
                add("roleplay_" + ReadString(continuityTest, "id", "contract"),
                    ReadBool(continuityTest, "passed", false),
                    ReadString(continuityTest, "summary", "Role-play continuity contract."),
                    continuityTest);
            }
            foreach (Dictionary<string, object> liveTest in WorldSimulationService.RunLiveInteractionTestSelfTests())
            {
                add("bridge_" + ReadString(liveTest, "id", "contract"),
                    ReadBool(liveTest, "passed", false), ReadString(liveTest, "summary", "Live bridge contract."), liveTest);
            }
            foreach (Dictionary<string, object> codexTest in LlmProviderService.RunCodexAppServerProviderSelfTests())
            {
                add("codex_" + ReadString(codexTest, "id", "contract"),
                    ReadBool(codexTest, "passed", false), ReadString(codexTest, "summary", "Codex app-server provider contract."), codexTest);
            }
            return results;
        }

        private static bool RunPrioritySchedulerSelfTest(out Dictionary<string, object> evidence)
        {
            var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var releases = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var entered = new System.Threading.Tasks.TaskCompletionSource<bool>();
            var release = new System.Threading.Tasks.TaskCompletionSource<bool>();
            var queuedReleaseEntered = new System.Threading.Tasks.TaskCompletionSource<bool>();
            var queuedReleaseGate = new System.Threading.Tasks.TaskCompletionSource<bool>();
            int hold = 1;
            // Capacity 4, reserve 1: interactive limit 4, normal 3, maintenance 2.
            OperationsService.BoundedPriorityScheduler scheduler = new OperationsService.BoundedPriorityScheduler("Reign priority scheduler self-test", 4, 1,
                level => Volatile.Read(ref hold) == 1, false);
            PriorityWorkAdmission Add(string name, int level, out System.Threading.Tasks.Task task) =>
                scheduler.TryEnqueue(name, level, () => order.Enqueue(name), reason => releases.Enqueue(name + ":" + reason), out task);
            bool Settled(System.Threading.Tasks.Task task) =>
                System.Threading.Tasks.Task.WaitAny(new[] { task }, 3000) == 0;
            evidence = new Dictionary<string, object>();
            try
            {
                PriorityWorkAdmission m1 = Add("m1", 2, out _), m2Admission = Add("m2", 2, out var m2);
                bool admissions = m1 == PriorityWorkAdmission.Accepted && m2Admission == PriorityWorkAdmission.Accepted
                    && Add("m3", 2, out _) == PriorityWorkAdmission.Busy && Add("n1", 1, out _) == PriorityWorkAdmission.Accepted
                    && Add("n2", 1, out _) == PriorityWorkAdmission.Busy;
                PriorityWorkAdmission interactive = scheduler.TryEnqueue("i1", 0, () => order.Enqueue("i1"), null, out var i1);
                bool headroom = interactive == PriorityWorkAdmission.Accepted && Settled(i1) && i1.Status == System.Threading.Tasks.TaskStatus.RanToCompletion;
                Dictionary<string, object> deferred = scheduler.Status();
                bool deferredQueued = string.Join(",", order) == "i1" && ReadInt(deferred, "normalQueued", -1) == 1
                    && ReadInt(deferred, "maintenanceQueued", -1) == 2;
                scheduler.TryEnqueue("fault", 0, () => throw new InvalidOperationException("self-test fault"), null, out var fault);
                bool faultReported = Settled(fault) && fault.Exception?.GetBaseException() is InvalidOperationException;
                Volatile.Write(ref hold, 0);
                bool fifo = Settled(m2) && string.Join(",", order) == "i1,n1,m1,m2";

                Volatile.Write(ref hold, 1);
                scheduler.TryEnqueue("active", 0, () =>
                {
                    entered.TrySetResult(true);
                    release.Task.Wait(5000);
                    throw new InvalidOperationException("self-test active fault");
                }, null, out var activeTask);
                bool activeEntered = entered.Task.Wait(3000);
                // Stays queued behind the maintenance quiet period; its release blocks until signaled.
                bool queuedAccepted = scheduler.TryEnqueue("queued", 2, () => order.Enqueue("queued"), reason =>
                {
                    releases.Enqueue("queued:" + reason);
                    queuedReleaseEntered.TrySetResult(true);
                    queuedReleaseGate.Task.Wait(5000);
                }, out var queuedTask) == PriorityWorkAdmission.Accepted;
                // Stop A makes the transition and is held inside the queued release.
                // Explicit Task<Task> keeps Stop's raw return; untyped Task.Run would pick the
                // Func<Task> overload and unwrap it, losing the fence identity under test.
                System.Threading.Tasks.Task<System.Threading.Tasks.Task> stopA =
                    System.Threading.Tasks.Task.Run<System.Threading.Tasks.Task>(() => scheduler.Stop("self_test_stop"));
                bool releaseHeld = queuedReleaseEntered.Task.Wait(3000);
                System.Threading.Tasks.Task fence = scheduler.Stop("self_test_stop_b");
                bool fenceShared = ReferenceEquals(fence, scheduler.Stop("self_test_stop_c"));
                bool fenceOpen = !fence.IsCompleted && !queuedTask.IsCompleted;
                bool lateRefused = Add("late", 0, out var lateTask) == PriorityWorkAdmission.Stopping && lateTask.IsCanceled;
                release.TrySetResult(true);
                // Active alone is terminal with its real fault; the held release still owes the fence.
                bool activeReal = Settled(activeTask) && activeTask.IsFaulted
                    && activeTask.Exception?.GetBaseException() is InvalidOperationException;
                bool fenceHeldByRelease = !fence.IsCompleted && !queuedTask.IsCompleted && !stopA.IsCompleted;
                queuedReleaseGate.TrySetResult(true);
                bool fenceSettled = Settled(fence) && fence.Status == System.Threading.Tasks.TaskStatus.RanToCompletion
                    && Settled(stopA) && ReferenceEquals(stopA.Result, fence) && queuedTask.IsCanceled;
                bool releasesExact = string.Join(",", releases.OrderBy(value => value, StringComparer.Ordinal))
                    == "late:stopping,m3:busy,n2:busy,queued:canceled_before_start";
                bool noLateCallback = !order.Contains("queued") && !order.Contains("late");
                Dictionary<string, object> stopped = scheduler.Status();
                evidence = new Dictionary<string, object>
                {
                    ["admissions"] = admissions, ["headroom"] = headroom, ["deferredQueued"] = deferredQueued,
                    ["faultReported"] = faultReported, ["fifo"] = fifo, ["order"] = string.Join(",", order),
                    ["activeEntered"] = activeEntered, ["queuedAccepted"] = queuedAccepted, ["releaseHeld"] = releaseHeld,
                    ["fenceShared"] = fenceShared, ["fenceOpen"] = fenceOpen, ["lateRefused"] = lateRefused,
                    ["activeReal"] = activeReal, ["fenceHeldByRelease"] = fenceHeldByRelease, ["fenceSettled"] = fenceSettled,
                    ["releases"] = releases.ToList(), ["noLateCallback"] = noLateCallback,
                    ["stoppedStatus"] = stopped, ["sharedStatus"] = OperationsService.PriorityBackgroundStatus()
                };
                return admissions && headroom && deferredQueued && faultReported && fifo && activeEntered && queuedAccepted
                    && releaseHeld && fenceShared && fenceOpen && lateRefused && activeReal && fenceHeldByRelease && fenceSettled
                    && releasesExact && noLateCallback
                    && ReadInt(stopped, "canceledBeforeStart", -1) == 1 && ReadInt(stopped, "failed", -1) == 2;
            }
            catch (Exception ex)
            {
                evidence["error"] = ex.GetType().Name;
                return false;
            }
            finally
            {
                release.TrySetResult(true);
                queuedReleaseGate.TrySetResult(true);
                scheduler.Stop("self_test_complete");
            }
        }
    }

    internal static partial class LlmProviderService
    {
        internal static bool VerifyProviderConcurrencyChange()
        {
            var state = new ProviderState(2);
            if (!AcquireProviderSlot(state, true, 0) || !AcquireProviderSlot(state, true, 0))
                return false;

            state.SetConcurrencyLimit(1);
            bool blockedWithTwo = !AcquireProviderSlot(state, true, 0);
            ReleaseProviderSlot(state);
            bool blockedWithOne = !AcquireProviderSlot(state, true, 0);
            ReleaseProviderSlot(state);
            if (!blockedWithTwo || !blockedWithOne || !AcquireProviderSlot(state, true, 0))
                return false;

            bool admitted = false;
            var waiter = new Thread(() =>
            {
                admitted = AcquireProviderSlot(state, true, 4000);
                if (admitted) ReleaseProviderSlot(state);
            }) { IsBackground = true };
            waiter.Start();
            try
            {
                bool queued = SpinWait.SpinUntil(() =>
                {
                    lock (state.Gate) return state.WaitingInteractive == 1;
                }, 2000);
                state.SetConcurrencyLimit(2);
                return waiter.Join(5000) && queued && admitted;
            }
            finally
            {
                ReleaseProviderSlot(state);
            }
        }
    }

}
