// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using NUnit.Framework;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.Platform;
using Veldrid;
using Veldrid.SPIRV;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridSwapchainStencilVulkanTest
    {
        private const int swapchain_size = 64;
        private const uint ws_visible = 0x10000000;
        private const uint ws_popup = 0x80000000;

        [Test]
        [Explicit("Requires a Windows Vulkan implementation and graphics surface.")]
        [CancelAfter(10000)]
        public void TestVulkanSwapchainHasStencilCapableDepthAttachment()
        {
            Assert.That(OperatingSystem.IsWindows(), Is.True);

            IntPtr window = CreateWindowEx(
                0,
                "STATIC",
                string.Empty,
                ws_visible | ws_popup,
                -32000,
                -32000,
                swapchain_size,
                swapchain_size,
                IntPtr.Zero,
                IntPtr.Zero,
                GetModuleHandle(null),
                IntPtr.Zero);

            VeldridDevice? device = null;

            try
            {
                Assert.That(window, Is.Not.EqualTo(IntPtr.Zero), $"CreateWindowEx failed with error {Marshal.GetLastWin32Error()}.");

                var surface = new HiddenVulkanSurface(window);
                PixelFormat expectedFormat = VeldridDevice.GetSwapchainDepthFormat(GraphicsSurfaceType.Vulkan);
                Assert.That(expectedFormat, Is.AnyOf(PixelFormat.D24UNormS8UInt, PixelFormat.D32FloatS8UInt));

                device = new VeldridDevice(surface);
                Framebuffer framebuffer = device.Device.MainSwapchain.Framebuffer;

                Assert.That(framebuffer.DepthTarget.HasValue, Is.True);
                Assert.That(framebuffer.DepthTarget!.Value.Target.Format, Is.EqualTo(expectedFormat));
            }
            finally
            {
                if (device != null)
                {
                    device.Device.WaitForIdle();
                    device.Device.Dispose();
                }

                if (window != IntPtr.Zero)
                    DestroyWindow(window);
            }
        }

        [Test]
        [Explicit("Requires a Windows Vulkan implementation and graphics surface.")]
        [CancelAfter(10000)]
        public void TestVulkanSwapchainStencilRestrictsRendering()
        {
            Assert.That(OperatingSystem.IsWindows(), Is.True);

            IntPtr window = CreateWindowEx(
                0,
                "STATIC",
                string.Empty,
                ws_visible | ws_popup,
                -32000,
                -32000,
                swapchain_size,
                swapchain_size,
                IntPtr.Zero,
                IntPtr.Zero,
                GetModuleHandle(null),
                IntPtr.Zero);

            VeldridDevice? device = null;
            Shader? vertexShader = null;
            Shader? fragmentShader = null;
            Pipeline? stencilWritePipeline = null;
            Pipeline? stencilTestPipeline = null;
            DeviceBuffer? vertexBuffer = null;
            DeviceBuffer? indexBuffer = null;
            Texture? readback = null;
            CommandList? commands = null;
            CommandList? readbackCommands = null;

            try
            {
                Assert.That(window, Is.Not.EqualTo(IntPtr.Zero), $"CreateWindowEx failed with error {Marshal.GetLastWin32Error()}.");

                device = new VeldridDevice(new HiddenVulkanSurface(window));
                GraphicsDevice graphicsDevice = device.Device;
                Framebuffer framebuffer = graphicsDevice.MainSwapchain.Framebuffer;
                Assert.That(framebuffer.DepthTarget.HasValue, Is.True);

                const string vertex_shader_source = @"#version 450
layout(location = 0) in vec2 Position;
layout(location = 1) in vec4 Color;
layout(location = 0) out vec4 fsin_Color;

void main()
{
    gl_Position = vec4(Position, 0, 1);
    fsin_Color = Color;
}";

                const string fragment_shader_source = @"#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 0) out vec4 fsout_Color;

void main()
{
    fsout_Color = fsin_Color;
}";

                vertexShader = graphicsDevice.ResourceFactory.CreateShader(new ShaderDescription(
                    ShaderStages.Vertex,
                    SpirvCompilation.CompileGlslToSpirv(vertex_shader_source, null, ShaderStages.Vertex, new GlslCompileOptions(true)).SpirvBytes,
                    "main"));
                fragmentShader = graphicsDevice.ResourceFactory.CreateShader(new ShaderDescription(
                    ShaderStages.Fragment,
                    SpirvCompilation.CompileGlslToSpirv(fragment_shader_source, null, ShaderStages.Fragment, new GlslCompileOptions(true)).SpirvBytes,
                    "main"));

                var vertexLayout = new VertexLayoutDescription(
                    new VertexElementDescription("Position", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                    new VertexElementDescription("Color", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
                var shaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { vertexShader, fragmentShader });
                var stencilWrite = new StencilBehaviorDescription(StencilOperation.Keep, StencilOperation.Replace, StencilOperation.Keep, ComparisonKind.Always);
                var stencilKeep = new StencilBehaviorDescription(StencilOperation.Keep, StencilOperation.Keep, StencilOperation.Keep, ComparisonKind.Equal);

                stencilWritePipeline = graphicsDevice.ResourceFactory.CreateGraphicsPipeline(new GraphicsPipelineDescription
                {
                    BlendState = new BlendStateDescription(new RgbaFloat(0, 0, 0, 0), new BlendAttachmentDescription
                    {
                        BlendEnabled = false,
                        ColorWriteMask = ColorWriteMask.None,
                    }),
                    DepthStencilState = new DepthStencilStateDescription(
                        false,
                        false,
                        ComparisonKind.Always,
                        true,
                        stencilWrite,
                        stencilWrite,
                        0xff,
                        0xff,
                        0xff),
                    RasterizerState = RasterizerStateDescription.CULL_NONE,
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = shaderSet,
                    ResourceLayouts = Array.Empty<ResourceLayout>(),
                    Outputs = framebuffer.OutputDescription,
                });

                stencilTestPipeline = graphicsDevice.ResourceFactory.CreateGraphicsPipeline(new GraphicsPipelineDescription
                {
                    BlendState = BlendStateDescription.SINGLE_OVERRIDE_BLEND,
                    DepthStencilState = new DepthStencilStateDescription(
                        false,
                        false,
                        ComparisonKind.Always,
                        true,
                        stencilKeep,
                        stencilKeep,
                        0xff,
                        0xff,
                        0xff),
                    RasterizerState = RasterizerStateDescription.CULL_NONE,
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = shaderSet,
                    ResourceLayouts = Array.Empty<ResourceLayout>(),
                    Outputs = framebuffer.OutputDescription,
                });

                var vertices = new[]
                {
                    new StencilVertex(-1, -1, 0, 1, 0, 1),
                    new StencilVertex(1, -1, 0, 1, 0, 1),
                    new StencilVertex(1, 1, 0, 1, 0, 1),
                    new StencilVertex(-1, 1, 0, 1, 0, 1),
                    new StencilVertex(-0.5f, -0.5f, 0, 1, 0, 1),
                    new StencilVertex(0.5f, -0.5f, 0, 1, 0, 1),
                    new StencilVertex(0.5f, 0.5f, 0, 1, 0, 1),
                    new StencilVertex(-0.5f, 0.5f, 0, 1, 0, 1),
                };
                ushort[] indices = { 4, 5, 6, 4, 6, 7, 0, 1, 2, 0, 2, 3 };
                vertexBuffer = graphicsDevice.ResourceFactory.CreateBuffer(new BufferDescription((uint)(Marshal.SizeOf<StencilVertex>() * vertices.Length), BufferUsage.VertexBuffer));
                indexBuffer = graphicsDevice.ResourceFactory.CreateBuffer(new BufferDescription((uint)(sizeof(ushort) * indices.Length), BufferUsage.IndexBuffer));
                graphicsDevice.UpdateBuffer(vertexBuffer, 0, vertices);
                graphicsDevice.UpdateBuffer(indexBuffer, 0, indices);

                Texture colorTarget = framebuffer.ColorTargets[0].Target;
                readback = graphicsDevice.ResourceFactory.CreateTexture(TextureDescription.Texture2D(
                    colorTarget.Width,
                    colorTarget.Height,
                    1,
                    1,
                    colorTarget.Format,
                    TextureUsage.Staging));
                commands = graphicsDevice.ResourceFactory.CreateCommandList();
                readbackCommands = graphicsDevice.ResourceFactory.CreateCommandList();

                commands.Begin();
                commands.SetFramebuffer(framebuffer);
                commands.ClearColorTarget(0, new RgbaFloat(0, 0, 0, 1));
                commands.ClearDepthStencil(1);
                commands.SetVertexBuffer(0, vertexBuffer);
                commands.SetIndexBuffer(indexBuffer, IndexFormat.UInt16);
                commands.SetPipeline(stencilWritePipeline);
                commands.DrawIndexed(6, 1, 0, 0, 0);
                commands.SetPipeline(stencilTestPipeline);
                commands.DrawIndexed(6, 1, 6, 0, 0);
                commands.End();
                graphicsDevice.SubmitCommands(commands);
                graphicsDevice.WaitForIdle();

                readbackCommands.Begin();
                readbackCommands.CopyTexture(colorTarget, readback);
                readbackCommands.End();
                graphicsDevice.SubmitCommands(readbackCommands);
                graphicsDevice.WaitForIdle();

                MappedResourceView<BgraByte> pixels = graphicsDevice.Map<BgraByte>(readback, MapMode.Read);
                try
                {
                    Assert.That(pixels[swapchain_size / 2, swapchain_size / 2], Is.EqualTo(new BgraByte(0, 255, 0, 255)), "Stencil-passing pixels were not drawn.");
                    Assert.That(pixels[4, 4], Is.EqualTo(new BgraByte(0, 0, 0, 255)), "Pixels outside the stencil region were drawn.");
                }
                finally
                {
                    graphicsDevice.Unmap(readback);
                }
            }
            finally
            {
                if (device != null)
                {
                    device.Device.WaitForIdle();
                    readbackCommands?.Dispose();
                    commands?.Dispose();
                    readback?.Dispose();
                    indexBuffer?.Dispose();
                    vertexBuffer?.Dispose();
                    stencilTestPipeline?.Dispose();
                    stencilWritePipeline?.Dispose();
                    fragmentShader?.Dispose();
                    vertexShader?.Dispose();
                    device.Device.Dispose();
                }

                if (window != IntPtr.Zero)
                    DestroyWindow(window);
            }
        }

        private sealed class HiddenVulkanSurface : IGraphicsSurface
        {
            public IntPtr WindowHandle { get; }

            public GraphicsSurfaceType Type => GraphicsSurfaceType.Vulkan;

            public HiddenVulkanSurface(IntPtr window)
                => WindowHandle = window;

            public void Initialise()
            {
            }

            public Size GetDrawableSize() => new Size(swapchain_size, swapchain_size);
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct StencilVertex
        {
            public readonly float X;
            public readonly float Y;
            public readonly float R;
            public readonly float G;
            public readonly float B;
            public readonly float A;

            public StencilVertex(float x, float y, float r, float g, float b, float a)
                => (X, Y, R, G, B, A) = (x, y, r, g, b, a);
        }

        private readonly struct BgraByte : IEquatable<BgraByte>
        {
            public readonly byte B;
            public readonly byte G;
            public readonly byte R;
            public readonly byte A;

            public BgraByte(byte b, byte g, byte r, byte a)
                => (B, G, R, A) = (b, g, r, a);

            public bool Equals(BgraByte other) => B == other.B && G == other.G && R == other.R && A == other.A;

            public override bool Equals(object? obj) => obj is BgraByte other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(B, G, R, A);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            uint extendedStyle,
            string className,
            string windowName,
            uint style,
            int x,
            int y,
            int width,
            int height,
            IntPtr parentWindow,
            IntPtr menu,
            IntPtr instance,
            IntPtr parameter);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr window);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? moduleName);
    }
}
