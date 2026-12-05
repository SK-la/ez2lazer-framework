// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Configuration
{
    /// <summary>
    /// Controls how glyphs used by <see cref="Graphics.Sprites.SpriteText"/> are stored and rendered.
    /// </summary>
    public enum GlyphRenderingMode
    {
        /// <summary>
        /// Uses the renderer's default glyph rendering path.
        /// </summary>
        Automatic,

        /// <summary>
        /// Uses the existing per-glyph texture path, including texture atlases where configured.
        /// </summary>
        RGBAGlyph,

        /// <summary>
        /// Requests the shared R8 glyph texture array where supported.
        /// </summary>
        R8Glyph,

        [Obsolete("Use RGBAGlyph.")]
        Legacy = RGBAGlyph,

        [Obsolete("Use R8Glyph.")]
        R8GlyphArray = R8Glyph,
    }
}
