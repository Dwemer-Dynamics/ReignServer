using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using ReignBeta.Shared;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private const string PublicWitnessGossipVersion = "public-witness-gossip-v1";

        private static bool IsOriginalPublicWitnessGossip(Dictionary<string, object> topic) =>
            ReadString(topic, "sourceOrigin", "") == "public_witness" && ReadInt(topic, "hop", 1) == 1
                && !ReadBool(topic, "reply", false);

        // These are separate speech spans. Never join across narration: doing so
        // would manufacture a quotation that no one actually spoke together.
        private static List<string> PublicGossipSpeechSpans(string text, List<string> leadingActions = null)
        {
            text ??= "";
            // Ambiguous bold/nested markup is not an ordinary speech record.
            if (text.Contains("**", StringComparison.Ordinal)) return new List<string>();
            if (Regex.IsMatch(text, @"\b(?:keep\s+(?:this|it)\s+(?:between\s+us|secret|private)|just\s+between\s+us|between\s+you\s+and\s+me|in\s+confidence|confidential|not\s+a\s+word\s+to\s+anyone)\b|\bOOC\s*:|\(\(|\[\[|\[\s*(?:system|meta)\s*:", RegexOptions.IgnoreCase))
                return new List<string>();
            var blocks = InputNarrationBlocks(text);
            // A trailing speech tag can qualify the preceding words. Withhold a
            // mixed private/public turn rather than guess which side was heard.
            if (blocks.Any(block =>
            {
                string action = ReadString(block, "text", "");
                return Regex.IsMatch(action, @"\b(?:whisper(?:s|ed|ing)?|murmur(?:s|ed|ing)?|aside|privately|confid(?:e|es|ed|ing))\b|\bunder\s+(?:his|her|their|my|your)\s+breath\b|\b(?:his|her|their|my|your)\s+ear\b|\bout\s+of\s+earshot\b|\bears\s+only\b|\bonly\s+[^.!?*]+\s+can\s+hear\b", RegexOptions.IgnoreCase)
                    || Regex.IsMatch(action, @"\b(?:speak(?:s|ing)?|spoke|say(?:s|ing)?|said|tell(?:s|ing)?|told|voice)\b", RegexOptions.IgnoreCase)
                        && Regex.IsMatch(action, @"\b(?:quietly|softly|low|lower(?:s|ing)?|hushed|pitched)\b", RegexOptions.IgnoreCase);
            })) return new List<string>();
            return GossipSpeechSpans(text, blocks, leadingActions);
        }

        internal static List<string> AcceptedRelationshipSpeech(string text) =>
            string.IsNullOrWhiteSpace(text) || text.Contains("**", StringComparison.Ordinal)
                ? new List<string>() : GossipSpeechSpans(text, InputNarrationBlocks(text));

        private static List<string> GossipSpeechSpans(string text, List<Dictionary<string, object>> blocks, List<string> leadingActions = null)
        {
            var spans = new List<string>();
            int cursor = 0;
            string action = "";
            foreach (var block in blocks)
            {
                int start = ReadInt(block, "outerStart", 0);
                if (start < cursor || start > text.Length || ReadInt(block, "outerLength", -1) < 0
                    || start + ReadInt(block, "outerLength", 0) > text.Length) return new List<string>();
                string words = text.Substring(cursor, start - cursor).Trim();
                if (words.Length > 0) { spans.Add(words); leadingActions?.Add(action); }
                cursor = start + ReadInt(block, "outerLength", 0);
                action = ReadString(block, "text", "");
            }
            string final = text.Substring(cursor).Trim();
            if (final.Length > 0) { spans.Add(final); leadingActions?.Add(action); }
            return spans;
        }

        private static bool PublicGossipQuoteSupported(string quote, Dictionary<string, object> source) =>
            ReadStringList(source, "speechSpans").Any(span => GossipQuoteSupported(quote, span));

        private static Dictionary<string, object> PublicGossipSource(Dictionary<string, object> turn)
        {
            var spans = PublicGossipSpeechSpans(ReadString(turn, "text", ""));
            return GossipFields("turn_id", ReadString(turn, "turn_id", ""), "speaker_id", ReadString(turn, "speaker_id", ""),
                "speechSpans", spans, "text", string.Join("\n[separate spoken span]\n", spans),
                "projectionHash", PromptHash(Json.Serialize(spans)), "projectionVersion", PublicWitnessGossipVersion);
        }

        private static bool PublicWitnessGossipSourcesActive(Dictionary<string, object> data,
            IEnumerable<Dictionary<string, object>> activeTurns)
        {
            var sources = ReadDictionaryList(data, "publicWitnessSources");
            var turns = activeTurns.ToList();
            string quote = ReadString(data, "sourceQuote", "");
            return sources.Count > 0 && sources.Count <= 2 && sources.All(source =>
            {
                var matching = turns.Where(t => ReadString(t, "turn_id", "") == ReadString(source, "turn_id", "")).Take(2).ToList();
                if (matching.Count != 1 || ReadString(source, "projectionVersion", "") != PublicWitnessGossipVersion) return false;
                var turn = matching[0];
                var current = PublicGossipSource(turn);
                return ReadString(current, "speaker_id", "") == ReadString(source, "speaker_id", "")
                    && ReadString(current, "text", "") == ReadString(source, "text", "")
                    && ReadStringList(current, "speechSpans").SequenceEqual(ReadStringList(source, "speechSpans"), StringComparer.Ordinal)
                    && ReadString(current, "projectionHash", "") == ReadString(source, "projectionHash", "");
            }) && ReadStringList(data, "sourceTurnIds").SequenceEqual(sources.Select(source => ReadString(source, "turn_id", "")), StringComparer.Ordinal)
                && sources.Count(source => PublicGossipQuoteSupported(quote, source)
                    && GossipSameId(ReadString(source, "speaker_id", ""), ReadString(data, "witnessSourceSpeakerId", ""))
                    && GossipSameId(ReadString(source, "speaker_id", ""), ReadString(data, "sourceQuoteSpeakerId", ""))) == 1;
        }

        private static void BindPublicWitnessGossipSources(Dictionary<string, object> data,
            IEnumerable<Dictionary<string, object>> activeTurns)
        {
            data.Remove("sourceEncounterTurns");
            // Verify the frozen projection; never regenerate its authority from a
            // newer source, and never copy the private canonical body into a brief.
            data["publicWitnessSourceVerified"] = PublicWitnessGossipSourcesActive(data, activeTurns);
        }

        private static Dictionary<string, object> PublicWitnessGossipEncounterContext(Dictionary<string, object> data) =>
            GossipFields("kind", "witnessed_public_speech", "turns", ReadBool(data, "publicWitnessSourceVerified", false)
                ? ReadDictionaryList(data, "publicWitnessSources").Select(source => GossipFields(
                    "role", ReadString(source, "speaker_id", "") == ReadString(data, "witnessSourceSpeakerId", "")
                        ? "quoted_participant" : "other_participant", "words", ReadString(source, "text", ""))).ToList()
                : new List<Dictionary<string, object>>(),
                "evidenceBoundary", "The gossip speaker overheard these public words and was not their addressee. The quotation proves what was said, not the truth of a claim, completion of a proposed act, or anyone's private feelings.");

        private static bool PublicWitnessGossipCapacityReached(ReignDbConnection c, Dictionary<string, object> topic)
        {
            var rows = DialogueStore.SelectPersonalGossipMessages13(c, GossipFields("timeline", ReadString(topic, "timelineId", "main"), "session", ReadString(topic, "sessionId", "")));
            return rows.Count(row => ReadString(GossipJson(row), "sourceOrigin", "") == "public_witness")
                >= Math.Min(2, ReadInt(ReadDictionary(topic, "policy"), "maximumOriginalsPerConversation", 2));
        }

        private static List<Dictionary<string, object>> EligiblePublicWitnesses(Dictionary<string, object> payload,
            string participant, string player, List<Dictionary<string, object>> people)
        {
            var none = new List<Dictionary<string, object>>();
            if (!PublicWitnessPresence(payload, people)) return none;
            string mode = ReadString(payload, "mode", "dialogue");
            var scene = ConversationSceneSnapshot(mode, payload);

            var present = ReadDictionary(payload, "conversationSceneState");
            var current = present?.ContainsKey("current") == true ? ReadDictionaryList(present, "current")
                : MergedInteractionParticipantProfiles(payload);
            var currentIds = current.Select(CampaignFileService.CharacterIdFrom).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var audible = ReadStringList(scene, "witnessIds").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var main = people.FirstOrDefault(p => GossipSameId(GossipHeroId(p), player));
            var other = people.FirstOrDefault(p => GossipSameId(GossipHeroId(p), participant));
            if (main == null || other == null) return none;
            return people.Where(p => audible.Contains(GossipHeroId(p)) && currentIds.Contains(GossipHeroId(p))
                    && !GossipSameId(GossipHeroId(p), player) && !GossipSameId(GossipHeroId(p), participant)
                    && GossipCommunicationAvailable(p) && GossipLocal(p, main) && GossipLocal(p, other))
                .DistinctBy(GossipHeroId, StringComparer.OrdinalIgnoreCase).Take(50).ToList();
        }

        private static bool PublicWitnessPresence(Dictionary<string, object> payload, List<Dictionary<string, object>> people)
        {
            string mode = ReadString(payload, "mode", "dialogue");
            var scene = ConversationSceneSnapshot(mode, payload);
            var presence = ReadDictionary(payload, "gossipPresence");
            double day = ReadDouble(payload, "worldDay", -1);
            return mode != "correspondence" && !ReadBool(payload, "officialMemoryFirewall", false)
                && ReadString(payload, "privateAudienceHeroStringId", "").Length == 0 && !ReadBool(scene, "private", true)
                && ReadString(presence, "schema", "") == "reign-gossip-presence-v1" && ReadBool(presence, "rosterComplete", false)
                && GossipTimeline(presence) == GossipTimeline(payload) && double.IsFinite(day) && day >= 0
                && ReadDouble(presence, "worldDay", -2) == day && people.Count <= 8192;
        }

        private static string FeastingStaffSettlement(AcceptedConversationUnit unit, List<Dictionary<string, object>> people)
        {
            string settlement = ReadString(unit.Payload, "settlementId", "");
            if (unit.EventType != "social_event_turn" || settlement.Length == 0
                || !ReadString(unit.Payload, "templateId", "").StartsWith("feast_", StringComparison.Ordinal)
                || !PublicWitnessPresence(unit.Payload, people)) return "";
            return new[] { unit.Player, unit.Hero }.All(id => people.Any(person => GossipSameId(GossipHeroId(person), id)
                && ReadString(person, "settlementId", "") == settlement)) ? settlement : "";
        }

        private static bool RomanticWords(string quote) =>
            Regex.IsMatch(quote.Trim(), @"^(?:(?:my|dear)\s+love\s*[,!.?]|(?:i\s+)?(?:love you|want to kiss you|want you to kiss me)\b|kiss me\b)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static bool FlirtationConduct(string conduct) =>
            conduct is "public_familiarity" or "improper_flirtation" or "reciprocal_married_flirtation" or "personal_jealousy";

        private static bool MarriedToOther(Dictionary<string, object> person, string counterpart,
            Dictionary<string, Dictionary<string, object>> byId)
        {
            string spouse = ReadString(person, "spouseId", "");
            return spouse.Length != 0 && !GossipSameId(spouse, counterpart)
                && byId.TryGetValue(spouse, out var partner) && ReadBool(partner, "isAlive", false);
        }

        private static bool PublicFlirtationStake(string conduct, Dictionary<string, object> traits, bool obligation)
        {
            if (conduct == "personal_jealousy") return false;
            if (obligation) return true;
            return GossipTrait(traits, "traditionalism") >= 65
                || (conduct == "public_familiarity" && GossipTrait(traits, "authorityRespect") >= 65)
                || (conduct != "public_familiarity" && GossipTrait(traits, "honor") >= 65);
        }

        private static bool SupportedPublicSignal(Dictionary<string, object> signal)
        {
            int salience = GossipFeeling(signal, "salience");
            return new[] { "shared_activity", "relationship", "politics", "gift", "conversation" }.Contains(ReadString(signal, "topic", ""))
                && ReadDouble(signal, "confidence", 0) is >= .8 and <= 1 && salience > 0 && ReadDouble(signal, "salience", -1) == salience
                && ReadString(signal, "privacy", "") == "public" && ReadString(signal, "existencePrivacy", "") == "public"
                && signal.TryGetValue("promisedSecrecy", out object value) && value is false;
        }

        private sealed record WitnessHearing(List<Dictionary<string, object>> Signals, List<Dictionary<string, object>> People,
            List<Dictionary<string, object>> Listeners, Dictionary<string, Dictionary<string, object>> Traits);

        private static bool PublishesWitnessedConduct(AcceptedConversationUnit unit) =>
            unit.CommitEffects && !unit.PrivateWhisper && !unit.DelimitedSpeechOnly && (unit.PublishSocial ||
                (unit.PublishScene && unit.RetrievalEligible && unit.EventType is "social_event_turn" or "party_chat_turn"));

        private static WitnessHearing PrepareWitnessHearing(AcceptedConversationUnit unit)
        {
            if (!PublishesWitnessedConduct(unit)) return null;
            var signals = ReadDictionaryList(unit.Parsed, "publicWitnessSignals").Take(2).Where(SupportedPublicSignal)
                .Where(s => ReadString(s, "conduct", "none") != "none").ToList();
            if (signals.Count == 0 && !MightContainDirectWitnessWords(unit.PlayerText)
                && !MightContainDirectWitnessWords(unit.Reply)) return null;
            var people = ReadDictionaryList(ReadDictionary(unit.Payload, "gossipPresence"), "people");
            var listeners = EligiblePublicWitnesses(unit.Payload, unit.Hero, unit.Player, people);
            if (listeners.Count == 0 && FeastingStaffSettlement(unit, people).Length == 0) return null;
            if (!people.Any(person => GossipSameId(GossipHeroId(person), unit.Hero))
                || !people.Any(person => GossipSameId(GossipHeroId(person), unit.Player))) return null;
            // File readers may take the campaign file lock. Finish those reads before the
            // accepted-unit transaction or relationship lock is acquired, once per listener.
            var traits = listeners.Select(GossipHeroId).Append(unit.Hero).Append(unit.Player).Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(id => id, id => CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(unit.Campaign, id, "traits.json")),
                    StringComparer.OrdinalIgnoreCase);
            return new(signals, people, listeners, traits);
        }

        private static string PublicWitnessGathering(AcceptedConversationUnit unit, List<Dictionary<string, object>> sourceRows)
        {
            if (unit.EventType != "social_event_turn" || unit.PrivateWhisper || unit.DelimitedSpeechOnly) return "";
            string eventId = ReadFirstString(unit.Payload, "eventId", "socialEventId");
            string template = ReadString(unit.Payload, "templateId", "");
            string title = ReadString(unit.Payload, "displayName", "").Trim();
            if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(template)
                || template is "generated_wilderness" or "party_chat" || title.Length is 0 or >96
                || title.Any(char.IsControl)) return "";

            // A notice elsewhere in memory cannot identify the occasion of these words.
            string session = "social_event_" + SafeMemoryKey(eventId);
            return sourceRows.Count > 0 && sourceRows.All(row => ReadString(row, "channel", "") == "social_event"
                && ReadString(row, "session_id", "") == session) ? title : "";
        }

        private static List<long> AcceptWitnessedConduct(ReignDbConnection c, AcceptedConversationUnit unit,
            List<Dictionary<string, object>> sourceRows, WitnessHearing hearing)
        {
            var incidents = new List<long>();
            if (hearing == null) return incidents;
            string gathering = PublicWitnessGathering(unit, sourceRows);
            var people = hearing.People;
            string staffSettlement = gathering.Length == 0 ? "" : FeastingStaffSettlement(unit, people);
            var listeners = hearing.Listeners;
            var byId = people.Where(p => GossipHeroId(p).Length != 0).GroupBy(GossipHeroId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var turns = sourceRows.Where(r => GossipSameId(ReadString(r, "speaker_id", ""), unit.Hero)
                    || GossipSameId(ReadString(r, "speaker_id", ""), unit.Player))
                .Select(PublicGossipSource).ToList();
            var present = ReadDictionaryList(unit.Payload, "sceneParticipants").GroupBy(CampaignFileService.CharacterIdFrom,
                StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var reciprocalTurns = new HashSet<string>(StringComparer.Ordinal);
            var candidates = new List<(Dictionary<string,object> Signal, Dictionary<string,object> Turn, bool Direct)>();
            foreach (var signal in hearing.Signals)
            {
                string quote = ReadString(signal, "evidenceQuote", "").Trim();
                if (quote.Length is 0 or >480) continue;
                string source = ReadString(signal,"source","");
                var matches = turns.Where(t => PublicGossipQuoteSupported(quote,t)).ToList();
                if (matches.Count!=1 || WitnessPrivacyVeto(unit.Parsed,quote)) continue;
                string author=ReadString(matches[0],"speaker_id","");
                if (source=="" || (source=="player" && GossipSameId(author,unit.Player))
                    || (source=="reply" && GossipSameId(author,unit.Hero))) candidates.Add((signal,matches[0],false));
            }
            var originals = sourceRows.GroupBy(row => ReadString(row,"turn_id",""),StringComparer.Ordinal)
                .Where(g => g.Count()==1).ToDictionary(g => g.Key,g =>
                {
                    var row=g.Single();
                    string words=ReadString(row,"text","");
                    return GossipSameId(ReadString(row,"speaker_id",""),unit.Hero)
                        ? words[ConversationVenueHeadingLength(words)..] : words;
                },StringComparer.Ordinal);
            var directActs = new Dictionary<string,DirectWitnessWords>(StringComparer.Ordinal);
            foreach (var turn in turns)
            {
                string id=ReadString(turn,"turn_id","");
                if (!originals.TryGetValue(id,out string words)) continue;
                string author=ReadString(turn,"speaker_id","");
                var direct = DirectPublicWords(words,CurrentWitnessCounterpart(unit,author),byId,GossipSameId(author,unit.Hero),
                    unit.GroupConversation || unit.EventType=="social_event_turn");
                if (direct==null || WitnessPrivacyVeto(unit.Parsed,direct.Quote)) continue;
                directActs[id]=direct;
                int salience=candidates.Where(x=>x.Turn==turn && ReadString(x.Signal,"conduct","")==direct.Conduct
                        && direct.Quote.Contains(ReadString(x.Signal,"evidenceQuote",""),StringComparison.Ordinal))
                    .Select(x=>GossipFeeling(x.Signal,"salience")).DefaultIfEmpty(25).Max();
                candidates.Add((GossipFields("conduct",direct.Conduct,"evidenceQuote",direct.Quote,"salience",salience),turn,true));
            }
            var recordedTurns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (signal,turn,direct) in candidates.OrderByDescending(x => ReadString(x.Signal,"conduct","")=="reciprocal_married_flirtation")
                .ThenByDescending(x => x.Direct))
            {
                string quote = ReadString(signal,"evidenceQuote","").Trim();
                string author = ReadString(turn, "speaker_id", ""), turnId = ReadString(turn, "turn_id", "");
                if (turnId.Length == 0 || !byId.ContainsKey(author) || recordedTurns.Contains(turnId)
                    || !originals.TryGetValue(turnId,out string original)) continue;
                if (reciprocalTurns.Contains(turnId) && ReadString(signal, "conduct", "") is "improper_flirtation" or "public_familiarity")
                    continue;
                string counterpart = CurrentWitnessCounterpart(unit,author);
                directActs.TryGetValue(turnId,out var directAct);
                string conduct = ReadString(signal, "conduct", ""), otherSubject = "", subject = author;
                bool familiarWords = conduct=="public_familiarity" && directAct?.Conduct=="public_familiarity"
                    && directAct.Quote.Contains(quote,StringComparison.Ordinal);
                if (familiarWords) counterpart=directAct.Addressee;
                string sourceKey = turnId, receipt = turnId, hash = ReadString(turn, "projectionHash", "");
                bool addressedHere = byId.ContainsKey(counterpart) && present.ContainsKey(counterpart)
                    && (GossipSameId(counterpart, unit.Player) || GossipSameId(counterpart, unit.Hero)
                        || listeners.Any(w => GossipSameId(GossipHeroId(w), counterpart)));
                int baseline;
                string label;
                bool personal = false;
                switch (conduct)
                {
                    case "public_familiarity":
                        if (!addressedHere || (!familiarWords && !RomanticWords(quote))
                            || !UnrelatedAdultWitnessPair(author,counterpart,byId,present)) continue;
                        personal = !(familiarWords && FormalCourtAddress(unit,author,counterpart,byId,present));
                        baseline = personal ? 0 : -4;
                        label = personal ? "A public expression of affection" : "A familiar address to another attendee on the public court floor";
                        break;
                    case "improper_flirtation":
                        if (!addressedHere || !RomanticWords(quote) || !UnrelatedAdultWitnessPair(author,counterpart,byId,present)) continue;
                        personal = !MarriedToOther(byId[author], counterpart, byId) && !MarriedToOther(byId[counterpart], author, byId);
                        baseline = personal ? 0 : -18;
                        label = personal ? "A public expression of affection" : "Open flirtation";
                        break;
                    case "reciprocal_married_flirtation":
                        string response = ReadString(signal, "reciprocalQuote", "").Trim();
                        var reciprocal = turns.Where(t => PublicGossipQuoteSupported(response, t)).ToList();
                        if (!addressedHere || reciprocal.Count != 1 || !GossipSameId(ReadString(reciprocal[0], "speaker_id", ""), counterpart)
                            || !GossipSameId(CurrentWitnessCounterpart(unit, counterpart), author)
                            || response.Length > 480 || WitnessPrivacyVeto(unit.Parsed,response) || GossipSameId(author, counterpart)) continue;
                        string spouse = ReadString(byId[author], "spouseId", ""), otherSpouse = ReadString(byId[counterpart], "spouseId", "");
                        if (!RomanticWords(quote) || !RomanticWords(response)
                            || !MarriedToOther(byId[author], counterpart, byId) || !MarriedToOther(byId[counterpart], author, byId)
                            || spouse.Length == 0 || otherSpouse.Length == 0 || GossipSameId(spouse, counterpart)
                            || GossipSameId(otherSpouse, author) || GossipSameId(spouse, otherSpouse)) continue;
                        otherSubject = counterpart; baseline = -36; label = "Reciprocal public flirtation";
                        var sources = new[] { turn, reciprocal[0] }.OrderBy(t => ReadString(t, "turn_id", ""), StringComparer.Ordinal).ToList();
                        foreach (var source in sources) reciprocalTurns.Add(ReadString(source, "turn_id", ""));
                        sourceKey = string.Join("|", sources.Select(t => ReadString(t, "turn_id", "")));
                        receipt = sourceKey;
                        hash = PromptHash(string.Join("|", sources.Select(t => ReadString(t, "projectionHash", ""))));
                        quote += " / " + response;
                        break;
                    case "sovereign_humiliation":
                        if (!addressedHere || !ReadBool(present[counterpart], "isRuler", false)) continue;
                        baseline = -36; label = "Public humiliation of a ruler"; break;
                    case "public_commendation":
                    case "public_accusation":
                        subject = ExactPublicClaimSubject(signal,quote,original,counterpart,addressedHere,byId,directAct);
                        if (!byId.ContainsKey(subject) || WitnessPrivacyVeto(unit.Parsed,quote)) continue;
                        baseline = 0;
                        label = conduct == "public_commendation" ? "Words of public commendation" : "An accusation voiced in public";
                        break;
                    default: continue;
                }
                if (WitnessPrivacyVeto(unit.Parsed, quote)) continue;
                if (gathering.Length > 0) label += " at “" + gathering + "”";
                var news = personal || staffSettlement.Length == 0 ? null
                    : new ReputationService.WitnessNewsOrigin("staff", sourceKey, staffSettlement, "", "", Array.Empty<string>());
                var fact = new ReputationService.WitnessedFact(unit.Campaign, GossipTimeline(unit.Payload),
                    ReadDouble(unit.Payload, "worldDay", 0), personal ? "accepted_personal_reaction" : "accepted_public_words",
                    sourceKey, receipt, hash, personal ? "personal_jealousy" : conduct,
                    subject, otherSubject, author, label + " — “" + quote + "”", baseline,
                    Math.Max(Math.Abs(baseline) / 60d, GossipFeeling(signal, "salience") / 200d), Realm:ReadString(byId[subject],"kingdomId",""),
                    Clan:present.TryGetValue(subject,out var subjectProfile) ? ReadString(subjectProfile,"clanId","") : "",
                    SecondClan:!string.IsNullOrEmpty(otherSubject) && present.TryGetValue(otherSubject,out var secondProfile)
                        ? ReadString(secondProfile,"clanId","") : "", Addressee:FlirtationConduct(conduct) ? counterpart : "", News: news);
                var heard = BuildPublicWitnessAudience(c, fact, unit, hearing, byId, present);
                if (personal && !heard.Any(person => person.Stakes.Any(stake => stake.Personal < 0))) continue;
                long number = ReputationService.RecordWitnessedFact(c, fact, heard);
                if (conduct!="reciprocal_married_flirtation") recordedTurns.Add(turnId);
                if (!incidents.Contains(number)) incidents.Add(number);
            }
            return incidents;
        }

        private static List<ReputationService.WitnessExposure> BuildPublicWitnessAudience(ReignDbConnection c,
            ReputationService.WitnessedFact fact, AcceptedConversationUnit unit, WitnessHearing hearing,
            Dictionary<string, Dictionary<string, object>> people, Dictionary<string, Dictionary<string, object>> present)
        {
            var listeners = hearing.Listeners;
            var audience = listeners.Select(GossipHeroId).Append(unit.Hero).Append(unit.Player).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var subjects = new[] { fact.Subject, fact.SecondSubject }.Where(id => id.Length > 0).ToArray();
            var keys = audience.SelectMany(id => subjects.Where(s => !GossipSameId(id, s))
                .Select(s => RelationshipsService.AmbientPairKey(id, s))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var chemistry = RelationshipsStore.ReadPromptAudiencePairs(c, keys).ToDictionary(
                row => ReadString(row, "pair_key", ""), StringComparer.OrdinalIgnoreCase);
            bool privateReaction = fact.Kind == "accepted_personal_reaction";
            bool flirtation = FlirtationConduct(fact.Conduct) && fact.Addressee.Length != 0;
            var outsiders = people.Values.Where(p => !privateReaction && GossipCommunicationAvailable(p)).Where(p => !audience.Contains(GossipHeroId(p), StringComparer.OrdinalIgnoreCase))
                .ToDictionary(GossipHeroId, StringComparer.OrdinalIgnoreCase);
            var contacts = ReputationStore.ReadWitnessContacts(c, listeners.Select(GossipHeroId), outsiders.Keys)
                .ToLookup(row => ReadString(row, "sender", ""), StringComparer.OrdinalIgnoreCase);
            var kin = outsiders.Values.SelectMany(p => new[] { "spouseId", "motherId", "fatherId" }
                    .Select(key => (Relative: ReadString(p, key, ""), Id: GossipHeroId(p))))
                .Where(x => x.Relative.Length > 0).ToLookup(x => x.Relative, x => x.Id, StringComparer.OrdinalIgnoreCase);
            var result = new List<ReputationService.WitnessExposure>();
            foreach (string id in audience)
            {
                var observer = people[id];
                var traits = hearing.Traits[id];
                double Trait(string key) => GossipTrait(traits, key) / 100d;
                var stakes = new List<ReputationService.WitnessStake>();
                double bond = 0;
                foreach (string subject in subjects)
                {
                    if (GossipSameId(id, subject) || (flirtation
                        && (GossipSameId(id, fact.Author) || GossipSameId(id, fact.Addressee)))) continue;
                    chemistry.TryGetValue(RelationshipsService.AmbientPairKey(id, subject), out var pair);
                    int affinity = pair == null ? 0 : ReputationService.EffectiveDirectionalAffinity(pair, GossipSameId(ReadString(pair, "hero_a_id", ""), id));
                    bond = Math.Max(bond, affinity);
                    bool family = GossipFamily(observer, people[subject]);
                    bool sameRealm = GossipSameId(ReadString(observer, "kingdomId", ""), ReadString(people[subject], "kingdomId", ""));
                    bool sameHouse = present.TryGetValue(id, out var op) && present.TryGetValue(subject, out var sp)
                        && GossipSameId(ReadString(op, "clanId", ""), ReadString(sp, "clanId", ""));
                    double stake = family || ReadInt(pair, "lover_active", 0) != 0 ? 1.25 : sameRealm || sameHouse || Math.Abs(affinity) >= 30 ? 1 : .5;
                    double temperament = WitnessTemperament(fact.Conduct, traits, family);
                    int? basis = null;
                    int personal = 0;
                    if (flirtation)
                    {
                        bool obligation = GossipSameId(ReadString(observer, "spouseId", ""), subject)
                            || ReadInt(pair, "lover_active", 0) != 0 || ReadInt(pair, "affair_active", 0) != 0
                            || ReadString(pair, "romance_stage", "") == "serious_attraction";
                        basis = PublicFlirtationStake(fact.Conduct, traits, obligation) ? fact.Base : 0;
                        double sensitivity = PlayerApproachPolicy.Sensitivity(GossipTrait(traits, "jealousy"), GossipTrait(traits, "patience"));
                        if (obligation && ReputationService.DeterministicSocialRoll(fact.Timeline + "|" + fact.Key + "|jealousy|" + id + "|" + subject)
                            < Math.Min(.8, .35 * sensitivity))
                            personal = -PlayerApproachPolicy.Clamp(PlayerApproachPolicy.Round(2 * sensitivity), 1, 4);
                    }
                    stakes.Add(new(subject, stake, temperament, basis, personal));
                }
                var onward = new List<ReputationService.WitnessContact>();
                string route = privateReaction ? "personal"
                    : GossipSameId(id, fact.Author) ? "own_words" : GossipSameId(id, fact.Addressee) || GossipSameId(id, unit.Hero)
                    || GossipSameId(id, unit.Player) ? "participant" : "witness";
                if (route == "witness")
                {
                    var options = contacts[id].Select(row => (Id: ReadString(row, "recipient", ""), Reach: ReadString(row, "reach", "friends")))
                        .Concat(kin[id].Concat(new[] { ReadString(observer, "fatherId", ""), ReadString(observer, "motherId", ""),
                            ReadString(observer, "spouseId", "") }).Select(relative => (Id: relative, Reach: "friends")));
                    foreach (var option in options.DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
                    {
                        if (!outsiders.TryGetValue(option.Id, out var contact)) continue;
                        var onwardContact = WitnessTravelContact(observer, contact, option.Reach);
                        if (onwardContact != null) onward.Add(onwardContact);
                    }
                }
                result.Add(new(id, route, bond, Trait("loyalty"), ReputationService.WitnessInclination(traits), stakes, onward));
            }
            return result;
        }

        private static void AcceptPublicWitnessGossip(ReignDbConnection c, string campaign, Dictionary<string, object> payload,
            Dictionary<string, object> parsed, Dictionary<string, object> episode, string participant, string player,
            List<Dictionary<string, object>> people)
        {
            string session = ReadString(episode, "sessionId", ""), exchange = ReadString(episode, "exchangeId", "");
            string timeline = GossipTimeline(payload);
            double day = ReadDouble(payload, "worldDay", 0);
            var witnesses = EligiblePublicWitnesses(payload, participant, player, people)
                .OrderBy(person => PromptHash(timeline + "|" + session + "|" + Math.Floor(day).ToString(CultureInfo.InvariantCulture) + "|" + GossipHeroId(person)), StringComparer.Ordinal)
                .Take(16).ToList();
            if (session.Length == 0 || exchange.Length == 0 || witnesses.Count == 0) return;
            var main = people.FirstOrDefault(p => GossipSameId(GossipHeroId(p), player));
            var other = people.FirstOrDefault(p => GossipSameId(GossipHeroId(p), participant));
            // Only the two accepted public parent turns belong to this source.
            // A private child exchange is never supplied here.
            var turns = ReadStringList(episode, "turnIds").Distinct(StringComparer.Ordinal).Take(2)
                .SelectMany(id => DialogueStore.SelectConversationTurns39(c, GossipFields("id", id, "session", session, "exchange", exchange, "day", day)))
                .Where(turn => GossipSameId(ReadString(turn, "speaker_id", ""), player) || GossipSameId(ReadString(turn, "speaker_id", ""), participant))
                .Select(PublicGossipSource).ToList();
            if (turns.Count == 0) return;
            foreach (var signal in ReadDictionaryList(parsed, "publicWitnessSignals").Take(2))
            {
                string category = ReadString(signal, "topic", ""), quote = ReadString(signal, "evidenceQuote", "").Trim();
                int salience = GossipFeeling(signal, "salience");
                if (!SupportedPublicSignal(signal)) continue;
                // Check ambiguity before whole-record budget omission.
                var matches = turns.Where(source => PublicGossipQuoteSupported(quote, source)).ToList();
                if (matches.Count != 1) continue;
                var selected = matches[0];
                if (ReadString(selected, "text", "").Length > GossipSourceContextCharacters) continue;
                string author = ReadString(selected, "speaker_id", "");
                // Literal names must occur within an actual speech span. Do not
                // resolve kinship from a third party's hidden native family links.
                var publicMentions = ReadStringList(selected, "speechSpans").SelectMany(span =>
                    GossipMentionedIds(span, GossipFields(), GossipFields(), people)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var witness in witnesses)
                {
                    string observer = GossipHeroId(witness);
                    string id = GossipTopicId(timeline, observer, player, day, category, participant) + "_witness";
                    var prior = DialogueStore.SelectPersonalGossipTopics(c, GossipFields("id", id)).FirstOrDefault();
                    if (prior != null && ReadString(prior, "status", "") == "queued") continue;
                    var reference = GossipPlayerReference(c, observer, player, main, payload);
                    string playerLabel = ReadString(reference, "label", "the traveler");
                    string otherLabel = other != null && GossipKnown(c, observer, participant, witness, other)
                        ? ReadString(other, "name", "another guest") : "another guest";
                    var metadata = GossipFields("topic", category, "confidence", ReadDouble(signal, "confidence", 0),
                        "evidenceQuote", quote, "excitement", 0, "curiosity", 0, "hurt", 0,
                        "privacy", ReadString(signal, "privacy", ""), "existencePrivacy", ReadString(signal, "existencePrivacy", ""), "promisedSecrecy", false,
                        "ownCompromising", false, "confidenceOwnerIds", Array.Empty<string>(), "targets", Array.Empty<object>());
                    var topic = GossipFields("id", id, "timelineId", timeline, "speakerId", observer, "playerId", player,
                        "sessionId", session, "createdDay", prior == null ? day : ReadDouble(prior, "created_day", day), "worldDay", day,
                        "category", category, "signal", metadata, "speaker", witness, "sourceOrigin", "public_witness",
                        "witnessInterest", salience, "witnessPolicyVersion", PublicWitnessGossipVersion,
                        "publicWitnessSources", new[] { selected }, "publicWitnessSourceVerified", true,
                        "witnessSourceSpeakerId", author, "witnessSourceSpeakerLabel", GossipSameId(author, player) ? playerLabel : otherLabel,
                        "witnessSourceAddresseeLabel", GossipSameId(author, player) ? otherLabel : playerLabel,
                        "sourceQuoteSpeakerId", author, "sourceQuote", quote, "sourceText", ReadString(selected, "text", ""),
                        "sourceTurnIds", new[] { ReadString(selected, "turn_id", "") }, "sourceExchangeId", exchange,
                        "sourceSessionId", session, "sourceEvidenceExchangeId", exchange, "playerReference", reference, "playerName", playerLabel,
                        "mentionedIds", publicMentions, "rootId", id, "hop", 1, "holders", new[] { observer, participant, player },
                        "presenceComplete", true, "policy", prior == null ? PersonalGossipSettings() : ReadDictionary(GossipJson(prior), "policy"));
                    topic = PreservePersonalGossipSource(c, prior == null ? null : GossipJson(prior), topic);
                    if (PublicWitnessGossipCapacityReached(c, topic))
                    { SavePersonalGossipTopic(c, topic, "witness_capacity_reached"); return; }
                    EvaluatePersonalGossip(c, campaign, topic, people);
                }
            }
        }
    }
}
