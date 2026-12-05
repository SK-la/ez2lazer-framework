// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.Graphics.Veldrid.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class GlyphTextureArrayPipelineEquivalenceTest
    {
        private const int target_width = 960;
        private const int target_height = 720;
        private const int first_codepoint = 0x20;
        private const int codepoint_count = 95;
        private const int font_size = 21;
        private const int column_count = 6;
        private const int cell_width = 150;
        private const int cell_height = 44;
        private const int mode_offset = 70;

        [Test]
        public void TestR8TextureArrayMipGenerationPreservesEachLayer()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                const int texture_size = 16;
                const int mip_level_count = 5;
                const int layer_count = 2;
                var description = Veldrid.TextureDescription.Texture2D(
                    texture_size,
                    texture_size,
                    mip_level_count,
                    layer_count,
                    Veldrid.PixelFormat.R8UNorm,
                    Veldrid.TextureUsage.Sampled | Veldrid.TextureUsage.GenerateMipmaps);

                using var texture = renderer.Factory.CreateTexture(ref description);
                using var staging = renderer.Factory.CreateTexture(Veldrid.TextureDescription.Texture2D(
                    texture_size,
                    texture_size,
                    1,
                    1,
                    Veldrid.PixelFormat.R8UNorm,
                    Veldrid.TextureUsage.Staging));
                using var commands = renderer.Factory.CreateCommandList();

                for (int layer = 0; layer < layer_count; layer++)
                {
                    byte expected = (byte)(64 + layer * 128);
                    byte[] pixels = new byte[texture_size * texture_size];
                    Array.Fill(pixels, expected);
                    renderer.Device.UpdateTexture(texture, pixels, 0, 0, 0, texture_size, texture_size, 1, 0, (uint)layer);
                }

                commands.Begin();
                commands.GenerateMipmaps(texture);
                commands.End();
                renderer.Device.SubmitCommands(commands);
                renderer.WaitUntilIdle();

                for (int mipLevel = 0; mipLevel < mip_level_count; mipLevel++)
                {
                    int mipSize = Math.Max(1, texture_size >> mipLevel);

                    for (int layer = 0; layer < layer_count; layer++)
                    {
                        byte expected = (byte)(64 + layer * 128);
                        commands.Begin();
                        commands.CopyTexture(texture, 0, 0, 0, (uint)mipLevel, (uint)layer,
                            staging, 0, 0, 0, 0, 0, (uint)mipSize, (uint)mipSize, 1, 1);
                        commands.End();
                        renderer.Device.SubmitCommands(commands);
                        renderer.WaitUntilIdle();

                        Veldrid.MappedResource mapped = renderer.Device.Map(staging, Veldrid.MapMode.Read);

                        try
                        {
                            byte[] row = new byte[mipSize];

                            for (int y = 0; y < mipSize; y++)
                            {
                                Marshal.Copy(mapped.Data + y * (int)mapped.RowPitch, row, 0, mipSize);
                                Assert.That(row.AsSpan().IndexOfAnyExcept(expected), Is.EqualTo(-1),
                                    "A mip level contains pixels from another array layer or incorrect mip data.");
                            }
                        }
                        finally
                        {
                            renderer.Device.Unmap(staging);
                        }
                    }
                }
            }
            finally
            {
                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [Test]
        public void TestR8TextureArrayMipGenerationDoesNotBleedAcrossPaddedGlyphs()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            VeldridGlyphTextureArray? isolatedGlyphArray = null;
            VeldridGlyphTextureArray? adjacentGlyphArray = null;

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                const int page_size = 128;
                const int glyph_padding = 12;
                const int glyph_size = 9;
                int tileSize = glyph_size + glyph_padding * 2;
                byte[] zeroedPage = new byte[page_size * page_size];
                byte[] glyphCoverage = new byte[glyph_size * glyph_size];
                Array.Fill(glyphCoverage, byte.MaxValue);

                isolatedGlyphArray = createGlyphArray(renderer, page_size, zeroedPage, glyphCoverage, tileSize, glyph_size, glyph_padding, addAdjacentGlyph: false);
                adjacentGlyphArray = createGlyphArray(renderer, page_size, zeroedPage, glyphCoverage, tileSize, glyph_size, glyph_padding, addAdjacentGlyph: true);

                for (int mipLevel = 0; mipLevel <= IRenderer.MAX_MIPMAP_LEVELS; mipLevel++)
                {
                    int mipSize = Math.Max(1, page_size >> mipLevel);
                    int comparisonSize = (tileSize + (1 << mipLevel) - 1) >> mipLevel;
                    byte[] isolated = readMipRegion(renderer, isolatedGlyphArray, mipLevel, mipSize, comparisonSize);
                    byte[] adjacent = readMipRegion(renderer, adjacentGlyphArray, mipLevel, mipSize, comparisonSize);

                    Assert.That(adjacent, Is.EqualTo(isolated),
                        $"The neighboring padded glyph affected the first glyph's page region at mip level {mipLevel}.");
                }
            }
            finally
            {
                adjacentGlyphArray?.Dispose();
                isolatedGlyphArray?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [TestCase(false, TestName = "TestOutlineAsciiGlyphLayoutAndGpuCoverageWithoutMipmaps")]
        [TestCase(true, TestName = "TestOutlineAsciiGlyphLayoutAndGpuCoverageWithMipmaps")]
        public void TestOutlineAsciiGlyphLayoutAndGpuCoverage(bool generateMipmaps)
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            NamespacedResourceStore<byte[]>? resources = null;
            OutlineFont? outlineFont = null;
            OutlineGlyphStore? glyphStore = null;
            FontStore? fontStore = null;
            ShaderManager? shaders = null;
            IFrameBuffer? target = null;

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
                outlineFont = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
                glyphStore = new OutlineGlyphStore(outlineFont, "Roboto-Regular", "Roboto-Regular");
                fontStore = new FontStore(renderer, useAtlas: true);
                fontStore.EnableGlyphTextureArrayForVisualTest(generateMipmaps);
                fontStore.AddTextureSource(glyphStore);
                glyphStore.LoadFontAsync().GetAwaiter().GetResult();

                string corpus = createCorpus();
                var legacyBuilder = new TextBuilder(new FontStoreGlyphLookup(fontStore, useGlyphTextureArray: false),
                    new FontUsage("Roboto-Regular", font_size));
                var arrayBuilder = new TextBuilder(new FontStoreGlyphLookup(fontStore, useGlyphTextureArray: true),
                    new FontUsage("Roboto-Regular", font_size));
                legacyBuilder.AddText(corpus);
                arrayBuilder.AddText(corpus);

                Assert.That(arrayBuilder.Bounds, Is.EqualTo(legacyBuilder.Bounds), "The text bounds must not depend on the glyph storage path.");
                Assert.That(arrayBuilder.Characters.Count, Is.EqualTo(legacyBuilder.Characters.Count));

                for (int i = 0; i < legacyBuilder.Characters.Count; i++)
                {
                    TextBuilderGlyph legacy = legacyBuilder.Characters[i];
                    TextBuilderGlyph array = arrayBuilder.Characters[i];
                    Assert.That(array.DrawRectangle, Is.EqualTo(legacy.DrawRectangle), $"Layout differs for U+{legacy.Codepoint:X4} at index {i}.");
                    Assert.That(array.XAdvance, Is.EqualTo(legacy.XAdvance), $"Advance differs for U+{legacy.Codepoint:X4}.");
                    Assert.That(array.XOffset, Is.EqualTo(legacy.XOffset), $"X offset differs for U+{legacy.Codepoint:X4}.");
                    Assert.That(array.YOffset, Is.EqualTo(legacy.YOffset), $"Y offset differs for U+{legacy.Codepoint:X4}.");
                }

                target = renderer.CreateFrameBuffer();
                target.Size = new Vector2(target_width, target_height);
                shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                int uploadFrames = 0;
                int incompleteUploads = countIncompleteGlyphUploads(legacyBuilder, arrayBuilder);

                while (incompleteUploads > 0 && uploadFrames < 16)
                {
                    drawComparisonFrame(renderer, target, shaders, legacyBuilder, arrayBuilder);
                    renderer.WaitUntilIdle();
                    uploadFrames++;
                    incompleteUploads = countIncompleteGlyphUploads(legacyBuilder, arrayBuilder);
                }

                TestContext.WriteLine($"Glyph uploads complete after {uploadFrames} upload frames: {legacyBuilder.Characters.Count - incompleteUploads}/{legacyBuilder.Characters.Count}.");
                Assert.That(incompleteUploads, Is.Zero, "The diagnostic frame requires all compared glyph textures to be uploaded.");

                drawComparisonFrame(renderer, target, shaders, legacyBuilder, arrayBuilder);
                renderer.WaitUntilIdle();

                using RgbaImage? image = renderer.ExtractFrameBufferData(target);
                Assert.That(image, Is.Not.Null);

                var mismatches = new List<string>();
                long differingPixels = 0;
                long absoluteAlphaDelta = 0;

                for (int i = 0; i < legacyBuilder.Characters.Count; i++)
                {
                    TextBuilderGlyph glyph = legacyBuilder.Characters[i];
                    if (glyph.Width <= 0 || glyph.Height <= 0)
                        continue;

                    (int column, int row) = getCell(i);
                    int left = column * cell_width + 8;
                    int top = row * cell_height + 8;
                    int xStart = Math.Max(0, (int)MathF.Floor(left - 1));
                    int yStart = Math.Max(0, (int)MathF.Floor(top - 1));
                    int xEnd = Math.Min(target_width, (int)MathF.Ceiling(left + glyph.Width + 1));
                    int yEnd = Math.Min(target_height, (int)MathF.Ceiling(top + glyph.Height + 1));
                    long glyphDifference = 0;
                    long alphaDifference = 0;
                    long legacyAlpha = 0;
                    long arrayAlpha = 0;

                    for (int y = yStart; y < yEnd; y++)
                    {
                        for (int x = xStart; x < xEnd; x++)
                        {
                            Rgba32 legacyPixel = image![x, y];
                            Rgba32 arrayPixel = image[x + mode_offset, y];
                            int pixelDifference = Math.Abs(legacyPixel.R - arrayPixel.R)
                                                  + Math.Abs(legacyPixel.G - arrayPixel.G)
                                                  + Math.Abs(legacyPixel.B - arrayPixel.B)
                                                  + Math.Abs(legacyPixel.A - arrayPixel.A);
                            glyphDifference += pixelDifference;
                            alphaDifference += Math.Abs(legacyPixel.A - arrayPixel.A);
                            legacyAlpha += legacyPixel.A;
                            arrayAlpha += arrayPixel.A;
                            absoluteAlphaDelta += Math.Abs(legacyPixel.A - arrayPixel.A);

                            if (pixelDifference > 0)
                                differingPixels++;
                        }
                    }

                    if (glyphDifference > 0)
                    {
                        ITexturedCharacterGlyph legacyGlyph = glyph.Glyph;
                        ITexturedCharacterGlyph arrayGlyph = arrayBuilder.Characters[i].Glyph;
                        mismatches.Add(FormattableString.Invariant(
                            $"U+{glyph.Codepoint:X4} '{(char)glyph.Codepoint}': pixel-delta-sum={glyphDifference}, alpha-delta-sum={alphaDifference}, alpha-total={legacyAlpha}/{arrayAlpha}, wraps={legacyGlyph.Texture.WrapModeS}/{legacyGlyph.Texture.WrapModeT} vs {arrayGlyph.Texture.WrapModeS}/{arrayGlyph.Texture.WrapModeT}."));
                    }
                }

                TestContext.WriteLine(FormattableString.Invariant(
                    $"ASCII default-sampler diagnostic (array-mipmaps={generateMipmaps}): codepoints={legacyBuilder.Characters.Count}, layout=identical, mismatched-glyphs={mismatches.Count}, differing-pixels={differingPixels}, absolute-alpha-delta={absoluteAlphaDelta}."));

                foreach (string mismatch in mismatches.Take(12))
                    TestContext.WriteLine(mismatch);

                TextBuilderGlyph isolatedLegacyA = legacyBuilder.Characters['a' - first_codepoint];
                TextBuilderGlyph isolatedArrayA = arrayBuilder.Characters['a' - first_codepoint];
                Texture legacyAtlas = isolatedLegacyA.Glyph.Texture;

                foreach (TextBuilderGlyph glyph in legacyBuilder.Characters)
                    Assert.That(glyph.Glyph.Texture.HasSameNativeTexture(legacyAtlas), Is.True);

                Texture arrayAtlas = isolatedArrayA.Glyph.Texture;

                foreach (TextBuilderGlyph glyph in arrayBuilder.Characters)
                    Assert.That(glyph.Glyph.Texture.HasSameNativeTexture(arrayAtlas), Is.True);

                int? originalLegacyMipLevel = legacyAtlas.MipLevel;
                int? originalArrayMipLevel = arrayAtlas.MipLevel;

                try
                {
                    int maximumMipLevel = generateMipmaps ? IRenderer.MAX_MIPMAP_LEVELS : 0;

                    for (int mipLevel = 0; mipLevel <= maximumMipLevel; mipLevel++)
                    {
                        legacyAtlas.MipLevel = mipLevel;
                        arrayAtlas.MipLevel = mipLevel;
                        drawComparisonFrame(renderer, target, shaders, legacyBuilder, arrayBuilder);
                        renderer.WaitUntilIdle();

                        using RgbaImage? mipImage = renderer.ExtractFrameBufferData(target);
                        Assert.That(mipImage, Is.Not.Null);

                        GlyphPixelComparison comparison = compareGlyphPixels(mipImage!, legacyBuilder);
                        TestContext.WriteLine(FormattableString.Invariant(
                            $"Forced LOD{mipLevel} on both paths: mismatched glyphs={comparison.MismatchedGlyphs}, differing pixels={comparison.DifferingPixels}, absolute alpha delta={comparison.AbsoluteAlphaDelta}."));

                        if (mipLevel == 0)
                        {
                            Assert.That(comparison.DifferingPixels, Is.LessThanOrEqualTo(16),
                                "Fixed LOD0 should preserve the underlying R8 coverage against the RGBA atlas within minor backend rounding.");

                            Assert.That(differingPixels, Is.GreaterThanOrEqualTo(comparison.DifferingPixels),
                                "Default sampler selection should not produce a closer match than fixed LOD0 for the same coverage.");

                        }
                    }
                }
                finally
                {
                    legacyAtlas.MipLevel = originalLegacyMipLevel;
                    arrayAtlas.MipLevel = originalArrayMipLevel;
                }

                drawSingleGlyphFrame(renderer, target, shaders, isolatedLegacyA, isolatedArrayA);
                renderer.WaitUntilIdle();

                using RgbaImage? isolatedImage = renderer.ExtractFrameBufferData(target);
                Assert.That(isolatedImage, Is.Not.Null);
                int isolatedAMismatches = 0;

                for (int y = 680; y < 720; y++)
                {
                    for (int x = 8; x < 40; x++)
                    {
                        if (isolatedImage![x, y].A != isolatedImage[x + 32, y].A)
                            isolatedAMismatches++;
                    }
                }

                TestContext.WriteLine($"Isolated 21px 'a' A/B alpha differences in 32x64 sample: {isolatedAMismatches}.");
            }
            finally
            {
                target?.Dispose();
                shaders?.Dispose();
                fontStore?.Dispose();
                glyphStore?.Dispose();
                outlineFont?.Dispose();
                resources?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        private static string createCorpus()
        {
            var characters = new char[codepoint_count];

            for (int i = 0; i < characters.Length; i++)
                characters[i] = (char)(first_codepoint + i);

            return new string(characters);
        }

        private static VeldridGlyphTextureArray createGlyphArray(
            VeldridRenderer renderer,
            int pageSize,
            byte[] zeroedPage,
            byte[] glyphCoverage,
            int tileSize,
            int glyphSize,
            int glyphPadding,
            bool addAdjacentGlyph)
        {
            int secondTileX = tileSize;
            var array = new VeldridGlyphTextureArray(renderer, pageSize, pageSize, 1)
            {
                BypassTextureUploadQueueing = true
            };

            array.SetLayerData(0, zeroedPage);
            array.SetRegionData(0, 0, 0, tileSize, tileSize, createPaddedTile(glyphCoverage, glyphSize, glyphPadding));

            if (addAdjacentGlyph)
                array.SetRegionData(0, secondTileX, 0, tileSize, tileSize, createPaddedTile(glyphCoverage, glyphSize, glyphPadding));

            renderer.BeginFrame(new Vector2(target_width, target_height));
            array.Upload();
            renderer.FinishFrame();
            renderer.WaitUntilIdle();

            return array;
        }

        private static byte[] createPaddedTile(byte[] glyphCoverage, int glyphSize, int glyphPadding)
        {
            int tileSize = glyphSize + glyphPadding * 2;
            byte[] tile = new byte[tileSize * tileSize];

            for (int row = 0; row < glyphSize; row++)
                glyphCoverage.AsSpan(row * glyphSize, glyphSize).CopyTo(tile.AsSpan((row + glyphPadding) * tileSize + glyphPadding, glyphSize));

            return tile;
        }

        private static byte[] readMipRegion(VeldridRenderer renderer, VeldridGlyphTextureArray array, int mipLevel, int mipSize, int regionSize)
        {
            Veldrid.Texture texture = array.GetResourceList()[0].Texture;
            var stagingDescription = Veldrid.TextureDescription.Texture2D(
                (uint)mipSize,
                (uint)mipSize,
                1,
                1,
                Veldrid.PixelFormat.R8UNorm,
                Veldrid.TextureUsage.Staging);

            using var staging = renderer.Factory.CreateTexture(ref stagingDescription);
            using var commands = renderer.Factory.CreateCommandList();

            commands.Begin();
            commands.CopyTexture(texture, 0, 0, 0, (uint)mipLevel, 0,
                staging, 0, 0, 0, 0, 0, (uint)mipSize, (uint)mipSize, 1, 1);
            commands.End();
            renderer.Device.SubmitCommands(commands);
            renderer.WaitUntilIdle();

            Veldrid.MappedResource mapped = renderer.Device.Map(staging, Veldrid.MapMode.Read);

            try
            {
                byte[] result = new byte[regionSize * regionSize];
                byte[] row = new byte[mipSize];

                for (int y = 0; y < regionSize; y++)
                {
                    Marshal.Copy(mapped.Data + y * (int)mapped.RowPitch, row, 0, mipSize);
                    row.AsSpan(0, regionSize).CopyTo(result.AsSpan(y * regionSize, regionSize));
                }

                return result;
            }
            finally
            {
                renderer.Device.Unmap(staging);
            }
        }

        private static (int Column, int Row) getCell(int index)
            => (index % column_count, index / column_count);

        private static Quad createGlyphQuad(TextBuilderGlyph glyph, float x, float y)
            => new Quad(x, y, glyph.Width + 2, glyph.Height + 2);

        private static Vector2 getInflation(TextBuilderGlyph glyph)
            => new Vector2(glyph.Width == 0 ? 0 : 1 / glyph.Width, glyph.Height == 0 ? 0 : 1 / glyph.Height);

        private static int countIncompleteGlyphUploads(TextBuilder legacyBuilder, TextBuilder arrayBuilder)
        {
            int incompleteUploads = 0;

            for (int i = 0; i < legacyBuilder.Characters.Count; i++)
            {
                if (!legacyBuilder.Characters[i].Texture.UploadComplete || !arrayBuilder.Characters[i].Texture.UploadComplete)
                    incompleteUploads++;
            }

            return incompleteUploads;
        }

        private static GlyphPixelComparison compareGlyphPixels(RgbaImage image, TextBuilder builder)
        {
            long differingPixels = 0;
            long absoluteAlphaDelta = 0;
            int mismatchedGlyphs = 0;

            for (int i = 0; i < builder.Characters.Count; i++)
            {
                TextBuilderGlyph glyph = builder.Characters[i];
                if (glyph.Width <= 0 || glyph.Height <= 0)
                    continue;

                long glyphDifferingPixels = 0;
                (int column, int row) = getCell(i);
                int left = column * cell_width + 8;
                int top = row * cell_height + 8;
                int xStart = Math.Max(0, (int)MathF.Floor(left - 1));
                int yStart = Math.Max(0, (int)MathF.Floor(top - 1));
                int xEnd = Math.Min(target_width, (int)MathF.Ceiling(left + glyph.Width + 1));
                int yEnd = Math.Min(target_height, (int)MathF.Ceiling(top + glyph.Height + 1));

                for (int y = yStart; y < yEnd; y++)
                {
                    for (int x = xStart; x < xEnd; x++)
                    {
                        Rgba32 first = image[x, y];
                        Rgba32 second = image[x + mode_offset, y];

                        if (first.R != second.R || first.G != second.G || first.B != second.B || first.A != second.A)
                        {
                            differingPixels++;
                            glyphDifferingPixels++;
                        }

                        absoluteAlphaDelta += Math.Abs(first.A - second.A);
                    }
                }

                if (glyphDifferingPixels > 0)
                    mismatchedGlyphs++;
            }

            return new GlyphPixelComparison(mismatchedGlyphs, differingPixels, absoluteAlphaDelta);
        }

        private readonly record struct GlyphPixelComparison(int MismatchedGlyphs, long DifferingPixels, long AbsoluteAlphaDelta);

        private static void drawComparisonFrame(VeldridRenderer renderer,
                                                IFrameBuffer target,
                                                ShaderManager shaders,
                                                TextBuilder legacyBuilder,
                                                TextBuilder arrayBuilder)
        {
            renderer.BeginFrame(new Vector2(target_width, target_height));
            target.Bind();
            renderer.PushViewport(new RectangleI(0, 0, target_width, target_height));
            renderer.PushDepthInfo(new DepthInfo(false, false));
            renderer.Clear(new ClearInfo(Color4.Black));
            renderer.SetBlend(BlendingParameters.None);

            IShader textureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
            textureShader.Bind();

            for (int i = 0; i < legacyBuilder.Characters.Count; i++)
            {
                TextBuilderGlyph glyph = legacyBuilder.Characters[i];
                if (glyph.Width <= 0 || glyph.Height <= 0)
                    continue;

                (int column, int row) = getCell(i);
                var quad = createGlyphQuad(glyph, column * cell_width + 8, row * cell_height + 8);
                renderer.DrawQuad(glyph.Texture, quad, ColourInfo.SingleColour(Color4.White), inflationPercentage: getInflation(glyph));
            }

            textureShader.Unbind();

            IShader glyphArrayShader = shaders.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
            glyphArrayShader.Bind();
            renderer.SetActiveBatch(renderer.GlyphArrayBatch);

            for (int i = 0; i < arrayBuilder.Characters.Count; i++)
            {
                TextBuilderGlyph glyph = arrayBuilder.Characters[i];
                if (glyph.Width <= 0 || glyph.Height <= 0)
                    continue;

                var region = (GlyphAtlasRegion)glyph.Texture;
                (int column, int row) = getCell(i);
                var quad = createGlyphQuad(glyph, column * cell_width + 8 + mode_offset, row * cell_height + 8);
                renderer.DrawGlyphArrayQuad(renderer.GlyphArrayBatch, region, region.Layer,
                    quad, ColourInfo.SingleColour(Color4.White), getInflation(glyph));

                if (i + 1 < arrayBuilder.Characters.Count)
                {
                    renderer.SetActiveBatch(renderer.DefaultQuadBatch);
                    renderer.SetActiveBatch(renderer.GlyphArrayBatch);
                }
            }

            glyphArrayShader.Unbind();
            renderer.SetActiveBatch(renderer.DefaultQuadBatch);
            renderer.PopDepthInfo();
            renderer.PopViewport();
            target.Unbind();
            renderer.FinishFrame();
        }

        private static void drawSingleGlyphFrame(VeldridRenderer renderer,
                                                 IFrameBuffer target,
                                                 ShaderManager shaders,
                                                 TextBuilderGlyph legacyGlyph,
                                                 TextBuilderGlyph arrayGlyph)
        {
            float width = legacyGlyph.Width;
            float height = legacyGlyph.Height;
            var inflation = new Vector2(1 / width, 1 / height);

            renderer.BeginFrame(new Vector2(target_width, target_height));
            target.Bind();
            renderer.PushViewport(new RectangleI(0, 0, target_width, target_height));
            renderer.PushDepthInfo(new DepthInfo(false, false));
            renderer.Clear(new ClearInfo(Color4.Black));
            renderer.SetBlend(BlendingParameters.None);

            IShader textureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
            textureShader.Bind();
            renderer.DrawQuad(legacyGlyph.Texture, new Quad(8, 680, width + 2, height + 2),
                ColourInfo.SingleColour(Color4.White), inflationPercentage: inflation);
            textureShader.Unbind();

            IShader glyphArrayShader = shaders.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
            glyphArrayShader.Bind();
            renderer.SetActiveBatch(renderer.GlyphArrayBatch);
            var region = (GlyphAtlasRegion)arrayGlyph.Texture;
            renderer.DrawGlyphArrayQuad(renderer.GlyphArrayBatch, region, region.Layer,
                new Quad(40, 680, width + 2, height + 2), ColourInfo.SingleColour(Color4.White), inflation);
            glyphArrayShader.Unbind();

            renderer.SetActiveBatch(renderer.DefaultQuadBatch);
            renderer.PopDepthInfo();
            renderer.PopViewport();
            target.Unbind();
            renderer.FinishFrame();
        }

        private static bool tryInitialiseRenderer(VeldridRenderer renderer)
        {
            try
            {
                renderer.InitialiseOffline(target_width, target_height);

                if (renderer is not IGlyphTextureArrayRenderer arrayRenderer || !arrayRenderer.SupportsGlyphTextureArrays
                    || !GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph))
                {
                    Assert.Ignore($"Glyph texture arrays are not enabled for the {renderer.SurfaceType} renderer.");
                    return false;
                }

                return true;
            }
            catch (Exception exception)
            {
                Assert.Ignore($"No immediate Veldrid graphics device is available: {exception.Message}");
                return false;
            }
        }

        private sealed class FontStoreGlyphLookup : ITexturedGlyphLookupStore
        {
            private readonly FontStore fontStore;
            private readonly bool useGlyphTextureArray;

            public FontStoreGlyphLookup(FontStore fontStore, bool useGlyphTextureArray)
            {
                this.fontStore = fontStore;
                this.useGlyphTextureArray = useGlyphTextureArray;
            }

            public ITexturedCharacterGlyph? Get(string? fontName, char character)
                => fontStore.GetForSpriteText(fontName, character, useGlyphTextureArray);

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, char character)
                => Task.FromResult(Get(fontName, character));
        }
    }
}
