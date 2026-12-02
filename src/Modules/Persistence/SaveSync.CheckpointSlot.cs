using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReignBetaServer
{
    internal static partial class PersistenceService
    {
        internal static Dictionary<string, object> SaveSyncStatusRequestApi(Dictionary<string, string> query)
        {
            if (query == null || !query.TryGetValue("checkpointSlot", out string slot))
                return SaveSyncStatusApi(query);

            query.TryGetValue("campaignId", out string campaignId);
            ValidateSaveSyncId(campaignId, "campaignId");
            if (slot == null || !Regex.IsMatch(slot, @"\AReignTest_[A-Za-z0-9_]{1,54}\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException("checkpointSlot must be a generated Reign campaign-test save name.");

            // The ordinary status route is gate-exempt. This ownership lookup
            // needs a consistent view while campaign ledgers can be replaced.
            Program.CampaignDataGate.EnterReadLock();
            try
            {
                Dictionary<string, object> ledger = ReadSaveSyncLedger(campaignId);
                List<Dictionary<string, object>> points = ReadDictionaryList(ledger, "points");
                List<Dictionary<string, object>> matchingPoints = points
                    .Where(point => MatchesCheckpointSlot(point, slot)).ToList();
                bool foreignRegistration = SaveSyncCampaignIds()
                    .Where(id => id != campaignId)
                    .Any(id => ReadDictionaryList(ReadSaveSyncLedger(id), "points")
                        .Any(point => MatchesCheckpointSlot(point, slot)));

                // Native slots are shared across campaigns. A skipped ledger
                // can hide a registration even when no native file is present.
                if (!foreignRegistration && FencedSaveSyncCampaignIds().Count != 0)
                    return new Dictionary<string, object>
                    {
                        ["ok"] = false, ["result"] = "checkpoint_occupancy_unverified",
                        ["campaignId"] = campaignId, ["checkpointSlot"] = slot,
                        ["error"] = "Save Sync recovery prevents verifying this shared native checkpoint slot."
                    };

                var result = new Dictionary<string, object>
                {
                    ["ok"] = true, ["enabled"] = IsSaveSyncEnabled(), ["campaignId"] = campaignId,
                    ["checkpointSlot"] = slot, ["foreignRegistration"] = foreignRegistration,
                    ["registrationCount"] = matchingPoints.Count,
                    ["registrationUniqueStateCount"] = SaveSyncUniqueStateCount(ledger)
                };
                if (matchingPoints.Count == 1)
                    result["point"] = PublicSaveSyncPoint(campaignId, matchingPoints[0]);
                else if (!foreignRegistration && matchingPoints.Count is 2 or 3)
                    IncludeObservedCheckpointOwner(campaignId, query, matchingPoints, result);
                return result;
            }
            finally { Program.CampaignDataGate.ExitReadLock(); }
        }

        private static bool MatchesCheckpointSlot(Dictionary<string, object> point, string slot) =>
            NormalizeNativeSaveSlot(ReadString(point, "nativeSaveName", ""))
                .Equals(slot, StringComparison.OrdinalIgnoreCase);

        private static bool IsCheckpointDigest(string value) =>
            value != null && value.Length == 64 && value.All(Uri.IsHexDigit);

        private static void IncludeObservedCheckpointOwner(string campaign, Dictionary<string, string> query,
            List<Dictionary<string, object>> matches, Dictionary<string, object> result)
        {
            if (!query.TryGetValue("observedSavePointId", out string observedId) || !Guid.TryParseExact(observedId, "N", out _)
                || !query.TryGetValue("observedNativeSha256", out string digest) || !IsCheckpointDigest(digest)) return;
            var owners = matches.Where(p => ReadString(p, "savePointId", "") == observedId).ToList();
            if (owners.Count != 1) return;
            var owner = owners[0];
            foreach (var point in matches)
            {
                if (ReadString(point, "campaignId", "") != campaign || ReadString(point, "status", "") != "ready"
                    || ReadString(point, "saveFinalizedUtc", "").Length == 0) return;
                bool ownsFile = ReferenceEquals(point, owner);
                if (ownsFile && !IsWitnessRollbackPoint(point)) continue;
                if (!MatchesRetainedWitnessBytes(point, digest, ownsFile)) return;
            }
            var visible = PublicSaveSyncPoint(campaign, owner);
            if (!ReadBool(visible, "snapshotAvailable", false)) return;
            visible["worldHistoryHeadEventId"] = ReadString(owner, "worldHistoryHeadEventId", "");
            result["nativeOwnerCount"] = 1;
            result["detachedRollbackCount"] = matches.Count - 1;
            result["observedNativeSha256"] = digest;
            result["point"] = visible;
        }

        // The original filename remains on a retained point so its separate rollback copy can be restored.
        private static bool MatchesRetainedWitnessBytes(Dictionary<string, object> point, string observedHash, bool isOwner)
        {
            var pin = ReadDictionary(point, WitnessRollbackKey);
            string hash = ReadString(pin, "nativeSha256", "");
            string token = ReadString(pin, "databaseStateToken", "");
            string physical = ReadString(pin, "physicalPointId", "");
            if (!IsWitnessRollbackPoint(point) || ReadString(pin, "stage", "") != "active"
                || ReadLong(pin, "nativeBytes", 0) <= 0 || !IsCheckpointDigest(hash)
                || token.Length == 0 || physical.Length == 0 || physical != SaveSyncPostgreSqlSnapshotPointId(point)
                || hash.Equals(observedHash, StringComparison.OrdinalIgnoreCase) != isOwner) return false;
            string receipt = WitnessRollbackReceipt(ReadString(point, "campaignId", ""), ReadString(point, "timelineId", ""),
                ReadString(point, "savePointId", ""), physical, token, hash);
            return receipt == ReadString(pin, "receipt", "");
        }
    }
}
