// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Graphics.Imaging;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Testing;
using osu.Framework.Text;
using SkiaSharp;

namespace osu.Framework.Tests.IO
{
    [TestFixture]
    public class FontStoreTest
    {
        private ResourceStore<byte[]> fontResourceStore;
        private TemporaryNativeStorage storage;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            storage = new TemporaryNativeStorage("fontstore-test");
            fontResourceStore = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(FontStoreTest).Assembly), "Resources.Fonts.Roboto");
        }

        [Test]
        public void TestNestedScaleAdjust()
        {
            using (var fontStore = new FontStore(new DummyRenderer(), new RawCachingGlyphStore(fontResourceStore, "Roboto-Regular") { CacheStorage = storage }, scaleAdjust: 100))
            using (var nestedFontStore = new FontStore(new DummyRenderer(), new RawCachingGlyphStore(fontResourceStore, "Roboto-Bold") { CacheStorage = storage }, 10))
            {
                fontStore.AddStore(nestedFontStore);

                var normalGlyph = (TexturedCharacterGlyph)fontStore.Get("Roboto-Regular", 'a');
                Assert.That(normalGlyph, Is.Not.Null);

                var boldGlyph = (TexturedCharacterGlyph)fontStore.Get("Roboto-Bold", 'a');
                Assert.That(boldGlyph, Is.Not.Null);

                Assert.That(normalGlyph.Scale, Is.EqualTo(1f / 100));
                Assert.That(boldGlyph.Scale, Is.EqualTo(1f / 10));
            }
        }

        [Test]
        public async Task TestRawCachingCoverageMatchesTextureAlpha()
        {
            using var glyphStore = new RawCachingGlyphStore(fontResourceStore, "Roboto-Regular");
            glyphStore.CacheStorage = storage;
            await glyphStore.LoadFontAsync().ConfigureAwait(false);

            using TextureUpload rgba = await ((IResourceStore<TextureUpload>)glyphStore).GetAsync("Roboto-Regular/A", CancellationToken.None).ConfigureAwait(false);
            using GlyphCoverageUpload coverage = glyphStore.GetCoverage('A')!;

            Assert.That(coverage.Width, Is.EqualTo(rgba.Width));
            Assert.That(coverage.Height, Is.EqualTo(rgba.Height));
            Assert.That(coverage.Data.Length, Is.EqualTo(rgba.Data.Length));

            for (int i = 0; i < coverage.Data.Length; i++)
                Assert.That(coverage.Data[i], Is.EqualTo(rgba.Data[i].A), $"Coverage mismatch at pixel {i}.");
        }

        [Test]
        public async Task TestSystemFontFallbackResolvesHangul()
        {
            using SKTypeface systemFallback = SKFontManager.Default.MatchCharacter("sans-serif", new[] { "ko" }, 0xd55c);

            if (systemFallback == null)
                Assert.Ignore("No installed system font provides the Hangul test character.");

            using var primaryGlyphStore = new RawCachingGlyphStore(fontResourceStore, "Roboto-Regular");
            primaryGlyphStore.CacheStorage = storage;
            await primaryGlyphStore.LoadFontAsync().ConfigureAwait(false);
            Assert.That(primaryGlyphStore.HasGlyph(0xd55c), Is.False);

            using var fonts = new FontStore(new DummyRenderer(), store: null, scaleAdjust: 100, minFilterMode: TextureFilteringMode.Linear);
            fonts.AddTextureSource(primaryGlyphStore);
            fonts.EnableSystemFontFallback();

            ITexturedCharacterGlyph glyph = null;
            ITexturedCharacterGlyph boldGlyph = null;
            ITexturedCharacterGlyph defaultFontGlyph = null;

            for (int attempt = 0; attempt < 100 && (glyph == null || boldGlyph == null || defaultFontGlyph == null); attempt++)
            {
                glyph ??= fonts.GetForSpriteText("Roboto-Regular", 0xd55c, useGlyphTextureArray: false);
                boldGlyph ??= fonts.GetForSpriteText("Roboto-Bold", 0xd55c, useGlyphTextureArray: false);
                defaultFontGlyph ??= fonts.GetForSpriteText(null, 0xd55c, useGlyphTextureArray: false);

                if (glyph == null || boldGlyph == null || defaultFontGlyph == null)
                    await Task.Delay(10).ConfigureAwait(false);
            }

            Assert.That(glyph, Is.Not.Null);
            Assert.That(boldGlyph, Is.Not.Null);
            Assert.That(defaultFontGlyph, Is.Not.Null);
        }

        [TestCase(typeof(FontAwesome.Solid))]
        [TestCase(typeof(FontAwesome.Regular))]
        [TestCase(typeof(FontAwesome.Brands))]
        public async Task TestFontAwesomeGlyphCoverageMatchesIconMappings(Type weight)
        {
            using var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), "Resources");
            using var glyphStore = new GlyphStore(resources, $"Fonts/FontAwesome5/FontAwesome-{weight.Name}");
            await glyphStore.LoadFontAsync().ConfigureAwait(false);

            var properties = weight.GetProperties(BindingFlags.Public | BindingFlags.Static)
                                   .Where(property => property.PropertyType == typeof(IconUsage))
                                   .ToArray();
            Assert.That(properties, Is.Not.Empty);

            string[] unresolved = properties.Where(property => property.GetValue(null) is not IconUsage icon
                                                               || icon.FontName != glyphStore.FontName
                                                               || !glyphStore.HasGlyph(icon.Icon))
                                            .Select(property => property.Name)
                                            .ToArray();

            Assert.That(unresolved, Is.Empty, $"{weight.Name} icons not resolved by the bundled font: {string.Join(", ", unresolved)}");
        }

        [Test]
        public async Task TestBudgetedGlyphPreloadDeduplicatesAndHonoursCancellation()
        {
            using var glyphStore = new RawCachingGlyphStore(fontResourceStore, "Roboto-Regular");
            glyphStore.CacheStorage = storage;
            await glyphStore.LoadFontAsync().ConfigureAwait(false);
            using var fontStore = new FontStore(new DummyRenderer(), glyphStore, scaleAdjust: 100);

            int preloaded = await fontStore.PreloadGlyphsAsync("Roboto-Regular", new[] { (int)'A', 'A', 'B' }, TimeSpan.FromTicks(1)).ConfigureAwait(false);
            Assert.That(preloaded, Is.EqualTo(2));

            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync().ConfigureAwait(false);
            Task preloadTask = fontStore.PreloadGlyphsAsync("Roboto-Regular", new[] { (int)'C' }, TimeSpan.FromMilliseconds(1), cancellation.Token);
            Assert.ThrowsAsync<TaskCanceledException>(async () => await preloadTask.ConfigureAwait(false));
        }

        [Test]
        public async Task TestBudgetedGlyphPreloadSkipsMissingGlyphsAndSupportsRepeatedBatches()
        {
            using var glyphStore = new RawCachingGlyphStore(fontResourceStore, "Roboto-Regular");
            glyphStore.CacheStorage = storage;
            await glyphStore.LoadFontAsync().ConfigureAwait(false);
            using var fontStore = new FontStore(new DummyRenderer(), glyphStore, scaleAdjust: 100);

            int firstBatch = await fontStore.PreloadGlyphsAsync("Roboto-Regular", new[] { 'A', 0x10FFFF, 'B', 'A' }, TimeSpan.FromTicks(1)).ConfigureAwait(false);
            int secondBatch = await fontStore.PreloadGlyphsAsync("Roboto-Regular", new[] { (int)'B', 'A' }, TimeSpan.FromTicks(1)).ConfigureAwait(false);

            Assert.That(firstBatch, Is.EqualTo(2));
            Assert.That(secondBatch, Is.EqualTo(2));
            assertInvalidPreloadDuration(fontStore);
        }

        [Test]
        public Task TestBudgetedGlyphPreloadHonoursCancellationBetweenGlyphs()
        {
            try
            {
                using var cancellation = new CancellationTokenSource();
                var glyphStore = new DelayedGlyphStore(cancellation.Cancel);
                glyphStore.Release();
                using var fontStore = new FontStore(new DummyRenderer(), glyphStore, 100);

                Task<int> preloadTask = fontStore.PreloadGlyphsAsync("Delayed", new[] { (int)'A', 'B' }, TimeSpan.FromTicks(1), cancellation.Token);

                Assert.ThrowsAsync<TaskCanceledException>(async () => await preloadTask.ConfigureAwait(false));
                Assert.That(glyphStore.GlyphMetricFetchCount, Is.EqualTo(1));
                return Task.CompletedTask;
            }
            catch (Exception exception)
            {
                return Task.FromException(exception);
            }
        }

        [Test]
        public void TestGlyphFoundAfterDelayedFontLoad()
        {
            var glyphs = new DelayedGlyphStore();
            using var fontStore = new FontStore(new DummyRenderer(), glyphs, 100);

            Assert.That(fontStore.Get("Delayed", 'A'), Is.Null);

            glyphs.Release();

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            ITexturedCharacterGlyph glyph = null;

            while (DateTime.UtcNow < deadline && glyph == null)
            {
                glyph = fontStore.Get("Delayed", 'A');

                if (glyph == null)
                    Thread.Sleep(10);
            }

            Assert.That(glyph, Is.Not.Null);
        }

        [Test]
        public async Task TestAddingGlyphStoreDuringLookupDoesNotInvalidateEnumeration()
        {
            var blockingStore = new BlockingGlyphStore(blockLookup: true);
            var fontStore = new FontStore(new DummyRenderer(), useAtlas: false, scaleAdjust: 100);
            fontStore.AddTextureSource(blockingStore);

            Task<ITexturedCharacterGlyph> lookup = Task.Factory.StartNew(
                getGlyph,
                new GlyphLookupRequest(fontStore, blockingStore.FontName),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            try
            {
                await blockingStore.LookupStarted.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                fontStore.AddTextureSource(new BlockingGlyphStore(blockLookup: false));
            }
            finally
            {
                blockingStore.ReleaseLookup();

                try
                {
                    await lookup.ConfigureAwait(false);
                }
                finally
                {
                    fontStore.Dispose();
                }
            }
        }

        [Test]
        public void TestRemovingAndReplacingGlyphStoreInvalidatesGlyphAndTextureCaches()
        {
            using var fontStore = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            var original = new FixedGlyphStore("Mutable", advance: 2, textureWidth: 1);
            addAndWaitForLoad(fontStore, original);

            ITexturedCharacterGlyph originalGlyph = fontStore.Get("Mutable", 'A');
            Assert.That(originalGlyph, Is.Not.Null);
            Assert.That(originalGlyph.XAdvance, Is.EqualTo(2));
            Assert.That(originalGlyph.Width, Is.EqualTo(1));

            fontStore.RemoveTextureStore(original);
            original.Dispose();

            // Removing a source must detach the lookup entry without invalidating a glyph still held by a drawable.
            Assert.That(originalGlyph.Width, Is.EqualTo(1));

            var replacement = new FixedGlyphStore("Mutable", advance: 7, textureWidth: 3);
            addAndWaitForLoad(fontStore, replacement);

            ITexturedCharacterGlyph replacementGlyph = fontStore.Get("Mutable", 'A');
            Assert.That(replacementGlyph, Is.Not.Null);
            Assert.That(replacementGlyph.XAdvance, Is.EqualTo(7));
            Assert.That(replacementGlyph.Width, Is.EqualTo(3));
        }

        [Test]
        public void TestUnrelatedGlyphStoreLoadPreservesExistingGlyphCache()
        {
            using var fontStore = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            var stable = new FixedGlyphStore("Stable", advance: 2, textureWidth: 1);
            addAndWaitForLoad(fontStore, stable);

            ITexturedCharacterGlyph cachedGlyph = fontStore.Get("Stable", 'A');
            Assert.That(cachedGlyph, Is.Not.Null);

            addAndWaitForLoad(fontStore, new FixedGlyphStore("Other", advance: 3, textureWidth: 2));

            Assert.That(fontStore.Get("Stable", 'A'), Is.SameAs(cachedGlyph));
        }

        [Test]
        public void TestAnonymousGlyphCacheTracksTheStoreThatProvidedTheGlyph()
        {
            using var fontStore = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            var builtIn = new FixedGlyphStore("BuiltIn", advance: 2, textureWidth: 1);
            addAndWaitForLoad(fontStore, builtIn);

            ITexturedCharacterGlyph builtInGlyph = fontStore.Get(null, 'A');
            Assert.That(builtInGlyph, Is.Not.Null);

            using var nested = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            addAndWaitForLoad(nested, new FixedGlyphStore("System", advance: 6, textureWidth: 3));
            fontStore.AddStore(nested);

            Assert.That(fontStore.Get(null, 'A'), Is.SameAs(builtInGlyph));

            fontStore.RemoveTextureStore(builtIn);
            builtIn.Dispose();

            ITexturedCharacterGlyph fallbackGlyph = fontStore.Get(null, 'A');
            Assert.That(fallbackGlyph, Is.Not.Null);
            Assert.That(fallbackGlyph.XAdvance, Is.EqualTo(6));
            Assert.That(fallbackGlyph.Width, Is.EqualTo(3));
        }

        [Test]
        public void TestUnselectedSystemFontAliasLeavesDefaultGlyphFallbackAvailable()
        {
            using var fontStore = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            addAndWaitForLoad(fontStore, new FixedGlyphStore("BuiltIn", advance: 4, textureWidth: 2));
            using var registration = fontStore.CreateSystemFontRegistration();

            Assert.That(fontStore.Get(registration.Font.FontName, 'A'), Is.Null);
            Assert.That(fontStore.Get(null, 'A')?.XAdvance, Is.EqualTo(4));
        }

        [Test]
        public async Task TestSystemFontRegistrationSelectsInstalledFace()
        {
            IReadOnlyList<string> families = await SystemFontCatalog.GetFontFamiliesAsync().ConfigureAwait(false);

            if (families.Count == 0)
                Assert.Ignore("No system font catalog is available on this test host.");

            string family = families[0];
            IReadOnlyList<string> styles = await SystemFontCatalog.GetFontStylesAsync(family).ConfigureAwait(false);

            if (styles.Count == 0)
                Assert.Ignore($"The system font family '{family}' exposes no styles on this test host.");

            using var fontStore = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            using var registration = fontStore.CreateSystemFontRegistration(size: 21);

            bool selected = await registration.SelectAsync(family, styles[0], preloadCodepoints: new[] { (int)'A' }).ConfigureAwait(false);

            Assert.That(selected, Is.True);
            Assert.That(registration.IsReady, Is.True);
            Assert.That(registration.Font.FontName, Does.StartWith("SystemFont-"));
            Assert.That(registration.Font.Size, Is.EqualTo(21));
            Assert.That(registration.SelectedFamily, Is.EqualTo(family));
            Assert.That(registration.SelectedStyle, Is.EqualTo(styles[0]));
        }

        [Test]
        public void TestDisposingFontStoreDisposesSystemFontRegistrations()
        {
            var fontStore = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            var registration = fontStore.CreateSystemFontRegistration();

            try
            {
                fontStore.Dispose();
                Assert.That(registration.IsReady, Is.False);
            }
            finally
            {
                registration.Dispose();
                fontStore.Dispose();
            }
        }

        [Test]
        public void TestAliasEmptyAndNullLookupsRefreshAfterSourceReplacement()
        {
            using var fontStore = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            var original = new FixedGlyphStore("AliasFont", advance: 2, textureWidth: 1);
            addAndWaitForLoad(fontStore, original);

            Assert.That(fontStore.Get("AliasFont", 'A')?.Width, Is.EqualTo(1));
            Assert.That(fontStore.Get(string.Empty, 'A')?.Width, Is.EqualTo(1));
            Assert.That(fontStore.Get(null, 'A')?.Width, Is.EqualTo(1));

            fontStore.RemoveTextureStore(original);
            original.Dispose();

            var replacement = new FixedGlyphStore("AliasFont", advance: 5, textureWidth: 4);
            addAndWaitForLoad(fontStore, replacement);

            Assert.That(fontStore.Get("AliasFont", 'A')?.Width, Is.EqualTo(4));
            Assert.That(fontStore.Get(string.Empty, 'A')?.Width, Is.EqualTo(4));
            Assert.That(fontStore.Get(null, 'A')?.Width, Is.EqualTo(4));
        }

        [Test]
        public async Task TestRemovingBlockedGlyphStoreFallsBackToReplacement()
        {
            using var fontStore = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            var blocked = new BlockingGlyphStore(blockLookup: true);
            addAndWaitForLoad(fontStore, blocked);

            Task<ITexturedCharacterGlyph> lookup = Task.Factory.StartNew(
                getGlyph,
                new GlyphLookupRequest(fontStore, "Concurrent"),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            try
            {
                await blocked.LookupStarted.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                fontStore.RemoveTextureStore(blocked);

                var replacement = new FixedGlyphStore("Concurrent", advance: 9, textureWidth: 3);
                addAndWaitForLoad(fontStore, replacement);
                blocked.ReleaseLookup();

                ITexturedCharacterGlyph glyph = await lookup.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(glyph, Is.Not.Null);
                Assert.That(glyph.XAdvance, Is.EqualTo(9));
                Assert.That(glyph.Width, Is.EqualTo(3));
            }
            finally
            {
                blocked.ReleaseLookup();
            }
        }

        [Test]
        public void TestNestedFontStoreChangesInvalidateParentCacheAndGeneration()
        {
            using var parent = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            var fallback = new FixedGlyphStore("Nested", advance: 6, textureWidth: 2) { GlyphAvailable = false };
            addAndWaitForLoad(parent, fallback);

            using var nested = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            var nestedGlyphStore = new FixedGlyphStore("Nested", advance: 3, textureWidth: 1);
            addAndWaitForLoad(nested, nestedGlyphStore);
            parent.AddStore(nested);

            ITexturedCharacterGlyph nestedGlyph = parent.Get("Nested", 'A');
            Assert.That(nestedGlyph, Is.Not.Null);
            Assert.That(nestedGlyph.XAdvance, Is.EqualTo(3));

            int generationBeforeNestedLoad = parent.LoadGeneration;
            addAndWaitForLoad(nested, new FixedGlyphStore("Other", advance: 1, textureWidth: 1));
            Assert.That(parent.LoadGeneration, Is.GreaterThan(generationBeforeNestedLoad));

            fallback.GlyphAvailable = true;
            parent.RemoveStore(nested);
            nested.Dispose();

            ITexturedCharacterGlyph fallbackGlyph = parent.Get("Nested", 'A');
            Assert.That(fallbackGlyph, Is.Not.Null);
            Assert.That(fallbackGlyph.XAdvance, Is.EqualTo(6));
            Assert.That(fallbackGlyph.Width, Is.EqualTo(2));
        }

        [Test]
        public void TestRecursiveNestedFontStoreRemovalRefreshesCachedGlyph()
        {
            using var parent = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            using var firstNested = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);
            using var secondNested = new FontStore(new DummyRenderer(), scaleAdjust: 1, useAtlas: false);

            var original = new FixedGlyphStore("Recursive", advance: 3, textureWidth: 1);
            addAndWaitForLoad(secondNested, original);
            firstNested.AddStore(secondNested);
            parent.AddStore(firstNested);

            ITexturedCharacterGlyph originalGlyph = parent.Get("Recursive", 'A');
            Assert.That(originalGlyph?.XAdvance, Is.EqualTo(3));

            secondNested.RemoveTextureStore(original);
            original.Dispose();

            var replacement = new FixedGlyphStore("Recursive", advance: 8, textureWidth: 4);
            addAndWaitForLoad(secondNested, replacement);

            ITexturedCharacterGlyph replacementGlyph = parent.Get("Recursive", 'A');
            Assert.That(replacementGlyph, Is.Not.Null);
            Assert.That(replacementGlyph.XAdvance, Is.EqualTo(8));
            Assert.That(replacementGlyph.Width, Is.EqualTo(4));
        }

        [Test]
        public void TestNoCrashOnMissingResources()
        {
            using (var glyphStore = new RawCachingGlyphStore(fontResourceStore, "DoesntExist"))
            {
                glyphStore.CacheStorage = storage;

                using (var fontStore = new FontStore(new DummyRenderer(), glyphStore, 100))
                {
                    Assert.That(glyphStore.Get('a'), Is.Null);

                    Assert.That(fontStore.Get("DoesntExist", 'a'), Is.Null);
                    Assert.That(fontStore.Get("OtherAttempt", 'a'), Is.Null);
                }
            }
        }

        [OneTimeTearDown]
        public void TearDown()
        {
            storage.Dispose();
        }

        private static void assertInvalidPreloadDuration(FontStore fontStore)
        {
            try
            {
                fontStore.PreloadGlyphsAsync("Roboto-Regular", Array.Empty<int>(), TimeSpan.Zero);
            }
            catch (ArgumentOutOfRangeException)
            {
                return;
            }

            Assert.Fail("A zero batch duration should be rejected.");
        }

        private static void addAndWaitForLoad(FontStore fontStore, IGlyphStore glyphStore)
        {
            int generationBeforeAdd = fontStore.LoadGeneration;
            fontStore.AddTextureSource((IResourceStore<TextureUpload>)glyphStore);

            Assert.That(SpinWait.SpinUntil(() => fontStore.LoadGeneration >= generationBeforeAdd + 3, TimeSpan.FromSeconds(5)), Is.True);
        }

        private sealed class FixedGlyphStore : IGlyphStore, IResourceStore<TextureUpload>
        {
            private readonly float advance;
            private readonly int textureWidth;
            private bool isDisposed;

            public string FontName { get; }

            public float? Baseline => 0;

            public bool GlyphAvailable { get; set; } = true;

            public FixedGlyphStore(string fontName, float advance, int textureWidth)
            {
                FontName = fontName;
                this.advance = advance;
                this.textureWidth = textureWidth;
            }

            public Task LoadFontAsync() => Task.CompletedTask;

            public bool HasGlyph(char c) => HasGlyph((int)c);

            public bool HasGlyph(int codepoint) => !isDisposed && GlyphAvailable && codepoint == 'A';

            public CharacterGlyph Get(char character) => Get((int)character);

            public CharacterGlyph Get(int codepoint)
                => HasGlyph(codepoint) ? new CharacterGlyph(codepoint, 0, 0, advance, 0, this) : null;

            public int GetKerning(char left, char right) => 0;

            public int GetKerning(int leftCodepoint, int rightCodepoint) => 0;

            CharacterGlyph IResourceStore<CharacterGlyph>.Get(string name)
                => name == "A" ? Get('A') : null;

            Task<CharacterGlyph> IResourceStore<CharacterGlyph>.GetAsync(string name, CancellationToken cancellationToken)
                => Task.FromResult(((IResourceStore<CharacterGlyph>)this).Get(name));

            TextureUpload IResourceStore<TextureUpload>.Get(string name)
                => !isDisposed && name.StartsWith($"{FontName}/", StringComparison.Ordinal)
                    ? new TextureUpload(new RgbaImage(textureWidth, 1))
                    : null;

            Task<TextureUpload> IResourceStore<TextureUpload>.GetAsync(string name, CancellationToken cancellationToken)
                => Task.FromResult(((IResourceStore<TextureUpload>)this).Get(name));

            public Stream GetStream(string name) => null;

            public IEnumerable<string> GetAvailableResources() => Array.Empty<string>();

            public void Dispose() => isDisposed = true;
        }

        private sealed class DelayedGlyphStore : IGlyphStore, IResourceStore<TextureUpload>
        {
            private readonly TaskCompletionSource<bool> loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Action onGlyphRetrieved;

            public int GlyphMetricFetchCount { get; private set; }

            public DelayedGlyphStore(Action onGlyphRetrieved = null)
            {
                this.onGlyphRetrieved = onGlyphRetrieved;
            }

            public string FontName => "Delayed";

            public float? Baseline => 0;

            public void Release() => loaded.TrySetResult(true);

            public Task LoadFontAsync() => loaded.Task;

            public bool HasGlyph(char c) => HasGlyph((int)c);

            public bool HasGlyph(int codepoint) => loaded.Task.IsCompletedSuccessfully && codepoint is 'A' or 'B';

            public CharacterGlyph Get(char character) => Get((int)character);

            public CharacterGlyph Get(int codepoint)
            {
                if (!HasGlyph(codepoint))
                    return null;

                GlyphMetricFetchCount++;
                onGlyphRetrieved?.Invoke();
                return new CharacterGlyph(codepoint, 0, 0, 1, 0, this);
            }

            public int GetKerning(char left, char right) => 0;

            public int GetKerning(int leftCodepoint, int rightCodepoint) => 0;

            private TextureUpload getTexture(string name) => loaded.Task.IsCompletedSuccessfully && name is "Delayed/A" or "Delayed/B"
                ? new TextureUpload(new RgbaImage(1, 1))
                : null;

            TextureUpload IResourceStore<TextureUpload>.Get(string name) => getTexture(name);

            Task<TextureUpload> IResourceStore<TextureUpload>.GetAsync(string name, CancellationToken cancellationToken) => Task.FromResult(getTexture(name));

            CharacterGlyph IResourceStore<CharacterGlyph>.Get(string name) => name == "A" ? Get('A') : null;

            Task<CharacterGlyph> IResourceStore<CharacterGlyph>.GetAsync(string name, CancellationToken cancellationToken) =>
                Task.FromResult(((IResourceStore<CharacterGlyph>)this).Get(name));

            public Stream GetStream(string name) => null;

            public IEnumerable<string> GetAvailableResources() => Array.Empty<string>();

            public void Dispose()
            {
            }
        }

        private sealed class BlockingGlyphStore : IGlyphStore, IResourceStore<TextureUpload>
        {
            private readonly bool blockLookup;
            private readonly TaskCompletionSource<bool> lookupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> lookupReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task LookupStarted => lookupStarted.Task;

            public string FontName => "Concurrent";

            public float? Baseline => 0;

            public BlockingGlyphStore(bool blockLookup)
            {
                this.blockLookup = blockLookup;
            }

            public Task LoadFontAsync() => Task.CompletedTask;

            public bool HasGlyph(char c) => HasGlyph((int)c);

            public bool HasGlyph(int codepoint)
            {
                if (!blockLookup)
                    return false;

                lookupStarted.TrySetResult(true);
                lookupReleased.Task.GetAwaiter().GetResult();

                return false;
            }

            public CharacterGlyph Get(char character) => null;

            public CharacterGlyph Get(int codepoint) => null;

            public int GetKerning(char left, char right) => 0;

            public int GetKerning(int leftCodepoint, int rightCodepoint) => 0;

            Task<CharacterGlyph> IResourceStore<CharacterGlyph>.GetAsync(string name, CancellationToken cancellationToken)
                => Task.FromResult<CharacterGlyph>(null);

            CharacterGlyph IResourceStore<CharacterGlyph>.Get(string name) => null;

            public TextureUpload Get(string name) => null;

            public Task<TextureUpload> GetAsync(string name, CancellationToken cancellationToken = default)
                => Task.FromResult<TextureUpload>(null);

            public Stream GetStream(string name) => null;

            public IEnumerable<string> GetAvailableResources() => [];

            public void ReleaseLookup() => lookupReleased.TrySetResult(true);

            public void Dispose() => ReleaseLookup();
        }

        private sealed class GlyphLookupRequest
        {
            private readonly FontStore fontStore;
            private readonly string fontName;

            public GlyphLookupRequest(FontStore fontStore, string fontName)
            {
                this.fontStore = fontStore;
                this.fontName = fontName;
            }

            public ITexturedCharacterGlyph GetGlyph() => fontStore.Get(fontName, 'A');
        }

        private static ITexturedCharacterGlyph getGlyph(object state) => ((GlyphLookupRequest)state).GetGlyph();
    }
}
