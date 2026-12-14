// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Logging;

namespace osu.Framework.Audio.EzLatency
{
    /// <summary>
    /// Arms on a trigger and reports the first pull whose samples reach the level threshold.
    /// Safe to call from audio pull callbacks when only observing while armed.
    /// </summary>
    internal sealed class DigitalLevelDetector
    {
        private const float default_threshold = 0.08f;

        private readonly Func<double> getTimestamp;
        private readonly Action onPollTimeout;
        private readonly Action<double, double, double, double> recordHardware;

        private volatile bool armed;
        private double armedInputTime;
        private float threshold = default_threshold;

        public DigitalLevelDetector(Func<double> getTimestamp, Action onPollTimeout, Action<double, double, double, double> recordHardware)
        {
            this.getTimestamp = getTimestamp;
            this.onPollTimeout = onPollTimeout;
            this.recordHardware = recordHardware;
        }

        public float Threshold
        {
            get => threshold;
            set => threshold = Math.Clamp(value, 0.0001f, 1f);
        }

        public bool IsArmed => armed;

        public void Arm(double inputTimeMs)
        {
            armedInputTime = inputTimeMs;
            armed = true;
        }

        public void Disarm() => armed = false;

        /// <summary>
        /// Soft-timeout poll plus level detection. Returns milliseconds since arm when this buffer contains the onset.
        /// </summary>
        public double? Observe(IntPtr buffer, int bytes, AcousticLevelMath.SampleFormat format, int sampleRate = 0, int channels = 0)
        {
            poll();

            if (!armed || bytes <= 0 || buffer == IntPtr.Zero || format == AcousticLevelMath.SampleFormat.Unsupported)
                return null;

            double now = getTimestamp();

            if (sampleRate > 0 && channels > 0)
            {
                int frame = AcousticLevelMath.FindFirstFrameAbove(buffer, bytes, format, channels, threshold);

                if (frame < 0)
                    return null;

                return tryRecord(now + frame * 1000.0 / sampleRate);
            }

            if (signalLevel(buffer, bytes, format) < threshold)
                return null;

            return tryRecord(now);
        }

        /// <summary>IEEE float shortcut for ASIO / NAudio float pulls.</summary>
        public double? ObserveFloat(IntPtr buffer, int bytes, int sampleRate = 0, int channels = 0) =>
            Observe(buffer, bytes, AcousticLevelMath.SampleFormat.IeeeFloat32, sampleRate, channels);

        /// <summary>
        /// Soft-timeout poll plus level detection on a managed PCM byte buffer.
        /// </summary>
        public double? Observe(byte[] buffer, int bytes, AcousticLevelMath.SampleFormat format, int sampleRate = 0, int channels = 0)
        {
            poll();

            if (!armed || bytes <= 0 || format == AcousticLevelMath.SampleFormat.Unsupported)
                return null;

            double now = getTimestamp();

            if (sampleRate > 0 && channels > 0)
            {
                int frame = AcousticLevelMath.FindFirstFrameAbove(buffer, format, channels, threshold);

                if (frame < 0)
                    return null;

                return tryRecord(now + frame * 1000.0 / sampleRate);
            }

            if (signalLevel(buffer, bytes, format) < threshold)
                return null;

            return tryRecord(now);
        }

        private static float signalLevel(IntPtr buffer, int bytes, AcousticLevelMath.SampleFormat format) =>
            Math.Max(AcousticLevelMath.ComputeRms(buffer, bytes, format), AcousticLevelMath.ComputePeak(buffer, bytes, format));

        private static float signalLevel(byte[] buffer, int bytes, AcousticLevelMath.SampleFormat format) =>
            Math.Max(AcousticLevelMath.ComputeRms(buffer, bytes, format), AcousticLevelMath.ComputePeak(buffer, bytes, format));

        private void poll()
        {
            try
            {
                onPollTimeout();
            }
            catch
            {
                // best-effort
            }
        }

        private double? tryRecord(double onsetMs)
        {
            armed = false;
            double roundtripMs = Math.Max(0, onsetMs - armedInputTime);

            try
            {
                recordHardware(Math.Max(onsetMs, roundtripMs), roundtripMs, 0, roundtripMs);
            }
            catch (Exception ex)
            {
                Logger.Log($"[EzLatency] digital level record failed: {ex.Message}", name: "ez_runtime", level: LogLevel.Debug);
            }

            return roundtripMs;
        }
    }
}
