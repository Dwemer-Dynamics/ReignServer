using System;
using System.Globalization;

namespace Reign.Core.Contracts.Actions
{
    public static class ReignRulerRecruitment
    {
        public const string Capability = "rulerRecruitmentInvitations";
        public const string Schema = "reign-ruler-recruitment-v1";
        public const string LetterSource = "reign_ruler_recruitment";
        public const string Mercenary = "hire_player_as_mercenary";
        public const string Vassal = "offer_player_vassalage";
        public const double AudienceDays = 15;
        public const double CourierLimitDays = 30;
        public const int MaximumSigningGrant = 5000;

        public static bool IsOpen(double now, double capturedDay, double? deliveredDay) =>
            now <= (deliveredDay.HasValue ? deliveredDay.Value + AudienceDays : capturedDay + CourierLimitDays);

        public static bool IsAction(string actionId) => actionId == Mercenary || actionId == Vassal;

        public static int MaximumRate(int nativeRate) => nativeRate <= 0 ? 0
            : (int)Math.Min(int.MaxValue, nativeRate + (long)nativeRate / 4);

        public static bool TryReadNumber(string text, int min, int max, out int number) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= min && number <= max;

        public static bool IsInvitationId(string text) =>
            Guid.TryParseExact(text, "N", out Guid value) && value != Guid.Empty;
    }
}
