// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Textures;
using StbImageSharp;

namespace osu.Framework.Text
{
    /// <summary>
    /// Reads CBDT/CBLC image-format 17 PNG payloads when FreeType cannot rasterize a selected bitmap glyph.
    /// </summary>
    internal sealed class CbdtPngGlyphReader
    {
        private const int cblc_header_size = 8;
        private const int bitmap_size_record_size = 48;
        private const ushort index_subtable_format_offsets = 1;
        private const ushort image_format_png = 17;
        private const int small_glyph_metrics_size = 5;

        private readonly byte[] cbdt;
        private readonly Dictionary<uint, GlyphSlice> slices = new Dictionary<uint, GlyphSlice>();

        private CbdtPngGlyphReader(byte[] cbdt)
        {
            this.cbdt = cbdt;
        }

        public static CbdtPngGlyphReader? TryCreate(ReadOnlySpan<byte> cblc, ReadOnlySpan<byte> cbdt, byte ppemX, byte ppemY)
        {
            if (cblc.Length < cblc_header_size || cbdt.Length < 4)
                return null;

            if (BinaryPrimitives.ReadUInt16BigEndian(cblc) != 3)
                return null;

            uint rawNumSizes = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(4));
            if (rawNumSizes > int.MaxValue)
                return null;

            int numSizes = (int)rawNumSizes;
            if (numSizes <= 0 || cblc_header_size + (long)bitmap_size_record_size * numSizes > cblc.Length)
                return null;

            int recordOffset = -1;

            for (int i = 0; i < numSizes; i++)
            {
                int candidateOffset = cblc_header_size + i * bitmap_size_record_size;

                if (cblc[candidateOffset + 44] != ppemX || cblc[candidateOffset + 45] != ppemY)
                    continue;

                if (recordOffset >= 0)
                    return null;

                recordOffset = candidateOffset;
            }

            if (recordOffset < 0)
                return null;

            var reader = new CbdtPngGlyphReader(cbdt.ToArray());
            int subtableArrayOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(recordOffset));
            int subtableCount = (int)BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(recordOffset + 8));

            if (subtableArrayOffset < 0 || subtableArrayOffset >= cblc.Length || subtableCount <= 0)
                return null;

            int arrayCursor = subtableArrayOffset;

            for (int s = 0; s < subtableCount; s++)
            {
                if (arrayCursor > cblc.Length - 8)
                    return null;

                ushort firstGlyph = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(arrayCursor));
                ushort lastGlyph = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(arrayCursor + 2));
                uint rawSubOffset = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(arrayCursor + 4));
                arrayCursor += 8;

                long subtableOffset = subtableArrayOffset + (long)rawSubOffset;
                if (subtableOffset > int.MaxValue)
                    return null;

                if (!tryIndexSubtable(cblc, subtableOffset, firstGlyph, lastGlyph, reader.cbdt.Length, reader.slices))
                    return null;
            }

            if (reader.slices.Count == 0)
                return null;

            return reader;
        }

        public bool TryGetMetrics(uint glyphIndex, float baseline, out CharacterGlyph metrics)
        {
            metrics = null!;

            if (!slices.TryGetValue(glyphIndex, out GlyphSlice slice))
                return false;

            ReadOnlySpan<byte> glyphData = cbdt.AsSpan(slice.Offset, slice.Length);
            if (glyphData.Length < small_glyph_metrics_size + 4)
                return false;

            sbyte bearingX = (sbyte)glyphData[2];
            sbyte bearingY = (sbyte)glyphData[3];
            byte advance = glyphData[4];

            float xOffset = bearingX;
            float yOffset = baseline - bearingY;
            float xAdvance = advance;

            metrics = new CharacterGlyph('\uffff', xOffset, yOffset, xAdvance, baseline, null);
            return true;
        }

        public TextureUpload? TryRasterize(uint glyphIndex)
        {
            if (!slices.TryGetValue(glyphIndex, out GlyphSlice slice))
                return null;

            ReadOnlySpan<byte> glyphData = cbdt.AsSpan(slice.Offset, slice.Length);
            if (glyphData.Length < small_glyph_metrics_size + 4)
                return null;

            uint rawPngSize = BinaryPrimitives.ReadUInt32BigEndian(glyphData.Slice(small_glyph_metrics_size));
            const int png_offset = small_glyph_metrics_size + 4;
            int payloadLength = glyphData.Length - png_offset;

            if (rawPngSize == 0 || rawPngSize > (uint)payloadLength)
                return null;

            int pngSize = (int)rawPngSize;
            ImageResult decoded;

            try
            {
                decoded = ImageResult.FromMemory(glyphData.Slice(png_offset, pngSize).ToArray(), ColorComponents.RedGreenBlueAlpha);
            }
            catch
            {
                return null;
            }

            var image = new RgbaImage(decoded.Width, decoded.Height);
            ReadOnlySpan<byte> src = decoded.Data;

            for (int y = 0; y < decoded.Height; y++)
            {
                Span<Rgba32> row = image.GetPixelRowSpan(y);
                int rowStart = y * decoded.Width * 4;

                for (int x = 0; x < decoded.Width; x++)
                {
                    int i = rowStart + x * 4;
                    row[x] = new Rgba32(src[i], src[i + 1], src[i + 2], src[i + 3]);
                }
            }

            return new TextureUpload(image);
        }

        private static bool tryIndexSubtable(ReadOnlySpan<byte> cblc, long subtableOffset, ushort firstGlyph, ushort lastGlyph, int cbdtLength, Dictionary<uint, GlyphSlice> slices)
        {
            if (subtableOffset < 0 || subtableOffset > cblc.Length - 8)
                return false;

            int subtableStart = (int)subtableOffset;
            ushort indexFormat = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(subtableStart));
            ushort imageFormat = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(subtableStart + 2));
            long imageDataOffset = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(subtableStart + 4));

            if (indexFormat != index_subtable_format_offsets || imageFormat != image_format_png)
                return true;

            if (lastGlyph < firstGlyph)
                return false;

            int glyphCount = lastGlyph - firstGlyph + 1;
            int offsetsStart = subtableStart + 8;
            long required = offsetsStart + ((long)glyphCount + 1) * 4;

            if (required > cblc.Length)
                return false;

            for (int i = 0; i < glyphCount; i++)
            {
                uint relStart = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(offsetsStart + i * 4));
                uint relEnd = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(offsetsStart + (i + 1) * 4));
                long length = (long)relEnd - relStart;

                if (length <= 0)
                    continue;

                long start = imageDataOffset + relStart;
                if (start + length > cbdtLength)
                    return false;

                slices[(uint)(firstGlyph + i)] = new GlyphSlice((int)start, (int)length);
            }

            return true;
        }

        private readonly struct GlyphSlice(int offset, int length)
        {
            public int Offset { get; } = offset;
            public int Length { get; } = length;
        }
    }
}
