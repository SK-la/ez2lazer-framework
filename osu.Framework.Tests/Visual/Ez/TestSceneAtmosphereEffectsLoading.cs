// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Linq;
using NUnit.Framework;
using osu.Framework.Bindables;
using osu.Framework.Graphics.Containers;
using osu.Framework.Testing;
using osu.Framework.Testing.Drawables.Steps;
using osuTK.Graphics;

namespace osu.Framework.Tests.Visual.Ez
{
    [HeadlessTest]
    public partial class TestSceneAtmosphereEffectsLoading : FrameworkTestScene
    {
        [Test]
        public void TestBrowserLoadingAndReloading()
        {
            TestBrowser browser = null!;
            TestSceneAtmosphereEffects scene = null!;
            AtmosphereEffectContainer atmosphere = null!;

            AddStep("create atmosphere test browser", () =>
            {
                Clear();
                browser = new TestBrowser();
                browser.TestTypes.Clear();
                browser.TestTypes.Add(typeof(TestSceneAtmosphereEffects));
                Add(browser);
            });

            for (int i = 0; i < 2; i++)
            {
                if (i > 0)
                    AddStep("reload atmosphere scene", () => browser.LoadTest(typeof(TestSceneAtmosphereEffects), isHotReload: true));

                AddUntilStep("all parameter sliders are loaded", () =>
                    browser.CurrentTest is TestSceneAtmosphereEffects loaded
                    && loaded.StepsContainer.OfType<StepSlider<float>>().Count(s => s.IsLoaded) == 48);
                AddStep("pause automatic test steps", () =>
                {
                    scene = (TestSceneAtmosphereEffects)browser.CurrentTest;
                    scene.RunAllSteps(stopCondition: _ => true);
                });
                AddAssert("atmosphere exists before parameter interaction", () => scene.Children.OfType<AtmosphereEffectContainer>().Count() == 1);

                // Sliders initialise before the browser runs [SetUp], and must also target the replacement created by [SetUp].
                for (int reset = 0; reset < 2; reset++)
                {
                    if (reset > 0)
                        AddStep("reset atmosphere scene", () => scene.SetUpAtmosphere());

                    AddStep("set every slider to its minimum", () =>
                    {
                        atmosphere = scene.Children.OfType<AtmosphereEffectContainer>().Single();
                        foreach (var slider in scene.StepsContainer.OfType<StepSlider<float>>())
                            slider.Current.Value = ((BindableNumber<float>)slider.Current).MinValue;
                    });
                    AddAssert("sliders update the current atmosphere container", () =>
                        atmosphere.Intensity == 0 && atmosphere.AnimationSpeed == 0 && atmosphere.Alpha == 0.1f
                        && atmosphere.DesertHeat == new DesertHeatSettings(0, 0.1f, 0)
                        && atmosphere.Underwater == new UnderwaterSettings(0.1f, 0, 0)
                        && atmosphere.UnderwaterLightCurtain == new UnderwaterLightCurtainSettings(0.1f, 0, 0.1f, 0)
                        && atmosphere.OvercastRain == new OvercastRainSettings(0, -2, 0)
                        && atmosphere.RisingParticles == new RisingParticlesSettings(0, 0, 0.5f, 0.5f, 0, new Color4(0, 0, 0, 0), 0, 0)
                        && atmosphere.Fireflies == new FirefliesSettings(0, 0, 0.5f, 0.5f, 0, new Color4(0, 0, 0, 0), 0)
                        && atmosphere.RainOnWater == new RainOnWaterSettings(0, 1, 0)
                        && atmosphere.BlackHole == new BlackHoleSettings(0, 0, 0, 0, 0, 0, true) { ResolutionScale = 0.5f });
                    AddStep("restore slider defaults", () =>
                    {
                        foreach (var slider in scene.StepsContainer.OfType<StepSlider<float>>())
                            slider.Current.SetDefault();
                    });
                    AddAssert("sliders restore default atmosphere parameters", () =>
                        atmosphere.Intensity == 1 && atmosphere.AnimationSpeed == 1 && atmosphere.Alpha == 1
                        && atmosphere.DesertHeat == DesertHeatSettings.Default
                        && atmosphere.Underwater == UnderwaterSettings.Default
                        && atmosphere.UnderwaterLightCurtain == UnderwaterLightCurtainSettings.Default
                        && atmosphere.OvercastRain == OvercastRainSettings.Default);
                    AddAssert("rising particle sliders restore defaults", () => atmosphere.RisingParticles, () => Is.EqualTo(RisingParticlesSettings.Default));
                    AddAssert("firefly sliders restore defaults", () => atmosphere.Fireflies, () => Is.EqualTo(FirefliesSettings.Default));
                    AddAssert("water rain sliders restore defaults", () => atmosphere.RainOnWater, () => Is.EqualTo(RainOnWaterSettings.Default));
                    AddAssert("black hole sliders restore defaults", () => atmosphere.BlackHole, () => Is.EqualTo(BlackHoleSettings.Default));
                }
            }

            AddStep("dispose browser", Clear);
        }
    }
}
