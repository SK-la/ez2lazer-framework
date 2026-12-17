// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Audio.Host;

namespace osu.Framework.Tests.Audio
{
    [TestFixture]
    public class LinuxHostAudioFormatQueryTest
    {
        [TestCase(3, 16)]
        [TestCase(5, 24)]
        [TestCase(7, 24)]
        [TestCase(9, 24)]
        [TestCase(11, 24)]
        public void TestReadSampleSpec(int format, int expectedBits)
        {
            withSinkInfo(format, 48000, info =>
            {
                Assert.That(LinuxHostAudioFormatQuery.TryReadSampleSpec(info, out int rate, out int bits), Is.True);
                Assert.That(rate, Is.EqualTo(48000));
                Assert.That(bits, Is.EqualTo(expectedBits));
            });
        }

        [TestCase(-1, 48000)]
        [TestCase(0, 48000)]
        [TestCase(3, 0)]
        [TestCase(3, -1)]
        public void TestInvalidSampleSpec(int format, int sampleRate)
        {
            withSinkInfo(format, sampleRate, info =>
            {
                Assert.That(LinuxHostAudioFormatQuery.TryReadSampleSpec(info, out _, out _), Is.False);
            });
        }

        [Test]
        public void TestNullSinkInfo()
        {
            Assert.That(LinuxHostAudioFormatQuery.TryReadSampleSpec(IntPtr.Zero, out int rate, out int bits), Is.False);
            Assert.That(rate, Is.Zero);
            Assert.That(bits, Is.Zero);
        }

        [Test]
        [Platform(Include = "Linux")]
        public async Task TestQueryDefaultPlaybackFormat()
        {
            var format = await Task.Run(LinuxHostAudioFormatQuery.TryGetDefaultPlaybackFormat).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            if (format.HasValue)
            {
                Assert.That(format.Value.sampleRate, Is.GreaterThan(0));
                Assert.That(format.Value.bitDepth, Is.AnyOf(16, 24));
            }
        }

        private static void withSinkInfo(int format, int sampleRate, Action<IntPtr> action)
        {
            int sampleSpecOffset = IntPtr.Size == 8 ? 24 : 12;
            IntPtr info = Marshal.AllocHGlobal(sampleSpecOffset + 16);

            try
            {
                Marshal.Copy(new byte[sampleSpecOffset + 16], 0, info, sampleSpecOffset + 16);
                Marshal.WriteInt32(info, sampleSpecOffset, format);
                Marshal.WriteInt32(info, sampleSpecOffset + 4, sampleRate);
                Marshal.WriteByte(info, sampleSpecOffset + 8, 2);
                action(info);
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
        }
    }
}
