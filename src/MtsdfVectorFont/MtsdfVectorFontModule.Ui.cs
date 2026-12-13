using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using OmenTools;
using OmenTools.Dalamud;

namespace DailyRoutines.ModulesLocal;

public sealed partial class MtsdfVectorFont
{
    private const int FontSlotCjk     = 0;
    private const int FontSlotLatin   = 1;
    private const int FontSlotCombat  = 2;
    private const int FontSlotMsdfExe = 3;

    private int _fileDialogOpen;
    private readonly object _pickedLock = new();
    private (int Slot, string Path)? _pendingPickedFont;

    private bool _mainModExistsCache;
    private bool _msdfExeFoundCache;
    private readonly Stopwatch _mainModCheckSw = new();

    private readonly record struct BuildPlan(
        bool MainExists,
        bool MsdfExeFound,
        bool MissingCjk,
        bool MissingLatin,
        bool MissingCombat,
        bool MainDirty,
        bool CombatDirty,
        bool UseFastBuild,
        bool NeedsAutoCalibrate)
    {
        public bool HasMissingFiles => MissingCjk || MissingLatin || MissingCombat;
        public bool HasAnyDirty => MainDirty || CombatDirty;
    }

    private void InitializeBaselineSignaturesIfNeeded()
    {
        if (!string.IsNullOrEmpty(_cfg.LastBuiltMainSignature))
            return;

        string? modRoot = PenumbraBridge.GetModDirectory();
        bool hasV3Main = !string.IsNullOrWhiteSpace(modRoot) &&
                         File.Exists(Path.Combine(modRoot, _cfg.ModFolderName, "common", "font", "chnaxis_360.fdt")) &&
                         File.Exists(Path.Combine(modRoot, _cfg.ModFolderName, "common", "font", "miedingermid_36.fdt"));
        if (hasV3Main)
        {
            _cfg.MarkBuilt(builtMain: true, builtCombat: true, exportedShaders: _cfg.IncludeShcdInMod);
            SaveConfig(_cfg);
        }
    }

    private (bool MainExists, bool MsdfExeFound) RefreshModAndToolStatus(bool force = false)
    {
        if (!force && _mainModCheckSw.IsRunning && _mainModCheckSw.ElapsedMilliseconds < 2000)
            return (_mainModExistsCache, _msdfExeFoundCache);

        _mainModCheckSw.Restart();
        string? modRoot = PenumbraBridge.GetModDirectory();
        _mainModExistsCache = !string.IsNullOrWhiteSpace(modRoot) &&
                              File.Exists(Path.Combine(modRoot, _cfg.ModFolderName, "common", "font", "chnaxis_360.fdt"));
        _msdfExeFoundCache = AtlasBuilderService.LocateMsdfAtlasGen(_cfg, ConfigDirectoryPath).ExePath != null;
        return (_mainModExistsCache, _msdfExeFoundCache);
    }

    private BuildPlan ComputeBuildPlan()
    {
        var (mainExists, msdfExeFound) = RefreshModAndToolStatus();
        bool missingCjk = string.IsNullOrWhiteSpace(_cfg.CjkFontPath) || !File.Exists(_cfg.CjkFontPath);
        bool missingLat = string.IsNullOrWhiteSpace(_cfg.LatinFontPath) || !File.Exists(_cfg.LatinFontPath);
        bool missingCombat = _cfg.BuildStandaloneCombatMod &&
                             (string.IsNullOrWhiteSpace(_cfg.CombatFontPath) || !File.Exists(_cfg.CombatFontPath));

        bool mainDirty = !mainExists ||
                         !string.Equals(_cfg.LastBuiltMainSignature, _cfg.ComputeMainBuildSignature(), StringComparison.Ordinal);
        bool combatDirty = !string.Equals(_cfg.LastBuiltCombatSignature, _cfg.ComputeCombatBuildSignature(), StringComparison.Ordinal);

        bool useFastBuild = !mainDirty && combatDirty && mainExists;
        bool needsAutoCalibrate = mainDirty && !_cfg.ManualTypographyOverride;

        return new BuildPlan(mainExists, msdfExeFound, missingCjk, missingLat, missingCombat, mainDirty, combatDirty, useFastBuild, needsAutoCalibrate);
    }

    private bool IsShaderUnsavedToStartup() =>
        _cfg.EnableLiveShader &&
        !string.Equals(_cfg.LastExportedShaderSignature, _cfg.ComputeShaderSignature(), StringComparison.Ordinal);

    private void DrainPendingFontPick()
    {
        (int Slot, string Path)? picked;
        lock (_pickedLock)
        {
            picked = _pendingPickedFont;
            _pendingPickedFont = null;
        }
        if (!picked.HasValue) return;

        var (slot, path) = picked.Value;
        switch (slot)
        {
            case FontSlotCjk:
                if (!string.Equals(_cfg.CjkFontPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    _cfg.CjkFontPath = path;
                    _cfg.ManualTypographyOverride = false;
                }
                break;
            case FontSlotLatin:
                if (!string.Equals(_cfg.LatinFontPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    _cfg.LatinFontPath = path;
                    _cfg.ManualTypographyOverride = false;
                }
                break;
            case FontSlotCombat:
                _cfg.CombatFontPath = path;
                break;
            case FontSlotMsdfExe:
                _cfg.MsdfAtlasGenPath = path;
                RefreshModAndToolStatus(force: true);
                SaveConfig(_cfg);
                SetNotice($"已指定生成工具：{Path.GetFileName(path)}", false);
                return;
        }
        SaveConfig(_cfg);
        SetNotice($"已选择字体文件：{Path.GetFileName(path)}", false);
    }

    private void OpenFontFileDialog(int slot, string currentPath)
    {
        if (Interlocked.CompareExchange(ref _fileDialogOpen, 1, 0) != 0)
            return;

        bool isExe = slot == FontSlotMsdfExe;
        var thread = new Thread(() =>
        {
            try
            {
                using var dlg = new System.Windows.Forms.OpenFileDialog
                {
                    Title  = isExe ? "选择 msdf-atlas-gen.exe" : "选择字体文件",
                    Filter = isExe
                        ? "msdf-atlas-gen.exe|msdf-atlas-gen.exe|可执行文件 (*.exe)|*.exe"
                        : "字体文件 (*.ttf;*.otf;*.ttc)|*.ttf;*.otf;*.ttc|所有文件 (*.*)|*.*",
                    CheckFileExists = true,
                };
                if (!string.IsNullOrWhiteSpace(currentPath))
                {
                    string? dir = Path.GetDirectoryName(currentPath);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                        dlg.InitialDirectory = dir;
                }
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    lock (_pickedLock)
                        _pendingPickedFont = (slot, dlg.FileName);
                }
            }
            catch (Exception ex)
            {
                DLog.Warning($"[MtsdfVectorFont] OpenFontFileDialog failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _fileDialogOpen, 0);
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    protected override void ConfigUI()
    {
        if (_shader == null || _builder == null) return;
        if (!_uiCatalogLoaded)
        {
            _uiCatalogLoaded = true;
            _fonts = SystemFontScanner.ScanInstalledFonts();
            _conflicts = PenumbraBridge.ScanFontConflicts(_cfg.ModFolderName, _cfg.CombatModFolderName, _cfg.BuildStandaloneCombatMod);
            RefreshModAndToolStatus(force: true);
        }

        DrainPendingFontPick();

        var green  = new Vector4(0.35f, 0.92f, 0.55f, 1f);
        var yellow = new Vector4(1.00f, 0.80f, 0.30f, 1f);
        var red    = new Vector4(1.00f, 0.42f, 0.42f, 1f);
        var dim    = new Vector4(0.68f, 0.72f, 0.78f, 1f);

        var plan = ComputeBuildPlan();
        DrawHeaderSection(plan, green, yellow, red, dim);

        ImGui.Spacing();

        if (ImGui.BeginTabBar("##MtsdfTabs"))
        {
            if (ImGui.BeginTabItem("字库工坊"))
            {
                DrawWorkshopTab(plan, green, yellow, red, dim);
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("日常调校"))
            {
                DrawTuningTab(dim);
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }
    }

    private void DrawHeaderSection(BuildPlan plan, Vector4 green, Vector4 yellow, Vector4 red, Vector4 dim)
    {
        Vector4 statusColor;
        string statusText;
        if (!_cfg.EnableLiveShader)
        {
            statusColor = yellow;
            statusText = "● 实时渲染已暂停（当前使用游戏默认效果）";
        }
        else if (_shader!.IsActive && _shader.IsFullyAttached)
        {
            statusColor = green;
            statusText = "● 实时渲染已启用";
        }
        else if (_shader.IsActive)
        {
            statusColor = yellow;
            statusText = "● 实时渲染部分启用";
        }
        else
        {
            statusColor = yellow;
            statusText = "● 等待游戏画面就绪...";
        }

        ImGui.TextColored(statusColor, statusText);
        DrawTooltip($"底层着色器状态：{_shader!.LastStatus}");

        if (plan.HasAnyDirty)
        {
            ImGui.SameLine();
            ImGui.TextColored(yellow, " · 字库有未生效改动");
        }
        if (IsShaderUnsavedToStartup())
        {
            ImGui.SameLine();
            ImGui.TextColored(dim, " · 启动默认待保存");
        }

        if (_conflicts.Count > 0)
        {
            ImGui.TextColored(red, $"检测到 {_conflicts.Count} 个字体冲突 Mod：{string.Join("、", _conflicts.Select(c => $"{c.ModName}(P{c.Priority})"))}");
            ImGui.SameLine();
            if (ImGui.SmallButton("一键禁用冲突 Mod"))
            {
                if (PenumbraBridge.DisableConflictingMods(_conflicts))
                {
                    _conflicts.Clear();
                    SetNotice("已禁用冲突 Mod，重启游戏后生效。", false);
                }
                else
                {
                    SetNotice("禁用失败，请确认 Penumbra 处于启用状态。", true);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(_noticeMsg))
        {
            ImGui.Spacing();
            ImGui.TextColored(_noticeIsErr ? red : green, _noticeMsg);
            ImGui.SameLine();
            if (ImGui.SmallButton("×##closeNotice"))
                _noticeMsg = string.Empty;
        }
    }

    private void DrawWorkshopTab(BuildPlan plan, Vector4 green, Vector4 yellow, Vector4 red, Vector4 dim)
    {
        bool busy = _builder!.IsBusy;

        ImGui.TextColored(dim, "选择喜欢的字体并生成字库，完成后重启游戏即可生效。");
        ImGui.Spacing();

        ImGui.TextUnformatted("字体搭配");
        ImGui.SameLine();
        if (ImGui.SmallButton("刷新系统字体"))
        {
            _fonts = SystemFontScanner.ScanInstalledFonts();
            _conflicts = PenumbraBridge.ScanFontConflicts(_cfg.ModFolderName, _cfg.CombatModFolderName, _cfg.BuildStandaloneCombatMod);
            RefreshModAndToolStatus(force: true);
            SetNotice($"已扫描 {_fonts.Count} 个系统字体。", false);
        }

        string cjkPath = _cfg.CjkFontPath;
        if (DrawFontPickerRow("中文字体", FontSlotCjk, ref cjkPath, ref _cjkSearch, 320f, plan.MissingCjk, red, "用于中文正文与界面说明的主字体。"))
        {
            _cfg.CjkFontPath = cjkPath;
            _cfg.ManualTypographyOverride = false;
            SaveConfig(_cfg);
        }

        string latPath = _cfg.LatinFontPath;
        if (DrawFontPickerRow("西文与数字", FontSlotLatin, ref latPath, ref _latSearch, 320f, plan.MissingLatin, red, "用于英文字母、普通数字与半角标点符号。"))
        {
            _cfg.LatinFontPath = latPath;
            _cfg.ManualTypographyOverride = false;
            SaveConfig(_cfg);
        }

        ImGui.Spacing();

        bool buildCombat = _cfg.BuildStandaloneCombatMod;
        if (ImGui.Checkbox("独立战斗伤害数字", ref buildCombat))
        {
            _cfg.BuildStandaloneCombatMod = buildCombat;
            SaveConfig(_cfg);
            _conflicts = PenumbraBridge.ScanFontConflicts(_cfg.ModFolderName, _cfg.CombatModFolderName, _cfg.BuildStandaloneCombatMod);
        }
        DrawTooltip("单独生成战斗数字字库 Mod，可在 Penumbra 中与主字库分开管理。");

        if (_cfg.BuildStandaloneCombatMod)
        {
            ImGui.Indent(20f);
            string cbPath = _cfg.CombatFontPath;
            if (DrawFontPickerRow("战斗数字字体", FontSlotCombat, ref cbPath, ref _combatSearch, 300f, plan.MissingCombat, red, "用于战斗伤害飘字的独立数字字体。"))
            {
                _cfg.CombatFontPath = cbPath;
                SaveConfig(_cfg);
            }
            ImGui.Unindent(20f);
        }

        ImGui.Spacing();

        if (ImGui.CollapsingHeader("高级排版与符号设置"))
        {
            ImGui.Indent(8f);
            bool advChanged = false;

            bool preserveAll = _cfg.PreservePuaIcons && _cfg.PreserveTitleBrackets && _cfg.PreserveDecorativeSymbols && _cfg.PreserveCircledAndRoman;
            if (ImGui.Checkbox("保留游戏原版符号与图标", ref preserveAll))
            {
                _cfg.PreservePuaIcons          = preserveAll;
                _cfg.PreserveTitleBrackets     = preserveAll;
                _cfg.PreserveDecorativeSymbols = preserveAll;
                _cfg.PreserveCircledAndRoman   = preserveAll;
                advChanged = true;
            }
            DrawTooltip("1:1 保留豆芽/皇冠等游戏图标、《》书名号、装饰符号与圆圈/罗马数字。");

            ImGui.Separator();
            ImGui.TextColored(dim, _cfg.ManualTypographyOverride
                ? "当前排版：已手动微调（生成字库时将保留您的自定义偏移）"
                : "当前排版：自动校准（更换字体后生成时会自动匹配中英基线）");

            float fLatSz = (float)_cfg.LatinSize;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat("西文字号", ref fLatSz, 42.0f, 58.0f, "%.1f pt"))
            {
                _cfg.LatinSize = fLatSz;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("相对于中文 48pt 字库的西文/数字大小。");

            float fLatY = (float)_cfg.LatinYOffset;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat("西文上下偏移", ref fLatY, -5.0f, 5.0f, "%+.1f px"))
            {
                _cfg.LatinYOffset = fLatY;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("微调西文字母与数字的上下基线位置。");

            float fBrkY = (float)_cfg.BracketYOffset;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat("括号上下偏移", ref fBrkY, -5.0f, 5.0f, "%+.1f px"))
            {
                _cfg.BracketYOffset = fBrkY;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("微调半角括号 () [] {} 的上下位置。");

            float fColY = (float)_cfg.ColonYOffset;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderFloat("冒号上下偏移", ref fColY, -6.0f, 3.0f, "%+.1f px"))
            {
                _cfg.ColonYOffset = fColY;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("微调半角冒号 : 的上下居中位置。");

            int vPad = _cfg.VanillaLeftPad;
            ImGui.SetNextItemWidth(220);
            if (ImGui.SliderInt("原版符号左间距", ref vPad, 0, 8, "%d px"))
            {
                _cfg.VanillaLeftPad = vPad;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("调整保留原版符号的左侧边距。");

            if (advChanged) SaveConfig(_cfg);

            bool disableTools = busy || !plan.MsdfExeFound;
            if (disableTools) ImGui.BeginDisabled();
            if (ImGui.SmallButton("立即自动校准基线"))
            {
                var ct = ResetBuildCts();
                _ = Task.Run(async () =>
                {
                    var (ok, msg) = await _builder.CalibrateOpticalAlignmentAsync(_cfg, ct);
                    if (ok)
                    {
                        _cfg.ManualTypographyOverride = false;
                        SaveConfig(_cfg);
                    }
                    SetNotice(msg, !ok);
                });
            }
            DrawTooltip("立即测算西文字号与垂直偏移，并恢复自动校准模式。");
            ImGui.SameLine();
            if (ImGui.SmallButton("恢复默认排版"))
            {
                _cfg.LatinSize      = 50.0;
                _cfg.LatinYOffset   = 0.8;
                _cfg.BracketYOffset = -0.5;
                _cfg.ColonYOffset   = -2.5;
                _cfg.VanillaLeftPad = 2;
                _cfg.ManualTypographyOverride = false;
                SaveConfig(_cfg);
                SetNotice("已恢复默认排版设置。", false);
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("强制完整重建"))
            {
                StartSmartBuild(forceFull: true, plan);
            }
            DrawTooltip("忽略增量判断，强制重新生成全套中文、西文、扩展字体与战斗数字。");
            if (disableTools) ImGui.EndDisabled();

            ImGui.Unindent(8f);
        }

        ImGui.Separator();

        if (!plan.MsdfExeFound)
        {
            ImGui.TextColored(red, "未检测到生成工具 msdf-atlas-gen.exe，请确保它与模块 DLL 在同一文件夹，或手动指定。");
            ImGui.SameLine();
            if (ImGui.SmallButton("浏览选择工具…"))
                OpenFontFileDialog(FontSlotMsdfExe, _cfg.MsdfAtlasGenPath);
        }

        string planSummary;
        Vector4 planColor;
        if (!plan.MsdfExeFound)
        {
            planSummary = "缺少生成工具 msdf-atlas-gen.exe，暂无法生成字库。";
            planColor = red;
        }
        else if (plan.HasMissingFiles)
        {
            planSummary = "请先补全上方标红的缺失字体文件后再生成。";
            planColor = red;
        }
        else if (plan.UseFastBuild)
        {
            planSummary = "仅战斗数字设置已变更：点击后将自动快速更新（约 3 秒）。";
            planColor = yellow;
        }
        else if (plan.MainDirty)
        {
            planSummary = plan.NeedsAutoCalibrate
                ? "点击后将自动校准中英基线并完整生成字库（约 25 秒）。"
                : "点击后将保留自定义排版并完整生成字库（约 25 秒）。";
            planColor = yellow;
        }
        else
        {
            planSummary = "当前字库已与配置一致；如需重新生成可直接点击下方按钮。";
            planColor = green;
        }
        ImGui.TextColored(planColor, planSummary);

        bool disablePrimary = busy || plan.HasMissingFiles || !plan.MsdfExeFound;
        if (disablePrimary) ImGui.BeginDisabled();
        int pushed = BeginAccentButton(!disablePrimary && plan.HasAnyDirty);
        if (ImGui.Button("生成并应用字库", new Vector2(180, 30)))
            StartSmartBuild(forceFull: false, plan);
        EndAccentButton(pushed);
        DrawTooltip("全自动完成基线校准（如未手动微调）、字库生成并注册到 Penumbra。");
        if (disablePrimary) ImGui.EndDisabled();

        if (busy || (_builder.Progress > 0f && _builder.Progress < 1f))
        {
            ImGui.Spacing();
            ImGui.ProgressBar(_builder.Progress, new Vector2(360, 18), $"{(int)(_builder.Progress * 100)}%");
            if (busy)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("取消"))
                    _buildCts?.Cancel();
            }
            ImGui.TextColored(yellow, _builder.StatusText);
        }
    }

    private void StartSmartBuild(bool forceFull, BuildPlan plan)
    {
        if (!plan.MsdfExeFound)
        {
            SetNotice("未找到 msdf-atlas-gen.exe，请先指定工具路径。", true);
            return;
        }
        if (plan.HasMissingFiles)
        {
            SetNotice("所选字体文件不存在，请重新选择后再生成。", true);
            return;
        }

        SaveConfig(_cfg);
        var ct = ResetBuildCts();
        bool skipChn = !forceFull && plan.UseFastBuild;
        bool shouldCalibrate = (!skipChn) && !_cfg.ManualTypographyOverride && (forceFull || plan.MainDirty);

        _ = Task.Run(async () =>
        {
            if (shouldCalibrate)
            {
                var (calOk, calMsg) = await _builder!.CalibrateOpticalAlignmentAsync(_cfg, ct);
                if (!calOk)
                {
                    SetNotice(calMsg, true);
                    return;
                }
                SaveConfig(_cfg);
            }

            var (ok, msg) = await _builder!.BuildAndDeployAsync(_cfg, autoRegisterPenumbra: true, skipChnAxis: skipChn, ct);
            if (ok)
            {
                _cfg.MarkBuilt(builtMain: !skipChn, builtCombat: true, exportedShaders: _cfg.IncludeShcdInMod);
                SaveConfig(_cfg);
                _mainModExistsCache = true;
                _mainModCheckSw.Restart();
            }

            var updatedConflicts = await DService.Instance().Framework.RunOnFrameworkThread(() =>
                PenumbraBridge.ScanFontConflicts(_cfg.ModFolderName, _cfg.CombatModFolderName, _cfg.BuildStandaloneCombatMod));
            if (updatedConflicts != null) _conflicts = updatedConflicts;
            SetNotice(msg, !ok);
        });
    }

    private void DrawTuningTab(Vector4 dim)
    {
        ImGui.TextColored(dim, "此处所有选项均实时生效，拖动后界面文字与头顶名牌会立刻更新，无需重启游戏。");
        ImGui.Spacing();

        bool enableLive = _cfg.EnableLiveShader;
        if (ImGui.Checkbox("启用实时矢量渲染", ref enableLive))
        {
            _cfg.EnableLiveShader = enableLive;
            MarkShaderDirty();
        }
        DrawTooltip("关闭后将立即恢复游戏默认或启动时保存的渲染效果。");

        ImGui.Separator();
        ImGui.BeginDisabled(!_cfg.EnableLiveShader);

        DrawPresetButton("4K 锐利", 0.492f, 1.35f, 0.26f, 0.65f, "高分辨率显示器推荐预设：兼顾清晰边缘与舒适笔画粗细。");
        ImGui.SameLine();
        DrawPresetButton("2K 柔和", 0.498f, 1.15f, 0.16f, 0.80f, "适合 1080p / 2K 显示器，降低对比并增强小字清晰度。");
        ImGui.SameLine();
        DrawPresetButton("纤细轻量", 0.504f, 1.05f, 0.14f, 0.45f, "偏细轻量字形观感，适合原本字重偏粗的字体。");
        ImGui.SameLine();
        if (ImGui.Button("恢复默认"))
        {
            _cfg.EdgeThreshold = 0.492f;
            _cfg.OutlinePx = 1.35f;
            _cfg.OledContrast = 0.26f;
            _cfg.SmallBoost = 0.65f;
            MarkShaderDirty();
        }
        DrawTooltip("重置全部实时渲染参数到推荐默认值。");

        ImGui.Spacing();

        ImGui.SetNextItemWidth(240);
        float weightStep = (0.500f - _cfg.EdgeThreshold) * 1000f;
        if (ImGui.SliderFloat("笔画粗细", ref weightStep, -60f, 80f, "%+.0f"))
        {
            _cfg.EdgeThreshold = Math.Clamp(0.500f - weightStep / 1000f, 0.420f, 0.560f);
            MarkShaderDirty();
        }
        DrawTooltip("调整字体笔画粗细，向右拖动加粗，向左拖动变细。");

        ImGui.SetNextItemWidth(240);
        float outPx = _cfg.OutlinePx;
        if (ImGui.SliderFloat("描边厚度", ref outPx, 0.00f, 3.00f, "%.2f px"))
        {
            _cfg.OutlinePx = outPx;
            MarkShaderDirty();
        }
        DrawTooltip("调整文字外描边、柔和光晕与同图集界面图标的描边厚度（0.00 可关闭描边）。");

        ImGui.SetNextItemWidth(240);
        float contrastPct = _cfg.OledContrast * 100f;
        if (ImGui.SliderFloat("明暗对比", ref contrastPct, 0f, 55f, "%.0f%%"))
        {
            _cfg.OledContrast = Math.Clamp(contrastPct / 100f, 0.00f, 0.55f);
            MarkShaderDirty();
        }
        DrawTooltip("按前景色明暗双向补偿对比度：浅字提亮防发虚，深字收紧防粘连。");

        ImGui.SetNextItemWidth(240);
        float smallPct = _cfg.SmallBoost * 100f;
        if (ImGui.SliderFloat("小字清晰度", ref smallPct, 0f, 100f, "%.0f%%"))
        {
            _cfg.SmallBoost = Math.Clamp(smallPct / 100f, 0.00f, 1.00f);
            MarkShaderDirty();
        }
        DrawTooltip("仅在文字大幅缩小时介入，提升小号界面文字边缘清晰度，不影响大号标题。");

        ImGui.Spacing();

        int saveAccent = BeginAccentButton(IsShaderUnsavedToStartup());
        if (ImGui.Button("保存为启动默认"))
        {
            try
            {
                string? root = PenumbraBridge.GetModDirectory();
                if (string.IsNullOrWhiteSpace(root))
                {
                    SetNotice("未找到 Penumbra Mod 目录。", true);
                }
                else
                {
                    string outSh = Path.Combine(root, _cfg.ModFolderName, "shader", "sm5", "shcd");
                    Dx11ShaderHotSwap.ExportShcdFiles(_cfg, outSh);
                    _cfg.MarkShaderExported();
                    SaveConfig(_cfg);
                    SetNotice("已将当前画面参数保存为启动默认效果。", false);
                }
            }
            catch (Exception ex)
            {
                SetNotice($"保存失败: {ex.Message}", true);
            }
        }
        EndAccentButton(saveAccent);
        DrawTooltip("将当前参数写入主字库 Mod，下次启动游戏在插件加载前也会保持同样观感。");

        ImGui.SameLine();
        if (ImGui.Button("重新接管渲染"))
        {
            _shader!.TryAttach();
            if (_shader.ApplyParameters(_cfg))
            {
                DService.Instance().Framework.RunOnFrameworkThread(InvalidateNamePlateBakeCache);
                SetNotice("已重新接管游戏文字渲染并同步刷新头顶名牌。", false);
            }
            else
            {
                SetNotice("接管渲染失败，请确认游戏画面已完全加载。", true);
            }
        }
        DrawTooltip("当出现部分文字未生效时，可手动重新应用当前渲染效果。");

        ImGui.SameLine();
        if (ImGui.Button("刷新头顶名牌"))
        {
            DService.Instance().Framework.RunOnFrameworkThread(InvalidateNamePlateBakeCache);
            SetNotice("已刷新场景内角色与 NPC 头顶名牌。", false);
        }
        DrawTooltip("立即清除名牌缓存并按当前参数重绘头顶名牌。");

        ImGui.EndDisabled();

        ImGui.Separator();
        ImGui.TextColored(dim, "界面增强开关（即时生效）");

        bool unifyHotbar = _cfg.UnifyHotbarKeybindMiedingerMid;
        if (ImGui.Checkbox("统一快捷栏键位字体", ref unifyHotbar))
        {
            _cfg.UnifyHotbarKeybindMiedingerMid = unifyHotbar;
            if (unifyHotbar) _fallbackCheckHook?.Enable();
            else _fallbackCheckHook?.Disable();
            SaveConfig(_cfg);
            DService.Instance().Framework.RunOnFrameworkThread(RefreshHotbarKeybindCaches);
        }
        DrawTooltip("使快捷栏字母、组合键与数字保持统一的矢量字体风格，切换立即生效。");

        bool canIsolate = _cfg.BuildStandaloneCombatMod;
        if (!canIsolate) ImGui.BeginDisabled();
        bool isolateCombat = _cfg.IsolateCombatNumbersToFlyText;
        if (ImGui.Checkbox("战斗字体仅用于伤害飘字", ref isolateCombat))
        {
            _cfg.IsolateCombatNumbersToFlyText = isolateCombat;
            if (isolateCombat) { _selectFontHook?.Enable(); _createFlyTextHook?.Enable(); }
            else { _selectFontHook?.Disable(); _createFlyTextHook?.Disable(); _inFlyTextDepth = 0; }
            SetFlyTextLifecycleListeners(isolateCombat);
            SaveConfig(_cfg);
        }
        if (!canIsolate) ImGui.EndDisabled();
        DrawTooltip(canIsolate
            ? "将独立战斗数字字体限定于伤害飘字，成就、角色面板等其余界面保持原版数字。"
            : "需先在「字库工坊」中开启「独立战斗伤害数字」才能使用此功能。");
    }

    private void DrawPresetButton(string label, float edge, float outline, float contrast, float small, string tooltip)
    {
        bool active = _cfg.EnableLiveShader &&
                      Math.Abs(_cfg.EdgeThreshold - edge) < 0.0015f &&
                      Math.Abs(_cfg.OutlinePx - outline) < 0.02f &&
                      Math.Abs(_cfg.OledContrast - contrast) < 0.015f &&
                      Math.Abs(_cfg.SmallBoost - small) < 0.02f;

        int pushed = BeginAccentButton(active);
        if (ImGui.Button(label))
        {
            _cfg.EdgeThreshold = edge;
            _cfg.OutlinePx     = outline;
            _cfg.OledContrast  = contrast;
            _cfg.SmallBoost    = small;
            MarkShaderDirty();
        }
        EndAccentButton(pushed);
        DrawTooltip(tooltip);
    }

    private bool DrawFontPickerRow(
        string label, int slot, ref string currentPath, ref string searchBuf,
        float comboWidth, bool isMissing, Vector4 red, string tooltip)
    {
        bool changed = false;
        string cur = currentPath;
        string preview = string.IsNullOrWhiteSpace(cur)
            ? "(未选择)"
            : (_fonts.FirstOrDefault(f => f.FilePath.Equals(cur, StringComparison.OrdinalIgnoreCase))?.DisplayName
               ?? Path.GetFileName(cur));

        ImGui.SetNextItemWidth(comboWidth);
        if (ImGui.BeginCombo($"##font_{slot}", preview))
        {
            ImGui.SetNextItemWidth(Math.Max(220f, comboWidth - 20f));
            ImGui.InputText($"##search_{slot}", ref searchBuf, 128);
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
        DrawTooltip(tooltip);

        ImGui.SameLine();
        if (ImGui.Button($"浏览…##browse_{slot}"))
            OpenFontFileDialog(slot, cur);
        DrawTooltip("从电脑任意文件夹选择本地字体文件（.ttf / .otf / .ttc）。");

        ImGui.SameLine();
        ImGui.TextUnformatted(label);
        DrawTooltip(tooltip);

        if (isMissing)
            ImGui.TextColored(red, $"  未找到{label}文件，请重新选择或点击「浏览…」。");

        return changed;
    }

    private static int BeginAccentButton(bool highlighted)
    {
        if (!highlighted) return 0;
        ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.18f, 0.50f, 0.80f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.24f, 0.58f, 0.90f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.14f, 0.42f, 0.70f, 1.00f));
        return 3;
    }

    private static void EndAccentButton(int pushed)
    {
        if (pushed > 0) ImGui.PopStyleColor(pushed);
    }

    private static void DrawTooltip(string text)
    {
        if (!ImGui.IsItemHovered()) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(340f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private void SetNotice(string msg, bool isErr)
    {
        _noticeMsg   = msg;
        _noticeIsErr = isErr;
    }
}
