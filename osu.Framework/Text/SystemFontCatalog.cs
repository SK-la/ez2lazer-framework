// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.IO.Stores;
using SkiaSharp;

namespace osu.Framework.Text
{
    /// <summary>
    /// Lists installed system font families and opens selected faces without copying their font data into managed memory.
    /// </summary>
    public static class SystemFontCatalog
    {
        private static readonly Lock family_cache_lock = new Lock();
        private static Task<IReadOnlyList<string>>? cachedFamilyNames;

        /// <summary>
        /// Gets the installed font family names. The native catalog is queried on a worker thread and cached for this process.
        /// </summary>
        /// <param name="cancellationToken">Cancels waiting for the shared catalog query.</param>
        public static Task<IReadOnlyList<string>> GetFontFamiliesAsync(CancellationToken cancellationToken = default)
        {
            Task<IReadOnlyList<string>> query;

            lock (family_cache_lock)
                query = cachedFamilyNames ??= Task.Run(getFontFamilies, cancellationToken);

            return query.WaitAsync(cancellationToken);
        }

        /// <summary>
        /// Gets the style names for an installed family without opening any font faces.
        /// </summary>
        public static Task<IReadOnlyList<string>> GetFontStylesAsync(string familyName, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(familyName);

            return Task.Run(() => getFontStyles(familyName, cancellationToken), cancellationToken);
        }

        /// <summary>
        /// Discards the cached family list so the next query can observe fonts installed during this process.
        /// </summary>
        public static void RefreshFontFamilies()
        {
            lock (family_cache_lock)
                cachedFamilyNames = null;
        }

        internal static Task<OpenedSystemFont> OpenFontAsync(string familyName, string? styleName, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(familyName);

            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                SKTypeface? typeface = matchTypeface(familyName, styleName);

                if (typeface == null)
                    throw new ArgumentException($"No installed system font family named '{familyName}' was found.", nameof(familyName));

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FontVariation? variation = getVariation(typeface);
                    var store = new TypefaceResourceStore(typeface, out int faceIndex);
                    typeface = null;
                    return new OpenedSystemFont(store, faceIndex, variation);
                }
                finally
                {
                    typeface?.Dispose();
                }
            }, cancellationToken);
        }

        internal static OpenedSystemFont OpenFont(SKTypeface typeface)
        {
            ArgumentNullException.ThrowIfNull(typeface);

            try
            {
                FontVariation? variation = getVariation(typeface);
                var store = new TypefaceResourceStore(typeface, out int faceIndex);
                typeface = null!;
                return new OpenedSystemFont(store, faceIndex, variation);
            }
            finally
            {
                typeface?.Dispose();
            }
        }

        private static SKTypeface? matchTypeface(string familyName, string? styleName)
        {
            using SKFontStyleSet styles = SKFontManager.Default.GetFontStyles(familyName);

            if (styles.Count == 0)
                return null;

            if (styleName == null)
                return styles.CreateTypeface(SKFontStyle.Normal);

            for (int i = 0; i < styles.Count; i++)
            {
                if (string.Equals(styles.GetStyleName(i), styleName, StringComparison.OrdinalIgnoreCase))
                    return styles.CreateTypeface(i);
            }

            throw new ArgumentException($"The font family '{familyName}' has no style named '{styleName}'.", nameof(styleName));
        }

        private static IReadOnlyList<string> getFontFamilies()
        {
            return Array.AsReadOnly(SKFontManager.Default.FontFamilies
                                                 .Where(static family => !string.IsNullOrWhiteSpace(family))
                                                 .Distinct(StringComparer.OrdinalIgnoreCase)
                                                 .OrderBy(static family => family, StringComparer.CurrentCultureIgnoreCase)
                                                 .ToArray());
        }

        private static IReadOnlyList<string> getFontStyles(string familyName, CancellationToken cancellationToken)
        {
            using SKFontStyleSet styles = SKFontManager.Default.GetFontStyles(familyName);
            string[] names = new string[styles.Count];

            for (int i = 0; i < names.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                names[i] = styles.GetStyleName(i);
            }

            return Array.AsReadOnly(names);
        }

        private static FontVariation? getVariation(SKTypeface typeface)
        {
            SKFontVariationPositionCoordinate[] positions = typeface.VariationDesignPosition;

            if (positions.Length == 0)
                return null;

            var axes = new Dictionary<string, double>(StringComparer.Ordinal);

            foreach (SKFontVariationPositionCoordinate position in positions)
            {
                string tag = position.Axis.ToString();

                if (tag.Length == 4 && float.IsFinite(position.Value))
                    axes[tag] = position.Value;
            }

            return axes.Count == 0 ? null : new FontVariation { Axes = axes };
        }

        internal readonly record struct OpenedSystemFont(IResourceStore<byte[]> Store, int FaceIndex, FontVariation? Variation);

        private sealed class TypefaceResourceStore : IResourceStore<byte[]>
        {
            private readonly Lock gate = new Lock();
            private SKTypeface? typeface;
            private SKStreamAsset? firstFontData;
            private int activeStreamCount;
            private bool disposeRequested;

            public TypefaceResourceStore(SKTypeface typeface, out int faceIndex)
            {
                this.typeface = typeface;
                firstFontData = typeface.OpenStream(out faceIndex);

                if (firstFontData == null)
                    throw new InvalidOperationException($"The system font family '{typeface.FamilyName}' could not be opened.");
            }

            public byte[] Get(string name) => throw new NotSupportedException();

            public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default)
                => Task.FromException<byte[]>(new NotSupportedException());

            public Stream? GetStream(string name)
            {
                lock (gate)
                {
                    if (disposeRequested || typeface == null)
                        return null;

                    SKStreamAsset? fontData = firstFontData;
                    firstFontData = null;
                    fontData ??= typeface.OpenStream(out _);

                    if (fontData == null)
                        return null;

                    try
                    {
                        var stream = new TypefaceStream(fontData, this);
                        activeStreamCount++;
                        return stream;
                    }
                    catch
                    {
                        fontData.Dispose();
                        throw;
                    }
                }
            }

            public IEnumerable<string> GetAvailableResources() => Array.Empty<string>();

            public void Dispose()
            {
                SKStreamAsset? unusedFontData;
                SKTypeface? typefaceToDispose;

                lock (gate)
                {
                    if (disposeRequested)
                        return;

                    disposeRequested = true;
                    unusedFontData = firstFontData;
                    firstFontData = null;
                    typefaceToDispose = activeStreamCount == 0 ? takeTypeface() : null;
                }

                try
                {
                    unusedFontData?.Dispose();
                }
                finally
                {
                    typefaceToDispose?.Dispose();
                }
            }

            public void StreamClosed()
            {
                SKTypeface? typefaceToDispose = null;

                lock (gate)
                {
                    activeStreamCount--;

                    if (disposeRequested && activeStreamCount == 0)
                        typefaceToDispose = takeTypeface();
                }

                typefaceToDispose?.Dispose();
            }

            private SKTypeface? takeTypeface()
            {
                SKTypeface? result = typeface;
                typeface = null;
                return result;
            }
        }

        private sealed class TypefaceStream : Stream
        {
            private SKStreamAsset? fontData;
            private readonly TypefaceResourceStore owner;

            public TypefaceStream(SKStreamAsset fontData, TypefaceResourceStore owner)
            {
                this.fontData = fontData;
                this.owner = owner;
            }

            public override bool CanRead => fontData != null;

            public override bool CanSeek => fontData != null && fontData.HasPosition;

            public override bool CanWrite => false;

            public override long Length => currentFontData.Length;

            public override long Position
            {
                get => currentFontData.Position;
                set => Seek(value, SeekOrigin.Begin);
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
                => Read(buffer.AsSpan(offset, count));

            public override unsafe int Read(Span<byte> buffer)
            {
                if (buffer.IsEmpty)
                    return 0;

                fixed (byte* bufferPointer = buffer)
                    return currentFontData.Read((IntPtr)bufferPointer, buffer.Length);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                long position = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => Position + offset,
                    SeekOrigin.End => Length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin)),
                };

                if (position < 0 || position > int.MaxValue || !currentFontData.Seek((int)position))
                    throw new IOException("The system font stream could not seek to the requested position.");

                return Position;
            }

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    SKStreamAsset? stream = Interlocked.Exchange(ref fontData, null);

                    if (stream != null)
                    {
                        try
                        {
                            stream.Dispose();
                        }
                        finally
                        {
                            owner.StreamClosed();
                        }
                    }
                }

                base.Dispose(disposing);
            }

            private SKStreamAsset currentFontData
                => fontData ?? throw new ObjectDisposedException(nameof(TypefaceStream));
        }
    }
}
