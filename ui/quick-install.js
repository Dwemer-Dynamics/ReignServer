    // Quick Install: one-click provider presets that use the player's DwemerDistro Global API Keys. Key status comes from
    // /api/global-keys (masked metadata only); a preset saves through /api/settings like Save Changes.
    const quickInstallChatSlots = ['dialogueModel', 'characterConstructionModel', 'diplomacyModel', 'eventsModel', 'memoryModel',
      'relationshipModel', 'correspondenceModel', 'strategyModel'];
    const quickInstallFastSlots = ['fastModel', 'actionPlannerModel', 'actionRouterModel'];
    const quickInstallPresets = [
      { id:'openrouter', name:'OpenRouter', provider:'openrouter', keySlots:['openRouterApiKey'], recommended:true,
        main:'z-ai/glm-5.2', mainName:'GLM 5.2', fast:'deepseek/deepseek-v4-flash', fastName:'DeepSeek V4 Flash',
        images:{ portraitGenerationMethod:'image', portraitProvider:'OpenRouter', portraitOpenRouterImageModel:'google/gemini-3-pro-image-preview',
          sceneryProvider:'OpenRouter', sceneryOpenRouterImageModel:'google/gemini-3-pro-image-preview' },
        imageText:'Gemini 3 Pro Image, image based', keyUrl:'https://openrouter.ai/keys' },
      { id:'nanogpt', name:'NanoGPT', provider:'nanogpt', keySlots:['nanoGptApiKey', 'portraitNanoGptApiKey'],
        main:'z-ai/glm-5.2', mainName:'GLM 5.2', fast:'deepseek/deepseek-v4.1-flash', fastName:'DeepSeek V4.1 Flash',
        images:{ portraitGenerationMethod:'text', portraitVisionProvider:'NanoGPT', portraitVisionNanoGptModel:'deepseek/deepseek-v4.1-flash',
          portraitProvider:'NanoGPT', portraitNanoGptImageModel:'gpt-image-1', sceneryProvider:'NanoGPT', sceneryNanoGptImageModel:'gpt-image-1' },
        imageText:'GPT Image 1, text based', keyUrl:'https://nano-gpt.com/api' },
      { id:'ollama', name:'Ollama Cloud', provider:'ollama_cloud', keySlots:['ollamaCloudApiKey'],
        main:'glm-5.2', mainName:'GLM 5.2', fast:'deepseek-v4.1-flash', fastName:'DeepSeek V4.1 Flash',
        images:null, imageText:'No image models; portrait settings stay as they are', keyUrl:'https://ollama.com/settings/keys' },
      { id:'ploofy', name:'Ploofy', provider:'ploofy', keySlots:['ploofyApiKey'],
        main:'swift', mainName:'Swift', fast:'swift', fastName:'Swift',
        images:null, imageText:'Text only. Portraits and scenery stay as configured.', keyUrl:'https://ploofy.ai/portal?join=1' }
    ];
    const quickInstallState = { keys:null, settings:null, checked:false, message:'', selected:'' };

    function quickInstallEscape(value) {
      return String(value ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
    }

    function quickInstallSlot(id) {
      return (quickInstallState.keys?.slots || []).find(slot => slot.slot === id) || { slot:id, source:'none', keys:[] };
    }

    // A slot is ready when its requests already have a key (bound or automatic); several matching global
    // keys need one explicit choice, which Apply makes.
    function quickInstallKeyChoice(preset) {
      const slot = quickInstallSlot(preset.keySlots[0]);
      const keys = (slot.keys || []).filter(k => k.configured);
      return { slot, keys, ready: slot.source && slot.source !== 'none', choose: (!slot.source || slot.source === 'none') && keys.length > 0 };
    }

    // True when the selected chat provider can send requests without further setup. A custom endpoint or Codex is the
    // player's explicit choice and never reopens Quick Install.
    function quickInstallProviderUsable(settings, keys) {
      const provider = settings?.llmProvider || '';
      const preset = quickInstallPresets.find(p => p.provider === provider);
      if (!preset) return true;
      const slot = (keys?.slots || []).find(s => s.slot === preset.keySlots[0]);
      return !!slot && !!slot.source && slot.source !== 'none';
    }

    async function loadQuickInstall() {
      const box = document.getElementById('quickInstallPresets');
      if (!box) return;
      try {
        const [settings, keys] = await Promise.all([fetch('/api/settings', {cache:'no-store'}).then(r => r.json()),
          fetch('/api/global-keys', {cache:'no-store'}).then(r => r.json())]);
        quickInstallState.settings = settings;
        quickInstallState.keys = keys;
      } catch (e) {
        quickInstallState.keys = { outcome:'unavailable', slots:[] };
      }
      renderQuickInstall();
    }

    function renderQuickInstall() {
      const keys = quickInstallState.keys || {}, settings = quickInstallState.settings || {};
      const keyStatus = document.getElementById('quickInstallKeys');
      const available = keys.available === true;
      const rows = quickInstallPresets.map(preset => {
        const choice = quickInstallKeyChoice(preset);
        const text = choice.ready ? 'Key ready' : choice.choose ? `${choice.keys.length} keys found` : 'No key';
        return `<span class='pill quickInstallKey ${choice.ready || choice.choose ? 'ok' : 'missing'}'>${quickInstallEscape(preset.name)}: ${text}</span>`;
      }).join('');
      const anyKey = quickInstallPresets.some(p => { const c = quickInstallKeyChoice(p); return c.ready || c.choose; });
      let note = '';
      if (!available && keys.outcome === 'not_enrolled') note = 'Reign is not connected to DwemerDistro Global API Keys yet. Update DwemerDistro, then reload this page.';
      else if (!available) note = 'Global API Keys is unavailable. Start DwemerDistro, then reload this page.';
      else if (!anyKey) note = 'No provider key found. Add one in DwemerDistro, then reload this page.';
      keyStatus.innerHTML = `<div class='actions'>${rows}</div>`
        + (note ? `<p class='quickInstallNote'>${quickInstallEscape(note)} Add keys in the DwemerDistro launcher <strong>API Keys</strong> tab or the <a href='http://127.0.0.1:8081/Dwemer-Dashboard/index.php' target='_blank' rel='noopener'>Dwemer Dashboard</a>.</p>` : '');
      const current = settings.llmProvider || '';
      const usableIds = quickInstallPresets.filter(p => { const c = quickInstallKeyChoice(p); return c.ready || c.choose; }).map(p => p.id);
      // Keep the player's pick; otherwise preselect the recommended preset, then any preset that has a key.
      if (!usableIds.includes(quickInstallState.selected))
        quickInstallState.selected = usableIds.find(id => quickInstallPresets.find(p => p.id === id).recommended) || usableIds[0] || '';
      document.getElementById('quickInstallPresets').innerHTML = quickInstallPresets.map(preset => {
        const choice = quickInstallKeyChoice(preset);
        const usable = choice.ready || choice.choose;
        const picker = choice.choose && choice.keys.length > 1
          ? `<label>Key <select id='quickInstallKey_${preset.id}'>${choice.keys.map(k => `<option value='${quickInstallEscape(k.keyId)}'>${quickInstallEscape((k.label + ' ' + (k.preview || '')).trim())}</option>`).join('')}</select></label>` : '';
        return `<article class='card quickInstallPreset${preset.recommended ? ' recommended' : ''}'>
          <div class='quickInstallPresetHead'><h3>${quickInstallEscape(preset.name)}</h3>${preset.recommended ? `<span class='pill'>Recommended</span>` : ''}${current === preset.provider ? `<span class='pill'>Current provider</span>` : ''}</div>
          <dl>
            <dt>Conversations, diplomacy, events, memory, characters, letters</dt><dd>${quickInstallEscape(preset.mainName)} <code>${quickInstallEscape(preset.main)}</code></dd>
            <dt>Fast tasks, action planner and router</dt><dd>${quickInstallEscape(preset.fastName)} <code>${quickInstallEscape(preset.fast)}</code></dd>
            <dt>Portraits and scenery</dt><dd>${quickInstallEscape(preset.imageText)}</dd>
          </dl>
          ${picker}
          <div class='actions'>
            <label class='quickInstallChoice'><input type='radio' name='quickInstallPreset' id='quickInstallPick_${preset.id}' value='${preset.id}' ${quickInstallState.selected === preset.id ? 'checked' : ''} ${usable ? '' : 'disabled'} onchange="quickInstallState.selected='${preset.id}';document.getElementById('quickInstallSave').disabled=false"> Use ${quickInstallEscape(preset.name)}</label>
            ${usable ? '' : `<a class='hint' href='${preset.keyUrl}' target='_blank' rel='noopener'>Get a key</a>`}
          </div>
        </article>`;
      }).join('');
      document.getElementById('quickInstallStatus').textContent = quickInstallState.message;
      document.getElementById('quickInstallSave').disabled = !quickInstallState.selected;
    }

    // Saves the selected preset (and key choice), marks Quick Install completed, then returns to General.
    async function saveQuickInstall() {
      const preset = quickInstallPresets.find(p => p.id === quickInstallState.selected);
      const status = document.getElementById('quickInstallStatus');
      if (!preset) return;
      const choice = quickInstallKeyChoice(preset);
      status.textContent = `Saving ${preset.name}...`;
      const patch = { llmProvider:preset.provider, quickInstallCompleted:true };
      quickInstallChatSlots.forEach(key => patch[key] = preset.main);
      quickInstallFastSlots.forEach(key => patch[key] = preset.fast);
      Object.assign(patch, preset.images || {});
      try {
        await controlCenterJson('/api/settings', { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(patch) });
        // Several matching global keys: bind the chosen one to every slot this preset uses (Reign never picks between keys).
        if (choice.choose) {
          const keyId = document.getElementById('quickInstallKey_' + preset.id)?.value || choice.keys[0].keyId;
          for (const slotId of preset.keySlots) {
            const slot = quickInstallSlot(slotId);
            if (slot.source && slot.source !== 'none') continue;
            if (!(slot.keys || []).some(k => k.keyId === keyId)) continue;
            const r = await fetch('/api/global-keys/save', { method:'POST', headers:{'Content-Type':'application/json','X-Reign-Keys':'1'},
              body:JSON.stringify({ slot:slotId, mode:'bind', keyId, expectedKeyId:slot.binding?.keyId || '' }) });
            const j = await r.json().catch(() => ({ ok:false }));
            if (!j.ok) throw new Error(`Settings saved, but the key could not be selected (${(typeof globalKeyMessages !== 'undefined' && globalKeyMessages[j.outcome]) || j.outcome || 'failed'}). Choose it in LLM Backend.`);
          }
        }
      } catch (e) {
        quickInstallState.message = 'Quick Install failed: ' + e.message;
        await loadQuickInstall();
        return;
      }
      quickInstallState.message = '';
      // Refresh the other pages' fields so a later Save Changes keeps the preset.
      try { await loadSettings(); } catch (e) { }
      selectControlCenterTab('general');
      document.getElementById('quickInstallTestResult').textContent = `${preset.name} is set up. Test the connection, or start playing.`;
    }

    async function testQuickInstallConnection() {
      const output = document.getElementById('quickInstallTestResult');
      output.textContent = 'Sending one short test request...';
      try {
        const j = await (await fetch('/api/diagnostics/test-llm', { method:'POST', headers:{'Content-Type':'application/json'}, body:'{}' })).json();
        output.textContent = j.ok ? `Connected: ${j.model} answered in ${j.totalMs} ms.` : `Test failed: ${j.error || 'no answer'}`;
      } catch (e) { output.textContent = 'Test failed: ' + e.message; }
    }

    // Called once after the first settings load: opens Quick Install on a fresh install (never completed and the selected
    // provider has no usable key). Once saved, the Control Center opens on General.
    async function quickInstallFirstRunCheck(settings) {
      if (quickInstallState.checked) return;
      quickInstallState.checked = true;
      if (settings?.quickInstallCompleted === true) return;
      let keys;
      try { keys = await (await fetch('/api/global-keys', {cache:'no-store'})).json(); } catch (e) { keys = { slots:[] }; }
      if (!quickInstallProviderUsable(settings, keys)) selectControlCenterTab('quickinstall');
    }
