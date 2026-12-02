using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class PersistenceService
    {
        private const string WitnessRollbackKey = "witnessPolicyRollback";

        private static bool IsWitnessRollbackPoint(Dictionary<string, object> point) =>
            ReadInt(ReadDictionary(point, WitnessRollbackKey), "version", 0) == 1;

        private static string WitnessRollbackReceipt(string campaign, string timeline, string pointId,
            string physicalPointId, string databaseToken, string nativeSha256) =>
            DialogueService.PromptHash(string.Join("|", "witness.v1", campaign, timeline, pointId, physicalPointId,
                databaseToken, nativeSha256.ToLowerInvariant()));

        private static void CaptureWitnessPolicyBoundary(string campaign, Dictionary<string, object> point, Dictionary<string, object> request)
        {
            var offered = ReadDictionary(request, "witnessPolicyBoundary");
            if (ReadInt(offered, "version", 0) != 1 || ReadString(point,"savePointKind","") != "native_save") return;
            string session = ReadString(offered, "nativeLoadSessionId", ""), generation = ReadString(offered, "restoreGeneration", "");
            if (!IsEditorNativeNonce(session) || generation.Length == 0 || generation.Length > 192
                || !WorldSimulationService.MatchesOwnedJusticeSaveBoundary(campaign, ReadString(point,"timelineId",""),
                    generation, session, ReadLong(point,"worldHistorySequence",-1), ReadString(point,"worldHistoryHeadEventId",""))) return;
            var office = ReadDictionary(offered,"spymaster");
            if (ReadInt(office,"version",0) != 1 || !office.ContainsKey("orders")) return;
            var orders = ReadDictionaryList(office,"orders");
            if (orders.Count > 32 || orders.Any(order => ReadString(order,"mission","").Length is < 1 or > 192)
                || orders.Select(order => ReadString(order,"mission","")).Distinct(StringComparer.Ordinal).Count() != orders.Count) return;
            point["witnessPolicyBoundary"] = TestDict("version", 1, "nativeLoadSessionId", session, "restoreGeneration", generation,
                "spymaster",TestDict("version",1,"uncertain",ReadInt(office,"uncertain",-1),"orders",orders));
        }

        // Called only under the normal Save Sync write fence, after the native save succeeds.
        // A stalled optional conversion must not turn a successful game save into a failed save.
        private static void CompleteWitnessPolicyFinalize(string campaign, Dictionary<string,object> ledger,
            Dictionary<string,object> point, Dictionary<string,object> request, Dictionary<string,object> answer)
        {
            var boundary = ReadDictionary(point, "witnessPolicyBoundary");
            if (ReadInt(request, "witnessPolicyVersion", 0) != 1 || ReadInt(boundary, "version", 0) != 1) return;
            try { answer["witnessPolicy"] = AdvanceWitnessPolicy(campaign, ledger, point, boundary, request); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Data.Common.DbException or InvalidOperationException or TimeoutException)
            {
                answer["witnessPolicy"] = TestDict("version", 1, "status", "retry", "reason", error.GetType().Name);
            }
        }

        private static Dictionary<string,object> AdvanceWitnessPolicy(string campaign, Dictionary<string,object> ledger,
            Dictionary<string,object> point, Dictionary<string,object> boundary, Dictionary<string,object> request)
        {
            string id = ReadString(point, "savePointId", ""), timeline = ReadString(point,"timelineId","");
            Dictionary<string,object> State(string state) => TestDict("version",1,"status",state,"campaignId",campaign,
                "savePointId",id,"timelineId",timeline);
            if (!Program.CampaignDataGate.IsWriteLockHeld || ReadString(point,"status","") != "ready" ||
                ReadString(request,"nativeSaveName","") != ReadString(point,"nativeSaveName","")) return State("boundary_changed");
            using var live = ReignDatabase.OpenCampaignConnection(campaign);
            var pin = ReadDictionary(point,WitnessRollbackKey);
            string activeReceipt = ReputationStore.WitnessPolicyReceipt(live,timeline);
            if (activeReceipt.Length > 0)
            {
                if (pin != null && ReadString(pin,"receipt","") == activeReceipt && ReadString(pin,"stage","") != "active")
                {
                    // Recovery after SQL committed but the last filesystem write or the HTTP reply was lost.
                    RelationshipsService.InvalidateRelationshipPairStateCache(campaign);
                    MarkSaveSyncActiveStateDirty(campaign);
                    pin["stage"] = "active";
                    WriteSaveSyncLedger(campaign,ledger);
                }
                var active = ConfirmedState("active");
                active["checkpointReceipt"] = activeReceipt;
                var original = ReadDictionaryList(ledger, "points").FirstOrDefault(candidate =>
                    ReadString(ReadDictionary(candidate, WitnessRollbackKey), "receipt", "") == activeReceipt);
                if (original != null) active["rollbackSavePointId"] = ReadString(original, "savePointId", "");
                return active;
            }
            if (ReadString(ledger,"lastRegisteredPointId","") != id || !WorldSimulationService.MatchesOwnedJusticeSaveBoundary(
                campaign, timeline, ReadString(boundary,"restoreGeneration",""), ReadString(boundary,"nativeLoadSessionId",""),
                ReadLong(point,"worldHistorySequence",-1), ReadString(point,"worldHistoryHeadEventId",""))) return State("boundary_changed");
            if (!SaveSyncPointSnapshotAvailable(campaign,point)) return State("snapshot_unavailable");
            var nativeOffice = ReadDictionary(boundary,"spymaster");
            if (ReadInt(nativeOffice,"version",0) != 1 || ReadInt(nativeOffice,"uncertain",-1) != 0) return State("spymaster_work_pending");
            if (ReputationStore.LegacyOutcomeWorkPending(live,campaign,timeline)) return State("social_work_pending");
            if (ReputationStore.HasAppliedWitnessCredit(live)) return State("requires_reconciliation");
            string physical = SaveSyncPostgreSqlSnapshotPointId(point);
            var manifest = CampaignFileService.ReadJsonObject(Path.Combine(SaveSyncSnapshotRoot(campaign,point), "manifest.json"));
            string token = ReadString(manifest,"databaseStateToken","");
            if (token.Length == 0 || ReignPostgreSqlStorage.SnapshotStateToken(campaign,physical) != token) return State("snapshot_changed");
            using (var backup = ReignPostgreSqlStorage.OpenUtilityConnection(ReignPostgreSqlStorage.SnapshotSchemaName(campaign,physical)))
            {
                if (ReputationStore.HasAppliedWitnessCredit(backup) || (WorldSimulationService.TableExists(backup,"witness_policy_markers")
                    && ReputationStore.WitnessPolicyActive(backup,timeline))) return State("snapshot_already_converted");
            }
            if (pin != null && (ReadString(pin,"physicalPointId","") != physical || ReadString(pin,"databaseStateToken","") != token))
                return State("rollback_changed");
            if (pin == null && ReadDictionaryList(ledger, "points").Count(IsWitnessRollbackPoint) >= 2)
            {
                string session = ReadString(boundary, "nativeLoadSessionId", "");
                var candidates = PendingWitnessCopyReservations(live, campaign, ledger, id, session);
                if (candidates.Count == 0) return State("rollback_slots_full");
                var missing = ReadDictionaryList(request, "missingWitnessCopies");
                if (ReadString(request, "witnessCopyCheckSession", "") != session || missing.Count == 0)
                {
                    var probe = ConfirmedState("check_unwritten_reservations");
                    probe["reservations"] = candidates;
                    return probe;
                }
                if (!ReleaseConfirmedUnwrittenReservations(ledger, candidates, missing)) return State("rollback_slots_full");
                WriteSaveSyncLedger(campaign, ledger);
            }
            var copy = ReadDictionary(request,"witnessRollbackCopy");
            if (copy == null)
            {
                if (pin == null)
                {
                    // Reserve this database snapshot before Windows creates the companion file.
                    point[WitnessRollbackKey] = TestDict("version",1,"stage","awaiting_native_copy","physicalPointId",physical,"databaseStateToken",token);
                    WriteSaveSyncLedger(campaign,ledger);
                }
                return ConfirmedState("native_copy_required");
            }
            if (!string.Equals(ReadString(request,"witnessOfficeSession",""),ReadString(boundary,"nativeLoadSessionId",""),StringComparison.Ordinal)
                || !ReadBool(request,"witnessOfficeMatched",false)) return State("spymaster_boundary_changed");
            string hash = ReadString(copy,"sha256","");
            if (ReadString(copy,"savePointId","") != id || ReadString(copy,"campaignId","") != campaign || ReadLong(copy,"bytes",0) <= 0
                || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) return State("native_copy_unverified");
            string receipt = WitnessRollbackReceipt(campaign, timeline, id, physical, token, hash);
            if (pin == null) return State("reservation_required");
            string existingReceipt = ReadString(pin,"receipt","");
            if (existingReceipt.Length != 0 && existingReceipt != receipt) return State("rollback_changed");
            point[WitnessRollbackKey] = pin = TestDict("version",1,"stage","prepared","receipt",receipt,"physicalPointId",physical,"databaseStateToken",token,
                "nativeSha256",hash.ToLowerInvariant(),"nativeBytes",ReadLong(copy,"bytes",0));
            // Publish retention first. A crash can leave a protected checkpoint, never a converted database without rollback.
            WriteSaveSyncLedger(campaign,ledger);
            // A load of the pre-conversion point must restore its snapshot even if the process exits just after SQL commits.
            MarkSaveSyncActiveStateDirty(campaign);
            using var write = EnterCampaignWorkLock(RelationshipsService.CampaignRelationshipWriteLock(campaign));
            int revised;
            using (var tx = live.BeginTransaction())
            {
                ReputationStore.RecordWitnessPolicyActivation(live,timeline,receipt);
                revised = ReputationStore.RetireLegacyProjection(live,campaign,timeline,ReadDouble(point,"campaignTimeDays",0));
                tx.Commit();
            }
            RelationshipsService.InvalidateRelationshipPairStateCache(campaign);
            pin["stage"] = "active";
            WriteSaveSyncLedger(campaign,ledger);
            var result = ConfirmedState("activated");
            result["checkpointReceipt"] = receipt;
            result["rollbackSavePointId"] = id;
            result["reprojectedPairs"] = revised;
            AppendSaveSyncAudit(campaign,"witness_policy.activated",result);
            return result;

            Dictionary<string,object> ConfirmedState(string status)
            {
                var confirmed = State(status);
                confirmed["nativeLoadSessionId"] = ReadString(boundary,"nativeLoadSessionId","");
                confirmed["restoreGeneration"] = ReadString(boundary,"restoreGeneration","");
                confirmed["spymasterOrders"] = ReadDictionaryList(ReadDictionary(boundary,"spymaster"),"orders");
                return confirmed;
            }
        }

        private static bool ReleaseConfirmedUnwrittenReservations(Dictionary<string,object> ledger,
            List<Dictionary<string,object>> candidates, List<Dictionary<string,object>> missing)
        {
            if (missing.Count > 2) return false;
            foreach (var match in candidates)
            {
                string oldId = ReadString(match, "savePointId", "");
                if (missing.Any(answer => ReadString(answer, "savePointId", "") == oldId
                    && ReadString(answer, "challenge", "") == ReadString(match, "challenge", "")))
                    SaveSyncPoint(ledger, oldId).Remove(WitnessRollbackKey);
            }
            return ReadDictionaryList(ledger,"points").Count(IsWitnessRollbackPoint) < 2;
        }

        private static List<Dictionary<string,object>> PendingWitnessCopyReservations(ReignDbConnection live,
            string campaign, Dictionary<string,object> ledger, string currentId, string currentSession)
        {
            var result = new List<Dictionary<string,object>>();
            foreach (var old in ReadDictionaryList(ledger, "points").Where(IsWitnessRollbackPoint))
            {
                var pin = ReadDictionary(old, WitnessRollbackKey);
                string id = ReadString(old, "savePointId", ""), timeline = ReadString(old, "timelineId", "");
                string oldSession = ReadString(ReadDictionary(old, "witnessPolicyBoundary"), "nativeLoadSessionId", "");
                string physical = ReadString(pin, "physicalPointId", ""), token = ReadString(pin, "databaseStateToken", "");
                if (!Guid.TryParseExact(id, "N", out _) || id == currentId || timeline.Length == 0
                    || !IsEditorNativeNonce(oldSession) || oldSession == currentSession
                    || ReadString(pin, "stage", "") != "awaiting_native_copy" || pin.ContainsKey("receipt")
                    || pin.ContainsKey("nativeSha256") || ReadLong(pin,"nativeBytes",0) != 0
                    || physical.Length == 0 || token.Length == 0 || physical != SaveSyncPostgreSqlSnapshotPointId(old)
                    || ReputationStore.WitnessPolicyReceipt(live, timeline).Length != 0) continue;
                string challenge = DialogueService.PromptHash(string.Join("|", "witness.absent.v1", campaign, currentId,
                    currentSession, id, oldSession, timeline, physical, token));
                result.Add(TestDict("savePointId",id,"challenge",challenge));
            }
            return result;
        }
    }
}
