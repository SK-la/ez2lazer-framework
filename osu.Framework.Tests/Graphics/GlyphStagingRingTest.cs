// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using NUnit.Framework;
using osu.Framework.Graphics.Veldrid;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    public class GlyphStagingRingTest
    {
        [Test]
        public void TestCompletedTextureIsReused()
        {
            var textures = new[]
            {
                new VeldridGlyphStagingRing.StagingTextureState(1, 32, 32, 1),
            };

            Assert.That(VeldridGlyphStagingRing.FindReusableIndex(textures, completed: 1, 32, 32, 1), Is.EqualTo(0));
        }

        [Test]
        public void TestInFlightTextureIsNotReusedWhenAnotherCompletedTextureFits()
        {
            var textures = new[]
            {
                new VeldridGlyphStagingRing.StagingTextureState(4, 64, 64, 1),
                new VeldridGlyphStagingRing.StagingTextureState(2, 32, 32, 1),
            };

            Assert.That(VeldridGlyphStagingRing.FindReusableIndex(textures, completed: 2, 16, 16, 1), Is.EqualTo(1));
        }

        [Test]
        public void TestNoReusableTextureWhenEveryCopyIsInFlight()
        {
            var textures = new VeldridGlyphStagingRing.StagingTextureState[VeldridGlyphStagingRing.max_textures];

            for (int i = 0; i < textures.Length; i++)
                textures[i] = new VeldridGlyphStagingRing.StagingTextureState(5, 32, 32, 1);

            Assert.That(VeldridGlyphStagingRing.FindReusableIndex(textures, completed: 4, 32, 32, 1), Is.EqualTo(-1));
            Assert.That(textures.Length, Is.EqualTo(VeldridGlyphStagingRing.max_textures));
        }

        [Test]
        public void TestCompletedSurplusIsTrimmedAndInFlightSurplusIsKept()
        {
            ulong[] executions = { 1, 1, 1, 1, 1, 1, 1, 1, 2, 9 };

            Assert.That(VeldridGlyphStagingRing.TrimCompletedCount(executions, completed: 3), Is.EqualTo(9));
            Assert.That(VeldridGlyphStagingRing.TrimCompletedCount(executions, completed: 9), Is.EqualTo(VeldridGlyphStagingRing.retained_textures));
        }
    }
}
