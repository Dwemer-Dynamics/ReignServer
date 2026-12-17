using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Reign.Shared.Dialogue
{
    internal static class LocalSightingInquiry
    {
        internal const int Version = 1;
        internal static string Normalize(string text)
        {
            try
            {
                return Regex.Replace((text ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant(),
                    @"[^\p{L}\p{M}\p{Nd}]+", " ").Trim();
            }
            catch (ArgumentException) { return ""; }
        }

        // This only recognizes the wire representation of a picker selection.
        // The client verifies its ID against the native hero, and the server
        // verifies any disclosed fact against the same ID and display name.
        internal static bool HasPickerSelection(string subjectId, string speech)
        {
            if (!IsKey(subjectId) || speech == null || speech.Length > 128) return false;
            var match = PickerSentence.Match(speech);
            return match.Success && IsSafeLabel(match.Groups["name"].Value);
        }

        private static readonly Regex PickerSentence = new Regex(
            @"\A(?:Have you seen (?<name>.+) lately\?|Вы не видели (?<name>.+)\?)\z", RegexOptions.CultureInvariant);

        internal static string PickerQuestion(string fullName, bool russian = false) =>
            russian ? "Вы не видели " + fullName + "?" : "Have you seen " + fullName + " lately?";

        internal static bool IsPickerQuestion(string speech, string fullName)
        {
            if (!IsSafeLabel(fullName) || speech == null) return false;
            return speech.Equals(PickerQuestion(fullName), StringComparison.Ordinal)
                || speech.Equals(PickerQuestion(fullName, russian: true), StringComparison.Ordinal);
        }

        internal static bool IsSafeLabel(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 100
            && text.All(c => char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark
                || c == ' ' || c == '-' || c == '\'' || c == '’' || c == '‐' || c == '‑');

        internal static bool IsKey(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256
            && !value.Any(char.IsControl);

        internal static string Digest(string speech)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(speech ?? ""))).Replace("-", "").ToLowerInvariant();
        }

        internal static int Draw(string campaign, string witness, string subject, long sampleMinute)
        {
            if (!IsKey(campaign) || !IsKey(witness) || !IsKey(subject) || sampleMinute < 0) return -1;
            string day = (sampleMinute / NobleReports.Day).ToString(CultureInfo.InvariantCulture);
            using (var sha = SHA256.Create())
            {
                for (int counter = 0; ; counter++)
                {
                    using (var data = new MemoryStream())
                    using (var writer = new BinaryWriter(data, Encoding.UTF8))
                    {
                        // BinaryWriter prefixes each UTF-8 field with its byte count.
                        foreach (string field in new[] { "local-sighting-v1", campaign, witness, subject, day })
                            writer.Write(field);
                        writer.Write(counter);
                        foreach (byte value in sha.ComputeHash(data.ToArray()))
                            if (value != 255) return value % 3;
                    }
                }
            }
        }
    }
}
