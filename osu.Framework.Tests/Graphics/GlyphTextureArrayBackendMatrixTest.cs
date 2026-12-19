// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using NUnit.Framework;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Deferred;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.Platform;
using osuTK;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class GlyphTextureArrayBackendMatrixTest
    {
        private const int offline_size = 64;

        [TestCase(typeof(VeldridRenderer), TestName = "{m}(Veldrid immediate)")]
        [TestCase(typeof(DeferredRenderer), TestName = "{m}(Deferred)")]
        public void GlyphArrayPool_uploads_one_glyph(Type rendererType)
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            IRenderer renderer = (IRenderer)Activator.CreateInstance(rendererType)!;
            GlyphTexturePool? pool = null;
            TextureUpload? upload = null;

            try
            {
                if (!tryInitialiseOffline(renderer))
                    return;

                if (!GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph))
                {
                    Assert.Ignore($"R8 glyph arrays are not enabled for {renderer.GetType().Name} on this machine.");
                    return;
                }

                pool = GlyphTexturePool.CreateForTesting(renderer, 128);
                upload = new TextureUpload(new RgbaImage(8, 8, new Rgba32(255, 255, 255, 200)));

                Assert.That(pool.TryAdd(upload, out GlyphAtlasRegion? glyph), Is.True);
                Assert.That(pool.GlyphCount, Is.EqualTo(1));

                IGlyphTextureArray array = (IGlyphTextureArray)glyph!.ArrayTexture.NativeTexture;
                Renderer rendererImplementation = (Renderer)renderer;
                renderer.BeginFrame(new Vector2(offline_size));

                Assert.That(rendererImplementation.BindTextureWithoutSampling(array), Is.True);
                Assert.That(array.SampledSinceLastUpload, Is.False);
                rendererImplementation.UnbindTexture();

                renderer.FinishFrame();

                if (renderer is VeldridRenderer veldrid)
                    veldrid.WaitForGpu();
                else if (renderer is DeferredRenderer deferred)
                    deferred.VeldridDevice.WaitForGpu();

                Assert.That(array.SampledSinceLastUpload, Is.False);

                array.MarkSampled(renderer.FrameIndex);
                array.ClearSampledFrame();
                Assert.That(array.SampledSinceLastUpload, Is.True);

                Assert.That(array.TrySetRegionDataOwned(0, 24, 24, 8, 8, new byte[8 * 8]), Is.True);
                Assert.That(array.PrepareForUpload(), Is.True);
                Assert.That(array.TrySetRegionDataOwned(0, 40, 24, 8, 8, new byte[8 * 8]), Is.True, "A page keeps accepting regions after an upload is queued.");

                renderer.BeginFrame(new Vector2(offline_size));
                renderer.FinishFrame();

                if (renderer is VeldridRenderer immediate)
                    immediate.WaitForGpu();
                else if (renderer is DeferredRenderer deferredRenderer)
                    deferredRenderer.VeldridDevice.WaitForGpu();

                Assert.That(array.SampledSinceLastUpload, Is.False);
            }
            finally
            {
                upload?.Dispose();
                pool?.Dispose();

                disposeOffline(renderer);

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [TestCase(typeof(VeldridRenderer), TestName = "{m}(Veldrid immediate)")]
        [TestCase(typeof(DeferredRenderer), TestName = "{m}(Deferred)")]
        public void GlyphArrayPool_rejects_glyph_when_layer_capacity_reached(Type rendererType)
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            IRenderer renderer = (IRenderer)Activator.CreateInstance(rendererType)!;
            GlyphTexturePool? pool = null;
            TextureUpload? first = null;
            TextureUpload? second = null;
            TextureUpload? third = null;

            try
            {
                if (!tryInitialiseOffline(renderer))
                    return;

                if (!GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph))
                {
                    Assert.Ignore($"R8 glyph arrays are not enabled for {renderer.GetType().Name} on this machine.");
                    return;
                }

                const int layer_count = 2;
                pool = GlyphTexturePool.CreateForTesting(renderer, 128, layer_count);
                first = new TextureUpload(new RgbaImage(8, 8, new Rgba32(255, 255, 255, 200)));
                second = new TextureUpload(new RgbaImage(8, 8, new Rgba32(255, 255, 255, 180)));
                third = new TextureUpload(new RgbaImage(8, 8, new Rgba32(255, 255, 255, 160)));

                Assert.That(pool.TryAdd(first, out _), Is.True);
                Assert.That(pool.TryAdd(second, out _), Is.True);
                Assert.That(pool.TryAdd(third, out _), Is.False);
                Assert.That(pool.GlyphCount, Is.EqualTo(layer_count));
            }
            finally
            {
                third?.Dispose();
                second?.Dispose();
                first?.Dispose();
                pool?.Dispose();

                disposeOffline(renderer);

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [Test]
        public void Policy_automatic_matches_r8_on_supported_d3d11_backends()
        {
            foreach (IRenderer renderer in new IRenderer[] { new VeldridRenderer(), new DeferredRenderer() })
            {
                if (!tryInitialiseOffline(renderer))
                    continue;

                try
                {
                    bool automatic = GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.Automatic);
                    bool r8 = GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph);

                    bool d3d11 = renderer switch
                    {
                        VeldridRenderer { SurfaceType: GraphicsSurfaceType.Direct3D11 } => true,
                        DeferredRenderer deferred => deferred.VeldridDevice.SurfaceType == GraphicsSurfaceType.Direct3D11,
                        _ => false,
                    };

                    if (d3d11)
                        Assert.That(automatic, Is.EqualTo(r8), $"{renderer.GetType().Name} should treat Automatic and R8Glyph the same.");
                }
                finally
                {
                    disposeOffline(renderer);
                }
            }
        }

        private static bool tryInitialiseOffline(IRenderer renderer)
        {
            try
            {
                switch (renderer)
                {
                    case VeldridRenderer veldrid:
                        veldrid.InitialiseOffline(offline_size, offline_size);
                        return true;

                    case DeferredRenderer deferred:
                        deferred.InitialiseOffline(offline_size, offline_size);
                        return true;

                    default:
                        Assert.Ignore($"Offline initialisation is not implemented for {renderer.GetType().Name}.");
                        return false;
                }
            }
            catch (Exception exception)
            {
                Assert.Ignore($"No immediate graphics device is available for {renderer.GetType().Name}: {exception.Message}");
                return false;
            }
        }

        private static void disposeOffline(IRenderer renderer)
        {
            if (!renderer.IsInitialised)
                return;

            switch (renderer)
            {
                case VeldridRenderer veldrid:
                    veldrid.DisposeOffline();
                    break;

                case DeferredRenderer deferred:
                    deferred.DisposeOffline();
                    break;
            }
        }
    }
}
