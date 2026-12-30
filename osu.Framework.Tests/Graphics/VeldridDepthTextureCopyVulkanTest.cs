// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Runtime.InteropServices;
using NUnit.Framework;
using osu.Framework.Development;
using osu.Framework.Graphics.Veldrid;
using Veldrid;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridDepthTextureCopyVulkanTest
    {
        private const uint texture_size = 4;

        [Test]
        [TestCase(PixelFormat.R32Float, TestName = "TestDepthTextureCopy(D32)")]
        [TestCase(PixelFormat.D32FloatS8UInt, TestName = "TestDepthTextureCopy(D32S8)")]
        [Explicit("Requires a Vulkan-capable graphics device.")]
        public void TestDepthTextureCopy(PixelFormat format)
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();

            try
            {
                renderer.InitialiseOffline(texture_size, texture_size, depth: false, backend: GraphicsBackend.Vulkan, debug: false);
                Assert.That(renderer.Device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));

                if (!renderer.Device.GetPixelFormatSupport(format, TextureType.Texture2D, TextureUsage.DepthStencil))
                    Assert.Ignore($"The Vulkan device does not support {format} depth textures.");

                using Texture source = renderer.Factory.CreateTexture(TextureDescription.Texture2D(
                    texture_size,
                    texture_size,
                    1,
                    1,
                    format,
                    TextureUsage.DepthStencil));
                using Texture destination = renderer.Factory.CreateTexture(TextureDescription.Texture2D(
                    texture_size,
                    texture_size,
                    1,
                    1,
                    format,
                    TextureUsage.DepthStencil));
                using Framebuffer sourceFramebuffer = renderer.Factory.CreateFramebuffer(new FramebufferDescription(source));
                using Framebuffer destinationFramebuffer = renderer.Factory.CreateFramebuffer(new FramebufferDescription(destination));
                using Texture staging = renderer.Factory.CreateTexture(TextureDescription.Texture2D(
                    texture_size,
                    texture_size,
                    1,
                    1,
                    PixelFormat.R32Float,
                    TextureUsage.Staging));

                using (CommandList clearCommands = renderer.Factory.CreateCommandList())
                {
                    clearCommands.Begin();
                    clearCommands.SetFramebuffer(sourceFramebuffer);
                    clearCommands.ClearDepthStencil(0.25f);
                    clearCommands.SetFramebuffer(destinationFramebuffer);
                    clearCommands.ClearDepthStencil(0.75f);
                    clearCommands.End();
                    renderer.Device.SubmitCommands(clearCommands);
                }

                renderer.Device.WaitForIdle();

                using (CommandList copyCommands = renderer.Factory.CreateCommandList())
                {
                    copyCommands.Begin();
                    copyCommands.CopyTexture(
                        source,
                        0, 0, 0,
                        0,
                        0,
                        destination,
                        0, 0, 0,
                        0,
                        0,
                        texture_size, texture_size, 1,
                        1);
                    copyCommands.CopyTexture(
                        destination,
                        0, 0, 0,
                        0,
                        0,
                        staging,
                        0, 0, 0,
                        0,
                        0,
                        texture_size, texture_size, 1,
                        1);
                    copyCommands.End();
                    renderer.Device.SubmitCommands(copyCommands);
                }

                renderer.Device.WaitForIdle();

                MappedResource mapped = renderer.Device.Map(staging, MapMode.Read);

                try
                {
                    float value = Marshal.PtrToStructure<float>(mapped.Data);
                    Assert.That(value, Is.EqualTo(0.25f).Within(0.0001f));
                }
                finally
                {
                    renderer.Device.Unmap(staging);
                }
            }
            finally
            {
                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }
    }
}
