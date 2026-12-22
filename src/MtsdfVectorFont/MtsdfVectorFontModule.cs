using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DailyRoutines.Module.Abstractions;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FfxivMtsdfShared;
using InteropGenerator.Runtime;
using OmenTools;
using OmenTools.Dalamud;

namespace DailyRoutines.ModulesLocal;

/// <summary>
/// DailyRoutines.ModulesLocal Precompiled Module:
/// 4K/8K True GPU MTSDF Vector Font Engine
///   - Zero-Hook real-time DX11 Font*PS shader hot-swapping (240Hz live sliders, zero restart!)
///   - Built-in graphical Windows font picker + 0.2s Auto Optical Baseline Calibration
///   - One-click unified 48pt MTSDF (yo=0) builder + Penumbra IPC auto-deployment & conflict resolver
/// </summary>
public sealed partial class MtsdfVectorFont : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title       = "高清矢量字体",
        Description = "一键定制并生成高清矢量字库，支持实时调节字重、描边与清晰度，并提供快捷栏键位字体统一与独立战斗伤害数字。",
        Category    = ModuleCategory.Interface,
        Author      = ["Antigravity"]
    };

    public override string ModuleName => nameof(MtsdfVectorFont);

    private MtsdfConfig          _cfg = new();
    private Dx11ShaderHotSwap?   _shader;
    private AtlasBuilderService? _builder;
    private List<SystemFontEntry> _fonts = new();
    private List<FontConflictInfo> _conflicts = new();

    // CN client forces MiedingerMid -> ChnAXIS whenever a string contains any non-numeric character
    // (including A-Z, a-z, M4, M5, a1..a5, =). Hooking the exact fallback character checker lets
    // MiedingerMid render ALL glyphs present in MiedingerMid (0-9, A-Z, a-z, symbols, º0..º9)
    // while preserving 100% clean ChnAXIS fallback for Chinese strings (e.g. 空格/回车)!
    private const string SIG_CN_FONT_FALLBACK_CHECK = "44 8B 82 44 01 00 00 41 8D 40 D0 83 F8 09 76 1C 41 83 F8 2F 77 10 48 BA 00 00 00 00 22 FF 00 00";
    private const string SIG_FONT_FIND_GLYPH        = "89 54 24 10 48 83 EC 38 41 F6 80 A2 01 00 00 04";
    private const string SIG_FONTGROUP_SELECT_FONT  = "83 B9 58 01 00 00 00 4C 8B C1 F3 0F 10 91 2C 01 00 00";
    private const string SIG_FONTMANAGER_REF        = "48 69 D8 78 02 00 00 48 8B 05 ?? ?? ?? ?? 4C 8B 40 10";
    private const string SIG_CREATE_FLYTEXT         = "E8 ?? ?? ?? ?? 48 8B F8 48 85 C0 0F 84 ?? ?? ?? ?? 48 8B 18";

    private delegate void CheckFallbackCharDelegate(nint checker, nint glyphCtx);
    private delegate nint FindGlyphDelegate(nint unused, uint utf8Cp, nint fontPtr);
    private delegate nint SelectFontDelegate(nint fontGroup, byte allowCache);

    private Hook<CheckFallbackCharDelegate>? _fallbackCheckHook;
    private Hook<SelectFontDelegate>?        _selectFontHook;
    private Hook<AddonFlyText.Delegates.CreateFlyText>? _createFlyTextHook;
    private Hook<AddonNamePlate.BakePlateRenderer.Delegates.Draw>? _bakePlateDrawHook;
    private FindGlyphDelegate? _findGlyph;

    // FlyText-only combat numbers isolation state (Jupiter = FontGroup[4], JupiterLarge = FontGroup[5])
    [ThreadStatic] private static int _inFlyTextDepth;
    private nint _fontManagerGlobalPtr;
    private nint _fontGroupJupiter;
    private nint _fontGroupJupiterLarge;
    private nint _nativeJupiterFont;
    private nint _combatJupiterFont;
    private nint _nativeJupiterLargeFont;
    private nint _combatJupiterLargeFont;
    private bool _fontGroupsResolved;
    private nint _resolvedGroupsBase;
    private bool _loggedUnresolvedFontGroups;
    private bool _flyTextLifecycleRegistered;
    private bool _uiCatalogLoaded;

    private string _cjkSearch    = string.Empty;
    private string _latSearch    = string.Empty;
    private string _combatSearch = string.Empty;
    private string _noticeMsg    = string.Empty;
    private bool   _noticeIsErr = false;
    private bool   _shaderDirty = false;
    private readonly Stopwatch _debounceSw       = new();
    private readonly Stopwatch _attachRetrySw    = Stopwatch.StartNew();
    private readonly Stopwatch _fontGroupCheckSw = Stopwatch.StartNew();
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
        _cfg     = LoadConfig<MtsdfConfig>() ?? new MtsdfConfig();
        MigrateConfigIfNeeded();
        if (!_cfg.SubpixelFontVertexPositioning || !_cfg.IncludeOtherVanillaFonts || !_cfg.IncludeShcdInMod)
        {
            _cfg.SubpixelFontVertexPositioning = true;
            _cfg.IncludeOtherVanillaFonts      = true;
            _cfg.IncludeShcdInMod              = true;
            SaveConfig(_cfg);
        }
        InitializeBaselineSignaturesIfNeeded();

        _shader  = new Dx11ShaderHotSwap();
        _builder = new AtlasBuilderService();

        InitHotbarMiedingerHook();
        InitFlyTextIsolationHooks();
        InitNamePlateLiveDrawHook();

        DService.Instance().Framework.Update += OnFrameworkUpdate;

        // Apply live DX11 MTSDF shaders & refresh hotbar caches immediately on framework thread!
        DService.Instance().Framework.RunOnFrameworkThread(() =>
        {
            if (_bakePlateDrawHook == null)
                InitNamePlateLiveDrawHook();
            if (_shader != null && _shader.TryAttach() && _cfg.EnableLiveShader && _shader.ApplyParameters(_cfg))
                InvalidateNamePlateBakeCache();
            TryResolveJupiterFontGroups();
            if (_cfg.UnifyHotbarKeybindMiedingerMid)
                RefreshHotbarKeybindCaches();
        });

        DLog.Debug("[MtsdfVectorFont] 模块已初始化");
    }

    private void MigrateConfigIfNeeded()
    {
        if (_cfg.SchemaVersion >= 2) return;
        // One-time seamless migration from v1 (pow Gamma + spr<3.8 SmallBoost + 51.2pt) -> v2 (bidirectional Schlick + texelsPerPx + optimal LatinSize)
        _cfg.OledContrast  = Math.Clamp((1.0f - _cfg.Gamma) * 2.15f, 0.0f, 0.55f);
        _cfg.SmallBoost    = _cfg.SmallBoost <= 0.05f ? Math.Clamp(_cfg.SmallBoost * 45.0f, 0.0f, 1.0f) : _cfg.SmallBoost;
        if (Math.Abs(_cfg.EdgeThreshold - 0.482f) < 0.002f)
            _cfg.EdgeThreshold = 0.492f;
        if (Math.Abs(_cfg.OriginShiftX - 5.5) < 0.05)
            _cfg.OriginShiftX = 6.0;
        if (File.Exists(_cfg.LatinFontPath))
            _cfg.LatinSize = OpenTypeTypography.OptimizeAdvanceSize(_cfg.LatinFontPath, _cfg.LatinSize, _cfg.CjkSize);
        _cfg.SchemaVersion = 2;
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

        DService.Instance().Framework.Update -= OnFrameworkUpdate;
        DisposeFlyTextIsolationHooks();
        _fallbackCheckHook?.Disable();
        _fallbackCheckHook?.Dispose();
        _fallbackCheckHook = null;
        _findGlyph = null;
        RefreshHotbarKeybindCaches();
        _bakePlateDrawHook?.Disable();
        _bakePlateDrawHook?.Dispose();
        _bakePlateDrawHook = null;
        _shader?.Dispose();
        _shader = null;
        InvalidateNamePlateBakeCache();
        DLog.Debug("[MtsdfVectorFont] 模块已卸载，已恢复原版字体着色器");
    }

    private unsafe void InitFlyTextIsolationHooks()
    {
        try
        {
            var sig = DService.Instance().SigScanner;
            if (sig.TryScanText(SIG_FONTMANAGER_REF, out nint fmRefAddr))
            {
                // 48 69 D8 78 02 00 00 [7] 48 8B 05 [disp32 @ +10..+13] (RIP next @ +14)
                int disp = *(int*)(fmRefAddr + 10);
                _fontManagerGlobalPtr = fmRefAddr + 14 + disp;
            }

            if (sig.TryScanText(SIG_FONTGROUP_SELECT_FONT, out nint selAddr))
            {
                _selectFontHook = DService.Instance().Hook.HookFromAddress<SelectFontDelegate>(selAddr, SelectFontDetour);
                if (_cfg.IsolateCombatNumbersToFlyText)
                    _selectFontHook.Enable();
            }

            nint createFlyTextAddr = 0;
            if (sig.TryScanText(SIG_CREATE_FLYTEXT, out nint cfAddr))
            {
                // Dalamud SigScanner.TryScanText automatically follows a leading E8 call
                // and returns AddonFlyText::CreateFlyText directly. Only follow if pointing at raw E8.
                if (*(byte*)cfAddr == 0xE8)
                {
                    int rel = *(int*)(cfAddr + 1);
                    cfAddr = cfAddr + 5 + rel;
                }
                createFlyTextAddr = cfAddr;
                _createFlyTextHook = DService.Instance().Hook.HookFromAddress<AddonFlyText.Delegates.CreateFlyText>(cfAddr, CreateFlyTextDetour);
                if (_cfg.IsolateCombatNumbersToFlyText)
                    _createFlyTextHook.Enable();
            }

            SetFlyTextLifecycleListeners(_cfg.IsolateCombatNumbersToFlyText);
            DService.Instance().Log.Information($"[MtsdfVectorFont] FlyText hooks init: fmGlobal=0x{_fontManagerGlobalPtr:X} selectHook={_selectFontHook != null} createHook={_createFlyTextHook != null} createAddr=0x{createFlyTextAddr:X} isolate={_cfg.IsolateCombatNumbersToFlyText}");
        }
        catch (Exception ex)
        {
            DLog.Error($"[MtsdfVectorFont] InitFlyTextIsolationHooks failed: {ex}");
        }
    }

    private void SetFlyTextLifecycleListeners(bool enable)
    {
        if (enable == _flyTextLifecycleRegistered) return;
        try
        {
            var al = DService.Instance().AddonLifecycle;
            if (enable)
            {
                al.RegisterListener(AddonEvent.PreSetup, "_FlyText", OnFlyTextEnter);
                al.RegisterListener(AddonEvent.PostSetup, "_FlyText", OnFlyTextExit);
                al.RegisterListener(AddonEvent.PreRefresh, "_FlyText", OnFlyTextEnter);
                al.RegisterListener(AddonEvent.PostRefresh, "_FlyText", OnFlyTextExit);
                al.RegisterListener(AddonEvent.PreDraw, "_FlyText", OnFlyTextEnter);
                al.RegisterListener(AddonEvent.PostDraw, "_FlyText", OnFlyTextExit);
                al.RegisterListener(AddonEvent.PreUpdate, "_FlyText", OnFlyTextEnter);
                al.RegisterListener(AddonEvent.PostUpdate, "_FlyText", OnFlyTextExit);
                al.RegisterListener(AddonEvent.PreRequestedUpdate, "_FlyText", OnFlyTextEnter);
                al.RegisterListener(AddonEvent.PostRequestedUpdate, "_FlyText", OnFlyTextExit);
            }
            else
            {
                al.UnregisterListener(AddonEvent.PreSetup, "_FlyText", OnFlyTextEnter);
                al.UnregisterListener(AddonEvent.PostSetup, "_FlyText", OnFlyTextExit);
                al.UnregisterListener(AddonEvent.PreRefresh, "_FlyText", OnFlyTextEnter);
                al.UnregisterListener(AddonEvent.PostRefresh, "_FlyText", OnFlyTextExit);
                al.UnregisterListener(AddonEvent.PreDraw, "_FlyText", OnFlyTextEnter);
                al.UnregisterListener(AddonEvent.PostDraw, "_FlyText", OnFlyTextExit);
                al.UnregisterListener(AddonEvent.PreUpdate, "_FlyText", OnFlyTextEnter);
                al.UnregisterListener(AddonEvent.PostUpdate, "_FlyText", OnFlyTextExit);
                al.UnregisterListener(AddonEvent.PreRequestedUpdate, "_FlyText", OnFlyTextEnter);
                al.UnregisterListener(AddonEvent.PostRequestedUpdate, "_FlyText", OnFlyTextExit);
            }
            _flyTextLifecycleRegistered = enable;
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] SetFlyTextLifecycleListeners({enable}) failed: {ex.Message}");
        }
    }

    private void DisposeFlyTextIsolationHooks()
    {
        SetFlyTextLifecycleListeners(false);

        _createFlyTextHook?.Disable();
        _createFlyTextHook?.Dispose();
        _createFlyTextHook = null;

        _selectFontHook?.Disable();
        _selectFontHook?.Dispose();
        _selectFontHook = null;

        ResetResolvedFontGroups();
        _loggedUnresolvedFontGroups = false;
    }

    private void ResetResolvedFontGroups()
    {
        _fontGroupsResolved     = false;
        _resolvedGroupsBase     = 0;
        _fontGroupJupiter       = 0;
        _fontGroupJupiterLarge  = 0;
        _nativeJupiterFont      = 0;
        _combatJupiterFont      = 0;
        _nativeJupiterLargeFont = 0;
        _combatJupiterLargeFont = 0;
    }

    private static void OnFlyTextEnter(AddonEvent type, AddonArgs args) => _inFlyTextDepth++;
    private static void OnFlyTextExit(AddonEvent type, AddonArgs args)
    {
        if (_inFlyTextDepth > 0) _inFlyTextDepth--;
    }

    private unsafe nint CreateFlyTextDetour(
        AddonFlyText* thisPtr, int kind, int val1, int val2,
        CStringPointer text2, uint color, uint icon, uint damageTypeIcon,
        CStringPointer text1, float yOffset)
    {
        _inFlyTextDepth++;
        try
        {
            return _createFlyTextHook!.Original(thisPtr, kind, val1, val2, text2, color, icon, damageTypeIcon, text1, yOffset);
        }
        finally
        {
            if (_inFlyTextDepth > 0) _inFlyTextDepth--;
        }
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

        // Direct bounds-checked scan of the 12-byte glyph table for small faces (Jupiter, JupiterLarge, MiedingerMid <= 256 glyphs):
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

    private unsafe void TryResolveJupiterFontGroups()
    {
        if (_fontManagerGlobalPtr == 0) return;
        try
        {
            nint fm = *(nint*)_fontManagerGlobalPtr;
            if (fm == 0)
            {
                ResetResolvedFontGroups();
                return;
            }
            nint fmHolder = *(nint*)(fm + 0x10);
            if (fmHolder == 0)
            {
                ResetResolvedFontGroups();
                return;
            }
            nint groupsBase = *(nint*)fmHolder;
            if (groupsBase == 0)
            {
                ResetResolvedFontGroups();
                return;
            }

            if (_fontGroupsResolved)
            {
                if (groupsBase == _resolvedGroupsBase &&
                    IsFontReady(_nativeJupiterFont) &&
                    IsFontReady(_combatJupiterFont) &&
                    IsFontReady(_nativeJupiterLargeFont) &&
                    IsFontReady(_combatJupiterLargeFont))
                    return;

                ResetResolvedFontGroups();
            }

            nint fg4 = groupsBase + 4 * 0x278; // FontType.Jupiter
            nint fg5 = groupsBase + 5 * 0x278; // FontType.JupiterLarge

            (nint nat4, nint cb4, bool ready4) = InspectFontGroup(fg4);
            (nint nat5, nint cb5, bool ready5) = InspectFontGroup(fg5);

            if (ready4 && ready5 && nat4 != 0 && nat5 != 0)
            {
                _resolvedGroupsBase     = groupsBase;
                _fontGroupJupiter       = fg4;
                _fontGroupJupiterLarge  = fg5;
                _nativeJupiterFont      = nat4;
                _combatJupiterFont      = cb4 != 0 ? cb4 : nat4;
                _nativeJupiterLargeFont = nat5;
                _combatJupiterLargeFont = cb5 != 0 ? cb5 : nat5;
                _fontGroupsResolved     = true;
                _loggedUnresolvedFontGroups = false;
                DService.Instance().Log.Information($"[MtsdfVectorFont] FlyText isolation resolved: groups=0x{groupsBase:X} J4(nat=0x{_nativeJupiterFont:X}, cb=0x{_combatJupiterFont:X}) J5(nat=0x{_nativeJupiterLargeFont:X}, cb=0x{_combatJupiterLargeFont:X})");
            }
            else if (!_loggedUnresolvedFontGroups)
            {
                _loggedUnresolvedFontGroups = true;
                DService.Instance().Log.Information($"[MtsdfVectorFont] Jupiter FontGroups still loading asynchronously (ready4={ready4}, ready5={ready5}); will resolve automatically when ready.");
            }
        }
        catch (Exception ex)
        {
            DLog.Error($"[MtsdfVectorFont] TryResolveJupiterFontGroups failed: {ex}");
        }
    }

    private unsafe (nint NativeFont, nint CombatFont, bool AllReady) InspectFontGroup(nint fg)
    {
        if (fg == 0) return (0, 0, false);

        int nonNullSlots = 0;
        nint firstReady = 0;
        nint nativeFont = 0; // page == 0 (font1.tex)
        nint combatFont = 0; // page == 1 (font2.tex)

        // In FFXIV CN FontGroup (0x278 bytes):
        //   Slots 0..7  (+0x00..+0x7F): ChnAXIS fallback fonts ([fg+0x268] & 0x08 == 0)
        //   Slots 8..15 (+0x80..+0xFF): Primary fonts Jupiter/JupiterLarge ([fg+0x268] & 0x08 != 0)
        for (int i = 0; i < 8; i++)
        {
            nint fontPtr = *(nint*)(fg + (i + 8) * 16);
            if (fontPtr == 0) continue;
            nonNullSlots++;
            if (!IsFontReady(fontPtr))
                return (0, 0, false);

            if (firstReady == 0) firstReady = fontPtr;
            int page = -1;
            nint g = SafeFindGlyph((uint)'5', fontPtr);
            if (g != 0 && *(uint*)g == (uint)'5')
                page = *(byte*)(g + 7) >> 2;

            if (page == 0 && nativeFont == 0) nativeFont = fontPtr;
            else if (page == 1 && combatFont == 0) combatFont = fontPtr;
        }

        if (nonNullSlots == 0) return (0, 0, false);
        if (nativeFont == 0) nativeFont = firstReady;
        return (nativeFont, combatFont, nativeFont != 0);
    }

    private unsafe nint SelectFontDetour(nint fontGroup, byte allowCache)
    {
        // Fast register-only reject: >95% of calls (ChnAXIS, Axis, MiedingerMid, etc.) skip all memory reads!
        if (_fontGroupsResolved &&
            (fontGroup == _fontGroupJupiter || fontGroup == _fontGroupJupiterLarge) &&
            _cfg.IsolateCombatNumbersToFlyText &&
            (*(byte*)(fontGroup + 0x268) & 0x08) != 0)
        {
            if (_fontManagerGlobalPtr != 0)
            {
                nint fm = *(nint*)_fontManagerGlobalPtr;
                nint fmHolder = fm != 0 ? *(nint*)(fm + 0x10) : 0;
                nint groupsBase = fmHolder != 0 ? *(nint*)fmHolder : 0;
                if (groupsBase != _resolvedGroupsBase)
                {
                    _fontGroupsResolved = false;
                    return _selectFontHook!.Original(fontGroup, allowCache);
                }
            }
            nint chosen = fontGroup == _fontGroupJupiter
                ? (_inFlyTextDepth > 0 ? _combatJupiterFont : _nativeJupiterFont)
                : (_inFlyTextDepth > 0 ? _combatJupiterLargeFont : _nativeJupiterLargeFont);
            if (chosen != 0 && (*(byte*)(chosen + 0x1A2) & 0x03) == 0x03)
            {
                *(nint*)(fontGroup + 0x250) = chosen;
                *(float*)(fontGroup + 0x258) = -1f;
                return chosen;
            }
        }
        return _selectFontHook!.Original(fontGroup, allowCache);
    }

    private void InitHotbarMiedingerHook()
    {
        try
        {
            var sig = DService.Instance().SigScanner;
            if (sig.TryScanText(SIG_FONT_FIND_GLYPH, out nint findAddr))
                _findGlyph = Marshal.GetDelegateForFunctionPointer<FindGlyphDelegate>(findAddr);

            if (sig.TryScanText(SIG_CN_FONT_FALLBACK_CHECK, out nint checkAddr))
            {
                _fallbackCheckHook = DService.Instance().Hook.HookFromAddress<CheckFallbackCharDelegate>(checkAddr, CheckFallbackCharDetour);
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
                        return; // Keep [checker+0x61] = 1 -> render with MiedingerMid MTSDF!
                }
            }
        }
        _fallbackCheckHook!.Original(checker, glyphCtx);
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        _inFlyTextDepth = 0; // Frame-boundary safety reset
        _shader?.TickDeferredReleases();

        if (_fontGroupCheckSw.ElapsedMilliseconds >= 1000)
        {
            _fontGroupCheckSw.Restart();
            TryResolveJupiterFontGroups();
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
                if (unit == null || !unit->IsVisible || unit->UldManager.NodeList == null) continue;

                for (int ni = 0; ni < unit->UldManager.NodeListCount; ni++)
                {
                    var node = unit->UldManager.NodeList[ni];
                    if (node == null || (int)node->Type < 1000) continue;

                    var comp = ((AtkComponentNode*)node)->Component;
                    if (comp == null || comp->UldManager.NodeList == null) continue;

                    for (int ci = 0; ci < comp->UldManager.NodeListCount; ci++)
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

            _bakePlateDrawHook = DService.Instance().Hook.HookFromAddress<AddonNamePlate.BakePlateRenderer.Delegates.Draw>(drawAddr, BakePlateDrawDetour);
            _bakePlateDrawHook.Enable();
            DService.Instance().Log.Information($"[MtsdfVectorFont] NamePlate live-vector draw hook enabled via {src} @ 0x{drawAddr:X}");
        }
        catch (Exception ex)
        {
            DLog.Error($"[MtsdfVectorFont] InitNamePlateLiveDrawHook failed: {ex}");
        }
    }

    private unsafe void BakePlateDrawDetour(AddonNamePlate.BakePlateRenderer* thisPtr, AtkTextNode* node)
    {
        if (thisPtr != null)
        {
            byte prev = thisPtr->DisableFixedFontResolution;
            thisPtr->DisableFixedFontResolution = 1;
            try
            {
                _bakePlateDrawHook!.Original(thisPtr, node);
            }
            finally
            {
                thisPtr->DisableFixedFontResolution = prev;
            }
            return;
        }
        _bakePlateDrawHook!.Original(thisPtr, node);
    }

    private unsafe void InvalidateNamePlateBakeCache()
    {
        try
        {
            var mgr = RaptureAtkUnitManager.Instance();
            if (mgr == null) return;

            var addon = (AddonNamePlate*)mgr->GetAddonByName("NamePlate");
            if (addon == null || addon->NamePlateObjectArray == null) return;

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

            DService.Instance().Log.Information(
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
        _shaderDirty = true;
        _debounceSw.Restart();
        SaveConfig(_cfg);
    }
}
