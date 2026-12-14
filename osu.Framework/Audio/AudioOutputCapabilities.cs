// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;

namespace osu.Framework.Audio
{
    /// <summary>
    /// Buffers and sample rates a playback endpoint can be set to.
    /// Low latency off uses <see cref="DefaultBuffer"/> only. Low latency on uses <see cref="LowLatencyBuffers"/>.
    /// </summary>
    public sealed class AudioOutputCapabilities
    {
        public static AudioOutputCapabilities None { get; } = new AudioOutputCapabilities(
            false,
            false,
            false,
            default,
            Array.Empty<AudioBufferOption>(),
            Array.Empty<int>(),
            0);

        /// <summary>
        /// The listed buffer can be applied and will be opened at that size.
        /// </summary>
        public bool CanSetBuffer { get; }

        /// <summary>
        /// A listed sample rate can be applied. Shared mode follows the mix format and reports false.
        /// </summary>
        public bool CanSetSampleRate { get; }

        /// <summary>
        /// <see cref="LowLatencyBuffers"/> contains at least one period shorter than <see cref="DefaultBuffer"/>.
        /// </summary>
        public bool LowLatencyAvailable { get; }

        /// <summary>
        /// System default period. Zero frames when the endpoint could not be read.
        /// </summary>
        public AudioBufferOption DefaultBuffer { get; }

        /// <summary>
        /// Periods strictly shorter than <see cref="DefaultBuffer"/>, shortest first.
        /// </summary>
        public IReadOnlyList<AudioBufferOption> LowLatencyBuffers { get; }

        /// <summary>
        /// Sample rates that can be shown. A single entry when the rate follows the device and cannot be changed.
        /// </summary>
        public IReadOnlyList<int> SampleRates { get; }

        /// <summary>
        /// Sample rate the buffer frame counts were measured at.
        /// </summary>
        public int ActiveSampleRate { get; }

        internal AudioOutputCapabilities(
            bool canSetBuffer,
            bool canSetSampleRate,
            bool lowLatencyAvailable,
            AudioBufferOption defaultBuffer,
            IReadOnlyList<AudioBufferOption> lowLatencyBuffers,
            IReadOnlyList<int> sampleRates,
            int activeSampleRate)
        {
            CanSetBuffer = canSetBuffer;
            CanSetSampleRate = canSetSampleRate;
            LowLatencyAvailable = lowLatencyAvailable;
            DefaultBuffer = defaultBuffer;
            LowLatencyBuffers = lowLatencyBuffers;
            SampleRates = sampleRates;
            ActiveSampleRate = activeSampleRate;
        }

        internal AudioOutputCapabilities WithoutSettableChoices()
            => new AudioOutputCapabilities(false, false, false, DefaultBuffer, Array.Empty<AudioBufferOption>(), SampleRates, ActiveSampleRate);

        /// <summary>
        /// Resolves a dropdown selection. Frame count 0 with low latency off means the setting is untouched.
        /// Frame count 0 with low latency on selects the shortest listed period.
        /// </summary>
        public bool TrySelectBuffer(bool lowLatency, int frames, out AudioBufferOption selected)
        {
            selected = default;

            if (lowLatency)
            {
                if (!LowLatencyAvailable || LowLatencyBuffers.Count == 0)
                    return false;

                if (frames <= 0)
                {
                    selected = LowLatencyBuffers[0];
                    return selected.Frames > 0;
                }

                for (int i = 0; i < LowLatencyBuffers.Count; i++)
                {
                    if (LowLatencyBuffers[i].Frames != frames)
                        continue;

                    selected = LowLatencyBuffers[i];
                    return true;
                }

                return false;
            }

            if (frames <= 0)
                return true;

            if (DefaultBuffer.Frames > 0 && frames == DefaultBuffer.Frames)
            {
                selected = DefaultBuffer;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Sample rate 0 leaves the current rate unchanged.
        /// </summary>
        public bool TrySelectSampleRate(int sampleRate)
        {
            if (sampleRate <= 0)
                return true;

            if (!ContainsSampleRate(sampleRate))
                return false;

            return CanSetSampleRate || sampleRate == ActiveSampleRate;
        }

        public bool ContainsSampleRate(int sampleRate)
        {
            for (int i = 0; i < SampleRates.Count; i++)
            {
                if (SampleRates[i] == sampleRate)
                    return true;
            }

            return false;
        }
    }
}
