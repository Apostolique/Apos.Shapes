#if __KNIFX__
#define VS_SHADERMODEL vs_4_0
#define PS_SHADERMODEL ps_4_0
#elif OPENGL
#define VS_SHADERMODEL vs_3_0
#define PS_SHADERMODEL ps_3_0
#elif SM6
#define VS_SHADERMODEL vs_6_0
#define PS_SHADERMODEL ps_6_0
#else
#define VS_SHADERMODEL vs_4_0
#define PS_SHADERMODEL ps_4_0
#endif

// The passes that copy, shrink and blur a layer. All three are a weighted sum of texels, so they
// share one shader and only differ in their taps; see BlurLayer in ShapeBatch.Layers.cs.

float2 uv_scale; // How much of the texture the layer covers.
float4 taps[7]; // xy: offset in texture coordinates, z: weight. The first one sits at the center.

#if SM6
Texture2D TextureTex : register(t0); SamplerState TextureSampler : register(s0);
float4 SampleTexture(float2 uv) { return TextureTex.Sample(TextureSampler, uv); }
#else
texture TextureTex;
sampler TextureSampler : register(s0) = sampler_state { Texture = <TextureTex>; };
float4 SampleTexture(float2 uv) { return tex2D(TextureSampler, uv); }
#endif

struct VertexInput {
    float4 Position : POSITION0;
    float4 TexCoord : TEXCOORD0;
};
struct PixelInput {
    float4 Position : SV_Position0;
    float2 TexCoord : TEXCOORD0;
};

PixelInput LayerVertexShader(VertexInput v) {
    PixelInput output;
    output.Position = float4(v.Position.xy, 0.0, 1.0);
    output.TexCoord = v.TexCoord.xy * uv_scale;
    return output;
}

// Every tap past the first reads both sides of the center.
float4 LayerPixelShader(PixelInput p) : SV_TARGET {
    float4 sum = SampleTexture(p.TexCoord) * taps[0].z;
    sum += (SampleTexture(p.TexCoord + taps[1].xy) + SampleTexture(p.TexCoord - taps[1].xy)) * taps[1].z;
    sum += (SampleTexture(p.TexCoord + taps[2].xy) + SampleTexture(p.TexCoord - taps[2].xy)) * taps[2].z;
    sum += (SampleTexture(p.TexCoord + taps[3].xy) + SampleTexture(p.TexCoord - taps[3].xy)) * taps[3].z;
    sum += (SampleTexture(p.TexCoord + taps[4].xy) + SampleTexture(p.TexCoord - taps[4].xy)) * taps[4].z;
    sum += (SampleTexture(p.TexCoord + taps[5].xy) + SampleTexture(p.TexCoord - taps[5].xy)) * taps[5].z;
    sum += (SampleTexture(p.TexCoord + taps[6].xy) + SampleTexture(p.TexCoord - taps[6].xy)) * taps[6].z;
    return sum;
}

#ifndef ONE_TECHNIQUE
technique Layers {
    pass {
        VertexShader = compile VS_SHADERMODEL LayerVertexShader();
        PixelShader = compile PS_SHADERMODEL LayerPixelShader();
    }
}
#endif
