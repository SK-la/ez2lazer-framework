// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Text;
using Meziantou.Framework;
using osu.Framework.Graphics.Sprites;
using osuTK;

namespace osu.Framework.Text
{
    public sealed class TruncatingTextBuilder : TextBuilder
    {
        /// <summary>
        /// Indicates whether <see cref="SpriteText.Text"/> has been visually truncated.
        /// </summary>
        public bool IsTruncated { get; private set; }

        private readonly char[]? neverFixedWidthCharacters;
        private readonly char fallbackCharacter;
        private readonly ITexturedGlyphLookupStore store;
        private readonly FontUsage font;
        private readonly bool useFontSizeAsHeight;
        private readonly Vector2 spacing;

        private bool addingEllipsis; // Only used temporarily during the addition of the ellipsis.

        internal string? EllipsisString { get; }

        /// <summary>
        /// Creates a new <see cref="TextBuilder"/>.
        /// </summary>
        /// <param name="store">The store from which glyphs are to be retrieved from.</param>
        /// <param name="font">The font to use for glyph lookups from <paramref name="store"/>.</param>
        /// <param name="ellipsisString">The string to be displayed if the text exceeds the allowable text area.</param>
        /// <param name="useFontSizeAsHeight">True to use the provided <see cref="font"/> size as the height for each line. False if the height of each individual glyph should be used.</param>
        /// <param name="startOffset">The offset at which characters should begin being added at.</param>
        /// <param name="spacing">The spacing between characters.</param>
        /// <param name="maxWidth">The maximum width of the resulting text bounds.</param>
        /// <param name="characterList">That list to contain all resulting <see cref="TextBuilderGlyph"/>s.</param>
        /// <param name="neverFixedWidthCharacters">The characters for which fixed width should never be applied.</param>
        /// <param name="fallbackCharacter">The character to use if a glyph lookup fails.</param>
        /// <param name="fixedWidthReferenceCharacter">The character to use to calculate the fixed width width. Defaults to 'm'.</param>
        public TruncatingTextBuilder(ITexturedGlyphLookupStore store,
                                     FontUsage font,
                                     float maxWidth,
                                     string? ellipsisString = null,
                                     bool useFontSizeAsHeight = true,
                                     Vector2 startOffset = default,
                                     Vector2 spacing = default,
                                     List<TextBuilderGlyph>? characterList = null,
                                     char[]? neverFixedWidthCharacters = null,
                                     char fallbackCharacter = '?',
                                     char fixedWidthReferenceCharacter = 'm')
            : base(store, font, maxWidth, useFontSizeAsHeight, startOffset, spacing, characterList, neverFixedWidthCharacters, fallbackCharacter, fixedWidthReferenceCharacter)
        {
            this.store = store;
            this.font = font;
            EllipsisString = ellipsisString;
            this.useFontSizeAsHeight = useFontSizeAsHeight;
            this.spacing = spacing;
            this.neverFixedWidthCharacters = neverFixedWidthCharacters;
            this.fallbackCharacter = fallbackCharacter;
        }

        public override void Reset()
        {
            base.Reset();

            IsTruncated = false;
        }

        protected override bool CanAddCharacters => (base.CanAddCharacters && !IsTruncated) || addingEllipsis;

        protected override bool HasAvailableSpace(float length) => base.HasAvailableSpace(length) || addingEllipsis;

        internal override ShapedText PrepareShapedTextForLayout(ShapedText shapedText)
        {
            if (shapedText.IsTruncated || MeasureShapedTextWidth(shapedText) <= ShapedTextMaxWidth)
                return shapedText;

            var clusterEnds = new List<int> { 0 };

            foreach (Range cluster in Unicode.EnumerateGraphemeClusters(shapedText.Text.AsSpan()))
                clusterEnds.Add(cluster.End.GetOffset(shapedText.Text.Length));

            int minimum = 0;
            int maximum = clusterEnds.Count - 1;
            int bestIndex = -1;
            ShapedText? bestCandidate = null;

            while (minimum <= maximum)
            {
                int candidateIndex = minimum + (maximum - minimum) / 2;

                if (!tryShapeCandidate(shapedText, clusterEnds, candidateIndex, out ShapedText candidate))
                    return shapedText;

                if (MeasureShapedTextWidth(candidate) <= ShapedTextMaxWidth)
                {
                    bestIndex = candidateIndex;
                    bestCandidate = candidate;
                    minimum = candidateIndex + 1;
                }
                else
                {
                    maximum = candidateIndex - 1;
                }
            }

            if (bestIndex >= 0 && bestCandidate != null)
            {
                int correctionEnd = Math.Min(clusterEnds.Count - 1, bestIndex + 4);

                for (int i = bestIndex + 1; i <= correctionEnd; i++)
                {
                    if (!tryShapeCandidate(shapedText, clusterEnds, i, out ShapedText candidate))
                        break;

                    if (MeasureShapedTextWidth(candidate) <= ShapedTextMaxWidth)
                    {
                        bestCandidate = candidate;
                    }
                }

                return new ShapedText(bestCandidate.Glyphs, bestCandidate.Text, bestCandidate.ParagraphLevel, isTruncated: true);
            }

            return new ShapedText(new List<ShapedTextGlyph>(), string.Empty, shapedText.ParagraphLevel, isTruncated: true);
        }

        private bool tryShapeCandidate(ShapedText source, List<int> clusterEnds, int clusterEndIndex, out ShapedText candidate)
        {
            int contentEnd = clusterEnds[clusterEndIndex];

            if (!string.IsNullOrEmpty(EllipsisString))
                contentEnd = trimTrailingWhitespace(source.Text, clusterEnds, clusterEndIndex);

            string candidateText = source.Text[..contentEnd] + EllipsisString;

            if (candidateText.Length == 0)
            {
                candidate = new ShapedText(new List<ShapedTextGlyph>(), string.Empty, source.ParagraphLevel);
                return true;
            }

            return candidateText.IndexOfAny(['\r', '\n']) >= 0
                ? TryShapeText(candidateText, out candidate)
                : TryShapeText(candidateText, source.ParagraphLevel, out candidate);
        }

        private static int trimTrailingWhitespace(string text, List<int> clusterEnds, int clusterEndIndex)
        {
            int end = clusterEnds[clusterEndIndex];

            while (clusterEndIndex > 0)
            {
                int clusterStart = clusterEnds[clusterEndIndex - 1];
                bool isWhitespace = true;

                foreach (Rune rune in text.AsSpan(clusterStart, end - clusterStart).EnumerateRunes())
                {
                    if (Rune.IsWhiteSpace(rune) && rune.Value is not ('\r' or '\n'))
                        continue;

                    isWhitespace = false;
                    break;
                }

                if (!isWhitespace)
                    break;

                end = clusterStart;
                clusterEndIndex--;
            }

            return end;
        }

        internal void MarkTruncated() => IsTruncated = true;

        protected override void OnWidthExceeded()
        {
            if (addingEllipsis)
                return;

            addingEllipsis = true;

            try
            {
                if (string.IsNullOrEmpty(EllipsisString))
                    return;

                var builder = new TextBuilder(
                    store,
                    font,
                    float.MaxValue,
                    useFontSizeAsHeight,
                    Vector2.Zero,
                    spacing,
                    neverFixedWidthCharacters: neverFixedWidthCharacters,
                    fallbackCharacter: fallbackCharacter);
                builder.AddText(EllipsisString);

                if (builder.Characters.Count == 0)
                    return;

                float ellipsisWidth = builder.Bounds.X;
                TextBuilderGlyph firstEllipsisGlyph = builder.Characters[0];

                while (true)
                {
                    RemoveLastCharacter();

                    if (Characters.Count == 0)
                        break;

                    if (Characters[^1].IsWhiteSpace())
                        continue;

                    if (base.HasAvailableSpace(firstEllipsisGlyph.GetKerning(Characters[^1]) + spacing.X + ellipsisWidth))
                        break;
                }

                AddText(EllipsisString);
            }
            finally
            {
                addingEllipsis = false;
                IsTruncated = true;
            }
        }
    }
}
