// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Linq;
using NUnit.Framework;
using osu.Framework.Graphics.OpenGL;
using osu.Framework.Graphics.OpenGL.Shaders;
using osu.Framework.Graphics.Shaders;
using osu.Framework.IO.Stores;
using osuTK.Graphics.ES30;
using Veldrid.SPIRV;

namespace osu.Framework.Tests.Shaders
{
    [TestFixture]
    public class TextureResamplingShaderTest
    {
        [Test]
        public void TestCompileResamplingShaders(
            [Values(FragmentShaderDescriptor.TEXTURE_BICUBIC, FragmentShaderDescriptor.TEXTURE_LANCZOS2,
                FragmentShaderDescriptor.VIDEO_BICUBIC, FragmentShaderDescriptor.VIDEO_LANCZOS2)]
            string fragment,
            [Values(CrossCompileTarget.GLSL, CrossCompileTarget.ESSL, CrossCompileTarget.HLSL, CrossCompileTarget.MSL)]
            CrossCompileTarget target)
        {
            using var store = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders");
            var renderer = new GLRenderer();
            using var manager = new ShaderManager(renderer, store);
            using var vertexPart = new GLShaderPart(renderer, "Texture2D", store.Get("sh_Texture2D.vs"), ShaderType.VertexShader, manager);
            using var fragmentPart = new GLShaderPart(renderer, fragment, store.Get($"sh_{fragment}.fs"), ShaderType.FragmentShader, manager);
            var compilationStore = new ShaderCompilationStore();
            var result = compilationStore.CompileVertexFragment(vertexPart.GetRawText(), fragmentPart.GetRawText(), target);

            Assert.Multiple(() =>
            {
                Assert.That(result.VertexBytes, Is.Not.Empty);
                Assert.That(result.FragmentBytes, Is.Not.Empty);
                Assert.That(result.FragmentText, Does.Contain("texelFetch").Or.Contain("textureLod").Or.Contain("sample"));
            });

            if (target == CrossCompileTarget.HLSL && System.OperatingSystem.IsWindows())
                Assert.That(compilationStore.CompileHlslBytecode(result.FragmentText, "main", "ps_5_0"), Is.Not.Empty);

            Assert.That(result.Reflection.ResourceLayouts.SelectMany(l => l.Elements).Any(), Is.True);
        }
    }
}
