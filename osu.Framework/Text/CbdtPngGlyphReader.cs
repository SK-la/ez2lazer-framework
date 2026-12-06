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
    /// Reads CBDT/CBLC colour bitmaps that store PNG payloads (image format 17).
    /// Used when FreeType is built without embedded-PNG support for CBDT.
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
        private float metricsScale = 1;

        private CbdtPngGlyphReader(byte[] cbdt)
        {
            this.cbdt = cbdt;
        }

        public static CbdtPngGlyphReader? TryCreateFromFontFile(ReadOnlySpan<byte> fontBytes, uint targetPixelHeight)
        {
            if (!tryGetTable(fontBytes, "CBLC", out ReadOnlySpan<byte> cblc) || !tryGetTable(fontBytes, "CBDT", out ReadOnlySpan<byte> cbdt))
                return null;

            return TryCreate(cblc, cbdt, targetPixelHeight);
        }

        public static CbdtPngGlyphReader? TryCreate(ReadOnlySpan<byte> cblc, ReadOnlySpan<byte> cbdt, uint targetPixelHeight)
        {
            if (cblc.Length < cblc_header_size || cbdt.Length < 4)
                return null;

            if (BinaryPrimitives.ReadUInt16BigEndian(cblc) != 3)
                return null;

            int numSizes = (int)BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(4));
            if (numSizes <= 0 || cblc.Length < cblc_header_size + bitmap_size_record_size * numSizes)
                return null;

            var reader = new CbdtPngGlyphReader(cbdt.ToArray());
            uint strikePpem = 0;

            for (int i = 0; i < numSizes; i++)
            {
                int recOffset = cblc_header_size + i * bitmap_size_record_size;
                int subtableArrayOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(recOffset));
                int subtableCount = (int)BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(recOffset + 8));
                strikePpem = cblc[recOffset + 44];

                if (subtableArrayOffset < 0 || subtableArrayOffset >= cblc.Length || subtableCount <= 0)
                    return null;

                int arrayCursor = subtableArrayOffset;

                for (int s = 0; s < subtableCount; s++)
                {
                    if (arrayCursor + 8 > cblc.Length)
                        return null;

                    ushort firstGlyph = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(arrayCursor));
                    ushort lastGlyph = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(arrayCursor + 2));
                    int subOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(arrayCursor + 4));
                    arrayCursor += 8;

                    int subtableOffset = subtableArrayOffset + subOffset;
                    if (!tryIndexSubtable(cblc, subtableOffset, firstGlyph, lastGlyph, reader.cbdt.Length, reader.slices))
                        return null;
                }
            }

            if (reader.slices.Count == 0)
                return null;

            if (strikePpem > 0 && targetPixelHeight > 0)
                reader.metricsScale = targetPixelHeight / (float)strikePpem;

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

            float scale = metricsScale;
            float xOffset = bearingX * scale;
            float yOffset = baseline - bearingY * scale;
            float xAdvance = advance * scale;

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

            int pngSize = (int)BinaryPrimitives.ReadUInt32BigEndian(glyphData.Slice(small_glyph_metrics_size));
            const int png_offset = small_glyph_metrics_size + 4;

            if (pngSize <= 0 || png_offset + pngSize > glyphData.Length)
                return null;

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

            if (Math.Abs(metricsScale - 1) > 0.001f)
            {
                int width = Math.Max(1, (int)Math.Round(decoded.Width * metricsScale));
                int height = Math.Max(1, (int)Math.Round(decoded.Height * metricsScale));
                RgbaImage scaledImage = resizeImage(image, width, height);
                image.Dispose();
                image = scaledImage;
            }

            return new TextureUpload(image);
        }

        private static RgbaImage resizeImage(RgbaImage source, int width, int height)
        {
            var resized = new RgbaImage(width, height);

            for (int y = 0; y < height; y++)
            {
                float sourceY = Math.Clamp((y + 0.5f) * source.Height / height - 0.5f, 0, source.Height - 1);
                int y0 = (int)MathF.Floor(sourceY);
                int y1 = Math.Min(y0 + 1, source.Height - 1);
                float yWeight = sourceY - y0;
                ReadOnlySpan<Rgba32> row0 = source.GetReadOnlyPixelRowSpan(y0);
                ReadOnlySpan<Rgba32> row1 = source.GetReadOnlyPixelRowSpan(y1);
                Span<Rgba32> destinationRow = resized.GetPixelRowSpan(y);

                for (int x = 0; x < width; x++)
                {
                    float sourceX = Math.Clamp((x + 0.5f) * source.Width / width - 0.5f, 0, source.Width - 1);
                    int x0 = (int)MathF.Floor(sourceX);
                    int x1 = Math.Min(x0 + 1, source.Width - 1);
                    float xWeight = sourceX - x0;
                    Rgba32 topLeft = row0[x0];
                    Rgba32 topRight = row0[x1];
                    Rgba32 bottomLeft = row1[x0];
                    Rgba32 bottomRight = row1[x1];

                    destinationRow[x] = new Rgba32(
                        interpolate(topLeft.R, topRight.R, bottomLeft.R, bottomRight.R, xWeight, yWeight),
                        interpolate(topLeft.G, topRight.G, bottomLeft.G, bottomRight.G, xWeight, yWeight),
                        interpolate(topLeft.B, topRight.B, bottomLeft.B, bottomRight.B, xWeight, yWeight),
                        interpolate(topLeft.A, topRight.A, bottomLeft.A, bottomRight.A, xWeight, yWeight));
                }
            }

            return resized;
        }

        private static byte interpolate(byte topLeft, byte topRight, byte bottomLeft, byte bottomRight, float xWeight, float yWeight)
        {
            float top = topLeft + (topRight - topLeft) * xWeight;
            float bottom = bottomLeft + (bottomRight - bottomLeft) * xWeight;
            return (byte)Math.Clamp((int)MathF.Round(top + (bottom - top) * yWeight, MidpointRounding.AwayFromZero), 0, 255);
        }

        private static bool tryIndexSubtable(ReadOnlySpan<byte> cblc, int subtableOffset, ushort firstGlyph, ushort lastGlyph, int cbdtLength, Dictionary<uint, GlyphSlice> slices)
        {
            if (subtableOffset + 8 > cblc.Length)
                return false;

            ushort indexFormat = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(subtableOffset));
            ushort imageFormat = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(subtableOffset + 2));
            long imageDataOffset = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(subtableOffset + 4));

            if (indexFormat != index_subtable_format_offsets || imageFormat != image_format_png)
                return false;

            int glyphCount = lastGlyph - firstGlyph + 1;
            int offsetsStart = subtableOffset + 8;
            int required = offsetsStart + (glyphCount + 1) * 4;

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

        private static bool tryGetTable(ReadOnlySpan<byte> font, string tagName, out ReadOnlySpan<byte> table)
        {
            table = default;

            if (font.Length < 12)
                return false;

            ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(font.Slice(4));
            int directoryEnd = 12 + numTables * 16;

            if (font.Length < directoryEnd)
                return false;

            uint tag = (uint)((tagName[0] << 24) | (tagName[1] << 16) | (tagName[2] << 8) | tagName[3]);

            for (int i = 0; i < numTables; i++)
            {
                int recordOffset = 12 + i * 16;
                uint recordTag = BinaryPrimitives.ReadUInt32BigEndian(font.Slice(recordOffset));

                if (recordTag != tag)
                    continue;

                uint offset = BinaryPrimitives.ReadUInt32BigEndian(font.Slice(recordOffset + 8));
                uint length = BinaryPrimitives.ReadUInt32BigEndian(font.Slice(recordOffset + 12));

                if ((ulong)offset + length > (ulong)font.Length)
                    return false;

                table = font.Slice((int)offset, (int)length);
                return true;
            }

            return false;
        }

        private readonly struct GlyphSlice(int offset, int length)
        {
            public int Offset { get; } = offset;
            public int Length { get; } = length;
        }
    }
}
