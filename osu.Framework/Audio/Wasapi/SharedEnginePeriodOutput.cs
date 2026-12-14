// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using osu.Framework.Logging;

namespace osu.Framework.Audio.Wasapi
{
    /// <summary>
    /// Shared-mode output at one engine period reported by IAudioClient3.
    /// The period is passed through; a declined period fails the start instead of being replaced.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class SharedEnginePeriodOutput : IDisposable
    {
        private readonly object sync = new object();
        private AudioClient? client;
        private EventWaitHandle? frameEvent;
        private Thread? thread;
        private volatile bool running;

        public int LatencyMilliseconds { get; private set; }
        public int BufferFrames { get; private set; }

        public bool TryStart(MMDevice device, IWaveProvider provider, WaveFormat mixFormat, uint periodFrames)
        {
            Stop();

            AudioClient? opened = null;

            try
            {
                opened = device.CreateAudioClient();
                opened.InitializeSharedAudioStream(AudioClientStreamFlags.EventCallback, periodFrames, mixFormat, Guid.Empty);

                var wait = new EventWaitHandle(false, EventResetMode.AutoReset);
                opened.SetEventHandle(wait.SafeWaitHandle.DangerousGetHandle());

                long streamLatency = opened.StreamLatency;
                LatencyMilliseconds = streamLatency > 0
                    ? Math.Max(1, (int)(streamLatency / 10_000))
                    : Math.Max(1, (int)Math.Round(periodFrames * 1000.0 / mixFormat.SampleRate));
                BufferFrames = (int)periodFrames;

                lock (sync)
                {
                    client = opened;
                    frameEvent = wait;
                    running = true;
                    opened = null;
                    thread = new Thread(() => renderLoop(provider, mixFormat.BlockAlign))
                    {
                        IsBackground = true,
                        Name = "wasapi-shared-period",
                    };
                    thread.Start();
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Log($"Shared engine period {periodFrames} failed to start: {ex.Message}", name: "audio", level: LogLevel.Important);
                opened?.Dispose();
                Stop();
                return false;
            }
        }

        public void Stop()
        {
            Thread? joined;

            lock (sync)
            {
                running = false;
                frameEvent?.Set();
                joined = thread;
                thread = null;
            }

            if (joined != null && joined != Thread.CurrentThread)
                joined.Join();

            lock (sync)
            {
                disposeClient();
                frameEvent?.Dispose();
                frameEvent = null;
            }
        }

        public void Dispose() => Stop();

        private void renderLoop(IWaveProvider provider, int bytesPerFrame)
        {
            IntPtr mmcss = IntPtr.Zero;
            AudioClient? audio = client;
            EventWaitHandle? wait = frameEvent;

            try
            {
                if (audio == null || wait == null)
                    return;

                uint taskIndex = 0;
                mmcss = AvSetMmThreadCharacteristics(AudioOutputDefaults.DEFAULT_NAUDIO_MMCSS_TASK, ref taskIndex);

                var render = audio.AudioRenderClient;
                int bufferFrames = audio.BufferSize;
                int latencyMs = Math.Max(1, LatencyMilliseconds);

                if (fill(render, provider, bufferFrames, bytesPerFrame))
                    return;

                audio.Start();

                while (running)
                {
                    wait.WaitOne(3 * latencyMs);

                    if (!running)
                        break;

                    int available = bufferFrames - audio.CurrentPadding;

                    if (available > 10)
                        fill(render, provider, available, bytesPerFrame);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Shared engine period render failed: {ex.Message}", name: "audio", level: LogLevel.Error);
            }
            finally
            {
                try
                {
                    audio?.Stop();
                }
                catch
                {
                }

                try
                {
                    audio?.Reset();
                }
                catch
                {
                }

                if (mmcss != IntPtr.Zero)
                    AvRevertMmThreadCharacteristics(mmcss);
            }
        }

        private static bool fill(AudioRenderClient render, IWaveProvider provider, int frameCount, int bytesPerFrame)
        {
            int byteCount = frameCount * bytesPerFrame;
            byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);

            try
            {
                rented.AsSpan(0, byteCount).Clear();
                int read = provider.Read(rented.AsSpan(0, byteCount));
                IntPtr buffer = render.GetBuffer(frameCount);

                try
                {
                    Marshal.Copy(rented, 0, buffer, byteCount);
                    render.ReleaseBuffer(frameCount, read <= 0 ? AudioClientBufferFlags.Silent : AudioClientBufferFlags.None);
                }
                catch
                {
                    try
                    {
                        render.ReleaseBuffer(0, AudioClientBufferFlags.None);
                    }
                    catch
                    {
                    }

                    throw;
                }

                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private void disposeClient()
        {
            try
            {
                client?.Dispose();
            }
            catch
            {
            }

            client = null;
        }

        [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);

        [DllImport("avrt.dll")]
        private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
    }
}
