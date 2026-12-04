// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using osu.Framework.IO.Stores;
using osu.Framework.Testing;

namespace osu.Framework.Benchmarks
{
    internal static partial class BenchmarkSpriteTextRunner
    {
        private const int storage_hot_minimum_pair_count = 4;
        private const int storage_hot_maximum_pair_count = 30;
        private static readonly JsonSerializerOptions storage_hot_json_options = new JsonSerializerOptions { WriteIndented = true };

        public static void RunGlyphStorageHotComparison(string[] args)
        {
            if (args.Length is < 1 or > 2
                || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int requestedPairs)
                || requestedPairs < storage_hot_minimum_pair_count
                || requestedPairs > storage_hot_maximum_pair_count
                || requestedPairs % 2 != 0
                || (args.Length == 2 && args[1] is not ("scroll" or "reflow" or "pair-low" or "pair-high" or "multipage")))
            {
                throw new ArgumentException(
                    $"Usage: --sprite-text-storage-ab <even pairs: {storage_hot_minimum_pair_count}..{storage_hot_maximum_pair_count}> [scroll|reflow|pair-low|pair-high|multipage]");
            }

            string workload = args.Length == 2 ? args[1] : "scroll";
            string warmScenario = workload switch
            {
                "reflow" => "Warm layout rebuild",
                "pair-low" => "Warm layout rebuild pair-low",
                "pair-high" => "Warm layout rebuild pair-high",
                _ => "Warm scroll",
            };
            int warmSampleFrameCount = workload == "multipage" ? multipage_sample_frames : sample_frames;
            int defaultScalarCount = default_roboto_titles.SelectMany(title => title.EnumerateRunes())
                                                          .Select(rune => rune.Value)
                                                          .Distinct()
                                                          .Count();

            if (defaultScalarCount != 80)
                throw new InvalidOperationException($"The fixed Roboto scroll corpus changed: expected 80 scalars, got {defaultScalarCount}.");

            using var resources = new ResourceStore<byte[]>(new NamespacedResourceStore<byte[]>(
                new DllResourceStore(typeof(Game).Assembly), "Resources"));
            byte[] fontBytes = resources.Get("Fonts/Roboto/Roboto.ttf")
                               ?? throw new InvalidOperationException("The embedded variable Roboto TTF was not found.");
            int scalarCount = workload switch
            {
                "pair-low" or "pair-high" => pair_alphabet_length,
                "multipage" => multipage_glyph_count,
                _ => defaultScalarCount,
            };
            int storeCount = workload == "multipage" ? multipage_store_count : 1;
            string workloadDefinition = workload switch
            {
                "pair-low" => "95-character ASCII alphabet; 18,050-character repeated low-cardinality adjacent-pair rebuild text",
                "pair-high" => "95-character ASCII alphabet; 18,050-character exhaustive ordered-pair rebuild text",
                "multipage" => "16 OutlineGlyphStore instances, 94 unique ASCII scalars per store, 1,504 glyph entries",
                "reflow" => "80 unique ASCII scalars split into 27 three-character strings; one row alternates text order",
                _ => "80 unique ASCII scalars split into 27 three-character strings",
            };

            string resultDirectory = Path.Combine(Environment.CurrentDirectory, "BenchmarkDotNet.Artifacts", "issue57-hot-glyph-storage-ab");
            Directory.CreateDirectory(resultDirectory);
            string storageName = $"issue57-hot-glyph-storage-ab-{workload}-{Guid.NewGuid():N}";

            using var storage = new TemporaryNativeStorage(storageName);
            string sharedStoragePath = storage.GetFullPath(string.Empty);

            Console.WriteLine(FormattableString.Invariant(
                $"Hot glyph-storage A/B fixture: embedded variable Roboto-Regular TTF, {fontBytes.Length:N0} B; corpus={workloadDefinition}; unique scalars={scalarCount}; stores={storeCount}; preload=none; workload={workload}; warm sample={warmSampleFrameCount} frames; {requestedPairs} balanced randomized fresh-process pairs; shader cache warmed for both modes; Legacy auto-mip RGBA atlas vs R8 array without mipmaps."));

            HotScenarioPair legacyWarmup = runHotStorageChild("Legacy", workload, sharedStoragePath,
                Path.Combine(resultDirectory, $"prewarm-legacy-{workload}-{Guid.NewGuid():N}"));
            string targetDevice = legacyWarmup.Warm.DeviceDescription;
            HotScenarioPair r8Warmup = runHotStorageChild("R8GlyphArray", workload, sharedStoragePath,
                Path.Combine(resultDirectory, $"prewarm-r8-{workload}-{Guid.NewGuid():N}"));
            validateHotScenarioPair(legacyWarmup, "Legacy", warmScenario, targetDevice);
            validateHotScenarioPair(r8Warmup, "R8GlyphArray", warmScenario, targetDevice);

            var random = new Random(0x57B17);
            var legacyFirst = new bool[requestedPairs];

            for (int pair = 0; pair < requestedPairs / 2; pair++)
                legacyFirst[pair] = true;

            for (int pair = requestedPairs / 2; pair < requestedPairs; pair++)
                legacyFirst[pair] = false;

            for (int pair = requestedPairs - 1; pair > 0; pair--)
            {
                int swapWith = random.Next(pair + 1);
                (legacyFirst[pair], legacyFirst[swapWith]) = (legacyFirst[swapWith], legacyFirst[pair]);
            }

            var legacySamples = new HotScenarioPair[requestedPairs];
            var r8Samples = new HotScenarioPair[requestedPairs];

            for (int pair = 0; pair < requestedPairs; pair++)
            {
                bool runLegacyFirst = legacyFirst[pair];
                string firstMode = runLegacyFirst ? "Legacy" : "R8GlyphArray";
                string secondMode = runLegacyFirst ? "R8GlyphArray" : "Legacy";
                string pairName = $"pair-{pair + 1:D2}-{workload}-{Guid.NewGuid():N}";
                HotScenarioPair first = runHotStorageChild(firstMode, workload, sharedStoragePath,
                    Path.Combine(resultDirectory, $"{pairName}-{firstMode.ToLowerInvariant()}"));
                HotScenarioPair second = runHotStorageChild(secondMode, workload, sharedStoragePath,
                    Path.Combine(resultDirectory, $"{pairName}-{secondMode.ToLowerInvariant()}"));
                validateHotScenarioPair(first, firstMode, warmScenario, targetDevice);
                validateHotScenarioPair(second, secondMode, warmScenario, targetDevice);

                legacySamples[pair] = runLegacyFirst ? first : second;
                r8Samples[pair] = runLegacyFirst ? second : first;

                double legacyWarmP50 = hotPercentile(getFrameTimes(legacySamples[pair].Warm), 0.50);
                double r8WarmP50 = hotPercentile(getFrameTimes(r8Samples[pair].Warm), 0.50);
                Console.WriteLine(FormattableString.Invariant(
                    $"Pair {pair + 1}/{requestedPairs} ({(runLegacyFirst ? "legacy-first" : "r8-first")}): first-use frame p50={hotPercentile(getFrameTimes(legacySamples[pair].FirstUse), 0.50):F3}/{hotPercentile(getFrameTimes(r8Samples[pair].FirstUse), 0.50):F3} ms; {warmScenario} frame p50={legacyWarmP50:F3}/{r8WarmP50:F3} ms; allocation/frame p50={hotPercentile(legacySamples[pair].Warm.AllocatedBytes.Select(value => (double)value).ToArray(), 0.50):N0}/{hotPercentile(r8Samples[pair].Warm.AllocatedBytes.Select(value => (double)value).ToArray(), 0.50):N0} B."));
            }

            Console.WriteLine($"Target device: {targetDevice}; workload={workload}; mode order Legacy-first in {legacyFirst.Count(first => first)}/{requestedPairs} pairs.");
            reportHotMode("Legacy", legacySamples, warmScenario);
            reportHotMode("R8GlyphArray", r8Samples, warmScenario);
            reportPairedHotDelta("First-use", legacySamples.Select(sample => sample.FirstUse).ToArray(), r8Samples.Select(sample => sample.FirstUse).ToArray());
            reportPairedHotDelta(warmScenario, legacySamples.Select(sample => sample.Warm).ToArray(), r8Samples.Select(sample => sample.Warm).ToArray());

            var result = new GlyphStorageHotComparisonResults(
                DateTimeOffset.UtcNow,
                "embedded variable Roboto-Regular TTF",
                fontBytes.Length,
                scalarCount,
                storeCount,
                row_count,
                workload,
                workloadDefinition,
                requestedPairs,
                warmSampleFrameCount,
                targetDevice,
                "Preload none; fresh process per sample; both shader paths prewarmed; shared temporary shader-cache storage; per-frame OffscreenGameHost GPU wait; seeded balanced random mode order; Legacy atlas auto-mips and R8 array no-mips.",
                legacyFirst,
                legacySamples,
                r8Samples);
            string resultPath = Path.Combine(resultDirectory, $"embedded-roboto-{workload}-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.json");
            File.WriteAllText(resultPath, JsonSerializer.Serialize(result, storage_hot_json_options));
            Console.WriteLine($"Raw paired frame samples saved to {resultPath}.");
        }

        private static HotScenarioPair runHotStorageChild(string mode, string workload, string sharedStoragePath, string resultStem)
        {
            string processPath = Environment.ProcessPath
                                 ?? throw new InvalidOperationException("The current benchmark process path could not be determined.");
            var startInfo = new ProcessStartInfo
            {
                FileName = processPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);

            startInfo.ArgumentList.Add("--sprite-text-roboto");
            startInfo.ArgumentList.Add("outline");
            startInfo.ArgumentList.Add("none");

            if (workload != "scroll")
                startInfo.ArgumentList.Add(workload);

            startInfo.Environment["EZ2LAZER_BENCHMARK_GLYPH_RENDERING_MODE"] = mode;
            startInfo.Environment["EZ2LAZER_BENCHMARK_RAW_RESULTS_PATH"] = resultStem;
            startInfo.Environment["EZ2LAZER_BENCHMARK_SHADER_CACHE_PATH"] = sharedStoragePath;
            startInfo.Environment.Remove("EZ2LAZER_GLYPH_TEXTURE_ARRAY");

            using var process = new Process { StartInfo = startInfo };
            var output = new ConcurrentQueue<string>();
            var errors = new ConcurrentQueue<string>();
            process.OutputDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data != null)
                    output.Enqueue(eventArgs.Data);
            };
            process.ErrorDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data != null)
                    errors.Enqueue(eventArgs.Data);
            };

            if (!process.Start())
                throw new InvalidOperationException($"Failed to start the {mode} {workload} benchmark child.");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(300)).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"The {mode} {workload} benchmark child did not exit within 300 seconds.");
            }

            process.WaitForExit();

            File.WriteAllLines($"{resultStem}.stdout.txt", output);
            File.WriteAllLines($"{resultStem}.stderr.txt", errors);

            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"{mode} {workload} benchmark child exited with code {process.ExitCode}.{Environment.NewLine}{string.Join(Environment.NewLine, errors)}{Environment.NewLine}{string.Join(Environment.NewLine, output)}");

            string firstUsePath = $"{resultStem}.first-use.json";
            string warmPath =
                $"{resultStem}.{sanitizeScenario(workload == "reflow" ? "Warm layout rebuild" : workload.StartsWith("pair-", StringComparison.Ordinal) ? $"Warm layout rebuild {workload}" : "Warm scroll")}.json";
            var firstUse = JsonSerializer.Deserialize<SpriteTextHotScenarioSample>(File.ReadAllText(firstUsePath))
                           ?? throw new InvalidOperationException($"The {mode} child did not produce its first-use raw sample.");
            var warm = JsonSerializer.Deserialize<SpriteTextHotScenarioSample>(File.ReadAllText(warmPath))
                       ?? throw new InvalidOperationException($"The {mode} child did not produce its warm raw sample.");

            return new HotScenarioPair(firstUse, warm);
        }

        private static void validateHotScenarioPair(HotScenarioPair pair, string mode, string warmScenario, string expectedDevice)
        {
            foreach (SpriteTextHotScenarioSample sample in new[] { pair.FirstUse, pair.Warm })
            {
                if (sample.RequestedGlyphRenderingMode != mode)
                    throw new InvalidOperationException($"Requested {mode}, but the raw sample reports {sample.RequestedGlyphRenderingMode}.");

                if (sample.DeviceDescription != expectedDevice)
                    throw new InvalidOperationException($"Expected device '{expectedDevice}', but the raw sample ran on '{sample.DeviceDescription}'.");

                bool expectedArray = mode == "R8GlyphArray";

                if (sample.UsesGlyphTextureArray != expectedArray)
                    throw new InvalidOperationException($"Requested {mode}, but the renderer used glyph array={sample.UsesGlyphTextureArray}.");

                if (sample.FrameCount == 0 || sample.UpdateTimes.Length != sample.FrameCount
                                           || sample.DrawTimes.Length != sample.FrameCount || sample.GpuTimes.Length != sample.FrameCount
                                           || sample.AllocatedBytes.Length != sample.FrameCount)
                {
                    throw new InvalidOperationException($"The {mode} {sample.Scenario} raw sample is incomplete.");
                }
            }

            if (pair.Warm.Scenario != warmScenario)
                throw new InvalidOperationException($"Expected {warmScenario}, received {pair.Warm.Scenario}.");

            if (pair.FirstUse.Scenario != "First-use")
                throw new InvalidOperationException($"Expected First-use, received {pair.FirstUse.Scenario}.");
        }

        private static void reportHotMode(string mode, HotScenarioPair[] samples, string warmScenario)
        {
            double[] faceReadyTimes = samples.Select(sample => sample.FirstUse.FontFaceReadyMilliseconds)
                                             .Where(milliseconds => milliseconds.HasValue)
                                             .Select(milliseconds => milliseconds!.Value)
                                             .ToArray();
            Console.WriteLine($"{mode} font-face-ready observed in {faceReadyTimes.Length}/{samples.Length} first-use samples.");

            if (faceReadyTimes.Length > 0)
                reportStartupPercentiles($"{mode} font face ready after Host.Run", faceReadyTimes, "ms");

            reportHotScenario($"{mode} / First-use", samples.Select(sample => sample.FirstUse).ToArray());
            reportHotScenario($"{mode} / {warmScenario}", samples.Select(sample => sample.Warm).ToArray());
        }

        private static void reportHotScenario(string label, SpriteTextHotScenarioSample[] samples)
        {
            double[] frameTimes = samples.SelectMany(getFrameTimes).ToArray();
            reportStartupPercentiles($"{label} total frame ms", frameTimes, "ms");
            reportStartupPercentiles($"{label} update ms", samples.SelectMany(sample => sample.UpdateTimes).ToArray(), "ms");
            reportStartupPercentiles($"{label} draw-submit ms", samples.SelectMany(sample => sample.DrawTimes).ToArray(), "ms");
            reportStartupPercentiles($"{label} GPU-wait ms", samples.SelectMany(sample => sample.GpuTimes).ToArray(), "ms");
            reportStartupPercentiles($"{label} managed allocation/frame", samples.SelectMany(sample => sample.AllocatedBytes).Select(value => (double)value).ToArray(), "B");
            reportStartupPercentiles($"{label} managed heap sample-boundary delta",
                samples.Select(sample => (double)(sample.ManagedHeapAtSampleEndBytes - sample.ManagedHeapAtSampleStartBytes)).ToArray(), "B");
            reportStartupPercentiles($"{label} process working-set sample-boundary delta",
                samples.Select(sample => (double)(sample.WorkingSetAtSampleEndBytes - sample.WorkingSetAtSampleStartBytes)).ToArray(), "B");
            reportStartupPercentiles($"{label} texture uploads/frame", samples.SelectMany(sample => sample.UploadRegions).Select(value => (double)value).ToArray(), "regions");
            reportStartupPercentiles($"{label} texture upload pixels/frame", samples.SelectMany(sample => sample.UploadPixels).Select(value => (double)value).ToArray(), "pixels");
            reportHotCounter(label, samples, "DrawCalls");
            reportHotCounter(label, samples, "TextureBinds");
            reportHotCounter(label, samples, "ShaderBinds");
            reportStartupPercentiles($"{label} texture-bind flushes/frame", samples.SelectMany(sample => sample.TextureBindFlushes).Select(value => (double)value).ToArray(), "flushes");
            reportStartupPercentiles($"{label} tracked RGBA texture payload peak", samples.Select(sample => (double)sample.PeakRgbaTextureBytes).ToArray(), "B");
            reportStartupPercentiles($"{label} tracked glyph-array payload peak", samples.Select(sample => (double)sample.PeakGlyphArrayTextureBytes).ToArray(), "B");
            reportStartupPercentiles($"{label} Gen0 collections/sample", samples.Select(sample => (double)sample.Collections[0]).ToArray(), "collections");
            reportStartupPercentiles($"{label} Gen1 collections/sample", samples.Select(sample => (double)sample.Collections[1]).ToArray(), "collections");
            reportStartupPercentiles($"{label} Gen2 collections/sample", samples.Select(sample => (double)sample.Collections[2]).ToArray(), "collections");
        }

        private static void reportHotCounter(string label, SpriteTextHotScenarioSample[] samples, string counterName)
        {
            double[] values = samples.SelectMany(sample =>
            {
                int index = Array.IndexOf(sample.CounterNames, counterName);

                if (index < 0)
                    throw new InvalidOperationException($"The raw sample does not contain the {counterName} counter.");

                return sample.Counters[index].Select(value => (double)value);
            }).ToArray();
            reportStartupPercentiles($"{label} {counterName}/frame", values, "count");
        }

        private static void reportPairedHotDelta(string scenario, SpriteTextHotScenarioSample[] legacy, SpriteTextHotScenarioSample[] r8)
        {
            double[] faceReadyDeltas = r8.Select((sample, index) =>
                                             (R8: sample.FontFaceReadyMilliseconds, Legacy: legacy[index].FontFaceReadyMilliseconds))
                                         .Where(pair => pair.R8.HasValue && pair.Legacy.HasValue)
                                         .Select(pair => pair.R8!.Value - pair.Legacy!.Value)
                                         .ToArray();

            if (faceReadyDeltas.Length > 0)
                reportStartupPercentiles($"Paired {scenario} face-ready-time delta, R8 minus Legacy", faceReadyDeltas, "ms");

            reportPairedRunPercentileDelta(scenario, "total frame time", legacy, r8, getFrameTimes, "ms");
            reportPairedRunPercentileDelta(scenario, "update time", legacy, r8, sample => (double[])sample.UpdateTimes.Clone(), "ms");
            reportPairedRunPercentileDelta(scenario, "draw-submit time", legacy, r8, sample => (double[])sample.DrawTimes.Clone(), "ms");
            reportPairedRunPercentileDelta(scenario, "GPU wait", legacy, r8, sample => (double[])sample.GpuTimes.Clone(), "ms");
            reportPairedRunPercentileDelta(scenario, "managed allocation", legacy, r8,
                sample => sample.AllocatedBytes.Select(value => (double)value).ToArray(), "B");
            reportPairedRunPercentileDelta(scenario, "upload regions", legacy, r8,
                sample => sample.UploadRegions.Select(value => (double)value).ToArray(), "regions");
            reportPairedRunPercentileDelta(scenario, "upload pixels", legacy, r8,
                sample => sample.UploadPixels.Select(value => (double)value).ToArray(), "pixels");
            reportPairedRunPercentileDelta(scenario, "draw calls", legacy, r8, sample => getCounterSamples(sample, "DrawCalls"), "calls");
            reportPairedRunPercentileDelta(scenario, "texture binds", legacy, r8, sample => getCounterSamples(sample, "TextureBinds"), "binds");
            reportPairedRunPercentileDelta(scenario, "shader binds", legacy, r8, sample => getCounterSamples(sample, "ShaderBinds"), "binds");

            reportStartupPercentiles($"Paired {scenario} tracked RGBA texture payload delta, R8 minus Legacy",
                r8.Select((sample, index) => (double)(sample.PeakRgbaTextureBytes - legacy[index].PeakRgbaTextureBytes)).ToArray(), "B");
            reportStartupPercentiles($"Paired {scenario} tracked glyph-array payload delta, R8 minus Legacy",
                r8.Select((sample, index) => (double)(sample.PeakGlyphArrayTextureBytes - legacy[index].PeakGlyphArrayTextureBytes)).ToArray(), "B");
            reportStartupPercentiles($"Paired {scenario} managed heap boundary delta, R8 minus Legacy",
                r8.Select((sample, index) => (double)((sample.ManagedHeapAtSampleEndBytes - sample.ManagedHeapAtSampleStartBytes)
                                                      - (legacy[index].ManagedHeapAtSampleEndBytes - legacy[index].ManagedHeapAtSampleStartBytes))).ToArray(), "B");
            reportStartupPercentiles($"Paired {scenario} process working-set boundary delta, R8 minus Legacy",
                r8.Select((sample, index) => (double)((sample.WorkingSetAtSampleEndBytes - sample.WorkingSetAtSampleStartBytes)
                                                      - (legacy[index].WorkingSetAtSampleEndBytes - legacy[index].WorkingSetAtSampleStartBytes))).ToArray(), "B");
        }

        private static void reportPairedRunPercentileDelta(string scenario,
                                                           string metric,
                                                           SpriteTextHotScenarioSample[] legacy,
                                                           SpriteTextHotScenarioSample[] r8,
                                                           Func<SpriteTextHotScenarioSample, double[]> selector,
                                                           string unit)
        {
            var p50Deltas = new double[legacy.Length];
            var p95Deltas = new double[legacy.Length];
            var p99Deltas = new double[legacy.Length];

            for (int pair = 0; pair < legacy.Length; pair++)
            {
                double[] legacyValues = selector(legacy[pair]);
                double[] r8Values = selector(r8[pair]);
                Array.Sort(legacyValues);
                Array.Sort(r8Values);
                p50Deltas[pair] = percentile(r8Values, 0.50) - percentile(legacyValues, 0.50);
                p95Deltas[pair] = percentile(r8Values, 0.95) - percentile(legacyValues, 0.95);
                p99Deltas[pair] = percentile(r8Values, 0.99) - percentile(legacyValues, 0.99);
            }

            reportStartupPercentiles($"Paired {scenario} per-process {metric} p50 delta, R8 minus Legacy", p50Deltas, unit);
            reportStartupPercentiles($"Paired {scenario} per-process {metric} p95 delta, R8 minus Legacy", p95Deltas, unit);
            reportStartupPercentiles($"Paired {scenario} per-process {metric} p99 delta, R8 minus Legacy", p99Deltas, unit);
        }

        private static double[] getCounterSamples(SpriteTextHotScenarioSample sample, string counterName)
        {
            int index = Array.IndexOf(sample.CounterNames, counterName);

            if (index < 0)
                throw new InvalidOperationException($"The raw sample does not contain the {counterName} counter.");

            return sample.Counters[index].Select(value => (double)value).ToArray();
        }

        private static double[] getFrameTimes(SpriteTextHotScenarioSample sample)
            => Enumerable.Range(0, sample.FrameCount)
                         .Select(frame => sample.UpdateTimes[frame] + sample.DrawTimes[frame] + sample.GpuTimes[frame])
                         .ToArray();

        private static double hotPercentile(double[] samples, double fraction)
        {
            Array.Sort(samples);
            return samples[(int)Math.Ceiling(fraction * samples.Length) - 1];
        }

        private static string sanitizeScenario(string scenario)
            => new string(scenario.ToLowerInvariant().Select(character => char.IsLetterOrDigit(character) ? character : '-').ToArray());

        private sealed record HotScenarioPair(SpriteTextHotScenarioSample FirstUse, SpriteTextHotScenarioSample Warm);

        private sealed record SpriteTextHotScenarioSample(
            string Scenario,
            string RequestedGlyphRenderingMode,
            bool UsesGlyphTextureArray,
            string DeviceDescription,
            int FrameCount,
            double[] UpdateTimes,
            double[] DrawTimes,
            double[] GpuTimes,
            long[] AllocatedBytes,
            string[] CounterNames,
            long[][] Counters,
            int[] TextureBindFlushes,
            int[] UploadRegions,
            int[] UploadPixels,
            int[] Collections,
            double? FontFaceReadyMilliseconds,
            int? FontFaceReadySampleFrame,
            long ManagedHeapAtSampleStartBytes,
            long ManagedHeapAtSampleEndBytes,
            long WorkingSetAtSampleStartBytes,
            long WorkingSetAtSampleEndBytes,
            long PeakRgbaTextureBytes,
            long PeakGlyphArrayTextureBytes);

        private sealed record GlyphStorageHotComparisonResults(
            DateTimeOffset CreatedAtUtc,
            string FontFixture,
            int FontByteCount,
            int UniqueScalarCount,
            int StoreCount,
            int TextDrawableCount,
            string Workload,
            string WorkloadDefinition,
            int PairCount,
            int WarmSampleFrameCount,
            string DeviceDescription,
            string CacheAndProcessState,
            bool[] LegacyFirst,
            HotScenarioPair[] LegacySamples,
            HotScenarioPair[] R8Samples);
    }
}
