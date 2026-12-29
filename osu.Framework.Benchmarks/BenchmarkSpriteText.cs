// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osu.Framework.Statistics;
using osu.Framework.Testing;
using osu.Framework.Text;
using osu.Framework.Utils;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Benchmarks
{
    internal static partial class BenchmarkSpriteTextRunner
    {
        private const int warmup_frames = 180;
        private const int first_use_frames = 60;
        private const int sample_frames = 360;
        private const int row_count = 28;
        private const int row_height = 28;
        private const int visible_row_count = 24;
        private const double p95_allowed_regression_fraction = 0.10;
        private const double p95_allowed_regression_milliseconds = 8;
        private static readonly string[] default_roboto_titles =
        {
            "Roboto Regular 0123456789", "The quick brown fox jumps over the lazy dog", "ABCDEFGHIJKLMNOPQRSTUVWXYZ",
            "abcdefghijklmnopqrstuvwxyz", "Symbols: !?.,:;+-=*/()[]{}"
        };

        private const string noto_sans_sc_variable = "Fonts/Noto/NotoSansSC-VF";

        public static void Run(string[] args)
        {
            (args, GlyphRenderingMode glyphRenderingMode) = consumeTrailingGlyphRenderingMode(args);

            if (args.Length is < 1 or > 3)
                throw new ArgumentException("Usage: --sprite-text-cjk <osu.Game.Resources.dll> [preloaded glyph count] [UTF-8 titles file] [automatic|r8|rgba]");

            using var resources = new ResourceStore<byte[]>(new DllResourceStore(Assembly.LoadFrom(Path.GetFullPath(args[0]))));
            int preloadCount = args.Length >= 2 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
            ArgumentOutOfRangeException.ThrowIfNegative(preloadCount);
            string[] titles = args.Length == 3
                ? File.ReadAllLines(args[2]).Where(title => !string.IsNullOrWhiteSpace(title)).ToArray()
                : new[]
                {
                    // Bundled ez2lazer resources ship NotoSansSC-VF only (no Hangul); keep workload to Han + kana.
                    "星空のメロディー  夜空の彼方", "风起云涌  万物生长", "終末の旅  静かな街", "青空と夏の記憶",
                    "繁星落在孤岛  纯白之境", "紅蓮の光  水鏡の世界", "海阔天空  追逐梦想", "花鳥風月  春の足音",
                    "風の向こうへ  銀河鉄道", "万里山河  长河落日", "雪落无声  梅香满径", "星河滚烫  人间理想",
                };

            if (titles.Length == 0)
                throw new ArgumentException("The titles file must contain at least one title.");

            using var storage = new TemporaryNativeStorage($"cjk-sprite-text-{Guid.NewGuid():N}");
            using var host = new BenchmarkHost(storage.GetFullPath(string.Empty));
            host.Run(new TitleListGame(host, resources, titles, preloadCount, glyphRenderingMode: glyphRenderingMode));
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
            internal readonly record struct Sample
            {
                public Sample(GlyphRenderingMode Mode,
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
                              double[] GpuTimes)
                {
                    this.Mode = Mode;
                    this.Device = Device;
                    this.UpdateP95 = UpdateP95;
                    this.UpdateMax = UpdateMax;
                    this.DrawP95 = DrawP95;
                    this.DrawMax = DrawMax;
                    this.GpuP95 = GpuP95;
                    this.GpuMax = GpuMax;
                    this.FrameP95 = FrameP95;
                    this.FrameMax = FrameMax;
                    this.AllRowsVisibleMs = AllRowsVisibleMs;
                    this.FirstRowVisibleMs = FirstRowVisibleMs;
                    this.RowVisibleP95 = RowVisibleP95;
                    this.Pages = Pages;
                    this.Glyphs = Glyphs;
                    this.Fallbacks = Fallbacks;
                    this.Diagnostics = Diagnostics;
                    this.FrameTimes = FrameTimes;
                    this.UpdateTimes = UpdateTimes;
                    this.DrawTimes = DrawTimes;
                    this.GpuTimes = GpuTimes;
                }

                public GlyphRenderingMode Mode { get; init; }
                public string Device { get; init; }
                public double UpdateP95 { get; init; }
                public double UpdateMax { get; init; }
                public double DrawP95 { get; init; }
                public double DrawMax { get; init; }
                public double GpuP95 { get; init; }
                public double GpuMax { get; init; }
                public double FrameP95 { get; init; }
                public double FrameMax { get; init; }
                public double AllRowsVisibleMs { get; init; }
                public double FirstRowVisibleMs { get; init; }
                public double RowVisibleP95 { get; init; }
                public int Pages { get; init; }
                public int Glyphs { get; init; }
                public int Fallbacks { get; init; }
                public GlyphUploadDiagnostics.Snapshot Diagnostics { get; init; }
                public double[] FrameTimes { get; init; }
                public double[] UpdateTimes { get; init; }
                public double[] DrawTimes { get; init; }
                public double[] GpuTimes { get; init; }

                public void Deconstruct(out GlyphRenderingMode mode,
                                        out string device,
                                        out double updateP95,
                                        out double updateMax,
                                        out double drawP95,
                                        out double drawMax,
                                        out double gpuP95,
                                        out double gpuMax,
                                        out double frameP95,
                                        out double frameMax,
                                        out double allRowsVisibleMs,
                                        out double firstRowVisibleMs,
                                        out double rowVisibleP95,
                                        out int pages,
                                        out int glyphs,
                                        out int fallbacks,
                                        out GlyphUploadDiagnostics.Snapshot diagnostics,
                                        out double[] frameTimes,
                                        out double[] updateTimes,
                                        out double[] drawTimes,
                                        out double[] gpuTimes)
                {
                    mode = Mode;
                    device = Device;
                    updateP95 = UpdateP95;
                    updateMax = UpdateMax;
                    drawP95 = DrawP95;
                    drawMax = DrawMax;
                    gpuP95 = GpuP95;
                    gpuMax = GpuMax;
                    frameP95 = FrameP95;
                    frameMax = FrameMax;
                    allRowsVisibleMs = AllRowsVisibleMs;
                    firstRowVisibleMs = FirstRowVisibleMs;
                    rowVisibleP95 = RowVisibleP95;
                    pages = Pages;
                    glyphs = Glyphs;
                    fallbacks = Fallbacks;
                    diagnostics = Diagnostics;
                    frameTimes = FrameTimes;
                    updateTimes = UpdateTimes;
                    drawTimes = DrawTimes;
                    gpuTimes = GpuTimes;
                }
            }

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
            (args, GlyphRenderingMode glyphRenderingMode) = consumeTrailingGlyphRenderingMode(args);

            if (args.Length > 0 && args[0] is "outline" or "bmfont")
            {
                if (args[0] == "bmfont")
                    throw new ArgumentException("BMFont fixtures were removed; use variable TTF (omit the legacy source argument).");

                args = args[1..];
            }

            if (args.Length > 2)
                throw new ArgumentException("Usage: --sprite-text-roboto [UTF-8 titles file] [none|visible|all] [automatic|r8|rgba]");

            string preloadMode = "all";
            string? titlesFile = null;

            foreach (string arg in args)
            {
                if (arg is "none" or "visible" or "all")
                    preloadMode = arg;
                else if (titlesFile == null)
                    titlesFile = arg;
                else
                    throw new ArgumentException("Only one titles file and one preload mode may be provided.");
            }

            using var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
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

            using var storage = new TemporaryNativeStorage($"roboto-sprite-text-{Guid.NewGuid():N}");
            using var host = new BenchmarkHost(storage.GetFullPath(string.Empty));
            host.Run(new TitleListGame(host, resources, titles, 0, useRoboto: true, storage, preloadMode, glyphRenderingMode));
        }

        private static bool resourcesContainFont(ResourceStore<byte[]> resources, string assetName)
        {
            foreach (string extension in new[] { ".ttf", ".otf", ".ttc" })
            {
                if (resources.Get(assetName + extension) != null)
                    return true;
            }

            return false;
        }

        private static List<int> collectBmpHanCodepoints(OutlineGlyphStore store, int desiredCount)
        {
            var result = new List<int>(desiredCount);

            for (int codepoint = 0x4e00; codepoint <= 0x9fff && result.Count < desiredCount; codepoint++)
            {
                if (store.HasGlyph(codepoint))
                    result.Add(codepoint);
            }

            return result;
        }

        private static (string[] args, GlyphRenderingMode mode) consumeTrailingGlyphRenderingMode(string[] args)
        {
            if (args.Length == 0 || !tryParseGlyphRenderingMode(args[^1], out GlyphRenderingMode mode))
                return (args, GlyphRenderingMode.Automatic);

            return (args[..^1], mode);
        }

        private static bool tryParseGlyphRenderingMode(string value, out GlyphRenderingMode mode)
        {
            switch (value.ToLowerInvariant())
            {
                case "automatic":
                case "auto":
                    mode = GlyphRenderingMode.Automatic;
                    return true;

                case "r8":
                case "r8glyph":
                case "array":
                    mode = GlyphRenderingMode.R8Glyph;
                    return true;

                case "rgba":
                case "rgbaglyph":
                case "legacy":
                    mode = GlyphRenderingMode.RGBAGlyph;
                    return true;

                default:
                    mode = default;
                    return false;
            }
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
            private readonly int[] flushSamples = new int[sample_frames];
            private int measuredFrames;
            private int framesToMeasure;
            public Action? FrameDrawn;

            public BenchmarkHost(string path)
                : base("cjk-sprite-text", 960, 720, path)
            {
            }

            public long PeakTrackedTextureBytes { get; private set; }

            public void StartSample(int frames)
            {
                measuredFrames = 0;
                framesToMeasure = frames;
                StartRecording(frames);
            }

            protected override void DrawFrame()
            {
                Array.Clear(FrameStatistics.COUNTERS);
                base.DrawFrame();
                FrameDrawn?.Invoke();
                PeakTrackedTextureBytes = Math.Max(PeakTrackedTextureBytes, rgbaBytes.Value + arrayBytes.Value);

                if (measuredFrames < framesToMeasure)
                    flushSamples[measuredFrames++] = bindFlushes.Value;
            }

            public void Report(string scenario, OffscreenFrameRecording recording, int r8Glyphs = 0, int r8Fallbacks = 0)
            {
                double[] updateTimes = recording.UpdateTimes.ToArray();
                double[] drawTimes = recording.DrawTimes.ToArray();
                double[] gpuTimes = recording.GpuTimes.ToArray();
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

                foreach (string counter in new[] { "DrawCalls", "TextureBinds", "ShaderBinds" })
                {
                    int index = Array.IndexOf(recording.CounterNames, counter);
                    Console.WriteLine(FormattableString.Invariant($"{counter}/frame {recording.Counters[index].Average():F2}."));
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
                Console.WriteLine($"Glyph fallbacks RGBA [{string.Join(", ", rgba.Select(sample => sample.Fallbacks))}] R8 [{string.Join(", ", r8.Select(sample => sample.Fallbacks))}].");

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
            }
        }

        private sealed partial class TitleListGame : Game
        {
            private readonly BenchmarkHost host;
            private readonly ResourceStore<byte[]> resources;
            private readonly string[] titles;
            private readonly int preloadCount;
            private readonly bool useRoboto;
            private readonly string robotoPreloadMode;
            private readonly GlyphRenderingMode glyphRenderingMode;
            private readonly Container rows = new Container { RelativeSizeAxes = Axes.Both };
            private bool firstUseRecorded;
            private bool scrollRecordingStarted;
            private int frame;

            public TitleListGame(BenchmarkHost host,
                                 ResourceStore<byte[]> resources,
                                 string[] titles,
                                 int preloadCount,
                                 bool useRoboto = false,
                                 TemporaryNativeStorage? cacheStorage = null,
                                 string robotoPreloadMode = "all",
                                 GlyphRenderingMode glyphRenderingMode = GlyphRenderingMode.Automatic)
            {
                this.host = host;
                this.resources = resources;
                this.titles = titles;
                this.preloadCount = preloadCount;
                this.useRoboto = useRoboto;
                this.robotoPreloadMode = robotoPreloadMode;
                this.glyphRenderingMode = glyphRenderingMode;
            }

            [Resolved]
            private FrameworkConfigManager config { get; set; } = null!;

            [BackgroundDependencyLoader]
            private void load()
            {
                config.GetBindable<GlyphRenderingMode>(FrameworkSetting.GlyphRenderingMode).Value = glyphRenderingMode;

                long start = Stopwatch.GetTimestamp();
                long allocatedAtStart = GC.GetTotalAllocatedBytes();
                bool useArray = Fonts.UsesGlyphTextureArray;
                string[] workloadTitles = titles;
                FontUsage fontUsage = new FontUsage(string.Empty, 21);
                int[] codepoints;
                int[] observedCodepoints;
                int preloadedGlyphCount = 0;
                string glyphLookupFontName = string.Empty;

                if (useRoboto)
                {
                    var outlineFont = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
                    var outlineGlyphStore = new OutlineGlyphStore(outlineFont, new FontVariation { NamedInstance = "Roboto-Regular" }, "Roboto-Regular");
                    Fonts.AddTextureSource(outlineGlyphStore);
                    fontUsage = new FontUsage("Roboto", 21, "Regular");
                    glyphLookupFontName = fontUsage.FontName;
                    codepoints = workloadTitles.SelectMany(title => title.EnumerateRunes().ToArray()).Select(rune => rune.Value).Distinct().ToArray();

                    int[] preloadCodepoints = robotoPreloadMode switch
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
                        Fonts.GetForSpriteText(glyphLookupFontName, codepoint, useArray);

                    observedCodepoints = preloadCodepoints;
                    Console.WriteLine(
                        $"Roboto source: variable TTF; glyphs: {codepoints.Length}; preloaded={preloadCodepoints.Length} ({robotoPreloadMode}); array={useArray}.");
                }
                else
                {
                    if (!resourcesContainFont(resources, noto_sans_sc_variable))
                        throw new InvalidOperationException($"{noto_sans_sc_variable} is missing from the resources assembly.");

                    var notoOutlineFont = new OutlineFont(resources, noto_sans_sc_variable) { Resolution = 100 };
                    var notoStore = new OutlineGlyphStore(notoOutlineFont);
                    Fonts.AddTextureSource(notoStore);
                    if (!notoStore.HasGlyph('一'))
                        throw new InvalidOperationException("Noto Sans SC variable font cannot render BMP Han.");

                    List<int> preloadedCodepoints = preloadCount > 0
                        ? collectBmpHanCodepoints(notoStore, preloadCount)
                        : new List<int>();
                    preloadedGlyphCount = preloadedCodepoints.Count;

                    if (preloadCount > 0 && preloadedCodepoints.Count != preloadCount)
                    {
                        throw new InvalidOperationException(
                            $"Noto Sans SC exposes {preloadedCodepoints.Count} BMP Han glyphs in U+4E00..U+9FFF, fewer than the requested {preloadCount}.");
                    }

                    foreach (int codepoint in preloadedCodepoints)
                        Fonts.GetForSpriteText(glyphLookupFontName, codepoint, useArray);

                    if (preloadedCodepoints.Count >= 32)
                    {
                        string spreadTitle = new string(Enumerable.Range(0, 32)
                                                                  .Select(i => (char)preloadedCodepoints[i * (preloadedCodepoints.Count - 1) / 31])
                                                                  .ToArray());
                        workloadTitles = titles.Append(spreadTitle).ToArray();
                    }

                    codepoints = workloadTitles.SelectMany(title => title.EnumerateRunes().ToArray()).Select(rune => rune.Value).Where(codepoint => codepoint > 127).Distinct().ToArray();

                    foreach (int codepoint in codepoints)
                    {
                        if (Fonts.GetForSpriteText(glyphLookupFontName, codepoint, useArray) == null)
                            throw new InvalidOperationException($"Workload is not covered by {noto_sans_sc_variable} (missing U+{codepoint:X}).");
                    }

                    observedCodepoints = codepoints;
                    Console.WriteLine(
                        $"CJK source: {noto_sans_sc_variable} TTF; Han preload={preloadedGlyphCount}; workload scalars={codepoints.Length}; array={useArray}.");
                }

                var textures = observedCodepoints.Select(codepoint => Fonts.GetForSpriteText(glyphLookupFontName, codepoint, useArray)!.Texture).ToArray();
                int textureCount = textures.Select(texture => texture.NativeTexture).Distinct().Count();
                int layerCount = textures.OfType<GlyphAtlasRegion>().Select(region => region.Layer).Distinct().Count();
                Console.WriteLine(
                    $"{host.DeviceDescription}; glyphRenderingMode={glyphRenderingMode}; array={useArray}; preload={preloadedGlyphCount} glyphs; {workloadTitles.Length} workload strings / {codepoints.Length} unique scalars; {textureCount} native textures and {layerCount} array layers for visible glyphs.");

                Add(rows);

                for (int i = 0; i < row_count; i++)
                {
                    rows.Add(new SpriteText { Text = workloadTitles[i % workloadTitles.Length], Font = fontUsage, X = 24, Y = i * row_height });
                }

                Console.WriteLine(FormattableString.Invariant(
                    $"Font-store setup, glyph preload and row construction: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {GC.GetTotalAllocatedBytes() - allocatedAtStart:N0} managed bytes."));
                host.StartSample(first_use_frames);
            }

            protected override void Update()
            {
                base.Update();

                if (!firstUseRecorded && host.TakeRecording() is OffscreenFrameRecording firstUseRecording)
                {
                    host.Report("First-use", firstUseRecording);
                    firstUseRecorded = true;
                }

                if (frame >= warmup_frames && !scrollRecordingStarted)
                {
                    int arrayRows = rows.Children.OfType<SpriteText>().Count(text => text.UsesGlyphTextureArrayLayout);
                    Console.WriteLine($"Array layouts: {arrayRows}/{row_count}; pool fallbacks: {Fonts.GlyphTextureArrayFallbackCount}.");
                    host.StartSample(sample_frames);
                    scrollRecordingStarted = true;
                }

                if (scrollRecordingStarted)
                    rows.Y = -(frame % row_height);

                frame++;

                if (host.TakeRecording() is OffscreenFrameRecording recording)
                {
                    host.Report(scrollRecordingStarted ? "Warm scroll" : "First-use", recording);
                    firstUseRecorded = true;

                    if (!scrollRecordingStarted)
                    {
                        frame = warmup_frames;
                        return;
                    }

                    host.Exit();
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
