using System;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Xunit;

namespace Apos.Shapes.Tests {
    public class GlyphOutlineTests {
        private static GlyphFont Font() {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Example", "Content", "source-code-pro-medium.ttf"))) {
                dir = dir.Parent;
            }
            Assert.NotNull(dir);
            return new GlyphFont(File.ReadAllBytes(Path.Combine(dir!.FullName, "Example", "Content", "source-code-pro-medium.ttf")));
        }

        [Theory]
        [InlineData('l', 1)]
        [InlineData('o', 2)]
        [InlineData('B', 3)]
        [InlineData(' ', 0)]
        public void Outline_HasOneLinePerContour(char c, int contours) {
            using GlyphFont font = Font();
            Assert.Equal(contours, font.Outline(font.Lookup(c).Glyph, 32f).Length);
        }

        [Fact]
        public void Outline_FillsTheGlyphsBox() {
            using GlyphFont font = Font();
            BakedGlyph g = font.Lookup('B');
            Vector2[] points = font.Outline(g.Glyph, 512f).SelectMany(l => l).ToArray();

            Assert.Equal(g.Min.X, points.Min(p => p.X), 0.001f);
            Assert.Equal(g.Min.Y, points.Min(p => p.Y), 0.001f);
            Assert.Equal(g.Max.X, points.Max(p => p.X), 0.001f);
            Assert.Equal(g.Max.Y, points.Max(p => p.Y), 0.001f);
        }

        [Fact]
        public void Outline_LargerSize_HasMorePoints() {
            using GlyphFont font = Font();
            int glyph = font.Lookup('o').Glyph;

            Assert.True(font.Outline(glyph, 1000f).Sum(l => l.Length) > font.Outline(glyph, 16f).Sum(l => l.Length));
            Assert.Same(font.Outline(glyph, 20f), font.Outline(glyph, 30f));
        }

        [Theory]
        [InlineData(0f)]
        [InlineData(float.NaN)]
        [InlineData(float.PositiveInfinity)]
        public void Outline_DegenerateSize_StillFlattens(float pixelsPerEm) {
            using GlyphFont font = Font();
            Assert.Equal(2, font.Outline(font.Lookup('o').Glyph, pixelsPerEm).Length);
        }
    }
}
