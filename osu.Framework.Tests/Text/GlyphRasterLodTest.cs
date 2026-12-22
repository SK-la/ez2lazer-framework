// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Tests.Text
{
    [TestFixture]
    public class GlyphRasterLodTest
    {
        [TestCase(1f, 1f)]
        [TestCase(1.08f, 1f)]
        [TestCase(1.2f, 1.5f)]
        [TestCase(1.5f, 1.5f)]
        [TestCase(1.6f, 2f)]
        [TestCase(2.4f, 3f)]
        [TestCase(3.5f, 4f)]
        [TestCase(4f, 4f)]
        [TestCase(8f, 4f)]
        public void TestQuantizeUpSelectsDiscreteBuckets(float screenScale, float expected)
        {
            Assert.That(GlyphRasterLod.QuantizeUp(screenScale), Is.EqualTo(expected));
        }

        [Test]
        public void TestRasterResolutionIsCapped()
        {
            Assert.That(GlyphRasterLod.GetRasterResolution(100, 4), Is.EqualTo(400));
            Assert.That(GlyphRasterLod.GetRasterResolution(100, 8), Is.EqualTo(400));
            Assert.That(GlyphRasterLod.GetRasterResolution(200, 4), Is.EqualTo(400));
        }

        [Test]
        public void TestTrackerIgnoresPerFrameScaleAnimation()
        {
            var tracker = new GlyphRasterLod.Tracker();
            float scale = 1f;

            for (int i = 0; i < 40; i++)
            {
                scale += 0.075f;
                Assert.That(tracker.Update(scale), Is.False);
            }

            Assert.That(tracker.CommitCount, Is.Zero);
            Assert.That(tracker.CommittedScale, Is.EqualTo(1f));
        }

        [Test]
        public void TestTrackerCommitsAfterScaleSettles()
        {
            var tracker = new GlyphRasterLod.Tracker();

            Assert.That(tracker.Update(1f), Is.False);

            for (int i = 0; i < GlyphRasterLod.STABLE_FRAMES_REQUIRED + 1; i++)
                tracker.Update(3.5f);

            Assert.That(tracker.CommitCount, Is.EqualTo(1));
            Assert.That(tracker.CommittedScale, Is.EqualTo(4f));
        }

        [Test]
        public void TestOversizedLodCoverageExceedsHalfAtlasPage()
        {
            const int half_page = GlyphTexturePool.DEFAULT_PAGE_SIZE / 2;

            Assert.That(FontStore.ExceedsLodAtlasHalfPage(half_page, half_page), Is.False);
            Assert.That(FontStore.ExceedsLodAtlasHalfPage(half_page + 1, 1), Is.True);
            Assert.That(FontStore.ExceedsLodAtlasHalfPage(1, half_page + 1), Is.True);
        }
    }
}
