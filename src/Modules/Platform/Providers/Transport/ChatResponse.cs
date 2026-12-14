using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ReignServer
{
    internal static class ChatResponse
    {
        internal static string ReadProviderStream(TextReader reader, Action<string> delta, Func<bool> canceled, bool ploofy)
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
                    throw new PloofyChatProvider.PloofyException("ploofy_stream_error", "Ploofy returned a streaming error.");
                if (raw == null) return;
                var suppliedUsage = ReadDictionary(raw, "usage"); if (suppliedUsage != null) usage = suppliedUsage;
                var choice = ReadDictionaryList(raw, "choices").FirstOrDefault();
                var change = ReadDictionary(choice, "delta");
                if (ploofy && change?.GetValueOrDefault("content") is not (null or string))
                    throw new PloofyChatProvider.PloofyException("ploofy_stream_error", "Ploofy returned a non-text stream.");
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
                        throw new PloofyChatProvider.PloofyException("ploofy_stream_error", "Ploofy returned an oversized stream event.");
                }
            }
            Dispatch();
            if (ploofy && !done)
                throw new PloofyChatProvider.PloofyException("ploofy_incomplete_stream", "Ploofy disconnected before the reply was complete.");
            return Json.Serialize(TestDict("choices", new[] { TestDict("message", TestDict("content", text.ToString()), "finish_reason", finish) }, "usage", usage));
        }

        // Windows and Linux JSON adapters expose different IList implementations.
        internal static string ExtractAssistantContent(Dictionary<string, object> raw)
        {
            if (raw == null || !raw.TryGetValue("choices", out object choicesValue) || !(choicesValue is IList choices) || choices.Count == 0)
            {
                return "";
            }

            Dictionary<string, object> first = choices[0] as Dictionary<string, object>;
            if (first == null)
            {
                return "";
            }

            Dictionary<string, object> message = first.ContainsKey("message") ? first["message"] as Dictionary<string, object> : null;
            string content = ReadString(message, "content", "");
            return string.IsNullOrWhiteSpace(content) ? ReadString(first, "text", "") : content;
        }

        internal static string ExtractFinishReason(Dictionary<string, object> raw)
        {
            if (raw == null || !raw.TryGetValue("choices", out object choicesValue) || !(choicesValue is IList choices) || choices.Count == 0)
            {
                return "";
            }

            Dictionary<string, object> first = choices[0] as Dictionary<string, object>;
            return ReadString(first, "finish_reason", "");
        }

        // Preserve unknown usage as null. Some adapters report cache reads through pricing only.
        internal static Dictionary<string, object> UsageDiagnostics(Dictionary<string, object> raw,
            Dictionary<string, object> routing, long durationMs, string error)
        {
            Dictionary<string, object> usage = ReadDictionary(raw, "usage") ?? new Dictionary<string, object>();
            Dictionary<string, object> details = ReadDictionary(usage, "prompt_tokens_details")
                ?? ReadDictionary(usage, "input_tokens_details") ?? new Dictionary<string, object>();
            Dictionary<string, object> pricing = ReadDictionary(raw, "x_nanogpt_pricing") ?? new Dictionary<string, object>();
            bool promptReported = usage.ContainsKey("prompt_tokens") || usage.ContainsKey("input_tokens");
            bool completionReported = usage.ContainsKey("completion_tokens") || usage.ContainsKey("output_tokens");
            bool totalReported = usage.ContainsKey("total_tokens");
            bool cacheReadReported = usage.ContainsKey("cache_read_input_tokens") || pricing.ContainsKey("cacheReadInputTokens");
            bool cacheWriteReported = usage.ContainsKey("cache_creation_input_tokens") || pricing.ContainsKey("cacheCreationInputTokens");
            bool cachedReported = details.ContainsKey("cached_tokens") || cacheReadReported;
            long promptTokens = ReadLong(usage, "prompt_tokens", ReadLong(usage, "input_tokens", 0));
            long completionTokens = ReadLong(usage, "completion_tokens", ReadLong(usage, "output_tokens", 0));
            long totalTokens = ReadLong(usage, "total_tokens", promptTokens + completionTokens);
            long nestedCached = ReadLong(details, "cached_tokens", 0);
            long cacheRead = Math.Max(ReadLong(usage, "cache_read_input_tokens", 0), ReadLong(pricing, "cacheReadInputTokens", 0));
            long cacheWrite = Math.Max(ReadLong(usage, "cache_creation_input_tokens", 0), ReadLong(pricing, "cacheCreationInputTokens", 0));
            long cached = Math.Max(nestedCached, cacheRead);
            bool reported = promptReported || completionReported || totalReported || cachedReported || cacheWriteReported;
            Dictionary<string, object> diagnostics = new Dictionary<string, object>(routing ?? new Dictionary<string, object>(), StringComparer.OrdinalIgnoreCase)
            {
                ["usageReported"] = reported,
                ["promptTokens"] = promptReported ? (object)promptTokens : null,
                ["completionTokens"] = completionReported ? (object)completionTokens : null,
                ["totalTokens"] = totalReported || (promptReported && completionReported) ? (object)totalTokens : null,
                ["cachedTokens"] = cachedReported ? (object)cached : null,
                ["cacheReadTokens"] = cacheReadReported ? (object)cacheRead : null,
                ["cacheWriteTokens"] = cacheWriteReported ? (object)cacheWrite : null,
                ["cacheHit"] = cachedReported ? (object)(cached > 0) : null,
                ["cachedTokenRatio"] = promptReported && cachedReported && promptTokens > 0 ? (object)Math.Round((double)cached / promptTokens, 4) : null,
                ["tokenSavings"] = cachedReported ? (object)cached : null,
                ["pricingReported"] = pricing.Count > 0,
                ["pricingMetadata"] = pricing.Count > 0 ? (object)pricing : null,
                ["durationMs"] = durationMs,
                ["lastError"] = error ?? ""
            };
            return diagnostics;
        }

        internal static int InputTokens(Dictionary<string, object> response)
        {
            var usage = ReadDictionary(response, "usage");
            return ReadInt(usage, "prompt_tokens", ReadInt(usage, "input_tokens", 0));
        }
    }
}
