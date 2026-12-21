// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.ComponentModel;

namespace osu.Framework.Graphics.Textures
{
    /// <summary>
    /// Selects the reconstruction kernel used when a texture is magnified.
    /// This is independent of <see cref="TextureFilteringMode"/>, which only controls the hardware sampler.
    /// </summary>
    public enum TextureResamplingMode
    {
        /// <summary>
        /// Hardware bilinear sampling. This is the default and matches previous framework behaviour.
        /// </summary>
        [Description("Linear")]
        Linear,

        /// <summary>
        /// Catmull-Rom bicubic reconstruction.
        /// </summary>
        [Description("Bicubic")]
        Bicubic,

        /// <summary>
        /// Lanczos-2 reconstruction.
        /// </summary>
        [Description("Lanczos2")]
        Lanczos2,
    }
}
