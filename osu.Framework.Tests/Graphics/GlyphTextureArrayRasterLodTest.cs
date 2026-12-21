// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Imaging;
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
    public partial class GlyphTextureArrayRasterLodTest
    {
        private const string latin_font_name = "RasterLodRoboto";
        private const string cjk_font_name = "RasterLodCjk";
        private const float font_size = 20;
        private const float outer_scale = 4f;

        [Test]
        public void TestSteadyScaleSelectsHigherLodWithoutChangingLayout()
        {
            runOffscreen(new SteadyScaleGame(), "r8-raster-lod-steady");
        }

        [Test]
        public void TestScaleAnimationDoesNotCommitLodEveryFrame()
        {
            runOffscreen(new AnimationGame(), "r8-raster-lod-anim");
        }

        [Test]
        public void TestPendingLodKeepsPreviousGlyphsAndHonoursMaxResolution()
        {
            runOffscreen(new FallbackAndCapGame(), "r8-raster-lod-fallback");
        }

        [Test]
        public void TestReturningToCommittedScaleClearsPendingLod()
        {
            runOffscreen(new ReturnToCommittedScaleGame(), "r8-raster-lod-return");
        }

        [Test]
        public void TestRenderScaledFontLodComparison()
        {
            string comparisonPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, "scaled-font-lod-cmp.png");
            runOffscreen(new ComparisonGame(comparisonPath), "r8-raster-lod-cmp", 1280, 720);
            Assert.That(File.Exists(comparisonPath), Is.True, "Comparison image was not written.");
            Assert.That(Path.GetFullPath(comparisonPath), Does.StartWith(Path.GetFullPath(TestContext.CurrentContext.WorkDirectory)));
        }

        private static void runOffscreen(LodGame game, string hostName, int width = 960, int height = 540)
        {
            string storagePath = Path.Combine(Path.GetTempPath(), $"of-r8-lod-{Guid.NewGuid():N}");
            Directory.CreateDirectory(storagePath);

            if (!tryInitialiseOffscreenRenderer())
                return;

            try
            {
                using (var host = new OffscreenGameHost(hostName, width, height, storagePath))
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
                Assert.Fail("R8 raster LOD verification did not complete.");
        }

        private static bool tryInitialiseOffscreenRenderer()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();

            try
            {
                renderer.InitialiseOffline(960, 540, depth: true);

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

        private abstract partial class LodGame : TestGame
        {
            private OutlineFont? latinFont;
            private OutlineGlyphStore? latinStore;
            private OutlineGlyphStore? cjkStore;

            public bool Completed { get; protected set; }

            public string? Failure { get; protected set; }

            public string? IgnoreReason { get; protected set; }

            [BackgroundDependencyLoader]
            private void load()
            {
                var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
                latinFont = new OutlineFont(resources, "Fonts/Roboto/Roboto") { Resolution = 100 };
                latinFont.LoadAsync().GetAwaiter().GetResult();
                latinStore = new OutlineGlyphStore(latinFont, nameOverride: latin_font_name);
                latinStore.LoadFontAsync().GetAwaiter().GetResult();

                const string cjk_path = "/usr/share/fonts/truetype/wqy/wqy-microhei.ttc";

                if (File.Exists(cjk_path))
                {
                    cjkStore = new OutlineGlyphStore(cjk_path, cjk_font_name);
                    cjkStore.LoadFontAsync().GetAwaiter().GetResult();
                }
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                Fonts.EnableGlyphTextureArrayForVisualTest();
                Fonts.AddTextureSource(latinStore!);

                if (cjkStore != null)
                    Fonts.AddTextureSource(cjkStore);
            }

            protected void Fail(string message)
            {
                Failure = message;
                Exit();
            }

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);
                latinStore?.Dispose();
                latinFont?.Dispose();
                cjkStore?.Dispose();
            }
        }

        private partial class SteadyScaleGame : LodGame
        {
            private SpriteText? digits;
            private SpriteText? percentage;
            private SpriteText? baselineDigits;
            private float baselineWidth;
            private float baselinePercentageWidth;
            private int frames;
            private bool started;
            private bool scaled;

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
                    Add(baselineDigits = new SpriteText
                    {
                        Font = new FontUsage(latin_font_name, font_size, fixedWidth: true),
                        Text = "1234567890",
                    });
                    Add(digits = new SpriteText
                    {
                        Font = new FontUsage(latin_font_name, font_size, fixedWidth: true),
                        Text = "1234567890",
                        Position = new Vector2(0, 40),
                    });
                    Add(percentage = new SpriteText
                    {
                        Font = new FontUsage(latin_font_name, font_size, fixedWidth: true),
                        Text = "98.76%",
                        Position = new Vector2(0, 80),
                    });
                    return;
                }

                frames++;

                if (frames > 600)
                {
                    Fail("Timed out waiting for steady-scale raster LOD.");
                    return;
                }

                try
                {
                    if (!scaled)
                    {
                        if (digits?.IsGlyphDrawReady != true || percentage?.IsGlyphDrawReady != true || baselineDigits?.IsGlyphDrawReady != true)
                            return;

                        baselineWidth = digits.DrawWidth;
                        baselinePercentageWidth = percentage.DrawWidth;
                        digits.Scale = new Vector2(outer_scale);
                        percentage.Scale = new Vector2(outer_scale);
                        scaled = true;
                        frames = 0;
                        return;
                    }

                    if (digits?.IsGlyphDrawReady != true || percentage?.IsGlyphDrawReady != true)
                        return;

                    if (digits.CommittedRasterResolution <= 0)
                        return;

                    Assert.That(digits.RasterLodScale, Is.GreaterThanOrEqualTo(3f));
                    Assert.That(digits.CommittedRasterResolution, Is.GreaterThan(100));
                    Assert.That(digits.CommittedRasterResolution, Is.LessThanOrEqualTo(GlyphRasterLod.MAX_RASTER_RESOLUTION));
                    Assert.That(Precision.AlmostEquals(digits.DrawWidth, baselineWidth, 0.05f), Is.True,
                        $"FixedWidth DrawWidth {digits.DrawWidth} changed from {baselineWidth} after LOD.");
                    Assert.That(Precision.AlmostEquals(percentage.DrawWidth, baselinePercentageWidth, 0.05f), Is.True,
                        $"Percentage DrawWidth {percentage.DrawWidth} changed from {baselinePercentageWidth} after LOD.");
                    Assert.That(digits.UsesGlyphTextureArrayLayout, Is.True);

                    var lodGlyph = Fonts.GetForSpriteText(latin_font_name, '8', true, digits.CommittedRasterResolution);
                    var baseGlyph = Fonts.GetForSpriteText(latin_font_name, '8', true);
                    Assert.That(lodGlyph, Is.Not.Null);
                    Assert.That(baseGlyph, Is.Not.Null);
                    Assert.That(lodGlyph!.Texture.Width, Is.GreaterThan(baseGlyph!.Texture.Width));
                    Assert.That(Precision.AlmostEquals(lodGlyph.Width, baseGlyph.Width, 0.001f), Is.True);

                    Completed = true;
                    Exit();
                }
                catch (Exception exception)
                {
                    Fail(exception.ToString());
                }
            }
        }

        private partial class AnimationGame : LodGame
        {
            private SpriteText? digits;
            private int frames;
            private bool started;
            private int commitsDuringAnimation;
            private int glyphCountAtAnimationStart;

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
                    Add(digits = new SpriteText
                    {
                        Font = new FontUsage(latin_font_name, font_size, fixedWidth: true),
                        Text = "1234567890",
                    });
                    return;
                }

                frames++;

                if (frames > 600)
                {
                    Fail("Timed out waiting for animated raster LOD.");
                    return;
                }

                try
                {
                    if (digits == null)
                        return;

                    if (frames == 1)
                    {
                        if (!digits.IsGlyphDrawReady)
                        {
                            frames = 0;
                            return;
                        }

                        glyphCountAtAnimationStart = Fonts.GlyphTextureArrayGlyphCount;
                        digits.ScaleTo(outer_scale, 500);
                        return;
                    }

                    if (digits.Transforms.Any())
                    {
                        commitsDuringAnimation = digits.RasterLodCommitCount;
                        Assert.That(digits.CommittedRasterResolution, Is.Zero, "LOD must not commit while scale is animating.");
                        return;
                    }

                    if (frames < 40)
                        return;

                    Assert.That(commitsDuringAnimation, Is.Zero);
                    Assert.That(Fonts.GlyphTextureArrayGlyphCount, Is.LessThan(glyphCountAtAnimationStart + 80),
                        "Per-frame scaling rasterised too many glyph variants.");

                    Completed = true;
                    Exit();
                }
                catch (Exception exception)
                {
                    Fail(exception.ToString());
                }
            }
        }

        private partial class FallbackAndCapGame : LodGame
        {
            private SpriteText? digits;
            private int frames;
            private bool started;
            private bool scaled;
            private bool sawFallbackFrame;
            private int textureWidthBeforeLod;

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
                    Add(digits = new SpriteText
                    {
                        Font = new FontUsage(latin_font_name, font_size, fixedWidth: true),
                        Text = "1234567890",
                    });
                    return;
                }

                frames++;

                if (frames > 600)
                {
                    Fail("Timed out waiting for LOD fallback verification.");
                    return;
                }

                try
                {
                    if (digits == null)
                        return;

                    if (!scaled)
                    {
                        if (!digits.IsGlyphDrawReady)
                            return;

                        var glyph = Fonts.GetForSpriteText(latin_font_name, '8', true);
                        Assert.That(glyph, Is.Not.Null);
                        textureWidthBeforeLod = glyph!.Texture.Width;
                        digits.Scale = new Vector2(8);
                        scaled = true;
                        frames = 0;
                        return;
                    }

                    Assert.That(digits.IsGlyphDrawReady, Is.True, "Pending higher LOD must keep the previous glyphs drawable.");

                    foreach (var character in digits.CharactersForLodTesting)
                    {
                        Assert.That(character.Texture, Is.Not.Null);
                        Assert.That(character.Texture.Width, Is.GreaterThan(0));
                    }

                    if (digits.CommittedRasterResolution <= 0)
                    {
                        sawFallbackFrame = true;
                        return;
                    }

                    Assert.That(sawFallbackFrame, Is.True);
                    Assert.That(digits.CommittedRasterResolution, Is.LessThanOrEqualTo((int)GlyphRasterLod.MAX_RASTER_RESOLUTION));
                    Assert.That(GlyphRasterLod.GetRasterResolution(100, 8), Is.EqualTo(400));

                    var lodGlyph = Fonts.GetForSpriteText(latin_font_name, '8', true, digits.CommittedRasterResolution);
                    Assert.That(lodGlyph, Is.Not.Null);
                    Assert.That(lodGlyph!.Texture.Width, Is.GreaterThanOrEqualTo(textureWidthBeforeLod));

                    Completed = true;
                    Exit();
                }
                catch (Exception exception)
                {
                    Fail(exception.ToString());
                }
            }
        }

        private partial class ReturnToCommittedScaleGame : LodGame
        {
            private SpriteText? digits;
            private int frames;
            private bool started;
            private bool raised;
            private bool returned;
            private bool sawPendingHigherTier;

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
                    Add(digits = new SpriteText
                    {
                        Font = new FontUsage(latin_font_name, font_size, fixedWidth: true),
                        Text = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123",
                    });
                    return;
                }

                frames++;

                if (frames > 600)
                {
                    Fail(sawPendingHigherTier
                        ? "Timed out waiting for the pending LOD tier to clear."
                        : "Timed out before a higher LOD tier became pending.");
                    return;
                }

                try
                {
                    if (digits == null || !digits.IsGlyphDrawReady)
                        return;

                    if (!raised)
                    {
                        digits.Scale = new Vector2(outer_scale);
                        raised = true;
                        frames = 0;
                        return;
                    }

                    if (!returned)
                    {
                        if (digits.PendingRasterResolution > 0 && digits.CommittedRasterResolution == 0)
                        {
                            sawPendingHigherTier = true;
                            digits.Scale = Vector2.One;
                            returned = true;
                            frames = 0;
                        }

                        return;
                    }

                    if (digits.RasterLodScale > GlyphRasterLod.MIN_LOD_SCALE)
                        return;

                    Assert.That(sawPendingHigherTier, Is.True);
                    Assert.That(digits.PendingRasterResolution, Is.Zero);
                    Assert.That(digits.CommittedRasterResolution, Is.Zero);
                    Completed = true;
                    Exit();
                }
                catch (Exception exception)
                {
                    Fail(exception.ToString());
                }
            }
        }

        private partial class ComparisonGame : LodGame
        {
            private readonly string outputPath;
            private SpriteText? lodDigits;
            private int frames;
            private bool started;
            private bool captured;
            private System.Threading.Tasks.Task<RgbaImage>? captureTask;

            public ComparisonGame(string outputPath)
            {
                this.outputPath = outputPath;
            }

            [Resolved]
            private GameHost host { get; set; } = null!;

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
                    addSampleRow("BASE", disableLod: true);
                    addSampleRow("LOD", disableLod: false);
                    return;
                }

                frames++;

                if (frames > 720)
                {
                    Fail("Timed out waiting for comparison capture.");
                    return;
                }

                if (lodDigits == null || lodDigits.CommittedRasterResolution <= 0 || !lodDigits.IsGlyphDrawReady)
                    return;

                if (host is not OffscreenGameHost offscreen)
                {
                    Fail("Comparison capture requires OffscreenGameHost.");
                    return;
                }

                if (!captured)
                {
                    captured = true;
                    captureTask = offscreen.CaptureAsync();
                    return;
                }

                if (captureTask == null || !captureTask.IsCompleted)
                    return;

                try
                {
                    using RgbaImage image = captureTask.GetResultSafely();
                    string? directory = Path.GetDirectoryName(outputPath);

                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);

                    using var stream = File.Create(outputPath);
                    image.SaveAsPng(stream);
                    Completed = true;
                }
                catch (Exception exception)
                {
                    Failure = exception.ToString();
                }

                Exit();
            }

            private float nextY = 12;

            private void addSampleRow(string tag, bool disableLod)
            {
                addLine(createText(latin_font_name, $"{tag} 98.76%", disableLod, fixedWidth: true));
                var digits = createText(latin_font_name, $"{tag} 1234567890", disableLod, fixedWidth: true);
                addLine(digits);

                if (!disableLod)
                    lodDigits = digits;

                if (Fonts.TryGetCachedSpriteTextGlyph(cjk_font_name, '汉', true, out _) || cjkAvailable())
                    addLine(createText(cjk_font_name, $"{tag} 汉字清晰度", disableLod, fixedWidth: false));

                nextY += 16;
            }

            private void addLine(SpriteText text)
            {
                text.Position = new Vector2(16, nextY);
                Add(text);
                nextY += font_size * outer_scale + 6;
            }

            private bool cjkAvailable()
            {
                try
                {
                    return Fonts.GetForSpriteText(cjk_font_name, '汉', true) != null;
                }
                catch
                {
                    return false;
                }
            }

            private static SpriteText createText(string fontName, string text, bool disableLod, bool fixedWidth)
                => new SpriteText
                {
                    Font = new FontUsage(fontName, font_size, fixedWidth: fixedWidth),
                    Text = text,
                    DisableRasterLod = disableLod,
                    Scale = new Vector2(outer_scale),
                };
        }
    }

}
