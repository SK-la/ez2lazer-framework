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
    public class VeldridDynamicOffsetBatchVulkanTest
    {
        [Test]
        [Explicit("Requires a Vulkan-capable graphics device.")]
        public void TestNonContiguousDynamicResourceSetsUseTheirOwnOffsets()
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

                if (!device.GetPixelFormatSupport(PixelFormat.R32UInt, TextureType.Texture2D, TextureUsage.Storage))
                    Assert.Ignore($"The Vulkan device does not support {PixelFormat.R32UInt} storage textures.");

                uint dynamicOffset = Math.Max(device.StructuredBufferMinOffsetAlignment, 4u);
                uint secondDynamicOffset = checked(dynamicOffset * 2);
                uint dynamicBufferSize = checked(secondDynamicOffset + 4);
                const uint uniform_buffer_size = 16;

                using var passLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                    new ResourceLayoutElementDescription("PassData", ResourceKind.UniformBuffer, ShaderStages.Compute)));
                using var transformLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                    new ResourceLayoutElementDescription("TransformData", ResourceKind.StructuredBufferReadOnly, ShaderStages.Compute, ResourceLayoutElementOptions.DynamicBinding)));
                using var materialLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                    new ResourceLayoutElementDescription("MaterialData", ResourceKind.UniformBuffer, ShaderStages.Compute)));
                using var instanceLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                    new ResourceLayoutElementDescription("InstanceData", ResourceKind.StructuredBufferReadOnly, ShaderStages.Compute, ResourceLayoutElementOptions.DynamicBinding)));
                using var resultLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                    new ResourceLayoutElementDescription("FirstResult", ResourceKind.TextureReadWrite, ShaderStages.Compute),
                    new ResourceLayoutElementDescription("SecondResult", ResourceKind.TextureReadWrite, ShaderStages.Compute)));

                const string compute_shader_source = @"#version 450
layout(local_size_x = 1) in;
layout(set = 0, binding = 0, std140) uniform PassData { uint value; } passData;
layout(set = 1, binding = 0, std430) readonly buffer TransformData { uint value; } transformData;
layout(set = 2, binding = 0, std140) uniform MaterialData { uint value; } materialData;
layout(set = 3, binding = 0, std430) readonly buffer InstanceData { uint value; } instanceData;
layout(set = 4, binding = 0, r32ui) writeonly uniform uimage2D firstResult;
layout(set = 4, binding = 1, r32ui) writeonly uniform uimage2D secondResult;
void main()
{
    uint value = passData.value + transformData.value + materialData.value + instanceData.value;

    if (transformData.value == 3)
        imageStore(firstResult, ivec2(0), uvec4(value));
    else
        imageStore(secondResult, ivec2(0), uvec4(value));
}";

                byte[] computeShaderBytes = SpirvCompilation.CompileGlslToSpirv(compute_shader_source, null, ShaderStages.Compute, new GlslCompileOptions(true)).SpirvBytes;
                using var computeShader = factory.CreateShader(new ShaderDescription(ShaderStages.Compute, computeShaderBytes, "main"));
                using var pipeline = factory.CreateComputePipeline(new ComputePipelineDescription(
                    computeShader,
                    new[] { passLayout, transformLayout, materialLayout, instanceLayout, resultLayout },
                    1,
                    1,
                    1));

                using var passBuffer = factory.CreateBuffer(new BufferDescription(uniform_buffer_size, BufferUsage.UniformBuffer));
                using var transformBuffer = factory.CreateBuffer(new BufferDescription(dynamicBufferSize, BufferUsage.StructuredBufferReadOnly, 4));
                using var materialBuffer = factory.CreateBuffer(new BufferDescription(uniform_buffer_size, BufferUsage.UniformBuffer));
                using var instanceBuffer = factory.CreateBuffer(new BufferDescription(dynamicBufferSize, BufferUsage.StructuredBufferReadOnly, 4));
                using var firstResultTexture = factory.CreateTexture(TextureDescription.Texture2D(1, 1, 1, 1, PixelFormat.R32UInt, TextureUsage.Storage));
                using var secondResultTexture = factory.CreateTexture(TextureDescription.Texture2D(1, 1, 1, 1, PixelFormat.R32UInt, TextureUsage.Storage));
                using var stagingTexture = factory.CreateTexture(TextureDescription.Texture2D(1, 1, 1, 1, PixelFormat.R32UInt, TextureUsage.Staging));

                device.UpdateBuffer(passBuffer, 0, 1u);
                device.UpdateBuffer(transformBuffer, 0, 3u);
                device.UpdateBuffer(transformBuffer, dynamicOffset, 30u);
                device.UpdateBuffer(materialBuffer, 0, 2u);
                device.UpdateBuffer(instanceBuffer, 0, 4u);
                device.UpdateBuffer(instanceBuffer, dynamicOffset, 11u);
                device.UpdateBuffer(instanceBuffer, secondDynamicOffset, 40u);

                using var passSet = factory.CreateResourceSet(new ResourceSetDescription(passLayout, new DeviceBufferRange(passBuffer, 0, uniform_buffer_size)));
                using var transformSet = factory.CreateResourceSet(new ResourceSetDescription(transformLayout, new DeviceBufferRange(transformBuffer, 0, 4)));
                using var materialSet = factory.CreateResourceSet(new ResourceSetDescription(materialLayout, new DeviceBufferRange(materialBuffer, 0, uniform_buffer_size)));
                using var instanceSet = factory.CreateResourceSet(new ResourceSetDescription(instanceLayout, new DeviceBufferRange(instanceBuffer, 0, 4)));
                using var resultSet = factory.CreateResourceSet(new ResourceSetDescription(resultLayout, firstResultTexture, secondResultTexture));

                using var commands = factory.CreateCommandList();
                commands.Begin();
                commands.SetPipeline(pipeline);
                commands.SetComputeResourceSet(0, passSet);
                commands.SetComputeResourceSet(1, transformSet, new uint[] { 0 });
                commands.SetComputeResourceSet(2, materialSet);
                commands.SetComputeResourceSet(3, instanceSet, new uint[] { 0 });
                commands.SetComputeResourceSet(4, resultSet);
                commands.Dispatch(1, 1, 1);

                commands.SetComputeResourceSet(1, transformSet, new[] { dynamicOffset });
                commands.SetComputeResourceSet(3, instanceSet, new[] { secondDynamicOffset });
                commands.Dispatch(1, 1, 1);
                commands.CopyTexture(secondResultTexture, 0, 0, 0, 0, 0, stagingTexture, 0, 0, 0, 0, 0, 1, 1, 1, 1);
                commands.End();

                device.SubmitCommands(commands);
                device.WaitForIdle();

                MappedResource mapped = device.Map(stagingTexture, MapMode.Read);

                try
                {
                    Assert.That(Marshal.ReadInt32(mapped.Data), Is.EqualTo(73));
                }
                finally
                {
                    device.Unmap(stagingTexture);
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
