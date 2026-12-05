// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.IO.Stores;
using osu.Framework.Text;
using Veldrid;
using Veldrid.SPIRV;
using GlyphCoverageUpload = osu.Framework.Graphics.Textures.GlyphCoverageUpload;

namespace osu.Framework.Benchmarks
{
    internal static class BenchmarkGlyphTexturePool
    {
        private static readonly JsonSerializerOptions mip_results_json_options = new JsonSerializerOptions { WriteIndented = true };

        private const int page_count = 4;
        private const int page_size = 128;
        private const int cell_size = 32;
        private const int cells_per_row = page_size / cell_size;
        private const int glyphs_per_page = cells_per_row * cells_per_row;
        private const int frame_size = 512;
        private const int glyph_count = frame_size / cell_size * (frame_size / cell_size);
        private const int vertices_per_glyph = 6;
        private const int warmup_count = 16;
        private const int sample_count = 200;
        private const int region_page_count = 8;
        private const int region_page_size = 2048;
        private const int region_padding = 4;
        private const int mipmap_candidate_padding = 12;
        private const int region_upload_sample_count = 200;
        private const int font_store_count_for_mip_packing = 16;
        private const int array_mip_level_count = 4;
        private const int array_mip_warmup_count = 8;
        private const int array_mip_sample_count = 100;
        private const int array_mip_incremental_sample_count = 30;

        private const string vertex_shader = """
                                             #version 450
                                             layout(location = 0) in vec2 Position;
                                             layout(location = 1) in vec2 TexCoord;
                                             layout(location = 2) in vec2 GlyphInfo;
                                             layout(location = 0) out vec2 v_TexCoord;
                                             layout(location = 1) flat out vec2 v_GlyphInfo;
                                             void main()
                                             {
                                                 gl_Position = vec4(Position, 0.5, 1.0);
                                                 v_TexCoord = TexCoord;
                                                 v_GlyphInfo = GlyphInfo;
                                             }
                                             """;

        private const string fragment_shader = """
                                               #version 450
                                               layout(location = 0) in vec2 v_TexCoord;
                                               layout(location = 1) flat in vec2 v_GlyphInfo;
                                               layout(set = 0, binding = 0) uniform COVERAGE_TEXTURE Coverage;
                                               layout(set = 0, binding = 1) uniform sampler CoverageSampler;
                                               layout(set = 1, binding = 0) uniform texture2D Colour;
                                               layout(set = 1, binding = 1) uniform sampler ColourSampler;
                                               layout(location = 0) out vec4 OutputColour;
                                               void main()
                                               {
                                                   if (v_GlyphInfo.y > 0.5)
                                                       OutputColour = texture(sampler2D(Colour, ColourSampler), v_TexCoord);
                                                   else
                                                       OutputColour = vec4(1.0, 1.0, 1.0, SAMPLE_COVERAGE.r);
                                               }
                                               """;

        public static void Run(bool includeArrayMipGeneration = false)
        {
            byte[][] pages = rasterizeCoverage();
            Rgba32[] colourPage = createColourPage();
            var offline = new VeldridDevice(frame_size, frame_size);

            try
            {
                run(offline, pages, colourPage);
                benchmarkRealGlyphRegionUploads(offline, includeArrayMipGeneration);
            }
            finally
            {
                offline.DisposeOffline();
            }
        }

        private static void benchmarkRealGlyphRegionUploads(VeldridDevice offline, bool includeArrayMipGeneration)
        {
            const string glyph_corpus = "!\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";
            var regions = new List<RegionUpload>(glyph_corpus.Length);
            int[] nextX = new int[region_page_count];
            int[] nextY = new int[region_page_count];
            int[] shelfHeights = new int[region_page_count];
            var readbackPoints = new ReadbackPoint[region_page_count];
            int totalUploadBytes = 0;

            using (var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"))
            using (var font = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 })
            {
                font.LoadAsync().GetAwaiter().GetResult();
                RawFontVariation? variation = font.DecodeFontVariation(new FontVariation { NamedInstance = "Roboto-Regular" });

                foreach (char character in glyph_corpus)
                {
                    uint glyphIndex = font.GetGlyphIndex(character);

                    if (glyphIndex == 0)
                        throw new InvalidOperationException($"The embedded Roboto region-upload corpus is missing '{character}'.");

                    using GlyphCoverageUpload coverage = font.RasterizeGlyphCoverage(glyphIndex, variation)
                                                         ?? throw new InvalidOperationException($"Failed to rasterize Roboto glyph '{character}'.");

                    int page = regions.Count % region_page_count;
                    int paddedWidth = checked(coverage.Width + region_padding * 2);
                    int paddedHeight = checked(coverage.Height + region_padding * 2);

                    if (paddedWidth > region_page_size || paddedHeight > region_page_size)
                        throw new InvalidOperationException($"Roboto glyph '{character}' exceeds the {region_page_size}px upload page.");

                    if (nextX[page] + paddedWidth > region_page_size)
                    {
                        nextX[page] = 0;
                        nextY[page] += shelfHeights[page];
                        shelfHeights[page] = 0;
                    }

                    if (nextY[page] + paddedHeight > region_page_size)
                        throw new InvalidOperationException($"Roboto glyph '{character}' does not fit on its assigned upload page.");

                    byte[] pixels = new byte[checked(paddedWidth * paddedHeight)];

                    for (int row = 0; row < coverage.Height; row++)
                    {
                        coverage.Data.Slice(row * coverage.Width, coverage.Width)
                                .CopyTo(pixels.AsSpan((row + region_padding) * paddedWidth + region_padding, coverage.Width));
                    }

                    int x = nextX[page];
                    int y = nextY[page];
                    regions.Add(new RegionUpload(page, x, y, paddedWidth, paddedHeight, pixels));

                    if (readbackPoints[page].Expected == 0)
                    {
                        int visiblePixelIndex = coverage.Data.IndexOfAnyExcept((byte)0);

                        if (visiblePixelIndex < 0)
                            throw new InvalidOperationException($"Roboto glyph '{character}' has no visible coverage.");

                        int probeX = x + region_padding + visiblePixelIndex % coverage.Width;
                        int probeY = y + region_padding + visiblePixelIndex / coverage.Width;
                        readbackPoints[page] = new ReadbackPoint(probeX, probeY, coverage.Data[visiblePixelIndex]);
                    }

                    totalUploadBytes = checked(totalUploadBytes + pixels.Length);
                    nextX[page] += paddedWidth;
                    shelfHeights[page] = Math.Max(shelfHeights[page], paddedHeight);
                }
            }

            if (Array.Exists(readbackPoints, static point => point.Expected == 0))
                throw new InvalidOperationException("The fixed Roboto corpus must exercise every texture-array layer.");

            GraphicsDevice device = offline.Device;
            ResourceFactory factory = offline.Factory;
            using var arrayTexture = factory.CreateTexture(TextureDescription.Texture2D(
                region_page_size,
                region_page_size,
                1,
                region_page_count,
                PixelFormat.R8UNorm,
                TextureUsage.Sampled));
            var pageTextures = new Texture[region_page_count];

            try
            {
                using var completionProbe = new TextureUploadCompletionProbe(device, factory, region_page_count);

                for (int i = 0; i < region_page_count; i++)
                {
                    pageTextures[i] = factory.CreateTexture(TextureDescription.Texture2D(
                        region_page_size,
                        region_page_size,
                        1,
                        1,
                        PixelFormat.R8UNorm,
                        TextureUsage.Sampled));
                }

                bool arrayFirst = Environment.GetEnvironmentVariable("EZ2LAZER_GLYPH_ARRAY_UPLOAD_FIRST") == "1";
                Sample firstUpload = measure(arrayFirst);
                Sample secondUpload = measure(!arrayFirst);
                Sample pageUpload = arrayFirst ? secondUpload : firstUpload;
                Sample arrayUpload = arrayFirst ? firstUpload : secondUpload;

                Console.WriteLine(
                    $"Actual Roboto glyph regions: {regions.Count} glyphs; fixed index-modulo distribution across {region_page_count}/{region_page_count} layers; page size={region_page_size}x{region_page_size}; padding={region_padding}px; region payload={totalUploadBytes:N0} B; texture payload={region_page_count * region_page_size * region_page_size:N0} B per path.");
                Console.WriteLine(
                    $"First per-glyph update + marker copy + blocking Map ({(arrayFirst ? "array" : "separate pages")}-first; includes sync-probe overhead): separate pages {pageUpload.CompleteMs:F3} ms / {pageUpload.AllocatedBytes:N0} B, texture array {arrayUpload.CompleteMs:F3} ms / {arrayUpload.AllocatedBytes:N0} B.");

                for (int i = 0; i < warmup_count; i++)
                {
                    _ = measure(false);
                    _ = measure(true);
                }

                var pageSamples = new Sample[region_upload_sample_count];
                var arraySamples = new Sample[region_upload_sample_count];

                for (int i = 0; i < region_upload_sample_count; i++)
                {
                    if ((i & 1) == 0)
                    {
                        pageSamples[i] = measure(false);
                        arraySamples[i] = measure(true);
                    }
                    else
                    {
                        arraySamples[i] = measure(true);
                        pageSamples[i] = measure(false);
                    }
                }

                reportUpload("Actual Roboto separate-page glyph upload", pageSamples, totalUploadBytes, regions.Count);
                reportUpload("Actual Roboto array-layer glyph upload", arraySamples, totalUploadBytes, regions.Count);
                verifyGlyphRegions(device, factory, pageTextures, arrayTexture, regions);
                Console.WriteLine("All Roboto glyph rectangles, including padding, matched the source in both upload paths.");
                reportMipPaddingPacking(regions);

                if (includeArrayMipGeneration)
                    benchmarkFullArrayMipGeneration(device, factory, regions, totalUploadBytes);

                Sample measure(bool array)
                {
                    long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    upload(array);
                    long submitted = Stopwatch.GetTimestamp();
                    completionProbe.Verify(array, pageTextures, arrayTexture, readbackPoints);

                    return new Sample(
                        Stopwatch.GetElapsedTime(start, submitted).TotalMilliseconds,
                        Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                        GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
                }

                void upload(bool array)
                {
                    foreach (RegionUpload region in regions)
                    {
                        Texture target = array ? arrayTexture : pageTextures[region.Page];
                        uint layer = array ? (uint)region.Page : 0;
                        device.UpdateTexture<byte>(
                            target,
                            region.Pixels,
                            (uint)region.X,
                            (uint)region.Y,
                            0,
                            (uint)region.Width,
                            (uint)region.Height,
                            1,
                            0,
                            layer);
                    }
                }
            }
            finally
            {
                for (int i = pageTextures.Length - 1; i >= 0; i--)
                    pageTextures[i].Dispose();
            }
        }

        private static void reportMipPaddingPacking(List<RegionUpload> glyphRegions)
        {
            int glyphCount = checked(glyphRegions.Count * font_store_count_for_mip_packing);
            PackingResult current = simulatePacking(glyphRegions, glyphCount, region_padding);
            PackingResult mipSafe = simulatePacking(glyphRegions, glyphCount, 12);

            Console.WriteLine(
                $"Roboto packing estimate for {font_store_count_for_mip_packing} stores / {glyphCount} glyphs: padding {region_padding}px uses {current.UploadBytes:N0} upload bytes / {current.PagesUsed} pages / fits={current.Fits}; padding 12px uses {mipSafe.UploadBytes:N0} bytes / {mipSafe.PagesUsed} pages / fits={mipSafe.Fits}; fixed 2048x2048x{region_page_count}, shelf allocator model only.");
        }

        private static PackingResult simulatePacking(List<RegionUpload> glyphRegions, int glyphCount, int padding)
        {
            int currentLayer = 0;
            int cursorX = 0;
            int cursorY = 0;
            int shelfHeight = 0;
            long uploadBytes = 0;

            for (int i = 0; i < glyphCount; i++)
            {
                RegionUpload glyph = glyphRegions[i % glyphRegions.Count];
                int width = glyph.Width - region_padding * 2 + padding * 2;
                int height = glyph.Height - region_padding * 2 + padding * 2;
                uploadBytes += (long)width * height;

                if (cursorX + width > region_page_size || cursorY + Math.Max(shelfHeight, height) > region_page_size)
                {
                    cursorX = 0;
                    cursorY += shelfHeight;
                    shelfHeight = 0;
                }

                if (cursorY + height > region_page_size)
                {
                    currentLayer++;

                    if (currentLayer >= region_page_count)
                        return new PackingResult(region_page_count, uploadBytes, Fits: false);

                    cursorX = 0;
                    cursorY = 0;
                    shelfHeight = 0;
                }

                cursorX += width;
                shelfHeight = Math.Max(shelfHeight, height);
            }

            return new PackingResult(currentLayer + 1, uploadBytes, Fits: true);
        }

        private static void benchmarkFullArrayMipGeneration(GraphicsDevice device, ResourceFactory factory, List<RegionUpload> regions, int baseUploadBytes)
        {
            var singleMipDescription = TextureDescription.Texture2D(
                region_page_size,
                region_page_size,
                1,
                region_page_count,
                PixelFormat.R8UNorm,
                TextureUsage.Sampled);
            var mipmappedDescription = TextureDescription.Texture2D(
                region_page_size,
                region_page_size,
                array_mip_level_count,
                region_page_count,
                PixelFormat.R8UNorm,
                TextureUsage.Sampled | TextureUsage.GenerateMipmaps);

            using var singleMipTexture = factory.CreateTexture(ref singleMipDescription);
            using var mipmappedTexture = factory.CreateTexture(ref mipmappedDescription);
            using var completionStaging = factory.CreateTexture(TextureDescription.Texture2D(
                1,
                1,
                1,
                1,
                PixelFormat.R8UNorm,
                TextureUsage.Staging));
            using var commands = factory.CreateCommandList();
            byte[] completionPixel = new byte[1];

            var singleMipSamples = new Sample[array_mip_sample_count];
            var mipmappedSamples = new Sample[array_mip_sample_count];
            var incrementalSingleMipSamples = new Sample[array_mip_incremental_sample_count];
            var incrementalMipmappedSamples = new Sample[array_mip_incremental_sample_count];

            for (int i = 0; i < array_mip_warmup_count; i++)
            {
                _ = measure(singleMipTexture, generateMipmaps: false);
                _ = measure(mipmappedTexture, generateMipmaps: true);
            }

            for (int i = 0; i < array_mip_sample_count; i++)
            {
                if ((i & 1) == 0)
                {
                    singleMipSamples[i] = measure(singleMipTexture, generateMipmaps: false);
                    mipmappedSamples[i] = measure(mipmappedTexture, generateMipmaps: true);
                }
                else
                {
                    mipmappedSamples[i] = measure(mipmappedTexture, generateMipmaps: true);
                    singleMipSamples[i] = measure(singleMipTexture, generateMipmaps: false);
                }
            }

            long baseTexturePayload = (long)region_page_size * region_page_size * region_page_count;
            long mipmappedTexturePayload = baseTexturePayload * 85 / 64;
            Console.WriteLine("GPU completion probe: 1x1 staging copy from base LOD0 or generated LOD1, followed by blocking Map; both paths include the same synchronization probe.");
            Console.WriteLine($"Roboto region-upload samples use {region_padding}px padding; they do not model the {mipmap_candidate_padding}px production-candidate allocation padding.");
            Console.WriteLine(
                $"Full-array mip candidate: R8 {region_page_size}x{region_page_size}x{region_page_count}, levels=0..{array_mip_level_count - 1}; {regions.Count} fixed glyph regions / {baseUploadBytes:N0} base upload bytes per sample; nominal payload {baseTexturePayload:N0} B -> {mipmappedTexturePayload:N0} B.");
            reportMipGeneration("Single-mip R8 array", singleMipSamples, includeMipGeneration: false);
            reportMipGeneration("R8 array with generated mip levels", mipmappedSamples, includeMipGeneration: true);

            for (int i = 0; i < array_mip_warmup_count; i++)
            {
                RegionUpload region = regions[i % regions.Count];
                _ = measureRegion(singleMipTexture, region, generateMipmaps: false);
                _ = measureRegion(mipmappedTexture, region, generateMipmaps: true);
            }

            for (int i = 0; i < array_mip_incremental_sample_count; i++)
            {
                RegionUpload region = regions[i % regions.Count];

                if ((i & 1) == 0)
                {
                    incrementalSingleMipSamples[i] = measureRegion(singleMipTexture, region, generateMipmaps: false);
                    incrementalMipmappedSamples[i] = measureRegion(mipmappedTexture, region, generateMipmaps: true);
                }
                else
                {
                    incrementalMipmappedSamples[i] = measureRegion(mipmappedTexture, region, generateMipmaps: true);
                    incrementalSingleMipSamples[i] = measureRegion(singleMipTexture, region, generateMipmaps: false);
                }
            }

            Console.WriteLine(
                $"Incremental cold-glyph GPU candidate: one fixed Roboto region with {region_padding}px padding per sample; full-array mip generation is repeated after each region upload ({array_mip_incremental_sample_count} paired samples).");
            Console.WriteLine(
                $"Nearest-rank percentile sample counts: full-array batch={array_mip_sample_count}, incremental glyph={array_mip_incremental_sample_count}; p99 is the maximum for the 30-sample incremental set.");
            reportMipGeneration("Single glyph upload without mipmaps", incrementalSingleMipSamples, includeMipGeneration: false);
            reportMipGeneration("Single glyph upload plus full-array mipmaps", incrementalMipmappedSamples, includeMipGeneration: true);
            saveMipGenerationResults(device, regions, baseUploadBytes, singleMipSamples, mipmappedSamples, incrementalSingleMipSamples, incrementalMipmappedSamples);

            Sample measure(Texture texture, bool generateMipmaps)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();

                foreach (RegionUpload region in regions)
                {
                    device.UpdateTexture(
                        texture,
                        region.Pixels.AsSpan(),
                        (uint)region.X,
                        (uint)region.Y,
                        0,
                        (uint)region.Width,
                        (uint)region.Height,
                        1,
                        0,
                        (uint)region.Page);
                }

                long updatesSubmittedAt = Stopwatch.GetTimestamp();
                long mipGenerationSubmittedAt = updatesSubmittedAt;

                mipGenerationSubmittedAt = submitCompletionProbe(texture, generateMipmaps, commands, completionStaging, device, completionPixel);
                long completedAt = Stopwatch.GetTimestamp();

                return new Sample(
                    Stopwatch.GetElapsedTime(startedAt, updatesSubmittedAt).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(startedAt, completedAt).TotalMilliseconds,
                    GC.GetAllocatedBytesForCurrentThread() - allocatedBefore)
                {
                    MipGenerationSubmitMs = Stopwatch.GetElapsedTime(updatesSubmittedAt, mipGenerationSubmittedAt).TotalMilliseconds,
                };
            }

            Sample measureRegion(Texture texture, RegionUpload region, bool generateMipmaps)
            {
                long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                long startedAt = Stopwatch.GetTimestamp();

                device.UpdateTexture(
                    texture,
                    region.Pixels.AsSpan(),
                    (uint)region.X,
                    (uint)region.Y,
                    0,
                    (uint)region.Width,
                    (uint)region.Height,
                    1,
                    0,
                    (uint)region.Page);

                long updatesSubmittedAt = Stopwatch.GetTimestamp();
                long mipGenerationSubmittedAt = updatesSubmittedAt;

                mipGenerationSubmittedAt = submitCompletionProbe(texture, generateMipmaps, commands, completionStaging, device, completionPixel);
                long completedAt = Stopwatch.GetTimestamp();

                return new Sample(
                    Stopwatch.GetElapsedTime(startedAt, updatesSubmittedAt).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(startedAt, completedAt).TotalMilliseconds,
                    GC.GetAllocatedBytesForCurrentThread() - allocatedBefore)
                {
                    MipGenerationSubmitMs = Stopwatch.GetElapsedTime(updatesSubmittedAt, mipGenerationSubmittedAt).TotalMilliseconds,
                };
            }
        }

        private static long submitCompletionProbe(
            Texture texture,
            bool generateMipmaps,
            CommandList commands,
            Texture stagingTexture,
            GraphicsDevice device,
            byte[] completionPixel)
        {
            commands.Begin();

            if (generateMipmaps)
                commands.GenerateMipmaps(texture);

            uint mipLevel = generateMipmaps ? 1u : 0u;
            commands.CopyTexture(texture, 0, 0, 0, mipLevel, 0,
                stagingTexture, 0, 0, 0, 0, 0, 1, 1, 1, 1);
            commands.End();
            device.SubmitCommands(commands);
            long submittedAt = Stopwatch.GetTimestamp();

            MappedResource mapped = device.Map(stagingTexture, MapMode.Read);

            try
            {
                Marshal.Copy(mapped.Data, completionPixel, 0, 1);
            }
            finally
            {
                device.Unmap(stagingTexture);
            }

            return submittedAt;
        }

        private static void reportMipGeneration(string label, Sample[] samples, bool includeMipGeneration)
        {
            Sample[] submitSamples = (Sample[])samples.Clone();
            Sample[] completeSamples = (Sample[])samples.Clone();
            long[] allocations = new long[samples.Length];
            double[] mipGenerationSubmit = new double[samples.Length];

            for (int i = 0; i < samples.Length; i++)
            {
                allocations[i] = samples[i].AllocatedBytes;
                mipGenerationSubmit[i] = samples[i].MipGenerationSubmitMs;
            }

            Array.Sort(submitSamples, static (a, b) => a.SubmitMs.CompareTo(b.SubmitMs));
            Array.Sort(completeSamples, static (a, b) => a.CompleteMs.CompareTo(b.CompleteMs));
            Array.Sort(allocations);
            Array.Sort(mipGenerationSubmit);

            Console.WriteLine(
                $"  {label} (n={samples.Length}): base update-call p50/p95/p99={percentile(submitSamples, 0.50, static s => s.SubmitMs):F3}/{percentile(submitSamples, 0.95, static s => s.SubmitMs):F3}/{percentile(submitSamples, 0.99, static s => s.SubmitMs):F3} ms; "
                + $"mip command CPU submit p50/p95/p99={(includeMipGeneration ? percentile(mipGenerationSubmit, 0.50) : 0):F3}/{(includeMipGeneration ? percentile(mipGenerationSubmit, 0.95) : 0):F3}/{(includeMipGeneration ? percentile(mipGenerationSubmit, 0.99) : 0):F3} ms; "
                + $"upload + 1x1 staging-copy/blocking-Map p50/p95/p99={percentile(completeSamples, 0.50, static s => s.CompleteMs):F3}/{percentile(completeSamples, 0.95, static s => s.CompleteMs):F3}/{percentile(completeSamples, 0.99, static s => s.CompleteMs):F3} ms; "
                + $"managed B/sample p50/p95/p99={percentile(allocations, 0.50):N0}/{percentile(allocations, 0.95):N0}/{percentile(allocations, 0.99):N0}.");
        }

        private static void saveMipGenerationResults(
            GraphicsDevice device,
            List<RegionUpload> regions,
            int baseUploadBytes,
            Sample[] singleMipSamples,
            Sample[] mipmappedSamples,
            Sample[] incrementalSingleMipSamples,
            Sample[] incrementalMipmappedSamples)
        {
            long baseTexturePayload = (long)region_page_size * region_page_size * region_page_count;
            string resultsDirectory = Path.Combine(Environment.CurrentDirectory, "BenchmarkDotNet.Artifacts", "issue57-glyph-array-mips");
            Directory.CreateDirectory(resultsDirectory);
            string resultsPath = Path.Combine(resultsDirectory, $"{device.BackendType}-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.json");
            var results = new GlyphArrayMipGenerationResults(
                DateTimeOffset.UtcNow,
                device.BackendType.ToString(),
                device.DeviceName,
                region_page_size,
                region_page_count,
                array_mip_level_count,
                region_padding,
                regions.Count,
                baseUploadBytes,
                baseTexturePayload,
                baseTexturePayload * 85 / 64,
                array_mip_incremental_sample_count,
                "1x1 R8 copy from base LOD0 or generated LOD1 followed by blocking Map; both paths include the same synchronization probe.",
                "4px synthetic per-side glyph padding; does not model the 12px production candidate.",
                singleMipSamples,
                mipmappedSamples,
                incrementalSingleMipSamples,
                incrementalMipmappedSamples);

            File.WriteAllText(resultsPath, JsonSerializer.Serialize(results, mip_results_json_options));
            Console.WriteLine($"Raw array mip GPU samples saved to {resultsPath}.");
        }

        private static void verifyGlyphRegions(GraphicsDevice device, ResourceFactory factory, Texture[] pageTextures, Texture arrayTexture, List<RegionUpload> regions)
        {
            using var staging = factory.CreateTexture(TextureDescription.Texture2D(region_page_size, region_page_size, 1, 1, PixelFormat.R8UNorm, TextureUsage.Staging));
            using var commands = factory.CreateCommandList();
            byte[] row = new byte[region_page_size];

            for (int layer = 0; layer < pageTextures.Length; layer++)
            {
                verify(pageTextures[layer], 0, layer);
                verify(arrayTexture, (uint)layer, layer);
            }

            void verify(Texture source, uint sourceLayer, int page)
            {
                commands.Begin();
                commands.CopyTexture(source, 0, 0, 0, 0, sourceLayer, staging, 0, 0, 0, 0, 0, region_page_size, region_page_size, 1, 1);
                commands.End();
                device.SubmitCommands(commands);
                MappedResource mapped = device.Map(staging, MapMode.Read);

                try
                {
                    foreach (RegionUpload region in regions)
                    {
                        if (region.Page != page)
                            continue;

                        for (int y = 0; y < region.Height; y++)
                        {
                            int rowOffset = checked((region.Y + y) * (int)mapped.RowPitch + region.X);
                            Marshal.Copy(mapped.Data + rowOffset, row, 0, region.Width);

                            if (!row.AsSpan(0, region.Width).SequenceEqual(region.Pixels.AsSpan(y * region.Width, region.Width)))
                                throw new InvalidOperationException($"Coverage or padding mismatch on page {page}, region ({region.X}, {region.Y}), row {y}.");
                        }
                    }
                }
                finally
                {
                    device.Unmap(staging);
                }
            }
        }

        private static void run(VeldridDevice offline, byte[][] pages, Rgba32[] colourPage)
        {
            GraphicsDevice device = offline.Device;
            ResourceFactory factory = offline.Factory;
            Framebuffer target = offline.DefaultFramebuffer;
            Console.WriteLine($"Offscreen GPU: {device.BackendType} ({device.DeviceName})");

            using var sampler = factory.CreateSampler(new SamplerDescription
            {
                AddressModeU = SamplerAddressMode.Clamp,
                AddressModeV = SamplerAddressMode.Clamp,
                AddressModeW = SamplerAddressMode.Clamp,
                Filter = SamplerFilter.MinPointMagPointMipPoint,
            });
            using var coverageLayout = createLayout(factory, "Coverage", "CoverageSampler");
            using var colourLayout = createLayout(factory, "Colour", "ColourSampler");
            using var colourTexture = createTexture(factory, PixelFormat.R8G8B8A8UNorm, 1);
            using var colourSet = factory.CreateResourceSet(new ResourceSetDescription(colourLayout, colourTexture, sampler));
            device.UpdateTexture<Rgba32>(colourTexture, colourPage.AsSpan(), 0, 0, 0, page_size, page_size, 1, 0, 0);
            device.WaitForIdle();

            using var arrayTexture = createTexture(factory, PixelFormat.R8UNorm, page_count);
            using var arraySet = factory.CreateResourceSet(new ResourceSetDescription(coverageLayout, arrayTexture, sampler));
            var pageTextures = new Texture[page_count];
            var pageSets = new ResourceSet[page_count];

            try
            {
                for (int i = 0; i < page_count; i++)
                {
                    pageTextures[i] = createTexture(factory, PixelFormat.R8UNorm, 1);
                    pageSets[i] = factory.CreateResourceSet(new ResourceSetDescription(coverageLayout, pageTextures[i], sampler));
                }

                uploadCoverage(device, factory, pages, pageTextures, arrayTexture);

                using var pageShaders = new GlyphShaders(factory, array: false);
                using var arrayShaders = new GlyphShaders(factory, array: true);
                using var pagePipeline = createPipeline(factory, target, pageShaders.Shaders, coverageLayout, colourLayout);
                using var arrayPipeline = createPipeline(factory, target, arrayShaders.Shaders, coverageLayout, colourLayout);
                using var commands = factory.CreateCommandList();

                testLayout(1);
                testLayout(8);

                const int coverage_bytes = page_count * page_size * page_size;
                const int colour_bytes = page_size * page_size * 4;
                Console.WriteLine(
                    $"Texture payload without mips: {coverage_bytes:N0} B for {page_count} R8 pages/layers plus {colour_bytes:N0} B for the shared RGBA page. The same coverage pages in RGBA would use {coverage_bytes * 4:N0} B.");

                void testLayout(int glyphsPerPageRun)
                {
                    var vertices = new GlyphVertex[glyph_count * vertices_per_glyph];
                    int[] pageIndices = new int[glyph_count];
                    var expected = new Rgba32[frame_size * frame_size];
                    buildGrid(device, pages, colourPage, glyphsPerPageRun, vertices, pageIndices, expected);

                    uint vertexBytes = (uint)(vertices.Length * Marshal.SizeOf<GlyphVertex>());
                    using var vertexBuffer = factory.CreateBuffer(new BufferDescription(vertexBytes, BufferUsage.VertexBuffer));
                    device.UpdateBuffer<GlyphVertex>(vertexBuffer, 0, vertices.AsSpan());

                    int pageDraws = draw(false);
                    using var pageImage = offline.TakeScreenshot();
                    draw(true);
                    using var arrayImage = offline.TakeScreenshot();

                    if (!pageImage.PixelSpan.SequenceEqual(arrayImage.PixelSpan))
                        throw new InvalidOperationException("Separate atlas pages and the texture array produced different pixels.");
                    if (!matchesReference(arrayImage, expected, flipVertical: false) && !matchesReference(arrayImage, expected, flipVertical: true))
                        throw new InvalidOperationException("Glyph coverage, layer selection, or RGBA colour differs from the source pixels.");

                    const int layer_probe_glyph = 1;
                    const int probe_vertex = layer_probe_glyph * vertices_per_glyph;
                    float expectedLayer = vertices[probe_vertex].GlyphInfo.X;
                    vertices[probe_vertex].GlyphInfo.X = (expectedLayer + 1) % page_count;
                    device.UpdateBuffer(vertexBuffer, 0, vertices.AsSpan());
                    draw(true);

                    using (var wrongLayerImage = offline.TakeScreenshot())
                    {
                        if (matchesReference(wrongLayerImage, expected, flipVertical: false)
                            || matchesReference(wrongLayerImage, expected, flipVertical: true))
                            throw new InvalidOperationException("The pixel check did not detect a deliberately incorrect array layer.");
                    }

                    vertices[probe_vertex].GlyphInfo.X = expectedLayer;
                    device.UpdateBuffer(vertexBuffer, 0, vertices.AsSpan());
                    Console.WriteLine("Pixel check rejected the deliberately incorrect array layer.");

                    for (int i = 0; i < warmup_count; i++)
                    {
                        draw(false);
                        draw(true);
                    }

                    var pageSamples = new Sample[sample_count];
                    var arraySamples = new Sample[sample_count];

                    for (int i = 0; i < sample_count; i++)
                    {
                        if ((i & 1) == 0)
                        {
                            pageSamples[i] = measure(false);
                            arraySamples[i] = measure(true);
                        }
                        else
                        {
                            arraySamples[i] = measure(true);
                            pageSamples[i] = measure(false);
                        }
                    }

                    Console.WriteLine($"{glyph_count} glyphs / {glyphsPerPageRun} per page run. Readback matched both the alternate path and source pixels.");
                    report("Separate R8 pages", pageDraws, pageSamples);
                    report("R8 texture array", 1, arraySamples);

                    Sample measure(bool array)
                    {
                        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                        long start = Stopwatch.GetTimestamp();
                        drawWithTimestamp(array, out long submitted);
                        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                        double submitMilliseconds = Stopwatch.GetElapsedTime(start, submitted).TotalMilliseconds;
                        offline.WaitForGpu();
                        return new Sample(submitMilliseconds, submitMilliseconds, allocatedBytes);
                    }

                    int draw(bool array) => drawWithTimestamp(array, out _);

                    int drawWithTimestamp(bool array, out long submitted)
                    {
                        commands.Begin();
                        commands.SetFramebuffer(target);
                        commands.SetViewport(0, new Viewport(0, 0, frame_size, frame_size, 0, 1));
                        commands.ClearColorTarget(0, new RgbaFloat(0, 0, 0, 0));
                        commands.SetPipeline(array ? arrayPipeline : pagePipeline);
                        commands.SetVertexBuffer(0, vertexBuffer);
                        commands.SetGraphicsResourceSet(1, colourSet);

                        int draws = 0;

                        if (array)
                        {
                            commands.SetGraphicsResourceSet(0, arraySet);
                            commands.Draw(glyph_count * vertices_per_glyph);
                            draws = 1;
                        }
                        else
                        {
                            int first = 0;

                            while (first < pageIndices.Length)
                            {
                                int page = pageIndices[first];
                                int end = first + 1;
                                while (end < pageIndices.Length && pageIndices[end] == page)
                                    end++;

                                commands.SetGraphicsResourceSet(0, pageSets[page]);
                                commands.Draw((uint)((end - first) * vertices_per_glyph), 1, (uint)(first * vertices_per_glyph), 0);
                                draws++;
                                first = end;
                            }
                        }

                        commands.End();
                        device.SubmitCommands(commands);
                        submitted = Stopwatch.GetTimestamp();
                        return draws;
                    }
                }
            }
            finally
            {
                device.WaitForIdle();

                for (int i = page_count - 1; i >= 0; i--)
                {
                    pageSets[i].Dispose();
                    pageTextures[i].Dispose();
                }
            }
        }

        private static void report(string label, int draws, Sample[] samples)
        {
            var submitSamples = (Sample[])samples.Clone();
            var allocationSamples = new long[samples.Length];

            for (int i = 0; i < samples.Length; i++)
                allocationSamples[i] = samples[i].AllocatedBytes;

            Array.Sort(submitSamples, static (a, b) => a.SubmitMs.CompareTo(b.SubmitMs));
            Array.Sort(allocationSamples);

            Console.WriteLine(
                $"  {label}: {draws} coverage binds/draws; record+submit CPU return p50/p95/p99 {percentile(submitSamples, 0.50, static s => s.SubmitMs):F3}/{percentile(submitSamples, 0.95, static s => s.SubmitMs):F3}/{percentile(submitSamples, 0.99, static s => s.SubmitMs):F3} ms; GPU completion is not included; managed bytes/sample p50/p95/p99 {percentile(allocationSamples, 0.50):N0}/{percentile(allocationSamples, 0.95):N0}/{percentile(allocationSamples, 0.99):N0}.");
        }

        private static void uploadCoverage(GraphicsDevice device, ResourceFactory factory, byte[][] pages, Texture[] pageTextures, Texture arrayTexture)
        {
            using var completionProbe = new TextureUploadCompletionProbe(device, factory, page_count);
            ReadbackPoint[] readbackPoints = createReadbackPoints(pages);
            bool arrayFirst = Environment.GetEnvironmentVariable("EZ2LAZER_GLYPH_ARRAY_UPLOAD_FIRST") == "1";
            Sample firstUpload = measure(arrayFirst);
            Sample secondUpload = measure(!arrayFirst);
            Sample pagesUpload = arrayFirst ? secondUpload : firstUpload;
            Sample arrayUpload = arrayFirst ? firstUpload : secondUpload;
            Console.WriteLine(
                $"First full-page update + marker copy + blocking Map ({(arrayFirst ? "array" : "separate pages")}-first; includes sync-probe overhead): separate pages {pagesUpload.CompleteMs:F3} ms / {pagesUpload.AllocatedBytes:N0} B, texture array {arrayUpload.CompleteMs:F3} ms / {arrayUpload.AllocatedBytes:N0} B.");
            Console.WriteLine($"Full-page update-call return before marker probe: separate pages {pagesUpload.SubmitMs:F3} ms, texture array {arrayUpload.SubmitMs:F3} ms.");

            var pageSamples = new Sample[sample_count];
            var arraySamples = new Sample[sample_count];

            for (int i = 0; i < sample_count; i++)
            {
                if ((i & 1) == 0)
                {
                    pageSamples[i] = measure(false);
                    arraySamples[i] = measure(true);
                }
                else
                {
                    arraySamples[i] = measure(true);
                    pageSamples[i] = measure(false);
                }
            }

            reportUpload("Steady separate-page upload", pageSamples);
            reportUpload("Steady array-layer upload", arraySamples);

            Sample measure(bool array)
            {
                long allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();
                long uploadStart = Stopwatch.GetTimestamp();
                upload(array);
                long submitted = Stopwatch.GetTimestamp();
                completionProbe.Verify(array, pageTextures, arrayTexture, readbackPoints);
                return new Sample(
                    Stopwatch.GetElapsedTime(uploadStart, submitted).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(uploadStart).TotalMilliseconds,
                    GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart);
            }

            void upload(bool array)
            {
                for (int i = 0; i < page_count; i++)
                {
                    Texture target = array ? arrayTexture : pageTextures[i];
                    uint layer = array ? (uint)i : 0;
                    device.UpdateTexture<byte>(target, pages[i].AsSpan(), 0, 0, 0, page_size, page_size, 1, 0, layer);
                }
            }
        }

        private static ReadbackPoint[] createReadbackPoints(byte[][] pages)
        {
            var points = new ReadbackPoint[pages.Length];

            for (int page = 0; page < pages.Length; page++)
            {
                int visiblePixel = Array.FindIndex(pages[page], pixel => pixel != 0);

                if (visiblePixel < 0)
                    throw new InvalidOperationException($"The fixed coverage page {page} has no visible pixels.");

                points[page] = new ReadbackPoint(visiblePixel % page_size, visiblePixel / page_size, pages[page][visiblePixel]);
            }

            return points;
        }

        private static void reportUpload(string label, Sample[] samples, int uploadBytes = page_count * page_size * page_size, int uploadRegions = page_count)
        {
            var submitSamples = (Sample[])samples.Clone();
            var completeSamples = (Sample[])samples.Clone();
            var allocationSamples = new long[samples.Length];

            for (int i = 0; i < samples.Length; i++)
                allocationSamples[i] = samples[i].AllocatedBytes;

            Array.Sort(submitSamples, static (a, b) => a.SubmitMs.CompareTo(b.SubmitMs));
            Array.Sort(completeSamples, static (a, b) => a.CompleteMs.CompareTo(b.CompleteMs));
            Array.Sort(allocationSamples);

            Console.WriteLine(
                $"  {label}: {uploadBytes:N0} bytes / {uploadRegions} regions; update-call return p50/p95/p99 {percentile(submitSamples, 0.50, static s => s.SubmitMs):F3}/{percentile(submitSamples, 0.95, static s => s.SubmitMs):F3}/{percentile(submitSamples, 0.99, static s => s.SubmitMs):F3} ms; update+marker-copy+blocking Map p50/p95/p99 {percentile(completeSamples, 0.50, static s => s.CompleteMs):F3}/{percentile(completeSamples, 0.95, static s => s.CompleteMs):F3}/{percentile(completeSamples, 0.99, static s => s.CompleteMs):F3} ms; managed bytes/sample p50/p95/p99 {percentile(allocationSamples, 0.50):N0}/{percentile(allocationSamples, 0.95):N0}/{percentile(allocationSamples, 0.99):N0}.");
        }

        private static double percentile(Sample[] samples, double fraction, Func<Sample, double> selector)
            => selector(samples[(int)Math.Ceiling(fraction * samples.Length) - 1]);

        private static long percentile(long[] samples, double fraction)
            => samples[(int)Math.Ceiling(fraction * samples.Length) - 1];

        private static double percentile(double[] samples, double fraction)
            => samples[(int)Math.Ceiling(fraction * samples.Length) - 1];

        private static Texture createTexture(ResourceFactory factory, PixelFormat format, uint layers)
            => factory.CreateTexture(TextureDescription.Texture2D(page_size, page_size, 1, layers, format, TextureUsage.Sampled));

        private static ResourceLayout createLayout(ResourceFactory factory, string textureName, string samplerName)
            => factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription(textureName, ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription(samplerName, ResourceKind.Sampler, ShaderStages.Fragment)));

        private static Pipeline createPipeline(ResourceFactory factory, Framebuffer target, Shader[] shaders, ResourceLayout coverage, ResourceLayout colour)
        {
            var vertices = new VertexLayoutDescription(
                new VertexElementDescription("Position", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                new VertexElementDescription("TexCoord", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                new VertexElementDescription("GlyphInfo", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2));
            return factory.CreateGraphicsPipeline(new GraphicsPipelineDescription
            {
                BlendState = new BlendStateDescription(new RgbaFloat(0, 0, 0, 0), new BlendAttachmentDescription
                {
                    BlendEnabled = false,
                    ColorWriteMask = ColorWriteMask.All,
                }),
                DepthStencilState = new DepthStencilStateDescription(false, false, ComparisonKind.Always),
                RasterizerState = RasterizerStateDescription.CULL_NONE,
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ShaderSet = new ShaderSetDescription(new[] { vertices }, shaders),
                ResourceLayouts = new[] { coverage, colour },
                Outputs = target.OutputDescription,
            });
        }

        private static byte[][] rasterizeCoverage()
        {
            const string glyphs = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!?";
            if (glyphs.Length != page_count * glyphs_per_page)
                throw new InvalidOperationException("The glyph source must fill every atlas page exactly.");

            using var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
            using var font = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = cell_size };
            font.LoadAsync().GetAwaiter().GetResult();
            var variation = font.DecodeFontVariation(new FontVariation { NamedInstance = "Roboto-Regular" });
            byte[][] pages = new byte[page_count][];
            for (int i = 0; i < pages.Length; i++)
                pages[i] = new byte[page_size * page_size];

            for (int pageIndex = 0; pageIndex < page_count; pageIndex++)
            {
                for (int glyphNumber = 0; glyphNumber < glyphs_per_page; glyphNumber++)
                {
                    char character = glyphs[pageIndex * glyphs_per_page + glyphNumber];
                    uint glyphIndex = font.GetGlyphIndex(character);
                    if (glyphIndex == 0)
                        throw new InvalidOperationException($"Missing source glyph: {character}.");

                    using var glyph = font.RasterizeGlyph(glyphIndex, variation)
                                      ?? throw new InvalidOperationException($"Failed to render source glyph: {character}.");
                    if (glyph.Width > cell_size || glyph.Height > cell_size)
                        throw new InvalidOperationException($"Source glyph exceeds its {cell_size}px cell: {character}.");

                    byte[] page = pages[pageIndex];
                    (int x, int y) = getCellPosition(glyphNumber, cells_per_row);
                    bool visible = false;

                    for (int row = 0; row < glyph.Height; row++)
                    {
                        for (int column = 0; column < glyph.Width; column++)
                        {
                            byte alpha = glyph.Data[row * glyph.Width + column].A;
                            page[(y + row) * page_size + x + column] = alpha;
                            visible |= alpha != 0;
                        }
                    }

                    if (!visible)
                        throw new InvalidOperationException($"Source glyph has no visible pixels: {character}.");
                }
            }

            return pages;
        }

        private static Rgba32[] createColourPage()
        {
            var page = new Rgba32[page_size * page_size];

            for (int y = 3; y < cell_size - 3; y++)
            {
                for (int x = 3; x < cell_size - 3; x++)
                    page[y * page_size + x] = new Rgba32((byte)(x * 7), (byte)(y * 7), 203, (byte)(x < cell_size / 2 ? 96 : 255));
            }

            return page;
        }

        private static void buildGrid(GraphicsDevice device, byte[][] pages, Rgba32[] colourPage, int glyphsPerPageRun, GlyphVertex[] vertices, int[] pageIndices, Rgba32[] expected)
        {
            for (int i = 0; i < pageIndices.Length; i++)
            {
                int page = i / glyphsPerPageRun % page_count;
                pageIndices[i] = page;
                bool hasColour = i % 13 == 0;
                int glyph = hasColour ? 0 : i % glyphs_per_page;
                (int u, int v) = getCellPosition(glyph % glyphs_per_page, cells_per_row);
                (int x, int y) = getCellPosition(i, frame_size / cell_size);
                int start = i * vertices_per_glyph;
                var glyphInfo = new Vector2(page, hasColour ? 1 : 0);
                GlyphVertex topLeft = makeVertex(0, 0);
                GlyphVertex topRight = makeVertex(cell_size, 0);
                GlyphVertex bottomLeft = makeVertex(0, cell_size);
                GlyphVertex bottomRight = makeVertex(cell_size, cell_size);
                vertices[start] = topLeft;
                vertices[start + 1] = bottomLeft;
                vertices[start + 2] = topRight;
                vertices[start + 3] = topRight;
                vertices[start + 4] = bottomLeft;
                vertices[start + 5] = bottomRight;

                for (int row = 0; row < cell_size; row++)
                {
                    for (int column = 0; column < cell_size; column++)
                    {
                        int source = (v + row) * page_size + u + column;
                        expected[(y + row) * frame_size + x + column] = hasColour ? colourPage[source] : new Rgba32(255, 255, 255, pages[page][source]);
                    }
                }

                GlyphVertex makeVertex(int offsetX, int offsetY)
                {
                    float ndcX = 2f * (x + offsetX) / frame_size - 1;
                    float ndcY = 1 - 2f * (y + offsetY) / frame_size;
                    if (device.IsClipSpaceYInverted)
                        ndcY = -ndcY;

                    return new GlyphVertex(new Vector2(ndcX, ndcY), new Vector2((u + offsetX) / (float)page_size, (v + offsetY) / (float)page_size), glyphInfo);
                }
            }
        }

        private static (int X, int Y) getCellPosition(int index, int columns) => (index % columns * cell_size, index / columns * cell_size);

        private static bool matchesReference(RgbaImage actual, Rgba32[] expected, bool flipVertical)
        {
            for (int row = 0; row < frame_size; row++)
            {
                if (!actual.GetReadOnlyPixelRowSpan(flipVertical ? frame_size - 1 - row : row).SequenceEqual(expected.AsSpan(row * frame_size, frame_size)))
                    return false;
            }

            return true;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GlyphVertex
        {
            public Vector2 Position;
            public Vector2 TexCoord;
            public Vector2 GlyphInfo;

            public GlyphVertex(Vector2 position, Vector2 texCoord, Vector2 glyphInfo)
            {
                Position = position;
                TexCoord = texCoord;
                GlyphInfo = glyphInfo;
            }
        }

        private sealed record GlyphArrayMipGenerationResults(
            DateTimeOffset CreatedAtUtc,
            string GraphicsBackend,
            string DeviceName,
            int PageSize,
            int LayerCount,
            int MipLevelCount,
            int GlyphPadding,
            int GlyphRegionCount,
            int BaseUploadBytes,
            long SingleMipTextureBytes,
            long MipmappedTextureBytes,
            int IncrementalPairCount,
            string GpuCompletionProbe,
            string PaddingModel,
            Sample[] FullArraySingleMipSamples,
            Sample[] FullArrayMipmappedSamples,
            Sample[] IncrementalSingleMipSamples,
            Sample[] IncrementalMipmappedSamples);

        private readonly record struct Sample(double SubmitMs, double CompleteMs, long AllocatedBytes)
        {
            public double MipGenerationSubmitMs { get; init; }
        }

        private readonly record struct PackingResult(int PagesUsed, long UploadBytes, bool Fits);

        private readonly record struct RegionUpload(int Page, int X, int Y, int Width, int Height, byte[] Pixels);

        private readonly record struct ReadbackPoint(int X, int Y, byte Expected);

        private sealed class TextureUploadCompletionProbe : IDisposable
        {
            private readonly GraphicsDevice device;
            private readonly Texture stagingTexture;
            private readonly CommandList commands;
            private readonly byte[] pixels;

            public TextureUploadCompletionProbe(GraphicsDevice device, ResourceFactory factory, int pointCount)
            {
                this.device = device;
                stagingTexture = factory.CreateTexture(TextureDescription.Texture2D((uint)pointCount, 1, 1, 1, PixelFormat.R8UNorm, TextureUsage.Staging));
                commands = factory.CreateCommandList();
                pixels = new byte[pointCount];
            }

            public void Verify(bool array, Texture[] pageTextures, Texture arrayTexture, ReadbackPoint[] points)
            {
                commands.Begin();

                for (int i = 0; i < points.Length; i++)
                {
                    ReadbackPoint point = points[i];
                    Texture source = array ? arrayTexture : pageTextures[i];
                    uint sourceLayer = array ? (uint)i : 0;

                    commands.CopyTexture(
                        source,
                        (uint)point.X,
                        (uint)point.Y,
                        0,
                        0,
                        sourceLayer,
                        stagingTexture,
                        (uint)i,
                        0,
                        0,
                        0,
                        0,
                        1,
                        1,
                        1,
                        1);
                }

                commands.End();
                device.SubmitCommands(commands);
                MappedResource mappedResource = device.Map(stagingTexture, MapMode.Read);

                try
                {
                    Marshal.Copy(mappedResource.Data, pixels, 0, points.Length);
                }
                finally
                {
                    device.Unmap(stagingTexture);
                }

                for (int i = 0; i < points.Length; i++)
                {
                    if (pixels[i] != points[i].Expected)
                        throw new InvalidOperationException($"Texture upload readback mismatch at page/layer {i}: expected {points[i].Expected}, got {pixels[i]}.");
                }
            }

            public void Dispose()
            {
                commands.Dispose();
                stagingTexture.Dispose();
            }
        }

        private sealed class GlyphShaders : IDisposable
        {
            public Shader[] Shaders { get; }

            public GlyphShaders(ResourceFactory factory, bool array)
            {
                string fragment = fragment_shader.Replace("COVERAGE_TEXTURE", array ? "texture2DArray" : "texture2D", StringComparison.Ordinal)
                                                 .Replace("SAMPLE_COVERAGE", array
                                                     ? "texture(sampler2DArray(Coverage, CoverageSampler), vec3(v_TexCoord, v_GlyphInfo.x))"
                                                     : "texture(sampler2D(Coverage, CoverageSampler), v_TexCoord)", StringComparison.Ordinal);
                Shaders = factory.CreateFromSpirv(
                    new ShaderDescription(ShaderStages.Vertex, System.Text.Encoding.UTF8.GetBytes(vertex_shader), "main"),
                    new ShaderDescription(ShaderStages.Fragment, System.Text.Encoding.UTF8.GetBytes(fragment), "main"));
            }

            public void Dispose()
            {
                foreach (Shader shader in Shaders)
                    shader.Dispose();
            }
        }
    }
}
