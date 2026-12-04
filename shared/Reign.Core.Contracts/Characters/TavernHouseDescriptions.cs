using System;
using System.Text.RegularExpressions;

namespace ReignBeta.Shared.Characters
{
    public static class TavernHouseDescriptions
    {
        public const string Worker = "brothel worker";
        public const string Madam = "madam";
        public const string FormerWorker = "former brothel worker";

        private static readonly Regex HouseName = new Regex(@"\btavern house\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex LegacyJob = new Regex(@"\b(?:tavern[ -]?keeper|tavern (?:woman|man|worker))\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex HistoricalJob = new Regex(
            @"\b(?:formerly|previously|once|used to|grew up as|family of)(?:\s+[\w'-]+){0,4}\s+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string Role(bool active, bool madam)
            => !active ? FormerWorker : madam ? Madam : Worker;

        public static string Biography(string text, string name, string role)
        {
            text = (text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(name)) return text;
            foreach (string knownRole in new[] { Worker, Madam, FormerWorker })
            {
                string oldLead = Lead(name, knownRole);
                if (text.StartsWith(oldLead, StringComparison.Ordinal))
                {
                    text = text.Substring(oldLead.Length).TrimStart();
                    break;
                }
            }

            text = HouseName.Replace(text, "brothel");
            if (role != Madam)
                text = text.Replace(
                    "Now the madam, she manages the household accounts, negotiates arrangements, and respects every worker's right to refuse.",
                    "While she ran the brothel, she managed the household accounts, negotiated arrangements, and respected every worker's right to refuse.");

            string lead = Lead(name, role);
            return text.Length == 0 ? lead : lead + " " + text;
        }

        public static string GeneratedPublicText(string text, string role)
        {
            string publicText = HouseName.Replace(text ?? "", "brothel");
            return LegacyJob.Replace(publicText, match =>
            {
                int start = Math.Max(0, match.Index - 75);
                if (HistoricalJob.IsMatch(publicText.Substring(start, match.Index - start))) return match.Value;
                return char.IsUpper(match.Value[0]) ? char.ToUpperInvariant(role[0]) + role.Substring(1) : role;
            });
        }

        public static bool HasConflictingCurrentJob(string text, string role)
            => GeneratedPublicText(text, role) != HouseName.Replace(text ?? "", "brothel");

        public static string JoinPublicBiography(string biography, string previousBiography, string encyclopediaText, string role)
        {
            string extra = (encyclopediaText ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(previousBiography) && extra.StartsWith(previousBiography, StringComparison.Ordinal))
                extra = extra.Substring(previousBiography.Length).TrimStart();
            else if (extra.StartsWith(biography, StringComparison.Ordinal))
                extra = extra.Substring(biography.Length).TrimStart();

            extra = GeneratedPublicText(extra, role);
            return string.IsNullOrWhiteSpace(extra) ? biography : biography + "\n\n" + extra;
        }

        private static string Lead(string name, string role)
            => role == Madam ? name + " is the madam of the brothel." : name + " is a " + role + ".";
    }
}
