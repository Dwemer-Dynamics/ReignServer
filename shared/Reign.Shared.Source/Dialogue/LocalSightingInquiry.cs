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
        private const int MaxSpeech = 2048;

        private static readonly Regex NonSpeech = new Regex(
            "\\*[^*\\r\\n]*\\*|\\[[^\\]\\r\\n]*\\]|\\([^()\\r\\n]*\\)|\"[^\"\\r\\n]*\"|“[^”\\r\\n]*”|«[^»\\r\\n]*»",
            RegexOptions.CultureInvariant);
        private static readonly Regex Search = new Regex(
            @"\b(?:where (?:s|is|are|was|were|can i (?:find|locate)|did .+ (?:go|head|pass|ride|move|end up)|.+ (?:went|is now|was seen|is staying))|whereabouts(?: of)?|last (?:seen|spotted|heard of|reported)|(?:have|has|had) (?:you|anyone|anybody) (?:ever |recently )?(?:seen|spotted|heard of)|(?:looking|searching) for|(?:trying|need|want|hope) to (?:find|locate)|help me find|how (?:can|do|might) i find|which (?:town|castle|settlement)|(?:did|has) .+ (?:pass(?:ed)? through|been captured)|(?:is|was) .+ (?:(?:still )?(?:at|in|near|with)|being held|held (?:at|in|by)|under guard|a prisoner|captive))\b|^(?:seen|spotted)\s|\b(?:где (?:сейчас |теперь )?|не видели (?:ли )?|видел[аи]? ли|ищу |в плену ли)\b",
            RegexOptions.CultureInvariant);
        private static readonly Regex Excluded = new Regex(
            @"\b(?:born|grow up|grew up|used to live|(?:say|tell) .+ (?:before|yesterday)|(?:his|her|their) (?:horse|sword|home))\b|\b(?:куда|где) .+ (?:родил(?:ся|ась)|вырос(?:ла)?)\b",
            RegexOptions.CultureInvariant);
        private static readonly Regex Follow = new Regex(
            @"^(?:(?:any (?:word|news) )?(?:where (?:exactly|was that|did (?:he|she|they) go|(?:he|she|they) (?:went|is|are))|(?:was|is) (?:he|she|they) (?:held|captive|still .+)|who told you|are you sure|how long ago(?: was that)?|when was that|any (?:more recent|newer) (?:news|word))|где именно|кто (?:вам|тебе) сказал|вы уверены|он в плену|она в плену)$",
            RegexOptions.CultureInvariant);

        private static string Audible(string speech) => string.IsNullOrEmpty(speech) || speech.Length > MaxSpeech
            ? "" : NonSpeech.Replace(speech, " ").Trim();

        internal static string Normalize(string text)
        {
            try
            {
                return Regex.Replace((text ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant(),
                    @"[^\p{L}\p{M}\p{Nd}]+", " ").Trim();
            }
            catch (ArgumentException) { return ""; }
        }

        internal static string SubjectWords(string speech)
        {
            string words = Normalize(Audible(speech));
            var cue = Search.Match(words);
            return cue.Success && !Regex.IsMatch(cue.Value, @"^(?:did|has|is|was) ")
                ? words.Substring(cue.Index) : words;
        }

        internal static bool IsSearch(string speech)
        {
            string audible = Audible(speech);
            if (audible.Length == 0) return false;
            // Strip a vocative before applying the subject and intent rules.
            string words = SubjectWords(audible);
            if (IsFollowUp(audible)) return HasSearchReference(audible);
            if (!Search.IsMatch(words) || Excluded.IsMatch(words)
                || Regex.IsMatch(words, @"\bwhere (?:is|are|was|were) (?:we|you|the (?:nearest |closest )?(?:army|market|tavern|gate|road|castle|town|village|settlement|inn|camp|party))\b"))
                return false;
            if (Regex.IsMatch(audible, @"\b(?!where['’]s|what['’]s|who['’]s)[\p{L}\p{M}]+['’]s\s+(?!whereabouts\b)", RegexOptions.IgnoreCase))
                return false;
            if (audible.Contains("?")) return true;
            return !Regex.IsMatch(words, @"^(?:i|we|he|she|they) (?:saw|seen|spotted|heard|know|knew|remember)\b");
        }

        internal static bool IsFollowUp(string speech) => Follow.IsMatch(Normalize(Audible(speech)));

        private static bool HasSearchReference(string speech) =>
            Regex.IsMatch(Normalize(speech), @"^(?:any (?:word|news) )?(?:where|(?:is|was) (?:he|she|they))\b|^(?:где|он в плену|она в плену)\b");

        internal static string PickerQuestion(string fullName, bool russian = false) =>
            russian ? "Вы не видели " + fullName + "?" : "Have you seen " + fullName + " lately?";

        internal static bool IsPickerQuestion(string speech, string fullName)
        {
            if (!IsSafeLabel(fullName) || speech == null) return false;
            string text = speech.Trim();
            return text.Equals(PickerQuestion(fullName), StringComparison.Ordinal)
                || text.Equals(PickerQuestion(fullName, russian: true), StringComparison.Ordinal);
        }

        internal static bool Mentions(string speech, string name)
        {
            string subject = Normalize(name);
            return subject.Length > 0 && (" " + SubjectWords(speech) + " ").Contains(" " + subject + " ");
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
