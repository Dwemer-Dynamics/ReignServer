using System;
using System.Linq;

namespace Reign.Core.Contracts.Actions
{
    /// <summary>A plain-text composer with one attached, indivisible structured agreement.</summary>
    public sealed class ActionComposer
    {
        private string _attachedHash = "";
        public string Text { get; private set; } = "";
        private ActionAgreement? _draft;
        // Court, council and tavern senders also read Draft directly. Never
        // expose a mutated agreement whose visible span no longer matches.
        public ActionAgreement? Draft => HasValidAttachment ? _draft : null;
        public int ActionStart { get; private set; } = -1;
        public int ActionLength { get; private set; }
        public int Caret { get; private set; }
        public int SelectionStart { get; private set; }
        public int SelectionEnd { get; private set; }
        public int Version { get; private set; }

        public void Select(int caret, int start, int end)
        {
            Caret = Clamp(caret);
            SelectionStart = Clamp(Math.Min(start, end));
            SelectionEnd = Clamp(Math.Max(start, end));
        }

        public void Replace(int start, int length, string replacement)
        {
            if (start < 0 || length < 0 || start > Text.Length - length)
                throw new ArgumentOutOfRangeException(nameof(start));
            replacement = replacement ?? "";
            int end = start + length;
            if (_draft != null)
            {
                int actionEnd = ActionStart + ActionLength;
                bool touches = length == 0
                    ? start > ActionStart && start < actionEnd
                    : start < actionEnd && end > ActionStart;
                if (touches)
                {
                    start = Math.Min(start, ActionStart);
                    end = Math.Max(end, actionEnd);
                    Detach();
                }
                else if (end <= ActionStart)
                    ActionStart += replacement.Length - length;
            }
            Text = Text.Substring(0, start) + replacement + Text.Substring(end);
            Select(start + replacement.Length, start + replacement.Length, start + replacement.Length);
            Version++;
        }

        public void Insert(ActionAgreement agreement)
        {
            if (agreement == null || string.IsNullOrWhiteSpace(agreement.Sentence))
                throw new ArgumentException("An action sentence is required.", nameof(agreement));
            int start = _draft == null ? SelectionStart : ActionStart;
            int end = _draft == null ? SelectionEnd : ActionStart + ActionLength;
            Detach();
            string prefix = start > 0 && !char.IsWhiteSpace(Text[start - 1]) ? " " : "";
            string suffix = end < Text.Length && !char.IsWhiteSpace(Text[end]) ? " " : "";
            string sentence = PlayerSentence(agreement);
            Replace(start, end - start, prefix + sentence + suffix);
            _draft = agreement;
            ActionStart = start + prefix.Length;
            ActionLength = sentence.Length;
            _attachedHash = agreement.TermsHash();
        }

        // Programmatic replacements are deliberate resets. Native edits use exact ranges;
        // searching for an equal sentence could cancel or move the wrong occurrence.
        public void SetText(string text)
        {
            text = text ?? "";
            if (text == Text) return;
            Detach();
            Text = text;
            Select(text.Length, text.Length, text.Length);
            Version++;
        }

        // Reconstruct the same clause boundaries as Sentence. Only replace
        // known openings. Signed text, names and the binding details stay intact.
        public static string ReviewedTerms(ActionAgreement agreement) =>
            agreement.Origin != ActionOrigin.Conversation ? agreement.Sentence :
                string.Join(" ", agreement.Clauses.Select((c, i) =>
                    ReignActionLanguage.ReviewTerm(c, c.ActorId == agreement.PlayerId, i)).Where(t => t.Length > 0)) + ".";

        // Keep the reply inside the protected span so removing assent detaches it.
        public static string PlayerSentence(ActionAgreement agreement)
        {
            string sentence = ReviewedTerms(agreement);
            if (agreement.Origin != ActionOrigin.Conversation || agreement.NpcId.Length == 0
                || agreement.ProposerId != agreement.NpcId || agreement.Clauses.Count == 0) return sentence;
            bool accepting = agreement.NpcAcceptedHash.Length != 0 && agreement.NpcAcceptedHash == agreement.TermsHash();
            bool revising = agreement.NpcAcceptedHash.Length == 0 && agreement.Revision > 1;
            if (!accepting && !revising) return sentence;
            bool playerActs = agreement.Clauses[0].ActorId == agreement.PlayerId;
            string opening = ReignActionLanguage.Subject(playerActs, 0);
            if (sentence.StartsWith(opening, StringComparison.Ordinal))
            {
                string terms = sentence.Substring(opening.Length);
                if (accepting) return (playerActs ? "Agreed. I'll " : "I accept your offer to ") + terms;
                if (playerActs) return "How about this instead? I'll " + terms;
                return agreement.Clauses.Count == 1 ? "Could you " + terms.TrimEnd('.') + " instead?"
                    : "How about this instead? You'll " + terms;
            }
            if (sentence.StartsWith("We agree to ", StringComparison.Ordinal))
                return (accepting ? "I agree to " : "I propose we ") + sentence.Substring("We agree to ".Length);
            return (accepting ? "Agreed. " : "Here's what I propose instead. ") + sentence;
        }

        public bool HasValidAttachment => _draft != null && ActionStart >= 0 && ActionLength > 0
            && ActionStart <= Text.Length - ActionLength
            && string.Equals(_attachedHash, _draft.TermsHash(), StringComparison.Ordinal)
            && string.Equals(Text.Substring(ActionStart, ActionLength), PlayerSentence(_draft), StringComparison.Ordinal);

        private int Clamp(int value) => Math.Max(0, Math.Min(Text.Length, value));
        private void Detach() { _draft = null; ActionStart = -1; ActionLength = 0; _attachedHash = ""; }
    }
}
