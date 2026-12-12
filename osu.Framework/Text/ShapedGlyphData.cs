// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Text
{
    internal readonly record struct ShapedGlyphData(
        uint GlyphIndex,
        int Cluster,
        int ClusterId,
        byte BidiLevel,
        int ParagraphLevel,
        int Sequence,
        float XAdvance,
        float YAdvance,
        float XOffset,
        float YOffset);
}
