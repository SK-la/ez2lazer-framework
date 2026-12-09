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
        internal sealed class Group
        {
            private int pending;

            public bool IsComplete => Volatile.Read(ref pending) == 0;

            internal void AddWork() => Interlocked.Increment(ref pending);

            internal void CompleteWork() => Interlocked.Decrement(ref pending);
        }

        private readonly record struct WorkKey(FontStore Store, string FontName, int Codepoint, bool UseArray);

        private sealed class Inflight
        {
            public readonly List<Group> Groups = new List<Group>();
            public bool Running;
            public bool Retired;
        }

        private static readonly BlockingCollection<WorkKey> queue = new BlockingCollection<WorkKey>(new ConcurrentQueue<WorkKey>());
        private static readonly ConcurrentDictionary<WorkKey, Inflight> inflight = new ConcurrentDictionary<WorkKey, Inflight>();
        private static int started;

        public static void Enqueue(FontStore store, string fontName, int codepoint, bool useArray, Group group)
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

                    group.AddWork();
                    item.Groups.Add(group);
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

            Group[] groups;

            lock (item)
            {
                groups = item.Groups.ToArray();
                item.Groups.Clear();
                item.Running = false;
            }

            foreach (Group group in groups)
                group.CompleteWork();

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
