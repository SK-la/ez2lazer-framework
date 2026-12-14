// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace osu.Framework.Audio.Host
{
    internal static partial class MacOSHostAudioFormatQuery
    {
        private const uint k_audio_device_property_buffer_frame_size = 0x6673697A; // 'fsiz'
        private const uint k_audio_device_property_buffer_frame_size_range = 0x66737A23; // 'fsz#'
        private const uint k_audio_device_property_nominal_sample_rate = 0x6E737274; // 'nsrt'
        private const uint k_audio_device_property_available_nominal_sample_rates = 0x6E737223; // 'nsr#'

        private static readonly int[] common_sample_rates = { 44100, 48000, 88200, 96000, 176400, 192000 };

        public static AudioOutputCapabilities GetOutputCapabilities(string? bassDeviceName)
        {
            if (RuntimeInfo.OS != RuntimeInfo.Platform.macOS)
                return AudioOutputCapabilities.None;

            uint deviceId = findOutputDeviceId(bassDeviceName) ?? getDefaultOutputDeviceId();

            if (deviceId == 0)
                return AudioOutputCapabilities.None;

            int sampleRate = 0;

            if (tryGetStreamFormat(deviceId, out AudioStreamBasicDescription asbd))
                sampleRate = (int)Math.Round(asbd.mSampleRate);

            var rates = getAvailableSampleRates(deviceId);

            if (sampleRate > 0 && !rates.Contains(sampleRate))
                rates.Add(sampleRate);

            rates.Sort();

            if (!tryGetBufferRange(deviceId, out int minFrames, out int maxFrames) || !tryGetUIntProperty(deviceId, k_audio_device_property_buffer_frame_size, out int currentFrames))
                return AudioOutputCapabilityBuilder.Fixed(sampleRate, AudioOutputDefaults.CLASSIC_DEVICE_BUFFER_MS);

            return AudioOutputCapabilityBuilder.FromBufferFrameRange(minFrames, maxFrames, currentFrames, sampleRate, rates, rates.Count > 1);
        }

        public static bool TryApplyOutput(string? bassDeviceName, int sampleRate, int bufferFrames)
        {
            if (RuntimeInfo.OS != RuntimeInfo.Platform.macOS)
                return false;

            uint deviceId = findOutputDeviceId(bassDeviceName) ?? getDefaultOutputDeviceId();

            if (deviceId == 0)
                return false;

            if (sampleRate > 0 && !getAvailableSampleRates(deviceId).Contains(sampleRate))
                return false;

            if (bufferFrames > 0 && !bufferFramesAllowed(deviceId, bufferFrames))
                return false;

            if (sampleRate > 0 && !trySetDoubleProperty(deviceId, k_audio_device_property_nominal_sample_rate, sampleRate))
                return false;

            if (bufferFrames > 0 && !trySetUIntProperty(deviceId, k_audio_device_property_buffer_frame_size, (uint)bufferFrames))
                return false;

            return true;
        }

        private static bool bufferFramesAllowed(uint deviceId, int bufferFrames)
        {
            if (!tryGetBufferRange(deviceId, out int minFrames, out int maxFrames))
                return false;

            if (bufferFrames < minFrames || bufferFrames > maxFrames)
                return false;

            if (tryGetUIntProperty(deviceId, k_audio_device_property_buffer_frame_size, out int current) && current == bufferFrames)
                return true;

            if (bufferFrames <= 0 || (bufferFrames & (bufferFrames - 1)) != 0)
                return false;

            return true;
        }

        private static List<int> getAvailableSampleRates(uint deviceId)
        {
            var rates = new List<int>();
            var address = globalAddress(k_audio_device_property_available_nominal_sample_rates);
            uint size = 0;

            if (AudioObjectGetPropertyDataSize(deviceId, ref address, 0, IntPtr.Zero, ref size) != 0 || size < 16)
                return rates;

            int count = (int)(size / 16);
            IntPtr buffer = Marshal.AllocHGlobal((int)size);

            try
            {
                if (AudioObjectGetPropertyData(deviceId, ref address, 0, IntPtr.Zero, ref size, buffer) != 0)
                    return rates;

                for (int i = 0; i < count; i++)
                {
                    double minimum = Marshal.PtrToStructure<AudioValueRange>(buffer + i * 16).mMinimum;
                    double maximum = Marshal.PtrToStructure<AudioValueRange>(buffer + i * 16).mMaximum;

                    if (maximum - minimum < 1.5)
                    {
                        addRate(rates, (int)Math.Round(minimum));
                        continue;
                    }

                    for (int r = 0; r < common_sample_rates.Length; r++)
                    {
                        int rate = common_sample_rates[r];

                        if (rate >= minimum && rate <= maximum)
                            addRate(rates, rate);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            rates.Sort();
            return rates;
        }

        private static void addRate(List<int> rates, int rate)
        {
            if (rate > 0 && !rates.Contains(rate))
                rates.Add(rate);
        }

        private static bool tryGetBufferRange(uint deviceId, out int minFrames, out int maxFrames)
        {
            minFrames = 0;
            maxFrames = 0;
            var address = globalAddress(k_audio_device_property_buffer_frame_size_range);
            uint size = 16;
            var range = new AudioValueRange();
            IntPtr buffer = Marshal.AllocHGlobal(16);

            try
            {
                if (AudioObjectGetPropertyData(deviceId, ref address, 0, IntPtr.Zero, ref size, buffer) != 0)
                    return false;

                range = Marshal.PtrToStructure<AudioValueRange>(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            minFrames = (int)Math.Round(range.mMinimum);
            maxFrames = (int)Math.Round(range.mMaximum);
            return minFrames > 0 && maxFrames >= minFrames;
        }

        private static bool tryGetUIntProperty(uint deviceId, uint selector, out int value)
        {
            value = 0;
            var address = globalAddress(selector);
            uint size = sizeof(uint);
            uint data = 0;

            if (AudioObjectGetPropertyData(deviceId, ref address, 0, IntPtr.Zero, ref size, ref data) != 0 || data == 0)
                return false;

            value = (int)data;
            return true;
        }

        private static bool trySetUIntProperty(uint deviceId, uint selector, uint value)
        {
            var address = globalAddress(selector);
            IntPtr data = Marshal.AllocHGlobal(sizeof(uint));

            try
            {
                Marshal.WriteInt32(data, (int)value);
                return AudioObjectSetPropertyData(deviceId, ref address, 0, IntPtr.Zero, sizeof(uint), data) == 0;
            }
            finally
            {
                Marshal.FreeHGlobal(data);
            }
        }

        private static bool trySetDoubleProperty(uint deviceId, uint selector, double value)
        {
            var address = globalAddress(selector);
            IntPtr data = Marshal.AllocHGlobal(sizeof(double));

            try
            {
                Marshal.StructureToPtr(value, data, false);
                return AudioObjectSetPropertyData(deviceId, ref address, 0, IntPtr.Zero, sizeof(double), data) == 0;
            }
            finally
            {
                Marshal.FreeHGlobal(data);
            }
        }

        private static AudioObjectPropertyAddress globalAddress(uint selector) => new AudioObjectPropertyAddress
        {
            mSelector = selector,
            mScope = k_audio_object_property_scope_global,
            mElement = k_audio_object_property_element_main,
        };

#pragma warning disable IDE1006 // CoreAudio interop uses Apple's field naming.
        [StructLayout(LayoutKind.Sequential)]
        private struct AudioValueRange
        {
            public double mMinimum;
            public double mMaximum;
        }
#pragma warning restore IDE1006

        [DllImport("/System/Library/Frameworks/CoreAudio.framework/CoreAudio")]
        private static extern int AudioObjectSetPropertyData(uint inObjectID, ref AudioObjectPropertyAddress inAddress, uint inQualifierDataSize, IntPtr inQualifierData, uint inDataSize, IntPtr inData);
    }
}
