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
    private const int FontSlotCjk      = 0;
    private const int FontSlotLatin    = 1;
    private const int FontSlotHotbar   = 2;
    private const int FontSlotCooldown = 3;
    private const int FontSlotCurrency = 4;
    private const int FontSlotCombat   = 5;
    private const int FontSlotMsdfExe  = 6;

    private int _fileDialogOpen;
    private readonly object _pickedLock = new();
    private (int Slot, string Path)? _pendingPickedFont;

    private bool _chnExistsCache;
    private bool _fullModExistsCache;
    private bool _msdfExeFoundCache;
    private readonly Stopwatch _mainModCheckSw = new();

    private readonly record struct BuildPlan(
        bool ChnExists,
        bool FullModExists,
        bool MsdfExeFound,
        bool NeedsMsdfExe,
        bool MissingCjk,
        bool MissingLatin,
        bool MissingHotbar,
        bool MissingCooldown,
        bool MissingCurrency,
        bool MissingCombat,
        bool ChnDirty,
        bool StdDirty,
        bool UseFastBuild,
        bool NeedsAutoCalibrate)
    {
        public bool HasMissingFiles => MissingCjk || MissingLatin || MissingHotbar || MissingCooldown || MissingCurrency || MissingCombat;
        public bool HasMissingTool  => NeedsMsdfExe && !MsdfExeFound;
        public bool HasAnyDirty     => ChnDirty || StdDirty;
    }

    private (bool ChnExists, bool FullModExists, bool MsdfExeFound) RefreshModAndToolStatus(bool force = false)
    {
        if (!force && _mainModCheckSw.IsRunning && _mainModCheckSw.ElapsedMilliseconds < 2000)
            return (_chnExistsCache, _fullModExistsCache, _msdfExeFoundCache);

        _mainModCheckSw.Restart();
        string? modRoot = PenumbraBridge.GetModDirectory();
        if (!string.IsNullOrWhiteSpace(modRoot))
        {
            string fontDir = Path.Combine(modRoot, _cfg.ModFolderName, "common", "font");
            bool hasChn = File.Exists(Path.Combine(fontDir, "chnaxis_360.fdt")) &&
                          File.Exists(Path.Combine(fontDir, "font_chn_1.tex"));
            bool hasAxis = File.Exists(Path.Combine(fontDir, "axis_36.fdt")) &&
                           File.Exists(Path.Combine(fontDir, "font1.tex"));
            _chnExistsCache = hasChn || hasAxis;
            _fullModExistsCache = _chnExistsCache &&
                                  File.Exists(Path.Combine(fontDir, "miedingermid_36.fdt")) &&
                                  File.Exists(Path.Combine(fontDir, "jupiter_46.fdt")) &&
                                  File.Exists(Path.Combine(fontDir, "jupiter_90.fdt")) &&
                                  File.Exists(Path.Combine(fontDir, "font1.tex"));
        }
        else
        {
            _chnExistsCache = false;
            _fullModExistsCache = false;
        }
        _msdfExeFoundCache = AtlasBuilderService.LocateMsdfAtlasGen(_cfg, ConfigDirectoryPath).ExePath != null;
        return (_chnExistsCache, _fullModExistsCache, _msdfExeFoundCache);
    }

    private static bool IsMissingFont(bool replace, string path) =>
        replace && (string.IsNullOrWhiteSpace(path) || !File.Exists(path));

    private BuildPlan ComputeBuildPlan()
    {
        var (chnExists, fullModExists, msdfExeFound) = RefreshModAndToolStatus();
        bool needsExe = _cfg.RequiresMsdfAtlasGen();

        bool missingCjk      = IsMissingFont(_cfg.ReplaceCjk, _cfg.CjkFontPath);
        bool missingLatin    = IsMissingFont(_cfg.ReplaceLatin, _cfg.LatinFontPath);
        bool missingHotbar   = IsMissingFont(_cfg.ReplaceHotbarMiedingerMid, _cfg.HotbarFontPath);
        bool missingCooldown = IsMissingFont(_cfg.ReplaceCooldownTrumpGothic, _cfg.CooldownFontPath);
        bool missingCurrency = IsMissingFont(_cfg.ReplaceCurrencyMeidinger, _cfg.CurrencyFontPath);
        bool missingCombat   = IsMissingFont(_cfg.ReplaceCombatJupiter, _cfg.CombatFontPath);

        bool chnDirty = !chnExists ||
                        !string.Equals(_cfg.LastBuiltChnAxisSignature, _cfg.ComputeChnAxisSignature(), StringComparison.Ordinal);
        bool stdDirty = !fullModExists ||
                        !string.Equals(_cfg.LastBuiltStdFontsSignature, _cfg.ComputeStdFontsSignature(), StringComparison.Ordinal);

        bool useFastBuild = !chnDirty && stdDirty && chnExists;
        bool needsAutoCalibrate = chnDirty && _cfg.ReplaceLatin && !_cfg.ManualTypographyOverride;

        return new BuildPlan(
            chnExists, fullModExists, msdfExeFound, needsExe,
            missingCjk, missingLatin, missingHotbar, missingCooldown, missingCurrency, missingCombat,
            chnDirty, stdDirty, useFastBuild, needsAutoCalibrate);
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
                _cfg.ReplaceCjk = true;
                break;
            case FontSlotLatin:
                if (!string.Equals(_cfg.LatinFontPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    _cfg.LatinFontPath = path;
                    _cfg.ManualTypographyOverride = false;
                }
                _cfg.ReplaceLatin = true;
                break;
            case FontSlotHotbar:
                _cfg.HotbarFontPath = path;
                _cfg.ReplaceHotbarMiedingerMid = true;
                break;
            case FontSlotCooldown:
                _cfg.CooldownFontPath = path;
                _cfg.ReplaceCooldownTrumpGothic = true;
                break;
            case FontSlotCurrency:
                _cfg.CurrencyFontPath = path;
                _cfg.ReplaceCurrencyMeidinger = true;
                break;
            case FontSlotCombat:
                _cfg.CombatFontPath = path;
                _cfg.ReplaceCombatJupiter = true;
                break;
            case FontSlotMsdfExe:
                _cfg.MsdfAtlasGenPath = path;
                _cfg.Sanitize();
                RefreshModAndToolStatus(force: true);
                SaveConfig(_cfg);
                SetNotice($"已指定生成工具：{Path.GetFileName(path)}", false);
                return;
        }
        _cfg.Sanitize();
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
                    try
                    {
                        string? dir = Path.GetDirectoryName(currentPath);
                        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                            dlg.InitialDirectory = dir;
                    }
                    catch { }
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
            _conflicts = PenumbraBridge.ScanFontConflicts(_cfg.ModFolderName);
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

        ImGui.TextColored(dim, "每项字体均可独立选择「替换」为自定义字体，或「保留原版」（保持原版造型并高清矢量化）。");
        ImGui.Spacing();

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("字体设置（统一打包至单个主字库 Mod）");
        ImGui.SameLine();
        if (ImGui.SmallButton("刷新系统字体"))
        {
            _fonts = SystemFontScanner.ScanInstalledFonts();
            _conflicts = PenumbraBridge.ScanFontConflicts(_cfg.ModFolderName);
            _preview?.ClearCustomCache();
            RefreshModAndToolStatus(force: true);
            SetNotice($"已扫描 {_fonts.Count} 个系统字体。", false);
        }

        ImGui.Spacing();

        bool changed = false;
        var style = ImGui.GetStyle();
        float fontSize = ImGui.GetFontSize();
        float padX = style.FramePadding.X;
        float repBtnW = ImGui.CalcTextSize("替换").X + padX * 2.4f;
        float vanBtnW = ImGui.CalcTextSize("保留原版").X + padX * 2.4f;
        float browseBtnW = ImGui.CalcTextSize("浏览…").X + padX * 2.4f;
        float sliderW = fontSize * 14f;

        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(style.CellPadding.X + 2f, style.CellPadding.Y + 2f));
        if (ImGui.BeginTable("##FontCategoryTable", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoSavedSettings))
        {
            ImGui.TableSetupColumn("FontLabel", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("FontMode", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("FontPicker", ImGuiTableColumnFlags.WidthStretch);

            bool repCjk = _cfg.ReplaceCjk;
            string cjkPath = _cfg.CjkFontPath;
            if (DrawFontCategoryRow("中文字体", FontSlotCjk, ref repCjk, ref cjkPath, plan.MissingCjk,
                    repBtnW, vanBtnW, browseBtnW, fontSize, style.ItemSpacing.X, red, dim,
                    "用于对话、任务、聊天与头顶名牌等中文正文。"))
            {
                _cfg.ReplaceCjk = repCjk;
                _cfg.CjkFontPath = cjkPath;
                _cfg.ManualTypographyOverride = false;
                changed = true;
            }

            bool repLat = _cfg.ReplaceLatin;
            string latPath = _cfg.LatinFontPath;
            if (DrawFontCategoryRow("西文与常规数字", FontSlotLatin, ref repLat, ref latPath, plan.MissingLatin,
                    repBtnW, vanBtnW, browseBtnW, fontSize, style.ItemSpacing.X, red, dim,
                    "用于聊天、说明与属性面板中的英文字母、普通数字与半角符号。"))
            {
                _cfg.ReplaceLatin = repLat;
                _cfg.LatinFontPath = latPath;
                _cfg.ManualTypographyOverride = false;
                changed = true;
            }

            bool repHotbar = _cfg.ReplaceHotbarMiedingerMid;
            string hotbarPath = _cfg.HotbarFontPath;
            if (DrawFontCategoryRow("快捷栏与小号数字", FontSlotHotbar, ref repHotbar, ref hotbarPath, plan.MissingHotbar,
                    repBtnW, vanBtnW, browseBtnW, fontSize, style.ItemSpacing.X, red, dim,
                    "用于快捷栏键位、技能蓝耗、充能层数、物品数量与等级小字。"))
            {
                _cfg.ReplaceHotbarMiedingerMid = repHotbar;
                _cfg.HotbarFontPath = hotbarPath;
                changed = true;
            }

            bool repCd = _cfg.ReplaceCooldownTrumpGothic;
            string cdPath = _cfg.CooldownFontPath;
            if (DrawFontCategoryRow("技能冷却与倒计时", FontSlotCooldown, ref repCd, ref cdPath, plan.MissingCooldown,
                    repBtnW, vanBtnW, browseBtnW, fontSize, style.ItemSpacing.X, red, dim,
                    "用于技能图标上的冷却秒数、开场倒计时与副本标题大字。"))
            {
                _cfg.ReplaceCooldownTrumpGothic = repCd;
                _cfg.CooldownFontPath = cdPath;
                changed = true;
            }

            bool repCur = _cfg.ReplaceCurrencyMeidinger;
            string curPath = _cfg.CurrencyFontPath;
            if (DrawFontCategoryRow("金币与状态数字", FontSlotCurrency, ref repCur, ref curPath, plan.MissingCurrency,
                    repBtnW, vanBtnW, browseBtnW, fontSize, style.ItemSpacing.X, red, dim,
                    "用于金币货币与部分界面状态栏数字。"))
            {
                _cfg.ReplaceCurrencyMeidinger = repCur;
                _cfg.CurrencyFontPath = curPath;
                changed = true;
            }

            bool repCombat = _cfg.ReplaceCombatJupiter;
            string combatPath = _cfg.CombatFontPath;
            if (DrawFontCategoryRow("战斗伤害与标题", FontSlotCombat, ref repCombat, ref combatPath, plan.MissingCombat,
                    repBtnW, vanBtnW, browseBtnW, fontSize, style.ItemSpacing.X, red, dim,
                    "用于战斗伤害飘字、暴击大数字与区域/章节艺术标题（全字号统一生效）。"))
            {
                _cfg.ReplaceCombatJupiter = repCombat;
                _cfg.CombatFontPath = combatPath;
                changed = true;
            }

            ImGui.EndTable();
        }
        ImGui.PopStyleVar();

        if (changed)
        {
            _cfg.Sanitize();
            SaveConfig(_cfg);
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

            if (!_cfg.ReplaceLatin)
            {
                ImGui.TextColored(dim, "（西文当前为「保留原版」，将直接使用游戏原生排版位置）");
            }
            else
            {
                ImGui.TextColored(dim, _cfg.ManualTypographyOverride
                    ? "当前排版：已手动微调（生成字库时将保留您的自定义偏移）"
                    : "当前排版：自动校准（更换字体后生成时会自动匹配中英基线）");
            }

            ImGui.BeginDisabled(!_cfg.ReplaceLatin);

            float fLatSz = (float)_cfg.LatinSize;
            ImGui.SetNextItemWidth(sliderW);
            if (ImGui.SliderFloat("西文字号", ref fLatSz, 42.0f, 58.0f, "%.1f pt"))
            {
                _cfg.LatinSize = fLatSz;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("相对于中文 48pt 字库的西文/数字大小。");

            float fLatY = (float)_cfg.LatinYOffset;
            ImGui.SetNextItemWidth(sliderW);
            if (ImGui.SliderFloat("西文上下偏移", ref fLatY, -5.0f, 5.0f, "%+.1f px"))
            {
                _cfg.LatinYOffset = fLatY;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("微调西文字母与数字的上下基线位置。");

            float fBrkY = (float)_cfg.BracketYOffset;
            ImGui.SetNextItemWidth(sliderW);
            if (ImGui.SliderFloat("括号上下偏移", ref fBrkY, -5.0f, 5.0f, "%+.1f px"))
            {
                _cfg.BracketYOffset = fBrkY;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("微调半角括号 () [] {} 的上下位置。");

            float fColY = (float)_cfg.ColonYOffset;
            ImGui.SetNextItemWidth(sliderW);
            if (ImGui.SliderFloat("冒号上下偏移", ref fColY, -6.0f, 3.0f, "%+.1f px"))
            {
                _cfg.ColonYOffset = fColY;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("微调半角冒号 : 的上下居中位置。");

            ImGui.EndDisabled();

            int vPad = _cfg.VanillaLeftPad;
            ImGui.SetNextItemWidth(sliderW);
            if (ImGui.SliderInt("原版符号左间距", ref vPad, 0, 8, "%d px"))
            {
                _cfg.VanillaLeftPad = vPad;
                _cfg.ManualTypographyOverride = true;
                advChanged = true;
            }
            DrawTooltip("调整保留原版符号的左侧边距。");

            if (advChanged)
            {
                _cfg.Sanitize();
                SaveConfig(_cfg);
            }

            bool disableCal = busy || !_cfg.ReplaceLatin || !plan.MsdfExeFound;
            if (disableCal) ImGui.BeginDisabled();
            if (ImGui.SmallButton("立即自动校准基线"))
            {
                var calCfg = _cfg.Clone();
                var ct = ResetBuildCts();
                _ = Task.Run(async () =>
                {
                    var (ok, msg) = await _builder.CalibrateOpticalAlignmentAsync(calCfg, ct);
                    await DService.Instance().Framework.RunOnFrameworkThread(() =>
                    {
                        if (ok)
                        {
                            _cfg.LatinSize                = calCfg.LatinSize;
                            _cfg.LatinYOffset             = calCfg.LatinYOffset;
                            _cfg.BracketYOffset           = calCfg.BracketYOffset;
                            _cfg.ColonYOffset             = calCfg.ColonYOffset;
                            _cfg.VanillaLeftPad           = calCfg.VanillaLeftPad;
                            _cfg.ManualTypographyOverride = false;
                            _cfg.Sanitize();
                            SaveConfig(_cfg);
                        }
                        SetNotice(msg, !ok);
                    });
                });
            }
            DrawTooltip("立即测算西文字号与垂直偏移，并恢复自动校准模式。");
            if (disableCal) ImGui.EndDisabled();

            ImGui.SameLine();
            if (ImGui.SmallButton("恢复默认排版"))
            {
                _cfg.LatinSize                = 50.0;
                _cfg.LatinYOffset             = 0.8;
                _cfg.BracketYOffset           = -0.5;
                _cfg.ColonYOffset             = -2.5;
                _cfg.VanillaLeftPad           = 2;
                _cfg.ManualTypographyOverride = false;
                SaveConfig(_cfg);
                SetNotice("已恢复默认排版设置。", false);
            }

            bool disableForce = busy || plan.HasMissingTool || plan.HasMissingFiles;
            if (disableForce) ImGui.BeginDisabled();
            ImGui.SameLine();
            if (ImGui.SmallButton("强制完整重建"))
                StartSmartBuild(forceFull: true, plan);
            DrawTooltip("忽略增量判断，强制重新生成全部 6 项字体与图标。");
            if (disableForce) ImGui.EndDisabled();

            ImGui.Unindent(8f);
        }

        ImGui.Separator();

        if (plan.HasMissingTool)
        {
            ImGui.TextColored(red, "未检测到生成工具 msdf-atlas-gen.exe，请确保它与模块 DLL 在同一文件夹，或手动指定。");
            ImGui.SameLine();
            if (ImGui.SmallButton("浏览选择工具…"))
                OpenFontFileDialog(FontSlotMsdfExe, _cfg.MsdfAtlasGenPath);
        }

        string planSummary;
        Vector4 planColor;
        if (plan.HasMissingTool)
        {
            planSummary = "缺少生成工具 msdf-atlas-gen.exe，暂无法生成自定义字体（全部选择「保留原版」可无需此工具）。";
            planColor = red;
        }
        else if (plan.HasMissingFiles)
        {
            planSummary = "请先补全上方标红的缺失字体文件，或将其切换为「保留原版」。";
            planColor = red;
        }
        else if (plan.UseFastBuild)
        {
            planSummary = "仅界面/战斗扩展字体已变更：点击后将自动快速更新（约 5 秒），并自动停用旧版独立战斗数字 Mod。";
            planColor = yellow;
        }
        else if (plan.ChnDirty)
        {
            planSummary = plan.NeedsMsdfExe
                ? (plan.NeedsAutoCalibrate
                    ? "点击后将自动校准基线并生成统一字库（约 25 秒），完成后重启游戏生效。"
                    : "点击后将生成统一字库（约 25 秒），完成后重启游戏生效。")
                : "当前全部字体为「保留原版」高清矢量化，点击后无需外部工具即可生成。";
            planColor = yellow;
        }
        else
        {
            planSummary = "当前字库已与配置一致；如需重新生成可直接点击下方按钮。";
            planColor = green;
        }
        ImGui.TextColored(planColor, planSummary);

        bool disablePrimary = busy || plan.HasMissingFiles || plan.HasMissingTool;
        if (disablePrimary) ImGui.BeginDisabled();
        int pushed = BeginAccentButton(!disablePrimary && plan.HasAnyDirty);
        float primaryBtnW = Math.Max(ImGui.CalcTextSize("生成并应用字库").X + padX * 4f, fontSize * 10f);
        if (ImGui.Button("生成并应用字库", new Vector2(primaryBtnW, ImGui.GetFrameHeight() * 1.25f)))
            StartSmartBuild(forceFull: false, plan);
        EndAccentButton(pushed);
        DrawTooltip("全自动完成校准、统一打包至主字库 Mod、停用旧版独立战斗数字 Mod 并注册到 Penumbra。");
        if (disablePrimary) ImGui.EndDisabled();

        if (busy || (_builder.Progress > 0f && _builder.Progress < 1f))
        {
            ImGui.Spacing();
            ImGui.ProgressBar(_builder.Progress, new Vector2(fontSize * 20f, ImGui.GetFrameHeight()), $"{(int)(_builder.Progress * 100)}%");
            if (busy)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("取消"))
                    _buildCts?.Cancel();
            }
            ImGui.TextColored(yellow, _builder.StatusText);
        }
    }

    private bool DrawFontCategoryRow(
        string label, int slot, ref bool replaceMode, ref string fontPath, bool isMissing,
        float repBtnW, float vanBtnW, float browseBtnW, float fontSize, float itemSpacingX,
        Vector4 red, Vector4 dim, string tooltip)
    {
        bool changed = false;
        ImGui.TableNextRow();

        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        DrawFontCompareTooltip(slot, replaceMode, fontPath, tooltip, dim);

        ImGui.TableSetColumnIndex(1);
        int pRep = BeginModeToggleButton(replaceMode);
        if (ImGui.Button($"替换##rep_{slot}", new Vector2(repBtnW, 0f)))
        {
            if (!replaceMode) { replaceMode = true; changed = true; }
        }
        EndAccentButton(pRep);

        ImGui.SameLine(0f, 4f);
        int pVan = BeginModeToggleButton(!replaceMode);
        if (ImGui.Button($"保留原版##van_{slot}", new Vector2(vanBtnW, 0f)))
        {
            if (replaceMode) { replaceMode = false; changed = true; }
        }
        EndAccentButton(pVan);

        ImGui.TableSetColumnIndex(2);
        float prevH = ImGui.GetFrameHeight() * 1.15f;
        float prevW = prevH * ((float)FontPreviewService.PREVIEW_W / FontPreviewService.PREVIEW_H);
        if (replaceMode)
        {
            float avail = ImGui.GetContentRegionAvail().X;
            bool sameLinePreview = avail >= fontSize * 10f + browseBtnW + prevW + itemSpacingX * 2f;
            float comboW = sameLinePreview
                ? Math.Clamp(avail - browseBtnW - prevW - itemSpacingX * 2f, fontSize * 10f, fontSize * 20f)
                : Math.Clamp(avail - browseBtnW - itemSpacingX, fontSize * 10f, fontSize * 22f);

            if (DrawCompactFontPicker(slot, ref fontPath, ref _searchBufs[slot], comboW, browseBtnW, fontSize, tooltip))
                changed = true;

            var customWrap = isMissing ? null : _preview?.GetCustomPreview(slot, fontPath);
            if (sameLinePreview)
                ImGui.SameLine(0f, itemSpacingX);
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(dim, "预览");
                ImGui.SameLine(0f, 6f);
            }

            if (customWrap != null)
            {
                ImGui.Image(customWrap.Handle, new Vector2(prevW, prevH));
                DrawFontCompareTooltip(slot, replaceMode, fontPath, tooltip, dim);
            }
            else if (!isMissing)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(dim, "（无法预览此字体）");
            }

            if (isMissing)
                ImGui.TextColored(red, "未找到所选字体文件，请重新选择或切换为「保留原版」。");
        }
        else
        {
            var vanWrap = _preview?.GetVanillaPreview(slot);
            if (vanWrap != null)
            {
                ImGui.Image(vanWrap.Handle, new Vector2(prevW, prevH));
                DrawFontCompareTooltip(slot, replaceMode, fontPath, tooltip, dim);
                ImGui.SameLine(0f, 6f);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(dim, "游戏原版");
            }
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(dim, "保留原版造型（高清矢量化）");
            }
        }

        return changed;
    }

    private void DrawFontCompareTooltip(int slot, bool replaceMode, string fontPath, string desc, Vector4 dim)
    {
        if (!ImGui.IsItemHovered()) return;
        float bigH = ImGui.GetFrameHeight() * 1.65f;
        float bigW = bigH * ((float)FontPreviewService.PREVIEW_W / FontPreviewService.PREVIEW_H);
        var bigSz = new Vector2(bigW, bigH);

        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(Math.Max(bigW + 16f, ImGui.GetFontSize() * 21f));
        ImGui.TextUnformatted(desc);
        ImGui.Spacing();

        var vanWrap = _preview?.GetVanillaPreview(slot);
        if (vanWrap != null)
        {
            ImGui.TextColored(dim, "游戏原版样式：");
            ImGui.Image(vanWrap.Handle, bigSz);
        }

        if (replaceMode && !string.IsNullOrWhiteSpace(fontPath) && File.Exists(fontPath))
        {
            var customWrap = _preview?.GetCustomPreview(slot, fontPath);
            if (customWrap != null)
            {
                if (vanWrap != null) ImGui.Spacing();
                ImGui.TextColored(dim, $"当前替换：{Path.GetFileName(fontPath)}");
                ImGui.Image(customWrap.Handle, bigSz);
            }
        }

        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private bool DrawCompactFontPicker(
        int slot, ref string currentPath, ref string searchBuf,
        float comboWidth, float browseBtnW, float fontSize, string tooltip)
    {
        bool changed = false;
        string cur = currentPath ?? string.Empty;
        string preview = string.IsNullOrWhiteSpace(cur)
            ? "(未选择)"
            : (_fonts.FirstOrDefault(f => f.FilePath.Equals(cur, StringComparison.OrdinalIgnoreCase))?.DisplayName
               ?? Path.GetFileName(cur));

        ImGui.SetNextItemWidth(comboWidth);
        if (ImGui.BeginCombo($"##font_{slot}", preview))
        {
            ImGui.SetNextItemWidth(Math.Max(fontSize * 13f, comboWidth - 8f));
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

        ImGui.SameLine(0f, 4f);
        if (ImGui.Button($"浏览…##browse_{slot}", new Vector2(browseBtnW, 0f)))
            OpenFontFileDialog(slot, cur);
        DrawTooltip("从电脑任意文件夹选择本地字体文件（.ttf / .otf / .ttc）。");

        return changed;
    }

    private void StartSmartBuild(bool forceFull, BuildPlan plan)
    {
        if (plan.HasMissingTool)
        {
            SetNotice("未找到 msdf-atlas-gen.exe，请先指定工具路径。", true);
            return;
        }
        if (plan.HasMissingFiles)
        {
            SetNotice("所选字体文件不存在，请重新选择或切换为「保留原版」。", true);
            return;
        }

        _cfg.Sanitize();
        SaveConfig(_cfg);
        var buildCfg = _cfg.Clone();
        string reqStdSig = buildCfg.ComputeStdFontsSignature();
        string reqShdSig = buildCfg.ComputeShaderSignature();

        var ct = ResetBuildCts();
        bool skipChn = !forceFull && plan.UseFastBuild;
        bool shouldCalibrate = !skipChn && buildCfg.ReplaceLatin && !buildCfg.ManualTypographyOverride && (forceFull || plan.ChnDirty);

        _ = Task.Run(async () =>
        {
            bool calSucceeded = false;
            string calWarn = string.Empty;
            if (shouldCalibrate)
            {
                var (calOk, calMsg) = await _builder!.CalibrateOpticalAlignmentAsync(buildCfg, ct);
                if (ct.IsCancellationRequested)
                {
                    await DService.Instance().Framework.RunOnFrameworkThread(() => SetNotice("已取消构建", true));
                    return;
                }
                if (calOk)
                {
                    calSucceeded = true;
                }
                else
                {
                    calWarn = calMsg;
                    DLog.Warning($"[MtsdfVectorFont] Auto-calibrate skipped (continuing build with defaults): {calMsg}");
                }
            }

            string effectiveChnSig = buildCfg.ComputeChnAxisSignature();
            var (ok, builtChn, msg) = await _builder!.BuildAndDeployAsync(buildCfg, autoRegisterPenumbra: true, skipChnAxis: skipChn, ct);

            await DService.Instance().Framework.RunOnFrameworkThread(() =>
            {
                if (calSucceeded && !_cfg.ManualTypographyOverride)
                {
                    _cfg.LatinSize      = buildCfg.LatinSize;
                    _cfg.LatinYOffset   = buildCfg.LatinYOffset;
                    _cfg.BracketYOffset = buildCfg.BracketYOffset;
                    _cfg.ColonYOffset   = buildCfg.ColonYOffset;
                    _cfg.VanillaLeftPad = buildCfg.VanillaLeftPad;
                }

                if (ok)
                {
                    if (builtChn)
                        _cfg.LastBuiltChnAxisSignature = effectiveChnSig;
                    _cfg.LastBuiltStdFontsSignature = reqStdSig;
                    if (buildCfg.IncludeShcdInMod)
                        _cfg.LastExportedShaderSignature = reqShdSig;
                    _cfg.Sanitize();
                    SaveConfig(_cfg);
                    RefreshModAndToolStatus(force: true);
                }

                _conflicts = PenumbraBridge.ScanFontConflicts(_cfg.ModFolderName);
                string finalNotice = ok && !string.IsNullOrEmpty(calWarn) ? $"{msg}\n（提示：{calWarn}）" : msg;
                SetNotice(finalNotice, !ok);
            });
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
            _cfg.OutlinePx     = 1.35f;
            _cfg.OledContrast  = 0.26f;
            _cfg.SmallBoost    = 0.65f;
            MarkShaderDirty();
        }
        DrawTooltip("重置全部实时渲染参数到推荐默认值。");

        ImGui.Spacing();

        float sliderW = ImGui.GetFontSize() * 14f;
        ImGui.SetNextItemWidth(sliderW);
        float weightStep = (0.500f - _cfg.EdgeThreshold) * 1000f;
        if (ImGui.SliderFloat("笔画粗细", ref weightStep, -60f, 80f, "%+.0f"))
        {
            _cfg.EdgeThreshold = Math.Clamp(0.500f - weightStep / 1000f, 0.420f, 0.560f);
            MarkShaderDirty();
        }
        DrawTooltip("调整字体笔画粗细，向右拖动加粗，向左拖动变细。");

        ImGui.SetNextItemWidth(sliderW);
        float outPx = _cfg.OutlinePx;
        if (ImGui.SliderFloat("描边厚度", ref outPx, 0.00f, 3.00f, "%.2f px"))
        {
            _cfg.OutlinePx = outPx;
            MarkShaderDirty();
        }
        DrawTooltip("调整文字外描边、柔和光晕与同图集界面图标的描边厚度（0.00 可关闭描边）。");

        ImGui.SetNextItemWidth(sliderW);
        float contrastPct = _cfg.OledContrast * 100f;
        if (ImGui.SliderFloat("明暗对比", ref contrastPct, 0f, 55f, "%.0f%%"))
        {
            _cfg.OledContrast = Math.Clamp(contrastPct / 100f, 0.00f, 0.55f);
            MarkShaderDirty();
        }
        DrawTooltip("按前景色明暗双向补偿对比度：浅字提亮防发虚，深字收紧防粘连。");

        ImGui.SetNextItemWidth(sliderW);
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
        DrawTooltip("使快捷栏字母、组合键与数字保持统一的字体风格，切换立即生效。");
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

    private static int BeginModeToggleButton(bool active)
    {
        if (active)
        {
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.18f, 0.50f, 0.82f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.24f, 0.58f, 0.90f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.14f, 0.42f, 0.70f, 1.00f));
            ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(1.00f, 1.00f, 1.00f, 1.00f));
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.20f, 0.23f, 0.28f, 0.55f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.28f, 0.32f, 0.38f, 0.80f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.16f, 0.19f, 0.24f, 0.85f));
            ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(0.72f, 0.76f, 0.82f, 0.90f));
        }
        return 4;
    }

    private static int BeginAccentButton(bool highlighted)
    {
        if (!highlighted) return 0;
        ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.18f, 0.50f, 0.80f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.24f, 0.58f, 0.90f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(0.14f, 0.42f, 0.70f, 1.00f));
        ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(1.00f, 1.00f, 1.00f, 1.00f));
        return 4;
    }

    private static void EndAccentButton(int pushed)
    {
        if (pushed > 0) ImGui.PopStyleColor(pushed);
    }

    private static void DrawTooltip(string text)
    {
        if (!ImGui.IsItemHovered()) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 21f);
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
