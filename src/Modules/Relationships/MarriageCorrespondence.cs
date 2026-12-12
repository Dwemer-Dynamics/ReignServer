using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Relationships;
using Reign.Shared;

namespace ReignServer
{
    internal static partial class RelationshipsService
    {
        // A client timeout can re-submit the same offer while its first draft is still in flight.
        // Bound the lock set, never hold a campaign connection across a provider call, and
        // repeat the normal timeline/deduplication checks before committing the final body.
        private static readonly object[] InvitationLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

        private static Dictionary<string, object> DispatchMarriageInvitation(Dictionary<string, object> payload,
            Func<Dictionary<string, object>, string> compose)
        {
            string id = ReadString(payload, "reason", "");
            lock (InvitationLocks[(uint)id.GetHashCode() % InvitationLocks.Length])
            {
                if (!ReadBool(payload, "composeMarriageInvitation", false)) return CorrespondenceDispatchCore(payload);
                var existing = CorrespondenceDispatchCore(payload, lookupOnly: true);
                if (existing != null) return existing;

                string body = ReadString(payload, "body", "");
                string marker = "\n\n" + MarriageInvitationText.Fallback + "\n\n";
                int index = body.IndexOf(marker, StringComparison.Ordinal);
                if (index >= 0 && index == body.LastIndexOf(marker, StringComparison.Ordinal))
                {
                    try
                    {
                        string appeal = compose(payload);
                        if (!string.IsNullOrEmpty(appeal))
                            body = body.Remove(index + 2, MarriageInvitationText.Fallback.Length).Insert(index + 2, appeal);
                    }
                    catch (PersistenceService.CampaignRequestReplacedException) { throw; }
                    catch (Exception)
                    {
                        // A missing profile, unavailable provider or bad response must not strand a courier.
                        // Never log a private profile or raw provider error in campaign correspondence.
                    }
                }
                return CorrespondenceDispatchCore(new Dictionary<string, object>(payload) { ["body"] = body });
            }
        }

        private static string ComposeMarriageAppeal(Dictionary<string, object> payload)
        {
            string campaign = ReadString(payload, "campaignId", "");
            string sender = ReadString(payload, "senderId", "");
            string player = ReadString(payload, "recipientId", "");
            string timeline = ReadString(payload, "timelineId", "");
            Dictionary<string, object> snapshot, relation;
            using (var db = ReignDatabase.OpenCampaignConnection(campaign))
            {
                var action = RelationshipsStore.SelectRelationshipDirectorActions6(db,
                    TestDict("id", ReadString(payload, "reason", ""))).FirstOrDefault();
                if (action == null || ReadString(action, "action_type", "") != "player_marriage_offer") return "";
                var data = TryParseStrictJsonObject(ReadString(action, "payload_json", ""));
                if (data == null || ReadString(data, "timelineId", "") != timeline
                    || ReadString(data, "leaderAId", "") != sender || ReadString(data, "leaderBId", "") != player) return "";
                var evaluation = RelationshipsStore.SelectMarriageEvaluations8(db,
                    TestDict("id", ReadString(data, "evaluationId", ""))).FirstOrDefault();
                if (evaluation == null || ReadString(evaluation, "timeline_id", "") != timeline
                    || ReadString(evaluation, "leader_a_id", "") != sender || ReadString(evaluation, "leader_b_id", "") != player
                    || ReadString(evaluation, "hero_a_id", "") != ReadString(action, "actor_id", "")
                    || ReadString(evaluation, "hero_b_id", "") != ReadString(action, "target_id", "")) return "";
                snapshot = TryParseStrictJsonObject(ReadString(evaluation, "payload_json", ""));
                relation = RelationshipsStore.SelectRelationships3(db, TestDict("subject", sender, "target", player)).FirstOrDefault();
            }

            Dictionary<string, object> File(string name) =>
                CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaign, sender, name));
            var voice = File("voice.json");
            var traits = ReadDictionary(File("traits.json"), "visibleBannerlordTraits") ?? TestDict();
            var motivations = File("motivations.json");
            var context = InvitationContext(snapshot, sender, player, voice, traits, motivations, relation);
            if (context == null) return "";
            var envelope = DialogueService.BuildSimplePromptEnvelope("correspondence", "marriage_invitation",
                MarriageLetter.Instructions, Json.Serialize(context));
            var request = TestDict("campaignId", campaign, "heroStringId", sender, "requestType", "correspondence",
                "messages", envelope.Messages, "temperature", 0.75d, "maxTokens", 480, "singleProviderAttempt", true,
                "response_format", TestDict("type", "json_object"));
            OperationsService.EnsureCorrelationId(request);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var result = LlmProviderService.ChatWithLlm(request, null, () => started.Elapsed >= TimeSpan.FromSeconds(30));
            if (started.Elapsed >= TimeSpan.FromSeconds(30) || !ReadBool(result, "ok", false)) return "";
            return ReadMarriageAppeal(ReadString(result, "content", ""));
        }

        private static string ReadMarriageAppeal(string content)
        {
            var draft = content.Length > 1500 ? null : TryParseStrictJsonObject(content);
            return draft != null && draft.Count == 1 && draft.TryGetValue("appeal", out var appeal) && appeal is string text
                ? MarriageLetter.Appeal(text) : "";
        }

        // Project only coarse style signals. Never serialize names, personal memories, private
        // goals, raw relationship scores, agreement clauses or the director's preliminary fee.
        private static Dictionary<string, object> InvitationContext(Dictionary<string, object> snapshot, string sender,
            string player, Dictionary<string, object> voice, Dictionary<string, object> traits,
            Dictionary<string, object> motivations, Dictionary<string, object> relation)
        {
            if (snapshot == null) return null;
            var a = ReadDictionary(snapshot, "heroA");
            var b = ReadDictionary(snapshot, "heroB");
            if (a == null || b == null || voice.Count == 0) return null;
            string Role(Dictionary<string, object> person, string leader) =>
                ReadString(person, "heroStringId", "") == leader ? "self" :
                ReadString(person, "fatherId", "") == leader || ReadString(person, "motherId", "") == leader
                    ? "child" : "clan member";
            string style = ReadString(voice, "nativeVoice", "") + " " + ReadString(voice, "speechStyle", "");
            string dreams = string.Join(" ", ReadStringList(motivations, "dreams"));
            string[] Matching(string text, params string[] cues) =>
                cues.Where(c => text.IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            // Only broad aptitudes from the two participants in the evaluated match.
            // No raw levels, private profile text, hidden traits or invented biography.
            string[] Strengths(Dictionary<string, object> person)
            {
                var skills = ReadDictionary(person, "skills");
                return new[] { "leadership", "riding", "steward", "tactics", "charm", "medicine", "engineering" }
                    .Where(skill => ReadInt(skills, skill, 0) >= 100).Take(3).ToArray();
            }
            return TestDict("writerProposesFor", Role(a, sender), "recipientConsideringFor", Role(b, player),
                "writerSideStrengths", Strengths(a), "recipientSideStrengths", Strengths(b),
                "voice", Matching(style, "ironic", "humor", "practical", "blunt", "formal", "warm", "quiet", "restrained", "stern", "poetic"),
                "imagery", Matching(dreams, "home", "generations", "independent", "honor", "wealth", "peace", "family", "freedom"),
                "temperament", new[] { "valor", "generosity", "honor", "mercy", "calculating" }
                    .Where(k => ReadInt(traits, k, 0) != 0).Select(k => (ReadInt(traits, k, 0) > 0 ? "high " : "low ") + k).ToArray(),
                "register", relation == null ? "formal" :
                    ReadDouble(relation, "resentment", 0) > 20 || ReadDouble(relation, "trust", 0) < 0 ? "guarded" :
                    ReadDouble(relation, "trust", 0) > 25 ? "warm" : "courteous");
        }
    }
}
