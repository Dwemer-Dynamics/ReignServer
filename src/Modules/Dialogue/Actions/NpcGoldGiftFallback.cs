using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Reign.Core.Contracts.Actions;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        private const int DefaultGoldGiftShareDivisor = 4;
        private const string DenarAmount = @"(?<denars>(?:[0-9]+(?:,[0-9]{3})*|(?:(?:one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|hundred|thousand|million|and)[ -]+){1,12})\s*denars?)\b";
        private const RegexOptions GiftPattern = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex GiftShare = new(@"\b(?:portion|share|cut|handful|(?:some|a\s+few)\s+(?:gold|coins?|denars?))\b", GiftPattern);
        private static readonly Regex GiftMoney = new(@"\b(?:winnings|payout|proceeds|purse|denars?|gold|coins?)\b", GiftPattern);
        private static readonly Regex GiftOffer = new(@"^\s*(?:yours\b[^.!?\n]{0,85}\bfreely\s+given|(?:here\s+is|take|accept|this\s+is)\s+(?:a\s+gift|your\s+(?:share|portion|cut)|(?:some|a\s+few)\s+(?:denars?|gold|coins?))|I\s+(?:offer|give)\s+you\s+(?:a\s+(?:share|portion|cut)|(?:some|a\s+few)\s+(?:denars?|gold|coins?)))\b", GiftPattern);
        private static readonly Regex GiftCondition = new(@"\b(?:if|unless|provided\s+that|on\s+condition|in\s+exchange|only\s+(?:once|after)|or\s+else|I\s+take\s+it\s+back|I\s+already\s+(?:gave|paid))\b|(?:^|[.!?]\s+)\s*once\b", GiftPattern);
        private static readonly Regex NonCurrentGift = new(@"\b(?:imagine|suppose|pretend|hypothetically|in\s+(?:my|the|a)\s+(?:story|tale)|(?:I|he|she|they)\s+(?:said|quoted|recalled|remembered)|only\s+joking|just\s+kidding|"
            + @"(?:do\s+not|don['’]t|won['’]t|cannot|can['’]t|never)\s+(?:offer|give|pay|take|accept)|not\s+(?:a\s+gift|yours|freely\s+given)|"
            + @"already\s+(?:given|paid|delivered|settled|received|collected)|(?:gave|paid)\s+you\s+already)\b", GiftPattern);
        private static readonly Regex ExplicitGiftShare = new(@"\b(?:half|quarter|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth|percent|per\s+cent|[0-9]+\s*/\s*[0-9]+)\b|[0-9]+\s*%", GiftPattern);
        private static readonly Regex GiftPayout = new(@"\b(?:my|the)\s+(?:winnings|payout|proceeds)\s+(?:amounted\s+to|came\s+to|total(?:led|ed)|were|was|are|is|of)\s+" + DenarAmount, GiftPattern);
        private static readonly Regex GiftStake = new(@"(?:\bI\s+(?:bet|staked|wagered)\s+" + DenarAmount
            + "|(?:^|[.!?]\\s+|\\n)\\s*(?:my\\s+)?" + DenarAmount + @"\s+rode\s+on\b)", GiftPattern);
        private static readonly Regex WagerPayout = new(@"\b(?:the\s+(?:house|bookmak\w+|bookie)\s+pa(?:ys|id)|(?:my|the)\s+winnings\s+(?:are\s+owed|were\s+paid)|(?:paid|collected|received)\s+(?:me\s+)?my\s+winnings)\b", GiftPattern);
        private static readonly Regex WagerLoss = new(@"\b(?:lost\s+(?:it|the\s+(?:bet|stake|wager))|(?:bet|stake|wager)\s+(?:was\s+)?lost|spent\s+(?:all\s+)?(?:my|the)\s+winnings)\b", GiftPattern);

        private static ActionDecision ResolveNpcGoldGiftShare(Dictionary<string, object> payload,
            Dictionary<string, object> parsed, Dictionary<string, object> context, string reply,
            IReadOnlyList<Dictionary<string, object>> history)
        {
            if (history == null || ReadDictionary(context, "nativeReceipt") != null
                || !ReadBool(context, "adultParticipant", false)) return null;
            string session = ReadFirstString(payload, "conversationSessionId", "sessionId", "conversationId");
            string npc = ReadString(context, "npcId", ""), player = ReadString(context, "playerId", "");
            if (session.Length == 0 || !GiftShare.IsMatch(reply) || !GiftMoney.IsMatch(reply)
                || GiftCondition.IsMatch(reply) || NonCurrentGift.IsMatch(reply) || ExplicitGiftShare.IsMatch(reply)) return null;

            // The model must identify the speaker's current promise and quote the actual offer.
            // Player assertions, remembered promises, and stage directions alone cannot start an offer.
            string speech = ActionProposalCues.UnquotedSpeech(reply);
            string[] replySentences = Regex.Split(speech, @"(?<=[.!?])\s+|\n");
            bool hasCurrentOffer = ReadDictionaryList(parsed, "obligationWrites").Any(obligation =>
            {
                var evidence = ReadDictionary(obligation, "sourceEvidence");
                string quote = ReadString(evidence, "quote", "").Trim();
                return ReadString(obligation, "recordKind", "") == "promise"
                    && ReadString(obligation, "status", "") == "active"
                    && ReadString(obligation, "owed_by", "") == npc && ReadString(obligation, "owed_to", "") == player
                    && GiftMoney.IsMatch(ReadString(obligation, "description", ""))
                    && ReadString(evidence, "turnId", "") == "current_npc" && ReadString(evidence, "speakerId", "") == npc
                    && ReadString(evidence, "evidenceType", "") == "spoken_statement"
                    && GiftOffer.IsMatch(quote)
                    && replySentences.Any(sentence => !sentence.TrimEnd().EndsWith("?", StringComparison.Ordinal)
                        && sentence.TrimStart().StartsWith(quote, StringComparison.Ordinal));
            });
            if (!hasCurrentOffer) return null;

            var recent = history.Where(line => ReadString(line, "role", "") == "npc"
                    && ReadString(line, "speakerHeroStringId", "") == npc && ReadString(line, "sessionId", "") == session)
                .TakeLast(8).Select(line => LimitText(ReadString(line, "text", ""), 2000)).Append(LimitText(reply, 2000)).ToList();
            // Preserve explicit shares and gift amounts. A payout or stake is a separate figure.
            if (recent.SelectMany(line => Regex.Split(line, @"[.!?\n]")).Any(piece =>
                GiftShare.IsMatch(piece) && (ExplicitGiftShare.IsMatch(piece)
                    || (ActionPipelineService.ExtractMoneyAmount(piece, 0) > 0 && !GiftPayout.IsMatch(piece) && !GiftStake.IsMatch(piece))))) return null;

            var payouts = GiftReferenceAmounts(recent, GiftPayout);
            // A successful wager's stated stake can size a gift when the payout amount is unknown.
            if (payouts.Length == 0 && (!recent.Any(WagerPayout.IsMatch) || recent.Any(WagerLoss.IsMatch))) return null;
            var reference = payouts.Length > 0 ? payouts : GiftReferenceAmounts(recent, GiftStake);
            if (reference.Length != 1) return null;
            int amount = reference[0] / DefaultGoldGiftShareDivisor;
            if (amount <= 0 || ReadInt(ReadDictionary(context, "appraisals"), "npcGold", -1) < amount) return null;

            return new ActionDecision
            {
                Kind = "propose",
                Reason = payouts.Length > 0 ? "Quarter-share gift based on the stated payout." : "Quarter-share gift sized from the stated stake.",
                Clauses = new List<ActionProposedTerm> { new ActionProposedTerm
                {
                    ActionId = "give.gold", ActorId = npc, RecipientId = player,
                    Arguments = new List<ActionArgument> { new ActionArgument
                    {
                        Key = "quantity", Value = amount.ToString(CultureInfo.InvariantCulture)
                    } }
                } }
            };
        }

        private static int[] GiftReferenceAmounts(IEnumerable<string> lines, Regex pattern)
            => lines.SelectMany(line => pattern.Matches(line)
                    .Select(match => ActionPipelineService.ExtractMoneyAmount(match.Groups["denars"].Value, 0)))
                .Where(amount => amount > 0).Distinct().Take(2).ToArray();
    }
}
