using Xunit;

namespace Apos.Shapes.Tests {
    // FNA has no version with everything in it to fall back on, so a mix that goes missing is a
    // shape that throws. See Variants.Fna in Tools/ShaderPack.
    public class FnaShaderVersionTests {
        private const ShapeFeatures Inverted = ShapeFeatures.EllipsesAndPaths | ShapeFeatures.Clips | ShapeFeatures.Ramps | ShapeFeatures.DenseText;
        private const ShapeFeatures AnyGradient = ShapeFeatures.Gradients | ShapeFeatures.BorderGradients;

        [Fact]
        public void FnaPack_CoversEveryShapeItSaysItDraws() {
            ShapeFeatures[] versions = Versions();

            for (int i = 0; i <= (int)ShapeFeatures.All; i++) {
                var shape = (ShapeFeatures)i;
                if (!IsOneShape(shape) || Lacks(shape)) continue;
                Assert.True(versions.Any(v => (v & shape) == shape), $"No version draws {shape}.");
            }
        }

        // The other way around, so that the docs get updated when a shader that fits shows up.
        [Fact]
        public void FnaPack_HasNoVersionForWhatItSaysItLacks() {
            Assert.DoesNotContain(Versions(), Lacks);
        }

        // Registers 0 to 31 are all that shader model 3 has.
        [Fact]
        public void FnaPack_EveryPixelShaderFitsShaderModel3() {
            ShaderArchive archive = ShaderArchive.For("Apos.Shapes.apos-shapes.fna.pack");

            foreach (int name in archive.Names) Assert.InRange(MostTemps(archive.Read(name)), 1, 32);
        }

        [Fact]
        public void FnaPack_HasTheLayersShader() {
            ShaderArchive archive = ShaderArchive.For("Apos.Shapes.apos-layers.fna.pack");

            Assert.InRange(MostTemps(archive.Read(0)), 1, 32);
        }

        private static ShapeFeatures[] Versions() =>
            ShaderArchive.For("Apos.Shapes.apos-shapes.fna.pack").Names.Select(n => (ShapeFeatures)n ^ Inverted).ToArray();

        // What the readme and the docs say FNA can't draw.
        private static bool Lacks(ShapeFeatures f) =>
            (f & ShapeFeatures.Ramps) != 0
            || ((f & ShapeFeatures.Dashes) != 0 && (f & ShapeFeatures.EllipsesAndPaths) != 0 && (f & AnyGradient) != 0);

        // A glyph is a quad of its own with no dashes and no border, and dense text is text.
        private static bool IsOneShape(ShapeFeatures f) {
            if ((f & ShapeFeatures.Text) == 0) return (f & ShapeFeatures.DenseText) == 0;
            return (f & (ShapeFeatures.Dashes | ShapeFeatures.BorderGradients | ShapeFeatures.EllipsesAndPaths)) == 0;
        }

        // The temporary registers the effect's pixel shader uses, read from its bytecode: each
        // instruction is a token with its opcode and length, followed by its registers.
        private static int MostTemps(byte[] effect) {
            const uint pixelShader = 0xFFFF0300;
            const int end = 0xFFFF, comment = 0xFFFE, declare = 31, constant = 81;
            uint At(int i) => BitConverter.ToUInt32(effect, i * 4);

            int i = 0;
            while (At(i) != pixelShader) i++;
            i++;
            int temps = 0;
            while ((At(i) & 0xFFFF) != end) {
                int op = (int)(At(i) & 0xFFFF);
                int length = (int)(op == comment ? At(i) >> 16 & 0x7FFF : At(i) >> 24 & 15);
                if (op is not (comment or declare or constant)) {
                    for (int k = 1; k <= length; k++) {
                        uint register = At(i + k);
                        uint type = register >> 28 & 7 | register >> 8 & 0x18;
                        if (register >> 31 == 1 && type == 0) temps = Math.Max(temps, (int)(register & 0x7FF) + 1);
                    }
                }
                i += length + 1;
            }
            return temps;
        }
    }
}
