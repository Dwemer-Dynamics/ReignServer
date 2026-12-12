using System;
using System.Collections.Generic;
using System.Linq;

namespace Reign.Core.Contracts.Dialogue
{
    public static class PartyChatAudience
    {
        public const int MaximumNpcSpeakers = 10;
        public const int MaximumSpeakers = MaximumNpcSpeakers + 1;

        public static IEnumerable<string> SelectNpcIds(IEnumerable<string> candidates, string? playerId) =>
            candidates.Where(id => !string.IsNullOrWhiteSpace(id)
                    && !id.Equals(playerId, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaximumNpcSpeakers);
    }
}
