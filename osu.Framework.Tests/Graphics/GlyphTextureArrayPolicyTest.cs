// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using NUnit.Framework;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;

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

        [Test]
        public void ExplicitR8ModeThrowsWhenRendererDoesNotSupportGlyphArrays()
        {
            using var fontStore = new FontStore(new DummyRenderer(), useAtlas: false);
            fontStore.SetGlyphRenderingMode(new Bindable<GlyphRenderingMode>(GlyphRenderingMode.R8Glyph));

            try
            {
                _ = fontStore.UsesGlyphTextureArray;
                Assert.Fail("Expected NotSupportedException.");
            }
            catch (NotSupportedException)
            {
            }
        }
    }
}
