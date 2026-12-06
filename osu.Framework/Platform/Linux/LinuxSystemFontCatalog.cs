// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using osu.Framework.Text;

namespace osu.Framework.Platform.Linux
{
    internal static partial class LinuxSystemFontCatalog
    {
        public static IReadOnlyList<string> GetFontFamilies() => getNames(null, "family");

        public static IReadOnlyList<string> GetFontStyles(string familyName) => getNames(familyName, "style");

        private static IReadOnlyList<string> getNames(string? familyName, string property)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            visitFonts(familyName, familyName == null ? ["family"] : ["family", "style"], CancellationToken.None, font =>
            {
                foreach (string name in getStrings(font, property))
                    names.Add(name);
            });

            return Array.AsReadOnly(names.Order(StringComparer.CurrentCultureIgnoreCase).ToArray());
        }

        public static (Stream Stream, int FaceIndex, FontVariation? Variation) OpenFont(string familyName, string? styleName, CancellationToken cancellationToken)
        {
            bool foundFamily = false;
            string? path = null;
            int faceIndex = 0;
            FontVariation? variation = null;
            (double Slant, double Width, double Weight) bestDistance = (double.MaxValue, double.MaxValue, double.MaxValue);

            visitFonts(familyName, ["family", "style", "file", "index", "slant", "width", "weight", "fontvariations"], cancellationToken, font =>
            {
                foundFamily = true;
                if (styleName != null && !getStrings(font, "style").Contains(styleName, StringComparer.OrdinalIgnoreCase))
                    return;

                // Fontconfig's normal coordinates are roman slant, normal width, and regular weight.
                var distance = (Math.Abs(getNumber(font, "slant", 0)), Math.Abs(getNumber(font, "width", 100) - 100), Math.Abs(getNumber(font, "weight", 80) - 80));
                if (distance.CompareTo(bestDistance) > 0)
                    return;

                string? candidate = getStrings(font, "file").FirstOrDefault();
                if (candidate == null || fcPatternGetInteger(font, "index", 0, out int index) != 0 || index < 0)
                    return;

                if (distance == bestDistance)
                {
                    int order = string.CompareOrdinal(candidate, path);
                    if (order > 0 || (order == 0 && index >= faceIndex))
                        return;
                }

                bestDistance = distance;
                path = candidate;
                faceIndex = index; // FC_INDEX includes the TTC face and the FreeType named instance.
                variation = getVariation(font);
            });

            if (!foundFamily)
                throw new ArgumentException($"No installed system font family named '{familyName}' was found.", nameof(familyName));

            if (path == null)
                throw new ArgumentException($"The font family '{familyName}' has no available face for style '{styleName}'.", nameof(styleName));

            cancellationToken.ThrowIfCancellationRequested();
            return (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete), faceIndex, variation);
        }

        private static FontVariation? getVariation(nint font)
        {
            var values = getStrings(font, "fontvariations").SelectMany(static settings => settings.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            Dictionary<string, double>? axes = null;

            foreach (string value in values)
            {
                int separator = value.IndexOf('=');
                if (separator != 4 || !double.TryParse(value.AsSpan(separator + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double coordinate) || !double.IsFinite(coordinate))
                    continue;

                (axes ??= new Dictionary<string, double>(StringComparer.Ordinal))[value[..separator]] = coordinate;
            }

            return axes == null ? null : new FontVariation { Axes = axes };
        }

        private static double getNumber(nint font, string property, double defaultValue)
        {
            if (fcPatternGetInteger(font, property, 0, out int integerValue) == 0)
                return integerValue;

            return fcPatternGetDouble(font, property, 0, out double doubleValue) == 0 ? doubleValue : defaultValue;
        }

        private static IEnumerable<string> getStrings(nint font, string property)
        {
            for (int index = 0; fcPatternGetString(font, property, index, out nint address) == 0; index++)
            {
                string? value = Marshal.PtrToStringUTF8(address);
                if (!string.IsNullOrWhiteSpace(value))
                    yield return value;
            }
        }

        private static unsafe void visitFonts(string? familyName, string[] properties, CancellationToken cancellationToken, Action<nint> visit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            nint pattern;

            try
            {
                pattern = FcPatternCreate();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                // Fontconfig is optional on minimal Linux installations. Packaged fonts still work.
                return;
            }

            if (pattern == 0)
                throw new InvalidOperationException("Fontconfig could not create a font query pattern.");

            nint objects = 0;
            FontSet* fonts = null;

            try
            {
                if (familyName != null && fcPatternAddString(pattern, "family", familyName) == 0)
                    throw new InvalidOperationException("Fontconfig could not add a family query.");

                objects = FcObjectSetCreate();
                if (objects == 0)
                    throw new InvalidOperationException("Fontconfig could not create a query object set.");

                foreach (string property in properties)
                {
                    if (fcObjectSetAdd(objects, property) == 0)
                        throw new InvalidOperationException("Fontconfig could not add a query object.");
                }

                fonts = FcFontList(0, pattern, objects);
                if (fonts == null)
                    return;

                for (int i = 0; i < fonts -> Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nint font = fonts -> Fonts[i];
                    if (familyName == null || getStrings(font, "family").Contains(familyName, StringComparer.OrdinalIgnoreCase))
                        visit(font);
                }
            }
            finally
            {
                if (fonts != null)
                    FcFontSetDestroy(fonts);
                if (objects != 0)
                    FcObjectSetDestroy(objects);
                FcPatternDestroy(pattern);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct FontSet
        {
            public int Count;
            public int Capacity;
            public nint* Fonts;
        }

        private const string library = "libfontconfig.so.1";

        [LibraryImport(library)]
        private static partial nint FcPatternCreate();

        [LibraryImport(library)]
        private static partial void FcPatternDestroy(nint pattern);

        [LibraryImport(library, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fcPatternAddString(nint pattern, string property, string value);

        [LibraryImport(library, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fcPatternGetString(nint pattern, string property, int index, out nint value);

        [LibraryImport(library, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fcPatternGetDouble(nint pattern, string property, int index, out double value);

        [LibraryImport(library, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fcPatternGetInteger(nint pattern, string property, int index, out int value);

        [LibraryImport(library)]
        private static partial nint FcObjectSetCreate();

        [LibraryImport(library)]
        private static partial void FcObjectSetDestroy(nint objects);

        [LibraryImport(library, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int fcObjectSetAdd(nint objects, string property);

        [LibraryImport(library)]
        private static unsafe partial FontSet* FcFontList(nint config, nint pattern, nint objects);

        [LibraryImport(library)]
        private static unsafe partial void FcFontSetDestroy(FontSet* fonts);
    }
}
