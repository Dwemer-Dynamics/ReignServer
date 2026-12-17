using System.Collections.Generic;

namespace ReignServer
{
    internal static partial class SettingsService
    {
        private static bool ValidNarrator(object value)
            => value is string name && (name == "female" || name == "male" || name == "off");

        private static string ValidateSpeechOptions(Dictionary<string, object> incoming)
        {
            if (incoming.TryGetValue("npcSpeechEnabled", out var voices) && !(voices is bool))
                return "Local NPC voices must be on or off.";
            if (incoming.TryGetValue("actionNarrator", out var narrator) && !ValidNarrator(narrator))
                return "Choose Female, Male or Off for the action narrator.";
            if (incoming.TryGetValue("streamNanoDialogue", out var stream) && !(stream is bool))
                return "NanoGPT streaming must be on or off.";
            return "";
        }

        // Only these scalar preferences travel to the game. No paths, voice files or credentials.
        private static Dictionary<string, object> SpeechOptionsForClient(Dictionary<string, object> settings)
        {
            bool Enabled(string name) => settings.TryGetValue(name, out var value) && value is bool on && on;
            return new Dictionary<string, object> {
                ["npcSpeechEnabled"] = Enabled("npcSpeechEnabled"),
                ["actionNarrator"] = !settings.TryGetValue("actionNarrator", out var narrator) ? "female"
                    : ValidNarrator(narrator) ? narrator : "off",
                ["streamNanoDialogue"] = Enabled("streamNanoDialogue")
            };
        }

        private static string SpeechOptionsHtml() => @"
      <section id='speechOptions' class='xpOptions' aria-labelledby='speechHeading'>
        <style>
          #speechOptions{margin-bottom:16px}
          #speechOptions h3{margin:0 0 10px}
          #speechOptions .xpRow{margin:12px 0 6px}
          #speechOptions p{margin:4px 0 12px;line-height:1.5}
          #speechOptions select{max-width:225px}
          #speechOptions select:disabled{opacity:.6}
          #speechOptions .speechStream{border-top:1px solid var(--line);padding-top:14px;margin-top:16px}
          #speechOptions .speechCommit{display:flex;align-items:center;gap:12px;flex-wrap:wrap;margin-top:18px}
          #speechOptionsStatus:not(.xpError){color:var(--goldBright)}
        </style>
        <h3 id='speechHeading'>Text to speech (TTS)</h3>
        <label class='xpRow'><input id='npcSpeechEnabled' type='checkbox' disabled aria-describedby='speechHelp'> Local NPC voices</label>
        <p class='xpHelp' id='speechHelp'>Read new public replies aloud in direct and party chat. Requires the English voice pack on the game PC.</p>
        <label class='xpRow' for='actionNarrator'>Action narrator
          <select id='actionNarrator' disabled aria-describedby='narratorHelp'>
            <option value='female'>Female</option><option value='male'>Male</option><option value='off'>Off</option>
          </select>
        </label>
        <p class='xpHelp' id='narratorHelp'>The narrator reads visible NPC actions. Choose Off to hear only dialogue.</p>
        <div class='speechStream'>
          <label class='xpRow'><input type='checkbox' id='streamNanoDialogue' disabled aria-describedby='streamNanoHelp'> Stream NanoGPT dialogue</label>
          <p class='xpHelp' id='streamNanoHelp'>Show eligible direct NanoGPT replies as they arrive, even with voices off. Voice playback starts after the final reply. Retry interrupted replies manually.</p>
        </div>
        <div class='speechCommit'>
          <button type='button' id='saveSpeechOptions' disabled onclick='saveSpeechOptions()'>Save speech options</button>
          <span id='speechOptionsStatus' role='status' aria-live='polite'></span>
        </div>
      </section>";

        private static string SpeechOptionsScript() => @"
    const speechKeys=['npcSpeechEnabled','actionNarrator','streamNanoDialogue'];
    ids.push(...speechKeys);
    boolIds.add('npcSpeechEnabled');
    boolIds.add('streamNanoDialogue');
    let speechLoaded=false, speechSaving=false;
    function renderSpeechOptions(){
      const locked=!speechLoaded || speechSaving;
      const voices=document.getElementById('npcSpeechEnabled');
      voices.disabled=locked;
      document.getElementById('actionNarrator').disabled=locked || !voices.checked;
      document.getElementById('streamNanoDialogue').disabled=locked;
      document.getElementById('saveSpeechOptions').disabled=locked;
    }
    function loadSpeechOptions(settings){
      document.getElementById('npcSpeechEnabled').checked=settings.npcSpeechEnabled===true;
      document.getElementById('actionNarrator').value=['male','off','female'].includes(settings.actionNarrator)
        ? settings.actionNarrator : 'female';
      document.getElementById('streamNanoDialogue').checked=settings.streamNanoDialogue===true;
      document.getElementById('speechOptionsStatus').textContent='';
      speechLoaded=true;
      renderSpeechOptions();
    }
    document.getElementById('speechOptions').addEventListener('change',()=>{
      const status=document.getElementById('speechOptionsStatus');
      status.className='';status.textContent='Unsaved changes';
      renderSpeechOptions();
    });
    async function saveSpeechOptions(){
      if(!speechLoaded || speechSaving)return;
      const status=document.getElementById('speechOptionsStatus');
      const patch={npcSpeechEnabled:document.getElementById('npcSpeechEnabled').checked,
        actionNarrator:document.getElementById('actionNarrator').value,
        streamNanoDialogue:document.getElementById('streamNanoDialogue').checked,
        expectedSettingsRevision:warEconomyRevision};
      speechSaving=true;renderSpeechOptions();status.className='';status.textContent='Saving…';
      try{
        const r=await fetch('/api/settings',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(patch)});
        const saved=await r.json();
        if(!r.ok || saved.ok!==true || !speechKeys.every(k=>saved[k]===patch[k]))
          throw new Error(saved.error||'Could not confirm the speech settings. Refresh and try again.');
        if(typeof saved.settingsRevision==='string' && warEconomyRevision===patch.expectedSettingsRevision)
          warEconomyRevision=saved.settingsRevision;
        status.textContent='Saved. The game checks for changes about every five seconds.';
      }catch(error){status.className='xpError';status.textContent=error.message;}
      finally{speechSaving=false;renderSpeechOptions();}
    }
";
    }
}
