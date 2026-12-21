// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using NUnit.Framework;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Tests.IO
{
    [TestFixture]
    public class GlyphRasterLodNestedLookupTest
    {
        [Test]
        public void TestNestedLodLookupKeepsRequestedFontName()
        {
            var renderer = new DummyRenderer();
            using var texture = renderer.CreateTexture(8, 8);
            using var parent = new FontStore(renderer, null, 100);
            using var nested = new RecordingFontStore(renderer, texture);

            parent.AddStore(nested);

            ITexturedCharacterGlyph glyph = parent.GetForSpriteText("SpecialFont", 'A', false, 400);

            Assert.That(glyph, Is.Not.Null);
            Assert.That(nested.Calls, Does.Contain(("SpecialFont", 0)));
            Assert.That(nested.Calls, Does.Contain(("SpecialFont", 400)));
            Assert.That(nested.Calls, Has.None.Matches<(string Name, int Resolution)>(call => call.Name == null && call.Resolution > 0));
        }

        private sealed class RecordingFontStore : FontStore
        {
            public readonly List<(string Name, int Resolution)> Calls = new List<(string, int)>();

            private readonly Texture texture;

            public RecordingFontStore(DummyRenderer renderer, Texture texture)
                : base(renderer, null, 100)
            {
                this.texture = texture;
            }

            internal override ITexturedCharacterGlyph GetForSpriteText(string fontName, int codepoint, bool useGlyphTextureArray, int rasterResolution)
            {
                Calls.Add((fontName, rasterResolution));
                return new TexturedCharacterGlyph(new CharacterGlyph(codepoint, 0, 0, 8, 8, null), texture);
            }
        }
    }
}
