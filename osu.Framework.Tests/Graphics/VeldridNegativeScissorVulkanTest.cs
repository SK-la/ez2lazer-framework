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
    public class VeldridNegativeScissorVulkanTest
    {
        private const uint target_size = 16;

        [Test]
        [Explicit("Requires a Vulkan-capable graphics device. Validation is enabled when the Khronos layer is available.")]
        public void TestScissorRectClipsNegativeOffsets()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;
            var renderer = new VeldridRenderer();

            try
            {
                renderer.InitialiseOffline(target_size, target_size, depth: false, backend: GraphicsBackend.Vulkan, debug: true);
                Assert.That(renderer.Device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));

                const string vertex_shader_source = @"#version 450
void main()
{
    vec2 positions[3] = vec2[](vec2(-1, -1), vec2(3, -1), vec2(-1, 3));
    gl_Position = vec4(positions[gl_VertexIndex], 0, 1);
}";

                const string fragment_shader_source = @"#version 450
layout(location = 0) out vec4 fsout_Color;

void main()
{
    fsout_Color = vec4(1, 0, 0, 1);
}";

                using Shader vertexShader = renderer.Factory.CreateShader(new ShaderDescription(
                    ShaderStages.Vertex,
                    SpirvCompilation.CompileGlslToSpirv(vertex_shader_source, null, ShaderStages.Vertex, new GlslCompileOptions(true)).SpirvBytes,
                    "main"));
                using Shader fragmentShader = renderer.Factory.CreateShader(new ShaderDescription(
                    ShaderStages.Fragment,
                    SpirvCompilation.CompileGlslToSpirv(fragment_shader_source, null, ShaderStages.Fragment, new GlslCompileOptions(true)).SpirvBytes,
                    "main"));
                using Texture colorTarget = renderer.Factory.CreateTexture(TextureDescription.Texture2D(
                    target_size,
                    target_size,
                    1,
                    1,
                    PixelFormat.R8G8B8A8UNorm,
                    TextureUsage.RenderTarget));
                using Framebuffer framebuffer = renderer.Factory.CreateFramebuffer(new FramebufferDescription(null, colorTarget));
                using Texture staging = renderer.Factory.CreateTexture(TextureDescription.Texture2D(
                    target_size,
                    target_size,
                    1,
                    1,
                    PixelFormat.R8G8B8A8UNorm,
                    TextureUsage.Staging));

                RasterizerStateDescription rasterizerState = RasterizerStateDescription.CULL_NONE;
                rasterizerState.ScissorTestEnabled = true;

                using Pipeline pipeline = renderer.Factory.CreateGraphicsPipeline(new GraphicsPipelineDescription
                {
                    BlendState = BlendStateDescription.SINGLE_OVERRIDE_BLEND,
                    DepthStencilState = DepthStencilStateDescription.DISABLED,
                    RasterizerState = rasterizerState,
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new ShaderSetDescription(Array.Empty<VertexLayoutDescription>(), new[] { vertexShader, fragmentShader }),
                    ResourceLayouts = Array.Empty<ResourceLayout>(),
                    Outputs = framebuffer.OutputDescription,
                });

                using CommandList commands = renderer.Factory.CreateCommandList();
                commands.Begin();
                commands.SetFramebuffer(framebuffer);
                commands.ClearColorTarget(0, new RgbaFloat(0, 0, 0, 1));
                commands.SetPipeline(pipeline);
                commands.SetScissorRect(0, unchecked((uint)-4), unchecked((uint)-2), 8, 6);
                commands.Draw(3, 1, 0, 0);
                commands.SetScissorRect(0, unchecked((uint)-8), 6, 4, 4);
                commands.Draw(3, 1, 0, 0);
                commands.SetScissorRect(0, unchecked((uint)-1), 10, uint.MaxValue, uint.MaxValue);
                commands.Draw(3, 1, 0, 0);
                commands.End();
                renderer.Device.SubmitCommands(commands);
                renderer.Device.WaitForIdle();

                using (CommandList copyCommands = renderer.Factory.CreateCommandList())
                {
                    copyCommands.Begin();
                    copyCommands.CopyTexture(colorTarget, staging);
                    copyCommands.End();
                    renderer.Device.SubmitCommands(copyCommands);
                    renderer.Device.WaitForIdle();
                }

                MappedResource mapped = renderer.Device.Map(staging, MapMode.Read);

                try
                {
                    assertPixel(mapped, 1, 1, 255, 0, 0, 255);
                    assertPixel(mapped, 4, 1, 0, 0, 0, 255);
                    assertPixel(mapped, 1, 4, 0, 0, 0, 255);
                    assertPixel(mapped, 1, 7, 0, 0, 0, 255);
                    assertPixel(mapped, 1, 12, 255, 0, 0, 255);
                    assertPixel(mapped, 12, 12, 255, 0, 0, 255);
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

        private static void assertPixel(MappedResource mapped, int x, int y, byte red, byte green, byte blue, byte alpha)
        {
            int offset = checked(y * (int)mapped.RowPitch + x * 4);
            Assert.That(Marshal.ReadByte(mapped.Data, offset), Is.EqualTo(red), $"Red channel at ({x}, {y}).");
            Assert.That(Marshal.ReadByte(mapped.Data, offset + 1), Is.EqualTo(green), $"Green channel at ({x}, {y}).");
            Assert.That(Marshal.ReadByte(mapped.Data, offset + 2), Is.EqualTo(blue), $"Blue channel at ({x}, {y}).");
            Assert.That(Marshal.ReadByte(mapped.Data, offset + 3), Is.EqualTo(alpha), $"Alpha channel at ({x}, {y}).");
        }
    }
}
