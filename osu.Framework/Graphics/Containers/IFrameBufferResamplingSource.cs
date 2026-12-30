// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;

namespace osu.Framework.Graphics.Containers
{
    /// <summary>
    /// Provides the resampling state used when a buffered drawable is blitted.
    /// </summary>
    internal interface IFrameBufferResamplingSource
    {
        TextureResampling Resampling { get; }

        TextureResamplingMode GlobalResamplingMode { get; }

        bool UsesDefaultTextureShader { get; }

        IShader GetResamplingShader(TextureResamplingMode mode);
    }
}
