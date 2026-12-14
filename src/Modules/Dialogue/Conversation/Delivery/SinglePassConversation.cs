using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        // Only a server route can opt into this delivery policy. Serialized flags
        // from a client/model are never a receipt and never authorize an action.
        private sealed class SinglePassConversationReceipt { }
        private static readonly ConditionalWeakTable<Dictionary<string, object>, SinglePassConversationReceipt> SinglePassConversations = new();
        // Keyed by the actual HTTP payload. Never serialize the callback or use a
        // campaign-wide "current speaker" that could cross simultaneous requests.
        internal static readonly ConditionalWeakTable<Dictionary<string, object>, Action<string>> ConversationPreviews = new();

        // A later field can invalidate even a well-formed opening sentence.
        // Signal activity once and keep every model byte behind final validation.
        internal static Action<string> CreateSpeechPreview(Dictionary<string, object> payload)
        {
            if (!ConversationPreviews.TryGetValue(payload, out var send)) return null;
            bool started = false;
            return fragment =>
            {
                if (started || string.IsNullOrEmpty(fragment)) return;
                started = true;
                try { send("…"); }
                catch (System.IO.IOException) { } // A closed view cannot cancel final processing.
                catch (ObjectDisposedException) { }
            };
        }

        internal static bool IsSinglePassConversation(Dictionary<string, object> payload) =>
            payload != null && SinglePassConversations.TryGetValue(payload, out _);
        internal static void BeginSinglePassConversation(Dictionary<string, object> payload) =>
            SinglePassConversations.GetValue(payload, _ => new SinglePassConversationReceipt());

        internal static Dictionary<string, object> GenerateSinglePassConversation(Dictionary<string, object> request,
            Dictionary<string, object> payload, string mode, bool allowQuiet = false,
            Func<Dictionary<string, object>, Dictionary<string, object>> responder = null)
            => GenerateSinglePassConversation(request, payload, mode, out _, allowQuiet, responder);

        internal static Dictionary<string, object> GenerateSinglePassConversation(Dictionary<string, object> request,
            Dictionary<string, object> payload, string mode, out bool delimitedSpeechOnly, bool allowQuiet = false,
            Func<Dictionary<string, object>, Dictionary<string, object>> responder = null)
            => GenerateSinglePassConversation(request, payload, mode, null, out delimitedSpeechOnly, out _, allowQuiet, responder);

        internal static Dictionary<string, object> GenerateSinglePassConversation(Dictionary<string, object> request,
            Dictionary<string, object> payload, string mode, WorldSimulationService.PartyAgencySendOrigin sendOrigin,
            out bool delimitedSpeechOnly, out LlmProviderService.ServingProviderAttempt servingAttempt,
            bool allowQuiet = false, Func<Dictionary<string, object>, Dictionary<string, object>> responder = null,
            bool allowPreview = false)
        {
            BeginSinglePassConversation(payload);
            LlmProviderService.ServingProviderAttempt transport = null;
            bool observedSend = sendOrigin != null && (sendOrigin.Mode == "individual_chat" && mode == "dialogue"
                || sendOrigin.Mode == "party_chat" && mode == "party_chat");
            var raw = responder != null ? responder(request)
                : observedSend ? LlmProviderService.ChatWithPartyAgencyServingAttempt(request, out transport)
                : allowPreview && CreateSpeechPreview(payload) is { } preview
                    ? LlmProviderService.ChatWithDialoguePreview(request, preview)
                    : LlmProviderService.ChatWithLlm(request);
            var prepared = ConversationReply.Prepare(raw, mode, out delimitedSpeechOnly, allowQuiet);
            servingAttempt = ReadBool(prepared, "ok", false) ? transport : null;
            return prepared;
        }

        // Decode the one authored answer. No judge, rewrite, missing-metadata
        // model call or content-driven regeneration is dispatched here.
        private static Dictionary<string, object> PrepareSinglePassConversationResponse(Dictionary<string, object> result,
            string mode, bool allowQuiet = false)
            => ConversationReply.Prepare(result, mode, out _, allowQuiet);

        internal static bool HasCacheableDialogueReply(Dictionary<string, object> result) =>
            ConversationReply.HasCacheableDialogueReply(result);
    }
}
