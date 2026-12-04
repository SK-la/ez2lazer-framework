// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NUnit.Framework;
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
        public void TestOutlineAsciiGlyphLayoutAndGpuCoverage()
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
                fontStore.EnableGlyphTextureArrayForVisualTest();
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
                    $"ASCII glyph-path diagnostic: codepoints={legacyBuilder.Characters.Count}, layout=identical, mismatched-glyphs={mismatches.Count}, differing-pixels={differingPixels}."));

                foreach (string mismatch in mismatches)
                    TestContext.WriteLine(mismatch);

                TextBuilderGlyph isolatedLegacyA = legacyBuilder.Characters['a' - first_codepoint];
                TextBuilderGlyph isolatedArrayA = arrayBuilder.Characters['a' - first_codepoint];
                Texture legacyAtlas = isolatedLegacyA.Glyph.Texture;

                foreach (TextBuilderGlyph glyph in legacyBuilder.Characters)
                    Assert.That(glyph.Glyph.Texture.HasSameNativeTexture(legacyAtlas), Is.True);

                int? originalMipLevel = legacyAtlas.MipLevel;

                try
                {
                    for (int mipLevel = 0; mipLevel <= IRenderer.MAX_MIPMAP_LEVELS; mipLevel++)
                    {
                        legacyAtlas.MipLevel = mipLevel;
                        drawComparisonFrame(renderer, target, shaders, legacyBuilder, arrayBuilder);
                        renderer.WaitUntilIdle();

                        using RgbaImage? mipImage = renderer.ExtractFrameBufferData(target);
                        Assert.That(mipImage, Is.Not.Null);

                        long mipDifferingPixels = countDifferingGlyphPixels(mipImage!, legacyBuilder, out List<string> mipMismatches);
                        string mismatchSummary = mipLevel == 0 ? $"; pixels={string.Join(", ", mipMismatches)}" : string.Empty;
                        TestContext.WriteLine(
                            $"Mip/LOD isolation: default atlas sampler differing pixels={differingPixels}, forced atlas LOD{mipLevel} differing pixels={mipDifferingPixels}{mismatchSummary}.");
                    }
                }
                finally
                {
                    legacyAtlas.MipLevel = originalMipLevel;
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

        private static long countDifferingGlyphPixels(RgbaImage image, TextBuilder builder, out List<string> mismatchSummary)
        {
            long differingPixels = 0;
            mismatchSummary = [];

            for (int i = 0; i < builder.Characters.Count; i++)
            {
                TextBuilderGlyph glyph = builder.Characters[i];
                if (glyph.Width <= 0 || glyph.Height <= 0)
                    continue;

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
                            mismatchSummary.Add($"U+{glyph.Codepoint:X4}@({x},{y}) alpha {first.A}/{second.A}");
                        }
                    }
                }
            }

            return differingPixels;
        }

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

                if (!GlyphTexturePool.SupportsArrayRendering(renderer))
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
