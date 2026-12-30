// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Rendering.Dummy;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    public class BufferedDrawNodeSharedDataTest
    {
        [Test]
        public void TestMainBufferTextureDoesNotCreateBuffer()
        {
            var sharedData = new BufferedDrawNodeSharedData();
            sharedData.Initialise(new DummyRenderer());

            Assert.That(sharedData.MainBufferTexture, Is.Null);
        }
    }
}
