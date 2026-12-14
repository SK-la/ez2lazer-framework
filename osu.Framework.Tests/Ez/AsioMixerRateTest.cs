// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Audio.Asio;

namespace osu.Framework.Tests.Ez
{
    [TestFixture]
    public class AsioMixerRateTest
    {
        [Test]
        public void SupportedRequestIsWhatGetsPlayed()
        {
            double rate = EzAsioDeviceManager.ChooseMixerRate(96000, 48000, true);

            Assert.That(rate, Is.EqualTo(96000));
        }

        [Test]
        public void UnsupportedRequestStaysOnTheDeviceRate()
        {
            double rate = EzAsioDeviceManager.ChooseMixerRate(192000, 48000, false);

            Assert.That(rate, Is.EqualTo(48000));
        }
    }
}
