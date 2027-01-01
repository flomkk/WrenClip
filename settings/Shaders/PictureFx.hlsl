// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// Pixel shaders for the live preview of effects and transitions while playing (WPF ShaderEffect, ps_3_0). They do what
// src/output/PictureFx.cpp does; random patterns and the shape of a blur differ a little, the still frame and the export are exact.
// Values that only depend on the time are computed in PictureFxEffect.cs. Compile all entry points: node tools/shaders.mjs
sampler2D input : register(s0);
sampler2D before : register(s1);  // transitions: the last picture of the previous segment
float4 a : register(c0);
float4 b : register(c1);
float4 crop : register(c2);  // crop as a fraction of the picture: x, y, width, height
float aspect : register(c3);  // of the crop, width / height

static const float2 Taps[16] = {
    float2(0.25, 0.0), float2(-0.226, 0.207), float2(0.035, -0.394), float2(0.285, 0.371), float2(-0.522, -0.092), float2(0.495, -0.315), float2(-0.169, 0.615), float2(-0.317, -0.607),
    float2(0.697, 0.25), float2(-0.733, 0.273), float2(0.344, -0.734), float2(0.258, 0.805), float2(-0.758, -0.445), float2(0.866, -0.184), float2(-0.508, 0.771), float2(-0.155, -0.94)
};

float2 In(float2 uv) { return (uv - crop.xy) / crop.zw; }
float2 Full(float2 c) { return crop.xy + saturate(c) * crop.zw; }
float4 Now(float2 c) { return tex2Dlod(input, float4(Full(c), 0, 0)); }
float4 Old(float2 c) { return tex2Dlod(before, float4(Full(c), 0, 0)); }
bool Outside(float2 c) { return any(c < 0) || any(c > 1); }
float Hash(float x, float y) { return frac(sin(x * 12.9898 + y * 78.233) * 43758.5453); }
float Ease(float p) { p = saturate(p); return p * p * (3 - 2 * p); }
float3 Chroma(float3 c, float cb, float cr) {  // brightness of c with other color differences
    float y = dot(c, float3(0.2126, 0.7152, 0.0722));
    return saturate(float3(y + 1.5748 * cr, y - 0.1873 * cb - 0.4681 * cr, y + 1.8556 * cb));
}
float Cb(float3 c) { return (c.b - dot(c, float3(0.2126, 0.7152, 0.0722))) / 1.8556; }
float Cr(float3 c) { return (c.r - dot(c, float3(0.2126, 0.7152, 0.0722))) / 1.5748; }

float4 Blurred(float2 c, float radius) {  // radius as a fraction of the height
    float4 sum = Now(c);
    for (int i = 0; i < 16; i++) sum += Now(c + Taps[i] * float2(radius / aspect, radius) * 1.6);
    return sum / 17;
}

// a = 1/scale, x, y, mirror; b = shift x, y
float4 Move(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    float2 p = a.yz + (c - a.yz) * a.x + b.xy;
    if (a.w > 0.5 && c.x > 0.5) p.x = 1 - c.x;
    return Outside(c) ? tex2Dlod(input, float4(uv, 0, 0)) : Now(p);
}

// a = white, vignette, darkness around the spot, height of the bars; b = x, y, inner radius
float4 Tone(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    float4 o = tex2Dlod(input, float4(uv, 0, 0));
    if (Outside(c)) return o;
    float2 d = (c - 0.5) * 2, s = float2((c.x - b.x) * aspect, c.y - b.y);
    o.rgb = lerp(o.rgb, 1, a.x);
    o.rgb *= 1 - a.y * Ease((sqrt(dot(d, d) / 2) - 0.35) / 0.65);
    o.rgb *= 1 - a.z * Ease((length(s) - b.z) / 0.06);
    if (c.y < a.w || c.y > 1 - a.w) o.rgb = 0;
    return o;
}

// a = power, beat, chroma shift
float4 Glitch(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    if (Outside(c)) return tex2Dlod(input, float4(uv, 0, 0));
    float band = floor(c.y * 22), shift = Hash(band, a.y) < 0.35 ? (Hash(band + 9, a.y) - 0.5) * 0.3 * a.x : 0;
    float4 o = Now(c + float2(shift, 0)), k = Now(c + float2(shift + a.z, 0));
    return float4(Chroma(o.rgb, Cb(k.rgb), Cr(k.rgb)), o.a);
}

// a = shift
float4 Shift(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    float4 o = tex2Dlod(input, float4(uv, 0, 0));
    return Outside(c) ? o : float4(Chroma(o.rgb, Cb(Now(c - float2(a.x, 0)).rgb), Cr(Now(c + float2(a.x, 0)).rgb)), o.a);
}

// a = size of a block (fraction of the height); b = left, top, right, bottom
float4 Pixelate(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    if (Outside(c) || any(c < b.xy) || any(c > b.zw)) return tex2Dlod(input, float4(uv, 0, 0));
    float2 size = float2(a.x / aspect, a.x), corner = b.xy + floor((c - b.xy) / size) * size;
    float4 sum = 0;
    for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++) sum += Now(min(corner + (float2(x, y) + 0.5) / 4 * size, b.zw));
    return sum / 16;
}

// a = radius; b = left, top, right, bottom. Two rings, so that nothing stays readable
float4 BlurArea(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    if (Outside(c) || any(c < b.xy) || any(c > b.zw)) return tex2Dlod(input, float4(uv, 0, 0));
    return (Blurred(c, a.x) + Blurred(c, a.x * 0.55) + Blurred(c + float2(0.3 * a.x / aspect, 0), a.x * 0.8) + Blurred(c - float2(0.3 * a.x / aspect, 0), a.x * 0.8)) / 4;
}

// a = radius; b = x, y, inner radius
float4 Depth(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    float4 o = tex2Dlod(input, float4(uv, 0, 0));
    if (Outside(c)) return o;
    return lerp(o, (Blurred(c, a.x) + Blurred(c, a.x * 0.5)) / 2, Ease((length(float2((c.x - b.x) * aspect, c.y - b.y)) - b.z) / 0.25));
}

// a = power, beat, disturbed line, lines of the picture
float4 Vhs(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    if (Outside(c)) return tex2Dlod(input, float4(uv, 0, 0));
    float near = max(0, 1 - abs(c.y - a.z) / 0.05);
    c.x += (Hash(floor(c.y * 240), a.y) - 0.5) * (0.003 + 0.05 * near) * a.x;
    float w = 0.004 * a.x;
    float4 o = (Now(c) + Now(c + float2(w, 0)) + Now(c - float2(w, 0))) / 3, k = Now(c + float2(0.008 * a.x, 0));
    o.rgb = Chroma(o.rgb, Cb(k.rgb), Cr(k.rgb));
    o.rgb *= 1 - 0.16 * a.x * step(0.5, frac(c.y * a.w / 6));
    return float4(saturate(o.rgb + (Hash(floor(c.x * 960) + a.y, floor(c.y * 540)) - 0.5) * 0.11 * a.x), o.a);
}

// a = power, beat, grains across the height
float4 Grain(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    float4 o = tex2Dlod(input, float4(uv, 0, 0));
    if (Outside(c)) return o;
    return float4(saturate(o.rgb + (Hash(floor(c.x * a.z * aspect) + a.y, floor(c.y * a.z)) - 0.5) * 0.216 * a.x), o.a);
}

// Transitions. a = kind (numbers in PictureFxEffect.cs), eased progress, progress, sin(pi * progress); b = beat
float4 Cut(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv), o = c, n = c;
    if (Outside(c)) return tex2Dlod(input, float4(uv, 0, 0));
    float e = a.y, mix = a.z, white = 0;
    if (a.x < 0.5) { }  // dissolve
    else if (a.x < 1.5) { o.x = c.x + e; n.x = o.x - 1; mix = o.x < 1 ? 0 : 1; }  // push
    else if (a.x < 2.5) mix = saturate((e * 1.24 - 0.12 - (c.y - 0.5) * 0.2 - c.x) / 0.02 + 0.5);  // wipe
    else if (a.x < 3.5) { n = (c - 0.5) / max(e, 0.001) + 0.5; o = (c - 0.5) / (1 + 0.25 * e) + 0.5; mix = Outside(n) ? 0 : 1; }  // zoom
    else if (a.x < 4.5) {  // spin
        float2 d = (c - 0.5) * float2(aspect, 1) / max(e, 0.001), t;
        sincos((1 - e) * -1.5707963, t.y, t.x);
        n = float2((d.x * t.x + d.y * t.y) / aspect, d.y * t.x - d.x * t.y) + 0.5;
        mix = Outside(n) ? 0 : 1;
    }
    else if (a.x < 5.5) { float band = floor(c.y * 18); o.x = n.x = c.x + (Hash(band, b.x) - 0.5) * 0.24 * a.w; mix = Hash(band + 50, b.x) < a.z ? 1 : 0; }  // glitch
    else if (a.x < 6.5) { float reach = sqrt(aspect * aspect + 1) / 2 + 0.04; mix = saturate((e * reach - 0.01 - length((c - 0.5) * float2(aspect, 1))) / 0.008 + 0.5); }  // circle
    else if (a.x < 7.5) { mix = a.z < 0.3 ? 0 : 1; white = a.z < 0.3 ? a.z / 0.3 : 1 - (a.z - 0.3) / 0.7; white *= white; }  // flash
    else { n.y = frac(floor(c.x * 8) / 2) < 0.25 ? c.y + 1 - e : c.y - 1 + e; mix = n.y >= 0 && n.y <= 1 ? 1 : 0; }  // stripes
    float4 r = lerp(Old(o), Now(n), mix);
    return float4(lerp(r.rgb, 1, white), 1);
}

// a = whip (1) or blur (0), eased progress, radius
float4 CutBlur(float2 uv : TEXCOORD) : COLOR {
    float2 c = In(uv);
    if (Outside(c)) return tex2Dlod(input, float4(uv, 0, 0));
    float4 old = 0, now = 0;
    if (a.x > 0.5) {
        float x = c.x + a.y;
        for (int i = -10; i <= 10; i++) {
            old += Old(float2(x + i / 10.0 * a.z, c.y)) / 21;
            now += Now(float2(x - 1 + i / 10.0 * a.z, c.y)) / 21;
        }
        return x < 1 ? old : now;
    }
    for (int j = 0; j < 16; j++) {
        float2 d = Taps[j] * float2(a.z / aspect, a.z) * 1.6;
        old += (Old(c + d) + Old(c + d * 0.45)) / 32;
        now += (Now(c + d) + Now(c + d * 0.45)) / 32;
    }
    return lerp(old, now, a.y);
}
