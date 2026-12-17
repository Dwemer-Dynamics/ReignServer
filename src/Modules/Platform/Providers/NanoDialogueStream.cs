using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace ReignServer
{
    internal static partial class LlmProviderService
    {
        private static bool UseSpeechFirstWriterOrder(List<Dictionary<string, object>> messages)
        {
            const string standard = "Return complete JSON: decisionBrief, reply, required structuredActionDecision and drinkActions, then metadata.";
            const string speechFirst = "Return complete JSON: reply first (public NPC speech only), then decisionBrief, required structuredActionDecision and drinkActions, then metadata.";
            foreach (var message in messages)
            {
                if (ReadString(message, "role", "") != "system") continue;
                string text = ReadString(message, "content", "");
                if (!text.Contains(standard, StringComparison.Ordinal)) continue;
                message["content"] = text.Replace(standard, speechFirst, StringComparison.Ordinal);
                return true;
            }
            return false;
        }

        // Provider fragments remain server-side. The optional preview receives
        // only decoded sentences from the first top-level public speech field.
        private sealed class NanoDialogueStream(Action<string> preview = null)
        {
            private readonly Stopwatch timer = new Stopwatch();
            private readonly StringBuilder content = new StringBuilder();
            private long? firstContentMs, firstFieldMs;
            private int fragments;
            private const int Limit = 256 * 1024;

            private const int PreviewLimit = 4096;
            private const string ReplyKey = "\"reply\"";
            private int speechStart = -1;
            private int cursor;
            private bool escaped;
            private bool previewClosed;
            private string lastCandidate = "";

            internal void Start() => timer.Start();

            private static bool JsonSpace(char c) => c is ' ' or '\t' or '\r' or '\n';

            private void ObservePublicSpeech(string fragment)
            {
                if (preview == null || previewClosed) return;
                if (fragment.Contains('"') && HasInvalidPreviewEnvelope())
                {
                    previewClosed = true;
                    return;
                }
                if (speechStart < 0)
                {
                    int at = 0;
                    bool Consume(string token)
                    {
                        while (at < content.Length && at < PreviewLimit && JsonSpace(content[at])) at++;
                        if (at >= PreviewLimit)
                        {
                            previewClosed = true;
                            return false;
                        }
                        foreach (char expected in token)
                        {
                            if (at >= content.Length) return false;
                            if (content[at++] == expected) continue;
                            previewClosed = true;
                            return false;
                        }
                        return true;
                    }
                    if (!Consume("{") || !Consume(ReplyKey) || !Consume(":") || !Consume("\"")) return;
                    speechStart = cursor = at;
                }

                while (cursor < content.Length)
                {
                    int end = cursor++;
                    char c = content[end];
                    if (end - speechStart > PreviewLimit || c < ' ')
                    {
                        previewClosed = true;
                        return;
                    }
                    if (escaped)
                    {
                        escaped = false;
                        continue;
                    }
                    if (c == '\\')
                    {
                        escaped = true;
                        continue;
                    }
                    if (c == '"')
                    {
                        previewClosed = true;
                        PublishSpeech(end);
                        return;
                    }
                    if (c == ' ' && end > speechStart && content[end - 1] is ('.' or '?' or '!'))
                        PublishSpeech(end);
                }
            }

            private bool HasInvalidPreviewEnvelope()
            {
                // A complete error already present in the buffer must never yield
                // a preview. Errors arriving in a later frame still invalidate the
                // normal final outcome and clear the earlier provisional display.
                if (content.Length > 16384) return true;
                try
                {
                    var reader = new System.Text.Json.Utf8JsonReader(
                        Encoding.UTF8.GetBytes(content.ToString()), false, default);
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    while (reader.Read())
                    {
                        if (reader.CurrentDepth == 1 && reader.TokenType == System.Text.Json.JsonTokenType.PropertyName
                            && !names.Add(reader.GetString())) return true;
                    }
                    return false;
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
                {
                    return true;
                }
            }

            private void PublishSpeech(int end)
            {
                string speech;
                try
                {
                    // Parse the candidate as a complete JSON string. Invalid
                    // escape sequences and unmatched Unicode surrogates fail closed.
                    speech = System.Text.Json.JsonSerializer.Deserialize<string>(
                        "\"" + content.ToString(speechStart, end - speechStart) + "\"").Trim();
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
                {
                    previewClosed = true;
                    return;
                }
                if (speech.Length > lastCandidate.Length && speech.StartsWith(lastCandidate, StringComparison.Ordinal))
                {
                    lastCandidate = speech;
                    preview(speech);
                }
            }

            internal void Observe(string fragment)
            {
                Observe(fragment, fromEvent: true);
            }

            private void Observe(string fragment, bool fromEvent)
            {
                if (fragment.Length == 0) return;
                if (content.Length + fragment.Length > Limit) throw Failed();
                firstContentMs ??= timer.ElapsedMilliseconds;
                content.Append(fragment);
                fragments++;
                if (fromEvent) ObservePublicSpeech(fragment);
                // Measure the first complete structured speech field at bounded
                // cost. A field is never approval to present or speak the line.
                if (firstFieldMs == null && content.Length <= 16384 && fragment.Contains('"'))
                {
                    try
                    {
                        var reader = new System.Text.Json.Utf8JsonReader(
                            Encoding.UTF8.GetBytes(content.ToString()), false, default);
                        bool reply = false;
                        while (reader.Read())
                        {
                            if (reply && reader.TokenType == System.Text.Json.JsonTokenType.String &&
                                !string.IsNullOrWhiteSpace(reader.GetString()))
                            { firstFieldMs = timer.ElapsedMilliseconds; break; }
                            reply = reader.CurrentDepth == 1 && reader.TokenType == System.Text.Json.JsonTokenType.PropertyName
                                && reader.GetString() is "reply" or "response" or "text" or "content";
                        }
                    }
                    catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
                    {
                        // GetString can reject a malformed surrogate even after Read accepts the token.
                        // This optional timing sample never decides whether the final reply is valid.
                    }
                }
            }

            internal void Report(Dictionary<string, object> metrics)
            {
                metrics["streamFragments"] = fragments;
                metrics["firstContentMs"] = firstContentMs;
                metrics["firstCompleteSpeechFieldMs"] = firstFieldMs;
                metrics["streamElapsedMs"] = timer.IsRunning ? (object)timer.ElapsedMilliseconds : null;
            }

            private static InvalidDataException Failed() =>
                new InvalidDataException("Incomplete or invalid NanoGPT dialogue stream. No automatic replay.");

            // Some compatible routes answer a streaming request with one
            // complete JSON document. Apply the same terminal and tool checks.
            internal string ReadComplete(TextReader source, Func<bool> canceled)
            {
                var body = new StringBuilder();
                var buffer = new char[4096];
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (canceled?.Invoke() == true) throw new OperationCanceledException();
                    if (body.Length + count > 4 * 1024 * 1024) throw Failed();
                    body.Append(buffer, 0, count);
                }
                string text = body.ToString();
                var parsed = TryParseStrictJsonObject(text);
                if (parsed == null || parsed.GetValueOrDefault("error") != null) throw Failed();
                var choices = ReadDictionaryList(parsed, "choices");
                if (choices.Count != 1 || ReadString(choices[0], "finish_reason", "") != "stop"
                    || ReadInt(choices[0], "index", 0) != 0) throw Failed();
                var message = ReadDictionary(choices[0], "message");
                if (message == null || message.GetValueOrDefault("content") is not string value
                    || string.IsNullOrWhiteSpace(value) || message.GetValueOrDefault("tool_calls") != null
                    || message.GetValueOrDefault("function_call") != null || message.GetValueOrDefault("refusal") != null
                    || ReadString(message, "role", "assistant") != "assistant") throw Failed();
                Observe(value, fromEvent: false);
                return text;
            }

            // UTF-8 decoding is strict. Bound lines before allocating strings,
            // cover comments, multi-line data and the final usage-only event.
            internal string Read(TextReader source, Func<bool> canceled)
            {
                var envelope = TestDict();
                var line = new StringBuilder();
                var data = new StringBuilder();
                bool finished = false, done = false;
                void Dispatch()
                {
                    string json = data.ToString().Trim();
                    data.Clear();
                    if (json.Length == 0) return;
                    if (json == "[DONE]") { done = true; return; }
                    var chunk = TryParseStrictJsonObject(json);
                    if (chunk == null || chunk.GetValueOrDefault("error") != null) throw Failed();
                    foreach (string field in new[] { "id", "model" })
                    {
                        if (chunk.GetValueOrDefault(field) == null) continue;
                        if (chunk[field] is not string value || value.Length > 512) throw Failed();
                        if (envelope.TryGetValue(field, out var earlier) && !Equals(value, earlier)) throw Failed();
                        envelope[field] = value;
                    }
                    foreach (string field in new[] { "usage", "x_nanogpt_pricing" })
                        if (ReadDictionary(chunk, field) is { } metrics) envelope[field] = metrics;
                    var choices = ReadDictionaryList(chunk, "choices");
                    if (choices.Count == 0 && (chunk.GetValueOrDefault("usage") != null ||
                        chunk.GetValueOrDefault("x_nanogpt_pricing") != null)) return;
                    if (finished || choices.Count != 1 || ReadInt(choices[0], "index", 0) != 0) throw Failed();
                    var choice = choices[0];
                    var change = ReadDictionary(choice, "delta");
                    if (change == null || change.GetValueOrDefault("content") is not (null or string)
                        || change.GetValueOrDefault("tool_calls") != null || change.GetValueOrDefault("function_call") != null
                        || change.GetValueOrDefault("refusal") != null || ReadString(change, "role", "assistant") != "assistant")
                        throw Failed();
                    if (choice.GetValueOrDefault("finish_reason") != null)
                    {
                        if (ReadString(choice, "finish_reason", "") != "stop") throw Failed();
                        finished = true;
                    }
                    Observe(change.GetValueOrDefault("content") as string ?? "");
                }

                int remaining = 4 * 1024 * 1024;
                while (!done)
                {
                    if (canceled?.Invoke() == true) throw new OperationCanceledException();
                    int c = source.Read();
                    if (--remaining < 0) throw Failed();
                    if (c == -1 || c == '\n' || c == '\r')
                    {
                        if (c == '\r' && source.Peek() == '\n') source.Read();
                        if (line.Length == 0) Dispatch();
                        else
                        {
                            string text = line.ToString();
                            line.Clear();
                            if (text.StartsWith("data:", StringComparison.Ordinal))
                            {
                                if (data.Length > 0) data.Append('\n');
                                data.Append(text.Substring(5).TrimStart());
                                if (data.Length > Limit) throw Failed();
                            }
                            else if (text.StartsWith("event: error", StringComparison.Ordinal)) throw Failed();
                        }
                        if (c < 0) { Dispatch(); break; }
                    }
                    else
                    {
                        if (line.Length >= Limit) throw Failed();
                        line.Append((char)c);
                    }
                }
                if (!done || !finished || content.Length == 0) throw Failed();
                envelope["choices"] = new[] { TestDict("message", TestDict("role", "assistant",
                    "content", content.ToString()), "finish_reason", "stop") };
                return Json.Serialize(envelope);
            }
        }
    }
}
