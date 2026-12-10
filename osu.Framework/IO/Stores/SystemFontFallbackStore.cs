// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;
using osu.Framework.Text;
using SkiaSharp;

namespace osu.Framework.IO.Stores
{
    internal sealed class SystemFontFallbackStore : FontStore
    {
        private readonly object fallbackLock = new object();
        private readonly HashSet<int> attemptedCodepoints = new HashSet<int>();
        private readonly HashSet<string> registeredFaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public SystemFontFallbackStore(IRenderer renderer)
            : base(renderer, scaleAdjust: 100, minFilterMode: TextureFilteringMode.Linear)
        {
        }

        internal override ITexturedCharacterGlyph GetForSpriteText(string fontName, int codepoint, bool useGlyphTextureArray)
        {
            ITexturedCharacterGlyph? glyph = base.GetForSpriteText(string.Empty, codepoint, useGlyphTextureArray);

            if (glyph != null)
                return glyph!;

            registerFallback(fontName, codepoint);
            return base.GetForSpriteText(string.Empty, codepoint, useGlyphTextureArray);
        }

        private void registerFallback(string? requestedFontName, int codepoint)
        {
            lock (fallbackLock)
            {
                if (!attemptedCodepoints.Add(codepoint))
                    return;

                SKTypeface? typeface = null;

                try
                {
                    typeface = SKFontManager.Default.MatchCharacter(
                        string.IsNullOrEmpty(requestedFontName) ? "sans-serif" : requestedFontName,
                        getLanguagePreferences(codepoint),
                        codepoint);

                    if (typeface == null)
                    {
                        if (!string.IsNullOrEmpty(requestedFontName))
                            typeface = SKFontManager.Default.MatchCharacter("sans-serif", getLanguagePreferences(codepoint), codepoint);

                        if (typeface == null)
                            return;
                    }

                    string family = typeface.FamilyName;
                    string faceKey = $"{family}\0{typeface.FontStyle}";

                    if (registeredFaces.Contains(faceKey))
                    {
                        typeface.Dispose();
                        return;
                    }

                    SystemFontCatalog.OpenedSystemFont opened = SystemFontCatalog.OpenFont(typeface);
                    typeface = null;

                    string glyphStoreName = $"SystemFallback-{registeredFaces.Count}";
                    OutlineGlyphStore glyphStore;

                    try
                    {
                        glyphStore = new OutlineGlyphStore(opened.Stream, glyphStoreName, opened.FaceIndex, opened.Variation);
                    }
                    catch
                    {
                        opened.Stream.Dispose();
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

        private static string[] getLanguagePreferences(int codepoint)
        {
            string currentLanguage = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            string? scriptLanguage = codepoint switch
            {
                >= 0x1100 and <= 0x11ff or >= 0x3130 and <= 0x318f or >= 0xa960 and <= 0xa97f or >= 0xac00 and <= 0xd7af or >= 0xd7b0 and <= 0xd7ff => "ko",
                >= 0x3040 and <= 0x30ff or >= 0x31f0 and <= 0x31ff => "ja",
                _ => null,
            };

            if (scriptLanguage == null)
                return string.IsNullOrWhiteSpace(currentLanguage) ? Array.Empty<string>() : new[] { currentLanguage };

            if (string.Equals(currentLanguage, scriptLanguage, StringComparison.OrdinalIgnoreCase))
                return new[] { scriptLanguage };

            return string.IsNullOrWhiteSpace(currentLanguage)
                ? new[] { scriptLanguage }
                : new[] { currentLanguage, scriptLanguage };
        }
    }
}
