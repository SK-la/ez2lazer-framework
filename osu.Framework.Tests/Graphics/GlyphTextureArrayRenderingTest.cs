// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.Graphics.Veldrid.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Statistics;
using osu.Framework.Text;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class GlyphTextureArrayRenderingTest
    {
        private const int target_size = 64;
        private const int glyph_size = 16;
        private const int glyph_region_size = 8;
        private const int layer_count = 2;

        [TestCase(0, 1)]
        [TestCase(1, 0)]
        [TestCase(-1, 1)]
        [TestCase(1, -1)]
        [TestCase(-1, -1)]
        public void TestPooledGlyphCoverageRejectsInvalidDimensions(int width, int height)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => GlyphCoverageUpload.Rent(width, height));
        }

        [Test]
        public void TestPooledGlyphCoverageDisposeIsIdempotent()
        {
            var coverage = GlyphCoverageUpload.Rent(1, 1);
            coverage.GetWritableData()[0] = 255;

            coverage.Dispose();
            Assert.DoesNotThrow(coverage.Dispose);
            Assert.Throws<ObjectDisposedException>(() => _ = coverage.Data.Length);
        }

        [Test]
        public void TestGlyphArrayUsesEnvironmentSettingCapturedAtFirstLookup()
        {
            const string environment_variable = "EZ2LAZER_GLYPH_TEXTURE_ARRAY";
            string? previousSetting = Environment.GetEnvironmentVariable(environment_variable);
            bool expectedEnabled = previousSetting != "0";
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            FontStore? firstFontStore = null;
            FontStore? secondFontStore = null;

            try
            {
                firstFontStore = new FontStore(renderer, useAtlas: false);

                if (!tryInitialiseRenderer(renderer, requireGlyphArraySupport: false))
                    return;

                expectedEnabled &= GlyphTexturePool.SupportsArrayRendering(renderer);
                Assert.That(firstFontStore.UsesGlyphTextureArray, Is.EqualTo(expectedEnabled));

                Environment.SetEnvironmentVariable(environment_variable, expectedEnabled ? "0" : null);
                secondFontStore = new FontStore(renderer, useAtlas: false);
                Assert.That(secondFontStore.UsesGlyphTextureArray, Is.EqualTo(expectedEnabled));
            }
            finally
            {
                Environment.SetEnvironmentVariable(environment_variable, previousSetting);
                secondFontStore?.Dispose();
                firstFontStore?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [Test]
        public void TestGlyphRenderingModeCanBeChangedAtRuntime()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            FontStore? fontStore = null;

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                fontStore = new FontStore(renderer, useAtlas: false);
                var mode = new Bindable<GlyphRenderingMode>();
                fontStore.SetGlyphRenderingMode(mode);

                bool r8Enabled = GlyphTexturePool.IsEnabled(renderer);

                mode.Value = GlyphRenderingMode.Legacy;
                Assert.That(fontStore.UsesGlyphTextureArray, Is.False);

                mode.Value = GlyphRenderingMode.R8GlyphArray;
                Assert.That(fontStore.UsesGlyphTextureArray, Is.EqualTo(r8Enabled));

                mode.Value = GlyphRenderingMode.Automatic;
                Assert.That(fontStore.UsesGlyphTextureArray, Is.EqualTo(r8Enabled));
            }
            finally
            {
                fontStore?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [TestCase(0u, byte.MaxValue)]
        [TestCase(0u, (byte)127)]
        [TestCase(1u, (byte)0)]
        public void TestGlyphArrayLayerSample(uint layer, byte coverage)
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            VeldridGlyphTextureArray? glyphTexture = null;
            byte[] glyphCoverage = new byte[glyph_region_size * glyph_region_size];
            Array.Fill(glyphCoverage, coverage);
            IFrameBuffer? target = null;
            ShaderManager? shaders = null;

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                glyphTexture = new VeldridGlyphTextureArray(renderer, glyph_size, glyph_size, layer_count);
                var glyphAtlas = new Texture(glyphTexture, WrapMode.None, WrapMode.None);
                var glyph = new GlyphAtlasRegion(glyphAtlas, new RectangleI(4, 4, glyph_region_size, glyph_region_size), (int)layer);
                glyphTexture.SetRegionData(layer, 4, 4, glyph_region_size, glyph_region_size, glyphCoverage);
                renderer.BeginFrame(new Vector2(target_size));

                shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader shader = shaders.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
                target = renderer.CreateFrameBuffer();
                target.Size = new Vector2(target_size);

                target.Bind();
                renderer.PushViewport(new RectangleI(0, 0, target_size, target_size));
                renderer.PushDepthInfo(new DepthInfo(false, false));
                renderer.Clear(new ClearInfo(Color4.Black));
                renderer.SetBlend(BlendingParameters.None);
                shader.Bind();
                renderer.SetActiveBatch(renderer.GlyphArrayBatch);

                renderer.DrawGlyphArrayQuad(renderer.GlyphArrayBatch, glyph, glyph.Layer,
                    new Quad(0, 0, target_size, target_size),
                    ColourInfo.SingleColour(Color4.White), Vector2.Zero);

                shader.Unbind();
                renderer.SetActiveBatch(renderer.DefaultQuadBatch);
                renderer.PopDepthInfo();
                renderer.PopViewport();
                target.Unbind();
                renderer.FinishFrame();
                renderer.WaitForGpu();

                using RgbaImage? image = ((IRenderer)renderer).ExtractFrameBufferData(target);
                Assert.That(image, Is.Not.Null);

                Rgba32 sample = image![target_size / 2, target_size / 2];
                Assert.That(sample, Is.EqualTo(new Rgba32(255, 255, 255, coverage)));
            }
            finally
            {
                shaders?.Dispose();
                target?.Dispose();
                glyphTexture?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [Test]
        public void TestTextureWithoutResourcesSkipsPipelineCreation()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            VeldridGlyphTextureArray? textureArray = null;
            ShaderManager? shaders = null;

            try
            {
                if (!tryInitialiseRenderer(renderer, requireGlyphArraySupport: false))
                    return;

                renderer.BeginFrame(new Vector2(target_size));
                textureArray = new VeldridGlyphTextureArray(renderer, glyph_size, glyph_size, layer_count);
                var texture = new Texture(textureArray, WrapMode.None, WrapMode.None);
                using var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders");
                shaders = new ShaderManager(renderer, resources);

                IShader shader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
                var pipelineCount = GlobalStatistics.Get<int>(nameof(VeldridRenderer), "Total pipelines created");
                int previousPipelineCount = pipelineCount.Value;

                shader.Bind();
                renderer.DrawQuad(texture, new Quad(0, 0, target_size, target_size), ColourInfo.SingleColour(Color4.White));
                shader.Unbind();
                renderer.FinishFrame();
                renderer.WaitUntilIdle();

                Assert.That(pipelineCount.Value, Is.EqualTo(previousPipelineCount), "A draw with a missing texture resource must be skipped before pipeline creation.");
            }
            finally
            {
                textureArray?.Dispose();
                shaders?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [TestCase(10)]
        [TestCase(21)]
        [TestCase(42)]
        public void TestOutlineGlyphAlphaMatchesLegacyTextureRendering(float font_size)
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

                var legacyGlyph = (TexturedCharacterGlyph)fontStore.GetForSpriteText("Roboto-Regular", 'a', useGlyphTextureArray: false)!;
                var arrayGlyph = (TexturedCharacterGlyph)fontStore.GetForSpriteText("Roboto-Regular", 'a', useGlyphTextureArray: true)!;
                var arrayRegion = (GlyphAtlasRegion)arrayGlyph.Texture;

                var variation = outlineFont.DecodeFontVariation(new FontVariation { NamedInstance = "Roboto-Regular" });
                uint glyphIndex = outlineFont.GetGlyphIndex('a');
                using TextureUpload rgbaGlyph = outlineFont.RasterizeGlyph(glyphIndex, variation)!;
                using GlyphCoverageUpload coverageGlyph = outlineFont.RasterizeGlyphCoverage(glyphIndex, variation)!;
                Assert.That(coverageGlyph.Width, Is.EqualTo(rgbaGlyph.Width));
                Assert.That(coverageGlyph.Height, Is.EqualTo(rgbaGlyph.Height));

                for (int i = 0; i < coverageGlyph.Data.Length; i++)
                    Assert.That(coverageGlyph.Data[i], Is.EqualTo(rgbaGlyph.Data[i].A), $"Raster alpha differs at glyph pixel {i}.");

                float width = legacyGlyph.Width * font_size;
                float height = legacyGlyph.Height * font_size;
                var inflation = new Vector2(1 / width, 1 / height);
                var legacyQuad = new Quad(8, 20, width + 2, height + 2);
                var arrayQuad = new Quad(target_size * 0.5f + 8, 20, width + 2, height + 2);

                renderer.BeginFrame(new Vector2(target_size));
                target = renderer.CreateFrameBuffer();
                target.Size = new Vector2(target_size);
                target.Bind();
                renderer.PushViewport(new RectangleI(0, 0, target_size, target_size));
                renderer.PushDepthInfo(new DepthInfo(false, false));
                renderer.Clear(new ClearInfo(Color4.Black));
                renderer.SetBlend(BlendingParameters.None);

                shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader textureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
                textureShader.Bind();
                renderer.DrawQuad(legacyGlyph.Texture, legacyQuad, ColourInfo.SingleColour(Color4.White), inflationPercentage: inflation);
                textureShader.Unbind();

                IShader glyphArrayShader = shaders.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
                glyphArrayShader.Bind();
                renderer.SetActiveBatch(renderer.GlyphArrayBatch);
                renderer.DrawGlyphArrayQuad(renderer.GlyphArrayBatch, arrayRegion, arrayRegion.Layer,
                    arrayQuad, ColourInfo.SingleColour(Color4.White), inflation);
                glyphArrayShader.Unbind();

                renderer.SetActiveBatch(renderer.DefaultQuadBatch);
                renderer.PopDepthInfo();
                renderer.PopViewport();
                target.Unbind();
                renderer.FinishFrame();
                renderer.WaitUntilIdle();

                using RgbaImage? image = renderer.ExtractFrameBufferData(target);
                Assert.That(image, Is.Not.Null);

                for (int y = 0; y < target_size; y++)
                {
                    for (int x = 0; x < target_size / 2; x++)
                    {
                        Rgba32 legacyPixel = image![x, y];
                        Rgba32 arrayPixel = image[x + target_size / 2, y];
                        Assert.That(arrayPixel.A, Is.EqualTo(legacyPixel.A), $"Ten-pixel glyph coverage mismatch at ({x}, {y}): legacy={legacyPixel.A}, array={arrayPixel.A}.");
                    }
                }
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

        [Test]
        public void TestOutlineGlyphPoolUsesMultipleLayersWithinCapacity()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            var stores = new List<OutlineGlyphStore>();
            var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
            var font = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
            var fontStore = new FontStore(renderer, useAtlas: false);

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                fontStore.EnableGlyphTextureArrayForVisualTest();
                font.LoadAsync().GetAwaiter().GetResult();

                const int alias_count = 16;
                const string glyphs = "!\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";

                for (int i = 0; i < alias_count; i++)
                {
                    var store = new OutlineGlyphStore(font, nameOverride: $"GlyphPool{i:D2}");
                    stores.Add(store);
                    fontStore.AddTextureSource(store);
                }

                stores[^1].LoadFontAsync().GetAwaiter().GetResult();

                int glyphCount = 0;
                int highestLayer = -1;

                foreach (OutlineGlyphStore store in stores)
                {
                    foreach (char character in glyphs)
                    {
                        var glyph = fontStore.GetForSpriteText(store.FontName, character, useGlyphTextureArray: true) as TexturedCharacterGlyph;
                        Assert.That(glyph, Is.Not.Null);
                        Assert.That(glyph!.Texture, Is.TypeOf<GlyphAtlasRegion>());

                        using GlyphCoverageUpload? coverage = store.GetCoverage(character);
                        Assert.That(coverage, Is.Not.Null);

                        using TextureUpload rgba = store.Get($@"{store.FontName}/{(int)character:x4}");
                        Assert.That(coverage!.Width, Is.EqualTo(rgba.Width));
                        Assert.That(coverage.Height, Is.EqualTo(rgba.Height));

                        ReadOnlySpan<Rgba32> rgbaPixels = rgba.Data;
                        for (int i = 0; i < rgbaPixels.Length; i++)
                            Assert.That(coverage.Data[i], Is.EqualTo(rgbaPixels[i].A), $"Coverage differs for {store.FontName}/{character} at pixel {i}.");

                        highestLayer = Math.Max(highestLayer, ((GlyphAtlasRegion)glyph.Texture).Layer);
                        glyphCount++;
                    }
                }

                Assert.That(glyphCount, Is.EqualTo(alias_count * glyphs.Length));
                Assert.That(highestLayer, Is.GreaterThan(0), "The workload should cross at least one array layer.");
                Assert.That(fontStore.GlyphTextureArrayFallbackCount, Is.Zero, "The configured workload should fit the fixed layer capacity.");
            }
            finally
            {
                fontStore.Dispose();
                font.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [Test]
        public void TestBitmapGlyphStoreUsesArrayCoverage()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            GlyphStore? glyphStore = null;
            FontStore? fontStore = null;

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                fontStore = new FontStore(renderer, useAtlas: false);
                fontStore.EnableGlyphTextureArrayForVisualTest();

                var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(GlyphTextureArrayRenderingTest).Assembly), "Resources");
                glyphStore = new GlyphStore(resources, "Fonts/Roboto/Roboto-Regular");
                glyphStore.LoadFontAsync().GetAwaiter().GetResult();
                fontStore.AddTextureSource(glyphStore);

                var ordinaryGlyph = fontStore.GetForSpriteText(null, 'a', useGlyphTextureArray: false) as TexturedCharacterGlyph;
                var arrayGlyph = fontStore.GetForSpriteText(null, 'a', useGlyphTextureArray: true) as TexturedCharacterGlyph;

                Assert.That(ordinaryGlyph, Is.Not.Null);
                Assert.That(arrayGlyph, Is.Not.Null);
                Assert.That(arrayGlyph!.Texture, Is.TypeOf<GlyphAtlasRegion>());
                Assert.That(arrayGlyph.XOffset, Is.EqualTo(ordinaryGlyph!.XOffset));
                Assert.That(arrayGlyph.YOffset, Is.EqualTo(ordinaryGlyph.YOffset));
                Assert.That(arrayGlyph.XAdvance, Is.EqualTo(ordinaryGlyph.XAdvance));
                Assert.That(arrayGlyph.Baseline, Is.EqualTo(ordinaryGlyph.Baseline));

                using TextureUpload upload = glyphStore.Get("Roboto-Regular/a");
                Rgba32[] pixels = upload.Data.ToArray();
                Assert.That(Array.Exists(pixels, static pixel => pixel.A > 0 && pixel.R != pixel.G), Is.False);
                Assert.That(Array.Exists(pixels, static pixel => pixel.A == 0 && pixel.R != pixel.G), Is.True);
            }
            finally
            {
                fontStore?.Dispose();
                glyphStore?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [Test]
        public void TestColourBitmapGlyphStoreUsesLegacyTexture()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            NamespacedResourceStore<byte[]>? resources = null;
            TintedGlyphStore? glyphStore = null;
            FontStore? fontStore = null;
            ShaderManager? shaders = null;
            IFrameBuffer? target = null;

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                fontStore = new FontStore(renderer, useAtlas: false);
                fontStore.EnableGlyphTextureArrayForVisualTest();

                resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(GlyphTextureArrayRenderingTest).Assembly), "Resources");
                glyphStore = new TintedGlyphStore(resources, "Fonts/Roboto/Roboto-Regular");
                glyphStore.LoadFontAsync().GetAwaiter().GetResult();
                fontStore.AddTextureSource(glyphStore);

                var glyph = fontStore.GetForSpriteText(null, 'a', useGlyphTextureArray: true) as TexturedCharacterGlyph;

                Assert.That(glyph, Is.Not.Null);
                Assert.That(glyph!.Texture, Is.TypeOf<Texture>());

                renderer.BeginFrame(new Vector2(target_size));
                target = renderer.CreateFrameBuffer();
                target.Size = new Vector2(target_size);
                target.Bind();
                renderer.PushViewport(new RectangleI(0, 0, target_size, target_size));
                renderer.PushDepthInfo(new DepthInfo(false, false));
                renderer.Clear(new ClearInfo(Color4.Black));
                renderer.SetBlend(BlendingParameters.None);

                shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader shader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
                shader.Bind();
                renderer.DrawQuad(glyph.Texture, new Quad(0, 0, target_size, target_size), ColourInfo.SingleColour(Color4.White));
                shader.Unbind();

                renderer.PopDepthInfo();
                renderer.PopViewport();
                target.Unbind();
                renderer.FinishFrame();
                renderer.WaitForGpu();

                using RgbaImage? image = renderer.ExtractFrameBufferData(target);
                Assert.That(image, Is.Not.Null);

                bool renderedTint = false;

                for (int y = 0; y < target_size && !renderedTint; y++)
                {
                    for (int x = 0; x < target_size; x++)
                    {
                        Rgba32 pixel = image![x, y];

                        if (pixel.A > 0 && pixel.R > pixel.G && pixel.R > pixel.B)
                        {
                            renderedTint = true;
                            break;
                        }
                    }
                }

                Assert.That(renderedTint, Is.True, "A glyph routed through the Legacy texture path should preserve its non-grayscale RGB tint.");
            }
            finally
            {
                target?.Dispose();
                shaders?.Dispose();
                fontStore?.Dispose();
                glyphStore?.Dispose();
                resources?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [Test]
        public void TestReleasedGlyphRegionsAreReusedWithoutOverwritingLiveGlyphs()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            GlyphTexturePool? glyphPool = null;
            TextureUpload? smallUpload = null;
            TextureUpload? largeUpload = null;

            try
            {
                if (!tryInitialiseRenderer(renderer))
                    return;

                glyphPool = GlyphTexturePool.CreateForTesting(renderer, 32, 1);
                smallUpload = new TextureUpload(new RgbaImage(glyph_size / 2, glyph_size / 2, new Rgba32(255, 255, 255)));
                largeUpload = new TextureUpload(new RgbaImage(24, 24, new Rgba32(255, 255, 255)));

                var glyphs = new List<GlyphRegionReference>();
                for (int i = 0; i < 4; i++)
                    glyphs.Add(addGlyphReference(glyphPool, smallUpload));

                Assert.That(glyphPool.TryAdd(smallUpload, out _), Is.False, "A live glyph region must not be reused.");
                Assert.That(glyphs[0].HoldsGlyph, Is.True);
                Assert.That(isGlyphAlive(glyphs[0]), Is.True);

                foreach (GlyphRegionReference glyph in glyphs)
                    glyph.Release();

                collectFullGarbage();

                foreach (GlyphRegionReference glyph in glyphs)
                    Assert.That(isGlyphAlive(glyph), Is.False);

                glyphPool.ReclaimUnusedRegions();

                Assert.That(glyphPool.TryAdd(largeUpload, out _), Is.True, "Adjacent released regions should merge for a larger glyph.");

                int fallbackCount = glyphPool.FallbackCount;
                Assert.That(glyphPool.TryAdd(largeUpload, out GlyphAtlasRegion? fallbackGlyph), Is.False, "A full glyph array must report that the glyph needs the legacy path.");
                Assert.That(fallbackGlyph, Is.Null);
                Assert.That(glyphPool.FallbackCount, Is.EqualTo(fallbackCount + 1));
            }
            finally
            {
                smallUpload?.Dispose();
                largeUpload?.Dispose();
                glyphPool?.Dispose();

                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static GlyphRegionReference addGlyphReference(GlyphTexturePool glyphPool, TextureUpload upload)
        {
            Assert.That(glyphPool.TryAdd(upload, out GlyphAtlasRegion? glyph), Is.True);
            return new GlyphRegionReference(glyph!);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool isGlyphAlive(GlyphRegionReference glyphReference)
            => glyphReference.WeakRegion.TryGetTarget(out _);

        private static bool tryInitialiseRenderer(VeldridRenderer renderer, bool requireGlyphArraySupport = true)
        {
            try
            {
                renderer.InitialiseOffline(target_size, target_size);

                if (requireGlyphArraySupport && !GlyphTexturePool.SupportsArrayRendering(renderer))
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

        private static void collectFullGarbage()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private sealed class TintedGlyphStore : GlyphStore
        {
            public TintedGlyphStore(ResourceStore<byte[]> store, string assetName)
                : base(store, assetName)
            {
            }

            protected override TextureUpload GetPageImage(int page)
            {
                using TextureUpload original = base.GetPageImage(page);
                var tintedImage = new RgbaImage(original.Width, original.Height);

                for (int y = 0; y < original.Height; y++)
                {
                    ReadOnlySpan<Rgba32> sourceRow = original.Data.Slice(y * original.Width, original.Width);
                    Span<Rgba32> targetRow = tintedImage.GetPixelRowSpan(y);

                    for (int x = 0; x < original.Width; x++)
                        targetRow[x] = new Rgba32(byte.MaxValue, 0, 0, sourceRow[x].A);
                }

                return new TextureUpload(tintedImage);
            }
        }

        private sealed class GlyphRegionReference
        {
            private GlyphAtlasRegion? region;

            public bool HoldsGlyph => region != null;

            public WeakReference<GlyphAtlasRegion> WeakRegion { get; }

            public GlyphRegionReference(GlyphAtlasRegion region)
            {
                this.region = region;
                WeakRegion = new WeakReference<GlyphAtlasRegion>(region);
            }

            public void Release() => region = null;
        }
    }
}
