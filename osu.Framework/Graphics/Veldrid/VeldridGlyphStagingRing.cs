// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid.Pipelines;
using Veldrid;
using Texture = Veldrid.Texture;

namespace osu.Framework.Graphics.Veldrid
{
    /// <summary>
    /// Staging textures for glyph page copies. A texture is reused only after the GPU can no longer be reading it.
    /// When a frame slot reaches its small-texture limit, further glyphs share a page-sized staging texture using their non-overlapping atlas coordinates.
    /// </summary>
    internal sealed class VeldridGlyphStagingRing : IDisposable
    {
        internal const int RETAINED_TEXTURES = 8;
        internal const int MAX_TEXTURES = 32;
        private const int retained_page_textures = 4;
        private const int default_frames_in_flight = 3;

        private readonly GraphicsPipeline pipeline;
        private readonly List<SlotTexture>[] slots;
        private readonly bool submitFenceSignalsGpuCompletion;
        private readonly int frameDelay;
        private int currentSlot;
        private ulong currentFrameIndex;

        public VeldridGlyphStagingRing(GraphicsPipeline pipeline)
        {
            this.pipeline = pipeline;
            int requestedSlots = FrameworkEnvironment.VertexBufferCount ?? default_frames_in_flight;
            submitFenceSignalsGpuCompletion = SubmitFenceSignalsGpuCompletion(pipeline.Device.BackendType);
            frameDelay = StagingReuseFrameDelay(requestedSlots);
            // A slot is inspected again only after slots.Length frames. Keep that cadence at least as long as the retire delay.
            int slotCount = StagingRingSlotCount(requestedSlots, submitFenceSignalsGpuCompletion);
            slots = new List<SlotTexture>[slotCount];

            for (int i = 0; i < slotCount; i++)
                slots[i] = new List<SlotTexture>();
        }

        public void BeginFrame(ulong frameIndex)
        {
            currentFrameIndex = frameIndex;
            currentSlot = (int)(frameIndex % (ulong)slots.Length);
            trimCompleted(slots[currentSlot]);
        }

        public bool TryGet(Texture destination, int x, int y, int width, int height, PixelFormat format, out Texture texture, out int sourceX, out int sourceY)
        {
            List<SlotTexture> slot = slots[currentSlot];

            for (int i = slot.Count - 1; i >= 0; i--)
            {
                SlotTexture existing = slot[i];

                if (!existing.IsPageTexture || !ReferenceEquals(existing.Destination, destination) || existing.Texture.Format != format)
                    continue;

                if (existing.ExecutionIndex == pipeline.CurrentExecution)
                {
                    texture = existing.Texture;
                    sourceX = x;
                    sourceY = y;
                    return true;
                }

                if (canRetire(existing))
                {
                    slot[i] = existing with { ExecutionIndex = pipeline.CurrentExecution, FrameIndex = currentFrameIndex };
                    texture = existing.Texture;
                    sourceX = x;
                    sourceY = y;
                    GlyphUploadDiagnostics.TotalStagingSlotRecycled++;
                    return true;
                }
            }

            int reusableSlotIndex = -1;

            for (int i = 0; i < slot.Count; i++)
            {
                SlotTexture candidate = slot[i];

                if (candidate.IsPageTexture
                    || !canRetire(candidate)
                    || !fits(candidate, width, height, format))
                    continue;

                reusableSlotIndex = i;
                break;
            }

            if (reusableSlotIndex >= 0)
            {
                SlotTexture existing = slot[reusableSlotIndex];
                slot[reusableSlotIndex] = existing with { ExecutionIndex = pipeline.CurrentExecution, FrameIndex = currentFrameIndex };
                GlyphUploadDiagnostics.TotalStagingSlotRecycled++;
                texture = existing.Texture;
                sourceX = 0;
                sourceY = 0;
                return true;
            }

            int smallTextureCount = 0;

            foreach (SlotTexture existing in slot)
            {
                if (!existing.IsPageTexture)
                    smallTextureCount++;
            }

            if (smallTextureCount < MAX_TEXTURES)
            {
                texture = create(width, height, format);
                slot.Add(new SlotTexture(texture, pipeline.CurrentExecution, currentFrameIndex, null, IsPageTexture: false));
                sourceX = 0;
                sourceY = 0;
                return true;
            }

            GlyphUploadDiagnostics.TotalPageStagingFallbacks++;
            texture = create((int)destination.Width, (int)destination.Height, format);
            slot.Add(new SlotTexture(texture, pipeline.CurrentExecution, currentFrameIndex, destination, IsPageTexture: true));
            sourceX = x;
            sourceY = y;
            return true;
        }

        internal static bool SubmitFenceSignalsGpuCompletion(GraphicsBackend backend)
            => backend is GraphicsBackend.Vulkan or GraphicsBackend.Metal;

        internal static int StagingReuseFrameDelay(int slotCount)
            => Math.Max(slotCount, IRenderer.MAX_GPU_QUEUED_FRAMES);

        internal static int StagingRingSlotCount(int requestedSlotCount, bool submitFenceSignalsGpuCompletion)
            => submitFenceSignalsGpuCompletion ? requestedSlotCount : StagingReuseFrameDelay(requestedSlotCount);

        internal static int FindReusableIndex(ReadOnlySpan<StagingTextureState> textures, ulong completed, int width, int height, int format)
        {
            for (int i = 0; i < textures.Length; i++)
            {
                if (IsReusable(textures[i], completed, width, height, format))
                    return i;
            }

            return -1;
        }

        internal static bool IsReusable(StagingTextureState candidate, ulong completed, int width, int height, int format)
            => candidate.ExecutionIndex <= completed
               && candidate.Width >= width
               && candidate.Height >= height
               && candidate.Format == format;

        internal static bool CanRetire(ulong executionIndex, ulong frameIndex, ulong lastCompletedExecution, ulong currentFrameIndex,
                                       bool submitFenceSignalsGpuCompletion, int frameDelay)
        {
            // D3D11 and OpenGL set the submit fence as soon as the command list has been executed.
            // That is not a GPU completion event, so retirement waits for the renderer's queued-frame window.
            if (!submitFenceSignalsGpuCompletion)
                return currentFrameIndex >= frameIndex + (ulong)frameDelay;

            return executionIndex <= lastCompletedExecution;
        }

        internal static bool CanTrimSurplus(ulong executionIndex, ulong frameIndex, ulong lastCompletedExecution, ulong currentFrameIndex,
                                            bool submitFenceSignalsGpuCompletion, int frameDelay)
            => CanRetire(executionIndex, frameIndex, lastCompletedExecution, currentFrameIndex, submitFenceSignalsGpuCompletion, frameDelay);

        private bool canRetire(SlotTexture candidate)
            => CanRetire(candidate.ExecutionIndex, candidate.FrameIndex, pipeline.LastCompletedExecution, currentFrameIndex,
                submitFenceSignalsGpuCompletion, frameDelay);

        private static bool fits(SlotTexture candidate, int width, int height, PixelFormat format)
            => candidate.Texture.Width >= width
               && candidate.Texture.Height >= height
               && candidate.Texture.Format == format;

        private void trimCompleted(List<SlotTexture> slot)
        {
            int retainedSmallTextures = 0;
            int retainedPageTextures = 0;

            for (int i = slot.Count - 1; i >= 0; i--)
            {
                SlotTexture candidate = slot[i];

                if (!CanTrimSurplus(candidate.ExecutionIndex, candidate.FrameIndex, pipeline.LastCompletedExecution, currentFrameIndex,
                        submitFenceSignalsGpuCompletion, frameDelay))
                    continue;

                if (candidate.IsPageTexture
                        ? retainedPageTextures++ < retained_page_textures
                        : retainedSmallTextures++ < RETAINED_TEXTURES)
                    continue;

                candidate.Texture.Dispose();
                slot.RemoveAt(i);
            }
        }

        internal static bool ShouldTrimAt(int index, ulong executionIndex, ulong completed)
            => index >= RETAINED_TEXTURES && executionIndex <= completed;

        internal static int TrimCompletedCount(ReadOnlySpan<ulong> executionIndexes, ulong completed)
        {
            int count = executionIndexes.Length;

            for (int i = count - 1; i >= 0; i--)
            {
                if (!ShouldTrimAt(i, executionIndexes[i], completed))
                    continue;

                count--;
            }

            return count;
        }

        internal static int TrimFrameDelayedCount(ReadOnlySpan<ulong> frameIndexes, ulong currentFrameIndex, int frameDelay)
        {
            int count = frameIndexes.Length;
            int retained = 0;

            for (int i = count - 1; i >= 0; i--)
            {
                if (!CanTrimSurplus(0, frameIndexes[i], lastCompletedExecution: ulong.MaxValue, currentFrameIndex, submitFenceSignalsGpuCompletion: false, frameDelay))
                    continue;

                if (retained++ < RETAINED_TEXTURES)
                    continue;

                count--;
            }

            return count;
        }

        private Texture create(int width, int height, PixelFormat format)
        {
            var description = TextureDescription.Texture2D((uint)Math.Max(width, 1), (uint)Math.Max(height, 1), 1, 1, format,
                TextureUsage.Staging);
            return pipeline.Factory.CreateTexture(ref description);
        }

        public void Dispose()
        {
            foreach (List<SlotTexture> slot in slots)
            {
                foreach (SlotTexture texture in slot)
                    texture.Texture.Dispose();

                slot.Clear();
            }
        }

        internal readonly record struct SlotTexture(Texture Texture, ulong ExecutionIndex, ulong FrameIndex, Texture? Destination, bool IsPageTexture);

        internal readonly record struct StagingTextureState(ulong ExecutionIndex, int Width, int Height, int Format);
    }
}
