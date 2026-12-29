// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;
using NUnit.Framework;
using osu.Framework.Development;
using osu.Framework.Graphics.Veldrid;
using Veldrid;
using Veldrid.SPIRV;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridComputeBufferDependencyVulkanTest
    {
        [Test]
        [Explicit("Requires a Vulkan-capable graphics device.")]
        public void TestChainedComputeBufferWritesAreVisibleToFollowingDispatches()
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

                var device = renderer.Device;
                var factory = device.ResourceFactory;
                Assert.That(device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));
                TestContext.WriteLine($"Vulkan device: {device.DeviceName}, validation layers: {Environment.GetEnvironmentVariable("VK_INSTANCE_LAYERS") ?? "none"}");

                const int size = 16;
                const int buffer_count = 4;
                const uint buffer_size = sizeof(uint) * size;

                using var layout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                    new ResourceLayoutElementDescription("CopySrc", ResourceKind.StructuredBufferReadOnly, ShaderStages.Compute),
                    new ResourceLayoutElementDescription("CopyDst", ResourceKind.StructuredBufferReadWrite, ShaderStages.Compute)));

                const string compute_shader_source = @"#version 450
layout(local_size_x = 1) in;
layout(set = 0, binding = 0, std430) readonly buffer CopySrc { uint values[]; } copySrc;
layout(set = 0, binding = 1, std430) buffer CopyDst { uint values[]; } copyDst;
void main()
{
    uint index = gl_GlobalInvocationID.x;
    copyDst.values[index] = copySrc.values[index];
}";

                byte[] computeShaderBytes = SpirvCompilation.CompileGlslToSpirv(compute_shader_source, null, ShaderStages.Compute, new GlslCompileOptions(true)).SpirvBytes;
                using var shader = factory.CreateShader(new ShaderDescription(ShaderStages.Compute, computeShaderBytes, "main"));
                using var pipeline = factory.CreateComputePipeline(new ComputePipelineDescription(shader, new[] { layout }, 1, 1, 1));

                var buffers = new DeviceBuffer?[buffer_count];
                var resourceSets = new ResourceSet?[buffer_count - 1];
                using var staging = factory.CreateBuffer(new BufferDescription(buffer_size, BufferUsage.Staging));

                try
                {
                    for (int i = 0; i < buffer_count; i++)
                    {
                        DeviceBuffer buffer = factory.CreateBuffer(new BufferDescription(buffer_size, BufferUsage.StructuredBufferReadWrite, sizeof(uint)));
                        buffers[i] = buffer;
                        buffer.Name = $"Compute dependency buffer {i}";

                        uint[] initialValues = new uint[size];
                        Array.Fill(initialValues, (uint)(i + 1));
                        device.UpdateBuffer(buffer, 0, initialValues);
                    }

                    device.WaitForIdle();

                    for (int i = 0; i < buffer_count - 1; i++)
                        resourceSets[i] = factory.CreateResourceSet(new ResourceSetDescription(layout, buffers[i]!, buffers[i + 1]!));

                    using var commands = factory.CreateCommandList();
                    commands.Begin();
                    commands.SetPipeline(pipeline);

                    for (int i = 0; i < buffer_count - 1; i++)
                    {
                        commands.SetComputeResourceSet(0, resourceSets[i]!);
                        commands.Dispatch(size, 1, 1);
                    }

                    commands.End();
                    device.SubmitCommands(commands);

                    using var readbackCommands = factory.CreateCommandList();
                    readbackCommands.Begin();
                    readbackCommands.CopyBuffer(buffers[buffer_count - 1]!, 0, staging, 0, buffer_size);
                    readbackCommands.End();
                    device.SubmitCommands(readbackCommands);
                    device.WaitForIdle();

                    MappedResource mapped = device.Map(staging, MapMode.Read);

                    try
                    {
                        for (int i = 0; i < size; i++)
                            Assert.That(Marshal.ReadInt32(mapped.Data, i * sizeof(uint)), Is.EqualTo(1), $"Buffer element {i} did not contain data from the first dispatch.");
                    }
                    finally
                    {
                        device.Unmap(staging);
                    }
                }
                finally
                {
                    foreach (ResourceSet? resourceSet in resourceSets)
                        resourceSet?.Dispose();

                    foreach (DeviceBuffer? buffer in buffers)
                        buffer?.Dispose();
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
