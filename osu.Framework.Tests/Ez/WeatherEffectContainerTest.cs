// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NUnit.Framework;
using osu.Framework.Graphics.Containers;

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
            });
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

        private static IEnumerable<TestCaseData> normalizedParameterRanges()
        {
            yield return range("Intensity", (w, v) => w.Intensity = v, 0, 1);
            yield return range("HeatTint", (w, v) => w.DesertHeat = w.DesertHeat with { Tint = v }, 0, 1);
            yield return range("WaterTint", (w, v) => w.Underwater = w.Underwater with { Tint = v }, 0, 1);
            yield return range("RainDensity", (w, v) => w.OvercastRain = w.OvercastRain with { Density = v }, 0, 1);
            yield return range("Cloudiness", (w, v) => w.OvercastRain = w.OvercastRain with { Cloudiness = v }, 0, 1);
            yield return range("CurtainSway", (w, v) => w.UnderwaterLightCurtain = w.UnderwaterLightCurtain with { Sway = v }, 0, 1);
        }

        private static TestCaseData range(string name, Action<WeatherEffectContainer, float> setter, float min, float max)
            => new TestCaseData(setter, min, max).SetName($"TestParameterRange({name})");

        [TestCaseSource(nameof(normalizedParameterRanges))]
        public void TestNormalizedParameterRange(Action<WeatherEffectContainer, float> setter, float min, float max)
        {
            Assert.That(() => setter(weather, min), Throws.Nothing);
            Assert.That(() => setter(weather, max), Throws.Nothing);
            Assert.That(() => setter(weather, (min + max) / 2), Throws.Nothing);

            var heat = weather.DesertHeat;
            var water = weather.Underwater;
            var rain = weather.OvercastRain;
            var curtain = weather.UnderwaterLightCurtain;
            float intensity = weather.Intensity;
            float speed = weather.AnimationSpeed;

            foreach (float invalid in new[] { min - 1, max + 1, float.NaN, float.NegativeInfinity, float.PositiveInfinity })
                Assert.That(() => setter(weather, invalid), Throws.TypeOf<ArgumentOutOfRangeException>());

            Assert.Multiple(() =>
            {
                Assert.That(weather.DesertHeat, Is.EqualTo(heat));
                Assert.That(weather.Underwater, Is.EqualTo(water));
                Assert.That(weather.OvercastRain, Is.EqualTo(rain));
                Assert.That(weather.UnderwaterLightCurtain, Is.EqualTo(curtain));
                Assert.That(weather.Intensity, Is.EqualTo(intensity));
                Assert.That(weather.AnimationSpeed, Is.EqualTo(speed));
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
            Assert.That(Marshal.SizeOf<WeatherEffectContainer.WeatherParameters>(), Is.EqualTo(80));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("Heat").ToInt32(), Is.EqualTo(16));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("Water").ToInt32(), Is.EqualTo(32));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("Rain").ToInt32(), Is.EqualTo(48));
            Assert.That(Marshal.OffsetOf<WeatherEffectContainer.WeatherParameters>("Curtain").ToInt32(), Is.EqualTo(64));
        }
    }
}
