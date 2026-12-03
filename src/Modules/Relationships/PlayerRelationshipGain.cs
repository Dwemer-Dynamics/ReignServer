using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class RelationshipsService
    {
        private const int OrdinaryPlayerAffinityGainPerDay = 10;

        private static int PlayerRelationshipDay(double worldDay) => (int)Math.Floor(worldDay + 0.000001d);

        private readonly record struct PlayerGainDecision(int Requested, int Budgeted, int Applied, int Allowance, bool UsedLargeGain);

        private static PlayerGainDecision DecidePlayerGain(int requested, int priorAffinity, int grantedToday, int earlierLargeAllowance,
            int observedCapacity=int.MaxValue)
        {
            bool largeAvailable = earlierLargeAllowance == 0 && requested > OrdinaryPlayerAffinityGainPerDay;
            int allowance = earlierLargeAllowance > 0 ? earlierLargeAllowance
                : largeAvailable ? requested : OrdinaryPlayerAffinityGainPerDay;
            int budgeted = earlierLargeAllowance > 0 ? 0 : Math.Min(requested, Math.Max(0, allowance - grantedToday));
            int applied = Math.Min(budgeted, Math.Min(observedCapacity, Math.Max(0, 100 - priorAffinity)));
            return new PlayerGainDecision(requested, budgeted, applied, allowance, largeAvailable && applied > 0);
        }

        // The caller owns both the campaign relationship lock and the transaction for the accepted source.
        private static PlayerGainDecision ApplyPlayerRelationshipGainBudget(ReignDbConnection connection,
            string sourceId, string source, string timelineId, string observerId, string playerId,
            double worldDay, int priorAffinity, int requestedGain, int observedCapacity=int.MaxValue)
        {
            var keys = new Dictionary<string, object>
            {
                ["id"] = sourceId, ["source"] = source, ["timeline"] = FirstNonEmpty(timelineId, "main"),
                ["observer"] = observerId.ToLowerInvariant(), ["player"] = playerId.ToLowerInvariant(),
                ["day"] = PlayerRelationshipDay(worldDay), ["worldTime"] = worldDay,
                ["requested"] = requestedGain, ["prior"] = priorAffinity
            };
            var totals = RelationshipsStore.ReadPlayerGainTotals(connection, keys).Single();
            int previous = ReadInt(totals, "gain", 0);
            var decision = DecidePlayerGain(requestedGain, priorAffinity, previous, ReadInt(totals, "large_allowance", 0), observedCapacity);
            keys["budgeted"] = decision.Budgeted;
            keys["applied"] = decision.Applied;
            keys["previous"] = previous;
            keys["allowance"] = decision.Allowance;
            keys["large"] = decision.UsedLargeGain ? 1 : 0;
            RelationshipsStore.RecordPlayerGain(connection, keys);
            return decision;
        }

        // Only accepted gameplay operations call this, within their relationship transaction.
        // Projection, migration, public opinion and NPC-to-NPC chemistry have separate owners.
        internal static int BudgetAcceptedDirectGain(ReignDbConnection connection, string timelineId,
            string observerId, string targetId, string source, string operationId, double worldDay, int requested,
            Dictionary<string, object> pair = null, string confirmedPlayerId = null, int? currentAffinity = null)
        {
            if (requested <= 0) return requested;
            if (string.IsNullOrWhiteSpace(confirmedPlayerId))
            {
                var players = LoadNativeRelationPlayerHeroIds(connection);
                if (!players.Contains(targetId) || players.Contains(observerId)) return requested;
            }
            else if (!targetId.Equals(confirmedPlayerId, StringComparison.OrdinalIgnoreCase)
                || observerId.Equals(confirmedPlayerId, StringComparison.OrdinalIgnoreCase)) return requested;

            if (string.IsNullOrWhiteSpace(operationId))
                throw new ArgumentException("An accepted player gain requires its gameplay operation ID.", nameof(operationId));
            string timeline = FirstNonEmpty(timelineId, "main");
            string cause = "direct_" + DialogueService.PromptHash(Json.Serialize(new[] {
                source, operationId, observerId.ToLowerInvariant(), targetId.ToLowerInvariant() })) + ":";
            string id = cause + timeline;
            if (RelationshipsStore.HasDirectPlayerGain(connection, timeline, id, cause, observerId, targetId, PlayerRelationshipDay(worldDay)))
                return 0;

            string pairKey = AmbientPairKey(observerId, targetId);
            if (pair==null && !currentAffinity.HasValue)
                pair=RelationshipsStore.SelectRelationshipPairChemistry8(connection,new Dictionary<string, object> { ["pair"] = pairKey }).FirstOrDefault();
            string column = pairKey.StartsWith(observerId + "|", StringComparison.OrdinalIgnoreCase)
                ? "affinity_a_to_b" : "affinity_b_to_a";
            return ApplyPlayerRelationshipGainBudget(connection, id, source, timeline, observerId, targetId,
                worldDay, currentAffinity ?? ReadInt(pair, column, 0), requested).Applied;
        }

        internal static Dictionary<string, object> ReadWorldTestPlayerRelationshipGains(
            ReignDbConnection connection, string timelineId, double latestDay)
        {
            int day = PlayerRelationshipDay(latestDay);
            var range = new Dictionary<string, object> { ["timeline"] = timelineId, ["from"] = day - 29, ["to"] = day };
            var totals = RelationshipsStore.ReadPlayerGainDiagnosticTotals(connection, range).Single();
            return new Dictionary<string, object>
            {
                ["days"] = 30, ["decisions"] = ReadInt(totals, "decisions", 0),
                ["reduced"] = ReadInt(totals, "reduced", 0), ["capacityLimited"] = ReadInt(totals, "capacity_limited", 0),
                ["largeGains"] = ReadInt(totals, "major", 0), ["recent"] = RelationshipsStore.ReadRecentPlayerGains(connection, range),
                ["nativeChanges"] = RelationshipsStore.ReadNativePlayerAwards(connection,range)
            };
        }
    }
}
