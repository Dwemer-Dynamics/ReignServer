using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Reign.Shared.Dialogue;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        internal static bool IsLocalSightingTurn(Dictionary<string, object> payload)
        {
            string original = OriginalPlayerInput(payload);
            return LocalSightingInquiry.IsSearch(original) || LocalSightingInquiry.IsFollowUp(original)
                && ReadDictionary(payload, "localSightingInquiries")?.Count > 0;
        }

        internal static Dictionary<string, object> RespondToLocalSighting(Dictionary<string, object> payload,
            string campaign, string hero, string eventId = "", bool partyChat = false, bool allowLead = true)
        {
            string projected = ProjectCurrentPlayerPromptText(OriginalPlayerInput(payload), hero, payload);
            bool audible = LocalSightingInquiry.IsSearch(projected) || LocalSightingInquiry.IsFollowUp(projected);
            bool grouped = partyChat || eventId.Length > 0;
            string correlation = OperationsService.EnsureCorrelationId(payload);
            if (!audible && !grouped)
                return TestDict("ok", false, "error", "The question was not audible to this speaker.", "correlationId", correlation);

            var records = ReadDictionary(payload, "localSightingInquiries");
            payload.Remove("localSightingInquiries");
            payload.Remove("nobleInquiry");
            string pickedSubject = "";
            if (payload.Remove("pickedLocalSightingSubjectId", out var picked))
                pickedSubject = picked is string id && LocalSightingInquiry.IsKey(id) ? id : "\0";
            string player = ReadFirstString(payload, "playerHeroStringId", "mainHeroStringId", "playerId");
            if (player.Length == 0 || hero.Length == 0 || player == hero || string.IsNullOrWhiteSpace(_playerActionGeneration))
                return TestDict("ok", false, "error", "The conversation is no longer current.", "correlationId", correlation);

            string playerText = ReadString(payload, "playerText", "");
            string publicText = ReadString(payload, "publicPlayerText", playerText);
            bool privateWhisper = ReadBool(payload, "privatePlayerInputForSpeaker", false);
            var record = ReadDictionary(records, hero);
            Dictionary<string, object> seal = null;
            string fact = audible ? LocalSightingSpeech(payload, record, projected, campaign,
                hero, player, allowLead ? SettingsService.LocalSightingDistance(SettingsService.LoadSettings()) : -1,
                out seal, pickedSubject) : "";
            var speaker = ReadDictionary(payload, "speaker") ?? ReadDictionary(payload, "hero");
            string reply = audible ? AuthorLocalSighting(fact, seal == null ? null : record, IsRussianSighting(projected), SightingManner(speaker),
                correlation) : "";
            if (audible && reply.Length == 0)
            {
                var recovery = RetainUnansweredPlayerContribution(campaign, payload, hero, player,
                    ReadString(payload, "playerName", "Traveler"), ReadString(speaker, "name", hero), playerText,
                    grouped: grouped, socialEvent: partyChat ? "party_chat" : eventId);
                return TestDict("ok", false, "stage", "llm", "llm", TestDict("ok", false),
                    "error", "No reply came through. You can retry your message.",
                    "correlationId", correlation, "inputRecovery", recovery);
            }
            string participation = audible ? "speak" : "quiet";
            string unitId = AcceptedConversationEventId(campaign, hero, payload);
            string playerName = FirstNonEmpty(ReadFirstString(payload, "playerName", "mainHeroName"), "Traveler");
            string heroName = FirstNonEmpty(ReadFirstString(speaker, "name", "heroName"), ReadString(payload, "heroName", ""), hero);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var acceptance = seal != null ? TestDict("result", ReadString(record, "result", ""),
                "sceneTurnId", ReadString(record, "sceneTurnId", ""), "questionDigest", ReadString(record, "questionDigest", ""),
                "receiptId", unitId) : null;
            var unit = new AcceptedConversationUnit
            {
                Campaign = campaign, Hero = hero, Player = player, EventId = unitId, Location = ReadFirstString(payload, "locationId", "currentSettlementId", "settlementId"),
                EventType = partyChat ? "party_chat_turn" : grouped ? "social_event_turn" : "dialogue_turn",
                PlayerText = playerText, Reply = reply, Timestamp = now, Generation = _playerActionGeneration,
                Payload = payload, Parsed = TestDict("reply", reply, "participation", participation),
                Profile = speaker ?? TestDict(), GroupConversation = partyChat, PrivateWhisper = privateWhisper,
                PlayerName = playerName, HeroName = heroName, CommitEffects = false, RetrievalEligible = false,
                TranscriptOnly = true, LocalSightingSeal = seal, LocalSightingAcceptance = acceptance, ViewInsertionRequested = !grouped && IndividualViewInsertionRequested(payload)
            };
            var exchange = PublishAcceptedConversationUnit(unit, accept => partyChat
                ? StorePartyConversationExchange(campaign, payload, hero, player, playerName, heroName,
                    publicText, privateWhisper ? "" : reply, unitId, now, accept)
                : grouped ? StoreSocialEventConversationExchange(campaign, payload, hero, player, playerName, heroName,
                    publicText, privateWhisper ? "" : reply, unitId, eventId, now, accept)
                : StoreConversationExchange(campaign, payload, hero, player, playerName, heroName,
                    publicText, privateWhisper ? "" : reply, unitId, now, acceptance: accept));
            var response = TestDict("ok", true, "campaignId", campaign, "eventId", eventId, "heroStringId", hero,
                "correlationId", correlation, "reply", reply, "participation", participation,
                "privateAudienceHeroStringId", privateWhisper ? hero : "", "conversationExchange", exchange,
                "localSightingTranscriptOnly", true);
            if (acceptance != null) response["localSightingAcceptance"] = acceptance;
            return response;
        }

        private static bool IsRussianSighting(string speech) =>
            Regex.IsMatch(speech, @"\b(?:где|видели|видел|видела|ищу|плену|кто|уверены)\b", RegexOptions.IgnoreCase);

        private static string SightingManner(Dictionary<string, object> speaker)
        {
            if (ReadBool(speaker, "isLord", false))
                return "Speak with a noble's measured courtesy.";
            return ReadString(speaker, "occupation", "").ToLowerInvariant() switch
            {
                "merchant" => "Use a trader's sociable manner.",
                "villager" => "Speak plainly, as a villager speaking to a traveler.",
                "wanderer" => "Use a fellow traveler's familiar manner.",
                "guard" => "Speak briefly and with the caution of a guard.",
                _ => "Speak as a local talking with a traveler."
            };
        }

        private static string AuthorLocalSighting(string fact, Dictionary<string, object> record, bool russian,
            string manner, string correlation)
        {
            string tier = ReadString(record, "result", fact.EndsWith("?") ? "unclear" : "unknown");
            string status = ReadString(record, "status", "");
            string landmark = ReadString(record, "landmark", "");
            string relation = ReadString(record, "relation", "");
            string bearing = ReadString(record, "bearing", "");
            string name = ReadString(record, "name", "");
            var allowed = TestDict("tier", tier, "subject", name, "status", status, "relation", relation,
                "landmark", landmark, "bearing", bearing, "meaning", fact);
            var request = TestDict(
                "requestType", "local_sighting", "correlationId", correlation, "promptCacheEligible", false,
                "singleProviderAttempt", true, "temperature", 0.8, "maxTokens", 1200,
                "response_format", TestDict("type", "json_object"),
                "messages", new List<Dictionary<string, object>>
                {
                    TestDict("role", "system", "content",
                        "Speak as an NPC in Bannerlord. " + manner + " " + (russian ? "Speak Russian. " : "Speak English. ") +
                        "Return only a JSON object with one key, reply. Write one or two short natural sentences in your own words. " +
                        "Keep to one clear claim or question, with an optional greeting or note of uncertainty. " +
                        "Convey the permitted meaning. Word is hearsay and may have changed. Do not add names, places, time, " +
                        "sources, guarantees, deeds, instructions, yes/no confirmation of guesses, or narration. " +
                        "For a partial lead give the status only. For a precise lead give both the status and the permitted position."),
                    TestDict("role", "user", "content", Json.Serialize(allowed))
                });
            var outerScope = LlmProviderService.ActiveCodexConversationScope.Value;
            try
            {
                LlmProviderService.ActiveCodexConversationScope.Value = null;
                var generated = LlmProviderService.ChatWithLlm(request);
                return SelectLocalSightingReply(generated, fact, record, tier, russian, correlation);
            }
            finally { LlmProviderService.ActiveCodexConversationScope.Value = outerScope; }
        }

        private static string SelectLocalSightingReply(Dictionary<string, object> generated, string fact,
            Dictionary<string, object> record, string tier, bool russian, string turn)
        {
            if (!ReadBool(generated, "ok", false)) return "";
            string reply = ValidateLocalSightingSpeech(TryParseStrictJsonObject(ReadString(generated, "content", "")),
                record, tier, russian);
            return reply.Length > 0 ? reply : RenderLocalSighting(fact, tier, russian, turn);
        }

        // The fact comes from LocalSightingSpeech, after the evidence checks. The
        // choice of wording never feeds back into the confidence draw or receipt.
        private static string RenderLocalSighting(string fact, string tier, bool russian, string turn)
        {
            string[] alternatives = (tier, russian) switch
            {
                ("unknown", false) => new[] { "I’ve no word to give you.", "I haven’t heard anything certain.",
                    "Nothing reliable has reached my ears.", "I wish I could help. I’ve heard nothing." },
                ("unknown", true) => new[] { "Свежих вестей у меня нет.", "Ничего об этом не слыхал.",
                    "До меня никаких вестей не дошло.", "Увы, ничего не знаю." },
                ("unclear", false) => new[] { "Who exactly do you mean?", "What name should I be listening for?",
                    "Which clan are they from?", "Can you tell me their name or clan?" },
                ("unclear", true) => new[] { "О ком именно речь?", "Как их зовут?",
                    "Скажите имя, если знаете.", "Имя или род назвать можете?" },
                ("familiar", false) => new[] { "The name rings a bell. That’s all I know.",
                    "I know the name, but nothing more.", "The name sounds familiar. I couldn’t tell you more.",
                    "I’ve heard of them, aye. I have nothing more to tell you." },
                ("familiar", true) => new[] { "Имя знакомое. Больше ничего не знаю.",
                    "Слыхал это имя, только и всего.", "Это имя мне знакомо, а больше ничего сказать не могу.",
                    "Кажется, слышал это имя. Больше ничем не помогу." },
                ("present", false) => new[] { "They’re standing right here with us.", "Friend, they’re right here.",
                    "Why, they’re here with us.", "Look, they’re right here." },
                ("present", true) => new[] { "Да вот же, прямо здесь.", "Они здесь, вместе с нами.",
                    "Да, они здесь.", "Взгляните, они здесь." },
                _ => ReportPhrasings(fact, russian)
            };
            char nibble = LocalSightingInquiry.Digest(turn)[0];
            int index = nibble <= '9' ? nibble - '0' : nibble - 'a' + 10;
            return alternatives[index % alternatives.Length];
        }

        private static string[] ReportPhrasings(string fact, bool russian)
        {
            string prefix = russian ? "Слыхал, что " : "Last I heard, ";
            if (!fact.StartsWith(prefix, StringComparison.Ordinal)) return new[] { fact };
            string report = fact.Substring(prefix.Length);
            return russian
                ? new[] { fact, "Мне довелось услышать, что " + report, "По слухам, " + report, "Говорят, что " + report }
                : new[] { fact, "I’ve heard that " + report, "Word here is that " + report, "From what I’ve heard, " + report };
        }

        private static string ValidateLocalSightingSpeech(Dictionary<string, object> result, Dictionary<string, object> record, string tier, bool russian)
        {
            if (result == null || result.Count != 1 || !result.TryGetValue("reply", out var value) || value is not string reply
                || reply.Length > 280 || !Regex.IsMatch(reply, @"\A[\p{L}\p{M}\p{Nd} ,.!?…'’–—-]+\z")) return "";
            string spoken = LocalSightingInquiry.Normalize(reply);
            string name = ReadString(record, "name", "");
            string place = ReadString(record, "landmark", "");
            string status = ReadString(record, "status", "");

            bool Has(string pattern) => Regex.IsMatch(spoken, pattern);
            if (tier == "unknown" || tier == "unclear" || tier == "familiar")
            {
                string courtesy = russian ? @"(?:ну|да|ах|увы|эх|друг|путник|сударь|простите|признаться|право)"
                    : @"(?:ah|aye|alas|well|friend|good fellow|traveler|traveller|sir|madam|honestly|truly|indeed|sorry|forgive me|pardon me)";
                string meaning = (tier, russian) switch
                {
                    ("unclear", false) => @"(?:who (?:exactly )?(?:do you mean|are you asking about)|(?:can|could|would) you (?:give|tell) me (?:a|the|their) (?:name|clan)(?: or (?:a|the|their) clan)?|which (?:person|clan) do you mean|what (?:is|s) their name|which clan (?:are they from|do they belong to)|what name should i (?:look|listen) for)",
                    ("unclear", true) => @"(?:о ком (?:именно )?речь|кого (?:именно )?вы имеете в виду|кто это|как (?:их|его|её|ее) зовут|назовите имя|можете назвать имя или род)",
                    ("familiar", false) => @"(?:(?:i ve|i have|i) heard (?:of them|(?:the|that|their) name)(?: around here| before)?|(?:the|that|their) name (?:(?:does )?ring(?:s)? a bell|is familiar|sounds familiar)|i (?:know|recognize|recognise) (?:the|that|their) name(?: but (?:that s all|nothing more))?|(?:i )?(?:couldn t|can t|cannot) (?:tell you more|say any more|place them)|that s all i (?:know|can tell you)|i (?:know nothing more|have nothing more to tell you))",
                    ("familiar", true) => @"(?:(?:это )?имя (?:мне )?знакомо(?:е)?|(?:слышал|слышала|слыхал) (?:это )?имя|больше ничего (?:сказать не могу|не знаю)|только и всего)",
                    ("unknown", false) => @"(?:(?:i ve|i have|i) (?:heard nothing|(?:had|heard) no(?: reliable| certain| recent)? (?:word|news)|no(?: reliable| certain| recent)? (?:word|news)(?: to give you| for you)?|(?:haven t|have not) heard(?: anything(?: certain| reliable| recent)?| (?:any|a) (?:word|news))?|(?:don t|do not) know(?: anything(?: certain| reliable)?| (?:where|how to find) (?:they|he|she|them)(?: are| is| went)?)?|(?:can t|cannot|couldn t) (?:say|tell you) where (?:they|he|she) (?:are|is|went))(?: (?:of late|lately|recently|about (?:them|that|it)))?|no(?: reliable| certain| recent)? (?:word|news)(?: of late| lately| recently)?|nothing(?: certain| reliable)? (?:has reached me|has reached my ears|has come my way)|(?:i )?wish i could help(?: you)?(?: more)?)",
                    _ => @"(?:свежих вестей у меня нет|(?:нет|не|ничего не) (?:слышал|слышала|слыхал)(?: об этом)?|(?:ничего не|не) знаю(?: об этом)?|нет (?:свежих |надёжных |надежных )?вестей|до меня (?:никаких )?вестей не дошло)"
                };
                var clauses = Regex.Split(reply, @"[,.!?…]+").Select(LocalSightingInquiry.Normalize)
                    .Where(clause => clause.Length > 0).ToList();
                string pattern = @"\A(?:" + courtesy + " )*(?:" + meaning + @")(?: " + courtesy + @")*\z";
                string aside = tier == "familiar" && !russian ? "(?:" + courtesy + "|but nothing more|only the name)" : courtesy;
                return clauses.Any(clause => Regex.IsMatch(clause, pattern))
                    && clauses.All(clause => Regex.IsMatch(clause, pattern) || Regex.IsMatch(clause, @"\A" + aside + @"\z"))
                    && (tier != "unclear" || reply.Contains('?')) ? reply.Trim() : "";
            }
            if (tier == "present")
                return Has(russian ? @"\A(?:да )?(?:вот же )?(?:прямо )?здесь\z"
                    : @"\A(?:why )?(?:they re|they are|he s|she s) (?:standing )?(?:right )?here(?: with us)?\z") ? reply.Trim() : "";
            if (!LocalSightingStatuses.TryGetValue(status, out var descriptions)) return "";
            string statusPattern = russian ? Regex.Escape(LocalSightingInquiry.Normalize(descriptions[1])) : status switch
            {
                "leading_party" => @"(?:lead(?:s|ing)|command(?:s|ing)?) (?:a |the |their )?(?:company|party|band)",
                "with_party" => @"(?:travel(?:s|ing|ling)?|rid(?:es|ing)) with (?:a |the )?(?:company|party|band)",
                "leading_army" => @"(?:lead(?:s|ing)|command(?:s|ing)?) (?:an |the |their )?(?:army|host)",
                "with_army" => @"(?:travel(?:s|ing|ling)?|rid(?:es|ing)) with (?:an |the )?(?:army|host)",
                "with_caravan" => @"(?:travel(?:s|ing|ling)?|rid(?:es|ing)) with (?:a |the )?caravan",
                "in_settlement" => @"(?:staying|stays) in (?:a |the )?settlement",
                "captive_settlement" => @"(?:being )?(?:held captive|held prisoner|a captive|a prisoner)",
                "captive_party" => @"(?:under guard|held captive|held prisoner) with (?:a |the )?(?:company|party|band)",
                _ => @"(?!)"
            };
            string subject = name.Length == 0 ? "(?!)" : Regex.Escape(LocalSightingInquiry.Normalize(name));
            string report = russian
                ? @"(?:да |ну |увы )?(?:я )?(?:слышал(?:а)?|слыхал|говорят|по слухам|мне довелось услышать) (?:что )?(?:этот человек|этого человека|он|она|" + subject + ") "
                : @"(?:(?:well|aye|ah|friend|sir|madam) )*(?:last i heard|from what i (?:heard|ve heard|have heard)|i (?:hear|heard|ve heard|have heard)|(?:word|the word)(?: around here| here)? (?:is|was)|word has it|people (?:say|said)) (?:that )?(?:they|he|she|" + subject + ") (?:was|were) ";
            string position = "";
            if (tier == "precise")
            {
                string landmark = Regex.Escape(LocalSightingInquiry.Normalize(place));
                int direction = Array.IndexOf(LocalSightingBearings, ReadString(record, "bearing", ""));
                string heading = "";
                if (direction >= 0)
                    heading = Regex.Escape(LocalSightingInquiry.Normalize(russian ? RussianSightingBearings[direction] : LocalSightingBearings[direction]));
                position = (ReadString(record, "relation", ""), russian) switch
                {
                    ("in", false) => @"in " + landmark,
                    ("in", true) => @"в поселении " + landmark,
                    ("outside", false) => @"(?:just )?(?:outside|beyond) " + landmark +
                        (heading.Length > 0 ? @" (?:(?:to the |just )?" + heading + ")" : ""),
                    ("outside", true) => heading.Length == 0 ? "у ворот поселения " + landmark : "у ворот " + heading + " от поселения " + landmark,
                    ("near", false) => heading.Length == 0 ? "near " + landmark : @"(?:(?:a little|just) " + heading + @" of " + landmark
                        + "|near " + landmark + " (?:just |to the )?" + heading + " of it)",
                    ("near", true) => heading.Length == 0 ? "около " + landmark : "недалеко " + heading + " от " + landmark,
                    ("short_ride", false) => @"a short (?:ride|way) " + heading + " of " + landmark,
                    ("short_ride", true) => "в недолгой поездке " + heading + " от " + landmark,
                    ("encounter", false) => heading.Length == 0 ? @"(?:close by|close to where we stand)" : @"a short ride " + heading + " of here",
                    ("encounter", true) => heading.Length == 0 ? "неподалёку отсюда" : "неподалёку " + heading + " отсюда",
                    _ => @"(?!)"
                };
                position = " " + position;
            }
            string lead = @"\A" + report + "(?:" + statusPattern + ")" + position + @"\z";
            const string courtesyWord = "(?:well|aye|ah|alas|friend|sir|madam)";
            string side = russian ? @"\A(?:да|ну|увы|с тех пор многое могло измениться|таковы последние вести)\z"
                : @"\A(?:" + courtesyWord + "(?: " + courtesyWord + @")?|they may have moved on|they might have moved on|things may have changed since|that s all i know|i can t be sure)\z";
            var sentences = Regex.Split(reply, @"[.!?…]+").Select(LocalSightingInquiry.Normalize)
                .Where(clause => clause.Length > 0).ToList();
            return sentences.Count(clause => Regex.IsMatch(clause, lead)) == 1
                && sentences.All(clause => Regex.IsMatch(clause, lead) || Regex.IsMatch(clause, side)) ? reply.Trim() : "";
        }

        private static readonly Dictionary<string, string[]> LocalSightingStatuses = new(StringComparer.Ordinal)
        {
            ["leading_party"] = new[] { "leading a company", "командует отрядом" },
            ["with_party"] = new[] { "traveling with a company", "едет с отрядом" },
            ["leading_army"] = new[] { "commanding an army", "командует армией" },
            ["with_army"] = new[] { "traveling with an army", "едет с армией" },
            ["with_caravan"] = new[] { "traveling with a caravan", "едет с караваном" },
            ["in_settlement"] = new[] { "staying in a settlement", "остановился в поселении" },
            ["captive_settlement"] = new[] { "being held captive", "держат в плену" },
            ["captive_party"] = new[] { "under guard with a company", "держат под стражей при отряде" }
        };
        private static readonly string[] LocalSightingBearings = { "north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest" };
        private static readonly string[] RussianSightingBearings = { "к северу", "к северо-востоку", "к востоку", "к юго-востоку", "к югу", "к юго-западу", "к западу", "к северо-западу" };

        private static long ReadSightingAntecedent(string campaign, string hero, string unitId, string descriptor, long minute)
        {
            if (!Regex.IsMatch(unitId, @"\Aaccepted_[a-f0-9]{32}\z") || string.IsNullOrWhiteSpace(_playerActionGeneration))
                return -1;
            using var connection = ReignDatabase.OpenCampaignConnection(campaign);
            var row = DialogueStore.SelectConversationAcceptedUnits2(connection, TestDict("unit", unitId)).SingleOrDefault();
            if (ReadString(row, "restore_generation", "") != _playerActionGeneration) return -1;
            var accepted = TryParseStrictJsonObject(ReadString(row, "receipt_json", ""));
            var seal = ReadDictionary(accepted, "localSightingSeal");
            long first = ReadLong(seal, "firstMinute", -1);
            if (first < 0 || first > minute || minute - first >= 120
                || ReadString(seal, "descriptorHash", "") != descriptor) return -1;

            var sources = ReadStringList(accepted, "sourceIds").SelectMany(id =>
                DialogueStore.SelectConversationTurns6(connection, TestDict("id", id))).ToList();
            var last = sources.LastOrDefault(x => ReadString(x, "role", "") == "npc" && ReadString(x, "speaker_id", "") == hero);
            string session = ReadString(last, "session_id", "");
            if (session.Length == 0 || ReadString(last, "status", "") != "active") return -1;
            var latest = DialogueStore.SelectConversationTurns50(connection, TestDict("id", session)).LastOrDefault(x =>
                ReadString(x, "role", "") == "player" || ReadString(x, "speaker_id", "") == hero);
            return ReadString(latest, "turn_id", "") == ReadString(last, "turn_id", "") ? first : -1;
        }

        internal static string LocalSightingSpeech(Dictionary<string, object> payload, Dictionary<string, object> record,
            string question, string campaign, string hero, string player, int distance, out Dictionary<string, object> seal, string pickedSubject = "")
        {
            seal = null;
            bool ru = Regex.IsMatch(question, @"\b(?:где|видели|видел|видела|ищу|плену|кто|уверены)\b", RegexOptions.IgnoreCase);
            string turn = ReadFirstString(payload, "sceneTurnId", "turnId", "contributionId");
            string digest = LocalSightingInquiry.Digest(question);
            string unknown = ru ? "Свежих вестей у меня нет." : "I haven’t heard anything certain of late.";
            string clarify = ru ? "О ком именно речь?" : "Who do you mean? Can you give me a name or a clan?";
            bool followUp = LocalSightingInquiry.IsFollowUp(question);
            if (pickedSubject.Length > 0 && (followUp || !LocalSightingInquiry.IsPickerQuestion(question, ReadString(record, "name", ""))))
                return clarify;

            long minute = NobleReports.Minute(ReadDouble(payload, "worldDay", -1));
            if (record == null || turn.Length == 0 || minute < 0 || distance < 5
                || ReadInt(record, "version", -1) != LocalSightingInquiry.Version
                || ReadInt(record, "distance", -1) != distance
                || ReadLong(record, "sampleMinute", -1) != minute
                || ReadString(record, "observerId", "") != hero || ReadString(record, "campaignId", "") != campaign
                || ReadString(record, "timelineId", "") != ContinuityTimeline(payload)
                || ReadString(record, "sceneTurnId", "") != turn || ReadString(record, "questionDigest", "") != digest)
                return followUp ? clarify : unknown;

            string result = ReadString(record, "result", "");
            var keys = new HashSet<string>(new[] { "observerId", "campaignId", "version", "distance", "sampleMinute",
                "questionDigest", "timelineId", "sceneTurnId", "result" }, StringComparer.Ordinal);
            if (result == "unclear") return keys.SetEquals(record.Keys) ? clarify : unknown;
            if (result == "unknown") return unknown;
            if (followUp) keys.Add("antecedentReceiptId");
            keys.UnionWith(new[] { "subjectId", "witnessKey", "name" });
            if (result == "partial" || result == "precise") keys.Add("status");
            if (result == "precise")
            {
                keys.Add("relation");
                if (record.ContainsKey("landmark")) keys.Add("landmark");
                if (record.ContainsKey("bearing")) keys.Add("bearing");
            }
            if (!keys.SetEquals(record.Keys)) return unknown;
            string name = ReadString(record, "name", "");
            string subject = ReadString(record, "subjectId", "");
            string witness = ReadString(record, "witnessKey", "");
            if (!LocalSightingInquiry.IsSafeLabel(name) || !followUp && !LocalSightingInquiry.Mentions(question, name)
                || !LocalSightingInquiry.IsKey(subject) || !LocalSightingInquiry.IsKey(witness)
                || subject == player || subject == hero || pickedSubject.Length > 0 && pickedSubject != subject) return unknown;
            string descriptor = LocalSightingInquiry.Digest(Json.Serialize(new[] { campaign, ContinuityTimeline(payload),
                ReadFirstString(payload, "conversationSessionId", "sessionId", "conversationId"), hero, player,
                ReadBool(payload, "privatePlayerInputForSpeaker", false) ? "private" : "public",
                subject, witness, name, result, ReadString(record, "status", ""), ReadString(record, "relation", ""),
                ReadString(record, "landmark", ""), ReadString(record, "bearing", "") }));
            long firstMinute = followUp
                ? ReadSightingAntecedent(campaign, hero, ReadString(record, "antecedentReceiptId", ""), descriptor, minute)
                : minute;
            if (firstMinute < 0) return clarify;
            int draw = LocalSightingInquiry.Draw(campaign, witness, subject, firstMinute);
            Dictionary<string, object> accepted = TestDict("descriptorHash", descriptor, "firstMinute", firstMinute);
            if (result == "present")
            {
                if (followUp) return clarify;
                seal = accepted;
                return ru ? "Да вот же, прямо здесь." : "Why, they’re standing right here with us.";
            }
            if (result == "familiar" && draw == 0)
            {
                seal = accepted;
                return ru ? "Имя знакомое. Больше ничего сказать не могу." :
                    "I’ve heard the name around here. Couldn’t tell you more.";
            }
            if (!LocalSightingStatuses.TryGetValue(ReadString(record, "status", ""), out var status)) return unknown;
            string description = ru ? "Слыхал, что " + (status[1].StartsWith("держат") ? "этого человека " : "этот человек ") + status[1]
                : "Last I heard, they were " + status[0];
            if (result == "partial" && draw == 1)
            {
                seal = accepted;
                return description + ".";
            }
            if (result != "precise" || draw != 2) return unknown;

            string relation = ReadString(record, "relation", "");
            string landmark = ReadString(record, "landmark", "");
            string bearing = ReadString(record, "bearing", "");
            int direction = Array.IndexOf(LocalSightingBearings, bearing);
            if (record.ContainsKey("bearing") && direction < 0) return unknown;
            string heading = direction < 0 ? "" : ru ? RussianSightingBearings[direction] : LocalSightingBearings[direction];
            if (relation == "encounter")
            {
                if (record.ContainsKey("landmark")) return unknown;
                seal = accepted;
                return description + (ru
                    ? heading.Length > 0 ? ", неподалёку " + heading + " отсюда. С тех пор многое могло измениться." : ", неподалёку отсюда. С тех пор многое могло измениться."
                    : heading.Length > 0 ? ", a short ride " + heading + " of here. Things may have changed since." : ", close to where we stand. Things may have changed since.");
            }
            if (!LocalSightingInquiry.IsSafeLabel(landmark)) return unknown;
            string place = relation switch
            {
                "in" when heading.Length == 0 => ru ? "в поселении " + landmark : "in " + landmark,
                "outside" => heading.Length == 0 ? (ru ? "у ворот поселения " : "just outside ") + landmark
                    : ru ? "у ворот " + heading + " от поселения " + landmark : "just outside " + landmark + ", to the " + heading,
                "near" => heading.Length == 0 ? (ru ? "около " : "near ") + landmark
                    : ru ? "недалеко " + heading + " от " + landmark : "a little " + heading + " of " + landmark,
                "short_ride" when heading.Length > 0 => ru ? "в недолгой поездке " + heading + " от " + landmark : "a short ride " + heading + " of " + landmark,
                _ => ""
            };
            if (place.Length == 0) return unknown;
            seal = accepted;
            return description + ", " + place +
                (ru ? ". Таковы последние вести." : ". Things may have changed since.");
        }
    }
}
