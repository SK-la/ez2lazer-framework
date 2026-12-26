// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;
using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Tests.Ez
{
    [TestFixture]
    public class AtmosphereEffectContainerTest
    {
        private AtmosphereEffectContainer atmosphere = null!;

        [SetUp]
        public void SetUp() => atmosphere = new AtmosphereEffectContainer();

        [TearDown]
        public void TearDown() => atmosphere.Dispose();

        [Test]
        public void TestDefaults()
        {
            Assert.Multiple(() =>
            {
                Assert.That(atmosphere.Effect, Is.EqualTo(AtmosphereEffect.None));
                Assert.That(atmosphere.Scope, Is.EqualTo(AtmosphereEffectScope.Global));
                Assert.That(atmosphere.IsGameplay, Is.False);
                Assert.That(atmosphere.IsEffectActive, Is.False);
                Assert.That(atmosphere.Intensity, Is.EqualTo(1));
                Assert.That(atmosphere.AnimationSpeed, Is.EqualTo(1));
                Assert.That(atmosphere.PreviewTime, Is.Null);
                Assert.That(atmosphere.DesertHeat, Is.EqualTo(DesertHeatSettings.Default));
                Assert.That(atmosphere.Underwater, Is.EqualTo(UnderwaterSettings.Default));
                Assert.That(atmosphere.OvercastRain, Is.EqualTo(OvercastRainSettings.Default));
                Assert.That(atmosphere.UnderwaterLightCurtain, Is.EqualTo(new UnderwaterLightCurtainSettings(1, 0.5f, 2, 0.35f)));
                Assert.That(atmosphere.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
                Assert.That(atmosphere.Fireflies, Is.EqualTo(FirefliesSettings.Default));
                Assert.That(atmosphere.RainOnWater, Is.EqualTo(RainOnWaterSettings.Default));
                Assert.That(atmosphere.BlackHole, Is.EqualTo(BlackHoleSettings.Default));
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
        public void TestScopeMatrix([Values] AtmosphereEffect effect, [Values] AtmosphereEffectScope scope, [Values] bool gameplay)
        {
            atmosphere.Effect = effect;
            atmosphere.Scope = scope;
            atmosphere.IsGameplay = gameplay;
            bool expected = effect != AtmosphereEffect.None
                            && (scope == AtmosphereEffectScope.Global || (scope == AtmosphereEffectScope.Gameplay && gameplay) || (scope == AtmosphereEffectScope.NonGameplay && !gameplay));
            Assert.That(atmosphere.IsEffectActive, Is.EqualTo(expected));
            atmosphere.Intensity = 0;
            Assert.That(atmosphere.IsEffectActive, Is.False);
            atmosphere.Intensity = 1;
            Assert.That(atmosphere.IsEffectActive, Is.EqualTo(expected));
        }

        [Test]
        public void TestInvalidEnumsLeaveStateUnchanged()
        {
            atmosphere.Effect = AtmosphereEffect.Underwater;
            atmosphere.Scope = AtmosphereEffectScope.Gameplay;
            Assert.That(() => atmosphere.Effect = (AtmosphereEffect)999, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => atmosphere.Scope = (AtmosphereEffectScope)(-1), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(atmosphere.Effect, Is.EqualTo(AtmosphereEffect.Underwater));
            Assert.That(atmosphere.Scope, Is.EqualTo(AtmosphereEffectScope.Gameplay));
        }

        [Test]
        public void TestScalarSettingsRejectNonFiniteValues()
        {
            foreach (float invalid in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            {
                Assert.That(() => atmosphere.Intensity = invalid, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.DesertHeat = atmosphere.DesertHeat with { Tint = invalid }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.OvercastRain = atmosphere.OvercastRain with { Density = invalid }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Sway = invalid }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RisingParticles = atmosphere.RisingParticles with { ColourVariation = invalid }, Throws.TypeOf<ArgumentOutOfRangeException>());
            }

            Assert.That(atmosphere.Intensity, Is.EqualTo(1));
            Assert.That(atmosphere.DesertHeat, Is.EqualTo(DesertHeatSettings.Default));
        }

        [Test]
        public void TestUnboundedScalarsAssignFiniteValues()
        {
            var rising = RisingParticlesSettings.Default with { SwayAmplitude = 256, BreathingAmplitude = 2, ColourVariation = 1.5f };
            var rainOnWater = RainOnWaterSettings.Default with { RippleSize = 200, RefractionStrength = 3 };

            Assert.Multiple(() =>
            {
                Assert.That(() => atmosphere.Intensity = 2.5f, Throws.Nothing);
                Assert.That(() => atmosphere.DesertHeat = atmosphere.DesertHeat with { Tint = 2f }, Throws.Nothing);
                Assert.That(() => atmosphere.RisingParticles = rising, Throws.Nothing);
                Assert.That(() => atmosphere.RainOnWater = rainOnWater, Throws.Nothing);
            });
        }

        [TestCase(1.1f)]
        [TestCase(-0.1f)]
        public void TestDensityRejectsValuesOutsideUnitInterval(float density)
        {
            Assert.That(() => atmosphere.RisingParticles = atmosphere.RisingParticles with { Density = density }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => atmosphere.OvercastRain = atmosphere.OvercastRain with { Density = density }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(atmosphere.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
        }

        [TestCase(1.1f)]
        [TestCase(-0.1f)]
        public void TestExtinguishRandomnessRejectsValuesOutsideUnitInterval(float value)
        {
            Assert.That(() => atmosphere.RisingParticles = atmosphere.RisingParticles with { ExtinguishRandomness = value }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(atmosphere.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
        }

        [Test]
        public void TestParticleSizesRejectMaxLessThanMin()
        {
            Assert.That(() => atmosphere.RisingParticles = atmosphere.RisingParticles with { MinSize = 8, MaxSize = 2 }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(atmosphere.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
        }

        [Test]
        public void TestNewEffectSettingsRejectNonFiniteValues()
        {
            var rising = RisingParticlesSettings.Default;
            var fireflies = FirefliesSettings.Default;
            var rainOnWater = RainOnWaterSettings.Default;
            var blackHole = BlackHoleSettings.Default;

            Assert.Multiple(() =>
            {
                Assert.That(() => atmosphere.RisingParticles = rising with { Density = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RisingParticles = rising with { SwayAmplitude = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RisingParticles = rising with { MinSize = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RisingParticles = rising with { MaxSize = float.NegativeInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RisingParticles = rising with { BreathingAmplitude = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RisingParticles = rising with { BaseColour = new Color4(float.NaN, 1, 1, 1) }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RisingParticles = rising with { ColourVariation = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());

                Assert.That(() => atmosphere.Fireflies = fireflies with { Density = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.Fireflies = fireflies with { MovementRadius = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.Fireflies = fireflies with { MinSize = float.NegativeInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.Fireflies = fireflies with { MaxSize = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.Fireflies = fireflies with { BreathingAmplitude = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.Fireflies = fireflies with { BaseColour = new Color4(1, float.NaN, 1, 1) }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.Fireflies = fireflies with { ColourVariation = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());

                Assert.That(() => atmosphere.RainOnWater = rainOnWater with { Density = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RainOnWater = rainOnWater with { RippleSize = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.RainOnWater = rainOnWater with { RefractionStrength = float.NegativeInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.BlackHole = blackHole with { Radius = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.BlackHole = blackHole with { DiskWidth = float.PositiveInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.BlackHole = blackHole with { DiskBrightness = float.NegativeInfinity }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.BlackHole = blackHole with { LensingStrength = float.NaN }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() =>
                {
                    atmosphere.BlackHole = blackHole with { CentreX = float.NaN };
                }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() =>
                {
                    atmosphere.BlackHole = blackHole with { CentreY = float.PositiveInfinity };
                }, Throws.TypeOf<ArgumentOutOfRangeException>());
            });

            Assert.Multiple(() =>
            {
                Assert.That(atmosphere.RisingParticles, Is.EqualTo(rising));
                Assert.That(atmosphere.Fireflies, Is.EqualTo(fireflies));
                Assert.That(atmosphere.RainOnWater, Is.EqualTo(rainOnWater));
                Assert.That(atmosphere.BlackHole, Is.EqualTo(blackHole));
            });
        }

        [Test]
        public void TestBlackHoleSettingsRejectNegativeValues()
        {
            Assert.Multiple(() =>
            {
                Assert.That(() => atmosphere.BlackHole = atmosphere.BlackHole with { Radius = -1 }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.BlackHole = atmosphere.BlackHole with { DiskWidth = -1 }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.BlackHole = atmosphere.BlackHole with { DiskBrightness = -1 }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => atmosphere.BlackHole = atmosphere.BlackHole with { LensingStrength = -1 }, Throws.TypeOf<ArgumentOutOfRangeException>());
            });

            Assert.That(atmosphere.BlackHole, Is.EqualTo(BlackHoleSettings.Default));
        }

        [TestCase(0.49f)]
        [TestCase(1.01f)]
        public void TestBlackHoleResolutionScaleRejectsValuesOutsideRange(float scale)
        {
            Assert.That(() => atmosphere.BlackHole = atmosphere.BlackHole with { ResolutionScale = scale }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(atmosphere.BlackHole, Is.EqualTo(BlackHoleSettings.Default));
        }

        [Test]
        public void TestBlackHoleResolutionScaleControlsCaptureResolution()
        {
            atmosphere.Effect = AtmosphereEffect.BlackHole;
            var buffered = (IBufferedDrawable)atmosphere;

            Assert.That(buffered.FrameBufferScale, Is.EqualTo(new Vector2(0.75f)));
            atmosphere.BlackHole = BlackHoleSettings.Default with { ResolutionScale = 0.6f };
            Assert.That(buffered.FrameBufferScale, Is.EqualTo(new Vector2(0.6f)));
            atmosphere.BlackHole = atmosphere.BlackHole with { Radius = 0 };
            Assert.That(buffered.FrameBufferScale, Is.EqualTo(Vector2.One));
            atmosphere.Effect = AtmosphereEffect.Underwater;
            atmosphere.BlackHole = BlackHoleSettings.Default with { ResolutionScale = 0.6f };
            Assert.That(buffered.FrameBufferScale, Is.EqualTo(Vector2.One));
        }

        [TestCase(-0.01f)]
        [TestCase(1.01f)]
        public void TestBlackHoleCentreRejectsValuesOutsideUnitInterval(float centre)
        {
            Assert.Multiple(() =>
            {
                Assert.That(() =>
                {
                    atmosphere.BlackHole = atmosphere.BlackHole with { CentreX = centre };
                }, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() =>
                {
                    atmosphere.BlackHole = atmosphere.BlackHole with { CentreY = centre };
                }, Throws.TypeOf<ArgumentOutOfRangeException>());
            });

            Assert.That(atmosphere.BlackHole, Is.EqualTo(BlackHoleSettings.Default));
        }

        [TestCase(-1)]
        [TestCase(11)]
        public void TestAnimationSpeedAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            atmosphere.AnimationSpeed = value;
            Assert.That(atmosphere.AnimationSpeed, Is.EqualTo(value));
        }

        [TestCase(-1)]
        [TestCase(33)]
        public void TestHeatAmplitudeAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            atmosphere.DesertHeat = atmosphere.DesertHeat with { Amplitude = value };
            Assert.That(atmosphere.DesertHeat.Amplitude, Is.EqualTo(value));
        }

        [TestCase(0)]
        [TestCase(9)]
        public void TestHeatScaleAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            atmosphere.DesertHeat = atmosphere.DesertHeat with { Scale = value };
            Assert.That(atmosphere.DesertHeat.Scale, Is.EqualTo(value));
        }

        [TestCase(0)]
        [TestCase(9)]
        public void TestWaterScaleAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            atmosphere.Underwater = atmosphere.Underwater with { Scale = value };
            Assert.That(atmosphere.Underwater.Scale, Is.EqualTo(value));
        }

        [TestCase(-1)]
        [TestCase(3)]
        public void TestWaterBrightnessAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            atmosphere.Underwater = atmosphere.Underwater with { Brightness = value };
            Assert.That(atmosphere.Underwater.Brightness, Is.EqualTo(value));
        }

        [TestCase(-10)]
        [TestCase(10)]
        public void TestRainWindAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            atmosphere.OvercastRain = atmosphere.OvercastRain with { Wind = value };
            Assert.That(atmosphere.OvercastRain.Wind, Is.EqualTo(value));
        }

        [TestCase(0)]
        [TestCase(9)]
        public void TestCurtainScaleAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Scale = value };
            Assert.That(atmosphere.UnderwaterLightCurtain.Scale, Is.EqualTo(value));
        }

        [TestCase(-1)]
        [TestCase(3)]
        public void TestCurtainBrightnessAcceptsFiniteValuesOutsidePreviousRange(float value)
        {
            atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Brightness = value };
            Assert.That(atmosphere.UnderwaterLightCurtain.Brightness, Is.EqualTo(value));
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void TestCurtainFalloffRejectsNonPositiveFiniteValue(float value)
        {
            atmosphere.UnderwaterLightCurtain = UnderwaterLightCurtainSettings.Default;
            Assert.That(() => atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Falloff = value }, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(atmosphere.UnderwaterLightCurtain, Is.EqualTo(UnderwaterLightCurtainSettings.Default));
        }

        [TestCase(0.01f)]
        [TestCase(9)]
        public void TestCurtainFalloffAcceptsAnyPositiveFiniteValue(float value)
        {
            atmosphere.UnderwaterLightCurtain = atmosphere.UnderwaterLightCurtain with { Falloff = value };
            Assert.That(atmosphere.UnderwaterLightCurtain.Falloff, Is.EqualTo(value));
        }

        [TestCase(-1)]
        [TestCase(86401)]
        public void TestPreviewTimeAcceptsFiniteValuesOutsidePreviousRange(double value)
        {
            atmosphere.PreviewTime = value;
            Assert.That(atmosphere.AnimationTime, Is.EqualTo(value));
        }

        [TestCase(double.NaN)]
        [TestCase(double.PositiveInfinity)]
        [TestCase(double.NegativeInfinity)]
        [TestCase(double.MaxValue)]
        [TestCase(double.MinValue)]
        public void TestPreviewTimeMustBeFiniteAndRepresentableAsShaderFloat(double value)
        {
            atmosphere.PreviewTime = 12.5;
            Assert.That(() => atmosphere.PreviewTime = value, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(atmosphere.AnimationTime, Is.EqualTo(12.5));
        }

        [Test]
        public void TestIndependentInstances()
        {
            atmosphere.Effect = AtmosphereEffect.DesertHeat;
            atmosphere.PreviewTime = 86400;
            using var second = new AtmosphereEffectContainer();
            second.Effect = AtmosphereEffect.Underwater;
            atmosphere.DesertHeat = atmosphere.DesertHeat with { Amplitude = 32 };
            atmosphere.UnderwaterLightCurtain = new UnderwaterLightCurtainSettings(2, 1.5f, 4, 0.8f);
            atmosphere.Scope = AtmosphereEffectScope.Gameplay;
            Assert.That(second.DesertHeat, Is.EqualTo(DesertHeatSettings.Default));
            Assert.That(second.UnderwaterLightCurtain, Is.EqualTo(UnderwaterLightCurtainSettings.Default));
            Assert.That(second.RisingParticles, Is.EqualTo(RisingParticlesSettings.Default));
            Assert.That(second.Fireflies, Is.EqualTo(FirefliesSettings.Default));
            Assert.That(second.RainOnWater, Is.EqualTo(RainOnWaterSettings.Default));
            Assert.That(second.BlackHole, Is.EqualTo(BlackHoleSettings.Default));
            Assert.That(second.IsEffectActive, Is.True);
            Assert.That(second.PreviewTime, Is.Null);
            Assert.That(atmosphere.AnimationTime, Is.EqualTo(86400));
            atmosphere.PreviewTime = 0;
            Assert.That(atmosphere.AnimationTime, Is.Zero);
            atmosphere.PreviewTime = null;
            Assert.That(atmosphere.AnimationTime, Is.Zero);
        }

        [Test]
        public void TestUniformLayoutMatchesStd140()
        {
            Assert.That(Marshal.SizeOf<AtmosphereEffectContainer.AtmosphereParameters>(), Is.EqualTo(240));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("Heat").ToInt32(), Is.EqualTo(16));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("Water").ToInt32(), Is.EqualTo(32));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("Rain").ToInt32(), Is.EqualTo(48));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("Curtain").ToInt32(), Is.EqualTo(64));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("RisingMotion").ToInt32(), Is.EqualTo(80));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("RisingAppearance").ToInt32(), Is.EqualTo(96));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("RisingColour").ToInt32(), Is.EqualTo(112));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("FireflyMotion").ToInt32(), Is.EqualTo(128));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("FireflyAppearance").ToInt32(), Is.EqualTo(144));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("FireflyColour").ToInt32(), Is.EqualTo(160));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("RainOnWater").ToInt32(), Is.EqualTo(176));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("BlackHole").ToInt32(), Is.EqualTo(192));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("BlackHolePosition").ToInt32(), Is.EqualTo(208));
            Assert.That(Marshal.OffsetOf<AtmosphereEffectContainer.AtmosphereParameters>("BlackHoleOptions").ToInt32(), Is.EqualTo(224));
        }
    }
}
