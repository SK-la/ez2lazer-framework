// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;

namespace osu.Framework.Audio
{
    /// <summary>
    /// Builds dropdown entries from periods the host API documents as settable.
    /// </summary>
    internal static class AudioOutputCapabilityBuilder
    {
        public const int MAX_LISTED_PERIODS = 12;

        public const double GRANTED_DURATION_TOLERANCE_SECONDS = 0.0005;

        public static int FramesFromHns(long periodHns, int sampleRate)
        {
            if (periodHns <= 0 || sampleRate <= 0)
                return 0;

            return (int)Math.Round(periodHns * (double)sampleRate / 10_000_000.0);
        }

        public static bool GrantedDurationMatches(double requestedSeconds, double grantedSeconds)
            => Math.Abs(requestedSeconds - grantedSeconds) <= GRANTED_DURATION_TOLERANCE_SECONDS;

        /// <summary>
        /// Shared-engine periods. Every kept frame count is an integral multiple of <paramref name="fundamentalFrames"/>
        /// inside the min/max range. Periods at or above the default are not listed as low-latency choices.
        /// </summary>
        public static AudioOutputCapabilities FromSharedEnginePeriods(
            int sampleRate,
            long defaultFrames,
            long fundamentalFrames,
            long minFrames,
            long maxFrames,
            bool exactPeriodSupported,
            IReadOnlyList<int>? supportedSampleRates = null)
        {
            if (minFrames > maxFrames)
                (minFrames, maxFrames) = (maxFrames, minFrames);

            var legal = enumerateSharedPeriods(defaultFrames, fundamentalFrames, minFrames, maxFrames);
            int defaultFrame = pickDefault(legal, (int)defaultFrames);

            var low = new List<AudioBufferOption>();

            if (exactPeriodSupported && defaultFrame > 0)
            {
                for (int i = 0; i < legal.Count; i++)
                {
                    if (legal[i] < defaultFrame)
                        low.Add(new AudioBufferOption(legal[i], sampleRate, false));
                }

                low = thin(low);
            }

            IReadOnlyList<int> rates = supportedSampleRates is { Count: > 0 }
                ? supportedSampleRates
                : sampleRate > 0 ? new[] { sampleRate } : Array.Empty<int>();
            var buffers = new List<AudioBufferOption>();

            for (int i = 0; i < legal.Count; i++)
            {
                int frames = legal[i];
                buffers.Add(new AudioBufferOption(frames, sampleRate, frames == defaultFrame));
            }

            return create(
                exactPeriodSupported && defaultFrame > 0,
                rates.Count > 1,
                low.Count > 0,
                defaultFrame > 0 ? new AudioBufferOption(defaultFrame, sampleRate, true) : default,
                low,
                buffers,
                rates,
                sampleRate);
        }

        /// <summary>
        /// Exclusive buffers are multiples of the device minimum period, from that minimum through the engine maximum.
        /// The default period is included even when it does not sit on that step.
        /// </summary>
        public static AudioOutputCapabilities FromExclusivePeriods(int sampleRate, long defaultPeriodHns, long minimumPeriodHns, IReadOnlyList<int> sampleRates, long fundamentalFrames = 0, long maxFrames = 0)
        {
            int defaultFrames = FramesFromHns(defaultPeriodHns, sampleRate);
            int minimumFrames = FramesFromHns(minimumPeriodHns, sampleRate);
            long step = fundamentalFrames > 0 && minimumFrames > 0 && fundamentalFrames % minimumFrames == 0
                ? fundamentalFrames
                : Math.Max(1, minimumFrames);
            long rangeMin = minimumFrames > 0 ? minimumFrames : defaultFrames;
            long rangeMax = Math.Max(defaultFrames, maxFrames);
            var frameCounts = enumerateSharedPeriods(defaultFrames, step, rangeMin, rangeMax);

            if (minimumFrames > 0 && !frameCounts.Contains(minimumFrames))
                frameCounts.Insert(0, minimumFrames);
            var buffers = new List<AudioBufferOption>();

            for (int i = 0; i < frameCounts.Count; i++)
            {
                int frames = frameCounts[i];
                long periodHns = frames == defaultFrames && defaultPeriodHns > 0
                    ? defaultPeriodHns
                    : frames == minimumFrames && minimumPeriodHns > 0
                        ? minimumPeriodHns
                        : sampleRate > 0 ? frames * 10_000_000L / sampleRate : 0;

                buffers.Add(new AudioBufferOption(frames, sampleRate, frames == defaultFrames, periodHns));
            }

            var low = new List<AudioBufferOption>();

            for (int i = 0; i < buffers.Count; i++)
            {
                if (defaultFrames > 0 && buffers[i].Frames < defaultFrames)
                    low.Add(buffers[i]);
            }

            AudioBufferOption defaultBuffer = default;

            for (int i = 0; i < buffers.Count; i++)
            {
                if (buffers[i].IsDefault)
                {
                    defaultBuffer = buffers[i];
                    break;
                }
            }

            return create(
                buffers.Count > 0,
                sampleRates.Count > 1,
                low.Count > 0,
                defaultBuffer,
                low,
                buffers,
                sampleRates,
                sampleRate);
        }

        /// <summary>
        /// ASIO sizes come from the driver. The preferred size is the default. Smaller sizes are the low-latency list.
        /// </summary>
        public static AudioOutputCapabilities FromAsioBufferSizes(IReadOnlyList<int> bufferSizes, int preferred, int sampleRate, IReadOnlyList<int> sampleRates, bool canSet)
        {
            int defaultFrames = 0;

            if (preferred > 0 && contains(bufferSizes, preferred))
                defaultFrames = preferred;
            else if (bufferSizes.Count > 0)
                defaultFrames = bufferSizes[0];

            var low = new List<AudioBufferOption>();

            if (canSet && defaultFrames > 0)
            {
                for (int i = 0; i < bufferSizes.Count; i++)
                {
                    int size = bufferSizes[i];

                    if (size > 0 && size < defaultFrames)
                        low.Add(new AudioBufferOption(size, sampleRate, false));
                }

                low.Sort((a, b) => a.Frames.CompareTo(b.Frames));
                low = thin(low);
            }

            int activeRate = sampleRate > 0 ? sampleRate : sampleRates.Count > 0 ? sampleRates[0] : 0;
            var buffers = new List<AudioBufferOption>();

            for (int i = 0; i < bufferSizes.Count; i++)
            {
                int size = bufferSizes[i];

                if (size > 0)
                    buffers.Add(new AudioBufferOption(size, activeRate, size == defaultFrames));
            }

            buffers.Sort((a, b) => a.Frames.CompareTo(b.Frames));

            return create(
                canSet && defaultFrames > 0,
                canSet && sampleRates.Count > 1,
                low.Count > 0,
                defaultFrames > 0 ? new AudioBufferOption(defaultFrames, activeRate, true) : default,
                low,
                buffers,
                sampleRates,
                activeRate);
        }

        /// <summary>
        /// Powers of two inside the host range, plus the current size as the default even when it is not a power of two.
        /// </summary>
        public static AudioOutputCapabilities FromBufferFrameRange(int minFrames, int maxFrames, int currentFrames, int sampleRate, IReadOnlyList<int> sampleRates, bool canSetSampleRate)
        {
            if (minFrames > maxFrames)
                (minFrames, maxFrames) = (maxFrames, minFrames);

            bool currentInRange = currentFrames >= minFrames && currentFrames <= maxFrames && currentFrames > 0;
            var low = new List<AudioBufferOption>();

            if (currentInRange)
            {
                for (int frames = 1; frames <= maxFrames; frames <<= 1)
                {
                    if (frames >= minFrames && frames < currentFrames)
                        low.Add(new AudioBufferOption(frames, sampleRate, false));

                    if (frames > int.MaxValue / 2)
                        break;
                }
            }

            var buffers = new List<AudioBufferOption>();

            if (minFrames > 0 && maxFrames >= minFrames)
            {
                for (int frames = 1; frames <= maxFrames; frames <<= 1)
                {
                    if (frames >= minFrames)
                        buffers.Add(new AudioBufferOption(frames, sampleRate, frames == currentFrames));

                    if (frames > int.MaxValue / 2)
                        break;
                }

                if (currentInRange && !containsFrames(buffers, currentFrames))
                    buffers.Add(new AudioBufferOption(currentFrames, sampleRate, true));

                buffers.Sort((a, b) => a.Frames.CompareTo(b.Frames));
            }

            return create(
                buffers.Count > 1 || currentInRange,
                canSetSampleRate && sampleRates.Count > 1,
                low.Count > 0,
                currentInRange ? new AudioBufferOption(currentFrames, sampleRate, true) : default,
                low,
                buffers,
                sampleRates,
                sampleRate);
        }

        /// <summary>
        /// Values the session actually granted. Only probed results can be chosen.
        /// </summary>
        public static AudioOutputCapabilities FromGrantedValues(int defaultFrames, int sampleRate, IReadOnlyList<int> grantedFrames, IReadOnlyList<int> grantedRates, bool probed)
        {
            var low = new List<AudioBufferOption>();

            if (probed && defaultFrames > 0)
            {
                for (int i = 0; i < grantedFrames.Count; i++)
                {
                    int frames = grantedFrames[i];

                    if (frames > 0 && frames < defaultFrames)
                        low.Add(new AudioBufferOption(frames, sampleRate, false));
                }

                low.Sort((a, b) => a.Frames.CompareTo(b.Frames));
                low = thin(low);
            }

            var rates = grantedRates.Count > 0 ? grantedRates : sampleRate > 0 ? new[] { sampleRate } : Array.Empty<int>();
            var buffers = new List<AudioBufferOption>();

            if (defaultFrames > 0)
                buffers.Add(new AudioBufferOption(defaultFrames, sampleRate, true));

            for (int i = 0; i < grantedFrames.Count; i++)
            {
                int frames = grantedFrames[i];

                if (frames > 0 && frames != defaultFrames)
                    buffers.Add(new AudioBufferOption(frames, sampleRate, false));
            }

            buffers.Sort((a, b) => a.Frames.CompareTo(b.Frames));

            return create(
                probed && buffers.Count > 0,
                probed && rates.Count > 1,
                low.Count > 0,
                defaultFrames > 0 ? new AudioBufferOption(defaultFrames, sampleRate, true) : default,
                low,
                buffers,
                rates,
                sampleRate);
        }

        public static AudioOutputCapabilities Fixed(int sampleRate, int bufferMs)
        {
            int frames = sampleRate > 0 && bufferMs > 0 ? sampleRate * bufferMs / 1000 : 0;
            int[] rates = sampleRate > 0 ? new[] { sampleRate } : Array.Empty<int>();
            var buffers = frames > 0 ? new List<AudioBufferOption> { new AudioBufferOption(frames, sampleRate, true) } : new List<AudioBufferOption>();

            return create(
                false,
                false,
                false,
                frames > 0 ? new AudioBufferOption(frames, sampleRate, true) : default,
                new List<AudioBufferOption>(),
                buffers,
                rates,
                sampleRate);
        }

        private static AudioOutputCapabilities create(
            bool canSetBuffer,
            bool canSetSampleRate,
            bool lowLatencyAvailable,
            AudioBufferOption defaultBuffer,
            List<AudioBufferOption> lowLatencyBuffers,
            List<AudioBufferOption> buffers,
            IReadOnlyList<int> sampleRates,
            int activeSampleRate)
        {
            buffers.Sort((a, b) => a.Frames.CompareTo(b.Frames));

            return new AudioOutputCapabilities(
                canSetBuffer,
                canSetSampleRate,
                lowLatencyAvailable,
                defaultBuffer,
                lowLatencyBuffers,
                buffers,
                sampleRates,
                activeSampleRate);
        }

        private static bool containsFrames(List<AudioBufferOption> buffers, int frames)
        {
            for (int i = 0; i < buffers.Count; i++)
            {
                if (buffers[i].Frames == frames)
                    return true;
            }

            return false;
        }

        private static List<int> enumerateSharedPeriods(long defaultFrames, long fundamentalFrames, long minFrames, long maxFrames)
        {
            var legal = new List<int>();

            if (maxFrames <= 0 || minFrames <= 0)
                return legal;

            if (fundamentalFrames <= 0)
                fundamentalFrames = minFrames;

            long start = minFrames;
            long remainder = minFrames % fundamentalFrames;

            if (remainder != 0)
                start += fundamentalFrames - remainder;

            for (long period = start; period <= maxFrames && legal.Count < 256; period += fundamentalFrames)
                legal.Add((int)period);

            addInRange(legal, defaultFrames, minFrames, maxFrames);
            addInRange(legal, maxFrames, minFrames, maxFrames);

            legal.Sort();
            return legal;
        }

        private static void addInRange(List<int> legal, long frames, long minFrames, long maxFrames)
        {
            if (frames < minFrames || frames > maxFrames || frames <= 0 || frames > int.MaxValue)
                return;

            int value = (int)frames;

            if (!legal.Contains(value))
                legal.Add(value);
        }

        private static int pickDefault(List<int> legal, int defaultFrames)
        {
            if (legal.Count == 0)
                return 0;

            if (defaultFrames > 0 && legal.Contains(defaultFrames))
                return defaultFrames;

            int nearest = legal[0];
            int bestDistance = Math.Abs(nearest - defaultFrames);

            for (int i = 1; i < legal.Count; i++)
            {
                int distance = Math.Abs(legal[i] - defaultFrames);

                if (distance < bestDistance)
                {
                    nearest = legal[i];
                    bestDistance = distance;
                }
            }

            return nearest;
        }

        private static List<AudioBufferOption> thin(List<AudioBufferOption> options)
        {
            if (options.Count <= MAX_LISTED_PERIODS)
                return options;

            var kept = new List<AudioBufferOption> { options[0] };
            double step = (options.Count - 1) / (double)(MAX_LISTED_PERIODS - 1);

            for (int i = 1; i < MAX_LISTED_PERIODS; i++)
            {
                var option = options[(int)Math.Round(i * step)];

                if (kept[^1].Frames != option.Frames)
                    kept.Add(option);
            }

            return kept;
        }

        private static bool contains(IReadOnlyList<int> values, int wanted)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i] == wanted)
                    return true;
            }

            return false;
        }
    }
}
