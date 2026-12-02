// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Testing;
using osu.Framework.Tests.Visual.Performance;
using osu.Framework.Text;
using osuTK;

namespace osu.Framework.Tests.Visual.Ez
{
    public partial class TestSceneSpriteTextGlyphTextureArray : PerformanceTestScene
    {
        private const int font_alias_count = 16;
        private const string bitmap_font = "RobotoCondensed-Regular";

        private static readonly float[] comparison_font_sizes = { 8, 10, 12, 16, 20, 24 };
        private const string comparison_text = "AaGgQq Il1! O0 | 0123456789";
        private static readonly string glyph_sample = new string(Enumerable.Range(33, 94).Select(i => (char)i).ToArray());

        [Resolved]
        private FontStore fonts { get; set; } = null!;

        private FillFlowContainer rows = null!;
        private OutlineFont outlineFont = null!;
        private GlyphStore bitmapGlyphStore = null!;
        private readonly List<OutlineGlyphStore> glyphStores = new List<OutlineGlyphStore>();
        private SpriteText poolStatistics = null!;
        private readonly List<SpriteText> arrayComparisonTexts = new List<SpriteText>();
        private readonly List<SpriteText> legacyComparisonTexts = new List<SpriteText>();
        private ShaderManager? legacyShaderManager;
        private IShader? legacyTextureShader;

        [BackgroundDependencyLoader]
        private void load(IRenderer renderer)
        {
            fonts.EnableGlyphTextureArrayForVisualTest();

            legacyShaderManager = new ShaderManager(
                renderer,
                new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
            legacyTextureShader = legacyShaderManager.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);

            var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
            outlineFont = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
            var bitmapResources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(TestSceneSpriteTextGlyphTextureArray).Assembly), "Resources");
            bitmapGlyphStore = new GlyphStore(bitmapResources, $"Fonts/RobotoCondensed/{bitmap_font}");
            // Complete loading before FontStore starts its own asynchronous load queue for this store.
            bitmapGlyphStore.LoadFontAsync().GetAwaiter().GetResult();
            fonts.AddTextureSource(bitmapGlyphStore);

            for (int i = 0; i < font_alias_count; i++)
            {
                var glyphStore = new OutlineGlyphStore(outlineFont, nameOverride: getFontName(i));
                glyphStores.Add(glyphStore);
                fonts.AddTextureSource(glyphStore);
            }
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            Add(new BasicScrollContainer
            {
                RelativeSizeAxes = Axes.Both,
                Child = rows = new FillFlowContainer
                {
                    Anchor = Anchor.TopLeft,
                    AutoSizeAxes = Axes.Y,
                    RelativeSizeAxes = Axes.X,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 4),
                },
            });

            poolStatistics = new SpriteText
            {
                Font = FrameworkFont.Regular.With(size: 16),
                RelativeSizeAxes = Axes.X,
                AllowMultiline = false,
            };
            rows.Add(poolStatistics);
            rows.Add(createComparisonGrid(fonts.UsesGlyphTextureArray));

            for (int i = 0; i < font_alias_count; i++)
            {
                rows.Add(new SpriteText
                {
                    Font = new FontUsage(getFontName(i), 18),
                    Text = $"Title {i:D3}  {glyph_sample}",
                    RelativeSizeAxes = Axes.X,
                    AllowMultiline = false,
                });
            }

            rows.Add(new SpriteText
            {
                Font = new FontUsage(bitmap_font, 18),
                Text = $"Bitmap font  {glyph_sample}",
                RelativeSizeAxes = Axes.X,
                AllowMultiline = false,
            });

            rows.Add(new SpriteText
            {
                Font = FrameworkFont.Regular.With(size: 20),
                Text = $"Monochrome icon  {FontAwesome.Solid.Music.Icon}",
                RelativeSizeAxes = Axes.X,
                AllowMultiline = false,
                Shadow = true,
            });
        }

        [SetUpSteps]
        public void SetUpSteps()
        {
            if (LoadState < LoadState.Loaded)
                return;

            bool arrayEnabled = fonts.UsesGlyphTextureArray;
            AddLabel($"Glyph texture array test path active: {arrayEnabled}");
            AddLabel("R8 glyph arrays are supported by the immediate D3D11 renderer. This scene force-enables the array path.");
            AddLabel("The comparison grid renders identical TTF and BMFont samples through R8 arrays and legacy RGBA textures.");
            AddLabel("Set EZ2LAZER_GLYPH_TEXTURE_ARRAY=0 before launch to disable the production array path outside this scene.");
            AddLabel("The bundled outline fixture is Roboto Latin. This scene does not measure CJK font coverage or fallback shaping.");

            if (arrayEnabled)
            {
                AddUntilStep("R8 comparison rows use the glyph array", () =>
                    arrayComparisonTexts.All(text => text.UsesGlyphTextureArrayLayout));
            }

            AddUntilStep("RGBA comparison rows use the legacy texture shader", () =>
                legacyComparisonTexts.All(text => !text.UsesDefaultTextureShader));

            AddUntilStep("All Roboto alias glyphs are available", () => fonts.GetForSpriteText(getFontName(font_alias_count - 1), '~', useGlyphTextureArray: arrayEnabled) != null);
            AddUntilStep("Bitmap-font glyph is available", () => bitmapGlyphStore.HasGlyph('a'));

            AddAssert("Array mode preserves glyph metrics and reports pool usage", () =>
            {
                int arrayGlyphs = 0;
                int legacyGlyphs = 0;
                int highestLayer = -1;
                bool sameMetrics = true;
                float glyphScale = 1 / fonts.ScaleAdjust;

                foreach (OutlineGlyphStore glyphStore in glyphStores)
                {
                    foreach (char character in glyph_sample)
                    {
                        CharacterGlyph ordinary = glyphStore.Get(character)!;
                        ITexturedCharacterGlyph selected = fonts.GetForSpriteText(glyphStore.FontName, character, useGlyphTextureArray: arrayEnabled)!;

                        sameMetrics &= (ordinary.XOffset * glyphScale).Equals(selected.XOffset)
                                       && (ordinary.YOffset * glyphScale).Equals(selected.YOffset)
                                       && (ordinary.XAdvance * glyphScale).Equals(selected.XAdvance)
                                       && (ordinary.Baseline * glyphScale).Equals(selected.Baseline);

                        if (selected.Texture is GlyphAtlasRegion region)
                        {
                            arrayGlyphs++;
                            highestLayer = Math.Max(highestLayer, region.Layer);
                        }
                        else
                        {
                            legacyGlyphs++;
                        }
                    }
                }

                poolStatistics.Text = $"R8 glyphs: {arrayGlyphs:N0}, highest layer: {highestLayer}, legacy fallback: {legacyGlyphs:N0}, pool fallback: {fonts.GlyphTextureArrayFallbackCount:N0}";

                if (!arrayEnabled)
                    return sameMetrics && arrayGlyphs == 0;

                return sameMetrics && arrayGlyphs > 0 && highestLayer > 0 && fonts.GlyphTextureArrayFallbackCount == 0;
            });

            AddAssert("Monochrome bitmap font uses the same array path", () =>
                fonts.GetForSpriteText(bitmap_font, 'a', useGlyphTextureArray: arrayEnabled) is { } glyph
                && (glyph.Texture is GlyphAtlasRegion) == arrayEnabled);
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            if (isDisposing)
            {
                foreach (OutlineGlyphStore glyphStore in glyphStores)
                {
                    fonts.RemoveTextureStore(glyphStore);
                    glyphStore.Dispose();
                }

                fonts.RemoveTextureStore(bitmapGlyphStore);
                outlineFont.Dispose();
                legacyShaderManager?.Dispose();
            }
        }

        private GridContainer createComparisonGrid(bool arrayEnabled)
        {
            var content = new List<Drawable[]>
            {
                new Drawable[]
                {
                    new SpriteText
                    {
                        Font = FrameworkFont.Regular.With(size: 14),
                        Text = "Font / size",
                    },
                    new SpriteText
                    {
                        Font = FrameworkFont.Regular.With(size: 14),
                        Text = arrayEnabled ? "R8 array (D3D11)" : "R8 array unavailable",
                    },
                    new SpriteText
                    {
                        Font = FrameworkFont.Regular.With(size: 14),
                        Text = "Legacy RGBA",
                    },
                }
            };

            addComparisonRows(content, getFontName(0), "Roboto TTF");
            addComparisonRows(content, bitmap_font, "RobotoCondensed BMFont");

            return new GridContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                ColumnDimensions = new[]
                {
                    new Dimension(GridSizeMode.Absolute, 180),
                    new Dimension(),
                    new Dimension(),
                },
                RowDimensions = Enumerable.Repeat(new Dimension(GridSizeMode.AutoSize), content.Count).ToArray(),
                Content = content.ToArray(),
            };
        }

        private void addComparisonRows(List<Drawable[]> content, string fontName, string sourceName)
        {
            foreach (float size in comparison_font_sizes)
            {
                var font = new FontUsage(fontName, size);
                content.Add(new Drawable[]
                {
                    new SpriteText
                    {
                        Font = FrameworkFont.Regular.With(size: 12),
                        Text = $"{sourceName} {size:0}px",
                    },
                    createComparisonText(font, useGlyphTextureArray: true),
                    createComparisonText(font, useGlyphTextureArray: false),
                });
            }
        }

        private SpriteText createComparisonText(FontUsage font, bool useGlyphTextureArray)
        {
            SpriteText text = useGlyphTextureArray
                ? new SpriteText()
                : new LegacyTextureSpriteText(legacyTextureShader!);

            text.Font = font;
            text.Text = comparison_text;
            text.RelativeSizeAxes = Axes.X;
            text.AllowMultiline = false;

            if (useGlyphTextureArray)
                arrayComparisonTexts.Add(text);
            else
                legacyComparisonTexts.Add(text);

            return text;
        }

        private static string getFontName(int index) => $"GlyphPool{index:D3}";

        private sealed partial class LegacyTextureSpriteText : SpriteText
        {
            private readonly IShader legacyTextureShader;

            public LegacyTextureSpriteText(IShader legacyTextureShader)
            {
                this.legacyTextureShader = legacyTextureShader;
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                TextureShader = legacyTextureShader;
            }
        }
    }
}
