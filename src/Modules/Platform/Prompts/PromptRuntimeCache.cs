using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ReignServer
{
    internal static class PromptRuntimeCache
    {
        private sealed class CachedPromptText
        {
            public DateTime LastWriteUtc;
            public long Length;
            public string Text;
        }

        private static readonly object PromptRuntimeCacheLock = new object();
        private static readonly Dictionary<string, CachedPromptText> Templates =
            new Dictionary<string, CachedPromptText>(StringComparer.OrdinalIgnoreCase);

        internal static string Load(string name)
        {
            string path = PromptService.PromptPath(name);
            lock (PromptRuntimeCacheLock)
            {
                // Read existence, timestamp and size from one snapshot after any pending invalidation.
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    if (Templates.TryGetValue(path, out CachedPromptText cached)
                        && cached.LastWriteUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
                    {
                        return cached.Text;
                    }

                    string text = File.ReadAllText(path, Encoding.UTF8);
                    Templates[path] = new CachedPromptText
                    {
                        LastWriteUtc = info.LastWriteTimeUtc,
                        Length = info.Length,
                        Text = text
                    };
                    return text;
                }
            }
            return PromptService.DefaultPromptText(name, PromptService.DefaultPromptTemplates());
        }

        internal static void Invalidate(string name = "")
        {
            lock (PromptRuntimeCacheLock)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    Templates.Clear();
                    return;
                }
                Templates.Remove(PromptService.PromptPath(name));
            }
        }
    }
}
