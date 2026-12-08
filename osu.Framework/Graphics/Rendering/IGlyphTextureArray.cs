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

        bool ClosedForNewRegions { get; }

        void MarkSampled(ulong frameIndex);

        void ClearSampledFrame();
    }
}
