using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace ReignServer
{
    internal static partial class RebellionService
    {
        private const int ActiveReportClanLimit = 512;

        private static bool ApplyEvaluatedRoster(Dictionary<string, object> saved, Dictionary<string, object> update, double day,
            List<Dictionary<string, object>> kingdoms)
        {
            var report = ReadDictionary(saved, "activeReport");
            if (!saved.ContainsKey("activeReport"))
            {
                // Older clients sent the union in the parent row and the native rebel
                // clans separately. Require both snapshots before using that difference.
                string rebels = ReadString(saved, "rebelKingdomId", "");
                string parent = ReadString(saved, "parentKingdomId", "");
                var rebelRealm = FindBackingKingdom(kingdoms, rebels);
                var parentRealm = FindBackingKingdom(kingdoms, parent);
                if (rebelRealm == null || parentRealm == null || ReadBool(rebelRealm, "isEliminated", false)
                    || ReadBool(parentRealm, "isEliminated", false)) return false;
                var rebelIds = ReadDictionaryList(rebelRealm, "clans")
                    .Select(x => ReadString(x, "clanId", "")).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var combined = ReadDictionaryList(parentRealm, "clans")
                    .Select(x => ReadString(x, "clanId", "")).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!rebelIds.IsSubsetOf(combined)) return false;
                var measurements = ReadDictionaryList(update, "memberships")
                    .ToLookup(x => ReadString(x, "clanId", ""), StringComparer.OrdinalIgnoreCase);
                var members = new List<Dictionary<string, object>>();
                foreach (var prior in ReadDictionaryList(saved, "memberships"))
                {
                    string side = ReadString(prior, "side", "");
                    if (side != "rebel" && side != "loyalist") continue;
                    string clanId = ReadString(prior, "clanId", "");
                    var matches = measurements[clanId].ToList();
                    if (matches.Count == 0) continue;
                    if (matches.Count != 1 || !combined.Contains(clanId)) return false;
                    members.Add(new Dictionary<string, object>(matches[0])
                    {
                        ["committedSide"] = side,
                        ["nativeKingdomId"] = rebelIds.Contains(clanId) ? rebels : parent,
                        ["playerChoiceRequired"] = ReadBool(prior, "playerChoiceRequired", false)
                    });
                }
                report = new Dictionary<string, object>(saved) { ["memberships"] = members };
            }
            return ApplyActiveReport(report, update, day);
        }

        // Replace only the reporting fields. Support and judgment diagnostics belong
        // to the evaluation, while the observed roster belongs to the native campaign.
        private static bool ApplyActiveReport(Dictionary<string, object> report, Dictionary<string, object> target, double day)
        {
            if (report == null || target == null || ReadString(report, "stage", "") != "civil_war"
                || !double.IsFinite(day) || day < 0d || day < ReadDouble(target, "rosterDay", -1d)
                || day < ReadDouble(target, "evaluationDay", -1d)
                || !report.TryGetValue("memberships", out object raw) || raw is not IList rows
                || rows.Count == 0 || rows.Count > ActiveReportClanLimit) return false;
            foreach (string key in new[] { "movementId", "parentKingdomId", "rebelKingdomId", "leaderClanId" })
                if (string.IsNullOrWhiteSpace(ReadString(report, key, ""))
                    || ReadString(report, key, "") != ReadString(target, key, "")) return false;

            string parent = ReadString(report, "parentKingdomId", "");
            string rebels = ReadString(report, "rebelKingdomId", "");
            string founder = ReadString(report, "leaderClanId", "");
            if (string.Equals(parent, rebels, StringComparison.OrdinalIgnoreCase)) return false;
            var diagnostics = ReadDictionaryList(target, "memberships")
                .ToLookup(x => ReadString(x, "clanId", ""), StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var members = new List<Dictionary<string, object>>(rows.Count);
            bool founderPresent = false;
            foreach (object value in rows)
            {
                if (value is not Dictionary<string, object> row) return false;
                string clan = ReadString(row, "clanId", "");
                string realm = ReadString(row, "nativeKingdomId", "");
                string commitment = ReadString(row, "committedSide", "");
                double power = ReadDouble(row, "clanPower", double.NaN);
                double forts = ReadDouble(row, "fortificationCount", double.NaN);
                if (string.IsNullOrWhiteSpace(clan) || !seen.Add(clan) || (realm != rebels && realm != parent)
                    || (commitment != "rebel" && commitment != "loyalist")
                    || !double.IsFinite(power) || power < 0d || !double.IsFinite(forts)
                    || forts < 0 || forts > int.MaxValue || forts != Math.Truncate(forts)) return false;
                if (clan == founder && realm == rebels && commitment == "rebel") founderPresent = true;
                var prior = diagnostics[clan].FirstOrDefault();
                var member = new Dictionary<string, object>
                {
                    ["clanId"] = clan, ["leaderHeroId"] = ReadString(row, "leaderHeroId", ""),
                    ["side"] = realm == rebels ? "rebel" : "loyalist", ["committedSide"] = commitment,
                    ["nativeKingdomId"] = realm, ["clanPower"] = power, ["fortificationCount"] = (int)forts,
                    ["switchCount"] = ReadInt(row, "switchCount", 0), ["lastSwitchDay"] = ReadDouble(row, "lastSwitchDay", 0d),
                    ["playerChoiceRequired"] = ReadBool(row, "playerChoiceRequired", false),
                    ["supportScore"] = ReadDouble(prior, "supportScore", ReadDouble(row, "supportScore", 0d))
                };
                if (prior != null)
                    foreach (string key in new[] { "switchThreshold", "judgmentIfLoyalistsWin", "judgmentIfRebelsWin" })
                        if (prior.TryGetValue(key, out object detail)) member[key] = detail;
                members.Add(member);
            }
            if (!founderPresent) return false;
            target["memberships"] = members;
            target["rosterDay"] = day;
            foreach (string side in new[] { "rebel", "loyalist" })
            {
                var group = members.Where(x => (string)x["side"] == side).ToList();
                target[side + "ClanCount"] = group.Count;
                target[side + "FortificationCount"] = group.Sum(x => (long)(int)x["fortificationCount"]);
                target[side + "Power"] = Math.Round(group.Sum(x => (double)x["clanPower"]), 2);
            }
            return true;
        }

        private static Dictionary<string, object> MirrorActiveReports(Dictionary<string, object> payload,
            string campaignId, string timelineId, object expectedGeneration)
        {
            var invalid = new Dictionary<string, object> { ["ok"] = false, ["error"] = "Invalid or stale active rebellion report." };
            double day = ReadDouble(payload, "worldDay", double.NaN);
            if (!double.IsFinite(day) || day < 0d || !payload.TryGetValue("activeReports", out object raw)
                || raw is not IList batch || batch.Count == 0 || batch.Count > ResolvedProjectionBatchSize
                || payload.ContainsKey("movements") || payload.ContainsKey("kingdoms")) return invalid;
            using var scope = WorldSimulationService.EnterWorldHistoryTimelineScope(campaignId);
            if (!HasCurrentRebellionEvaluationOwner(payload, expectedGeneration)) return StaleRebellionEvaluationOwner();
            using var connection = ReignPostgreSqlStorage.TryOpenRegisteredCampaignConnection(campaignId, trackCampaignMutations: true);
            if (connection == null || !RebellionEvaluationOwnerMatches(connection, payload, expectedGeneration))
                return StaleRebellionEvaluationOwner();

            // An observation can repair an existing report only. It cannot open a war,
            // transition its stage, renew a cooldown or evaluate diplomatic decisions.
            if (!WorldSimulationService.TableExists(connection, "rebellion_movements")) return invalid;
            using var transaction = connection.BeginTransaction();
            var ids = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object value in batch)
            {
                if (value is not Dictionary<string, object> report) return invalid;
                string id = ReadString(report, "movementId", "");
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) return invalid;
                var parameters = new Dictionary<string, object> { ["id"] = id, ["campaign"] = campaignId, ["timeline"] = timelineId };
                var stored = RebellionStore.SelectRebellionMovements2(connection, parameters, transaction).SingleOrDefault();
                // Another war may still be awaiting its first evaluation, or have
                // just resolved. Do not acknowledge it or starve unrelated repairs.
                if (ReadString(stored, "campaign_id", "") != campaignId || ReadString(stored, "timeline_id", "") != timelineId
                    || ReadString(stored, "stage", "") != "civil_war") continue;
                var target = Json.Deserialize<Dictionary<string, object>>(ReadString(stored, "payload_json", "{}"));
                if (ReadDouble(target, "rosterDay", -1d) > day || ReadDouble(target, "evaluationDay", -1d) > day) continue;
                if (ReadString(target, "stage", "") != "civil_war" || !ApplyActiveReport(report, target, day)) return invalid;
                parameters["payload"] = Json.Serialize(target);
                RebellionStore.UpdateActiveReport(connection, parameters, transaction);
                ReplaceReportedMemberships(connection, transaction, id, target);
                ids.Add(id);
            }
            if (ids.Count == 0) return invalid;
            transaction.Commit();
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["status"] = "active_reports_mirrored", ["movementIds"] = ids,
                ["ownership"] = RebellionEvaluationOwnership(campaignId, timelineId, expectedGeneration)
            };
        }
    }
}
