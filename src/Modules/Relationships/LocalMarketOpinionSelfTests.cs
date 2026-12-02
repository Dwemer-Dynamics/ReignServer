using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Core.Contracts.Relationships;

namespace ReignBetaServer
{
    internal static partial class RelationshipsService
    {
        private static void CheckLocalMarketOpinions(string campaign, Action<string, bool, string> add)
        {
            var levels = new[] { -100, -50, 0, 50, 100 };
            add("town_price_policy_five_opinions",
                levels.Select(x => ReignMarketOpinion.Quote(100, x, false)).SequenceEqual(new[] { 400, 250, 100, 90, 80 })
                && levels.Select(x => ReignMarketOpinion.Quote(100, x, true)).SequenceEqual(new[] { 25, 40, 100, 110, 120 }),
                "Hostility scales both native prices reciprocally and goodwill interpolates each side.");
            add("town_price_same_item_reversal_and_limits",
                ReignMarketOpinion.Quote(95, 100, true, ReignMarketOpinion.Quote(100, 100, false)) == 80
                && ReignMarketOpinion.Quote(int.MaxValue, -100, false) == int.MaxValue
                && ReignMarketOpinion.Quote(1, -100, true) == 1 && ReignMarketOpinion.Quote(0, 100, true) == 0
                && ReignMarketOpinion.Quote(17, 0, true, 1) == 17,
                "The favorable sale uses the actual buy ceiling. Neutral, free and integral native prices are preserved.");
            add("town_price_notables_owner_weighting",
                ReignMarketOpinion.TownOpinion(new[] { 100, 0, -10 }, -20) == 5
                && ReignMarketOpinion.TownOpinion(new[] { 100, 0 }, null) == 50
                && ReignMarketOpinion.TownOpinion(Array.Empty<int>(), -40) == -40
                && ReignMarketOpinion.TownOpinion(Array.Empty<int>(), null) == 0,
                "Missing local opinions count as neutral observations. A missing whole side leaves the available side.");

            const string trader = "market_trader", notable = "market_notable", owner = "market_owner", timeline = "main";
            using var c = ReignDatabase.OpenCampaignConnection(campaign);
            EnsureMbtiRelationshipSchema(c);
            EnsureWorldRelationshipSchema(c);
            using var tx = c.BeginTransaction();
            var requests = new List<Dictionary<string, object>>
            {
                TestDict("token", 17, "place", "town", "trader", trader, "owner", owner,
                    "notables", new[] { notable, "unknown_notable", notable, trader }),
                TestDict("token", 18, "place", "village", "trader", notable, "owner", notable, "notables", new[] { trader }),
                TestDict("token", 19, "place", "town", "trader", "", "notables", Array.Empty<string>())
            };
            add("town_opinions_require_visible_policy_checkpoint",
                !ReadBool(ReadLocalMarketSnapshot(c, campaign, timeline, requests), "active", true),
                "Pre-conversion campaigns keep the native prices and volunteer relation.");
            foreach (var pair in new[] { (notable, -60, 37), (owner, 80, 12) })
                RelationshipsStore.UpsertRelationshipPairChemistry(c, TestDict("pair", AmbientPairKey(pair.Item1, trader),
                    "a", pair.Item1, "b", trader, "typeA", "ISTJ", "typeB", "ENTP", "baseAB", 50, "baseBA", 50,
                    "chanceAB", 50, "chanceBA", 50, "affinityAB", pair.Item2, "affinityBA", pair.Item3,
                    "tagAB", "acquaintance", "tagBA", "acquaintance", "day", 1, "projected", 0,
                    "pending", 0, "action", "", "version", MbtiChemistryVersion, "ts", 1));
            ReputationStore.RecordWitnessPolicyActivation(c, timeline, "isolated_market_preconversion");
            var result = ReadLocalMarketSnapshot(c, campaign, timeline, requests);
            var rows = ReadDictionaryList(result, "rows");
            var first = rows.FirstOrDefault(row => ReadInt(row, "token", 0) == 17);
            var second = rows.FirstOrDefault(row => ReadInt(row, "token", 0) == 18);
            add("town_opinions_bound_to_actual_trader_notable_and_owner",
                ReadBool(result, "active", false) && rows.Count == 2 && first != null && second != null
                && first["notables"] is Dictionary<string, int> scores && scores.Count == 2 && scores[notable] == -60
                && scores["unknown_notable"] == 0 && ReadDouble(first, "opinion", 999) == 25
                && ReadDouble(second, "opinion", 999) == 37,
                "One batch resolves actual directions, ignores self and duplicates, counts a stranger and rejects the missing trader.");
            add("town_opinions_exclude_unrelated_timeline",
                !ReadBool(ReadLocalMarketSnapshot(c, campaign, "unrelated_market_branch", requests), "active", true),
                "A branch without the activation receipt cannot consume another branch's price projection.");
            tx.Rollback();
        }
    }
}
