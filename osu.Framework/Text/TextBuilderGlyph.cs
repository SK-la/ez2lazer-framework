// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Runtime.CompilerServices;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Textures;

namespace osu.Framework.Text
{
    /// <summary>
    /// A <see cref="ITexturedCharacterGlyph"/> provided as final output from a <see cref="TextBuilder"/>.
    /// </summary>
    public struct TextBuilderGlyph : ITexturedCharacterGlyph
    {
        public readonly Texture Texture => Glyph.Texture;

        public readonly float XOffset => fixedWidth != null
            ? (fixedWidth.Value - Glyph.Width) / 2 * textSize
            : (hasShapingData ? shapedXOffset : Glyph.XOffset) * textSize;

        public readonly float XAdvance => (fixedWidth ?? (hasShapingData ? shapedXAdvance : Glyph.XAdvance)) * textSize;
        public readonly float Width => Glyph.Width * textSize;
        public readonly int Codepoint => Glyph.Codepoint;
        public readonly char Character => Glyph.Character;

        public readonly float YOffset
        {
            get
            {
                if (useFontSizeAsHeight)
                    return (hasShapingData ? shapedYOffset : Glyph.YOffset) * textSize;

                if (hasShapingData)
                    return shapingYOffset * textSize;

                return 0;
            }
        }

        public readonly float Baseline
        {
            get
            {
                if (useFontSizeAsHeight)
                    return Glyph.Baseline * textSize;

                if (hasShapingData)
                    return trimmedBaseline * textSize;

                return (Glyph.Baseline - Glyph.YOffset) * textSize;
            }
        }

        public readonly float Height
        {
            get
            {
                // Space characters typically have heights that exceed the height of all other characters in the font
                // Thus, the height is forced to 0 such that only non-whitespace character heights are considered
                if (Glyph.IsWhiteSpace())
                    return 0;

                return Glyph.Height * textSize;
            }
        }

        /// <summary>
        /// Whether this glyph already contains colour information and should not be tinted by the parent text colour.
        /// </summary>
        public readonly bool HasColour;

        /// <summary>
        /// The cached base glyph. Shaping offsets and advances are exposed by this struct's metric properties.
        /// </summary>
        public readonly ITexturedCharacterGlyph Glyph;

        /// <summary>
        /// The rectangle for the character to be drawn in.
        /// </summary>
        public RectangleF DrawRectangle { get; internal set; }

        /// <summary>
        /// The top position of the line where this glyph will be placed on.
        /// </summary>
        public float LinePosition { get; internal set; }

        /// <summary>
        /// Whether this is the first character on a new line.
        /// </summary>
        public bool OnNewLine { get; internal set; }

        internal int ClusterId { get; set; }
        internal int ClusterStart { get; }
        internal int ClusterEnd { get; }
        internal byte BidiLevel { get; set; }
        internal int ParagraphLevel { get; }
        internal int LayoutCodepoint { get; }

        private readonly float textSize;
        private readonly float? fixedWidth;
        private readonly bool useFontSizeAsHeight;
        private readonly bool hasShapingData;
        private readonly float shapedXOffset;
        private readonly float shapedXAdvance;
        private readonly float shapedYOffset;
        private readonly float shapingYOffset;
        private readonly float trimmedBaseline;

        internal TextBuilderGlyph(ITexturedCharacterGlyph glyph, float textSize, float? fixedWidth = null, bool useFontSizeAsHeight = true)
        {
            this = default;
            this.textSize = textSize;
            this.fixedWidth = fixedWidth;
            this.useFontSizeAsHeight = useFontSizeAsHeight;

            Glyph = glyph;
            HasColour = glyph is ITexturedGlyphColour textured && textured.HasColour;
            LayoutCodepoint = glyph.Codepoint;
        }

        internal TextBuilderGlyph(
            ITexturedCharacterGlyph glyph,
            ShapedTextGlyph shapedGlyph,
            int clusterId,
            byte bidiLevel,
            float textSize,
            bool useFontSizeAsHeight,
            bool useShapingData = true)
            : this(glyph, textSize, useFontSizeAsHeight: useFontSizeAsHeight)
        {
            if (useShapingData)
            {
                float scaleAdjust = shapedGlyph.Owner.ScaleAdjust;
                shapingYOffset = -shapedGlyph.YOffset / scaleAdjust;
                hasShapingData = true;
                shapedXOffset = glyph.XOffset + shapedGlyph.XOffset / scaleAdjust;
                shapedXAdvance = shapedGlyph.XAdvance / scaleAdjust;
                shapedYOffset = glyph.YOffset + shapingYOffset;
                trimmedBaseline = glyph.Baseline - glyph.YOffset;
            }

            ClusterId = clusterId;
            ClusterStart = shapedGlyph.Cluster;
            ClusterEnd = shapedGlyph.ClusterEnd;
            BidiLevel = bidiLevel;
            ParagraphLevel = shapedGlyph.ParagraphLevel;
            LayoutCodepoint = shapedGlyph.Codepoint;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly float GetKerning<T>(T lastGlyph)
            where T : ICharacterGlyph
            => fixedWidth != null || hasShapingData ? 0 : Glyph.GetKerning(lastGlyph);
    }
}
