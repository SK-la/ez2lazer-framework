// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Threading;
using osu.Framework.Development;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Veldrid.Buffers;
using osu.Framework.Logging;
using osu.Framework.Platform;
using Veldrid;
using Veldrid.OpenGL;
using Veldrid.OpenGLBindings;

namespace osu.Framework.Graphics.Veldrid
{
    /// <summary>
    /// A Veldrid graphics device that provides support for device pipelines.
    /// </summary>
    internal class VeldridDevice
    {
        /// <summary>
        /// The platform graphics device.
        /// </summary>
        public GraphicsDevice Device { get; }

        /// <summary>
        /// The platform graphics resource factory.
        /// </summary>
        public ResourceFactory Factory
            => Device.ResourceFactory;

        /// <summary>
        /// The graphics surface type.
        /// </summary>
        public GraphicsSurfaceType SurfaceType
            => graphicsSurface?.Type ?? Device.BackendType switch
            {
                GraphicsBackend.Vulkan => GraphicsSurfaceType.Vulkan,
                GraphicsBackend.Metal => GraphicsSurfaceType.Metal,
                _ => GraphicsSurfaceType.Direct3D11,
            };

        /// <summary>
        /// Enables or disables vertical sync.
        /// </summary>
        public bool VerticalSync
        {
            get => Device.SyncToVerticalBlank;
            set => Device.SyncToVerticalBlank = value;
        }

        /// <summary>
        /// Gets or sets whether the device should render new frames without waiting for previous ones to finish compositing.
        /// </summary>
        public bool AllowTearing
        {
            get => Device.AllowTearing;
            set => Device.AllowTearing = value;
        }

        /// <summary>
        /// Whether the depth is in the range [0, 1] (i.e. Reversed-Z). If <c>false</c>, depth is in the range [-1, 1].
        /// </summary>
        public bool IsDepthRangeZeroToOne
            => Device.IsDepthRangeZeroToOne;

        /// <summary>
        /// Whether the texture coordinates begin in the top-left of the texture. If <c>false</c>, (0, 0) corresponds to the bottom-left texel of the texture.
        /// </summary>
        public bool IsUvOriginTopLeft
            => Device.IsUvOriginTopLeft;

        /// <summary>
        /// Whether the y-coordinate ranges from -1 (top) to 1 (bottom). If <c>false</c>, the y-coordinate ranges from -1 (bottom) to 1 (top).
        /// </summary>
        public bool IsClipSpaceYInverted
            => Device.IsClipSpaceYInverted;

        /// <summary>
        /// Whether shader storage buffer objects can be used.
        /// </summary>
        public bool UseStructuredBuffers
            => !FrameworkEnvironment.NoStructuredBuffers && Device.Features.StructuredBuffer;

        /// <summary>
        /// The maximum allowed texture size.
        /// </summary>
        public int MaxTextureSize { get; }

        private readonly IGraphicsSurface? graphicsSurface;
        private readonly Framebuffer? offlineFramebuffer;
        private Vector2I currentWindowSize;
        private readonly VeldridDisplayPresent? displayPresent;

        internal Framebuffer DefaultFramebuffer => offlineFramebuffer ?? Device.SwapchainFramebuffer;

        internal VeldridDevice(uint width, uint height, bool depth = false)
            : this(width, height, depth, getOfflineBackendForCurrentPlatform())
        {
        }

        internal VeldridDevice(uint width, uint height, bool depth, GraphicsBackend backend, bool debug = false)
        {
            var options = new GraphicsDeviceOptions
            {
                Debug = debug,
                HasMainSwapchain = false,
                ResourceBindingModel = ResourceBindingModel.Improved,
            };

            Device = backend switch
            {
                GraphicsBackend.Vulkan => GraphicsDevice.CreateVulkan(options),
                GraphicsBackend.Direct3D11 when OperatingSystem.IsWindows() => GraphicsDevice.CreateD3D11(options),
                GraphicsBackend.Metal when OperatingSystem.IsMacOS() => GraphicsDevice.CreateMetal(options),
                _ => throw new PlatformNotSupportedException($@"The offline graphics backend {backend} is not available on this platform.")
            };

            Texture? colour = null;
            Texture? depthTarget = null;

            try
            {
                colour = Factory.CreateTexture(TextureDescription.Texture2D(width, height, 1, 1,
                    PixelFormat.R8G8B8A8UNorm, TextureUsage.RenderTarget | TextureUsage.Sampled));
                if (depth)
                    depthTarget = Factory.CreateTexture(TextureDescription.Texture2D(width, height, 1, 1, getDepthStencilFormat(Device), TextureUsage.DepthStencil));
                offlineFramebuffer = Factory.CreateFramebuffer(new FramebufferDescription(depthTarget, colour));
            }
            catch
            {
                colour?.Dispose();
                depthTarget?.Dispose();
                Device.Dispose();
                throw;
            }

            MaxTextureSize = 16384;
            currentWindowSize = new Vector2I((int)width, (int)height);
        }

        private static GraphicsBackend getOfflineBackendForCurrentPlatform()
        {
            if (OperatingSystem.IsLinux())
                return GraphicsBackend.Vulkan;

            if (OperatingSystem.IsWindows())
                return GraphicsBackend.Direct3D11;

            if (OperatingSystem.IsMacOS())
                return GraphicsBackend.Metal;

            throw new PlatformNotSupportedException(@"No offline graphics backend is available.");
        }

        private static PixelFormat getDepthStencilFormat(GraphicsDevice device)
        {
            if (device.BackendType == GraphicsBackend.Direct3D11)
                return PixelFormat.D24UNormS8UInt;

            if (device.GetPixelFormatSupport(PixelFormat.D32FloatS8UInt, TextureType.Texture2D, TextureUsage.DepthStencil))
                return PixelFormat.D32FloatS8UInt;

            if (device.GetPixelFormatSupport(PixelFormat.D24UNormS8UInt, TextureType.Texture2D, TextureUsage.DepthStencil))
                return PixelFormat.D24UNormS8UInt;

            return PixelFormat.R16UNorm;
        }

        internal void DisposeOffline()
        {
            if (offlineFramebuffer == null)
                throw new InvalidOperationException("Not an offline device.");

            Device.WaitForIdle();
            gpuWaitStaging?.Dispose();
            gpuWaitCommands?.Dispose();
            gpuWaitFence?.Dispose();

            var colour = offlineFramebuffer.ColorTargets[0].Target;
            var depthTarget = offlineFramebuffer.DepthTarget?.Target;
            offlineFramebuffer.Dispose();
            colour.Dispose();
            depthTarget?.Dispose();
            Device.Dispose();
        }

        private Texture? gpuWaitStaging;
        private CommandList? gpuWaitCommands;
        private Fence? gpuWaitFence;

        internal void WaitForGpu()
        {
            var colour = DefaultFramebuffer.ColorTargets[0].Target;

            gpuWaitStaging ??= Factory.CreateTexture(TextureDescription.Texture2D(1, 1, 1, 1, colour.Format, TextureUsage.Staging));
            gpuWaitCommands ??= Factory.CreateCommandList();
            gpuWaitFence ??= Factory.CreateFence(false);

            gpuWaitCommands.Begin();
            gpuWaitCommands.CopyTexture(colour, 0, 0, 0, 0, 0, gpuWaitStaging, 0, 0, 0, 0, 0, 1, 1, 1, 1);
            gpuWaitCommands.End();
            Device.SubmitCommands(gpuWaitCommands, gpuWaitFence);

            Device.WaitForFence(gpuWaitFence);
            Device.ResetFence(gpuWaitFence);
            Device.Map(gpuWaitStaging, MapMode.Read);
            Device.Unmap(gpuWaitStaging);
        }

        /// <summary>
        /// Creates a new <see cref="VeldridDevice"/>
        /// </summary>
        /// <param name="graphicsSurface"></param>
        /// <param name="displayOutputMode"></param>
        /// <exception cref="InvalidOperationException"></exception>
        public VeldridDevice(IGraphicsSurface graphicsSurface, DisplayOutputMode displayOutputMode = default)
        {
            // Veldrid must either be initialised on the main/"input" thread, or in a separate thread away from the draw thread at least.
            // Otherwise the window may not render anything on some platforms (macOS at least).
            Debug.Assert(!ThreadSafety.IsDrawThread, "Veldrid cannot be initialised on the draw thread.");

            this.graphicsSurface = graphicsSurface;

            var swapchainDisplayMode = displayOutputMode.ToSwapchainDisplayMode(graphicsSurface.Type, logFallback: false);

            var options = new GraphicsDeviceOptions
            {
                HasMainSwapchain = true,
                SwapchainDepthFormat = GetSwapchainDepthFormat(graphicsSurface.Type),
                SyncToVerticalBlank = true,
                ResourceBindingModel = ResourceBindingModel.Improved,
            };

            var size = this.graphicsSurface.GetDrawableSize();

            var swapchain = new SwapchainDescription
            {
                Width = (uint)size.Width,
                Height = (uint)size.Height,
                ColorSrgb = options.SwapchainSrgbFormat,
                DepthFormat = options.SwapchainDepthFormat,
                SyncToVerticalBlank = options.SyncToVerticalBlank,
                DisplayMode = swapchainDisplayMode,
            };

            int maxTextureSize;

            switch (RuntimeInfo.OS)
            {
                case RuntimeInfo.Platform.Windows:
                {
                    swapchain.Source = SwapchainSource.CreateWin32(this.graphicsSurface.WindowHandle, IntPtr.Zero);
                    break;
                }

                case RuntimeInfo.Platform.macOS:
                {
                    // OpenGL doesn't use a swapchain, so it's only needed on Metal.
                    // Creating a Metal surface in general would otherwise destroy the GL context.
                    if (this.graphicsSurface.Type == GraphicsSurfaceType.Metal)
                    {
                        var metalGraphics = (IMetalGraphicsSurface)this.graphicsSurface;
                        swapchain.Source = SwapchainSource.CreateNSView(metalGraphics.CreateMetalView());
                    }

                    break;
                }

                case RuntimeInfo.Platform.iOS:
                {
                    // OpenGL doesn't use a swapchain, so it's only needed on Metal.
                    // Creating a Metal surface in general would otherwise destroy the GL context.
                    if (this.graphicsSurface.Type == GraphicsSurfaceType.Metal)
                    {
                        var metalGraphics = (IMetalGraphicsSurface)this.graphicsSurface;
                        swapchain.Source = SwapchainSource.CreateUIView(metalGraphics.CreateMetalView());
                    }

                    break;
                }

                case RuntimeInfo.Platform.Linux:
                {
                    var linuxGraphics = (ILinuxGraphicsSurface)this.graphicsSurface;
                    swapchain.Source = linuxGraphics.IsWayland
                        ? SwapchainSource.CreateWayland(linuxGraphics.DisplayHandle, this.graphicsSurface.WindowHandle)
                        : SwapchainSource.CreateXlib(linuxGraphics.DisplayHandle, this.graphicsSurface.WindowHandle);
                    break;
                }

                case RuntimeInfo.Platform.Android:
                {
                    var androidGraphics = (IAndroidGraphicsSurface)this.graphicsSurface;
                    swapchain.Source = SwapchainSource.CreateAndroidSurface(androidGraphics.SurfaceHandle, androidGraphics.JniEnvHandle);
                    break;
                }
            }

            switch (this.graphicsSurface.Type)
            {
                case GraphicsSurfaceType.OpenGL:
                    var openGLGraphics = (IOpenGLGraphicsSurface)this.graphicsSurface;
                    var openGLInfo = new OpenGLPlatformInfo(
                        openGLContextHandle: openGLGraphics.WindowContext,
                        getProcAddress: openGLGraphics.GetProcAddress,
                        makeCurrent: openGLGraphics.MakeCurrent,
                        getCurrentContext: () => openGLGraphics.CurrentContext,
                        clearCurrentContext: openGLGraphics.ClearCurrent,
                        deleteContext: openGLGraphics.DeleteContext,
                        swapBuffers: openGLGraphics.SwapBuffers,
                        setSyncToVerticalBlank: v => openGLGraphics.VerticalSync = v,
                        setSwapchainFramebuffer: () => OpenGLNative.glBindFramebuffer(FramebufferTarget.Framebuffer, (uint)(openGLGraphics.BackbufferFramebuffer ?? 0)),
                        null);

                    Device = GraphicsDevice.CreateOpenGL(options, openGLInfo, swapchain.Width, swapchain.Height);
                    Device.LogOpenGL(out maxTextureSize);
                    break;

                case GraphicsSurfaceType.Vulkan:
                    Device = GraphicsDevice.CreateVulkan(options, swapchain);
                    Device.LogVulkan(out maxTextureSize);
                    break;

                case GraphicsSurfaceType.Direct3D11:
                    Device = GraphicsDevice.CreateD3D11(options, swapchain);
                    Device.LogD3D11(out maxTextureSize);
                    break;

                case GraphicsSurfaceType.Metal:
                    Device = GraphicsDevice.CreateMetal(options, swapchain);
                    Device.LogMetal(out maxTextureSize);
                    break;

                default:
                    throw new InvalidOperationException();
            }

            Logger.Log($"{nameof(UseStructuredBuffers)}: {UseStructuredBuffers}");

            if (Device.MainSwapchain.EffectiveDisplayMode is SwapchainDisplayMode.Native10BitSdr or SwapchainDisplayMode.Hdr10)
            {
                displayPresent = new VeldridDisplayPresent(this, Device.MainSwapchain.EffectiveDisplayMode);
                displayPresent.Resize((uint)size.Width, (uint)size.Height);
            }

            logSwapchainDisplay(swapchain.DisplayMode);

            MaxTextureSize = maxTextureSize;
        }

        internal static PixelFormat GetSwapchainDepthFormat(GraphicsSurfaceType surfaceType)
        {
            GraphicsBackend? backend = surfaceType switch
            {
                GraphicsSurfaceType.Vulkan => GraphicsBackend.Vulkan,
                GraphicsSurfaceType.Metal => GraphicsBackend.Metal,
                _ => null,
            };

            if (backend == null)
                return PixelFormat.D24UNormS8UInt;

            using var probeDevice = backend.Value switch
            {
                GraphicsBackend.Vulkan => GraphicsDevice.CreateVulkan(new GraphicsDeviceOptions { HasMainSwapchain = false, ResourceBindingModel = ResourceBindingModel.Improved }),
                GraphicsBackend.Metal => GraphicsDevice.CreateMetal(new GraphicsDeviceOptions { HasMainSwapchain = false, ResourceBindingModel = ResourceBindingModel.Improved }),
                _ => throw new InvalidOperationException(),
            };

            return getDepthStencilFormat(probeDevice);
        }

        private void logSwapchainDisplay(SwapchainDisplayMode requested)
        {
            if (graphicsSurface?.Type != GraphicsSurfaceType.Direct3D11)
                return;

            var swapchain = Device.MainSwapchain;

            Logger.Log(
                $"Swapchain display: requested={requested}, effective={swapchain.EffectiveDisplayMode}, surface={swapchain.SurfaceColorPixelFormat?.ToString() ?? "unknown"}");

            DisplayOutputPolicy.LogMonitorCapabilities(
                swapchain.MonitorDisplay,
                HostStartupDisplayOutput.SdrExposure,
                HostStartupDisplayOutput.HdrPaperWhiteNits);
        }

        /// <summary>
        /// Notifies the device that a new frame has started.
        /// </summary>
        /// <param name="windowSize">The window size.</param>
        public void Resize(Vector2I windowSize)
        {
            if (offlineFramebuffer != null)
                return;

            if (windowSize != currentWindowSize)
            {
                Device.ResizeMainWindow((uint)windowSize.X, (uint)windowSize.Y);
                displayPresent?.Resize((uint)windowSize.X, (uint)windowSize.Y);
                currentWindowSize = windowSize;
            }
        }

        /// <summary>
        /// The framebuffer scene draws target. Standard is the swapchain. 10-bit and HDR composite in R16F first.
        /// </summary>
        public Framebuffer SceneFramebuffer => displayPresent is { IsAllocated: true } ? displayPresent.Framebuffer : DefaultFramebuffer;

        public void PresentDisplayOutput(CommandList commands)
            => displayPresent?.DrawToSwapchain(commands);

        /// <summary>
        /// Swaps the back buffer with the front buffer to display the new frame.
        /// </summary>
        public void SwapBuffers()
        {
            if (offlineFramebuffer != null)
                return;

            Device.SwapBuffers();
        }

        /// <summary>
        /// Waits until all renderer commands have been fully executed GPU-side, as signaled by the graphics backend.
        /// </summary>
        /// <remarks>
        /// This is equivalent to a <c>glFinish</c> call.
        /// </remarks>
        public void WaitUntilIdle()
            => Device.WaitForIdle();

        /// <summary>
        /// Waits until the GPU signals that the next frame is ready to be rendered.
        /// </summary>
        public void WaitUntilNextFrameReady()
        {
            if (offlineFramebuffer != null)
                return;

            Device.WaitForNextFrameReady();
        }

        /// <summary>
        /// Invoked when the rendering thread is active and commands will be enqueued.
        /// This is mainly required for OpenGL renderers to mark context as current before performing GL calls.
        /// </summary>
        public void MakeCurrent()
        {
            if (graphicsSurface?.Type == GraphicsSurfaceType.OpenGL)
            {
                var openGLGraphics = (IOpenGLGraphicsSurface)graphicsSurface;
                openGLGraphics.MakeCurrent(openGLGraphics.WindowContext);
            }
        }

        /// <summary>
        /// Invoked when the rendering thread is suspended and no more commands will be enqueued.
        /// This is mainly required for OpenGL renderers to mark context as current before performing GL calls.
        /// </summary>
        public void ClearCurrent()
        {
            if (graphicsSurface?.Type == GraphicsSurfaceType.OpenGL)
            {
                var openGLGraphics = (IOpenGLGraphicsSurface)graphicsSurface;
                openGLGraphics.ClearCurrent();
            }
        }

        /// <summary>
        /// Returns an image containing the current content of the backbuffer, i.e. takes a screenshot.
        /// </summary>
        public unsafe RgbaImage TakeScreenshot()
        {
            if (displayPresent is { IsAllocated: true })
                return displayPresent.TakeScreenshot();

            var texture = DefaultFramebuffer.ColorTargets[0].Target;

            // Veldrid cannot copy a swapchain framebuffer texture on OpenGL.
            if (SurfaceType == GraphicsSurfaceType.OpenGL)
            {
                int width = (int)texture.Width;
                int height = (int)texture.Height;
                var pixels = new Rgba32[checked(width * height)];

                var info = Device.GetOpenGLInfo();
                info.ExecuteOnGLThread(() =>
                {
                    fixed (Rgba32* data = pixels)
                        OpenGLNative.glReadPixels(0, 0, texture.Width, texture.Height, GLPixelFormat.Rgba, GLPixelType.UnsignedByte, data);
                });

                var image = new RgbaImage(width, height, pixels);
                image.FlipVertical();
                return image;
            }

            return ExtractTexture(texture, flipVertical: !Device.IsUvOriginTopLeft);
        }

        public unsafe RgbaImage ExtractTexture(Texture texture, bool flipVertical = false)
        {
            uint width = texture.Width;
            uint height = texture.Height;
            bool bgra = texture.Format is PixelFormat.B8G8R8A8UNorm or PixelFormat.B8G8R8A8UNormSRgb;

            if (!bgra && texture.Format is not PixelFormat.R8G8B8A8UNorm and not PixelFormat.R8G8B8A8UNormSRgb)
                throw new NotSupportedException($"Cannot extract pixels from texture format {texture.Format}.");

            using var staging = Factory.CreateTexture(TextureDescription.Texture2D(width, height, texture.MipLevels, texture.ArrayLayers, texture.Format, TextureUsage.Staging));
            using var commands = Factory.CreateCommandList();
            using var fence = Factory.CreateFence(false);

            commands.Begin();
            commands.CopyTexture(texture, staging);
            commands.End();
            Device.SubmitCommands(commands, fence);

            if (!waitForFence(fence, 5000))
            {
                Logger.Log("Failed to capture framebuffer content within reasonable time.", level: LogLevel.Important);
                return new RgbaImage((int)width, (int)height);
            }

            var image = new RgbaImage((int)width, (int)height);

            try
            {
                var resource = Device.Map(staging, MapMode.Read);

                try
                {
                    for (int y = 0; y < image.Height; y++)
                    {
                        // RowPitch includes any alignment padding imposed by the graphics backend.
                        var source = new ReadOnlySpan<Rgba32>((byte*)resource.Data.ToPointer() + y * resource.RowPitch, image.Width);
                        var destination = image.GetPixelRowSpan(flipVertical ? image.Height - y - 1 : y);
                        source.CopyTo(destination);

                        if (bgra)
                        {
                            for (int x = 0; x < destination.Length; x++)
                                (destination[x].R, destination[x].B) = (destination[x].B, destination[x].R);
                        }
                    }
                }
                finally
                {
                    Device.Unmap(staging);
                }

                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Waits for a <see cref="Fence"/> to be signalled.
        /// </summary>
        /// <param name="fence">The fence.</param>
        /// <param name="millisecondsTimeout">The maximum amount of time to wait.</param>
        /// <returns>Whether the fence was signalled.</returns>
        private bool waitForFence(Fence fence, int millisecondsTimeout)
        {
            // todo: Metal doesn't support WaitForFence due to lack of implementation and bugs with supporting MTLSharedEvent.notifyListener,
            // until that is fixed in some way or another, poll on the signal state.
            if (SurfaceType == GraphicsSurfaceType.Metal)
            {
                const int sleep_time = 10;

                while (!fence.Signaled && (millisecondsTimeout -= sleep_time) > 0)
                    Thread.Sleep(sleep_time);

                return fence.Signaled;
            }

            return Device.WaitForFence(fence, (ulong)(millisecondsTimeout * 1_000_000));
        }

        private Texture sceneColorTarget()
            => displayPresent is { IsAllocated: true } ? displayPresent.Color : DefaultFramebuffer.ColorTargets[0].Target;

        private bool canCopySwapchain
            => graphicsSurface?.Type is GraphicsSurfaceType.Direct3D11 or GraphicsSurfaceType.Metal or GraphicsSurfaceType.Vulkan;

        internal bool TryGetBackbufferPixelSize(out Vector2I size, out PixelFormat format)
        {
            size = default;
            format = default;

            if (!canCopySwapchain)
                return false;

            var source = sceneColorTarget();
            if (source.Width == 0 || source.Height == 0)
                return false;

            size = new Vector2I((int)source.Width, (int)source.Height);
            format = source.Format;
            return true;
        }

        public bool ClampBackbufferCopyRegion(RectangleI screenRect, out RectangleI clampedRegion)
        {
            clampedRegion = default;

            if (!canCopySwapchain)
                return false;

            var source = sceneColorTarget();
            int texWidth = (int)source.Width;
            int texHeight = (int)source.Height;

            if (texWidth <= 0 || texHeight <= 0)
                return false;

            int left = Math.Clamp(screenRect.X, 0, texWidth);
            int top = Math.Clamp(screenRect.Y, 0, texHeight);
            int right = Math.Clamp(screenRect.Right, 0, texWidth);
            int bottom = Math.Clamp(screenRect.Bottom, 0, texHeight);

            int width = right - left;
            int height = bottom - top;

            if (width <= 0 || height <= 0)
                return false;

            clampedRegion = new RectangleI(left, top, width, height);
            return true;
        }

        /// <summary>
        /// Copies a screen-space region from the swapchain backbuffer into a sampleable framebuffer using a dedicated command list.
        /// Intended for use after flushing the main graphics pipeline so the swapchain contains up-to-date pixels.
        /// </summary>
        public void CopyBackbufferRegionToFrameBufferSynchronously(IVeldridFrameBuffer destination, RectangleI screenRect)
        {
            if (graphicsSurface?.Type != GraphicsSurfaceType.Direct3D11)
                return;

            if (!ClampBackbufferCopyRegion(screenRect, out screenRect))
                return;

            using var commands = Factory.CreateCommandList();
            using var fence = Factory.CreateFence(false);

            commands.Begin();
            copyBackbufferRegionToFrameBuffer(commands, destination, screenRect);
            commands.End();

            Device.SubmitCommands(commands, fence);

            if (!waitForFence(fence, 5000))
                Logger.Log("Failed to copy backbuffer region within reasonable time.", level: LogLevel.Important);
        }

        /// <summary>
        /// Copies a screen-space region from the swapchain backbuffer into a sampleable framebuffer.
        /// Supported on Direct3D 11, Metal, and Vulkan. <paramref name="screenRect"/> must already be clamped via <see cref="ClampBackbufferCopyRegion"/>.
        /// </summary>
        public void CopyBackbufferRegionToFrameBuffer(CommandList commands, IVeldridFrameBuffer destination, RectangleI screenRect)
        {
            if (!canCopySwapchain)
                return;

            if (!ClampBackbufferCopyRegion(screenRect, out screenRect))
                return;

            copyBackbufferRegionToFrameBuffer(commands, destination, screenRect);
        }

        private void copyBackbufferRegionToFrameBuffer(CommandList commands, IVeldridFrameBuffer destination, RectangleI screenRect)
        {
            if (displayPresent is { IsAllocated: true })
            {
                displayPresent.CopyRegion(commands, destination.Framebuffer, screenRect);
                return;
            }

            var source = sceneColorTarget();
            var dest = destination.Framebuffer.ColorTargets[0].Target;

            uint width = (uint)screenRect.Width;
            uint height = (uint)screenRect.Height;
            uint srcX = (uint)screenRect.X;
            uint srcY = (uint)screenRect.Y;

            if (!IsUvOriginTopLeft)
                srcY = source.Height - srcY - height;

            if (srcX + width > source.Width || srcY + height > source.Height)
                return;

            if (width > dest.Width || height > dest.Height)
                return;

            commands.CopyTexture(
                source, srcX, srcY, 0, 0, 0,
                dest, 0, 0, 0, 0, 0,
                width, height, 1, 1);
        }
    }
}
