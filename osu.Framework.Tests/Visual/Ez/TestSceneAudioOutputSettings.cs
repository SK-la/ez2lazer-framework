// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using ManagedBass;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.EzLatency;
using osu.Framework.Audio.Sample;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Localisation;
using osu.Framework.Threading;
using osuTK;
using osuTK.Graphics;

namespace osu.Framework.Tests.Visual.Ez
{
    [System.ComponentModel.Description("Change buffer, low latency and sample rate, then measure loopback")]
    public partial class TestSceneAudioOutputSettings : FrameworkTestScene
    {
        private const string default_item = "Default";
        private const string exclusive_suffix = " (WASAPI Exclusive)";
        private const string asio_suffix = " (ASIO)";
        private const int burst_count = 5;
        private const double first_hit_delay_ms = 400;
        private const double hit_gap_ms = 1600;
        private const double hit_timeout_ms = 1400;
        private const float heard_rms = 0.002f;
        // 50 ms. A longer file is still sounding at the next arm, and that tail is counted as the new hit.
        private const string click_sample = "tone.wav";

        public override bool AutomaticallyRunFirstStep => false;

        [Resolved]
        private AudioManager audioManager { get; set; } = null!;

        [Resolved]
        private ISampleStore sampleStore { get; set; } = null!;

        private Sample? sample;
        private BasicDropdown<string> deviceDropdown = null!;
        private BasicCheckbox lowLatencyCheckbox = null!;
        private LabeledDropdown bufferDropdown = null!;
        private LabeledDropdown rateDropdown = null!;
        private SpriteText capabilityText = null!;
        private SpriteText statusText = null!;
        private SpriteText loopbackText = null!;
        private SpriteText statsText = null!;
        private BasicScrollContainer resultsScroll = null!;
        private SpriteText resultsText = null!;
        private Box meterFill = null!;
        private AcousticClosedLoopProbe? loopback;
        private readonly List<ScheduledDelegate> pendingHits = new List<ScheduledDelegate>();
        private readonly List<double> hitMs = new List<double>();
        private readonly List<string> resultLines = new List<string>();
        private readonly Dictionary<int, bool> hitHeard = new Dictionary<int, bool>();
        private readonly Dictionary<int, string> bufferLabels = new Dictionary<int, string>();
        private readonly Dictionary<int, string> rateLabels = new Dictionary<int, string>();
        private AudioOutputCapabilities capabilities = AudioOutputCapabilities.None;
        private int fireSeq;
        private int armedId;
        private bool filling;
        private bool applyingDevice;
        private bool applyingDraft;
        private bool allowRealWasSaved;
        private bool savedAllowReal;
        private bool haveSavedOutput;
        private string savedDevice = string.Empty;
        private bool savedLowLatency;
        private int savedFrames;
        private int savedRate;
        private int savedExclusiveMs;
        private int savedAsioBuffer;
        private int savedAsioRate;

        [BackgroundDependencyLoader]
        private void load()
        {
            sample = sampleStore.Get(click_sample);
            savedAllowReal = AudioThread.AllowRealWindowsAudioOutput;
            allowRealWasSaved = true;
            AudioThread.AllowRealWindowsAudioOutput = true;

            Children = new Drawable[]
            {
                new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = new Color4(0.08f, 0.09f, 0.11f, 1f),
                },
                new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.Both,
                    Direction = FillDirection.Vertical,
                    Padding = new MarginPadding(20),
                    Spacing = new Vector2(0, 10),
                    Children = new Drawable[]
                    {
                        new SpriteText
                        {
                            Text = "Audio output settings",
                            Font = FrameworkFont.Condensed.With(size: 24),
                        },
                        new SpriteText
                        {
                            Text = "Buffer, sample rate and low latency apply as soon as they change. Apply runs the current choice again.\nReset clears measurements. Five short hits time the play-to-level crossing. Shared uses loopback. Exclusive and ASIO use the output level.",
                            Font = FrameworkFont.Condensed.With(size: 14),
                            Colour = Color4.LightGray,
                        },
                        deviceDropdown = new BasicDropdown<string>
                        {
                            Width = 720,
                            Depth = -1,
                        },
                        new FillFlowContainer
                        {
                            AutoSizeAxes = Axes.Y,
                            Width = 720,
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(12, 0),
                            Depth = -1,
                            Children = new Drawable[]
                            {
                                lowLatencyCheckbox = new BasicCheckbox
                                {
                                    LabelText = "Low latency",
                                    Margin = new MarginPadding { Top = 8 },
                                },
                                bufferDropdown = new LabeledDropdown(bufferLabels, 280),
                                rateDropdown = new LabeledDropdown(rateLabels, 280),
                            },
                        },
                        new FillFlowContainer
                        {
                            AutoSizeAxes = Axes.Both,
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(8),
                            Children = new Drawable[]
                            {
                                createActionButton("Refresh", refreshAll, 140),
                                createActionButton("Reset", clearMeasurements, 140),
                                createActionButton("Apply", () => applyDraft(false), 140),
                                createActionButton("Measure", measure, 140),
                                createActionButton("Apply and measure", () => applyDraft(true), 220),
                            }
                        },
                        capabilityText = new SpriteText
                        {
                            Font = FrameworkFont.Condensed.With(size: 14),
                            Colour = Color4.LightGray,
                        },
                        statusText = new SpriteText
                        {
                            Font = FrameworkFont.Condensed.With(size: 14),
                        },
                        loopbackText = new SpriteText
                        {
                            Font = FrameworkFont.Condensed.With(size: 14),
                        },
                        new Container
                        {
                            RelativeSizeAxes = Axes.X,
                            Height = 18,
                            Children = new Drawable[]
                            {
                                new Box
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Colour = new Color4(0.16f, 0.17f, 0.2f, 1f),
                                },
                                meterFill = new Box
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Width = 0,
                                    Colour = new Color4(0.25f, 0.75f, 0.4f, 1f),
                                },
                            }
                        },
                        statsText = new SpriteText
                        {
                            Font = FrameworkFont.Condensed.With(size: 16),
                            Text = "hits: 0",
                        },
                        resultsScroll = new BasicScrollContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            Height = 320,
                            Child = resultsText = new SpriteText
                            {
                                Font = FrameworkFont.Condensed.With(size: 14),
                            },
                        },
                    }
                }
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            rememberOutput();
            EzLatencyManager.GLOBAL.PublishOutputLevel = true;
            EzLatencyManager.GLOBAL.OutputLevelDetected += onOutputLevelDetected;
            audioManager.OnWindowsOutputRuntimeChanged += onRuntimeChanged;
            audioManager.AudioDevice.ValueChanged += onAudioDeviceBindableChanged;
            deviceDropdown.Current.ValueChanged += onDeviceDropdownChanged;
            bufferDropdown.Current.ValueChanged += onBufferDraftChanged;
            rateDropdown.Current.ValueChanged += onRateDraftChanged;
            lowLatencyCheckbox.Current.ValueChanged += onLowLatencyDraftChanged;
            refreshDeviceList();
            refreshAll();
        }

        protected override void Update()
        {
            base.Update();

            bool shared = usesLoopback(audioManager.AudioDevice.Value);
            float rms = shared ? loopbackRms() : EzLatencyManager.GLOBAL.OutputLevel;
            meterFill.Width = Math.Clamp((float)Math.Sqrt(Math.Clamp(rms, 0f, 1f)), 0f, 1f);

            if (!shared)
            {
                loopbackText.Text = $"output: curr={rms:0.0000}";
                return;
            }

            if (!OperatingSystem.IsWindows() || loopback == null)
            {
                loopbackText.Text = OperatingSystem.IsWindows() ? "loopback: off" : "loopback: Windows only";
                return;
            }

            loopbackText.Text = loopback.IsRunning
                ? $"loopback: curr={rms:0.0000} peak={loopback.PeakRms:0.0000}"
                : "loopback: off";
        }

        protected override void Dispose(bool isDisposing)
        {
            EzLatencyManager.GLOBAL.OutputLevelDetected -= onOutputLevelDetected;
            EzLatencyManager.GLOBAL.PublishOutputLevel = false;
            audioManager.OnWindowsOutputRuntimeChanged -= onRuntimeChanged;
            audioManager.AudioDevice.ValueChanged -= onAudioDeviceBindableChanged;
            deviceDropdown.Current.ValueChanged -= onDeviceDropdownChanged;
            bufferDropdown.Current.ValueChanged -= onBufferDraftChanged;
            rateDropdown.Current.ValueChanged -= onRateDraftChanged;
            lowLatencyCheckbox.Current.ValueChanged -= onLowLatencyDraftChanged;
            cancelPendingHits();
            stopLoopback();
            EzLatencyManager.GLOBAL.Enabled.Value = false;
            restoreOutput();

            if (allowRealWasSaved)
                AudioThread.AllowRealWindowsAudioOutput = savedAllowReal;

            base.Dispose(isDisposing);
        }

        [Test]
        public void TestControlsShowCurrentOptions()
        {
            AddStep("refresh", refreshAll);
            AddUntilStep("buffer listed", () => bufferDropdown.Items.Any());
            AddUntilStep("sample rate listed", () => rateDropdown.Items.Any());
            AddAssert("capability note is visible", () => !string.IsNullOrEmpty(capabilityText.Text.ToString()));
        }

        private void onRuntimeChanged() => Scheduler.AddOnce(refreshStatus);

        private void onAudioDeviceBindableChanged(ValueChangedEvent<string> _)
        {
            if (applyingDevice)
                return;

            Scheduler.AddOnce(() =>
            {
                applyingDevice = true;
                deviceDropdown.Current.Value = toDropdownItem(audioManager.AudioDevice.Value);
                applyingDevice = false;
                refreshAll();
            });
        }

        private void onDeviceDropdownChanged(ValueChangedEvent<string> change)
        {
            if (filling || applyingDevice || change.NewValue == null)
                return;

            applyingDevice = true;
            audioManager.AudioDevice.Value = fromDropdownItem(change.NewValue);
            applyingDevice = false;
            refreshAll();
        }

        private void refreshDeviceList()
        {
            var items = new List<string> { default_item };
            items.AddRange(audioManager.AudioDeviceNames.Distinct());

            applyingDevice = true;
            deviceDropdown.Items = items;
            string selected = toDropdownItem(audioManager.AudioDevice.Value);

            if (!items.Contains(selected))
                selected = default_item;

            deviceDropdown.Current.Value = selected;
            applyingDevice = false;
        }

        private void refreshAll() =>
            audioManager.RefreshOutputCapabilities(audioManager.AudioDevice.Value, () => Scheduler.AddOnce(fillFromCapabilities));

        private void onBufferDraftChanged(ValueChangedEvent<int> _) => onDraftChanged();

        private void onRateDraftChanged(ValueChangedEvent<int> _) => onDraftChanged();

        private void onLowLatencyDraftChanged(ValueChangedEvent<bool> _) => onDraftChanged();

        private void onDraftChanged()
        {
            if (filling || applyingDraft)
                return;

            applyDraft(false);
        }

        private void onOutputLevelDetected(double roundtripMs)
        {
            if (usesLoopback(audioManager.AudioDevice.Value))
                return;

            Scheduler.Add(() => completeHit(armedId, roundtripMs));
        }

        private void clearMeasurements()
        {
            cancelPendingHits();
            hitMs.Clear();
            resultLines.Clear();
            hitHeard.Clear();
            fireSeq = 0;
            armedId = 0;
            resultsText.Text = string.Empty;
            statsText.Text = "hits: 0";
            EzLatencyManager.GLOBAL.ClearStatistics();
        }

        private void fillFromCapabilities()
        {
            capabilities = audioManager.GetOutputCapabilities();
            int bufferCount = capabilities.Buffers.Count > 0 ? capabilities.Buffers.Count : capabilities.DefaultBuffer.Frames > 0 ? 1 : 0;
            string setBuffer = capabilities.CanSetBuffer ? "buffer can be set" : "buffer is fixed";
            string setRate = capabilities.CanSetSampleRate ? "sample rate can be set" : "sample rate follows the device";
            capabilityText.Text = $"{bufferCount} buffers · {capabilities.SampleRates.Count} sample rates · {setBuffer} · {setRate}";

            filling = true;
            fillDraftLists();
            refreshStatus();
            bindLoopbackToCurrentDevice();
        }

        private void fillDraftLists()
        {
            var buffers = new List<AudioBufferOption>();

            if (capabilities.Buffers.Count > 0)
                buffers.AddRange(capabilities.Buffers);
            else if (capabilities.DefaultBuffer.Frames > 0)
                buffers.Add(capabilities.DefaultBuffer);

            bufferLabels.Clear();

            foreach (var option in buffers)
            {
                if (option.Frames <= 0 || bufferLabels.ContainsKey(option.Frames))
                    continue;

                string mark = option.IsDefault ? " · default" : string.Empty;
                bufferLabels[option.Frames] = $"{option.Frames} frames · {formatMs(option.Milliseconds)} ms{mark}";
            }

            if (bufferLabels.Count == 0)
                bufferLabels[0] = "no listed buffer";

            var rates = capabilities.SampleRates.Where(rate => rate > 0).Distinct().OrderBy(rate => rate).ToList();
            rateLabels.Clear();

            foreach (int rate in rates)
            {
                string mark = rate == capabilities.ActiveSampleRate ? " · current" : string.Empty;
                rateLabels[rate] = $"{rate} Hz{mark}";
            }

            if (rateLabels.Count == 0)
                rateLabels[0] = "no listed rate";

            int previousBuffer = bufferDropdown.Items.Any() ? bufferDropdown.Current.Value : 0;
            int previousRate = rateDropdown.Items.Any() ? rateDropdown.Current.Value : 0;

            filling = true;
            bufferDropdown.Items = bufferLabels.Keys.OrderBy(frames => frames).ToList();
            rateDropdown.Items = rateLabels.Keys.OrderBy(rate => rate).ToList();

            if (bufferDropdown.Items.Contains(previousBuffer) && previousBuffer > 0)
                bufferDropdown.Current.Value = previousBuffer;
            else if (bufferDropdown.Items.Contains(capabilities.DefaultBuffer.Frames))
                bufferDropdown.Current.Value = capabilities.DefaultBuffer.Frames;
            else if (bufferDropdown.Items.Any())
                bufferDropdown.Current.Value = bufferDropdown.Items.First();

            if (rateDropdown.Items.Contains(previousRate) && previousRate > 0)
                rateDropdown.Current.Value = previousRate;
            else if (rateDropdown.Items.Contains(capabilities.ActiveSampleRate))
                rateDropdown.Current.Value = capabilities.ActiveSampleRate;
            else if (rateDropdown.Items.Any())
                rateDropdown.Current.Value = rateDropdown.Items.First();

            filling = false;
        }

        private void applyDraft(bool measureAfter)
        {
            if (applyingDraft)
                return;

            applyingDraft = true;

            try
            {
                applyDraftNow(measureAfter);
            }
            finally
            {
                applyingDraft = false;
            }
        }

        private void applyDraftNow(bool measureAfter)
        {
            int frames = bufferDropdown.Items.Any() ? bufferDropdown.Current.Value : 0;
            int rate = rateDropdown.Items.Any() && capabilities.CanSetSampleRate ? rateDropdown.Current.Value : 0;

            if (frames > 0 && !capabilities.CanSetBuffer)
            {
                appendResult("buffer cannot be changed on this output");

                if (measureAfter)
                    measure();

                return;
            }

            bool applied = audioManager.ApplyOutputSettings(frames, rate, lowLatencyCheckbox.Current.Value);
            appendResult(applied
                ? $"applied  lowLatency={lowLatencyCheckbox.Current.Value}  frames={frames}  rate={(rate > 0 ? rate.ToString() : "unchanged")}"
                : "rejected");

            if (measureAfter && applied)
                Scheduler.AddDelayed(measure, 400);
            else
                refreshStatus();
        }

        private void measure()
        {
            cancelPendingHits();
            reloadSample();
            bindLoopbackToCurrentDevice();
            refreshStatus();

            if (sample == null)
            {
                appendResult("sample missing");
                return;
            }

            bool loopbackCheck = usesLoopback(audioManager.AudioDevice.Value);

            if (loopbackCheck && !loopbackIsRunning())
                appendResult(OperatingSystem.IsWindows() ? "loopback unavailable" : "loopback: Windows only");

            EzLatencyManager.GLOBAL.ClearStatistics();
            EzLatencyManager.GLOBAL.SetAcousticThreshold(heard_rms);
            EzLatencyManager.GLOBAL.Enabled.Value = true;

            if (OperatingSystem.IsWindows())
                disarmLoopback();

            int startId = fireSeq;

            for (int i = 0; i < burst_count; i++)
                pendingHits.Add(Scheduler.AddDelayed(fireOnce, first_hit_delay_ms + i * hit_gap_ms));

            const double done_ms = first_hit_delay_ms + (burst_count - 1) * hit_gap_ms + hit_timeout_ms + 200;
            pendingHits.Add(Scheduler.AddDelayed(() => finishMeasure(startId, loopbackCheck), done_ms));
        }

        private void finishMeasure(int startId, bool loopbackCheck)
        {
            int loopbackHeard = 0;

            for (int id = startId + 1; id <= startId + burst_count; id++)
            {
                if (hitHeard.TryGetValue(id, out bool ok) && ok)
                    loopbackHeard++;
            }

            if (loopbackCheck)
            {
                appendResult(loopbackHeard > 0
                    ? $"loopback heard {loopbackHeard}/{burst_count}"
                    : $"loopback silent {loopbackHeard}/{burst_count}");
            }
            else
            {
                appendResult(loopbackHeard > 0
                    ? $"output heard {loopbackHeard}/{burst_count}"
                    : $"output silent {loopbackHeard}/{burst_count}");
            }

            refreshStats();
        }

        private void fireOnce()
        {
            if (sample == null)
                return;

            int id = ++fireSeq;
            armedId = id;

            if (OperatingSystem.IsWindows())
                armLoopback();

            EzLatencyManager.GLOBAL.SetAcousticThreshold(heard_rms);
            EzLatencyManager.GLOBAL.Enabled.Value = true;
            EzLatencyManager.GLOBAL.RecordInputEvent(id);
            sample.Play();

            pendingHits.Add(Scheduler.AddDelayed(() => completeHit(id, null), hit_timeout_ms));
        }

        private void onLoopbackDetected(double roundtripMs) => Scheduler.Add(() => completeHit(armedId, roundtripMs));

        private void completeHit(int id, double? roundtripMs)
        {
            if (id <= 0)
                return;

            if (roundtripMs is double ms)
            {
                if (hitHeard.TryGetValue(id, out bool heard) && heard)
                    return;

                bool wasTimeout = hitHeard.ContainsKey(id);
                hitHeard[id] = true;
                hitMs.Add(ms);
                string line = $"#{id}  {formatMs(ms)} ms";

                if (wasTimeout)
                    replaceResult($"#{id}  timeout", line);
                else
                    appendResult(line);

                refreshStats();
                return;
            }

            if (!hitHeard.TryAdd(id, false))
                return;

            appendResult($"#{id}  timeout");
            refreshStats();
        }

        private void reloadSample()
        {
            sampleStore.Invalidate(click_sample);
            sample = sampleStore.Get(click_sample);
        }

        private void bindLoopbackToCurrentDevice()
        {
            stopLoopback();

            if (!OperatingSystem.IsWindows())
            {
                loopbackText.Text = "loopback: Windows only";
                return;
            }

            startLoopback();
        }

        [SupportedOSPlatform("windows")]
        private void startLoopback()
        {
            loopback = new AcousticClosedLoopProbe(nowMs, () => { }, (_, outputHardwareTime, _, _) => onLoopbackDetected(outputHardwareTime))
            {
                Threshold = heard_rms
            };

            string selection = audioManager.AudioDevice.Value ?? string.Empty;

            if (!usesLoopback(selection))
            {
                loopback.Dispose();
                loopback = null;
                loopbackText.Text = "loopback: not used for this mode";
                return;
            }

            bool started = loopback.TryStart(tryResolveDriverId(selection));
            loopbackText.Text = started ? "loopback: on" : "loopback: unavailable";

            if (!started)
            {
                loopback.Dispose();
                loopback = null;
            }
        }

        [SupportedOSPlatform("windows")]
        private void armLoopback() => loopback?.Arm(nowMs());

        [SupportedOSPlatform("windows")]
        private void disarmLoopback() => loopback?.Disarm();

        private float loopbackRms() => OperatingSystem.IsWindows() ? loopbackRmsWindows() : 0;

        [SupportedOSPlatform("windows")]
        private float loopbackRmsWindows() => loopback?.CurrentRms ?? 0;

        private bool loopbackIsRunning() => OperatingSystem.IsWindows() && loopbackRunningWindows();

        [SupportedOSPlatform("windows")]
        private bool loopbackRunningWindows() => loopback?.IsRunning == true;

        private void stopLoopback()
        {
            if (OperatingSystem.IsWindows())
                disposeLoopbackWindows();

            loopback = null;
        }

        [SupportedOSPlatform("windows")]
        private void disposeLoopbackWindows() => loopback?.Dispose();

        private void rememberOutput()
        {
            savedDevice = audioManager.AudioDevice.Value ?? string.Empty;
            savedLowLatency = audioManager.OutputLowLatency.Value;
            savedFrames = audioManager.OutputBufferFrames.Value;
            savedRate = audioManager.OutputSampleRate.Value;
            savedExclusiveMs = audioManager.WasapiExclusiveBufferMs.Value;
            savedAsioBuffer = audioManager.AsioBufferSize.Value;
            savedAsioRate = audioManager.SampleRate.Value;
            haveSavedOutput = true;
        }

        private void restoreOutput()
        {
            if (!haveSavedOutput)
                return;

            haveSavedOutput = false;
            applyingDevice = true;
            audioManager.AudioDevice.Value = savedDevice;
            audioManager.OutputLowLatency.Value = savedLowLatency;
            audioManager.OutputBufferFrames.Value = savedFrames;
            audioManager.OutputSampleRate.Value = savedRate;
            audioManager.WasapiExclusiveBufferMs.Value = savedExclusiveMs;
            audioManager.AsioBufferSize.Value = savedAsioBuffer;
            audioManager.SampleRate.Value = savedAsioRate;
            applyingDevice = false;
        }

        private void refreshStatus() => statusText.Text = audioManager.GetOutputDeviceStatusNote();

        private void cancelPendingHits()
        {
            foreach (var hit in pendingHits)
                hit.Cancel();

            pendingHits.Clear();
        }

        private void appendResult(string line)
        {
            resultLines.Add(line);
            showResults();
        }

        private void showResults()
        {
            resultsText.Text = string.Join('\n', resultLines);
            Scheduler.Add(() => resultsScroll.ScrollToEnd(false));
        }

        private void replaceResult(string from, string to)
        {
            int index = resultLines.LastIndexOf(from);

            if (index >= 0)
                resultLines[index] = to;
            else
                resultLines.Add(to);

            showResults();
        }

        private void refreshStats()
        {
            string kind = usesLoopback(audioManager.AudioDevice.Value) ? "loopback" : "output";

            if (hitMs.Count == 0)
            {
                statsText.Text = $"{kind} hits: 0 / {fireSeq}";
                return;
            }

            statsText.Text = $"{kind} hits: {hitMs.Count}/{fireSeq}  avg={formatMs(hitMs.Average())} ms  min={formatMs(hitMs.Min())}  max={formatMs(hitMs.Max())}";
        }

        private static string formatMs(double ms) => ms.ToString("0.0", CultureInfo.InvariantCulture);

        private static double nowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        private static bool usesLoopback(string? selection) =>
            string.IsNullOrEmpty(selection)
            || (!selection.EndsWith(exclusive_suffix, StringComparison.Ordinal)
                && !selection.EndsWith(asio_suffix, StringComparison.Ordinal));

        private static string toDropdownItem(string? selection) =>
            string.IsNullOrEmpty(selection) ? default_item : selection;

        private static string fromDropdownItem(string item) =>
            item == default_item ? string.Empty : item;

        private static string? tryResolveDriverId(string selection)
        {
            string name = selection;

            if (name.EndsWith(exclusive_suffix, StringComparison.Ordinal))
                name = name[..^exclusive_suffix.Length];
            else if (name.EndsWith(asio_suffix, StringComparison.Ordinal))
                name = name[..^asio_suffix.Length];

            if (string.IsNullOrEmpty(name) || name == default_item)
                return null;

            for (int i = 1; i < Bass.DeviceCount; i++)
            {
                if (!Bass.GetDeviceInfo(i, out var info) || !info.IsEnabled)
                    continue;

                if (!string.Equals(info.Name, name, StringComparison.Ordinal))
                    continue;

                return string.IsNullOrEmpty(info.Driver) ? null : info.Driver;
            }

            return null;
        }

        private static BasicButton createActionButton(string text, Action action, float width) => new BasicButton
        {
            Size = new Vector2(width, 36),
            Text = text,
            BackgroundColour = new Color4(0.2f, 0.45f, 0.75f, 1f),
            Action = action,
        };

        private sealed partial class LabeledDropdown : BasicDropdown<int>
        {
            private readonly Dictionary<int, string> labels;

            public LabeledDropdown(Dictionary<int, string> labels, float width)
            {
                this.labels = labels;
                Width = width;
            }

            protected override LocalisableString GenerateItemText(int item) =>
                labels.TryGetValue(item, out string? label) ? label : item.ToString();
        }
    }
}
