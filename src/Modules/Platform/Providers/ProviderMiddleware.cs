using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.IO;
using System.Net;
using System.Text;

namespace ReignServer
{
    internal static partial class LlmProviderService
    {
        internal const string ProviderQueueTimeoutCode = "provider_queue_timeout";

        private sealed class ProviderQueueTimeoutException : TimeoutException
        {
            internal ProviderQueueTimeoutException() : base("Provider priority queue timed out.") { }
        }

        internal sealed class ProviderState
        {
            public readonly object Gate = new object();
            public int MaxConcurrency { get; private set; }
            public int ActiveCount;
            public int WaitingInteractive;
            public int WaitingBackground;
            public int ConsecutiveFailures;
            public DateTime CircuitOpenUntilUtc;
            public long Requests;
            public long Successes;
            public long Failures;
            public long CacheHits;
            public long TotalDurationMs;
            public string LastError = "";
            public ProviderState(int concurrency) { MaxConcurrency = concurrency; }

            public void SetConcurrencyLimit(int concurrency)
            {
                lock (Gate)
                {
                    bool increased = concurrency > MaxConcurrency;
                    MaxConcurrency = concurrency;
                    if (increased) Monitor.PulseAll(Gate);
                }
            }
        }

        private sealed class ProviderCachedResponse { public string Response; public DateTime ExpiresUtc; }
        internal static readonly object ProviderMiddlewareLock = new object();
        private static int? _settingsProviderConcurrency;
        private static readonly Dictionary<string, ProviderState> ProviderStates = new Dictionary<string, ProviderState>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ProviderCachedResponse> ProviderResponses = new Dictionary<string, ProviderCachedResponse>(StringComparer.Ordinal);

        internal static string ProviderPostJson(string apiUrl, string apiKey, string requestJson, Dictionary<string, object> settings,
            Dictionary<string, object> diagnostics, string correlationId, string requestType, string model,
            Action<string> contentDelta = null, Func<bool> canceled = null)
            => ProviderPostJsonCore(apiUrl, requestJson, settings, diagnostics, correlationId, requestType, model, canceled,
                key => contentDelta != null ? PostStreamingProviderJson(apiUrl, apiKey, requestJson, settings, contentDelta, canceled)
                    : PostJsonToLlmWithTransientRetry(apiUrl, apiKey, requestJson, settings, diagnostics,
                        correlationId, requestType, model, key), contentDelta?.Target is NanoDialogueStream);

        private static bool CanCacheDialogueResponse(string response, Dictionary<string, object> settings)
        {
            // Cache admission must never turn a completed transport into a retry or a circuit failure.
            try
            {
                string content = DialogueService.SanitizeReasoningContent(ExtractAssistantContent(TryParseStrictJsonObject(response)));
                if (string.IsNullOrWhiteSpace(content)) return false;
                bool ollama = NormalizeLlmProvider(ReadString(settings, "llmProvider", "")) == OllamaCloudProvider;
                var result = CheckConversationProviderResult(TestDict("ok", true, "content", content), "dialogue", ollama);
                return ReadBool(result, "ok", false) && DialogueService.HasCacheableDialogueReply(result);
            }
            catch (Exception) { return false; }
        }

        private static string ProviderPostJsonCore(string apiUrl, string requestJson, Dictionary<string, object> settings,
            Dictionary<string, object> diagnostics, string correlationId, string requestType, string model,
            Func<bool> canceled, Func<string, string> send, bool foregroundDialogue = false)
        {
            string providerKey = ActionPipelineService.NormalizeLookup(apiUrl) + "|" + ActionPipelineService.NormalizeLookup(model);
            string responseKey = DialogueService.PromptHash(providerKey + "|" + (correlationId ?? "") + "|" + requestJson);
            bool dialogue = foregroundDialogue || string.Equals(requestType?.Trim(), "dialogue", StringComparison.OrdinalIgnoreCase);
            // Isolate local dialogue entries from other callers without changing the provider's wire key.
            string cacheKey = dialogue ? "dialogue|" + responseKey : responseKey;
            ProviderState state;
            lock (ProviderMiddlewareLock)
            {
                PruneProviderResponseCacheLocked();
                if (ProviderResponses.TryGetValue(cacheKey, out ProviderCachedResponse cached) && cached.ExpiresUtc > DateTime.UtcNow)
                {
                    state = GetProviderStateLocked(providerKey, settings);
                    state.CacheHits++;
                    if (diagnostics != null) { diagnostics["idempotencyCacheHit"] = true; RecordProviderTimings(diagnostics, 0, 0, "cache_hit"); }
                    return cached.Response;
                }
                state = GetProviderStateLocked(providerKey, settings);
                if (state.CircuitOpenUntilUtc > DateTime.UtcNow)
                    throw new InvalidOperationException("Provider circuit is open until " + state.CircuitOpenUntilUtc.ToString("o") + ". Last error: " + state.LastError);
            }

            int queueTimeout = Math.Max(1000, ReadInt(settings, "providerQueueTimeoutMs", 30000));
            Stopwatch timer = Stopwatch.StartNew();
            bool interactive = ProviderRequestIsInteractive(requestType);
            if (!AcquireProviderSlot(state, interactive, queueTimeout))
            {
                RecordProviderTimings(diagnostics, timer.ElapsedMilliseconds, 0, "queue_timeout");
                throw new ProviderQueueTimeoutException();
            }
            long queueMs = timer.ElapsedMilliseconds;
            var callTimer = Stopwatch.StartNew();
            try
            {
                lock (ProviderMiddlewareLock) state.Requests++;
                if (canceled?.Invoke() == true) throw new OperationCanceledException();
                string response = send(responseKey);
                timer.Stop();
                // Never publish an unusable answer. A late failure cannot evict a concurrent valid one.
                bool cacheable = !dialogue || CanCacheDialogueResponse(response, settings);
                lock (ProviderMiddlewareLock)
                {
                    state.Successes++; state.ConsecutiveFailures = 0; state.CircuitOpenUntilUtc = DateTime.MinValue; state.TotalDurationMs += timer.ElapsedMilliseconds;
                    if (cacheable) ProviderResponses[cacheKey] = new ProviderCachedResponse { Response = response, ExpiresUtc = DateTime.UtcNow.AddMinutes(10) };
                }
                if (diagnostics != null)
                {
                    RecordProviderTimings(diagnostics, queueMs, callTimer.ElapsedMilliseconds, "completed");
                    diagnostics["idempotencyKey"] = responseKey.Substring(0, 16);
                }
                return response;
            }
            catch (Exception) when (canceled?.Invoke() == true)
            {
                timer.Stop();
                RecordProviderTimings(diagnostics, queueMs, callTimer.ElapsedMilliseconds, "canceled");
                // Ending an automatic exchange is expected lifecycle cleanup.
                // It must not trip the model's shared provider failure circuit.
                throw new OperationCanceledException();
            }
            catch (Exception ex)
            {
                timer.Stop();
                RecordProviderTimings(diagnostics, queueMs, callTimer.ElapsedMilliseconds, "failed");
                lock (ProviderMiddlewareLock)
                {
                    state.Failures++; state.ConsecutiveFailures++; state.TotalDurationMs += timer.ElapsedMilliseconds; state.LastError = DialogueService.LimitText(ex.Message, 800);
                    int threshold = Math.Max(2, ReadInt(settings, "providerCircuitFailureThreshold", 4));
                    if (state.ConsecutiveFailures >= threshold)
                        state.CircuitOpenUntilUtc = DateTime.UtcNow.AddSeconds(Math.Max(5, ReadInt(settings, "providerCircuitBreakSeconds", 30)));
                }
                throw;
            }
            finally { ReleaseProviderSlot(state); }
        }

        internal static bool ProviderRequestIsInteractive(string requestType)
        {
            // Purpose identifiers are machine keys. Natural-language lookup
            // normalization removes underscores and would demote group/helper
            // calls to background priority.
            string value = (requestType ?? "").Trim().ToLowerInvariant();
            if (value == "character_construction" && CharactersService.CurrentTownProfileWork?.Foreground == true) return true;
            return value == "dialogue" || value == "social_event" || value == "party_chat"
                || value == "generated_wilderness_event" || value == "correspondence";
        }

        // Streaming uses the same provider slots, circuit, diagnostics and credentials
        // as complete responses. Endpoints returning ordinary JSON fall back in-place,
        // with no second paid request. Reasoning deltas never enter the spoken stream. Destination validation and the
        // no-credentialed-redirect rule are shared with PostJsonToLlm (CreateProviderRequest / ProviderRedirectError), so
        // a 3xx is a failure here too and can never become the JSON fallback reply.
        private static string PostStreamingProviderJson(string url, string key, string json, Dictionary<string, object> settings,
            Action<string> delta, Func<bool> canceled)
        {
            bool ploofy = url == PloofyChatUrl && UsesPloofy(settings);
            var foreground = delta.Target as NanoDialogueStream;
            var request = CreateProviderRequest(url, key, settings, "text/event-stream, application/json");
            foreground?.Start();
            Program.ProviderTestGuard.BeforeDispatch("streaming_text");
            using var attempt = ConversationResponseService.BeginDiagnosticAttempt(url, json, key);
            using var cancelTimer = new Timer(_ => { if (canceled?.Invoke() == true) request.Abort(); }, null, 200, 200);
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json); request.ContentLength = bytes.Length;
                using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                using var response = (HttpWebResponse)request.GetResponse();
                string redirectError = ProviderRedirectError(response);
                if (redirectError != null)
                {
                    attempt.End("failed", redirectError, TestDict("httpStatus", (int)response.StatusCode, "error", redirectError));
                    throw new InvalidOperationException(redirectError);
                }
                using var reader = new StreamReader(response.GetResponseStream() ?? Stream.Null,
                    foreground == null ? Encoding.UTF8 : new UTF8Encoding(false, true), foreground == null);
                if ((response.ContentType ?? "").IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    string body = foreground == null ? reader.ReadToEnd() : foreground.ReadComplete(reader, canceled);
                    if (ploofy) ValidatePloofyReply(body);
                    attempt.End("received", "Complete JSON fallback for streaming request.", TestDict("httpStatus", (int)response.StatusCode, "responseBody", body));
                    return body;
                }
                string bodyJson = foreground == null ? ReadProviderStream(reader, delta, canceled, ploofy)
                    : foreground.Read(reader, canceled);
                if (ploofy) ValidatePloofyReply(bodyJson);
                attempt.End("received", "Streamed assistant content captured before acceptance.", TestDict("httpStatus", (int)response.StatusCode, "responseBody", bodyJson));
                return bodyJson;
            }
            catch (PloofyException failure)
            {
                attempt.End("failed", failure.Message, TestDict("errorCode", failure.Code));
                throw;
            }
            catch (WebException ex)
            {
                if (canceled?.Invoke() == true) throw new OperationCanceledException("Banter was interrupted.", ex);
                string redirectError = ProviderRedirectError(ex.Response);
                if (redirectError != null)
                {
                    attempt.End("failed", redirectError, TestDict("httpStatus", (int)((HttpWebResponse)ex.Response).StatusCode,
                        "error", redirectError, "transportStatus", ex.Status.ToString()));
                    ex.Response.Dispose();
                    throw new InvalidOperationException(redirectError, ex);
                }
                if (ploofy)
                {
                    var failure = PloofyTransportFailure(ex);
                    attempt.End("failed", failure.Message, TestDict("errorCode", failure.Code));
                    throw failure;
                }
                string body = ""; if (ex.Response != null) { using var reader = new StreamReader(ex.Response.GetResponseStream() ?? Stream.Null); body = reader.ReadToEnd(); }
                attempt.End("failed", ex.Message, TestDict("responseBody", body, "transportStatus", ex.Status.ToString()));
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(body) ? ex.Message : body, ex);
            }
        }

        private static string ReadProviderStream(TextReader reader, Action<string> delta, Func<bool> canceled, bool ploofy)
        {
            var text = new StringBuilder(); var usage = TestDict(); string finish = "";
            var eventData = new StringBuilder(); bool done = false;
            void Dispatch()
            {
                string data = eventData.ToString().Trim(); eventData.Clear();
                if (data.Length == 0) return;
                if (data == "[DONE]") { done = true; return; }
                var raw = TryParseJsonObject(data);
                if (ploofy && (raw == null || raw.GetValueOrDefault("error") != null))
                    throw new PloofyException("ploofy_stream_error", "Ploofy returned a streaming error.");
                if (raw == null) return;
                var suppliedUsage = ReadDictionary(raw, "usage"); if (suppliedUsage != null) usage = suppliedUsage;
                var choice = ReadDictionaryList(raw, "choices").FirstOrDefault();
                var change = ReadDictionary(choice, "delta");
                if (ploofy && change?.GetValueOrDefault("content") is not (null or string))
                    throw new PloofyException("ploofy_stream_error", "Ploofy returned a non-text stream.");
                string fragment = ReadString(change, "content", "");
                finish = FirstNonEmpty(ReadString(choice, "finish_reason", ""), finish);
                if (fragment.Length > 0) { text.Append(fragment); if (text.Length > 200000) throw new InvalidOperationException("Banter stream exceeded its bounded output."); delta(fragment); }
            }
            string line;
            while ((!ploofy || !done) && (line = reader.ReadLine()) != null)
            {
                if (canceled?.Invoke() == true) throw new OperationCanceledException();
                if (line.Length == 0) Dispatch();
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (eventData.Length > 0) eventData.Append('\n');
                    eventData.Append(line.Substring(5).TrimStart());
                    if (ploofy && eventData.Length > 200000)
                        throw new PloofyException("ploofy_stream_error", "Ploofy returned an oversized stream event.");
                }
            }
            Dispatch();
            if (ploofy && !done)
                throw new PloofyException("ploofy_incomplete_stream", "Ploofy disconnected before the reply was complete.");
            return Json.Serialize(TestDict("choices", new[] { TestDict("message", TestDict("content", text.ToString()), "finish_reason", finish) }, "usage", usage));
        }

        private static void RecordProviderTimings(Dictionary<string, object> diagnostics, long queueMs, long callMs, string outcome)
        {
            if (diagnostics == null) return;
            diagnostics["providerQueueWaitMs"] = queueMs;
            diagnostics["providerCallMs"] = callMs;
            diagnostics["providerQueueAndCallMs"] = queueMs + callMs;
            diagnostics["providerTimingOutcome"] = outcome;
        }

        private static bool AcquireProviderSlot(ProviderState state, bool interactive, int timeoutMs)
        {
            Stopwatch wait = Stopwatch.StartNew();
            lock (state.Gate)
            {
                if (interactive) state.WaitingInteractive++; else state.WaitingBackground++;
                try
                {
                    while (state.ActiveCount >= state.MaxConcurrency || !interactive && state.WaitingInteractive > 0)
                    {
                        int remaining = timeoutMs - (int)wait.ElapsedMilliseconds;
                        if (remaining <= 0 || !Monitor.Wait(state.Gate, remaining)) return false;
                    }
                    state.ActiveCount++;
                    return true;
                }
                finally
                {
                    if (interactive)
                    {
                        state.WaitingInteractive--;
                        if (state.WaitingInteractive == 0 && state.WaitingBackground > 0
                            && state.ActiveCount < state.MaxConcurrency)
                            Monitor.PulseAll(state.Gate);
                    }
                    else state.WaitingBackground--;
                }
            }
        }

        private static void ReleaseProviderSlot(ProviderState state)
        {
            lock (state.Gate) { state.ActiveCount = Math.Max(0, state.ActiveCount - 1); Monitor.PulseAll(state.Gate); }
        }

        internal static ProviderState GetProviderStateLocked(string key, Dictionary<string, object> settings)
        {
            if (!ProviderStates.TryGetValue(key, out ProviderState state))
            {
                state = new ProviderState(_settingsProviderConcurrency ?? ReadProviderConcurrency(settings));
                ProviderStates[key] = state;
            }
            return state;
        }

        internal static void ApplySettingsProviderConcurrency(Dictionary<string, object> settings)
        {
            int concurrency = ReadProviderConcurrency(settings);
            lock (ProviderMiddlewareLock)
            {
                if (_settingsProviderConcurrency == concurrency) return;
                _settingsProviderConcurrency = concurrency;
                foreach (ProviderState state in ProviderStates.Values)
                    state.SetConcurrencyLimit(concurrency);
            }
        }

        private static int ReadProviderConcurrency(Dictionary<string, object> settings) =>
            Math.Clamp(ReadInt(settings, "providerMaxConcurrency", 4), 1, 16);

        private static void PruneProviderResponseCacheLocked()
        {
            if (ProviderResponses.Count < 500) return;
            foreach (string key in ProviderResponses.Where(pair => pair.Value.ExpiresUtc <= DateTime.UtcNow).Select(pair => pair.Key).ToList()) ProviderResponses.Remove(key);
            foreach (string key in ProviderResponses.Take(Math.Max(0, ProviderResponses.Count - 500)).Select(pair => pair.Key).ToList()) ProviderResponses.Remove(key);
        }

        internal static Dictionary<string, object> ProviderMiddlewareStatus()
        {
            lock (ProviderMiddlewareLock)
            {
                return new Dictionary<string, object>
                {
                    ["ok"] = true, ["idempotencyEntries"] = ProviderResponses.Count,
                    ["nativeProviderTestGuard"] = Program.ProviderTestGuard.Snapshot(),
                    ["providers"] = ProviderStates.Select(pair => new Dictionary<string, object>
                    {
                        ["provider"] = pair.Key, ["requests"] = pair.Value.Requests, ["successes"] = pair.Value.Successes,
                        ["failures"] = pair.Value.Failures, ["cacheHits"] = pair.Value.CacheHits,
                        ["averageDurationMs"] = pair.Value.Requests == 0 ? 0 : pair.Value.TotalDurationMs / pair.Value.Requests,
                        ["consecutiveFailures"] = pair.Value.ConsecutiveFailures,
                        ["maxConcurrency"] = pair.Value.MaxConcurrency, ["active"] = pair.Value.ActiveCount,
                        ["waitingInteractive"] = pair.Value.WaitingInteractive, ["waitingBackground"] = pair.Value.WaitingBackground,
                        ["circuitOpenUntilUtc"] = pair.Value.CircuitOpenUntilUtc == DateTime.MinValue ? "" : pair.Value.CircuitOpenUntilUtc.ToString("o"),
                        ["lastError"] = pair.Value.LastError
                    }).ToList()
                };
            }
        }
    }
}
