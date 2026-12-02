using System;

namespace Reign.Core.Contracts.Actions
{
    public static class ReignNegotiatedRelease
    {
        public const string ActionId = "release_to_me";
        public const string OpeningKind = "negotiated_release";
        public const int GuestDays = 15;

        public static bool ValidParties(ActionAgreement agreement, ActionClause clause)
            => agreement?.Channel == AgreementChannel.InPerson && clause != null
                && !string.IsNullOrWhiteSpace(agreement.PlayerId) && !string.IsNullOrWhiteSpace(agreement.NpcId)
                && agreement.PlayerId != agreement.NpcId && clause.ActorId == agreement.NpcId
                && clause.RecipientId == agreement.PlayerId && clause.Timing == TermTiming.Immediate
                && clause.Installments == 1;

        public static bool SameCaptivity(string promisedHolder, string actualHolder, string promisedStart, string actualStart)
            => !string.IsNullOrEmpty(promisedHolder) && !string.IsNullOrEmpty(promisedStart)
                && string.Equals(promisedHolder, actualHolder, StringComparison.Ordinal)
                && string.Equals(promisedStart, actualStart, StringComparison.Ordinal);
    }
}
