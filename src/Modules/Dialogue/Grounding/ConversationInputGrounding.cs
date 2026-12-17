using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        internal const string ConversationInputSchema = "reign-conversation-input-v1";

        internal static AcceptedPlayerInputSource CapturePlayerInput(Dictionary<string, object> payload)
        {
            if (payload == null) return null;
            if (!PlayerInputSources.TryGetValue(payload, out var source))
            {
                source = new AcceptedPlayerInputSource { Original = ReadFirstString(payload, "playerText", "text", "message"),
                    PrivateFocusId = ResolvePlayerPrivateFocus(payload) };
                PlayerInputSources.Add(payload, source);
            }
            return source;
        }

        internal static string OriginalPlayerInput(Dictionary<string, object> payload) =>
            CapturePlayerInput(payload)?.Original ?? "";

        internal static void EnsureConversationInputSchema(ReignDbConnection connection)
        {
            DialogueSchema.CreateConversationInputReceipts(connection);
        }

        // Admission is a separate, durable transaction BEFORE interpretation or generation.
        // Acceptance may roll back without erasing what the player actually submitted.
        internal static Dictionary<string, object> AdmitConversationInput(string campaign,
            Dictionary<string, object> payload, string generation, string observer = "")
        {
            var source = CapturePlayerInput(payload);
            if (source == null || string.IsNullOrWhiteSpace(source.Original))
                return TestDict("status", "no_player_contribution", "persisted", false);
            string player = ReadFirstString(payload, "playerHeroStringId", "mainHeroStringId", "playerId");
            if (player.Length == 0) throw new InvalidOperationException("The original message requires a player identity before generation.");
            string contribution = FirstNonEmpty(ReadFirstString(payload, "contributionId", "sceneTurnId", "turnId", "requestId"), OperationsService.EnsureCorrelationId(payload));
            string session = ReadFirstString(payload, "conversationSessionId", "sessionId", "conversationId");
            if (session.Length == 0)
            {
                // Admission never closes an unrelated conversation or runs its summary.
                session = "input_session_" + PromptHash(campaign + "|" + ContinuityTimeline(payload) + "|" + player + "|" + observer + "|" + contribution);
                payload["conversationSessionId"] = session;
            }
            // A group submission can be accepted into several observer sessions.
            // Its original and interpretation belong to the contribution, not a speaker.
            string inputId = "input_" + PromptHash(campaign + "|" + ContinuityTimeline(payload) + "|" + player + "|" + contribution);
            string sourceId = "input_source_" + inputId.Substring(6);
            string hash = ConversationExactTextHash(source.Original);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var connection = ReignDatabase.OpenCampaignConnection(campaign);
            EnsureConversationInputSchema(connection);
            using var transaction = connection.BeginTransaction();
            LockConversationSourcePublication(connection, "input:" + inputId);
            string currentGeneration = ReadString(ReadMemoryPrecisionState(connection), "restore_generation", "");
            if (generation.Length > 0 && currentGeneration != generation)
                throw new InvalidOperationException("The campaign changed before the original message could be saved.");
            DialogueStore.InsertOrIgnoreConversationSessions4(connection, TestDict("session", session, "campaign", campaign, "npc", observer, "player", player,
                    "channel", ReadString(payload, "channel", "in_person"), "now", now, "day", ReadDouble(payload, "worldDay", 0d),
                    "location", ReadFirstString(payload, "locationId", "currentSettlementId"),
                    "audience", Json.Serialize(DialogueService.MergeStringLists(ReadStringList(payload, "participants"), new[] { player, observer })),
                    "payload", SerializeConversationTurnStoragePayload(payload)));
            var sessionRow = DialogueStore.SelectConversationSessions7(connection, TestDict("session", session)).Single();
            string sessionTimeline = ReadString(TryParseJsonObject(ReadString(sessionRow, "payload_json", "{}")), "timelineId", "");
            if (ReadString(sessionRow, "player_id", "") != player || sessionTimeline.Length > 0 && sessionTimeline != ContinuityTimeline(payload))
                throw new InvalidOperationException("The contribution belongs to a different player or timeline.");
            var existing = DialogueStore.SelectConversationInputReceipts2(connection, TestDict("id", inputId)).SingleOrDefault();
            if (existing != null && (ReadString(existing, "source_hash", "") != hash
                || ReadString(existing, "restore_generation", "") != currentGeneration))
                throw new InvalidOperationException("This contribution ID belongs to different text or a previous save. The original was preserved.");
            source.SourceId = sourceId;
            source.InputId = inputId;
            source.Generation = currentGeneration;
            PreservePlayerInputSource(connection, payload, session, contribution, contribution, player,
                ReadString(payload, "playerName", "Player"), ReadDouble(payload, "worldDay", 0d), now,
                ReadFirstString(payload, "locationId", "currentSettlementId", "settlementId"));
            DialogueStore.InsertOrIgnoreConversationInputReceipts(connection, TestDict("id", inputId, "timeline", ContinuityTimeline(payload), "session", session, "player", player,
                    "source", sourceId, "hash", hash, "generation", currentGeneration, "now", now));
            var original = DialogueStore.SelectConversationTurns46(connection, TestDict("id", sourceId)).SingleOrDefault();
            if (original == null || ReadString(original, "text", "") != source.Original)
                throw new InvalidOperationException("The saved original message failed its exact-content check.");
            transaction.Commit();
            source.Receipt = TestDict("schema", ConversationInputSchema, "contributionId", contribution,
                "inputId", inputId, "sourceId", sourceId, "sourceHash", hash, "persisted", true,
                "status", ReadString(existing, "status", "received"));
            payload["inputSourceId"] = sourceId;
            payload["contributionId"] = contribution;
            payload["sceneTurnId"] = contribution;
            // Only references, never the unprojected original, enter writer-bound dictionaries.
            payload["inputReceipt"] = source.Receipt;
            return source.Receipt;
        }

        internal static string ConversationExactTextHash(string text)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""))).Replace("-", "").ToLowerInvariant();
        }

        internal static Dictionary<string, object> ReadConversationInputReplay(string campaign,
            Dictionary<string, object> payload, string observer)
        {
            var source = CapturePlayerInput(payload);
            if (source == null || source.InputId.Length == 0 || observer.Length == 0) return null;
            using var connection = ReignDatabase.OpenCampaignConnection(campaign);
            EnsureConversationInputSchema(connection);
            if (ReadString(ReadMemoryPrecisionState(connection), "restore_generation", "") != source.Generation)
                throw new InvalidOperationException("The save changed before this reply could be replayed.");
            var row = DialogueStore.SelectConversationInputReceipts3(connection, TestDict("id", source.InputId)).SingleOrDefault();
            if (ReadString(row, "restore_generation", "") != source.Generation) return null;
            var responses = TryParseJsonObject(ReadString(row, "response_json", "{}"));
            var response = ReadDictionary(responses, observer);
            if (response == null || !ReadBool(response, "ok", false)) return null;
            response = CloneDictionary(response);
            response["idempotentReplay"] = true;
            response["inputReceipt"] = source.Receipt;
            if (payload.TryGetValue("conversationGrounding", out var grounding)) response["conversationGrounding"] = grounding;
            return response;
        }

        private static void CompleteConversationInputDelivery(string campaign, Dictionary<string, object> payload,
            string observer, Dictionary<string, object> response)
        {
            var source = CapturePlayerInput(payload);
            if (source == null || source.InputId.Length == 0 || response == null) return;
            response["inputReceipt"] = source.Receipt;
            if (payload.TryGetValue("conversationGrounding", out var grounding)) response["conversationGrounding"] = grounding;
            using var connection = ReignDatabase.OpenCampaignConnection(campaign);
            using var transaction = connection.BeginTransaction();
            LockConversationSourcePublication(connection, "input:" + source.InputId);
            string currentGeneration = ReadString(ReadMemoryPrecisionState(connection), "restore_generation", "");
            var row = DialogueStore.SelectConversationInputReceipts3(connection, TestDict("id", source.InputId)).SingleOrDefault();
            if (ReadString(row, "restore_generation", "") != source.Generation || currentGeneration != source.Generation)
                throw new InvalidOperationException("The save changed before the message delivery receipt could be committed.");
            var responses = TryParseJsonObject(ReadString(row, "response_json", "{}"));
            if (ReadBool(response, "ok", false) && observer.Length > 0)
            {
                var replay = CloneDictionary(response);
                // Full provider drafts/prompts have their own private diagnostics store.
                foreach (string key in new[] { "llm", "prompt", "messages", "promptEnvelope" }) replay.Remove(key);
                responses[observer] = replay;
            }
            DialogueStore.UpdateConversationInputReceipts2(connection, TestDict("responses", Json.Serialize(responses), "status", responses.Count > 0 ? "answered" : "unanswered",
                    "now", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "id", source.InputId, "generation", source.Generation));
            transaction.Commit();
        }

        internal static void BindAcceptedInputSource(ReignDbConnection connection, Dictionary<string, object> payload,
            string session, string exchange, IEnumerable<string> turnIds)
        {
            var captured = CapturePlayerInput(payload);
            if (captured == null || captured.SourceId.Length == 0) return;
            foreach (string id in turnIds ?? Enumerable.Empty<string>())
            {
                var row = DialogueStore.SelectConversationTurns47(connection, TestDict("id", id)).SingleOrDefault();
                if (row == null) continue;
                var metadata = TryParseJsonObject(ReadString(row, "payload_json", "{}"));
                metadata["inputSourceId"] = captured.SourceId;
                metadata["contributionId"] = ReadString(payload, "contributionId", "");
                if (ReadDictionary(payload, "conversationGrounding") is { } grounding)
                    // Public/whisper projections may share this source. Full audit
                    // quotations remain in the author receipt, never public metadata.
                    metadata["conversationGrounding"] = TestDict("schema", ReadString(grounding, "schema", ""),
                        "status", ReadString(grounding, "status", ""), "replyHash", ReadString(grounding, "replyHash", ""),
                        "originalSourceId", captured.SourceId,
                        "issueTypes", ReadDictionaryList(grounding, "issues").Select(i => ReadString(i, "type", "")).Distinct().ToList());
                DialogueStore.UpdateConversationTurns2(connection, TestDict("json", Json.Serialize(metadata), "id", id));
            }
        }

        private static void SaveConversationInputAcceptance(ReignDbConnection connection, AcceptedConversationUnit unit,
            Dictionary<string, object> exchange, Dictionary<string, object> accepted)
        {
            if (!PlayerInputSources.TryGetValue(unit.Payload, out var source) || source.InputId.Length == 0) return;
            // This minimal replay commits with the accepted source. If the process dies
            // before native-action publication or HTTP delivery, never regenerate the
            // already accepted NPC turn or claim that the later action batch executed.
            var replay = TestDict("ok", true, "reply", unit.Reply, "heroStringId", unit.Hero,
                "emotion", ReadString(unit.Parsed, "emotion", ""), "intent", ReadString(unit.Parsed, "intent", ""),
                "repairStatus", ReadDictionary(unit.Parsed, "repairStatus"), "inputReceipt", source.Receipt,
                "conversationExchange", TestDict("sessionId", ReadString(exchange, "sessionId", ""),
                    "exchangeId", ReadString(exchange, "exchangeId", ""), "turnIds", ReadStringList(exchange, "turnIds"), "acceptedUnit", accepted),
                "deliveryRecovery", TestDict("status", "accepted_response_recovered", "nativeActionPublication", "not_confirmed"));
            if (unit.TranscriptOnly)
            {
                replay["localSightingTranscriptOnly"] = true;
                if (unit.LocalSightingAcceptance != null) replay["localSightingAcceptance"] = unit.LocalSightingAcceptance;
                if (unit.PrivateWhisper) replay["privateAudienceHeroStringId"] = unit.Hero;
            }
            if (unit.GroupConversation || unit.EventType == "social_event_turn")
                replay["participation"] = WorldSimulationService.NormalizeSocialEventParticipation(unit.Parsed);
            DialogueStore.UpdateConversationInputReceipts3(connection, TestDict("observer", unit.Hero, "response", Json.Serialize(replay), "now", unit.Timestamp, "id", source.InputId, "generation", source.Generation));
        }
    }
}
