// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Configuration
{
    /// <summary>
    /// Selects how <see cref="Graphics.Sprites.SpriteText"/> stores glyph coverage in its <see cref="IO.Stores.FontStore"/>.
    /// Only applies when <see cref="Graphics.Sprites.SpriteText"/> uses the default texture shader.
    /// </summary>
    public enum GlyphRenderingMode
    {
        /// <summary>
        /// Let the framework choose the default <see cref="Graphics.Sprites.SpriteText"/> monochrome glyph path for the active renderer.
        /// When the shared R8 glyph pool is not used, glyphs are stored through the traditional font-store texture path.
        /// Eligible monochrome glyphs may still fall back per glyph when the pool is full or the glyph is ineligible.
        /// </summary>
        Automatic = 0,

        /// <summary>
        /// Always store glyphs through the font store texture path (per-glyph textures or texture atlas pages according to <see cref="IO.Stores.FontStore"/> construction).
        /// </summary>
        RGBAGlyph = 1,

        /// <summary>
        /// Prefer the shared R8 glyph texture array whenever the active renderer can support it, including before it becomes the <see cref="Automatic"/> default on a backend.
        /// </summary>
        R8Glyph = 2,

        [Obsolete("Use RGBAGlyph.")]
        Legacy = RGBAGlyph,

        [Obsolete("Use R8Glyph.")]
        R8GlyphArray = R8Glyph,
    }
}
