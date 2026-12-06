// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkOutlineRasterization
    {
        private const string font_asset_name = "Fonts/Roboto/Roboto";
        private const string font_instance = "Roboto-Regular";
        private const string glyph_corpus = "!\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";
        private const int default_iterations = 50;

        public static void RunOnce(string[] args)
        {
            if (args.Length > 1
                || (args.Length == 1 && (!int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedIterations)
                                         || requestedIterations < 1
                                         || requestedIterations > 1000)))
            {
                throw new ArgumentException("Usage: --outline-rasterization [iterations: 1..1000]");
            }

            int iterations = args.Length == 0 ? default_iterations : int.Parse(args[0], CultureInfo.InvariantCulture);
            var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
            var font = new OutlineFont(resources, font_asset_name) { Resolution = 100 };

            try
            {
                font.LoadAsync().GetAwaiter().GetResult();
                RawFontVariation? variation = font.DecodeFontVariation(new FontVariation { NamedInstance = font_instance });
                uint[] glyphIndices = glyph_corpus.Select(character => font.GetGlyphIndex(character)).ToArray();

                if (glyphIndices.Any(index => index == 0))
                    throw new InvalidOperationException("The embedded Roboto rasterization corpus contains a missing glyph.");

                var coverageTimes = new double[iterations * glyphIndices.Length];
                var coverageAllocations = new long[coverageTimes.Length];
                var coveragePixels = new int[coverageTimes.Length];
                var rgbaTimes = new double[coverageTimes.Length];
                var rgbaAllocations = new long[coverageTimes.Length];
                var rgbaPixels = new int[coverageTimes.Length];

                collectGarbage();
                long managedHeapBeforeCoveragePool = GC.GetTotalMemory(forceFullCollection: true);
                validateParity(font, variation, glyphIndices);

                for (int i = 0; i < 64; i++)
                {
                    uint glyphIndex = glyphIndices[i % glyphIndices.Length];
                    _ = measureCoverage(font, glyphIndex, variation);
                    _ = measureRgba(font, glyphIndex, variation);
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                int sample = 0;

                for (int iteration = 0; iteration < iterations; iteration++)
                {
                    foreach (uint glyphIndex in glyphIndices)
                    {
                        if ((iteration & 1) == 0)
                        {
                            recordCoverage(sample, glyphIndex);
                            recordRgba(sample, glyphIndex);
                        }
                        else
                        {
                            recordRgba(sample, glyphIndex);
                            recordCoverage(sample, glyphIndex);
                        }

                        sample++;
                    }
                }

                Console.WriteLine(
                    $"Outline rasterization only; embedded {font_instance} TTF; glyphs={glyphIndices.Length}; interleaved samples={sample}; iterations={iterations}; no raster cache/GPU upload.");
                report("R8 coverage", coverageTimes, coverageAllocations, coveragePixels);
                report("Legacy RGBA", rgbaTimes, rgbaAllocations, rgbaPixels);
                collectGarbage();
                long managedHeapAfterCoveragePool = GC.GetTotalMemory(forceFullCollection: true);
                Console.WriteLine(FormattableString.Invariant(
                    $"Managed heap retained by coverage parity/warmup/samples (approx., after full GC): {managedHeapAfterCoveragePool - managedHeapBeforeCoveragePool:N0} B."));
                reportPaddedUploadPacking(font, variation, glyphIndices, iterations);

                void recordCoverage(int sampleIndex, uint glyphIndex)
                {
                    var measurement = measureCoverage(font, glyphIndex, variation);
                    coverageTimes[sampleIndex] = measurement.ElapsedMilliseconds;
                    coverageAllocations[sampleIndex] = measurement.AllocatedBytes;
                    coveragePixels[sampleIndex] = measurement.PixelCount;
                }

                void recordRgba(int sampleIndex, uint glyphIndex)
                {
                    var measurement = measureRgba(font, glyphIndex, variation);
                    rgbaTimes[sampleIndex] = measurement.ElapsedMilliseconds;
                    rgbaAllocations[sampleIndex] = measurement.AllocatedBytes;
                    rgbaPixels[sampleIndex] = measurement.PixelCount;
                }
            }
            finally
            {
                font.Dispose();
                resources.Dispose();
            }
        }

        private static void validateParity(OutlineFont font, RawFontVariation? variation, uint[] glyphIndices)
        {
            foreach (uint glyphIndex in glyphIndices)
            {
                using GlyphCoverageUpload coverage = font.RasterizeGlyphCoverage(glyphIndex, variation)
                                                     ?? throw new InvalidOperationException($"Roboto glyph index {glyphIndex} did not produce monochrome coverage.");

                using TextureUpload rgba = font.RasterizeGlyph(glyphIndex, variation)
                                           ?? throw new InvalidOperationException($"Roboto glyph index {glyphIndex} did not produce an RGBA raster.");

                if (coverage.Width != rgba.Width || coverage.Height != rgba.Height || coverage.Data.Length != rgba.Data.Length)
                    throw new InvalidOperationException($"Raster dimensions differ for Roboto glyph index {glyphIndex}.");

                ReadOnlySpan<byte> coveragePixels = coverage.Data;
                ReadOnlySpan<Rgba32> rgbaPixels = rgba.Data;

                for (int pixel = 0; pixel < coveragePixels.Length; pixel++)
                {
                    if (coveragePixels[pixel] != rgbaPixels[pixel].A)
                        throw new InvalidOperationException($"Coverage differs from the RGBA alpha channel for Roboto glyph index {glyphIndex} at pixel {pixel}.");
                }
            }
        }

        private static RasterMeasurement measureCoverage(OutlineFont font, uint glyphIndex, RawFontVariation? variation)
        {
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long startedAt = Stopwatch.GetTimestamp();
            using GlyphCoverageUpload coverage = font.RasterizeGlyphCoverage(glyphIndex, variation)
                                                 ?? throw new InvalidOperationException($"Roboto glyph index {glyphIndex} did not produce monochrome coverage.");
            double elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

            return new RasterMeasurement(elapsedMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore, coverage.Data.Length);
        }

        private static RasterMeasurement measureRgba(OutlineFont font, uint glyphIndex, RawFontVariation? variation)
        {
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long startedAt = Stopwatch.GetTimestamp();
            TextureUpload? upload = font.RasterizeGlyph(glyphIndex, variation);
            if (upload == null)
                throw new InvalidOperationException($"Roboto glyph index {glyphIndex} did not produce an RGBA raster.");

            int pixelCount = upload.Data.Length;
            upload.Dispose();
            double elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

            return new RasterMeasurement(elapsedMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore, pixelCount);
        }

        private static void report(string label, double[] times, long[] allocations, int[] pixelCounts)
        {
            double[] sortedTimes = (double[])times.Clone();
            long[] sortedAllocations = (long[])allocations.Clone();
            Array.Sort(sortedTimes);
            Array.Sort(sortedAllocations);
            long totalPayloadBytes = pixelCounts.Sum(count => (long)count * (label == "R8 coverage" ? 1 : 4));

            Console.WriteLine(FormattableString.Invariant(
                $"{label}: raster ms p50/p95/p99={percentile(sortedTimes, 0.50):F6}/{percentile(sortedTimes, 0.95):F6}/{percentile(sortedTimes, 0.99):F6}; managed B/op p50/p95/p99={percentile(sortedAllocations, 0.50)}/{percentile(sortedAllocations, 0.95)}/{percentile(sortedAllocations, 0.99)}; mean B/op={allocations.Average():F2}; output payload={totalPayloadBytes:N0} B/batch."));
        }

        private static void reportPaddedUploadPacking(OutlineFont font, RawFontVariation? variation, uint[] glyphIndices, int iterations)
        {
            const int padding = 4;
            var sources = new PaddedGlyphSource[glyphIndices.Length];

            for (int i = 0; i < glyphIndices.Length; i++)
            {
                using GlyphCoverageUpload coverage = font.RasterizeGlyphCoverage(glyphIndices[i], variation)
                                                     ?? throw new InvalidOperationException($"Roboto glyph index {glyphIndices[i]} did not produce coverage.");

                sources[i] = new PaddedGlyphSource(coverage.Width, coverage.Height, coverage.Data.ToArray());
            }

            int sampleCount = iterations * sources.Length;
            var allocatedPackingTimes = new double[sampleCount];
            var allocatedPackingBytes = new long[sampleCount];
            var pooledPackingTimes = new double[sampleCount];
            var pooledPackingBytes = new long[sampleCount];

            for (int i = 0; i < sources.Length * 2; i++)
            {
                _ = measurePaddedUpload(sources[i % sources.Length], usePool: false);
                _ = measurePaddedUpload(sources[i % sources.Length], usePool: true);
            }

            collectGarbage();
            long managedHeapBeforePaddedPool = GC.GetTotalMemory(forceFullCollection: true);
            int sample = 0;

            for (int iteration = 0; iteration < iterations; iteration++)
            {
                foreach (PaddedGlyphSource source in sources)
                {
                    PaddedPackingMeasurement allocated;
                    PaddedPackingMeasurement pooled;

                    if ((iteration & 1) == 0)
                    {
                        allocated = measurePaddedUpload(source, usePool: false);
                        pooled = measurePaddedUpload(source, usePool: true);
                    }
                    else
                    {
                        pooled = measurePaddedUpload(source, usePool: true);
                        allocated = measurePaddedUpload(source, usePool: false);
                    }

                    allocatedPackingTimes[sample] = allocated.ElapsedMilliseconds;
                    allocatedPackingBytes[sample] = allocated.AllocatedBytes;
                    pooledPackingTimes[sample] = pooled.ElapsedMilliseconds;
                    pooledPackingBytes[sample] = pooled.AllocatedBytes;
                    sample++;
                }
            }

            collectGarbage();
            long managedHeapAfterPaddedPool = GC.GetTotalMemory(forceFullCollection: true);

            Console.WriteLine($"Padded upload packing only; same {sources.Length} Roboto R8 coverages; {sampleCount} interleaved samples; padding={padding}; no GPU upload.");
            reportPacking("Allocated padded buffer", allocatedPackingTimes, allocatedPackingBytes);
            reportPacking("ArrayPool padded buffer", pooledPackingTimes, pooledPackingBytes);
            Console.WriteLine(FormattableString.Invariant(
                $"Managed heap delta across padded-buffer samples after pool warmup (approx., after full GC): {managedHeapAfterPaddedPool - managedHeapBeforePaddedPool:N0} B."));
            reportQueuedPaddedUploadPacking(sources, iterations);

            PaddedPackingMeasurement measurePaddedUpload(PaddedGlyphSource source, bool usePool)
            {
                int paddedWidth = source.Width + padding * 2;
                int paddedHeight = source.Height + padding * 2;
                int dataLength = checked(paddedWidth * paddedHeight);
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                byte[] destination = usePool ? ArrayPool<byte>.Shared.Rent(dataLength) : new byte[dataLength];

                try
                {
                    Span<byte> target = destination.AsSpan(0, dataLength);

                    if (usePool)
                        target.Clear();

                    for (int row = 0; row < source.Height; row++)
                    {
                        source.Coverage.AsSpan(row * source.Width, source.Width)
                              .CopyTo(target.Slice((row + padding) * paddedWidth + padding, source.Width));
                    }

                    _ = target[dataLength / 2];
                }
                finally
                {
                    if (usePool)
                        ArrayPool<byte>.Shared.Return(destination);
                }

                return new PaddedPackingMeasurement(
                    Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                    GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
            }
        }

        private static void reportPacking(string label, double[] times, long[] allocations)
        {
            Array.Sort(times);
            Array.Sort(allocations);

            Console.WriteLine(FormattableString.Invariant(
                $"{label}: packing us p50/p95/p99={percentile(times, 0.50) * 1000:F3}/{percentile(times, 0.95) * 1000:F3}/{percentile(times, 0.99) * 1000:F3}; managed B/op p50/p95/p99={percentile(allocations, 0.50)}/{percentile(allocations, 0.95)}/{percentile(allocations, 0.99)}; mean={allocations.Average():F2}."));
        }

        private static void reportQueuedPaddedUploadPacking(PaddedGlyphSource[] sources, int iterations)
        {
            var allocatedTimes = new double[iterations];
            var allocatedBytes = new long[iterations];
            var pooledTimes = new double[iterations];
            var pooledBytes = new long[iterations];
            var queuedBuffers = new byte[sources.Length][];

            _ = measureBatch(usePool: true);
            collectGarbage();
            long managedHeapBeforePooledCycles = GC.GetTotalMemory(forceFullCollection: true);

            for (int iteration = 0; iteration < iterations; iteration++)
            {
                PaddedBatchMeasurement allocated;
                PaddedBatchMeasurement pooled;

                if ((iteration & 1) == 0)
                {
                    allocated = measureBatch(usePool: false);
                    pooled = measureBatch(usePool: true);
                }
                else
                {
                    pooled = measureBatch(usePool: true);
                    allocated = measureBatch(usePool: false);
                }

                allocatedTimes[iteration] = allocated.ElapsedMilliseconds / sources.Length;
                allocatedBytes[iteration] = allocated.AllocatedBytes / sources.Length;
                pooledTimes[iteration] = pooled.ElapsedMilliseconds / sources.Length;
                pooledBytes[iteration] = pooled.AllocatedBytes / sources.Length;
            }

            collectGarbage();
            long managedHeapAfterPooledCycles = GC.GetTotalMemory(forceFullCollection: true);

            Console.WriteLine(
                $"Padded upload batch reuse; {sources.Length} glyphs/batch; {iterations} batches/mode; buffers remain queued until batch end, then pooled buffers are returned on a worker thread.");
            reportPacking("Allocated buffer batches", allocatedTimes, allocatedBytes);
            reportPacking("ArrayPool buffer batches", pooledTimes, pooledBytes);
            Console.WriteLine(FormattableString.Invariant(
                $"Managed heap delta across queued pool cycles after initial warmup (approx.; excludes native/staging memory): {managedHeapAfterPooledCycles - managedHeapBeforePooledCycles:N0} B."));

            PaddedBatchMeasurement measureBatch(bool usePool)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();

                for (int i = 0; i < sources.Length; i++)
                {
                    PaddedGlyphSource source = sources[i];
                    int paddedWidth = source.Width + 8;
                    int paddedHeight = source.Height + 8;
                    int dataLength = checked(paddedWidth * paddedHeight);
                    byte[] destination = usePool ? ArrayPool<byte>.Shared.Rent(dataLength) : new byte[dataLength];
                    Span<byte> target = destination.AsSpan(0, dataLength);

                    if (usePool)
                        target.Clear();

                    for (int row = 0; row < source.Height; row++)
                    {
                        source.Coverage.AsSpan(row * source.Width, source.Width)
                              .CopyTo(target.Slice((row + 4) * paddedWidth + 4, source.Width));
                    }

                    queuedBuffers[i] = destination;
                }

                double elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

                if (usePool)
                {
                    Task.Run(() =>
                    {
                        foreach (byte[] buffer in queuedBuffers)
                            ArrayPool<byte>.Shared.Return(buffer);
                    }).GetAwaiter().GetResult();
                }
                else
                    Array.Clear(queuedBuffers);

                return new PaddedBatchMeasurement(elapsedMilliseconds, allocatedBytes);
            }
        }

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

        private readonly record struct RasterMeasurement(double ElapsedMilliseconds, long AllocatedBytes, int PixelCount);

        private readonly record struct PaddedGlyphSource(int Width, int Height, byte[] Coverage);

        private readonly record struct PaddedPackingMeasurement(double ElapsedMilliseconds, long AllocatedBytes);

        private readonly record struct PaddedBatchMeasurement(double ElapsedMilliseconds, long AllocatedBytes);
    }
}
