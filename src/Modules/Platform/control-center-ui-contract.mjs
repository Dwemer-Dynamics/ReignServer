// Reuses the exact HTML emitted by the existing interaction_architecture Lab suite.
// Browser traffic is fulfilled locally; page loaders are observed at their dispatch boundary.
import fs from 'node:fs/promises';
import path from 'node:path';
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
const { chromium } = require(process.env.REIGN_PLAYWRIGHT_MODULE || 'playwright');
const [fixtureDirectory, outputDirectory] = process.argv.slice(2);
if (!fixtureDirectory || !outputDirectory) throw new Error('Provide the Lab fixture directory and evidence output directory.');
const html = await fs.readFile(path.join(fixtureDirectory, 'control-center.html'), 'utf8');
const palette = JSON.parse(await fs.readFile(path.resolve(process.env.REIGN_WORKSPACE || process.cwd(), 'Reign/artwork/ui-modern-style-kit/palette.json'), 'utf8')).tokens;
const sourceHash = crypto.createHash('sha256').update(html).digest('hex');
async function verifyMarketObservations(page) {
  const requests=[];
  const track=request=>requests.push(request.url());
  page.on('request',track);
  const origin={ observedDay:8.25,observedUtc:'2026-11-25T12:00:00Z',evidenceFresh:true };
  const fixture={schema:'reign-local-market-opinions-v1',timeline:'main',buyQuotes:3,sellQuotes:2,recruitChecks:1,coldReads:0,
    lastPlace:'fixture_town',lastTrader:'fixture_buyer',lastInput:100,lastOutput:90,lastAction:'buy',lastControlled:false};
  async function draw(market,stamp=origin) {
    return page.evaluate(({market,stamp})=>{
      renderWorldTest({campaignId:'preview',timelineId:'main',warEconomy:{...stamp,localMarketOpinions:market}});
      const section=document.querySelector('#worldTestCard_war_economy #worldTestLocalMarket');
      const pairs=(parent,keys,values)=>Object.fromEntries(Array.from(parent.querySelectorAll(keys),
        key=>[key.textContent,key.nextElementSibling?.matches(values)?key.nextElementSibling.textContent:'']));
      return {text:section.innerText,fields:pairs(section,'dt','dd'),
        counts:Object.fromEntries(Array.from(section.querySelectorAll('.worldTestMetric'),e=>[e.querySelector('span').textContent,e.querySelector('b').textContent])),
        fits:section.clientWidth>0 && section.scrollWidth<=section.clientWidth+1,markup:!!section.querySelector('seller'),
        otherSections:document.getElementById('worldTestWarEconomyCard').textContent.includes('Recruitment by source')};
    },{market,stamp});
  }
  try {
    const old=await draw(undefined,{...origin,evidenceFresh:false});
    assert.match(old.text,/No local market observations in this snapshot/);
    assert.match(old.text,/game day 8.25.*2026-11-25T12:00:00Z.*stale/);
    assert.deepEqual(old.counts,{});
    const quiet=await draw({...fixture,lastAction:'',buyQuotes:0,sellQuotes:0,recruitChecks:0,coldReads:undefined});
    assert.match(quiet.text,/No priced quote or recruitment check recorded/);
    assert.deepEqual(quiet.counts,{'Buy quotes':'0','Sell quotes':'0','Recruitment checks':'0'});
    const foreign=await draw({...fixture,timeline:'other'});
    assert.match(foreign.text,/No local market observations attributed to this timeline/);
    assert.deepEqual(foreign.fields,{});
    assert.deepEqual(foreign.counts,{});
    const buy=await draw(fixture);
    assert.match(buy.text,/game day 8.25.*2026-11-25T12:00:00Z.*fresh/);
    assert.deepEqual(buy.fields,{'Latest observation':'Buy quote',Settlement:'fixture_town',Trader:'fixture_buyer',
      'Native price':'100 denars','Quoted price':'90 denars','Score source':'Ordinary campaign scores'});
    assert.deepEqual(buy.counts,{'Buy quotes':'3','Sell quotes':'2','Recruitment checks':'1','Uncached lookups':'0'});
    const sell=await draw({...fixture,lastAction:'sell',lastControlled:undefined,lastOutput:undefined},{});
    assert.match(sell.text,/freshness unreported/);
    assert.equal(sell.fields['Latest observation'],'Sell quote');
    assert.equal(sell.fields['Score source'],'Unrecorded');
    assert.equal(sell.fields['Quoted price'],'Unrecorded');
    const recruit=await draw({...fixture,lastAction:'recruit',lastNotable:'fixture_<seller>',lastInput:-101,lastOutput:0,lastControlled:true});
    assert.deepEqual(recruit.fields,{'Latest observation':'Recruitment check',Settlement:'fixture_town',Trader:'fixture_buyer',
      'Volunteer seller':'fixture_<seller>','Native relation argument':'-101 (native default)','Applied seller opinion':'0','Score source':'Controlled fixture scores'});
    assert.equal(recruit.markup,false);
    assert.ok([old,quiet,foreign,buy,sell,recruit].every(row=>row.fits && row.otherSections));
    const unobstructed=await page.locator('#worldTestLocalMarket').evaluate(section=>{
      section.scrollIntoView({block:'end',behavior:'instant'});
      const box=section.getBoundingClientRect();
      return [box.top+2,box.bottom-2].every(y=>section.contains(document.elementFromPoint(box.left+box.width/2,y)));
    });
    assert.ok(unobstructed,'Market evidence must be readable below the World Test filters.');
    assert.deepEqual(requests,[]);
  } finally { page.off('request',track); }
}

async function verifyRumorPolicies(page, width) {
  const campaign = 'w34-world-test', foreignCampaign = 'w34-other', reads = [];
  const fixture = [
    { campaignId: campaign, label: 'Archive campaign', timelines: [
      { timeline_id: 'main', updated_ts: 1 }, { timeline_id: 'observed', updated_ts: 2 }] },
    { campaignId: foreignCampaign, label: 'Other campaign', timelines: [{ timeline_id: 'main' }] }
  ];
  let hold = null;
  function delayNext(subsystem, timeline) {
    let release, reached;
    const matches = request => {
      const url = new URL(request.url()), query = url.searchParams;
      return url.pathname.endsWith('/details') && query.get('campaignId') === campaign
        && query.get('timelineId') === timeline && query.get('subsystem') === subsystem;
    };
    const started = page.waitForRequest(matches);
    const handled = new Promise(resolve => { reached = resolve; });
    const gate = new Promise(resolve => { release = resolve; });
    hold = { matches, gate, release, reached };
    return { entered: started.then(() => handled), async release() {
      const response = page.waitForResponse(item => matches(item.request()));
      release();
      await (await response).finished();
      await page.evaluate(() => new Promise(requestAnimationFrame));
    } };
  }
  const pattern = '**/world-test/**';
  const handle = async route => {
    const request = route.request(), url = new URL(request.url());
    const campaignId = url.searchParams.get('campaignId'), timelineId = url.searchParams.get('timelineId');
    const subsystem = url.searchParams.get('subsystem');
    if (url.pathname.endsWith('/campaigns')) return route.fulfill({ json: { ok: true, campaigns: fixture } });
    if (![campaign, foreignCampaign].includes(campaignId)) return route.fallback();
    const historical = timelineId === 'observed', policy = historical ? 'witnessed' : 'legacy';
    const scope = { ok: true, campaignId, timelineId };
    if (url.pathname.endsWith('/overview')) {
      return route.fulfill({ json: { ...scope, latestObservedDay: 18, overallStatus: 'healthy',
        relationships: historical ? { playerGainBudget: { decisions: 1, days: 30, recent: [
          { source_id: 'w34-meeting', source: 'conversation', observer_id: 'listener', world_day: 17 }] } } : {},
        pipeline: { heartbeats: { rumors: 18 }, initialSocialWorld: { rumorsCreated: 99, reputationsCreated: 50 } },
        rumors: historical ? { policy, status: 'healthy', expiredActive: 99, sourceOutcomeCount: 27,
          witnessed: { incidents: 1, recent: [{ incident_no: 12, summary: 'Current witness account', world_time: 16 }],
            court: { weekly_rolls: 3 } } } : { policy, status: 'healthy', sourceOutcomeCount: 2 } } });
    }
    if (!url.pathname.endsWith('/details')) return route.fulfill({ json: scope });
    reads.push({ campaignId, timelineId, subsystem, method: request.method() });
    if (hold?.matches(request)) {
      const pending = hold;
      pending.reached();
      await pending.gate;
      if (hold === pending) hold = null;
    }
    if (subsystem === 'ruler correspondence') {
      return route.fulfill({ json: { ...scope, page: 1, hasMore: false, rows: [
        { observer_id: 'courtier', target_id: 'ruler', world_day: 14, mbti_chance: 42,
          political_basis: 'beliefs', political_score: -10, chance: 40, week_key: 2 }] } });
    }
    const claim = historical ? 'Retained proximity claim' : campaignId === campaign ? 'Current legacy claim' : 'Other campaign claim';
    const rows = subsystem === 'rumors'
      ? [{ occurrence_id: 'shared-id', status: 'active', claim, world_day: 4 }]
      : subsystem === 'rumor_subjects'
        ? [{ subject_id: historical ? 'archived-subject' : 'current-subject', status: 'active' }]
        : [];
    await route.fulfill({ json: { ...scope, policy, historical, rows, total: rows.length } });
  };
  const inspector = page.locator('#worldTestRumorInspector');
  const archive = page.locator('#worldTestRumorArchive');
  const rumorCard = page.locator('#worldTestRumorCard');
  const rumorReads = () => reads.filter(r => r.subsystem === 'rumors' || r.subsystem === 'rumor_subjects');
  await page.route(pattern, handle);
  try {
    await page.evaluate(async () => {
      document.getElementById('worldTestSubsystem').value = 'relationships';
      await loadWorldTestCampaigns();
    });
    await page.locator('#worldTestWitnessCard').getByText('Current witness account', { exact: false }).waitFor();
    assert.match(await page.locator('#worldTestWitnessCard').innerText(), /Weekly ruler rolls/i);
    await page.locator('#worldTestWitnessCard').getByRole('button', { name: 'Weekly rolls' }).click();
    await page.locator('#worldTestDetails').getByText('beliefs').waitFor();
    const weekly = await page.locator('#worldTestDetails').innerText();
    assert.match(weekly, /mbti_chance\s+political_basis\s+political_score/);
    assert.match(weekly, /42\s+beliefs\s+-10/);
    assert.match(await page.locator('#worldTestPlayerGainCard').innerText(), /w34-meeting/);
    assert.doesNotMatch(await rumorCard.innerText(), /Expired active|Source outcomes|Retained proximity claim/);
    const pipeline = await page.locator('#worldTestPipelineCard').innerText();
    assert.match(pipeline, /witnessed reputation/);
    assert.doesNotMatch(pipeline, /Rumors created|Reputations created/);
    assert.deepEqual(rumorReads(), []);
    assert.equal(await archive.isVisible(), false);

    await page.locator('#worldTestRumorArchiveButton').click();
    await inspector.getByText('archived-subject').waitFor();
    assert.match(await archive.innerText(), /Read-only history[\s\S]*Retained proximity claim[\s\S]*Recorded status: active/);
    assert.equal(await page.locator('#worldTestRumorArchiveButton').getAttribute('aria-expanded'), 'true');
    const archiveLabelReadable = await rumorCard.evaluate(card => {
      card.scrollIntoView({block: 'center', behavior: 'instant'});
      const header=document.querySelector('.worldTestHeader');
      if(getComputedStyle(header).position==='sticky'){
        const clearance=card.getBoundingClientRect().top-header.getBoundingClientRect().bottom;
        if(clearance<12)window.scrollBy(0,clearance-12);
      }
      const button=card.querySelector('button');
      const rect=button.getBoundingClientRect();
      return button.contains(document.elementFromPoint(rect.left+rect.width/2,rect.top+rect.height/2));
    });
    assert.ok(archiveLabelReadable,'The historical archive control must clear the sticky World Test filters.');
    await page.screenshot({ path: path.join(outputDirectory, `${width}-world-test-legacy-history.png`) });
    await page.locator('#worldTestRumorArchiveButton').click();
    assert.equal(await archive.isVisible(), false);

    const oldReceipt = delayNext('rumor_subjects', 'observed');
    await page.locator('#worldTestRumorArchiveButton').click();
    await oldReceipt.entered;
    await page.locator('#worldTestCampaign').selectOption(foreignCampaign);
    await inspector.getByText('current-subject').waitFor();
    await oldReceipt.release();
    assert.match(await rumorCard.innerText(), /Rumor Population Inspector[\s\S]*Other campaign claim/);
    assert.doesNotMatch(await rumorCard.innerText(), /archived-subject|Retained proximity claim|Read-only history/);

    await page.locator('#worldTestCampaign').selectOption(campaign);
    await page.locator('#worldTestRumorArchiveButton').waitFor();
    const oldList = delayNext('rumors', 'main');
    await page.locator('#worldTestTimeline').selectOption('main');
    await oldList.entered;
    const readsBeforeSwitch = rumorReads().length;
    await page.locator('#worldTestTimeline').selectOption('observed');
    await page.locator('#worldTestRumorArchiveButton').waitFor();
    await oldList.release();
    assert.equal(rumorReads().length, readsBeforeSwitch, JSON.stringify(rumorReads()));
    assert.doesNotMatch(await rumorCard.innerText(), /Current legacy claim|Retained proximity claim/);
    assert.equal(await archive.isVisible(), false);

    await page.locator('#worldTestSubsystem').selectOption('rumors');
    await page.locator('#worldTestDetails').getByText(/Read-only legacy history/).waitFor();
    assert.match(await page.locator('#worldTestDetails').innerText(), /Retained proximity claim/);
    assert.ok(reads.every(item => item.method === 'GET'));
  } finally {
    hold?.release();
    await page.unroute(pattern, handle);
  }
}

const main = ['characters','campaigns','options','options-lives','options-rulers','options-experience','quickinstall','llm','models','images','memory','prompting','general','diagnostic-tools','router','castlechat'];
const diagnostics = ['diagnostics','conversationdiagnostics','npclivesdiagnostics','logging','logs','audit','dialogueaudit','history','npclab','directorlab','worldtest','testlab','livebridge','verification'];
const loaders = {
  quickinstall: ['loadQuickInstall'], general: [], options: [], 'options-lives': [], 'options-rulers': [], 'options-experience': [], models: [], router: [], logging: [], npclivesdiagnostics: [], conversationdiagnostics: ['loadConversationDiagnostics'],
  prompting: ['loadPrompts'], castlechat: ['loadCastleChatPrompts'], campaigns: ['loadCampaignManager'],
  images: ['loadPrompts','loadPortraitDerivativeStatus','loadSharedPortraitCatalog','loadSharedPortraitGenerationStatus'],
  memory: ['loadEmbeddingStatus'], llm: ['loadPromptCacheStatus'], logs: ['loadCampaigns','loadLogs'],
  audit: ['loadCampaigns','loadAudit'], dialogueaudit: ['loadCampaigns','loadNpcDialogueAudit'],
  history: ['loadWorldHistory','loadRebellions','loadNegotiations'], npclab: ['inspectNpcLabMemory'],
  directorlab: ['loadDirectorStatus'], worldtest: ['initializeWorldTest'], testlab: ['loadCampaigns','loadTestCases'],
  verification: ['loadVerificationStatus','loadVerificationResults'], livebridge: ['liveBridgeRuntime','liveBridgeReadiness'],
  diagnostics: ['loadDiagnostics'], characters: ['loadCampaigns','loadCharacterRoster']
};
// Shows a main tab the way a person would: through its header menu, or the Pages menu on phones.
async function showTab(page, tab) {
  const button = page.locator(`#mainNavigation [data-tab="${tab}"]`);
  if (await button.isVisible()) return button;
  const pages = page.locator('#pagesMenuButton');
  if (await pages.isVisible()) await pages.click();
  else await page.locator(`.menuButton[data-menu="${await button.evaluate(x => x.closest('.navGroup').dataset.menu)}"]`).click();
  return button;
}
await fs.mkdir(outputDirectory, { recursive: true });
const browser = await chromium.launch({ channel: process.env.REIGN_BROWSER_CHANNEL || 'msedge', headless: true });
const results = [], errors = [], requests = [], styleResults = [];
try {
  const page = await browser.newPage();
  page.on('pageerror', error => errors.push(error.message));
  await page.addInitScript(() => { window.setInterval = () => 0; });
  await page.route('**/*', async route => {
    const url = route.request().url();
    requests.push({ url, method: route.request().method() });
    await route.fulfill(url === 'http://reign-preview.invalid/preview'
      ? { contentType: 'text/html', body: html }
      : { contentType: 'application/json', body: JSON.stringify({ ok: true, autoOpenBrowser: true, campaigns: [], models: [], cases: [], results: [] }) });
  });
  await page.goto('http://reign-preview.invalid/preview');
  await page.waitForLoadState('networkidle');
  const witnessReads = [];
  await page.route('**/world-test/details?**', async route => {
    const query = new URL(route.request().url()).searchParams;
    if (query.get('incident') !== '42') return route.fallback();
    witnessReads.push({ method: route.request().method(), pageSize: query.get('pageSize') });
    await route.fulfill({ json: { ok: true, coverage: 'observed', page: 1, hasMore: false, rows: [
      { kind: 'reaction', person: 'listener', day: 18, record: { incident_no: 42, version: 1, seq: 21,
        observer_id: 'listener', subject_id: 'courtier', world_time: 18, evidence_weight: 0.75,
        stake: 1, temperament: 1, judged_base: -18, prior_credit: -7, actual: -7, confirmation: true } },
      { kind: 'confirmation_result', person: 'listener', day: 18, record: { incident_no: 42,
        independent_witness: 'Eyewitness <at court>', outcome: 'confirmed_independently' } }
    ] } });
  });
  const permittedColors = await page.evaluate(tokens => {
    const probe = document.createElement('span'); probe.style.display = 'none'; document.body.append(probe);
    const colors = Object.values(tokens).map(value => { probe.style.color = value; return getComputedStyle(probe).color; });
    probe.remove(); return colors.concat('rgba(0, 0, 0, 0)');
  }, palette);
  async function auditStyle(label) {
    const audit = await page.evaluate(permitted => {
      const failures = []; let inspected = 0;
      for (const element of [document.body, ...document.body.querySelectorAll('*')]) {
        if (!element.getClientRects().length) continue;
        const style = getComputedStyle(element);
        if (style.visibility === 'hidden') continue;
        const name = `${element.tagName}#${element.id}.${String(element.className)}`;
        for (const property of ['color', 'backgroundColor']) if (!permitted.includes(style[property])) failures.push({ name, property, value: style[property] });
        for (const side of ['Top','Right','Bottom','Left']) {
          if (parseFloat(style[`border${side}Width`]) && !permitted.includes(style[`border${side}Color`])) failures.push({ name, property: `border${side}Color`, value: style[`border${side}Color`] });
        }
        for (const property of ['boxShadow','textShadow','backgroundImage']) if (style[property] !== 'none') failures.push({ name, property, value: style[property] });
        inspected++;
      }
      return { inspected, failures };
    }, permittedColors);
    styleResults.push({ label, ...audit });
  }
  assert.deepEqual(await page.locator('#mainNavigation .tab').evaluateAll(xs => xs.map(x => x.dataset.tab)), main);
  assert.deepEqual(await page.locator('#diagnosticNavigation .tab').evaluateAll(xs => xs.map(x => x.dataset.tab)), diagnostics);
  assert.equal(await page.locator('#diagnosticNavigation').isVisible(), false);
  assert.equal(await page.locator('.page.active').getAttribute('id'), 'general');
  assert.equal(await page.evaluate(() => typeof runDirectorSample), 'undefined');
  assert.equal(html.includes('/relationships/simulation/'), false);
  const logRequests = [];
  let latestLogCampaign = 'fixture-first-campaign';
  await page.route('**/api/logs?*', async route => {
    assert.equal(route.request().method(), 'GET');
    const query = Object.fromEntries(new URL(route.request().url()).searchParams);
    logRequests.push(query);
    const older = !!query.cursor;
    await route.fulfill({ json: { ok: true, file: query.file, campaignId: query.campaignId || latestLogCampaign,
      returnedCount: 1, elidedCount: older ? 0 : 1,
      hasMore: !older, nextCursor: older ? null : 'fixture-next', responseLimitReached: !older,
      entries: older ? [{ eventType: 'older-row' }] : [{ eventType: 'first-row', elided: true, unabridgedRow: 'unavailable_from_this_response' }] } });
  });
  await page.evaluate(() => selectControlCenterTab('logs'));
  await page.locator('#logOutput').filter({ hasText: 'first-row' }).waitFor();
  const initialLogCount = logRequests.length;
  await page.locator('#logFile').selectOption('audit.jsonl');
  await page.locator('#logSearch').fill('body & 雪');
  await page.locator('#logEventType').fill('fixture');
  await page.locator('#logSeverity').fill('warning');
  await page.evaluate(() => loadLogs(false, true));
  assert.equal(logRequests.length, initialLogCount, 'A live refresh must not submit edited filters');
  await page.getByRole('button', { name: 'Load Latest' }).click();
  await page.waitForFunction(() => !logLoadPending);
  assert.match(await page.locator('#logPageStatus').innerText(), /Payload omitted.*size limit.*Older matches/);
  assert.equal(logRequests.at(-1).campaignId, '');
  latestLogCampaign = 'fixture-second-campaign';
  await page.locator('#olderLogs').click();
  await page.locator('#logOutput').filter({ hasText: 'older-row' }).waitFor();
  assert.deepEqual(logRequests.at(-1), { ...logRequests.at(-2), cursor: 'fixture-next', campaignId: 'fixture-first-campaign' });
  assert.match(await page.locator('#logOutput').innerText(), /fixture-first-campaign/);
  assert.equal(logRequests.at(-1).search, 'body & 雪');
  assert.equal(logRequests.at(-1).eventType, 'fixture');
  assert.equal(logRequests.at(-1).severity, 'warning');
  assert.equal(await page.locator('#olderLogs').isDisabled(), true);
  const count = logRequests.length;
  await page.evaluate(() => loadLogs(false, true));
  assert.equal(logRequests.length, count, 'Live refresh must leave an older page readable');
  await page.getByRole('button', { name: 'Load Latest' }).click();
  await page.locator('#logOutput').filter({ hasText: 'first-row' }).waitFor();
  assert.equal(logRequests.at(-1).cursor, undefined);
  assert.equal(logRequests.at(-1).campaignId, '');
  assert.match(await page.locator('#logOutput').innerText(), /fixture-second-campaign/);
  await (await showTab(page, 'general')).click();
  await page.evaluate(names => {
    window.navigationLoads = [];
    for (const name of names) {
      if (typeof window[name] !== 'function') throw new Error(`Missing production loader: ${name}`);
      window[name] = async () => { window.navigationLoads.push(name); };
    }
  }, [...new Set(Object.values(loaders).flat())]);
  // Navigation must never recreate page DOM or discard unsaved settings/test drafts.
  await page.locator('#host').fill('unsaved-host');
  await page.evaluate(() => { document.getElementById('testCaseEditor').value = 'unsaved replay case'; });
  for (const width of [1672, 1024, 600]) {
    await page.setViewportSize({ width, height: 941 });
    for (const target of [...main.filter(tab => tab !== 'diagnostic-tools'), ...diagnostics]) {
      const diagnostic = diagnostics.includes(target);
      if (diagnostic && !(await page.locator('#diagnosticNavigation').isVisible()))
        await (await showTab(page, 'diagnostic-tools')).click();
      const button = diagnostic ? page.locator(`#diagnosticNavigation [data-tab="${target}"]`) : await showTab(page, target);
      await page.evaluate(() => { window.navigationLoads = []; });
      const geometry = await page.locator('#mainNavigation .tab, #diagnosticNavigation:not([hidden]) .tab').evaluateAll(buttons => buttons.filter(button => button.getClientRects().length).map(button => {
        const rect = button.getBoundingClientRect();
        return { label: button.textContent.trim(), left: rect.left, right: rect.right, top: rect.top, bottom: rect.bottom, height: rect.height };
      }));
      assert.ok(geometry.length);
      await button.click();
      await page.waitForFunction(() => document.querySelectorAll('.page.active').length === 1);
      assert.deepEqual(await page.evaluate(() => window.navigationLoads), loaders[target]);
      assert.equal(await page.locator('.page.active').getAttribute('id'), target.startsWith('options-') ? 'options' : target);
      if (target.startsWith('options')) assert.equal(await page.locator('.optionsGroup:visible').getAttribute('data-options-group'), target);
      assert.equal(await page.locator('#diagnosticNavigation').isVisible(), diagnostic);
      assert.equal(await page.locator('#mainNavigation .active').getAttribute('data-tab'), diagnostic ? 'diagnostic-tools' : target);
      assert.equal(await button.getAttribute('aria-pressed'), 'true');
      for (const rect of geometry) assert.ok(rect.left >= 0 && rect.right <= width && rect.height >= 36, JSON.stringify(rect));
      for (let a = 0; a < geometry.length; a++) for (let b = a + 1; b < geometry.length; b++) {
        const x = geometry[a], y = geometry[b];
        assert.ok(x.right <= y.left || y.right <= x.left || x.bottom <= y.top || y.bottom <= x.top, 'Navigation hit targets overlap');
      }
      await auditStyle(`${width}-${target}`);
      await page.evaluate(() => window.scrollTo(0, 0));
      const screenshot = `${width}-${target}.png`;
      await page.screenshot({ path: path.join(outputDirectory, screenshot) });
      results.push({ width, target, screenshot, loaderDispatch: loaders[target], visibleButtons: geometry.length });
    }
  }
  await (await showTab(page, 'general')).click();
  assert.equal(await page.locator('#host').inputValue(), 'unsaved-host');
  const hub = await showTab(page, 'diagnostic-tools');
  await hub.focus();
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('.page.active').getAttribute('id'), 'verification');
  await page.locator('#diagnosticNavigation [data-tab="testlab"]').focus();
  await page.keyboard.press('Space');
  assert.equal(await page.locator('#testCaseEditor').inputValue(), 'unsaved replay case');
  await page.evaluate(() => selectControlCenterTab('unknown-page'));
  assert.equal(await page.locator('.page.active').getAttribute('id'), 'testlab');
  await (await showTab(page, 'general')).click();
  await page.keyboard.press('Tab');
  assert.equal(await page.evaluate(() => !!document.activeElement.closest('#diagnosticNavigation')), false);
  const colors = await hub.evaluate(button => ({ background: getComputedStyle(button).backgroundColor, color: getComputedStyle(button).color }));
  assert.deepEqual(colors, { background: 'rgb(26, 25, 23)', color: 'rgb(197, 189, 175)' });
  await showTab(page, 'diagnostic-tools');
  await hub.hover();
  const hover = await hub.evaluate(button => ({ background: getComputedStyle(button).backgroundColor,
    image: getComputedStyle(button).backgroundImage, shadow: getComputedStyle(button).boxShadow }));
  assert.deepEqual(hover, { background: 'rgb(26, 25, 23)', image: 'none', shadow: 'none' });
  await hub.click();
  const active = await hub.evaluate(button => ({ background: getComputedStyle(button).backgroundColor,
    image: getComputedStyle(button).backgroundImage, shadow: getComputedStyle(button).boxShadow }));
  assert.deepEqual(active, { background: 'rgb(35, 35, 35)', image: 'none', shadow: 'none' });
  // Exercise production renderers with deterministic local data, including states absent from empty pages.
  for (const width of [1672, 1024, 600]) {
    await page.setViewportSize({ width, height: 941 });
    await page.evaluate(() => {
      selectControlCenterTab('characters');
      characterEditorState.heroId = 'fixture-noble';
      characterEditorState.data = { documents: { traits: {
        visibleBannerlordTraits: { valor: 2, honor: -1, mercy: 0, generosity: 1, calculating: -2 },
        courtVirtues: { compassion: 90, boldness: 10, honor: 50, loyalty: 75, responsibility: 40, courage: 85, judgment: 55 }
      } }, socialStanding: {
        activeRumors: [{ classification: 'positive', label: 'Generous host', description: 'A remembered act of kindness.', world_day: 10 },
          { classification: 'negative', label: 'Broken promise', description: 'An unresolved obligation.', world_day: 9 }],
        activeReputations: [{ classification: 'neutral', label: 'Well traveled', description: 'Known in several towns.' }]
      } };
      characterEditorState.section = 'traits';
      document.getElementById('characterEditorWorkspace').style.display = 'block';
      document.getElementById('characterEditorEmpty').style.display = 'none';
      renderCharacterEditor();
      document.getElementById('characterEditorPanel').innerHTML = renderCourtVirtues() + renderCharacterSocialStanding();
    });
    await auditStyle(`${width}-populated-character`);
    await page.locator('#characterEditorPanel').scrollIntoViewIfNeeded();
    await page.screenshot({ path: path.join(outputDirectory, `${width}-populated-character.png`), fullPage: true });
    await page.evaluate(() => {
      characterEditorState.data.socialStanding = {
        policy: 'witnessed',
        knownToCharacter: [{number: 23, label: 'Witnessed', description: 'The gate held <at dawn>.', knownDay: 17, version: 2}],
        knownToPlayer: [{number: 31, label: 'Heard report', description: 'A merchant delivered grain.', knownDay: 19, version: 1}],
        archive: [{label: 'Martial renown', day: 9, description: 'A record from before conversion.'}]
      };
      document.getElementById('characterEditorPanel').innerHTML = renderCharacterSocialStanding();
    });
    const panel = page.locator('#characterEditorPanel');
    const columns = panel.locator('.socialStandingColumn');
    assert.equal(await columns.count(), 2);
    assert.match(await columns.first().innerText(), /Accounts This Character Knows[\s\S]*#23[\s\S]*The gate held <at dawn>\./);
    assert.match(await columns.last().innerText(), /What You Have Heard About Them[\s\S]*#31[\s\S]*Heard report/);
    assert.doesNotMatch(await columns.first().innerText(), /#31/);
    assert.doesNotMatch(await columns.last().innerText(), /#23/);
    assert.equal(await panel.locator('.socialAddButton, at').count(), 0);
    assert.equal(await panel.locator('details').getAttribute('open'), null);
    await panel.locator('summary').click();
    assert.match(await panel.locator('details').innerText(), /record from before conversion/);
    await auditStyle(`${width}-witnessed-character`);
    await panel.scrollIntoViewIfNeeded();
    await page.screenshot({path: path.join(outputDirectory, `${width}-witnessed-character.png`), fullPage: true});
    await page.evaluate(() => {
      selectControlCenterTab('worldtest');
      renderWorldTest({ campaignId: 'preview', timelineId: 'main', overallStatus: 'healthy', firstObservedDay: 1, latestObservedDay: 8,
        kingdomLeaders: { status: 'warning', activeKingdoms: 2, matrix: [
          { observerId: 'a', targetId: 'b', observerName: 'Ruler A', targetName: 'Ruler B', effectiveAttitude: 75, band: 'friendly' },
          { observerId: 'b', targetId: 'a', observerName: 'Ruler B', targetName: 'Ruler A', effectiveAttitude: -65, band: 'hostile' }
        ] }, pipeline: { status: 'error', anomalies: ['Fixture failure state'] } });
    });
    await auditStyle(`${width}-populated-world`);
    await page.locator('#worldTestKingdomLeadersCard').scrollIntoViewIfNeeded();
    await page.screenshot({ path: path.join(outputDirectory, `${width}-populated-world.png`) });
    await verifyMarketObservations(page);
    await auditStyle(`${width}-local-market`);
    await page.locator('#worldTestLocalMarket').screenshot({ path: path.join(outputDirectory, `${width}-local-market.png`) });
    await page.evaluate(async () => {
      const campaigns = document.getElementById('worldTestCampaign');
      campaigns.replaceChildren(new Option('Preview', 'preview', true, true));
      document.getElementById('worldTestSubsystem').value = 'witnessed incidents';
      document.getElementById('worldTestWitnessNumber').value = '42';
      await loadWorldTestDetails();
    });
    const evidence = page.locator('#worldTestDetails details');
    assert.equal(await evidence.count(), 2);
    const beforeExpand = witnessReads.length;
    await evidence.first().locator('summary').click();
    assert.match(await evidence.first().innerText(), /judged base\s+-18/);
    assert.match(await evidence.first().innerText(), /prior credit\s+-7/);
    assert.match(await evidence.first().innerText(), /evidence weight\s+0\.75/);
    await evidence.last().locator('summary').click();
    assert.match(await evidence.last().innerText(), /Eyewitness <at court>/);
    assert.equal(await evidence.last().locator('at').count(), 0);
    assert.equal(witnessReads.length, beforeExpand);
    assert.deepEqual(witnessReads.at(-1), { method: 'GET', pageSize: '25' });
    await auditStyle(`${width}-witness-receipts`);
    await page.locator('#worldTestDetails').scrollIntoViewIfNeeded();
    await page.screenshot({ path: path.join(outputDirectory, `${width}-witness-receipts.png`) });
    await verifyRumorPolicies(page, width);
    await auditStyle(`${width}-world-test-witnessed-policy`);
  }
  await page.evaluate(() => selectControlCenterTab('general'));
  await page.locator('#host').focus();
  await auditStyle('focused-input');
  assert.equal(await page.locator('#autoOpenBrowser').isChecked(), true);
  assert.equal(await page.locator('#autoOpenBrowser').isDisabled(), true);
  const disabledColor = await page.locator('#autoOpenBrowser').evaluate(element => getComputedStyle(element).color);
  assert.equal(disabledColor, 'rgb(74, 73, 69)');
  await page.evaluate(() => selectControlCenterTab('logging'));
  const checkbox = page.locator('#enableRequestLogging');
  await checkbox.check(); assert.equal(await checkbox.isChecked(), true);
  await auditStyle('checked-checkbox');
  await checkbox.uncheck(); assert.equal(await checkbox.isChecked(), false);
  await page.evaluate(() => selectControlCenterTab('campaigns'));
  const fileControl = await page.locator('#campaignImportFile').evaluate(element => ({
    background: getComputedStyle(element, '::file-selector-button').backgroundColor,
    color: getComputedStyle(element, '::file-selector-button').color }));
  assert.deepEqual(fileControl, { background: 'rgb(26, 25, 23)', color: 'rgb(197, 189, 175)' });
  await fs.writeFile(path.join(outputDirectory, 'style-audit.json'), JSON.stringify(styleResults, null, 2));
  assert.deepEqual(styleResults.flatMap(result => result.failures.map(failure => ({ label: result.label, ...failure }))), [], 'Off-palette or legacy decoration');
  assert.deepEqual(errors, []);
  const report = { schema: 'reign-control-center-navigation-ui-v1', ok: true, isolated: true, sourceHash,
    source: path.resolve(fixtureDirectory), results, styleResults, palette, errors, interceptedRequests: requests,
    rememberedPage: true, keyboardAccess: true, unsavedDraftsPreserved: true, retiredClientRemoved: true, logPaging: true,
    localMarketObservations: { widths: [1672,1024,600], states: ['legacy','quiet','other timeline','buy','sell','recruit'], additionalReads: 0 },
    witnessedProfiles: { widths: [1672, 1024, 600], distinctObservers: true, readOnlyArchive: true },
    coverage: 'Navigation/loader dispatch and rendered empty-state matrix. Providers, campaigns and backend tool execution are outside this fixture.',
    fidelityScope: 'All Control Center CSS uses frozen palette tokens, with computed-style audits, populated renderer fixtures and control-state checks; existing logo/portrait bytes, native shells and Bannerlord adapters are unchanged.' };
  await fs.writeFile(path.join(outputDirectory, 'ui-report.json'), JSON.stringify(report, null, 2));
  console.log(JSON.stringify({ ok: true, matrixCases: results.length, report: path.resolve(outputDirectory, 'ui-report.json') }));
} finally { await browser.close(); }
