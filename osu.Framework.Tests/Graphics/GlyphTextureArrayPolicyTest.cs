// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using NUnit.Framework;
using osu.Framework.Configuration;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Textures;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    public class GlyphTextureArrayPolicyTest
    {
        [Test]
        public void RgbGlyphModeNeverUsesSharedPool()
        {
            var renderer = new DummyRenderer();
            Assert.That(GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.RGBAGlyph), Is.False);
        }

        [Test]
        public void RendererWithoutArraySupportNeverUsesSharedPool()
        {
            var renderer = new DummyRenderer();
            Assert.That(GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph), Is.False);
            Assert.That(GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.Automatic), Is.False);
        }
    }
}
