// Uses the exact Verification Lab Control Center fixture. No real server/provider traffic.
import fs from 'node:fs/promises';
import path from 'node:path';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
const { chromium } = require(process.env.REIGN_PLAYWRIGHT_MODULE || 'playwright');
const [htmlPath, output] = process.argv.slice(2);
const html = await fs.readFile(htmlPath, 'utf8');
const reasoningCatalog = process.env.REIGN_CODEX_MODEL_CATALOG
  ? JSON.parse(await fs.readFile(process.env.REIGN_CODEX_MODEL_CATALOG,'utf8')).models
  : [{model:'fixture-all',supportedReasoningEfforts:['none','minimal','low','medium','high','xhigh','max','ultra']},
     {model:'fixture-limited',supportedReasoningEfforts:[{reasoningEffort:'low'},{reasoningEffort:'high'}]},
     {model:'fixture-unknown'}];
await fs.mkdir(output, { recursive: true });
const keys = ['dialogueModel','characterConstructionModel','diplomacyModel','eventsModel','fastModel','memoryModel',
  'relationshipModel','correspondenceModel','strategyModel','actionPlannerModel','actionRouterModel'];
const providers = ['nanogpt','openrouter','ollama_cloud','ploofy','openai_compatible','codex_subscription'];
let settings = { llmProvider:'nanogpt', apiUrl:'https://fixture.invalid/chat',
  llmModelProfiles: Object.fromEntries(providers.map(p => [p,Object.fromEntries(keys.map(k => [k,p + '/' + k]))])),
  reasoningMode:'selective', reasoningEffort:'medium',
  codexOptions: {schema:'reign-codex-options-v1',version:1,reasoningMode:'selective',reasoningEffort:'medium',fastMode:false,
    structuredOutputs:false,compactMetadata:false,stablePromptMapping:false,parallelContextPreparation:false,reuseThreads:false,asyncThreadCleanup:false},
  codex: {runtimeVersion:'fixture-runtime',catalogFreshness:'fresh',discoveryErrors:[],models:[{id:'gpt-5.5',displayName:'GPT-5.5',supportedReasoningEfforts:['minimal','low','medium','high','xhigh']}],modelVerification:'unverified'} };
Object.assign(settings, settings.llmModelProfiles.nanogpt);
let globalKeys = null, globalSaves = [], globalUnbinds = [], settingsGets = 0;
const dialogs = [];
let saved, codexCheckCalls = 0, lastCodexCheck, modelRefreshCalls = 0, failModelRefresh = false;
const results = [], errors = [];
const browser = await chromium.launch({channel:process.env.REIGN_BROWSER_CHANNEL || 'msedge',headless:true});
try {
  const page = await browser.newPage();
  page.on('pageerror', e => errors.push(e.message));
  page.on('dialog', dialog => { dialogs.push(dialog.message()); dialog.accept(); });
  await page.addInitScript(() => { window.setInterval = () => 0; });
  await page.route('**/*', async route => {
    const url = new URL(route.request().url());
    if (url.pathname === '/preview') return route.fulfill({contentType:'text/html',body:html});
    let body = {ok:true,campaigns:[],models:[]};
    if (url.pathname === '/api/settings') {
      if (route.request().method() === 'POST') {
        saved = route.request().postDataJSON();
        settings = {...settings,...saved};
      }
      else settingsGets++;
      body = {...settings,ok:true};
    }
    if (url.pathname === '/api/global-keys') body = globalKeys || {ok:true,enrolled:false,available:false,outcome:'not_enrolled',slots:[]};
    if (url.pathname === '/api/global-keys/save' || url.pathname === '/api/global-keys/unbind') {
      const unbind = url.pathname.endsWith('/unbind'), req = route.request().postDataJSON();
      (unbind ? globalUnbinds : globalSaves).push({body:req,header:route.request().headers()['x-reign-keys']});
      body = unbind ? {ok:true,outcome:'unbound'} : {ok:true,outcome:'bound',keyId:req.keyId};
      // Mirror GlobalKeyBridge: a choice binds the slot; unbinding returns it to automatic selection.
      const row = globalKeys?.slots?.find(s => s.slot === req.slot);
      if (row) Object.assign(row, unbind ? {binding:null,bound:false,source:row.autoCandidates === 1 ? 'global_auto' : 'none'}
        : {binding:{keyId:req.keyId,provider:row.provider,origin:row.origin,originMatches:true},bound:true,source:'global_bound'});
    }
    if (url.pathname === '/api/codex/status') body = {...settings.codex,ok:true,models:settings.codex.models || []};
    if (url.pathname === '/api/codex/models/refresh') {
      modelRefreshCalls++;
      body = failModelRefresh ? {ok:false,error:'fixture discovery unavailable'} : {ok:true,models:[
        {model:'gpt-6.1-sol',displayName:'GPT-6.1 Sol'}, {slug:'gpt-5.6-terra',displayName:'GPT-5.6 Terra'}]};
      if (body.ok) settings.codex.models = body.models;
    }
    if (url.pathname === '/api/codex/models/verify' && route.request().method() === 'POST') {
      codexCheckCalls++;
      lastCodexCheck = route.request().postDataJSON();
      body = {ok:true,model:lastCodexCheck.model,status:'unverified',verificationStatus:'unverified',providerCalls:1,bounded:true,fixture:true};
    }
    await route.fulfill({contentType:'application/json',body:JSON.stringify(body)});
  });
  await page.goto('http://reign-preview.invalid/preview');
  await page.waitForFunction(() => document.getElementById('dialogueModel').value === 'nanogpt/dialogueModel');
  assert.deepEqual(await page.locator('#llmProvider option').evaluateAll(xs => xs.map(x => x.value)),providers);
  assert.equal(await page.locator('#codexPerformanceControls').count(),1,'Codex performance controls must be present in the Control Center fixture');
  assert.equal(await page.locator('#codexModelAvailability').count(),1,'Codex model verification must sit beside catalog discovery in the fixture');
  for (const width of [1672,1024,600]) {
    await page.setViewportSize({width,height:941});
    await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
    for (const provider of providers) {
      await page.selectOption('#llmProvider',provider);
      const state = await page.evaluate(({keys,provider}) => ({
        models:keys.map(k => document.getElementById(k).value),
        custom:document.getElementById('openAiCompatibleSettings').checkVisibility(),
        codex:document.getElementById('codexSubscriptionSettings').checkVisibility(),
        performance:(() => { const el=document.getElementById('codexPerformanceControls'); return !!el && !el.hidden && el.style.display !== 'none'; })(),
        fastMode:document.getElementById('codexFastMode')?.value,
        experiments:['structuredOutputs','compactMetadata','stablePromptMapping','parallelContextPreparation','reuseThreads','asyncThreadCleanup']
          .map(key => document.getElementById('codex' + key.charAt(0).toUpperCase() + key.slice(1))?.checked),
        fastAfterEffort:document.getElementById('reasoningEffort').compareDocumentPosition(document.getElementById('codexFastMode')),
        keyRows:['nanoGptApiKey','openRouterApiKey','ollamaCloudApiKey','ploofyApiKey'].map(k => !!document.getElementById(k) && !document.querySelector('#' + k + ' input')),
        overflow:document.documentElement.scrollWidth > innerWidth+1,
        hint:document.getElementById('chatProviderHint').textContent
      }),{keys,provider});
      assert.deepEqual(state.models,keys.map(k => provider + '/' + k));
      assert.equal(state.custom,provider === 'openai_compatible');
      assert.equal(state.codex,provider === 'codex_subscription');
      assert.equal(await page.locator('#ollamaCloudLinks').isVisible(),provider === 'ollama_cloud');
      assert.equal(await page.locator('#temperature').isDisabled(),provider === 'ploofy');
      assert.equal(await page.locator('#ploofyLinks').isVisible(),provider === 'ploofy');
      if (provider === 'ploofy') {
        assert.match(state.hint,/https:\/\/ploofy\.ai:443/);
        assert.equal(await page.getAttribute('#ploofyLinks a:first-child','href'),'https://ploofy.ai/portal?join=1');
        assert.equal(await page.textContent('#modelProviderLabel'),'Model selections for Ploofy');
        assert.match(await page.textContent('#reasoningPolicyHint'),/Ploofy/);
        assert.deepEqual(await page.locator('#llmModelOptions option').evaluateAll(xs => xs.map(x => x.value)),['swift','sage','novelist','bard']);
        for (const id of ['banterProvider','npcLivesApproachProvider'])
          assert.equal(await page.locator('#'+id+' option[value=ploofy]').count(),1);
      }
      if (provider === 'ollama_cloud') {
        assert.ok(state.hint.includes('No local installation'));
        assert.equal(await page.locator('#ollamaCloudLinks a').first().getAttribute('href'),'https://ollama.com/settings/keys');
        assert.equal(await page.locator('#llmModelOptions option').first().getAttribute('value'),'gemma4:31b');
        assert.equal(await page.textContent('#modelProviderLabel'),'Model selections for Ollama Cloud');
      }
      assert.equal(await page.locator('#codexLookupSettings').isVisible(),provider === 'codex_subscription');
      assert.equal(state.performance,provider === 'codex_subscription');
      if (provider === 'codex_subscription') {
        assert.equal(state.fastMode,'off');
        assert.deepEqual(state.experiments,[false,false,false,false,false,false]);
        // compareDocumentPosition returns the DOM bitmask from the browser;
        // this assertion runs in Node, where the browser's global Node object
        // is intentionally unavailable. DOCUMENT_POSITION_FOLLOWING is 0x04.
        assert.ok((state.fastAfterEffort & 0x04) !== 0,'Fast mode must follow reasoning effort');
      }
      assert.equal(await page.locator('#promptCacheProbeButton').isDisabled(),provider !== 'nanogpt');
      assert.deepEqual(state.keyRows,[true,true,true,true],'Provider key rows hold no key input');
      assert.equal(state.overflow,false);
      const screenshot=path.join(output,`${width}-${provider}.png`);
      await page.locator('#llm').screenshot({path:screenshot});
      results.push({width,provider,passed:true,state,screenshot});
    }
    await page.selectOption('#llmProvider','codex_subscription');
    await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('models').classList.add('active'); });
    const performanceScreenshot=path.join(output,`${width}-codex-performance.png`);
    await page.locator('#models').screenshot({path:performanceScreenshot});
    results.push({width,provider:'codex_subscription',performanceScreenshot,performanceContract:true});
    await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  }
  await page.selectOption('#llmProvider','codex_subscription');
  assert.deepEqual(await page.locator('#codexLookupMode option').evaluateAll(xs => xs.map(x => x.textContent.trim())),['Auto','Direct Lookups']);
  assert.equal(await page.inputValue('#codexLookupMode'),'auto');
  assert.ok(await page.evaluate(() => !!(document.getElementById('llmProvider').compareDocumentPosition(document.getElementById('codexLookupMode')) & 4)));
  await page.evaluate(() => renderCodexModels([]));
  await page.selectOption('#llmProvider','nanogpt');
  const beforeDiscovery = modelRefreshCalls;
  await page.selectOption('#llmProvider','codex_subscription');
  await page.waitForFunction(() => [...document.getElementById('codexModelPicker').options].some(x => x.value === 'gpt-5.6-terra'));
  assert.equal(modelRefreshCalls,beforeDiscovery+1,'Selecting Codex automatically loads an empty catalog without generation');
  await page.selectOption('#codexModelPicker','gpt-5.6-terra');
  await page.evaluate(() => renderCodexStatus({ok:true,verificationStatus:'unverified'}));
  assert.equal(await page.inputValue('#codexModelPicker'),'gpt-5.6-terra','Unrelated status updates retain the loaded catalog and selected model');
  failModelRefresh = true;
  await page.evaluate(() => refreshCodexModels());
  assert.equal(await page.inputValue('#codexModelPicker'),'gpt-5.6-terra','Failed discovery retains the prior selection');
  assert.ok((await page.textContent('#codexStatus')).includes('fixture discovery unavailable'));
  failModelRefresh = false;
  await page.evaluate(() => refreshCodexModels());
  assert.equal(await page.inputValue('#codexModelPicker'),'gpt-5.6-terra','Successful refresh retains selection');
  await page.selectOption('#codexLookupMode','direct');
  // Provider selection lives on the LLM page while reasoning/Fast controls
  // live on the Models page. Keep the navigation explicit so the contract
  // exercises the same two-page flow as the Control Center.
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('models').classList.add('active'); });
  await page.selectOption('#reasoningEffort','high');
  await page.selectOption('#codexFastMode','on');
  await page.locator('#codexPerformanceExperiments').evaluate(el => { el.open = true; });
  await page.locator('#codexStablePromptMapping').check();
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.selectOption('#llmProvider','nanogpt');
  assert.equal(await page.inputValue('#reasoningEffort'),'medium','Non-Codex reasoning must be restored after leaving Codex');
  await page.selectOption('#llmProvider','codex_subscription');
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('models').classList.add('active'); });
  assert.equal(await page.inputValue('#reasoningEffort'),'high');
  assert.equal(await page.inputValue('#codexFastMode'),'on');
  assert.equal(await page.locator('#codexStablePromptMapping').isChecked(),true);
  assert.equal(codexCheckCalls,0,'Catalog refresh and provider switching must not verify a model');
  assert.equal(await page.inputValue('#codexModelCandidate'),'codex_subscription/dialogueModel','The initial check target uses the Codex dialogue model');
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.fill('#codexModelCandidate','gpt-6.1-sol');
  const dialogueBeforeCheck = await page.inputValue('#dialogueModel');
  await page.evaluate(() => saveSettings());
  assert.equal(await page.inputValue('#codexModelCandidate'),'gpt-6.1-sol','Saving retains the availability check target');
  await page.reload();
  await page.waitForFunction(() => document.getElementById('codexModelCandidate').value === 'gpt-6.1-sol');
  assert.equal(await page.inputValue('#dialogueModel'),dialogueBeforeCheck,'Changing the check target cannot change the game model');
  assert.equal(codexCheckCalls,0,'Saving or reloading the check target cannot send a provider request');
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.locator('#codexModelAvailabilityButton').click();
  await page.waitForFunction(() => document.getElementById('codexModelVerificationStatus').textContent.includes('unverified'));
  assert.equal(codexCheckCalls,1);
  assert.equal(lastCodexCheck.model,'gpt-6.1-sol');
  assert.equal(lastCodexCheck.bounded,true);
  assert.equal(lastCodexCheck.maxRequests,1);
  assert.equal(lastCodexCheck.confirmation,'verify one Codex model request');
  await page.evaluate(() => saveSettings());
  assert.equal(saved.codexOptions.schema,'reign-codex-options-v1');
  assert.equal(saved.codexOptions.fastMode,true);
  assert.equal(saved.codexOptions.reasoningEffort,'high');
  assert.equal(saved.codexOptions.stablePromptMapping,true);
  assert.equal(saved.codexOptions.structuredOutputs,false);
  assert.equal(saved.codexOptions.lookupMode,'direct');
  assert.equal(saved.reasoningEffort,'medium','Codex save must preserve the legacy/non-Codex reasoning value');
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.selectOption('#llmProvider','nanogpt');
  await page.evaluate(() => { document.getElementById('dialogueModel').value='nano-draft'; document.getElementById('actionRouterModel').value='nano-router-draft'; });
  await page.selectOption('#llmProvider','openrouter');
  await page.evaluate(() => { document.getElementById('dialogueModel').value='openai/router-draft'; });
  await page.evaluate(() => saveSettings());
  for (const key of ['apiKey','nanoGptApiKey','openRouterApiKey','ollamaCloudApiKey','ploofyApiKey','portraitNanoGptApiKey','portraitAtlasApiKey'])
    assert.equal(Object.hasOwn(saved,key),false,'Settings saves never carry a provider key: ' + key);
  assert.equal(saved.llmModelProfiles.nanogpt.dialogueModel,'nano-draft');
  assert.equal(saved.llmModelProfiles.nanogpt.actionRouterModel,'nano-router-draft');
  assert.equal(saved.dialogueModel,'openai/router-draft');
  await page.selectOption('#llmProvider','nanogpt');
  assert.equal(await page.inputValue('#dialogueModel'),'nano-draft');
  await page.selectOption('#llmProvider','openrouter');
  assert.equal(await page.inputValue('#dialogueModel'),'openai/router-draft');
  await page.selectOption('#llmProvider','ploofy');
  await page.evaluate(() => { document.getElementById('dialogueModel').value='sage'; document.getElementById('memoryModel').value='novelist'; });
  await page.evaluate(() => saveSettings());
  assert.equal(saved.llmProvider,'ploofy');
  assert.equal(saved.llmModelProfiles.ploofy.memoryModel,'novelist');
  assert.equal(Object.hasOwn(saved,'ploofyApiKey'),false);
  await page.reload();
  await page.waitForFunction(() => document.getElementById('llmProvider').value === 'ploofy');
  assert.equal(await page.inputValue('#dialogueModel'),'sage');
  assert.equal(await page.inputValue('#memoryModel'),'novelist');
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.selectOption('#llmProvider','openrouter');
  assert.equal(await page.inputValue('#dialogueModel'),'openai/router-draft');
  const savedBeforeResave = saved;
  await page.evaluate(() => saveSettings());
  assert.notEqual(saved,savedBeforeResave);
  assert.equal(saved.codexOptions.fastMode,true,'Non-Codex save must preserve the Codex bank');
  assert.equal(saved.codexOptions.stablePromptMapping,true,'Non-Codex save must preserve independent Codex experiments');
  assert.equal(saved.codexOptions.lookupMode,'direct','Provider switching and non-Codex saves preserve the lookup selection');
  await page.selectOption('#llmProvider','ollama_cloud');
  await page.evaluate(() => { document.getElementById('dialogueModel').value='custom-ollama:tag'; });
  await page.evaluate(() => saveSettings());
  assert.equal(saved.llmProvider,'ollama_cloud');
  assert.equal(saved.llmModelProfiles.ollama_cloud.dialogueModel,'custom-ollama:tag');
  await page.reload();
  await page.waitForFunction(() => document.getElementById('llmProvider').value === 'ollama_cloud');
  assert.equal(await page.inputValue('#dialogueModel'),'custom-ollama:tag');
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.selectOption('#llmProvider','nanogpt');
  await page.selectOption('#llmProvider','ollama_cloud');
  assert.equal(await page.inputValue('#dialogueModel'),'custom-ollama:tag');
  await page.selectOption('#llmProvider','openrouter');
  assert.equal(await page.inputValue('#dialogueModel'),'openai/router-draft');
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('models').classList.add('active'); });
  const retired = ['highMemoryMode','memoryCheckerModel','memoryCheckerTimeoutMs','memoryEvidenceModel',
    'memoryEvidenceTimeoutMs','memoryEvidenceReasoningEffort','memoryEvidencePlanningReasoningEffort',
    'memoryEvidenceInputTokenBudget','memoryEvidenceAdaptiveRetrieval','memoryFinalCheckEnabled',
    'selectorModel','enableMinimeMemoryWorker','minimeTopicUrl','minimeMaxTopics','minimeTimeoutMs','minimeRetryCooldownSeconds','enableMinimeMemoryReranking','minimeRerankUrl','minimeRerankCandidateCount','minimeRerankTimeoutMs','minimeRerankWeight'];
  for (const key of retired) assert.equal(await page.locator('#' + key).count(),0,'Retired memory control must be absent: ' + key);
  await page.fill('#memoryModel','fixture/summary-writer');
  await page.evaluate(() => saveSettings());
  assert.equal(saved.memoryModel,'fixture/summary-writer');
  assert.equal(saved.dialogueModel,'openai/router-draft');
  assert.equal(saved.llmModelProfiles.openrouter.memoryModel,'fixture/summary-writer');
  for (const key of retired) {
    assert.equal(Object.hasOwn(saved,key),false,'Settings save must not send retired key: ' + key);
    assert.ok(Object.values(saved.llmModelProfiles).every(bank => !Object.hasOwn(bank,key)));
  }
  for (const width of [1672,1024,600]) {
    await page.setViewportSize({width,height:941});
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth>innerWidth+1),false);
    const screenshot=path.join(output,`${width}-local-memory.png`);
    await page.locator('#models').screenshot({path:screenshot});
    results.push({width,retiredControlsAbsent:true,screenshot,passed:true});
  }
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.selectOption('#llmProvider','codex_subscription');
  for (const model of reasoningCatalog) {
    const id=model.model || model.id || model.slug;
    settings.codex.models=[model];
    await page.evaluate(model => {
      renderCodexModels([model]);
      document.getElementById('codexModelPicker').value=model.model || model.id || model.slug;
      applyCodexModelToAll();
    },model);
    const order=['none','minimal','low','medium','high','xhigh','max','ultra'];
    const supported=(model.supportedReasoningEfforts || model.reasoningEfforts || []).map(value => typeof value === 'string' ? value : value.reasoningEffort || value.effort);
    const choices=order.filter(value => !supported.length || supported.includes(value));
    assert.deepEqual(await page.locator('#reasoningEffort option').evaluateAll(options => options.map(x => x.value)),choices,`${id}: choices must match its advertised levels`);
    await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('models').classList.add('active'); });
    for (const effort of choices) {
      await page.selectOption('#reasoningEffort',effort);
      await page.evaluate(() => saveSettings());
      assert.equal(saved.codexOptions.reasoningEffort,effort,`${id}/${effort}: save must retain the exact choice`);
      assert.equal(saved.dialogueModel,id);
      assert.equal(saved.reasoningEffort,'medium','Model-specific Codex choices cannot change the other provider reasoning bank');
    }
    await page.reload();
    await page.waitForFunction(() => document.getElementById('llmProvider').value === 'codex_subscription');
    assert.equal(await page.inputValue('#reasoningEffort'),choices.at(-1),`${id}: saved choice survives reload`);
    results.push({model:id,reasoningEfforts:choices,saveReload:true,passed:true});
  }
  await page.reload();
  await page.waitForFunction(() => document.getElementById('llmProvider').value === 'codex_subscription');
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.selectOption('#llmProvider','codex_subscription');
  assert.equal(await page.inputValue('#codexLookupMode'),'direct','Direct selection survives a full settings reload and provider switch');
  for (const width of [1672,1024,600]) {
    await page.setViewportSize({width,height:941});
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth>innerWidth+1),false);
    const screenshot=path.join(output,`${width}-codex-direct.png`);
    await page.locator('#llm').screenshot({path:screenshot});
    results.push({width,lookupMode:'direct',reload:true,screenshot,passed:true});
  }
  // The global memory choice uses the real settings load/save path, independent
  // of provider/model banks. Older settings lack the key and default unchecked.
  await page.evaluate(() => selectControlCenterTab('memory'));
  assert.equal(await page.locator('#legacyMemoryMode').isChecked(),false);
  for (const width of [1672,1024,600]) {
    await page.setViewportSize({width,height:941});
    for (const legacy of [true,false]) {
      const modelsBefore=JSON.stringify(settings.llmModelProfiles);
      const checksBefore=codexCheckCalls;
      await page.locator('#legacyMemoryMode').setChecked(legacy);
      await page.evaluate(() => saveSettings());
      assert.equal(saved.legacyMemoryMode,legacy);
      assert.equal(JSON.stringify(settings.llmModelProfiles),modelsBefore,'Memory mode must preserve provider model banks');
      await page.reload();
      await page.waitForFunction(() => document.getElementById('llmProvider').value === 'codex_subscription');
      await page.evaluate(() => selectControlCenterTab('memory'));
      assert.equal(await page.locator('#legacyMemoryMode').isChecked(),legacy);
      assert.equal(codexCheckCalls,checksBefore,'Memory toggle must not invoke a model');
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth>innerWidth+1),false);
      const screenshot=path.join(output,`${width}-memory-${legacy ? 'legacy' : 'new'}.png`);
      await page.locator('#memory').screenshot({path:screenshot});
      results.push({width,legacyMemoryMode:legacy,saveReload:true,screenshot,passed:true});
    }
  }

  // Provider keys come only from Global API Keys: rows hold no key value, show which global key is used, offer a choice only
  // when several match, and link to DwemerDistro. Choosing and unbinding use the guarded routes and refresh only that row.
  const sharedKey = {keyId:'11111111-2222-4333-8444-555555555555',label:'Shared',preview:'...abcd',revision:2,configured:true};
  const otherKey = {keyId:'22222222-2222-4333-8444-555555555555',label:'Other',preview:'...wxyz',revision:1,configured:true};
  globalKeys = {ok:true,available:true,enrolled:true,outcome:'listed',slots:[
    {slot:'openRouterApiKey',name:'OpenRouter',provider:'openrouter',origin:'https://openrouter.ai:443',source:'global_auto',
      autoCandidates:1,autoKey:sharedKey,bound:false,binding:null,keys:[sharedKey]},
    {slot:'nanoGptApiKey',name:'NanoGPT text',provider:'nano_gpt',origin:'https://nano-gpt.com:443',source:'none',autoCandidates:2,
      autoKey:null,bound:false,binding:null,keys:[sharedKey,otherKey]},
    {slot:'ploofyApiKey',name:'Ploofy',provider:'ploofy',origin:'https://ploofy.ai:443',source:'global_auto',
      autoCandidates:1,autoKey:otherKey,bound:false,binding:null,keys:[otherKey]},
    {slot:'ollamaCloudApiKey',name:'Ollama Cloud',provider:'custom_openai',origin:'https://ollama.com:443',source:'none',autoCandidates:0,
      autoKey:null,bound:false,binding:null,keys:[]}]};
  await page.reload();
  await page.waitForFunction(() => !!document.querySelector('#openRouterApiKey [data-key-source]'));
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.selectOption('#llmProvider','openrouter');
  assert.equal(await page.locator('#llm input[type=password]').count(),0,'Provider keys have no input fields');
  assert.match(await page.textContent('#openRouterApiKey [data-key-source]'),/Using global key Shared \.\.\.abcd automatically/);
  assert.equal(await page.locator('#openRouterApiKey select').isHidden(),true,'A single matching key needs no choice');
  assert.match(await page.textContent('#ploofyApiKey [data-key-source]'),/Using global key Other \.\.\.wxyz automatically/);
  assert.match(await page.textContent('#nanoGptApiKey [data-key-source]'),/2 matching global keys/);
  assert.equal(await page.locator('#nanoGptApiKey select').isVisible(),true);
  assert.match(await page.textContent('#ollamaCloudApiKey [data-key-source]'),/No key: add one for Ollama Cloud in DwemerDistro Global API Keys/);
  assert.equal(await page.getAttribute('#ollamaCloudApiKey a','href'),'http://localhost:8081/Dwemer-Dashboard/#home-api-keys');
  await page.evaluate(() => { document.getElementById('dialogueModel').value = 'pending-model'; });
  const getsBefore = settingsGets;
  await page.selectOption('#nanoGptApiKey select',otherKey.keyId);
  await page.click('#nanoGptApiKey [data-use]');
  for (let i = 0; i < 100 && !globalSaves.length; i++) await page.waitForTimeout(20);
  assert.deepEqual(globalSaves[0],{body:{slot:'nanoGptApiKey',mode:'bind',keyId:otherKey.keyId,expectedKeyId:''},header:'1'});
  await page.waitForFunction(() => /^Using global key Other/.test(document.querySelector('#nanoGptApiKey [data-key-source]').textContent));
  assert.equal(settingsGets,getsBefore,'Choosing a key must not reload all settings');
  assert.equal(await page.inputValue('#dialogueModel'),'pending-model');
  assert.equal(await page.locator('#nanoGptApiKey [data-unbind]').isVisible(),true);
  await page.click('#nanoGptApiKey [data-unbind]');
  for (let i = 0; i < 100 && !globalUnbinds.length; i++) await page.waitForTimeout(20);
  assert.deepEqual(globalUnbinds[0],{body:{slot:'nanoGptApiKey',expectedKeyId:otherKey.keyId},header:'1'});
  await page.waitForFunction(() => /2 matching global keys/.test(document.querySelector('#nanoGptApiKey [data-key-source]').textContent));
  // Custom endpoint: a key is chosen only for the saved API URL shown, and the server repeats that check.
  globalKeys.slots.push({slot:'apiKey',name:'Custom endpoint',provider:'custom_openai',origin:'https://fixture.invalid:443',source:'none',
    autoCandidates:2,autoKey:null,bound:false,binding:null,keys:[sharedKey,otherKey]});
  await page.evaluate(() => loadGlobalKeys());
  await page.selectOption('#llmProvider','openai_compatible');
  const savesBeforeEndpoint = globalSaves.length;
  await page.fill('#apiUrl','https://new-endpoint.invalid/v1/chat/completions');
  await page.selectOption('#apiKey select',sharedKey.keyId);
  await page.click('#apiKey [data-use]');
  assert.equal(globalSaves.length,savesBeforeEndpoint,'No key is chosen for an unsaved API URL');
  assert.match(await page.textContent('#apiKey [role=status]'),/Save Changes/);
  await page.evaluate(() => saveSettings());
  assert.equal(saved.apiUrl,'https://new-endpoint.invalid/v1/chat/completions');
  assert.equal(Object.hasOwn(saved,'apiKey'),false,'Settings saves never carry a provider key');
  await page.selectOption('#apiKey select',sharedKey.keyId);
  await page.click('#apiKey [data-use]');
  for (let i = 0; i < 100 && globalSaves.length === savesBeforeEndpoint; i++) await page.waitForTimeout(20);
  assert.deepEqual(globalSaves.at(-1).body,{slot:'apiKey',mode:'bind',keyId:sharedKey.keyId,expectedKeyId:'',
    expectedApiUrl:'https://new-endpoint.invalid/v1/chat/completions'});
  // Stopped DwemerDistro, then not connected: rows say so and choices are disabled.
  globalKeys = {...globalKeys,available:false,outcome:'unavailable'};
  await page.reload();
  await page.waitForFunction(() => !!document.querySelector('#openRouterApiKey [data-key-source]'));
  assert.match(await page.textContent('#openRouterApiKey [data-key-source]'),/unavailable; start DwemerDistro/);
  assert.equal(await page.locator('#nanoGptApiKey select').isDisabled(),true);
  globalKeys = {ok:true,available:false,enrolled:false,outcome:'not_enrolled',slots:globalKeys.slots};
  await page.reload();
  await page.waitForFunction(() => !!document.querySelector('#openRouterApiKey [data-key-source]'));
  assert.match(await page.textContent('#openRouterApiKey [data-key-source]'),/not connected to Global API Keys/);
  globalKeys = {ok:true,available:true,enrolled:true,outcome:'listed',slots:globalKeys.slots};
  await page.reload();
  await page.waitForFunction(() => !!document.querySelector('#openRouterApiKey [data-key-source]'));
  await page.evaluate(() => { document.querySelectorAll('.page').forEach(x => x.classList.remove('active')); document.getElementById('llm').classList.add('active'); });
  await page.selectOption('#llmProvider','openrouter');
  for (const width of [1672,1024,600]) {
    await page.setViewportSize({width,height:941});
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth>innerWidth+1),false);
    const screenshot=path.join(output,`${width}-global-keys.png`);
    await page.locator('#llm').screenshot({path:screenshot});
    results.push({width,globalKeyRows:true,screenshot,passed:true});
  }
  results.push({globalKeys:true,noKeyInputs:true,choiceOnlyWhenSeveral:true,endpointGuard:true,rowOnlyRefresh:true,unbind:true,unavailable:true,notEnrolled:true,passed:true});
  await page.evaluate(async () => { selectControlCenterTab('quickinstall'); await loadQuickInstall(); });
  assert.equal(await page.locator('#quickInstallPick_ploofy').isEnabled(),true);
  await page.check('#quickInstallPick_ploofy');
  await page.evaluate(() => saveQuickInstall());
  assert.deepEqual(saved,{llmProvider:'ploofy',quickInstallCompleted:true,...Object.fromEntries(keys.map(k => [k,'swift']))});
  results.push({ploofyQuickInstall:true,imagesUnchanged:true,passed:true});
  globalKeys = null;
  assert.deepEqual(errors,[]);
  const report=path.join(output,'ui-report.json');
  await fs.writeFile(report,JSON.stringify({ok:true,isolated:true,htmlPath,results,errors,saveReload:true,providerKeysGlobalOnly:true},null,2));
  console.log(JSON.stringify({ok:true,report,screenshots:results.length}));
} finally { await browser.close(); }
