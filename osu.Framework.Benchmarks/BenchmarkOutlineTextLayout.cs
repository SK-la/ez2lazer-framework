// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Sprites;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Benchmarks
{
    [MemoryDiagnoser]
    public class BenchmarkOutlineTextLayout
    {
        private const string font_name = "BenchmarkRoboto";
        private const string font_asset_name = "Fonts/Roboto/Roboto";
        private const string workload_phrase = "AVATAR To WA kerning: The quick brown fox jumps over the lazy dog. ";

        private readonly DictionaryGlyphLookupStore glyphsWithKerning = new DictionaryGlyphLookupStore();
        private readonly DictionaryGlyphLookupStore glyphsWithoutKerning = new DictionaryGlyphLookupStore();

        private ResourceStore<byte[]> resources = null!;
        private OutlineFont font = null!;
        private TextBuilder builderWithKerning = null!;
        private TextBuilder builderWithoutKerning = null!;
        private string workloadText = null!;

        [GlobalSetup]
        public void SetUp()
        {
            resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources"));
            font = new OutlineFont(resources, font_asset_name) { Resolution = 100 };
            var glyphStore = new OutlineGlyphStore(font, new FontVariation { NamedInstance = "Roboto-Regular" }, font_name);
            glyphStore.LoadFontAsync().GetAwaiter().GetResult();

            workloadText = string.Concat(Enumerable.Repeat(workload_phrase, 16));
            var renderer = new DummyRenderer();

            foreach (int codepoint in workloadText.EnumerateRunes().Select(rune => rune.Value).Distinct())
            {
                CharacterGlyph metrics = glyphStore.Get(codepoint)
                                         ?? throw new System.InvalidOperationException($"Roboto is missing U+{codepoint:X}.");

                using var upload = glyphStore.Get($"{font_name}/{codepoint:x4}")
                                   ?? throw new System.InvalidOperationException($"Roboto could not rasterize U+{codepoint:X}.");

                var texture = renderer.CreateTexture(upload.Width, upload.Height);
                texture.SetData(upload);

                glyphsWithKerning.Add(codepoint, new TexturedCharacterGlyph(metrics, texture));
                glyphsWithoutKerning.Add(codepoint, new TexturedCharacterGlyph(
                    new CharacterGlyph(codepoint, metrics.XOffset, metrics.YOffset, metrics.XAdvance, metrics.Baseline, null, metrics.HasColour),
                    texture));
            }

            var usage = new FontUsage(font_name, 21);
            builderWithKerning = new TextBuilder(glyphsWithKerning, usage);
            builderWithoutKerning = new TextBuilder(glyphsWithoutKerning, usage);

            builderWithKerning.AddText(workloadText);
            builderWithoutKerning.AddText(workloadText);
            builderWithKerning.Reset();
            builderWithoutKerning.Reset();
        }

        [GlobalCleanup]
        public void TearDown()
        {
            font.Dispose();
            resources.Dispose();
        }

        [Benchmark(Baseline = true)]
        public void RebuildLayoutWithFreeTypeKerning()
        {
            builderWithKerning.Reset();
            builderWithKerning.AddText(workloadText);
        }

        [Benchmark]
        public void RebuildLayoutWithoutKerning()
        {
            builderWithoutKerning.Reset();
            builderWithoutKerning.AddText(workloadText);
        }

        private sealed class DictionaryGlyphLookupStore : ITexturedGlyphLookupStore
        {
            private readonly Dictionary<int, ITexturedCharacterGlyph> glyphs = new Dictionary<int, ITexturedCharacterGlyph>();

            public void Add(int codepoint, ITexturedCharacterGlyph glyph) => glyphs.Add(codepoint, glyph);

            public ITexturedCharacterGlyph? Get(string? fontName, char character) => Get(fontName, (int)character);

            public ITexturedCharacterGlyph? Get(string? fontName, int codepoint) => glyphs.GetValueOrDefault(codepoint);

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, char character) => Task.FromResult(Get(fontName, character));

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, int codepoint) => Task.FromResult(Get(fontName, codepoint));
        }
    }
}
