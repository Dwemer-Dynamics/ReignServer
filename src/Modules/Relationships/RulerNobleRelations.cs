using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class RelationshipsService
    {
        private static void RememberRulerWeek(ReignDbConnection c, string timeline, int day, Dictionary<string, object> snapshot)
        {
            if (!ReadBool(snapshot, "complete", false)) return;
            int days = ReadInt(snapshot, "daysPerWeek", 0);
            if (days <= 0 || day < 0 || RelationshipsStore.ReadRulerWeek(c, timeline, day) != null) return;
            var pairs = ReadDictionaryList(snapshot, "pairs");
            if (pairs.Count > 8192 || pairs.Any(p => new[] { "ruler", "noble", "kingdom" }.Any(k => ReadString(p,k,"").Length == 0)
                || ReadString(p,"ruler","").Equals(ReadString(p,"noble",""),StringComparison.OrdinalIgnoreCase))
                || pairs.Select(p => ReadString(p,"noble","")).Distinct(StringComparer.OrdinalIgnoreCase).Count() != pairs.Count) return;
            var args = new Dictionary<string, object> { ["timeline"] = timeline, ["day"] = day, ["days"] = days,
                ["week"] = day / days, ["pairs"] = Json.Serialize(pairs) };
            args["seq"] = ReputationStore.NextWitnessSequence(c, args);
            RelationshipsStore.SaveRulerWeek(c, args);
        }

        private static List<Dictionary<string, object>> RulerWeekPairs(Dictionary<string, object> week) =>
            week == null ? new() : Json.Deserialize<List<Dictionary<string, object>>>(ReadString(week, "pairs_json", "[]")) ?? new();

        private static int WeeklyRulerChance(int mbti, double politicalScore) =>
            Clamp(mbti + RoundAwayFromZero(.20 * Math.Clamp(politicalScore, -100, 100)), 1, 99);

        private static bool RulerCadenceReplacesDaily(Dictionary<string,object> week, int day,
            Dictionary<string,object> a, Dictionary<string,object> b)
        {
            if (week == null || day / Math.Max(1,ReadInt(week,"days_per_week",1)) != ReadInt(week,"week_key",-1)) return false;
            string realm = ReadString(a,"kingdomId","");
            return realm.Length > 0 && realm.Equals(ReadString(b,"kingdomId",""), StringComparison.Ordinal)
                && ReadBool(a,"isLord",false) && ReadBool(b,"isLord",false)
                && !ReadBool(a,"isPlayer",false) && !ReadBool(b,"isPlayer",false)
                && ReadBool(a,"isRuler",false) != ReadBool(b,"isRuler",false);
        }

        private static int ProcessWeeklyRulerRelations(ReignDbConnection c, string campaign, string timeline,
            Dictionary<string, object> week, List<Dictionary<string, object>> nobles, int day)
        {
            if (week == null || nobles.Count == 0 || ReadInt(week, "source_day", -1) != day) return 0;
            int weekKey = ReadInt(week, "week_key", -1), days = ReadInt(week, "days_per_week", 0);
            var args = new Dictionary<string, object> { ["timeline"] = timeline, ["week"] = weekKey,
                ["days"] = days, ["day"] = day, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            if (RelationshipsStore.WeekHasRulerRolls(c, args)) return 0;
            var keys = nobles.Select(p => AmbientPairKey(ReadString(p,"ruler",""),ReadString(p,"noble",""))).ToList();
            var rows = RelationshipsStore.ReadPromptAudiencePairs(c, keys).ToDictionary(p => ReadString(p,"pair_key",""), StringComparer.OrdinalIgnoreCase);
            foreach (var noble in nobles)
            {
                string rulerId = ReadString(noble,"ruler",""), nobleId = ReadString(noble,"noble",""), key = AmbientPairKey(rulerId,nobleId);
                if (rows.ContainsKey(key)) continue;
                // Pair initialization uses the same permanent MBTI and provenance owner as other gameplay consequences.
                // A correspondence opportunity is independent of actual meetings and courtship eligibility.
                ApplyAuthoritativeRelationshipDelta(c, campaign, rulerId, nobleId, 0, day, "ruler_correspondence", timeline, ensurePair: true);
                rows[key] = RelationshipsStore.ReadPromptAudiencePairs(c, new[] { key }).Single();
            }
            var changes = new List<Dictionary<string, object>>();
            var rolls = new List<Dictionary<string, object>>();
            foreach (var noble in nobles)
            {
                string ruler = ReadString(noble,"ruler",""), lord = ReadString(noble,"noble",""), key = AmbientPairKey(ruler,lord);
                var row = rows[key];
                string a = ReadString(row,"hero_a_id",""), b = ReadString(row,"hero_b_id","");
                int priorAB = ReadInt(row,"affinity_a_to_b",0), priorBA = ReadInt(row,"affinity_b_to_a",0);
                int sides = UsesLoverRelationshipMagnitude(row) ? LoverRelationshipMagnitudeSides : OrdinaryRelationshipMagnitudeSides;
                int bonus = RomancePositiveChanceBonusForAffinity(row, priorAB, priorBA);
                int Roll(string observer, string target, bool forward, int prior)
                {
                    bool fromRuler = observer == ruler;
                    string basis = ReadString(noble, fromRuler ? "rulerBasis" : "nobleBasis", "missing");
                    if (basis is not ("party" or "beliefs")) basis = "missing";
                    double score = basis == "missing" ? 0 : ReadDouble(noble, fromRuler ? "rulerScore" : "nobleScore", 0);
                    if (!double.IsFinite(score)) { basis = "missing"; score = 0; }
                    string ownType = ReadString(row,forward ? "mbti_a" : "mbti_b",""), otherType = ReadString(row,forward ? "mbti_b" : "mbti_a","");
                    int mbti = Clamp(AdjustedMbtiCompatibility(MbtiCompatibility(ownType, otherType)) + bonus, 1, 99);
                    int chance = WeeklyRulerChance(mbti,score);
                    string seed = string.Join("|", "weekly_ruler.v1", campaign, timeline, days, weekKey, observer, target);
                    int draw = StableDie(seed + "|direction",100), magnitude = StableDie(seed + "|magnitude",sides);
                    int requested = draw <= chance ? magnitude : -magnitude;
                    int after = Clamp(prior + requested,-100,100);
                    rolls.Add(new() { ["ruler"] = ruler, ["noble"] = lord, ["observer"] = observer, ["target"] = target, ["mbti"] = mbti,
                        ["basis"] = basis, ["score"] = score, ["chance"] = chance, ["roll"] = draw, ["sides"] = sides,
                        ["requested"] = requested, ["prior"] = prior, ["applied"] = after - prior });
                    return after;
                }
                int ab = Roll(a,b,true,priorAB), ba = Roll(b,a,false,priorBA);
                changes.Add(new() { ["pair"] = key, ["ab"] = ab, ["ba"] = ba, ["revision"] = ReadLong(row,"state_revision",1),
                    ["eab"] = Clamp(ab + ReadInt(row,"social_modifier_a_to_b",0),-100,100), ["eba"] = Clamp(ba + ReadInt(row,"social_modifier_b_to_a",0),-100,100),
                    ["tagab"] = DirectionalRelationshipTag(campaign,key,"a_to_b",ab,ba), ["tagba"] = DirectionalRelationshipTag(campaign,key,"b_to_a",ba,ab) });
            }
            args["seq"] = ReputationStore.NextWitnessSequence(c, args);
            args["changes"] = Json.Serialize(changes); args["rolls"] = Json.Serialize(rolls);
            var changed = RelationshipsStore.ApplyRulerPairChanges(c,args);
            if (changed.Count != changes.Count) throw new InvalidOperationException("A ruler relationship changed while accepting the weekly rolls.");
            RelationshipsStore.InsertRulerRolls(c,args);
            RefreshEffectivePairProjectionsBulk(c,campaign,timeline,changed,day,"weekly_ruler_correspondence");
            return rolls.Count;
        }
    }
}
