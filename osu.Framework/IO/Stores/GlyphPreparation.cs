// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;

namespace osu.Framework.IO.Stores
{
    /// <summary>
    /// Rasterises sprite-text glyphs off the update thread.
    /// A line waits until every glyph queued with it is cached, instead of being dropped and retried on later frames.
    /// </summary>
    internal static class GlyphPreparation
    {
        private readonly record struct WorkKey(FontStore Store, string FontName, int Codepoint, bool UseArray);

        private sealed class Inflight
        {
            public readonly List<long> Groups = new List<long>();
            public bool Running;
            public bool Retired;
        }

        private static readonly BlockingCollection<WorkKey> queue = new BlockingCollection<WorkKey>(new ConcurrentQueue<WorkKey>());
        private static readonly ConcurrentDictionary<WorkKey, Inflight> inflight = new ConcurrentDictionary<WorkKey, Inflight>();
        private static readonly Dictionary<long, int> pending_by_group = new Dictionary<long, int>();
        private static readonly Lock group_lock = new Lock();
        private static int started;

        public static bool IsGroupComplete(long group)
        {
            lock (group_lock)
                return !pending_by_group.TryGetValue(group, out int pending) || pending <= 0;
        }

        public static void Enqueue(FontStore store, string fontName, int codepoint, bool useArray, long group)
        {
            ensureStarted();

            var key = new WorkKey(store, fontName ?? string.Empty, codepoint, useArray);
            bool start = false;

            while (true)
            {
                Inflight item = inflight.GetOrAdd(key, static _ => new Inflight());

                lock (item)
                {
                    if (item.Retired)
                    {
                        inflight.TryRemove(new KeyValuePair<WorkKey, Inflight>(key, item));
                        continue;
                    }

                    item.Groups.Add(group);
                    lock (group_lock)
                        pending_by_group[group] = pending_by_group.TryGetValue(group, out int count) ? count + 1 : 1;
                    GlyphUploadDiagnostics.DeferredGlyphLoads++;

                    if (!item.Running)
                    {
                        item.Running = true;
                        start = true;
                    }

                    break;
                }
            }

            if (start)
                queue.Add(key);
        }

        private static void ensureStarted()
        {
            if (Interlocked.Exchange(ref started, 1) != 0)
                return;

            var thread = new Thread(loop)
            {
                IsBackground = true,
                Name = "Glyph preparation",
            };
            thread.Start();
        }

        private static void loop()
        {
            foreach (WorkKey key in queue.GetConsumingEnumerable())
            {
                long start = Stopwatch.GetTimestamp();

                try
                {
                    key.Store.GetForSpriteText(key.FontName, key.Codepoint, key.UseArray);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Logger.Log($"Glyph preparation failed for U+{key.Codepoint:X}: {exception.Message}", LoggingTarget.Runtime);
                }
                finally
                {
                    GlyphUploadDiagnostics.RasterTicks += Stopwatch.GetTimestamp() - start;
                    complete(key);
                }
            }
        }

        private static void complete(WorkKey key)
        {
            if (!inflight.TryGetValue(key, out Inflight item))
                return;

            long[] groups;

            lock (item)
            {
                groups = item.Groups.ToArray();
                item.Groups.Clear();
                item.Running = false;
            }

            lock (group_lock)
            {
                foreach (long group in groups)
                {
                    if (!pending_by_group.TryGetValue(group, out int pending))
                        continue;

                    if (pending <= 1)
                        pending_by_group.Remove(group);
                    else
                        pending_by_group[group] = pending - 1;
                }
            }

            lock (item)
            {
                if (!item.Running && item.Groups.Count == 0)
                {
                    item.Retired = true;
                    inflight.TryRemove(new KeyValuePair<WorkKey, Inflight>(key, item));
                }
            }
        }
    }
}
