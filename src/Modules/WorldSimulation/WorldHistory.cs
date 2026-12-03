using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReignBetaServer
{
    internal static partial class WorldSimulationService
    {
        private const int PostgreSqlWorldHistorySchemaRevision = 4;
        internal static readonly object WorldHistoryCacheLock = new object();
        private static readonly ConcurrentDictionary<string, object> WorldHistoryTimelineLocks = new(StringComparer.Ordinal);

        // Acquire before relationship ownership, database transactions or FileLock.
        // Save Sync takes the campaign data write gate outside these scopes.
        internal static PersistenceService.CampaignWorkLock EnterWorldHistoryTimelineScope(string campaignId) =>
            PersistenceService.EnterCampaignWorkLock(WorldHistoryTimelineLocks.GetOrAdd(WorldHistoryTimelineScopeKey(campaignId), _ => new object()));

        internal static bool TryEnterWorldHistoryTimelineScope(string campaignId,
            out PersistenceService.CampaignWorkLock scope)
        {
            scope = null;
            object gate = WorldHistoryTimelineLocks.GetOrAdd(WorldHistoryTimelineScopeKey(campaignId), _ => new object());
            if (!System.Threading.Monitor.TryEnter(gate)) return false;
            try
            {
                scope = new PersistenceService.CampaignWorkLock(gate, nameof(TryEnterWorldHistoryTimelineScope),
                    0, "none", "none");
                return true;
            }
            catch
            {
                System.Threading.Monitor.Exit(gate);
                throw;
            }
        }

        internal static bool OwnsWorldHistoryTimelineScope(string campaignId) =>
            WorldHistoryTimelineLocks.TryGetValue(WorldHistoryTimelineScopeKey(campaignId), out object gate)
            && System.Threading.Monitor.IsEntered(gate);

        private static string WorldHistoryTimelineScopeKey(string campaignId) =>
            string.IsNullOrWhiteSpace(campaignId) ? "default" : campaignId.Trim();

        // Callers hold the timeline scope and use an exact registered campaign connection.
        internal static bool NoticeAcknowledgementOwnerMatches(ReignDbConnection connection,
            ReignDbTransaction transaction, Dictionary<string, object> payload, string campaignId, string timelineId)
        {
            if (payload?.TryGetValue("sharedActivityGeneration", out object expected) != true)
                return true; // Legacy wire still requires the exact incident row in the caller.
            if (!payload.TryGetValue("campaignId", out object campaign) || campaign is not string explicitCampaign
                || explicitCampaign != campaignId || !payload.TryGetValue("timelineId", out object requestedTimeline)
                || requestedTimeline is not string explicitTimeline || explicitTimeline != timelineId
                || !DialogueService.ExactSharedActivityGenerationMatches(connection, expected)
                || !TableExists(connection, "world_history_timelines"))
                return false;

            var timeline = WorldSimulationStore.SelectWorldHistoryTimelines(connection,
                new Dictionary<string, object> { ["id"] = timelineId }, transaction).SingleOrDefault();
            return ReadString(timeline, "campaign_id", "") == campaignId
                && ReadInt(timeline, "is_active", 0) == 1
                && string.Equals(ActiveWorldHistoryTimeline(connection), timelineId, StringComparison.Ordinal);
        }

        internal static Dictionary<string, object> ReadOwnedNoticeSnapshot(Dictionary<string, string> query,
            Func<ReignDbConnection, ReignDbTransaction, string, string, Dictionary<string, object>> read) =>
            ReadOwnedWorldHistorySnapshot(query, read) ?? new Dictionary<string, object>
            {
                ["ok"] = false, ["error"] = "The requested notice scope is no longer current."
            };

        private static Dictionary<string, object> ReadOwnedWorldHistorySnapshot(Dictionary<string, string> query,
            Func<ReignDbConnection, ReignDbTransaction, string, string, Dictionary<string, object>> read,
            bool initializeInfrastructure = true)
        {
            if (!query.TryGetValue("campaignId", out string campaignId) || string.IsNullOrWhiteSpace(campaignId)
                || !query.TryGetValue("timelineId", out string timelineId) || string.IsNullOrWhiteSpace(timelineId)
                || !query.TryGetValue("sharedActivityGeneration", out string generation) || generation == null)
                return null;
            var ownership = new Dictionary<string, object>
            {
                ["campaignId"] = campaignId, ["timelineId"] = timelineId, ["sharedActivityGeneration"] = generation
            };
            using var timelineScope = EnterWorldHistoryTimelineScope(campaignId);
            using var connection = ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(campaignId,
                trackCampaignMutations: true, initializeInfrastructure: initializeInfrastructure);
            if (connection == null) return null;
            using var transaction = connection.BeginTransaction();
            AcquirePostgreSqlTransactionMutationLock(connection, transaction);
            if (!NoticeAcknowledgementOwnerMatches(connection, transaction, ownership, campaignId, timelineId))
                return null;
            var result = read(connection, transaction, campaignId, timelineId);
            if (result == null) return null;
            result["ownership"] = ownership;
            transaction.Commit();
            return result;
        }
        internal static readonly Dictionary<string, Dictionary<string, object>> WorldHistoryClaimCache =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] WorldHistoryPurposes =
        {
            "self_claim", "credit_or_boast", "alibi", "accusation", "casual_recall", "identity_check"
        };

        private static readonly string[] WorldHistoryFamilies =
        {
            "presence", "leadership", "victory", "defeat", "rescue", "release", "capture", "killing", "wounding",
            "raid", "siege", "conquest", "defense", "ownership", "marriage", "diplomacy", "payment", "trade",
            "tournament", "travel", "meeting", "generic_participation"
        };

        internal static void EnsureWorldHistorySchema(ReignDbConnection connection)
        {
            const string marker =
                "postgresql_world_history_schema_revision";
            if (ReignDatabase.IsPostgreSqlComponentSchemaReady(connection, marker,
                PostgreSqlWorldHistorySchemaRevision))
                return;
            WorldSimulationSchema.CreateWorldHistoryTimelines(connection);
            WorldSimulationSchema.CreateWorldHistoryEvents(connection);
            WorldSimulationSchema.EnsureColumnWorldHistoryEventsSubjectId(connection);
            WorldSimulationSchema.CreateWorldHistoryEntities(connection);
            WorldSimulationSchema.CreateWorldHistoryKnowledgeRules(connection);
            WorldSimulationSchema.CreateWorldHistoryClaimChecks(connection);
            WorldSimulationSchema.CreateWorldHistoryIngestState(connection);
            bool postgres = ReignPostgreSqlDialect.IsPostgreSql(connection);
            if (!postgres)
                WorldSimulationSchema.CreateIndexWhEventTimelineTypeDay(connection);
            WorldSimulationSchema.CreateIndexWhEventLocationDay(connection);
            WorldSimulationSchema.CreateIndexWhEventCorrelation(connection);
            WorldSimulationSchema.CreateIndexWhEventSequence(connection);
            WorldSimulationSchema.CreateIndexWhEntityLookup(connection);
            WorldSimulationSchema.CreateIndexWhEntityEvent(connection);
            WorldSimulationSchema.CreateIndexWhEventEvidence(connection);
            if (postgres)
            {
                // idx_wh_event_evidence has the complete prefix used by the
                // former timeline/type/day index. The social-outcome worker
                // needs subject ordering, but only for social_outcome rows.
                // These changes preserve every event and every evidence path;
                // they remove only redundant index maintenance and unrelated
                // rows from the specialized worker index.
                WorldSimulationSchema.DropIdxWhEventTimelineTypeDay(connection);
                WorldSimulationSchema.CreateIndexWhSocialSubjectSequenceV2(connection);
            }
            else
                WorldSimulationSchema.CreateIndexWhSocialSubjectSequence(connection);
            WorldSimulationSchema.CreateIndexWhEntityKingdom(connection);
            WorldSimulationSchema.CreateIndexWhRuleEvent(connection);
            WorldSimulationSchema.CreateIndexWhRuleAudience(connection);
            WorldSimulationSchema.CreateWorldHistoryFts(connection);
            EnsureWorldHistoryRetentionSchema(connection);
            if (ReignPostgreSqlDialect.IsPostgreSql(connection)
                && ReadString(WorldSimulationStore.SelectSchemaMeta(connection)
                    .FirstOrDefault(), "value", "") != "1")
            {
                WorldSimulationStore.UpdateWorldHistoryEvents(connection);
                WorldSimulationStore.UpsertSchemaMeta(connection);
            }
            int historyVersion = ReadInt(WorldSimulationStore.SelectSchemaMeta2(connection).FirstOrDefault(), "value", 0);
            if (historyVersion < 3)
            {
                WorldSimulationStore.Savepoint(connection);
                try
                {
                    WorldSimulationSchema.CreateWorldHistoryNoiseEvents(connection);
                    WorldSimulationStore.DeleteWorldHistoryNoiseEvents(connection);
                    WorldSimulationStore.InsertOrIgnoreWorldHistoryNoiseEvents(connection);
                    WorldSimulationStore.DeleteWorldHistoryFts(connection);
                    WorldSimulationStore.DeleteWorldHistoryKnowledgeRules(connection);
                    WorldSimulationStore.DeleteWorldHistoryEntities(connection);
                    WorldSimulationStore.DeleteWorldHistoryEvents(connection);
                    WorldSimulationStore.DeleteWorldHistoryFts2(connection);
                    WorldSimulationStore.DeleteWorldHistoryKnowledgeRules2(connection);
                    WorldSimulationStore.DeleteWorldHistoryEntities2(connection);
                    WorldSimulationStore.DeleteWorldHistoryEvents2(connection);
                    WorldSimulationStore.UpsertSchemaMeta2(connection);
                    WorldSimulationStore.UpsertSchemaMeta3(connection);
                    WorldSimulationStore.Release(connection);
                }
                catch
                {
                    try { WorldSimulationStore.Rollback2(connection); } catch { }
                    try { WorldSimulationStore.Release(connection); } catch { }
                    throw;
                }
            }
            else WorldSimulationStore.UpsertSchemaMeta2(connection);
            DialogueService.EnsureImmediateTournamentKnowledge(connection);
            DialogueService.EnsurePlayerPerformanceSchema(connection);
            string storedCampaignId = ReadString(WorldSimulationStore.SelectWorldHistoryEvents2(connection).FirstOrDefault(), "campaign_id", "");
            if (!string.IsNullOrWhiteSpace(storedCampaignId))
                PersistenceService.TryDeleteFile(CampaignFileService.CampaignFile(storedCampaignId, "world", "history.jsonl"));
            if (postgres)
            {
                WorldSimulationStore.UpsertSchemaMeta4(connection, new Dictionary<string, object>
                    {
                        ["revision"] = PostgreSqlWorldHistorySchemaRevision
                            .ToString(CultureInfo.InvariantCulture)
                    });
                ReignDatabase.MarkPostgreSqlComponentSchemaReady(connection, marker,
                    PostgreSqlWorldHistorySchemaRevision);
            }
        }

        private const int WorldHistoryDuplicateLookupChunkSize = 400;

        private static HashSet<string> LoadExistingWorldHistoryEventIds(
            ReignDbConnection connection,
            IEnumerable<Dictionary<string, object>> events,
            ReignDbTransaction transaction)
        {
            List<string> eventIds = (events
                    ?? Enumerable.Empty<Dictionary<string, object>>())
                .Select(item => ReadFirstString(item, "eventId", "event_id", "id"))
                .Where(eventId => !string.IsNullOrWhiteSpace(eventId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            HashSet<string> existing = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            for (int offset = 0; offset < eventIds.Count;
                offset += WorldHistoryDuplicateLookupChunkSize)
            {
                List<string> chunk = eventIds.Skip(offset)
                    .Take(WorldHistoryDuplicateLookupChunkSize).ToList();
                Dictionary<string, object> parameters =
                    new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                List<string> placeholders = new List<string>();
                for (int index = 0; index < chunk.Count; index++)
                {
                    string name = "event" + index.ToString(
                        CultureInfo.InvariantCulture);
                    parameters[name] = chunk[index];
                    placeholders.Add("$" + name);
                }

                foreach (Dictionary<string, object> row in WorldSimulationStore.SelectWorldHistoryEvents3(connection, string.Join(",", placeholders),                    parameters,transaction))
                {
                    string eventId = ReadString(row, "event_id", "");
                    if (!string.IsNullOrWhiteSpace(eventId)) existing.Add(eventId);
                }
            }

            return existing;
        }

        internal static Dictionary<string, object> WorldHistoryIngestBatchApi(Dictionary<string, object> payload)
        {
            Stopwatch ingestTimer = Stopwatch.StartNew();
            payload = payload ?? new Dictionary<string, object>();
            string campaignId = ReadString(payload, "campaignId", "default");
            string timelineId = FirstNonEmpty(ReadFirstString(payload, "timelineId", "timeline_id"), "main");
            string clientId = FirstNonEmpty(ReadFirstString(payload, "clientId", "client_id"), "bannerlord");
            double completeFrom = ReadDouble(payload, "historyCompleteFromWorldDay", ReadDouble(payload, "history_complete_from_day", 0d));
            List<Dictionary<string, object>> events = ReadDictionaryList(payload, "events");
            int accepted = 0;
            int ephemeral = 0;
            int duplicates = 0;
            long headSequence = 0;
            string headEventId = string.Empty;
            List<string> errors = new List<string>();
            Dictionary<string, object> compaction =
                new Dictionary<string, object> { ["compacted"] = 0, ["remainingBacklog"] = 0 };
            int directSocialOutcomesAcknowledged = 0;
            double latestIngestedDay = events.Select(item =>
                ReadDouble(item, "worldDay", ReadDouble(item, "world_day", 0d)))
                .DefaultIfEmpty(0d).Max();
            bool hasSpouseLetter = events.Any(item => RelationshipsService.IsSpouseLetterPayload(ReadDictionary(item, "payload")
                ?? TryParseJsonObject(ReadString(item,"payload_json","{}"))));
            var awards=events.Where(item=>ReadFirstString(item,"eventType","event_type","type")==RelationshipsService.NativePlayerRelationEvent)
                .OrderBy(item=>ReadLong(item,"sequence",0)).Select(RelationshipsService.ReadNativeRelationAward).Where(award=>award!=null).ToList();
            bool hasNativeAward=awards.Count>0;
            int nativeAwardsApplied=0;
            using var timelineScope = EnterWorldHistoryTimelineScope(campaignId);
            var awardFiles=hasNativeAward ? RelationshipsService.RelationshipFileSnapshot.Capture(campaignId,timelineId,
                awards.SelectMany(award=>new[]{award.Observer,award.Player})) : null;
            // Spouse-letter projections enter the relationship monitor. Reserve
            // it before the ingest transaction takes any table/advisory locks.
            using var relationshipOwnership = hasSpouseLetter || hasNativeAward
                ? PersistenceService.EnterCampaignWorkLock(RelationshipsService.CampaignRelationshipWriteLock(campaignId)) : null;

            using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
            {
                // Schema helpers take the process-wide PostgreSQL schema-mutation
                // advisory lock. Complete them before the ingest transaction so
                // retention compaction cannot retain that lock for its entire batch.
                EnsureWorldHistorySchema(connection);
                DialogueService.EnsureSharedActivityMemorySchema(connection);
                if (hasSpouseLetter || hasNativeAward)
                {
                    RelationshipsService.EnsureRelationshipAndCorrespondenceSchema(connection);
                    RelationshipsService.EnsureMbtiRelationshipSchema(connection);
                    RelationshipsService.EnsureRelationshipLifecycleSchema(connection);
                    if (hasNativeAward) RelationshipsService.EnsureWorldRelationshipSchema(connection);
                }
                if (!DialogueService.SharedActivityGenerationMatches(connection, payload))
                    return new Dictionary<string, object> { ["ok"] = false, ["error"] = "Stale activity upload from an obsolete save generation." };
                using (var standing=hasNativeAward ? new RelationshipsService.RelationshipStandingContext(connection,campaignId,timelineId,awardFiles,deferPublication:true) : null)
                using (ReignDbTransaction transaction = connection.BeginTransaction())
                {
                    if (hasNativeAward && (clientId!="reign_native_campaign" || !payload.ContainsKey("sharedActivityGeneration") ||
                        !NoticeAcknowledgementOwnerMatches(connection,transaction,payload,campaignId,timelineId)))
                        return new() { ["ok"]=false,["error"]="The native relation receipt belongs to a different campaign generation." };
                    HashSet<string> seenEventIds =
                        LoadExistingWorldHistoryEventIds(connection, events,
                            transaction);
                    string now = DateTime.UtcNow.ToString("o");
                    WorldSimulationStore.UpsertWorldHistoryTimelines(connection, new Dictionary<string, object>
                    {
                        ["timeline"] = timelineId, ["campaign"] = campaignId,
                        ["parent"] = ReadFirstString(payload, "parentTimelineId", "parent_timeline_id"),
                        ["fork"] = ReadFirstString(payload, "forkEventId", "fork_event_id"), ["complete"] = completeFrom, ["now"] = now
                    });
                WorldSimulationStore.UpdateWorldHistoryTimelines(connection, new Dictionary<string, object> { ["timeline"] = timelineId, ["campaign"] = campaignId });

                List<PersistenceService.PreparedWorldHistoryEvent> preparedEvents =
                    new List<PersistenceService.PreparedWorldHistoryEvent>();
                foreach (Dictionary<string, object> item in events.OrderBy(x => ReadLong(x, "sequence", 0)))
                {
                    string eventId = ReadFirstString(item, "eventId", "event_id", "id");
                    if (string.IsNullOrWhiteSpace(eventId))
                    {
                        errors.Add("An event was rejected because eventId was empty.");
                        continue;
                    }
                    if (IsReservedOwnedJusticeEventId(eventId))
                    {
                        errors.Add("An owned justice event requires its exact append route.");
                        continue;
                    }
                    if (!seenEventIds.Add(eventId))
                    {
                        duplicates++;
                        continue;
                    }

                    PersistenceService.PreparedWorldHistoryEvent prepared =
                        PersistenceService.PrepareWorldHistoryEvent(item, now);
                    if (prepared.Sequence >= headSequence)
                    {
                        headSequence = prepared.Sequence;
                        headEventId = eventId;
                    }
                    if (prepared.Retention == "ephemeral")
                    {
                        ephemeral++;
                        continue;
                    }
                    preparedEvents.Add(prepared);
                }

                if (ReignPostgreSqlDialect.IsPostgreSql(connection))
                {
                    accepted = PersistenceService.InsertWorldHistoryPostgreSqlBulk(connection,
                        transaction, campaignId, timelineId, preparedEvents);
                    duplicates += preparedEvents.Count - accepted;
                }
                else
                {
                    foreach (PersistenceService.PreparedWorldHistoryEvent prepared in preparedEvents)
                    {
                        WorldSimulationStore.InsertWorldHistoryEvents(connection, prepared.EventParameters(campaignId, timelineId));
                        StoreWorldHistoryEntities(connection, prepared.EventId,
                            prepared.Entities);
                        StoreWorldHistoryKnowledgeRules(connection,
                            prepared.EventId, prepared.EventType,
                            prepared.WorldDay, prepared.Dissemination,
                            prepared.Entities, prepared.KnowledgeRules);
                        InsertWorldHistoryFts(connection, prepared.EventId,
                            prepared.SemanticText + " " + prepared.Summary,
                            prepared.Entities, prepared.LocationName,
                            prepared.EventType);
                        accepted++;
                    }
                }

                WorldSimulationStore.UpdateWorldHistoryEvents2(connection, new Dictionary<string, object> { ["timeline"] = timelineId });
                if (headSequence > 0)
                {
                    WorldSimulationStore.UpdateWorldHistoryTimelines2(connection, new Dictionary<string, object> { ["sequence"] = headSequence, ["event"] = headEventId, ["now"] = now, ["timeline"] = timelineId });
                    WorldSimulationStore.UpsertWorldHistoryIngestState(connection, new Dictionary<string, object> { ["client"] = clientId, ["timeline"] = timelineId, ["sequence"] = headSequence, ["event"] = headEventId, ["now"] = now });
                }
                    // Preserve original native participation before lossy history compaction.
                    foreach (var item in events)
                    {
                        DialogueService.ProjectSharedActivity(connection, timelineId, item);
                        if (hasSpouseLetter)
                        {
                            foreach (var stored in WorldSimulationStore.SelectWorldHistoryEvents4(connection, TestDict("id", ReadFirstString(item, "eventId", "event_id", "id"), "timeline", timelineId)))
                                RelationshipsService.ProjectSpouseSeparation(connection, campaignId, timelineId, stored);
                        }
                        string performanceKind = ReadFirstString(item, "eventType", "event_type", "type");
                        if (performanceKind != "battle_completed" && performanceKind != "tournament_finished"
                            && !(performanceKind == "social_outcome" && ReadString(item, "source", "") == "reign_social"
                                && (ReadDictionary(item, "payload") ?? TryParseJsonObject(ReadString(item, "payload_json", "{}"))).ContainsKey("duelMode"))) continue;
                        string performanceEventId = ReadFirstString(item, "eventId", "event_id", "id");
                        foreach (var performanceEvent in WorldSimulationStore.SelectWorldHistoryEvents5(connection, TestDict("id", performanceEventId, "timeline", timelineId)))
                            DialogueService.ProjectPlayerPerformanceEvent(connection, performanceEvent);
                    }
                    if (hasNativeAward && ReputationStore.WitnessPolicyActive(connection,timelineId))
                        nativeAwardsApplied=RelationshipsService.ApplyNativeRelationAwards(connection,campaignId,timelineId,awards);
                    transaction.Commit();
                }
                if (nativeAwardsApplied!=0) RelationshipsService.InvalidateRelationshipPairStateCache(campaignId);
                // The resolved active timeline is now durable. Keep the existing
                // relationship scope for the rest of the spouse-letter path.
                timelineScope.Dispose();

                // A direct dynamic reputation is an immediate authoritative
                // consequence (for example, a ruler's public judgment), not a
                // probabilistic rumor. Apply it before acknowledging the World
                // History upload so the client cannot observe a durable judgment
                // whose corresponding reputation is still absent. The receipt
                // path is idempotent, so upload retries remain safe.
                directSocialOutcomesAcknowledged =
                    ProcessDirectDynamicSocialOutcomesBeforeAcknowledgement(
                        connection, campaignId, timelineId, events, errors);

                if (latestIngestedDay > 0d)
                {
                    compaction = ReadBool(payload, "waitForRetention", false)
                        ? CompactWorldHistorySynchronously(campaignId,
                            timelineId, latestIngestedDay)
                        : ScheduleWorldHistoryCompaction(campaignId,
                            timelineId, latestIngestedDay);
                }
            }

            ReputationService.SchedulePendingSocialWorldHistoryOutcomes(campaignId, timelineId);

            lock (WorldHistoryCacheLock) WorldHistoryClaimCache.Clear();
            ingestTimer.Stop();
            double eventsPerSecond = events.Count <= 0
                ? 0d
                : events.Count / Math.Max(0.001d,
                    ingestTimer.Elapsed.TotalSeconds);
            return new Dictionary<string, object>
            {
                ["ok"] = errors.Count == 0, ["campaignId"] = campaignId, ["timelineId"] = timelineId,
                ["requested"] = events.Count,
                ["accepted"] = accepted, ["ephemeral"] = ephemeral, ["duplicates"] = duplicates,
                ["durationMs"] = ingestTimer.ElapsedMilliseconds,
                ["eventsPerSecond"] = Math.Round(eventsPerSecond, 2),
                ["headSequence"] = headSequence, ["headEventId"] = headEventId,
                ["directSocialOutcomesAcknowledged"] = directSocialOutcomesAcknowledged,
                ["nativeRelationAwardsApplied"] = nativeAwardsApplied,
                ["compaction"] = compaction, ["errors"] = errors
            };
        }

        private static int ProcessDirectDynamicSocialOutcomesBeforeAcknowledgement(
            ReignDbConnection connection,
            string campaignId,
            string timelineId,
            IEnumerable<Dictionary<string, object>> events,
            List<string> errors)
        {
            List<Dictionary<string, object>> directOutcomes = (events
                    ?? Enumerable.Empty<Dictionary<string, object>>())
                .Where(item => string.Equals(ReadFirstString(item,
                        "eventType", "event_type", "type"),
                    "social_outcome", StringComparison.OrdinalIgnoreCase))
                .Where(item =>
                {
                    Dictionary<string, object> outcome = CharactersService.DictionaryOrDefault(
                        item, "payload", item);
                    return !string.IsNullOrWhiteSpace(ReadString(outcome,
                               "dynamicReputationTagId", ""))
                           && !string.IsNullOrWhiteSpace(ReadString(outcome,
                               "directReputationProducer", ""));
                })
                .ToList();
            if (directOutcomes.Count == 0) return 0;

            ReputationService.EnsureSocialReputationSchema(connection);
            int acknowledged = 0;
            foreach (Dictionary<string, object> item in directOutcomes)
            {
                string eventId = ReadFirstString(item, "eventId", "event_id", "id");
                if (string.IsNullOrWhiteSpace(eventId)) continue;
                try
                {
                    ReputationService.ProcessSocialWorldHistoryEvent(campaignId, timelineId,
                        item, true, connection);
                    acknowledged++;
                }
                catch (Exception ex)
                {
                    ReputationService.RecordSocialWorldHistoryFailure(campaignId, timelineId,
                        eventId, ex, connection);
                    errors.Add("Direct social outcome " + eventId
                        + " failed before acknowledgment: "
                        + DialogueService.LimitText(ex.Message, 500));
                }
            }
            return acknowledged;
        }

        internal static Dictionary<string, object> WorldHistoryOpenTimelineApi(Dictionary<string, object> payload)
        {
            payload = payload ?? new Dictionary<string, object>();
            if (payload.ContainsKey("verifiedForkLoad"))
                return WorldHistoryOpenVerifiedFork(payload);
            string campaignId = ReadString(payload, "campaignId", "default");
            string requested = FirstNonEmpty(ReadFirstString(payload, "timelineId", "timeline_id"), "main");
            long savedSequence = ReadLong(payload, "savedSequence", ReadLong(payload, "sequence", 0));
            string savedHead = ReadFirstString(payload, "savedHeadEventId", "headEventId");
            double completeFrom = ReadDouble(payload, "historyCompleteFromWorldDay", 0d);
            double currentWorldDay = ReadDouble(payload, "currentWorldDay", completeFrom);
            string timelineId = requested;
            bool branched = false;
            bool historyMissing = false;
            Dictionary<string, object> result;
            using (EnterWorldHistoryTimelineScope(campaignId))
            using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
            {
                EnsureWorldHistorySchema(connection);
                Dictionary<string, object> existing = WorldSimulationStore.SelectWorldHistoryTimelines(connection, new Dictionary<string, object> { ["id"] = requested }).FirstOrDefault();
                long serverHead = ReadLong(existing, "head_sequence", 0);
                if (existing == null && savedSequence > 0)
                {
                    timelineId = requested + "_recovered_" + Guid.NewGuid().ToString("N").Substring(0, 10);
                    completeFrom = currentWorldDay;
                    historyMissing = true;
                }
                else if (existing != null && savedSequence < serverHead)
                {
                    timelineId = requested + "_branch_" + Guid.NewGuid().ToString("N").Substring(0, 10);
                    branched = true;
                }
                string now = DateTime.UtcNow.ToString("o");
                using (var transaction = connection.BeginTransaction())
                {
                    WorldSimulationStore.UpsertWorldHistoryTimelines2(connection, new Dictionary<string, object>
                    {
                        ["id"] = timelineId, ["campaign"] = campaignId, ["parent"] = branched ? requested : ReadString(existing, "parent_timeline_id", ""),
                        ["fork"] = savedHead, ["complete"] = completeFrom, ["sequence"] = branched ? savedSequence : Math.Max(savedSequence, serverHead),
                        ["head"] = savedHead, ["now"] = now
                    });
                    WorldSimulationStore.UpdateWorldHistoryTimelines3(connection, new Dictionary<string, object> { ["id"] = timelineId, ["campaign"] = campaignId });
                    transaction.Commit();
                }
                if (historyMissing || branched)
                {
                    DialogueService.BindRecoveredLetterSources(connection, requested, timelineId, savedSequence, savedHead);
                    DialogueService.BindRecoveredCommunications(connection, requested, timelineId, savedSequence, savedHead);
                    RelationshipsService.BindRecoveredPregnancyKnowledge(connection, requested, timelineId, savedSequence, savedHead);
                    DialogueService.BindRecoveredMemorySources(connection, requested, timelineId, savedSequence, savedHead);
                }
                result = new Dictionary<string, object>
                {
                    ["ok"] = true, ["campaignId"] = campaignId, ["timelineId"] = timelineId, ["branched"] = branched,
                    ["historyMissing"] = historyMissing,
                    ["sharedActivityGeneration"] = ReadString(DialogueService.ReadMemoryPrecisionState(connection), "restore_generation", ""),
                    ["parentTimelineId"] = branched ? requested : ReadString(existing, "parent_timeline_id", ""),
                    ["savedSequence"] = savedSequence, ["previousServerHeadSequence"] = serverHead, ["historyCompleteFromWorldDay"] = completeFrom
                };
            }
            ReputationService.ResumePendingSocialWorldHistoryOutcomes(campaignId, timelineId);
            return result;
        }

        private static void StoreWorldHistoryEntities(ReignDbConnection connection, string eventId, List<Dictionary<string, object>> entities)
        {
            int ordinal = 0;
            foreach (Dictionary<string, object> entity in entities ?? new List<Dictionary<string, object>>())
            {
                WorldSimulationStore.InsertWorldHistoryEntities(connection, new Dictionary<string, object>
                    {
                        ["event"] = eventId, ["ordinal"] = ordinal++, ["id"] = ReadFirstString(entity, "entityId", "entity_id", "id"),
                        ["type"] = ReadFirstString(entity, "entityType", "entity_type", "type"), ["name"] = ReadFirstString(entity, "name", "nameSnapshot", "name_snapshot"),
                        ["role"] = ReadString(entity, "role", "participant"), ["side"] = ReadString(entity, "side", ""),
                        ["party"] = ReadFirstString(entity, "partyId", "party_id"), ["clan"] = ReadFirstString(entity, "clanId", "clan_id"),
                        ["kingdom"] = ReadFirstString(entity, "kingdomId", "kingdom_id"), ["quantity"] = ReadDouble(entity, "quantity", 0d),
                        ["before"] = Json.Serialize(entity.ContainsKey("before") ? entity["before"] : new Dictionary<string, object>()),
                        ["after"] = Json.Serialize(entity.ContainsKey("after") ? entity["after"] : new Dictionary<string, object>()), ["payload"] = Json.Serialize(entity)
                    });
            }
        }

        internal static List<Dictionary<string, object>>
            CompactWorldHistoryEntities(string eventType,
                List<Dictionary<string, object>> entities)
        {
            if (entities == null || entities.Count == 0)
                return entities ?? new List<Dictionary<string, object>>();
            HashSet<string> compactTypes = new HashSet<string>(new[]
            {
                "battle_completed", "raid_completed", "items_looted",
                "loot_distributed", "prisoners_sold", "troops_deserted",
                "troops_given_to_settlement"
            }, StringComparer.OrdinalIgnoreCase);
            if (!compactTypes.Contains(eventType ?? string.Empty))
                return entities;

            List<Dictionary<string, object>> result = entities
                .Where(entity =>
                {
                    string type = ReadFirstString(entity, "entityType",
                        "entity_type", "type");
                    return !type.Equals("troop", StringComparison.OrdinalIgnoreCase)
                        && !type.Equals("item", StringComparison.OrdinalIgnoreCase);
                }).ToList();
            IEnumerable<IGrouping<string, Dictionary<string, object>>> groups =
                entities.Where(entity =>
                {
                    string type = ReadFirstString(entity, "entityType",
                        "entity_type", "type");
                    return type.Equals("troop", StringComparison.OrdinalIgnoreCase)
                        || type.Equals("item", StringComparison.OrdinalIgnoreCase);
                }).GroupBy(entity => string.Join("|", new[]
                {
                    ReadFirstString(entity, "entityType", "entity_type", "type"),
                    ReadString(entity, "role", "participant"),
                    ReadString(entity, "side", ""),
                    ReadFirstString(entity, "partyId", "party_id")
                }), StringComparer.OrdinalIgnoreCase);
            foreach (IGrouping<string, Dictionary<string, object>> group in groups)
            {
                Dictionary<string, object> first = group.First();
                string entityType = ReadFirstString(first, "entityType",
                    "entity_type", "type");
                string role = ReadString(first, "role", "participant");
                string side = ReadString(first, "side", "");
                string partyId = ReadFirstString(first, "partyId", "party_id");
                result.Add(new Dictionary<string, object>
                {
                    ["entityId"] = "aggregate:" + entityType + ":"
                        + ReputationService.DeterministicSocialId(group.Key),
                    ["entityType"] = "aggregate",
                    ["name"] = role + " aggregate",
                    ["role"] = role,
                    ["side"] = side,
                    ["partyId"] = partyId,
                    ["quantity"] = group.Sum(entity =>
                        ReadDouble(entity, "quantity", 0d)),
                    ["payload"] = new Dictionary<string, object>
                    {
                        ["aggregatedEntityType"] = entityType,
                        ["distinctEntryCount"] = group.Count()
                    }
                });
            }
            return result;
        }

        private static void StoreWorldHistoryKnowledgeRules(ReignDbConnection connection, string eventId, string eventType, double day, string dissemination,
            List<Dictionary<string, object>> entities, List<Dictionary<string, object>> supplied)
        {
            List<Dictionary<string, object>> rules =
                PersistenceService.BuildWorldHistoryKnowledgeRules(eventType, day,
                    dissemination, entities, supplied);

            int ordinal = 0;
            foreach (Dictionary<string, object> rule in rules)
            {
                string audienceType = FirstNonEmpty(ReadFirstString(rule, "audienceType", "audience_type"), "entity");
                string audienceId = ReadFirstString(rule, "audienceId", "audience_id");
                double available = ReadDouble(rule, "availableDay", ReadDouble(rule, "available_day", day));
                string ruleId = eventId + ":" + ordinal++ + ":" + audienceType + ":" + audienceId;
                WorldSimulationStore.UpsertWorldHistoryKnowledgeRules(connection, new Dictionary<string, object>
                {
                    ["id"] = ruleId, ["event"] = eventId, ["type"] = audienceType, ["audience"] = audienceId, ["day"] = available,
                    ["mode"] = ReadFirstString(rule, "acquisitionMode", "acquisition_mode"), ["confidence"] = ReadDouble(rule, "confidence", 1d)
                });
            }
        }

        internal static bool IsImmediateHistoryParticipant(string eventType, Dictionary<string, object> entity)
        {
            string type = ReadFirstString(entity, "entityType", "entity_type", "type");
            return (type == "hero" || type == "character") && DialogueService.IsFirsthandWorldHistoryRole(eventType, ReadString(entity, "role", ""));
        }

        private static void InsertWorldHistoryFts(ReignDbConnection connection, string eventId, string text, List<Dictionary<string, object>> entities, string location, string eventType)
        {
            WorldSimulationStore.DeleteWorldHistoryFts3(connection, new Dictionary<string, object> { ["id"] = eventId });
            WorldSimulationStore.InsertWorldHistoryFts(connection, new Dictionary<string, object>
                {
                    ["id"] = eventId, ["text"] = text ?? "", ["entities"] = string.Join(" ", entities.Select(x => ReadFirstString(x, "entityId", "name", "nameSnapshot"))),
                    ["roles"] = string.Join(" ", entities.Select(x => ReadString(x, "role", ""))), ["location"] = location ?? "", ["type"] = eventType ?? ""
                });
        }

        internal static Dictionary<string, object> WorldHistoryQueryApi(Dictionary<string, string> query)
        {
            query = query ?? new Dictionary<string, string>();
            string campaignId = query.ContainsKey("campaignId") ? query["campaignId"] : SettingsService.LatestCampaignId();
            string timelineId = query.ContainsKey("timelineId") ? query["timelineId"] : string.Empty;
            string entityId = query.ContainsKey("entityId") ? query["entityId"] : string.Empty;
            string type = query.ContainsKey("eventType") ? query["eventType"] : string.Empty;
            string text = query.ContainsKey("text") ? query["text"] : string.Empty;
            double fromDay = ParseDoubleInvariant(query.ContainsKey("fromDay") ? query["fromDay"] : "", -1d);
            double toDay = ParseDoubleInvariant(query.ContainsKey("toDay") ? query["toDay"] : "", double.MaxValue);
            int limit = Math.Max(1, Math.Min(500, ParseIntInvariant(query.ContainsKey("limit") ? query["limit"] : "", 100)));
            using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
            {
                EnsureWorldHistorySchema(connection);
                timelineId = FirstNonEmpty(timelineId, ActiveWorldHistoryTimeline(connection));
                List<string> terms = DialogueService.MemoryQueryTerms(text).Take(16).ToList();
                List<Dictionary<string, object>> rows = WorldSimulationStore.SelectWorldHistoryEvents6(connection, new Dictionary<string, object> { ["timeline"] = timelineId, ["entity"] = entityId, ["type"] = type, ["from"] = fromDay, ["to"] = toDay, ["limit"] = Math.Max(limit, terms.Count > 0 ? Math.Min(500, limit * 5) : limit) });
                if (terms.Count > 0)
                {
                    rows = rows.Where(x => HistoryTermScore(x, terms) > 0d).OrderByDescending(x => HistoryTermScore(x, terms)).ThenByDescending(x => ReadLong(x, "sequence", 0)).Take(limit).ToList();
                }
                foreach (Dictionary<string, object> row in rows) row["entities"] = QueryWorldHistoryEntities(connection, ReadString(row, "event_id", ""));
                return new Dictionary<string, object> { ["ok"] = true, ["campaignId"] = campaignId, ["timelineId"] = timelineId, ["count"] = rows.Count, ["events"] = rows };
            }
        }

        internal static Dictionary<string, object> WorldHistoryEventApi(Dictionary<string, string> query, string eventId)
        {
            if (query?.TryGetValue("eventProofVersion", out string version) == true)
                return version == "1" && !string.IsNullOrWhiteSpace(eventId)
                    ? ReadOwnedWorldHistoryEventProof(query, eventId)
                    : WorldHistoryEventProofFailure("invalid_request", "An exact event ID and proof version 1 are required.");

            string campaignId = query != null && query.ContainsKey("campaignId") ? query["campaignId"] : SettingsService.LatestCampaignId();
            using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
            {
                EnsureWorldHistorySchema(connection);
                Dictionary<string, object> row = WorldSimulationStore.SelectWorldHistoryEvents7(connection, new Dictionary<string, object> { ["id"] = eventId }).FirstOrDefault();
                if (row == null) return new Dictionary<string, object> { ["ok"] = false, ["error"] = "World-history event was not found." };
                row["entities"] = QueryWorldHistoryEntities(connection, eventId);
                row["knowledgeRules"] = WorldSimulationStore.SelectWorldHistoryKnowledgeRules(connection, new Dictionary<string, object> { ["id"] = eventId });
                return new Dictionary<string, object> { ["ok"] = true, ["event"] = row };
            }
        }

        internal static Dictionary<string, object> WorldHistoryHeadApi(Dictionary<string, string> query)
        {
            if (query == null || !query.TryGetValue("headProofVersion", out string version) || version != "1")
                return WorldHistoryHeadProofFailure("invalid_request");

            return ReadOwnedWorldHistorySnapshot(query, (connection, transaction, campaign, timeline) =>
            {
                var key = TestDict("campaign", campaign, "timeline", timeline,
                    "generation", query["sharedActivityGeneration"]);
                var head = WorldSimulationStore.SelectOwnedWorldHistoryHead(connection, key, transaction);
                if (head == null) return null;

                long sequence = ReadLong(head, "head_sequence", -1);
                string eventId = ReadString(head, "head_event_id", "");
                if (sequence < 0 || (sequence == 0 ? eventId.Length != 0 : string.IsNullOrWhiteSpace(eventId)))
                    return WorldHistoryHeadProofFailure("head_unavailable");

                return TestDict("ok", true, "headProofVersion", 1, "result", "observed",
                    "headSequence", sequence, "headEventId", eventId,
                    "nativeLoadSessionId", ReadOwnedHistoryLoadSession(connection, transaction, query["sharedActivityGeneration"]));
            }, initializeInfrastructure: false) ?? WorldHistoryHeadProofFailure("owner_mismatch");
        }

        private static Dictionary<string, object> WorldHistoryHeadProofFailure(string result) =>
            TestDict("ok", false, "headProofVersion", 1, "result", result);

        private static Dictionary<string, object> ReadOwnedWorldHistoryEventProof(
            Dictionary<string, string> query, string eventId)
        {
            bool requireAdmission = query.TryGetValue("ownedAdmissionProofVersion", out string admissionVersion);
            if (requireAdmission && (admissionVersion != "1" || !query.ContainsKey("nativeLoadSessionId")))
                return WorldHistoryEventProofFailure("invalid_request", "Owned justice proof requires an exact active load session.");
            return ReadOwnedWorldHistorySnapshot(query, (connection, transaction, campaign, timeline) =>
            {
                if (!TableExists(connection, "world_history_events") || !TableExists(connection, "world_history_entities"))
                    return WorldHistoryEventProofFailure("unavailable", "Persisted event proof is unavailable for this timeline.");

                // Read Committed sees the owner after any predecessor holding the advisory lock.
                // Recheck it with the complete projection in one statement, including the children compaction can remove.
                var key = TestDict("id", eventId, "campaign", campaign, "timeline", timeline,
                    "generation", query["sharedActivityGeneration"]);
                var row = WorldSimulationStore.SelectOwnedWorldHistoryEventProof(connection, key, transaction);
                if (row == null) return null;
                if (ReadString(row, "event_id", "") != eventId || ReadString(row, "campaign_id", "") != campaign
                    || ReadString(row, "timeline_id", "") != timeline)
                    return WorldHistoryEventProofFailure("not_found", "The complete justice event is absent from the current timeline.");

                var result = TestDict("ok", true, "eventProofVersion", 1, "result", "observed", "event", row);
                if (requireAdmission)
                {
                    string loadSession = ReadOwnedHistoryLoadSession(connection, transaction, query["sharedActivityGeneration"]);
                    if (loadSession == null || loadSession != query["nativeLoadSessionId"]) return null;
                    if (!PersistenceService.IsCampaignMigrationReady(connection, PersistenceService.ArrestLateEvidenceReceiptMigrationVersion)
                        || WorldSimulationStore.SelectOwnedJusticeAdmission(connection, key, transaction) == null)
                        return WorldHistoryEventProofFailure("not_found", "The event has no owned justice admission.");
                    result["ownedAdmissionProofVersion"] = 1;
                    result["nativeLoadSessionId"] = loadSession;
                }

                row["entities"] = Json.DeserializeObject(ReadString(row, "entities_json", "[]"));
                row.Remove("entities_json");
                return result;
            }, initializeInfrastructure: false) ?? WorldHistoryEventProofFailure("owner_mismatch", "The requested event scope is no longer current.");
        }

        private static Dictionary<string, object> WorldHistoryEventProofFailure(string result, string error) =>
            new Dictionary<string, object>
            {
                ["ok"] = false, ["eventProofVersion"] = 1, ["result"] = result, ["error"] = error
            };

        internal static Dictionary<string, object> WorldHistoryCorrelationApi(Dictionary<string, string> query, string correlationId)
        {
            string campaignId = query != null && query.ContainsKey("campaignId") ? query["campaignId"] : SettingsService.LatestCampaignId();
            using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
            {
                EnsureWorldHistorySchema(connection);
                string timeline = query != null && query.ContainsKey("timelineId") ? query["timelineId"] : ActiveWorldHistoryTimeline(connection);
                List<Dictionary<string, object>> rows = WorldSimulationStore.SelectWorldHistoryEvents8(connection, new Dictionary<string, object> { ["timeline"] = timeline, ["id"] = correlationId });
                foreach (Dictionary<string, object> row in rows) row["entities"] = QueryWorldHistoryEntities(connection, ReadString(row, "event_id", ""));
                return new Dictionary<string, object> { ["ok"] = true, ["correlationId"] = correlationId, ["events"] = rows };
            }
        }

        internal static Dictionary<string, object> WorldHistoryVerifyApi(Dictionary<string, object> payload)
        {
            Stopwatch timer = Stopwatch.StartNew();
            payload = payload ?? new Dictionary<string, object>();
            string campaignId = ReadString(payload, "campaignId", "default");
            string claim = ReadFirstString(payload, "claim", "claimText", "playerText", "text", "message");
            string claimantId = ReadFirstString(payload, "claimantId", "playerId", "mainHeroStringId");
            string speakerId = ReadFirstString(payload, "speakerId", "npcId", "heroStringId", "speakerHeroStringId");
            string speakerKingdomId = ReadFirstString(payload, "speakerKingdomId", "npcKingdomId", "kingdomId");
            double worldDay = ReadDouble(payload, "worldDay", ReadDouble(payload, "currentWorldDay", 0d));
            if (string.IsNullOrWhiteSpace(claim)) return new Dictionary<string, object> { ["ok"] = false, ["error"] = "claim text is required." };
            bool lookupOnly = ReadBool(payload, "lookupOnly", false) || string.IsNullOrWhiteSpace(claimantId);

            using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
            {
                EnsureWorldHistorySchema(connection);
                string timelineId = FirstNonEmpty(ReadFirstString(payload, "timelineId", "timeline_id"), ActiveWorldHistoryTimeline(connection));
                Dictionary<string, object> timeline = WorldSimulationStore.SelectWorldHistoryTimelines(connection, new Dictionary<string, object> { ["id"] = timelineId }).FirstOrDefault()
                    ?? new Dictionary<string, object>();
                long head = ReadLong(timeline, "head_sequence", 0);
                string cacheKey = "source_claim_v4|" + campaignId + "|" + DialogueService.PromptHash(claim) + "|" + claimantId + "|" + speakerId + "|" + speakerKingdomId + "|" + timelineId + "|" + head
                    + "|" + worldDay.ToString("R", CultureInfo.InvariantCulture) + "|lookup=" + lookupOnly
                    + "|" + ReadDouble(payload, "fromDay", -1d).ToString("R", CultureInfo.InvariantCulture)
                    + "|" + ReadDouble(payload, "toDay", worldDay > 0 ? worldDay : double.MaxValue).ToString("R", CultureInfo.InvariantCulture)
                    + "|" + ReadFirstString(payload, "locationId", "settlementId") + "|" + Json.Serialize(ReadStringList(payload, "entityIds"));
                lock (WorldHistoryCacheLock)
                {
                    if (WorldHistoryClaimCache.TryGetValue(cacheKey, out Dictionary<string, object> cached))
                    {
                        return new Dictionary<string, object>(cached, StringComparer.OrdinalIgnoreCase) { ["cached"] = true };
                    }
                }

                Dictionary<string, object> route = ClassifyWorldHistoryClaim(claim);
                var claimSpans = ExtractAssertedWorldHistorySpans(claim);
                if (!lookupOnly && claimSpans.Count != 1)
                    return new Dictionary<string, object> { ["ok"] = true, ["campaignId"] = campaignId,
                        ["timelineId"] = timelineId, ["claimFamily"] = ReadString(route, "claimFamily", "generic_participation"),
                        ["objectiveVerdict"] = "insufficient_evidence", ["speakerVerdict"] = "unknown",
                        ["explanation"] = "No single source-bound completed deed by this claimant was established.",
                        ["sourceEvidence"] = claimSpans, ["recorded"] = false };
                if (!lookupOnly)
                {
                    claim = ReadString(claimSpans[0], "quote", "");
                    route = ClassifyWorldHistoryClaim(claim);
                }
                string purpose = ReadString(route, "purpose", "casual_recall");
                string family = ReadString(route, "claimFamily", "generic_participation");
                Dictionary<string, object> minimeRoute = TryMinimeHistoryRoute(claim, purpose, family);
                purpose = FirstNonEmpty(ReadString(minimeRoute, "purpose", ""), purpose);
                family = FirstNonEmpty(ReadString(minimeRoute, "claimFamily", ""), family);
                List<string> entityHints = ReadStringList(payload, "entityIds");
                string locationId = ReadFirstString(payload, "locationId", "settlementId");
                double fromDay = ReadDouble(payload, "fromDay", -1d);
                double toDay = ReadDouble(payload, "toDay", worldDay > 0 ? worldDay : double.MaxValue);
                double completeFrom = ReadDouble(timeline, "history_complete_from_day", 0d);

                string candidateClaimantId = lookupOnly ? "" : claimantId;
                List<Dictionary<string, object>> candidates = QueryWorldHistoryCandidates(connection, timelineId, claim, family, candidateClaimantId, entityHints, locationId, fromDay, toDay, 256);
                Dictionary<string, object> semanticHistory = DialogueService.TrySemanticMemorySearch(campaignId, claim,
                    new Dictionary<string, object>(), SettingsService.LoadSettings(), new[] { "world_history_event" }, timelineId);
                candidates = DialogueService.MergeSemanticWorldHistoryCandidates(connection, campaignId, timelineId, claim, family, claimantId,
                    entityHints, locationId, fromDay, toDay, candidates, semanticHistory, SettingsService.LoadSettings());
                Dictionary<string, object> minimeRerank = TryMinimeHistoryRerank(claim, purpose, family, candidates.Take(64).ToList());
                ApplyWorldHistoryMinimeScores(candidates, minimeRerank);
                candidates = candidates.OrderByDescending(x => ReadDouble(x, "combinedScore", ReadDouble(x, "deterministicScore", 0d))).Take(12).ToList();
                ExpandHistoryCorrelations(connection, timelineId, candidates);

                Dictionary<string, object> verdict;
                if (lookupOnly)
                {
                    double bestLexicalScore = candidates.Count == 0 ? 0d : candidates.Max(x => ReadDouble(x, "deterministicScore", 0d));
                    double threshold = Math.Max(2d, bestLexicalScore - 2d);
                    List<string> lookupEvidenceIds = candidates
                        .Where(x => ReadDouble(x, "deterministicScore", 0d) >= threshold)
                        .Take(6)
                        .Select(x => ReadString(x, "event_id", ""))
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    verdict = new Dictionary<string, object>
                    {
                        ["verdict"] = lookupEvidenceIds.Count > 0 ? "found" : "not_found",
                        ["explanation"] = lookupEvidenceIds.Count > 0
                            ? "Canonical world-history records matched the question. Only speaker-visible evidence is exposed."
                            : "No canonical world-history record matched the question.",
                        ["evidenceEventIds"] = lookupEvidenceIds,
                        ["matchedComponents"] = lookupEvidenceIds.Count > 0 ? new List<string> { "historical lookup" } : new List<string>(),
                        ["mismatchedComponents"] = new List<string>()
                    };
                }
                else
                {
                    // FTS and correlation expansion can return rows outside the original constraints.
                    double lastDay = toDay <= 0 ? double.MaxValue : toDay;
                    candidates = candidates.Where(row => (locationId.Length == 0 || ReadString(row, "location_id", "") == locationId)
                        && (fromDay < 0 || ReadDouble(row, "world_day", -1) >= fromDay) && ReadDouble(row, "world_day", -1) <= lastDay).ToList();
                    verdict = AdjudicateWorldHistoryClaim(claim, family, claimantId, candidates, completeFrom, fromDay);
                }
                bool requestedPeriodWasCompacted =
                    WorldHistoryPeriodWasCompacted(connection, timelineId, fromDay, toDay);
                if (requestedPeriodWasCompacted)
                {
                    verdict["verdict"] = "history_expired";
                    verdict["explanation"] =
                        "Raw records for part of the requested period expired under the campaign retention policy. Compact totals cannot verify or contradict an individual claim.";
                    verdict["evidenceEventIds"] = new List<string>();
                    verdict["matchedComponents"] = new List<string>();
                    verdict["mismatchedComponents"] = new List<string>();
                    verdict["unverifiedComponents"] = new List<string>();
                    verdict.Remove("prisonerCountEvidence");
                }
                List<string> evidenceIds = ReadStringList(verdict, "evidenceEventIds");
                var knowledge = DialogueService.BuildWorldHistoryKnowledgeSummary(connection, string.IsNullOrWhiteSpace(speakerId) ? new List<string>() : evidenceIds,
                    speakerId, speakerKingdomId, worldDay);
                List<string> speakerIds = ReadStringList(knowledge, "eventIds");
                foreach (string visibleEventId in speakerIds)
                {
                    DialogueService.UpsertKnowledgeReceipt(connection, visibleEventId, speakerId, "world_history_rule", 1d, 1d, worldDay, "world_history_verification", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                }
                List<string> reconciledBeliefIds = DialogueService.ReconcileWorldHistoryClaimBeliefs(connection, speakerId,
                    candidates.Where(row => speakerIds.Contains(ReadString(row, "event_id", ""), StringComparer.OrdinalIgnoreCase)).ToList(), worldDay);
                string objectiveVerdict = ReadString(verdict, "verdict", "insufficient_evidence");
                Dictionary<string, object> AssessKnown(List<string> ids) => AdjudicateWorldHistoryClaim(claim, family, claimantId,
                    candidates.Where(row => ids.Contains(ReadString(row, "event_id", ""), StringComparer.OrdinalIgnoreCase)).ToList(), completeFrom, fromDay);
                var speakerFinding = speakerIds.Count == evidenceIds.Count || lookupOnly ? verdict : AssessKnown(speakerIds);
                string speakerVerdict = string.IsNullOrWhiteSpace(speakerId) || speakerIds.Count == 0 ? "unknown" : ReadString(speakerFinding, "verdict", "");
                if (!lookupOnly && (speakerVerdict is "verified" or "contradicted") && ReadStringList(knowledge, "secondhandEventIds").Count > 0
                    && ReadString(knowledge, "basis", "") == "firsthand"
                    && ReadString(AssessKnown(ReadStringList(knowledge, "firsthandEventIds")), "verdict", "") != speakerVerdict)
                    knowledge["basis"] = "secondhand";
                string checkId = "whc_" + Guid.NewGuid().ToString("N");
                timer.Stop();
                Dictionary<string, object> result = new Dictionary<string, object>
                {
                    ["ok"] = true, ["checkId"] = checkId, ["campaignId"] = campaignId, ["timelineId"] = timelineId,
                    ["claim"] = claim, ["claimantId"] = claimantId, ["speakerId"] = speakerId, ["purpose"] = lookupOnly ? "historical_lookup" : purpose, ["claimFamily"] = family,
                    ["lookupOnly"] = lookupOnly, ["claimSourceEvidence"] = claimSpans,
                    ["objectiveVerdict"] = objectiveVerdict, ["speakerVerdict"] = speakerVerdict,
                    ["explanation"] = ReadString(verdict, "explanation", ""), ["evidenceEventIds"] = evidenceIds,
                    ["speakerEvidenceEventIds"] = speakerIds, ["matchedComponents"] = ReadStringList(verdict, "matchedComponents"),
                    ["mismatchedComponents"] = ReadStringList(verdict, "mismatchedComponents"),
                    ["unverifiedComponents"] = ReadStringList(verdict, "unverifiedComponents"),
                    ["speakerMatchedComponents"] = ReadStringList(speakerFinding, "matchedComponents"),
                    ["speakerUnverifiedComponents"] = ReadStringList(speakerFinding, "unverifiedComponents"),
                    ["speakerExplanation"] = ReadString(speakerFinding, "explanation", ""),
                    ["speakerMismatchedComponents"] = ReadStringList(speakerFinding, "mismatchedComponents"),
                    ["speakerKnowledge"] = knowledge,
                    ["reconciledBeliefIds"] = reconciledBeliefIds,
                    ["coverage"] = new Dictionary<string, object> { ["historyCompleteFromWorldDay"] = completeFrom, ["requestedFromDay"] = fromDay, ["complete"] = fromDay < 0 || completeFrom <= 0 || fromDay >= completeFrom },
                    ["minime"] = new Dictionary<string, object> { ["route"] = minimeRoute, ["rerank"] = minimeRerank },
                    ["semanticRetrieval"] = new Dictionary<string, object>
                    {
                        ["attempted"] = ReadBool(semanticHistory, "attempted", false), ["applied"] = ReadBool(semanticHistory, "applied", false),
                        ["reason"] = ReadString(semanticHistory, "reason", ""), ["resultCount"] = ReadInt(semanticHistory, "resultCount", 0),
                        ["durationMs"] = ReadLong(semanticHistory, "durationMs", 0)
                    },
                    ["candidateCount"] = candidates.Count, ["candidateEventIds"] = candidates.Select(x => ReadString(x, "event_id", "")).ToList(),
                    ["durationMs"] = timer.ElapsedMilliseconds, ["cached"] = false
                };
                if (verdict.TryGetValue("prisonerCountEvidence", out object countEvidence)) result["prisonerCountEvidence"] = countEvidence;
                if (speakerIds.Count > 0 && speakerFinding.TryGetValue("prisonerCountEvidence", out object speakerCount)) result["speakerPrisonerCountEvidence"] = speakerCount;
                WorldSimulationStore.InsertWorldHistoryClaimChecks(connection, new Dictionary<string, object>
                    {
                        ["id"] = checkId, ["campaign"] = campaignId, ["timeline"] = timelineId, ["day"] = worldDay,
                        ["claimant"] = claimantId, ["speaker"] = speakerId, ["claim"] = claim, ["purpose"] = purpose, ["family"] = family,
                        ["objective"] = objectiveVerdict, ["speakerVerdict"] = speakerVerdict, ["explanation"] = ReadString(verdict, "explanation", ""),
                        ["constraints"] = Json.Serialize(payload), ["evidence"] = Json.Serialize(evidenceIds), ["speakerEvidence"] = Json.Serialize(speakerIds),
                        ["minime"] = Json.Serialize(result["minime"]), ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    });
                lock (WorldHistoryCacheLock)
                {
                    if (WorldHistoryClaimCache.Count >= 256) WorldHistoryClaimCache.Remove(WorldHistoryClaimCache.Keys.First());
                    WorldHistoryClaimCache[cacheKey] = result;
                }
                return result;
            }
        }

        private static List<Dictionary<string, object>> QueryWorldHistoryCandidates(ReignDbConnection connection, string timelineId, string claim,
            string family, string claimantId, List<string> entityHints, string locationId, double fromDay, double toDay, int limit)
        {
            Dictionary<string, object> parameters = new Dictionary<string, object>
            {
                ["timeline"] = timelineId, ["location"] = locationId ?? "", ["from"] = fromDay, ["to"] = toDay <= 0 ? double.MaxValue : toDay,
                ["claimant"] = claimantId ?? "", ["limit"] = Math.Max(1, Math.Min(256, limit))
            };
            List<Dictionary<string, object>> rows = string.IsNullOrWhiteSpace(claimantId)
                ? WorldSimulationStore.SelectWorldHistoryEvents9(connection, parameters)
                : WorldSimulationStore.SelectWorldHistoryEntities(connection, parameters);
            List<string> ftsTerms = DialogueService.MemoryQueryTerms(claim).Where(x => x.Length > 2).Take(16).ToList();
            string ftsQuery = DialogueService.BuildFtsQuery(ftsTerms);
            if (!string.IsNullOrWhiteSpace(ftsQuery))
            {
                try
                {
                    List<Dictionary<string, object>> semanticRows = WorldSimulationStore.SelectWorldHistoryFts(connection, new Dictionary<string, object> { ["query"] = ftsQuery, ["timeline"] = timelineId, ["from"] = fromDay, ["to"] = toDay <= 0 ? double.MaxValue : toDay });
                    HashSet<string> seen = new HashSet<string>(rows.Select(x => ReadString(x, "event_id", "")), StringComparer.OrdinalIgnoreCase);
                    rows.AddRange(semanticRows.Where(x => seen.Add(ReadString(x, "event_id", ""))));
                }
                catch { }
            }
            List<string> terms = DialogueService.MemoryQueryTerms(claim).Concat(FamilyTerms(family)).Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToList();
            foreach (Dictionary<string, object> row in rows)
            {
                List<Dictionary<string, object>> entities = QueryWorldHistoryEntities(connection, ReadString(row, "event_id", ""));
                row["entities"] = entities;
                double score = HistoryTermScore(row, terms);
                if (entities.Any(x => string.Equals(ReadString(x, "entity_id", ""), claimantId, StringComparison.OrdinalIgnoreCase))) score += 8d;
                foreach (string id in entityHints ?? new List<string>()) if (entities.Any(x => string.Equals(ReadString(x, "entity_id", ""), id, StringComparison.OrdinalIgnoreCase))) score += 4d;
                if (EventMatchesFamily(ReadString(row, "event_type", ""), entities, family)) score += 10d;
                row["deterministicScore"] = score;
                row["combinedScore"] = score;
            }
            return rows.OrderByDescending(x => ReadDouble(x, "deterministicScore", 0d)).Take(limit).ToList();
        }

        internal static Dictionary<string, object> AdjudicateWorldHistoryClaim(string claim, string family, string claimantId,
            List<Dictionary<string, object>> candidates, double completeFrom, double fromDay)
        {
            var native = candidates.Where(row => ReadString(row, "source", "") == "bannerlord_native" && ReadString(row, "phase", "") == "completed").ToList();
            string verb = ClaimantDeed.Match(claim).Groups["verb"].Value.ToLowerInvariant();
            if (verb is "rescued" or "freed") return AssessPrisonerClaim(claim, true, claimantId, native);
            if (verb == "released" || verb.StartsWith("set ", StringComparison.Ordinal)) return AssessPrisonerClaim(claim, false, claimantId, native);
            if (family is "rescue" or "release") return HistoryFinding("insufficient_evidence", "The claimant did not assert this rescue or release.", Array.Empty<Dictionary<string, object>>());

            var related = native.Where(row => EventMatchesFamily(ReadString(row, "event_type", ""), ReadDictionaryList(row, "entities"), family)
                && ReadDictionaryList(row, "entities").Any(e => IsHero(e) && string.Equals(ReadString(e, "entity_id", ""), claimantId, StringComparison.OrdinalIgnoreCase))).ToList();
            if (related.Count == 0)
                return HistoryFinding(fromDay >= 0 && completeFrom > fromDay ? "history_incomplete" : "insufficient_evidence",
                    "No matching native record establishes this claimant's deed.", related);

            // A retrieved battle can witness an existential claim. Its rank/location cannot bind "the battle".
            Match battle = BattleClaim.Match(claim);
            if (battle.Success)
            {
                string action = battle.Groups["action"].Value.ToLowerInvariant();
                string[] roles = action switch
                {
                    "led" or "commanded" => new[] { "side_leader", "army_leader" },
                    "won" => new[] { "winner" },
                    "lost" => new[] { "loser" },
                    _ => new[] { "participant" }
                };
                var witnesses = related.Where(row => ReadString(row, "event_type", "") == "battle_completed" && MatchesClaimScope(battle, row)
                    && HasClaimantRole(row, claimantId, roles)).ToList();
                if (witnesses.Count > 0)
                    return HistoryFinding("verified", "A completed battle records the claimant in the stated role and scope.", witnesses, action + " in recorded battle");
            }
            if (verb is "married" or "killed")
            {
                var (type, role) = verb == "married" ? ("heroes_married", "spouse") : ("hero_killed", "killer");
                var witnesses = related.Where(row => ReadString(row, "event_type", "") == type && HasClaimantRole(row, claimantId, role)).ToList();
                if (witnesses.Count > 0)
                    return HistoryFinding("partially_verified", "The native record identifies the claimant's role. The stated counterpart or other qualifiers remain unverified.",
                        witnesses, role, "counterpart or qualifiers");
            }
            return HistoryFinding("partially_verified", "The claimant appears in a related event. Its roles do not establish the full assertion.",
                related, "recorded event involvement", "claimed role or qualifiers");
        }

        internal static Dictionary<string, object> ClassifyWorldHistoryClaim(string claim)
        {
            string q = ActionPipelineService.NormalizeLookup(claim);
            string purpose = HistoryClaimContainsTerm(q, "i did", "i was", "i fought", "i rescued", "i captured", "i killed") ? "self_claim"
                : HistoryClaimContainsTerm(q, "because of me", "my victory", "my doing", "credit", "hero") ? "credit_or_boast"
                : HistoryClaimContainsTerm(q, "was not there", "wasnt there", "elsewhere", "alibi") ? "alibi"
                : HistoryClaimContainsTerm(q, "he did", "she did", "they did", "accuse", "blame") ? "accusation"
                : HistoryClaimContainsTerm(q, "who was", "who did", "which lord") ? "identity_check" : "casual_recall";
            string family = HistoryClaimContainsTerm(q, "rescued", "rescue", "freed", "saved the prisoners") ? "rescue"
                : HistoryClaimContainsTerm(q, "released", "set free") ? "release"
                : HasMilitaryLeadershipClaim(q) ? "leadership"
                : HistoryClaimContainsTerm(q, "was at", "present at", "fought at", "took part") ? "presence"
                : HistoryClaimContainsTerm(q, "tournament", "champion") ? "tournament"
                : HistoryClaimContainsTerm(q, "won", "victory", "defeated") ? "victory"
                : HistoryClaimContainsTerm(q, "lost", "defeat") ? "defeat"
                : HistoryClaimContainsTerm(q, "conquered", "took the city", "captured the castle") ? "conquest"
                : HistoryClaimContainsTerm(q, "captured", "took prisoner") ? "capture"
                : HistoryClaimContainsTerm(q, "killed", "slew", "executed") ? "killing"
                : HistoryClaimContainsTerm(q, "wounded", "injured") ? "wounding"
                : HistoryClaimContainsTerm(q, "raided", "burned", "looted the village") ? "raid"
                : HistoryClaimContainsTerm(q, "besieged", "siege") ? "siege"
                : HistoryClaimContainsTerm(q, "defended", "held the walls") ? "defense"
                : HistoryClaimContainsTerm(q, "owned", "owner", "gave me the fief") ? "ownership"
                : HistoryClaimContainsTerm(q, "married", "wedding") ? "marriage"
                : HistoryClaimContainsTerm(q, "declared war", "made peace", "alliance", "treaty") ? "diplomacy"
                : HistoryClaimContainsTerm(q, "paid", "gave gold") ? "payment"
                : HistoryClaimContainsTerm(q, "traded", "sold", "bought") ? "trade"
                : HistoryClaimContainsTerm(q, "traveled", "travelled", "went to", "arrived", "entered", "left the city") ? "travel"
                : HistoryClaimContainsTerm(q, "met", "spoke with") ? "meeting" : "generic_participation";
            return new Dictionary<string, object> { ["purpose"] = purpose, ["claimFamily"] = family, ["method"] = "deterministic" };
        }

        private static Dictionary<string, object> TryMinimeHistoryRoute(string claim, string fallbackPurpose, string fallbackFamily)
        {
            Dictionary<string, object> status = new Dictionary<string, object> { ["applied"] = false, ["purpose"] = fallbackPurpose, ["claimFamily"] = fallbackFamily, ["method"] = "deterministic_fallback" };
            Dictionary<string, object> settings = SettingsService.LoadSettings();
            if (!ReadBool(settings, "enableMinimeMemoryWorker", true) || !ReadBool(settings, "enableMinimeMemoryReranking", true)) return status;
            try
            {
                List<Dictionary<string, object>> candidates = WorldHistoryPurposes.Select(x => new Dictionary<string, object> { ["id"] = "purpose:" + x, ["text"] = PurposeDescription(x) })
                    .Concat(WorldHistoryFamilies.Select(x => new Dictionary<string, object> { ["id"] = "family:" + x, ["text"] = FamilyDescription(x) })).ToList();
                string raw = DialogueService.PostJsonToUrl(ReadString(settings, "minimeRerankUrl", "http://127.0.0.1:8082/rerank"), Json.Serialize(new Dictionary<string, object>
                {
                    ["query"] = DialogueService.LimitText(claim, 1800), ["candidates"] = candidates, ["top_k"] = candidates.Count
                }), Math.Max(250, Math.Min(1500, ReadInt(settings, "minimeRerankTimeoutMs", 1500))));
                Dictionary<string, object> decoded = TryParseJsonObject(raw);
                List<Dictionary<string, object>> results = ReadDictionaryList(decoded, "results").Concat(ReadDictionaryList(decoded, "ranked")).Concat(ReadDictionaryList(decoded, "items")).ToList();
                List<Dictionary<string, object>> rankedPurposes = results.Where(x => ReadFirstString(x, "id", "candidate_id", "candidateId").StartsWith("purpose:"))
                    .OrderByDescending(x => ReadDouble(x, "score", ReadDouble(x, "similarity", 0d))).ToList();
                List<Dictionary<string, object>> rankedFamilies = results.Where(x => ReadFirstString(x, "id", "candidate_id", "candidateId").StartsWith("family:"))
                    .OrderByDescending(x => ReadDouble(x, "score", ReadDouble(x, "similarity", 0d))).ToList();
                Dictionary<string, object> bestPurpose = rankedPurposes.FirstOrDefault();
                Dictionary<string, object> bestFamily = rankedFamilies.FirstOrDefault();
                double purposeScore = bestPurpose == null ? 0d : ReadDouble(bestPurpose, "score", ReadDouble(bestPurpose, "similarity", 0d));
                double purposeMargin = rankedPurposes.Count < 2 ? purposeScore : purposeScore - ReadDouble(rankedPurposes[1], "score", ReadDouble(rankedPurposes[1], "similarity", 0d));
                double familyScore = bestFamily == null ? 0d : ReadDouble(bestFamily, "score", ReadDouble(bestFamily, "similarity", 0d));
                double familyMargin = rankedFamilies.Count < 2 ? familyScore : familyScore - ReadDouble(rankedFamilies[1], "score", ReadDouble(rankedFamilies[1], "similarity", 0d));
                string suggestedPurpose = bestPurpose == null ? "" : ReadFirstString(bestPurpose, "id", "candidate_id", "candidateId").Substring(8);
                string suggestedFamily = bestFamily == null ? "" : ReadFirstString(bestFamily, "id", "candidate_id", "candidateId").Substring(7);

                // Semantic routing may clarify an otherwise generic claim, but it never replaces an explicit deterministic classification.
                bool purposeOverride = fallbackPurpose == "casual_recall" && purposeScore >= 0.60d && purposeMargin >= 0.03d && suggestedPurpose != fallbackPurpose;
                bool familyOverride = fallbackFamily == "generic_participation" && familyScore >= 0.60d && familyMargin >= 0.03d && suggestedFamily != fallbackFamily;
                if (purposeOverride) status["purpose"] = suggestedPurpose;
                if (familyOverride) status["claimFamily"] = suggestedFamily;
                status["suggestedPurpose"] = suggestedPurpose;
                status["suggestedPurposeScore"] = Math.Round(purposeScore, 6);
                status["suggestedPurposeMargin"] = Math.Round(purposeMargin, 6);
                status["suggestedClaimFamily"] = suggestedFamily;
                status["suggestedClaimFamilyScore"] = Math.Round(familyScore, 6);
                status["suggestedClaimFamilyMargin"] = Math.Round(familyMargin, 6);
                status["purposeOverrideApplied"] = purposeOverride;
                status["familyOverrideApplied"] = familyOverride;
                status["applied"] = purposeOverride || familyOverride;
                status["method"] = ReadBool(status, "applied", false) ? "minime_generic_assist" : "deterministic_authoritative";
                status["results"] = results.Take(12).ToList();
            }
            catch (Exception ex) { status["error"] = DialogueService.LimitText(ex.Message, 500); }
            return status;
        }

        private static Dictionary<string, object> TryMinimeHistoryRerank(string claim, string purpose, string family, List<Dictionary<string, object>> candidates)
        {
            Dictionary<string, object> status = new Dictionary<string, object> { ["applied"] = false, ["scores"] = new Dictionary<string, object>(), ["candidateCount"] = candidates.Count };
            Dictionary<string, object> settings = SettingsService.LoadSettings();
            if (candidates.Count < 2 || !ReadBool(settings, "enableMinimeMemoryWorker", true) || !ReadBool(settings, "enableMinimeMemoryReranking", true)) return status;
            try
            {
                List<Dictionary<string, object>> outbound = candidates.Take(64).Select(x => new Dictionary<string, object>
                {
                    ["id"] = ReadString(x, "event_id", ""), ["text"] = DialogueService.LimitText(ReadString(x, "semantic_text", ReadString(x, "summary", "")), 1800)
                }).ToList();
                string query = "Purpose: " + purpose + ". Claim family: " + family + ". Find canonical evidence for: " + claim;
                string raw = DialogueService.PostJsonToUrl(ReadString(settings, "minimeRerankUrl", "http://127.0.0.1:8082/rerank"), Json.Serialize(new Dictionary<string, object>
                {
                    ["query"] = DialogueService.LimitText(query, 1800), ["candidates"] = outbound, ["top_k"] = outbound.Count
                }), Math.Max(250, Math.Min(1500, ReadInt(settings, "minimeRerankTimeoutMs", 1500))));
                Dictionary<string, object> decoded = TryParseJsonObject(raw);
                List<Dictionary<string, object>> results = ReadDictionaryList(decoded, "results").Concat(ReadDictionaryList(decoded, "ranked")).Concat(ReadDictionaryList(decoded, "items")).ToList();
                Dictionary<string, object> scores = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (Dictionary<string, object> result in results)
                {
                    string id = ReadFirstString(result, "id", "candidate_id", "candidateId");
                    if (!string.IsNullOrWhiteSpace(id)) scores[id] = DialogueService.ClampDouble(ReadDouble(result, "score", ReadDouble(result, "similarity", 0d)), -1d, 1d);
                }
                status["applied"] = scores.Count > 0; status["scores"] = scores; status["results"] = results.Take(64).ToList();
            }
            catch (Exception ex) { status["error"] = DialogueService.LimitText(ex.Message, 500); }
            return status;
        }

        private static void ApplyWorldHistoryMinimeScores(List<Dictionary<string, object>> candidates, Dictionary<string, object> rerank)
        {
            Dictionary<string, object> scores = ReadDictionary(rerank, "scores") ?? new Dictionary<string, object>();
            foreach (Dictionary<string, object> candidate in candidates)
            {
                string id = ReadString(candidate, "event_id", "");
                double semantic = scores.ContainsKey(id) ? Convert.ToDouble(scores[id], CultureInfo.InvariantCulture) : 0d;
                candidate["minimeScore"] = semantic;
                candidate["combinedScore"] = ReadDouble(candidate, "deterministicScore", 0d)
                    + Math.Max(0d, ReadDouble(candidate, "vectorSemanticScore", 0d)) * ReadDouble(SettingsService.LoadSettings(), "vectorScoreWeight", 30d)
                    + Math.Max(0d, semantic) * 5d;
            }
        }

        private static void ExpandHistoryCorrelations(ReignDbConnection connection, string timelineId, List<Dictionary<string, object>> candidates)
        {
            HashSet<string> present = new HashSet<string>(candidates.Select(x => ReadString(x, "event_id", "")), StringComparer.OrdinalIgnoreCase);
            foreach (string correlation in candidates.Select(x => ReadString(x, "correlation_id", "")).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList())
            {
                foreach (Dictionary<string, object> row in WorldSimulationStore.SelectWorldHistoryEvents10(connection, new Dictionary<string, object> { ["timeline"] = timelineId, ["correlation"] = correlation }))
                {
                    string id = ReadString(row, "event_id", "");
                    if (present.Add(id)) { row["entities"] = QueryWorldHistoryEntities(connection, id); row["deterministicScore"] = 1d; row["combinedScore"] = 1d; candidates.Add(row); }
                }
            }
        }

        internal static List<Dictionary<string, object>> QueryWorldHistoryEntities(ReignDbConnection connection, string eventId)
        {
            return WorldSimulationStore.SelectWorldHistoryEntities2(connection, new Dictionary<string, object> { ["id"] = eventId });
        }

        internal static string ActiveWorldHistoryTimeline(ReignDbConnection connection)
        {
            return ReadString(WorldSimulationStore.SelectWorldHistoryTimelines2(connection).FirstOrDefault(), "timeline_id", "main");
        }

        internal static string BuildWorldHistorySemanticText(string eventType, string phase, string summary, List<Dictionary<string, object>> entities, string location)
        {
            string roles = string.Join("; ", (entities ?? new List<Dictionary<string, object>>()).Take(80).Select(x =>
                FirstNonEmpty(ReadFirstString(x, "name", "nameSnapshot", "entityId", "id"), "unknown") + " was " + ReadString(x, "role", "participant") +
                (string.IsNullOrWhiteSpace(ReadString(x, "side", "")) ? "" : " on " + ReadString(x, "side", "") + " side")));
            return DialogueService.LimitText(eventType + " " + phase + " at " + location + ". " + summary + " Roles: " + roles, 12000);
        }

        internal static string ClassifyWorldHistoryCategory(string eventType)
        {
            string q = ActionPipelineService.NormalizeLookup(eventType);
            if (DialogueService.ContainsAny(q, "battle", "raid", "siege", "war", "army", "prisoner", "wounded", "killed")) return "warfare";
            if (DialogueService.ContainsAny(q, "marriage", "birth", "child", "relation", "clan")) return "personal_and_clan";
            if (DialogueService.ContainsAny(q, "trade", "item", "gold", "workshop", "caravan")) return "economy";
            if (DialogueService.ContainsAny(q, "settlement", "village", "governor", "building")) return "settlement";
            return "campaign";
        }

        internal static bool IsMajorWorldHistoryEvent(string eventType)
        {
            return DialogueService.ContainsAny(ActionPipelineService.NormalizeLookup(eventType), "war declared", "make peace", "alliance", "kingdom created", "kingdom destroyed", "ruling clan", "settlement owner", "marriage", "given birth", "hero killed", "rebellion");
        }

        internal static bool EventMatchesFamily(string eventType, List<Dictionary<string, object>> entities, string family)
        {
            string q = ActionPipelineService.NormalizeLookup(eventType + " " + string.Join(" ", (entities ?? new List<Dictionary<string, object>>()).Select(x => ReadString(x, "role", ""))));
            switch (family)
            {
                case "presence": case "leadership": case "victory": case "defeat": return DialogueService.ContainsAny(q, "battle", "raid", "siege", "hideout", "blockade");
                case "rescue": return DialogueService.ContainsAny(q, "rescue", "released prisoner", "direct rescuer", "assisting rescuer");
                case "release": return DialogueService.ContainsAny(q, "release", "freed");
                case "capture": return DialogueService.ContainsAny(q, "prisoner taken", "capture", "captor");
                case "killing": return DialogueService.ContainsAny(q, "killed", "killer", "execution");
                case "wounding": return DialogueService.ContainsAny(q, "wounded", "wound");
                case "raid": return DialogueService.ContainsAny(q, "raid", "village looted");
                case "siege": case "conquest": case "defense": return DialogueService.ContainsAny(q, "siege", "settlement owner", "conquest");
                case "ownership": return DialogueService.ContainsAny(q, "owner", "ownership", "workshop");
                case "marriage": return DialogueService.ContainsAny(q, "marriage", "married");
                case "diplomacy": return DialogueService.ContainsAny(q, "war declared", "peace", "alliance", "diplomacy", "treaty");
                case "payment": return DialogueService.ContainsAny(q, "gold", "payment", "paid");
                case "trade": return DialogueService.ContainsAny(q, "trade", "item sold", "barter");
                case "tournament": return DialogueService.ContainsAny(q, "tournament");
                case "travel": return DialogueService.ContainsAny(q, "settlement entered", "settlement left", "travel");
                case "meeting": return DialogueService.ContainsAny(q, "met", "conversation", "meeting");
                default: return true;
            }
        }

        internal static bool RoleContains(string role, params string[] values)
        {
            string q = ActionPipelineService.NormalizeLookup(role);
            return values.Any(x => q.Contains(ActionPipelineService.NormalizeLookup(x)));
        }

        internal static double HistoryTermScore(Dictionary<string, object> row, List<string> terms)
        {
            string text = ActionPipelineService.NormalizeLookup(ReadString(row, "semantic_text", "") + " " + ReadString(row, "summary", "") + " " + ReadString(row, "event_type", "") + " " + ReadString(row, "location_name", ""));
            return (terms ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Sum(x => text.Contains(ActionPipelineService.NormalizeLookup(x)) ? 1d : 0d);
        }

        internal static List<string> FamilyTerms(string family)
        {
            return FamilyDescription(family).Split(new[] { ' ', ',', '.', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(ActionPipelineService.NormalizeLookup).Where(x => x.Length > 3).Distinct().ToList();
        }

        private static string PurposeDescription(string purpose)
        {
            switch (purpose) { case "self_claim": return "The speaker claims personally to have done or witnessed a past act."; case "credit_or_boast": return "The speaker claims credit, leadership, heroism, or sole responsibility."; case "alibi": return "The speaker claims presence or absence to establish an alibi."; case "accusation": return "The speaker accuses another person of an act."; case "identity_check": return "The request asks which person performed an act."; default: return "The request casually recalls or asks about past events."; }
        }

        private static string FamilyDescription(string family)
        {
            return family.Replace('_', ' ') + " historical evidence, including exact actor, target, participant role, outcome, quantity, location, and time.";
        }

        internal static double ParseDoubleInvariant(string value, double fallback) { return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : fallback; }
        internal static int ParseIntInvariant(string value, int fallback) { return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback; }

#if !REIGN_EXCLUDE_VERIFICATION
        internal static Dictionary<string, object> RunWorldHistorySelfTests()
        {
            string campaignId = "wh_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string timelineId = "main";
            List<Dictionary<string, object>> events = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object>
                {
                    ["eventId"]="battle_test",["sequence"]=1,["worldDay"]=100d,["eventType"]="battle_completed",["phase"]="completed",["isComplete"]=true,["source"]="bannerlord_native",
                    ["locationId"]="settlement_test",["locationName"]="Test Field",["summary"]="The player fought and won a battle.",
                    ["entities"]=new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>{{"entityId","main_hero"},{"entityType","hero"},{"name","Player"},{"role","participant winner"},{"side","attacker"},{"kingdomId","kingdom_a"}},
                        new Dictionary<string, object>{{"entityId","lord_a"},{"entityType","hero"},{"name","Lord A"},{"role","leader commander winner"},{"side","attacker"},{"kingdomId","kingdom_a"}},
                        new Dictionary<string, object>{{"entityId","bandit_a"},{"entityType","party"},{"name","Bandits"},{"role","loser defender"},{"side","defender"}}
                    }
                },
                new Dictionary<string, object>
                {
                    ["eventId"]="rescue_test",["sequence"]=2,["worldDay"]=101d,["eventType"]="battle_completed",["phase"]="completed",["isComplete"]=true,["source"]="bannerlord_native",
                    ["locationId"]="town_a",["locationName"]="Sargot",
                    ["summary"]="The player directly rescued three captured lords.",
                    ["entities"]=new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>{{"entityId","main_hero"},{"entityType","hero"},{"name","Player"},{"role","direct_rescuer"},{"kingdomId","kingdom_a"}},
                        new Dictionary<string, object>{{"entityId","lord_a"},{"entityType","hero"},{"name","Witness"},{"role","participant"},{"kingdomId","kingdom_a"}},
                        new Dictionary<string, object>{{"entityId","lord_1"},{"entityType","hero"},{"name","Lord One"},{"role","rescued_prisoner beneficiary"}},
                        new Dictionary<string, object>{{"entityId","lord_2"},{"entityType","hero"},{"name","Lord Two"},{"role","rescued_prisoner beneficiary"}},
                        new Dictionary<string, object>{{"entityId","lord_3"},{"entityType","hero"},{"name","Lord Three"},{"role","rescued_prisoner beneficiary"}}
                    }
                }
            };
            Dictionary<string, object> ingest = WorldHistoryIngestBatchApi(new Dictionary<string, object>{{"campaignId",campaignId},{"timelineId",timelineId},{"historyCompleteFromWorldDay",90d},{"events",events}});
            Dictionary<string, object> duplicateIngest = WorldHistoryIngestBatchApi(new Dictionary<string, object>{{"campaignId",campaignId},{"timelineId",timelineId},{"historyCompleteFromWorldDay",90d},{"events",events}});
            Dictionary<string, object> presence = WorldHistoryVerifyApi(new Dictionary<string, object>{{"campaignId",campaignId},{"timelineId",timelineId},{"claim","I was at a battle at Test Field."},{"claimantId","main_hero"},{"speakerId","main_hero"},{"worldDay",101d}});
            Dictionary<string, object> leadership = WorldHistoryVerifyApi(new Dictionary<string, object>{{"campaignId",campaignId},{"timelineId",timelineId},{"claim","I led the battle at Test Field."},{"claimantId","main_hero"},{"speakerId","main_hero"},{"worldDay",101d}});
            Dictionary<string, object> rescue = WorldHistoryVerifyApi(new Dictionary<string, object>{{"campaignId",campaignId},{"timelineId",timelineId},{"claim","I rescued several prisoners."},{"claimantId","main_hero"},{"speakerId","main_hero"},{"worldDay",101d}});
            Dictionary<string, object> lookup = WorldHistoryVerifyApi(new Dictionary<string, object>{{"campaignId",campaignId},{"timelineId",timelineId},{"claim","What happened in the battle at Test Field according to canonical campaign history?"},{"claimantId",""},{"speakerId","main_hero"},{"worldDay",101d},{"lookupOnly",true}});
            List<Dictionary<string, object>> assertions = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object>{{"name","ingest"},{"passed",ReadInt(ingest,"accepted",0)==2}},
                new Dictionary<string, object>{{"name","batched_duplicate_ingest"},{"passed",ReadInt(duplicateIngest,"accepted",-1)==0
                    && ReadInt(duplicateIngest,"duplicates",0)==2}},
                new Dictionary<string, object>{{"name","presence"},{"passed",ReadString(presence,"objectiveVerdict","")=="verified"}},
                new Dictionary<string, object>{{"name","leadership_not_granted"},{"passed",ReadString(leadership,"objectiveVerdict","")=="partially_verified"}},
                new Dictionary<string, object>{{"name","multi_prisoner_rescue"},{"passed",ReadString(rescue,"objectiveVerdict","")=="verified"}},
                new Dictionary<string, object>{{"name","generic_lookup"},{"passed",ReadString(lookup,"objectiveVerdict","")=="found"
                    && ReadStringList(lookup,"evidenceEventIds").Contains("battle_test",StringComparer.OrdinalIgnoreCase)
                    && ReadDictionaryList(ReadDictionary(lookup,"speakerKnowledge"),"events").Any(x=>ReadString(x,"event_id","")=="battle_test")}}
            };
            assertions.AddRange(DialogueService.RunLieDetectionAssertions(campaignId, timelineId));
            assertions.AddRange(RunWorldHistoryRetentionAssertions());
            assertions.AddRange(DialogueService.RunWorldHistoryDialogueAssertions(campaignId, timelineId));
            try { ReignPostgreSqlStorage.DropCampaign(campaignId); } catch { }
            try { Directory.Delete(CampaignFileService.CampaignDirectory(campaignId), true); } catch { }
            return new Dictionary<string, object> { ["ok"] = assertions.All(x => ReadBool(x, "passed", false)), ["passed"] = assertions.All(x => ReadBool(x, "passed", false)), ["assertions"] = assertions };
        }
#endif

        internal static Dictionary<string, object> RunWorldHistoryStressTests(int rowCount = 1000000)
        {
            rowCount = Math.Max(1000, Math.Min(1000000, rowCount));
            string campaignId = "ws_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string timelineId = "stress_main";
            Stopwatch total = Stopwatch.StartNew();
            long queryMs = long.MaxValue;
            int queryCount = 0;
            try
            {
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    EnsureWorldHistorySchema(connection);
                    WorldSimulationStore.InsertWorldHistoryTimelines(connection, new Dictionary<string, object>
                    {
                        ["timeline"] = timelineId, ["campaign"] = campaignId, ["head"] = rowCount, ["now"] = DateTime.UtcNow.ToString("o")
                    });
                    using (ReignDbTransaction transaction = connection.BeginTransaction())
                    using (ReignDbCommand eventCommand = connection.CreateCommand())
                    using (ReignDbCommand entityCommand = connection.CreateCommand())
                    {
                        eventCommand.Transaction = transaction;
                        eventCommand.CommandText = WorldSimulationStore.InsertWorldHistoryEventsSql;
                        foreach (string name in new[] { "$id", "$campaign", "$timeline", "$sequence", "$day", "$type", "$correlation", "$location", "$summary", "$created" }) eventCommand.Parameters.AddWithValue(name, "");
                        entityCommand.Transaction = transaction;
                        entityCommand.CommandText = WorldSimulationStore.InsertWorldHistoryEntitiesSql;
                        entityCommand.Parameters.AddWithValue("$event", "");
                        string created = DateTime.UtcNow.ToString("o");
                        for (int i = 1; i <= rowCount; i++)
                        {
                            string id = "stress_" + i.ToString("D7", CultureInfo.InvariantCulture);
                            eventCommand.Parameters["$id"].Value = id;
                            eventCommand.Parameters["$campaign"].Value = campaignId;
                            eventCommand.Parameters["$timeline"].Value = timelineId;
                            eventCommand.Parameters["$sequence"].Value = i;
                            eventCommand.Parameters["$day"].Value = 1d + i / 100d;
                            eventCommand.Parameters["$type"].Value = i % 4 == 0 ? "battle_completed" : i % 4 == 1 ? "raid_completed" : i % 4 == 2 ? "settlement_entered" : "hero_prisoner_released";
                            eventCommand.Parameters["$correlation"].Value = "stress_corr_" + (i / 3).ToString(CultureInfo.InvariantCulture);
                            eventCommand.Parameters["$location"].Value = "settlement_" + (i % 250).ToString(CultureInfo.InvariantCulture);
                            eventCommand.Parameters["$summary"].Value = "Synthetic canonical history event " + i.ToString(CultureInfo.InvariantCulture);
                            eventCommand.Parameters["$created"].Value = created;
                            eventCommand.ExecuteNonQuery();
                            if (i % 10 == 0)
                            {
                                entityCommand.Parameters["$event"].Value = id;
                                entityCommand.ExecuteNonQuery();
                            }
                        }
                        transaction.Commit();
                    }
                    Stopwatch queryTimer = Stopwatch.StartNew();
                    queryCount = WorldSimulationStore.SelectWorldHistoryEntities3(connection, new Dictionary<string, object> { ["timeline"] = timelineId, ["from"] = 5000d, ["to"] = 10001d }).Count;
                    queryTimer.Stop();
                    queryMs = queryTimer.ElapsedMilliseconds;
                }
            }
            finally
            {
                total.Stop();
                try { ReignPostgreSqlStorage.DropCampaign(campaignId); } catch { }
                try { Directory.Delete(CampaignFileService.CampaignDirectory(campaignId), true); } catch { }
            }
            bool passed = queryCount > 0 && queryMs < 250;
            return new Dictionary<string, object>
            {
                ["ok"] = passed, ["passed"] = passed, ["rowCount"] = rowCount, ["queryCount"] = queryCount,
                ["queryMs"] = queryMs, ["totalMs"] = total.ElapsedMilliseconds, ["targetQueryMs"] = 250
            };
        }
    }
}
