// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using osu.Framework.Development;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using Veldrid;
using PixelFormat = Veldrid.PixelFormat;
using Texture = Veldrid.Texture;

namespace osu.Framework.Graphics.Veldrid.Textures
{
    internal sealed class VeldridGlyphTextureArray : IVeldridTexture, IGlyphTextureArray
    {
        private readonly IVeldridRenderer renderer;
        private readonly uint layerCount;
        private readonly TextureFilteringMode filteringMode;
        private readonly uint mipLevelCount;
        private readonly long byteSize;
        private readonly Queue<LayerUpload> uploads = new Queue<LayerUpload>();
        private readonly VeldridTextureResources?[] resourcesArray = new VeldridTextureResources?[1];
        private NativeMemoryTracker.NativeMemoryLease? memoryLease;
        private bool disposed;
        private bool mipmapsPending;

        private VeldridTextureResources? resources
        {
            get => resourcesArray[0];
            set => resourcesArray[0] = value;
        }

        public IRenderer Renderer => renderer;

        TextureFilteringMode INativeTexture.FilteringMode => filteringMode;

        TexturePixelFormat INativeTexture.PixelFormat => TexturePixelFormat.R8Float;

        public string Identifier => !Available || resources == null ? "-" : resources.Texture.Name;

        public string Label { get; set; } = "GlyphTextureArray";

        public int MaxSize => renderer.MaxTextureSize;

        public int Width { get; set; }

        public int Height { get; set; }

        private int? mipLevel;

        public int? MipLevel
        {
            get => mipLevel;
            set
            {
                if (mipLevel == value)
                    return;

                mipLevel = value;

                resources?.Sampler = createSampler();
            }
        }

        public bool Available { get; private set; } = true;

        public ulong LastSampledFrame { get; private set; }

        public bool SampledSinceLastUpload { get; private set; }

        private ulong sampledExecution;

        public bool NeedsGpuIdleBeforeUpload
            => SampledSinceLastUpload && (sampledExecution == 0 || sampledExecution > renderer.LastCompletedExecution);

        public bool ClosedForNewRegions { get; private set; }

        public void MarkSampled(ulong frameIndex)
        {
            LastSampledFrame = frameIndex;
            SampledSinceLastUpload = true;
            sampledExecution = renderer.CurrentExecution;
        }

        public void ClearSampledFrame()
        {
            LastSampledFrame = 0;
            ClosedForNewRegions = false;
        }

        public bool PrepareForUpload()
        {
            lock (uploads)
            {
                if (uploads.Count == 0)
                    return false;

                ClosedForNewRegions = true;
                return true;
            }
        }

        ulong INativeTexture.TotalBindCount { get; set; }

        public bool BypassTextureUploadQueueing { get; set; }

        public bool UploadComplete
        {
            get
            {
                lock (uploads)
                    return uploads.Count == 0;
            }
        }

        internal static bool IsSupported(IVeldridRenderer renderer)
            => renderer.Device.GetPixelFormatSupport(PixelFormat.R8UNorm, TextureType.Texture2D, TextureUsage.Sampled | TextureUsage.GenerateMipmaps,
                   out PixelFormatProperties properties)
               && properties.MaxWidth >= GlyphTexturePool.DEFAULT_PAGE_SIZE
               && properties.MaxHeight >= GlyphTexturePool.DEFAULT_PAGE_SIZE
               && properties.MaxArrayLayers >= 1;

        public VeldridGlyphTextureArray(IVeldridRenderer renderer, int width, int height, uint layers, TextureFilteringMode filteringMode = TextureFilteringMode.Linear)
        {
            if (width <= 0 || width > renderer.MaxTextureSize)
                throw new ArgumentOutOfRangeException(nameof(width));

            if (height <= 0 || height > renderer.MaxTextureSize)
                throw new ArgumentOutOfRangeException(nameof(height));

            ArgumentOutOfRangeException.ThrowIfZero(layers);

            this.renderer = renderer;
            layerCount = layers;
            this.filteringMode = filteringMode;
            mipLevelCount = GlyphTextureArrayMipmaps.GetLevelCount(width, height);
            byteSize = GlyphTextureArrayMipmaps.GetByteSize(width, height, layers, mipLevelCount);
            Width = width;
            Height = height;
            BypassTextureUploadQueueing = true;
        }

        public void SetRegionData(uint layer, int x, int y, int width, int height, ReadOnlySpan<byte> coverage)
        {
            if (!TrySetRegionDataOwned(layer, x, y, width, height, coverage.ToArray()))
                throw new InvalidOperationException("Glyph page no longer accepts coverage writes.");
        }

        public bool TrySetRegionDataOwned(uint layer, int x, int y, int width, int height, byte[] coverage, Action? onUploaded = null)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(layer, layerCount);
            if (x < 0 || y < 0 || width <= 0 || height <= 0 || x > Width - width || y > Height - height)
                throw new ArgumentOutOfRangeException(nameof(width), "Coverage region must fit within the texture layer.");
            if (coverage.Length != checked(width * height))
                throw new ArgumentException("Coverage data length must match the update region.", nameof(coverage));

            lock (uploads)
            {
                ObjectDisposedException.ThrowIf(disposed || !Available, this);

                bool enqueue = uploads.Count == 0;

                uploads.Enqueue(new LayerUpload(layer, x, y, width, height, coverage, onUploaded));
                TextureUploadDrainer.LogIfQueueLarge(this, uploads.Count);

                if (enqueue && !BypassTextureUploadQueueing)
                    renderer.EnqueueTextureUpload(this);

                return true;
            }
        }

        public void SetLayerData(uint layer, ReadOnlySpan<byte> coverage)
            => SetRegionData(layer, 0, 0, Width, Height, coverage);

        public bool Upload()
        {
            if (!Available)
                return false;

            ThreadSafety.EnsureDrawThread();

            bool uploaded = false;

            lock (uploads)
            {
                if (uploads.Count == 0)
                {
                    ClosedForNewRegions = false;
                    return false;
                }

                ClosedForNewRegions = true;
            }

            bool pace = FontStore.ShouldPaceSampledGlyphUploads(SampledSinceLastUpload);
            long paceStart = Stopwatch.GetTimestamp();
            int paced = 0;

            while (tryPeekUpload(out LayerUpload? upload))
            {
                if (GlyphUploadPace.ShouldYield(pace, paced, paceStart))
                    break;

                ensureResources();

                if (!renderer.UpdateTextureArrayLayer(resources!.Texture, upload.Layer, upload.X, upload.Y, upload.Width, upload.Height, upload.Coverage))
                    break;

                paced++;

                lock (uploads)
                {
                    if (uploads.Count > 0 && uploads.Peek() == upload)
                        uploads.Dequeue();
                }

                upload.OnUploaded?.Invoke();
                renderer.TryBeginTextureUpload(upload.Width * upload.Height, true);
                uploaded = true;
            }

            bool uploadComplete = UploadComplete;

            if (!BypassTextureUploadQueueing && !uploadComplete)
                renderer.EnqueueTextureUpload(this);

            if (uploaded)
            {
                mipmapsPending = true;
                SampledSinceLastUpload = false;
            }

            lock (uploads)
            {
                if (uploads.Count == 0)
                    ClosedForNewRegions = false;
            }

            return uploaded;
        }

        public void FlushPendingMipmaps()
        {
            if (!mipmapsPending || !Available || !UploadComplete || resources == null)
                return;

            ThreadSafety.EnsureDrawThread();
            renderer.GenerateMipmaps(resources.Texture);
            mipmapsPending = false;
        }

        private bool tryPeekUpload([NotNullWhen(true)] out LayerUpload? upload)
        {
            lock (uploads)
            {
                if (uploads.Count == 0)
                {
                    upload = null;
                    return false;
                }

                upload = uploads.Peek();
                return true;
            }
        }

        private void ensureResources()
        {
            if (resources != null)
                return;

            ThreadSafety.EnsureDrawThread();
            var description = TextureDescription.Texture2D((uint)Width, (uint)Height, mipLevelCount, layerCount, PixelFormat.R8UNorm,
                TextureUsage.Sampled | TextureUsage.GenerateMipmaps);
            Texture texture = renderer.Factory.CreateTexture(ref description);
            resources = new VeldridTextureResources(renderer, texture, createSampler());
            memoryLease = NativeMemoryTracker.AddMemory(this, byteSize);
        }

        private Sampler createSampler()
            => renderer.Factory.CreateSampler(new SamplerDescription
            {
                AddressModeU = SamplerAddressMode.Clamp,
                AddressModeV = SamplerAddressMode.Clamp,
                AddressModeW = SamplerAddressMode.Clamp,
                Filter = filteringMode.ToSamplerFilter(),
                MinimumLod = (uint)(MipLevel ?? 0),
                MaximumLod = (uint)(MipLevel ?? ((int)mipLevelCount - 1)),
                MaximumAnisotropy = 0,
            });

        public IReadOnlyList<VeldridTextureResources> GetResourceList()
        {
            if (resources == null)
                return Array.Empty<VeldridTextureResources>();

            return resourcesArray!;
        }

        public int GetByteSize() => checked((int)byteSize);

        public void FlushUploads()
        {
            lock (uploads)
                uploads.Clear();

            mipmapsPending = false;
        }

        public void SetData(ITextureUpload upload)
            => throw new NotSupportedException("Glyph coverage arrays only accept byte coverage uploads.");

        public void Dispose()
        {
            lock (uploads)
            {
                if (disposed)
                    return;

                disposed = true;
            }

            renderer.ScheduleDisposal(static array =>
            {
                array.FlushUploads();
                array.memoryLease?.Dispose();
                array.memoryLease = null;
                array.resources?.Dispose();
                array.resources = null;
                array.Available = false;
            }, this);
        }

        private sealed record LayerUpload(uint Layer, int X, int Y, int Width, int Height, byte[] Coverage, Action? OnUploaded);
    }
}
