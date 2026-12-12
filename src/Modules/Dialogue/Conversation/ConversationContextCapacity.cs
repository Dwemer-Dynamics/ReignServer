using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;

namespace ReignServer
{
    internal static partial class DialogueService
    {
        private const int ConversationUnverifiedInputLimit = 48000;
        private const int ConversationCapacitySafetyReserve = 1024;
        private const int CodexConversationRuntimeReserve = 16384;
        // Scope the conversation budget to writers and their follow-up requests.
        // Background indexing, profile construction and image requests have separate contracts.
        private const int WriterWindow = 64000;
        private const int WriterMargin = 2048;
        private const string WriterEstimator = "decoded_message_lexical_v1_plus_serialized_metadata_and_framing_estimate";

        private static bool IsConversationWriter(Dictionary<string, object> payload, string requestType)
        {
            if (ReadDictionary(ReadDictionary(payload, "promptEnvelope"), "continuityPreflight") != null) return true;
            string route = (requestType ?? "").ToLowerInvariant();
            return route is "dialogue" or "social_event" or "party_chat" or "party_banter" or "npc_approach"
                or "correspondence" or "generated_wilderness_event"
                || route.Contains("continuity_repair", StringComparison.Ordinal)
                || new[] { "dialogue_", "party_chat_", "social_event_", "correspondence_", "npc_approach_" }
                    .Any(prefix => route.StartsWith(prefix, StringComparison.Ordinal) && route.Contains("repair", StringComparison.Ordinal));
        }

        // Avoid treating JSON escaping of dialogue as model text. Measure the entire
        // final request: replace each escaped string content by its decoded cost,
        // leaving role labels, schemas, tools, arrays and provider overlays charged.
        // This is deliberately reported as an estimate. Never infer a cache discount.
        private static int WriterTextEstimate(string text)
        {
            int words = 0, ascii = 0, wide = 0;
            for (int i = 0; i < text.Length;)
            {
                char c = text[i++];
                if (c > 127)
                {
                    if (c is '’' or '“' or '”' or '—' or '–' or '…') wide++;
                    else if (char.IsSurrogatePair(text, i - 1)) { wide += 4; i++; }
                    else wide += c < 2048 ? 2 : 3;
                    continue;
                }
                int start = i - 1;
                if (char.IsAsciiLetter(c))
                {
                    while (i < text.Length && char.IsAsciiLetter(text[i]))
                    {
                        if (char.IsAsciiLetterUpper(text[i]) && char.IsAsciiLetterLower(text[i - 1])) words++;
                        i++;
                    }
                    int length = i - start;
                    words += 1 + Math.Max(0, length - 4) / 5;
                    if (length >= 20) words += length / 4; // opaque IDs or encoded material
                }
                else if (char.IsAsciiDigit(c))
                {
                    while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                    words += (i - start + 2) / 3;
                }
                else if (c == ' ')
                {
                    while (i < text.Length && text[i] == ' ') i++;
                    words += (i - start) / 4;
                }
                else
                {
                    if (i < text.Length && char.IsPunctuation(c) && char.IsPunctuation(text[i])) i++;
                    words++;
                }
                ascii += i - start;
            }
            return wide + Math.Max(words, (ascii + 3) / 4);
        }

        private static int WriterRequestEstimate(Dictionary<string, object> body, string serialized = null)
        {
            int remaining = (serialized ?? Json.Serialize(body)).Length;
            int tokens = 128;
            foreach (var message in ReadDictionaryList(body, "messages"))
            {
                tokens += 8;
                if (message.TryGetValue("content", out object value) && value is string text)
                {
                    remaining -= Json.Serialize(text).Length;
                    tokens += WriterTextEstimate(text);
                }
            }
            return tokens + Math.Max(0, (remaining + 2) / 3);
        }

        private static int CompactOutputReserve(string route, int requested, Dictionary<string, object> settings)
        {
            // Only the automatic structured-writer floor can be adapted. Keep explicit
            // larger allowances, small routes, correspondence and repair budgets intact.
            if (requested != 16000 || route is not ("dialogue" or "social_event" or "party_chat" or "npc_approach")) return requested;
            return Math.Min(requested, Math.Max(ReadInt(settings, "maxTokens", 900),
                route is "social_event" or "party_chat" ? 6144 : 8192));
        }

        internal static void ReserveConversationReply(Dictionary<string, object> settings,
            Dictionary<string, object> payload, Dictionary<string, object> body)
        {
            string route = ReadString(payload, "requestType", "");
            int output = PositiveCapacityInteger(body, "max_tokens");
            int compact = CompactOutputReserve(route, output, settings);
            var prepared = ReadDictionary(ReadDictionary(payload, "promptEnvelope"), "continuityPreflight");
            if (prepared == null || compact >= output || ReadDictionary(payload, "extra")?.ContainsKey("max_tokens") == true) return;
            int provider = ReadInt(prepared, "verifiedContextTokens", 0);
            int window = provider > 0 ? Math.Min(provider, WriterWindow) : WriterWindow;
            int ceiling = ReadInt(prepared, "maxOutputTokens", 0);
            if ((long)WriterRequestEstimate(body) + output + WriterMargin + ReadInt(prepared, "runtimeReserve", 0) < window
                && (ceiling == 0 || ceiling >= output)) return;
            body["max_tokens"] = compact;
        }

        private static Dictionary<string, object> WriterCapacity(Dictionary<string, object> policy)
        {
            int provider = ReadInt(policy, "verifiedContextTokens", 0);
            int window = provider > 0 ? Math.Min(WriterWindow, provider) : WriterWindow;
            long remaining = (long)window - ReadInt(policy, "outputReserve", 0) - WriterMargin - ReadInt(policy, "runtimeReserve", 0);
            policy["inputAllowance"] = (int)Math.Max(0, Math.Min(remaining, ReadInt(policy, "inputAllowance", 0)));
            policy["safetyReserve"] = WriterMargin;
            policy["writerWindow"] = window;
            return policy;
        }
        internal static bool ConversationProviderPreflightAllowsDispatch(Dictionary<string, object> preflight) =>
            preflight == null || ReadBool(preflight, "requiredSourceCoverageComplete", false)
                && (!preflight.ContainsKey("writerWindow") || ReadBool(preflight, "fits", false));
        internal static readonly AsyncLocal<string> CodexCapacityMetadataOverride = new AsyncLocal<string>();
        private static readonly object CodexCapacityMetadataGate = new object();
        private static string CodexCapacityRefreshHome = "";
        private static DateTimeOffset CodexCapacityRefreshAfter;
        private const string NanoConversationModelsUrl = "https://nano-gpt.com/api/v1/models?detailed=true";
        private static readonly HttpClient ConversationCapacityHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(5),
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };
        private static readonly ConversationCapacityCatalog ConversationModelCapacities =
            new ConversationCapacityCatalog(FetchConversationModelCatalog, () => DateTimeOffset.UtcNow);

        // The source is public metadata only: no credentials, prompts or generation.
        // Verification fixtures always inject metadata; production discovery is disabled
        // inside the Verification Lab's isolated campaign scope.
        private static string FetchConversationModelCatalog()
        {
            if (!string.IsNullOrWhiteSpace(Program.CampaignsRootOverride.Value)
                || Environment.GetEnvironmentVariable("REIGN_VALIDATION_MODE") == "1") return null;
            return ConversationCapacityHttp.GetStringAsync(NanoConversationModelsUrl).GetAwaiter().GetResult();
        }

        private static int PositiveCapacityInteger(Dictionary<string, object> source, string key)
        {
            return int.TryParse(ReadString(source, key, ""), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                && value > 0 ? value : 0;
        }

        private static Dictionary<string, object> ParseCodexCapacityCertificate(string json, string model, DateTimeOffset now)
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > 8 * 1024 * 1024) return null;
            Dictionary<string, object> metadata;
            try { metadata = Json.Deserialize<Dictionary<string, object>>(json); }
            catch (System.Text.Json.JsonException) { return null; }
            if (!DateTimeOffset.TryParse(ReadString(metadata, "fetched_at", ""), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var fetched) || fetched > now.AddMinutes(5) || fetched.AddHours(6) <= now
                || string.IsNullOrWhiteSpace(ReadString(metadata, "client_version", ""))) return null;
            var matches = ReadDictionaryList(metadata, "models").Where(row => ReadString(row, "slug", "") == model).ToList();
            if (matches.Count != 1) return null;
            var row = matches[0];
            int reported = PositiveCapacityInteger(row, "context_window");
            int percent = row.ContainsKey("effective_context_window_percent") ? PositiveCapacityInteger(row, "effective_context_window_percent") : 95;
            if (reported == 0 || percent < 1 || percent > 100) return null;
            int effective = (int)((long)reported * percent / 100);
            var capacity = TestDict("model", model, "contextTokens", effective, "reportedContextTokens", reported,
                "effectiveContextPercent", percent, "clientVersion", ReadString(metadata, "client_version", ""));
            capacity["endpoint"] = "codex-app-server://local";
            capacity["source"] = "codex-runtime:models_cache.json";
            capacity["sourceHash"] = PromptHash(CanonicalJson(capacity));
            capacity["validUntilUtc"] = fetched.AddHours(6).ToString("o");
            capacity["runtimeManagedContext"] = true;
            return capacity;
        }

        private static Dictionary<string, object> ReadCodexCapacityCertificate(Dictionary<string, object> settings, string model)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (CodexCapacityMetadataOverride.Value != null)
                return ParseCodexCapacityCertificate(CodexCapacityMetadataOverride.Value, model, now);
            // Isolated verification must never read the signed-in user's model cache,
            // start their runtime, or discover models. Fixtures inject public metadata.
            if (!string.IsNullOrWhiteSpace(Program.CampaignsRootOverride.Value)
                || Environment.GetEnvironmentVariable("REIGN_VALIDATION_MODE") == "1") return null;
            string home = ReadString(settings, "codexHome", "").Trim();
            if (home.Length == 0) home = Environment.GetEnvironmentVariable("CODEX_HOME") ?? "";
            if (home.Length == 0) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            string path = Path.Combine(home, "models_cache.json");
            string ReadMetadata()
            {
                try { return new FileInfo(path) is { Exists: true, Length: > 0 and <= 8388608 } ? File.ReadAllText(path) : null; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return null; }
            }
            lock (CodexCapacityMetadataGate)
            {
                var certificate = ParseCodexCapacityCertificate(ReadMetadata(), model, now);
                if (certificate != null) return certificate;
                if (CodexCapacityRefreshHome == home && now < CodexCapacityRefreshAfter) return null;
                CodexCapacityRefreshHome = home;
                CodexCapacityRefreshAfter = now.AddSeconds(30);
                // A cold/expired cache needs metadata discovery before the very first
                // large prompt. This bounded RPC never starts an inference turn.
                try
                {
                    LlmProviderService.EnsureCodexAppServer(settings);
                    LlmProviderService.CodexRpc("model/list", TestDict("includeHidden", true), Math.Min(15000, LlmProviderService.CodexRpcTimeout(settings)));
                }
                catch (Exception ex) { OperationsService.LogOperational("codex.capacity_discovery_unavailable", TestDict("error", DialogueService.LimitText(ex.Message, 300))); }
                return ParseCodexCapacityCertificate(ReadMetadata(), model, DateTimeOffset.UtcNow);
            }
        }

        internal sealed class ConversationCapacityCatalog
        {
            private readonly object gate = new object();
            private readonly Func<string> fetch;
            private readonly Func<DateTimeOffset> clock;
            private Dictionary<string, Dictionary<string, object>> certificates = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            private DateTimeOffset refreshAfter = DateTimeOffset.MinValue;

            internal ConversationCapacityCatalog(Func<string> fetch, Func<DateTimeOffset> clock)
            {
                this.fetch = fetch;
                this.clock = clock;
            }

            internal Dictionary<string, object> Read(string model)
            {
                lock (gate)
                {
                    DateTimeOffset now = clock();
                    if (now >= refreshAfter)
                    {
                        // Discard expired metadata even if refresh fails. A short negative
                        // cache bounds retries by concurrent speakers during an outage.
                        certificates = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
                        refreshAfter = now.AddSeconds(30);
                        try
                        {
                            string json = fetch();
                            if (string.IsNullOrWhiteSpace(json)) return null;
                            var catalog = Json.Deserialize<Dictionary<string, object>>(json);
                            var rows = ReadDictionaryList(catalog, "data");
                            if (rows.Count == 0) return null;
                            string hash = PromptHash(json);
                            DateTimeOffset validUntil = now.AddHours(6);
                            foreach (var group in rows.GroupBy(row => ReadString(row, "id", ""), StringComparer.Ordinal))
                            {
                                if (string.IsNullOrWhiteSpace(group.Key) || group.Count() != 1) continue;
                                var row = group.Single();
                                int context = PositiveCapacityInteger(row, "context_length");
                                int output = PositiveCapacityInteger(row, "max_output_tokens");
                                if (context == 0 || output == 0 || output > context) continue;
                                certificates[group.Key] = new Dictionary<string, object>
                                {
                                    ["endpoint"] = PortraitsService.NanoGptChatCompletionsUrl, ["model"] = group.Key,
                                    ["contextTokens"] = context, ["maxOutputTokens"] = output,
                                    ["source"] = NanoConversationModelsUrl, ["sourceHash"] = hash,
                                    ["checkedAtUtc"] = now.ToString("o"), ["validUntilUtc"] = validUntil.ToString("o")
                                };
                            }
                            refreshAfter = validUntil;
                        }
                        catch (Exception ex) when (ex is HttpRequestException || ex is System.Threading.Tasks.TaskCanceledException
                            || ex is System.Text.Json.JsonException || ex is ArgumentException || ex is InvalidOperationException)
                        {
                            // Unknown capacity retains the conservative allowance.
                        }
                    }
                    return certificates.TryGetValue(model ?? "", out var certificate)
                        ? new Dictionary<string, object>(certificate) : null;
                }
            }
        }

        private static Dictionary<string, object> ConversationCapacityRouting(Dictionary<string, object> body)
        {
            var routing = new Dictionary<string, object>();
            foreach (string key in new[] { "provider", "routing", "stickyprovider", "stickyProvider", "models", "route" })
                if (body != null && body.ContainsKey(key)) routing[key] = body[key];
            return routing;
        }

        private static int SelectConversationInputStep(int estimate) =>
            estimate <= 32000 ? 32000 : estimate <= 48000 ? 48000 :
                (int)Math.Min(int.MaxValue / 3, ((long)estimate + 7999) / 8000 * 8000);

        internal static bool NeedsContinuityProviderPreflight(Dictionary<string, object> settings,
            Dictionary<string, object> payload, string requestType, bool codexSubscription) =>
            IsConversationWriter(payload, requestType) || codexSubscription || settings?.ContainsKey("conversationInputTokenLimit") == true
                || ReadDictionary(ReadDictionary(payload, "promptEnvelope"), "continuityPreflight") != null
                || (requestType ?? "").IndexOf("continuity_repair", StringComparison.OrdinalIgnoreCase) >= 0;

        internal static int ConversationPromptHardCharacterLimit(Dictionary<string, object> settings,
            Dictionary<string, object> preflight)
        {
            int configured = ReadInt(settings, "promptHardCharacterLimit", 240000);
            // The legacy character limit is a fallback, not a second model capacity.
            // Expansion is allowed only after the actual serialized request passed
            // exact-route, output, byte-bound and required-content validation.
            if (!ReadBool(preflight, "capacityVerified", false) || !ReadBool(preflight, "fits", false)) return configured;
            if (ReadBool(preflight, "runtimeManagedContext", false))
                return (int)Math.Min(int.MaxValue, Math.Max(configured, (long)ReadInt(preflight, "inputAllowance", 0) * 3));
            long available = (long)ReadInt(preflight, "verifiedContextTokens", 0)
                - ReadInt(preflight, "outputReserve", 0) - ReadInt(preflight, "safetyReserve", ConversationCapacitySafetyReserve) - 128;
            return (int)Math.Min(int.MaxValue, Math.Max(configured, available));
        }

        private static Dictionary<string, object> ResolveConversationCapacity(Dictionary<string, object> settings,
            Dictionary<string, object> body, string endpoint, string model, ConversationCapacityCatalog catalog = null)
        {
            var routing = ConversationCapacityRouting(body);
            string provider = LlmProviderService.NormalizeLlmProvider(ReadString(settings, "llmProvider", ""));
            string routeKey = provider + ":" + model + ":" + PromptHash(endpoint + "|" + CanonicalJson(routing)).Substring(0, 20);
            var certificate = ReadDictionary(ReadDictionary(settings, "verifiedConversationContextWindows"), routeKey);
            // An explicit certificate remains authoritative, including expiry. Public
            // model metadata describes only this provider's default exact model route.
            if (certificate == null && provider == LlmProviderService.NanoGptProvider && endpoint == PortraitsService.NanoGptChatCompletionsUrl
                && routing.Count == 0 && !string.IsNullOrWhiteSpace(model) && !model.Contains(':'))
                certificate = (catalog ?? ConversationModelCapacities).Read(model);
            if (certificate == null && provider == LlmProviderService.CodexSubscriptionProvider && endpoint == "codex-app-server://local"
                && routing.Count == 0 && !string.IsNullOrWhiteSpace(model)) certificate = ReadCodexCapacityCertificate(settings, model);
            bool verified = certificate != null && ReadString(certificate, "endpoint", "") == endpoint
                && ReadString(certificate, "model", "") == model && !string.IsNullOrWhiteSpace(ReadString(certificate, "source", ""))
                && DateTimeOffset.TryParse(ReadString(certificate, "validUntilUtc", ""), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var expiry) && expiry > DateTimeOffset.UtcNow;
            int context = verified ? PositiveCapacityInteger(certificate, "contextTokens") : 0;
            verified = verified && context > 0;
            int output = PositiveCapacityInteger(body, "max_tokens");
            bool runtimeManaged = verified && provider == LlmProviderService.CodexSubscriptionProvider && endpoint == "codex-app-server://local";
            int runtimeReserve = runtimeManaged ? CodexConversationRuntimeReserve : 0;
            int maxOutput = verified ? PositiveCapacityInteger(certificate, "maxOutputTokens") : 0;
            int allowance = verified
                ? (int)Math.Min(int.MaxValue / 3, Math.Max(0L, (long)context - output - ConversationCapacitySafetyReserve - runtimeReserve))
                : ConversationUnverifiedInputLimit;
            // The user's operating budget is independent of the model window.
            // All builders, retries and final serialized preflights share this
            // policy, including optional graph evidence and provider adapters.
            int configuredInputLimit = 0;
            if (settings != null && settings.ContainsKey("conversationInputTokenLimit"))
            {
                configuredInputLimit = PositiveCapacityInteger(settings, "conversationInputTokenLimit");
                if (configuredInputLimit == 0 || configuredInputLimit > 1000000)
                    throw new InvalidOperationException("conversationInputTokenLimit must be a positive integer no greater than 1000000.");
                allowance = Math.Min(allowance, configuredInputLimit);
            }
            return new Dictionary<string, object>
            {
                ["routeKey"] = routeKey, ["capacityVerified"] = verified, ["verifiedContextTokens"] = verified ? context : 0,
                ["inputAllowance"] = allowance, ["outputReserve"] = output, ["safetyReserve"] = ConversationCapacitySafetyReserve,
                ["configuredInputTokenLimit"] = configuredInputLimit,
                ["runtimeManagedContext"] = runtimeManaged, ["runtimeReserve"] = runtimeReserve,
                ["outputFits"] = output > 0 && (!verified || maxOutput == 0 || output <= maxOutput),
                ["maxOutputTokens"] = maxOutput, ["capacitySource"] = verified ? ReadString(certificate, "source", "") : "",
                ["capacitySourceHash"] = verified ? ReadString(certificate, "sourceHash", "") : "",
                ["capacityValidUntilUtc"] = verified ? ReadString(certificate, "validUntilUtc", "") : ""
            };
        }

        // Dialogue/event builders use the same model, endpoint and adapters as their
        // server-owned LLM request. Final preflight independently rechecks the actual
        // body, so later overrides or metadata expiry can never inherit permission.
        private static Dictionary<string, object> ResolveConversationPromptCapacity(Dictionary<string, object> payload,
            string requestType, Dictionary<string, object> settings = null, ConversationCapacityCatalog catalog = null)
        {
            settings = settings ?? SettingsService.LoadSettings();
            string model = ActionPipelineService.ModelForRequest(settings, requestType);
            string endpoint = LlmProviderService.UsesCodexSubscription(settings) ? "codex-app-server://local" : LlmProviderService.LlmApiUrl(settings);
            int output = ReadInt(payload, "continuityOutputReserve", requestType == "social_event"
                ? DialogueService.StructuredEventResponseMaxTokens(settings) : DialogueService.StructuredDialogueResponseMaxTokens(settings));
            if (requestType == "correspondence") output = ReadInt(payload, "continuityOutputReserve", 2400);
            if (payload?.ContainsKey("continuityOutputReserve") != true) output = CompactOutputReserve(requestType, output, settings);
            var request = new Dictionary<string, object> { ["maxTokens"] = output, ["requestType"] = requestType };
            var body = LlmProviderService.BuildChatRequestBody(settings, request, new List<Dictionary<string, object>>(), model);
            ConfigurePromptCacheRouting(settings, request, body, endpoint, model, requestType);
            ConfigureReasoningRouting(settings, request, body, endpoint, model, requestType);
            return WriterCapacity(ResolveConversationCapacity(settings, body, endpoint, ReadString(body, "model", model), catalog));
        }
    }
}
