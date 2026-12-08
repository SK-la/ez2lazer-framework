// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Graphics.OpenGL;
using osu.Framework.Graphics.OpenGL.Shaders;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Veldrid.Shaders;
using osu.Framework.IO.Stores;
using Veldrid.SPIRV;

namespace osu.Framework.Tests.Shaders
{
    public class TestShaderLoading
    {
        [Test]
        public void TestFetchNonExistentShader()
        {
            var manager = new ShaderManager(new TestGLRenderer(), new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), @"Resources/Shaders"));

            // fetch non-existent shader throws an arbitrary exception type.
            // not sure this is the best way to have things (other stores return null instead), but is what it is for now so let's ensure we don't change behaviour.
            Assert.That(() => manager.Load("unknown", "unknown"), Throws.Exception.TypeOf<FileNotFoundException>());
        }

        [Test]
        public void TestFetchExistentShader()
        {
            IShader lookup1;

            var manager = new ShaderManager(new TestGLRenderer(), new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), @"Resources/Shaders"));

            // fetch existent shader.
            Assert.That(lookup1 = manager.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE), Is.Not.Null);

            // ensure cached
            Assert.That(manager.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE), Is.SameAs(lookup1));

            Assert.That(manager.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.COLORIZE), Is.Not.Null);
        }

        [Test]
        public void TestLegacyVertexShaderCanSatisfyNewFragmentInputs()
        {
            const string vertex_shader = """
                                       #version 450
                                       void __internal_real_main()
                                       {
                                           gl_Position = vec4(0.0);
                                       }

                                       void main()
                                       {
                                           __internal_real_main();
                                       }
                                       """;
            const string fragment_shader = """
                                         #version 450
                                         layout(location = 5) in mediump float v_UseVertexMask;
                                         layout(location = 6) in highp vec4 v_MaskingRect;
                                         layout(location = 7) in highp vec4 v_MaskParameters;
                                         layout(location = 0) out vec4 o_Colour;

                                         void main()
                                         {
                                             o_Colour = vec4(v_UseVertexMask) + v_MaskingRect + v_MaskParameters;
                                         }
                                         """;

            List<VeldridShaderAttribute> inputs = new List<VeldridShaderAttribute>
            {
                new VeldridShaderAttribute(5, "mediump float"),
                new VeldridShaderAttribute(6, "highp vec4"),
                new VeldridShaderAttribute(7, "highp vec4")
            };

            (string compatibleVertexShader, List<VeldridShaderAttribute> outputs) = VeldridShaderPart.AddDefaultOutputs(vertex_shader, Array.Empty<VeldridShaderAttribute>(), inputs);

            Assert.That(outputs, Is.EqualTo(inputs));
            Assert.That(compatibleVertexShader, Does.Contain("__default_output_5 = 0.0;"));
            Assert.That(compatibleVertexShader, Does.Contain("__default_output_6 = vec4(0.0);"));
            Assert.That(compatibleVertexShader, Does.Contain("__default_output_7 = vec4(0.0);"));

            Assert.DoesNotThrow(() => new ShaderCompilationStore().CompileVertexFragment(compatibleVertexShader, fragment_shader, CrossCompileTarget.MSL));
        }

        private class TestGLRenderer : GLRenderer
        {
            protected override IShader CreateShader(string name, IShaderPart[] parts, ShaderCompilationStore compilationStore)
                => new TestGLShader(this, name, parts.Cast<GLShaderPart>().ToArray(), compilationStore);

            private class TestGLShader : GLShader
            {
                internal TestGLShader(GLRenderer renderer, string name, GLShaderPart[] parts, ShaderCompilationStore compilationStore)
                    : base(renderer, name, parts, compilationStore)
                {
                }

                private protected override int CreateProgram() => 1337;

                private protected override bool CompileInternal() => true;

                public override void BindUniformBlock(string blockName, IUniformBuffer buffer)
                {
                }

                private protected override string GetProgramLog() => string.Empty;

                private protected override void DeleteProgram(int id)
                {
                }
            }
        }
    }
}
