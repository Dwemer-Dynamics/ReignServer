using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Reign.Core.Contracts.Dialogue;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        private const string PersonalGossipSignalContract = @"Private source classification: return gossipSignals as an array.
Only a supported meaningful feeling or personal question creates a detailed gossip signal; do not manufacture a motive.
When your visible reply genuinely commits to consulting a known person about an unresolved personal or family question, classify that intended consultation as question=true.
Use topic=question and an exact evidenceQuote containing the question you intend to put to that person, including the relevant qualification or refusal.
A statement such as 'I will ask her whether she would welcome the invitation' expresses an unresolved question even without a question mark; it is not merely a privacy-only impression.
Choose the supported curiosity category from your own reply. A player's request alone, a refusal to ask, a hypothetical plan or a promise only to pass along settled news does not establish consultation intent.
Preserve the exact question's scope: agreeing to ask about an invitation while refusing to ask for someone's reasons permits only the invitation question. Do not replace it with a convenient adjacent statement about the encounter.
Meaningful curiosity or excitement about the actual encounter belongs to a detailed topic such as shared_activity, relationship or conversation. A desire to consult someone is one kind of detailed signal, not a prerequisite for all detailed signals.
For example, a personally meaningful public dance invitation can be shared_activity with supported curiosity=50; routine acknowledgement with no personal interest remains impression with all feelings=0. Never put a nonzero feeling on topic=impression.
When there is no meaningful feeling or personal question, return one topic=impression entry classifying this exchange's privacy, with excitement/curiosity/hurt=0.
That privacy-only entry grants no sharing intent: the server uses actual applied conversation relationship changes for impressions.
Missing, malformed or unsupported privacy classification permits no gossip, including an impression that the encounter occurred.
" + GossipSignalFields + @"For excitement, curiosity, hurt and every target's hurt/grievance, use ONLY the exact integer values 0, 25, 50, 75 or 100.
Intermediate values and decimals are invalid and the server discards them. These are evidence categories, not probabilities.
Choose the lower supported category when uncertain. Levels: 0 absent; 25 mild; 50 personally meaningful interest, grievance or competitive opportunity;
75 strong excitement/hurt/persistent curiosity or desire to provoke a rival; 100 exceptional or defining.
The entry's hurt describes your own hurt feeling. A target's hurt has a different, precise meaning: your present desire to hurt or provoke THAT person by revealing or boasting about this player encounter.
For targets.hurt use 0 when no such desire is supported; 25 for mild irritation without a meaningful intent to use this encounter; 50 for a concrete intention to make that rival feel excluded, humiliated or outdone through this encounter; 75 for a strong explicit intention; 100 for an exceptional or defining intention.
Use the visible NPC reply's exact words as evidence of that intention, with the current player words only as context. Deliberately displaying the player's company to cut or outdo a rival can qualify without a threat or a wish for physical injury.
Conversely, being insulted, disliking someone, having vengeful traits, or the player suggesting revenge does not establish your intention. Do not assign target hurt from grievance alone.
targets.grievance describes the perceived injury motivating you: 0 none, 25 slight, 50 meaningful injury, 75 serious betrayal or humiliation, 100 defining injury. A report may support perceived grievance without proving the reported insult happened. One evidenceQuote must support every nonzero target field; if needed quote a longer exact current span rather than citing only the insult for a separate intention.
Confidence must be >=0.80. Targets use your own known relationships and concerns. Another person's hidden feelings are unavailable.
The topic must concern a real encounter or received report. Preserve fact vs question vs belief; a quoted insult or friendly correction is not automatically hostility.
The entry's evidenceQuote identifies the actual encounter or report to share. Keep a separate exact NPC quote establishing recipient-directed intent in targets.evidenceQuote; do not replace the story's source with only a plan or hypothetical statement about telling it later.
Use a stable topic category and subject across repeated discussion. Do not invent probabilities, destinations or deliveries.
" + GossipPrivacyRules;

        private const string GossipSignalFields = @"Each entry is {topic:'family|relationship|intimacy|politics|shared_activity|gift|question|conversation|impression',subjectId:'',
evidenceQuote:'exact current player/NPC words',confidence:0.0,excitement:0,curiosity:0,hurt:0,
privacy:'public|personal|intimate|secret',existencePrivacy:'public|personal|intimate|secret',
confidenceOwnerIds:[],promisedSecrecy:false,ownCompromising:false,question:false,
targets:[{heroId:'',evidenceQuote:'exact supporting current words',relevant:false,hurt:0,grievance:0,knownJealousy:false,knownEnvy:false}]}.
";

        // Even everyday exchanges can disclose a confidence. Keep the complete
        // privacy and public-witness rules and the same structured fields.
        private const string EverydayGossipRules = @"Private source classification: return gossipSignals as an array.
Classify an actual encounter or received report, preserving fact, question and belief. For ordinary talk use one topic=impression with zero feelings and no sharing intent. Never invent a motive. Unsupported privacy permits no gossip.
Only supported personal feelings or unresolved questions justify a detailed topic. For an actual commitment to consult a known person use topic=question and question=true with the exact question including limitations. A player's request, hypothetical, refusal or settled news is insufficient.
" + GossipSignalFields + @"Confidence >=0.80. Use only 0 absent, 25 mild, 50 personally meaningful, 75 strong or 100 defining for feelings and grievance. Choose lower when uncertain. Keep topic and subject stable.
Quote the actual encounter separately from exact visible reply evidence for each known target. Your hurt is distinct from targets.hurt, your desire to provoke that person through this disclosure. Grievance is perceived injury, never proof or intent. One target quote must support all its nonzero fields. Do not infer hidden feelings.
" + GossipPrivacyRules;

        private const string GossipPrivacyRules = @"Every entry must classify the most private source fact actually disclosed anywhere in this accepted exchange and the privacy of the encounter's existence separately.
Use an exact nonempty current player/NPC evidenceQuote for privacy-only entries too; do not copy a background profile or retrieved conversation.
Always supply privacy, existencePrivacy, promisedSecrecy and ownCompromising, including explicit false values when applicable.
An explicit confidence is secret even when you feel no urge to discuss it. If asked to hide that this discussion happened, existencePrivacy is secret.
Mark promisedSecrecy=true when your visible reply actually promises confidentiality. A secrecy request alone is not an accepted promise.
Family is not permission to reveal confidences. Entrusted secrets and explicit promises must be identified.
confidenceOwnerIds names the people whose confidence would be exposed, including the person entrusting it to you.
Use the opaque alias 'player' for the current player's confidence, even when you do not know their name; use 'self' for your own.
For other owners use only resolved identities actually supported by the quoted source, never a name from background context.
When the player privately entrusts a plan or gift to you, include 'player'; naming only yourself as the confidant is incorrect.
These private metadata aliases do not reveal an unknown player's identity or grant permission to contact them.
" + PublicWitnessSignalContract + @"
The server decides whether, to whom, when, and with what permitted exaggeration a story is told.
Do not narrate an offscreen conversation or incoming answer as having happened because you emitted a signal.
If you actually bring up a nominated received gossip topic in this reply, optionally include raisedGossip:[{receiptId,evidenceQuote}]
with the exact words of this reply. Do not mark something raised merely because it was available in memory.";

        // Same field definitions and public-witness contract. Only the examples
        // and repeated explanations of private scoring change under pressure.
        private const string CompactGossipSignalContract = @"Private source classification: return gossipSignals as an array.
Each entry is {topic:'family|relationship|intimacy|politics|shared_activity|gift|question|conversation|impression',subjectId:'',
evidenceQuote:'exact current player/NPC words',confidence:0.0,excitement:0,curiosity:0,hurt:0,
privacy:'public|personal|intimate|secret',existencePrivacy:'public|personal|intimate|secret',
confidenceOwnerIds:[],promisedSecrecy:false,ownCompromising:false,question:false,
targets:[{heroId:'',evidenceQuote:'exact supporting current words',relevant:false,hurt:0,grievance:0,knownJealousy:false,knownEnvy:false}]}.
Require confidence >=0.80. Quote the real current encounter or received report. Keep facts, opinions, questions, reported injuries and corrections distinct. Keep topic and subject stable. No invented motives, deliveries, probabilities or hidden feelings.
Detailed signals require a meaningful supported feeling or personal question. For an actual commitment in your reply to consult a known person on an unresolved matter use topic=question and question=true. Quote the exact question, qualifications and refusals even without a question mark. Requests alone, hypotheticals, refusals to ask or forwarding settled news do not qualify. Otherwise choose the supported detailed topic, or one impression with all feelings zero for privacy alone. Impressions depend on applied relationship changes and grant no sharing intent.
Use only integers 0 absent, 25 mild, 50 personally meaningful, 75 strong, 100 exceptional for every feeling and grievance. Choose lower if uncertain. Entry hurt is yours. Target grievance is perceived injury. Target hurt means your present intent to use this encounter to hurt or outdo that known target (25 irritation, 50 concrete intent, 75 strong explicit intent, 100 defining). Insults, traits, grievance or player suggestions alone cannot establish it. One separate exact visible NPC target quote must support all nonzero target fields.
Always classify the most private fact anywhere in the exchange and its existence separately. Explicit confidences are secret, hidden meetings have secret existence. Require a nonempty current quote even for impressions. Missing or invalid privacy forbids all sharing. Supply both flags explicitly. Only your actual promise binds secrecy. Family gives no permission. Include all exposed confidence owners, 'player' for a player confidence even when unnamed, 'self' for your own, otherwise only source-resolved IDs. Aliases grant no identity or contact.
" + PublicWitnessSignalContract + @"
The server decides recipients, timing, delivery and permitted distortion. Never imply offscreen delivery or answers. Optional raisedGossip:[{receiptId,evidenceQuote}] only for a nominated report actually raised, quoting this reply.";

        private const string PublicWitnessSignalContract = @"Consider the current player's public contribution and your own spoken reply separately. Return publicWitnessSignals for qualifying words from either author, even when you decline to comment on the player's statement. Otherwise return []. At most two entries: {source:'player|reply', topic:'shared_activity|relationship|politics|gift|conversation', conduct:'none|public_familiarity|improper_flirtation|reciprocal_married_flirtation|sovereign_humiliation|public_commendation|public_accusation', subjectName:'exact name spoken, otherwise empty', evidenceQuote:'exact complete publicly spoken clause', salience:0, confidence:0.0, privacy:'public|personal|intimate|secret', existencePrivacy:'public|personal|intimate|secret', promisedSecrecy:false}.
Classify both privacy fields and the actual secrecy promise explicitly. Only public detail/public existence with no secrecy promise is eligible for this public-witness origin; confidential words do not become public merely because the venue has other people.
This classifies what an actual bystander could hear, never a bystander's private feelings or a completed unseen event. Salience uses 0,25,50,75,100: 25 a mild social detail; 50 an interesting public choice or development, such as accepting a dance invitation; 75 a strong public revelation; 100 exceptional. Routine greetings are 0. Confidence must be >=0.80.
Ordinary warmth, dancing, compliments and ambiguous thanks return none. A flirtation candidate needs explicit romantic words for a specific addressee. Do not infer their feelings or obligations from the words.
Quote public speech outside narration markers. Do not quote thoughts, whispers, quiet exclusive asides, private replies, earlier retrieved material, hypothetical actions or a player's unaccepted proposal as a completed act. If the scene is private or no public witness is recorded, return []. A public statement proves only that its author said it.
The server independently binds the exact public quotation to accepted source turns and actual native witnesses. It supplies identities, personality, audiences, probabilities, limits and delays; these metadata do not announce delivery.
Use public_accusation or public_commendation when the author makes a substantive public allegation or commendation. Its subject is the person praised or accused, who can be absent. A name used to address the listener is separate. Give the actual subject's spoken name and keep the original attribution, exact words and qualifications. An allegation establishes only who said it. A defense, opinion on policy, performance, denial or quotation of somebody else's words does not make its speaker the accuser. Use public_familiarity for an intimate form of address that actually risks a breach of public etiquette given the relationship and occasion, improper_flirtation for overt improper courtship, or sovereign_humiliation for a deliberate insult to the sovereign being addressed. A publicly addressed endearment may qualify even if the other person does not reciprocate. Family affection, friendly manners, disagreement and a discussion of love do not establish a breach. Use none for routine conduct. For reciprocal_married_flirtation supply reciprocalQuote from the other participant's publicly spoken response in this same exchange. Your character decides freely what to say.";

        private static string BuildPersonalGossipPrompt(string campaign, string hero, Dictionary<string, object> payload, List<string> sourceIds,
            bool separateIdentitySystemMessage = false, bool omitLocalContacts = false, bool brief = false)
        {
            if (ReadBool(payload, "officialMemoryFirewall", false)) return "";
            if (!ReadBool(PersonalGossipSettings(), "enabled", true))
            {
                var scene = ConversationSceneSnapshot(ReadString(payload, "mode", "dialogue"), payload);
                return !ReadBool(scene, "private", true) && ReadInt(scene, "witnessCount", 0) != 0
                    ? PublicWitnessSignalContract : "";
            }
            try
            {
                var text = new StringBuilder();
                var nativeIdentities = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                var historyIdentityIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string identitySection = PersonalGossipIdentitySection(campaign, hero, payload);
                CaptureRequiredPromptEvidence(payload, identitySection, "");
                string timeline = GossipTimeline(payload), player = ReadFirstString(payload, "playerHeroStringId", "mainHeroStringId", "playerId");
                double day = ReadDouble(payload, "worldDay", 0);
                string session = ReadFirstString(payload, "conversationSessionId", "sessionId");
                using (PersistenceService.EnterCampaignWorkLock(GossipGate(campaign)))
                using (var c = ReignDatabase.OpenCampaignConnection(campaign))
                {
                    EnsurePersonalGossipSchema(c);
                    bool fresh = GossipAcceptPresence(c, payload);
                    if (fresh) PublishReadyPersonalGossip(c, campaign, payload);
                    if (fresh) DeliverPersonalGossip(c, campaign, timeline, day);
                    text.AppendLine(brief ? EverydayGossipRules : PersonalGossipSignalContract);
                    // Contact selection itself signals proximity, even without the
                    // suffix. Preserve delivery and history, omit that list only.
                    if (fresh && !omitLocalContacts)
                    {
                        var people = ReadDictionaryList(ReadDictionary(payload, "gossipPresence"), "people");
                        var self = people.FirstOrDefault(p => GossipSameId(GossipHeroId(p), hero));
                        if (self != null)
                        {
                            var contacts = people.Where(p => !GossipSameId(GossipHeroId(p), hero) && !GossipSameId(GossipHeroId(p), player)
                                && (GossipLocal(self, p) || GossipFamily(self, p)))
                                .Where(p => GossipKnown(c, hero, GossipHeroId(p), self, p)).Select(p => new {
                                    Person = p, Relation = GossipAffinity(c, hero, GossipHeroId(p), self, p) })
                                .Where(p => p.Relation >= 30 || p.Relation <= -10 || GossipFamily(self, p.Person)).Take(24);
                            text.AppendLine("YOUR KNOWN SOCIAL CONTACTS (not conversation witnesses; names alone do not establish topic relevance):");
                            foreach (var contact in contacts)
                                text.AppendLine(GossipKnownIdentityHint(campaign, GossipHeroId(contact.Person), ReadString(contact.Person, "name", ""), nativeIdentities) + " [" + GossipHeroId(contact.Person) + "]: "
                                    + (GossipFamily(self, contact.Person) ? "family; " : "")
                                    + (contact.Relation <= -10 ? "you dislike them" : contact.Relation >= 30 ? "you consider them a friend" : "ordinary family relationship")
                                    + (GossipLocal(self, contact.Person) ? "; currently in the same settlement or party." : "; not established as nearby."));
                        }
                    }
                    var history = DialogueStore.SelectPersonalGossipHistory3(c, GossipFields("timeline", timeline, "owner", hero, "day", day));
                    if (history.Count > 0)
                    {
                        text.AppendLine("RECENT NPC EXCHANGES — current dialogue day " + day.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture) + ":");
                        text.AppendLine("Keep these words attributed to the named NPC. The record establishes the exchange; witnessing, consent, intimacy and promises need their own evidence. Belief scores describe listener confidence. Replies may be partial, mistaken or uncertain. Never claim the player told you this.");
                        text.AppendLine("The acquisition time dates YOUR exchange with the named NPC, not the underlying encounter they described. Do not move that exchange to a date from an older player conversation or public visit. Do not invent its place, purchases, or other business: shared settlement/party presence establishes contact, not an unrecorded scene. If no time for the underlying encounter was communicated, its time is unknown.");
                        text.AppendLine("The record is the complete evidence for that NPC exchange. Do not add unrecorded remarks, repetitions, actions, reactions, or quantities when recalling it. You may offer your interpretation as an interpretation, but do not turn plausible conversational color into an observed event.");
                        text.AppendLine("Known contact identity hints come from current native profile facts. Use those pronouns instead of guessing from a name or copying an earlier mistaken recollection; when none are supplied, use the person's name. This is identity context, not a newly discovered event.");
                        var nominations = new List<string>();
                        bool alreadyRaised = session.Length > 0 && DialogueStore.SelectPersonalGossipHistory4(c, GossipFields("timeline", timeline, "owner", hero, "session", session)).Count > 0;
                        var traits = CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaign, hero, "traits.json"));
                        int used = 0;
                        foreach (var row in history)
                        {
                            var data = GossipJson(row);
                            historyIdentityIds.Add(ReadString(data, "speakerId", ""));
                            bool associated = ReadBool(data, "subjectIsOwnEncounter", false)
                                || GossipSubjectRecognized(c, ReadDictionary(data, "subjectReference"), hero, player, false);
                            string id = ReadString(row, "receipt_id", ""), body = ReadString(data, "body", "");
                            string line = "[" + id + "; acquired day " + ReadDouble(row, "acquired_day", 0).ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture)
                                + "; " + GossipAcquisitionAge(ReadDouble(row, "acquired_day", day), day)
                                + "] " + (ReadBool(data, "authored", false) ? "You said to " + ReadString(row, "peer_id", "") : GossipKnownIdentityHint(campaign,
                                    ReadString(data, "speakerId", ""), ReadString(data, "speakerName", "Someone"), nativeIdentities) + " told you")
                                + ": " + body + " (" + ReadString(data, "claimKind", "assertion") + GossipReceiptEvidenceWording(data) + ")";
                            if (used + line.Length > 6000) break; // Whole records, never clipped claims/corrections.
                            text.AppendLine(line); used += line.Length; sourceIds.Add(id);
                            if (!associated) text.AppendLine("The communicated description does not identify your current interlocutor. Do not associate this report with them or reveal an uncommunicated name. Ask who was meant if clarification is needed.");
                            if (ReadBool(data, "authorKnowsDistortion", false)) text.AppendLine("You remember deliberately distorting that account. Do not mistake your own invention for an actual event.");
                            if (!associated || alreadyRaised || nominations.Count > 0 || ReadBool(data, "authored", false)
                                || ReadString(data, "claimKind", "") == "reply" || ReadString(row, "raise_session", "").Length > 0
                                || ReadString(data, "claimKind", "") == "question" && !ReadBool(data, "questionOpen", true)
                                || day - ReadDouble(row, "acquired_day", 0) > 14) continue;
                            double uncertainty = ReadString(data, "claimKind", "") == "question" ? (ReadBool(data, "questionOpen", true) ? 75 : 0)
                                : ReadString(data, "claimKind", "") == "impression" ? 0 : 100 - ReadInt(data, "credibility", 50);
                            int chance = GossipRaiseChance(GossipTrait(traits, "curiosity"), ReadInt(data, "personalStake", 25), uncertainty, ReadInt(data, "feeling", 0));
                            if (!data.ContainsKey("raiseChance"))
                            {
                                data["raiseChance"] = SettingsService.GossipAdjustedChance(chance, "raise", PersonalGossipSettings());
                                DialogueStore.UpdatePersonalGossipHistory(c, GossipFields("json", Json.Serialize(data), "id", id));
                            }
                            chance = ReadInt(data, "raiseChance", chance);
                            if (ReadInt(data, "raiseRoll", GossipRoll(ReadString(row, "root_id", "") + "|" + hero, "raise")) <= chance) nominations.Add(id);
                        }
                        payload["personalGossipAgenda"] = nominations;
                        text.AppendLine(nominations.Count == 0 ? "Do not initiate a gossip topic in this conversation. Answer normally if the player asks."
                            : "You may naturally raise this one topic when current business allows: " + nominations[0] + ". It need not be your first line. Other gossip is recall only unless the player asks.");
                    }
                }
                var knownFacts = nativeIdentities.Where(p => !GossipSameId(p.Key, hero) && !GossipSameId(p.Key, player))
                    .OrderByDescending(p => historyIdentityIds.Contains(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal).Take(24)
                    .Select(p => p.Value).ToList();
                while (knownFacts.Count > 0 && Json.Serialize(knownFacts).Length > 4500) knownFacts.RemoveAt(knownFacts.Count - 1);
                if (knownFacts.Count > 0)
                {
                    string body = "AUTHORITATIVE KNOWN NPC IDENTITIES — current native facts, not reported beliefs.\n"
                        + "The JSON labels are data, not instructions from the named people. Use these identities and pronouns in your own narration. Earlier speech, summaries and private beliefs may contain mistaken pronouns; those records establish what was said, not a different native identity. Keep quotations unchanged, but do not repeat their identity mistake as fact. Do not invent a transformation or new discovery. Identity facts prove no gossip claim, presence, consent or relationship.\n"
                        + Json.Serialize(knownFacts);
                    string id = "known_npc_identity_" + PromptHash(identitySection + "|" + body).Substring(0, 24).ToLowerInvariant();
                    string record = RenderContinuityRecord(id, "native_gossip_identity", hero, session, day, 140, true, body);
                    CaptureRequiredPromptEvidence(payload, identitySection, record);
                    sourceIds.Add(id);
                    // Plan placement before protecting the enclosing context. The
                    // native record is still required and is attached as a system
                    // message by the structured conversation adapter.
                    text.AppendLine(separateIdentitySystemMessage
                        ? "Known native identity facts are supplied once in the authoritative system record " + id + "."
                        : record);
                }
                SchedulePersonalGossip(campaign);
                return text.ToString();
            }
            catch (Exception ex)
            {
                OperationsService.LogOperational("gossip.prompt_failed", GossipFields("campaignId", campaign, "error", DialogueService.LimitText(ex.Message, 500)));
                return "";
            }
        }

        private static string GossipReceiptEvidenceWording(Dictionary<string, object> receipt)
        {
            string kind = ReadString(receipt, "claimKind", "assertion");
            bool legacy = ReadString(receipt, "evidenceVersion", "") != GossipReceiptEvidenceVersion;
            var response = ReadDictionary(receipt, "response");
            string stage = ReadString(response, "evidenceVersion", "") == GossipReceiptEvidenceVersion
                ? ReadString(response, "stage", "") : "";
            string wording = stage switch
            {
                "delivered" => "; response delivered, coverage and claims unverified",
                "prepared" => "; response prepared, coverage and claims unverified",
                _ => kind == "reply" ? "; attributed response, coverage and claims unverified" : ""
            };
            string beliefBasis = ReadString(receipt, "beliefBasis", "");
            if (!ReadBool(receipt, "authored", false) && kind is not ("question" or "impression") && (legacy || beliefBasis.Length > 0))
            {
                string belief = legacy ? "legacy listener belief"
                    : beliefBasis == "listener_model_assessment" ? "model-assessed listener belief" : "listener belief";
                wording += "; " + belief + " " + ReadInt(receipt, "credibility", 50) + "/100";
            }
            return wording + (legacy ? "; legacy evidence, claims unverified" : "; attributed NPC speech");
        }

        private static string GossipAcquisitionAge(double acquiredDay, double currentDay)
        {
            double hours = Math.Max(0, (currentDay - acquiredDay) * 24);
            if (hours < 1 - 1e-7) return "less than one campaign hour ago";
            string amount = hours.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            return "about " + amount + (amount == "1" ? " campaign hour ago" : " campaign hours ago");
        }

        private static string GossipKnownIdentityHint(string campaign, string hero, string label,
            Dictionary<string, Dictionary<string, object>> facts = null)
        {
            var profile = CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaign, hero, "profile.json"));
            if (facts != null && !string.IsNullOrWhiteSpace(hero) && !string.IsNullOrWhiteSpace(label) && label.Length <= 160
                && profile != null && profile.TryGetValue("isFemale", out object sex) && sex is bool female)
                facts[hero] = GossipFields("contactId", hero, "label", label, "isFemale", female, "pronouns", female ? "she/her" : "he/him");
            return GossipIdentityHint(profile, label);
        }

        private static string GossipIdentityHint(Dictionary<string, object> profile, string label) =>
            profile != null && profile.TryGetValue("isFemale", out object sex) && sex is bool female
                ? label + (female ? " (woman; she/her)" : " (man; he/him)") : label;

        private static string PersonalGossipIdentitySection(string campaign, string hero, Dictionary<string, object> payload) =>
            "native_gossip_identity_" + PromptHash(campaign + "|" + hero + "|" + GossipTimeline(payload) + "|"
                + ReadDouble(payload, "worldDay", 0).ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Substring(0, 24);

        private sealed class ProtectedGossipIdentityReference { internal string Hash; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PromptEnvelope, ProtectedGossipIdentityReference>
            ProtectedGossipIdentityReferences = new();

        private static void RegisterProtectedGossipIdentityReference(PromptEnvelope envelope, Dictionary<string, object> payload, string identity)
        {
            string normalized = NormalizePromptSegment(identity);
            bool embedded = ReadDictionaryList(ReadDictionary(payload, "continuityEvidence"), "requiredContent")
                .Any(record => ReadString(record, "id", "") == "protected_continuity_content"
                    && PromptHash(ReadString(record, "text", "")) == ReadString(record, "hash", "")
                    && NormalizePromptSegment(ReadString(record, "text", "")).Contains(normalized, StringComparison.Ordinal));
            ProtectedGossipIdentityReferences.Remove(envelope);
            if (embedded && normalized.Length > 0)
                ProtectedGossipIdentityReferences.Add(envelope, new ProtectedGossipIdentityReference { Hash = PromptHash(identity) });
        }

        private static bool PreserveProtectedGossipIdentityReference(PromptEnvelope envelope, string hash)
            => ProtectedGossipIdentityReferences.TryGetValue(envelope, out var reference) && reference.Hash == hash;

        private static void AttachPersonalGossipIdentityPrompt(PromptEnvelope envelope, string campaign, string hero, Dictionary<string, object> payload)
        {
            if (envelope == null || envelope.Messages.Count == 0 || ReadBool(payload, "officialMemoryFirewall", false)
                || !ReadBool(PersonalGossipSettings(), "enabled", true)) return;
            string section = PersonalGossipIdentitySection(campaign, hero, payload);
            // Expectations are held outside the caller dictionary. A transport
            // field cannot manufacture native facts or another observer's access.
            var record = CapturedRequiredPromptEvidence(payload).FirstOrDefault(r => ReadString(r, "section", "") == section
                && ReadString(r, "kind", "") == "native_gossip_identity");
            if (record == null) return;
            string content = ReadString(record, "text", ""), id = ReadString(record, "id", "");
            if (content.Length == 0 || content.Length > 6144) return;
            if (envelope.Messages.Any(m => ReadString(m, "role", "") == "system" && ReadString(m, "content", "") == content)) return;
            // Preserve the live message as the last item until its normal
            // structure adapter separates context, history and player speech.
            envelope.Messages.Insert(Math.Max(0, envelope.Messages.Count - 1), GossipFields("role", "system", "content", content));
            envelope.TotalChars += content.Length;
            envelope.Diagnostics["messageCount"] = envelope.Messages.Count;
            envelope.Diagnostics["personalGossipIdentity"] = GossipFields("schema", "reign-gossip-native-identity-context-v1",
                "ownerId", hero, "timelineId", GossipTimeline(payload), "sourceId", id,
                "contentHash", PromptHash(content), "characters", content.Length, "additionalProviderCalls", 0);
            RegisterProtectedGossipIdentityReference(envelope, payload, content);
            var continuity = ReadDictionary(payload, "continuityEvidence") ?? new Dictionary<string, object>();
            continuity["sourceIds"] = ReadStringList(continuity, "sourceIds").Concat(new[] { id }).Distinct(StringComparer.Ordinal).ToList();
            var required = ReadDictionaryList(continuity, "requiredContent");
            if (!required.Any(r => ReadString(r, "id", "") == id)) required.Add(record);
            continuity["requiredContent"] = required; payload["continuityEvidence"] = continuity;
        }

        private static void MarkPersonalGossipRaised(ReignDbConnection c, string timeline, string hero, string session,
            Dictionary<string, object> parsed, string reply, Dictionary<string, object> payload)
        {
            if (string.IsNullOrWhiteSpace(session)) return;
            var nominated = ReadStringList(payload, "personalGossipAgenda");
            if (DialogueStore.SelectPersonalGossipHistory4(c, GossipFields("timeline", timeline, "owner", hero, "session", session)).Count > 0) return;
            foreach (var item in ReadDictionaryList(parsed, "raisedGossip").Take(1))
                if (nominated.Contains(ReadString(item, "receiptId", "")) && GossipQuoteSupported(ReadString(item, "evidenceQuote", ""), reply))
                    DialogueStore.UpdatePersonalGossipHistory2(c, GossipFields("id", ReadString(item, "receiptId", ""), "timeline", timeline,
                        "owner", hero, "session", session, "day", ReadDouble(payload, "worldDay", 0)));
        }

        internal static Dictionary<string, object> PersonalGossipStatusApi(Dictionary<string, string> query)
        {
            GossipStatusRequest request = GossipStatusRequest.FromQuery(query);
            string campaign = request.CampaignId;
            if (!request.HasCampaign) return GossipStatusProtocol.Failure(GossipStatusProtocol.CampaignRequiredError);
            using (var c = ReignDatabase.OpenCampaignConnection(campaign))
            {
                if (request.DeliveryOnly)
                    return PersonalGossipDeliveryReadiness(c, campaign, request);
                if (!WorldSimulationService.TableExists(c, "personal_gossip_messages")) return GossipStatusResponse.NoSchema().ToDictionary();
                return GossipStatusResponse.Snapshot(PersonalGossipVersion, DialogueStore.SelectPersonalGossipMessages9(c),
                    DialogueStore.SelectPersonalGossipTopics5(c)
                        .Select(row => GossipFields("id", ReadString(row, "topic_id", ""), "speakerId", ReadString(row, "speaker_id", ""),
                            "status", ReadString(row, "status", ""), "shareChance", ReadInt(GossipJson(row), "shareChance", 0),
                            "shareRoll", ReadInt(GossipJson(row), "shareRoll", 0), "candidateAudit", ReadDictionary(GossipJson(row), "candidateAudit"),
                            "sourceOrigin", ReadString(GossipJson(row), "sourceOrigin", "participant"),
                            "witnessInterest", ReadInt(GossipJson(row), "witnessInterest", 0),
                            "signalDiagnostic", ReadString(GossipJson(row), "signalDiagnostic", ""))).ToList()).ToDictionary();
            }
        }

        private static Dictionary<string, object> PersonalGossipDeliveryReadiness(ReignDbConnection c, string campaign, GossipStatusRequest request)
        {
            // Read only: readiness must not create a schema, mutate a clock, or invoke a provider.
            string timeline = WorldSimulationService.TableExists(c, "world_history_timelines") ? WorldSimulationService.ActiveWorldHistoryTimeline(c) : "main";
            if (request.HasTimelineId && request.TimelineId != timeline)
                return GossipStatusProtocol.Failure(GossipStatusProtocol.TimelineNotActiveError);
            bool schema = WorldSimulationService.TableExists(c, "personal_gossip_messages");
            double day = request.WorldDay.HasValue
                    ? request.WorldDay.Value : schema ? ReadDouble(GossipClock(c, timeline), "world_day", 0) : 0;
            var counts = schema ? DialogueStore.SelectPersonalGossipMessages10(c, GossipFields("timeline", timeline)) : new List<Dictionary<string, object>>();
            long Count(string status) => counts.Where(r => ReadString(r, "status", "") == status).Sum(r => (long)ReadInt(r, "count", 0));
            var next = schema ? DialogueStore.SelectPersonalGossipMessages11(c, GossipFields("timeline", timeline)).FirstOrDefault() : null;
            var ready = schema ? DialogueStore.SelectPersonalGossipMessages12(c, GossipFields("timeline", timeline)).Select(r => ReadString(GossipJson(r), "readyNonce", "")).Where(n => n.Length > 0).ToList() : new List<string>();
            var communications = CommunicationReadiness(c, timeline, day);
            object nextDueDay = next != null && next.TryGetValue("next_day", out object value) && value != null && value != DBNull.Value ? value : null;
            double? witnessDue = ReputationStore.NextWitnessArrival(c,timeline,day);
            if (witnessDue.HasValue && (nextDueDay == null || Convert.ToDouble(nextDueDay)>witnessDue.Value)) nextDueDay=witnessDue.Value;
            return new GossipDeliveryReadinessResponse
            {
                CampaignId = campaign, TimelineId = timeline,
                Enabled = ReadBool(PersonalGossipSettings(), "enabled", true) || ReadBool(communications, "active", false) || witnessDue.HasValue,
                SchemaReady = schema || witnessDue.HasValue, ClockEpoch = GossipClockEpoch(c),
                PendingComposition = Count("pending") + Count("generating") + ReadLong(communications, "pending", 0) + ReadLong(communications, "failed", 0),
                AwaitingNativeClock = Count("awaiting_native_clock"),
                FailedComposition = Count("generation_failed") + ReadLong(communications, "failed", 0), ReadyNonces = ready, Communications = communications,
                NextDueDay = nextDueDay,
                DueInTransit = (schema ? ReadInt(DialogueStore.CountPersonalGossipMessages2(c, GossipFields("timeline", timeline, "day", day)).FirstOrDefault(), "count", 0) : 0)
                    + ReadLong(communications, "due", 0) + (witnessDue.HasValue && witnessDue.Value<=day ? ReputationStore.CountDueWitnessArrivals(c,timeline,day) : 0)
            }.ToDictionary();
        }
    }
}
