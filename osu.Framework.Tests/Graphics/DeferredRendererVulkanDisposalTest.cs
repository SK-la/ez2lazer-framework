// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Development;
using osu.Framework.Graphics.Rendering.Deferred;
using osu.Framework.Graphics.Rendering.Vertices;
using osuTK;
using osuTK.Graphics;
using Veldrid;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class DeferredRendererVulkanDisposalTest
    {
        [Test]
        [Explicit("Requires a Vulkan graphics device.")]
        public void Offline_renderer_teardown_releases_context_buffers()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new DeferredRenderer();

            try
            {
                renderer.InitialiseOffline(64, 64, depth: false, backend: GraphicsBackend.Vulkan, debug: false);
                Assert.That(renderer.VeldridDevice.Device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));
                renderer.BeginFrame(new Vector2(64));
                renderer.Context.UniformBufferManager.Write(renderer.Context.AllocateObject(new Vector4(1, 2, 3, 4)));
                renderer.Context.VertexManager.Write<Vertex2D>(renderer.Context.AllocateObject(new Vertex2D
                {
                    Position = Vector2.One,
                    Colour = Color4.White,
                }));
                renderer.FinishFrame();
                renderer.VeldridDevice.WaitForGpu();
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
