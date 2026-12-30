using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FfxivMtsdfShared;
using OmenTools.Dalamud;
using OmenTools.Extensions;
using TerraFX.Interop.DirectX;

namespace DailyRoutines.ModulesLocal;

/// <summary>
/// Zero-Hook DX11 Font Shader Hot-Swapper:
/// Compiles the unified MTSDF PS + subpixel VS HLSL via `MtsdfShaderCode` (`d3dcompiler_47.dll`)
/// and atomically swaps DirectXObject on FFXIV's 5 Font*PS + 5 Font*VS live shaders.
/// </summary>
internal sealed unsafe class Dx11ShaderHotSwap : IDisposable
{
    private const int  DEFERRED_RELEASE_FRAMES = 120; // Safe margin at 240Hz + DLSSG frame generation
    private const long DEFERRED_RELEASE_MIN_MS = 1000;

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

    private readonly object _sync = new();
    private readonly List<ShaderSlot> _slots = new();
    private readonly ConcurrentQueue<(nint Ptr, int TicksLeft, long EnqueuedMs)> _deferredRelease = new();
    private volatile bool _hasDeferredReleases;
    private bool _attached;
    private bool _disposed;

    public int AttachedCount { get { lock (_sync) return _slots.Count; } }
    public bool IsFullyAttached { get { lock (_sync) return _slots.Count >= MtsdfShaderCode.Targets.Length; } }
    public bool IsActive { get; private set; }
    public string LastStatus { get; private set; } = "尚未初始化";

    private static (string PascalPath, string LowerPath, string EntryPoint, string FileName, bool IsVs)? MatchTargetByFileName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        int sep = fullName.LastIndexOfAny(['/', '\\']);
        string leaf = sep >= 0 ? fullName[(sep + 1)..] : fullName;
        foreach (var t in MtsdfShaderCode.Targets)
            if (leaf.Equals(t.FileName, StringComparison.OrdinalIgnoreCase))
                return t;
        return null;
    }

    private void EnqueueDeferredRelease(nint ptr)
    {
        if (ptr == 0) return;
        _deferredRelease.Enqueue((ptr, DEFERRED_RELEASE_FRAMES, Environment.TickCount64));
        _hasDeferredReleases = true;
    }

    public bool TryAttach()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            if (_attached && _slots.Count >= MtsdfShaderCode.Targets.Length) return true;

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

                ref var container = ref rm->ResourceGraph->GetContainer(ResourceCategory.Shader);
                for (int mapIdx = 0; mapIdx < 20; mapIdx++)
                {
                    var catMap = container.CategoryMaps[mapIdx].Value;
                    if (catMap == null) continue;

                    foreach (var (resType, innerMapPtr) in *catMap)
                    {
                        if (resType != MtsdfShaderCode.SHCD_TYPE || innerMapPtr.Value == null) continue;
                        foreach (var (hashKey, hPtr) in *innerMapPtr.Value)
                        {
                            var handle = (ShaderCodeResourceHandle*)hPtr.Value;
                            if (handle == null || handle->Shader == null) continue;

                            string fn = handle->ResourceHandle.FileName.ToString();
                            if (fn.Contains("font", StringComparison.OrdinalIgnoreCase))
                                allFontShcdNames.Add($"{fn} (0x{hashKey:X8})");

                            var match = MatchTargetByFileName(fn);
                            if (match == null) continue;

                            nint shPtr = (nint)handle->Shader;
                            if (seenKernel.Contains(shPtr)) continue;

                            if (TryAddSlot(handle, shPtr, fn, match.Value, seenKernel))
                                IPluginLog.Instance().Information($"[MtsdfVectorFont] Attached {(match.Value.IsVs ? "VS" : "PS")} {match.Value.FileName}: hash=0x{hashKey:X8}");
                        }
                    }
                }

                if (_slots.Count < MtsdfShaderCode.Targets.Length)
                {
                    foreach (var t in MtsdfShaderCode.Targets)
                    {
                        if (_slots.Any(s => MatchTargetByFileName(s.GamePath)?.FileName == t.FileName)) continue;
                        foreach (var candidatePath in new[] { t.PascalPath, t.LowerPath })
                        {
                            var cat = ResourceCategory.Shader;
                            uint type = MtsdfShaderCode.SHCD_TYPE;
                            uint hash = Lumina.Misc.Crc32.Get(candidatePath);
                            var handle = (ShaderCodeResourceHandle*)rm->ResourceGraph->FindResourceHandle(&cat, &type, &hash);
                            if (handle == null || handle->Shader == null) continue;

                            nint shPtr = (nint)handle->Shader;
                            if (seenKernel.Contains(shPtr)) break;

                            if (TryAddSlot(handle, shPtr, candidatePath, t, seenKernel))
                            {
                                IPluginLog.Instance().Information($"[MtsdfVectorFont] Attached {(t.IsVs ? "VS" : "PS")} via FindResourceHandle({candidatePath})");
                                break;
                            }
                        }
                    }
                }

                if (_slots.Count >= MtsdfShaderCode.Targets.Length) _attached = true;

                int psCnt = _slots.Count(s => !s.IsVs);
                int vsCnt = _slots.Count(s => s.IsVs);
                if (_slots.Count < MtsdfShaderCode.Targets.Length)
                    DLog.Warning($"[MtsdfVectorFont] Only attached {psCnt}/5 PS + {vsCnt}/5 VS! Loaded: {string.Join(" | ", allFontShcdNames)}");

                LastStatus = _slots.Count >= MtsdfShaderCode.Targets.Length
                    ? $"着色器已就绪 ({psCnt}/5 PS · {vsCnt}/5 VS)"
                    : $"着色器部分就绪 ({psCnt}/5 PS · {vsCnt}/5 VS)";
                return _slots.Count > 0;
            }
            catch (Exception ex)
            {
                LastStatus = $"挂接失败: {ex.Message}";
                DLog.Error($"[MtsdfVectorFont] TryAttach failed: {ex}");
                return false;
            }
        }
    }

    private bool TryAddSlot(
        ShaderCodeResourceHandle* handle, nint shPtr, string path,
        (string PascalPath, string LowerPath, string EntryPoint, string FileName, bool IsVs) target,
        HashSet<nint> seenKernel)
    {
        if (target.IsVs)
        {
            var kvs = (VertexShader*)shPtr;
            nint orig = (nint)kvs->DirectXObject;
            if (orig == 0) return false;
            handle->IncRef();
            seenKernel.Add(shPtr);
            _slots.Add(new ShaderSlot { GamePath = path, EntryPoint = target.EntryPoint, IsVs = true, Handle = handle, KernelVs = kvs, OriginalDxObj = orig, CurrentDxObj = orig });
            return true;
        }
        else
        {
            var kps = (PixelShader*)shPtr;
            nint orig = (nint)kps->DirectXObject;
            if (orig == 0) return false;
            handle->IncRef();
            seenKernel.Add(shPtr);
            _slots.Add(new ShaderSlot { GamePath = path, EntryPoint = target.EntryPoint, IsVs = false, Handle = handle, KernelPs = kps, OriginalDxObj = orig, CurrentDxObj = orig });
            return true;
        }
    }

    public bool ApplyParameters(MtsdfConfig cfg)
    {
        lock (_sync)
        {
            if (_disposed) return false;
            if (!IsFullyAttached) TryAttach();
            if (_slots.Count == 0) return false;

            if (!cfg.EnableLiveShader)
            {
                RestoreOriginalsUnsafe();
                LastStatus = "实时渲染已暂停（使用原版着色器）";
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

                byte[] psHlslBytes = Encoding.UTF8.GetBytes(
                    MtsdfShaderCode.GeneratePsHlslSource(cfg.PxRange, cfg.EdgeThreshold, cfg.OutlinePx, cfg.OledContrast, cfg.SmallBoost));
                byte[] vsHlslBytes = Encoding.UTF8.GetBytes(MtsdfShaderCode.GenerateVsHlslSource());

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
                            dxbc = MtsdfShaderCode.CompileHlslToDxbc(vsHlslBytes, slot.EntryPoint, "vs_5_0");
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
                            dxbc = MtsdfShaderCode.CompileHlslToDxbc(psHlslBytes, slot.EntryPoint, "ps_5_0");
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

                foreach (var (slot, newPtr) in newShaders)
                {
                    nint prev = slot.IsVs
                        ? Interlocked.Exchange(ref *(nint*)&slot.KernelVs->DirectXObject, newPtr)
                        : Interlocked.Exchange(ref *(nint*)&slot.KernelPs->DirectXObject, newPtr);
                    slot.CurrentDxObj = newPtr;
                    if (prev != 0 && prev != slot.OriginalDxObj && prev != newPtr)
                        EnqueueDeferredRelease(prev);
                }

                int psCnt = _slots.Count(s => !s.IsVs);
                int vsCnt = _slots.Count(s => s.IsVs);
                IsActive = true;
                LastStatus = $"实时渲染运行中 ({psCnt}/5 PS · {vsCnt}/5 VS)";
                IPluginLog.Instance().Information(
                    $"[MtsdfVectorFont] Applied shaders ({psCnt}/5 PS, {vsCnt}/5 VS): edge={cfg.EdgeThreshold:F3} outline={cfg.OutlinePx:F2}px contrast={cfg.OledContrast:F2} small={cfg.SmallBoost:F2}");
                if (!_slots.Any(s => !s.IsVs && s.EntryPoint == "PS_FontEdge"))
                    DLog.Warning("[MtsdfVectorFont] FontEdgePS slot missing from attached shader list!");
                if (!_slots.Any(s => !s.IsVs && s.EntryPoint == "PS_FontGlare"))
                    DLog.Warning("[MtsdfVectorFont] FontGlarePS slot missing from attached shader list!");
                return true;
            }
            catch (Exception ex)
            {
                LastStatus = $"编译/替换失败: {ex.Message}";
                DLog.Error($"[MtsdfVectorFont] ApplyParameters failed: {ex}");
                return false;
            }
        }
    }

    public void RestoreOriginals()
    {
        lock (_sync)
        {
            RestoreOriginalsUnsafe();
        }
    }

    private void RestoreOriginalsUnsafe()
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
                EnqueueDeferredRelease(prev);
        }
        IsActive = false;
    }

    public void TickDeferredReleases()
    {
        if (!_hasDeferredReleases) return;
        int count = _deferredRelease.Count;
        if (count == 0)
        {
            _hasDeferredReleases = false;
            return;
        }
        long nowMs = Environment.TickCount64;
        for (int i = 0; i < count; i++)
        {
            if (!_deferredRelease.TryDequeue(out var item)) break;
            if (item.TicksLeft > 1 || (nowMs - item.EnqueuedMs) < DEFERRED_RELEASE_MIN_MS)
                _deferredRelease.Enqueue((item.Ptr, Math.Max(0, item.TicksLeft - 1), item.EnqueuedMs));
            else if (item.Ptr != 0)
                try { ((ID3D11DeviceChild*)item.Ptr)->Release(); } catch { }
        }
        if (_deferredRelease.IsEmpty)
            _hasDeferredReleases = false;
    }

    /// <summary>Export compiled DX11 .shcd files directly using vanilla sqpack ShCd containers + d3dcompiler_47.</summary>
    public static void ExportShcdFiles(MtsdfConfig cfg, string outShaderDir)
    {
        Directory.CreateDirectory(outShaderDir);
        byte[] psHlslBytes = Encoding.UTF8.GetBytes(
            MtsdfShaderCode.GeneratePsHlslSource(cfg.PxRange, cfg.EdgeThreshold, cfg.OutlinePx, cfg.OledContrast, cfg.SmallBoost));
        byte[] vsHlslBytes = Encoding.UTF8.GetBytes(MtsdfShaderCode.GenerateVsHlslSource());
        var compiled = new Dictionary<string, byte[]>();

        var dataMgr = IDataManager.Instance();
        foreach (var (pascalPath, lowerPath, entry, fileName, isVs) in MtsdfShaderCode.Targets)
        {
            if (isVs && !cfg.SubpixelFontVertexPositioning) continue;

            if (!compiled.TryGetValue(entry, out var dxbc))
            {
                dxbc = MtsdfShaderCode.CompileHlslToDxbc(isVs ? vsHlslBytes : psHlslBytes, entry, isVs ? "vs_5_0" : "ps_5_0");
                compiled[entry] = dxbc;
            }

            var tmplFile = dataMgr.GetFile(lowerPath) ?? dataMgr.GetFile(pascalPath)
                ?? throw new FileNotFoundException($"无法从游戏 sqpack 读取原版着色器模板: {lowerPath}");
            File.WriteAllBytes(Path.Combine(outShaderDir, fileName), MtsdfShaderCode.PackShcd(tmplFile.Data, dxbc, fileName));
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            RestoreOriginalsUnsafe();

            // Do NOT touch ID3D11DeviceContext (non-thread-safe against FFXIV's render thread!)
            // and do NOT synchronously Release() shaders that were just swapped out while GPU
            // frames-in-flight or render-thread command lists may still reference them.
            long nowMs = Environment.TickCount64;
            while (_deferredRelease.TryDequeue(out var item))
            {
                if (item.Ptr != 0 && (nowMs - item.EnqueuedMs) >= 2000)
                    try { ((ID3D11DeviceChild*)item.Ptr)->Release(); } catch { }
            }
            _hasDeferredReleases = false;
            foreach (var slot in _slots)
            {
                if (slot.Handle != null)
                    try { slot.Handle->DecRef(); } catch { }
            }
            _slots.Clear();
        }
    }
}
