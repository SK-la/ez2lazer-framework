// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Platform;
using osu.Framework.Statistics;
using osu.Framework.Testing;
using osuTK.Graphics;

namespace osu.Framework.Benchmarks
{
    internal static partial class BenchmarkAtmosphereEffects
    {
        private const int warmup_frames = 60;
        private const int sample_frames = 240;
        private const int viewport_width = 1280;
        private const int viewport_height = 720;

        private static readonly (string Name, AtmosphereEffect Effect)[] scenarios =
        {
            ("No atmosphere", AtmosphereEffect.None),
            ("Rising particles", AtmosphereEffect.RisingParticles),
            ("Fireflies", AtmosphereEffect.Fireflies),
            ("Rain on water", AtmosphereEffect.RainOnWater),
        };

        public static void Run()
        {
            using var storage = new TemporaryNativeStorage($"atmosphere-effects-{Guid.NewGuid():N}");
            using var host = new AtmosphereBenchmarkHost(storage.GetFullPath(string.Empty));
            host.Run(new AtmosphereBenchmarkGame(host));
        }

        private sealed class AtmosphereBenchmarkHost : OffscreenGameHost
        {
            public AtmosphereBenchmarkHost(string storagePath)
                : base("atmosphere-effects-benchmark", viewport_width, viewport_height, storagePath)
            {
            }

            public void StartSample(int frames) => StartRecording(frames);

            protected override void DrawFrame()
            {
                Array.Clear(FrameStatistics.COUNTERS);
                base.DrawFrame();
            }

            public void Report(string name, OffscreenFrameRecording recording)
            {
                double[] update = sorted(recording.UpdateTimes);
                double[] draw = sorted(recording.DrawTimes);
                double[] gpu = sorted(recording.GpuTimes);
                double[] total = new double[recording.Frames];

                for (int i = 0; i < recording.Frames; i++)
                    total[i] = recording.UpdateTimes[i] + recording.DrawTimes[i] + recording.GpuTimes[i];

                Array.Sort(total);
                int drawCallsIndex = Array.IndexOf(recording.CounterNames, nameof(StatisticsCounterType.DrawCalls));
                double averageDrawCalls = recording.Counters[drawCallsIndex].Average();

                Console.WriteLine(FormattableString.Invariant(
                    $"{name} update p50/p95/p99 {percentile(update, 0.5):F3}/{percentile(update, 0.95):F3}/{percentile(update, 0.99):F3} ms."));
                Console.WriteLine(FormattableString.Invariant(
                    $"{name} CPU draw-submit p50/p95/p99 {percentile(draw, 0.5):F3}/{percentile(draw, 0.95):F3}/{percentile(draw, 0.99):F3} ms."));
                Console.WriteLine(FormattableString.Invariant(
                    $"{name} GPU wait p50/p95/p99 {percentile(gpu, 0.5):F3}/{percentile(gpu, 0.95):F3}/{percentile(gpu, 0.99):F3} ms."));
                Console.WriteLine(FormattableString.Invariant(
                    $"{name} total frame p50/p95/p99 {percentile(total, 0.5):F3}/{percentile(total, 0.95):F3}/{percentile(total, 0.99):F3} ms; draw calls/frame {averageDrawCalls:F2}."));
            }

            private static double[] sorted(double[] values)
            {
                double[] result = (double[])values.Clone();
                Array.Sort(result);
                return result;
            }

            private static double percentile(double[] sortedValues, double fraction)
                => sortedValues[(int)Math.Ceiling(fraction * sortedValues.Length) - 1];
        }

        private sealed partial class AtmosphereBenchmarkGame : Game
        {
            private readonly AtmosphereBenchmarkHost host;
            private AtmosphereEffectContainer atmosphere = null!;
            private int scenarioIndex = -1;
            private bool measuring;

            public AtmosphereBenchmarkGame(AtmosphereBenchmarkHost host)
            {
                this.host = host;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                Add(atmosphere = new AtmosphereEffectContainer
                {
                    RelativeSizeAxes = Axes.Both,
                    PreviewTime = 5,
                    Child = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = ColourInfo.GradientVertical(new Color4(0.02f, 0.1f, 0.16f, 1), new Color4(0.08f, 0.35f, 0.42f, 1)),
                    },
                });
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                Console.WriteLine($"Atmosphere GPU benchmark: {host.DeviceDescription}, {viewport_width}x{viewport_height}, {sample_frames} measured frames per scenario.");
                beginScenario();
            }

            protected override void Update()
            {
                base.Update();

                if (host.TakeRecording() is not OffscreenFrameRecording recording)
                    return;

                if (!measuring)
                {
                    measuring = true;
                    host.StartSample(sample_frames);
                    return;
                }

                host.Report(scenarios[scenarioIndex].Name, recording);
                beginScenario();
            }

            private void beginScenario()
            {
                scenarioIndex++;

                if (scenarioIndex >= scenarios.Length)
                {
                    host.Exit();
                    return;
                }

                atmosphere.Effect = scenarios[scenarioIndex].Effect;

                switch (atmosphere.Effect)
                {
                    case AtmosphereEffect.RisingParticles:
                        atmosphere.RisingParticles = RisingParticlesSettings.Default with
                        {
                            Density = 1,
                            SwayAmplitude = 32,
                            MinSize = 3,
                            MaxSize = 10,
                            BreathingAmplitude = 1,
                        };
                        break;
                    case AtmosphereEffect.Fireflies:
                        atmosphere.Fireflies = FirefliesSettings.Default with
                        {
                            Density = 1,
                            MovementRadius = 32,
                            MinSize = 3,
                            MaxSize = 10,
                            BreathingAmplitude = 1,
                        };
                        break;
                    case AtmosphereEffect.RainOnWater:
                        atmosphere.RainOnWater = new RainOnWaterSettings(Density: 1, RippleSize: 80, RefractionStrength: 1);
                        break;
                }

                measuring = false;
                host.StartSample(warmup_frames);
            }
        }
    }
}
