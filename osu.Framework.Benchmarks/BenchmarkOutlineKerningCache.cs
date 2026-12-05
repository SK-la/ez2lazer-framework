// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkOutlineKerningCache
    {
        private const string font_asset_name = "Fonts/Roboto/Roboto";
        private const string font_instance = "Roboto-Regular";
        private const int alphabet_first = 32;
        private const int alphabet_length = 95;
        private const int default_sample_count = 50;
        private const int minimum_sample_count = 30;
        private const int maximum_sample_count = 1000;
        private const int baseline_cache_limit = 4096;
        private const int production_cache_limit = OutlineGlyphStore.DEFAULT_KERNING_CACHE_ENTRY_LIMIT;
        private const int full_workload_cache_limit = alphabet_length * alphabet_length;

        public static void RunOnce(string[] args)
        {
            if (args.Length > 1
                || (args.Length == 1 && (!int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedSamples)
                                         || requestedSamples < minimum_sample_count
                                         || requestedSamples > maximum_sample_count)))
            {
                throw new ArgumentException($"Usage: --outline-kerning-cache [samples: {minimum_sample_count}..{maximum_sample_count}]");
            }

            int sampleCount = args.Length == 0 ? default_sample_count : int.Parse(args[0], CultureInfo.InvariantCulture);
            string alphabet = new(Enumerable.Range(alphabet_first, alphabet_length).Select(value => (char)value).ToArray());
            string lowCardinalityText = string.Concat(Enumerable.Repeat(alphabet, alphabet_length * 2));
            string highCardinalityText = createHighCardinalityText();
            (int Left, int Right)[] lowPairs = getPairs(lowCardinalityText);
            (int Left, int Right)[] reverseLowPairs = getPairs(new string(lowCardinalityText.Reverse().ToArray()));
            (int Left, int Right)[] highPairs = getPairs(highCardinalityText);
            int highUniquePairCount = highPairs.Distinct().Count();

            if (lowPairs.Length != highPairs.Length || highUniquePairCount != alphabet_length * alphabet_length)
                throw new InvalidOperationException("The layout workloads must contain the same number of codepoint pairs and all ordered ASCII pairs.");

            var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
            var font = new OutlineFont(resources, font_asset_name) { Resolution = 100 };

            try
            {
                font.LoadAsync().GetAwaiter().GetResult();
                var variation = new FontVariation { NamedInstance = font_instance };
                RawFontVariation? rawVariation = font.DecodeFontVariation(variation);
                var lowCache = createStore(font, variation, production_cache_limit);
                var highCache = createStore(font, variation, baseline_cache_limit);
                var expandedHighCache = createStore(font, variation, production_cache_limit);
                long outlineFontIndexCacheRetainedBytes = reportOutlineFontGlyphIndexCache(font, rawVariation, highPairs, sampleCount);
                if (queryCachedCodepointIndices(font, rawVariation, highPairs) != queryUncached(font, rawVariation, highPairs))
                    throw new InvalidOperationException("OutlineFont's glyph-index cache differs from direct FreeType kerning.");

                long glyphIndexCacheRetainedBytes = measureGlyphIndexCache(font, out var glyphIndicesByCodepoint);
                (uint Left, uint Right)[] highGlyphIndexPairs = getGlyphIndexPairs(highPairs, glyphIndicesByCodepoint);

                foreach ((int left, int right) in highPairs.Take(16))
                    _ = font.GetKerningByCodepoint(left, right, rawVariation);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                long lowCacheRetainedBytes = seedCache(lowCache, lowPairs, reverseLowPairs);
                long highCacheRetainedBytes = seedCache(highCache, highPairs);
                long expandedCacheRetainedBytes = seedCache(expandedHighCache, highPairs);

                if (lowCache.KerningCacheEntries != reverseLowPairs.Select(pair => pair).Concat(lowPairs).Distinct().Count()
                    || highCache.KerningCacheEntries != baseline_cache_limit
                    || expandedHighCache.KerningCacheEntries != highUniquePairCount)
                {
                    throw new InvalidOperationException("The measured kerning caches did not reach their configured pair counts.");
                }

                long expectedLow = queryUncached(font, rawVariation, lowPairs);
                long expectedHigh = queryUncached(font, rawVariation, highPairs);
                long expectedHighByGlyphIndex = queryGlyphIndices(font, rawVariation, highGlyphIndexPairs);
                long expectedHighByCachedCodepoint = queryGlyphIndices(font, rawVariation, highPairs, glyphIndicesByCodepoint);

                if (queryCached(lowCache, lowPairs) != expectedLow
                    || queryCached(highCache, highPairs) != expectedHigh
                    || queryCached(expandedHighCache, highPairs) != expectedHigh
                    || expectedHighByGlyphIndex != expectedHigh
                    || expectedHighByCachedCodepoint != expectedHigh)
                {
                    throw new InvalidOperationException("Cached kerning results differ from direct FreeType kerning results.");
                }

                Console.WriteLine(
                    $"Outline kerning lookup only; embedded {font_instance} TTF; low/high workload={lowPairs.Length} ordered pairs; high unique ordered pairs={highUniquePairCount}; samples={sampleCount}; no shaping, rasterization, or GPU.");
                report("Direct FreeType / low cardinality", font, rawVariation, null, lowPairs, sampleCount);
                report($"Cached / low cardinality ({production_cache_limit} limit)", font, rawVariation, lowCache, lowPairs, sampleCount);
                report("Direct FreeType / high cardinality", font, rawVariation, null, highPairs, sampleCount);
                reportGlyphIndexLookup("Cached codepoint -> glyph index / high cardinality", font, rawVariation, highPairs, glyphIndicesByCodepoint, sampleCount);
                reportGlyphIndexLookup("Pre-resolved glyph indices / high cardinality", font, rawVariation, highGlyphIndexPairs, sampleCount);
                report($"Cached / high cardinality ({baseline_cache_limit} limit)", font, rawVariation, highCache, highPairs, sampleCount);
                report($"Cached / high cardinality ({production_cache_limit} limit)", font, rawVariation, expandedHighCache, highPairs, sampleCount);
                Console.WriteLine(FormattableString.Invariant(
                    $"Approximate managed cache retained after full GC: low/{baseline_cache_limit}-high/{production_cache_limit}-high = {lowCacheRetainedBytes:N0}/{highCacheRetainedBytes:N0}/{expandedCacheRetainedBytes:N0} B."));
                Console.WriteLine(FormattableString.Invariant(
                    $"Approximate glyph-index dictionary retained after full GC: {glyphIndexCacheRetainedBytes:N0} B for {glyphIndicesByCodepoint.Count} codepoints."));
                Console.WriteLine(FormattableString.Invariant(
                    $"OutlineFont kerning glyph-index cache candidate retained after full GC: {outlineFontIndexCacheRetainedBytes:N0} B."));
            }
            finally
            {
                font.Dispose();
                resources.Dispose();
            }
        }

        private static OutlineGlyphStore createStore(OutlineFont font, FontVariation variation, int cacheLimit)
        {
            var store = new OutlineGlyphStore(font, variation, $"KerningBenchmark{cacheLimit}", cacheLimit);
            store.LoadFontAsync().GetAwaiter().GetResult();
            return store;
        }

        private static long seedCache(OutlineGlyphStore store, params (int Left, int Right)[][] pairSets)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memoryBefore = GC.GetTotalMemory(forceFullCollection: true);

            foreach ((int Left, int Right)[] pairs in pairSets)
                _ = queryCached(store, pairs);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(forceFullCollection: true) - memoryBefore;
        }

        private static long measureGlyphIndexCache(OutlineFont font, out Dictionary<int, uint> glyphIndicesByCodepoint)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
            glyphIndicesByCodepoint = new Dictionary<int, uint>(alphabet_length);

            for (int codepoint = alphabet_first; codepoint < alphabet_first + alphabet_length; codepoint++)
            {
                uint glyphIndex = font.GetGlyphIndex(codepoint);
                if (glyphIndex == 0)
                    throw new InvalidOperationException($"Roboto is missing U+{codepoint:X}.");

                glyphIndicesByCodepoint.Add(codepoint, glyphIndex);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(forceFullCollection: true) - memoryBefore;
        }

        private static (uint Left, uint Right)[] getGlyphIndexPairs((int Left, int Right)[] pairs, Dictionary<int, uint> glyphIndicesByCodepoint)
        {
            var glyphIndexPairs = new (uint Left, uint Right)[pairs.Length];

            for (int i = 0; i < pairs.Length; i++)
                glyphIndexPairs[i] = (glyphIndicesByCodepoint[pairs[i].Left], glyphIndicesByCodepoint[pairs[i].Right]);

            return glyphIndexPairs;
        }

        private static void report(string label, OutlineFont font, RawFontVariation? variation, OutlineGlyphStore? store, (int Left, int Right)[] pairs, int sampleCount)
        {
            for (int i = 0; i < 4; i++)
                _ = query(store, font, variation, pairs);

            var elapsedMicroseconds = new double[sampleCount];
            var allocatedBytesPerPair = new double[sampleCount];
            long checksum = 0;

            for (int sample = 0; sample < sampleCount; sample++)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                checksum ^= query(store, font, variation, pairs);
                elapsedMicroseconds[sample] = Stopwatch.GetElapsedTime(startedAt).TotalMicroseconds / pairs.Length;
                allocatedBytesPerPair[sample] = (double)(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / pairs.Length;
            }

            Array.Sort(elapsedMicroseconds);
            Array.Sort(allocatedBytesPerPair);

            Console.WriteLine(FormattableString.Invariant(
                $"{label}: lookup us/pair p50/p95/p99={percentile(elapsedMicroseconds, 0.50):F4}/{percentile(elapsedMicroseconds, 0.95):F4}/{percentile(elapsedMicroseconds, 0.99):F4}; managed B/pair p50/p95/p99={percentile(allocatedBytesPerPair, 0.50):F4}/{percentile(allocatedBytesPerPair, 0.95):F4}/{percentile(allocatedBytesPerPair, 0.99):F4}; checksum={checksum}."));
        }

        private static void reportGlyphIndexLookup(string label,
                                                   OutlineFont font,
                                                   RawFontVariation? variation,
                                                   (int Left, int Right)[] pairs,
                                                   Dictionary<int, uint> glyphIndicesByCodepoint,
                                                   int sampleCount)
        {
            for (int i = 0; i < 4; i++)
                _ = queryGlyphIndices(font, variation, pairs, glyphIndicesByCodepoint);

            var elapsedMicroseconds = new double[sampleCount];
            var allocatedBytesPerPair = new double[sampleCount];
            long checksum = 0;

            for (int sample = 0; sample < sampleCount; sample++)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                checksum ^= queryGlyphIndices(font, variation, pairs, glyphIndicesByCodepoint);
                elapsedMicroseconds[sample] = Stopwatch.GetElapsedTime(startedAt).TotalMicroseconds / pairs.Length;
                allocatedBytesPerPair[sample] = (double)(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / pairs.Length;
            }

            reportLookup(label, elapsedMicroseconds, allocatedBytesPerPair, checksum);
        }

        private static void reportGlyphIndexLookup(string label, OutlineFont font, RawFontVariation? variation, (uint Left, uint Right)[] pairs, int sampleCount)
        {
            for (int i = 0; i < 4; i++)
                _ = queryGlyphIndices(font, variation, pairs);

            var elapsedMicroseconds = new double[sampleCount];
            var allocatedBytesPerPair = new double[sampleCount];
            long checksum = 0;

            for (int sample = 0; sample < sampleCount; sample++)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                checksum ^= queryGlyphIndices(font, variation, pairs);
                elapsedMicroseconds[sample] = Stopwatch.GetElapsedTime(startedAt).TotalMicroseconds / pairs.Length;
                allocatedBytesPerPair[sample] = (double)(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / pairs.Length;
            }

            reportLookup(label, elapsedMicroseconds, allocatedBytesPerPair, checksum);
        }

        private static long reportOutlineFontGlyphIndexCache(OutlineFont font, RawFontVariation? variation, (int Left, int Right)[] pairs, int sampleCount)
        {
            var uncachedTimes = new double[sampleCount];
            var uncachedAllocations = new double[sampleCount];
            var cachedTimes = new double[sampleCount];
            var cachedAllocations = new double[sampleCount];
            long uncachedChecksum = 0;
            long cachedChecksum = 0;

            for (int i = 0; i < 4; i++)
                _ = queryUncached(font, variation, pairs);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memoryBeforeCacheFill = GC.GetTotalMemory(forceFullCollection: true);
            _ = queryCachedCodepointIndices(font, variation, pairs);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long retainedBytes = GC.GetTotalMemory(forceFullCollection: true) - memoryBeforeCacheFill;

            for (int i = 0; i < 4; i++)
            {
                _ = queryUncached(font, variation, pairs);
                _ = queryCachedCodepointIndices(font, variation, pairs);
            }

            for (int sample = 0; sample < sampleCount; sample++)
            {
                if ((sample & 1) == 0)
                {
                    measureUncached(sample);
                    measureCached(sample);
                }
                else
                {
                    measureCached(sample);
                    measureUncached(sample);
                }
            }

            reportLookup("Direct FreeType / interleaved high-cardinality", uncachedTimes, uncachedAllocations, uncachedChecksum);
            reportLookup("OutlineFont bounded index cache / interleaved high-cardinality", cachedTimes, cachedAllocations, cachedChecksum);
            return retainedBytes;

            void measureUncached(int sample)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                uncachedChecksum ^= queryUncached(font, variation, pairs);
                uncachedTimes[sample] = Stopwatch.GetElapsedTime(startedAt).TotalMicroseconds / pairs.Length;
                uncachedAllocations[sample] = (double)(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / pairs.Length;
            }

            void measureCached(int sample)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                cachedChecksum ^= queryCachedCodepointIndices(font, variation, pairs);
                cachedTimes[sample] = Stopwatch.GetElapsedTime(startedAt).TotalMicroseconds / pairs.Length;
                cachedAllocations[sample] = (double)(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / pairs.Length;
            }
        }

        private static void reportLookup(string label, double[] elapsedMicroseconds, double[] allocatedBytesPerPair, long checksum)
        {
            Array.Sort(elapsedMicroseconds);
            Array.Sort(allocatedBytesPerPair);

            Console.WriteLine(FormattableString.Invariant(
                $"{label}: lookup us/pair p50/p95/p99={percentile(elapsedMicroseconds, 0.50):F4}/{percentile(elapsedMicroseconds, 0.95):F4}/{percentile(elapsedMicroseconds, 0.99):F4}; managed B/pair p50/p95/p99={percentile(allocatedBytesPerPair, 0.50):F4}/{percentile(allocatedBytesPerPair, 0.95):F4}/{percentile(allocatedBytesPerPair, 0.99):F4}; checksum={checksum}."));
        }

        private static long query(OutlineGlyphStore? store, OutlineFont font, RawFontVariation? variation, (int Left, int Right)[] pairs)
            => store == null ? queryUncached(font, variation, pairs) : queryCached(store, pairs);

        private static long queryCached(OutlineGlyphStore store, (int Left, int Right)[] pairs)
        {
            long result = 0;

            foreach ((int left, int right) in pairs)
                result += store.GetKerning(left, right);

            return result;
        }

        private static long queryUncached(OutlineFont font, RawFontVariation? variation, (int Left, int Right)[] pairs)
        {
            long result = 0;

            foreach ((int left, int right) in pairs)
                result += font.GetKerningByCodepoint(left, right, variation);

            return result;
        }

        private static long queryCachedCodepointIndices(OutlineFont font, RawFontVariation? variation, (int Left, int Right)[] pairs)
        {
            long result = 0;

            foreach ((int left, int right) in pairs)
                result += font.GetKerningByCodepointWithGlyphIndexCache(left, right, variation);

            return result;
        }

        private static long queryGlyphIndices(OutlineFont font, RawFontVariation? variation, (uint Left, uint Right)[] pairs)
        {
            long result = 0;

            foreach ((uint left, uint right) in pairs)
                result += font.GetKerning(left, right, variation);

            return result;
        }

        private static long queryGlyphIndices(OutlineFont font, RawFontVariation? variation, (int Left, int Right)[] pairs, Dictionary<int, uint> glyphIndicesByCodepoint)
        {
            long result = 0;

            foreach ((int left, int right) in pairs)
                result += font.GetKerning(glyphIndicesByCodepoint[left], glyphIndicesByCodepoint[right], variation);

            return result;
        }

        private static (int Left, int Right)[] getPairs(string text)
        {
            var pairs = new (int Left, int Right)[text.Length - 1];

            for (int i = 1; i < text.Length; i++)
                pairs[i - 1] = (text[i - 1], text[i]);

            return pairs;
        }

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

        private static double percentile(double[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];
    }
}
