// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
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
        public void TestGlyphArrayFollowsRendererCapability()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                bool expectedEnabled = GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.Automatic);

                using var firstFontStore = new FontStore(renderer, useAtlas: false);
                Assert.That(firstFontStore.UsesGlyphTextureArray, Is.EqualTo(expectedEnabled));

                using var secondFontStore = new FontStore(renderer, useAtlas: false);
                Assert.That(secondFontStore.UsesGlyphTextureArray, Is.EqualTo(expectedEnabled));
            }, requireGlyphArraySupport: false);
        }

        [Test]
        public void TestGlyphRenderingModeCanBeChangedAtRuntime()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var fontStore = new FontStore(renderer, useAtlas: false);
                var mode = new Bindable<GlyphRenderingMode>();
                fontStore.SetGlyphRenderingMode(mode);

                bool automaticEnabled = GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.Automatic);
                bool r8Enabled = GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph);

                mode.Value = GlyphRenderingMode.RGBAGlyph;
                Assert.That(fontStore.UsesGlyphTextureArray, Is.False);

                mode.Value = GlyphRenderingMode.R8Glyph;
                Assert.That(fontStore.UsesGlyphTextureArray, Is.EqualTo(r8Enabled));

                mode.Value = GlyphRenderingMode.Automatic;
                Assert.That(fontStore.UsesGlyphTextureArray, Is.EqualTo(automaticEnabled));
            });
        }

        [TestCase(0u, byte.MaxValue)]
        [TestCase(0u, (byte)127)]
        [TestCase(1u, (byte)0)]
        public void TestGlyphArrayLayerSample(uint layer, byte coverage)
        {
            byte[] glyphCoverage = new byte[glyph_region_size * glyph_region_size];
            Array.Fill(glyphCoverage, coverage);

            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var glyphTexture = (VeldridGlyphTextureArray)((IGlyphTextureArrayRenderer)renderer).CreateGlyphTextureArray(glyph_size, glyph_size, layer_count);
                var glyphAtlas = new Texture(glyphTexture, WrapMode.None, WrapMode.None);
                var glyph = new GlyphAtlasRegion(glyphAtlas, new RectangleI(4, 4, glyph_region_size, glyph_region_size), (int)layer);
                glyphTexture.SetRegionData(layer, 4, 4, glyph_region_size, glyph_region_size, glyphCoverage);
                renderer.BeginFrame(new Vector2(target_size));

                using var shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader shader = shaders.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
                using var target = renderer.CreateFrameBuffer();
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
                Assert.That(sample, Is.EqualTo(new Rgba32(255, 255, 255, coverage)),
                    $"Glyph array sample mismatch on {renderer.SurfaceType} for layer {layer} and coverage {coverage}: got RGBA({sample.R}, {sample.G}, {sample.B}, {sample.A}).");
            });
        }

        [Test]
        public void TestTextureWithoutResourcesSkipsPipelineCreation()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                renderer.BeginFrame(new Vector2(target_size));
                using var textureArray = new VeldridGlyphTextureArray(renderer, glyph_size, glyph_size, layer_count);
                var texture = new Texture(textureArray, WrapMode.None, WrapMode.None);
                using var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders");
                using var shaders = new ShaderManager(renderer, resources);

                IShader shader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
                var pipelineCount = GlobalStatistics.Get<int>(nameof(VeldridRenderer), "Total pipelines created");
                int previousPipelineCount = pipelineCount.Value;

                shader.Bind();
                renderer.DrawQuad(texture, new Quad(0, 0, target_size, target_size), ColourInfo.SingleColour(Color4.White));
                shader.Unbind();
                renderer.FinishFrame();
                renderer.WaitUntilIdle();

                Assert.That(pipelineCount.Value, Is.EqualTo(previousPipelineCount), "A draw with a missing texture resource must be skipped before pipeline creation.");
            }, requireGlyphArraySupport: false);
        }

        [TestCase(10)]
        [TestCase(21)]
        [TestCase(42)]
        public void TestOutlineGlyphAlphaMatchesLegacyTextureRendering(float fontSize)
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                if (renderer.SurfaceType == osu.Framework.Platform.GraphicsSurfaceType.Metal)
                    Assert.Ignore("Legacy texture alpha parity is not asserted on Metal.");

                using var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
                using var outlineFont = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
                using var glyphStore = new OutlineGlyphStore(outlineFont, "Roboto-Regular", "Roboto-Regular");
                using var fontStore = new FontStore(renderer, useAtlas: true);
                fontStore.EnableGlyphTextureArrayForVisualTest();
                fontStore.AddTextureSource(glyphStore);
                glyphStore.LoadFontAsync().GetAwaiter().GetResult();

                var legacyGlyph = (TexturedCharacterGlyph)fontStore.GetForSpriteText("Roboto-Regular", 'a', useGlyphTextureArray: false)!;
                var arrayGlyph = (TexturedCharacterGlyph)fontStore.GetForSpriteText("Roboto-Regular", 'a', useGlyphTextureArray: true)!;
                var arrayRegion = (GlyphAtlasRegion)arrayGlyph.Texture;
                legacyGlyph.Texture.BypassTextureUploadQueueing = true;

                var variation = outlineFont.DecodeFontVariation(new FontVariation { NamedInstance = "Roboto-Regular" });
                uint glyphIndex = outlineFont.GetGlyphIndex('a');
                using TextureUpload rgbaGlyph = outlineFont.RasterizeGlyph(glyphIndex, variation)!;
                using GlyphCoverageUpload coverageGlyph = outlineFont.RasterizeGlyphCoverage(glyphIndex, variation)!;
                Assert.That(coverageGlyph.Width, Is.EqualTo(rgbaGlyph.Width));
                Assert.That(coverageGlyph.Height, Is.EqualTo(rgbaGlyph.Height));

                for (int i = 0; i < coverageGlyph.Data.Length; i++)
                    Assert.That(coverageGlyph.Data[i], Is.EqualTo(rgbaGlyph.Data[i].A), $"Raster alpha differs at glyph pixel {i}.");

                float width = legacyGlyph.Width * fontSize;
                float height = legacyGlyph.Height * fontSize;
                var inflation = new Vector2(1 / width, 1 / height);
                var legacyQuad = new Quad(8, 20, width + 2, height + 2);
                var arrayQuad = new Quad(target_size * 0.5f + 8, 20, width + 2, height + 2);

                renderer.BeginFrame(new Vector2(target_size));
                using var target = renderer.CreateFrameBuffer();
                target.Size = new Vector2(target_size);
                target.Bind();
                renderer.PushViewport(new RectangleI(0, 0, target_size, target_size));
                renderer.PushDepthInfo(new DepthInfo(false, false));
                renderer.Clear(new ClearInfo(Color4.Black));
                renderer.SetBlend(BlendingParameters.None);

                using var shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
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

                int mismatchedPixels = 0;

                for (int y = 0; y < target_size; y++)
                {
                    for (int x = 0; x < target_size / 2; x++)
                    {
                        Rgba32 legacyPixel = image![x, y];
                        Rgba32 arrayPixel = image[x + target_size / 2, y];

                        if (arrayPixel.A == legacyPixel.A)
                            continue;

                        Assert.That(Math.Abs(arrayPixel.A - legacyPixel.A), Is.LessThanOrEqualTo(1),
                            $"Ten-pixel glyph coverage mismatch on {renderer.SurfaceType} at ({x}, {y}): legacy={legacyPixel.A}, array={arrayPixel.A}.");
                        mismatchedPixels++;
                    }
                }

                Assert.That(mismatchedPixels, Is.LessThanOrEqualTo(4), $"Expected only a few rounding-difference pixels on {renderer.SurfaceType}.");
            });
        }

        [Test]
        public void TestOutlineGlyphPoolUsesMultipleLayersWithinCapacity()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                var stores = new List<OutlineGlyphStore>();
                using var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
                using var font = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
                using var fontStore = new FontStore(renderer, useAtlas: false);

                fontStore.EnableGlyphTextureArrayForVisualTest();
                font.LoadAsync().GetAwaiter().GetResult();

                const int alias_count = 16;
                const string glyphs = "!\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";

                try
                {
                    for (int i = 0; i < alias_count; i++)
                    {
                        var store = new OutlineGlyphStore(font, nameOverride: $"GlyphPool{i:D2}");
                        stores.Add(store);
                        fontStore.AddTextureSource(store);
                    }

                    stores[^1].LoadFontAsync().GetAwaiter().GetResult();

                    int glyphCount = 0;
                    var pages = new HashSet<Texture>();

                    foreach (OutlineGlyphStore store in stores)
                    {
                        foreach (char character in glyphs)
                        {
                            var glyph = fontStore.GetForSpriteText(store.FontName, character, useGlyphTextureArray: true) as TexturedCharacterGlyph;
                            Assert.That(glyph, Is.Not.Null);
                            Assert.That(glyph!.Texture, Is.TypeOf<GlyphAtlasRegion>());

                            pages.Add(((GlyphAtlasRegion)glyph.Texture).ArrayTexture);
                            glyphCount++;
                        }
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

                    Assert.That(glyphCount, Is.EqualTo(alias_count * glyphs.Length));
                    Assert.That(pages.Count, Is.GreaterThan(1), "The workload should cross at least one glyph page.");
                    Assert.That(fontStore.GlyphTextureArrayFallbackCount, Is.Zero, "The configured workload should fit the fixed page capacity.");
                }
                finally
                {
                    foreach (OutlineGlyphStore store in stores)
                        store.Dispose();
                }
            });
        }

        [Test]
        public void TestBitmapGlyphStoreUsesArrayCoverage()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var fontStore = new FontStore(renderer, useAtlas: false);
                fontStore.EnableGlyphTextureArrayForVisualTest();

                var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(GlyphTextureArrayRenderingTest).Assembly), "Resources");
                using var glyphStore = new GlyphStore(resources, "Fonts/Roboto/Roboto-Regular");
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
            });
        }

        [Test]
        public void TestColourBitmapGlyphStoreUsesLegacyTexture()
        {
            runWithInitialisedVeldridRenderer(renderer =>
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
                using var fontStore = new FontStore(renderer, useAtlas: false);
                fontStore.EnableGlyphTextureArrayForVisualTest();

                var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(GlyphTextureArrayRenderingTest).Assembly), "Resources");
                using var glyphStore = new TintedGlyphStore(resources, "Fonts/Roboto/Roboto-Regular");
                resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(GlyphTextureArrayRenderingTest).Assembly), "Resources");
                glyphStore = new TintedGlyphStore(resources, "Fonts/Roboto/Roboto-Regular");
                glyphStore.LoadFontAsync().GetAwaiter().GetResult();
                fontStore.AddTextureSource(glyphStore);

                var glyph = fontStore.GetForSpriteText(null, 'a', useGlyphTextureArray: true) as TexturedCharacterGlyph;

                Assert.That(glyph, Is.Not.Null);
                Assert.That(glyph!.Texture, Is.TypeOf<Texture>());
            });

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
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var glyphPool = GlyphTexturePool.CreateForTesting(renderer, 128, 1);
                using var smallUpload = new TextureUpload(new RgbaImage(glyph_size / 2, glyph_size / 2, new Rgba32(255, 255, 255)));
                using var largeUpload = new TextureUpload(new RgbaImage(24, 24, new Rgba32(255, 255, 255)));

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
            });
        }

        [Test]
        public void TestUploadedGlyphPageAcceptsMoreGlyphsUntilFull()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var glyphPool = GlyphTexturePool.CreateForTesting(renderer, 128, 1);
                using var upload = new TextureUpload(new RgbaImage(glyph_size / 2, glyph_size / 2, new Rgba32(255, 255, 255)));

                Assert.That(glyphPool.TryAdd(upload, out GlyphAtlasRegion? first), Is.True);

                renderer.BeginFrame(new Vector2(target_size));
                renderer.BindTexture(first!.ArrayTexture.NativeTexture);
                renderer.FinishFrame();

                Assert.That(glyphPool.TryPreparePageForGlyph(), Is.True);
                Assert.That(glyphPool.TryAdd(upload, out _), Is.True, "A sampled page with free space must keep accepting glyphs.");
                Assert.That(glyphPool.PageCount, Is.EqualTo(1));
                Assert.That(glyphPool.FallbackCount, Is.Zero);

                int added = 2;

                while (glyphPool.TryAdd(upload, out _))
                    added++;

                Assert.That(added, Is.GreaterThan(2));
                Assert.That(glyphPool.PageCount, Is.EqualTo(1));
                Assert.That(glyphPool.FallbackCount, Is.EqualTo(1));
                GC.KeepAlive(first);
            });
        }

        [Test]
        public void TestPartiallyReleasedGlyphRegionIsReusedOnTheSamePage()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var glyphPool = GlyphTexturePool.CreateForTesting(renderer, 128);
                using var upload = new TextureUpload(new RgbaImage(glyph_size / 2, glyph_size / 2, new Rgba32(255, 255, 255)));

                Assert.That(glyphPool.TryAdd(upload, out GlyphAtlasRegion? first), Is.True);
                Texture firstPage = first!.ArrayTexture;
                var held = new List<GlyphAtlasRegion?> { first };

                while (glyphPool.PageCount == 1)
                {
                    Assert.That(glyphPool.TryAdd(upload, out GlyphAtlasRegion? next), Is.True);
                    held.Add(next);
                }

                int pagesWhenFull = glyphPool.PageCount;
                held[0] = null;
                first = null;
                collectFullGarbage();
                glyphPool.ReclaimUnusedRegions();

                Assert.That(glyphPool.TryAdd(upload, out GlyphAtlasRegion? reused), Is.True);
                Assert.That(reused!.ArrayTexture, Is.SameAs(firstPage));
                Assert.That(glyphPool.PageCount, Is.EqualTo(pagesWhenFull));
                Assert.That(glyphPool.FallbackCount, Is.Zero);
                GC.KeepAlive(held);
            });
        }

        [Test]
        public void TestStreamingR8AllocatesPagesWithoutLegacyFallback()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var glyphStore = new CountingCoverageGlyphStore();
                using var fontStore = new FontStore(renderer, useAtlas: true);
                fontStore.SetGlyphRenderingMode(new Bindable<GlyphRenderingMode>(GlyphRenderingMode.R8Glyph));
                fontStore.AddTextureSource(glyphStore);
                int coverageRequestsBeforeGlyphBurst = glyphStore.CoverageRequests;

                var r8Glyphs = new List<ITexturedCharacterGlyph>();
                var pages = new HashSet<Texture>();
                const int glyph_count = 24;

                for (int i = 0; i < glyph_count; i++)
                {
                    ITexturedCharacterGlyph? glyph = fontStore.GetForSpriteText(glyphStore.FontName, 0x4e00 + i, useGlyphTextureArray: true);
                    Assert.That(glyph?.Texture, Is.TypeOf<GlyphAtlasRegion>());
                    r8Glyphs.Add(glyph!);
                    pages.Add(((GlyphAtlasRegion)glyph!.Texture).ArrayTexture);

                    renderer.BeginFrame(new Vector2(target_size));
                    renderer.BindTexture(((GlyphAtlasRegion)glyph.Texture).ArrayTexture.NativeTexture);
                    renderer.FinishFrame();
                }

                Assert.That(pages, Has.Count.EqualTo(1));
                Assert.That(fontStore.GlyphTextureArrayPageCount, Is.EqualTo(1));
                Assert.That(fontStore.GlyphTextureArrayFallbackCount, Is.Zero);
                Assert.That(glyphStore.CoverageRequests - coverageRequestsBeforeGlyphBurst, Is.GreaterThanOrEqualTo(glyph_count));
                Assert.That(glyphStore.TextureUploadRequests, Is.Zero);
                GC.KeepAlive(r8Glyphs);
            });
        }

        [Test]
        public void TestAutomaticModeFallsBackForGlyphTooLargeForR8Page()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                if (!GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.Automatic))
                {
                    Assert.Ignore("Automatic does not select the R8 pool on this backend.");
                    return;
                }

                using var glyphStore = new CountingCoverageGlyphStore(GlyphTexturePool.DEFAULT_PAGE_SIZE);
                using var fontStore = new FontStore(renderer, useAtlas: true);
                fontStore.AddTextureSource(glyphStore);

                ITexturedCharacterGlyph? glyph = fontStore.GetForSpriteText(glyphStore.FontName, 0x4e00, useGlyphTextureArray: true);

                Assert.That(glyph, Is.Not.Null);
                Assert.That(glyph!.Texture, Is.Not.TypeOf<GlyphAtlasRegion>());
                Assert.That(glyphStore.CoverageRequests, Is.EqualTo(1));
                Assert.That(glyphStore.TextureUploadRequests, Is.EqualTo(1));
                Assert.That(fontStore.GlyphTextureArrayFallbackCount, Is.EqualTo(1));
            });
        }

        [Test]
        public void TestExplicitR8ModeDoesNotFallBackForGlyphTooLargeForR8Page()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var glyphStore = new CountingCoverageGlyphStore(GlyphTexturePool.DEFAULT_PAGE_SIZE);
                using var fontStore = new FontStore(renderer, useAtlas: true);
                fontStore.SetGlyphRenderingMode(new Bindable<GlyphRenderingMode>(GlyphRenderingMode.R8Glyph));
                fontStore.AddTextureSource(glyphStore);

                assertGetForSpriteTextThrows<InvalidOperationException>(fontStore, glyphStore.FontName, 0x4e00, useGlyphTextureArray: true);

                Assert.That(glyphStore.CoverageRequests, Is.EqualTo(1));
                Assert.That(glyphStore.TextureUploadRequests, Is.Zero);
                Assert.That(fontStore.GlyphTextureArrayFallbackCount, Is.EqualTo(1));
            });
        }

        [Test]
        public void TestSwitchingToExplicitR8RejectsCachedLegacyGlyph()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var glyphStore = new CountingCoverageGlyphStore(GlyphTexturePool.DEFAULT_PAGE_SIZE);
                using var fontStore = new FontStore(renderer, useAtlas: true);
                var mode = new Bindable<GlyphRenderingMode>(GlyphRenderingMode.Automatic);
                fontStore.SetGlyphRenderingMode(mode);
                fontStore.AddTextureSource(glyphStore);

                ITexturedCharacterGlyph? automaticGlyph = fontStore.GetForSpriteText(glyphStore.FontName, 0x4e00, useGlyphTextureArray: true);
                Assert.That(automaticGlyph?.Texture, Is.Not.TypeOf<GlyphAtlasRegion>());
                Assert.That(glyphStore.TextureUploadRequests, Is.EqualTo(1));

                mode.Value = GlyphRenderingMode.R8Glyph;

                assertGetForSpriteTextThrows<InvalidOperationException>(fontStore, glyphStore.FontName, 0x4e00, useGlyphTextureArray: true);
                Assert.That(glyphStore.TextureUploadRequests, Is.EqualTo(1));
            });
        }

        [Test]
        public void TestExplicitR8ModeRendersColourGlyphThroughTextureFallback()
        {
            runWithInitialisedVeldridRenderer(renderer =>
            {
                using var fontStore = new FontStore(renderer, useAtlas: false);
                fontStore.SetGlyphRenderingMode(new Bindable<GlyphRenderingMode>(GlyphRenderingMode.R8Glyph));

                var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(GlyphTextureArrayRenderingTest).Assembly), "Resources");
                using var glyphStore = new TintedGlyphStore(resources, "Fonts/Roboto/Roboto-Regular");
                glyphStore.LoadFontAsync().GetAwaiter().GetResult();
                fontStore.AddTextureSource(glyphStore);

                var glyph = fontStore.GetForSpriteText(null, 'a', useGlyphTextureArray: true) as TexturedCharacterGlyph;

                Assert.That(glyph, Is.Not.Null);
                Assert.That(glyph!.Texture, Is.TypeOf<Texture>());
            });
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

        private static void runWithInitialisedVeldridRenderer(Action<VeldridRenderer> testBody, bool requireGlyphArraySupport = true)
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();

            try
            {
                if (!tryInitialiseRenderer(renderer, requireGlyphArraySupport))
                    return;

                testBody(renderer);
            }
            finally
            {
                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        private static void assertGetForSpriteTextThrows<TException>(FontStore fontStore, string? fontName, int codepoint, bool useGlyphTextureArray)
            where TException : Exception
        {
            try
            {
                _ = fontStore.GetForSpriteText(fontName, codepoint, useGlyphTextureArray: useGlyphTextureArray);
                Assert.Fail($"Expected {typeof(TException).Name}.");
            }
            catch (TException)
            {
            }
        }

        private static bool tryInitialiseRenderer(VeldridRenderer renderer, bool requireGlyphArraySupport = true)
        {
            try
            {
                renderer.InitialiseOffline(target_size, target_size);

                if (requireGlyphArraySupport && !GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph))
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

        private sealed class CountingCoverageGlyphStore : IGlyphStore, IResourceStore<TextureUpload>, IGlyphCoverageSource
        {
            private readonly int coverageWidth;

            public CountingCoverageGlyphStore(int coverageWidth = 1)
            {
                this.coverageWidth = coverageWidth;
            }

            public string FontName => "Streaming";
            public float? Baseline => 0;
            public int CoverageRequests { get; private set; }
            public int MetricRequests { get; private set; }
            public int TextureUploadRequests { get; private set; }

            public Task LoadFontAsync() => Task.CompletedTask;

            public bool HasGlyph(char c) => HasGlyph((int)c);

            public bool HasGlyph(int codepoint) => codepoint is >= 0x4e00 and < 0x4e20;

            public CharacterGlyph? Get(char character) => Get((int)character);

            public CharacterGlyph? Get(int codepoint)
            {
                if (!HasGlyph(codepoint))
                    return null;

                MetricRequests++;
                return new CharacterGlyph(codepoint, 0, 0, 1, 0, this);
            }

            public int GetKerning(char left, char right) => 0;

            public int GetKerning(int leftCodepoint, int rightCodepoint) => 0;

            public GlyphCoverageUpload GetCoverage(int codepoint)
            {
                CoverageRequests++;
                return new GlyphCoverageUpload(coverageWidth, 1, Enumerable.Repeat(byte.MaxValue, coverageWidth).ToArray());
            }

            TextureUpload IResourceStore<TextureUpload>.Get(string name)
            {
                TextureUploadRequests++;
                return new TextureUpload(new RgbaImage(1, 1, new Rgba32(255, 255, 255)));
            }

            Task<TextureUpload> IResourceStore<TextureUpload>.GetAsync(string name, CancellationToken cancellationToken)
                => Task.FromResult(((IResourceStore<TextureUpload>)this).Get(name));

            CharacterGlyph IResourceStore<CharacterGlyph>.Get(string name) => null!;

            Task<CharacterGlyph> IResourceStore<CharacterGlyph>.GetAsync(string name, CancellationToken cancellationToken)
                => Task.FromResult<CharacterGlyph>(null!);

            public Stream GetStream(string name) => null!;

            public IEnumerable<string> GetAvailableResources() => Array.Empty<string>();

            public void Dispose()
            {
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
