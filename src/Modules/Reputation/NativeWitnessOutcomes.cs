using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Core.Contracts.Relationships;

namespace ReignBetaServer
{
    internal static partial class ReputationService
    {
        private static List<string> NativeWitnessActors(Dictionary<string, object> payload)
        {
            var packet = ReadDictionary(payload, "witnessOutcome");
            if (ReadString(packet, "schema", "") != ReignWitnessOutcomeRules.Schema) return new();
            var actors = ReadStringList(packet, "listeners");
            if (actors.Count > 50) return new();
            return actors.Append(ReadString(packet, "subject", "")).Where(NativeWitnessId).Distinct(StringComparer.Ordinal).ToList();
        }

        private static bool NativeWitnessId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 192
            && id.All(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-');

        private static string FieldBattleRole(string archetype) => archetype switch
        {
            "strong_captain" or "weak_captain" => "captain",
            "tactician" or "failed_tactician" => "army",
            "coward" => "retreat",
            _ => ""
        };

        private static bool HasPublicSignedCharge(Dictionary<string,object> payload, string campaign, string timeline,
            string matter, string subject, IReadOnlyCollection<string> listeners)
        {
            var entry = ReadDictionary(payload,"publicSignedCharge");
            if (entry == null || ReadString(entry,"templateId","") != ReignWitnessOutcomeRules.FalseChargeTemplate
                || ReadString(payload,"role","") != "subject" || ReadString(payload,"publicFindingEvidence","") != "authoritative"
                || ReadString(entry,"campaignId","") != campaign || ReadString(entry,"timelineId","") != timeline
                || ReadString(entry,"matterId","") != matter || !NativeDocketId(matter,"noble_matter_")
                || !NativeDocketId(ReadString(entry,"activationReceiptId",""),"noble_activation_")
                || ReadString(entry,"ruling","") != "side_a" || ReadString(entry,"evidenceId","") != ReignWitnessOutcomeRules.SignedChargeEvidence
                || ReadString(entry,"ruledAgainstHeroId","") != subject || ReadString(entry,"implicatesHeroId","") != subject) return false;
            string claimant = ReadString(entry,"ruledForHeroId","");
            string claimantName = ReadString(entry,"claimantName",""), accuserName = ReadString(entry,"accuserName","");
            if (claimant == subject || !NativeWitnessId(claimant) || !listeners.Contains(claimant)
                || ReadString(entry,"sourceHeroId","") != claimant || string.IsNullOrWhiteSpace(claimantName)
                || string.IsNullOrWhiteSpace(accuserName) || claimantName.Length > 192 || accuserName.Length > 192
                || string.Equals(claimantName,accuserName,StringComparison.OrdinalIgnoreCase)) return false;
            string record = ReignWitnessOutcomeRules.SignedChargeEntry(accuserName,claimantName);
            return ReadString(entry,"publishedExcerpt","") == ReignWitnessOutcomeRules.SignedChargeExcerpt(claimantName)
                && ReadString(entry,"canonicalTruthHash","") == Sha256Hex(matter+"|"+record)
                && ReadString(payload,"provenanceSummary","") == ReignWitnessOutcomeRules.SignedChargeFinding(accuserName,claimantName);
        }

        private static bool NativeDocketId(string id, string prefix) =>
            id.StartsWith(prefix,StringComparison.Ordinal) && Guid.TryParseExact(id.Substring(prefix.Length),"N",out var guid)
            && guid != Guid.Empty && id == prefix + guid.ToString("N");

        private static WitnessNewsOrigin NativeNews(Dictionary<string, object> packet, string archetype, string source,
            string subject, string conduct, ref int delta)
        {
            if (packet == null || ReadString(packet, "schema", "") != ReignWitnessOutcomeRules.NativeNewsSchema) return null;
            string kind = ReadString(packet, "kind", ""), eventKey = ReadString(packet, "event", "");
            string settlement = ReadString(packet, "settlement", ""), realm = ReadString(packet, "realm", ""),
                clan = ReadString(packet, "clan", "");
            if (new[] { settlement, realm, clan }.Any(id => id.Length != 0 && !NativeWitnessId(id))) return null;
            switch (kind)
            {
                case "field_battle" when source.StartsWith("combat_v2_", StringComparison.Ordinal)
                    && (conduct == "field_victory" || conduct == "command_defeat")
                    && source.Split('|')[0] == eventKey:
                    long ownCount = ReadLong(packet, "own", -1), opposingCount = ReadLong(packet, "opposition", -1);
                    bool won = conduct == "field_victory";
                    if (ownCount is < 0 or > int.MaxValue || opposingCount is < 0 or > int.MaxValue
                        || !packet.ContainsKey("won") || ReadBool(packet, "won", !won) != won) return null;
                    int own = (int)ownCount, opposition = (int)opposingCount;
                    var realms = ReadStringList(packet, "realms");
                    if (realms.Count > 8 || realms.Any(id => !NativeWitnessId(id))) return null;
                    double x = ReadDouble(packet, "x", double.NaN), y = ReadDouble(packet, "y", double.NaN);
                    delta = ReignWitnessOutcomeRules.FieldBattleDelta(own, opposition, won);
                    bool seed = delta != 0 && (long)own + opposition >= ReignWitnessOutcomeRules.MinimumSoldierNewsFighters
                        && ReadBool(packet, "survivors", false);
                    return new(kind, eventKey, settlement, realm, clan, realms.Distinct(StringComparer.Ordinal).ToArray(),
                        double.IsFinite(x) ? x : null, double.IsFinite(y) ? y : null, own, opposition,
                        ReignWitnessOutcomeRules.BattleOddsBand(own, opposition), seed);
                case "tournament" when archetype == "champion_of_the_pit" && settlement.Length != 0
                    && eventKey.StartsWith("tournament_" + settlement + "_", StringComparison.Ordinal)
                    && source == eventKey + "|" + subject:
                    return new(kind, eventKey, settlement, realm, clan, Array.Empty<string>(),
                        SharedSummary: DialogueService.LimitText(ReadString(packet, "summary", ""), 420));
                case "workshop" when archetype == ReignWitnessOutcomeRules.WorkshopPurchase && eventKey == source
                    && settlement.Length != 0 && NativeWitnessId(ReadString(packet, "seller", ""))
                    && ReadString(packet, "seller", "") != subject && ReadString(packet, "workshop", "").Length is > 0 and <= 192:
                    var parts = source.Split('|');
                    if (parts.Length != 3 || parts[2] != subject || !Guid.TryParseExact(parts[1], "N", out var id) || id == Guid.Empty)
                        return null;
                    // Older saved outboxes describe purchases without a native office snapshot.
                    if (!packet.ContainsKey("commercialSchema"))
                    {
                        double townX = ReadDouble(packet, "x", double.NaN), townY = ReadDouble(packet, "y", double.NaN);
                        return new(kind, eventKey, settlement, realm, clan, Array.Empty<string>(),
                            double.IsFinite(townX) ? townX : null, double.IsFinite(townY) ? townY : null);
                    }
                    int slot = ReadInt(packet, "workshopSlot", -1);
                    return slot is >= 0 and <= 255
                        ? NativeOfficeNews(packet, kind, eventKey, settlement, realm, clan,
                            "workshop|" + settlement + "|" + slot.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        : null;
                case "caravan" when archetype == ReignWitnessOutcomeRules.CaravanFormation && eventKey == source
                    && settlement.Length != 0:
                    string caravan = ReadString(packet, "caravan", ""), captain = ReadString(packet, "captain", "");
                    var caravanParts = source.Split('|');
                    if (!NativeWitnessId(caravan) || !NativeWitnessId(captain) || captain == subject || caravanParts.Length != 4
                        || caravanParts[0] != "caravan_formation" || caravanParts[2] != caravan || caravanParts[3] != subject
                        || !Guid.TryParseExact(caravanParts[1], "N", out var formation) || formation == Guid.Empty) return null;
                    return NativeOfficeNews(packet, kind, eventKey, settlement, realm, clan,
                        "caravan|" + settlement + "|" + captain);
                case ReignWitnessOutcomeRules.LocalSecurityKind when archetype == ReignWitnessOutcomeRules.LocalSecurityVictory
                    && eventKey == source && settlement.Length != 0 && clan.Length != 0:
                    var battleParts = source.Split('|');
                    var threats = ReadStringList(packet, "threats");
                    if (!source.StartsWith(ReignWitnessOutcomeRules.LocalSecuritySourcePrefix, StringComparison.Ordinal)
                        || battleParts.Length != 3 || battleParts[2] != subject
                        || !Guid.TryParseExact(battleParts[1], "N", out var battle) || battle == Guid.Empty
                        || battle.ToString("N") != battleParts[1] || threats.Count is < 1 or > 3
                        || threats.Distinct(StringComparer.Ordinal).Count() != threats.Count
                        || threats.Any(threat => threat is not ("bandits" or "looters" or "deserters"))) return null;
                    return NativeOfficeNews(packet, kind, eventKey, settlement, realm, clan, "");
                default:
                    return null;
            }
        }

        private static WitnessNewsOrigin NativeOfficeNews(Dictionary<string, object> packet, string kind, string eventKey,
            string town, string realm, string clan, string repeatKey)
        {
            if (!packet.ContainsKey("governor") || !packet.ContainsKey("clanLeader")
                || (kind != ReignWitnessOutcomeRules.LocalSecurityKind
                    && ReadString(packet, "commercialSchema", "") != ReignWitnessOutcomeRules.CommercialNewsSchema)) return null;
            string governor = ReadString(packet, "governor", ""), clanLeader = ReadString(packet, "clanLeader", "");
            if ((governor.Length != 0 && !NativeWitnessId(governor))
                || (clanLeader.Length != 0 && (clan.Length == 0 || !NativeWitnessId(clanLeader)))) return null;
            double x = ReadDouble(packet, "x", double.NaN), y = ReadDouble(packet, "y", double.NaN);
            return new(kind, eventKey, town, realm, clan, Array.Empty<string>(),
                double.IsFinite(x) ? x : null, double.IsFinite(y) ? y : null,
                OfficeReport: new(governor, clanLeader, repeatKey));
        }

        internal static long AcceptNativeWitnessOutcome(ReignDbConnection c, string campaign, string timeline,
            Dictionary<string, object> payload, string eventId, double day, RelationshipsService.RelationshipFileSnapshot files)
        {
            string subject = ReadString(payload, "subjectId", ""), source = ReadString(payload, "sourceEventId", "");
            string archetype = ReadString(payload, "archetypeId", "");
            var (conduct, delta) = ReignWitnessOutcomeRules.Classify(archetype, source);
            var packet = ReadDictionary(payload, "witnessOutcome");
            string access = ReadString(packet, "access", "");
            if (conduct.Length == 0 || files == null || !NativeWitnessId(subject) || string.IsNullOrWhiteSpace(eventId)
                || !double.IsFinite(day) || day < 0 || source.Length == 0 || source.Length > 400
                || ReadString(packet, "schema", "") != ReignWitnessOutcomeRules.Schema
                || ReadString(packet, "source", "") != source || ReadString(packet, "subject", "") != subject
                || access is not ("firsthand" or "official_result")) return 0;
            string matter = ReadString(payload,"publicMatterId","");
            if (archetype.StartsWith("witness_court_",StringComparison.Ordinal)
                && (access != "official_result" || matter.Length == 0 || matter.Length > 192 || matter.Contains('|')
                    || source != (conduct == "court_correction" ? "noble_reversal|" : "noble_judgment|") + matter + "|" + subject)) return 0;
            // These three codes came exclusively from the ordinary noble docket. Its generic
            // disclosed chain supports a principal's claim; it never identifies a proven offense.
            // A queued legacy decision can acknowledge its old number without creating another hit.
            if (archetype is "witness_court_abuse" or "witness_court_treason" or "witness_court_deception")
            {
                var previous = ReputationStore.FindWitnessSource(c,new() { ["timeline"]=timeline,
                    ["sourceKind"]="public_court_record", ["sourceKey"]=source });
                return ReadString(previous,"subject_id","")==subject && ReadString(previous,"conduct","")==conduct
                    && ReadInt(previous,"base_delta",0)==delta ? ReadLong(previous,"incident_no",0) : 0;
            }
            var rows = ReadDictionaryList(packet, "people");
            var listeners = ReadStringList(packet, "listeners");
            var edges = ReadDictionaryList(packet, "contacts");
            if (rows.Count > 251 || listeners.Count > 50 || edges.Count > 200 || rows.Count == 0) return 0;
            var people = rows.GroupBy(row => ReadString(row, "heroStringId", ""), StringComparer.Ordinal).ToList();
            if (people.Any(group => !NativeWitnessId(group.Key) || group.Count() != 1)) return 0;
            var byId = people.ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            if (!byId.TryGetValue(subject, out var subjectRow) || listeners.Any(id => !byId.ContainsKey(id))) return 0;
            if (archetype == ReignWitnessOutcomeRules.SignedChargeOutcome
                && !HasPublicSignedCharge(payload,campaign,timeline,matter,subject,listeners)) return 0;
            if (source.StartsWith("combat_", StringComparison.Ordinal))
            {
                var parts = source.Split('|');
                string role = FieldBattleRole(archetype);
                bool validSide = parts.Length >= 2 && (parts[1] is "attacker" or "defender");
                if (source.StartsWith("combat_v2_", StringComparison.Ordinal))
                {
                    string id = parts[0].Substring("combat_v2_".Length);
                    if (access != "firsthand" || parts.Length != 4 || !validSide || role.Length == 0 || parts[2] != subject || parts[3] != role
                        || !Guid.TryParseExact(id, "N", out var receipt) || receipt == Guid.Empty || receipt.ToString("N") != id) return 0;
                }
                else
                {
                    if (access != "firsthand" || parts.Length != 3 || !validSide || role.Length == 0 || parts[2] != role) return 0;
                    // Already numbered legacy outcomes keep their identity on a retry or inherited branch.
                    // A distinct principal's old-format receipt can still arrive from a saved outbox.
                    var old = ReputationStore.FindWitnessSource(c, new() { ["timeline"] = timeline,
                        ["sourceKind"] = "native_outcome", ["sourceKey"] = source });
                    if (old != null && ReadString(old, "subject_id", "") == subject && ReadString(old, "conduct", "") == conduct)
                        return Convert.ToInt64(old["incident_no"]);
                    source = "legacy_field_battle|" + source + "|" + subject + "|" + conduct;
                }
            }
            var groupPacket = ReadDictionary(payload, "nativeWitnessNews");
            var news = NativeNews(groupPacket, archetype, source, subject, conduct, ref delta);
            if ((groupPacket != null || archetype is ReignWitnessOutcomeRules.WorkshopPurchase
                or ReignWitnessOutcomeRules.CaravanFormation or ReignWitnessOutcomeRules.LocalSecurityVictory)
                && news == null) return 0;
            if (news?.OfficeReport != null && (access != "firsthand" || listeners.Count != 0
                || !ReadBool(payload, "isPlayer", false))) return 0;
            if (archetype == ReignWitnessOutcomeRules.LocalSecurityVictory
                && ReadString(payload, "role", "") is not ("victor" or "assisting_victor")) return 0;
            var present = listeners.Append(subject).ToHashSet(StringComparer.Ordinal);
            var onward = edges.ToLookup(edge => ReadString(edge, "from", ""), StringComparer.Ordinal);
            var ids = present.Where(id => id != subject).Select(id => RelationshipsService.AmbientPairKey(id, subject)).ToList();
            var pairs = RelationshipsStore.ReadPromptAudiencePairs(c, ids).ToDictionary(row => (string)row["pair_key"], StringComparer.Ordinal);
            var exposure = new List<WitnessExposure>();
            foreach (string id in present)
            {
                var traits = files.Document(id, "traits.json");
                var person = byId[id];
                var contacts = new List<WitnessContact>();
                var stakes = new List<WitnessStake>();
                int affinity = 0;
                if (id != subject)
                {
                    pairs.TryGetValue(RelationshipsService.AmbientPairKey(id, subject), out var pair);
                    if (pair != null) affinity = EffectiveDirectionalAffinity(pair, ReadString(pair, "hero_a_id", "") == id);
                    bool family = DialogueService.WitnessFamily(person, subjectRow);
                    double stake = family || ReadInt(pair, "lover_active", 0) != 0 ? 1.25 : 1;
                    stakes.Add(new(subject, stake, DialogueService.WitnessTemperament(conduct, traits, family)));
                    foreach (var edge in onward[id].DistinctBy(edge => ReadString(edge, "to", "")).Take(4))
                    {
                        string recipient = ReadString(edge, "to", ""), reach = ReadString(edge, "reach", "");
                        if (present.Contains(recipient) || !byId.TryGetValue(recipient, out var other)) continue;
                        bool verified = reach == "friends" ? DialogueService.WitnessFamily(person, other)
                            : reach == "clan" && ReadString(person, "clanId", "").Length > 0
                              && ReadString(person, "clanId", "") == ReadString(other, "clanId", "");
                        if (!verified) continue;
                        var contact = DialogueService.WitnessTravelContact(person, other, reach);
                        if (contact != null) contacts.Add(contact);
                    }
                }
                exposure.Add(new(id, id == subject ? "participant" : access == "official_result" ? "official_result" : "witness",
                    Math.Max(0, affinity), RelationshipsService.RelationshipTraitPercent(traits, "loyalty") / 100d,
                    WitnessInclination(traits), stakes, contacts));
            }
            string summary = DialogueService.LimitText(ReadString(payload, "provenanceSummary", ""), 420);
            if (news?.SharedSummary.Length > 0) summary = news.SharedSummary;
            if (summary.Length == 0) return 0;
            string kind = access == "official_result" ? "public_court_record" : "native_outcome";
            string proof = conduct == "public_accusation" ? "allegation" : access == "firsthand" ? "firsthand"
                : ReadString(payload,"publicFindingEvidence","") == "corroborated" ? "corroborated" : "authoritative";
            var fact = new WitnessedFact(campaign, timeline, day, kind, source,
                eventId, DialogueService.PromptHash(string.Join("|", source, subject, conduct, summary)), conduct,
                subject, "", archetype is "witness_court_accusation" or ReignWitnessOutcomeRules.SignedChargeOutcome ? "" : subject, summary, delta,
                conduct == "public_accusation" ? .65 : Math.Min(1, Math.Abs(delta) / 60d), proof,
                ReadString(subjectRow, "kingdomId", ""), ReadString(subjectRow, "clanId", ""), News: news);
            return conduct == "court_correction" ? CorrectCourtFinding(c,fact,"noble_judgment|" + matter + "|" + subject,exposure)
                : RecordWitnessedFact(c, fact, exposure);
        }
    }
}
