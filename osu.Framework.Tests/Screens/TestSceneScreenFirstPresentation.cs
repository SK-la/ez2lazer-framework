// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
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
        public void TestLoadedScreenWithTextIsImmediatelyDrawable()
        {
            TextScreen screen = null;

            AddStep("push screen containing text", () => Child = new ScreenStack(screen = new TextScreen()));

            AddUntilStep("screen and text loaded", () => screen.IsLoaded && screen.Text.IsLoaded);
            AddAssert("screen and text can draw together", () => !screen.SkipDraw && !screen.Text.SkipDraw);
        }

        private partial class TextScreen : Screen
        {
            public SpriteText Text { get; private set; }

            public TextScreen()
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
        }
    }
}
