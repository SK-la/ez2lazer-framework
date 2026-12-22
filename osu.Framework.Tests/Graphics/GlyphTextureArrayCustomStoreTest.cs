// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osu.Framework.Text;
using osu.Framework.Utils;
using osuTK;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public partial class GlyphTextureArrayCustomStoreTest
    {
        private const string custom_font_name = "JIYU";
        private const float glyph_metric_scale = 0.125f;
        private const int glyph_pixel_size = 100;
        private const float expected_custom_height = glyph_pixel_size * glyph_metric_scale;
        private const string latin_font_name = "CustomStoreRankRoboto";

        [Test]
        public void TestCustomBitmapStoreKeepsStableSizeOnFirstR8Load()
        {
            runOffscreen(new CustomStoreGame(), "r8-custom-store-size");
        }

        [Test]
        public void TestFontStoreRankTextKeepsLayoutSizeOnR8()
        {
            runOffscreen(new RankLayoutGame(), "r8-rank-layout-size");
        }

        private static void runOffscreen(ProbeGame game, string hostName)
        {
            string storagePath = Path.Combine(Path.GetTempPath(), $"of-r8-custom-store-{Guid.NewGuid():N}");
            Directory.CreateDirectory(storagePath);

            if (!tryInitialiseOffscreenRenderer())
                return;

            try
            {
                using (var host = new OffscreenGameHost(hostName, 640, 360, storagePath))
                {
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

            if (game.IgnoreReason != null)
                Assert.Ignore(game.IgnoreReason);

            if (game.Failure != null)
                Assert.Fail(game.Failure);

            if (!game.Completed)
                Assert.Fail("R8 custom glyph store verification did not complete.");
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

        private abstract partial class ProbeGame : TestGame
        {
            public bool Completed { get; protected set; }

            public string? Failure { get; protected set; }

            public string? IgnoreReason { get; protected set; }

            protected void Fail(string message)
            {
                Failure = message;
                Exit();
            }
        }

        private partial class CustomStoreGame : ProbeGame
        {
            private CustomBitmapText? comboText;
            private SpriteText? fontStoreText;
            private int frames;
            private bool started;
            private bool switchedCharacter;
            private float settledHeight;

            protected internal override IDictionary<FrameworkSetting, object> GetFrameworkConfigDefaults()
                => new Dictionary<FrameworkSetting, object>
                {
                    [FrameworkSetting.GlyphRenderingMode] = GlyphRenderingMode.R8Glyph,
                };

            protected override void LoadComplete()
            {
                base.LoadComplete();
                Fonts.EnableGlyphTextureArrayForVisualTest();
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

                    Add(comboText = new CustomBitmapText
                    {
                        Font = new FontUsage(custom_font_name, 1),
                        Text = "0",
                        UseFullGlyphHeight = false,
                    });
                    Add(fontStoreText = new SpriteText
                    {
                        Font = FrameworkFont.Regular.With(size: 24),
                        Text = "A",
                        Position = new Vector2(0, 40),
                    });
                    return;
                }

                frames++;

                if (frames > 600)
                {
                    Fail("Timed out waiting for custom glyph store layout.");
                    return;
                }

                if (comboText == null || fontStoreText == null)
                    return;

                try
                {
                    if (!switchedCharacter)
                    {
                        if (comboText.LoadState < LoadState.Loaded)
                            return;

                        Assert.That(comboText.HeightAtLoadComplete, Is.GreaterThan(0),
                            $"Custom bitmap text Height at LoadComplete was {comboText.HeightAtLoadComplete}.");
                        Assert.That(Precision.AlmostEquals(comboText.HeightAtLoadComplete, expected_custom_height, 0.05f), Is.True,
                            $"Custom bitmap text Height at LoadComplete {comboText.HeightAtLoadComplete} should match glyph height {expected_custom_height}.");

                        settledHeight = comboText.Height;
                        Assert.That(Precision.AlmostEquals(settledHeight, comboText.HeightAtLoadComplete, 0.05f), Is.True,
                            $"Custom bitmap text Height settled at {settledHeight} after LoadComplete {comboText.HeightAtLoadComplete}.");
                        Assert.That(comboText.UsesGlyphTextureArrayLayout, Is.False,
                            "Custom bitmap glyphs should not be forced onto the R8 array layout.");

                        comboText.Text = "Z";
                        switchedCharacter = true;
                        frames = 0;
                        return;
                    }

                    Assert.That(comboText.Height, Is.GreaterThan(0),
                        $"Custom bitmap text Height dropped to {comboText.Height} when laying out a new character.");
                    Assert.That(Precision.AlmostEquals(comboText.Height, expected_custom_height, 0.05f), Is.True,
                        $"Custom bitmap text Height {comboText.Height} changed after a new character.");

                    if (!fontStoreText.IsGlyphDrawReady)
                        return;

                    Assert.That(fontStoreText.UsesGlyphTextureArrayLayout, Is.True,
                        "FontStore SpriteText should keep the R8 glyph array path.");
                    Assert.That(fontStoreText.Height, Is.GreaterThan(0));

                    Completed = true;
                    Exit();
                }
                catch (Exception exception)
                {
                    Fail(exception.ToString());
                }
            }
        }

        private partial class RankLayoutGame : ProbeGame
        {
            private OutlineFont? outlineFont;
            private OutlineGlyphStore? glyphStore;
            private SpriteText? rankText;
            private int frames;
            private bool started;
            private bool scaled;
            private float loadCompleteHeight;
            private float unscaledHeight;
            private float unscaledDrawHeight;

            [BackgroundDependencyLoader]
            private void load()
            {
                var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
                outlineFont = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
                outlineFont.LoadAsync().GetAwaiter().GetResult();
                glyphStore = new OutlineGlyphStore(outlineFont, nameOverride: latin_font_name);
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

                if (!Fonts.UsesGlyphTextureArray)
                {
                    IgnoreReason = "Glyph texture arrays are not enabled for the offscreen renderer.";
                    Exit();
                    return;
                }

                if (!started)
                {
                    started = true;
                    Add(rankText = new RankProbeText
                    {
                        Font = new FontUsage(latin_font_name, 106),
                        Text = "S",
                    });
                    return;
                }

                frames++;

                if (frames > 600)
                {
                    Fail("Timed out waiting for rank-like SpriteText layout.");
                    return;
                }

                if (rankText is not RankProbeText probe)
                    return;

                try
                {
                    if (!scaled)
                    {
                        if (!probe.IsGlyphDrawReady)
                            return;

                        loadCompleteHeight = probe.HeightAtLoadComplete;
                        unscaledHeight = probe.Height;
                        unscaledDrawHeight = probe.DrawHeight;

                        Assert.That(unscaledHeight, Is.GreaterThan(0));

                        probe.Scale = new Vector2(2);
                        scaled = true;
                        frames = 0;
                        return;
                    }

                    if (!probe.IsGlyphDrawReady)
                        return;

                    if (frames < 16)
                        return;

                    Assert.That(Precision.AlmostEquals(probe.Height, unscaledHeight, 0.05f), Is.True,
                        $"Rank-like layout Height {probe.Height} changed from {unscaledHeight} after magnification.");
                    Assert.That(Precision.AlmostEquals(probe.DrawHeight, unscaledDrawHeight, 0.05f), Is.True,
                        $"Rank-like DrawHeight {probe.DrawHeight} changed from {unscaledDrawHeight} after magnification.");

                    float screenHeight = Vector2.Distance(probe.ScreenSpaceDrawQuad.TopLeft, probe.ScreenSpaceDrawQuad.BottomLeft);
                    Assert.That(screenHeight, Is.GreaterThan(unscaledDrawHeight * 1.5f),
                        $"Rank-like screen height {screenHeight} did not grow with scale from {unscaledDrawHeight}.");
                    Assert.That(loadCompleteHeight == 0 || Precision.AlmostEquals(loadCompleteHeight, unscaledHeight, 0.05f), Is.True,
                        $"Rank-like Height at LoadComplete {loadCompleteHeight} should be unset or match settled Height {unscaledHeight}.");
                    Assert.That(probe.UsesGlyphTextureArrayLayout, Is.True);

                    Completed = true;
                    Exit();
                }
                catch (Exception exception)
                {
                    Fail(exception.ToString());
                }
            }

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);
                glyphStore?.Dispose();
                outlineFont?.Dispose();
            }
        }

        private partial class CustomBitmapText : SpriteText
        {
            private BitmapGlyphStore? glyphStore;

            public float HeightAtLoadComplete { get; private set; }

            [BackgroundDependencyLoader]
            private void load(IRenderer renderer)
            {
                glyphStore = new BitmapGlyphStore(renderer);
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                HeightAtLoadComplete = Height;
            }

            protected override TextBuilder CreateTextBuilder(ITexturedGlyphLookupStore store)
                => base.CreateTextBuilder(glyphStore!);
        }

        private partial class RankProbeText : SpriteText
        {
            public float HeightAtLoadComplete { get; private set; }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                HeightAtLoadComplete = Height;
            }
        }

        private sealed class BitmapGlyphStore : ITexturedGlyphLookupStore
        {
            private readonly Dictionary<char, ITexturedCharacterGlyph?> cache = new Dictionary<char, ITexturedCharacterGlyph?>();
            private readonly Texture texture;

            public BitmapGlyphStore(IRenderer renderer)
            {
                texture = renderer.CreateTexture(glyph_pixel_size, glyph_pixel_size);
                texture.SetData(new TextureUpload(new RgbaImage(glyph_pixel_size, glyph_pixel_size, new Rgba32(255, 255, 255, 255))));
            }

            public ITexturedCharacterGlyph? Get(string? textureName, char character)
            {
                if (cache.TryGetValue(character, out var cached))
                    return cached;

                var glyph = new TexturedCharacterGlyph(
                    new CharacterGlyph(character, 0, 0, glyph_pixel_size, glyph_pixel_size, null),
                    texture,
                    glyph_metric_scale);
                cache[character] = glyph;
                return glyph;
            }

            public Task<ITexturedCharacterGlyph?> GetAsync(string fontName, char character)
                => Task.FromResult(Get(fontName, character));
        }
    }
}
