// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Video;
using osu.Framework.Platform;
using osu.Framework.Statistics;
using osuTK;

namespace osu.Framework.Benchmarks
{
    internal static partial class BenchmarkTextureResampling
    {
        private static readonly TextureResamplingMode[] modes =
        {
            TextureResamplingMode.Linear,
            TextureResamplingMode.Bicubic,
            TextureResamplingMode.Lanczos2,
        };

        public static void Run()
        {
            string work = Path.Combine(Path.GetTempPath(), $"resample-bench-{Guid.NewGuid():N}");
            Directory.CreateDirectory(work);

            string videoPath = Path.Combine(work, "360p.mp4");
            createVideo(videoPath);

            var rows = new List<string>
            {
                "| 算法 | 场景 | 分辨率 | GPU ms p50/p95 | Draw ms p50/p95 | Update ms p50/p95 | 帧分配 p50 (B) | GC0/1/2 | 纹理显存 (B) | PSNR | SSIM |",
                "|---|---|---|---|---|---|---|---|---|---|---|",
            };

            string device = string.Empty;

            foreach (var resolution in new[] { (1280, 720), (1920, 1080), (3840, 2160) })
            {
                foreach (var mode in modes)
                    rows.Add(runScenario(work, videoPath, mode, Scenario.VideoUpscale, resolution.Item1, resolution.Item2, ref device));
            }

            foreach (var mode in modes)
            {
                rows.Add(runScenario(work, videoPath, mode, Scenario.ImageUpscale, 1920, 1080, ref device));
                rows.Add(runScenario(work, videoPath, mode, Scenario.ImageDownscale, 1920, 1080, ref device));
                rows.Add(runScenario(work, videoPath, mode, Scenario.AtlasUi, 1920, 1080, ref device));
                rows.Add(runScenario(work, videoPath, mode, Scenario.BufferedUpscale, 1920, 1080, ref device));
            }

            Console.WriteLine($"Texture resampling benchmark device: {device}");
            Console.WriteLine($"Backend: OffscreenGameHost / Vulkan, CPU rasteriser llvmpipe unless a discrete GPU is present.");
            Console.WriteLine($"Video source: generated 640x360 H.264. Image source: 640x360 pattern upscaled, 2560x1440 pattern downscaled.");
            Console.WriteLine($"Quality reference: CPU Lanczos-2 upsample of the 640x360 source for images; ffmpeg Lanczos upscale of the 360p frame for video.");
            Console.WriteLine();

            foreach (string row in rows)
                Console.WriteLine(row);

            try
            {
                Directory.Delete(work, true);
            }
            catch
            {
            }
        }

        private static string runScenario(string work, string videoPath, TextureResamplingMode mode, Scenario scenario, int width, int height, ref string device)
        {
            int warmup = width >= 3840 ? 12 : 20;
            int sample = width >= 3840 ? 30 : 60;

            using var host = new ResampleBenchmarkHost(width, height, work);
            var game = new ResampleBenchmarkGame(host, mode, scenario, videoPath, warmup, sample);
            host.Run(game);

            device = host.DeviceDescription;

            if (game.Failure != null)
                throw new InvalidOperationException(game.Failure);

            return game.TableRow;
        }

        private static void createVideo(string path)
        {
            var start = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                ArgumentList = { "-y", "-f", "lavfi", "-i", "color=c=0x3366cc:size=640x360:rate=30,drawgrid=w=40:h=40:t=2:c=white,geq=r='X':g='Y':b='128'", "-t", "1", "-c:v", "libx264", "-pix_fmt", "yuv420p", path },
            };

            runFfmpeg(start, $"ffmpeg failed to generate {path}.");

            if (!File.Exists(path))
                throw new InvalidOperationException($"ffmpeg failed to generate {path}.");
        }

        private static void runFfmpeg(ProcessStartInfo start, string failureMessage)
        {
            start.RedirectStandardError = true;
            start.RedirectStandardOutput = false;

            using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg is required for the texture resampling benchmark.");
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{failureMessage} {error}".Trim());
        }

        private enum Scenario
        {
            VideoUpscale,
            ImageUpscale,
            ImageDownscale,
            AtlasUi,
            BufferedUpscale,
        }

        private sealed class ResampleBenchmarkHost : OffscreenGameHost
        {
            public ResampleBenchmarkHost(int width, int height, string storagePath)
                : base("texture-resampling-benchmark", width, height, storagePath)
            {
            }

            public void StartSample(int frames) => StartRecording(frames);

            protected override void DrawFrame()
            {
                Array.Clear(FrameStatistics.COUNTERS);
                base.DrawFrame();
            }
        }

        private sealed partial class ResampleBenchmarkGame : Game
        {
            private readonly ResampleBenchmarkHost host;
            private readonly TextureResamplingMode mode;
            private readonly Scenario scenario;
            private readonly string videoPath;
            private readonly int warmupFrames;
            private readonly int sampleFrames;

            private Video? video;
            private Sprite? sprite;
            private bool measuring;
            private bool finishing;
            private Rgba32[]? captured;

            public string? Failure { get; private set; }

            public string TableRow { get; private set; } = string.Empty;

            public ResampleBenchmarkGame(ResampleBenchmarkHost host, TextureResamplingMode mode, Scenario scenario, string videoPath, int warmupFrames, int sampleFrames)
            {
                this.host = host;
                this.mode = mode;
                this.scenario = scenario;
                this.videoPath = videoPath;
                this.warmupFrames = warmupFrames;
                this.sampleFrames = sampleFrames;
            }

            [BackgroundDependencyLoader]
            private void load(IRenderer renderer, FrameworkConfigManager config)
            {
                config.SetValue(FrameworkSetting.TextureResampling, mode);

                switch (scenario)
                {
                    case Scenario.VideoUpscale:
                        video = new Video(videoPath)
                        {
                            RelativeSizeAxes = Axes.Both,
                            FillMode = FillMode.Stretch,
                            Loop = true,
                        };
                        Add(video);
                        break;

                    case Scenario.ImageUpscale:
                        sprite = createSprite(renderer, createPattern(640, 360));
                        Add(sprite);
                        break;

                    case Scenario.ImageDownscale:
                        sprite = createSprite(renderer, createPattern(2560, 1440));
                        Add(sprite);
                        break;

                    case Scenario.AtlasUi:
                        Add(createAtlasGrid(renderer));
                        break;

                    case Scenario.BufferedUpscale:
                        sprite = createSprite(renderer, createPattern(640, 360));
                        Add(new BufferedContainer
                        {
                            RelativeSizeAxes = Axes.Both,
                            FrameBufferScale = new Vector2(0.5f),
                            Child = sprite,
                        });
                        break;
                }
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                host.FreezeTime = scenario != Scenario.VideoUpscale;
                host.StartSample(warmupFrames);
            }

            protected override void Update()
            {
                base.Update();

                if (Failure != null || finishing)
                    return;

                if (video != null && video.Sprite?.Texture?.Available != true)
                    return;

                if (host.TakeRecording() is not OffscreenFrameRecording recording)
                    return;

                if (!measuring)
                {
                    measuring = true;
                    host.StartSample(sampleFrames);
                    return;
                }

                finishing = true;
                host.CaptureAsync().ContinueWith(task => Schedule(() =>
                {
                    try
                    {
                        using var image = task.GetResultSafely();
                        captured = image.PixelSpan.ToArray();
                        TableRow = formatRow(recording, captured);
                        Exit();
                    }
                    catch (Exception exception)
                    {
                        Failure = exception.Message;
                        Exit();
                    }
                }));
            }

            private string formatRow(OffscreenFrameRecording recording, Rgba32[] pixels)
            {
                double[] update = sorted(recording.UpdateTimes);
                double[] draw = sorted(recording.DrawTimes);
                double[] gpu = sorted(recording.GpuTimes);
                long[] alloc = (long[])recording.AllocatedBytes.Clone();
                Array.Sort(alloc);

                long textureBytes = currentTextureBytes();
                string quality = scenario == Scenario.AtlasUi
                    ? "- | -"
                    : formatQuality(measureQuality(pixels));

                return string.Create(CultureInfo.InvariantCulture,
                    $"| {mode} | {scenarioName()} | {DrawWidth:0}x{DrawHeight:0} | {percentile(gpu, 0.5):F3}/{percentile(gpu, 0.95):F3} | {percentile(draw, 0.5):F3}/{percentile(draw, 0.95):F3} | {percentile(update, 0.5):F3}/{percentile(update, 0.95):F3} | {alloc[alloc.Length / 2]} | {recording.Collections[0]}/{recording.Collections[1]}/{recording.Collections[2]} | {textureBytes} | {quality} |");
            }

            private string scenarioName() => scenario switch
            {
                Scenario.VideoUpscale => "360p 视频全屏放大",
                Scenario.ImageUpscale => "低分背景图放大",
                Scenario.ImageDownscale => "高分图缩小",
                Scenario.AtlasUi => "UI atlas",
                Scenario.BufferedUpscale => "BufferedContainer 0.5x 回贴",
                _ => scenario.ToString(),
            };

            private long currentTextureBytes()
            {
                if (video?.Sprite?.Texture != null)
                    return video.Sprite.Texture.GetByteSize();

                if (sprite?.Texture != null)
                    return sprite.Texture.GetByteSize();

                return 0;
            }

            private static string formatQuality((double psnr, double ssim) quality)
                => string.Create(CultureInfo.InvariantCulture, $"{quality.psnr:F2} | {quality.ssim:F4}");

            private (double psnr, double ssim) measureQuality(Rgba32[] pixels)
            {
                int width = (int)DrawWidth;
                int height = (int)DrawHeight;
                Rgba32[] reference = createReference(width, height);
                return (psnr(pixels, reference), ssim(pixels, reference, width, height));
            }

            private Rgba32[] createReference(int width, int height)
            {
                switch (scenario)
                {
                    case Scenario.ImageUpscale:
                    case Scenario.BufferedUpscale:
                        return upsampleLanczos(patternPixels(640, 360), 640, 360, width, height);

                    case Scenario.ImageDownscale:
                        return downsample(patternPixels(2560, 1440), 2560, 1440, width, height);

                    case Scenario.VideoUpscale:
                        return videoReference(width, height);

                    default:
                        return pixelsCopyFallback(width, height);
                }
            }

            private Rgba32[] videoReference(int width, int height)
            {
                string frame = Path.Combine(Path.GetTempPath(), $"resample-ref-{Guid.NewGuid():N}.rgb");
                var start = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    ArgumentList =
                    {
                        "-y", "-i", videoPath, "-vf", $"scale={width}:{height}:flags=lanczos", "-frames:v", "1",
                        "-f", "rawvideo", "-pix_fmt", "rgba", frame,
                    },
                };

                runFfmpeg(start, $"ffmpeg failed to generate the {width}x{height} video reference.");

                byte[] data = File.ReadAllBytes(frame);
                File.Delete(frame);

                var pixels = new Rgba32[width * height];
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] = new Rgba32(data[i * 4], data[i * 4 + 1], data[i * 4 + 2], data[i * 4 + 3]);

                return pixels;
            }

            private static Sprite createSprite(IRenderer renderer, RgbaImage image)
            {
                var texture = renderer.CreateTexture(image.Width, image.Height, manualMipmaps: false);
                texture.SetData(new TextureUpload(image));

                return new Sprite
                {
                    RelativeSizeAxes = Axes.Both,
                    FillMode = FillMode.Fill,
                    Texture = texture,
                };
            }

            private static Drawable createAtlasGrid(IRenderer renderer)
            {
                var atlas = new TextureAtlas(renderer, 256, 256);
                var flow = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.Both,
                    Padding = new MarginPadding(16),
                };

                for (int i = 0; i < 24; i++)
                {
                    var texture = atlas.Add(32, 32)!;
                    texture.SetData(new TextureUpload(createPattern(32, 32, i)));
                    flow.Add(new Sprite
                    {
                        Size = new Vector2(48),
                        Texture = texture,
                    });
                }

                return flow;
            }

            private static RgbaImage createPattern(int width, int height, int seed = 0)
            {
                var image = new RgbaImage(width, height);
                var pixels = patternPixels(width, height, seed);

                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                        image[x, y] = pixels[y * width + x];
                }

                return image;
            }

            private static Rgba32[] patternPixels(int width, int height, int seed = 0)
            {
                var pixels = new Rgba32[width * height];

                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte r = (byte)((x * 255) / Math.Max(1, width - 1));
                        byte g = (byte)((y * 255) / Math.Max(1, height - 1));
                        byte b = (byte)(((x / 16) + (y / 16) + seed) % 2 == 0 ? 220 : 40);
                        pixels[y * width + x] = new Rgba32(r, g, b, 255);
                    }
                }

                return pixels;
            }

            private static Rgba32[] upsampleLanczos(Rgba32[] source, int sourceWidth, int sourceHeight, int width, int height)
            {
                var dest = new Rgba32[width * height];

                for (int y = 0; y < height; y++)
                {
                    double sy = (y + 0.5) * sourceHeight / height - 0.5;

                    for (int x = 0; x < width; x++)
                    {
                        double sx = (x + 0.5) * sourceWidth / width - 0.5;
                        dest[y * width + x] = sampleLanczos(source, sourceWidth, sourceHeight, sx, sy);
                    }
                }

                return dest;
            }

            private static Rgba32 sampleLanczos(Rgba32[] source, int width, int height, double x, double y)
            {
                int x0 = (int)Math.Floor(x);
                int y0 = (int)Math.Floor(y);
                double r = 0, g = 0, b = 0, a = 0, weightSum = 0;

                for (int j = -1; j <= 2; j++)
                {
                    double wy = lanczos2(y - (y0 + j));
                    int yy = Math.Clamp(y0 + j, 0, height - 1);

                    for (int i = -1; i <= 2; i++)
                    {
                        double weight = wy * lanczos2(x - (x0 + i));
                        int xx = Math.Clamp(x0 + i, 0, width - 1);
                        Rgba32 pixel = source[yy * width + xx];
                        r += pixel.R * weight;
                        g += pixel.G * weight;
                        b += pixel.B * weight;
                        a += pixel.A * weight;
                        weightSum += weight;
                    }
                }

                if (Math.Abs(weightSum) < 1e-8)
                    return source[Math.Clamp((int)Math.Round(y), 0, height - 1) * width + Math.Clamp((int)Math.Round(x), 0, width - 1)];

                return new Rgba32(
                    (byte)Math.Clamp((int)Math.Round(r / weightSum), 0, 255),
                    (byte)Math.Clamp((int)Math.Round(g / weightSum), 0, 255),
                    (byte)Math.Clamp((int)Math.Round(b / weightSum), 0, 255),
                    (byte)Math.Clamp((int)Math.Round(a / weightSum), 0, 255));
            }

            private static double lanczos2(double x)
            {
                double ax = Math.Abs(x);

                if (ax < 1e-8)
                    return 1;

                if (ax >= 2)
                    return 0;

                double pix = Math.PI * ax;
                return Math.Sin(pix) / pix * (Math.Sin(pix * 0.5) / (pix * 0.5));
            }

            private static Rgba32[] downsample(Rgba32[] source, int sourceWidth, int sourceHeight, int width, int height)
            {
                var dest = new Rgba32[width * height];

                for (int y = 0; y < height; y++)
                {
                    int sy = y * sourceHeight / height;

                    for (int x = 0; x < width; x++)
                    {
                        int sx = x * sourceWidth / width;
                        dest[y * width + x] = source[sy * sourceWidth + sx];
                    }
                }

                return dest;
            }

            private static Rgba32[] pixelsCopyFallback(int width, int height) => patternPixels(width, height);

            private static double psnr(Rgba32[] a, Rgba32[] b)
            {
                int count = Math.Min(a.Length, b.Length);
                double mse = 0;

                for (int i = 0; i < count; i++)
                {
                    mse += square(a[i].R - b[i].R) + square(a[i].G - b[i].G) + square(a[i].B - b[i].B);
                }

                mse /= count * 3;

                if (mse <= 1e-12)
                    return 99;

                return 10 * Math.Log10(255 * 255 / mse);
            }

            private static double ssim(Rgba32[] a, Rgba32[] b, int width, int height)
            {
                const double c1 = 6.5025;
                const double c2 = 58.5225;
                int count = Math.Min(a.Length, Math.Min(b.Length, width * height));
                double meanA = 0, meanB = 0;

                for (int i = 0; i < count; i++)
                {
                    meanA += luma(a[i]);
                    meanB += luma(b[i]);
                }

                meanA /= count;
                meanB /= count;

                double varA = 0, varB = 0, cov = 0;

                for (int i = 0; i < count; i++)
                {
                    double da = luma(a[i]) - meanA;
                    double db = luma(b[i]) - meanB;
                    varA += da * da;
                    varB += db * db;
                    cov += da * db;
                }

                varA /= count;
                varB /= count;
                cov /= count;

                return ((2 * meanA * meanB + c1) * (2 * cov + c2)) / ((meanA * meanA + meanB * meanB + c1) * (varA + varB + c2));
            }

            private static double luma(Rgba32 pixel) => 0.2126 * pixel.R + 0.7152 * pixel.G + 0.0722 * pixel.B;

            private static double square(int value) => value * (double)value;

            private static double[] sorted(double[] values)
            {
                double[] result = (double[])values.Clone();
                Array.Sort(result);
                return result;
            }

            private static double percentile(double[] sortedValues, double fraction)
                => sortedValues[Math.Max(0, (int)Math.Ceiling(fraction * sortedValues.Length) - 1)];
        }
    }
}
