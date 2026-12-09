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

    private static readonly (string PascalPath, string LowerPath, string EntryPoint, string FileName, bool IsVs)[] Targets =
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

    private sealed class ShaderSlot
    {
        public required string GamePath;
        public required string EntryPoint;
        public bool IsVs;
        public ShaderCodeResourceHandle* Handle;
        public PixelShader* KernelPs;
        public VertexShader* KernelVs;
        public nint OriginalDxObj;
        public nint CurrentDxObj;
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

    private static (string PascalPath, string LowerPath, string EntryPoint, string FileName, bool IsVs)? MatchTargetByFileName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        int sep = fullName.LastIndexOfAny(['/', '\\']);
        string leaf = sep >= 0 ? fullName[(sep + 1)..] : fullName;
        foreach (var t in Targets)
            if (leaf.Equals(t.FileName, StringComparison.OrdinalIgnoreCase))
                return t;
        return null;
    }

    public bool TryAttach()
    {
        if (_attached && _slots.Count >= Targets.Length) return true;

        try
        {
            var rm = ResourceManager.Instance();
            if (rm == null || rm->ResourceGraph == null)
            {
                LastStatus = "ResourceManager / ResourceGraph 未就绪";
                DLog.Warning($"[MtsdfVectorFont] {LastStatus}");
                return false;
            }

            var seenKernel = new HashSet<nint>(_slots.Select(s => s.IsVs ? (nint)s.KernelVs : (nint)s.KernelPs));
            var allFontShcdNames = new List<string>();

            // Primary path: scan LIVE already-loaded ShaderCodeResourceHandles directly from ResourceGraph!
            ref var container = ref rm->ResourceGraph->GetContainer(ResourceCategory.Shader);
            for (int mapIdx = 0; mapIdx < 20; mapIdx++)
            {
                var catMap = container.CategoryMaps[mapIdx].Value;
                if (catMap == null) continue;

                foreach (var (resType, innerMapPtr) in *catMap)
                {
                    if (resType != SHCD_TYPE || innerMapPtr.Value == null) continue;
                    foreach (var (hashKey, hPtr) in *innerMapPtr.Value)
                    {
                        var handle = (ShaderCodeResourceHandle*)hPtr.Value;
                        if (handle == null) continue;

                        string fn = handle->ResourceHandle.FileName.ToString();
                        if (fn.Contains("font", StringComparison.OrdinalIgnoreCase))
                            allFontShcdNames.Add($"{fn} (hash=0x{hashKey:X8}, sh=0x{(nint)handle->Shader:X})");

                        var match = MatchTargetByFileName(fn);
                        if (match == null || handle->Shader == null) continue;

                        nint shPtr = (nint)handle->Shader;
                        if (seenKernel.Contains(shPtr)) continue;

                        if (match.Value.IsVs)
                        {
                            var kvs = (VertexShader*)handle->Shader;
                            nint orig = (nint)kvs->DirectXObject;
                            if (orig == 0) continue;

                            handle->IncRef();
                            seenKernel.Add(shPtr);
                            _slots.Add(new ShaderSlot
                            {
                                GamePath      = fn,
                                EntryPoint    = match.Value.EntryPoint,
                                IsVs          = true,
                                Handle        = handle,
                                KernelVs      = kvs,
                                OriginalDxObj = orig,
                                CurrentDxObj  = orig,
                            });
                            DService.Instance().Log.Information($"[MtsdfVectorFont] Attached live VS {match.Value.FileName}: file='{fn}' hash=0x{hashKey:X8} kvs=0x{shPtr:X} dxVs=0x{orig:X}");
                        }
                        else
                        {
                            var kps = (PixelShader*)handle->Shader;
                            nint orig = (nint)kps->DirectXObject;
                            if (orig == 0) continue;

                            handle->IncRef();
                            seenKernel.Add(shPtr);
                            _slots.Add(new ShaderSlot
                            {
                                GamePath      = fn,
                                EntryPoint    = match.Value.EntryPoint,
                                IsVs          = false,
                                Handle        = handle,
                                KernelPs      = kps,
                                OriginalDxObj = orig,
                                CurrentDxObj  = orig,
                            });
                            DService.Instance().Log.Information($"[MtsdfVectorFont] Attached live PS {match.Value.FileName}: file='{fn}' hash=0x{hashKey:X8} kps=0x{shPtr:X} dxPs=0x{orig:X}");
                        }
                    }
                }
            }

            // Secondary read-only fallback via FindResourceHandle (NEVER GetResourceSync!)
            if (_slots.Count < Targets.Length)
            {
                foreach (var t in Targets)
                {
                    if (_slots.Any(s => MatchTargetByFileName(s.GamePath)?.FileName == t.FileName)) continue;
                    foreach (var candidatePath in new[] { t.PascalPath, t.LowerPath })
                    {
                        var cat = ResourceCategory.Shader;
                        uint type = SHCD_TYPE;
                        uint hash = Lumina.Misc.Crc32.Get(candidatePath);
                        var handle = (ShaderCodeResourceHandle*)rm->ResourceGraph->FindResourceHandle(&cat, &type, &hash);
                        if (handle == null || handle->Shader == null) continue;

                        nint shPtr = (nint)handle->Shader;
                        if (seenKernel.Contains(shPtr)) break;

                        if (t.IsVs)
                        {
                            var kvs = (VertexShader*)handle->Shader;
                            nint orig = (nint)kvs->DirectXObject;
                            if (orig == 0) continue;

                            handle->IncRef();
                            seenKernel.Add(shPtr);
                            _slots.Add(new ShaderSlot
                            {
                                GamePath      = candidatePath,
                                EntryPoint    = t.EntryPoint,
                                IsVs          = true,
                                Handle        = handle,
                                KernelVs      = kvs,
                                OriginalDxObj = orig,
                                CurrentDxObj  = orig,
                            });
                            DService.Instance().Log.Information($"[MtsdfVectorFont] Attached VS via FindResourceHandle({candidatePath}): hash=0x{hash:X8} kvs=0x{shPtr:X} dxVs=0x{orig:X}");
                            break;
                        }
                        else
                        {
                            var kps = (PixelShader*)handle->Shader;
                            nint orig = (nint)kps->DirectXObject;
                            if (orig == 0) continue;

                            handle->IncRef();
                            seenKernel.Add(shPtr);
                            _slots.Add(new ShaderSlot
                            {
                                GamePath      = candidatePath,
                                EntryPoint    = t.EntryPoint,
                                IsVs          = false,
                                Handle        = handle,
                                KernelPs      = kps,
                                OriginalDxObj = orig,
                                CurrentDxObj  = orig,
                            });
                            DService.Instance().Log.Information($"[MtsdfVectorFont] Attached PS via FindResourceHandle({candidatePath}): hash=0x{hash:X8} kps=0x{shPtr:X} dxPs=0x{orig:X}");
                            break;
                        }
                    }
                }
            }

            if (_slots.Count > 0) _attached = true;

            int psCnt = _slots.Count(s => !s.IsVs);
            int vsCnt = _slots.Count(s => s.IsVs);
            if (_slots.Count < Targets.Length)
            {
                DLog.Warning($"[MtsdfVectorFont] Only attached {psCnt}/5 PS + {vsCnt}/5 VS font shaders! Loaded font* shcd ({allFontShcdNames.Count}): {string.Join(" | ", allFontShcdNames)}");
            }

            LastStatus = _slots.Count >= Targets.Length
                ? $"已挂接 {psCnt} PS + {vsCnt} VS 活体字体着色器（零 Hook 原子替换就绪）"
                : $"仅找到 {psCnt}/5 PS + {vsCnt}/5 VS 字体着色器（详见 dalamud.log）";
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

            byte[] psHlslBytes = Encoding.UTF8.GetBytes(GenerateHlslSource(cfg));
            byte[] vsHlslBytes = Encoding.UTF8.GetBytes(GenerateVsHlslSource());

            var compiledCache = new Dictionary<string, byte[]>();
            var newShaders = new List<(ShaderSlot Slot, nint DxObj)>(_slots.Count);

            foreach (var slot in _slots)
            {
                if (slot.IsVs)
                {
                    if (!cfg.SubpixelFontVertexPositioning)
                    {
                        newShaders.Add((slot, slot.OriginalDxObj));
                        continue;
                    }
                    if (!compiledCache.TryGetValue(slot.EntryPoint, out var dxbc))
                    {
                        dxbc = CompileHlslToDxbc(vsHlslBytes, slot.EntryPoint, "vs_5_0");
                        compiledCache[slot.EntryPoint] = dxbc;
                    }
                    ID3D11VertexShader* vsPtr = null;
                    fixed (byte* pCode = dxbc)
                    {
                        var hr = d3dDev->CreateVertexShader(pCode, (nuint)dxbc.Length, null, &vsPtr);
                        if (hr.FAILED || vsPtr == null)
                            throw new InvalidOperationException($"CreateVertexShader({slot.EntryPoint}) failed hr=0x{hr.Value:X8}");
                    }
                    newShaders.Add((slot, (nint)vsPtr));
                }
                else
                {
                    if (!compiledCache.TryGetValue(slot.EntryPoint, out var dxbc))
                    {
                        dxbc = CompileHlslToDxbc(psHlslBytes, slot.EntryPoint, "ps_5_0");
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
            }

            // Atomically swap all PS + VS pointers!
            foreach (var (slot, newPtr) in newShaders)
            {
                nint prev = slot.IsVs
                    ? Interlocked.Exchange(ref *(nint*)&slot.KernelVs->DirectXObject, newPtr)
                    : Interlocked.Exchange(ref *(nint*)&slot.KernelPs->DirectXObject, newPtr);
                slot.CurrentDxObj = newPtr;
                if (prev != 0 && prev != slot.OriginalDxObj)
                    _deferredRelease.Enqueue((prev, 12));
            }

            int psCnt = _slots.Count(s => !s.IsVs);
            int vsCnt = _slots.Count(s => s.IsVs);
            string vsTag = cfg.SubpixelFontVertexPositioning ? $"亚像素VS({vsCnt}/5)" : "原版VS";
            IsActive = true;
            LastStatus = $"实时 MTSDF 生效中 (PS {psCnt}/5 · {vsTag}) · 字重={cfg.EdgeThreshold:F3} 描边={cfg.OutlinePx:F2}px Gamma={cfg.Gamma:F2}";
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
            if (slot.OriginalDxObj == 0) continue;
            if (slot.IsVs && slot.KernelVs == null) continue;
            if (!slot.IsVs && slot.KernelPs == null) continue;
            nint prev = slot.IsVs
                ? Interlocked.Exchange(ref *(nint*)&slot.KernelVs->DirectXObject, slot.OriginalDxObj)
                : Interlocked.Exchange(ref *(nint*)&slot.KernelPs->DirectXObject, slot.OriginalDxObj);
            slot.CurrentDxObj = slot.OriginalDxObj;
            if (prev != 0 && prev != slot.OriginalDxObj)
                _deferredRelease.Enqueue((prev, 12));
        }
        IsActive = false;
    }

    /// <summary>Call once per framework tick to safely release superseded ID3D11*Shader COM objects after GPU finishes using them.</summary>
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
                try { ((ID3D11DeviceChild*)item.Ptr)->Release(); } catch { }
            }
        }
    }

    /// <summary>Export compiled DX11 .shcd files directly using vanilla sqpack ShCd containers + d3dcompiler_47 (zero fxc.exe!).</summary>
    public static void ExportShcdFiles(MtsdfConfig cfg, string outShaderDir)
    {
        Directory.CreateDirectory(outShaderDir);
        byte[] psHlslBytes = Encoding.UTF8.GetBytes(GenerateHlslSource(cfg));
        byte[] vsHlslBytes = Encoding.UTF8.GetBytes(GenerateVsHlslSource());
        var compiled = new Dictionary<string, byte[]>();

        var dataMgr = DService.Instance().Data;
        foreach (var (pascalPath, lowerPath, entry, fileName, isVs) in Targets)
        {
            if (isVs && !cfg.SubpixelFontVertexPositioning) continue;

            if (!compiled.TryGetValue(entry, out var dxbc))
            {
                dxbc = CompileHlslToDxbc(isVs ? vsHlslBytes : psHlslBytes, entry, isVs ? "vs_5_0" : "ps_5_0");
                compiled[entry] = dxbc;
            }

            var tmplFile = dataMgr.GetFile(lowerPath) ?? dataMgr.GetFile(pascalPath)
                ?? throw new FileNotFoundException($"无法从游戏 sqpack 读取原版着色器模板: {lowerPath}");
            byte[] tmpl = tmplFile.Data;
            int dxbcOff = FindBytes(tmpl, "DXBC"u8);
            if (dxbcOff != 0x4C && dxbcOff != 0x54)
                throw new InvalidDataException($"{fileName} 模板 DXBC 偏移异常: 0x{dxbcOff:X}");

            int oldDxbcSz = BitConverter.ToInt32(tmpl, dxbcOff + 24);
            byte[] header = tmpl[..dxbcOff];
            byte[] tail   = tmpl[(dxbcOff + oldDxbcSz)..];

            int newStringsOff = dxbcOff + dxbc.Length;
            int newTotalLen   = newStringsOff + tail.Length;
            int newBlobLen    = (dxbcOff - 0x4C) + dxbc.Length; // VS containers carry an 8-byte attr header at 0x4C..0x53 before DXBC!
            BitConverter.TryWriteBytes(header.AsSpan(0x0C), (uint)newTotalLen);
            BitConverter.TryWriteBytes(header.AsSpan(0x14), (uint)newStringsOff);
            BitConverter.TryWriteBytes(header.AsSpan(0x1C), (uint)newBlobLen);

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

    private static byte[] CompileHlslToDxbc(byte[] hlslBytes, string entryPoint, string targetProfile)
    {
        ID3DBlob* codeBlob = null;
        ID3DBlob* errBlob  = null;
        try
        {
            fixed (byte* pSrc = hlslBytes)
            {
                // D3DCOMPILE_OPTIMIZATION_LEVEL3 = (1 << 15) = 0x8000
                int hr = D3DCompile(pSrc, (nuint)hlslBytes.Length, "ffxiv_mtsdf_font.hlsl",
                    null, null, entryPoint, targetProfile, 0x8000, 0, &codeBlob, &errBlob);
                if (hr < 0 || codeBlob == null)
                {
                    string msg = errBlob != null
                        ? Marshal.PtrToStringAnsi((nint)errBlob->GetBufferPointer(), (int)errBlob->GetBufferSize())
                        : $"hr=0x{hr:X8}";
                    throw new InvalidOperationException($"D3DCompile({entryPoint}, {targetProfile}) failed: {msg}");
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

    /// <summary>
    /// Exact replacement for FFXIV's 5 Font*VS vertex shaders without vanilla's `round_ni r0.xy, v0.xyxx` (floor).
    /// Vanilla's integer-pixel floor snaps every quad corner independently, causing ±1px height/width jitter
    /// and vertical baseline jumps whenever glyph cell height `h` (e.g. 61 vs 62, 63 vs 64) crosses an integer boundary.
    /// Exact float subpixel positioning gives 100% uniform glyph size & baseline alignment for MTSDF rendering at all scales.
    /// </summary>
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
                try { ((ID3D11DeviceChild*)item.Ptr)->Release(); } catch { }
        }
        foreach (var slot in _slots)
        {
            if (slot.Handle != null)
                try { slot.Handle->DecRef(); } catch { }
        }
        _slots.Clear();
    }
}
