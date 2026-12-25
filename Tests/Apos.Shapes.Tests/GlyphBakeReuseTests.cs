using System.Globalization;
using Microsoft.Xna.Framework;
using Xunit;

namespace Apos.Shapes.Tests {
    // What baking a path again and again may and may not share with the bake before it.
    public class GlyphBakeReuseTests {
        private static void Polygon(ShapePath p, params (float X, float Y)[] points) {
            p.MoveTo(new Vector2(points[0].X, points[0].Y));
            for (int i = 1; i < points.Length; i++) p.LineTo(new Vector2(points[i].X, points[i].Y));
            p.Close();
        }

        private static void Arrow(ShapePath p, float tip) {
            Polygon(p, (0, 20), (60, 20), (60, 0), (tip, 40), (60, 80), (60, 60), (0, 60));
        }

        // Rows of slots cut out of a bar. Enough of them crowd a band, and more than that tiles.
        private static void Slots(ShapePath p, int count) {
            Polygon(p, (0, 0), (count * 16 + 8, 0), (count * 16 + 8, 100), (0, 100));
            for (int i = 0; i < count; i++) {
                float x = 8 + i * 16;
                Polygon(p, (x, 20), (x, 80), (x + 6, 80), (x + 6, 20));
            }
        }

        private static ShapePath Make(Action<ShapePath> build) {
            var p = new ShapePath();
            build(p);
            return p;
        }

        private static List<BakedGlyph> Glyphs(ShapePath p) {
            BakedGlyph g = p.Fill()!.Glyph;
            var glyphs = new List<BakedGlyph> { g };
            if (g.Tiles != null) glyphs.AddRange(g.Tiles);
            return glyphs;
        }

        private static (int Count, int At) Header(BakedGlyph g, int header) {
            return ((int)g.BandTexels[header * 4] % 32, (int)g.BandTexels[header * 4 + 1]);
        }

        private static float[] List(BakedGlyph g, int header) {
            (int count, int at) = Header(g, header);
            return Enumerable.Range(at, count).Select(t => g.BandTexels[t * 4]).ToArray();
        }

        // FNV-1a over the numbers, so a whole bake fits in one constant.
        private static ulong Hash(ulong hash, IEnumerable<float> values) {
            foreach (float v in values) {
                foreach (byte b in BitConverter.GetBytes(v)) hash = (hash ^ b) * 1099511628211UL;
            }
            return hash;
        }

        // The constants come from the baker as it was before bands that fit skipped the sorts.
        [Theory]
        [InlineData(6, 10, "eb3ad2fdb8ac5d02")]
        [InlineData(40, 157, "a8633c773437c16b")]
        public void CrowdedBands_KeepTheirSplitAndTheirOrder(int slots, int crowdedBands, string expected) {
            ulong hash = 14695981039346656037UL;
            int crowded = 0;
            foreach (BakedGlyph g in Glyphs(Make(p => Slots(p, slots)))) {
                hash = Hash(hash, g.CurveTexels);
                hash = Hash(hash, new[] { g.Bands, g.Clamped, g.Transform.X, g.Transform.Y, g.Transform.Z, g.Transform.W });
                for (int band = 0; band < g.Bands * 2; band++) {
                    float[] before = List(g, band * 2);
                    float[] after = List(g, band * 2 + 1);
                    if (before.Union(after).Count() <= g.MaxCurves) continue;
                    crowded++;
                    hash = Hash(hash, g.BandTexels.Skip(band * 8).Take(8));
                    hash = Hash(hash, before);
                    hash = Hash(hash, after);
                }
            }

            Assert.Equal(crowdedBands, crowded);
            Assert.Equal(expected, hash.ToString("x16", CultureInfo.InvariantCulture));
        }

        [Fact]
        public void BandThatFits_ListsEveryCurveForBothHalves() {
            BakedGlyph g = Make(p => Arrow(p, 100)).Fill()!.Glyph;

            for (int band = 0; band < g.Bands * 2; band++) {
                Assert.Equal(Header(g, band * 2), Header(g, band * 2 + 1));
            }
        }

        [Fact]
        public void RebuiltPath_BakesWhatANewPathWould() {
            var builds = new List<Action<ShapePath>> {
                p => Arrow(p, 100), p => Arrow(p, 130), p => Slots(p, 6), p => Slots(p, 40), p => Slots(p, 40),
                p => Arrow(p, 90), p => Slots(p, 3), p => Slots(p, 3), p => Arrow(p, 100),
            };
            var path = new ShapePath();
            foreach (Action<ShapePath> build in builds) {
                path.Clear();
                build(path);
                List<BakedGlyph> again = Glyphs(path);
                List<BakedGlyph> fresh = Glyphs(Make(build));

                Assert.Equal(fresh.Count, again.Count);
                for (int i = 0; i < fresh.Count; i++) {
                    Assert.Equal(fresh[i].BandTexels, again[i].BandTexels);
                    Assert.Equal(fresh[i].CurveTexels, again[i].CurveTexels);
                }
            }
        }

        [Fact]
        public void RebuiltPath_BarelyAllocates() {
            var path = new ShapePath();
            void Frame(int i) {
                path.Clear();
                Arrow(path, 100 + i % 7);
                path.Fill();
            }
            for (int i = 0; i < 50; i++) Frame(i);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) Frame(i);
            long perFrame = (GC.GetAllocatedBytesForCurrentThread() - before) / 100;

            Assert.True(perFrame < 1024, $"{perFrame} bytes per rebuild");
        }

        [Fact]
        public void PathChangedBeforeTheFlush_LeavesTheSeatedOneAlone() {
            var table = new GlyphTable();
            var path = Make(p => Arrow(p, 100));
            BakedGlyph first = path.Fill()!.Glyph;
            int firstAt = first.Seat(table);
            (float[] Band, float[] Curve) seated = Blocks(table, firstAt, first.BandTexelCount, first.CurveTexelCount);
            (int band, int curve) = (first.BandTexelCount, first.CurveTexelCount);

            path.Clear();
            Arrow(path, 160);
            BakedGlyph second = path.Fill()!.Glyph;
            int secondAt = second.Seat(table);

            Assert.NotEqual(firstAt, secondAt);
            (float[] Band, float[] Curve) after = Blocks(table, firstAt, band, curve);
            Assert.Equal(seated.Band, after.Band);
            Assert.Equal(seated.Curve, after.Curve);
            Assert.NotEqual(seated.Curve, Blocks(table, secondAt, second.BandTexelCount, second.CurveTexelCount).Curve);
        }

        private static (float[] Band, float[] Curve) Blocks(GlyphTable table, int entry, int band, int curve) {
            return (table.Band.Data.AsSpan(table.BandBase(entry) * 4, band * 4).ToArray(),
                    table.Curve.Data.AsSpan(table.CurveBase(entry) * 4, curve * 4).ToArray());
        }

        [Fact]
        public void PathsBakedOnManyThreads_MatchOneBakedAlone() {
            Action<ShapePath>[] builds = { p => Arrow(p, 100), p => Slots(p, 6), p => Slots(p, 40) };
            float[][] alone = builds.Select(b => Glyphs(Make(b)).SelectMany(g => g.BandTexels).ToArray()).ToArray();

            Parallel.For(0, 200, i => {
                Assert.Equal(alone[i % 3], Glyphs(Make(builds[i % 3])).SelectMany(g => g.BandTexels).ToArray());
            });
        }
    }
}
