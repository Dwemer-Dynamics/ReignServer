using System.Globalization;

namespace ReignBetaServer
{
    internal static partial class DialogueService
    {
        private static string ConversationReplyLengthInstruction(int limit, bool partyPlayerExchange = false) => limit <= 0 ? "" :
            "\n\nNPC reply length: Use at most " + limit.ToString(CultureInfo.InvariantCulture)
            + (partyPlayerExchange
                ? " characters for visible speech and action. A simple acknowledgment takes at most one short spoken sentence. Fill the other fields as instructed."
                : " characters for the visible reply field, including any narrated gestures. Answer directly in complete sentences. "
                    + "Put the direct answer and any applicable action terms or conditions first. Fill the other response fields as instructed.");
    }
}
