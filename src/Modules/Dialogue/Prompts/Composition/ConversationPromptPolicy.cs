using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using static ReignServer.DialogueService;

namespace ReignServer
{
    internal static class ConversationPromptPolicy
    {
        // Compact only reviewed, stock style examples when the protected input plus
        // late framing would overflow. A changed template retains its author's text.
        // These alternatives never consume character data or alter the action catalog.
        internal static string ConversationStyle(string template, string original, bool underPressure)
        {
            string scoped = ScopeConversationTone(original);
            if (!underPressure) return scoped;
            return (template, PromptHash(scoped)) switch
            {
                ("world_tone.txt", "7088B2B7F21EE614F50A81070A7564E44FDBF14D9DEBB593F61D15F0FA03089D") =>
                    "Grounded, grim medieval survival politics. War, hunger, illness, displacement, exploitation and exhausted loyalties shape trust, prices, obligations and grief. Show specific human consequences when relevant. Never invent a local event. Give people reasons for mercy, cruelty, courage and betrayal. Weigh safety, family, status and leverage when threatened. Preserve the speaker's own personality. Use period language and frank adult realism. Commoners can be coarse, darkly funny and wary of power, soldiers weary, merchants alert to risk, clergy concerned with sin and order, nobles measured until provoked. Reveal pain in behavior, silence, anger, bargaining or humor. Avoid modern commentary. One year is 126 campaign days, four seasons of 31.5 days each. Everyone ages at this rate. Never use the native 84-day year or 21-day season.",
                ("noble_prompt.txt", "FF944D5C6D4ED1FF8741EBA153C0EFB3D70251635BF7600884039803988E6A67") =>
                    "High nobility in a dangerous, sumptuous court. Weigh public manners, private desire, loyalties, fears, debts, ambitions and personal limits. Reputation, kinship, succession, faith, gossip and scandal can turn favors, marriage, secrets and intimacy into political leverage. Show costs when stakes warrant them. Ordinary conversations can stay ordinary. Use grounded adult prose and clear personal speech. Speak directly or conceal meaning as character and circumstances warrant. Let etiquette, witnesses, silence, gestures, titles, gifts and surroundings matter. Avoid empty melodrama. Romance and intimacy only between adult nobles aged 18 or older. Children are never sexualized. Lower ranks remain background to court intrigue. Treat coercion, trauma and violence seriously through psychological and political consequences. Never eroticize trauma.",
                _ => scoped
            };
        }

        // This selects writing guidance only. The server's authority, receipt and
        // audience checks, proposal protocol and registered actions never change.
        internal static ConversationScope SelectConversationScope(Dictionary<string, object> payload,
            string contribution, string transcript, string office, bool party)
        {
            string current = (contribution ?? "").Trim();
            if (string.IsNullOrEmpty(current) || !string.IsNullOrWhiteSpace(office)
                || ReadBool(payload, "officialMemoryFirewall", false) || ReadBool(payload, "npcInitiated", false)
                || Regex.IsMatch(current, @"[^\u0000-\u007F\u2018-\u201F]") || current.Length > 480)
                return ConversationScope.Full;

            string topic = current + "\n" + ReadString(payload, "memoryActiveTopic", "") + "\n" + transcript;
            const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            if (Regex.IsMatch(topic, @"\b(council|chancellor|diploma\w*|ambassador|senate|vote|treason|rebell\w*|war|peace|kingdom|throne|treaty|alliance|surrender|marry|marriage|wedding|affair|lover|intim\w*|kiss\w*|sex\w*|pregnan\w*|blackmail|threat\w*|secret\w*|accus\w*|rumou?rs?|gossip|scandal|betray\w*|arrest\w*|prisoner\w*|hostage\w*|assassin\w*|ransom|siege|raid|army|armies|attack\w*|allies|vassal\w*|traitor\w*|betrayal|bribe\w*|heir\w*|succession|king|queen|emperor|empress|royal|tribute|seduc\w*|jealous\w*|pregnancy)\b", options))
                return ConversationScope.Full;

            var action = ReadDictionary(payload, "structuredActionContext");
            if (HasDirectCampaignOrderRequest(current)
                || ReadDictionaryList(ReadDictionary(payload, "conversationAgencyContext"), "records").Count > 0
                || ReadDictionary(action, "proposal") != null || ReadDictionary(action, "nativeReceipt") != null
                || ReadDictionaryList(action, "rulerInvitations").Count > 0
                || ReadDictionaryList(ReadDictionary(action, "npcOfferGuide"), "pendingActionPackages").Count > 0
                || ReadDictionaryList(payload, "pendingActionPackages").Count > 0
                || Regex.IsMatch(topic, @"\b(offer\w*|bargain\w*|price|cost|deal|pay\w*|gold|denars?|sell|buy|gift\w*|trade|swear|promise\w*|terms|owe\w*|pledge\w*|hire|recruit\w*|join|come with|travel with|give|agree\w*|refus\w*|summon\w*|dispatch|letter\w*|send|deliver\w*|order\w*|release|propos\w*|accept|decline|counteroffer)\b", options))
                return ConversationScope.Negotiation;

            // Positive selection only. An ambiguous reply, narration or unfamiliar
            // language keeps the complete rules, including short replies like "yes".
            if (Regex.IsMatch(current, @"^(?:hello|hi|greetings|good (?:morning|evening|day|night)|how (?:are you|do you fare|was your day|have you been)|thank you|thanks|farewell|goodbye)[.!?, ]*$", options))
                return party ? ConversationScope.Companion : ConversationScope.Everyday;
            if (Regex.IsMatch(current, @"^(?:(?:after|before|when) [^,?!*]+, )?(?:(?:what|which|who|where|when|how|why)\b[^?!*;]*\b(?:was|were|did|had|owns|happened|said|told|remember|recall)|do you remember|can you recall)\b[^?!*;]*\?$", options)
                && !Regex.IsMatch(current, @"\b(will|would|could|should|can you (?!recall)|please|if|let's|shall|must)\b", options))
                return ConversationScope.Recall;
            return ConversationScope.Full;
        }

        // Compare against embedded defaults, never against the user's runtime
        // files. A locally authored template always survives in its entirety.
        private static readonly Lazy<Dictionary<string, string>> StockConversationRules = new(() =>
        {
            var defaults = PromptService.DefaultPromptTemplates();
            return new[] { "world_tone.txt", "noble_prompt.txt", "action_suggestion_rules.txt", "dialogue_system.txt", "dialogue_internal_posture.txt" }
                .ToDictionary(name => name, name => NormalizePromptSegment(PromptService.DefaultPromptText(name, defaults)));
        });

        internal static string ConversationRule(string name, bool compact)
        {
            string original = PromptService.LoadPromptTemplate(name);
            if (!compact || NormalizePromptSegment(original) != StockConversationRules.Value[name]) return original;
            switch (name)
            {
                case "world_tone.txt":
                    return "Calradia is a dangerous medieval world. Speak as a person of your culture and station, with a life beyond the player. "
                        + "Hunger, family, reputation, faith, loyalty, money, desire and fear shape choices. Honour can survive hardship or break under it. "
                        + "Let personality and experience determine who helps, bargains, lies, flees or risks themselves. Avoid automatic heroism, cruelty and modern moral lectures. "
                        + "Use concrete local detail only when supported. War, scarcity, loss and kindness have lasting human consequences. Keep humour, ordinary pleasures and affection possible. "
                        + "Never invent events to add atmosphere. Preserve agency and boundaries. Adult themes only between adults.";
                case "noble_prompt.txt":
                    return "Noble station shapes manners, obligations and risks. Balance public honour, family, heirs, land, alliances and private ambitions or attachments. "
                        + "Let rank, culture, loyalties, temperament, witnesses and real leverage determine candour and etiquette. A private kindness can carry public cost. "
                        + "Do not invent intrigue, secrets, relationships or authority. Treat scandal, coercion and violence seriously. Romance and sexual content require adults aged 18 or older.";
                case "action_suggestion_rules.txt":
                    return "Only a final concrete commitment in your visible reply enables actionGate.needed. Use accepted or commanded (with authority). "
                        + "Keep needed=false for conditional terms, bargaining, hints, requests for proof, refusal, threats, bluffs and ordinary narration. "
                        + "Use conditional, refused, threat or roleplay_only accordingly. State intent in plain English with natural target names and exact terms. "
                        + "The separate action planner resolves IDs and execution. Never invent IDs or assume political standing or support.";
                case "dialogue_internal_posture.txt":
                    return "Privately distinguish fact, report, inference and uncertainty. Weigh personality, culture, goals, fears, duties, memory, relationship and power. "
                        + "Choose what to share, test, conceal, contest, bargain for, refuse or do. You can lie, take offense, question, demand payment or leave. "
                        + "decisionBrief: up to 5 facts, 3 goals, 4 constraints, one decision sentence and confidence 0..1. Never expose private reasoning.";
                case "dialogue_system.txt":
                    // Keep the full conduct and relationship scoring rules verbatim.
                    string stock = NormalizePromptSegment(original);
                    int start = stock.IndexOf("RELATIONSHIP ASSESSMENT", StringComparison.Ordinal);
                    int end = stock.IndexOf("LIVE FACT DISCIPLINE", StringComparison.Ordinal);
                    if (start < 0 || end <= start) return original;
                    return "Write one independent NPC in Bannerlord. Strict complete JSON only, no markdown. Keep all private rules, reasoning, traits and mechanics hidden. "
                        + "Never control player thoughts, choices, consent or actions. Never invent IDs or current facts. Label inferences as uncertain. "
                        + "Reply at most 220 words. Follow decisionBrief limits. At most 2 memoryWrites, 4 continuityWrites and 1 per other write collection. Prioritize closing JSON.\n"
                        + stock.Substring(start, end - start)
                        + "When Time & Place is supplied, begin with an unlabelled line of available date, season, time and location only. Omit unknown values or the entire line if absent. "
                        + "First-person speech. Interleave third-person visible actions where they happen. Never put speech inside actions or hidden thoughts in the reply. "
                        + "Keep conceptionGate false for flirtation, nudity, foreplay or sex without insemination.";
                default: return original;
            }
        }
    }
}
