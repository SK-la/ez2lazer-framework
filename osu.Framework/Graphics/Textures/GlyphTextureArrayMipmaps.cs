// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Graphics.Rendering;

namespace osu.Framework.Graphics.Textures
{
    internal static class GlyphTextureArrayMipmaps
    {
        public static uint GetLevelCount(int width, int height)
        {
            int levelCount = 1;
            int dimension = Math.Max(width, height);

            while (dimension > 1 && levelCount <= IRenderer.MAX_MIPMAP_LEVELS)
            {
                dimension /= 2;
                levelCount++;
            }

            return (uint)levelCount;
        }

        public static long GetByteSize(int width, int height, uint layers, uint mipLevels)
        {
            long byteSize = 0;

            for (uint level = 0; level < mipLevels; level++)
            {
                byteSize += (long)width * height * layers;
                width = Math.Max(1, width / 2);
                height = Math.Max(1, height / 2);
            }

            return byteSize;
        }
    }
}
