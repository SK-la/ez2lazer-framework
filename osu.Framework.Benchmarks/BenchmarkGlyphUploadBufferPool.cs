// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkGlyphUploadBufferPool
    {
        private const string font_asset_name = "Fonts/Roboto/Roboto";
        private const string font_instance = "Roboto-Regular";
        private const string glyph_corpus = "!\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";
        private const int padding = 4;
        private const int default_iterations = 50;

        public static void RunOnce(string[] args)
        {
            if (args.Length > 2
                || args.Length == 0
                || !Enum.TryParse(args[0], ignoreCase: true, out BufferMode mode)
                || !Enum.IsDefined(mode)
                || (args.Length == 2 && (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedIterations)
                                         || requestedIterations < 1
                                         || requestedIterations > 1000)))
            {
                throw new ArgumentException("Usage: --glyph-upload-buffer-pool <allocated|arraypool|bounded> [iterations: 1..1000]");
            }

            int iterations = args.Length == 1 ? default_iterations : int.Parse(args[1], CultureInfo.InvariantCulture);
            var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
            var font = new OutlineFont(resources, font_asset_name) { Resolution = 100 };

            try
            {
                font.LoadAsync().GetAwaiter().GetResult();
                RawFontVariation? variation = font.DecodeFontVariation(new FontVariation { NamedInstance = font_instance });
                PaddedGlyphSource[] sources = rasterizeSources(font, variation);
                var queuedBuffers = new byte[sources.Length][];
                ArrayPool<byte>? arrayPool = mode == BufferMode.ArrayPool
                    ? ArrayPool<byte>.Create(maxArrayLength: 1 << 20, maxArraysPerBucket: sources.Length * 2)
                    : null;
                var boundedPool = mode == BufferMode.Bounded ? new ExactSizeUploadBufferPool() : null;

                collectGarbage();
                long heapBeforeFirstBatch = GC.GetTotalMemory(forceFullCollection: true);
                BatchMeasurement first = measureBatch(mode, sources, queuedBuffers, arrayPool, boundedPool);
                collectGarbage();
                long heapAfterFirstBatch = GC.GetTotalMemory(forceFullCollection: true);

                var producerTimes = new double[iterations];
                var completionTimes = new double[iterations];
                var producerAllocations = new long[iterations];
                var processAllocations = new long[iterations];

                for (int i = 0; i < iterations; i++)
                {
                    BatchMeasurement sample = measureBatch(mode, sources, queuedBuffers, arrayPool, boundedPool);
                    producerTimes[i] = sample.ProducerMilliseconds;
                    completionTimes[i] = sample.CompletionMilliseconds;
                    producerAllocations[i] = sample.ProducerAllocatedBytes;
                    processAllocations[i] = sample.ProcessAllocatedBytes;
                }

                Console.WriteLine(
                    $"Queued R8 padded-buffer probe; mode={mode}; embedded {font_instance}; glyphs={sources.Length}; padding={padding}; first batch plus {iterations} repeated batches; each batch remains queued until buffers are returned on a worker thread.");
                Console.WriteLine(FormattableString.Invariant(
                    $"First batch: producer={first.ProducerMilliseconds * 1000:F3} us ({first.ProducerAllocatedBytes:N0} B producer allocation); producer-to-return={first.CompletionMilliseconds * 1000:F3} us ({first.ProcessAllocatedBytes:N0} B process-wide allocation)."));
                Console.WriteLine(FormattableString.Invariant(
                    $"Managed heap net delta after first batch/full GC (approx., includes runtime caches): {heapAfterFirstBatch - heapBeforeFirstBatch:N0} B."));

                if (boundedPool != null)
                    Console.WriteLine(FormattableString.Invariant(
                        $"Bounded exact-size pool retained after first batch: {boundedPool.RetainedBytes:N0} B in {boundedPool.BucketCount:N0} size buckets (4 MiB cap, 32 buffers/size cap)."));

                report("Repeated batches producer", producerTimes, producerAllocations, sources.Length);
                report("Repeated batches producer-to-return", completionTimes, processAllocations, sources.Length);

                if (boundedPool != null)
                    Console.WriteLine(FormattableString.Invariant(
                        $"Bounded exact-size pool retained after repeated batches: {boundedPool.RetainedBytes:N0} B in {boundedPool.BucketCount:N0} size buckets."));
            }
            finally
            {
                font.Dispose();
                resources.Dispose();
            }
        }

        private static PaddedGlyphSource[] rasterizeSources(OutlineFont font, RawFontVariation? variation)
        {
            var sources = new PaddedGlyphSource[glyph_corpus.Length];

            for (int i = 0; i < glyph_corpus.Length; i++)
            {
                using GlyphCoverageUpload coverage = font.RasterizeGlyphCoverage(font.GetGlyphIndex(glyph_corpus[i]), variation)
                                                     ?? throw new InvalidOperationException($"Roboto glyph '{glyph_corpus[i]}' did not produce coverage.");
                sources[i] = new PaddedGlyphSource(coverage.Width, coverage.Height, coverage.Data.ToArray());
            }

            return sources;
        }

        private static BatchMeasurement measureBatch(BufferMode mode, PaddedGlyphSource[] sources, byte[][] queuedBuffers, ArrayPool<byte>? arrayPool, ExactSizeUploadBufferPool? boundedPool)
        {
            long threadAllocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long processAllocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            long startedAt = Stopwatch.GetTimestamp();

            for (int i = 0; i < sources.Length; i++)
            {
                PaddedGlyphSource source = sources[i];
                int uploadWidth = source.Width + padding * 2;
                int uploadHeight = source.Height + padding * 2;
                int dataLength = checked(uploadWidth * uploadHeight);
                bool clearBuffer;
                byte[] destination;

                switch (mode)
                {
                    case BufferMode.Allocated:
                        destination = new byte[dataLength];
                        clearBuffer = false;
                        break;

                    case BufferMode.ArrayPool:
                        destination = arrayPool!.Rent(dataLength);
                        clearBuffer = true;
                        break;

                    case BufferMode.Bounded:
                        destination = boundedPool!.Rent(dataLength, out bool reused);
                        clearBuffer = reused;
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(nameof(mode));
                }

                Span<byte> target = destination.AsSpan(0, dataLength);
                if (clearBuffer)
                    target.Clear();

                for (int row = 0; row < source.Height; row++)
                {
                    source.Coverage.AsSpan(row * source.Width, source.Width)
                          .CopyTo(target.Slice((row + padding) * uploadWidth + padding, source.Width));
                }

                queuedBuffers[i] = destination;
            }

            double producerMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            long producerAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - threadAllocatedBefore;

            Task.Run(() =>
            {
                foreach (byte[] buffer in queuedBuffers)
                {
                    if (mode == BufferMode.Allocated)
                        continue;

                    if (mode == BufferMode.ArrayPool)
                        arrayPool!.Return(buffer);
                    else
                        boundedPool!.Return(buffer);
                }

                if (mode == BufferMode.Allocated)
                    Array.Clear(queuedBuffers);
            }).GetAwaiter().GetResult();

            double completionMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            long processAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - processAllocatedBefore;
            return new BatchMeasurement(producerMilliseconds, completionMilliseconds, producerAllocatedBytes, processAllocatedBytes);
        }

        private static void report(string label, double[] times, long[] allocations, int glyphsPerBatch)
        {
            Array.Sort(times);
            Array.Sort(allocations);

            Console.WriteLine(FormattableString.Invariant(
                $"{label}: batch us p50/p95/p99={percentile(times, 0.50) * 1000:F3}/{percentile(times, 0.95) * 1000:F3}/{percentile(times, 0.99) * 1000:F3}; us/glyph={percentile(times, 0.50) * 1000 / glyphsPerBatch:F3}/{percentile(times, 0.95) * 1000 / glyphsPerBatch:F3}/{percentile(times, 0.99) * 1000 / glyphsPerBatch:F3}; managed B/batch p50/p95/p99={percentile(allocations, 0.50):N0}/{percentile(allocations, 0.95):N0}/{percentile(allocations, 0.99):N0}; B/glyph={percentile(allocations, 0.50) / glyphsPerBatch:F1}/{percentile(allocations, 0.95) / glyphsPerBatch:F1}/{percentile(allocations, 0.99) / glyphsPerBatch:F1}."));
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

        private enum BufferMode
        {
            Allocated,
            ArrayPool,
            Bounded,
        }

        private readonly record struct PaddedGlyphSource(int Width, int Height, byte[] Coverage);

        private readonly record struct BatchMeasurement(double ProducerMilliseconds, double CompletionMilliseconds, long ProducerAllocatedBytes, long ProcessAllocatedBytes);

        private sealed class ExactSizeUploadBufferPool
        {
            private const long retained_byte_limit = 4 * 1024 * 1024;
            private const int max_bucket_count = 256;
            private const int max_buffers_per_bucket = 32;

            private readonly object sync = new object();
            private readonly Dictionary<int, Stack<byte[]>> buffersByLength = new Dictionary<int, Stack<byte[]>>();
            private long retainedBytes;

            public long RetainedBytes
            {
                get
                {
                    lock (sync)
                        return retainedBytes;
                }
            }

            public int BucketCount
            {
                get
                {
                    lock (sync)
                        return buffersByLength.Count;
                }
            }

            public byte[] Rent(int length, out bool reused)
            {
                lock (sync)
                {
                    if (buffersByLength.TryGetValue(length, out Stack<byte[]>? available) && available.Count > 0)
                    {
                        retainedBytes -= length;
                        reused = true;
                        return available.Pop();
                    }
                }

                reused = false;
                return new byte[length];
            }

            public void Return(byte[] buffer)
            {
                lock (sync)
                {
                    if (buffer.Length > retained_byte_limit || retainedBytes + buffer.Length > retained_byte_limit)
                        return;

                    if (!buffersByLength.TryGetValue(buffer.Length, out Stack<byte[]>? available))
                    {
                        if (buffersByLength.Count >= max_bucket_count)
                            return;

                        buffersByLength.Add(buffer.Length, available = new Stack<byte[]>(max_buffers_per_bucket));
                    }

                    if (available.Count >= max_buffers_per_bucket)
                        return;

                    available.Push(buffer);
                    retainedBytes += buffer.Length;
                }
            }
        }
    }
}
