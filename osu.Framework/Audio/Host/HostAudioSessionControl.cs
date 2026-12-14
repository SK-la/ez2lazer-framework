// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Audio.Host
{
    /// <summary>
    /// Mobile hosts register session queries here. Desktop platforms do not.
    /// </summary>
    internal static class HostAudioSessionControl
    {
        /// <summary>
        /// When <c>probe</c> is true, the host may briefly request durations and keep only the ones the session grants.
        /// </summary>
        public static Func<bool, AudioOutputCapabilities>? Query { get; set; }

        /// <summary>
        /// Applies a sample rate and buffer length. Zero skips that part. Returns false when the session does not grant it.
        /// </summary>
        public static Func<int, int, bool>? Apply { get; set; }
    }
}
