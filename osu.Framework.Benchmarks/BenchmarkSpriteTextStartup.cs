// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Sprites;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osu.Framework.Statistics;
using osu.Framework.Testing;
using osu.Framework.Text;

// ReSharper disable NotAccessedPositionalProperty.Local

namespace osu.Framework.Benchmarks
{
    internal static partial class BenchmarkSpriteTextRunner
    {
        private const int startup_maximum_row_count = 28;
        private const int startup_visible_row_height = 28;
        private const int startup_viewport_width = 960;
        private const int startup_viewport_height = 720;
        private const int startup_default_sample_count = 30;
        private const int startup_minimum_sample_count = 3;
        private const int startup_maximum_sample_count = 200;
        private const int startup_minimum_mipmap_pair_count = 5;
        private const int startup_default_font_size = 21;
        private const int startup_minimum_font_size = 8;
        private const int startup_maximum_font_size = 72;
        private const string startup_font_name = "Issue57StartupRoboto";
        private const int glyph_storage_inter_child_delay_ms = 600;
        private static readonly JsonSerializerOptions startup_results_json_options = new JsonSerializerOptions { WriteIndented = true };

        public static void RunStartupVisible(string[] args)
        {
            if (args.Length is < 2 or > 7
                || args[0] is not ("embedded" or "file" or "cached-file")
                || args[1] is not ("legacy" or "r8")
                || (args.Length >= 3 && (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedSamples)
                                         || requestedSamples < startup_minimum_sample_count
                                         || requestedSamples > startup_maximum_sample_count))
                || (args.Length >= 4 && (!int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedFontSize)
                                         || requestedFontSize < startup_minimum_font_size
                                         || requestedFontSize > startup_maximum_font_size))
                || (args.Length >= 5 && args[4] is not ("inherit" or "none"))
                || (args.Length >= 6 && args[5] is not ("pooled" or "allocated"))
                || (args.Length == 7 && args[6] is not ("none" or "generated"))
                || (args.Length == 7 && args[6] == "generated" && args[1] != "r8"))
            {
                throw new ArgumentException(
                    $"Usage: --sprite-text-startup-visible <embedded|file|cached-file> <legacy|r8> [samples: {startup_minimum_sample_count}..{startup_maximum_sample_count}] [font size: {startup_minimum_font_size}..{startup_maximum_font_size}] [blending: inherit|none] [coverage buffer: pooled|allocated] [glyph-array mipmaps: none|generated]");
            }

            string source = args[0];
            GlyphRenderingMode mode = args[1] == "legacy" ? GlyphRenderingMode.RGBAGlyph : GlyphRenderingMode.R8Glyph;
            int sampleCount = args.Length >= 3 ? int.Parse(args[2], CultureInfo.InvariantCulture) : startup_default_sample_count;
            int fontSize = args.Length >= 4 ? int.Parse(args[3], CultureInfo.InvariantCulture) : startup_default_font_size;
            bool disableBlending = args.Length >= 5 && args[4] == "none";
            bool usePooledCoverageBuffers = args.Length < 6 || args[5] == "pooled";
            bool generateGlyphArrayMipmaps = args.Length == 7 && args[6] == "generated";

            runStartupVisible(source, mode, sampleCount, fontSize, disableBlending, usePooledCoverageBuffers, generateGlyphArrayMipmaps);
        }

        public static void RunStartupVisibleChild(string[] args)
        {
            if (args.Length != 8
                || args[0] is not ("embedded" or "file" or "cached-file")
                || args[1] is not ("legacy" or "r8")
                || args[5] is not ("inherit" or "none")
                || args[7] is not ("pooled" or "allocated"))
            {
                throw new ArgumentException("Invalid internal startup-visible benchmark child arguments.");
            }

            string source = args[0];
            GlyphRenderingMode mode = args[1] == "legacy" ? GlyphRenderingMode.RGBAGlyph : GlyphRenderingMode.R8Glyph;
            string fontPath = Path.GetFullPath(args[2]);
            string storagePath = Path.GetFullPath(args[3]);
            int fontSize = int.Parse(args[4], CultureInfo.InvariantCulture);
            bool disableBlending = args[5] == "none";
            string? capturePath = string.IsNullOrEmpty(args[6]) ? null : Path.GetFullPath(args[6]);
            bool usePooledCoverageBuffers = args[7] == "pooled";
            bool generateGlyphArrayMipmaps = Environment.GetEnvironmentVariable("EZ2LAZER_BENCHMARK_GLYPH_ARRAY_MIPMAPS") == "generated";
            bool waitForGpuCompletion = Environment.GetEnvironmentVariable("EZ2LAZER_BENCHMARK_WAIT_FOR_GPU") == "1";

            if (generateGlyphArrayMipmaps && mode != GlyphRenderingMode.R8Glyph)
                throw new ArgumentException("Generated glyph-array mipmaps require the R8 glyph rendering mode.");

            using var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(
                new DllResourceStore(typeof(Game).Assembly), "Resources"));

            OutlineFont font = createStartupFont(source, resources, fontPath);
            var glyphStore = new OutlineGlyphStore(font, new FontVariation { NamedInstance = "Roboto-Regular" }, startup_font_name,
                OutlineGlyphStore.DEFAULT_KERNING_CACHE_ENTRY_LIMIT, usePooledCoverageBuffers);
            using var host = new StartupVisibleHost(storagePath, mode, waitForGpuCompletion);
            var game = new StartupVisibleGame(host, glyphStore, capturePath, fontSize, disableBlending, generateGlyphArrayMipmaps);

            long retainedHeapBaseline = GC.GetTotalMemory(forceFullCollection: true);
            long managedAllocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
            long managedHeapBefore = GC.GetTotalMemory(forceFullCollection: false);
            long workingSetBefore = Environment.WorkingSet;
            long hostRunStartedAt = Stopwatch.GetTimestamp();
            game.BeginStartupMeasurement(hostRunStartedAt, managedAllocatedBefore, managedHeapBefore, workingSetBefore, retainedHeapBaseline);

            try
            {
                host.Run(game);
            }
            finally
            {
                font.Dispose();
            }
        }

        public static void RunGlyphArrayMipmapComparison(string[] args)
        {
            if (args.Length is < 1 or > 2
                || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedPairs)
                || requestedPairs < startup_minimum_mipmap_pair_count
                || requestedPairs > startup_maximum_sample_count
                || (args.Length == 2 && (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedFontSize)
                                         || requestedFontSize < startup_minimum_font_size
                                         || requestedFontSize > startup_maximum_font_size)))
            {
                throw new ArgumentException(
                    $"Usage: --sprite-text-array-mipmap-ab <pairs: {startup_minimum_mipmap_pair_count}..{startup_maximum_sample_count}> [font size: {startup_minimum_font_size}..{startup_maximum_font_size}]");
            }

            int pairCount = int.Parse(args[0], CultureInfo.InvariantCulture);
            int fontSize = args.Length == 2 ? int.Parse(args[1], CultureInfo.InvariantCulture) : startup_default_font_size;
            const string source = "embedded";
            const GlyphRenderingMode mode = GlyphRenderingMode.R8Glyph;
            const bool disable_blending = false;
            string storageName = $"issue57-array-mipmap-ab-{fontSize}px-{Guid.NewGuid():N}";

            using var storage = new TemporaryNativeStorage(storageName);
            string rootPath = storage.GetFullPath(string.Empty);
            string fontPath = storage.GetFullPath("unused-embedded-font.ttf");
            string captureDirectory = Path.Combine(Environment.CurrentDirectory, "BenchmarkDotNet.Artifacts", "issue57-startup-visible-captures");
            Directory.CreateDirectory(captureDirectory);

            using (var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(
                       new DllResourceStore(typeof(Game).Assembly), "Resources")))
            {
                byte[] fontBytes = resources.Get("Fonts/Roboto/Roboto.ttf")
                                   ?? throw new InvalidOperationException("The embedded variable Roboto TTF was not found.");
                File.WriteAllBytes(fontPath, fontBytes);

                if (!File.ReadAllBytes(fontPath).AsSpan().SequenceEqual(fontBytes))
                    throw new InvalidOperationException("The startup-visible file fixture differs from the embedded Roboto TTF.");

                Console.WriteLine(FormattableString.Invariant(
                    $"Array mip A/B fixture: embedded variable Roboto-Regular TTF, {fontBytes.Length:N0} B; R8; 80 visible ASCII scalars; D3D11 offscreen 960x720; {pairCount} randomized fresh-process pairs; font size={fontSize}px; shader cache warmed once."));
            }

            StartupChildResult warmupWithoutMipmaps =
                runStartupChild(source, mode, fontPath, rootPath, fontSize, disable_blending, null, usePooledCoverageBuffers: true, waitForGpuCompletion: true).GetAwaiter().GetResult();
            StartupChildResult warmupWithMipmaps =
                runStartupChild(source, mode, fontPath, rootPath, fontSize, disable_blending, null, usePooledCoverageBuffers: true, generateGlyphArrayMipmaps: true, waitForGpuCompletion: true)
                    .GetAwaiter().GetResult();
            validateStartupChild(warmupWithoutMipmaps);
            validateStartupChild(warmupWithMipmaps);

            if (warmupWithoutMipmaps.PixelHash == warmupWithMipmaps.PixelHash)
                throw new InvalidOperationException("The fixed R8 mipmap fixture did not produce a measurable visual-path difference.");

            var random = new Random(0x57A12);
            var withoutMipmaps = new StartupChildResult[pairCount];
            var withMipmaps = new StartupChildResult[pairCount];
            bool[] mipmapsFirst = new bool[pairCount];

            for (int pair = 0; pair < pairCount / 2; pair++)
                mipmapsFirst[pair] = true;

            for (int pair = pairCount / 2; pair < pairCount; pair++)
                mipmapsFirst[pair] = false;

            for (int pair = pairCount - 1; pair > 0; pair--)
            {
                int swapWith = random.Next(pair + 1);
                (mipmapsFirst[pair], mipmapsFirst[swapWith]) = (mipmapsFirst[swapWith], mipmapsFirst[pair]);
            }

            for (int pair = 0; pair < pairCount; pair++)
            {
                bool firstUsesMipmaps = mipmapsFirst[pair];

                StartupChildResult first =
                    runStartupChild(source, mode, fontPath, rootPath, fontSize, disable_blending, null,
                            usePooledCoverageBuffers: true, generateGlyphArrayMipmaps: firstUsesMipmaps, waitForGpuCompletion: true)
                        .GetAwaiter().GetResult();
                StartupChildResult second =
                    runStartupChild(source, mode, fontPath, rootPath, fontSize, disable_blending, null,
                            usePooledCoverageBuffers: true, generateGlyphArrayMipmaps: !firstUsesMipmaps, waitForGpuCompletion: true)
                        .GetAwaiter().GetResult();
                validateStartupChild(first);
                validateStartupChild(second);

                withoutMipmaps[pair] = firstUsesMipmaps ? second : first;
                withMipmaps[pair] = firstUsesMipmaps ? first : second;

                Console.WriteLine(FormattableString.Invariant(
                    $"Pair {pair + 1}/{pairCount} ({(firstUsesMipmaps ? "mipmaps-first" : "no-mipmaps-first")}): visible={withoutMipmaps[pair].ProcessStartToVisibleMilliseconds:F2}/{withMipmaps[pair].ProcessStartToVisibleMilliseconds:F2} ms; alloc={withoutMipmaps[pair].ManagedAllocatedBytes:N0}/{withMipmaps[pair].ManagedAllocatedBytes:N0} B; textures={withoutMipmaps[pair].TexturePayloadBytes:N0}/{withMipmaps[pair].TexturePayloadBytes:N0} B; pixels={withoutMipmaps[pair].SentinelPixelCount:N0}/{withMipmaps[pair].SentinelPixelCount:N0}."));
            }

            reportPixelHashStability("R8 without generated mipmaps", withoutMipmaps);
            reportPixelHashStability("R8 with generated mipmaps", withMipmaps);

            Console.WriteLine("-- R8 array without generated mipmaps --");
            reportStartupPercentiles("Process.Start to visible", withoutMipmaps.Select(result => result.ProcessStartToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Host.Run to visible", withoutMipmaps.Select(result => result.HostRunToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Face ready", withoutMipmaps.Select(result => result.FaceReadyMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("First glyph insertion frame draw", withoutMipmaps.Select(result => result.FirstGlyphStoreUseFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Visible frame draw", withoutMipmaps.Select(result => result.VisibleFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Managed allocated", withoutMipmaps.Select(result => (double)result.ManagedAllocatedBytes).ToArray(), "B");
            reportStartupPercentiles("Managed heap delta", withoutMipmaps.Select(result => (double)result.ManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Working set delta", withoutMipmaps.Select(result => (double)result.WorkingSetDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Post-GC managed heap delta", withoutMipmaps.Select(result => (double)result.PostGcManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Framework-tracked texture payload", withoutMipmaps.Select(result => (double)result.TexturePayloadBytes).ToArray(), "B");
            reportStartupPercentiles("Renderer-reported upload regions", withoutMipmaps.Select(result => (double)result.UploadRegions).ToArray(), "regions");
            reportStartupPercentiles("Renderer-reported upload pixels", withoutMipmaps.Select(result => (double)result.UploadPixels).ToArray(), "pixels");
            reportStartupPercentiles("First glyph insertion frame", withoutMipmaps.Select(result => (double)result.FirstGlyphStoreUseFrame).ToArray(), "frames");
            reportStartupPercentiles("Visible draw calls", withoutMipmaps.Select(result => (double)result.DrawCalls).ToArray(), "calls");
            reportStartupPercentiles("Visible texture binds", withoutMipmaps.Select(result => (double)result.TextureBinds).ToArray(), "binds");
            Console.WriteLine("-- R8 array with generated mipmaps --");
            reportStartupPercentiles("Process.Start to visible", withMipmaps.Select(result => result.ProcessStartToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Host.Run to visible", withMipmaps.Select(result => result.HostRunToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Face ready", withMipmaps.Select(result => result.FaceReadyMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("First glyph insertion frame draw", withMipmaps.Select(result => result.FirstGlyphStoreUseFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Visible frame draw", withMipmaps.Select(result => result.VisibleFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Managed allocated", withMipmaps.Select(result => (double)result.ManagedAllocatedBytes).ToArray(), "B");
            reportStartupPercentiles("Managed heap delta", withMipmaps.Select(result => (double)result.ManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Working set delta", withMipmaps.Select(result => (double)result.WorkingSetDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Post-GC managed heap delta", withMipmaps.Select(result => (double)result.PostGcManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Framework-tracked texture payload", withMipmaps.Select(result => (double)result.TexturePayloadBytes).ToArray(), "B");
            reportStartupPercentiles("Renderer-reported upload regions", withMipmaps.Select(result => (double)result.UploadRegions).ToArray(), "regions");
            reportStartupPercentiles("Renderer-reported upload pixels", withMipmaps.Select(result => (double)result.UploadPixels).ToArray(), "pixels");
            reportStartupPercentiles("First glyph insertion frame", withMipmaps.Select(result => (double)result.FirstGlyphStoreUseFrame).ToArray(), "frames");
            reportStartupPercentiles("Visible draw calls", withMipmaps.Select(result => (double)result.DrawCalls).ToArray(), "calls");
            reportStartupPercentiles("Visible texture binds", withMipmaps.Select(result => (double)result.TextureBinds).ToArray(), "binds");

            double[] pairedVisibleDelta = withMipmaps.Select((result, index) => result.ProcessStartToVisibleMilliseconds - withoutMipmaps[index].ProcessStartToVisibleMilliseconds).ToArray();
            double[] pairedHostDelta = withMipmaps.Select((result, index) => result.HostRunToVisibleMilliseconds - withoutMipmaps[index].HostRunToVisibleMilliseconds).ToArray();
            double[] pairedAllocationDelta = withMipmaps.Select((result, index) => (double)(result.ManagedAllocatedBytes - withoutMipmaps[index].ManagedAllocatedBytes)).ToArray();
            double[] pairedTextureDelta = withMipmaps.Select((result, index) => (double)(result.TexturePayloadBytes - withoutMipmaps[index].TexturePayloadBytes)).ToArray();
            reportStartupPercentiles("Paired visible-frame latency delta, mip minus no-mip", pairedVisibleDelta, "ms");
            reportStartupPercentiles("Paired Host.Run latency delta, mip minus no-mip", pairedHostDelta, "ms");
            reportStartupPercentiles("Paired managed allocation delta, mip minus no-mip", pairedAllocationDelta, "B");
            reportStartupPercentiles("Paired tracked-texture delta, mip minus no-mip", pairedTextureDelta, "B");

            string resultsPath = Path.Combine(captureDirectory, $"array-mipmap-ab-{fontSize}px-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.json");
            var comparison = new GlyphArrayMipmapComparisonResults(
                DateTimeOffset.UtcNow,
                "embedded variable Roboto-Regular TTF",
                fontSize,
                startup_viewport_width,
                startup_viewport_height,
                withoutMipmaps[0].DeviceDescription,
                pairCount,
                "Warm shader cache and OS file cache; balanced seeded randomized paired child order; fresh process per sample; GPU idle fence awaited after each frame.",
                mipmapsFirst,
                withoutMipmaps,
                withMipmaps);
            File.WriteAllText(resultsPath, JsonSerializer.Serialize(comparison, startup_results_json_options));
            Console.WriteLine($"Balanced pair order: generated-mip first in {mipmapsFirst.Count(first => first)} of {pairCount} pairs.");
            Console.WriteLine("Per-sample percentiles use nearest-rank; p95/p99 equal the maximum for fewer than 20 pairs, and p99 is exploratory at 30 pairs.");
            Console.WriteLine("Framework-tracked texture payload is an estimate, not VRAM usage. Renderer upload counts include base-level R8 regions/pixels only; generated mip work is excluded.");
            Console.WriteLine($"R8 array mip paired measurements saved to {resultsPath}.");
        }

        public static void RunGlyphStorageComparison(string[] args)
        {
            if (args.Length is < 1 or > 2
                || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedPairs)
                || requestedPairs < startup_minimum_mipmap_pair_count
                || requestedPairs > startup_maximum_sample_count
                || requestedPairs % 2 != 0
                || (args.Length == 2 && (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedFontSize)
                                         || requestedFontSize < startup_minimum_font_size
                                         || requestedFontSize > startup_maximum_font_size)))
            {
                throw new ArgumentException(
                    $"Usage: --sprite-text-glyph-storage-ab <even pairs: {startup_minimum_mipmap_pair_count + 1}..{startup_maximum_sample_count}> [font size: {startup_minimum_font_size}..{startup_maximum_font_size}]");
            }

            int pairCount = int.Parse(args[0], CultureInfo.InvariantCulture);
            int fontSize = args.Length == 2 ? int.Parse(args[1], CultureInfo.InvariantCulture) : startup_default_font_size;
            const string source = "embedded";
            const bool disable_blending = false;
            string storageName = $"issue57-glyph-storage-ab-{fontSize}px-{Guid.NewGuid():N}";

            using var storage = new TemporaryNativeStorage(storageName);
            string rootPath = storage.GetFullPath(string.Empty);
            string fontPath = storage.GetFullPath("Roboto.ttf", createIfNotExisting: true);
            string resultsDirectory = Path.Combine(Environment.CurrentDirectory, "BenchmarkDotNet.Artifacts", "issue57-glyph-storage-ab");
            Directory.CreateDirectory(resultsDirectory);

            using (var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(
                       new DllResourceStore(typeof(Game).Assembly), "Resources")))
            {
                byte[] fontBytes = resources.Get("Fonts/Roboto/Roboto.ttf")
                                   ?? throw new InvalidOperationException("The embedded variable Roboto TTF was not found.");

                Console.WriteLine(FormattableString.Invariant(
                    $"Glyph storage A/B fixture: embedded variable Roboto-Regular TTF, {fontBytes.Length:N0} B; 80 visible ASCII scalars; Legacy auto-mip RGBA atlas vs no-mip R8 array; D3D11 offscreen 960x720; {pairCount} balanced randomized fresh-process pairs; font size={fontSize}px; shader cache warmed for both modes."));
            }

            StartupChildResult legacyWarmup =
                runStartupChild(source, GlyphRenderingMode.RGBAGlyph, fontPath, rootPath, fontSize, disable_blending, null,
                        usePooledCoverageBuffers: true, waitForGpuCompletion: true)
                    .GetAwaiter().GetResult();
            StartupChildResult r8Warmup =
                runStartupChild(source, GlyphRenderingMode.R8Glyph, fontPath, rootPath, fontSize, disable_blending, null,
                        usePooledCoverageBuffers: true, waitForGpuCompletion: true)
                    .GetAwaiter().GetResult();
            validateStartupChild(legacyWarmup);
            validateStartupChild(r8Warmup);

            var random = new Random(0x57A13);
            bool[] legacyFirst = new bool[pairCount];

            for (int pair = 0; pair < pairCount / 2; pair++)
                legacyFirst[pair] = true;

            for (int pair = pairCount / 2; pair < pairCount; pair++)
                legacyFirst[pair] = false;

            for (int pair = pairCount - 1; pair > 0; pair--)
            {
                int swapWith = random.Next(pair + 1);
                (legacyFirst[pair], legacyFirst[swapWith]) = (legacyFirst[swapWith], legacyFirst[pair]);
            }

            var legacyResults = new StartupChildResult[pairCount];
            var r8Results = new StartupChildResult[pairCount];

            for (int pair = 0; pair < pairCount; pair++)
            {
                bool runLegacyFirst = legacyFirst[pair];
                (StartupChildResult legacy, StartupChildResult r8) = runBalancedGlyphStoragePair(
                    source, fontPath, rootPath, fontSize, disable_blending, runLegacyFirst);
                legacyResults[pair] = legacy;
                r8Results[pair] = r8;

                Console.WriteLine(FormattableString.Invariant(
                    $"Pair {pair + 1}/{pairCount} ({(runLegacyFirst ? "legacy-first" : "r8-first")}): visible={legacy.ProcessStartToVisibleMilliseconds:F2}/{r8.ProcessStartToVisibleMilliseconds:F2} ms; alloc={legacy.ManagedAllocatedBytes:N0}/{r8.ManagedAllocatedBytes:N0} B; textures={legacy.TexturePayloadBytes:N0}/{r8.TexturePayloadBytes:N0} B; uploads={legacy.UploadRegions}/{r8.UploadRegions} regions, {legacy.UploadPixels:N0}/{r8.UploadPixels:N0} pixels; visible pixels={legacy.SentinelPixelCount:N0}/{r8.SentinelPixelCount:N0}."));
            }

            reportPixelHashStability("Legacy atlas", legacyResults);
            reportPixelHashStability("R8 glyph array", r8Results);
            int matchingPixelHashes = legacyResults.Where((result, index) => result.PixelHash == r8Results[index].PixelHash).Count();
            Console.WriteLine(
                $"Paired text-region alpha hashes matched for {matchingPixelHashes}/{pairCount} Legacy/R8 samples; hashes cover the SpriteText bounds alpha channel only.");
            reportGlyphStorageMode("Legacy RGBA atlas with automatic mipmaps", legacyResults);
            reportGlyphStorageMode("R8 glyph array without mipmaps", r8Results);

            reportStartupPercentiles("Paired process-start-to-visible delta, R8 minus Legacy", r8Results.Select((result, index) =>
                result.ProcessStartToVisibleMilliseconds - legacyResults[index].ProcessStartToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Paired Host.Run-to-visible delta, R8 minus Legacy", r8Results.Select((result, index) =>
                result.HostRunToVisibleMilliseconds - legacyResults[index].HostRunToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Paired first-visible-frame GPU-complete draw delta, R8 minus Legacy", r8Results.Select((result, index) =>
                result.VisibleFrameDrawMilliseconds - legacyResults[index].VisibleFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Paired first-glyph insertion-frame draw delta, R8 minus Legacy", r8Results.Select((result, index) =>
                result.FirstGlyphStoreUseFrameDrawMilliseconds - legacyResults[index].FirstGlyphStoreUseFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Paired first-glyph insertion-time delta, R8 minus Legacy", r8Results.Select((result, index) =>
                result.FirstGlyphStoreUseMilliseconds - legacyResults[index].FirstGlyphStoreUseMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Paired first-glyph insertion-frame delta, R8 minus Legacy", r8Results.Select((result, index) =>
                (double)(result.FirstGlyphStoreUseFrame - legacyResults[index].FirstGlyphStoreUseFrame)).ToArray(), "frames");
            reportStartupPercentiles("Paired draw-call delta, R8 minus Legacy", r8Results.Select((result, index) =>
                (double)(result.DrawCalls - legacyResults[index].DrawCalls)).ToArray(), "calls");
            reportStartupPercentiles("Paired texture-bind delta, R8 minus Legacy", r8Results.Select((result, index) =>
                (double)(result.TextureBinds - legacyResults[index].TextureBinds)).ToArray(), "binds");
            reportStartupPercentiles("Paired managed-allocation delta, R8 minus Legacy", r8Results.Select((result, index) =>
                (double)(result.ManagedAllocatedBytes - legacyResults[index].ManagedAllocatedBytes)).ToArray(), "B");
            reportStartupPercentiles("Paired working-set delta, R8 minus Legacy", r8Results.Select((result, index) =>
                (double)(result.WorkingSetDeltaBytes - legacyResults[index].WorkingSetDeltaBytes)).ToArray(), "B");
            reportStartupPercentiles("Paired Framework-tracked-texture delta, R8 minus Legacy", r8Results.Select((result, index) =>
                (double)(result.TexturePayloadBytes - legacyResults[index].TexturePayloadBytes)).ToArray(), "B");
            reportStartupPercentiles("Paired renderer-reported upload-region delta, R8 minus Legacy", r8Results.Select((result, index) =>
                (double)(result.UploadRegions - legacyResults[index].UploadRegions)).ToArray(), "regions");
            reportStartupPercentiles("Paired renderer-reported base-level upload-pixel delta, R8 minus Legacy", r8Results.Select((result, index) =>
                (double)(result.UploadPixels - legacyResults[index].UploadPixels)).ToArray(), "pixels");

            string resultsPath = Path.Combine(resultsDirectory, $"embedded-roboto-{fontSize}px-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.json");
            var comparison = new GlyphStorageComparisonResults(
                DateTimeOffset.UtcNow,
                "embedded variable Roboto-Regular TTF",
                fontSize,
                startup_viewport_width,
                startup_viewport_height,
                legacyResults[0].DeviceDescription,
                pairCount,
                "Embedded TTF; warm shader and OS file caches; Legacy RGBA atlas auto-mipmaps, R8 array no-mipmaps; balanced seeded randomized paired mode order; fresh child per sample; GPU idle awaited after each frame.",
                legacyFirst,
                legacyResults,
                r8Results);
            File.WriteAllText(resultsPath, JsonSerializer.Serialize(comparison, startup_results_json_options));
            Console.WriteLine($"Balanced order: Legacy first in {legacyFirst.Count(first => first)} of {pairCount} pairs.");
            Console.WriteLine("Nearest-rank p95/p99 equal the maximum for fewer than 20 pairs; p99 is exploratory at 30 pairs.");
            Console.WriteLine("Framework-tracked texture payload is an estimate, not VRAM usage. Upload pixels are base-level renderer-reported glyph-region pixels; they exclude generated mip work.");
            Console.WriteLine($"Legacy/R8 paired raw measurements saved to {resultsPath}.");
        }

        private static void reportGlyphStorageMode(string label, StartupChildResult[] results)
        {
            Console.WriteLine($"-- {label} (n={results.Length}) --");
            reportStartupPercentiles("Process.Start to GPU-complete visible frame", results.Select(result => result.ProcessStartToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Host.Run to GPU-complete visible frame", results.Select(result => result.HostRunToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Face ready", results.Select(result => result.FaceReadyMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("First visible frame GPU-complete draw", results.Select(result => result.VisibleFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Managed allocated", results.Select(result => (double)result.ManagedAllocatedBytes).ToArray(), "B");
            reportStartupPercentiles("Managed heap delta", results.Select(result => (double)result.ManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Working set delta", results.Select(result => (double)result.WorkingSetDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Post-GC managed heap delta", results.Select(result => (double)result.PostGcManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Framework-tracked texture payload", results.Select(result => (double)result.TexturePayloadBytes).ToArray(), "B");
            reportStartupPercentiles("Renderer-reported upload regions", results.Select(result => (double)result.UploadRegions).ToArray(), "regions");
            reportStartupPercentiles("Renderer-reported upload pixels", results.Select(result => (double)result.UploadPixels).ToArray(), "pixels");
            reportStartupPercentiles("First glyph present after DrawFrame", results.Select(result => result.FirstGlyphStoreUseMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("First glyph present frame", results.Select(result => (double)result.FirstGlyphStoreUseFrame).ToArray(), "frames");
            reportStartupPercentiles("First glyph insertion frame draw time", results.Select(result => result.FirstGlyphStoreUseFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Visible draw calls", results.Select(result => (double)result.DrawCalls).ToArray(), "calls");
            reportStartupPercentiles("Visible texture binds", results.Select(result => (double)result.TextureBinds).ToArray(), "binds");
        }

        private static void reportPixelHashStability(string label, StartupChildResult[] results)
        {
            var groups = results.GroupBy(result => result.PixelHash, StringComparer.Ordinal).ToArray();

            if (groups.Length == 1)
            {
                Console.WriteLine($"{label}: stable text-region pixel hash {groups[0].Key} across {results.Length} fresh processes.");
                return;
            }

            string summary = string.Join("; ", groups.Select(group =>
                $"{group.Count()} samples, visible pixels {string.Join(",", group.Select(result => result.SentinelPixelCount).Distinct())}, hash {group.Key}"));
            Console.WriteLine($"WARNING: {label} produced {groups.Length} text-region pixel hashes across fresh processes: {summary}.");
        }

        public static void RunCoverageBufferComparison(string[] args)
        {
            if (args.Length is < 1 or > 2
                || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pairs)
                || pairs < 5
                || pairs > startup_maximum_sample_count
                || (args.Length == 2 && (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedFontSize)
                                         || requestedFontSize < startup_minimum_font_size
                                         || requestedFontSize > startup_maximum_font_size)))
            {
                throw new ArgumentException(
                    $"Usage: --sprite-text-coverage-buffer-ab <pairs: 5..{startup_maximum_sample_count}> [font size: {startup_minimum_font_size}..{startup_maximum_font_size}]");
            }

            int fontSize = args.Length == 2 ? int.Parse(args[1], CultureInfo.InvariantCulture) : startup_default_font_size;
            const string source = "embedded";
            const GlyphRenderingMode mode = GlyphRenderingMode.R8Glyph;
            const bool disable_blending = false;
            string storageName = $"issue57-coverage-buffer-ab-{fontSize}px-{Guid.NewGuid():N}";

            using var storage = new TemporaryNativeStorage(storageName);
            string rootPath = storage.GetFullPath(string.Empty);
            string fontPath = storage.GetFullPath("Roboto.ttf", createIfNotExisting: true);
            string captureDirectory = Path.Combine(Environment.CurrentDirectory, "BenchmarkDotNet.Artifacts", "issue57-startup-visible-captures");
            Directory.CreateDirectory(captureDirectory);

            using (var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(
                       new DllResourceStore(typeof(Game).Assembly), "Resources")))
            {
                byte[] fontBytes = resources.Get("Fonts/Roboto/Roboto.ttf")
                                   ?? throw new InvalidOperationException("The embedded Roboto variable TTF was not found.");
                File.WriteAllBytes(fontPath, fontBytes);

                if (!File.ReadAllBytes(fontPath).AsSpan().SequenceEqual(fontBytes))
                    throw new InvalidOperationException("The startup-visible file fixture differs from the embedded Roboto TTF.");

                Console.WriteLine(FormattableString.Invariant(
                    $"Coverage-buffer A/B fixture: embedded variable Roboto-Regular TTF, {fontBytes.Length:N0} B; R8; 80 visible ASCII scalars; D3D11 offscreen 960x720; {pairs} randomized fresh-process pairs; shader cache shared and warmed once."));
            }

            string warmupCapture = Path.Combine(captureDirectory, $"coverage-buffer-warmup-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.png");
            StartupChildResult warmup = runStartupChild(source, mode, fontPath, rootPath, fontSize, disable_blending, warmupCapture, usePooledCoverageBuffers: true).GetAwaiter().GetResult();
            validateStartupChild(warmup);
            string allocatedWarmupCapture = Path.Combine(captureDirectory, $"coverage-buffer-allocated-warmup-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.png");
            StartupChildResult allocatedWarmup =
                runStartupChild(source, mode, fontPath, rootPath, fontSize, disable_blending, allocatedWarmupCapture, usePooledCoverageBuffers: false).GetAwaiter().GetResult();
            validateStartupChild(allocatedWarmup);

            if (warmup.PixelHash != allocatedWarmup.PixelHash)
                throw new InvalidOperationException("Pooled and allocated coverage warmups produced different SpriteText pixels.");

            var random = new Random(0x57A11);
            var pooledResults = new StartupChildResult[pairs];
            var allocatedResults = new StartupChildResult[pairs];
            bool[] pooledFirst = new bool[pairs];

            for (int pair = 0; pair < pairs; pair++)
            {
                pooledFirst[pair] = random.Next(2) == 0;
                bool firstUsesPool = pooledFirst[pair];

                StartupChildResult first = runStartupChild(source, mode, fontPath, rootPath, fontSize, disable_blending, null, firstUsesPool)
                                           .GetAwaiter().GetResult();
                StartupChildResult second = runStartupChild(source, mode, fontPath, rootPath, fontSize, disable_blending, null, !firstUsesPool)
                                            .GetAwaiter().GetResult();
                validateStartupChild(first);
                validateStartupChild(second);

                pooledResults[pair] = firstUsesPool ? first : second;
                allocatedResults[pair] = firstUsesPool ? second : first;

                Console.WriteLine(FormattableString.Invariant(
                    $"Pair {pair + 1}/{pairs} ({(firstUsesPool ? "pooled-first" : "allocated-first")}): pooled visible={pooledResults[pair].ProcessStartToVisibleMilliseconds:F2} ms, allocated visible={allocatedResults[pair].ProcessStartToVisibleMilliseconds:F2} ms; first glyph frames={pooledResults[pair].FirstGlyphStoreUseFrame}/{allocatedResults[pair].FirstGlyphStoreUseFrame}; hashes equal={pooledResults[pair].PixelHash == allocatedResults[pair].PixelHash}."));
            }

            if (pooledResults.Select(result => result.PixelHash).Distinct(StringComparer.Ordinal).Count() != 1
                || allocatedResults.Select(result => result.PixelHash).Distinct(StringComparer.Ordinal).Count() != 1
                || pooledResults.Where((result, index) => result.PixelHash != allocatedResults[index].PixelHash).Any())
            {
                throw new InvalidOperationException("Pooled and allocated coverage paths did not produce the same deterministic text-region pixel hash.");
            }

            reportCoverageBufferMode("Pooled coverage buffer", pooledResults);
            reportCoverageBufferMode("Allocated coverage buffer", allocatedResults);

            string resultsPath = Path.Combine(captureDirectory, $"coverage-buffer-ab-{fontSize}px-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.json");
            var report = new CoverageBufferComparisonResults(
                DateTimeOffset.UtcNow,
                "embedded variable Roboto-Regular TTF",
                "R8GlyphArray",
                fontSize,
                startup_viewport_width,
                startup_viewport_height,
                "D3D11",
                pairs,
                "Fixed shared temporary storage path; one pooled warmup child warms shader cache; remaining child processes launch in seeded randomized pairs; embedded font bytes copied and verified before children.",
                pooledFirst,
                pooledResults,
                allocatedResults);
            File.WriteAllText(resultsPath, JsonSerializer.Serialize(report, startup_results_json_options));
            Console.WriteLine(
                $"A/B fixture: {report.FontFixture}; {report.GlyphRenderingMode}; font={report.FontSize}px; viewport={report.ViewportWidth}x{report.ViewportHeight}; backend={report.GraphicsBackend}; pairs={report.PairCount}; per-process p95/p99 use nearest-rank and equal the maximum for this sample count.");
            Console.WriteLine($"Pooled and allocated text-region pixel hashes matched: {pooledResults[0].PixelHash}.");
            Console.WriteLine($"Representative pooled / allocated PNG captures: {warmupCapture} / {allocatedWarmupCapture}.");
            Console.WriteLine($"Per-process raw metrics: {resultsPath}.");
        }

        private static void runStartupVisible(
            string source,
            GlyphRenderingMode mode,
            int sampleCount,
            int fontSize,
            bool disableBlending,
            bool usePooledCoverageBuffers,
            bool generateGlyphArrayMipmaps)
        {
            string blendingName = disableBlending ? "none" : "inherit";
            string coverageBufferMode = usePooledCoverageBuffers ? "pooled" : "allocated";
            string mipmapName = generateGlyphArrayMipmaps ? "generated-mips" : "no-mips";
            string storageName = $"issue57-startup-visible-{source}-{mode}-{fontSize}-{blendingName}-{coverageBufferMode}-{mipmapName}-{Guid.NewGuid():N}";

            using var storage = new TemporaryNativeStorage(storageName);
            string rootPath = storage.GetFullPath(string.Empty);
            string fontPath = storage.GetFullPath("Roboto.ttf", createIfNotExisting: true);
            string captureDirectory = Path.Combine(Environment.CurrentDirectory, "BenchmarkDotNet.Artifacts", "issue57-startup-visible-captures");
            Directory.CreateDirectory(captureDirectory);
            string representativeCapturePath =
                Path.Combine(captureDirectory, $"{source}-{mode}-{fontSize}px-{blendingName}-{coverageBufferMode}-{mipmapName}-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.png");

            using (var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(
                       new DllResourceStore(typeof(Game).Assembly), "Resources")))
            {
                byte[] fontBytes = resources.Get("Fonts/Roboto/Roboto.ttf")
                                   ?? throw new InvalidOperationException("The embedded Roboto variable TTF was not found.");
                File.WriteAllBytes(fontPath, fontBytes);
                byte[] verifiedBytes = File.ReadAllBytes(fontPath);

                if (!verifiedBytes.AsSpan().SequenceEqual(fontBytes))
                    throw new InvalidOperationException("The startup-visible file fixture differs from the embedded Roboto TTF.");

                Console.WriteLine(FormattableString.Invariant(
                    $"Fixed font fixture: embedded variable Roboto-Regular TTF, {fontBytes.Length:N0} B; source={source}; OS file cache warmed by parent verification; shader cache warmed by one discarded child; mode={mode}; font size={fontSize}px; blending={blendingName}; coverage buffer={coverageBufferMode}; glyph-array mipmaps={mipmapName}; requested samples={sampleCount}."));
            }

            Console.WriteLine(
                "Each measured sample launches a new process. Timer starts immediately before Process.Start and stops when the child reports its first post-render frame after the selected face and visible SpriteText rows are loaded; this is not a cold-disk test.");

            StartupChildResult warmup =
                runStartupChild(source, mode, fontPath, rootPath, fontSize, disableBlending, representativeCapturePath, usePooledCoverageBuffers, generateGlyphArrayMipmaps).GetAwaiter().GetResult();
            validateStartupChild(warmup);

            var results = new StartupChildResult[sampleCount];
            string[] sampleCapturePaths = new string[sampleCount];

            for (int i = 0; i < sampleCount; i++)
            {
                sampleCapturePaths[i] = Path.Combine(captureDirectory,
                    $"{source}-{mode}-{fontSize}px-{blendingName}-{coverageBufferMode}-{mipmapName}-sample-{i + 1}-{Guid.NewGuid():N}.png");
                results[i] = runStartupChild(source, mode, fontPath, rootPath, fontSize, disableBlending, sampleCapturePaths[i], usePooledCoverageBuffers, generateGlyphArrayMipmaps).GetAwaiter()
                    .GetResult();
                validateStartupChild(results[i]);
                Console.WriteLine(FormattableString.Invariant(
                    $"Sample {i + 1}/{sampleCount}: process-start-to-visible {results[i].ProcessStartToVisibleMilliseconds:F2} ms; host-run-to-visible {results[i].HostRunToVisibleMilliseconds:F2} ms; frame {results[i].VisibleFrame}; pixels {results[i].SentinelPixelCount:N0}."));
            }

            reportStartupPercentiles("Fresh-process start to first valid SpriteText frame", results.Select(result => result.ProcessStartToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Host.Run entry to first valid SpriteText frame", results.Select(result => result.HostRunToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Face ready after Host.Run entry", results.Select(result => result.FaceReadyMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Managed allocation through first valid frame", results.Select(result => (double)result.ManagedAllocatedBytes).ToArray(), "B");
            reportStartupPercentiles("Managed heap delta through first valid frame", results.Select(result => (double)result.ManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Working-set delta through first valid frame", results.Select(result => (double)result.WorkingSetDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Renderer-tracked native texture payload peak through first valid frame", results.Select(result => (double)result.TexturePayloadBytes).ToArray(), "B");
            reportStartupPercentiles("Renderer texture upload regions through first valid frame", results.Select(result => (double)result.UploadRegions).ToArray(), "regions");
            reportStartupPercentiles("Renderer texture upload pixels through first valid frame", results.Select(result => (double)result.UploadPixels).ToArray(), "pixels");
            reportStartupPercentiles("Draw calls in first valid frame", results.Select(result => (double)result.DrawCalls).ToArray(), "calls");
            Console.WriteLine($"Text pixel region (x,y,width,height)={string.Join(", ", results.Select(result => result.PixelRegion).Distinct(StringComparer.Ordinal))}.");

            string resultsPath = Path.Combine(captureDirectory, $"{source}-{mode}-{fontSize}px-{blendingName}-{coverageBufferMode}-{mipmapName}-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.json");
            var benchmarkResults = new StartupVisibleBenchmarkResults(
                DateTimeOffset.UtcNow,
                source,
                mode.ToString(),
                mipmapName,
                sampleCount,
                fontSize,
                blendingName,
                coverageBufferMode,
                "Warm OS file cache and shader cache; fresh child process per sample.",
                results);
            File.WriteAllText(resultsPath, JsonSerializer.Serialize(benchmarkResults, startup_results_json_options));

            var hashGroups = results.Select((result, index) => (result, index))
                                    .GroupBy(sample => sample.result.PixelHash, StringComparer.Ordinal)
                                    .ToArray();

            if (hashGroups.Length != 1)
            {
                string hashSummary = string.Join("; ", hashGroups.Select(group =>
                    $"{group.Count()} sample(s) [{string.Join(",", group.Select(sample => sample.index + 1))}]: "
                    + $"sentinel pixels {string.Join(",", group.Select(sample => sample.result.SentinelPixelCount).Distinct())}, hash {group.Key}"));
                Console.WriteLine(
                    $"WARNING: text-region pixel verification was nondeterministic across child processes ({hashGroups.Length} hashes): {hashSummary}. "
                    + $"Raw metrics: {resultsPath}. Sample captures retained: {string.Join(", ", sampleCapturePaths)}");

                string mostCommonHash = hashGroups.MaxBy(group => group.Count())!.Key;
                Console.WriteLine($"Most common text-region SHA-256={mostCommonHash} ({hashGroups.Max(group => group.Count())}/{sampleCount} samples).");
            }
            else
            {
                foreach (string sampleCapturePath in sampleCapturePaths)
                    File.Delete(sampleCapturePath);

                Console.WriteLine($"Pixel verification passed in SpriteText bounds; stable text-region SHA-256={hashGroups[0].Key}.");
            }

            Console.WriteLine($"Representative post-measurement capture: {representativeCapturePath}.");
            Console.WriteLine($"Per-sample JSON metrics: {resultsPath}.");
            Console.WriteLine(
                $"Target device: {results[0].DeviceDescription}; glyph mode requested={mode}, effective array={results[0].UsesGlyphTextureArray}; coverage buffer={coverageBufferMode}; glyph-array mipmaps={mipmapName}.");
            Console.WriteLine("Percentiles use nearest-rank over fresh child processes; shader and OS file caches are warm, process state is fresh.");
        }

        private static async Task<StartupChildResult> runStartupChild(string source,
                                                                      GlyphRenderingMode mode,
                                                                      string fontPath,
                                                                      string storagePath,
                                                                      int fontSize,
                                                                      bool disableBlending,
                                                                      string? capturePath,
                                                                      bool usePooledCoverageBuffers,
                                                                      bool generateGlyphArrayMipmaps = false,
                                                                      bool waitForGpuCompletion = false)
        {
            string processPath = Environment.ProcessPath
                                 ?? throw new InvalidOperationException("The current benchmark process path could not be determined.");
            var startInfo = new ProcessStartInfo
            {
                FileName = processPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
            }

            startInfo.ArgumentList.Add("--sprite-text-startup-visible-child");
            startInfo.ArgumentList.Add(source);
            startInfo.ArgumentList.Add(mode == GlyphRenderingMode.RGBAGlyph ? "legacy" : "r8");
            startInfo.ArgumentList.Add(fontPath);
            startInfo.ArgumentList.Add(storagePath);
            startInfo.ArgumentList.Add(fontSize.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add(disableBlending ? "none" : "inherit");
            startInfo.ArgumentList.Add(capturePath ?? string.Empty);
            startInfo.ArgumentList.Add(usePooledCoverageBuffers ? "pooled" : "allocated");
            startInfo.Environment["EZ2LAZER_BENCHMARK_SHADER_CACHE_PATH"] = storagePath;
            startInfo.Environment["EZ2LAZER_BENCHMARK_GLYPH_ARRAY_MIPMAPS"] = generateGlyphArrayMipmaps ? "generated" : "none";
            startInfo.Environment["EZ2LAZER_BENCHMARK_WAIT_FOR_GPU"] = waitForGpuCompletion ? "1" : "0";
            startInfo.Environment.Remove("EZ2LAZER_GLYPH_TEXTURE_ARRAY");

            using var process = new Process();
            process.StartInfo = startInfo;
            var outputLines = new ConcurrentQueue<string>();
            var errorLines = new ConcurrentQueue<string>();
            var readyLine = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            long visibleMarkerReceivedAt = 0;
            long processStart = Stopwatch.GetTimestamp();

            process.OutputDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data == null)
                    return;

                outputLines.Enqueue(eventArgs.Data);

                if (!eventArgs.Data.StartsWith("STARTUP_VISIBLE|", StringComparison.Ordinal))
                    return;

                Interlocked.CompareExchange(ref visibleMarkerReceivedAt, Stopwatch.GetTimestamp(), 0);
                readyLine.TrySetResult(eventArgs.Data);
            };
            process.ErrorDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data != null)
                    errorLines.Enqueue(eventArgs.Data);
            };

            if (!process.Start())
                throw new InvalidOperationException("Failed to start a fresh startup benchmark child process.");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("The startup-visible benchmark child did not exit within 90 seconds.");
            }

            await process.WaitForExitAsync().ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                string errors = string.Join(Environment.NewLine, errorLines);
                string output = string.Join(Environment.NewLine, outputLines);
                throw new InvalidOperationException($"Startup benchmark child exited with code {process.ExitCode}.{Environment.NewLine}{errors}{Environment.NewLine}{output}");
            }

            if (!readyLine.Task.IsCompletedSuccessfully)
                throw new InvalidOperationException("Startup benchmark child exited before reporting a valid SpriteText frame.");

            string[] readyFields = (await readyLine.Task.ConfigureAwait(false)).Split('|');
            string? pixelLine = outputLines.FirstOrDefault(line => line.StartsWith("STARTUP_PIXEL|", StringComparison.Ordinal));
            string? retainedHeapLine = outputLines.FirstOrDefault(line => line.StartsWith("STARTUP_RETAINED_HEAP|", StringComparison.Ordinal));

            if (readyFields.Length != 19 || pixelLine == null || retainedHeapLine == null)
                throw new InvalidOperationException("Startup benchmark child emitted incomplete ready, pixel, or retained-heap metrics.");

            string[] pixelFields = pixelLine.Split('|');
            string[] retainedHeapFields = retainedHeapLine.Split('|');

            if (pixelFields.Length != 7 || retainedHeapFields.Length != 2)
                throw new InvalidOperationException("Startup benchmark child emitted an invalid pixel or retained-heap record.");

            double processStartToVisible = Stopwatch.GetElapsedTime(processStart, Interlocked.Read(ref visibleMarkerReceivedAt)).TotalMilliseconds;
            return new StartupChildResult(
                processStartToVisible,
                parseDouble(readyFields[1]),
                parseDouble(readyFields[2]),
                parseInt(readyFields[3]),
                parseDouble(readyFields[4]),
                parseInt(readyFields[5]),
                parseDouble(readyFields[6]),
                parseDouble(readyFields[7]),
                parseInt(readyFields[8]),
                parseLong(readyFields[9]),
                parseLong(readyFields[10]),
                parseInt(readyFields[11]),
                parseLong(readyFields[12]),
                parseLong(readyFields[13]),
                parseLong(readyFields[14]),
                parseLong(readyFields[15]),
                parseLong(retainedHeapFields[1]),
                parseLong(readyFields[16]),
                readyFields[17],
                readyFields[18] == "True",
                parseInt(pixelFields[1]),
                pixelFields[2],
                FormattableString.Invariant($"{parseInt(pixelFields[3])},{parseInt(pixelFields[4])},{parseInt(pixelFields[5])},{parseInt(pixelFields[6])}"));
        }

        private static void validateStartupChild(StartupChildResult result)
        {
            if (result.SentinelPixelCount <= 0)
                throw new InvalidOperationException("The startup frame did not contain visible pixels in the SpriteText bounds.");

            if (result.DrawCalls <= 0 || result.UploadRegions <= 0 || result.UploadPixels <= 0)
                throw new InvalidOperationException("The startup frame did not report text draw and glyph upload work.");

            if (result.FirstGlyphStoreUseFrame <= 0)
                throw new InvalidOperationException("Startup did not observe a visible glyph upload before the text frame.");
        }

        private static (StartupChildResult legacy, StartupChildResult r8) runBalancedGlyphStoragePair(
            string source,
            string fontPath,
            string rootPath,
            int fontSize,
            bool disableBlending,
            bool runLegacyFirst)
        {
            StartupChildResult first =
                runStartupChild(source, runLegacyFirst ? GlyphRenderingMode.RGBAGlyph : GlyphRenderingMode.R8Glyph,
                        fontPath, rootPath, fontSize, disableBlending, null, usePooledCoverageBuffers: true, waitForGpuCompletion: true)
                    .GetAwaiter().GetResult();
            Thread.Sleep(glyph_storage_inter_child_delay_ms);
            StartupChildResult second =
                runStartupChild(source, runLegacyFirst ? GlyphRenderingMode.R8Glyph : GlyphRenderingMode.RGBAGlyph,
                        fontPath, rootPath, fontSize, disableBlending, null, usePooledCoverageBuffers: true, waitForGpuCompletion: true)
                    .GetAwaiter().GetResult();
            validateStartupChild(first);
            validateStartupChild(second);

            var legacy = runLegacyFirst ? first : second;
            var r8 = runLegacyFirst ? second : first;
            return (legacy, r8);
        }

        private static void reportCoverageBufferMode(string label, StartupChildResult[] results)
        {
            Console.WriteLine($"-- {label} --");
            reportStartupPercentiles("Process.Start to visible", results.Select(result => result.ProcessStartToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Host.Run to visible", results.Select(result => result.HostRunToVisibleMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Face ready", results.Select(result => result.FaceReadyMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("First glyph present after DrawFrame", results.Select(result => result.FirstGlyphStoreUseMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("First glyph insertion frame draw time", results.Select(result => result.FirstGlyphStoreUseFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("First visible frame draw time", results.Select(result => result.VisibleFrameDrawMilliseconds).ToArray(), "ms");
            reportStartupPercentiles("Managed allocated", results.Select(result => (double)result.ManagedAllocatedBytes).ToArray(), "B");
            reportStartupPercentiles("Managed heap delta at visible frame", results.Select(result => (double)result.ManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Working-set delta at visible frame", results.Select(result => (double)result.WorkingSetDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Post-GC managed heap delta after capture", results.Select(result => (double)result.PostGcManagedHeapDeltaBytes).ToArray(), "B");
            reportStartupPercentiles("Tracked native texture payload peak", results.Select(result => (double)result.TexturePayloadBytes).ToArray(), "B");
            reportStartupPercentiles("Upload regions", results.Select(result => (double)result.UploadRegions).ToArray(), "regions");
            reportStartupPercentiles("Upload pixels", results.Select(result => (double)result.UploadPixels).ToArray(), "pixels");
            reportStartupPercentiles("Draw calls", results.Select(result => (double)result.DrawCalls).ToArray(), "calls");
            reportStartupPercentiles("Texture binds", results.Select(result => (double)result.TextureBinds).ToArray(), "binds");
            reportStartupPercentiles("First glyph present frame", results.Select(result => (double)result.FirstGlyphStoreUseFrame).ToArray(), "frames");
            Console.WriteLine($"Text pixel region (x,y,width,height)={string.Join(", ", results.Select(result => result.PixelRegion).Distinct(StringComparer.Ordinal))}.");
        }

        private static OutlineFont createStartupFont(string source, ResourceStore<byte[]> resources, string fontPath)
            => source switch
            {
                "file" => new OutlineFont(new FileResourceStore(fontPath), "font") { Resolution = 100 },
                "cached-file" => new OutlineFont(new StartupByteArrayResourceStore(fontPath), "font") { Resolution = 100 },
                _ => new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 },
            };

        private static void reportStartupPercentiles(string label, double[] samples, string unit)
        {
            Array.Sort(samples);
            Console.WriteLine(FormattableString.Invariant(
                $"{label} p50/p95/p99 (n={samples.Length})={percentile(samples, 0.50):F2}/{percentile(samples, 0.95):F2}/{percentile(samples, 0.99):F2} {unit}."));
        }

        private static double percentile(double[] sortedValues, double fraction)
            => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];

        public static void CompareStartupCaptures(string[] args)
        {
            if (args.Length != 2)
                throw new ArgumentException("Usage: --compare-startup-captures <legacy.png> <r8.png>");

            using var legacyStream = File.OpenRead(Path.GetFullPath(args[0]));
            using var arrayStream = File.OpenRead(Path.GetFullPath(args[1]));
            using RgbaImage legacy = ImageCodec.Decode(legacyStream);
            using RgbaImage array = ImageCodec.Decode(arrayStream);

            if (legacy.Width != array.Width || legacy.Height != array.Height)
                throw new InvalidOperationException("Startup captures have different dimensions.");

            long differentPixels = 0;
            long absoluteDifference = 0;
            int maximumDifference = 0;
            long legacyVisiblePixels = 0;
            long arrayVisiblePixels = 0;
            long foregroundPixels = 0;
            long foregroundDifferentPixels = 0;
            long foregroundAbsoluteDifference = 0;
            long differencesOver32 = 0;
            long differencesOver128 = 0;
            long legacyAlphaTotal = 0;
            long arrayAlphaTotal = 0;
            long redDifference = 0;
            long greenDifference = 0;
            long blueDifference = 0;
            long alphaDifference = 0;
            long redSignedDifference = 0;
            long greenSignedDifference = 0;
            long blueSignedDifference = 0;
            int firstDifferentX = legacy.Width;
            int firstDifferentY = legacy.Height;
            int lastDifferentX = -1;
            int lastDifferentY = -1;
            var highDifferenceSamples = new List<string>();

            for (int y = 0; y < legacy.Height; y++)
            {
                for (int x = 0; x < legacy.Width; x++)
                {
                    Rgba32 legacyPixel = legacy[x, y];
                    Rgba32 arrayPixel = array[x, y];
                    int redDelta = Math.Abs(legacyPixel.R - arrayPixel.R);
                    int greenDelta = Math.Abs(legacyPixel.G - arrayPixel.G);
                    int blueDelta = Math.Abs(legacyPixel.B - arrayPixel.B);
                    int alphaDelta = Math.Abs(legacyPixel.A - arrayPixel.A);
                    int pixelDifference = redDelta + greenDelta + blueDelta + alphaDelta;

                    redDifference += redDelta;
                    greenDifference += greenDelta;
                    blueDifference += blueDelta;
                    alphaDifference += alphaDelta;
                    redSignedDifference += legacyPixel.R - arrayPixel.R;
                    greenSignedDifference += legacyPixel.G - arrayPixel.G;
                    blueSignedDifference += legacyPixel.B - arrayPixel.B;

                    if (legacyPixel.A > 0 && legacyPixel.R + legacyPixel.G + legacyPixel.B > 64)
                        legacyVisiblePixels++;

                    if (arrayPixel.A > 0 && arrayPixel.R + arrayPixel.G + arrayPixel.B > 64)
                        arrayVisiblePixels++;

                    legacyAlphaTotal += legacyPixel.A;
                    arrayAlphaTotal += arrayPixel.A;

                    if (legacyPixel.R + legacyPixel.G + legacyPixel.B > 16
                        || arrayPixel.R + arrayPixel.G + arrayPixel.B > 16)
                    {
                        foregroundPixels++;
                        foregroundAbsoluteDifference += pixelDifference;

                        if (pixelDifference != 0)
                            foregroundDifferentPixels++;
                    }

                    if (pixelDifference != 0)
                    {
                        differentPixels++;
                        firstDifferentX = Math.Min(firstDifferentX, x);
                        firstDifferentY = Math.Min(firstDifferentY, y);
                        lastDifferentX = Math.Max(lastDifferentX, x);
                        lastDifferentY = Math.Max(lastDifferentY, y);
                    }

                    if (pixelDifference > 32)
                        differencesOver32++;

                    if (pixelDifference > 128)
                    {
                        differencesOver128++;

                        if (highDifferenceSamples.Count < 32)
                        {
                            highDifferenceSamples.Add(FormattableString.Invariant(
                                $"({x},{y}) A=({legacyPixel.R},{legacyPixel.G},{legacyPixel.B},{legacyPixel.A}) B=({arrayPixel.R},{arrayPixel.G},{arrayPixel.B},{arrayPixel.A})"));
                        }
                    }

                    absoluteDifference += pixelDifference;
                    maximumDifference = Math.Max(maximumDifference, pixelDifference);
                }
            }

            long comparedPixels = (long)legacy.Width * legacy.Height;
            Console.WriteLine(FormattableString.Invariant(
                $"Startup Legacy/R8 full-viewport comparison: {legacy.Width}x{legacy.Height}; different pixels {differentPixels:N0}/{comparedPixels:N0} ({differentPixels * 100.0 / comparedPixels:F3}%); mean abs RGBA/channel={absoluteDifference / (double)(comparedPixels * 4):F4}; abs channel deltas R/G/B/A={redDifference:N0}/{greenDifference:N0}/{blueDifference:N0}/{alphaDifference:N0}; signed Legacy-R8 RGB totals={redSignedDifference:N0}/{greenSignedDifference:N0}/{blueSignedDifference:N0}; pixels with summed RGBA diff >32/>128={differencesOver32:N0}/{differencesOver128:N0}; foreground union pixels={foregroundPixels:N0}, different={foregroundDifferentPixels:N0} ({foregroundDifferentPixels * 100.0 / foregroundPixels:F2}%), foreground mean abs channel difference={(foregroundPixels == 0 ? 0 : foregroundAbsoluteDifference / (double)(foregroundPixels * 4)):F2}; alpha total Legacy/R8={legacyAlphaTotal:N0}/{arrayAlphaTotal:N0}; max summed pixel diff={maximumDifference}; difference bounds=({firstDifferentX},{firstDifferentY})..({lastDifferentX},{lastDifferentY}); threshold-visible pixels Legacy/R8={legacyVisiblePixels:N0}/{arrayVisiblePixels:N0}."));
            Console.WriteLine($"First high-difference pixel samples: {string.Join("; ", highDifferenceSamples)}");
        }

        private static double parseDouble(string value) => double.Parse(value, CultureInfo.InvariantCulture);

        private static int parseInt(string value) => int.Parse(value, CultureInfo.InvariantCulture);

        private static long parseLong(string value) => long.Parse(value, CultureInfo.InvariantCulture);

        private sealed record StartupChildResult(
            double ProcessStartToVisibleMilliseconds,
            double HostRunToVisibleMilliseconds,
            double FaceReadyMilliseconds,
            int FaceReadyFrame,
            double FirstGlyphStoreUseMilliseconds,
            int FirstGlyphStoreUseFrame,
            double FirstGlyphStoreUseFrameDrawMilliseconds,
            double VisibleFrameDrawMilliseconds,
            int VisibleFrame,
            long DrawCalls,
            long TextureBinds,
            int UploadRegions,
            long UploadPixels,
            long ManagedAllocatedBytes,
            long ManagedHeapDeltaBytes,
            long WorkingSetDeltaBytes,
            long PostGcManagedHeapDeltaBytes,
            long TexturePayloadBytes,
            string DeviceDescription,
            bool UsesGlyphTextureArray,
            int SentinelPixelCount,
            string PixelHash,
            string PixelRegion);

        private sealed record StartupVisibleBenchmarkResults(
            DateTimeOffset CreatedAtUtc,
            string FontSource,
            string GlyphRenderingMode,
            string GlyphArrayMipmaps,
            int SampleCount,
            int FontSize,
            string Blending,
            string CoverageBufferMode,
            string CacheAndProcessState,
            StartupChildResult[] Samples);

        private sealed record CoverageBufferComparisonResults(
            DateTimeOffset CreatedAtUtc,
            string FontFixture,
            string GlyphRenderingMode,
            int FontSize,
            int ViewportWidth,
            int ViewportHeight,
            string GraphicsBackend,
            int PairCount,
            string CacheAndProcessState,
            bool[] PooledFirst,
            StartupChildResult[] PooledSamples,
            StartupChildResult[] AllocatedSamples);

        private sealed record GlyphArrayMipmapComparisonResults(
            DateTimeOffset CreatedAtUtc,
            string FontFixture,
            int FontSize,
            int ViewportWidth,
            int ViewportHeight,
            string GraphicsBackend,
            int PairCount,
            string CacheAndProcessState,
            bool[] MipmapsFirst,
            StartupChildResult[] WithoutMipmaps,
            StartupChildResult[] WithMipmaps);

        private sealed record GlyphStorageComparisonResults(
            DateTimeOffset CreatedAtUtc,
            string FontFixture,
            int FontSize,
            int ViewportWidth,
            int ViewportHeight,
            string GraphicsBackend,
            int PairCount,
            string CacheAndProcessState,
            bool[] LegacyFirst,
            StartupChildResult[] LegacySamples,
            StartupChildResult[] R8Samples);

        private sealed class StartupVisibleHost : OffscreenGameHost
        {
            private readonly bool waitForGpuCompletion;
            private readonly GlobalStatistic<long> rgbaBytes = GlobalStatistics.Get<long>("Native", "VeldridTexture");
            private readonly GlobalStatistic<long> arrayBytes = GlobalStatistics.Get<long>("Native", "VeldridGlyphTextureArray");
            private StartupVisibleGame? game;
            private long peakTexturePayloadBytes;
            private int frame;
            private int totalUploadRegions;
            private long totalUploadPixels;

            public StartupVisibleHost(string storagePath, GlyphRenderingMode glyphRenderingMode, bool waitForGpuCompletion = false)
                : base("issue57-startup-visible", startup_viewport_width, startup_viewport_height, storagePath)
            {
                RequestedGlyphRenderingMode = glyphRenderingMode;
                this.waitForGpuCompletion = waitForGpuCompletion;
            }

            public GlyphRenderingMode RequestedGlyphRenderingMode { get; }

            protected override void SetupConfig(IDictionary<FrameworkSetting, object> defaultOverrides)
            {
                defaultOverrides[FrameworkSetting.GlyphRenderingMode] = RequestedGlyphRenderingMode;
                base.SetupConfig(defaultOverrides);
                // Children share shader-cache storage, so a previous child's saved mode must not leak into this sample.
                Config.SetValue(FrameworkSetting.GlyphRenderingMode, RequestedGlyphRenderingMode);
            }

            public void SetGame(StartupVisibleGame startupGame) => game = startupGame;

            protected override void DrawFrame()
            {
                long drawFrameStartedAt = Stopwatch.GetTimestamp();
                Array.Clear(FrameStatistics.COUNTERS);
                base.DrawFrame();
                frame++;

                var renderer = (Renderer)Renderer;

                if (waitForGpuCompletion)
                    renderer.WaitUntilIdle();

                double drawFrameMilliseconds = Stopwatch.GetElapsedTime(drawFrameStartedAt).TotalMilliseconds;
                totalUploadRegions += renderer.TextureUploadRegionsThisFrame;
                totalUploadPixels += renderer.TextureUploadPixelsThisFrame;
                peakTexturePayloadBytes = Math.Max(peakTexturePayloadBytes, rgbaBytes.Value + arrayBytes.Value);
                game?.OnFrameRendered(
                    frame,
                    FrameStatistics.COUNTERS[(int)StatisticsCounterType.DrawCalls],
                    FrameStatistics.COUNTERS[(int)StatisticsCounterType.TextureBinds],
                    drawFrameMilliseconds,
                    totalUploadRegions,
                    totalUploadPixels,
                    peakTexturePayloadBytes);
            }
        }

        private sealed partial class StartupVisibleGame : Game
        {
            private readonly StartupVisibleHost host;
            private readonly OutlineGlyphStore glyphStore;
            private readonly string? capturePath;
            private readonly Container rows = new Container { RelativeSizeAxes = Axes.Both };
            private readonly SpriteText[] texts;
            private int[] startupCodepoints = Array.Empty<int>();
            private readonly int fontSize;
            private readonly int rowHeight;
            private readonly bool disableBlending;
            private readonly bool generateGlyphArrayMipmaps;
            private Task<RgbaImage>? verificationCapture;
            private long hostRunStartedAt;
            private long managedAllocatedBefore;
            private long managedHeapBefore;
            private long workingSetBefore;
            private long retainedHeapBaseline;
            private double faceReadyMilliseconds;
            private int faceReadyFrame;
            private double firstGlyphStoreUseMilliseconds;
            private int firstGlyphStoreUseFrame;
            private double firstGlyphStoreUseFrameDrawMilliseconds;
            private double visibleFrameDrawMilliseconds;
            private int updateFrame;
            private int visibleFramesForPixelVerification;
            private bool readyForVisibleFrame;
            private bool visibleFrameReported;

            public StartupVisibleGame(
                StartupVisibleHost host,
                OutlineGlyphStore glyphStore,
                string? capturePath,
                int fontSize,
                bool disableBlending,
                bool generateGlyphArrayMipmaps)
            {
                this.host = host;
                this.glyphStore = glyphStore;
                this.capturePath = capturePath;
                this.fontSize = fontSize;
                rowHeight = Math.Max(startup_visible_row_height, fontSize + 8);
                int visibleRowCount = Math.Min(startup_maximum_row_count, (startup_viewport_height + rowHeight - 1) / rowHeight);
                texts = new SpriteText[visibleRowCount];
                this.disableBlending = disableBlending;
                this.generateGlyphArrayMipmaps = generateGlyphArrayMipmaps;
                host.SetGame(this);
            }

            public void BeginStartupMeasurement(long startedAt, long allocatedBytes, long managedHeapBytes, long workingSetBytes, long retainedHeapBytes)
            {
                hostRunStartedAt = startedAt;
                managedAllocatedBefore = allocatedBytes;
                managedHeapBefore = managedHeapBytes;
                workingSetBefore = workingSetBytes;
                retainedHeapBaseline = retainedHeapBytes;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Fonts.AddTextureSource(glyphStore);

                if (generateGlyphArrayMipmaps)
                    Fonts.EnableGlyphTextureArrayForVisualTest(generateMipmaps: true);

                Add(rows);

                string[] titles = createStartupTitles();
                var visibleCodepoints = new List<int>(Math.Min(texts.Length, titles.Length) * 4);

                for (int i = 0; i < Math.Min(texts.Length, titles.Length); i++)
                {
                    foreach (var rune in titles[i].EnumerateRunes())
                        visibleCodepoints.Add(rune.Value);
                }

                startupCodepoints = visibleCodepoints.ToArray();

                for (int i = 0; i < texts.Length; i++)
                {
                    var text = new SpriteText
                    {
                        Text = titles[i % titles.Length],
                        Font = new FontUsage(startup_font_name, fontSize),
                        X = 24,
                        Y = i * rowHeight,
                    };

                    if (disableBlending)
                        text.Blending = BlendingParameters.None;

                    texts[i] = text;
                    rows.Add(text);
                }
            }

            protected override void Update()
            {
                base.Update();
                updateFrame++;

                if (!visibleFrameReported && updateFrame > 1800)
                {
                    int loadedRowCount = texts.Count(text => text is { IsLoaded: true, Width: > 0, Height: > 0 });
                    throw new TimeoutException(
                        $"The selected font and visible SpriteText rows did not reach a valid rendered frame after {updateFrame} updates "
                        + $"(faceLoaded={glyphStore.IsFontLoaded}, faceReadyFrame={faceReadyFrame}, loadedRows={loadedRowCount}/{texts.Length}, loadGeneration={Fonts.LoadGeneration}).");
                }

                if (glyphStore.IsFontLoaded && faceReadyFrame == 0)
                {
                    faceReadyMilliseconds = Stopwatch.GetElapsedTime(hostRunStartedAt).TotalMilliseconds;
                    faceReadyFrame = updateFrame;
                }

                readyForVisibleFrame = faceReadyFrame != 0
                                       && texts.All(text => text is { IsLoaded: true, Width: > 0, Height: > 0 });

                if (!visibleFrameReported)
                    return;

                if (verificationCapture == null)
                {
                    if (++visibleFramesForPixelVerification < 8)
                        return;

                    verificationCapture = host.CaptureAsync();
                    return;
                }

                if (!verificationCapture.IsCompleted)
                    return;

                using (RgbaImage image = verificationCapture.GetAwaiter().GetResult())
                {
                    (int sentinelPixelCount, string pixelHash, int pixelLeft, int pixelTop, int pixelWidth, int pixelHeight) = verifyPixels(image, texts);

                    if (sentinelPixelCount == 0)
                        throw new InvalidOperationException("No visible SpriteText pixels were found in the viewport region.");

                    Console.WriteLine(FormattableString.Invariant($"STARTUP_PIXEL|{sentinelPixelCount}|{pixelHash}|{pixelLeft}|{pixelTop}|{pixelWidth}|{pixelHeight}"));
                    Console.Out.Flush();

                    if (capturePath != null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(capturePath)!);
                        using var imageStream = File.Create(capturePath);
                        image.SaveAsPng(imageStream);
                    }
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                long postGcManagedHeapDelta = GC.GetTotalMemory(forceFullCollection: false) - retainedHeapBaseline;
                Console.WriteLine(FormattableString.Invariant($"STARTUP_RETAINED_HEAP|{postGcManagedHeapDelta}"));
                Console.Out.Flush();
                host.Exit();
            }

            public void OnFrameRendered(
                int frame,
                long drawCalls,
                long textureBinds,
                double drawFrameMilliseconds,
                int totalUploadRegions,
                long totalUploadPixels,
                long peakTexturePayloadBytes)
            {
                if (firstGlyphStoreUseFrame == 0 && IsFirstStartupGlyphUploaded)
                {
                    firstGlyphStoreUseFrame = frame;
                    firstGlyphStoreUseMilliseconds = Stopwatch.GetElapsedTime(hostRunStartedAt).TotalMilliseconds;
                    firstGlyphStoreUseFrameDrawMilliseconds = drawFrameMilliseconds;
                }

                if (visibleFrameReported || !readyForVisibleFrame || drawCalls <= 0 || !areStartupGlyphUploadsComplete())
                    return;

                visibleFrameReported = true;
                visibleFrameDrawMilliseconds = drawFrameMilliseconds;
                long managedAllocatedAfter = GC.GetTotalAllocatedBytes(precise: false);
                long managedHeapAfter = GC.GetTotalMemory(forceFullCollection: false);
                long workingSetAfter = Environment.WorkingSet;
                bool usesArray = Fonts.UsesGlyphTextureArray;

                if (host.RequestedGlyphRenderingMode == GlyphRenderingMode.R8Glyph && !usesArray)
                    throw new InvalidOperationException("R8GlyphArray was requested but the active D3D11 renderer did not enable the glyph texture array.");

                Console.WriteLine(FormattableString.Invariant(
                    $"STARTUP_VISIBLE|{Stopwatch.GetElapsedTime(hostRunStartedAt).TotalMilliseconds:F4}|{faceReadyMilliseconds:F4}|{faceReadyFrame}|{firstGlyphStoreUseMilliseconds:F4}|{firstGlyphStoreUseFrame}|{firstGlyphStoreUseFrameDrawMilliseconds:F4}|{visibleFrameDrawMilliseconds:F4}|{frame}|{drawCalls}|{textureBinds}|{totalUploadRegions}|{totalUploadPixels}|{managedAllocatedAfter - managedAllocatedBefore}|{managedHeapAfter - managedHeapBefore}|{workingSetAfter - workingSetBefore}|{peakTexturePayloadBytes}|{host.DeviceDescription}|{usesArray}"));
                Console.Out.Flush();
            }

            private bool areStartupGlyphUploadsComplete()
            {
                bool useGlyphTextureArray = Fonts.UsesGlyphTextureArray;

                foreach (int codepoint in startupCodepoints)
                {
                    if (Fonts.GetForSpriteText(startup_font_name, codepoint, useGlyphTextureArray) is not TexturedCharacterGlyph glyph
                        || !glyph.Texture.UploadComplete)
                    {
                        return false;
                    }
                }

                return true;
            }

            public bool IsFirstStartupGlyphUploaded
            {
                get
                {
                    if (startupCodepoints.Length == 0)
                        return false;

                    bool useGlyphTextureArray = Fonts.UsesGlyphTextureArray;

                    return Fonts.GetForSpriteText(startup_font_name, startupCodepoints[0], useGlyphTextureArray) is TexturedCharacterGlyph glyph
                           && glyph.Texture.UploadComplete;
                }
            }

            private static string[] createStartupTitles()
            {
                char[] characters = default_roboto_titles.SelectMany(title => title.EnumerateRunes())
                                                         .Select(rune => (char)rune.Value)
                                                         .Distinct()
                                                         .ToArray();

                if (characters.Length != 80)
                    throw new InvalidOperationException($"The fixed startup corpus changed: expected 80 scalars, got {characters.Length}.");

                return characters.Chunk(4).Select(chunk => new string(chunk)).ToArray();
            }

            private static (int SentinelPixelCount, string PixelHash, int Left, int Top, int Width, int Height) verifyPixels(RgbaImage image, IReadOnlyList<SpriteText> visibleTexts)
            {
                float left = float.MaxValue;
                float top = float.MaxValue;
                float right = float.MinValue;
                float bottom = float.MinValue;

                foreach (SpriteText text in visibleTexts)
                {
                    RectangleF bounds = text.ScreenSpaceDrawQuad.AABBFloat;
                    left = Math.Min(left, bounds.Left);
                    top = Math.Min(top, bounds.Top);
                    right = Math.Max(right, bounds.Right);
                    bottom = Math.Max(bottom, bounds.Bottom);
                }

                int regionLeft = Math.Clamp((int)MathF.Floor(left), 0, image.Width);
                int regionTop = Math.Clamp((int)MathF.Floor(top), 0, image.Height);
                int regionRight = Math.Clamp((int)MathF.Ceiling(right), regionLeft, image.Width);
                int regionBottom = Math.Clamp((int)MathF.Ceiling(bottom), regionTop, image.Height);
                int regionWidth = regionRight - regionLeft;
                int regionHeight = regionBottom - regionTop;
                int pixelCount = 0;
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                for (int y = regionTop; y < regionBottom; y++)
                {
                    ReadOnlySpan<Rgba32> row = image.PixelSpan.Slice(y * image.Width + regionLeft, regionWidth);

                    foreach (Rgba32 pixel in row)
                    {
                        hash.AppendData(new[] { pixel.A });

                        if (pixel.A > 0 && pixel.R + pixel.G + pixel.B > 64)
                            pixelCount++;
                    }
                }

                return (pixelCount, Convert.ToHexString(hash.GetHashAndReset()), regionLeft, regionTop, regionWidth, regionHeight);
            }
        }

        private sealed class StartupByteArrayResourceStore : IResourceStore<byte[]>
        {
            private readonly string path;
            private readonly Lock gate = new Lock();
            private byte[]? data;

            public StartupByteArrayResourceStore(string path)
            {
                this.path = path;
            }

            public byte[] Get(string name) => getData();

            public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
                => Task.Run(getData, cancellationToken);

            public Stream GetStream(string name) => new MemoryStream(getData(), writable: false);

            public IEnumerable<string> GetAvailableResources() => new[] { "font.ttf" };

            public void Dispose()
            {
            }

            private byte[] getData()
            {
                byte[]? current = Volatile.Read(ref data);

                if (current != null)
                    return current;

                lock (gate)
                {
                    current = data;

                    if (current != null)
                        return current;

                    current = File.ReadAllBytes(path);
                    Volatile.Write(ref data, current);
                    return current;
                }
            }
        }
    }

    // Appeases CodeFileSanity.
    internal static class BenchmarkSpriteTextStartup
    {
    }
}
