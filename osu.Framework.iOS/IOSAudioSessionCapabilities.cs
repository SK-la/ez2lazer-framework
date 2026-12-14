// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using AVFoundation;
using Foundation;
using osu.Framework.Audio;
using osu.Framework.Audio.Host;
using UIKit;

namespace osu.Framework.iOS
{
    /// <summary>
    /// iOS only keeps buffer durations and sample rates the audio session actually grants.
    /// </summary>
    internal static class IOSAudioSessionCapabilities
    {
        private static readonly int[] probe_frames = { 64, 128, 256, 512, 1024 };
        private static readonly double[] probe_rates = { 44100, 48000, 96000 };

        private static bool probed;
        private static AudioOutputCapabilities cached = AudioOutputCapabilities.None;

        public static void Register()
        {
            HostAudioSessionControl.Query = Query;
            HostAudioSessionControl.Apply = Apply;
        }

        public static AudioOutputCapabilities Query(bool probe)
        {
            if (probe)
                return onMain(probeSession);

            if (probed)
                return cached;

            return onMain(readCurrent);
        }

        public static bool Apply(int sampleRate, int bufferFrames)
        {
            if (sampleRate <= 0 && bufferFrames <= 0)
                return true;

            return onMain(() =>
            {
                try
                {
                    var session = AVAudioSession.SharedInstance();

                    if (sampleRate > 0)
                    {
                        if (!session.SetPreferredSampleRate(sampleRate, out NSError? rateError) || rateError != null)
                            return false;

                        if (Math.Abs(session.SampleRate - sampleRate) >= 1)
                            return false;
                    }

                    if (bufferFrames > 0)
                    {
                        double rate = session.SampleRate;

                        if (rate <= 0)
                            return false;

                        double seconds = bufferFrames / rate;

                        if (!session.SetPreferredIOBufferDuration(seconds, out NSError? durationError) || durationError != null)
                            return false;

                        if (!AudioOutputCapabilityBuilder.GrantedDurationMatches(seconds, session.IOBufferDuration))
                            return false;
                    }

                    return true;
                }
                catch
                {
                    return false;
                }
            });
        }

        private static AudioOutputCapabilities readCurrent()
        {
            try
            {
                var session = AVAudioSession.SharedInstance();
                int rate = (int)Math.Round(session.SampleRate);
                int frames = framesFromDuration(session.IOBufferDuration, rate);
                return AudioOutputCapabilityBuilder.FromGrantedValues(frames, rate, new[] { frames }, new[] { rate }, false);
            }
            catch
            {
                return AudioOutputCapabilityBuilder.Fixed(48000, AudioOutputDefaults.CLASSIC_DEVICE_BUFFER_MS);
            }
        }

        private static AudioOutputCapabilities probeSession()
        {
            var session = AVAudioSession.SharedInstance();
            double originalRate = session.PreferredSampleRate;
            double originalDuration = session.PreferredIOBufferDuration;
            int defaultRate = (int)Math.Round(session.SampleRate);
            int defaultFrames = framesFromDuration(session.IOBufferDuration, defaultRate);
            var grantedRates = new List<int>();
            var grantedFrames = new List<int>();

            try
            {
                for (int i = 0; i < probe_rates.Length; i++)
                {
                    double wanted = probe_rates[i];

                    if (!session.SetPreferredSampleRate(wanted, out NSError? error) || error != null)
                        continue;

                    if (Math.Abs(session.SampleRate - wanted) < 1)
                        addDistinct(grantedRates, (int)Math.Round(session.SampleRate));
                }

                session.SetPreferredSampleRate(originalRate, out _);
                double rate = session.SampleRate > 0 ? session.SampleRate : defaultRate;

                for (int i = 0; i < probe_frames.Length; i++)
                {
                    double seconds = probe_frames[i] / rate;

                    if (!session.SetPreferredIOBufferDuration(seconds, out NSError? error) || error != null)
                        continue;

                    if (!AudioOutputCapabilityBuilder.GrantedDurationMatches(seconds, session.IOBufferDuration))
                        continue;

                    addDistinct(grantedFrames, framesFromDuration(session.IOBufferDuration, session.SampleRate));
                }
            }
            catch
            {
                // The session refused a probe. The list stays at whatever was granted before the failure.
            }
            finally
            {
                try
                {
                    session.SetPreferredSampleRate(originalRate, out _);
                    session.SetPreferredIOBufferDuration(originalDuration, out _);
                }
                catch
                {
                }
            }

            if (defaultRate > 0 && !grantedRates.Contains(defaultRate))
                grantedRates.Add(defaultRate);

            cached = AudioOutputCapabilityBuilder.FromGrantedValues(defaultFrames, defaultRate, grantedFrames, grantedRates, true);
            probed = true;
            return cached;
        }

        private static int framesFromDuration(double seconds, double sampleRate)
        {
            if (seconds <= 0 || sampleRate <= 0)
                return 0;

            return (int)Math.Round(seconds * sampleRate);
        }

        private static void addDistinct(List<int> values, int value)
        {
            if (value > 0 && !values.Contains(value))
                values.Add(value);
        }

        private static T onMain<T>(Func<T> action)
        {
            if (NSThread.Current.IsMainThread)
                return action();

            T result = default!;
            UIApplication.SharedApplication.InvokeOnMainThread(() => result = action());
            return result;
        }
    }
}
