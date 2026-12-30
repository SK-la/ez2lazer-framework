// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Graphics.Veldrid;
using Veldrid;

namespace osu.Framework.Tests.Graphics
{
    [TestFixture]
    [NonParallelizable]
    public class VeldridCommandBufferRaceVulkanTest
    {
        private const int worker_count = 8;
        private const int submissions_per_worker = 4096;

        [Test]
        [Explicit("Requires a supported offline Vulkan device.")]
        public void TestConcurrentCommandBufferCompletionAndSubmission()
        {
            var renderer = new VeldridRenderer();
            bool offlineInitialised = false;

            try
            {
                try
                {
                    renderer.InitialiseOffline(16, 16, depth: false, backend: GraphicsBackend.Vulkan, debug: false);
                    offlineInitialised = true;
                }
                catch (Exception exception)
                {
                    Assert.Ignore($"Offline Vulkan device unavailable: {exception.Message}");
                    return;
                }

                GraphicsDevice device = renderer.Device;
                var workers = new Task[worker_count];

                for (int i = 0; i < workers.Length; i++)
                {
                    workers[i] = Task.Run(() =>
                    {
                        using CommandList commandList = device.ResourceFactory.CreateCommandList();

                        for (int submission = 0; submission < submissions_per_worker; submission++)
                        {
                            commandList.Begin();
                            commandList.End();
                            device.SubmitCommands(commandList);
                        }
                    });
                }

                Task.WaitAll(workers);
                device.WaitForIdle();
            }
            finally
            {
                if (offlineInitialised)
                    renderer.DisposeOffline();
            }
        }
    }
}
