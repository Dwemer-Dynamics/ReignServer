using System;
using System.Collections.Generic;
using System.Linq;

namespace ReignBetaServer
{
    internal static partial class RelationshipsService
    {
        internal const string NativePlayerRelationEvent="native_player_relation_change";

        internal sealed record NativeRelationAward(string Id,double Day,string Observer,string Player,int Before,int After,int Requested);

        internal static NativeRelationAward ReadNativeRelationAward(Dictionary<string,object> item)
        {
            if (ReadFirstString(item,"eventType","event_type","type")!=NativePlayerRelationEvent ||
                ReadString(item,"source","")!="reign_system" || ReadString(item,"phase","")!="completed" || !ReadBool(item,"isComplete",false)) return null;
            var row=ReadDictionary(item,"payload");
            if (ReadString(row,"schema","")!="reign-native-player-relation-v1") return null;
            string player=ReadString(row,"player",""), observer=ReadString(row,"observer",""), id=ReadFirstString(item,"eventId","event_id","id");
            double day=ReadDouble(item,"worldDay",-1);
            int before=ReadInt(row,"before",101), after=ReadInt(row,"after",101), change=ReadInt(row,"effectiveChange",0);
            if (player.Length==0 || observer.Length==0 || observer.Equals(player,StringComparison.OrdinalIgnoreCase) || id.Length==0 ||
                !double.IsFinite(day) || day<0 || before is < -100 or > 100 || after is < -100 or > 100 || change==0 ||
                after!=Math.Clamp((long)before+change,-100,100)) return null;
            var people=ReadDictionaryList(item,"entities");
            if (ReadString(row,"playerHeroId","")!=player || people.Count!=2 ||
                !people.Any(hero=>ReadString(hero,"entityId","")==player && ReadBool(hero,"isPlayer",false)) ||
                !people.Any(hero=>ReadString(hero,"entityId","")==observer && !ReadBool(hero,"isPlayer",true))) return null;
            return new(id,day,observer,player,before,after,change);
        }

        internal static int ApplyNativeRelationAwards(ReignDbConnection c,string campaign,string timeline,IReadOnlyList<NativeRelationAward> awards)
        {
            var players=LoadNativeRelationPlayerHeroIds(c);
            return awards.Count(award=>players.Contains(award.Player) && ApplyNativeRelationAward(c,campaign,timeline,award));
        }

        private static bool ApplyNativeRelationAward(ReignDbConnection c,string campaign,string timeline,NativeRelationAward award)
        {
            if (RelationshipsStore.NativePlayerAwardRecorded(c,timeline,award.Id)) return false;
            var p=new Dictionary<string,object> { ["timeline"]=timeline,["event"]=award.Id,["time"]=award.Day,
                ["observer"]=award.Observer,["player"]=award.Player,["before"]=award.Before,["after"]=award.After,
                ["requested"]=award.Requested,["pair"]=AmbientPairKey(award.Observer,award.Player),["ts"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            p["seq"]=ReputationStore.NextWitnessSequence(c,p);
            if (RelationshipsStore.NativePlayerAwardRecorded(c,timeline,award.Id)) return false;
            var pair=RelationshipsStore.SelectRelationshipPairChemistry8(c,p).FirstOrDefault();
            int prior=pair==null ? award.Before : ReadInt(pair,ReadString(pair,"hero_a_id","")==award.Observer ? "affinity_a_to_b" : "affinity_b_to_a",0);
            int actual=award.After-award.Before;
            int allowed=award.Requested>0 ? ApplyPlayerRelationshipGainBudget(c,"native:"+timeline+":"+award.Id,"native_action",timeline,
                award.Observer,award.Player,award.Day,prior,award.Requested,actual).Applied : Math.Max(actual,-100-prior);
            ApplyAuthoritativeRelationshipDeltaCore(c,campaign,award.Observer,award.Player,allowed,award.Day,"native_action",timeline,award.Before);
            p["applied"]=allowed;
            RelationshipsStore.RecordNativePlayerAward(c,p);
            RelationshipsStore.RecheckNativeAwardProjection(c,p);
            return true;
        }
    }
}
