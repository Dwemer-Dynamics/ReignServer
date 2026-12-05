using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private static readonly Regex ReplySentenceEnd = new(
            @"(?:[。！？]+[""”’')\]*]*|(?:[!?…]+|(?<!\b(?:Mr|Ms|Dr|St|Jr|Sr))(?<!\bMrs)(?<!\b[A-Z])(?<!\.)\.(?!\.))[!?…]*[""”’')\]*]*(?=\s|$))",
            RegexOptions.CultureInvariant);

        private static readonly string[] ReplyNoticePrefixes = {
            ConversationResponseService.DialogueActionQueuedNoticePrefix,
            ConversationResponseService.DialogueActionFailureNotice,
            "[Bannerlord Reign:",
            "[Bannerlord Reign event action queued:",
            "[Bannerlord Reign prompt override ",
            "[Reign: Marriage agreed;",
            "[Reign: The marriage has not been confirmed"
        };

        private static string ConversationReplyLengthInstruction(int limit, bool partyPlayerExchange = false) => limit <= 0 ? "" :
            "\n\nNPC reply length: Use at most " + limit.ToString(CultureInfo.InvariantCulture)
            + (partyPlayerExchange
                ? " characters for visible speech and action. A simple acknowledgment takes at most one short spoken sentence. Fill the other fields as instructed."
                : " characters for the visible reply field, including any narrated gestures. Answer directly in complete sentences. "
                    + "Put the direct answer and any applicable action terms or conditions first. Fill the other response fields as instructed.");

        // Limit the prose before publication so the transcript and evidence hashes use
        // the delivered text. Route headers and engine notices are independent of NPC speech.
        internal static string LimitPublishedConversationReply(string reply, int limit, string displayPrefix = "")
        {
            if (limit <= 0 || string.IsNullOrWhiteSpace(reply) || reply.Length <= limit) return reply;
            int start = reply.StartsWith(displayPrefix, StringComparison.Ordinal) ? displayPrefix.Length : 0;
            int end = reply.Length;
            foreach (string prefix in ReplyNoticePrefixes)
            {
                if (reply.AsSpan(start).StartsWith(prefix, StringComparison.Ordinal)) return reply;
                int notice = reply.IndexOf("\n\n" + prefix, start, StringComparison.Ordinal);
                if (notice >= 0) end = Math.Min(end, notice);
            }
            string body = reply.Substring(start, end - start);
            string speech = ConversationSpeechForRecall(body);
            if (speech.Length == 0) return reply;
            end = start + speech.Length;
            int boundary = 0, priorBoundary = 0;
            for (int characters = 0; characters < limit && boundary < speech.Length; characters++)
            {
                priorBoundary = boundary;
                boundary += StringInfo.GetNextTextElementLength(speech.AsSpan(boundary));
            }
            if (boundary == speech.Length) return reply;

            int sentenceEnd = 0;
            foreach (Match match in ReplySentenceEnd.Matches(speech))
            {
                if (match.Index + match.Length > boundary) break;
                sentenceEnd = match.Index + match.Length;
            }
            if (sentenceEnd > 0)
                return reply[..start] + speech[..sentenceEnd] + reply[end..];

            if (limit == 1) return reply[..start] + speech[..boundary] + reply[end..];
            int wordEnd = priorBoundary;
            while (wordEnd > 0 && !char.IsWhiteSpace(speech[wordEnd])) wordEnd--;
            string opening = speech[..(wordEnd > 0 ? wordEnd : priorBoundary)].TrimEnd();
            return reply[..start] + opening + "…" + reply[end..];
        }
    }
}
