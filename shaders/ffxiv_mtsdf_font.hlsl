// =============================================================================
// FFXIV 4K/8K True GPU MTSDF Vector Font Shaders (DX11 ps_5_0)
// Drop-in ShCd replacements for Penumbra (ZERO hooks, ZERO DLLs!)
//
// Auto-Dispatch Protocol (100% collision-free with any 3rd-party 4K font mod!):
//   - Magic sentinel texel (0,0) == RGBA(167,93,244,254) && mask.x > 0.5 -> True GPU MTSDF vector rendering!
//   - Anything else (vanilla, _ (6) 4K Jupiter/Meidinger, 8-bit softmask ch=3, PUA icons) -> 100% vanilla path!
// =============================================================================

Texture2D    g_Texture : register(t0);
SamplerState g_Sampler : register(s0);

static const float PX_RANGE = 12.0;
// Subtle stem darkening (0.482 vs 0.500) to compensate for FF14 sRGB UI alpha blending on 4K QD-OLED
static const float EDGE_THRESHOLD = 0.482;

bool isMtsdfAtlas() {
    float4 m = g_Texture.Load(int3(0, 0, 0));
    float4 target = float4(167.0, 93.0, 244.0, 254.0) / 255.0;
    return all(abs(m - target) < 0.015);
}

float median3(float r, float g, float b) {
    return max(min(r, g), min(max(r, g), b));
}

float calcScreenPxRange(float2 uv, float2 texSize) {
    float2 unitRange = float2(PX_RANGE, PX_RANGE) / texSize;
    float2 screenTexSize = float2(1.0, 1.0) / max(fwidth(uv), float2(1e-6, 1e-6));
    return max(0.5 * dot(unitRange, screenTexSize), 1.0);
}

// -----------------------------------------------------------------------------
// 1. FontPS & FontEmbossPS (Main text fill pass)
// Exact input signature matching vanilla FontVS.shcd
// -----------------------------------------------------------------------------
float4 PS_FontMain(
    float4 svPos    : SV_POSITION,
    float4 color    : COLOR0,
    float4 chanMask : COLOR1,
    float2 uv       : TEXCOORD0
) : SV_TARGET {
    uint tw, th;
    g_Texture.GetDimensions(tw, th);
    float4 texel = g_Texture.Sample(g_Sampler, uv);

    if (chanMask.x > 0.5 && isMtsdfAtlas()) {
        float sd = median3(texel.r, texel.g, texel.b);
        float spr = calcScreenPxRange(uv, float2(tw, th));
        // Subtle stem clarity boost when 48pt MTSDF scales down to small 12-16px UI text
        float thr = EDGE_THRESHOLD - saturate((3.8 - spr) / 3.8) * 0.014;
        float distPx = spr * (sd - thr);
        float alpha = saturate(distPx + 0.5);
        // Subtle gamma lift for sRGB dark-background crispness on QD-OLED
        alpha = pow(alpha, 0.88);
        return float4(color.rgb, alpha * color.a);
    }

    float a = dot(texel, chanMask);
    return float4(color.rgb, a * color.a);
}

// -----------------------------------------------------------------------------
// 2. FontHighlightPS (Highlighted / inverted text fill pass)
// -----------------------------------------------------------------------------
float4 PS_FontHighlight(
    float4 svPos    : SV_POSITION,
    float4 color    : COLOR0,
    float4 chanMask : COLOR1,
    float2 uv       : TEXCOORD0
) : SV_TARGET {
    uint tw, th;
    g_Texture.GetDimensions(tw, th);
    float4 texel = g_Texture.Sample(g_Sampler, uv);

    float alpha;
    if (chanMask.x > 0.5 && isMtsdfAtlas()) {
        float sd = median3(texel.r, texel.g, texel.b);
        float spr = calcScreenPxRange(uv, float2(tw, th));
        float thr = EDGE_THRESHOLD - saturate((3.8 - spr) / 3.8) * 0.014;
        alpha = pow(saturate(spr * (sd - thr) + 0.5), 0.88);
    } else {
        alpha = dot(texel, chanMask);
    }
    return float4(1.0 - color.rgb, alpha * color.a);
}

// -----------------------------------------------------------------------------
// 3. FontEdgePS (Text outline / drop shadow pass)
// Exact input signature matching vanilla FontEdgeVS.shcd:
//   v1=color, v2=chanMask, v3.xy=uv, v3.zw=uvMin, v4.xy=uvMax, v5=edgeOffsets
// -----------------------------------------------------------------------------
float sampleVanillaBox(float2 uv, float2 uvMin, float2 uvMax, float4 chanMask) {
    float2 inBox = step(uvMin, uv) * step(uv, uvMax);
    float a = dot(g_Texture.Sample(g_Sampler, uv), chanMask);
    return a * inBox.x * inBox.y;
}

float4 PS_FontEdge(
    float4 svPos    : SV_POSITION,
    float4 color    : COLOR0,
    float4 chanMask : COLOR1,
    float2 uv       : TEXCOORD0,
    float2 uvMin    : TEXCOORD1,
    float2 uvMax    : TEXCOORD2,
    float4 edgeOff  : TEXCOORD3
) : SV_TARGET {
    uint tw, th;
    g_Texture.GetDimensions(tw, th);

    if (chanMask.x > 0.5 && isMtsdfAtlas()) {
        // Clip strictly inside glyph cell so neighboring glyphs never bleed
        float2 inBox = step(uvMin, uv) * step(uv, uvMax);
        float mask = inBox.x * inBox.y;
        float4 msd = g_Texture.Sample(g_Sampler, clamp(uv, uvMin, uvMax));
        // Use true SDF channel (msd.a) blended with MSDF for smooth rounded vector outline!
        float sdTrue = msd.a;
        float sdMsdf = median3(msd.r, msd.g, msd.b);
        float sd = lerp(sdTrue, max(sdTrue, sdMsdf), 0.35);
        float spr = calcScreenPxRange(uv, float2(tw, th));
        // Clamp outlinePx strictly inside valid SDF radius so sd==0 exterior NEVER draws a dark box!
        float maxSafeOutline = max(0.35, spr * (EDGE_THRESHOLD - 0.08) - 0.55);
        float outlinePx = min(1.35, maxSafeOutline);
        float distPx = spr * (sd - EDGE_THRESHOLD) + outlinePx;
        float floorGate = smoothstep(0.02, 0.10, sd);
        float alpha = saturate(distPx * 0.90 + 0.5) * floorGate * mask;
        return float4(color.rgb, alpha * color.a);
    }

    // 100% faithful fallback for vanilla 1024x1024 fonts & 8-bit small/icon channels
    // 8-tap clean ring kernel inside [uvMin, uvMax]
    float2 d1 = float2(edgeOff.x, 0.0);
    float2 d2 = float2(0.0, edgeOff.x);
    float2 d3 = float2(edgeOff.z, edgeOff.z);
    float2 d4 = float2(edgeOff.z, edgeOff.w);
    float acc = 0.0;
    acc += sampleVanillaBox(uv - d1, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv + d1, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv - d2, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv + d2, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv - d3, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv + d3, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv - d4, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv + d4, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv,      uvMin, uvMax, chanMask) * 2.0;
    float alpha = saturate(acc * 0.45);
    return float4(color.rgb, alpha * color.a);
}

// -----------------------------------------------------------------------------
// 4. FontGlarePS (Soft outer glow pass)
// -----------------------------------------------------------------------------
float4 PS_FontGlare(
    float4 svPos    : SV_POSITION,
    float4 color    : COLOR0,
    float4 chanMask : COLOR1,
    float2 uv       : TEXCOORD0,
    float2 uvMin    : TEXCOORD1,
    float2 uvMax    : TEXCOORD2,
    float4 edgeOff  : TEXCOORD3
) : SV_TARGET {
    uint tw, th;
    g_Texture.GetDimensions(tw, th);

    if (chanMask.x > 0.5 && isMtsdfAtlas()) {
        float2 inBox = step(uvMin, uv) * step(uv, uvMax);
        float mask = inBox.x * inBox.y;
        float4 msd = g_Texture.Sample(g_Sampler, clamp(uv, uvMin, uvMax));
        float spr = calcScreenPxRange(uv, float2(tw, th));
        float distPx = spr * (msd.a - EDGE_THRESHOLD);
        float maxGlow = min(2.4, max(0.5, spr * (EDGE_THRESHOLD - 0.08)));
        float floorGate = smoothstep(0.02, 0.12, msd.a);
        float alpha = smoothstep(-maxGlow, 0.5, distPx) * floorGate * mask;
        return float4(color.rgb, alpha * color.a);
    }

    float2 d1 = float2(edgeOff.y, 0.0);
    float2 d2 = float2(0.0, edgeOff.y);
    float2 d3 = float2(edgeOff.z, edgeOff.z);
    float2 d4 = float2(edgeOff.z, edgeOff.w);
    float acc = 0.0;
    acc += sampleVanillaBox(uv - d1, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv + d1, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv - d2, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv + d2, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv - d3, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv + d3, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv - d4, uvMin, uvMax, chanMask);
    acc += sampleVanillaBox(uv + d4, uvMin, uvMax, chanMask);
    float alpha = saturate(acc * 0.25);
    return float4(color.rgb, alpha * color.a);
}

// =============================================================================
// 5. Subpixel Vertex Shaders (DX11 vs_5_0) — FontVS / FontEmbossVS / FontHighlightVS / FontEdgeVS / FontGlareVS
// Removes vanilla's `round_ni r0.xy, v0.xyxx` (integer floor snapping on every quad corner),
// eliminating ±1px height/width jitter & vertical baseline jumps at small font sizes!
// =============================================================================
cbuffer g_ProjectionMatrix : register(b0) {
    row_major float4x4 g_ProjectionMatrix;
};
cbuffer g_TextureParam : register(b2) {
    float2 g_TextureParam;
};

float4 makeChanMask(int ch) {
    float c = (float)ch;
    float4 m = (c >= 1.0) ? float4(0.0, 1.0, 0.0, 0.0) : float4(1.0, 0.0, 0.0, 0.0);
    m = (c >= 2.0) ? float4(0.0, 0.0, 1.0, 0.0) : m;
    m = (c >= 3.0) ? float4(0.0, 0.0, 0.0, 1.0) : m;
    return m;
}

struct VS_MAIN_IN {
    float4 pos   : POSITION0;
    float4 color : COLOR0;
    int2   uv    : TEXCOORD0;
    int2   ch    : TEXCOORD1;
};
struct VS_MAIN_OUT {
    float4 svPos    : SV_POSITION;
    float4 color    : COLOR0;
    float4 chanMask : COLOR1;
    float2 uv       : TEXCOORD0;
};

VS_MAIN_OUT VS_FontMain(VS_MAIN_IN i) {
    VS_MAIN_OUT o;
    o.svPos    = mul(g_ProjectionMatrix, i.pos);
    o.color    = i.color;
    o.chanMask = makeChanMask(i.ch.x);
    o.uv       = (float2)i.uv / g_TextureParam;
    return o;
}

struct VS_EDGE_IN {
    float4 pos   : POSITION0;
    float4 color : COLOR0;
    int2   uv    : TEXCOORD0;
    int2   ch    : TEXCOORD1;
    int4   uvBox : TEXCOORD2;
};
struct VS_EDGE_OUT {
    float4 svPos    : SV_POSITION;
    float4 color    : COLOR0;
    float4 chanMask : COLOR1;
    float2 uv       : TEXCOORD0;
    float2 uvMin    : TEXCOORD1;
    float2 uvMax    : TEXCOORD2;
    float4 edgeOff  : TEXCOORD3;
};

VS_EDGE_OUT VS_FontEdge(VS_EDGE_IN i) {
    VS_EDGE_OUT o;
    o.svPos    = mul(g_ProjectionMatrix, i.pos);
    o.color    = i.color;
    o.chanMask = makeChanMask(i.ch.x);
    o.uv       = (float2)i.uv / g_TextureParam;
    o.uvMin    = (float2)i.uvBox.xy / g_TextureParam;
    o.uvMax    = (float2)i.uvBox.zw / g_TextureParam;
    float invSz = 1.0 / (float)i.ch.y;
    o.edgeOff  = invSz * float4(0.5, 1.0, 0.9, -0.9);
    return o;
}
