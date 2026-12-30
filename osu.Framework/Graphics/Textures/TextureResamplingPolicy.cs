// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Graphics.Primitives;
using osuTK;

namespace osu.Framework.Graphics.Textures
{
    /// <summary>
    /// Resolves when a high-quality reconstruction kernel may replace hardware bilinear sampling.
    /// </summary>
    public static class TextureResamplingPolicy
    {
        /// <summary>
        /// Combines a local override with the global resampling mode.
        /// </summary>
        public static TextureResamplingMode Resolve(TextureResampling local, TextureResamplingMode global)
        {
            switch (local)
            {
                case TextureResampling.Linear:
                    return TextureResamplingMode.Linear;

                case TextureResampling.Bicubic:
                    return TextureResamplingMode.Bicubic;

                case TextureResampling.Lanczos2:
                    return TextureResamplingMode.Lanczos2;

                default:
                    return global;
            }
        }

        /// <summary>
        /// Whether <paramref name="mode"/> needs a reconstruction shader instead of the default linear path.
        /// </summary>
        public static bool RequiresShader(TextureResamplingMode mode) => mode != TextureResamplingMode.Linear;

        /// <summary>
        /// Whether <paramref name="texture"/> is allowed to use a 4×4 reconstruction kernel.
        /// Atlas pages, nearest-filtered textures and unavailable textures stay on the original path.
        /// </summary>
        public static bool CanUseHighQuality(Texture? texture)
        {
            if (texture?.Available != true)
                return false;

            if (texture.IsAtlasTexture)
                return false;

            return texture.FilteringMode != TextureFilteringMode.Nearest;
        }

        /// <summary>
        /// Whether the destination quad magnifies the sampled texel rectangle on either axis.
        /// </summary>
        public static bool IsUpscaling(Quad screenSpaceQuad, Vector2 sampledTexelSize)
        {
            float screenWidth = Vector2.Distance(screenSpaceQuad.TopLeft, screenSpaceQuad.TopRight);
            float screenHeight = Vector2.Distance(screenSpaceQuad.TopLeft, screenSpaceQuad.BottomLeft);

            return screenWidth > sampledTexelSize.X + 0.5f || screenHeight > sampledTexelSize.Y + 0.5f;
        }

        /// <summary>
        /// Whether the destination rectangle magnifies a framebuffer of <paramref name="frameBufferSize"/>.
        /// </summary>
        public static bool IsUpscaling(Vector2 destinationSize, Vector2 frameBufferSize)
            => destinationSize.X > frameBufferSize.X + 0.5f || destinationSize.Y > frameBufferSize.Y + 0.5f;

        /// <summary>
        /// Selects the mode that should actually be used for a textured draw.
        /// </summary>
        public static TextureResamplingMode SelectMode(TextureResampling local, TextureResamplingMode global, Texture? texture, Quad screenSpaceQuad, Vector2 sampledTexelSize)
        {
            TextureResamplingMode mode = Resolve(local, global);

            if (!RequiresShader(mode) || !CanUseHighQuality(texture) || !IsUpscaling(screenSpaceQuad, sampledTexelSize))
                return TextureResamplingMode.Linear;

            return mode;
        }

        /// <summary>
        /// Selects the mode that should actually be used when blitting a framebuffer.
        /// </summary>
        public static TextureResamplingMode SelectFrameBufferMode(TextureResampling local, TextureResamplingMode global, Texture? texture, Vector2 frameBufferScale, Vector2 destinationSize, Vector2 frameBufferSize)
        {
            if (frameBufferScale == Vector2.One)
                return TextureResamplingMode.Linear;

            TextureResamplingMode mode = Resolve(local, global);

            // Framebuffer textures are never atlased. A missing texture still allows the kernel;
            // nearest filtering (pixel snapping) continues to use the original blit path.
            bool nearest = texture?.Available == true && texture.FilteringMode == TextureFilteringMode.Nearest;

            if (!RequiresShader(mode) || nearest || texture?.IsAtlasTexture == true || !IsUpscaling(destinationSize, frameBufferSize))
                return TextureResamplingMode.Linear;

            return mode;
        }

        /// <summary>
        /// The texel size of the region described by <paramref name="textureCoords"/> in display space.
        /// </summary>
        public static Vector2 SampledTexelSize(Texture texture, RectangleF textureCoords)
            => new Vector2(Math.Abs(textureCoords.Width), Math.Abs(textureCoords.Height)) * texture.ScaleAdjust;
    }
}
