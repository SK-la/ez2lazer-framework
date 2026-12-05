// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Graphics.Rendering
{
    internal interface IGlyphTextureArray : INativeTexture
    {
        void SetRegionDataOwned(uint layer, int x, int y, int width, int height, byte[] coverage);

        void FlushPendingMipmaps();
    }
}
