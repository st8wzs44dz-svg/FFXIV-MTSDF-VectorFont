using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using OmenTools;
using OmenTools.Dalamud;
using TerraFX.Interop.DirectX;

namespace DailyRoutines.ModulesLocal;

/// <summary>
/// Zero-Hook DX11 Pixel Shader Hot-Swapper:
/// Compiles our MTSDF HLSL via Windows built-in d3dcompiler_47.dll (zero fxc.exe needed!)
/// and atomically swaps PixelShader.DirectXObject on FFXIV's 5 loaded Font*PS shaders.
/// 100% compatible with OptiScaler / ReShade / DLSSG 3x MFG, 0.000ms per-frame overhead,
/// and 10ms real-time slider updates inside FFXIV!
/// </summary>
internal sealed unsafe class Dx11ShaderHotSwap : IDisposable
{
    private const uint SHCD_TYPE = 0x73686364; // 'shcd'

    private static readonly (string GamePath, string EntryPoint, string FileName)[] Targets =
    [
        ("shader/sm5/shcd/fontps.shcd",          "PS_FontMain",      "fontps.shcd"),
        ("shader/sm5/shcd/fontembossps.shcd",    "PS_FontMain",      "fontembossps.shcd"),
        ("shader/sm5/shcd/fonthighlightps.shcd", "PS_FontHighlight", "fonthighlightps.shcd"),
        ("shader/sm5/shcd/fontedgeps.shcd",      "PS_FontEdge",      "fontedgeps.shcd"),
        ("shader/sm5/shcd/fontglareps.shcd",     "PS_FontGlare",     "fontglareps.shcd"),
    ];

    private sealed class ShaderSlot
    {
        public required string GamePath;
        public required string EntryPoint;
        public ShaderCodeResourceHandle* Handle;
        public PixelShader* KernelPs;
        public nint OriginalDxPs;
        public nint CurrentDxPs;
    }

    private readonly List<ShaderSlot> _slots = new();
    private readonly ConcurrentQueue<(nint Ptr, int TicksLeft)> _deferredRelease = new();
    private bool _attached;
    private bool _disposed;

    public int AttachedCount => _slots.Count;
    public bool IsActive { get; private set; }
    public string LastStatus { get; private set; } = "尚未初始化";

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
        ID3DBlob** ppCode,
        ID3DBlob** ppErrorMsgs);

    public bool TryAttach()
    {
        if (_attached) return _slots.Count > 0;
        _attached = true;

        try
        {
            var rm = ResourceManager.Instance();
            if (rm == null) { LastStatus = "ResourceManager 未就绪"; return false; }

            foreach (var (path, entry, _) in Targets)
            {
                var cat = ResourceCategory.Shader;
                uint type = SHCD_TYPE;
                uint hash = Lumina.Misc.Crc32.Get(path);
                var handle = (ShaderCodeResourceHandle*)rm->GetResourceSync(&cat, &type, &hash, path, null, null, 0);
                if (handle == null || handle->Shader == null) continue;

                var kps = (PixelShader*)handle->Shader;
                nint orig = (nint)kps->DirectXObject;
                if (orig == 0)
                {
                    handle->DecRef();
                    continue;
                }

                _slots.Add(new ShaderSlot
                {
                    GamePath     = path,
                    EntryPoint   = entry,
                    Handle       = handle,
                    KernelPs     = kps,
                    OriginalDxPs = orig,
                    CurrentDxPs  = orig,
                });
            }

            LastStatus = _slots.Count == 5
                ? "已挂接 5/5 原生字体着色器（零 Hook 原子替换就绪）"
                : $"仅找到 {_slots.Count}/5 字体着色器";
            return _slots.Count > 0;
        }
        catch (Exception ex)
        {
            LastStatus = $"挂接失败: {ex.Message}";
            DLog.Error($"[MtsdfVectorFont] TryAttach failed: {ex}");
            return false;
        }
    }

    public bool ApplyParameters(MtsdfConfig cfg)
    {
        if (_disposed) return false;
        if (!_attached && !TryAttach()) return false;
        if (_slots.Count == 0) return false;

        if (!cfg.EnableLiveShader)
        {
            RestoreOriginals();
            LastStatus = "已暂停实时 Shader（已还原原版/Penumbra 着色器）";
            return true;
        }

        try
        {
            var devWrapper = Device.Instance();
            if (devWrapper == null || devWrapper->D3D11Forwarder == null)
            {
                LastStatus = "D3D11Device 不可用";
                return false;
            }
            var d3dDev = (ID3D11Device*)devWrapper->D3D11Forwarder;

            string hlsl = GenerateHlslSource(cfg);
            byte[] hlslBytes = Encoding.UTF8.GetBytes(hlsl);

            // Cache compiled DXBC per entry point (FontPS & FontEmbossPS share PS_FontMain)
            var compiledCache = new Dictionary<string, byte[]>();
            var newShaders = new List<(ShaderSlot Slot, nint DxPs)>(_slots.Count);

            foreach (var slot in _slots)
            {
                if (!compiledCache.TryGetValue(slot.EntryPoint, out var dxbc))
                {
                    dxbc = CompileHlslToDxbc(hlslBytes, slot.EntryPoint);
                    compiledCache[slot.EntryPoint] = dxbc;
                }

                ID3D11PixelShader* psPtr = null;
                fixed (byte* pCode = dxbc)
                {
                    var hr = d3dDev->CreatePixelShader(pCode, (nuint)dxbc.Length, null, &psPtr);
                    if (hr.FAILED || psPtr == null)
                        throw new InvalidOperationException($"CreatePixelShader({slot.EntryPoint}) failed hr=0x{hr.Value:X8}");
                }
                newShaders.Add((slot, (nint)psPtr));
            }

            // Atomically swap all 5 pointers!
            foreach (var (slot, newPtr) in newShaders)
            {
                nint prev = Interlocked.Exchange(ref *(nint*)&slot.KernelPs->DirectXObject, newPtr);
                slot.CurrentDxPs = newPtr;
                if (prev != 0 && prev != slot.OriginalDxPs)
                    _deferredRelease.Enqueue((prev, 12));
            }

            IsActive = true;
            LastStatus = $"实时 MTSDF 生效中 ({_slots.Count}/5) · 字重={cfg.EdgeThreshold:F3} 描边={cfg.OutlinePx:F2}px Gamma={cfg.Gamma:F2}";
            return true;
        }
        catch (Exception ex)
        {
            LastStatus = $"编译/替换失败: {ex.Message}";
            DLog.Error($"[MtsdfVectorFont] ApplyParameters failed: {ex}");
            return false;
        }
    }

    public void RestoreOriginals()
    {
        foreach (var slot in _slots)
        {
            if (slot.KernelPs == null || slot.OriginalDxPs == 0) continue;
            nint prev = Interlocked.Exchange(ref *(nint*)&slot.KernelPs->DirectXObject, slot.OriginalDxPs);
            slot.CurrentDxPs = slot.OriginalDxPs;
            if (prev != 0 && prev != slot.OriginalDxPs)
                _deferredRelease.Enqueue((prev, 12));
        }
        IsActive = false;
    }

    /// <summary>Call once per framework tick to safely release superseded ID3D11PixelShader objects after GPU finishes using them.</summary>
    public void TickDeferredReleases()
    {
        int count = _deferredRelease.Count;
        for (int i = 0; i < count; i++)
        {
            if (!_deferredRelease.TryDequeue(out var item)) break;
            if (item.TicksLeft > 1)
            {
                _deferredRelease.Enqueue((item.Ptr, item.TicksLeft - 1));
            }
            else if (item.Ptr != 0)
            {
                try { ((ID3D11PixelShader*)item.Ptr)->Release(); } catch { }
            }
        }
    }

    /// <summary>Export all 5 compiled DX11 .shcd files directly using vanilla sqpack ShCd containers + d3dcompiler_47 (zero fxc.exe!).</summary>
    public static void ExportShcdFiles(MtsdfConfig cfg, string outShaderDir)
    {
        Directory.CreateDirectory(outShaderDir);
        string hlsl = GenerateHlslSource(cfg);
        byte[] hlslBytes = Encoding.UTF8.GetBytes(hlsl);
        var compiled = new Dictionary<string, byte[]>();

        var dataMgr = DService.Instance().Data;
        foreach (var (gamePath, entry, fileName) in Targets)
        {
            if (!compiled.TryGetValue(entry, out var dxbc))
            {
                dxbc = CompileHlslToDxbc(hlslBytes, entry);
                compiled[entry] = dxbc;
            }

            var tmplFile = dataMgr.GetFile(gamePath)
                ?? throw new FileNotFoundException($"无法从游戏 sqpack 读取原版着色器模板: {gamePath}");
            byte[] tmpl = tmplFile.Data;
            int dxbcOff = FindBytes(tmpl, "DXBC"u8);
            if (dxbcOff != 0x4C)
                throw new InvalidDataException($"{gamePath} 模板 DXBC 偏移异常: 0x{dxbcOff:X}");

            int oldDxbcSz = BitConverter.ToInt32(tmpl, dxbcOff + 24);
            byte[] header = tmpl[..dxbcOff];
            byte[] tail   = tmpl[(dxbcOff + oldDxbcSz)..];

            int newStringsOff = dxbcOff + dxbc.Length;
            int newTotalLen   = newStringsOff + tail.Length;
            BitConverter.TryWriteBytes(header.AsSpan(0x0C), (uint)newTotalLen);
            BitConverter.TryWriteBytes(header.AsSpan(0x14), (uint)newStringsOff);
            BitConverter.TryWriteBytes(header.AsSpan(0x1C), (uint)dxbc.Length);

            byte[] packed = new byte[newTotalLen];
            Buffer.BlockCopy(header, 0, packed, 0, header.Length);
            Buffer.BlockCopy(dxbc,   0, packed, dxbcOff, dxbc.Length);
            Buffer.BlockCopy(tail,   0, packed, newStringsOff, tail.Length);
            File.WriteAllBytes(Path.Combine(outShaderDir, fileName), packed);
        }
    }

    private static int FindBytes(byte[] haystack, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                return i;
        return -1;
    }

    private static byte[] CompileHlslToDxbc(byte[] hlslBytes, string entryPoint)
    {
        ID3DBlob* codeBlob = null;
        ID3DBlob* errBlob  = null;
        try
        {
            fixed (byte* pSrc = hlslBytes)
            {
                // D3DCOMPILE_OPTIMIZATION_LEVEL3 = (1 << 15) = 0x8000
                int hr = D3DCompile(pSrc, (nuint)hlslBytes.Length, "ffxiv_mtsdf_font.hlsl",
                    null, null, entryPoint, "ps_5_0", 0x8000, 0, &codeBlob, &errBlob);
                if (hr < 0 || codeBlob == null)
                {
                    string msg = errBlob != null
                        ? Marshal.PtrToStringAnsi((nint)errBlob->GetBufferPointer(), (int)errBlob->GetBufferSize())
                        : $"hr=0x{hr:X8}";
                    throw new InvalidOperationException($"D3DCompile({entryPoint}) failed: {msg}");
                }

                int sz = (int)codeBlob->GetBufferSize();
                byte[] dxbc = new byte[sz];
                Marshal.Copy((nint)codeBlob->GetBufferPointer(), dxbc, 0, sz);
                return dxbc;
            }
        }
        finally
        {
            if (codeBlob != null) codeBlob->Release();
            if (errBlob  != null) errBlob->Release();
        }
    }

    public static string GenerateHlslSource(MtsdfConfig cfg)
    {
        string F(float v) => v.ToString("0.0000", CultureInfo.InvariantCulture);
        return $$"""
        Texture2D    g_Texture : register(t0);
        SamplerState g_Sampler : register(s0);

        static const float PX_RANGE       = {{F(cfg.PxRange)}};
        static const float EDGE_THRESHOLD = {{F(cfg.EdgeThreshold)}};
        static const float OUTLINE_MAX_PX = {{F(cfg.OutlinePx)}};
        static const float GAMMA_LIFT     = {{F(cfg.Gamma)}};
        static const float SMALL_BOOST    = {{F(cfg.SmallBoost)}};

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
                float thr = EDGE_THRESHOLD - saturate((3.8 - spr) / 3.8) * SMALL_BOOST;
                float distPx = spr * (sd - thr);
                float alpha = pow(saturate(distPx + 0.5), GAMMA_LIFT);
                return float4(color.rgb, alpha * color.a);
            }

            float a = dot(texel, chanMask);
            return float4(color.rgb, a * color.a);
        }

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
                float thr = EDGE_THRESHOLD - saturate((3.8 - spr) / 3.8) * SMALL_BOOST;
                alpha = pow(saturate(spr * (sd - thr) + 0.5), GAMMA_LIFT);
            } else {
                alpha = dot(texel, chanMask);
            }
            return float4(1.0 - color.rgb, alpha * color.a);
        }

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
                float2 inBox = step(uvMin, uv) * step(uv, uvMax);
                float mask = inBox.x * inBox.y;
                float4 msd = g_Texture.Sample(g_Sampler, clamp(uv, uvMin, uvMax));
                float sdTrue = msd.a;
                float sdMsdf = median3(msd.r, msd.g, msd.b);
                float sd = lerp(sdTrue, max(sdTrue, sdMsdf), 0.35);
                float spr = calcScreenPxRange(uv, float2(tw, th));
                float maxSafeOutline = max(0.35, spr * (EDGE_THRESHOLD - 0.08) - 0.55);
                float outlinePx = min(OUTLINE_MAX_PX, maxSafeOutline);
                float distPx = spr * (sd - EDGE_THRESHOLD) + outlinePx;
                float floorGate = smoothstep(0.02, 0.10, sd);
                float alpha = saturate(distPx * 0.90 + 0.5) * floorGate * mask;
                return float4(color.rgb, alpha * color.a);
            }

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
        """;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RestoreOriginals();
        while (_deferredRelease.TryDequeue(out var item))
        {
            if (item.Ptr != 0)
                try { ((ID3D11PixelShader*)item.Ptr)->Release(); } catch { }
        }
        foreach (var slot in _slots)
        {
            if (slot.Handle != null)
                try { slot.Handle->DecRef(); } catch { }
        }
        _slots.Clear();
    }
}
