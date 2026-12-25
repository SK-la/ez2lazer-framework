// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;
using NUnit.Framework;
using osu.Framework.Graphics.Containers;
using osuTK.Graphics;

namespace osu.Framework.Tests.Ez
{
    [TestFixture]
    public class WeatherEffectContainerTest
    {
        private WeatherEffectContainer weather = null!;

        [SetUp]
        public void SetUp() => weather = new WeatherEffectContainer();

        [TearDown]
        public void TearDown() => weather.Dispose();

        [Test]
        public void TestDefaults()
        {
            Assert.Multiple(() =>
            {
                Assert.That(weather.Effect, Is.EqualTo(WeatherEffect.None));
                Assert.That(weather.Scope, Is.EqualTo(WeatherEffectScope.Global));
                Assert.That(weather.IsGameplay, Is.False);
                Assert.That(weather.IsEffectActive, Is.False);
                Assert.That(weather.Intensity, Is.EqualTo(1));
                Assert.That(weather.AnimationSpeed, Is.EqualTo(1));
                Assert.That(weather.PreviewTime, Is.Null);
                Assert.That(weather.DesertHeat, Is.EqualTo(DesertHeatSettings.Default));
                Assert.That(weather.Underwater, Is.EqualTo(UnderwaterSettings.Default));
                Assert.That(weather.OvercastRain, Is.EqualTo(OvercastRainSettings.Default));
                Assert.That(weather.UnderwaterLightCurtain, Is.EqualTo(new UnderwaterLightCurtainSettings(1, 0.5f, 2, 0.35f)));
                Assert.That(weather.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
                Assert.That(weather.Fireflies, Is.EqualTo(FirefliesSettings.Default));
                Assert.That(weather.RainOnWater, Is.EqualTo(RainOnWaterSettings.Default));
            });
        }

        [Test]
        public void TestRisingParticlesSettingsRetainsExistingSignatures()
        {
            RisingParticlesSettings settings = new RisingParticlesSettings(0.35f, 16, 1, 3.5f, 0.3f, Color4.White, 0.15f);
            (float density, float swayAmplitude, float minSize, float maxSize, float breathingAmplitude, Color4 baseColour, float colourVariation) = settings;
            RisingParticlesSettings randomized = new RisingParticlesSettings(0.35f, 16, 1, 3.5f, 0.3f, Color4.White, 0.15f, 0.5f);

            Assert.That(density, Is.EqualTo(settings.Density));
            Assert.That(swayAmplitude, Is.EqualTo(settings.SwayAmplitude));
            Assert.That(minSize, Is.EqualTo(settings.MinSize));
            Assert.That(maxSize, Is.EqualTo(settings.MaxSize));
            Assert.That(breathingAmplitude, Is.EqualTo(settings.BreathingAmplitude));
            Assert.That(baseColour, Is.EqualTo(settings.BaseColour));
            Assert.That(colourVariation, Is.EqualTo(settings.ColourVariation));
            Assert.That(settings.ExtinguishRandomness, Is.EqualTo(1));
            Assert.That(randomized.ExtinguishRandomness, Is.EqualTo(0.5f));
        }

        [Test]
        public void TestScopeMatrix([Values] WeatherEffect effect, [Values] WeatherEffectScope scope, [Values] bool gameplay)
        {
            weather.Effect = effect;
            weather.Scope = scope;
            weather.IsGameplay = gameplay;
            bool expected = effect != WeatherEffect.None
                            && (scope == WeatherEffectScope.Global || (scope == WeatherEffectScope.Gameplay && gameplay) || (scope == WeatherEffectScope.NonGameplay && !gameplay));
            Assert.That(weather.IsEffectActive, Is.EqualTo(expected));
            weather.Intensity = 0;
            Assert.That(weather.IsEffectActive, Is.False);
            weather.Intensity = 1;
            Assert.That(weather.IsEffectActive, Is.EqualTo(expected));
        }

        [Test]
        public void TestInvalidEnumsLeaveStateUnchanged()
        {
            weather.Effect = WeatherEffect.Underwater;
            weather.Scope = WeatherEffectScope.Gameplay;
            Assert.That(() => weather.Effect = (WeatherEffect)999, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => weather.Scope = (WeatherEffectScope)(-1), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(weather.Effect, Is.EqualTo(WeatherEffect.Underwater));
            Assert.That(weather.Scope, Is.EqualTo(WeatherEffectScope.Gameplay));
        }

        [Test]
        public void TestScalarSettingsRejectNonFiniteValues()
        {
            foreach (float invalid in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            {
                Assert.That(() => weather.Intensity = invalid, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.DesertHeat = weather.DesertHeat with { Tint = invalid }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.OvercastRain = weather.OvercastRain with { Density = invalid }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.UnderwaterLightCurtain = weather.UnderwaterLightCurtain with { Sway = invalid }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RisingParticles = weather.RisingParticles with { ColourVariation = invalid }, Throws.TypeOf<ArgumentOutOfRangeException>());
            }

            Assert.That(weather.Intensity, Is.EqualTo(1));
            Assert.That(weather.DesertHeat, Is.EqualTo(DesertHeatSettings.Default));
        }

        [Test]
        public void TestUnboundedScalarsAssignFiniteValues()
        {
            var rising = RisingParticlesSettings.Default with { SwayAmplitude = 256, BreathingAmplitude = 2, ColourVariation = 1.5f };
            var rainOnWater = RainOnWaterSettings.Default with { RippleSize = 200, RefractionStrength = 3 };

            Assert.Multiple(() =>
            {
                Assert.That(() => weather.Intensity = 2.5f, Throws.Nothing);
                Assert.That(() => weather.DesertHeat = weather.DesertHeat with { Tint = 2f }, Throws.Nothing);
                Assert.That(() => weather.RisingParticles = rising, Throws.Nothing);
                Assert.That(() => weather.RainOnWater = rainOnWater, Throws.Nothing);
            });
        }

        [TestCase(1.1f)]
        [TestCase(-0.1f)]
        public void TestDensityRejectsValuesOutsideUnitInterval(float density)
        {
            Assert.That(() => weather.RisingParticles = weather.RisingParticles with { Density = density }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => weather.OvercastRain = weather.OvercastRain with { Density = density }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(weather.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
        }

        [TestCase(1.1f)]
        [TestCase(-0.1f)]
        public void TestExtinguishRandomnessRejectsValuesOutsideUnitInterval(float value)
        {
            Assert.That(() => weather.RisingParticles = weather.RisingParticles with { ExtinguishRandomness = value }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(weather.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
        }

        [Test]
        public void TestParticleSizesRejectMaxLessThanMin()
        {
            Assert.That(() => weather.RisingParticles = weather.RisingParticles with { MinSize = 8, MaxSize = 2 }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(weather.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
        }

        [Test]
        public void TestNewEffectSettingsRejectNonFiniteValues()
        {
            var rising = RisingParticlesSettings.Default;
            var fireflies = FirefliesSettings.Default;
            var rainOnWater = RainOnWaterSettings.Default;

            Assert.Multiple(() =>
            {
                Assert.That(() => weather.RisingParticles = rising with { Density = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RisingParticles = rising with { SwayAmplitude = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RisingParticles = rising with { MinSize = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RisingParticles = rising with { MaxSize = float.NegativeInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RisingParticles = rising with { BreathingAmplitude = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RisingParticles = rising with { BaseColour = new Color4(float.NaN, 1, 1, 1) }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RisingParticles = rising with { ColourVariation = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());

                Assert.That(() => weather.Fireflies = fireflies with { Density = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.Fireflies = fireflies with { MovementRadius = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.Fireflies = fireflies with { MinSize = float.NegativeInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.Fireflies = fireflies with { MaxSize = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.Fireflies = fireflies with { BreathingAmplitude = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.Fireflies = fireflies with { BaseColour = new Color4(1, float.NaN, 1, 1) }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.Fireflies = fireflies with { ColourVariation = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());

                Assert.That(() => weather.RainOnWater = rainOnWater with { Density = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RainOnWater = rainOnWater with { RippleSize = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => weather.RainOnWater = rainOnWater with { RefractionStrength = float.NegativeInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
            });

            Assert.Multiple(() =>
            {
                Assert.That(weather.RisingParticles, Is.EqualTo(rising));
                Assert.That(weather.Fireflies, Is.EqualTo(fireflies));
                Assert.That(weather.RainOnWater, Is.EqualTo(rainOnWater));
            });
        }

        [TestCase(-1)]
        [TestCase(11)]
        public void TestAnimationSpeedAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            weather.AnimationSpeed = value;
            Assert.That(weather.AnimationSpeed, Is.EqualTo(value));
        }

        [TestCase(-1)]
        [TestCase(33)]
        public void TestHeatAmplitudeAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            weather.DesertHeat = weather.DesertHeat with { Amplitude = value };
            Assert.That(weather.DesertHeat.Amplitude, Is.EqualTo(value));
        }

        [TestCase(0)]
        [TestCase(9)]
        public void TestHeatScaleAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            weather.DesertHeat = weather.DesertHeat with { Scale = value };
            Assert.That(weather.DesertHeat.Scale, Is.EqualTo(value));
        }

        [TestCase(0)]
        [TestCase(9)]
        public void TestWaterScaleAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            weather.Underwater = weather.Underwater with { Scale = value };
            Assert.That(weather.Underwater.Scale, Is.EqualTo(value));
        }

        [TestCase(-1)]
        [TestCase(3)]
        public void TestWaterBrightnessAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            weather.Underwater = weather.Underwater with { Brightness = value };
            Assert.That(weather.Underwater.Brightness, Is.EqualTo(value));
        }

        [TestCase(-10)]
        [TestCase(10)]
        public void TestRainWindAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            weather.OvercastRain = weather.OvercastRain with { Wind = value };
            Assert.That(weather.OvercastRain.Wind, Is.EqualTo(value));
        }

        [TestCase(0)]
        [TestCase(9)]
        public void TestCurtainScaleAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            weather.UnderwaterLightCurtain = weather.UnderwaterLightCurtain with { Scale = value };
            Assert.That(weather.UnderwaterLightCurtain.Scale, Is.EqualTo(value));
        }

        [TestCase(-1)]
        [TestCase(3)]
        public void TestCurtainBrightnessAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            weather.UnderwaterLightCurtain = weather.UnderwaterLightCurtain with { Brightness = value };
            Assert.That(weather.UnderwaterLightCurtain.Brightness, Is.EqualTo(value));
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void TestCurtainFalloffRejectsNonPositiveFiniteValue(float value)
        {
            weather.UnderwaterLightCurtain = UnderwaterLightCurtainSettings.Default;
            Assert.That(() => weather.UnderwaterLightCurtain = weather.UnderwaterLightCurtain with { Falloff = value }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(weather.UnderwaterLightCurtain, Is.EqualTo(UnderwaterLightCurtainSettings.Default));
        }

        [TestCase(0.01f)]
        [TestCase(9)]
        public void TestCurtainFalloffAcceptsAnyPositiveFiniteValue(float value)
        {
            weather.UnderwaterLightCurtain = weather.UnderwaterLightCurtain with { Falloff = value };
            Assert.That(weather.UnderwaterLightCurtain.Falloff, Is.EqualTo(value));
        }

        [TestCase(-1)]
        [TestCase(86401)]
        public void TestPreviewTimeAcceptsFiniteValuesOutsidePreviousRange(double value)
        {
            weather.PreviewTime = value;
            Assert.That(weather.AnimationTime, Is.EqualTo(value));
        }

        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        [TestCase(double.NegativeInfinity)]
        [TestCase(double.MaxValue)]
        [TestCase(double.MinValue)]
        public void TestPreviewTimeMustBeFiniteAndRepresentableAsShaderFloat(double value)
        {
            weather.PreviewTime = 12.5;
            Assert.That(() => weather.PreviewTime = value, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(weather.AnimationTime, Is.EqualTo(12.5));
        }

        [Test]
        public void TestIndependentInstances()
        {
            weather.Effect = WeatherEffect.DesertHeat;
            weather.PreviewTime = 86400;
            using var second = new WeatherEffectContainer();
            second.Effect = WeatherEffect.Underwater;
            weather.DesertHeat = weather.DesertHeat with { Amplitude = 32 };
            weather.UnderwaterLightCurtain = new UnderwaterLightCurtainSettings(2, 1.5f, 4, 0.8f);
            weather.Scope = WeatherEffectScope.Gameplay;
            Assert.That(second.DesertHeat, Is.EqualTo(DesertHeatSettings.Default));
            Assert.That(second.UnderwaterLightCurtain, Is.EqualTo(UnderwaterLightCurtainSettings.Default));
            Assert.That(second.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
            Assert.That(second.Fireflies, Is.EqualTo(FirefliesSettings.Default));
            Assert.That(second.RainOnWater, Is.EqualTo(RainOnWaterSettings.Default));
            Assert.That(second.IsEffectActive, Is.True);
            Assert.That(second.PreviewTime, Is.Null);
            Assert.That(weather.AnimationTime, Is.EqualTo(86400));
            weather.PreviewTime = 0;
            Assert.That(weather.AnimationTime, Is.Zero);
            weather.PreviewTime = null;
            Assert.That(weather.AnimationTime, Is.Zero);
        }

        [Test]
        public void TestUniformLayoutMatchesStd140()
        {
            Assert.That(Marshal.SizeOf<WeatherEffectContainer.WeatherParameters>(), Is.EqualTo(192));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("Heat").ToInt32(), Is.EqualTo(16));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("Water").ToInt32(), Is.EqualTo(32));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("Rain").ToInt32(), Is.EqualTo(48));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("Curtain").ToInt32(), Is.EqualTo(64));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("RisingMotion").ToInt32(), Is.EqualTo(80));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("RisingAppearance").ToInt32(), Is.EqualTo(96));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("RisingColour").ToInt32(), Is.EqualTo(112));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("FireflyMotion").ToInt32(), Is.EqualTo(128));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("FireflyAppearance").ToInt32(), Is.EqualTo(144));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("FireflyColour").ToInt32(), Is.EqualTo(160));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("RainOnWater").ToInt32(), Is.EqualTo(176));
        }
    }
}
