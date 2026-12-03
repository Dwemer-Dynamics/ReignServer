using System;
using System.Collections.Generic;

namespace Reign.Core.Contracts.Relationships
{
    public static class ReignMarketOpinion
    {
        public static double TownOpinion(IEnumerable<int> notableOpinions, int? ownerOpinion)
        {
            int count = 0, total = 0;
            foreach (int opinion in notableOpinions) { total += opinion; count++; }
            if (count == 0) return ownerOpinion ?? 0;
            double notables = (double)total / count;
            return ownerOpinion.HasValue ? (notables + ownerOpinion.Value) * 0.5 : notables;
        }

        public static int Quote(int nativePrice, double opinion, bool selling, int adjustedBuyPrice = int.MaxValue)
        {
            if (nativePrice <= 0 || opinion == 0) return nativePrice;
            opinion = Math.Max(-100, Math.Min(100, opinion));
            double multiplier;
            if (opinion < 0)
            {
                double cost = 1 - 0.03 * opinion;
                multiplier = selling ? 1 / cost : cost;
            }
            else multiplier = 1 + (selling ? 0.002 : -0.002) * opinion;
            int quote = (int)Math.Min(int.MaxValue, Math.Max(1, Math.Round(nativePrice * multiplier, MidpointRounding.AwayFromZero)));
            return selling && opinion > 0 ? Math.Min(quote, Math.Max(0, adjustedBuyPrice)) : quote;
        }
    }
}
