// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid.Batches;
using osu.Framework.Graphics.Veldrid.Buffers;
using osu.Framework.Graphics.Veldrid.Buffers.Staging;
using osu.Framework.Graphics.Veldrid.Pipelines;
using osu.Framework.Graphics.Veldrid.Shaders;
using osu.Framework.Graphics.Veldrid.Textures;
using osu.Framework.Graphics.Veldrid.Vertices;
using osu.Framework.Platform;
using osuTK;
using osuTK.Graphics;
using Veldrid;
using PrimitiveTopology = osu.Framework.Graphics.Rendering.PrimitiveTopology;

namespace osu.Framework.Graphics.Veldrid
{
    internal class VeldridRenderer : Renderer, IVeldridRenderer, IGlyphTextureArrayRenderer
    {
        protected internal override bool VerticalSync
        {
            get => veldridDevice.VerticalSync;
            set => veldridDevice.VerticalSync = value;
        }

        protected internal override bool AllowTearing
        {
            get => veldridDevice.AllowTearing;
            set => veldridDevice.AllowTearing = value;
        }

        public override bool IsDepthRangeZeroToOne
            => veldridDevice.IsDepthRangeZeroToOne;

        public override bool IsUvOriginTopLeft
            => veldridDevice.IsUvOriginTopLeft;

        public override bool IsClipSpaceYInverted
            => veldridDevice.IsClipSpaceYInverted;

        public bool UseStructuredBuffers
            => veldridDevice.UseStructuredBuffers;

        public GraphicsDevice Device
            => veldridDevice.Device;

        public ResourceFactory Factory
            => veldridDevice.Factory;

        ulong IVeldridRenderer.CurrentExecution => graphicsPipeline.CurrentExecution;

        ulong IVeldridRenderer.LastCompletedExecution => graphicsPipeline.LastCompletedExecution;

        public GraphicsSurfaceType SurfaceType
            => veldridDevice.SurfaceType;

        private readonly HashSet<IVeldridUniformBuffer> uniformBufferResetList = new HashSet<IVeldridUniformBuffer>();

        private VeldridDevice veldridDevice = null!;
        private GraphicsPipeline graphicsPipeline = null!;
        private BasicPipeline bufferUpdatePipeline = null!;
        private BasicPipeline textureUploadPipeline = null!;
        private VeldridStagingTexturePool stagingTexturePool = null!;
        private VeldridGlyphStagingRing glyphStagingRing = null!;

        private bool beganTextureUploadPipeline;
        private VeldridIndexBuffer? linearIndexBuffer;
        private VeldridIndexBuffer? quadIndexBuffer;
        private IVertexBatch<GlyphArrayVertex2D>? glyphArrayBatch;
        private bool supportsGlyphTextureArrays;

        internal IVertexBatch<GlyphArrayVertex2D> GlyphArrayBatch => glyphArrayBatch ??= CreateQuadBatch<GlyphArrayVertex2D>(100, 1000);

        bool IGlyphTextureArrayRenderer.SupportsGlyphTextureArrays => IsInitialised && supportsGlyphTextureArrays;

        IVertexBatch<GlyphArrayVertex2D> IGlyphTextureArrayRenderer.GlyphArrayBatch => GlyphArrayBatch;

        IGlyphTextureArray IGlyphTextureArrayRenderer.CreateGlyphTextureArray(int width, int height, uint layers)
        {
            var array = new VeldridGlyphTextureArray(this, width, height, layers);
            RegisterGlyphTextureArray(array);
            return array;
        }

        private IFrameBuffer? backbufferRegionSnapshot;
        private Vector2I backbufferRegionSnapshotSize = Vector2I.One;
        private VeldridFrameBuffer? passBreakFrameBuffer;

        // Metal (macOS) and Vulkan end the swapchain pass via the 1x1 framebuffer switch, then CopyTexture.
        // Veldrid cannot scale during that copy; SharedBackbufferAcrylic downsamples to half resolution.
        public override bool SupportsBackbufferRegionCopy
            => SurfaceType is GraphicsSurfaceType.Direct3D11 or GraphicsSurfaceType.Metal or GraphicsSurfaceType.Vulkan;

        private VeldridAcrylicCapture? acrylicCapture;

        private SharedBackbufferAcrylic? sharedAcrylic;

        internal override SharedBackbufferAcrylic SharedAcrylic
            => sharedAcrylic ??= new SharedBackbufferAcrylic(this, (acrylicCapture ??= new VeldridAcrylicCapture(this)).TryCapture);

        protected internal override IFrameBuffer? PrepareBackbufferRegionSnapshot(RectangleI screenRect)
        {
            if (!SupportsBackbufferRegionCopy)
                return null;

            if (!veldridDevice.ClampBackbufferCopyRegion(screenRect, out screenRect))
                return null;

            var size = new Vector2I(screenRect.Width, screenRect.Height);

            backbufferRegionSnapshot ??= CreateFrameBuffer();

            if (backbufferRegionSnapshotSize != size)
            {
                backbufferRegionSnapshot.Size = size;
                backbufferRegionSnapshotSize = size;
            }

            passBreakFrameBuffer ??= (VeldridFrameBuffer)CreateFrameBuffer();

            if (passBreakFrameBuffer.Size != Vector2.One)
                passBreakFrameBuffer.Size = Vector2.One;

            // Pending draws live in the batch buffers until flushed; without this the copy below reads a stale swapchain.
            FlushCurrentBatch(FlushBatchSource.SetFrameBuffer);

            var snapshot = graphicsPipeline.CreateSnapshot();

            // End the swapchain render pass without submitting the command list (mid-frame End() causes flicker/tearing).
            graphicsPipeline.SetFrameBuffer(passBreakFrameBuffer);
            veldridDevice.CopyBackbufferRegionToFrameBuffer(graphicsPipeline.Commands, (VeldridFrameBuffer)backbufferRegionSnapshot, screenRect);
            graphicsPipeline.RestoreSnapshot(snapshot);

            return backbufferRegionSnapshot;
        }

        internal bool TryGetBackbufferPixelSize(out Vector2I size, out PixelFormat format)
            => veldridDevice.TryGetBackbufferPixelSize(out size, out format);

        internal bool TryCopyFullBackbuffer(VeldridFrameBuffer destination)
        {
            if (!SupportsBackbufferRegionCopy)
                return false;

            if (!veldridDevice.TryGetBackbufferPixelSize(out var size, out _))
                return false;

            var screenRect = new RectangleI(0, 0, size.X, size.Y);

            if (!veldridDevice.ClampBackbufferCopyRegion(screenRect, out screenRect))
                return false;

            passBreakFrameBuffer ??= (VeldridFrameBuffer)CreateFrameBuffer();

            if (passBreakFrameBuffer.Size != Vector2.One)
                passBreakFrameBuffer.Size = Vector2.One;

            // Pending draws live in the batch buffers until flushed; without this the copy below reads a stale swapchain.
            FlushCurrentBatch(FlushBatchSource.SetFrameBuffer);

            var snapshot = graphicsPipeline.CreateSnapshot();

            graphicsPipeline.SetFrameBuffer(passBreakFrameBuffer);
            veldridDevice.CopyBackbufferRegionToFrameBuffer(graphicsPipeline.Commands, destination, screenRect);
            graphicsPipeline.RestoreSnapshot(snapshot);
            return true;
        }

        protected override void Initialise(IGraphicsSurface graphicsSurface)
        {
            initialiseDevice(new VeldridDevice(graphicsSurface, HostStartupDisplayOutput.Mode));
        }

        internal void InitialiseOffline(uint width, uint height, bool depth = false)
        {
            initialiseDevice(new VeldridDevice(width, height, depth));
            CompleteInitialisation();
        }

        internal void InitialiseOffline(uint width, uint height, bool depth, GraphicsBackend backend, bool debug = false)
        {
            initialiseDevice(new VeldridDevice(width, height, depth, backend, debug));
            CompleteInitialisation();
        }

        internal void WaitForGpu() => veldridDevice.WaitForGpu();

        internal void DisposeOffline()
        {
            WaitForGpu();
            WaitUntilIdle();
            DisposeGlobalUniformBuffer();
            linearIndexBuffer?.Dispose();
            quadIndexBuffer?.Dispose();
            glyphArrayBatch?.Dispose();
            DrainDisposalsAfterGpuIdle();
            graphicsPipeline.DisposeAfterGpuIdle();
            bufferUpdatePipeline.DisposeAfterGpuIdle();
            textureUploadPipeline.DisposeAfterGpuIdle();
            stagingTexturePool.DisposeAfterGpuIdle();
            glyphStagingRing.Dispose();
            veldridDevice.DisposeOffline();
        }

        private void initialiseDevice(VeldridDevice device)
        {
            veldridDevice = device;
            graphicsPipeline = new GraphicsPipeline(veldridDevice);
            bufferUpdatePipeline = new BasicPipeline(veldridDevice);
            textureUploadPipeline = new BasicPipeline(veldridDevice);
            stagingTexturePool = new VeldridStagingTexturePool(graphicsPipeline);
            glyphStagingRing = new VeldridGlyphStagingRing(graphicsPipeline);

            MaxTextureSize = veldridDevice.MaxTextureSize;
            supportsGlyphTextureArrays = VeldridGlyphTextureArray.IsSupported(this);
        }

        protected internal override void BeginFrame(Vector2 windowSize)
        {
            foreach (var ubo in uniformBufferResetList)
                ubo.ResetCounters();
            uniformBufferResetList.Clear();

            veldridDevice.Resize(new Vector2I((int)windowSize.X, (int)windowSize.Y));
            sharedAcrylic?.BeginFrame();
            graphicsPipeline.Begin();
            bufferUpdatePipeline.Begin();

            base.BeginFrame(windowSize);
        }

        protected internal override void FinishFrame()
        {
            base.FinishFrame();

            flushTextureUploadPipeline();

            bufferUpdatePipeline.End();
            veldridDevice.PresentDisplayOutput(graphicsPipeline.Commands);
            graphicsPipeline.End();
        }

        protected internal override void SwapBuffers()
            => veldridDevice.SwapBuffers();

        protected internal override void WaitUntilIdle()
            => veldridDevice.WaitUntilIdle();

        protected internal override void WaitUntilNextFrameReady()
            => veldridDevice.WaitUntilNextFrameReady();

        protected internal override void MakeCurrent()
            => veldridDevice.MakeCurrent();

        protected internal override void ClearCurrent()
            => veldridDevice.ClearCurrent();

        protected override void ClearImplementation(ClearInfo clearInfo)
            => graphicsPipeline.Clear(clearInfo);

        protected override void SetScissorStateImplementation(bool enabled)
            => graphicsPipeline.SetScissorState(enabled);

        protected override bool SetTextureImplementation(INativeTexture? texture, int unit)
        {
            if (texture is not IVeldridTexture veldridTexture)
                return false;

            graphicsPipeline.AttachTexture(unit, veldridTexture);
            return true;
        }

        protected override void SetShaderImplementation(IShader shader)
            => graphicsPipeline.SetShader((VeldridShader)shader);

        protected override void SetBlendImplementation(BlendingParameters blendingParameters)
            => graphicsPipeline.SetBlend(blendingParameters);

        protected override void SetBlendMaskImplementation(BlendingMask blendingMask)
            => graphicsPipeline.SetBlendMask(blendingMask);

        protected override void SetViewportImplementation(RectangleI viewport)
            => graphicsPipeline.SetViewport(viewport);

        protected override void SetScissorImplementation(RectangleI scissor)
            => graphicsPipeline.SetScissor(scissor);

        protected override void SetDepthInfoImplementation(DepthInfo depthInfo)
            => graphicsPipeline.SetDepthInfo(depthInfo);

        protected override void SetStencilInfoImplementation(StencilInfo stencilInfo)
            => graphicsPipeline.SetStencilInfo(stencilInfo);

        protected override void SetFrameBufferImplementation(IFrameBuffer? frameBuffer)
            => graphicsPipeline.SetFrameBuffer((VeldridFrameBuffer?)frameBuffer);

        protected override void DeleteFrameBufferImplementation(IFrameBuffer frameBuffer)
            => ((VeldridFrameBuffer)frameBuffer).DeleteResources(true);

        public override void DrawVerticesImplementation(PrimitiveTopology topology, int vertexStart, int verticesCount)
        {
            // normally we would flush/submit all texture upload commands at the end of the frame, since no actual rendering by the GPU will happen until then,
            // but turns out on macOS with non-apple GPU, this results in rendering corruption.
            // flushing the texture upload commands here before a draw call fixes the corruption, and there's no explanation as to why that's the case,
            // but there is nothing to be lost in flushing here except for a frame that contains many sprites with Texture.BypassTextureUploadQueue = true.
            // until that appears to be problem, let's just flush here.
            flushTextureUploadPipeline();

            graphicsPipeline.DrawVertices(topology.ToPrimitiveTopology(), vertexStart, verticesCount);
        }

        public void BindVertexBuffer<T>(IVeldridVertexBuffer<T> buffer)
            where T : unmanaged, IEquatable<T>, IVertex
            => graphicsPipeline.SetVertexBuffer(buffer.Buffer, VeldridVertexUtils<T>.Layout);

        public void BindIndexBuffer(VeldridIndexLayout layout, int verticesCount)
        {
            ref var indexBuffer = ref layout == VeldridIndexLayout.Quad
                ? ref quadIndexBuffer
                : ref linearIndexBuffer;

            if (indexBuffer == null || indexBuffer.VertexCapacity < verticesCount)
            {
                indexBuffer?.Dispose();
                indexBuffer = new VeldridIndexBuffer(this, bufferUpdatePipeline, layout, verticesCount);
            }

            graphicsPipeline.SetIndexBuffer(indexBuffer);
        }

        private void ensureTextureUploadPipelineBegan()
        {
            if (beganTextureUploadPipeline)
                return;

            textureUploadPipeline.Begin();
            beganTextureUploadPipeline = true;
        }

        private void flushTextureUploadPipeline()
        {
            if (!beganTextureUploadPipeline)
                return;

            textureUploadPipeline.End();
            beganTextureUploadPipeline = false;
        }

        /// <summary>
        /// Checks whether the given frame buffer is currently bound.
        /// </summary>
        /// <param name="frameBuffer">The frame buffer to check.</param>
        public bool IsFrameBufferBound(IFrameBuffer frameBuffer)
            => FrameBuffer == frameBuffer;

        protected internal override RgbaImage TakeScreenshot()
            => veldridDevice.TakeScreenshot();

        protected internal override RgbaImage? ExtractFrameBufferData(IFrameBuffer frameBuffer)
            => ExtractTexture((VeldridTexture)frameBuffer.Texture.NativeTexture);

        protected internal RgbaImage? ExtractTexture(VeldridTexture texture)
        {
            var resource = texture.GetResourceList().FirstOrDefault();
            if (resource == null)
                return null;

            return veldridDevice.ExtractTexture(resource.Texture);
        }

        /// <summary>
        /// Updates a <see cref="global::Veldrid.Texture"/> with a <paramref name="data"/> at the specified coordinates.
        /// </summary>
        /// <param name="texture">The <see cref="global::Veldrid.Texture"/> to update.</param>
        /// <param name="x">The X coordinate of the update region.</param>
        /// <param name="y">The Y coordinate of the update region.</param>
        /// <param name="width">The width of the update region.</param>
        /// <param name="height">The height of the update region.</param>
        /// <param name="level">The texture level.</param>
        /// <param name="data">The texture data.</param>
        /// <typeparam name="T">The pixel type.</typeparam>
        public void UpdateTexture<T>(global::Veldrid.Texture texture, int x, int y, int width, int height, int level, ReadOnlySpan<T> data)
            where T : unmanaged
        {
            ensureTextureUploadPipelineBegan();
            textureUploadPipeline.UpdateTexture(stagingTexturePool, texture, x, y, width, height, level, data);
        }

        /// <summary>
        /// Updates a <see cref="global::Veldrid.Texture"/> with a <paramref name="data"/> at the specified coordinates.
        /// </summary>
        /// <param name="texture">The <see cref="global::Veldrid.Texture"/> to update.</param>
        /// <param name="x">The X coordinate of the update region.</param>
        /// <param name="y">The Y coordinate of the update region.</param>
        /// <param name="width">The width of the update region.</param>
        /// <param name="height">The height of the update region.</param>
        /// <param name="level">The texture level.</param>
        /// <param name="data">The texture data.</param>
        /// <param name="rowLengthInBytes">The number of bytes per row of the image to read from <paramref name="data"/>.</param>
        public void UpdateTexture(global::Veldrid.Texture texture, int x, int y, int width, int height, int level, IntPtr data, int rowLengthInBytes)
            => bufferUpdatePipeline.UpdateTexture(stagingTexturePool, texture, x, y, width, height, level, data, rowLengthInBytes);

        protected override void SetUniformImplementation<T>(IUniformWithValue<T> uniform)
        {
        }

        protected override void SetUniformBufferImplementation(string blockName, IUniformBuffer buffer)
            => graphicsPipeline.AttachUniformBuffer(blockName, (IVeldridUniformBuffer)buffer);

        public void RegisterUniformBufferForReset(IVeldridUniformBuffer buffer)
            => uniformBufferResetList.Add(buffer);

        public void GenerateMipmaps(VeldridTexture texture)
        {
            ensureTextureUploadPipelineBegan();
            textureUploadPipeline.GenerateMipmaps(texture);
        }

        public void GenerateMipmaps(global::Veldrid.Texture texture)
        {
            graphicsPipeline.GenerateMipmaps(texture);
        }

        public CommandList BufferUpdateCommands
            => bufferUpdatePipeline.Commands;

        void IVeldridRenderer.BindShader(VeldridShader shader)
            => BindShader(shader);

        void IVeldridRenderer.UnbindShader(VeldridShader shader)
            => UnbindShader(shader);

        void IVeldridRenderer.EnqueueTextureUpload(IVeldridTexture texture)
            => EnqueueTextureUpload(texture);

        protected override void BeginGlyphPageUploads()
            => glyphStagingRing.BeginFrame(FrameIndex);

        bool IVeldridRenderer.UpdateTextureArrayLayer(global::Veldrid.Texture texture, uint layer, int x, int y, int width, int height, ReadOnlySpan<byte> data)
        {
            if (!glyphStagingRing.TryGet(texture, x, y, width, height, texture.Format, out global::Veldrid.Texture staging, out int stagingX, out int stagingY))
                return false;

            graphicsPipeline.UpdateTextureArrayLayer(staging, texture, layer, x, y, width, height, data, stagingX, stagingY);
            return true;
        }

        protected override IShaderPart CreateShaderPart(IShaderStore store, string name, byte[]? rawData, ShaderPartType partType)
            => new VeldridShaderPart(this, rawData, partType, store);

        protected override IShader CreateShader(string name, IShaderPart[] parts, ShaderCompilationStore compilationStore)
            => new VeldridShader(this, name, parts.Cast<VeldridShaderPart>().ToArray(), compilationStore);

        public override IFrameBuffer CreateFrameBuffer(TexturePixelFormat textureFormat =
                                                           TexturePixelFormat.R8G8B8A8Float,
                                                       RenderBufferFormat[]? renderBufferFormats = null,
                                                       TextureFilteringMode filteringMode = TextureFilteringMode.Linear)
            => new VeldridFrameBuffer(this, textureFormat, renderBufferFormats?.ToPixelFormats(), filteringMode);

        protected override IVertexBatch<TVertex> CreateLinearBatch<TVertex>(int size, int maxBuffers, PrimitiveTopology primitiveType)
            // maxBuffers is ignored because batches are not allowed to wrap around in Veldrid.
            => new VeldridLinearBatch<TVertex>(this, size, primitiveType);

        protected override IVertexBatch<TVertex> CreateQuadBatch<TVertex>(int size, int maxBuffers)
            // maxBuffers is ignored because batches are not allowed to wrap around in Veldrid.
            => new VeldridQuadBatch<TVertex>(this, size);

        protected override IUniformBuffer<TData> CreateUniformBuffer<TData>()
            => new VeldridUniformBuffer<TData>(this);

        protected override IShaderStorageBufferObject<TData> CreateShaderStorageBufferObject<TData>(int uboSize, int ssboSize)
            => new VeldridShaderStorageBufferObject<TData>(this, uboSize, ssboSize);

        protected override INativeTexture CreateNativeTexture(int width,
                                                              int height,
                                                              bool manualMipmaps = false,
                                                              TextureFilteringMode filteringMode = TextureFilteringMode.Linear,
                                                              Color4? initialisationColour = null)
            => new VeldridTexture(this, width, height, TexturePixelFormat.R8G8B8A8Float, manualMipmaps, filteringMode, initialisationColour);

        protected override INativeTexture CreateNativeVideoTexture(int width, int height)
            => new VeldridVideoTexture(this, width, height);

        internal IStagingBuffer<T> CreateStagingBuffer<T>(uint count)
            where T : unmanaged
        {
            switch (FrameworkEnvironment.StagingBufferType)
            {
                case 0:
                    return new ManagedStagingBuffer<T>(this, count);

                case 1:
                    return new PersistentStagingBuffer<T>(this, count);

                case 2:
                    return new DeferredStagingBuffer<T>(this, count);

                default:
                    switch (Device.BackendType)
                    {
                        case GraphicsBackend.Direct3D11:
                        case GraphicsBackend.Vulkan:
                            return new PersistentStagingBuffer<T>(this, count);

                        default:
                        // Metal uses a more optimal path that elides a Blit Command Encoder.
                        case GraphicsBackend.Metal:
                        // OpenGL backends need additional work to support coherency and persistently mapped buffers.
                        case GraphicsBackend.OpenGL:
                        case GraphicsBackend.OpenGLES:
                            return new ManagedStagingBuffer<T>(this, count);
                    }
            }
        }
    }
}
