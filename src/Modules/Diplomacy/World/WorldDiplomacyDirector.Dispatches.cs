using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReignServer
{
    internal static partial class DiplomacyService
    {
        private const string DispatchVoicingPrompt =
            " Write each public reason as two or three vivid sentences that this ruler would willingly give to a herald. "
            + "Use the ruler's own first-person voice, shaped by their history, pride, fears, and duties. Let a bold ruler sound distinct from a cautious one. "
            + "Use only known, publicly observable circumstances, such as an open war or rebellion, to explain why these envoys have come now. "
            + "Speak for this ruler alone. For an acceptance, explain why you would consent; for a refusal, why you would hold out; for a counteroffer, why you want terms changed. "
            + "Leave all figures, payments, terms, and duration to the herald. Keep private councils and assessments private. "
            + "Describe intentions and motives. Do not invent meetings, other rulers' words, a signed treaty, a payment, or an executed action.";

        private static readonly Regex DispatchUnsafeSpeech = new Regex(
            @"[\p{N}_<>""“”«»]|\b(?:base\s*willingness|willingness|decision\s*factors|initiative\s*diagnostics|relationship\s*(?:score|modifier)|effective\s*attitude|political\s*pressure|(?:war\s*)?fatigue\s*(?:value|score)|leader\s*gold|treasury\s*(?:balance|value|figure)|gold\s*balance|pressure\s*(?:value|score)|mbti|virtue\s*scores?|diplomacy\s*director|roll(?:ed)?\s*(?:test|score|of|failed|passes?|the dice)|confidential|in confidence|private intelligence|the war is over|peace is now in force|json|campaign\s*id|correlation\s*id|(?:signed|ratified|sealed)\s+(?:the|our|a)\s+(?:treaty|accord|pact|agreement)|(?:treaty|accord|pact|agreement)\s+(?:is|was|has been)\s+(?:signed|ratified|sealed)|(?:paid|transferred|handed over)\s+(?:the|our)\s+(?:tribute|reparations|gold|settlements))\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static string DirectorDispatchStatement(string authored)
        {
            string speech = (authored ?? "").Trim().Trim('"', '\u201c', '\u201d').Trim();
            if (speech.Length == 0 || speech.Length > 900 || DispatchUnsafeSpeech.IsMatch(speech))
                return "";
            return Regex.Replace(speech, @"\s+", " ");
        }

        private static bool IsDirectorDispatch(Dictionary<string, object> item) =>
            ReadDictionary(item, "dispatchDraft") != null;

        private static bool IsPublicDirectorAnnouncement(Dictionary<string, object> item) =>
            ReadBool(item, "announcementReady", false)
            && (!IsDirectorDispatch(item) || ReadBool(item, "dispatchRendered", false))
            && !ReadBool(item, "debugMcmTest", false)
            && string.Equals(ReadString(item, "visibility", "public"), "public", StringComparison.OrdinalIgnoreCase);

        private static bool TryFinalizeDirectorDispatch(Dictionary<string, object> item)
        {
            Dictionary<string, object> draft = ReadDictionary(item, "dispatchDraft");
            if (draft == null || ReadBool(item, "dispatchRendered", false)
                || !ReadBool(item, "announcementReady", false))
                return false;

            string status = ReadString(item, "executionStatus", "");
            bool completed = status.Equals("completed", StringComparison.OrdinalIgnoreCase);
            bool stoppedByGovernment = status.Equals("rejected", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(ReadString(item, "governmentResolution", ""));
            if (!completed && !stoppedByGovernment && !status.Equals("not_required", StringComparison.OrdinalIgnoreCase))
                return false;

            string actor = ReadString(item, "actorName", "The opening ruler");
            string target = ReadString(item, "targetName", "The other ruler");
            string actorRealm = ReadString(item, "actorKingdomName", "");
            string targetRealm = ReadString(item, "targetKingdomName", "");
            string command = ReadString(item, "command", "");
            string originalCommand = ReadString(draft, "originalCommand", command);
            bool counter = ReadBool(draft, "hasCounteroffer", false);
            bool unilateral = DirectorUnilateralCommands.Contains(originalCommand);
            bool peace = IsDirectorPeaceCommand(originalCommand) || IsDirectorPeaceCommand(command);
            string opening = unilateral
                ? actor + (originalCommand == "declare_war" ? " made the case for war with " : " called for breaking the pact with ") + targetRealm + "."
                : actor + " of " + actorRealm + " opened talks with " + target + " of " + targetRealm
                    + " to seek " + DirectorDispatchSubject(originalCommand) + ".";

            var story = new List<string> { opening };
            AddDirectorDispatchSpeech(story, actor, "sent word", ReadString(draft, "openingStatement", ""));
            if (counter)
            {
                story.Add(target + " sent the envoys back with revised terms.");
                AddDirectorDispatchSpeech(story, target, "answered", ReadString(draft, "targetStatement", ""));
                if (!stoppedByGovernment)
                    AddDirectorDispatchSpeech(story, actor, "replied", ReadString(draft, "initiatorStatement", ""));
            }
            else if (!stoppedByGovernment)
                AddDirectorDispatchSpeech(story, target, "answered", ReadString(draft, "targetStatement", ""));

            if (completed)
                story.Add(command == "declare_war" ? "The declaration has gone into force."
                    : command == "break_treaty" ? "The pact has been broken."
                    : peace ? "The two realms have made peace." : "The two realms have concluded their agreement.");
            else if (stoppedByGovernment)
                story.Add("The terms did not receive the government approval they required. No agreement took effect.");
            else
            {
                string failure = ReadString(draft, "counterofferFailure", "");
                if (failure.Length > 0)
                    story.Add(failure);
                else
                    story.Add("The envoys departed without an accord.");
            }

            string originalTerms = ReadString(draft, "openingTerms", "");
            string finalTerms = ReadString(draft, "finalTerms", "");
            var terms = new List<string>();
            if (counter && originalTerms.Length > 0)
                terms.Add(actor + "'s opening offer called for " + originalTerms + ".");
            if (finalTerms.Length > 0)
            {
                string attribution = completed ? "The agreement calls for "
                    : counter ? target + "'s counter called for " : actor + "'s proposal called for ";
                terms.Add(attribution + finalTerms + ".");
            }
            item["title"] = completed
                ? (command == "declare_war" ? actorRealm + " declares war on " + targetRealm
                    : command == "break_treaty" ? actorRealm + " breaks with " + targetRealm
                    : peace ? actorRealm + " and " + targetRealm + " make peace"
                    : actorRealm + " and " + targetRealm + " reach an accord")
                : stoppedByGovernment ? "The courts withhold approval"
                    : (peace ? "Peace talks end without an accord" : "The envoys depart without an accord");
            item["outcome"] = completed ? unilateral ? "Now in force" : "Agreement concluded"
                : stoppedByGovernment ? "Government approval withheld" : "No agreement";
            item["summary"] = string.Join("\n\n", story);
            item["termsText"] = string.Join("\n", terms);
            item["dispatchRendered"] = true;
            return true;
        }

        private static string JoinDirectorDispatchReport(Dictionary<string, object> item)
        {
            string summary = ReadString(item, "summary", "");
            string terms = IsDirectorDispatch(item) ? ReadString(item, "termsText", "") : "";
            return terms.Length == 0 ? summary : summary + "\n\n" + terms;
        }

        private static void AddDirectorDispatchSpeech(List<string> story, string speaker, string action, string statement)
        {
            if (!string.IsNullOrWhiteSpace(statement))
                story.Add(speaker + " " + action + ", \u201c" + statement + "\u201d");
        }

        private static string DirectorDispatchSubject(string command) => command switch
        {
            "sign_trade_agreement" => "a trade accord",
            "caravan_protection_agreement" => "safe passage for caravans",
            "sign_alliance" => "an alliance",
            "sign_defensive_pact" => "a defensive pact",
            "sign_non_aggression_pact" => "a pledge of non-aggression",
            "exchange_prisoners" => "an exchange of captives",
            "ransom_package" => "the release of captives for ransom",
            "return_occupied_settlement" => "the return of occupied land",
            "recognize_conquest" => "recognition of a conquest",
            "pay_to_stay_neutral" => "a pledge of neutrality",
            "pay_to_join_war" => "military support",
            "war_indemnity" => "an indemnity",
            "guarantee_independence" => "a guarantee of independence",
            "demilitarized_border" => "a demilitarized border",
            "diplomatic_package" => "a settlement between the crowns",
            "supply_agreement" => "an agreement on supplies",
            "loan_or_subsidy" => "financial aid",
            _ => IsDirectorPeaceCommand(command) ? "peace" : "an accord"
        };

        private static string DirectorDispatchTerms(Dictionary<string, object> candidate,
            Dictionary<string, object> actor, Dictionary<string, object> target,
            Dictionary<string, object> world)
        {
            string command = ReadString(candidate, "command", "");
            if (command == "make_peace") return "peace without reparations or tribute";
            var terms = ReadDictionary(candidate, "terms");
            if (terms != null && terms.TryGetValue("isPublic", out object visibility) && visibility is false)
                return "";
            var clauses = new List<string>();
            string actorName = ReadString(actor, "name", "");
            string targetName = ReadString(target, "name", "");
            if (IsDirectionalPeaceCommand(command))
            {
                string payer = command == "offer_tribute_peace" ? actorName : targetName;
                string recipient = command == "offer_tribute_peace" ? targetName : actorName;
                int reparations = command == "offer_tribute_peace" ? 0 : ReadInt(terms, "reparationsGold", 0);
                int daily = ReadInt(terms, "dailyTribute", ReadInt(terms, "reparationsDailyTribute", 0));
                int duration = terms != null && terms.TryGetValue("durationDays", out object days)
                    && days is int exactDays ? exactDays : 0;
                if (payer.Length > 0 && recipient.Length > 0 && reparations > 0 && reparations <= 5000000)
                    clauses.Add(payer + " to pay " + recipient + " " + DirectorDispatchDenars(reparations) + " in reparations");
                if (payer.Length > 0 && recipient.Length > 0 && daily > 0 && daily <= 5000000 && duration > 0)
                    clauses.Add(payer + " to pay " + recipient + " " + DirectorDispatchDenars(daily)
                        + " each day for " + duration.ToString("N0", CultureInfo.InvariantCulture) + " days");
                if ((command == "demand_settlement_peace" || command == "demand_surrender_peace")
                    && targetName.Length > 0 && actorName.Length > 0)
                {
                    List<string> ids = ReadStringList(terms, "settlementIds");
                    ids.Add(FirstNonEmpty(ReadString(candidate, "targetSettlementId", ""),
                        ReadFirstString(terms, "targetSettlementId", "settlementId")));
                    var holdings = ReadDictionaryList(world, "settlements")
                        .Where(x => ids.Contains(ReadString(x, "settlementId", ""), StringComparer.OrdinalIgnoreCase))
                        .Select(x => ReadString(x, "name", ""))
                        .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                    if (holdings.Count > 0)
                        clauses.Add(targetName + " to yield " + string.Join(", ", holdings) + " to " + actorName);
                    else if (command == "demand_surrender_peace" && ReadBool(terms, "allTargetFortifications", false))
                        clauses.Add(targetName + " to yield its remaining fortifications to " + actorName);
                }
            }
            else if (command is "sign_trade_agreement" or "sign_non_aggression_pact"
                or "sign_alliance" or "sign_defensive_pact")
            {
                int days = ReadInt(terms, "durationDays", 0);
                if (days > 0)
                    clauses.Add(DirectorDispatchSubject(command) + " lasting "
                        + days.ToString("N0", CultureInfo.InvariantCulture) + " days");
            }
            else
            {
                string payment = DirectorDispatchOtherPayment(command, terms, actor, target);
                if (payment.Length > 0) clauses.Add(payment);
            }
            return string.Join(" and ", clauses);
        }

        private static string DirectorDispatchOtherPayment(string command, Dictionary<string, object> terms,
            Dictionary<string, object> actor, Dictionary<string, object> target)
        {
            if (command == "ransom_package")
            {
                int ransom = ReadInt(terms, "gold", 0);
                return ransom is > 0 and <= 5000000 ? "a ransom of " + DirectorDispatchDenars(ransom) : "";
            }

            string payer = ReadString(actor, "name", "");
            string recipient = ReadString(target, "name", "");
            int gold;
            switch (command)
            {
                case "war_indemnity":
                    (payer, recipient) = (recipient, payer);
                    gold = ReadInt(terms, "gold", ReadInt(terms, "indemnityGold", 0));
                    break;
                case "loan_or_subsidy":
                    gold = ReadInt(terms, "gold", ReadInt(terms, "loanGold", 0));
                    break;
                case "supply_agreement":
                case "pay_to_stay_neutral":
                case "pay_to_join_war":
                    gold = ReadInt(terms, "gold", 0);
                    break;
                case "diplomatic_package":
                    gold = ReadInt(terms, "gold", 0);
                    string from = ReadFirstString(terms, "goldFromHeroStringId", "fromHeroStringId");
                    string to = ReadFirstString(terms, "goldToHeroStringId", "toHeroStringId");
                    string actorId = ReadString(actor, "leaderHeroId", "");
                    string targetId = ReadString(target, "leaderHeroId", "");
                    if (from.Length == 0 || to.Length == 0) return "";
                    if (from == targetId && to == actorId)
                        (payer, recipient) = (recipient, payer);
                    else if (from != actorId || to != targetId)
                        return "";
                    break;
                default:
                    return "";
            }
            return gold is > 0 and <= 5000000 && payer.Length > 0 && recipient.Length > 0
                ? payer + " to pay " + recipient + " " + DirectorDispatchDenars(gold)
                : "";
        }

        private static string DirectorDispatchDenars(int gold) =>
            gold.ToString("N0", CultureInfo.InvariantCulture) + " denars";
    }
}
