// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.IO.Stores;
using osu.Framework.Screens;
using osu.Framework.Testing;
using osu.Framework.Tests.Visual;
using osuTK.Graphics;

namespace osu.Framework.Tests.Screens
{
    [HeadlessTest]
    [NonParallelizable]
    public partial class TestSceneScreenFirstPresentation : FrameworkTestScene
    {
        [Test]
        public void TestScreenDrawsWhileFirstGlyphsArePending()
        {
            WaitingScreen screen = null;

            AddStep("push screen that still has glyphs pending", () =>
            {
                Child = new ScreenStack(screen = new WaitingScreen());
            });

            AddUntilStep("screen loaded", () => screen.LoadState == LoadState.Loaded);
            AddUntilStep("noted the unpaced fill", () => screen.UpdatesWhileWaiting > 0);
            AddAssert("screen is in the draw tree", () => screen.IsPresent && !screen.SkipDraw && screen.IsAwaitingFirstPresentation);
            AddAssert("titles stay out until the fill finishes", () => screen.Text.SkipDraw);
            AddAssert("already-visible chrome does not pace this fill", () => screen.SawPacingHeld && FontStore.HoldGlyphPacing);
            AddStep("glyphs arrive", () => screen.ReleaseHold());
            AddUntilStep("first fill finished", () => !screen.IsAwaitingFirstPresentation);
            AddAssert("titles draw with the finished fill", () => !screen.Text.SkipDraw);
            AddAssert("later uploads can be paced", () =>
            {
                FontStore.NoteGlyphDrawReady();
                FontStore.BeginGlyphLoadFrame();
                return FontStore.ShouldPaceGlyphWork && FontStore.ShouldPaceSampledGlyphUploads(true);
            });
        }

        [Test]
        public void TestEmptyScreenReleasesPacing()
        {
            Screen screen = null;

            AddStep("push empty screen", () => Child = new ScreenStack(screen = new Screen()));
            AddUntilStep("first fill finished", () => screen.IsLoaded && !screen.IsAwaitingFirstPresentation && !Screen.AnyAwaitingFirstPresentation);
            AddAssert("pacing is not held", () =>
            {
                FontStore.NoteGlyphDrawReady();
                FontStore.BeginGlyphLoadFrame();
                return !FontStore.HoldGlyphPacing && FontStore.ShouldPaceGlyphWork;
            });
        }

        private partial class WaitingScreen : Screen
        {
            public int UpdatesWhileWaiting { get; private set; }

            public bool SawPacingHeld { get; private set; }

            public SpriteText Text { get; private set; }

            private bool holding;
            private bool released;

            public WaitingScreen()
            {
                InternalChild = new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = Color4.White,
                        },
                        Text = new SpriteText
                        {
                            Text = "title",
                            Font = new FontUsage(size: 20),
                        },
                    }
                };
            }

            protected override void Update()
            {
                base.Update();

                if (!released && !holding)
                {
                    RetainGlyphPresentation();
                    holding = true;
                }

                if (!IsAwaitingFirstPresentation)
                    return;

                UpdatesWhileWaiting++;
                SawPacingHeld = FontStore.HoldGlyphPacing;
            }

            public void ReleaseHold()
            {
                if (released)
                    return;

                released = true;

                if (!holding)
                    return;

                ReleaseGlyphPresentation();
                holding = false;
            }
        }
    }
}
