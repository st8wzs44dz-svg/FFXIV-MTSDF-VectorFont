using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FfxivMtsdfShared;
using OmenTools.Dalamud;
using OmenTools.Extensions;

namespace DailyRoutines.ModulesLocal;

internal sealed class AtlasBuilderService
{
    private const int ATLAS_SIZE      = 4096;
    private const int CN_MAX_STD_PAGE = 2; // font1..2.tex & font_lobby1..2.tex (CN tc=3 & Lobby tc=2 crash-proof limit!)

    private static readonly object StageLock = new();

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
            try
            {
                if (File.Exists(raw) && raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return (raw, searched);
                if (Directory.Exists(raw))
                    AddDir(raw);
                else
                    searched.Add(raw);
            }
            catch { searched.Add(raw); }
        }

        // Tier 2: Read DailyRoutines PluginConfig.json (2.3.4+) / legacy DailyRoutines.json ModuleLocal entries
        // (finds the exact folder where MtsdfVectorFont.dll sits!)
        var drJsonPaths = new List<string>();
        string? cfgRoot = PenumbraBridge.GetPluginConfigsDir();
        if (cfgRoot != null)
        {
            drJsonPaths.Add(Path.Combine(cfgRoot, "DailyRoutines", "PluginConfig.json"));
            drJsonPaths.Add(Path.Combine(cfgRoot, "DailyRoutines.json"));
        }
        try
        {
            string piCfgDir = IDalamudPluginInterface.Instance().GetPluginConfigDirectory();
            if (!string.IsNullOrWhiteSpace(piCfgDir))
                drJsonPaths.Add(Path.Combine(piCfgDir, "PluginConfig.json"));
        }
        catch { }
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        drJsonPaths.Add(Path.Combine(appData, "XIVLauncherCN", "pluginConfigs", "DailyRoutines", "PluginConfig.json"));
        drJsonPaths.Add(Path.Combine(appData, "XIVLauncher",   "pluginConfigs", "DailyRoutines", "PluginConfig.json"));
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
                    string? itemPath = entry.ValueKind switch
                    {
                        JsonValueKind.Object when entry.TryGetProperty("Item1", out var i1) => i1.GetString(),
                        JsonValueKind.Object when entry.TryGetProperty("Path", out var p1)  => p1.GetString(),
                        JsonValueKind.Object when entry.TryGetProperty("path", out var p2)  => p2.GetString(),
                        JsonValueKind.String => entry.GetString(),
                        JsonValueKind.Array when entry.GetArrayLength() > 0 && entry[0].ValueKind == JsonValueKind.String => entry[0].GetString(),
                        _ => null
                    };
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
        try { AddDir(IDalamudPluginInterface.Instance().GetPluginConfigDirectory()); } catch { }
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

    private static string CreateSafeAsciiWorkDir(string prefix)
    {
        string id = prefix + "_" + Guid.NewGuid().ToString("N")[..8];
        string tempRoot = Path.GetTempPath();
        if (IsPureAscii(tempRoot))
        {
            string p = Path.Combine(tempRoot, id);
            Directory.CreateDirectory(p);
            return p;
        }
        try
        {
            string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(progData) && IsPureAscii(progData))
            {
                string p = Path.Combine(progData, "MtsdfVectorFont_Temp", id);
                Directory.CreateDirectory(p);
                return p;
            }
        }
        catch { }

        string fallback = Path.Combine(tempRoot, id);
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private static bool IsPureAscii(string s)
    {
        foreach (char c in s)
            if (c >= 128) return false;
        return true;
    }

    private static string StageFontToAsciiPath(string fontPath, string workDir)
    {
        if (string.IsNullOrWhiteSpace(fontPath) || !File.Exists(fontPath))
            throw new FileNotFoundException($"字体文件不存在: {fontPath}");
        var fi = new FileInfo(fontPath);
        if (fi.Length < 64)
            throw new InvalidDataException($"字体文件无效或已损坏（文件过小）: {Path.GetFileName(fontPath)}");

        if (IsPureAscii(fontPath))
            return fontPath;

        string ext = Path.GetExtension(fontPath).ToLowerInvariant();
        if (ext is not (".ttf" or ".otf" or ".ttc"))
            ext = ".ttf";

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(fontPath.ToLowerInvariant()));
        string hex = Convert.ToHexString(hash)[..12];
        string staged = Path.Combine(workDir, $"font_{hex}{ext}");
        lock (StageLock)
        {
            if (!File.Exists(staged))
                File.Copy(fontPath, staged, overwrite: true);
        }
        return staged;
    }

    public async Task<(bool Ok, string Summary)> CalibrateOpticalAlignmentAsync(MtsdfConfig cfg, CancellationToken ct = default)
    {
        if (IsBusy) return (false, "当前有任务正在运行");
        cfg.Sanitize();

        if (!cfg.ReplaceLatin)
            return (true, "西文当前为保留原版，无需校准西文基线。");

        var (exe, searched) = LocateMsdfAtlasGen(cfg);
        if (exe == null)
        {
            DLog.Warning($"[MtsdfVectorFont] msdf-atlas-gen.exe not found. Searched: {string.Join(" ; ", searched)}");
            return (false, "未找到 msdf-atlas-gen.exe（请放在模块 DLL 同目录下或在界面中手动指定）");
        }
        if (string.IsNullOrWhiteSpace(cfg.LatinFontPath) || !File.Exists(cfg.LatinFontPath))
            return (false, "西文与数字字体文件不存在");
        if (cfg.ReplaceCjk && (string.IsNullOrWhiteSpace(cfg.CjkFontPath) || !File.Exists(cfg.CjkFontPath)))
            return (false, "中文字体文件不存在");

        IsBusy = true;
        Progress = 0.1f;
        StatusText = "正在自动校准中英基线...";
        try
        {
            return await Task.Run(() =>
            {
                string tmp = CreateSafeAsciiWorkDir("mtsdf_cal");
                try
                {
                    int pxr = (int)Math.Round(cfg.PxRange);
                    double cjkH = 0, cjkCtr = 0;

                    if (cfg.ReplaceCjk)
                    {
                        var cjkGlyphs = GenerateBatch(exe, tmp, cfg.CjkFontPath, [0x56FD, 0x6C38, 0x6548, 0x65F6], cfg.CjkSize, pxr, 1, "cal_cjk", ct: ct);
                        var cjkSpans = cjkGlyphs.Values.Select(MeasureInkSpan).Where(s => s.H > 5).ToList();
                        if (cjkSpans.Count == 0)
                            return (false, "中文字体缺少校准样字（国/永/效/时），将使用默认排版参数。");
                        cjkH   = cjkSpans.Average(s => s.H);
                        cjkCtr = cjkSpans.Average(s => (s.Top + s.Bot) * 0.5);
                    }
                    else
                    {
                        (cjkH, cjkCtr) = MeasureVanillaCjkReference(cfg.CjkSize);
                    }

                    var latGlyphs = GenerateBatch(exe, tmp, cfg.LatinFontPath, [0x30, 0x31, 0x38, 0x41, 0x5B, 0x5D, 0x3A], cfg.CjkSize, pxr, 1, "cal_lat", ct: ct);
                    var digSpans = new[] { 0x30, 0x31, 0x38 }.Where(latGlyphs.ContainsKey).Select(c => MeasureInkSpan(latGlyphs[c])).Where(s => s.H > 5).ToList();
                    if (digSpans.Count == 0)
                        return (false, "西文字体缺少数字校准样字（0/1/8），将使用默认排版参数。");

                    double digH = digSpans.Average(s => s.H);
                    double targetDigH = cjkH * 0.855;
                    double rawLatSize = Math.Clamp(Math.Round(cfg.CjkSize * (targetDigH / digH), 1), cfg.CjkSize * 0.88, cfg.CjkSize * 1.22);
                    double newLatSize = OpenTypeTypography.OptimizeAdvanceSize(cfg.LatinFontPath, rawLatSize, cfg.CjkSize);
                    double effectiveShiftX = cfg.PxRange * 0.5 + (cfg.OriginShiftX - 6.0);
                    int autoVanPad = Math.Clamp((int)Math.Round(effectiveShiftX - 4.0), 0, 8);

                    var latScaled = GenerateBatch(exe, tmp, cfg.LatinFontPath, [0x30, 0x38, 0x5B, 0x5D, 0x3A], newLatSize, pxr, 1, "cal_lat2", ct: ct);
                    var dig2 = new[] { 0x30, 0x38 }.Where(latScaled.ContainsKey).Select(c => MeasureInkSpan(latScaled[c])).Where(s => s.H > 5).ToList();
                    double digCtr2 = dig2.Count > 0 ? dig2.Average(s => (s.Top + s.Bot) * 0.5) : cjkCtr;
                    double newLatY = Math.Clamp(Math.Round(cjkCtr - digCtr2, 1), -6.0, 6.0);

                    double newBrkY = cfg.BracketYOffset;
                    if (latScaled.TryGetValue(0x5B, out var brkG))
                    {
                        var bs = MeasureInkSpan(brkG);
                        if (bs.H > 4) newBrkY = Math.Clamp(Math.Round(cjkCtr - (bs.Top + bs.Bot) * 0.5, 1), -6.0, 6.0);
                    }
                    double newColY = cfg.ColonYOffset;
                    if (latScaled.TryGetValue(0x3A, out var colG))
                    {
                        var cs = MeasureInkSpan(colG);
                        if (cs.H > 2) newColY = Math.Clamp(Math.Round(cjkCtr - (cs.Top + cs.Bot) * 0.5, 1), -8.0, 4.0);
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
        catch (Exception ex)
        {
            Progress = 0f;
            StatusText = $"校准跳过: {ex.Message}";
            return (false, $"校准跳过：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
            if (Progress > 0f) Progress = 1.0f;
        }
    }

    private static (double H, double Ctr) MeasureVanillaCjkReference(double targetCjkSize)
    {
        double fallbackScale = targetCjkSize / 48.0;
        double fallbackH = 33.0 * fallbackScale;
        double fallbackCtr = -19.5 * fallbackScale;
        try
        {
            var dataMgr = IDataManager.Instance();
            var fdtFile = dataMgr.GetFile("common/font/chnaxis_360.fdt");
            if (fdtFile == null || fdtFile.Data.Length < 64) return (fallbackH, fallbackCtr);

            var glyphs = ParseFdtGlyphs(fdtFile.Data, out int ftOff, out _, out _, out _);
            float origPts = BitConverter.ToSingle(fdtFile.Data, ftOff + 20);
            int origAsc   = BitConverter.ToInt32(fdtFile.Data, ftOff + 28);
            if (origPts < 1f) origPts = 36f;
            double scale = targetCjkSize / origPts;

            var pages = new byte[20][];
            int[] samples = [0x56FD, 0x6C38, 0x6548, 0x65F6];
            var hs = new List<double>();
            var ctrs = new List<double>();
            foreach (var og in glyphs)
            {
                if (!samples.Contains(og.Codepoint)) continue;
                int pg = og.TexIdx / 4, ch = og.TexIdx % 4;
                if (pg < 0 || pg >= pages.Length) continue;
                pages[pg] ??= dataMgr.GetFile($"common/font/font_chn_{pg + 1}.tex")?.Data ?? Array.Empty<byte>();
                int minY = og.H, maxY = -1;
                for (int y = 0; y < og.H; y++)
                    for (int x = 0; x < og.W; x++)
                        if (SampleVanillaTex(pages, pg, ch, og.U + x, og.V + y) >= 128)
                        {
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                            break;
                        }
                if (maxY >= minY)
                {
                    double topRel = (og.YOff + minY - origAsc) * scale;
                    double botRel = (og.YOff + maxY - origAsc) * scale;
                    hs.Add(botRel - topRel + scale);
                    ctrs.Add((topRel + botRel) * 0.5);
                }
            }
            if (hs.Count > 0) return (hs.Average(), ctrs.Average());
        }
        catch { }
        return (fallbackH, fallbackCtr);
    }

    private static (double Top, double Bot, double H) MeasureInkSpan(RenderedGlyph g)
    {
        if (g.W <= 0 || g.H <= 0 || g.Pixels.Length < g.W * g.H * 4) return (0, 0, 0);
        int minY = g.H, maxY = -1;
        for (int y = 0; y < g.H; y++)
        {
            int rowOff = y * g.W * 4;
            for (int x = 0; x < g.W; x++)
            {
                byte r  = g.Pixels[rowOff + x * 4 + 0];
                byte gr = g.Pixels[rowOff + x * 4 + 1];
                byte b  = g.Pixels[rowOff + x * 4 + 2];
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
    /// Unified single-mod builder supporting independent Replace vs Keep-Vanilla (4K AA-EDT)
    /// across all 6 FFXIV font categories.
    /// </summary>
    public async Task<(bool Ok, bool BuiltChnAxis, string Message)> BuildAndDeployAsync(
        MtsdfConfig cfg, bool autoRegisterPenumbra, bool skipChnAxis = false, CancellationToken ct = default)
    {
        if (IsBusy) return (false, false, "正在构建中，请稍候");
        cfg.Sanitize();

        bool needsExe = cfg.RequiresMsdfAtlasGen();
        string? exe = null;
        if (needsExe)
        {
            var (foundExe, searched) = LocateMsdfAtlasGen(cfg);
            exe = foundExe;
            if (exe == null)
            {
                DLog.Warning($"[MtsdfVectorFont] msdf-atlas-gen.exe not found. Searched: {string.Join(" ; ", searched)}");
                return (false, false, "未找到 msdf-atlas-gen.exe，请确保它与模块 DLL 在同一目录或在面板中手动选择");
            }
        }

        if (!skipChnAxis && cfg.ReplaceCjk && (string.IsNullOrWhiteSpace(cfg.CjkFontPath) || !File.Exists(cfg.CjkFontPath)))
            return (false, false, $"中文字体文件不存在: {cfg.CjkFontPath}");
        if (!skipChnAxis && cfg.ReplaceLatin && (string.IsNullOrWhiteSpace(cfg.LatinFontPath) || !File.Exists(cfg.LatinFontPath)))
            return (false, false, $"西文与数字字体文件不存在: {cfg.LatinFontPath}");
        if (cfg.ReplaceHotbarMiedingerMid && (string.IsNullOrWhiteSpace(cfg.HotbarFontPath) || !File.Exists(cfg.HotbarFontPath)))
            return (false, false, $"快捷栏字体文件不存在: {cfg.HotbarFontPath}");
        if (cfg.ReplaceCooldownTrumpGothic && (string.IsNullOrWhiteSpace(cfg.CooldownFontPath) || !File.Exists(cfg.CooldownFontPath)))
            return (false, false, $"技能冷却字体文件不存在: {cfg.CooldownFontPath}");
        if (cfg.ReplaceCurrencyMeidinger && (string.IsNullOrWhiteSpace(cfg.CurrencyFontPath) || !File.Exists(cfg.CurrencyFontPath)))
            return (false, false, $"金币与状态数字字体文件不存在: {cfg.CurrencyFontPath}");
        if (cfg.ReplaceCombatJupiter && (string.IsNullOrWhiteSpace(cfg.CombatFontPath) || !File.Exists(cfg.CombatFontPath)))
            return (false, false, $"战斗伤害与标题字体文件不存在: {cfg.CombatFontPath}");

        string? modRoot = PenumbraBridge.GetModDirectory();
        if (string.IsNullOrWhiteSpace(modRoot))
            return (false, false, "未能获取 Penumbra Mod 目录，请先确保已安装并配置好 Penumbra");

        IsBusy = true;
        Progress = 0.02f;
        StatusText = "正在读取游戏基础字库...";

        try
        {
            var dataMgr = IDataManager.Instance();
            var origChnFdtFile = dataMgr.GetFile("common/font/chnaxis_360.fdt");
            bool isChn = origChnFdtFile != null;
            byte[]? origChnFdt = origChnFdtFile?.Data ?? dataMgr.GetFile("common/font/axis_36.fdt")?.Data;
            if (origChnFdt == null || origChnFdt.Length < 64)
                return (false, false, "无法读取游戏基础字体文件");

            string modOutDir  = Path.Combine(modRoot, cfg.ModFolderName);
            string fontOutDir = Path.Combine(modOutDir, "common", "font");
            Directory.CreateDirectory(fontOutDir);

            // Safety guard: never skip ChnAXIS rebuild if previously generated files are missing on disk
            if (skipChnAxis)
            {
                bool hasExistingChn = isChn
                    ? File.Exists(Path.Combine(fontOutDir, "chnaxis_360.fdt")) && File.Exists(Path.Combine(fontOutDir, "font_chn_1.tex"))
                    : File.Exists(Path.Combine(fontOutDir, "axis_36.fdt")) && File.Exists(Path.Combine(fontOutDir, "font1.tex"));
                if (!hasExistingChn)
                    skipChnAxis = false;
            }

            // Read vanilla ChnAXIS/AXIS textures only when rebuilding that section
            byte[][] chnVanillaPages = Array.Empty<byte[]>();
            if (!skipChnAxis)
            {
                int maxVanillaTex = isChn ? 20 : 7;
                string texFmt = isChn ? "common/font/font_chn_{0}.tex" : "common/font/font{0}.tex";
                chnVanillaPages = new byte[maxVanillaTex][];
                for (int p = 0; p < maxVanillaTex; p++)
                    chnVanillaPages[p] = dataMgr.GetFile(string.Format(texFmt, p + 1))?.Data ?? Array.Empty<byte>();
            }

            // Read vanilla standard font pool (font1..7.tex + non-ChnAXIS master FDTs)
            var stdVanillaPages = new byte[7][];
            for (int p = 0; p < 7; p++)
                stdVanillaPages[p] = dataMgr.GetFile($"common/font/font{p + 1}.tex")?.Data ?? Array.Empty<byte>();

            var vanMasterFdts = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var fn in new[] { "miedingermid_36.fdt", "meidinger_40.fdt", "trumpgothic_68.fdt", "jupiter_46.fdt", "jupiter_90.fdt" })
            {
                var f = dataMgr.GetFile($"common/font/{fn}");
                if (f != null && f.Data.Length >= 64) vanMasterFdts[fn] = f.Data;
            }

            string workDir = CreateSafeAsciiWorkDir("mtsdf_build");
            try
            {
                var sw = Stopwatch.StartNew();
                var modFiles = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int chnPagesCnt = 0, vecCnt = 0, vanCnt = 0;
                bool builtChn = !skipChnAxis;

                if (!skipChnAxis)
                {
                    (chnPagesCnt, vecCnt, vanCnt) = await Task.Run(() =>
                        RunChnAxisBuild(exe, workDir, modOutDir, cfg, origChnFdt, chnVanillaPages, isChn, ct), ct);
                }

                // Register ChnAXIS/AXIS files (newly built or preserved existing)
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
                else
                {
                    foreach (var fn in new[] { "axis_12.fdt", "axis_14.fdt", "axis_18.fdt", "axis_36.fdt", "axis_96.fdt" })
                        if (File.Exists(Path.Combine(fontOutDir, fn)))
                            modFiles[$"common/font/{fn}"] = $@"common\font\{fn}";
                    var existingAxisTex = Directory.GetFiles(fontOutDir, "font?.tex").OrderBy(p => p).ToList();
                    chnPagesCnt = existingAxisTex.Count;
                    foreach (var tp in existingAxisTex)
                    {
                        string tn = Path.GetFileName(tp).ToLowerInvariant();
                        modFiles[$"common/font/{tn}"] = $@"common\font\{tn}";
                    }
                }

                // Unified non-ChnAXIS pool (MiedingerMid, Meidinger, TrumpGothic, Jupiter_46, Jupiter_90)
                Progress = skipChnAxis ? 0.20f : 0.78f;
                StatusText = "正在构建快捷栏、冷却、货币与战斗标题字库...";
                int startStdIdx = isChn ? 0 : chnPagesCnt;
                int maxStdPages = isChn ? CN_MAX_STD_PAGE : 7;
                int stdPagesCnt = await Task.Run(() =>
                    RunStdFontPoolBuild(exe, workDir, modOutDir, cfg, vanMasterFdts, stdVanillaPages, startStdIdx, maxStdPages, modFiles, ct), ct);

                string shDir = Path.Combine(modOutDir, "shader", "sm5", "shcd");
                if (cfg.IncludeShcdInMod)
                {
                    Progress = 0.93f;
                    StatusText = "正在编译并导出着色器文件...";
                    Dx11ShaderHotSwap.ExportShcdFiles(cfg, shDir);
                    foreach (var s in new[] { "fontps.shcd", "fontembossps.shcd", "fonthighlightps.shcd", "fontedgeps.shcd", "fontglareps.shcd" })
                        modFiles[$"shader/sm5/shcd/{s}"] = $@"shader\sm5\shcd\{s}";
                    if (cfg.SubpixelFontVertexPositioning)
                    {
                        foreach (var s in new[] { "fontvs.shcd", "fontembossvs.shcd", "fonthighlightvs.shcd", "fontedgevs.shcd", "fontglarevs.shcd" })
                            modFiles[$"shader/sm5/shcd/{s}"] = $@"shader\sm5\shcd\{s}";
                    }
                }

                // Deterministic cleanup of stale .fdt / .tex / .shcd files left over from earlier builds
                CleanupStaleModFiles(modOutDir, modFiles.Values);

                string DescribeFont(bool rep, string path) => rep ? Path.GetFileNameWithoutExtension(path) : "Vanilla";
                var meta = new
                {
                    FileVersion = 4,
                    Identifier  = "a7e4f801-4c9b-42d0-9b3e-8d1a4c240001",
                    LastWrite   = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
                    Name        = "FFXIV 4K MTSDF Vector Font (Unified Engine)",
                    Author      = "MtsdfVectorFont DR Module + msdf-atlas-gen",
                    Description = $"Unified 4K GPU MTSDF (CJK={DescribeFont(cfg.ReplaceCjk, cfg.CjkFontPath)}, Latin={DescribeFont(cfg.ReplaceLatin, cfg.LatinFontPath)}, Hotbar={DescribeFont(cfg.ReplaceHotbarMiedingerMid, cfg.HotbarFontPath)}, CD={DescribeFont(cfg.ReplaceCooldownTrumpGothic, cfg.CooldownFontPath)}, Currency={DescribeFont(cfg.ReplaceCurrencyMeidinger, cfg.CurrencyFontPath)}, Combat={DescribeFont(cfg.ReplaceCombatJupiter, cfg.CombatFontPath)}), Chn={chnPagesCnt} pages, Std={stdPagesCnt} pages.",
                    Version     = "3.1.1",
                    ModTags     = new[] { "Ui", "Font", "MTSDF", "4K" },
                    DefaultData = new { Files = modFiles }
                };
                File.WriteAllText(Path.Combine(modOutDir, "meta.json"),
                    JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

                Progress = 0.97f;
                string finalMsg = skipChnAxis
                    ? $"快速更新完成（耗时 {sw.Elapsed.TotalSeconds:F1}s · 界面与战斗字库 {stdPagesCnt} 页），重启游戏生效。"
                    : $"构建完成（耗时 {sw.Elapsed.TotalSeconds:F1}s · {vecCnt} 自定义矢量 + {vanCnt} 原版字形/符号 · 主字库 {chnPagesCnt} 页 / 扩展 {stdPagesCnt} 页），重启游戏生效。";

                if (autoRegisterPenumbra)
                {
                    StatusText = "正在自动注册并启用至 Penumbra...";
                    string? extraNotice = await IFramework.Instance().RunOnFrameworkThread(() =>
                    {
                        var (_, ipcMsg) = PenumbraBridge.RegisterAndEnableMod(cfg.ModFolderName, 50, syncDefaultCollection: cfg.IncludeShcdInMod);
                        if (!string.IsNullOrWhiteSpace(cfg.CombatModFolderName) &&
                            !cfg.CombatModFolderName.Equals(cfg.ModFolderName, StringComparison.OrdinalIgnoreCase))
                        {
                            PenumbraBridge.DisableModIfPresent(cfg.CombatModFolderName);
                        }
                        return "\n主字库：" + ipcMsg;
                    });
                    if (!string.IsNullOrWhiteSpace(extraNotice))
                        finalMsg += extraNotice;
                }

                Progress = 1.0f;
                StatusText = finalMsg;
                return (true, builtChn, finalMsg);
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
            return (false, false, "已取消构建");
        }
        catch (Exception ex)
        {
            StatusText = $"构建失败: {ex.Message}";
            DLog.Error($"[MtsdfVectorFont] BuildAndDeployAsync failed: {ex}");
            return (false, false, $"构建失败: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static void CleanupStaleModFiles(string modOutDir, IEnumerable<string> expectedValues)
    {
        var expected = new HashSet<string>(expectedValues.Select(v => v.Replace('/', '\\')), StringComparer.OrdinalIgnoreCase);

        void CleanDir(string subDir, string[] exts)
        {
            string fullDir = Path.Combine(modOutDir, subDir);
            if (!Directory.Exists(fullDir)) return;
            foreach (var fp in Directory.EnumerateFiles(fullDir))
            {
                string ext = Path.GetExtension(fp).ToLowerInvariant();
                if (!exts.Contains(ext)) continue;
                string rel = Path.GetRelativePath(modOutDir, fp).Replace('/', '\\');
                if (!expected.Contains(rel))
                {
                    try { File.Delete(fp); }
                    catch (Exception ex) { DLog.Warning($"[MtsdfVectorFont] Cleanup stale file {rel} failed: {ex.Message}"); }
                }
            }
        }

        CleanDir(Path.Combine("common", "font"), [".fdt", ".tex"]);
        CleanDir(Path.Combine("shader", "sm5", "shcd"), [".shcd"]);
    }

    // ------------------------------------------------------------------------
    // Part 1: ChnAXIS / AXIS Unified Builder (All 4 Replace/Vanilla Combinations)
    // ------------------------------------------------------------------------
    private (int PageCount, int VecCount, int VanCount) RunChnAxisBuild(
        string? msdfExe, string workDir, string modOutDir, MtsdfConfig cfg,
        byte[] origFdt, byte[][] vanillaPages, bool isChn, CancellationToken ct)
    {
        string fontOutDir = Path.Combine(modOutDir, "common", "font");
        Directory.CreateDirectory(fontOutDir);

        var origGlyphs = ParseFdtGlyphs(origFdt, out int ftOff, out int ktOff, out int gcnt, out int kcnt);
        float origPts  = BitConverter.ToSingle(origFdt, ftOff + 20);
        int origLineH  = BitConverter.ToInt32(origFdt, ftOff + 24);
        int origAscent = BitConverter.ToInt32(origFdt, ftOff + 28);
        if (origPts < 1f) origPts = 36f;

        int pxRange = (int)Math.Round(cfg.PxRange);
        int maxChnPages = isChn ? 20 : 7;

        var pages = new List<AtlasPage>();
        AtlasPage GetOrAlloc(int rw, int rh, out int px, out int py)
        {
            if (pages.Count == 0 || !pages[^1].TryAlloc(rw, rh, out px, out py))
            {
                if (pages.Count >= maxChnPages)
                    throw new InvalidOperationException($"超过 FF14 最大 {maxChnPages} 张字库贴图上限");
                var np = new AtlasPage(pages.Count, ATLAS_SIZE);
                pages.Add(np);
                if (!np.TryAlloc(rw, rh, out px, out py))
                    throw new InvalidOperationException($"字形 {rw}x{rh} 无法放入空贴图");
                return np;
            }
            return pages[^1];
        }

        string[] fdtNames = isChn
            ? ["chnaxis_120.fdt", "chnaxis_140.fdt", "chnaxis_180.fdt", "chnaxis_360.fdt"]
            : ["axis_12.fdt", "axis_14.fdt", "axis_18.fdt", "axis_36.fdt", "axis_96.fdt"];

        string cleanPat = isChn ? "font_chn_*.tex" : "font?.tex";
        void WriteChnOutputs(byte[] outFdt)
        {
            foreach (var fn in fdtNames)
                File.WriteAllBytes(Path.Combine(fontOutDir, fn), outFdt);
            foreach (var old in Directory.GetFiles(fontOutDir, cleanPat))
                try { File.Delete(old); } catch { }
            foreach (var pg in pages)
            {
                string tn = isChn ? $"font_chn_{pg.Index + 1}.tex" : $"font{pg.Index + 1}.tex";
                pg.WriteFfxivTexBgra8(Path.Combine(fontOutDir, tn));
            }
        }

        // Case A: Keep BOTH CJK and Latin as native FFXIV shapes (4K AA-EDT SDF, zero msdf-atlas-gen needed!)
        if (!cfg.ReplaceCjk && !cfg.ReplaceLatin)
        {
            Progress = 0.15f;
            StatusText = "正在将原版主字库转换为高清矢量字形...";
            ct.ThrowIfCancellationRequested();

            var vanFdt = BuildVanillaAaEdtFace(
                origFdt, vanillaPages, GetOrAlloc, ATLAS_SIZE, pxRange, supersample: 2,
                preserveMonoPredicate: cp => ShouldPreserveVanilla(cp, cfg),
                packMono3Channel: true,
                onProgress: frac => Progress = 0.15f + 0.58f * frac,
                ct: ct);

            WriteChnOutputs(vanFdt);
            return (pages.Count, 0, gcnt);
        }

        // Mixed or both custom cases
        bool keepVanillaBase = !cfg.ReplaceCjk; // Case B: Keep Vanilla CJK + Replace Latin
        double cjkSize  = keepVanillaBase ? origPts : cfg.CjkSize;
        double fbScale  = keepVanillaBase ? 1.0 : (cjkSize / origPts);
        double latScale = keepVanillaBase ? (origPts / cfg.CjkSize) : 1.0;
        double latSize  = cfg.LatinSize * latScale;
        int lineH       = keepVanillaBase ? origLineH : (int)Math.Round(64.0 * (cjkSize / 48.0));

        var latinSet = new HashSet<int>();
        var cjkSet   = new HashSet<int>();
        foreach (var og in origGlyphs)
        {
            if (og.Codepoint >= 0x20 && !ShouldPreserveVanilla(og.Codepoint, cfg))
            {
                if (PreferLatin(og.Codepoint))
                {
                    if (cfg.ReplaceLatin) latinSet.Add(og.Codepoint);
                }
                else if (cfg.ReplaceCjk)
                {
                    cjkSet.Add(og.Codepoint);
                }
            }
        }

        var latinMap = new Dictionary<int, RenderedGlyph>();
        if (cfg.ReplaceLatin && latinSet.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            Progress = 0.10f;
            StatusText = $"正在生成西文字形 ({latinSet.Count} 字)...";
            latinMap = GenerateBatch(msdfExe!, workDir, cfg.LatinFontPath, latinSet.OrderBy(x => x).ToList(), latSize, pxRange, 1, "lat", ct: ct);
            if (cfg.ReplaceCjk)
            {
                foreach (int cp in latinSet)
                    if (!latinMap.ContainsKey(cp)) cjkSet.Add(cp);
            }
        }

        var cjkMap = new Dictionary<int, RenderedGlyph>();
        if (cfg.ReplaceCjk && cjkSet.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            Progress = 0.20f;
            StatusText = $"正在多线程生成中文字库 ({cjkSet.Count} 字)...";
            cjkMap = GenerateBatch(msdfExe!, workDir, cfg.CjkFontPath, cjkSet.OrderBy(x => x).ToList(), cjkSize, pxRange, 1, "cjk",
                (done, total) => { Progress = 0.20f + 0.45f * ((float)done / Math.Max(1, total)); }, ct);
        }

        ct.ThrowIfCancellationRequested();
        Progress = 0.68f;
        StatusText = "正在转换原版保留字形并打包 4K 图集...";

        int ascent;
        if (keepVanillaBase)
        {
            ascent = origAscent;
        }
        else
        {
            var cjkCenterSpans = new[] { 0x56FD, 0x6C38, 0x6548, 0x65F6, 0x6211, 0x4E2D }
                .Where(cjkMap.ContainsKey)
                .Select(c => MeasureInkSpan(cjkMap[c]))
                .Where(s => s.H > 5)
                .ToList();
            ascent = cjkCenterSpans.Count > 0
                ? Math.Clamp(
                    (int)Math.Round(lineH * 0.5 - cjkCenterSpans.Average(s => (s.Top + s.Bot) * 0.5)),
                    (int)Math.Round(lineH * 0.65),
                    (int)Math.Round(lineH * 0.90))
                : (int)Math.Round(51.0 * (cjkSize / 48.0));
        }

        double effectiveShiftX = (pxRange * 0.5 + (cfg.OriginShiftX - 6.0)) * latScale;
        int autoVanPad = Math.Clamp((int)Math.Round(effectiveShiftX - 4.0) + (cfg.VanillaLeftPad - 2), 0, 12);

        var newFdt = (byte[])origFdt.Clone();
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 16), (ushort)ATLAS_SIZE);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 18), (ushort)ATLAS_SIZE);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 20), (float)cjkSize);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 24), lineH);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 28), ascent);

        // Precompute fallback vanilla AA-EDT SDFs in parallel for any non-preserved glyph not supplied by custom fonts
        var vanSdfPrecomp = new (byte[]? Rgba, int OutW, int OutH, int PadTop, int BakedY)[gcnt];
        Parallel.For(0, gcnt, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var og = origGlyphs[i];
            int cp = og.Codepoint;
            if (cp >= 0 && ShouldPreserveVanilla(cp, cfg)) return;
            if (cp >= 0 && (latinMap.ContainsKey(cp) || cjkMap.ContainsKey(cp))) return;
            int ss = (cp >= 0 && PreferLatin(cp)) ? 3 : 2;
            var rgba = VanillaGlyphToSdfRgba(vanillaPages, og, supersample: ss, fbScale, pxRange, out int ow, out int oh, out int pt, out int by);
            vanSdfPrecomp[i] = (rgba, ow, oh, pt, by);
        });

        var slotKeys      = new int[gcnt];
        var packedResults = new Dictionary<int, (ushort ti, ushort u, ushort v, byte w, byte h, sbyte xo, sbyte yo)>();
        var mtsdfJobs     = new List<(int Key, int Cw, int Ch, double ShiftX, double ShiftY, sbyte OutXo, sbyte OutYo, RenderedGlyph Rg)>();
        var vanSdfJobs    = new List<(int Key, int Cw, int Ch, sbyte OutXo, sbyte OutYo, byte[] Rgba)>();
        var monoJobs      = new List<(int Key, int Cw, int Ch, sbyte OutXo, sbyte OutYo, byte[] Alpha)>();
        var emptyJobs     = new List<(int Key, sbyte OutXo)>();
        var latinAvail    = new Dictionary<int, (uint RawCp, ushort Sjis)>();
        var cjkAvail      = new Dictionary<int, (uint RawCp, ushort Sjis)>();
        var seenCpKey     = new Dictionary<int, int>();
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
                        (cp == ':' ? cfg.ColonYOffset :
                        (cp is '[' or ']' or '(' or ')' or '{' or '}') ? cfg.BracketYOffset : cfg.LatinYOffset) * latScale;
                    double exactPosY = ascent + rg.ExactTopPx + optY;
                    int rawYTop = (int)Math.Floor(exactPosY);
                    sbyte outYo = rawYTop < 0 ? (sbyte)Math.Clamp(rawYTop, -128, 127) : (sbyte)0;
                    double blitShiftY = exactPosY - outYo;
                    int ch = Math.Clamp((int)Math.Ceiling(blitShiftY + rg.H), 1, 255);
                    sbyte outXo = (sbyte)Math.Clamp(advPx - cw, -128, 127);
                    mtsdfJobs.Add((key, cw, ch, exactPosX, blitShiftY, outXo, outYo, rg));
                }
            }
            else if (cp >= 0 && ShouldPreserveVanilla(cp, cfg))
            {
                // Preserved PUA icons & decorative symbols: 1:1 lossless monochrome on 3-channel G/B/A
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
            else
            {
                // Kept-vanilla text glyph (or glyph missing from custom font): 4K AA-EDT SDF on ch=0!
                cntVan++;
                var vp = vanSdfPrecomp[i];
                if (vp.Rgba != null)
                {
                    sbyte outXo = (sbyte)Math.Clamp((int)Math.Round((og.W + og.XOff) * fbScale) - vp.OutW, -128, 127);
                    sbyte outYo = (sbyte)Math.Clamp((int)Math.Round(og.YOff * fbScale) - vp.BakedY - vp.PadTop, -128, 127);
                    vanSdfJobs.Add((key, vp.OutW, vp.OutH, outXo, outYo, vp.Rgba));
                }
                else
                {
                    int advPx = (int)Math.Round((og.W + og.XOff) * fbScale);
                    emptyJobs.Add((key, (sbyte)Math.Clamp(advPx - 1, -128, 127)));
                }
            }
        }

        // Pack 1 shared 4x4 zero-alpha slot for all empty/whitespace glyphs
        var blankPg = GetOrAlloc(4, 4, out int bpx, out int bpy);
        ushort blankTi = (ushort)(blankPg.Index * 4 + 3);
        ushort blankU  = (ushort)(bpx + 1), blankV = (ushort)(bpy + 1);
        foreach (var ej in emptyJobs)
            packedResults[ej.Key] = (blankTi, blankU, blankV, 1, 1, ej.OutXo, 0);

        // Pack custom MTSDF glyphs (ch = 0)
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

        // Pack kept-vanilla / fallback AA-EDT SDF glyphs (ch = 0)
        vanSdfJobs.Sort((a, b) =>
        {
            int c = b.Ch.CompareTo(a.Ch);
            return c != 0 ? c : b.Cw.CompareTo(a.Cw);
        });
        foreach (var vj in vanSdfJobs)
        {
            var pg = GetOrAlloc(vj.Cw + 4, vj.Ch + 4, out int px, out int py);
            int dstX = px + 2, dstY = py + 2;
            pg.BlitRgbaAsBgra(vj.Rgba, vj.Cw, vj.Ch, dstX, dstY, vj.Cw, vj.Ch);
            packedResults[vj.Key] = ((ushort)(pg.Index * 4 + 0), (ushort)dstX, (ushort)dstY, (byte)vj.Cw, (byte)vj.Ch, vj.OutXo, vj.OutYo);
        }

        // Pack preserved monochrome vanilla symbols 3-per-box (G=1, B=2, A=3)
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

        // Rebuild sorted FFXIV knhd kerning table
        var mergedKerns = new List<FdtKernEntry>();
        if (keepVanillaBase && ktOff > 0 && ktOff + 16 < origFdt.Length)
        {
            int kOff = ktOff + 16;
            for (int k = 0; k < kcnt && kOff + 16 <= origFdt.Length; k++, kOff += 16)
            {
                uint r1 = BitConverter.ToUInt32(origFdt, kOff + 0);
                uint r2 = BitConverter.ToUInt32(origFdt, kOff + 4);
                int c1 = DecodeFdtUtf8(r1), c2 = DecodeFdtUtf8(r2);
                int ro = BitConverter.ToInt32(origFdt, kOff + 12);
                if (!latinAvail.ContainsKey(c1) && !latinAvail.ContainsKey(c2) && ro != 0)
                    mergedKerns.Add(new FdtKernEntry(r1, r2, BitConverter.ToUInt16(origFdt, kOff + 8), BitConverter.ToUInt16(origFdt, kOff + 10), ro));
            }
        }
        else if (!cfg.ReplaceLatin && ktOff > 0 && ktOff + 16 < origFdt.Length)
        {
            int kOff = ktOff + 16;
            for (int k = 0; k < kcnt && kOff + 16 <= origFdt.Length; k++, kOff += 16)
            {
                uint r1 = BitConverter.ToUInt32(origFdt, kOff + 0);
                uint r2 = BitConverter.ToUInt32(origFdt, kOff + 4);
                int c1 = DecodeFdtUtf8(r1), c2 = DecodeFdtUtf8(r2);
                int ro = (int)Math.Round(BitConverter.ToInt32(origFdt, kOff + 12) * fbScale);
                if (!cjkAvail.ContainsKey(c1) && !cjkAvail.ContainsKey(c2) && ro != 0)
                    mergedKerns.Add(new FdtKernEntry(r1, r2, BitConverter.ToUInt16(origFdt, kOff + 8), BitConverter.ToUInt16(origFdt, kOff + 10), ro));
            }
        }
        if (cjkAvail.Count > 0)
            mergedKerns.AddRange(OpenTypeTypography.ExtractKerningPairs(cfg.CjkFontPath, cjkAvail, cjkSize));
        if (latinAvail.Count > 0)
            mergedKerns.AddRange(OpenTypeTypography.ExtractKerningPairs(cfg.LatinFontPath, latinAvail, latSize));

        newFdt = OpenTypeTypography.WithSortedKerning(newFdt, ftOff, gcnt, mergedKerns);
        WriteChnOutputs(newFdt);
        return (pages.Count, cntVec, cntVan);
    }

    // ------------------------------------------------------------------------
    // Part 2: Non-ChnAXIS Unified Pool (font1..2.tex + font_lobby1..2.tex)
    //   Covers MiedingerMid, Meidinger, TrumpGothic, Jupiter_46, Jupiter_90
    // ------------------------------------------------------------------------
    private sealed record StdFaceSpec(
        string Tag,
        double TargetPts,
        int    TargetLineH,
        int    TargetAscent,
        double TargetInkH,
        double TargetInkCtrY,
        int    FallbackSupersample,
        int[]? ExtraCodepoints = null,
        (int C1, int C2, int Off)[]? FallbackKerns = null);

    private int RunStdFontPoolBuild(
        string? msdfExe, string workDir, string modOutDir, MtsdfConfig cfg,
        Dictionary<string, byte[]> vanMasterFdts, byte[][] vanFontPages,
        int startPageIndex, int maxTotalPages,
        SortedDictionary<string, string> modFiles, CancellationToken ct)
    {
        string fontOutDir = Path.Combine(modOutDir, "common", "font");
        int pxRange = (int)Math.Round(cfg.PxRange);

        var stdPages = new List<AtlasPage>();
        AtlasPage AllocStd(int w, int h, out int px, out int py)
        {
            if (stdPages.Count == 0 || !stdPages[^1].TryAlloc(w, h, out px, out py))
            {
                int nextIdx = startPageIndex + stdPages.Count;
                if (nextIdx >= maxTotalPages)
                    throw new InvalidOperationException($"非中文字体贴图超过游戏上限 ({maxTotalPages} 页)，请适当降低部分自定义字体或减少替换项。");
                var np = new AtlasPage(nextIdx, ATLAS_SIZE);
                stdPages.Add(np);
                if (!np.TryAlloc(w, h, out px, out py))
                    throw new InvalidOperationException($"字形 {w}x{h} 无法放入空贴图");
                return np;
            }
            return stdPages[^1];
        }

        // Single shared 4x4 zero-alpha blank slot for all empty/whitespace glyphs in this pool
        var blankPg = AllocStd(4, 4, out int bpx, out int bpy);
        ushort sharedBlankTi = (ushort)(blankPg.Index * 4 + 3);
        ushort sharedBlankU  = (ushort)(bpx + 1), sharedBlankV = (ushort)(bpy + 1);

        // 1. MiedingerMid (Hotbar keybinds & small HUD numbers)
        if (vanMasterFdts.TryGetValue("miedingermid_36.fdt", out var origMm))
        {
            ct.ThrowIfCancellationRequested();
            var spec = new StdFaceSpec("mm", 48.0, 59, 45, 34.0, 27.7, FallbackSupersample: 4);
            byte[] fdt = cfg.ReplaceHotbarMiedingerMid
                ? BuildCustomOrVanillaStdFace(msdfExe!, workDir, origMm, vanFontPages, cfg.HotbarFontPath, spec, pxRange, AllocStd, sharedBlankTi, sharedBlankU, sharedBlankV, ct)
                : BuildVanillaAaEdtFace(origMm, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, spec.FallbackSupersample, null, false, null, ct, sharedBlankTi, sharedBlankU, sharedBlankV);

            File.WriteAllBytes(Path.Combine(fontOutDir, "miedingermid_36.fdt"), fdt);
            foreach (var sz in new[] { "10", "12", "14", "18", "36" })
            {
                modFiles[$"common/font/miedingermid_{sz}.fdt"]       = @"common\font\miedingermid_36.fdt";
                modFiles[$"common/font/miedingermid_{sz}_lobby.fdt"] = @"common\font\miedingermid_36.fdt";
            }
        }

        // 2. Meidinger (Currency & status bar numbers)
        if (vanMasterFdts.TryGetValue("meidinger_40.fdt", out var origMeid))
        {
            ct.ThrowIfCancellationRequested();
            var spec = new StdFaceSpec("meid", 48.0, 58, 43, 34.2, 25.5, FallbackSupersample: 4);
            byte[] fdt = cfg.ReplaceCurrencyMeidinger
                ? BuildCustomOrVanillaStdFace(msdfExe!, workDir, origMeid, vanFontPages, cfg.CurrencyFontPath, spec, pxRange, AllocStd, sharedBlankTi, sharedBlankU, sharedBlankV, ct)
                : BuildVanillaAaEdtFace(origMeid, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, spec.FallbackSupersample, null, false, null, ct, sharedBlankTi, sharedBlankU, sharedBlankV);

            File.WriteAllBytes(Path.Combine(fontOutDir, "meidinger_40.fdt"), fdt);
            foreach (var sz in new[] { "16", "20", "40" })
            {
                modFiles[$"common/font/meidinger_{sz}.fdt"]       = @"common\font\meidinger_40.fdt";
                modFiles[$"common/font/meidinger_{sz}_lobby.fdt"] = @"common\font\meidinger_40.fdt";
            }
        }

        // 3. TrumpGothic (Skill cooldown & countdown numbers)
        if (vanMasterFdts.TryGetValue("trumpgothic_68.fdt", out var origTg))
        {
            ct.ThrowIfCancellationRequested();
            var spec = new StdFaceSpec("tg", 68.0, 84, 68, 53.0, 41.0, FallbackSupersample: 3);
            byte[] fdt = cfg.ReplaceCooldownTrumpGothic
                ? BuildCustomOrVanillaStdFace(msdfExe!, workDir, origTg, vanFontPages, cfg.CooldownFontPath, spec, pxRange, AllocStd, sharedBlankTi, sharedBlankU, sharedBlankV, ct)
                : BuildVanillaAaEdtFace(origTg, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, spec.FallbackSupersample, null, false, null, ct, sharedBlankTi, sharedBlankU, sharedBlankV);

            File.WriteAllBytes(Path.Combine(fontOutDir, "trumpgothic_68.fdt"), fdt);
            foreach (var sz in new[] { "184", "23", "34", "68" })
            {
                modFiles[$"common/font/trumpgothic_{sz}.fdt"]       = @"common\font\trumpgothic_68.fdt";
                modFiles[$"common/font/trumpgothic_{sz}_lobby.fdt"] = @"common\font\trumpgothic_68.fdt";
            }
        }

        // 4. Jupiter 16/20/23/46 (Uniformly overridden across all sizes — no FlyText hook needed!)
        if (vanMasterFdts.TryGetValue("jupiter_46.fdt", out var origJ46))
        {
            ct.ThrowIfCancellationRequested();
            var spec = new StdFaceSpec("j46", 46.0, 70, 52, 35.0, 32.0, FallbackSupersample: 3);
            byte[] fdt = cfg.ReplaceCombatJupiter
                ? BuildCustomOrVanillaStdFace(msdfExe!, workDir, origJ46, vanFontPages, cfg.CombatFontPath, spec, pxRange, AllocStd, sharedBlankTi, sharedBlankU, sharedBlankV, ct)
                : BuildVanillaAaEdtFace(origJ46, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, spec.FallbackSupersample, null, false, null, ct, sharedBlankTi, sharedBlankU, sharedBlankV);

            File.WriteAllBytes(Path.Combine(fontOutDir, "jupiter_46.fdt"), fdt);
            foreach (var sz in new[] { "16", "20", "23", "46" })
            {
                modFiles[$"common/font/jupiter_{sz}.fdt"]       = @"common\font\jupiter_46.fdt";
                modFiles[$"common/font/jupiter_{sz}_lobby.fdt"] = @"common\font\jupiter_46.fdt";
            }
        }

        // 5. JupiterLarge 45/90 (Uniformly overridden across both sizes — includes comma & period!)
        if (vanMasterFdts.TryGetValue("jupiter_90.fdt", out var origJ90))
        {
            ct.ThrowIfCancellationRequested();
            (int C1, int C2, int Off)[] kerns90 =
            [
                (',', ',', -4), (',', '.', -4), (',', '1', -12),
                ('.', ',', -4), ('.', '.', -4), ('.', '1', -12),
                ('0', ',', -1), ('0', '.', -1),
                ('4', ',', -4), ('4', '.', -4),
                ('7', ',',  1), ('7', '.',  1),
                ('9', ',', -1), ('9', '.', -1),
            ];
            var spec = new StdFaceSpec("j90", 90.0, 104, 80, 68.0, 44.0, FallbackSupersample: 2,
                ExtraCodepoints: [0x2C, 0x2E], FallbackKerns: kerns90);
            byte[] fdt = cfg.ReplaceCombatJupiter
                ? BuildCustomOrVanillaStdFace(msdfExe!, workDir, origJ90, vanFontPages, cfg.CombatFontPath, spec, pxRange, AllocStd, sharedBlankTi, sharedBlankU, sharedBlankV, ct)
                : BuildVanillaAaEdtFace(origJ90, vanFontPages, AllocStd, ATLAS_SIZE, pxRange, spec.FallbackSupersample, null, false, null, ct, sharedBlankTi, sharedBlankU, sharedBlankV);

            File.WriteAllBytes(Path.Combine(fontOutDir, "jupiter_90.fdt"), fdt);
            foreach (var sz in new[] { "45", "90" })
            {
                modFiles[$"common/font/jupiter_{sz}.fdt"]       = @"common\font\jupiter_90.fdt";
                modFiles[$"common/font/jupiter_{sz}_lobby.fdt"] = @"common\font\jupiter_90.fdt";
            }
        }

        // Only remove font?.tex pages owned by this pool (index >= startPageIndex)
        foreach (var old in Directory.GetFiles(fontOutDir, "font?.tex"))
        {
            string stem = Path.GetFileNameWithoutExtension(old);
            if (stem.Length == 5 && char.IsDigit(stem[4]) && (stem[4] - '1') >= startPageIndex)
                try { File.Delete(old); } catch { }
        }
        foreach (var pg in stdPages)
        {
            string tn = $"font{pg.Index + 1}.tex";
            pg.WriteFfxivTexBgra8(Path.Combine(fontOutDir, tn));
            modFiles[$"common/font/{tn}"]                         = $@"common\font\{tn}";
            modFiles[$"common/font/font_lobby{pg.Index + 1}.tex"] = $@"common\font\{tn}";
        }
        return stdPages.Count;
    }

    private static byte[] BuildCustomOrVanillaStdFace(
        string msdfExe, string workDir, byte[] origFdt, byte[][] vanFontPages,
        string fontPath, StdFaceSpec spec, int pxRange, PageAllocDelegate alloc,
        ushort blankTi, ushort blankU, ushort blankV, CancellationToken ct)
    {
        var origGlyphs = ParseFdtGlyphs(origFdt, out int ftOff, out int ktOff, out int gcnt, out int kcnt);
        float origPts = BitConverter.ToSingle(origFdt, ftOff + 20);
        if (origPts < 1f) origPts = (float)spec.TargetPts;
        double fbScale = spec.TargetPts / origPts;

        // Build full glyph slot list (original vanilla glyphs + optional extra codepoints like ',' & '.' for Jupiter_90)
        var slots = new List<(uint RawCp, ushort Sjis, int Cp, FdtGlyph? Orig)>(gcnt + (spec.ExtraCodepoints?.Length ?? 0));
        var existingCps = new HashSet<int>();
        foreach (var og in origGlyphs)
        {
            slots.Add((og.RawCp, og.Sjis, og.Codepoint, og));
            if (og.Codepoint >= 0) existingCps.Add(og.Codepoint);
        }
        if (spec.ExtraCodepoints != null)
        {
            foreach (int ecp in spec.ExtraCodepoints)
            {
                if (existingCps.Add(ecp))
                    slots.Add(((uint)ecp, (ushort)ecp, ecp, null));
            }
        }

        // 1. Auto cap-height calibration so every custom font matches FFXIV's visual digit size!
        double emSize = spec.TargetPts;
        var probeMap = GenerateBatch(msdfExe, workDir, fontPath, [0x30, 0x38, 0x41], spec.TargetPts, pxRange, 1, $"{spec.Tag}_probe", ct: ct);
        var probeSpans = new[] { 0x30, 0x38 }.Where(probeMap.ContainsKey).Select(c => MeasureInkSpan(probeMap[c])).Where(s => s.H > 4).ToList();
        if (probeSpans.Count == 0 && probeMap.TryGetValue(0x41, out var ag))
        {
            var sp = MeasureInkSpan(ag);
            if (sp.H > 4) probeSpans.Add(sp);
        }
        if (probeSpans.Count > 0)
        {
            double inkH = probeSpans.Average(s => s.H);
            emSize = Math.Clamp(Math.Round(spec.TargetPts * (spec.TargetInkH / inkH), 1), spec.TargetPts * 0.78, spec.TargetPts * 1.32);
        }

        // 2. Generate all unique codepoints >= 0x20
        var cps = slots.Select(s => s.Cp).Where(c => c >= 0x20).Distinct().OrderBy(c => c).ToList();
        var glyphMap = GenerateBatch(msdfExe, workDir, fontPath, cps, emSize, pxRange, 1, $"{spec.Tag}_main", ct: ct);

        // 3. Measure vertical ink center for dead-center baseline alignment
        double optY = 0.0;
        var ctrSpans = new[] { 0x30, 0x38 }.Where(glyphMap.ContainsKey).Select(c => MeasureInkSpan(glyphMap[c])).Where(s => s.H > 4).ToList();
        if (ctrSpans.Count == 0 && glyphMap.TryGetValue(0x41, out var ag2))
        {
            var sp = MeasureInkSpan(ag2);
            if (sp.H > 4) ctrSpans.Add(sp);
        }
        if (ctrSpans.Count > 0)
        {
            double measuredCtr = ctrSpans.Average(s => (s.Top + s.Bot) * 0.5);
            optY = Math.Clamp(spec.TargetInkCtrY - (spec.TargetAscent + measuredCtr), -spec.TargetLineH * 0.35, spec.TargetLineH * 0.35);
        }

        // 4. Minimal non-clipping left shift across digits so hotbar/cooldown numbers stay dead-center!
        var digitLefts = new List<double>();
        for (int cp = '0'; cp <= '9'; cp++)
            if (glyphMap.TryGetValue(cp, out var dg) && dg.W > 0 && dg.H > 0)
                digitLefts.Add(dg.ExactLeftPx);
        double extraShiftX = digitLefts.Count > 0
            ? Math.Clamp(-digitLefts.Min(), 0.0, pxRange * 0.5 + 1.0)
            : (pxRange * 0.5);

        // 5. Prepare FDT buffer & precompute vanilla AA-EDT fallback for any glyph missing in custom font
        int outGcnt = slots.Count;
        int newKtOff = ftOff + 32 + outGcnt * 16;
        byte[] newFdt = new byte[newKtOff + 16];
        Buffer.BlockCopy(origFdt, 0, newFdt, 0, Math.Min(origFdt.Length, ftOff + 32));
        BitConverter.TryWriteBytes(newFdt.AsSpan(12), newKtOff);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 4), outGcnt);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 8), 0);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 16), (ushort)ATLAS_SIZE);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 18), (ushort)ATLAS_SIZE);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 20), (float)spec.TargetPts);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 24), spec.TargetLineH);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 28), spec.TargetAscent);
        Encoding.ASCII.GetBytes("knhd").CopyTo(newFdt, newKtOff);
        BitConverter.TryWriteBytes(newFdt.AsSpan(newKtOff + 4), 0);

        var vanFallback = new (byte[]? Rgba, int OutW, int OutH, int PadTop, int BakedY)[outGcnt];
        Parallel.For(0, outGcnt, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var sl = slots[i];
            if (sl.Orig == null) return;
            if (sl.Cp >= 0 && glyphMap.ContainsKey(sl.Cp)) return;
            var rgba = VanillaGlyphToSdfRgba(vanFontPages, sl.Orig, spec.FallbackSupersample, fbScale, pxRange, out int ow, out int oh, out int pt, out int by);
            vanFallback[i] = (rgba, ow, oh, pt, by);
        });

        var customAvail = new Dictionary<int, (uint RawCp, ushort Sjis)>();
        var cache = new Dictionary<int, (ushort ti, ushort u, ushort v, byte w, byte h, sbyte xo, sbyte yo)>();

        for (int i = 0; i < outGcnt; i++)
        {
            var sl = slots[i];
            int o = ftOff + 32 + i * 16;

            if (sl.Cp >= 0 && cache.TryGetValue(sl.Cp, out var cached))
            {
                WriteGlyph(newFdt, o, sl.RawCp, sl.Sjis, cached.ti, cached.u, cached.v, cached.w, cached.h, cached.xo, cached.yo);
                continue;
            }

            ushort outTi, outU, outV; byte outW, outH; sbyte outXo, outYo;

            if (sl.Cp >= 0 && glyphMap.TryGetValue(sl.Cp, out var rg))
            {
                customAvail[sl.Cp] = (sl.RawCp, sl.Sjis);
                int advPx = (int)Math.Round(rg.Advance * emSize);
                if (rg.W > 0 && rg.H > 0)
                {
                    double shiftX = Math.Max(-5.5, rg.ExactLeftPx + extraShiftX);
                    int cw = Math.Clamp((int)Math.Ceiling(shiftX + rg.W), 1, 255);
                    double exactY = spec.TargetAscent + rg.ExactTopPx + optY;
                    int rawYTop = (int)Math.Floor(exactY);
                    outYo = rawYTop < 0 ? (sbyte)Math.Clamp(rawYTop, -128, 127) : (sbyte)0;
                    double shiftY = exactY - outYo;
                    int ch = Math.Clamp((int)Math.Ceiling(shiftY + rg.H), 1, 255);
                    var pg = alloc(cw + 4, ch + 4, out int px, out int py);
                    pg.BlitRgbaAsBgraSubpixel(rg.Pixels, rg.W, rg.H, px + 2, py + 2, cw, ch, shiftX, shiftY);
                    outTi = (ushort)(pg.Index * 4 + 0); outU = (ushort)(px + 2); outV = (ushort)(py + 2);
                    outW = (byte)cw; outH = (byte)ch;
                    outXo = (sbyte)Math.Clamp(advPx - cw, -128, 127);
                }
                else
                {
                    outTi = blankTi; outU = blankU; outV = blankV;
                    outW = 1; outH = 1;
                    outXo = (sbyte)Math.Clamp(advPx - 1, -128, 127); outYo = 0;
                }
            }
            else if (sl.Orig != null && vanFallback[i].Rgba != null)
            {
                // Seamless fallback to vanilla AA-EDT SDF glyph!
                var vf = vanFallback[i];
                var pg = alloc(vf.OutW + 4, vf.OutH + 4, out int px, out int py);
                pg.BlitRgbaAsBgra(vf.Rgba!, vf.OutW, vf.OutH, px + 2, py + 2, vf.OutW, vf.OutH);
                outTi = (ushort)(pg.Index * 4 + 0); outU = (ushort)(px + 2); outV = (ushort)(py + 2);
                outW = (byte)vf.OutW; outH = (byte)vf.OutH;
                outXo = (sbyte)Math.Clamp((int)Math.Round((sl.Orig.W + sl.Orig.XOff) * fbScale) - vf.OutW, -128, 127);
                outYo = (sbyte)Math.Clamp((int)Math.Round(sl.Orig.YOff * fbScale) - vf.BakedY - vf.PadTop, -128, 127);
            }
            else
            {
                // Guaranteed non-zero valid blank entry (never leaves RawCp == 0!)
                int advPx = sl.Orig != null
                    ? (int)Math.Round((sl.Orig.W + sl.Orig.XOff) * fbScale)
                    : (int)Math.Round(spec.TargetPts * 0.28);
                outTi = blankTi; outU = blankU; outV = blankV;
                outW = 1; outH = 1;
                outXo = (sbyte)Math.Clamp(advPx - 1, -128, 127); outYo = 0;
            }

            if (sl.Cp >= 0) cache[sl.Cp] = (outTi, outU, outV, outW, outH, outXo, outYo);
            WriteGlyph(newFdt, o, sl.RawCp, sl.Sjis, outTi, outU, outV, outW, outH, outXo, outYo);
        }

        // Rebuild kerning: OpenType GPOS/kern for custom glyphs + fallback vanilla kerns for untouched pairs
        var kerns = new List<FdtKernEntry>();
        if (ktOff > 0 && ktOff + 16 < origFdt.Length)
        {
            int kOff = ktOff + 16;
            for (int k = 0; k < kcnt && kOff + 16 <= origFdt.Length; k++, kOff += 16)
            {
                uint r1 = BitConverter.ToUInt32(origFdt, kOff + 0);
                uint r2 = BitConverter.ToUInt32(origFdt, kOff + 4);
                int c1 = DecodeFdtUtf8(r1), c2 = DecodeFdtUtf8(r2);
                int ro = (int)Math.Round(BitConverter.ToInt32(origFdt, kOff + 12) * fbScale);
                if (!customAvail.ContainsKey(c1) && !customAvail.ContainsKey(c2) && ro != 0)
                    kerns.Add(new FdtKernEntry(r1, r2, BitConverter.ToUInt16(origFdt, kOff + 8), BitConverter.ToUInt16(origFdt, kOff + 10), ro));
            }
        }
        var otKerns = OpenTypeTypography.ExtractKerningPairs(fontPath, customAvail, emSize);
        if (otKerns.Count > 0)
            kerns.AddRange(otKerns);
        else if (spec.FallbackKerns != null)
        {
            foreach (var (c1, c2, off) in spec.FallbackKerns)
                if (customAvail.ContainsKey(c1) && customAvail.ContainsKey(c2))
                    kerns.Add(new FdtKernEntry((uint)c1, (uint)c2, (ushort)c1, (ushort)c2, off));
        }

        return OpenTypeTypography.WithSortedKerning(newFdt, ftOff, outGcnt, kerns);
    }

    // ------------------------------------------------------------------------
    // Exact Felzenszwalb-Huttenlocher 2D L2 AA-EDT (Vanilla Bitmap -> True GPU SDF)
    // ------------------------------------------------------------------------
    private delegate AtlasPage PageAllocDelegate(int w, int h, out int px, out int py);

    private static byte[] BuildVanillaAaEdtFace(
        byte[] origFdt, byte[][] vanFontPages, PageAllocDelegate alloc,
        int atlasSize, int pxRange, int supersample,
        Func<int, bool>? preserveMonoPredicate = null,
        bool packMono3Channel = false,
        Action<float>? onProgress = null,
        CancellationToken ct = default,
        ushort sharedBlankTi = 0, ushort sharedBlankU = 0, ushort sharedBlankV = 0)
    {
        var origGlyphs = ParseFdtGlyphs(origFdt, out int ftOff, out _, out int gcnt, out _);
        var sdfResults = new (byte[]? Rgba, int OutW, int OutH, int PadTop, int BakedY, bool IsMono)[gcnt];
        int done = 0;

        Parallel.For(0, gcnt, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var og = origGlyphs[i];
            if (preserveMonoPredicate != null && og.Codepoint >= 0 && preserveMonoPredicate(og.Codepoint))
            {
                sdfResults[i] = (null, og.W, og.H, 0, 0, true);
            }
            else
            {
                var rgba = VanillaGlyphToSdfRgba(vanFontPages, og, supersample, targetScale: 1.0, pxRange, out int ow, out int oh, out int pt, out int by);
                sdfResults[i] = (rgba, ow, oh, pt, by, false);
            }
            if (onProgress != null)
            {
                int d = Interlocked.Increment(ref done);
                if (d % 512 == 0 || d == gcnt) onProgress((float)d / Math.Max(1, gcnt));
            }
        });

        byte[] newFdt = (byte[])origFdt.Clone();
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 16), (ushort)atlasSize);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 18), (ushort)atlasSize);

        ushort blankTi = sharedBlankTi, blankU = sharedBlankU, blankV = sharedBlankV;
        if (blankTi == 0 && blankU == 0 && blankV == 0)
        {
            var bp = alloc(4, 4, out int bpx, out int bpy);
            blankTi = (ushort)(bp.Index * 4 + 3);
            blankU  = (ushort)(bpx + 1);
            blankV  = (ushort)(bpy + 1);
        }

        var monoJobs = new List<(int Idx, FdtGlyph Og, byte[] Alpha)>();

        for (int i = 0; i < gcnt; i++)
        {
            var og = origGlyphs[i];
            int o = ftOff + 32 + i * 16;
            var res = sdfResults[i];

            if (res.IsMono)
            {
                int srcPage = og.TexIdx / 4, srcCh = og.TexIdx % 4;
                if (og.W == 0 || og.H == 0)
                {
                    WriteGlyph(newFdt, o, og.RawCp, og.Sjis, blankTi, blankU, blankV, 1, 1, (sbyte)Math.Clamp((og.W + og.XOff) - 1, -128, 127), 0);
                }
                else if (packMono3Channel)
                {
                    byte[] alpha = new byte[og.W * og.H];
                    for (int y = 0; y < og.H; y++)
                        for (int x = 0; x < og.W; x++)
                            alpha[y * og.W + x] = SampleVanillaTex(vanFontPages, srcPage, srcCh, og.U + x, og.V + y);
                    monoJobs.Add((i, og, alpha));
                }
                else
                {
                    var pg = alloc(og.W + 4, og.H + 4, out int px, out int py);
                    int dstX = px + 2, dstY = py + 2;
                    for (int y = 0; y < og.H; y++)
                        for (int x = 0; x < og.W; x++)
                            pg.SetAlpha(dstX + x, dstY + y, SampleVanillaTex(vanFontPages, srcPage, srcCh, og.U + x, og.V + y));
                    WriteGlyph(newFdt, o, og.RawCp, og.Sjis, (ushort)(pg.Index * 4 + 3), (ushort)dstX, (ushort)dstY, og.W, og.H, og.XOff, og.YOff);
                }
            }
            else if (res.Rgba != null)
            {
                int ow = res.OutW, oh = res.OutH;
                var pg = alloc(ow + 4, oh + 4, out int px, out int py);
                pg.BlitRgbaAsBgra(res.Rgba, ow, oh, px + 2, py + 2, ow, oh);
                sbyte outXo = (sbyte)Math.Clamp((og.W + og.XOff) - ow, -128, 127);
                sbyte outYo = (sbyte)Math.Clamp(og.YOff - res.BakedY - res.PadTop, -128, 127);
                WriteGlyph(newFdt, o, og.RawCp, og.Sjis, (ushort)(pg.Index * 4 + 0), (ushort)(px + 2), (ushort)(py + 2), (byte)ow, (byte)oh, outXo, outYo);
            }
            else
            {
                WriteGlyph(newFdt, o, og.RawCp, og.Sjis, blankTi, blankU, blankV, 1, 1, (sbyte)Math.Clamp((og.W + og.XOff) - 1, -128, 127), 0);
            }
        }

        if (monoJobs.Count > 0)
        {
            monoJobs.Sort((a, b) =>
            {
                int c = b.Og.H.CompareTo(a.Og.H);
                return c != 0 ? c : b.Og.W.CompareTo(a.Og.W);
            });
            for (int mi = 0; mi < monoJobs.Count; mi += 3)
            {
                int cnt = Math.Min(3, monoJobs.Count - mi);
                int boxW = 0, boxH = 0;
                for (int k = 0; k < cnt; k++)
                {
                    if (monoJobs[mi + k].Og.W > boxW) boxW = monoJobs[mi + k].Og.W;
                    if (monoJobs[mi + k].Og.H > boxH) boxH = monoJobs[mi + k].Og.H;
                }
                var pg = alloc(boxW + 4, boxH + 4, out int px, out int py);
                int dstX = px + 2, dstY = py + 2;
                for (int k = 0; k < cnt; k++)
                {
                    var mj = monoJobs[mi + k];
                    int ffxivCh = k + 1; // 1=G, 2=B, 3=A
                    for (int y = 0; y < mj.Og.H; y++)
                        for (int x = 0; x < mj.Og.W; x++)
                            pg.SetChannel(dstX + x, dstY + y, ffxivCh, mj.Alpha[y * mj.Og.W + x]);
                    int o = ftOff + 32 + mj.Idx * 16;
                    WriteGlyph(newFdt, o, mj.Og.RawCp, mj.Og.Sjis, (ushort)(pg.Index * 4 + ffxivCh), (ushort)dstX, (ushort)dstY, mj.Og.W, mj.Og.H, mj.Og.XOff, mj.Og.YOff);
                }
            }
        }

        return newFdt;
    }

    private static byte[]? VanillaGlyphToSdfRgba(
        byte[][] pagePool, FdtGlyph og, int supersample, double targetScale, int pxRange,
        out int outW, out int outH, out int padTop, out int bakedTopY)
    {
        if (og.W == 0 || og.H == 0)
        {
            outW = 0; outH = 0; padTop = 0; bakedTopY = 0;
            return null;
        }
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
        if (!hasInk)
        {
            outW = 0; outH = 0; padTop = 0; bakedTopY = 0;
            return null;
        }

        int sdfPad = Math.Max(1, (int)Math.Round(pxRange * 0.5));
        int nomW = Math.Clamp((int)Math.Round(og.W * targetScale), 1, 255);
        int nomH = Math.Clamp((int)Math.Round(og.H * targetScale), 1, 255);
        bakedTopY = Math.Max(0, (int)Math.Round(og.YOff * targetScale));

        int sInkMaxX = Math.Clamp((int)Math.Ceiling((inkMaxX + 0.5) * targetScale - 0.5), 0, nomW - 1);
        int sInkMinY = Math.Clamp((int)Math.Floor(inkMinY * targetScale), 0, nomH - 1);
        int sInkMaxY = Math.Clamp((int)Math.Ceiling((inkMaxY + 0.5) * targetScale - 0.5), 0, nomH - 1);

        // Zero left shift (padLeft = 0) keeps cooldown/keybind numbers dead-center!
        int existingRight = (nomW - 1) - sInkMaxX;
        int padRight = Math.Max(0, sdfPad - existingRight);
        outW = Math.Min(255, nomW + padRight);

        int existingTop = sInkMinY + bakedTopY;
        padTop = Math.Max(0, sdfPad - existingTop);
        int existingBot = (nomH - 1) - sInkMaxY;
        int padBot = Math.Max(0, sdfPad - existingBot);
        int totalH = nomH + bakedTopY + padTop + padBot;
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
                overflow -= trimTop;
            }
            if (overflow > 0)
            {
                int trimBaked = Math.Min(bakedTopY, overflow);
                bakedTopY -= trimBaked;
            }
            totalH = Math.Min(255, nomH + bakedTopY + padTop + padBot);
        }
        outH = Math.Max(1, totalH);

        int fw = outW * supersample, fh = outH * supersample;
        int border = supersample, bw = fw + border * 2, bh = fh + border * 2;
        bool[] inside = new bool[bw * bh], outside = new bool[bw * bh];
        Array.Fill(outside, true);

        double invSSScale = 1.0 / (supersample * targetScale);
        double topOffsetSrc = (padTop + bakedTopY) / targetScale;

        for (int fy = 0; fy < fh; fy++)
        {
            double sy = (fy + 0.5) * invSSScale - topOffsetSrc - 0.5;
            int iy = (int)Math.Floor(sy); double dy = sy - iy;
            double wy0 = CatmullRom(-1 - dy), wy1 = CatmullRom(-dy), wy2 = CatmullRom(1 - dy), wy3 = CatmullRom(2 - dy);
            for (int fx = 0; fx < fw; fx++)
            {
                double sx = (fx + 0.5) * invSSScale - 0.5;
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
        if (ftOff < 0 || ftOff + 32 > fdt.Length)
            throw new InvalidDataException("FDT 文件头偏移异常");
        gcnt  = BitConverter.ToInt32(fdt, ftOff + 4);
        kcnt  = BitConverter.ToInt32(fdt, ftOff + 8);
        if (gcnt < 0 || ftOff + 32L + gcnt * 16L > fdt.Length)
            throw new InvalidDataException("FDT 字形表长度异常");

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

        string stagedFontPath = StageFontToAsciiPath(fontPath, workDir);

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

            string args = $"-font \"{stagedFontPath}\" -charset \"{csFile}\" -type mtsdf " +
                          $"-size {emSize.ToString("0.###", CultureInfo.InvariantCulture)} " +
                          $"-pxrange {pxRange} -outerpxpadding {pad} -coloringstrategy inktrap -yorigin top -format rgba " +
                          $"-imageout \"{rawFile}\" -json \"{jsonFile}\" -threads {threadsPerWorker}";
            var psi = new ProcessStartInfo(msdfExe, args)
            {
                UseShellExecute = false, RedirectStandardOutput = false, RedirectStandardError = true, CreateNoWindow = true,
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 msdf-atlas-gen.exe");
            using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            ct.ThrowIfCancellationRequested();

            if (proc.ExitCode != 0)
            {
                try { File.Delete(rawFile); File.Delete(jsonFile); File.Delete(csFile); } catch { }
                if (stderr.Contains("No glyphs loaded", StringComparison.OrdinalIgnoreCase))
                {
                    lock (sync)
                    {
                        finished++;
                        onChunk?.Invoke(finished, totalChunks);
                    }
                    return;
                }
                if (stderr.Contains("Failed to load", StringComparison.OrdinalIgnoreCase) ||
                    stderr.Contains("Could not load", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"无法加载字体文件「{Path.GetFileName(fontPath)}」，请确认它是有效的 TTF/OTF/TTC 矢量字体。");
                }
                throw new InvalidOperationException($"字体生成工具报错 ({tag}): {stderr.Trim()}");
            }

            if (!File.Exists(jsonFile) || !File.Exists(rawFile))
            {
                try { File.Delete(rawFile); File.Delete(jsonFile); File.Delete(csFile); } catch { }
                lock (sync)
                {
                    finished++;
                    onChunk?.Invoke(finished, totalChunks);
                }
                return;
            }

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
                if (!double.IsFinite(adv)) adv = 0.0;
                if (!g.TryGetProperty("atlasBounds", out var ab) || !g.TryGetProperty("planeBounds", out var pb))
                {
                    localGlyphs.Add(new RenderedGlyph(uc, adv, 0, 0, 0, 0, Array.Empty<byte>()));
                    continue;
                }
                double abL = ab.GetProperty("left").GetDouble(), abT = ab.GetProperty("top").GetDouble();
                int l = Math.Max(0, (int)Math.Floor(abL)), t = Math.Max(0, (int)Math.Floor(abT));
                int r = Math.Min(aw, (int)Math.Ceiling(ab.GetProperty("right").GetDouble()));
                int b = Math.Min(ah, (int)Math.Ceiling(ab.GetProperty("bottom").GetDouble()));
                int gw = r - l, gh = b - t;
                if (gw <= 0 || gh <= 0)
                {
                    localGlyphs.Add(new RenderedGlyph(uc, adv, 0, 0, 0, 0, Array.Empty<byte>()));
                    continue;
                }
                long endByte = (long)hdrOff + ((long)(t + gh - 1) * aw + l + gw) * 4L;
                if (l < 0 || t < 0 || endByte > rgba.Length)
                {
                    localGlyphs.Add(new RenderedGlyph(uc, adv, 0, 0, 0, 0, Array.Empty<byte>()));
                    continue;
                }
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
