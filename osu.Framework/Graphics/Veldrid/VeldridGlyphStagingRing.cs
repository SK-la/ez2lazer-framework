// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics.Veldrid.Pipelines;
using Veldrid;

namespace osu.Framework.Graphics.Veldrid
{
    /// <summary>
    /// Staging textures for glyph page copies, recycled by CPU frame index rather than Veldrid's
    /// D3D11 submit fence (which signals when the deferred/immediate list is executed, not when the GPU is done).
    /// </summary>
    internal sealed class VeldridGlyphStagingRing : IDisposable
    {
        private const int default_frames_in_flight = 3;

        private readonly GraphicsPipeline pipeline;
        private readonly List<Texture>[] slots;
        private readonly int[] nextIndex;
        private int currentSlot;

        public VeldridGlyphStagingRing(GraphicsPipeline pipeline)
        {
            this.pipeline = pipeline;
            int slotCount = FrameworkEnvironment.VertexBufferCount ?? default_frames_in_flight;
            slots = new List<Texture>[slotCount];
            nextIndex = new int[slotCount];

            for (int i = 0; i < slotCount; i++)
                slots[i] = new List<Texture>();
        }

        public void BeginFrame(ulong frameIndex)
        {
            currentSlot = (int)(frameIndex % (ulong)slots.Length);

            List<Texture> slot = slots[currentSlot];

            for (int i = slot.Count - 1; i >= Math.Max(nextIndex[currentSlot], 8); i--)
            {
                slot[i].Dispose();
                slot.RemoveAt(i);
            }

            nextIndex[currentSlot] = 0;
        }

        public Texture Get(int width, int height, PixelFormat format)
        {
            List<Texture> slot = slots[currentSlot];
            int index = nextIndex[currentSlot];

            if (index < slot.Count)
            {
                Texture existing = slot[index];

                if (existing.Width >= width && existing.Height >= height && existing.Format == format)
                {
                    nextIndex[currentSlot] = index + 1;
                    return existing;
                }

                existing.Dispose();
                Texture replacement = create(width, height, format);
                slot[index] = replacement;
                nextIndex[currentSlot] = index + 1;
                return replacement;
            }

            Texture created = create(width, height, format);
            slot.Add(created);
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
            foreach (List<Texture> slot in slots)
            {
                foreach (Texture texture in slot)
                    texture.Dispose();

                slot.Clear();
            }
        }
    }
}
