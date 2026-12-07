// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid.Pipelines;
using osu.Framework.Platform;
using Veldrid;
using Texture = Veldrid.Texture;

namespace osu.Framework.Graphics.Veldrid
{
    /// <summary>
    /// Staging textures for glyph page copies. A texture is reused only after the execution that last
    /// copied from it has signaled. A slot can hold other copies that are still in flight; those are
    /// left alone. New textures stop once the slot is full, and the caller keeps the upload queued.
    /// </summary>
    internal sealed class VeldridGlyphStagingRing : IDisposable
    {
        internal const int retained_textures = 8;
        internal const int max_textures = 32;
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

        public bool TryGet(int width, int height, PixelFormat format, out Texture texture)
        {
            List<SlotTexture> slot = slots[currentSlot];
            Span<StagingTextureState> states = stackalloc StagingTextureState[slot.Count];

            for (int i = 0; i < slot.Count; i++)
                states[i] = new StagingTextureState(slot[i].ExecutionIndex, (int)slot[i].Texture.Width, (int)slot[i].Texture.Height, (int)slot[i].Texture.Format);

            int reusable = FindReusableIndex(states, pipeline.LastCompletedExecution, width, height, (int)format);

            if (reusable >= 0)
            {
                SlotTexture existing = slot[reusable];
                slot[reusable] = new SlotTexture(existing.Texture, pipeline.CurrentExecution);
                GlyphUploadDiagnostics.StagingSlotRecycled++;
                texture = existing.Texture;
                return true;
            }

            if (slot.Count >= max_textures)
            {
                GlyphUploadDiagnostics.StagingReuseBlocked++;
                texture = null!;
                return false;
            }

            texture = create(width, height, format);
            slot.Add(new SlotTexture(texture, pipeline.CurrentExecution));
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
            for (int i = slot.Count - 1; i >= 0; i--)
            {
                if (!ShouldTrimAt(i, slot[i].ExecutionIndex, completed))
                    continue;

                slot[i].Texture.Dispose();
                slot.RemoveAt(i);
            }
        }

        internal static bool ShouldTrimAt(int index, ulong executionIndex, ulong completed)
            => index >= retained_textures && executionIndex <= completed;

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

        internal readonly record struct SlotTexture(Texture Texture, ulong ExecutionIndex);

        internal readonly record struct StagingTextureState(ulong ExecutionIndex, int Width, int Height, int Format);
    }
}
