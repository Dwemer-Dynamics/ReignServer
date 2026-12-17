using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Reign.Shared;

namespace ReignServer
{
    internal static partial class RelationshipsService
    {
        private const int MinimumJealousyAffinity = 15;
        private const int MaximumPatrolDiagnostics = 24;

        internal const string JealousyApproachPrompt = @"You requested this meeting because the player has neglected you while giving particular other people attention. You speak FIRST; the player has accepted an invitation, not uttered a greeting or apology. In your first spoken reply, explain that you feel overlooked and NAME the primary rival in the authoritative brief, connecting their repeated attention to your own unmet wish for time. Use the supplied intensity: slight means a gentle request; moderate means clear disappointment; strong means pointed hurt or irritation; huge means deep resentment, still governed by your patience, pride, tact and existing relationship. Use only the individually witnessed days supplied for each rival. Never pool everyone into one rival, invent an affair, romance, promise, private conversation or motive. Do not read numerical scores aloud. Subsequent replies respond to the player without repeating the opening accusation. Return approachOpeningEvidence containing primaryRivalId, severityLevel and rivalDays (a map of any mentioned rival IDs to their exact witnessed day counts).";

        // Owned by campaign migration 2. Callers keep this guard for connections
        // whose campaign has not completed the migration runner in this process.
        internal static void EnsurePlayerApproachSchema(ReignDbConnection c)
        {
            if (PersistenceService.IsCampaignMigrationReady(c, PersistenceService.PlayerApproachSchemaMigrationVersion)) return;
            ApplyPlayerApproachSchemaDdl(c);
        }

        internal static void ApplyPlayerApproachSchemaDdl(ReignDbConnection c)
        {
            RelationshipsSchema.CreatePlayerAttentionEvents(c);
            RelationshipsSchema.CreatePlayerApproachState(c);
        }

        internal static Dictionary<string, object> ApproachState(ReignDbConnection c, string timeline, string key) =>
            TryParseJsonObject(ReadString(RelationshipsStore.SelectPlayerApproachState(c, TestDict("timeline", timeline, "key", key)).FirstOrDefault(), "value_json", "{}")) ?? TestDict();

        private static bool HasRecordedApproachContact(Dictionary<string, object> contact) =>
            !string.IsNullOrWhiteSpace(ReadString(contact, "exchange", ""));

        private static int? DirectionalApproachAffinity(ReignDbConnection c, string npc, string player)
        {
            var pair = RelationshipsStore.SelectRelationshipPairChemistry18(c, TestDict("pair", AmbientPairKey(npc, player))).FirstOrDefault();
            if (pair == null) return null;
            return ReadInt(pair, ReadString(pair, "hero_a_id", "") == npc ? "affinity_a_to_b" : "affinity_b_to_a", 0);
        }

        private static void PutApproachState(ReignDbConnection c, string timeline, string key, Dictionary<string, object> value) =>
            RelationshipsStore.UpsertPlayerApproachState(c, TestDict("timeline", timeline, "key", key, "value", Json.Serialize(value)));

        private static Dictionary<string, object> AcceptedAttentionRequest(ReignDbConnection c, string timeline, string id, string player, string hero)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            var request = ApproachState(c, timeline, "request:" + id);
            return ReadString(request, "requestId", "") == id && ReadString(request, "status", "") == "accepted"
                && ReadString(request, "playerId", "") == player
                && ReadDictionaryList(request, "heroes").Any(h => ReadString(h, "heroId", "") == hero) ? request : null;
        }

        internal static bool AcceptsApproachSightingReply(string campaign, string hero, Dictionary<string, object> payload)
        {
            if (ReadBool(payload, "approachOpening", false) || ReadBool(payload, "authoritativeApproachOpening", false)
                || ReadBool(payload, "rescueOpening", false) || ReadString(payload, "turnType", "") == "npc_approach_opening")
                return false;
            string id = ReadString(payload, "approachRequestId", "");
            if (id.Length == 0) return true;
            string player = ReadFirstString(payload, "playerHeroStringId", "mainHeroStringId", "playerId");
            using var connection = ReignDatabase.OpenCampaignConnection(campaign);
            EnsurePlayerApproachSchema(connection);
            var request = AcceptedAttentionRequest(connection, DialogueService.ContinuityTimeline(payload), id, player, hero);
            return ReadStringList(request, "heard").Contains(hero);
        }

        private static bool IsJealousyFollowUp(ReignDbConnection c, string timeline, string session, string player, string hero)
        {
            if (string.IsNullOrWhiteSpace(session)) return false;
            var first = RelationshipsStore.SelectAcceptedSessionOpening(c, TestDict("session", session, "player", player, "hero", hero)).FirstOrDefault();
            if (first == null) return false;
            var opening = TryParseJsonObject(ReadString(first, "payload_json", "{}"));
            if (!ReadBool(opening, "authoritativeApproachOpening", false) || DialogueService.ContinuityTimeline(opening) != timeline) return false;
            var request = AcceptedAttentionRequest(c, timeline, ReadString(opening, "approachRequestId", ""), player, hero);
            if (ReadString(request, "kind", "") != "shared" || !ReadStringList(request, "heard").Contains(hero)) return false;
            // Older accepted invitations have no source binding. Require the server's saved opening kind for those.
            string boundSource = ReadString(request, "openingSourceId", "");
            return boundSource.Length > 0 ? boundSource == ReadString(first, "turn_id", "")
                : ReadString(opening, "authoritativeApproachKind", "") == "shared";
        }

        // Runs on the accepted-source transaction: observations and contact resets
        // can never outlive a rolled-back reply. Presence is captured on the game thread.
        internal static Dictionary<string, object> RecordAcceptedPlayerAttention(ReignDbConnection c, DialogueService.AcceptedConversationUnit unit,
            List<Dictionary<string, object>> sourceRows, PlayerApproachOptions options = null)
        {
            string mode = ReadFirstString(unit.Payload, "channel", "conversationMode");
            if (mode.Contains("letter") || mode.Contains("correspondence") || DialogueService.IsTechnicalConversationNotice(unit.Reply))
                return TestDict("status", "excluded");
            var presence = ReadDictionaryList(unit.Payload, "playerAttentionPresence");
            var speaker = presence.FirstOrDefault(p => ReadString(p, "heroId", "") == unit.Hero);
            if (speaker == null || unit.Hero == unit.Player) return TestDict("status", "no_native_presence");
            EnsurePlayerApproachSchema(c);
            string timeline = DialogueService.ContinuityTimeline(unit.Payload);
            int day = (int)Math.Floor(ReadDouble(unit.Payload, "worldDay", 0d));
            string exchange = ReadFirstString(unit.Payload, "sceneTurnId", "exchangeId", "turnId");
            var npcSource = sourceRows.LastOrDefault(r => ReadString(r, "speaker_id", "") == unit.Hero);
            string source = ReadString(npcSource, "turn_id", "");
            if (source.Length == 0) throw new InvalidOperationException("Attention requires accepted NPC source evidence.");
            // Individual requests need no group sceneTurnId. Empty exchange keys
            // would exclude every later individual conversation after contact.
            exchange = FirstNonEmpty(exchange, unit.EventId, source);
            var scopes = ReadStringList(speaker, "scopes");
            options ??= SettingsService.ReadPlayerApproachOptions();
            string requestId = ReadString(unit.Payload, "approachRequestId", "");
            var request = AcceptedAttentionRequest(c, timeline, requestId, unit.Player, unit.Hero);
            bool shared = ReadString(request, "kind", "") == "shared";
            bool jealousyOpening = shared && unit.EventType == "dialogue_turn" && string.IsNullOrWhiteSpace(unit.PlayerText)
                && ReadBool(unit.Payload, "authoritativeApproachOpening", false) && !ReadStringList(request, "heard").Contains(unit.Hero);
            // Follow-ups may lack the request ID or carry a stale one. Trust the accepted opening
            // of the actual source session. Skip insertion so an ordinary chat can still count today.
            bool witness = options.TrackAttention && !jealousyOpening && !(unit.EventType == "dialogue_turn"
                && IsJealousyFollowUp(c, timeline, ReadString(npcSource, "session_id", ""), unit.Player, unit.Hero));
            int observed = 0;
            foreach (var observer in presence.Take(512).Where(p => witness && ReadBool(p, "alive", false)))
            {
                string id = ReadString(observer, "heroId", "");
                if (id.Length == 0 || id == unit.Hero || id == unit.Player || !ReadStringList(observer, "scopes").Intersect(scopes).Any()) continue;
                RelationshipsStore.InsertOrIgnorePlayerAttentionEvents(c, TestDict("timeline", timeline, "player", unit.Player, "observer", id, "target", unit.Hero, "day", day,
                        "name", unit.HeroName, "location", unit.Location ?? "", "exchange", exchange, "source", source,
                        "ts", unit.Timestamp, "text", "On day " + day + ", the player spent time talking to " + unit.HeroName + " at " + unit.Location + "."));
                observed++;
            }
            long sequence = ReadLong(RelationshipsStore.SelectPlayerAttentionEvents(c).First(), "sequence", 0);
            PutApproachState(c, timeline, "contact:" + unit.Player + ":" + unit.Hero,
                TestDict("sequence", sequence, "exchange", exchange, "day", day));
            PutApproachState(c, timeline, "cadence:" + unit.Player + ":" + unit.Hero, TestDict("day", day, "sharedDays", 0));
            if (request != null && (!shared || jealousyOpening))
            {
                var heard = ReadStringList(request, "heard");
                if (!heard.Contains(unit.Hero)) heard.Add(unit.Hero);
                request["heard"] = heard;
                if (jealousyOpening) request["openingSourceId"] = source;
                PutApproachState(c, timeline, "request:" + requestId, request);
            }
            return TestDict("status", "committed", "observers", observed, "sourceId", source, "trackingDisabled", !options.TrackAttention);
        }

        internal static Dictionary<string, object> PlayerApproachEvaluateApi(Dictionary<string, object> p, PlayerApproachOptions options = null,
            Func<int> patrolRoll = null)
        {
            string campaign = ReadString(p, "campaignId", "default"), timeline = DialogueService.ContinuityTimeline(p), player = ReadString(p, "playerId", "");
            string kind = ReadString(p, "kind", "shared");
            double worldDay = ReadDouble(p, "worldDay", -1);
            if (player.Length == 0 || worldDay < 0 || double.IsNaN(worldDay) || double.IsInfinity(worldDay)
                || !new[] { "shared", "keep", "patrol" }.Contains(kind)) return TestDict("ok", false, "error", "Invalid approach scope.");
            options ??= SettingsService.ReadPlayerApproachOptions();
            if (!options.Allows(kind)) return TestDict("ok", true, "status", "disabled", "requests", new List<Dictionary<string, object>>());
            int day = (int)Math.Floor(worldDay);
            lock (CampaignRelationshipWriteLock(campaign))
            using (var c = ReignDatabase.OpenCampaignConnection(campaign))
            {
                EnsurePlayerApproachSchema(c); EnsureMbtiRelationshipSchema(c);
                RelationshipsStore.Begin2(c);
                try
                {
                    var winners = new List<Dictionary<string, object>>();
                    var diagnostics = new List<Dictionary<string, object>>();
                    var random = new Random();
                    if (kind == "keep" && ApproachState(c, timeline, "keep-group:" + player + ":" + day).Count > 0)
                        return FinishApproachEvaluation(c, TestDict("ok", true, "requests", winners, "status", "daily_group_used"));
                    if (kind == "patrol" && ApproachState(c, timeline, "patrol-start:" + player + ":" + day).Count > 0)
                        return FinishApproachEvaluation(c, TestDict("ok", true, "requests", winners, "status", "daily_pursuit_used"));
                    var candidates = ReadDictionaryList(p, "candidates").Take(512).GroupBy(x => ReadString(x, "heroId", "")).Select(g => g.First());
                    foreach (var candidate in candidates)
                    {
                        string hero = ReadString(candidate, "heroId", "");
                        if (kind == "patrol")
                        {
                            var patrol = EvaluatePatrolCandidate(c, timeline, player, worldDay, day, candidate,
                                PlayerApproachPolicy.PatrolApproachChance(ReadInt(p, "healthyPartyMembers", 0)),
                                patrolRoll ?? (() => random.Next(1, 101)), diagnostics);
                            if (patrol != null) winners.Add(patrol);
                            continue;
                        }
                        if (hero.Length == 0 || hero == player || !ReadBool(candidate, "alive", false) || !ReadBool(candidate, "adult", false)
                            || !ReadBool(candidate, "free", false) || !ReadBool(candidate, "coPresent", false)) continue;
                        if (kind == "shared" && !ReadBool(candidate, "known", false)) continue;
                        if (kind != "shared" && !ReadBool(candidate, "isLord", false)) continue;
                        string check = "check:" + kind + ":" + player + ":" + hero + ":" + day;
                        if (ApproachState(c, timeline, check).Count > 0) continue;
                        var contact = ApproachState(c, timeline, "contact:" + player + ":" + hero);
                        // Native familiarity alone does not establish contact with this NPC.
                        if (kind == "shared" && !HasRecordedApproachContact(contact)) continue;
                        int? directionalAffinity = DirectionalApproachAffinity(c, hero, player);
                        if (kind == "shared" && directionalAffinity.GetValueOrDefault() < MinimumJealousyAffinity) continue;
                        int affinity = directionalAffinity ?? ReadInt(candidate, "nativeRelation", 0);
                        var traits = CampaignFileService.ReadJsonObject(CampaignFileService.CharacterFile(campaign, hero, "traits.json"));
                        if (traits == null || traits.Count == 0) traits = CharactersService.BuildTraitDocument(ReadDictionary(candidate, "profile"));
                        double jealousy = RelationshipTraitPercent(traits, "jealousy"), patience = RelationshipTraitPercent(traits, "patience");
                        double boldness = RelationshipTraitPercent(traits, "boldness"), pride = RelationshipTraitPercent(traits, "pride"), irritability = RelationshipTraitPercent(traits, "irritability");
                        var rivals = RelationshipsStore.SelectPlayerAttentionEvents2(c, TestDict("timeline", timeline, "player", player, "hero", hero,
                            "sequence", ReadLong(contact, "sequence", 0), "exchange", ReadString(contact, "exchange", "")))
                            .Select(r => TestDict("heroId", ReadString(r, "target_id", ""), "name", ReadString(r, "target_name", ""), "days", ReadInt(r, "days", 0),
                                "score", ReadInt(r, "days", 0) * PlayerApproachPolicy.Sensitivity(jealousy, patience),
                                "firstDay", ReadInt(r, "first_day", 0), "lastDay", ReadInt(r, "last_day", 0),
                                "sourceIds", DialogueService.TextListFromJson(ReadString(r, "source_ids_json", "[]")), "sourceCoverage", "latest_64_sources_full_day_count"))
                            .OrderByDescending(r => ReadDouble(r, "score", 0)).ThenBy(r => ReadString(r, "heroId", ""), StringComparer.Ordinal).ToList();
                        double score = PlayerApproachPolicy.NeglectScore(rivals.Select(r => ReadInt(r, "days", 0)), jealousy, patience);
                        int level = PlayerApproachPolicy.NeglectLevel(score), interval = PlayerApproachPolicy.SharedDayInterval(jealousy, patience);
                        if (kind == "shared")
                        {
                            var cadence = ApproachState(c, timeline, "cadence:" + player + ":" + hero);
                            int shared = ReadInt(cadence, "sharedDays", 0) + (ReadInt(cadence, "day", -1) == day ? 0 : 1);
                            bool due = shared >= interval;
                            PutApproachState(c, timeline, "cadence:" + player + ":" + hero, TestDict("day", day, "sharedDays", due ? 0 : shared));
                            if (!due) continue;
                        }
                        int chance = kind == "shared" ? PlayerApproachPolicy.NeglectApproachChance(jealousy, patience, boldness, level, affinity,
                                ReadInt(rivals.FirstOrDefault(), "days", 0))
                            : PlayerApproachPolicy.KeepApproachChance(affinity, ReadDouble(p, "playerRenown", 0));
                        int roll = random.Next(1, 101);
                        var result = TestDict("heroId", hero, "chance", chance, "roll", roll, "day", day);
                        PutApproachState(c, timeline, check, result); diagnostics.Add(result);
                        if (roll > chance) continue;
                        winners.Add(TestDict("heroId", hero, "name", ReadString(candidate, "name", hero), "rivals", rivals,
                            "primaryRival", rivals.FirstOrDefault() ?? TestDict(), "neglectScore", score, "severityLevel", level,
                            "severity", PlayerApproachPolicy.NeglectLabel(level), "lastContact", contact, "jealousy", jealousy, "patience", patience,
                            "boldness", boldness, "pride", pride, "irritability", irritability, "affinity", affinity,
                            "location", ReadString(candidate, "location", ""), "partyId", ReadString(candidate, "partyId", ""),
                            "distance", ReadDouble(candidate, "distance", 0), "known", ReadBool(candidate, "known", false),
                            "penalty", kind == "shared" ? PlayerApproachPolicy.NeglectRefusalPenalty(level, jealousy, patience)
                                : random.Next(1, 6)));
                    }
                    if (kind == "patrol")
                    {
                        winners = winners.OrderBy(w => ReadDouble(w, "distance", 0)).ThenBy(w => ReadString(w, "partyId", ""), StringComparer.Ordinal).Take(1).ToList();
                        string selectedHero = ReadString(winners.FirstOrDefault(), "heroId", "");
                        foreach (var check in diagnostics.Where(d => ReadString(d, "status", "") == "passed"))
                            check["status"] = ReadString(check, "heroId", "") == selectedHero ? "selected" : "nearer_patrol_selected";
                    }
                    if (kind == "keep")
                    {
                        // Uniform selection without replacement, including tied input order.
                        for (int i = winners.Count - 1; i > 0; i--)
                        {
                            int selected = random.Next(i + 1);
                            var value = winners[i]; winners[i] = winners[selected]; winners[selected] = value;
                        }
                        winners = winners.Take(PlayerApproachPolicy.MaximumKeepSpeakers).ToList();
                    }
                    var requests = new List<Dictionary<string, object>>();
                    foreach (var group in kind == "shared" ? winners.Select(w => new List<Dictionary<string, object>> { w })
                        : winners.Count > 0 ? new[] { winners }.AsEnumerable() : Enumerable.Empty<List<Dictionary<string, object>>>())
                    {
                        string id = Guid.NewGuid().ToString("N");
                        var request = TestDict("requestId", id, "kind", kind, "playerId", player, "worldDay", worldDay, "calendarDay", day,
                            "heroes", group, "status", "pending", "heard", new List<string>(), "policy", PlayerApproachPolicy.Version);
                        if (kind == "keep") request["playerRenown"] = ReadDouble(p, "playerRenown", 0);
                        PutApproachState(c, timeline, "request:" + id, request); requests.Add(request);
                        if (kind == "keep") PutApproachState(c, timeline, "keep-group:" + player + ":" + day, TestDict("requestId", id));
                        if (kind == "patrol") PutApproachState(c, timeline, "patrol-start:" + player + ":" + day, TestDict("requestId", id));
                    }
                    return FinishApproachEvaluation(c, TestDict("ok", true, "requests", requests, "checks", diagnostics));
                }
                catch { RelationshipsStore.Rollback(c); throw; }
            }
        }

        private static Dictionary<string, object> EvaluatePatrolCandidate(ReignDbConnection c, string timeline, string player,
            double worldDay, int day, Dictionary<string, object> candidate, int chance, Func<int> rollPatrol,
            List<Dictionary<string, object>> diagnostics)
        {
            string hero = ReadString(candidate, "heroId", ""), party = ReadString(candidate, "partyId", "");
            double distance = ReadDouble(candidate, "distance", -1), anchorDistance = ReadDouble(candidate, "anchorDistance", -1);
            void Record(string status, Dictionary<string, object> roll = null)
            {
                if (diagnostics.Count >= MaximumPatrolDiagnostics) return;
                var entry = TestDict("heroId", hero, "partyId", party, "status", status);
                if (distance >= 0 && !double.IsInfinity(distance)) entry["distance"] = distance;
                if (anchorDistance >= 0 && !double.IsInfinity(anchorDistance)) entry["anchorDistance"] = anchorDistance;
                if (roll != null) { entry["roll"] = roll["roll"]; entry["chance"] = roll["chance"]; }
                diagnostics.Add(entry);
            }
            string rejection = hero.Length == 0 || hero == player || party.Length == 0 || !ReadBool(candidate, "alive", false)
                || !ReadBool(candidate, "adult", false) || !ReadBool(candidate, "free", false)
                || !ReadBool(candidate, "coPresent", false) || !ReadBool(candidate, "isLord", false) ? "ineligible_party"
                : ReadBool(candidate, "hostile", true) ? "hostile"
                : ReadBool(candidate, "protected", true) ? "protected"
                : !ReadBool(candidate, "patrolling", false) ? "not_patrolling"
                : !PlayerApproachPolicy.PatrolWithinDistance(distance, PlayerApproachPolicy.PatrolAreaRadius)
                    || !PlayerApproachPolicy.PatrolWithinDistance(anchorDistance, PlayerApproachPolicy.PatrolAreaRadius) ? "out_of_range" : "";
            if (rejection.Length > 0) { Record(rejection); return null; }
            string check = "check:patrol:" + player + ":" + hero + ":" + day;
            if (ApproachState(c, timeline, check).Count > 0) { Record("already_rolled"); return null; }
            if (PatrolContactOnCooldown(c, timeline, player, hero, worldDay)) { Record("contact_cooldown"); return null; }
            int roll = rollPatrol();
            var result = TestDict("heroId", hero, "chance", chance, "roll", roll, "day", day);
            PutApproachState(c, timeline, check, result);
            Record(roll <= chance ? "passed" : "missed", result);
            if (roll > chance) return null;
            bool contactKnown = HasRecordedApproachContact(ApproachState(c, timeline, "contact:" + player + ":" + hero));
            int relation = DirectionalApproachAffinity(c, hero, player) ?? ReadInt(candidate, "nativeRelation", 0);
            return TestDict("heroId", hero, "name", ReadString(candidate, "name", hero), "partyId", party,
                "anchor", ReadString(candidate, "anchor", ""), "reason", PlayerApproachPolicy.PatrolReason(contactKnown, relation),
                "known", contactKnown, "relation", relation, "distance", distance);
        }

        private static bool PatrolContactOnCooldown(ReignDbConnection c, string timeline, string player, string hero, double worldDay)
        {
            var last = ApproachState(c, timeline, "patrol-last:" + hero);
            double previous = ReadDouble(last, "day", -1000);
            if (worldDay - previous >= PlayerApproachPolicy.PatrolCooldownDays) return false;
            if (ReadString(last, "requestId", "").Length > 0) return true;
            // Legacy rows recorded the pursuit start. Only resolved encounters demonstrate legacy contact.
            string id = ReadString(ApproachState(c, timeline, "patrol-start:" + player + ":" + (int)Math.Floor(previous)), "requestId", "");
            if (id.Length == 0) return false;
            var request = ApproachState(c, timeline, "request:" + id);
            string status = ReadString(request, "status", "");
            return (status == "accepted" || status == "refused")
                && ReadDictionaryList(request, "heroes").Any(h => ReadString(h, "heroId", "") == hero);
        }

        private static Dictionary<string, object> FinishApproachEvaluation(ReignDbConnection c, Dictionary<string, object> result)
        { RelationshipsStore.Commit(c); return result; }

        internal static Dictionary<string, object> PlayerApproachDecisionApi(Dictionary<string, object> p, PlayerApproachOptions options = null)
        {
            string campaign = ReadString(p, "campaignId", "default"), timeline = DialogueService.ContinuityTimeline(p), id = ReadString(p, "requestId", "");
            string choice = ReadString(p, "choice", "");
            if (id.Length == 0 || !new[] { "accept", "refuse", "cancel", "acknowledge", "contact" }.Contains(choice)) return TestDict("ok", false, "error", "Invalid approach decision.");
            lock (CampaignRelationshipWriteLock(campaign))
            using (var c = ReignDatabase.OpenCampaignConnection(campaign))
            {
                EnsurePlayerApproachSchema(c); EnsureMbtiRelationshipSchema(c);
                RelationshipsStore.Begin2(c);
                try
                {
                    var request = ApproachState(c, timeline, "request:" + id);
                    if (request.Count == 0 || ReadString(request, "playerId", "") != ReadString(p, "playerId", ""))
                        return FinishApproachEvaluation(c, TestDict("ok", false, "error", "Unknown approach request."));
                    if (choice == "acknowledge")
                    {
                        var observations = ReadDictionaryList(request, "nativeObservations");
                        var effects = ReadDictionaryList(request, "receipts");
                        var incoming = ReadDictionaryList(p, "nativeObservations");
                        if (ReadString(request, "status", "") != "refused" || incoming.Count == 0 || incoming.Count > PlayerApproachPolicy.MaximumKeepSpeakers)
                            return FinishApproachEvaluation(c, TestDict("ok", false, "error", "No declined approach authorizes these native observations."));
                        foreach (var observation in incoming)
                        {
                            string receiptId = ReadString(observation, "receiptId", "");
                            var effect = effects.SingleOrDefault(r => ReadString(r, "receiptId", "") == receiptId);
                            int before = ReadInt(observation, "priorNativeRelation", int.MinValue), after = ReadInt(observation, "nativeRelation", int.MinValue);
                            if (effect == null || ReadString(observation, "subjectId", "") != ReadString(effect, "heroId", "")
                                || ReadString(observation, "targetId", "") != ReadString(request, "playerId", "")
                                || ReadInt(observation, "requestedDelta", int.MinValue) != ReadInt(effect, "nativeRelationDelta", 0)
                                || before < -100 || before > 100 || after < -100 || after > 100
                                || ReadInt(observation, "observedDelta", int.MinValue) != after - before
                                || ReadString(observation, "measurementStatus", "") != "observed_before_and_after")
                                return FinishApproachEvaluation(c, TestDict("ok", false, "error", "The native observation does not match its exact approach consequence."));
                            var prior = observations.SingleOrDefault(r => ReadString(r, "receiptId", "") == receiptId);
                            if (prior != null && new[] { "priorNativeRelation", "nativeRelation", "requestedDelta" }.Any(key => ReadInt(prior, key, 0) != ReadInt(observation, key, 0)))
                                return FinishApproachEvaluation(c, TestDict("ok", false, "error", "An acknowledged native observation cannot change."));
                            if (prior == null) observations.Add(CloneDictionary(observation));
                        }
                        request["nativeObservations"] = observations;
                        PutApproachState(c, timeline, "request:" + id, request);
                        return FinishApproachEvaluation(c, TestDict("ok", true, "request", request));
                    }
                    if (ReadString(request, "status", "") != "pending")
                        return FinishApproachEvaluation(c, TestDict("ok", true, "idempotent", true, "request", request));
                    // Only unanswered invitations are cancelled. Previously recorded contact,
                    // decisions and native receipt acknowledgments survive settings changes.
                    options ??= SettingsService.ReadPlayerApproachOptions();
                    string kind = ReadString(request, "kind", "");
                    bool enabled = options.Allows(kind);
                    bool contacted = kind == "patrol" && (ReadDictionary(request, "patrolContact")?.Count > 0
                        || enabled && RecordPatrolContact(c, timeline, request, p));
                    if (choice == "contact" && enabled && !contacted)
                        return FinishApproachEvaluation(c, TestDict("ok", false, "error", "No valid patrol contact matches this request."));
                    if (!enabled || kind == "patrol" && !contacted) choice = "cancel";
                    if (choice == "contact") return FinishApproachEvaluation(c, TestDict("ok", true, "request", request));
                    if (ReadString(request, "kind", "") == "shared" && ReadDictionaryList(request, "heroes").Any(h =>
                    {
                        var lastContact = ReadDictionary(h, "lastContact");
                        var primary = ReadDictionary(h, "primaryRival");
                        string player = ReadString(request, "playerId", ""), npc = ReadString(h, "heroId", "");
                        return !HasRecordedApproachContact(lastContact)
                            || CanonicalJson(ApproachState(c, timeline, "contact:" + player + ":" + npc)) != CanonicalJson(lastContact)
                            || string.IsNullOrWhiteSpace(ReadString(primary, "heroId", ""))
                            || ReadInt(primary, "days", 0) < PlayerApproachPolicy.MinimumPrimaryRivalDays
                            || ReadInt(h, "affinity", 0) < MinimumJealousyAffinity
                            || DirectionalApproachAffinity(c, npc, player).GetValueOrDefault() < MinimumJealousyAffinity;
                    })) choice = "cancel";
                    var receipts = new List<Dictionary<string, object>>();
                    if (choice == "refuse" && kind != "patrol") foreach (var hero in ReadDictionaryList(request, "heroes"))
                    {
                        string subject = ReadString(hero, "heroId", ""), player = ReadString(request, "playerId", "");
                        int delta = -ReadInt(hero, "penalty", 0);
                        ApplyAuthoritativeRelationshipDelta(c, campaign, subject, player, delta, ReadDouble(p, "worldDay", ReadDouble(request, "worldDay", 0)), "approach_refusal", timeline, ensurePair: true);
                        receipts.Add(TestDict("receiptId", "approach:" + id + ":" + subject, "heroId", subject, "nativeRelationDelta", delta,
                            "reason", "The player declined my request to speak."));
                    }
                    request["status"] = choice == "accept" ? "accepted" : choice == "refuse" ? "refused" : "cancelled";
                    request["receipts"] = receipts;
                    PutApproachState(c, timeline, "request:" + id, request);
                    return FinishApproachEvaluation(c, TestDict("ok", true, "request", request));
                }
                catch { RelationshipsStore.Rollback(c); throw; }
            }
        }

        private static bool RecordPatrolContact(ReignDbConnection c, string timeline, Dictionary<string, object> request,
            Dictionary<string, object> input)
        {
            var heroes = ReadDictionaryList(request, "heroes");
            if (heroes.Count != 1) return false;
            var hero = heroes[0];
            var contact = ReadDictionary(input, "patrolContact");
            string heroId = ReadString(hero, "heroId", ""), partyId = ReadString(hero, "partyId", "");
            double day = ReadDouble(contact, "day", -1), distance = ReadDouble(contact, "distance", -1);
            if (heroId.Length == 0 || partyId.Length == 0 || ReadString(contact, "heroId", "") != heroId
                || ReadString(contact, "partyId", "") != partyId || !(day <= ReadDouble(input, "worldDay", -1))
                || !PlayerApproachPolicy.PatrolWithinPursuitWindow(day - ReadDouble(request, "worldDay", double.NaN))
                || !PlayerApproachPolicy.PatrolWithinDistance(distance, PlayerApproachPolicy.PatrolContactRadius)) return false;
            string id = ReadString(request, "requestId", "");
            request["patrolContact"] = TestDict("day", day, "distance", distance, "heroId", heroId, "partyId", partyId);
            PutApproachState(c, timeline, "request:" + id, request);
            string cooldown = "patrol-last:" + heroId;
            var prior = ApproachState(c, timeline, cooldown);
            if (ReadString(prior, "requestId", "").Length == 0 || ReadDouble(prior, "day", -1) < day)
                PutApproachState(c, timeline, cooldown, TestDict("day", day, "requestId", id));
            return true;
        }

        private static List<Dictionary<string, object>> PlayerAttentionHistory(string campaign, string hero, Dictionary<string, object> payload)
        {
            string player = ReadFirstString(payload, "playerHeroStringId", "playerId");
            if (player.Length == 0) return new List<Dictionary<string, object>>();
            using (var c = ReignDatabase.OpenCampaignConnection(campaign))
            {
                EnsurePlayerApproachSchema(c);
                return RelationshipsStore.SelectPlayerAttentionEvents3(c, TestDict("timeline", DialogueService.ContinuityTimeline(payload), "hero", hero, "player", player)).Select(r => TestDict("role", "system", "speaker", "Bannerlord Reign",
                        "text", ReadString(r, "event_text", ""), "channel", "witnessed_player_attention", "sourceId", ReadString(r, "source_id", ""),
                        "worldDay", ReadInt(r, "calendar_day", 0), "ts", ReadLong(r, "created_ts", 0))).Reverse().ToList();
            }
        }

        internal const string IndividualNpcOpeningCue = "[MEETING CUE: The player accepted your request to speak and has not said anything. Speak first in character about the supplied authoritative approach or rescue evidence. Do not invent player speech, consent or a completed action.]";

        internal static bool PrepareIndividualNpcOpening(string campaign, string hero, Dictionary<string, object> payload)
        {
            // Recompute authority from the saved invitation, never from caller proof flags.
            payload.Remove("authoritativeApproachOpening");
            payload.Remove("authoritativeApproachBrief");
            payload.Remove("authoritativeApproachKind");
            if (!string.IsNullOrWhiteSpace(ReadFirstString(payload, "playerText", "text", "message"))
                || !payload.ContainsKey("playerAttentionPresence")
                || !ReadBool(payload, "approachOpening", false) && !ReadBool(payload, "rescueOpening", false)) return false;
            PlayerAttentionPrompt(campaign, hero, payload);
            bool opening = ReadBool(payload, "authoritativeApproachOpening", false)
                || ReadBool(payload, "rescueOpening", false) && ReadDictionary(payload, "rescueContext")?.Count > 0;
            if (!opening) return false;
            payload["turnType"] = "npc_approach_opening";
            payload["suppressPlayerTranscript"] = true;
            payload["suppressConceptionGate"] = true;
            return true;
        }

        internal static string PlayerAttentionPrompt(string campaign, string hero, Dictionary<string, object> payload)
        {
            if (payload == null || !payload.ContainsKey("playerAttentionPresence")) return "";
            string timeline = DialogueService.ContinuityTimeline(payload), player = ReadFirstString(payload, "playerHeroStringId", "playerId");
            using (var c = ReignDatabase.OpenCampaignConnection(campaign))
            {
                EnsurePlayerApproachSchema(c);
                string id = ReadString(payload, "approachRequestId", "");
                var request = id.Length == 0 ? null : ApproachState(c, timeline, "request:" + id);
                string kind = ReadString(request, "kind", "");
                string context = "";
                if (kind != "patrol")
                {
                    var events = RelationshipsStore.SelectPlayerAttentionEvents4(c, TestDict("timeline", timeline, "hero", hero, "player", player));
                    if (events.Count > 0) context = "\n\nWITNESSED PLAYER ATTENTION (generic public history only)\n" + Json.Serialize(events);
                }
                var rescue = ReadDictionary(payload, "rescueContext");
                if (rescue != null && rescue.Count > 0)
                {
                    if (ReadString(rescue, "heroId", "") != hero || ReadString(rescue, "playerId", "") != player
                        || !new[] { "battle_rescue", "prison_rescue", Reign.Core.Contracts.Actions.ReignNegotiatedRelease.OpeningKind }.Contains(ReadString(rescue, "kind", "")))
                        throw new InvalidOperationException("The rescue evidence does not match this conversation.");
                    bool negotiated = ReadString(rescue, "kind", "") == Reign.Core.Contracts.Actions.ReignNegotiatedRelease.OpeningKind;
                    string instruction = "The rescue opening has already been heard. Respond to the player's current contribution; do not restart your thanks or invent further rescue facts.";
                    if (ReadBool(payload, "rescueOpening", false)) instruction = negotiated
                        ? "Your captor agreed to free you when the player asked. You chose to speak. Refer naturally to the agreement and your freedom. No battle or prison break occurred. Give the supplied eventId and kind in rescueOpeningEvidence."
                        : PromptService.LoadPromptTemplate("rescue_opening.txt");
                    string rescuePrompt = (negotiated ? "NEGOTIATED RELEASE EVIDENCE\n" : "NATIVE RESCUE EVIDENCE\n") + Json.Serialize(rescue) + "\n" + instruction;
                    if (negotiated) rescuePrompt += "\nYou are free and owe no service. Only a separate invitation you choose to accept starts a fixed fifteen-day visit, with review after fifteen campaign days. Use the normal temporary guest acceptance on agreeing.";
                    if (ReadBool(payload, "rescueOpening", false)) rescuePrompt += "\n" + IndividualNpcOpeningCue;
                    context += "\n\n" + DialogueService.RenderContinuityRecord("rescue_" + DialogueService.PromptHash(Json.Serialize(rescue)).Substring(0, 24),
                        "native_rescue", hero, DialogueService.GroupConversationSessionId(payload), ReadDouble(payload, "worldDay", 0d), 115, true, rescuePrompt);
                }
                if (request == null) return context;
                var brief = ReadDictionaryList(request, "heroes").FirstOrDefault(h => ReadString(h, "heroId", "") == hero);
                if (brief == null || ReadString(request, "status", "") != "accepted" || ReadString(request, "playerId", "") != player)
                    throw new InvalidOperationException("This accepted approach does not authorize the current speaker.");
                bool opening = ReadBool(payload, "approachOpening", false) && !ReadStringList(request, "heard").Contains(hero);
                if (kind == "patrol") brief = PatrolBrief(brief);
                payload["authoritativeApproachBrief"] = CloneDictionary(brief);
                payload["authoritativeApproachOpening"] = opening;
                payload["authoritativeApproachKind"] = kind;
                string approachPrompt = "AUTHORITATIVE SAVED APPROACH BRIEF\n" + Json.Serialize(brief) + "\nOpening required: " + opening;
                if (!opening) approachPrompt += kind == "patrol"
                    ? "\nThe player already heard your reason. Respond to what they just said without reopening the stop."
                    : "\nYour invitation has already been heard. This frozen brief preserves its original reason; answer the player's current contribution and let the grievance evolve or resolve without repeating your opening.";
                else if (kind == "shared") approachPrompt += "\n" + JealousyOpeningInstructions(brief);
                else if (kind == "patrol") approachPrompt += "\n" + PatrolOpeningInstructions(brief);
                else approachPrompt += "\nYou initiated this meeting. Speak first and explain why you wanted their attention, shaped by your actual traits and political interests. "
                    + "You noticed the player's public standing (clan renown " + ReadDouble(request, "playerRenown", 0) + "). Flattery or an invitation to support your cause must fit existing facts. Introduce yourself if not known.";
                // These are server event instructions, not captured player speech.
                // Keep them with the saved authority through whole-record packing;
                // projecting an empty original player turn must not erase the cue.
                if (opening) approachPrompt += "\n" + IndividualNpcOpeningCue;
                context += "\n\n" + DialogueService.RenderContinuityRecord("player_approach_" + DialogueService.PromptHash(id + "|" + hero).Substring(0, 24),
                    "player_approach_brief", hero, DialogueService.GroupConversationSessionId(payload), ReadDouble(payload, "worldDay", 0d), 115, true, approachPrompt);
                return context;
            }
        }

        private static Dictionary<string, object> PatrolBrief(Dictionary<string, object> saved)
        {
            // Older saves carry shared-approach fields. Project only patrol facts, defaulting to a routine stop.
            string savedReason = ReadString(saved, "reason", "");
            bool known = (savedReason == PlayerApproachPolicy.PatrolCourtesy || savedReason == PlayerApproachPolicy.PatrolRoutineCheck)
                && ReadBool(saved, "known", false);
            return TestDict("heroId", ReadString(saved, "heroId", ""), "name", ReadString(saved, "name", ""),
                "partyId", ReadString(saved, "partyId", ""), "anchor", ReadString(saved, "anchor", ""),
                "reason", known && savedReason == PlayerApproachPolicy.PatrolCourtesy ? PlayerApproachPolicy.PatrolCourtesy : PlayerApproachPolicy.PatrolRoutineCheck,
                "known", known,
                "relation", ReadInt(saved, "relation", 0), "distance", ReadDouble(saved, "distance", 0));
        }

        private static string PatrolOpeningInstructions(Dictionary<string, object> brief)
        {
            string reason = ReadString(brief, "reason", PlayerApproachPolicy.PatrolRoutineCheck);
            string purpose = reason == PlayerApproachPolicy.PatrolCourtesy
                ? "You remember speaking with this traveler. Greet them as an acquaintance, and only mention road news if supplied by reliable context."
                : "This is an ordinary road patrol. Ask politely and briefly about their destination or business. Avoid implying personal familiarity unless it is established in the brief.";
            return "You are the noble leading this patrol. Speak first as the player stops. Refer naturally to the area around the named anchor when it is supplied. "
                + purpose + " Keep the language appropriate for Calradia. Do not accuse the traveler of banditry, crime or hostility, demand combat, levy a toll, or invent an offense. "
                + "Party size and renown are not evidence of wrongdoing. Do not read out numerical values or evidence fields."
                + "\nREQUIRED ADDITIONAL TOP-LEVEL JSON FIELD: " + Json.Serialize(TestDict("approachOpeningEvidence", TestDict("reason", reason)));
        }

        private static string JealousyOpeningInstructions(Dictionary<string, object> brief)
        {
            var primary = ReadDictionary(brief, "primaryRival");
            string primaryId = ReadString(primary, "heroId", "");
            int days = ReadInt(primary, "days", ReadInt(ReadDictionaryList(brief, "rivals")
                .FirstOrDefault(r => ReadString(r, "heroId", "") == primaryId), "days", 0));
            return PromptService.LoadPromptTemplate("jealousy_approach.txt")
                + "\nEvery named rival in spoken dialogue must have an exact rivalDays entry. If mentioning a number of days, use one separate sentence per rival. Never pool their days or infer consecutive days from the count."
                + "\nREQUIRED ADDITIONAL TOP-LEVEL JSON FIELD (alongside the ordinary output schema, never inside reply or decisionBrief): "
                + Json.Serialize(TestDict("approachOpeningEvidence", TestDict("primaryRivalId", primaryId,
                    "severityLevel", ReadInt(brief, "severityLevel", 0), "rivalDays", TestDict(primaryId, days))))
                + "\nRetain these exact primary values. Add the exact individual count for any other rival you mention. The spoken opening must explain your own unmet wish for time, not only mention the rival.";
        }

        internal static List<string> ApproachOpeningViolations(Dictionary<string, object> parsed, Dictionary<string, object> payload)
        {
            var errors = new List<string>();
            if (ReadBool(payload, "rescueOpening", false))
            {
                var rescue = ReadDictionary(payload, "rescueContext");
                var proof = ReadDictionary(parsed, "rescueOpeningEvidence");
                string spoken = ReadFirstString(parsed, "reply", "response", "text");
                if (ReadString(proof, "eventId", "") != ReadString(rescue, "eventId", "")
                    || ReadString(proof, "kind", "") != ReadString(rescue, "kind", "")) errors.Add("Bind the spoken rescue opening to the supplied native event.");
                string kind = ReadString(rescue, "kind", "");
                string evidenceWords = kind == Reign.Core.Contracts.Actions.ReignNegotiatedRelease.OpeningKind
                    ? @"(?i)\b(free\w*|releas\w*|negotiat\w*|bargain\w*|interced\w*|word|agreement|spoke for me|petition\w*|captor)\b"
                    : kind == "prison_rescue" ? @"(?i)\b(prison\w*|captiv\w*|escape\w*|free\w*|dungeon)\b"
                    : @"(?i)\b(battle|fighting|fight|field|victory|outmatched|reinforc\w*)\b";
                if (!Regex.IsMatch(spoken, evidenceWords)) errors.Add("Refer to the specific release or rescue in your spoken opening.");
            }
            if (!ReadBool(payload, "authoritativeApproachOpening", false)) return errors;
            string approachKind = ReadString(payload, "authoritativeApproachKind", "shared");
            var brief = ReadDictionary(payload, "authoritativeApproachBrief");
            if (approachKind == "patrol")
            {
                string expected = ReadString(brief, "reason", PlayerApproachPolicy.PatrolRoutineCheck);
                var proof = ReadDictionary(parsed, "approachOpeningEvidence");
                if (proof?.Count != 1 || ReadString(proof, "reason", "") != expected)
                    errors.Add("Use the saved patrol reason as the only opening evidence field.");
                string spoken = ReadFirstString(parsed, "reply", "response", "text", "content");
                if (Regex.IsMatch(spoken, @"(?i)\b(?:you(?:['’]re| (?:are|must be|look like|seem to be))|your (?:men|troops|party) (?:are|must be|look like|seem to be)) (?:a |some |nothing but )?(?:bandits?|brigands?|outlaws?|criminals?|raiders?)\b"))
                    errors.Add("Do not accuse the traveler or their party of wrongdoing during a friendly patrol stop.");
                return errors;
            }
            if (approachKind != "shared") return errors;
            if (ReadInt(brief, "severityLevel", 0) <= 0) return errors;
            var primary = ReadDictionary(brief, "primaryRival");
            string reply = ReadFirstString(parsed, "reply", "response", "text", "content"), name = ReadString(primary, "name", "");
            if (name.Length == 0 || reply.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) errors.Add("Name the primary rival in the spoken opening.");
            if (!Regex.IsMatch(reply, @"(?i)\b(neglect\w*|overlook\w*|forgot\w*|attention|time|ignored?|left out|spare|company|miss\w*|unimportant|abandon\w*)\b")) errors.Add("Explain your unmet wish for the player's attention.");
            var evidence = ReadDictionary(parsed, "approachOpeningEvidence");
            if (ReadString(evidence, "primaryRivalId", "") != ReadString(primary, "heroId", "")
                || ReadInt(evidence, "severityLevel", -1) != ReadInt(brief, "severityLevel", 0)) errors.Add("Use the authoritative rival and severity in opening evidence.");
            var counts = ReadDictionary(evidence, "rivalDays") ?? TestDict();
            if (!counts.ContainsKey(ReadString(primary, "heroId", ""))) errors.Add("Supply the exact primary rival day count in evidence.");
            var rivals = ReadDictionaryList(brief, "rivals");
            foreach (var rival in rivals.Where(r => ReadString(r, "name", "").Length > 0 && reply.IndexOf(ReadString(r, "name", ""), StringComparison.OrdinalIgnoreCase) >= 0))
                if (!counts.ContainsKey(ReadString(rival, "heroId", ""))) errors.Add("Bind every spoken rival to their individual day count.");
            foreach (string sentence in Regex.Split(reply, @"[.!?\n]+"))
            {
                var named = rivals.Where(r => ReadString(r, "name", "").Length > 0 && sentence.IndexOf(ReadString(r, "name", ""), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                foreach (Match asserted in Regex.Matches(sentence, @"(?i)\b(\d+|one|two|three|four|five|six|seven|eight|nine|ten)\s+(?:whole\s+)?days?\b"))
                {
                    string value = asserted.Groups[1].Value.ToLowerInvariant();
                    int number = int.TryParse(value, out int numeric) ? numeric : Array.IndexOf(new[] { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten" }, value);
                    if (named.Count > 1 || (named.Count == 1 && number != ReadInt(named[0], "days", 0))) errors.Add("Spoken day counts must match one individual rival.");
                }
            }
            foreach (var count in counts)
            {
                var rival = ReadDictionaryList(brief, "rivals").FirstOrDefault(r => ReadString(r, "heroId", "") == count.Key);
                if (rival == null || ReadInt(counts, count.Key, -1) != ReadInt(rival, "days", 0)) errors.Add("Unsupported individual rival day count.");
            }
            if (Regex.IsMatch(reply, @"(?i)\b(affair|cheating|unfaithful|adultery)\b")) errors.Add("Attention is not evidence of an affair.");
            return errors;
        }

        private static Dictionary<string, object> EnforceApproachOpening(Dictionary<string, object> llm, Dictionary<string, object> request,
            Dictionary<string, object> payload, Func<Dictionary<string, object>, Dictionary<string, object>> responder = null,
            Func<Dictionary<string, object>, bool> validateRepair = null)
        {
            if (!ReadBool(llm, "ok", false)) return llm;
            var parsed = TryParseJsonObject(ReadString(llm, "content", ""));
            var errors = ApproachOpeningViolations(parsed, payload);
            ConversationResponseService.DiagnosticValidation("Check approach opening", errors.Count == 0, errors, parsed);
            if (errors.Count == 0) return llm;
            var repair = CloneDictionary(request);
            var messages = ReadDictionaryList(request, "messages").Select(CloneDictionary).ToList();
            string kind = ReadString(payload, "authoritativeApproachKind", "shared");
            var brief = ReadDictionary(payload, "authoritativeApproachBrief");
            string instructions = !ReadBool(payload, "authoritativeApproachOpening", false) ? ""
                : kind == "shared" ? JealousyOpeningInstructions(brief) : kind == "patrol" ? PatrolOpeningInstructions(brief) : "";
            messages.Add(TestDict("role", "user", "content", "Repair this opening using the authoritative approach brief. Preserve the complete output schema. "
                + Json.Serialize(errors) + "\nBRIEF: " + Json.Serialize(brief) + "\n" + instructions
                + "\n" + IndividualNpcOpeningCue + "\nINVALID RESPONSE: " + ReadString(llm, "content", "")));
            repair["messages"] = messages; repair["temperature"] = 0d;
            var result = (responder ?? LlmProviderService.ChatWithLlm)(repair);
            var repaired = TryParseJsonObject(ReadString(result, "content", ""));
            var repairErrors = ApproachOpeningViolations(repaired, payload);
            if (!ReadBool(result, "ok", false)) repairErrors.Add(ReadString(result, "error", "The opening repair failed to generate a response."));
            if (repaired == null) repairErrors.Add("The opening repair did not return a JSON object.");
            if (repairErrors.Count == 0 && validateRepair != null && !validateRepair(repaired))
                repairErrors.Add("The repaired opening failed the ordinary conversation checks.");
            ConversationResponseService.DiagnosticValidation("Recheck approach opening", repairErrors.Count == 0, repairErrors, repaired);
            if (repairErrors.Count == 0) return result;
            return TestDict("ok", false, "error", "The approach opening did not match its witnessed attention history. You may retry.",
                "approachOpeningFailed", true, "approachOpeningViolations", repairErrors);
        }
    }
}
