using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ReignServer
{
    internal static partial class PromptService
    {
        private sealed class CachedPromptText
        {
            public DateTime LastWriteUtc;
            public long Length;
            public string Text;
        }

        private static readonly object PromptRuntimeCacheLock = new object();
        private static readonly Dictionary<string, CachedPromptText> PromptRuntimeCache =
            new Dictionary<string, CachedPromptText>(StringComparer.OrdinalIgnoreCase);

        internal static string LoadPromptTemplateFromRuntimeCache(string name)
        {
            string path = PromptPath(name);
            lock (PromptRuntimeCacheLock)
            {
                // Read existence, timestamp and size from one snapshot after any pending invalidation.
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    if (PromptRuntimeCache.TryGetValue(path, out CachedPromptText cached)
                        && cached.LastWriteUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
                    {
                        return cached.Text;
                    }

                    string text = File.ReadAllText(path, Encoding.UTF8);
                    PromptRuntimeCache[path] = new CachedPromptText
                    {
                        LastWriteUtc = info.LastWriteTimeUtc,
                        Length = info.Length,
                        Text = text
                    };
                    return text;
                }
            }
            return DefaultPromptText(name, DefaultPromptTemplates());
        }

        internal static void InvalidatePromptRuntimeCache(string name = "")
        {
            lock (PromptRuntimeCacheLock)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    PromptRuntimeCache.Clear();
                    return;
                }
                PromptRuntimeCache.Remove(PromptPath(name));
            }
        }
    }
}
