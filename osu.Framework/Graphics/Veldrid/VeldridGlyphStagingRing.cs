// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics.Veldrid.Pipelines;
using osu.Framework.Platform;
using Veldrid;

namespace osu.Framework.Graphics.Veldrid
{
    /// <summary>
    /// Staging textures for glyph page copies. A CPU frame slot is reused only after the execution
    /// that last copied from it has signaled. Until then a new texture is allocated instead of
    /// overwriting memory the GPU may still be reading.
    /// </summary>
    internal sealed class VeldridGlyphStagingRing : IDisposable
    {
        private const int default_frames_in_flight = 3;

        private readonly GraphicsPipeline pipeline;
        private readonly List<SlotTexture>[] slots;
        private readonly int[] nextIndex;
        private int currentSlot;
        private bool recycleCurrentSlot;

        public VeldridGlyphStagingRing(GraphicsPipeline pipeline)
        {
            this.pipeline = pipeline;
            int slotCount = FrameworkEnvironment.VertexBufferCount ?? default_frames_in_flight;
            slots = new List<SlotTexture>[slotCount];
            nextIndex = new int[slotCount];

            for (int i = 0; i < slotCount; i++)
                slots[i] = new List<SlotTexture>();
        }

        public void BeginFrame(ulong frameIndex)
        {
            currentSlot = (int)(frameIndex % (ulong)slots.Length);

            List<SlotTexture> slot = slots[currentSlot];
            ulong completed = pipeline.LastCompletedExecution;
            recycleCurrentSlot = true;

            for (int i = 0; i < slot.Count; i++)
            {
                if (slot[i].ExecutionIndex <= completed)
                    continue;

                recycleCurrentSlot = false;
                osu.Framework.Graphics.Textures.GlyphUploadDiagnostics.StagingReuseBlocked++;
                return;
            }

            if (slot.Count > 0)
                osu.Framework.Graphics.Textures.GlyphUploadDiagnostics.StagingSlotRecycled++;

            for (int i = slot.Count - 1; i >= Math.Max(nextIndex[currentSlot], 8); i--)
            {
                slot[i].Texture.Dispose();
                slot.RemoveAt(i);
            }

            nextIndex[currentSlot] = 0;
        }

        public Texture Get(int width, int height, PixelFormat format)
        {
            List<SlotTexture> slot = slots[currentSlot];

            if (!recycleCurrentSlot)
            {
                Texture extra = create(width, height, format);
                slot.Add(new SlotTexture(extra, pipeline.CurrentExecution));
                return extra;
            }

            int index = nextIndex[currentSlot];

            if (index < slot.Count)
            {
                Texture existing = slot[index].Texture;

                if (existing.Width >= width && existing.Height >= height && existing.Format == format)
                {
                    slot[index] = new SlotTexture(existing, pipeline.CurrentExecution);
                    nextIndex[currentSlot] = index + 1;
                    return existing;
                }

                existing.Dispose();
                Texture replacement = create(width, height, format);
                slot[index] = new SlotTexture(replacement, pipeline.CurrentExecution);
                nextIndex[currentSlot] = index + 1;
                return replacement;
            }

            Texture created = create(width, height, format);
            slot.Add(new SlotTexture(created, pipeline.CurrentExecution));
            nextIndex[currentSlot] = slot.Count;
            return created;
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

        private readonly record struct SlotTexture(Texture Texture, ulong ExecutionIndex);
    }
}
