using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Core.Contracts.Government;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace ReignServer
{
    internal static partial class ActionPipelineService
    {
        // Separate from ordinary reports: no delivery, relationship callbacks, memory or success announcements.
        private static Row ReconcileInvalidatedTreatyHearings(Row payload)
        {
            var campaign = ReadString(payload, "campaignId", "");
            var timeline = ReadString(payload, "timelineId", "");
            var day = ReadDouble(payload, "worldDay", -1);
            var receipts = ReadDictionaryList(payload, "invalidatedTreatyHearings");
            if (string.IsNullOrWhiteSpace(campaign) || string.IsNullOrWhiteSpace(timeline)
                || !double.IsFinite(day) || day < 0 || receipts.Count is < 1 or > 160
                || string.IsNullOrWhiteSpace(ReadString(payload, "sharedActivityGeneration", ""))
                || ReadFirstString(payload, "serverActionId", "actionId", "id").Length > 0
                || receipts.Select(r => ReadString(r, "actionId", "")).Distinct(StringComparer.OrdinalIgnoreCase).Count() != receipts.Count
                || receipts.Select(r => ReadString(r, "governmentBusinessId", "")).Distinct(StringComparer.OrdinalIgnoreCase).Count() != receipts.Count)
                return TestDict("ok", false, "status", "invalid_hearing_report");

            using var scope = WorldSimulationService.EnterWorldHistoryTimelineScope(campaign);
            using (var connection = ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(campaign, initializeInfrastructure: false))
            {
                if (connection == null || !WorldSimulationService.NoticeAcknowledgementOwnerMatches(connection, null, payload, campaign, timeline))
                    return TestDict("ok", false, "status", "not_current");
            }
            var retired = new List<string>();
            lock (Program.FileLock)
            {
                PersistenceService.RequireSaveSyncCampaignAvailable(campaign);
                // Read through the normal terminal-history repair before considering any pending row.
                var queue = ReadActionQueueUnlocked(campaign);
                var events = DiplomacyService.ReadDiplomaticEventQueue(campaign, requireValid: true);
                var updates = new List<Row>();
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var receipt in receipts)
                {
                    string id = ReadString(receipt, "actionId", "");
                    var rows = queue.Where(x => string.Equals(ReadString(x, "id", ""), id, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                    var links = events.Where(x => string.Equals(ReadString(x, "actionId", ""), id, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                    if (rows.Count != 1 || links.Count != 1 || DialogueService.DurableConversationAction(id)) continue;
                    var row = rows[0];
                    var item = links[0];
                    if (ReadString(row, "status", "") == "obsolete"
                        && ReadString(item, "executionStatus", "") == "obsolete"
                        && ReadString(item, "governmentResolution", "") == TreatyHearingRecovery.ResultCode
                        && ReadString(item, "governmentBusinessId", "") == ReadString(receipt, "governmentBusinessId", "")
                        && ReadString(item, "timelineId", "") == timeline)
                    {
                        retired.Add(id);
                        continue;
                    }
                    double resolved = ReadDouble(receipt, "resolvedDay", -1);
                    double progress = ReadDouble(ReadDictionary(row, "report"), "worldDay", -1);
                    if (!double.IsFinite(resolved) || !double.IsFinite(progress) || progress < 0 || resolved > day
                        || resolved + .01d < progress // Native hearing dates are single-precision campaign days.
                        || !ShouldAcceptActionStatusTransition(ReadString(row, "status", ""), "obsolete")
                        || !TreatyHearingRecovery.TryRetire(campaign, timeline, receipt, row, item, day, now)) continue;
                    retired.Add(id);
                    updates.Add(row);
                }
                if (updates.Count > 0)
                {
                    // Atomic replacements under the same lock. If interrupted after writing the event,
                    // the unchanged executing action still contains all evidence for an exact retry.
                    CampaignFileService.WriteJsonObject(CampaignFileService.CampaignFile(campaign, "diplomacy", "event-queue.json"), events);
                    WriteActionQueueUnlocked(campaign, queue);
                    foreach (var row in updates)
                        CampaignFileService.AppendJsonLineToPath(CampaignFileService.CampaignFile(campaign, "actions", "actions.jsonl"),
                            TestDict("campaignId", campaign, "id", row["id"], "ts", now, "status", "obsolete", "report", row["report"]));
                }
            }
            return TestDict("ok", true, "retired", retired);
        }
    }
}
