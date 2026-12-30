// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarfBuzzSharp;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;
using osu.Framework.Text;

namespace osu.Framework.IO.Stores
{
    /// <summary>
    /// A glyph store that rasterizes glyphs from outlines.
    /// </summary>
    public class OutlineGlyphStore : IGlyphStore, IResourceStore<TextureUpload>, IGlyphCoverageSource, IGlyphIndexStore
    {
        private static int nextGlyphStoreId;

        protected OutlineFont Font { get; }

        internal int GlyphStoreId { get; } = Interlocked.Increment(ref nextGlyphStoreId);

        private RawFontVariation? rawVariation;
        private int isFontLoaded;
        private ConcurrentDictionary<long, int>? kerningCache;
        private int kerningCacheEntryCount;
        private readonly ConcurrentDictionary<int, bool> glyphAvailabilityCache = new ConcurrentDictionary<int, bool>();
        private int glyphAvailabilityCacheEntryCount;
        private readonly bool usePooledCoverageBuffers;
        private readonly Lock shapingLock = new Lock();
        private Font? harfBuzzFont;

        internal const int DEFAULT_KERNING_CACHE_ENTRY_LIMIT = 16384;
        private const int glyph_availability_cache_limit = 8192;
        private readonly int kerningCacheEntryLimit;

        public FontVariation? Variation { get; }

        public string FontName { get; }

        internal int KerningCacheEntries => kerningCache?.Count ?? 0;

        internal bool IsFontLoaded => Volatile.Read(ref isDisposed) == 0 && Volatile.Read(ref isFontLoaded) != 0;

        public float? Baseline => Font.Baseline;

        private readonly bool selfContained;
        private int isDisposed;
        private readonly IResourceStore<byte[]>? ownedFontResourceStore;

        /// <summary>
        /// Create a glyph store for a font using the specified OpenType named instance.
        /// </summary>
        /// <param name="font">The underlying font.</param>
        /// <param name="namedInstance">The named instance to select.</param>
        /// <param name="nameOverride">
        /// The value of <see cref="FontName"/>. If null, <paramref name="namedInstance"/> will be used.
        /// </param>
        public OutlineGlyphStore(OutlineFont font, string namedInstance, string? nameOverride = null)
            : this(font, new FontVariation { NamedInstance = namedInstance }, nameOverride)
        {
        }

        /// <summary>
        /// Create a glyph store for a font using the specified OpenType variation parameters.
        /// </summary>
        /// <param name="font">The underlying font.</param>
        /// <param name="variation">The font variation parameters.</param>
        /// <param name="nameOverride">
        /// The value of <see cref="FontName"/>. If null, it will be computed using a naming scheme based on
        /// <see href="https://download.macromedia.com/pub/developer/opentype/tech-notes/5902.AdobePSNameGeneration.html"/>.
        /// </param>
        public OutlineGlyphStore(OutlineFont font, FontVariation? variation = null, string? nameOverride = null)
            : this(font, variation, nameOverride, DEFAULT_KERNING_CACHE_ENTRY_LIMIT)
        {
        }

        internal OutlineGlyphStore(OutlineFont font, FontVariation? variation, string? nameOverride, int kerningCacheEntryLimit, bool usePooledCoverageBuffers = true)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(kerningCacheEntryLimit);

            Font = font;
            Variation = variation;
            this.kerningCacheEntryLimit = kerningCacheEntryLimit;
            this.usePooledCoverageBuffers = usePooledCoverageBuffers;

            FontName = nameOverride ?? variation?.GenerateInstanceName(font.AssetName) ?? font.AssetName;
        }

        /// <summary>
        /// Load a new font from a filesystem path and create a glyph store for it.
        /// </summary>
        /// <param name="filePath">Absolute path to a <c>.ttf</c>/<c>.otf</c>/<c>.ttc</c> file.</param>
        /// <param name="fontName">Lookup name exposed to <see cref="FontStore"/> (prefer a stable family id without weight suffix).</param>
        /// <param name="faceIndex">Face index within a font collection.</param>
        public OutlineGlyphStore(string filePath, string fontName, int faceIndex = 0)
            : this(new OutlineFont(new FileResourceStore(filePath), "font", faceIndex) { Resolution = 100 }, variation: null, nameOverride: fontName)
        {
            selfContained = true;
        }

        /// <summary>
        /// Load a new font and create a glyph store for it.
        /// </summary>
        /// <param name="store">The font's resource store.</param>
        /// <param name="assetName">The asset name of the font.</param>
        public OutlineGlyphStore(IResourceStore<byte[]> store, string assetName)
            : this(new OutlineFont(store, assetName, 0) { Resolution = 100 }, variation: null, nameOverride: assetName)
        {
            selfContained = true;
        }

        internal OutlineGlyphStore(IResourceStore<byte[]> resourceStore, string assetName, string fontName, int faceIndex, FontVariation? variation = null)
        {
            ArgumentNullException.ThrowIfNull(resourceStore);
            ArgumentException.ThrowIfNullOrWhiteSpace(assetName);
            ArgumentException.ThrowIfNullOrWhiteSpace(fontName);

            Font = new OutlineFont(resourceStore, assetName, faceIndex) { Resolution = 100 };
            Variation = variation;
            FontName = fontName;
            kerningCacheEntryLimit = DEFAULT_KERNING_CACHE_ENTRY_LIMIT;
            usePooledCoverageBuffers = true;
            selfContained = true;
            ownedFontResourceStore = resourceStore;
        }

        ~OutlineGlyphStore()
        {
            Dispose(false);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool isDisposing)
        {
            if (Interlocked.Exchange(ref isDisposed, 1) != 0)
                return;

            kerningCache?.Clear();
            glyphAvailabilityCache.Clear();
            Volatile.Write(ref kerningCacheEntryCount, 0);
            Volatile.Write(ref glyphAvailabilityCacheEntryCount, 0);
            Volatile.Write(ref isFontLoaded, 0);

            lock (shapingLock)
            {
                harfBuzzFont?.Dispose();
                harfBuzzFont = null;
            }

            if (selfContained)
                Font.Dispose();

            ownedFontResourceStore?.Dispose();
        }

        public async Task LoadFontAsync()
        {
            if (Volatile.Read(ref isDisposed) != 0)
                return;

            try
            {
                await Font.LoadAsync().ConfigureAwait(false);

                if (Volatile.Read(ref isDisposed) != 0)
                    return;

                rawVariation = Font.DecodeFontVariation(Variation);
                Volatile.Write(ref isFontLoaded, 1);
            }
            catch (Exception e)
            {
                // Soft-fail for bad/unsupported files (common when enumerating system fonts).
                Logger.Log($"Couldn't load font {FontName} from {Font.AssetPath}: {e.Message}", level: LogLevel.Verbose);
                throw;
            }
        }

        public bool HasGlyph(char c) => HasGlyph((int)c);

        public bool HasGlyph(int codepoint)
        {
            if (Volatile.Read(ref isDisposed) != 0)
                return false;

            if (!IsFontLoaded)
                return Font.HasGlyph(codepoint);

            if (glyphAvailabilityCache.TryGetValue(codepoint, out bool cached))
                return cached;

            bool hasGlyph = Font.HasGlyph(codepoint);

            if (Interlocked.Increment(ref glyphAvailabilityCacheEntryCount) <= glyph_availability_cache_limit)
            {
                if (!glyphAvailabilityCache.TryAdd(codepoint, hasGlyph))
                    Interlocked.Decrement(ref glyphAvailabilityCacheEntryCount);
            }
            else
                Interlocked.Decrement(ref glyphAvailabilityCacheEntryCount);

            return hasGlyph;
        }

        public CharacterGlyph? Get(char c) => Get((int)c);

        public CharacterGlyph? Get(int codepoint)
        {
            if (Volatile.Read(ref isDisposed) != 0 || !Rune.IsValid(codepoint))
                return null;

            var metrics = Font.GetMetrics(Font.GetGlyphIndex(codepoint), rawVariation);

            if (metrics is null)
                return null;

            return new CharacterGlyph(codepoint, metrics.XOffset, metrics.YOffset, metrics.XAdvance, metrics.Baseline, this, Font.HasColourGlyphs);
        }

        internal GlyphCoverageUpload? GetCoverage(int codepoint) => GetCoverage(codepoint, 0);

        internal GlyphCoverageUpload? GetCoverage(int codepoint, float rasterResolution)
        {
            if (Volatile.Read(ref isDisposed) != 0 || !Rune.IsValid(codepoint) || Font.HasColourGlyphs)
                return null;

            return Font.RasterizeGlyphCoverage(Font.GetGlyphIndex(codepoint), rawVariation, rasterResolution, usePooledCoverageBuffers);
        }

        GlyphCoverageUpload? IGlyphCoverageSource.GetCoverage(int codepoint) => GetCoverage(codepoint);

        GlyphCoverageUpload? IGlyphCoverageSource.GetCoverage(int codepoint, float rasterResolution) => GetCoverage(codepoint, rasterResolution);

        internal IReadOnlyList<ShapedGlyphData>? Shape(string text)
        {
            if (!IsFontLoaded)
                return null;

            lock (shapingLock)
            {
                if (Volatile.Read(ref isDisposed) != 0)
                    return null;

                harfBuzzFont ??= Font.CreateHarfBuzzFont(rawVariation);
                return OutlineFont.Shape(harfBuzzFont, text);
            }
        }

        internal IReadOnlyList<ShapedGlyphData>? Shape(
            string text,
            int start,
            int length,
            Script script,
            Direction direction,
            ReadOnlySpan<byte> bidiLevels,
            int paragraphLevel)
        {
            if (!IsFontLoaded)
                return null;

            lock (shapingLock)
            {
                if (Volatile.Read(ref isDisposed) != 0)
                    return null;

                harfBuzzFont ??= Font.CreateHarfBuzzFont(rawVariation);
                return OutlineFont.ShapeRun(harfBuzzFont, text, start, length, script, direction, bidiLevels, paragraphLevel);
            }
        }

        CharacterGlyph? IGlyphIndexStore.GetGlyphByIndex(uint glyphIndex, int codepoint)
        {
            if (Volatile.Read(ref isDisposed) != 0)
                return null;

            CharacterGlyph? metrics = Font.GetMetrics(glyphIndex, rawVariation);

            return metrics == null
                ? null
                : new CharacterGlyph(codepoint, metrics.XOffset, metrics.YOffset, metrics.XAdvance, metrics.Baseline, this, Font.HasColourGlyphs);
        }

        TextureUpload? IGlyphIndexStore.GetGlyphTexture(uint glyphIndex)
            => ((IGlyphIndexStore)this).GetGlyphTexture(glyphIndex, 0);

        TextureUpload? IGlyphIndexStore.GetGlyphTexture(uint glyphIndex, float rasterResolution)
        {
            if (Volatile.Read(ref isDisposed) != 0)
                return null;

            return Font.RasterizeGlyph(glyphIndex, rawVariation, rasterResolution);
        }

        GlyphCoverageUpload? IGlyphIndexStore.GetGlyphCoverage(uint glyphIndex)
            => ((IGlyphIndexStore)this).GetGlyphCoverage(glyphIndex, 0);

        GlyphCoverageUpload? IGlyphIndexStore.GetGlyphCoverage(uint glyphIndex, float rasterResolution)
        {
            if (Volatile.Read(ref isDisposed) != 0 || Font.HasColourGlyphs)
                return null;

            return Font.RasterizeGlyphCoverage(glyphIndex, rawVariation, rasterResolution, usePooledCoverageBuffers);
        }

        public int GetKerning(char left, char right) => GetKerning(left, (int)right);

        public int GetKerning(int leftCodepoint, int rightCodepoint)
        {
            if (!IsFontLoaded)
                return 0;

            long key = ((long)leftCodepoint << 32) | (uint)rightCodepoint;
            ConcurrentDictionary<long, int>? cache = Volatile.Read(ref kerningCache);

            if (cache != null && cache.TryGetValue(key, out int cachedKerning))
                return cachedKerning;

            int kerning = Font.GetKerningByCodepoint(leftCodepoint, rightCodepoint, rawVariation);

            if (Volatile.Read(ref isDisposed) != 0)
                return 0;

            if (cache == null)
            {
                var newCache = new ConcurrentDictionary<long, int>();
                cache = Interlocked.CompareExchange(ref kerningCache, newCache, null) ?? newCache;
            }

            if (Interlocked.Increment(ref kerningCacheEntryCount) <= kerningCacheEntryLimit)
            {
                if (!cache.TryAdd(key, kerning))
                    Interlocked.Decrement(ref kerningCacheEntryCount);
            }
            else
            {
                Interlocked.Decrement(ref kerningCacheEntryCount);
            }

            if (Volatile.Read(ref isDisposed) != 0)
            {
                cache.Clear();
                return 0;
            }

            return kerning;
        }

        Task<CharacterGlyph> IResourceStore<CharacterGlyph>.GetAsync(string name, CancellationToken cancellationToken)
            => Task.Run(() =>
            {
                if (!tryParseCodepointFromResourceName(name, out int codepoint))
                    return null!;

                return Get(codepoint)!;
            }, cancellationToken);

        CharacterGlyph IResourceStore<CharacterGlyph>.Get(string name)
        {
            if (!tryParseCodepointFromResourceName(name, out int codepoint))
                return null!;

            return Get(codepoint)!;
        }

        public TextureUpload Get(string name)
        {
            if (Volatile.Read(ref isDisposed) != 0)
                return null!;

            if (name.Length > 1 && !name.StartsWith($@"{FontName}/", StringComparison.Ordinal))
                return null!;

            if (tryParseGlyphIndexFromResourceName(name, out uint glyphIndex))
                return Font.RasterizeGlyph(glyphIndex, rawVariation)!;

            if (!tryParseCodepointFromResourceName(name, out int codepoint))
                return null!;

            uint codepointGlyphIndex = Font.GetGlyphIndex(codepoint);

            return Font.RasterizeGlyph(codepointGlyphIndex, rawVariation)!;
        }

        public async Task<TextureUpload> GetAsync(string name, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref isDisposed) != 0)
                return null!;

            if (name.Length > 1 && !name.StartsWith($@"{FontName}/", StringComparison.Ordinal))
                return null!;

            if (tryParseGlyphIndexFromResourceName(name, out uint glyphIndex))
                return await Font.RasterizeGlyphAsync(glyphIndex, rawVariation, cancellationToken).ConfigureAwait(false);

            if (!tryParseCodepointFromResourceName(name, out int codepoint))
                return null!;

            uint codepointGlyphIndex = await Font.GetGlyphIndexAsync(codepoint).ConfigureAwait(false);

            return await Font.RasterizeGlyphAsync(codepointGlyphIndex, rawVariation, cancellationToken).ConfigureAwait(false);
        }

        public Stream GetStream(string name) => throw new NotSupportedException();

        public IEnumerable<string> GetAvailableResources()
        {
            if (Volatile.Read(ref isDisposed) != 0)
                return Array.Empty<string>();

            return Font.GetAvailableChars().Select(c => $@"{FontName}/{c}");
        }

        private static bool tryParseCodepointFromResourceName(string name, out int codepoint)
        {
            codepoint = 0;

            if (string.IsNullOrEmpty(name))
                return false;

            int slashIndex = name.LastIndexOf('/');
            string suffix = slashIndex >= 0 ? name[(slashIndex + 1)..] : name;

            if (suffix.Length == 0)
                return false;

            if (suffix.Length == 1)
            {
                codepoint = suffix[0];
                return true;
            }

            return int.TryParse(suffix, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out codepoint)
                   && Rune.IsValid(codepoint);
        }

        private bool tryParseGlyphIndexFromResourceName(string name, out uint glyphIndex)
        {
            glyphIndex = 0;

            if (string.IsNullOrEmpty(name))
                return false;

            int slashIndex = name.LastIndexOf('/');
            string suffix = slashIndex >= 0 ? name[(slashIndex + 1)..] : name;
            ReadOnlySpan<char> suffixSpan = suffix.AsSpan();

            if (!suffixSpan.StartsWith("gid-".AsSpan(), StringComparison.Ordinal))
                return false;

            ReadOnlySpan<char> idAndStoreId = suffixSpan[4..];
            int separator = idAndStoreId.IndexOf('-');

            return separator > 0
                   && uint.TryParse(idAndStoreId[..separator], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out glyphIndex)
                   && int.TryParse(idAndStoreId[(separator + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int storeId)
                   && storeId == GlyphStoreId;
        }
    }
}
