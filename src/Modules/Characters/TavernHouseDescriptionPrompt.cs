using System;
using System.Collections.Generic;
using ReignBeta.Shared.Characters;

namespace ReignBetaServer
{
    internal static partial class CharactersService
    {
        private static Dictionary<string, object> ConfirmedTavernHouseRole(Dictionary<string, object> profile)
        {
            var house = ReadDictionary(profile, "tavernHouse");
            string heroId = ReadString(house, "heroStringId", "");
            return !string.IsNullOrWhiteSpace(heroId)
                && string.Equals(heroId, CampaignFileService.CharacterIdFrom(profile), StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(ReadString(house, "identityId", ""))
                && !string.IsNullOrWhiteSpace(ReadString(house, "townId", ""))
                && house.ContainsKey("active") ? house : null;
        }

        internal static string TavernHouseOccupation(Dictionary<string, object> profile)
        {
            var house = ConfirmedTavernHouseRole(profile);
            return house == null ? "" : TavernHouseDescriptions.Role(
                ReadBool(house, "active", false), ReadBool(house, "madam", false));
        }

        internal static string PromptOccupation(Dictionary<string, object> profile)
            => FirstNonEmpty(TavernHouseOccupation(profile), ReadString(profile, "occupation", ""), CharacterArchetype(profile));

        internal static string TavernHouseRoleInstruction(Dictionary<string, object> profile)
        {
            string role = TavernHouseOccupation(profile);
            if (role.Length == 0) return "";
            if (role == TavernHouseDescriptions.FormerWorker)
                return "This character formerly worked at the brothel. Treat that as history and use the supplied current "
                    + "role and circumstances. Do not say they still work at the house or speak for its staff.";
            return "The confirmed current occupation is " + role
                + ". Use it above any contradictory present-day job in a generated voice, biography, or earlier conversation. "
                + "Keep genuine former work and memories distinct from the current job. When appropriate to the conversation, "
                + "say 'I work at the brothel' for a worker or 'I run the brothel' for the madam. Courtesan is suitable when "
                + "it fits their voice. 'I work at the house' is suitable when discretion matters. Do not volunteer the role "
                + "in every exchange, assume other characters know it, or describe the house as an inn or tavern.";
        }

        internal static Dictionary<string, object> TavernHouseVoiceForPrompt(
            Dictionary<string, object> profile, Dictionary<string, object> voice)
        {
            voice ??= new Dictionary<string, object>();
            string role = TavernHouseOccupation(profile);
            if (role.Length == 0 || !TavernHouseDescriptions.HasConflictingCurrentJob(ReadString(voice, "socialMask", ""), role))
                return voice;
            var projected = new Dictionary<string, object>(voice, StringComparer.OrdinalIgnoreCase);
            projected.Remove("socialMask");
            return projected;
        }

        private static string CurrentTavernHouseBiography(Dictionary<string, object> profile)
        {
            var house = ConfirmedTavernHouseRole(profile);
            if (house == null) return "";
            string bio = ReadString(house, "biography", "");
            if (string.IsNullOrWhiteSpace(bio)) return "";
            return TavernHouseDescriptions.Biography(bio, ReadString(profile, "name", ""), TavernHouseOccupation(profile));
        }

        private static Dictionary<string, object> CurrentTavernHousePromptProfile(Dictionary<string, object> profile)
        {
            string role = TavernHouseOccupation(profile);
            if (role.Length == 0) return profile;
            var projected = new Dictionary<string, object>(profile, StringComparer.OrdinalIgnoreCase) { ["occupation"] = role };
            string bio = CurrentTavernHouseBiography(profile);
            if (bio.Length > 0)
            {
                projected["nativeEncyclopediaText"] = bio;
                projected["encyclopediaText"] = bio;
            }
            return projected;
        }

        internal static bool CanUseTavernHouseInvitation(Dictionary<string, object> speaker, string speakerId, string townId)
        {
            var house = ConfirmedTavernHouseRole(speaker);
            return house != null && string.Equals(speakerId, ReadString(house, "heroStringId", ""), StringComparison.OrdinalIgnoreCase)
                && ReadBool(house, "active", false) && !ReadBool(house, "madam", false)
                && ReadDouble(speaker, "age", 0d) >= TavernHouseRules.MinimumInvitationAge
                && ReadBool(speaker, "isAlive", true) && !ReadBool(speaker, "isPrisoner", false)
                && !string.IsNullOrWhiteSpace(townId)
                && string.Equals(townId, ReadString(house, "townId", ""), StringComparison.OrdinalIgnoreCase);
        }
    }
}
