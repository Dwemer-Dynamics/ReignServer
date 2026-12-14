using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace ReignServer
{
    internal static partial class PersistenceService
    {
        internal static List<Dictionary<string, object>>
            RunPostgreSqlStorageSelfTests()
        {
            List<Dictionary<string, object>> results =
                new List<Dictionary<string, object>>();
            Action<string, bool, string> add =
                (id, passed, summary) => results.Add(
                    new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["passed"] = passed,
                        ["suite"] = "postgresql_storage",
                        ["caseId"] = id,
                        ["name"] = id,
                        ["summary"] = summary,
                        ["durationMs"] = 0
                    });
            string token = Guid.NewGuid().ToString("N").Substring(0, 10);
            string campaignId = "__postgres_test_" + token;
            string pointId = "point_" + token;
            try
            {
                Dictionary<string, object> diagnostics =
                    ReignPostgreSqlStorage.Diagnostics();
                add("database_identity",
                    ReadString(diagnostics, "database", "")
                        == ReignPostgreSqlStorage.Options.Database
                    && ReadString(diagnostics, "encoding", "")
                        .Equals("UTF8", StringComparison.OrdinalIgnoreCase)
                    && ReadString(diagnostics, "ownerUser", "") == ReignPostgreSqlStorage.Options.Username
                    && ReadString(diagnostics, "databaseOwner", "") == ReignPostgreSqlStorage.Options.Username,
                    "Reign connects to the exact environment-authorized UTF-8 PostgreSQL database as its configured owner.");

                using (var connection = ReignPostgreSqlStorage.OpenMetadataConnection())
                {
                    int first = ReignPostgreSqlStorage.ApplyInfrastructureMigrations(connection);
                    int repeated = ReignPostgreSqlStorage.ApplyInfrastructureMigrations(connection);
                    add("database_version_update_idempotent",
                        first == ReignPostgreSqlStorage.RequiredDatabaseSchemaVersion && repeated == first,
                        "Repeated database update checks retain the required schema version.");
                }
                bool newerSchemaRejected = false;
                try { ReignPostgreSqlStorage.ValidateDatabaseSchemaVersion(ReignPostgreSqlStorage.RequiredDatabaseSchemaVersion + 1); }
                catch (InvalidOperationException) { newerSchemaRejected = true; }
                add("database_version_downgrade_guard", newerSchemaRejected,
                    "Older server code rejects a newer database schema before changing it.");

                using (ReignDbConnection connection =
                    ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    ReignDatabase.ExecuteSql(connection,
                        @"CREATE TABLE IF NOT EXISTS postgresql_probe(
probe_id TEXT PRIMARY KEY,payload TEXT NOT NULL);");
                    ReignDatabase.ExecuteSql(connection,
                        @"INSERT OR REPLACE INTO postgresql_probe(
probe_id,payload) VALUES('state','before');");
                    ReignDatabase.ExecuteSql(connection,
                        "CREATE INDEX postgresql_probe_payload_a ON postgresql_probe(payload);");
                    ReignDatabase.ExecuteSql(connection,
                        "CREATE INDEX postgresql_probe_payload_b ON postgresql_probe(payload);");
                }
                int removedIndexes =
                    ReignPostgreSqlStorage.DeduplicateCampaignIndexes(
                        campaignId);
                int payloadIndexes;
                using (ReignDbConnection connection =
                    ReignDatabase.OpenCampaignConnection(campaignId))
                    payloadIndexes = ReadInt(ReignDatabase.QuerySql(connection, @"
SELECT COUNT(*) AS count FROM pg_indexes
WHERE schemaname=current_schema() AND tablename='postgresql_probe'
AND indexdef LIKE '%(payload)%';").FirstOrDefault(), "count", 0);
                add("structural_index_deduplication",
                    removedIndexes == 1 && payloadIndexes == 1,
                    "Structurally equivalent PostgreSQL indexes collapse to one canonical physical index.");
                ReignPostgreSqlStorage.CloneCampaignToSnapshot(
                    campaignId, pointId);
                using (ReignDbConnection connection =
                    ReignDatabase.OpenCampaignConnection(campaignId))
                    ReignDatabase.ExecuteSql(connection,
                        "UPDATE postgresql_probe SET payload='after' WHERE probe_id='state';");
                ReignPostgreSqlStorage.RestoreCampaignSnapshot(
                    campaignId, pointId);
                string restored;
                using (ReignDbConnection connection =
                    ReignDatabase.OpenCampaignConnection(campaignId))
                    restored = ReadString(ReignDatabase.QuerySql(connection,
                        "SELECT payload FROM postgresql_probe WHERE probe_id='state';")
                        .FirstOrDefault(), "payload", "");
                add("schema_snapshot_round_trip",
                    restored == "before"
                    && ReignPostgreSqlStorage.SnapshotExists(
                        campaignId, pointId),
                    "Campaign schema cloning and restoration preserve the exact stored state.");

                add("campaign_registry_authoritative",
                    ReignPostgreSqlStorage.CampaignExists(campaignId),
                    "Campaign discovery is backed by the PostgreSQL registry.");

                Dictionary<string, object> metadata =
                    ReignPostgreSqlStorage.ListCampaignMetadata().Single(row =>
                        ReadString(row, "campaignId", "") == campaignId);
                add("campaign_metadata_without_storage_scan",
                    ReadString(metadata, "schemaName", "") ==
                        ReignPostgreSqlStorage.CampaignSchemaName(campaignId)
                    && ReadLong(metadata, "snapshotCount", 0) == 1
                    && !metadata.ContainsKey("databaseBytes")
                    && !string.IsNullOrWhiteSpace(ReadString(metadata, "updatedUtc", "")),
                    "Routine discovery preserves registry identity, order metadata and snapshot counts without requesting or fabricating database sizes.");

                for (int index = 0; index < 17; index++)
                    ReignPostgreSqlStorage.CloneCampaignToSnapshot(
                        campaignId, "drop_" + index.ToString(
                            CultureInfo.InvariantCulture) + "_" + token);
                ReignPostgreSqlStorage.DropCampaign(campaignId);
                add("multi_snapshot_campaign_drop_is_bounded",
                    !ReignPostgreSqlStorage.CampaignExists(campaignId)
                    && ReignPostgreSqlStorage.ListSnapshots(campaignId).Count == 0,
                    "Campaign retirement drops many Save Sync schemas in bounded transactions and removes their metadata without exhausting a single PostgreSQL lock transaction.");
            }
            catch (Exception ex)
            {
                add("postgresql_storage_exception", false, ex.ToString());
            }
            finally
            {
                try
                {
                    ReignPostgreSqlStorage.DropCampaign(campaignId);
                }
                catch { }
                TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaignId));
                TryDeleteDirectory(SaveSyncCampaignRoot(campaignId));
            }
            RunCampaignCleanupScopeSelfTests(add);
            return results;
        }

        private static HashSet<string> RegisteredCampaignIdsForSelfTest()
        {
            return new HashSet<string>(
                ReignPostgreSqlStorage.ListCampaignMetadata()
                    .Select(row => ReadString(row, "campaignId", "")),
                StringComparer.OrdinalIgnoreCase);
        }

        // Cleanup must remove only the campaigns its own run or process owns: a verification run's
        // sweep keeps campaigns other processes or live requests created during the run, and startup
        // cleanup keeps internal campaigns another live process still owns.
        private static void RunCampaignCleanupScopeSelfTests(Action<string, bool, string> add)
        {
            string token = Guid.NewGuid().ToString("N").Substring(0, 10);
            string runInternal = "__sweep_run_" + token;
            string runReal = "sweep_run_" + token;
            string liveReal = "sweep_live_" + token;
            string backgroundInternal = "__sweep_background_" + token;
            string foreignInternal = "__sweep_foreign_" + token;
            try
            {
                HashSet<string> preexisting = RegisteredCampaignIdsForSelfTest();
                CampaignCreationScope scope =
                    ReignPostgreSqlStorage.BeginCampaignCreationScope();
                try
                {
                    using (ReignPostgreSqlStorage.OpenCampaignConnection(runInternal)) { }
                    using (ReignPostgreSqlStorage.OpenCampaignConnection(runReal)) { }
                    // Work in this process that does not carry the run's context: a live
                    // game request (real campaign) and background work (internal campaign).
                    using (ExecutionContext.SuppressFlow())
                    {
                        Task.Run(() =>
                        {
                            using (ReignPostgreSqlStorage.OpenCampaignConnection(liveReal)) { }
                            using (ReignPostgreSqlStorage.OpenCampaignConnection(backgroundInternal)) { }
                        }).Wait();
                    }
                    // Another server process registers its own fixture campaign meanwhile.
                    string foreignSchema =
                        ReignPostgreSqlStorage.CampaignSchemaName(foreignInternal);
                    using (NpgsqlConnection other =
                        ReignPostgreSqlStorage.OpenCampaignOwnerSessionConnection())
                    {
                        using (NpgsqlCommand command = new NpgsqlCommand(
                            "CREATE SCHEMA IF NOT EXISTS \"" + foreignSchema + "\";", other))
                            command.ExecuteNonQuery();
                        using (NpgsqlCommand command = new NpgsqlCommand(@"
INSERT INTO reign_meta.campaign_registry(campaign_id,schema_name,created_utc,updated_utc)
VALUES(@campaign_id,@schema_name,now(),now());", other))
                        {
                            command.Parameters.AddWithValue("campaign_id", foreignInternal);
                            command.Parameters.AddWithValue("schema_name", foreignSchema);
                            command.ExecuteNonQuery();
                        }
                    }
                }
                finally
                {
                    ReignPostgreSqlStorage.EndCampaignCreationScope(scope);
                }
                bool registeredDuringRun = RegisteredCampaignIdsForSelfTest().IsSupersetOf(
                    new[] { runInternal, runReal, liveReal, backgroundInternal, foreignInternal });
                // The former sweep dropped every campaign registered after the run began, which
                // includes the other process's internal campaign; it must not be attributed now.
                bool foreignWasFormerSweepTarget = registeredDuringRun
                    && !preexisting.Contains(foreignInternal);
                bool foreignUnattributed =
                    !scope.CreatedCampaignIds.Contains(foreignInternal, StringComparer.OrdinalIgnoreCase)
                    && !scope.UnattributedCampaignIds.Contains(foreignInternal, StringComparer.OrdinalIgnoreCase);
                List<string> leaked = VerificationService.DropVerificationRunCampaigns(scope, preexisting);
                HashSet<string> after = RegisteredCampaignIdsForSelfTest();
                add("verification_sweep_drops_only_run_campaigns",
                    registeredDuringRun
                    && foreignWasFormerSweepTarget
                    && foreignUnattributed
                    && leaked.Count == 0
                    && !after.Contains(runInternal)
                    && !after.Contains(runReal)
                    && !after.Contains(backgroundInternal)
                    && after.Contains(liveReal)
                    && after.Contains(foreignInternal),
                    "A verification run's cleanup removes every campaign the run created (including internal campaigns its background work created) and keeps real campaigns created outside the run and other processes' campaigns.");
            }
            catch (Exception ex)
            {
                add("verification_sweep_exception", false, ex.ToString());
            }
            finally
            {
                foreach (string id in new[] { runInternal, runReal, liveReal, backgroundInternal, foreignInternal })
                {
                    try { ReignPostgreSqlStorage.DropCampaign(id); }
                    catch { }
                }
            }

            // A long-lived worker started during an earlier run keeps that run's (ended) scope in
            // its execution context. Its later creations must reach the current run's sweep.
            string staleInternal = "__sweep_stale_" + token;
            using (ManualResetEventSlim proceed = new ManualResetEventSlim(false))
            {
                Thread worker = null;
                Exception workerError = null;
                try
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        Task.Run(() =>
                        {
                            CampaignCreationScope earlier =
                                ReignPostgreSqlStorage.BeginCampaignCreationScope();
                            worker = new Thread(() =>
                            {
                                try
                                {
                                    proceed.Wait(TimeSpan.FromSeconds(60));
                                    using (ReignPostgreSqlStorage.OpenCampaignConnection(staleInternal)) { }
                                }
                                catch (Exception error) { workerError = error; }
                            }) { IsBackground = true };
                            worker.Start();
                            ReignPostgreSqlStorage.EndCampaignCreationScope(earlier);
                        }).Wait();
                    }
                    HashSet<string> preexisting = RegisteredCampaignIdsForSelfTest();
                    CampaignCreationScope current =
                        ReignPostgreSqlStorage.BeginCampaignCreationScope();
                    bool finished;
                    try
                    {
                        proceed.Set();
                        finished = worker.Join(TimeSpan.FromSeconds(60));
                    }
                    finally
                    {
                        ReignPostgreSqlStorage.EndCampaignCreationScope(current);
                    }
                    bool unattributed = current.UnattributedCampaignIds.Contains(
                        staleInternal, StringComparer.OrdinalIgnoreCase);
                    List<string> leaked = VerificationService.DropVerificationRunCampaigns(current, preexisting);
                    add("verification_sweep_ignores_ended_scope_of_long_lived_worker",
                        finished
                        && workerError == null
                        && unattributed
                        && leaked.Count == 0
                        && !RegisteredCampaignIdsForSelfTest().Contains(staleInternal),
                        "An internal campaign created by a worker that outlived an earlier run's scope is attributed to the active run and removed by its cleanup.");
                }
                catch (Exception ex)
                {
                    add("verification_sweep_stale_scope_exception", false, ex.ToString());
                }
                finally
                {
                    proceed.Set();
                    worker?.Join(TimeSpan.FromSeconds(60));
                    try { ReignPostgreSqlStorage.DropCampaign(staleInternal); }
                    catch { }
                }
            }

            string liveOwned = "__owner_live_" + token;
            string orphaned = "__owner_orphan_" + token;
            NpgsqlConnection otherProcess = null;
            try
            {
                using (ReignPostgreSqlStorage.OpenCampaignConnection(liveOwned)) { }
                using (ReignPostgreSqlStorage.OpenCampaignConnection(orphaned)) { }
                bool claimed = ReignPostgreSqlStorage.OwnsInternalCampaign(liveOwned)
                    && ReignPostgreSqlStorage.OwnsInternalCampaign(orphaned);
                // Hand one campaign to another live session (as another server process would
                // hold it) and orphan the other (as if its process had exited).
                ReignPostgreSqlStorage.ReleaseInternalCampaignOwnership(liveOwned);
                ReignPostgreSqlStorage.ReleaseInternalCampaignOwnership(orphaned);
                otherProcess = ReignPostgreSqlStorage.OpenCampaignOwnerSessionConnection();
                bool otherOwns = ReignPostgreSqlStorage.TryAcquireCampaignOwnerLock(
                    otherProcess, liveOwned);
                HashSet<string> kept =
                    ReignPostgreSqlStorage.DropInternalCampaignsWithoutLiveOwner(
                        new[] { liveOwned, orphaned });
                bool liveKept = kept.Contains(liveOwned)
                    && ReignPostgreSqlStorage.CampaignExists(liveOwned);
                bool orphanDropped = !kept.Contains(orphaned)
                    && !ReignPostgreSqlStorage.CampaignExists(orphaned);
                otherProcess.Dispose();
                otherProcess = null;
                HashSet<string> keptAfterExit =
                    ReignPostgreSqlStorage.DropInternalCampaignsWithoutLiveOwner(
                        new[] { liveOwned });
                bool droppedAfterExit = keptAfterExit.Count == 0
                    && !ReignPostgreSqlStorage.CampaignExists(liveOwned);
                add("startup_cleanup_keeps_live_owned_internal_campaigns",
                    claimed && otherOwns && liveKept && orphanDropped && droppedAfterExit,
                    "Startup cleanup keeps internal campaigns another live server process owns and removes orphans, including the same campaign once its owner has exited.");
            }
            catch (Exception ex)
            {
                add("startup_cleanup_ownership_exception", false, ex.ToString());
            }
            finally
            {
                otherProcess?.Dispose();
                foreach (string id in new[] { liveOwned, orphaned })
                {
                    try { ReignPostgreSqlStorage.DropCampaign(id); }
                    catch { }
                }
            }

            // Losing the owner session (for example a PostgreSQL restart) drops every lock; the
            // next claim reconnects and re-claims what the process still owns.
            string reclaimed = "__owner_reclaim_" + token;
            string trigger = "__owner_trigger_" + token;
            try
            {
                using (ReignPostgreSqlStorage.OpenCampaignConnection(reclaimed)) { }
                bool ownedBefore = ReignPostgreSqlStorage.OwnsInternalCampaign(reclaimed);
                ReignPostgreSqlStorage.BreakCampaignOwnerSessionForSelfTest();
                using (ReignPostgreSqlStorage.OpenCampaignConnection(trigger)) { }
                bool heldElsewhere;
                using (NpgsqlConnection probe =
                    ReignPostgreSqlStorage.OpenCampaignOwnerSessionConnection())
                {
                    heldElsewhere =
                        !ReignPostgreSqlStorage.TryAcquireCampaignOwnerLock(probe, reclaimed)
                        && !ReignPostgreSqlStorage.TryAcquireCampaignOwnerLock(probe, trigger);
                }
                add("internal_campaign_ownership_survives_session_loss",
                    ownedBefore
                    && heldElsewhere
                    && ReignPostgreSqlStorage.OwnsInternalCampaign(reclaimed)
                    && ReignPostgreSqlStorage.OwnsInternalCampaign(trigger),
                    "After the owner session is lost, the next claim reconnects and re-claims every internal campaign the process still owns.");
            }
            catch (Exception ex)
            {
                add("internal_campaign_ownership_session_exception", false, ex.ToString());
            }
            finally
            {
                foreach (string id in new[] { reclaimed, trigger })
                {
                    try { ReignPostgreSqlStorage.DropCampaign(id); }
                    catch { }
                }
            }
        }

        private static void VerifyNativeEditorOwnershipMigration(Action<string, bool, string> add, string token)
        {
            if (!ReignPostgreSqlStorage.Options.IsValidation)
                throw new InvalidOperationException("The Editor ownership migration fixture requires the isolated validation PostgreSQL database.");
            string campaign = "__postgres_editor_ownership_" + token;
            string campaignRoot = StrictCampaignDirectory(campaign);
            string ledgerRoot = SaveSyncCampaignRoot(campaign);
            string older = "native_editor_old_" + token;
            string current = "native_editor_current_" + token;
            const string rawChanges = "{\"traits\":{\"valor\":0}}";
            const string command = "legacy_editor_migration_fixture";
            using (var occupied = ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(campaign,
                trackCampaignMutations: false, initializeInfrastructure: false))
                if (occupied != null || System.IO.Path.Exists(campaignRoot) || System.IO.Path.Exists(ledgerRoot))
                    throw new InvalidOperationException("The disposable Editor ownership migration campaign already exists.");

            try
            {
                using (var connection = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    add("native_editor_origin_schema_fresh_canonical_open",
                        IsNativeEditorOwnershipSchemaReady(connection)
                        && ReadCampaignMigrationVersion(connection, null) == LatestCampaignMigrationVersion
                        && ReignDatabase.IsMemorySchemaCurrent(connection),
                        "A fresh canonical campaign has the actual origin columns, the migration marker, and the canonical campaign readiness shape.");

                    RelationshipsStore.InsertOrIgnoreCharacterEditorNativeCommands(connection,
                        TestDict("id", command, "revision", "legacy", "hero", "legacy_native_hero", "changes", rawChanges,
                            "inverse", "{}", "ts", 1L));
                    ReignDatabase.ExecuteSql(connection, @"ALTER TABLE character_editor_native_commands
DROP COLUMN manual_origin_timeline_id,DROP COLUMN manual_origin_lineage_id,DROP COLUMN manual_origin_json,DROP COLUMN automatic_origin_json;");
                    ReignDatabase.ExecuteSql(connection, "ALTER TABLE notable_mbti_profiles DROP COLUMN startup_native_session_id;");
                    ReignDatabase.ExecuteSql(connection, "UPDATE schema_meta SET value=$version WHERE key=$key;",
                        TestDict("key", CampaignMigrationVersionKey, "version", (NativeEditorOwnershipCampaignMigrationVersion - 1).ToString()));
                }
                using (var raw = ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(campaign,
                    trackCampaignMutations: false, initializeInfrastructure: false))
                    add("native_editor_origin_schema_legacy_readiness_does_not_migrate",
                        raw != null && !IsNativeEditorOwnershipSchemaReady(raw) && !ReignDatabase.IsMemorySchemaCurrent(raw)
                        && ReadCampaignMigrationVersion(raw, null) == NativeEditorOwnershipCampaignMigrationVersion - 1,
                        "A no-initialization reader identifies a legacy campaign before any data or schema mutation.");

                var preview = PreviewCampaignMigration(campaign);
                add("migration_preview_preserves_legacy_schema",
                    ReadString(preview, "status", "") == "pending"
                    && ReadInt(preview, "currentVersion", -1) == NativeEditorOwnershipCampaignMigrationVersion - 1
                    && ReadDictionaryList(preview, "pending").Count == LatestCampaignMigrationVersion - NativeEditorOwnershipCampaignMigrationVersion + 1
                    && ReadInt(PreviewCampaignMigration(campaign), "currentVersion", -1) == NativeEditorOwnershipCampaignMigrationVersion - 1,
                    "A repeated preview lists only pending steps and does not upgrade a legacy campaign.");
                ReignPostgreSqlStorage.CloneCampaignToSnapshot(campaign, older);
                bool LegacyUnowned(ReignDbConnection connection)
                {
                    var row = CharactersStore.SelectCharacterEditorNativeCommands5(connection, TestDict("id", command)).SingleOrDefault();
                    return row != null && ReadString(row, "changes_json", "") == rawChanges
                        && ReadString(row, "status", "") == "pending" && ReadString(row, "automatic_origin_json", "missing") == ""
                        && ReadString(row, "manual_origin_json", "missing") == ""
                        && ReadString(row, "manual_origin_lineage_id", "missing") == ""
                        && ReadString(row, "manual_origin_timeline_id", "missing") == "";
                }
                using (var migrated = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    var applied = new List<int>();
                    ApplyCampaignSchemaMigrations(migrated, applied);
                    add("native_editor_origin_existing_schema_upgrade_never_backfills_legacy_authority",
                        IsNativeEditorOwnershipSchemaReady(migrated) && LegacyUnowned(migrated) && applied.Count == 0,
                        "Canonical reopen upgrades a previously warm legacy schema exactly once without changing its old command or assigning origin.");
                    ReignDatabase.ExecuteSql(migrated, "UPDATE character_editor_native_commands SET automatic_origin_json=$witness WHERE command_id=$id;",
                        TestDict("id", command, "witness", "opaque_shape_preservation_fixture"));
                }
                ReignPostgreSqlStorage.CloneCampaignToSnapshot(campaign, current);
                ReignPostgreSqlStorage.RestoreCampaignSnapshot(campaign, older);
                using (var raw = ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(campaign,
                    trackCampaignMutations: false, initializeInfrastructure: false))
                    add("native_editor_origin_restored_old_schemas_fail_closed_before_canonical_reopen",
                        raw != null && !IsNativeEditorOwnershipSchemaReady(raw),
                        "Restoring a genuine older PostgreSQL clone invalidates cache and does not make non-initializing ownership readers ready.");
                using (var migrated = ReignDatabase.OpenCampaignConnection(campaign))
                    add("native_editor_origin_restored_legacy_schema_reopens_without_backfill",
                        IsNativeEditorOwnershipSchemaReady(migrated) && LegacyUnowned(migrated),
                        "Canonical reopen migrates the restored older schema and keeps its original command unowned.");

                ReignPostgreSqlStorage.RestoreCampaignSnapshot(campaign, current);
                using (var migrated = ReignDatabase.OpenCampaignConnection(campaign))
                    add("native_editor_origin_current_snapshot_preserves_exact_origin_bytes",
                        IsNativeEditorOwnershipSchemaReady(migrated)
                        && ReadString(CharactersStore.SelectCharacterEditorNativeCommands5(migrated,
                            TestDict("id", command)).SingleOrDefault(), "automatic_origin_json", "") == "opaque_shape_preservation_fixture",
                        "Restoring the current PostgreSQL clone preserves the origin column bytes instead of replacing them with a default.");
            }
            finally
            {
                try { ReignPostgreSqlStorage.DropCampaign(campaign); }
                finally
                {
                    TryDeleteDirectory(campaignRoot);
                    TryDeleteDirectory(ledgerRoot);
                }
            }
        }

        private static void RunCampaignMigrationSelfTests(
            Action<string, bool, string> add, string token)
        {
            string campaign = "__postgres_migration_" + token;
            string concurrent = "__postgres_migration_race_" + token;
            int latest = LatestCampaignMigrationVersion;
            bool workersJoined = true;
            int MigrationVersionOf(ReignDbConnection connection) =>
                ReadCampaignMigrationVersion(connection, null);
            bool ApproachTables(ReignDbConnection connection) => ReadInt(
                ReignDatabase.QuerySql(connection, @"SELECT COUNT(*) AS count FROM information_schema.tables
WHERE table_schema=current_schema()
AND table_name IN ('player_attention_events','player_approach_state');")
                    .FirstOrDefault(), "count", 0) == 2;
            // Simulates a schema saved before migration 2 (or before the runner when version is null).
            void Downgrade(ReignDbConnection connection, string version)
            {
                ReignDatabase.ExecuteSql(connection, "DROP TABLE IF EXISTS player_attention_events;");
                ReignDatabase.ExecuteSql(connection, "DROP TABLE IF EXISTS player_approach_state;");
                if (version == null)
                    ReignDatabase.ExecuteSql(connection, "DELETE FROM schema_meta WHERE key=$key;",
                        new Dictionary<string, object> { ["key"] = CampaignMigrationVersionKey });
                else
                    ReignDatabase.ExecuteSql(connection, "UPDATE schema_meta SET value=$value WHERE key=$key;",
                        new Dictionary<string, object> { ["key"] = CampaignMigrationVersionKey, ["value"] = version });
            }
            try
            {
                VerifyNativeEditorOwnershipMigration(add, token);
                add("campaign_migration_list_ordered",
                    CampaignSchemaMigrations.Select((migration, index) => migration.Version == index + 1).All(ordered => ordered)
                    && CampaignSchemaMigrations[0].Apply == null,
                    "Campaign migrations are numbered 1..N without gaps and migration 1 is the core baseline.");

                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                    add("campaign_migration_fresh_reaches_latest",
                        MigrationVersionOf(connection) == latest && ApproachTables(connection)
                        && IsCampaignMigrationReady(connection, PlayerApproachSchemaMigrationVersion),
                        "A fresh campaign schema records the latest migration version, has the migration-owned tables and enables the Ensure fast path.");

                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    // With the ready marker set, the migration-owned Ensure method must not run DDL.
                    ReignDatabase.ExecuteSql(connection, "DROP TABLE IF EXISTS player_attention_events;");
                    ReignDatabase.ExecuteSql(connection, "DROP TABLE IF EXISTS player_approach_state;");
                    RelationshipsService.EnsurePlayerApproachSchema(connection);
                    bool skipped = !ApproachTables(connection);
                    ReignDatabase.InvalidateCampaignSchemaCaches(campaign);
                    bool cleared = !IsCampaignMigrationReady(connection, PlayerApproachSchemaMigrationVersion);
                    RelationshipsService.EnsurePlayerApproachSchema(connection);
                    add("campaign_migration_marker_skips_ensure_ddl", skipped,
                        "While the migration-ready marker is set, EnsurePlayerApproachSchema issues no DDL.");
                    add("campaign_migration_invalidate_clears_marker", cleared && ApproachTables(connection),
                        "InvalidateCampaignSchemaCaches clears the migration-ready marker, after which EnsurePlayerApproachSchema applies its DDL again.");
                }

                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    var applied = new List<int>();
                    int repeated = ApplyCampaignSchemaMigrations(connection, applied);
                    add("campaign_migration_repeat_noop",
                        repeated == latest && applied.Count == 0 && MigrationVersionOf(connection) == latest,
                        "Running the migration runner again on a current schema applies nothing.");
                    Downgrade(connection, "1");
                }
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                    add("campaign_migration_warm_check_detects_older_schema",
                        MigrationVersionOf(connection) == latest && ApproachTables(connection),
                        "A schema replaced beneath the warm cache by an older version is detected and upgraded on the next open.");

                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                    Downgrade(connection, "1");
                ReignPostgreSqlStorage.CloneCampaignToSnapshot(campaign, "migration_v1_" + token);
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                    Downgrade(connection, null);
                ReignPostgreSqlStorage.CloneCampaignToSnapshot(campaign, "migration_v0_" + token);
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                    ReignDatabase.ExecuteSql(connection, "INSERT INTO player_approach_state(timeline_id,state_key,value_json) VALUES('t','after_upgrade','{}');");

                ReignPostgreSqlStorage.RestoreCampaignSnapshot(campaign, "migration_v1_" + token);
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                    add("campaign_migration_restored_v1_snapshot_upgraded",
                        MigrationVersionOf(connection) == latest && ApproachTables(connection)
                        && ReignDatabase.QuerySql(connection, "SELECT * FROM player_approach_state;").Count == 0,
                        "Restoring a Save Sync snapshot taken at migration version 1 brings it to the latest version on the next open.");
                ReignPostgreSqlStorage.RestoreCampaignSnapshot(campaign, "migration_v0_" + token);
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaign))
                    add("campaign_migration_restored_pre_runner_snapshot_upgraded",
                        MigrationVersionOf(connection) == latest && ApproachTables(connection),
                        "Restoring a snapshot saved before the runner existed brings it to the latest version on the next open.");

                // Concurrent first opens through the production path.
                Exception openError = null;
                int opened = 0;
                using (var start = new Barrier(2))
                {
                    var openers = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
                    {
                        try
                        {
                            start.SignalAndWait(10000);
                            using ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(concurrent);
                            if (MigrationVersionOf(connection) == latest && ApproachTables(connection))
                                Interlocked.Increment(ref opened);
                        }
                        catch (Exception ex) { openError = ex; }
                    }) { IsBackground = true }).ToList();
                    openers.ForEach(thread => thread.Start());
                    foreach (Thread thread in openers) workersJoined &= thread.Join(60000);
                }
                add("campaign_migration_concurrent_first_open",
                    workersJoined && opened == 2 && openError == null,
                    "Concurrent first opens of a new campaign both see the latest migration version. " + openError);
                if (!workersJoined) return;

                // Concurrent runners on separate connections (as separate processes would) apply each migration once.
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(concurrent))
                    Downgrade(connection, "1");
                ReignDatabase.InvalidateCampaignSchemaCaches(concurrent);
                var appliedByRunner = new[] { new List<int>(), new List<int>() };
                Exception runnerError = null;
                using (var start = new Barrier(2))
                {
                    var runners = Enumerable.Range(0, 2).Select(index => new Thread(() =>
                    {
                        try
                        {
                            using ReignDbConnection connection =
                                ReignPostgreSqlStorage.OpenCampaignConnection(concurrent);
                            start.SignalAndWait(10000);
                            ApplyCampaignSchemaMigrations(connection, appliedByRunner[index]);
                        }
                        catch (Exception ex) { runnerError = ex; }
                    }) { IsBackground = true }).ToList();
                    runners.ForEach(thread => thread.Start());
                    foreach (Thread thread in runners) workersJoined &= thread.Join(60000);
                }
                if (!workersJoined) return;
                List<int> appliedTotal = appliedByRunner.SelectMany(list => list).OrderBy(value => value).ToList();
                bool raceUpgraded;
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(concurrent))
                    raceUpgraded = MigrationVersionOf(connection) == latest && ApproachTables(connection);
                add("campaign_migration_concurrent_runners_apply_once",
                    runnerError == null && raceUpgraded
                    && appliedTotal.SequenceEqual(Enumerable.Range(2, latest - 1)),
                    "Two concurrent runners on separate connections apply each pending migration exactly once. applied="
                    + string.Join(",", appliedTotal) + " " + runnerError);
            }
            catch (Exception ex)
            {
                add("campaign_migration_exception", false, ex.ToString());
            }
            finally
            {
                // Never drop a schema that a timed-out worker may still use.
                if (workersJoined)
                {
                    foreach (string id in new[] { campaign, concurrent })
                    {
                        try { ReignPostgreSqlStorage.DropCampaign(id); } catch { }
                        TryDeleteDirectory(CampaignFileService.CampaignDirectory(id));
                        TryDeleteDirectory(SaveSyncCampaignRoot(id));
                    }
                }
                else
                {
                    add("campaign_migration_workers_joined", false, "A migration test worker did not finish; its schemas were left in place.");
                }
            }
        }
    }
}
