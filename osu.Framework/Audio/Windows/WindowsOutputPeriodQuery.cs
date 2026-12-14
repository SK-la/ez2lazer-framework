// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using osu.Framework.Audio.Wasapi;
using osu.Framework.Logging;

namespace osu.Framework.Audio.Windows
{
    /// <summary>
    /// Reads shared-engine and exclusive device periods without starting playback.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class WindowsOutputPeriodQuery
    {
        internal sealed class SharedEnginePeriod
        {
            public WaveFormat? MixFormat { get; init; }
            public bool HasEnginePeriods { get; init; }
            public bool IsFloat { get; init; }
            public int SampleRate { get; init; }
            public int Channels { get; init; }
            public uint DefaultFrames { get; init; }
            public uint FundamentalFrames { get; init; }
            public uint MinFrames { get; init; }
            public uint MaxFrames { get; init; }
        }

        public static SharedEnginePeriod? TryGetShared(MMDevice device)
        {
            try
            {
                using var client = device.CreateAudioClient();
                var mix = client.MixFormat;
                bool isFloat = isIeeeFloat(mix);

                if (!client.SupportsAudioClient3)
                {
                    return new SharedEnginePeriod
                    {
                        MixFormat = mix,
                        IsFloat = isFloat,
                        SampleRate = mix.SampleRate,
                        Channels = mix.Channels,
                    };
                }

                var period = client.GetSharedModeEnginePeriod(mix);

                return new SharedEnginePeriod
                {
                    MixFormat = mix,
                    HasEnginePeriods = period.DefaultPeriodInFrames > 0,
                    IsFloat = isFloat && mix.BitsPerSample == 32 && mix.BlockAlign == mix.Channels * 4,
                    SampleRate = mix.SampleRate,
                    Channels = mix.Channels,
                    DefaultFrames = period.DefaultPeriodInFrames,
                    FundamentalFrames = period.FundamentalPeriodInFrames,
                    MinFrames = period.MinPeriodInFrames,
                    MaxFrames = period.MaxPeriodInFrames,
                };
            }
            catch (Exception ex)
            {
                Logger.Log($"Windows shared engine period lookup failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Debug);
                return null;
            }
        }

        public static (long defaultHns, long minimumHns)? TryGetExclusive(MMDevice device)
        {
            try
            {
                using var client = device.CreateAudioClient();
                long standard = client.DefaultDevicePeriod;
                long minimum = client.MinimumDevicePeriod;

                if (standard <= 0)
                    return null;

                return (standard, minimum > 0 ? minimum : standard);
            }
            catch (Exception ex)
            {
                Logger.Log($"Windows exclusive device period lookup failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Debug);
                return null;
            }
        }

        private static readonly int[] candidate_sample_rates = { 22050, 32000, 44100, 48000, 88200, 96000, 176400, 192000 };

        /// <summary>
        /// Rates the endpoint accepts in exclusive mode, plus the current mix rate and any rate BASSWASAPI enumerates.
        /// </summary>
        public static List<int> SupportedSampleRates(MMDevice device, int mixRate)
        {
            var rates = new List<int>();
            addRate(rates, mixRate);

            try
            {
                foreach (int rate in WasapiExclusiveFormatList.GetSampleRates(device.ID))
                    addRate(rates, rate);
            }
            catch (Exception ex)
            {
                Logger.Log($"WASAPI sample-rate enumeration failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Debug);
            }

            try
            {
                using var client = device.CreateAudioClient();

                for (int i = 0; i < candidate_sample_rates.Length; i++)
                {
                    int rate = candidate_sample_rates[i];

                    if (supportsExclusive(client, new WaveFormat(rate, 16, 2))
                        || supportsExclusive(client, new WaveFormat(rate, 24, 2))
                        || supportsExclusive(client, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2)))
                        addRate(rates, rate);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Windows sample-rate probe failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Debug);
            }

            rates.Sort();
            return rates;
        }

        private static bool supportsExclusive(AudioClient client, WaveFormat format)
        {
            try
            {
                return client.IsFormatSupported(AudioClientShareMode.Exclusive, format);
            }
            catch
            {
                return false;
            }
        }

        private static void addRate(List<int> rates, int rate)
        {
            if (rate > 0 && !rates.Contains(rate))
                rates.Add(rate);
        }

        private static bool isIeeeFloat(WaveFormat format)
        {
            if (format.Encoding == WaveFormatEncoding.IeeeFloat)
                return true;

            return format is WaveFormatExtensible extensible
                   && extensible.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71");
        }
    }
}
