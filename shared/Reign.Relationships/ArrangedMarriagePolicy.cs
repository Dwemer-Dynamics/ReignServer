using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Reign.Relationships
{
    /// <summary>Provider-free policy shared by the director, simulation and native adapter.</summary>
    public static class ArrangedMarriagePolicy
    {
        public const int Version = 1;
        public const int DenarsPerTier = 20000;
        public const int SuccessRelation = 20;
        public const int RefusalRelation = -10;
        public const int PlayerRefusalRelation = -5;
        public const double PlayerReplyDays = 30d;
        public const double PlayerOfferPairCooldownDays = 28d;

        public static double PlayerOfferWeeklyCeiling(double renown)
        {
            if (renown <= 350d) return 0.20d + 0.15d * Math.Max(0d, renown) / 350d;
            if (renown <= 900d) return 0.35d + 0.15d * (renown - 350d) / 550d;
            if (renown <= 2350d) return 0.50d + 0.15d * (renown - 900d) / 1450d;
            return 0.65d + 0.10d * Math.Min(3800d, renown - 2350d) / 3800d;
        }

        public static double PlayerOfferRenownRatio(double playerRenown, double senderRenown)
            => Math.Max(150d, senderRenown) / Math.Max(150d, playerRenown);

        public static int PlayerOfferSenderBand(double ratio)
        {
            if (ratio < 0.5d) return 0;
            if (ratio <= 1.5d) return 1;
            return ratio < 8d ? 2 : 3;
        }

        public static double PlayerOfferSenderWeight(double ratio)
        {
            if (ratio < 0.5d) return 0.6d;
            if (ratio <= 1.5d) return 1d;
            if (ratio >= 8d) return 0.1d;
            if (ratio <= 3d) return 1d - (2d / 3d) * Math.Log(ratio / 1.5d) / Math.Log(2d);
            return 1d / 3d - (1d / 3d - 0.1d) * Math.Log(ratio / 3d) / Math.Log(8d / 3d);
        }
        public const double WeddingNoticeDays = 7d;
        public const double WeddingWindowDays = 1d;

        public static bool PlayerOfferIsOutstanding(string state, double delivered, double now) =>
            state == "courier" || state == "reply_courier" || state == "open" && PlayerReplyWindow(delivered, now);

        public static bool PlayerOfferIsCooling(string state, double response, double expires, double now)
        {
            double closed = state == "refused" ? response
                : state == "expired" || state == "open" && now >= expires ? expires
                : double.PositiveInfinity;
            return now >= closed && now - closed < PlayerOfferPairCooldownDays;
        }

        public static bool PlayerReplyWindow(double delivered, double reply) =>
            reply >= delivered && reply < delivered + PlayerReplyDays;

        public static int PlayerQuote(int playerTier, int leaderTier, long appraisalAdjustment)
        {
            int gap = checked(leaderTier - playerTier);
            int net = checked(gap * DenarsPerTier + (int)Math.Max(-DenarsPerTier, Math.Min(DenarsPerTier, appraisalAdjustment)));
            return gap > 0 ? Math.Max(1, net) : gap < 0 ? Math.Min(-1, net) : net;
        }

        public static bool CanConcludeUnattended(double now, double ends, bool playerSpouse, bool appealPending)
            => now >= ends && !playerSpouse && !appealPending;
        public static bool CanAcknowledgeWeddingReceipt(bool sentTerminal, int sentState, string sentSchedule,
            bool currentTerminal, int currentState, string currentSchedule) => sentTerminal && currentTerminal
                && sentState == currentState && !string.IsNullOrEmpty(sentSchedule)
                && string.Equals(sentSchedule, currentSchedule, StringComparison.Ordinal);

        public static bool TryReceiptFee(IEnumerable<string> quantities, out int fee)
        {
            fee = 0;
            foreach (string quantity in quantities ?? Array.Empty<string>())
            {
                if (!int.TryParse(quantity, NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount)
                    || amount < 0 || amount > int.MaxValue - fee) { fee = 0; return false; }
                fee += amount;
            }
            return true;
        }
        public const double RoyalAnnualChance = .05d;
        public static long Period(double day) => (long)Math.Floor(day / 7d);
        public static bool CanAcknowledge(long expected,long observed,bool ok,bool skipped)
            => ok && !skipped && expected==observed;
        public static int Fee(int a, int b) => checked(Math.Abs(a - b) * DenarsPerTier);
        public static double Rank(double a, double b, int tierA, int tierB, int fiefsA, int fiefsB)
            => Math.Min(a, b) + (Math.Abs(tierA - tierB) <= 1 && (fiefsA > 0) == (fiefsB > 0) ? 20d : 0d);
        // Save branches and repeated proposers deliberately do not enter this seed.
        public static double RoyalRoll(string campaign, string hero, int year)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(campaign + "|" + hero + "|" + year + "|royal-landless-v1"));
                ulong value = 0;
                for (int i = 0; i < 8; i++) value = (value << 8) | bytes[i];
                return value / ((double)ulong.MaxValue + 1d);
            }
        }
        public static bool RoyalAllowed(string campaign, string hero, bool royal, int otherFiefs, int year)
            => !royal || otherFiefs > 0 || RoyalRoll(campaign, hero, year) < RoyalAnnualChance;
    }

    public sealed class MarriagePaymentJournal
    {
        public string Id { get; set; } = "";
        public string State { get; set; } = "quoted";
        public int Fee { get; set; }
        public int PayerBefore { get; set; }
        public int PayeeBefore { get; set; }
        public string Error { get; set; } = "";
    }

    public static class MarriagePaymentTransaction
    {
        // All delegates execute synchronously on the game thread. A native save cannot
        // interleave the transfer, marriage or observation. Unknown partial state is fenced.
        public static bool Execute(MarriagePaymentJournal journal, Func<bool> married,
            Func<bool> eligible, Func<int> payerGold, Func<int> payeeGold,
            Action<int> transfer, Action marry, Action saveJournal)
        {
            if (journal.State == "completed") return married();
            if (journal.State != "quoted") throw new InvalidOperationException("Marriage transaction requires recovery: " + journal.Id);
            if (married()) throw new InvalidOperationException("Unjournaled marriage cannot be charged retroactively.");
            if (!eligible() || payerGold() < journal.Fee) return false;
            journal.PayerBefore = payerGold(); journal.PayeeBefore = payeeGold();
            journal.State = "applying"; saveJournal();
            bool transferred = false;
            try
            {
                transfer(journal.Fee); transferred = true;
                if (payerGold() != journal.PayerBefore - journal.Fee || payeeGold() != journal.PayeeBefore + journal.Fee)
                    throw new InvalidOperationException("Marriage payment did not conserve native wallets.");
                marry();
                if (!married()) throw new InvalidOperationException("Native marriage did not establish reciprocal spouses.");
                journal.State = "completed"; saveJournal(); return true;
            }
            catch (Exception ex)
            {
                journal.Error = ex.Message;
                // Never undo or repeat an established union. A thrown native callback
                // may have established spouses but left other clan effects incomplete.
                journal.State = "recovery"; saveJournal();
                if (!married() && transferred && payerGold() == journal.PayerBefore - journal.Fee
                    && payeeGold() == journal.PayeeBefore + journal.Fee)
                {
                    transfer(-journal.Fee);
                    if (payerGold() == journal.PayerBefore && payeeGold() == journal.PayeeBefore)
                        journal.State = "refunded";
                    saveJournal();
                }
                throw;
            }
        }
    }

    // Linked into the game client. Only the server composes the personal appeal.
    public static class MarriageInvitationText
    {
        public static string Candidate(string name, bool self, bool child, bool? female, bool sender)
        {
            if (self) return sender ? "me" : "you";
            if (!child || !female.HasValue) return name;
            return (sender ? "my " : "your ") + (female.Value ? "daughter " : "son ") + name;
        }

        public const string Fallback = "I hope our houses might come to look on one another as kin. I would welcome your thoughts on the match.";

        public static string Render(string sender, string recipient, string prospect, string match,
            bool senderMarries, bool recipientMarries)
        {
            string proposal = recipientMarries
                ? "I ask you to consider marrying " + prospect + "."
                : senderMarries ? "I seek " + match + "’s hand in marriage."
                : "I write to propose a marriage between " + prospect + " and " + match + ".";
            const string appeal = Fallback;
            var days = ArrangedMarriagePolicy.PlayerReplyDays;
            string duration = days == 30 ? "thirty" : days.ToString(CultureInfo.InvariantCulture);
            return recipient + ",\n\n" + proposal + "\n\n" + appeal + "\n\nYou have " + duration +
                " days from the day this letter reaches you to answer.\n\n" + sender;
        }
    }
}
