// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers.Binary;
using System.IO;
using NUnit.Framework;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Textures;
using osu.Framework.Text;

namespace osu.Framework.Tests.Ez
{
    [TestFixture]
    public class CbdtPngGlyphReaderTest
    {
        [TestCase(16, 2, 5, 1, 1)]
        [TestCase(32, 3, 9, 2, 1)]
        public void TestOnlySelectedStrikeIsUsed(byte ppem, float expectedXOffset, float expectedXAdvance, int expectedWidth, int expectedHeight)
        {
            byte[] png1 = encodePng(new Rgba32(255, 0, 0), 1, 1);
            byte[] png2 = encodePng(new Rgba32(0, 0, 255), 2, 1);
            byte[] cblc = createCblc(png1.Length + 9, png2.Length + 9, 16, 16, 32, 32);
            byte[] cbdt = [.. createGlyphData(png1, 2, 5), .. createGlyphData(png2, 3, 9)];

            CbdtPngGlyphReader? reader = CbdtPngGlyphReader.TryCreate(cblc, cbdt, ppem, ppem);

            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.TryGetMetrics(7, 84, out CharacterGlyph metrics), Is.True);
            Assert.That(metrics.XOffset, Is.EqualTo(expectedXOffset));
            Assert.That(metrics.XAdvance, Is.EqualTo(expectedXAdvance));

            using TextureUpload upload = reader.TryRasterize(7)!;
            Assert.That(upload.Width, Is.EqualTo(expectedWidth));
            Assert.That(upload.Height, Is.EqualTo(expectedHeight));
        }

        [Test]
        public void TestFilteredStrikeDoesNotShiftSelectedRecord()
        {
            byte[] png1 = encodePng(new Rgba32(255, 0, 0), 1, 1);
            byte[] png2 = encodePng(new Rgba32(0, 0, 255), 2, 1);
            byte[] cblc = createCblc(png1.Length + 9, png2.Length + 9, 0, 0, 32, 32);
            byte[] cbdt = [.. createGlyphData(png1, 2, 5), .. createGlyphData(png2, 3, 9)];

            CbdtPngGlyphReader? reader = CbdtPngGlyphReader.TryCreate(cblc, cbdt, 32, 32);

            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.TryGetMetrics(7, 84, out CharacterGlyph metrics), Is.True);
            Assert.That(metrics.XOffset, Is.EqualTo(3));
            Assert.That(metrics.XAdvance, Is.EqualTo(9));
        }

        [Test]
        public void TestDuplicatePpemIsRejectedAsAmbiguous()
        {
            byte[] png = encodePng(new Rgba32(255, 0, 0), 1, 1);
            byte[] cblc = createCblc(png.Length + 9, png.Length + 9, 16, 16, 16, 16);
            byte[] cbdt = [.. createGlyphData(png, 2, 5), .. createGlyphData(png, 3, 9)];

            Assert.That(CbdtPngGlyphReader.TryCreate(cblc, cbdt, 16, 16), Is.Null);
        }

        [Test]
        public void TestHorizontalPpemParticipatesInStrikeSelection()
        {
            byte[] png1 = encodePng(new Rgba32(255, 0, 0), 1, 1);
            byte[] png2 = encodePng(new Rgba32(0, 0, 255), 2, 1);
            byte[] cblc = createCblc(png1.Length + 9, png2.Length + 9, 16, 16, 24, 16);
            byte[] cbdt = [.. createGlyphData(png1, 2, 5), .. createGlyphData(png2, 3, 9)];

            CbdtPngGlyphReader? reader = CbdtPngGlyphReader.TryCreate(cblc, cbdt, 24, 16);

            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.TryGetMetrics(7, 84, out CharacterGlyph metrics), Is.True);
            Assert.That(metrics.XOffset, Is.EqualTo(3));
            Assert.That(metrics.XAdvance, Is.EqualTo(9));
        }

        [Test]
        public void TestVerticalPpemParticipatesInStrikeSelection()
        {
            byte[] png1 = encodePng(new Rgba32(255, 0, 0), 1, 1);
            byte[] png2 = encodePng(new Rgba32(0, 0, 255), 2, 1);
            byte[] cblc = createCblc(png1.Length + 9, png2.Length + 9, 16, 16, 16, 24);
            byte[] cbdt = [.. createGlyphData(png1, 2, 5), .. createGlyphData(png2, 3, 9)];

            CbdtPngGlyphReader? reader = CbdtPngGlyphReader.TryCreate(cblc, cbdt, 16, 24);

            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.TryGetMetrics(7, 84, out CharacterGlyph metrics), Is.True);
            Assert.That(metrics.XOffset, Is.EqualTo(3));
            Assert.That(metrics.XAdvance, Is.EqualTo(9));
        }

        private static byte[] encodePng(Rgba32 colour, int width, int height)
        {
            using var image = new RgbaImage(width, height, colour);
            using var stream = new MemoryStream();
            image.SaveAsPng(stream);
            return stream.ToArray();
        }

        private static byte[] createCblc(int firstGlyphDataLength, int secondGlyphDataLength, byte firstPpemX, byte firstPpemY, byte secondPpemX, byte secondPpemY)
        {
            const int first_array_offset = 104;
            const int first_subtable_offset = 112;
            const int second_array_offset = 128;
            const int second_subtable_offset = 136;
            byte[] cblc = new byte[156];
            BinaryPrimitives.WriteUInt16BigEndian(cblc, 3);
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(4), 2);

            writeBitmapSizeRecord(cblc, 0, first_array_offset, firstPpemX, firstPpemY);
            writeBitmapSizeRecord(cblc, 1, second_array_offset, secondPpemX, secondPpemY);
            writeSubtableArray(cblc, first_array_offset, first_subtable_offset - first_array_offset);
            writeSubtableArray(cblc, second_array_offset, second_subtable_offset - second_array_offset);
            writeIndexSubtable(cblc, first_subtable_offset, 0, firstGlyphDataLength);
            writeIndexSubtable(cblc, second_subtable_offset, firstGlyphDataLength, secondGlyphDataLength);
            return cblc;
        }

        private static void writeBitmapSizeRecord(byte[] cblc, int strikeIndex, int arrayOffset, byte ppemX, byte ppemY)
        {
            int recordOffset = 8 + strikeIndex * 48;
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(recordOffset), (uint)arrayOffset);
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(recordOffset + 8), 1);
            cblc[recordOffset + 44] = ppemX;
            cblc[recordOffset + 45] = ppemY;
        }

        private static void writeSubtableArray(byte[] cblc, int arrayOffset, int subtableOffset)
        {
            BinaryPrimitives.WriteUInt16BigEndian(cblc.AsSpan(arrayOffset), 7);
            BinaryPrimitives.WriteUInt16BigEndian(cblc.AsSpan(arrayOffset + 2), 7);
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(arrayOffset + 4), (uint)subtableOffset);
        }

        private static void writeIndexSubtable(byte[] cblc, int subtableOffset, int imageDataOffset, int glyphDataLength)
        {
            BinaryPrimitives.WriteUInt16BigEndian(cblc.AsSpan(subtableOffset), 1);
            BinaryPrimitives.WriteUInt16BigEndian(cblc.AsSpan(subtableOffset + 2), 17);
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(subtableOffset + 4), (uint)imageDataOffset);
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(subtableOffset + 12), (uint)glyphDataLength);
        }

        private static byte[] createGlyphData(byte[] png, byte bearingX, byte advance)
        {
            byte[] data = new byte[9 + png.Length];
            data[0] = 1;
            data[1] = 1;
            data[2] = bearingX;
            data[3] = 1;
            data[4] = advance;
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(5), (uint)png.Length);
            png.CopyTo(data, 9);
            return data;
        }
    }
}
