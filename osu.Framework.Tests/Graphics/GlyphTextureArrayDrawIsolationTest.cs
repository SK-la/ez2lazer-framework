// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.IO.Stores;
using osu.Framework.Layout;
using osu.Framework.Platform;
using osu.Framework.Utils;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public partial class GlyphTextureArrayDrawIsolationTest
    {
        [Test]
        public void TestGlyphAtlasRegionDoesNotUseLegacyTextureShader()
        {
            Texture legacyTexture = new DummyRenderer().CreateTexture(8, 8);
            var atlasRegion = new GlyphAtlasRegion(legacyTexture, new RectangleI(1, 1, 4, 4), 0);

            Assert.That(SpriteText.SpriteTextDrawNode.UsesLegacyTextureShader(legacyTexture), Is.True);
            Assert.That(SpriteText.SpriteTextDrawNode.UsesLegacyTextureShader(atlasRegion), Is.False);
        }

        [Test]
        public void TestParentInvalidationWithSpentLayoutBudgetKeepsArrayDrawNodes()
        {
            runOffscreen(new BudgetInvalidationGame(), "r8-draw-isolation");
        }

        private static void runOffscreen(IsolationGame game, string hostName)
        {
            if (!tryInitialiseOffscreenRenderer())
                return;

            string storagePath = Path.Combine(Path.GetTempPath(), $"of-r8-isolation-{Guid.NewGuid():N}");
            Directory.CreateDirectory(storagePath);

            try
            {
                using (var host = new OffscreenGameHost(hostName, 640, 360, storagePath))
                {
                    game.HostForCapture = host;
                    host.Run(game);
                }
            }
            finally
            {
                FontStore.BeginGlyphLoadFrame();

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
                Assert.Fail("R8 draw isolation verification did not complete.");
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

        private abstract partial class IsolationGame : TestGame
        {
            public bool Completed { get; protected set; }

            public string? Failure { get; protected set; }

            public string? IgnoreReason { get; protected set; }

            public OffscreenGameHost? HostForCapture { get; set; }

            protected void Fail(string message)
            {
                Failure = message;
                Exit();
            }
        }

        private partial class BudgetInvalidationGame : IsolationGame
        {
            private const string sample_text = "GlyphArrayRow keeps its colour";

            private SpriteText? text;
            private int frames;
            private bool started;
            private int stableFrames;
            private bool stressed;
            private int recoveredFrames;
            private bool captured;
            private float settledWidth;
            private float settledHeight;
            private Task<RgbaImage>? captureTask;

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

                    Add(new Container
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Child = text = new SpriteText
                        {
                            RelativeSizeAxes = Axes.X,
                            Font = FrameworkFont.Regular.With(size: 28),
                            Text = sample_text,
                            AllowMultiline = false,
                        },
                    });
                    return;
                }

                frames++;

                if (frames > 600)
                {
                    Fail($"Timed out waiting for R8 draw isolation. Ready={text?.IsGlyphDrawReady} Valid={text?.HasValidCharacterLayout} Nodes={text?.AppliedGlyphDrawNodeCount}.");
                    return;
                }

                if (text == null)
                    return;

                try
                {
                    if (captured)
                    {
                        if (captureTask == null || !captureTask.IsCompleted)
                            return;

                        using RgbaImage image = captureTask.GetResultSafely();
                        int whitePixels = 0;
                        int redPixels = 0;
                        int sampleWidth = Math.Min(image.Width, 320);
                        int sampleHeight = Math.Min(image.Height, 48);

                        for (int y = 0; y < sampleHeight; y++)
                        {
                            for (int x = 0; x < sampleWidth; x++)
                            {
                                Rgba32 pixel = image[x, y];

                                if (pixel.R > 140 && pixel.G < 40 && pixel.B < 40)
                                    redPixels++;
                                else if (pixel.R > 140 && pixel.G > 140 && pixel.B > 140)
                                    whitePixels++;
                            }
                        }

                        Assert.That(redPixels, Is.EqualTo(0), "R8 glyphs were sampled as red by the legacy texture shader.");
                        Assert.That(whitePixels, Is.GreaterThan(20), "The recovered line did not draw visible coverage.");
                        Assert.That(text.GlyphDrawNodesStayOnArrayPath, Is.True);
                        Assert.That(Precision.AlmostEquals(text.DrawWidth, settledWidth, 0.5f), Is.True);
                        Assert.That(Precision.AlmostEquals(text.Height, settledHeight, 0.5f), Is.True);

                        Completed = true;
                        Exit();
                        return;
                    }

                    if (!stressed)
                    {
                        if (!text.IsGlyphDrawReady || !text.HasValidCharacterLayout || !text.UsesGlyphTextureArrayLayout)
                            return;

                        if (!FontStore.ShouldPaceGlyphWork)
                        {
                            stableFrames++;
                            return;
                        }

                        stableFrames++;

                        if (stableFrames < 2)
                            return;

                        settledWidth = text.DrawWidth;
                        settledHeight = text.Height;
                        FontStore.ChargeLayout(long.MaxValue / 4);
                        Assert.That(FontStore.IsLayoutBudgetSpent, Is.True, "The R8 layout budget must be spent before the parent invalidation.");

                        text.Invalidate(Invalidation.DrawSize, InvalidationSource.Parent);

                        Assert.That(text.HasValidCharacterLayout, Is.False);
                        Assert.That(text.IsGlyphDrawReady, Is.False);
                        Assert.That(text.CharactersForDraw.Count, Is.GreaterThan(0));
                        Assert.That(text.UsesGlyphTextureArrayLayout, Is.True);
                        stressed = true;
                        frames = 0;
                        return;
                    }

                    Assert.That(Precision.AlmostEquals(text.DrawWidth, settledWidth, 0.5f), Is.True,
                        $"Width changed from {settledWidth} to {text.DrawWidth} after the budget miss.");
                    Assert.That(Precision.AlmostEquals(text.Height, settledHeight, 0.5f), Is.True,
                        $"Height changed from {settledHeight} to {text.Height} after the budget miss.");

                    if (!text.IsGlyphDrawReady || !text.HasValidCharacterLayout)
                        return;

                    if (!text.GlyphDrawNodesStayOnArrayPath || text.AppliedGlyphDrawNodeCount < 3)
                    {
                        recoveredFrames++;
                        return;
                    }

                    recoveredFrames++;

                    if (recoveredFrames < 3)
                        return;

                    if (HostForCapture == null)
                    {
                        Fail("Draw isolation capture requires OffscreenGameHost.");
                        return;
                    }

                    captured = true;
                    captureTask = HostForCapture.CaptureAsync();
                }
                catch (Exception exception)
                {
                    Fail(exception.ToString());
                }
            }
        }
    }
}
