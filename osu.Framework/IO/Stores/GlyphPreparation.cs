// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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

        private readonly record struct WorkKey(
            FontStore Store,
            string FontName,
            int Codepoint,
            bool UseArray,
            OutlineGlyphStore GlyphStore = null,
            uint GlyphIndex = 0,
            int LoadGeneration = 0,
            int RasterResolution = 0);

        private sealed class CodepointFailureState
        {
            public readonly object Lock = new object();
            public readonly HashSet<(string FontName, int Codepoint, bool UseArray)> Failures = new HashSet<(string, int, bool)>();
            public int LoadGeneration;
        }

        private sealed class Inflight
        {
            public readonly List<Group> Groups = new List<Group>();
            public bool Running;
            public bool Retired;
        }

        private static readonly BlockingCollection<WorkKey> queue = new BlockingCollection<WorkKey>(new ConcurrentQueue<WorkKey>());
        private static readonly ConcurrentDictionary<WorkKey, Inflight> inflight = new ConcurrentDictionary<WorkKey, Inflight>();
        private static readonly ConditionalWeakTable<FontStore, CodepointFailureState> codepoint_failures = new ConditionalWeakTable<FontStore, CodepointFailureState>();
        private static int started;

        public static void Enqueue(FontStore store, string fontName, int codepoint, bool useArray, Group group)
            => Enqueue(store, fontName, codepoint, useArray, group, 0);

        public static void Enqueue(FontStore store, string fontName, int codepoint, bool useArray, Group group, int rasterResolution)
        {
            ensureStarted();

            if (HasCodepointFailure(store, fontName, codepoint, useArray))
                return;

            var key = new WorkKey(store, fontName ?? string.Empty, codepoint, useArray, LoadGeneration: store.LoadGeneration, RasterResolution: rasterResolution);
            enqueue(key, group);
        }

        public static void Enqueue(FontStore store, OutlineGlyphStore glyphStore, uint glyphIndex, int codepoint, bool useArray, Group group)
            => Enqueue(store, glyphStore, glyphIndex, codepoint, useArray, group, 0);

        public static void Enqueue(FontStore store, OutlineGlyphStore glyphStore, uint glyphIndex, int codepoint, bool useArray, Group group, int rasterResolution)
        {
            ensureStarted();

            var key = new WorkKey(store, glyphStore.FontName, 0, useArray, glyphStore, glyphIndex, store.LoadGeneration, rasterResolution);
            enqueue(key, group);
        }

        public static bool HasCodepointFailure(FontStore store, string fontName, int codepoint, bool useArray)
        {
            CodepointFailureState state = codepoint_failures.GetValue(store, static _ => new CodepointFailureState());
            fontName ??= string.Empty;

            lock (state.Lock)
            {
                int generation = store.LoadGeneration;

                if (state.LoadGeneration != generation)
                {
                    state.LoadGeneration = generation;
                    state.Failures.Clear();
                }

                return state.Failures.Contains((fontName, codepoint, useArray));
            }
        }

        private static void enqueue(WorkKey key, Group group)
        {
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
                    GlyphUploadDiagnostics.TotalDeferredGlyphLoads++;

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
                    if (key.GlyphStore != null)
                        key.Store.PrepareShapedGlyph(key.GlyphStore, key.GlyphIndex, key.Codepoint, key.UseArray, key.RasterResolution);
                    else
                        key.Store.GetForSpriteText(key.FontName, key.Codepoint, key.UseArray, key.RasterResolution);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // LOD misses must not poison the base glyph cache or force an RGBA fallback.
                    if (key.RasterResolution <= 0)
                    {
                        if (key.GlyphStore != null)
                            key.Store.MarkShapedGlyphPreparationFailed(key.GlyphStore, key.GlyphIndex, key.UseArray, key.LoadGeneration);
                        else
                            markCodepointFailure(key);
                    }

                    string glyphDescription = key.GlyphStore == null ? $"U+{key.Codepoint:X}" : $"glyph {key.GlyphIndex}";
                    Logger.Log($"Glyph preparation failed for {glyphDescription}: {exception.Message}", LoggingTarget.Runtime);
                }
                finally
                {
                    GlyphUploadDiagnostics.TotalRasterTicks += Stopwatch.GetTimestamp() - start;
                    complete(key);
                }
            }
        }

        private static void markCodepointFailure(WorkKey key)
        {
            if (key.Store.LoadGeneration != key.LoadGeneration)
                return;

            CodepointFailureState state = codepoint_failures.GetValue(key.Store, static _ => new CodepointFailureState());

            lock (state.Lock)
            {
                if (state.LoadGeneration != key.LoadGeneration)
                {
                    state.LoadGeneration = key.LoadGeneration;
                    state.Failures.Clear();
                }

                state.Failures.Add((key.FontName, key.Codepoint, key.UseArray));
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
