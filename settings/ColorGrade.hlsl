// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Pixel shader for the live preview of the color (WPF ShaderEffect, ps_2_0). Approximates the core's color correction
// (ColorGrader in src/output/EditEffects.cpp); sharpening and vibrance are missing here, the still frame and export show those.
// Compile (Windows SDK): fxc /nologo /T ps_2_0 /E main /O3 /Fo ColorGrade.ps ColorGrade.hlsl
sampler2D input : register(s0);
float4 p0 : register(c0);  // x = 2^(exposure/2.2), y = contrast factor, z = fade, w = saturation (1 = unchanged)
float4 p1 : register(c1);  // x = shadows, y = highlights, z = blacks, w = whites (each -1 … 1)
float4 p2 : register(c2);  // x = blue shift (temperature, tint), y = red shift, z = (free), w = vignette (-1 … 1)

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 src = tex2D(input, uv);
    float3 rgb = src.rgb;
    float y = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    float v = saturate(y);
    v = v * p0.x;  // p0.x = 2^(exposure / 2.2): approximation of exposure in gamma space
    v += 0.25 * p1.x * (1.0 - smoothstep(0.0, 0.6, v)) + 0.25 * p1.y * smoothstep(0.4, 1.0, v)
       + 0.15 * p1.z * (1.0 - smoothstep(0.0, 0.25, v)) + 0.15 * p1.w * smoothstep(0.75, 1.0, v);
    v = (v - 0.5) * p0.y + 0.5;
    v = p0.z + v * (1.0 - p0.z);
    float2 d = uv * 2.0 - 1.0;
    float s = smoothstep(0.25, 1.5, dot(d, d));
    float a = p2.w;
    v = a > 0.0 ? v * (1.0 - a * s * 0.9) : v + (1.0 - v) * (-a * s * 0.7);
    v = saturate(v);
    float3 chroma = rgb - y;
    float k = p0.w;
    float3 o = v + chroma * k;
    o.r += 1.5748 * p2.y;
    o.b += 1.8556 * p2.x;
    o.g -= (0.2126 * 1.5748 * p2.y + 0.0722 * 1.8556 * p2.x) / 0.7152;
    return float4(saturate(o), src.a);
}
