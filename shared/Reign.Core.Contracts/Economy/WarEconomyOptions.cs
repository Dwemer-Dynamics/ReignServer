using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;

namespace Reign.Core.Contracts.Economy
{
    // Shared, immutable and provider-free. No campaign state is changed by a preference.
    public sealed class WarEconomyOptions
    {
        public const int Version = 1;
        public const string Prefix = "economy";
        public const string NpcTradePrefix = "economyNpcTrade";
        public const string QuietTradePrefix = NpcTradePrefix + "Quiet";
        public const string QuietTradeEnvelopeKey = "quietTownTrade";
        public static bool IsQuietTradeOption(string key) => key.StartsWith(QuietTradePrefix, StringComparison.Ordinal);
        public const string QuietTradeEnabledKey = QuietTradePrefix + "Enabled";
        public const string QuietTradeWartimeKey = QuietTradePrefix + "WartimeEnabled";
        private const string QuietBuyKey = QuietTradePrefix + "BuyPercent", QuietSellKey = QuietTradePrefix + "SellPercent",
            QuietGapKey = QuietTradePrefix + "GapDays", QuietWindowKey = QuietTradePrefix + "WindowDays",
            QuietMeaningfulKey = QuietTradePrefix + "MeaningfulPercent", QuietRecoveryKey = QuietTradePrefix + "RecoveryDays",
            QuietTravelRankKey = QuietTradePrefix + "LongHaulRankPercent", QuietFreightRateKey = QuietTradePrefix + "LongHaulRebatePercent",
            QuietTravelStartKey = QuietTradePrefix + "LongHaulStartDays", QuietTravelFullKey = QuietTradePrefix + "LongHaulFullDays",
            QuietFreightCapKey = QuietTradePrefix + "LongHaulTownDailyCap";
        public const int QuietTradeMaxHistoryDays = 56;
        public const int QuietTradeMaxBonusPercent = 20;
        public const string SiegeGoldMultiplierKey = "economySiegeGoldMultiplier";
        public const string SiegeFoodMultiplierKey = "economySiegeFoodMultiplier";
        public const string SiegeUpkeepEnvelopeKey = "siegeUpkeep";
        public const string CampaignLogisticsEnvelopeKey = "campaignLogistics";
        public const string MilitaryManningEnvelopeKey = "militaryManning";
        public const string PeaceFieldTargetKey = "economyPeaceFieldTargetPercent";
        public const int LongSiegeDays = 7;
        public const double LongSiegeGoldFactor = 1.25;
        public const double SiegeCampFoodSurcharge = .20;
        public const double LongSiegeFoodSurcharge = .40;

        public static bool IsSiegeMultiplier(string key) => key == SiegeGoldMultiplierKey || key == SiegeFoodMultiplierKey;
        public static bool IsArmyUpkeepOption(string key) => key.StartsWith("economyArmy", StringComparison.Ordinal);
        public static bool IsWorkshopOption(string key) => key.StartsWith("economyWorkshop", StringComparison.Ordinal);
        public static bool IsFrontierRaidOption(string key) =>
            key.StartsWith("economyRaidOffensive", StringComparison.Ordinal)
            || key.StartsWith("economyRaidFallback", StringComparison.Ordinal)
            || key.StartsWith("economyRaidShortTrip", StringComparison.Ordinal)
            || key.StartsWith("economyRaidFrontier", StringComparison.Ordinal)
            || key.StartsWith("economyRaidRepeat", StringComparison.Ordinal)
            || key.StartsWith("economyRaidSameTown", StringComparison.Ordinal);
        public static bool IsCampaignLogisticsOption(string key) => IsArmyUpkeepOption(key)
            || IsWorkshopOption(key) || IsFrontierRaidOption(key) || key == "economySiegeReadinessEnabled";
        public static bool IsMilitaryManningOption(string key) => key == PeaceFieldTargetKey;
        public static bool IsRetiredGarrisonOption(string key)
            => key == "economyPeaceGarrisonTargetPercent" || key == "economyGarrisonWagesEnabled" || key == "economyGarrisonWageFactor";
        public sealed class NumberOption
        {
            public string Label { get; }
            public double Default { get; }
            public double Minimum { get; }
            public double Maximum { get; }
            public double Step { get; }
            public NumberOption(string label, double value, double minimum, double maximum, double step)
            { Label = label; Default = value; Minimum = minimum; Maximum = maximum; Step = step; }
        }
        public static IReadOnlyDictionary<string, string> Switches { get; } = new ReadOnlyDictionary<string, string>(new Dictionary<string, string> {
            ["economyTroopWagesEnabled"] = "Custom troop wages",
            ["economyRecruitPricesEnabled"] = "Recruitment and upgrade premiums",
            ["economyVillageCurveEnabled"] = "Continuous village output",
            ["economyGarrisonFoodEnabled"] = "Garrison food savings",
            ["economyReservesEnabled"] = "Automatic military spending reserves",
            ["economyRaidFoodEnabled"] = "Raid food disruption",
            ["economySiegeReadinessEnabled"] = "Require NPC siege funding and supplies",
            ["economyWorkshopUnlimitedOwnership"] = "Remove the player workshop ownership cap",
            ["economyRaidOffensiveFallbackEnabled"] = "Encourage raids when a siege is unaffordable",
            ["economyRaidShortTripEnabled"] = "Allow adequately supplied short raids",
            ["economyRaidFrontierDispatchEnabled"] = "Allow NPC kingdoms to assign frontier raids",
            ["economyNpcTradeCaravansEnabled"] = "Enable NPC clan caravans",
            ["economyNpcTradeConvoysEnabled"] = "Enable NPC clan convoys",
            [QuietTradeEnabledKey] = "Quiet-town trade bonuses",
            [QuietTradeWartimeKey] = "Allow bonuses on non-hostile wartime trade routes"
        });
        public static IReadOnlyDictionary<string, NumberOption> Numbers { get; } = CreateNumbers();
        private static IReadOnlyDictionary<string, NumberOption> CreateNumbers()
        {
            var result = new Dictionary<string, NumberOption>(StringComparer.Ordinal);
            var wages = new double[] { 3, 6, 12, 18, 24, 40, 68, 92 };
            var recruits = new double[] { 3, 3, 3.6, 4.5, 6, 8.25, 10.5, 10.5 };
            for (int tier = 0; tier < wages.Length; tier++)
            {
                string label = "Tier " + tier + (tier == 7 ? "+" : "");
                result["economyTroopWageTier" + tier] = new NumberOption(label + " wage", wages[tier], 0, 500, 1);
                result["economyRecruitTier" + tier] = new NumberOption(label + " recruitment multiplier", recruits[tier], 1, 20, .05);
            }
            result["economyVillageOutputScale"] = new NumberOption("Village output scale", 1, .1, 3, .05);
            result["economyVillageFood10"] = new NumberOption("Output at 10 hearths", 2, .1, 20, .1);
            result["economyVillageFood300"] = new NumberOption("Output at 300 hearths", 11, .1, 100, .1);
            result["economyVillageFood600"] = new NumberOption("Output at 600 hearths", 16.5, .1, 150, .1);
            result["economyVillageFood1200"] = new NumberOption("Output at 1,200 hearths", 22, .1, 200, .1);
            result[PeaceFieldTargetKey] = new NumberOption("Player kingdom automatic peace party target (%)", 45, 10, 100, 1);
            result["economyGarrisonMenPerFood"] = new NumberOption("Garrison soldiers per food", 25, 20, 100, 1);
            result["economyRecruitReserveDays"] = new NumberOption("Recruitment wage reserve (days)", 7, 0, 30, 1);
            result["economyUpgradeReserveDays"] = new NumberOption("Upgrade wage reserve (days)", 14, 0, 60, 1);
            result["economyRaidShutdownPercent"] = new NumberOption("Applied raid damage for food shutdown (%)", 25, 5, 100, 1);
            result["economyRaidPartialDays"] = new NumberOption("Partial raid recovery (functioning days)", 40, 1, 365, 1);
            result["economyRaidFullDays"] = new NumberOption("Full looting recovery (functioning days)", 60, 1, 730, 1);
            result["economyRaidStressSpeed"] = new NumberOption("Stressed recovery speed (fraction)", .5, .05, 1, .05);
            result[SiegeGoldMultiplierKey] = new NumberOption("Siege gold multiplier (×)", 5, 0, 10, .1);
            result[SiegeFoodMultiplierKey] = new NumberOption("Siege food surcharge multiplier (×)", 1, 0, 3, .05);
            result["economyArmyGoldPerSoldierDay"] = new NumberOption("Army cost per soldier per day (denars)", 10, 0, int.MaxValue, 1);
            result["economyArmyFoodExtraPercent"] = new NumberOption("Army extra food use (%)", 10, 0, 1000, 1);
            result["economyWorkshopPurchaseMultiplier"] = new NumberOption("Workshop purchase price multiplier (×)", 1.5, .1, 10, .05);
            result["economyRaidFallbackScoreMultiplier"] = new NumberOption("Raid preference after a blocked siege (×)", 2, 1, 10, .1);
            result["economyRaidFallbackDays"] = new NumberOption("Blocked-siege raid preference (days)", 5, 1, 30, 1);
            result["economyRaidShortTripMinimumFoodDays"] = new NumberOption("Minimum food for short raids (days)", 4, 1, 8, 1);
            result["economyRaidShortTripFoodBufferDays"] = new NumberOption("Short-raid food buffer (days)", 2, 0, 8, 1);
            result["economyRaidFrontierDispatchIntervalDays"] = new NumberOption("Minimum days between assignments per front", 6, 1, 60, 1);
            result["economyRaidRepeatPenaltyDays"] = new NumberOption("Recent raid penalty (days)", 20, 0, 120, 1);
            result["economyRaidRepeatScoreMultiplier"] = new NumberOption("Recent raid target preference (×)", .35, 0, 1, .05);
            result["economyRaidSameTownSupplyPenaltyThresholdPercent"] = new NumberOption("Damaged feeder villages before penalty (%)", 50, 1, 100, 1);
            result["economyNpcTradeCaravanPrice"] = new NumberOption("Caravan formation price (denars)", 15000, 1, 250000, 1);
            result["economyNpcTradeConvoyPrice"] = new NumberOption("Convoy formation price (denars)", 30000, 1, 250000, 1);
            result["economyNpcTradeCashPercent"] = new NumberOption("Maximum share of clan cash (%)", 50, 1, 100, 1);
            result["economyNpcTradeDailyChance"] = new NumberOption("Daily launch chance per eligible clan (%)", 4, 0, 100, .1);
            result["economyNpcTradeCaravanLimit"] = new NumberOption("Active caravans per clan", 1, 1, 8, 1);
            result["economyNpcTradeConvoyLimit"] = new NumberOption("Active convoys per clan", 1, 1, 8, 1);
            result[QuietBuyKey] = new NumberOption("Buying bonus (%)", 12, 0, QuietTradeMaxBonusPercent, 1);
            result[QuietSellKey] = new NumberOption("Selling bonus (%)", 16, 0, QuietTradeMaxBonusPercent, 1);
            result[QuietGapKey] = new NumberOption("Days without a meaningful trade for the full bonus", 7, 1, QuietTradeMaxHistoryDays, 1);
            result[QuietWindowKey] = new NumberOption("Recent trade lookback (days)", 14, 1, QuietTradeMaxHistoryDays, 1);
            result[QuietMeaningfulKey] = new NumberOption("Meaningful trade size (% of median stay)", 25, 1, 100, 1);
            result[QuietRecoveryKey] = new NumberOption("Distinct trade days to remove the bonus", 3, 1, QuietTradeMaxHistoryDays, 1);
            result[QuietTravelRankKey] = new NumberOption("Extra long-haul route score (%)", 25, 0, 30, 1);
            result[QuietFreightRateKey] = new NumberOption("Full-distance rebate on caravan sales (%)", 6, 0, 10, .5);
            result[QuietTravelStartKey] = new NumberOption("Journey length where long-haul bonuses begin (days)", 1, .25, 10, .25);
            result[QuietTravelFullKey] = new NumberOption("Journey length for the full long-haul bonus (days)", 4, .5, 14, .25);
            result[QuietFreightCapKey] = new NumberOption("Maximum local tariff contribution per town per day (denars)", 250, 0, 1000, 1);
            return new ReadOnlyDictionary<string, NumberOption>(result);
        }
        private readonly IReadOnlyDictionary<string, object> _values;
        private WarEconomyOptions(Dictionary<string, object> values) => _values = new ReadOnlyDictionary<string, object>(values);
        public static WarEconomyOptions Defaults { get; } = new WarEconomyOptions(DefaultValues());
        public static Dictionary<string, object> DefaultValues()
        {
            var values = Switches.Keys.ToDictionary(key => key, key => (object)!key.StartsWith(NpcTradePrefix, StringComparison.Ordinal), StringComparer.Ordinal);
            values[QuietTradeWartimeKey] = true;
            foreach (var pair in Numbers) values[pair.Key] = pair.Value.Default;
            return values;
        }
        public bool Enabled(string key) => (bool)_values[key];
        public double Number(string key) => (double)_values[key];
        public Dictionary<string, object> Values() => _values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        public static bool TryCreate(IDictionary<string, object> input, bool requireComplete, out WarEconomyOptions options, out string error)
        {
            options = Defaults;
            error = "";
            if (input == null) { error = "War Economy options are missing."; return false; }
            var values = DefaultValues();
            foreach (string key in input.Keys.Where(key => key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)))
                if (!values.ContainsKey(key) && !IsRetiredGarrisonOption(key)) { error = "Unknown War Economy option: " + key; return false; }
            foreach (string key in Switches.Keys)
            {
                if (!input.TryGetValue(key, out var value)) { if (requireComplete) { error = "Missing " + key; return false; } continue; }
                if (!(value is bool)) { error = Switches[key] + " must be on or off."; return false; }
                values[key] = value;
            }
            foreach (var pair in Numbers)
            {
                if (!input.TryGetValue(pair.Key, out var value)) { if (requireComplete) { error = "Missing " + pair.Key; return false; } continue; }
                if (!(value is byte || value is short || value is int || value is long || value is float || value is double || value is decimal))
                { error = pair.Value.Label + " must be a number."; return false; }
                double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                double steps = (number - pair.Value.Minimum) / pair.Value.Step;
                if (double.IsNaN(number) || double.IsInfinity(number) || number < pair.Value.Minimum || number > pair.Value.Maximum
                    || Math.Abs(steps - Math.Round(steps)) > .000001)
                { error = pair.Value.Label + " must be from " + pair.Value.Minimum.ToString(CultureInfo.InvariantCulture) + " to " + pair.Value.Maximum.ToString(CultureInfo.InvariantCulture) + " in steps of " + pair.Value.Step.ToString(CultureInfo.InvariantCulture) + "."; return false; }
                // Values within floating-point tolerance represent the same setting.
                // Canonicalize before integer wage casts and persistence.
                values[pair.Key] = Math.Round(pair.Value.Minimum + Math.Round(steps) * pair.Value.Step, 8);
            }
            double N(string key) => (double)values[key];
            if (N("economyRaidFullDays") < N("economyRaidPartialDays"))
            { error = "Full looting recovery must not be shorter than partial raid recovery."; return false; }
            for (int tier = 1; tier < 8; tier++)
                if (N("economyTroopWageTier" + tier) < N("economyTroopWageTier" + (tier - 1))
                    || N("economyRecruitTier" + tier) < N("economyRecruitTier" + (tier - 1)))
                { error = "Higher troop tiers cannot have a lower wage or recruitment multiplier."; return false; }
            double a = N("economyVillageFood10"), b = N("economyVillageFood300"), c = N("economyVillageFood600"), d = N("economyVillageFood1200");
            if (a >= b || b > c || c > d || (d - c) / 600 > (c - b) / 300 + .000001)
            { error = "Village output must rise from 10 to 300 hearths, never decrease, and grow no faster above 600 hearths."; return false; }
            if (N(QuietGapKey) > N(QuietWindowKey) || N(QuietRecoveryKey) > N(QuietWindowKey))
            { error = "Quiet-town gap and recovery days must fit within the recent trade lookback."; return false; }
            if (N(QuietTravelFullKey) <= N(QuietTravelStartKey))
            { error = "The full long-haul bonus must require a longer journey than the starting threshold."; return false; }
            options = new WarEconomyOptions(values);
            return true;
        }
        public int TroopWage(int tier, bool mercenary, int nativeWage)
            => !Enabled("economyTroopWagesEnabled") ? nativeWage : (int)(Number("economyTroopWageTier" + Math.Max(0, Math.Min(7, tier))) * (mercenary ? 1.5 : 1));
        public double RecruitMultiplier(int tier) => Enabled("economyRecruitPricesEnabled") ? Number("economyRecruitTier" + Math.Max(0, Math.Min(7, tier))) : 1;
        public bool NpcTradeEnabled(bool convoy) => Enabled(convoy ? "economyNpcTradeConvoysEnabled" : "economyNpcTradeCaravansEnabled");
        public bool QuietTradeEnabled => Enabled(QuietTradeEnabledKey);
        public double QuietTradeRate(bool caravanBuying) => Number(caravanBuying ? QuietBuyKey : QuietSellKey) / 100;
        public int QuietTradeGapDays => (int)Number(QuietGapKey);
        public int QuietTradeWindowDays => (int)Number(QuietWindowKey);
        public double QuietTradeMeaningfulFraction => Number(QuietMeaningfulKey) / 100;
        public int QuietTradeRecoveryDays => (int)Number(QuietRecoveryKey);
        public bool QuietTradeWartimeEnabled => Enabled(QuietTradeWartimeKey);
        public double QuietTravelRankRate => Number(QuietTravelRankKey) / 100;
        public double QuietFreightRebateRate => Number(QuietFreightRateKey) / 100;
        public double QuietTravelStartDays => Number(QuietTravelStartKey);
        public double QuietTravelFullDays => Number(QuietTravelFullKey);
        public int QuietFreightTownDailyCap => (int)Number(QuietFreightCapKey);
        public int NpcTradePrice(bool convoy) => (int)Number(convoy ? "economyNpcTradeConvoyPrice" : "economyNpcTradeCaravanPrice");
        public int NpcTradeLimit(bool convoy) => (int)Number(convoy ? "economyNpcTradeConvoyLimit" : "economyNpcTradeCaravanLimit");
        public int NpcTradeCashPercent => (int)Number("economyNpcTradeCashPercent");
        public int NpcTradeDailyBasisPoints => (int)Math.Round(Number("economyNpcTradeDailyChance") * 100);
        public int ReserveDays(bool upgrade) => Enabled("economyReservesEnabled") ? (int)Number(upgrade ? "economyUpgradeReserveDays" : "economyRecruitReserveDays") : 0;
        public double SiegeGoldMultiplier => Number(SiegeGoldMultiplierKey);
        public double SiegeFoodMultiplier => Number(SiegeFoodMultiplierKey);
        public int PeaceFieldTargetPercent => (int)Number(PeaceFieldTargetKey);
        public int GarrisonMenPerFood => Enabled("economyGarrisonFoodEnabled") ? (int)Number("economyGarrisonMenPerFood") : 20;
        public double HealthyFood(double hearth, double nativeFood)
        {
            if (!Enabled("economyVillageCurveEnabled")) return nativeFood;
            hearth = Math.Max(0, hearth);
            double a = Number("economyVillageFood10"), b = Number("economyVillageFood300"), c = Number("economyVillageFood600"), d = Number("economyVillageFood1200");
            double output = hearth <= 10 ? a * Math.Pow(hearth / 10, Math.Log(6) / Math.Log(30))
                : hearth <= 300 ? a * Math.Pow(hearth / 10, Math.Log(b / a) / Math.Log(30))
                : hearth <= 600 ? b + (c - b) * (hearth - 300) / 300 : c + (d - c) * (hearth - 600) / 600;
            return output * Number("economyVillageOutputScale");
        }
    }
}
