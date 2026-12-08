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
using osuTK.Graphics.ES30;

namespace osu.Framework.Graphics.OpenGL.Textures
{
    internal sealed class GLGlyphTextureArray : IGlyphTextureArray
    {
        private readonly GLRenderer renderer;
        private readonly uint layerCount;
        private readonly TextureFilteringMode filteringMode;
        private readonly uint mipLevelCount;
        private readonly long byteSize;
        private readonly Queue<LayerUpload> uploads = new Queue<LayerUpload>();

        private int textureId;
        private NativeMemoryTracker.NativeMemoryLease? memoryLease;
        private bool disposed;
        private bool mipmapsPending;

        public IRenderer Renderer => renderer;

        TextureFilteringMode INativeTexture.FilteringMode => filteringMode;

        TexturePixelFormat INativeTexture.PixelFormat => TexturePixelFormat.R8Float;

        public string Identifier => !Available || textureId == 0 ? "-" : textureId.ToString();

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

                if (textureId == 0)
                    return;

                ThreadSafety.EnsureDrawThread();
                renderer.FlushCurrentBatch(FlushBatchSource.BindTexture);
                if (!renderer.BindTextureWithoutSampling(this))
                    return;

                GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinLod, mipLevel ?? 0);
                GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMaxLod, mipLevel ?? (int)mipLevelCount - 1);
            }
        }

        public bool Available { get; private set; } = true;

        public ulong LastSampledFrame { get; private set; }

        public bool SampledSinceLastUpload { get; private set; }

        public bool NeedsGpuIdleBeforeUpload => SampledSinceLastUpload;

        public bool ClosedForNewRegions { get; private set; }

        public void MarkSampled(ulong frameIndex)
        {
            LastSampledFrame = frameIndex;
            SampledSinceLastUpload = true;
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

        public int TextureId
        {
            get
            {
                ObjectDisposedException.ThrowIf(!Available, this);
                return textureId;
            }
        }

        public GLGlyphTextureArray(GLRenderer renderer, int width, int height, uint layers, TextureFilteringMode filteringMode = TextureFilteringMode.Linear)
        {
            if (width <= 0 || width > renderer.MaxTextureSize)
                throw new ArgumentOutOfRangeException(nameof(width));

            if (height <= 0 || height > renderer.MaxTextureSize)
                throw new ArgumentOutOfRangeException(nameof(height));

            ArgumentOutOfRangeException.ThrowIfZero(layers);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(layers, (uint)renderer.MaxGlyphTextureArrayLayers);

            this.renderer = renderer;
            layerCount = layers;
            this.filteringMode = filteringMode;
            mipLevelCount = GlyphTextureArrayMipmaps.GetLevelCount(width, height);
            byteSize = GlyphTextureArrayMipmaps.GetByteSize(width, height, layers, mipLevelCount);
            Width = width;
            Height = height;
            BypassTextureUploadQueueing = true;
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

        public void SetData(ITextureUpload upload)
            => throw new NotSupportedException("Glyph coverage arrays only accept byte coverage uploads.");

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

            if (!tryTakeUpload(out LayerUpload? upload))
            {
                if (!BypassTextureUploadQueueing && !UploadComplete)
                    renderer.EnqueueTextureUpload(this);

                return false;
            }

            int unpackAlignment = GL.GetInteger(GetPName.UnpackAlignment);
            int unpackRowLength = GL.GetInteger(GetPName.UnpackRowLength);
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            GL.PixelStore(PixelStoreParameter.UnpackRowLength, 0);

            bool pace = FontStore.ShouldPaceSampledGlyphUploads(SampledSinceLastUpload);
            long paceStart = Stopwatch.GetTimestamp();
            int paced = 0;

            try
            {
                do
                {
                    ensureTexture();
                    GL.BindTexture(TextureTarget.Texture2DArray, textureId);

                    unsafe
                    {
                        fixed (byte* coverage = upload.Coverage)
                        {
                            GL.TexSubImage3D(TextureTarget3d.Texture2DArray, 0, upload.X, upload.Y, (int)upload.Layer,
                                upload.Width, upload.Height, 1, PixelFormat.Red, PixelType.UnsignedByte, (IntPtr)coverage);
                        }
                    }

                    uploaded = true;
                    paced++;
                    upload.OnUploaded?.Invoke();

                    if (GlyphUploadPace.ShouldYield(pace, paced, paceStart))
                        break;
                } while (tryTakeUpload(out upload));
            }
            finally
            {
                GL.PixelStore(PixelStoreParameter.UnpackRowLength, unpackRowLength);
                GL.PixelStore(PixelStoreParameter.UnpackAlignment, unpackAlignment);
            }

            if (uploaded)
            {
                renderer.UnbindTexture();
                renderer.InvalidateVertexArrayBinding();
                mipmapsPending = true;
                SampledSinceLastUpload = false;
            }

            if (!BypassTextureUploadQueueing && !UploadComplete)
                renderer.EnqueueTextureUpload(this);

            lock (uploads)
            {
                if (uploads.Count == 0)
                    ClosedForNewRegions = false;
            }

            return uploaded;
        }

        public void FlushPendingMipmaps()
        {
            if (!mipmapsPending || !Available || !UploadComplete || textureId == 0)
                return;

            ThreadSafety.EnsureDrawThread();

            if (!renderer.BindTextureWithoutSampling(this))
                return;

            try
            {
                GL.GenerateMipmap(TextureTarget.Texture2DArray);
                mipmapsPending = false;
            }
            finally
            {
                renderer.UnbindTexture();
            }
        }

        private bool tryTakeUpload([NotNullWhen(true)] out LayerUpload? upload)
        {
            lock (uploads)
            {
                if (uploads.Count == 0 || !renderer.TryBeginTextureUpload(uploads.Peek().Width * uploads.Peek().Height, true))
                {
                    upload = null;
                    return false;
                }

                upload = uploads.Dequeue();
                return true;
            }
        }

        private void ensureTexture()
        {
            if (textureId != 0)
                return;

            int[] textures = new int[1];
            GL.GenTextures(1, textures);
            textureId = textures[0];

            renderer.BindTextureWithoutSampling(this);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureBaseLevel, 0);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMaxLevel, (int)mipLevelCount - 1);
            int minFilter = (int)(filteringMode == TextureFilteringMode.Linear ? All.LinearMipmapLinear : All.Nearest);
            int magFilter = (int)(filteringMode == TextureFilteringMode.Linear ? All.Linear : All.Nearest);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, minFilter);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, magFilter);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinLod, mipLevel ?? 0);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMaxLod, mipLevel ?? (int)mipLevelCount - 1);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
            GL.TexImage3D(TextureTarget3d.Texture2DArray, 0, TextureComponentCount.R8, Width, Height, (int)layerCount, 0,
                PixelFormat.Red, PixelType.UnsignedByte, IntPtr.Zero);

            memoryLease = NativeMemoryTracker.AddMemory(this, byteSize);
        }

        public void FlushUploads()
        {
            lock (uploads)
                uploads.Clear();

            mipmapsPending = false;
        }

        public int GetByteSize() => checked((int)byteSize);

        public void Dispose()
        {
            lock (uploads)
            {
                if (disposed)
                    return;

                disposed = true;
            }

            renderer.ScheduleDisposal(static texture =>
            {
                texture.FlushUploads();
                texture.memoryLease?.Dispose();
                texture.memoryLease = null;

                if (texture.textureId > 0)
                    GL.DeleteTextures(1, new[] { texture.textureId });

                texture.textureId = 0;
                texture.Available = false;
            }, this);
        }

        private sealed record LayerUpload(uint Layer, int X, int Y, int Width, int Height, byte[] Coverage, Action? OnUploaded);
    }
}
