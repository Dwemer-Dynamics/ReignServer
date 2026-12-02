using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class ReputationService
    {
        internal sealed record HouseDecisionTarget(string Observer,string House,string Subject);
        internal sealed class HouseDecisionContext
        {
            private sealed record Account(long Number, string First, string Second, int Adjustment);
            private readonly Dictionary<(string Observer,string House),List<Account>> accounts = new();
            private readonly Dictionary<(string Observer,string Subject),int> attitudes = new();
            internal bool Active { get; }

            internal HouseDecisionContext(ReignDbConnection c, string campaign, string timeline, double day,
                IEnumerable<string> deciders, bool loadAttitudes, IEnumerable<string> possibleSubjects=null,
                IEnumerable<HouseDecisionTarget> targets=null)
            {
                Active = RelationshipsService.WitnessOpinionsActive(c,campaign,timeline);
                if (!Active) return;
                string[] ids = deciders.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
                if (ids.Length == 0) return;
                string requested = Json.Serialize(ids);
                var selected = targets?.Distinct().ToArray();
                string houses = selected==null ? null : Json.Serialize(selected.Select(t=>new Dictionary<string,object>{
                    ["observer"]=t.Observer,["house"]=t.House }).ToArray());
                foreach (var row in ReputationStore.HouseDecisionAccounts(c,timeline,day,requested,houses))
                {
                    var key = (ReadString(row,"observer_id",""),ReadString(row,"house",""));
                    int severity = ReadInt(row,"base_delta",0) <= -36 ? -12 : -6;
                    int adjustment = WitnessedChange(severity,ReadDouble(row,"evidence_weight",0),ReadDouble(row,"stake",0),1);
                    if (adjustment == 0) continue;
                    if (!accounts.TryGetValue(key,out var list)) accounts[key] = list = new();
                    list.Add(new(Convert.ToInt64(row["incident_no"]),ReadString(row,"first_subject",""),
                        ReadString(row,"second_subject",""),adjustment));
                }
                if (!loadAttitudes) return;
                var direct = selected==null ? ReputationStore.HouseDecisionAttitudes(c,day,requested,
                    Json.Serialize((possibleSubjects ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray()))
                    : ReputationStore.SpecificDecisionAttitudes(c,day,Json.Serialize(selected.Select(t=>new Dictionary<string,object>{
                        ["observer"]=t.Observer,["subject"]=t.Subject,["pair"]=RelationshipsService.AmbientPairKey(t.Observer,t.Subject) }).ToArray()));
                foreach (var row in direct)
                    attitudes[(ReadString(row,"observer",""),ReadString(row,"target",""))] = ReadInt(row,"attitude",0);
            }

            internal int? Attitude(string observer,string subject) =>
                attitudes.TryGetValue((observer,subject),out int value) ? value : null;

            // A source that already contributes to this decision through the personally
            // judged noble's outlook cannot also be charged against their house.
            internal int Adjustment(string observer,string house,string personallyJudged)
            {
                if (!accounts.TryGetValue((observer,house),out var list)) return 0;
                return list.Where(a => a.First != personallyJudged && a.Second != personallyJudged)
                    .GroupBy(a => a.Number).Sum(source => source.Min(a => a.Adjustment));
            }
        }

        internal static Dictionary<string,object> ReadSponsorshipAccounts(ReignDbConnection c, string campaign,
            string timeline,double day,List<Dictionary<string,object>> requests)
        {
            var rows = new List<Dictionary<string,object>>();
            if (WorldSimulationService.ActiveWorldHistoryTimeline(c)!=timeline)
                return new() { ["status"]="unavailable" };
            var queries = requests.Take(8).Select(q => new {
                Token=ReadString(q,"token",""), Petitioner=ReadString(q,"petitioner",""), House=ReadString(q,"house",""),
                Seats=ReadStringList(q,"seats").Where(id=>!string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Take(32).ToList()
            }).Where(q=>q.Token.Length>0 && q.Token.Length<=64 && q.Petitioner.Length>0 && q.Seats.Count>0).ToList();
            var targets = queries.SelectMany(q=>q.Seats.Select(seat=>new HouseDecisionTarget(seat,q.House,q.Petitioner))).ToArray();
            var context = new HouseDecisionContext(c,campaign,timeline,day,targets.Select(t=>t.Observer),true,targets:targets);
            foreach (var q in queries)
                foreach (string seat in q.Seats)
                    rows.Add(new() { ["token"]=q.Token, ["seat"]=seat, ["houseAdjustment"]=context.Adjustment(seat,q.House,q.Petitioner),
                        ["attitude"]=context.Attitude(seat,q.Petitioner) });
            return new() { ["active"]=context.Active, ["status"]="ready", ["rows"]=rows };
        }
    }
}
