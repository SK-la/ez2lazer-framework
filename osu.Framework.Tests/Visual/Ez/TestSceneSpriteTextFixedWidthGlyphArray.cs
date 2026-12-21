// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Graphics.Sprites;
using osu.Framework.IO.Stores;
using osu.Framework.Testing;
using osu.Framework.Text;
using osu.Framework.Utils;

namespace osu.Framework.Tests.Visual.Ez
{
    [HeadlessTest]
    public partial class TestSceneSpriteTextFixedWidthGlyphArray : FrameworkTestScene
    {
        private const string font_name = "FixedWidthSceneDigits";

        [Resolved]
        private FontStore fonts { get; set; } = null!;

        private OutlineFont outlineFont = null!;
        private OutlineGlyphStore glyphStore = null!;
        private SpriteText digitsText = null!;

        [BackgroundDependencyLoader]
        private void load()
        {
            fonts.EnableGlyphTextureArrayForVisualTest();

            var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
            outlineFont = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
            outlineFont.LoadAsync().GetAwaiter().GetResult();
            glyphStore = new OutlineGlyphStore(outlineFont, nameOverride: font_name);
            glyphStore.LoadFontAsync().GetAwaiter().GetResult();
            fonts.AddTextureSource(glyphStore);
        }

        [Test]
        public void TestFixedWidthDigitsDoNotCollapseWhenReferenceGlyphIsUncached()
        {
            AddStep("show uncached fixed-width digits", () =>
            {
                Child = digitsText = new SpriteText
                {
                    Font = new FontUsage(font_name, 32, fixedWidth: true),
                    Text = "1234567890",
                };
            });

            AddUntilStep("layout ready", () => digitsText.IsGlyphDrawReady);
            AddAssert("fixed-width digits keep reference spacing", () =>
            {
                var reference = fonts.GetForSpriteText(font_name, 'm', fonts.UsesGlyphTextureArray);
                var fallback = fonts.GetForSpriteText(font_name, '•', fonts.UsesGlyphTextureArray);

                if (reference == null || fallback == null)
                    return false;

                float expected = 10 * reference.Width * digitsText.Font.Size;
                return Precision.AlmostEquals(digitsText.DrawWidth, expected, 0.05f)
                       && digitsText.DrawWidth > 10 * fallback.Width * digitsText.Font.Size * 1.5f
                       && (!fonts.UsesGlyphTextureArray || digitsText.UsesGlyphTextureArrayLayout);
            });
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);
            glyphStore.Dispose();
            outlineFont.Dispose();
        }
    }
}
