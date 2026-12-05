// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Graphics.Rendering.Vertices;

namespace osu.Framework.Graphics.Rendering
{
    internal interface IGlyphTextureArrayRenderer : IRenderer
    {
        bool SupportsGlyphTextureArrays { get; }

        IVertexBatch<GlyphArrayVertex2D> GlyphArrayBatch { get; }

        IGlyphTextureArray CreateGlyphTextureArray(int width, int height, uint layers);
    }
}
