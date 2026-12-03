using System;
using System.Collections.Generic;
using System.Linq;
using Reign.Core.Contracts.Relationships;

namespace ReignBetaServer
{
    internal static partial class RelationshipsService
    {
        private static Dictionary<string,object> ReadLocalMarketSnapshot(ReignDbConnection connection, string campaign,
            string timeline, List<Dictionary<string,object>> requested)
        {
            if (requested == null || requested.Count == 0 || !WitnessOpinionsActive(connection,campaign,timeline))
                return TestDict("active", false, "rows", Array.Empty<object>());
            var requests = new List<(string Place, string Trader, string Owner, string[] Notables, int Token)>();
            var pairs = new Dictionary<(string Observer,string Trader),Dictionary<string,object>>();
            foreach (var row in requested.Take(16))
            {
                string place = ReadString(row,"place",""), trader = ReadString(row,"trader",""), owner = ReadString(row,"owner","");
                var notables = ReadStringList(row,"notables").Where(id => !string.IsNullOrWhiteSpace(id) && id != trader)
                    .Distinct(StringComparer.Ordinal).ToArray();
                int token = ReadInt(row,"token",0);
                if (place.Length == 0 || place.Length > 192 || trader.Length == 0 || trader.Length > 192 || owner.Length > 192
                    || token <= 0 || notables.Length > 128 || notables.Any(id => id.Length > 192)) continue;
                if (owner == trader) owner = "";
                requests.Add((place,trader,owner,notables,token));
                foreach (string observer in notables.Concat(new[] { owner }).Where(id => id.Length != 0))
                    pairs[(observer,trader)] = TestDict("observer",observer,"trader",trader,"pair",AmbientPairKey(observer,trader));
            }
            var scores = pairs.Count == 0 ? new Dictionary<(string,string),Dictionary<string,object>>()
                : RelationshipsStore.ReadLocalMarketOpinions(connection,pairs.Values.ToList()).ToDictionary(
                    r => (ReadString(r,"observer",""),ReadString(r,"trader","")));
            var rows = new List<Dictionary<string,object>>();
            foreach (var request in requests)
            {
                int Opinion(string id) => scores.TryGetValue((id,request.Trader),out var score) ? ReadInt(score,"opinion",0) : 0;
                var notables = request.Notables.ToDictionary(id => id, Opinion, StringComparer.Ordinal);
                double market = ReignMarketOpinion.TownOpinion(notables.Values, request.Owner.Length == 0 ? (int?)null : Opinion(request.Owner));
                rows.Add(TestDict("token",request.Token,"place",request.Place,"trader",request.Trader,"notables",notables,"opinion",market));
            }
            return TestDict("active",true,"rows",rows);
        }
    }
}
