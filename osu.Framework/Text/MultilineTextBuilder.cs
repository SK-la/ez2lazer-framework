// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics.Sprites;
using osuTK;

namespace osu.Framework.Text
{
    public sealed class MultilineTextBuilder : TextBuilder
    {
        private readonly record struct ShapedCluster(
            int Start,
            int End,
            float Advance,
            int NewLinesBefore,
            int ParagraphLevel);

        /// <summary>
        /// Creates a new <see cref="TextBuilder"/>.
        /// </summary>
        /// <param name="store">The store from which glyphs are to be retrieved from.</param>
        /// <param name="font">The font to use for glyph lookups from <paramref name="store"/>.</param>
        /// <param name="maxWidth">The maximum width of the resulting text bounds.</param>
        /// <param name="useFontSizeAsHeight">True to use the provided <paramref name="font"/> size as the height for each line. False if the height of each individual glyph should be used.</param>
        /// <param name="startOffset">The offset at which characters should begin being added at.</param>
        /// <param name="spacing">The spacing between characters.</param>
        /// <param name="characterList">That list to contain all resulting <see cref="TextBuilderGlyph"/>s.</param>
        /// <param name="neverFixedWidthCharacters">The characters for which fixed width should never be applied.</param>
        /// <param name="fallbackCharacter">The character to use if a glyph lookup fails.</param>
        /// <param name="fixedWidthReferenceCharacter">The character to use to calculate the fixed width width. Defaults to 'm'.</param>
        public MultilineTextBuilder(ITexturedGlyphLookupStore store,
                                    FontUsage font,
                                    float maxWidth,
                                    bool useFontSizeAsHeight = true,
                                    Vector2 startOffset = default,
                                    Vector2 spacing = default,
                                    List<TextBuilderGlyph>? characterList = null,
                                    char[]? neverFixedWidthCharacters = null,
                                    char fallbackCharacter = '?',
                                    char fixedWidthReferenceCharacter = 'm')
            : base(store, font, maxWidth, useFontSizeAsHeight, startOffset, spacing, characterList, neverFixedWidthCharacters, fallbackCharacter, fixedWidthReferenceCharacter)
        {
        }

        internal override ShapedText PrepareShapedTextForLayout(ShapedText shapedText)
        {
            if (shapedText.IsWrapped
                || shapedText.IsTruncated
                || shapedText.Glyphs.Count == 0
                || MeasureShapedTextWidth(shapedText) <= ShapedTextMaxWidth)
                return shapedText;

            var clusters = new List<ShapedCluster>();

            for (int start = 0; start < shapedText.Glyphs.Count;)
            {
                int end = start + 1;
                float advance = shapedText.Glyphs[start].XAdvance * Font.Size / shapedText.Glyphs[start].Owner.ScaleAdjust;

                while (end < shapedText.Glyphs.Count && shapedText.Glyphs[end].ClusterId == shapedText.Glyphs[start].ClusterId)
                {
                    advance += shapedText.Glyphs[end].XAdvance * Font.Size / shapedText.Glyphs[end].Owner.ScaleAdjust;
                    end++;
                }

                clusters.Add(new ShapedCluster(
                    shapedText.Glyphs[start].Cluster,
                    shapedText.Glyphs[start].ClusterEnd,
                    advance,
                    shapedText.Glyphs[start].NewLinesBefore,
                    shapedText.Glyphs[start].ParagraphLevel));
                start = end;
            }

            var wrappedGlyphs = new List<ShapedTextGlyph>(shapedText.Glyphs.Count);
            int paragraphStart = 0;
            int nextClusterId = 1;

            while (paragraphStart < clusters.Count)
            {
                int paragraphEnd = paragraphStart + 1;

                while (paragraphEnd < clusters.Count && clusters[paragraphEnd].NewLinesBefore == 0)
                    paragraphEnd++;

                int lineStart = paragraphStart;

                while (lineStart < paragraphEnd)
                {
                    int estimatedEnd = getEstimatedLineEnd(clusters, lineStart, paragraphEnd);
                    int bestEnd = lineStart;
                    ShapedText? bestLine = null;

                    int minimumEnd = lineStart + 1;
                    int maximumEnd;

                    if (!tryShapeLine(shapedText, clusters, paragraphStart, lineStart, estimatedEnd, out ShapedText estimatedLine))
                        return shapedText;

                    if (MeasureShapedTextWidth(estimatedLine) <= ShapedTextMaxWidth)
                    {
                        bestEnd = estimatedEnd;
                        bestLine = estimatedLine;
                        // Contextual shaping changes widths near a line boundary; keep correction local.
                        int correctionEnd = Math.Min(paragraphEnd, estimatedEnd + 4);
                        minimumEnd = correctionEnd + 1;
                        maximumEnd = correctionEnd;

                        for (int candidateEnd = estimatedEnd + 1; candidateEnd <= correctionEnd; candidateEnd++)
                        {
                            if (!tryShapeLine(shapedText, clusters, paragraphStart, lineStart, candidateEnd, out ShapedText candidateLine))
                                return shapedText;

                            if (MeasureShapedTextWidth(candidateLine) > ShapedTextMaxWidth)
                                break;

                            bestEnd = candidateEnd;
                            bestLine = candidateLine;
                        }
                    }
                    else
                    {
                        maximumEnd = estimatedEnd - 1;
                    }

                    while (minimumEnd <= maximumEnd)
                    {
                        int candidateEnd = minimumEnd + (maximumEnd - minimumEnd) / 2;

                        if (!tryShapeLine(shapedText, clusters, paragraphStart, lineStart, candidateEnd, out ShapedText candidateLine))
                            return shapedText;

                        if (MeasureShapedTextWidth(candidateLine) <= ShapedTextMaxWidth)
                        {
                            bestEnd = candidateEnd;
                            bestLine = candidateLine;
                            minimumEnd = candidateEnd + 1;
                        }
                        else
                        {
                            maximumEnd = candidateEnd - 1;
                        }
                    }

                    if (bestEnd < lineStart + 1)
                    {
                        bestEnd = lineStart + 1;

                        if (!tryShapeLine(shapedText, clusters, paragraphStart, lineStart, bestEnd, out bestLine))
                            return shapedText;
                    }

                    int lineTextStart = lineStart == 0 && paragraphStart == 0 ? 0 : clusters[lineStart].Start;
                    int lineGlyphStart = wrappedGlyphs.Count;
                    int previousLocalClusterId = -1;
                    int currentClusterId = 0;

                    foreach (ShapedTextGlyph glyph in bestLine!.Glyphs)
                    {
                        if (glyph.ClusterId != previousLocalClusterId)
                        {
                            currentClusterId = nextClusterId++;
                            previousLocalClusterId = glyph.ClusterId;
                        }

                        wrappedGlyphs.Add(glyph with
                        {
                            Cluster = glyph.Cluster + lineTextStart,
                            ClusterEnd = glyph.ClusterEnd + lineTextStart,
                            ClusterId = currentClusterId,
                            NewLinesBefore = wrappedGlyphs.Count == lineGlyphStart
                                ? lineStart == paragraphStart ? clusters[paragraphStart].NewLinesBefore : 1
                                : 0,
                        });
                    }

                    lineStart = bestEnd;
                }

                paragraphStart = paragraphEnd;
            }

            return new ShapedText(
                wrappedGlyphs,
                shapedText.Text,
                shapedText.ParagraphLevel,
                isWrapped: true,
                containsUnshapedGlyphs: shapedText.ContainsUnshapedGlyphs,
                trailingNewLines: shapedText.TrailingNewLines);
        }

        private int getEstimatedLineEnd(List<ShapedCluster> clusters, int start, int endLimit)
        {
            float width = StartOffset.X;
            int end = start;

            while (end < endLimit)
            {
                float spacing = end == start ? 0 : TextSpacing.X;
                float advance = clusters[end].Advance;

                if (end > start && width + spacing + advance > ShapedTextMaxWidth)
                    break;

                width += spacing + advance;
                end++;

                if (width > ShapedTextMaxWidth)
                    break;
            }

            return Math.Max(start + 1, end);
        }

        private bool tryShapeLine(
            ShapedText source,
            List<ShapedCluster> clusters,
            int paragraphStart,
            int start,
            int end,
            out ShapedText shapedLine)
        {
            int textStart = start == 0 && paragraphStart == 0 ? 0 : clusters[start].Start;
            int textEnd = end < clusters.Count && clusters[end].NewLinesBefore == 0
                ? clusters[end].Start
                : clusters[end - 1].End;
            int paragraphLevel = clusters[paragraphStart].ParagraphLevel;

            return TryShapeText(source.Text[textStart..textEnd], paragraphLevel, out shapedLine);
        }

        protected override void OnWidthExceeded() => AddNewLine();
    }
}
