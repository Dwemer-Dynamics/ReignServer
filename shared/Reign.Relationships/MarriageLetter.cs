using System;
using System.Collections.Generic;
using System.Linq;

namespace Reign.Relationships
{
    public static class MarriageLetter
    {
        // A vocabulary, not a sentence bank. Keep the subject in the realm of possibilities:
        // no named actors, past events, consent, obligations, payments, moves or deadlines.
        private const string Vocabulary =
            "a an the and or but for if when where while as than that so yet though even of to at from by with in " +
            "on beside between through across along under beyond beneath among against around into over without " +
            "it its be grass never little too then there here else finer whose which any no nor not ever perhaps " +
            "i me my you your we us our both each other another every all some more most less much many enough " +
            "this these such only still just rather better best well far near closer once together apart again " +
            "what how why could might would may hope wish imagine picture wonder whether consider think see find " +
            "hear look know grow become turn make keep hold meet sit stand walk ride travel speak listen learn " +
            "talk laugh smile break share gather welcome open knock cross reach rest build mend weave plant " +
            "ask weigh judge count measure choose carry tend light warm draw set watch understand trust thrive " +
            "flourish delight argue disagree weather face shine echo pass wear sound taste last feel " +
            "matter mean seem need fit serve fill pour bend bear run lead guide house houses hall halls hearth " +
            "hearths roof roofs table tables bench benches door doors gate gates threshold fire fires lamp candle " +
            "window wall walls courtyard garden shade tree roots branches oak wood bridge path track road roads " +
            "miles journey hill hills valley river water ford bank field fields feet smooth stone stones dust mud " +
            "rain wind snow frost thaw spring summer autumn winter winters harvest seed grain bread loaf salt " +
            "supper feast ale cup cups bowl meal place room chair seat warmth shelter guest guests stranger " +
            "strangers kin families family household households people folk generations match marriage bond ties " +
            "tie union life years future company counsel judgment sense wit humor laughter wisdom courage " +
            "patience kindness respect friendship pride joy peace silence noise voices voice words word question " +
            "answer story stories difference differences argument choice strength freedom purpose care hands hand " +
            "heart hearts mind minds eyes weight worth reason good fortune plain honest frank fair quiet loud " +
            "kind generous strong steady familiar long short hard cold bright dry full empty rich poor deep high " +
            "broad narrow small great simple common shared different own same close easy sweeter warmer wiser " +
            "lighter stronger old new young wide two few one neither either alike equally able free independent " +
            "sure ready traveler neighbor friend companion neighbors companions kinship journeys paths tracks " +
            "valleys passes distance crossroads footprints ruts trail stream riverbank banks ridge saddle reins " +
            "mile muddy worn winding distant ledger barns stores lamps harvests orchard orchards gardens " +
            "practical prudent careful order thrift balance understanding wise keen weighing thinking learning " +
            "listening laughing speaking sharing walking riding sitting arguing talking passing finding telling " +
            "meeting shaping keeping growing looking knowing easier gentler quieter richer longer shorter " +
            "livelier tell greet value prefer steer dream worthy beauty proof freely " +
            "plainly kindly easily often someday side truly gladly " +
            "do because also instead way ours yours further farther quietly calmly closely wisely slowly warmly " +
            "firmly honestly gently fully fairly carefully steadily openly readily sometimes always patiently " +
            "simply season seasons summers springs autumns air sky second thought chance counting judging " +
            "carrying building making opening tending trusting mine their theirs they them anyone someone " +
            "several single others fine use kinder brighter calmer greater larger smaller wider nearer simpler " +
            "steadier deeper strongest wisest kindest nearest simplest warmest grows finds feels makes matters " +
            "means stands seek seeking work working smiling";

        private static readonly HashSet<string> Words =
            new HashSet<string>(Vocabulary.Split(' '), StringComparer.OrdinalIgnoreCase);

        // An ordinal alone could sound like a reply deadline.
        private static readonly string[] SecondNouns =
            { "cup", "chair", "loaf", "seat", "bench", "bowl", "door", "table", "lamp", "hearth", "road", "path", "bridge" };
        private static readonly string[] Questions = { "What", "Why", "How", "Could", "Would", "Might" };
        private static readonly string[] Hopes = { "hope", "wish", "imagine", "wonder", "picture" };

        public static string Instructions =>
            "Write original prose for a marriage proposal from a clan leader to the leader of another house. " +
            "Return JSON with exactly one string field called appeal. The greeting, exact proposed couple, kinship, " +
            "deadline and signature already surround your paragraph. Write only the personal argument for the match. " +
            "Address the reader directly. Persuade through a fresh concrete image and a reason to consider this union. " +
            "Use the writer's voice, register and motives. Let the prospective spouses' strengths inspire imagery " +
            "without stating any facts about them. Respect who is marrying. No invented history, intimacy, consent, " +
            "terms, commitments, people, names, titles, factual claims or instructions. " +
            "Write one paragraph of 20 to 70 words and at most 480 characters. Aim for two short sentences " +
            "of 12 to 18 words each. Use 2 to 4 sentences with 4 to 36 words each. Express only first person hopes " +
            "or hypothetical questions. Each statement must start with I immediately followed by the verb " +
            "hope, wish, imagine, wonder or picture. " +
            "Start questions with What, How, Why, Could, Might or Would and use could, might or would. " +
            "Include at least one hope. Use only letters, spaces, " +
            "commas, periods and question marks. Use sentence case. Compose freely using ONLY these individual " +
            "words, including small connecting words: " + Vocabulary +
            "\nBefore returning the JSON, silently compare every word of the appeal to this list, including " +
            "articles and word endings. Rephrase anything outside it. Use one space between words and sentences. " +
            "Use second only before one of these nouns " + string.Join(", ", SecondNouns) + ". " +
            "End statements with a period and questions with a question mark. Return no explanation.";

        // Preserve accepted wording byte for byte. Reject the whole draft rather than trimming
        // a bad clause and accidentally changing its meaning.
        public static string Appeal(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 480 || text.Any(c =>
                !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c == ' ' || c == ',' || c == '.' || c == '?')))
                return "";
            // Ignore extra word spacing for validation only. The courier keeps the original paragraph.
            string paragraph = string.Join(" ", text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            int start = 0, sentences = 0, count = 0;
            bool personal = false;
            for (int i = 0; i < paragraph.Length; i++)
            {
                if (paragraph[i] != '.' && paragraph[i] != '?') continue;
                if (++sentences > 4 || i <= start || paragraph[start] < 'A' || paragraph[start] > 'Z') return "";
                string sentence = paragraph.Substring(start, i - start);
                string[] words = sentence.Split(' ');
                if (words.Length < 4 || words.Length > 36 || sentence.EndsWith(",", StringComparison.Ordinal)) return "";
                count += words.Length;
                for (int n = 0; n < words.Length; n++)
                {
                    string word = words[n];
                    if (word.EndsWith(",", StringComparison.Ordinal)) word = word.Substring(0, word.Length - 1);
                    if (word == "second" && (n + 1 >= words.Length || !SecondNouns.Contains(words[n + 1].TrimEnd(','))))
                        return "";
                    if (!Words.Contains(word) || (word != "I" && (n == 0 ? word.Substring(1) : word).Any(char.IsUpper)))
                        return "";
                }
                if (paragraph[i] == '?')
                {
                    if (!Questions.Contains(words[0])
                        || !words.Any(w => w == "could" || w == "would" || w == "might"
                            || w == "Could" || w == "Would" || w == "Might")) return "";
                }
                else
                {
                    if (words[0] != "I" || !Hopes.Contains(words[1]))
                        return "";
                    personal = true;
                }
                start = i + 1;
                if (start < paragraph.Length)
                {
                    if (paragraph[start] != ' ' || start + 1 == paragraph.Length) return "";
                    start++;
                }
            }
            return start == paragraph.Length && sentences >= 2 && personal && count >= 20 && count <= 70 ? text : "";
        }
    }
}
