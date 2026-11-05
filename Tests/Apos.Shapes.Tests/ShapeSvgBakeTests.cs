using System.Text;
using Xunit;

namespace Apos.Shapes.Tests {
    // How a document's elements are baked, which needs no graphics device. One em is the
    // viewBox height. Each fill is baked in a frame of its own, centered on its box and scaled so
    // its farthest point is one unit out.
    public class ShapeSvgBakeTests {
        private static ShapeSvg Load(string markup) {
            Assert.True(ShapeSvg.TryLoad(markup, out ShapeSvg? svg));
            return svg!;
        }

        private static PathFill Baked(SvgShape shape) => shape.Fill!.Fill()!;

        private static string Rect(int width, int height) =>
            $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {width} {height}"><path d="M0,0H{width}V{height}H0Z" fill="#f00"/></svg>""";

        // One bar with holes cut out of it, so every row crosses far more curves than a band
        // holds when the holes are many.
        private static string Comb(int holes) {
            var path = new StringBuilder("M0,0H600V100H0Z");
            for (int i = 0; i < holes; i++) {
                int x = 12 + i * 15;
                path.Append($"M{x},20V80H{x + 6}V20Z");
            }
            return $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 600 100"><path d="{path}" fill="#f00"/></svg>""";
        }

        [Fact]
        public void Load_PlainElement_IsBakedWhole() {
            ShapeSvg svg = Load(Rect(100, 100));

            SvgShape shape = Assert.Single(svg.Shapes);
            Assert.Null(Baked(shape).Glyph.Tiles);
            Assert.Equal(0, svg.Skipped);
        }

        [Theory]
        [InlineData(300)]
        [InlineData(600)]
        [InlineData(6000)]
        public void Load_WideElement_IsKeptNotDropped(int width) {
            ShapeSvg svg = Load(Rect(width, 100));

            SvgShape shape = Assert.Single(svg.Shapes);
            Assert.True(shape.HasFill);
            Assert.Equal(0, svg.Skipped);
        }

        [Fact]
        public void Load_WideElement_IsBakedAtOneUnitAndDrawnBackUp() {
            // 600 by 100 is six ems wide, so its curves reach 3 ems from its center. They are
            // held at 1 and drawn 3 times larger, which lands them at 3 again.
            ShapeSvg svg = Load(Rect(600, 100));

            PathFill fill = Baked(Assert.Single(svg.Shapes));
            Assert.Equal(3f, fill.Unit, 0.01f);
            Assert.Equal(1f, fill.Glyph.Max.X, 0.01f);
            Assert.Equal(3f, fill.Center.X, 0.01f);
        }

        [Fact]
        public void Load_ElementWiderThanTheReach_StillMeasuresItsFullWidth() {
            ShapeSvg svg = Load(Rect(600, 100));

            Assert.Equal(6f, svg.Max.X - svg.Min.X, 0.01f);
            Assert.Equal(6f, svg.Width / svg.Height, 0.001f);
        }

        [Theory]
        [InlineData("wide")]
        [InlineData("very wide")]
        [InlineData("tall")]
        [InlineData("dense")]
        public void Load_AnyElement_KeepsEveryControlPointInsideWhatTheCurveTextureHolds(string kind) {
            // KNI's GL backends store each curve coordinate as 16 bit fixed point over [-2, 2]
            // ems and clamp anything outside it, which draws the shape wrong.
            string markup = kind switch {
                "wide" => Rect(600, 100),
                "very wide" => Rect(6000, 100),
                "tall" => Rect(100, 600),
                _ => Comb(holes: 39),
            };

            SvgShape shape = Assert.Single(Load(markup).Shapes);

            BakedGlyph whole = Baked(shape).Glyph;
            var glyphs = new List<BakedGlyph> { whole };
            if (whole.Tiles != null) glyphs.AddRange(whole.Tiles);
            foreach (BakedGlyph glyph in glyphs) {
                foreach (float value in glyph.CurveTexels) {
                    Assert.True(GlyphRepack.CurveInRange(value), $"{value} is outside the curve texture's range");
                }
            }
        }

        [Fact]
        public void Load_ElementWhoseCoordinatesOverflow_IsDroppedWithoutBakingNaN() {
            ShapeSvg svg = Load("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100"><path d="M0 0 L-1e38 1e38 L1e38 -1e38 Z"/></svg>""");

            Assert.Equal(1, svg.Skipped);
            Assert.Contains("oversized element", svg.SkippedNames);
            foreach (SvgShape shape in svg.Shapes) {
                Assert.Null(shape.Fill);
            }
        }

        [Fact]
        public void Load_ElementWithFewCurvesPerRow_IsNotTiled() {
            ShapeSvg svg = Load(Comb(holes: 4));

            BakedGlyph whole = Baked(Assert.Single(svg.Shapes)).Glyph;
            Assert.Null(whole.Tiles);
            Assert.Equal(0, whole.Clamped);
        }

        [Fact]
        public void Load_ElementWithMoreCurvesPerRowThanABandHolds_IsCutIntoTilesThatFit() {
            ShapeSvg svg = Load(Comb(holes: 39));

            BakedGlyph whole = Baked(Assert.Single(svg.Shapes)).Glyph;
            Assert.True(whole.Clamped > 0, "the whole element should overflow, or this test proves nothing");
            Assert.NotNull(whole.Tiles);
            Assert.True(whole.Tiles!.Length > 1);
            foreach (BakedGlyph tile in whole.Tiles) {
                Assert.Equal(0, tile.Clamped);
            }
        }

        [Fact]
        public void Load_TiledElement_TilesMeetExactlyAndCoverTheWholeBox() {
            ShapeSvg svg = Load(Comb(holes: 39));
            BakedGlyph whole = Baked(Assert.Single(svg.Shapes)).Glyph;
            BakedGlyph[] tiles = whole.Tiles!;

            Assert.Equal(whole.Min.X, tiles.Min(t => t.Min.X));
            Assert.Equal(whole.Max.X, tiles.Max(t => t.Max.X));
            Assert.Equal(whole.Min.Y, tiles.Min(t => t.Min.Y));
            Assert.Equal(whole.Max.Y, tiles.Max(t => t.Max.Y));

            // A seam is a side another tile starts on, and only that side skips the margin.
            foreach (BakedGlyph tile in tiles) {
                Assert.Equal(tile.Min.X > whole.Min.X, tile.SeamMinX);
                Assert.Equal(tile.Max.X < whole.Max.X, tile.SeamMaxX);
                Assert.Equal(tile.Min.Y > whole.Min.Y, tile.SeamMinY);
                Assert.Equal(tile.Max.Y < whole.Max.Y, tile.SeamMaxY);
            }

            // Every edge shared between tiles is the very same float on both sides.
            foreach (BakedGlyph tile in tiles.Where(t => t.SeamMaxX)) {
                Assert.Contains(tiles, other => other.Min.X == tile.Max.X && other.Min.Y == tile.Min.Y);
            }
        }

        [Fact]
        public void Load_TiledElement_AreaIsTheSameAsTheWhole() {
            // Tiles partition the box, so their areas add up to it.
            ShapeSvg svg = Load(Comb(holes: 39));
            BakedGlyph whole = Baked(Assert.Single(svg.Shapes)).Glyph;

            float wholeArea = (whole.Max.X - whole.Min.X) * (whole.Max.Y - whole.Min.Y);
            float tileArea = whole.Tiles!.Sum(t => (t.Max.X - t.Min.X) * (t.Max.Y - t.Min.Y));

            Assert.Equal(wholeArea, tileArea, wholeArea * 1e-4f);
        }
    }
}
