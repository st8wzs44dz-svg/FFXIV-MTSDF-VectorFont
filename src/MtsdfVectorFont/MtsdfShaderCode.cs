using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FfxivMtsdfShared;

internal unsafe static class MtsdfShaderCode
{
    public const uint SHCD_TYPE = 0x73686364; // 'shcd'
    public const int SHADER_CACHE_FORMAT_VERSION = 4;

    private static float ClampFinite(float v, float min, float max, float fallback) =>
        float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    public static string ComputeShaderCacheKey(
        float pxRange, float edgeThreshold, float outlinePx, float oledContrast, float smallBoost,
        bool subpixelVs, bool enableRgss)
    {
        pxRange       = ClampFinite(pxRange, 4.0f, 20.0f, 12.0f);
        edgeThreshold = ClampFinite(edgeThreshold, 0.35f, 0.60f, 0.492f);
        outlinePx     = ClampFinite(outlinePx, 0.0f, 3.0f, 1.35f);
        oledContrast  = ClampFinite(oledContrast, 0.0f, 0.60f, 0.26f);
        smallBoost    = ClampFinite(smallBoost, 0.0f, 1.0f, 0.65f);

        string canonical = string.Create(CultureInfo.InvariantCulture,
            $"v{SHADER_CACHE_FORMAT_VERSION}|pr={pxRange:0.0000}|et={edgeThreshold:0.0000}|ol={outlinePx:0.0000}|oc={oledContrast:0.0000}|sb={smallBoost:0.0000}|vs={(subpixelVs ? 1 : 0)}|rgss={(enableRgss ? 1 : 0)}");
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash);
    }

    public static readonly (string PascalPath, string LowerPath, string EntryPoint, string FileName, bool IsVs)[] Targets =
    [
        ("shader/sm5/shcd/FontPS.shcd",          "shader/sm5/shcd/fontps.shcd",          "PS_FontMain",      "fontps.shcd",          false),
        ("shader/sm5/shcd/FontEmbossPS.shcd",    "shader/sm5/shcd/fontembossps.shcd",    "PS_FontMain",      "fontembossps.shcd",    false),
        ("shader/sm5/shcd/FontHighlightPS.shcd", "shader/sm5/shcd/fonthighlightps.shcd", "PS_FontHighlight", "fonthighlightps.shcd", false),
        ("shader/sm5/shcd/FontEdgePS.shcd",      "shader/sm5/shcd/fontedgeps.shcd",      "PS_FontEdge",      "fontedgeps.shcd",      false),
        ("shader/sm5/shcd/FontGlarePS.shcd",     "shader/sm5/shcd/fontglareps.shcd",     "PS_FontGlare",     "fontglareps.shcd",     false),
        ("shader/sm5/shcd/FontVS.shcd",          "shader/sm5/shcd/fontvs.shcd",          "VS_FontMain",      "fontvs.shcd",          true),
        ("shader/sm5/shcd/FontEmbossVS.shcd",    "shader/sm5/shcd/fontembossvs.shcd",    "VS_FontMain",      "fontembossvs.shcd",    true),
        ("shader/sm5/shcd/FontHighlightVS.shcd", "shader/sm5/shcd/fonthighlightvs.shcd", "VS_FontMain",      "fonthighlightvs.shcd", true),
        ("shader/sm5/shcd/FontEdgeVS.shcd",      "shader/sm5/shcd/fontedgevs.shcd",      "VS_FontEdge",      "fontedgevs.shcd",      true),
        ("shader/sm5/shcd/FontGlareVS.shcd",     "shader/sm5/shcd/fontglarevs.shcd",     "VS_FontEdge",      "fontglarevs.shcd",     true),
    ];

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
    private static extern int D3DCompile(
        byte* pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        void* pDefines,
        void* pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        nint* ppCode,
        nint* ppErrorMsgs);

    public static byte[] CompileHlslToDxbc(byte[] hlslBytes, string entryPoint, string targetProfile)
    {
        nint codePtr = 0;
        nint errPtr  = 0;
        try
        {
            fixed (byte* pSrc = hlslBytes)
            {
                // D3DCOMPILE_OPTIMIZATION_LEVEL3 = (1 << 15) = 0x8000
                int hr = D3DCompile(pSrc, (nuint)hlslBytes.Length, "ffxiv_mtsdf_font.hlsl",
                    null, null, entryPoint, targetProfile, 0x8000, 0, &codePtr, &errPtr);
                if (hr < 0 || codePtr == 0)
                {
                    string msg = errPtr != 0
                        ? GetBlobString(errPtr)
                        : $"hr=0x{hr:X8}";
                    throw new InvalidOperationException($"D3DCompile({entryPoint}, {targetProfile}) failed: {msg}");
                }
                return GetBlobBytes(codePtr);
            }
        }
        finally
        {
            if (codePtr != 0) Marshal.Release(codePtr);
            if (errPtr  != 0) Marshal.Release(errPtr);
        }
    }

    private static byte[] GetBlobBytes(nint blobPtr)
    {
        var vtbl = *(nint**)blobPtr;
        var getPtr  = (delegate* unmanaged[Stdcall]<nint, nint>)vtbl[3];
        var getSize = (delegate* unmanaged[Stdcall]<nint, nuint>)vtbl[4];
        int sz = (int)getSize(blobPtr);
        byte[] dst = new byte[sz];
        Marshal.Copy(getPtr(blobPtr), dst, 0, sz);
        return dst;
    }

    private static string GetBlobString(nint blobPtr)
    {
        byte[] b = GetBlobBytes(blobPtr);
        return Encoding.UTF8.GetString(b);
    }

    public static byte[] PackShcd(byte[] tmpl, byte[] dxbc, string fileName)
    {
        if (tmpl == null || tmpl.Length < 0x58)
            throw new InvalidDataException($"{fileName} 模板数据长度异常");

        int dxbcOff = -1;
        for (int i = 0; i <= tmpl.Length - 4; i++)
        {
            if (tmpl[i] == 'D' && tmpl[i + 1] == 'X' && tmpl[i + 2] == 'B' && tmpl[i + 3] == 'C')
            {
                dxbcOff = i;
                break;
            }
        }
        if (dxbcOff != 0x4C && dxbcOff != 0x54)
            throw new InvalidDataException($"{fileName} 模板 DXBC 偏移异常: 0x{dxbcOff:X}");
        if (dxbcOff + 28 > tmpl.Length)
            throw new InvalidDataException($"{fileName} 模板 DXBC 头截断: 0x{dxbcOff:X}");

        int oldDxbcSz = BitConverter.ToInt32(tmpl, dxbcOff + 24);
        if (oldDxbcSz <= 0 || dxbcOff + oldDxbcSz > tmpl.Length)
            throw new InvalidDataException($"{fileName} 模板 DXBC 大小异常: {oldDxbcSz}");
        byte[] header = tmpl[..dxbcOff];
        byte[] tail   = tmpl[(dxbcOff + oldDxbcSz)..];

        int newStringsOff = dxbcOff + dxbc.Length;
        int newTotalLen   = newStringsOff + tail.Length;
        int newBlobLen    = (dxbcOff - 0x4C) + dxbc.Length; // VS containers hold 8B attrs at 0x4C..0x53 before DXBC
        BitConverter.TryWriteBytes(header.AsSpan(0x0C), (uint)newTotalLen);
        BitConverter.TryWriteBytes(header.AsSpan(0x14), (uint)newStringsOff);
        BitConverter.TryWriteBytes(header.AsSpan(0x1C), (uint)newBlobLen);

        byte[] packed = new byte[newTotalLen];
        Buffer.BlockCopy(header, 0, packed, 0, header.Length);
        Buffer.BlockCopy(dxbc,   0, packed, dxbcOff, dxbc.Length);
        Buffer.BlockCopy(tail,   0, packed, newStringsOff, tail.Length);
        return packed;
    }

    public static void ExportShcdFromVanillaDir(
        string vanillaDir, string outShaderDir,
        float pxRange, float edgeThreshold, float outlinePx, float oledContrast, float smallBoost, bool subpixelVs, bool enableRgss = true)
    {
        Directory.CreateDirectory(outShaderDir);
        byte[] psBytes = Encoding.UTF8.GetBytes(GeneratePsHlslSource(pxRange, edgeThreshold, outlinePx, oledContrast, smallBoost, enableRgss));
        byte[] vsBytes = Encoding.UTF8.GetBytes(GenerateVsHlslSource());
        var compiled = new Dictionary<string, byte[]>();

        foreach (var (pascalPath, _, entry, fileName, isVs) in Targets)
        {
            if (isVs && !subpixelVs) continue;
            if (!compiled.TryGetValue(entry, out var dxbc))
            {
                dxbc = CompileHlslToDxbc(isVs ? vsBytes : psBytes, entry, isVs ? "vs_5_0" : "ps_5_0");
                compiled[entry] = dxbc;
            }
            string tmplName = Path.GetFileName(pascalPath);
            byte[] tmpl = File.ReadAllBytes(Path.Combine(vanillaDir, tmplName));
            File.WriteAllBytes(Path.Combine(outShaderDir, fileName), PackShcd(tmpl, dxbc, fileName));
        }
    }

    public static string GeneratePsHlslSource(
        float pxRange, float edgeThreshold, float outlinePx, float oledContrast, float smallBoost, bool enableRgss = true)
    {
        pxRange       = ClampFinite(pxRange, 4.0f, 20.0f, 12.0f);
        edgeThreshold = ClampFinite(edgeThreshold, 0.35f, 0.60f, 0.492f);
        outlinePx     = ClampFinite(outlinePx, 0.0f, 3.0f, 1.35f);
        oledContrast  = ClampFinite(oledContrast, 0.0f, 0.60f, 0.26f);
        smallBoost    = ClampFinite(smallBoost, 0.0f, 1.0f, 0.65f);

        static string F(float v) => v.ToString("0.0000", CultureInfo.InvariantCulture);
        return $$"""
        Texture2D    g_Texture : register(t0);
        SamplerState g_Sampler : register(s0);

        static const float PX_RANGE       = {{F(pxRange)}};
        static const float EDGE_THRESHOLD = {{F(edgeThreshold)}};
        static const float OUTLINE_MAX_PX = {{F(outlinePx)}};
        static const float OLED_CONTRAST  = {{F(oledContrast)}};
        static const float SMALL_BOOST    = {{F(smallBoost)}};
        static const float ENABLE_RGSS    = {{F(enableRgss ? 1.0f : 0.0f)}};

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
        // Endpoints 0.0 & 1.0 stay strictly invariant, zero pow()/log2/exp2 transcendentals!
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

        float sampleCorrectedSdf(float4 t, float smallFactor) {
            float sdMsdf = median3(t.r, t.g, t.b);
            float sdTrue = t.a;
            float errBlend = smoothstep(0.12, 0.24, abs(sdMsdf - sdTrue));
            return lerp(sdMsdf, sdTrue, max(smallFactor * 0.10, errBlend));
        }

        float evalMtsdfCoverage(float2 uv, float2 dxUv, float2 dyUv, float2 texSize, float3 finalRgb) {
            float texelsPerPx = calcTexelsPerPx(dxUv, dyUv, texSize);
            // Smoothly kicks in above 1.35x minification (120/140/180 UI tiers on 1080p/2K/4K), strictly 0 at 1:1 (360/combat).
            float smallFactor = smoothstep(1.35, 3.00, texelsPerPx);
            float spr = max(PX_RANGE / texelsPerPx, 1.0);
            float opticalBiasPx = smallFactor * (0.07 * SMALL_BOOST);

            float a;
            [branch]
            if (ENABLE_RGSS > 0.5 && texelsPerPx > 1.55) {
                float rgssScale = min(1.0, 1.40 / max(texelsPerPx * 0.375, 1e-4));
                float2 sdx = dxUv * rgssScale;
                float2 sdy = dyUv * rgssScale;
                float aaHalfSub = lerp(0.50, 0.28, smallFactor * SMALL_BOOST);
                float inv2Aa = 0.5 / aaHalfSub;

                float4 t0 = g_Texture.SampleLevel(g_Sampler, uv + sdx * 0.125 + sdy * 0.375, 0.0);
                float4 t1 = g_Texture.SampleLevel(g_Sampler, uv - sdx * 0.125 - sdy * 0.375, 0.0);
                float4 t2 = g_Texture.SampleLevel(g_Sampler, uv + sdx * 0.375 - sdy * 0.125, 0.0);
                float4 t3 = g_Texture.SampleLevel(g_Sampler, uv - sdx * 0.375 + sdy * 0.125, 0.0);

                float sd0 = sampleCorrectedSdf(t0, smallFactor);
                float sd1 = sampleCorrectedSdf(t1, smallFactor);
                float sd2 = sampleCorrectedSdf(t2, smallFactor);
                float sd3 = sampleCorrectedSdf(t3, smallFactor);

                float c0 = saturate(((sd0 - EDGE_THRESHOLD) * spr + opticalBiasPx) * inv2Aa + 0.5);
                float c1 = saturate(((sd1 - EDGE_THRESHOLD) * spr + opticalBiasPx) * inv2Aa + 0.5);
                float c2 = saturate(((sd2 - EDGE_THRESHOLD) * spr + opticalBiasPx) * inv2Aa + 0.5);
                float c3 = saturate(((sd3 - EDGE_THRESHOLD) * spr + opticalBiasPx) * inv2Aa + 0.5);
                a = 0.25 * (c0 + c1 + c2 + c3);
            } else {
                float4 texel = g_Texture.SampleLevel(g_Sampler, uv, 0.0);
                float sd = sampleCorrectedSdf(texel, smallFactor);
                float aaHalf = lerp(0.50, 0.36, smallFactor * SMALL_BOOST);
                a = saturate(((sd - EDGE_THRESHOLD) * spr + opticalBiasPx) / (2.0 * aaHalf) + 0.5);
            }

            return applyOpticalContrast(a, finalRgb);
        }

        // 4-tap RGSS supersampling when minified PUA icons / preserved symbols (>1.5x downscale) sit on MTSDF atlases.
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
                    float alpha = evalMtsdfCoverage(uv, dxUv, dyUv, texSize, color.rgb);
                    return float4(color.rgb, alpha * color.a);
                }
                float va = sampleAtlasVanillaCrisp(uv, dxUv, dyUv, texSize, chanMask);
                return float4(color.rgb, va * color.a);
            }

            float a = dot(g_Texture.SampleLevel(g_Sampler, uv, 0.0), chanMask);
            return float4(color.rgb, a * color.a);
        }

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
                    float alpha = evalMtsdfCoverage(uv, dxUv, dyUv, texSize, finalRgb);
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
                    float smallFactor = smoothstep(1.35, 3.00, texelsPerPx);
                    float opticalBiasPx = smallFactor * (0.07 * SMALL_BOOST);
                    float spr = max(PX_RANGE / texelsPerPx, 1.0);
                    float singleTapMax = max(0.0, spr * (EDGE_THRESHOLD - 0.04) - 0.50);
                    float edgeSlope = lerp(1.00, 1.28, smallFactor * SMALL_BOOST);

                    float alpha;
                    [branch]
                    if (OUTLINE_MAX_PX <= singleTapMax) {
                        [branch]
                        if (ENABLE_RGSS > 0.5 && texelsPerPx > 1.55) {
                            float rgssScale = min(1.0, 1.40 / max(texelsPerPx * 0.375, 1e-4));
                            float2 sdx = dxUv * rgssScale;
                            float2 sdy = dyUv * rgssScale;

                            float sd0 = sampleSdfInBox(uv + sdx * 0.125 + sdy * 0.375, uvMin, uvMax, halfTexel);
                            float sd1 = sampleSdfInBox(uv - sdx * 0.125 - sdy * 0.375, uvMin, uvMax, halfTexel);
                            float sd2 = sampleSdfInBox(uv + sdx * 0.375 - sdy * 0.125, uvMin, uvMax, halfTexel);
                            float sd3 = sampleSdfInBox(uv - sdx * 0.375 + sdy * 0.125, uvMin, uvMax, halfTexel);

                            float c0 = saturate((spr * (sd0 - EDGE_THRESHOLD) + OUTLINE_MAX_PX + opticalBiasPx) * edgeSlope + 0.5) * smoothstep(0.01, 0.06, sd0);
                            float c1 = saturate((spr * (sd1 - EDGE_THRESHOLD) + OUTLINE_MAX_PX + opticalBiasPx) * edgeSlope + 0.5) * smoothstep(0.01, 0.06, sd1);
                            float c2 = saturate((spr * (sd2 - EDGE_THRESHOLD) + OUTLINE_MAX_PX + opticalBiasPx) * edgeSlope + 0.5) * smoothstep(0.01, 0.06, sd2);
                            float c3 = saturate((spr * (sd3 - EDGE_THRESHOLD) + OUTLINE_MAX_PX + opticalBiasPx) * edgeSlope + 0.5) * smoothstep(0.01, 0.06, sd3);
                            alpha = 0.25 * (c0 + c1 + c2 + c3) * enableFade;
                        } else {
                            float sd = sampleSdfInBox(uv, uvMin, uvMax, halfTexel);
                            float distPx = spr * (sd - EDGE_THRESHOLD) + OUTLINE_MAX_PX + opticalBiasPx;
                            float floorGate = smoothstep(0.01, 0.06, sd);
                            alpha = saturate(distPx * edgeSlope + 0.5) * floorGate * enableFade;
                        }
                    } else {
                        float sd = evalDilatedSdf(uv, uvMin, uvMax, dxUv, dyUv, halfTexel, OUTLINE_MAX_PX, singleTapMax);
                        float effOutline = min(OUTLINE_MAX_PX, singleTapMax);
                        float distPx = spr * (sd - EDGE_THRESHOLD) + effOutline + opticalBiasPx;
                        float floorGate = smoothstep(0.01, 0.06, sd);
                        alpha = saturate(distPx * edgeSlope + 0.5) * floorGate * enableFade;
                    }
                    return float4(color.rgb, alpha * color.a);
                }

                // Uniform screen-space outline thickness for PUA icons & preserved symbols on MTSDF atlases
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
                    float smallFactor = smoothstep(1.35, 3.00, texelsPerPx);
                    float opticalBiasPx = smallFactor * (0.07 * SMALL_BOOST);
                    float spr = max(PX_RANGE / texelsPerPx, 1.0);
                    float glowPx = min(OUTLINE_MAX_PX * 1.45, 3.6);
                    float singleTapMax = max(0.0, spr * (EDGE_THRESHOLD - 0.04) - 0.50);
                    float sd = evalDilatedSdf(uv, uvMin, uvMax, dxUv, dyUv, halfTexel, glowPx, singleTapMax);
                    float effRadius = max(min(glowPx, singleTapMax), 0.25);
                    float distPx = spr * (sd - EDGE_THRESHOLD) + opticalBiasPx;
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
        """;
    }

    public static string GenerateVsHlslSource() => """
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
        """;
}
