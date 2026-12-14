// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Audio.EzLatency
{
    /// <summary>
    /// Platform-agnostic RMS helpers for acoustic closed-loop detection (unit-testable).
    /// </summary>
    public static class AcousticLevelMath
    {
        public enum SampleFormat
        {
            IeeeFloat32,
            Pcm16,
            Pcm24,
            Pcm32,
            Unsupported
        }

        /// <summary>RMS of interleaved PCM at <paramref name="buffer"/>.</summary>
        public static unsafe float ComputeRms(IntPtr buffer, int bytes, SampleFormat format)
        {
            if (bytes <= 0 || buffer == IntPtr.Zero || format == SampleFormat.Unsupported)
                return 0;

            if (format == SampleFormat.IeeeFloat32)
            {
                int samples = bytes / 4;
                if (samples <= 0)
                    return 0;

                float* ptr = (float*)buffer;
                double sum = 0;

                for (int i = 0; i < samples; i++)
                {
                    float sample = ptr[i];
                    sum += sample * sample;
                }

                return (float)Math.Sqrt(sum / samples);
            }

            if (format == SampleFormat.Pcm16)
            {
                int samples = bytes / 2;
                if (samples <= 0)
                    return 0;

                short* ptr = (short*)buffer;
                double sum = 0;

                for (int i = 0; i < samples; i++)
                {
                    float n = ptr[i] / 32768f;
                    sum += n * n;
                }

                return (float)Math.Sqrt(sum / samples);
            }

            if (format == SampleFormat.Pcm24)
            {
                int samples = bytes / 3;
                if (samples <= 0)
                    return 0;

                byte* ptr = (byte*)buffer;
                double sum = 0;

                for (int i = 0; i < samples; i++)
                {
                    int offset = i * 3;
                    int raw = ptr[offset] | (ptr[offset + 1] << 8) | (ptr[offset + 2] << 16);
                    if ((raw & 0x800000) != 0)
                        raw |= ~0xFFFFFF;

                    float n = raw / 8388608f;
                    sum += n * n;
                }

                return (float)Math.Sqrt(sum / samples);
            }

            if (format == SampleFormat.Pcm32)
            {
                int samples = bytes / 4;
                if (samples <= 0)
                    return 0;

                int* ptr = (int*)buffer;
                double sum = 0;

                for (int i = 0; i < samples; i++)
                {
                    float n = ptr[i] / 2147483648f;
                    sum += n * n;
                }

                return (float)Math.Sqrt(sum / samples);
            }

            return 0;
        }

        /// <summary>RMS of interleaved IEEE float32 samples at <paramref name="buffer"/>.</summary>
        public static float ComputeRmsFloat(IntPtr buffer, int bytes) =>
            ComputeRms(buffer, bytes, SampleFormat.IeeeFloat32);

        /// <summary>Peak absolute sample. A short click can be loud here while its RMS stays under the threshold.</summary>
        public static unsafe float ComputePeak(IntPtr buffer, int bytes, SampleFormat format)
        {
            if (bytes <= 0 || buffer == IntPtr.Zero || format != SampleFormat.IeeeFloat32)
                return 0;

            int samples = bytes / 4;
            if (samples <= 0)
                return 0;

            float* ptr = (float*)buffer;
            float peak = 0;

            for (int i = 0; i < samples; i++)
                peak = Math.Max(peak, Math.Abs(ptr[i]));

            return peak;
        }

        public static unsafe float ComputePeak(byte[]? buffer, int bytes, SampleFormat format)
        {
            if (buffer == null || bytes <= 0 || format != SampleFormat.IeeeFloat32)
                return 0;

            fixed (byte* ptr = buffer)
                return ComputePeak((IntPtr)ptr, Math.Min(bytes, buffer.Length), format);
        }

        /// <summary>RMS of interleaved PCM samples.</summary>
        public static unsafe float ComputeRms(byte[]? buffer, int bytesRecorded, SampleFormat format)
        {
            if (buffer == null || bytesRecorded <= 0)
                return 0;

            fixed (byte* ptr = buffer)
                return ComputeRms((IntPtr)ptr, Math.Min(bytesRecorded, buffer.Length), format);
        }

        /// <summary>
        /// First frame whose loudest sample reaches <paramref name="threshold"/>. -1 when none do.
        /// </summary>
        public static unsafe int FindFirstFrameAbove(ReadOnlySpan<byte> buffer, SampleFormat format, int channels, float threshold)
        {
            if (buffer.IsEmpty || channels <= 0 || format == SampleFormat.Unsupported)
                return -1;

            fixed (byte* pinned = buffer)
                return FindFirstFrameAbove((IntPtr)pinned, buffer.Length, format, channels, threshold);
        }

        /// <summary>
        /// First frame whose loudest sample reaches <paramref name="threshold"/>. -1 when none do.
        /// </summary>
        public static unsafe int FindFirstFrameAbove(IntPtr buffer, int bytes, SampleFormat format, int channels, float threshold)
        {
            if (buffer == IntPtr.Zero || bytes <= 0 || channels <= 0 || format == SampleFormat.Unsupported)
                return -1;

            int bytesPerSample = BytesPerSample(format);

            if (bytesPerSample == 0)
                return -1;

            int frameBytes = bytesPerSample * channels;
            int frames = bytes / frameBytes;
            byte* start = (byte*)buffer;

            for (int frame = 0; frame < frames; frame++)
            {
                if (frameReaches(start + frame * frameBytes, channels, format, threshold))
                    return frame;
            }

            return -1;
        }

        /// <summary>
        /// Milliseconds from the trigger to a frame inside a packet. A frame that still sits before the trigger is not the onset.
        /// </summary>
        public static bool TryOnsetRoundtrip(double triggerMs, double packetStartMs, int frameIndex, int sampleRate, out double roundtripMs)
        {
            roundtripMs = 0;

            if (frameIndex < 0 || sampleRate <= 0)
                return false;

            double onsetMs = packetStartMs + frameIndex * 1000.0 / sampleRate;

            if (onsetMs < triggerMs)
                return false;

            roundtripMs = onsetMs - triggerMs;
            return true;
        }

        /// <summary>Bytes of one sample in <paramref name="format"/>, or 0 when the format is not PCM.</summary>
        public static int BytesPerSample(SampleFormat format) => format switch
        {
            SampleFormat.IeeeFloat32 => 4,
            SampleFormat.Pcm32 => 4,
            SampleFormat.Pcm24 => 3,
            SampleFormat.Pcm16 => 2,
            _ => 0
        };

        private static unsafe bool frameReaches(byte* frame, int channels, SampleFormat format, float threshold)
        {
            for (int channel = 0; channel < channels; channel++)
            {
                float sample = format switch
                {
                    SampleFormat.IeeeFloat32 => ((float*)frame)[channel],
                    SampleFormat.Pcm32 => ((int*)frame)[channel] / 2147483648f,
                    SampleFormat.Pcm16 => ((short*)frame)[channel] / 32768f,
                    SampleFormat.Pcm24 => readPcm24(frame + channel * 3) / 8388608f,
                    _ => 0
                };

                if (Math.Abs(sample) >= threshold)
                    return true;
            }

            return false;
        }

        private static unsafe int readPcm24(byte* sample)
        {
            int raw = sample[0] | (sample[1] << 8) | (sample[2] << 16);

            if ((raw & 0x800000) != 0)
                raw |= ~0xFFFFFF;

            return raw;
        }

        /// <summary>RMS of interleaved PCM in <paramref name="buffer"/>.</summary>
        public static unsafe float ComputeRms(ReadOnlySpan<byte> buffer, SampleFormat format)
        {
            if (buffer.IsEmpty)
                return 0;

            fixed (byte* ptr = buffer)
                return ComputeRms((IntPtr)ptr, buffer.Length, format);
        }
    }
}
