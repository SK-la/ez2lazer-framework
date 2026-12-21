// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;

namespace osu.Framework.Graphics.Video
{
    /// <summary>
    /// A sprite which holds a video with a custom conversion matrix.
    /// </summary>
    internal partial class VideoSprite : Sprite
    {
        private readonly Video video;

        public VideoSprite(Video video)
        {
            this.video = video;
        }

        [BackgroundDependencyLoader]
        private void load(ShaderManager shaders)
        {
            linearVideoShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.VIDEO);
            bicubicVideoShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.VIDEO_BICUBIC);
            lanczosVideoShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.VIDEO_LANCZOS2);
            TextureShader = linearVideoShader;
        }

        private IShader linearVideoShader = null!;
        private IShader bicubicVideoShader = null!;
        private IShader lanczosVideoShader = null!;

        internal new IShader GetResamplingShader(TextureResamplingMode mode)
        {
            switch (mode)
            {
                case TextureResamplingMode.Bicubic:
                    return bicubicVideoShader ?? TextureShader;

                case TextureResamplingMode.Lanczos2:
                    return lanczosVideoShader ?? TextureShader;

                default:
                    return TextureShader;
            }
        }

        internal bool UsesDefaultVideoShader => ReferenceEquals(TextureShader, linearVideoShader);

        protected override DrawNode CreateDrawNode() => new VideoSpriteDrawNode(video);
    }
}
