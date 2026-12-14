// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Linq;
using osu.Framework.Audio.Asio;
using osu.Framework.Audio.Host;
using osu.Framework.Audio.Wasapi;
using osu.Framework.Audio.Windows;
using osu.Framework.Logging;

namespace osu.Framework.Audio
{
    public partial class AudioManager
    {
        /// <summary>
        /// Buffer and sample-rate choices for a device selection. Pass the current <see cref="AudioDevice"/> value, or null for the active selection.
        /// <paramref name="sampleRate"/> rebuilds buffer lengths at that rate when the mode can change rate.
        /// ASIO and iOS lists stay empty until <see cref="RefreshOutputCapabilities"/> has run.
        /// </summary>
        public AudioOutputCapabilities GetOutputCapabilities(string deviceSelection = null, int sampleRate = 0)
        {
            var (mode, deviceName) = parseSelection(deviceSelection ?? AudioDevice.Value);

            switch (mode)
            {
                case EzLatency.AudioOutputMode.Asio:
                    return buildAsioCapabilities(deviceName, sampleRate);

                case EzLatency.AudioOutputMode.WasapiExclusive:
                    return buildExclusiveCapabilities(deviceName, sampleRate);

                case EzLatency.AudioOutputMode.WasapiShared:
                    return buildSharedCapabilities(deviceName).WithoutSettableChoices();

                default:
                    if (RuntimeInfo.OS == RuntimeInfo.Platform.Windows && OperatingSystem.IsWindows())
                        return buildSharedCapabilities(deviceName);

                    if (RuntimeInfo.OS == RuntimeInfo.Platform.macOS)
                        return MacOSHostAudioFormatQuery.GetOutputCapabilities(deviceName);

                    if (RuntimeInfo.OS == RuntimeInfo.Platform.iOS)
                        return HostAudioSessionControl.Query?.Invoke(false) ?? AudioOutputCapabilityBuilder.Fixed(AudioOutputDefaults.DEFAULT_SAMPLE_RATE, AudioOutputDefaults.CLASSIC_DEVICE_BUFFER_MS);

                    return buildFixedCapabilities();
            }
        }

        /// <summary>
        /// Re-reads driver or session limits. ASIO runs on the audio thread. iOS requests durations and keeps only the granted ones.
        /// </summary>
        public void RefreshOutputCapabilities(string deviceSelection = null, Action onComplete = null)
        {
            string selection = deviceSelection ?? AudioDevice.Value;
            var (mode, deviceName) = parseSelection(selection);

            if (mode == EzLatency.AudioOutputMode.Asio)
            {
                RequestAsioCapabilitiesRefresh(deviceName, onComplete);
                return;
            }

            if (RuntimeInfo.OS == RuntimeInfo.Platform.iOS)
                HostAudioSessionControl.Query?.Invoke(true);

            void complete() => onComplete?.Invoke();

            if (EventScheduler == null)
                complete();
            else
                eventScheduler.Add(complete);
        }

        /// <summary>
        /// Writes one buffer and sample rate, then reopens the current output once.
        /// Low latency off with a zero frame count leaves the platform default untouched.
        /// Returns false when the selection is not in <see cref="GetOutputCapabilities"/>.
        /// </summary>
        public bool ApplyOutputSettings(bool lowLatency, int bufferFrames, int sampleRate = 0)
        {
            var caps = GetOutputCapabilities(null, sampleRate);
            var (mode, _) = parseSelection(AudioDevice.Value);

            if (lowLatency || bufferFrames > 0)
            {
                if (!caps.CanSetBuffer || !caps.TrySelectBuffer(lowLatency, bufferFrames, out var selected) || selected.Frames <= 0)
                {
                    Logger.Log($"Output settings were rejected (lowLatency={lowLatency}, frames={bufferFrames}).", name: "audio", level: LogLevel.Important);
                    return false;
                }

                bufferFrames = selected.Frames;
                lowLatency = !selected.IsDefault;
            }
            else
            {
                lowLatency = false;
                bufferFrames = 0;
            }

            if (sampleRate > 0 && !caps.TrySelectSampleRate(sampleRate))
            {
                Logger.Log($"Output sample rate {sampleRate} Hz was rejected.", name: "audio", level: LogLevel.Important);
                return false;
            }

            if (sampleRate > 0 && !caps.CanSetSampleRate)
                sampleRate = 0;

            applyingOutputSettings = true;

            try
            {
                OutputLowLatency.Value = lowLatency;
                OutputBufferFrames.Value = bufferFrames;

                if (mode == EzLatency.AudioOutputMode.Asio)
                {
                    if (bufferFrames > 0)
                        AsioBufferSize.Value = bufferFrames;

                    if (sampleRate > 0)
                        SampleRate.Value = sampleRate;
                }
                else
                {
                    if (mode == EzLatency.AudioOutputMode.WasapiExclusive)
                        WasapiExclusiveBufferMs.Value = 0;

                    if (sampleRate > 0)
                        OutputSampleRate.Value = sampleRate;
                }
            }
            finally
            {
                applyingOutputSettings = false;
            }

            switch (mode)
            {
                case EzLatency.AudioOutputMode.Asio:
                    requestAsioReinitialisation("Output settings applied");
                    break;

                case EzLatency.AudioOutputMode.WasapiExclusive:
                    requestWasapiExclusiveReinitialisation("Output settings applied");
                    break;

                default:
                    Logger.Log("Output settings applied. Reinitialising audio output.", name: "audio", level: LogLevel.Important);
                    scheduler.AddOnce(initCurrentDevice);
                    break;
            }

            return true;
        }

        private void applyOutputBindableChange(string reason)
        {
            var caps = GetOutputCapabilities();
            var (mode, _) = parseSelection(AudioDevice.Value);

            if (OutputLowLatency.Value)
            {
                if (!caps.TrySelectBuffer(true, OutputBufferFrames.Value, out var selected) && caps.LowLatencyBuffers.Count > 0)
                {
                    applyingOutputSettings = true;
                    OutputBufferFrames.Value = caps.LowLatencyBuffers[0].Frames;
                    applyingOutputSettings = false;
                    selected = caps.LowLatencyBuffers[0];
                }

                if (selected.Frames <= 0)
                    return;

                pushOutputSelection(mode, selected.Frames, OutputSampleRate.Value, reason);
                return;
            }

            if (OutputBufferFrames.Value > 0 && caps.DefaultBuffer.Frames > 0 && OutputBufferFrames.Value != caps.DefaultBuffer.Frames)
            {
                applyingOutputSettings = true;
                OutputBufferFrames.Value = caps.DefaultBuffer.Frames;
                applyingOutputSettings = false;
            }

            pushOutputSelection(mode, OutputBufferFrames.Value, OutputSampleRate.Value, reason);
        }

        private void pushOutputSelection(EzLatency.AudioOutputMode mode, int bufferFrames, int sampleRate, string reason)
        {
            if (mode == EzLatency.AudioOutputMode.Asio)
            {
                if (bufferFrames > 0 && AsioBufferSize.Value != bufferFrames)
                {
                    AsioBufferSize.Value = bufferFrames;
                    return;
                }

                if (sampleRate > 0 && SampleRate.Value != sampleRate)
                    SampleRate.Value = sampleRate;

                return;
            }

            if (mode == EzLatency.AudioOutputMode.WasapiExclusive)
            {
                requestWasapiExclusiveReinitialisation(reason);
                return;
            }

            Logger.Log($"{reason}. Reinitialising audio output.", name: "audio", level: LogLevel.Important);
            scheduler.AddOnce(initCurrentDevice);
        }

        private AudioOutputCapabilities buildAsioCapabilities(string deviceName, int sampleRate)
        {
            int? index = EzAsioDeviceManager.FindAsioDeviceIndex(deviceName);

            if (!index.HasValue)
                return AudioOutputCapabilities.None;

            var formats = EzAsioDeviceManager.GetSupportedFormats(index.Value, deviceName, audioDeviceNames);
            int[] rates = formats.Select(f => f.SampleRate).Where(r => r > 0).Distinct().OrderBy(r => r).ToArray();
            var buffers = EzAsioDeviceManager.GetSupportedBufferSizes(index.Value);
            EzAsioDeviceManager.TryGetCachedBufferParameters(index.Value, out _, out int preferred, out _, out _);

            int rate = 0;

            if (sampleRate > 0 && rates.Contains(sampleRate))
                rate = sampleRate;
            else if (rates.Contains(SampleRate.Value))
                rate = SampleRate.Value;
            else if (rates.Length > 0)
                rate = rates[0];

            bool canSet = !AsioUseExternalPCM.Value && buffers.Count > 0;
            return AudioOutputCapabilityBuilder.FromAsioBufferSizes(buffers, preferred, rate, rates, canSet);
        }

        private AudioOutputCapabilities buildSharedCapabilities(string deviceName)
        {
            if (!OperatingSystem.IsWindows())
                return AudioOutputCapabilities.None;

            var device = WindowsAudioFormatQuery.TryOpenPlaybackDevice(tryGetBassDriver(deviceName));

            if (device == null)
                return AudioOutputCapabilityBuilder.Fixed(AudioOutputDefaults.DEFAULT_SAMPLE_RATE, AudioOutputDefaults.DEFAULT_NAUDIO_LATENCY_MS);

            try
            {
                var engine = WindowsOutputPeriodQuery.TryGetShared(device);

                if (engine == null || !engine.HasEnginePeriods)
                {
                    int rate = engine?.SampleRate > 0 ? engine.SampleRate : AudioOutputDefaults.DEFAULT_SAMPLE_RATE;
                    return AudioOutputCapabilityBuilder.Fixed(rate, AudioOutputDefaults.DEFAULT_NAUDIO_LATENCY_MS);
                }

                return AudioOutputCapabilityBuilder.FromSharedEnginePeriods(
                    engine.SampleRate,
                    engine.DefaultFrames,
                    engine.FundamentalFrames,
                    engine.MinFrames,
                    engine.MaxFrames,
                    engine.IsFloat);
            }
            finally
            {
                device.Dispose();
            }
        }

        private AudioOutputCapabilities buildExclusiveCapabilities(string deviceName, int sampleRate)
        {
            if (!OperatingSystem.IsWindows())
                return AudioOutputCapabilities.None;

            string driver = tryGetBassDriver(deviceName);
            string endpoint = WindowsAudioFormatQuery.TryResolvePlaybackEndpointId(string.IsNullOrEmpty(driver) ? null : driver);
            var rates = WasapiExclusiveFormatList.GetSampleRates(endpoint);
            int rate = sampleRate > 0 && rates.Contains(sampleRate) ? sampleRate : WasapiExclusiveFormatList.PreferredRate(rates);

            var device = WindowsAudioFormatQuery.TryOpenPlaybackDevice(driver);

            if (device == null)
                return AudioOutputCapabilityBuilder.Fixed(rate > 0 ? rate : AudioOutputDefaults.DEFAULT_SAMPLE_RATE, AudioOutputDefaults.WASAPI_EXCLUSIVE_MIN_BUFFER_MS);

            try
            {
                var periods = WindowsOutputPeriodQuery.TryGetExclusive(device);

                if (rate <= 0)
                {
                    var mix = WindowsAudioFormatQuery.TryGetDeviceFormat(device);
                    rate = mix is { SampleRate: > 0 } ? mix.SampleRate : AudioOutputDefaults.DEFAULT_SAMPLE_RATE;
                }

                if (periods == null)
                    return AudioOutputCapabilityBuilder.Fixed(rate, AudioOutputDefaults.WASAPI_EXCLUSIVE_MIN_BUFFER_MS);

                if (!rates.Contains(rate))
                    rates.Add(rate);

                rates.Sort();
                return AudioOutputCapabilityBuilder.FromExclusivePeriods(rate, periods.Value.defaultHns, periods.Value.minimumHns, rates);
            }
            finally
            {
                device.Dispose();
            }
        }

        private AudioOutputCapabilities buildFixedCapabilities()
        {
            int rate = AudioOutputDefaults.DEFAULT_SAMPLE_RATE;

            if (RuntimeInfo.OS == RuntimeInfo.Platform.Linux)
            {
                var format = LinuxHostAudioFormatQuery.TryGetDefaultPlaybackFormat();

                if (format.HasValue && format.Value.sampleRate > 0)
                    rate = format.Value.sampleRate;
            }

            return AudioOutputCapabilityBuilder.Fixed(rate, AudioOutputDefaults.CLASSIC_DEVICE_BUFFER_MS);
        }

        private string tryGetBassDriver(string deviceName)
        {
            if (string.IsNullOrEmpty(deviceName))
                return null;

            var devices = audioDevices;

            for (int i = 0; i < devices.Length; i++)
            {
                if (devices[i].Name == deviceName)
                    return devices[i].Driver;
            }

            return null;
        }
    }
}
