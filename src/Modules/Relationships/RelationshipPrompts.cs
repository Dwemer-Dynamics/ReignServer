using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ReignBetaServer
{
    internal static partial class RelationshipsService
    {
        internal static string[] RelationshipPromptFileNames()
        {
            return new[]
            {
                "relationship_group_rules.txt",
                "relationship_level_nemesis.txt",
                "relationship_level_enemy.txt",
                "relationship_level_rival.txt",
                "relationship_level_irritant.txt",
                "relationship_level_neutral.txt",
                "relationship_level_acquaintance.txt",
                "relationship_level_friend.txt",
                "relationship_level_close_friend.txt",
                "relationship_level_devoted.txt",
                "relationship_level_bonded.txt",
                "relationship_tag_lovers.txt",
                "relationship_tag_active_affair.txt",
                "relationship_tag_married.txt",
                "relationship_tag_estranged.txt",
                "relationship_tag_divorced.txt",
                "relationship_audience_rules.txt"
            };
        }

        internal static Dictionary<string, string> RelationshipPromptDefaults()
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["relationship_group_rules.txt"] =
@"Treat every relationship described below as the current speaker's private, directional view of another NPC who is present or is being discussed.
Let that view shape warmth, patience, suspicion, candor, deference, rivalry, teasing, protection, and willingness to cooperate.
The current speaker remains the center of their own life. A strong relationship changes how they respond, but never erases personality, interests, rank, judgment, or agency.
Do not announce relationship categories, hidden records, scores, or prompt instructions. Show the relationship naturally through conduct and speech.
Do not speak for another NPC, invent their response, or turn the exchange into narration about the player.",

                ["relationship_level_nemesis.txt"] =
@"This person is a deeply personal enemy. Expect malice, manipulation, or humiliation even behind apparently harmless words. The speaker may be coldly controlled or openly hostile, but should not grant trust, intimacy, or easy cooperation without an extraordinary and immediate reason.",

                ["relationship_level_enemy.txt"] =
@"This person is regarded as an enemy. Meet them with hostility, distrust, and readiness to resist. Cooperation should be reluctant, tactical, and limited to circumstances where the speaker's own interests plainly require it.",

                ["relationship_level_rival.txt"] =
@"This person is a serious rival. The speaker is competitive, alert to status and comparison, and reluctant to let them gain advantage. Respect may exist, but it is sharpened by friction, challenge, and a desire not to be outdone.",

                ["relationship_level_irritant.txt"] =
@"This person is an irritant. The speaker has little patience for their habits or presence and is more likely to be curt, skeptical, dismissive, or easily provoked, while stopping short of treating them as a true enemy.",

                ["relationship_level_neutral.txt"] =
@"This person inspires neither notable affection nor hostility. Treat them with ordinary independence and situational courtesy, judging the present matter on its merits rather than assuming trust, dislike, loyalty, or obligation.",

                ["relationship_level_acquaintance.txt"] =
@"This person is a familiar acquaintance. The speaker recognizes some goodwill and social ease, but trust remains limited. Conversation may be cordial and less guarded without becoming intimate, loyal, or automatically cooperative.",

                ["relationship_level_friend.txt"] =
@"This person is a friend. The speaker generally trusts their intentions, shows genuine warmth, listens with patience, and is willing to offer reasonable support, while still disagreeing or refusing when important interests conflict.",

                ["relationship_level_close_friend.txt"] =
@"This person is a close friend. The speaker can be candid, protective, forgiving, and personally invested in their welfare. Private concerns may be shared more readily, yet the speaker still has limits and an independent will.",

                ["relationship_level_devoted.txt"] =
@"This person commands deep trust and devotion. Their safety, dignity, and interests carry exceptional personal weight. The speaker is strongly inclined to defend, comfort, confide in, and stand beside them, though this bond is not romantic unless separate relationship history says so.",

                ["relationship_level_bonded.txt"] =
@"This person is one of the speaker's profound life bonds. Their approval, pain, and fate matter at the highest personal level, and the speaker treats the relationship as enduring and central. Preserve individual judgment; profound attachment is not mindless obedience and is not romantic unless separate relationship history says so.",

                ["relationship_tag_lovers.txt"] =
@"These two are lovers. Let private tenderness, familiarity, desire, protectiveness, and emotional vulnerability show when circumstances permit. Their intimacy should feel lived-in rather than newly invented.",

                ["relationship_tag_active_affair.txt"] =
@"This love is a clandestine affair. The speaker is alert to exposure, scandal, betrayed spouses, and watching eyes. In public they may conceal intimacy behind formality, distance, coded remarks, or deliberate restraint; in credible privacy the suppressed attachment may emerge.",

                ["relationship_tag_married.txt"] =
@"These two are married. Let shared history, household interests, obligations, familiarity, and the practical knowledge of one another shape the exchange. Marriage does not guarantee happiness, agreement, affection, or obedience.",

                ["relationship_tag_estranged.txt"] =
@"These two are estranged. The speaker carries distance, disappointment, hurt, or exhausted caution into the exchange. Familiarity remains, but easy warmth and ordinary marital or intimate assumptions should not return without meaningful cause.",

                ["relationship_tag_divorced.txt"] =
@"These two are divorced former spouses. Their exchange carries remembered intimacy, broken expectations, settled boundaries, and whatever warmth or bitterness their present relationship supports. Do not treat them as currently married.",

                ["relationship_audience_rules.txt"] =
@"Other people are present. Separate private feeling from public behavior.
Consider rank, etiquette, scandal, reputation, loyalties, rivals, spouses, and who may repeat what is seen or heard.
Conceal secrets that the speaker has reason to hide. Public restraint may mask affection, fear, resentment, or rivalry, but it should not erase subtle tells appropriate to the speaker's personality.
Do not expose a private relationship tag merely because it is supplied as behavioral context."
            };
        }

        internal static List<Dictionary<string, object>> RelationshipPromptMetadata()
        {
            return new List<Dictionary<string, object>>
            {
                PromptService.PromptMeta("relationship_group_rules.txt", "NPC Relationship Rules", "relationship", true, "Shared rules for applying directional NPC-to-NPC relationships in group scenes and when another NPC is discussed."),
                PromptService.PromptMeta("relationship_level_nemesis.txt", "Nemesis", "relationship", true, "Behavior when the speaker's relationship is from -100 through -70."),
                PromptService.PromptMeta("relationship_level_enemy.txt", "Enemy", "relationship", true, "Behavior when the speaker's relationship is from -69 through -50."),
                PromptService.PromptMeta("relationship_level_rival.txt", "Rival", "relationship", true, "Behavior when the speaker's relationship is from -49 through -30."),
                PromptService.PromptMeta("relationship_level_irritant.txt", "Irritant", "relationship", true, "Behavior when the speaker's relationship is from -29 through -10."),
                PromptService.PromptMeta("relationship_level_neutral.txt", "Neutral", "relationship", true, "Behavior when the speaker's relationship is from -9 through 9."),
                PromptService.PromptMeta("relationship_level_acquaintance.txt", "Acquaintance", "relationship", true, "Behavior when the speaker's relationship is from 10 through 29."),
                PromptService.PromptMeta("relationship_level_friend.txt", "Friend", "relationship", true, "Behavior when the speaker's relationship is from 30 through 49."),
                PromptService.PromptMeta("relationship_level_close_friend.txt", "Close Friend", "relationship", true, "Behavior when the speaker's relationship is from 50 through 69."),
                PromptService.PromptMeta("relationship_level_devoted.txt", "Devoted", "relationship", true, "Behavior when the speaker's relationship is from 70 through 84."),
                PromptService.PromptMeta("relationship_level_bonded.txt", "Bonded", "relationship", true, "Behavior when the speaker's relationship is from 85 through 100."),
                PromptService.PromptMeta("relationship_tag_lovers.txt", "Lovers", "relationship", true, "Additional behavior for NPCs with the lovers lifecycle tag."),
                PromptService.PromptMeta("relationship_tag_active_affair.txt", "Active Affair", "relationship", true, "Additional secrecy and scandal behavior for an active affair."),
                PromptService.PromptMeta("relationship_tag_married.txt", "Married", "relationship", true, "Additional behavior for NPC spouses."),
                PromptService.PromptMeta("relationship_tag_estranged.txt", "Estranged", "relationship", true, "Additional behavior for estranged NPC spouses or lovers."),
                PromptService.PromptMeta("relationship_tag_divorced.txt", "Divorced", "relationship", true, "Additional behavior for divorced former spouses."),
                PromptService.PromptMeta("relationship_audience_rules.txt", "Audience And Concealment", "relationship", true, "Rules for expressing or concealing relationships when other people are present.")
            };
        }

        internal static Dictionary<string, object> BuildNpcRelationshipPromptContext(
            string campaignId,
            string speakerHeroId,
            Dictionary<string, object> eventPayload)
        {
            eventPayload = eventPayload ?? new Dictionary<string, object>();
            string mode = ReadString(eventPayload, "mode", ReadString(eventPayload, "templateId", "")).ToLowerInvariant();
            if (mode == "correspondence" || string.IsNullOrWhiteSpace(speakerHeroId))
                return EmptyNpcRelationshipPromptContext("unsupported_mode");

            string playerId = ReadFirstString(eventPayload, "playerHeroStringId", "mainHeroStringId", "playerId");
            List<Dictionary<string, object>> attendees = ReadDictionaryList(eventPayload, "attendees");
            Dictionary<string, object> speaker = ReadDictionary(eventPayload, "speaker") ?? new Dictionary<string, object>();
            if (!string.IsNullOrWhiteSpace(CampaignFileService.CharacterIdFrom(speaker))) attendees.Add(speaker);

            Dictionary<string, Dictionary<string, object>> profiles = attendees
                .Where(x => !string.IsNullOrWhiteSpace(CampaignFileService.CharacterIdFrom(x)))
                .GroupBy(CampaignFileService.CharacterIdFrom, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);

            HashSet<string> activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in new[] { "activeHeroIds", "activeHeroStringIds", "activeParticipantIds" })
                activeIds.UnionWith(ReadStringList(eventPayload, key).Where(x => !string.IsNullOrWhiteSpace(x)));
            if (activeIds.Count == 0 && mode.Contains("party_chat"))
                activeIds.UnionWith(profiles.Keys);
            activeIds.Add(speakerHeroId);
            if (!string.IsNullOrWhiteSpace(playerId)) activeIds.Remove(playerId);

            string privateListener = ReadString(eventPayload, "privateAudienceHeroStringId", "");
            bool whispered = !string.IsNullOrWhiteSpace(privateListener);
            if (whispered)
            {
                if (!speakerHeroId.Equals(privateListener, StringComparison.OrdinalIgnoreCase))
                    return EmptyNpcRelationshipPromptContext("outside_private_audience");
                // The public floor can still name five active NPCs while one of them
                // is hearing a private aside. Only an explicit reference in that
                // listener's projected turn can bring another person into context.
                activeIds.IntersectWith(new[] { privateListener });
            }
            string turnText = ReadFirstString(eventPayload, "playerText", "text", "message");
            string playerWords = string.Join(" . ",DialogueService.AcceptedRelationshipSpeech(turnText));
            string inquiryWords = ReputationService.WitnessInquiryTopic(playerWords);
            string subjectWords = inquiryWords.Length==0 ? playerWords : inquiryWords;
            var mentionContext = eventPayload;
            if (subjectWords != turnText)
            {
                mentionContext = new Dictionary<string,object>(eventPayload) { ["playerText"]=subjectWords };
                mentionContext.Remove("text");
                mentionContext.Remove("message");
            }
            List<string> mentionedIds = ResolveMentionedRelationshipHeroIds(
                campaignId, mentionContext, speakerHeroId, playerId);
            foreach (string mentionedId in mentionedIds)
            {
                if (!profiles.ContainsKey(mentionedId))
                {
                    Dictionary<string, object> mentionedProfile =
                        CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaignId, mentionedId, "profile.json"));
                    if (mentionedProfile.Count > 0) profiles[mentionedId] = mentionedProfile;
                }
            }
            mentionedIds = mentionedIds.Where(profiles.ContainsKey).ToList();
            List<string> targetIds = activeIds
                .Where(x => !x.Equals(speakerHeroId, StringComparison.OrdinalIgnoreCase))
                .Concat(mentionedIds)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var scene = DialogueService.ConversationSceneSnapshot(mode, eventPayload);
            bool privateScene = whispered || ReadBool(scene, "private", false);
            var admitted = new HashSet<string>(ReadStringList(scene, "witnessIds"), StringComparer.OrdinalIgnoreCase);
            var audience = ReadDictionaryList(eventPayload, "sceneParticipants")
                .Select(p => ReadFirstString(p, "heroStringId", "heroId"))
                .Where(id => id.Length != 0 && !id.Equals(speakerHeroId, StringComparison.OrdinalIgnoreCase))
                .Where(id => !privateScene || id.Equals(playerId, StringComparison.OrdinalIgnoreCase)
                    || (!whispered && admitted.Contains(id)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(51).ToList();
            bool inquiry = !ReadBool(eventPayload, "officialMemoryFirewall", false) && inquiryWords.Length>0;
            var builder = new StringBuilder();
            var inquirySubjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var publicInquirySubjects = new List<Dictionary<string,object>>();
            bool namedInquiry = false;
            List<string> historyMentions = mentionedIds;
            if (inquiry)
            {
                using var lookup = ReignDatabase.OpenCampaignConnection(campaignId);
                namedInquiry = ReputationService.AppendWitnessInquiry(builder, inquirySubjects, lookup, campaignId,
                    speakerHeroId, playerId, eventPayload, inquiryWords, publicInquirySubjects);
                if (mentionedIds.Any(inquirySubjects.Contains))
                    historyMentions = mentionedIds.Where(id => !inquirySubjects.Contains(id)
                        || CharactersService.IdentityStateVerified(CharactersService.ReadAcquaintance(lookup, speakerHeroId, id))).ToList();
            }
            if (targetIds.Count == 0 && audience.Count == 0 && !namedInquiry)
                return EmptyNpcRelationshipPromptContext("no_other_active_npcs");

            Dictionary<string, object> historyGeneration =
                EnsureSharedRelationshipHistoriesForConversation(
                    campaignId, speakerHeroId, activeIds, historyMentions,
                    profiles, eventPayload);
            if (targetIds.Count != 0)
            {
                builder.AppendLine("NPC-TO-NPC RELATIONSHIP CONDUCT");
                builder.AppendLine(PromptService.LoadPromptTemplate("relationship_group_rules.txt").Trim());
            }
            List<Dictionary<string, object>> diagnostics = new List<Dictionary<string, object>>();
            HashSet<string> usedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var evidenceBudget = new RelationshipPromptEvidenceBudget();

            using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
            {
                EnsureMbtiRelationshipSchema(connection);
                CharactersService.EnsureIdentitySchema(connection);
                var identity = CharactersService.ReadAudienceAcquaintances(connection, speakerHeroId, audience);
                var pairs = RelationshipsStore.ReadPromptAudiencePairs(connection,
                    audience.Select(id => AmbientPairKey(speakerHeroId, id)).ToList())
                    .ToDictionary(row => ReadString(row, "pair_key", ""), StringComparer.OrdinalIgnoreCase);
                if (audience.Count > 0)
                {
                    var contact = RelationshipsStore.ReadDisclosureAudience(connection,DialogueService.ContinuityTimeline(eventPayload),
                        speakerHeroId,audience,ReadDouble(eventPayload,"worldDay",-1))
                        .ToDictionary(row=>ReadString(row,"id",""),StringComparer.OrdinalIgnoreCase);
                    AppendPresentRelationshipBrief(builder, eventPayload, speakerHeroId, playerId, audience, identity, pairs, privateScene,contact);
                }
                foreach (string targetId in targetIds)
                {
                    profiles.TryGetValue(targetId, out Dictionary<string, object> targetProfile);
                    targetProfile = targetProfile ?? new Dictionary<string, object> { ["heroStringId"] = targetId };
                    if (!identity.TryGetValue(targetId, out var acquaintance))
                        acquaintance = CharactersService.ReadAcquaintance(connection, speakerHeroId, targetId);
                    if (inquirySubjects.Contains(targetId) && !activeIds.Contains(targetId)
                        && !CharactersService.IdentityStateVerified(acquaintance)) continue;
                    Dictionary<string, object> identityView = CharactersService.BuildIdentityView(
                        acquaintance,
                        new Dictionary<string, object>
                        {
                            ["mode"] = mode,
                            ["canonicalName"] = ReadString(targetProfile, "name", ""),
                            ["subject"] = targetProfile,
                            ["appearance"] = ReadDictionary(targetProfile, "appearance") ?? new Dictionary<string, object>()
                        });
                    string label = FirstNonEmpty(ReadString(identityView, "usableName", ""), "the other person");
                    if (!usedLabels.Add(label))
                    {
                        label = label.StartsWith("the ", StringComparison.OrdinalIgnoreCase)
                            ? "the other " + label.Substring(4)
                            : "the other person known as " + label;
                        usedLabels.Add(label);
                    }

                    string pairKey = AmbientPairKey(speakerHeroId, targetId);
                    pairs.TryGetValue(pairKey, out var chemistry);
                    if (chemistry == null && !identity.ContainsKey(targetId))
                        chemistry = RelationshipsStore.SelectRelationshipPairChemistry8(connection, new Dictionary<string, object> { ["pair"] = pairKey }).FirstOrDefault();
                    bool speakerIsA = chemistry != null && ReadString(chemistry, "hero_a_id", "")
                        .Equals(speakerHeroId, StringComparison.OrdinalIgnoreCase);
                    int affinity = chemistry == null ? 0 : ReputationService.EffectiveDirectionalAffinity(chemistry, speakerIsA, 0);
                    string band = RelationshipBand(Clamp(affinity, -100, 100));
                    Dictionary<string, object> lifecycle = RelationshipLifecycleView(connection, speakerHeroId, targetId);
                    List<string> tags = ReadStringList(lifecycle, "tags")
                        .Where(IsPromptedRelationshipLifecycleTag)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    builder.AppendLine();
                    builder.AppendLine("Toward " + label + ":");
                    builder.AppendLine(PromptService.LoadPromptTemplate(RelationshipLevelPromptFile(band)).Trim());
                    foreach (string tag in tags)
                        builder.AppendLine(PromptService.LoadPromptTemplate(RelationshipTagPromptFile(tag)).Trim());
                    if (!inquirySubjects.Contains(targetId))
                    {
                        Dictionary<string, object> socialStanding = ReputationService.BuildKnownSocialStandingView(connection,
                            campaignId, ReadString(eventPayload, "timelineId", "main"), speakerHeroId, targetId,
                            CharactersService.IdentityStateVerified(acquaintance),
                            ReadDouble(eventPayload, "worldDay", 0d));
                        builder.AppendLine(ReputationService.BuildKnownSocialStandingPromptBlock(socialStanding));
                    }
                    string historyBlock = BuildSharedRelationshipHistoryPromptBlock(
                        connection, speakerHeroId, targetId, out List<string> historyIds, eventPayload, evidenceBudget);
                    if (!string.IsNullOrWhiteSpace(historyBlock))
                    {
                        builder.AppendLine(historyBlock);
                    }

                    diagnostics.Add(new Dictionary<string, object>
                    {
                        ["targetHeroStringId"] = targetId,
                        ["usableName"] = label,
                        ["identityState"] = ReadString(identityView, "identityState", "encountered_unknown"),
                        ["directionalAffinity"] = affinity,
                        ["relationshipBand"] = band,
                        ["lifecycleTags"] = tags,
                        ["presentInScene"] = activeIds.Contains(targetId),
                        ["mentionedWhileAbsent"] = !activeIds.Contains(targetId),
                        ["sharedRelationshipHistoryEligible"] = chemistry != null,
                        ["originalEvidenceScope"] = "speaker_owned_deduplicated_across_targets",
                        ["sharedRelationshipHistoryIds"] = historyIds,
                        ["sharedRelationshipHistoryCount"] = historyIds.Count
                    });
                }
            }

            builder.AppendLine();
            builder.AppendLine("AUDIENCE AND CONCEALMENT");
            builder.AppendLine(PromptService.LoadPromptTemplate("relationship_audience_rules.txt").Trim());
            string block = builder.ToString().Trim();
            return new Dictionary<string, object>
            {
                ["block"] = block,
                ["observerId"] = speakerHeroId,
                ["namedWitnessInquiry"] = namedInquiry,
                ["inquirySubjectIds"] = inquirySubjects.ToList(),
                ["publicInquirySubjects"] = publicInquirySubjects,
                ["targets"] = diagnostics,
                ["targetCount"] = diagnostics.Count,
                ["peoplePresentBesidesSpeaker"] = audience.Count,
                ["characterCount"] = block.Length,
                ["playerExcluded"] = diagnostics.All(x => !ReadString(x, "targetHeroStringId", "").Equals(playerId, StringComparison.OrdinalIgnoreCase)),
                ["historyGeneration"] = historyGeneration,
                ["reason"] = ""
            };
        }

        private static void AppendPresentRelationshipBrief(StringBuilder builder, Dictionary<string, object> payload,
            string speaker, string player, List<string> audience, Dictionary<string, Dictionary<string, object>> identity,
            Dictionary<string, Dictionary<string, object>> pairs, bool privateScene,
            Dictionary<string,Dictionary<string,object>> contact)
        {
            builder.AppendLine("PEOPLE HERE AND WHAT IS AT STAKE");
            int strangers = 0;
            foreach (string id in audience)
            {
                var acquaintance = identity[id];
                bool verified = CharactersService.IdentityStateVerified(acquaintance);
                bool claimed = ReadString(acquaintance, "identity_state", "") == "claimed";
                string name = verified || claimed ? ReadString(CharactersService.BuildIdentityView(acquaintance,
                    new Dictionary<string, object>()), "usableName", "") : "";
                bool isPlayer = id.Equals(player, StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(name) && !isPlayer) { strangers++; continue; }
                string label = string.IsNullOrWhiteSpace(name) ? "the person addressing you"
                    : verified ? name : "the person introduced as " + name;
                if (id.Equals(ReadString(payload, "hostHeroStringId", ""), StringComparison.OrdinalIgnoreCase))
                    label += " (the host)";
                pairs.TryGetValue(AmbientPairKey(speaker, id), out var pair);
                bool speakerIsA = ReadString(pair, "hero_a_id", "").Equals(speaker, StringComparison.OrdinalIgnoreCase);
                int affinity = ReputationService.EffectiveDirectionalAffinity(pair, speakerIsA, 0);
                string relationship = RelationshipBand(affinity).Replace('_', ' ');
                string source = ReadString(acquaintance, "verification_source", "");
                var bonds = new List<string>();
                if (source == "immediate_family") bonds.Add("your close kin");
                if (source == "same_clan") bonds.Add("of your clan");
                if (source == "own_sovereign") bonds.Add("your sovereign");
                if (ReadInt(pair, "divorced", 0) == 1) bonds.Add("your former spouse");
                else if (ReadInt(pair, "married", 0) == 1) bonds.Add("your spouse");
                if (ReadInt(pair, "affair_active", 0) == 1) bonds.Add("your clandestine lover");
                else if (ReadInt(pair, "lover_active", 0) == 1) bonds.Add("your lover");
                if (contact.TryGetValue(id,out var shared))
                {
                    string history=BondDescription(shared);
                    if (history.Length>0) bonds.Add(history);
                }
                builder.Append("- ").Append(label).Append(" — ").Append(relationship);
                if (bonds.Count > 0) builder.Append(", ").Append(string.Join(", ", bonds));
                builder.AppendLine(".");
            }
            if (strangers > 0) builder.AppendLine(strangers == 1 ? "One other person is unfamiliar to you."
                : strangers + " others are unfamiliar to you.");
            if (privateScene)
                builder.AppendLine("You can speak to this audience in confidence. Consider what each listener already knows.");
            else if (audience.Count > 1)
                builder.AppendLine("Those present can hear you. A familiar form of address, praise, an accusation, or an insult can be repeated. "
                    + "Consider public rank, marriage obligations and the effect on your house before speaking. "
                    + "Use a formal address, keep private feelings implicit, or knowingly risk the consequences when your motives warrant it.");
        }

        private static Dictionary<string, object> EmptyNpcRelationshipPromptContext(string reason)
        {
            return new Dictionary<string, object>
            {
                ["block"] = "",
                ["targets"] = new List<Dictionary<string, object>>(),
                ["targetCount"] = 0,
                ["characterCount"] = 0,
                ["playerExcluded"] = true,
                ["reason"] = reason ?? ""
            };
        }

        internal static bool IsPromptedRelationshipLifecycleTag(string tag)
        {
            return new[] { "lovers", "active_affair", "married", "estranged", "divorced" }
                .Contains(tag ?? "", StringComparer.OrdinalIgnoreCase);
        }

        private static string RelationshipLevelPromptFile(string band)
        {
            string normalized = new[] { "nemesis", "enemy", "rival", "irritant", "neutral", "acquaintance", "friend", "close_friend", "devoted", "bonded" }
                .Contains(band ?? "", StringComparer.OrdinalIgnoreCase) ? band.ToLowerInvariant() : "neutral";
            return "relationship_level_" + normalized + ".txt";
        }

        private static string RelationshipTagPromptFile(string tag)
        {
            string normalized = IsPromptedRelationshipLifecycleTag(tag) ? tag.ToLowerInvariant() : "married";
            return "relationship_tag_" + normalized + ".txt";
        }

        private static List<Dictionary<string, object>> RunNpcRelationshipPromptSelfTests()
        {
            List<Dictionary<string, object>> results = new List<Dictionary<string, object>>();
            Action<string, bool, string> add = (id, passed, summary) => results.Add(new Dictionary<string, object>
            {
                ["ok"] = true,
                ["passed"] = passed,
                ["suite"] = "npc_relationship_prompts",
                ["caseId"] = id,
                ["name"] = id,
                ["summary"] = summary,
                ["durationMs"] = 0
            });

            string campaignId = "rp_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            try
            {
                string pairKey = AmbientPairKey("speaker", "target");
                using (ReignDbConnection connection = ReignDatabase.OpenCampaignConnection(campaignId))
                {
                    EnsureMbtiRelationshipSchema(connection);
                    CharactersService.EnsureIdentitySchema(connection);
                    long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    RelationshipsStore.InsertRelationshipPairChemistry4(connection, new Dictionary<string, object> { ["pair"] = pairKey, ["ts"] = ts });
                    RelationshipsStore.InsertAcquaintances(connection, new Dictionary<string, object> { ["ts"] = ts });
                    RelationshipsStore.InsertRelationshipPairLifecycle(connection, new Dictionary<string, object> { ["pair"] = pairKey, ["ts"] = ts });
                }

                Dictionary<string, object> payload = new Dictionary<string, object>
                {
                    ["mode"] = "party_chat",
                    ["skipSharedRelationshipHistoryGeneration"] = true,
                    ["playerHeroStringId"] = "player",
                    ["activeHeroIds"] = new List<string> { "speaker", "target", "player" },
                    ["attendees"] = new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["heroStringId"] = "speaker", ["name"] = "Speaker Noble" },
                        new Dictionary<string, object> { ["heroStringId"] = "target", ["name"] = "Target Noble" },
                        new Dictionary<string, object> { ["heroStringId"] = "player", ["name"] = "Canonical Player Name" }
                    }
                };
                Dictionary<string, object> forward = BuildNpcRelationshipPromptContext(campaignId, "speaker", payload);
                Dictionary<string, object> targetDiagnostic = ReadDictionaryList(forward, "targets").FirstOrDefault() ?? new Dictionary<string, object>();
                add("directional_band_injected",
                    ReadString(targetDiagnostic, "relationshipBand", "") == "close_friend",
                    "The speaker-to-target score selects the 50 through 69 close-friend prompt.");
                add("lifecycle_tags_injected",
                    ReadStringList(targetDiagnostic, "lifecycleTags").SequenceEqual(new[] { "lovers", "active_affair" }),
                    "Only current lifecycle tags are selected for additional relationship behavior.");
                add("player_never_becomes_relationship_target",
                    ReadBool(forward, "playerExcluded", false)
                    && !ReadDictionaryList(forward, "targets").Any(x => ReadString(x, "targetHeroStringId", "") == "player"),
                    "The player is excluded from NPC-to-NPC relationship prompt targets.");

                Dictionary<string, object> reversePayload = new Dictionary<string, object>(payload)
                {
                    ["activeHeroIds"] = new List<string> { "target", "speaker", "player" }
                };
                Dictionary<string, object> reverse = BuildNpcRelationshipPromptContext(campaignId, "target", reversePayload);
                add("relationship_is_directional",
                    ReadString(ReadDictionaryList(reverse, "targets").FirstOrDefault(), "relationshipBand", "") == "rival",
                    "The reverse direction independently selects the -49 through -30 rival prompt.");

                Dictionary<string, object> single = BuildNpcRelationshipPromptContext(campaignId, "speaker",
                    new Dictionary<string, object>
                    {
                        ["mode"] = "social_event",
                        ["playerHeroStringId"] = "player",
                        ["activeHeroIds"] = new List<string> { "speaker", "player" },
                        ["attendees"] = ReadDictionaryList(payload, "attendees")
                    });
                add("single_npc_player_scene_unchanged",
                    ReadInt(single, "targetCount", -1) == 0 && string.IsNullOrWhiteSpace(ReadString(single, "block", "")),
                    "A scene containing only the speaker and player receives no NPC-to-NPC relationship block.");

                var crowded = new Dictionary<string, object>(payload)
                {
                    ["sceneParticipants"] = new[] { "speaker", "target", "player", "stranger" }
                        .Select(id => new Dictionary<string, object> { ["heroStringId"] = id, ["name"] = id + " private name" }).ToList()
                };
                var publicBrief = BuildNpcRelationshipPromptContext(campaignId, "speaker", crowded);
                string publicText = ReadString(publicBrief, "block", "");
                add("public_audience_uses_directed_knowledge",
                    ReadInt(publicBrief, "peoplePresentBesidesSpeaker", 0) == 3
                    && publicText.Contains("Target Noble — close friend") && publicText.Contains("One other person is unfamiliar")
                    && !publicText.Contains("stranger private name") && !publicText.Contains("Canonical Player Name"),
                    "The speaker sees known relationships, the person addressing them, and an unnamed bystander.");
                crowded["privateAudienceHeroStringId"] = "speaker";
                var whisperedBrief = BuildNpcRelationshipPromptContext(campaignId, "speaker", crowded);
                add("whisper_excludes_hearing_bystanders", ReadInt(whisperedBrief, "peoplePresentBesidesSpeaker", 0) == 1
                    && ReadInt(whisperedBrief, "targetCount", -1) == 0
                    && !ReadString(whisperedBrief, "block", "").Contains("Target Noble")
                    && !ReadString(whisperedBrief, "block", "").Contains("others are unfamiliar"),
                    "A private exchange excludes public bystanders from both the audience and the active relationship histories.");

                Dictionary<string, object> mentioned = BuildNpcRelationshipPromptContext(campaignId, "speaker",
                    new Dictionary<string, object>
                    {
                        ["mode"] = "dialogue",
                        ["skipSharedRelationshipHistoryGeneration"] = true,
                        ["playerHeroStringId"] = "player",
                        ["activeHeroIds"] = new List<string> { "speaker", "player" },
                        ["mentionedHeroIds"] = new List<string> { "target" },
                        ["attendees"] = ReadDictionaryList(payload, "attendees")
                    });
                Dictionary<string, object> mentionedTarget =
                    ReadDictionaryList(mentioned, "targets").FirstOrDefault() ?? new Dictionary<string, object>();
                add("individual_chat_includes_discussed_npc_relationship",
                    ReadInt(mentioned, "targetCount", 0) == 1
                    && ReadString(mentionedTarget, "targetHeroStringId", "") == "target"
                    && ReadBool(mentionedTarget, "mentionedWhileAbsent", false)
                    && !ReadBool(mentionedTarget, "presentInScene", true),
                    "Individual chat receives the speaker's directional relationship context when the player discusses an absent NPC.");

                Dictionary<string, object> positiveApproach = WorldSimulationService.SocialEventApproachScore(50, 80);
                var namesakes = TestDict("playerText", "Debana would like the next dance.", "activeHeroIds", new[] { "speaker", "present" },
                    "actionResolutionIndex", TestDict("heroes", new[] {
                        TestDict("heroStringId", "present", "name", "Debana"), TestDict("heroStringId", "absent1", "name", "Debana"),
                        TestDict("heroStringId", "absent2", "name", "Debana") }));
                add("shared_name_prefers_present_person", ResolveMentionedRelationshipHeroIds(campaignId, namesakes, "speaker", "player").SequenceEqual(new[] { "present" }),
                    "A present Debana does not import absent namesakes into relationship context.");
                namesakes["activeHeroIds"] = new[] { "speaker" };
                add("ambiguous_absent_name_does_not_expand_all_candidates", ResolveMentionedRelationshipHeroIds(campaignId, namesakes, "speaker", "player").Count == 0,
                    "An unresolved shared name does not invent a relationship target.");
                namesakes["mentionedHeroIds"] = new[] { "absent2" };
                add("explicit_absent_id_disambiguates_name", ResolveMentionedRelationshipHeroIds(campaignId, namesakes, "speaker", "player").SequenceEqual(new[] { "absent2" }),
                    "An explicit absent identity remains eligible.");
                Dictionary<string, object> negativeApproach = WorldSimulationService.SocialEventApproachScore(50, -80);
                add("player_relation_modifies_approach",
                    ReadInt(positiveApproach, "relationshipModifier", 0) == 24
                    && ReadInt(positiveApproach, "adjustedBoldness", 0) == 74
                    && ReadInt(negativeApproach, "relationshipModifier", 0) == -24
                    && ReadInt(negativeApproach, "adjustedBoldness", 0) == 26,
                    "Player relation contributes a signed thirty-percent modifier to social-event approach boldness.");
            }
            catch (Exception ex)
            {
                add("npc_relationship_prompt_self_test_exception", false, ex.Message);
            }
            finally
            {
                PersistenceService.TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaignId));
            }
            return results;
        }
    }
}
