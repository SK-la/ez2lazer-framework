// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Testing;
using osu.Framework.Testing.Drawables.Steps;
using osu.Framework.Timing;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace osu.Framework.Tests.Visual.Ez
{
    [System.ComponentModel.Description("Atmosphere effects: heat haze, underwater caustics, light curtains, rain, particles, fireflies, black holes, and live tuning")]
    public partial class TestSceneAtmosphereEffects : ManualInputManagerTestScene
    {
        public override bool AutomaticallyRunFirstStep => false;

        private AtmosphereEffectContainer atmosphere = null!;
        private Container originalPanel = null!;
        private AtmosphereTestBackground originalBackground = null!;
        private AtmosphereTestBackground effectBackground = null!;
        private BasicButton childButton = null!;
        private BasicButton foregroundButton = null!;
        private SpriteText? status;
        private StepSlider<float>? animationSpeedSlider;
        private StepSlider<float>? risingParticleMinSizeSlider;
        private StepSlider<float>? risingParticleMaxSizeSlider;
        private StepSlider<float>? fireflyMinSizeSlider;
        private StepSlider<float>? fireflyMaxSizeSlider;
        private int childClicks;
        private int foregroundClicks;

        // Slider initialisation invokes callbacks before the browser executes its queued [SetUp] steps.
        [BackgroundDependencyLoader]
        private void load() => createAtmosphere();

        [SetUp]
        public void SetUpAtmosphere() => Schedule(createAtmosphere);

        private void createAtmosphere()
        {
            Clear();
            childClicks = foregroundClicks = 0;
            Add(status = new SpriteText { Font = FrameworkFont.Regular.With(size: 15) });
            Add(originalPanel = new Container
            {
                RelativeSizeAxes = Axes.Both,
                Size = new Vector2(0.48f, 0.9f),
                Y = 25,
                Masking = true,
                CornerRadius = 24,
                Children = new Drawable[]
                {
                    originalBackground = new AtmosphereTestBackground(),
                    label("ORIGINAL"),
                },
            });
            Add(atmosphere = new AtmosphereEffectContainer
            {
                RelativeSizeAxes = Axes.Both,
                Size = new Vector2(0.48f, 0.9f),
                RelativePositionAxes = Axes.X,
                X = 0.52f,
                Y = 25,
                Masking = true,
                CornerRadius = 24,
                Effect = AtmosphereEffect.DesertHeat,
                Children = new Drawable[]
                {
                    effectBackground = new AtmosphereTestBackground(),
                    label("ATMOSPHERE"),
                    childButton = new BasicButton
                    {
                        Anchor = Anchor.BottomCentre,
                        Origin = Anchor.BottomCentre,
                        Size = new Vector2(200, 36),
                        Y = -70,
                        Text = "Inside atmosphere: click me",
                        Action = () => childClicks++,
                    },
                },
            });
            Add(foregroundButton = new BasicButton
            {
                Anchor = Anchor.BottomCentre,
                Origin = Anchor.BottomCentre,
                Y = -12,
                Size = new Vector2(280, 36),
                Text = "Independent foreground / HUD",
                Action = () => foregroundClicks++,
            });
        }

        private static SpriteText label(string text) => new SpriteText
        {
            Text = text,
            Position = new Vector2(18, 16),
            Font = FrameworkFont.Regular.With(size: 24),
        };

        protected override void Update()
        {
            base.Update();

            if (status != null)
            {
                string playback = atmosphere.PreviewTime.HasValue ? "Fixed" : atmosphere.AnimationSpeed == 0 ? "Paused" : "Live";
                status.Text = $"{atmosphere.Effect} | {atmosphere.Scope} | gameplay: {atmosphere.IsGameplay} | active: {atmosphere.IsEffectActive} | {playback}: {atmosphere.AnimationTime:F2}s";
            }
        }

        [Test]
        public void TestTune()
        {
            double previewSeconds = 5;
            foreach (var effect in Enum.GetValues<AtmosphereEffect>())
                AddStep($"atmosphere: {effect}", () => atmosphere.Effect = effect);
            AddStep("preview heat", () => atmosphere.Effect = AtmosphereEffect.DesertHeat);
            AddStep("preview underwater light curtain", ShowLightCurtainPreview);
            AddStep("preview fireflies", ShowFirefliesPreview);
            AddStep("preview rain on water", ShowRainOnWaterPreview);
            AddStep("wide light curtain preview", ShowWideLightCurtainPreview);
            AddStep("use comparison grid", () =>
            {
                restoreComparison();
                originalBackground.SetDeepWater(false);
                effectBackground.SetDeepWater(false);
            });
            foreach (var scope in Enum.GetValues<AtmosphereEffectScope>())
                AddStep($"scope: {scope}", () => atmosphere.Scope = scope);
            AddStep("scope: global", () => atmosphere.Scope = AtmosphereEffectScope.Global);
            AddToggleStep("simulate gameplay", value => atmosphere.IsGameplay = value);
            AddSliderStep("intensity", 0f, 1f, 1f, value => atmosphere.Intensity = value);
            Scheduler.Add(() =>
            {
                StepsContainer.Add(animationSpeedSlider = new StepSlider<float>("animation speed / 0 pauses", 0, 4, 1)
                {
                    ValueChanged = value => atmosphere.AnimationSpeed = value,
                });
            }, false);
            AddStep("freeze at preview time", () => atmosphere.PreviewTime = previewSeconds);
            AddSliderStep("preview time (seconds)", 0f, 60f, 5f, value =>
            {
                previewSeconds = value;
                if (atmosphere.PreviewTime.HasValue)
                    atmosphere.PreviewTime = value;
            });
            AddStep("resume live animation", resumeLiveAnimation);
            AddSliderStep("heat: distortion (px)", 0f, 32f, 4f, value => atmosphere.DesertHeat = atmosphere.DesertHeat with { Amplitude = value });
            AddSliderStep("heat: wave scale", 0.1f, 8f, 1f, value => atmosphere.DesertHeat = atmosphere.DesertHeat with { Scale = value });
            AddSliderStep("heat: warm tint", 0f, 1f, 0.15f, value => atmosphere.DesertHeat = atmosphere.DesertHeat with { Tint = value });
            AddSliderStep("water: caustic scale", 0.1f, 8f, 1f, value => atmosphere.Underwater = atmosphere.Underwater with { Scale = value });
            AddSliderStep("water: brightness", 0f, 2f, 0.65f, value => atmosphere.Underwater = atmosphere.Underwater with { Brightness = value });
            AddSliderStep("water: blue-green tint", 0f, 1f, 0.3f, value => atmosphere.Underwater = atmosphere.Underwater with { Tint = value });
            AddSliderStep("curtain: fold scale", 0.1f, 8f, 1f, value => atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Scale = value });
            AddSliderStep("curtain: brightness", 0f, 2f, 0.5f, value => atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Brightness = value });
            AddSliderStep("curtain: downward falloff", 0.1f, 8f, 2f, value => atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Falloff = value });
            AddSliderStep("curtain: sway", 0f, 1f, 0.35f, value => atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Sway = value });
            AddSliderStep("rain: density", 0f, 1f, 0.45f, value => atmosphere.OvercastRain = atmosphere.OvercastRain with { Density = value });
            AddSliderStep("rain: wind", -2f, 2f, 0.2f, value => atmosphere.OvercastRain = atmosphere.OvercastRain with { Wind = value });
            AddSliderStep("rain: overcast", 0f, 1f, 0.4f, value => atmosphere.OvercastRain = atmosphere.OvercastRain with { Cloudiness = value });
            AddSliderStep("particles: density", 0f, 1f, 0.35f, value => atmosphere.RisingParticles = atmosphere.RisingParticles with { Density = value });
            AddSliderStep("particles: sway amplitude (px)", 0f, 32f, 16f, value => atmosphere.RisingParticles = atmosphere.RisingParticles with { SwayAmplitude = value });
            AddSliderStep("particles: breathing", 0f, 1f, 0.3f, value => atmosphere.RisingParticles = atmosphere.RisingParticles with { BreathingAmplitude = value });
            AddSliderStep("particles: extinguish randomness", 0f, 1f, 1f, value => atmosphere.RisingParticles = atmosphere.RisingParticles with { ExtinguishRandomness = value });
            AddSliderStep("particles: base red", 0f, 1f, 0.65f, value => setRisingParticleColour(c => new Color4(value, c.G, c.B, c.A)));
            AddSliderStep("particles: base green", 0f, 1f, 0.9f, value => setRisingParticleColour(c => new Color4(c.R, value, c.B, c.A)));
            AddSliderStep("particles: base blue", 0f, 1f, 0.72f, value => setRisingParticleColour(c => new Color4(c.R, c.G, value, c.A)));
            AddSliderStep("particles: base alpha", 0f, 1f, 0.8f, value => setRisingParticleColour(c => new Color4(c.R, c.G, c.B, value)));
            AddSliderStep("particles: colour variation", 0f, 1f, 0.15f, value => atmosphere.RisingParticles = atmosphere.RisingParticles with { ColourVariation = value });
            addParticleSizeSliders();
            AddSliderStep("fireflies: density", 0f, 1f, 0.15f, value => atmosphere.Fireflies = atmosphere.Fireflies with { Density = value });
            AddSliderStep("fireflies: movement radius (px)", 0f, 32f, 24f, value => atmosphere.Fireflies = atmosphere.Fireflies with { MovementRadius = value });
            AddSliderStep("fireflies: breathing", 0f, 1f, 0.7f, value => atmosphere.Fireflies = atmosphere.Fireflies with { BreathingAmplitude = value });
            AddSliderStep("fireflies: base red", 0f, 1f, 0.95f, value => setFireflyColour(c => new Color4(value, c.G, c.B, c.A)));
            AddSliderStep("fireflies: base green", 0f, 1f, 1f, value => setFireflyColour(c => new Color4(c.R, value, c.B, c.A)));
            AddSliderStep("fireflies: base blue", 0f, 1f, 0.45f, value => setFireflyColour(c => new Color4(c.R, c.G, value, c.A)));
            AddSliderStep("fireflies: base alpha", 0f, 1f, 1f, value => setFireflyColour(c => new Color4(c.R, c.G, c.B, value)));
            AddSliderStep("fireflies: colour variation", 0f, 1f, 0.2f, value => atmosphere.Fireflies = atmosphere.Fireflies with { ColourVariation = value });
            addFireflySizeSliders();
            AddSliderStep("water rain: density", 0f, 1f, 0.35f, value => atmosphere.RainOnWater = atmosphere.RainOnWater with { Density = value });
            AddSliderStep("water rain: ripple size (px)", 1f, 80f, 60f, value => atmosphere.RainOnWater = atmosphere.RainOnWater with { RippleSize = value });
            AddSliderStep("water rain: refraction", 0f, 1f, 0.35f, value => atmosphere.RainOnWater = atmosphere.RainOnWater with { RefractionStrength = value });
            AddSliderStep("black hole: radius (px)", 0f, 300f, 120f, value => atmosphere.BlackHole = atmosphere.BlackHole with { Radius = value });
            AddSliderStep("black hole: disc width (px)", 0f, 100f, 24f, value => atmosphere.BlackHole = atmosphere.BlackHole with { DiskWidth = value });
            AddSliderStep("black hole: disc brightness", 0f, 3f, 1.4f, value => atmosphere.BlackHole = atmosphere.BlackHole with { DiskBrightness = value });
            AddSliderStep("black hole: background lensing", 0f, 2f, 0.6f, value => atmosphere.BlackHole = atmosphere.BlackHole with { LensingStrength = value });
            AddSliderStep("black hole: centre x (relative)", 0f, 1f, 0.5f, value => atmosphere.BlackHole = atmosphere.BlackHole with { CentreX = value });
            AddSliderStep("black hole: centre y (relative)", 0f, 1f, 0.5f, value => atmosphere.BlackHole = atmosphere.BlackHole with { CentreY = value });
            AddSliderStep("black hole: render scale", 0.5f, 1f, 0.75f, value => atmosphere.BlackHole = atmosphere.BlackHole with { ResolutionScale = value });
            AddToggleStep("black hole: show accretion disc", value => atmosphere.BlackHole = atmosphere.BlackHole with { AccretionDiskEnabled = value });
            AddToggleStep("rounded clipping", value => atmosphere.CornerRadius = value ? 70 : 0);
            AddSliderStep("panel opacity", 0.1f, 1f, 1f, value => atmosphere.Alpha = value);
            AddStep("reset all atmosphere parameters", () =>
            {
                restoreComparison();
                atmosphere.Effect = AtmosphereEffect.DesertHeat;
                atmosphere.Scope = AtmosphereEffectScope.Global;
                atmosphere.IsGameplay = false;
                atmosphere.Intensity = atmosphere.AnimationSpeed = atmosphere.Alpha = 1;
                animationSpeedSlider?.Current.SetDefault();
                resumeLiveAnimation();
                atmosphere.DesertHeat = DesertHeatSettings.Default;
                atmosphere.Underwater = UnderwaterSettings.Default;
                atmosphere.UnderwaterLightCurtain = UnderwaterLightCurtainSettings.Default;
                atmosphere.OvercastRain = OvercastRainSettings.Default;
                atmosphere.RisingParticles = RisingParticlesSettings.Default;
                atmosphere.Fireflies = FirefliesSettings.Default;
                atmosphere.RainOnWater = RainOnWaterSettings.Default;
                atmosphere.BlackHole = BlackHoleSettings.Default;
                atmosphere.CornerRadius = 24;
                originalBackground.SetDeepWater(false);
                effectBackground.SetDeepWater(false);
            });
        }

        private void addParticleSizeSliders()
        {
            Scheduler.Add(() =>
            {
                StepsContainer.Add(risingParticleMinSizeSlider = new StepSlider<float>("particles: minimum size (px)", 0.5f, 32f, 1f)
                {
                    ValueChanged = _ => updateRisingParticleSizes(),
                });
                StepsContainer.Add(risingParticleMaxSizeSlider = new StepSlider<float>("particles: maximum size (px)", 0.5f, 32f, 3.5f)
                {
                    ValueChanged = _ => updateRisingParticleSizes(),
                });
            }, false);
        }

        private void addFireflySizeSliders()
        {
            Scheduler.Add(() =>
            {
                StepsContainer.Add(fireflyMinSizeSlider = new StepSlider<float>("fireflies: minimum size (px)", 0.5f, 32f, 1f)
                {
                    ValueChanged = _ => updateFireflySizes(),
                });
                StepsContainer.Add(fireflyMaxSizeSlider = new StepSlider<float>("fireflies: maximum size (px)", 0.5f, 32f, 3.5f)
                {
                    ValueChanged = _ => updateFireflySizes(),
                });
            }, false);
        }

        private void updateRisingParticleSizes()
        {
            if (risingParticleMinSizeSlider == null || risingParticleMaxSizeSlider == null)
                return;

            var settings = atmosphere.RisingParticles;
            float minSize = risingParticleMinSizeSlider.Current.Value;
            float maxSize = risingParticleMaxSizeSlider.Current.Value;

            if (minSize > maxSize)
            {
                maxSize = minSize;
                setSliderValue(risingParticleMaxSizeSlider, maxSize);
            }

            atmosphere.RisingParticles = settings with { MinSize = minSize, MaxSize = maxSize };
        }

        private void updateFireflySizes()
        {
            if (fireflyMinSizeSlider == null || fireflyMaxSizeSlider == null)
                return;

            var settings = atmosphere.Fireflies;
            float minSize = fireflyMinSizeSlider.Current.Value;
            float maxSize = fireflyMaxSizeSlider.Current.Value;

            if (minSize > maxSize)
            {
                maxSize = minSize;
                setSliderValue(fireflyMaxSizeSlider, maxSize);
            }

            atmosphere.Fireflies = settings with { MinSize = minSize, MaxSize = maxSize };
        }

        private void setSliderValue(StepSlider<float>? slider, float value)
        {
            if (slider != null && slider.Current.Value != value)
                slider.Current.Value = value;
        }

        private void setRisingParticleColour(Func<Color4, Color4> update)
        {
            var settings = atmosphere.RisingParticles;
            atmosphere.RisingParticles = settings with { BaseColour = update(settings.BaseColour) };
        }

        private void setFireflyColour(Func<Color4, Color4> update)
        {
            var settings = atmosphere.Fireflies;
            atmosphere.Fireflies = settings with { BaseColour = update(settings.BaseColour) };
        }

        public void ShowLightCurtainPreview()
        {
            restoreComparison();
            atmosphere.Effect = AtmosphereEffect.UnderwaterLightCurtain;
            resumeLiveAnimation();
            originalBackground.SetDeepWater(true);
            effectBackground.SetDeepWater(true);
        }

        public void ShowFirefliesPreview() => showWaterPreview(AtmosphereEffect.Fireflies);

        public void ShowRainOnWaterPreview() => showWaterPreview(AtmosphereEffect.RainOnWater);

        private void showWaterPreview(AtmosphereEffect effect)
        {
            restoreComparison();
            atmosphere.Effect = effect;
            resumeLiveAnimation();
            originalBackground.SetDeepWater(true);
            effectBackground.SetDeepWater(true);
        }

        private void resumeLiveAnimation()
        {
            atmosphere.PreviewTime = null;
            if (atmosphere.AnimationSpeed > 0)
                return;

            atmosphere.AnimationSpeed = 1;
            animationSpeedSlider?.Current.SetDefault();
        }

        public void ShowWideLightCurtainPreview()
        {
            ShowLightCurtainPreview();
            originalPanel.Hide();
            atmosphere.Width = 1;
            atmosphere.X = 0;
        }

        private void restoreComparison()
        {
            originalPanel.Show();
            atmosphere.Width = 0.48f;
            atmosphere.X = 0.52f;
        }

        [Test]
        public void TestUnderwaterLightCurtainPreview()
        {
            AddStep("show deep-water light curtain", ShowLightCurtainPreview);
            AddAssert("light curtain is active", () => atmosphere.Effect == AtmosphereEffect.UnderwaterLightCurtain && atmosphere.IsEffectActive);
            AddStep("freeze the last preview and set animation speed to zero", () =>
            {
                atmosphere.PreviewTime = 5;
                atmosphere.AnimationSpeed = 0;
            });
            AddStep("show wide light curtain", ShowWideLightCurtainPreview);
            AddAssert("wide preview fills the scene", () => atmosphere.Width == 1 && atmosphere.X == 0 && originalPanel.Alpha == 0);
            AddAssert("wide preview resumes live animation", () => atmosphere.PreviewTime == null && atmosphere.AnimationSpeed > 0);
            AddStep("restore comparison preview", ShowLightCurtainPreview);
            AddAssert("comparison layout is restored", () => atmosphere.Width == 0.48f && atmosphere.X == 0.52f && originalPanel.Alpha == 1);
        }

        [TestCase(AtmosphereEffect.DesertHeat)]
        [TestCase(AtmosphereEffect.Underwater)]
        [TestCase(AtmosphereEffect.OvercastRain)]
        [TestCase(AtmosphereEffect.UnderwaterLightCurtain)]
        [TestCase(AtmosphereEffect.RisingParticles)]
        [TestCase(AtmosphereEffect.Fireflies)]
        [TestCase(AtmosphereEffect.RainOnWater)]
        [TestCase(AtmosphereEffect.BlackHole)]
        public void TestSwitchingPreservesChildrenAndInput(AtmosphereEffect effect)
        {
            Drawable[]? originalChildren = null;
            AddStep("set atmosphere", () =>
            {
                atmosphere.Effect = effect;
                originalChildren = atmosphere.Children.ToArray();
            });
            clickChildAndAssert(1);
            AddStep("zero intensity bypass", () => atmosphere.Intensity = 0);
            AddAssert("inactive", () => !atmosphere.IsEffectActive);
            clickChildAndAssert(2);
            AddStep("gameplay scope outside gameplay", () =>
            {
                atmosphere.Intensity = 1;
                atmosphere.Scope = AtmosphereEffectScope.Gameplay;
            });
            AddAssert("outside scope", () => !atmosphere.IsEffectActive);
            clickChildAndAssert(3);
            AddStep("enter gameplay", () => atmosphere.IsGameplay = true);
            AddAssert("active in gameplay", () => atmosphere.IsEffectActive);
            clickChildAndAssert(4);
            AddStep("disable effect", () => atmosphere.Effect = AtmosphereEffect.None);
            clickChildAndAssert(5);
            AddAssert("same child instances and lifetime", () => atmosphere.Children.SequenceEqual(originalChildren!) && childButton.IsAlive && !childButton.IsDisposed);
            AddStep("click independent foreground", () =>
            {
                InputManager.MoveMouseTo(foregroundButton);
                InputManager.Click(MouseButton.Left);
            });
            AddAssert("foreground receives input", () => foregroundClicks == 1);
        }

        private void clickChildAndAssert(int count)
        {
            AddStep("click inside atmosphere", () =>
            {
                InputManager.MoveMouseTo(childButton);
                InputManager.Click(MouseButton.Left);
            });
            AddAssert($"child click count = {count}", () => childClicks == count);
        }

        [Test]
        public void TestAnimationClock()
        {
            var manual = new ManualClock();
            double frozen = 0;
            AddStep("use manual clock", () => atmosphere.Clock = new FramedClock(manual));
            AddStep("advance one second", () => manual.CurrentTime = 1000);
            AddStep("remember time and pause", () =>
            {
                frozen = atmosphere.AnimationTime;
                atmosphere.AnimationSpeed = 0;
            });
            AddStep("advance while paused", () => manual.CurrentTime = 2000);
            AddAssert("time remains frozen", () => atmosphere.AnimationTime == frozen);
            AddStep("set deterministic preview", () => atmosphere.PreviewTime = 12.5);
            AddStep("advance while previewing", () => manual.CurrentTime = 3000);
            AddAssert("fixed time is exact", () => atmosphere.AnimationTime == 12.5);
            AddStep("resume at twice speed", () =>
            {
                atmosphere.PreviewTime = null;
                atmosphere.AnimationSpeed = 2;
            });
            AddStep("advance another second", () => manual.CurrentTime = 4000);
            AddAssert("speed applies to elapsed time", () => Math.Abs(atmosphere.AnimationTime - frozen - 2) < 0.001);
        }

        [Test]
        public void TestAtmosphereDoesNotPauseChildren()
        {
            UpdatingBox counter = null!;
            int previous = 0;
            AddStep("add animated child and freeze atmosphere", () =>
            {
                atmosphere.Add(counter = new UpdatingBox { Size = new Vector2(20) });
                atmosphere.PreviewTime = 5;
                atmosphere.AnimationSpeed = 0;
            });
            AddStep("remember child update count", () => previous = counter.Updates);
            AddAssert("child updates during fixed preview", () => counter.Updates > previous);
            AddStep("disable atmosphere", () =>
            {
                atmosphere.Effect = AtmosphereEffect.None;
                previous = counter.Updates;
            });
            AddAssert("child updates in bypass", () => counter.Updates > previous);
            AddStep("reactivate atmosphere", () =>
            {
                atmosphere.Effect = AtmosphereEffect.Underwater;
                previous = counter.Updates;
            });
            AddAssert("child continues after reactivation", () => counter.Updates > previous);
        }

        private partial class UpdatingBox : Box
        {
            public int Updates { get; private set; }

            protected override void Update()
            {
                base.Update();
                Updates++;
            }
        }
    }

    /// <summary>
    /// A generated test image: no external assets, with sharp lines to reveal heat refraction.
    /// </summary>
    internal partial class AtmosphereTestBackground : Container
    {
        public bool Animate { get; set; } = true;
        private readonly Box background;
        private readonly Box moving;

        public AtmosphereTestBackground()
        {
            RelativeSizeAxes = Axes.Both;
            Add(background = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = ColourInfo.GradientVertical(new Color4(0.08f, 0.19f, 0.3f, 1), new Color4(0.55f, 0.4f, 0.22f, 1)),
            });

            for (int i = 1; i < 12; i++)
            {
                Add(new Box { RelativeSizeAxes = Axes.Y, RelativePositionAxes = Axes.X, X = i / 12f, Width = 2, Colour = new Color4(1, 1, 1, 0.3f) });
                Add(new Box { RelativeSizeAxes = Axes.X, RelativePositionAxes = Axes.Y, Y = i / 12f, Height = 2, Colour = new Color4(1, 1, 1, 0.3f) });
            }

            Add(new Circle
            {
                RelativePositionAxes = Axes.Both,
                Position = new Vector2(0.7f, 0.25f),
                Origin = Anchor.Centre,
                Size = new Vector2(95),
                Colour = new Color4(1, 0.78f, 0.36f, 1),
            });
            Add(moving = new Box
            {
                RelativePositionAxes = Axes.Both,
                Position = new Vector2(0.4f, 0.55f),
                Origin = Anchor.Centre,
                Size = new Vector2(100, 65),
                Colour = new Color4(0.2f, 0.85f, 0.72f, 1),
                Rotation = 20,
            });
        }

        protected override void Update()
        {
            base.Update();
            if (Animate)
                moving.Rotation = 20 + (float)(Time.Current / 70);
        }

        public void SetDeepWater(bool deepWater)
        {
            background.Colour = deepWater
                ? ColourInfo.GradientVertical(new Color4(0.02f, 0.13f, 0.24f, 1), new Color4(0.005f, 0.02f, 0.065f, 1))
                : ColourInfo.GradientVertical(new Color4(0.08f, 0.19f, 0.3f, 1), new Color4(0.55f, 0.4f, 0.22f, 1));

            foreach (var drawable in Children)
            {
                if (drawable != background)
                    drawable.Alpha = deepWater ? 0 : 1;
            }
        }
    }
}
