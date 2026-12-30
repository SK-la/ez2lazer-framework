// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Concurrent;
using osu.Framework.Graphics.Textures;
using osu.Framework.Text;

namespace osu.Framework.IO.Stores
{
    public partial class FontStore
    {
        private readonly ConcurrentDictionary<(string, int, int), CachedGlyph> lodArrayGlyphCache = new ConcurrentDictionary<(string, int, int), CachedGlyph>();
        private readonly ConcurrentDictionary<(string, int, int), CachedGlyph> lodNamespacedGlyphCache = new ConcurrentDictionary<(string, int, int), CachedGlyph>();
        private readonly ConcurrentDictionary<(OutlineGlyphStore, uint, int), ITexturedCharacterGlyph> lodShapedGlyphCache =
            new ConcurrentDictionary<(OutlineGlyphStore, uint, int), ITexturedCharacterGlyph>();
        private readonly ConcurrentDictionary<(OutlineGlyphStore, uint, int), ITexturedCharacterGlyph> lodShapedArrayGlyphCache =
            new ConcurrentDictionary<(OutlineGlyphStore, uint, int), ITexturedCharacterGlyph>();

        internal int NormalizeRasterResolution(int rasterResolution)
        {
            if (rasterResolution <= 0)
                return 0;

            int baseResolution = (int)Math.Round(ScaleAdjust);

            if (rasterResolution <= baseResolution)
                return 0;

            int capped = GlyphRasterLod.GetRasterResolution(ScaleAdjust, rasterResolution / ScaleAdjust);
            return capped <= baseResolution ? 0 : capped;
        }

        private void clearLodGlyphCaches()
        {
            lodArrayGlyphCache.Clear();
            lodNamespacedGlyphCache.Clear();

            lock (shapedGlyphCacheLock)
            {
                lodShapedGlyphCache.Clear();
                lodShapedArrayGlyphCache.Clear();
            }
        }

        private bool tryGetCachedLodGlyph(
            string fontName,
            int codepoint,
            bool useGlyphTextureArray,
            int rasterResolution,
            out ITexturedCharacterGlyph glyph,
            out FontStore sourceOwner)
        {
            rasterResolution = NormalizeRasterResolution(rasterResolution);

            if (rasterResolution == 0)
                return TryGetCachedSpriteTextGlyph(fontName, codepoint, useGlyphTextureArray, out glyph, out sourceOwner);

            bool array = useGlyphTextureArray && ensureGlyphTexturePool() != null;
            var cache = array ? lodArrayGlyphCache : lodNamespacedGlyphCache;

            if (!cache.TryGetValue((fontName, codepoint, rasterResolution), out CachedGlyph existing)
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

        private ITexturedCharacterGlyph getLodGlyph(string fontName, int codepoint, bool useGlyphTextureArray, int rasterResolution)
        {
            rasterResolution = NormalizeRasterResolution(rasterResolution);

            if (rasterResolution == 0)
                return get(fontName, codepoint, useGlyphTextureArray, out _, out _);

            var cache = useGlyphTextureArray ? lodArrayGlyphCache : lodNamespacedGlyphCache;
            var key = (fontName, codepoint, rasterResolution);

            if (cache.TryGetValue(key, out CachedGlyph existing)
                && !isLegacyGlyphInExplicitR8Mode(existing, useGlyphTextureArray)
                && (existing.Glyph != null || !anyFontLoadPending))
                return existing.Glyph;

            ITexturedCharacterGlyph baseGlyph = get(fontName, codepoint, useGlyphTextureArray, out object source, out int sourcePriority);

            if (baseGlyph == null)
                return null;

            ITexturedCharacterGlyph lodGlyph = tryCreateLodGlyph(baseGlyph, source, fontName, codepoint, useGlyphTextureArray, rasterResolution);

            // Leave transient misses uncached so the previous LOD stays on screen and preparation can retry.
            if (lodGlyph == null)
                return null;

            FontStore sourceOwner = this;

            if (source is FontStore nestedOwner)
                sourceOwner = nestedOwner;

            cache[key] = new CachedGlyph(lodGlyph, source, sourceOwner, sourcePriority, sourcePriority);
            return lodGlyph;
        }

        private ITexturedCharacterGlyph tryCreateLodGlyph(
            ITexturedCharacterGlyph baseGlyph,
            object source,
            string fontName,
            int codepoint,
            bool useGlyphTextureArray,
            int rasterResolution)
        {
            if (baseGlyph is ITexturedGlyphColour colour && colour.HasColour)
                return baseGlyph;

            if (source is FontStore nested)
                return nested.GetForSpriteText(fontName, codepoint, useGlyphTextureArray, rasterResolution);

            if (source is not OutlineGlyphStore outline)
                return baseGlyph;

            CharacterGlyph metrics = outline.Get(codepoint);

            if (metrics == null)
                return baseGlyph;

            LodRasterStatus status = rasterizeLodTexture(outline, codepoint, useGlyphTextureArray, rasterResolution, out Texture texture);

            if (status == LodRasterStatus.TransientFailure)
                return null;

            if (status != LodRasterStatus.Ready || texture == null)
                return baseGlyph;

            float layoutWidth = baseGlyph.Texture.Width;
            float layoutHeight = baseGlyph.Texture.Height;
            return new TexturedCharacterGlyph(metrics, texture, 1 / ScaleAdjust, layoutWidth, layoutHeight);
        }

        private ITexturedCharacterGlyph getCachedLodShapedGlyph(OutlineGlyphStore source, uint glyphIndex, bool useGlyphTextureArray, int rasterResolution)
        {
            rasterResolution = NormalizeRasterResolution(rasterResolution);

            if (rasterResolution == 0)
                return getCachedShapedBaseGlyph(source, glyphIndex, useGlyphTextureArray);

            var cache = useGlyphTextureArray ? lodShapedArrayGlyphCache : lodShapedGlyphCache;
            return cache.TryGetValue((source, glyphIndex, rasterResolution), out ITexturedCharacterGlyph cached) ? cached : null;
        }

        private ITexturedCharacterGlyph getLodShapedGlyph(OutlineGlyphStore source, uint glyphIndex, int codepoint, bool useGlyphTextureArray, int rasterResolution)
        {
            rasterResolution = NormalizeRasterResolution(rasterResolution);

            if (rasterResolution == 0)
                return getShapedBaseGlyph(source, glyphIndex, codepoint, useGlyphTextureArray);

            ITexturedCharacterGlyph cached = getCachedLodShapedGlyph(source, glyphIndex, useGlyphTextureArray, rasterResolution);

            if (cached != null)
                return cached;

            ITexturedCharacterGlyph baseGlyph = getShapedBaseGlyph(source, glyphIndex, codepoint, useGlyphTextureArray);

            if (baseGlyph == null)
                return null;

            if (baseGlyph is ITexturedGlyphColour colour && colour.HasColour)
                return baseGlyph;

            var glyphIndexStore = (IGlyphIndexStore)source;
            CharacterGlyph metrics = glyphIndexStore.GetGlyphByIndex(glyphIndex, codepoint);

            if (metrics == null)
                return baseGlyph;

            LodRasterStatus status = rasterizeLodShapedTexture(source, glyphIndex, codepoint, useGlyphTextureArray, rasterResolution, out Texture texture);

            if (status == LodRasterStatus.TransientFailure)
                return null;

            ITexturedCharacterGlyph lodGlyph = status == LodRasterStatus.Ready && texture != null
                ? new TexturedCharacterGlyph(metrics, texture, 1 / ScaleAdjust, baseGlyph.Texture.Width, baseGlyph.Texture.Height)
                : baseGlyph;

            var cache = useGlyphTextureArray ? lodShapedArrayGlyphCache : lodShapedGlyphCache;
            cache[(source, glyphIndex, rasterResolution)] = lodGlyph;
            return lodGlyph;
        }

        private LodRasterStatus rasterizeLodTexture(OutlineGlyphStore outline, int codepoint, bool useGlyphTextureArray, int rasterResolution, out Texture texture)
        {
            texture = null;

            if (!useGlyphTextureArray)
                return LodRasterStatus.PermanentFallback;

            try
            {
                return addLodCoverage(outline.GetCoverage(codepoint, rasterResolution), out texture);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
            {
                return LodRasterStatus.TransientFailure;
            }
        }

        private LodRasterStatus rasterizeLodShapedTexture(OutlineGlyphStore outline, uint glyphIndex, int codepoint, bool useGlyphTextureArray, int rasterResolution, out Texture texture)
        {
            texture = null;

            if (!useGlyphTextureArray)
                return LodRasterStatus.PermanentFallback;

            try
            {
                return addLodCoverage(((IGlyphIndexStore)outline).GetGlyphCoverage(glyphIndex, rasterResolution), out texture);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
            {
                return LodRasterStatus.TransientFailure;
            }
        }

        internal static bool ExceedsLodAtlasHalfPage(int width, int height)
            => width > GlyphTexturePool.DEFAULT_PAGE_SIZE / 2 || height > GlyphTexturePool.DEFAULT_PAGE_SIZE / 2;

        private LodRasterStatus addLodCoverage(GlyphCoverageUpload coverage, out Texture texture)
        {
            texture = null;

            if (coverage == null)
                return LodRasterStatus.PermanentFallback;

            using (coverage)
            {
                // Reject before asking the pool for a page. An oversized glyph must not allocate or retry rasterisation.
                if (ExceedsLodAtlasHalfPage(coverage.Width, coverage.Height))
                    return LodRasterStatus.PermanentFallback;

                GlyphTexturePool pool = ensureGlyphTexturePool();

                if (pool == null || !pool.TryPreparePageForGlyph())
                    return LodRasterStatus.TransientFailure;

                if (tryAddLodGlyphTextureArray(coverage, out GlyphAtlasRegion region))
                {
                    texture = region;
                    return LodRasterStatus.Ready;
                }
            }

            return LodRasterStatus.TransientFailure;
        }

        private bool tryAddLodGlyphTextureArray(GlyphCoverageUpload upload, out GlyphAtlasRegion glyph)
        {
            glyph = null;

            try
            {
                return glyphTexturePool!.TryAdd(upload, out glyph);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
            {
                glyph = null;
                return false;
            }
        }

        private enum LodRasterStatus
        {
            Ready,
            TransientFailure,
            PermanentFallback,
        }
    }
}
