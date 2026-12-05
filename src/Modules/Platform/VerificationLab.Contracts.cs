using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace ReignBetaServer
{
    internal static partial class ConversationResponseService
    {
        internal static bool VerifyRetainedLogPayload(string root, string logPath, Dictionary<string, string> query)
        {
            string previousRoot = DiagnosticRootOverride.Value, previousError = DiagnosticLastError;
            DiagnosticRootOverride.Value = Path.Combine(root, "captures");
            try
            {
                DiagnosticWriteJson(Path.Combine(DiagnosticRoot, "capture.json"), TestDict("enabled", true));
                var trace = new ConversationDiagnosticTrace(query["campaignId"], "fixture-correlation", "fixture", "", TestDict());
                try
                {
                    const string retained = "Retained fixture evidence.";
                    string payloadId = trace.Payload(retained, Guid.NewGuid().ToString("N"));
                    var logged = TestDict("eventType", "fixture", "data", TestDict("traceId", trace.Id,
                        "payloadId", payloadId, "text", "omitted fixture text", "level", "warn"));
                    File.WriteAllLines(logPath, new[] { Json.Serialize(logged),
                        Json.Serialize(TestDict("eventType", "http.request", "data", TestDict("status", 503))) });
                    var warning = OperationsService.ReadLogApi(new(query) { ["severity"] = "warning", ["search"] = "payloadId" });
                    var link = ReadDictionary(ReadDictionaryList(warning, "entries").Single(), "relatedEvidence");
                    var target = new Dictionary<string, string> { ["traceId"] = ReadString(link, "traceId", ""),
                        ["payloadId"] = ReadString(link, "payloadId", "") };
                    var page = ConversationDiagnosticsPayloadApi(target);
                    return ReadString(link, "route", "") == "/api/diagnostics/conversations/payload"
                        && target["traceId"] == trace.Id && target["payloadId"] == payloadId && ReadBool(page, "ok", false)
                        && ReadString(page, "content", "") == retained
                        && ReadInt(OperationsService.ReadLogApi(new(query) { ["severity"] = "error" }), "returnedCount", -1) == 1;
                }
                finally { trace.Finish("completed"); }
            }
            finally { DiagnosticRootOverride.Value = previousRoot; DiagnosticLastError = previousError; }
        }
    }

    internal static partial class VerificationService
    {
        private static void RunLogPageContractChecks(List<Dictionary<string, object>> checks)
        {
            const string campaign = "log-page-fixture", file = "audit.jsonl";
            string root = Path.Combine(VerificationDir, "log-query", Guid.NewGuid().ToString("N"));
            string previous = Program.CampaignsRootOverride.Value;
            Program.CampaignsRootOverride.Value = root;
            try
            {
                string path = CampaignFileService.CampaignFile(campaign, "audit", file);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string id = Guid.NewGuid().ToString("N"), credential = "fixture-" + "credential-value";
                string privateText = "prompt-only\nÉlan雪🦊";
                string inlineCredential = "fixture-" + "header-value";
                const string bareAssignment = "password=O'fixture-suffix;fixture-tail";
                const string adjacentAssignments = """password=fixture-first;clientSecret="fixture-second value";mode=fixture-public""";
                const string nestedAssignment = "password=fixturePassword=fixture-opaque;mode=fixture-public";
                const string nestedQuoted = """password=fixturePrefix/field="fixture-quoted private";mode=fixture-public""";
                var data = TestDict("apiKey", credential, "reply", "A retained fixture reply.", "messages", privateText,
                    "header", "Authorization: Bearer " + inlineCredential, "line", "token='fixture labeled value'", "bare", bareAssignment,
                    "adjacent", adjacentAssignments, "nested", nestedAssignment, "nestedQuoted", nestedQuoted,
                    "memoryReferences", TestDict("quote", "hidden-reference-only"));
                var huge = TestDict("phase", "fixture.response", "severity", "warning", "campaignId", campaign,
                    "correlationId", "fixture-correlation", "auditId", id, "data", data);
                data["messages"] = privateText + new string('p', 612101 - Json.Serialize(huge).Length);
                string largeLine = Json.Serialize(huge);
                var old = TestDict("phase", "fixture.response", "severity", "warning", "actionId", "older",
                    "data", TestDict("messages", privateText));
                File.WriteAllLines(path, new[] { Json.Serialize(old), Json.Serialize(TestDict("type", "other")), largeLine });
                string original = File.ReadAllText(path);
                var query = new Dictionary<string, string> { ["file"] = file, ["campaignId"] = campaign, ["limit"] = "1",
                    ["search"] = privateText.ToLowerInvariant(), ["eventType"] = "FIXTURE.RESPONSE", ["severity"] = "WARNING" };
                var first = OperationsService.ReadLogApi(query);
                var entry = ReadDictionaryList(first, "entries").Single();
                var reference = ReadDictionary(entry, "relatedEvidence");
                void Check(string name, bool passed, Dictionary<string, object> measures = null) => AddVerificationCheck(checks,
                    "contracts.log_page_" + name, "contracts", passed, "Operational log " + name.Replace('_', ' '), measures);
                int WireBytes(object page) => Encoding.UTF8.GetByteCount(Json.Serialize(
                    DialogueService.ConversationReferenceTransportPayload(page, "GET", "/api/logs")));
                Check("first_row", largeLine.Length == 612101 && ReadBool(entry, "elided", false)
                    && ReadString(entry, "elisionReason", "") == "row_limit" && WireBytes(entry) <= 16384
                    && WireBytes(first) <= 262144 && ReadInt(first, "elidedCount", 0) == 1
                    && ReadInt(first, "responseCharacters", -1) == Json.Serialize(entry).Length
                    && ReadBool(first, "hasMore", false) && !ReadBool(first, "responseLimitReached", true) && !ReadBool(first, "truncated", true)
                    && !Json.Serialize(first).Contains("prompt-only") && !Json.Serialize(first).Contains(credential),
                    TestDict("storedCharacters", largeLine.Length, "entryBytes", WireBytes(entry), "bodyBytes", WireBytes(first)));
                Check("redacted_search", new[] { credential, inlineCredential, "fixture labeled value", "fixture-suffix", "fixture-tail",
                    "fixture-first", "fixture-second", "fixturePassword", "fixture-opaque", "fixturePrefix", "fixture-quoted", "hidden-reference-only" }.All(term => {
                    var result = OperationsService.ReadLogApi(new(query) { ["search"] = term });
                    return ReadInt(result, "returnedCount", -1) == 0 && !Json.Serialize(result).Contains(term);
                })
                    && OperationsService.RedactSupportText(bareAssignment) == "password=[REDACTED]"
                    && OperationsService.RedactSupportText(adjacentAssignments) == """password=[REDACTED];clientSecret="[REDACTED]";mode=fixture-public"""
                    && OperationsService.RedactSupportText(nestedAssignment) == "password=[REDACTED];mode=fixture-public"
                    && OperationsService.RedactSupportText(nestedQuoted) == "password=[REDACTED];mode=fixture-public"
                    && ReadInt(OperationsService.ReadLogApi(new(query) { ["search"] = "fixture-public" }), "returnedCount", -1) == 1
                    && ReadInt(OperationsService.ReadLogApi(new(query) { ["severity"] = "error" }), "returnedCount", -1) == 0
                    && ReadInt(OperationsService.ReadLogApi(new(query) { ["eventType"] = "absent" }), "returnedCount", -1) == 0
                    && File.ReadAllText(path) == original);
                var evidenceQuery = new Dictionary<string, string> { ["campaignId"] = campaign,
                    ["traceId"] = ReadString(reference, "traceId", ""), ["payloadId"] = ReadString(reference, "payloadId", ""), ["length"] = "1000" };
                var payload = ConversationResponseService.ConversationDiagnosticsPayloadApi(evidenceQuery);
                Check("pinned_evidence", ReadString(reference, "route", "") == "/api/diagnostics/conversations/payload"
                    && evidenceQuery["traceId"] == "legacy-" + id && evidenceQuery["payloadId"] == id
                    && ReadBool(payload, "ok", false) && ReadString(payload, "content", "").Contains("***")
                    && !ReadString(payload, "content", "").Contains(credential));

                File.AppendAllText(path, Json.Serialize(old) + "\n"); // Appending a new match must not shift the cursor.
                query["cursor"] = ReadString(first, "nextCursor", "");
                var second = OperationsService.ReadLogApi(query);
                var older = ReadDictionaryList(second, "entries").Single();
                Check("continuation", ReadString(older, "actionId", "") == "older" && !ReadBool(second, "hasMore", true)
                    && !older.ContainsKey("relatedEvidence") && ReadString(older, "unabridgedRow", "") == "unavailable_from_this_response"
                    && !Json.Serialize(older).Contains("prompt-only")
                    && !ReadBool(OperationsService.ReadLogApi(new(query) { ["search"] = "changed query" }), "ok", true));
                File.WriteAllLines(path, File.ReadAllLines(path).Skip(1).ToArray());
                Check("trimmed_cursor", !ReadBool(OperationsService.ReadLogApi(query), "ok", true));

                var rich = new Dictionary<string, object>();
                foreach (string key in new[] { "ts", "timestamp", "eventType", "phase", "requestType", "type", "kind", "severity",
                    "level", "status", "method", "path", "source", "mode", "model", "provider", "id", "eventId", "actionId", "heroId" })
                    rich[key] = new string('雪', 160);
                var packed = new Dictionary<string, object>(rich) { ["data"] = rich };
                File.WriteAllText(path, Json.Serialize(packed));
                var minimalPage = OperationsService.ReadLogApi(new() { ["file"] = file, ["campaignId"] = campaign });
                var minimal = ReadDictionaryList(minimalPage, "entries").Single();
                Check("minimal_elision", WireBytes(packed) > 16384 && WireBytes(minimal) <= 16384 && WireBytes(minimalPage) <= 262144
                    && ReadBool(minimal, "elided", false) && ReadString(minimal, "unabridgedRow", "") == "unavailable_from_this_response"
                    && !minimal.ContainsKey("data") && !minimal.ContainsKey("relatedEvidence"),
                    TestDict("sourceBytes", WireBytes(packed), "entryBytes", WireBytes(minimal), "bodyBytes", WireBytes(minimalPage)));

                // Fill the page with individually small, public rows, including JSON-escaped characters.
                var sample = TestDict("eventType", "fixture", "status", "info", "model", new string('+', 145),
                    "heroId", new string('h', 150), "eventId", new string('e', 150), "source", new string('s', 150));
                File.WriteAllLines(path, Enumerable.Range(0, 500).Select(n => {
                    sample["durationMs"] = n;
                    return Json.Serialize(sample);
                }));
                Check("expired", !ReadBool(OperationsService.ReadLogApi(query), "ok", true)
                    && !ReadBool(ConversationResponseService.ConversationDiagnosticsPayloadApi(evidenceQuery), "ok", true));
                query = new() { ["file"] = file, ["campaignId"] = campaign, ["limit"] = "500" };
                var seen = new List<int>();
                bool bounded = true, firstHitCeiling = false;
                int maxBody = 0, pages = 0;
                for (int pageNumber = 0; pageNumber < 500; pageNumber++)
                {
                    var page = OperationsService.ReadLogApi(query);
                    var rows = ReadDictionaryList(page, "entries");
                    maxBody = Math.Max(maxBody, WireBytes(page));
                    pages++;
                    if (seen.Count == 0) firstHitCeiling = ReadBool(page, "responseLimitReached", false);
                    bounded &= WireBytes(page) <= 262144 && rows.All(x => WireBytes(x) <= 16384)
                        && ReadInt(page, "returnedCount", -1) == rows.Count && ReadInt(page, "elidedCount", -1) == 0
                        && ReadBool(page, "truncated", true) == ReadBool(page, "responseLimitReached", false)
                        && ReadBool(page, "hasMore", false) == !string.IsNullOrEmpty(ReadString(page, "nextCursor", ""));
                    seen.AddRange(rows.Select(x => ReadInt(x, "durationMs", -1)));
                    query["cursor"] = ReadString(page, "nextCursor", "");
                    if (query["cursor"].Length == 0 || rows.Count == 0 || seen.Count >= 500) break;
                }
                Check("wire_budget_and_order", bounded && firstHitCeiling && query["cursor"].Length == 0
                    && seen.SequenceEqual(Enumerable.Range(0, 500).Reverse()), TestDict("pages", pages, "rows", seen.Count, "maxBodyBytes", maxBody));

                File.WriteAllLines(path, Enumerable.Range(0, 501).Select(n => Json.Serialize(TestDict("durationMs", n))));
                query["limit"] = "5000";
                var countPage = OperationsService.ReadLogApi(query);
                var countRows = ReadDictionaryList(countPage, "entries");
                var tailPage = OperationsService.ReadLogApi(new(query) { ["cursor"] = ReadString(countPage, "nextCursor", "") });
                var tailRows = ReadDictionaryList(tailPage, "entries");
                Check("row_count_limit", ReadInt(countPage, "requestedLimit", -1) == 500 && ReadInt(countPage, "returnedCount", -1) == 500
                    && countRows.Select(row => ReadInt(row, "durationMs", -1)).SequenceEqual(Enumerable.Range(1, 500).Reverse())
                    && WireBytes(countPage) <= 262144 && ReadBool(countPage, "hasMore", false)
                    && !ReadBool(countPage, "truncated", true) && !ReadBool(countPage, "responseLimitReached", true)
                    && tailRows.Count == 1 && ReadInt(tailRows[0], "durationMs", -1) == 0 && !ReadBool(tailPage, "hasMore", true),
                    TestDict("requested", 5000, "returned", countRows.Count, "olderMatches", tailRows.Count));

                string promptId = Guid.NewGuid().ToString("N");
                var prompt = TestDict("evidenceId", promptId, "correlationId", "shared", "campaignId", campaign,
                    "complete", true, "messages", new[] { TestDict("content", "first fixture attempt") });
                string ledger = CampaignFileService.CampaignFile(campaign, "audit", "prompt-evidence.jsonl");
                string attempt = Json.Serialize(prompt);
                prompt["evidenceId"] = Guid.NewGuid().ToString("N");
                prompt["messages"] = new[] { TestDict("content", "newer fixture attempt") };
                File.WriteAllLines(ledger, new[] { attempt, Json.Serialize(prompt) });
                var linked = TestDict("data", TestDict("campaignId", campaign), "correlationId", "shared", "promptEvidenceId", promptId,
                    "request", TestDict("messages", "private prompt body"));
                File.WriteAllText(path, Json.Serialize(linked));
                query.Remove("cursor");
                var link = ReadDictionary(ReadDictionaryList(OperationsService.ReadLogApi(query), "entries").Single(), "relatedEvidence");
                var pinned = new Dictionary<string, string> { ["campaignId"] = ReadString(link, "campaignId", ""),
                    ["correlationId"] = ReadString(link, "correlationId", ""), ["evidenceId"] = ReadString(link, "evidenceId", "") };
                Check("pinned_attempt", ReadString(link, "route", "") == "/audit/prompt" && pinned["evidenceId"] == promptId
                    && ReadString(DialogueService.ReadPromptEvidenceApi(pinned), "content", "") == "first fixture attempt");
                File.WriteAllText(ledger, Json.Serialize(prompt));
                linked.Remove("promptEvidenceId");
                File.WriteAllText(path, Json.Serialize(linked));
                Check("expired_attempt", !ReadBool(DialogueService.ReadPromptEvidenceApi(pinned), "ok", true)
                    && !ReadDictionaryList(OperationsService.ReadLogApi(query), "entries").Single().ContainsKey("relatedEvidence"));

                Check("pinned_payload", ConversationResponseService.VerifyRetainedLogPayload(root, path, query));

                File.WriteAllLines(path, new[] {
                    Json.Serialize(TestDict("eventType", "diagnostics.test_llm", "data", TestDict("ok", false))),
                    Json.Serialize(TestDict("eventType", "diagnostics.test_llm", "data", TestDict("ok", true))),
                    Json.Serialize(TestDict("eventType", "fixture", "data", TestDict("status", "warn"))) });
                var failed = ReadDictionaryList(OperationsService.ReadLogApi(new(query) { ["severity"] = "error" }), "entries");
                var succeeded = ReadDictionaryList(OperationsService.ReadLogApi(new(query) { ["severity"] = "info" }), "entries");
                Check("operational_severity", failed.Count == 1 && !ReadBool(ReadDictionary(failed[0], "data"), "ok", true)
                    && succeeded.Count == 1 && ReadBool(ReadDictionary(succeeded[0], "data"), "ok", false)
                    && ReadInt(OperationsService.ReadLogApi(new(query) { ["severity"] = "warning" }), "returnedCount", -1) == 1
                    && ReadInt(OperationsService.ReadLogApi(new(query) { ["severity"] = "unclassified" }), "returnedCount", -1) == 0);

                string queuePath = CampaignFileService.CampaignFile(campaign, "actions", "action-queue.json");
                Directory.CreateDirectory(Path.GetDirectoryName(queuePath));
                var queueQuery = new Dictionary<string, string> { ["campaignId"] = campaign, ["file"] = "action-queue.json",
                    ["search"] = "QUEUE-ONLY", ["limit"] = "1" };
                var missing = OperationsService.ReadLogApi(queueQuery);
                string queueText = Json.Serialize(new[] {
                    TestDict("id", "old", "payload", TestDict("text", "queue-only", "apiKey", credential)),
                    TestDict("id", "new", "payload", TestDict("text", "queue-only", "apiKey", credential)) });
                File.WriteAllText(queuePath, queueText);
                var queuePage = OperationsService.ReadLogApi(queueQuery);
                var queueTail = OperationsService.ReadLogApi(new(queueQuery) { ["cursor"] = ReadString(queuePage, "nextCursor", "") });
                Check("action_queue_array", ReadInt(missing, "returnedCount", -1) == 0 && ReadBool(queuePage, "hasMore", false)
                    && ReadString(ReadDictionaryList(queuePage, "entries").Single(), "id", "") == "new"
                    && ReadString(ReadDictionaryList(queueTail, "entries").Single(), "id", "") == "old" && !ReadBool(queueTail, "hasMore", true)
                    && WireBytes(queuePage) <= 262144 && !Json.Serialize(queuePage).Contains("queue-only") && !Json.Serialize(queuePage).Contains(credential)
                    && File.ReadAllText(queuePath) == queueText);

                string preview = Path.Combine(VerificationDir, "log-query-ui", "control-center.html");
                Directory.CreateDirectory(Path.GetDirectoryName(preview));
                File.WriteAllText(preview, Program.ControlCenterHtml());
            }
            finally
            {
                Program.CampaignsRootOverride.Value = previous;
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        private static void RunBuildAndContractChecks(
            List<Dictionary<string, object>> checks,
            bool includeExpensiveSubsystems)
        {
            if (Program.HasArg(Environment.GetCommandLineArgs(), "--run-verification") && Program.ActiveServerPort <= 0)
            {
                RunLogPageContractChecks(checks);
                AddSubsystemListSummary(checks, "contracts.campaign_provider_wait", "save_load", PersistenceService.RunCampaignProviderWaitSelfTests(), caseResultLimit:64);
            }
            AddSubsystemListSummary(checks, "contracts.wanderer_population", "characters", CharactersService.RunWandererPopulationTests());
            AddSubsystemListSummary(checks, "contracts.encountered_residents", "characters", CharactersService.RunEncounteredResidentTests());
            AddSubsystemListSummary(checks, "contracts.tavern_house", "characters", CharactersService.RunTavernHouseContractTests());
            AddSubsystemListSummary(checks, "contracts.starting_children", "characters", CharactersService.RunStartingChildrenTests());
            AddSubsystemListSummary(checks, "contracts.conversation_intoxication", "conversation_modes", DialogueService.RunConversationIntoxicationSelfTests());
            AddSubsystemListSummary(checks, "contracts.dialogue_marriage", "actions_trade",
                WorldSimulationService.RunDialogueMarriageActionAssertions().Concat(WorldSimulationService.VerifyDialogueMarriageNormalization()).ToList());
#if !REIGN_EXCLUDE_COURT
            AddSubsystemListSummary(checks, "contracts.castle_scene_context", "conversation_modes", DialogueService.RunConversationSceneStateSelfTests());
            AddSubsystemListSummary(checks, "contracts.sovereign_conduct", "conversation_modes", DialogueService.RunPoliticalDangerPostureSelfTests());
            AddSubsystemListSummary(checks, "contracts.sovereign_identity", "knowledge_identity", CharactersService.RunIdentitySubsystemSelfTests());
            AddSubsystemListSummary(checks, "contracts.court_and_resident_ambassadors", "court_system", CourtService.RunCourtSelfTests());
            bool courtAuthorityStability = !Reign.Core.Contracts.Court.ReignCourtAuthorityStability.ShouldInterrupt(1)
                && !Reign.Core.Contracts.Court.ReignCourtAuthorityStability.ShouldInterrupt(2)
                && Reign.Core.Contracts.Court.ReignCourtAuthorityStability.ShouldInterrupt(3)
                && Reign.Core.Contracts.Court.ReignCourtAuthorityStability.RecordFailure(0) == 1
                && Reign.Core.Contracts.Court.ReignCourtAuthorityStability.RecordFailure(2) == 3
                && Reign.Core.Contracts.Court.ReignCourtAuthorityStability.RecordFailure(3) == 3;
            AddVerificationCheck(checks, "contracts.court_authority_stability", "court_system",
                courtAuthorityStability,
                "Court authority interruption requires three consecutive matching failures while successful observations reset the client counter.",
                new Dictionary<string, object>
                {
                    ["requiredConsecutiveFailures"] = Reign.Core.Contracts.Court.ReignCourtAuthorityStability.RequiredConsecutiveFailures
                });
#endif
            AddSubsystemListSummary(checks, "contracts.portrait_derivatives", "portraits_images", PortraitsService.RunPortraitDerivativeSelfTests());
            AddSubsystemListSummary(checks, "contracts.outfit_changes", "portraits_images", PortraitsService.RunOutfitChangeContractTests());
            AddSubsystemListSummary(checks, "contracts.portrait_refresh", "portraits_images", PortraitsService.RunPortraitRefreshContractTests());
            AddSubsystemListSummary(checks, "contracts.image_generation_profiles", "portraits_images", PortraitsService.RunPortraitProviderAdapterContractTests());
            AddSubsystemListSummary(checks, "contracts.chat_view", "portraits_images", PortraitsService.RunChatViewContractTests());
            if (includeExpensiveSubsystems)
            {
                AddSubsystemListSummary(checks, "contracts.spymaster", "spymaster", SpymasterService.RunSpymasterSystemSelfTests());
                AddSubsystemListSummary(checks, "contracts.mbti_relationship_lifecycle", "memory_relationships", RelationshipsService.RunCurrentRelationshipSelfTests());
                AddSubsystemListSummary(checks, "contracts.notable_mbti", "memory_relationships", RelationshipsService.RunNotableMbtiSelfTests(), caseResultLimit: 64);
            }
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_models", "conversation_modes", DialogueService.RunFinalConversationGauntletModelSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_catalog", "conversation_modes", DialogueService.RunFinalConversationGauntletCatalogSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_fixtures", "conversation_modes", DialogueService.RunFinalConversationGauntletFixtureSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_evidence", "conversation_modes", DialogueService.RunFinalConversationGauntletEvidenceSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_evaluation", "conversation_modes", DialogueService.RunFinalConversationGauntletEvaluationSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_scheduler", "conversation_modes", DialogueService.RunFinalConversationGauntletSchedulerSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_actions", "actions_trade", DialogueService.RunFinalConversationGauntletActionSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_reports", "conversation_modes", DialogueService.RunFinalConversationGauntletReportSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_provider_budget", "conversation_modes", DialogueService.RunFinalConversationGauntletProviderBudgetSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_coverage", "conversation_modes", DialogueService.RunFinalConversationGauntletCoverageSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_readiness_selection", "conversation_modes", DialogueService.RunFinalConversationGauntletReadinessSelectionSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_manifest", "conversation_modes", DialogueService.RunFinalConversationGauntletManifestSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_long_horizon_budget", "conversation_modes", DialogueService.RunFinalConversationGauntletLongHorizonBudgetSelfTests());
            AddSubsystemListSummary(checks, "contracts.final_conversation_gauntlet_lifecycle", "conversation_modes", DialogueService.RunFinalConversationGauntletLifecycleSelfTests());
            string root = FindVerificationSourceRoot();
            bool sourceFound = !string.IsNullOrWhiteSpace(root);
            AddVerificationCheck(checks, "contracts.source_root", "contracts", sourceFound, sourceFound ? "Workspace source root discovered." : "Workspace source root could not be discovered.", new Dictionary<string, object> { ["sourceRoot"] = root });
            if (!sourceFound) return;

            string clientRoot = Path.Combine(root, "ReignBeta");
            string serverRoot = Path.Combine(root, "ReignServer");
            string controlCenterMarkup = File.ReadAllText(Path.Combine(serverRoot, "ui", "index.html"));
            string notableMbtiPath = VerificationSourceLocator.ResolveUnique(serverRoot, "NotableMbtiProfiles.cs", "src");
            string mbtiProgramSource = VerificationSourceLocator.ReadServerProgramAreaSourceText(serverRoot);
            string cachingSource = VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "PromptCaching.cs", "src");
            string diplomacySource = VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "WorldDiplomacyDirector.cs", "src");
            string sceneSource = File.ReadAllText(VerificationSourceLocator.ResolveUnique(serverRoot, "ConversationSceneState.cs", "src"));
            string memorySource = VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "CategorizedMemory.cs", "src");
            string portraitSource = VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "PortraitGeneration.cs", "src");
            bool mbtiPromptCoverage = File.Exists(notableMbtiPath)
                && mbtiProgramSource.Contains("BuildCharacterMbtiPromptBlock", StringComparison.Ordinal)
                && cachingSource.Contains("BuildCharacterMbtiPromptBlock", StringComparison.Ordinal)
                && diplomacySource.Contains("BuildCharacterMbtiPromptBlock", StringComparison.Ordinal)
                && sceneSource.Contains("mbtiProfile", StringComparison.Ordinal)
                && !memorySource.Contains("BuildCharacterMbtiPromptBlock", StringComparison.Ordinal)
                && !portraitSource.Contains("BuildCharacterMbtiPromptBlock", StringComparison.Ordinal);
            AddVerificationCheck(checks, "contracts.notable_mbti_prompt_scope", "memory_relationships", mbtiPromptCoverage,
                mbtiPromptCoverage
                    ? "MBTI is included in dialogue, event, correspondence, diplomacy, scene, and action decisions while excluded from memory consolidation and portraits."
                    : "One or more MBTI prompt-scope contracts are missing.", null);

            string nativeEditorSource = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            bool nativeTraitSync = new[] { "Valor", "Generosity", "Honor", "Mercy", "Calculating" }
                .All(name => nativeEditorSource.Contains(name, StringComparison.Ordinal))
                && nativeEditorSource.Contains("SetTraitLevel", StringComparison.Ordinal);
            AddVerificationCheck(checks, "contracts.notable_mbti_native_sync", "memory_relationships", nativeTraitSync,
                nativeTraitSync
                    ? "The existing idempotent Character Editor command path applies all five native Bannerlord personality traits."
                    : "The native Character Editor trait application contract is incomplete.", null);

            List<string> actionNames = DiscoverClientActionNames(clientRoot);
            AddVerificationCheck(checks, "contracts.action_catalog", "contracts", actionNames.Count >= 70, "Discovered " + actionNames.Count + " action enum members.", new Dictionary<string, object> { ["actions"] = actionNames });

            List<string> missingPrompts = Program.PromptFileNames.Where(name => !File.Exists(Path.Combine(Program.PromptsDir, name))).ToList();
            AddVerificationCheck(checks, "contracts.prompts", "contracts", missingPrompts.Count == 0, missingPrompts.Count == 0 ? "All registered prompt files exist." : "Missing registered prompt files.", new Dictionary<string, object> { ["registered"] = Program.PromptFileNames.Length, ["missing"] = missingPrompts });

            string[] portraitPromptLayers = { "portrait_identity.txt", "portrait_composition.txt", PortraitsService.PortraitBodyPromptFile, "portrait_prompt_style.txt", "portrait_output_rules.txt" };
            bool portraitPromptCatalogValid = portraitPromptLayers.All(name => Program.PromptFileNames.Contains(name, StringComparer.OrdinalIgnoreCase));
			bool redundantGenericClothingRemoved = !Program.PromptFileNames.Contains("portrait_clothing.txt", StringComparer.OrdinalIgnoreCase)
				&& !File.Exists(Path.Combine(Program.PromptsDir, "portrait_clothing.txt"));
			bool portraitClothingCatalogValid = PortraitsService.PortraitClothingPromptFileNames.Length == 56
				&& PortraitsService.PortraitClothingPromptFileNames.All(name => Program.PromptFileNames.Contains(name, StringComparer.OrdinalIgnoreCase))
				&& PortraitsService.PortraitClothingPromptFileNames.All(name => File.Exists(Path.Combine(Program.PromptsDir, name)));
			bool portraitPhysicalConfidenceCatalogValid = PortraitsService.PortraitPhysicalConfidencePromptFileNames.Length == 5
				&& PortraitsService.PortraitPhysicalConfidencePromptFileNames.All(name => Program.PromptFileNames.Contains(name, StringComparer.OrdinalIgnoreCase))
				&& PortraitsService.PortraitPhysicalConfidencePromptFileNames.All(name => File.Exists(Path.Combine(Program.PromptsDir, name)));
            string portraitExclusions = PromptService.DefaultPromptText("portrait_output_rules.txt", PromptService.DefaultPromptTemplates());
            bool portraitOutputSafetyValid = portraitExclusions.IndexOf("white footer", StringComparison.OrdinalIgnoreCase) >= 0
                && portraitExclusions.IndexOf("captions", StringComparison.OrdinalIgnoreCase) >= 0
                && portraitExclusions.IndexOf("ages", StringComparison.OrdinalIgnoreCase) >= 0;
			AddVerificationCheck(checks, "contracts.portrait_prompt_library", "contracts", portraitPromptCatalogValid && redundantGenericClothingRemoved && portraitClothingCatalogValid && portraitPhysicalConfidenceCatalogValid && portraitOutputSafetyValid,
				portraitPromptCatalogValid && redundantGenericClothingRemoved && portraitClothingCatalogValid && portraitPhysicalConfidenceCatalogValid && portraitOutputSafetyValid ? "Shared portrait layers exclude the redundant generic clothing prompt; 21 culture/rank and 35 culture/notable-occupation clothing prompts plus five female physical-confidence prompts are editable; output text/footer exclusions are registered." : "Portrait prompt library contract is incomplete.",
				new Dictionary<string, object> { ["layers"] = portraitPromptLayers, ["clothingPrompts"] = PortraitsService.PortraitClothingPromptFileNames.Length, ["physicalConfidencePrompts"] = PortraitsService.PortraitPhysicalConfidencePromptFileNames.Length, ["outputSafety"] = portraitOutputSafetyValid });

            Dictionary<string, object> portraitSample = new Dictionary<string, object>
            {
                ["characterName"] = "Ira",
                ["ageYears"] = 27,
                ["cultureName"] = "Empire",
				["gender"] = "woman",
				["clanTier"] = 5,
				["socialStation"] = "high noble",
				["flirtatiousnessPercentage"] = 90,
				["confidencePercentage"] = 60
            };
            string assembledPortraitPrompt = PortraitsService.BuildPortraitPrompt(portraitSample, "Character information:\nAge: 27\nCulture: Empire");
			string vlandianLandownerPrompt = PortraitsService.BuildPortraitPrompt(new Dictionary<string, object>
			{
				["characterName"] = "Alary",
				["ageYears"] = 40,
				["cultureName"] = "Vlandia",
				["gender"] = "man",
				["clanTier"] = 2,
				["socialStation"] = "landowner",
				["flirtatiousnessPercentage"] = 100,
				["confidencePercentage"] = 100
			}, "");
			string battanianMinorLordPrompt = PortraitsService.BuildPortraitPrompt(new Dictionary<string, object>
			{
				["characterName"] = "Maireas",
				["ageYears"] = 33,
				["cultureName"] = "Battania",
				["gender"] = "woman",
				["clanTier"] = 3,
				["socialStation"] = "lesser lord",
				["flirtatiousnessPercentage"] = 20,
				["confidencePercentage"] = 20
			}, "");
			string aseraiMerchantPrompt = PortraitsService.BuildPortraitPrompt(new Dictionary<string, object>
			{
				["characterName"] = "Jawwal",
				["ageYears"] = 44,
				["cultureName"] = "Aserai",
				["gender"] = "man",
				["clanTier"] = 0,
				["socialStation"] = "unranked",
				["occupation"] = "Merchant",
				["isNotable"] = true
			}, "");
			string[] notableCultures = { "Vlandia", "Battania", "Sturgia", "Empire", "Aserai", "Khuzait", "Nord" };
			string[] notableOccupations = { "Merchant", "Artisan", "GangLeader", "Headman", "RuralNotable" };
			bool notableClothingSelectionValid = true;
			foreach (string notableCulture in notableCultures)
			{
				foreach (string notableOccupation in notableOccupations)
				{
					string selected = PortraitsService.SelectPortraitClothingPromptFile(new Dictionary<string, object>
					{
						["cultureName"] = notableCulture,
						["occupation"] = notableOccupation,
						["isNotable"] = true
					});
					notableClothingSelectionValid &= !string.IsNullOrWhiteSpace(selected)
						&& PortraitsService.PortraitClothingPromptFileNames.Contains(selected, StringComparer.OrdinalIgnoreCase)
						&& !string.IsNullOrWhiteSpace(PromptService.DefaultPromptText(selected, PromptService.DefaultPromptTemplates()));
				}
			}
			AddVerificationCheck(checks, "contracts.portrait_notable_clothing", "portraits_images", notableClothingSelectionValid
				&& aseraiMerchantPrompt.Contains("Prosperous Aserai merchant clothing")
				&& aseraiMerchantPrompt.IndexOf("Aserai landowner attire", StringComparison.OrdinalIgnoreCase) < 0,
				notableClothingSelectionValid ? "All 35 culture/occupation notable combinations select an editable clothing-only prompt." : "Notable portrait clothing selection is incomplete.",
				new Dictionary<string, object> { ["cultures"] = notableCultures.Length, ["occupations"] = notableOccupations.Length, ["prompts"] = 35 });
			Dictionary<string, object> portraitPhysicalConfidence = ReadDictionary(portraitSample, "physicalConfidence") ?? new Dictionary<string, object>();
			int[] portraitBoundaryScores = { 0, 20, 21, 40, 41, 60, 61, 80, 81, 100 };
			string[] portraitBoundaryProfiles = { "00-20", "00-20", "21-40", "21-40", "41-60", "41-60", "61-80", "61-80", "81-100", "81-100" };
			bool portraitBoundariesValid = true;
			for (int boundaryIndex = 0; boundaryIndex < portraitBoundaryScores.Length; boundaryIndex++)
			{
				Dictionary<string, object> boundaryPayload = new Dictionary<string, object>
				{
					["gender"] = "woman",
					["physicalConfidence"] = new Dictionary<string, object> { ["score"] = portraitBoundaryScores[boundaryIndex] }
				};
				string selected = PortraitsService.SelectPortraitPhysicalConfidencePromptFile(boundaryPayload);
				portraitBoundariesValid &= selected.IndexOf(portraitBoundaryProfiles[boundaryIndex].Replace("-", "_"), StringComparison.OrdinalIgnoreCase) >= 0;
			}
			bool portraitPhysicalConfidenceValid = ReadInt(portraitPhysicalConfidence, "score", -1) == 83
				&& ReadString(portraitPhysicalConfidence, "profile", "") == "81-100"
				&& portraitBoundariesValid
				&& assembledPortraitPrompt.Contains("FEMALE PHYSICAL CONFIDENCE MODIFIER - 81 TO 100")
				&& assembledPortraitPrompt.Contains("physical_confidence score: 83 out of 100")
				&& battanianMinorLordPrompt.Contains("FEMALE PHYSICAL CONFIDENCE MODIFIER - 00 TO 20")
				&& vlandianLandownerPrompt.IndexOf("FEMALE PHYSICAL CONFIDENCE MODIFIER", StringComparison.OrdinalIgnoreCase) < 0;
			AddVerificationCheck(checks, "contracts.portrait_physical_confidence", "portraits_images", portraitPhysicalConfidenceValid,
				portraitPhysicalConfidenceValid ? "Female portrait physical_confidence is weighted 75% Flirtatiousness and 25% Confidence, selects one profile, and never modifies male clothing." : "Portrait physical-confidence weighting, selection, or female-only gating failed.",
				new Dictionary<string, object> { ["score"] = ReadInt(portraitPhysicalConfidence, "score", -1), ["profile"] = ReadString(portraitPhysicalConfidence, "profile", ""), ["boundariesValid"] = portraitBoundariesValid });
            bool portraitAssemblyValid = assembledPortraitPrompt.Contains("Ira")
                && assembledPortraitPrompt.Contains("27 years old")
                && assembledPortraitPrompt.Contains("Empire culture")
				&& assembledPortraitPrompt.Contains("tier 5")
                && assembledPortraitPrompt.Contains("high noble")
				&& assembledPortraitPrompt.Contains("Calradic Imperial high-noble attire")
				&& assembledPortraitPrompt.IndexOf("Vlandian landowner attire", StringComparison.OrdinalIgnoreCase) < 0
				&& vlandianLandownerPrompt.Contains("Vlandian landowner attire")
				&& vlandianLandownerPrompt.IndexOf("Vlandian high-noble attire", StringComparison.OrdinalIgnoreCase) < 0
				&& battanianMinorLordPrompt.Contains("Battanian minor-lord attire")
                && assembledPortraitPrompt.IndexOf("Character information:", StringComparison.OrdinalIgnoreCase) < 0
                && assembledPortraitPrompt.IndexOf("\nAge:", StringComparison.OrdinalIgnoreCase) < 0
                && assembledPortraitPrompt.IndexOf("\nCulture:", StringComparison.OrdinalIgnoreCase) < 0
                && assembledPortraitPrompt.IndexOf("white footer panels", StringComparison.OrdinalIgnoreCase) >= 0
                && assembledPortraitPrompt.IndexOf("full head-to-toe body portrait", StringComparison.OrdinalIgnoreCase) >= 0
                && assembledPortraitPrompt.IndexOf("upright and centered on the image's vertical axis", StringComparison.OrdinalIgnoreCase) >= 0
                && assembledPortraitPrompt.IndexOf("chest-up", StringComparison.OrdinalIgnoreCase) < 0
                && assembledPortraitPrompt.IndexOf("No full body", StringComparison.OrdinalIgnoreCase) < 0;
            AddVerificationCheck(checks, "contracts.portrait_prompt_assembly", "contracts", portraitAssemblyValid,
                portraitAssemblyValid ? "Portrait prompts assemble as centered, upright, full-body images without conflicting chest-up or label-card formatting." : "Full-body portrait prompt assembly contract failed.",
                new Dictionary<string, object> { ["assembledChars"] = assembledPortraitPrompt.Length });

            string guiRoot = Path.Combine(clientRoot, "GUI");
            List<string> xmlFailures = new List<string>();
            int xmlCount = 0;
            foreach (string path in (Directory.Exists(guiRoot) ? Directory.GetFiles(guiRoot, "*.xml", SearchOption.AllDirectories) : new string[0])
                .Where(path => !IsExcludedCourtVerificationArtifact(path)))
            {
                xmlCount++;
                try { XmlDocument document = new XmlDocument(); document.Load(path); }
                catch (Exception ex) { xmlFailures.Add(Path.GetFileName(path) + ": " + ex.Message); }
            }
            AddVerificationCheck(checks, "contracts.gui_xml", "ui_contracts", xmlCount >= 7 && xmlFailures.Count == 0, "Parsed " + xmlCount + " GUI XML files.", new Dictionary<string, object> { ["failures"] = xmlFailures });

            string governmentScaleLockPrefab = Path.Combine(guiRoot, "Prefabs", "ReignGovernmentScreen.xml");
            string diplomacyScaleLockPrefab = Path.Combine(guiRoot, "Prefabs", "ReignDiplomacyAnnouncementScreen.xml");
            XmlDocument governmentScaleLockDocument = TryParseVerificationXml(
                File.Exists(governmentScaleLockPrefab) ? File.ReadAllText(governmentScaleLockPrefab) : "");
            XmlDocument diplomacyScaleLockDocument = TryParseVerificationXml(
                File.Exists(diplomacyScaleLockPrefab) ? File.ReadAllText(diplomacyScaleLockPrefab) : "");
            XmlElement governmentScaleLockCanvas = FindVerificationXmlElementById(
                governmentScaleLockDocument, "GovernmentCanvas");
            XmlElement diplomacyScaleLockCanvas = FindVerificationXmlElementById(
                diplomacyScaleLockDocument, "DiplomacyAnnouncement");
            XmlElement diplomacyScaleLockWidth = diplomacyScaleLockDocument?
                .SelectSingleNode("/Prefab/Constants/Constant[@Name='PanelWidth']") as XmlElement;
            XmlElement diplomacyScaleLockHeight = diplomacyScaleLockDocument?
                .SelectSingleNode("/Prefab/Constants/Constant[@Name='PanelHeight']") as XmlElement;
            bool modernFullShellScaleLockContract = governmentScaleLockCanvas != null
                && diplomacyScaleLockCanvas != null
                && VerificationXmlAttributeEquals(governmentScaleLockCanvas, "DoNotUseCustomScaleAndChildren", "true")
                && VerificationXmlAttributeEquals(governmentScaleLockCanvas, "WidthSizePolicy", "Fixed")
                && VerificationXmlAttributeEquals(governmentScaleLockCanvas, "HeightSizePolicy", "Fixed")
                && VerificationXmlAttributeEquals(governmentScaleLockCanvas, "SuggestedWidth", "1672")
                && VerificationXmlAttributeEquals(governmentScaleLockCanvas, "SuggestedHeight", "941")
                && VerificationXmlAttributeEquals(diplomacyScaleLockCanvas, "DoNotUseCustomScaleAndChildren", "true")
                && VerificationXmlAttributeEquals(diplomacyScaleLockCanvas, "WidthSizePolicy", "Fixed")
                && VerificationXmlAttributeEquals(diplomacyScaleLockCanvas, "HeightSizePolicy", "Fixed")
                && VerificationXmlAttributeEquals(diplomacyScaleLockCanvas, "SuggestedWidth", "!PanelWidth")
                && VerificationXmlAttributeEquals(diplomacyScaleLockCanvas, "SuggestedHeight", "!PanelHeight")
                && VerificationXmlAttributeEquals(diplomacyScaleLockWidth, "Value", "1672")
                && VerificationXmlAttributeEquals(diplomacyScaleLockHeight, "Value", "941");
            AddVerificationCheck(checks, "contracts.modern_full_shell_scale_lock", "ui_contracts", modernFullShellScaleLockContract,
                modernFullShellScaleLockContract
                    ? "Government and Diplomacy retain their fixed 1672x941 authored shells without applying the UI custom scale a second time to their children."
                    : "A fixed modern full-shell canvas can be enlarged and clipped by applying the UI custom scale twice.",
                new Dictionary<string, object>
                {
                    ["governmentPrefab"] = governmentScaleLockPrefab,
                    ["governmentScaleLock"] = governmentScaleLockCanvas?.GetAttribute("DoNotUseCustomScaleAndChildren") ?? "",
                    ["diplomacyPrefab"] = diplomacyScaleLockPrefab,
                    ["diplomacyScaleLock"] = diplomacyScaleLockCanvas?.GetAttribute("DoNotUseCustomScaleAndChildren") ?? "",
                    ["diplomacyWidth"] = diplomacyScaleLockWidth?.GetAttribute("Value") ?? "",
                    ["diplomacyHeight"] = diplomacyScaleLockHeight?.GetAttribute("Value") ?? ""
                });

            string warCouncilPrefab = Path.Combine(guiRoot, "Prefabs", "ReignWarCouncilScreen.xml");
            string warCouncilXml = File.Exists(warCouncilPrefab) ? File.ReadAllText(warCouncilPrefab) : "";
            string warCouncilVm = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string warCouncilVmScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignWarCouncilScreenVM");
            string warCouncilManager = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string warCouncilMapWidget = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string warCouncilMapWidgetScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignWarCouncilMapWidget");
            string warCouncilLiveHost = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string warCouncilArtFactoryPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignEventArtTextureFactory.cs");
            string warCouncilArtFactory = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string warCouncilArtFactoryScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignEventArtTextureFactory");
            string warCouncilTextureFactoryPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "TextureFactory.cs");
            string warCouncilTextureFactory = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string warCouncilBehavior = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string warCouncilArt = Path.Combine(guiRoot, "SpriteParts", "ui_reignbeta_war_council");
            byte[] warCouncilChannelProbe = AIPortraits.PngEncoder.EncodeRgba(new byte[] { 201, 37, 11, 255 }, 1, 1);
            byte[] warCouncilSwappedProbe = AIPortraits.PngReencode.SwapRedBlueToPngEncoderFormat(warCouncilChannelProbe);
            byte[] warCouncilSwappedRgba = AIPortraits.PngReencode.DecodeToRgba(warCouncilSwappedProbe, out int warCouncilProbeWidth, out int warCouncilProbeHeight);
            bool warCouncilSwapSemanticsValid = warCouncilProbeWidth == 1
                && warCouncilProbeHeight == 1
                && warCouncilSwappedRgba != null
                && warCouncilSwappedRgba.Length == 4
                && warCouncilSwappedRgba[0] == 11
                && warCouncilSwappedRgba[1] == 37
                && warCouncilSwappedRgba[2] == 201
                && warCouncilSwappedRgba[3] == 255;
            bool warCouncilProtectedMapChannelOrderValid = warCouncilArtFactory.Contains("bool isWarCouncilRuntimeAsset = string.Equals(templateId, \"war_council\"", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("bool isWarCouncilMapAsset = isWarCouncilRuntimeAsset", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("string.Equals(phaseId, \"map\", StringComparison.Ordinal)", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("phaseId.StartsWith(\"map_tile_\", StringComparison.Ordinal)", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("Texture texture = isWarCouncilMapAsset", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("TextureFactory.GetOrBuildFileRedBlueSwapped(textureKey, imagePath)", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("bool isEngineReadyRuntimeAsset = (isWarCouncilRuntimeAsset && !isWarCouncilMapAsset) || isMainMenuLogo", StringComparison.Ordinal)
                && !warCouncilArtFactoryScoped.Contains("TextureFactory.GetOrBuildFileDirect(", StringComparison.Ordinal)
                && warCouncilTextureFactory.Contains("public static TaleWorlds.TwoDimension.Texture GetOrBuildFileRedBlueSwapped", StringComparison.Ordinal)
                && warCouncilTextureFactory.Contains("PngReencode.SwapRedBlueToPngEncoderFormat(File.ReadAllBytes(path))", StringComparison.Ordinal)
                && warCouncilTextureFactory.Contains("string swappedKey = key + \"|red-blue-swapped\"", StringComparison.Ordinal)
                && warCouncilSwapSemanticsValid;
            AddVerificationCheck(checks, "contracts.war_council_protected_map_channel_order", "ui_contracts", warCouncilProtectedMapChannelOrderValid,
                warCouncilProtectedMapChannelOrderValid
                    ? "The protected War Council map and all map tiles keep their source files unchanged while a map-only explicit-RGBA runtime transform swaps red and blue; frames, tokens, raven art, and the logo retain their existing route."
                    : "The protected War Council map can bypass its deterministic map-only runtime channel correction or share that correction with unrelated artwork.",
                new Dictionary<string, object>
                {
                    ["eventArtFactory"] = warCouncilArtFactoryPath,
                    ["textureFactory"] = warCouncilTextureFactoryPath,
                    ["swapSemanticsValid"] = warCouncilSwapSemanticsValid
                });
            bool mainMenuLogoChannelOrderValid = warCouncilArtFactory.Contains("bool isMainMenuLogo = string.Equals(cacheKey, \"main_menu|logo\"", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("bool isEngineReadyRuntimeAsset = (isWarCouncilRuntimeAsset && !isWarCouncilMapAsset) || isMainMenuLogo", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("TextureFactory.GetOrBuildFileBacked(textureKey, imagePath)", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("?? TextureFactory.GetOrBuildFile(textureKey, imagePath)", StringComparison.Ordinal);
            AddVerificationCheck(checks, "contracts.main_menu_logo_channel_order", "ui_contracts", mainMenuLogoChannelOrderValid,
                mainMenuLogoChannelOrderValid
                    ? "The Reign main-menu logo retains its color-preserving file-backed route and explicit-RGBA fallback independently of the War Council map correction."
                    : "The Reign main-menu logo can reach the renderer through an RGB memory path and render with reversed red/blue channels.",
                new Dictionary<string, object> { ["textureFactory"] = warCouncilArtFactoryPath });
            string[] requiredWarCouncilArt = { "reign_war_council_calradia.png", "reign_war_token_infantry.png",
                "reign_war_token_archer.png", "reign_war_token_cavalry.png", "reign_war_token_ship.png",
                "reign_war_token_infantry_black.png", "reign_war_token_archer_black.png",
                "reign_war_token_cavalry_black.png", "reign_war_token_ship_black.png", "reign_war_raven_scroll.png",
                "reign_war_council_outer_frame.png" };
            string[] requiredWarCouncilMapTiles = Enumerable.Range(0, 4)
                .SelectMany(y => Enumerable.Range(0, 4)
                    .Select(x => "reign_war_council_tile_" + x + "_" + y + ".png"))
                .ToArray();
            bool warCouncilMapTilesValid = requiredWarCouncilMapTiles.All(name =>
            {
                string path = Path.Combine(warCouncilArt, name);
                if (!File.Exists(path) || new FileInfo(path).Length < 1024L * 1024L)
                    return false;
                byte[] header = File.ReadAllBytes(path).Take(24).ToArray();
                return header.Length == 24
                    && header[0] == 0x89 && Encoding.ASCII.GetString(header, 1, 3) == "PNG"
                    && ((header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19]) == 4096
                    && ((header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23]) == 4096;
            });
            XmlDocument warCouncilDocument = TryParseVerificationXml(warCouncilXml);
            XmlElement warCouncilMapInputElement = FindVerificationXmlElementById(warCouncilDocument, "WarCouncilMapInput");
            XmlElement warCouncilLordViewportElement = FindVerificationXmlElementById(warCouncilDocument, "WarCouncilLordViewport");
            XmlElement warCouncilLordScrollbarElement = FindVerificationXmlElementById(warCouncilDocument, "WarCouncilLordScrollbar");
            XmlElement warCouncilLordRowElement = warCouncilDocument?.SelectSingleNode(
                "//*[@Id='WarCouncilLordList']/ItemTemplate/ButtonWidget") as XmlElement;
            bool warCouncilMapInputPixelFree = warCouncilMapInputElement != null
                && string.Equals(warCouncilMapInputElement.Name, "ReignWarCouncilMapInputWidget", StringComparison.Ordinal)
                && VerificationXmlAttributeEquals(warCouncilMapInputElement, "Type", "ReignBeta.UI.ReignWarCouncilMapInputWidget")
                && VerificationXmlAttributeEquals(warCouncilMapInputElement, "SuggestedWidth", "820")
                && VerificationXmlAttributeEquals(warCouncilMapInputElement, "SuggestedHeight", "820")
                && VerificationXmlAttributeEquals(warCouncilMapInputElement, "MarginLeft", "72")
                && VerificationXmlAttributeEquals(warCouncilMapInputElement, "MarginTop", "67")
                && VerificationXmlAttributeEquals(warCouncilMapInputElement, "HideOnDrag", "false")
                && !warCouncilMapInputElement.HasAttribute("Brush")
                && !warCouncilMapInputElement.HasAttribute("Sprite")
                && !warCouncilMapInputElement.HasAttribute("Color")
                && !warCouncilMapInputElement.HasAttribute("AlphaFactor")
                && (warCouncilMapInputElement.SelectNodes("./*")?.Count ?? 0) == 0;
            bool warCouncilWholeRowScrollContract = warCouncilLordViewportElement != null
                && VerificationXmlAttributeEquals(warCouncilLordViewportElement, "Type", "ReignBeta.UI.ReignWarCouncilLordScrollPanel")
                && VerificationXmlAttributeEquals(warCouncilLordViewportElement, "SuggestedHeight", "640")
                && VerificationXmlAttributeEquals(warCouncilLordViewportElement, "SelectedIndex", "@SelectedLordIndex")
                && VerificationXmlAttributeEquals(warCouncilLordViewportElement, "ItemCount", "@LordCount")
                && VerificationXmlAttributeEquals(warCouncilLordScrollbarElement, "SuggestedHeight", "640")
                && VerificationXmlAttributeEquals(warCouncilLordRowElement, "SuggestedHeight", "147")
                && VerificationXmlAttributeEquals(warCouncilLordRowElement, "MarginBottom", "13")
                && VerificationXmlAttributeEquals(warCouncilLordRowElement, "ClipContents", "true")
                && warCouncilMapWidget.Contains("private const int VisibleLordRows = 4", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("maximum / ScrollableRowCount", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("ResolveLordRowTarget", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("SnapToLordRow", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("ResolveSelectedRowTarget", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("Input.IsKeyDown(InputKey.LeftMouseButton)", StringComparison.Ordinal)
                && !warCouncilMapWidgetScoped.Contains("LordRowHeight = 170f", StringComparison.Ordinal)
                && !warCouncilMapWidgetScoped.Contains("ViewportCenterOffset = 263f", StringComparison.Ordinal);
            AddVerificationCheck(checks, "contracts.war_council_whole_row_scroll", "ui_contracts",
                warCouncilWholeRowScrollContract,
                warCouncilWholeRowScrollContract
                    ? "The Lords & Parties viewport exposes exactly four complete 160-pixel cards and converts the normalized scrollbar range into one whole-card step for wheel, released scrollbar, and selected-row movement."
                    : "The Lords & Parties roster can settle between complete 160-pixel card boundaries.",
                new Dictionary<string, object>
                {
                    ["viewportHeight"] = warCouncilLordViewportElement?.GetAttribute("SuggestedHeight") ?? "",
                    ["scrollbarHeight"] = warCouncilLordScrollbarElement?.GetAttribute("SuggestedHeight") ?? "",
                    ["rowHeight"] = warCouncilLordRowElement?.GetAttribute("SuggestedHeight") ?? "",
                    ["rowMarginBottom"] = warCouncilLordRowElement?.GetAttribute("MarginBottom") ?? ""
                });
            bool warCouncilContract = warCouncilXml.Contains("ReignWarCouncilMapWidget", StringComparison.Ordinal)
                && warCouncilXml.Contains("SuggestedWidth=\"1920\" SuggestedHeight=\"1080\"", StringComparison.Ordinal)
                && !warCouncilXml.Contains("Id=\"WarCouncilScrollFrame\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"WarCouncilOuterFrame\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"WarCouncilMapViewport\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"WarCouncilMapInput\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Type=\"ReignBeta.UI.ReignWarCouncilMapInputWidget\"", StringComparison.Ordinal)
                && warCouncilMapInputPixelFree
                && warCouncilXml.Contains("Id=\"WarCouncilStrengthScrollbar\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"WarCouncilReportScrollbar\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"WarCouncilLordScrollbar\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"WarCouncilStrengthViewport\" Type=\"ReignBeta.UI.ReignWarCouncilWheelScrollPanel\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"WarCouncilReportViewport\" Type=\"ReignBeta.UI.ReignWarCouncilWheelScrollPanel\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"WarCouncilLordViewport\" Type=\"ReignBeta.UI.ReignWarCouncilLordScrollPanel\"", StringComparison.Ordinal)
                && warCouncilWholeRowScrollContract
                && warCouncilXml.Contains("MouseScrollAxis=\"Vertical\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("SuggestedWidth=\"@MapWidth\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("PositionXOffset=\"@MapOffsetX\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("DataSource=\"{Lords}\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("DataSource=\"{Kingdoms}\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("DataSource=\"{Reports}\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("ExecuteOpenMessenger", StringComparison.Ordinal)
                && warCouncilXml.Contains("Sprite=\"reign_war_council_lord_card_overlay\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Sprite=\"reign_war_raven_card_icon\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"ReignWarCouncilLordPortrait\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("SuggestedWidth=\"96\" SuggestedHeight=\"120\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Top\" PositionYOffset=\"3\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("Id=\"ReignWarCouncilAssignedPortrait\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("SuggestedWidth=\"156\" SuggestedHeight=\"195\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Top\" PositionYOffset=\"0\"", StringComparison.Ordinal)
                && !warCouncilXml.Contains("MOBILIZE &amp; RECRUIT", StringComparison.Ordinal)
                && !warCouncilXml.Contains("Command.Click=\"ExecuteMobilize\"", StringComparison.Ordinal)
                && warCouncilXml.Contains("@MessengerInputText", StringComparison.Ordinal)
                && !warCouncilXml.Contains("@ScrollFrameImageId", StringComparison.Ordinal)
                && warCouncilXml.Contains("@OuterFrameImageId", StringComparison.Ordinal)
                && warCouncilXml.Contains("@CouncilorPortraitId", StringComparison.Ordinal)
                && warCouncilXml.Contains("@CouncilorSkillText", StringComparison.Ordinal)
                && !warCouncilXml.Contains("ExecuteRemoveOrder", StringComparison.Ordinal)
                && !warCouncilXml.Contains("ExecuteToggleOrderMenu", StringComparison.Ordinal)
                && warCouncilVm.Contains("party?.ActualClan == Clan.PlayerClan", StringComparison.Ordinal)
                && warCouncilVm.Contains("party?.ActualClan?.Kingdom == playerKingdom", StringComparison.Ordinal)
                && warCouncilVm.Contains("x.IsMainParty || IsPlayerRealmParty", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("x.IsActive && !x.IsMainParty", StringComparison.Ordinal)
                && warCouncilVm.Contains("LordPartyComponent.CreateLordParty", StringComparison.Ordinal)
                && warCouncilVm.Contains("hero?.Clan?.Kingdom == playerKingdom", StringComparison.Ordinal)
                && warCouncilVm.Contains("IsPlayerRealmParty(x, playerKingdom)", StringComparison.Ordinal)
                && warCouncilVm.Contains("IsCurrentlyAtSea", StringComparison.Ordinal)
                && warCouncilVm.Contains("IsForeign = !isPlayerRealm", StringComparison.Ordinal)
                && warCouncilVm.Contains("SendProductionLetterAsync", StringComparison.Ordinal)
                && warCouncilVm.Contains("bool sameRoster", StringComparison.Ordinal)
                && warCouncilVm.Contains("_portraitRevision", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("ScrollFrameImageId", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("settlement_town", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("settlement_castle", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("settlement_village", StringComparison.Ordinal)
                && !warCouncilArtFactoryScoped.Contains("reign_war_council_scroll_frame.png", StringComparison.Ordinal)
                && !warCouncilArtFactoryScoped.Contains("reign_war_settlement_", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("reign_war_council_tile_", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains(".png", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("GetOrBuildFileRedBlueSwapped", StringComparison.Ordinal)
                && warCouncilProtectedMapChannelOrderValid
                && warCouncilTextureFactory.Contains("GetOrBuildFileRedBlueSwapped", StringComparison.Ordinal)
                && warCouncilTextureFactory.Contains("normalizeForEngine ? NormalizeForEngine(sourceBytes) : sourceBytes", StringComparison.Ordinal)
                && warCouncilVm.Contains("if (isInMainParty) MobileParty.MainParty.MemberRoster", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("hero.Clan.WarPartyComponents.Count >= hero.Clan.WarPartyLimit", StringComparison.Ordinal)
                && warCouncilXml.Contains("ImageIdentifierWidget", StringComparison.Ordinal)
                && !warCouncilXml.Contains("PortraitCacheKey=\"@PortraitCacheKey\"", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationFirstMobilizableHeroId", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationPlayerRealmPartyCount", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationDetectedForeignPartyCount", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationMessengerVisible", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationHostilePartyCount", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationNavalPartyCount", StringComparison.Ordinal)
                && warCouncilManager.Contains("PauseCampaign()", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationTimePaused", StringComparison.Ordinal)
                && warCouncilManager.Contains("IsMouseWheelAllowed = true", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationScrollFrameImageAvailable", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationOuterFrameImageAvailable", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationSettlementImagesAvailable", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationFixedOverview", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationMapPanningEnabled", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationHighDefinitionMapTileCount", StringComparison.Ordinal)
                && warCouncilManager.Contains("case \"pan-map\"", StringComparison.Ordinal)
                && warCouncilManager.Contains("AutomationPortraitRevision", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("public class ReignWarCouncilWheelScrollPanel : ScrollablePanel", StringComparison.Ordinal)
                 && warCouncilMapWidget.Contains("bool leftPressedThisFrame = leftDown && !_leftWasDown", StringComparison.Ordinal)
                 && warCouncilMapWidget.Contains("if (!leftPressedThisFrame || !AutomationLastPointerInside) return;", StringComparison.Ordinal)
                 && warCouncilMapWidget.Contains("CompleteTracking(vm, screen.X, screen.Y);", StringComparison.Ordinal)
                 && !warCouncilMapWidgetScoped.Contains("Input.DeltaMouseScroll * WheelStep", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("public sealed class ReignWarCouncilMapInputWidget : ButtonWidget", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("Context.CustomInverseScale", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("AutomationHeldFrameCount", StringComparison.Ordinal)
                && warCouncilLiveHost.Contains("warCouncilMapInputPressCount", StringComparison.Ordinal)
                && warCouncilLiveHost.Contains("warCouncilMapInputLogicalWidth", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("local.X - vm.MapOffsetX", StringComparison.Ordinal)
                && !warCouncilMapWidgetScoped.Contains("foreach (ReignWarCouncilSettlementMarker settlement", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("HighDefinitionTileGridSize = 4", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("EventImageId = vm.MapImageId", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("EnsureVisibleHighDefinitionTile(vm)", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("if (TryBuildHighDefinitionTile(centerX, centerY, tileWidth, tileHeight)) return;", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("if (TryBuildHighDefinitionTile(x, y, tileWidth, tileHeight)) return;", StringComparison.Ordinal)
                && !warCouncilMapWidgetScoped.Contains("for (int y = 0; y < HighDefinitionTileGridSize; y++)", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("const float tokenSize = 108f", StringComparison.Ordinal)
                && warCouncilMapWidget.Contains("map_tile_\" + y + \"_\" + x", StringComparison.Ordinal)
                && !warCouncilMapWidgetScoped.Contains("Text = settlement.Name", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("ApplyDrop(", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("ExecuteRemoveOrder", StringComparison.Ordinal)
                && !warCouncilVmScoped.Contains("ExecuteToggleOrderMenu", StringComparison.Ordinal)
                && warCouncilBehavior.Contains("IntelligenceSweepIntervalDays", StringComparison.Ordinal)
                && warCouncilBehavior.Contains("DefaultSkills.Tactics", StringComparison.Ordinal)
                && warCouncilBehavior.Contains("_reign_warCouncilIntelligence", StringComparison.Ordinal)
                && requiredWarCouncilArt.All(name => File.Exists(Path.Combine(warCouncilArt, name)))
                && warCouncilMapTilesValid
                && Directory.GetFiles(warCouncilArt, "reign_war_council_tile_*.dds").Length == 0;
            AddVerificationCheck(checks, "contracts.war_council_command_map", "ui_contracts", warCouncilContract,
                warCouncilContract
                    ? "The full-screen War Council uses a 44x fixed close scale backed by a lightweight immediate overview and exactly sixteen lossless 4,096-pixel PNG runtime tiles with a deterministic map-only red/blue display correction. Only the visible high-definition tile is promoted first and seam neighbors are added at most one per frame, preventing the full authored map from blocking initial UI construction. Panning remains bounded inside a stationary Reign frame and protected source files remain unchanged. The exact official land-gated river water footprints are carved into the same unified geographic contour as seas and lakes, and the player's main party is always represented among live pieces. Scroll edges, wear, clutter, editor-height-derived mountain ranges, exact flora-derived conifer placement, exact editor-derived geography, and all 440 named settlement drawings remain baked into one continuous raster and reveal their margins only at map limits. Runtime marker children contain only consistent 108-pixel live party miniatures and Roman numerals, portrait view-model identity remains stable, and campaign time pauses before UI construction. Map drag capture begins only on a left-button edge inside the pixel-free hit surface, every release completes through one shared path, and platform wheel deltas are normalized to one bounded step. The screen retains intelligence, raven correspondence, reports, and strength reference while the unused roster mobilization button remains absent."
                    : "The War Council launch contract is incomplete.",
                new Dictionary<string, object> { ["prefab"] = warCouncilPrefab, ["artRoot"] = warCouncilArt,
                    ["requiredArt"] = requiredWarCouncilArt, ["requiredMapTiles"] = requiredWarCouncilMapTiles,
                    ["mapInputPixelFree"] = warCouncilMapInputPixelFree });

            string castleChatPrefab = Path.Combine(guiRoot, "Prefabs", "ReignCastleChatScreen.xml");
            string castleChatXml = File.Exists(castleChatPrefab) ? File.ReadAllText(castleChatPrefab) : "";
            string castleChatVmPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignPartyChatScreenVM.cs");
            string castleChatVmSource = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            XmlDocument castleChatDocument = TryParseVerificationXml(castleChatXml);
            XmlElement castleArtViewportElement = FindVerificationXmlElementById(castleChatDocument, "CastleArtViewport");
            XmlElement castleChatShellElement = FindVerificationXmlElementById(castleChatDocument, "CastleChatShell");
            XmlElement castleTranscriptElement = castleChatDocument?.SelectSingleNode("//ReignAutoScrollPanel[@ChatScrollVersion='@ChatScrollVersion']") as XmlElement;
            int castleArtTop = VerificationXmlIntAttribute(castleArtViewportElement, "MarginTop", -1);
            int castleArtHeight = VerificationXmlIntAttribute(castleArtViewportElement, "SuggestedHeight", -1);
            int castleTranscriptTop = VerificationXmlIntAttribute(castleTranscriptElement, "MarginTop", -1);
            int castleArtBottom = castleArtTop >= 0 && castleArtHeight >= 0 ? castleArtTop + castleArtHeight : -1;
            bool castleArtViewportValid = castleArtViewportElement != null
                && VerificationXmlAttributeEquals(castleArtViewportElement, "SuggestedWidth", "790")
                && VerificationXmlAttributeEquals(castleArtViewportElement, "SuggestedHeight", "420")
                && VerificationXmlAttributeEquals(castleArtViewportElement, "MarginLeft", "583")
                && VerificationXmlAttributeEquals(castleArtViewportElement, "MarginTop", "120")
                && VerificationXmlAttributeEquals(castleArtViewportElement, "ClipContents", "true");
            bool castleModernShellValid = castleChatShellElement != null
                && VerificationXmlAttributeEquals(castleChatShellElement, "Sprite", "reign_castle_chat_modern_shell")
                && !castleChatXml.Contains("Sprite=\"reign_castle_chat_scene_overlay\"", StringComparison.Ordinal)
                && !castleChatXml.Contains("Id=\"CastleTranscriptFrame\"", StringComparison.Ordinal);
            bool castleTranscriptGeometryValid = castleTranscriptElement != null
                && VerificationXmlAttributeEquals(castleTranscriptElement, "Type", "ReignBeta.UI.Widgets.ReignAutoScrollPanel")
                && VerificationXmlAttributeEquals(castleTranscriptElement, "SuggestedWidth", "1114")
                && VerificationXmlAttributeEquals(castleTranscriptElement, "SuggestedHeight", "190")
                && VerificationXmlAttributeEquals(castleTranscriptElement, "MarginLeft", "468")
                && VerificationXmlAttributeEquals(castleTranscriptElement, "MarginTop", "565")
                && castleArtBottom >= 0
                && castleTranscriptTop >= castleArtBottom;
            List<string> castleChatLayoutFailures = new List<string>();
            if (!castleArtViewportValid) castleChatLayoutFailures.Add("approved_art_aperture");
            if (!castleModernShellValid) castleChatLayoutFailures.Add("modern_shell_layering");
            if (!castleTranscriptGeometryValid) castleChatLayoutFailures.Add("transcript_geometry_and_non_overlap");
            bool castleTranscriptBehaviorValid = castleChatXml.Contains("ChatScrollVersion=\"@ChatScrollVersion\"")
                && castleChatXml.Contains("Id=\"CastleChatScrollbar\"")
                && castleChatXml.Contains("Text=\"@Speaker\"")
                && castleChatDocument.SelectSingleNode("//RichTextWidget[@Text='@RichText'][@Brush='Reign.Chat.ActionText.17'][@Brush.Font='ReignSerifDynamic']") != null
                && !castleChatXml.Contains("Text=\"@Speaker: @Text\"")
                && castleChatXml.Contains("HeightSizePolicy=\"CoverChildren\" MinHeight=\"36\" MarginBottom=\"8\"")
                && castleChatXml.Contains("Id=\"CastleChatInput\"")
                && castleChatXml.Contains("MaxLength=\"2147483647\"");
            if (!castleTranscriptBehaviorValid) castleChatLayoutFailures.Add("transcript_scroll_bindings_and_unbounded_input");
            bool castleChatLayoutValid = castleArtViewportValid
                && castleModernShellValid
                && castleTranscriptGeometryValid
                && castleTranscriptBehaviorValid;
            bool castleChatProgressValid = castleChatVmSource.Contains("CastleOpeningProgressText")
                // The 1-based position is captured once per speaker and shown inside the game-thread capture.
                && castleChatVmSource.Contains("int speakerPosition = speakerIndex + 1;")
                && castleChatVmSource.Contains("CastleOpeningProgressText(snapshot.Name, speakerPosition, orderedSpeakers.Count)")
                && castleChatVmSource.Contains("Reviewing the opening conversation...")
                && castleChatVmSource.Contains("AddChatLine(speakerName, clean, \"npc\")");
                AddVerificationCheck(checks, "contracts.castle_chat_layout_and_transcript", "ui_contracts",
                castleChatLayoutValid && castleChatProgressValid,
                castleChatLayoutValid && castleChatProgressValid
                    ? "Castle Chat uses the approved 790x420 clipped aperture beneath the modern shell, keeps its separately bound transcript non-overlapping and auto-scrolling, reports ordered opening progress, and does not inherit Gauntlet's 512-character input cap."
                    : "Castle Chat can overlap its transcript, hide bound dialogue, lose auto-scroll, conceal sequential opening progress, or retain Gauntlet's default 512-character input cap.",
                new Dictionary<string, object>
                {
                    ["prefab"] = castleChatPrefab,
                    ["viewModel"] = castleChatVmPath,
                    ["artBottom"] = castleArtBottom,
                    ["transcriptTop"] = castleTranscriptTop,
                    ["layoutFailures"] = castleChatLayoutFailures,
                    ["openingProgressValid"] = castleChatProgressValid
                });

            var chatComposerBindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ReignCastleChatScreen.xml"] = "@InputText",
                ["ReignCorrespondenceScreen.xml"] = "@InputText",
                ["ReignCourtPetitionScreen.xml"] = "@InputText",
                ["ReignGovernmentScreen.xml"] = "@ComposerText",
                ["ReignIndividualChatScreen.xml"] = "@InputText",
                ["ReignPartyChatScreen.xml"] = "@InputText",
                ["ReignRoyalCouncilScreen.xml"] = "@InputText",
                ["ReignSocialEventScreen.xml"] = "@InputText",
                ["ReignTavernHouseScreen.xml"] = "@InputText",
                ["ReignWarCouncilScreen.xml"] = "@MessengerInputText"
            };
            var boundedChatComposers = new List<string>();
            foreach (KeyValuePair<string, string> composer in chatComposerBindings)
            {
                string prefabPath = Path.Combine(guiRoot, "Prefabs", composer.Key);
                XmlDocument document = TryParseVerificationXml(File.Exists(prefabPath) ? File.ReadAllText(prefabPath) : "");
                XmlElement input = document?.SelectSingleNode("//*[(self::EditableTextWidget or self::ReignActionEditableTextWidget) and @Text='" + composer.Value + "']") as XmlElement;
                if (input == null || !VerificationXmlAttributeEquals(input, "MaxLength", "2147483647"))
                    boundedChatComposers.Add(composer.Key);
            }
            string courtLifeInputPath = VerificationSourceLocator.ResolveUnique(serverRoot, "CourtLifeDialogue.cs", "src");
            string royalCouncilInputPath = VerificationSourceLocator.ResolveUnique(serverRoot, "RoyalCouncil.cs", "src");
            string rulerDocketInputPath = VerificationSourceLocator.ResolveUnique(serverRoot, "RulerDocketDialogue.cs", "src");
            string correspondenceInputPath = VerificationSourceLocator.ResolveUnique(serverRoot, "Relationships.cs", "src", "Modules", "Relationships");
            string governmentVmInput = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignGovernmentScreenVM");
            string governmentHearingInput = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignGovernmentCampaignBehavior");
            string courtLifeInput = File.Exists(courtLifeInputPath) ? File.ReadAllText(courtLifeInputPath) : "";
            string royalCouncilInput = File.Exists(royalCouncilInputPath) ? File.ReadAllText(royalCouncilInputPath) : "";
            string rulerDocketInput = File.Exists(rulerDocketInputPath) ? File.ReadAllText(rulerDocketInputPath) : "";
            string correspondenceInput = File.Exists(correspondenceInputPath) ? File.ReadAllText(correspondenceInputPath) : "";
            bool fullChatInputPreserved = !governmentVmInput.Contains("message.Length > 1200", StringComparison.Ordinal)
                && !governmentHearingInput.Contains("playerText.Length > 4000", StringComparison.Ordinal)
                && !governmentHearingInput.Contains("boundedMessage.Length > 2000", StringComparison.Ordinal)
                && !courtLifeInput.Contains("LimitText(ReadString(payload, \"playerText\", \"\"), 2000)", StringComparison.Ordinal)
                && !royalCouncilInput.Contains("LimitText(ReadString(payload, \"playerText\", \"\"), 1200)", StringComparison.Ordinal)
                && !rulerDocketInput.Contains("LimitText(ReadString(payload, \"playerText\", \"\"), 800)", StringComparison.Ordinal)
                && !correspondenceInput.Contains("if (body.Length > 4000) body = body.Substring(0, 4000);", StringComparison.Ordinal);
            bool unboundedChatInputContract = boundedChatComposers.Count == 0 && fullChatInputPreserved;
            AddVerificationCheck(checks, "contracts.chat_composers_preserve_full_input", "ui_contracts",
                unboundedChatInputContract,
                unboundedChatInputContract
                    ? "Every player-facing Reign chat composer bypasses Gauntlet's default text cap, and specialized conversation routes preserve the complete submitted text."
                    : "A player-facing chat composer or specialized conversation route still caps or truncates submitted text.",
                new Dictionary<string, object>
                {
                    ["checkedPrefabs"] = chatComposerBindings.Keys.ToArray(),
                    ["boundedPrefabs"] = boundedChatComposers,
                    ["fullInputRouting"] = fullChatInputPreserved
                });

            string uiCatalogPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "calibration", "ui-catalog.json");
            string uiCatalogText = File.Exists(uiCatalogPath) ? File.ReadAllText(uiCatalogPath) : "";
            string previewIndexPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "index.html");
            string previewIndexText = File.Exists(previewIndexPath) ? File.ReadAllText(previewIndexPath) : "";
            string previewSamplePath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "js", "sample-data.js");
            string previewSampleText = File.Exists(previewSamplePath) ? File.ReadAllText(previewSamplePath) : "";
            string previewRendererPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "js", "renderer.js");
            string previewRendererText = File.Exists(previewRendererPath) ? File.ReadAllText(previewRendererPath) : "";
            string previewAppPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "js", "app.js");
            string previewAppText = File.Exists(previewAppPath) ? File.ReadAllText(previewAppPath) : "";
            string previewEditorPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "js", "calibration-editor.js");
            string previewEditorText = File.Exists(previewEditorPath) ? File.ReadAllText(previewEditorPath) : "";
            string previewCodexPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "js", "codex-chat.js");
            string previewCodexText = File.Exists(previewCodexPath) ? File.ReadAllText(previewCodexPath) : "";
            string previewNativeAugmentationPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "js", "native-augmentations.js");
            string previewNativeAugmentationText = File.Exists(previewNativeAugmentationPath) ? File.ReadAllText(previewNativeAugmentationPath) : "";
            string previewXmlSourcePath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "js", "xml-source.js");
            string previewXmlSourceText = File.Exists(previewXmlSourcePath) ? File.ReadAllText(previewXmlSourcePath) : "";
            string previewServerPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "serve-preview.ps1");
            string previewServerText = File.Exists(previewServerPath) ? File.ReadAllText(previewServerPath) : "";
            string previewAuditPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "audit-preview-contract.mjs");
            string previewAuditText = File.Exists(previewAuditPath) ? File.ReadAllText(previewAuditPath) : "";
            string previewRenderedAuditPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "audit-rendered-preview.mjs");
            string previewRenderedAuditText = File.Exists(previewRenderedAuditPath) ? File.ReadAllText(previewRenderedAuditPath) : "";
            string previewCodexE2eAuditPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "audit-codex-chat-e2e.mjs");
            string previewCodexE2eAuditText = File.Exists(previewCodexE2eAuditPath) ? File.ReadAllText(previewCodexE2eAuditPath) : "";
            string previewNativeParityAuditPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "audit-native-parity.mjs");
            string previewNativeParityAuditText = File.Exists(previewNativeParityAuditPath) ? File.ReadAllText(previewNativeParityAuditPath) : "";
            string previewCalibrationWorkflowPath = Path.Combine(clientRoot, "tools", "GauntletXmlPreviewer", "calibration_workflow.py");
            string previewCalibrationWorkflowText = File.Exists(previewCalibrationWorkflowPath) ? File.ReadAllText(previewCalibrationWorkflowPath) : "";
            string uiCalibrationServicePath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignUiCalibrationService.cs");
            string uiCalibrationServiceText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string uiCalibrationServiceTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignUiCalibrationService");
            string[] reignPrefabNames = Directory.Exists(Path.Combine(guiRoot, "Prefabs"))
                ? Directory.GetFiles(Path.Combine(guiRoot, "Prefabs"), "*.xml").Select(Path.GetFileName).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray()
                : new string[0];
            HashSet<string> catalogPrefabNames = new HashSet<string>(
                Regex.Matches(uiCatalogText, "\\\"prefab\\\"\\s*:\\s*\\\"GUI/Prefabs/([^\\\"]+\\.xml)\\\"")
                    .Cast<Match>().Select(match => match.Groups[1].Value), StringComparer.OrdinalIgnoreCase);
            bool previewerContractValid = reignPrefabNames.Length == 27
                && catalogPrefabNames.SetEquals(reignPrefabNames)
                && catalogPrefabNames.Contains("ReignReputationLog.xml")
                && uiCatalogText.Contains("\"targetCount\": 27", StringComparison.Ordinal)
                && uiCatalogText.Contains("\"uniqueRuntimeMovieCount\": 26", StringComparison.Ordinal)
                && uiCatalogText.Contains("\"targetCount\": 7", StringComparison.Ordinal)
                && uiCatalogText.Contains("\"patchApplicationCount\": 10", StringComparison.Ordinal)
                && uiCatalogText.Contains("src/Modules/Characters/UI/ReignPersonalStoryQuestsMixin.cs", StringComparison.Ordinal)
                && previewAuditText.Contains("getPreviewFixtureInventory", StringComparison.Ordinal)
                && previewAuditText.Contains("discoverRuntimeMovies", StringComparison.Ordinal)
                && previewAuditText.Contains("auditRuntimeContract", StringComparison.Ordinal)
                && previewAuditText.Contains("intentionalEmptyScopes", StringComparison.Ordinal)
                && previewAuditText.Contains("checkedToolContracts", StringComparison.Ordinal)
                && previewAuditText.Contains("auditNativeAugmentationContract", StringComparison.Ordinal)
                && previewRenderedAuditText.Contains("reign-ui-rendered-preview-audit-v1", StringComparison.Ordinal)
                && previewRenderedAuditText.Contains("1920x1080,3440x1440", StringComparison.Ordinal)
                && previewRenderedAuditText.Contains("catalog.interfaces", StringComparison.Ordinal)
                && previewRenderedAuditText.Contains("interfaces.filter((entry) => !entry.supportUi)", StringComparison.Ordinal)
                && previewRenderedAuditText.Contains("Provider-free capture did not disable recursive native-readiness refresh", StringComparison.Ordinal)
                && previewRenderedAuditText.Contains("Ordinary preview did not hydrate every-interface parity readiness", StringComparison.Ordinal)
                && previewCodexE2eAuditText.Contains("reign-ui-codex-chat-e2e-v1", StringComparison.Ordinal)
                && previewCodexE2eAuditText.Contains("Guarded Reign source state changed during the no-op Codex turn", StringComparison.Ordinal)
                && previewNativeParityAuditText.Contains("reign-ui-native-parity-readiness-v1", StringComparison.Ordinal)
                && previewNativeParityAuditText.Contains("reign-ui-native-parity-acceptance-v1", StringComparison.Ordinal)
                && previewNativeParityAuditText.Contains("reign-ui-window-capture-v1", StringComparison.Ordinal)
                && previewNativeParityAuditText.Contains("surfaceType !== \"native-augmentation\"", StringComparison.Ordinal)
                && previewNativeParityAuditText.Contains("catalog.interfaces.filter((entry) => !entry.supportUi)", StringComparison.Ordinal)
                && previewCalibrationWorkflowText.Contains("accept-native-case", StringComparison.Ordinal)
                && previewCalibrationWorkflowText.Contains("nativeAcceptanceRequired=not previewer_only", StringComparison.Ordinal)
                && previewCalibrationWorkflowText.Contains("Previewer-only support assets are not native acceptance surfaces.", StringComparison.Ordinal)
                && previewRendererText.Contains("attribute === \"DataSource\" ? dataSourceContext : context", StringComparison.Ordinal)
                && previewRendererText.Contains("value === \"{..}\"", StringComparison.Ordinal)
                && previewXmlSourceText.Contains("ReignPreviewResolvedValue", StringComparison.Ordinal)
                && previewIndexText.Contains("id=\"nativeDataToggle\"", StringComparison.Ordinal)
                && previewIndexText.Contains("id=\"prefabInstallSummary\"", StringComparison.Ordinal)
                && previewIndexText.Contains("class=\"codex-dock\"", StringComparison.Ordinal)
                && previewIndexText.Contains("id=\"augmentationGrid\"", StringComparison.Ordinal)
                && previewIndexText.Contains("data-interface=\"wilderness-event\"", StringComparison.Ordinal)
                && previewIndexText.Contains("id=\"nativeParityStatus\"", StringComparison.Ordinal)
                && previewAppText.Contains("elements.nativeDataToggle.checked ? currentNativeEvidence?.snapshot : null", StringComparison.Ordinal)
                && previewAppText.Contains("get(\"codex\") === \"off\"", StringComparison.Ordinal)
                && previewAppText.Contains("get(\"interface\")", StringComparison.Ordinal)
                && previewAppText.Contains("fetch(\"api/native-parity-readiness\"", StringComparison.Ordinal)
                && previewAppText.Contains("loadNativeAugmentation(entry)", StringComparison.Ordinal)
                && previewNativeAugmentationText.Contains("composeNativePrefab", StringComparison.Ordinal)
                && previewNativeAugmentationText.Contains("ReignPreviewXPath", StringComparison.Ordinal)
                && previewEditorText.Contains("getMovementTarget(event.altKey)", StringComparison.Ordinal)
                && previewEditorText.Contains("api/calibration/apply-and-install", StringComparison.Ordinal)
                && previewCodexText.Contains("Current preview context (generated by the previewer)", StringComparison.Ordinal)
                && previewCodexText.Contains("pending", StringComparison.OrdinalIgnoreCase)
                && previewServerText.Contains("codex-preview-websocket-proxy.mjs", StringComparison.Ordinal)
                && previewServerText.Contains("/api/prefab-sync-all", StringComparison.Ordinal)
                && previewServerText.Contains("/api/native-parity-readiness", StringComparison.Ordinal)
                && previewServerText.Contains("/api/native-prefab", StringComparison.Ordinal)
                && previewServerText.Contains("Get-ReignNativePrefabConstants", StringComparison.Ordinal)
                && previewServerText.Contains("snapshotMatchesSource", StringComparison.Ordinal)
                && previewServerText.Contains("ProcessName -like 'Bannerlord*'", StringComparison.Ordinal)
                && previewServerText.Contains("sourceApplied = $true", StringComparison.Ordinal)
                && previewServerText.Contains("Test-BannerlordRunning", StringComparison.Ordinal)
                && uiCalibrationServiceText.Contains("_loadedPrefabSha256 = PrefabSha256(movieName)", StringComparison.Ordinal)
                && uiCalibrationServiceText.Contains("snapshot.Add(\"prefabSha256\", _loadedPrefabSha256", StringComparison.Ordinal)
                && uiCalibrationServiceText.Contains("installedPrefabSha256AtCapture", StringComparison.Ordinal)
                && uiCalibrationServiceText.Contains("supportUiInjected = false", StringComparison.Ordinal)
                && !uiCalibrationServiceTextScoped.Contains("layer.LoadMovie(OverlayMovieName", StringComparison.Ordinal);
            AddVerificationCheck(checks, "contracts.gauntlet_xml_previewer_full_inventory_and_edit_bridge", "ui_contracts", previewerContractValid,
                previewerContractValid
                    ? "Every standalone Reign Gauntlet prefab and source-discovered native Bannerlord augmentation is cataloged for fixture/runtime binding and dual-resolution rendered audits; native base XML, patch provenance, and brush-derived constants are explicit, coherent fixture content remains separate from hash-matched captured state, intuitive parent movement is explicit, selected XML context reaches a workspace-only Codex task, and source-to-installed propagation is guarded and observable."
                    : "The Gauntlet XML Previewer standalone or native-augmentation inventory, binding/render audit, patch provenance, coherent fixture isolation, intuitive editing, Codex context bridge, native prefab hash, or guarded source-to-installed path is incomplete.",
                new Dictionary<string, object>
                {
                    ["prefabCount"] = reignPrefabNames.Length,
                    ["catalogPrefabCount"] = catalogPrefabNames.Count,
                    ["catalog"] = uiCatalogPath,
                    ["audit"] = previewAuditPath,
                    ["renderAudit"] = previewRenderedAuditPath,
                    ["codexE2eAudit"] = previewCodexE2eAuditPath,
                    ["nativeParityAudit"] = previewNativeParityAuditPath,
                    ["calibrationWorkflow"] = previewCalibrationWorkflowPath,
                    ["renderer"] = previewRendererPath,
                    ["app"] = previewAppPath,
                    ["editor"] = previewEditorPath,
                    ["codex"] = previewCodexPath,
                    ["nativeAugmentations"] = previewNativeAugmentationPath,
                    ["xmlSource"] = previewXmlSourcePath,
                    ["server"] = previewServerPath,
                    ["calibrationService"] = uiCalibrationServicePath
                });
            string uiCalibrationHostPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignLiveInteractionUiCalibrationHost.cs");
            string uiCalibrationHostText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string uiCalibrationHostTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignLiveInteractionTestHost");
            bool castleChatHarnessValid = uiCatalogText.Contains("\"id\": \"castle-chat\"")
                && uiCatalogText.Contains("\"movie\": \"ReignCastleChatScreen\"")
                && uiCatalogText.Contains("ui-open --target castle-chat")
                && previewIndexText.Contains("ReignCastleChatScreen.xml")
                && previewSampleText.Contains("\"ReignCastleChatScreen.xml\"")
                && previewSampleText.Contains("HasCastleArt: true")
                && uiCalibrationHostText.Contains("case \"castle-chat\":")
                && uiCalibrationHostText.Contains("ImageStatus = \"disabled\"")
                && uiCalibrationHostText.Contains("OccupantHeroIdsCsv = string.Empty")
                && uiCalibrationHostText.Contains("case \"castle-chat\": return \"ReignCastleChatScreen\"");
            AddVerificationCheck(checks, "contracts.castle_chat_visual_live_harness", "ui_contracts", castleChatHarnessValid,
                castleChatHarnessValid
                    ? "Castle Chat is registered with deterministic visual sample data and a provider-free native calibration target."
                    : "Castle Chat remains absent from the shared visual or native UI calibration harness.",
                new Dictionary<string, object>
                {
                    ["catalog"] = uiCatalogPath,
                    ["sampleData"] = previewSamplePath,
                    ["liveHost"] = uiCalibrationHostPath
                });

            string liveTestProgramPath = Path.Combine(root, "ReignServer", "tests", "ReignLiveTest", "Program.cs");
            string liveTestProgramText = File.Exists(liveTestProgramPath)
                ? VerificationSourceLocator.ReadServerSplitSourceText(Path.Combine(root, "ReignServer"), "Program.cs", "ReignLiveTest")
                : "";
            string correspondenceManagerText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string individualManagerText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string socialManagerText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string correspondenceVmText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string individualVmText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string socialVmText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string memoriesManagerText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string memoriesVmPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "MemoriesBookVM.cs");
            string memoriesVmText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string memoriesVmTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "MemoriesBookVM");
            string memoriesPrefabPath = Path.Combine(guiRoot, "Prefabs", "AIPortraitsMemoriesBook.xml");
            string memoriesPrefabText = File.Exists(memoriesPrefabPath) ? File.ReadAllText(memoriesPrefabPath) : "";
            string eventArtFactoryPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignEventArtTextureFactory.cs");
            string eventArtFactoryText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string notableManagerPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignNotableGenerationPopupManager.cs");
            string notableManagerText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string[] nativeUiCalibrationTargets =
            {
                "court", "court-petition", "castle-layout", "castle-chat", "ambassador", "economic-report",
                "government", "family-chambers", "training-yard", "royal-council", "spymaster", "war-council",
                "correspondence", "individual-chat", "party-chat", "social-event",
                "wilderness-event", "diplomacy-announcement", "notable-generation", "memories-book"
            };
            bool nativeUiCalibrationHarnessValid = nativeUiCalibrationTargets.All(target =>
                    uiCatalogText.Contains("\"id\": \"" + target + "\"", StringComparison.Ordinal)
                    && uiCatalogText.Contains("ui-open --target " + target, StringComparison.Ordinal)
                    && uiCalibrationHostText.Contains("case \"" + target + "\":", StringComparison.Ordinal)
                    && liveTestProgramText.Contains(target, StringComparison.Ordinal))
                && uiCatalogText.Contains("\"liveAction\": \"previewer only\"", StringComparison.Ordinal)
                && uiCatalogText.Contains("\"nativeInjection\": false", StringComparison.Ordinal)
                && correspondenceManagerText.Contains("OpenForCalibration", StringComparison.Ordinal)
                && individualManagerText.Contains("OpenForCalibration", StringComparison.Ordinal)
                && socialManagerText.Contains("OpenForCalibration", StringComparison.Ordinal)
                && memoriesManagerText.Contains("OpenForCalibration", StringComparison.Ordinal)
                && correspondenceVmText.Contains("Calibration mode does not send letters.", StringComparison.Ordinal)
                && individualVmText.Contains("Calibration mode does not send dialogue.", StringComparison.Ordinal)
                && socialVmText.Contains("Provider-free UI calibration fixture.", StringComparison.Ordinal)
                && memoriesVmText.Contains("CalibrationCaptions", StringComparison.Ordinal)
                && uiCalibrationHostText.Contains("ui_calibration_diplomacy", StringComparison.Ordinal)
                && uiCalibrationHostText.Contains("ShowCalibrationFixture()", StringComparison.Ordinal);
            AddVerificationCheck(checks, "contracts.all_reign_ui_native_calibration_targets", "ui_contracts", nativeUiCalibrationHarnessValid,
                nativeUiCalibrationHarnessValid
                    ? "All 19 runtime Reign movies across 20 provider-free ui-open targets are covered; the calibration overlay remains previewer-only and is never injected into Bannerlord."
                    : "At least one runtime Reign movie lacks a shared native ui-open target or an isolated provider-free fixture.",
                new Dictionary<string, object>
                {
                    ["targetCount"] = nativeUiCalibrationTargets.Length,
                    ["uniqueRuntimeMovieCount"] = 19,
                    ["catalog"] = uiCatalogPath,
                    ["liveHost"] = uiCalibrationHostPath,
                    ["liveTest"] = liveTestProgramPath
                });

            bool nativeStandaloneFixtureStatesValid =
                memoriesPrefabText.Contains("Id=\"MemoriesBookSceneViewport\"", StringComparison.Ordinal)
                && memoriesPrefabText.Contains("<ReignEventArtWidget Id=\"AIPortraitsMemoryBookScene\"", StringComparison.Ordinal)
                && memoriesPrefabText.Contains("EventImageId=\"@MemoryBookImageId\"", StringComparison.Ordinal)
                && !memoriesPrefabText.Contains("MemoryBookTextureProviderName", StringComparison.Ordinal)
                && !memoriesPrefabText.Contains("MemoryBookAdditionalArgs", StringComparison.Ordinal)
                && memoriesVmText.Contains("BuildMemorySceneImageId(text)", StringComparison.Ordinal)
                && memoriesVmText.Contains("\"feast_empire\", \"toasts_and_table_talk\"", StringComparison.Ordinal)
                && !memoriesVmTextScoped.Contains("CharacterImageTextureProvider", StringComparison.Ordinal)
                && eventArtFactoryText.Contains("MemorySceneTemplateId = \"memory_scene\"", StringComparison.Ordinal)
                && eventArtFactoryText.Contains("TryResolveMemoryScenePath", StringComparison.Ordinal)
                && notableManagerText.Contains("ShowCalibrationFixture()", StringComparison.Ordinal)
                && notableManagerText.Contains("\"PREPARING CALRADIA\"", StringComparison.Ordinal)
                && notableManagerText.Contains("\"Generating the notable characters and relationships needed for this campaign.\"", StringComparison.Ordinal)
                && notableManagerText.Contains("\"Building notable 18 of 42\"", StringComparison.Ordinal)
                && !uiCalibrationHostTextScoped.Contains("\"UI CALIBRATION\"", StringComparison.Ordinal)
                && !uiCalibrationHostTextScoped.Contains("\"calibration-overlay\"", StringComparison.Ordinal)
                && uiCalibrationServiceText.Contains("supportUiInjected = false", StringComparison.Ordinal)
                && !uiCalibrationServiceTextScoped.Contains("layer.LoadMovie(OverlayMovieName", StringComparison.Ordinal)
                && !uiCalibrationServiceTextScoped.Contains("public static bool TrySetExpanded", StringComparison.Ordinal)
                && !uiCalibrationServiceTextScoped.Contains("public static bool TryGetExpanded", StringComparison.Ordinal)
                && !uiCalibrationServiceTextScoped.Contains("public static bool TrySelectWidgetForCapture", StringComparison.Ordinal);
            AddVerificationCheck(checks, "contracts.native_ui_standalone_fixture_states", "ui_contracts", nativeStandaloneFixtureStatesValid,
                nativeStandaloneFixtureStatesValid
                    ? "Memory Book uses scene art without a character-provider fallback, Notable Generation opens its approved progress state, and native snapshots remain headless with no calibration support UI."
                    : "A standalone native UI fixture no longer matches its provider-free scene, approved progress, or headless snapshot contract.",
                new Dictionary<string, object>
                {
                    ["memoriesPrefab"] = memoriesPrefabPath,
                    ["memoriesViewModel"] = memoriesVmPath,
                    ["eventArtFactory"] = eventArtFactoryPath,
                    ["notableManager"] = notableManagerPath,
                    ["liveHost"] = uiCalibrationHostPath,
                    ["calibrationService"] = uiCalibrationServicePath
                });

            string ambassadorPrefab = Path.Combine(guiRoot, "Prefabs", "ReignAmbassadorScreen.xml");
            string ambassadorXml = File.Exists(ambassadorPrefab) ? File.ReadAllText(ambassadorPrefab) : "";
            string ambassadorVmPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignAmbassadorScreenVM.cs");
            string ambassadorVmSource = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            int ambassadorRosterStart = ambassadorXml.IndexOf("Id=\"AmbassadorRail\"", StringComparison.Ordinal);
            string ambassadorRosterXml = ambassadorRosterStart >= 0 ? ambassadorXml.Substring(ambassadorRosterStart) : string.Empty;
            int ambassadorKingdomLabel = ambassadorRosterXml.IndexOf("Text=\"@KingdomName\"", StringComparison.Ordinal);
            int ambassadorNameLabel = ambassadorRosterXml.IndexOf("Text=\"@Name\"", StringComparison.Ordinal);
            bool ambassadorRosterValid = ambassadorRosterXml.Contains("CharacterTableauWidget")
                && ambassadorRosterXml.Contains("DataSource=\"{AmbassadorModel}\"")
                && ambassadorRosterXml.Contains("Command.Click=\"ExecuteSpeak\"")
                && ambassadorRosterXml.Contains("Command.Click=\"ExecuteDismiss\"")
                && ambassadorKingdomLabel >= 0 && ambassadorNameLabel > ambassadorKingdomLabel
                && !ambassadorRosterXml.Contains("Id=\"SpeakAmbassadorButton\"")
                && !ambassadorRosterXml.Contains("Text=\"Speak\"")
                && ambassadorVmSource.Contains("BuildAmbassadorModel", StringComparison.Ordinal)
                && ambassadorVmSource.Contains("OpenCard(_selected)", StringComparison.Ordinal);
            AddVerificationCheck(checks, "contracts.ambassador_clickable_full_body_roster", "ui_contracts", ambassadorRosterValid,
                ambassadorRosterValid
                    ? "Ambassadors render as full-body native tableaus; the envoy card opens official dialogue, kingdom precedes envoy name, and dismissal is per-card."
                    : "The Ambassador roster still has a detached Speak flow or incomplete full-body card hierarchy.",
                new Dictionary<string, object> { ["prefab"] = ambassadorPrefab, ["viewModel"] = ambassadorVmPath });

            string courtPrefab = Path.Combine(guiRoot, "Prefabs", "ReignCourtScreen.xml");
            string courtXml = File.Exists(courtPrefab) ? File.ReadAllText(courtPrefab) : "";
            string economicPrefab = Path.Combine(guiRoot, "Prefabs", "ReignCourtEconomicReportScreen.xml");
            string economicXml = File.Exists(economicPrefab) ? File.ReadAllText(economicPrefab) : "";
            string familyPrefab = Path.Combine(guiRoot, "Prefabs", "ReignFamilyChambersScreen.xml");
            string familyXml = File.Exists(familyPrefab) ? File.ReadAllText(familyPrefab) : "";
            string familyDomainText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string spriteDataPath = Path.Combine(guiRoot, "ReignBetaSpriteData.xml");
            string spriteDataText = File.Exists(spriteDataPath) ? File.ReadAllText(spriteDataPath) : "";
            XmlDocument courtDocument = TryParseVerificationXml(courtXml);
            XmlDocument economicDocument = TryParseVerificationXml(economicXml);
            XmlDocument ambassadorDocument = TryParseVerificationXml(ambassadorXml);
            XmlDocument familyDocument = TryParseVerificationXml(familyXml);
            XmlElement courtModernShellElement = courtDocument?.SelectSingleNode("//*[@Sprite='reign_court_modern_shell']") as XmlElement;
            XmlElement courtRoyalCouncilCommandElement = courtDocument?.SelectSingleNode("//*[@Command.Click='ExecuteOpenRoyalCouncil']") as XmlElement;
            XmlElement economicCanvasElement = FindVerificationXmlElementById(economicDocument, "EconomicReportCanvas");
            XmlElement economicViewportElement = FindVerificationXmlElementById(economicDocument, "SettlementReportViewport");
            XmlElement economicSettlementListElement = FindVerificationXmlElementById(economicDocument, "SettlementReportList");
            XmlElement economicSettlementColumnElement = economicSettlementListElement?.SelectSingleNode("./ItemTemplate/Widget") as XmlElement;
            XmlElement economicScrollbarElement = FindVerificationXmlElementById(economicDocument, "SettlementReportScrollbar");
            XmlElement economicSubmitElement = FindVerificationXmlElementById(economicDocument, "SealSubmitButton");
            XmlElement economicAdvisorCardElement = FindVerificationXmlElementById(economicDocument, "EconomicAdvisorCard");
            XmlElement economicAdvisorButtonElement = economicAdvisorCardElement?.SelectSingleNode("./Children/ButtonWidget") as XmlElement;
            XmlElement economicAdvisorButtonChildrenElement = economicAdvisorButtonElement?.SelectSingleNode("./Children") as XmlElement;
            XmlElement economicAdvisorPortraitClipElement = economicAdvisorButtonElement?.SelectSingleNode("./Children/Widget[1]") as XmlElement;
            XmlElement economicAdvisorPortraitElement = economicAdvisorPortraitClipElement?.SelectSingleNode("./Children/ReignPortraitWidget") as XmlElement;
            XmlElement economicAdvisorFrameElement = economicAdvisorButtonElement?.SelectSingleNode("./Children/ImageWidget[@Sprite='reign_economic_advisor_portrait_mask']") as XmlElement;
            XmlElement ambassadorCanvasElement = FindVerificationXmlElementById(ambassadorDocument, "AmbassadorCanvas");
            XmlElement ambassadorAdvisorElement = ambassadorDocument?.SelectSingleNode("//*[@DataSource='{ForeignAdvisor}']") as XmlElement;
            XmlElement ambassadorRailElement = FindVerificationXmlElementById(ambassadorDocument, "AmbassadorRail");
            XmlElement ambassadorRailViewportElement = FindVerificationXmlElementById(ambassadorDocument, "AmbassadorRailViewport");
            XmlElement familyShellElement = FindVerificationXmlElementById(familyDocument, "FamilyChambersShell");
            bool courtModernLayoutValid = courtModernShellElement != null
                && courtRoyalCouncilCommandElement != null
                && VerificationXmlAttributeEquals(courtRoyalCouncilCommandElement, "SuggestedWidth", "290")
                && VerificationXmlAttributeEquals(courtRoyalCouncilCommandElement, "SuggestedHeight", "88")
                && VerificationXmlAttributeEquals(courtRoyalCouncilCommandElement, "MarginLeft", "1168")
                && VerificationXmlAttributeEquals(courtRoyalCouncilCommandElement, "MarginTop", "628");
            bool economicModernLayoutValid = economicCanvasElement != null
                && VerificationXmlAttributeEquals(economicCanvasElement, "Sprite", "reign_economic_report_modern_shell")
                && economicViewportElement != null
                && VerificationXmlAttributeEquals(economicViewportElement, "SuggestedWidth", "672")
                && VerificationXmlAttributeEquals(economicViewportElement, "SuggestedHeight", "615")
                && VerificationXmlAttributeEquals(economicViewportElement, "MarginLeft", "49")
                && VerificationXmlAttributeEquals(economicViewportElement, "MarginTop", "155")
                && economicSettlementColumnElement != null
                && VerificationXmlAttributeEquals(economicSettlementColumnElement, "SuggestedWidth", "224")
                && economicScrollbarElement != null
                && VerificationXmlAttributeEquals(economicScrollbarElement, "SuggestedWidth", "672")
                && VerificationXmlAttributeEquals(economicScrollbarElement, "SuggestedHeight", "8")
                && VerificationXmlAttributeEquals(economicScrollbarElement, "MarginLeft", "49")
                && VerificationXmlAttributeEquals(economicScrollbarElement, "MarginTop", "774")
                && economicSubmitElement != null
                && VerificationXmlAttributeEquals(economicSubmitElement, "SuggestedWidth", "162")
                && VerificationXmlAttributeEquals(economicSubmitElement, "SuggestedHeight", "42")
                && VerificationXmlAttributeEquals(economicSubmitElement, "MarginLeft", "774")
                && VerificationXmlAttributeEquals(economicSubmitElement, "MarginTop", "710")
                && economicAdvisorCardElement != null
                && VerificationXmlAttributeEquals(economicAdvisorCardElement, "DataSource", "{EconomicAdvisor}")
                && VerificationXmlAttributeEquals(economicAdvisorCardElement, "SuggestedWidth", "297")
                && VerificationXmlAttributeEquals(economicAdvisorCardElement, "SuggestedHeight", "320")
                && VerificationXmlAttributeEquals(economicAdvisorCardElement, "MarginLeft", "1331")
                && VerificationXmlAttributeEquals(economicAdvisorCardElement, "MarginTop", "468")
                && VerificationXmlAttributeEquals(economicAdvisorButtonElement, "Command.Click", "ExecuteOpen")
                && economicAdvisorPortraitClipElement != null
                && VerificationXmlAttributeEquals(economicAdvisorPortraitClipElement, "SuggestedWidth", "176")
                && VerificationXmlAttributeEquals(economicAdvisorPortraitClipElement, "SuggestedHeight", "219")
                && VerificationXmlAttributeEquals(economicAdvisorPortraitClipElement, "MarginLeft", "61")
                && VerificationXmlAttributeEquals(economicAdvisorPortraitClipElement, "MarginTop", "38")
                && !economicAdvisorPortraitClipElement.HasAttribute("Sprite")
                && !economicAdvisorPortraitClipElement.HasAttribute("Color")
                && economicAdvisorPortraitElement != null
                && VerificationXmlAttributeEquals(economicAdvisorPortraitElement, "TargetAspect", "0.8037")
                && economicAdvisorFrameElement != null
                && VerificationXmlAttributeEquals(economicAdvisorFrameElement, "DoNotAcceptEvents", "true")
                && VerificationXmlChildElementIndex(economicAdvisorButtonChildrenElement, economicAdvisorFrameElement)
                    > VerificationXmlChildElementIndex(economicAdvisorButtonChildrenElement, economicAdvisorPortraitClipElement);
            bool ambassadorModernLayoutValid = ambassadorCanvasElement != null
                && VerificationXmlAttributeEquals(ambassadorCanvasElement, "Sprite", "reign_ambassador_modern_shell")
                && ambassadorAdvisorElement != null
                && VerificationXmlAttributeEquals(ambassadorAdvisorElement, "SuggestedWidth", "294")
                && VerificationXmlAttributeEquals(ambassadorAdvisorElement, "SuggestedHeight", "620")
                && VerificationXmlAttributeEquals(ambassadorAdvisorElement, "MarginLeft", "195")
                && ambassadorRailViewportElement != null
                && VerificationXmlAttributeEquals(ambassadorRailViewportElement, "SuggestedWidth", "981")
                && VerificationXmlAttributeEquals(ambassadorRailViewportElement, "SuggestedHeight", "638")
                && VerificationXmlAttributeEquals(ambassadorRailViewportElement, "MarginLeft", "520")
                && string.Equals(ambassadorRailViewportElement.Name, "ReignAmbassadorSnapScrollPanel", StringComparison.Ordinal)
                && VerificationXmlAttributeEquals(ambassadorRailViewportElement, "Type", "ReignBeta.UI.ReignAmbassadorSnapScrollPanel")
                && VerificationXmlAttributeEquals(ambassadorRailViewportElement, "ItemCount", "@AmbassadorCount");
            bool familyModernLayoutValid = familyShellElement != null
                && VerificationXmlAttributeEquals(familyShellElement, "Sprite", "reign_family_chambers_modern_shell")
                && familyXml.Contains("VerticalScrollbar=\"..\\AdultScrollbar\"")
                && familyXml.Contains("VerticalScrollbar=\"..\\ChildScrollbar\"")
                && familyXml.Contains("PortraitCacheKey=\"@PortraitCacheKey\"")
                && !familyXml.Contains("Sprite=\"reign_party_chat_roster\"")
                && !familyXml.Contains("Sprite=\"reign_party_chat_log\"")
                && familyDomainText.Contains("Hero.AllAliveHeroes.Where(child => child != null");
            bool courtModernSpritesRegistered = spriteDataText.Contains("<SpritePartName>reign_court_modern_shell</SpritePartName>")
                && spriteDataText.Contains("<SpritePartName>reign_economic_report_modern_shell</SpritePartName>")
                && spriteDataText.Contains("<SpritePartName>reign_ambassador_modern_shell</SpritePartName>")
                && spriteDataText.Contains("<SpritePartName>reign_family_chambers_modern_shell</SpritePartName>")
                && spriteDataText.Contains("<Name>reign_royal_council_modern_shell</Name>")
                && spriteDataText.Contains("<SpritePartName>reign_royal_council_modern_shell</SpritePartName>");
            List<string> courtSuiteLayoutFailures = new List<string>();
            if (!courtModernLayoutValid) courtSuiteLayoutFailures.Add("court_modern_shell_and_royal_council_command");
            if (!economicModernLayoutValid) courtSuiteLayoutFailures.Add("economic_report_modern_geometry");
            if (!ambassadorModernLayoutValid) courtSuiteLayoutFailures.Add("ambassador_modern_geometry");
            if (!familyModernLayoutValid) courtSuiteLayoutFailures.Add("family_chambers_modern_scrolling_and_portraits");
            if (!courtModernSpritesRegistered) courtSuiteLayoutFailures.Add("court_suite_sprite_registration");
            bool courtSuiteLayoutValid = courtSuiteLayoutFailures.Count == 0;
            AddVerificationCheck(checks, "contracts.court_interface_layout_regressions", "ui_contracts", courtSuiteLayoutValid,
                courtSuiteLayoutValid
                    ? "The approved modern Court shell, three-column Economic Report with selectable oval Economic Advisor, full-body Ambassador rail, Family Chambers scrolling/cards, child discovery, navigation, and sprite registration are guarded."
                    : "One or more approved-modern Court interface regression guards failed.",
                new Dictionary<string, object> { ["court"] = courtPrefab, ["economic"] = economicPrefab, ["ambassadors"] = ambassadorPrefab, ["family"] = familyPrefab, ["spriteData"] = spriteDataPath, ["failures"] = courtSuiteLayoutFailures });

            string socialEventPrefab = Path.Combine(guiRoot, "Prefabs", "ReignSocialEventScreen.xml");
            string socialEventXml = File.Exists(socialEventPrefab) ? File.ReadAllText(socialEventPrefab) : "";
            XmlDocument socialEventDocument = TryParseVerificationXml(socialEventXml);
            XmlElement socialEventShellElement = FindVerificationXmlElementById(socialEventDocument, "SocialEventModernShell");
            XmlElement wildernessEventShellElement = FindVerificationXmlElementById(socialEventDocument, "WildernessEventModernShell");
            XmlElement socialEventChatListElement = FindVerificationXmlElementById(socialEventDocument, "SocialEventChatList");
            XmlElement wildernessEventChatListElement = FindVerificationXmlElementById(socialEventDocument, "WildernessEventChatList");
            bool socialEventLayoutValid = socialEventXml.Contains("IsVisible=\"@IsOverlayVisible\"")
                && socialEventXml.Contains("Id=\"ReignPartyChatBackground\"")
                && socialEventXml.Contains("DataSource=\"{ActiveParticipants}\"")
                && socialEventXml.Contains("DataSource=\"{AvailableAttendees}\"")
                && socialEventXml.Contains("Command.Click=\"ExecuteWaitApproach\"")
                && socialEventXml.Contains("Command.Click=\"ExecuteGenerateAIPortrait\"")
                && socialEventShellElement != null
                && VerificationXmlAttributeEquals(socialEventShellElement, "Sprite", "reign_social_event_modern_shell")
                && VerificationXmlAttributeEquals(socialEventShellElement, "IsVisible", "@ShowPhaseControls")
                && wildernessEventShellElement != null
                && VerificationXmlAttributeEquals(wildernessEventShellElement, "Sprite", "reign_wilderness_event_modern_shell")
                && VerificationXmlAttributeEquals(wildernessEventShellElement, "IsVisible", "@ShowWildernessArt")
                && socialEventChatListElement != null
                && wildernessEventChatListElement != null;
            AddVerificationCheck(checks, "contracts.social_event_ornate_layout", "ui_contracts", socialEventLayoutValid,
                socialEventLayoutValid ? "The shared Social and Wilderness Event prefab contains the approved modern shells, attendee, event-art, phase, control, and independently framed chat regions." : "The approved-modern Social/Wilderness Event layout contract is incomplete.",
                new Dictionary<string, object> { ["prefab"] = socialEventPrefab,
                    ["socialShell"] = socialEventShellElement != null,
                    ["wildernessShell"] = wildernessEventShellElement != null,
                    ["socialChatList"] = socialEventChatListElement != null,
                    ["wildernessChatList"] = wildernessEventChatListElement != null });

            bool socialEventTranscriptReadable = VerificationModernChatListTemplateMatches(
                    socialEventChatListElement,
                    rowMinHeight: "34",
                    rowMarginBottom: "12",
                    textMinHeight: "28")
                && VerificationModernChatListTemplateMatches(
                    wildernessEventChatListElement,
                    rowMinHeight: "42",
                    rowMarginBottom: "12",
                    textMinHeight: "32");
            AddVerificationCheck(checks, "contracts.social_event_readable_transcript", "ui_contracts", socialEventTranscriptReadable,
                socialEventTranscriptReadable
                    ? "Both Social and Wilderness Event transcripts top-align speaker names with wrapped dialogue, separate turns by 12 pixels, and preserve the approved gold-speaker/gray-body typography roles."
                    : "A Social or Wilderness Event transcript can compress wrapped dialogue, misalign speaker names, or lose turn separation.",
                new Dictionary<string, object> { ["prefab"] = socialEventPrefab,
                    ["socialTemplateValid"] = VerificationModernChatListTemplateMatches(socialEventChatListElement, "34", "12", "28"),
                    ["wildernessTemplateValid"] = VerificationModernChatListTemplateMatches(wildernessEventChatListElement, "42", "12", "32") });

            string socialEventManagerText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string socialEventManagerTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignSocialEventScreenManager");
            bool socialEventOverlayHandoffValid = socialEventManagerText.Contains("EnterExternalOverlayMode()")
                && socialEventManagerText.Contains("ReignSocialEventScreen : ScreenBase")
                && socialEventManagerText.Contains("EventLayerOrder = 250")
                && socialEventManagerText.Contains("ScreenManager.TopScreen != this")
                && socialEventManagerText.Contains("ScreenManager.FocusedLayer != _gauntletLayer")
                && !socialEventManagerTextScoped.Contains("SetOverlayVisible(false)")
                && socialEventManagerText.Contains("OpenPortraitRequestOverlay");
            AddVerificationCheck(checks, "contracts.social_event_encyclopedia_handoff", "ui_contracts", socialEventOverlayHandoffValid,
                socialEventOverlayHandoffValid ? "The native Encyclopedia remains above the visible social-event screen until manually closed, then event focus returns." : "Social-event encyclopedia screen handoff is incomplete.", null);

            string socialEventBehaviorText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string socialEventBehaviorTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignSocialEventsCampaignBehavior");
            string conversationEligibilityText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string socialEventRecordText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string socialEventSessionText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string socialEventSessionTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignSocialEventSession");
            bool socialEventPlayerExclusionValid = socialEventBehaviorText.Contains("RepairAttendeeRosters()")
                && !socialEventBehaviorTextScoped.Contains("attendees.Insert(0, Hero.MainHero)")
                && socialEventRecordText.Contains("hero != Hero.MainHero")
                && socialEventSessionText.Contains("hero == Hero.MainHero");
            AddVerificationCheck(checks, "contracts.social_event_player_exclusion", "conversation_modes", socialEventPlayerExclusionValid,
                socialEventPlayerExclusionValid ? "The player is implicit and excluded from saved, displayed, and active social-event NPC rosters." : "The player can still enter a social-event NPC roster.", null);

            string socialEventVmText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string socialEventVmTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignSocialEventScreenVM");
            string socialEventServerText = VerificationSourceLocator.ReadServerProgramAreaSourceText(serverRoot);
            bool approachOpeningValid = socialEventVmText.Contains("public async void ExecuteWaitApproach()")
                // The approach opening keeps its empty player line and opening flag, now under the screen's load owner.
                && socialEventVmText.Contains("RequestRepliesAsync(heroes, string.Empty, true, owner)")
                && socialEventServerText.Contains("npc_approach_opening")
                && socialEventServerText.Contains("suppressPlayerTranscript");
            AddVerificationCheck(checks, "contracts.social_event_approach_dialogue", "conversation_modes", approachOpeningValid,
                approachOpeningValid ? "NPC approaches issue a protected model opening turn without fabricating a player transcript line." : "NPC approach opening-turn contract is incomplete.", null);

            string socialEventTurnServerPath = VerificationSourceLocator.ResolveUnique(serverRoot, "SocialEventTurns.cs", "src");
            string socialEventTurnServerText = File.Exists(socialEventTurnServerPath) ? File.ReadAllText(socialEventTurnServerPath) : "";
            string socialEventApproachServerPath = VerificationSourceLocator.ResolveUnique(serverRoot, "SocialEventApproaches.cs", "src");
            string socialEventApproachServerText = File.Exists(socialEventApproachServerPath) ? File.ReadAllText(socialEventApproachServerPath) : "";
            string socialEventTurnClientText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            bool localFirstRosterValid = socialEventBehaviorText.Contains("MaxEventAttendees = 50")
                && socialEventBehaviorText.Contains("party.MemberRoster.GetTroopRoster()")
                && socialEventBehaviorText.Contains("OrderByDescending(x => x.Hero == town.OwnerClan?.Leader)")
                && socialEventBehaviorText.Contains("ThenByDescending(x => x.Score)")
                && socialEventBehaviorText.Contains("ReignConversationEligibility.IsAdultLivingNpc(hero)")
                && conversationEligibilityText.Contains("!hero.IsChild")
                && conversationEligibilityText.Contains("HeroComesOfAge")
                && socialEventBehaviorText.Contains("party?.CurrentSettlement != settlement");
            AddVerificationCheck(checks, "contracts.social_event_local_first_roster", "conversation_modes", localFirstRosterValid,
                localFirstRosterValid ? "Social events collect up to 50 physically present attendees and rank the present host first, then other eligible attendees by invitation score." : "Local-first social-event roster contract is incomplete.", null);

            bool persistentGroupValid = socialEventSessionText.Contains("MaxActiveParticipants = 5")
                && socialEventSessionText.Contains("TurnsPerAutomaticPhase = 7")
                && socialEventSessionText.Contains("ApplyTurnResolution")
                && !socialEventSessionTextScoped.Contains("_activeHeroStringIds.Clear();")
                && socialEventVmText.Contains("RequestSocialEventTurnAsync")
                && socialEventVmText.Contains("wanders away from the conversation")
                && socialEventTurnClientText.Contains("/events/social/turn");
            AddVerificationCheck(checks, "contracts.social_event_persistent_group", "conversation_modes", persistentGroupValid,
                persistentGroupValid ? "Five-person conversations persist across phases, track ignored participants, and advance after seven completed exchanges." : "Persistent social-event group contract is incomplete.", null);

            bool groupTurnServerValid = Program.ServerRoutes.Value.Resolve("POST", "/events/social/turn")?.Handler != null
                && socialEventTurnServerText.Contains("ResolveSocialEventAddressedHeroes")
                && socialEventTurnServerText.Contains("EnsureSocialTurnPlayerTranscript")
                && socialEventTurnServerText.Contains("EvaluateSocialEventJoin")
                && socialEventTurnServerText.Contains("relationshipReceipts")
                && socialEventTurnServerText.Contains("\"identityView\", \"decisionBrief\", \"motiveDecision\"")
                && socialEventTurnServerText.Contains("[\"groupSpeakerIndex\"] = results.Count")
                && socialEventTurnClientText.Contains("payload[\"correlationId\"] = turnCorrelationId")
                && socialEventTurnClientText.Contains("turnCorrelationId + \"-npc-\" + speaker.StringId")
                && socialEventApproachServerText.Contains("thresholdOffset = 60")
                && socialEventApproachServerText.Contains("EvaluateSocialEventJoin");
            AddVerificationCheck(checks, "contracts.social_event_group_turn", "conversation_modes", groupTurnServerValid,
                groupTurnServerValid ? "Idempotent grouped turns provide focus, ordered participation, double-roll joins, dance thresholds, and relationship receipts." : "Grouped social-event turn contract is incomplete.", null);

            AddSubsystemListSummary(checks, "contracts.social_event_progressive_replies", "conversation_modes", WorldSimulationService.RunSocialEventTurnProgressSelfTests());
            bool progressiveDeliveryValid = socialEventTurnClientText.Contains("payload[\"progressiveReplies\"] = true")
                && socialEventTurnClientText.Contains("await DeliverSocialEventRepliesAsync")
                && socialEventTurnClientText.Contains("await ReignMainThread.InvokeAsync")
                && socialEventTurnClientText.Contains("delivered.Contains(heroId)")
                && socialEventVmText.Contains("ReignObjectResolver.FindHero(reply.HeroStringId)")
                && !socialEventVmTextScoped.Contains("foreach (ReignEventReply reply in turn.ParticipantResults)");
            AddVerificationCheck(checks, "contracts.social_event_progressive_client", "conversation_modes", progressiveDeliveryValid,
                "Social and wilderness event clients await per-speaker main-thread delivery, deduplicate checkpoints and no longer batch transcript display after completion.", null);

            string diplomacyDebugServerPath = VerificationSourceLocator.ResolveUnique(serverRoot, "WorldDiplomacyDebug.cs", "src");
            string diplomacyDebugServerText = File.Exists(diplomacyDebugServerPath) ? File.ReadAllText(diplomacyDebugServerPath) : "";
            string diplomacyDirectorText = VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "WorldDiplomacyDirector.cs", "src");
            string diplomacyDebugActionsText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string diplomacyBehaviorText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string individualRelationPatchText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string diplomacyClientText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string worldTestClientText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string settingsText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            bool randomDiplomacyDebugValid = Program.ServerRoutes.Value.Resolve("POST", "/diplomacy/debug/random-event")?.Handler != null
                && diplomacyDebugServerText.Contains("payload[\"debugInitiativeTest\"] = true")
                && diplomacyDebugServerText.Contains("EvaluateWorldDiplomacy(payload)")
                && diplomacyDirectorText.Contains("DirectorInitiativeAttempt")
                && diplomacyDirectorText.Contains("debugInitiativeTest ? \"no_initiative\"")
                && diplomacyDebugActionsText.Contains("TriggerRandomDiplomacyPopupTest")
                && diplomacyDebugActionsText.Contains("ReignActionValidator.Validate")
                && diplomacyDebugActionsText.Contains("did not pass a normal diplomacy initiative roll")
                && diplomacyBehaviorText.Contains("WaitForAnnouncementAndShowForTestAsync")
                && diplomacyClientText.Contains("/diplomacy/debug/random-event")
                && settingsText.Contains("SettingPropertyButton(\"Test Random Ruler Diplomacy Roll\"");
            AddVerificationCheck(checks, "contracts.random_diplomacy_popup_debug", "world_diplomacy", randomDiplomacyDebugValid,
                randomDiplomacyDebugValid ? "The MCM test selects one NPC ruler, uses normal initiative chances, permits a genuine no-event roll, and continues successful rolls through the production action and announcement path." : "Random diplomacy initiative debug contract is incomplete.", null);
            bool diplomacyClanResolutionValid = diplomacyClientText.Contains("JArray clans = new JArray()")
                && diplomacyClientText.Contains("[\"clans\"] = clans")
                && diplomacyDirectorText.Contains("[\"clans\"] = world.ContainsKey(\"clans\")")
                && diplomacyDirectorText.Contains("DirectorValidationRejected(\"accepted_action_normalization_failed\"");
            AddVerificationCheck(checks, "contracts.diplomacy_clan_resolution", "world_diplomacy", diplomacyClanResolutionValid,
                diplomacyClanResolutionValid
                    ? "NPC diplomacy exports native clans into strict action resolution, and data-validation rejections do not masquerade as AI-service outages."
                    : "NPC diplomacy clan-resolution or validation-failure classification is incomplete.", null);
            bool exactNpcNativeRelationValid = individualRelationPatchText.Contains("GetEffectiveRelation")
                && individualRelationPatchText.Contains("GetBaseHeroRelation")
                && individualRelationPatchText.Contains("UseReignNpcRelationPrefix")
                && individualRelationPatchText.Contains("__result = hero1.GetBaseHeroRelation(hero2)")
                && individualRelationPatchText.Contains("return false;");
            AddVerificationCheck(checks, "contracts.exact_npc_native_relation", "world_test", exactNpcNativeRelationValid,
                exactNpcNativeRelationValid
                    ? "Native effective relation is the exact Reign-projected base value for every projected pair, including player-facing social standing, without a second Bannerlord trait modifier."
                    : "The NPC native-relation projection contract is incomplete or may still be altered by Bannerlord trait modifiers.", null);
            bool diplomacyCatchUpValid = diplomacyBehaviorText.Contains("now - _lastEvaluationDay >= 0.9f")
                && diplomacyBehaviorText.Contains("_ = EvaluateAsync();");
            AddVerificationCheck(checks, "contracts.diplomacy_hourly_catch_up", "world_diplomacy", diplomacyCatchUpValid,
                diplomacyCatchUpValid
                    ? "Hourly diplomacy catches up after a long model request skips one or more daily ticks."
                    : "Diplomacy may miss its cadence after a request remains in flight across daily ticks.", null);
            bool worldTestCampaignIdentityValid = worldTestClientText.Contains("[\"campaignLabel\"]")
                && worldTestClientText.Contains("[\"mainHeroName\"]")
                && worldTestClientText.Contains("[\"playerClanName\"]")
                && worldTestClientText.Contains("[\"playerKingdomName\"]");
            AddVerificationCheck(checks, "contracts.world_test_campaign_identity", "world_test", worldTestCampaignIdentityValid,
                worldTestCampaignIdentityValid
                    ? "Native World Test heartbeats carry campaign, hero, clan, and kingdom identity for immediate campaign discovery."
                    : "World Test native heartbeat campaign identity is incomplete.", null);
            bool worldTestRumorInspectorValid = controlCenterMarkup.Contains("worldTestRumorInspector")
                && controlCenterMarkup.Contains("loadWorldTestRumorInspector")
                && controlCenterMarkup.Contains("selectWorldTestRumor")
                && controlCenterMarkup.Contains("subsystem','rumor_subjects")
                && controlCenterMarkup.Contains("worldTestRumorId")
                && controlCenterMarkup.Contains("row?.occurrence_id")
                && controlCenterMarkup.Contains("row?.provenance_summary")
                && controlCenterMarkup.Contains("row?.created_day??row?.world_day")
                && controlCenterMarkup.Contains("Subjects and reputation tags");
            AddVerificationCheck(checks, "contracts.world_test_rumor_inspector", "world_test", worldTestRumorInspectorValid,
                worldTestRumorInspectorValid
                    ? "World Test includes a scrollable, read-only occurrence list with selected-rumor subject details."
                    : "World Test rumor occurrence or subject drill-down is incomplete.", null);
            string[] worldTestObservatoryIds =
            {
                "worldTestStage", "worldTestClockStrip", "worldTestCheckpointTable",
                "worldTestRelationshipCard", "worldTestRomanceFamilyCard", "worldTestRumorCard",
                "worldTestDiplomacyCard", "worldTestRebellionCard", "worldTestPipelineCard",
                "worldTestNativeContextCard", "worldTestBaselineComparison"
            };
            Match worldTestSectionMatch = Regex.Match(controlCenterMarkup,
                "<section id='worldtest'.*?</section>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            string worldTestSection = worldTestSectionMatch.Success ? worldTestSectionMatch.Value : "";
            bool worldTestObservatoryUiValid = worldTestObservatoryIds.All(id =>
                    controlCenterMarkup.Contains("id='" + id + "'"))
                && !Regex.IsMatch(worldTestSection,
                    "<button[^>]*>[^<]*(force|retry|reset|delete|inject|speed)[^<]*</button>",
                    RegexOptions.IgnoreCase);
            AddVerificationCheck(checks, "contracts.world_test_passive_observatory_ui", "world_test",
                worldTestObservatoryUiValid,
                worldTestObservatoryUiValid
                    ? "World Test exposes the staged read-only passive observatory cards, clocks, checkpoints, and baseline comparison."
                    : "World Test is missing staged observatory regions or exposes a state-changing control.", null);
            string worldTestServerPath = VerificationSourceLocator.ResolveUnique(serverRoot, "WorldTest.cs", "src");
            string worldTestServerText = File.Exists(worldTestServerPath)
                ? VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "WorldTest.cs", "src") : "";
            int relationshipOverviewStart = worldTestServerText.IndexOf(
                "private static Dictionary<string, object> BuildWorldTestRelationships(",
                StringComparison.Ordinal);
            int relationshipOverviewEnd = relationshipOverviewStart < 0 ? -1
                : worldTestServerText.IndexOf(
                    "private static Dictionary<string, object> BuildWorldTestDiplomacy(",
                    relationshipOverviewStart, StringComparison.Ordinal);
            string relationshipOverviewSource =
                relationshipOverviewStart >= 0 && relationshipOverviewEnd > relationshipOverviewStart
                    ? worldTestServerText.Substring(
                        relationshipOverviewStart,
                        relationshipOverviewEnd - relationshipOverviewStart)
                    : "";
            // The relationship loop is the MbtiRelationshipSnapshotApi declaration, in whichever
            // MbtiRelationships partial file it lives.
            string relationshipLoopSource = VerificationSourceLocator.ReadServerSplitMemberSourceText(
                serverRoot, "MbtiRelationships.cs", "MbtiRelationshipSnapshotApi", "src");
            // The overview's SQL lives in the WorldSimulation Data stores: read the store methods it calls.
            string worldSimulationStoreText = string.Concat(Directory.EnumerateFiles(
                    Path.Combine(serverRoot, "src", "Modules", "WorldSimulation", "Data"), "*.cs")
                .OrderBy(path => path, StringComparer.Ordinal).Select(File.ReadAllText));
            string relationshipOverviewSql = string.Join("\n", Regex.Matches(relationshipOverviewSource, @"WorldSimulationStore\.(\w+)\(")
                .Cast<Match>().Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal)
                .Select(name =>
                {
                    int start = worldSimulationStoreText.IndexOf(" " + name + "(", StringComparison.Ordinal);
                    int end = start < 0 ? -1 : worldSimulationStoreText.IndexOf("\n        }\n", start, StringComparison.Ordinal);
                    return end < 0 ? "" : worldSimulationStoreText.Substring(start, end - start);
                }));
            bool worldTestAuthoritativeOverviewValid =
                (relationshipOverviewSource + relationshipOverviewSql).Contains("relationship_pair_chemistry")
                && !(relationshipOverviewSource + relationshipOverviewSql).Contains("world_test_relationship_memberships")
                && !relationshipLoopSource.Contains("RefreshWorldTestRelationshipMaterialization")
                && !relationshipLoopSource.Contains("ApplyWorldTestRelationshipPairDelta")
                && relationshipLoopSource.Contains("permanentMbtiByHero");
            AddVerificationCheck(checks, "contracts.world_test_bounded_relationship_overview",
                "world_test", worldTestAuthoritativeOverviewValid,
                worldTestAuthoritativeOverviewValid
                    ? "World Test reads the authoritative current relationship ledger without duplicating pair state from the simulation hot path."
                    : "World Test still duplicates diagnostic pair state from the relationship loop or does not read authoritative current state.", null);
            string relationshipCampaignText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            bool realtimeDirectorActionPumpValid =
                relationshipCampaignText.Contains("TryScheduleRealtimeDirectorActionPoll();")
                && relationshipCampaignText.Contains("DirectorActionPollIntervalTicks")
                && relationshipCampaignText.Contains("DrainRelationshipDirectorActionsAsync")
                && relationshipCampaignText.Contains("PollRelationshipDirectorActionsAsync")
                && relationshipCampaignText.Contains("ReportRelationshipDirectorActionsAsync");
            AddVerificationCheck(checks, "contracts.relationship_director_realtime_action_pump",
                "relationships", realtimeDirectorActionPumpValid,
                realtimeDirectorActionPumpValid
                    ? "Lifecycle actions poll, apply, and report on a real-time application tick while campaign time is paused."
                    : "Relationship lifecycle actions still depend on campaign-time polling.", null);

            string portraitClientText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string portraitClientTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "NanoGptClient");
            string portraitContextText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string serverClientPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignServerClient.cs");
            string serverClientText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string serverClientTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignServerClient");
            string worldHistoryClientText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string liveTestControllerPath = Path.Combine(serverRoot, "tests", "ReignLiveTest", "Program.cs");
            string liveTestControllerText = File.Exists(liveTestControllerPath)
                ? VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "Program.cs", "ReignLiveTest")
                : "";
            string liveTestHostText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string liveTestHostTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignLiveInteractionTestHost");
            bool liveNativeSnapshotBoundaryValid = serverClientText.Contains("BuildDialogueRequestPayload(")
                && serverClientText.Contains("ReignMainThread.InvokeAsync(() =>")
                && serverClientText.Contains("BuildContextBundles(selectedPulls, speaker, participants, mode)")
                && worldHistoryClientText.Contains("JObject payload = await ReignMainThread.InvokeAsync")
                && liveTestControllerText.Contains("InterruptStaleAcceptedCommand")
                && liveTestControllerText.Contains("safeToReplayAfterCheckpointReload")
                && liveTestControllerText.Contains("active_run_not_reconciled");
            AddVerificationCheck(checks, "contracts.live_native_snapshot_and_timeout_recovery", "conversation_readiness",
                liveNativeSnapshotBoundaryValid,
                liveNativeSnapshotBoundaryValid
                    ? "Live dialogue snapshots native state on the campaign thread, bounds accepted commands, reconciles correlations, and refuses force-stop before the active run is terminal."
                    : "Live dialogue native-state isolation or accepted-command recovery is incomplete.", null);
            // The redundant campaign-match gate must stay out of the heartbeat scheduling and submission members;
            // other live hosts (the conversation clock) may legitimately check campaign readiness.
            string liveHeartbeatSchedulerText = VerificationSourceLocator.ReadClientMemberSourceText(
                    clientRoot, "ReignLiveInteractionTestHost", "ApplicationTick")
                + "\n\n"
                + VerificationSourceLocator.ReadClientMemberSourceText(
                    clientRoot, "ReignLiveInteractionTestHost", "HeartbeatAsync");
            bool liveHeartbeatRecoveryPlaneValid =
                liveTestHostText.Contains("if (ReignSaveSyncCoordinator.IsAlignmentPending)")
                && liveTestHostText.Contains("SubmitLiveTestHeartbeatAsync(")
                && liveTestHostText.Contains("Live interaction heartbeat observed campaign instance=")
                && liveTestHostText.Contains("Live interaction heartbeat scheduling request instance=")
                && liveTestHostText.Contains("Live interaction heartbeat accepted instance=")
                && liveTestHostText.Contains("settings?.UseLocalServer == false")
                && !liveTestHostTextScoped.Contains("settings == null || !settings.UseLocalServer")
                && !liveHeartbeatSchedulerText.Contains("!ReignSaveSyncCoordinator.IsReadyForCampaign(campaignId)");
            AddVerificationCheck(checks, "contracts.live_heartbeat_recovery_control_plane",
                "conversation_readiness", liveHeartbeatRecoveryPlaneValid,
                liveHeartbeatRecoveryPlaneValid
                    ? "After Save Sync alignment completes, the live heartbeat reports actual campaign/save identity so guarded enrollment can fail closed on mismatches."
                    : "The live heartbeat can still be suppressed by a redundant client-side campaign match before the guarded server sees actual identity.", null);
            string portraitServerText = VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "PortraitGeneration.cs", "src");
            bool portraitIdentityValid = portraitContextText.Contains("public int? AgeYears")
                && portraitContextText.Contains("public string Gender")
				&& portraitContextText.Contains("public int? ClanTier")
				&& portraitContextText.Contains("public string SocialStation")
                && portraitClientText.Contains("BuildIdentityRequirement")
                && portraitClientText.Contains("shared prompt library configured in the Bannerlord Reign server")
                && serverClientText.Contains("payload[\"ageYears\"] = promptContext.AgeYears")
                && serverClientText.Contains("payload[\"cultureName\"] = promptContext.CultureName")
                && serverClientText.Contains("payload[\"gender\"] = promptContext.Gender")
				&& serverClientText.Contains("payload[\"clanTier\"] = promptContext.ClanTier")
				&& serverClientText.Contains("payload[\"socialStation\"] = promptContext.SocialStation")
                && serverClientText.Contains("[\"promptPurpose\"]")
                && portraitServerText.Contains("BuildPortraitPrompt(payload, clientPrompt, !adultClothingEdit)")
				&& portraitServerText.Contains(".Replace(\"[GENDER]\", gender)")
				&& portraitServerText.Contains(".Replace(\"[CLAN TIER]\"")
				&& portraitServerText.Contains(".Replace(\"[SOCIAL STATION]\"")
				&& portraitServerText.Contains(".Replace(\"[PHYSICAL CONFIDENCE]\"")
				&& portraitServerText.Contains("[\"physicalConfidence\"] = physicalConfidence");
            AddVerificationCheck(checks, "contracts.portrait_identity_metadata", "portraits_images", portraitIdentityValid,
				portraitIdentityValid ? "Portrait generation carries exact age, gender, culture, clan tier, social station, physical confidence, and identity requirements through prompt construction and stored portrait metadata." : "Portrait identity metadata or prompt expansion is incomplete.", null);

            string derivativeCorePath = Path.Combine(root, "ReignServer", "shared", "Reign.Shared.Source", "Core", "ReignPortraitDerivativeCore.cs");
            string derivativeCoreText = File.Exists(derivativeCorePath) ? File.ReadAllText(derivativeCorePath) : "";
            string derivativeServiceText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string textureFactoryPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "TextureFactory.cs");
            string textureFactoryText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string textureFactoryTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "TextureFactory");
            string portraitPatchPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "PortraitPatch.cs");
            string portraitPatchText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string portraitPatchTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "PortraitPatch");
			string portraitTextureProviderPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignPortraitTextureProvider.cs");
			string portraitTextureProviderText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			string portraitTextureProviderTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignPortraitTextureProvider");
			string portraitWidgetPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignPortraitWidget.cs");
			string portraitWidgetText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			string portraitWidgetTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignPortraitWidget");
			string gameMenuPartyPatchPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignGameMenuPartyItemInsertPatch.cs");
			string gameMenuPartyPatchMarkup = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignGameMenuPartyItemInsertPatch")
				.Replace("\\\"", "\"");
			string conversationPortraitPatchPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ConversationPortraitInsertPatch.cs");
			string conversationPortraitPatchMarkup = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ConversationPortraitInsertPatch")
				.Replace("\\\"", "\"");
			string conversationPortraitMixinPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ConversationPortraitMixin.cs");
			string conversationPortraitMixinText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			string conversationPortraitMixinTextScoped = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ConversationPortraitMixin");
			string questMemoryBookPatchPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "QuestMemoryBookInsertPatch.cs");
			string questMemoryBookPatchMarkup = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "QuestMemoryBookInsertPatch")
				.Replace("\\\"", "\"");
			string tavernArtTextureFactoryText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			string portraitCacheText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string derivativeJobsPath = VerificationSourceLocator.ResolveUnique(serverRoot, "PortraitDerivativeJobs.cs", "src");
            string derivativeJobsText = File.Exists(derivativeJobsPath) ? File.ReadAllText(derivativeJobsPath) : "";
            string faceDetectionPath = VerificationSourceLocator.ResolveUnique(serverRoot, "PortraitFaceDetection.cs", "src");
            string faceDetectionText = File.Exists(faceDetectionPath) ? File.ReadAllText(faceDetectionPath) : "";
            string partyChatPrefabPath = Path.Combine(clientRoot, "GUI", "Prefabs", "ReignPartyChatScreen.xml");
            string partyChatPrefabText = File.Exists(partyChatPrefabPath) ? File.ReadAllText(partyChatPrefabPath) : "";
			string individualChatPrefabPath = Path.Combine(clientRoot, "GUI", "Prefabs", "ReignIndividualChatScreen.xml");
			string individualChatPrefabText = File.Exists(individualChatPrefabPath) ? File.ReadAllText(individualChatPrefabPath) : "";
			string individualChatViewModelText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string controlCenterSource = mbtiProgramSource + controlCenterMarkup;
            bool derivativeContractValid = derivativeCoreText.Contains("CurrentVersion = 3")
                && derivativeCoreText.Contains("portrait_chest.png")
                && derivativeCoreText.Contains("thumbnail_wide.png")
                && derivativeCoreText.Contains("ZoomMaxWidth = 1024")
                && derivativeCoreText.Contains("ZoomMaxHeight = 1536")
                && derivativeCoreText.Contains("faceHeight * 2.15d")
                && derivativeCoreText.Contains("CommitV2")
				&& derivativeCoreText.Contains("BuildRequiredFocusedV2")
                && derivativeServiceText.Contains("public enum PortraitQualityTier")
                && derivativeServiceText.Contains("Portrait,")
                && derivativeServiceText.Contains("PartyThumbnail,")
                && derivativeServiceText.Contains("PrepareLegacy")
				&& derivativeServiceText.Contains("Refusing legacy fallback crop")
                && textureFactoryText.Contains("32L * 1024L * 1024L")
                && portraitPatchText.Contains("PartyChatPreviewBoxId")
                && portraitPatchText.Contains("SocialEventPreviewBoxId")
                && portraitPatchText.Contains("PortraitQualityTier.Portrait")
                && portraitPatchText.Contains("PortraitQualityTier.PartyThumbnail")
                && portraitWidgetText.Contains("public bool UsePartyThumbnail")
                && portraitWidgetText.Contains("PortraitQualityTier.PartyThumbnail")
                && partyChatPrefabText.Contains("Id=\"ReignPartyChatPortraitPreview\"")
                && derivativeJobsText.Contains("DiscoverPortraitDerivativeFolders")
				&& derivativeJobsText.Contains("IsCampaignLegacyFallbackPortrait")
                && faceDetectionText.Contains("Microsoft.ML.OnnxRuntime")
                && faceDetectionText.Contains("PortraitFocusModelSha256")
                && controlCenterSource.Contains("/portraits/derivatives/build-missing")
				// The routes are registered in the route table (Program.PortraitsRoutes.cs), not in Program.cs text.
				&& Program.ServerRoutes.Value.Resolve("POST", "/portraits/derivatives/build-missing")?.Handler != null
				&& Program.ServerRoutes.Value.Resolve("POST", "/portraits/derivatives/rebuild-fallback")?.Handler != null
                && controlCenterSource.Contains("Portrait Cache Derivatives");
            AddVerificationCheck(checks, "contracts.portrait_derivative_pipeline", "portraits_images", derivativeContractValid,
                derivativeContractValid ? "Full-body portrait masters feed atomic face-focused vertical and party-wide thumbnails, high-resolution portraits, and on-demand zoom derivatives; the Control Center exposes the cache builder." : "Portrait derivative pipeline, routing, or Control Center contract is incomplete.", null);

			string portraitBridgeText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			bool portraitProductReceiptValid = serverClientText.Contains("portraitProductReceipt")
				&& serverClientText.Contains("result.FaceFocus = new PortraitFaceFocus")
				&& portraitServerText.Contains("BuildPortraitProductReceipt")
				&& portraitServerText.Contains("sourceImageBase64")
				&& portraitServerText.Contains("effectivePrompt")
				&& portraitBridgeText.Contains("GeneratePortraitProductAsync")
				&& portraitBridgeText.Contains("refreshOperationId: refresh?.OperationId")
				&& portraitBridgeText.Contains("replaceExisting: refresh != null, refresh: refresh")
				&& serverClientText.Contains("result.WireOperationId = WireString(\"generationOperationId\")")
				&& portraitCacheText.Contains("refresh.OwnsReply(id, receiptMode, product)")
				&& portraitCacheText.Contains("ReignServerClient.RequestFence.Capture()")
				&& portraitCacheText.Contains("PortraitProductTransaction.PublishIfCurrent(basis, LocalPublicationPaths(directory), publish)")
				&& portraitServerText.Contains("productReceipt[\"portraitRefreshMode\"] = refreshMode")
				&& portraitBridgeText.Contains("new PortraitRequestScope(campaignId, campaignFolder, snapshot)")
				&& !portraitPatchTextScoped.Contains("GeneratePortraitProductAsync")
				&& portraitCacheText.Contains("CommitPortraitProduct")
				&& portraitCacheText.Contains("reign-portrait-product-v1")
				&& portraitCacheText.Contains("PortraitDerivativeCore.BuildRequiredFocusedV2");
			AddVerificationCheck(checks, "contracts.portrait_product_receipt", "portraits_images", portraitProductReceiptValid,
				portraitProductReceiptValid
					? "Campaign portrait generation retains the server-validated face focus, canonical source, expanded prompt, hashes, and atomic product receipt through cache commit."
					: "Campaign portrait generation can still discard authoritative server product metadata or commit a fallback crop.", null);

			string prefabRoot = Path.Combine(clientRoot, "GUI", "Prefabs");
			string[] portraitPrefabPaths = Directory.Exists(prefabRoot)
				? Directory.GetFiles(prefabRoot, "*.xml", SearchOption.AllDirectories)
				: Array.Empty<string>();
			bool portraitPrefabMaskApiRemoved = portraitPrefabPaths.All(path =>
			{
				string text = File.ReadAllText(path);
				return !text.Contains("ReignAspectMaskedTextureWidget", StringComparison.Ordinal)
					&& !text.Contains("UseEllipseMask", StringComparison.Ordinal)
					&& !text.Contains("Reign.Portrait.EllipseMask", StringComparison.Ordinal);
			});
			bool portraitRuntimeMaskApiRemoved = !textureFactoryTextScoped.Contains("ApplyPresentationEllipseAlphaMask", StringComparison.Ordinal)
				&& !textureFactoryTextScoped.Contains("|ellipse:", StringComparison.Ordinal)
				&& !portraitPatchTextScoped.Contains("IsEllipsePortraitBox", StringComparison.Ordinal)
				&& !portraitPatchTextScoped.Contains("ellipseMask", StringComparison.Ordinal)
				&& !portraitTextureProviderTextScoped.Contains("ellipseMask", StringComparison.Ordinal)
				&& !portraitWidgetTextScoped.Contains("UseEllipseMask", StringComparison.Ordinal)
				&& !portraitWidgetTextScoped.Contains("_useEllipseMask", StringComparison.Ordinal);
			bool portraitProviderNormalizesRectangularAspect = portraitTextureProviderText.Contains(
				"private readonly float _targetAspect;", StringComparison.Ordinal)
				&& portraitTextureProviderText.Contains("_targetAspect = targetAspect;", StringComparison.Ordinal)
				&& portraitTextureProviderText.Contains("TextureFactory.GetOrBuildForAspect(", StringComparison.Ordinal)
				&& portraitTextureProviderText.Contains("contain: _qualityTier == PortraitQualityTier.Zoom", StringComparison.Ordinal)
				&& !portraitTextureProviderTextScoped.Contains("ContainToAspect", StringComparison.Ordinal)
				&& portraitWidgetText.Contains("_useFullBody ? AIPortraits.PortraitQualityTier.Zoom", StringComparison.Ordinal);
			bool portraitApertureRuntimeValid = portraitPrefabMaskApiRemoved
				&& portraitRuntimeMaskApiRemoved
				&& portraitProviderNormalizesRectangularAspect;
			AddVerificationCheck(checks, "contracts.portrait_aperture_runtime", "portraits_images", portraitApertureRuntimeValid,
				portraitApertureRuntimeValid
					? "Portrait sources remain rectangular and unmasked, are normalized to each destination aspect without stretching, and rely on topmost opaque aperture plates for circles and ovals; full-body zoom composition is preserved with contain mode."
					: "A prefab or runtime portrait path can still pre-cut source pixels, invoke the rejected ellipse-mask API, stretch a portrait into its destination aspect, or crop a full-body zoom composition.",
				new Dictionary<string, object>
				{
					["textureFactory"] = textureFactoryPath,
					["portraitPatch"] = portraitPatchPath,
					["portraitTextureProvider"] = portraitTextureProviderPath,
					["portraitWidget"] = portraitWidgetPath,
					["prefabsInspected"] = portraitPrefabPaths.Length,
					["prefabMaskApiRemoved"] = portraitPrefabMaskApiRemoved,
					["runtimeMaskApiRemoved"] = portraitRuntimeMaskApiRemoved,
					["providerNormalizesRectangularAspect"] = portraitProviderNormalizesRectangularAspect
				});

			string conversationNpcPortraitBlock = VerificationSourceSlice(
				conversationPortraitPatchMarkup, "AIPortraitsNpcPortraitButton", "AIPortraitsPlayerPortraitButton");
			string conversationPlayerPortraitBlock = VerificationSourceSlice(
				conversationPortraitPatchMarkup, "AIPortraitsPlayerPortraitButton", "AIPortraitsAIInfluenceMemoryButton");
			string conversationMemorySceneBlock = VerificationSourceSlice(
				conversationPortraitPatchMarkup, "AIPortraitsAIInfluenceMemoryButton", "AIPortraitsZoomBackdrop");
			string conversationZoomSceneBlock = VerificationSourceSlice(
				conversationPortraitPatchMarkup, "AIPortraitsZoomBackdrop", "private readonly XmlDocument");
			string conversationCoverGeometryMethod = VerificationSourceSlice(
				conversationPortraitMixinTextScoped, "private static void GetCoverCropDimensions", "private void SetZoomAspect");
			string conversationZoomGeometryMethod = VerificationSourceSlice(
				conversationPortraitMixinTextScoped, "private void SetZoomAspect", "private void SetAIInfluenceMemoryAspect");
			bool conversationCoverGeometryValid = conversationCoverGeometryMethod.Contains("const float plateWidth = 184f;", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("const float plateHeight = 240f;", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("const float overscan = 4f;", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("const float coverWidth = plateWidth + overscan;", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("const float coverHeight = plateHeight + overscan;", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("if (ratio >= coverAspect)", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("height = coverHeight;", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("width = Math.Max(coverWidth, height * ratio);", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("width = coverWidth;", StringComparison.Ordinal)
				&& conversationCoverGeometryMethod.Contains("height = Math.Max(coverHeight, width / ratio);", StringComparison.Ordinal)
				&& conversationPortraitMixinText.Contains("_npcPortraitCropImageWidth = 188f;", StringComparison.Ordinal)
				&& conversationPortraitMixinText.Contains("_npcPortraitCropImageHeight = 244f;", StringComparison.Ordinal)
				&& conversationPortraitMixinText.Contains("_playerPortraitCropImageWidth = 188f;", StringComparison.Ordinal)
				&& conversationPortraitMixinText.Contains("_playerPortraitCropImageHeight = 244f;", StringComparison.Ordinal);
			bool conversationZoomGeometryValid = conversationZoomGeometryMethod.Contains("ZoomPortraitImageWidth = num;", StringComparison.Ordinal)
				&& conversationZoomGeometryMethod.Contains("ZoomPortraitImageHeight = num2;", StringComparison.Ordinal)
				&& conversationZoomGeometryMethod.Contains("ZoomFrameWidth = num + 36f;", StringComparison.Ordinal)
				&& conversationZoomGeometryMethod.Contains("ZoomFrameHeight = num2 + 36f;", StringComparison.Ordinal);
			var portraitAperturePlateContracts = new[]
			{
				(RelativePath: Path.Combine("ui_reignbeta_shared", "reign_modern_portrait_circle_overlay.png"), Width: 512, Height: 512),
				(RelativePath: Path.Combine("ui_reignbeta_shared", "reign_modern_portrait_oval_overlay.png"), Width: 512, Height: 768),
				(RelativePath: Path.Combine("ui_reignbeta_shared", "reign_modern_portrait_oval_thin_frame.png"), Width: 512, Height: 832),
				(RelativePath: Path.Combine("ui_reignbeta_shared", "reign_modern_portrait_rectangle_overlay.png"), Width: 512, Height: 768),
				(RelativePath: Path.Combine("ui_reignbeta_family_chambers", "reign_family_chambers_portrait_mask.png"), Width: 108, Height: 108),
				(RelativePath: Path.Combine("ui_reignbeta_correspondence", "reign_correspondence_contact_portrait_mask.png"), Width: 79, Height: 79),
				(RelativePath: Path.Combine("ui_reignbeta_diplomacy", "reign_diplomacy_actor_portrait_mask.png"), Width: 162, Height: 263),
				(RelativePath: Path.Combine("ui_reignbeta_diplomacy", "reign_diplomacy_target_portrait_mask.png"), Width: 162, Height: 263),
				(RelativePath: Path.Combine("ui_reignbeta_individual", "reign_individual_chat_player_portrait_mask.png"), Width: 230, Height: 330),
				(RelativePath: Path.Combine("ui_reignbeta_individual", "reign_individual_chat_npc_portrait_mask.png"), Width: 230, Height: 330),
				(RelativePath: Path.Combine("ui_reignbeta_individual", "reign_individual_chat_zoom_oval_mask.png"), Width: 512, Height: 768),
				(RelativePath: Path.Combine("ui_reignbeta_party_chat", "reign_party_chat_portrait_mask_active.png"), Width: 130, Height: 132),
				(RelativePath: Path.Combine("ui_reignbeta_party_chat", "reign_party_chat_portrait_mask_inactive.png"), Width: 130, Height: 132),
				(RelativePath: Path.Combine("ui_reignbeta_party_chat", "reign_party_chat_preview_oval_mask.png"), Width: 512, Height: 768),
				(RelativePath: Path.Combine("ui_reignbeta_social_event", "reign_social_event_active_portrait_mask.png"), Width: 112, Height: 112),
				(RelativePath: Path.Combine("ui_reignbeta_social_event", "reign_social_event_available_portrait_mask.png"), Width: 112, Height: 112),
				(RelativePath: Path.Combine("ui_reignbeta_social_event", "reign_social_event_preview_oval_mask.png"), Width: 512, Height: 768),
				(RelativePath: Path.Combine("ui_reignbeta_war_council", "reign_war_council_lord_portrait_mask.png"), Width: 113, Height: 127),
				(RelativePath: Path.Combine("ui_reignbeta_war_council", "reign_war_council_lord_portrait_mask_active.png"), Width: 113, Height: 127),
				(RelativePath: Path.Combine("ui_reignbeta_war_council", "reign_war_council_assigned_portrait_mask.png"), Width: 122, Height: 207),
				(RelativePath: Path.Combine("ui_reignbeta_war_council", "reign_war_council_candidate_portrait_mask.png"), Width: 54, Height: 54),
				(RelativePath: Path.Combine("ui_reignbeta_royal_council", "reign_royal_council_war_portrait_mask.png"), Width: 258, Height: 320),
				(RelativePath: Path.Combine("ui_reignbeta_royal_council", "reign_royal_council_spymaster_portrait_mask.png"), Width: 257, Height: 307),
				(RelativePath: Path.Combine("ui_reignbeta_royal_council", "reign_royal_council_economic_portrait_mask.png"), Width: 256, Height: 318),
				(RelativePath: Path.Combine("ui_reignbeta_royal_council", "reign_royal_council_foreign_portrait_mask.png"), Width: 255, Height: 305)
			};
			string portraitSpritePartsRoot = Path.Combine(clientRoot, "GUI", "SpriteParts");
			List<string> invalidPortraitAperturePlates = new List<string>();
			foreach (var contract in portraitAperturePlateContracts)
			{
				string path = Path.Combine(portraitSpritePartsRoot, contract.RelativePath);
				if (!VerificationOpaquePortraitAperturePlateValid(
					path, contract.Width, contract.Height,
					out _, out _, out _, out _))
				{
					invalidPortraitAperturePlates.Add(contract.RelativePath.Replace('\\', '/'));
				}
			}
			bool opaquePortraitApertureAssetsValid = invalidPortraitAperturePlates.Count == 0;
			AddVerificationCheck(checks, "contracts.portrait_aperture_assets", "ui_contracts", opaquePortraitApertureAssetsValid,
				opaquePortraitApertureAssetsValid
					? "Every portrait plate keeps opaque black-marble exterior pixels and corners above a transparent aperture, with no light-neutral seam at the cutout edge."
					: "A portrait asset is still a transparent ring, lacks a transparent aperture, exposes a light-neutral halo, or has drifted from its registered dimensions.",
				new Dictionary<string, object>
				{
					["inspected"] = portraitAperturePlateContracts.Length,
					["invalid"] = invalidPortraitAperturePlates
				});
			string royalCouncilPrefabPath = Path.Combine(clientRoot, "GUI", "Prefabs", "ReignRoyalCouncilScreen.xml");
			string royalCouncilPrefabText = File.Exists(royalCouncilPrefabPath)
				? File.ReadAllText(royalCouncilPrefabPath) : "";
			XmlDocument royalCouncilDocument = TryParseVerificationXml(royalCouncilPrefabText);
			XmlElement royalCouncilCanvas = FindVerificationXmlElementById(royalCouncilDocument, "RoyalCouncilCanvas");
			XmlElement royalCouncilCanvasChildren = royalCouncilCanvas?.SelectSingleNode("./Children") as XmlElement;
			int royalCouncilCanvasWidth = VerificationXmlIntAttribute(royalCouncilCanvas, "SuggestedWidth", 0);
			var royalCouncilPortraitContracts = new[]
			{
				(Role: "War", Sprite: "reign_royal_council_war_portrait_mask", FrameX: 119, FrameY: 50, FrameWidth: 258, FrameHeight: 320, ApertureX: 12, ApertureY: 8, ApertureWidth: 233, ApertureHeight: 304),
				(Role: "Spymaster", Sprite: "reign_royal_council_spymaster_portrait_mask", FrameX: 120, FrameY: 465, FrameWidth: 257, FrameHeight: 307, ApertureX: 16, ApertureY: 8, ApertureWidth: 227, ApertureHeight: 292),
				(Role: "Economic", Sprite: "reign_royal_council_economic_portrait_mask", FrameX: 1297, FrameY: 50, FrameWidth: 256, FrameHeight: 318, ApertureX: 7, ApertureY: 12, ApertureWidth: 223, ApertureHeight: 302),
				(Role: "Foreign", Sprite: "reign_royal_council_foreign_portrait_mask", FrameX: 1297, FrameY: 465, FrameWidth: 255, FrameHeight: 305, ApertureX: 8, ApertureY: 3, ApertureWidth: 223, ApertureHeight: 300)
			};
			List<string> royalCouncilPortraitLayoutFailures = new List<string>();
			foreach (var contract in royalCouncilPortraitContracts)
			{
				XmlElement clip = FindVerificationXmlElementById(royalCouncilDocument, contract.Role + "PortraitClip");
				XmlElement frame = FindVerificationXmlElementById(royalCouncilDocument, contract.Role + "PortraitFrameOverlay");
				XmlElement seat = clip?.SelectSingleNode("ancestor::Widget[@DataSource][1]") as XmlElement;
				XmlElement directChildren = clip?.SelectSingleNode("./Children") as XmlElement;
				XmlElement nativePortrait = directChildren?.SelectSingleNode("./ImageIdentifierWidget") as XmlElement;
				XmlElement generatedPortrait = directChildren?.SelectSingleNode("./ReignPortraitWidget") as XmlElement;
				int seatLeft = string.Equals(seat?.GetAttribute("HorizontalAlignment"), "Right", StringComparison.Ordinal)
					? royalCouncilCanvasWidth - VerificationXmlIntAttribute(seat, "MarginRight", 0) - VerificationXmlIntAttribute(seat, "SuggestedWidth", 0)
					: VerificationXmlIntAttribute(seat, "MarginLeft", 0);
				int frameLeft = string.Equals(frame?.GetAttribute("HorizontalAlignment"), "Right", StringComparison.Ordinal)
					? royalCouncilCanvasWidth - VerificationXmlIntAttribute(frame, "MarginRight", 0) - VerificationXmlIntAttribute(frame, "SuggestedWidth", 0)
					: VerificationXmlIntAttribute(frame, "MarginLeft", 0);
				int clipLeft = seatLeft + VerificationXmlIntAttribute(clip, "MarginLeft", 0);
				int clipTop = VerificationXmlIntAttribute(seat, "MarginTop", 0) + VerificationXmlIntAttribute(clip, "MarginTop", 0);
				int frameTop = VerificationXmlIntAttribute(frame, "MarginTop", 0);
				int directSourceCount = directChildren?.SelectNodes("./ImageIdentifierWidget | ./ReignPortraitWidget")?.Count ?? 0;
				int directElementCount = directChildren?.SelectNodes("./*")?.Count ?? 0;
				bool sourceGeometryValid = nativePortrait != null
					&& generatedPortrait != null
					&& directSourceCount == 2
					&& directElementCount == 2
					&& VerificationXmlAttributeEquals(nativePortrait, "WidthSizePolicy", "Fixed")
					&& VerificationXmlAttributeEquals(nativePortrait, "HeightSizePolicy", "Fixed")
					&& VerificationXmlAttributeEquals(nativePortrait, "HorizontalAlignment", "Center")
					&& VerificationXmlAttributeEquals(nativePortrait, "VerticalAlignment", "Center")
					&& VerificationXmlAttributeEquals(nativePortrait, "DoNotAcceptEvents", "true")
					&& VerificationXmlIntAttribute(nativePortrait, "SuggestedWidth", 0) >= contract.ApertureWidth
					&& VerificationXmlIntAttribute(nativePortrait, "SuggestedHeight", 0) >= contract.ApertureHeight
					&& VerificationXmlIntAttribute(nativePortrait, "SuggestedWidth", 0) == VerificationXmlIntAttribute(nativePortrait, "SuggestedHeight", -1)
					&& VerificationXmlAttributeEquals(nativePortrait, "ImageId", "@PortraitId")
					&& VerificationXmlAttributeEquals(nativePortrait, "AdditionalArgs", "@PortraitAdditionalArgs")
					&& VerificationXmlAttributeEquals(nativePortrait, "TextureProviderName", "@PortraitTextureProviderName")
					&& VerificationXmlAttributeEquals(generatedPortrait, "WidthSizePolicy", "Fixed")
					&& VerificationXmlAttributeEquals(generatedPortrait, "HeightSizePolicy", "Fixed")
					&& VerificationXmlAttributeEquals(generatedPortrait, "HorizontalAlignment", "Center")
					&& VerificationXmlAttributeEquals(generatedPortrait, "VerticalAlignment", "Center")
					&& VerificationXmlAttributeEquals(generatedPortrait, "DoNotAcceptEvents", "true")
					&& VerificationXmlIntAttribute(generatedPortrait, "SuggestedWidth", 0) >= contract.ApertureWidth
					&& VerificationXmlIntAttribute(generatedPortrait, "SuggestedHeight", 0) >= contract.ApertureHeight
					&& VerificationXmlIntAttribute(generatedPortrait, "SuggestedWidth", 0) == VerificationXmlIntAttribute(generatedPortrait, "SuggestedHeight", -1)
					&& VerificationXmlAttributeEquals(generatedPortrait, "Type", "ReignBeta.UI.Widgets.ReignPortraitWidget")
					&& VerificationXmlAttributeEquals(generatedPortrait, "UseFullBody", "false")
					&& !nativePortrait.HasAttribute("Sprite")
					&& !nativePortrait.HasAttribute("Color")
					&& !nativePortrait.HasAttribute("AlphaFactor")
					&& !generatedPortrait.HasAttribute("Sprite")
					&& !generatedPortrait.HasAttribute("Color")
					&& !generatedPortrait.HasAttribute("AlphaFactor")
					&& !generatedPortrait.HasAttribute("UseEllipseMask");
				bool plateGeometryValid = clip != null
					&& frame != null
					&& seat != null
					&& royalCouncilCanvasChildren != null
					&& ReferenceEquals(seat.ParentNode, royalCouncilCanvasChildren)
					&& ReferenceEquals(frame.ParentNode, royalCouncilCanvasChildren)
					&& VerificationXmlChildElementIndex(royalCouncilCanvasChildren, frame) > VerificationXmlChildElementIndex(royalCouncilCanvasChildren, seat)
					&& VerificationXmlAttributeEquals(clip, "ClipContents", "true")
					&& VerificationXmlAttributeEquals(clip, "DoNotAcceptEvents", "true")
					&& VerificationXmlAttributeEquals(clip, "IsVisible", "@HasPortrait")
					&& VerificationXmlIntAttribute(clip, "SuggestedWidth", 0) == contract.ApertureWidth
					&& VerificationXmlIntAttribute(clip, "SuggestedHeight", 0) == contract.ApertureHeight
					&& !clip.HasAttribute("Sprite")
					&& !clip.HasAttribute("Color")
					&& !clip.HasAttribute("AlphaFactor")
					&& VerificationXmlAttributeEquals(frame, "Sprite", contract.Sprite)
					&& VerificationXmlAttributeEquals(frame, "DoNotAcceptEvents", "true")
					&& VerificationXmlAttributeEquals(frame, "IsVisible", "@HasPortrait")
					&& string.Equals(frame.GetAttribute("DataSource"), seat.GetAttribute("DataSource"), StringComparison.Ordinal)
					&& VerificationXmlIntAttribute(frame, "SuggestedWidth", 0) == contract.FrameWidth
					&& VerificationXmlIntAttribute(frame, "SuggestedHeight", 0) == contract.FrameHeight
					&& frameLeft == contract.FrameX
					&& frameTop == contract.FrameY
					&& clipLeft - frameLeft == contract.ApertureX
					&& clipTop - frameTop == contract.ApertureY;
				if (!sourceGeometryValid || !plateGeometryValid)
				{
					royalCouncilPortraitLayoutFailures.Add(contract.Role);
				}
			}
			bool royalCouncilPortraitLayeringValid = royalCouncilCanvas != null
				&& VerificationXmlAttributeEquals(royalCouncilCanvas, "Sprite", "reign_royal_council_modern_shell")
				&& royalCouncilPortraitLayoutFailures.Count == 0
				&& !royalCouncilPrefabText.Contains("ReignAspectMaskedTextureWidget", StringComparison.Ordinal)
				&& !royalCouncilPrefabText.Contains("UseEllipseMask", StringComparison.Ordinal)
				&& !royalCouncilPrefabText.Contains("Reign.Portrait.EllipseMask", StringComparison.Ordinal);
			AddVerificationCheck(checks, "contracts.royal_council_portrait_apertures", "ui_contracts", royalCouncilPortraitLayeringValid,
				royalCouncilPortraitLayeringValid
					? "Royal Council seats keep untouched centered rectangular portrait sources directly beneath their exact seat-specific opaque marble aperture plates, with the gold plate topmost and no backing disk or runtime ellipse mask."
					: "A Royal Council portrait can be pre-cut, underfill its aperture, expose a backing disk, or render above/misaligned with its seat-specific plate.",
				new Dictionary<string, object>
				{
					["prefab"] = royalCouncilPrefabPath,
					["failedSeats"] = royalCouncilPortraitLayoutFailures
				});
			string castleLayoutNavigationPrefabPath = Path.Combine(clientRoot, "GUI", "Prefabs", "ReignCastleLayoutScreen.xml");
			string castleLayoutNavigationPrefabText = File.Exists(castleLayoutNavigationPrefabPath)
				? File.ReadAllText(castleLayoutNavigationPrefabPath)
				: "";
			XmlDocument castleLayoutNavigationDocument = TryParseVerificationXml(castleLayoutNavigationPrefabText);
			XmlElement castleLayoutFamilyButton = castleLayoutNavigationDocument?.SelectSingleNode("//ButtonWidget[@Id='CastleLayoutFamilyChambersButton']") as XmlElement;
			XmlElement castleLayoutGovernmentButton = castleLayoutNavigationDocument?.SelectSingleNode("//ButtonWidget[@Id='CastleLayoutGovernmentButton']") as XmlElement;
			bool castleLayoutKeepNavigationValid = castleLayoutFamilyButton != null
				&& castleLayoutGovernmentButton != null
				&& VerificationXmlAttributeEquals(castleLayoutFamilyButton, "Command.Click", "ExecuteOpenFamilyChambers")
				&& VerificationXmlAttributeEquals(castleLayoutGovernmentButton, "Command.Click", "ExecuteOpenGovernment")
				&& VerificationXmlIntAttribute(castleLayoutFamilyButton, "SuggestedWidth", 0) > 0
				&& VerificationXmlIntAttribute(castleLayoutFamilyButton, "SuggestedHeight", 0) > 0
				&& VerificationXmlIntAttribute(castleLayoutGovernmentButton, "SuggestedWidth", 0) > 0
				&& VerificationXmlIntAttribute(castleLayoutGovernmentButton, "SuggestedHeight", 0) > 0
				&& castleLayoutFamilyButton.SelectSingleNode(".//ImageWidget[@Sprite='reign_castle_layout_navigation_button']") != null
				&& castleLayoutGovernmentButton.SelectSingleNode(".//ImageWidget[@Sprite='reign_castle_layout_navigation_button']") != null
				&& castleLayoutFamilyButton.SelectSingleNode(".//TextWidget[@Text='FAMILY CHAMBERS'][@Brush.Font='ReignSerifDynamic'][@Brush.FontColor='#C5BDAFFF']") != null
				&& castleLayoutGovernmentButton.SelectSingleNode(".//TextWidget[@Text='@GovernmentButtonText'][@Brush.Font='ReignSerifDynamic'][@Brush.FontColor='#C5BDAFFF']") != null;
			AddVerificationCheck(checks, "contracts.castle_layout_keep_navigation", "ui_contracts", castleLayoutKeepNavigationValid,
				castleLayoutKeepNavigationValid
					? "Castle Layout exposes visible Family Chambers and context-labelled Government controls wired to their production commands and the approved modern Reign command-button artwork."
					: "Castle Layout can hide, disconnect, or visually regress the Keep-origin Family Chambers or Government route even though the view-model commands exist.",
				new Dictionary<string, object>
				{
					["prefab"] = castleLayoutNavigationPrefabPath,
					["familyButtonPresent"] = castleLayoutFamilyButton != null,
					["governmentButtonPresent"] = castleLayoutGovernmentButton != null
				});
			bool UndistortedCompactPortraitAspect(XmlElement source, bool allowFramedBust)
			{
				int width = VerificationXmlIntAttribute(source, "SuggestedWidth", 0);
				int height = VerificationXmlIntAttribute(source, "SuggestedHeight", 0);
				if (source == null || width <= 0 || height <= 0) return false;
				bool framed = VerificationXmlAttributeEquals(source, "UseFramedBust", "true");
				if (framed && !allowFramedBust) return false;
				if (!framed && width != height) return false;
				string declared = source.HasAttribute("TargetAspect") ? source.GetAttribute("TargetAspect") : "1";
				return double.TryParse(declared, NumberStyles.Float, CultureInfo.InvariantCulture, out double aspect)
					&& double.IsFinite(aspect) && aspect > 0
					&& Math.Abs(aspect - (double)width / height) < 0.00001;
			}
			var compactSquarePortraitContracts = new[]
			{
				(Name: "PartyChat", Path: Path.Combine(clientRoot, "GUI", "Prefabs", "ReignPartyChatScreen.xml"), ExpectedGeneratedSources: 1),
				(Name: "SocialEvent", Path: Path.Combine(clientRoot, "GUI", "Prefabs", "ReignSocialEventScreen.xml"), ExpectedGeneratedSources: 2),
				(Name: "CastleLayout", Path: Path.Combine(clientRoot, "GUI", "Prefabs", "ReignCastleLayoutScreen.xml"), ExpectedGeneratedSources: 18),
				(Name: "DiplomacyAnnouncement", Path: Path.Combine(clientRoot, "GUI", "Prefabs", "ReignDiplomacyAnnouncementScreen.xml"), ExpectedGeneratedSources: 2)
			};
			List<string> compactSquarePortraitFailures = new List<string>();
			int framedPortraitNegativeCases = 0;
			foreach (var contract in compactSquarePortraitContracts)
			{
				string xml = File.Exists(contract.Path) ? File.ReadAllText(contract.Path) : "";
				XmlDocument document = TryParseVerificationXml(xml);
				XmlNodeList generatedSources = document?.SelectNodes("//ReignPortraitWidget");
				if (generatedSources == null || generatedSources.Count != contract.ExpectedGeneratedSources)
				{
					compactSquarePortraitFailures.Add(contract.Name + ":source_count");
					continue;
				}

				for (int sourceIndex = 0; sourceIndex < generatedSources.Count; sourceIndex++)
				{
					XmlElement generatedSource = generatedSources[sourceIndex] as XmlElement;
					XmlElement directChildren = generatedSource?.ParentNode as XmlElement;
					XmlElement clip = directChildren?.ParentNode as XmlElement;
					XmlElement nativeSource = directChildren?.SelectSingleNode("./ImageIdentifierWidget") as XmlElement;
					XmlElement plate = directChildren?.SelectSingleNode("./ImageWidget[contains(@Sprite, 'portrait')]") as XmlElement
						?? clip?.ParentNode?.SelectSingleNode("./ImageWidget[contains(@Sprite, 'portrait')]") as XmlElement
						// The moving Party Chat card owns the aperture above both sources.
						?? generatedSource?.SelectSingleNode("ancestor::ButtonWidget[@Id='PartyMemberCard'][1]/Children/ImageWidget[@Id='PartyMemberCardPlate'][@Sprite='reign_party_chat_member_card_overlay']") as XmlElement;
					int generatedWidth = VerificationXmlIntAttribute(generatedSource, "SuggestedWidth", 0);
					bool generatedValid = generatedSource != null
						&& generatedWidth > 0
						&& UndistortedCompactPortraitAspect(generatedSource, contract.Name == "DiplomacyAnnouncement")
						&& VerificationXmlAttributeEquals(generatedSource, "WidthSizePolicy", "Fixed")
						&& VerificationXmlAttributeEquals(generatedSource, "HeightSizePolicy", "Fixed")
						&& VerificationXmlAttributeEquals(generatedSource, "HorizontalAlignment", "Center")
						&& VerificationXmlAttributeEquals(generatedSource, "VerticalAlignment", "Center")
						&& VerificationXmlAttributeEquals(generatedSource, "DoNotAcceptEvents", "true")
						&& !generatedSource.HasAttribute("Sprite")
						&& !generatedSource.HasAttribute("Color")
						&& !generatedSource.HasAttribute("AlphaFactor")
						&& !generatedSource.HasAttribute("UseEllipseMask");
					bool nativeValid = nativeSource == null
						|| (VerificationXmlIntAttribute(nativeSource, "SuggestedWidth", 0) > 0
							&& VerificationXmlIntAttribute(nativeSource, "SuggestedWidth", 0) == VerificationXmlIntAttribute(nativeSource, "SuggestedHeight", -1)
							&& VerificationXmlAttributeEquals(nativeSource, "WidthSizePolicy", "Fixed")
							&& VerificationXmlAttributeEquals(nativeSource, "HeightSizePolicy", "Fixed")
							&& VerificationXmlAttributeEquals(nativeSource, "HorizontalAlignment", "Center")
							&& VerificationXmlAttributeEquals(nativeSource, "VerticalAlignment", "Center")
							&& VerificationXmlAttributeEquals(nativeSource, "DoNotAcceptEvents", "true")
							&& !nativeSource.HasAttribute("Sprite")
							&& !nativeSource.HasAttribute("Color")
							&& !nativeSource.HasAttribute("AlphaFactor"));
					bool compositionValid = clip != null
						&& VerificationXmlAttributeEquals(clip, "ClipContents", "true")
						&& !clip.HasAttribute("Sprite")
						&& !clip.HasAttribute("Color")
						&& plate != null
						&& VerificationXmlAttributeEquals(plate, "DoNotAcceptEvents", "true")
						&& VerificationXmlAppearsAfter(plate, generatedSource)
						&& (nativeSource == null || VerificationXmlAppearsAfter(plate, nativeSource));
					if (!generatedValid || !nativeValid || !compositionValid)
					{
						compactSquarePortraitFailures.Add(contract.Name + ":source_" + sourceIndex.ToString(CultureInfo.InvariantCulture));
					}
					if (contract.Name == "DiplomacyAnnouncement" && generatedSource != null)
					{
						foreach (var mutation in new[] { (Name: "TargetAspect", Value: "1"), (Name: "TargetAspect", Value: "NaN"), (Name: "UseFramedBust", Value: "false") })
						{
							var invalid = (XmlElement)generatedSource.CloneNode(true);
							invalid.SetAttribute(mutation.Name, mutation.Value);
							if (UndistortedCompactPortraitAspect(invalid, true))
								compactSquarePortraitFailures.Add(contract.Name + ":unsafe_aspect_accepted:" + mutation.Name + "=" + mutation.Value);
							framedPortraitNegativeCases++;
						}
					}
				}
			}
			bool compactSquarePortraitSourcesValid = compactSquarePortraitFailures.Count == 0;
			AddVerificationCheck(checks, "contracts.compact_portrait_source_aspect", "ui_contracts", compactSquarePortraitSourcesValid,
				compactSquarePortraitSourcesValid
					? "Compact portraits use centered square sources or explicitly framed announcement busts with a matching texture aspect, beneath topmost opaque aperture plates; mismatched framing is rejected."
					: "A compact portrait source can be stretched into an oval/rectangle, pre-colored, or ordered above its aperture plate.",
				new Dictionary<string, object>
				{
					["inspectedPrefabs"] = compactSquarePortraitContracts.Select(item => item.Path).ToArray(),
					["framedPortraitNegativeCases"] = framedPortraitNegativeCases,
					["failures"] = compactSquarePortraitFailures
				});
			string rectangleOverlayPath = Path.Combine(clientRoot, "GUI", "SpriteParts", "ui_reignbeta_shared", "reign_modern_portrait_rectangle_overlay.png");
			bool opaqueRectangleAperturePlateValid = VerificationOpaquePortraitAperturePlateValid(
				rectangleOverlayPath, 512, 768,
				out int rectangleOverlayTransparentPixels,
				out int rectangleOverlayVisiblePixels,
				out int rectangleOverlayLightNeutralPixels,
				out int rectangleOverlayHiddenRgbPixels);
			bool gameMenuPartyRectangularPlateValid = gameMenuPartyPatchMarkup.Contains("Id=\"ReignGameMenuPartyPortraitLayer\"", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.Contains("Id=\"ReignGameMenuPartyPortrait\"", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.Contains("ClipContents=\"true\" DoNotAcceptEvents=\"true\"", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.Contains("Type=\"ReignBeta.UI.Widgets.ReignPortraitWidget\"", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.Contains("TargetAspect=\"1.3764706\" UsePartyThumbnail=\"true\"", StringComparison.Ordinal)
				&& !gameMenuPartyPatchMarkup.Contains("SuggestedWidth=\"91\" SuggestedHeight=\"91\"", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.Contains("Id=\"ReignGameMenuPartyPortraitAperturePlate\"", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.Contains("Sprite=\"reign_modern_portrait_rectangle_overlay\" DoNotAcceptEvents=\"true\"", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.IndexOf("Id=\"ReignGameMenuPartyPortraitAperturePlate\"", StringComparison.Ordinal) > gameMenuPartyPatchMarkup.IndexOf("Id=\"ReignGameMenuPartyPortrait\"", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.Contains("public override int Index => 3;", StringComparison.Ordinal)
				&& !gameMenuPartyPatchMarkup.Contains("Command.", StringComparison.Ordinal)
				&& !gameMenuPartyPatchMarkup.Contains("UseEllipseMask", StringComparison.Ordinal)
				&& !gameMenuPartyPatchMarkup.Contains("BlankWhiteSquare", StringComparison.Ordinal)
				&& !gameMenuPartyPatchMarkup.Contains("reign_modern_portrait_circle_overlay", StringComparison.Ordinal)
				&& !gameMenuPartyPatchMarkup.Contains("reign_modern_portrait_oval_overlay", StringComparison.Ordinal)
				&& gameMenuPartyPatchMarkup.Contains("reign_modern_portrait_rectangle_overlay", StringComparison.Ordinal);
			bool conversationRectangularPortraitsValid = conversationNpcPortraitBlock.Contains("SuggestedWidth=\"184\" SuggestedHeight=\"240\"", StringComparison.Ordinal)
				&& conversationPlayerPortraitBlock.Contains("SuggestedWidth=\"184\" SuggestedHeight=\"240\"", StringComparison.Ordinal)
				&& conversationNpcPortraitBlock.Contains("HorizontalAlignment=\"Left\" VerticalAlignment=\"Bottom\"", StringComparison.Ordinal)
				&& conversationPlayerPortraitBlock.Contains("HorizontalAlignment=\"Right\" VerticalAlignment=\"Bottom\"", StringComparison.Ordinal)
				&& conversationNpcPortraitBlock.Contains("MarginLeft=\"20\" MarginBottom=\"60\"", StringComparison.Ordinal)
				&& conversationPlayerPortraitBlock.Contains("MarginRight=\"16\" MarginBottom=\"60\"", StringComparison.Ordinal)
				&& conversationNpcPortraitBlock.Contains("ClipContents=\"true\" DoNotPassEventsToChildren=\"true\"", StringComparison.Ordinal)
				&& conversationPlayerPortraitBlock.Contains("ClipContents=\"true\" DoNotPassEventsToChildren=\"true\"", StringComparison.Ordinal)
				&& conversationNpcPortraitBlock.Contains("<ImageIdentifierWidget Id=\"AIPortraitsNpcPortrait\"", StringComparison.Ordinal)
				&& conversationPlayerPortraitBlock.Contains("<ImageIdentifierWidget Id=\"AIPortraitsPlayerPortrait\"", StringComparison.Ordinal)
				&& conversationNpcPortraitBlock.Contains("HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\"", StringComparison.Ordinal)
				&& conversationPlayerPortraitBlock.Contains("HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\"", StringComparison.Ordinal)
				&& conversationNpcPortraitBlock.Contains("Sprite=\"reign_modern_portrait_rectangle_overlay\"", StringComparison.Ordinal)
				&& conversationPlayerPortraitBlock.Contains("Sprite=\"reign_modern_portrait_rectangle_overlay\"", StringComparison.Ordinal)
				&& conversationNpcPortraitBlock.IndexOf("Sprite=\"reign_modern_portrait_rectangle_overlay\"", StringComparison.Ordinal) > conversationNpcPortraitBlock.IndexOf("Id=\"AIPortraitsNpcPortrait\"", StringComparison.Ordinal)
				&& conversationPlayerPortraitBlock.IndexOf("Sprite=\"reign_modern_portrait_rectangle_overlay\"", StringComparison.Ordinal) > conversationPlayerPortraitBlock.IndexOf("Id=\"AIPortraitsPlayerPortrait\"", StringComparison.Ordinal)
				&& !conversationNpcPortraitBlock.Contains("AIPortraitsNpcPortraitAperture", StringComparison.Ordinal)
				&& !conversationPlayerPortraitBlock.Contains("AIPortraitsPlayerPortraitAperture", StringComparison.Ordinal)
				&& !conversationNpcPortraitBlock.Contains("BlankWhiteSquare", StringComparison.Ordinal)
				&& !conversationPlayerPortraitBlock.Contains("BlankWhiteSquare", StringComparison.Ordinal)
				&& !conversationNpcPortraitBlock.Contains("reign_modern_portrait_circle_overlay", StringComparison.Ordinal)
				&& !conversationNpcPortraitBlock.Contains("reign_modern_portrait_oval_overlay", StringComparison.Ordinal)
				&& !conversationPlayerPortraitBlock.Contains("reign_modern_portrait_circle_overlay", StringComparison.Ordinal)
				&& !conversationPlayerPortraitBlock.Contains("reign_modern_portrait_oval_overlay", StringComparison.Ordinal);
			bool conversationRectangularScenesValid = conversationMemorySceneBlock.Contains("BlankWhiteSquare", StringComparison.Ordinal)
				&& conversationMemorySceneBlock.Contains("Sprite=\"reign_modern_portrait_rectangle_overlay\"", StringComparison.Ordinal)
				&& conversationZoomSceneBlock.Contains("<ImageIdentifierWidget Id=\"AIPortraitsZoomPortrait\"", StringComparison.Ordinal)
				&& conversationZoomSceneBlock.Contains("HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\" ClipContents=\"true\"", StringComparison.Ordinal)
				&& conversationZoomSceneBlock.Contains("Sprite=\"reign_modern_portrait_rectangle_overlay\"", StringComparison.Ordinal)
				&& conversationZoomSceneBlock.IndexOf("Sprite=\"reign_modern_portrait_rectangle_overlay\"", StringComparison.Ordinal) > conversationZoomSceneBlock.IndexOf("Id=\"AIPortraitsZoomPortrait\"", StringComparison.Ordinal)
				&& Regex.Matches(conversationZoomSceneBlock, "BlankWhiteSquare").Count == 1
				&& !conversationZoomSceneBlock.Contains("AIPortraitsZoomPortraitAperture", StringComparison.Ordinal)
				&& !conversationZoomSceneBlock.Contains("Color=\"#10100FFF\"", StringComparison.Ordinal)
				&& !conversationZoomSceneBlock.Contains("reign_modern_portrait_oval_overlay", StringComparison.Ordinal);
			string individualTranscriptBlock = VerificationSourceSlice(
				individualChatPrefabText, "<ListPanel Id=\"ReignChatList\"", "</ReignAutoScrollPanel>");
			string individualZoomBlock = VerificationSourceSlice(
				individualChatPrefabText, "Id=\"ReignChatZoomBackdrop\"", "Id=\"ReignPregnancyWarningLayer\"");
			XmlDocument individualChatDocument = TryParseVerificationXml(individualChatPrefabText);
			XmlElement individualChatBackground = FindVerificationXmlElementById(individualChatDocument, "ReignIndividualChatBackground");
			XmlElement individualPlayerPortraitClip = FindVerificationXmlElementById(individualChatDocument, "ReignChatPlayerPortraitClip");
			XmlElement individualNpcPortraitClip = FindVerificationXmlElementById(individualChatDocument, "ReignChatNpcPortraitClip");
			XmlElement individualPlayerPortrait = FindVerificationXmlElementById(individualChatDocument, "ReignChatPlayerPortrait");
			XmlElement individualNpcPortrait = FindVerificationXmlElementById(individualChatDocument, "ReignChatNpcPortrait");
			XmlElement individualChatShell = FindVerificationXmlElementById(individualChatDocument, "ReignIndividualChatShell");
			XmlElement individualPlayerButton = individualPlayerPortraitClip?.ParentNode?.ParentNode as XmlElement;
			XmlElement individualNpcButton = individualNpcPortraitClip?.ParentNode?.ParentNode as XmlElement;
			XmlElement individualChatSurfaceChildren = individualChatShell?.ParentNode as XmlElement;
			XmlElement individualZoomPortrait = FindVerificationXmlElementById(individualChatDocument, "ReignChatZoomPortrait");
			XmlElement individualZoomFrameChildren = individualZoomPortrait?.ParentNode as XmlElement;
			XmlElement individualZoomFrame = individualZoomFrameChildren?.ParentNode as XmlElement;
			XmlElement individualZoomPlate = individualZoomFrameChildren?.SelectSingleNode(
				"./ImageWidget[@Sprite='reign_modern_portrait_rectangle_overlay']") as XmlElement;
			string individualChatShellPath = Path.Combine(clientRoot, "GUI", "SpriteParts", "ui_reignbeta_individual", "reign_individual_chat_modern_shell.png");
			bool individualChatShellAlphaValid = VerificationIndividualChatShellAperturesValid(
				individualChatShellPath,
				out int individualChatShellTransparentPixels,
				out int individualChatShellPartialPixels,
				out int individualChatShellLowAlphaOutsidePixels,
				out int individualChatShellNonDarkEdgePixels);
			bool individualChatHeaderPortraitsValid = individualChatDocument?.SelectNodes("//*[@Id='ReignIndividualChatShell']")?.Count == 1
				&& individualChatShellAlphaValid
				&& individualChatSurfaceChildren != null
				&& individualChatBackground == null
				&& individualPlayerButton != null
				&& individualNpcButton != null
				&& individualPlayerPortraitClip != null
				&& individualNpcPortraitClip != null
				&& individualPlayerPortrait != null
				&& individualNpcPortrait != null
				&& ReferenceEquals(individualPlayerButton.ParentNode, individualChatSurfaceChildren)
				&& ReferenceEquals(individualNpcButton.ParentNode, individualChatSurfaceChildren)
				&& VerificationXmlChildElementIndex(individualChatSurfaceChildren, individualPlayerButton) == 0
				&& VerificationXmlChildElementIndex(individualChatSurfaceChildren, individualNpcButton) == 1
				&& VerificationXmlChildElementIndex(individualChatSurfaceChildren, individualChatShell) == 2
				&& VerificationXmlAttributeEquals(individualChatShell, "Sprite", "reign_individual_chat_modern_shell")
				&& VerificationXmlAttributeEquals(individualChatShell, "DoNotAcceptEvents", "true")
				&& VerificationXmlAttributeEquals(individualChatShell, "WidthSizePolicy", "StretchToParent")
				&& VerificationXmlAttributeEquals(individualChatShell, "HeightSizePolicy", "StretchToParent")
				&& VerificationXmlAttributeEquals(individualPlayerButton, "SuggestedWidth", "230")
				&& VerificationXmlAttributeEquals(individualPlayerButton, "SuggestedHeight", "330")
				&& VerificationXmlAttributeEquals(individualPlayerButton, "MarginLeft", "94")
				&& VerificationXmlAttributeEquals(individualPlayerButton, "MarginTop", "47")
				&& VerificationXmlAttributeEquals(individualPlayerButton, "ClipContents", "true")
				&& VerificationXmlAttributeEquals(individualPlayerButton, "Command.Click", "ExecuteTogglePlayerPortraitZoom")
				&& VerificationXmlAttributeEquals(individualNpcButton, "SuggestedWidth", "230")
				&& VerificationXmlAttributeEquals(individualNpcButton, "SuggestedHeight", "330")
				&& VerificationXmlAttributeEquals(individualNpcButton, "MarginRight", "109")
				&& VerificationXmlAttributeEquals(individualNpcButton, "MarginTop", "47")
				&& VerificationXmlAttributeEquals(individualNpcButton, "ClipContents", "true")
				&& VerificationXmlAttributeEquals(individualNpcButton, "Command.Click", "ExecuteToggleNpcPortraitZoom")
				&& VerificationXmlAttributeEquals(individualPlayerPortraitClip, "SuggestedWidth", "210")
				&& VerificationXmlAttributeEquals(individualPlayerPortraitClip, "SuggestedHeight", "310")
				&& VerificationXmlAttributeEquals(individualPlayerPortraitClip, "MarginLeft", "10")
				&& VerificationXmlAttributeEquals(individualPlayerPortraitClip, "MarginTop", "10")
				&& VerificationXmlAttributeEquals(individualPlayerPortraitClip, "ClipContents", "true")
				&& VerificationXmlAttributeEquals(individualNpcPortraitClip, "SuggestedWidth", "210")
				&& VerificationXmlAttributeEquals(individualNpcPortraitClip, "SuggestedHeight", "310")
				&& VerificationXmlAttributeEquals(individualNpcPortraitClip, "MarginLeft", "10")
				&& VerificationXmlAttributeEquals(individualNpcPortraitClip, "MarginTop", "10")
				&& VerificationXmlAttributeEquals(individualNpcPortraitClip, "ClipContents", "true")
				&& VerificationXmlAttributeEquals(individualPlayerPortrait, "SuggestedWidth", "@PlayerPortraitCropImageWidth")
				&& VerificationXmlAttributeEquals(individualPlayerPortrait, "SuggestedHeight", "@PlayerPortraitCropImageHeight")
				&& VerificationXmlAttributeEquals(individualPlayerPortrait, "HorizontalAlignment", "Center")
				&& VerificationXmlAttributeEquals(individualPlayerPortrait, "VerticalAlignment", "Center")
				&& VerificationXmlAttributeEquals(individualPlayerPortrait, "PositionYOffset", "6")
				&& VerificationXmlAttributeEquals(individualNpcPortrait, "SuggestedWidth", "@NpcPortraitCropImageWidth")
				&& VerificationXmlAttributeEquals(individualNpcPortrait, "SuggestedHeight", "@NpcPortraitCropImageHeight")
				&& VerificationXmlAttributeEquals(individualNpcPortrait, "HorizontalAlignment", "Center")
				&& VerificationXmlAttributeEquals(individualNpcPortrait, "VerticalAlignment", "Center")
				&& VerificationXmlAttributeEquals(individualNpcPortrait, "PositionYOffset", "6")
				&& individualChatViewModelText.Contains("HeaderPortraitApertureWidth = 210f", StringComparison.Ordinal)
				&& individualChatViewModelText.Contains("HeaderPortraitApertureHeight = 310f", StringComparison.Ordinal)
				&& individualChatViewModelText.Contains("HeaderPortraitCoverOverscan = 1.04f", StringComparison.Ordinal)
				&& individualChatViewModelText.Contains("float apertureAspect = HeaderPortraitApertureWidth / HeaderPortraitApertureHeight", StringComparison.Ordinal)
				&& !individualChatPrefabText.Contains("ReignChatPlayerPortraitFrame", StringComparison.Ordinal)
				&& !individualChatPrefabText.Contains("ReignChatNpcPortraitFrame", StringComparison.Ordinal)
				&& !individualChatPrefabText.Contains("reign_individual_chat_player_portrait_mask", StringComparison.Ordinal)
				&& !individualChatPrefabText.Contains("reign_individual_chat_npc_portrait_mask", StringComparison.Ordinal)
				&& !individualChatPrefabText.Contains("ReignAspectMaskedTextureWidget", StringComparison.Ordinal)
				&& !individualChatPrefabText.Contains("UseEllipseMask", StringComparison.Ordinal);
			bool individualChatZoomRectangleValid = individualZoomFrame != null
				&& individualZoomFrameChildren != null
				&& individualZoomPortrait != null
				&& individualZoomPlate != null
				&& string.Equals(individualZoomFrame.Name, "Widget", StringComparison.Ordinal)
				&& string.Equals(individualZoomFrameChildren.Name, "Children", StringComparison.Ordinal)
				&& (individualZoomFrameChildren.SelectNodes("./*")?.Count ?? 0) == 2
				&& VerificationXmlAttributeEquals(individualZoomFrame, "WidthSizePolicy", "Fixed")
				&& VerificationXmlAttributeEquals(individualZoomFrame, "HeightSizePolicy", "Fixed")
				&& VerificationXmlAttributeEquals(individualZoomFrame, "SuggestedWidth", "@ZoomFrameWidth")
				&& VerificationXmlAttributeEquals(individualZoomFrame, "SuggestedHeight", "@ZoomFrameHeight")
				&& VerificationXmlAttributeEquals(individualZoomFrame, "HorizontalAlignment", "Center")
				&& VerificationXmlAttributeEquals(individualZoomFrame, "VerticalAlignment", "Center")
				&& VerificationXmlAttributeEquals(individualZoomFrame, "ClipContents", "true")
				&& !individualZoomFrame.HasAttribute("Sprite")
				&& !individualZoomFrame.HasAttribute("Color")
				&& !individualZoomFrame.HasAttribute("AlphaFactor")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "WidthSizePolicy", "Fixed")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "HeightSizePolicy", "Fixed")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "SuggestedWidth", "@ZoomPortraitImageWidth")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "SuggestedHeight", "@ZoomPortraitImageHeight")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "HorizontalAlignment", "Center")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "VerticalAlignment", "Center")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "TextureProviderName", "@ZoomPortraitTextureProviderName")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "AdditionalArgs", "@ZoomPortraitAdditionalArgs")
				&& VerificationXmlAttributeEquals(individualZoomPortrait, "ImageId", "@ZoomPortraitId")
				&& !individualZoomPortrait.HasAttribute("Sprite")
				&& !individualZoomPortrait.HasAttribute("Color")
				&& !individualZoomPortrait.HasAttribute("AlphaFactor")
				&& VerificationXmlAttributeEquals(individualZoomPlate, "WidthSizePolicy", "StretchToParent")
				&& VerificationXmlAttributeEquals(individualZoomPlate, "HeightSizePolicy", "StretchToParent")
				&& VerificationXmlAttributeEquals(individualZoomPlate, "DoNotAcceptEvents", "true")
				&& VerificationXmlChildElementIndex(individualZoomFrameChildren, individualZoomPlate)
					> VerificationXmlChildElementIndex(individualZoomFrameChildren, individualZoomPortrait)
				&& !individualZoomBlock.Contains("ReignAspectMaskedTextureWidget", StringComparison.Ordinal)
				&& !individualZoomBlock.Contains("UseEllipseMask", StringComparison.Ordinal)
				&& !individualZoomBlock.Contains("reign_individual_chat_zoom_oval_mask", StringComparison.Ordinal)
				&& !individualZoomBlock.Contains("reign_modern_portrait_circle_overlay", StringComparison.Ordinal)
				&& !individualZoomBlock.Contains("reign_modern_portrait_oval_overlay", StringComparison.Ordinal);
			bool individualChatTransparentTranscriptValid = individualTranscriptBlock.Contains("IsVisible=\"@IsPlayerLine\"", StringComparison.Ordinal)
				&& individualTranscriptBlock.Contains("IsVisible=\"@IsNonPlayerLine\"", StringComparison.Ordinal)
				&& VerificationTranscriptBackingsValid(FindVerificationXmlElementById(individualChatDocument, "ReignChatList"));
			bool nativeModernPortraitFramesValid = gameMenuPartyRectangularPlateValid
				&& conversationRectangularPortraitsValid
				&& conversationCoverGeometryValid
				&& conversationZoomGeometryValid
				&& opaqueRectangleAperturePlateValid
				&& conversationRectangularScenesValid
				&& individualChatHeaderPortraitsValid
				&& individualChatZoomRectangleValid
				&& individualChatTransparentTranscriptValid;
			AddVerificationCheck(checks, "contracts.native_modern_portrait_frames", "ui_contracts", nativeModernPortraitFramesValid,
				nativeModernPortraitFramesValid
					? "Native game-menu party thumbnails and SPConversation side/full-body portraits remain centered rectangles beneath topmost opaque rectangular aperture plates; standalone Individual Chat keeps untouched header sources beneath one event-transparent two-oval shell and a rectangular full-body zoom while transcript text floats over marble."
					: "A native thumbnail or conversation portrait can escape or misorder its rectangular plate, standalone Individual Chat can pre-cut a header source, restore retired local masks or an oval full-body zoom, misorder its integrated shell, or restore a gray transcript backing.",
				new Dictionary<string, object>
				{
					["gameMenuPartyPatch"] = gameMenuPartyPatchPath,
					["conversationPatch"] = conversationPortraitPatchPath,
					["conversationMixin"] = conversationPortraitMixinPath,
					["individualChatPrefab"] = individualChatPrefabPath,
					["individualChatShell"] = individualChatShellPath,
					["individualChatShellAlphaValid"] = individualChatShellAlphaValid,
					["individualChatShellTransparentPixels"] = individualChatShellTransparentPixels,
					["individualChatShellPartialPixels"] = individualChatShellPartialPixels,
					["individualChatShellLowAlphaOutsidePixels"] = individualChatShellLowAlphaOutsidePixels,
					["individualChatShellNonDarkEdgePixels"] = individualChatShellNonDarkEdgePixels,
					["rectangleOverlay"] = rectangleOverlayPath,
					["gameMenuRectangularPlateValid"] = gameMenuPartyRectangularPlateValid,
					["conversationRectanglesValid"] = conversationRectangularPortraitsValid,
					["conversationCoverGeometryValid"] = conversationCoverGeometryValid,
					["conversationZoomGeometryValid"] = conversationZoomGeometryValid,
					["opaqueRectangleAperturePlateValid"] = opaqueRectangleAperturePlateValid,
					["rectangleOverlayTransparentPixels"] = rectangleOverlayTransparentPixels,
					["rectangleOverlayVisiblePixels"] = rectangleOverlayVisiblePixels,
					["rectangleOverlayLightNeutralPixels"] = rectangleOverlayLightNeutralPixels,
					["rectangleOverlayHiddenRgbPixels"] = rectangleOverlayHiddenRgbPixels,
					["rectangularScenesValid"] = conversationRectangularScenesValid,
					["individualChatHeaderPortraitsValid"] = individualChatHeaderPortraitsValid,
					["individualChatZoomRectangleValid"] = individualChatZoomRectangleValid,
					["individualChatTransparentTranscriptValid"] = individualChatTransparentTranscriptValid
				});

			bool questMemoryBookModernStyleValid = questMemoryBookPatchMarkup.Contains("Text=\"MEMORY BOOK\"", StringComparison.Ordinal)
				&& questMemoryBookPatchMarkup.Contains("Color=\"#171717FF\"", StringComparison.Ordinal)
				&& questMemoryBookPatchMarkup.Contains("Sprite=\"gold_frame_9\" Color=\"#7E6A4DFF\"", StringComparison.Ordinal)
				&& questMemoryBookPatchMarkup.Contains("Brush=\"Info.Text\" Brush.Font=\"Galahad\" Brush.FontSize=\"15\" Brush.FontColor=\"#C5AC83FF\"", StringComparison.Ordinal)
				&& !questMemoryBookPatchMarkup.Contains("Text=\"Memory Book\"", StringComparison.Ordinal);
			AddVerificationCheck(checks, "contracts.quest_memory_book_modern_style", "ui_contracts", questMemoryBookModernStyleValid,
				questMemoryBookModernStyleValid
					? "The native Quests memory-book button uses the approved uppercase Galahad label, charcoal surface, antique-gold frame, and bright-gold semantic text color."
					: "The native Quests memory-book button has drifted from the approved typography or frozen modern palette.",
				new Dictionary<string, object> { ["questMemoryBookPatch"] = questMemoryBookPatchPath });

			bool portraitRenameFallbackValid = portraitCacheText.Contains("TryGetSeedPortraitPathByIdentity")
				&& portraitCacheText.Contains("ExtractParenthesizedId(Path.GetFileName(folder))")
				&& portraitCacheText.Contains("_seedPortraitPathByIdentity")
				&& portraitCacheText.Contains("requireCustom: true");
			AddVerificationCheck(checks, "contracts.portrait_rename_stable_id_fallback", "portraits_images",
				portraitRenameFallbackValid,
				portraitRenameFallbackValid
					? "Renamed heroes recover existing shared portraits through their stable Bannerlord id, while custom portraits retain precedence."
					: "Shared portrait lookup still depends exclusively on mutable display-name cache folders.", null);
			bool playerPortraitCampaignScopeValid = portraitCacheText.Contains("IsCampaignSpecificPlayerIdentity")
				&& portraitCacheText.Contains("main_hero")
				&& portraitCacheText.Contains("&& TryGetSeedPortraitPath(id, requireCustom: false, out path)");
			AddVerificationCheck(checks, "contracts.player_portrait_campaign_scope", "portraits_images",
				playerPortraitCampaignScopeValid,
				playerPortraitCampaignScopeValid
					? "The stable main_hero identity can use campaign-local portraits but never inherits another campaign's shared player portrait."
					: "Player portrait lookup can still fall through to the cross-campaign shared seed cache.", null);

            bool stepRemoved = portraitServerText.IndexOf("GenerateNanoGptStep", StringComparison.OrdinalIgnoreCase) < 0
                && portraitClientTextScoped.IndexOf("GenerateStepImageEdit", StringComparison.OrdinalIgnoreCase) < 0
                && controlCenterSource.IndexOf("<option value='step-image-edit-2'>", StringComparison.OrdinalIgnoreCase) < 0
                && controlCenterSource.Contains("NormalizePortraitImageSettings")
                && controlCenterSource.Contains("foreach (string prefix in PortraitsService.ImageProfilePrefixes)")
                && controlCenterSource.Contains("settings[modelKey] = \"gpt-image-1.5\"");
            AddVerificationCheck(checks, "contracts.step_image_edit_removed", "portraits_images", stepRemoved,
                stepRemoved ? "Step Image Edit 2 adapters and UI selection are removed; saved Step settings migrate to gpt-image-1.5." : "Step Image Edit 2 remains reachable or its settings migration is missing.", null);

			string pngReencodePath = VerificationSourceLocator.ResolveUnique(Path.Combine(root, "ReignServer", "shared", "Reign.Shared.Source"), "PngReencode.cs", "Portraits");
			string pngReencodeText = File.Exists(pngReencodePath) ? File.ReadAllText(pngReencodePath) : "";
			string pngEncoderPath = VerificationSourceLocator.ResolveUnique(Path.Combine(root, "ReignServer", "shared", "Reign.Shared.Source"), "PngEncoder.cs", "Portraits");
			string pngEncoderText = File.Exists(pngEncoderPath) ? File.ReadAllText(pngEncoderPath) : "";
			string captureServiceText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			bool imageEditSourceValid = pngReencodeText.Contains("ImageEditMinimumDimension = 384")
				&& pngReencodeText.Contains("ImageEditMaximumDimension = 5000")
				&& pngReencodeText.Contains("ImageEditMaximumBytes = 10 * 1024 * 1024")
				&& pngReencodeText.Contains("NormalizeImageEditSource")
				&& pngEncoderText.Contains("EncodeRgb")
				&& captureServiceText.Contains("PngReencode.NormalizeImageEditSource(colorFixed)")
				&& serverClientText.Contains("PngReencode.NormalizeImageEditSource(sourceImagePng)");
			AddVerificationCheck(checks, "contracts.portrait_source_image_edit_compatibility", "portraits_images", imageEditSourceValid,
				imageEditSourceValid ? "Portrait sources are opaque RGB PNGs, 384-5000 pixels on both axes, and below the 10 MB image-edit limit; legacy sources are normalized before upload." : "Portrait source normalization does not satisfy the image-edit input contract.", null);

            string nativePortraitSourcePath = VerificationSourceLocator.ResolveUnique(serverRoot, "NativePortraitSourceGeneration.cs", "src");
            string nativePortraitSourceText = File.Exists(nativePortraitSourcePath) ? File.ReadAllText(nativePortraitSourcePath) : "";
            string nativeGeneratorRoot = Path.Combine(root, "ReignServer", "tools", "portrait-generator");
            string nativeGeneratorAppPath = VerificationSourceLocator.ResolveUnique(nativeGeneratorRoot, "App.xaml.cs");
            string nativeGeneratorAppText = File.Exists(nativeGeneratorAppPath) ? File.ReadAllText(nativeGeneratorAppPath) : "";
            string nativeGeneratorCatalogPath = VerificationSourceLocator.ResolveUnique(nativeGeneratorRoot, "ReignCharacterCatalog.cs");
            string nativeGeneratorCatalogText = File.Exists(nativeGeneratorCatalogPath) ? File.ReadAllText(nativeGeneratorCatalogPath) : "";
            string serverProjectContractPath = Path.Combine(serverRoot, "ReignServer.csproj");
            string serverProjectContractText = File.Exists(serverProjectContractPath) ? File.ReadAllText(serverProjectContractPath) : "";
            string clientProjectContractPath = Path.Combine(clientRoot, "ReignBeta.csproj");
            string clientProjectContractText = File.Exists(clientProjectContractPath) ? File.ReadAllText(clientProjectContractPath) : "";
            string sharedCompositionContractPath = Path.Combine(root, "ReignServer", "shared", "Reign.Shared.Source", "Core", "ReignPortraitDerivativeCore.cs");
            string sharedCompositionContractText = File.Exists(sharedCompositionContractPath) ? File.ReadAllText(sharedCompositionContractPath) : "";
            bool sharedPortraitCompositionValid = nativePortraitSourceText.Contains("return PortraitDerivativeCore.PortraitCompositionError(focus);")
                && portraitCacheText.Contains("PortraitDerivativeCore.PortraitCompositionError(product.FaceFocus)")
                && sharedCompositionContractText.Contains("focus.Height < 0.08d || focus.Height > 0.18d")
                && sharedCompositionContractText.Contains("focus.Y < 0.035d || focus.Y > 0.18d")
                && sharedCompositionContractText.Contains("centerX < 0.35d || centerX > 0.65d")
                && sharedCompositionContractText.Contains("focus.CandidateCount != 1")
                && sharedCompositionContractText.Contains("!IsValidFocus(focus) || double.IsInfinity(focus.Confidence)")
                && serverProjectContractText.Replace('\\', '/').Contains("Compile Include=\"shared/Reign.Shared.Source/**/*.cs\"")
                && clientProjectContractText.Replace('\\', '/').Contains("Compile Include=\"$(ReignServerRoot)/shared/Reign.Shared.Source/**/*.cs\"");
            bool nativePortraitPipelineValid = nativePortraitSourceText.Contains("NativePortraitRenderContract = \"ai_source_wan_portrait_v5\"")
                && nativePortraitSourceText.Contains("NativePortraitSourceWidth = 768")
                && nativePortraitSourceText.Contains("NativePortraitSourceHeight = 1024")
                && nativePortraitSourceText.Contains("NormalizeAndValidateGeneratedPortraitProduct")
                && sharedPortraitCompositionValid
                && nativePortraitSourceText.Contains("PortraitCompositionError(focus)")
                && nativePortraitSourceText.Contains("--character-snapshot", StringComparison.Ordinal)
                && !nativePortraitSourceText.Contains("supplied_contract_fallback", StringComparison.Ordinal)
                && portraitServerText.Contains("ResolvePortraitGenerationSource(settings, payload, sourceImage", StringComparison.Ordinal)
                && portraitServerText.Contains("ApplyPortraitProductPromptContract(BuildPortraitPrompt(payload, clientPrompt, !adultClothingEdit))", StringComparison.Ordinal)
                && portraitServerText.Contains("BuildPortraitPhysiqueEvidence(", StringComparison.Ordinal)
                && portraitServerText.Contains("IsFemalePortraitSubject(payload)", StringComparison.Ordinal)
                && nativeGeneratorAppText.Contains("effectiveBodyProperties", StringComparison.Ordinal)
                && nativePortraitSourceText.Contains("ValidateNativePhysique", StringComparison.Ordinal)
                && portraitServerText.Contains("call.ImageBytes = normalizedPortrait", StringComparison.Ordinal)
                && nativeGeneratorAppText.Contains("--reign-render-portrait-source", StringComparison.Ordinal)
                && nativeGeneratorAppText.Contains("--reign-data-root", StringComparison.Ordinal)
                && nativeGeneratorAppText.Contains("NativeEngineRenderService", StringComparison.Ordinal)
                && nativeGeneratorCatalogText.Contains("FindCampaign(moduleRoot, requestedCampaignId, reignDataRoot)", StringComparison.Ordinal)
                && nativePortraitSourceText.Contains("AppendProcessArgument(arguments, \"--reign-data-root\", NativeGeneratorPath(Program.DataDir))", StringComparison.Ordinal)
                && serverClientText.Contains("[\"civilianEquipment\"] = BuildPortraitCivilianEquipment(hero)", StringComparison.Ordinal)
                && serverClientText.Contains("character[\"civilianEquipment\"] as JArray", StringComparison.Ordinal)
                && clientProjectContractText.Contains("PublishBundledNativePortraitGenerator", StringComparison.Ordinal)
                && clientProjectContractText.Contains("native-portrait-generator", StringComparison.Ordinal)
                && clientProjectContractText.Contains("Bannerlord.NativePortraitRenderHost.exe", StringComparison.Ordinal);
            var backgroundPortraitAudit = PortraitsService.AuditBackgroundPortraitEntrypoints(clientRoot);
            AddVerificationCheck(checks, "contracts.background_portrait_entrypoints", "portraits_images",
                ReadBool(backgroundPortraitAudit, "ok", false),
                "Every character generation action uses the background coordinator; render widgets never initiate generation and Look actions retain screen focus.", backgroundPortraitAudit);
            AddVerificationCheck(checks, "contracts.native_portrait_product_pipeline", "portraits_images", nativePortraitPipelineValid,
                nativePortraitPipelineValid
                    ? "Portrait requests use the exact campaign's headless native identity source, enforce the provider-independent full-body product contract, normalize supported provider canvases, and ship both native executables with Reign."
                    : "The native portrait identity source, cross-model product gate, or packaged generator contract is incomplete.",
                new Dictionary<string, object>
                {
                    ["sourceContractPath"] = nativePortraitSourcePath,
                    ["sharedCompositionContractPath"] = sharedCompositionContractPath,
                    ["sharedCompositionValid"] = sharedPortraitCompositionValid,
                    ["clientProjectPath"] = clientProjectContractPath,
                    ["generatorCommandPath"] = nativeGeneratorAppPath,
                    ["generatorCatalogPath"] = nativeGeneratorCatalogPath,
                    ["serverProjectPath"] = serverProjectContractPath
                });

			byte[] engineTextureSource = AIPortraits.PngEncoder.EncodeRgba(new byte[]
			{
				201, 37, 11, 255,
				19, 83, 227, 127
			}, 2, 1);
			byte[] engineTexturePng = AIPortraits.PngReencode.ToEngineTextureFormat(engineTextureSource, 1);
			byte[] engineTextureRgba = AIPortraits.PngReencode.DecodeToRgba(engineTexturePng, out int engineTextureWidth, out int engineTextureHeight);
			bool engineTextureChannelOrderValid = engineTexturePng != null
				&& engineTexturePng.Length > 25
				&& engineTexturePng[24] == 8
				&& engineTexturePng[25] == 6
				&& engineTextureWidth == 1
				&& engineTextureHeight == 1
				&& engineTextureRgba != null
				&& engineTextureRgba.Length == 4
				&& engineTextureRgba[0] == 201
				&& engineTextureRgba[1] == 37
				&& engineTextureRgba[2] == 11
				&& engineTextureRgba[3] == 255;
			AddVerificationCheck(checks, "contracts.engine_texture_png_channel_order", "portraits_images", engineTextureChannelOrderValid,
				engineTextureChannelOrderValid
					? "Engine-bound PNG normalization retains RGBA channel order and the bounded resize path."
					: "Engine-bound PNG normalization can reverse red and blue channels or violate its resize contract.",
				new Dictionary<string, object>
				{
					["pngColorType"] = engineTexturePng != null && engineTexturePng.Length > 25 ? engineTexturePng[25] : -1,
					["width"] = engineTextureWidth,
					["height"] = engineTextureHeight
				});

			byte[] fullResolutionSourceRgba = new byte[640 * 360 * 4];
			for (int fullResolutionAlpha = 3; fullResolutionAlpha < fullResolutionSourceRgba.Length; fullResolutionAlpha += 4)
			{
				fullResolutionSourceRgba[fullResolutionAlpha] = 255;
			}
			byte[] fullResolutionSourcePng = AIPortraits.PngEncoder.EncodeRgba(fullResolutionSourceRgba, 640, 360);
			byte[] fullResolutionEnginePng = AIPortraits.PngReencode.ToEngineTextureFormat(fullResolutionSourcePng, 0);
			AIPortraits.PngReencode.DecodeToRgba(fullResolutionEnginePng, out int fullResolutionWidth, out int fullResolutionHeight);
			int boundedFileTextureCallCount = Regex.Matches(textureFactoryTextScoped, @"NormalizeForEngine\(sourceBytes,\s*448\)").Count;
			int boundedMemoryTextureCallCount = Regex.Matches(textureFactoryTextScoped, @"NormalizeForEngine\(array,\s*448\)").Count;
			bool fullResolutionCallersValid = warCouncilArtFactory.Contains("BuildCastleMapImageId", StringComparison.Ordinal)
				&& warCouncilArtFactory.Contains("BuildCastleSceneImageId", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("string textureKey = \"reign_event_art_\"", StringComparison.Ordinal)
                && warCouncilArtFactory.Contains("TextureFactory.GetOrBuildFile(textureKey, imagePath)", StringComparison.Ordinal)
				&& tavernArtTextureFactoryText.Contains("TextureFactory.GetOrBuildFile(", StringComparison.Ordinal)
				&& portraitPatchText.Contains("TextureFactory.GetOrBuildFile(cacheKey, path)", StringComparison.Ordinal);
			bool fullResolutionFileTextureValid = fullResolutionEnginePng != null
				&& fullResolutionWidth == 640
				&& fullResolutionHeight == 360
				&& textureFactoryText.Contains("NormalizeForEngine(sourceBytes)")
				&& boundedFileTextureCallCount == 0
				&& boundedMemoryTextureCallCount == 2
				&& fullResolutionCallersValid;
			AddVerificationCheck(checks, "contracts.full_resolution_file_texture_normalization", "portraits_images", fullResolutionFileTextureValid,
				fullResolutionFileTextureValid
					? "File-backed UI textures retain authored dimensions while portrait-memory textures remain independently bounded."
					: "File-backed UI texture normalization can apply the 448-pixel portrait thumbnail cap or alter authored dimensions.",
				new Dictionary<string, object>
				{
					["width"] = fullResolutionWidth,
					["height"] = fullResolutionHeight,
					["fileTextureUsesUnboundedNormalization"] = textureFactoryText.Contains("NormalizeForEngine(sourceBytes)"),
					["boundedFileTextureCallCount"] = boundedFileTextureCallCount,
					["boundedMemoryTextureCallCount"] = boundedMemoryTextureCallCount,
					["fullResolutionCallersValid"] = fullResolutionCallersValid
				});

			string serverProgramPath = VerificationSourceLocator.ResolveUnique(serverRoot, "Program.cs", "src");
			string serverProgramText = VerificationSourceLocator.ReadServerProgramAreaSourceText(serverRoot);
			// The /identity/synchronize registration lives in the Platform route file (RouteTable.cs).
			string platformRoutesPath = VerificationSourceLocator.ResolveUnique(serverRoot, "Program.PlatformRoutes.cs", "src");
			string platformRoutesText = File.Exists(platformRoutesPath) ? File.ReadAllText(platformRoutesPath) : "";
			bool portraitRosterEquipmentPersistenceValid = serverProgramText.Contains("[\"civilianEquipment\"] = CompactPortraitEquipment(character)", StringComparison.Ordinal)
				&& serverProgramText.Contains("ReadInt(existing, \"version\", 0) >= 3", StringComparison.Ordinal)
				&& serverProgramText.Contains("[\"version\"] = 3", StringComparison.Ordinal)
				&& platformRoutesText.Contains("IdentitySynchronizeWithPortraitRosterUpgradeApi(request.JsonBody)", StringComparison.Ordinal)
				&& serverProgramText.Contains("ReadInt(savedRoster, \"version\", 0) < 3", StringComparison.Ordinal);
			AddVerificationCheck(checks, "contracts.native_portrait_roster_equipment_persistence", "portraits_images", portraitRosterEquipmentPersistenceValid,
				portraitRosterEquipmentPersistenceValid
					? "Portrait roster compaction retains civilian equipment and forces pre-v3 incomplete rosters to synchronize again."
					: "Portrait roster compaction can discard civilian equipment or accept an incomplete legacy roster as current.",
				new Dictionary<string, object>
				{
					["serverProgramPath"] = serverProgramPath
				});
			bool wan25AdapterValid = portraitServerText.Contains("AtlasModelWan25ImageEdit = \"alibaba/wan-2.5/image-edit\"")
				&& portraitServerText.Contains("[\"negative_prompt\"] = wanNegativePrompt ?? \"\"")
				&& portraitServerText.Contains("[\"enable_prompt_expansion\"] = true")
				&& portraitServerText.Contains("MapToAtlasWan25Size(outputSize)")
				&& Program.ControlCenterHtml().Contains("<option value='alibaba/wan-2.5/image-edit'>");
			AddVerificationCheck(checks, "contracts.atlas_wan25_image_edit", "portraits_images", wan25AdapterValid,
				wan25AdapterValid ? "AtlasCloud Wan 2.5 image edit remains available and uses its protected images/prompt/negative-prompt/seed/size/prompt-expansion payload." : "AtlasCloud Wan 2.5 request adapter is incomplete.", null);

			string portraitSettingsText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			string portraitDebugText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			string lordScanText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
			bool lordSourceScanValid = portraitSettingsText.Contains("Start Lord Encyclopedia Source Scan")
				&& portraitSettingsText.Contains("ReignBetaDebugActions.StartLordEncyclopediaSourceScan")
				&& portraitDebugText.Contains("LordSourceExportService.Start()")
				&& lordScanText.Contains("ClanTier")
				&& lordScanText.Contains("SocialStation")
				&& lordScanText.Contains("source.png");
			AddVerificationCheck(checks, "contracts.lord_encyclopedia_source_scan", "portraits_images", lordSourceScanValid,
				lordSourceScanValid ? "The MCM can arm a full living-lord Encyclopedia source scan and records clan tier/social station beside each capture." : "Lord Encyclopedia source scan or source metadata contract is incomplete.", null);

            string calendarText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            bool calendarValid = calendarText.Contains("DaysPerYear = 126") && calendarText.Contains("DaysPerSeason = 31.5") && calendarText.Contains("native 84-day year");
            AddVerificationCheck(checks, "contracts.calendar_126", "contracts", calendarValid, calendarValid ? "126-day year and 31.5-day seasons are encoded in the production calendar prompt." : "Calendar contract is incomplete.", null);

            string saveSyncBehaviorText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            bool saveSyncFailureWarningValid = saveSyncBehaviorText.Contains("!result.Equals(\"disabled\", StringComparison.OrdinalIgnoreCase)")
                && saveSyncBehaviorText.Contains("if (successful && _registrationFailedForCurrentSave)")
                && saveSyncBehaviorText.Contains("ShowSaveSyncRegistrationFailure(saveName)")
                && saveSyncBehaviorText.Contains("bool confirmedCurrentPoint = _registrationConfirmed;")
                && saveSyncBehaviorText.Contains("_registrationOrigin.Length == 0 ? _registrationConfirmed : confirmedCurrentPoint")
                && saveSyncBehaviorText.Contains("FinalizeSavePoint(campaignId, pointId, successful, saveName ?? string.Empty,")
                && saveSyncBehaviorText.Contains("Bannerlord Reign Save Sync Deferred")
                && saveSyncBehaviorText.Contains("The local server was online")
                && saveSyncBehaviorText.Contains("InformationManager.ShowInquiry(new InquiryData(")
                && saveSyncBehaviorText.Contains("was created, but the local Reign server was offline")
                && saveSyncBehaviorText.Contains("Your Bannerlord save file itself is not damaged.");
            AddVerificationCheck(checks, "contracts.save_sync_offline_save_warning", "server_lifecycle", saveSyncFailureWarningValid,
                saveSyncFailureWarningValid ? "A successful native save with an unregistered Reign snapshot opens a modal warning; registered, disabled, and failed native saves do not." : "Save Sync offline-save warning contract is incomplete.", null);

            string popupKeyboardPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignPopupKeyboardPatches.cs");
            string popupKeyboardText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string diplomacyPopupPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignDiplomacyAnnouncementScreenManager.cs");
            string diplomacyPopupText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            string subModulePath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "SubModule.cs", "src/Modules/Platform");
            string subModuleText = VerificationSourceLocator.ReadClientSourceText(clientRoot);
            bool popupKeyboardValid = popupKeyboardText.Contains("IsReignCaller()")
                && popupKeyboardText.Contains("InformationManager.ShowInquiry")
                && popupKeyboardText.Contains("InformationManager.ShowTextInquiry")
                && popupKeyboardText.Contains("MBInformationManager.ShowMultiSelectionInquiry")
                && popupKeyboardText.Contains("InputKey.Enter")
                && popupKeyboardText.Contains("InputKey.NumpadEnter")
                && popupKeyboardText.Contains("InputKey.Escape")
                && popupKeyboardText.Contains("InvokePopupCommand(popup, \"ExecuteAffirmativeAction\")")
                && popupKeyboardText.Contains("InvokePopupCommand(popup, \"ExecuteNegativeAction\")")
                && diplomacyPopupText.Contains("Input.IsKeyReleased(InputKey.Enter)")
                && diplomacyPopupText.Contains("Input.IsKeyReleased(InputKey.NumpadEnter)")
                && subModuleText.Contains("ReignPopupKeyboardPatches.Apply()")
                && subModuleText.Contains("ReignPopupKeyboardPatches.Unapply()");
            AddVerificationCheck(checks, "contracts.reign_popup_keyboard_routing", "interaction_architecture", popupKeyboardValid,
                popupKeyboardValid
                    ? "Reign inquiries route Enter/Numpad Enter to affirmative actions and Escape to cancel or acknowledgement, while the custom diplomacy notice accepts the same physical keys."
                    : "Reign popup Enter/Escape routing or its lifecycle registration is incomplete.",
                new Dictionary<string, object>
                {
                    ["keyboardPolicyPath"] = popupKeyboardPath,
                    ["diplomacyPopupPath"] = diplomacyPopupPath,
                    ["subModulePath"] = subModulePath
                });

            string subModule = Path.Combine(clientRoot, "SubModule.xml");
            string clientProject = Directory.GetFiles(clientRoot, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault() ?? "";
            string serverProject = Path.Combine(serverRoot, "ReignServer.csproj");
            AddVerificationCheck(checks, "contracts.projects", "build", File.Exists(subModule) && File.Exists(clientProject) && File.Exists(serverProject), "Client module, client project, and server project are present.", new Dictionary<string, object> { ["clientProject"] = clientProject, ["serverProject"] = serverProject });

            string canonicalClientAssembly = Environment.GetEnvironmentVariable("REIGN_VERIFICATION_CLIENT_ASSEMBLY") ?? "";
            string clientAssembly = string.IsNullOrWhiteSpace(canonicalClientAssembly)
                ? Path.Combine(clientRoot, "bin", "Win64_Shipping_Client", "ReignBeta.dll")
                : Path.GetFullPath(canonicalClientAssembly);
            // The isolated CLI runs from <validation-run>/server/out while its
            // packaged source contract tree deliberately excludes build outputs.
            // Prefer the sibling artifact from that exact run, never a newer build.
            if (!File.Exists(clientAssembly) && string.IsNullOrWhiteSpace(canonicalClientAssembly))
            {
                string exactRunRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", ".."));
                string exactRunReport = Path.Combine(exactRunRoot, "validation-report.json");
                string exactRunClient = Path.Combine(exactRunRoot, "client", "out", "ReignBeta.dll");
                if (File.Exists(exactRunReport) && File.Exists(exactRunClient)) clientAssembly = exactRunClient;
            }
            if (!File.Exists(clientAssembly) && string.IsNullOrWhiteSpace(canonicalClientAssembly))
            {
                string newestCustomClientAssembly = Directory.Exists(Path.Combine(clientRoot, ".codex-build"))
                    ? Directory.GetFiles(Path.Combine(clientRoot, ".codex-build"), "ReignBeta.dll", SearchOption.AllDirectories)
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault()
                    : null;
                if (!string.IsNullOrWhiteSpace(newestCustomClientAssembly))
                    clientAssembly = newestCustomClientAssembly;
            }
            if (!File.Exists(clientAssembly) && string.IsNullOrWhiteSpace(canonicalClientAssembly))
            {
                string installedModuleRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", ".."));
                string installedClientAssembly = Path.Combine(installedModuleRoot, "bin", "Win64_Shipping_Client", "ReignBeta.dll");
                if (File.Exists(installedClientAssembly))
                    clientAssembly = installedClientAssembly;
            }
            string serverAssembly = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ReignServer.dll");
            AddVerificationCheck(checks, "contracts.build_artifacts", "build", File.Exists(clientAssembly) && File.Exists(serverAssembly), "Client and server build artifacts are present.", new Dictionary<string, object> { ["clientAssembly"] = clientAssembly, ["serverAssembly"] = serverAssembly });

            RunPromptSizeContract(checks);

            string programSource = VerificationSourceLocator.ResolveUnique(serverRoot, "Program.cs", "src");
            string programText = VerificationSourceLocator.ReadServerProgramAreaSourceText(serverRoot);
            // Exact routes come from the registered route table (RouteTable.cs), not from the router's source text.
            int routeCount = Program.ServerRoutes.Value.Routes
                .Count(route => route.Match == Program.RouteMatch.Exact && route.Path.Length > 1
                    && !route.Path.StartsWith("/court/", StringComparison.OrdinalIgnoreCase));
            AddVerificationCheck(checks, "contracts.http_routes", "server_lifecycle", routeCount >= 60, "Discovered " + routeCount + " exact HTTP route handlers.", new Dictionary<string, object> { ["routeCount"] = routeCount });

            string saveText = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignBetaSaveDefiner");
            int saveTypeCount = Regex.Matches(saveText, "(?:AddClassDefinition|ConstructContainerDefinition)[^\\r\\n]*")
                .Cast<Match>()
                .Count(match => !IsExcludedCourtVerificationArtifact(match.Value));
            AddVerificationCheck(checks, "contracts.save_types", "persistence", saveTypeCount >= 5, "Discovered " + saveTypeCount + " save type/container registrations.", new Dictionary<string, object> { ["saveTypeCount"] = saveTypeCount });

            string characterBehaviorPath = VerificationSourceLocator.DescribeClientSourcePath(clientRoot, "ReignCharacterEditorCampaignBehavior.cs");
            string characterBehaviorText = VerificationSourceLocator.ReadClientTypeSourceText(clientRoot, "ReignCharacterEditorCampaignBehavior");
            bool noAutomaticProfileUpload = !characterBehaviorText.Contains("StartProfileSync")
                && !serverClientTextScoped.Contains("SynchronizeFixedNobleProfilesAsync");
            AddVerificationCheck(checks, "contracts.no_automatic_character_profile_upload", "character_construction", noAutomaticProfileUpload,
                "Campaign launch contains no automatic fixed-profile upload path.",
                new Dictionary<string, object> { ["behaviorPath"] = characterBehaviorPath, ["clientPath"] = serverClientPath });

            string profileLibraryPath = VerificationSourceLocator.ResolveUnique(serverRoot, "CharacterProfileLibrary.cs", "src");
            string profileLibraryText = VerificationSourceLocator.ReadServerSplitSourceText(serverRoot, "CharacterProfileLibrary.cs", "src");
            bool noBackgroundWorker = !profileLibraryText.Contains("CharacterEnrichmentWorkerLoop")
                && !profileLibraryText.Contains("ProcessNextCharacterEnrichment")
                && programText.Contains("[\"backgroundCharacterEnrichmentEnabled\"] = false");
            AddVerificationCheck(checks, "contracts.no_background_character_worker", "character_construction", noBackgroundWorker,
                "Server contains no automatic character enrichment worker and retains the hard provider-call guard.",
                new Dictionary<string, object> { ["profileLibraryPath"] = profileLibraryPath, ["programPath"] = programSource });

            bool passiveEventsDoNotConstruct = !programText.Contains("EnsureCharacterConstructed(campaignId, heroId, participant, \"generated_wilderness_plan\")")
                && !programText.Contains("UpsertCharacterProfile(campaignId, participant);")
                && programText.Contains("LoadPassiveCharacterStack(campaignId, heroId, participant)");
            AddVerificationCheck(checks, "contracts.passive_events_do_not_create_profiles", "character_construction", passiveEventsDoNotConstruct,
                "Passive wilderness-event planning cannot create or construct dynamic character profiles.",
                new Dictionary<string, object> { ["programPath"] = programSource });
        }
    }
}
