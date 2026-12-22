using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FfxivMtsdfShared;
using OmenTools;
using OmenTools.Dalamud;

namespace DailyRoutines.ModulesLocal;

internal sealed class AtlasBuilderService
{
    private const int ATLAS_SIZE        = 4096;
    private const int COMBAT_ATLAS_SIZE = 2048;
    private const int COMBAT_PAGE_INDEX = 1; // font2.tex & font_lobby2.tex (CN tc=3 & Lobby tc=2 safe; Main Mod uses font1.tex page 0 ONLY!)

    public bool   IsBusy     { get; private set; }
    public float  Progress   { get; private set; }
    public string StatusText { get; private set; } = "就绪";

    /// <summary>
    /// Multi-tier msdf-atlas-gen.exe locator that works cleanly even when DailyRoutines loads this DLL
    /// via AssemblyLoadContext.LoadFromStream (where Assembly.Location is empty!).
    /// </summary>
    public static (string? ExePath, List<string> Searched) LocateMsdfAtlasGen(MtsdfConfig? cfg = null, string? moduleConfigDir = null)
    {
        var searched = new List<string>();
        var candidateDirs = new List<string>();

        void AddDir(string? d)
        {
            if (string.IsNullOrWhiteSpace(d)) return;
            try
            {
                string full = Path.GetFullPath(d.Trim());
                if (!candidateDirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                    candidateDirs.Add(full);
            }
            catch { }
        }

        // Tier 1: User explicit override in config (accepts either direct .exe path or folder containing it)
        if (!string.IsNullOrWhiteSpace(cfg?.MsdfAtlasGenPath))
        {
            string raw = cfg.MsdfAtlasGenPath.Trim().Trim('"');
            if (File.Exists(raw) && raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return (raw, searched);
            if (Directory.Exists(raw))
                AddDir(raw);
            else
                searched.Add(raw);
        }

        // Tier 2: Read DailyRoutines.json ModuleLocal entries (finds the exact folder where MtsdfVectorFont.dll sits!)
        var drJsonPaths = new List<string>();
        string? cfgRoot = PenumbraBridge.GetPluginConfigsDir();
        if (cfgRoot != null) drJsonPaths.Add(Path.Combine(cfgRoot, "DailyRoutines.json"));
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        drJsonPaths.Add(Path.Combine(appData, "XIVLauncherCN", "pluginConfigs", "DailyRoutines.json"));
        drJsonPaths.Add(Path.Combine(appData, "XIVLauncher",   "pluginConfigs", "DailyRoutines.json"));

        var selfDllDirs  = new List<string>();
        var otherDllDirs = new List<string>();
        foreach (var jp in drJsonPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(jp)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jp));
                if (!doc.RootElement.TryGetProperty("ModuleLocal", out var ml)) continue;
                var items = ml.ValueKind == JsonValueKind.Array ? ml :
                            (ml.ValueKind == JsonValueKind.Object && ml.TryGetProperty("$values", out var vals) ? vals : default);
                if (items.ValueKind != JsonValueKind.Array) continue;

                foreach (var entry in items.EnumerateArray())
                {
                    string? itemPath = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("Item1", out var i1)
                        ? i1.GetString() : (entry.ValueKind == JsonValueKind.String ? entry.GetString() : null);
                    if (string.IsNullOrWhiteSpace(itemPath)) continue;
                    string? dir = Directory.Exists(itemPath) ? itemPath : Path.GetDirectoryName(itemPath);
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    if (itemPath.Contains("MtsdfVectorFont", StringComparison.OrdinalIgnoreCase))
                        selfDllDirs.Add(dir);
                    else
                        otherDllDirs.Add(dir);
                }
            }
            catch (Exception ex)
            {
                DLog.Warning($"[MtsdfVectorFont] Parse {jp} ModuleLocal failed: {ex.Message}");
            }
        }
        foreach (var d in selfDllDirs)  AddDir(d);
        foreach (var d in otherDllDirs) AddDir(d);

        // Tier 3: Module / Plugin config directories & DailyRoutines ModulesLocal folder
        AddDir(moduleConfigDir);
        try { AddDir(DService.Instance().PI.GetPluginConfigDirectory()); } catch { }
        if (cfgRoot != null)
        {
            AddDir(Path.Combine(cfgRoot, "DailyRoutines", "ModulesLocal"));
            AddDir(Path.Combine(cfgRoot, "DailyRoutines"));
        }

        // Tier 4: Assembly location (if not LoadFromStream), AppContext.BaseDirectory, ProcessPath dir
        try
        {
            string loc = Assembly.GetExecutingAssembly().Location;
            if (!string.IsNullOrWhiteSpace(loc)) AddDir(Path.GetDirectoryName(loc));
        }
        catch { }
        AddDir(AppContext.BaseDirectory);
        try
        {
            string? proc = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(proc)) AddDir(Path.GetDirectoryName(proc));
        }
        catch { }

        foreach (var dir in candidateDirs)
        {
            foreach (var sub in new[] { "msdf-atlas-gen.exe", Path.Combine("tools", "msdf-atlas-gen.exe") })
            {
                string full = Path.Combine(dir, sub);
                searched.Add(full);
                if (File.Exists(full))
                    return (full, searched);
            }
        }
        return (null, searched);
    }

    public async Task<(bool Ok, string Summary)> CalibrateOpticalAlignmentAsync(MtsdfConfig cfg, CancellationToken ct = default)
    {
        if (IsBusy) return (false, "当前有任务正在运行");
        var (exe, searched) = LocateMsdfAtlasGen(cfg);
        if (exe == null)
        {
            DLog.Warning($"[MtsdfVectorFont] msdf-atlas-gen.exe not found. Searched: {string.Join(" ; ", searched)}");
            return (false, "未找到 msdf-atlas-gen.exe（请放在模块 DLL 同目录下或在界面中手动指定）");
        }
        if (!File.Exists(cfg.CjkFontPath))   return (false, "中文字体文件不存在");
        if (!File.Exists(cfg.LatinFontPath)) return (false, "西文与数字字体文件不存在");

        IsBusy = true;
        Progress = 0.1f;
        StatusText = "正在自动校准中英基线...";
        try
        {
            return await Task.Run(() =>
            {
                string tmp = Path.Combine(Path.GetTempPath(), "mtsdf_cal_" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(tmp);
                try
                {
                    int pxr = (int)Math.Round(cfg.PxRange);
                    var cjkGlyphs = GenerateBatch(exe, tmp, cfg.CjkFontPath,   [0x56FD, 0x6C38, 0x6548, 0x65F6], cfg.CjkSize, pxr, 1, "cal_cjk", ct: ct);
                    var latGlyphs = GenerateBatch(exe, tmp, cfg.LatinFontPath, [0x30, 0x31, 0x38, 0x41, 0x5B, 0x5D, 0x3A], cfg.CjkSize, pxr, 1, "cal_lat", ct: ct);

                    if (cjkGlyphs.Count == 0 || latGlyphs.Count == 0)
                        return (false, "样字探测失败，请检查所选字体是否包含中文/西文字形");

                    var cjkSpans = cjkGlyphs.Values.Select(MeasureInkSpan).Where(s => s.H > 5).ToList();
                    var digSpans = new[] { 0x30, 0x31, 0x38 }.Where(latGlyphs.ContainsKey).Select(c => MeasureInkSpan(latGlyphs[c])).Where(s => s.H > 5).ToList();
                    if (cjkSpans.Count == 0 || digSpans.Count == 0)
                        return (false, "无法测量字形墨迹范围");

                    double cjkH   = cjkSpans.Average(s => s.H);
                    double cjkCtr = cjkSpans.Average(s => (s.Top + s.Bot) * 0.5);
                    double digH   = digSpans.Average(s => s.H);

                    double targetDigH = cjkH * 0.855;
                    double rawLatSize = Math.Clamp(Math.Round(cfg.CjkSize * (targetDigH / digH), 1), cfg.CjkSize * 0.88, cfg.CjkSize * 1.22);
                    double newLatSize = OpenTypeTypography.OptimizeAdvanceSize(cfg.LatinFontPath, rawLatSize, cfg.CjkSize);
                    double effectiveShiftX = cfg.PxRange * 0.5 + (cfg.OriginShiftX - 6.0);
                    int autoVanPad = Math.Clamp((int)Math.Round(effectiveShiftX - 4.0), 0, 8);

                    var latScaled = GenerateBatch(exe, tmp, cfg.LatinFontPath, [0x30, 0x38, 0x5B, 0x5D, 0x3A], newLatSize, pxr, 1, "cal_lat2", ct: ct);
                    var dig2 = new[] { 0x30, 0x38 }.Where(latScaled.ContainsKey).Select(c => MeasureInkSpan(latScaled[c])).ToList();
                    double digCtr2 = dig2.Count > 0 ? dig2.Average(s => (s.Top + s.Bot) * 0.5) : cjkCtr;
                    double newLatY = Math.Clamp(Math.Round(cjkCtr - digCtr2, 1), -6.0, 6.0);

                    double newBrkY = cfg.BracketYOffset;
                    if (latScaled.TryGetValue(0x5B, out var brkG))
                    {
                        var bs = MeasureInkSpan(brkG);
                        newBrkY = Math.Clamp(Math.Round(cjkCtr - (bs.Top + bs.Bot) * 0.5, 1), -6.0, 6.0);
                    }
                    double newColY = cfg.ColonYOffset;
                    if (latScaled.TryGetValue(0x3A, out var colG))
                    {
                        var cs = MeasureInkSpan(colG);
                        newColY = Math.Clamp(Math.Round(cjkCtr - (cs.Top + cs.Bot) * 0.5, 1), -8.0, 4.0);
                    }

                    cfg.LatinSize      = newLatSize;
                    cfg.LatinYOffset   = newLatY;
                    cfg.BracketYOffset = newBrkY;
                    cfg.ColonYOffset   = newColY;
                    cfg.VanillaLeftPad = autoVanPad;

                    string msg = $"基线校准完成：西文 {newLatSize:F1}pt · 偏移 Y {newLatY:+0.0;-0.0}px · 括号 {newBrkY:+0.0;-0.0}px · 冒号 {newColY:+0.0;-0.0}px";
                    StatusText = msg;
                    return (true, msg);
                }
                finally
                {
                    try { Directory.Delete(tmp, true); } catch { }
                }
            }, ct);
        }
        catch (OperationCanceledException)
        {
            Progress = 0f;
            StatusText = "已取消校准";
            return (false, "已取消校准");
        }
        finally
        {
            IsBusy = false;
            if (Progress > 0f) Progress = 1.0f;
        }
    }

    private static (double Top, double Bot, double H) MeasureInkSpan(RenderedGlyph g)
    {
        int minY = g.H, maxY = -1;
        for (int y = 0; y < g.H; y++)
        {
            int rowOff = y * g.W * 4;
            for (int x = 0; x < g.W; x++)
            {
                byte r = g.Pixels[rowOff + x * 4 + 0];
                byte gr = g.Pixels[rowOff + x * 4 + 1];
                byte b = g.Pixels[rowOff + x * 4 + 2];
                byte med = (byte)Math.Max(Math.Min(r, gr), Math.Min(Math.Max(r, gr), b));
                if (med >= 123)
                {
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    break;
                }
            }
        }
        if (maxY < minY) return (0, 0, 0);
        return (g.ExactTopPx + minY, g.ExactTopPx + maxY, maxY - minY + 1);
    }

    /// <summary>
    /// Full or Fast (skipChnAxis=true) Unified 4K GPU MTSDF Generator:
    ///   - ChnAXIS 120/140/180/360 (font_chn_*.tex)
    ///   - Non-ChnAXIS pool (font1..2.tex + _lobby): MiedingerMid -> LatinFontPath + Meidinger/TrumpGothic/Jupiter/AXIS native AA-EDT MTSDF
    ///   - Optional Standalone Combat Numbers Mod (font6.tex + _lobby6.tex): Montserrat-SemiBold MTSDF
    /// </summary>
    public async Task<(bool Ok, string Message)> BuildAndDeployAsync(
        MtsdfConfig cfg, bool autoRegisterPenumbra, bool skipChnAxis = false, CancellationToken ct = default)
    {
        if (IsBusy) return (false, "正在构建中，请稍候");
        var (exe, searched) = LocateMsdfAtlasGen(cfg);
        if (exe == null)
        {
            DLog.Warning($"[MtsdfVectorFont] msdf-atlas-gen.exe not found. Searched: {string.Join(" ; ", searched)}");
            return (false, "未找到 msdf-atlas-gen.exe，请确保它与模块 DLL 在同一目录或在面板中手动选择");
        }
        if (!skipChnAxis && !File.Exists(cfg.CjkFontPath)) return (false, $"中文主字体不存在: {cfg.CjkFontPath}");
        if (!File.Exists(cfg.LatinFontPath)) return (false, $"西文/数字副字体不存在: {cfg.LatinFontPath}");
        if (cfg.BuildStandaloneCombatMod && !File.Exists(cfg.CombatFontPath))
            return (false, $"战斗数字字体不存在: {cfg.CombatFontPath}");

        string? modRoot = PenumbraBridge.GetModDirectory();
        if (string.IsNullOrWhiteSpace(modRoot))
            return (false, "未能获取 Penumbra Mod 目录，请先确保已安装并配置好 Penumbra");

        IsBusy = true;
        Progress = 0.02f;
        StatusText = "正在读取游戏基础字库...";

        try
        {
            var dataMgr = DService.Instance().Data;
            var origChnFdtFile = dataMgr.GetFile("common/font/chnaxis_360.fdt");
            bool isChn = origChnFdtFile != null;
            byte[]? origChnFdt = origChnFdtFile?.Data ?? dataMgr.GetFile("common/font/axis_36.fdt")?.Data;
            if (origChnFdt == null)
                return (false, "无法读取游戏基础字体文件");

            // Read vanilla ChnAXIS textures only when rebuilding ChnAXIS
            byte[][] chnVanillaPages = Array.Empty<byte[]>();
            if (!skipChnAxis)
            {
                int maxVanillaTex = isChn ? 20 : 7;
                string texFmt = isChn ? "common/font/font_chn_{0}.tex" : "common/font/font{0}.tex";
                chnVanillaPages = new byte[maxVanillaTex][];
                for (int p = 0; p < maxVanillaTex; p++)
                    chnVanillaPages[p] = dataMgr.GetFile(string.Format(texFmt, p + 1))?.Data ?? Array.Empty<byte>();
            }

            // Read vanilla standard font pool (font1..7.tex + non-ChnAXIS master FDTs) for v2.3.0 extensions
            var stdVanillaPages = new byte[7][];
            for (int p = 0; p < 7; p++)
                stdVanillaPages[p] = dataMgr.GetFile($"common/font/font{p + 1}.tex")?.Data ?? Array.Empty<byte>();

            var vanMasterFdts = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var fn in new[] { "miedingermid_36.fdt", "meidinger_40.fdt", "trumpgothic_68.fdt", "jupiter_46.fdt", "jupiter_90.fdt", "axis_36.fdt" })
            {
                var f = dataMgr.GetFile($"common/font/{fn}");
                if (f != null && f.Data.Length >= 64) vanMasterFdts[fn] = f.Data;
            }

            string modOutDir    = Path.Combine(modRoot, cfg.ModFolderName);
            string combatOutDir = Path.Combine(modRoot, cfg.CombatModFolderName);
            string workDir      = Path.Combine(Path.GetTempPath(), "mtsdf_build_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(Path.Combine(modOutDir, "common", "font"));

            try
            {
                var sw = Stopwatch.StartNew();
                var modFiles = new SortedDictionary<string, string>();
                int chnPagesCnt = 0, vecCnt = 0, vanCnt = 0;

                if (!skipChnAxis)
                {
                    (chnPagesCnt, vecCnt, vanCnt) = await Task.Run(() =>
                        RunChnAxisBuild(exe, workDir, modOutDir, cfg, origChnFdt, chnVanillaPages, isChn, ct), ct);
                }

                // Register ChnAXIS files (newly built or existing)
                string fontOutDir = Path.Combine(modOutDir, "common", "font");
                if (isChn)
                {
                    foreach (var fn in new[] { "chnaxis_120.fdt", "chnaxis_140.fdt", "chnaxis_180.fdt", "chnaxis_360.fdt" })
                        if (File.Exists(Path.Combine(fontOutDir, fn)))
                            modFiles[$"common/font/{fn}"] = $@"common\font\{fn}";
                    var existingChnTex = Directory.GetFiles(fontOutDir, "font_chn_*.tex").OrderBy(p => p).ToList();
                    chnPagesCnt = existingChnTex.Count;
                    foreach (var tp in existingChnTex)
                    {
                        string tn = Path.GetFileName(tp).ToLowerInvariant();
                        modFiles[$"common/font/{tn}"] = $@"common\font\{tn}";
                    }
                }

                // Build non-ChnAXIS full-game MTSDF pool (MiedingerMid hotbar + Meidinger/TrumpGothic/Jupiter/AXIS AA-EDT)
                int stdPagesCnt = 0;
                if (isChn && (cfg.ReplaceHotbarMiedingerMid || cfg.IncludeOtherVanillaFonts))
                {
                    Progress = skipChnAxis ? 0.25f : 0.84f;
                    StatusText = "正在构建快捷栏与扩展字体图集...";
                    stdPagesCnt = await Task.Run(() =>
                        RunStdFontPoolBuild(exe, workDir, modOutDir, cfg, vanMasterFdts, stdVanillaPages, modFiles, ct), ct);
                }

                // Standalone Combat Numbers Mod on dedicated font2.tex
                bool builtCombat = false;
                if (cfg.BuildStandaloneCombatMod && vanMasterFdts.ContainsKey("jupiter_90.fdt") && vanMasterFdts.ContainsKey("jupiter_46.fdt"))
                {
                    Progress = skipChnAxis ? 0.65f : 0.90f;
                    StatusText = "正在生成独立战斗数字 Mod...";
                    await Task.Run(() =>
                        RunStandaloneCombatModBuild(exe, workDir, combatOutDir, cfg, vanMasterFdts, stdVanillaPages, ct), ct);
                    builtCombat = true;
                }

                if (cfg.IncludeShcdInMod)
                {
                    Progress = 0.93f;
                    StatusText = "正在编译并导出着色器文件...";
                    string shDir = Path.Combine(modOutDir, "shader", "sm5", "shcd");
                    Dx11ShaderHotSwap.ExportShcdFiles(cfg, shDir);
                    foreach (var s in new[] { "fontps.shcd", "fontembossps.shcd", "fonthighlightps.shcd", "fontedgeps.shcd", "fontglareps.shcd" })
                        modFiles[$"shader/sm5/shcd/{s}"] = $@"shader\sm5\shcd\{s}";
                    if (cfg.SubpixelFontVertexPositioning)
                    {
                        foreach (var s in new[] { "fontvs.shcd", "fontembossvs.shcd", "fonthighlightvs.shcd", "fontedgevs.shcd", "fontglarevs.shcd" })
                            modFiles[$"shader/sm5/shcd/{s}"] = $@"shader\sm5\shcd\{s}";
                    }
                }

                var meta = new
                {
                    FileVersion = 4,
                    Identifier  = "a7e4f801-4c9b-42d0-9b3e-8d1a4c240001",
                    LastWrite   = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
                    Name        = "FFXIV 4K MTSDF Vector Font (Full Engine: ChnAXIS + Hotbar + Native Vanilla AA-EDT)",
                    Author      = "MtsdfVectorFont DR Module + msdf-atlas-gen",
                    Description = $"Full-game 4K GPU MTSDF ({Path.GetFileNameWithoutExtension(cfg.CjkFontPath)} + {Path.GetFileNameWithoutExtension(cfg.LatinFontPath)}), Chn={chnPagesCnt} pages, Std={stdPagesCnt} pages.",
                    Version     = "3.0.3",
                    ModTags     = new[] { "Ui", "Font", "MTSDF", "4K" },
                    DefaultData = new { Files = modFiles }
                };
                File.WriteAllText(Path.Combine(modOutDir, "meta.json"),
                    JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

                Progress = 0.97f;
                string finalMsg = skipChnAxis
                    ? $"快速更新完成（耗时 {sw.Elapsed.TotalSeconds:F1}s · 扩展图集 {stdPagesCnt} 页{(builtCombat ? " + 战斗数字 Mod" : "")}），重启游戏生效。"
                    : $"构建完成（耗时 {sw.Elapsed.TotalSeconds:F1}s · {vecCnt} 矢量 + {vanCnt} 保留符号 · 中文 {chnPagesCnt} 页 / 扩展 {stdPagesCnt} 页），重启游戏生效。";

                if (autoRegisterPenumbra)
                {
                    StatusText = "正在自动注册并启用至 Penumbra...";
                    string? extraNotice = await DService.Instance().Framework.RunOnFrameworkThread(() =>
                    {
                        var (_, ipcMsg) = PenumbraBridge.RegisterAndEnableMod(cfg.ModFolderName, 50, syncDefaultCollection: cfg.IncludeShcdInMod);
                        string msg = "\n主字库：" + ipcMsg;
                        if (builtCombat)
                        {
                            var (_, cMsg) = PenumbraBridge.RegisterAndEnableMod(cfg.CombatModFolderName, 60, syncDefaultCollection: false);
                            msg += "\n战斗数字：" + cMsg;
                        }
                        return msg;
                    });
                    if (!string.IsNullOrWhiteSpace(extraNotice))
                        finalMsg += extraNotice;
                }

                Progress = 1.0f;
                StatusText = finalMsg;
                return (true, finalMsg);
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            Progress = 0f;
            StatusText = "已取消构建";
            return (false, "已取消构建");
        }
        catch (Exception ex)
        {
            StatusText = $"构建失败: {ex.Message}";
            DLog.Error($"[MtsdfVectorFont] BuildAndDeployAsync failed: {ex}");
            return (false, $"构建失败: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------------
    // Part 1: ChnAXIS Unified 48pt MTSDF Builder
    // ------------------------------------------------------------------------
    private (int PageCount, int VecCount, int VanCount) RunChnAxisBuild(
        string msdfExe, string workDir, string modOutDir, MtsdfConfig cfg,
        byte[] origFdt, byte[][] vanillaPages, bool isChn, CancellationToken ct)
    {
        string fontOutDir = Path.Combine(modOutDir, "common", "font");
        Directory.CreateDirectory(fontOutDir);

        var origGlyphs = ParseFdtGlyphs(origFdt, out int ftOff, out int ktOff, out int gcnt, out int kcnt);
        float origPts = BitConverter.ToSingle(origFdt, ftOff + 20);
        if (origPts < 1f) origPts = 36f;

        double cjkSize = cfg.CjkSize;
        double latSize = cfg.LatinSize;
        double fbScale = cjkSize / origPts;
        int lineH  = (int)Math.Round(64.0 * (cjkSize / 48.0));
        int pxRange = (int)Math.Round(cfg.PxRange);

        var latinSet = new HashSet<int>();
        var cjkSet   = new HashSet<int>();
        foreach (var og in origGlyphs)
        {
            if (og.Codepoint >= 0x20 && !ShouldPreserveVanilla(og.Codepoint, cfg))
            {
                if (PreferLatin(og.Codepoint)) latinSet.Add(og.Codepoint);
                else cjkSet.Add(og.Codepoint);
            }
        }

        ct.ThrowIfCancellationRequested();
        Progress = 0.10f;
        StatusText = $"正在生成西文字形 ({latinSet.Count} 字)...";
        var latinMap = GenerateBatch(msdfExe, workDir, cfg.LatinFontPath, latinSet.OrderBy(x => x).ToList(), latSize, pxRange, 1, "lat", ct: ct);
        foreach (int cp in latinSet)
            if (!latinMap.ContainsKey(cp)) cjkSet.Add(cp);

        ct.ThrowIfCancellationRequested();
        Progress = 0.20f;
        StatusText = $"正在多线程生成中文字库 ({cjkSet.Count} 字)...";
        var cjkMap = GenerateBatch(msdfExe, workDir, cfg.CjkFontPath, cjkSet.OrderBy(x => x).ToList(), cjkSize, pxRange, 1, "cjk",
            (done, total) => { Progress = 0.20f + 0.55f * ((float)done / Math.Max(1, total)); }, ct);

        ct.ThrowIfCancellationRequested();
        Progress = 0.78f;
        StatusText = "正在打包 4K 图集与字距表...";

        var cjkCenterSpans = new[] { 0x56FD, 0x6C38, 0x6548, 0x65F6, 0x6211, 0x4E2D }
            .Where(cjkMap.ContainsKey)
            .Select(c => MeasureInkSpan(cjkMap[c]))
            .Where(s => s.H > 5)
            .ToList();
        int ascent = cjkCenterSpans.Count > 0
            ? Math.Clamp(
                (int)Math.Round(lineH * 0.5 - cjkCenterSpans.Average(s => (s.Top + s.Bot) * 0.5)),
                (int)Math.Round(lineH * 0.65),
                (int)Math.Round(lineH * 0.90))
            : (int)Math.Round(51.0 * (cjkSize / 48.0));

        var pages = new List<AtlasPage>();
        AtlasPage GetOrAlloc(int rw, int rh, out int px, out int py)
        {
            if (pages.Count == 0 || !pages[^1].TryAlloc(rw, rh, out px, out py))
            {
                if (pages.Count >= 20) throw new InvalidOperationException("超过 FF14 最大 20 张字库贴图上限");
                var np = new AtlasPage(pages.Count, ATLAS_SIZE);
                pages.Add(np);
                if (!np.TryAlloc(rw, rh, out px, out py))
                    throw new InvalidOperationException($"字形 {rw}x{rh} 无法放入空贴图");
                return np;
            }
            return pages[^1];
        }

        double effectiveShiftX = pxRange * 0.5 + (cfg.OriginShiftX - 6.0);
        int autoVanPad = Math.Clamp((int)Math.Round(effectiveShiftX - 4.0) + (cfg.VanillaLeftPad - 2), 0, 12);

        var newFdt = (byte[])origFdt.Clone();
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 16), (ushort)ATLAS_SIZE);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 18), (ushort)ATLAS_SIZE);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 20), (float)cjkSize);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 24), lineH);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 28), ascent);

        var slotKeys = new int[gcnt];
        var packedResults = new Dictionary<int, (ushort ti, ushort u, ushort v, byte w, byte h, sbyte xo, sbyte yo)>();
        var mtsdfJobs = new List<(int Key, int Cw, int Ch, double ShiftX, double ShiftY, sbyte OutXo, sbyte OutYo, RenderedGlyph Rg)>();
        var monoJobs  = new List<(int Key, int Cw, int Ch, sbyte OutXo, sbyte OutYo, byte[] Alpha)>();
        var emptyJobs = new List<(int Key, sbyte OutXo)>();
        var latinAvail = new Dictionary<int, (uint RawCp, ushort Sjis)>();
        var cjkAvail   = new Dictionary<int, (uint RawCp, ushort Sjis)>();
        var seenCpKey  = new Dictionary<int, int>();
        int cntVec = 0, cntVan = 0;

        for (int i = 0; i < gcnt; i++)
        {
            var og = origGlyphs[i];
            int cp = og.Codepoint;
            if (cp >= 0 && seenCpKey.TryGetValue(cp, out int existingKey))
            {
                slotKeys[i] = existingKey;
                continue;
            }
            int key = cp >= 0 ? cp : -(i + 1);
            slotKeys[i] = key;
            if (cp >= 0) seenCpKey[cp] = key;

            RenderedGlyph? rg = null;
            double usedSize = cjkSize;
            bool isLatin = false;
            if (cp >= 0 && !ShouldPreserveVanilla(cp, cfg))
            {
                if (latinMap.TryGetValue(cp, out var lg)) { rg = lg; usedSize = latSize; isLatin = true; }
                else if (cjkMap.TryGetValue(cp, out var cg)) { rg = cg; usedSize = cjkSize; isLatin = false; }
            }

            if (rg != null)
            {
                cntVec++;
                if (cp >= 0)
                {
                    if (isLatin) latinAvail[cp] = (og.RawCp, og.Sjis);
                    else         cjkAvail[cp]   = (og.RawCp, og.Sjis);
                }
                int advPx = (int)Math.Round(rg.Advance * usedSize);
                if (rg.W == 0 || rg.H == 0)
                {
                    emptyJobs.Add((key, (sbyte)Math.Clamp(advPx - 1, -128, 127)));
                }
                else
                {
                    double exactPosX = Math.Max(-5.5, rg.ExactLeftPx + effectiveShiftX);
                    int cw = Math.Clamp((int)Math.Ceiling(exactPosX + rg.W), 1, 255);
                    double optY = !isLatin ? 0.0 :
                        cp == ':' ? cfg.ColonYOffset :
                        (cp is '[' or ']' or '(' or ')' or '{' or '}') ? cfg.BracketYOffset : cfg.LatinYOffset;
                    double exactPosY = ascent + rg.ExactTopPx + optY;
                    int rawYTop = (int)Math.Floor(exactPosY);
                    sbyte outYo = rawYTop < 0 ? (sbyte)Math.Clamp(rawYTop, -128, 127) : (sbyte)0;
                    double blitShiftY = exactPosY - outYo;
                    int ch = Math.Clamp((int)Math.Ceiling(blitShiftY + rg.H), 1, 255);
                    sbyte outXo = (sbyte)Math.Clamp(advPx - cw, -128, 127);
                    mtsdfJobs.Add((key, cw, ch, exactPosX, blitShiftY, outXo, outYo, rg));
                }
            }
            else
            {
                cntVan++;
                int srcPage = og.TexIdx / 4, srcCh = og.TexIdx % 4;
                int dstW = Math.Clamp((int)Math.Round(og.W * fbScale), 1, 255);
                int dstH = Math.Clamp((int)Math.Round(og.H * fbScale), 1, 255);
                int cellW = Math.Min(255, dstW + autoVanPad), copyW = Math.Min(dstW, cellW - autoVanPad);
                int rawYTop = (int)Math.Round(og.YOff * fbScale);
                int topPad  = Math.Clamp(rawYTop, 0, Math.Max(0, 255 - dstH));
                int cellH   = Math.Min(255, topPad + dstH), copyH = Math.Min(dstH, cellH - topPad);
                byte[] alpha = new byte[cellW * cellH];
                bool anyInk = false;
                for (int y = 0; y < copyH; y++)
                {
                    double sy = (y + 0.5) / fbScale - 0.5;
                    int iy = (int)Math.Floor(sy); double fy = sy - iy;
                    for (int x = 0; x < copyW; x++)
                    {
                        double sx = (x + 0.5) / fbScale - 0.5;
                        int ix = (int)Math.Floor(sx); double fx = sx - ix;
                        double acc = 0.0;
                        for (int ky = -1; ky <= 2; ky++)
                        {
                            double wy = CatmullRom(ky - fy);
                            int yy = iy + ky; double rowAcc = 0.0;
                            for (int kx = -1; kx <= 2; kx++)
                            {
                                double wx = CatmullRom(kx - fx);
                                int xx = ix + kx;
                                double s = (xx >= 0 && xx < og.W && yy >= 0 && yy < og.H)
                                    ? SampleVanillaTex(vanillaPages, srcPage, srcCh, og.U + xx, og.V + yy) : 0.0;
                                rowAcc += s * wx;
                            }
                            acc += rowAcc * wy;
                        }
                        byte av = (byte)Math.Clamp(Math.Round(acc), 0, 255);
                        if (av > 0) anyInk = true;
                        alpha[(topPad + y) * cellW + (autoVanPad + x)] = av;
                    }
                }
                int rawXo = (int)Math.Round(og.XOff * fbScale);
                if (!anyInk)
                {
                    emptyJobs.Add((key, (sbyte)Math.Clamp((rawXo + dstW) - 1, -128, 127)));
                }
                else
                {
                    sbyte outXo = (sbyte)Math.Clamp(rawXo - (cellW - dstW), -128, 127);
                    sbyte outYo = (sbyte)Math.Clamp(rawYTop - topPad, -128, 127);
                    monoJobs.Add((key, cellW, cellH, outXo, outYo, alpha));
                }
            }
        }

        // Pack 1 shared 4x4 zero-alpha slot for all empty/whitespace glyphs
        var blankPg = GetOrAlloc(4, 4, out int bpx, out int bpy);
        ushort blankTi = (ushort)(blankPg.Index * 4 + 3);
        ushort blankU = (ushort)(bpx + 1), blankV = (ushort)(bpy + 1);
        foreach (var ej in emptyJobs)
            packedResults[ej.Key] = (blankTi, blankU, blankV, 1, 1, ej.OutXo, 0);

        // Height-sorted shelf packing for MTSDF glyphs (ch = 0)
        mtsdfJobs.Sort((a, b) =>
        {
            int c = b.Ch.CompareTo(a.Ch);
            return c != 0 ? c : b.Cw.CompareTo(a.Cw);
        });
        foreach (var mj in mtsdfJobs)
        {
            var pg = GetOrAlloc(mj.Cw + 4, mj.Ch + 4, out int px, out int py);
            int dstX = px + 2, dstY = py + 2;
            pg.BlitRgbaAsBgraSubpixel(mj.Rg.Pixels, mj.Rg.W, mj.Rg.H, dstX, dstY, mj.Cw, mj.Ch, mj.ShiftX, mj.ShiftY);
            packedResults[mj.Key] = ((ushort)(pg.Index * 4 + 0), (ushort)dstX, (ushort)dstY, (byte)mj.Cw, (byte)mj.Ch, mj.OutXo, mj.OutYo);
        }

        // Height-sorted 3-channel packing (G=1, B=2, A=3) for preserved monochrome vanilla symbols -> 1/3 symbol VRAM!
        monoJobs.Sort((a, b) =>
        {
            int c = b.Ch.CompareTo(a.Ch);
            return c != 0 ? c : b.Cw.CompareTo(a.Cw);
        });
        for (int mi = 0; mi < monoJobs.Count; mi += 3)
        {
            int cnt = Math.Min(3, monoJobs.Count - mi);
            int boxW = 0, boxH = 0;
            for (int k = 0; k < cnt; k++)
            {
                if (monoJobs[mi + k].Cw > boxW) boxW = monoJobs[mi + k].Cw;
                if (monoJobs[mi + k].Ch > boxH) boxH = monoJobs[mi + k].Ch;
            }
            var pg = GetOrAlloc(boxW + 4, boxH + 4, out int px, out int py);
            int dstX = px + 2, dstY = py + 2;
            for (int k = 0; k < cnt; k++)
            {
                var sy = monoJobs[mi + k];
                int ffxivCh = k + 1; // 1=G, 2=B, 3=A (never ch=0 MTSDF!)
                for (int y = 0; y < sy.Ch; y++)
                    for (int x = 0; x < sy.Cw; x++)
                        pg.SetChannel(dstX + x, dstY + y, ffxivCh, sy.Alpha[y * sy.Cw + x]);
                packedResults[sy.Key] = ((ushort)(pg.Index * 4 + ffxivCh), (ushort)dstX, (ushort)dstY, (byte)sy.Cw, (byte)sy.Ch, sy.OutXo, sy.OutYo);
            }
        }

        for (int i = 0; i < gcnt; i++)
        {
            var og = origGlyphs[i];
            var p = packedResults[slotKeys[i]];
            WriteGlyph(newFdt, ftOff + 32 + i * 16, og.RawCp, og.Sjis, p.ti, p.u, p.v, p.w, p.h, p.xo, p.yo);
        }

        // Extract genuine OpenType GPOS/kern pairs from selected TTF/OTF fonts & sort for FFXIV binary search!
        var mergedKerns = new List<FdtKernEntry>();
        if (cjkAvail.Count > 0)
            mergedKerns.AddRange(OpenTypeTypography.ExtractKerningPairs(cfg.CjkFontPath, cjkAvail, cjkSize));
        if (latinAvail.Count > 0)
            mergedKerns.AddRange(OpenTypeTypography.ExtractKerningPairs(cfg.LatinFontPath, latinAvail, latSize));
        if (mergedKerns.Count > 0)
            newFdt = OpenTypeTypography.WithSortedKerning(newFdt, ftOff, gcnt, mergedKerns);
        else if (Math.Abs(fbScale - 1.0) > 0.001 && ktOff > 0 && ktOff + 16 < newFdt.Length)
        {
            int kOff = ktOff + 16;
            for (int k = 0; k < kcnt && kOff + 16 <= newFdt.Length; k++, kOff += 16)
            {
                int rOff = BitConverter.ToInt32(newFdt, kOff + 12);
                BitConverter.TryWriteBytes(newFdt.AsSpan(kOff + 12), (int)Math.Round(rOff * fbScale));
            }
        }

        string[] fdtNames = isChn
            ? ["chnaxis_120.fdt", "chnaxis_140.fdt", "chnaxis_180.fdt", "chnaxis_360.fdt"]
            : ["axis_12.fdt", "axis_14.fdt", "axis_18.fdt", "axis_36.fdt", "axis_96.fdt"];
        foreach (var fn in fdtNames)
            File.WriteAllBytes(Path.Combine(fontOutDir, fn), newFdt);

        string cleanPat = isChn ? "font_chn_*.tex" : "font?.tex";
        foreach (var old in Directory.GetFiles(fontOutDir, cleanPat))
            try { File.Delete(old); } catch { }

        foreach (var pg in pages)
        {
            string tn = isChn ? $"font_chn_{pg.Index + 1}.tex" : $"font{pg.Index + 1}.tex";
            pg.WriteFfxivTexBgra8(Path.Combine(fontOutDir, tn));
        }
        return (pages.Count, cntVec, cntVan);
    }

    // ------------------------------------------------------------------------
    // Part 2: Non-ChnAXIS Full-Game MTSDF Pool (font1..2.tex + font_lobby1..2.tex)
    //   - MiedingerMid (Hotbar): Replaced with LatinFontPath (GoogleSans-SemiBold-TNum) 48pt MTSDF
    //   - Meidinger, TrumpGothic, Jupiter, AXIS: 100% Native Vanilla Shape via Exact L2 AA-EDT MTSDF
    // ------------------------------------------------------------------------
    private int RunStdFontPoolBuild(
        string msdfExe, string workDir, string modOutDir, MtsdfConfig cfg,
        Dictionary<string, byte[]> vanMasterFdts, byte[][] vanFontPages,
        SortedDictionary<string, string> modFiles, CancellationToken ct)
    {
        string fontOutDir = Path.Combine(modOutDir, "common", "font");
        int pxRange = (int)Math.Round(cfg.PxRange);

        var stdPages = new List<AtlasPage>();
        AtlasPage AllocStd(int w, int h, out int px, out int py)
        {
            if (stdPages.Count == 0 || !stdPages[^1].TryAlloc(w, h, out px, out py))
            {
                if (stdPages.Count >= COMBAT_PAGE_INDEX)
                    throw new InvalidOperationException("非中文字体贴图超过 font1.tex 单页上限（须保留 font2.tex 给国服独立战斗数字 Mod）");
                var np = new AtlasPage(stdPages.Count, ATLAS_SIZE);
                stdPages.Add(np);
                if (!np.TryAlloc(w, h, out px, out py)) throw new InvalidOperationException();
                return np;
            }
            return stdPages[^1];
        }

        // 1. MiedingerMid (Hotbar keybinds & HUD numbers)
        if (vanMasterFdts.TryGetValue("miedingermid_36.fdt", out var origMm))
        {
            byte[] mmFdt;
            if (cfg.ReplaceHotbarMiedingerMid)
            {
                var ogList = ParseFdtGlyphs(origMm, out int ftOff, out _, out int gcnt, out _);
                var cps = ogList.Select(g => g.Codepoint).Where(c => c >= 0x20).Distinct().OrderBy(c => c).ToList();
                const double mmFontSize = 48.0, mmEmSize = 46.0, mmOptY = -0.7;
                const int mmLineH = 59, mmAscent = 45;
                var gsMap = GenerateBatch(msdfExe, workDir, cfg.LatinFontPath, cps, mmEmSize, pxRange, 1, "mm_lat", ct: ct);

                int newKtOff = ftOff + 32 + gcnt * 16;
                mmFdt = new byte[newKtOff + 16];
                Buffer.BlockCopy(origMm, 0, mmFdt, 0, newKtOff);
                BitConverter.TryWriteBytes(mmFdt.AsSpan(12), newKtOff);
                BitConverter.TryWriteBytes(mmFdt.AsSpan(ftOff + 8), 0); // strip incompatible wide-font kerning
                BitConverter.TryWriteBytes(mmFdt.AsSpan(ftOff + 16), (ushort)ATLAS_SIZE);
                BitConverter.TryWriteBytes(mmFdt.AsSpan(ftOff + 18), (ushort)ATLAS_SIZE);
                BitConverter.TryWriteBytes(mmFdt.AsSpan(ftOff + 20), (float)mmFontSize);
                BitConverter.TryWriteBytes(mmFdt.AsSpan(ftOff + 24), mmLineH);
                BitConverter.TryWriteBytes(mmFdt.AsSpan(ftOff + 28), mmAscent);
                Encoding.ASCII.GetBytes("knhd").CopyTo(mmFdt, newKtOff);
                BitConverter.TryWriteBytes(mmFdt.AsSpan(newKtOff + 4), 16);

                var mmAvail = new Dictionary<int, (uint RawCp, ushort Sjis)>();
                var cache = new Dictionary<int, (ushort ti, ushort u, ushort v, byte w, byte h, sbyte xo, sbyte yo)>();
                for (int i = 0; i < gcnt; i++)
                {
                    var og = ogList[i]; int cp = og.Codepoint; int o = ftOff + 32 + i * 16;
                    if (cp >= 0) mmAvail[cp] = (og.RawCp, og.Sjis);
                    if (cp >= 0 && cache.TryGetValue(cp, out var c))
                    {
                        WriteGlyph(mmFdt, o, og.RawCp, og.Sjis, c.ti, c.u, c.v, c.w, c.h, c.xo, c.yo);
                        continue;
                    }
                    ushort outTi, outU, outV; byte outW, outH; sbyte outXo, outYo;
                    if (cp >= 0 && gsMap.TryGetValue(cp, out var rg) && rg.W > 0 && rg.H > 0)
                    {
                        int advPx = (int)Math.Round(rg.Advance * mmEmSize);
                        double mmShiftX = Math.Max(-5.5, rg.ExactLeftPx + pxRange * 0.5 + (cfg.OriginShiftX - 6.0));
                        int cw = Math.Clamp((int)Math.Ceiling(mmShiftX + rg.W), 1, 255);
                        double exactY = mmAscent + rg.ExactTopPx + mmOptY;
                        int rawYTop = (int)Math.Floor(exactY);
                        outYo = rawYTop < 0 ? (sbyte)Math.Clamp(rawYTop, -128, 127) : (sbyte)0;
                        double shiftY = exactY - outYo;
                        int ch = Math.Clamp((int)Math.Ceiling(shiftY + rg.H), 1, 255);
                        var pg = AllocStd(cw + 4, ch + 4, out int px, out int py);
                        pg.BlitRgbaAsBgraSubpixel(rg.Pixels, rg.W, rg.H, px + 2, py + 2, cw, ch, mmShiftX, shiftY);
                        outTi = (ushort)(pg.Index * 4 + 0); outU = (ushort)(px + 2); outV = (ushort)(py + 2);
                        outW = (byte)cw; outH = (byte)ch;
                        outXo = (sbyte)Math.Clamp(advPx - cw, -128, 127);
                    }
                    else
                    {
                        int advPx = cp >= 0 && gsMap.TryGetValue(cp, out var sp) ? (int)Math.Round(sp.Advance * mmEmSize) : 12;
                        var pg = AllocStd(4, 4, out int px, out int py);
                        outTi = (ushort)(pg.Index * 4 + 3); outU = (ushort)(px + 1); outV = (ushort)(py + 1);
                        outW = 1; outH = 1; outXo = (sbyte)Math.Clamp(advPx - 1, -128, 127); outYo = 0;
                    }
                    if (cp >= 0) cache[cp] = (outTi, outU, outV, outW, outH, outXo, outYo);
                    WriteGlyph(mmFdt, o, og.RawCp, og.Sjis, outTi, outU, outV, outW, outH, outXo, outYo);
                }
                var mmKerns = OpenTypeTypography.ExtractKerningPairs(cfg.LatinFontPath, mmAvail, mmEmSize);
                mmFdt = OpenTypeTypography.WithSortedKerning(mmFdt, ftOff, gcnt, mmKerns);
            }
            else
            {
                mmFdt = BuildVanillaAaEdtFace(origMm, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, supersample: 4, preservePua: false);
            }

            File.WriteAllBytes(Path.Combine(fontOutDir, "miedingermid_36.fdt"), mmFdt);
            foreach (var sz in new[] { "10", "12", "14", "18", "36" })
            {
                modFiles[$"common/font/miedingermid_{sz}.fdt"]       = @"common\font\miedingermid_36.fdt";
                modFiles[$"common/font/miedingermid_{sz}_lobby.fdt"] = @"common\font\miedingermid_36.fdt";
            }
        }

        // 2. All other native vanilla fonts brought into GPU MTSDF rendering (preserving 100% native shapes!)
        if (cfg.IncludeOtherVanillaFonts)
        {
            ct.ThrowIfCancellationRequested();
            if (vanMasterFdts.TryGetValue("meidinger_40.fdt", out var origMeid))
            {
                var fdt = BuildVanillaAaEdtFace(origMeid, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, supersample: 4, preservePua: false);
                File.WriteAllBytes(Path.Combine(fontOutDir, "meidinger_40.fdt"), fdt);
                foreach (var sz in new[] { "16", "20", "40" })
                {
                    modFiles[$"common/font/meidinger_{sz}.fdt"]       = @"common\font\meidinger_40.fdt";
                    modFiles[$"common/font/meidinger_{sz}_lobby.fdt"] = @"common\font\meidinger_40.fdt";
                }
            }
            if (vanMasterFdts.TryGetValue("trumpgothic_68.fdt", out var origTg))
            {
                var fdt = BuildVanillaAaEdtFace(origTg, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, supersample: 3, preservePua: false);
                File.WriteAllBytes(Path.Combine(fontOutDir, "trumpgothic_68.fdt"), fdt);
                foreach (var sz in new[] { "184", "23", "34", "68" })
                {
                    modFiles[$"common/font/trumpgothic_{sz}.fdt"]       = @"common\font\trumpgothic_68.fdt";
                    modFiles[$"common/font/trumpgothic_{sz}_lobby.fdt"] = @"common\font\trumpgothic_68.fdt";
                }
            }
            if (vanMasterFdts.TryGetValue("jupiter_46.fdt", out var origJ46))
            {
                var fdt = BuildVanillaAaEdtFace(origJ46, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, supersample: 3, preservePua: false);
                File.WriteAllBytes(Path.Combine(fontOutDir, "jupiter_46.fdt"), fdt);
                foreach (var sz in new[] { "16", "20", "23", "46" })
                {
                    modFiles[$"common/font/jupiter_{sz}.fdt"]       = @"common\font\jupiter_46.fdt";
                    modFiles[$"common/font/jupiter_{sz}_lobby.fdt"] = @"common\font\jupiter_46.fdt";
                }
            }
            if (vanMasterFdts.TryGetValue("jupiter_90.fdt", out var origJ90))
            {
                var fdt = BuildVanillaAaEdtFace(origJ90, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, supersample: 2, preservePua: false);
                File.WriteAllBytes(Path.Combine(fontOutDir, "jupiter_90.fdt"), fdt);
                foreach (var sz in new[] { "45", "90" })
                {
                    modFiles[$"common/font/jupiter_{sz}.fdt"]       = @"common\font\jupiter_90.fdt";
                    modFiles[$"common/font/jupiter_{sz}_lobby.fdt"] = @"common\font\jupiter_90.fdt";
                }
            }
            // CN client never loads AXIS_*.fdt (slots 0..22 are ChnAXIS_*.fdt); keep std pool strictly on font1.tex (page 0)
            // so Combat Mod has exclusive, crash-proof ownership of font2.tex (page 1, < CN tc=3 & Lobby tc=2)!
            try { File.Delete(Path.Combine(fontOutDir, "axis_36.fdt")); } catch { }
        }

        foreach (var old in Directory.GetFiles(fontOutDir, "font?.tex"))
            try { File.Delete(old); } catch { }
        foreach (var pg in stdPages)
        {
            string tn = $"font{pg.Index + 1}.tex";
            pg.WriteFfxivTexBgra8(Path.Combine(fontOutDir, tn));
            modFiles[$"common/font/{tn}"]                     = $@"common\font\{tn}";
            modFiles[$"common/font/font_lobby{pg.Index + 1}.tex"] = $@"common\font\{tn}";
        }
        return stdPages.Count;
    }

    // ------------------------------------------------------------------------
    // Part 3: Standalone Extracted Combat Numbers Mod (Dedicated font6.tex!)
    // ------------------------------------------------------------------------
    private void RunStandaloneCombatModBuild(
        string msdfExe, string workDir, string combatOutDir, MtsdfConfig cfg,
        Dictionary<string, byte[]> vanMasterFdts, byte[][] vanFontPages, CancellationToken ct)
    {
        string fontOutDir = Path.Combine(combatOutDir, "common", "font");
        Directory.CreateDirectory(fontOutDir);
        int pxRange = (int)Math.Round(cfg.PxRange);
        int sdfPad  = Math.Max(1, (int)Math.Round(pxRange * 0.5));

        var combatPage = new AtlasPage(COMBAT_PAGE_INDEX, COMBAT_ATLAS_SIZE);
        var combatFiles = new SortedDictionary<string, string>();

        // 1. Synthesize 13-glyph Jupiter_90 (!,.0-9) + 14 kerning pairs directly from vanilla header (zero external dependency!)
        byte[] vanJ90 = vanMasterFdts["jupiter_90.fdt"];
        int[] cps90 = [0x21, 0x2C, 0x2E, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39];
        (int C1, int C2, int Off)[] kerns90 = [
            (',', ',', -4), (',', '.', -4), (',', '1', -12),
            ('.', ',', -4), ('.', '.', -4), ('.', '1', -12),
            ('0', ',', -1), ('0', '.', -1),
            ('4', ',', -4), ('4', '.', -4),
            ('7', ',',  1), ('7', '.',  1),
            ('9', ',', -1), ('9', '.', -1),
        ];

        const double j90Em = 90.0;
        const int j90Lh = 110, j90Asc = 88;
        var ms90 = GenerateBatch(msdfExe, workDir, cfg.CombatFontPath, cps90.ToList(), j90Em, pxRange, 1, "cb_j90", ct: ct);

        int ft90 = BitConverter.ToInt32(vanJ90, 8);
        byte[] newJ90 = new byte[ft90 + 32 + cps90.Length * 16];
        Buffer.BlockCopy(vanJ90, 0, newJ90, 0, Math.Min(vanJ90.Length, ft90 + 32));
        BitConverter.TryWriteBytes(newJ90.AsSpan(ft90 + 4), cps90.Length);
        BitConverter.TryWriteBytes(newJ90.AsSpan(ft90 + 16), (ushort)COMBAT_ATLAS_SIZE);
        BitConverter.TryWriteBytes(newJ90.AsSpan(ft90 + 18), (ushort)COMBAT_ATLAS_SIZE);
        BitConverter.TryWriteBytes(newJ90.AsSpan(ft90 + 20), (float)j90Em);
        BitConverter.TryWriteBytes(newJ90.AsSpan(ft90 + 24), j90Lh);
        BitConverter.TryWriteBytes(newJ90.AsSpan(ft90 + 28), j90Asc);

        var avail90 = new Dictionary<int, (uint RawCp, ushort Sjis)>();
        for (int i = 0; i < cps90.Length; i++)
        {
            int cp = cps90[i];
            int o = ft90 + 32 + i * 16;
            avail90[cp] = ((uint)cp, (ushort)cp);
            if (!ms90.TryGetValue(cp, out var rg) || rg.W == 0 || rg.H == 0) continue;
            int advPx = (int)Math.Round(rg.Advance * j90Em);
            double shiftX90 = Math.Max(-5.5, rg.ExactLeftPx + pxRange * 0.5 + (cfg.OriginShiftX - 6.0));
            int cw = Math.Clamp((int)Math.Ceiling(shiftX90 + rg.W), 1, 255);
            double exactY90 = j90Asc + rg.ExactTopPx;
            int rawYTop = (int)Math.Floor(exactY90);
            sbyte outYo = rawYTop < 0 ? (sbyte)Math.Clamp(rawYTop, -128, 127) : (sbyte)0;
            double shiftY90 = exactY90 - outYo;
            int ch = Math.Clamp((int)Math.Ceiling(shiftY90 + rg.H), 1, 255);
            if (!combatPage.TryAlloc(cw + 4, ch + 4, out int px, out int py))
                throw new InvalidOperationException("战斗数字 2048x2048 贴图空间不足");
            combatPage.BlitRgbaAsBgraSubpixel(rg.Pixels, rg.W, rg.H, px + 2, py + 2, cw, ch, shiftX90, shiftY90);
            WriteGlyph(newJ90, o, (uint)cp, (ushort)cp, (ushort)(COMBAT_PAGE_INDEX * 4 + 0),
                (ushort)(px + 2), (ushort)(py + 2), (byte)cw, (byte)ch,
                (sbyte)Math.Clamp(advPx - cw, -128, 127), outYo);
        }

        var gposKerns90 = OpenTypeTypography.ExtractKerningPairs(cfg.CombatFontPath, avail90, j90Em);
        if (gposKerns90.Count == 0)
            gposKerns90 = kerns90.Select(k => new FdtKernEntry((uint)k.C1, (uint)k.C2, (ushort)k.C1, (ushort)k.C2, k.Off)).ToList();
        newJ90 = OpenTypeTypography.WithSortedKerning(newJ90, ft90, cps90.Length, gposKerns90);

        foreach (var old in Directory.GetFiles(fontOutDir, "jupiter_*.fdt"))
            try { File.Delete(old); } catch { }

        File.WriteAllBytes(Path.Combine(fontOutDir, "jupiter_45.fdt"), newJ90);
        // Dedicated isolated combat slot: ONLY override jupiter_45 (+_lobby), keeping jupiter_90 as 100% native vanilla Jupiter!
        combatFiles["common/font/jupiter_45.fdt"]       = @"common\font\jupiter_45.fdt";
        combatFiles["common/font/jupiter_45_lobby.fdt"] = @"common\font\jupiter_45.fdt";

        // 2. Jupiter_16/20/23/46: Combat numeric glyphs -> CombatFontPath MTSDF, Serif letters -> Vanilla Jupiter AA-EDT MTSDF
        ct.ThrowIfCancellationRequested();
        byte[] tmpl46 = vanMasterFdts["jupiter_46.fdt"];
        var g46 = ParseFdtGlyphs(tmpl46, out int ft46, out int kt46, out int gcnt46, out int kcnt46);
        var numCps46 = g46.Select(g => g.Codepoint).Where(IsCombatNumericGlyph).Distinct().OrderBy(c => c).ToList();
        const double j46NumEm = 44.0;
        var ms46 = GenerateBatch(msdfExe, workDir, cfg.CombatFontPath, numCps46, j46NumEm, pxRange, 1, "cb_j46", ct: ct);

        var van46Sdf = new (byte[]? Rgba, int OutW, int OutH, int PadTop)[gcnt46];
        Parallel.For(0, gcnt46, i =>
        {
            var og = g46[i];
            if (IsCombatNumericGlyph(og.Codepoint)) return;
            var rgba = VanillaGlyphToSdfRgba(vanFontPages, og, supersample: 3, bakedTopY: 0, pxRange, out int ow, out int oh, out int pt);
            van46Sdf[i] = (rgba, ow, oh, pt);
        });

        byte[] newJ46 = (byte[])tmpl46.Clone();
        BitConverter.TryWriteBytes(newJ46.AsSpan(ft46 + 16), (ushort)COMBAT_ATLAS_SIZE);
        BitConverter.TryWriteBytes(newJ46.AsSpan(ft46 + 18), (ushort)COMBAT_ATLAS_SIZE);

        for (int i = 0; i < gcnt46; i++)
        {
            var og = g46[i]; int cp = og.Codepoint; int o = ft46 + 32 + i * 16;
            ushort outTi, outU, outV; byte outW, outH; sbyte outXo, outYo;
            if (IsCombatNumericGlyph(cp) && ms46.TryGetValue(cp, out var rg) && rg.W > 0 && rg.H > 0)
            {
                int advPx = (int)Math.Round(rg.Advance * j46NumEm);
                double shiftX = Math.Max(-5.5, rg.ExactLeftPx + pxRange * 0.5 + (cfg.OriginShiftX - 6.0));
                int cw = Math.Clamp((int)Math.Ceiling(shiftX + rg.W), 1, 255);
                double exactY = 50.0 + rg.ExactTopPx;
                int topShiftBase = Math.Min(0, (int)Math.Floor(exactY));
                sbyte calcYo = (sbyte)Math.Clamp(topShiftBase, -128, 127);
                double shiftY = exactY - topShiftBase;
                int ch = Math.Clamp((int)Math.Ceiling(shiftY + rg.H), 1, 255);
                if (!combatPage.TryAlloc(cw + 4, ch + 4, out int px, out int py))
                    throw new InvalidOperationException("战斗数字贴图空间不足");
                combatPage.BlitRgbaAsBgraSubpixel(rg.Pixels, rg.W, rg.H, px + 2, py + 2, cw, ch, shiftX, shiftY);
                outTi = (ushort)(COMBAT_PAGE_INDEX * 4 + 0); outU = (ushort)(px + 2); outV = (ushort)(py + 2);
                outW = (byte)cw; outH = (byte)ch;
                outXo = (sbyte)Math.Clamp(advPx - cw, -128, 127);
                outYo = calcYo;
            }
            else if (van46Sdf[i].Rgba != null)
            {
                int ow = van46Sdf[i].OutW, oh = van46Sdf[i].OutH;
                if (!combatPage.TryAlloc(ow + 4, oh + 4, out int px, out int py))
                    throw new InvalidOperationException("战斗数字贴图空间不足");
                combatPage.BlitRgbaAsBgra(van46Sdf[i].Rgba!, ow, oh, px + 2, py + 2, ow, oh);
                outTi = (ushort)(COMBAT_PAGE_INDEX * 4 + 0); outU = (ushort)(px + 2); outV = (ushort)(py + 2);
                outW = (byte)ow; outH = (byte)oh;
                outXo = (sbyte)Math.Clamp((og.W + og.XOff) - ow, -128, 127);
                outYo = (sbyte)Math.Clamp(og.YOff - van46Sdf[i].PadTop, -128, 127);
            }
            else
            {
                if (!combatPage.TryAlloc(4, 4, out int px, out int py))
                    throw new InvalidOperationException("战斗数字贴图空间不足");
                outTi = (ushort)(COMBAT_PAGE_INDEX * 4 + 3); outU = (ushort)(px + 1); outV = (ushort)(py + 1);
                outW = 1; outH = 1; outXo = (sbyte)Math.Clamp((og.W + og.XOff) - 1, -128, 127); outYo = 0;
            }
            WriteGlyph(newJ46, o, og.RawCp, og.Sjis, outTi, outU, outV, outW, outH, outXo, outYo);
        }

        var j46Kerns = new List<FdtKernEntry>();
        if (kt46 > 0 && kt46 + 16 < newJ46.Length)
        {
            int kOff = kt46 + 16;
            for (int k = 0; k < kcnt46 && kOff + 16 <= newJ46.Length; k++, kOff += 16)
            {
                uint r1 = BitConverter.ToUInt32(newJ46, kOff + 0);
                uint r2 = BitConverter.ToUInt32(newJ46, kOff + 4);
                int c1 = DecodeFdtUtf8(r1), c2 = DecodeFdtUtf8(r2);
                int ro = BitConverter.ToInt32(newJ46, kOff + 12);
                if (!IsCombatNumericGlyph(c1) && !IsCombatNumericGlyph(c2) && ro != 0)
                    j46Kerns.Add(new FdtKernEntry(r1, r2, BitConverter.ToUInt16(newJ46, kOff + 8), BitConverter.ToUInt16(newJ46, kOff + 10), ro));
            }
        }
        var numAvail46 = g46.Where(g => IsCombatNumericGlyph(g.Codepoint))
            .GroupBy(g => g.Codepoint)
            .ToDictionary(grp => grp.Key, grp => (grp.First().RawCp, grp.First().Sjis));
        j46Kerns.AddRange(OpenTypeTypography.ExtractKerningPairs(cfg.CombatFontPath, numAvail46, j46NumEm));
        newJ46 = OpenTypeTypography.WithSortedKerning(newJ46, ft46, gcnt46, j46Kerns);

        File.WriteAllBytes(Path.Combine(fontOutDir, "jupiter_16.fdt"), newJ46);
        // Dedicated isolated combat slot: ONLY override jupiter_16 (+_lobby), keeping jupiter_20/23/46 as 100% native vanilla Jupiter!
        combatFiles["common/font/jupiter_16.fdt"]       = @"common\font\jupiter_16.fdt";
        combatFiles["common/font/jupiter_16_lobby.fdt"] = @"common\font\jupiter_16.fdt";

        foreach (var old in Directory.GetFiles(fontOutDir, "font*.tex"))
            try { File.Delete(old); } catch { }
        string cbTexName = $"font{COMBAT_PAGE_INDEX + 1}.tex";
        string cbLobbyTexName = $"font_lobby{COMBAT_PAGE_INDEX + 1}.tex";
        combatPage.WriteFfxivTexBgra8(Path.Combine(fontOutDir, cbTexName));
        combatFiles[$"common/font/{cbTexName}"]      = $@"common\font\{cbTexName}";
        combatFiles[$"common/font/{cbLobbyTexName}"] = $@"common\font\{cbTexName}";

        var combatMeta = new
        {
            FileVersion = 4,
            Identifier  = "a7e4f801-4c9b-42d0-9b3e-8d1a4c240002",
            LastWrite   = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
            Name        = $"FFXIV Combat Damage Numbers ({Path.GetFileNameWithoutExtension(cfg.CombatFontPath)} 4K MTSDF · FlyText-Only Isolated)",
            Author      = "MtsdfVectorFont DR Module",
            Description = $"Standalone combat damage numbers in True GPU MTSDF on dedicated {cbTexName} (page {COMBAT_PAGE_INDEX}, CN tc=3 safe). Occupies ONLY jupiter_45 & jupiter_16 slots so MtsdfVectorFont DR module routes ONLY _FlyText to combat numbers while Achievements/Character/all other UIs stay 100% native vanilla Jupiter!",
            Version     = "3.0.3",
            ModTags     = new[] { "Ui", "Font", "Combat", "MTSDF" },
            DefaultData = new { Files = combatFiles }
        };
        File.WriteAllText(Path.Combine(combatOutDir, "meta.json"),
            JsonSerializer.Serialize(combatMeta, new JsonSerializerOptions { WriteIndented = true }));
    }

    // ------------------------------------------------------------------------
    // Exact Felzenszwalb-Huttenlocher 2D L2 AA-EDT (Vanilla Bitmap -> True GPU SDF)
    // ------------------------------------------------------------------------
    private delegate AtlasPage PageAllocDelegate(int w, int h, out int px, out int py);

    private static byte[] BuildVanillaAaEdtFace(
        byte[] origFdt, byte[][] vanFontPages, PageAllocDelegate alloc,
        int atlasSize, int pxRange, int supersample, bool preservePua)
    {
        var origGlyphs = ParseFdtGlyphs(origFdt, out int ftOff, out _, out int gcnt, out _);
        var sdfResults = new (byte[]? Rgba, int OutW, int OutH, int PadTop, bool IsPua)[gcnt];

        Parallel.For(0, gcnt, i =>
        {
            var og = origGlyphs[i];
            if (preservePua && og.Codepoint >= 0xE000 && og.Codepoint <= 0xF8FF)
            {
                sdfResults[i] = (null, og.W, og.H, 0, true);
                return;
            }
            int bakedY = Math.Max(0, (int)og.YOff);
            var rgba = VanillaGlyphToSdfRgba(vanFontPages, og, supersample, bakedY, pxRange, out int ow, out int oh, out int pt);
            sdfResults[i] = (rgba, ow, oh, pt, false);
        });

        byte[] newFdt = (byte[])origFdt.Clone();
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 16), (ushort)atlasSize);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 18), (ushort)atlasSize);

        for (int i = 0; i < gcnt; i++)
        {
            var og = origGlyphs[i];
            int o = ftOff + 32 + i * 16;
            var res = sdfResults[i];
            ushort outTi, outU, outV; byte outW, outH; sbyte outXo, outYo;

            if (res.IsPua)
            {
                int srcPage = og.TexIdx / 4, srcCh = og.TexIdx % 4;
                int w = Math.Max(1, (int)og.W), h = Math.Max(1, (int)og.H);
                var pg = alloc(w + 4, h + 4, out int px, out int py);
                int dstX = px + 2, dstY = py + 2;
                for (int y = 0; y < og.H; y++)
                    for (int x = 0; x < og.W; x++)
                        pg.SetAlpha(dstX + x, dstY + y, SampleVanillaTex(vanFontPages, srcPage, srcCh, og.U + x, og.V + y));
                outTi = (ushort)(pg.Index * 4 + 3); outU = (ushort)dstX; outV = (ushort)dstY;
                outW = og.W; outH = og.H; outXo = og.XOff; outYo = og.YOff;
            }
            else if (res.Rgba != null)
            {
                int ow = res.OutW, oh = res.OutH;
                var pg = alloc(ow + 4, oh + 4, out int px, out int py);
                pg.BlitRgbaAsBgra(res.Rgba, ow, oh, px + 2, py + 2, ow, oh);
                outTi = (ushort)(pg.Index * 4 + 0); outU = (ushort)(px + 2); outV = (ushort)(py + 2);
                outW = (byte)ow; outH = (byte)oh;
                outXo = (sbyte)Math.Clamp((og.W + og.XOff) - ow, -128, 127);
                int bakedY = Math.Max(0, (int)og.YOff);
                outYo = (sbyte)Math.Clamp(og.YOff - bakedY - res.PadTop, -128, 127);
            }
            else
            {
                var pg = alloc(4, 4, out int px, out int py);
                outTi = (ushort)(pg.Index * 4 + 3); outU = (ushort)(px + 1); outV = (ushort)(py + 1);
                outW = 1; outH = 1; outXo = (sbyte)Math.Clamp((og.W + og.XOff) - 1, -128, 127); outYo = 0;
            }
            WriteGlyph(newFdt, o, og.RawCp, og.Sjis, outTi, outU, outV, outW, outH, outXo, outYo);
        }
        return newFdt;
    }

    private static byte[]? VanillaGlyphToSdfRgba(
        byte[][] pagePool, FdtGlyph og, int supersample, int bakedTopY, int pxRange,
        out int outW, out int outH, out int padTop)
    {
        int srcPage = og.TexIdx / 4, srcCh = og.TexIdx % 4;
        float[] srcA = new float[og.W * og.H];
        bool hasInk = false;
        int inkMaxX = -1, inkMinY = og.H, inkMaxY = -1;
        for (int y = 0; y < og.H; y++)
        {
            for (int x = 0; x < og.W; x++)
            {
                byte a = SampleVanillaTex(pagePool, srcPage, srcCh, og.U + x, og.V + y);
                srcA[y * og.W + x] = a / 255.0f;
                if (a >= 64)
                {
                    if (x > inkMaxX) inkMaxX = x;
                    if (y < inkMinY) inkMinY = y;
                    if (y > inkMaxY) inkMaxY = y;
                }
                if (a >= 96) hasInk = true;
            }
        }
        if (!hasInk || og.W == 0 || og.H == 0)
        {
            outW = 0;
            outH = 0;
            padTop = 0;
            return null;
        }

        int sdfPad = Math.Max(1, (int)Math.Round(pxRange * 0.5));
        int existingRight = (og.W - 1) - inkMaxX;
        int padRight = Math.Max(0, sdfPad - existingRight);
        outW = Math.Min(255, og.W + padRight);

        int existingTop = inkMinY + bakedTopY;
        padTop = Math.Max(0, sdfPad - existingTop);
        int existingBot = (og.H - 1) - inkMaxY;
        int padBot = Math.Max(0, sdfPad - existingBot);
        int totalH = og.H + bakedTopY + padTop + padBot;
        if (totalH > 255)
        {
            int overflow = totalH - 255;
            int trimBot = Math.Min(padBot, overflow);
            padBot -= trimBot;
            overflow -= trimBot;
            if (overflow > 0)
            {
                int trimTop = Math.Min(padTop, overflow);
                padTop -= trimTop;
            }
            totalH = Math.Min(255, og.H + bakedTopY + padTop + padBot);
        }
        outH = totalH;

        int fw = outW * supersample, fh = outH * supersample;
        int border = supersample, bw = fw + border * 2, bh = fh + border * 2;
        bool[] inside = new bool[bw * bh], outside = new bool[bw * bh];
        Array.Fill(outside, true);

        for (int fy = 0; fy < fh; fy++)
        {
            double sy = (fy + 0.5) / supersample - (padTop + bakedTopY) - 0.5;
            int iy = (int)Math.Floor(sy); double dy = sy - iy;
            double wy0 = CatmullRom(-1 - dy), wy1 = CatmullRom(-dy), wy2 = CatmullRom(1 - dy), wy3 = CatmullRom(2 - dy);
            for (int fx = 0; fx < fw; fx++)
            {
                double sx = (fx + 0.5) / supersample - 0.5;
                int ix = (int)Math.Floor(sx); double dx = sx - ix;
                double acc = 0.0;
                for (int ky = -1; ky <= 2; ky++)
                {
                    int yy = iy + ky; if (yy < 0 || yy >= og.H) continue;
                    double wy = ky == -1 ? wy0 : ky == 0 ? wy1 : ky == 1 ? wy2 : wy3;
                    double rowAcc = 0.0; int rowOff = yy * og.W;
                    for (int kx = -1; kx <= 2; kx++)
                    {
                        int xx = ix + kx; if (xx < 0 || xx >= og.W) continue;
                        rowAcc += srcA[rowOff + xx] * CatmullRom(kx - dx);
                    }
                    acc += rowAcc * wy;
                }
                int idx = (fy + border) * bw + (fx + border);
                bool isIn = acc >= 0.5;
                inside[idx] = isIn; outside[idx] = !isIn;
            }
        }

        float[] distOutSq = Edt2D(inside, bw, bh);
        float[] distInSq  = Edt2D(outside, bw, bh);
        byte[] rgba = new byte[outW * outH * 4];
        float invSS = 1.0f / supersample, invSS2 = invSS * invSS;

        for (int oy = 0; oy < outH; oy++)
        {
            for (int ox = 0; ox < outW; ox++)
            {
                float sumDist = 0f;
                int fy0 = oy * supersample, fx0 = ox * supersample;
                for (int sy = 0; sy < supersample; sy++)
                {
                    int fRow = (fy0 + border + sy) * bw + (fx0 + border);
                    for (int sx = 0; sx < supersample; sx++)
                    {
                        int fi = fRow + sx;
                        float df = inside[fi]
                            ? MathF.Max(0f, MathF.Sqrt(distInSq[fi]) - 0.5f)
                            : -MathF.Max(0f, MathF.Sqrt(distOutSq[fi]) - 0.5f);
                        sumDist += df * invSS;
                    }
                }
                float dAtlas = sumDist * invSS2;
                byte enc = (byte)Math.Clamp((int)MathF.Round((0.5f + dAtlas / pxRange) * 255f), 0, 255);
                int p = (oy * outW + ox) * 4;
                rgba[p + 0] = enc; rgba[p + 1] = enc; rgba[p + 2] = enc; rgba[p + 3] = enc;
            }
        }
        return rgba;
    }

    private static void Edt1D(float[] f, int n, float[] d, int[] v, float[] z)
    {
        int k = 0; v[0] = 0; z[0] = float.NegativeInfinity; z[1] = float.PositiveInfinity;
        for (int q = 1; q < n; q++)
        {
            float fq = f[q], s;
            while (true)
            {
                int vk = v[k];
                s = ((fq + q * (float)q) - (f[vk] + vk * (float)vk)) / (2f * (q - vk));
                if (s <= z[k]) k--; else break;
            }
            k++; v[k] = q; z[k] = s; z[k + 1] = float.PositiveInfinity;
        }
        k = 0;
        for (int q = 0; q < n; q++)
        {
            while (z[k + 1] < q) k++;
            int diff = q - v[k];
            d[q] = diff * (float)diff + f[v[k]];
        }
    }

    private static float[] Edt2D(bool[] target, int w, int h)
    {
        const float INF = 1e12f;
        float[] grid = new float[w * h];
        for (int i = 0; i < grid.Length; i++) grid[i] = target[i] ? 0f : INF;
        int maxDim = Math.Max(w, h);
        float[] f = new float[maxDim], d = new float[maxDim], z = new float[maxDim + 1];
        int[] v = new int[maxDim];
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++) f[y] = grid[y * w + x];
            Edt1D(f, h, d, v, z);
            for (int y = 0; y < h; y++) grid[y * w + x] = d[y];
        }
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++) f[x] = grid[row + x];
            Edt1D(f, w, d, v, z);
            for (int x = 0; x < w; x++) grid[row + x] = d[x];
        }
        return grid;
    }

    private static byte SampleVanillaTex(byte[][] pagePool, int page, int ch, int x, int y)
    {
        if (page < 0 || page >= pagePool.Length) return 0;
        var raw = pagePool[page];
        if (raw.Length < 80) return 0;
        int vw = BitConverter.ToUInt16(raw, 8), vh = BitConverter.ToUInt16(raw, 10);
        if (x < 0 || x >= vw || y < 0 || y >= vh) return 0;
        int fmt = BitConverter.ToInt32(raw, 4);
        if (fmt == 0x1440)
        {
            int off = 80 + (y * vw + x) * 2;
            if (off + 1 >= raw.Length) return 0;
            ushort v16 = (ushort)(raw[off] | (raw[off + 1] << 8));
            int nib = ch switch { 0 => (v16 >> 8) & 0xF, 1 => (v16 >> 4) & 0xF, 2 => v16 & 0xF, 3 => (v16 >> 12) & 0xF, _ => 0 };
            return (byte)(nib * 17);
        }
        else
        {
            int off = 80 + (y * vw + x) * 4;
            if (off + 3 >= raw.Length) return 0;
            int bIdx = ch switch { 0 => 2, 1 => 1, 2 => 0, 3 => 3, _ => 3 };
            return raw[off + bIdx];
        }
    }

    private static FdtGlyph[] ParseFdtGlyphs(byte[] fdt, out int ftOff, out int ktOff, out int gcnt, out int kcnt)
    {
        ftOff = BitConverter.ToInt32(fdt, 8);
        ktOff = BitConverter.ToInt32(fdt, 12);
        gcnt  = BitConverter.ToInt32(fdt, ftOff + 4);
        kcnt  = BitConverter.ToInt32(fdt, ftOff + 8);
        var arr = new FdtGlyph[gcnt];
        for (int i = 0; i < gcnt; i++)
        {
            int o = ftOff + 32 + i * 16;
            uint rawCp = BitConverter.ToUInt32(fdt, o);
            arr[i] = new FdtGlyph(rawCp, BitConverter.ToUInt16(fdt, o + 4), BitConverter.ToUInt16(fdt, o + 6),
                BitConverter.ToUInt16(fdt, o + 8), BitConverter.ToUInt16(fdt, o + 10),
                fdt[o + 12], fdt[o + 13], (sbyte)fdt[o + 14], (sbyte)fdt[o + 15], DecodeFdtUtf8(rawCp));
        }
        return arr;
    }

    private static Dictionary<int, RenderedGlyph> GenerateBatch(
        string msdfExe, string workDir, string fontPath, List<int> codepoints,
        double emSize, int pxRange, int pad, string tag, Action<int, int>? onChunk = null, CancellationToken ct = default)
    {
        var result = new Dictionary<int, RenderedGlyph>(codepoints.Count);
        if (codepoints.Count == 0) return result;

        int chunkSize = 5000;
        int totalChunks = (codepoints.Count + chunkSize - 1) / chunkSize;
        int workers = Math.Min(3, Math.Max(1, totalChunks));
        int threadsPerWorker = Math.Clamp(Environment.ProcessorCount / workers, 2, 16);
        var chunkList = new List<(int Idx, int Start, List<int> Slice)>(totalChunks);
        for (int ci = 0, idx = 0; ci < codepoints.Count; ci += chunkSize, idx++)
            chunkList.Add((idx, ci, codepoints.GetRange(ci, Math.Min(chunkSize, codepoints.Count - ci))));

        var sync = new object();
        int finished = 0;
        Parallel.ForEach(chunkList, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct }, item =>
        {
            ct.ThrowIfCancellationRequested();
            string csFile   = Path.Combine(workDir, $"{tag}_{item.Start}.txt");
            string jsonFile = Path.Combine(workDir, $"{tag}_{item.Start}.json");
            string rawFile  = Path.Combine(workDir, $"{tag}_{item.Start}.rgba");
            File.WriteAllText(csFile, string.Join(" ", item.Slice.Select(c => $"0x{c:X}")));

            string args = $"-font \"{fontPath}\" -charset \"{csFile}\" -type mtsdf " +
                          $"-size {emSize.ToString("0.###", CultureInfo.InvariantCulture)} " +
                          $"-pxrange {pxRange} -outerpxpadding {pad} -coloringstrategy inktrap -yorigin top -format rgba " +
                          $"-imageout \"{rawFile}\" -json \"{jsonFile}\" -threads {threadsPerWorker}";
            var psi = new ProcessStartInfo(msdfExe, args)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 msdf-atlas-gen.exe");
            using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            ct.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0) throw new InvalidOperationException($"msdf-atlas-gen 失败 ({tag}_{item.Start}): {stderr}");

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonFile));
            var root = doc.RootElement;
            int aw = root.GetProperty("atlas").GetProperty("width").GetInt32();
            int ah = root.GetProperty("atlas").GetProperty("height").GetInt32();
            byte[] rgba = File.ReadAllBytes(rawFile);
            int hdrOff = (rgba.Length == aw * ah * 4 + 12 && rgba[0] == 'R' && rgba[1] == 'G' && rgba[2] == 'B' && rgba[3] == 'A') ? 12 : 0;

            var localGlyphs = new List<RenderedGlyph>(item.Slice.Count);
            foreach (var g in root.GetProperty("glyphs").EnumerateArray())
            {
                int uc = g.GetProperty("unicode").GetInt32();
                double adv = g.GetProperty("advance").GetDouble();
                if (!g.TryGetProperty("atlasBounds", out var ab) || !g.TryGetProperty("planeBounds", out var pb))
                {
                    localGlyphs.Add(new RenderedGlyph(uc, adv, 0, 0, 0, 0, Array.Empty<byte>()));
                    continue;
                }
                double abL = ab.GetProperty("left").GetDouble(), abT = ab.GetProperty("top").GetDouble();
                int l = Math.Max(0, (int)Math.Floor(abL)), t = Math.Max(0, (int)Math.Floor(abT));
                int r = Math.Min(aw, (int)Math.Ceiling(ab.GetProperty("right").GetDouble()));
                int b = Math.Min(ah, (int)Math.Ceiling(ab.GetProperty("bottom").GetDouble()));
                int gw = Math.Max(1, r - l), gh = Math.Max(1, b - t);
                double exactL = pb.GetProperty("left").GetDouble() * emSize - (abL - l);
                double exactT = pb.GetProperty("top").GetDouble()  * emSize - (abT - t);

                byte[] pix = new byte[gw * gh * 4];
                for (int row = 0; row < gh; row++)
                    Buffer.BlockCopy(rgba, hdrOff + ((t + row) * aw + l) * 4, pix, row * gw * 4, gw * 4);
                localGlyphs.Add(new RenderedGlyph(uc, adv, gw, gh, exactL, exactT, pix));
            }

            try { File.Delete(rawFile); File.Delete(jsonFile); File.Delete(csFile); } catch { }
            lock (sync)
            {
                foreach (var rg in localGlyphs) result[rg.Unicode] = rg;
                finished++;
                onChunk?.Invoke(finished, totalChunks);
            }
        });
        return result;
    }

    private static bool PreferLatin(int cp) => (cp >= 0x20 && cp <= 0x7E) || cp == 0xA0 || (cp >= 0xC0 && cp <= 0x17F);
    private static bool IsCombatNumericGlyph(int cp) =>
        (cp >= '0' && cp <= '9') || cp == '!' || cp == ',' || cp == '.' || cp == '+' || cp == '-' || cp == '%';

    private static bool ShouldPreserveVanilla(int cp, MtsdfConfig cfg)
    {
        if (cfg.PreservePuaIcons && cp >= 0xE000 && cp <= 0xF8FF) return true;
        if (cfg.PreserveTitleBrackets && (cp is 0x00AB or 0x00BB or 0x300A or 0x300B)) return true;
        if (cfg.PreserveDecorativeSymbols && (cp == 0x203B || (cp >= 0x2500 && cp <= 0x26FF) || cp == 0x2713)) return true;
        if (cfg.PreserveCircledAndRoman && ((cp >= 0x2160 && cp <= 0x217F) || (cp >= 0x2460 && cp <= 0x24FF) || (cp >= 0x2776 && cp <= 0x27BF))) return true;
        return false;
    }

    private static int DecodeFdtUtf8(uint rawCp)
    {
        Span<byte> b = stackalloc byte[4];
        b[0] = (byte)(rawCp >> 24); b[1] = (byte)(rawCp >> 16); b[2] = (byte)(rawCp >> 8); b[3] = (byte)rawCp;
        int start = 0; while (start < 3 && b[start] == 0) start++;
        try { var s = Encoding.UTF8.GetString(b[start..]); return s.Length == 1 ? s[0] : -1; }
        catch { return -1; }
    }

    private static double CatmullRom(double x)
    {
        x = Math.Abs(x);
        if (x <= 1.0) return 1.5 * x * x * x - 2.5 * x * x + 1.0;
        if (x < 2.0)  return -0.5 * x * x * x + 2.5 * x * x - 4.0 * x + 2.0;
        return 0.0;
    }

    private static void WriteGlyph(byte[] buf, int off, uint rawCp, ushort sj, ushort ti, ushort u, ushort v, byte w, byte h, sbyte xo, sbyte yo)
    {
        BitConverter.TryWriteBytes(buf.AsSpan(off + 0), rawCp);
        BitConverter.TryWriteBytes(buf.AsSpan(off + 4), sj);
        BitConverter.TryWriteBytes(buf.AsSpan(off + 6), ti);
        BitConverter.TryWriteBytes(buf.AsSpan(off + 8), u);
        BitConverter.TryWriteBytes(buf.AsSpan(off + 10), v);
        buf[off + 12] = w; buf[off + 13] = h;
        buf[off + 14] = (byte)xo; buf[off + 15] = (byte)yo;
    }

    private sealed record FdtGlyph(uint RawCp, ushort Sjis, ushort TexIdx, ushort U, ushort V, byte W, byte H, sbyte XOff, sbyte YOff, int Codepoint);
    private sealed record RenderedGlyph(int Unicode, double Advance, int W, int H, double ExactLeftPx, double ExactTopPx, byte[] Pixels);

    private sealed class AtlasPage
    {
        public int Index { get; }
        private readonly int _size;
        private readonly byte[] _bgra;
        private int _curX = 0, _curY = 4, _rowH = 0;

        public AtlasPage(int index, int size)
        {
            Index = index; _size = size;
            _bgra = new byte[size * size * 4];
            _bgra[0] = 244; _bgra[1] = 93; _bgra[2] = 167; _bgra[3] = 254;
        }

        public bool TryAlloc(int w, int h, out int x, out int y)
        {
            if (_curX + w > _size) { _curX = 0; _curY += _rowH; _rowH = 0; }
            if (_curY + h > _size) { x = y = 0; return false; }
            x = _curX; y = _curY; _curX += w;
            if (h > _rowH) _rowH = h;
            return true;
        }

        public void BlitRgbaAsBgra(byte[] src, int srcW, int srcH, int dstX, int dstY, int cw, int ch)
        {
            for (int y = 0; y < ch; y++)
            {
                int sr = y * srcW * 4, dr = ((dstY + y) * _size + dstX) * 4;
                for (int x = 0; x < cw; x++)
                {
                    int s = sr + x * 4, d = dr + x * 4;
                    _bgra[d + 0] = src[s + 2]; _bgra[d + 1] = src[s + 1];
                    _bgra[d + 2] = src[s + 0]; _bgra[d + 3] = src[s + 3];
                }
            }
        }

        public void BlitRgbaAsBgraSubpixel(byte[] src, int srcW, int srcH, int dstX, int dstY, int cellW, int cellH, double shiftX, double shiftY)
        {
            double maxSx = srcW - 1.0001;
            double maxSy = srcH - 1.0001;
            for (int y = 0; y < cellH; y++)
            {
                double sy = y - shiftY;
                if (sy < -0.5 || sy > srcH - 0.5) continue;
                double csy = sy < 0.0 ? 0.0 : (sy > maxSy ? maxSy : sy);
                int iy = (int)csy;
                double fy = csy - iy;
                double iy0w = 1.0 - fy;
                int iy1 = iy + 1 < srcH ? iy + 1 : iy;
                int sRow0 = iy * srcW * 4;
                int sRow1 = iy1 * srcW * 4;
                int dRow = ((dstY + y) * _size + dstX) * 4;

                for (int x = 0; x < cellW; x++)
                {
                    double sx = x - shiftX;
                    if (sx < -0.5 || sx > srcW - 0.5) continue;
                    double csx = sx < 0.0 ? 0.0 : (sx > maxSx ? maxSx : sx);
                    int ix = (int)csx;
                    double fx = csx - ix;
                    double ix0w = 1.0 - fx;
                    int ix1 = ix + 1 < srcW ? ix + 1 : ix;

                    double w00 = ix0w * iy0w;
                    double w10 = fx * iy0w;
                    double w01 = ix0w * fy;
                    double w11 = fx * fy;

                    int o00 = sRow0 + ix * 4;
                    int o10 = sRow0 + ix1 * 4;
                    int o01 = sRow1 + ix * 4;
                    int o11 = sRow1 + ix1 * 4;
                    int d = dRow + x * 4;

                    _bgra[d + 0] = (byte)Math.Clamp((int)Math.Round(src[o00 + 2] * w00 + src[o10 + 2] * w10 + src[o01 + 2] * w01 + src[o11 + 2] * w11), 0, 255);
                    _bgra[d + 1] = (byte)Math.Clamp((int)Math.Round(src[o00 + 1] * w00 + src[o10 + 1] * w10 + src[o01 + 1] * w01 + src[o11 + 1] * w11), 0, 255);
                    _bgra[d + 2] = (byte)Math.Clamp((int)Math.Round(src[o00 + 0] * w00 + src[o10 + 0] * w10 + src[o01 + 0] * w01 + src[o11 + 0] * w11), 0, 255);
                    _bgra[d + 3] = (byte)Math.Clamp((int)Math.Round(src[o00 + 3] * w00 + src[o10 + 3] * w10 + src[o01 + 3] * w01 + src[o11 + 3] * w11), 0, 255);
                }
            }
        }

        public void SetAlpha(int x, int y, byte a) => _bgra[(y * _size + x) * 4 + 3] = a;

        public void SetChannel(int x, int y, int ffxivChan, byte val)
        {
            int bIdx = ffxivChan switch { 0 => 2, 1 => 1, 2 => 0, _ => 3 };
            _bgra[(y * _size + x) * 4 + bIdx] = val;
        }

        public void WriteFfxivTexBgra8(string path)
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            using var bw = new BinaryWriter(fs);
            bw.Write(0x00800000u); bw.Write(0x00001450u);
            bw.Write((ushort)_size); bw.Write((ushort)_size);
            bw.Write((ushort)1); bw.Write((ushort)1);
            bw.Write(0u); bw.Write(0u); bw.Write(0u);
            bw.Write(80u);
            for (int i = 1; i < 13; i++) bw.Write(0u);
            bw.Write(_bgra);
        }
    }
}
