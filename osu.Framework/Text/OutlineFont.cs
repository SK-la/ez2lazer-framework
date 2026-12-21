// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FreeTypeSharp;
using HarfBuzzSharp;
using Meziantou.Framework;
using osu.Framework.Extensions;
using osu.Framework.Extensions.EnumExtensions;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Logging;
using static FreeTypeSharp.FT;
using static FreeTypeSharp.FT_Error;
using static FreeTypeSharp.FT_FACE_FLAG;
using static FreeTypeSharp.FT_Kerning_Mode_;
using static FreeTypeSharp.FT_LOAD;
using static FreeTypeSharp.FT_Pixel_Mode_;
using Buffer = HarfBuzzSharp.Buffer;

namespace osu.Framework.Text
{
    /// <summary>
    /// Handles outline fonts using FreeType.
    /// </summary>
    public class OutlineFont : IDisposable
    {
#if __IOS__
        [StructLayout(LayoutKind.Sequential)]
        private struct FT_SfntName_
        {
            public ushort platform_id;
            public ushort encoding_id;
            public ushort language_id;
            public ushort name_id;
            public unsafe byte* @string;
            public uint string_len;
        }

        [DllImport("__Internal", EntryPoint = "FT_Get_Sfnt_Name_Count", CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe uint ftGetSfntNameCountInternal(FT_FaceRec_* face);

        [DllImport("__Internal", EntryPoint = "FT_Get_Sfnt_Name", CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe FT_Error ftGetSfntNameInternal(FT_FaceRec_* face, uint index, FT_SfntName_* nameEntry);

        private static unsafe uint FT_Get_Sfnt_Name_Count(FT_FaceRec_* face)
            => ftGetSfntNameCountInternal(face);

        private static unsafe FT_Error FT_Get_Sfnt_Name(FT_FaceRec_* face, uint index, FT_SfntName_* nameEntry)
            => ftGetSfntNameInternal(face, index, nameEntry);
#endif

        /// <summary>
        /// An instance of the FreeType library.
        /// </summary>
        private static readonly unsafe FT_LibraryRec_* library;

        /// <summary>
        /// Locks <see cref="library"/> for opening and closing fonts.
        /// </summary>
        private static readonly Lock library_lock = new Lock();

        /// <summary>
        /// The underlying unmanaged font handle.
        /// </summary>
        private unsafe FT_FaceRec_* face => (FT_FaceRec_*)completionSource.Task.GetResultSafely();

        /// <summary>
        /// Locks <see cref="face"/> and its glyph slot for exclusive access.
        /// </summary>
        private readonly object faceLock = new object();

        private const int kerning_glyph_index_cache_limit = 4096;
        private Dictionary<int, uint>? kerningGlyphIndices;

        private readonly TaskCompletionSource<nint> completionSource = new TaskCompletionSource<nint>();

        private int isDisposed;

        private readonly Dictionary<string, uint> axes = new Dictionary<string, uint>();

        private readonly Dictionary<string, CLong> axisDefaults = new Dictionary<string, CLong>();

        private readonly Dictionary<string, uint> namedInstances = new Dictionary<string, uint>();

        /// <summary>
        /// The name of the underlying asset.
        /// </summary>
        public string AssetPath { get; }

        public string AssetName => AssetPath.Split('/').Last();

        /// <summary>
        /// Whether this font contains colour bitmap glyphs (e.g. CBDT/CBLC emoji) that should not be tinted.
        /// </summary>
        public bool HasColourGlyphs { get; private set; }

        /// <summary>
        /// Whether colour glyphs are served from fixed bitmap strikes (CBDT/CBLC) rather than scalable outlines.
        /// </summary>
        public bool UsesFixedBitmapStrikes { get; private set; }

        private int selectedBitmapStrikeIndex = -1;

        private CbdtPngGlyphReader? cbdtPngReader;

        private Face? harfBuzzFace;
        private Blob? harfBuzzBlob;

        /// <summary>
        /// The font's index in a font collection.
        /// </summary>
        public int FaceIndex { get; }

        /// <summary>
        /// The resolution of the rendered glyphs in pixels per line.
        /// </summary>
        public uint Resolution { get; init; } = 100;

        public float Baseline => getEmResolution();

        private uint appliedEmPixelSize;

        private uint getEmResolution() => GetEmPixelSize(0);

        internal uint GetEmPixelSize(float rasterResolution)
        {
            float resolution = rasterResolution > 0 ? rasterResolution : Resolution;
            return (uint)Math.Ceiling(resolution / 1.2);
        }

        protected readonly ResourceStore<byte[]> Store;

        /// <summary>
        /// Initialize FreeType for loading outline fonts.
        /// </summary>
        /// <exception cref="FreeTypeException">FreeType failed to initialize.</exception>
        static unsafe OutlineFont()
        {
            FT_Error error;

            fixed (FT_LibraryRec_** pp = &library)
            {
                error = FT_Init_FreeType(pp);
            }

            if (error != FT_Err_Ok) throw new FreeTypeException(error);
        }

        private static unsafe bool ensurePlutoSvgHooksRegistered()
        {
            lock (library_lock)
                return NativePlutoSvgFt.TryRegister(library);
        }

        /// <summary>
        /// Read a displayable family name from a font file without keeping the face open.
        /// Prefers SFNT name table (Typographic Family / Font Family) over FreeType's ASCII <c>family_name</c>.
        /// </summary>
        public static unsafe string? TryGetFamilyName(string filePath, int faceIndex = 0)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;

            FT_FaceRec_* face = null;
            byte[] pathBytes = Encoding.UTF8.GetBytes(filePath + '\0');

            fixed (byte* pathPtr = pathBytes)
            {
                lock (library_lock)
                {
                    FT_Error error = FT_New_Face(library, pathPtr, new CLong(faceIndex), &face);

                    if (error != FT_Err_Ok || face == null)
                        return null;

                    try
                    {
                        string? sfnt = tryGetSfntFamilyName(face);

                        if (!isUnusableFamilyName(sfnt))
                            return sfnt;

                        string? ascii = face->family_name != null
                            ? Marshal.PtrToStringUTF8((nint)face->family_name)
                            : null;

                        if (!isUnusableFamilyName(ascii))
                            return ascii;

                        return Path.GetFileNameWithoutExtension(filePath);
                    }
                    finally
                    {
                        FT_Done_Face(face);
                    }
                }
            }
        }

        /// <summary>
        /// Returns true if the face contains at least one of the given Unicode codepoints (face is not kept open).
        /// </summary>
        public static unsafe bool TryHasAnyCodepoint(string filePath, int faceIndex, ReadOnlySpan<int> codepoints)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || codepoints.Length == 0)
                return false;

            FT_FaceRec_* face = null;
            byte[] pathBytes = Encoding.UTF8.GetBytes(filePath + '\0');

            fixed (byte* pathPtr = pathBytes)
            {
                lock (library_lock)
                {
                    FT_Error error = FT_New_Face(library, pathPtr, new CLong(faceIndex), &face);

                    if (error != FT_Err_Ok || face == null)
                        return false;

                    try
                    {
                        foreach (int cp in codepoints)
                        {
                            if (FT_Get_Char_Index(face, new CULong((uint)cp)) != 0)
                                return true;
                        }

                        return false;
                    }
                    finally
                    {
                        FT_Done_Face(face);
                    }
                }
            }
        }

        private static bool isUnusableFamilyName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return true;

            foreach (char c in name)
            {
                if (c != '?')
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Prefer name id 16 (Typographic Family), then 1 (Font Family), matching current UI language when possible.
        /// </summary>
        private static unsafe string? tryGetSfntFamilyName(FT_FaceRec_* face)
        {
            ushort preferredLang = (ushort)(CultureInfo.CurrentUICulture.LCID & 0xffff);
            const ushort en_us = 0x0409;

            string? bestId16 = null;
            string? bestId1 = null;
            int bestId16Score = -1;
            int bestId1Score = -1;

            var nameEntry = new FT_SfntName_();
            uint nameCount = FT_Get_Sfnt_Name_Count(face);

            for (uint i = 0; i < nameCount; ++i)
            {
                if (FT_Get_Sfnt_Name(face, i, &nameEntry) != 0)
                    continue;

                if (nameEntry.name_id is not (1 or 16))
                    continue;

                string? decoded = decodeNameEntry(&nameEntry);

                if (isUnusableFamilyName(decoded))
                    continue;

                int score = scoreSfntName(nameEntry.platform_id, nameEntry.language_id, preferredLang, en_us);

                if (nameEntry.name_id == 16)
                {
                    if (score > bestId16Score)
                    {
                        bestId16Score = score;
                        bestId16 = decoded;
                    }
                }
                else if (score > bestId1Score)
                {
                    bestId1Score = score;
                    bestId1 = decoded;
                }
            }

            return bestId16 ?? bestId1;
        }

        private static int scoreSfntName(ushort platformId, ushort languageId, ushort preferredLang, ushort enUs)
        {
            // Higher is better. Prefer Microsoft Unicode platform with matching language.
            int score = 0;

            if (platformId == TT_PLATFORM_MICROSOFT)
                score += 100;
            else if (platformId == TT_PLATFORM_APPLE_UNICODE)
                score += 50;
            else
                return score;

            if (languageId == preferredLang)
                score += 20;
            else if (languageId == enUs)
                score += 10;
            else if ((languageId & 0xff) == (preferredLang & 0xff))
                score += 5;

            return score;
        }

        /// <summary>
        /// Open an outline font.
        /// </summary>
        /// <param name="store">The resource store to use.</param>
        /// <param name="assetName">The font to open.</param>
        /// <param name="faceIndex">
        /// The index of the font in the file. Set to 0 (the default) if
        /// the file is not a collection (<c>.ttc</c>).
        /// </param>
        /// <remarks>
        /// Calling the constructor alone does not load the font. To load it, call
        /// <see cref="LoadAsync"/>.
        /// </remarks>
        public OutlineFont(IResourceStore<byte[]> store, string assetName, int faceIndex = 0)
        {
            Store = new ResourceStore<byte[]>(store);

            Store.AddExtension("ttf");
            Store.AddExtension("otf");
            Store.AddExtension("woff");
            Store.AddExtension("ttc");

            AssetPath = assetName;
            FaceIndex = faceIndex;
        }

        ~OutlineFont()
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

            // Avoid blocking the finalizer thread indefinitely if load never started/finished.
            if (!completionSource.Task.IsCompleted && completionSource.TrySetCanceled())
            {
                return;
            }

            if (!completionSource.Task.IsCompletedSuccessfully)
                return;

            lock (faceLock)
            {
                if (completionSource.Task.IsCompletedSuccessfully)
                {
                    harfBuzzFace?.Dispose();
                    harfBuzzFace = null;
                    harfBuzzBlob?.Dispose();
                    harfBuzzBlob = null;
                    doneFace(completionSource.Task.GetResultSafely());
                }
            }
        }

        private static unsafe void doneFace(nint handle)
        {
            if (handle == 0)
                return;

            lock (library_lock)
            {
                FT_Done_Face((FT_FaceRec_*)handle);
            }
        }

        /// <summary>
        /// Load the requested font.
        /// </summary>
        /// <exception cref="FileNotFoundException">The requested font does not exist.</exception>
        /// <exception cref="FreeTypeException">FreeType refused to open the font.</exception>
        public Task LoadAsync() => Task.Run(async () =>
        {
            // check if the requested font is loading or loaded
            if (completionSource.Task.IsCompleted || Volatile.Read(ref isDisposed) != 0 || !Monitor.TryEnter(faceLock))
            {
                await completionSource.Task.ConfigureAwait(false);
                return;
            }

            try
            {
                // check again to prevent race conditions
                if (!completionSource.Task.IsCompleted)
                {
                    if (Volatile.Read(ref isDisposed) != 0)
                    {
                        completionSource.TrySetCanceled();
                        return;
                    }

                    nint loaded = loadFont();

                    if (!completionSource.TrySetResult(loaded) && loaded != 0)
                    {
                        // Disposed/canceled while loading — free the face ourselves.
                        doneFace(loaded);
                    }
                }
            }
            catch (Exception ex)
            {
                // Never publish a null face pointer — Dispose would FT_Done_Face(null) and AV.
                completionSource.TrySetException(ex);

                // Observe the TCS task: callers await this Task.Run, not completionSource.Task.
                // Leaving the TCS faulted and unobserved triggers UnobservedTaskException.
                _ = completionSource.Task.Exception;

                throw;
            }
            finally
            {
                Monitor.Exit(faceLock);
            }
        });

        private unsafe nint loadFont()
        {
            Stream s = Store.GetStream(AssetPath) ?? throw new FileNotFoundException();
            var handle = GCHandle.Alloc(s);

            FT_StreamRec_* ftStream;
            FT_FaceRec_* native = null;

            // set up unmanaged object to allow use of stream from FreeType
            try
            {
                ftStream = (FT_StreamRec_*)NativeMemory.AllocZeroed((nuint)sizeof(FT_StreamRec_));
            }
            catch (Exception)
            {
                s.Dispose();
                handle.Free();
                throw;
            }

            ftStream->size = new CULong((nuint)s.Length);
            ftStream->descriptor.pointer = (void*)(nint)handle;
            ftStream->read = &streamReadCallback;
            ftStream->close = &streamCloseCallback;

            // open the font
            var openArgs = new FT_Open_Args_
            {
                flags = 0x2, // FT_OPEN_STREAM
                stream = ftStream,
                num_params = 0,
            };

            try
            {
                FT_Error error;

                lock (library_lock)
                {
                    // FreeType uses the high bits of face_index for named variable-font instances.
                    error = FT_Open_Face(library, &openArgs, new CLong(FaceIndex), &native);
                }

                if (error != 0) throw new FreeTypeException(error);

                // ReSharper disable CSharpWarnings::CS8603

                // apply fixed scale relative to em box, as a compromise between
                // CSS-compatible sizing and existing BMFont usage
                uint emResolution = getEmResolution();

                var faceFlags = (FT_FACE_FLAG)native->face_flags.Value;
                HasColourGlyphs = faceFlags.HasFlagFast(FT_FACE_FLAG_COLOR) || faceFlags.HasFlagFast(FT_FACE_FLAG_SVG);

                if (HasColourGlyphs && native->num_fixed_sizes > 0)
                {
                    UsesFixedBitmapStrikes = true;
                    selectedBitmapStrikeIndex = selectBestBitmapStrikeIndex(native, emResolution);
                    error = FT_Select_Size(native, selectedBitmapStrikeIndex);
                }
                else
                {
                    UsesFixedBitmapStrikes = false;
                    selectedBitmapStrikeIndex = -1;
                    error = FT_Set_Pixel_Sizes(native, 0, emResolution);
                    appliedEmPixelSize = emResolution;
                }

                if (error != 0) throw new FreeTypeException(error);

                cbdtPngReader = UsesFixedBitmapStrikes
                    ? tryCreateCbdtPngReader(native->available_sizes + selectedBitmapStrikeIndex)
                    : null;

                if (faceFlags.HasFlagFast(FT_FACE_FLAG_SVG))
                    ensurePlutoSvgHooksRegistered();

                if (((FT_FACE_FLAG)native->face_flags.Value).HasFlagFast(FT_FACE_FLAG_MULTIPLE_MASTERS))
                {
                    loadVariableFontData(native);
                }

                return (nint)native;
                // ReSharper restore CSharpWarnings::CS8603
            }
            catch (Exception)
            {
                // At this point FreeType owns all unmanaged resources allocated above, and
                // FT_Done_Face should release them all.
                if (native is not null)
                {
                    lock (library_lock)
                    {
                        FT_Done_Face(native);
                    }
                }

                throw;
            }
        }

        /// <summary>
        /// Stream read and seek callback used by FreeType.
        /// </summary>
        [UnmanagedCallersOnly]
        private static unsafe CULong streamReadCallback(FT_StreamRec_* ftStream, CULong offset, byte* buffer, CULong count)
        {
            try
            {
                var s = (Stream)((GCHandle)(nint)ftStream->descriptor.pointer).Target!;

                s.Seek((long)offset.Value, SeekOrigin.Begin);

                if (count.Value != 0)
                {
                    return new CULong((uint)s.Read(new Span<byte>(buffer, (int)count.Value)));
                }
                // Caller expects seek only operations return 0 on success.
                return new CULong(0);
            }
            catch (Exception)
            {
                // The caller excepts status to be reported in the return value
                // instead of as an exception. It expects non-zero to be returned
                // for failed seek-only operations, and zero for failed seek-and-
                // read operations.
                return new CULong(count.Value == 0 ? 1u : 0);
            }
        }

        /// <summary>
        /// Stream close callback used by FreeType.
        /// </summary>
        [UnmanagedCallersOnly]
        private static unsafe void streamCloseCallback(FT_StreamRec_* ftStream)
        {
            var handle = (GCHandle)(nint)ftStream->descriptor.pointer;

            var s = (Stream?)handle.Target;

            handle.Free();
            s?.Dispose();

            // FreeType allows a `FT_Stream *` to free itself here.
            NativeMemory.Free(ftStream);
        }

        private unsafe void loadVariableFontData(FT_FaceRec_* face)
        {
            FT_MM_Var_* amaster;
            FT_Error error = FT_Get_MM_Var(face, &amaster);

            if (error != 0) throw new FreeTypeException(error);

            Span<byte> tag = stackalloc byte[4];

            // enumerate variable axes
            for (uint i = 0; i < amaster->num_axis; ++i)
            {
                FT_Var_Axis_* axis = &amaster->axis[i];
                nuint t = axis->tag.Value;
                tag[0] = (byte)(t >> 24);
                tag[1] = (byte)(t >> 16);
                tag[2] = (byte)(t >> 8);
                tag[3] = (byte)t;
                string axisName = Encoding.ASCII.GetString(tag);
                axes.Add(axisName, i);
                axisDefaults[axisName] = axis->def;
            }

            // load SFNT names
            var nameRecords = new Dictionary<uint, string>();
            var nameEntry = new FT_SfntName_();
            uint nameCount = FT_Get_Sfnt_Name_Count(face);

            for (uint i = 0; i < nameCount; ++i)
            {
                error = FT_Get_Sfnt_Name(face, i, &nameEntry);

                if (error != 0) throw new FreeTypeException(error);

                string? name = decodeNameEntry(&nameEntry);

                if (name is not null)
                    nameRecords[nameEntry.name_id] = name;
            }

            string fontName = nameRecords.GetValueOrDefault(16u) ?? nameRecords[1];

            // get names for named styles
            for (uint i = 0; i < amaster->num_namedstyles; ++i)
            {
                FT_Var_Named_Style_* namedStyle = &amaster->namedstyle[i];

                if (namedStyle->psid != 0xffff)
                {
                    // try to get the instance's PostScript name first
                    namedInstances.Add(nameRecords[namedStyle->psid], i);
                }
                else
                {
                    // failing that, generate one according to
                    // <https://download.macromedia.com/pub/developer/opentype/tech-notes/5902.AdobePSNameGeneration.html>.
                    string s = alphanumerify(nameRecords[namedStyle->strid]);
                    namedInstances.Add($@"{alphanumerify(fontName)}-{s}", i);
                }
            }

            lock (library_lock)
            {
                FT_Done_MM_Var(library, amaster);
            }

            Logger.Log($"Variable axes in {AssetName}: {string.Join(", ", axes.Keys)}", level: LogLevel.Debug);
            Logger.Log($"Named instances in {AssetName}: {string.Join(", ", namedInstances.Keys)}", level: LogLevel.Debug);

            static string alphanumerify(string s)
            {
                var result = new StringBuilder();

                foreach (char c in s)
                {
                    if ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
                        result.Append(c);
                }

                return result.ToString();
            }
        }

        /// <summary>
        /// Decode a name entry string.
        /// </summary>
        /// <param name="nameEntry">The name entry to decode.</param>
        /// <returns>The name entry in UTF-16.</returns>
        /// <seealso href="https://learn.microsoft.com/en-us/typography/opentype/spec/name"/>
        private static unsafe string? decodeNameEntry(FT_SfntName_* nameEntry)
        {
            var span = new ReadOnlySpan<byte>(nameEntry->@string, (int)nameEntry->string_len);

            switch (nameEntry->platform_id)
            {
                case TT_PLATFORM_APPLE_UNICODE:
                    // > Strings for the Unicode platform must be encoded
                    // > in UTF-16BE.
                    return Encoding.BigEndianUnicode.GetString(span);

                case TT_PLATFORM_MICROSOFT:
                    // > If a font has records for encoding IDs 3, 4 or 5,
                    // > the corresponding string data should be encoded
                    // > using code pages 936, 950 and 949, respectively.
                    // > Otherwise, all string data for platform 3 must be
                    // > encoded in UTF-16BE.
                    //
                    // The special case where a `name` record with a special
                    // encoding ID (3, 4, 5) is encoded in UTF-16BE is not
                    // supported.
                    try
                    {
                        switch (nameEntry->encoding_id)
                        {
                            case 3: // GBK
                                return Encoding.GetEncoding(936).GetString(span);

                            case 4: // Big5
                                return Encoding.GetEncoding(950).GetString(span);

                            case 5: // Wansung
                                return Encoding.GetEncoding(949).GetString(span);

                            default:
                                return Encoding.BigEndianUnicode.GetString(span);
                        }
                    }
                    catch (ArgumentException)
                    {
                        return null;
                    }
                    catch (NotSupportedException)
                    {
                        return null;
                    }

                default:
                    // `name` records for Classic Mac OS and custom encodings
                    // are not supported.
                    return null;
            }
        }

        /// <summary>
        /// Decode a font variation.
        /// </summary>
        /// <param name="variation">The font variation specified by the user.</param>
        /// <returns>The decoded font variation that can be passed directly to FreeType.</returns>
        public RawFontVariation? DecodeFontVariation(FontVariation? variation)
        {
            uint rawNamedInstanceFromFaceIndex = ((uint)FaceIndex >> 16) & 0x7fff;

            if (variation is null)
            {
                if (rawNamedInstanceFromFaceIndex == 0)
                    return null;

                return new RawFontVariation
                {
                    NamedInstance = rawNamedInstanceFromFaceIndex,
                };
            }

            uint rawNamedInstance = rawNamedInstanceFromFaceIndex;
            CLong[] rawAxes = Array.Empty<CLong>();

            if (variation.Axes is not null)
            {
                rawAxes = new CLong[axes.Count];

                foreach (var (axis, index) in axes)
                    rawAxes[index] = axisDefaults[axis];

                foreach (var (axis, value) in variation.Axes)
                {
                    // Non-existent axes for this font should have no effect.
                    if (axes.TryGetValue(axis, out uint index))
                        rawAxes[index] = new CLong((nint)Math.Round(value * 65536));
                }
            }
            else if (variation.NamedInstance is not null)
            {
                // FreeType reserves instance 0 for the default instance; the actual
                // named instance passed into FreeType starts at 1.
                rawNamedInstance = namedInstances[variation.NamedInstance] + 1;
            }

            return new RawFontVariation
            {
                NamedInstance = rawNamedInstance,
                Axes = rawAxes,
            };
        }

        /// <summary>
        /// Get the glyph index of a character.
        /// </summary>
        /// <param name="c">A character.</param>
        /// <returns>
        /// <para>
        /// The character's glyph index, on success.
        /// </para>
        /// <para>
        /// If the font is not loaded, or if the does not contain a glyph for the
        /// character in question, returns 0.
        /// </para>
        /// </returns>
        public unsafe uint GetGlyphIndex(int c)
        {
            lock (faceLock)
            {
                if (Volatile.Read(ref isDisposed) != 0 || !completionSource.Task.IsCompletedSuccessfully)
                    return 0;

                FT_FaceRec_* currentFace = face;
                return currentFace == null ? 0 : FT_Get_Char_Index(currentFace, new CULong((uint)c));
            }
        }

        /// <summary>
        /// Get the glyph index of a character asynchronously.
        /// </summary>
        /// <param name="c">A character.</param>
        /// <returns>
        /// <para>
        /// The character's glyph index, on success.
        /// </para>
        /// <para>
        /// If the does not contain a glyph for the character in question, returns 0.
        /// </para>
        /// </returns>
        public async Task<uint> GetGlyphIndexAsync(int c)
        {
            nint native = await completionSource.Task.ConfigureAwait(false);

            unsafe
            {
                lock (faceLock)
                {
                    if (Volatile.Read(ref isDisposed) != 0 || native == 0)
                        return 0;

                    return FT_Get_Char_Index((FT_FaceRec_*)native, new CULong((nuint)c));
                }
            }
        }

        /// <summary>
        /// Whether the font has a glyph for the specified character.
        /// </summary>
        /// <param name="c">A character.</param>
        /// <returns>
        /// If the font has the specified character, returns true. Otherwise,
        /// returns false.
        /// </returns>
        public bool HasGlyph(int c) => GetGlyphIndex(c) != 0;

        internal unsafe Font CreateHarfBuzzFont(RawFontVariation? variation)
        {
            lock (faceLock)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref isDisposed) != 0 || !completionSource.Task.IsCompletedSuccessfully, this);

                ensureHarfBuzzFaceLoaded();

                var font = new Font(harfBuzzFace);
                font.SetFunctionsOpenType();

                FT_FaceRec_* currentFace = face;
                applyFaceRasterResolution(currentFace, 0);
                int xScale = currentFace->size->metrics.x_ppem * 64;
                int yScale = currentFace->size->metrics.y_ppem * 64;
                font.SetScale(xScale, yScale);

                if (variation != null)
                {
                    if (!variation.Axes.IsEmpty)
                    {
                        var values = new List<Variation>(axes.Count);

                        foreach (var (axisName, index) in axes)
                        {
                            var tag = new Tag(axisName[0], axisName[1], axisName[2], axisName[3]);
                            values.Add(new Variation
                            {
                                Tag = tag,
                                Value = (float)(variation.Axes.Span[(int)index].Value / 65536.0),
                            });
                        }

                        font.SetVariations(CollectionsMarshal.AsSpan(values));
                    }
                    else if (variation.NamedInstance > 0)
                    {
                        font.SetVariationNamedInstance(checked((int)variation.NamedInstance - 1));
                    }
                }

                return font;
            }
        }

        internal static IReadOnlyList<ShapedGlyphData> Shape(Font font, string text)
        {
            if (string.IsNullOrEmpty(text))
                return Array.Empty<ShapedGlyphData>();

            byte[] bidiLevelBuffer = ArrayPool<byte>.Shared.Rent(text.Length);

            try
            {
                Span<byte> bidiLevels = bidiLevelBuffer.AsSpan(0, text.Length);
                int paragraphLevel = UnicodeBidi.ResolveLevels(text.AsSpan(), UnicodeBidiDirection.Auto, bidiLevels);
                List<(int Start, int Length, Script Script, Direction Direction)> runs = createScriptRuns(text, bidiLevels);
                var result = new List<ShapedGlyphData>(text.Length);

                foreach (var run in runs)
                    result.AddRange(ShapeRun(font, text, run.Start, run.Length, run.Script, run.Direction, bidiLevels, paragraphLevel));

                return SortAndAssignClusterIds(result);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bidiLevelBuffer);
            }
        }

        internal static IReadOnlyList<ShapedGlyphData> ShapeRun(
            Font font,
            string text,
            int start,
            int length,
            Script script,
            Direction direction,
            ReadOnlySpan<byte> bidiLevels,
            int paragraphLevel)
        {
            using var buffer = new Buffer();
            buffer.ClusterLevel = ClusterLevel.MonotoneGraphemes;
            buffer.Script = script;
            buffer.Direction = direction;

            buffer.AddUtf16(text, start, length);
            buffer.GuessSegmentProperties();
            buffer.Script = script;
            buffer.Direction = direction;
            font.Shape(buffer);

            ReadOnlySpan<GlyphInfo> infos = buffer.GetGlyphInfoSpan();
            ReadOnlySpan<GlyphPosition> positions = buffer.GetGlyphPositionSpan();

            if (infos.Length != positions.Length)
                return Array.Empty<ShapedGlyphData>();

            var result = new List<ShapedGlyphData>(infos.Length);

            for (int i = 0; i < infos.Length; i++)
            {
                uint glyphCluster = infos[i].Cluster;
                GlyphPosition position = positions[i];
                float xAdvance = position.XAdvance / 64f;
                float xOffset = position.XOffset / 64f;

                int cluster = Math.Clamp(checked((int)glyphCluster), 0, text.Length - 1);

                result.Add(new ShapedGlyphData(
                    infos[i].Codepoint,
                    cluster,
                    0,
                    bidiLevels[cluster],
                    paragraphLevel,
                    i,
                    xAdvance,
                    position.YAdvance / 64f,
                    xOffset,
                    position.YOffset / 64f));
            }

            return result;
        }

        internal static IReadOnlyList<ShapedGlyphData> SortAndAssignClusterIds(List<ShapedGlyphData> glyphs)
        {
            glyphs.Sort(static (left, right) =>
            {
                int clusterComparison = left.Cluster.CompareTo(right.Cluster);
                return clusterComparison != 0 ? clusterComparison : left.Sequence.CompareTo(right.Sequence);
            });

            int clusterId = 0;
            int previousCluster = -1;

            for (int i = 0; i < glyphs.Count; i++)
            {
                ShapedGlyphData glyph = glyphs[i];

                if (glyph.Cluster != previousCluster)
                {
                    clusterId++;
                    previousCluster = glyph.Cluster;
                }

                glyphs[i] = glyph with { ClusterId = clusterId };
            }

            return glyphs;
        }

        private static List<(int Start, int Length, Script Script, Direction Direction)> createScriptRuns(string text, ReadOnlySpan<byte> bidiLevels)
        {
            var runs = new List<(int Start, int Length, Script Script, Direction Direction)>();

            foreach (UnicodeScriptRun scriptRun in Unicode.EnumerateScriptRuns(text.AsSpan()))
            {
                int scriptRunEnd = scriptRun.Index + scriptRun.Length;
                Script script = Script.Parse(UnicodeScripts.GetIso15924Code(scriptRun.Script));
                int runStart = scriptRun.Index;

                while (runStart < scriptRunEnd)
                {
                    byte level = bidiLevels[runStart];
                    Direction direction = (level & 1) == 0 ? Direction.LeftToRight : Direction.RightToLeft;
                    int runEnd = runStart + 1;

                    while (runEnd < scriptRunEnd && bidiLevels[runEnd] == level)
                        runEnd++;

                    runs.Add((runStart, runEnd - runStart, script, direction));
                    runStart = runEnd;
                }
            }

            return runs;
        }

        private void ensureHarfBuzzFaceLoaded()
        {
            if (harfBuzzFace != null)
                return;

            using Stream? stream = Store.GetStream(AssetPath);

            if (stream == null)
                throw new FileNotFoundException($"Unable to read font data for {AssetName}.");

            harfBuzzBlob = createHarfBuzzBlob(stream);

            try
            {
                var hbFace = new Face(harfBuzzBlob, (uint)FaceIndex & 0xffff);

                try
                {
                    hbFace.MakeImmutable();
                    harfBuzzFace = hbFace;
                }
                catch
                {
                    hbFace.Dispose();
                    throw;
                }
            }
            catch
            {
                harfBuzzBlob.Dispose();
                harfBuzzBlob = null;
                throw;
            }
        }

        private static unsafe Blob createHarfBuzzBlob(Stream stream)
        {
            using var fontDataStream = new MemoryStream();
            stream.CopyTo(fontDataStream);
            byte[] fontData = fontDataStream.ToArray();

            fixed (byte* fontDataPointer = fontData)
                return new Blob((IntPtr)fontDataPointer, fontData.Length, MemoryMode.Duplicate);
        }

        /// <summary>
        /// Set the parameters of the font.
        /// </summary>
        /// <param name="face">An unmanaged face object.</param>
        /// <param name="variation">
        /// The parameters of the font. If null, the default parameters will be
        /// used. This parameter must be null if the font is static.
        /// </param>
        /// <exception cref="FreeTypeException">
        /// The font parameters are invalid.
        /// </exception>
        /// <remarks>
        /// This method is not thread safe. The caller is responsible for locking
        /// <see cref="faceLock"/> before calling.
        /// </remarks>
        private static unsafe void setVariation(FT_FaceRec_* face, RawFontVariation? variation)
        {
            if (variation is null)
            {
                // This check is needed to support non-variable fonts.
                if (((FT_FACE_FLAG)face->face_flags.Value).HasFlagFast(FT_FACE_FLAG_MULTIPLE_MASTERS))
                {
                    uint defaultInstance;
                    var error = FT_Get_Default_Named_Instance(face, &defaultInstance);

                    if (error != 0) throw new FreeTypeException(error);

                    error = FT_Set_Named_Instance(face, defaultInstance);

                    if (error != 0) throw new FreeTypeException(error);
                }
            }
            else if (!variation.Axes.IsEmpty)
            {
                FT_Error error;

                fixed (CLong* p = variation.Axes.Span)
                {
                    error = FT_Set_Var_Design_Coordinates(face, (uint)variation.Axes.Length, p);
                }

                if (error != 0) throw new FreeTypeException(error);
            }
            else
            {
                var error = FT_Set_Named_Instance(face, variation.NamedInstance);

                if (error != 0) throw new FreeTypeException(error);
            }
        }

        /// <summary>
        /// Load metrics for a glyph.
        /// </summary>
        /// <param name="glyphIndex">The index of the glyph.</param>
        /// <param name="variation">
        /// The parameters of the font. If null, the default parameters will be
        /// used. This parameter must be null if the font is static.
        /// </param>
        /// <returns>
        /// A new <see cref="CharacterGlyph"/> containing the glyph metrics.
        /// </returns>
        /// <remarks>
        /// The Character property of returned <see cref="CharacterGlyph"/>
        /// is always U+FFFF, as the codepoint for the corresponding character
        /// is not available here. As such, callers with knowledge of the
        /// original code point should construct a new
        /// <see cref="CharacterGlyph"/> from the return value of this method,
        /// with the appropriate character, to get meaningful results from
        /// methods like <see cref="CharacterGlyph.GetKerning{T}(T)"/>.
        /// </remarks>
        public unsafe CharacterGlyph? GetMetrics(uint glyphIndex, RawFontVariation? variation)
        {
            nint horiBearingX;
            nint horiBearingY;
            nint horiAdvance;

            lock (faceLock)
            {
                if (Volatile.Read(ref isDisposed) != 0 || !completionSource.Task.IsCompletedSuccessfully)
                    return null;

                FT_FaceRec_* currentFace = face;
                if (currentFace == null)
                    return null;

                prepareFaceForGlyphAccess(currentFace, variation, 0);

                FT_Error error = UsesFixedBitmapStrikes
                    ? FT_Load_Glyph(currentFace, glyphIndex, combineLoadFlags(FT_LOAD_COLOR, FT_LOAD_BITMAP_METRICS_ONLY, FT_LOAD_NO_HINTING))
                    : loadGlyphForMetrics(currentFace, glyphIndex);

                if (error != 0)
                {
                    if (cbdtPngReader?.TryGetMetrics(glyphIndex, Baseline, out CharacterGlyph pngMetrics) == true)
                        return pngMetrics;

                    return null;
                }

                horiBearingX = currentFace->glyph->metrics.horiBearingX.Value;
                horiBearingY = currentFace->glyph->metrics.horiBearingY.Value;
                horiAdvance = currentFace->glyph->metrics.horiAdvance.Value;
            }

            // FreeType outputs metric data in 26.6 fixed point. Convert to floating point accordingly.
            float xOffset = horiBearingX / 64.0f;
            float yOffset = Baseline - (horiBearingY / 64.0f);
            float advance = horiAdvance / 64.0f;

            // The noncharacter indicates that the original character is not available.
            return new CharacterGlyph('\uffff', xOffset, yOffset, advance, Baseline, null);
        }

        /// <summary>
        /// Get the kerning between two glyphs.
        /// </summary>
        /// <param name="left">The glyph index of the left glyph.</param>
        /// <param name="right">The glyph index of the right glyph.</param>
        /// <param name="variation">
        /// The parameters of the font. If null, the default parameters will be
        /// used. This parameter must be null if the font is static.
        /// </param>
        /// <returns>The amount of kerning.</returns>
        public unsafe int GetKerning(uint left, uint right, RawFontVariation? variation)
        {
            FT_Vector_ kerning;
            FT_Error error;

            lock (faceLock)
            {
                if (Volatile.Read(ref isDisposed) != 0 || !completionSource.Task.IsCompletedSuccessfully)
                    return 0;

                FT_FaceRec_* currentFace = face;
                if (currentFace == null)
                    return 0;

                setVariation(currentFace, variation);
                applyFaceRasterResolution(currentFace, 0);
                error = FT_Get_Kerning(currentFace, left, right, FT_KERNING_DEFAULT, &kerning);
            }

            if (error != 0) return 0;

            return (int)kerning.x.Value / 64;
        }

        internal int GetKerningByCodepoint(int leftCodepoint, int rightCodepoint, RawFontVariation? variation)
            => getKerningByCodepoint(leftCodepoint, rightCodepoint, variation, useGlyphIndexCache: false);

        internal int GetKerningByCodepointWithGlyphIndexCache(int leftCodepoint, int rightCodepoint, RawFontVariation? variation)
            => getKerningByCodepoint(leftCodepoint, rightCodepoint, variation, useGlyphIndexCache: true);

        private unsafe int getKerningByCodepoint(int leftCodepoint, int rightCodepoint, RawFontVariation? variation, bool useGlyphIndexCache)
        {
            if (!completionSource.Task.IsCompletedSuccessfully)
                return 0;

            FT_Vector_ kerning;
            FT_Error error;

            lock (faceLock)
            {
                if (Volatile.Read(ref isDisposed) != 0)
                    return 0;

                FT_FaceRec_* currentFace = face;
                if (currentFace == null)
                    return 0;

                setVariation(currentFace, variation);
                applyFaceRasterResolution(currentFace, 0);
                uint left = useGlyphIndexCache ? getKerningGlyphIndex(currentFace, leftCodepoint) : FT_Get_Char_Index(currentFace, new CULong((uint)leftCodepoint));
                uint right = useGlyphIndexCache ? getKerningGlyphIndex(currentFace, rightCodepoint) : FT_Get_Char_Index(currentFace, new CULong((uint)rightCodepoint));
                error = FT_Get_Kerning(currentFace, left, right, FT_KERNING_DEFAULT, &kerning);
            }

            if (error != 0)
                return 0;

            return (int)kerning.x.Value / 64;
        }

        private unsafe uint getKerningGlyphIndex(FT_FaceRec_* face, int codepoint)
        {
            if (kerningGlyphIndices != null && kerningGlyphIndices.TryGetValue(codepoint, out uint cachedGlyphIndex))
                return cachedGlyphIndex;

            uint glyphIndex = FT_Get_Char_Index(face, new CULong((uint)codepoint));

            kerningGlyphIndices ??= new Dictionary<int, uint>();

            if (kerningGlyphIndices.Count < kerning_glyph_index_cache_limit)
                kerningGlyphIndices.TryAdd(codepoint, glyphIndex);

            return glyphIndex;
        }

        /// <summary>
        /// Rasterize a glyph.
        /// </summary>
        /// <param name="glyphIndex">The index of the glyph.</param>
        /// <param name="variation">
        /// The parameters of the font. If null, the default parameters will be
        /// used. This parameter must be null if the font is static.
        /// </param>
        /// <returns>The rasterized glyph suitable for rendering.</returns>
        /// <exception cref="FreeTypeException">Rasterization of the texture failed.</exception>
        public TextureUpload? RasterizeGlyph(uint glyphIndex, RawFontVariation? variation)
            => RasterizeGlyph(glyphIndex, variation, 0);

        internal TextureUpload? RasterizeGlyph(uint glyphIndex, RawFontVariation? variation, float rasterResolution)
        {
            if (Volatile.Read(ref isDisposed) != 0 || !completionSource.Task.IsCompletedSuccessfully)
                return null;

            return rasterizeGlyphInner(completionSource.Task.GetResultSafely(), glyphIndex, variation, rasterResolution);
        }

        /// <summary>
        /// Rasterize a character asynchronously.
        /// </summary>
        /// <param name="glyphIndex">The index of the glyph.</param>
        /// <param name="variation">
        /// The parameters of the font. If null, the default parameters will be
        /// used. This parameter must be null if the font is static.
        /// </param>
        /// <param name="cancellationToken">A cancellation token.</param>
        /// <returns>The rasterized glyph suitable for rendering.</returns>
        /// <exception cref="AggregateException">The font failed to load.</exception>
        /// <exception cref="FreeTypeException">Rasterization of the texture failed.</exception>
        public async Task<TextureUpload> RasterizeGlyphAsync(uint glyphIndex, RawFontVariation? variation, CancellationToken cancellationToken = default)
        {
            nint native = await completionSource.Task.ConfigureAwait(false);

            return await Task.Run(() => rasterizeGlyphInner(native, glyphIndex, variation), cancellationToken).ConfigureAwait(false) ?? null!;
        }

        internal unsafe GlyphCoverageUpload? RasterizeGlyphCoverage(uint glyphIndex, RawFontVariation? variation, bool useArrayPool = true)
            => RasterizeGlyphCoverage(glyphIndex, variation, 0, useArrayPool);

        internal unsafe GlyphCoverageUpload? RasterizeGlyphCoverage(uint glyphIndex, RawFontVariation? variation, float rasterResolution, bool useArrayPool = true)
        {
            if (Volatile.Read(ref isDisposed) != 0 || !completionSource.Task.IsCompletedSuccessfully)
                return null;

            lock (faceLock)
            {
                if (Volatile.Read(ref isDisposed) != 0)
                    return null;

                FT_FaceRec_* currentFace = face;
                if (currentFace == null)
                    return null;

                setVariation(currentFace, variation);
                applyFaceRasterResolution(currentFace, rasterResolution);
                FT_Error error = FT_Load_Glyph(currentFace, glyphIndex, combineLoadFlags(FT_LOAD_NO_BITMAP, FT_LOAD_NO_HINTING, FT_LOAD_RENDER));
                if (error != 0)
                    throw new FreeTypeException(error);

                var bitmap = &currentFace->glyph->bitmap;
                int width = bitmap->width != 0 ? (int)bitmap->width : 1;
                int height = bitmap->rows != 0 ? (int)bitmap->rows : 1;
                GlyphCoverageUpload coverage = useArrayPool
                    ? GlyphCoverageUpload.Rent(width, height)
                    : new GlyphCoverageUpload(width, height, new byte[checked(width * height)]);
                bool ownershipTransferred = false;

                try
                {
                    Span<byte> coverageData = coverage.GetWritableData();

                    if (bitmap->buffer == null || bitmap->width == 0 || bitmap->rows == 0)
                    {
                        coverageData.Clear();
                        ownershipTransferred = true;
                        return coverage;
                    }

                    if (bitmap->pixel_mode != (byte)FT_PIXEL_MODE_GRAY && bitmap->pixel_mode != (byte)FT_PIXEL_MODE_MONO)
                        return null;

                    int pitch = bitmap->pitch;
                    byte* baseBuffer = bitmap->buffer;

                    for (int y = 0; y < bitmap->rows; y++)
                    {
                        byte* rowPointer = pitch >= 0
                            ? baseBuffer + y * pitch
                            : baseBuffer + (bitmap->rows - 1 - y) * -pitch;
                        ReadOnlySpan<byte> sourceRow = new ReadOnlySpan<byte>(rowPointer, Math.Abs(pitch));
                        Span<byte> destinationRow = coverageData.Slice(y * width, width);

                        if (bitmap->pixel_mode == (byte)FT_PIXEL_MODE_GRAY)
                            sourceRow[..width].CopyTo(destinationRow);
                        else
                        {
                            for (int x = 0; x < width; x++)
                                destinationRow[x] = (sourceRow[x >> 3] & (0x80 >> (x & 7))) != 0 ? byte.MaxValue : (byte)0;
                        }
                    }

                    ownershipTransferred = true;
                    return coverage;
                }
                finally
                {
                    if (!ownershipTransferred)
                        coverage.Dispose();
                }
            }
        }

        private unsafe TextureUpload? rasterizeGlyphInner(nint intPtr, uint glyphIndex, RawFontVariation? variation, float rasterResolution = 0)
        {
            RgbaImage image;

            // rasterize
            lock (faceLock)
            {
                if (Volatile.Read(ref isDisposed) != 0 || intPtr == 0)
                    return null;

                var native = (FT_FaceRec_*)intPtr;
                prepareFaceForGlyphAccess(native, variation, rasterResolution);

                if (((FT_FACE_FLAG)native->face_flags.Value).HasFlagFast(FT_FACE_FLAG_SVG))
                    ensurePlutoSvgHooksRegistered();

                FT_Error error = UsesFixedBitmapStrikes
                    ? FT_Load_Glyph(native, glyphIndex, combineLoadFlags(FT_LOAD_COLOR, FT_LOAD_NO_HINTING, FT_LOAD_RENDER))
                    : loadGlyphForDraw(native, glyphIndex);

                if (error != 0)
                {
                    if (cbdtPngReader?.TryRasterize(glyphIndex) is TextureUpload fallbackUpload)
                        return fallbackUpload;

                    if (UsesFixedBitmapStrikes)
                        error = loadGlyphForDraw(native, glyphIndex);
                }

                if (error != 0)
                    throw new FreeTypeException(error);

                // copy to TextureUpload
                var ftBitmap = &native->glyph->bitmap;

                if (UsesFixedBitmapStrikes
                    && ftBitmap->pixel_mode != (byte)FT_PIXEL_MODE_BGRA
                    && cbdtPngReader?.TryRasterize(glyphIndex) is TextureUpload pngUpload)
                    return pngUpload;

                int width = ftBitmap->width != 0 ? (int)ftBitmap->width : 1;
                int height = ftBitmap->rows != 0 ? (int)ftBitmap->rows : 1;
                image = new RgbaImage(width, height);

                if (ftBitmap->buffer == null || ftBitmap->width == 0 || ftBitmap->rows == 0)
                    return new TextureUpload(image);

                int pitch = ftBitmap->pitch;
                byte* baseBuffer = ftBitmap->buffer;

                for (int y = 0; y < ftBitmap->rows; ++y)
                {
                    byte* rowPtr = pitch >= 0
                        ? baseBuffer + y * pitch
                        : baseBuffer + (ftBitmap->rows - 1 - y) * (-pitch);

                    int rowBytes = Math.Abs(pitch);
                    var srcRow = new ReadOnlySpan<byte>(rowPtr, rowBytes);
                    var dstRow = image.GetPixelRowSpan(y);

                    if (ftBitmap->pixel_mode == (byte)FT_PIXEL_MODE_BGRA)
                    {
                        for (int x = 0; x < ftBitmap->width; ++x)
                        {
                            int i = x * 4;
                            byte alpha = srcRow[i + 3];
                            dstRow[x] = new Rgba32(
                                unpremultiply(srcRow[i + 2], alpha),
                                unpremultiply(srcRow[i + 1], alpha),
                                unpremultiply(srcRow[i], alpha),
                                alpha);
                        }
                    }
                    else
                    {
                        for (int x = 0; x < ftBitmap->width; ++x)
                            dstRow[x] = new Rgba32(byte.MaxValue, byte.MaxValue, byte.MaxValue, srcRow[x]);
                    }
                }
            }

            return new TextureUpload(image);
        }

        private static byte unpremultiply(byte component, byte alpha)
            => alpha == 0 ? (byte)0 : (byte)Math.Min(byte.MaxValue, (component * byte.MaxValue + alpha / 2) / alpha);

        private unsafe FT_Error loadGlyphForMetrics(FT_FaceRec_* face, uint glyphIndex)
        {
            if (UsesFixedBitmapStrikes)
                return tryLoadGlyph(face, glyphIndex, forRender: false);

            FT_Error error = FT_Load_Glyph(face, glyphIndex, combineLoadFlags(FT_LOAD_COLOR, FT_LOAD_BITMAP_METRICS_ONLY, FT_LOAD_NO_HINTING));

            if (error != 0)
                error = FT_Load_Glyph(face, glyphIndex, combineLoadFlags(FT_LOAD_NO_BITMAP, FT_LOAD_NO_HINTING));

            return error;
        }

        private unsafe FT_Error loadGlyphForDraw(FT_FaceRec_* face, uint glyphIndex)
        {
            if (UsesFixedBitmapStrikes)
                return tryLoadGlyph(face, glyphIndex, forRender: true);

            FT_Error error = FT_Load_Glyph(face, glyphIndex, combineLoadFlags(FT_LOAD_COLOR, FT_LOAD_NO_HINTING, FT_LOAD_RENDER));

            if (error == FT_Err_Missing_SVG_Hooks && ensurePlutoSvgHooksRegistered())
                error = FT_Load_Glyph(face, glyphIndex, combineLoadFlags(FT_LOAD_COLOR, FT_LOAD_NO_HINTING, FT_LOAD_RENDER));

            if (error != 0)
                error = FT_Load_Glyph(face, glyphIndex, combineLoadFlags(FT_LOAD_NO_BITMAP, FT_LOAD_NO_HINTING, FT_LOAD_RENDER));

            return error;
        }

        private static unsafe FT_Error tryLoadGlyph(FT_FaceRec_* face, uint glyphIndex, bool forRender)
        {
            ReadOnlySpan<FT_LOAD> candidates = forRender
                ? stackalloc FT_LOAD[]
                {
                    combineLoadFlags(FT_LOAD_DEFAULT, FT_LOAD_RENDER),
                    combineLoadFlags(FT_LOAD_NO_HINTING, FT_LOAD_RENDER),
                    combineLoadFlags(FT_LOAD_COLOR, FT_LOAD_NO_HINTING, FT_LOAD_RENDER),
                }
                : stackalloc FT_LOAD[]
                {
                    combineLoadFlags(FT_LOAD_DEFAULT),
                    combineLoadFlags(FT_LOAD_NO_HINTING),
                    combineLoadFlags(FT_LOAD_BITMAP_METRICS_ONLY, FT_LOAD_NO_HINTING),
                    combineLoadFlags(FT_LOAD_COLOR, FT_LOAD_NO_HINTING),
                };

            FT_Error lastError = FT_Err_Unimplemented_Feature;

            foreach (FT_LOAD flags in candidates)
            {
                lastError = FT_Load_Glyph(face, glyphIndex, flags);

                if (lastError == 0)
                    return 0;
            }

            return lastError;
        }

        private unsafe void prepareFaceForGlyphAccess(FT_FaceRec_* face, RawFontVariation? variation, float rasterResolution = 0)
        {
            setVariation(face, variation);
            applyFaceRasterResolution(face, rasterResolution);
        }

        private unsafe void applyFaceRasterResolution(FT_FaceRec_* face, float rasterResolution)
        {
            if (UsesFixedBitmapStrikes)
            {
                ensureSelectedBitmapStrike(face);
                return;
            }

            uint em = GetEmPixelSize(rasterResolution);

            if (appliedEmPixelSize == em)
                return;

            FT_Error error = FT_Set_Pixel_Sizes(face, 0, em);

            if (error != 0)
                throw new FreeTypeException(error);

            appliedEmPixelSize = em;
        }

        private unsafe void ensureSelectedBitmapStrike(FT_FaceRec_* face)
        {
            if (!UsesFixedBitmapStrikes || selectedBitmapStrikeIndex < 0)
                return;

            FT_Error error = FT_Select_Size(face, selectedBitmapStrikeIndex);

            if (error != 0)
                throw new FreeTypeException(error);
        }

        private unsafe CbdtPngGlyphReader? tryCreateCbdtPngReader(FT_Bitmap_Size_* strike)
        {
            long xPpem26Dot6 = strike->x_ppem.Value;
            long yPpem26Dot6 = strike->y_ppem.Value;

            if (xPpem26Dot6 <= 0 || yPpem26Dot6 <= 0 || xPpem26Dot6 % 64 != 0 || yPpem26Dot6 % 64 != 0)
                return null;

            long xPpem = xPpem26Dot6 / 64;
            long yPpem = yPpem26Dot6 / 64;

            if (xPpem > byte.MaxValue || yPpem > byte.MaxValue)
                return null;

            using Stream? stream = Store.GetStream(AssetPath);

            if (stream == null)
                return null;

            using var blob = Blob.FromStream(stream);
            using var tableFace = new Face(blob, (uint)FaceIndex & 0xffff);
            using Blob cblc = tableFace.ReferenceTable(new Tag('C', 'B', 'L', 'C'));
            using Blob cbdt = tableFace.ReferenceTable(new Tag('C', 'B', 'D', 'T'));

            if (cblc.Length == 0 || cbdt.Length == 0)
                return null;

            return CbdtPngGlyphReader.TryCreate(cblc.AsSpan(), cbdt.AsSpan(), (byte)xPpem, (byte)yPpem);
        }

        private static unsafe int selectBestBitmapStrikeIndex(FT_FaceRec_* face, uint targetPixelHeight)
        {
            int strikeCount = face->num_fixed_sizes;

            if (strikeCount <= 0)
                throw new FreeTypeException(FT_Err_Invalid_Pixel_Size);

            int bestIndex = 0;
            double bestDistance = double.MaxValue;

            for (int i = 0; i < strikeCount; i++)
            {
                FT_Bitmap_Size_* strike = face->available_sizes + i;
                double strikeSize = strike->y_ppem.Value / 64.0;

                if (strikeSize <= 0)
                    strikeSize = strike->height;

                double distance = Math.Abs(strikeSize - targetPixelHeight);

                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestIndex = i;
                }
            }

            return bestIndex;
        }

        private static FT_LOAD combineLoadFlags(params FT_LOAD[] flags)
        {
            int combined = 0;

            foreach (var flag in flags)
                combined |= (int)flag;

            return (FT_LOAD)combined;
        }

        private unsafe (uint codePoint, uint glyphIndex) getFirstChar()
        {
            uint glyphIndex, codePoint;

            lock (faceLock)
            {
                if (Volatile.Read(ref isDisposed) != 0 || !completionSource.Task.IsCompletedSuccessfully)
                    return (0, 0);

                FT_FaceRec_* currentFace = face;
                if (currentFace == null)
                    return (0, 0);

                codePoint = (uint)FT_Get_First_Char(currentFace, &glyphIndex).Value;
            }

            return (codePoint, glyphIndex);
        }

        private unsafe (uint codePoint, uint glyphIndex) getNextChar(uint prevCodePoint)
        {
            uint glyphIndex, codePoint;

            lock (faceLock)
            {
                if (Volatile.Read(ref isDisposed) != 0 || !completionSource.Task.IsCompletedSuccessfully)
                    return (0, 0);

                FT_FaceRec_* currentFace = face;
                if (currentFace == null)
                    return (0, 0);

                codePoint = (uint)FT_Get_Next_Char(currentFace, new CULong(prevCodePoint), &glyphIndex).Value;
            }

            return (codePoint, glyphIndex);
        }

        /// <summary>
        /// Get the set of characters available in the font.
        /// </summary>
        public IEnumerable<char> GetAvailableChars()
        {
            if (!completionSource.Task.IsCompletedSuccessfully || Volatile.Read(ref isDisposed) != 0)
                yield break;

            (uint codePoint, uint glyphIndex) = getFirstChar();

            while (glyphIndex != 0)
            {
                // Ignore glyphs for characters outside BMP for sanity.
                if (codePoint <= char.MaxValue)
                    yield return (char)codePoint;

                (codePoint, glyphIndex) = getNextChar(codePoint);
            }
        }
    }
}
