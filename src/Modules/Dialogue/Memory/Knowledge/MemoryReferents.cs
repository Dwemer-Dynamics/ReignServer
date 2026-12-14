using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        // Only structured writers may defer the ambiguity notice to the sealed role message.
        // A visible gesture is never authority for a name, a historical fact or a native action.
        internal enum ReferentReview { None, Uncertain, PairGesture, GroupGesture }
        private const string ReferentCue = "If a reference matters and is unclear, avoid guessing who was meant.";
        private const string ReferentPattern = @"\b(?:who|he|she|they|them|his|her)\b";
        private const RegexOptions GestureOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        private static readonly Regex GesturePronoun = new(@"\b(?:who|whom|whose|he|him|himself|she|they|them|their|theirs|themselves|his|her|hers|herself)\b", GestureOptions);

        // Match entire present-tense physical clauses. A substring such as "look at
        // her" inside a recollection, quoted instruction or conditional is insufficient.
        private static readonly Regex DirectedGesture = new(
            @"^(?:i )?(?:(?:quietly|gently|slowly|softly|briefly|warmly|slightly) )?" +
            @"(?:(?:look|glance|gaze|stare|smile|grin|smirk|laugh|chuckle|frown|nod|wave|wink|point|turn|bow|sigh|shrug|gesture|shake my head|tilt my head|raise an eyebrow)" +
            @"(?: (?:back|over|around|up|down|across|directly|slightly|softly|quietly|warmly|slowly))* (?:at|to|towards?|with|into) (?:all of )?" +
            @"|(?:face|watch|hug|embrace|hold|kiss|touch|reach for|take|squeeze|brush|meet|pat|rest my hand on|put my hand on|lay my hand on|stand beside|sit beside|lean towards?) )" +
            @"(?<target>her|his|them)(?: (?:two |both )?(?<part>eyes?|hands?|arm|shoulder|face|cheek|forehead|hair|gaze|wrist))?" +
            @"(?: (?:briefly|gently|softly|warmly|quietly|slowly|close|closer|in silence|with a smile))?$", GestureOptions);

        private static readonly Regex QuietGesture = new(
            @"^(?:i )?(?:smile|grin|chuckle|laugh|nod|frown|sigh|pause|shrug|shake my head|tilt my head|raise an eyebrow|take a breath)" +
            @"(?: (?:briefly|slightly|quietly|softly|slowly|warmly|gently|a little))?$", GestureOptions);

        private static bool OnlyVisibleGestureReferences(string text, bool group, bool female)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 4096 || text.Contains("**")
                || text.IndexOfAny(new[] { '"', '“', '”', '‘' }) >= 0) return false;
            string[] spans = text.Split('*');
            if (spans.Length < 3 || spans.Length % 2 == 0 || spans.Length > 17) return false;
            bool matched = false;
            for (int i = 0; i < spans.Length; i++)
            {
                string span = spans[i].Trim();
                if (i % 2 == 0)
                {
                    // Speech may independently ask about chronology or terms. Never
                    // clear a spoken pronoun, even if narration contains a valid cue.
                    if (GesturePronoun.IsMatch(span) || span.EndsWith('\'') || span.StartsWith('\'')
                        || i == 0 && Regex.IsMatch(span, @"\b(?:yesterday|earlier|formerly|ago|said|told|imagine|remember|recall|quoted|once)\b", GestureOptions)
                        || Regex.IsMatch(span, @"\b(?:absent|missing|departed|gone|elsewhere|away|unseen|another|someone|somebody|anyone|stranger|not here)\b",
                            GestureOptions)) return false;
                    continue;
                }
                if (span.Length == 0 || span.Length > 384 || !HasObservableNarrationClause(span)
                    || IsStandaloneObserverInference(span) || span.IndexOfAny(new[] { '\'', '’', '?' }) >= 0)
                    return false;
                string body = Regex.Replace(span.TrimEnd('.', '!', ' '), @"\s+", " ");
                foreach (string clause in Regex.Split(body, @"\s*(?:[,;.]|\band then\b|\band\b|\bthen\b)\s*",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    if (QuietGesture.IsMatch(clause)) continue;
                    var match = DirectedGesture.Match(clause);
                    string target = group ? "them" : female ? "her" : "his";
                    if (!match.Success || !match.Groups["target"].Value.Equals(target, StringComparison.OrdinalIgnoreCase)
                        || group && match.Groups["part"].Success || !group && !female && !match.Groups["part"].Success)
                        return false;
                    matched = true;
                }
            }
            return matched;
        }

        private static bool UnavailableGestureParticipant(Dictionary<string, object> row, string observer) =>
            ReadBool(row, "hidden", false) || ReadBool(row, "absent", false)
            || !ReadBool(row, "present", true) || !ReadBool(row, "isPresent", true)
            || !ReadBool(row, "visible", true) || !ReadBool(row, "isVisible", true) || !ReadBool(row, "alive", true)
            || ReadBool(row, "dead", false) || ReadBool(row, "departed", false)
            || ReadFirstString(row, "roomPresence", "presence") is not ("" or "present")
            || ReadStringList(row, "hiddenFrom").Concat(ReadStringList(row, "hiddenFromHeroStringIds"))
                .Contains(observer, StringComparer.OrdinalIgnoreCase);

        private static ReferentReview ReviewSceneReference(Dictionary<string, object> payload, string observer, string player,
            string query, bool group, out HashSet<string> people)
        {
            people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (payload == null || string.IsNullOrWhiteSpace(observer) || string.IsNullOrWhiteSpace(player)
                || observer.Equals(player, StringComparison.OrdinalIgnoreCase)
                || ReadBool(payload, "officialMemoryFirewall", false) || IsPartyChatWait(payload)
                || ReadBool(payload, "privatePlayerInputForSpeaker", false) || payload.ContainsKey("publicPlayerText")
                || ReadBool(ReadDictionary(payload, "narrativeInputIntegrity"), "audienceScopedSpeech", false)
                || ReadFirstString(payload, "privateAudienceHeroStringId", "audienceHeroStringId", "approachRequestId").Length != 0
                || ReadString(payload, "playerText", "") != query)
                return ReferentReview.Uncertain;
            if (group ? !IsPartyChatPlayerExchange(payload)
                : ReadString(payload, "conversationMode", "") != "in_person"
                    || ReadString(payload, "mode", "") is not ("" or "in_person" or "dialogue"))
                return ReferentReview.Uncertain;

            // Profile lists, remembered names and settlement residents are not a room roster.
            // Require the two actors in the same current scene and reject contradictory views.
            var scene = ReadDictionary(payload, "conversationSceneState");
            var roster = ReadDictionaryList(scene, "participants");
            var live = ReadDictionaryList(payload, "sceneParticipants");
            if (roster.Count == 0) roster = live;
            bool female = false;
            foreach (var row in roster)
            {
                string id = CampaignFileService.CharacterIdFrom(row);
                if (id.Length == 0 || !people.Add(id) || UnavailableGestureParticipant(row, observer))
                    return ReferentReview.Uncertain;
                if (id.Equals(observer, StringComparison.OrdinalIgnoreCase) && !group)
                {
                    if (!row.TryGetValue("isFemale", out var sex) || sex is not bool knownFemale)
                        return ReferentReview.Uncertain;
                    female = knownFemale;
                }
            }
            if (!people.Contains(observer) || !people.Remove(player) || (group ? people.Count < 2 : people.Count != 1)
                || !OnlyVisibleGestureReferences(query, group, female))
                return ReferentReview.Uncertain;
            // Use an up-to-date local snapshot only to veto a conflict. A town roster
            // never adds a participant, and a missing row is not evidence of absence.
            foreach (var row in ReadDictionaryList(CurrentContinuityPresence(payload), "people"))
            {
                string id = CampaignFileService.CharacterIdFrom(row);
                if (people.Contains(id) || id.Equals(player, StringComparison.OrdinalIgnoreCase))
                {
                    if (ReadString(row, "roomPresence", "") == "absent" || !ReadBool(row, "alive", true))
                        return ReferentReview.Uncertain;
                }
                else if (ReadBool(row, "conversationWitness", false)) return ReferentReview.Uncertain;
            }
            foreach (var rows in new[] { live, ReadDictionaryList(payload, "attendees") })
            {
                if (rows.Count == 0) continue;
                if (rows.Any(r => UnavailableGestureParticipant(r, observer)
                        || !group && CampaignFileService.CharacterIdFrom(r).Equals(observer, StringComparison.OrdinalIgnoreCase)
                            && r.ContainsKey("isFemale") && ReadBool(r, "isFemale", !female) != female)
                    || !people.SetEquals(rows.Select(CampaignFileService.CharacterIdFrom)
                        .Where(id => !id.Equals(player, StringComparison.OrdinalIgnoreCase)))) return ReferentReview.Uncertain;
            }
            foreach (string field in new[] { "activeHeroIds", "activeHeroStringIds", "activeParticipantIds", "participantHeroIds", "participants", "addressedHeroStringIds" })
            {
                var ids = ReadStringList(payload, field);
                if (ids.Count > 0 && !people.SetEquals(ids.Where(id => !id.Equals(player, StringComparison.OrdinalIgnoreCase))))
                    return ReferentReview.Uncertain;
            }
            return group ? ReferentReview.GroupGesture : ReferentReview.PairGesture;
        }

        private static ReferentReview PlanWriterReferent(Dictionary<string, object> payload, string observer,
            string player, string text, string route)
        {
            if (!Regex.IsMatch(text ?? "", ReferentPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return ReferentReview.None;
            if (route is not ("dialogue" or "party_chat")) return ReferentReview.Uncertain;
            return ReviewSceneReference(payload, observer, player, text, route == "party_chat", out _);
        }

        // Run on the structured messages before the late budget pass and the immutable receipt.
        // Only the server's own player slot and role header can confirm a scene gesture. A quote
        // in selected history or a third participant name never identifies a person by itself.
        private static void BindWriterReferent(Dictionary<string, object> payload, string observer, string text, bool group,
            string reference, bool playerDelivered, Dictionary<string, object> rules)
        {
            var evidence = ReadDictionary(payload, "memoryPrecisionEvidence");
            string planned = ReadString(evidence, "referentReview", "");
            if (planned.Length == 0 || ReadString(evidence, "mode", "") != "precision"
                || !ReadStringList(evidence, "queryNeeds").Contains("referent")) return;
            string player = ReadFirstString(payload, "mainHeroStringId", "playerHeroStringId");
            var review = ReviewSceneReference(payload, observer, player, text, group, out var people);
            // Never accept a role label copied into a quotation or a historical record.
            int end = reference.IndexOf("\nAUTHORITATIVE NATIVE FAMILY LINKS", StringComparison.Ordinal);
            string roles = end > 0 ? reference.Substring(0, end) : "";
            bool visible = playerDelivered && planned == review.ToString() && roles.Length > 0
                && review is ReferentReview.GroupGesture or ReferentReview.PairGesture
                && ReadString(evidence, "observer", "") == observer
                && roles.Contains("\nAUTHORITATIVE CURRENT ROLE ATTRIBUTION\n- PLAYER ROLE: hero id " + player + ";", StringComparison.Ordinal)
                && roles.Contains("\n- CURRENT NPC SPEAKER: hero id " + observer + ";", StringComparison.Ordinal)
                && people.All(id => id.Equals(observer, StringComparison.OrdinalIgnoreCase)
                    || roles.Contains("\n- OTHER NPC PARTICIPANT: hero id " + id + ";", StringComparison.Ordinal));
            var needs = ReadStringList(evidence, "unresolvedNeeds");
            if (visible) needs.Remove("referent");
            else
            {
                if (!needs.Contains("referent")) needs.Add("referent");
                rules["content"] = ReadString(rules, "content", "") + "\n" + ReferentCue;
            }
            evidence["unresolvedNeeds"] = needs;
            evidence["referentDisposition"] = visible ? (group ? "visible_group_gesture" : "visible_interlocutor_gesture") : "uncertain";
            if (group && IsPartyChatPlayerExchange(payload))
            {
                string session = GroupConversationSessionId(payload);
                string beat = ReadFirstString(payload, "contributionId", "sceneTurnId", "exchangeId");
                if (session.Length > 0 && beat.Length > 0)
                    evidence["referentContributionKey"] = PromptHash(Json.Serialize(new[] {
                        ReadString(evidence, "campaignId", ""), ContinuityTimeline(payload), session, beat }));
            }
        }
    }
}
