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
        [SetUp]
        public void SetUp() => Schedule(Clear);

        [Test]
        public void TestScreenWaitsForFirstGlyphs()
        {
            SpriteText chrome = null;
            WaitingScreen screen = null;

            AddStep("show chrome and push a screen with glyphs pending", () =>
            {
                chrome = new SpriteText
                {
                    Text = "bottom",
                    Font = new FontUsage(size: 20),
                    Anchor = Anchor.BottomCentre,
                    Origin = Anchor.BottomCentre,
                };
                screen = new WaitingScreen();
                Child = new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Children = new Drawable[]
                    {
                        chrome,
                        new ScreenStack(screen),
                    }
                };
            });

            AddUntilStep("screen loaded", () => screen.LoadState == LoadState.Loaded && chrome.IsLoaded);
            AddUntilStep("screen is held while its glyphs are pending", () =>
                screen.UpdatesWhileWaiting > 0
                && screen.SawPacingHeld
                && screen.SawSampledUploadsUnpaced
                && screen.SawTextInDrawTree
                && chrome.Parent != screen
                && !chrome.SkipDraw
                && screen.SawScreenSkipped);
            AddAssert("screen remains hidden before glyph completion", () => screen.IsAwaitingFirstPresentation && screen.SkipDraw);
            AddStep("complete the pending text", () => screen.CompleteText());
            AddUntilStep("screen draws after its glyphs are ready", () => !screen.IsAwaitingFirstPresentation && !screen.SkipDraw);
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

        private partial class WaitingScreen : Screen
        {
            public int UpdatesWhileWaiting { get; private set; }

            public bool SawPacingHeld { get; private set; }

            public bool SawSampledUploadsUnpaced { get; private set; }

            public bool SawScreenSkipped { get; private set; }

            public bool SawTextInDrawTree { get; private set; }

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
                SawSampledUploadsUnpaced = !FontStore.ShouldPaceSampledGlyphUploads(true);
                SawScreenSkipped = SkipDraw;
                SawTextInDrawTree = Text != null && !Text.SkipDraw;
            }

            public void CompleteText()
            {
                if (released)
                    return;

                released = true;

                Text.Text = string.Empty;

                if (holding)
                {
                    ReleaseGlyphPresentation();
                    holding = false;
                }
            }
        }
    }
}
