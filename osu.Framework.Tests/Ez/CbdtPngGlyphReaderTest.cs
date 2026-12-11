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
        [TestCase(0, 2, 5, 1, 1)]
        [TestCase(1, 3, 9, 2, 1)]
        public void TestOnlySelectedStrikeIsUsed(int strikeIndex, float expectedXOffset, float expectedXAdvance, int expectedWidth, int expectedHeight)
        {
            byte[] png1 = encodePng(new Rgba32(255, 0, 0), 1, 1);
            byte[] png2 = encodePng(new Rgba32(0, 0, 255), 2, 1);
            byte[] cblc = createCblc(png1.Length + 9, png2.Length + 9);
            byte[] cbdt = [.. createGlyphData(png1, 2, 5), .. createGlyphData(png2, 3, 9)];

            CbdtPngGlyphReader? reader = CbdtPngGlyphReader.TryCreate(cblc, cbdt, strikeIndex);

            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.TryGetMetrics(7, 84, out CharacterGlyph metrics), Is.True);
            Assert.That(metrics.XOffset, Is.EqualTo(expectedXOffset));
            Assert.That(metrics.XAdvance, Is.EqualTo(expectedXAdvance));

            using TextureUpload upload = reader.TryRasterize(7)!;
            Assert.That(upload.Width, Is.EqualTo(expectedWidth));
            Assert.That(upload.Height, Is.EqualTo(expectedHeight));
        }

        private static byte[] encodePng(Rgba32 colour, int width, int height)
        {
            using var image = new RgbaImage(width, height, colour);
            using var stream = new MemoryStream();
            image.SaveAsPng(stream);
            return stream.ToArray();
        }

        private static byte[] createCblc(int firstGlyphDataLength, int secondGlyphDataLength)
        {
            const int firstArrayOffset = 104;
            const int firstSubtableOffset = 112;
            const int secondArrayOffset = 128;
            const int secondSubtableOffset = 136;
            byte[] cblc = new byte[156];
            BinaryPrimitives.WriteUInt16BigEndian(cblc, 3);
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(4), 2);

            writeBitmapSizeRecord(cblc, 0, firstArrayOffset, 16);
            writeBitmapSizeRecord(cblc, 1, secondArrayOffset, 32);
            writeSubtableArray(cblc, firstArrayOffset, firstSubtableOffset - firstArrayOffset);
            writeSubtableArray(cblc, secondArrayOffset, secondSubtableOffset - secondArrayOffset);
            writeIndexSubtable(cblc, firstSubtableOffset, 0, firstGlyphDataLength);
            writeIndexSubtable(cblc, secondSubtableOffset, firstGlyphDataLength, secondGlyphDataLength);
            return cblc;
        }

        private static void writeBitmapSizeRecord(byte[] cblc, int strikeIndex, int arrayOffset, byte ppem)
        {
            int recordOffset = 8 + strikeIndex * 48;
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(recordOffset), (uint)arrayOffset);
            BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(recordOffset + 8), 1);
            cblc[recordOffset + 44] = ppem;
            cblc[recordOffset + 45] = ppem;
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
