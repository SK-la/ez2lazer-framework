// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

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
            var textures = new VeldridGlyphStagingRing.StagingTextureState[VeldridGlyphStagingRing.MAX_TEXTURES];

            for (int i = 0; i < textures.Length; i++)
                textures[i] = new VeldridGlyphStagingRing.StagingTextureState(5, 32, 32, 1);

            Assert.That(VeldridGlyphStagingRing.FindReusableIndex(textures, completed: 4, 32, 32, 1), Is.EqualTo(-1));
            Assert.That(textures.Length, Is.EqualTo(VeldridGlyphStagingRing.MAX_TEXTURES));
        }

        [Test]
        public void TestCompletedSurplusIsTrimmedAndInFlightSurplusIsKept()
        {
            ulong[] executions = { 1, 1, 1, 1, 1, 1, 1, 1, 2, 9 };

            Assert.That(VeldridGlyphStagingRing.TrimCompletedCount(executions, completed: 3), Is.EqualTo(9));
            Assert.That(VeldridGlyphStagingRing.TrimCompletedCount(executions, completed: 9), Is.EqualTo(VeldridGlyphStagingRing.RETAINED_TEXTURES));
        }

        [Test]
        public void TestSubmitFenceGpuCompletionIsBackendSpecific()
        {
            Assert.That(VeldridGlyphStagingRing.SubmitFenceSignalsGpuCompletion(Veldrid.GraphicsBackend.Direct3D11), Is.False);
            Assert.That(VeldridGlyphStagingRing.SubmitFenceSignalsGpuCompletion(Veldrid.GraphicsBackend.OpenGL), Is.False);
            Assert.That(VeldridGlyphStagingRing.SubmitFenceSignalsGpuCompletion(Veldrid.GraphicsBackend.Vulkan), Is.True);
            Assert.That(VeldridGlyphStagingRing.SubmitFenceSignalsGpuCompletion(Veldrid.GraphicsBackend.Metal), Is.True);
        }

        [Test]
        public void TestImmediateSubmitFenceDoesNotRetireStagingBeforeFrameDelay()
        {
            int delay = VeldridGlyphStagingRing.StagingReuseFrameDelay(3);

            Assert.That(delay, Is.GreaterThanOrEqualTo(4));
            Assert.That(VeldridGlyphStagingRing.StagingRingSlotCount(3, submitFenceSignalsGpuCompletion: false), Is.EqualTo(delay));
            Assert.That(VeldridGlyphStagingRing.StagingRingSlotCount(3, submitFenceSignalsGpuCompletion: true), Is.EqualTo(3));

            // D3D11 signals the submit fence as soon as the command list has executed.
            const ulong last_completed = 12;
            const ulong used_frame = 10;

            Assert.That(VeldridGlyphStagingRing.CanRetire(12, used_frame, last_completed, used_frame, false, delay), Is.False);
            Assert.That(VeldridGlyphStagingRing.CanRetire(12, used_frame, last_completed, used_frame + 1, false, delay), Is.False);
            Assert.That(VeldridGlyphStagingRing.CanRetire(12, used_frame, last_completed, used_frame + (ulong)delay - 1, false, delay), Is.False);
            Assert.That(VeldridGlyphStagingRing.CanRetire(12, used_frame, last_completed, used_frame + (ulong)delay, false, delay), Is.True);
        }

        [Test]
        public void TestGpuFenceBackendStillRetiresWhenExecutionCompleted()
        {
            Assert.That(VeldridGlyphStagingRing.CanRetire(7, 3, 7, 4, true, 4), Is.True);
            Assert.That(VeldridGlyphStagingRing.CanRetire(8, 3, 7, 20, true, 4), Is.False);
        }

        [Test]
        public void TestImmediateSubmitFenceDoesNotTrimSurplusBeforeFrameDelay()
        {
            int delay = VeldridGlyphStagingRing.StagingReuseFrameDelay(3);
            ulong[] frames = { 10, 10, 10, 10, 10, 10, 10, 10, 10, 10 };

            Assert.That(VeldridGlyphStagingRing.TrimFrameDelayedCount(frames, currentFrameIndex: 10, delay), Is.EqualTo(frames.Length));
            Assert.That(VeldridGlyphStagingRing.TrimFrameDelayedCount(frames, currentFrameIndex: 10 + (ulong)delay - 1, delay), Is.EqualTo(frames.Length));
            Assert.That(VeldridGlyphStagingRing.TrimFrameDelayedCount(frames, currentFrameIndex: 10 + (ulong)delay, delay), Is.EqualTo(VeldridGlyphStagingRing.RETAINED_TEXTURES));
        }
    }
}
