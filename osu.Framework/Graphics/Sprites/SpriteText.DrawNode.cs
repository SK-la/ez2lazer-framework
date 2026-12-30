// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Graphics.Sprites
{
    public partial class SpriteText
    {
        internal class SpriteTextDrawNode : TexturedShaderDrawNode
        {
            protected new SpriteText Source => (SpriteText)base.Source;

            private bool shadow;
            private ColourInfo shadowColour;
            private Vector2 shadowOffset;

            private List<ScreenSpaceCharacterPart>? parts;
            private IShader? glyphArrayShader;
            private bool useGlyphTextureArray;

            internal bool UsesGlyphTextureArray => useGlyphTextureArray;

            internal bool ContainsGlyphAtlasRegion
            {
                get
                {
                    if (parts == null)
                        return false;

                    for (int i = 0; i < parts.Count; i++)
                    {
                        if (parts[i].Texture is GlyphAtlasRegion)
                            return true;
                    }

                    return false;
                }
            }

            internal bool HasSnapshot => parts != null;

            /// <summary>
            /// R8 atlas pages must not be sampled by the ordinary RGBA texture shader.
            /// </summary>
            internal static bool UsesLegacyTextureShader(Texture texture) => texture is not GlyphAtlasRegion;

            public SpriteTextDrawNode(SpriteText source)
                : base(source)
            {
            }

            public override void ApplyState()
            {
                base.ApplyState();

                shadow = Source.Shadow;

                if (shadow)
                {
                    shadowColour = Source.ShadowColour;
                    shadowOffset = Source.premultipliedShadowOffset;
                }

                // Copy the last committed glyphs. Do not lay the line out again here:
                // a parent invalidation can arrive after Update, and a budget miss would
                // otherwise snapshot R8 pages onto the legacy shader.
                updateScreenSpaceCharacters();
                useGlyphTextureArray = Source.UsesGlyphTextureArrayLayout && Source.ShouldUseGlyphTextureArray && Source.UsesDefaultTextureShader;
                glyphArrayShader = Source.GlyphArrayTextureShader;
            }

            protected override void Draw(IRenderer renderer)
            {
                Debug.Assert(parts != null);

                base.Draw(renderer);

                bool drewArrayGlyphs = tryDrawGlyphArray(renderer);

                if (drewArrayGlyphs && !containsLegacyGlyph())
                    return;

                if (!containsLegacyGlyph())
                    return;

                BindTextureShader(renderer);

                var avgColour = (Color4)DrawColourInfo.Colour.AverageColour;
                float shadowAlpha = MathF.Pow(Math.Max(Math.Max(avgColour.R, avgColour.G), avgColour.B), 2);

                //adjust shadow alpha based on highest component intensity to avoid muddy display of darker text.
                //squared result for quadratic fall-off seems to give the best result.
                var finalShadowColour = DrawColourInfo.Colour;
                finalShadowColour.ApplyChild(shadowColour.MultiplyAlpha(shadowAlpha));

                for (int i = 0; i < parts.Count; i++)
                {
                    if (!UsesLegacyTextureShader(parts[i].Texture))
                        continue;

                    ColourInfo glyphColour = parts[i].HasColour
                        ? ColourInfo.SingleColour(new Color4(1f, 1f, 1f, ((Color4)DrawColourInfo.Colour.AverageColour).A))
                        : DrawColourInfo.Colour;

                    if (shadow && !parts[i].HasColour)
                    {
                        var shadowQuad = parts[i].DrawQuad;

                        renderer.DrawQuad(parts[i].Texture,
                            new Quad(
                                shadowQuad.TopLeft + shadowOffset,
                                shadowQuad.TopRight + shadowOffset,
                                shadowQuad.BottomLeft + shadowOffset,
                                shadowQuad.BottomRight + shadowOffset),
                            finalShadowColour, inflationPercentage: parts[i].InflationPercentage);
                    }

                    renderer.DrawQuad(parts[i].Texture, parts[i].DrawQuad, glyphColour, inflationPercentage: parts[i].InflationPercentage);
                }

                UnbindTextureShader(renderer);
            }

            private bool containsLegacyGlyph()
            {
                if (parts == null)
                    return false;

                for (int i = 0; i < parts.Count; i++)
                {
                    if (UsesLegacyTextureShader(parts[i].Texture))
                        return true;
                }

                return false;
            }

            private bool tryDrawGlyphArray(IRenderer renderer)
            {
                if (parts == null || parts.Count == 0 || !ContainsGlyphAtlasRegion)
                    return false;

                glyphArrayShader ??= Source.GlyphArrayTextureShader;

                if (renderer is not IGlyphTextureArrayRenderer arrayRenderer || !arrayRenderer.SupportsGlyphTextureArrays || glyphArrayShader == null)
                    return false;

                glyphArrayShader.Bind();
                BindUniformResources(glyphArrayShader, renderer);
                drawGlyphArrayParts(renderer, arrayRenderer.GlyphArrayBatch);
                glyphArrayShader.Unbind();
                useGlyphTextureArray = true;
                return true;
            }

            private void drawGlyphArrayParts(IRenderer renderer, IVertexBatch<GlyphArrayVertex2D> batch)
            {
                var averageColour = (Color4)DrawColourInfo.Colour.AverageColour;
                float shadowAlpha = MathF.Pow(Math.Max(Math.Max(averageColour.R, averageColour.G), averageColour.B), 2);
                ColourInfo finalShadowColour = DrawColourInfo.Colour;
                finalShadowColour.ApplyChild(shadowColour.MultiplyAlpha(shadowAlpha));

                foreach (ScreenSpaceCharacterPart part in parts!)
                {
                    if (part.Texture is not GlyphAtlasRegion glyph)
                        continue;
                    ColourInfo glyphColour = part.HasColour
                        ? ColourInfo.SingleColour(new Color4(1f, 1f, 1f, averageColour.A))
                        : DrawColourInfo.Colour;

                    if (shadow && !part.HasColour)
                    {
                        Quad shadowQuad = part.DrawQuad;
                        renderer.DrawGlyphArrayQuad(batch, glyph, glyph.Layer,
                            new Quad(
                                shadowQuad.TopLeft + shadowOffset,
                                shadowQuad.TopRight + shadowOffset,
                                shadowQuad.BottomLeft + shadowOffset,
                                shadowQuad.BottomRight + shadowOffset),
                            finalShadowColour, part.InflationPercentage);
                    }

                    renderer.DrawGlyphArrayQuad(batch, glyph, glyph.Layer,
                        part.DrawQuad, glyphColour, part.InflationPercentage);
                }
            }

            /// <summary>
            /// The characters in screen space. These are ready to be drawn.
            /// </summary>
            private void updateScreenSpaceCharacters()
            {
                var sourceCharacters = Source.CharactersForDraw;
                int partCount = sourceCharacters.Count;

                if (parts == null)
                    parts = new List<ScreenSpaceCharacterPart>(partCount);
                else
                {
                    parts.Clear();
                    parts.EnsureCapacity(partCount);
                }

                foreach (var character in sourceCharacters)
                {
                    parts.Add(new ScreenSpaceCharacterPart
                    {
                        DrawRectangle = character.DrawRectangle,
                        Texture = character.Texture,
                        HasColour = character.HasColour
                    });
                }

                updateScreenSpaceCharacterQuads();
            }

            private void updateScreenSpaceCharacterQuads()
            {
                Vector2 inflationAmount = DrawInfo.MatrixInverse.ExtractScale().Xy;

                for (int i = 0; i < parts!.Count; i++)
                {
                    ScreenSpaceCharacterPart part = parts[i];
                    Vector2 characterSize = part.DrawRectangle.Size;

                    part.DrawQuad = Source.ToScreenSpace(part.DrawRectangle.Inflate(inflationAmount));
                    part.InflationPercentage = new Vector2(
                        characterSize.X == 0 ? 0 : inflationAmount.X / characterSize.X,
                        characterSize.Y == 0 ? 0 : inflationAmount.Y / characterSize.Y);

                    parts[i] = part;
                }
            }
        }

        private readonly GlyphDrawSnapshot[] glyphDrawSnapshots = new GlyphDrawSnapshot[IRenderer.MAX_DRAW_NODES];

        internal override DrawNode GenerateDrawNodeSubtree(ulong frame, int treeIndex, bool forceNewDrawNode)
        {
            DrawNode node = base.GenerateDrawNodeSubtree(frame, treeIndex, forceNewDrawNode);

            if (node is SpriteTextDrawNode drawNode)
            {
                glyphDrawSnapshots[treeIndex] = new GlyphDrawSnapshot(drawNode.HasSnapshot, drawNode.ContainsGlyphAtlasRegion, drawNode.UsesGlyphTextureArray);
            }

            return node;
        }

        internal int AppliedGlyphDrawNodeCount
        {
            get
            {
                int count = 0;

                for (int i = 0; i < glyphDrawSnapshots.Length; i++)
                {
                    if (glyphDrawSnapshots[i].Applied)
                        count++;
                }

                return count;
            }
        }

        internal bool GlyphDrawNodesStayOnArrayPath
        {
            get
            {
                bool anyAtlas = false;

                for (int i = 0; i < glyphDrawSnapshots.Length; i++)
                {
                    GlyphDrawSnapshot snapshot = glyphDrawSnapshots[i];

                    if (!snapshot.Applied || !snapshot.HasAtlasRegion)
                        continue;

                    anyAtlas = true;

                    if (!snapshot.UsesArrayPath)
                        return false;
                }

                return anyAtlas;
            }
        }

        private readonly struct GlyphDrawSnapshot
        {
            public readonly bool Applied;
            public readonly bool HasAtlasRegion;
            public readonly bool UsesArrayPath;

            public GlyphDrawSnapshot(bool applied, bool hasAtlasRegion, bool usesArrayPath)
            {
                Applied = applied;
                HasAtlasRegion = hasAtlasRegion;
                UsesArrayPath = usesArrayPath;
            }
        }

        /// <summary>
        /// A character of a <see cref="SpriteText"/> provided with screen space draw coordinates.
        /// </summary>
        internal struct ScreenSpaceCharacterPart
        {
            /// <summary>
            /// The character rectangle in the text's local coordinate space.
            /// </summary>
            public RectangleF DrawRectangle;

            /// <summary>
            /// The screen-space quad for the character to be drawn in.
            /// </summary>
            public Quad DrawQuad;

            /// <summary>
            /// Extra padding for the character's texture.
            /// </summary>
            public Vector2 InflationPercentage;

            /// <summary>
            /// The texture to draw the character with.
            /// </summary>
            public Texture Texture;

            /// <summary>
            /// Whether the glyph already contains colour and should not be tinted.
            /// </summary>
            public bool HasColour;
        }
    }
}
