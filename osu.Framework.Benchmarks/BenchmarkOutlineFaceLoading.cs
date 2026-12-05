// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkOutlineFaceLoading
    {
        private const string font_asset_name = "Fonts/Roboto/Roboto";
        private const string font_instance = "Roboto-Regular";
        private const int default_sample_count = 100;
        private const int minimum_sample_count = 30;
        private const int maximum_sample_count = 5000;

        public static void RunOnce(string[] args)
        {
            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;
            bool firstFaceInProcess = mode is "first" or "first-nested";
            bool nestedScheduling = mode is "nested" or "first-nested";
            bool compareScheduling = mode == "compare";
            bool namedMode = mode is "first" or "nested" or "first-nested" or "compare";

            if ((firstFaceInProcess && args.Length != 1)
                || (namedMode && !firstFaceInProcess && (args.Length > 2 || (args.Length == 2 && !isValidSampleCount(args[1]))))
                || (!namedMode && (args.Length > 1 || (args.Length == 1 && !isValidSampleCount(args[0])))))
            {
                throw new ArgumentException($"Usage: --outline-face-loading [samples: {minimum_sample_count}..{maximum_sample_count}|first|nested [samples]|first-nested|compare [samples]]");
            }

            int sampleCount = firstFaceInProcess
                ? 1
                : namedMode
                    ? args.Length == 2 ? int.Parse(args[1], CultureInfo.InvariantCulture) : default_sample_count
                    : args.Length == 0 ? default_sample_count : int.Parse(args[0], CultureInfo.InvariantCulture);
            using var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));

            if (compareScheduling)
            {
                runSchedulingComparison(resources, sampleCount);
                return;
            }

            if (!firstFaceInProcess)
            {
                for (int i = 0; i < 4; i++)
                    _ = measure(resources, nestedScheduling);
            }

            collectGarbage();
            long managedHeapBefore = GC.GetTotalMemory(forceFullCollection: true);
            var samples = new FaceLoadMeasurement[sampleCount];

            for (int i = 0; i < samples.Length; i++)
                samples[i] = measure(resources, nestedScheduling);

            collectGarbage();
            long managedHeapAfter = GC.GetTotalMemory(forceFullCollection: true);

            Console.WriteLine(
                $"FreeType face lifecycle; embedded variable {font_instance} TTF; {(nestedScheduling ? "FontStore-style outer Task.Run plus OutlineFont.LoadAsync task" : "direct OutlineFont.LoadAsync")}; {(firstFaceInProcess ? "first face in process, no face warmup" : "new face per sample, 4 warmup samples")}; samples={sampleCount}; no glyph cache/GPU.");

            if (firstFaceInProcess)
            {
                FaceLoadMeasurement first = samples[0];
                reportSingle("LoadAsync round-trip: face open + table parsing", first.FaceLoadMilliseconds);
                reportSingle("Variation decode + glyph index/metrics", first.VariationAndMetricsMilliseconds);
                reportSingle("First R8 glyph rasterization", first.RasterizationMilliseconds);
                reportSingle("First face through dispose (includes type initialization)", first.TotalMilliseconds);
                reportAllocationSingle(first.AllocatedBytes);
            }
            else
            {
                report("LoadAsync round-trip: face open + table parsing", samples.Select(sample => sample.FaceLoadMilliseconds).ToArray());
                report("Variation decode + glyph index/metrics", samples.Select(sample => sample.VariationAndMetricsMilliseconds).ToArray());
                report("First R8 glyph rasterization", samples.Select(sample => sample.RasterizationMilliseconds).ToArray());
                report("Face load through dispose", samples.Select(sample => sample.TotalMilliseconds).ToArray());
                reportAllocations(samples.Select(sample => sample.AllocatedBytes).ToArray());
            }

            Console.WriteLine(FormattableString.Invariant(
                $"Managed heap net delta after full GC (approx.; includes first-use/runtime caches, excludes native FreeType allocations): {managedHeapAfter - managedHeapBefore:N0} B."));
        }

        private static FaceLoadMeasurement measure(ResourceStore<byte[]> resources, bool nestedScheduling)
        {
            long totalStartedAt = Stopwatch.GetTimestamp();
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            double faceLoadMilliseconds;
            double variationAndMetricsMilliseconds;
            double rasterizationMilliseconds;
            OutlineFont? font = null;

            try
            {
                var loadedFont = new OutlineFont(resources, font_asset_name) { Resolution = 100 };
                font = loadedFont;
                long faceLoadStartedAt = Stopwatch.GetTimestamp();
                Task loadTask = nestedScheduling ? Task.Run(() => loadedFont.LoadAsync()) : loadedFont.LoadAsync();
                loadTask.GetAwaiter().GetResult();
                faceLoadMilliseconds = Stopwatch.GetElapsedTime(faceLoadStartedAt).TotalMilliseconds;

                long variationStartedAt = Stopwatch.GetTimestamp();
                RawFontVariation? variation = loadedFont.DecodeFontVariation(new FontVariation { NamedInstance = font_instance });
                uint glyphIndex = loadedFont.GetGlyphIndex('A');

                if (glyphIndex == 0 || loadedFont.GetMetrics(glyphIndex, variation) == null)
                    throw new InvalidOperationException("The embedded Roboto face does not provide glyph metrics for 'A'.");

                variationAndMetricsMilliseconds = Stopwatch.GetElapsedTime(variationStartedAt).TotalMilliseconds;

                long rasterStartedAt = Stopwatch.GetTimestamp();
                using GlyphCoverageUpload coverage = loadedFont.RasterizeGlyphCoverage(glyphIndex, variation)
                                                     ?? throw new InvalidOperationException("The embedded Roboto glyph did not produce R8 coverage.");
                if (coverage.Data.IsEmpty)
                    throw new InvalidOperationException("The embedded Roboto glyph produced empty R8 coverage.");

                rasterizationMilliseconds = Stopwatch.GetElapsedTime(rasterStartedAt).TotalMilliseconds;
            }
            finally
            {
                font?.Dispose();
            }

            return new FaceLoadMeasurement(
                faceLoadMilliseconds,
                variationAndMetricsMilliseconds,
                rasterizationMilliseconds,
                Stopwatch.GetElapsedTime(totalStartedAt).TotalMilliseconds,
                GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore);
        }

        private static void runSchedulingComparison(ResourceStore<byte[]> resources, int sampleCount)
        {
            for (int i = 0; i < 4; i++)
            {
                _ = measure(resources, nestedScheduling: false);
                _ = measure(resources, nestedScheduling: true);
            }

            collectGarbage();
            var directSamples = new FaceLoadMeasurement[sampleCount];
            var nestedSamples = new FaceLoadMeasurement[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                if ((i & 1) == 0)
                {
                    directSamples[i] = measure(resources, nestedScheduling: false);
                    nestedSamples[i] = measure(resources, nestedScheduling: true);
                }
                else
                {
                    nestedSamples[i] = measure(resources, nestedScheduling: true);
                    directSamples[i] = measure(resources, nestedScheduling: false);
                }
            }

            Console.WriteLine(
                $"Interleaved face-load scheduling A/B; embedded variable {font_instance} TTF; {sampleCount} samples/path; 4 direct+nested warmup pairs; no glyph cache/GPU.");
            reportComparison("Direct OutlineFont.LoadAsync", directSamples);
            reportComparison("FontStore-style outer Task.Run + OutlineFont.LoadAsync", nestedSamples);
        }

        private static void reportComparison(string label, FaceLoadMeasurement[] samples)
        {
            report($"{label} face open + table parsing", samples.Select(sample => sample.FaceLoadMilliseconds).ToArray());
            report($"{label} through dispose", samples.Select(sample => sample.TotalMilliseconds).ToArray());
            reportAllocations(samples.Select(sample => sample.AllocatedBytes).ToArray());
        }

        private static bool isValidSampleCount(string value)
            => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int sampleCount)
               && sampleCount >= minimum_sample_count
               && sampleCount <= maximum_sample_count;

        private static void report(string label, double[] values)
        {
            Array.Sort(values);
            Console.WriteLine(FormattableString.Invariant(
                $"{label} ms p50/p95/p99={percentile(values, 0.50):F4}/{percentile(values, 0.95):F4}/{percentile(values, 0.99):F4}."));
        }

        private static void reportSingle(string label, double value)
            => Console.WriteLine(FormattableString.Invariant($"{label} ms={value:F4}."));

        private static void reportAllocations(long[] values)
        {
            Array.Sort(values);
            Console.WriteLine(FormattableString.Invariant(
                $"Managed B/sample p50/p95/p99={percentile(values, 0.50):N0}/{percentile(values, 0.95):N0}/{percentile(values, 0.99):N0}; mean={values.Average():F0}."));
        }

        private static void reportAllocationSingle(long value)
            => Console.WriteLine(FormattableString.Invariant($"Managed B for first face sample={value:N0}."));

        private static void collectGarbage()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private static double percentile(double[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];

        private static long percentile(long[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];

        private readonly record struct FaceLoadMeasurement(
            double FaceLoadMilliseconds,
            double VariationAndMetricsMilliseconds,
            double RasterizationMilliseconds,
            double TotalMilliseconds,
            long AllocatedBytes);
    }
}
