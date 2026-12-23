using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Xunit;

namespace Apos.Shapes.Tests {
    public class ShapeFontSafetyTests {
        private static byte[] Ttf() {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Example", "Content", "source-code-pro-medium.ttf"))) {
                dir = dir.Parent;
            }
            Assert.NotNull(dir);
            return File.ReadAllBytes(Path.Combine(dir!.FullName, "Example", "Content", "source-code-pro-medium.ttf"));
        }

        // A bad read inside stb takes the whole process down, so passing at all is the test here.
        [Fact]
        public void TryLoad_TruncatedAnywhere_LoadsOrReturnsFalse() {
            byte[] ttf = Ttf();
            for (int percent = 0; percent < 100; percent++) {
                byte[] cut = ttf[..(int)((long)ttf.Length * percent / 100)];
                if (ShapeFont.TryLoad(cut, out ShapeFont? font)) {
                    for (int c = 32; c < 400; c++) font.Advance(c);
                    font.Dispose();
                }
            }
        }

        [Fact]
        public void TryLoad_HalfAFile_ReturnsFalse() {
            byte[] ttf = Ttf();
            Assert.False(ShapeFont.TryLoad(ttf[..(ttf.Length / 2)], out _));
        }

        [Theory]
        [InlineData("cmap")]
        [InlineData("head")]
        [InlineData("hhea")]
        [InlineData("hmtx")]
        [InlineData("maxp")]
        [InlineData("loca")]
        [InlineData("glyf")]
        public void TryLoad_TableOutsideTheFile_ReturnsFalse(string tag) {
            byte[] ttf = Ttf();
            int entry = 12;
            while (System.Text.Encoding.ASCII.GetString(ttf, entry, 4) != tag) entry += 16;
            BinaryPrimitives.WriteUInt32BigEndian(ttf.AsSpan(entry + 8), 0xFFFFFF00);

            Assert.False(ShapeFont.TryLoad(ttf, out _));
        }

        [Fact]
        public void Disposed_MeasuringThrows() {
            var font = new ShapeFont(Ttf());
            font.MeasureString("a", 10f);
            font.Dispose();
            font.Dispose();

            Assert.Throws<ObjectDisposedException>(() => font.MeasureString("a", 10f));
            Assert.Throws<ObjectDisposedException>(() => font.Advance('b'));
        }

        [Fact]
        public void NeverDisposed_IsCollected() {
            WeakReference font = Abandon();
            for (int i = 0; i < 5 && font.IsAlive; i++) {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.False(font.IsAlive);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference Abandon() {
            var font = new ShapeFont(Ttf());
            font.MeasureString("abc", 10f);
            return new WeakReference(font.Font);
        }
    }
}
