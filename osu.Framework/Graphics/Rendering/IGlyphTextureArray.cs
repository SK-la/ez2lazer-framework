// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Graphics.Rendering
{
    internal interface IGlyphTextureArray : INativeTexture
    {
        bool TrySetRegionDataOwned(uint layer, int x, int y, int width, int height, byte[] coverage, Action? onUploaded = null);

        bool PrepareForUpload();

        void FlushPendingMipmaps();

        ulong LastSampledFrame { get; }

        bool SampledSinceLastUpload { get; }

        /// <summary>
        /// Whether the draw thread must wait for the GPU before writing this page.
        /// A completed submit is enough; a full device idle is not required once that submit has signaled.
        /// </summary>
        bool NeedsGpuIdleBeforeUpload { get; }

        bool ClosedForNewRegions { get; }

        void MarkSampled(ulong frameIndex);

        void ClearSampledFrame();
    }
}
