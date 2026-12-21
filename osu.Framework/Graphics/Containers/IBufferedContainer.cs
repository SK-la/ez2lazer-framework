// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Graphics.Textures;
using osuTK;

namespace osu.Framework.Graphics.Containers
{
    public interface IBufferedContainer : IContainer
    {
        Vector2 BlurSigma { get; set; }

        float GrayscaleStrength { get; set; }

        /// <summary>
        /// Local reconstruction kernel used when this container's framebuffer is blitted at a non-1:1 scale.
        /// <see cref="TextureResampling.Inherit"/> follows <see cref="Configuration.FrameworkSetting.TextureResampling"/>.
        /// </summary>
        TextureResampling Resampling
        {
            get => TextureResampling.Inherit;
            set { }
        }
    }
}
