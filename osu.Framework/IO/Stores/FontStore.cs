// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Text;

namespace osu.Framework.IO.Stores
{
    public class FontStore : TextureStore, ITexturedGlyphLookupStore
    {
        private readonly List<IGlyphStore> glyphStores = new List<IGlyphStore>();
        private readonly List<ITexturedGlyphLookupStore> nestedFontStores = new List<ITexturedGlyphLookupStore>();
        private readonly Lock glyphStoreCollectionLock = new Lock();
        private volatile IGlyphStore[] glyphStoresSnapshot = [];
        private volatile ITexturedGlyphLookupStore[] nestedFontStoresSnapshot = [];
        private Bindable<GlyphRenderingMode> glyphRenderingMode;

        private Storage cacheStorage;

        private readonly IRenderer glyphRenderer;

        /// <summary>
        /// A local cache to avoid string allocation overhead. Can be changed to (string,char)=>string if this ever becomes an issue,
        /// but as long as we directly inherit <see cref="TextureStore"/> this is a slight optimisation.
        /// </summary>
        private readonly ConcurrentDictionary<(string, int), ITexturedCharacterGlyph> namespacedGlyphCache = new ConcurrentDictionary<(string, int), ITexturedCharacterGlyph>();

        // Concurrent lookups stay lock-free. This lock serialises atlas allocation with cache eviction.
        private readonly ConcurrentDictionary<(string, int), ITexturedCharacterGlyph> arrayGlyphCache = new ConcurrentDictionary<(string, int), ITexturedCharacterGlyph>();

        private readonly Lock arrayGlyphCacheLock = new Lock();

        private readonly SemaphoreSlim glyphPreloadLock = new SemaphoreSlim(1, 1);

        private volatile GlyphTexturePool glyphTexturePool;

        private int glyphTexturePoolReleased;

        private bool glyphTextureArrayForcedForVisualTest;

        /// <summary>
        /// Construct a font store to be added to a parent font store via <see cref="AddStore"/>.
        /// </summary>
        /// <param name="renderer">The renderer to create textures with.</param>
        /// <param name="store">The texture source.</param>
        /// <param name="scaleAdjust">The raw pixel height of the font. Can be used to apply a global scale or metric to font usages.</param>
        public FontStore(IRenderer renderer, IResourceStore<TextureUpload> store = null, float scaleAdjust = 100)
            : this(renderer, store, scaleAdjust, false)
        {
        }

        /// <summary>
        /// Construct a font store with a custom filtering mode to be added to a parent font store via <see cref="AddStore"/>.
        /// All fonts that use the specified filter mode should be nested inside this store to make optimal use of texture atlases.
        /// </summary>
        /// <param name="renderer">The renderer to create textures with.</param>
        /// <param name="store">The texture source.</param>
        /// <param name="scaleAdjust">The raw pixel height of the font. Can be used to apply a global scale or metric to font usages.</param>
        /// <param name="minFilterMode">The texture minification filtering mode to use.</param>
        public FontStore(IRenderer renderer, IResourceStore<TextureUpload> store = null, float scaleAdjust = 100, TextureFilteringMode minFilterMode = TextureFilteringMode.Linear)
            : this(renderer, store, scaleAdjust, true, filteringMode: minFilterMode)
        {
        }

        /// <summary>
        /// Glyphs are small but numerous, and a script such as Chinese or Japanese can push several thousand of them
        /// into the atlas. Overflowing scatters glyphs across several textures, and from then on every piece of text
        /// spanning two of them breaks the current batch, permanently and everywhere text is drawn.
        /// </summary>
        private const int glyph_atlas_size = 4096;

        internal FontStore(IRenderer renderer,
                           IResourceStore<TextureUpload> store = null,
                           float scaleAdjust = 100,
                           bool useAtlas = false,
                           Storage cacheStorage = null,
                           TextureFilteringMode filteringMode = TextureFilteringMode.Linear)
            : base(renderer, store, useAtlas, filteringMode, false, scaleAdjust, glyph_atlas_size, nameof(FontStore))
        {
            this.cacheStorage = cacheStorage;
            glyphRenderer = renderer;
        }

        internal bool UsesGlyphTextureArray
        {
            get
            {
                if (glyphTextureArrayForcedForVisualTest)
                    return ensureGlyphTexturePool() != null;

                if (currentGlyphRenderingMode == GlyphRenderingMode.RGBAGlyph)
                    return false;

                return GlyphTextureArrayPolicy.ShouldUseSharedPool(glyphRenderer, currentGlyphRenderingMode)
                       && ensureGlyphTexturePool() != null;
            }
        }

        internal int GlyphTextureArrayFallbackCount => glyphTexturePool?.FallbackCount ?? 0;

        internal int GlyphTextureArrayGlyphCount => glyphTexturePool?.GlyphCount ?? 0;

        internal void SetGlyphRenderingMode(Bindable<GlyphRenderingMode> renderingMode)
            => glyphRenderingMode = renderingMode;

        private GlyphRenderingMode currentGlyphRenderingMode => glyphRenderingMode?.Value ?? GlyphRenderingMode.Automatic;

        internal void EnableGlyphTextureArrayForVisualTest()
        {
            lock (arrayGlyphCacheLock)
            {
                glyphTextureArrayForcedForVisualTest = true;

                if (glyphTexturePool == null)
                    glyphTexturePool = GlyphTexturePool.CreateForVisualTest(glyphRenderer);
            }
        }

        private GlyphTexturePool ensureGlyphTexturePool()
        {
            if (glyphTexturePool != null
                || Volatile.Read(ref glyphTexturePoolReleased) != 0
                || !GlyphTextureArrayPolicy.ShouldUseSharedPool(glyphRenderer, currentGlyphRenderingMode))
                return glyphTexturePool;

            lock (arrayGlyphCacheLock)
            {
                if (glyphTexturePool == null && glyphTexturePoolReleased == 0)
                    glyphTexturePool = GlyphTexturePool.Create(glyphRenderer, currentGlyphRenderingMode);

                return glyphTexturePool;
            }
        }

        public override void AddTextureSource(IResourceStore<TextureUpload> store)
        {
            if (store is IGlyphStore gs)
            {
                if (gs is RawCachingGlyphStore raw && raw.CacheStorage == null)
                    raw.CacheStorage = cacheStorage;

                lock (glyphStoreCollectionLock)
                {
                    glyphStores.Add(gs);
                    glyphStoresSnapshot = [.. glyphStores];
                }

                queueLoad(gs);
            }

            base.AddTextureSource(store);
        }

        public override void AddStore(ITextureStore store)
        {
            switch (store)
            {
                case FontStore fs:
                    // if null, share the main store's atlas.
                    fs.Atlas ??= Atlas;
                    fs.cacheStorage ??= cacheStorage;

                    lock (glyphStoreCollectionLock)
                    {
                        nestedFontStores.Add(fs);
                        nestedFontStoresSnapshot = [.. nestedFontStores];
                    }

                    break;

                case ITexturedGlyphLookupStore gs:
                    lock (glyphStoreCollectionLock)
                    {
                        nestedFontStores.Add(gs);
                        nestedFontStoresSnapshot = [.. nestedFontStores];
                    }

                    break;
            }

            base.AddStore(store);
        }

        private Task childStoreLoadTasks;

        private readonly Lock glyphCacheLock = new Lock();

        private int pendingFontLoads;

        private int loadGeneration;

        /// <summary>
        /// Bumps when a glyph store starts or finishes loading, including nested stores.
        /// Text that looked up glyphs too early compares this and rebuilds.
        /// </summary>
        internal int LoadGeneration
        {
            get
            {
                int generation = Volatile.Read(ref loadGeneration);

                foreach (var nested in nestedFontStoresSnapshot)
                {
                    if (nested is FontStore fonts)
                        generation += fonts.LoadGeneration;
                }

                return generation;
            }
        }

        private bool anyFontLoadPending
        {
            get
            {
                if (Volatile.Read(ref pendingFontLoads) > 0)
                    return true;

                foreach (var nested in nestedFontStoresSnapshot)
                {
                    if (nested is FontStore fonts && fonts.anyFontLoadPending)
                        return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Append child stores to a single threaded load task.
        /// </summary>
        private void queueLoad(IGlyphStore store)
        {
            var previousLoadStream = childStoreLoadTasks;

            // HasGlyph is false until LoadFontAsync finishes. A lookup in that window must not stick,
            // or the character stays blank after the face is ready.
            beginFontLoad();

            childStoreLoadTasks = Task.Run(async () =>
            {
                try
                {
                    if (previousLoadStream != null)
                        await previousLoadStream.ConfigureAwait(false);

                    var sw = Stopwatch.StartNew();
                    await store.LoadFontAsync().ConfigureAwait(false);
                    Logger.Log($"Loaded font {store.FontName} ({sw.ElapsedMilliseconds} ms)", level: LogLevel.Debug);
                }
                catch
                {
                    // Errors are logged by LoadFontAsync() but also propagated outwards.
                    // We can gracefully continue when loading a font fails, so the exception shouldn't trigger the unobserved exception handler of GameHost and potentially crash the game.
                }
                finally
                {
                    endFontLoad();
                }
            });
        }

        /// <summary>
        /// Drops missed lookups and publishes a new <see cref="LoadGeneration"/>.
        /// </summary>
        private void beginFontLoad()
        {
            ClearFailedCache();

            lock (glyphCacheLock)
            {
                evictNullGlyphCache();
                pendingFontLoads++;
                loadGeneration++;
            }
        }

        private void endFontLoad()
        {
            // Texture lookups that ran before the face existed are cached as null too.
            ClearFailedCache();

            lock (glyphCacheLock)
            {
                evictNullGlyphCache();
                pendingFontLoads--;
                loadGeneration++;
            }
        }

        private void evictNullGlyphCache()
        {
            evictNullGlyphCacheEntries(namespacedGlyphCache);

            lock (arrayGlyphCacheLock)
                evictNullGlyphCacheEntries(arrayGlyphCache);

            static void evictNullGlyphCacheEntries(ConcurrentDictionary<(string, int), ITexturedCharacterGlyph> cache)
            {
                foreach (var key in cache.Keys)
                {
                    if (cache.TryGetValue(key, out var glyph) && glyph == null)
                        cache.TryRemove(key, out _);
                }
            }
        }

        public override void RemoveTextureStore(IResourceStore<TextureUpload> store)
        {
            if (store is IGlyphStore gs)
            {
                lock (glyphStoreCollectionLock)
                {
                    if (glyphStores.Remove(gs))
                        glyphStoresSnapshot = [.. glyphStores];
                }

                EvictGlyphCache(name => name == gs.FontName);
            }

            base.RemoveTextureStore(store);
        }

        public override void RemoveStore(ITextureStore store)
        {
            if (store is FontStore fs)
            {
                lock (glyphStoreCollectionLock)
                {
                    if (nestedFontStores.Remove(fs))
                        nestedFontStoresSnapshot = [.. nestedFontStores];
                }
            }

            base.RemoveStore(store);
        }

        /// <summary>
        /// Drops cached glyph lookups whose font name matches <paramref name="fontNamePredicate"/>.
        /// Used when disposing temporary nested stores (e.g. dialog font previews) so stale textures are not reused.
        /// </summary>
        public void EvictGlyphCache(Func<string, bool> fontNamePredicate)
        {
            ArgumentNullException.ThrowIfNull(fontNamePredicate);

            foreach (var key in namespacedGlyphCache.Keys)
            {
                if (fontNamePredicate(key.Item1 ?? string.Empty))
                    namespacedGlyphCache.TryRemove(key, out _);
            }

            foreach (var key in arrayGlyphCache.Keys)
            {
                if (fontNamePredicate(key.Item1 ?? string.Empty))
                {
                    lock (arrayGlyphCacheLock)
                        arrayGlyphCache.TryRemove(key, out _);
                }
            }

            lock (arrayGlyphCacheLock)
                glyphTexturePool?.ReclaimUnusedRegions();
        }

        public ITexturedCharacterGlyph Get(string fontName, char character) => Get(fontName, (int)character);

        public ITexturedCharacterGlyph Get(string fontName, int codepoint)
            => get(fontName, codepoint, useGlyphTextureArray: false);

        internal ITexturedCharacterGlyph GetForSpriteText(string fontName, int codepoint, bool useGlyphTextureArray)
            => get(fontName, codepoint, useGlyphTextureArray && ensureGlyphTexturePool() != null);

        private ITexturedCharacterGlyph get(string fontName, int codepoint, bool useGlyphTextureArray)
        {
            var key = (fontName, codepoint);

            var cache = useGlyphTextureArray ? arrayGlyphCache : namespacedGlyphCache;

            if (cache.TryGetValue(key, out var existing))
            {
                // A miss recorded before the face finished loading is not a real miss.
                if (existing != null || !anyFontLoadPending)
                    return existing;

                cache.TryRemove(key, out _);
            }

            int generationAtLookup = LoadGeneration;

            foreach (var store in glyphStoresSnapshot)
            {
                if (store.FontName.EndsWith(fontName ?? string.Empty, StringComparison.Ordinal) && store.HasGlyph(codepoint))
                {
                    string textureName = codepoint <= char.MaxValue && shouldUseLiteralGlyphKey((char)codepoint)
                        ? $"{store.FontName}/{(char)codepoint}"
                        : $"{store.FontName}/{codepoint:x4}";

                    var glyphMetrics = store.Get(codepoint);
                    if (glyphMetrics == null)
                        continue;

                    if (useGlyphTextureArray && !glyphMetrics.HasColour && store is IResourceStore<TextureUpload> textureUploadStore)
                    {
                        lock (arrayGlyphCacheLock)
                        {
                            if (arrayGlyphCache.TryGetValue(key, out existing))
                                return existing;

                            GlyphCoverageUpload coverage = (store as IGlyphCoverageSource)?.GetCoverage(codepoint);

                            if (coverage != null)
                            {
                                using (coverage)
                                {
                                    if (glyphTexturePool!.TryAdd(coverage, out var directGlyph))
                                        return arrayGlyphCache[key] = new TexturedCharacterGlyph(glyphMetrics, directGlyph!, 1 / ScaleAdjust);
                                }

                                goto legacy;
                            }

                            object uploadResult = textureUploadStore.Get(textureName);

                            if (uploadResult is not TextureUpload upload)
                                continue;

                            using (upload)
                            {
                                if (!isMonochrome(upload.Data))
                                    goto legacy;

                                if (glyphTexturePool!.TryAdd(upload, out var arrayGlyph))
                                    return arrayGlyphCache[key] = new TexturedCharacterGlyph(glyphMetrics, arrayGlyph!, 1 / ScaleAdjust);
                            }
                        }
                    }

                    legacy:
                    var texture = Get(textureName);
                    if (texture == null)
                        continue;

                    return cache[key] = new TexturedCharacterGlyph(glyphMetrics, texture, 1 / ScaleAdjust);
                }
            }

            foreach (var store in nestedFontStoresSnapshot)
            {
                var glyph = store is FontStore fontStore
                    ? fontStore.GetForSpriteText(fontName, codepoint, useGlyphTextureArray)
                    : store.Get(fontName, codepoint);
                if (glyph != null)
                    return cache[key] = glyph;
            }

            lock (glyphCacheLock)
            {
                // The face may have become readable while this lookup was walking stores.
                // Leave the miss uncached so the next lookup can see it.
                if (anyFontLoadPending || LoadGeneration != generationAtLookup)
                    return null;

                return cache[key] = null;
            }
        }

        public Task<ITexturedCharacterGlyph> GetAsync(string fontName, char character) => Task.Run(() => Get(fontName, character));
        public Task<ITexturedCharacterGlyph> GetAsync(string fontName, int codepoint) => Task.Run(() => Get(fontName, codepoint));

        /// <summary>
        /// Preloads glyphs in the supplied order, yielding between batches to keep background work responsive.
        /// </summary>
        /// <param name="fontName">The font family name used for glyph lookup.</param>
        /// <param name="codepoints">The glyphs to preload. Put immediately visible glyphs first.</param>
        /// <param name="maximumBatchDuration">The maximum time spent processing each batch before yielding.</param>
        /// <param name="cancellationToken">Cancels pending work between glyphs.</param>
        /// <returns>The number of requested glyphs found and preloaded.</returns>
        public Task<int> PreloadGlyphsAsync(string fontName, IEnumerable<int> codepoints, TimeSpan maximumBatchDuration, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(fontName);
            ArgumentNullException.ThrowIfNull(codepoints);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumBatchDuration, TimeSpan.Zero);
            bool useGlyphTextureArray = UsesGlyphTextureArray;

            return Task.Run(async () =>
            {
                await glyphPreloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    var seen = new HashSet<int>();
                    var batchTimer = Stopwatch.StartNew();
                    int preloaded = 0;

                    foreach (int codepoint in codepoints)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (!seen.Add(codepoint))
                            continue;

                        if (GetForSpriteText(fontName, codepoint, useGlyphTextureArray) != null)
                            preloaded++;

                        if (batchTimer.Elapsed >= maximumBatchDuration)
                        {
                            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
                            batchTimer.Restart();
                        }
                    }

                    return preloaded;
                }
                finally
                {
                    glyphPreloadLock.Release();
                }
            }, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                base.Dispose(disposing);
            }
            finally
            {
                if (disposing && Interlocked.Exchange(ref glyphTexturePoolReleased, 1) == 0)
                {
                    lock (arrayGlyphCacheLock)
                    {
                        arrayGlyphCache.Clear();
                        glyphTexturePool?.ReclaimUnusedRegions();
                    }

                    glyphTexturePool?.Dispose();
                }
            }
        }

        private static bool isMonochrome(ReadOnlySpan<Rgba32> pixels)
        {
            foreach (Rgba32 pixel in pixels)
            {
                // RGB values in fully transparent pixels do not affect the rendered glyph.
                if (pixel.A == 0)
                    continue;

                if (pixel.R != byte.MaxValue || pixel.G != byte.MaxValue || pixel.B != byte.MaxValue)
                    return false;
            }

            return true;
        }

        private static bool shouldUseLiteralGlyphKey(char c)
            => c != '/' && !char.IsControl(c);
    }
}
