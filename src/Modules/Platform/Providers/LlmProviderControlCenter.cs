namespace ReignServer
{
    internal static partial class LlmProviderService
    {
        internal static string ChatProviderKeysHtml() => @"
        <p id='chatProviderHint' class='hint'></p>
        <h3>Provider Keys</h3>
        <p class='hint'>Reign uses the provider keys saved in DwemerDistro Global API Keys. OpenRouter chat and image profiles share one key.</p>
        <div id='nanoGptApiKey' data-key-slot='NanoGPT Chat Key'></div>
        <div id='openRouterApiKey' data-key-slot='OpenRouter Key'></div>
        <div id='ploofyApiKey' data-key-slot='Ploofy Key'></div>
        <p id='ploofyLinks' class='hint' hidden><a href='https://ploofy.ai/portal?join=1' target='_blank' rel='noopener noreferrer'>Get a Ploofy key</a> · <a href='https://ploofy.ai/guides/api/' target='_blank' rel='noopener noreferrer'>Ploofy setup and limits</a></p>
        <div id='ollamaCloudApiKey' data-key-slot='Ollama Cloud Key'></div>
        <p id='ollamaCloudLinks' class='hint' hidden><a href='https://ollama.com/settings/keys' target='_blank' rel='noopener noreferrer'>Create an Ollama API key</a> · <a href='https://ollama.com/search?c=cloud' target='_blank' rel='noopener noreferrer'>Browse cloud models</a></p>";

        internal static string ChatProviderScript() => @"
    const chatModelKeys = ['dialogueModel','characterConstructionModel','diplomacyModel','eventsModel','fastModel',
      'memoryModel','relationshipModel','correspondenceModel','strategyModel','actionPlannerModel','actionRouterModel'];
    let chatModelProfiles = {}, displayedChatProvider = '', lastCodexModels = [];
    function captureChatModels() {
      if (!displayedChatProvider) return;
      chatModelProfiles[displayedChatProvider] = Object.fromEntries(chatModelKeys.map(id => [id, document.getElementById(id)?.value || '']));
    }
    function changeChatProvider() {
      if (typeof codexPerformanceCaptureBeforeProviderChange === 'function') codexPerformanceCaptureBeforeProviderChange();
      captureChatModels();
      const provider = document.getElementById('llmProvider').value;
      const profile = chatModelProfiles[provider] || {};
      chatModelKeys.forEach(id => { const el = document.getElementById(id); if (el) el.value = profile[id] ?? ''; });
      displayedChatProvider = provider;
      updateLlmProviderUi();
      document.getElementById('status').textContent = 'Provider selected; save settings to apply';
    }
    function updateLlmProviderUi() {
      const provider = document.getElementById('llmProvider')?.value || 'openai_compatible';
      const compatible = document.getElementById('openAiCompatibleSettings');
      const subscription = document.getElementById('codexSubscriptionSettings');
      const lookup = document.getElementById('codexLookupSettings');
      if (lookup) lookup.hidden = provider !== 'codex_subscription';
      if (compatible) compatible.style.display = provider === 'openai_compatible' ? 'block' : 'none';
      if (subscription) subscription.style.display = provider === 'codex_subscription' ? 'block' : 'none';
      document.getElementById('ploofyLinks').hidden = provider !== 'ploofy';
      document.getElementById('temperature').disabled = provider === 'ploofy';
      document.getElementById('ollamaCloudLinks').hidden = provider !== 'ollama_cloud';
      const probe = document.getElementById('promptCacheProbeButton');
      if (probe) { probe.disabled = provider !== 'nanogpt'; probe.title = 'This GLM diagnostic requires saved NanoGPT settings.'; }
      const hints = {
        nanogpt: 'NanoGPT uses its global key and saved model selections.',
        openrouter: 'OpenRouter uses its global key and saved model selections. Use full model IDs, such as openai/gpt-5.5. Usage is billed by OpenRouter.',
        ploofy: 'Save a Ploofy key in DwemerDistro Global API Keys at https://ploofy.ai:443. In Models, choose a lowercase ID your key can access. Swift is the default. Ploofy manages temperature. Check your account for usage limits.',
        ollama_cloud: 'Ollama Cloud uses your global Ollama Cloud key (a custom OpenAI key for https://ollama.com). No local installation is needed. Enter exact cloud model IDs in Models, such as gemma4:31b. Usage follows your Ollama plan. Thinking support varies by model; some models cannot disable it.',
        openai_compatible: 'Custom endpoints use the API URL below and the global key saved for that endpoint.',
        codex_subscription: 'Codex uses your ChatGPT sign-in and its own saved model selections.'
      };
      document.getElementById('chatProviderHint').textContent = hints[provider] || '';
      if (typeof codexPerformanceApplyProvider === 'function') codexPerformanceApplyProvider(provider);
      if (typeof updateReasoningPolicyHint === 'function') updateReasoningPolicyHint();
      const label = document.getElementById('modelProviderLabel');
      if (label) label.textContent = 'Model selections for ' + ({nanogpt:'NanoGPT',openrouter:'OpenRouter',ollama_cloud:'Ollama Cloud',ploofy:'Ploofy',openai_compatible:'Custom API',codex_subscription:'ChatGPT Codex'}[provider] || provider);
      const options = document.getElementById('llmModelOptions');
      if (options && provider !== 'codex_subscription') options.innerHTML = provider === 'openrouter'
        ? '<option value=\'openai/gpt-5.5\'></option><option value=\'openai/gpt-5.6-terra\'></option><option value=\'~openai/gpt-latest\'></option>'
        : provider === 'ploofy' ? ['swift','sage','novelist','bard'].map(id => '<option value=' + id + '></option>').join('')
        : provider === 'ollama_cloud' ? '<option value=\'gemma4:31b\'></option>' : '';
      if (provider === 'codex_subscription') {
        renderCodexModels(lastCodexModels);
        if (!lastCodexModels.length) void refreshCodexModels();
      }
    }
";
    }
}
