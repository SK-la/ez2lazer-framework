// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Linq;
using NUnit.Framework;
using osu.Framework.Audio;

namespace osu.Framework.Tests.Audio
{
    [TestFixture]
    public class AudioOutputCapabilityBuilderTest
    {
        [Test]
        public void SharedPeriodsBelowDefaultStaySelectable()
        {
            var caps = AudioOutputCapabilityBuilder.FromSharedEnginePeriods(48000, 480, 48, 144, 960, true);

            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(480));
            Assert.That(caps.LowLatencyAvailable, Is.True);
            Assert.That(caps.CanSetSampleRate, Is.False);
            Assert.That(caps.LowLatencyBuffers.Select(b => b.Frames), Does.Contain(144));
            Assert.That(caps.LowLatencyBuffers.All(b => b.Frames < 480));
            Assert.That(caps.TrySelectBuffer(144, out var selected), Is.True);
            Assert.That(selected.Frames, Is.EqualTo(144));
            Assert.That(caps.TrySelectBuffer(480, out selected), Is.True);
            Assert.That(selected.IsDefault, Is.True);
            Assert.That(caps.Buffers.Select(buffer => buffer.Frames), Does.Contain(960));
        }

        [Test]
        public void SharedPeriodRoundsUpToFundamentalMultiple()
        {
            var caps = AudioOutputCapabilityBuilder.FromSharedEnginePeriods(48000, 480, 48, 130, 960, true);

            Assert.That(caps.LowLatencyBuffers[0].Frames, Is.EqualTo(144));
        }

        [Test]
        public void ZeroFundamentalKeepsOnlyEndpoints()
        {
            var caps = AudioOutputCapabilityBuilder.FromSharedEnginePeriods(48000, 480, 0, 128, 960, true);

            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(480));
            Assert.That(caps.Buffers.Select(buffer => buffer.Frames), Does.Contain(128));
            Assert.That(caps.Buffers.Select(buffer => buffer.Frames), Does.Contain(256));
            Assert.That(caps.Buffers.Select(buffer => buffer.Frames), Does.Contain(960));
        }

        [Test]
        public void InexactSharedPeriodHidesLowLatency()
        {
            var caps = AudioOutputCapabilityBuilder.FromSharedEnginePeriods(48000, 480, 48, 144, 960, false);

            Assert.That(caps.CanSetBuffer, Is.False);
            Assert.That(caps.LowLatencyAvailable, Is.False);
            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(480));
        }

        [Test]
        public void ExclusiveListsMinimumOnlyWhenShorter()
        {
            const long minimum = 3 * 10_000;
            const long standard = 10 * 10_000;
            var caps = AudioOutputCapabilityBuilder.FromExclusivePeriods(48000, standard, minimum, new[] { 44100, 48000 });

            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(480));
            Assert.That(caps.DefaultBuffer.PeriodHns, Is.EqualTo(standard));
            Assert.That(caps.LowLatencyBuffers.Select(buffer => buffer.Frames), Does.Contain(144));
            Assert.That(caps.LowLatencyBuffers.Select(buffer => buffer.Frames), Does.Contain(288));
            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(480));
            Assert.That(caps.Buffers.Select(buffer => buffer.Frames), Does.Contain(144));
            Assert.That(caps.Buffers.Select(buffer => buffer.Frames), Does.Contain(288));
            Assert.That(caps.Buffers.Select(buffer => buffer.Frames), Does.Contain(480));
            Assert.That(caps.CanSetSampleRate, Is.True);
            Assert.That(caps.TrySelectSampleRate(96000), Is.False);
            Assert.That(caps.TrySelectSampleRate(44100), Is.True);
        }

        [Test]
        public void ExclusiveHidesMinimumWhenRoundingCollides()
        {
            var caps = AudioOutputCapabilityBuilder.FromExclusivePeriods(48000, 10_000, 10_000, new[] { 48000 });

            Assert.That(caps.LowLatencyAvailable, Is.False);
            Assert.That(caps.CanSetSampleRate, Is.False);
        }

        [Test]
        public void AsioPreferredIsDefaultAndSmallerSizesAreLowLatency()
        {
            var caps = AudioOutputCapabilityBuilder.FromAsioBufferSizes(new[] { 64, 128, 256, 512 }, 256, 48000, new[] { 44100, 48000 }, true);

            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(256));
            Assert.That(caps.LowLatencyBuffers.Select(b => b.Frames), Is.EqualTo(new[] { 64, 128 }));
            Assert.That(caps.TrySelectBuffer(512, out var longer), Is.True);
            Assert.That(longer.Frames, Is.EqualTo(512));
            Assert.That(caps.Buffers.Select(buffer => buffer.Frames), Is.EqualTo(new[] { 64, 128, 256, 512 }));
            Assert.That(caps.TrySelectBuffer(0, out var untouched), Is.True);
            Assert.That(untouched.Frames, Is.EqualTo(0));
            Assert.That(caps.TrySelectBuffer(64, out var selected), Is.True);
            Assert.That(selected.Frames, Is.EqualTo(64));
        }

        [Test]
        public void ExternalAsioCannotBeSet()
        {
            var caps = AudioOutputCapabilityBuilder.FromAsioBufferSizes(new[] { 64, 128 }, 128, 48000, new[] { 48000 }, false);

            Assert.That(caps.CanSetBuffer, Is.False);
            Assert.That(caps.LowLatencyAvailable, Is.False);
            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(128));
        }

        [Test]
        public void BufferRangeKeepsCurrentSizeAndShorterPowersOfTwo()
        {
            var caps = AudioOutputCapabilityBuilder.FromBufferFrameRange(32, 512, 200, 48000, new[] { 48000, 96000 }, true);

            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(200));
            Assert.That(caps.LowLatencyBuffers.Select(b => b.Frames), Is.EqualTo(new[] { 32, 64, 128 }));
            Assert.That(caps.CanSetSampleRate, Is.True);
            Assert.That(caps.TrySelectBuffer(0, out _), Is.True);
        }

        [Test]
        public void GrantedValuesStayHiddenUntilProbed()
        {
            var unread = AudioOutputCapabilityBuilder.FromGrantedValues(256, 48000, new[] { 128, 256 }, new[] { 44100, 48000 }, false);
            var probed = AudioOutputCapabilityBuilder.FromGrantedValues(256, 48000, new[] { 128, 256, 512 }, new[] { 44100, 48000 }, true);

            Assert.That(unread.CanSetBuffer, Is.False);
            Assert.That(unread.LowLatencyAvailable, Is.False);
            Assert.That(probed.LowLatencyBuffers.Select(b => b.Frames), Is.EqualTo(new[] { 128 }));
            Assert.That(probed.CanSetSampleRate, Is.True);
            Assert.That(probed.TrySelectBuffer(512, out var longer), Is.True);
            Assert.That(longer.Frames, Is.EqualTo(512));
            Assert.That(probed.Buffers.Select(b => b.Frames), Does.Contain(128));
            Assert.That(probed.Buffers.Select(b => b.Frames), Does.Contain(512));
        }

        [Test]
        public void FixedBufferCannotBeChanged()
        {
            var caps = AudioOutputCapabilityBuilder.Fixed(48000, 10);

            Assert.That(caps.DefaultBuffer.Frames, Is.EqualTo(480));
            Assert.That(caps.CanSetBuffer, Is.False);
            Assert.That(caps.TrySelectBuffer(128, out _), Is.False);
            Assert.That(caps.TrySelectSampleRate(44100), Is.False);
            Assert.That(caps.TrySelectSampleRate(48000), Is.True);
        }

        [Test]
        public void GrantedDurationUsesHalfMillisecondTolerance()
        {
            Assert.That(AudioOutputCapabilityBuilder.GrantedDurationMatches(0.005, 0.0054), Is.True);
            Assert.That(AudioOutputCapabilityBuilder.GrantedDurationMatches(0.005, 0.006), Is.False);
        }
    }
}
