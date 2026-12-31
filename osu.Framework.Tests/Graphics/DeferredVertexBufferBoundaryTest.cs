// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using NUnit.Framework;
using osu.Framework.Development;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Deferred;
using osu.Framework.Graphics.Rendering.Deferred.Allocation;
using osu.Framework.Graphics.Rendering.Deferred.Events;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Veldrid.Buffers;
using osu.Framework.IO.Stores;
using osuTK;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class DeferredVertexBufferBoundaryTest
    {
        [Test]
        public void GlyphQuadsThatFillTheBufferExactlyStayWithTheirDraw()
        {
            int stride = Marshal.SizeOf<GlyphArrayVertex2D>();
            int primitiveBytes = stride * 4;

            Assert.That(stride, Is.EqualTo(64));
            Assert.That(VertexManager.BUFFER_SIZE % primitiveBytes, Is.EqualTo(0));

            assertWriteAndDrawAgree(new[]
            {
                new PrimitiveSpec(stride, 4, VertexManager.BUFFER_SIZE / primitiveBytes + 3),
            });
        }

        [Test]
        public void MixedGlyphAndTexturedQuadsStayAlignedAcrossTheBufferBoundary()
        {
            int glyphStride = Marshal.SizeOf<GlyphArrayVertex2D>();
            int texturedStride = Marshal.SizeOf<TexturedVertex2D>();
            int glyphBytes = glyphStride * 4;

            Assert.That(texturedStride, Is.EqualTo(132));

            int glyphQuads = (VertexManager.BUFFER_SIZE / glyphBytes) - 1;

            assertWriteAndDrawAgree(new[]
            {
                new PrimitiveSpec(glyphStride, 4, glyphQuads),
                new PrimitiveSpec(texturedStride, 4, 8),
                new PrimitiveSpec(glyphStride, 4, 4),
            });
        }

        [Test]
        public void ExactTexturedFillAfterMixedAlignmentStaysWithItsDraw()
        {
            int glyphStride = Marshal.SizeOf<GlyphArrayVertex2D>();
            int texturedStride = Marshal.SizeOf<TexturedVertex2D>();
            int texturedBytes = texturedStride * 4;

            var writes = new List<PrimitiveSpec>
            {
                new PrimitiveSpec(glyphStride, 4, 3),
            };

            var cursor = new Cursor();
            replayWrites(cursor, writes);

            int guard = 0;

            while (true)
            {
                int buffer = cursor.Buffer;
                int index = cursor.Index;
                VertexManager.BeginPrimitive(ref buffer, ref index, texturedStride, texturedBytes);

                if (buffer != cursor.Buffer)
                    break;

                writes.Add(new PrimitiveSpec(texturedStride, 4, 1));
                cursor.Buffer = buffer;
                cursor.Index = index + texturedBytes;

                if (++guard > VertexManager.BUFFER_SIZE / texturedBytes + 2)
                    Assert.Fail("Textured fill did not reach the buffer boundary.");
            }

            writes.Add(new PrimitiveSpec(texturedStride, 4, 2));
            assertWriteAndDrawAgree(writes);
        }

        [Test]
        public void VertexManagerWriteAndDrawCursorsMatchAcrossAnExactGlyphFill()
        {
            runWithDeferredRenderer(renderer =>
            {
                renderer.BeginFrame(new Vector2(64));

                using var shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader shader = shaders.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
                bindPipelineShader(renderer, shader);

                int stride = Marshal.SizeOf<GlyphArrayVertex2D>();
                int primitiveBytes = stride * 4;
                int fillCount = VertexManager.BUFFER_SIZE / primitiveBytes;
                var quad = new GlyphArrayVertex2D[4];

                for (int i = 0; i < fillCount + 2; i++)
                    renderer.Context.VertexManager.Write<GlyphArrayVertex2D>(renderer.Context.AllocateRegion(quad));

                Assert.That(renderer.Context.VertexManager.CurrentWriteBuffer, Is.EqualTo(1));
                Assert.That(renderer.Context.VertexManager.CurrentWriteIndex, Is.EqualTo(primitiveBytes * 2));

                renderer.Context.VertexManager.Commit();
                renderer.Context.VertexManager.Draw<GlyphArrayVertex2D>((fillCount + 2) * 4, PrimitiveTopology.Triangles, VeldridIndexLayout.Quad, 4);

                Assert.That(renderer.Context.VertexManager.CurrentDrawBuffer, Is.EqualTo(renderer.Context.VertexManager.CurrentWriteBuffer));
                Assert.That(renderer.Context.VertexManager.CurrentDrawIndex, Is.EqualTo(renderer.Context.VertexManager.CurrentWriteIndex));

                renderer.FinishFrame();
            });
        }

        [Test]
        public void VertexManagerWriteAndDrawCursorsMatchAcrossMixedGlyphAndTexturedQuads()
        {
            runWithDeferredRenderer(renderer =>
            {
                renderer.BeginFrame(new Vector2(64));

                using var shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader glyphShader = shaders.Load(VertexShaderDescriptor.GLYPH_TEXTURE_ARRAY, FragmentShaderDescriptor.GLYPH_TEXTURE_ARRAY);
                IShader textureShader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);

                int glyphStride = Marshal.SizeOf<GlyphArrayVertex2D>();
                int texturedStride = Marshal.SizeOf<TexturedVertex2D>();
                int glyphQuads = (VertexManager.BUFFER_SIZE / (glyphStride * 4)) - 1;
                var glyphQuad = new GlyphArrayVertex2D[4];
                var texturedQuad = new[]
                {
                    new TexturedVertex2D(renderer),
                    new TexturedVertex2D(renderer),
                    new TexturedVertex2D(renderer),
                    new TexturedVertex2D(renderer),
                };

                var expected = new Cursor();

                for (int i = 0; i < glyphQuads; i++)
                {
                    renderer.Context.VertexManager.Write<GlyphArrayVertex2D>(renderer.Context.AllocateRegion(glyphQuad));
                    advance(expected, glyphStride, glyphStride * 4);
                }

                for (int i = 0; i < 8; i++)
                {
                    renderer.Context.VertexManager.Write<TexturedVertex2D>(renderer.Context.AllocateRegion(texturedQuad));
                    advance(expected, texturedStride, texturedStride * 4);
                }

                for (int i = 0; i < 4; i++)
                {
                    renderer.Context.VertexManager.Write<GlyphArrayVertex2D>(renderer.Context.AllocateRegion(glyphQuad));
                    advance(expected, glyphStride, glyphStride * 4);
                }

                Assert.That(renderer.Context.VertexManager.CurrentWriteBuffer, Is.EqualTo(expected.Buffer));
                Assert.That(renderer.Context.VertexManager.CurrentWriteIndex, Is.EqualTo(expected.Index));

                renderer.Context.VertexManager.Commit();

                bindPipelineShader(renderer, glyphShader);
                renderer.Context.VertexManager.Draw<GlyphArrayVertex2D>(glyphQuads * 4, PrimitiveTopology.Triangles, VeldridIndexLayout.Quad, 4);
                bindPipelineShader(renderer, textureShader);
                renderer.Context.VertexManager.Draw<TexturedVertex2D>(8 * 4, PrimitiveTopology.Triangles, VeldridIndexLayout.Quad, 4);
                bindPipelineShader(renderer, glyphShader);
                renderer.Context.VertexManager.Draw<GlyphArrayVertex2D>(4 * 4, PrimitiveTopology.Triangles, VeldridIndexLayout.Quad, 4);

                Assert.That(renderer.Context.VertexManager.CurrentDrawBuffer, Is.EqualTo(renderer.Context.VertexManager.CurrentWriteBuffer));
                Assert.That(renderer.Context.VertexManager.CurrentDrawIndex, Is.EqualTo(renderer.Context.VertexManager.CurrentWriteIndex));

                renderer.FinishFrame();
            });
        }

        [Test]
        public void LinearLineDrawsPastIndexCapacityStayOnCompletePrimitives()
        {
            runWithDeferredRenderer(renderer =>
            {
                renderer.BeginFrame(new Vector2(64));

                using var shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader shader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
                bindPipelineShader(renderer, shader);

                const int line_count = 32769;
                var line = new Vertex2D[2];
                int stride = Marshal.SizeOf<Vertex2D>();

                for (int i = 0; i < line_count; i++)
                    renderer.Context.VertexManager.Write<Vertex2D>(renderer.Context.AllocateRegion(line));

                renderer.Context.VertexManager.Commit();
                renderer.Context.VertexManager.Draw<Vertex2D>(line_count * 2, PrimitiveTopology.Lines, VeldridIndexLayout.Linear, 2);

                Assert.That(renderer.Context.VertexManager.CurrentDrawBuffer, Is.EqualTo(renderer.Context.VertexManager.CurrentWriteBuffer));
                Assert.That(renderer.Context.VertexManager.CurrentDrawIndex, Is.EqualTo(renderer.Context.VertexManager.CurrentWriteIndex));
                Assert.That(renderer.Context.VertexManager.CurrentDrawIndex, Is.EqualTo(line_count * 2 * stride));

                renderer.FinishFrame();
            });
        }

        [Test]
        public void BatchesOfTheSameVertexTypeAssemblePrimitivesIndependently()
        {
            runWithDeferredRenderer(renderer =>
            {
                renderer.Context.NewFrame();

                var first = new DeferredVertexBatch<Vertex2D>(renderer, PrimitiveTopology.Triangles, VeldridIndexLayout.Quad);
                var second = new DeferredVertexBatch<Vertex2D>(renderer, PrimitiveTopology.Triangles, VeldridIndexLayout.Quad);

                ((IVertexBatch<Vertex2D>)first).Add(new Vertex2D());
                ((IVertexBatch<Vertex2D>)first).Add(new Vertex2D());
                ((IVertexBatch<Vertex2D>)second).Add(new Vertex2D());
                ((IVertexBatch<Vertex2D>)second).Add(new Vertex2D());

                Assert.That(countEvents(renderer, RenderEventType.AddPrimitiveToBatch), Is.EqualTo(0));

                ((IVertexBatch<Vertex2D>)second).Add(new Vertex2D());
                ((IVertexBatch<Vertex2D>)second).Add(new Vertex2D());

                Assert.That(countEvents(renderer, RenderEventType.AddPrimitiveToBatch), Is.EqualTo(1));
                Assert.That(((IVertexBatch)first).Draw(), Is.EqualTo(0));
            });
        }

        [Test]
        public void DrawFlushesOnlyVerticesAlreadyWrittenAsCompletePrimitives()
        {
            runWithDeferredRenderer(renderer =>
            {
                renderer.BeginFrame(new Vector2(64));

                using var shaders = new ShaderManager(renderer, new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), "Resources/Shaders"));
                IShader shader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
                shader.Bind();

                var batch = new DeferredVertexBatch<TexturedVertex2D>(renderer, PrimitiveTopology.Triangles, VeldridIndexLayout.Quad);
                var vertex = new TexturedVertex2D(renderer);

                for (int i = 0; i < 4; i++)
                    ((IVertexBatch<TexturedVertex2D>)batch).Add(vertex);

                ((IVertexBatch<TexturedVertex2D>)batch).Add(vertex);
                ((IVertexBatch<TexturedVertex2D>)batch).Add(vertex);

                Assert.That(countEvents(renderer, RenderEventType.AddPrimitiveToBatch), Is.EqualTo(1));
                Assert.That(((IVertexBatch)batch).Draw(), Is.EqualTo(4));

                FlushEvent flush = lastFlush(renderer);
                Assert.That(flush.VertexCount, Is.EqualTo(4));

                renderer.FinishFrame();
            });
        }

        private static void assertWriteAndDrawAgree(IReadOnlyList<PrimitiveSpec> primitives)
        {
            var writes = new List<SpanRecord>();
            var draws = new List<SpanRecord>();
            var writeCursor = new Cursor();
            var drawCursor = new Cursor();

            foreach (PrimitiveSpec primitive in primitives)
            {
                int primitiveBytes = primitive.Stride * primitive.VertexCount;

                for (int i = 0; i < primitive.Count; i++)
                {
                    VertexManager.BeginPrimitive(ref writeCursor.Buffer, ref writeCursor.Index, primitive.Stride, primitiveBytes);
                    writes.Add(new SpanRecord(writeCursor.Buffer, writeCursor.Index, primitiveBytes));
                    Assert.That(writeCursor.Index % primitive.Stride, Is.EqualTo(0));
                    Assert.That(writeCursor.Index + primitiveBytes, Is.LessThanOrEqualTo(VertexManager.BUFFER_SIZE));
                    writeCursor.Index += primitiveBytes;
                }

                int remaining = primitive.Count * primitive.VertexCount;

                while (remaining > 0)
                {
                    VertexManager.BeginPrimitive(ref drawCursor.Buffer, ref drawCursor.Index, primitive.Stride, primitiveBytes);
                    Assert.That(drawCursor.Index % primitive.Stride, Is.EqualTo(0));

                    int maxPrimitives = (VertexManager.BUFFER_SIZE - drawCursor.Index) / primitiveBytes;
                    int verticesToDraw = Math.Min(maxPrimitives * primitive.VertexCount, remaining);

                    Assert.That(verticesToDraw, Is.GreaterThan(0));
                    Assert.That(verticesToDraw % primitive.VertexCount, Is.EqualTo(0));

                    draws.Add(new SpanRecord(drawCursor.Buffer, drawCursor.Index, verticesToDraw * primitive.Stride));
                    drawCursor.Index += verticesToDraw * primitive.Stride;
                    remaining -= verticesToDraw;
                }
            }

            Assert.That(drawCursor.Buffer, Is.EqualTo(writeCursor.Buffer));
            Assert.That(drawCursor.Index, Is.EqualTo(writeCursor.Index));
            Assert.That(cover(draws), Is.EqualTo(cover(writes)));
        }

        private static void replayWrites(Cursor cursor, IReadOnlyList<PrimitiveSpec> primitives)
        {
            foreach (PrimitiveSpec primitive in primitives)
            {
                int primitiveBytes = primitive.Stride * primitive.VertexCount;

                for (int i = 0; i < primitive.Count; i++)
                    advance(cursor, primitive.Stride, primitiveBytes);
            }
        }

        private static void advance(Cursor cursor, int stride, int primitiveBytes)
        {
            VertexManager.BeginPrimitive(ref cursor.Buffer, ref cursor.Index, stride, primitiveBytes);
            cursor.Index += primitiveBytes;
        }

        private static List<SpanRecord> cover(List<SpanRecord> spans)
        {
            var merged = new List<SpanRecord>();

            foreach (SpanRecord span in spans)
            {
                if (merged.Count > 0)
                {
                    SpanRecord last = merged[^1];

                    if (last.Buffer == span.Buffer && last.Offset + last.Length == span.Offset)
                    {
                        merged[^1] = last with { Length = last.Length + span.Length };
                        continue;
                    }
                }

                merged.Add(span);
            }

            return merged;
        }

        private static int countEvents(DeferredRenderer renderer, RenderEventType type)
        {
            int count = 0;

            foreach (RenderEvent renderEvent in renderer.Context.RenderEvents)
            {
                if (renderEvent.Type == type)
                    count++;
            }

            return count;
        }

        private static FlushEvent lastFlush(DeferredRenderer renderer)
        {
            for (int i = renderer.Context.RenderEvents.Count - 1; i >= 0; i--)
            {
                if (renderer.Context.RenderEvents[i].Type == RenderEventType.Flush)
                    return (FlushEvent)renderer.Context.RenderEvents[i];
            }

            Assert.Fail("No flush event was recorded.");
            return default;
        }

        private static void bindPipelineShader(DeferredRenderer renderer, IShader shader)
        {
            // Deferred Bind only records an event. Direct VertexManager.Draw needs the pipeline shader now.
            shader.Bind();
            renderer.Graphics.SetShader(((DeferredShader)shader).Resource);
        }

        private static void runWithDeferredRenderer(Action<DeferredRenderer> testBody)
        {
            bool wasDrawThread = ThreadSafety.IsDrawThread;
            ThreadSafety.IsDrawThread = true;

            var renderer = new DeferredRenderer();

            try
            {
                try
                {
                    renderer.InitialiseOffline(64, 64);
                }
                catch (Exception exception)
                {
                    Assert.Ignore($"No offline graphics device is available: {exception.Message}");
                    return;
                }

                testBody(renderer);
            }
            finally
            {
                if (renderer.IsInitialised)
                    renderer.DisposeOffline();

                ThreadSafety.IsDrawThread = wasDrawThread;
            }
        }

        private readonly record struct PrimitiveSpec(int Stride, int VertexCount, int Count);

        private readonly record struct SpanRecord(int Buffer, int Offset, int Length);

        private sealed class Cursor
        {
            public int Buffer;
            public int Index;
        }
    }
}
