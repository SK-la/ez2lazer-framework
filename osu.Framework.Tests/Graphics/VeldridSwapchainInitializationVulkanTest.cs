// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Veldrid;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridSwapchainInitializationVulkanTest
    {
        private const int swapchain_size = 64;
        private const uint ws_visible = 0x10000000;
        private const uint ws_popup = 0x80000000;

        [Test]
        [Explicit("Requires a Windows Vulkan implementation and graphics surface.")]
        public void TestSwapchainImagesAreAcquiredBeforeUseAndPresented()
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

            GraphicsDevice? device = null;

            try
            {
                Assert.That(window, Is.Not.EqualTo(IntPtr.Zero), $"CreateWindowEx failed with error {Marshal.GetLastWin32Error()}.");

                var options = new GraphicsDeviceOptions(debug: false, swapchainDepthFormat: null, syncToVerticalBlank: false);
                var swapchainDescription = new SwapchainDescription(
                    SwapchainSource.CreateWin32(window, GetModuleHandle(null)),
                    swapchain_size,
                    swapchain_size,
                    null,
                    false);

                device = GraphicsDevice.CreateVulkan(options, swapchainDescription);

                Assert.That(device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));
                device.MainSwapchain.Resize(swapchain_size, swapchain_size);

                for (int i = 0; i < 6; i++)
                    device.SwapBuffers();

                device.MainSwapchain.Resize(swapchain_size, swapchain_size);

                for (int i = 0; i < 6; i++)
                    device.SwapBuffers();
            }
            finally
            {
                device?.Dispose();

                if (window != IntPtr.Zero)
                    DestroyWindow(window);
            }
        }

        [Test]
        [Explicit("Requires a Windows Vulkan implementation and graphics surface.")]
        public void TestPresentedSwapchainImageCanBeReadBack()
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

            GraphicsDevice? device = null;

            try
            {
                Assert.That(window, Is.Not.EqualTo(IntPtr.Zero), $"CreateWindowEx failed with error {Marshal.GetLastWin32Error()}.");

                var options = new GraphicsDeviceOptions(debug: true, swapchainDepthFormat: null, syncToVerticalBlank: false);
                var swapchainDescription = new SwapchainDescription(
                    SwapchainSource.CreateWin32(window, GetModuleHandle(null)),
                    swapchain_size,
                    swapchain_size,
                    null,
                    false);

                device = GraphicsDevice.CreateVulkan(options, swapchainDescription);
                Texture colorTarget = device.MainSwapchain.Framebuffer.ColorTargets[0].Target;
                using Texture readback = device.ResourceFactory.CreateTexture(TextureDescription.Texture2D(
                    colorTarget.Width,
                    colorTarget.Height,
                    1,
                    1,
                    colorTarget.Format,
                    TextureUsage.Staging));
                using CommandList commands = device.ResourceFactory.CreateCommandList();

                for (int i = 0; i < 6; i++)
                {
                    commands.Begin();
                    commands.SetFramebuffer(device.MainSwapchain.Framebuffer);
                    commands.ClearColorTarget(0, new RgbaFloat(1, 0, 0, 1));
                    commands.End();
                    device.SubmitCommands(commands);
                    device.WaitForIdle();
                    device.SwapBuffers();
                }

                commands.Begin();
                commands.CopyTexture(device.MainSwapchain.Framebuffer.ColorTargets[0].Target, readback);
                commands.End();
                device.SubmitCommands(commands);
                device.WaitForIdle();

                MappedResourceView<BgraByte> pixels = device.Map<BgraByte>(readback, MapMode.Read);
                Assert.That(pixels[0, 0], Is.EqualTo(new BgraByte(0, 0, 255, 255)));
                device.Unmap(readback);
            }
            finally
            {
                device?.Dispose();

                if (window != IntPtr.Zero)
                    DestroyWindow(window);
            }
        }

        [Test]
        [Explicit("Requires a Windows Vulkan implementation and graphics surface.")]
        [CancelAfter(10000)]
        public void TestSetFramebufferInSecondCommandListPreservesSwapchainImage()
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

            GraphicsDevice? device = null;

            try
            {
                Assert.That(window, Is.Not.EqualTo(IntPtr.Zero), $"CreateWindowEx failed with error {Marshal.GetLastWin32Error()}.");

                var options = new GraphicsDeviceOptions(debug: false, swapchainDepthFormat: null, syncToVerticalBlank: false);
                var swapchainDescription = new SwapchainDescription(
                    SwapchainSource.CreateWin32(window, GetModuleHandle(null)),
                    swapchain_size,
                    swapchain_size,
                    null,
                    false);

                device = GraphicsDevice.CreateVulkan(options, swapchainDescription);
                Texture colorTarget = device.MainSwapchain.Framebuffer.ColorTargets[0].Target;
                using Texture readback = device.ResourceFactory.CreateTexture(TextureDescription.Texture2D(
                    colorTarget.Width,
                    colorTarget.Height,
                    1,
                    1,
                    colorTarget.Format,
                    TextureUsage.Staging));
                using CommandList clearCommands = device.ResourceFactory.CreateCommandList();
                using CommandList setFramebufferCommands = device.ResourceFactory.CreateCommandList();
                using CommandList readbackCommands = device.ResourceFactory.CreateCommandList();

                clearCommands.Begin();
                clearCommands.SetFramebuffer(device.MainSwapchain.Framebuffer);
                clearCommands.ClearColorTarget(0, new RgbaFloat(1, 0, 0, 1));
                clearCommands.End();
                device.SubmitCommands(clearCommands);
                device.WaitForIdle();

                setFramebufferCommands.Begin();
                setFramebufferCommands.SetFramebuffer(device.MainSwapchain.Framebuffer);
                setFramebufferCommands.End();
                device.SubmitCommands(setFramebufferCommands);
                device.WaitForIdle();

                readbackCommands.Begin();
                readbackCommands.CopyTexture(device.MainSwapchain.Framebuffer.ColorTargets[0].Target, readback);
                readbackCommands.End();
                device.SubmitCommands(readbackCommands);
                device.WaitForIdle();

                MappedResourceView<BgraByte> pixels = device.Map<BgraByte>(readback, MapMode.Read);
                Assert.That(pixels[0, 0], Is.EqualTo(new BgraByte(0, 0, 255, 255)));
                device.Unmap(readback);
            }
            finally
            {
                device?.Dispose();

                if (window != IntPtr.Zero)
                    DestroyWindow(window);
            }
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
