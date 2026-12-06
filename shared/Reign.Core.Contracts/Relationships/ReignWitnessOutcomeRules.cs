using System;

namespace Reign.Core.Contracts.Relationships
{
    public static class ReignWitnessOutcomeRules
    {
        public const string Schema = "reign-witness-outcome-v1";
        public const string NativeNewsSchema = "reign-native-witness-news-v1";
        public const string WorkshopPurchase = "witness_workshop_purchase";
        public const string CaravanFormation = "witness_caravan_formation";
        public const string CommercialNewsSchema = "reign-commercial-witness-news-v1";
        public const string LocalSecurityVictory = "witness_local_security_victory";
        public const string LocalSecurityKind = "local_security";
        public const string LocalSecuritySourcePrefix = "local_security|";
        public const int MinimumSoldierNewsFighters = 40;

        public static string BattleOddsBand(int own, int opposition) =>
            own <= 0 || opposition <= 0 ? "unknown"
            : 100L * Math.Max(own, opposition) <= 165L * Math.Min(own, opposition) ? "comparable"
            : own < opposition ? "stronger" : "weaker";

        public static int FieldBattleDelta(int own, int opposition, bool won)
        {
            string band = BattleOddsBand(own, opposition);
            if (band == "unknown" || (won && band == "weaker") || (!won && band == "stronger")) return 0;
            double odds = won ? (double)opposition / own : (double)own / opposition;
            double size = Math.Sqrt(((long)own + opposition) / 200d);
            int magnitude = Math.Max(1, (int)Math.Round(12 * size * (1 + .75 * Math.Log(odds, 2)),
                MidpointRounding.AwayFromZero));
            return won ? magnitude : -magnitude;
        }

        public const string FalseChargeTemplate = "grave-false-accusation";
        public const string SignedChargeEvidence = "signed_charge_and_admission";
        public const string SignedChargeOutcome = "witness_court_signed_false_charge";

        public static string SignedChargeExcerpt(string claimantName) =>
            "I knew my accusation against " + claimantName + " was false before I filed it.";

        public static string SignedChargeEntry(string accuserName, string claimantName) =>
            "The original sworn complaint against " + claimantName + " bears " + accuserName
            + "'s seal. A later dated admission under the same seal reads, \"" + SignedChargeExcerpt(claimantName) + "\"";

        public static string SignedChargeFinding(string accuserName, string claimantName) =>
            "The court ruled that " + accuserName + " knowingly filed a false charge against " + claimantName + ". "
            + SignedChargeEntry(accuserName,claimantName);

        public static string BreachedAgreement(string kind) => kind switch
        {
            "trade_agreement" or "trade" => "witness_trade_breach",
            "non_aggression_pact" or "defensive_pact" or "alliance" or "guarantee_independence" => "witness_grave_breach",
            _ => ""
        };

        // Only owners of completed gameplay outcomes emit these facts. Derived titles and
        // an unobserved escape have no entry. Several legacy titles share the same conduct.
        public static (string Conduct, int Delta) Classify(string archetype, string source)
        {
            switch (archetype)
            {
                case "witness_trade_breach" when source?.StartsWith("agreement|",StringComparison.Ordinal) == true: return ("treaty_breach",-18);
                case "witness_grave_breach" when source?.StartsWith("agreement|",StringComparison.Ordinal) == true: return ("treaty_breach",-36);
                case "witness_defense" when source?.StartsWith("obligation|",StringComparison.Ordinal) == true: return ("oath_kept",18);
                case "witness_repeated_visits" when source?.StartsWith("house_visit|",StringComparison.Ordinal) == true: return ("repeated_house_visit",-4);
                case "witness_obligation_visits" when source?.StartsWith("house_visit|",StringComparison.Ordinal) == true: return ("broken_personal_obligation",-18);
                case "witness_court_accusation" when source?.StartsWith("noble_judgment|",StringComparison.Ordinal) == true: return ("public_accusation",0);
                case SignedChargeOutcome when source?.StartsWith("noble_judgment|",StringComparison.Ordinal) == true: return ("false_accusation",-18);
                case "witness_court_murder" when source?.StartsWith("noble_judgment|",StringComparison.Ordinal) == true: return ("confirmed_murder",-60);
                case "witness_court_treason" when source?.StartsWith("noble_judgment|",StringComparison.Ordinal) == true: return ("treason",-60);
                case "witness_court_abuse" when source?.StartsWith("noble_judgment|",StringComparison.Ordinal) == true: return ("abuse_of_office",-36);
                case "witness_court_deception" when source?.StartsWith("noble_judgment|",StringComparison.Ordinal) == true: return ("false_accusation",-36);
                case "witness_court_reversal" when source?.StartsWith("noble_reversal|",StringComparison.Ordinal) == true: return ("court_correction",0);
                case "champion_of_the_pit": return ("arena_win", 4);
                case WorkshopPurchase when source?.StartsWith("workshop_purchase|", StringComparison.Ordinal) == true:
                    return ("workshop_purchase", 0);
                case CaravanFormation when source?.StartsWith("caravan_formation|", StringComparison.Ordinal) == true:
                    return ("caravan_formation", 0);
                case LocalSecurityVictory when source?.StartsWith(LocalSecuritySourcePrefix, StringComparison.Ordinal) == true:
                    return (LocalSecurityKind, 0);
                case "duelist": return ("duel_win", 4);
                case "fallen_challenger": return ("duel_loss", -4);
                case "strong_captain": case "tactician": return ("field_victory", 18);
                case "weak_captain": case "failed_tactician": return ("command_defeat", -18);
                case "coward" when source?.EndsWith("|retreat", StringComparison.Ordinal) == true: return ("retreat", -18);
                case "siege_commander": return ("siege_victory", 36);
                case "siege_breaker": return ("siege_relief", 36);
                case "inept_besieger": return ("siege_loss", -36);
                case "war_crowned": return ("war_victory", 36);
                case "defeated_crown": return ("war_loss", -36);
                case "realm_builder": case "provider_of_the_realm": case "unifier_of_the_realm": return ("government_success", 36);
                case "realm_in_decline": case "starving_crown": case "fractured_crown_rebellion": return ("government_failure", -36);
                case "keeper_of_order": case "guardian_of_the_commons": case "consolidator":
                case "fair_hand_of_the_crown": case "gatherer_of_banners": return ("government_success", 18);
                case "fractured_crown": case "lawless_crown": case "lord_of_empty_fields": case "overextended_crown":
                case "hoarder_of_titles": case "scatterer_of_banners": case "absent_lord": return ("government_failure", -18);
                default: return ("", 0);
            }
        }
    }
}
