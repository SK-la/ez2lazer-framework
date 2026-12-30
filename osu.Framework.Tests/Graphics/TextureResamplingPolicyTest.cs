// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Textures;
using osuTK;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    public class TextureResamplingPolicyTest
    {
        [Test]
        public void TestInheritFollowsGlobalMode()
        {
            Assert.That(TextureResamplingPolicy.Resolve(TextureResampling.Inherit, TextureResamplingMode.Linear), Is.EqualTo(TextureResamplingMode.Linear));
            Assert.That(TextureResamplingPolicy.Resolve(TextureResampling.Inherit, TextureResamplingMode.Bicubic), Is.EqualTo(TextureResamplingMode.Bicubic));
            Assert.That(TextureResamplingPolicy.Resolve(TextureResampling.Inherit, TextureResamplingMode.Lanczos2), Is.EqualTo(TextureResamplingMode.Lanczos2));
        }

        [Test]
        public void TestLocalOverrideWinsOverGlobalMode()
        {
            Assert.That(TextureResamplingPolicy.Resolve(TextureResampling.Linear, TextureResamplingMode.Lanczos2), Is.EqualTo(TextureResamplingMode.Linear));
            Assert.That(TextureResamplingPolicy.Resolve(TextureResampling.Bicubic, TextureResamplingMode.Linear), Is.EqualTo(TextureResamplingMode.Bicubic));
            Assert.That(TextureResamplingPolicy.Resolve(TextureResampling.Lanczos2, TextureResamplingMode.Bicubic), Is.EqualTo(TextureResamplingMode.Lanczos2));
        }

        [Test]
        public void TestUpscalingRequiresLargerDestinationThanSourceTexels()
        {
            var quad = new Quad(0, 0, 64, 64);

            Assert.That(TextureResamplingPolicy.IsUpscaling(quad, new Vector2(8, 8)), Is.True);
            Assert.That(TextureResamplingPolicy.IsUpscaling(quad, new Vector2(64, 64)), Is.False);
            Assert.That(TextureResamplingPolicy.IsUpscaling(quad, new Vector2(128, 128)), Is.False);
        }

        [Test]
        public void TestFrameBufferHighQualityOnlyWhenScaleIsNotOneAndBlitUpscales()
        {
            Assert.That(
                TextureResamplingPolicy.SelectFrameBufferMode(TextureResampling.Bicubic, TextureResamplingMode.Linear, null, Vector2.One, new Vector2(200, 200), new Vector2(100, 100)),
                Is.EqualTo(TextureResamplingMode.Linear));

            Assert.That(
                TextureResamplingPolicy.SelectFrameBufferMode(TextureResampling.Bicubic, TextureResamplingMode.Linear, null, new Vector2(0.5f), new Vector2(200, 200), new Vector2(100, 100)),
                Is.EqualTo(TextureResamplingMode.Bicubic));

            Assert.That(
                TextureResamplingPolicy.SelectFrameBufferMode(TextureResampling.Lanczos2, TextureResamplingMode.Linear, null, new Vector2(2f), new Vector2(100, 100), new Vector2(200, 200)),
                Is.EqualTo(TextureResamplingMode.Linear));
        }
    }
}
