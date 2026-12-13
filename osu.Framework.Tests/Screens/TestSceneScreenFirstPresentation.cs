// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using NUnit.Framework;
using osu.Framework.IO.Stores;
using osu.Framework.Screens;
using osu.Framework.Testing;
using osu.Framework.Tests.Visual;

namespace osu.Framework.Tests.Screens
{
    [HeadlessTest]
    [NonParallelizable]
    public partial class TestSceneScreenFirstPresentation : FrameworkTestScene
    {
        [SetUp]
        public void SetUp() => Schedule(Clear);

        [Test]
        public void TestScreenWaitsForGlyphPresentation()
        {
            RetainedGlyphScreen screen = null;

            AddStep("push a screen with retained glyph presentation", () =>
            {
                screen = new RetainedGlyphScreen();
                Child = new ScreenStack(screen);
            });

            AddUntilStep("screen retained its first presentation", () => screen.SawRetainedPresentation);
            AddAssert("screen was skipped while glyph pacing was held", () => screen.SawRetainedPresentation && !FontStore.HoldGlyphPacing);
            AddUntilStep("screen draws after glyph presentation is released", () => !screen.IsAwaitingFirstPresentation && !screen.SkipDraw);
            AddAssert("first-presentation pacing is released", () => !FontStore.HoldGlyphPacing);
        }

        [Test]
        public void TestEmptyScreenReleasesPacing()
        {
            Screen screen = null;

            AddStep("push empty screen", () => Child = new ScreenStack(screen = new Screen()));
            AddUntilStep("this screen finished its burst", () => screen.IsLoaded && !screen.IsAwaitingFirstPresentation);
            AddAssert("this screen is not still waiting", () => !screen.IsAwaitingFirstPresentation);
        }

        private partial class RetainedGlyphScreen : Screen
        {
            public bool SawRetainedPresentation { get; private set; }

            private bool retained;
            private bool released;

            protected override void Update()
            {
                base.Update();

                if (!retained && !released)
                {
                    RetainGlyphPresentation();
                    retained = true;
                }

                if (!retained || !IsAwaitingFirstPresentation || !SkipDraw || !FontStore.HoldGlyphPacing)
                    return;

                SawRetainedPresentation = true;
                ReleaseGlyphPresentation();
                retained = false;
                released = true;
            }
        }
    }
}
