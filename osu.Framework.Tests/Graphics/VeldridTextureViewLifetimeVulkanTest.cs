// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using NUnit.Framework;
using osu.Framework.Development;
using osu.Framework.Graphics.Veldrid;
using Veldrid;
using Veldrid.SPIRV;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridTextureViewLifetimeVulkanTest
    {
        [Test]
        [CancelAfter(10000)]
        [Explicit("Requires a Vulkan-capable graphics device.")]
        public void TestTextureViewSurvivesUntilSubmittedCommandCompletes()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();

            try
            {
                try
                {
                    renderer.InitialiseOffline(16, 16, depth: false, backend: GraphicsBackend.Vulkan, debug: false);
                }
                catch (Exception exception)
                {
                    Assert.Ignore($"Offline Vulkan device unavailable: {exception.Message}");
                    return;
                }

                GraphicsDevice device = renderer.Device;
                ResourceFactory factory = device.ResourceFactory;
                Assert.That(device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));
                TestContext.WriteLine($"Vulkan device: {device.DeviceName}, validation layers: {Environment.GetEnvironmentVariable("VK_INSTANCE_LAYERS") ?? "none"}");

                using ResourceLayout layout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                    new ResourceLayoutElementDescription("Source", ResourceKind.TextureReadWrite, ShaderStages.Compute),
                    new ResourceLayoutElementDescription("Destination", ResourceKind.TextureReadWrite, ShaderStages.Compute)));

                const string compute_shader_source = @"#version 450
layout(local_size_x = 1) in;
layout(set = 0, binding = 0, rgba8) readonly uniform image2D sourceImage;
layout(set = 0, binding = 1, rgba8) writeonly uniform image2D destinationImage;
void main()
{
    imageStore(destinationImage, ivec2(0), imageLoad(sourceImage, ivec2(0)));
}";

                byte[] computeShaderBytes = SpirvCompilation.CompileGlslToSpirv(compute_shader_source, null, ShaderStages.Compute, new GlslCompileOptions(true)).SpirvBytes;
                using Shader shader = factory.CreateShader(new ShaderDescription(ShaderStages.Compute, computeShaderBytes, "main"));
                using Pipeline pipeline = factory.CreateComputePipeline(new ComputePipelineDescription(shader, new[] { layout }, 1, 1, 1));
                using Texture sourceTexture = factory.CreateTexture(TextureDescription.Texture2D(1, 1, 1, 1, PixelFormat.R8G8B8A8UNorm, TextureUsage.Storage));
                using Texture destinationTexture = factory.CreateTexture(TextureDescription.Texture2D(1, 1, 1, 1, PixelFormat.R8G8B8A8UNorm, TextureUsage.Storage));
                using CommandList commands = factory.CreateCommandList();

                device.UpdateTexture(sourceTexture, new byte[] { 255, 0, 0, 255 }, 0, 0, 0, 1, 1, 1, 0, 0);
                device.WaitForIdle();

                TextureView? sourceView = factory.CreateTextureView(sourceTexture);

                try
                {
                    using ResourceSet resourceSet = factory.CreateResourceSet(new ResourceSetDescription(layout, sourceView, destinationTexture));

                    commands.Begin();
                    commands.SetPipeline(pipeline);
                    commands.SetComputeResourceSet(0, resourceSet);
                    commands.Dispatch(1, 1, 1);
                    commands.End();

                    sourceView.Dispose();
                    sourceView = null;

                    device.SubmitCommands(commands);
                    device.WaitForIdle();
                }
                finally
                {
                    sourceView?.Dispose();
                }

                TextureView abandonedView = factory.CreateTextureView(sourceTexture);
                ResourceSet abandonedSet = factory.CreateResourceSet(new ResourceSetDescription(layout, abandonedView, destinationTexture));
                CommandList abandonedCommands = factory.CreateCommandList();
                bool abandonedCommandsDisposed = false;

                try
                {
                    abandonedCommands.Begin();
                    abandonedCommands.SetPipeline(pipeline);
                    abandonedCommands.SetComputeResourceSet(0, abandonedSet);
                    abandonedCommands.Dispatch(1, 1, 1);
                    abandonedCommands.End();

                    abandonedView.Dispose();
                    abandonedSet.Dispose();
                    Assert.That(abandonedView.IsDisposed, Is.False);
                    Assert.That(abandonedSet.IsDisposed, Is.False);

                    abandonedCommands.Dispose();
                    abandonedCommandsDisposed = true;
                    Assert.That(abandonedView.IsDisposed, Is.True);
                    Assert.That(abandonedSet.IsDisposed, Is.True);
                }
                finally
                {
                    if (!abandonedCommandsDisposed)
                        abandonedCommands.Dispose();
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
