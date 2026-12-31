// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Extensions;
using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using osu.Framework.Text;

namespace osu.Framework.Tests.Ez
{
    [TestFixture]
    public class OutlineFontTest
    {
        private OutlineFont outlineFont = null!;
        private RawFontVariation? variation;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            outlineFont = new OutlineFont(
                new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), @"Resources"
                ),
                @"Fonts/Roboto/Roboto"
            );
            outlineFont.LoadAsync().WaitSafely();

            variation = outlineFont.DecodeFontVariation(new FontVariation
            {
                NamedInstance = @"Roboto-Regular",
            });
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            outlineFont.Dispose();
        }

        [Test]
        public void TestGetGlyphIndex()
        {
            Assert.NotZero(outlineFont.GetGlyphIndex('A'));
            Assert.Zero(outlineFont.GetGlyphIndex('\ufffe'));
        }

        [Test]
        public void TestGetMetrics()
        {
            uint glyph = outlineFont.GetGlyphIndex('A');
            var metrics = outlineFont.GetMetrics(glyph, variation);

            Assert.NotNull(metrics);
            Assert.AreEqual(metrics!.Character, '\uffff');

            Assert.Null(outlineFont.GetMetrics(int.MaxValue, variation));
        }

        [Test]
        public void TestGlyphStores()
        {
            using (var regular = new OutlineGlyphStore(outlineFont, @"Roboto-Regular"))
            using (var bold = new OutlineGlyphStore(outlineFont, @"Roboto-Bold"))
            {
                var regularA = regular.Get('A');
                var boldA = bold.Get('A');
                Assert.NotNull(regularA);
                Assert.NotNull(boldA);

                Assert.AreNotEqual(regularA, boldA);

                // the same OutlineGlyphStore should return identical
                // metrics for the same character (required as a single
                // OutlineFont can be shared by multiple OutlineGlyphStores)
                var regularA2 = regular.Get('A');
                Assert.NotNull(regularA2);

                Assert.AreEqual(regularA!.Character, regularA2!.Character);
                Assert.AreEqual(regularA.Baseline, regularA2.Baseline);
                Assert.AreEqual(regularA.XOffset, regularA2.XOffset);
                Assert.AreEqual(regularA.YOffset, regularA2.YOffset);
                Assert.AreEqual(regularA.XAdvance, regularA2.XAdvance);
            }
        }

        [Test]
        public void TestGlyphStoreKerningMatchesGlyphIndexLookup()
        {
            using var regular = new OutlineGlyphStore(outlineFont, "Roboto-Regular");
            regular.LoadFontAsync().WaitSafely();

            foreach ((char left, char right) in new[] { ('A', 'V'), ('T', 'o'), ('W', 'A') })
            {
                int expected = outlineFont.GetKerning(outlineFont.GetGlyphIndex(left), outlineFont.GetGlyphIndex(right), variation);

                Assert.AreEqual(expected, regular.GetKerning(left, right), $"First lookup for {left}/{right}.");
                Assert.AreEqual(expected, regular.GetKerning(left, right), $"Cached lookup for {left}/{right}.");
            }
        }

        [Test]
        public void TestKerningQueriedBeforeFontLoadIsNotCached()
        {
            using var font = new OutlineFont(
                new NamespacedResourceStore<byte[]>(
                    new DllResourceStore(typeof(Game).Assembly), @"Resources"
                ),
                @"Fonts/Roboto/Roboto"
            );
            using var regular = new OutlineGlyphStore(font, @"Roboto-Regular");

            Assert.AreEqual(0, regular.GetKerning('A', 'V'));
            Assert.AreEqual(0, regular.KerningCacheEntries);

            regular.LoadFontAsync().WaitSafely();

            int expected = font.GetKerning(font.GetGlyphIndex('A'), font.GetGlyphIndex('V'), font.DecodeFontVariation(new FontVariation
            {
                NamedInstance = @"Roboto-Regular",
            }));

            Assert.AreEqual(expected, regular.GetKerning('A', 'V'));
            Assert.AreEqual(1, regular.KerningCacheEntries);
        }

        [Test]
        public void TestKerningCacheRemainsBoundedAfterHighCardinalityQueries()
        {
            using var regular = new OutlineGlyphStore(outlineFont, @"Roboto-Regular");
            regular.LoadFontAsync().WaitSafely();

            int pairCount = 0;
            const int pair_count_to_attempt = OutlineGlyphStore.DEFAULT_KERNING_CACHE_ENTRY_LIMIT + 1;

            for (int left = 32; left < 32 + 200 && pairCount < pair_count_to_attempt; left++)
            {
                for (int right = 32; right < 32 + 200 && pairCount < pair_count_to_attempt; right++)
                {
                    _ = regular.GetKerning(left, right);
                    pairCount++;
                }
            }

            Assert.That(pairCount, Is.EqualTo(pair_count_to_attempt));
            Assert.That(regular.KerningCacheEntries, Is.EqualTo(OutlineGlyphStore.DEFAULT_KERNING_CACHE_ENTRY_LIMIT));

            const int codepoint_outside_filled_pairs = 0x100;
            int expected = outlineFont.GetKerning(
                outlineFont.GetGlyphIndex(codepoint_outside_filled_pairs),
                outlineFont.GetGlyphIndex(codepoint_outside_filled_pairs),
                variation);
            Assert.That(regular.GetKerning(codepoint_outside_filled_pairs, codepoint_outside_filled_pairs), Is.EqualTo(expected));
            Assert.That(regular.KerningCacheEntries, Is.EqualTo(OutlineGlyphStore.DEFAULT_KERNING_CACHE_ENTRY_LIMIT));
        }

        [Test]
        public void TestDirectCoverageMatchesRgbaAlpha()
        {
            uint glyphIndex = outlineFont.GetGlyphIndex('A');
            using TextureUpload rgba = outlineFont.RasterizeGlyph(glyphIndex, variation)!;
            using GlyphCoverageUpload coverage = outlineFont.RasterizeGlyphCoverage(glyphIndex, variation)!;

            Assert.That(coverage.Width, Is.EqualTo(rgba.Width));
            Assert.That(coverage.Height, Is.EqualTo(rgba.Height));
            Assert.That(coverage.Data.Length, Is.EqualTo(rgba.Data.Length));

            for (int i = 0; i < coverage.Data.Length; i++)
                Assert.That(coverage.Data[i], Is.EqualTo(rgba.Data[i].A), $"Coverage mismatch at pixel {i}.");
        }

        [Test]
        public async Task TestDisposeDuringConcurrentGlyphQueries()
        {
            var resources = new NamespacedResourceStore<byte[]>(new DllResourceStore(typeof(Game).Assembly), @"Resources");
            var font = new OutlineFont(resources, @"Fonts/Roboto/Roboto");

            try
            {
                await font.LoadAsync().ConfigureAwait(false);

                const int worker_count = 4;
                using var workersStarted = new CountdownEvent(worker_count);
                Task[] queries = createConcurrentGlyphQueries(font, variation, workersStarted, worker_count);

                workersStarted.Wait();
                font.Dispose();
                await Task.WhenAll(queries).ConfigureAwait(false);

                Assert.That(await font.GetGlyphIndexAsync('A').ConfigureAwait(false), Is.Zero);
                Assert.That(font.GetAvailableChars(), Is.Empty);
            }
            finally
            {
                font.Dispose();
                resources.Dispose();
            }
        }

        private static Task[] createConcurrentGlyphQueries(OutlineFont font, RawFontVariation? variation, CountdownEvent workersStarted, int workerCount)
        {
            var queries = new Task[workerCount];

            for (int i = 0; i < workerCount; i++)
            {
                queries[i] = Task.Run(() =>
                {
                    uint glyphIndex = font.GetGlyphIndex('A');
                    _ = font.GetMetrics(glyphIndex, variation);
                    workersStarted.Signal();

                    for (int j = 0; j < 256; j++)
                    {
                        glyphIndex = font.GetGlyphIndex('A');

                        if (glyphIndex == 0)
                            break;

                        _ = font.GetMetrics(glyphIndex, variation);
                        using GlyphCoverageUpload? coverage = font.RasterizeGlyphCoverage(glyphIndex, variation);
                    }
                });
            }

            return queries;
        }
    }
}
