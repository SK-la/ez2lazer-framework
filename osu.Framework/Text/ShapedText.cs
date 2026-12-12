// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using HarfBuzzSharp;
using osu.Framework.IO.Stores;

namespace osu.Framework.Text
{
    internal interface IShapedTextGlyphLookupStore
    {
        bool UseGlyphTextureArray { get; }

        bool TryShapeText(string? fontName, string text, out ShapedText shapedText);

        bool TryShapeText(string? fontName, string text, int paragraphLevel, out ShapedText shapedText);

        ITexturedCharacterGlyph? GetShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray);

        bool TryGetCachedShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray);
    }

    internal sealed class ShapedText
    {
        public IReadOnlyList<ShapedTextGlyph> Glyphs { get; }
        public string Text { get; }
        public int ParagraphLevel { get; }
        public bool IsTruncated { get; }
        public bool IsWrapped { get; }
        public bool ContainsUnshapedGlyphs { get; }
        public int TrailingNewLines { get; }

        public ShapedText(
            IReadOnlyList<ShapedTextGlyph> glyphs,
            string text,
            int paragraphLevel,
            bool isTruncated = false,
            bool isWrapped = false,
            bool containsUnshapedGlyphs = false,
            int trailingNewLines = 0)
        {
            Glyphs = glyphs;
            Text = text;
            ParagraphLevel = paragraphLevel;
            IsTruncated = isTruncated;
            IsWrapped = isWrapped;
            ContainsUnshapedGlyphs = containsUnshapedGlyphs;
            TrailingNewLines = trailingNewLines;
        }
    }

    internal readonly record struct FontShapingRun(
        FontStore Owner,
        OutlineGlyphStore Source,
        int Start,
        int Length,
        Script Script,
        Direction Direction,
        byte BidiLevel);

    internal readonly record struct ShapedTextGlyph(
        FontStore Owner,
        OutlineGlyphStore? Source,
        uint GlyphIndex,
        int Codepoint,
        int Cluster,
        int ClusterEnd,
        int ClusterId,
        byte BidiLevel,
        int ParagraphLevel,
        float XAdvance,
        float YAdvance,
        float XOffset,
        float YOffset,
        int NewLinesBefore = 0);
}
