// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Development;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.Graphics.Veldrid.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osuTK;
using osuTK.Graphics;
using Veldrid;
using StencilOperation = osu.Framework.Graphics.Rendering.StencilOperation;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridStencilVulkanTest
    {
        private const int size = 64;

        [Test]
        [TestCase(GraphicsBackend.Vulkan, TestName = "TestStencilAttachmentRestrictsRendering(Vulkan)")]
        [TestCase(GraphicsBackend.Direct3D11, TestName = "TestStencilAttachmentRestrictsRendering(D3D11)")]
        [Explicit("Requires a supported offline graphics device.")]
        public void TestStencilAttachmentRestrictsRendering(GraphicsBackend backend)
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;
            var renderer = new VeldridRenderer();
            bool offlineInitialised = false;
            bool frameStarted = false;

            try
            {
                try
                {
                    renderer.InitialiseOffline(size, size, depth: true, backend: backend, debug: false);
                    offlineInitialised = true;
                }
                catch (System.Exception exception)
                {
                    Assert.Ignore($"Offline {backend} device unavailable: {exception.Message}");
                    return;
                }

                bool supportsD32S8 = renderer.Device.GetPixelFormatSupport(PixelFormat.D32FloatS8UInt, TextureType.Texture2D, TextureUsage.DepthStencil);
                bool supportsD24S8 = renderer.Device.GetPixelFormatSupport(PixelFormat.D24UNormS8UInt, TextureType.Texture2D, TextureUsage.DepthStencil);
                GraphicsSurfaceType surfaceType = backend == GraphicsBackend.Vulkan ? GraphicsSurfaceType.Vulkan : GraphicsSurfaceType.Direct3D11;
                PixelFormat swapchainDepthFormat = VeldridDevice.GetSwapchainDepthFormat(surfaceType);
                TestContext.WriteLine($"Backend={backend}, D32S8={supportsD32S8}, D24S8={supportsD24S8}, swapchainDepthFormat={swapchainDepthFormat}");

                if (backend == GraphicsBackend.Vulkan && !supportsD32S8 && !supportsD24S8)
                    Assert.Ignore($"The {backend} device has no supported stencil-capable depth format.");

                using var shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                var shader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);

                renderer.BeginFrame(new Vector2(size));
                frameStarted = true;
                renderer.PushViewport(new RectangleI(0, 0, size, size));
                renderer.PushDepthInfo(new DepthInfo(false, false));
                renderer.Clear(new ClearInfo(Color4.Black));
                shader.Bind();

                renderer.PushStencilInfo(new StencilInfo(testFunction: BufferTestFunction.Always, testValue: 255, passed: StencilOperation.Replace));
                renderer.SetBlend(new BlendingParameters
                {
                    Source = BlendingType.Zero,
                    Destination = BlendingType.One,
                    SourceAlpha = BlendingType.Zero,
                    DestinationAlpha = BlendingType.One,
                });
                renderer.DrawQuad(renderer.WhitePixel, new Quad(16, 16, 32, 32), ColourInfo.SingleColour(Color4.White));
                renderer.PopStencilInfo();

                renderer.SetBlend(BlendingParameters.None);
                renderer.PushStencilInfo(new StencilInfo(testFunction: BufferTestFunction.Equal, testValue: 255, mask: 255, passed: StencilOperation.Keep));
                renderer.DrawQuad(renderer.WhitePixel, new Quad(0, 0, size, size), ColourInfo.SingleColour(Color4.Green));
                renderer.PopStencilInfo();

                shader.Unbind();
                renderer.PopDepthInfo();
                renderer.PopViewport();
                renderer.FinishFrame();
                renderer.WaitUntilIdle();

                using RgbaImage image = ((IRenderer)renderer).TakeScreenshot();
                Rgba32 interior = image.PixelSpan[24 * size + 24];
                Rgba32 exterior = image.PixelSpan[4 * size + 4];
                TestContext.WriteLine($"Stencil test pixels: interior={interior.R},{interior.G},{interior.B},{interior.A}, exterior={exterior.R},{exterior.G},{exterior.B},{exterior.A}");
                Assert.That(interior, Is.EqualTo(new Rgba32(0, 128, 0, 255)), "Stencil-passing pixels were not drawn.");
                Assert.That(exterior, Is.EqualTo(new Rgba32(0, 0, 0, 255)), "Pixels outside the stencil region were drawn.");
            }
            finally
            {
                if (offlineInitialised)
                {
                    if (frameStarted)
                    {
                        ((IRenderer)renderer).DefaultQuadBatch.Dispose();

                        if (renderer.WhitePixel.NativeTexture is VeldridTexture nativeTexture)
                            nativeTexture.Dispose();
                    }

                    renderer.DisposeOffline();
                }

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }
    }
}
