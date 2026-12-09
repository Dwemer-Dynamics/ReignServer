using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EconomyOptions = Reign.Core.Contracts.Economy.WarEconomyOptions;

namespace ReignBetaServer
{
    internal static partial class SettingsService
    {
        internal static List<Dictionary<string, object>> RunWarEconomyOptionsSelfTests()
        {
            if (string.IsNullOrWhiteSpace(Program.CampaignsRootOverride.Value)) throw new InvalidOperationException("Economy options checks require the isolated Verification Lab.");
            var rows = new List<Dictionary<string, object>>();
            void Check(string id, bool ok) => rows.Add(TestDict("caseId", "war_economy_options." + id, "suite", "interaction_architecture", "passed", ok));
            var settings = DefaultSettings(); settings["private_fixture"] = "preserve";
            var projection = WarEconomyOptionsForClient(settings);
            var originalFields = ReadDictionary(projection, "values");
            var siegeFields = ReadDictionary(projection, EconomyOptions.SiegeUpkeepEnvelopeKey);
            var logisticsFields = ReadDictionary(projection, EconomyOptions.CampaignLogisticsEnvelopeKey);
            var manningFields = ReadDictionary(projection, EconomyOptions.MilitaryManningEnvelopeKey);
            var quietFields = ReadDictionary(projection, EconomyOptions.QuietTradeEnvelopeKey);
            Check("defaults_and_public_projection", ReadWarEconomyOptions(settings).TroopWage(5, false, 0) == 40
                && originalFields.Count + siegeFields.Count + logisticsFields.Count + manningFields.Count + quietFields.Count
                    == EconomyOptions.DefaultValues().Count
                && !originalFields.ContainsKey("private_fixture"));
            Check("siege_defaults_and_legacy_envelope", siegeFields.Count == 2
                && !originalFields.Keys.Any(EconomyOptions.IsSiegeMultiplier)
                && ReadDouble(siegeFields, EconomyOptions.SiegeGoldMultiplierKey, -1) == EconomyOptions.Defaults.SiegeGoldMultiplier
                && ReadDouble(siegeFields, EconomyOptions.SiegeFoodMultiplierKey, -1) == EconomyOptions.Defaults.SiegeFoodMultiplier);
            Check("campaign_logistics_defaults_and_legacy_envelope",
                !originalFields.Keys.Any(EconomyOptions.IsCampaignLogisticsOption)
                && logisticsFields.Keys.All(EconomyOptions.IsCampaignLogisticsOption)
                && ReadDouble(logisticsFields, "economyArmyGoldPerSoldierDay", -1) == 10
                && ReadDouble(logisticsFields, "economyArmyFoodExtraPercent", -1) == 10
                && ReadDouble(logisticsFields, "economyWorkshopPurchaseMultiplier", -1) == 1.5
                && ReadDouble(logisticsFields, "economyRaidFrontierDispatchIntervalDays", -1) == 6);
            Check("manning_defaults_and_legacy_envelope",
                !originalFields.Keys.Any(EconomyOptions.IsMilitaryManningOption)
                && !logisticsFields.Keys.Any(EconomyOptions.IsMilitaryManningOption)
                && manningFields.Count == 1
                && ReadDouble(manningFields, EconomyOptions.PeaceFieldTargetKey, -1) == 45);
            Check("quiet_trade_additive_envelope", quietFields.Count == 13 && quietFields.Keys.All(EconomyOptions.IsQuietTradeOption)
                && !originalFields.Keys.Any(EconomyOptions.IsQuietTradeOption)
                && !EconomyOptions.Defaults.QuietTradeEnabled
                && EconomyOptions.Defaults.QuietTradeRate(true) == .12 && EconomyOptions.Defaults.QuietTradeRate(false) == .16
                && EconomyOptions.Defaults.QuietTradeWartimeEnabled && EconomyOptions.Defaults.QuietTravelRankRate == .15
                && EconomyOptions.Defaults.QuietFreightRebateRate == .03 && EconomyOptions.Defaults.QuietFreightTownDailyCap == 250);
            foreach (var pair in EconomyOptions.Switches)
            {
                Check(pair.Key + ".strict", ValidateWarEconomyPatch(settings, TestDict(pair.Key, false)) == ""
                    && ValidateWarEconomyPatch(settings, TestDict(pair.Key, "false")).Length > 0);
                LlmProviderService.MergeProviderSettings(settings, TestDict(pair.Key, false));
            }
            var restored = Json.Deserialize<Dictionary<string, object>>(Json.Serialize(settings));
            Check("partial_json_roundtrip", EconomyOptions.Switches.Keys.All(k => !ReadWarEconomyOptions(restored).Enabled(k))
                && ReadString(restored, "private_fixture", "") == "preserve"
                && ReadWarEconomyOptions(restored).Number("economyTroopWageTier5") == 40);
            Check("merged_validation", ValidateWarEconomyPatch(restored, TestDict("economyTroopWageTier5", 100)).Length > 0
                && ValidateWarEconomyPatch(restored, TestDict("economyTroopWageTier5", 45)).Length == 0
                && ValidateWarEconomyPatch(restored, TestDict("economyVillageFood600", 5)).Length > 0
                && ValidateWarEconomyPatch(restored, TestDict("economyInvented", true)).Length > 0
                && ValidateWarEconomyPatch(restored, TestDict("EconomyTroopWagesEnabled", false)).Length > 0);
            foreach (object invalid in new object[] { double.NaN, double.PositiveInfinity, "40", true, 40.5, -1 })
                Check("invalid_" + rows.Count, ValidateWarEconomyPatch(restored, TestDict("economyTroopWageTier5", invalid)).Length > 0);
            Check("raid_days_order", ValidateWarEconomyPatch(restored, TestDict("economyRaidPartialDays", 70)) != ""
                && ValidateWarEconomyPatch(restored, TestDict("economyRaidPartialDays", 70,"economyRaidFullDays", 90)) == "");
            Check("stale_revision", ValidateWarEconomyPatch(restored, TestDict("expectedSettingsRevision", "stale", "economyRaidFoodEnabled", true)) != "");
            restored["settingsRevision"] = "current";
            Check("matched_revision", ValidateWarEconomyPatch(restored, TestDict("expectedSettingsRevision", "current", "economyRaidFoodEnabled", true)) == "");
            Check("old_client_cannot_overwrite_prices", ValidateWarEconomyPatch(restored, TestDict("economyRecruitTier7",11.5),requireRevision:true)!=""
                && ValidateWarEconomyPatch(restored, TestDict("economyRecruitTier7",ReadWarEconomyOptions(restored).Number("economyRecruitTier7")),requireRevision:true)=="");
            var quietPatch = TestDict("expectedSettingsRevision", "current", EconomyOptions.QuietTradeEnabledKey, true,
                EconomyOptions.QuietTradePrefix + "BuyPercent", 8, EconomyOptions.QuietTradePrefix + "SellPercent", 10,
                EconomyOptions.QuietTradePrefix + "WindowDays", 10, EconomyOptions.QuietTradePrefix + "GapDays", 5,
                EconomyOptions.QuietTradeWartimeKey, false, EconomyOptions.QuietTradePrefix + "LongHaulRankPercent", 20,
                EconomyOptions.QuietTradePrefix + "LongHaulRebatePercent", 2.5);
            var quietSettings = new Dictionary<string, object>(restored, StringComparer.Ordinal);
            string quietError = ValidateWarEconomyPatch(quietSettings, quietPatch, requireRevision: true);
            LlmProviderService.MergeProviderSettings(quietSettings, quietPatch);
            var persistedQuiet = ReadWarEconomyOptions(Json.Deserialize<Dictionary<string, object>>(Json.Serialize(quietSettings)));
            Check("quiet_trade_saved_independently", quietError == "" && persistedQuiet.QuietTradeEnabled
                && !persistedQuiet.NpcTradeEnabled(false) && !persistedQuiet.NpcTradeEnabled(true)
                && persistedQuiet.QuietTradeRate(true) == .08 && persistedQuiet.QuietTradeRate(false) == .10
                && persistedQuiet.QuietTradeWindowDays == 10 && persistedQuiet.QuietTradeGapDays == 5
                && !persistedQuiet.QuietTradeWartimeEnabled && persistedQuiet.QuietTravelRankRate == .2
                && persistedQuiet.QuietFreightRebateRate == .025
                && ValidateWarEconomyPatch(quietSettings, TestDict(EconomyOptions.QuietTradePrefix + "LongHaulFullDays", 1)) != ""
                && ValidateWarEconomyPatch(quietSettings, TestDict(EconomyOptions.QuietTradePrefix + "GapDays", 11)) != ""
                && ValidateWarEconomyPatch(quietSettings, TestDict(EconomyOptions.QuietTradePrefix + "BuyPercent", 21)) != "");
            var trade = ReadWarEconomyOptions(restored);
            Check("npc_trade_defaults", !trade.NpcTradeEnabled(false) && !trade.NpcTradeEnabled(true)
                && trade.NpcTradePrice(false) == 15000 && trade.NpcTradePrice(true) == 30000
                && trade.NpcTradeCashPercent == 50 && trade.NpcTradeDailyBasisPoints == 400
                && trade.NpcTradeLimit(false) == 1 && trade.NpcTradeLimit(true) == 1);
            var tradePatch = TestDict("expectedSettingsRevision", "current", "economyNpcTradeConvoysEnabled", true,
                "economyNpcTradeConvoyPrice", 35000, "economyNpcTradeConvoyLimit", 2,
                "economyNpcTradeCashPercent", 45, "economyNpcTradeDailyChance", 6.5);
            string tradeError = ValidateWarEconomyPatch(restored, tradePatch, requireRevision: true);
            var tradeSettings = new Dictionary<string, object>(restored, StringComparer.Ordinal);
            LlmProviderService.MergeProviderSettings(tradeSettings, tradePatch);
            var appliedTrade = ReadWarEconomyOptions(Json.Deserialize<Dictionary<string, object>>(Json.Serialize(tradeSettings)));
            Check("npc_trade_revision_and_roundtrip", tradeError == "" && appliedTrade.NpcTradeEnabled(true)
                && !appliedTrade.NpcTradeEnabled(false) && appliedTrade.NpcTradePrice(true) == 35000
                && appliedTrade.NpcTradeLimit(true) == 2 && appliedTrade.NpcTradeCashPercent == 45
                && appliedTrade.NpcTradeDailyBasisPoints == 650);
            Check("npc_trade_rejects_invalid_values", ValidateWarEconomyPatch(restored, TestDict("economyNpcTradeConvoyLimit", 9)) != ""
                && ValidateWarEconomyPatch(restored, TestDict("economyNpcTradeCashPercent", 0)) != ""
                && ValidateWarEconomyPatch(restored, TestDict("economyNpcTradeDailyChance", 4.05)) != "");
            var siegePatch = TestDict("expectedSettingsRevision", "current",
                EconomyOptions.SiegeGoldMultiplierKey, 0, EconomyOptions.SiegeFoodMultiplierKey, .75);
            var siegeSettings = new Dictionary<string, object>(restored, StringComparer.Ordinal);
            string siegeError = ValidateWarEconomyPatch(siegeSettings, siegePatch, requireRevision: true);
            LlmProviderService.MergeProviderSettings(siegeSettings, siegePatch);
            var adjustedSiege = ReadWarEconomyOptions(Json.Deserialize<Dictionary<string, object>>(Json.Serialize(siegeSettings)));
            Check("siege_independent_save_and_reload", siegeError == "" && adjustedSiege.SiegeGoldMultiplier == 0
                && adjustedSiege.SiegeFoodMultiplier == .75 && adjustedSiege.Number("economyTroopWageTier5") == 40);
            Check("siege_rejects_out_of_bounds_or_non_numeric_values",
                ValidateWarEconomyPatch(restored, TestDict(EconomyOptions.SiegeGoldMultiplierKey, 10.1)) != ""
                && ValidateWarEconomyPatch(restored, TestDict(EconomyOptions.SiegeFoodMultiplierKey, -.05)) != ""
                && ValidateWarEconomyPatch(restored, TestDict(EconomyOptions.SiegeFoodMultiplierKey, .74)) != ""
                && ValidateWarEconomyPatch(restored, TestDict(EconomyOptions.SiegeFoodMultiplierKey, "1")) != "");
            var logisticsPatch = TestDict("expectedSettingsRevision", "current",
                "economyArmyGoldPerSoldierDay", 0, "economyArmyFoodExtraPercent", 25,
                "economyWorkshopPurchaseMultiplier", 1.75, "economyRaidFrontierDispatchIntervalDays", 9);
            var adjustedLogistics = new Dictionary<string, object>(restored, StringComparer.Ordinal);
            string logisticsError = ValidateWarEconomyPatch(adjustedLogistics, logisticsPatch, requireRevision: true);
            LlmProviderService.MergeProviderSettings(adjustedLogistics, logisticsPatch);
            var reloaded = ReadWarEconomyOptions(Json.Deserialize<Dictionary<string, object>>(Json.Serialize(adjustedLogistics)));
            Check("campaign_logistics_independent_save_and_reload", logisticsError == ""
                && reloaded.Number("economyArmyGoldPerSoldierDay") == 0
                && reloaded.Number("economyArmyFoodExtraPercent") == 25
                && reloaded.Number("economyWorkshopPurchaseMultiplier") == 1.75
                && reloaded.Number("economyRaidFrontierDispatchIntervalDays") == 9
                && reloaded.SiegeFoodMultiplier == EconomyOptions.Defaults.SiegeFoodMultiplier);
            var manningPatch = TestDict("expectedSettingsRevision", "current",
                EconomyOptions.PeaceFieldTargetKey, 55, "economyPeaceGarrisonTargetPercent", 80);
            var manningSettings = new Dictionary<string, object>(adjustedLogistics, StringComparer.Ordinal);
            string manningError = ValidateWarEconomyPatch(manningSettings, manningPatch, requireRevision: true);
            LlmProviderService.MergeProviderSettings(manningSettings, manningPatch);
            var reloadedManning = ReadWarEconomyOptions(Json.Deserialize<Dictionary<string, object>>(Json.Serialize(manningSettings)));
            Check("manning_independent_save_and_reload", manningError == ""
                && reloadedManning.PeaceFieldTargetPercent == 55
                && !reloadedManning.Values().Keys.Any(EconomyOptions.IsRetiredGarrisonOption)
                && reloadedManning.Number("economyArmyGoldPerSoldierDay") == 0);
            Check("manning_rejects_invalid_targets",
                ValidateWarEconomyPatch(restored, TestDict(EconomyOptions.PeaceFieldTargetKey, 9)) != ""
                && ValidateWarEconomyPatch(restored, TestDict(EconomyOptions.PeaceFieldTargetKey, 101)) != ""
                && ValidateWarEconomyPatch(restored, TestDict(EconomyOptions.PeaceFieldTargetKey, 70.5)) != "");
            Check("production_registered", ReignXpOptionsHtml().Contains("id='warEconomyOptions'")
                && ReignXpOptionsScript().Contains("warEconomySettingsForSave")
                && ReignXpOptionsForClient(restored).ContainsKey("warEconomy"));
            CampaignFileService.WriteJsonObject(Path.Combine(VerificationService.VerificationDir, "war-economy-options-fixture.json"), TestDict(
                "schema", "reign-war-economy-options-browser-fixture-v1", "markup", WarEconomyOptionsHtml(), "script", WarEconomyOptionsScript(),
                "defaults", EconomyOptions.DefaultValues(), "switches", EconomyOptions.Switches.Keys.ToArray(),
                "numbers", EconomyOptions.Numbers.Keys.ToArray(), "gameplayOptions", WarEconomyOptionsForClient(DefaultSettings())));
            CampaignFileService.WriteJsonObject(Path.Combine(VerificationService.VerificationDir, "war-economy-full-options-fixture.json"), TestDict(
                "markup", ReignXpOptionsHtml(), "script", ReignXpOptionsScript(),
                "diagnosticsMarkup", NpcLivesDiagnosticsHtml(), "diagnosticsScript", CharactersService.NpcStoryEditorScript(),
                "definitions", ReignBeta.Shared.Characters.NpcStoryCatalog.All));
            return rows;
        }
    }
}
