// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Text;

namespace osu.Framework.IO.Stores
{
    public partial class FontStore
    {
        private readonly Lock systemFontRegistrationLock = new Lock();
        private readonly HashSet<SystemFontRegistration> systemFontRegistrations = new HashSet<SystemFontRegistration>();
        private bool systemFontRegistrationsDisposed;

        /// <summary>
        /// Creates a runtime system font selection whose <see cref="SystemFontRegistration.Font"/> remains stable across selections.
        /// </summary>
        /// <param name="size">The font size exposed by the returned font usage.</param>
        public SystemFontRegistration CreateSystemFontRegistration(float size = 20)
        {
            lock (systemFontRegistrationLock)
            {
                ObjectDisposedException.ThrowIf(systemFontRegistrationsDisposed, this);
                var registration = new SystemFontRegistration(this, Renderer, size);
                systemFontRegistrations.Add(registration);
                return registration;
            }
        }

        internal void UnregisterSystemFontRegistration(SystemFontRegistration registration)
        {
            lock (systemFontRegistrationLock)
                systemFontRegistrations.Remove(registration);
        }

        internal bool TryAddSystemFontStore(SystemFontRegistration registration, ITextureStore store)
        {
            lock (systemFontRegistrationLock)
            {
                if (systemFontRegistrationsDisposed || !systemFontRegistrations.Contains(registration))
                    return false;

                AddStore(store);
                return true;
            }
        }

        private void disposeSystemFontRegistrations()
        {
            SystemFontRegistration[] registrations;

            lock (systemFontRegistrationLock)
            {
                if (systemFontRegistrationsDisposed)
                    return;

                systemFontRegistrationsDisposed = true;
                registrations = [.. systemFontRegistrations];
                systemFontRegistrations.Clear();
            }

            foreach (SystemFontRegistration registration in registrations)
                registration.Dispose();
        }
    }

    /// <summary>
    /// Owns one runtime-selectable system font while keeping a stable <see cref="FontUsage"/> for text drawables.
    /// </summary>
    public sealed class SystemFontRegistration : IDisposable
    {
        private static int nextRegistrationId;

        private readonly FontStore owner;
        private readonly IRenderer renderer;
        private readonly Lock gate = new Lock();
        private readonly string fontName;

        private FontStore? activeStore;
        private string? selectedFamily;
        private string? selectedStyle;
        private long selectionVersion;
        private bool disposed;

        internal SystemFontRegistration(FontStore owner, IRenderer renderer, float size)
        {
            this.owner = owner;
            this.renderer = renderer;
            fontName = $"SystemFont-{Interlocked.Increment(ref nextRegistrationId)}";
            Font = new FontUsage(fontName, size);
        }

        /// <summary>
        /// The stable font usage to assign to <see cref="SpriteText.Font"/>.
        /// </summary>
        public FontUsage Font { get; }

        /// <summary>
        /// Whether a successfully loaded face is currently selected.
        /// </summary>
        public bool IsReady
        {
            get
            {
                lock (gate)
                    return activeStore != null;
            }
        }

        /// <summary>
        /// The selected installed family, or <see langword="null"/> before the first successful selection.
        /// </summary>
        public string? SelectedFamily
        {
            get
            {
                lock (gate)
                    return selectedFamily;
            }
        }

        /// <summary>
        /// The selected style, or <see langword="null"/> when the catalog selected the family's normal style.
        /// </summary>
        public string? SelectedStyle
        {
            get
            {
                lock (gate)
                    return selectedStyle;
            }
        }

        /// <summary>
        /// Loads and selects an installed system font. The current face remains active until the new face is ready.
        /// </summary>
        /// <param name="familyName">The exact installed family name.</param>
        /// <param name="styleName">An optional exact installed style name.</param>
        /// <param name="preloadCodepoints">Optional codepoints to rasterize before publishing the selection.</param>
        /// <param name="maximumPreloadBatchDuration">Maximum time spent in one preload batch.</param>
        /// <param name="cancellationToken">Cancels the catalog lookup or pending selection.</param>
        /// <returns><see langword="true"/> when this call published the selection; <see langword="false"/> when a newer selection superseded it.</returns>
        public async Task<bool> SelectAsync(string familyName,
                                            string? styleName = null,
                                            IEnumerable<int>? preloadCodepoints = null,
                                            TimeSpan? maximumPreloadBatchDuration = null,
                                            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(familyName);

            long version;

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);

                if (activeStore != null
                    && string.Equals(selectedFamily, familyName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(selectedStyle, styleName, StringComparison.OrdinalIgnoreCase))
                {
                    // Cancel any pending selection that would otherwise replace the reaffirmed font.
                    selectionVersion++;
                    return true;
                }

                version = ++selectionVersion;
            }

            SystemFontCatalog.OpenedSystemFont opened = await SystemFontCatalog.OpenFontAsync(familyName, styleName, cancellationToken).ConfigureAwait(false);

            lock (gate)
            {
                if (disposed || version != selectionVersion)
                {
                    opened.Stream.Dispose();
                    return false;
                }
            }

            OutlineGlyphStore? glyphStore = null;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                glyphStore = new OutlineGlyphStore(opened.Stream, fontName, opened.FaceIndex, opened.Variation);
                await glyphStore.LoadFontAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                glyphStore?.Dispose();

                if (glyphStore == null)
                    opened.Stream.Dispose();

                throw;
            }

            FontStore newStore = new FontStore(renderer, store: null, scaleAdjust: owner.ScaleAdjust, minFilterMode: TextureFilteringMode.Linear);
            bool published = false;

            try
            {
                newStore.AddSystemFontStore(glyphStore!);

                if (preloadCodepoints != null)
                {
                    TimeSpan batchDuration = maximumPreloadBatchDuration ?? TimeSpan.FromMilliseconds(2);
                    await newStore.PreloadGlyphsAsync(fontName, preloadCodepoints, batchDuration, cancellationToken).ConfigureAwait(false);
                }

                FontStore? oldStore;

                lock (gate)
                {
                    if (disposed || version != selectionVersion)
                        return false;

                    oldStore = activeStore;

                    if (!owner.TryAddSystemFontStore(this, newStore))
                        return false;

                    activeStore = newStore;
                    selectedFamily = familyName;
                    selectedStyle = styleName;
                }

                if (oldStore != null)
                {
                    owner.RemoveStore(oldStore);
                    retire(oldStore);
                }

                newStore = null!;
                published = true;
                return true;
            }
            finally
            {
                if (!published)
                    retire(newStore);
            }
        }

        public void Dispose()
        {
            FontStore? oldStore;

            lock (gate)
            {
                if (disposed)
                    return;

                disposed = true;
                selectionVersion++;
                oldStore = activeStore;
                activeStore = null;
                selectedFamily = null;
                selectedStyle = null;
            }

            owner.UnregisterSystemFontRegistration(this);

            if (oldStore != null)
            {
                owner.RemoveStore(oldStore);
                retire(oldStore);
            }
        }

        private void retire(FontStore store)
        {
            renderer.ScheduleDisposal(static retired => retired.Dispose(), store);
        }
    }
}
