using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DailyRoutines.Module.Abstractions;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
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
public sealed class MtsdfVectorFont : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title       = "4K MTSDF 矢量字体引擎",
        Description = "零 Hook DX11 GPU 矢量字体实时热调（240Hz 滑块调字重/描边/Gamma）+ 图形化一键生成统一 48pt MTSDF 字库并自动部署到 Penumbra。",
        Category    = ModuleCategory.Interface,
        Author      = ["Antigravity"]
    };

    public override string ModuleName => nameof(MtsdfVectorFont);

    private MtsdfConfig          _cfg = new();
    private Dx11ShaderHotSwap?   _shader;
    private AtlasBuilderService? _builder;
    private List<SystemFontEntry> _fonts = new();
    private List<FontConflictInfo> _conflicts = new();

    private string  _cjkSearch       = string.Empty;
    private string  _latSearch       = string.Empty;
    private string  _noticeMsg       = string.Empty;
    private bool    _noticeIsErr     = false;
    private bool    _shaderDirty     = false;
    private string? _resolvedExePath = null;
    private string  _penumbraSummary = string.Empty;
    private readonly Stopwatch _debounceSw = new();

    protected override void Init()
    {
        _cfg     = LoadConfig<MtsdfConfig>() ?? new MtsdfConfig();
        _shader  = new Dx11ShaderHotSwap();
        _builder = new AtlasBuilderService();
        _fonts   = SystemFontScanner.ScanInstalledFonts();
        RefreshEnvironmentState();

        DService.Instance().Framework.Update += OnFrameworkUpdate;

        // Apply live DX11 MTSDF shaders immediately on framework thread!
        DService.Instance().Framework.RunOnFrameworkThread(() =>
        {
            if (_shader != null && _shader.TryAttach() && _cfg.EnableLiveShader)
                _shader.ApplyParameters(_cfg);
        });

        DService.Instance().Log.Information($"[MtsdfVectorFont] v2.2.2 初始化完成 · exe='{_resolvedExePath ?? "NOT_FOUND"}' · {_penumbraSummary}");
    }

    private void RefreshEnvironmentState()
    {
        var (exe, _) = AtlasBuilderService.LocateMsdfAtlasGen(_cfg, ConfigDirectoryPath);
        _resolvedExePath = exe;
        _conflicts = PenumbraBridge.ScanFontConflicts(_cfg.ModFolderName);
        _penumbraSummary = PenumbraBridge.GetPenumbraStatusSummary();
    }

    protected override void Uninit()
    {
        DService.Instance().Framework.Update -= OnFrameworkUpdate;
        _shader?.Dispose();
        _shader = null;
        DLog.Debug("[MtsdfVectorFont] 模块已卸载，已恢复原版字体着色器");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        _shader?.TickDeferredReleases();

        // Debounced ~35ms real-time DX11 shader recompile & atomic hot-swap while dragging sliders
        if (_shaderDirty && _debounceSw.ElapsedMilliseconds >= 35)
        {
            _shaderDirty = false;
            _debounceSw.Stop();
            _shader?.ApplyParameters(_cfg);
        }
    }

    private void MarkShaderDirty()
    {
        _shaderDirty = true;
        _debounceSw.Restart();
        SaveConfig(_cfg);
    }

    protected override void ConfigUI()
    {
        if (_shader == null || _builder == null) return;

        // --- 1. Live Status Header ---
        var green  = new Vector4(0.35f, 0.92f, 0.55f, 1f);
        var yellow = new Vector4(1.00f, 0.80f, 0.30f, 1f);
        var red    = new Vector4(1.00f, 0.42f, 0.42f, 1f);
        var dim    = new Vector4(0.68f, 0.72f, 0.78f, 1f);

        ImGui.TextColored(_shader.IsActive ? green : yellow, $"● {_shader.LastStatus}");
        ImGui.SameLine();
        bool enableLive = _cfg.EnableLiveShader;
        if (ImGui.Checkbox("启用实时 Shader 热调", ref enableLive))
        {
            _cfg.EnableLiveShader = enableLive;
            MarkShaderDirty();
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("重新挂接 Shader"))
        {
            DService.Instance().Framework.RunOnFrameworkThread(() =>
            {
                if (_shader != null && _shader.TryAttach())
                    _shader.ApplyParameters(_cfg);
            });
        }
        bool subpixelVs = _cfg.SubpixelFontVertexPositioning;
        if (ImGui.Checkbox("亚像素级字形顶点对齐（消除小字号高矮不一 / 基线上下跳动 · 实时生效）", ref subpixelVs))
        {
            _cfg.SubpixelFontVertexPositioning = subpixelVs;
            MarkShaderDirty();
        }
        ImGui.TextColored(dim, $"  {_penumbraSummary}");

        // --- Conflict Warning Banner (if any other enabled mod touches chnaxis_*) ---
        if (_conflicts.Count > 0)
        {
            ImGui.Separator();
            ImGui.TextColored(red, $"检测到 {_conflicts.Count} 个可能冲突的字体 Mod：{string.Join("、", _conflicts.Select(c => $"{c.ModName}(P{c.Priority})"))}");
            ImGui.SameLine();
            if (ImGui.SmallButton("一键禁用冲突字体"))
            {
                if (PenumbraBridge.DisableConflictingMods(_conflicts))
                {
                    _conflicts.Clear();
                    SetNotice("已自动禁用冲突字体 Mod，重启游戏后生效。", false);
                }
                else SetNotice("禁用失败，请检查 Penumbra 是否已启用。", true);
            }
        }

        ImGui.Separator();

        // --- 2. One-Click Visual Presets + 4 Real-Time 240Hz Sliders ---
        ImGui.TextColored(new Vector4(0.55f, 0.82f, 1.0f, 1f), "一、实时观感调节（拖动即时生效 · 无需重启）");

        if (ImGui.Button("4K OLED 锐利 (推荐)"))
        {
            _cfg.EdgeThreshold = 0.482f; _cfg.OutlinePx = 1.35f; _cfg.Gamma = 0.88f; _cfg.SmallBoost = 0.014f;
            MarkShaderDirty();
        }
        ImGui.SameLine();
        if (ImGui.Button("2K / 1080p 柔和"))
        {
            _cfg.EdgeThreshold = 0.492f; _cfg.OutlinePx = 1.15f; _cfg.Gamma = 0.94f; _cfg.SmallBoost = 0.018f;
            MarkShaderDirty();
        }
        ImGui.SameLine();
        if (ImGui.Button("高对比战斗"))
        {
            _cfg.EdgeThreshold = 0.462f; _cfg.OutlinePx = 1.60f; _cfg.Gamma = 0.82f; _cfg.SmallBoost = 0.016f;
            MarkShaderDirty();
        }
        ImGui.SameLine();
        if (ImGui.Button("轻盈苹果风"))
        {
            _cfg.EdgeThreshold = 0.502f; _cfg.OutlinePx = 1.05f; _cfg.Gamma = 0.96f; _cfg.SmallBoost = 0.010f;
            MarkShaderDirty();
        }

        ImGui.SetNextItemWidth(260);
        // Display bold-factor intuitively (higher = bolder) while storing EDGE_THRESHOLD (lower = bolder)
        float weightUi = 0.500f - _cfg.EdgeThreshold;
        if (ImGui.SliderFloat("笔画粗细 (越大越粗)", ref weightUi, -0.060f, 0.080f, "%+.3f"))
        {
            _cfg.EdgeThreshold = Math.Clamp(0.500f - weightUi, 0.420f, 0.560f);
            MarkShaderDirty();
        }

        ImGui.SetNextItemWidth(260);
        float outPx = _cfg.OutlinePx;
        if (ImGui.SliderFloat("描边厚度 (像素)", ref outPx, 0.00f, 2.20f, "%.2f px"))
        {
            _cfg.OutlinePx = outPx;
            MarkShaderDirty();
        }

        ImGui.SetNextItemWidth(260);
        float gamma = _cfg.Gamma;
        if (ImGui.SliderFloat("暗底提亮 (QD-OLED Gamma)", ref gamma, 0.65f, 1.25f, "%.2f"))
        {
            _cfg.Gamma = gamma;
            MarkShaderDirty();
        }

        ImGui.SetNextItemWidth(260);
        float smallBoost = _cfg.SmallBoost;
        if (ImGui.SliderFloat("小字清晰增强", ref smallBoost, 0.000f, 0.035f, "%.3f"))
        {
            _cfg.SmallBoost = smallBoost;
            MarkShaderDirty();
        }

        ImGui.Separator();

        // --- 3. Graphical Font Picker + 0.2s Auto Optical Baseline Alignment ---
        ImGui.TextColored(new Vector4(0.55f, 0.82f, 1.0f, 1f), "二、字体选择与一键生成 4K MTSDF 字库");

        // --- msdf-atlas-gen.exe locator & manual picker (handles LoadFromStream!) ---
        if (!string.IsNullOrWhiteSpace(_resolvedExePath))
        {
            ImGui.TextColored(green, $"● 生成器已定位: {_resolvedExePath}");
        }
        else
        {
            ImGui.TextColored(red, "● 未自动检测到 msdf-atlas-gen.exe，请点击右侧按钮手动指定路径：");
        }
        string exeInput = _cfg.MsdfAtlasGenPath;
        ImGui.SetNextItemWidth(380);
        if (ImGui.InputText("msdf-atlas-gen 路径 (留空自动查找)", ref exeInput, 512))
        {
            _cfg.MsdfAtlasGenPath = exeInput;
            SaveConfig(_cfg);
            var (found, _) = AtlasBuilderService.LocateMsdfAtlasGen(_cfg, ConfigDirectoryPath);
            _resolvedExePath = found;
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("浏览选择 exe..."))
        {
            PickMsdfExeAsync();
        }

        string cjkPath = _cfg.CjkFontPath;
        if (DrawFontPicker("中文主字体", ref cjkPath, ref _cjkSearch)) { _cfg.CjkFontPath = cjkPath; SaveConfig(_cfg); }
        string latPath = _cfg.LatinFontPath;
        if (DrawFontPicker("西文/数字副字体", ref latPath, ref _latSearch)) { _cfg.LatinFontPath = latPath; SaveConfig(_cfg); }

        if (ImGui.SmallButton("刷新环境与字体列表"))
        {
            _fonts = SystemFontScanner.ScanInstalledFonts();
            RefreshEnvironmentState();
            SetNotice($"已扫描到 {_fonts.Count} 个本机字体。", false);
        }
        ImGui.SameLine();

        bool busy = _builder.IsBusy;
        if (busy) ImGui.BeginDisabled();
        if (ImGui.SmallButton("一键智能对齐中英基线 (0.2秒)"))
        {
            _ = Task.Run(async () =>
            {
                var (ok, msg) = await _builder.CalibrateOpticalAlignmentAsync(_cfg, ConfigDirectoryPath);
                if (ok) SaveConfig(_cfg);
                SetNotice(msg, !ok);
            });
        }
        if (busy) ImGui.EndDisabled();

        ImGui.TextColored(dim, $"当前排版参数：中文 {_cfg.CjkSize:F0}pt · 西文 {_cfg.LatinSize:F1}pt · 西文Y {_cfg.LatinYOffset:+0.0;-0.0}px · 括号Y {_cfg.BracketYOffset:+0.0;-0.0}px · 冒号Y {_cfg.ColonYOffset:+0.0;-0.0}px");

        // Primary Build & Deploy Button
        if (busy) ImGui.BeginDisabled();
        if (ImGui.Button("  一键生成 4K MTSDF 字库并自动配置 Penumbra（约 50 秒）  "))
        {
            SaveConfig(_cfg);
            _ = Task.Run(async () =>
            {
                var (ok, msg) = await _builder.BuildAndDeployAsync(_cfg, autoRegisterPenumbra: true, moduleConfigDir: ConfigDirectoryPath);
                RefreshEnvironmentState();
                SetNotice(msg, !ok);
            });
        }
        if (busy) ImGui.EndDisabled();

        if (_builder.IsBusy || _builder.Progress > 0f && _builder.Progress < 1f)
        {
            ImGui.ProgressBar(_builder.Progress, new Vector2(420, 18), $"{(int)(_builder.Progress * 100)}%");
            ImGui.TextColored(yellow, _builder.StatusText);
        }

        if (!string.IsNullOrWhiteSpace(_noticeMsg))
            ImGui.TextColored(_noticeIsErr ? red : green, _noticeMsg);

        ImGui.Separator();

        // --- 4. Collapsible Advanced / Geek Panel ---
        if (ImGui.TreeNode("高级 / 极客精调与 Discord 分享"))
        {
            bool changed = false;

            ImGui.TextColored(dim, "原版 FF14 特色符号 1:1 保留：");
            bool pPua = _cfg.PreservePuaIcons;
            if (ImGui.Checkbox("PUA 游戏图标 (豆芽/皇冠/手柄)", ref pPua)) { _cfg.PreservePuaIcons = pPua; changed = true; }
            ImGui.SameLine();
            bool pTitle = _cfg.PreserveTitleBrackets;
            if (ImGui.Checkbox("双层菱形书名号 《 》 与 « »", ref pTitle)) { _cfg.PreserveTitleBrackets = pTitle; changed = true; }

            bool pDec = _cfg.PreserveDecorativeSymbols;
            if (ImGui.Checkbox("装饰符号 (■ ★ ☆ ※ ♪ ♥ ♦ ♠ ♣)", ref pDec)) { _cfg.PreserveDecorativeSymbols = pDec; changed = true; }
            ImGui.SameLine();
            bool pCir = _cfg.PreserveCircledAndRoman;
            if (ImGui.Checkbox("圆圈数字与罗马数字 (①..⑳ ❶..❾ Ⅰ..Ⅹ)", ref pCir)) { _cfg.PreserveCircledAndRoman = pCir; changed = true; }

            ImGui.Separator();
            ImGui.TextColored(dim, "手动光学偏移微调（重新生成字库后生效）：");

            float fLatSz = (float)_cfg.LatinSize;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat("西文字号 (相对中文 48pt)", ref fLatSz, 42.0f, 58.0f, "%.1f pt")) { _cfg.LatinSize = fLatSz; changed = true; }

            float fLatY = (float)_cfg.LatinYOffset;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat("西文/数字 垂直偏移", ref fLatY, -5.0f, 5.0f, "%+.1f px")) { _cfg.LatinYOffset = fLatY; changed = true; }

            float fBrkY = (float)_cfg.BracketYOffset;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat("半角括号 []() 垂直偏移", ref fBrkY, -5.0f, 5.0f, "%+.1f px")) { _cfg.BracketYOffset = fBrkY; changed = true; }

            float fColY = (float)_cfg.ColonYOffset;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat("冒号 : 垂直偏移", ref fColY, -6.0f, 3.0f, "%+.1f px")) { _cfg.ColonYOffset = fColY; changed = true; }

            int vPad = _cfg.VanillaLeftPad;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderInt("原版符号 《 》 左对齐补偿", ref vPad, 0, 8)) { _cfg.VanillaLeftPad = vPad; changed = true; }

            bool incShcd = _cfg.IncludeShcdInMod;
            if (ImGui.Checkbox("生成 Mod 时同时导出 .shcd（零 Hook 静态兜底）", ref incShcd)) { _cfg.IncludeShcdInMod = incShcd; changed = true; }

            if (changed) SaveConfig(_cfg);

            ImGui.Separator();
            if (ImGui.Button("复制预设分享串 (发 Discord)"))
            {
                ImGui.SetClipboardText(_cfg.ExportPresetString());
                SetNotice("已复制 MTSDF1 预设分享串到剪贴板！", false);
            }
            ImGui.SameLine();
            if (ImGui.Button("从剪贴板导入预设"))
            {
                string clip = ImGui.GetClipboardText();
                if (_cfg.TryImportPresetString(clip, out string err))
                {
                    MarkShaderDirty();
                    SetNotice("预设导入成功！实时 Shader 参数已立即生效。", false);
                }
                else SetNotice($"导入失败: {err}", true);
            }
            ImGui.SameLine();
            if (ImGui.Button("仅导出当前 Shader 到 Mod"))
            {
                try
                {
                    string? root = PenumbraBridge.GetModDirectory();
                    if (string.IsNullOrWhiteSpace(root))
                        SetNotice("未找到 Penumbra Mod 目录。", true);
                    else
                    {
                        string outSh = Path.Combine(root, _cfg.ModFolderName, "shader", "sm5", "shcd");
                        Dx11ShaderHotSwap.ExportShcdFiles(_cfg, outSh);
                        SetNotice($"已将当前滑块参数固化导出至 {outSh}！", false);
                    }
                }
                catch (Exception ex) { SetNotice($"导出失败: {ex.Message}", true); }
            }

            ImGui.TreePop();
        }
    }

    private bool DrawFontPicker(string label, ref string currentPath, ref string searchBuf)
    {
        bool changed = false;
        string cur = currentPath;
        string preview = string.IsNullOrWhiteSpace(cur)
            ? "(未选择)"
            : (_fonts.FirstOrDefault(f => f.FilePath.Equals(cur, StringComparison.OrdinalIgnoreCase))?.DisplayName
               ?? Path.GetFileName(cur));

        ImGui.SetNextItemWidth(380);
        if (ImGui.BeginCombo(label, preview))
        {
            ImGui.SetNextItemWidth(350);
            ImGui.InputText($"##search_{label}", ref searchBuf, 128);
            ImGui.Separator();

            string q = searchBuf.Trim();
            foreach (var f in _fonts)
            {
                if (q.Length > 0 && !f.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;
                bool selected = f.FilePath.Equals(cur, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(f.DisplayName, selected))
                {
                    currentPath = f.FilePath;
                    changed = true;
                }
                if (selected) ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        return changed;
    }

    private void PickMsdfExeAsync()
    {
        var t = new Thread(() =>
        {
            try
            {
                using var dlg = new OpenFileDialog
                {
                    Title  = "选择 msdf-atlas-gen.exe",
                    Filter = "msdf-atlas-gen.exe|msdf-atlas-gen.exe|可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
                    CheckFileExists = true
                };
                if (dlg.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    _cfg.MsdfAtlasGenPath = dlg.FileName;
                    SaveConfig(_cfg);
                    _resolvedExePath = dlg.FileName;
                    SetNotice($"已手动指定生成器路径: {dlg.FileName}", false);
                }
            }
            catch (Exception ex)
            {
                SetNotice($"打开文件选择框失败: {ex.Message}", true);
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
    }

    private void SetNotice(string msg, bool isErr)
    {
        _noticeMsg   = msg;
        _noticeIsErr = isErr;
    }
}
