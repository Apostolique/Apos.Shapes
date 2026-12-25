using Xunit;

namespace Apos.Shapes.Tests {
    // GL drivers compile the shader from source, and the code for ramps takes longer than the rest
    // of a border gradient, so a border gradient without them needs versions of its own.
    public class ShaderVersionTests {
        // The features a version's name carries inverted; see Tools/ShaderPack.
        private const ShapeFeatures Inverted = ShapeFeatures.EllipsesAndPaths | ShapeFeatures.Clips | ShapeFeatures.Ramps | ShapeFeatures.DenseText;

        [Theory]
        [InlineData(ShapeFeatures.None)]
        [InlineData(ShapeFeatures.Dashes)]
        [InlineData(ShapeFeatures.Text)]
        [InlineData(ShapeFeatures.EllipsesAndPaths)]
        [InlineData(ShapeFeatures.Clips)]
        public void OglPack_HasBorderGradientsWithoutRamps(ShapeFeatures with) {
            ShaderArchive archive = ShaderArchive.For("Apos.Shapes.apos-shapes.ogl.pack");

            ShapeFeatures features = ShapeFeatures.Gradients | ShapeFeatures.BorderGradients | with;

            Assert.Contains((int)(features ^ Inverted), archive.Names);
        }
    }
}
