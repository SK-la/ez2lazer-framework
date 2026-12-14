// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osu.Framework.Statistics;
using osu.Framework.Testing;
using osu.Framework.Text;
using osu.Framework.Utils;

namespace osu.Framework.Benchmarks
{
    internal static partial class BenchmarkSpriteTextRunner
    {
        private const int warmup_frames = 180;
        private const int first_use_frames = 60;
        private const int sample_frames = 360;
        private const int multipage_sample_frames = 1200;
        private const int row_count = 28;
        private const int row_height = 28;
        private const int visible_row_count = 24;
        private const double p95_allowed_regression_fraction = 0.10;
        private const double p95_allowed_regression_milliseconds = 8;
        private const int pair_alphabet_first = 0x20;
        private const int pair_alphabet_length = 95;
        private const int multipage_store_count = 16;
        private const int multipage_glyph_first = 0x21;
        private const int multipage_glyph_count = 94;
        private static readonly string[] default_roboto_titles =
        {
            "Roboto Regular 0123456789", "The quick brown fox jumps over the lazy dog", "ABCDEFGHIJKLMNOPQRSTUVWXYZ",
            "abcdefghijklmnopqrstuvwxyz", "Symbols: !?.,:;+-=*/()[]{}"
        };

        public static void Run(string[] args)
        {
            if (args.Length is < 1 or > 3)
                throw new ArgumentException("Usage: --sprite-text-cjk <osu.Game.Resources.dll> [preloaded glyph count] [UTF-8 titles file]");

            using var resources = new ResourceStore<byte[]>(new DllResourceStore(Assembly.LoadFrom(Path.GetFullPath(args[0]))));
            int preloadCount = args.Length >= 2 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
            ArgumentOutOfRangeException.ThrowIfNegative(preloadCount);
            string[] titles = args.Length == 3
                ? File.ReadAllLines(args[2]).Where(title => !string.IsNullOrWhiteSpace(title)).ToArray()
                : new[]
                {
                    "星空のメロディー  夜空の彼方", "风起云涌  万物生长", "달빛 아래  별이 빛나는 밤", "終末の旅  静かな街",
                    "青空と夏の記憶", "繁星落在孤岛  纯白之境", "은하수 여행  기억의 조각", "紅蓮の光  水鏡の世界",
                    "海阔天空  追逐梦想", "花鳥風月  春の足音", "새벽의 노래  희망의 빛", "風の向こうへ  銀河鉄道",
                };

            if (titles.Length == 0)
                throw new ArgumentException("The titles file must contain at least one title.");

            using var storage = new TemporaryNativeStorage($"cjk-sprite-text-{Guid.NewGuid():N}");
            using var host = new BenchmarkHost(storage.GetFullPath(string.Empty));
            host.Run(new TitleListGame(host, resources, titles, preloadCount));
        }

        public static void RunColdBurst(string[] args)
        {
            bool paired = false;
            bool waves = false;
            var pending = new List<string>(args.Length);

            foreach (string arg in args)
            {
                if (arg == "paired")
                    paired = true;
                else if (arg == "waves")
                    waves = true;
                else
                    pending.Add(arg);
            }

            args = pending.ToArray();

            bool warmBeforeBurst = args.Length > 0 && args[^1] == "warm";
            if (warmBeforeBurst)
                args = args[..^1];

            (args, GlyphRenderingMode glyphRenderingMode) = consumeTrailingGlyphRenderingMode(args);

            if (args.Length != 1)
                throw new ArgumentException("Usage: --sprite-text-cold-burst <font-file> [automatic|r8|rgba] [warm] [paired] [waves]");

            if (waves)
            {
                runWavePaired(args[0]);
                return;
            }

            if (paired)
            {
                runColdBurstPaired(args[0], warmBeforeBurst);
                return;
            }

            Console.WriteLine(FormattableString.Invariant(
                $"P95 gate versus matched RGBA: each metric may regress by at most max({p95_allowed_regression_fraction:P0}, {p95_allowed_regression_milliseconds:F0} ms); active-load samples only."));

            runColdBurstOnce(args[0], glyphRenderingMode, warmBeforeBurst);
        }

        private static void runColdBurstPaired(string fontPath, bool warmBeforeBurst)
        {
            ColdBurstReport.BeginPaired();

            for (int round = 0; round < 2; round++)
            {
                runColdBurstOnce(fontPath, GlyphRenderingMode.RGBAGlyph, warmBeforeBurst);
                runColdBurstOnce(fontPath, GlyphRenderingMode.R8Glyph, warmBeforeBurst);
            }

            ColdBurstReport.WritePairedComparison();
        }

        private static class ColdBurstReport
        {
            internal readonly record struct Sample(
                GlyphRenderingMode Mode,
                string Device,
                double UpdateP95,
                double UpdateMax,
                double DrawP95,
                double DrawMax,
                double GpuP95,
                double GpuMax,
                double FrameP95,
                double FrameMax,
                double AllRowsVisibleMs,
                double FirstRowVisibleMs,
                double RowVisibleP95,
                int Pages,
                int Glyphs,
                int Fallbacks,
                GlyphUploadDiagnostics.Snapshot Diagnostics,
                double[] FrameTimes,
                double[] UpdateTimes,
                double[] DrawTimes,
                double[] GpuTimes);
            private static readonly List<Sample> samples = new List<Sample>();
            private static bool paired;

            public static void BeginPaired()
            {
                paired = true;
                samples.Clear();
            }

            public static void Add(Sample sample)
            {
                if (!paired)
                    return;

                samples.Add(sample);
            }

            public static void WritePairedComparison()
            {
                Sample[] rgba = samples.Where(sample => sample.Mode == GlyphRenderingMode.RGBAGlyph).ToArray();
                Sample[] r8 = samples.Where(sample => sample.Mode == GlyphRenderingMode.R8Glyph).ToArray();

                if (rgba.Length == 0 || r8.Length == 0)
                    throw new InvalidOperationException("Paired cold burst did not record both RGBA and R8.");

                double rgbaUpdate = percentile(pool(rgba, sample => sample.UpdateTimes));
                double r8Update = percentile(pool(r8, sample => sample.UpdateTimes));
                double rgbaDraw = percentile(pool(rgba, sample => sample.DrawTimes));
                double r8Draw = percentile(pool(r8, sample => sample.DrawTimes));
                double rgbaGpu = percentile(pool(rgba, sample => sample.GpuTimes));
                double r8Gpu = percentile(pool(r8, sample => sample.GpuTimes));
                double rgbaFrame = percentile(pool(rgba, sample => sample.FrameTimes));
                double r8Frame = percentile(pool(r8, sample => sample.FrameTimes));

                bool updatePass = withinGate(r8Update, rgbaUpdate);
                bool drawPass = withinGate(r8Draw, rgbaDraw);
                bool gpuPass = withinGate(r8Gpu, rgbaGpu);
                bool framePass = withinGate(r8Frame, rgbaFrame);

                Console.WriteLine($"Device: {rgba[0].Device}");
                Console.WriteLine(FormattableString.Invariant(
                    $"Paired P95 update RGBA/R8 {rgbaUpdate:F3}/{r8Update:F3} ms (allowance {allowance(rgbaUpdate):F3}, {(updatePass ? "pass" : "fail")}); draw {rgbaDraw:F3}/{r8Draw:F3} ({(drawPass ? "pass" : "fail")}); GPU {rgbaGpu:F3}/{r8Gpu:F3} ({(gpuPass ? "pass" : "fail")}); frame {rgbaFrame:F3}/{r8Frame:F3} ({(framePass ? "pass" : "fail")})."));
                Console.WriteLine(FormattableString.Invariant(
                    $"Visible all-rows ms RGBA [{string.Join(", ", rgba.Select(sample => sample.AllRowsVisibleMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))}] R8 [{string.Join(", ", r8.Select(sample => sample.AllRowsVisibleMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))}]."));
                Console.WriteLine(FormattableString.Invariant(
                    $"Frame max RGBA [{string.Join(", ", rgba.Select(sample => sample.FrameMax.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))}] R8 [{string.Join(", ", r8.Select(sample => sample.FrameMax.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))}]."));
                Console.WriteLine(paired && updatePass && drawPass && gpuPass && framePass
                    ? "Paired R8 vs RGBA P95 gate: pass."
                    : "Paired R8 vs RGBA P95 gate: fail.");

                static double[] pool(Sample[] runs, Func<Sample, double[]> select)
                    => runs.SelectMany(select).Order().ToArray();

                static double percentile(double[] sorted)
                    => sorted.Length == 0 ? 0 : sorted[(int)Math.Ceiling(0.95 * sorted.Length) - 1];

                static double allowance(double rgbaP95)
                    => Math.Max(p95_allowed_regression_fraction * rgbaP95, p95_allowed_regression_milliseconds);

                static bool withinGate(double r8P95, double rgbaP95)
                    => r8P95 <= rgbaP95 + allowance(rgbaP95);
            }
        }

        private static void runColdBurstOnce(string fontPath, GlyphRenderingMode glyphRenderingMode, bool warmBeforeBurst)
        {
            const int row_burst = 24;
            const int glyphs_per_row = 12;
            const int recorded_frames = 360;

            using var storage = new TemporaryNativeStorage($"cold-burst-{Guid.NewGuid():N}");
            using var host = new BenchmarkHost(storage.GetFullPath(string.Empty));
            host.Run(new ColdBurstGame(host, Path.GetFullPath(fontPath), row_burst, glyphs_per_row, recorded_frames, glyphRenderingMode, warmBeforeBurst));
        }

        private static void runWavePaired(string fontPath)
        {
            WaveReport.Begin();

            for (int round = 0; round < 2; round++)
            {
                runWaveOnce(fontPath, GlyphRenderingMode.RGBAGlyph);
                runWaveOnce(fontPath, GlyphRenderingMode.R8Glyph);
            }

            WaveReport.Write();
        }

        private static void runWaveOnce(string fontPath, GlyphRenderingMode mode)
        {
            using var storage = new TemporaryNativeStorage($"wave-burst-{Guid.NewGuid():N}");
            using var host = new BenchmarkHost(storage.GetFullPath(string.Empty));
            host.Run(new WaveBurstGame(host, Path.GetFullPath(fontPath), mode));
        }

        public static void RunRoboto(string[] args)
        {
            if (args.Length is < 1 or > 4 || args[0] is not ("outline" or "outline-file" or "outline-cached-file" or "bmfont"))
            {
                throw new ArgumentException(
                    "Usage: --sprite-text-roboto <outline|outline-file|outline-cached-file|bmfont> [UTF-8 titles file] [none|visible|all] [reflow|pair-low|pair-high|multipage]");
            }

            string outlineFontSource = args[0] switch
            {
                "outline-file" => "file",
                "outline-cached-file" => "cached-file",
                _ => "embedded",
            };
            bool useOutline = args[0] != "bmfont";
            string preloadMode = "all";
            string? titlesFile = null;
            bool reflow = false;
            string pairWorkload = "none";
            bool multiPage = false;

            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "reflow")
                    reflow = true;
                else if (args[i] == "multipage")
                    multiPage = true;
                else if (args[i] is "pair-low" or "pair-high")
                {
                    if (pairWorkload != "none" || reflow || multiPage)
                        throw new ArgumentException("Only one text-rebuild workload may be specified.");

                    pairWorkload = args[i];
                    reflow = true;
                }
                else if (args[i] is "none" or "visible" or "all")
                    preloadMode = args[i];
                else if (titlesFile == null)
                    titlesFile = args[i];
                else
                    throw new ArgumentException("Only one titles file, one preload mode, and one reflow option may be provided.");
            }

            if (pairWorkload != "none" && !useOutline)
                throw new ArgumentException("Pair-cardinality workloads require the Outline font source.");

            if (multiPage && (!useOutline || reflow || pairWorkload != "none" || titlesFile != null))
                throw new ArgumentException("The multipage workload requires Outline fonts without a custom titles file or another rebuild workload.");

            Assembly resourceAssembly = useOutline
                ? typeof(Game).Assembly
                : Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "osu.Framework.Tests.dll"));
            IResourceStore<byte[]> fontResources = new DllResourceStore(resourceAssembly);
            fontResources = new NamespacedResourceStore<byte[]>(fontResources,
                useOutline ? "Resources" : "Resources.Fonts.Roboto");

            using var resources = new ResourceStore<byte[]>(fontResources);
            using var outlineFontStorage = outlineFontSource == "embedded"
                ? null
                : new TemporaryNativeStorage($"roboto-font-source-{Guid.NewGuid():N}");
            string? outlineFontPath = outlineFontStorage?.GetFullPath("Roboto.ttf", createIfNotExisting: true);
            byte[]? cachedFontBytes = null;
            int copiedFontByteCount = 0;
            double fontMaterializationMilliseconds = 0;
            long fontMaterializationAllocatedBytes = 0;

            if (outlineFontSource != "embedded")
            {
                byte[] embeddedFontBytes = resources.Get("Fonts/Roboto/Roboto.ttf")
                                           ?? throw new InvalidOperationException("The embedded Roboto variable TTF was not found.");
                copiedFontByteCount = embeddedFontBytes.Length;

                File.WriteAllBytes(outlineFontPath!, embeddedFontBytes);

                if (outlineFontSource == "cached-file")
                {
                    long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                    long startedAt = Stopwatch.GetTimestamp();
                    cachedFontBytes = File.ReadAllBytes(outlineFontPath!);
                    fontMaterializationMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                    fontMaterializationAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

                    if (!cachedFontBytes.AsSpan().SequenceEqual(embeddedFontBytes))
                        throw new InvalidOperationException("The cached file font bytes differ from the embedded fixture.");
                }
            }

            if (outlineFontSource != "embedded")
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"Font-source fixture preparation outside game setup/first-use timing: copied file={copiedFontByteCount:N0} B; cached-file materialization={fontMaterializationMilliseconds:F4} ms / {fontMaterializationAllocatedBytes:N0} B; this runner writes a temp copy, not a system font path."));
            }

            string[] titles = titlesFile != null
                ? File.ReadAllLines(titlesFile).Where(title => !string.IsNullOrWhiteSpace(title)).ToArray()
                : default_roboto_titles;

            if (titlesFile == null)
            {
                char[] characters = default_roboto_titles.SelectMany(title => title.EnumerateRunes())
                                                         .Select(rune => (char)rune.Value)
                                                         .Distinct()
                                                         .ToArray();
                titles = characters.Chunk(3).Select(chunk => new string(chunk)).ToArray();
            }

            if (titles.Length == 0)
                throw new ArgumentException("The titles file must contain at least one title.");

            string? persistentShaderCachePath = Environment.GetEnvironmentVariable("EZ2LAZER_BENCHMARK_SHADER_CACHE_PATH");
            GlyphRenderingMode requestedGlyphRenderingMode = getRequestedGlyphRenderingMode();
            int kerningCacheEntryLimit = getKerningCacheEntryLimit();
            using var temporaryStorage = string.IsNullOrWhiteSpace(persistentShaderCachePath)
                ? new TemporaryNativeStorage($"roboto-sprite-text-{Guid.NewGuid():N}")
                : null;
            string hostStoragePath = temporaryStorage?.GetFullPath(string.Empty) ?? Path.GetFullPath(persistentShaderCachePath!);

            if (temporaryStorage == null)
            {
                Directory.CreateDirectory(hostStoragePath);
                Console.WriteLine($"Persistent benchmark shader cache: {hostStoragePath}");
            }

            Console.WriteLine($"Glyph storage mode requested: {requestedGlyphRenderingMode}.");
            using var host = new BenchmarkHost(hostStoragePath, requestedGlyphRenderingMode);
            host.Run(new TitleListGame(host, resources, titles, 0, useRoboto: true, useOutline, temporaryStorage, preloadMode, reflow, pairWorkload, multiPage, kerningCacheEntryLimit,
                outlineFontSource, outlineFontPath, cachedFontBytes, copiedFontByteCount));
        }

        public static void RunRobotoRuntimeSwitch(string[] args)
        {
            if (args.Length != 1 || args[0] is not ("embedded" or "file" or "cached-file"))
                throw new ArgumentException("Usage: --sprite-text-roboto-switch <embedded|file|cached-file>");

            string outlineFontSource = args[0];
            using var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
            byte[] fontBytes = resources.Get("Fonts/Roboto/Roboto.ttf")
                               ?? throw new InvalidOperationException("The embedded Roboto variable TTF was not found.");
            using var fontStorage = new TemporaryNativeStorage($"roboto-runtime-switch-font-{Guid.NewGuid():N}");
            string filePath = fontStorage.GetFullPath("Roboto.ttf", createIfNotExisting: true);
            File.WriteAllBytes(filePath, fontBytes);
            char[] characters = default_roboto_titles.SelectMany(title => title.EnumerateRunes())
                                                     .Select(rune => (char)rune.Value)
                                                     .Distinct()
                                                     .ToArray();
            string[] titles = characters.Chunk(3).Select(chunk => new string(chunk)).ToArray();

            if (outlineFontSource == "cached-file")
            {
                byte[] verificationBytes = File.ReadAllBytes(filePath);

                if (!verificationBytes.AsSpan().SequenceEqual(fontBytes))
                    throw new InvalidOperationException("The cached file font bytes differ from the embedded fixture.");
            }

            string? persistentShaderCachePath = Environment.GetEnvironmentVariable("EZ2LAZER_BENCHMARK_SHADER_CACHE_PATH");
            using var temporaryStorage = string.IsNullOrWhiteSpace(persistentShaderCachePath)
                ? new TemporaryNativeStorage($"roboto-runtime-switch-{Guid.NewGuid():N}")
                : null;
            string hostStoragePath = temporaryStorage?.GetFullPath(string.Empty) ?? Path.GetFullPath(persistentShaderCachePath!);

            if (temporaryStorage == null)
            {
                Directory.CreateDirectory(hostStoragePath);
                Console.WriteLine($"Persistent benchmark shader cache: {hostStoragePath}");
            }

            Console.WriteLine(FormattableString.Invariant(
                $"Runtime font switch source={outlineFontSource}; fixed Roboto bytes={fontBytes.Length:N0}; OS file cache is prewarmed by fixture verification; cached-file bytes load lazily on the font worker; no system font directory is queried."));
            Console.WriteLine(
                $"Workload: built-in fallback warmed for {warmup_frames} frames, then the existing 27-string/80-scalar SpriteText corpus switches at runtime; selected face is lazy and no system catalog is queried.");

            using var host = new BenchmarkHost(hostStoragePath);
            host.Run(new RuntimeFontSwitchGame(host, resources, titles, outlineFontSource, filePath));
        }

        private static int getKerningCacheEntryLimit()
        {
            string? configuredLimit = Environment.GetEnvironmentVariable("EZ2LAZER_BENCHMARK_KERNING_CACHE_LIMIT");

            if (string.IsNullOrWhiteSpace(configuredLimit))
                return OutlineGlyphStore.DEFAULT_KERNING_CACHE_ENTRY_LIMIT;

            if (!int.TryParse(configuredLimit, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int limit)
                || limit <= 0)
            {
                throw new ArgumentException("EZ2LAZER_BENCHMARK_KERNING_CACHE_LIMIT must be a positive integer.");
            }

            return limit;
        }

        private static GlyphRenderingMode getRequestedGlyphRenderingMode()
        {
            string? configuredMode = Environment.GetEnvironmentVariable("EZ2LAZER_BENCHMARK_GLYPH_RENDERING_MODE");

            if (string.IsNullOrWhiteSpace(configuredMode))
                return GlyphRenderingMode.Automatic;

            if (!Enum.TryParse(configuredMode, ignoreCase: true, out GlyphRenderingMode mode)
                || !Enum.IsDefined(mode))
            {
                throw new ArgumentException("EZ2LAZER_BENCHMARK_GLYPH_RENDERING_MODE must be Automatic, Legacy, or R8GlyphArray.");
            }

            return mode;
        }

        public static void ReportRobotoMetrics(string[] args)
        {
            if (args.Length > 1)
                throw new ArgumentException("Usage: --sprite-text-roboto-metrics [UTF-8 titles file]");

            string[] titles = args.Length == 1
                ? File.ReadAllLines(args[0]).Where(title => !string.IsNullOrWhiteSpace(title)).ToArray()
                : default_roboto_titles;

            if (titles.Length == 0)
                throw new ArgumentException("The titles file must contain at least one title.");

            int[] codepoints = titles.SelectMany(title => title.EnumerateRunes().ToArray())
                                     .Select(rune => rune.Value)
                                     .Distinct()
                                     .Order()
                                     .ToArray();
            (int left, int right)[] kerningPairs = titles.SelectMany(title =>
            {
                int[] scalars = title.EnumerateRunes().Select(rune => rune.Value).ToArray();
                return Enumerable.Range(1, Math.Max(0, scalars.Length - 1))
                                 .Select(i => (scalars[i - 1], scalars[i]));
            }).Distinct().ToArray();

            using var outlineResources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
            using var bitmapResources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(
                new DllResourceStore(Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "osu.Framework.Tests.dll"))), "Resources.Fonts.Roboto"));
            using var outlineFont = new OutlineFont(outlineResources, "Fonts/Roboto/Roboto") { Resolution = 100 };
            var outlineStore = new OutlineGlyphStore(outlineFont, new FontVariation { NamedInstance = "Roboto-Regular" }, "Roboto-Regular");
            var bitmapStore = new GlyphStore(bitmapResources, "Roboto-Regular");

            outlineStore.LoadFontAsync().GetAwaiter().GetResult();
            bitmapStore.LoadFontAsync().GetAwaiter().GetResult();

            Console.WriteLine(
                $"Roboto fixture metrics: {codepoints.Length} unique scalars, {titles.Length} strings; outline baseline={outlineStore.Baseline}, BMFont baseline={bitmapStore.Baseline}.");
            int uncovered = 0;
            int metricDifferences = 0;
            int rasterDifferences = 0;
            int dimensionDifferences = 0;
            long alphaDifferenceTotal = 0;
            long comparedPixels = 0;
            int maxAlphaDifference = 0;

            foreach (int codepoint in codepoints)
            {
                CharacterGlyph? outlineGlyph = outlineStore.Get(codepoint);
                CharacterGlyph? bitmapGlyph = bitmapStore.Get(codepoint);
                using TextureUpload outlineTexture = outlineStore.Get($"Roboto-Regular/{codepoint:x}");
                using TextureUpload? bitmapTexture = bitmapStore.Get($"Roboto-Regular/{codepoint:x}");

                if (outlineGlyph == null || bitmapGlyph == null || bitmapTexture == null)
                {
                    Console.WriteLine($"U+{codepoint:X}: missing outline={outlineGlyph == null}, BMFont={bitmapGlyph == null || bitmapTexture == null}.");
                    uncovered++;
                    continue;
                }

                bool metricDiffers = differs(outlineGlyph.XOffset, bitmapGlyph.XOffset)
                                     || differs(outlineGlyph.YOffset, bitmapGlyph.YOffset)
                                     || differs(outlineGlyph.XAdvance, bitmapGlyph.XAdvance)
                                     || differs(outlineGlyph.Baseline, bitmapGlyph.Baseline);
                if (metricDiffers)
                    metricDifferences++;

                int pixelDiffCount = 0;
                long pixelDiffSum = 0;
                int pixelDiffMax = 0;
                bool dimensionsDiffer = outlineTexture.Width != bitmapTexture.Width || outlineTexture.Height != bitmapTexture.Height;
                int comparedWidth = Math.Min(outlineTexture.Width, bitmapTexture.Width);
                int comparedHeight = Math.Min(outlineTexture.Height, bitmapTexture.Height);
                var outlinePixels = outlineTexture.Data;
                var bitmapPixels = bitmapTexture.Data;

                for (int y = 0; y < comparedHeight; y++)
                {
                    for (int x = 0; x < comparedWidth; x++)
                    {
                        int i = y * outlineTexture.Width + x;
                        int j = y * bitmapTexture.Width + x;
                        int difference = Math.Abs(outlinePixels[i].A - bitmapPixels[j].A);
                        if (difference != 0)
                            pixelDiffCount++;
                        pixelDiffSum += difference;
                        pixelDiffMax = Math.Max(pixelDiffMax, difference);
                    }
                }

                if (dimensionsDiffer)
                    dimensionDifferences++;
                if (dimensionsDiffer || pixelDiffCount > 0)
                    rasterDifferences++;
                comparedPixels += (long)comparedWidth * comparedHeight;
                alphaDifferenceTotal += pixelDiffSum;
                maxAlphaDifference = Math.Max(maxAlphaDifference, pixelDiffMax);

                Console.WriteLine(FormattableString.Invariant(
                    $"U+{codepoint:X}: size {outlineTexture.Width}x{outlineTexture.Height}/{bitmapTexture.Width}x{bitmapTexture.Height} (overlap {comparedWidth}x{comparedHeight}); offset ({outlineGlyph.XOffset:F2},{outlineGlyph.YOffset:F2})/({bitmapGlyph.XOffset:F2},{bitmapGlyph.YOffset:F2}); advance {outlineGlyph.XAdvance:F2}/{bitmapGlyph.XAdvance:F2}; baseline {outlineGlyph.Baseline:F2}/{bitmapGlyph.Baseline:F2}; alpha differing pixels {pixelDiffCount}/{(long)comparedWidth * comparedHeight}, max {pixelDiffMax}, sum {pixelDiffSum}."));
            }

            int kerningDifferenceCount = 0;

            foreach ((int left, int right) in kerningPairs)
            {
                int outlineKerning = outlineStore.GetKerning(left, right);
                int bitmapKerning = bitmapStore.GetKerning(left, right);

                if (outlineKerning != bitmapKerning)
                {
                    kerningDifferenceCount++;
                    Console.WriteLine($"Kerning U+{left:X}/U+{right:X}: {outlineKerning}/{bitmapKerning}.");
                }
            }

            Console.WriteLine(FormattableString.Invariant(
                $"Summary: missing={uncovered}, glyphs with metric differences={metricDifferences}, glyphs with raster differences={rasterDifferences} (dimension differences={dimensionDifferences}), different kerning pairs={kerningDifferenceCount}, compared overlap pixels={comparedPixels}, mean absolute alpha difference={(comparedPixels == 0 ? 0 : (double)alphaDifferenceTotal / comparedPixels):F3}, max alpha difference={maxAlphaDifference}."));

            static bool differs(float left, float right) => Math.Abs(left - right) > 0.01f;
        }

        private sealed class BenchmarkHost : OffscreenGameHost
        {
            private readonly GlobalStatistic<int> bindFlushes = GlobalStatistics.Get<int>(nameof(FlushBatchSource), nameof(FlushBatchSource.BindTexture));
            private readonly GlobalStatistic<long> rgbaBytes = GlobalStatistics.Get<long>("Native", "VeldridTexture");
            private readonly GlobalStatistic<long> arrayBytes = GlobalStatistics.Get<long>("Native", "VeldridGlyphTextureArray");
            private readonly int[] flushSamples = new int[multipage_sample_frames];
            private readonly int[] uploadRegionSamples = new int[multipage_sample_frames];
            private readonly int[] uploadPixelSamples = new int[multipage_sample_frames];
            private int measuredFrames;
            private int framesToMeasure;
            public Action? FrameDrawn;

            public BenchmarkHost(string path)
            private long managedHeapAtSampleStart;
            private long workingSetAtSampleStart;
            private long peakRgbaTextureBytes;
            private long peakGlyphArrayTextureBytes;
            private bool? effectiveGlyphTextureArrayMode;
            private double? fontFaceReadyMilliseconds;
            private int? fontFaceReadySampleFrame;

            public BenchmarkHost(string path, GlyphRenderingMode requestedGlyphRenderingMode = GlyphRenderingMode.Automatic)
                : base("cjk-sprite-text", 960, 720, path)
            {
                RequestedGlyphRenderingMode = requestedGlyphRenderingMode;
            }

            public GlyphRenderingMode RequestedGlyphRenderingMode { get; }

            private bool effectiveUsesGlyphTextureArray
                => effectiveGlyphTextureArrayMode ?? throw new InvalidOperationException("The benchmark game has not reported its active glyph storage mode.");

            public void RecordEffectiveGlyphTextureArrayMode(bool enabled) => effectiveGlyphTextureArrayMode = enabled;

            protected override void SetupConfig(IDictionary<FrameworkSetting, object> defaultOverrides)
            {
                defaultOverrides[FrameworkSetting.GlyphRenderingMode] = RequestedGlyphRenderingMode;
                base.SetupConfig(defaultOverrides);
                Config.SetValue(FrameworkSetting.GlyphRenderingMode, RequestedGlyphRenderingMode);
            }

            public long PeakTrackedTextureBytes { get; private set; }

            public void StartSample(int frames)
            {
                measuredFrames = 0;
                framesToMeasure = frames;
                StartRecording(frames);
                managedHeapAtSampleStart = GC.GetTotalMemory(forceFullCollection: false);
                workingSetAtSampleStart = Environment.WorkingSet;
            }

            public void RecordFontFaceReady(double milliseconds, int sampleFrame)
            {
                fontFaceReadyMilliseconds = milliseconds;
                fontFaceReadySampleFrame = sampleFrame;
            }

            protected override void DrawFrame()
            {
                Array.Clear(FrameStatistics.COUNTERS);
                base.DrawFrame();
                FrameDrawn?.Invoke();
                PeakTrackedTextureBytes = Math.Max(PeakTrackedTextureBytes, rgbaBytes.Value + arrayBytes.Value);
                peakRgbaTextureBytes = Math.Max(peakRgbaTextureBytes, rgbaBytes.Value);
                peakGlyphArrayTextureBytes = Math.Max(peakGlyphArrayTextureBytes, arrayBytes.Value);

                if (measuredFrames < framesToMeasure)
                {
                    int sample = measuredFrames++;
                    flushSamples[sample] = bindFlushes.Value;

                    var renderer = (Renderer)Renderer;
                    uploadRegionSamples[sample] = renderer.TextureUploadRegionsThisFrame;
                    uploadPixelSamples[sample] = renderer.TextureUploadPixelsThisFrame;
                }
            }

            public void Report(string scenario, OffscreenFrameRecording recording, int r8Glyphs = 0, int r8Fallbacks = 0)
            {
                double[] updateTimes = recording.UpdateTimes.ToArray();
                double[] drawTimes = recording.DrawTimes.ToArray();
                double[] gpuTimes = recording.GpuTimes.ToArray();
                long managedHeapAtSampleEnd = GC.GetTotalMemory(forceFullCollection: false);
                long workingSetAtSampleEnd = Environment.WorkingSet;
                double[] frameTimes = new double[recording.Frames];

                for (int i = 0; i < frameTimes.Length; i++)
                    frameTimes[i] = updateTimes[i] + drawTimes[i] + gpuTimes[i];

                Array.Sort(updateTimes);
                Array.Sort(drawTimes);
                Array.Sort(gpuTimes);
                Array.Sort(frameTimes);

                Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{0} update max/p50/p95 {1:F3}/{2:F3}/{3:F3} ms; draw max/p95 {4:F3}/{5:F3} ms; GPU max/p95 {6:F3}/{7:F3} ms; frame max/p50/p95/p99 {8:F3}/{9:F3}/{10:F3}/{11:F3} ms; managed bytes/frame {12:F0}.",
                    scenario,
                    updateTimes[^1],
                    percentile(updateTimes, 0.50),
                    percentile(updateTimes, 0.95),
                    drawTimes[^1],
                    percentile(drawTimes, 0.95),
                    gpuTimes[^1],
                    percentile(gpuTimes, 0.95),
                    frameTimes[^1],
                    percentile(frameTimes, 0.50),
                    percentile(frameTimes, 0.95),
                    percentile(frameTimes, 0.99),
                    recording.AllocatedBytes.Average()));
                Console.WriteLine(FormattableString.Invariant(
                    $"{scenario} frame p50/p95/p99 (n={recording.Frames}) {percentile(0.50):F3}/{percentile(0.95):F3}/{percentile(0.99):F3} ms; managed bytes/frame {recording.AllocatedBytes.Average():F0}."));
                Console.WriteLine(FormattableString.Invariant(
                    $"{scenario} component ms p50/p95/p99: update {formatPercentiles(recording.UpdateTimes)}, draw {formatPercentiles(recording.DrawTimes)}, GPU wait {formatPercentiles(recording.GpuTimes)}."));

                long[] allocatedBytes = recording.AllocatedBytes.OrderBy(bytes => bytes).ToArray();
                int[] uploadRegions = uploadRegionSamples.Take(recording.Frames).OrderBy(regions => regions).ToArray();
                int[] uploadPixels = uploadPixelSamples.Take(recording.Frames).OrderBy(pixels => pixels).ToArray();
                int firstUploadFrame = Array.FindIndex(uploadRegionSamples, 0, recording.Frames, regions => regions > 0) + 1;
                int lastUploadFrame = Array.FindLastIndex(uploadRegionSamples, recording.Frames - 1, recording.Frames, regions => regions > 0) + 1;
                int drawCallsIndex = Array.IndexOf(recording.CounterNames, "DrawCalls");
                int firstVisibleFrame = drawCallsIndex < 0
                    ? 0
                    : Array.FindIndex(recording.Counters[drawCallsIndex], calls => calls > 0) + 1;
                Console.WriteLine(FormattableString.Invariant(
                    $"Managed allocation/frame p50/p95/p99 {percentileLong(allocatedBytes, 0.50):N0}/{percentileLong(allocatedBytes, 0.95):N0}/{percentileLong(allocatedBytes, 0.99):N0} B."));

                if (scenario == "First-use")
                {
                    int firstDrawAfterFaceReady = 0;

                    if (drawCallsIndex >= 0 && fontFaceReadySampleFrame is int faceReadyFrame)
                    {
                        for (int i = Math.Max(0, faceReadyFrame - 1); i < recording.Frames; i++)
                        {
                            if (recording.Counters[drawCallsIndex][i] > 0)
                            {
                                firstDrawAfterFaceReady = i + 1;
                                break;
                            }
                        }
                    }

                    Console.WriteLine(FormattableString.Invariant(
                        $"All measured font stores ready after {fontFaceReadyMilliseconds?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "not observed"} ms (sample frame {fontFaceReadySampleFrame ?? 0}); first renderer draw {firstVisibleFrame}; first renderer draw at/after stores ready {firstDrawAfterFaceReady}; first/last upload frame {firstUploadFrame}/{lastUploadFrame} (1-based; 0 means none in sample)."));
                }

                foreach (string counter in new[] { "DrawCalls", "TextureBinds", "ShaderBinds" })
                {
                    int index = Array.IndexOf(recording.CounterNames, counter);
                    long[] values = recording.Counters[index].OrderBy(value => value).ToArray();
                    Console.WriteLine(FormattableString.Invariant(
                        $"{counter}/frame p50/p95/p99 {percentileLong(values, 0.50)}/{percentileLong(values, 0.95)}/{percentileLong(values, 0.99)}; mean {values.Average():F2}."));
                }

                Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Texture-bind flushes/frame {0:F2}; peak tracked texture payload {1:N0} bytes; R8 glyphs {2}; R8 fallbacks {3}.",
                    flushSamples.Take(recording.Frames).Average(),
                    PeakTrackedTextureBytes,
                    r8Glyphs,
                    r8Fallbacks));

                static double percentile(double[] sorted, double fraction) => sorted[(int)Math.Ceiling(fraction * sorted.Length) - 1];
            }
        }

        private static class WaveReport
        {
            internal readonly record struct Sample(
                GlyphRenderingMode Mode,
                string Device,
                double FirstVisibleMs,
                double AllWavesMs,
                double PostUpdateP95,
                double PostUpdateMax,
                double PostDrawP95,
                double PostDrawMax,
                double PostGpuP95,
                double PostGpuMax,
                double PostFrameP95,
                double PostFrameMax,
                int Fallbacks);

            private static readonly List<Sample> samples = new List<Sample>();

            public static void Begin() => samples.Clear();

            public static void Add(Sample sample) => samples.Add(sample);

            public static void Write()
            {
                Sample[] rgba = samples.Where(sample => sample.Mode == GlyphRenderingMode.RGBAGlyph).ToArray();
                Sample[] r8 = samples.Where(sample => sample.Mode == GlyphRenderingMode.R8Glyph).ToArray();

                if (rgba.Length == 0 || r8.Length == 0)
                    return;

                Console.WriteLine($"Wave device: {rgba[0].Device}");
                Console.WriteLine(FormattableString.Invariant(
                    $"First visible ms RGBA [{join(rgba, sample => sample.FirstVisibleMs)}] R8 [{join(r8, sample => sample.FirstVisibleMs)}]."));
                Console.WriteLine(FormattableString.Invariant(
                    $"First visible to all waves ms RGBA [{join(rgba, sample => sample.AllWavesMs)}] R8 [{join(r8, sample => sample.AllWavesMs)}]."));
                Console.WriteLine(FormattableString.Invariant(
                    $"Post-visible frame P95/max RGBA {rgba.Max(sample => sample.PostFrameP95):F1}/{rgba.Max(sample => sample.PostFrameMax):F1} ms; R8 {r8.Max(sample => sample.PostFrameP95):F1}/{r8.Max(sample => sample.PostFrameMax):F1} ms."));
                Console.WriteLine(FormattableString.Invariant(
                    $"Post-visible update P95/max RGBA {rgba.Max(sample => sample.PostUpdateP95):F1}/{rgba.Max(sample => sample.PostUpdateMax):F1}; draw {rgba.Max(sample => sample.PostDrawP95):F1}/{rgba.Max(sample => sample.PostDrawMax):F1}; GPU {rgba.Max(sample => sample.PostGpuP95):F1}/{rgba.Max(sample => sample.PostGpuMax):F1}."));
                Console.WriteLine(FormattableString.Invariant(
                    $"Post-visible update P95/max R8 {r8.Max(sample => sample.PostUpdateP95):F1}/{r8.Max(sample => sample.PostUpdateMax):F1}; draw {r8.Max(sample => sample.PostDrawP95):F1}/{r8.Max(sample => sample.PostDrawMax):F1}; GPU {r8.Max(sample => sample.PostGpuP95):F1}/{r8.Max(sample => sample.PostGpuMax):F1}."));

                static string join(Sample[] runs, Func<Sample, double> select)
                    => string.Join(", ", runs.Select(sample => select(sample).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)));
            }
        }

        private sealed partial class WaveBurstGame : Game
        {
            private const int first_rows = 8;
            private const int later_waves = 4;
            private const int rows_per_wave = 8;
            private const int glyphs_per_row = 12;
            private const int wave_gap_frames = 6;
            private const int recorded_frames = 360;

            private readonly BenchmarkHost host;
            private readonly string fontPath;
            private readonly GlyphRenderingMode glyphRenderingMode;
            private readonly Container rows = new Container { RelativeSizeAxes = Axes.Both };
            private readonly List<SpriteText>[] waves = new List<SpriteText>[1 + later_waves];
            private readonly int[] waveAddedFrame = new int[1 + later_waves];
            private readonly int[] waveReadyFrame = new int[1 + later_waves];
            private string[] titles = Array.Empty<string>();
            private bool started;
            private int frameIndex;
            private int wavesAdded;
            private int nextWaveFrame = int.MaxValue;
            private long startedAt;
            private double firstVisibleMs = -1;
            private double allWavesMs = -1;

            [Resolved]
            private FrameworkConfigManager config { get; set; } = null!;

            public WaveBurstGame(BenchmarkHost host, string fontPath, GlyphRenderingMode glyphRenderingMode)
            {
                this.host = host;
                this.fontPath = fontPath;
                this.glyphRenderingMode = glyphRenderingMode;

                for (int i = 0; i < waves.Length; i++)
                {
                    waves[i] = new List<SpriteText>();
                    waveAddedFrame[i] = -1;
                    waveReadyFrame[i] = -1;
                }
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                config.GetBindable<GlyphRenderingMode>(FrameworkSetting.GlyphRenderingMode).Value = glyphRenderingMode;

                var outlineFont = new OutlineFont(new ResourceStore<byte[]>(new FileResourceStore(fontPath)), Path.GetFileNameWithoutExtension(fontPath))
                {
                    Resolution = 100
                };
                var glyphStore = new OutlineGlyphStore(outlineFont, nameOverride: "Cold");
                glyphStore.LoadFontAsync().WaitSafely();
                Fonts.AddTextureSource(glyphStore);

                const int needed = (1 + later_waves) * rows_per_wave * glyphs_per_row;
                var codepoints = new List<int>(needed);

                for (int codepoint = 0x4e00; codepoint <= 0x9fff && codepoints.Count < needed; codepoint++)
                {
                    if (glyphStore.HasGlyph(codepoint))
                        codepoints.Add(codepoint);
                }

                if (codepoints.Count < needed)
                    throw new InvalidOperationException($"Font exposes {codepoints.Count} BMP Han glyphs, fewer than {needed}.");

                titles = new string[needed / glyphs_per_row];

                for (int row = 0; row < titles.Length; row++)
                {
                    titles[row] = string.Create(glyphs_per_row, (codepoints, row, glyphs_per_row), static (span, state) =>
                    {
                        for (int i = 0; i < span.Length; i++)
                            span[i] = (char)state.codepoints[(state.row * state.glyphs_per_row) + i];
                    });
                }

                Console.WriteLine($"{host.DeviceDescription}; wave glyphRenderingMode={glyphRenderingMode}; first={first_rows}; later={later_waves}x{rows_per_wave}; gap={wave_gap_frames} frames.");
                Add(rows);
            }

            protected override void Update()
            {
                base.Update();

                if (!started)
                {
                    addWave();
                    host.StartRecording(recorded_frames);
                    startedAt = Stopwatch.GetTimestamp();
                    started = true;
                }
                else if (firstVisibleMs >= 0 && wavesAdded <= later_waves && frameIndex >= nextWaveFrame)
                {
                    addWave();
                    nextWaveFrame = frameIndex + wave_gap_frames;
                }

                int recorded = frameIndex;
                markReady(recorded);

                if (host.TakeRecording() is OffscreenFrameRecording recording)
                    finish(recording);

                frameIndex++;
            }

            private void addWave()
            {
                int wave = wavesAdded++;
                waveAddedFrame[wave] = frameIndex;
                int rowBase = wave * rows_per_wave;

                for (int row = 0; row < rows_per_wave; row++)
                {
                    var text = new SpriteText
                    {
                        Text = titles[rowBase + row],
                        Font = new FontUsage("Cold", 21),
                        X = 24,
                        Y = ((wave * rows_per_wave) + row) * row_height
                    };
                    waves[wave].Add(text);
                    rows.Add(text);
                }
            }

            private void markReady(int recorded)
            {
                outer: for (int wave = 0; wave < wavesAdded; wave++)
                {
                    if (waveReadyFrame[wave] >= 0)
                        continue;

                    for (int i = 0; i < waves[wave].Count; i++)
                    {
                        if (!waves[wave][i].IsGlyphDrawReady)
                        {
                            continue outer;
                        }
                    }

                    waveReadyFrame[wave] = recorded;

                    if (wave == 0)
                    {
                        firstVisibleMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                        nextWaveFrame = recorded + wave_gap_frames;
                    }
                }

                if (allWavesMs < 0 && wavesAdded == 1 + later_waves && Array.IndexOf(waveReadyFrame, -1) < 0)
                    allWavesMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds - firstVisibleMs;
            }

            private void finish(OffscreenFrameRecording recording)
            {
                int firstFrame = waveReadyFrame[0] < 0 ? 0 : waveReadyFrame[0];
                int last = recording.Frames;
                int postCount = Math.Max(0, last - firstFrame);
                double[] update = new double[postCount];
                double[] draw = new double[postCount];
                double[] gpu = new double[postCount];
                double[] frame = new double[postCount];

                for (int i = 0; i < postCount; i++)
                {
                    int source = firstFrame + i;
                    update[i] = recording.UpdateTimes[source];
                    draw[i] = recording.DrawTimes[source];
                    gpu[i] = recording.GpuTimes[source];
                    frame[i] = update[i] + draw[i] + gpu[i];
                }

                double updateP95 = percentile(update);
                double drawP95 = percentile(draw);
                double gpuP95 = percentile(gpu);
                double frameP95 = percentile(frame);

                Console.WriteLine(FormattableString.Invariant(
                    $"Wave {glyphRenderingMode}: first visible={firstVisibleMs:F1} ms; first-to-all-waves={allWavesMs:F1} ms; post update p95/max {updateP95:F2}/{max(update):F2}; draw {drawP95:F2}/{max(draw):F2}; GPU {gpuP95:F2}/{max(gpu):F2}; frame {frameP95:F2}/{max(frame):F2}; fallbacks={Fonts.GlyphTextureArrayFallbackCount}."));

                for (int wave = 1; wave < waveReadyFrame.Length; wave++)
                {
                    int from = waveAddedFrame[wave];
                    int to = waveReadyFrame[wave];
                    double waveMax = 0;

                    if (from >= 0 && to >= from)
                    {
                        for (int index = from; index <= to && index < recording.Frames; index++)
                        {
                            waveMax = Math.Max(waveMax,
                                recording.UpdateTimes[index] + recording.DrawTimes[index] + recording.GpuTimes[index]);
                        }
                    }

                    Console.WriteLine(FormattableString.Invariant(
                        $"  wave {wave}: added frame {from}, ready frame {to}, span {(from < 0 || to < 0 ? -1 : to - from)} frames, frame max {waveMax:F1} ms."));
                }

                WaveReport.Add(new WaveReport.Sample(
                    glyphRenderingMode,
                    host.DeviceDescription,
                    firstVisibleMs,
                    allWavesMs,
                    updateP95,
                    max(update),
                    drawP95,
                    max(draw),
                    gpuP95,
                    max(gpu),
                    frameP95,
                    max(frame),
                    Fonts.GlyphTextureArrayFallbackCount));
                host.Exit();

                static double max(double[] values) => values.Length == 0 ? 0 : values.Max();

                static double percentile(double[] values)
                {
                    if (values.Length == 0)
                        return 0;

                    double[] sorted = values.ToArray();
                    Array.Sort(sorted);
                    return sorted[(int)Math.Ceiling(0.95 * sorted.Length) - 1];
                }
            }
        }

        private sealed partial class ColdBurstGame : Game
        {
            private readonly BenchmarkHost host;
            private readonly string fontPath;
            private readonly int rowBurst;
            private readonly int glyphsPerRow;
            private readonly int recordedFrames;
            private readonly GlyphRenderingMode glyphRenderingMode;
            private readonly bool warmBeforeBurst;
            private readonly Container rows = new Container { RelativeSizeAxes = Axes.Both };
            private readonly List<SpriteText> texts = new List<SpriteText>();
            private readonly int[] rowReadyFrames;
            private readonly int[] rowReadyCandidateFrames;
            private readonly long[] rowReadyTimestamps;
            private SpriteText? warmText;
            private string[] titles = Array.Empty<string>();
            private int warmFrames;
            private bool burstAdded;
            private int nextRecordedFrame;
            private int readyFrame = -1;
            private long burstStartedAt;
            private double readyElapsedMilliseconds;
            private GlyphUploadDiagnostics.Snapshot diagnosticsAtBurst;

            [Resolved]
            private FrameworkConfigManager config { get; set; } = null!;

            public ColdBurstGame(BenchmarkHost host,
                                 string fontPath,
                                 int rowBurst,
                                 int glyphsPerRow,
                                 int recordedFrames,
                                 GlyphRenderingMode glyphRenderingMode,
                                 bool warmBeforeBurst)
            {
                this.host = host;
                this.fontPath = fontPath;
                this.rowBurst = rowBurst;
                this.glyphsPerRow = glyphsPerRow;
                this.recordedFrames = recordedFrames;
                this.glyphRenderingMode = glyphRenderingMode;
                this.warmBeforeBurst = warmBeforeBurst;
                rowReadyFrames = new int[rowBurst];
                Array.Fill(rowReadyFrames, -1);
                rowReadyCandidateFrames = new int[rowBurst];
                Array.Fill(rowReadyCandidateFrames, -1);
                rowReadyTimestamps = new long[rowBurst];
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                config.GetBindable<GlyphRenderingMode>(FrameworkSetting.GlyphRenderingMode).Value = glyphRenderingMode;

                var outlineFont = new OutlineFont(new ResourceStore<byte[]>(new FileResourceStore(fontPath)), Path.GetFileNameWithoutExtension(fontPath))
                {
                    Resolution = 100
                };
                var glyphStore = new OutlineGlyphStore(outlineFont, nameOverride: "Cold");
                glyphStore.LoadFontAsync().WaitSafely();
                Fonts.AddTextureSource(glyphStore);

                var codepoints = new List<int>(rowBurst * glyphsPerRow);

                for (int codepoint = 0x4e00; codepoint <= 0x9fff && codepoints.Count < rowBurst * glyphsPerRow; codepoint++)
                {
                    if (glyphStore.HasGlyph(codepoint))
                        codepoints.Add(codepoint);
                }

                if (codepoints.Count < rowBurst * glyphsPerRow)
                    throw new InvalidOperationException($"Font exposes {codepoints.Count} BMP Han glyphs, fewer than the {rowBurst * glyphsPerRow} required.");

                titles = new string[rowBurst];

                for (int row = 0; row < rowBurst; row++)
                {
                    titles[row] = string.Create(glyphsPerRow, (codepoints, row, glyphsPerRow), static (span, state) =>
                    {
                        for (int i = 0; i < span.Length; i++)
                            span[i] = (char)state.codepoints[(state.row * state.glyphsPerRow) + i];
                    });
                }

                Console.WriteLine(
                    $"{host.DeviceDescription}; glyphRenderingMode={glyphRenderingMode}; warmBeforeBurst={warmBeforeBurst}; cold burst rows={rowBurst}; unique Han={codepoints.Count}; no preload.");
                Add(rows);
            }

            protected override void Update()
            {
                base.Update();

                if (warmText == null)
                {
                    warmText = new SpriteText { Text = "\u9fa0", Font = new FontUsage("Cold", 21), Alpha = warmBeforeBurst ? 1 : 0 };
                    rows.Add(warmText);
                    return;
                }

                if (warmBeforeBurst && warmFrames++ < 2)
                {
                    if (warmFrames == 2)
                        warmText.Alpha = 0;

                    return;
                }

                if (!burstAdded)
                {
                    host.StartRecording(recordedFrames);
                    burstStartedAt = Stopwatch.GetTimestamp();
                    diagnosticsAtBurst = GlyphUploadDiagnostics.Snapshot.Capture();
                    host.FrameDrawn = recordRowVisibilityAfterDraw;

                    for (int i = 0; i < titles.Length; i++)
                    {
                        var text = new SpriteText { Text = titles[i], Font = new FontUsage("Cold", 21), X = 24, Y = i * row_height };
                        texts.Add(text);
                        rows.Add(text);
                    }

                    burstAdded = true;
                }

                int frameIndex = nextRecordedFrame++;
                int ready = 0;

                for (int i = 0; i < texts.Count; i++)
                {
                    if (texts[i].IsGlyphDrawReady)
                    {
                        if (rowReadyCandidateFrames[i] < 0)
                            rowReadyCandidateFrames[i] = frameIndex;

                        ready++;
                    }
                }

                if (host.TakeRecording() is OffscreenFrameRecording recording)
                {
                    int activeFrameCount = readyFrame < 0
                        ? recording.Frames
                        : Math.Clamp(readyFrame + 1, 1, recording.Frames);
                    double[] updateTimes = recording.UpdateTimes.Take(activeFrameCount).ToArray();
                    double[] drawTimes = recording.DrawTimes.Take(activeFrameCount).ToArray();
                    double[] gpuTimes = recording.GpuTimes.Take(activeFrameCount).ToArray();
                    double[] frameTimes = new double[activeFrameCount];

                    for (int i = 0; i < frameTimes.Length; i++)
                        frameTimes[i] = updateTimes[i] + drawTimes[i] + gpuTimes[i];

                    double[] sortedUpdate = updateTimes.ToArray();
                    double[] sortedDraw = drawTimes.ToArray();
                    double[] sortedGpu = gpuTimes.ToArray();
                    double[] sortedFrame = frameTimes.ToArray();
                    Array.Sort(sortedUpdate);
                    Array.Sort(sortedDraw);
                    Array.Sort(sortedGpu);
                    Array.Sort(sortedFrame);

                    int peakUpdateFrame = 0;

                    for (int i = 1; i < updateTimes.Length; i++)
                    {
                        if (updateTimes[i] > updateTimes[peakUpdateFrame])
                            peakUpdateFrame = i;
                    }

                    string readyText = readyFrame < 0
                        ? $"visible rows={ready}/{titles.Length} within {recording.Frames} frames"
                        : $"all rows visible after GPU completion at recorded frame {readyFrame} ({readyElapsedMilliseconds:F1} ms wall time)";

                    double[] sortedRowReadyTimes = rowReadyTimestamps.Where(timestamp => timestamp != 0)
                                                                     .Select(timestamp => Stopwatch.GetElapsedTime(burstStartedAt, timestamp).TotalMilliseconds)
                                                                     .Order()
                                                                     .ToArray();
                    string rowReadyText = sortedRowReadyTimes.Length == rowBurst
                        ? FormattableString.Invariant(
                            $"first row visible={sortedRowReadyTimes[0]:F1} ms, per-row visible p95={percentile(sortedRowReadyTimes, 0.95):F1} ms, all rows visible={readyElapsedMilliseconds:F1} ms ({readyFrame + 1} frames)")
                        : $"visible rows={sortedRowReadyTimes.Length}/{rowBurst}";

                    Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "Active load ({0} frames) update p95/max {1:F3}/{2:F3} ms (peak frame {3}); draw p95/max {4:F3}/{5:F3} ms; GPU p95/max {6:F3}/{7:F3} ms; frame p95/max {8:F3}/{9:F3} ms; {10}; {11}.",
                        activeFrameCount,
                        percentile(sortedUpdate, 0.95),
                        updateTimes.Max(),
                        peakUpdateFrame,
                        percentile(sortedDraw, 0.95),
                        drawTimes.Max(),
                        percentile(sortedGpu, 0.95),
                        gpuTimes.Max(),
                        percentile(sortedFrame, 0.95),
                        frameTimes.Max(),
                        readyText,
                        rowReadyText));
                    GlyphUploadDiagnostics.Snapshot diagnostics = GlyphUploadDiagnostics.Snapshot.Capture().Minus(diagnosticsAtBurst);
                    Console.WriteLine(
                        $"R8 pages={Fonts.GlyphTextureArrayPageCount}; glyphs={Fonts.GlyphTextureArrayGlyphCount}; fallbacks={Fonts.GlyphTextureArrayFallbackCount}; peak tracked texture payload={host.PeakTrackedTextureBytes:N0} B.");
                    Console.WriteLine(FormattableString.Invariant(
                        $"Glyph budget deferrals={diagnostics.DeferredGlyphLoads}; raster={Stopwatch.GetElapsedTime(0, diagnostics.RasterTicks).TotalMilliseconds:F1} ms; frame-start upload={Stopwatch.GetElapsedTime(0, diagnostics.UploadTicks).TotalMilliseconds:F1} ms; mip={Stopwatch.GetElapsedTime(0, diagnostics.MipmapTicks).TotalMilliseconds:F1} ms; gpu wait before upload={Stopwatch.GetElapsedTime(0, diagnostics.GpuWaitTicks).TotalMilliseconds:F1} ms; staging slots recycled after submit={diagnostics.StagingSlotRecycled}; staging reuse blocked={diagnostics.StagingReuseBlocked}; page staging fallbacks={diagnostics.PageStagingFallbacks}."));
                    ColdBurstReport.Add(new ColdBurstReport.Sample(
                        glyphRenderingMode,
                        host.DeviceDescription,
                        percentile(sortedUpdate, 0.95),
                        updateTimes.Max(),
                        percentile(sortedDraw, 0.95),
                        drawTimes.Max(),
                        percentile(sortedGpu, 0.95),
                        gpuTimes.Max(),
                        percentile(sortedFrame, 0.95),
                        frameTimes.Max(),
                        readyFrame < 0 ? -1 : readyElapsedMilliseconds,
                        sortedRowReadyTimes.Length == 0 ? -1 : sortedRowReadyTimes[0],
                        sortedRowReadyTimes.Length == rowBurst ? percentile(sortedRowReadyTimes, 0.95) : -1,
                        Fonts.GlyphTextureArrayPageCount,
                        Fonts.GlyphTextureArrayGlyphCount,
                        Fonts.GlyphTextureArrayFallbackCount,
                        diagnostics,
                        frameTimes.ToArray(),
                        updateTimes.ToArray(),
                        drawTimes.ToArray(),
                        gpuTimes.ToArray()));
                    Console.WriteLine(FormattableString.Invariant(
                        $"First updates: {string.Join(", ", updateTimes.Take(12).Select(time => time.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)))}"));
                    Console.WriteLine(FormattableString.Invariant(
                        $"Updates >= 2 ms: {string.Join(", ", updateTimes.Select((time, index) => (time, index)).Where(sample => sample.time >= 2).Select(sample => $"{sample.index}:{sample.time:F2}"))}"));
                    host.Exit();
                }

                static double percentile(double[] sorted, double fraction) => sorted[(int)Math.Ceiling(fraction * sorted.Length) - 1];
            }

            private void recordRowVisibilityAfterDraw()
            {
                int drawnFrame = nextRecordedFrame - 1;
                long drawnAt = Stopwatch.GetTimestamp();

                for (int i = 0; i < rowReadyFrames.Length; i++)
                {
                    if (rowReadyFrames[i] >= 0 || rowReadyCandidateFrames[i] < 0 || rowReadyCandidateFrames[i] > drawnFrame)
                        continue;

                    rowReadyFrames[i] = drawnFrame;
                    rowReadyTimestamps[i] = drawnAt;
                }

                if (readyFrame >= 0 || Array.IndexOf(rowReadyFrames, -1) >= 0)
                    return;

                readyFrame = drawnFrame;
                readyElapsedMilliseconds = Stopwatch.GetElapsedTime(burstStartedAt, drawnAt).TotalMilliseconds;
                    $"Texture-bind flushes/frame {flushSamples.Take(recording.Frames).Average():F2}; renderer-wide upload regions/frame p50/p95/p99 {percentileInt(uploadRegions, 0.50)}/{percentileInt(uploadRegions, 0.95)}/{percentileInt(uploadRegions, 0.99)}; upload pixels/frame p50/p95/p99 {percentileInt(uploadPixels, 0.50):N0}/{percentileInt(uploadPixels, 0.95):N0}/{percentileInt(uploadPixels, 0.99):N0}; total uploads {uploadRegions.Sum():N0} regions / {uploadPixels.Sum():N0} pixels; peak tracked payload RGBA={peakRgbaTextureBytes:N0} B, glyph array={peakGlyphArrayTextureBytes:N0} B, total={peakRgbaTextureBytes + peakGlyphArrayTextureBytes:N0} B (includes fallback textures)."));

                Console.WriteLine(FormattableString.Invariant(
                    $"{scenario} sample-boundary managed heap delta={managedHeapAtSampleEnd - managedHeapAtSampleStart:N0} B; process working-set delta={workingSetAtSampleEnd - workingSetAtSampleStart:N0} B (not post-GC retention or VRAM)."));
                saveRawScenario(scenario, recording, managedHeapAtSampleEnd, workingSetAtSampleEnd);

                double percentile(double fraction) => frameTimes[(int)Math.Ceiling(fraction * frameTimes.Length) - 1];

                static string formatPercentiles(double[] values)
                {
                    double[] sortedValues = (double[])values.Clone();
                    Array.Sort(sortedValues);

                    int percentileIndex(double fraction) => (int)Math.Ceiling(fraction * sortedValues.Length) - 1;

                    return $"{sortedValues[percentileIndex(0.50)]:F3}/{sortedValues[percentileIndex(0.95)]:F3}/{sortedValues[percentileIndex(0.99)]:F3}";
                }

                static long percentileLong(long[] values, double fraction) => values[(int)Math.Ceiling(fraction * values.Length) - 1];

                static int percentileInt(int[] values, double fraction) => values[(int)Math.Ceiling(fraction * values.Length) - 1];
            }

            private void saveRawScenario(string scenario, OffscreenFrameRecording recording, long managedHeapAtSampleEnd, long workingSetAtSampleEnd)
            {
                string? resultPath = Environment.GetEnvironmentVariable("EZ2LAZER_BENCHMARK_RAW_RESULTS_PATH");

                if (string.IsNullOrWhiteSpace(resultPath))
                    return;

                string suffix = new string(scenario.ToLowerInvariant().Select(character => char.IsLetterOrDigit(character) ? character : '-').ToArray());
                var result = new SpriteTextHotScenarioSample(
                    scenario,
                    RequestedGlyphRenderingMode.ToString(),
                    effectiveUsesGlyphTextureArray,
                    DeviceDescription,
                    recording.Frames,
                    recording.UpdateTimes,
                    recording.DrawTimes,
                    recording.GpuTimes,
                    recording.AllocatedBytes,
                    recording.CounterNames,
                    recording.Counters,
                    flushSamples.Take(recording.Frames).ToArray(),
                    uploadRegionSamples.Take(recording.Frames).ToArray(),
                    uploadPixelSamples.Take(recording.Frames).ToArray(),
                    recording.Collections,
                    fontFaceReadyMilliseconds,
                    fontFaceReadySampleFrame,
                    managedHeapAtSampleStart,
                    managedHeapAtSampleEnd,
                    workingSetAtSampleStart,
                    workingSetAtSampleEnd,
                    peakRgbaTextureBytes,
                    peakGlyphArrayTextureBytes);
                File.WriteAllText($"{resultPath}.{suffix}.json", JsonSerializer.Serialize(result));
            }
        }

        private sealed partial class TitleListGame : Game
        {
            private readonly BenchmarkHost host;
            private readonly ResourceStore<byte[]> resources;
            private readonly string[] titles;
            private readonly int preloadCount;
            private readonly bool useRoboto;
            private readonly bool useOutline;
            private readonly TemporaryNativeStorage? cacheStorage;
            private readonly string robotoPreloadMode;
            private readonly bool reflow;
            private readonly string pairWorkload;
            private readonly bool multiPage;
            private readonly int kerningCacheEntryLimit;
            private readonly string outlineFontSource;
            private readonly string? outlineFontPath;
            private readonly byte[]? cachedFontBytes;
            private readonly int copiedFontByteCount;
            private readonly Container rows = new Container { RelativeSizeAxes = Axes.Both };
            private bool useArray;
            private int glyphArrayCountAtSetup;
            private int glyphArrayFallbacksAtSetup;
            private bool firstUseRecorded;
            private bool scrollRecordingStarted;
            private bool fontFaceReadyReported;
            private long fontLoadStartedAt;
            private readonly List<OutlineGlyphStore> measuredOutlineGlyphStores = new List<OutlineGlyphStore>();
            private SpriteText? reflowDrawable;
            private string primaryReflowText = string.Empty;
            private string alternateReflowText = string.Empty;
            private int frame;

            public TitleListGame(BenchmarkHost host,
                                 ResourceStore<byte[]> resources,
                                 string[] titles,
                                 int preloadCount,
                                 bool useRoboto = false,
                                 bool useOutline = false,
                                 TemporaryNativeStorage? cacheStorage = null,
                                 string robotoPreloadMode = "all",
                                 bool reflow = false,
                                 string pairWorkload = "none",
                                 bool multiPage = false,
                                 int kerningCacheEntryLimit = OutlineGlyphStore.DEFAULT_KERNING_CACHE_ENTRY_LIMIT,
                                 string outlineFontSource = "embedded",
                                 string? outlineFontPath = null,
                                 byte[]? cachedFontBytes = null,
                                 int copiedFontByteCount = 0)
            {
                this.host = host;
                this.resources = resources;
                this.titles = titles;
                this.preloadCount = preloadCount;
                this.useRoboto = useRoboto;
                this.useOutline = useOutline;
                this.cacheStorage = cacheStorage;
                this.robotoPreloadMode = robotoPreloadMode;
                this.reflow = reflow;
                this.pairWorkload = pairWorkload;
                this.multiPage = multiPage;
                this.kerningCacheEntryLimit = kerningCacheEntryLimit;
                this.outlineFontSource = outlineFontSource;
                this.outlineFontPath = outlineFontPath;
                this.cachedFontBytes = cachedFontBytes;
                this.copiedFontByteCount = copiedFontByteCount;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                long start = Stopwatch.GetTimestamp();
                long allocatedAtStart = GC.GetTotalAllocatedBytes();
                long glyphModeSelectionStart = Stopwatch.GetTimestamp();
                useArray = Fonts.UsesGlyphTextureArray;
                host.RecordEffectiveGlyphTextureArrayMode(useArray);
                double glyphModeSelectionMilliseconds = Stopwatch.GetElapsedTime(glyphModeSelectionStart).TotalMilliseconds;

                if (host.RequestedGlyphRenderingMode == GlyphRenderingMode.R8Glyph && !useArray)
                    throw new InvalidOperationException("R8GlyphArray was requested but the active renderer did not enable the glyph texture array.");

                if (host.RequestedGlyphRenderingMode == GlyphRenderingMode.RGBAGlyph && useArray)
                    throw new InvalidOperationException("Legacy glyph rendering was requested but the glyph texture array remained active.");

                glyphArrayCountAtSetup = Fonts.GlyphTextureArrayGlyphCount;
                glyphArrayFallbacksAtSetup = Fonts.GlyphTextureArrayFallbackCount;
                string[] workloadTitles = titles;

                if (pairWorkload != "none")
                    workloadTitles = [createPairAlphabet()];
                else if (multiPage)
                    workloadTitles = Enumerable.Repeat(createMultipageGlyphString(), multipage_store_count).ToArray();

                FontUsage fontUsage = FrameworkFont.Regular.With(size: 21);
                int[] codepoints;
                int[] observedCodepoints;
                int preloadedGlyphCount = 0;

                if (useRoboto)
                {
                    if (useOutline)
                    {
                        var outlineFont = createOutlineFont();

                        if (multiPage)
                        {
                            fontLoadStartedAt = Stopwatch.GetTimestamp();

                            for (int i = 0; i < multipage_store_count; i++)
                            {
                                var store = new OutlineGlyphStore(outlineFont, new FontVariation { NamedInstance = "Roboto-Regular" }, multipageFontName(i), kerningCacheEntryLimit);
                                measuredOutlineGlyphStores.Add(store);
                                Fonts.AddTextureSource(store);
                            }
                        }
                        else
                        {
                            var outlineGlyphStore = new OutlineGlyphStore(outlineFont, new FontVariation { NamedInstance = "Roboto-Regular" }, "Roboto-Regular", kerningCacheEntryLimit);
                            measuredOutlineGlyphStores.Add(outlineGlyphStore);
                            fontLoadStartedAt = Stopwatch.GetTimestamp();
                            Fonts.AddTextureSource(outlineGlyphStore);
                        }
                    }
                    else
                    {
                        var bitmapGlyphStore = new RawCachingGlyphStore(resources, "Roboto-Regular") { CacheStorage = cacheStorage };
                        Fonts.AddTextureSource(bitmapGlyphStore);
                    }

                    fontUsage = multiPage ? new FontUsage(multipageFontName(0), 21) : new FontUsage("Roboto", 21, "Regular");
                    codepoints = workloadTitles.SelectMany(title => title.EnumerateRunes().ToArray()).Select(rune => rune.Value).Distinct().ToArray();

                    int[] preloadCodepoints = multiPage
                        ? Array.Empty<int>()
                        : robotoPreloadMode switch
                        {
                            "none" => Array.Empty<int>(),
                            "visible" => workloadTitles.Take(visible_row_count)
                                                       .SelectMany(title => title.EnumerateRunes().ToArray())
                                                       .Select(rune => rune.Value)
                                                       .Distinct()
                                                       .ToArray(),
                            _ => codepoints
                        };

                    foreach (int codepoint in preloadCodepoints)
                        Fonts.GetForSpriteText(fontUsage.FontName, codepoint, useArray);

                    observedCodepoints = preloadCodepoints;
                    Console.WriteLine(
                        $"Roboto source: {(useOutline ? $"variable TTF ({outlineFontSource})" : "pre-rasterized BMFont")}; glyphs: {codepoints.Length}; stores={(multiPage ? multipage_store_count : 1)}; preloaded={preloadCodepoints.Length} ({(multiPage ? "none" : robotoPreloadMode)}); array={useArray}; kerning cache limit={kerningCacheEntryLimit}; copied file bytes={copiedFontByteCount:N0}; cached file bytes={cachedFontBytes?.Length ?? 0:N0}.");
                }
                else
                {
                    var cjk = new RawCachingGlyphStore(resources, "Fonts/Noto/Noto-CJK-Basic");
                    var hangul = new RawCachingGlyphStore(resources, "Fonts/Noto/Noto-Hangul");
                    var basic = new RawCachingGlyphStore(resources, "Fonts/Noto/Noto-Basic");
                    Fonts.AddTextureSource(cjk);
                    Fonts.AddTextureSource(hangul);
                    Fonts.AddTextureSource(basic);
                    if (!cjk.HasGlyph('一') || !hangul.HasGlyph('가') || !basic.HasGlyph('é'))
                        throw new InvalidOperationException("The bundled Noto CJK, Hangul, or Basic glyph fixture is incomplete.");

                    char[] cjkCharacters = cjk.GetAvailableResources()
                                              .Where(name => name.Length == cjk.FontName.Length + 2)
                                              .Select(name => name[^1])
                                              .Where(character => character >= '\u4e00' && character <= '\u9fff')
                                              .Distinct()
                                              .Order()
                                              .ToArray();
                    char[] preloadedCharacters = cjkCharacters.Take(preloadCount).ToArray();
                    preloadedGlyphCount = preloadedCharacters.Length;

                    if (preloadedCharacters.Length != preloadCount)
                        throw new InvalidOperationException($"Noto CJK contains {preloadedCharacters.Length} BMP Han glyphs, fewer than the requested {preloadCount}.");

                    foreach (char character in preloadedCharacters)
                        Fonts.GetForSpriteText(string.Empty, character, useArray);

                    if (preloadedCharacters.Length >= 32)
                    {
                        // Use the same glyph sequence in both processes regardless of how the renderer packs it.
                        string spreadTitle = new string(Enumerable.Range(0, 32).Select(i => preloadedCharacters[i * (preloadedCharacters.Length - 1) / 31]).ToArray());
                        workloadTitles = titles.Append(spreadTitle).ToArray();
                    }

                    codepoints = workloadTitles.SelectMany(title => title.EnumerateRunes().ToArray()).Select(rune => rune.Value).Where(codepoint => codepoint > 127).Distinct().ToArray();

                    foreach (int codepoint in codepoints)
                    {
                        if (!cjk.HasGlyph(codepoint) && !hangul.HasGlyph(codepoint) && !basic.HasGlyph(codepoint))
                            throw new InvalidOperationException($"Noto fixtures do not cover U+{codepoint:X}.");
                    }

                    observedCodepoints = codepoints;
                }

                var textures = observedCodepoints.Select(codepoint => Fonts.GetForSpriteText(fontUsage.FontName, codepoint, useArray)!.Texture).ToArray();
                int textureCount = textures.Select(texture => texture.NativeTexture).Distinct().Count();
                int layerCount = textures.OfType<GlyphAtlasRegion>().Select(region => region.Layer).Distinct().Count();
                Console.WriteLine(
                    $"{host.DeviceDescription}; array={useArray}; preload={preloadedGlyphCount} glyphs; {workloadTitles.Length} workload strings / {codepoints.Length} unique scalars; reflow={reflow}; multipage={multiPage}.");

                if (!multiPage)
                    Console.WriteLine($"{textureCount} native textures and {layerCount} array layers for preloaded glyphs.");

                double preRowSetupMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long rowConstructionStart = Stopwatch.GetTimestamp();
                Add(rows);

                GlyphArrayShaderLoadProbe? glyphArrayShaderLoadProbe = null;

                if (multiPage && useArray)
                {
                    glyphArrayShaderLoadProbe = new GlyphArrayShaderLoadProbe();
                    rows.Add(glyphArrayShaderLoadProbe);
                }

                if (reflow)
                {
                    primaryReflowText = pairWorkload switch
                    {
                        "pair-low" => createPairWorkload(highCardinality: false),
                        "pair-high" => createPairWorkload(highCardinality: true),
                        _ => string.Concat(Enumerable.Repeat(string.Join(" ", workloadTitles), 10)),
                    };
                    alternateReflowText = reverseRunes(primaryReflowText);
                }

                double[] rowAttachSamples = new double[row_count];

                for (int i = 0; i < row_count; i++)
                {
                    var text = new SpriteText
                    {
                        Text = reflow && i == 0 ? primaryReflowText : workloadTitles[i % workloadTitles.Length],
                        Font = multiPage ? new FontUsage(multipageFontName(i % multipage_store_count), 21) : fontUsage,
                        X = 24,
                        Y = i * row_height
                    };

                    long rowAttachStartedAt = Stopwatch.GetTimestamp();
                    rows.Add(text);
                    rowAttachSamples[i] = Stopwatch.GetElapsedTime(rowAttachStartedAt).TotalMilliseconds;

                    if (reflow && i == 0)
                        reflowDrawable = text;
                }

                int slowestRowIndex = Array.IndexOf(rowAttachSamples, rowAttachSamples.Max());
                double[] orderedRowAttachSamples = rowAttachSamples.OrderBy(sample => sample).ToArray();
                double rowConstructionMilliseconds = Stopwatch.GetElapsedTime(rowConstructionStart).TotalMilliseconds;
                Console.WriteLine(FormattableString.Invariant(
                    $"Font-store setup: mode selection {glyphModeSelectionMilliseconds:F1} ms; before rows {preRowSetupMilliseconds:F1} ms; row attach/construction {rowConstructionMilliseconds:F1} ms; total {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {GC.GetTotalAllocatedBytes() - allocatedAtStart:N0} managed bytes."));

                if (multiPage)
                {
                    Console.WriteLine(FormattableString.Invariant(
                        $"Glyph-array shader load: {glyphArrayShaderLoadProbe?.LoadMilliseconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "not requested"} ms."));
                    Console.WriteLine(FormattableString.Invariant(
                        $"Per-row attach call ms (n={orderedRowAttachSamples.Length}) p50/p95/p99 {percentile(orderedRowAttachSamples, 0.50):F3}/{percentile(orderedRowAttachSamples, 0.95):F3}/{percentile(orderedRowAttachSamples, 0.99):F3}; maximum row {slowestRowIndex}={rowAttachSamples[slowestRowIndex]:F3}."));
                }
                host.StartSample(first_use_frames);
            }

            private OutlineFont createOutlineFont()
                => outlineFontSource switch
                {
                    "file" => new OutlineFont(new FileResourceStore(outlineFontPath!), "font") { Resolution = 100 },
                    "cached-file" => new OutlineFont(new ByteArrayResourceStore(cachedFontBytes!), "font") { Resolution = 100 },
                    _ => new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 },
                };

            protected override void Update()
            {
                base.Update();

                if (!fontFaceReadyReported
                    && measuredOutlineGlyphStores.Count > 0
                    && measuredOutlineGlyphStores.All(store => store.IsFontLoaded))
                {
                    host.RecordFontFaceReady(Stopwatch.GetElapsedTime(fontLoadStartedAt).TotalMilliseconds, frame + 1);
                    fontFaceReadyReported = true;
                }

                if (!firstUseRecorded && host.TakeRecording() is OffscreenFrameRecording firstUseRecording)
                {
                    host.Report("First-use", firstUseRecording);
                    firstUseRecorded = true;
                }

                if (frame >= warmup_frames && !scrollRecordingStarted)
                {
                    int arrayRows = rows.Children.OfType<SpriteText>().Count(text => text.UsesGlyphTextureArrayLayout);
                    int highestArrayLayer = -1;
                    int measuredGlyphCount = 0;
                    var usedNativeTextures = new HashSet<INativeTexture>();

                    if (multiPage)
                    {
                        foreach (OutlineGlyphStore store in measuredOutlineGlyphStores)
                        {
                            foreach (char character in createMultipageGlyphString())
                            {
                                var glyph = Fonts.GetForSpriteText(store.FontName, character, useArray) as TexturedCharacterGlyph;
                                if (glyph == null)
                                    continue;

                                measuredGlyphCount++;
                                usedNativeTextures.Add(glyph.Texture.NativeTexture);

                                if (glyph.Texture is GlyphAtlasRegion region)
                                    highestArrayLayer = Math.Max(highestArrayLayer, region.Layer);
                            }
                        }
                    }

                    Console.WriteLine(FormattableString.Invariant(
                        $"Array layouts: {arrayRows}/{row_count}; measured glyphs: {measuredGlyphCount}; distinct native textures: {usedNativeTextures.Count}; glyphs added to array pool: {Fonts.GlyphTextureArrayGlyphCount - glyphArrayCountAtSetup}; highest used array layer: {highestArrayLayer}; array-pool fallbacks added: {Fonts.GlyphTextureArrayFallbackCount - glyphArrayFallbacksAtSetup}."));
                    if (pairWorkload != "none")
                        Console.WriteLine($"Kerning pair cache entries before {pairWorkload} sample: {measuredOutlineGlyphStores.FirstOrDefault()?.KerningCacheEntries ?? -1}.");

                    host.StartSample(multiPage ? multipage_sample_frames : sample_frames);
                    scrollRecordingStarted = true;
                }

                if (reflow && frame >= first_use_frames)
                    reflowDrawable!.Text = (frame & 1) == 0 ? alternateReflowText : primaryReflowText;

                if (scrollRecordingStarted && !reflow)
                    rows.Y = -(frame % row_height);

                frame++;

                if (host.TakeRecording() is OffscreenFrameRecording recording)
                {
                    string scenario = pairWorkload != "none"
                        ? $"Warm layout rebuild {pairWorkload}"
                        : scrollRecordingStarted && reflow
                            ? "Warm layout rebuild"
                            : scrollRecordingStarted ? "Warm scroll" : "First-use";
                    host.Report(scenario, recording);
                    firstUseRecorded = true;

                    if (!scrollRecordingStarted)
                    {
                        frame = warmup_frames;
                        return;
                    }

                    host.Exit();
                }
            }

            private static string reverseRunes(string text)
            {
                Rune[] runes = text.EnumerateRunes().ToArray();
                var reversed = new StringBuilder(text.Length);

                for (int i = runes.Length - 1; i >= 0; i--)
                    reversed.Append(runes[i]);

                return reversed.ToString();
            }

            private static string createPairAlphabet()
            {
                var alphabet = new StringBuilder(pair_alphabet_length);

                for (int codepoint = pair_alphabet_first; codepoint < pair_alphabet_first + pair_alphabet_length; codepoint++)
                    alphabet.Append((char)codepoint);

                return alphabet.ToString();
            }

            private static string createMultipageGlyphString()
            {
                var glyphs = new StringBuilder(multipage_glyph_count);

                for (int codepoint = multipage_glyph_first; codepoint < multipage_glyph_first + multipage_glyph_count; codepoint++)
                    glyphs.Append((char)codepoint);

                return glyphs.ToString();
            }

            private static string createPairWorkload(bool highCardinality)
            {
                var workload = new StringBuilder(pair_alphabet_length * pair_alphabet_length * 2);

                if (highCardinality)
                {
                    for (int left = pair_alphabet_first; left < pair_alphabet_first + pair_alphabet_length; left++)
                    {
                        for (int right = pair_alphabet_first; right < pair_alphabet_first + pair_alphabet_length; right++)
                        {
                            workload.Append((char)left);
                            workload.Append((char)right);
                        }
                    }
                }
                else
                {
                    for (int repeat = 0; repeat < pair_alphabet_length * 2; repeat++)
                    {
                        for (int codepoint = pair_alphabet_first; codepoint < pair_alphabet_first + pair_alphabet_length; codepoint++)
                            workload.Append((char)codepoint);
                    }
                }

                return workload.ToString();
            }

            private static string multipageFontName(int index) => $"GlyphPool{index:D2}";

            private static double percentile(double[] values, double fraction)
                => values[(int)Math.Ceiling(fraction * values.Length) - 1];

            private sealed class ByteArrayResourceStore : IResourceStore<byte[]>
            {
                private readonly byte[] data;

                public ByteArrayResourceStore(byte[] data)
                {
                    this.data = data;
                }

                public byte[] Get(string name) => data;

                public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
                    => Task.FromResult(data);

                public Stream GetStream(string name) => new MemoryStream(data, writable: false);

                public IEnumerable<string> GetAvailableResources() => new[] { "font.ttf" };

                public void Dispose()
                {
                }
            }

            private sealed partial class GlyphArrayShaderLoadProbe : Drawable
            {
                public double LoadMilliseconds { get; private set; }

                [BackgroundDependencyLoader]
                private void load(ShaderManager shaders)
                {
                    long start = Stopwatch.GetTimestamp();
                    _ = shaders.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
                    LoadMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
            }
        }

        private sealed partial class RuntimeFontSwitchGame : Game
        {
            private const string selected_font_name = "BenchmarkSelectedRoboto";
            private const int switch_after_frames = warmup_frames;

            private readonly BenchmarkHost host;
            private readonly ResourceStore<byte[]> resources;
            private readonly string[] titles;
            private readonly string outlineFontSource;
            private readonly string outlineFontPath;
            private readonly Container rows = new Container { RelativeSizeAxes = Axes.Both };
            private readonly List<SpriteText> texts = new List<SpriteText>(row_count);

            private OutlineGlyphStore? selectedGlyphStore;
            private int frame;
            private int switchStartFrame;
            private long switchStartedAt;
            private bool switchStarted;
            private bool faceReadyReported;
            private bool firstUseReported;
            private bool warmScrollStarted;
            private LazyFileByteArrayResourceStore? selectedCachedFileStore;
            private Task<RgbaImage>? verificationCapture;

            public RuntimeFontSwitchGame(BenchmarkHost host, ResourceStore<byte[]> resources, string[] titles, string outlineFontSource, string outlineFontPath)
            {
                this.host = host;
                this.resources = resources;
                this.titles = titles;
                this.outlineFontSource = outlineFontSource;
                this.outlineFontPath = outlineFontPath;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Add(rows);

                for (int i = 0; i < row_count; i++)
                {
                    var text = new SpriteText
                    {
                        Text = titles[i % titles.Length],
                        Font = FrameworkFont.Regular.With(size: 21),
                        X = 24,
                        Y = i * row_height,
                    };

                    texts.Add(text);
                    rows.Add(text);
                }
            }

            protected override void Update()
            {
                base.Update();
                frame++;

                if (verificationCapture?.IsCompleted == true)
                {
                    using RgbaImage image = verificationCapture.GetAwaiter().GetResult();
                    byte[] pixelHash = SHA256.HashData(MemoryMarshal.AsBytes(image.PixelSpan));
                    Console.WriteLine($"Post-sample SpriteText frame pixel SHA-256={Convert.ToHexString(pixelHash)}.");
                    host.Exit();
                    return;
                }

                if (!switchStarted && frame >= switch_after_frames)
                {
                    startFontSwitch();
                    return;
                }

                if (!faceReadyReported && selectedGlyphStore?.IsFontLoaded == true)
                {
                    if (selectedCachedFileStore != null)
                    {
                        Console.WriteLine(FormattableString.Invariant(
                            $"Cached-file bytes loaded on font worker: {selectedCachedFileStore.DataLength:N0} B, {selectedCachedFileStore.MaterializationMilliseconds:F4} ms, {selectedCachedFileStore.MaterializationAllocatedBytes:N0} managed B; retained with the selected face."));
                    }

                    host.RecordFontFaceReady(
                        Stopwatch.GetElapsedTime(switchStartedAt).TotalMilliseconds,
                        frame - switchStartFrame + 1);
                    faceReadyReported = true;
                }

                if (switchStarted && !faceReadyReported && frame - switchStartFrame > first_use_frames * 20)
                    throw new TimeoutException($"The selected {outlineFontSource} font face did not become ready.");

                if (!firstUseReported && host.TakeRecording() is OffscreenFrameRecording firstUseRecording)
                {
                    host.Report("First-use", firstUseRecording);
                    firstUseReported = true;
                    host.StartSample(sample_frames);
                    warmScrollStarted = true;
                }
                else if (warmScrollStarted && host.TakeRecording() is OffscreenFrameRecording warmRecording)
                {
                    host.Report("Warm scroll", warmRecording);
                    verificationCapture = host.CaptureAsync();
                }

                if (warmScrollStarted)
                    rows.Y = -(frame % row_height);
            }

            private void startFontSwitch()
            {
                switchStarted = true;
                switchStartFrame = frame;
                switchStartedAt = Stopwatch.GetTimestamp();
                host.StartSample(first_use_frames);

                OutlineFont font;

                if (outlineFontSource == "cached-file")
                {
                    selectedCachedFileStore = new LazyFileByteArrayResourceStore(outlineFontPath);
                    font = new OutlineFont(selectedCachedFileStore, "font") { Resolution = 100 };
                }
                else if (outlineFontSource == "file")
                    font = new OutlineFont(new FileResourceStore(outlineFontPath), "font") { Resolution = 100 };
                else
                    font = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };

                selectedGlyphStore = new OutlineGlyphStore(font, new FontVariation { NamedInstance = "Roboto-Regular" }, selected_font_name);
                Fonts.AddTextureSource(selectedGlyphStore);

                FontUsage selectedFont = new FontUsage(selected_font_name, 21);

                foreach (SpriteText text in texts)
                    text.Font = selectedFont;
            }

            private sealed class LazyFileByteArrayResourceStore : IResourceStore<byte[]>
            {
                private readonly string path;
                private readonly object gate = new object();
                private byte[]? data;

                public double MaterializationMilliseconds { get; private set; }

                public long MaterializationAllocatedBytes { get; private set; }

                public int DataLength => Volatile.Read(ref data)?.Length ?? 0;

                public LazyFileByteArrayResourceStore(string path)
                {
                    this.path = path;
                }

                public byte[] Get(string name) => getData();

                public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
                    => Task.Run(getData, cancellationToken);

                public Stream GetStream(string name) => new MemoryStream(getData(), writable: false);

                public IEnumerable<string> GetAvailableResources() => ["font.ttf"];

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

                        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                        long startedAt = Stopwatch.GetTimestamp();
                        current = File.ReadAllBytes(path);
                        MaterializationMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                        MaterializationAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                        Volatile.Write(ref data, current);
                        return current;
                    }
                }
            }
        }
    }

    public partial class BenchmarkSpriteText : GameBenchmark
    {
        private TestGame game = null!;

        [Test]
        [Benchmark]
        public void TestStaticText()
        {
            game.Mode = 0;
            RunSingleFrame();
        }

        [Test]
        [Benchmark]
        public void TestMovingText()
        {
            game.Mode = 1;
            RunSingleFrame();
        }

        [Test]
        [Benchmark]
        public void TestChangingText()
        {
            game.Mode = 2;
            RunSingleFrame();
        }

        protected override Game CreateGame() => game = new TestGame();

        private partial class TestGame : Game
        {
            public int Mode;

            private readonly string text1 = Guid.NewGuid().ToString();
            private readonly string text2 = Guid.NewGuid().ToString();

            private long frame;

            [BackgroundDependencyLoader]
            private void load()
            {
                for (int i = 0; i < 1000; i++)
                {
                    Add(new SpriteText
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        Text = "i am some relatively long text",
                    });
                }
            }

            protected override void Update()
            {
                base.Update();

                switch (Mode)
                {
                    case 0:
                        break;

                    case 1:
                        var pos = new Vector2(RNG.NextSingle(100));

                        foreach (var text in Children.OfType<SpriteText>())
                            text.Position = pos;

                        break;

                    case 2:
                        foreach (var text in Children.OfType<SpriteText>())
                            text.Text = frame % 2 == 0 ? text1 : text2;
                        break;
                }

                frame++;
            }
        }
    }

    [MemoryDiagnoser]
    public class BenchmarkGlyphAtlasPageSwitching
    {
        private const int atlas_size = 128;
        private const int glyphs_per_frame = 32;
        private static readonly Vector2 viewport_size = new Vector2(640, 480);
        private static readonly ColourInfo colour = ColourInfo.SingleColour(Color4.White);

        private DummyRenderer renderer = null!;
        private TextureAtlas atlas = null!;
        private CountingBatch batch = null!;
        private DummyShader shader = null!;
        private GlobalStatistic<int> bindFlushes = null!;
        private Texture firstPage = null!;
        private Texture secondPage = null!;

        [GlobalSetup]
        public void SetUp()
        {
            renderer = new DummyRenderer();
            ((IRenderer)renderer).Initialise(new BenchmarkGraphicsSurface());
            atlas = new TextureAtlas(renderer, atlas_size, atlas_size);
            firstPage = atlas.Add(48, 48) ?? throw new InvalidOperationException("First glyph did not fit.");
            secondPage = atlas.Add(48, 48) ?? throw new InvalidOperationException("Second glyph did not fit.");
            if (firstPage.HasSameNativeTexture(secondPage))
                throw new InvalidOperationException("Expected the synthetic glyphs to occupy separate atlas pages.");

            batch = new CountingBatch(renderer);
            shader = new DummyShader();
            bindFlushes = GlobalStatistics.Get<int>(nameof(FlushBatchSource), nameof(FlushBatchSource.BindTexture));
        }

        [GlobalCleanup]
        public void TearDown()
        {
            report(nameof(DrawSinglePage), DrawSinglePage);
            report(nameof(DrawContiguousPages), DrawContiguousPages);
            report(nameof(DrawAlternatingPages), DrawAlternatingPages);
            Console.WriteLine($"Base texture storage estimate: {atlas.PageCount * atlas_size * atlas_size * 4 / 1024} KiB across {atlas.PageCount} RGBA pages.");
            atlas.DisposeResources();
            renderer.BeginFrame(viewport_size);
            renderer.FinishFrame();
            shader.Dispose();
            batch.Dispose();
        }

        [Benchmark(Baseline = true)]
        public void DrawSinglePage() => draw(int.MaxValue);

        [Benchmark]
        public void DrawContiguousPages() => draw(glyphs_per_frame / 2);

        [Benchmark]
        public void DrawAlternatingPages() => draw(1);

        private void draw(int glyphsPerPageRun)
        {
            renderer.BeginFrame(viewport_size);
            renderer.BindShader(shader);
            renderer.SetActiveBatch(batch);

            for (int i = 0; i < glyphs_per_frame; i++)
            {
                Texture texture = (i / glyphsPerPageRun & 1) == 0 ? firstPage : secondPage;
                renderer.DrawQuad(texture, new Quad(i, 0, 1, 1), colour, vertexAction: batch.AddAction);
            }

            renderer.FinishFrame();
        }

        private void report(string scenario, Action drawFrame)
        {
            Array.Clear(FrameStatistics.COUNTERS);
            drawFrame();
            Console.WriteLine($"{scenario}: {FrameStatistics.COUNTERS[(int)StatisticsCounterType.TextureBinds]} binds, "
                              + $"{FrameStatistics.COUNTERS[(int)StatisticsCounterType.DrawCalls]} draw submissions, {bindFlushes.Value} BindTexture flushes");
        }

        private sealed class CountingBatch : IVertexBatch<TexturedVertex2D>
        {
            private readonly DummyRenderer renderer;
            private int vertexCount;

            public CountingBatch(DummyRenderer renderer)
            {
                this.renderer = renderer;
                AddAction = Add;
            }

            public Action<TexturedVertex2D> AddAction { get; }
            public int Size => glyphs_per_frame * 4;

            public void Add(TexturedVertex2D vertex) => vertexCount++;

            public int Draw()
            {
                int count = vertexCount;
                vertexCount = 0;
                if (count > 0)
                    renderer.DrawBatchVertices(PrimitiveTopology.Triangles, 0, count);

                return count;
            }

            public void ResetCounters() => vertexCount = 0;

            public void Dispose()
            {
            }
        }

        private sealed class BenchmarkGraphicsSurface : IGraphicsSurface
        {
            public IntPtr WindowHandle => IntPtr.Zero;
            public GraphicsSurfaceType Type => GraphicsSurfaceType.Vulkan;

            public void Initialise()
            {
            }

            public Size GetDrawableSize() => new Size((int)viewport_size.X, (int)viewport_size.Y);
        }
    }
}
