using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Reign.Shared.Dialogue
{
    // One campaign instance. A delivery is a property of the entry and listener,
    // never of a request, random stream, timeline fork or save slot.
    internal sealed class NobleReports
    {
        internal const int Day = 1440, Lifetime = 7 * Day;
        private const int History = 3;
        internal sealed class Arrival
        {
            internal string Hero, Clan, Kingdom, Place;
            internal long Minute;
        }

        private readonly Dictionary<string, List<Arrival>> _entries = new Dictionary<string, List<Arrival>>();
        private readonly Dictionary<string, long> _changed = new Dictionary<string, long>();
        private static bool Id(string value) => !string.IsNullOrWhiteSpace(value)
            && value.Length <= 256 && !value.Any(char.IsControl);

        internal static long Minute(double day) => day >= 0 && day < 100000000 ? (long)Math.Floor(day * Day) : -1;

        internal void Record(string hero, string clan, string kingdom, string place, long minute)
        {
            if (minute < 0 || !Id(hero) || !Id(clan) || !Id(kingdom) || !Id(place)) return;
            if (!_entries.TryGetValue(hero, out var rows)) _entries.Add(hero, rows = new List<Arrival>());
            // Duplicate native callbacks are the same arrival, not another chance.
            if (rows.Any(row => row.Minute == minute)) return;
            rows.Add(new Arrival { Hero = hero, Clan = clan, Kingdom = kingdom, Place = place, Minute = minute });
            rows.Sort((a, b) => b.Minute.CompareTo(a.Minute));
            if (rows.Count > History) rows.RemoveAt(History);
        }

        internal void Forget(string hero)
        {
            if (Id(hero)) _entries.Remove(hero);
        }

        internal void ChangeAllegiance(string id, bool entireClan, long minute)
        {
            if (!Id(id) || minute < 0) return;
            if (!entireClan) Forget(id);
            _changed[(entireClan ? "c:" : "h:") + id] = minute;
        }

        private bool Changed(string hero, string clan, long minute) =>
            (_changed.TryGetValue("h:" + hero, out var h) && h >= minute)
            || (_changed.TryGetValue("c:" + clan, out var c) && c >= minute);

        internal static bool Timely(long now, long then, bool clan) =>
            then >= 0 && now >= then && now - then >= (clan ? Day / 4 : Day / 2) && now - then < Lifetime;

        internal static bool Heard(string campaign, string listener, Arrival entry, bool clan)
        {
            string key = string.Join("\t", "noble-arrival-v1", campaign, listener, entry.Hero,
                entry.Place, entry.Minute.ToString(CultureInfo.InvariantCulture));
            using (var hash = SHA256.Create())
            {
                byte[] bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(key));
                return (bytes[0] * 256 + bytes[1]) * 100 < (clan ? 85 : 55) * 65536;
            }
        }

        internal Arrival Recall(string campaign, string listener, string listenerClan, string listenerKingdom,
            string target, string clan, string kingdom, long now)
        {
            if (!Id(campaign) || !Id(listener) || listener == target || !Id(listenerClan) || !Id(listenerKingdom)
                || listenerKingdom != kingdom || !Id(target) || !_entries.TryGetValue(target, out var rows)) return null;
            bool kin = listenerClan == clan;
            return rows.FirstOrDefault(row => row.Clan == clan && row.Kingdom == kingdom
                && Timely(now, row.Minute, kin) && !Changed(listener, listenerClan, row.Minute)
                && !Changed(target, clan, row.Minute) && Heard(campaign, listener, row, kin));
        }

        // Native List<string> needs no save type registration. Only IDs and integer
        // campaign minutes survive. Missing/unknown rows grant no new knowledge.
        internal List<string> Save(long now)
        {
            bool Recent(long minute) => minute <= now && now - minute < Lifetime;
            var data = new List<string>();
            foreach (var key in _entries.Keys.ToArray())
            {
                var rows = _entries[key];
                rows.RemoveAll(row => !Recent(row.Minute) || Changed(row.Hero, row.Clan, row.Minute));
                if (rows.Count == 0) _entries.Remove(key);
                foreach (var row in rows)
                    data.Add(string.Join("\t", "visit", row.Minute.ToString(CultureInfo.InvariantCulture),
                        row.Hero, row.Clan, row.Kingdom, row.Place));
            }
            foreach (var key in _changed.Keys.ToArray())
                if (Recent(_changed[key])) data.Add("change\t" + _changed[key].ToString(CultureInfo.InvariantCulture) + "\t" + key);
                else _changed.Remove(key);
            return data;
        }

        internal void Load(List<string> data)
        {
            _entries.Clear();
            _changed.Clear();
            if (data == null) return;
            foreach (string row in data)
            {
                if (row == null || row.Length > 1100) continue;
                string[] f = row.Split('\t');
                if (f.Length < 3 || !long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minute)) continue;
                if (f[0] == "visit" && f.Length == 6) Record(f[2], f[3], f[4], f[5], minute);
                if (f[0] == "change" && f.Length == 3 && Id(f[2])) _changed[f[2]] = minute;
            }
        }
    }

    // Resolve against all names before checking who has a report. Otherwise a
    // report on one of two namesakes would silently disambiguate the question.
    internal sealed class NobleNames<T> where T : class
    {
        private readonly Dictionary<string, List<T>> _names = new Dictionary<string, List<T>>();
        internal void Add(T hero, string name)
        {
            string first = NobleInquiry.Normalize(name).Split(' ')[0];
            if (first.Length == 0) return;
            if (!_names.TryGetValue(first, out var matches)) _names.Add(first, matches = new List<T>());
            matches.Add(hero);
        }

        internal List<T> Resolve(string words, Func<T, string> name, Func<T, string> clan)
        {
            words = NobleInquiry.SubjectWords(words);
            var matches = new List<T>();
            foreach (var word in words.Split(' ').Distinct())
                if (_names.TryGetValue(word, out var possible))
                    foreach (T candidate in possible)
                        if (NobleInquiry.AsksAbout(words, name(candidate))) matches.Add(candidate);
            if (matches.Count < 2) return matches;
            var qualified = matches.Where(x => !string.IsNullOrWhiteSpace(clan(x)) &&
                (NobleInquiry.Mentions(words, name(x) + " of " + clan(x))
                || NobleInquiry.Mentions(words, name(x) + " of clan " + clan(x)))).ToList();
            return qualified.Count > 0 ? qualified : matches;
        }
    }

    internal static class NobleInquiry
    {
        internal static string Normalize(string text) =>
            Regex.Replace((text ?? "").ToLowerInvariant(), @"[^\p{L}\p{M}\p{Nd}]+", " ").Trim();

        // A greeting or whispered addressee before the question is not a second target.
        private static readonly Regex Lead = new Regex(
            @"\b(?:where|whereabouts of|which (?:town|castle|settlement)|(?:have|has|had) (?:you|anyone|anybody) (?:ever |recently |last )?(?:seen|spotted)|last (?:see|spot)|(?:looking|searching) for|(?:trying|need|want|hope) to (?:find|locate)|help me find|how (?:can|do|might) i find)\b");

        internal static bool Asked(string words) => Lead.IsMatch(words)
            || Regex.IsMatch(words, @"^(?:seen|spotted) |(?:^| )(?:whereabouts|last (?:seen|spotted|reported|heard of))\b");

        internal static string SubjectWords(string words)
        {
            var match = Lead.Match(words);
            return match.Success ? words.Substring(match.Index) : words;
        }

        internal static bool AsksAbout(string words, string name)
        {
            string subject = Normalize(name);
            string padded = " " + words + " ";
            int at = padded.IndexOf(" " + subject + " ", StringComparison.Ordinal);
            if (subject.Length == 0 || at < 0) return false;
            // "Where is Lena's sword?" and "Where was Lena born?" are not travel inquiries.
            string after = padded.Substring(at + subject.Length + 2);
            return !Regex.IsMatch(after, @"^(?:s (?!whereabouts\b)|born\b|grow up\b|learn\b|from\b)");
        }

        internal static bool FollowUp(string words) => Regex.IsMatch(words,
            @"^(?:and |but |so )?(?:when(?: was that| exactly| did (?:he|she|they) (?:arrive|leave|enter))?|how long ago(?: was that)?|how recent(?:ly)?|who told you|where(?: exactly| was that| (?:is|was) (?:he|she)| (?:are|were) they)?"
            + @"|(?:is|was) (?:he|she) (?:still )?(?:there|in .+|at .+)|(?:are|were) they (?:still )?there|(?:have you seen|what about|where can i find|when did you last see) (?:him|her|them)|where did (?:he|she|they) go|has (?:he|she) left|any (?:more recent|newer|later) (?:news|word)|are you sure)(?: now| then| exactly)?$");

        internal static bool Mentions(string words, string name)
        {
            string normalized = Normalize(name);
            return normalized.Length > 0 && (" " + words + " ").Contains(" " + normalized + " ");
        }

        internal static bool Alternative(string words) => Regex.IsMatch(words, @"^(?:(?:and |but )?(?:what about|how about|i mean|i meant)|and) ");
        internal static bool Clarifying(string words) => Regex.IsMatch(words, @"^(?:i mean |i meant )| of (?:clan )?\S+");
        internal static bool UnsafePull(string id) => id == "nearby_lord_parties" || id == "verify_world_history";
    }
}
