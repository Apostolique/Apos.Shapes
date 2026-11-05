using Microsoft.Xna.Framework;
using MonoGame.Extended;
using Xunit;

namespace Apos.Shapes.Tests {
    // What a path holds and bakes into, which needs no graphics device.
    public class ShapePathTests {
        private static ShapePath Circle(float r) {
            var p = new ShapePath();
            p.MoveTo(new Vector2(0, -r));
            p.ArcTo(new Vector2(r), 0f, false, true, new Vector2(0, r));
            p.ArcTo(new Vector2(r), 0f, false, true, new Vector2(0, -r));
            p.Close();
            return p;
        }

        private static ShapePath Box(float x, float y, float w, float h) {
            var p = new ShapePath();
            p.MoveTo(new Vector2(x, y));
            p.LineTo(new Vector2(x + w, y));
            p.LineTo(new Vector2(x + w, y + h));
            p.LineTo(new Vector2(x, y + h));
            p.Close();
            return p;
        }

        [Fact]
        public void Empty_HasNothingToFillOrStroke() {
            var p = new ShapePath();

            Assert.True(p.IsEmpty);
            Assert.Equal(RectangleF.Empty, p.Bounds);
            Assert.Null(p.Fill());
            Assert.Empty(p.Lines().Lines);
        }

        [Fact]
        public void MoveToWithNothingAfterIt_IsNotAnOutline() {
            var p = Box(0, 0, 10, 10);
            p.MoveTo(new Vector2(50, 50));
            p.MoveTo(new Vector2(60, 60));
            p.Finish();

            Assert.Equal(1, p.OutlineCount);
            Assert.Equal(new RectangleF(0, 0, 10, 10), p.Bounds);
        }

        [Fact]
        public void Bounds_FollowTheCurvesNotTheControlPoints() {
            RectangleF b = Circle(10f).Bounds;

            Assert.Equal(-10f, b.X, 0.01f);
            Assert.Equal(-10f, b.Y, 0.01f);
            Assert.Equal(20f, b.Width, 0.01f);
            Assert.Equal(20f, b.Height, 0.01f);
        }

        [Fact]
        public void Arc_StaysOnTheCircleWithinTheTolerance() {
            var p = new ShapePath(0.01f);
            p.MoveTo(new Vector2(0, -100));
            p.ArcTo(new Vector2(100), 0f, false, true, new Vector2(0, 100));

            var points = new List<Vector2>();
            p.Flatten(0, points, 0.01f);
            foreach (Vector2 v in points) {
                Assert.Equal(100f, v.Length(), 0.05f);
            }
        }

        [Fact]
        public void Close_ReturnsToWhereTheOutlineStarted() {
            var p = new ShapePath();
            p.MoveTo(new Vector2(3, 4));
            p.LineTo(new Vector2(10, 4));
            p.LineTo(new Vector2(10, 10));
            p.Close();

            Assert.Equal(new Vector2(3, 4), p.Current);
            Assert.True(p.IsClosed(0));
        }

        [Fact]
        public void Fill_IsBakedOnceUntilThePathChanges() {
            ShapePath p = Box(0, 0, 10, 10);

            PathFill? first = p.Fill();
            Assert.NotNull(first);
            Assert.Same(first, p.Fill());

            p.LineTo(new Vector2(20, 20));
            Assert.NotSame(first, p.Fill());
        }

        [Fact]
        public void Fill_IsCenteredOnTheBoxWithItsFarthestPointOneUnitOut() {
            PathFill f = Box(100, 20, 600, 100).Fill()!;

            Assert.Equal(new Vector2(400, 70), f.Center);
            Assert.Equal(300f, f.Unit);
            Assert.Equal(1f, f.Glyph.Max.X, 0.01f);
            Assert.Equal(-1f, f.Glyph.Min.X, 0.01f);
        }

        [Theory]
        [InlineData(1f, 1f)]
        [InlineData(6000f, 1f)]
        [InlineData(1f, 6000f)]
        [InlineData(1e-4f, 1e-4f)]
        [InlineData(1e6f, 3f)]
        public void Fill_KeepsEveryControlPointInsideWhatTheCurveTextureHolds(float w, float h) {
            BakedGlyph g = Box(-w, -h, w * 2f, h * 2f).Fill()!.Glyph;

            var glyphs = new List<BakedGlyph> { g };
            if (g.Tiles != null) glyphs.AddRange(g.Tiles);
            foreach (BakedGlyph glyph in glyphs) {
                foreach (float value in glyph.CurveTexels) {
                    Assert.True(GlyphRepack.CurveInRange(value), $"{value} is outside the curve texture's range");
                }
            }
        }

        [Fact]
        public void Fill_OfALineWithNoArea_IsNothing() {
            var p = new ShapePath();
            p.MoveTo(new Vector2(0, 0));
            p.LineTo(new Vector2(0, 50));

            Assert.Null(p.Fill());
        }

        [Fact]
        public void Transform_MovesEveryPoint() {
            ShapePath p = Box(0, 0, 10, 20);
            p.Transform(Matrix.CreateScale(2f) * Matrix.CreateTranslation(5f, 7f, 0f));

            Assert.Equal(new RectangleF(5, 7, 20, 40), p.Bounds);
            Assert.Equal(new Vector2(5, 7), p.Current);
        }

        [Fact]
        public void Transform_SkewIsExact() {
            ShapePath p = Box(0, 0, 10, 10);
            var skew = new Matrix(1f, 0f, 0f, 0f, 1f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f);
            p.Transform(skew);

            Assert.Equal(new RectangleF(0, 0, 20, 10), p.Bounds);
        }

        [Fact]
        public void Clone_CanBeChangedOnItsOwn() {
            ShapePath p = Box(0, 0, 10, 10);
            ShapePath copy = p.Clone();
            copy.Transform(Matrix.CreateTranslation(100f, 0f, 0f));

            Assert.Equal(new RectangleF(0, 0, 10, 10), p.Bounds);
            Assert.Equal(new RectangleF(100, 0, 10, 10), copy.Bounds);
        }

        [Fact]
        public void Tolerance_SmallerSplitsACubicIntoMorePieces() {
            int Pieces(float? tolerance) {
                var p = new ShapePath { Tolerance = tolerance };
                p.MoveTo(Vector2.Zero);
                p.CubicTo(new Vector2(0, 100), new Vector2(100, -100), new Vector2(100, 0));
                return p.QuadCount(0);
            }

            Assert.True(Pieces(0.001f) > Pieces(1f));
            Assert.True(Pieces(null) > 1);
        }

        [Fact]
        public void Lines_KeepWhetherEachOutlineWasClosed() {
            ShapePath p = Box(0, 0, 10, 10);
            p.MoveTo(new Vector2(20, 0));
            p.QuadTo(new Vector2(30, 10), new Vector2(40, 0));

            PathLines lines = p.Lines();
            Assert.Equal(2, lines.Lines.Length);
            Assert.True(lines.Closed[0]);
            Assert.False(lines.Closed[1]);
            Assert.Equal(new Vector2(20, 0), lines.Lines[1][0]);
            Assert.Equal(new Vector2(40, 0), lines.Lines[1][^1]);
        }

        [Fact]
        public void ClipTo_KeepsOnlyWhatIsInsideTheBox() {
            ShapePath p = Box(0, 0, 100, 100);
            p.ClipTo(new Vector2(75, 50), new Vector2(50, 10), 0f);

            RectangleF b = p.Bounds;
            Assert.Equal(25f, b.X, 0.001f);
            Assert.Equal(40f, b.Y, 0.001f);
            Assert.Equal(75f, b.Width, 0.001f);
            Assert.Equal(20f, b.Height, 0.001f);
        }

        [Fact]
        public void ClipTo_ABoxItMisses_LeavesNothing() {
            ShapePath p = Box(0, 0, 10, 10);
            p.ClipTo(new Vector2(100, 100), new Vector2(5, 5), 0.3f);

            Assert.True(p.IsEmpty);
            Assert.Null(p.Fill());
        }
        [Fact]
        public void OutlineCount_LeavesOutAMoveToWithNothingAfterIt() {
            ShapePath p = Box(0, 0, 10, 10);
            p.MoveTo(new Vector2(50, 50));

            Assert.Equal(1, p.OutlineCount);
            Assert.Throws<ArgumentOutOfRangeException>(() => p.IsClosed(1));
        }

        [Fact]
        public void Flatten_ClosedOutline_DoesNotRepeatItsFirstPoint() {
            var points = new List<Vector2>();
            Box(0, 0, 10, 10).Flatten(0, points);

            Assert.Equal(new[] { new Vector2(0, 0), new Vector2(10, 0), new Vector2(10, 10), new Vector2(0, 10) }, points);
        }

        [Fact]
        public void Prepare_BakesBeforeTheFirstDraw() {
            ShapePath p = Box(0, 0, 10, 10);
            p.Prepare();
            PathFill? baked = p.Fill();

            Assert.NotNull(baked);
            Assert.Same(baked, p.Fill());
        }

        [Fact]
        public void Measure_Fill_FollowsPositionScaleRotationAndOrigin() {
            ShapePath p = Box(0, 0, 10, 20);

            Assert.Equal(new RectangleF(100, 50, 20, 20), Measure.Path(p, new Vector2(100, 50), scale: new Vector2(2f, 1f)));
            // A quarter turn around the box's own middle, which is (5, 10) before the turn.
            RectangleF turned = Measure.Path(p, new Vector2(5, 10), rotation: MathF.PI / 2f, origin: new Vector2(5, 10));
            Assert.Equal(-5f, turned.X, 0.001f);
            Assert.Equal(5f, turned.Y, 0.001f);
            Assert.Equal(20f, turned.Width, 0.001f);
            Assert.Equal(10f, turned.Height, 0.001f);
        }

        [Fact]
        public void Measure_Fill_IsTightAroundCurves() {
            RectangleF b = Measure.Path(Circle(10f), Vector2.Zero, rotation: 0.7f);

            Assert.Equal(-10f, b.X, 0.05f);
            Assert.Equal(20f, b.Width, 0.05f);
        }

        [Fact]
        public void Measure_Stroke_AgreesWithThePolylineMeasure() {
            var p = new ShapePath();
            p.MoveTo(new Vector2(0, 0));
            p.LineTo(new Vector2(40, 0));
            p.LineTo(new Vector2(0, 10));

            RectangleF path = Measure.Path(p, new Vector2(5, 5), 6f, join: PathJoin.Miter, cap: PathCap.Square, miterLimit: 8f);
            RectangleF line = Measure.Path([new Vector2(5, 5), new Vector2(45, 5), new Vector2(5, 15)], 3f, PathJoin.Miter, PathCap.Square, miterLimit: 8f);

            Assert.Equal(line, path);
        }

        [Fact]
        public void Measure_Empty_IsEmpty() {
            Assert.Equal(default, Measure.Path(new ShapePath(), new Vector2(10, 10), 4f));
        }
    }
}
