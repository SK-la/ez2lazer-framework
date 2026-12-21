// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osu.Framework.Text;
using osu.Framework.Utils;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public partial class GlyphTextureArrayFixedWidthTest
    {
        private const string font_name = "FixedWidthR8Digits";
        private const float font_size = 32;
        private const string digits = "1234567890";

        [Test]
        public void TestFixedWidthDigitsKeepReferenceAdvanceWhenReferenceGlyphWasNotCached()
        {
            string storagePath = Path.Combine(Path.GetTempPath(), $"of-r8-fixed-width-{Guid.NewGuid():N}");
            Directory.CreateDirectory(storagePath);

            if (!tryInitialiseOffscreenRenderer())
                return;

            FixedWidthGame? game = null;

            try
            {
                using (var host = new OffscreenGameHost("r8-fixed-width", 640, 360, storagePath))
                {
                    game = new FixedWidthGame();
                    host.Run(game);
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(storagePath, true);
                }
                catch
                {
                }
            }

            if (game?.IgnoreReason != null)
                Assert.Ignore(game.IgnoreReason);

            if (game?.Failure != null)
                Assert.Fail(game.Failure);

            if (game?.Completed != true)
                Assert.Fail("R8 FixedWidth layout did not complete.");
        }

        private static bool tryInitialiseOffscreenRenderer()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();

            try
            {
                renderer.InitialiseOffline(640, 360, depth: true);

                if (!GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph))
                {
                    Assert.Ignore("Glyph texture arrays are not enabled for the offscreen renderer.");
                    return false;
                }

                return true;
            }
            catch (Exception exception) when (exception is not IgnoreException and not AssertionException)
            {
                Assert.Ignore($"Offscreen R8 renderer is unavailable: {exception.Message}");
                return false;
            }
            finally
            {
                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        private partial class FixedWidthGame : TestGame
        {
            private OutlineFont? outlineFont;
            private OutlineGlyphStore? glyphStore;
            private SpriteText? digitsText;
            private SpriteText? customReferenceText;
            private int frames;
            private bool started;
            private bool resized;

            public bool Completed { get; private set; }

            public string? Failure { get; private set; }

            public string? IgnoreReason { get; private set; }

            [BackgroundDependencyLoader]
            private void load()
            {
                var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
                outlineFont = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
                outlineFont.LoadAsync().GetAwaiter().GetResult();
                glyphStore = new OutlineGlyphStore(outlineFont, nameOverride: font_name);
                glyphStore.LoadFontAsync().GetAwaiter().GetResult();
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                Fonts.EnableGlyphTextureArrayForVisualTest();
                Fonts.AddTextureSource(glyphStore!);
            }

            protected override void Update()
            {
                base.Update();

                if (Failure != null || IgnoreReason != null)
                    return;

                if (!started)
                {
                    started = true;

                    if (!Fonts.UsesGlyphTextureArray)
                    {
                        IgnoreReason = "Glyph texture arrays are not enabled for the offscreen renderer.";
                        Exit();
                        return;
                    }

                    if (Fonts.TryGetCachedSpriteTextGlyph(font_name, 'm', useGlyphTextureArray: true, out _))
                    {
                        Failure = "The reference glyph 'm' was already cached before FixedWidth layout.";
                        Exit();
                        return;
                    }

                    Add(digitsText = new SpriteText
                    {
                        Font = new FontUsage(font_name, font_size, fixedWidth: true),
                        Text = digits,
                    });

                    Add(customReferenceText = new ZeroReferenceText
                    {
                        Font = new FontUsage(font_name, font_size, fixedWidth: true),
                        Text = "123456789",
                    });

                    return;
                }

                frames++;

                if (frames > 600)
                {
                    Failure = "Timed out waiting for R8 FixedWidth layout.";
                    Exit();
                    return;
                }

                if (digitsText == null || customReferenceText == null)
                    return;

                try
                {
                    if (!resized)
                    {
                        if (!digitsText.IsGlyphDrawReady || !customReferenceText.IsGlyphDrawReady)
                            return;

                        assertLaidOut(digitsText, digits.Length, 'm');
                        assertLaidOut(customReferenceText, 9, '0');

                        digitsText.Font = digitsText.Font.With(size: 20);
                        digitsText.Text = "98.76%";
                        resized = true;
                        frames = 0;
                        return;
                    }

                    if (!digitsText.IsGlyphDrawReady)
                        return;

                    assertPercentageLayout(digitsText);
                    Completed = true;
                    Exit();
                }
                catch (Exception exception)
                {
                    Failure = exception.ToString();
                    Exit();
                }
            }

            private void assertLaidOut(SpriteText text, int characterCount, char referenceCharacter)
            {
                Assert.That(text.UsesGlyphTextureArrayLayout, Is.True, "FixedWidth digits should stay on the R8 glyph array path.");
                Assert.That(Fonts.TryGetCachedSpriteTextGlyph(font_name, referenceCharacter, useGlyphTextureArray: true, out var referenceGlyph), Is.True);
                Assert.That(referenceGlyph, Is.Not.Null);

                float expectedWidth = characterCount * referenceGlyph!.Width * text.Font.Size;
                Assert.That(Precision.AlmostEquals(text.DrawWidth, expectedWidth, 0.05f), Is.True,
                    $"FixedWidth DrawWidth {text.DrawWidth} should match reference advance {expectedWidth}.");

                var fallbackGlyph = Fonts.GetForSpriteText(font_name, '•', useGlyphTextureArray: true);
                Assert.That(fallbackGlyph, Is.Not.Null);
                Assert.That(text.DrawWidth, Is.GreaterThan(characterCount * fallbackGlyph!.Width * text.Font.Size * 1.5f),
                    "FixedWidth digits overlapped because the advance collapsed toward the fallback glyph.");
            }

            private void assertPercentageLayout(SpriteText text)
            {
                Assert.That(text.UsesGlyphTextureArrayLayout, Is.True);
                Assert.That(Fonts.TryGetCachedSpriteTextGlyph(font_name, 'm', useGlyphTextureArray: true, out var referenceGlyph), Is.True);

                float expectedWidth = 0;
                const string percentage = "98.76%";

                foreach (char character in percentage)
                {
                    var glyph = Fonts.GetForSpriteText(font_name, character, useGlyphTextureArray: true);
                    Assert.That(glyph, Is.Not.Null);

                    expectedWidth += character == '.'
                        ? glyph!.XAdvance * text.Font.Size
                        : referenceGlyph!.Width * text.Font.Size;
                }

                Assert.That(Precision.AlmostEquals(text.DrawWidth, expectedWidth, 0.05f), Is.True,
                    $"Percentage DrawWidth {text.DrawWidth} should keep FixedWidth spacing after a font size change.");
            }

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);
                glyphStore?.Dispose();
                outlineFont?.Dispose();
            }

            private partial class ZeroReferenceText : SpriteText
            {
                protected override char FixedWidthReferenceCharacter => '0';
            }
        }
    }
}
