// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Audio
{
    /// <summary>
    /// One output buffer the endpoint can be set to. <see cref="Frames"/> is the value to apply.
    /// </summary>
    public readonly struct AudioBufferOption : IEquatable<AudioBufferOption>
    {
        /// <summary>
        /// Buffer length in frames at <see cref="SampleRate"/>.
        /// </summary>
        public int Frames { get; }

        /// <summary>
        /// Sample rate the frame count belongs to.
        /// </summary>
        public int SampleRate { get; }

        /// <summary>
        /// System default period. Shown when low latency is off.
        /// </summary>
        public bool IsDefault { get; }

        /// <summary>
        /// Device period in 100-nanosecond units. Zero when the buffer is defined only in frames.
        /// </summary>
        public long PeriodHns { get; }

        public AudioBufferOption(int frames, int sampleRate, bool isDefault, long periodHns = 0)
        {
            Frames = frames;
            SampleRate = sampleRate;
            IsDefault = isDefault;
            PeriodHns = periodHns;
        }

        /// <summary>
        /// Buffer length in milliseconds at <see cref="SampleRate"/>.
        /// </summary>
        public double Milliseconds => SampleRate > 0 && Frames > 0 ? Frames * 1000.0 / SampleRate : 0;

        public bool Equals(AudioBufferOption other)
            => Frames == other.Frames && SampleRate == other.SampleRate && IsDefault == other.IsDefault && PeriodHns == other.PeriodHns;

        public override bool Equals(object? obj) => obj is AudioBufferOption other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Frames, SampleRate, IsDefault, PeriodHns);

        public static bool operator ==(AudioBufferOption left, AudioBufferOption right) => left.Equals(right);

        public static bool operator !=(AudioBufferOption left, AudioBufferOption right) => !left.Equals(right);
    }
}
