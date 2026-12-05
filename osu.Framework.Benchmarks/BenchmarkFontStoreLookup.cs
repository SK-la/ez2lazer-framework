// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkFontStoreLookup
    {
        private const string target_font_name = "Selected";
        private const int warmup_count = 128;
        private const int sample_start = 0x1100;
        private const int default_sample_count = 1024;

        public static void RunOnce(string[] args)
        {
            if (args.Length > 1 || (args.Length == 1 && (!int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedCount)
                                                         || requestedCount < 100
                                                         || requestedCount > 10000)))
                throw new ArgumentException("Usage: --font-store-lookup [sample count: 100..10000]");

            int sampleCount = args.Length == 0 ? default_sample_count : int.Parse(args[0], CultureInfo.InvariantCulture);
            Console.WriteLine(
                $"CPU-only FontStore lookup fanout; DummyRenderer; sample count={sampleCount}; warmup={warmup_count}; glyph keys U+{sample_start:X}..U+{sample_start + sampleCount - 1:X}.");

            foreach (int sourceCount in new[] { 1, 4, 16 })
            {
                foreach (string position in new[] { "first", "middle", "last", "miss" })
                    runScenario(sourceCount, position, sampleCount);

                runNestedFallbackScenario(sourceCount, sampleCount);
            }
        }

        private static void runScenario(int sourceCount, string position, int sampleCount)
        {
            int targetIndex = position switch
            {
                "first" => 0,
                "middle" => sourceCount / 2,
                "last" => sourceCount - 1,
                _ => -1
            };

            var renderer = new DummyRenderer();
            using var fontStore = new FontStore(renderer, null!, 100, TextureFilteringMode.Linear);
            var stores = new List<ProbeGlyphStore>(sourceCount);

            for (int i = 0; i < sourceCount; i++)
            {
                bool isTarget = i == targetIndex;
                string fontName = isTarget ? target_font_name : $"Decoy{i:D2}-{target_font_name}";
                var store = new ProbeGlyphStore(fontName, isTarget);
                stores.Add(store);
                fontStore.AddTextureSource(store);
            }

            if (!SpinWait.SpinUntil(() => stores.All(store => store.IsLoaded), TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Probe glyph stores did not finish loading.");

            for (int i = 0; i < warmup_count; i++)
                verifyResult(fontStore.Get(target_font_name, sample_start - warmup_count + i), targetIndex >= 0);

            var coldTimes = new double[sampleCount];
            var coldAllocations = new long[sampleCount];
            var coldProbes = new int[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                int codepoint = sample_start + i;
                int probesBefore = stores.Sum(store => store.HasGlyphProbeCount);
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();

                var glyph = fontStore.Get(target_font_name, codepoint);

                coldTimes[i] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                coldAllocations[i] = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                coldProbes[i] = stores.Sum(store => store.HasGlyphProbeCount) - probesBefore;
                verifyResult(glyph, targetIndex >= 0);
            }

            var warmTimes = new double[sampleCount];
            var warmAllocations = new long[sampleCount];
            var warmProbes = new int[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                int codepoint = sample_start + i;
                int probesBefore = stores.Sum(store => store.HasGlyphProbeCount);
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();

                var glyph = fontStore.Get(target_font_name, codepoint);

                warmTimes[i] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                warmAllocations[i] = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                warmProbes[i] = stores.Sum(store => store.HasGlyphProbeCount) - probesBefore;
                verifyResult(glyph, targetIndex >= 0);
            }

            Console.WriteLine(
                $"sources={sourceCount}; target={position}; cold probes/query p50/p95/p99={percentile(coldProbes, 0.50)}/{percentile(coldProbes, 0.95)}/{percentile(coldProbes, 0.99)}; warm probes/query={percentile(warmProbes, 0.50)}/{percentile(warmProbes, 0.95)}/{percentile(warmProbes, 0.99)}.");
            report("cold", coldTimes, coldAllocations);
            report("warm", warmTimes, warmAllocations);

            foreach (ProbeGlyphStore store in stores)
                store.Dispose();
        }

        private static void runNestedFallbackScenario(int sourceCount, int sampleCount)
        {
            var renderer = new DummyRenderer();
            using var rootFontStore = new FontStore(renderer, null!, 100, TextureFilteringMode.Linear);
            using var fallbackFontStore = new FontStore(renderer, null!, 100, TextureFilteringMode.Linear);
            var rootStores = new List<ProbeGlyphStore>(sourceCount);
            var fallbackStore = new ProbeGlyphStore("BundledBasic", isTarget: true);

            for (int i = 0; i < sourceCount; i++)
            {
                var store = new ProbeGlyphStore($"Decoy{i:D2}-{target_font_name}", isTarget: false);
                rootStores.Add(store);
                rootFontStore.AddTextureSource(store);
            }

            fallbackFontStore.AddTextureSource(fallbackStore);
            rootFontStore.AddStore(fallbackFontStore);

            var loadTimeout = System.Diagnostics.Stopwatch.StartNew();
            bool allStoresLoaded = false;

            while (!allStoresLoaded && loadTimeout.Elapsed < TimeSpan.FromSeconds(5))
            {
                allStoresLoaded = fallbackStore.IsLoaded;

                foreach (ProbeGlyphStore store in rootStores)
                    allStoresLoaded &= store.IsLoaded;

                if (!allStoresLoaded)
                    Thread.Sleep(1);
            }

            if (!allStoresLoaded)
                throw new TimeoutException("Nested fallback stores did not finish loading.");

            string[] workloadTexts = Enumerable.Range(sample_start - warmup_count, warmup_count + sampleCount)
                                               .Select(codepoint => new Rune(codepoint).ToString())
                                               .ToArray();
            var textBuilder = new TextBuilder(rootFontStore, new FontUsage(target_font_name, 21));

            for (int i = 0; i < warmup_count; i++)
            {
                textBuilder.Reset();
                textBuilder.AddText(workloadTexts[i]);
                verifyTextBuilderResult(textBuilder);
            }

            var coldTimes = new double[sampleCount];
            var coldAllocations = new long[sampleCount];
            var coldProbes = new int[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                int codepoint = sample_start + i;
                int probesBefore = rootStores.Sum(store => store.HasGlyphProbeCount) + fallbackStore.HasGlyphProbeCount;
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();

                textBuilder.Reset();
                textBuilder.AddText(workloadTexts[warmup_count + i]);

                coldTimes[i] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                coldAllocations[i] = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                coldProbes[i] = rootStores.Sum(store => store.HasGlyphProbeCount) + fallbackStore.HasGlyphProbeCount - probesBefore;
                verifyTextBuilderResult(textBuilder);
            }

            var warmTimes = new double[sampleCount];
            var warmAllocations = new long[sampleCount];
            var warmProbes = new int[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                int codepoint = sample_start + i;
                int probesBefore = rootStores.Sum(store => store.HasGlyphProbeCount) + fallbackStore.HasGlyphProbeCount;
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();

                textBuilder.Reset();
                textBuilder.AddText(workloadTexts[warmup_count + i]);

                warmTimes[i] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                warmAllocations[i] = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                warmProbes[i] = rootStores.Sum(store => store.HasGlyphProbeCount) + fallbackStore.HasGlyphProbeCount - probesBefore;
                verifyTextBuilderResult(textBuilder);
            }

            Console.WriteLine(
                $"TextBuilder fallback; root sources={sourceCount}; cold probes/layout p50/p95/p99={percentile(coldProbes, 0.50)}/{percentile(coldProbes, 0.95)}/{percentile(coldProbes, 0.99)}; warm probes/layout={percentile(warmProbes, 0.50)}/{percentile(warmProbes, 0.95)}/{percentile(warmProbes, 0.99)}.");
            report("TextBuilder fallback cold", coldTimes, coldAllocations);
            report("TextBuilder fallback warm", warmTimes, warmAllocations);

            foreach (ProbeGlyphStore store in rootStores)
                store.Dispose();

            fallbackStore.Dispose();
        }

        private static void verifyTextBuilderResult(TextBuilder textBuilder)
        {
            if (textBuilder.Characters.Count != 1)
                throw new InvalidOperationException("A single-Rune fallback layout should produce exactly one glyph.");
        }

        private static void verifyResult(ITexturedCharacterGlyph? glyph, bool expectGlyph)
        {
            if ((glyph != null) != expectGlyph)
                throw new InvalidOperationException($"Unexpected FontStore lookup result; expected glyph={expectGlyph}.");
        }

        private static void report(string phase, double[] times, long[] allocations)
        {
            double[] sortedTimes = (double[])times.Clone();
            long[] sortedAllocations = (long[])allocations.Clone();
            Array.Sort(sortedTimes);
            Array.Sort(sortedAllocations);

            Console.WriteLine(FormattableString.Invariant(
                $"{phase}: lookup ms p50/p95/p99={percentile(sortedTimes, 0.50):F6}/{percentile(sortedTimes, 0.95):F6}/{percentile(sortedTimes, 0.99):F6}; managed B/op p50/p95/p99={percentile(sortedAllocations, 0.50)}/{percentile(sortedAllocations, 0.95)}/{percentile(sortedAllocations, 0.99)}; mean={allocations.Average():F2}."));
        }

        private static double percentile(double[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];

        private static int percentile(int[] values, double fraction)
        {
            int[] sortedValues = (int[])values.Clone();
            Array.Sort(sortedValues);
            return sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];
        }

        private static long percentile(long[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];

        private sealed class ProbeGlyphStore : IGlyphStore, IResourceStore<TextureUpload>
        {
            private readonly bool isTarget;
            private int isLoaded;

            public string FontName { get; }

            public float? Baseline => 0;

            public int HasGlyphProbeCount { get; private set; }

            public bool IsLoaded => Volatile.Read(ref isLoaded) != 0;

            public ProbeGlyphStore(string fontName, bool isTarget)
            {
                FontName = fontName;
                this.isTarget = isTarget;
            }

            public Task LoadFontAsync()
            {
                Volatile.Write(ref isLoaded, 1);
                return Task.CompletedTask;
            }

            public bool HasGlyph(char c) => HasGlyph((int)c);

            public bool HasGlyph(int codepoint)
            {
                HasGlyphProbeCount++;
                return containsGlyph(codepoint);
            }

            public CharacterGlyph? Get(char character) => Get((int)character);

            public CharacterGlyph? Get(int codepoint)
                => containsGlyph(codepoint) ? new CharacterGlyph(codepoint, 0, 0, 1, 0, this) : null;

            public int GetKerning(char left, char right) => 0;

            public int GetKerning(int leftCodepoint, int rightCodepoint) => 0;

#nullable disable
            CharacterGlyph IResourceStore<CharacterGlyph>.Get(string name)
                => tryParseCodepoint(name, out int codepoint) ? Get(codepoint) : null;

            Task<CharacterGlyph> IResourceStore<CharacterGlyph>.GetAsync(string name, CancellationToken cancellationToken)
                => Task.FromResult(((IResourceStore<CharacterGlyph>)this).Get(name));

            TextureUpload IResourceStore<TextureUpload>.Get(string name)
            {
                if (!tryParseCodepoint(name, out int codepoint) || !containsGlyph(codepoint))
                    return null;

                return new TextureUpload(new RgbaImage(1, 1, new Rgba32(255, 255, 255)));
            }

            Task<TextureUpload> IResourceStore<TextureUpload>.GetAsync(string name, CancellationToken cancellationToken)
                => Task.FromResult(((IResourceStore<TextureUpload>)this).Get(name));
#nullable restore

            public Stream? GetStream(string name) => null;

            public IEnumerable<string> GetAvailableResources() => Array.Empty<string>();

            public void Dispose()
            {
            }

            private bool containsGlyph(int codepoint) => IsLoaded && isTarget && Rune.IsValid(codepoint);

            private static bool tryParseCodepoint(string name, out int codepoint)
            {
                int separator = name.LastIndexOf('/');
                string suffix = separator >= 0 ? name[(separator + 1)..] : name;

                if (suffix.Length == 1)
                {
                    codepoint = suffix[0];
                    return true;
                }

                return int.TryParse(suffix, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out codepoint);
            }
        }
    }
}
