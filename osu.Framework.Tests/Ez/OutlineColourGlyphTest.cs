// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osu.Framework.Testing;
using osu.Framework.Text;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Tests.Ez
{
    [TestFixture]
    [NonParallelizable]
    public partial class OutlineColourGlyphTest
    {
        private const string font_asset = "Fonts/ColourGlyphTest/ColourGlyphTest";
        private const string font_family = "ColourGlyphTest";
        private const char colour_glyph = '\ue000';
        private const int frame_size = 160;

        [Test]
        public void TestColrGlyphRasterizesPaletteColoursAndAlpha()
        {
            using var resources = createResources();
            using var font = new OutlineFont(resources, font_asset) { Resolution = 100 };
            using var store = new OutlineGlyphStore(font, nameOverride: font_family);
            store.LoadFontAsync().GetAwaiter().GetResult();

            Assert.That(font.HasColourGlyphs, Is.True);
            uint glyphIndex = font.GetGlyphIndex(colour_glyph);
            Assert.That(glyphIndex, Is.Not.Zero);
            using TextureUpload? upload = font.RasterizeGlyph(glyphIndex, null);
            Assert.That(upload, Is.Not.Null);
            Assert.That(upload!.Width, Is.GreaterThan(5));
            Assert.That(upload.Height, Is.GreaterThan(1));

            ReadOnlySpan<Rgba32> middleRow = upload.Data.Slice(upload.Height / 2 * upload.Width, upload.Width);
            Assert.That(middleRow[upload.Width / 5], Is.EqualTo(new Rgba32(255, 0, 0, 255)));
            Assert.That(middleRow[upload.Width / 2].A, Is.Zero);
            Assert.That(middleRow[upload.Width * 4 / 5], Is.EqualTo(new Rgba32(0, 255, 255, 255)));
            Assert.That(store.Get(colour_glyph)?.HasColour, Is.True);

            using GlyphCoverageUpload? coverage = store.GetCoverage(colour_glyph);
            Assert.That(coverage, Is.Null, "A colour face must not provide a monochrome coverage upload.");

            uint translucentGlyphIndex = font.GetGlyphIndex('\ue001');
            Assert.That(translucentGlyphIndex, Is.Not.Zero);
            using TextureUpload? translucentUpload = font.RasterizeGlyph(translucentGlyphIndex, null);
            Assert.That(translucentUpload, Is.Not.Null);
            ReadOnlySpan<Rgba32> translucentMiddleRow = translucentUpload!.Data.Slice(translucentUpload.Height / 2 * translucentUpload.Width, translucentUpload.Width);
            Assert.That(translucentMiddleRow[translucentUpload.Width / 2], Is.EqualTo(new Rgba32(255, 0, 0, 128)),
                "COLR BGRA pixels must be converted from premultiplied to straight alpha for texture blending.");
        }

        [Test]
        public void TestColrGlyphRendersUnchangedAfterSelectingR8()
        {
            if (!OperatingSystem.IsWindows())
                Assert.Ignore("The offscreen host uses D3D11 only on Windows.");

            verifyGlyphArrayAvailability();

            using var resources = createResources();
            using var font = new OutlineFont(resources, font_asset) { Resolution = 100 };
            font.LoadAsync().GetAwaiter().GetResult();
            using var storage = new TemporaryNativeStorage("outline-colour-glyph-test");
            using var host = new OffscreenGameHost("outline-colour-glyph-test", frame_size, frame_size, storage.GetFullPath(string.Empty));
            var game = new ColourGlyphGame(host, font);
            host.Run(game);

            Assert.That(game.LegacyFrame, Is.Not.Null);
            Assert.That(game.ArrayRequestedFrame, Is.Not.Null);
            Assert.That(game.TranslucentArrayRequestedFrame, Is.Not.Null);
            ColourFrame legacy = game.LegacyFrame!;
            ColourFrame arrayRequested = game.ArrayRequestedFrame!;
            Assert.That(legacy.RequestedArray, Is.False);
            Assert.That(arrayRequested.RequestedArray, Is.True);

            foreach (ColourFrame frame in new[] { legacy, arrayRequested })
            {
                Assert.That(frame.LaidOutInArray, Is.False, "A glyph with palette colours must use a regular RGBA texture.");
                Assert.That(frame.PreservedColour, Is.True);
                Assert.That(Array.Exists(frame.Pixels, static p => p.R > 240 && p.G < 16 && p.B < 16), Is.True, "The red layer was lost or tinted.");
                Assert.That(Array.Exists(frame.Pixels, static p => p.R < 16 && p.G > 240 && p.B > 240), Is.True, "The cyan layer was lost or tinted.");
            }

            Assert.That(arrayRequested.Pixels.AsSpan().SequenceEqual(legacy.Pixels), Is.True,
                "Selecting R8 must not change the pixels of a COLR glyph.");

            ColourFrame translucent = game.TranslucentArrayRequestedFrame!;
            Assert.That(translucent.RequestedArray, Is.True);
            Assert.That(translucent.LaidOutInArray, Is.False);
            Assert.That(translucent.PreservedColour, Is.True);
            int maximumRed = 0;

            foreach (Rgba32 pixel in translucent.Pixels)
            {
                if (pixel.R > pixel.G + pixel.B)
                    maximumRed = Math.Max(maximumRed, pixel.R);
            }

            Assert.That(maximumRed, Is.EqualTo(128),
                "A 50%-alpha red layer should be blended once over black, not premultiplied a second time.");
        }

        private static NamespacedResourceStore<byte[]> createResources() =>
            new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(OutlineColourGlyphTest).Assembly), "Resources");

        private static void verifyGlyphArrayAvailability()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;
            var renderer = new VeldridRenderer();

            try
            {
                try
                {
                    renderer.InitialiseOffline(frame_size, frame_size);
                }
                catch (Exception e)
                {
                    Assert.Ignore($"No D3D11 graphics device is available: {e.Message}");
                }

                if (renderer is not IGlyphTextureArrayRenderer arrayRenderer || !arrayRenderer.SupportsGlyphTextureArrays
                    || !GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph))
                    Assert.Ignore("Glyph texture-array rendering is unavailable on this D3D11 device or disabled by configuration.");
            }
            finally
            {
                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        private sealed record ColourFrame(bool RequestedArray, bool LaidOutInArray, bool PreservedColour, Rgba32[] Pixels);

        private sealed partial class ColourGlyphGame : Game
        {
            private readonly OffscreenGameHost host;
            private readonly OutlineFont font;
            private readonly SpriteText text = new SpriteText
            {
                Text = colour_glyph.ToString(),
                Font = new FontUsage(font_family, 100),
                Position = new Vector2(24, 16),
                Colour = Color4.Lime,
            };

            private FrameworkConfigManager config = null!;
            private Task<RgbaImage>? capture;
            private int framesInMode;

            public ColourFrame? LegacyFrame { get; private set; }
            public ColourFrame? ArrayRequestedFrame { get; private set; }
            public ColourFrame? TranslucentArrayRequestedFrame { get; private set; }

            public ColourGlyphGame(OffscreenGameHost host, OutlineFont font)
            {
                this.host = host;
                this.font = font;
            }

            [BackgroundDependencyLoader]
            private void load(FrameworkConfigManager config)
            {
                this.config = config;
                config.SetValue(FrameworkSetting.GlyphRenderingMode, GlyphRenderingMode.Legacy);
                Fonts.AddTextureSource(new OutlineGlyphStore(font, nameOverride: font_family));
                Add(text);
            }

            protected override void Update()
            {
                base.Update();

                if (++framesInMode < 8)
                    return;

                capture ??= host.CaptureAsync();

                if (!capture.IsCompleted)
                {
                    if (framesInMode > 120)
                        throw new TimeoutException("Timed out waiting for the colour glyph frame readback.");

                    return;
                }

                using RgbaImage image = capture.GetAwaiter().GetResult();
                bool requestedArray = text.ShouldUseGlyphTextureArray;
                char renderedGlyph = text.Text.ToString()[0];
                var glyph = Fonts.GetForSpriteText(font_family, renderedGlyph, requestedArray) as TexturedCharacterGlyph;
                bool preservedColour = glyph is { HasColour: true, Texture: not GlyphAtlasRegion };
                var frame = new ColourFrame(requestedArray, text.UsesGlyphTextureArrayLayout, preservedColour, image.PixelSpan.ToArray());

                if (LegacyFrame == null)
                {
                    LegacyFrame = frame;
                    config.SetValue(FrameworkSetting.GlyphRenderingMode, GlyphRenderingMode.R8GlyphArray);
                    framesInMode = 0;
                    capture = null;
                }
                else if (ArrayRequestedFrame == null)
                {
                    ArrayRequestedFrame = frame;
                    text.Text = '\ue001'.ToString();
                    framesInMode = 0;
                    capture = null;
                }
                else
                {
                    TranslucentArrayRequestedFrame = frame;
                    host.Exit();
                }
            }
        }
    }
}
