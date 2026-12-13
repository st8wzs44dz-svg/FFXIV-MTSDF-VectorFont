// =============================================================================
// FFXIV 4K/8K True GPU MTSDF Vector Font Shaders (DX11 ps_5_0 & vs_5_0)
// Reference HLSL matching shared/MtsdfShaderCode.cs (v3.0)
//
// Auto-Dispatch Protocol (100% collision-free with any 3rd-party 4K font mod):
//   - Magic sentinel texel (0,0) == RGBA(167,93,244,254) && mask.x > 0.5 -> True GPU MTSDF vector rendering
//   - Magic sentinel texel (0,0) == RGBA(167,93,244,254) && mask.x <= 0.5 -> 4-tap RGSS / uniform outline for PUA icons
//   - Anything else (vanilla bitmaps, third-party fonts) -> 100% vanilla fallback path
// =============================================================================

Texture2D    g_Texture : register(t0);
SamplerState g_Sampler : register(s0);

static const float PX_RANGE       = 12.0000;
static const float EDGE_THRESHOLD = 0.4920;
static const float OUTLINE_MAX_PX = 1.3500;
static const float OLED_CONTRAST  = 0.2600;
static const float SMALL_BOOST    = 0.6500;

bool isMtsdfAtlas() {
    float4 m = g_Texture.Load(int3(0, 0, 0));
    float4 target = float4(167.0, 93.0, 244.0, 254.0) / 255.0;
    return all(abs(m - target) < 0.015);
}

float median3(float r, float g, float b) {
    return max(min(r, g), min(max(r, g), b));
}

// Schlick rational contrast with foreground luminance polarity:
// Light text on dark UI gets lifted (anti-thinning), dark text on light UI gets tightened (anti-bloat).
float applyOpticalContrast(float a, float3 fgRgb) {
    float luma = dot(fgRgb, float3(0.2126, 0.7152, 0.0722));
    float k = (luma * 2.0 - 1.0) * OLED_CONTRAST;
    return saturate(a / max(1.0 - k * (1.0 - a), 1e-4));
}

float calcTexelsPerPx(float2 dxUv, float2 dyUv, float2 texSize) {
    float2 dx = dxUv * texSize;
    float2 dy = dyUv * texSize;
    return max(sqrt(0.5 * (dot(dx, dx) + dot(dy, dy))), 1e-4);
}

float evalMtsdfAlpha(float4 texel, float2 dxUv, float2 dyUv, float2 texSize, float3 finalRgb) {
    float texelsPerPx = calcTexelsPerPx(dxUv, dyUv, texSize);
    float smallFactor = smoothstep(1.35, 3.00, texelsPerPx);

    float sdMsdf = median3(texel.r, texel.g, texel.b);
    float sd = lerp(sdMsdf, texel.a, smallFactor * 0.10);

    float spr = max(PX_RANGE / texelsPerPx, 1.0);
    float distPx = (sd - EDGE_THRESHOLD) * spr;

    float opticalBiasPx = smallFactor * (0.07 * SMALL_BOOST);
    float aaHalf = lerp(0.50, 0.36, smallFactor * SMALL_BOOST);

    float a = saturate((distPx + opticalBiasPx) / (2.0 * aaHalf) + 0.5);
    return applyOpticalContrast(a, finalRgb);
}

// 4-tap RGSS supersampling when minified PUA icons / preserved symbols sit on MTSDF atlases.
float sampleAtlasVanillaCrisp(float2 uv, float2 dxUv, float2 dyUv, float2 texSize, float4 chanMask) {
    float2 dx = dxUv * texSize;
    float2 dy = dyUv * texSize;
    float scaleSq = dot(dx, dx) + dot(dy, dy);
    [branch]
    if (scaleSq > 4.5) {
        float a = 0.0;
        a += dot(g_Texture.SampleLevel(g_Sampler, uv + dxUv * 0.125 + dyUv * 0.375, 0.0), chanMask);
        a += dot(g_Texture.SampleLevel(g_Sampler, uv - dxUv * 0.125 - dyUv * 0.375, 0.0), chanMask);
        a += dot(g_Texture.SampleLevel(g_Sampler, uv + dxUv * 0.375 - dyUv * 0.125, 0.0), chanMask);
        a += dot(g_Texture.SampleLevel(g_Sampler, uv - dxUv * 0.375 + dyUv * 0.125, 0.0), chanMask);
        return a * 0.25;
    }
    return dot(g_Texture.SampleLevel(g_Sampler, uv, 0.0), chanMask);
}

// -----------------------------------------------------------------------------
// 1. FontPS & FontEmbossPS (Main text fill pass)
// -----------------------------------------------------------------------------
float4 PS_FontMain(
    float4 svPos    : SV_POSITION,
    float4 color    : COLOR0,
    float4 chanMask : COLOR1,
    float2 uv       : TEXCOORD0
) : SV_TARGET {
    float2 dxUv = ddx_fine(uv);
    float2 dyUv = ddy_fine(uv);
    bool mtsdf = isMtsdfAtlas();

    [branch]
    if (mtsdf) {
        uint tw, th;
        g_Texture.GetDimensions(tw, th);
        float2 texSize = float2(tw, th);
        if (chanMask.x > 0.5) {
            float4 texel = g_Texture.SampleLevel(g_Sampler, uv, 0.0);
            float alpha = evalMtsdfAlpha(texel, dxUv, dyUv, texSize, color.rgb);
            return float4(color.rgb, alpha * color.a);
        }
        float va = sampleAtlasVanillaCrisp(uv, dxUv, dyUv, texSize, chanMask);
        return float4(color.rgb, va * color.a);
    }

    float a = dot(g_Texture.SampleLevel(g_Sampler, uv, 0.0), chanMask);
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
    float2 dxUv = ddx_fine(uv);
    float2 dyUv = ddy_fine(uv);
    bool mtsdf = isMtsdfAtlas();
    float3 finalRgb = 1.0 - color.rgb;

    [branch]
    if (mtsdf) {
        uint tw, th;
        g_Texture.GetDimensions(tw, th);
        float2 texSize = float2(tw, th);
        if (chanMask.x > 0.5) {
            float4 texel = g_Texture.SampleLevel(g_Sampler, uv, 0.0);
            float alpha = evalMtsdfAlpha(texel, dxUv, dyUv, texSize, finalRgb);
            return float4(finalRgb, alpha * color.a);
        }
        float va = sampleAtlasVanillaCrisp(uv, dxUv, dyUv, texSize, chanMask);
        return float4(finalRgb, va * color.a);
    }

    float alpha = dot(g_Texture.SampleLevel(g_Sampler, uv, 0.0), chanMask);
    return float4(finalRgb, alpha * color.a);
}

float sampleVanillaBox(float2 uv, float2 uvMin, float2 uvMax, float4 chanMask) {
    float2 inBox = step(uvMin, uv) * step(uv, uvMax);
    float a = dot(g_Texture.SampleLevel(g_Sampler, uv, 0.0), chanMask);
    return a * inBox.x * inBox.y;
}

float sampleSdfInBox(float2 uv, float2 uvMin, float2 uvMax, float2 halfTexel) {
    float2 inBox = step(uvMin, uv) * step(uv, uvMax);
    float2 safeUv = clamp(uv, uvMin + halfTexel, uvMax - halfTexel);
    float a = g_Texture.SampleLevel(g_Sampler, safeUv, 0.0).a;
    return a * inBox.x * inBox.y;
}

float evalDilatedSdf(
    float2 uv, float2 uvMin, float2 uvMax, float2 dxUv, float2 dyUv,
    float2 halfTexel, float targetPx, float singleTapMax) {
    float sd = sampleSdfInBox(uv, uvMin, uvMax, halfTexel);
    [branch]
    if (targetPx > singleTapMax) {
        float extraPx = targetPx - singleTapMax;
        float2 d1 = dxUv * extraPx;
        float2 d2 = dyUv * extraPx;
        float2 d3 = (d1 + d2) * 0.70710678;
        float2 d4 = (d1 - d2) * 0.70710678;
        sd = max(sd, sampleSdfInBox(uv + d1, uvMin, uvMax, halfTexel));
        sd = max(sd, sampleSdfInBox(uv - d1, uvMin, uvMax, halfTexel));
        sd = max(sd, sampleSdfInBox(uv + d2, uvMin, uvMax, halfTexel));
        sd = max(sd, sampleSdfInBox(uv - d2, uvMin, uvMax, halfTexel));
        sd = max(sd, sampleSdfInBox(uv + d3, uvMin, uvMax, halfTexel));
        sd = max(sd, sampleSdfInBox(uv - d3, uvMin, uvMax, halfTexel));
        sd = max(sd, sampleSdfInBox(uv + d4, uvMin, uvMax, halfTexel));
        sd = max(sd, sampleSdfInBox(uv - d4, uvMin, uvMax, halfTexel));
        [branch]
        if (extraPx > 0.85) {
            float2 h1 = d1 * 0.5;
            float2 h2 = d2 * 0.5;
            sd = max(sd, sampleSdfInBox(uv + h1, uvMin, uvMax, halfTexel));
            sd = max(sd, sampleSdfInBox(uv - h1, uvMin, uvMax, halfTexel));
            sd = max(sd, sampleSdfInBox(uv + h2, uvMin, uvMax, halfTexel));
            sd = max(sd, sampleSdfInBox(uv - h2, uvMin, uvMax, halfTexel));
        }
        [branch]
        if (extraPx > 1.70) {
            float2 h3 = d3 * 0.5;
            float2 h4 = d4 * 0.5;
            sd = max(sd, sampleSdfInBox(uv + h3, uvMin, uvMax, halfTexel));
            sd = max(sd, sampleSdfInBox(uv - h3, uvMin, uvMax, halfTexel));
            sd = max(sd, sampleSdfInBox(uv + h4, uvMin, uvMax, halfTexel));
            sd = max(sd, sampleSdfInBox(uv - h4, uvMin, uvMax, halfTexel));
        }
    }
    return sd;
}

// -----------------------------------------------------------------------------
// 3. FontEdgePS (Text outline / drop shadow pass)
// -----------------------------------------------------------------------------
float4 PS_FontEdge(
    float4 svPos    : SV_POSITION,
    float4 color    : COLOR0,
    float4 chanMask : COLOR1,
    float2 uv       : TEXCOORD0,
    float2 uvMin    : TEXCOORD1,
    float2 uvMax    : TEXCOORD2,
    float4 edgeOff  : TEXCOORD3
) : SV_TARGET {
    float2 dxUv = ddx_fine(uv);
    float2 dyUv = ddy_fine(uv);
    bool mtsdf = isMtsdfAtlas();

    [branch]
    if (mtsdf) {
        [branch]
        if (OUTLINE_MAX_PX <= 0.005) {
            return float4(color.rgb, 0.0);
        }

        uint tw, th;
        g_Texture.GetDimensions(tw, th);
        float2 texSize = float2(tw, th);
        float2 halfTexel = 0.5 / texSize;
        float enableFade = smoothstep(0.0, 0.20, OUTLINE_MAX_PX);

        if (chanMask.x > 0.5) {
            float texelsPerPx = calcTexelsPerPx(dxUv, dyUv, texSize);
            float spr = max(PX_RANGE / texelsPerPx, 1.0);
            float singleTapMax = max(0.0, spr * (EDGE_THRESHOLD - 0.04) - 0.50);
            float sd = evalDilatedSdf(uv, uvMin, uvMax, dxUv, dyUv, halfTexel, OUTLINE_MAX_PX, singleTapMax);
            float effOutline = min(OUTLINE_MAX_PX, singleTapMax);
            float distPx = spr * (sd - EDGE_THRESHOLD) + effOutline;
            float floorGate = smoothstep(0.01, 0.06, sd);
            float alpha = saturate(distPx * 0.90 + 0.5) * floorGate * enableFade;
            return float4(color.rgb, alpha * color.a);
        }

        float r = clamp(OUTLINE_MAX_PX, 0.0, 2.5);
        float2 d1 = dxUv * r;
        float2 d2 = dyUv * r;
        float2 d3 = (d1 + d2) * 0.70710678;
        float2 d4 = (d1 - d2) * 0.70710678;
        float acc = 0.0;
        acc += sampleVanillaBox(uv - d1, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv + d1, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv - d2, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv + d2, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv - d3, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv + d3, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv - d4, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv + d4, uvMin, uvMax, chanMask);
        [branch]
        if (r > 1.25) {
            acc = max(acc, sampleVanillaBox(uv - d1 * 0.5, uvMin, uvMax, chanMask) * 2.5);
            acc = max(acc, sampleVanillaBox(uv + d1 * 0.5, uvMin, uvMax, chanMask) * 2.5);
            acc = max(acc, sampleVanillaBox(uv - d2 * 0.5, uvMin, uvMax, chanMask) * 2.5);
            acc = max(acc, sampleVanillaBox(uv + d2 * 0.5, uvMin, uvMax, chanMask) * 2.5);
        }
        acc += sampleVanillaBox(uv,      uvMin, uvMax, chanMask) * 2.0;
        float alphaIcon = saturate(acc * 0.45) * enableFade;
        return float4(color.rgb, alphaIcon * color.a);
    }

    float2 vd1 = float2(edgeOff.x, 0.0);
    float2 vd2 = float2(0.0, edgeOff.x);
    float2 vd3 = float2(edgeOff.z, edgeOff.z);
    float2 vd4 = float2(edgeOff.z, edgeOff.w);
    float vacc = 0.0;
    vacc += sampleVanillaBox(uv - vd1, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv + vd1, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv - vd2, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv + vd2, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv - vd3, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv + vd3, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv - vd4, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv + vd4, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv,       uvMin, uvMax, chanMask) * 2.0;
    float valpha = saturate(vacc * 0.45);
    return float4(color.rgb, valpha * color.a);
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
    float2 dxUv = ddx_fine(uv);
    float2 dyUv = ddy_fine(uv);
    bool mtsdf = isMtsdfAtlas();

    [branch]
    if (mtsdf) {
        [branch]
        if (OUTLINE_MAX_PX <= 0.005) {
            return float4(color.rgb, 0.0);
        }

        uint tw, th;
        g_Texture.GetDimensions(tw, th);
        float2 texSize = float2(tw, th);
        float2 halfTexel = 0.5 / texSize;
        float enableFade = smoothstep(0.0, 0.20, OUTLINE_MAX_PX);

        if (chanMask.x > 0.5) {
            float texelsPerPx = calcTexelsPerPx(dxUv, dyUv, texSize);
            float spr = max(PX_RANGE / texelsPerPx, 1.0);
            float glowPx = min(OUTLINE_MAX_PX * 1.45, 3.6);
            float singleTapMax = max(0.0, spr * (EDGE_THRESHOLD - 0.04) - 0.50);
            float sd = evalDilatedSdf(uv, uvMin, uvMax, dxUv, dyUv, halfTexel, glowPx, singleTapMax);
            float effRadius = max(min(glowPx, singleTapMax), 0.25);
            float distPx = spr * (sd - EDGE_THRESHOLD);
            float floorGate = smoothstep(0.01, 0.06, sd);
            float alpha = smoothstep(-effRadius, 0.5, distPx) * floorGate * enableFade;
            return float4(color.rgb, alpha * color.a);
        }

        float r = clamp(OUTLINE_MAX_PX * 1.45, 0.0, 3.0);
        float2 d1 = dxUv * r;
        float2 d2 = dyUv * r;
        float2 d3 = (d1 + d2) * 0.70710678;
        float2 d4 = (d1 - d2) * 0.70710678;
        float acc = 0.0;
        acc += sampleVanillaBox(uv - d1, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv + d1, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv - d2, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv + d2, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv - d3, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv + d3, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv - d4, uvMin, uvMax, chanMask);
        acc += sampleVanillaBox(uv + d4, uvMin, uvMax, chanMask);
        [branch]
        if (r > 1.35) {
            acc = max(acc, sampleVanillaBox(uv - d1 * 0.5, uvMin, uvMax, chanMask) * 2.5);
            acc = max(acc, sampleVanillaBox(uv + d1 * 0.5, uvMin, uvMax, chanMask) * 2.5);
            acc = max(acc, sampleVanillaBox(uv - d2 * 0.5, uvMin, uvMax, chanMask) * 2.5);
            acc = max(acc, sampleVanillaBox(uv + d2 * 0.5, uvMin, uvMax, chanMask) * 2.5);
        }
        return float4(color.rgb, saturate(acc * 0.25) * enableFade * color.a);
    }

    float2 vd1 = float2(edgeOff.y, 0.0);
    float2 vd2 = float2(0.0, edgeOff.y);
    float2 vd3 = float2(edgeOff.z, edgeOff.z);
    float2 vd4 = float2(edgeOff.z, edgeOff.w);
    float vacc = 0.0;
    vacc += sampleVanillaBox(uv - vd1, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv + vd1, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv - vd2, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv + vd2, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv - vd3, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv + vd3, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv - vd4, uvMin, uvMax, chanMask);
    vacc += sampleVanillaBox(uv + vd4, uvMin, uvMax, chanMask);
    return float4(color.rgb, saturate(vacc * 0.25) * color.a);
}

// -----------------------------------------------------------------------------
// 5. Subpixel Vertex Shaders (DX11 vs_5_0) — FontVS / FontEmbossVS / FontHighlightVS / FontEdgeVS / FontGlareVS
// -----------------------------------------------------------------------------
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
