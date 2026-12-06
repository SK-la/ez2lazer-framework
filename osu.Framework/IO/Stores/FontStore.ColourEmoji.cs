// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Graphics.Textures;
using osu.Framework.Text;

namespace osu.Framework.IO.Stores
{
    public partial class FontStore
    {
        private readonly HashSet<IGlyphStore> colourEmojiGlyphStores = new HashSet<IGlyphStore>();
        private volatile IGlyphStore[] colourEmojiGlyphStoresSnapshot = [];

        /// <summary>
        /// Registers an outline glyph store as a global colour-emoji source. Matching codepoints are preferred over
        /// monochrome glyphs from UI fonts when they would otherwise satisfy <see cref="IGlyphStore.HasGlyph(int)"/>.
        /// </summary>
        public void AddColourEmojiGlyphStore(IGlyphStore store)
        {
            ArgumentNullException.ThrowIfNull(store);

            if (store is IResourceStore<TextureUpload> textureStore)
                AddTextureSource(textureStore);
            else
                throw new ArgumentException("A colour emoji store must also provide texture uploads.", nameof(store));

            lock (glyphStoreCollectionLock)
            {
                if (colourEmojiGlyphStores.Add(store))
                    colourEmojiGlyphStoresSnapshot = [.. colourEmojiGlyphStores];
            }
        }

        private bool isColourEmojiGlyphStore(IGlyphStore store)
            => colourEmojiGlyphStoresSnapshot.Length != 0 && colourEmojiGlyphStores.Contains(store);

        private bool shouldPreferColourEmojiFromDedicatedStores(string fontName, string glyphLookupFontName, int codepoint)
        {
            if (!GlyphEmoji.PrefersColourPresentation(codepoint))
                return false;

            IGlyphStore[] dedicatedStores = colourEmojiGlyphStoresSnapshot;

            if (dedicatedStores.Length == 0)
                return false;

            for (int i = 0; i < dedicatedStores.Length; i++)
            {
                IGlyphStore store = dedicatedStores[i];

                if (store.FontName.EndsWith(glyphLookupFontName ?? string.Empty, StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private void removeColourEmojiGlyphStore(IGlyphStore store)
        {
            lock (glyphStoreCollectionLock)
            {
                if (colourEmojiGlyphStores.Remove(store))
                    colourEmojiGlyphStoresSnapshot = [.. colourEmojiGlyphStores];
            }
        }
    }
}
