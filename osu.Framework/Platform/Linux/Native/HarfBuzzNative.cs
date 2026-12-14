// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace osu.Framework.Platform.Linux.Native
{
    /// <summary>
    /// Keeps libHarfBuzzSharp bound to its own symbols.
    /// </summary>
    /// <remarks>
    /// Bundled FreeType dlopens system libharfbuzz into the process-global namespace.
    /// <c>RTLD_DEEPBIND</c> keeps libHarfBuzzSharp <c>hb_*</c> calls on the copy that allocated the memory.
    /// </remarks>
    internal static class HarfBuzzNative
    {
        private const string library_file_name = "libHarfBuzzSharp.so";

        private static IntPtr handle;

#pragma warning disable CA2255 // Must run before FreeType dlopens system libharfbuzz.
        [ModuleInitializer]
        internal static void Initialize()
        {
            if (!OperatingSystem.IsLinux())
                return;

            handle = Library.TryLoad(library_file_name, Library.LoadFlags.RTLD_NOW | Library.LoadFlags.RTLD_DEEPBIND);

            if (handle == IntPtr.Zero)
                return;

            NativeLibrary.SetDllImportResolver(typeof(HarfBuzzSharp.Blob).Assembly, static (libraryName, _, _) =>
                libraryName is "libHarfBuzzSharp" or library_file_name ? handle : IntPtr.Zero);
        }
#pragma warning restore CA2255
    }
}
