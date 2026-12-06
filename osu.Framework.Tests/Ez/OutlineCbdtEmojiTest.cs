// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.IO;
using NUnit.Framework;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Tests.Ez
{
    [TestFixture]
    public class OutlineCbdtEmojiTest
    {
        [Test]
        public void TestTwemojiMozillaCbdtLoadsProbeEmoji()
        {
            string? path = resolveResourceFont("Twemoji.Mozilla.ttf");

            if (path == null)
                Assert.Ignore("Twemoji.Mozilla.ttf not found beside ez2lazer-resources.");

            using var font = new OutlineFont(new FileResourceStore(path), "font") { Resolution = 100 };
            font.LoadAsync().GetAwaiter().GetResult();

            uint glyphIndex = font.GetGlyphIndex(0x1F600);
            var raster = font.RasterizeGlyph(glyphIndex, null);
            Assert.That(raster, Is.Not.Null, $"Twemoji raster failed; UsesFixedBitmapStrikes={font.UsesFixedBitmapStrikes}");
        }

        [Test]
        public void TestHarmonyColorEmojiCompatLoadsAndRendersProbeEmoji()
        {
            string? path = resolveHarmonyCompatFont();

            if (path == null)
                Assert.Ignore("HMOSColorEmojiCompat.ttf not found beside ez2lazer-resources.");

            using var font = new OutlineFont(new FileResourceStore(path), "font") { Resolution = 100 };
            font.LoadAsync().GetAwaiter().GetResult();

            Assert.That(font.UsesFixedBitmapStrikes, Is.True, "Harmony CBDT faces should load through bitmap strikes");
            Assert.That(font.HasColourGlyphs, Is.True);

            using var store = new OutlineGlyphStore(font, nameOverride: "__cbdt_probe__");
            store.LoadFontAsync().GetAwaiter().GetResult();

            Assert.That(store.HasGlyph(0x1F600), Is.True, "CBDT face should expose probe emoji in cmap");

            var glyph = store.Get(0x1F600);
            Assert.That(glyph, Is.Not.Null, "GetMetrics should succeed for CBDT strike faces");
            Assert.That(glyph!.HasColour, Is.True);

            TextureUpload upload = store.Get($"{store.FontName}/1F600");
            Assert.That(upload, Is.Not.Null);
            Assert.That(upload.Width, Is.GreaterThan(4));
            Assert.That(upload.Height, Is.GreaterThan(4));
        }

        private static string? resolveHarmonyCompatFont() => resolveResourceFont("HMOSColorEmojiCompat.ttf");

        private static string? resolveResourceFont(string fileName)
        {
            foreach (string baseDir in new[]
                     {
                         Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "..", "ez2lazer-resources", "osu.Game.Resources", "Fonts")),
                         Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "..", "..", "ez2lazer-resources", "osu.Game.Resources", "Fonts")),
                     })
            {
                string path = Path.Combine(baseDir, fileName);

                if (File.Exists(path))
                    return path;
            }

            return null;
        }
    }
}
