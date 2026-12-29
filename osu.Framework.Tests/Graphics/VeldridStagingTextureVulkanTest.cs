// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Development;
using osu.Framework.Graphics.Veldrid;
using Veldrid;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridStagingTextureVulkanTest
    {
        private const uint texture_size = 16;

        [Test]
        [Explicit("Requires a Vulkan-capable graphics device.")]
        public void TestMultisampledStagingTexturesAreRejected()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();

            try
            {
                renderer.InitialiseOffline(texture_size, texture_size, depth: false, backend: GraphicsBackend.Vulkan, debug: false);

                Assert.That(renderer.Device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));

                TextureDescription description = TextureDescription.Texture2D(
                    texture_size,
                    texture_size,
                    1,
                    1,
                    PixelFormat.R8G8B8A8UNorm,
                    TextureUsage.Staging,
                    TextureSampleCount.Count4);

                Assert.Throws<VeldridException>(() => renderer.Factory.CreateTexture(description));
                Assert.Throws<VeldridException>(() => renderer.Factory.CreateTexture(0, description));

                description.SampleCount = TextureSampleCount.Count1;

                using Texture stagingTexture = renderer.Factory.CreateTexture(description);
                Assert.That(stagingTexture.SampleCount, Is.EqualTo(TextureSampleCount.Count1));
            }
            finally
            {
                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        [Test]
        [Explicit("Requires a Vulkan-capable graphics device.")]
        public void TestCopiesBetweenStagingAndMultisampledTexturesAreRejected()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();

            try
            {
                renderer.InitialiseOffline(texture_size, texture_size, depth: false, backend: GraphicsBackend.Vulkan, debug: false);

                Assert.That(renderer.Device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));

                const PixelFormat format = PixelFormat.R8G8B8A8UNorm;
                TextureSampleCount sampleCount = renderer.Device.GetSampleCountLimit(format, depthFormat: false);

                if (sampleCount == TextureSampleCount.Count1)
                    Assert.Ignore("The Vulkan device does not support multisampling for the test format.");

                using Texture stagingTexture = renderer.Factory.CreateTexture(TextureDescription.Texture2D(
                    texture_size,
                    texture_size,
                    1,
                    1,
                    format,
                    TextureUsage.Staging));

                using Texture multisampledTexture = renderer.Factory.CreateTexture(TextureDescription.Texture2D(
                    texture_size,
                    texture_size,
                    1,
                    1,
                    format,
                    TextureUsage.RenderTarget | TextureUsage.Sampled,
                    sampleCount));

                using CommandList commands = renderer.Factory.CreateCommandList();
                commands.Begin();

                try
                {
                    Assert.Throws<VeldridException>(() => commands.CopyTexture(
                        stagingTexture,
                        0, 0, 0,
                        0,
                        0,
                        multisampledTexture,
                        0, 0, 0,
                        0,
                        0,
                        texture_size, texture_size, 1,
                        1));

                    Assert.Throws<VeldridException>(() => commands.CopyTexture(
                        multisampledTexture,
                        0, 0, 0,
                        0,
                        0,
                        stagingTexture,
                        0, 0, 0,
                        0,
                        0,
                        texture_size, texture_size, 1,
                        1));
                }
                finally
                {
                    commands.End();
                    renderer.Device.WaitForIdle();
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
