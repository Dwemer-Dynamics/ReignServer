using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Reign.Core.Contracts.Actions;
using Reign.Relationships;

namespace ReignServer
{
    internal static partial class RelationshipsService
    {
        private static void EnsureArrangedMarriageSchema(ReignDbConnection c)
        {
            RelationshipsSchema.CreateArrangedMarriagePeriods(c);
            RelationshipsSchema.CreateArrangedMarriageEffects(c);
            RelationshipsSchema.CreateArrangedMarriageRefusals(c);
        }

        private static bool MarriageRoyal(Dictionary<string, object> hero, List<Dictionary<string, object>> kingdoms)
            => ReadBool(hero,"isRulingClanMember",false) || kingdoms.Any(k =>
                ReadString(k,"leaderId","")!="" && (ReadString(k,"leaderId","")==ReadString(hero,"fatherId","")
                    || ReadString(k,"leaderId","")==ReadString(hero,"motherId","")));

        internal static Dictionary<string, object> MarriageQuote(string campaign, Dictionary<string, object> a,
            Dictionary<string, object> b, Dictionary<string, object> ca, Dictionary<string, object> cb,
            List<Dictionary<string, object>> kingdoms, int year)
        {
            int fa = ReadInt(ca,"fiefCount",ReadInt(a,"clanFiefCount",-1));
            int fb = ReadInt(cb,"fiefCount",ReadInt(b,"clanFiefCount",-1));
            bool ra=MarriageRoyal(a,kingdoms), rb=MarriageRoyal(b,kingdoms);
            if(fa<0 || fb<0 || year<0 || !ArrangedMarriagePolicy.RoyalAllowed(campaign,ReadString(a,"heroStringId",""),ra,fb,year)
                || !ArrangedMarriagePolicy.RoyalAllowed(campaign,ReadString(b,"heroStringId",""),rb,fa,year)) return null;
            int ta=ReadInt(ca,"tier",0),tb=ReadInt(cb,"tier",0);
            var lower=ta<tb?ca:cb; var higher=ta<tb?cb:ca;
            return new Dictionary<string,object> {
                {"policyVersion",ArrangedMarriagePolicy.Version},{"nativeYear",year},
                {"fee",ArrangedMarriagePolicy.Fee(ta,tb)},
                {"payerId",ReadString(lower,"leaderId","")},{"payeeId",ReadString(higher,"leaderId","")},
                {"clanAId",ReadString(ca,"clanId","")},{"clanBId",ReadString(cb,"clanId","")},
                {"leaderAId",ReadString(ca,"leaderId","")},{"leaderBId",ReadString(cb,"leaderId","")},
                {"tierA",ta},{"tierB",tb},{"fiefsA",fa},{"fiefsB",fb},
                {"royalA",ra},{"royalB",rb},{"royalException",(ra&&fb==0)||(rb&&fa==0)} };
        }

        private static Dictionary<string,object> ProcessArrangedMarriageSystem(ReignDbConnection c,string campaign,
            Dictionary<string,object> payload,double day)
        {
            var stageTimer=System.Diagnostics.Stopwatch.StartNew();
            long candidatePairs=0,eligiblePairs=0,maxLeaderMs=0;
            var nobles=ReadDictionaryList(payload,"nobles").OrderBy(x=>ReadString(x,"heroStringId","") ,StringComparer.Ordinal).ToList();
            var clans=ReadDictionaryList(payload,"clans").OrderBy(x=>ReadString(x,"clanId","") ,StringComparer.Ordinal).ToList();
            var kingdoms=ReadDictionaryList(payload,"kingdoms");
            string timeline=ReadString(payload,"timelineId","main");
            int year=ReadInt(payload,"nativeYear",-1), proposals=0,rolls=0,refused=0;
            bool playerLetters = ReadBool(payload, "playerMarriageLetters", false);
            long period=ArrangedMarriagePolicy.Period(day),ts=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var playerOfferContext = playerLetters ? CurrentPlayerOfferContext(payload, timeline, day, period) : null;
            var blockedPlayerPairs = PlayerOfferExcludedPairs(playerOfferContext);
            ReputationService.HouseDecisionContext houseDecisions = null;
            foreach(var clan in clans.Where(x=>ReadString(x,"leaderId","")!="" && (!playerLetters || !ReadBool(x,"isPlayerClan",false))))
            {
                var leaderTimer=System.Diagnostics.Stopwatch.StartNew();
                try
                {
                string leaderId=ReadString(clan,"leaderId",""),clanId=ReadString(clan,"clanId","");
                if(RelationshipsStore.SelectMarriageLeaderRolls(c, new Dictionary<string,object>{{"t",timeline},{"p",period},{"l",leaderId}}).Any())continue;
                var leader=nobles.FirstOrDefault(x=>ReadString(x,"heroStringId","")==leaderId)??new Dictionary<string,object>();
                var members=nobles.Where(x=>ReadString(x,"clanId","")==clanId&&ReadString(x,"spouseId","")=="").ToList();
                double urgency=MarriageUrgency(clan,leader,members),chance=DialogueService.ClampDouble(.01+.04*urgency,.01,.05);
                double roll=StableUnit(campaign+"|"+timeline+"|marriage|"+period+"|"+leaderId);
                string rollStatus=members.Count==0?"no_member":roll<chance?"passed":"failed";
                RelationshipsStore.InsertMarriageLeaderRolls(c, new Dictionary<string,object>{{"id","marriage_roll_"+Guid.NewGuid().ToString("N")},{"t",timeline},{"p",period},{"l",leaderId},{"clan",clanId},{"day",day},{"chance",chance},{"roll",roll},{"u",urgency},{"status",rollStatus},{"ts",ts}});
                rolls++;
                WorldSimulationService.RecordWorldTestCounter(c,campaign,timeline,(int)Math.Floor(day),"marriages","leader_roll_"+period+"_"+leaderId,
                    new Dictionary<string,object>{{"arrangedLeaderRolls",1},{"arrangedRollPassed",rollStatus=="passed"?1:0},{"arrangedRollFailed",rollStatus=="failed"?1:0},{"arrangedNoEligibleMember",rollStatus=="no_member"?1:0}});
                if(rollStatus!="passed")continue;
                houseDecisions ??= new(c,campaign,timeline,day,clans.Select(row=>ReadString(row,"leaderId","")),true,
                    nobles.Where(row=>ReadString(row,"spouseId","")=="").Select(row=>ReadString(row,"heroStringId","")));
                var choices=new List<Dictionary<string,object>>();
                foreach(var a in members)
                foreach(var b in nobles.Where(x=>ReadString(x,"clanId","")!=clanId&&ReadString(x,"spouseId","")==""))
                {
                    candidatePairs++;
                    string aid=ReadString(a,"heroStringId",""),bid=ReadString(b,"heroStringId","");
                    if (!SnapshotMarriageEligible(a,b) || MarriagePairAlreadyActive(c,timeline,aid,bid)) continue;
                    if (playerLetters && ReadString(b, "clanId", "") == ReadString(payload, "playerClanId", "")
                        && blockedPlayerPairs.Contains(AmbientPairKey(aid, bid))) continue;
                    eligiblePairs++;
                    var other=clans.FirstOrDefault(x=>ReadString(x,"clanId","")==ReadString(b,"clanId","")); if(other==null)continue;
                    var otherLeader=nobles.FirstOrDefault(x=>ReadString(x,"heroStringId","")==ReadString(other,"leaderId",""))??new Dictionary<string,object>();
                    var choice = EvaluateArrangedChoice(c, campaign, timeline, day, year, kingdoms, clan, leader,
                        a, other, otherLeader, b, houseDecisions, playerLetters);
                    if (choice != null) choices.Add(choice);
                }
                var chosen = RankArrangedChoices(choices).FirstOrDefault();
                if(chosen==null)continue;
                RecordArrangedChoice(c, campaign, timeline, day, clan, leader, chosen, playerLetters);
                proposals++; if(ReadString(chosen,"refusal","")!="")refused++;
                }
                finally { maxLeaderMs=Math.Max(maxLeaderMs,leaderTimer.ElapsedMilliseconds); }
            }
            var supplemental = playerLetters ? TrySupplementalPlayerOffer(c, campaign, timeline, day, period, year,
                payload, nobles, clans, kingdoms, ref houseDecisions) : null;
            if (supplemental != null && ReadString(supplemental, "status", "") == "queued") proposals++;
            var performance=TestDict("campaignId",campaign,"timelineId",timeline,"periodIndex",period,
                "durationMs",stageTimer.ElapsedMilliseconds,"maxLeaderMs",maxLeaderMs,
                "candidatePairs",candidatePairs,"eligiblePairs",eligiblePairs,"leaderRolls",rolls);
            // Log measured work, without copying snapshots or candidate details.
            try { OperationsService.LogOperational("relationships.arranged_marriage_performance",performance); } catch { }
            var result = TestDict("arrangedCreated", proposals, "leaderRolls", rolls, "periodIndex", period,
                "refused", refused, "policyVersion", ArrangedMarriagePolicy.Version);
            if (supplemental != null) result["playerOfferSupplement"] = supplemental;
            return result;
        }

        private static IOrderedEnumerable<Dictionary<string, object>> RankArrangedChoices(IEnumerable<Dictionary<string, object>> choices)
            => choices.OrderByDescending(choice => ReadDouble(choice, "rank", 0))
                .ThenByDescending(choice => ReadDouble(choice, "sum", 0))
                .ThenBy(choice => ReadInt(choice, "gap", 0))
                .ThenBy(choice => ReadString(choice, "ids", ""), StringComparer.Ordinal);

        private static Dictionary<string, object> EvaluateArrangedChoice(ReignDbConnection connection, string campaign,
            string timeline, double day, int year, List<Dictionary<string, object>> kingdoms, Dictionary<string, object> clan,
            Dictionary<string, object> leader, Dictionary<string, object> first, Dictionary<string, object> other,
            Dictionary<string, object> otherLeader, Dictionary<string, object> second,
            ReputationService.HouseDecisionContext houseDecisions, bool playerLetters)
        {
            var quote = MarriageQuote(campaign, first, second, clan, other, kingdoms, year);
            if (quote == null) return null;

            string firstId = ReadString(first, "heroStringId", ""), secondId = ReadString(second, "heroStringId", "");
            string leaderId = ReadString(clan, "leaderId", ""), otherLeaderId = ReadString(other, "leaderId", "");
            double multiplier = ArrangedMarriageCourtshipMultiplier(connection, firstId, secondId, day);
            int houseA = houseDecisions.Adjustment(leaderId, ReadString(other, "clanId", ""), secondId);
            double approvalA = DynasticMarriageScore(clan, other, leader, first, second) * multiplier
                + (houseDecisions.Attitude(leaderId, secondId) ?? 0) / 5d + houseA;
            if (approvalA < 25) return null;

            int houseB = houseDecisions.Adjustment(otherLeaderId, ReadString(clan, "clanId", ""), firstId);
            double approvalB = DynasticMarriageScore(other, clan, otherLeader, second, first) * multiplier
                + (houseDecisions.Attitude(otherLeaderId, firstId) ?? 0) / 5d + houseB;
            int fee = ReadInt(quote, "fee", 0);
            string payer = ReadString(quote, "payerId", "");
            var payerClan = leaderId == payer ? clan : other;
            double available = ReadDouble(payerClan, "leaderGold", ReadDouble(payerClan, "gold", 0))
                - ReservedMarriageGold(connection, timeline, payer);
            string refusal = playerLetters && ReadBool(other, "isPlayerClan", false) ? ""
                : approvalB < 25 ? "approval_too_low" : available < fee ? "insufficient_funds" : "";
            var refusalTerms = new Dictionary<string, object>(quote);
            if (!ReadBool(quote, "royalException", false)) refusalTerms.Remove("nativeYear");
            string signature = Json.Serialize(new object[] { timeline, leaderId, otherLeaderId, firstId, secondId, refusalTerms, approvalB >= 25, available >= fee });
            string key = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(signature)));
            if (refusal != "" && RelationshipsStore.SelectArrangedMarriageRefusals(connection, TestDict("k", key, "t", timeline)).Any())
                return null;
            if (ReadBool(quote, "royalException", false) && RoyalMarriageReserved(connection, timeline, first, second, year))
                return null;

            int tierA = ReadInt(clan, "tier", 0), tierB = ReadInt(other, "tier", 0);
            return TestDict("a", first, "b", second, "other", other, "otherLeader", otherLeader, "quote", quote,
                "approvalA", approvalA, "approvalB", approvalB, "houseA", houseA, "houseB", houseB,
                "rank", ArrangedMarriagePolicy.Rank(approvalA, approvalB, tierA, tierB, ReadInt(quote, "fiefsA", 0), ReadInt(quote, "fiefsB", 0)),
                "sum", approvalA + approvalB, "gap", Math.Abs(tierA - tierB), "ids", firstId + "|" + secondId,
                "refusal", refusal, "refusalKey", key);
        }

        private static void RecordArrangedChoice(ReignDbConnection connection, string campaign, string timeline,
            double day, Dictionary<string, object> clan, Dictionary<string, object> leader,
            Dictionary<string, object> choice, bool playerLetters)
        {
            var first = ReadDictionary(choice, "a");
            var second = ReadDictionary(choice, "b");
            var targetClan = ReadDictionary(choice, "other");
            double scoreA = ReadDouble(choice, "approvalA", 0), scoreB = ReadDouble(choice, "approvalB", 0);
            string refusal = ReadString(choice, "refusal", "");
            bool player = ReadBool(clan, "isPlayerClan", false) || ReadBool(targetClan, "isPlayerClan", false);
            bool diplomatic = ReadString(clan, "kingdomId", "") != ReadString(targetClan, "kingdomId", "")
                && (ReadBool(clan, "isRulingClan", false) || ReadBool(targetClan, "isRulingClan", false));
            var detail = TestDict("leaderAApproval", scoreA, "leaderBApproval", scoreB, "compelled", true,
                "marriageTerms", ReadDictionary(choice, "quote"), "refusalReason", refusal,
                "refusalKey", ReadString(choice, "refusalKey", ""), "diplomaticPackageRequired", diplomatic,
                "leaderAHouseAdjustment", ReadInt(choice, "houseA", 0), "leaderBHouseAdjustment", ReadInt(choice, "houseB", 0));
            string status = refusal != "" ? "refused"
                : player ? (playerLetters ? "player_offer_pending" : "player_court_pending")
                : diplomatic ? "awaiting_diplomacy" : "approved";
            CreateMarriageEvaluation(connection, campaign, timeline, "arranged", status, day, first, second, clan, targetClan,
                Math.Min(scoreA, scoreB), ArrangedMarriageResentment(first, second, leader, scoreA),
                ArrangedMarriageResentment(second, first, ReadDictionary(choice, "otherLeader"), scoreB), detail);
        }

        private static Dictionary<string, object> CurrentPlayerOfferContext(Dictionary<string, object> payload,
            string timeline, double snapshotDay, long period)
        {
            var context = ReadDictionary(payload, "playerOfferContext");
            double liveDay = ReadDouble(context, "worldDay", -1d);
            return context != null && ReadString(context, "timelineId", "") == timeline && double.IsFinite(liveDay)
                && liveDay >= snapshotDay && ArrangedMarriagePolicy.Period(liveDay) == period ? context : null;
        }

        private static HashSet<string> PlayerOfferExcludedPairs(Dictionary<string, object> context) =>
            ReadDictionaryList(context, "activePairs").Concat(ReadDictionaryList(context, "coolingPairs"))
                .Select(pair => (Recipient: ReadString(pair, "recipientId", ""), Prospect: ReadString(pair, "prospectId", "")))
                .Where(pair => pair.Recipient.Length != 0 && pair.Prospect.Length != 0)
                .Select(pair => AmbientPairKey(pair.Recipient, pair.Prospect)).ToHashSet(StringComparer.Ordinal);

        private static Dictionary<string, object> TrySupplementalPlayerOffer(ReignDbConnection connection, string campaign,
            string timeline, double snapshotDay, long period, int year, Dictionary<string, object> payload,
            List<Dictionary<string, object>> nobles, List<Dictionary<string, object>> clans,
            List<Dictionary<string, object>> kingdoms, ref ReputationService.HouseDecisionContext houseDecisions)
        {
            if (ReadDictionary(payload, "playerOfferContext") == null) return TestDict("status", "missing_context");
            var context = CurrentPlayerOfferContext(payload, timeline, snapshotDay, period);
            if (context == null) return TestDict("status", "stale_snapshot");
            double liveDay = ReadDouble(context, "worldDay", snapshotDay);

            string playerId = ReadString(payload, "playerId", "");
            string playerClanId = ReadString(payload, "playerClanId", "");
            var playerClan = clans.FirstOrDefault(clan => ReadBool(clan, "isPlayerClan", false)
                && ReadString(clan, "clanId", "") == playerClanId);
            if (playerClan == null || string.IsNullOrWhiteSpace(playerId)) return TestDict("status", "no_player_clan");

            double playerRenown = ReadDouble(playerClan, "renown", 0);
            double ceiling = ArrangedMarriagePolicy.PlayerOfferWeeklyCeiling(playerRenown);
            // This stream is independent of NPC rolls and stable across a reload of the same week.
            string seed = campaign + "|player-marriage-offer-v1|" + period.ToString(CultureInfo.InvariantCulture);
            double roll = StableUnit(seed + "|offer");
            if (roll >= ceiling) return TestDict("status", "missed_ceiling", "renown", playerRenown, "roll", roll, "chance", ceiling);

            string playerLeaderId = ReadString(playerClan, "leaderId", "");
            var playerLeader = nobles.FirstOrDefault(hero => ReadString(hero, "heroStringId", "") == playerLeaderId)
                ?? new Dictionary<string, object>();
            var unmarriedByClan = nobles.Where(hero => ReadString(hero, "spouseId", "") == "")
                .ToLookup(hero => ReadString(hero, "clanId", ""), StringComparer.Ordinal);
            var recipients = unmarriedByClan[playerClanId].ToList();
            if (recipients.Count == 0) return TestDict("status", "no_candidates");

            var hostileClans = new HashSet<string>(ReadStringList(context, "hostileClanIds"), StringComparer.Ordinal);
            var blockedPairs = PlayerOfferExcludedPairs(context);
            var activePairs = RelationshipsStore.SelectActivePlayerClanMarriagePairs(connection, TestDict("timeline", timeline, "clan", playerClanId))
                .Select(pair => AmbientPairKey(ReadString(pair, "hero_a_id", ""), ReadString(pair, "hero_b_id", "")))
                .ToHashSet(StringComparer.Ordinal);
            var reservedHeroes = WorldSimulationService.TableExists(connection, "relationship_marriage_reservations")
                ? RelationshipsStore.SelectRelationshipMarriageReservations2(connection)
                    .Select(row => ReadString(row, "hero_id", "")).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            houseDecisions ??= new(connection, campaign, timeline, snapshotDay,
                clans.Select(clan => ReadString(clan, "leaderId", "")),
                true, unmarriedByClan.SelectMany(group => group.Select(hero => ReadString(hero, "heroStringId", ""))));

            var playerChoices = new List<(Dictionary<string, object> Choice, Dictionary<string, object> Clan,
                Dictionary<string, object> Leader, int Band, double Weight)>();
            var familyChoices = new List<(Dictionary<string, object> Choice, Dictionary<string, object> Clan,
                Dictionary<string, object> Leader, int Band, double Weight)>();

            foreach (var proposer in clans)
            {
                string proposerId = ReadString(proposer, "clanId", "");
                if (proposerId.Length == 0 || proposerId == playerClanId || hostileClans.Contains(proposerId)) continue;
                string leaderId = ReadString(proposer, "leaderId", "");
                var leader = nobles.FirstOrDefault(hero => ReadString(hero, "heroStringId", "") == leaderId
                    && ReadString(hero, "clanId", "") == proposerId && ReadBool(hero, "isAlive", false));
                if (leader == null) continue;
                var choices = new List<Dictionary<string, object>>();
                foreach (var prospect in unmarriedByClan[proposerId])
                foreach (var recipient in recipients)
                {
                    string prospectId = ReadString(prospect, "heroStringId", "");
                    string recipientId = ReadString(recipient, "heroStringId", "");
                    if (blockedPairs.Contains(AmbientPairKey(recipientId, prospectId)) || reservedHeroes.Contains(prospectId)
                        || reservedHeroes.Contains(recipientId) || !SnapshotMarriageEligible(prospect, recipient)
                        || activePairs.Contains(AmbientPairKey(prospectId, recipientId))) continue;
                    var choice = EvaluateArrangedChoice(connection, campaign, timeline, snapshotDay, year, kingdoms, proposer,
                        leader, prospect, playerClan, playerLeader, recipient, houseDecisions, true);
                    if (choice != null) choices.Add(choice);
                }

                double ratio = ArrangedMarriagePolicy.PlayerOfferRenownRatio(playerRenown, ReadDouble(proposer, "renown", 0));
                int band = ArrangedMarriagePolicy.PlayerOfferSenderBand(ratio);
                double weight = ArrangedMarriagePolicy.PlayerOfferSenderWeight(ratio);
                var ordered = RankArrangedChoices(choices).ToList();
                var playerChoice = ordered.FirstOrDefault(choice => ReadString(ReadDictionary(choice, "b"), "heroStringId", "") == playerId);
                var familyChoice = ordered.FirstOrDefault(choice => ReadString(ReadDictionary(choice, "b"), "heroStringId", "") != playerId);
                if (playerChoice != null) playerChoices.Add((playerChoice, proposer, leader, band, weight));
                if (familyChoice != null) familyChoices.Add((familyChoice, proposer, leader, band, weight));
            }

            if (playerChoices.Count == 0 && familyChoices.Count == 0) return TestDict("status", "no_candidates");
            bool forPlayer = familyChoices.Count == 0
                || playerChoices.Count != 0 && StableUnit(seed + "|recipient") < 0.5d;
            var pool = forPlayer ? playerChoices : familyChoices;
            var representatives = pool.GroupBy(entry => entry.Band).OrderBy(group => group.Key)
                .Select(group =>
                {
                    var leading = RankArrangedChoices(group.Select(entry => entry.Choice)).First();
                    return group.First(entry => ReferenceEquals(entry.Choice, leading));
                }).ToList();
            double chance = ceiling * representatives.Max(entry => entry.Weight);
            var result = TestDict("status", "missed", "periodIndex", period, "eligibleSendingClans", pool.Count,
                "renown", playerRenown, "chance", chance, "roll", roll, "recipientGroup", forPlayer ? "player" : "clan");
            if (roll >= chance) return result;

            double selection = StableUnit(seed + "|sender") * representatives.Sum(entry => entry.Weight);
            var winner = representatives.Last();
            foreach (var entry in representatives)
            {
                selection -= entry.Weight;
                if (selection >= 0) continue;
                winner = entry;
                break;
            }
            RecordArrangedChoice(connection, campaign, timeline, liveDay, winner.Clan, winner.Leader, winner.Choice, true);
            result["status"] = "queued";
            result["senderClanId"] = ReadString(winner.Clan, "clanId", "");
            result["recipientId"] = ReadString(ReadDictionary(winner.Choice, "b"), "heroStringId", "");
            return result;
        }

        private static double ReservedMarriageGold(ReignDbConnection c,string timeline,string payer)
            => RelationshipsStore.SelectMarriageEvaluations(c, new Dictionary<string,object>{{"t",timeline}})
                .Select(x=>ReadDictionary(TryParseJsonObject(ReadString(x,"payload_json","{}")),"marriageTerms"))
                .Where(x=>x!=null&&ReadString(x,"payerId","")==payer).Sum(x=>ReadDouble(x,"fee",0));

        private static bool RoyalMarriageReserved(ReignDbConnection c,string timeline,Dictionary<string,object> a,Dictionary<string,object> b,int year)
            => RelationshipsStore.SelectMarriageEvaluations2(c, new Dictionary<string,object>{{"t",timeline}})
                .Any(row=> {var terms=ReadDictionary(TryParseJsonObject(ReadString(row,"payload_json","{}")),"marriageTerms");return terms!=null&&ReadInt(terms,"nativeYear",-1)==year&&ReadBool(terms,"royalException",false)
                    &&new[]{ReadString(a,"heroStringId",""),ReadString(b,"heroStringId","")}.Any(id=>id==ReadString(row,"hero_a_id","")||id==ReadString(row,"hero_b_id",""));});

        internal static void ApplyMarriageLeaderEffect(ReignDbConnection c,string campaign,string timeline,string proposal,string from,string to,int delta,double day)
        {
            string key=proposal+"|leaders|"+from+"|"+to;
            if(from==""||to==""||from==to||RelationshipsStore.SelectArrangedMarriageEffects(c, new Dictionary<string,object>{{"k",key}}).Any())return;
            delta = BudgetAcceptedDirectGain(c, timeline, from, to, "arranged_marriage_leaders", proposal, day, delta);
            ApplyAuthoritativeRelationshipDelta(c,campaign,from,to,delta,day,"arranged_marriage_leaders",timeline,true);
            RelationshipsStore.InsertArrangedMarriageEffects(c, new Dictionary<string,object>{{"k",key},{"t",timeline},{"p",proposal},{"d",delta}});
        }

        private static void RevalidateLegacyMarriageOffers(ReignDbConnection c,string timeline,double day)
        {
            foreach(var row in RelationshipsStore.SelectMarriageEvaluations3(c, new Dictionary<string,object>{{"t",timeline}}))
            {
                var quote=ReadDictionary(TryParseJsonObject(ReadString(row,"payload_json","{}")),"marriageTerms");
                if(ReadInt(quote,"policyVersion",0)==ArrangedMarriagePolicy.Version && day-ReadDouble(row,"world_day",day)<=14d)continue;
                string id=ReadString(row,"evaluation_id","");
                RelationshipsStore.UpdateMarriageEvaluations(c, new Dictionary<string,object>{{"id",id}});
                foreach(var action in RelationshipsStore.SelectRelationshipDirectorActions(c))
                {
                    if(ReadString(TryParseJsonObject(ReadString(action,"payload_json","{}")),"evaluationId","")!=id)continue;
                    string actionId=ReadString(action,"director_action_id","");
                    RelationshipsStore.UpdateRelationshipDirectorActions(c, TestDict("id",actionId));
                    RelationshipsStore.DeleteRelationshipMarriageReservations(c, TestDict("id",actionId));
                }
                if(RelationshipsStore.SelectSqliteMaster(c).Any())
                    RelationshipsStore.UpdateCourtMatters(c, TestDict("t",timeline,"s","marriage_evaluation:"+id));
                // Do not invoice or grandfather an old agreement. Native execution also rejects missing quotes.
            }
        }

        private static Dictionary<string, object> CompletedDiplomaticMarriageTerms(string status, Dictionary<string, object> record)
        {
            if (status != "completed" || ReadString(record, "source", "") != "world_diplomacy_director") return null;
            var terms = ReadDictionary(record, "terms") ?? TryParseJsonObject(ReadString(record, "termsJson", "{}"));
            return ReadInt(ReadDictionary(terms, "marriageTerms"), "policyVersion", 0) == ArrangedMarriagePolicy.Version
                ? terms : null;
        }

        internal static bool ReportsNativeDiplomaticMarriageSettlement(Dictionary<string, object> report)
            => ReadString(report, "source", "") == "world_diplomacy_director"
                && ReadDictionaryList(ReadDictionary(report, "result"), "effects").Any(effect =>
                    ReadString(effect, "effectType", "") == "diplomatic_marriage_settled");

        private static bool CurrentDiplomaticMarriageScope(ReignDbConnection connection, Dictionary<string, object> evidence)
            => ReadString(evidence, "sharedActivityGeneration", "").Length > 0
                && DialogueService.SharedActivityGenerationMatches(connection, evidence)
                && WorldSimulationService.TableExists(connection, "world_history_timelines")
                && WorldSimulationService.ActiveWorldHistoryTimeline(connection) == ReadString(evidence, "timelineId", "");

        internal const string DiplomaticMarriageOriginTimelineField = "diplomaticMarriageOriginTimelineId";

        internal static bool ReportsLegacyDiplomaticMarriage(Dictionary<string, object> report)
        {
            var result = ReadDictionary(report, "result");
            var effects = ReadDictionaryList(result, "effects");
            if (effects.Count == 0) effects = ReadDictionaryList(result, "Effects");
            return effects.Any(effect => ReadString(effect, "type", "") == "marriage_completed");
        }

        internal sealed record DiplomaticMarriageReportScope(string Timeline, string Generation, HashSet<string> AncestorTimelines,
            Dictionary<string, object> SavedRow);

        // Called while holding timeline ownership but before the action queue's FileLock.
        internal static DiplomaticMarriageReportScope CaptureDiplomaticMarriageReportScope(string campaign, string id,
            Dictionary<string, object> report, bool native)
        {
            using var c = ReignDatabase.OpenCampaignConnection(campaign);
            if (native && !CurrentDiplomaticMarriageScope(c, report)) return null;
            if (!native && !WorldSimulationService.TableExists(c, "world_history_timelines"))
                WorldSimulationService.EnsureWorldHistorySchema(c);
            string timeline = WorldSimulationService.ActiveWorldHistoryTimeline(c);
            string generation = ReadString(DialogueService.ReadMemoryPrecisionState(c), "restore_generation", "");
            string reportedTimeline = ReadString(report, "timelineId", "");
            string reportedGeneration = ReadString(report, "sharedActivityGeneration", "");
            if (generation.Length == 0 || (reportedTimeline.Length != 0 && timeline != reportedTimeline)
                || (reportedGeneration.Length != 0 && generation != reportedGeneration)) return null;

            var active = WorldSimulationStore.SelectWorldHistoryTimelines(c, TestDict("id", timeline)).FirstOrDefault();
            string parent = ReadString(active, "parent_timeline_id", "");
            var context = parent.Length == 0 ? null : VerifiedDiplomaticMarriageRestoreContext(c, timeline);
            string head = ReadString(context, "head_event_id", "");
            var saved = context != null && head == ReadString(active, "fork_event_id", "")
                ? PersistenceService.ReadSaveSyncActionQueueRow(campaign, ReadString(context, "save_point_id", ""), parent,
                    ReadLong(context, "head_sequence", 0), head, id)
                : null;
            HashSet<string> ancestors = null;
            if (saved != null)
            {
                ancestors = new HashSet<string>(StringComparer.Ordinal);
                while (parent.Length > 0)
                {
                    if (parent == timeline || ancestors.Contains(parent))
                    {
                        ancestors.Clear();
                        break;
                    }
                    var ancestor = WorldSimulationStore.SelectWorldHistoryTimelines(c, TestDict("id", parent)).FirstOrDefault();
                    if (ancestor == null) break;
                    ancestors.Add(parent);
                    parent = ReadString(ancestor, "parent_timeline_id", "");
                }
            }
            return new DiplomaticMarriageReportScope(timeline, generation, ancestors, saved);
        }

        private static Dictionary<string, object> VerifiedDiplomaticMarriageRestoreContext(ReignDbConnection c, string timeline)
        {
            if (!WorldSimulationService.TableExists(c, "memory_restored_source_context")) return null;
            var context = DialogueService.RestoredMemorySourceContext(c, timeline);
            string session = ReadString(context, "load_session_id", "");
            return TerminalActionReportProtocol.IsTrustedIdentifier(session)
                && !session.StartsWith(TerminalActionReportProtocol.ImportedLoadSession, StringComparison.Ordinal)
                && TerminalActionReportProtocol.IsTrustedIdentifier(ReadString(context, "save_point_id", ""))
                && ReadString(context, "source_generation", "").Length > 0 ? context : null;
        }

        private static bool RestoredDiplomaticMarriageScope(ReignDbConnection c, Dictionary<string, object> admission)
        {
            // Only a server-admitted row from the current restored queue can use snapshot provenance.
            string timeline = ReadString(admission, "timelineId", ""), source = ReadString(admission, "sharedActivityGeneration", "");
            if (timeline.Length == 0 || source.Length == 0 || !WorldSimulationService.TableExists(c, "world_history_timelines")
                || WorldSimulationService.ActiveWorldHistoryTimeline(c) != timeline)
                return false;
            var context = VerifiedDiplomaticMarriageRestoreContext(c, timeline);
            return ReadString(context, "source_generation", "") == source
                && ReadDouble(admission, "worldDay", 0d) <= ReadDouble(context, "world_day", 0d);
        }

        internal static Dictionary<string, object> DiplomaticMarriageCompletion(string actionId, string status,
            Dictionary<string, object> record, Dictionary<string, object> report, DiplomaticMarriageReportScope scope)
        {
            var terms = CompletedDiplomaticMarriageTerms(status, record);
            if (terms == null || scope == null) return null;
            bool native = ReportsNativeDiplomaticMarriageSettlement(report);
            if (native ? !VerifiedNativeDiplomaticMarriage(actionId, terms, report) : !ReportsLegacyDiplomaticMarriage(report))
                return null;

            string origin = ReadFirstString(record, DiplomaticMarriageOriginTimelineField, "timelineId");
            // Older unscoped rows can keep the explicit legacy effect on their
            // first completion. An ordinary modern completion without an origin
            // cannot establish new settlement authority.
            if (origin.Length == 0 && native) return null;
            if (origin.Length > 0 && origin != scope.Timeline
                && (scope.SavedRow == null || scope.AncestorTimelines?.Contains(origin) != true
                    || ActionPipelineService.IsTerminalActionReportStatus(ReadString(scope.SavedRow, "status", ""))
                    || Json.Serialize(ReadDictionary(scope.SavedRow, "record")) != Json.Serialize(record))) return null;
            return TestDict("timelineId", scope.Timeline, "sharedActivityGeneration", scope.Generation,
                "worldDay", ReadDouble(report, "worldDay", 0d));
        }

        private static bool VerifiedNativeDiplomaticMarriage(string actionId, Dictionary<string, object> terms,
            Dictionary<string, object> report)
        {
            var result = ReadDictionary(report, "result");
            if (!ReadBool(result, "success", false) || !ReadBool(result, "completed", false)) return false;

            string first = ReadFirstString(terms, "marriageHero1StringId", "groomHeroStringId");
            string second = ReadFirstString(terms, "marriageHero2StringId", "brideHeroStringId", "spouseHeroStringId");
            if (first.Length == 0 || second.Length == 0 || first == second) return false;

            var spouses = ReadDictionaryList(result, "changedEntities")
                .Where(change => ReadString(change, "entityType", "") == "hero" && ReadString(change, "changeType", "") == "spouse_changed")
                .Select(change => ReadString(change, "id", "")).ToHashSet(StringComparer.Ordinal);
            var effects = ReadDictionaryList(result, "effects");
            if (!spouses.SetEquals(new[] { first, second }) || !effects.Any(effect =>
                ReadString(effect, "effectType", "") == "marriage_completed" && ReadString(effect, "entityType", "") == "hero"
                && spouses.Contains(ReadString(effect, "id", "")))) return false;

            int fee = ReadInt(ReadDictionary(terms, "marriageTerms"), "fee", -1);
            string quotedFee = fee.ToString(CultureInfo.InvariantCulture);
            return fee >= 0 && effects.Any(effect => ReadString(effect, "effectType", "") == "diplomatic_marriage_settled"
                && ReadString(effect, "entityType", "") == "action" && ReadString(effect, "id", "") == actionId
                && effect.TryGetValue("detail", out object value) && value is string paidFee && paidFee == quotedFee);
        }

        internal static bool FinalizeDiplomaticMarriageEffects(string campaign, string id,
            Dictionary<string, object> record, Dictionary<string, object> admittedCompletion, Action beforeCommit = null)
        {
            var terms = CompletedDiplomaticMarriageTerms("completed", record);
            if (terms == null || admittedCompletion == null) return false;
            var quote = ReadDictionary(terms, "marriageTerms");
            // Both activation routes share this fence through the affinity commit.
            using var timelineScope = WorldSimulationService.EnterWorldHistoryTimelineScope(campaign);
            using var ownership = PersistenceService.EnterCampaignWorkLock(CampaignRelationshipWriteLock(campaign));
            using var c = ReignDatabase.OpenCampaignConnection(campaign);
            EnsureRelationshipDirectorSchema(c);
            string timeline = ReadString(admittedCompletion, "timelineId", "");
            double day = ReadDouble(admittedCompletion, "worldDay", 0d);
            string leaderA = ReadString(quote, "leaderAId", ""), leaderB = ReadString(quote, "leaderBId", "");
            using var tx = c.BeginTransaction();
            if (!CurrentDiplomaticMarriageScope(c, admittedCompletion)
                && !RestoredDiplomaticMarriageScope(c, admittedCompletion)) return false;
            ApplyMarriageLeaderEffect(c, campaign, timeline, "diplomatic_" + id, leaderA, leaderB, 20, day);
            ApplyMarriageLeaderEffect(c, campaign, timeline, "diplomatic_" + id, leaderB, leaderA, 20, day);
            beforeCommit?.Invoke();
            tx.Commit();
            return true;
        }

        private static List<Dictionary<string,object>> RunArrangedMarriageSelfTests()
        {
            var results=new List<Dictionary<string,object>>();
            void Check(string id,bool pass)=>results.Add(TestDict("caseId","arranged_"+id,"passed",pass,"summary",id));
            string campaign="__arranged_test_"+Guid.NewGuid().ToString("N");
            Check("fixture_is_internal",CampaignFileService.IsInternalCampaignId(campaign));
            try
            {
                using var c=ReignDatabase.OpenCampaignConnection(campaign);
                EnsureRelationshipDirectorSchema(c);EnsureMbtiRelationshipSchema(c);EnsureRelationshipLifecycleSchema(c);
                EnsureNotableMbtiSchema(c);
                EnsureRelationshipFlingSchemaCore(c);
                foreach (var declaration in RelationshipMaintenanceShapes)
                {
                    var actualColumns = RelationshipsStore.SelectPgAttribute(c, TestDict("table",declaration.Key)).Select(row=>ReadString(row,"name","")).ToHashSet(StringComparer.Ordinal);
                    var actualIndexes = RelationshipsStore.SelectPgIndex(c, TestDict("table",declaration.Key)).Select(row=>ReadString(row,"name","")).ToHashSet(StringComparer.Ordinal);
                    Check("readiness_shape_"+declaration.Key,
                        actualColumns.SetEquals(declaration.Value.Columns.Split(','))
                        && actualIndexes.SetEquals(declaration.Value.Indexes.Split(',',StringSplitOptions.RemoveEmptyEntries)));
                }
                WorldSimulationService.EnsureWorldTestSchema(c); ReputationService.EnsureRumorSchema(c); EnsureClanConflictSchema(c);
                var priorRetryScope=ReignDatabase.CurrentSqlRetrySuppression;
                bool nestedRetryRestored=false;
                using(var independent=ReignDatabase.OpenCampaignConnection(campaign))
                using(var outerRetryScope=new ReignDatabase.SqlStatementRetrySuppression(c))
                {
                    Check("retry_scope_is_connection_specific",ReignDatabase.SqlStatementRetriesSuppressed(c) && !ReignDatabase.SqlStatementRetriesSuppressed(independent));
                    try { using var innerRetryScope=new ReignDatabase.SqlStatementRetrySuppression(c); throw new InvalidOperationException("fixture"); }
                    catch(InvalidOperationException) { nestedRetryRestored=ReferenceEquals(ReignDatabase.CurrentSqlRetrySuppression,outerRetryScope); }
                }
                Check("retry_scope_restores_nested_exception",nestedRetryRestored && ReferenceEquals(ReignDatabase.CurrentSqlRetrySuppression,priorRetryScope));
                Check("world_readiness_does_not_block_data_writers",
                    RelationshipReadinessLeavesWritersUnblocked(campaign,"world_test_native_heartbeats","updated_ts",
                        _ => { if(!ReadBool(WorldSimulationService.BuildWorldTestReadiness(campaign,"main"),"ok",false)) throw new InvalidOperationException("Readiness was unavailable."); }));
                using (var locked=ReignDatabase.OpenCampaignConnection(campaign))
                using (var held=locked.BeginTransaction())
                {
                    RelationshipsStore.Lock(locked);
                    var blocked=System.Diagnostics.Stopwatch.StartNew();
                    bool rejected=false;
                    int statementRetries=0;
                    var priorRetryObserver=ReignDatabase.SqlContentionRetryObserverForTests;
                    try
                    {
                        ReignDatabase.SqlContentionRetryObserverForTests=_=>statementRetries++;
                        try { WorldSimulationService.BuildWorldTestReadiness(campaign,"main"); }
                        catch(Npgsql.PostgresException ex) when(ex.SqlState=="55P03") { rejected=true; }
                    }
                    finally { ReignDatabase.SqlContentionRetryObserverForTests=priorRetryObserver; }
                    Check("world_readiness_lock_deadline",rejected && blocked.ElapsedMilliseconds<1500);
                    Check("world_readiness_does_not_retry_aborted_transaction",statementRetries==0 && ReferenceEquals(ReignDatabase.CurrentSqlRetrySuppression,priorRetryScope));
                    using(var retryConnection=ReignDatabase.OpenCampaignConnection(campaign))
                    {
                        RelationshipsStore.Set(retryConnection);
                        try
                        {
                            ReignDatabase.SqlContentionRetryObserverForTests=_=> { statementRetries++; held.Rollback(); };
                            RelationshipsStore.CountWorldTestNativeHeartbeats(retryConnection);
                            Check("ordinary_autocommit_contention_still_retries",statementRetries==1);
                        }
                        finally
                        {
                            ReignDatabase.SqlContentionRetryObserverForTests=priorRetryObserver;
                            RelationshipsStore.Set2(retryConnection);
                        }
                    }
                }
                Check("world_readiness_clean_after_failure",ReadBool(WorldSimulationService.BuildWorldTestReadiness(campaign,"main"),"ok",false));
                RelationshipsSchema.DropIdxWorldTestHeartbeatDay(c);
                var observedReadiness=WorldSimulationService.BuildWorldTestReadiness(campaign,"main");
                Check("world_readiness_does_not_repair_schema",
                    ReadBool(observedReadiness,"ok",false) && !RelationshipsStore.SelectPgIndexes(c).Any());
                RelationshipsSchema.DropWorldTestNativeHeartbeats(c);
                bool missingReadinessRejected=false;
                try { WorldSimulationService.BuildWorldTestReadiness(campaign,"main"); }
                catch(Npgsql.PostgresException ex) when(ex.SqlState=="42P01") { missingReadinessRejected=true; }
                Check("world_readiness_missing_schema_fails_closed",missingReadinessRejected && !WorldSimulationService.TableExists(c,"world_test_native_heartbeats"));
                WorldSimulationService.EnsureWorldTestSchema(c);
                Check("readiness_probe_detects_redundant_ddl",
                    !RelationshipReadinessLeavesWritersUnblocked(campaign,
                        "relationship_native_targets", "claimed_ts", reader =>
                            RelationshipsSchema.CreateIndexRelationshipNativeTargetsStatus(reader)));
                Check("native_target_readiness_during_writes",
                    RelationshipReadinessLeavesWritersUnblocked(campaign,
                        "relationship_native_targets", "claimed_ts", EnsureRelationshipNativeTargetSchema));
                Check("fling_readiness_during_writes",
                    RelationshipReadinessLeavesWritersUnblocked(campaign,
                        "relationship_fling_rolls", "roll", EnsureRelationshipFlingSchemaCore));
                Check("notable_readiness_during_writes",
                    RelationshipReadinessLeavesWritersUnblocked(campaign,
                        "notable_mbti_profiles", "updated_ts", EnsureNotableMbtiSchema));
                RelationshipsSchema.DropIdxRelationshipNativeTargetsStatus(c);
                using (var migration=c.BeginTransaction())
                {
                    EnsureRelationshipNativeTargetSchema(c);
                    migration.Rollback();
                }
                Check("rolled_back_readiness_not_cached",
                    !PostgreSqlRelationshipTableReady(c,"relationship_native_targets","revision,requires_observation","idx_relationship_native_targets_status"));
                EnsureRelationshipNativeTargetSchema(c);
                Check("missing_index_repaired_after_rollback",
                    PostgreSqlRelationshipTableReady(c,"relationship_native_targets","revision,requires_observation","idx_relationship_native_targets_status"));
                foreach(string hero in new[]{"proposer","respondent"})
                    RelationshipsStore.InsertRelationshipPersonalities(c, TestDict("id",hero));
                Check("lock_probe_detects_inverted_order",
                    !MarriageWorkWaitLeavesDatabaseAvailable(campaign, () =>
                    {
                        using var inverted=ReignDatabase.OpenCampaignConnection(campaign);
                        using var transaction=inverted.BeginTransaction();
                        RelationshipsStore.SelectArrangedMarriageEffects2(inverted);
                        using var ownership=PersistenceService.EnterCampaignWorkLock(CampaignRelationshipWriteLock(campaign));
                        transaction.Commit();
                    }));
                using(var tx=c.BeginTransaction())
                {
                    ApplyMarriageLeaderEffect(c,campaign,"main","refusal","proposer","respondent",-10,7);
                    ApplyMarriageLeaderEffect(c,campaign,"main","refusal","proposer","respondent",-10,7);
                    tx.Commit();
                }
                var pair=RelationshipsStore.SelectRelationshipPairChemistry3(c).First();
                Check("refusal_direction_and_replay",ReadInt(pair,"affinity_a_to_b",0)==-10&&ReadInt(pair,"affinity_b_to_a",0)==0);
                using(var tx=c.BeginTransaction())
                {
                    ApplyMarriageLeaderEffect(c,campaign,"main","success","proposer","respondent",20,14);
                    ApplyMarriageLeaderEffect(c,campaign,"main","success","respondent","proposer",20,14);
                    ApplyMarriageLeaderEffect(c,campaign,"main","success","proposer","respondent",20,14);
                    tx.Commit();
                }
                pair=RelationshipsStore.SelectRelationshipPairChemistry3(c).First();
                Check("success_bilateral_and_replay",ReadInt(pair,"affinity_a_to_b",0)==10&&ReadInt(pair,"affinity_b_to_a",0)==20);
                Check("no_self_effect",RelationshipsStore.SelectArrangedMarriageEffects3(c).Count==3);
                var a=TestDict("heroStringId","royal","isRulingClanMember",true,"clanFiefCount",4);
                var b=TestDict("heroStringId","suitor","isRulingClanMember",false,"clanFiefCount",0);
                var ca=TestDict("clanId","pethros","leaderId","respondent","tier",6,"fiefCount",4);
                var cb=TestDict("clanId","vardicus","leaderId","proposer","tier",1,"fiefCount",0);
                int allowedYear=Enumerable.Range(1000,1000).First(y=>ArrangedMarriagePolicy.RoyalAllowed(campaign,"royal",true,0,y));
                int refusedYear=Enumerable.Range(1000,1000).First(y=>!ArrangedMarriagePolicy.RoyalAllowed(campaign,"royal",true,0,y));
                var quote=MarriageQuote(campaign,a,b,ca,cb,new List<Dictionary<string,object>>(),allowedYear);
                Check("ira_exact_fee_and_payer",ReadInt(quote,"fee",0)==100000&&ReadString(quote,"payerId","")=="proposer");
                Check("royal_gate_no_landless_bypass",MarriageQuote(campaign,a,b,ca,cb,new List<Dictionary<string,object>>(),refusedYear)==null);
                var reverse=MarriageQuote(campaign,b,a,cb,ca,new List<Dictionary<string,object>>(),allowedYear);
                Check("proposer_reversal",ReadInt(reverse,"fee",0)==100000&&ReadString(reverse,"payerId","")=="proposer");
                var payload=TestDict("campaignId",campaign,"timelineId","main","worldDay",7d,"nativeYear",allowedYear,
                    "nobles",new List<Dictionary<string,object>>(),"clans",new List<Dictionary<string,object>>());
                var first=RunRelationshipDirector(payload,false);var replay=RunRelationshipDirector(payload,false);
                payload["worldDay"]=14d;var next=RunRelationshipDirector(payload,false);
                Check("weekly_period_completion_not_skip",ReadBool(first,"ok",false)&&ReadBool(replay,"idempotent",false)&&ReadBool(next,"ok",false));
                Check("periods_saved_independently",RelationshipsStore.SelectArrangedMarriagePeriods(c).Count==2);
                string proposer=Enumerable.Range(0,1000000).Select(i=>"leader"+i).First(h=>StableUnit(campaign+"|fixture|marriage|1|"+h)<.01&&StableUnit(campaign+"|fixture|marriage|2|"+h)<.01);
                string respondent=Enumerable.Range(0,10000).Select(i=>"other"+i).First(h=>StableUnit(campaign+"|fixture|marriage|1|"+h)>.05&&StableUnit(campaign+"|fixture|marriage|2|"+h)>.05);
                foreach(string hero in new[]{proposer,respondent})RelationshipsStore.InsertRelationshipPersonalities(c, TestDict("id",hero));
                Dictionary<string,object> HeroRow(string id,string clan,bool female,bool available)=>TestDict("heroStringId",id,"clanId",clan,"isAlive",true,"age",20d,"isFemale",female,"spouseId",available?"":"existing","nativeCanMarry",true,"nativeMarriageClanSuitable",true,"childrenCount",0,"cultureId","empire");
                var lower=TestDict("clanId","lower","leaderId",proposer,"tier",1,"gold",60000,"leaderGold",60000,"fiefCount",0,"kingdomId","empire","cultureId","empire");
                var upper=TestDict("clanId","upper","leaderId",respondent,"tier",6,"gold",500000,"leaderGold",500000,"fiefCount",4,"kingdomId","empire","cultureId","empire");
                var input=TestDict("campaignId",campaign,"timelineId","fixture","worldDay",7d,"nativeYear",1090,
                    "clans",new List<Dictionary<string,object>>{lower,upper},"nobles",new List<Dictionary<string,object>> {
                        HeroRow(proposer,"lower",false,false),HeroRow(respondent,"upper",false,false),HeroRow("son","lower",false,true),HeroRow("daughter","upper",true,true) });
                WorldSimulationService.EnsureWorldTestTelemetrySchema(c);
                string MarriageVariant(bool compact,bool funded)
                {
                    var variant=new Dictionary<string,object>(input);
                    var variantLower=new Dictionary<string,object>(lower);
                    if(funded) { variantLower["gold"]=200000; variantLower["leaderGold"]=200000; }
                    variant["clans"]=new List<Dictionary<string,object>>{variantLower,upper};
                    variant["heroes"]=compact?new List<Dictionary<string,object>>():new List<Dictionary<string,object>>{TestDict("heroStringId","unused_ambient","isAlive",true)};
                    variant["presenceGroups"]=compact?new List<Dictionary<string,object>>():new List<Dictionary<string,object>>{TestDict("nativeRelations",new[]{TestDict("heroAId","son","heroBId","daughter","value",99)})};
                    if(compact) { variant["snapshotKind"]="political_marriage_only_v1"; variant["ambientHeroCount"]=1; }
                    using var tx=c.BeginTransaction();
                    try
                    {
                    Check("compact_parity_clean_start_"+compact+"_"+funded,
                        !RelationshipsStore.SelectMarriageEvaluations4(c).Any()
                        && !RelationshipsStore.SelectMarriageLeaderRolls2(c).Any()
                        && !RelationshipsStore.SelectArrangedMarriageEffects4(c).Any());
                    var result=ProcessArrangedMarriageSystem(c,campaign,variant,7d);
                    Check("compact_parity_nontrivial_"+compact+"_"+funded,
                        ReadInt(result,"arrangedCreated",0)==1 && ReadInt(result,"leaderRolls",0)==2
                        && (funded
                            ? RelationshipsStore.SelectRelationshipDirectorActions2(c).Any()
                            : RelationshipsStore.SelectArrangedMarriageEffects4(c).Count==1));
                    // Generated receipt IDs/timestamps differ by design; compare all
                    // deterministic decisions, rolls, quotes and mechanical deltas.
                    var evaluations=RelationshipsStore.SelectMarriageEvaluations5(c);
                    foreach(var row in evaluations)
                    {
                        var detail=TryParseJsonObject(ReadString(row,"payload_json","{}"));
                        detail.Remove("evaluationId"); row["payload_json"]=detail;
                    }
                    string outcome=Json.Serialize(TestDict("result",result,"evaluations",evaluations,
                        "rolls",RelationshipsStore.SelectMarriageLeaderRolls3(c),
                        "refusals",RelationshipsStore.SelectArrangedMarriageRefusals2(c),
                        "chemistry",RelationshipsStore.SelectRelationshipPairChemistry4(c)));
                    return outcome;
                    }
                    finally
                    {
                        tx.Rollback();
                        InvalidateRelationshipPairStateCache(campaign);
                    }
                }
                Check("compact_snapshot_mechanical_parity",MarriageVariant(false,false)==MarriageVariant(true,false));
                Check("compact_snapshot_accepted_parity",MarriageVariant(true,true)==MarriageVariant(false,true));
                Check("unknown_snapshot_kind_rejected",!ReadBool(RunRelationshipDirector(TestDict("snapshotKind","unknown_v999"),false),"ok",true));
                input["snapshotKind"]="political_marriage_only_v1"; input["ambientHeroCount"]=1;
                Check("director_wait_does_not_hold_database_locks",
                    MarriageWorkWaitLeavesDatabaseAvailable(campaign,
                        () => RunRelationshipDirector(input,false)));
                var offer=RelationshipsStore.SelectMarriageEvaluations6(c);
                Check("actual_unfunded_offer_is_refused_once",offer.Count==1&&ReadString(offer.First(),"status","")=="refused");
                Check("formal_refusal_has_no_native_action",!RelationshipsStore.SelectRelationshipDirectorActions3(c).Any());
                var responsePair=RelationshipsStore.SelectRelationshipPairChemistry5(c, TestDict("p",AmbientPairKey(proposer,respondent))).First();
                bool forward=string.Compare(proposer,respondent,StringComparison.OrdinalIgnoreCase)<0;
                Check("formal_refusal_delta",ReadInt(responsePair,forward?"affinity_a_to_b":"affinity_b_to_a",0)==-10&&ReadInt(responsePair,forward?"affinity_b_to_a":"affinity_a_to_b",0)==0);
                RunRelationshipDirector(input,false);
                Check("formal_offer_replay",RelationshipsStore.SelectMarriageEvaluations6(c).Count==1);
                input["worldDay"]=14d;RunRelationshipDirector(input,false);
                Check("identical_refusal_next_week_not_sent",RelationshipsStore.SelectMarriageEvaluations6(c).Count==1);
                var son=HeroRow("paid_son","lower",false,true);var daughter=HeroRow("paid_daughter","upper",true,true);
                var paidQuote=MarriageQuote(campaign,son,daughter,lower,upper,new List<Dictionary<string,object>>(),1090);
                CreateMarriageEvaluation(c,campaign,"paid_fixture","arranged","approved",21d,son,daughter,lower,upper,80,0,0,
                    TestDict("marriageTerms",paidQuote,"leaderAApproval",80d,"leaderBApproval",80d));
                var paidAction=RelationshipsStore.SelectRelationshipDirectorActions4(c).First();
                var receipt=TestDict("campaignId",campaign,"timelineId","paid_fixture","directorActionId",ReadString(paidAction,"director_action_id",""),"status","completed","worldDay",21d,"marriageVerified",true,"paymentVerified",true);
                string paidId = ReadString(receipt, "directorActionId", "");
                int PaidReservations() => ReadInt(RelationshipsStore.CountRelationshipMarriageReservations(c,
                    TestDict("action", paidId)).Single(), "count", -1);
                var booking = TestDict("campaignId", campaign, "timelineId", "paid_fixture", "directorActionId", paidId,
                    "status", "wedding_pending", "worldDay", 21d, "scheduledStartDay", 28d, "scheduledEndDay", 29d);
                Check("npc_booking_keeps_reservations", ReadBool(RelationshipDirectorReportActionApi(booking), "ok", false)
                    && PaidReservations() == 2);
                Dictionary<string,object> completion=null;
                Check("receipt_wait_does_not_hold_database_locks",
                    MarriageWorkWaitLeavesDatabaseAvailable(campaign,
                        () => completion=RelationshipDirectorReportActionApi(receipt)));
                var completionReplay=RelationshipDirectorReportActionApi(receipt);
                Check("paid_native_receipt_and_leaders_replay",ReadBool(completion,"ok",false)&&ReadBool(completionReplay,"idempotent",false)
                    &&RelationshipsStore.SelectArrangedMarriageEffects5(c).Count==2 && PaidReservations() == 0);
                var diplomaticTerms=TestDict("marriageTerms",paidQuote);
                var diplomaticScope = WorldSimulationService.WorldHistoryOpenTimelineApi(
                    TestDict("campaignId", campaign, "timelineId", "diplomatic_fixture"));
                Check("diplomatic_wait_does_not_hold_database_locks",
                    MarriageWorkWaitLeavesDatabaseAvailable(campaign,
                        () => FinalizeDiplomaticMarriageEffects(campaign,"lock_fixture",
                            TestDict("source","world_diplomacy_director","terms",diplomaticTerms,"timelineId","diplomatic_fixture"),
                            TestDict("worldDay",21d,"timelineId","diplomatic_fixture",
                                "sharedActivityGeneration",ReadString(diplomaticScope,"sharedActivityGeneration","")))));
                RunNativeDiplomaticMarriageReportSelfTests(c, campaign, paidQuote, Check);
                RunSupplementalPlayerMarriageOfferSelfTests(c, campaign, Check);
                Check("divorce_waits_for_timeline_before_relationship_ownership", DivorceWaitsForTimelineBeforeRelationshipOwnership(c, campaign));
                Check("cold_save_sync_state_read_does_not_wait_for_file_lock", ColdSaveSyncStateReadAvoidsFileLock(campaign));
                // An older snapshot must be inspected as it is, with no stale
                // process readiness surviving its restored table shape.
                RelationshipsSchema.AlterRelationshipNativeTargets(c);
                ReignPostgreSqlStorage.CloneCampaignToSnapshot(campaign,"native_shape_legacy");
                EnsureRelationshipNativeTargetSchema(c);
                ReignPostgreSqlStorage.RestoreCampaignSnapshot(campaign,"native_shape_legacy");
                using (var restored=ReignDatabase.OpenCampaignConnection(campaign))
                {
                    Check("old_snapshot_shape_detected",
                        !PostgreSqlRelationshipTableReady(restored,"relationship_native_targets","requires_observation","idx_relationship_native_targets_status"));
                    EnsureRelationshipNativeTargetSchema(restored);
                    Check("old_snapshot_shape_repaired",
                        PostgreSqlRelationshipTableReady(restored,"relationship_native_targets","requires_observation","idx_relationship_native_targets_status"));
                }


            }
            catch(Exception ex){results.Add(TestDict("caseId","arranged_suite_exception","passed",false,"summary",DialogueService.LimitText(ex.ToString(),2000)));}
            finally
            {
                ReignPostgreSqlStorage.DropCampaign(campaign);
                PersistenceService.TryDeleteDirectory(CampaignFileService.CampaignDirectory(campaign));
            }
            return results;
        }

        private static void RunSupplementalPlayerMarriageOfferSelfTests(ReignDbConnection connection, string campaign,
            Action<string, bool> check)
        {
            var rates = new[] { (0d, .20d), (350d, .35d), (900d, .50d), (2350d, .65d), (6150d, .75d), (9000d, .75d) };
            check("player_offer_renown_anchors", rates.All(point =>
                Math.Abs(ArrangedMarriagePolicy.PlayerOfferWeeklyCeiling(point.Item1) - point.Item2) < 1e-9d));
            check("player_offer_relative_renown",
                ArrangedMarriagePolicy.PlayerOfferRenownRatio(0d, 150d) == 1d
                && ArrangedMarriagePolicy.PlayerOfferSenderWeight(1.5d) == 1d
                && Math.Abs(ArrangedMarriagePolicy.PlayerOfferSenderWeight(3d) - 1d / 3d) < 1e-9d
                && ArrangedMarriagePolicy.PlayerOfferSenderWeight(8d) == 0.1d);

            Dictionary<string, object> Hero(string id, string clan, bool female)
                => TestDict("heroStringId", id, "clanId", clan, "isAlive", true, "age", 25d,
                    "isFemale", female, "spouseId", "", "nativeCanMarry", true, "nativeMarriageClanSuitable", true);
            int week = Enumerable.Range(20, 1000).First(period =>
                StableUnit(campaign + "|player-marriage-offer-v1|" + period.ToString(CultureInfo.InvariantCulture) + "|offer") < .02d);

            Dictionary<string, object> Input(string scenario, string kingdom, string playerKingdom = "home",
                bool mainHeroCanMarry = true, bool hostile = false, bool cooling = false, bool outstanding = false,
                double senderRenown = 100d, double playerRenown = 100d, bool stale = false, int? weekOverride = null)
            {
                int period = weekOverride ?? week;
                string timeline = "bonus_" + scenario;
                double day = period * 7d;
                string sender = Enumerable.Range(1, 1000).Select(i => "bonus_sender_" + i).First(id =>
                    StableUnit(campaign + "|" + timeline + "|marriage|" + period + "|" + id) > .05d);
                var recipient = Hero(mainHeroCanMarry ? "bonus_player" : "bonus_relative", "bonus_player_clan", false);
                var clans = new List<Dictionary<string, object>>
                {
                    TestDict("clanId", "bonus_player_clan", "leaderId", "bonus_player", "isPlayerClan", true,
                        "kingdomId", playerKingdom, "renown", playerRenown, "tier", 1, "fiefCount", 0, "cultureId", "empire"),
                    TestDict("clanId", "bonus_foreign", "leaderId", sender, "kingdomId", kingdom,
                        "renown", senderRenown, "tier", 1, "fiefCount", 0, "cultureId", "empire")
                };
                var heroes = new List<Dictionary<string, object>> { recipient, Hero(sender, "bonus_foreign", false), Hero("bonus_prospect", "bonus_foreign", true) };
                return TestDict("campaignId", campaign, "timelineId", timeline, "worldDay", day, "nativeYear", 1090,
                    "playerId", "bonus_player", "playerClanId", "bonus_player_clan", "playerMarriageLetters", true,
                    "clans", clans, "nobles", heroes, "playerOfferContext", TestDict("timelineId", timeline,
                        "worldDay", stale ? day + 7d : day, "hasOutstandingOffer", outstanding,
                        "hostileClanIds", hostile ? new[] { "bonus_foreign" } : Array.Empty<string>(),
                        "coolingPairs", cooling ? new[] { TestDict("recipientId", ReadString(recipient, "heroStringId", ""), "prospectId", "bonus_prospect") }
                            : Array.Empty<Dictionary<string, object>>()));
            }
            Dictionary<string, object> Result(Dictionary<string, object> input)
                => ReadDictionary(ReadDictionary(RunRelationshipDirector(input, false), "marriage"), "playerOfferSupplement");

            foreach (string kingdom in new[] { "home", "neutral_east", "neutral_west", "" })
            {
                string label = kingdom.Length == 0 ? "independent" : kingdom;
                var input = Input(label, kingdom, playerKingdom: label == "independent" ? "" : "home");
                var outcome = Result(input);
                string timeline = ReadString(input, "timelineId", "");
                var matchingActions = RelationshipsStore.SelectUndeliveredPlayerMarriageOffers(connection).Where(row =>
                    RelationshipDirectorTimelineMatches(TryParseJsonObject(ReadString(row, "payload_json", "{}")), timeline)).ToList();
                var action = matchingActions.Count == 1
                    ? TryParseJsonObject(ReadString(matchingActions[0], "payload_json", "{}")) : null;
                check("player_offer_realm_" + label, ReadString(outcome, "status", "") == "queued"
                    && ReadString(outcome, "recipientId", "") == "bonus_player"
                    && ReadString(action, "leaderAId", "").StartsWith("bonus_sender_", StringComparison.Ordinal));
                check("player_offer_retry_" + label, ReadBool(RunRelationshipDirector(input, false), "idempotent", false)
                    && RelationshipsStore.SelectUndeliveredPlayerMarriageOffers(connection).Count(row =>
                    RelationshipDirectorTimelineMatches(TryParseJsonObject(ReadString(row, "payload_json", "{}")), timeline)) == 1);
            }

            check("player_offer_clan_member", ReadString(Result(Input("relative", "neutral_east", mainHeroCanMarry: false)), "recipientId", "") == "bonus_relative");
            check("player_offer_hostile", ReadString(Result(Input("hostile", "neutral_west", hostile: true)), "status", "") == "no_candidates");
            check("player_offer_pair_cooldown", ReadString(Result(Input("cooldown", "neutral_east", cooling: true)), "status", "") == "no_candidates");
            var firstOffer = Input("concurrent", "neutral_east", outstanding: true);
            string concurrentTimeline = ReadString(firstOffer, "timelineId", "");
            check("player_offer_legacy_outstanding_flag_does_not_block", ReadString(Result(firstOffer), "status", "") == "queued");
            string senderId = ReadString(ReadDictionaryList(firstOffer, "clans")[1], "leaderId", "");
            int laterWeek = Enumerable.Range(week + 1, 1000).First(period =>
                StableUnit(campaign + "|player-marriage-offer-v1|" + period.ToString(CultureInfo.InvariantCulture) + "|offer") < .02d
                && StableUnit(campaign + "|" + concurrentTimeline + "|marriage|" + period + "|" + senderId) > .05d);
            var laterOffer = Input("concurrent", "neutral_east", outstanding: true, weekOverride: laterWeek);
            ReadDictionaryList(laterOffer, "clans")[1]["leaderId"] = senderId;
            var laterNobles = ReadDictionaryList(laterOffer, "nobles");
            laterNobles[1]["heroStringId"] = senderId;
            laterNobles.Add(Hero("bonus_alternative", "bonus_foreign", true));
            laterOffer["nobles"] = laterNobles;
            var later = Result(laterOffer);
            check("player_offer_pending_pair_allows_same_recipient_and_sender",
                ReadString(later, "status", "") == "queued"
                && ReadString(later, "recipientId", "") == "bonus_player"
                && MarriagePairAlreadyActive(connection, concurrentTimeline, "bonus_player", "bonus_alternative")
                && RelationshipsStore.SelectUndeliveredPlayerMarriageOffers(connection).Count(row =>
                    RelationshipDirectorTimelineMatches(TryParseJsonObject(ReadString(row, "payload_json", "{}")), concurrentTimeline)) == 2);
            var activeOnly = Input("active_exact_pair", "neutral_east");
            ReadDictionary(activeOnly, "playerOfferContext")["activePairs"] = new[] {
                TestDict("recipientId", "bonus_player", "prospectId", "bonus_prospect") };
            check("player_offer_client_active_pair_is_excluded", ReadString(Result(activeOnly), "status", "") == "no_candidates");
            check("player_offer_local_windows_are_independent",
                ArrangedMarriagePolicy.PlayerOfferIsOutstanding("courier", 0d, 100d)
                && ArrangedMarriagePolicy.PlayerOfferIsOutstanding("reply_courier", 2d, 100d)
                && ArrangedMarriagePolicy.PlayerOfferIsOutstanding("open", 90d, 100d)
                && !ArrangedMarriagePolicy.PlayerOfferIsOutstanding("open", 70d, 100d)
                && !ArrangedMarriagePolicy.PlayerOfferIsOutstanding("unavailable", 90d, 100d)
                && ArrangedMarriagePolicy.PlayerOfferIsCooling("refused", 72.1d, 0d, 100d)
                && !ArrangedMarriagePolicy.PlayerOfferIsCooling("refused", 72d, 0d, 100d)
                && ArrangedMarriagePolicy.PlayerOfferIsCooling("expired", 0d, 90d, 100d)
                && !ArrangedMarriagePolicy.PlayerOfferIsCooling("unavailable", 90d, 90d, 100d));
            check("player_offer_skips_backlog", ReadString(Result(Input("stale", "neutral_east", stale: true)), "status", "") == "stale_snapshot");
            var missingContext = Input("missing_context", "neutral_east");
            missingContext.Remove("playerOfferContext");
            var skipped = Result(missingContext);
            check("player_offer_missing_context", ReadString(skipped, "status", "") == "missing_context" && !skipped.ContainsKey("roll"));
            int eliteWeek = Enumerable.Range(20, 1000).First(period =>
            {
                double roll = StableUnit(campaign + "|player-marriage-offer-v1|" + period.ToString(CultureInfo.InvariantCulture) + "|offer");
                return roll >= .02d && roll < .20d;
            });
            var elite = Result(Input("elite_only", "neutral_west", senderRenown: 6150d, playerRenown: 0d, weekOverride: eliteWeek));
            check("player_offer_elite_penalty_survives_single_sender", ReadString(elite, "status", "") == "missed"
                && Math.Abs(ReadDouble(elite, "chance", 0d) - .02d) < 1e-9d);
            var concurrentActions = RelationshipsStore.SelectRelationshipDirectorActions21(connection)
                .Where(row => ReadString(row, "action_type", "") == "player_marriage_offer"
                    && RelationshipDirectorTimelineMatches(TryParseJsonObject(ReadString(row, "payload_json", "{}")), concurrentTimeline))
                .OrderBy(row => ReadDouble(row, "world_day", 0d)).ToList();
            if (concurrentActions.Count == 2)
            {
                var older = concurrentActions[0];
                var newer = concurrentActions[1];
                string olderId = ReadString(older, "director_action_id", "");
                string newerId = ReadString(newer, "director_action_id", "");
                Dictionary<string, object> Close(string timeline, string status, string reason) =>
                    RelationshipDirectorReportActionApi(TestDict("campaignId", campaign, "timelineId", timeline,
                        "directorActionId", olderId, "status", status, "stage", "wedding_reservation",
                        "reasonCode", reason, "worldDay", laterWeek * 7d));
                string Status(string id) => ReadString(RelationshipsStore.SelectRelationshipDirectorActions6(connection,
                    TestDict("id", id)).Single(), "status", "");
                Close("wrong_timeline", "obsolete", "already_married");
                bool isolated = Status(olderId) == "pending" && Status(newerId) == "pending";
                bool opened = ReadBool(Close(concurrentTimeline, "wedding_offer_pending", ""), "ok", false);
                var obsolete = Close(concurrentTimeline, "obsolete", "already_married");
                var replay = Close(concurrentTimeline, "obsolete", "already_married");
                check("player_offer_stale_receipt_is_neutral_exact_and_idempotent", isolated && opened
                    && ReadBool(obsolete, "ok", false) && ReadBool(replay, "idempotent", false)
                    && Status(olderId) == "obsolete" && Status(newerId) == "pending"
                    && !MarriagePairAlreadyActive(connection, concurrentTimeline, "bonus_player", "bonus_prospect")
                    && MarriagePairAlreadyActive(connection, concurrentTimeline, "bonus_player", "bonus_alternative"));
            }
            else check("player_offer_stale_receipt_is_neutral_exact_and_idempotent", false);
            RunPlayerWeddingReceiptSelfTests(connection, campaign, check);
        }

        private static void RunPlayerWeddingReceiptSelfTests(ReignDbConnection connection, string campaign, Action<string, bool> check)
        {
            // Exercise the real offers just queued on separate fixture timelines.
            var offers = RelationshipsStore.SelectRelationshipDirectorActions21(connection)
                .Where(row => ReadString(row, "action_type", "") == "player_marriage_offer").ToList();
            int effects = RelationshipsStore.SelectArrangedMarriageEffects3(connection).Count;
            foreach (string scenario in new[] { "home", "neutral_east", "neutral_west", "independent", "relative" })
            {
                string timeline = "bonus_" + scenario;
                var item = offers.Single(row => RelationshipDirectorTimelineMatches(
                    TryParseJsonObject(ReadString(row, "payload_json", "{}")), timeline));
                string id = ReadString(item, "director_action_id", "");
                string evaluation = ReadString(TryParseJsonObject(ReadString(item, "payload_json", "{}")), "evaluationId", "");
                double day = ReadDouble(item, "world_day", 0);
                Dictionary<string, object> ActionRow() => RelationshipsStore.SelectRelationshipDirectorActions6(connection, TestDict("id", id)).Single();
                Dictionary<string, object> LastReceipt() => TryParseJsonObject(ReadString(ActionRow(), "result_json", "{}"));
                bool State(string action, string outcome, bool resolved)
                {
                    var row = ActionRow();
                    var eval = RelationshipsStore.SelectMarriageEvaluations8(connection, TestDict("id", evaluation)).Single();
                    return ReadString(row, "status", "") == action && ReadString(eval, "status", "") == outcome
                        && (resolved ? ReadLong(row, "resolved_ts", 0) > 0 : ReadLong(row, "resolved_ts", -1) == 0);
                }
                bool Report(string status, double offset = 0, bool verified = true, string scope = null, string reason = "")
                {
                    var receipt = TestDict("campaignId", campaign, "timelineId", scope ?? timeline, "directorActionId", id,
                        "status", status, "worldDay", day + offset, "marriageVerified", status == "completed",
                        "paymentVerified", status == "completed" && verified);
                    if (status == "wedding_pending")
                        AddPairs(receipt, "scheduledStartDay", day + offset + 7, "scheduledEndDay", day + offset + 8);
                    if (reason != "") AddPairs(receipt, "stage", "wedding_reservation", "reasonCode", reason);
                    return ReadBool(RelationshipDirectorReportActionApi(receipt), "ok", false);
                }

                if (scenario == "relative")
                {
                    // A failed evaluation update must roll back the preceding action write.
                    RelationshipsStore.UpdateMarriageEvaluations4(connection, TestDict("id", evaluation, "status", "obsolete", "ts", 1L));
                    check("player_wedding_atomic_mismatch", !Report("wedding_pending") && State("pending", "obsolete", false));
                    continue;
                }
                bool opened = Report("deferred") && State("pending", "player_offer_pending", false)
                    && Report("wedding_offer_pending") && State("wedding_offer_pending", "player_offer_pending", false);
                if (scenario == "neutral_east")
                {
                    check("player_wedding_refusal_replay", opened && Report("player_refused") && Report("wedding_offer_pending")
                        && Report("player_refused") && State("player_refused", "rejected_by_player", true));
                    continue;
                }
                if (scenario == "neutral_west")
                {
                    check("player_wedding_unavailable_reason", opened && Report("obsolete", reason: "transfer_receiver_prisoner")
                        && Report("wedding_pending") && State("obsolete", "obsolete", true)
                        && ReadString(LastReceipt(), "stage", "") == "wedding_reservation"
                        && ReadString(LastReceipt(), "reasonCode", "") == "transfer_receiver_prisoner");
                    continue;
                }
                bool booked = opened && Report("wedding_pending", 1) && State("wedding_pending", "wedding_pending", false);
                if (scenario == "independent")
                {
                    check("player_wedding_recovery_cancel", booked && Report("recovery", 2) && Report("wedding_pending", 1)
                        && State("recovery", "recovery", true) && Report("obsolete", 3) && Report("wedding_pending", 2)
                        && State("obsolete", "obsolete", true));
                    continue;
                }
                check("player_wedding_reschedule", booked && Report("wedding_pending", 2) && Report("wedding_pending", 2)
                    && Report("wedding_pending", 1) && Report("wedding_offer_pending")
                    && State("wedding_pending", "wedding_pending", false)
                    && ReadDouble(LastReceipt(), "scheduledStartDay", -1) == day + 9
                    && ReadDouble(LastReceipt(), "scheduledEndDay", -1) == day + 10);
                check("player_wedding_proof_and_timeline", !Report("completed", 9, verified: false)
                    && !Report("completed", 9, scope: "wrong_timeline") && State("wedding_pending", "wedding_pending", false));
                check("player_wedding_verified_completion", Report("completed", 9) && Report("completed", 9)
                    && Report("wedding_pending", 1) && State("completed", "executed", true)
                    && ReadString(LastReceipt(), "status", "") == "completed");
            }
            check("player_wedding_no_extra_leader_effects", RelationshipsStore.SelectArrangedMarriageEffects3(connection).Count == effects);
        }

        private static void RunNativeDiplomaticMarriageReportSelfTests(ReignDbConnection connection, string campaign,
            Dictionary<string, object> quote, Action<string, bool> check)
        {
            const string first = "paid_son", second = "paid_daughter";
            var scope = WorldSimulationService.WorldHistoryOpenTimelineApi(TestDict("campaignId", campaign, "timelineId", "diplomatic_fixture"));
            string timeline = ReadString(scope, "timelineId", "");
            string generation = ReadString(scope, "sharedActivityGeneration", "");
            string leaderA = ReadString(quote, "leaderAId", ""), leaderB = ReadString(quote, "leaderBId", "");
            var record = TestDict("source", "world_diplomacy_director", "type", "DiplomacyPackage",
                DiplomaticMarriageOriginTimelineField, timeline,
                "termsJson", Json.Serialize(TestDict("marriageTerms", quote, "marriageHero1StringId", first, "marriageHero2StringId", second)));
            Dictionary<string, object> Row(string id, string status) => TestDict("id", id, "status", status, "record", record);
            int fee = ReadInt(quote, "fee", -1);
            Dictionary<string, object> NativeReport(string id, string spouse, int? paidFee)
            {
                var effects = new List<Dictionary<string, object>>
                    { TestDict("effectType", "marriage_completed", "entityType", "hero", "id", spouse) };
                if (paidFee.HasValue)
                    effects.Add(TestDict("effectType", "diplomatic_marriage_settled", "entityType", "action", "id", id,
                        "detail", paidFee.Value.ToString(CultureInfo.InvariantCulture)));
                return TestDict("campaignId", campaign, "actionId", id, "status", "completed", "type", "DiplomacyPackage",
                    "source", "world_diplomacy_director",
                    "message", "Wedding concluded.", "actorHeroStringId", "report_actor", "targetHeroStringId", "report_target",
                    "worldDay", 22d, "timelineId", timeline, "sharedActivityGeneration", generation,
                    "result", TestDict("success", true, "completed", true, "effects", effects,
                        "changedEntities", new[] { TestDict("entityType", "hero", "changeType", "spouse_changed", "id", first),
                            TestDict("entityType", "hero", "changeType", "spouse_changed", "id", spouse) }));
            }
            Dictionary<string, object> Pair(string a, string b)
                => RelationshipsStore.SelectRelationshipPairChemistry5(connection, TestDict("p", AmbientPairKey(a, b))).FirstOrDefault();
            var before = Pair(leaderA, leaderB);
            string spousesBefore = Json.Serialize(Pair(first, second));
            var completed = Row("native_marriage_completed", "queued");
            var currentReport = NativeReport("native_marriage_completed", second, fee);
            currentReport["message"] = "Verified agreement: Marriage completed: Paid Son married Paid Daughter.";
            const string pendingId = "native_marriage_pending_effect";
            const string unprovenId = "native_marriage_pending_older_source";
            var pendingEffect = Row(pendingId, "completed");
            var reportScope = new DiplomaticMarriageReportScope(timeline, generation, null, null);
            pendingEffect["diplomaticMarriageCompletion"] =
                DiplomaticMarriageCompletion(pendingId, "completed", record, NativeReport(pendingId, second, fee), reportScope);
            var unproven = Row(unprovenId, "completed");
            var unprovenAdmission = DiplomaticMarriageCompletion(unprovenId, "completed", record, NativeReport(unprovenId, second, fee), reportScope);
            unprovenAdmission["sharedActivityGeneration"] = "unproven_older_source";
            unproven["diplomaticMarriageCompletion"] = unprovenAdmission;
            var unstamped = new Dictionary<string, object>(record);
            unstamped.Remove(DiplomaticMarriageOriginTimelineField);
            const string legacyId = "legacy_marriage_interrupted";
            const string legacyLeaderA = "legacy_marriage_leader_a", legacyLeaderB = "legacy_marriage_leader_b";
            var legacyQuote = new Dictionary<string, object>(quote) { ["leaderAId"] = legacyLeaderA, ["leaderBId"] = legacyLeaderB };
            var legacyRow = Row(legacyId, "queued");
            legacyRow["record"] = new Dictionary<string, object>(unstamped)
            {
                ["termsJson"] = Json.Serialize(TestDict("marriageTerms", legacyQuote, "marriageHero1StringId", first, "marriageHero2StringId", second))
            };
            var unstampedNative = Row("native_marriage_unstamped", "queued");
            unstampedNative["record"] = unstamped;
            ActionPipelineService.WriteActionQueueUnlocked(campaign, new List<Dictionary<string, object>> {
                completed, Row("native_marriage_historical", "completed"), Row("native_marriage_wrong_couple", "queued"),
                Row("native_marriage_unsettled", "queued"), Row("native_marriage_wrong_fee", "queued"),
                Row("native_marriage_malformed_fee", "queued"),
                Row("native_marriage_stale_timeline", "queued"), pendingEffect, unproven, legacyRow, unstampedNative
            });

            ActionPipelineService.ReportAction(NativeReport("native_marriage_historical", second, fee));
            var historicalLegacy = NativeReport("native_marriage_historical", second, null);
            ReadDictionaryList(ReadDictionary(historicalLegacy, "result"), "effects")[0]["type"] = "marriage_completed";
            ActionPipelineService.ReportAction(historicalLegacy);
            ActionPipelineService.ReportAction(NativeReport("native_marriage_unstamped", second, fee));
            check("diplomatic_historical_completion_has_no_effect",
                Json.Serialize(Pair(leaderA, leaderB)) == Json.Serialize(before));
            ActionPipelineService.ReportAction(NativeReport("native_marriage_wrong_couple", "other_spouse", fee));
            // A later same-status report cannot replace evidence on an already completed row.
            ActionPipelineService.ReportAction(NativeReport("native_marriage_wrong_couple", second, fee));
            ActionPipelineService.ReportAction(NativeReport("native_marriage_unsettled", second, null));
            ActionPipelineService.ReportAction(NativeReport("native_marriage_wrong_fee", second, fee + 1));
            var malformedFee = NativeReport("native_marriage_malformed_fee", second, fee);
            var payment = ReadDictionaryList(ReadDictionary(malformedFee, "result"), "effects")[1];
            payment["detail"] = "unverified " + ReadString(payment, "detail", "");
            ActionPipelineService.ReportAction(malformedFee);
            var staleGeneration = NativeReport("native_marriage_completed", second, fee);
            staleGeneration["sharedActivityGeneration"] = "prior_restore_generation";
            var rejectedGeneration = ActionPipelineService.ReportAction(staleGeneration);
            var staleTimeline = NativeReport("native_marriage_stale_timeline", second, fee);
            staleTimeline["timelineId"] = "prior_world_timeline";
            var rejectedTimeline = ActionPipelineService.ReportAction(staleTimeline);
            check("diplomatic_wrong_couple_and_unverified_settlement_have_no_effect",
                Json.Serialize(Pair(leaderA, leaderB)) == Json.Serialize(before));
            check("diplomatic_stale_report_cannot_retire_a_queued_marriage",
                !ReadBool(rejectedGeneration, "ok", true) && !ReadBool(rejectedTimeline, "ok", true)
                && ActionPipelineService.ReadActionQueueUnlocked(campaign)
                    .Where(row => ReadString(row, "id", "") is "native_marriage_completed" or "native_marriage_stale_timeline")
                    .All(row => ReadString(row, "status", "") == "queued"));

            ActionPipelineService.ReportAction(currentReport);
            var after = Pair(leaderA, leaderB);
            var reportedActors = Pair("report_actor", "report_target");
            int deltaAB = ReadInt(after, "affinity_a_to_b", 0) - ReadInt(before, "affinity_a_to_b", 0);
            int deltaBA = ReadInt(after, "affinity_b_to_a", 0) - ReadInt(before, "affinity_b_to_a", 0);
            ActionPipelineService.ReportAction(currentReport);
            check("diplomatic_native_completion_applies_once_to_quoted_leaders",
                deltaAB == 20 && deltaBA == 20 && Json.Serialize(Pair(leaderA, leaderB)) == Json.Serialize(after)
                && Json.Serialize(Pair(first, second)) == spousesBefore);
            check("diplomatic_typed_receipt_is_separate_from_legacy_report_prose",
                ReadInt(reportedActors, "affinity_a_to_b", 0) == 2 && ReadInt(reportedActors, "affinity_b_to_a", 0) == 2
                && Json.Serialize(Pair("report_actor", "report_target")) == Json.Serialize(reportedActors));

            var legacy = NativeReport(legacyId, second, null);
            legacy.Remove("timelineId");
            legacy.Remove("sharedActivityGeneration");
            ReadDictionaryList(ReadDictionary(legacy, "result"), "effects")[0]["type"] = "marriage_completed";
            bool interruptedLegacy = false;
            try
            {
                ActionPipelineService.ReportAction(legacy, beforeMarriageAdmissionCommit: null,
                    beforeMarriageEffectCommit: () => throw new IOException("legacy affinity interrupted"));
            }
            catch (IOException error) when (error.Message == "legacy affinity interrupted") { interruptedLegacy = true; }
            var interruptedRow = ActionPipelineService.ReadActionQueueUnlocked(campaign).Single(row => ReadString(row, "id", "") == legacyId);
            bool legacyRolledBack = Pair(legacyLeaderA, legacyLeaderB) == null;
            var legacyRetry = NativeReport(legacyId, "ignored_replay_spouse", null);
            legacyRetry["worldDay"] = 99d;
            ActionPipelineService.ReportAction(legacyRetry);
            var afterLegacy = Pair(legacyLeaderA, legacyLeaderB);
            ActionPipelineService.ReportAction(legacy);
            check("diplomatic_first_legacy_evidence_recovers_after_rollback",
                interruptedLegacy && legacyRolledBack && ReadString(interruptedRow, "status", "") == "completed"
                && ReadDouble(ReadDictionary(interruptedRow, "diplomaticMarriageCompletion"), "worldDay", -1d) == 22d
                && ReadInt(afterLegacy, "affinity_a_to_b", 0) == 20 && ReadInt(afterLegacy, "affinity_b_to_a", 0) == 20
                && Json.Serialize(Pair(legacyLeaderA, legacyLeaderB)) == Json.Serialize(afterLegacy));

            // Simulate the ordinary queue cap after an interruption before projection.
            lock (Program.FileLock)
            {
                var queue = ActionPipelineService.ReadActionQueueUnlocked(campaign);
                queue.AddRange(Enumerable.Range(0, 500).Select(i => Row("unrelated_terminal_" + i, "completed")));
                ActionPipelineService.WriteActionQueueUnlocked(campaign, queue);
            }
            ActionPipelineService.QueueAction(campaign, TestDict("serverActionId", "unrelated_new_action"));
            // Reproduce the server-owned provenance of a snapshot that contained the queued admission.
            string restoredGeneration = Guid.NewGuid().ToString("N");
            DialogueStore.UpdateMemoryPrecisionState2(connection, TestDict("generation", restoredGeneration,
                "ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            DialogueStore.UpsertMemoryRestoredSourceContext(connection, TestDict("generation", restoredGeneration,
                "timeline", timeline, "point", "diplomatic_fixture_save", "day", 25d, "sequence", 0L,
                "head", "", "source", generation, "session", "diplomatic_fixture_load"));
            var offered = ActionPipelineService.NextActions(TestDict("campaignId", campaign), null);
            Dictionary<string, object> ReadSavedAdmission(string id)
            {
                lock (Program.FileLock)
                {
                    var saved = ActionPipelineService.ReadActionQueueUnlocked(campaign)
                        .SingleOrDefault(row => ReadString(row, "id", "") == id);
                    return ReadDictionary(saved, "diplomaticMarriageCompletion");
                }
            }
            bool recoveredViaPoll = SpinWait.SpinUntil(() => ReadString(ReadSavedAdmission(pendingId), "outcome", "") == "applied"
                && ReadLong(ReadSavedAdmission(unprovenId), "retryAfterUtc", 0) > 0, TimeSpan.FromSeconds(10));
            var recovered = Pair(leaderA, leaderB);
            var retry = NativeReport(pendingId, "other_spouse", null);
            retry["timelineId"] = "different_retry_timeline";
            retry["worldDay"] = 99d;
            ActionPipelineService.ReportAction(retry);
            var savedAdmission = ReadSavedAdmission(pendingId);
            check("diplomatic_unproven_snapshot_lineage_remains_pending",
                ReadString(ReadSavedAdmission(unprovenId), "outcome", "") == ""
                && ReadLong(ReadSavedAdmission(unprovenId), "retryAfterUtc", 0) > 0);
            check("diplomatic_completion_recovers_from_persisted_admission",
                recoveredViaPoll && ReadDictionaryList(offered, "actions").Count == 1
                && ReadInt(recovered, "affinity_a_to_b", 0) - ReadInt(after, "affinity_a_to_b", 0) == 20
                && ReadInt(recovered, "affinity_b_to_a", 0) - ReadInt(after, "affinity_b_to_a", 0) == 20
                && ReadString(savedAdmission, "timelineId", "") == timeline && ReadDouble(savedAdmission, "worldDay", 0d) == 22d
                && ReadString(savedAdmission, "sharedActivityGeneration", "") == generation
                && Json.Serialize(Pair(leaderA, leaderB)) == Json.Serialize(recovered));

            foreach (bool ingest in new[] { false, true })
            {
                string activation = ingest ? "ingest" : "open";
                string id = "timeline_admission_" + activation;
                var scopeReport = NativeReport(id, second, fee);
                scopeReport["sharedActivityGeneration"] = restoredGeneration;
                WorldSimulationService.WorldHistoryOpenTimelineApi(TestDict("campaignId", campaign, "timelineId", timeline));
                ActionPipelineService.WriteActionQueueUnlocked(campaign, new List<Dictionary<string, object>> { Row(id, "queued") });
                check("diplomatic_" + activation + "_waits_for_admission_commit",
                    MarriageTimelineActivationWaits(campaign, id + "_other", ingest, beforeCommit =>
                        ActionPipelineService.ReportAction(scopeReport, beforeMarriageAdmissionCommit: beforeCommit, beforeMarriageEffectCommit: null))
                    && ReadString(ReadSavedAdmission(id), "timelineId", "") == timeline);

                WorldSimulationService.WorldHistoryOpenTimelineApi(TestDict("campaignId", campaign, "timelineId", timeline));
                var directAdmission = TestDict("timelineId", timeline, "sharedActivityGeneration", restoredGeneration, "worldDay", 22d);
                check("diplomatic_" + activation + "_waits_for_affinity_commit",
                    MarriageTimelineActivationWaits(campaign, id + "_effect_other", ingest, beforeCommit =>
                        FinalizeDiplomaticMarriageEffects(campaign, id + "_effect", record, directAdmission, beforeCommit)));
            }

            // Exercise the real timeline fork and exact selected queue file lookup.
            const string inheritedId = "native_marriage_inherited";
            var points = new List<Dictionary<string, object>>();
            Dictionary<string, object> ForkFromQueuedSnapshot(string sourceTimeline, string pointId, string head, long sequence)
            {
                var point = TestDict("savePointId", pointId, "timelineId", sourceTimeline,
                    "worldHistorySequence", sequence, "worldHistoryHeadEventId", head);
                points.Add(point);
                string snapshot = PersistenceService.SaveSyncSnapshotRoot(campaign, point);
                PersistenceService.WriteSaveSyncLedger(campaign, TestDict("campaignId", campaign, "points", points));
                CampaignFileService.WriteJsonObject(Path.Combine(snapshot, "manifest.json"),
                    TestDict("format", "bannerlord-reign-save-sync-snapshot", "campaignId", campaign, "integrityDeferred", true));
                CampaignFileService.WriteJsonObject(Path.Combine(snapshot, "campaign", "actions", "action-queue.json"),
                    new[] { Row(inheritedId, "queued") });
                WorldSimulationStore.UpdateWorldHistoryTimelines2(connection,
                    TestDict("sequence", sequence + 1, "event", "c4_later_" + pointId, "now", DateTime.UtcNow.ToString("o"), "timeline", sourceTimeline));
                DialogueStore.UpsertMemoryRestoredSourceContext(connection, TestDict("generation", restoredGeneration,
                    "timeline", sourceTimeline, "point", pointId, "day", 25d, "sequence", sequence,
                    "head", head, "source", generation, "session", "c4_load_" + pointId));
                return WorldSimulationService.WorldHistoryOpenTimelineApi(TestDict("campaignId", campaign, "timelineId", sourceTimeline,
                    "savedSequence", sequence, "savedHeadEventId", head, "currentWorldDay", 25d));
            }
            try
            {
                var child = ForkFromQueuedSnapshot(timeline, "c4_origin_snapshot", "c4_fork_head", 2L);
                var inherited = NativeReport(inheritedId, second, fee);
                inherited["timelineId"] = ReadString(child, "timelineId", "");
                inherited["sharedActivityGeneration"] = restoredGeneration;
                using var childOwnership = WorldSimulationService.EnterWorldHistoryTimelineScope(campaign);
                var proved = CaptureDiplomaticMarriageReportScope(campaign, inheritedId, inherited, native: true);
                var unrelated = new Dictionary<string, object>(record) { [DiplomaticMarriageOriginTimelineField] = "sibling" };
                var unrelatedRow = Row(inheritedId, "queued");
                unrelatedRow["record"] = unrelated;
                var changed = new Dictionary<string, object>(record) { ["reason"] = "another proposal" };
                check("diplomatic_fork_needs_exact_saved_origin_action",
                    ReadBool(child, "branched", false)
                    && DiplomaticMarriageCompletion(inheritedId, "completed", record, inherited, proved) != null
                    && DiplomaticMarriageCompletion(inheritedId, "completed", record, inherited, proved with { SavedRow = null }) == null
                    && DiplomaticMarriageCompletion(inheritedId, "completed", unrelated, inherited, proved with { SavedRow = unrelatedRow }) == null
                    && DiplomaticMarriageCompletion(inheritedId, "completed", changed, inherited, proved) == null);
                var grandchild = ForkFromQueuedSnapshot(ReadString(child, "timelineId", ""), "c4_child_snapshot", "c4_child_head", 4L);
                inherited["timelineId"] = ReadString(grandchild, "timelineId", "");
                var continued = CaptureDiplomaticMarriageReportScope(campaign, inheritedId, inherited, native: true);
                check("diplomatic_verified_grandchild_preserves_queued_origin",
                    ReadBool(grandchild, "branched", false)
                    && DiplomaticMarriageCompletion(inheritedId, "completed", record, inherited, continued) != null
                    && DiplomaticMarriageCompletion(inheritedId, "completed", unrelated, inherited, continued) == null);
            }
            finally { PersistenceService.TryDeleteDirectory(PersistenceService.SaveSyncCampaignRoot(campaign)); }
        }

        private static bool DivorceWaitsForTimelineBeforeRelationshipOwnership(ReignDbConnection connection, string campaign)
        {
            const string timeline = "c4_divorce_fixture";
            const string actor = "c4_divorce_actor", target = "c4_divorce_target";
            ReputationService.EnsureSocialReputationSchema(connection);
            string id = QueueDirectorAction(connection, "divorce", 30d, actor, target,
                TestDict("source", "mbti_relationship_lifecycle", "timelineId", timeline));
            var report = TestDict("campaignId", campaign, "directorActionId", id, "status", "completed", "timelineId", timeline);
            using var waiting = new ManualResetEventSlim();
            Task<Dictionary<string, object>> worker;
            bool relationshipAvailable = false;
            using (WorldSimulationService.EnterWorldHistoryTimelineScope(campaign))
            {
                worker = Task.Factory.StartNew(() =>
                {
                    PersistenceService.CampaignWorkLockWaitObserverForTests = _ => waiting.Set();
                    try { return RelationshipDirectorReportActionApi(report); }
                    finally { PersistenceService.CampaignWorkLockWaitObserverForTests = null; }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var relationshipLock = CampaignRelationshipWriteLock(campaign);
                if (waiting.Wait(TimeSpan.FromSeconds(5)) && Monitor.TryEnter(relationshipLock))
                {
                    Monitor.Exit(relationshipLock);
                    relationshipAvailable = true;
                }
            }
            if (!worker.Wait(TimeSpan.FromSeconds(20))) return false;
            return relationshipAvailable && ReadBool(worker.Result, "ok", false)
                && ReadBool(RelationshipDirectorReportActionApi(report), "idempotent", false)
                && WorldSimulationStore.SelectWorldHistoryEvents4(connection, TestDict("id", "divorce_" + id, "timeline", timeline)).Count == 1;
        }

        private static bool MarriageTimelineActivationWaits(string campaign, string nextTimeline, bool ingest, Action<Action> complete)
        {
            using var waiting = new ManualResetEventSlim();
            Task worker = null;
            bool blocked = false;
            complete(() =>
            {
                worker = Task.Factory.StartNew(() =>
                {
                    PersistenceService.CampaignWorkLockWaitObserverForTests = _ => waiting.Set();
                    try
                    {
                        var request = TestDict("campaignId", campaign, "timelineId", nextTimeline);
                        if (ingest) WorldSimulationService.WorldHistoryIngestBatchApi(request);
                        else WorldSimulationService.WorldHistoryOpenTimelineApi(request);
                    }
                    finally { PersistenceService.CampaignWorkLockWaitObserverForTests = null; }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                blocked = waiting.Wait(TimeSpan.FromSeconds(5)) && !worker.IsCompleted;
            });
            if (worker == null || !worker.Wait(TimeSpan.FromSeconds(20))) return false;
            using var c = ReignDatabase.OpenCampaignConnection(campaign);
            return blocked && WorldSimulationService.ActiveWorldHistoryTimeline(c) == nextTimeline;
        }

        private static bool ColdSaveSyncStateReadAvoidsFileLock(string campaign)
        {
            string coldCampaign = campaign + "_cold_state";
            Task dirty;
            bool completedUnderFileLock;
            lock (Program.FileLock)
            {
                dirty = Task.Factory.StartNew(() => PersistenceService.MarkSaveSyncActiveStateDirty(coldCampaign),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                completedUnderFileLock = dirty.Wait(TimeSpan.FromSeconds(3));
            }
            return dirty.Wait(TimeSpan.FromSeconds(15)) && completedUnderFileLock;
        }

        private static bool RelationshipReadinessLeavesWritersUnblocked(string campaign,
            string table, string column, Action<ReignDbConnection> ensure)
        {
            Task task;
            bool completedWhileWriting;
            using var started=new ManualResetEventSlim();
            using (var writer=ReignDatabase.OpenCampaignConnection(campaign))
            using (var transaction=writer.BeginTransaction())
            {
                // Fixed test-owned identifiers; even a zero-row UPDATE holds
                // RowExclusive, conflicting with CREATE INDEX's Share lock.
                RelationshipsStore.UpdateDynamic(writer, table, column, column);
                task=Task.Run(() =>
                {
                    using var reader=ReignDatabase.OpenCampaignConnection(campaign);
                    started.Set();
                    ensure(reader);
                });
                completedWhileWriting=started.Wait(TimeSpan.FromSeconds(5))
                    && task.Wait(TimeSpan.FromSeconds(2));
            }
            if (!task.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Schema readiness did not finish after the isolated writer released its table lock.");
            task.GetAwaiter().GetResult();
            return completedWhileWriting;
        }

        private static bool MarriageWorkWaitLeavesDatabaseAvailable(string campaign, Action work,
            Action<Dictionary<string,object>> observe = null)
        {
            using var reachedWait=new ManualResetEventSlim();
            Task task;
            bool waiting=false, databaseAvailable=false;
            bool advisoryAvailable=false;
            string lockFailure="";
            var probeTimer=System.Diagnostics.Stopwatch.StartNew();
            var lockHolders=new List<Dictionary<string,object>>();
            // Model a worker owning the campaign monitor while an HTTP marriage
            // request arrives. Waiting requests must not retain table locks that
            // would prevent that worker from completing schema readiness.
            using (PersistenceService.EnterCampaignWorkLock(CampaignRelationshipWriteLock(campaign)))
            {
                // A dedicated test worker makes the handshake independent of
                // unrelated verification work occupying the shared thread pool.
                task=Task.Factory.StartNew(() =>
                {
                    PersistenceService.CampaignWorkLockWaitObserverForTests=gate =>
                    {
                        if (ReferenceEquals(gate,CampaignRelationshipWriteLock(campaign))) reachedWait.Set();
                    };
                    try { work(); }
                    finally { PersistenceService.CampaignWorkLockWaitObserverForTests=null; }
                },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
                try
                {
                    waiting=reachedWait.Wait(TimeSpan.FromSeconds(5));
                    using var probe=ReignDatabase.OpenCampaignConnection(campaign);
                    using var transaction=probe.BeginTransaction();
                    using var command=probe.CreateCommand();
                    command.Transaction=transaction;
                    command.CommandTimeout=2;
                    command.CommandText=RelationshipsStore.SelectSql;
                    advisoryAvailable=(bool)command.ExecuteScalar();
                    command.CommandText="LOCK TABLE arranged_marriage_periods, marriage_leader_rolls, arranged_marriage_effects, relationship_pair_chemistry, relationship_pair_provenance, relationship_native_targets IN ACCESS EXCLUSIVE MODE NOWAIT;";
                    command.ExecuteNonQuery();
                    databaseAvailable=advisoryAvailable;
                }
                catch (Npgsql.PostgresException ex) when (ex.SqlState=="55P03")
                {
                    databaseAvailable=false;
                    lockFailure=ex.SqlState;
                }
                if (!databaseAvailable)
                {
                    // Fixture-only metadata, without query text or private values.
                    using var diagnostic=ReignDatabase.OpenCampaignConnection(campaign);
                    lockHolders=RelationshipsStore.SelectPgLocks(diagnostic);
                }
            }
            if(!task.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Marriage request did not finish after campaign ownership was released.");
            task.GetAwaiter().GetResult();
            observe?.Invoke(TestDict("waiting",waiting,"databaseAvailable",databaseAvailable,"advisoryAvailable",advisoryAvailable,
                "lockSqlState",lockFailure,"probeElapsedMs",probeTimer.ElapsedMilliseconds,"lockHolders",lockHolders));
            return waiting && databaseAvailable;
        }
    }
}
