// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Configuration;
using osu.Framework.Graphics.OpenGL;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Deferred;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.Platform;

namespace osu.Framework.Graphics.Textures
{
    internal static class GlyphTextureArrayPolicy
    {
        internal static bool ShouldUseSharedPool(IRenderer renderer, GlyphRenderingMode mode)
        {
            if (mode == GlyphRenderingMode.RGBAGlyph)
                return false;

            if (renderer.MaxTextureSize < GlyphTexturePool.DEFAULT_PAGE_SIZE)
                return false;

            if (renderer is not IGlyphTextureArrayRenderer glyphRenderer || !glyphRenderer.SupportsGlyphTextureArrays)
                return false;

            return mode switch
            {
                GlyphRenderingMode.R8Glyph => true,
                _ => isDefaultSpriteTextGlyphArrayPath(renderer),
            };
        }

        private static bool isDefaultSpriteTextGlyphArrayPath(IRenderer renderer)
        {
            switch (renderer)
            {
                case VeldridRenderer { SurfaceType: GraphicsSurfaceType.Direct3D11 }:
                case GLRenderer:
                    return true;

                case DeferredRenderer deferred when deferred.VeldridDevice.SurfaceType == GraphicsSurfaceType.Direct3D11:
                    return true;

                default:
                    return false;
            }
        }
    }
}
