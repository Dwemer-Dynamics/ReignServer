using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        internal static void EnsureCategorizedMemorySchema(ReignDbConnection connection)
        {
            DialogueSchema.EnsureColumnEventsEventCategory(connection);
            DialogueSchema.EnsureColumnEventsEventSubtype(connection);
            DialogueSchema.EnsureColumnMemoriesMemoryDomain(connection);
            DialogueSchema.EnsureColumnSummariesMemoryLane(connection);

            DialogueSchema.CreateKnowledgeReceipts(connection);
            DialogueSchema.CreateIndexKnowledgeReceiptsNpc(connection);
            DialogueSchema.CreateIndexKnowledgeReceiptsEvent(connection);

            DialogueSchema.EnsureConversationTables(connection);
            EnsureChatViewSchema(connection);
            DialogueSchema.CreateConversationTurnFts(connection);

            DialogueSchema.CreateMemorySources(connection);
            DialogueSchema.CreateIndexMemorySourcesSource(connection);
        }

        internal static void RunCategorizedMemoryMigration(ReignDbConnection connection, string campaignId)
        {
            Dictionary<string, object> applied = DialogueStore.SelectSchemaMeta2(connection).FirstOrDefault();
            if (!string.Equals(ReadString(applied, "value", ""), "complete", StringComparison.OrdinalIgnoreCase))
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (Dictionary<string, object> row in DialogueStore.SelectEvents(connection))
                {
                    Dictionary<string, object> payload = TryParseJsonObject(ReadString(row, "payload_json", "")) ?? new Dictionary<string, object>();
                    string eventType = ReadString(row, "event_type", "unknown");
                    string summary = ReadString(row, "summary", "");
                    DialogueStore.UpdateEvents(connection, new Dictionary<string, object>
                        {
                            ["category"] = ClassifyEventCategory(eventType, payload, summary),
                            ["subtype"] = ClassifyEventSubtype(eventType, summary),
                            ["id"] = ReadString(row, "event_id", "")
                        });
                }

                foreach (Dictionary<string, object> row in DialogueStore.SelectMemories4(connection))
                {
                    string domain = ClassifyMemoryDomain(row);
                    DialogueStore.UpdateMemories(connection, new Dictionary<string, object> { ["domain"] = domain, ["id"] = ReadString(row, "memory_id", "") });
                }

                MigrateLegacyPublicProjections(connection, now);
                ImportLegacyConversationHistory(connection, campaignId);
                RebuildCategorizedSearchIndexes(connection);
                DialogueStore.UpsertSchemaMeta2(connection);
            }

            RunMemoryDomainV2Migration(connection);
            RunConversationTurnPayloadV2Migration(connection);
            RunPlayerLieDetectionRemovalMigration(connection);
        }

        private static void RunMemoryDomainV2Migration(ReignDbConnection connection)
        {
            Dictionary<string, object> applied = DialogueStore.SelectSchemaMeta3(connection).FirstOrDefault();
            if (string.Equals(ReadString(applied, "value", ""), "complete", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (Dictionary<string, object> row in DialogueStore.SelectMemories4(connection))
            {
                Dictionary<string, object> payload = TryParseJsonObject(ReadString(row, "payload_json", "")) ?? new Dictionary<string, object>();
                string eventType = ReadFirstString(payload, "eventType", "event_type", "type");
                string eventCategory = FirstNonEmpty(ReadFirstString(payload, "eventCategory", "event_category"),
                    ClassifyEventCategory(eventType, payload, ReadString(row, "summary", "")));
                string domain = DialogueService.MemoryDomainForWorldEventProjection(eventCategory, eventType,
                    ReadString(row, "memory_type", ""), ReadString(row, "summary", ""),
                    DialogueService.TextListFromJson(ReadString(row, "tags_json", "[]")), ReadString(row, "source", ""));
                DialogueStore.UpdateMemories(connection, new Dictionary<string, object> { ["domain"] = domain, ["id"] = ReadString(row, "memory_id", "") });
            }
            DialogueStore.UpsertSchemaMeta3(connection);
        }

        private static void RunConversationTurnPayloadV2Migration(ReignDbConnection connection)
        {
            Dictionary<string, object> applied = DialogueStore.SelectSchemaMeta4(connection).FirstOrDefault();
            if (string.Equals(ReadString(applied, "value", ""), "complete", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Dictionary<string, object> result = CompactConversationTurnPayloadRows(connection);
            DialogueStore.UpsertSchemaMeta4(connection);
            if (ReadLong(result, "bytesRemoved", 0L) > 0)
            {
                DialogueStore.UpsertSchemaMeta5(connection);
            }
        }
    }
}
