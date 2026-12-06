// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;
using osuTK;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkOutlineTextLayoutRunner
    {
        private const string font_name = "BenchmarkRoboto";
        private const string font_asset_name = "Fonts/Roboto/Roboto";
        private const string font_instance = "Roboto-Regular";
        private const string low_cardinality_phrase = "AVATAR To WA kerning: The quick brown fox jumps over the lazy dog. ";
        private const int alphabet_first = 32;
        private const int alphabet_length = 95;
        private const int default_cold_sample_count = 100;
        private const int default_warm_sample_count = 1000;
        private const int minimum_cold_sample_count = 10;
        private const int maximum_cold_sample_count = 200;
        private const int minimum_warm_sample_count = 100;
        private const int maximum_warm_sample_count = 10000;
        private const int warmup_count = 4;
        private const int runtime_warmup_count = 32;
        private const int small_cache_limit = 4096;
        private const int large_cache_limit = OutlineGlyphStore.DEFAULT_KERNING_CACHE_ENTRY_LIMIT;

        public static void RunOnce(string[] args)
        {
            if (args.Length > 3
                || (args.Length > 0 && !isValidSampleCount(args[0], minimum_cold_sample_count, maximum_cold_sample_count))
                || (args.Length > 1 && !isValidSampleCount(args[1], minimum_warm_sample_count, maximum_warm_sample_count))
                || (args.Length > 2 && args[2] is not ("4096-first" or "16384-first")))
            {
                throw new ArgumentException(
                    $"Usage: --outline-text-layout [cold samples: {minimum_cold_sample_count}..{maximum_cold_sample_count}] [warm samples: {minimum_warm_sample_count}..{maximum_warm_sample_count}] [4096-first|16384-first]");
            }

            int coldSampleCount = args.Length == 0 ? default_cold_sample_count : int.Parse(args[0], CultureInfo.InvariantCulture);
            int warmSampleCount = args.Length < 2 ? default_warm_sample_count : int.Parse(args[1], CultureInfo.InvariantCulture);
            bool largeCacheFirst = args.Length == 3 && args[2] == "16384-first";
            string lowText = string.Concat(Enumerable.Repeat(low_cardinality_phrase, 16));
            string highText = createHighCardinalityText();
            int lowUniquePairCount = countUniquePairs(lowText);
            int highUniquePairCount = countUniquePairs(highText);

            if (highUniquePairCount != alphabet_length * alphabet_length)
                throw new InvalidOperationException("The high-cardinality layout corpus must contain every ordered ASCII pair.");

            using var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
            using var font = new OutlineFont(resources, font_asset_name) { Resolution = 100 };
            font.LoadAsync().GetAwaiter().GetResult();

            var variation = font.DecodeFontVariation(new FontVariation { NamedInstance = font_instance });
            var renderer = new DummyRenderer();
            var texture = renderer.CreateTexture(1, 1);
            warmUpLayoutRuntime(font, texture, highText);

            Console.WriteLine(
                $"CPU-only TextBuilder layout; embedded {font_instance} TTF; no rasterization or GPU; cold samples={coldSampleCount}; warm samples={warmSampleCount}; warmups={warmup_count}; cache order={(largeCacheFirst ? "16384-first" : "4096-first")}; low text={lowText.Length} scalars/{lowUniquePairCount} unique pairs; high text={highText.Length} scalars/{highText.Length - 1} adjacent pairs/{highUniquePairCount} unique pairs.");

            runWorkload("Low-cardinality text", lowText);
            runWorkload("High-cardinality text", highText);

            void runWorkload(string label, string text)
            {
                LayoutFingerprint?[] referenceLayouts = new LayoutFingerprint?[2];

                if (largeCacheFirst)
                {
                    runCacheLimit(large_cache_limit, 1);
                    runCacheLimit(small_cache_limit, 0);
                }
                else
                {
                    runCacheLimit(small_cache_limit, 0);
                    runCacheLimit(large_cache_limit, 1);
                }

                void runCacheLimit(int cacheLimit, int referenceIndex)
                {
                    var coldTimes = new double[coldSampleCount];
                    var coldAllocatedBytes = new long[coldSampleCount];
                    var cacheEntriesAfterColdLayout = new int[coldSampleCount];

                    for (int sample = 0; sample < coldSampleCount; sample++)
                    {
                        using var scenario = createScenario(cacheLimit, text);
                        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                        long startedAt = Stopwatch.GetTimestamp();
                        scenario.Builder.AddText(text);
                        coldTimes[sample] = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                        coldAllocatedBytes[sample] = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                        cacheEntriesAfterColdLayout[sample] = scenario.GlyphStore.KerningCacheEntries;
                        validateLayout(label, cacheLimit, referenceIndex, scenario.Builder);
                    }

                    report($"{label} / cache {cacheLimit} / cold first layout", coldTimes, coldAllocatedBytes, cacheEntriesAfterColdLayout);

                    using var warmScenario = createScenario(cacheLimit, text);

                    for (int warmup = 0; warmup < warmup_count; warmup++)
                        rebuild(warmScenario.Builder, text);

                    int cacheEntriesAfterWarmup = warmScenario.GlyphStore.KerningCacheEntries;
                    var warmTimes = new double[warmSampleCount];
                    var warmAllocatedBytes = new long[warmSampleCount];
                    var cacheEntriesAfterWarmLayout = new int[warmSampleCount];

                    for (int sample = 0; sample < warmSampleCount; sample++)
                    {
                        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                        long startedAt = Stopwatch.GetTimestamp();
                        rebuild(warmScenario.Builder, text);
                        warmTimes[sample] = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                        warmAllocatedBytes[sample] = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                        cacheEntriesAfterWarmLayout[sample] = warmScenario.GlyphStore.KerningCacheEntries;
                        validateLayout(label, cacheLimit, referenceIndex, warmScenario.Builder);
                    }

                    if (cacheEntriesAfterWarmLayout.Any(entries => entries != cacheEntriesAfterWarmup))
                        throw new InvalidOperationException($"Warm cache size changed unexpectedly for {label} with limit {cacheLimit}.");

                    report($"{label} / cache {cacheLimit} / warm repeated layout", warmTimes, warmAllocatedBytes, cacheEntriesAfterWarmLayout);
                }

                void validateLayout(string workloadName, int cacheLimit, int referenceIndex, TextBuilder builder)
                {
                    var actual = new LayoutFingerprint(calculateLayoutChecksum(builder), builder.Characters.Count, builder.Bounds);

                    if (referenceLayouts[referenceIndex] == null)
                        referenceLayouts[referenceIndex] = actual;
                    else if (referenceLayouts[referenceIndex] != actual)
                        throw new InvalidOperationException($"Layout output changed between samples for {workloadName} with cache limit {cacheLimit}.");

                    int otherIndex = 1 - referenceIndex;

                    if (referenceLayouts[otherIndex] != null && referenceLayouts[otherIndex] != actual)
                        throw new InvalidOperationException($"Cache limit changed TextBuilder layout output for {workloadName}.");
                }

                LayoutScenario createScenario(int limit, string workload)
                {
                    var glyphStore = new OutlineGlyphStore(font, new FontVariation { NamedInstance = font_instance }, font_name, limit);
                    glyphStore.LoadFontAsync().GetAwaiter().GetResult();
                    var glyphs = new DictionaryGlyphLookupStore();

                    foreach (int codepoint in workload.EnumerateRunes().Select(rune => rune.Value).Distinct())
                    {
                        CharacterGlyph metrics = glyphStore.Get(codepoint)
                                                 ?? throw new InvalidOperationException($"Roboto is missing U+{codepoint:X}.");
                        glyphs.Add(codepoint, new TexturedCharacterGlyph(metrics, texture));
                    }

                    return new LayoutScenario(glyphStore, new TextBuilder(glyphs, new FontUsage(font_name, 21)));
                }

                void rebuild(TextBuilder builder, string workload)
                {
                    builder.Reset();
                    builder.AddText(workload);
                }
            }
        }

        private static long calculateLayoutChecksum(TextBuilder builder)
        {
            long checksum = 1469598103934665603L;

            foreach (TextBuilderGlyph glyph in builder.Characters)
            {
                checksum = (checksum ^ glyph.Codepoint) * 1099511628211L;
                checksum = (checksum ^ BitConverter.SingleToInt32Bits(glyph.DrawRectangle.Left)) * 1099511628211L;
                checksum = (checksum ^ BitConverter.SingleToInt32Bits(glyph.DrawRectangle.Top)) * 1099511628211L;
                checksum = (checksum ^ BitConverter.SingleToInt32Bits(glyph.DrawRectangle.Width)) * 1099511628211L;
                checksum = (checksum ^ BitConverter.SingleToInt32Bits(glyph.DrawRectangle.Height)) * 1099511628211L;
            }

            checksum = (checksum ^ BitConverter.SingleToInt32Bits(builder.Bounds.X)) * 1099511628211L;
            return (checksum ^ BitConverter.SingleToInt32Bits(builder.Bounds.Y)) * 1099511628211L;
        }

        private static void warmUpLayoutRuntime(OutlineFont font, Texture texture, string text)
        {
            foreach (int cacheLimit in new[] { small_cache_limit, large_cache_limit })
            {
                using var glyphStore = new OutlineGlyphStore(font, new FontVariation { NamedInstance = font_instance }, font_name, cacheLimit);
                glyphStore.LoadFontAsync().GetAwaiter().GetResult();

                var glyphs = new DictionaryGlyphLookupStore();

                foreach (int codepoint in text.EnumerateRunes().Select(rune => rune.Value).Distinct())
                {
                    CharacterGlyph metrics = glyphStore.Get(codepoint)
                                             ?? throw new InvalidOperationException($"Roboto is missing U+{codepoint:X}.");
                    glyphs.Add(codepoint, new TexturedCharacterGlyph(metrics, texture));
                }

                var builder = new TextBuilder(glyphs, new FontUsage(font_name, 21));

                for (int i = 0; i < runtime_warmup_count; i++)
                {
                    builder.Reset();
                    builder.AddText(text);
                }
            }
        }

        private static void report(string label, double[] elapsedMilliseconds, long[] allocatedBytes, int[] cacheEntries)
        {
            Array.Sort(elapsedMilliseconds);
            Array.Sort(allocatedBytes);
            Array.Sort(cacheEntries);

            Console.WriteLine(FormattableString.Invariant(
                $"{label} (n={elapsedMilliseconds.Length}): layout ms p50/p95/p99={percentile(elapsedMilliseconds, 0.50):F4}/{percentile(elapsedMilliseconds, 0.95):F4}/{percentile(elapsedMilliseconds, 0.99):F4}; managed B/op p50/p95/p99={percentile(allocatedBytes, 0.50)}/{percentile(allocatedBytes, 0.95)}/{percentile(allocatedBytes, 0.99)}; kerning cache entries p50/p95/p99={percentile(cacheEntries, 0.50)}/{percentile(cacheEntries, 0.95)}/{percentile(cacheEntries, 0.99)}."));
        }

        private static bool isValidSampleCount(string value, int minimum, int maximum)
            => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int count)
               && count >= minimum
               && count <= maximum;

        private static string createHighCardinalityText()
        {
            var text = new StringBuilder(alphabet_length * alphabet_length * 2);

            for (int left = alphabet_first; left < alphabet_first + alphabet_length; left++)
            {
                for (int right = alphabet_first; right < alphabet_first + alphabet_length; right++)
                {
                    text.Append((char)left);
                    text.Append((char)right);
                }
            }

            return text.ToString();
        }

        private static int countUniquePairs(string text)
        {
            var pairs = new HashSet<(int Left, int Right)>();
            int? previous = null;

            foreach (var rune in text.EnumerateRunes())
            {
                if (previous is int left)
                    pairs.Add((left, rune.Value));

                previous = rune.Value;
            }

            return pairs.Count;
        }

        private static double percentile(double[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];

        private static long percentile(long[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];

        private static int percentile(int[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];

        private readonly record struct LayoutFingerprint(long Checksum, int CharacterCount, Vector2 Bounds);

        private sealed class LayoutScenario : IDisposable
        {
            public OutlineGlyphStore GlyphStore { get; }
            public TextBuilder Builder { get; }

            public LayoutScenario(OutlineGlyphStore glyphStore, TextBuilder builder)
            {
                GlyphStore = glyphStore;
                Builder = builder;
            }

            public void Dispose() => GlyphStore.Dispose();
        }

        private sealed class DictionaryGlyphLookupStore : ITexturedGlyphLookupStore
        {
            private readonly Dictionary<int, ITexturedCharacterGlyph> glyphs = new Dictionary<int, ITexturedCharacterGlyph>();

            public void Add(int codepoint, ITexturedCharacterGlyph glyph) => glyphs.Add(codepoint, glyph);

            public ITexturedCharacterGlyph? Get(string? fontName, char character) => Get(fontName, (int)character);

            public ITexturedCharacterGlyph? Get(string? fontName, int codepoint) => glyphs.GetValueOrDefault(codepoint);

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, char character) => Task.FromResult(Get(fontName, character));

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, int codepoint) => Task.FromResult(Get(fontName, codepoint));
        }
    }
}
