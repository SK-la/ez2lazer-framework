// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.ComponentModel;

namespace osu.Framework.Graphics.Textures
{
    /// <summary>
    /// Local resampling override for a drawable. <see cref="Inherit"/> follows <see cref="Configuration.FrameworkSetting.TextureResampling"/>.
    /// </summary>
    public enum TextureResampling
    {
        /// <summary>
        /// Use the global <see cref="TextureResamplingMode"/>.
        /// </summary>
        [Description("Inherit")]
        Inherit,

        /// <summary>
        /// Force hardware bilinear sampling.
        /// </summary>
        [Description("Linear")]
        Linear,

        /// <summary>
        /// Force Catmull-Rom bicubic reconstruction.
        /// </summary>
        [Description("Bicubic")]
        Bicubic,

        /// <summary>
        /// Force Lanczos-2 reconstruction.
        /// </summary>
        [Description("Lanczos2")]
        Lanczos2,
    }
}
