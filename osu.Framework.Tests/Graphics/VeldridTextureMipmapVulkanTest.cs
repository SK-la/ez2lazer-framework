// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;
using NUnit.Framework;
using osu.Framework.Development;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Veldrid;
using osu.Framework.Graphics.Veldrid.Textures;
using osu.Framework.IO.Stores;
using osuTK;
using osuTK.Graphics;
using Veldrid;
using FrameworkTexture = osu.Framework.Graphics.Textures.Texture;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridTextureMipmapVulkanTest
    {
        private const int texture_size = 64;

        [Test]
        [Explicit("Requires a Vulkan-capable graphics device.")]
        public void TestUploadedTextureGeneratesReadableMipmaps()
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new VeldridRenderer();
            FrameworkTexture? texture = null;

            try
            {
                renderer.InitialiseOffline(texture_size, texture_size, depth: false, backend: GraphicsBackend.Vulkan, debug: false);

                Assert.That(renderer.Device.BackendType, Is.EqualTo(GraphicsBackend.Vulkan));

                texture = renderer.CreateTexture(texture_size, texture_size, manualMipmaps: false, filteringMode: TextureFilteringMode.Linear, wrapModeS: WrapMode.None, wrapModeT: WrapMode.None, initialisationColour: null);

                using var shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader shader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);

                uploadAndVerify(renderer, texture, shader, new Rgba32(32, 96, 160));
                uploadAndVerify(renderer, texture, shader, new Rgba32(192, 64, 24));
            }
            finally
            {
                if (texture?.NativeTexture is VeldridTexture nativeTexture)
                    nativeTexture.Dispose();

                if (renderer.IsInitialised)
                {
                    ((IRenderer)renderer).DefaultQuadBatch.Dispose();

                    if (renderer.WhitePixel.NativeTexture is VeldridTexture whitePixel)
                        whitePixel.Dispose();

                    renderer.DisposeOffline();
                }

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        private static void uploadAndVerify(VeldridRenderer renderer, FrameworkTexture texture, IShader shader, Rgba32 colour)
        {
            renderer.BeginFrame(new Vector2(texture_size));

            try
            {
                renderer.Clear(new ClearInfo(Color4.Black));
                shader.Bind();
                renderer.DrawQuad(renderer.WhitePixel, new Quad(0, 0, texture_size, texture_size), ColourInfo.SingleColour(Color4.White));
                shader.Unbind();

                renderer.ResetTextureUploadBudget();
                texture.SetData(new TextureUpload(new RgbaImage(texture_size, texture_size, colour)));
                Assert.That(renderer.BindTexture(texture, 0, WrapMode.None, WrapMode.None), Is.True);
                Assert.That(((VeldridTexture)texture.NativeTexture).GetResourceList(), Is.Not.Empty);
            }
            finally
            {
                renderer.FinishFrame();
            }

            renderer.WaitForGpu();

            var source = ((VeldridTexture)texture.NativeTexture).GetResourceList()[0].Texture;
            Assert.That(source.MipLevels, Is.EqualTo(7));

            using CommandList commands = renderer.Device.ResourceFactory.CreateCommandList();

            for (uint mipLevel = 0; mipLevel < source.MipLevels; mipLevel++)
            {
                uint width = (uint)Math.Max(1, texture_size >> (int)mipLevel);
                uint height = (uint)Math.Max(1, texture_size >> (int)mipLevel);
                using Veldrid.Texture staging = renderer.Factory.CreateTexture(TextureDescription.Texture2D(
                    width,
                    height,
                    1,
                    1,
                    PixelFormat.R8G8B8A8UNorm,
                    TextureUsage.Staging));

                commands.Begin();
                commands.CopyTexture(source, 0, 0, 0, mipLevel, 0, staging, 0, 0, 0, 0, 0, width, height, 1, 1);
                commands.End();
                renderer.Device.SubmitCommands(commands);
                renderer.Device.WaitForIdle();

                MappedResource mapped = renderer.Device.Map(staging, MapMode.Read);

                try
                {
                    int maxChannelDelta = 0;

                    for (int y = 0; y < height; y++)
                    {
                        for (int x = 0; x < width; x++)
                        {
                            int pixelOffset = checked(y * (int)mapped.RowPitch + x * 4);
                            maxChannelDelta = Math.Max(maxChannelDelta, Math.Abs(Marshal.ReadByte(mapped.Data, pixelOffset) - colour.R));
                            maxChannelDelta = Math.Max(maxChannelDelta, Math.Abs(Marshal.ReadByte(mapped.Data, pixelOffset + 1) - colour.G));
                            maxChannelDelta = Math.Max(maxChannelDelta, Math.Abs(Marshal.ReadByte(mapped.Data, pixelOffset + 2) - colour.B));
                            maxChannelDelta = Math.Max(maxChannelDelta, Math.Abs(Marshal.ReadByte(mapped.Data, pixelOffset + 3) - colour.A));
                        }
                    }

                    Assert.That(maxChannelDelta, Is.LessThanOrEqualTo(1), $"Mip level {mipLevel} differed from the uploaded colour.");
                }
                finally
                {
                    renderer.Device.Unmap(staging);
                }
            }
        }
    }
}
