using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        internal const string ChatViewVersion = "reign-chat-view-v1";

        internal static void EnsureChatViewSchema(ReignDbConnection connection)
        {
            DialogueSchema.CreateChatViewFrames(connection);
            PortraitsService.EnsureChatViewWardrobeSchema(connection);
        }

        // Called inside the accepted-source transaction. No providers, files, or game effects.
        private static void StoreChatViewFrame(ReignDbConnection connection, string turn, string session,
            string exchange, Dictionary<string, object> request)
        {
            var people = ReadDictionaryList(request, "sceneParticipants");
            if (people.Count == 0) return; // Historical rows without a reliable snapshot cannot invent one.
            var actors = people.Select(p => TestDict("id", CampaignFileService.CharacterIdFrom(p), "name", ReadString(p, "name", ""),
                "age", p.ContainsKey("age") ? (object)ReadDouble(p, "age", 0) : null,
                "isChild", p.ContainsKey("isChild") ? (object)ReadBool(p, "isChild", false) : null,
                "appearance", ReadDictionary(p, "appearance"),
                "clothing", ReadString(p, "travelClothingDescription", ""),
                "location", ReadString(p, "nativeLocationDescription", ""))).ToList();
            if (actors.Count > 32 || actors.Any(p => ReadString(p, "id", "").Length == 0)) return;
            var expected = ReadStringList(request, "activeHeroIds");
            if (expected.Count == 0)
            {
                string npc = ReadFirstString(request, "speakerHeroStringId", "heroStringId", "npcId");
                if (npc.Length == 0) npc = CampaignFileService.CharacterIdFrom(ReadDictionary(request, "hero") ?? new Dictionary<string, object>());
                if (npc.Length > 0) expected.Add(npc);
            }
            var frame = TestDict("actors", actors, "expectedNpcIds", expected,
                "scene", ReadString(request, "sceneContext", ""), "locationId", ReadFirstString(request, "locationId", "settlementId"),
                "sceneInterface", ReadString(request, "sceneInterface", ""), "room", ReadString(request, "castleRoomName", ""),
                "wardrobeScene", PortraitsService.ChatViewWardrobeSceneKey(request));
            string json = Json.Serialize(frame);
            if (json.Length > 65536) return;
            DialogueStore.InsertOrIgnoreChatViewFrames(connection, TestDict("turn", turn, "session", session,
                "exchange", exchange, "timeline", ContinuityTimeline(request), "frame", json));
        }

        internal static Dictionary<string, object> ChatViewScope(ReignDbConnection connection, Dictionary<string, object> payload)
        {
            string session = ReadString(payload, "sessionId", ""), player = ReadString(payload, "playerId", "");
            string timeline = ReadString(payload, "timelineId", "");
            if (session.Length == 0 || player.Length == 0 || timeline.Length == 0)
                throw new InvalidOperationException("A current conversation, player and timeline are required.");
            var scope = DialogueStore.SelectConversationSessions(connection, TestDict("session", session, "player", player)).SingleOrDefault();
            if (scope == null) throw new InvalidOperationException("This conversation does not belong to the current player.");
            string channel = ReadString(scope, "channel", "");
            if (channel == "correspondence" || channel == "social_event" || channel == "wilderness_event")
                throw new InvalidOperationException("View is available in individual and party chat.");
            return scope;
        }

        internal static List<Dictionary<string, object>> ReadChatViewWindow(ReignDbConnection connection, Dictionary<string, object> payload)
        {
            var scope = ChatViewScope(connection, payload);
            string session = ReadString(payload, "sessionId", ""), timeline = ReadString(payload, "timelineId", "");
            string player = ReadString(payload, "playerId", "");
            var access = new DialogueService.KnowledgeAccessContext { NpcId = player, TimelineId = timeline,
                WorldDay = ReadDouble(payload, "worldDay", double.MaxValue), AsOfAcceptedSequence = long.MaxValue, AsOfTimestamp = long.MaxValue };
            string through = ReadString(payload, "throughExchangeId", "");
            if (string.IsNullOrWhiteSpace(through))
                throw new InvalidOperationException("View needs a completed exchange at the click. Wait for a reply and try again.");
            var prefix = DialogueStore.SelectChatViewSession(connection, TestDict("session", session, "exchange", through));
            if (prefix.Count > 4096)
                throw new InvalidOperationException("This session exceeds View's 4096-turn safety limit. No partial scene was submitted.");
            var turns = prefix.Where(t => TextListFromJson(ReadString(t, "participants_json", "")).Contains(player, StringComparer.OrdinalIgnoreCase)
                && MemoryTimeVisible(t, access, connection)).ToList();
            var replies = turns.Where(t => ReadString(t, "exchange_id", "") == through && ReadString(t, "role", "") == "npc").ToList();
            if (replies.Count == 0 || replies.Last() != prefix.Last())
                throw new InvalidOperationException("The clicked reply is no longer visible in this conversation.");
            // A Wait or opening can have only NPC rows. The planned speakers are a
            // subset of the roster, so verify the displayed replies, not every attendee.
            foreach (var reply in replies)
            {
                var frame = TryParseJsonObject(ReadString(reply, "frame_json", ""));
                var present = ReadDictionaryList(frame, "actors").Select(a => ReadString(a, "id", "")).ToList();
                if (!present.Contains(player) || !present.Contains(ReadString(reply, "speaker_id", "")))
                    throw new InvalidOperationException("View requires the player and speaker in the accepted historical frame.");
            }
            bool legacySingle = ReadString(scope, "channel", "") != "party_chat" ||
                ReadStringList(TryParseJsonObject(ReadString(replies[0], "frame_json", "")), "expectedNpcIds").Count == 1;
            if (replies.Count != ReadInt(payload, "throughNpcCount", legacySingle ? 1 : -1))
                throw new InvalidOperationException("The visible replies changed or the group click boundary is missing. Refresh the chat and use View again.");
            var originals = ChatViewOriginals(connection, turns, session, player);
            var rows = new List<Dictionary<string, object>>();
            foreach (var turn in turns)
            {
                // Include context such as a visible NPC opening even when it could not
                // anchor an image on its own. Never substitute the current roster.
                var frame = TryParseJsonObject(ReadString(turn, "frame_json", ""));
                if (ReadDictionaryList(frame, "actors").Count == 0)
                    throw new InvalidOperationException("View cannot reconstruct the entire session because a historical scene snapshot is missing.");
                if (ReadString(turn, "role", "") == "player" && ReadString(turn, "speaker_id", "") != player)
                    throw new InvalidDataException("View found an inconsistent player identity.");
                var line = ChatViewLine(turn, frame, ReadChatViewSourceText(connection, turn, player, access, originals));
                line["frameHash"] = PromptHash(ReadString(turn, "frame_json", ""));
                rows.Add(line);
            }
            if (Json.Serialize(rows).Length > 4 * 1024 * 1024)
                throw new InvalidOperationException("The full session exceeds View's 4,194,304-character snapshot limit. Nothing was truncated or submitted.");
            return rows;
        }

        private static Dictionary<string, object> ChatViewLine(Dictionary<string, object> turn, Dictionary<string, object> frame, string text) =>
            TestDict("turnId", ReadString(turn, "turn_id", ""), "exchangeId", ReadString(turn, "exchange_id", ""),
                "role", ReadString(turn, "role", ""), "speakerId", ReadString(turn, "speaker_id", ""),
                "speaker", ReadString(turn, "speaker_name", ""), "text", text, "frame", frame,
                "sourceHash", PromptHash(text), "turnOrder", ReadInt(turn, "turn_order", 0), "worldDay", ReadDouble(turn, "world_day", 0));

        private static Dictionary<string, Dictionary<string, object>> ChatViewOriginals(ReignDbConnection connection,
            List<Dictionary<string, object>> turns, string session, string player) =>
            DialogueStore.SelectChatViewOriginals(connection, session, player, turns
                .Where(t => ReadString(t, "role", "") == "player")
                .Select(t => ReadString(TryParseJsonObject(ReadString(t, "payload_json", "{}")), "inputSourceId", ""))
                .Where(id => id.Length > 0).Distinct(StringComparer.Ordinal))
                .ToDictionary(t => ReadString(t, "turn_id", ""), StringComparer.Ordinal);

        private static string ReadChatViewSourceText(ReignDbConnection connection, Dictionary<string, object> source,
            string player, KnowledgeAccessContext access, Dictionary<string, Dictionary<string, object>> originals = null)
        {
            string text = ReadString(source, "text", "");
            if (ReadString(source, "role", "") != "player") return text;
            string originalId = ReadString(TryParseJsonObject(ReadString(source, "payload_json", "{}")), "inputSourceId", "");
            if (originalId.Length == 0) return text;
            var original = originals == null
                ? DialogueStore.SelectConversationTurns4(connection, TestDict("id", originalId, "player", player)).SingleOrDefault()
                : originals.GetValueOrDefault(originalId);
            if (original == null || ReadString(original, "session_id", "") != ReadString(source, "session_id", "")
                || ReadString(original, "exchange_id", "") != ReadString(source, "exchange_id", "")
                || !TextListFromJson(ReadString(original, "participants_json", "")).Contains(player, StringComparer.OrdinalIgnoreCase)
                || !MemoryTimeVisible(original, access, connection))
                throw new InvalidDataException("The original player input is unavailable in this timeline.");
            OriginalConversationSourceIntegrity(original);
            return ReadString(original, "text", "");
        }

        // Keep the exact messages in process. Diagnostics and preflight warnings
        // need only their digest, never another copy of the session transcript.
        internal static PromptEnvelope ChatViewSessionEnvelope(string instructions, string data)
        {
            var envelope = BuildSimplePromptEnvelope("chat_view", "chat_view", instructions, data);
            envelope.Diagnostics["conversationMessageStructure"] = TestDict("schema", "chat-view-session-messages-v1",
                "serializedMessagesHash", PromptHash(Json.Serialize(envelope.Messages)));
            ConversationStructureReceipts.Add(envelope.Diagnostics, new ConversationStructureReceipt {
                Messages = envelope.Messages.Select(m => new Dictionary<string, object>(m)).ToList(),
                CanonicalTranscript = "", Exchanges = new()
            });
            // Provisional only. The writer preflight re-resolves the actual provider
            // route, capacity, settings and reply reserve after adapter serialization.
            FinalizeContinuityPromptBudget(envelope, TestDict(), WriterCapacity(TestDict("outputFits", true)));
            return envelope;
        }

        internal static Dictionary<string, object> FindChatViewMoment(List<Dictionary<string, object>> window, string selectedId)
        {
            if (selectedId.Length == 0) return null;
            var matches = window.Where(t => ReadString(t, "turnId", "") == selectedId).Take(2).ToList();
            if (matches.Count != 1) return null;
            var selected = matches[0];
            string role = ReadString(selected, "role", "");
            if (role == "npc") return selected;
            string exchange = ReadString(selected, "exchangeId", "");
            return role == "player" && exchange.Length > 0 && window.Any(t => ReadString(t, "exchangeId", "") == exchange
                && ReadString(t, "role", "") == "npc") ? selected : null;
        }

        internal static bool ChatViewJobVisible(ReignDbConnection connection, Dictionary<string, object> job, Dictionary<string, object> request)
        {
            if (job == null || ReadString(job, "playerId", "") != ReadString(request, "playerId", "")) return false;
            var window = ReadDictionaryList(ReadDictionary(job, "identity"), "window");
            if (ReadDictionary(job, "identity")?.ContainsKey("sessionContract") == true)
                return ChatViewSessionVisible(connection, job, request, window);
            string selectedId = ReadString(ReadDictionary(job, "scene"), "selectedTurnId", "");
            if (selectedId.Length == 0) selectedId = ReadString(window.LastOrDefault(), "turnId", "");
            var frozen = FindChatViewMoment(window, selectedId);
            if (frozen == null) return false;
            var source = DialogueStore.SelectConversationTurns5(connection, TestDict("id", selectedId)).SingleOrDefault();
            string player = ReadString(request, "playerId", "");
            var access = new KnowledgeAccessContext { NpcId = player, TimelineId = ReadString(request, "timelineId", ""),
                WorldDay = ReadDouble(request, "worldDay", double.MaxValue), AsOfAcceptedSequence = long.MaxValue, AsOfTimestamp = long.MaxValue };
            string role = ReadString(frozen, "role", "");
            if (source == null || ReadString(source, "session_id", "") != ReadString(job, "sessionId", "")
                || ReadString(source, "exchange_id", "") != ReadString(frozen, "exchangeId", "")
                || ReadString(source, "role", "") != role || (role == "player" && ReadString(source, "speaker_id", "") != player)
                || !TextListFromJson(ReadString(source, "participants_json", "[]")).Contains(player, StringComparer.OrdinalIgnoreCase)
                || !MemoryTimeVisible(source, access, connection)) return false;
            try { return PromptHash(ReadChatViewSourceText(connection, source, player, access)) == ReadString(frozen, "sourceHash", ""); }
            catch (InvalidDataException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        // The whole prefix can contribute to the picture. Compare accepted sources
        // in two bounded queries without loading portraits or rebuilding a prompt.
        private static bool ChatViewSessionVisible(ReignDbConnection connection, Dictionary<string, object> job,
            Dictionary<string, object> request, List<Dictionary<string, object>> frozen)
        {
            string session = ReadString(job, "sessionId", ""), player = ReadString(request, "playerId", "");
            if (frozen.Count == 0 || player != ReadString(job, "playerId", "")
                || ReadString(ReadDictionary(job, "identity"), "sessionContract", "") != PortraitsService.ChatViewSessionContract) return false;
            var access = new KnowledgeAccessContext { NpcId = player, TimelineId = ReadString(request, "timelineId", ""),
                WorldDay = ReadDouble(request, "worldDay", double.MaxValue), AsOfAcceptedSequence = long.MaxValue, AsOfTimestamp = long.MaxValue };
            var prefix = DialogueStore.SelectChatViewSession(connection, TestDict("session", session, "exchange", ReadString(job, "anchorExchangeId", "")));
            if (prefix.Count > 4096) return false;
            var turns = prefix.Where(t => TextListFromJson(ReadString(t, "participants_json", "")).Contains(player, StringComparer.OrdinalIgnoreCase)
                && MemoryTimeVisible(t, access, connection)).ToList();
            if (turns.Count != frozen.Count) return false;
            var originals = ChatViewOriginals(connection, turns, session, player);
            try
            {
                for (int i = 0; i < turns.Count; i++)
                {
                    var t = turns[i]; var f = frozen[i];
                    if (ReadString(t, "turn_id", "") != ReadString(f, "turnId", "")
                        || ReadString(t, "exchange_id", "") != ReadString(f, "exchangeId", "")
                        || ReadString(t, "role", "") != ReadString(f, "role", "")
                        || ReadString(t, "speaker_id", "") != ReadString(f, "speakerId", "")
                        || ReadString(t, "speaker_name", "") != ReadString(f, "speaker", "")
                        || PromptHash(ReadString(t, "frame_json", "")) != ReadString(f, "frameHash", "")
                        || ReadChatViewSourceText(connection, t, player, access, originals) != ReadString(f, "text", "")) return false;
                }
                return true;
            }
            catch (InvalidDataException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        internal static List<Dictionary<string, object>> ChatViewCompleteExchange(List<Dictionary<string, object>> turns, string player)
        {
            var empty = new List<Dictionary<string, object>>();
            var source = turns.FirstOrDefault(t => ReadString(t, "role", "") == "player"
                && ReadString(t, "speaker_id", "") == player && !string.IsNullOrWhiteSpace(ReadString(t, "text", "")));
            var npcs = turns.Where(t => ReadString(t, "role", "") == "npc").ToList();
            if (source == null || npcs.Count == 0) return empty;
            var frame = TryParseJsonObject(ReadString(source, "frame_json", ""));
            if (frame == null || ReadDictionaryList(frame, "actors").Count == 0) return empty;
            var expected = ReadStringList(frame, "expectedNpcIds");
            if (expected.Count == 0 || expected.Any(id => !npcs.Any(t => ReadString(t, "speaker_id", "") == id))) return empty;
            return new[] { source }.Concat(npcs).Select(t => ChatViewLine(t,
                TryParseJsonObject(ReadString(t, "frame_json", "{}")) ?? frame, ReadString(t, "text", ""))).ToList();
        }
    }
}
