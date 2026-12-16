using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace ReignServer
{
    // Per-campaign versioned schema migrations (docs/server/CampaignMigrations.md).
    // The version lives in the campaign schema's own schema_meta, so Save Sync
    // snapshots and imported archives carry it and are upgraded when reopened.
    internal static partial class PersistenceService
    {
        internal const string CampaignMigrationVersionKey = "campaign_migration_version";
        internal const int PlayerApproachSchemaMigrationVersion = 2;
        internal const int CorrespondenceArrivalHistoryMigrationVersion = 3;
        private const int ForeignAgentOccurrenceMigrationVersion = 4;
        private const int ForeignAgentDisruptionReceiptMigrationVersion = 5;
        internal const int ArrestEffectReceiptMigrationVersion = 6;
        private const int PoliticalPressureDailyProducerMigrationVersion = 7;
        internal const int NativeEditorOwnershipCampaignMigrationVersion = 8;
        internal const int ArrestLateEvidenceReceiptMigrationVersion = 9;
        private const int PlayerRelationshipGainMigrationVersion = 10;
        private const int WitnessedReputationMigrationVersion = 11;
        private const int RulerNobleWeekMigrationVersion = 12;
        private const int PlayerCourtAttentionMigrationVersion = 13;
        private const int WitnessArrivalMigrationVersion = 14;
        private const int WitnessOpinionMigrationVersion = 15;
        private const int RelationshipDisclosureMigrationVersion = 16;
        private const int SpymasterWitnessMigrationVersion = 17;
        private const int PlayerReputationLogMigrationVersion = 18;
        private const int FundedOfficeHistoryMigrationVersion = 19;
        private const int NativePlayerRelationMigrationVersion = 20;
        private const int WitnessConfirmationMigrationVersion = 21;
        private const int WitnessInquiryIndexMigrationVersion = 22;
        private const int OrdinaryWitnessNewsMigrationVersion = 23;

        private sealed class CampaignSchemaMigration
        {
            internal CampaignSchemaMigration(int version, string name,
                Action<ReignDbConnection> apply)
            {
                Version = version;
                Name = name;
                Apply = apply;
            }

            internal int Version { get; }
            internal string Name { get; }
            internal Action<ReignDbConnection> Apply { get; }
        }

        // Ordered and append-only: never renumber, reorder or edit a shipped entry.
        private static readonly CampaignSchemaMigration[] CampaignSchemaMigrations =
        {
            // The core baseline. ApplyCampaignBaselineSchema applies its DDL on
            // every cold open (it also reconciles the semantic provider
            // generation), so this entry only records the version.
            new CampaignSchemaMigration(1, "core_baseline", null),
            new CampaignSchemaMigration(PlayerApproachSchemaMigrationVersion,
                "player_approach_tables", RelationshipsService.ApplyPlayerApproachSchemaDdl),
            new CampaignSchemaMigration(CorrespondenceArrivalHistoryMigrationVersion,
                "correspondence_arrival_history", RelationshipsSchema.ApplyCorrespondenceArrivalHistoryDdl),
            new CampaignSchemaMigration(ForeignAgentOccurrenceMigrationVersion,
                "foreign_agent_occurrence", ApplyForeignAgentOccurrenceDdl),
            new CampaignSchemaMigration(ForeignAgentDisruptionReceiptMigrationVersion,
                "foreign_agent_disruption_receipts", ApplyForeignAgentDisruptionReceiptDdl),
            new CampaignSchemaMigration(ArrestEffectReceiptMigrationVersion,
                "arrest_effect_receipts", WorldSimulationStore.ApplyArrestEffectReceiptSchemaDdl),
            new CampaignSchemaMigration(PoliticalPressureDailyProducerMigrationVersion,
                "political_pressure_daily_producers", DiplomacyStore.CreatePoliticalPressureDailyProducerSchema),
            new CampaignSchemaMigration(NativeEditorOwnershipCampaignMigrationVersion,
                "native_editor_ownership", CharactersSchema.ApplyNativeEditorOwnershipMigration),
            new CampaignSchemaMigration(ArrestLateEvidenceReceiptMigrationVersion,
                "arrest_late_evidence_receipts", WorldSimulationStore.ApplyArrestLateEvidenceReceiptSchemaDdl),
            new CampaignSchemaMigration(PlayerRelationshipGainMigrationVersion,
                "player_relationship_gain_receipts", RelationshipsStore.ApplyPlayerRelationshipGainSchema),
            new CampaignSchemaMigration(WitnessedReputationMigrationVersion,
                "witnessed_reputation", ReputationStore.ApplyWitnessedReputationSchema),
            new CampaignSchemaMigration(RulerNobleWeekMigrationVersion,
                "weekly_ruler_noble_relations", RelationshipsStore.ApplyRulerWeekSchema),
            new CampaignSchemaMigration(PlayerCourtAttentionMigrationVersion,
                "court_attention_receipts", ReputationStore.ApplyCourtAttentionSchema),
            new CampaignSchemaMigration(WitnessArrivalMigrationVersion,
                "witness_arrival_queue", ReputationStore.ApplyWitnessArrivalSchema),
            new CampaignSchemaMigration(WitnessOpinionMigrationVersion,
                "witness_opinion_directions", ReputationStore.ApplyWitnessOpinionSchema),
            new CampaignSchemaMigration(RelationshipDisclosureMigrationVersion,
                "relationship_contact_days", RelationshipsStore.ApplyDisclosureSchema),
            new CampaignSchemaMigration(SpymasterWitnessMigrationVersion,
                "spymaster_witness_operations", SpymasterStore.ApplyWitnessOperationSchema),
            new CampaignSchemaMigration(PlayerReputationLogMigrationVersion,
                "player_reputation_log_indexes", ReputationStore.ApplyPlayerLogIndexes),
            new CampaignSchemaMigration(FundedOfficeHistoryMigrationVersion,
                "witness_house_and_funded_office", SpymasterStore.ApplyFundedOfficeSchema),
            new CampaignSchemaMigration(NativePlayerRelationMigrationVersion,
                "native_player_relation_receipts", RelationshipsStore.ApplyNativePlayerAwardSchema),
            new CampaignSchemaMigration(WitnessConfirmationMigrationVersion,
                "independent_witness_confirmation", ReputationStore.ApplyWitnessConfirmationSchema),
            new CampaignSchemaMigration(WitnessInquiryIndexMigrationVersion,
                "witness_inquiry_name_lookup", ReputationStore.ApplyWitnessInquiryIndex),
            new CampaignSchemaMigration(OrdinaryWitnessNewsMigrationVersion,
                "ordinary_witness_news", ReputationStore.ApplyOrdinaryWitnessNewsSchema),
        };

        internal static int LatestCampaignMigrationVersion =>
            CampaignSchemaMigrations[CampaignSchemaMigrations.Length - 1].Version;

        // Migration 1: the core campaign schema created on the first open.
        // Every step is idempotent and re-run on each cold open, exactly as
        // before versioned migrations existed. Do not add new DDL here; append
        // a numbered migration instead.
        internal static void ApplyCampaignBaselineSchema(ReignDbConnection connection,
            string campaignId, string providerGeneration)
        {
            ReignDatabase.EnsureMemorySchema(connection);
            ReignDatabase.CampaignSchemaAfterMemoryForTests?.Invoke();
            DialogueService.EnsureCategorizedMemorySchema(connection);
            WorldSimulationService.EnsureWorldHistorySchema(connection);
            DialogueService.EnsureSemanticMemorySchema(connection, providerGeneration);
            DialogueService.RunCategorizedMemoryMigration(connection, campaignId);
            // Repair legacy scalar memories once, outside warm reads.
            ReignDatabase.ExecuteSql(connection, @"DELETE FROM memories
WHERE source='dialogue_llm'
  AND lower(trim(summary)) IN ('0','1','true','false','null','undefined');");
        }

        private static void ApplyForeignAgentOccurrenceDdl(ReignDbConnection connection)
        {
            ReignDatabase.ExecuteSql(connection, @"CREATE TABLE IF NOT EXISTS foreign_agent_assignments (
campaign_id TEXT NOT NULL,timeline_id TEXT NOT NULL,agent_hero_id TEXT NOT NULL,sponsor_kingdom_id TEXT NOT NULL,
sponsor_ruler_id TEXT NOT NULL DEFAULT '',settlement_id TEXT NOT NULL DEFAULT '',is_notable INTEGER NOT NULL DEFAULT 0,
status TEXT NOT NULL DEFAULT 'dormant',recruited_day REAL NOT NULL,next_action_day REAL NOT NULL DEFAULT -1,
last_action_day REAL NOT NULL DEFAULT -1,payload_json TEXT NOT NULL DEFAULT '{}',updated_ts INTEGER NOT NULL,
assignment_id TEXT NOT NULL DEFAULT '',
PRIMARY KEY(campaign_id,timeline_id,agent_hero_id));");
            // Existing backups retain their rows and get an empty identifier. A server
            // rollback preserves the column and old inserts take the same default.
            ReignDatabase.ExecuteSql(connection, "ALTER TABLE foreign_agent_assignments ADD COLUMN IF NOT EXISTS assignment_id TEXT NOT NULL DEFAULT '';");
            ReignDatabase.ExecuteSql(connection, "CREATE INDEX IF NOT EXISTS idx_foreign_agents_sponsor ON foreign_agent_assignments(campaign_id,timeline_id,sponsor_kingdom_id,status);");
        }

        private static void ApplyForeignAgentDisruptionReceiptDdl(ReignDbConnection connection)
        {
            ReignDatabase.ExecuteSql(connection, @"CREATE TABLE IF NOT EXISTS foreign_agent_disruption_receipts (
campaign_id TEXT NOT NULL,timeline_id TEXT NOT NULL,restore_generation TEXT NOT NULL,action_id TEXT NOT NULL,
assignment_id TEXT NOT NULL,scheduled_due_day DOUBLE PRECISION NOT NULL,issued_day DOUBLE PRECISION NOT NULL,
expires_day DOUBLE PRECISION NOT NULL,action_json TEXT NOT NULL,
CHECK(scheduled_due_day<=issued_day AND issued_day<=expires_day),
PRIMARY KEY(campaign_id,timeline_id,restore_generation,action_id));");
        }

        // Read-only migration preview adapted from RANGROO #210. Opening an
        // unregistered campaign or running schema initialization is forbidden here.
        internal static Dictionary<string, object> PreviewCampaignMigration(string campaignId)
        {
            var result = new Dictionary<string, object>
            {
                ["ok"] = false, ["status"] = "unavailable",
                ["requiredVersion"] = LatestCampaignMigrationVersion
            };
            if (string.IsNullOrWhiteSpace(campaignId)) return result;
            using var connection = ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(
                campaignId, initializeInfrastructure: false, boundedMaintenance: true);
            if (connection == null) return result;
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SET TRANSACTION READ ONLY";
            command.ExecuteNonQuery();
            command.CommandText = "SELECT to_regclass('schema_meta') IS NOT NULL";
            if (command.ExecuteScalar() is not true) return result;
            command.CommandText = "SELECT value FROM schema_meta WHERE key=@key";
            command.Parameters.AddWithValue("key", CampaignMigrationVersionKey);
            object marker = command.ExecuteScalar();
            int version = 0;
            if (marker != null && !int.TryParse(marker.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out version))
            {
                result["status"] = "invalid_marker";
                return result;
            }
            result["currentVersion"] = version;
            result["ok"] = version <= LatestCampaignMigrationVersion;
            result["status"] = version > LatestCampaignMigrationVersion ? "newer_than_server"
                : version == LatestCampaignMigrationVersion ? "current" : "pending";
            result["pending"] = CampaignSchemaMigrations.Where(step => step.Version > version)
                .Select(step => new Dictionary<string, object> { ["version"] = step.Version, ["name"] = step.Name }).ToList();
            return result;
        }

        // Applies every numbered migration above the schema's recorded version.
        // Requires the baseline (schema_meta) to exist. Each migration runs in
        // its own transaction under the campaign schema mutation advisory lock
        // and re-reads the version after taking it, so concurrent openers
        // (threads or processes) apply each migration exactly once. A schema
        // recorded at a newer version than this server knows is left untouched.
        // Returns the schema's resulting version.
        internal static int ApplyCampaignSchemaMigrations(ReignDbConnection connection,
            List<int> applied = null)
        {
            int current = ReadCampaignMigrationVersion(connection, null);
            if (current >= LatestCampaignMigrationVersion)
                return current;
            foreach (CampaignSchemaMigration migration in CampaignSchemaMigrations)
            {
                if (migration.Version <= current)
                    continue;
                if (ApplyCampaignSchemaMigration(connection, migration))
                    applied?.Add(migration.Version);
            }
            return Math.Max(current, LatestCampaignMigrationVersion);
        }

        private static bool ApplyCampaignSchemaMigration(ReignDbConnection connection,
            CampaignSchemaMigration migration)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Statements must not retry individually inside the
                    // migration transaction; the whole migration retries.
                    using (new ReignDatabase.SqlStatementRetrySuppression(connection))
                    using (ReignDbTransaction transaction = connection.BeginTransaction())
                    {
                        AcquirePostgreSqlTransactionMutationLock(connection, transaction);
                        if (ReadCampaignMigrationVersion(connection, transaction) >= migration.Version)
                        {
                            transaction.Rollback();
                            return false;
                        }
                        migration.Apply?.Invoke(connection);
                        ReignDatabase.ExecuteSql(connection,
                            "INSERT OR REPLACE INTO schema_meta(key,value) VALUES($key,$value);",
                            new Dictionary<string, object>
                            {
                                ["key"] = CampaignMigrationVersionKey,
                                ["value"] = migration.Version.ToString(CultureInfo.InvariantCulture)
                            }, transaction);
                        transaction.Commit();
                    }
                    OperationsService.LogOperational("campaign.schema_migration_applied", new Dictionary<string, object>
                    {
                        ["campaignId"] = ReignPostgreSqlStorage.CampaignIdForConnection(connection),
                        ["version"] = migration.Version,
                        ["name"] = migration.Name
                    });
                    return true;
                }
                catch (Exception ex) when (IsTransientDatabaseContention(ex) && attempt < 4)
                {
                    Thread.Sleep(25 * (attempt + 1));
                }
            }
        }

        // Open-without-initialization callers must never mint authority or issue DDL.
        internal static bool IsNativeEditorOwnershipSchemaReady(ReignDbConnection connection, ReignDbTransaction transaction = null) =>
            CharactersSchema.NativeEditorOwnershipShapeReady(connection, transaction)
            && ReadCampaignMigrationVersion(connection, transaction) >= NativeEditorOwnershipCampaignMigrationVersion;

        private static int ReadCampaignMigrationVersion(ReignDbConnection connection,
            ReignDbTransaction transaction)
        {
            string value = ReadString(ReignDatabase.QuerySql(connection,
                "SELECT value FROM schema_meta WHERE key=$key LIMIT 1;",
                new Dictionary<string, object> { ["key"] = CampaignMigrationVersionKey },
                transaction).FirstOrDefault(), "value", "");
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
                out int version) ? version : 0;
        }

        // Records the in-memory fast path that lets migration-owned Ensure*
        // methods skip their DDL. InvalidateCampaignSchemaCaches clears it.
        internal static void MarkCampaignMigrationsReady(ReignDbConnection connection,
            int version)
        {
            string campaignId = ReignPostgreSqlStorage.CampaignIdForConnection(connection);
            if (string.IsNullOrWhiteSpace(campaignId))
                return;
            int ready = Math.Min(version, LatestCampaignMigrationVersion);
            for (int value = 1; value <= ready; value++)
                Program.PostgreSqlComponentSchemaFastPaths[CampaignMigrationFastPathKey(campaignId, value)] = 0;
        }

        internal static bool IsCampaignMigrationReady(ReignDbConnection connection, int version)
        {
            string campaignId = ReignPostgreSqlStorage.CampaignIdForConnection(connection);
            return !string.IsNullOrWhiteSpace(campaignId)
                && Program.PostgreSqlComponentSchemaFastPaths.ContainsKey(
                    CampaignMigrationFastPathKey(campaignId, version));
        }

        private static string CampaignMigrationFastPathKey(string campaignId, int version) =>
            campaignId + "|" + CampaignMigrationVersionKey + "|"
            + version.ToString(CultureInfo.InvariantCulture);
    }
}
