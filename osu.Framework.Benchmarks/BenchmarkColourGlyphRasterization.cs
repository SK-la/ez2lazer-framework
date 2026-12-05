// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Tests.Ez;
using osu.Framework.Text;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkColourGlyphRasterization
    {
        private const string font_asset_name = "Fonts/ColourGlyphTest/ColourGlyphTest";
        private const int default_iterations = 1000;
        private const int warmup_count = 64;

        public static void RunOnce(string[] args)
        {
            if (args.Length > 1
                || (args.Length == 1 && (!int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedIterations)
                                         || requestedIterations < 1
                                         || requestedIterations > 100000)))
            {
                throw new ArgumentException("Usage: --outline-colour-rasterization [iterations per glyph: 1..100000]");
            }

            int iterations = args.Length == 0 ? default_iterations : int.Parse(args[0], CultureInfo.InvariantCulture);
            using var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(OutlineColourGlyphTest).Assembly), "Resources");
            using var font = new OutlineFont(resources, font_asset_name) { Resolution = 100 };
            font.LoadAsync().GetAwaiter().GetResult();

            uint opaqueGlyph = font.GetGlyphIndex('\ue000');
            uint translucentGlyph = font.GetGlyphIndex('\ue001');

            if (opaqueGlyph == 0 || translucentGlyph == 0)
                throw new InvalidOperationException("The fixed COLR fixture must contain both benchmark glyphs.");

            for (int i = 0; i < warmup_count; i++)
            {
                _ = measure(opaqueGlyph);
                _ = measure(translucentGlyph);
            }

            var opaqueSamples = new RasterSample[iterations];
            var translucentSamples = new RasterSample[iterations];

            for (int i = 0; i < iterations; i++)
            {
                if ((i & 1) == 0)
                {
                    opaqueSamples[i] = measure(opaqueGlyph);
                    translucentSamples[i] = measure(translucentGlyph);
                }
                else
                {
                    translucentSamples[i] = measure(translucentGlyph);
                    opaqueSamples[i] = measure(opaqueGlyph);
                }
            }

            Console.WriteLine($"COLR v0 fixture rasterization only; {iterations} interleaved samples per glyph; 100px/em; no glyph cache or GPU upload.");
            report("Opaque two-colour U+E000", opaqueSamples);
            report("50%-alpha red U+E001", translucentSamples);

            RasterSample measure(uint glyphIndex)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();
                using TextureUpload upload = font.RasterizeGlyph(glyphIndex, null)
                                             ?? throw new InvalidOperationException($"Fixture glyph {glyphIndex} did not rasterize.");
                double elapsedMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

                return new RasterSample(elapsedMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore, upload.Width * upload.Height);
            }
        }

        private static void report(string label, RasterSample[] samples)
        {
            double[] times = samples.Select(sample => sample.ElapsedMilliseconds).Order().ToArray();
            long[] allocations = samples.Select(sample => sample.AllocatedBytes).Order().ToArray();

            Console.WriteLine(
                $"{label}: raster us p50/p95/p99={percentile(times, 0.50) * 1000:F3}/{percentile(times, 0.95) * 1000:F3}/{percentile(times, 0.99) * 1000:F3}; managed B/glyph p50/p95/p99={percentile(allocations, 0.50)}/{percentile(allocations, 0.95)}/{percentile(allocations, 0.99)}; output={samples[0].Pixels:N0} RGBA pixels/{samples[0].Pixels * 4:N0} B.");
        }

        private static double percentile(double[] values, double fraction)
            => values[(int)Math.Ceiling(fraction * values.Length) - 1];

        private static long percentile(long[] values, double fraction)
            => values[(int)Math.Ceiling(fraction * values.Length) - 1];

        private readonly record struct RasterSample(double ElapsedMilliseconds, long AllocatedBytes, int Pixels);
    }
}
