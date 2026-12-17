using System;
using System.Collections.Generic;

namespace ReignServer
{
    internal static partial class SettingsService
    {
        private const string LocalSightingDistanceKey = "localSightingDistance";
        private const int DefaultLocalSightingDistance = 15;

        private static bool TryReadLocalSightingDistance(object raw, out int distance)
        {
            // The JSON reader boxes whole values as int/long and decimal notation as decimal.
            decimal number = raw switch
            {
                int whole => whole,
                long wide => wide,
                decimal fraction => fraction,
                _ => 0m
            };
            if (number >= 5 && number <= 50 && number == decimal.Truncate(number))
            {
                distance = (int)number;
                return true;
            }

            distance = DefaultLocalSightingDistance;
            return false;
        }

        internal static int LocalSightingDistance(Dictionary<string, object> settings)
            => settings != null && settings.TryGetValue(LocalSightingDistanceKey, out var raw)
                && TryReadLocalSightingDistance(raw, out int distance) ? distance : DefaultLocalSightingDistance;

        private static string ValidateLocalSightingOptions(Dictionary<string, object> incoming)
        {
            if (incoming == null) return "";
            foreach (var pair in incoming)
            {
                if (!string.Equals(pair.Key, LocalSightingDistanceKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (pair.Key != LocalSightingDistanceKey || !TryReadLocalSightingDistance(pair.Value, out _))
                    return "Local sighting distance must be a whole number from 5 to 50 map units.";
            }
            return "";
        }

        private static string LocalSightingOptionsHtml() => @"
      <div class='xpOptions' style='margin-top:24px'>
        <h3>Local sightings</h3>
        <div class='xpRow'>
          <label for='localSightingDistance'>Local sighting distance</label>
          <input id='localSightingDistance' type='range' min='5' max='50' step='1' value='15' disabled
                 aria-describedby='localSightingDistanceHelp' aria-valuetext='15 map units' oninput='renderLocalSightingDistance()'>
          <output id='localSightingDistanceValue' for='localSightingDistance'>15 map units</output>
        </div>
        <p id='localSightingDistanceHelp' class='xpHelp'>When you ask about someone in conversation, both you and the witness must be within this travel distance of that person. At a party speed of 5, the default 15 map units is about 3 campaign hours of travel. Use Save Changes to apply.</p>
      </div>";

        private static string LocalSightingOptionsScript() => @"
    function renderLocalSightingDistance() {
      const slider = document.getElementById('localSightingDistance');
      const label = slider.value + ' map units';
      document.getElementById('localSightingDistanceValue').textContent = label;
      slider.setAttribute('aria-valuetext', label);
    }

    function loadLocalSightingOptions(settings) {
      const slider = document.getElementById('localSightingDistance');
      const distance = settings.localSightingDistance;
      slider.value = Number.isInteger(distance) && distance >= 5 && distance <= 50 ? distance : 15;
      slider.dataset.savedDistance = slider.value;
      slider.disabled = false;
      renderLocalSightingDistance();
    }
";
    }
}
