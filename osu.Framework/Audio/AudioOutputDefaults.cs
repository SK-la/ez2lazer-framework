// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Audio
{
    public static class AudioOutputDefaults
    {
        public const int DEFAULT_SAMPLE_RATE = 48000;
        public const int SECONDARY_SAMPLE_RATE = 44100;
        public const int DEFAULT_ASIO_BUFFER_SIZE = 128;

        /// <summary>
        /// Exclusive buffer is left to the device default period.
        /// </summary>
        public const int WASAPI_EXCLUSIVE_AUTO = 0;

        /// <summary>
        /// Single exclusive attempt used when the device period cannot be read, in milliseconds.
        /// </summary>
        public const int WASAPI_EXCLUSIVE_MIN_BUFFER_MS = 10;

        public const int WASAPI_EXCLUSIVE_STEP_BUFFER_MS = 20;
        public const int WASAPI_EXCLUSIVE_MAX_BUFFER_MS = 40;

        public static int WasapiExclusivePeriodMs(int bufferMs) => Math.Clamp(bufferMs / 4, 2, 10);

        /// <summary>
        /// Shared-mode latency used when the engine period cannot be read, in milliseconds.
        /// </summary>
        public const int DEFAULT_NAUDIO_LATENCY_MS = 10;

        /// <summary>
        /// Classic BASS device buffer on hosts that do not report a settable period, in milliseconds.
        /// </summary>
        public const int CLASSIC_DEVICE_BUFFER_MS = 10;

        /// <summary>
        /// MMCSS task name for the NAudio render thread. NAudio only registers the thread with MMCSS when a
        /// task name is supplied; without it the thread runs at Normal priority and can miss its 10 ms engine
        /// wake-up while a 2000 Hz update/draw thread competes for the CPU, which the player then repairs by
        /// reading two periods at once (a ~20 ms step in <c>BassMix.ChannelGetPosition</c>). See
        /// <c>docs/EZ-PERFORMANCE.md</c> §2.4.14.
        /// </summary>
        public const string DEFAULT_NAUDIO_MMCSS_TASK = "Pro Audio";
    }
}
