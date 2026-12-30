// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Testing;
using osu.Framework.Testing.Drawables.Steps;
using osu.Framework.Tests.Visual.Ez;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Tests.Ez
{
    [TestFixture]
    [NonParallelizable]
    public partial class AtmosphereEffectRenderingTest
    {
        [Test]
        [Explicit("Requires a desktop GPU. Select this test explicitly; use OSU_GRAPHICS_RENDERER and OSU_GRAPHICS_SURFACE to select a backend.")]
        [Apartment(ApartmentState.STA)]
        [SuppressMessage("ReSharper", "AccessToDisposedClosure")]
        public void TestRenderAtmosphere()
        {
            string backend = $"{FrameworkEnvironment.PreferredGraphicsRenderer ?? "default"}-{FrameworkEnvironment.PreferredGraphicsSurface}";
            string output = Path.Combine(TestContext.CurrentContext.WorkDirectory, "atmosphere-screenshots", backend);
            Directory.CreateDirectory(output);
            using var host = Host.GetSuitableDesktopHost("atmosphere-rendering-tests", new HostOptions { FriendlyGameName = "Atmosphere rendering verification" });
            var game = new RenderingGame(output);
            host.ExceptionThrown += e =>
            {
                game.Failure = ExceptionDispatchInfo.Capture(e);
                host.Exit();
                return true;
            };
            host.Run(game);

            foreach (string screenshot in Directory.EnumerateFiles(output, "*.png"))
                TestContext.AddTestAttachment(screenshot);

            game.Failure?.Throw();
            Assert.That(game.Completed, Is.True, "Rendering verification did not complete.");
        }

        private partial class RenderingGame : TestGame
        {
            public ExceptionDispatchInfo? Failure;
            public bool Completed;
            private readonly string output;
            private AtmosphereEffectContainer atmosphere = null!;
            private Container clipped = null!;
            private FrameworkConfigManager configuration = null!;

            public RenderingGame(string output)
            {
                this.output = output;
            }

            [BackgroundDependencyLoader]
            private void load(FrameworkConfigManager config)
            {
                configuration = config;
                // The UI screenshot uses the repository's bitmap fixtures, independently of native outline font support.
                AddFont(Resources, "Fonts/Roboto/Roboto-Regular");
                AddFont(Resources, "Fonts/RobotoCondensed/RobotoCondensed-Regular");
                config.SetValue(FrameworkSetting.WindowMode, WindowMode.Windowed);
                config.SetValue(FrameworkSetting.WindowedSize, new System.Drawing.Size(900, 650));
                Add(new Box { RelativeSizeAxes = Axes.Both, Colour = new Color4(0.12f, 0.08f, 0.2f, 1) });
                Add(new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Size = new Vector2(0.45f, 0.8f),
                    RelativePositionAxes = Axes.Both,
                    Position = new Vector2(0.03f, 0.08f),
                    Masking = true,
                    CornerRadius = 36,
                    Child = new AtmosphereTestBackground { Animate = false },
                });
                Add(clipped = new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Size = new Vector2(0.45f, 0.8f),
                    RelativePositionAxes = Axes.Both,
                    Position = new Vector2(0.52f, 0.08f),
                    Masking = true,
                    CornerRadius = 36,
                    Child = atmosphere = new AtmosphereEffectContainer
                    {
                        RelativeSizeAxes = Axes.Both,
                        PreviewTime = 5,
                        Child = new AtmosphereTestBackground { Animate = false },
                    },
                });
                // A foreground marker must survive both active and bypass rendering paths.
                Add(new Box
                {
                    RelativePositionAxes = Axes.Both,
                    Position = new Vector2(0.7f, 0.45f),
                    Size = new Vector2(32),
                    Colour = Color4.Magenta,
                });
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await verify().ConfigureAwait(false);
                        Completed = true;
                    }
                    catch (Exception e)
                    {
                        Failure = ExceptionDispatchInfo.Capture(e);
                    }
                    finally
                    {
                        Host.Exit();
                    }
                });
            }

            private async Task verify()
            {
                // Warm the initial framebuffer/driver pipelines before taking the reference image.
                using var warmup = await capture("warmup", () => atmosphere.Effect = AtmosphereEffect.Underwater).ConfigureAwait(false);
                using var baseline = await capture("00-original", () => atmosphere.Effect = AtmosphereEffect.None).ConfigureAwait(false);

                foreach (var effect in new[]
                         {
                             AtmosphereEffect.DesertHeat, AtmosphereEffect.Underwater, AtmosphereEffect.OvercastRain, AtmosphereEffect.UnderwaterLightCurtain,
                             AtmosphereEffect.RisingParticles, AtmosphereEffect.Fireflies, AtmosphereEffect.RainOnWater, AtmosphereEffect.BlackHole,
                         })
                {
                    using var image = await capture(effect.ToString(), () =>
                    {
                        atmosphere.Effect = effect;

                        switch (effect)
                        {
                            case AtmosphereEffect.RisingParticles:
                                atmosphere.RisingParticles = RisingParticlesSettings.Default with { Density = 0.8f, MinSize = 3, MaxSize = 10 };
                                break;

                            case AtmosphereEffect.Fireflies:
                                atmosphere.Fireflies = FirefliesSettings.Default with { Density = 0.8f, MovementRadius = 30, MinSize = 3, MaxSize = 10 };
                                break;

                            case AtmosphereEffect.RainOnWater:
                                atmosphere.RainOnWater = new RainOnWaterSettings(Density: 0.8f, RippleSize: 80, RefractionStrength: 0.8f);
                                break;

                            case AtmosphereEffect.BlackHole:
                                atmosphere.BlackHole = new BlackHoleSettings(Radius: 120, DiskWidth: 32, DiskBrightness: 1.4f, LensingStrength: 0.6f);
                                break;
                        }
                    }).ConfigureAwait(false);
                    Assert.That(difference(baseline, image, 0.54f, 0.12f, 0.4f, 0.68f), Is.GreaterThan(0.2), $"{effect} did not change the scene.");
                    Assert.That(difference(baseline, image, 0.05f, 0.12f, 0.4f, 0.68f), Is.LessThan(0.05), "Atmosphere escaped its subtree.");
                    Assert.That(image[(int)(image.Width * 0.7f) + 10, (int)(image.Height * 0.45f) + 10], Is.EqualTo(baseline[(int)(image.Width * 0.7f) + 10, (int)(image.Height * 0.45f) + 10]),
                        "Atmosphere covered the foreground.");
                    Assert.That(image[(int)(image.Width * 0.52f) + 1, (int)(image.Height * 0.08f) + 1], Is.EqualTo(baseline[(int)(image.Width * 0.52f) + 1, (int)(image.Height * 0.08f) + 1]),
                        "Atmosphere escaped rounded clipping.");

                    using var changedTime = await capture($"{effect}-later", () => atmosphere.PreviewTime = 6).ConfigureAwait(false);
                    Assert.That(difference(image, changedTime, 0.54f, 0.12f, 0.4f, 0.68f), Is.GreaterThan(0.1), "Atmosphere did not animate.");
                    using var repeat = await capture($"{effect}-repeat", () => atmosphere.PreviewTime = 5).ConfigureAwait(false);
                    Assert.That(difference(image, repeat, 0.54f, 0.12f, 0.4f, 0.68f), Is.LessThan(0.05), "Fixed preview time was not deterministic.");
                    using var bypass = await capture($"{effect}-zero", () => atmosphere.Intensity = 0).ConfigureAwait(false);
                    Assert.That(difference(baseline, bypass, 0, 0, 1, 1), Is.LessThan(0.05), "Zero intensity did not restore the original.");
                    await onUpdate(() => atmosphere.Intensity = 1).ConfigureAwait(false);
                }

                using var outside = await capture("scope-inactive", () => atmosphere.Scope = AtmosphereEffectScope.Gameplay).ConfigureAwait(false);
                Assert.That(difference(baseline, outside, 0, 0, 1, 1), Is.LessThan(0.05));
                using var inside = await capture("scope-gameplay", () => atmosphere.IsGameplay = true).ConfigureAwait(false);
                Assert.That(difference(baseline, inside, 0.54f, 0.12f, 0.4f, 0.68f), Is.GreaterThan(0.2));

                await onUpdate(() =>
                {
                    atmosphere.Scope = AtmosphereEffectScope.Global;
                    atmosphere.Clear();
                    atmosphere.Add(new Box { RelativeSizeAxes = Axes.Both, Colour = new Color4(0.02f, 0.06f, 0.12f, 1) });
                }).ConfigureAwait(false);
                using var deepWater = await capture("curtain-dark-water", () => atmosphere.Effect = AtmosphereEffect.None).ConfigureAwait(false);
                using var curtain = await capture("curtain-front-view", () => atmosphere.Effect = AtmosphereEffect.UnderwaterLightCurtain).ConfigureAwait(false);
                double upperLight = difference(deepWater, curtain, 0.56f, 0.16f, 0.36f, 0.14f);
                double lowerLight = difference(deepWater, curtain, 0.56f, 0.64f, 0.36f, 0.14f);
                Assert.That(upperLight, Is.GreaterThan(0.5), "The curtain did not illuminate the upper water.");
                Assert.That(upperLight, Is.GreaterThan(lowerLight * 2), "The curtain did not fade downwards from the surface.");

                foreach (var (name, settings) in new[]
                         {
                             ("density", UnderwaterLightCurtainSettings.Default with { Scale = 2 }),
                             ("falloff", UnderwaterLightCurtainSettings.Default with { Falloff = 0.5f }),
                             ("sway", UnderwaterLightCurtainSettings.Default with { Sway = 0.9f }),
                         })
                {
                    using var tuned = await capture($"curtain-{name}", () => atmosphere.UnderwaterLightCurtain = settings).ConfigureAwait(false);
                    Assert.That(difference(curtain, tuned, 0.56f, 0.16f, 0.36f, 0.6f), Is.GreaterThan(0.1), $"Curtain {name} did not change the light.");
                }

                foreach (var (name, settings) in new[]
                         {
                             ("sway", RisingParticlesSettings.Default with { SwayAmplitude = 32 }),
                             ("size", RisingParticlesSettings.Default with { MinSize = 8, MaxSize = 16 }),
                             ("colour", RisingParticlesSettings.Default with { BaseColour = new Color4(1, 0.3f, 0.15f, 1) }),
                         })
                {
                    using var tuned = await capture($"rising-{name}", () =>
                    {
                        atmosphere.Effect = AtmosphereEffect.RisingParticles;
                        atmosphere.RisingParticles = RisingParticlesSettings.Default with { Density = 1 };
                    }).ConfigureAwait(false);
                    using var changed = await capture($"rising-{name}-changed", () => atmosphere.RisingParticles = settings with { Density = 1 }).ConfigureAwait(false);
                    Assert.That(difference(tuned, changed, 0.54f, 0.12f, 0.4f, 0.68f), Is.GreaterThan(0.1), $"Rising particle {name} did not change the scene.");
                }

                foreach (var (name, settings) in new[]
                         {
                             ("radius", FirefliesSettings.Default with { MovementRadius = 32 }),
                             ("size", FirefliesSettings.Default with { MinSize = 8, MaxSize = 16 }),
                             ("colour", FirefliesSettings.Default with { BaseColour = new Color4(0.25f, 0.45f, 1, 1) }),
                         })
                {
                    using var tuned = await capture($"fireflies-{name}", () =>
                    {
                        atmosphere.Effect = AtmosphereEffect.Fireflies;
                        atmosphere.Fireflies = FirefliesSettings.Default with { Density = 1 };
                    }).ConfigureAwait(false);
                    using var changed = await capture($"fireflies-{name}-changed", () => atmosphere.Fireflies = settings with { Density = 1 }).ConfigureAwait(false);
                    Assert.That(difference(tuned, changed, 0.54f, 0.12f, 0.4f, 0.68f), Is.GreaterThan(0.1), $"Firefly {name} did not change the scene.");
                }

                foreach (var (name, settings) in new[]
                         {
                             ("size", RainOnWaterSettings.Default with { RippleSize = 30 }),
                             ("refraction", RainOnWaterSettings.Default with { RefractionStrength = 1 }),
                         })
                {
                    using var tuned = await capture($"rain-on-water-{name}", () =>
                    {
                        atmosphere.Effect = AtmosphereEffect.RainOnWater;
                        atmosphere.RainOnWater = RainOnWaterSettings.Default with { Density = 0.8f };
                    }).ConfigureAwait(false);
                    using var changed = await capture($"rain-on-water-{name}-changed", () => atmosphere.RainOnWater = settings with { Density = 0.8f }).ConfigureAwait(false);
                    Assert.That(difference(tuned, changed, 0.54f, 0.12f, 0.4f, 0.68f), Is.GreaterThan(0.1), $"Rain-on-water {name} did not change the scene.");
                }

                var blackHoleBaseline = BlackHoleSettings.Default with { LensingStrength = 0 };

                foreach (var (name, settings) in new[]
                         {
                             ("radius", blackHoleBaseline with { Radius = 160 }),
                             ("disk", blackHoleBaseline with { DiskWidth = 48 }),
                             ("lensing", blackHoleBaseline with { LensingStrength = 1.5f }),
                             ("centre", blackHoleBaseline with { CentreX = 0.65f, CentreY = 0.35f }),
                             ("disc", blackHoleBaseline with { AccretionDiskEnabled = false }),
                         })
                {
                    using var tuned = await capture($"black-hole-{name}", () =>
                    {
                        atmosphere.Effect = AtmosphereEffect.BlackHole;
                        atmosphere.BlackHole = blackHoleBaseline;
                    }).ConfigureAwait(false);
                    using var changed = await capture($"black-hole-{name}-changed", () => atmosphere.BlackHole = settings).ConfigureAwait(false);
                    Assert.That(difference(tuned, changed, 0.54f, 0.12f, 0.4f, 0.68f), Is.GreaterThan(0.1), $"Black hole {name} did not change the scene.");
                }

                using var wideCurtain = await capture("curtain-wide-front-view", () =>
                {
                    atmosphere.UnderwaterLightCurtain = UnderwaterLightCurtainSettings.Default;
                    clipped.Size = new Vector2(0.94f, 0.8f);
                    clipped.X = 0.03f;
                }).ConfigureAwait(false);

                foreach (double time in new[] { 9.0, 17.0 })
                {
                    using var movingVeil = await capture($"curtain-wide-time-{time:0}", () => atmosphere.PreviewTime = time).ConfigureAwait(false);
                    Assert.That(difference(wideCurtain, movingVeil, 0.06f, 0.16f, 0.86f, 0.4f), Is.GreaterThan(0.5), "The layered veils did not move across the wide scene.");
                }

                // Neutral shader parameters must preserve geometry and colour, including the container's own tint and alpha.
                await onUpdate(() =>
                {
                    clipped.Size = new Vector2(0.45f, 0.8f);
                    clipped.X = 0.52f;
                    atmosphere.PreviewTime = 5;
                    atmosphere.Clear();
                    atmosphere.Add(new Box { RelativeSizeAxes = Axes.Both, Colour = new Color4(0.4f, 0.6f, 0.8f, 1) });
                    atmosphere.Scope = AtmosphereEffectScope.Global;
                    atmosphere.Colour = new Color4(0.7f, 0.85f, 0.9f, 1);
                    atmosphere.Alpha = 0.6f;
                }).ConfigureAwait(false);
                using var tinted = await capture("tinted-direct", () => atmosphere.Effect = AtmosphereEffect.None).ConfigureAwait(false);

                foreach (var effect in new[]
                         {
                             AtmosphereEffect.DesertHeat, AtmosphereEffect.Underwater, AtmosphereEffect.OvercastRain, AtmosphereEffect.UnderwaterLightCurtain,
                             AtmosphereEffect.RisingParticles, AtmosphereEffect.Fireflies, AtmosphereEffect.RainOnWater, AtmosphereEffect.BlackHole,
                         })
                {
                    using var neutral = await capture($"{effect}-neutral-tinted", () =>
                    {
                        atmosphere.Effect = effect;
                        atmosphere.DesertHeat = atmosphere.DesertHeat with { Amplitude = 0, Tint = 0 };
                        atmosphere.Underwater = atmosphere.Underwater with { Brightness = 0, Tint = 0 };
                        atmosphere.OvercastRain = atmosphere.OvercastRain with { Density = 0, Cloudiness = 0 };
                        atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Brightness = 0 };
                        atmosphere.RisingParticles = atmosphere.RisingParticles with { Density = 0 };
                        atmosphere.Fireflies = atmosphere.Fireflies with { Density = 0 };
                        atmosphere.RainOnWater = atmosphere.RainOnWater with { Density = 0, RefractionStrength = 0 };
                        atmosphere.BlackHole = BlackHoleSettings.Default with { Radius = 0 };
                    }).ConfigureAwait(false);
                    // Compare a single opaque child; grouping overlapping translucent children has different semantics.
                    Assert.That(difference(tinted, neutral, 0.83f, 0.68f, 0.08f, 0.08f), Is.LessThan(1), "Container colour/alpha was applied twice or neutral atmosphere changed the scene.");
                }

                await onUpdate(() =>
                {
                    atmosphere.Colour = Color4.White;
                    atmosphere.Alpha = 1;
                    atmosphere.Underwater = UnderwaterSettings.Default;
                    atmosphere.UnderwaterLightCurtain = UnderwaterLightCurtainSettings.Default;
                }).ConfigureAwait(false);

                // Both water effects must preserve empty pixels over a transparent child subtree.
                foreach (var effect in new[]
                         {
                             AtmosphereEffect.Underwater, AtmosphereEffect.UnderwaterLightCurtain,
                             AtmosphereEffect.RisingParticles, AtmosphereEffect.Fireflies, AtmosphereEffect.RainOnWater, AtmosphereEffect.BlackHole,
                         })
                {
                    using var transparent = await capture($"{effect}-transparent", () =>
                    {
                        atmosphere.Clear();
                        atmosphere.Effect = effect;
                        atmosphere.RisingParticles = atmosphere.RisingParticles with { Density = 1 };
                        atmosphere.Fireflies = atmosphere.Fireflies with { Density = 1 };
                        atmosphere.RainOnWater = atmosphere.RainOnWater with { Density = 1 };
                        atmosphere.BlackHole = BlackHoleSettings.Default;
                        atmosphere.Add(new Box { Size = new Vector2(40), Position = new Vector2(80), Colour = Color4.White });
                    }).ConfigureAwait(false);
                    Assert.That(transparent[(int)(transparent.Width * 0.9f), (int)(transparent.Height * 0.75f)], Is.EqualTo(baseline[1, 1]), "Atmosphere filled transparent pixels.");

                    if (effect == AtmosphereEffect.BlackHole)
                    {
                        int diskX = (int)(transparent.Width * (0.52f + 0.45f * 0.85f));
                        int diskY = (int)(transparent.Height * (0.08f + 0.8f * 0.5f));
                        Assert.That(transparent[diskX, diskY], Is.EqualTo(baseline[1, 1]), "The black hole accretion disc filled transparent pixels.");
                    }
                }

                using var resized = await capture("resized", () =>
                {
                    atmosphere.Clear();
                    atmosphere.Add(new AtmosphereTestBackground { Animate = false });
                    clipped.Size = new Vector2(0.35f, 0.6f);
                    clipped.Rotation = 5;
                }).ConfigureAwait(false);
                Assert.That(resized.Width, Is.GreaterThan(0));

                using var nested = await capture("nested-buffer", () =>
                {
                    clipped.Remove(atmosphere, false);
                    clipped.Add(new BufferedContainer { RelativeSizeAxes = Axes.Both, Child = atmosphere });
                }).ConfigureAwait(false);
                Assert.That(difference(resized, nested, 0, 0, 1, 1), Is.LessThan(1), "Nesting inside a buffered container changed the atmosphere.");

                using var windowResize = await capture("window-resized", () => configuration.SetValue(FrameworkSetting.WindowedSize, new System.Drawing.Size(1000, 720))).ConfigureAwait(false);
                Assert.That(windowResize.Width, Is.Not.EqualTo(resized.Width), "The window was not resized.");
                Assert.That(windowResize.Height, Is.Not.EqualTo(resized.Height));

                var sceneLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                TestSceneAtmosphereEffects laboratory = null!;
                await onUpdate(() =>
                {
                    Clear();
                    var browser = new TestBrowser();
                    browser.TestTypes.Clear();
                    browser.TestTypes.Add(typeof(TestSceneAtmosphereEffects));
                    browser.OnLoadComplete += _ => browser.CurrentTest.OnLoadComplete += loaded =>
                    {
                        laboratory = (TestSceneAtmosphereEffects)loaded;
                        sceneLoaded.SetResult();
                    };
                    Add(browser);
                }).ConfigureAwait(false);
                await sceneLoaded.Task.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                using var controls = await capture("debug-controls", () => { }).ConfigureAwait(false);
                int textPixels = 0;

                for (int y = 75; y < controls.Height; y++)
                {
                    for (int x = 210; x < 370; x++)
                    {
                        Rgba32 pixel = controls[x, y];
                        if (pixel.R > 220 && pixel.G > 220 && pixel.B > 220)
                            textPixels++;
                    }
                }

                Assert.That(textPixels, Is.GreaterThan(50), "Debug parameter labels were not rendered.");
                using var preview = await capture("debug-light-curtain", () =>
                {
                    laboratory.ShowLightCurtainPreview();
                    laboratory.Children.OfType<AtmosphereEffectContainer>().Single().PreviewTime = 5;
                    // Common, heat and caustic controls occupy the first nine sliders.
                    var firstCurtainSlider = laboratory.StepsContainer.OfType<StepSlider<float>>().ElementAt(9);
                    var scroll = firstCurtainSlider.FindClosestParent<ScrollContainer<Drawable>>();
                    Assert.That(scroll, Is.Not.Null, "The curtain parameter panel must be scrollable.");
                    scroll!.ScrollTo(firstCurtainSlider, animated: false);
                }).ConfigureAwait(false);
                Assert.That(preview.Width, Is.EqualTo(controls.Width));
                await onUpdate(() =>
                {
                    // The comparison capture left the time fixed. Check that the wide preview plays even after a pause.
                    var speedSlider = laboratory.StepsContainer.OfType<StepSlider<float>>().ElementAt(1);
                    speedSlider.Current.Value = 0;
                }).ConfigureAwait(false);
                using var livePreview = await capture("debug-light-curtain-wide", laboratory.ShowWideLightCurtainPreview).ConfigureAwait(false);
                await Task.Delay(1100).ConfigureAwait(false);
                using var livePreviewLater = await capture("debug-light-curtain-wide-later", () => { }).ConfigureAwait(false);
                Assert.That(difference(livePreview, livePreviewLater, 0.4f, 0.18f, 0.58f, 0.43f), Is.GreaterThan(0.5),
                    "The live preview did not animate its light sheets after a pause.");
            }

            private Task onUpdate(Action action)
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Schedule(() =>
                {
                    try
                    {
                        action();
                        // Allow several update/draw cycles before requesting a readback.
                        Scheduler.AddDelayed(completion.SetResult, 120);
                    }
                    catch (Exception e)
                    {
                        completion.SetException(e);
                    }
                });
                return completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }

            private async Task<RgbaImage> capture(string name, Action change)
            {
                await onUpdate(change).ConfigureAwait(false);
                if (name == "debug-controls")
                    await Task.Delay(1000).ConfigureAwait(false);
                using var previous = await Host.TakeScreenshotAsync().WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                var image = await Host.TakeScreenshotAsync().WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                using (var destination = File.Create(Path.Combine(output, $"{name}.png")))
                    image.SaveAsPng(destination);
                return image;
            }

            private static double difference(RgbaImage a, RgbaImage b, float left, float top, float width, float height)
            {
                long sum = 0;
                int count = 0;

                for (int y = (int)(a.Height * top); y < (int)(a.Height * (top + height)); y++)
                {
                    for (int x = (int)(a.Width * left); x < (int)(a.Width * (left + width)); x++)
                    {
                        Rgba32 p = a[x, y];
                        Rgba32 q = b[x, y];
                        sum += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B);
                        count += 3;
                    }
                }

                return sum / (double)count;
            }
        }
    }
}
