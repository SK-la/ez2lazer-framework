// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;

namespace osu.Framework.Benchmarks
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--sprite-text-cjk")
            {
                BenchmarkSpriteTextRunner.Run(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-storage-ab")
            {
                BenchmarkSpriteTextRunner.RunGlyphStorageHotComparison(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-roboto")
            {
                BenchmarkSpriteTextRunner.RunRoboto(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-roboto-switch")
            {
                BenchmarkSpriteTextRunner.RunRobotoRuntimeSwitch(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-startup-visible")
            {
                BenchmarkSpriteTextRunner.RunStartupVisible(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-coverage-buffer-ab")
            {
                BenchmarkSpriteTextRunner.RunCoverageBufferComparison(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-array-mipmap-ab")
            {
                BenchmarkSpriteTextRunner.RunGlyphArrayMipmapComparison(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-glyph-storage-ab")
            {
                BenchmarkSpriteTextRunner.RunGlyphStorageComparison(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-startup-visible-child")
            {
                BenchmarkSpriteTextRunner.RunStartupVisibleChild(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--compare-startup-captures")
            {
                BenchmarkSpriteTextRunner.CompareStartupCaptures(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--sprite-text-roboto-metrics")
            {
                BenchmarkSpriteTextRunner.ReportRobotoMetrics(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--fontawesome-migration")
            {
                BenchmarkFontAwesomeMigration.RunOnce(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--font-store-lookup")
            {
                BenchmarkFontStoreLookup.RunOnce(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--outline-rasterization")
            {
                BenchmarkOutlineRasterization.RunOnce(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--outline-colour-rasterization")
            {
                BenchmarkColourGlyphRasterization.RunOnce(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--glyph-upload-buffer-pool")
            {
                BenchmarkGlyphUploadBufferPool.RunOnce(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--outline-face-loading")
            {
                BenchmarkOutlineFaceLoading.RunOnce(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--outline-font-source")
            {
                BenchmarkOutlineFontSource.RunOnce(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--outline-kerning-cache")
            {
                BenchmarkOutlineKerningCache.RunOnce(args[1..]);
                return;
            }

            if (args.Length > 0 && args[0] == "--outline-text-layout")
            {
                BenchmarkOutlineTextLayoutRunner.RunOnce(args[1..]);
                return;
            }

            if (Array.IndexOf(args, "--glyph-texture-array-mips") >= 0)
            {
                BenchmarkGlyphTexturePool.Run(includeArrayMipGeneration: true);
                return;
            }

            if (Array.IndexOf(args, "--glyph-texture-pool") >= 0)
            {
                BenchmarkGlyphTexturePool.Run();
                return;
            }

            if (Array.IndexOf(args, "--image-decoding") >= 0)
            {
                BenchmarkImageDecoding.Run();
                return;
            }

            if (Array.IndexOf(args, "--weather-effects") >= 0)
            {
                BenchmarkWeatherEffects.Run();
                return;
            }

            BenchmarkSwitcher
                .FromAssembly(typeof(Program).Assembly)
                .Run(args, DefaultConfig.Instance.WithOption(ConfigOptions.DisableOptimizationsValidator, true));
        }
    }
}
