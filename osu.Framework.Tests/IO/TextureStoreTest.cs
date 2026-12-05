// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;

namespace osu.Framework.Tests.IO
{
    [TestFixture]
    public class TextureStoreTest
    {
        private TextureLoaderStore fontResourceStore = null!;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            fontResourceStore = new TextureLoaderStore(new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(TextureStoreTest).Assembly), "Resources/Fonts"));
        }

        [Test]
        public void TestLookupStores()
        {
            using (var lookupStore1 = new NamespacedResourceStore<TextureUpload>(fontResourceStore, "Roboto"))
            using (var lookupStore2 = new NamespacedResourceStore<TextureUpload>(fontResourceStore, "RobotoCondensed"))
            using (var textureStore = new TextureStore(new DummyRenderer(), scaleAdjust: 100))
            {
                textureStore.AddTextureSource(lookupStore1);
                textureStore.AddTextureSource(lookupStore2);

                Assert.That(textureStore.GetAvailableResources().Contains("Roboto-Regular_0.png"));
                Assert.That(textureStore.GetStream("Roboto-Regular_0"), Is.Not.Null);

                var normalSheet = textureStore.Get("Roboto-Regular_0");
                Assert.That(normalSheet, Is.Not.Null);
                Assert.That(normalSheet.ScaleAdjust, Is.EqualTo(100));

                Assert.That(textureStore.GetAvailableResources().Contains("RobotoCondensed-Regular_0.png"));
                Assert.That(textureStore.GetStream("RobotoCondensed-Regular_0"), Is.Not.Null);

                var condensedSheet = textureStore.Get("RobotoCondensed-Regular_0");
                Assert.That(condensedSheet, Is.Not.Null);
                Assert.That(condensedSheet.ScaleAdjust, Is.EqualTo(100));
            }
        }

        [Test]
        public void TestNestedTextureStores()
        {
            using (var textureStore = new TextureStore(new DummyRenderer(), new NamespacedResourceStore<TextureUpload>(fontResourceStore, "Roboto"), scaleAdjust: 100))
            using (var nestedTextureStore = new TextureStore(new DummyRenderer(), new NamespacedResourceStore<TextureUpload>(fontResourceStore, "RobotoCondensed"), scaleAdjust: 200))
            {
                textureStore.AddStore(nestedTextureStore);

                Assert.That(textureStore.GetAvailableResources().Contains("Roboto-Regular_0.png"));
                Assert.That(textureStore.GetStream("Roboto-Regular_0"), Is.Not.Null);

                var normalSheet = textureStore.Get("Roboto-Regular_0");
                Assert.That(normalSheet, Is.Not.Null);
                Assert.That(normalSheet.ScaleAdjust, Is.EqualTo(100));

                Assert.That(textureStore.GetAvailableResources().Contains("RobotoCondensed-Regular_0.png"));
                Assert.That(textureStore.GetStream("RobotoCondensed-Regular_0"), Is.Not.Null);

                var condensedSheet = textureStore.Get("RobotoCondensed-Regular_0");
                Assert.That(condensedSheet, Is.Not.Null);
                Assert.That(condensedSheet.ScaleAdjust, Is.EqualTo(200));
            }
        }

        /// <summary>
        /// A store must hand its configured label to the atlas, otherwise overflow logs cannot be attributed.
        /// </summary>
        [Test]
        public void TestAtlasLabelIsPassedToAtlas()
        {
            using (var textureStore = new LabelExposingTextureStore(new DummyRenderer(), "EzResourceStore/Glyph"))
            {
                Assert.That(textureStore.AtlasLabel, Is.EqualTo("EzResourceStore/Glyph"));
            }
        }

        [Test]
        public void TestAtlasLabelDefaultsToStoreTypeName()
        {
            using (var textureStore = new LabelExposingTextureStore(new DummyRenderer(), null))
            {
                Assert.That(textureStore.AtlasLabel, Is.EqualTo(nameof(LabelExposingTextureStore)));
            }
        }

        [Test]
        public void TestClearFailedCacheOnEmptyStore()
        {
            using (var textureStore = new TextureStore(new DummyRenderer()))
            {
                Assert.DoesNotThrow(textureStore.ClearFailedCache);
            }
        }

        [Test]
        public void TestDisposeCallsClearCache()
        {
            var renderer = new DummyRenderer();

            using (var textureStore = new DisposeTrackingTextureStore(renderer, new NamespacedResourceStore<TextureUpload>(fontResourceStore, "Roboto"), scaleAdjust: 100))
            {
                Assert.That(textureStore.Get("Roboto-Regular_0"), Is.Not.Null);
            }

            Assert.That(DisposeTrackingTextureStore.LastInstance!.ClearCacheCalled, Is.True);
        }

        [Test]
        public async Task TestDisposePreventsInFlightTextureLookupFromRepublishing()
        {
            var source = new BlockingTextureUploadStore();
            var textureStore = new TextureStore(new DummyRenderer(), source, useAtlas: false);
            Task<Texture> lookup = Task.Factory.StartNew(
                static state => ((TextureStore)state!).Get("blocked"),
                textureStore,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            try
            {
                await source.LookupStarted.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                textureStore.Dispose();

                Assert.That(await lookup.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), Is.Null);
                Assert.That(textureStore.Get("blocked"), Is.Null);
            }
            finally
            {
                source.ReleaseLookup();
                textureStore.Dispose();
            }
        }

        private sealed class BlockingTextureUploadStore : IResourceStore<TextureUpload>
        {
            private readonly TaskCompletionSource<bool> lookupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> lookupReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task LookupStarted => lookupStarted.Task;

            public TextureUpload Get(string name)
            {
                lookupStarted.TrySetResult(true);
                lookupReleased.Task.GetAwaiter().GetResult();
                return new TextureUpload(new RgbaImage(2, 2));
            }

            public Task<TextureUpload> GetAsync(string name, CancellationToken cancellationToken = default)
                => Task.FromResult(Get(name));

            public Stream GetStream(string name) => null!;

            public IEnumerable<string> GetAvailableResources() => Array.Empty<string>();

            public void ReleaseLookup() => lookupReleased.TrySetResult(true);

            public void Dispose() => ReleaseLookup();
        }

        private class DisposeTrackingTextureStore : TextureStore
        {
            public static DisposeTrackingTextureStore? LastInstance { get; private set; }

            public bool ClearCacheCalled { get; private set; }

            public DisposeTrackingTextureStore(IRenderer renderer, IResourceStore<TextureUpload> store, float scaleAdjust)
                : base(renderer, store, scaleAdjust: scaleAdjust)
            {
                LastInstance = this;
                ClearCacheCalled = false;
            }

            public override void ClearCache(bool disposeAtlas = false)
            {
                ClearCacheCalled = true;
                base.ClearCache(disposeAtlas);
            }
        }

        private class LabelExposingTextureStore : TextureStore
        {
            public LabelExposingTextureStore(IRenderer renderer, string? atlasLabel)
                : base(renderer, null, true, TextureFilteringMode.Linear, false, 2, null, atlasLabel)
            {
            }

            public string AtlasLabel => Atlas.Label;
        }
    }
}
