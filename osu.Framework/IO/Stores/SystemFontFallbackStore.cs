// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;
using osu.Framework.Text;
using SkiaSharp;

namespace osu.Framework.IO.Stores
{
    internal sealed class SystemFontFallbackStore : FontStore
    {
        private readonly Lock fallbackLock = new Lock();
        private readonly HashSet<(string FontName, int Codepoint)> attemptedCodepoints = new HashSet<(string, int)>();
        private readonly HashSet<string> registeredFaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int nextGlyphStoreId;

        public SystemFontFallbackStore(IRenderer renderer)
            : base(renderer, scaleAdjust: 100, minFilterMode: TextureFilteringMode.Linear)
        {
        }

        internal override ITexturedCharacterGlyph GetForSpriteText(string fontName, int codepoint, bool useGlyphTextureArray)
            => GetForSpriteText(fontName, codepoint, useGlyphTextureArray, 0);

        internal override ITexturedCharacterGlyph GetForSpriteText(string fontName, int codepoint, bool useGlyphTextureArray, int rasterResolution)
        {
            (string fallbackFontName, SKFontStyle fontStyle) = getFallbackStyle(fontName);
            ITexturedCharacterGlyph? glyph = base.GetForSpriteText(fallbackFontName, codepoint, useGlyphTextureArray, rasterResolution);

            if (glyph != null)
                return glyph;

            registerFallback(fallbackFontName, fontStyle, codepoint);
            return base.GetForSpriteText(fallbackFontName, codepoint, useGlyphTextureArray, rasterResolution);
        }

        internal override bool TryShapeText(string? fontName, string text, out ShapedText shapedText)
        {
            string fallbackFontName = getFallbackStyle(fontName).FontName;
            return base.TryShapeText(fallbackFontName, text, out shapedText);
        }

        internal override bool TryShapeText(string? fontName, string text, int paragraphLevel, out ShapedText shapedText)
        {
            string fallbackFontName = getFallbackStyle(fontName).FontName;
            return base.TryShapeText(fallbackFontName, text, paragraphLevel, out shapedText);
        }

        internal override bool TrySelectOutlineGlyphStoreForCluster(string fontName, string text, int start, int length, out FontStore owner, out OutlineGlyphStore outlineGlyphStore)
        {
            string fallbackFontName = getFallbackStyle(fontName).FontName;
            return base.TrySelectOutlineGlyphStoreForCluster(fallbackFontName, text, start, length, out owner, out outlineGlyphStore);
        }

        private void registerFallback(string fallbackFontName, SKFontStyle fontStyle, int codepoint)
        {
            lock (fallbackLock)
            {
                if (!attemptedCodepoints.Add((fallbackFontName, codepoint)))
                    return;

                SKTypeface? typeface = null;

                try
                {
                    string language = CultureInfo.CurrentUICulture.Name;
                    string[] languages = string.IsNullOrWhiteSpace(language) ? Array.Empty<string>() : new[] { language };
                    typeface = SKFontManager.Default.MatchCharacter("sans-serif", fontStyle, languages, codepoint);

                    if (typeface == null)
                        return;

                    string family = typeface.FamilyName;
                    string faceKey = $"{fallbackFontName}\0{family}\0{typeface.FontStyle}";

                    if (registeredFaces.Contains(faceKey))
                    {
                        typeface.Dispose();
                        return;
                    }

                    SystemFontCatalog.OpenedSystemFont opened = SystemFontCatalog.OpenFont(typeface);
                    typeface = null;

                    OutlineGlyphStore glyphStore;

                    try
                    {
                        // Keep the style alias as a suffix for FontStore lookup while isolating each face's atlas cache prefix.
                        string glyphStoreName = $"SystemFallbackFace-{++nextGlyphStoreId}-{fallbackFontName}";
                        glyphStore = new OutlineGlyphStore(opened.Store, "system-font", glyphStoreName, opened.FaceIndex, opened.Variation);
                    }
                    catch
                    {
                        opened.Store.Dispose();
                        throw;
                    }

                    try
                    {
                        AddTextureSource(glyphStore);
                        registeredFaces.Add(faceKey);
                    }
                    catch
                    {
                        glyphStore.Dispose();
                        throw;
                    }

                    Logger.Log($"System font fallback selected '{family}' for U+{codepoint:X4}.", level: LogLevel.Debug);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
                {
                    typeface?.Dispose();
                    Logger.Log($"System font fallback failed for U+{codepoint:X4}: {exception.Message}", level: LogLevel.Verbose);
                }
            }
        }

        private static (string FontName, SKFontStyle Style) getFallbackStyle(string? fontName)
        {
            fontName ??= string.Empty;

            string styleName = fontName.EndsWith("Italic", StringComparison.Ordinal) ? "Italic" : string.Empty;
            int weightSeparator = fontName.LastIndexOf('-');
            string weightName = weightSeparator < 0
                ? "Regular"
                : fontName[(weightSeparator + 1)..].Replace("Italic", string.Empty, StringComparison.Ordinal);

            SKFontStyleWeight weight = weightName switch
            {
                "Light" => SKFontStyleWeight.Light,
                "Medium" => SKFontStyleWeight.Medium,
                "SemiBold" => SKFontStyleWeight.SemiBold,
                "Bold" => SKFontStyleWeight.Bold,
                "Black" => SKFontStyleWeight.Black,
                _ => SKFontStyleWeight.Normal,
            };

            if (weightName is not ("Light" or "Medium" or "SemiBold" or "Bold" or "Black"))
                weightName = "Regular";

            SKFontStyleSlant slant = styleName.Length == 0 ? SKFontStyleSlant.Upright : SKFontStyleSlant.Italic;
            string fallbackFontName = $"SystemFallback-{weightName}{styleName}";

            return (fallbackFontName, new SKFontStyle(weight, SKFontStyleWidth.Normal, slant));
        }
    }
}
