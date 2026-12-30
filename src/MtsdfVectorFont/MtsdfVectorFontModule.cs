using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using DailyRoutines.Module.Abstractions;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FfxivMtsdfShared;
using OmenTools.Dalamud;
using OmenTools.Extensions;

namespace DailyRoutines.ModulesLocal;

/// <summary>
/// DailyRoutines.ModulesLocal Precompiled Module:
/// 4K/8K True GPU MTSDF Vector Font Engine
///   - Zero-Hook real-time DX11 Font*PS shader hot-swapping (240Hz live sliders, zero restart!)
///   - Per-font Replace vs Keep-Vanilla (4K AA-EDT) controls across all 6 FFXIV font categories
///   - Single unified Penumbra mod auto-deployment & conflict resolver
/// </summary>
public sealed partial class MtsdfVectorFont : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title       = "高清矢量字体",
        Description = "一键定制全游戏高清矢量字库，支持每项字体独立替换或保留原版，并可实时调节粗细、描边与清晰度。",
        Category    = ModuleCategory.Interface,
        Author      = ["Antigravity"]
    };

    public override string ModuleName => nameof(MtsdfVectorFont);

    private MtsdfConfig            _cfg = new();
    private Dx11ShaderHotSwap?     _shader;
    private AtlasBuilderService?   _builder;
    private FontPreviewService?    _preview;
    private List<SystemFontEntry>  _fonts = new();
    private List<FontConflictInfo> _conflicts = new();

    // CN client forces MiedingerMid -> ChnAXIS whenever a string contains any non-numeric character
    // (including A-Z, a-z, M4, M5, a1..a5, =). Hooking the exact fallback character checker lets
    // MiedingerMid render ALL glyphs present in MiedingerMid (0-9, A-Z, a-z, symbols, º0..º9)
    // while preserving 100% clean ChnAXIS fallback for Chinese strings (e.g. 空格/回车)!
    private const string SIG_CN_FONT_FALLBACK_CHECK = "44 8B 82 44 01 00 00 41 8D 40 D0 83 F8 09 76 1C 41 83 F8 2F 77 10 48 BA 00 00 00 00 22 FF 00 00";
    private const string SIG_FONT_FIND_GLYPH        = "89 54 24 10 48 83 EC 38 41 F6 80 A2 01 00 00 04";

    private delegate void CheckFallbackCharDelegate(nint checker, nint glyphCtx);
    private delegate nint FindGlyphDelegate(nint unused, uint utf8Cp, nint fontPtr);

    private Hook<CheckFallbackCharDelegate>?                       _fallbackCheckHook;
    private Hook<AddonNamePlate.BakePlateRenderer.Delegates.Draw>? _bakePlateDrawHook;
    private FindGlyphDelegate?                                     _findGlyph;

    private bool _uiCatalogLoaded;

    private readonly string[] _searchBufs = ["", "", "", "", "", ""];
    private string _noticeMsg   = string.Empty;
    private bool   _noticeIsErr = false;
    private bool   _shaderDirty = false;
    private readonly Stopwatch _debounceSw    = new();
    private readonly Stopwatch _attachRetrySw = Stopwatch.StartNew();
    private readonly Stopwatch _hookRetrySw   = Stopwatch.StartNew();
    private int _attachRetryCount;
    private CancellationTokenSource? _buildCts;

    private const int NamePlateObjectCount = 50;

    private static readonly string[] HotbarAddonNames =
    [
        "_ActionBar", "_ActionBar01", "_ActionBar02", "_ActionBar03", "_ActionBar04",
        "_ActionBar05", "_ActionBar06", "_ActionBar07", "_ActionBar08", "_ActionBar09",
        "_ActionBarEx"
    ];

    protected override void Init()
    {
        try
        {
            _cfg = LoadConfig<MtsdfConfig>(() => new MtsdfConfig()) ?? new MtsdfConfig();
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] 配置文件读取失败，已回退默认配置: {ex.Message}");
            _cfg = new MtsdfConfig();
        }

        MigrateConfigIfNeeded();
        _cfg.Sanitize();

        _shader  = new Dx11ShaderHotSwap();
        _builder = new AtlasBuilderService();
        _preview = new FontPreviewService();

        InitHotbarMiedingerHook();
        InitNamePlateLiveDrawHook();

        IFramework.Instance().Update += OnFrameworkUpdate;

        // Apply live DX11 MTSDF shaders & refresh hotbar caches immediately on framework thread!
        IFramework.Instance().RunOnFrameworkThread(() =>
        {
            if (_bakePlateDrawHook == null)
                InitNamePlateLiveDrawHook();
            if (_shader != null && _shader.TryAttach() && _cfg.EnableLiveShader && _shader.ApplyParameters(_cfg))
                InvalidateNamePlateBakeCache();
            if (_cfg.UnifyHotbarKeybindMiedingerMid)
                RefreshHotbarKeybindCaches();
        });

        IPluginLog.Instance().Information("[MtsdfVectorFont] 模块 v3.1.1 已初始化（统一单 Mod 模式，已移除 FlyText/FontGroup 隔离挂钩）");
    }

    private void MigrateConfigIfNeeded()
    {
        if (_cfg.SchemaVersion >= 3) return;

        bool changed = false;

        // v1 -> v2 optical parameters migration (only if SchemaVersion < 2)
        if (_cfg.SchemaVersion < 2)
        {
            _cfg.OledContrast = Math.Clamp((1.0f - _cfg.Gamma) * 2.15f, 0.0f, 0.55f);
            _cfg.SmallBoost   = _cfg.SmallBoost <= 0.05f ? Math.Clamp(_cfg.SmallBoost * 45.0f, 0.0f, 1.0f) : _cfg.SmallBoost;
            if (Math.Abs(_cfg.EdgeThreshold - 0.482f) < 0.002f)
                _cfg.EdgeThreshold = 0.492f;
            if (Math.Abs(_cfg.OriginShiftX - 5.5) < 0.05)
                _cfg.OriginShiftX = 6.0;
            if (!string.IsNullOrWhiteSpace(_cfg.LatinFontPath) && File.Exists(_cfg.LatinFontPath))
                _cfg.LatinSize = OpenTypeTypography.OptimizeAdvanceSize(_cfg.LatinFontPath, _cfg.LatinSize, _cfg.CjkSize);
            changed = true;
        }

        // v2 -> v3 unified 6-font schema migration
        if (_cfg.SchemaVersion < 3)
        {
            if (_cfg.ReplaceHotbarMiedingerMid && !string.IsNullOrWhiteSpace(_cfg.LatinFontPath))
                _cfg.HotbarFontPath = _cfg.LatinFontPath;

            // Carry over legacy standalone combat replacement choice if the selected font still exists
            if (_cfg.BuildStandaloneCombatMod && !string.IsNullOrWhiteSpace(_cfg.CombatFontPath) && File.Exists(_cfg.CombatFontPath))
                _cfg.ReplaceCombatJupiter = true;

            _cfg.BuildStandaloneCombatMod = false;
            _cfg.SchemaVersion = 3;
            changed = true;
        }

        _cfg.Sanitize();
        if (changed)
            SaveConfig(_cfg);
    }

    protected override void Uninit()
    {
        try
        {
            _buildCts?.Cancel();
            _buildCts?.Dispose();
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] Cancel build task warning: {ex.Message}");
        }
        _buildCts = null;

        IFramework.Instance().Update -= OnFrameworkUpdate;

        _fallbackCheckHook?.Disable();
        _fallbackCheckHook?.Dispose();
        _fallbackCheckHook = null;
        _findGlyph = null;

        RefreshHotbarKeybindCaches();

        _bakePlateDrawHook?.Disable();
        _bakePlateDrawHook?.Dispose();
        _bakePlateDrawHook = null;

        _preview?.Dispose();
        _preview = null;

        _shader?.Dispose();
        _shader = null;

        InvalidateNamePlateBakeCache();
        IPluginLog.Instance().Information("[MtsdfVectorFont] 模块已卸载，已恢复原版字体着色器");
    }

    private static unsafe bool IsFontReady(nint fontPtr)
    {
        if (fontPtr == 0) return false;
        // Official FFXIV Font readiness gate (0x651DE1): bits 0 & 1 of [font+0x1A2] are both set
        // only at the end of Font::LoadFdt (0x64E668) after GlyphTable (+0x178) & GlyphHashMap (+0x180) are populated.
        byte flags = *(byte*)(fontPtr + 0x1A2);
        if ((flags & 0x03) != 0x03) return false;
        int glyphCount = *(int*)(fontPtr + 0x158);
        if (glyphCount <= 0 || glyphCount > 0x40000) return false;
        if (*(nint*)(fontPtr + 0x178) == 0) return false;
        if ((flags & 0x04) == 0)
        {
            nint mapPtr = *(nint*)(fontPtr + 0x180);
            if (mapPtr == 0 || *(nint*)(mapPtr + 0x08) == 0 || *(nint*)(mapPtr + 0x18) == 0)
                return false;
        }
        return true;
    }

    private unsafe nint SafeFindGlyph(uint utf8Cp, nint fontPtr)
    {
        if (!IsFontReady(fontPtr)) return 0;

        byte flags = *(byte*)(fontPtr + 0x1A2);
        int glyphCount = *(int*)(fontPtr + 0x158);
        nint tablePtr = *(nint*)(fontPtr + 0x178);

        if ((flags & 0x04) != 0)
        {
            uint firstCp = *(byte*)(fontPtr + 0x1A3);
            if (utf8Cp >= firstCp && utf8Cp <= 0xFF)
            {
                uint idx = utf8Cp - firstCp;
                if (idx < (uint)glyphCount)
                {
                    nint g = tablePtr + (nint)idx * 12;
                    return *(uint*)g == utf8Cp ? g : 0;
                }
            }
            return 0;
        }

        // Direct bounds-checked scan of the 12-byte glyph table for small faces (MiedingerMid, etc. <= 512 glyphs):
        // avoids native P/Invoke and StdUnorderedMap bucket dereference completely!
        if (glyphCount <= 512)
        {
            for (int i = 0; i < glyphCount; i++)
            {
                nint g = tablePtr + (nint)i * 12;
                if (*(uint*)g == utf8Cp)
                    return g;
            }
            return 0;
        }

        return _findGlyph != null ? _findGlyph(0, utf8Cp, fontPtr) : 0;
    }

    private void InitHotbarMiedingerHook()
    {
        try
        {
            var sig = ISigScanner.Instance();
            if (sig.TryScanText(SIG_FONT_FIND_GLYPH, out nint findAddr))
                _findGlyph = Marshal.GetDelegateForFunctionPointer<FindGlyphDelegate>(findAddr);

            if (sig.TryScanText(SIG_CN_FONT_FALLBACK_CHECK, out nint checkAddr))
            {
                _fallbackCheckHook = IGameInteropProvider.Instance().HookFromAddress<CheckFallbackCharDelegate>(checkAddr, CheckFallbackCharDetour);
                if (_cfg.UnifyHotbarKeybindMiedingerMid)
                    _fallbackCheckHook.Enable();
            }
        }
        catch (Exception ex)
        {
            DLog.Error($"[MtsdfVectorFont] InitHotbarMiedingerHook failed: {ex}");
        }
    }

    private unsafe void CheckFallbackCharDetour(nint checker, nint glyphCtx)
    {
        var hook = _fallbackCheckHook;
        if (hook == null) return;

        if (_cfg.UnifyHotbarKeybindMiedingerMid && checker != 0 && glyphCtx != 0)
        {
            uint cp = *(uint*)(glyphCtx + 0x144);
            // Allow ASCII printable (0-9, A-Z, a-z, -, =, symbols) & Latin-1 numpad prefix º (0xC2BA)
            // whenever the active primary font (e.g. MiedingerMid) actually contains that glyph!
            if ((cp >= 0x20 && cp <= 0x7E) || cp == 0xC2BA)
            {
                nint fontPtr = *(nint*)(checker + 0x40);
                if (fontPtr != 0)
                {
                    nint g = SafeFindGlyph(cp, fontPtr);
                    if (g != 0 && *(uint*)g == cp)
                        return; // Keep [checker+0x61] = 1 -> render with MiedingerMid uniformly!
                }
            }
        }
        hook.Original(checker, glyphCtx);
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        _shader?.TickDeferredReleases();

        if (_hookRetrySw.ElapsedMilliseconds >= 1000)
        {
            _hookRetrySw.Restart();
            if (_bakePlateDrawHook == null)
                InitNamePlateLiveDrawHook();
        }

        if (_cfg.EnableLiveShader && _shader != null && !_shader.IsFullyAttached &&
            _attachRetryCount < 20 && _attachRetrySw.ElapsedMilliseconds >= 3000)
        {
            _attachRetrySw.Restart();
            _attachRetryCount++;
            if (_shader.TryAttach() && _shader.ApplyParameters(_cfg))
                InvalidateNamePlateBakeCache();
        }

        // Debounced ~35ms real-time DX11 shader recompile & atomic hot-swap while dragging sliders
        if (_shaderDirty && _debounceSw.ElapsedMilliseconds >= 35)
        {
            _shaderDirty = false;
            _debounceSw.Stop();
            if (_shader != null && _shader.ApplyParameters(_cfg))
                InvalidateNamePlateBakeCache();
        }
    }

    private unsafe void RefreshHotbarKeybindCaches()
    {
        try
        {
            var mgr = RaptureAtkUnitManager.Instance();
            if (mgr == null) return;

            foreach (var name in HotbarAddonNames)
            {
                var unit = mgr->GetAddonByName(name);
                if (unit == null || !unit->IsVisible || !unit->IsReady || unit->UldManager.NodeList == null) continue;

                ushort nodeCount = unit->UldManager.NodeListCount;
                for (int ni = 0; ni < nodeCount; ni++)
                {
                    var node = unit->UldManager.NodeList[ni];
                    if (node == null || (int)node->Type < 1000) continue;

                    var comp = ((AtkComponentNode*)node)->Component;
                    if (comp == null || comp->UldManager.NodeList == null) continue;

                    ushort childCount = comp->UldManager.NodeListCount;
                    for (int ci = 0; ci < childCount; ci++)
                    {
                        var cn = comp->UldManager.NodeList[ci];
                        if (cn == null || cn->Type != NodeType.Text) continue;

                        var tn = (AtkTextNode*)cn;
                        if (tn->NodeId != 2) continue;

                        var span = tn->NodeText.AsSpan();
                        if (span.IsEmpty) continue;

                        byte[] copy = new byte[span.Length + 1];
                        span.CopyTo(copy);
                        copy[^1] = 0;
                        tn->FreeFontCache();
                        fixed (byte* ptr = copy)
                            tn->SetText(ptr);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] RefreshHotbarKeybindCaches skipped: {ex.Message}");
        }
    }

    private unsafe void InitNamePlateLiveDrawHook()
    {
        if (_bakePlateDrawHook != null) return;
        try
        {
            nint drawAddr = 0;
            string src = "";

            var staticVtbl = AddonNamePlate.BakePlateRenderer.StaticVirtualTablePointer;
            if (staticVtbl != null && staticVtbl->Draw != null)
            {
                drawAddr = (nint)staticVtbl->Draw;
                src = "StaticVtbl";
            }
            else
            {
                var mgr = RaptureAtkUnitManager.Instance();
                var addon = mgr != null ? (AddonNamePlate*)mgr->GetAddonByName("NamePlate") : null;
                if (addon != null && addon->BakePlate.VirtualTable != null && addon->BakePlate.VirtualTable->Draw != null)
                {
                    drawAddr = (nint)addon->BakePlate.VirtualTable->Draw;
                    src = "LiveAddon";
                }
            }

            if (drawAddr == 0)
            {
                DLog.Warning("[MtsdfVectorFont] BakePlateRenderer::Draw address unresolved; will retry when NamePlate loads.");
                return;
            }

            _bakePlateDrawHook = IGameInteropProvider.Instance().HookFromAddress<AddonNamePlate.BakePlateRenderer.Delegates.Draw>(drawAddr, BakePlateDrawDetour);
            _bakePlateDrawHook.Enable();
            IPluginLog.Instance().Information($"[MtsdfVectorFont] NamePlate live-vector draw hook enabled via {src} @ 0x{drawAddr:X}");
        }
        catch (Exception ex)
        {
            DLog.Error($"[MtsdfVectorFont] InitNamePlateLiveDrawHook failed: {ex}");
        }
    }

    private unsafe void BakePlateDrawDetour(AddonNamePlate.BakePlateRenderer* thisPtr, AtkTextNode* node)
    {
        var hook = _bakePlateDrawHook;
        if (hook == null) return;

        if (thisPtr != null)
        {
            byte prev = thisPtr->DisableFixedFontResolution;
            thisPtr->DisableFixedFontResolution = 1;
            try
            {
                hook.Original(thisPtr, node);
            }
            finally
            {
                thisPtr->DisableFixedFontResolution = prev;
            }
            return;
        }
        hook.Original(thisPtr, node);
    }

    private unsafe void InvalidateNamePlateBakeCache()
    {
        try
        {
            var mgr = RaptureAtkUnitManager.Instance();
            if (mgr == null) return;

            var addon = (AddonNamePlate*)mgr->GetAddonByName("NamePlate");
            if (addon == null || !addon->AtkUnitBase.IsReady || addon->NamePlateObjectArray == null) return;

            int invalidated = 0;
            for (int i = 0; i < NamePlateObjectCount; i++)
            {
                var obj = &addon->NamePlateObjectArray[i];
                if (obj->BakeData.IsBaked)
                {
                    obj->BakeData.IsBaked = false;
                    obj->DrawOriginalText = true;
                    invalidated++;
                }
            }

            IPluginLog.Instance().Information(
                $"[MtsdfVectorFont] NamePlate bake cache invalidated: count={invalidated} disableFixedRes={addon->BakePlate.DisableFixedFontResolution} liveHook={_bakePlateDrawHook?.IsEnabled == true}");
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] InvalidateNamePlateBakeCache failed: {ex.Message}");
        }
    }

    private CancellationToken ResetBuildCts()
    {
        try
        {
            _buildCts?.Cancel();
            _buildCts?.Dispose();
        }
        catch { }
        _buildCts = new CancellationTokenSource();
        return _buildCts.Token;
    }

    private void MarkShaderDirty()
    {
        _cfg.Sanitize();
        _shaderDirty = true;
        _debounceSw.Restart();
        SaveConfig(_cfg);
    }
}
