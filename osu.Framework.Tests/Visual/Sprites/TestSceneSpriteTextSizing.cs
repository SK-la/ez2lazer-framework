// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Sprites;

namespace osu.Framework.Tests.Visual.Sprites
{
    public partial class TestSceneSpriteTextSizing : FrameworkTestScene
    {
        [Test]
        public void TestNewSizeImmediatelyAvailableAfterTextChange()
        {
            SpriteText text = null!;
            float initialSize = 0;

            AddStep("add initial text and get size", () =>
            {
                Child = text = new SpriteText { Text = "First" };
                initialSize = text.DrawWidth;
            });

            float updatedSize = 0;
            AddStep("set new text and grab size", () =>
            {
                text.Text = "Second";
                updatedSize = text.DrawWidth;
            });

            AddAssert("updated size is not equal to the initial size", () => updatedSize, () => Is.Not.EqualTo(initialSize));
        }

        [TestCase("\n")]
        [TestCase("\r")]
        [TestCase("\r\n")]
        public void TestExplicitLineBreaksArePreservedInSpriteText(string lineBreak)
        {
            SpriteText textWithoutLineBreak = null!;
            SpriteText textWithLineBreak = null!;

            AddStep("create texts", () =>
            {
                Child = new Container
                {
                    AutoSizeAxes = Axes.Both,
                    Children = new Drawable[]
                    {
                        textWithoutLineBreak = new SpriteText { Text = "FirstSecond" },
                        textWithLineBreak = new SpriteText { Text = $"First{lineBreak}Second" },
                    }
                };
            });

            AddUntilStep("wait for glyph layouts", () => textWithoutLineBreak.IsGlyphDrawReady && textWithLineBreak.IsGlyphDrawReady);
            AddAssert("line break creates another line", () => textWithLineBreak.DrawHeight > textWithoutLineBreak.DrawHeight);
            AddAssert("line break shortens the line width", () => textWithLineBreak.DrawWidth < textWithoutLineBreak.DrawWidth);
        }
    }
}
