using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace ReignServer
{
    internal static partial class LlmProviderService
    {
        // The receiver is owned by a single ordinary foreground turn. No
        // fragment is sent to the UI, the speech worker, or the action parser.
        private sealed class NanoDialogueStream
        {
            private readonly Stopwatch timer = new Stopwatch();
            private readonly StringBuilder content = new StringBuilder();
            private long? firstContentMs, firstFieldMs;
            private int fragments;
            private const int Limit = 256 * 1024;

            internal void Start() => timer.Start();

            internal void Observe(string fragment)
            {
                if (fragment.Length == 0) return;
                if (content.Length + fragment.Length > Limit) throw Failed();
                firstContentMs ??= timer.ElapsedMilliseconds;
                content.Append(fragment);
                fragments++;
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
                    catch (System.Text.Json.JsonException) { } // Delimited speech uses the ordinary final parser.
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
                Observe(value);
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
                    Observe(change.GetValueOrDefault("content") as string ?? "");
                    if (choice.GetValueOrDefault("finish_reason") != null)
                    {
                        if (ReadString(choice, "finish_reason", "") != "stop") throw Failed();
                        finished = true;
                    }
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
