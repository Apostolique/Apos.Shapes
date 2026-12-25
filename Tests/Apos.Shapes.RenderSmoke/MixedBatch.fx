// A replacement shader that leaves techniques out: one draws dashes and the other gradients, and
// neither draws both. The names carry the features the way Tools/ShaderPack writes them.
#define ONE_TECHNIQUE
#include "../../Source/Content/apos-shapes.fx"

float4 ShapePixel241(PixelInput p) : SV_TARGET { return ShapePixel(p, true, false, false, false, false, false, false, false); }
float4 ShapePixel242(PixelInput p) : SV_TARGET { return ShapePixel(p, false, true, false, false, false, false, false, false); }

technique Shapes241 {
    pass {
        VertexShader = compile vs_3_0 SpriteVertexShader();
        PixelShader = compile ps_3_0 ShapePixel241();
    }
}
technique Shapes242 {
    pass {
        VertexShader = compile vs_3_0 SpriteVertexShader();
        PixelShader = compile ps_3_0 ShapePixel242();
    }
}
