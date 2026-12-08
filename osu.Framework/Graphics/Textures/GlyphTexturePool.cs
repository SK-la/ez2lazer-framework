// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using osu.Framework.Configuration;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;

namespace osu.Framework.Graphics.Textures
{
    // Shared R8 2D page backing store for SpriteText. One pool per renderer.
    // Glyphs keep packing onto a page that still has room after it has been uploaded and sampled.
    // BeginFrame drains those regions and waits for the GPU before updating a sampled page.
    // A page is reset only after its glyphs are gone and it has not been sampled for a few frames.
    internal sealed class GlyphTexturePool : IDisposable
    {
        internal const int DEFAULT_PAGE_SIZE = 2048;
        private const int glyph_padding = TextureAtlas.PADDING;
        private const int reclamation_retry_interval = 128;
        private const ulong sampled_page_reuse_frames = 3;

        private static readonly Lock pool_lock = new Lock();
        private static readonly ConditionalWeakTable<IRenderer, GlyphTexturePool> pools = new ConditionalWeakTable<IRenderer, GlyphTexturePool>();

        private readonly Lock allocationLock = new Lock();
        private readonly IGlyphTextureArrayRenderer renderer;
        private readonly int pageSize;
        private readonly int? pageLimit;
        private readonly List<GlyphPage> pages = new List<GlyphPage>();
        private readonly List<GlyphPage> writablePages = new List<GlyphPage>();

        private int allocationAttempts;
        private int nextReclamationAttempt;
        private int pagesWithFreeRegions;
        private int referenceCount;
        private int fallbackCount;
        private int glyphCount;
        private bool disposed;

        public int FallbackCount => Volatile.Read(ref fallbackCount);

        public int GlyphCount => Volatile.Read(ref glyphCount);

        public int PageCount
        {
            get
            {
                lock (allocationLock)
                    return pages.Count;
            }
        }

        internal bool TryPreparePageForGlyph()
        {
            lock (allocationLock)
            {
                if (disposed)
                    return false;

                int attempt = allocationAttempts + 1;

                if (pageLimit.HasValue)
                {
                    if (pages.Count < pageLimit.Value || hasWritablePage())
                        return true;

                    if (attempt >= nextReclamationAttempt)
                    {
                        reclaimUnusedRegions();
                        nextReclamationAttempt = attempt + reclamation_retry_interval;
                    }

                    return hasWritablePage() || pages.Count < pageLimit.Value;
                }

                if (attempt >= nextReclamationAttempt)
                {
                    reclaimUnusedRegions();
                    nextReclamationAttempt = attempt + reclamation_retry_interval;
                }

                return true;
            }
        }

        internal void RecordFallback() => Interlocked.Increment(ref fallbackCount);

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

        private GlyphTexturePool(IGlyphTextureArrayRenderer renderer, int pageSize = DEFAULT_PAGE_SIZE, int? pageLimit = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
            if (pageLimit.HasValue)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageLimit.Value);

            this.renderer = renderer;
            this.pageSize = pageSize;
            this.pageLimit = pageLimit;
        }

        internal static GlyphTexturePool CreateForTesting(IRenderer renderer, int pageSize, int? pageLimit = null)
            => new GlyphTexturePool((IGlyphTextureArrayRenderer)renderer, pageSize, pageLimit) { referenceCount = 1 };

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

                return tryCommitGlyph(page!, x, y, uploadWidth, uploadHeight, coverage, upload.Width, upload.Height, out glyph);
            }
        }

        private bool tryCommitGlyph(GlyphPage page, int x, int y, int uploadWidth, int uploadHeight, byte[] coverage, int glyphWidth, int glyphHeight, out GlyphAtlasRegion? glyph)
        {
            if (!tryQueueGlyph(page, x, y, uploadWidth, uploadHeight, coverage, glyphWidth, glyphHeight, out glyph))
            {
                if (!tryAllocateGlyph(glyphWidth, glyphHeight, out GlyphPage? retryPage, out x, out y)
                    || !tryQueueGlyph(retryPage!, x, y, uploadWidth, uploadHeight, coverage, glyphWidth, glyphHeight, out glyph))
                {
                    glyph = null;
                    return false;
                }

                page = retryPage!;
            }

            page.Allocations.Add(new GlyphAllocation(x, y, uploadWidth, uploadHeight, new WeakReference<GlyphAtlasRegion>(glyph!)));
            Interlocked.Increment(ref glyphCount);
            return true;
        }

        private static bool tryQueueGlyph(GlyphPage page, int x, int y, int uploadWidth, int uploadHeight, byte[] coverage, int glyphWidth, int glyphHeight, out GlyphAtlasRegion? glyph)
        {
            glyph = new GlyphAtlasRegion(page.Texture, new RectangleI(x + glyph_padding, y + glyph_padding, glyphWidth, glyphHeight), 0);
            var resident = new WeakReference<GlyphAtlasRegion>(glyph);

            if (page.Native.TrySetRegionDataOwned(0, x, y, uploadWidth, uploadHeight, coverage, () =>
                {
                    if (resident.TryGetTarget(out GlyphAtlasRegion? region))
                        region.MarkUploaded();
                }))
                return true;

            glyph = null;
            return false;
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
                RecordFallback();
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
                    writablePages.Clear();
                    pagesWithFreeRegions = 0;
                }
            }
        }

        private bool tryAllocateOnWritablePage(int width, int height, out GlyphPage? page, out int x, out int y)
        {
            for (int i = writablePages.Count - 1; i >= 0; i--)
            {
                GlyphPage candidate = writablePages[i];

                if (!isWritable(candidate))
                {
                    removeWritablePageAt(i);
                    continue;
                }

                if (tryAllocateOnPage(candidate, width, height, out x, out y))
                {
                    page = candidate;
                    return true;
                }
            }

            int paddedWidth = width + glyph_padding * 2;
            int paddedHeight = height + glyph_padding * 2;

            if (width > 0 && height > 0 && paddedWidth <= pageSize && paddedHeight <= pageSize
                && (!pageLimit.HasValue || pages.Count < pageLimit.Value))
            {
                var created = createPage();
                pages.Add(created);
                addWritablePage(created);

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
                page.CursorX = TextureAtlas.WHITE_PIXEL_SIZE;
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
            if (pagesWithFreeRegions == 0)
            {
                page = null;
                x = y = 0;
                return false;
            }

            foreach (var candidate in pages)
            {
                if (writableOnly && !isWritable(candidate))
                    continue;

                if (!tryAllocateFromPageFreeRegions(candidate, width, height, out x, out y))
                    continue;

                page = candidate;
                if (candidate.FreeRegions.Count == 0)
                    pagesWithFreeRegions--;
                addWritablePage(candidate);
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
            => page.Native.Available;

        private bool hasWritablePage()
        {
            for (int i = writablePages.Count - 1; i >= 0; i--)
            {
                GlyphPage page = writablePages[i];

                if (isWritable(page))
                    return true;

                removeWritablePageAt(i);
            }

            return false;
        }

        private void addWritablePage(GlyphPage page)
        {
            if (page.IsWritableCandidate)
                return;

            page.IsWritableCandidate = true;
            writablePages.Add(page);
        }

        private void removeWritablePageAt(int index)
        {
            writablePages[index].IsWritableCandidate = false;
            writablePages.RemoveAt(index);
        }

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
            return new GlyphPage(native, texture)
            {
                CursorX = TextureAtlas.WHITE_PIXEL_SIZE
            };
        }

        private void reclaimUnusedRegions()
        {
            foreach (var page in pages)
            {
                bool pageHadFreeRegions = page.FreeRegions.Count > 0;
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
                {
                    if (!pageHadFreeRegions)
                        pagesWithFreeRegions++;

                    mergeFreeRegions(page);
                }

                if (canReset(page))
                {
                    if (page.FreeRegions.Count > 0)
                        pagesWithFreeRegions--;

                    page.FreeRegions.Clear();
                    page.CursorX = TextureAtlas.WHITE_PIXEL_SIZE;
                    page.CursorY = page.ShelfHeight = 0;
                    page.Native.ClearSampledFrame();
                    addWritablePage(page);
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

            public bool IsWritableCandidate { get; set; }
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

    internal static class GlyphUploadDiagnostics
    {
        public static long UploadTicks;
        public static long MipmapTicks;
        public static long GpuWaitTicks;
        public static long RasterTicks;
        public static int DeferredGlyphLoads;
        public static int StagingReuseBlocked;
        public static int StagingSlotRecycled;

        internal readonly record struct Snapshot(
            long UploadTicks,
            long MipmapTicks,
            long GpuWaitTicks,
            long RasterTicks,
            int DeferredGlyphLoads,
            int StagingReuseBlocked,
            int StagingSlotRecycled)
        {
            public static Snapshot Capture() => new Snapshot(GlyphUploadDiagnostics.UploadTicks, GlyphUploadDiagnostics.MipmapTicks, GlyphUploadDiagnostics.GpuWaitTicks,
                GlyphUploadDiagnostics.RasterTicks, GlyphUploadDiagnostics.DeferredGlyphLoads, GlyphUploadDiagnostics.StagingReuseBlocked, GlyphUploadDiagnostics.StagingSlotRecycled);

            public Snapshot Minus(Snapshot earlier) => new Snapshot(UploadTicks - earlier.UploadTicks, MipmapTicks - earlier.MipmapTicks, GpuWaitTicks - earlier.GpuWaitTicks,
                RasterTicks - earlier.RasterTicks, DeferredGlyphLoads - earlier.DeferredGlyphLoads, StagingReuseBlocked - earlier.StagingReuseBlocked,
                StagingSlotRecycled - earlier.StagingSlotRecycled);
        }
    }

    internal static class GlyphUploadPace
    {
        private static readonly long slice_ticks = (long)(2d * Stopwatch.Frequency / 1000d);

        public static bool ShouldYield(bool pace, int completedInSlice, long startedAt)
            => pace && completedInSlice > 0 && Stopwatch.GetTimestamp() - startedAt >= slice_ticks;
    }

    // Sub-rectangle of one R8 glyph page, not a FontStore RGBA atlas page.
    internal sealed class GlyphAtlasRegion : TextureRegion
    {
        internal int Layer { get; }

        internal Texture ArrayTexture { get; }

        internal bool IsArrayGlyph => true;

        private volatile bool resident;

        /// <summary>
        /// True after this glyph's own coverage has been uploaded.
        /// Other glyphs still waiting on the same page do not keep this one blank.
        /// </summary>
        internal bool IsResident => resident;

        public GlyphAtlasRegion(Texture parent, RectangleI bounds, int layer)
            : base(parent, bounds, WrapMode.None, WrapMode.None)
        {
            ArrayTexture = parent;
            Layer = layer;
        }

        internal void MarkUploaded() => resident = true;
    }
}
