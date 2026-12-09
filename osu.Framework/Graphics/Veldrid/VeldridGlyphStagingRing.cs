// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid.Pipelines;
using Veldrid;
using Texture = Veldrid.Texture;

namespace osu.Framework.Graphics.Veldrid
{
    /// <summary>
    /// Staging textures for glyph page copies. A texture is reused only after the execution that last
    /// copied from it has signaled. When a frame slot reaches its small-texture limit, further glyphs
    /// share a page-sized staging texture using their non-overlapping atlas coordinates.
    /// </summary>
    internal sealed class VeldridGlyphStagingRing : IDisposable
    {
        internal const int RETAINED_TEXTURES = 8;
        internal const int MAX_TEXTURES = 32;
        private const int retained_page_textures = 4;
        private const int default_frames_in_flight = 3;

        private readonly GraphicsPipeline pipeline;
        private readonly List<SlotTexture>[] slots;
        private int currentSlot;

        public VeldridGlyphStagingRing(GraphicsPipeline pipeline)
        {
            this.pipeline = pipeline;
            int slotCount = FrameworkEnvironment.VertexBufferCount ?? default_frames_in_flight;
            slots = new List<SlotTexture>[slotCount];

            for (int i = 0; i < slotCount; i++)
                slots[i] = new List<SlotTexture>();
        }

        public void BeginFrame(ulong frameIndex)
        {
            currentSlot = (int)(frameIndex % (ulong)slots.Length);
            trimCompleted(slots[currentSlot], pipeline.LastCompletedExecution);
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

                if (existing.ExecutionIndex <= pipeline.LastCompletedExecution)
                {
                    slot[i] = existing with { ExecutionIndex = pipeline.CurrentExecution };
                    texture = existing.Texture;
                    sourceX = x;
                    sourceY = y;
                    GlyphUploadDiagnostics.StagingSlotRecycled++;
                    return true;
                }
            }

            Span<StagingTextureState> states = stackalloc StagingTextureState[MAX_TEXTURES];
            int stateCount = 0;

            for (int i = 0; i < slot.Count; i++)
            {
                SlotTexture candidate = slot[i];

                if (candidate.IsPageTexture)
                    continue;

                states[stateCount++] = new StagingTextureState(candidate.ExecutionIndex, (int)candidate.Texture.Width, (int)candidate.Texture.Height,
                    (int)candidate.Texture.Format);
            }

            int reusable = FindReusableIndex(states[..stateCount], pipeline.LastCompletedExecution, width, height, (int)format);

            if (reusable >= 0)
            {
                SlotTexture existing = slot[reusable];
                slot[reusable] = existing with { ExecutionIndex = pipeline.CurrentExecution };
                GlyphUploadDiagnostics.StagingSlotRecycled++;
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
                slot.Add(new SlotTexture(texture, pipeline.CurrentExecution, null, IsPageTexture: false));
                sourceX = 0;
                sourceY = 0;
                return true;
            }

            GlyphUploadDiagnostics.StagingReuseBlocked++;
            texture = create((int)destination.Width, (int)destination.Height, format);
            slot.Add(new SlotTexture(texture, pipeline.CurrentExecution, destination, IsPageTexture: true));
            sourceX = x;
            sourceY = y;
            return true;
        }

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

        private static void trimCompleted(List<SlotTexture> slot, ulong completed)
        {
            int retainedSmallTextures = 0;
            int retainedPageTextures = 0;

            for (int i = slot.Count - 1; i >= 0; i--)
            {
                SlotTexture candidate = slot[i];

                if (candidate.ExecutionIndex > completed)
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

        internal readonly record struct SlotTexture(Texture Texture, ulong ExecutionIndex, Texture? Destination, bool IsPageTexture);

        internal readonly record struct StagingTextureState(ulong ExecutionIndex, int Width, int Height, int Format);
    }
}
