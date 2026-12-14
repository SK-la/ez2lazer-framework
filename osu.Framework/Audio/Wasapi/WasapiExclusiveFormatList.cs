// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using ManagedBass.Wasapi;
using osu.Framework.Logging;

namespace osu.Framework.Audio.Wasapi
{
    /// <summary>
    /// Sample rates BASSWASAPI enumerates for one playback endpoint. Exclusive init can open these rates.
    /// </summary>
    internal static class WasapiExclusiveFormatList
    {
        public static List<int> GetSampleRates(string? endpointId)
        {
            var rates = new List<int>();

            if (string.IsNullOrEmpty(endpointId))
                return rates;

            try
            {
                for (int i = 0; i < 16384; i++)
                {
                    if (!BassWasapi.GetDeviceInfo(i, out WasapiDeviceInfo info))
                        break;

                    if (!info.IsEnabled || info.IsInput || info.IsLoopback)
                        continue;

                    if (!string.Equals(info.ID, endpointId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (info.MixFrequency > 0 && !rates.Contains(info.MixFrequency))
                        rates.Add(info.MixFrequency);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"WASAPI exclusive sample-rate lookup failed: {ex.Message}", LoggingTarget.Runtime, LogLevel.Debug);
            }

            rates.Sort();
            return rates;
        }

        public static int PreferredRate(IReadOnlyList<int> rates)
        {
            if (rates.Count == 0)
                return 0;

            int best = rates[0];
            int bestScore = score(best);

            for (int i = 1; i < rates.Count; i++)
            {
                int next = score(rates[i]);

                if (next >= bestScore)
                    continue;

                best = rates[i];
                bestScore = next;
            }

            return best;
        }

        private static int score(int rate)
            => Math.Abs(rate - AudioOutputDefaults.DEFAULT_SAMPLE_RATE) * 2
               + Math.Abs(rate - AudioOutputDefaults.SECONDARY_SAMPLE_RATE);
    }
}
