using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;

namespace ReignServer
{
    internal static partial class SettingsService
    {
        internal static List<Dictionary<string, object>> RunReignXpOptionsSelfTests()
        {
            var results = new List<Dictionary<string, object>>();
            results.AddRange(RunCorrespondenceOptionsAssertions());
            void Check(string id, bool passed, string summary) => results.Add(TestDict(
                "caseId", "xp_options_" + id, "suite", "interaction_architecture", "passed", passed, "summary", summary));

            var legacySightings = TestDict("reignXpMultiplier", 2d, "privateFixture", "retain");
            var publicSightings = ReignXpOptionsForClient(legacySightings);
            Check("local_sightings_legacy_default",
                Equals(DefaultSettings()[LocalSightingDistanceKey], 15)
                && Equals(SettingsForUi(legacySightings)[LocalSightingDistanceKey], 15)
                && Equals(publicSightings[LocalSightingDistanceKey], 15)
                && !publicSightings.ContainsKey("privateFixture"),
                "Both projections use 15 for older settings and the gameplay projection excludes private fields.");

            string sightingFile = Path.Combine(Path.GetTempPath(), "reign-sightings-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                CampaignFileService.WriteJsonObject(sightingFile, legacySightings);
                foreach (int units in new[] { 5, 15, 50 })
                {
                    var result = SaveSettingsCore(TestDict(LocalSightingDistanceKey, units), out _, out _, sightingFile);
                    var stored = ReadSettingsFileForTests(sightingFile);
                    Check("local_sightings_roundtrip_" + units,
                        ReadBool(result, "ok", false) && Equals(result[LocalSightingDistanceKey], units)
                        && Equals(stored[LocalSightingDistanceKey], units)
                        && Equals(ReignXpOptionsForClient(stored)[LocalSightingDistanceKey], units)
                        && ReadString(stored, "privateFixture", "") == "retain",
                        "A partial settings save persists an integer and projects it to Control Center and client.");
                }

                var unrelated = SaveSettingsCore(TestDict("reignXpMultiplier", 3d), out _, out _, sightingFile);
                Check("local_sightings_omitted", ReadBool(unrelated, "ok", false)
                    && LocalSightingDistance(ReadSettingsFileForTests(sightingFile)) == 50,
                    "An unrelated settings save preserves the selected distance.");

                string before = File.ReadAllText(sightingFile);
                object[] invalid = { null, false, "15", 4, 51, 15.5m, long.MaxValue,
                    double.NaN, double.PositiveInfinity, new object[] { 15 }, TestDict("value", 15) };
                bool rejected = invalid.All(value =>
                {
                    var bad = TestDict(LocalSightingDistanceKey, value, "reignXpMultiplier", 4d);
                    return !ReadBool(SaveSettingsCore(bad, out _, out _, sightingFile), "ok", true)
                        && Equals(ReignXpOptionsForClient(bad)[LocalSightingDistanceKey], 15);
                });
                var alias = SaveSettingsCore(TestDict("LocalSightingDistance", 5), out _, out _, sightingFile);
                Check("local_sightings_invalid", rejected && !ReadBool(alias, "ok", true)
                    && File.ReadAllText(sightingFile) == before,
                    "Invalid values and key aliases are refused before writing. Invalid stored values project 15.");
            }
            finally { if (File.Exists(sightingFile)) File.Delete(sightingFile); }

            var speechDefaults = SpeechOptionsForClient(TestDict("private", "ignored"));
            Check("speech_legacy", speechDefaults.Count == 3 && (string)speechDefaults["actionNarrator"] == "female"
                && !(bool)speechDefaults["npcSpeechEnabled"] && !(bool)speechDefaults["streamNanoDialogue"]
                && Json.Serialize(speechDefaults) == Json.Serialize(SpeechOptionsForClient(DefaultSettings())),
                "New and older installations require explicit opt-in to both voices and streaming.");
            var badSpeech = TestDict("actionNarrator", true, "npcSpeechEnabled", "true", "streamNanoDialogue", 1);
            var safeSpeech = SpeechOptionsForClient(badSpeech);
            Check("speech_invalid", badSpeech.All(x => ValidateSpeechOptions(TestDict(x.Key, x.Value)).Length > 0)
                && ValidateSpeechOptions(TestDict("actionNarrator", "unknown")).Length > 0
                && ValidateSpeechOptions(TestDict("actionNarrator", null)).Length > 0
                && (string)safeSpeech["actionNarrator"] == "off" && !(bool)safeSpeech["npcSpeechEnabled"]
                && !(bool)safeSpeech["streamNanoDialogue"], "Reject malformed patches and fail closed on malformed stored data.");
            string speechFile = Path.Combine(Path.GetTempPath(), "reign-speech-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                CampaignFileService.WriteJsonObject(speechFile, TestDict("reignXpMultiplier", 2d));
                foreach (string name in new[] { "female", "male", "off" })
                {
                    var patch = TestDict("npcSpeechEnabled", true, "actionNarrator", name, "streamNanoDialogue", true);
                    var result = SaveSettingsCore(patch, out _, out _, speechFile);
                    var stored = ReadSettingsFileForTests(speechFile);
                    var block = (Dictionary<string, object>)ReignXpOptionsForClient(stored)["speech"];
                    Check("speech_roundtrip_" + name, ReadBool(result, "ok", false)
                        && patch.All(x => Equals(result[x.Key], x.Value) && Equals(block[x.Key], x.Value))
                        && block.Count == 3 && Convert.ToDouble(stored["reignXpMultiplier"]) == 2,
                        "The Control Center and gameplay options agree after a partial save.");
                }
                var mute = SaveSettingsCore(TestDict("npcSpeechEnabled", false), out _, out _, speechFile);
                var beforeReject = File.ReadAllText(speechFile);
                var rejected = SaveSettingsCore(TestDict("actionNarrator", "any", "npcSpeechEnabled", true), out _, out _, speechFile);
                Check("speech_mute_and_reject", ReadBool(mute, "ok", false) && !(bool)mute["npcSpeechEnabled"]
                    && (bool)mute["streamNanoDialogue"] && (string)mute["actionNarrator"] == "off"
                    && !ReadBool(rejected, "ok", true) && File.ReadAllText(speechFile) == beforeReject,
                    "Turning off voices preserves other controls and an invalid patch cannot partially apply.");
            }
            finally { if (File.Exists(speechFile)) File.Delete(speechFile); }

            var legacy = ReignXpOptionsForClient(TestDict("reignXpMultiplier", 2d));
            Check("legacy_defaults", ReignXpCategoryOptionKeys.All(key => Convert.ToDouble(legacy[key]) == 1)
                && Convert.ToDouble(legacy["reignXpMultiplier"]) == 2 && ReadBool(legacy, "reignXpEnabled", false),
                "Missing categories default to one while retaining the existing universal multiplier and toggle.");
            Check("new_defaults", ReignXpCategoryOptionKeys.All(key => Convert.ToDouble(DefaultSettings()[key]) == 1),
                "New server settings initialize every category to one.");

            foreach (string key in ReignXpCategoryOptionKeys)
            {
                Check(key + "_valid", new[] { 0d, .25d, 1d, 5d }.All(value => ValidateReignXpOptions(TestDict(key, value)) == ""),
                    "Partial updates accept zero, quarter steps, default and maximum category values.");
                object[] invalid = { null, true, false, "1", -.25d, .3d, 5.25d, double.NaN, double.PositiveInfinity, TestDict() };
                Check(key + "_invalid", invalid.All(value => ValidateReignXpOptions(TestDict(key, value)).Length > 0),
                    "Malformed, nonnumeric, nonfinite and out-of-range category values are rejected before persistence.");
                Check(key + "_projection_fallback", new object[] { null, true, "bad", -.25d, .3d, 6d, double.NaN }.All(value =>
                    Convert.ToDouble(ReignXpOptionsForClient(TestDict(key, value))[key]) == 1),
                    "Invalid stored category values return the safe default in the gameplay-options projection.");
            }

            var settings = DefaultSettings();
            settings["xp_test_unrelated"] = "retain";
            double[] values = { 0, .25, 2, 5 };
            for (int i = 0; i < ReignXpCategoryOptionKeys.Length; i++)
                LlmProviderService.MergeProviderSettings(settings, TestDict(ReignXpCategoryOptionKeys[i], values[i]));
            LlmProviderService.MergeProviderSettings(settings, TestDict("reignXpMultiplier", .25, "reignXpEnabled", false));
            var roundTrip = TryParseJsonObject(Json.Serialize(settings));
            var projected = ReignXpOptionsForClient(roundTrip);
            Check("partial_merge_roundtrip", ReignXpCategoryOptionKeys.Select((key, i) =>
                    Convert.ToDouble(projected[key], CultureInfo.InvariantCulture) == values[i]).All(value => value)
                && Convert.ToDouble(projected["reignXpMultiplier"]) == .25
                && !ReadBool(projected, "reignXpEnabled", true)
                && ReadString(roundTrip, "xp_test_unrelated", "") == "retain"
                && !projected.ContainsKey("xp_test_unrelated"),
                "Independent partial merges and production JSON serialization retain all categories and unrelated settings without exposing them.");
            Check("universal_bounds_unchanged", ValidateReignXpOptions(TestDict("reignXpMultiplier", 0d)).Length > 0
                && ValidateReignXpOptions(TestDict("reignXpMultiplier", .25d)) == ""
                && ValidateReignXpOptions(TestDict("reignXpMultiplier", 5d)) == "",
                "The universal multiplier retains its existing quarter-to-five bounds.");
            results.AddRange(RunWarEconomyOptionsSelfTests());
            return results;
        }
    }
}
