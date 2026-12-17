// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using osu.Framework.Audio.Asio;
using osu.Framework.Logging;

namespace osu.Framework.Audio.Host
{
    /// <summary>
    /// Read-only PulseAudio queries for sink-reported sample formats on Linux (PipeWire-compatible).
    /// </summary>
    internal static class LinuxHostAudioFormatQuery
    {
        private const int pa_sample_s16_le = 3;
        private const int pa_sample_s24_le = 9;
        private const int pa_sample_s24_32_le = 11;
        private const int pa_sample_s32_le = 7;
        private const int pa_sample_float32_le = 5;

        public static IReadOnlyList<EzAsioFormatOption> GetReportedPlaybackFormats(string? bassDeviceName)
        {
            if (RuntimeInfo.OS != RuntimeInfo.Platform.Linux)
                return Array.Empty<EzAsioFormatOption>();

            try
            {
                if (!tryQuerySinkFormat(bassDeviceName, out int rate, out int bits))
                    return Array.Empty<EzAsioFormatOption>();

                return new[] { new EzAsioFormatOption(rate, bits) };
            }
            catch (Exception ex)
            {
                Logger.Log($"Linux audio format lookup failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Debug);
                return Array.Empty<EzAsioFormatOption>();
            }
        }

        public static (int sampleRate, int bitDepth)? TryGetDefaultPlaybackFormat()
        {
            if (RuntimeInfo.OS != RuntimeInfo.Platform.Linux)
                return null;

            return tryQuerySinkFormat(null, out int rate, out int bits) ? (rate, bits) : null;
        }

        public static (int sampleRate, int channels)? TryGetMixFormat(string? bassDeviceName)
        {
            if (RuntimeInfo.OS != RuntimeInfo.Platform.Linux)
                return null;

            if (!tryQuerySinkFormat(bassDeviceName, out int rate, out _))
                return null;

            return (rate, 2);
        }

        private static bool tryQuerySinkFormat(string? bassDeviceName, out int sampleRate, out int bitDepth)
        {
            sampleRate = 0;
            bitDepth = 0;

            if (!PulseAudioNative.TryLoad())
                return false;

            var state = new PulseQueryState { TargetName = bassDeviceName };
            return PulseAudioNative.RunQuery(state, out sampleRate, out bitDepth);
        }

        private static int bitsFromPulseFormat(int format)
        {
            switch (format)
            {
                case pa_sample_s16_le:
                    return 16;

                case pa_sample_s24_le:
                case pa_sample_s24_32_le:
                case pa_sample_s32_le:
                case pa_sample_float32_le:
                    return 24;

                default:
                    return 0;
            }
        }

        internal static bool TryReadSampleSpec(IntPtr info, out int sampleRate, out int bitDepth)
        {
            sampleRate = 0;
            bitDepth = 0;

            if (info == IntPtr.Zero)
                return false;

            var sinkInfo = Marshal.PtrToStructure<PulseSinkInfo>(info);
            sampleRate = (int)sinkInfo.SampleSpec.Rate;
            bitDepth = bitsFromPulseFormat(sinkInfo.SampleSpec.Format);
            return sampleRate > 0 && bitDepth > 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PulseSinkInfo
        {
            public IntPtr Name;
            public uint Index;
            public IntPtr Description;
            public PulseSampleSpec SampleSpec;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PulseSampleSpec
        {
            public int Format;
            public uint Rate;
            public byte Channels;
        }

        private sealed class PulseQueryState
        {
            public string? TargetName { get; set; }
            public IntPtr Mainloop { get; set; }
            public int SampleRate { get; set; }
            public int BitDepth { get; set; }
            public bool Found { get; set; }
        }

        private static class PulseAudioNative
        {
            private const string library = "libpulse.so.0";
            private static readonly ContextStateCallback context_callback = context_state_callback;
            private static readonly SinkInfoCallback sink_callback = sink_info_callback;
            private static IntPtr libraryHandle;

            public static bool TryLoad() => libraryHandle != IntPtr.Zero || NativeLibrary.TryLoad(library, out libraryHandle);

            public static bool RunQuery(PulseQueryState state, out int sampleRate, out int bitDepth)
            {
                sampleRate = 0;
                bitDepth = 0;

                if (libraryHandle == IntPtr.Zero)
                    return false;

                IntPtr mainloop = pa_threaded_mainloop_new();

                if (mainloop == IntPtr.Zero)
                    return false;

                state.Mainloop = mainloop;
                var stateHandle = GCHandle.Alloc(state);
                IntPtr stateHandlePtr = GCHandle.ToIntPtr(stateHandle);
                bool started = false;

                try
                {
                    if (pa_threaded_mainloop_start(mainloop) < 0)
                        return false;

                    started = true;
                    pa_threaded_mainloop_lock(mainloop);
                    IntPtr context = IntPtr.Zero;

                    try
                    {
                        context = pa_context_new(pa_threaded_mainloop_get_api(mainloop), "osu-framework-format-query");

                        if (context == IntPtr.Zero)
                            return false;

                        pa_context_set_state_callback(context, context_callback, stateHandlePtr);

                        if (pa_context_connect(context, null, 0, IntPtr.Zero) < 0 || !waitUntilReady(mainloop, context))
                            return false;

                        querySink(context, state, stateHandlePtr);

                        if (!state.Found && !string.IsNullOrWhiteSpace(state.TargetName) && pa_context_get_state(context) == ContextState.Ready)
                        {
                            state.TargetName = null;
                            querySink(context, state, stateHandlePtr);
                        }

                        sampleRate = state.SampleRate;
                        bitDepth = state.BitDepth;
                        return state.Found && bitDepth > 0;
                    }
                    finally
                    {
                        if (context != IntPtr.Zero)
                        {
                            pa_context_set_state_callback(context, null, IntPtr.Zero);
                            pa_context_disconnect(context);
                            pa_context_unref(context);
                        }

                        pa_threaded_mainloop_unlock(mainloop);
                    }
                }
                finally
                {
                    if (started)
                        pa_threaded_mainloop_stop(mainloop);

                    pa_threaded_mainloop_free(mainloop);
                    stateHandle.Free();
                }
            }

            private static bool waitUntilReady(IntPtr mainloop, IntPtr context)
            {
                while (true)
                {
                    var ctxState = pa_context_get_state(context);

                    if (ctxState == ContextState.Ready)
                        return true;

                    if (ctxState == ContextState.Failed || ctxState == ContextState.Terminated)
                        return false;

                    pa_threaded_mainloop_wait(mainloop);
                }
            }

            private static void querySink(IntPtr context, PulseQueryState state, IntPtr userdata)
            {
                IntPtr operation = string.IsNullOrWhiteSpace(state.TargetName)
                    ? pa_context_get_sink_info_by_name(context, "@DEFAULT_SINK@", sink_callback, userdata)
                    : pa_context_get_sink_info_list(context, sink_callback, userdata);

                if (operation == IntPtr.Zero)
                    return;

                try
                {
                    while (pa_operation_get_state(operation) == OperationState.Running && pa_context_get_state(context) == ContextState.Ready)
                        pa_threaded_mainloop_wait(state.Mainloop);
                }
                finally
                {
                    pa_operation_unref(operation);
                }
            }

            private static void context_state_callback(IntPtr context, IntPtr userdata)
            {
                var state = (PulseQueryState)GCHandle.FromIntPtr(userdata).Target!;
                pa_threaded_mainloop_signal(state.Mainloop, 0);
            }

            private static void sink_info_callback(IntPtr context, IntPtr info, int eol, IntPtr userdata)
            {
                var state = (PulseQueryState)GCHandle.FromIntPtr(userdata).Target!;

                if (eol != 0)
                {
                    pa_threaded_mainloop_signal(state.Mainloop, 0);
                    return;
                }

                if (!state.Found)
                {
                    string? sinkName = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(info));

                    bool matches = string.IsNullOrWhiteSpace(state.TargetName)
                                   || (sinkName != null && state.TargetName != null
                                                        && (sinkName.Contains(state.TargetName, StringComparison.OrdinalIgnoreCase)
                                                            || state.TargetName.Contains(sinkName, StringComparison.OrdinalIgnoreCase)));

                    if (matches && TryReadSampleSpec(info, out int rate, out int bits))
                    {
                        state.SampleRate = rate;
                        state.BitDepth = bits;
                        state.Found = bits > 0;
                    }
                }

                pa_threaded_mainloop_signal(state.Mainloop, 0);
            }

            private enum ContextState
            {
                Unconnected = 0,
                Connecting = 1,
                Authorizing = 2,
                SettingName = 3,
                Ready = 4,
                Failed = 5,
                Terminated = 6,
            }

            private enum OperationState
            {
                Running = 0,
                Done = 1,
                Cancelled = 2,
            }

            private delegate void SinkInfoCallback(IntPtr context, IntPtr info, int eol, IntPtr userdata);

            [DllImport(library)]
            private static extern IntPtr pa_threaded_mainloop_new();

            [DllImport(library)]
            private static extern void pa_threaded_mainloop_free(IntPtr m);

            [DllImport(library)]
            private static extern int pa_threaded_mainloop_start(IntPtr m);

            [DllImport(library)]
            private static extern void pa_threaded_mainloop_stop(IntPtr m);

            [DllImport(library)]
            private static extern void pa_threaded_mainloop_lock(IntPtr m);

            [DllImport(library)]
            private static extern void pa_threaded_mainloop_unlock(IntPtr m);

            [DllImport(library)]
            private static extern void pa_threaded_mainloop_wait(IntPtr m);

            [DllImport(library)]
            private static extern void pa_threaded_mainloop_signal(IntPtr m, int waitForAccept);

            [DllImport(library)]
            private static extern IntPtr pa_threaded_mainloop_get_api(IntPtr m);

            [DllImport(library)]
            private static extern IntPtr pa_context_new(IntPtr mainloopAPI, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

            [DllImport(library)]
            private static extern void pa_context_unref(IntPtr context);

            [DllImport(library)]
            private static extern int pa_context_connect(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string? server, uint flags, IntPtr api);

            [DllImport(library)]
            private static extern void pa_context_disconnect(IntPtr context);

            [DllImport(library)]
            private static extern ContextState pa_context_get_state(IntPtr context);

            [DllImport(library)]
            private static extern void pa_context_set_state_callback(IntPtr context, ContextStateCallback? cb, IntPtr userdata);

            [DllImport(library)]
            private static extern IntPtr pa_context_get_sink_info_list(IntPtr context, SinkInfoCallback cb, IntPtr userdata);

            [DllImport(library)]
            private static extern IntPtr pa_context_get_sink_info_by_name(IntPtr context, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, SinkInfoCallback cb, IntPtr userdata);

            [DllImport(library)]
            private static extern OperationState pa_operation_get_state(IntPtr operation);

            [DllImport(library)]
            private static extern void pa_operation_unref(IntPtr operation);

            private delegate void ContextStateCallback(IntPtr context, IntPtr userdata);
        }
    }
}
