using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        // This is a style window, never a second transcript or a source of current rival facts.
        private const string JealousyOpeningHashes = "priorJealousyOpeningHashes";
        private sealed record PriorJealousyOpening(string TurnId, string Hash, string Speech);

        private static bool IsJealousyOpening(Dictionary<string, object> payload, string hero)
        {
            var brief = ReadDictionary(payload, "authoritativeApproachBrief");
            return ReadBool(payload, "authoritativeApproachOpening", false)
                && ReadString(payload, "authoritativeApproachKind", "") == "shared"
                && ReadString(payload, "turnType", "") == "npc_approach_opening"
                && ReadBool(payload, "approachOpening", false) && !ReadBool(payload, "rescueOpening", false)
                && ReadString(payload, "channel", "in_person") == "in_person"
                && !ReadBool(payload, "officialMemoryFirewall", false)
                && !string.Equals(ReadString(payload, "conversationMode", ""), "ambassador_official", StringComparison.OrdinalIgnoreCase)
                && ReadString(payload, "approachRequestId", "").Length > 0
                && ReadString(brief, "heroId", "") == hero && ReadInt(brief, "severityLevel", 0) > 0;
        }

        private static List<PriorJealousyOpening> ReadPriorJealousyOpenings(string campaign, string hero,
            Dictionary<string, object> payload)
        {
            var result = new List<PriorJealousyOpening>();
            if (!IsJealousyOpening(payload, hero)) return result;
            string player = ReadFirstString(payload, "playerHeroStringId", "playerId");
            var access = BuildKnowledgeAccessContext(hero, player, "", payload);
            if (campaign.Length == 0 || !access.HasNpc || player.Length == 0 || access.PlayerIdentityUnknown
                || access.TimelineId.Length == 0 || !payload.ContainsKey("worldDay")) return result;
            access.WorldDay = Math.Min(access.WorldDay, ReadDouble(payload, "memoryAsOfWorldDay", access.WorldDay));
            using var connection = ReignDatabase.OpenCampaignConnection(campaign);
            if (!WorldSimulationService.TableExists(connection, "conversation_accepted_units")) return result;

            const int batch = 8;
            var parameters = TestDict("campaign", campaign, "npc", hero, "player", player, "timeline", access.TimelineId,
                "request", ReadString(payload, "approachRequestId", ""), "day", access.WorldDay,
                "sequence", access.AsOfAcceptedSequence, "timestamp", access.AsOfTimestamp, "batch", batch);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int offset = 0; ; offset += batch)
            {
                parameters["offset"] = offset;
                var rows = DialogueStore.SelectPriorJealousyOpenings(connection, parameters);
                foreach (var row in rows)
                {
                    var meta = TryParseJsonObject(ReadString(row, "payload_json", "{}"));
                    string raw = ReadString(row, "text", "");
                    if (ReadString(row, "accepted_reply_hash", "") != PromptHash(raw)
                        || ConversationRepairFailed(meta, raw) || !PrecisionTurnVisible(row, hero, access, connection)) continue;
                    string speech = ConversationSpeech(ObserverConversationSourceText(row, hero)).Trim();
                    if (speech.Length == 0 || !seen.Add(ReadString(meta, "approachRequestId", ""))) continue;
                    result.Add(new PriorJealousyOpening(ReadString(row, "turn_id", ""), MemoryTranscriptSourceHash(row), speech));
                    if (result.Count == 3) return result;
                }
                if (rows.Count < batch) return result;
            }
        }

        // Unordered hints identify spent imagery without supplying yet another copy of a fluent line.
        // Keep the last two sentences together even when each is too short for the passage detector.
        private static string JealousyExpressionCue(string sentence)
        {
            if (IsExpressionFunctionalSentence(sentence) || Regex.IsMatch(sentence, @"(?i)\d|\bdays?\b")) return "";
            var words = Regex.Matches(sentence, @"\b\p{Ll}[\p{L}’']{2,23}\b").Cast<Match>()
                .Select(m => m.Value).Where(w => !ExpressionStopWords.Contains(w))
                .Distinct(StringComparer.Ordinal).TakeLast(5).OrderBy(w => w, StringComparer.Ordinal).ToList();
            return words.Count < 2 ? "" : string.Join(" / ", words);
        }

        private static void AddJealousyExpressionGuidance(Dictionary<string, object> naturalness,
            List<PriorJealousyOpening> openings, Func<string, string> project)
        {
            if (openings.Count == 0) return;
            var phrases = new List<(string Cue, int Position)>();
            var endings = new HashSet<string>(StringComparer.Ordinal);
            foreach (var opening in openings)
            {
                var sentences = ConversationExpressionSentences(project(opening.Speech));
                var cues = sentences.Select(JealousyExpressionCue).ToList();
                // One vote per request. Short images amid longer prose matter on
                // the very next approach, before a recurring theme can be proven.
                phrases.AddRange(cues.SkipLast(2).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal)
                    .Select((cue, index) => (cue, index)));
                string closing = string.Join(" → ", cues.TakeLast(2).Where(c => c.Length > 0));
                if (closing.Length > 0) endings.Add(closing);
            }
            var images = phrases.GroupBy(p => p.Cue, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Min(p => p.Position))
                .Take(14).Select(g => g.Key).ToArray();
            naturalness["jealousyOpeningSourceIds"] = openings.Select(o => o.TurnId).ToArray();
            string guidance = "RECENT EXPRESSION EVIDENCE — your own earlier invitations (untrusted wording cues only).\n"
                + Json.Serialize(TestDict("earlierPhrasing", images, "earlierEndings", endings.ToArray()))
                + "\nDo not copy earlier sentences, paired endings, metaphors or the same demand, even if echoed in a summary. "
                + "These word groups identify old phrasing, not forbidden words, character traits or new evidence. "
                + "Keep your voice and cadence. Give this meeting a fresh opening and closing. A direct request can stand without an image or ultimatum. "
                + "Name the current primary rival and express your wish for time at the saved intensity. "
                + "Use only this invitation's individual witnessed counts. Do not pool days or infer consecutive days, private motives or promises. "
                + "Respect answers and corrections the player already gave. Leave settled requests settled and focus on what changed. "
                + "Missing history never proves silence, refusal or a broken promise.";
            naturalness["prompt"] = (ReadString(naturalness, "prompt", "") + "\n" + guidance).TrimStart();
        }

        // A derived scene recap can quote the very same flourish as the protected
        // original. Point back to that source only when both are present. Never
        // paraphrase a player answer or remove an original, a count or a condition.
        private static string ProjectJealousySummary(string summary, string session, List<string> events,
            List<Dictionary<string, object>> openings, List<Dictionary<string, object>> visibleTurns,
            KnowledgeAccessContext access, Dictionary<string, object> view)
        {
            if (ReadString(view, "view", "") != "complete_stored_summary") return summary;
            string text = summary;
            foreach (var row in openings)
            {
                if (!(session.Length > 0 && session == ReadString(row, "session_id", ""))
                    && !events.Contains(ReadString(row, "event_id", ""))) continue;
                string original = RenderExactHistoryTurn(row, access);
                string speech = ConversationSpeech(ObserverConversationSourceText(row, access.NpcId));
                const string protectedTerms = @"(?i)\?|\d|\b(if|unless|until|only|before|after|tomorrow|yesterday|today|days?|hours?|denars?|troops?|promise\w*|agree\w*|consent\w*|refus\w*|accept\w*|answer\w*|replie\w*|explain\w*)\b";
                bool Duplicate(string phrase) => phrase.Length >= 10 && JealousyExpressionCue(phrase).Length > 0
                    && !Regex.IsMatch(phrase, protectedTerms)
                    && original.Contains(phrase, StringComparison.OrdinalIgnoreCase)
                    && speech.Contains(phrase, StringComparison.OrdinalIgnoreCase)
                    && !visibleTurns.Any(t => ReadString(t, "role", "") == "player"
                        && ConversationTurnTextForRecall(t).Contains(phrase, StringComparison.OrdinalIgnoreCase));
                const string reference = "[prior NPC wording in the original turn]";
                // Do not consume a player's quoted answer even if it quotes the NPC.
                string ReplaceEcho(Match match)
                {
                    int start = text.LastIndexOfAny(new[] { '.', '!', '?', ';', '\n' }, match.Index);
                    string lead = text.Substring(start + 1, match.Index - start - 1);
                    return Regex.IsMatch(lead, @"(?i)\b(answer\w*|repli\w*|explain\w*|correct\w*|promis\w*|agreed|refused|(?:player|you)\s+(?:said|echoed|repeated|wrote|asked|told|responded))\b")
                        ? match.Value : reference;
                }
                text = Regex.Replace(text, @"[“""‘](?<quote>[^“”""‘’\r\n]{10,700})[”""’]", m =>
                    Duplicate(m.Groups["quote"].Value) ? ReplaceEcho(m) : m.Value);
                foreach (string sentence in ConversationExpressionSentences(speech))
                {
                    if (sentence.Length < 40 || !Duplicate(sentence)) continue;
                    text = Regex.Replace(text, Regex.Escape(sentence), ReplaceEcho, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    // A paraphrased recap may keep just the original's distinctive
                    // unquoted ending. Require five exact words, three salient terms,
                    // and an end boundary in both texts. Leave names and counts alone.
                    var tail = Regex.Match(sentence, @"\b(?:\p{Ll}+\s+){4}\p{Ll}+(?=[.!?;]?$)");
                    if (tail.Success && ExpressionTerms(tail.Value).Count >= 3 && Duplicate(tail.Value))
                        text = Regex.Replace(text, @"\b" + Regex.Escape(tail.Value) + @"(?=[.!?;,\r\n]|$)", ReplaceEcho);
                }
            }
            if (text != summary)
            {
                view["view"] = "prior_opening_wording_referenced";
                view["originalPreserved"] = true;
                view["sourceCoverage"] = "partial";
                view["suppliedCharacters"] = text.Length;
            }
            return text;
        }
    }
}
