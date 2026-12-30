// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Extensions;
using osu.Framework.Development;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.Graphics.Video;
using osu.Framework.IO.Stores;
using osu.Framework.Platform;
using osuTK;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public partial class OffscreenTextureResamplingGpuTest
    {
        private const int viewport = 64;

        [Test]
        public void TestUpscaledSpriteUsesSelectedKernel()
        {
            var result = run(new ResamplingGame(ResamplingScenario.UpscaledSprite));

            Assert.That(result.Linear, Is.Not.Null);
            Assert.That(pixelsDiffer(result.Linear!, result.Bicubic!), Is.True, "Bicubic upscale matched Linear.");
            Assert.That(pixelsDiffer(result.Linear!, result.Lanczos!), Is.True, "Lanczos2 upscale matched Linear.");
            Assert.That(pixelsDiffer(result.Bicubic!, result.Lanczos!), Is.True, "Lanczos2 upscale matched Bicubic.");
        }

        [Test]
        public void TestLocalLinearOverrideIgnoresGlobalBicubic()
        {
            var result = run(new ResamplingGame(ResamplingScenario.LocalLinearOverride));

            Assert.That(pixelsDiffer(result.Linear!, result.Bicubic!), Is.False, "Local Linear override still followed the global Bicubic kernel.");
        }

        [Test]
        public void TestAtlasNearestAndDownscaleKeepLinearPath()
        {
            var atlas = run(new ResamplingGame(ResamplingScenario.AtlasUpscale));
            var nearest = run(new ResamplingGame(ResamplingScenario.NearestUpscale));
            var downscale = run(new ResamplingGame(ResamplingScenario.Downscale));

            Assert.That(pixelsDiffer(atlas.Linear!, atlas.Bicubic!), Is.False, "Atlas texture changed when global Bicubic was enabled.");
            Assert.That(pixelsDiffer(nearest.Linear!, nearest.Bicubic!), Is.False, "Nearest-filtered texture changed when global Bicubic was enabled.");
            Assert.That(pixelsDiffer(downscale.Linear!, downscale.Bicubic!), Is.False, "Downscaled texture left the mipmap+Linear path.");
        }

        [Test]
        public void TestBufferedContainerNonOneToOneBlitUsesSelectedKernel()
        {
            var result = run(new ResamplingGame(ResamplingScenario.BufferedUpscale));

            Assert.That(pixelsDiffer(result.Linear!, result.Bicubic!), Is.True, "BufferedContainer upscale blit matched Linear.");
        }

        [Test]
        public void TestUpscaledVideoUsesSelectedKernel()
        {
            var result = run(new ResamplingGame(ResamplingScenario.UpscaledVideo));

            if (result.Ignored)
                Assert.Ignore(result.IgnoreReason ?? "Video resampling test ignored.");

            Assert.That(pixelsDiffer(result.Linear!, result.Bicubic!), Is.True, "Bicubic video upscale matched Linear.");
            Assert.That(pixelsDiffer(result.Linear!, result.Lanczos!), Is.True, "Lanczos2 video upscale matched Linear.");
        }

        private static ResamplingResult run(ResamplingGame game)
        {
            ensureOffscreenRenderer();

            string storagePath = Path.Combine(Path.GetTempPath(), $"of-resample-{Guid.NewGuid():N}");
            Directory.CreateDirectory(storagePath);

            try
            {
                using (var host = new OffscreenGameHost("texture-resampling", viewport, viewport, storagePath))
                    host.Run(game);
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
                return new ResamplingResult { Ignored = true, IgnoreReason = game.IgnoreReason };

            if (game.Failure != null)
                Assert.Fail(game.Failure);

            Assert.That(game.Completed, Is.True, "Resampling GPU scene did not complete.");
            return game.Result;
        }

        private static void ensureOffscreenRenderer()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;
            var renderer = new VeldridRenderer();

            try
            {
                try
                {
                    renderer.InitialiseOffline(viewport, viewport, depth: true);
                }
                catch (Exception exception)
                {
                    Assert.Ignore($"Offscreen renderer is unavailable: {exception.Message}");
                }
            }
            finally
            {
                if (renderer.IsInitialised)
                    renderer.DisposeOffline();
                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        private static bool pixelsDiffer(Rgba32[] a, Rgba32[] b)
        {
            if (a.Length != b.Length)
                return true;

            for (int i = 0; i < a.Length; i++)
            {
                if (!a[i].Equals(b[i]))
                    return true;
            }

            return false;
        }

        private enum ResamplingScenario
        {
            UpscaledSprite,
            LocalLinearOverride,
            AtlasUpscale,
            NearestUpscale,
            Downscale,
            BufferedUpscale,
            UpscaledVideo,
        }

        private sealed class ResamplingResult
        {
            public Rgba32[]? Linear;
            public Rgba32[]? Bicubic;
            public Rgba32[]? Lanczos;
            public bool Ignored;
            public string? IgnoreReason;
        }

        private partial class ResamplingGame : Game
        {
            private readonly ResamplingScenario scenario;
            private FrameworkConfigManager config = null!;
            private Sprite? sprite;
            private Video? video;
            private int frames;
            private int stage;
            private bool capturing;

            public bool Completed { get; private set; }

            public string? Failure { get; private set; }

            public string? IgnoreReason { get; private set; }

            public ResamplingResult Result { get; } = new ResamplingResult();

            public ResamplingGame(ResamplingScenario scenario)
            {
                this.scenario = scenario;
            }

            [BackgroundDependencyLoader]
            private void load(IRenderer renderer, FrameworkConfigManager config)
            {
                this.config = config;
                config.SetValue(FrameworkSetting.TextureResampling, TextureResamplingMode.Linear);

                switch (scenario)
                {
                    case ResamplingScenario.UpscaledSprite:
                    case ResamplingScenario.LocalLinearOverride:
                        sprite = createSprite(renderer, 8, false, TextureFilteringMode.Linear);
                        if (scenario == ResamplingScenario.LocalLinearOverride)
                            sprite.Resampling = TextureResampling.Linear;
                        Add(sprite);
                        break;

                    case ResamplingScenario.AtlasUpscale:
                        sprite = createAtlasSprite(renderer);
                        Add(sprite);
                        break;

                    case ResamplingScenario.NearestUpscale:
                        sprite = createSprite(renderer, 8, false, TextureFilteringMode.Nearest);
                        Add(sprite);
                        break;

                    case ResamplingScenario.Downscale:
                        sprite = createSprite(renderer, 128, false, TextureFilteringMode.Linear);
                        sprite.Size = new Vector2(32);
                        Add(sprite);
                        break;

                    case ResamplingScenario.BufferedUpscale:
                        sprite = createSprite(renderer, 8, false, TextureFilteringMode.Linear);
                        Add(new BufferedContainer
                        {
                            RelativeSizeAxes = Axes.Both,
                            FrameBufferScale = new Vector2(0.5f),
                            Child = sprite,
                        });
                        break;

                    case ResamplingScenario.UpscaledVideo:
                        try
                        {
                            var store = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(OffscreenTextureResamplingGpuTest).Assembly), "Resources");
                            video = new Video(store.GetStream("Videos/h264.mp4") ?? throw new FileNotFoundException("Videos/h264.mp4"))
                            {
                                RelativeSizeAxes = Axes.Both,
                                FillMode = FillMode.Fill,
                                Loop = true,
                            };
                            Add(video);
                        }
                        catch (Exception exception)
                        {
                            IgnoreReason = $"Video decode is unavailable: {exception.Message}";
                        }

                        break;
                }
            }

            protected override void Update()
            {
                base.Update();

                if (IgnoreReason != null)
                {
                    Exit();
                    return;
                }

                if (Failure != null || capturing)
                    return;

                frames++;

                if (video != null && video.Sprite?.Texture?.Available != true)
                {
                    if (frames > 180)
                    {
                        IgnoreReason = "Video frame was not uploaded.";
                        Exit();
                    }

                    return;
                }

                if (frames < 8)
                    return;

                capturing = true;
                var host = (OffscreenGameHost)Host;

                host.CaptureAsync().ContinueWith(task => Schedule(() =>
                {
                    try
                    {
                        if (task.IsFaulted)
                        {
                            Failure = task.Exception?.GetBaseException().Message ?? "Capture failed.";
                            Exit();
                            return;
                        }

                        using var image = task.GetResultSafely();
                        var pixels = image.PixelSpan.ToArray();

                        switch (stage)
                        {
                            case 0:
                                Result.Linear = pixels;
                                setMode(TextureResamplingMode.Bicubic);
                                break;

                            case 1:
                                Result.Bicubic = pixels;
                                setMode(TextureResamplingMode.Lanczos2);
                                break;

                            default:
                                Result.Lanczos = pixels;
                                Completed = true;
                                Exit();
                                return;
                        }

                        stage++;
                        frames = 0;
                        capturing = false;
                    }
                    catch (Exception exception)
                    {
                        Failure = exception.Message;
                        Exit();
                    }
                }));
            }

            private void setMode(TextureResamplingMode mode)
                => config.SetValue(FrameworkSetting.TextureResampling, mode);

            private static Sprite createSprite(IRenderer renderer, int size, bool _, TextureFilteringMode filteringMode)
            {
                var texture = renderer.CreateTexture(size, size, true, filteringMode);
                texture.SetData(new TextureUpload(createPattern(size)));

                return new Sprite
                {
                    RelativeSizeAxes = Axes.Both,
                    Texture = texture,
                };
            }

            private Sprite createAtlasSprite(IRenderer renderer)
            {
                var atlas = new TextureAtlas(renderer, 64, 64, manualMipmaps: true);
                var texture = atlas.Add(8, 8) ?? throw new InvalidOperationException("Atlas allocation failed.");
                texture.SetData(new TextureUpload(createPattern(8)));

                return new Sprite
                {
                    RelativeSizeAxes = Axes.Both,
                    Texture = texture,
                };
            }

            private static RgbaImage createPattern(int size)
            {
                var image = new RgbaImage(size, size);

                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        bool stripe = ((x / 2) + (y / 2)) % 2 == 0;
                        image[x, y] = stripe ? new Rgba32(255, 32, 32, 255) : new Rgba32(32, 32, 255, 255);
                    }
                }

                return image;
            }
        }
    }
}
