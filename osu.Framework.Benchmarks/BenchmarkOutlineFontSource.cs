// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Testing;
using osu.Framework.Text;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkOutlineFontSource
    {
        private const string font_asset_name = "Fonts/Roboto/Roboto";
        private const string font_instance = "Roboto-Regular";
        private const int default_sample_count = 100;
        private const int minimum_sample_count = 30;
        private const int maximum_sample_count = 5000;
        private const int file_materialization_sample_count = 30;
        private const int warmup_pairs = 4;

        public static void RunOnce(string[] args)
        {
            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "compare";
            bool firstSample = mode is "first-memory" or "first-file" or "first-cached";
            SourceKind[] sourceOrder = mode switch
            {
                "file-first" => [SourceKind.File, SourceKind.Memory, SourceKind.CachedFile],
                "cache-first" => [SourceKind.CachedFile, SourceKind.File, SourceKind.Memory],
                _ => [SourceKind.Memory, SourceKind.CachedFile, SourceKind.File],
            };
            bool namedMode = firstSample || mode is "compare" or "file-first" or "memory-first" or "cache-first";

            if ((firstSample && args.Length != 1)
                || (namedMode && !firstSample && (args.Length > 2 || (args.Length == 2 && !isValidSampleCount(args[1]))))
                || (!namedMode && (args.Length > 1 || (args.Length == 1 && !isValidSampleCount(args[0])))))
            {
                throw new ArgumentException(
                    $"Usage: --outline-font-source [samples: {minimum_sample_count}..{maximum_sample_count}|compare [samples]|file-first [samples]|memory-first [samples]|cache-first [samples]|first-memory|first-file|first-cached]");
            }

            int sampleCount = firstSample
                ? 1
                : namedMode
                    ? args.Length == 2 ? int.Parse(args[1], CultureInfo.InvariantCulture) : default_sample_count
                    : args.Length == 0 ? default_sample_count : int.Parse(args[0], CultureInfo.InvariantCulture);

            using var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
            byte[] fontBytes = resources.Get($"{font_asset_name}.ttf")
                               ?? throw new InvalidOperationException("The embedded Roboto variable TTF was not found.");
            using var storage = new TemporaryNativeStorage($"outline-font-source-{Guid.NewGuid():N}");
            string filePath = storage.GetFullPath("Roboto.ttf", createIfNotExisting: true);
            File.WriteAllBytes(filePath, fontBytes);
            byte[] cachedFileBytes = File.ReadAllBytes(filePath);

            if (!cachedFileBytes.AsSpan().SequenceEqual(fontBytes))
                throw new InvalidOperationException("The temporary file font does not match the embedded TTF bytes.");

            using var cachedFileResources = new ByteArrayResourceStore(cachedFileBytes);
            double[] fileMaterializationTimes = new double[file_materialization_sample_count];
            long[] fileMaterializationAllocations = new long[file_materialization_sample_count];

            for (int i = 0; i < file_materialization_sample_count; i++)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                byte[] readBytes = File.ReadAllBytes(filePath);
                fileMaterializationTimes[i] = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                fileMaterializationAllocations[i] = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

                if (!readBytes.AsSpan().SequenceEqual(fontBytes))
                    throw new InvalidOperationException("The fixed-font materialization probe returned different file bytes.");
            }

            if (firstSample)
            {
                SourceKind source = mode switch
                {
                    "first-file" => SourceKind.File,
                    "first-cached" => SourceKind.CachedFile,
                    _ => SourceKind.Memory,
                };
                FontSourceMeasurement first = measure(resources, cachedFileResources, filePath, source);
                Console.WriteLine(
                    $"First {source} font face in process; embedded variable {font_instance} TTF; source bytes={fontBytes.Length:N0}; file copy/materialization and byte verification are outside face timing; OS file cache is warm; cached-file route retains {cachedFileBytes.Length:N0} B; no OS font discovery/GPU.");
                reportSingle("LoadAsync round-trip: face open + table parsing", first.FaceLoadMilliseconds);
                reportSingle("Variation decode + glyph index/metrics", first.MetricsMilliseconds);
                reportSingle("First R8 glyph rasterization", first.R8RasterizationMilliseconds);
                reportSingle("First RGBA glyph rasterization", first.RgbaRasterizationMilliseconds);
                reportSingle("Complete face through dispose", first.TotalMilliseconds);
                reportAllocationSingle(first.AllocatedBytes);
                Console.WriteLine($"First glyph dimensions={first.GlyphWidth}x{first.GlyphHeight}; advance={first.GlyphAdvance:F3}; R8/RGBA alpha parity verified.");
                report("OS-cache-warm file read into a new byte[]", fileMaterializationTimes);
                reportAllocations("File materialization managed allocation", fileMaterializationAllocations);
                verifyFileCanBeReplaced(filePath, fontBytes);
                return;
            }

            for (int i = 0; i < warmup_pairs; i++)
            {
                foreach (SourceKind source in sourceOrder)
                    _ = measure(resources, cachedFileResources, filePath, source);
            }

            collectGarbage();
            long managedHeapBefore = GC.GetTotalMemory(forceFullCollection: true);
            long workingSetBefore = Process.GetCurrentProcess().WorkingSet64;
            var memorySamples = new FontSourceMeasurement[sampleCount];
            var fileSamples = new FontSourceMeasurement[sampleCount];
            var cachedSamples = new FontSourceMeasurement[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                for (int j = 0; j < sourceOrder.Length; j++)
                {
                    SourceKind source = sourceOrder[(j + i) % sourceOrder.Length];
                    FontSourceMeasurement measurement = measure(resources, cachedFileResources, filePath, source);

                    switch (source)
                    {
                        case SourceKind.Memory:
                            memorySamples[i] = measurement;
                            break;

                        case SourceKind.File:
                            fileSamples[i] = measurement;
                            break;

                        case SourceKind.CachedFile:
                            cachedSamples[i] = measurement;
                            break;

                        default:
                            throw new InvalidOperationException("The font-source workload is not supported.");
                    }
                }
            }

            collectGarbage();
            long managedHeapAfter = GC.GetTotalMemory(forceFullCollection: true);
            long workingSetAfter = Process.GetCurrentProcess().WorkingSet64;

            Console.WriteLine(
                $"Outline font source A/B; same {fontBytes.Length:N0} embedded variable Roboto TTF bytes; {sampleCount} interleaved new-face samples/source; {warmup_pairs} warmup samples/source; OS file cache is warm; no OS font discovery/GPU.");
            report("OS-cache-warm file read into a new byte[]", fileMaterializationTimes);
            reportAllocations("File materialization managed allocation", fileMaterializationAllocations);
            report("Embedded resource stream", memorySamples);
            report("Temporary local file stream", fileSamples);
            report("Cached file bytes via read-only MemoryStream", cachedSamples);
            Console.WriteLine($"Cached-file route retains {cachedFileBytes.Length:N0} font bytes while active.");
            Console.WriteLine(FormattableString.Invariant(
                $"Approx. managed heap net delta after full GC (all paths/runtime caches): {managedHeapAfter - managedHeapBefore:N0} B; process working-set delta (all paths/runtime caches): {Process.GetCurrentProcess().WorkingSet64 - workingSetBefore:N0} B. These are not per-source or native FreeType measurements."));

            verifyFileCanBeReplaced(filePath, fontBytes);
        }

        private static FontSourceMeasurement measure(NamespacedResourceStore<byte[]> resources, ByteArrayResourceStore cachedFileResources, string filePath, SourceKind source)
        {
            long totalStartedAt = Stopwatch.GetTimestamp();
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            double faceLoadMilliseconds;
            double metricsMilliseconds;
            double r8RasterizationMilliseconds;
            double rgbaRasterizationMilliseconds;
            long r8RasterizationAllocatedBytes;
            long rgbaRasterizationAllocatedBytes;
            int glyphWidth;
            int glyphHeight;
            float glyphAdvance;

            using (var font = createFont())
            {
                long faceLoadStartedAt = Stopwatch.GetTimestamp();
                font.LoadAsync().GetAwaiter().GetResult();
                faceLoadMilliseconds = Stopwatch.GetElapsedTime(faceLoadStartedAt).TotalMilliseconds;

                long metricsStartedAt = Stopwatch.GetTimestamp();
                RawFontVariation? variation = font.DecodeFontVariation(new FontVariation { NamedInstance = font_instance });
                uint glyphIndex = font.GetGlyphIndex('A');
                CharacterGlyph? metrics = glyphIndex == 0 ? null : font.GetMetrics(glyphIndex, variation);

                if (metrics == null)
                    throw new InvalidOperationException("The fixed Roboto face does not provide glyph metrics for 'A'.");

                metricsMilliseconds = Stopwatch.GetElapsedTime(metricsStartedAt).TotalMilliseconds;
                glyphAdvance = metrics.XAdvance;

                long r8StartedAt = Stopwatch.GetTimestamp();
                long r8AllocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                using GlyphCoverageUpload coverage = font.RasterizeGlyphCoverage(glyphIndex, variation)
                                                     ?? throw new InvalidOperationException("Roboto 'A' did not produce R8 coverage.");
                r8RasterizationMilliseconds = Stopwatch.GetElapsedTime(r8StartedAt).TotalMilliseconds;
                r8RasterizationAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - r8AllocatedBefore;
                glyphWidth = coverage.Width;
                glyphHeight = coverage.Height;

                long rgbaStartedAt = Stopwatch.GetTimestamp();
                long rgbaAllocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                using TextureUpload rgba = font.RasterizeGlyph(glyphIndex, variation)
                                           ?? throw new InvalidOperationException("Roboto 'A' did not produce an RGBA raster.");
                rgbaRasterizationMilliseconds = Stopwatch.GetElapsedTime(rgbaStartedAt).TotalMilliseconds;
                rgbaRasterizationAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - rgbaAllocatedBefore;

                if (rgba.Width != coverage.Width || rgba.Height != coverage.Height || rgba.Data.Length != coverage.Data.Length)
                    throw new InvalidOperationException("R8 and RGBA glyph raster dimensions do not match.");

                ReadOnlySpan<Rgba32> rgbaPixels = rgba.Data;

                for (int i = 0; i < coverage.Data.Length; i++)
                {
                    if (coverage.Data[i] != rgbaPixels[i].A)
                        throw new InvalidOperationException($"R8 coverage and RGBA alpha differ at pixel {i}.");
                }
            }

            return new FontSourceMeasurement(
                faceLoadMilliseconds,
                metricsMilliseconds,
                r8RasterizationMilliseconds,
                rgbaRasterizationMilliseconds,
                Stopwatch.GetElapsedTime(totalStartedAt).TotalMilliseconds,
                GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore,
                r8RasterizationAllocatedBytes,
                rgbaRasterizationAllocatedBytes,
                glyphWidth,
                glyphHeight,
                glyphAdvance);

            OutlineFont createFont() => source switch
            {
                SourceKind.Memory => new OutlineFont(resources, font_asset_name) { Resolution = 100 },
                SourceKind.File => new OutlineFont(new FileResourceStore(filePath), "font") { Resolution = 100 },
                SourceKind.CachedFile => new OutlineFont(cachedFileResources, "font") { Resolution = 100 },
                _ => throw new ArgumentOutOfRangeException(nameof(source)),
            };
        }

        private static void verifyFileCanBeReplaced(string filePath, byte[] fontBytes)
        {
            File.WriteAllBytes(filePath, fontBytes);
            File.Delete(filePath);

            if (File.Exists(filePath))
                throw new IOException("The temporary font file remained locked after all faces were disposed.");

            Console.WriteLine("File lifecycle check: the temporary font was replaceable/deletable after every face was disposed.");
        }

        private static bool isValidSampleCount(string value)
            => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int sampleCount)
               && sampleCount >= minimum_sample_count
               && sampleCount <= maximum_sample_count;

        private static void report(string label, FontSourceMeasurement[] samples)
        {
            report($"{label} face open + table parsing", samples.Select(sample => sample.FaceLoadMilliseconds).ToArray());
            report($"{label} variation decode + glyph index/metrics", samples.Select(sample => sample.MetricsMilliseconds).ToArray());
            report($"{label} first R8 glyph rasterization", samples.Select(sample => sample.R8RasterizationMilliseconds).ToArray());
            report($"{label} first RGBA glyph rasterization", samples.Select(sample => sample.RgbaRasterizationMilliseconds).ToArray());
            report($"{label} face ready + metrics + first R8 glyph", samples.Select(sample => sample.FaceLoadMilliseconds + sample.MetricsMilliseconds + sample.R8RasterizationMilliseconds).ToArray());
            report($"{label} face ready + metrics + first RGBA glyph",
                samples.Select(sample => sample.FaceLoadMilliseconds + sample.MetricsMilliseconds + sample.RgbaRasterizationMilliseconds).ToArray());
            report($"{label} combined R8+RGBA diagnostic through face dispose", samples.Select(sample => sample.TotalMilliseconds).ToArray());
            reportAllocations($"{label} combined R8+RGBA managed allocation", samples.Select(sample => sample.AllocatedBytes).ToArray());
            reportAllocations($"{label} R8 raster managed allocation", samples.Select(sample => sample.R8RasterizationAllocatedBytes).ToArray());
            reportAllocations($"{label} RGBA raster managed allocation", samples.Select(sample => sample.RgbaRasterizationAllocatedBytes).ToArray());
            FontSourceMeasurement first = samples[0];
            long coverageBytes = (long)first.GlyphWidth * first.GlyphHeight;
            Console.WriteLine(
                $"{label} fixed glyph: {first.GlyphWidth}x{first.GlyphHeight}; advance={first.GlyphAdvance:F3}; R8 payload={coverageBytes:N0} B; RGBA payload={coverageBytes * 4:N0} B; R8/RGBA alpha parity verified; no texture upload.");
        }

        private static void report(string label, double[] values)
        {
            Array.Sort(values);
            Console.WriteLine(FormattableString.Invariant(
                $"{label} ms p50/p95/p99={percentile(values, 0.50):F4}/{percentile(values, 0.95):F4}/{percentile(values, 0.99):F4}."));
        }

        private static void reportAllocations(string label, long[] values)
        {
            Array.Sort(values);
            Console.WriteLine(FormattableString.Invariant(
                $"{label} B/sample p50/p95/p99={percentile(values, 0.50):N0}/{percentile(values, 0.95):N0}/{percentile(values, 0.99):N0}; mean={values.Average():F0}."));
        }

        private static void reportSingle(string label, double value)
            => Console.WriteLine(FormattableString.Invariant($"{label} ms={value:F4}."));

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

        private readonly record struct FontSourceMeasurement(
            double FaceLoadMilliseconds,
            double MetricsMilliseconds,
            double R8RasterizationMilliseconds,
            double RgbaRasterizationMilliseconds,
            double TotalMilliseconds,
            long AllocatedBytes,
            long R8RasterizationAllocatedBytes,
            long RgbaRasterizationAllocatedBytes,
            int GlyphWidth,
            int GlyphHeight,
            float GlyphAdvance);

        private enum SourceKind
        {
            Memory,
            File,
            CachedFile,
        }

        private sealed class ByteArrayResourceStore : IResourceStore<byte[]>
        {
            private readonly byte[] data;

            public ByteArrayResourceStore(byte[] data)
            {
                this.data = data;
            }

            public byte[] Get(string name) => data;

            public System.Threading.Tasks.Task<byte[]> GetAsync(string name, System.Threading.CancellationToken cancellationToken = default)
                => System.Threading.Tasks.Task.FromResult(data);

            public Stream GetStream(string name) => new MemoryStream(data, writable: false);

            public System.Collections.Generic.IEnumerable<string> GetAvailableResources()
                => new[] { "font.ttf" };

            public void Dispose()
            {
            }
        }
    }
}
