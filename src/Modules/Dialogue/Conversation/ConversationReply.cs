using System;
using System.Collections.Generic;
using System.Linq;
using static ReignServer.DialogueService;

namespace ReignServer
{
    internal static class ConversationReply
    {
        // Both chat routes must reject attribution errors before filtering feedback.
        // Keep rejection order stable for turn diagnostics and the action pipeline.
        internal static List<Dictionary<string, object>> FilterWrites(Dictionary<string, object> payload,
            string playerText, string heroId, string campaignId,
            ref List<Dictionary<string, object>> memoryWrites, ref List<Dictionary<string, object>> beliefWrites,
            ref List<Dictionary<string, object>> obligationWrites, ref List<Dictionary<string, object>> comprehensionWrites)
        {
            List<Dictionary<string, object>> roleWriteRejections = new List<Dictionary<string, object>>();
            memoryWrites = ActionPipelineService.FilterConversationRoleMisattributions(memoryWrites, payload, playerText, "memory", roleWriteRejections);
            beliefWrites = ActionPipelineService.FilterConversationRoleMisattributions(beliefWrites, payload, playerText, "belief", roleWriteRejections);
            obligationWrites = ActionPipelineService.FilterConversationRoleMisattributions(obligationWrites, payload, playerText, "obligation", roleWriteRejections);
            comprehensionWrites = ActionPipelineService.FilterConversationRoleMisattributions(comprehensionWrites, payload, playerText, "comprehension", roleWriteRejections);
            memoryWrites = DialogueService.FilterRoleplayFeedbackWrites(memoryWrites, "memory", roleWriteRejections, payload, heroId, campaignId);
            beliefWrites = DialogueService.FilterRoleplayFeedbackWrites(beliefWrites, "belief", roleWriteRejections, payload, heroId, campaignId);
            obligationWrites = DialogueService.FilterRoleplayFeedbackWrites(obligationWrites, "obligation", roleWriteRejections, payload, heroId, campaignId);
            comprehensionWrites = DialogueService.FilterRoleplayFeedbackWrites(comprehensionWrites, "comprehension", roleWriteRejections, payload, heroId, campaignId);
            return roleWriteRejections;
        }

        private static Dictionary<string, object> ReadSinglePassAnswer(Dictionary<string, object> result,
            out bool speechOnly, out bool ollamaSpeech)
        {
            string content = ReadString(result, "content", "");
            var parsed = TryParseStrictJsonObject(content);
            speechOnly = false;
            ollamaSpeech = false;
            if (parsed == null)
            {
                parsed = LlmProviderService.ReadOllamaSpeechFallback(result, content);
                ollamaSpeech = parsed != null;
                speechOnly = ollamaSpeech;
            }
            if (parsed == null)
            {
                var envelope = ConversationResponseService.ReadConversationResponseEnvelope(content);
                // Only a complete outer reply string is eligible. Never search
                // nested/private fields, broken strings or duplicate documents.
                if (envelope.Truncated && envelope.Error.Length == 0 && envelope.ReplyStart >= 0)
                {
                    parsed = TestDict("reply", ReadString(envelope.Fields, "reply", ""));
                    speechOnly = true; // Discard even complete effects before a truncated tail.
                }
            }
            return parsed;
        }

        private static string SinglePassVisibleText(Dictionary<string, object> parsed, bool letter) =>
            new[] { letter ? "body" : "reply", "response", "text", letter ? "letter" : "content" }
                .Select(key => parsed != null && parsed.TryGetValue(key, out var value) && value is string text ? text : "")
                .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? "";

        internal static bool HasCacheableDialogueReply(Dictionary<string, object> result)
        {
            var parsed = ReadSinglePassAnswer(result, out _, out _);
            string visible = SinglePassVisibleText(parsed, false);
            return HasRecallableConversationSpeech(visible)
                && !string.IsNullOrWhiteSpace(ConversationResponseService.SanitizeVisibleReply(visible));
        }

        internal static Dictionary<string, object> Prepare(Dictionary<string, object> result,
            string mode, out bool delimitedSpeechOnly, bool allowQuiet)
        {
            delimitedSpeechOnly = false;
            if (!ReadBool(result, "ok", false)) return EnsureConversationDelivery(result, allowQuiet);
            var response = CloneDictionary(result);
            var parsed = ReadSinglePassAnswer(result, out bool speechOnly, out bool ollamaSpeech);
            bool letter = mode.Contains("correspond", StringComparison.OrdinalIgnoreCase);
            string visible = SinglePassVisibleText(parsed, letter);
            bool quiet = parsed != null && allowQuiet && IsIntentionalConversationSilence(parsed);
            bool noLetter = letter && parsed != null && !ReadBool(parsed, "shouldReply", true) && string.IsNullOrWhiteSpace(visible);
            if (parsed == null || (!quiet && !noLetter && string.IsNullOrWhiteSpace(visible)))
            {
                response["ok"] = false;
                response["content"] = "";
                response["errorCode"] = "conversation_response_unavailable";
                response["error"] = "The character did not return a readable response. Your message can be retried.";
                return EnsureConversationDelivery(response, allowQuiet);
            }
            parsed[letter ? "body" : "reply"] = visible;
            var speechView = parsed;
            if (letter) { speechView = CloneDictionary(parsed); speechView["reply"] = visible; }
            response = ConversationResponseService.RejectProviderReservedSpeech(response, speechView);
            if (!ReadBool(response, "ok", false)) return EnsureConversationDelivery(response, allowQuiet);
            parsed = ConversationResponseService.CompleteConversationStructuredResponse(parsed, ActionPipelineService.NormalizeLookup(mode).Replace(' ', '_'), out var fields);
            // A copied stock example is documentation, never an executable command.
            // Keep valid commands, including mixed lists, in their original order.
            int discardedExamples = 0;
            if (parsed.TryGetValue("suggestedActions", out var suggestions) && suggestions is System.Collections.IList actions && actions.Count > 0)
            {
                var remaining = actions.Cast<object>().Where(a => a is not Dictionary<string, object> action
                    || ReadString(action, "command", "") != LegacyActionExample).ToList();
                discardedExamples = actions.Count - remaining.Count;
                if (discardedExamples > 0) parsed["suggestedActions"] = remaining;
            }
            // Missing consent stays missing. The independent action protocol checks
            // participants, proposal identity, terms, resources and replay receipts.
            response["content"] = Json.Serialize(parsed);
            response["conversationEffectsUnavailable"] = speechOnly;
            var delivery = TestDict("policy", "single_pass", "additionalProviderCalls", 0,
                "metadataDefaults", fields, "speechOnlyRecovery", speechOnly);
            delivery["providerContentChars"] = ReadString(result, "content", "").Length;
            delivery["visibleChars"] = visible.Length;
            if (discardedExamples > 0) delivery["discardedActionExamples"] = discardedExamples;
            if (ollamaSpeech) delivery["outputContract"] = OllamaDelimitedSpeechContract;
            response["conversationDelivery"] = delivery;
            response = letter ? response : EnsureConversationDelivery(response, allowQuiet);
            delimitedSpeechOnly = ollamaSpeech && ReadBool(response, "ok", false);
            return response;
        }
    }
}
