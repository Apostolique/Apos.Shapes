using System.Text;
using Xunit;

namespace Apos.Shapes.Tests {
    // Phones read textures at 16 bits unless the shader asks for more, which breaks glyphs. The
    // precision is written over a header ShadowDusk makes, so this fails if that header changes.
    public class GlShaderPrecisionTests {
        [Theory]
        [InlineData("Apos.Shapes.apos-shapes.ogl.pack")]
        [InlineData("Apos.Shapes.apos-layers.ogl.pack")]
        public void OglPack_EveryPixelShaderIsHighp(string pack) {
            ShaderArchive archive = ShaderArchive.For(pack);

            foreach (int name in archive.Names) {
                string effect = Encoding.Latin1.GetString(archive.Read(name));
                int pixelShaders = Count(effect, "#define ps_oC0 ");

                Assert.True(pixelShaders > 0, $"Version {name} has no pixel shader.");
                Assert.Equal(pixelShaders, Count(effect, "precision highp sampler2D;"));
                Assert.Equal(0, Count(effect, "precision mediump float;"));
            }
        }

        private static int Count(string text, string part) => text.Split(part).Length - 1;
    }
}
