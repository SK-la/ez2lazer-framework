// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using osu.Framework.Configuration;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;

namespace osu.Framework.Graphics.Textures
{
    // Shared R8 2D page backing store for SpriteText. One pool per renderer.
    // New glyphs pack onto a page the GPU is not sampling. A sampled page is not written again
    // until its glyphs are reclaimed and a few frames have passed.
    internal sealed class GlyphTexturePool : IDisposable
    {
        internal const int DEFAULT_PAGE_SIZE = 2048;
        internal const int DEFAULT_PAGE_COUNT = 12;
        private const int glyph_padding = TextureAtlas.PADDING;
        private const int reclamation_retry_interval = 128;
        private const ulong sampled_page_reuse_frames = 3;

        private static readonly Lock pool_lock = new Lock();
        private static readonly ConditionalWeakTable<IRenderer, GlyphTexturePool> pools = new ConditionalWeakTable<IRenderer, GlyphTexturePool>();

        private readonly Lock allocationLock = new Lock();
        private readonly IGlyphTextureArrayRenderer renderer;
        private readonly int pageSize;
        private readonly int pageCount;
        private readonly List<GlyphPage> pages = new List<GlyphPage>();

        private int allocationAttempts;
        private int nextReclamationAttempt;
        private int referenceCount;
        private int fallbackCount;
        private int glyphCount;
        private bool disposed;

        public int FallbackCount => Volatile.Read(ref fallbackCount);

        public int GlyphCount => Volatile.Read(ref glyphCount);

        internal static GlyphTexturePool? Create(IRenderer renderer, GlyphRenderingMode mode)
            => GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, mode) ? create(renderer) : null;

        internal static GlyphTexturePool? CreateForVisualTest(IRenderer renderer)
            => GlyphTextureArrayPolicy.ShouldUseSharedPool(renderer, GlyphRenderingMode.R8Glyph) ? create(renderer) : null;

        private static GlyphTexturePool? create(IRenderer renderer)
        {
            if (renderer is not IGlyphTextureArrayRenderer arrayRenderer)
                return null;

            lock (pool_lock)
            {
                if (pools.TryGetValue(renderer, out var existing))
                {
                    existing.referenceCount++;
                    return existing;
                }

                var created = new GlyphTexturePool(arrayRenderer)
                {
                    referenceCount = 1
                };
                pools.Add(renderer, created);
                return created;
            }
        }

        private GlyphTexturePool(IGlyphTextureArrayRenderer renderer, int pageSize = DEFAULT_PAGE_SIZE, int pageCount = DEFAULT_PAGE_COUNT)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageCount);

            this.renderer = renderer;
            this.pageSize = pageSize;
            this.pageCount = pageCount;
        }

        internal static GlyphTexturePool CreateForTesting(IRenderer renderer, int pageSize, int pageCount)
            => new GlyphTexturePool((IGlyphTextureArrayRenderer)renderer, pageSize, pageCount) { referenceCount = 1 };

        public bool TryAdd(TextureUpload upload, out GlyphAtlasRegion? glyph)
        {
            glyph = null;

            lock (allocationLock)
            {
                if (!tryAllocateGlyph(upload.Width, upload.Height, out GlyphPage? page, out int x, out int y))
                    return false;

                int uploadWidth = upload.Width + glyph_padding * 2;
                int uploadHeight = upload.Height + glyph_padding * 2;
                byte[] coverage = new byte[checked(uploadWidth * uploadHeight)];
                ReadOnlySpan<Rgba32> pixels = upload.Data;

                for (int row = 0; row < upload.Height; row++)
                {
                    int sourceRow = row * upload.Width;
                    int targetRow = (row + glyph_padding) * uploadWidth + glyph_padding;

                    for (int column = 0; column < upload.Width; column++)
                        coverage[targetRow + column] = pixels[sourceRow + column].A;
                }

                replicateCoveragePadding(coverage, uploadWidth, uploadHeight, upload.Width, upload.Height);
                softenCoveragePadding(coverage, uploadWidth, uploadHeight, upload.Width, upload.Height);

                return tryCommitGlyph(page!, x, y, uploadWidth, uploadHeight, coverage, upload.Width, upload.Height, out glyph);
            }
        }

        public bool TryAdd(GlyphCoverageUpload upload, out GlyphAtlasRegion? glyph)
        {
            glyph = null;

            lock (allocationLock)
            {
                if (!tryAllocateGlyph(upload.Width, upload.Height, out GlyphPage? page, out int x, out int y))
                    return false;

                int uploadWidth = upload.Width + glyph_padding * 2;
                int uploadHeight = upload.Height + glyph_padding * 2;
                byte[] coverage = new byte[checked(uploadWidth * uploadHeight)];
                ReadOnlySpan<byte> pixels = upload.Data;

                for (int row = 0; row < upload.Height; row++)
                    pixels.Slice(row * upload.Width, upload.Width).CopyTo(coverage.AsSpan((row + glyph_padding) * uploadWidth + glyph_padding, upload.Width));

                replicateCoveragePadding(coverage, uploadWidth, uploadHeight, upload.Width, upload.Height);
                softenCoveragePadding(coverage, uploadWidth, uploadHeight, upload.Width, upload.Height);

                return tryCommitGlyph(page!, x, y, uploadWidth, uploadHeight, coverage, upload.Width, upload.Height, out glyph);
            }
        }

        private bool tryCommitGlyph(GlyphPage page, int x, int y, int uploadWidth, int uploadHeight, byte[] coverage, int glyphWidth, int glyphHeight, out GlyphAtlasRegion? glyph)
        {
            if (!page.Native.TrySetRegionDataOwned(0, x, y, uploadWidth, uploadHeight, coverage))
            {
                if (!tryAllocateGlyph(glyphWidth, glyphHeight, out GlyphPage? retryPage, out x, out y)
                    || !retryPage!.Native.TrySetRegionDataOwned(0, x, y, uploadWidth, uploadHeight, coverage))
                {
                    glyph = null;
                    return false;
                }

                page = retryPage;
            }

            glyph = new GlyphAtlasRegion(page.Texture, new RectangleI(x + glyph_padding, y + glyph_padding, glyphWidth, glyphHeight), 0);
            page.Allocations.Add(new GlyphAllocation(x, y, uploadWidth, uploadHeight, new WeakReference<GlyphAtlasRegion>(glyph)));
            Interlocked.Increment(ref glyphCount);
            return true;
        }

        private static void replicateCoveragePadding(Span<byte> coverage, int uploadWidth, int uploadHeight, int glyphWidth, int glyphHeight)
        {
            const int inner_x = glyph_padding;
            const int inner_y = glyph_padding;
            int innerRight = inner_x + glyphWidth - 1;
            int innerBottom = inner_y + glyphHeight - 1;

            for (int y = 0; y < uploadHeight; y++)
            {
                int sampleY = Math.Clamp(y, inner_y, innerBottom);
                int sampleRow = sampleY * uploadWidth;
                int destRow = y * uploadWidth;

                for (int x = 0; x < uploadWidth; x++)
                {
                    if ((uint)(x - inner_x) < (uint)glyphWidth && (uint)(y - inner_y) < (uint)glyphHeight)
                        continue;

                    int sampleX = Math.Clamp(x, inner_x, innerRight);
                    coverage[destRow + x] = coverage[sampleRow + sampleX];
                }
            }
        }

        private static void softenCoveragePadding(Span<byte> coverage, int uploadWidth, int uploadHeight, int glyphWidth, int glyphHeight)
        {
            const int inner_x = glyph_padding;
            const int inner_y = glyph_padding;
            int innerRight = inner_x + glyphWidth;
            int innerBottom = inner_y + glyphHeight;

            for (int y = 0; y < uploadHeight; y++)
            {
                int destRow = y * uploadWidth;
                int dy = y < inner_y ? inner_y - y : y >= innerBottom ? y - innerBottom + 1 : 0;

                for (int x = 0; x < uploadWidth; x++)
                {
                    if ((uint)(x - inner_x) < (uint)glyphWidth && (uint)(y - inner_y) < (uint)glyphHeight)
                        continue;

                    int dx = x < inner_x ? inner_x - x : x >= innerRight ? x - innerRight + 1 : 0;
                    int distance = Math.Max(dx, dy);

                    if (distance <= 0 || distance > glyph_padding)
                        continue;

                    ref byte pixel = ref coverage[destRow + x];
                    float feather = 1f - distance / (float)(glyph_padding + 1);
                    pixel = (byte)(pixel * feather);
                }
            }
        }

        private bool tryAllocateGlyph(int width, int height, out GlyphPage? page, out int x, out int y)
        {
            page = null;
            x = y = 0;
            int attempt = ++allocationAttempts;
            bool allocated = !disposed && (tryAllocateFromFreeRegions(width + glyph_padding * 2, height + glyph_padding * 2, writableOnly: true, out page, out x, out y)
                                           || tryAllocateOnWritablePage(width, height, out page, out x, out y));

            if (!allocated && !disposed && attempt >= nextReclamationAttempt)
            {
                reclaimUnusedRegions();
                nextReclamationAttempt = attempt + reclamation_retry_interval;
                allocated = tryAllocateFromFreeRegions(width + glyph_padding * 2, height + glyph_padding * 2, writableOnly: true, out page, out x, out y)
                            || tryAllocateOnWritablePage(width, height, out page, out x, out y);
            }

            if (!allocated)
            {
                Interlocked.Increment(ref fallbackCount);
                page = null;
                x = y = 0;
            }

            return allocated;
        }

        internal void ReclaimUnusedRegions()
        {
            lock (allocationLock)
            {
                reclaimUnusedRegions();
                nextReclamationAttempt = allocationAttempts;
            }
        }

        public void Dispose()
        {
            lock (allocationLock)
            {
                lock (pool_lock)
                {
                    if (disposed)
                        return;

                    if (--referenceCount > 0)
                        return;

                    disposed = true;
                    pools.Remove(renderer);

                    foreach (var page in pages)
                        page.Native.Dispose();

                    pages.Clear();
                }
            }
        }

        private bool tryAllocateOnWritablePage(int width, int height, out GlyphPage? page, out int x, out int y)
        {
            foreach (var candidate in pages)
            {
                if (!isWritable(candidate))
                    continue;

                if (tryAllocateOnPage(candidate, width, height, out x, out y))
                {
                    page = candidate;
                    return true;
                }
            }

            if (pages.Count < pageCount)
            {
                var created = createPage();
                pages.Add(created);

                if (tryAllocateOnPage(created, width, height, out x, out y))
                {
                    page = created;
                    return true;
                }
            }

            page = null;
            x = y = 0;
            return false;
        }

        private bool tryAllocateOnPage(GlyphPage page, int width, int height, out int x, out int y)
        {
            int paddedWidth = checked(width + glyph_padding * 2);
            int paddedHeight = checked(height + glyph_padding * 2);

            if (width <= 0 || height <= 0 || paddedWidth > pageSize || paddedHeight > pageSize)
            {
                x = y = 0;
                return false;
            }

            if (page.CursorX + paddedWidth > pageSize
                || page.CursorY + Math.Max(page.ShelfHeight, paddedHeight) > pageSize)
            {
                page.CursorX = 0;
                page.CursorY += page.ShelfHeight;
                page.ShelfHeight = 0;
            }

            if (page.CursorY + paddedHeight > pageSize)
            {
                x = y = 0;
                return false;
            }

            x = page.CursorX;
            y = page.CursorY;
            page.CursorX += paddedWidth;
            page.ShelfHeight = Math.Max(page.ShelfHeight, paddedHeight);
            return true;
        }

        private bool tryAllocateFromFreeRegions(int width, int height, bool writableOnly, out GlyphPage? page, out int x, out int y)
        {
            foreach (var candidate in pages)
            {
                if (writableOnly && !isWritable(candidate))
                    continue;

                if (!tryAllocateFromPageFreeRegions(candidate, width, height, out x, out y))
                    continue;

                page = candidate;
                return true;
            }

            page = null;
            x = y = 0;
            return false;
        }

        private static bool tryAllocateFromPageFreeRegions(GlyphPage page, int width, int height, out int x, out int y)
        {
            int bestIndex = -1;
            long bestWaste = long.MaxValue;

            for (int i = 0; i < page.FreeRegions.Count; i++)
            {
                FreeRegion region = page.FreeRegions[i];

                if (region.Width < width || region.Height < height)
                    continue;

                long waste = (long)region.Width * region.Height - (long)width * height;
                if (waste >= bestWaste)
                    continue;

                bestWaste = waste;
                bestIndex = i;
            }

            if (bestIndex < 0)
            {
                x = y = 0;
                return false;
            }

            FreeRegion available = page.FreeRegions[bestIndex];
            page.FreeRegions.RemoveAt(bestIndex);
            x = available.X;
            y = available.Y;

            int remainingWidth = available.Width - width;
            int remainingHeight = available.Height - height;

            if (remainingWidth > 0)
                page.FreeRegions.Add(new FreeRegion(x + width, y, remainingWidth, height));

            if (remainingHeight > 0)
                page.FreeRegions.Add(new FreeRegion(x, y + height, available.Width, remainingHeight));

            return true;
        }

        private bool isWritable(GlyphPage page)
            => !page.Native.ClosedForNewRegions
               && (page.Native.LastSampledFrame == 0
                   || renderer.FrameIndex - page.Native.LastSampledFrame >= sampled_page_reuse_frames && page.Allocations.Count == 0);

        private bool canReset(GlyphPage page)
            => page.Allocations.Count == 0
               && (page.Native.LastSampledFrame == 0 || renderer.FrameIndex - page.Native.LastSampledFrame >= sampled_page_reuse_frames);

        private GlyphPage createPage()
        {
            IGlyphTextureArray native = renderer.CreateGlyphTextureArray(pageSize, pageSize, 1);
            var texture = new Texture(native, WrapMode.None, WrapMode.None)
            {
                ScaleAdjust = 1
            };
            return new GlyphPage(native, texture);
        }

        private void reclaimUnusedRegions()
        {
            foreach (var page in pages)
            {
                bool reclaimed = false;

                for (int i = page.Allocations.Count - 1; i >= 0; i--)
                {
                    GlyphAllocation allocation = page.Allocations[i];

                    if (allocation.Glyph.TryGetTarget(out _))
                        continue;

                    page.FreeRegions.Add(new FreeRegion(allocation.X, allocation.Y, allocation.Width, allocation.Height));
                    page.Allocations.RemoveAt(i);
                    reclaimed = true;
                }

                if (reclaimed)
                    mergeFreeRegions(page);

                if (canReset(page))
                {
                    page.FreeRegions.Clear();
                    page.CursorX = page.CursorY = page.ShelfHeight = 0;
                    page.Native.ClearSampledFrame();
                }
            }
        }

        private static void mergeFreeRegions(GlyphPage page)
        {
            List<FreeRegion> freeRegions = page.FreeRegions;
            bool merged;

            do
            {
                merged = false;
                freeRegions.Sort(static (left, right) =>
                {
                    int result = left.Y.CompareTo(right.Y);
                    if (result != 0)
                        return result;

                    result = left.Height.CompareTo(right.Height);
                    return result != 0 ? result : left.X.CompareTo(right.X);
                });

                for (int i = 0; i < freeRegions.Count - 1;)
                {
                    FreeRegion left = freeRegions[i];
                    FreeRegion right = freeRegions[i + 1];

                    if (left.Y == right.Y && left.Height == right.Height && left.X + left.Width == right.X)
                    {
                        freeRegions[i] = new FreeRegion(left.X, left.Y, left.Width + right.Width, left.Height);
                        freeRegions.RemoveAt(i + 1);
                        merged = true;
                    }
                    else
                        i++;
                }

                freeRegions.Sort(static (top, bottom) =>
                {
                    int result = top.X.CompareTo(bottom.X);
                    if (result != 0)
                        return result;

                    result = top.Width.CompareTo(bottom.Width);
                    return result != 0 ? result : top.Y.CompareTo(bottom.Y);
                });

                for (int i = 0; i < freeRegions.Count - 1;)
                {
                    FreeRegion top = freeRegions[i];
                    FreeRegion bottom = freeRegions[i + 1];

                    if (top.X == bottom.X && top.Width == bottom.Width && top.Y + top.Height == bottom.Y)
                    {
                        freeRegions[i] = new FreeRegion(top.X, top.Y, top.Width, top.Height + bottom.Height);
                        freeRegions.RemoveAt(i + 1);
                        merged = true;
                    }
                    else
                        i++;
                }
            } while (merged);
        }

        private sealed class GlyphPage
        {
            public GlyphPage(IGlyphTextureArray native, Texture texture)
            {
                Native = native;
                Texture = texture;
            }

            public IGlyphTextureArray Native { get; }

            public Texture Texture { get; }

            public int CursorX { get; set; }

            public int CursorY { get; set; }

            public int ShelfHeight { get; set; }

            public List<GlyphAllocation> Allocations { get; } = new List<GlyphAllocation>();

            public List<FreeRegion> FreeRegions { get; } = new List<FreeRegion>();
        }

        private readonly record struct GlyphAllocation(int X, int Y, int Width, int Height, WeakReference<GlyphAtlasRegion> Glyph);

        private readonly record struct FreeRegion(int X, int Y, int Width, int Height);
    }

    internal sealed class GlyphCoverageUpload : IDisposable
    {
        public int Width { get; }
        public int Height { get; }

        public ReadOnlySpan<byte> Data
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref isDisposed) != 0, this);
                return coverage.AsSpan(0, dataLength);
            }
        }

        private readonly byte[] coverage;
        private readonly int dataLength;
        private readonly bool pooled;
        private int isDisposed;

        public GlyphCoverageUpload(int width, int height, byte[] coverage)
            : this(width, height, coverage, coverage.Length, pooled: false)
        {
        }

        private GlyphCoverageUpload(int width, int height, byte[] coverage, int dataLength, bool pooled)
        {
            if (width <= 0 || height <= 0 || dataLength != checked(width * height) || coverage.Length < dataLength)
                throw new ArgumentException("Coverage data dimensions are invalid.", nameof(coverage));

            Width = width;
            Height = height;
            this.coverage = coverage;
            this.dataLength = dataLength;
            this.pooled = pooled;
        }

        public static GlyphCoverageUpload Rent(int width, int height)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

            int length = checked(width * height);
            return new GlyphCoverageUpload(width, height, ArrayPool<byte>.Shared.Rent(length), length, pooled: true);
        }

        internal Span<byte> GetWritableData()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref isDisposed) != 0, this);
            return coverage.AsSpan(0, dataLength);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref isDisposed, 1) != 0)
                return;

            if (pooled)
                ArrayPool<byte>.Shared.Return(coverage);
        }
    }

    // Sub-rectangle of one R8 glyph page, not a FontStore RGBA atlas page.
    internal sealed class GlyphAtlasRegion : TextureRegion
    {
        internal int Layer { get; }

        internal Texture ArrayTexture { get; }

        internal bool IsArrayGlyph => true;

        public GlyphAtlasRegion(Texture parent, RectangleI bounds, int layer)
            : base(parent, bounds, WrapMode.None, WrapMode.None)
        {
            ArrayTexture = parent;
            Layer = layer;
        }
    }
}
