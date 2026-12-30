// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarfBuzzSharp;
using Meziantou.Framework;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Text;

namespace osu.Framework.IO.Stores
{
    public partial class FontStore : TextureStore, ITexturedGlyphLookupStore, IShapedTextGlyphLookupStore
    {
        private readonly List<IGlyphStore> glyphStores = new List<IGlyphStore>();
        private readonly List<ITexturedGlyphLookupStore> nestedFontStores = new List<ITexturedGlyphLookupStore>();
        private readonly Lock glyphStoreCollectionLock = new Lock();
        private volatile IGlyphStore[] glyphStoresSnapshot = [];
        private volatile ITexturedGlyphLookupStore[] nestedFontStoresSnapshot = [];
        private Bindable<GlyphRenderingMode> glyphRenderingMode;
        private event Action<FontStore, object, string, int, bool> glyphSourceChanged;

        private Storage cacheStorage;

        /// <summary>
        /// A local cache to avoid string allocation overhead. Can be changed to (string,char)=>string if this ever becomes an issue,
        /// but as long as we directly inherit <see cref="TextureStore"/> this is a slight optimisation.
        /// </summary>
        private readonly ConcurrentDictionary<(string, int), CachedGlyph> namespacedGlyphCache = new ConcurrentDictionary<(string, int), CachedGlyph>();

        // Concurrent lookups stay lock-free. This lock serialises atlas allocation with cache eviction.
        private readonly ConcurrentDictionary<(string, int), CachedGlyph> arrayGlyphCache = new ConcurrentDictionary<(string, int), CachedGlyph>();

        private readonly record struct CachedGlyph(ITexturedCharacterGlyph Glyph, object Source, FontStore SourceOwner, int SourcePriority, int LookupPriority);

        private readonly Lock arrayGlyphCacheLock = new Lock();
        private readonly Lock shapedGlyphCacheLock = new Lock();
        private readonly ConcurrentDictionary<(OutlineGlyphStore, uint), ITexturedCharacterGlyph> shapedGlyphCache = new ConcurrentDictionary<(OutlineGlyphStore, uint), ITexturedCharacterGlyph>();
        private readonly ConcurrentDictionary<(OutlineGlyphStore, uint), ITexturedCharacterGlyph> shapedArrayGlyphCache =
            new ConcurrentDictionary<(OutlineGlyphStore, uint), ITexturedCharacterGlyph>();
        private readonly ConcurrentDictionary<(OutlineGlyphStore, uint, bool), byte> shapedGlyphFailures = new ConcurrentDictionary<(OutlineGlyphStore, uint, bool), byte>();
        private int shapedGlyphCacheGeneration;

        private readonly SemaphoreSlim glyphPreloadLock = new SemaphoreSlim(1, 1);

        // First-fill SpriteText glyphs may be rasterised on the update thread, but only within a small budget.
        private const double glyph_load_window_milliseconds = 8;
        private const double glyph_load_budget_milliseconds = 2;

        private static readonly long glyph_load_window_ticks = (long)(glyph_load_window_milliseconds * Stopwatch.Frequency / 1000d);
        private static readonly long glyph_load_budget_ticks = (long)(glyph_load_budget_milliseconds * Stopwatch.Frequency / 1000d);

        private static long glyphLoadWindowStart;
        private static long glyphLoadChargedTicks;

        [ThreadStatic]
        private static int spriteTextGlyphLoadDepth;

        [ThreadStatic]
        private static long spriteTextGlyphWorkStart;

        private static bool glyphDrawReadySeen;
        private static long layoutChargedTicks;
        private static bool layoutBudgetSpent;

        /// <summary>
        /// True on frames after some glyph text has already been drawn,
        /// unless a screen is still filling its first glyphs.
        /// Later bursts are paced. That first fill is not, even when other chrome is already sampling the atlas.
        /// </summary>
        internal static bool ShouldPaceGlyphWork => glyphWorkWasReady && !HoldGlyphPacing;

        private static bool glyphWorkWasReady;

        private static volatile bool holdGlyphPacing;

        /// <summary>
        /// Set while any screen is still in its first glyph fill.
        /// Read on the draw thread when deciding whether a sampled atlas upload should yield.
        /// </summary>
        internal static bool HoldGlyphPacing
        {
            get => holdGlyphPacing;
            set => holdGlyphPacing = value;
        }

        internal static bool IsLayoutBudgetSpent => ShouldPaceGlyphWork && layoutBudgetSpent;

        internal static void NoteGlyphDrawReady() => glyphDrawReadySeen = true;

        internal static void ChargeLayout(long ticks)
        {
            if (!ShouldPaceGlyphWork || ticks <= 0)
                return;

            layoutChargedTicks += ticks;

            if (layoutChargedTicks >= glyph_load_budget_ticks)
                layoutBudgetSpent = true;
        }

        internal static void BeginGlyphLoadFrame()
        {
            rollGlyphLoadWindow();
            glyphWorkWasReady = glyphDrawReadySeen;
            glyphDrawReadySeen = false;
            layoutChargedTicks = 0;
            layoutBudgetSpent = false;
        }

        internal static bool IsGlyphLoadBudgetSpent
            => ThreadSafety.IsUpdateThread && glyphLoadChargedTicks >= glyph_load_budget_ticks;

        internal static bool ShouldPaceSampledGlyphUploads(bool sampledSinceLastUpload)
            => sampledSinceLastUpload && ShouldPaceGlyphWork;

        [field: ThreadStatic]
        internal static bool SpriteTextGlyphLoadWasDeferred { get; private set; }

        internal static void BeginSpriteTextGlyphLoad() => spriteTextGlyphLoadDepth++;

        internal static bool EndSpriteTextGlyphLoad()
        {
            chargeOutstandingGlyphLoad();

            bool deferred = SpriteTextGlyphLoadWasDeferred;

            if (--spriteTextGlyphLoadDepth == 0)
                SpriteTextGlyphLoadWasDeferred = false;

            return deferred;
        }

        private static bool tryReserveGlyphLoad(bool useGlyphTextureArray)
        {
            if (useGlyphTextureArray || spriteTextGlyphLoadDepth <= 0 || !ThreadSafety.IsUpdateThread)
                return true;

            chargeOutstandingGlyphLoad();

            if (glyphLoadChargedTicks >= glyph_load_budget_ticks)
            {
                SpriteTextGlyphLoadWasDeferred = true;
                return false;
            }

            spriteTextGlyphWorkStart = Stopwatch.GetTimestamp();
            return true;
        }

        private static void chargeOutstandingGlyphLoad()
        {
            if (spriteTextGlyphWorkStart == 0)
                return;

            long elapsed = Stopwatch.GetTimestamp() - spriteTextGlyphWorkStart;
            glyphLoadChargedTicks += elapsed;
            GlyphUploadDiagnostics.TotalRasterTicks += elapsed;
            spriteTextGlyphWorkStart = 0;
        }

        private static void rollGlyphLoadWindow()
        {
            long now = Stopwatch.GetTimestamp();

            if (glyphLoadWindowStart != 0 && now - glyphLoadWindowStart < glyph_load_window_ticks)
                return;

            glyphLoadWindowStart = now;
            glyphLoadChargedTicks = 0;
        }

        private readonly Lock childStoreLoadLock = new Lock();

        private volatile GlyphTexturePool glyphTexturePool;

        private int glyphTexturePoolReleased;
        private int glyphTextureArrayUnavailable;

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
            Renderer = renderer;

            Atlas?.DrainUploadsCompletely = true;
        }

        internal bool UsesGlyphTextureArray
        {
            get
            {
                if (glyphTextureArrayForcedForVisualTest)
                    return ensureGlyphTexturePool() != null;

                if (currentGlyphRenderingMode == GlyphRenderingMode.RGBAGlyph)
                    return false;

                if (currentGlyphRenderingMode == GlyphRenderingMode.Automatic && Volatile.Read(ref glyphTextureArrayUnavailable) != 0)
                    return false;

                return ensureGlyphTexturePool() != null;
            }
        }

        internal int GlyphTextureArrayFallbackCount => glyphTexturePool?.FallbackCount ?? 0;

        internal int GlyphTextureArrayGlyphCount => glyphTexturePool?.GlyphCount ?? 0;

        internal int GlyphTextureArrayPageCount => glyphTexturePool?.PageCount ?? 0;

        internal IRenderer Renderer { get; }

        internal void SetGlyphRenderingMode(Bindable<GlyphRenderingMode> renderingMode)
            => glyphRenderingMode = renderingMode;

        private GlyphRenderingMode currentGlyphRenderingMode => glyphRenderingMode?.Value ?? GlyphRenderingMode.Automatic;

        internal void EnableGlyphTextureArrayForVisualTest()
        {
            lock (arrayGlyphCacheLock)
            {
                glyphTextureArrayForcedForVisualTest = true;

                if (glyphTexturePool == null)
                    glyphTexturePool = GlyphTexturePool.CreateForVisualTest(Renderer);
            }
        }

        internal void EnableGlyphTextureArrayForVisualTest(bool generateMipmaps)
        {
            if (generateMipmaps && glyphTexturePool != null)
            {
                // Allow reruns with the same pool; historical probes compared alternate implementations that are not on this branch.
            }

            EnableGlyphTextureArrayForVisualTest();
        }

        private GlyphTexturePool ensureGlyphTexturePool()
        {
            if (!glyphTextureArrayForcedForVisualTest
                && currentGlyphRenderingMode == GlyphRenderingMode.Automatic
                && Volatile.Read(ref glyphTextureArrayUnavailable) != 0)
                return null;

            if (glyphTexturePool != null)
            {
                if (!glyphTextureArrayForcedForVisualTest
                    && !GlyphTextureArrayPolicy.ShouldUseSharedPool(Renderer, currentGlyphRenderingMode))
                    return glyphTextureArrayUnavailableForMode();

                return glyphTexturePool;
            }

            if (Volatile.Read(ref glyphTexturePoolReleased) != 0)
                return glyphTextureArrayUnavailableForMode();

            GlyphRenderingMode poolMode = glyphTextureArrayForcedForVisualTest ? GlyphRenderingMode.R8Glyph : currentGlyphRenderingMode;

            if (!GlyphTextureArrayPolicy.ShouldUseSharedPool(Renderer, poolMode))
                return glyphTextureArrayUnavailableForMode();

            lock (arrayGlyphCacheLock)
            {
                if (glyphTexturePool == null && glyphTexturePoolReleased == 0)
                    glyphTexturePool = GlyphTexturePool.Create(Renderer, poolMode);

                return glyphTexturePool ?? glyphTextureArrayUnavailableForMode();
            }
        }

        private GlyphTexturePool glyphTextureArrayUnavailableForMode()
        {
            if (currentGlyphRenderingMode == GlyphRenderingMode.R8Glyph && !glyphTextureArrayForcedForVisualTest)
                throw new NotSupportedException($"R8 glyph rendering is unavailable for {Renderer.GetType().Name}.");

            return null;
        }

        public override void AddTextureSource(IResourceStore<TextureUpload> store)
        {
            if (store is IGlyphStore gs)
            {
                if (gs is RawCachingGlyphStore raw && raw.CacheStorage == null)
                    raw.CacheStorage = cacheStorage;
            }

            base.AddTextureSource(store);

            if (store is IGlyphStore glyphStore)
                addGlyphStore(glyphStore, load: true);
        }

        internal void AddSystemFontStore(IGlyphStore store)
        {
            if (store is not IResourceStore<TextureUpload> textureStore)
                throw new ArgumentException("A system font store must also provide texture uploads.", nameof(store));

            if (store is RawCachingGlyphStore raw && raw.CacheStorage == null)
                raw.CacheStorage = cacheStorage;

            base.AddTextureSource(textureStore);
            addGlyphStore(store, load: false);
        }

        internal void RemoveSystemFontStore(IGlyphStore store)
        {
            if (store is IResourceStore<TextureUpload> textureStore)
                RemoveTextureStore(textureStore);
        }

        private void addGlyphStore(IGlyphStore store, bool load)
        {
            int sourcePriority;

            lock (glyphStoreCollectionLock)
            {
                if (glyphStores.Contains(store))
                    return;

                sourcePriority = glyphStores.Count;
                glyphStores.Add(store);
                glyphStoresSnapshot = [.. glyphStores];
            }

            shiftCachedLookupPriorities(sourcePriority, 1);
            invalidateGlyphLookupCache(store.FontName, store, this, sourcePriority, sourcePriority, mayShadow: !load, invalidateMisses: true);
            ClearCachedTexturesForResourcePrefix($"{store.FontName}/");

            if (load)
                queueLoad(store);
        }

        public override void AddStore(ITextureStore store)
        {
            int nestedIndex = -1;
            bool shiftsFallbackPriority = false;

            switch (store)
            {
                case FontStore fs:
                    // if null, share the main store's atlas.
                    fs.Atlas ??= Atlas;
                    fs.cacheStorage ??= cacheStorage;
                    fs.SetGlyphRenderingMode(glyphRenderingMode);
                    fs.glyphSourceChanged += onNestedGlyphSourceChanged;

                    lock (glyphStoreCollectionLock)
                    {
                        nestedIndex = insertNestedStore(fs, out shiftsFallbackPriority);
                    }

                    break;

                case ITexturedGlyphLookupStore gs:
                    lock (glyphStoreCollectionLock)
                    {
                        nestedIndex = insertNestedStore(gs, out shiftsFallbackPriority);
                    }

                    break;
            }

            base.AddStore(store);

            if (nestedIndex >= 0)
            {
                int sourcePriority = glyphStoresSnapshot.Length + nestedIndex;
                int lookupPriority = shiftsFallbackPriority ? sourcePriority - 1 : sourcePriority;
                invalidateGlyphLookupCache(null, store, this, sourcePriority, lookupPriority, mayShadow: true, invalidateMisses: true);
            }
        }

        private int insertNestedStore(ITexturedGlyphLookupStore store, out bool shiftsFallbackPriority)
        {
            int fallbackIndex = nestedFontStores.FindIndex(static nested => nested is SystemFontFallbackStore);
            shiftsFallbackPriority = fallbackIndex >= 0 && store is not SystemFontFallbackStore;
            int index = shiftsFallbackPriority ? fallbackIndex : nestedFontStores.Count;

            // The fallback is lowest priority even when derived games add font stores after base initialization.
            nestedFontStores.Insert(index, store);
            nestedFontStoresSnapshot = [.. nestedFontStores];
            return index;
        }

        private void onNestedGlyphSourceChanged(FontStore sourceOwner, object source, string fontName, int sourcePriority, bool mayShadow)
        {
            int nestedIndex = Array.IndexOf(nestedFontStoresSnapshot, sourceOwner);

            if (nestedIndex < 0)
                return;

            int lookupPriority = glyphStoresSnapshot.Length + nestedIndex;
            invalidateGlyphLookupCache(fontName, source, sourceOwner, sourcePriority, lookupPriority, mayShadow, invalidateMisses: true);
        }

        private Task childStoreLoadTasks;

        private readonly Lock glyphCacheLock = new Lock();

        private int pendingFontLoads;

        private int loadGeneration;

        /// <summary>
        /// Bumps when a glyph store starts or finishes loading, including nested stores.
        /// Text that looked up glyphs too early compares this and rebuilds.
        /// </summary>
        internal int LoadGeneration => Volatile.Read(ref loadGeneration);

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
            lock (childStoreLoadLock)
            {
                var previousLoadStream = childStoreLoadTasks;

                // HasGlyph is false until LoadFontAsync finishes. A lookup in that window must not stick,
                // or the character stays blank after the face is ready.
                int sourcePriority = Array.IndexOf(glyphStoresSnapshot, store);
                beginFontLoad(store.FontName, store, sourcePriority);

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
                        endFontLoad(store.FontName, store, sourcePriority);
                    }
                });
            }
        }

        /// <summary>
        /// Drops missed lookups and publishes a new <see cref="LoadGeneration"/>.
        /// </summary>
        private void beginFontLoad(string fontName, IGlyphStore store, int sourcePriority)
        {
            Interlocked.Increment(ref pendingFontLoads);
            invalidateGlyphLookupCache(fontName, store, this, sourcePriority, sourcePriority, mayShadow: false, invalidateMisses: true);
        }

        private void endFontLoad(string fontName, IGlyphStore store, int sourcePriority)
        {
            Interlocked.Decrement(ref pendingFontLoads);
            invalidateGlyphLookupCache(fontName, store, this, sourcePriority, sourcePriority, mayShadow: true, invalidateMisses: true);
        }

        private void invalidateGlyphLookupCache(string fontName, object source, FontStore sourceOwner, int sourcePriority, int lookupPriority, bool mayShadow, bool invalidateMisses)
        {
            int generation = Interlocked.Increment(ref loadGeneration);
            invalidateShapedGlyphCache(generation);

            lock (glyphCacheLock)
            {
                foreach (var key in namespacedGlyphCache.Keys)
                {
                    if (namespacedGlyphCache.TryGetValue(key, out var cached)
                        && shouldInvalidateGlyph(cached, key.Item1, fontName, source, sourceOwner, sourcePriority, lookupPriority, mayShadow, invalidateMisses))
                        namespacedGlyphCache.TryRemove(key, out _);
                }

                lock (arrayGlyphCacheLock)
                {
                    foreach (var key in arrayGlyphCache.Keys)
                    {
                        if (arrayGlyphCache.TryGetValue(key, out var cached)
                            && shouldInvalidateGlyph(cached, key.Item1, fontName, source, sourceOwner, sourcePriority, lookupPriority, mayShadow, invalidateMisses))
                            arrayGlyphCache.TryRemove(key, out _);
                    }

                    reclaimUnusedGlyphRegions();
                }
            }

            ClearFailedCache();
            clearLodGlyphCaches();
            glyphSourceChanged?.Invoke(this, source, fontName, lookupPriority, mayShadow);
        }

        private static bool shouldInvalidateGlyph(CachedGlyph cached,
                                                  string requestedFontName,
                                                  string changedFontName,
                                                  object changedSource,
                                                  FontStore sourceOwner,
                                                  int sourcePriority,
                                                  int lookupPriority,
                                                  bool mayShadow,
                                                  bool invalidateMisses)
        {
            if (!isAffectedGlyphLookup(changedFontName, requestedFontName))
                return false;

            if (cached.Glyph == null)
                return invalidateMisses;

            return ReferenceEquals(cached.Source, changedSource)
                   || (ReferenceEquals(cached.SourceOwner, sourceOwner) && cached.SourcePriority == sourcePriority)
                   || (mayShadow && ReferenceEquals(cached.SourceOwner, sourceOwner) && cached.SourcePriority > sourcePriority)
                   || (mayShadow && cached.LookupPriority > lookupPriority);
        }

        private void invalidateShapedGlyphCache(int generation)
        {
            lock (shapedGlyphCacheLock)
            {
                if (LoadGeneration != generation)
                    return;

                shapedGlyphCache.Clear();
                shapedArrayGlyphCache.Clear();
                shapedGlyphFailures.Clear();
                Volatile.Write(ref shapedGlyphCacheGeneration, generation);
            }
        }

        private void removeCachedEntriesForSource(string fontName, object source, FontStore sourceOwner, int sourcePriority, int lookupPriority)
        {
            int generation = Interlocked.Increment(ref loadGeneration);
            invalidateShapedGlyphCache(generation);

            lock (glyphCacheLock)
            {
                foreach (var key in namespacedGlyphCache.Keys)
                {
                    if (!isAffectedGlyphLookup(fontName, key.Item1))
                        continue;

                    if (namespacedGlyphCache.TryGetValue(key, out var cached)
                        && (ReferenceEquals(cached.Source, source)
                            || (ReferenceEquals(cached.SourceOwner, sourceOwner) && cached.SourcePriority == sourcePriority)
                            || cached.LookupPriority == lookupPriority))
                        namespacedGlyphCache.TryRemove(key, out _);
                }

                lock (arrayGlyphCacheLock)
                {
                    foreach (var key in arrayGlyphCache.Keys)
                    {
                        if (!isAffectedGlyphLookup(fontName, key.Item1))
                            continue;

                        if (arrayGlyphCache.TryGetValue(key, out var cached)
                            && (ReferenceEquals(cached.Source, source)
                                || (ReferenceEquals(cached.SourceOwner, sourceOwner) && cached.SourcePriority == sourcePriority)
                                || cached.LookupPriority == lookupPriority))
                            arrayGlyphCache.TryRemove(key, out _);
                    }

                    reclaimUnusedGlyphRegions();
                }
            }

            ClearFailedCache();
            clearLodGlyphCaches();
            glyphSourceChanged?.Invoke(this, source, fontName, lookupPriority, false);
        }

        private void removeNestedFontStoreEntries(object source, int lookupPriority)
        {
            int generation = Interlocked.Increment(ref loadGeneration);
            invalidateShapedGlyphCache(generation);

            lock (glyphCacheLock)
            {
                removeNestedFontStoreEntries(namespacedGlyphCache, source, lookupPriority);

                lock (arrayGlyphCacheLock)
                {
                    removeNestedFontStoreEntries(arrayGlyphCache, source, lookupPriority);
                    reclaimUnusedGlyphRegions();
                }
            }

            ClearFailedCache();
            clearLodGlyphCaches();
            glyphSourceChanged?.Invoke(this, source, null, lookupPriority, false);
        }

        private static void removeNestedFontStoreEntries(ConcurrentDictionary<(string, int), CachedGlyph> cache, object source, int lookupPriority)
        {
            foreach (var key in cache.Keys)
            {
                if (!cache.TryGetValue(key, out var cached))
                    continue;

                if (ReferenceEquals(cached.Source, source)
                    || ReferenceEquals(cached.SourceOwner, source)
                    || cached.LookupPriority == lookupPriority)
                    cache.TryRemove(key, out _);
            }
        }

        private void shiftCachedLookupPriorities(int priority, int adjustment)
        {
            lock (glyphCacheLock)
                shiftCachedLookupPriorities(namespacedGlyphCache, priority, adjustment);

            lock (arrayGlyphCacheLock)
                shiftCachedLookupPriorities(arrayGlyphCache, priority, adjustment);
        }

        private void shiftCachedLookupPriorities(ConcurrentDictionary<(string, int), CachedGlyph> cache, int priority, int adjustment)
        {
            foreach (var (key, cached) in cache)
            {
                bool shouldShift = adjustment > 0 ? cached.LookupPriority >= priority : cached.LookupPriority > priority;
                int lookupPriority = shouldShift ? cached.LookupPriority + adjustment : cached.LookupPriority;
                int sourcePriority = cached.SourcePriority;

                if (ReferenceEquals(cached.SourceOwner, this)
                    && (adjustment > 0 ? sourcePriority >= priority : sourcePriority > priority))
                    sourcePriority += adjustment;

                if (lookupPriority != cached.LookupPriority || sourcePriority != cached.SourcePriority)
                    cache.TryUpdate(key, cached with { LookupPriority = lookupPriority, SourcePriority = sourcePriority }, cached);
            }
        }

        private static bool isAffectedGlyphLookup(string changedFontName, string requestedFontName)
            => changedFontName == null || changedFontName.EndsWith(requestedFontName ?? string.Empty, StringComparison.Ordinal);

        private void reclaimUnusedGlyphRegions()
        {
            if (Volatile.Read(ref glyphTexturePoolReleased) == 0)
                glyphTexturePool?.ReclaimUnusedRegions();
        }

        public override void RemoveTextureStore(IResourceStore<TextureUpload> store)
        {
            bool removedGlyphStore = false;
            int removedPriority = -1;

            if (store is IGlyphStore gs)
            {
                lock (glyphStoreCollectionLock)
                {
                    removedPriority = glyphStores.IndexOf(gs);
                    removedGlyphStore = glyphStores.Remove(gs);

                    if (removedGlyphStore)
                        glyphStoresSnapshot = [.. glyphStores];
                }
            }

            base.RemoveTextureStore(store);

            if (removedGlyphStore)
            {
                var glyphStore = (IGlyphStore)store;
                removeColourEmojiGlyphStore(glyphStore);
                removeCachedEntriesForSource(glyphStore.FontName, glyphStore, this, removedPriority, removedPriority);
                shiftCachedLookupPriorities(removedPriority, -1);
                ClearCachedTexturesForResourcePrefix($"{glyphStore.FontName}/");
            }
        }

        public override void RemoveStore(ITextureStore store)
        {
            bool removedNestedFontStore = false;
            int nestedIndex = -1;

            if (store is ITexturedGlyphLookupStore glyphStore)
            {
                lock (glyphStoreCollectionLock)
                {
                    nestedIndex = nestedFontStores.IndexOf(glyphStore);
                    removedNestedFontStore = nestedFontStores.Remove(glyphStore);

                    if (removedNestedFontStore)
                        nestedFontStoresSnapshot = [.. nestedFontStores];
                }

                if (store is FontStore fs)
                    fs.glyphSourceChanged -= onNestedGlyphSourceChanged;
            }

            base.RemoveStore(store);

            if (removedNestedFontStore)
            {
                int lookupPriority = glyphStoresSnapshot.Length + nestedIndex;
                removeNestedFontStoreEntries(store, lookupPriority);
                shiftCachedLookupPriorities(lookupPriority, -1);
            }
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

            lock (shapedGlyphCacheLock)
            {
                foreach (var key in shapedGlyphCache.Keys)
                {
                    if (fontNamePredicate(key.Item1.FontName))
                        shapedGlyphCache.TryRemove(key, out _);
                }

                foreach (var key in shapedArrayGlyphCache.Keys)
                {
                    if (fontNamePredicate(key.Item1.FontName))
                        shapedArrayGlyphCache.TryRemove(key, out _);
                }

                foreach (var key in shapedGlyphFailures.Keys)
                {
                    if (fontNamePredicate(key.Item1.FontName))
                        shapedGlyphFailures.TryRemove(key, out _);
                }
            }

            lock (arrayGlyphCacheLock)
                reclaimUnusedGlyphRegions();

            clearLodGlyphCaches();
        }

        public ITexturedCharacterGlyph Get(string fontName, char character) => Get(fontName, (int)character);

        public ITexturedCharacterGlyph Get(string fontName, int codepoint)
            => get(fontName, codepoint, useGlyphTextureArray: false, out _, out _);

        internal virtual bool TryShapeText(string fontName, string text, out ShapedText shapedText)
            => tryShapeText(fontName, text, requestedParagraphLevel: null, out shapedText);

        internal virtual bool TryShapeText(string fontName, string text, int paragraphLevel, out ShapedText shapedText)
            => tryShapeText(fontName, text, paragraphLevel, out shapedText);

        private bool tryShapeText(string fontName, string text, int? requestedParagraphLevel, out ShapedText shapedText)
        {
            shapedText = null;

            if (string.IsNullOrEmpty(text))
                return false;

            if (text.IndexOfAny(['\r', '\n']) < 0)
                return tryShapeParagraph(fontName, text, requestedParagraphLevel, out shapedText);

            var glyphs = new List<ShapedTextGlyph>(text.Length);
            int paragraphStart = 0;
            int pendingNewLines = 0;
            int nextClusterId = 0;
            int paragraphLevel = requestedParagraphLevel ?? 0;
            bool hasParagraphLevel = false;
            bool containsUnshapedGlyphs = false;

            while (true)
            {
                int separatorOffset = text.AsSpan(paragraphStart).IndexOfAny('\r', '\n');
                int paragraphEnd = separatorOffset < 0 ? text.Length : paragraphStart + separatorOffset;
                string paragraphText = text[paragraphStart..paragraphEnd];

                if (!string.IsNullOrEmpty(paragraphText))
                {
                    if (!tryShapeParagraph(fontName, paragraphText, requestedParagraphLevel, out ShapedText paragraph))
                        return false;

                    if (!hasParagraphLevel && paragraph.Glyphs.Count > 0)
                    {
                        paragraphLevel = paragraph.Glyphs[0].ParagraphLevel;
                        hasParagraphLevel = true;
                    }

                    containsUnshapedGlyphs |= paragraph.ContainsUnshapedGlyphs;

                    int previousLocalCluster = -1;
                    int currentClusterId = 0;
                    bool isFirstGlyph = true;

                    foreach (ShapedTextGlyph glyph in paragraph.Glyphs)
                    {
                        if (glyph.ClusterId != previousLocalCluster)
                        {
                            currentClusterId = ++nextClusterId;
                            previousLocalCluster = glyph.ClusterId;
                        }

                        glyphs.Add(glyph with
                        {
                            Cluster = glyph.Cluster + paragraphStart,
                            ClusterEnd = glyph.ClusterEnd + paragraphStart,
                            ClusterId = currentClusterId,
                            NewLinesBefore = isFirstGlyph ? pendingNewLines : 0,
                        });

                        isFirstGlyph = false;
                    }

                    if (paragraph.Glyphs.Count > 0)
                        pendingNewLines = 0;
                }

                if (separatorOffset < 0)
                    break;

                char separator = text[paragraphEnd];
                paragraphStart = paragraphEnd + 1;

                if (separator == '\r' && paragraphStart < text.Length && text[paragraphStart] == '\n')
                    paragraphStart++;

                pendingNewLines++;
            }

            shapedText = new ShapedText(
                glyphs,
                text,
                paragraphLevel,
                containsUnshapedGlyphs: containsUnshapedGlyphs,
                trailingNewLines: pendingNewLines);
            return true;
        }

        private bool tryShapeParagraph(string fontName, string text, int? requestedParagraphLevel, out ShapedText shapedText)
        {
            shapedText = null;

            if (string.IsNullOrEmpty(text))
                return false;

            byte[] bidiLevelBuffer = ArrayPool<byte>.Shared.Rent(text.Length);

            try
            {
                Span<byte> bidiLevels = bidiLevelBuffer.AsSpan(0, text.Length);
                UnicodeBidiDirection paragraphDirection = requestedParagraphLevel switch
                {
                    0 => UnicodeBidiDirection.LeftToRight,
                    1 => UnicodeBidiDirection.RightToLeft,
                    _ => UnicodeBidiDirection.Auto,
                };
                int paragraphLevel = UnicodeBidi.ResolveLevels(text.AsSpan(), paragraphDirection, bidiLevels);
                var scriptRuns = new List<UnicodeScriptRun>();
                var sourcedGlyphs = new List<(FontStore Owner, OutlineGlyphStore Source, ShapedGlyphData Glyph, int Codepoint)>(text.Length);

                foreach (UnicodeScriptRun scriptRun in Unicode.EnumerateScriptRuns(text.AsSpan()))
                    scriptRuns.Add(scriptRun);

                var runs = new List<FontShapingRun>();
                int scriptRunIndex = 0;

                foreach (Range clusterRange in Unicode.EnumerateGraphemeClusters(text.AsSpan()))
                {
                    int start = clusterRange.Start.GetOffset(text.Length);
                    int end = clusterRange.End.GetOffset(text.Length);

                    bool hasRenderableCodepoint = false;

                    foreach (Rune rune in text.AsSpan(start, end - start).EnumerateRunes())
                    {
                        if (UnicodeProperties.IsDefaultIgnorable(rune.Value))
                            continue;

                        hasRenderableCodepoint = true;
                        break;
                    }

                    if (!hasRenderableCodepoint)
                        continue;

                    if (!TrySelectOutlineGlyphStoreForCluster(fontName, text, start, end - start, out FontStore owner, out OutlineGlyphStore source))
                    {
                        appendFallbackCluster(fontName, text, start, end, bidiLevels[start], paragraphLevel, sourcedGlyphs);
                        continue;
                    }

                    while (scriptRunIndex + 1 < scriptRuns.Count
                           && scriptRuns[scriptRunIndex].Index + scriptRuns[scriptRunIndex].Length <= start)
                        scriptRunIndex++;

                    UnicodeScriptRun scriptRun = scriptRuns[scriptRunIndex];
                    Script script = Script.Parse(UnicodeScripts.GetIso15924Code(scriptRun.Script));
                    byte bidiLevel = bidiLevels[start];
                    Direction direction = (bidiLevel & 1) == 0 ? Direction.LeftToRight : Direction.RightToLeft;

                    if (runs.Count > 0
                        && ReferenceEquals(runs[^1].Owner, owner)
                        && ReferenceEquals(runs[^1].Source, source)
                        && runs[^1].Script == script
                        && runs[^1].BidiLevel == bidiLevel
                        && runs[^1].Start + runs[^1].Length == start)
                    {
                        FontShapingRun previous = runs[^1];
                        runs[^1] = previous with { Length = previous.Length + end - start };
                    }
                    else
                    {
                        runs.Add(new FontShapingRun(owner, source, start, end - start, script, direction, bidiLevel));
                    }
                }

                foreach (FontShapingRun run in runs)
                {
                    IReadOnlyList<ShapedGlyphData> glyphs = run.Source.Shape(text, run.Start, run.Length, run.Script, run.Direction, bidiLevels, paragraphLevel);

                    if (glyphs == null)
                    {
                        foreach (Range clusterRange in Unicode.EnumerateGraphemeClusters(text.AsSpan(run.Start, run.Length)))
                        {
                            int clusterStart = run.Start + clusterRange.Start.GetOffset(run.Length);
                            int clusterEnd = run.Start + clusterRange.End.GetOffset(run.Length);
                            appendFallbackCluster(fontName, text, clusterStart, clusterEnd, bidiLevels[clusterStart], paragraphLevel, sourcedGlyphs);
                        }

                        continue;
                    }

                    foreach (ShapedGlyphData glyph in glyphs)
                    {
                        int codepoint = Rune.GetRuneAt(text, glyph.Cluster).Value;
                        sourcedGlyphs.Add((run.Owner, run.Source, glyph, codepoint));
                    }
                }

                sourcedGlyphs.Sort(static (left, right) =>
                {
                    int clusterComparison = left.Glyph.Cluster.CompareTo(right.Glyph.Cluster);
                    return clusterComparison != 0 ? clusterComparison : left.Glyph.Sequence.CompareTo(right.Glyph.Sequence);
                });

                var shapedGlyphs = new List<ShapedTextGlyph>(sourcedGlyphs.Count);
                int clusterId = 0;
                int previousCluster = -1;

                for (int start = 0; start < sourcedGlyphs.Count;)
                {
                    int end = start + 1;
                    int cluster = sourcedGlyphs[start].Glyph.Cluster;

                    while (end < sourcedGlyphs.Count && sourcedGlyphs[end].Glyph.Cluster == cluster)
                        end++;

                    if (cluster != previousCluster)
                    {
                        clusterId++;
                        previousCluster = cluster;
                    }

                    int clusterEnd = end < sourcedGlyphs.Count ? sourcedGlyphs[end].Glyph.Cluster : text.Length;

                    for (int i = start; i < end; i++)
                    {
                        var sourcedGlyph = sourcedGlyphs[i];
                        ShapedGlyphData glyph = sourcedGlyph.Glyph;

                        shapedGlyphs.Add(new ShapedTextGlyph(
                            sourcedGlyph.Owner,
                            sourcedGlyph.Source,
                            glyph.GlyphIndex,
                            sourcedGlyph.Codepoint,
                            cluster,
                            clusterEnd,
                            clusterId,
                            glyph.BidiLevel,
                            paragraphLevel,
                            glyph.XAdvance,
                            glyph.YAdvance,
                            glyph.XOffset,
                            glyph.YOffset));
                    }

                    start = end;
                }

                shapedText = new ShapedText(
                    shapedGlyphs,
                    text,
                    paragraphLevel,
                    containsUnshapedGlyphs: sourcedGlyphs.Exists(static glyph => glyph.Source == null));
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bidiLevelBuffer);
            }
        }

        private void appendFallbackCluster(
            string fontName,
            string text,
            int start,
            int end,
            byte bidiLevel,
            int paragraphLevel,
            List<(FontStore Owner, OutlineGlyphStore Source, ShapedGlyphData Glyph, int Codepoint)> sourcedGlyphs)
        {
            foreach (Rune rune in text.AsSpan(start, end - start).EnumerateRunes())
            {
                if (UnicodeProperties.IsDefaultIgnorable(rune.Value))
                    continue;

                FontStore glyphOwner = this;
                float xAdvance = 0;

                if (tryGetGlyphMetrics(fontName, rune.Value, out FontStore metricsOwner, out CharacterGlyph metrics))
                {
                    glyphOwner = metricsOwner;
                    xAdvance = metrics.XAdvance * metricsOwner.ScaleAdjust;
                }

                sourcedGlyphs.Add((
                    glyphOwner,
                    null!,
                    new ShapedGlyphData(0, start, 0, bidiLevel, paragraphLevel, sourcedGlyphs.Count, xAdvance, 0, 0, 0),
                    rune.Value));
            }
        }

        private bool tryGetGlyphMetrics(string fontName, int codepoint, out FontStore owner, out CharacterGlyph metrics)
        {
            owner = this;
            metrics = null;

            if (UnicodeProperties.IsDefaultIgnorable(codepoint))
                return false;

            string glyphLookupFontName = resolveSystemFontGlyphLookupName(fontName);
            IGlyphStore[] currentGlyphStores = glyphStoresSnapshot;
            IGlyphStore glyphStore = findGlyphStore(
                currentGlyphStores,
                glyphLookupFontName,
                codepoint,
                shouldPreferColourEmojiFromDedicatedStores(fontName, glyphLookupFontName, codepoint));

            CharacterGlyph cachedMetrics = glyphStore?.Get(codepoint);

            if (cachedMetrics != null)
            {
                metrics = cachedMetrics;
                return true;
            }

            foreach (ITexturedGlyphLookupStore nestedStore in nestedFontStoresSnapshot)
            {
                if (nestedStore is FontStore nestedFontStore
                    && nestedFontStore.tryGetGlyphMetrics(fontName, codepoint, out owner, out metrics))
                    return true;
            }

            owner = this;
            metrics = null;
            return false;
        }

        internal virtual bool TrySelectOutlineGlyphStoreForCluster(
            string fontName,
            string text,
            int start,
            int length,
            out FontStore owner,
            out OutlineGlyphStore outlineGlyphStore)
        {
            owner = null;
            outlineGlyphStore = null;

            string glyphLookupFontName = resolveSystemFontGlyphLookupName(fontName);
            IGlyphStore[] currentGlyphStores = glyphStoresSnapshot;
            int[] rentedCodepoints = null;
            Span<int> codepoints = length <= 64
                ? stackalloc int[length]
                : (rentedCodepoints = ArrayPool<int>.Shared.Rent(length));
            int codepointCount = 0;
            int primaryCodepoint = -1;

            try
            {
                foreach (Rune rune in text.AsSpan(start, length).EnumerateRunes())
                {
                    int codepoint = rune.Value;

                    if (UnicodeProperties.IsDefaultIgnorable(codepoint))
                        continue;

                    primaryCodepoint = primaryCodepoint < 0 ? codepoint : primaryCodepoint;
                    codepoints[codepointCount++] = codepoint;
                }

                if (primaryCodepoint < 0)
                    return false;

                IGlyphStore firstGlyphStore = findGlyphStore(
                    currentGlyphStores,
                    glyphLookupFontName,
                    primaryCodepoint,
                    shouldPreferColourEmojiFromDedicatedStores(fontName, glyphLookupFontName, primaryCodepoint));

                if (firstGlyphStore is not null and not OutlineGlyphStore)
                    return false;

                foreach (IGlyphStore glyphStore in currentGlyphStores)
                {
                    if (glyphStore is not OutlineGlyphStore candidate
                        || !isGlyphStoreCandidate(glyphStore, glyphLookupFontName, primaryCodepoint, fontName))
                        continue;

                    if (!candidateHasGlyphs(candidate, codepoints[..codepointCount]))
                        continue;

                    owner = this;
                    outlineGlyphStore = candidate;
                    return true;
                }

                foreach (ITexturedGlyphLookupStore nestedStore in nestedFontStoresSnapshot)
                {
                    if (nestedStore is not FontStore nestedFontStore)
                        return false;

                    if (nestedFontStore.TrySelectOutlineGlyphStoreForCluster(fontName, text, start, length, out owner, out outlineGlyphStore))
                        return true;

                    if (nestedFontStore.HasGlyphSourceForCodepoint(fontName, primaryCodepoint))
                        return false;
                }

                return false;
            }
            finally
            {
                if (rentedCodepoints != null)
                    ArrayPool<int>.Shared.Return(rentedCodepoints);
            }
        }

        private bool isGlyphStoreCandidate(IGlyphStore glyphStore, string glyphLookupFontName, int primaryCodepoint, string fontName)
        {
            bool fontNameMatches = glyphStore.FontName.EndsWith(glyphLookupFontName ?? string.Empty, StringComparison.Ordinal);
            bool useColourEmojiStore = shouldPreferColourEmojiFromDedicatedStores(
                                           fontName,
                                           glyphLookupFontName,
                                           primaryCodepoint)
                                       && isColourEmojiGlyphStore(glyphStore);

            return fontNameMatches || useColourEmojiStore;
        }

        private static bool candidateHasGlyphs(IGlyphStore glyphStore, ReadOnlySpan<int> codepoints)
        {
            foreach (int codepoint in codepoints)
            {
                if (!glyphStore.HasGlyph(codepoint))
                    return false;
            }

            return true;
        }

        internal virtual bool HasGlyphSourceForCodepoint(string fontName, int codepoint)
        {
            if (UnicodeProperties.IsDefaultIgnorable(codepoint))
                return false;

            string glyphLookupFontName = resolveSystemFontGlyphLookupName(fontName);

            if (findGlyphStore(
                    glyphStoresSnapshot,
                    glyphLookupFontName,
                    codepoint,
                    shouldPreferColourEmojiFromDedicatedStores(fontName, glyphLookupFontName, codepoint)) != null)
                return true;

            foreach (ITexturedGlyphLookupStore nestedStore in nestedFontStoresSnapshot)
            {
                if (nestedStore is not FontStore nestedFontStore || nestedFontStore.HasGlyphSourceForCodepoint(fontName, codepoint))
                    return true;
            }

            return false;
        }

        bool IShapedTextGlyphLookupStore.TryShapeText(string fontName, string text, out ShapedText shapedText)
            => TryShapeText(fontName, text, out shapedText);

        bool IShapedTextGlyphLookupStore.TryShapeText(string fontName, string text, int paragraphLevel, out ShapedText shapedText)
            => TryShapeText(fontName, text, paragraphLevel, out shapedText);

        bool IShapedTextGlyphLookupStore.UseGlyphTextureArray => false;

        ITexturedCharacterGlyph IShapedTextGlyphLookupStore.GetShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray)
            => glyph.Owner.getShapedGlyph(glyph, useGlyphTextureArray);

        bool IShapedTextGlyphLookupStore.TryGetCachedShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray)
            => glyph.Source != null && glyph.Owner.hasCachedShapedGlyph(glyph, useGlyphTextureArray);

        private ITexturedCharacterGlyph getShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray)
        {
            if (glyph.Source == null)
                return null;

            ITexturedCharacterGlyph baseGlyph = useGlyphTextureArray
                ? getCachedShapedBaseGlyph(glyph.Source, glyph.GlyphIndex, useGlyphTextureArray)
                : getShapedBaseGlyph(glyph.Source, glyph.GlyphIndex, glyph.Codepoint, useGlyphTextureArray);

            return baseGlyph;
        }

        internal ITexturedCharacterGlyph GetCachedShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray)
            => GetCachedShapedGlyph(glyph, useGlyphTextureArray, 0);

        internal ITexturedCharacterGlyph GetCachedShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray, int rasterResolution)
        {
            if (glyph.Source == null)
                return null;

            if (rasterResolution > 0)
                return glyph.Owner.getCachedLodShapedGlyph(glyph.Source, glyph.GlyphIndex, useGlyphTextureArray, rasterResolution);

            return glyph.Owner.getCachedShapedBaseGlyph(glyph.Source, glyph.GlyphIndex, useGlyphTextureArray);
        }

        private ITexturedCharacterGlyph getCachedShapedBaseGlyph(OutlineGlyphStore source, uint glyphIndex, bool useGlyphTextureArray)
        {
            int generation = LoadGeneration;

            if (!isShapedGlyphCacheCurrent(generation))
                return null;

            var key = (source, glyphIndex);
            var cache = useGlyphTextureArray ? shapedArrayGlyphCache : shapedGlyphCache;
            var alternateCache = useGlyphTextureArray ? shapedGlyphCache : shapedArrayGlyphCache;

            lock (shapedGlyphCacheLock)
            {
                if (!isShapedGlyphCacheCurrent(generation))
                    return null;

                if (cache.TryGetValue(key, out ITexturedCharacterGlyph cached))
                {
                    if (!isLegacyShapedGlyphInExplicitR8Mode(cached, useGlyphTextureArray))
                        return cached;

                    cache.TryRemove(new KeyValuePair<(OutlineGlyphStore, uint), ITexturedCharacterGlyph>(key, cached));
                }

                if (!isShapedGlyphCacheCurrent(generation))
                    return null;

                if (alternateCache.TryGetValue(key, out ITexturedCharacterGlyph alternate)
                    && alternate.Texture is not GlyphAtlasRegion
                    && !isLegacyShapedGlyphInExplicitR8Mode(alternate, useGlyphTextureArray))
                    return isShapedGlyphCacheCurrent(generation) ? alternate : null;

                return null;
            }
        }

        private bool isShapedGlyphCacheCurrent(int generation)
            => LoadGeneration == generation && Volatile.Read(ref shapedGlyphCacheGeneration) == generation;

        internal bool AreShapedGlyphCachesReady => isShapedGlyphCacheCurrent(LoadGeneration);

        private bool hasCachedShapedGlyph(ShapedTextGlyph glyph, bool useGlyphTextureArray)
        {
            if (glyph.Source == null)
                return false;

            int generation = LoadGeneration;
            if (!isShapedGlyphCacheCurrent(generation))
                return false;

            var key = (glyph.Source, glyph.GlyphIndex);
            var cache = useGlyphTextureArray ? shapedArrayGlyphCache : shapedGlyphCache;
            var alternateCache = useGlyphTextureArray ? shapedGlyphCache : shapedArrayGlyphCache;

            lock (shapedGlyphCacheLock)
            {
                if (!isShapedGlyphCacheCurrent(loadGeneration))
                    return false;

                if (cache.TryGetValue(key, out ITexturedCharacterGlyph cached))
                {
                    if (!isShapedGlyphCacheCurrent(loadGeneration))
                        return false;

                    if (!isLegacyShapedGlyphInExplicitR8Mode(cached, useGlyphTextureArray))
                        return true;

                    cache.TryRemove(new KeyValuePair<(OutlineGlyphStore, uint), ITexturedCharacterGlyph>(key, cached));
                }

                if (!isShapedGlyphCacheCurrent(loadGeneration))
                    return false;

                if (alternateCache.TryGetValue(key, out ITexturedCharacterGlyph alternate)
                    && alternate.Texture is not GlyphAtlasRegion
                    && !isLegacyShapedGlyphInExplicitR8Mode(alternate, useGlyphTextureArray))
                    return isShapedGlyphCacheCurrent(loadGeneration);

                return isShapedGlyphCacheCurrent(loadGeneration)
                       && shapedGlyphFailures.ContainsKey((glyph.Source, glyph.GlyphIndex, useGlyphTextureArray));
            }
        }

        internal void PrepareShapedGlyph(OutlineGlyphStore source, uint glyphIndex, int codepoint, bool useGlyphTextureArray)
            => PrepareShapedGlyph(source, glyphIndex, codepoint, useGlyphTextureArray, 0);

        internal void PrepareShapedGlyph(OutlineGlyphStore source, uint glyphIndex, int codepoint, bool useGlyphTextureArray, int rasterResolution)
        {
            if (rasterResolution > 0)
            {
                _ = getLodShapedGlyph(source, glyphIndex, codepoint, useGlyphTextureArray, rasterResolution);
                return;
            }

            _ = getShapedBaseGlyph(source, glyphIndex, codepoint, useGlyphTextureArray);
        }

        internal void MarkShapedGlyphPreparationFailed(OutlineGlyphStore source, uint glyphIndex, bool useGlyphTextureArray, int loadGeneration)
        {
            if (!isShapedGlyphCacheCurrent(loadGeneration))
                return;

            lock (shapedGlyphCacheLock)
            {
                if (isShapedGlyphCacheCurrent(loadGeneration))
                    shapedGlyphFailures.TryAdd((source, glyphIndex, useGlyphTextureArray), 0);
            }
        }

        internal bool HasShapedGlyphPreparationFailed(OutlineGlyphStore source, uint glyphIndex, bool useGlyphTextureArray)
        {
            int generation = LoadGeneration;
            return isShapedGlyphCacheCurrent(generation)
                   && shapedGlyphFailures.ContainsKey((source, glyphIndex, useGlyphTextureArray));
        }

        internal virtual bool HasAnyGlyphSourceForText(string fontName, string text)
        {
            string glyphLookupFontName = resolveSystemFontGlyphLookupName(fontName);
            IGlyphStore[] currentGlyphStores = glyphStoresSnapshot;

            foreach (Rune rune in text.EnumerateRunes())
            {
                int codepoint = rune.Value;

                if (UnicodeProperties.IsDefaultIgnorable(codepoint))
                    continue;

                if (findGlyphStore(currentGlyphStores, glyphLookupFontName, codepoint,
                        shouldPreferColourEmojiFromDedicatedStores(fontName, glyphLookupFontName, codepoint)) != null)
                    return true;
            }

            foreach (ITexturedGlyphLookupStore nestedStore in nestedFontStoresSnapshot)
            {
                if (nestedStore is not FontStore nestedFontStore || nestedFontStore.HasAnyGlyphSourceForText(fontName, text))
                    return true;
            }

            return false;
        }

        private IGlyphStore findGlyphStore(IGlyphStore[] currentGlyphStores, string glyphLookupFontName, int codepoint, bool preferColourEmoji)
        {
            foreach (IGlyphStore glyphStore in currentGlyphStores)
            {
                bool fontNameMatches = glyphStore.FontName.EndsWith(glyphLookupFontName ?? string.Empty, StringComparison.Ordinal);
                bool useColourEmojiStore = preferColourEmoji && isColourEmojiGlyphStore(glyphStore);

                if ((fontNameMatches || useColourEmojiStore) && glyphStore.HasGlyph(codepoint))
                    return glyphStore;
            }

            return null;
        }

        private ITexturedCharacterGlyph getShapedBaseGlyph(OutlineGlyphStore source, uint glyphIndex, int codepoint, bool useGlyphTextureArray)
        {
            int generation = LoadGeneration;
            if (!isShapedGlyphCacheCurrent(generation))
                return null;

            var key = (source, glyphIndex);
            var failureKey = (source, glyphIndex, useGlyphTextureArray);
            var cache = useGlyphTextureArray ? shapedArrayGlyphCache : shapedGlyphCache;
            var alternateCache = useGlyphTextureArray ? shapedGlyphCache : shapedArrayGlyphCache;

            if (cache.TryGetValue(key, out ITexturedCharacterGlyph cached))
            {
                if (!isShapedGlyphCacheCurrent(loadGeneration))
                    return null;

                if (!isLegacyShapedGlyphInExplicitR8Mode(cached, useGlyphTextureArray))
                    return cached;

                cache.TryRemove(new KeyValuePair<(OutlineGlyphStore, uint), ITexturedCharacterGlyph>(key, cached));
            }

            if (!isShapedGlyphCacheCurrent(loadGeneration))
                return null;

            if (alternateCache.TryGetValue(key, out ITexturedCharacterGlyph alternate)
                && alternate.Texture is not GlyphAtlasRegion
                && !isLegacyShapedGlyphInExplicitR8Mode(alternate, useGlyphTextureArray))
                return isShapedGlyphCacheCurrent(loadGeneration) ? alternate : null;

            if (!isShapedGlyphCacheCurrent(loadGeneration))
                return null;

            if (shapedGlyphFailures.ContainsKey(failureKey))
                return null;

            lock (shapedGlyphCacheLock)
            {
                if (!isShapedGlyphCacheCurrent(loadGeneration))
                    return null;

                if (cache.TryGetValue(key, out cached))
                {
                    if (!isShapedGlyphCacheCurrent(loadGeneration))
                        return null;

                    if (!isLegacyShapedGlyphInExplicitR8Mode(cached, useGlyphTextureArray))
                        return cached;

                    cache.TryRemove(new KeyValuePair<(OutlineGlyphStore, uint), ITexturedCharacterGlyph>(key, cached));
                }

                if (alternateCache.TryGetValue(key, out alternate)
                    && alternate.Texture is not GlyphAtlasRegion
                    && !isLegacyShapedGlyphInExplicitR8Mode(alternate, useGlyphTextureArray))
                    return isShapedGlyphCacheCurrent(loadGeneration) ? alternate : null;

                if (!isShapedGlyphCacheCurrent(loadGeneration))
                    return null;

                if (shapedGlyphFailures.ContainsKey(failureKey))
                    return null;

                var glyphIndexStore = (IGlyphIndexStore)source;
                CharacterGlyph metrics = glyphIndexStore.GetGlyphByIndex(glyphIndex, codepoint);

                if (metrics == null)
                {
                    if (isShapedGlyphCacheCurrent(loadGeneration))
                        shapedGlyphFailures.TryAdd(failureKey, 0);

                    return null;
                }

                Texture texture = null;

                if (useGlyphTextureArray && !metrics.HasColour)
                {
                    GlyphTexturePool pool = ensureGlyphTexturePool();

                    if (pool != null)
                    {
                        if (!pool.TryPreparePageForGlyph())
                            handleGlyphTextureArrayFallback(codepoint, "glyph page unavailable");
                        else
                        {
                            bool fallbackAlreadyRecorded = false;
                            GlyphCoverageUpload coverage = glyphIndexStore.GetGlyphCoverage(glyphIndex);

                            if (coverage != null)
                            {
                                using (coverage)
                                {
                                    if (tryAddGlyphTextureArray(coverage, codepoint, out GlyphAtlasRegion region))
                                        texture = region;
                                    else
                                        fallbackAlreadyRecorded = true;
                                }
                            }

                            if (texture == null)
                            {
                                using TextureUpload upload = glyphIndexStore.GetGlyphTexture(glyphIndex);

                                if (upload != null && isMonochrome(upload.Data))
                                {
                                    if (tryAddGlyphTextureArray(upload, codepoint, out GlyphAtlasRegion region))
                                        texture = region;
                                    else
                                        fallbackAlreadyRecorded = true;
                                }
                            }

                            if (texture == null)
                                handleGlyphTextureArrayFallback(codepoint, "glyph coverage could not be added to a glyph page", fallbackAlreadyRecorded);
                        }
                    }
                }

                texture ??= Get($"{source.FontName}/gid-{glyphIndex:x8}-{source.GlyphStoreId:x8}");

                if (texture == null)
                {
                    if (isShapedGlyphCacheCurrent(loadGeneration))
                        shapedGlyphFailures.TryAdd(failureKey, 0);

                    return null;
                }

                var texturedGlyph = new TexturedCharacterGlyph(metrics, texture, 1 / ScaleAdjust);

                if (!isShapedGlyphCacheCurrent(loadGeneration))
                    return null;

                cache[key] = texturedGlyph;

                if (texture is not GlyphAtlasRegion)
                    alternateCache[key] = texturedGlyph;

                return texturedGlyph;
            }
        }

        private bool isLegacyShapedGlyphInExplicitR8Mode(ITexturedCharacterGlyph glyph, bool useGlyphTextureArray)
            => useGlyphTextureArray
               && !canFallbackFromGlyphTextureArray
               && glyph.Texture is not GlyphAtlasRegion
               && (glyph is not ITexturedGlyphColour colour || !colour.HasColour);

        internal virtual ITexturedCharacterGlyph GetForSpriteText(string fontName, int codepoint, bool useGlyphTextureArray)
            => GetForSpriteText(fontName, codepoint, useGlyphTextureArray, 0);

        internal virtual ITexturedCharacterGlyph GetForSpriteText(string fontName, int codepoint, bool useGlyphTextureArray, int rasterResolution)
        {
            if (rasterResolution > 0)
                return getLodGlyph(fontName, codepoint, useGlyphTextureArray && ensureGlyphTexturePool() != null, rasterResolution);

            return get(fontName, codepoint, useGlyphTextureArray && ensureGlyphTexturePool() != null, out _, out _);
        }

        /// <summary>
        /// True when this codepoint has a cache entry for the current load generation.
        /// A cached null means the lookup already missed; it does not mean the glyph is drawable.
        /// </summary>
        internal bool TryGetCachedSpriteTextGlyph(string fontName, int codepoint, bool useGlyphTextureArray, out ITexturedCharacterGlyph glyph)
            => TryGetCachedSpriteTextGlyph(fontName, codepoint, useGlyphTextureArray, 0, out glyph, out _);

        internal bool TryGetCachedSpriteTextGlyph(
            string fontName,
            int codepoint,
            bool useGlyphTextureArray,
            out ITexturedCharacterGlyph glyph,
            out FontStore sourceOwner)
            => TryGetCachedSpriteTextGlyph(fontName, codepoint, useGlyphTextureArray, 0, out glyph, out sourceOwner);

        internal bool TryGetCachedSpriteTextGlyph(
            string fontName,
            int codepoint,
            bool useGlyphTextureArray,
            int rasterResolution,
            out ITexturedCharacterGlyph glyph,
            out FontStore sourceOwner)
        {
            if (rasterResolution > 0)
                return tryGetCachedLodGlyph(fontName, codepoint, useGlyphTextureArray, rasterResolution, out glyph, out sourceOwner);

            bool array = useGlyphTextureArray && ensureGlyphTexturePool() != null;
            var cache = array ? arrayGlyphCache : namespacedGlyphCache;

            if (!cache.TryGetValue((fontName, codepoint), out CachedGlyph existing)
                || isLegacyGlyphInExplicitR8Mode(existing, array)
                || (existing.Glyph == null && anyFontLoadPending))
            {
                glyph = null;
                sourceOwner = null;
                return false;
            }

            glyph = existing.Glyph;
            sourceOwner = existing.SourceOwner ?? this;
            return true;
        }

        private ITexturedCharacterGlyph getForSpriteTextWithSource(string fontName, int codepoint, bool useGlyphTextureArray, out object source, out FontStore sourceOwner, out int sourcePriority)
        {
            ITexturedCharacterGlyph glyph = GetForSpriteText(fontName, codepoint, useGlyphTextureArray);
            var cache = useGlyphTextureArray && ensureGlyphTexturePool() != null ? arrayGlyphCache : namespacedGlyphCache;

            if (glyph != null && cache.TryGetValue((fontName, codepoint), out var cached) && ReferenceEquals(glyph, cached.Glyph))
            {
                source = cached.Source;
                sourceOwner = this;
                sourcePriority = cached.LookupPriority;
            }
            else
            {
                source = this;
                sourceOwner = this;
                sourcePriority = 0;
            }

            return glyph;
        }

        private bool tryCacheGlyphIfCurrent((string, int) key,
                                            ITexturedCharacterGlyph glyph,
                                            object source,
                                            FontStore sourceOwner,
                                            int sourcePriority,
                                            int lookupPriority,
                                            int generation,
                                            bool useGlyphTextureArray,
                                            out ITexturedCharacterGlyph cachedGlyph)
        {
            if (useGlyphTextureArray)
            {
                var entry = new CachedGlyph(glyph, source, sourceOwner, sourcePriority, lookupPriority);

                lock (arrayGlyphCacheLock)
                {
                    if (Volatile.Read(ref loadGeneration) != generation)
                    {
                        cachedGlyph = null;
                        return false;
                    }

                    cachedGlyph = (arrayGlyphCache[key] = entry).Glyph;
                }

                if (glyph.Texture is GlyphAtlasRegion)
                    return true;

                // SpriteText rebuilds mixed R8/RGBA lines through the legacy lookup cache.
                lock (glyphCacheLock)
                {
                    if (Volatile.Read(ref loadGeneration) != generation)
                    {
                        cachedGlyph = null;
                        return false;
                    }

                    namespacedGlyphCache[key] = entry;
                }

                return true;
            }

            lock (glyphCacheLock)
            {
                if (Volatile.Read(ref loadGeneration) != generation)
                {
                    cachedGlyph = null;
                    return false;
                }

                cachedGlyph = (namespacedGlyphCache[key] = new CachedGlyph(glyph, source, sourceOwner, sourcePriority, lookupPriority)).Glyph;
                return true;
            }
        }

        private ITexturedCharacterGlyph get(string fontName, int codepoint, bool useGlyphTextureArray, out object source, out int sourcePriority)
        {
            retry:

            if (SpriteTextGlyphLoadWasDeferred)
            {
                source = null;
                sourcePriority = -1;
                return null;
            }

            var key = (fontName, codepoint);
            source = null;
            sourcePriority = -1;

            var cache = useGlyphTextureArray ? arrayGlyphCache : namespacedGlyphCache;

            if (cache.TryGetValue(key, out var existing))
            {
                // A miss recorded before the face finished loading is not a real miss.
                if (!isLegacyGlyphInExplicitR8Mode(existing, useGlyphTextureArray)
                    && (existing.Glyph != null || !anyFontLoadPending))
                {
                    source = existing.Source;
                    sourcePriority = existing.LookupPriority;
                    return existing.Glyph;
                }

                cache.TryRemove(key, out _);
            }

            int lookupGenerationAtLookup = Volatile.Read(ref loadGeneration);

            IGlyphStore[] currentGlyphStores = glyphStoresSnapshot;
            string glyphLookupFontName = resolveSystemFontGlyphLookupName(fontName);
            bool preferColourEmojiFromDedicatedStores = shouldPreferColourEmojiFromDedicatedStores(fontName, glyphLookupFontName, codepoint);

            for (int storeIndex = 0; storeIndex < currentGlyphStores.Length; storeIndex++)
            {
                IGlyphStore store = currentGlyphStores[storeIndex];

                bool fontNameMatches = store.FontName.EndsWith(glyphLookupFontName ?? string.Empty, StringComparison.Ordinal);
                bool useColourEmojiStore = preferColourEmojiFromDedicatedStores && isColourEmojiGlyphStore(store);

                if ((fontNameMatches || useColourEmojiStore) && store.HasGlyph(codepoint))
                {
                    if (!tryReserveGlyphLoad(useGlyphTextureArray))
                    {
                        source = null;
                        sourcePriority = -1;
                        return null;
                    }

                    string textureName = codepoint <= char.MaxValue && shouldUseLiteralGlyphKey((char)codepoint)
                        ? $"{store.FontName}/{(char)codepoint}"
                        : $"{store.FontName}/{codepoint:x4}";

                    var glyphMetrics = store.Get(codepoint);
                    if (glyphMetrics == null)
                        continue;

                    var textureUploadStore = store as IResourceStore<TextureUpload>;
                    var coverageStore = store as IGlyphCoverageSource;

                    if (useGlyphTextureArray && glyphMetrics.HasColour)
                    {
                        recordColourGlyphFallback();
                        goto legacy;
                    }

                    if (useGlyphTextureArray && textureUploadStore == null && coverageStore == null)
                    {
                        handleGlyphTextureArrayFallback(codepoint, "store has no R8 glyph source");
                        goto legacy;
                    }

                    if (useGlyphTextureArray && !glyphMetrics.HasColour)
                    {
                        lock (arrayGlyphCacheLock)
                        {
                            if (Volatile.Read(ref loadGeneration) != lookupGenerationAtLookup)
                                goto retry;

                            if (arrayGlyphCache.TryGetValue(key, out existing))
                            {
                                if (!isLegacyGlyphInExplicitR8Mode(existing, useGlyphTextureArray))
                                {
                                    source = existing.Source;
                                    sourcePriority = existing.LookupPriority;
                                    return existing.Glyph;
                                }

                                arrayGlyphCache.TryRemove(key, out _);
                            }

                            if (!glyphTexturePool!.TryPreparePageForGlyph())
                            {
                                handleGlyphTextureArrayFallback(codepoint, "glyph page unavailable");
                                goto legacy;
                            }

                            GlyphCoverageUpload coverage;

                            try
                            {
                                coverage = coverageStore?.GetCoverage(codepoint);
                            }
                            catch (Exception exception) when (canFallbackFromGlyphTextureArray && exception is not OutOfMemoryException and not AccessViolationException)
                            {
                                markGlyphTextureArrayUnavailable(exception, codepoint);
                                glyphTexturePool.RecordFallback();
                                goto legacy;
                            }

                            if (coverage != null)
                            {
                                using (coverage)
                                {
                                    if (tryAddGlyphTextureArray(coverage, codepoint, out var directGlyph))
                                    {
                                        var coverageGlyph = new TexturedCharacterGlyph(glyphMetrics, directGlyph!, 1 / ScaleAdjust);

                                        if (Volatile.Read(ref loadGeneration) != lookupGenerationAtLookup)
                                            goto retry;

                                        arrayGlyphCache[key] = new CachedGlyph(coverageGlyph, store, this, storeIndex, storeIndex);
                                        source = store;
                                        sourcePriority = storeIndex;
                                        return coverageGlyph;
                                    }
                                }

                                handleGlyphTextureArrayFallback(codepoint, "coverage could not fit in a glyph page", fallbackAlreadyRecorded: true);
                                goto legacy;
                            }

                            if (textureUploadStore == null)
                            {
                                handleGlyphTextureArrayFallback(codepoint, "store did not provide glyph coverage");
                                goto legacy;
                            }

                            object uploadResult = textureUploadStore.Get(textureName);

                            if (uploadResult is not TextureUpload upload)
                            {
                                handleGlyphTextureArrayFallback(codepoint, "store did not provide a glyph texture");
                                continue;
                            }

                            using (upload)
                            {
                                if (!isMonochrome(upload.Data))
                                {
                                    recordColourGlyphFallback();
                                    goto legacy;
                                }

                                if (tryAddGlyphTextureArray(upload, codepoint, out var arrayGlyph))
                                {
                                    var uploadGlyph = new TexturedCharacterGlyph(glyphMetrics, arrayGlyph!, 1 / ScaleAdjust);

                                    if (Volatile.Read(ref loadGeneration) != lookupGenerationAtLookup)
                                        goto retry;

                                    arrayGlyphCache[key] = new CachedGlyph(uploadGlyph, store, this, storeIndex, storeIndex);
                                    source = store;
                                    sourcePriority = storeIndex;
                                    return uploadGlyph;
                                }
                            }

                            handleGlyphTextureArrayFallback(codepoint, "texture could not fit in a glyph page", fallbackAlreadyRecorded: true);

                            if (Volatile.Read(ref loadGeneration) != lookupGenerationAtLookup)
                                goto retry;
                        }
                    }

                    legacy:
                    var texture = Get(textureName);
                    if (texture == null)
                        continue;

                    var legacyGlyph = new TexturedCharacterGlyph(glyphMetrics, texture, 1 / ScaleAdjust);

                    if (tryCacheGlyphIfCurrent(key, legacyGlyph, store, this, storeIndex, storeIndex, lookupGenerationAtLookup, useGlyphTextureArray, out var cachedGlyph))
                    {
                        source = store;
                        sourcePriority = storeIndex;
                        return cachedGlyph;
                    }

                    if (!isCurrentGlyphStoreWinner(store, storeIndex, fontName, codepoint))
                        goto retry;

                    lookupGenerationAtLookup = Volatile.Read(ref loadGeneration);

                    if (tryCacheGlyphIfCurrent(key, legacyGlyph, store, this, storeIndex, storeIndex, lookupGenerationAtLookup, useGlyphTextureArray, out cachedGlyph))
                        return cachedGlyph;

                    if (!isCurrentGlyphStoreWinner(store, storeIndex, fontName, codepoint))
                        goto retry;

                    source = store;
                    sourcePriority = storeIndex;
                    return legacyGlyph;
                }
            }

            ITexturedGlyphLookupStore[] currentNestedStores = nestedFontStoresSnapshot;
            int nestedLookupPriority = currentGlyphStores.Length;

            for (int nestedIndex = 0; nestedIndex < currentNestedStores.Length; nestedIndex++)
            {
                ITexturedGlyphLookupStore store = currentNestedStores[nestedIndex];
                int lookupPriority = nestedLookupPriority + nestedIndex;
                object nestedSource;
                FontStore nestedSourceOwner;
                int nestedSourcePriority;

                ITexturedCharacterGlyph nestedGlyph;

                if (store is FontStore fontStore)
                {
                    nestedGlyph = fontStore.getForSpriteTextWithSource(fontName, codepoint, useGlyphTextureArray, out nestedSource, out nestedSourceOwner, out nestedSourcePriority);
                }
                else
                {
                    nestedGlyph = store.Get(fontName, codepoint);
                    nestedSource = store;
                    nestedSourceOwner = this;
                    nestedSourcePriority = lookupPriority;
                }

                if (SpriteTextGlyphLoadWasDeferred)
                {
                    source = null;
                    sourcePriority = -1;
                    return null;
                }

                if (nestedGlyph != null)
                {
                    if (tryCacheGlyphIfCurrent(key, nestedGlyph, nestedSource, nestedSourceOwner, nestedSourcePriority, lookupPriority, lookupGenerationAtLookup, useGlyphTextureArray,
                            out var cachedGlyph))
                    {
                        source = nestedSource;
                        sourcePriority = lookupPriority;
                        return cachedGlyph;
                    }

                    if (Volatile.Read(ref loadGeneration) != lookupGenerationAtLookup)
                        goto retry;

                    source = nestedSource;
                    sourcePriority = lookupPriority;
                    return nestedGlyph;
                }
            }

            if (useGlyphTextureArray)
            {
                lock (arrayGlyphCacheLock)
                {
                    // A face may have become readable while this lookup was walking the stores.
                    if (Volatile.Read(ref loadGeneration) != lookupGenerationAtLookup)
                        goto retry;

                    if (anyFontLoadPending)
                        return null;

                    arrayGlyphCache[key] = new CachedGlyph(null, null, null, -1, -1);
                    return null;
                }
            }

            lock (glyphCacheLock)
            {
                if (Volatile.Read(ref loadGeneration) != lookupGenerationAtLookup)
                    goto retry;

                if (anyFontLoadPending)
                    return null;

                namespacedGlyphCache[key] = new CachedGlyph(null, null, null, -1, -1);
                return null;
            }
        }

        private bool isCurrentGlyphStoreWinner(IGlyphStore source, int sourcePriority, string requestedFontName, int codepoint)
        {
            IGlyphStore[] currentGlyphStores = glyphStoresSnapshot;

            if (sourcePriority >= currentGlyphStores.Length || !ReferenceEquals(currentGlyphStores[sourcePriority], source))
                return false;

            for (int i = 0; i < sourcePriority; i++)
            {
                IGlyphStore earlierStore = currentGlyphStores[i];

                if (earlierStore.FontName.EndsWith(requestedFontName ?? string.Empty, StringComparison.Ordinal) && earlierStore.HasGlyph(codepoint))
                    return false;
            }

            return true;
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
            if (disposing)
            {
                disposeSystemFontRegistrations();

                foreach (var nested in nestedFontStoresSnapshot)
                {
                    if (nested is FontStore fontStore)
                        fontStore.glyphSourceChanged -= onNestedGlyphSourceChanged;
                }
            }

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
                        clearLodGlyphCaches();
                        glyphTexturePool?.ReclaimUnusedRegions();
                    }

                    glyphTexturePool?.Dispose();
                }
            }
        }

        private bool isLegacyGlyphInExplicitR8Mode(CachedGlyph cached, bool useGlyphTextureArray)
            => useGlyphTextureArray
               && !canFallbackFromGlyphTextureArray
               && cached.Glyph != null
               && cached.Glyph.Texture is not GlyphAtlasRegion
               && cached.Glyph is not TexturedCharacterGlyph { HasColour: true };

        private bool canFallbackFromGlyphTextureArray
            => currentGlyphRenderingMode != GlyphRenderingMode.R8Glyph || glyphTextureArrayForcedForVisualTest;

        // 彩色字形无法用 R8 覆盖图集表示，即使在 R8 模式下也改走 RGBA 纹理，不抛异常。
        private void recordColourGlyphFallback()
        {
            if (canFallbackFromGlyphTextureArray)
                glyphTexturePool?.RecordFallback();
        }

        private void handleGlyphTextureArrayFallback(int codepoint, string reason, bool fallbackAlreadyRecorded = false)
        {
            if (!canFallbackFromGlyphTextureArray)
                throw new InvalidOperationException($"R8 glyph rendering could not render U+{codepoint:X}: {reason}.");

            if (!fallbackAlreadyRecorded)
                glyphTexturePool?.RecordFallback();
        }

        private bool tryAddGlyphTextureArray(GlyphCoverageUpload upload, int codepoint, out GlyphAtlasRegion glyph)
        {
            try
            {
                return glyphTexturePool!.TryAdd(upload, out glyph);
            }
            catch (Exception exception) when (canFallbackFromGlyphTextureArray && exception is not OutOfMemoryException and not AccessViolationException)
            {
                glyph = null;
                glyphTexturePool?.RecordFallback();
                markGlyphTextureArrayUnavailable(exception, codepoint);
                return false;
            }
        }

        private bool tryAddGlyphTextureArray(TextureUpload upload, int codepoint, out GlyphAtlasRegion glyph)
        {
            try
            {
                return glyphTexturePool!.TryAdd(upload, out glyph);
            }
            catch (Exception exception) when (canFallbackFromGlyphTextureArray && exception is not OutOfMemoryException and not AccessViolationException)
            {
                glyph = null;
                glyphTexturePool?.RecordFallback();
                markGlyphTextureArrayUnavailable(exception, codepoint);
                return false;
            }
        }

        private void markGlyphTextureArrayUnavailable(Exception exception, int codepoint)
        {
            if (Interlocked.Exchange(ref glyphTextureArrayUnavailable, 1) == 0)
                Logger.Log($"R8 glyph texture array failed for U+{codepoint:X}; using legacy glyph textures for this font store: {exception.Message}", LoggingTarget.Performance);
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
