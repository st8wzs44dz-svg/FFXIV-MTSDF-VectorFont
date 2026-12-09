using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OmenTools;
using OmenTools.Dalamud;

namespace DailyRoutines.ModulesLocal;

internal sealed class AtlasBuilderService
{
    private const int ATLAS_SIZE = 4096;

    public bool   IsBusy      { get; private set; }
    public float  Progress    { get; private set; }
    public string StatusText  { get; private set; } = "就绪";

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

    /// <summary>
    /// 0.2-second Auto Optical Baseline Calibrator:
    /// Probes 11 representative chars from CJK + Latin fonts and computes mathematically exact
    /// LatinSize, LatinYOffset, BracketYOffset, and ColonYOffset for ANY font pairing!
    /// </summary>
    public async Task<(bool Ok, string Summary)> CalibrateOpticalAlignmentAsync(MtsdfConfig cfg, string? moduleConfigDir = null)
    {
        if (IsBusy) return (false, "当前有任务正在运行");
        var (exe, searched) = LocateMsdfAtlasGen(cfg, moduleConfigDir);
        if (exe == null)
        {
            DLog.Warning($"[MtsdfVectorFont] msdf-atlas-gen.exe not found. Searched: {string.Join(" ; ", searched)}");
            return (false, "未找到 msdf-atlas-gen.exe，请在下方手动指定路径或将其放在模块 DLL 同目录下");
        }
        if (!File.Exists(cfg.CjkFontPath))   return (false, "中文主字体文件不存在");
        if (!File.Exists(cfg.LatinFontPath)) return (false, "西文/数字副字体文件不存在");

        IsBusy = true;
        Progress = 0.1f;
        StatusText = "正在进行 0.2 秒光学基线自动探测...";
        try
        {
            return await Task.Run(() =>
            {
                string tmp = Path.Combine(Path.GetTempPath(), "mtsdf_cal_" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(tmp);
                try
                {
                    int pxr = (int)Math.Round(cfg.PxRange);
                    var cjkGlyphs = GenerateBatch(exe, tmp, cfg.CjkFontPath,   [0x56FD, 0x6C38, 0x6548, 0x65F6], cfg.CjkSize, pxr, 1, "cal_cjk");
                    var latGlyphs = GenerateBatch(exe, tmp, cfg.LatinFontPath, [0x30, 0x31, 0x38, 0x41, 0x5B, 0x5D, 0x3A], cfg.CjkSize, pxr, 1, "cal_lat");

                    if (cjkGlyphs.Count == 0 || latGlyphs.Count == 0)
                        return (false, "样字探测失败，请检查所选字体是否包含中文/西文字形");

                    // Measure true MTSDF ink vertical bounds at CjkSize
                    var cjkSpans = cjkGlyphs.Values.Select(MeasureInkSpan).Where(s => s.H > 5).ToList();
                    var digSpans = new[] { 0x30, 0x31, 0x38 }.Where(latGlyphs.ContainsKey).Select(c => MeasureInkSpan(latGlyphs[c])).Where(s => s.H > 5).ToList();
                    if (cjkSpans.Count == 0 || digSpans.Count == 0)
                        return (false, "无法测量字形墨迹范围");

                    double cjkH   = cjkSpans.Average(s => s.H);
                    double cjkCtr = cjkSpans.Average(s => (s.Top + s.Bot) * 0.5);
                    double digH   = digSpans.Average(s => s.H);

                    // Golden CJK-Latin optical ratio: uppercase/digits height ~= 0.855 * CJK height
                    double targetDigH = cjkH * 0.855;
                    double newLatSize = Math.Clamp(Math.Round(cfg.CjkSize * (targetDigH / digH), 1), cfg.CjkSize * 0.88, cfg.CjkSize * 1.22);

                    // Re-probe Latin at optimal LatinSize for exact vertical center alignment
                    var latScaled = GenerateBatch(exe, tmp, cfg.LatinFontPath, [0x30, 0x38, 0x5B, 0x5D, 0x3A], newLatSize, pxr, 1, "cal_lat2");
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

                    string msg = $"自动校准完成！西文字号={newLatSize:F1}pt, 西文偏移={newLatY:+0.0;-0.0}px, 括号={newBrkY:+0.0;-0.0}px, 冒号={newColY:+0.0;-0.0}px";
                    StatusText = msg;
                    return (true, msg);
                }
                finally
                {
                    try { Directory.Delete(tmp, true); } catch { }
                }
            });
        }
        finally
        {
            IsBusy = false;
            Progress = 1.0f;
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
    /// Full Unified 48pt GPU MTSDF Generator (yo=0, horizontal symmetry, 1:1 vanilla symbols from Lumina sqpack)
    /// -> writes Penumbra v4 Mod directly into Penumbra's ModDirectory and auto-registers via IPC!
    /// </summary>
    public async Task<(bool Ok, string Message)> BuildAndDeployAsync(MtsdfConfig cfg, bool autoRegisterPenumbra, string? moduleConfigDir = null, CancellationToken ct = default)
    {
        if (IsBusy) return (false, "正在构建中，请稍候");
        var (exe, searched) = LocateMsdfAtlasGen(cfg, moduleConfigDir);
        if (exe == null)
        {
            DLog.Warning($"[MtsdfVectorFont] msdf-atlas-gen.exe not found. Searched: {string.Join(" ; ", searched)}");
            return (false, "未找到 msdf-atlas-gen.exe，请在界面中点击「浏览选择 exe」指定路径");
        }
        if (!File.Exists(cfg.CjkFontPath))   return (false, $"中文主字体不存在: {cfg.CjkFontPath}");
        if (!File.Exists(cfg.LatinFontPath)) return (false, $"西文副字体不存在: {cfg.LatinFontPath}");

        string? modRoot = PenumbraBridge.GetModDirectory();
        if (string.IsNullOrWhiteSpace(modRoot))
            return (false, "未能获取 Penumbra Mod 目录，请先确保已安装并配置好 Penumbra");

        IsBusy = true;
        Progress = 0.02f;
        StatusText = "正在从游戏 sqpack 读取原版字库模板与图标贴图...";

        try
        {
            // Step 1: Read vanilla FDT & 20 font_chn_*.tex from Lumina DataManager on thread-safe snapshot
            var dataMgr = DService.Instance().Data;
            var origFdtFile = dataMgr.GetFile("common/font/chnaxis_360.fdt");
            bool isChn = origFdtFile != null;
            if (!isChn)
                origFdtFile = dataMgr.GetFile("common/font/axis_36.fdt");
            if (origFdtFile == null)
                return (false, "无法从游戏 sqpack 读取原版字体定义文件 (chnaxis_360.fdt / axis_36.fdt)");

            byte[] origFdt = origFdtFile.Data;
            int maxVanillaTex = isChn ? 20 : 4;
            string texFmt = isChn ? "common/font/font_chn_{0}.tex" : "common/font/font{0}.tex";
            var vanillaPages = new byte[maxVanillaTex][];
            for (int p = 0; p < maxVanillaTex; p++)
            {
                var tf = dataMgr.GetFile(string.Format(texFmt, p + 1));
                vanillaPages[p] = tf?.Data ?? Array.Empty<byte>();
            }

            string modOutDir = Path.Combine(modRoot, cfg.ModFolderName);
            string workDir   = Path.Combine(Path.GetTempPath(), "mtsdf_build_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(workDir);

            try
            {
                var sw = Stopwatch.StartNew();
                var (pageCount, vecCount, vanCount) = await Task.Run(() =>
                    RunBuildCore(exe, workDir, modOutDir, cfg, origFdt, vanillaPages, isChn, ct), ct);

                // Step 4: Optionally export 5 compiled .shcd shaders into the Penumbra mod
                var modFiles = new SortedDictionary<string, string>();
                string[] fdtNames = isChn
                    ? ["chnaxis_120.fdt", "chnaxis_140.fdt", "chnaxis_180.fdt", "chnaxis_360.fdt"]
                    : ["axis_12.fdt", "axis_14.fdt", "axis_18.fdt", "axis_36.fdt", "axis_96.fdt"];
                foreach (var fn in fdtNames)
                    modFiles[$"common/font/{fn}"] = $@"common\font\{fn}";
                for (int i = 1; i <= pageCount; i++)
                {
                    string tn = isChn ? $"font_chn_{i}.tex" : $"font{i}.tex";
                    modFiles[$"common/font/{tn}"] = $@"common\font\{tn}";
                }

                if (cfg.IncludeShcdInMod)
                {
                    Progress = 0.92f;
                    StatusText = "正在编译并导出 DX11 MTSDF .shcd 着色器...";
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

                // Write Penumbra v4 meta.json
                var meta = new
                {
                    FileVersion = 4,
                    Identifier  = "a7e4f801-4c9b-42d0-9b3e-8d1a4c240001",
                    LastWrite   = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
                    Name        = "FFXIV 4K MTSDF Vector Font (DR LocalModule)",
                    Author      = "MtsdfVectorFont DR Module + msdf-atlas-gen",
                    Description = $"Unified 48pt GPU MTSDF ({Path.GetFileNameWithoutExtension(cfg.CjkFontPath)} + {Path.GetFileNameWithoutExtension(cfg.LatinFontPath)}), yo=0, {pageCount}x 4K pages.",
                    Version     = "2.2.2",
                    ModTags     = new[] { "Ui", "Font", "MTSDF", "4K" },
                    DefaultData = new { Files = modFiles }
                };
                File.WriteAllText(Path.Combine(modOutDir, "meta.json"),
                    JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

                Progress = 0.97f;
                string finalMsg = $"构建成功（耗时 {sw.Elapsed.TotalSeconds:F1}s · {vecCount} 矢量字形 + {vanCount} 原版符号 · {pageCount} 张 4K 贴图）";

                if (autoRegisterPenumbra)
                {
                    StatusText = "正在通过 Penumbra IPC 自动注册并启用 Mod...";
                    var (_, ipcMsg) = PenumbraBridge.RegisterAndEnableMod(cfg.ModFolderName, cfg.IncludeShcdInMod, 50);
                    finalMsg += "\n" + ipcMsg;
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

    private (int PageCount, int VecCount, int VanCount) RunBuildCore(
        string msdfExe, string workDir, string modOutDir, MtsdfConfig cfg,
        byte[] origFdt, byte[][] vanillaPages, bool isChn, CancellationToken ct)
    {
        string fontOutDir = Path.Combine(modOutDir, "common", "font");
        Directory.CreateDirectory(fontOutDir);

        int ftOff = BitConverter.ToInt32(origFdt, 8);
        int ktOff = BitConverter.ToInt32(origFdt, 12);
        int gcnt  = BitConverter.ToInt32(origFdt, ftOff + 4);
        int kcnt  = BitConverter.ToInt32(origFdt, ftOff + 8);
        float origPts = BitConverter.ToSingle(origFdt, ftOff + 20);
        if (origPts < 1f) origPts = 36f;

        double cjkSize = cfg.CjkSize;
        double latSize = cfg.LatinSize;
        double fbScale = cjkSize / origPts;
        int lineH  = (int)Math.Round(64.0 * (cjkSize / 48.0));
        int ascent = (int)Math.Round(51.0 * (cjkSize / 48.0));
        int pxRange = (int)Math.Round(cfg.PxRange);

        var origGlyphs = new FdtGlyph[gcnt];
        var latinSet = new HashSet<int>();
        var cjkSet   = new HashSet<int>();

        for (int i = 0; i < gcnt; i++)
        {
            int o = ftOff + 32 + i * 16;
            uint rawCp = BitConverter.ToUInt32(origFdt, o);
            ushort sj  = BitConverter.ToUInt16(origFdt, o + 4);
            ushort ti  = BitConverter.ToUInt16(origFdt, o + 6);
            ushort u   = BitConverter.ToUInt16(origFdt, o + 8);
            ushort v   = BitConverter.ToUInt16(origFdt, o + 10);
            byte w     = origFdt[o + 12];
            byte h     = origFdt[o + 13];
            sbyte xo   = (sbyte)origFdt[o + 14];
            sbyte yo   = (sbyte)origFdt[o + 15];
            int cp     = DecodeFdtUtf8(rawCp);
            origGlyphs[i] = new FdtGlyph(rawCp, sj, ti, u, v, w, h, xo, yo, cp);

            if (cp >= 0x20 && !ShouldPreserveVanilla(cp, cfg))
            {
                if (PreferLatin(cp)) latinSet.Add(cp);
                else cjkSet.Add(cp);
            }
        }

        ct.ThrowIfCancellationRequested();
        Progress = 0.10f;
        StatusText = $"正在生成西文/数字 MTSDF ({latinSet.Count} 字)...";
        var latinMap = GenerateBatch(msdfExe, workDir, cfg.LatinFontPath, latinSet.OrderBy(x => x).ToList(), latSize, pxRange, 1, "lat");
        foreach (int cp in latinSet)
            if (!latinMap.ContainsKey(cp)) cjkSet.Add(cp);

        ct.ThrowIfCancellationRequested();
        Progress = 0.20f;
        StatusText = $"正在多线程生成中文主字库 MTSDF ({cjkSet.Count} 字，约 45 秒)...";
        var cjkMap = GenerateBatch(msdfExe, workDir, cfg.CjkFontPath, cjkSet.OrderBy(x => x).ToList(), cjkSize, pxRange, 1, "cjk",
            (done, total) => { Progress = 0.20f + 0.55f * ((float)done / Math.Max(1, total)); });

        ct.ThrowIfCancellationRequested();
        Progress = 0.78f;
        StatusText = "正在打包统一 4K 图集与 yo=0 排版表...";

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

        byte SampleVanilla(int page, int ch, int x, int y)
        {
            if (page < 0 || page >= vanillaPages.Length) return 0;
            var raw = vanillaPages[page];
            if (raw.Length < 80) return 0;
            int vw = BitConverter.ToUInt16(raw, 8);
            int vh = BitConverter.ToUInt16(raw, 10);
            if (x < 0 || x >= vw || y < 0 || y >= vh) return 0;
            int fmt = BitConverter.ToInt32(raw, 4);
            if (fmt == 0x1440) // B4G4R4A4
            {
                int off = 80 + (y * vw + x) * 2;
                if (off + 1 >= raw.Length) return 0;
                ushort v16 = (ushort)(raw[off] | (raw[off + 1] << 8));
                int nib = ch switch { 0 => (v16 >> 8) & 0xF, 1 => (v16 >> 4) & 0xF, 2 => v16 & 0xF, 3 => (v16 >> 12) & 0xF, _ => 0 };
                return (byte)(nib * 17);
            }
            else // B8G8R8A8
            {
                int off = 80 + (y * vw + x) * 4;
                if (off + 3 >= raw.Length) return 0;
                int bIdx = ch switch { 0 => 2, 1 => 1, 2 => 0, 3 => 3, _ => 3 };
                return raw[off + bIdx];
            }
        }

        var newFdt = (byte[])origFdt.Clone();
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 16), (ushort)ATLAS_SIZE);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 18), (ushort)ATLAS_SIZE);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 20), (float)cjkSize);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 24), lineH);
        BitConverter.TryWriteBytes(newFdt.AsSpan(ftOff + 28), ascent);

        var cache = new Dictionary<int, (ushort ti, ushort u, ushort v, byte w, byte h, sbyte xo, sbyte yo)>();
        int cntVec = 0, cntVan = 0;

        for (int i = 0; i < gcnt; i++)
        {
            var og = origGlyphs[i];
            int cp = og.Codepoint;
            int o  = ftOff + 32 + i * 16;

            if (cp >= 0 && cache.TryGetValue(cp, out var c))
            {
                WriteGlyph(newFdt, o, og.RawCp, og.Sjis, c.ti, c.u, c.v, c.w, c.h, c.xo, c.yo);
                continue;
            }

            RenderedGlyph? rg = null;
            double usedSize = cjkSize;
            bool isLatin = false;
            if (cp >= 0 && !ShouldPreserveVanilla(cp, cfg))
            {
                if (latinMap.TryGetValue(cp, out var lg)) { rg = lg; usedSize = latSize; isLatin = true; }
                else if (cjkMap.TryGetValue(cp, out var cg)) { rg = cg; usedSize = cjkSize; isLatin = false; }
            }

            ushort outTi, outU, outV;
            byte outW, outH;
            sbyte outXo, outYo;

            if (rg != null)
            {
                cntVec++;
                int advPx = (int)Math.Round(rg.Advance * usedSize);
                if (rg.W == 0 || rg.H == 0)
                {
                    var pg = GetOrAlloc(4, 4, out int px, out int py);
                    outTi = (ushort)(pg.Index * 4 + 3);
                    outU = (ushort)(px + 1); outV = (ushort)(py + 1);
                    outW = 1; outH = 1;
                    outXo = (sbyte)Math.Clamp(advPx - 1, -128, 127);
                    outYo = 0;
                }
                else
                {
                    int leftPad = Math.Clamp((int)Math.Round(rg.ExactLeftPx + cfg.OriginShiftX), 0, Math.Max(0, 255 - rg.W));
                    int cw = Math.Min(255, leftPad + rg.W);
                    int copyW = Math.Min(rg.W, cw - leftPad);

                    double optY = !isLatin ? 0.0 :
                        cp == ':' ? cfg.ColonYOffset :
                        (cp is '[' or ']' or '(' or ')' or '{' or '}') ? cfg.BracketYOffset : cfg.LatinYOffset;
                    int rawYTop = (int)Math.Round(ascent + rg.ExactTopPx + optY);
                    int topPad  = Math.Clamp(rawYTop, 0, Math.Max(0, 255 - rg.H));
                    int ch = Math.Min(255, topPad + rg.H);
                    int copyH = Math.Min(rg.H, ch - topPad);

                    var pg = GetOrAlloc(cw + 4, ch + 4, out int px, out int py);
                    int dstX = px + 2, dstY = py + 2;
                    pg.BlitRgbaAsBgra(rg.Pixels, rg.W, rg.H, dstX + leftPad, dstY + topPad, copyW, copyH);

                    outTi = (ushort)(pg.Index * 4 + 0);
                    outU = (ushort)dstX; outV = (ushort)dstY;
                    outW = (byte)cw; outH = (byte)ch;
                    outXo = (sbyte)Math.Clamp(advPx - cw, -128, 127);
                    outYo = (sbyte)Math.Clamp(rawYTop - topPad, -128, 127);
                }
            }
            else
            {
                cntVan++;
                int srcPage = og.TexIdx / 4;
                int srcCh   = og.TexIdx % 4;
                int dstW = Math.Clamp((int)Math.Round(og.W * fbScale), 1, 255);
                int dstH = Math.Clamp((int)Math.Round(og.H * fbScale), 1, 255);
                int vLeftPad = Math.Clamp(cfg.VanillaLeftPad, 0, Math.Max(0, 255 - dstW));
                int cellW = Math.Min(255, dstW + vLeftPad);
                int copyW = Math.Min(dstW, cellW - vLeftPad);
                int rawYTop = (int)Math.Round(og.YOff * fbScale);
                int topPad  = Math.Clamp(rawYTop, 0, Math.Max(0, 255 - dstH));
                int cellH   = Math.Min(255, topPad + dstH);
                int copyH   = Math.Min(dstH, cellH - topPad);

                var pg = GetOrAlloc(cellW + 4, cellH + 4, out int px, out int py);
                int dstX = px + 2, dstY = py + 2;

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
                            int yy = iy + ky;
                            double rowAcc = 0.0;
                            for (int kx = -1; kx <= 2; kx++)
                            {
                                double wx = CatmullRom(kx - fx);
                                int xx = ix + kx;
                                double s = (xx >= 0 && xx < og.W && yy >= 0 && yy < og.H)
                                    ? SampleVanilla(srcPage, srcCh, og.U + xx, og.V + yy) : 0.0;
                                rowAcc += s * wx;
                            }
                            acc += rowAcc * wy;
                        }
                        pg.SetAlpha(dstX + vLeftPad + x, dstY + topPad + y, (byte)Math.Clamp(Math.Round(acc), 0, 255));
                    }
                }
                outTi = (ushort)(pg.Index * 4 + 3);
                outU = (ushort)dstX; outV = (ushort)dstY;
                outW = (byte)cellW; outH = (byte)cellH;
                int rawXo = (int)Math.Round(og.XOff * fbScale);
                outXo = (sbyte)Math.Clamp(rawXo - (cellW - dstW), -128, 127);
                outYo = (sbyte)Math.Clamp(rawYTop - topPad, -128, 127);
            }

            if (cp >= 0) cache[cp] = (outTi, outU, outV, outW, outH, outXo, outYo);
            WriteGlyph(newFdt, o, og.RawCp, og.Sjis, outTi, outU, outV, outW, outH, outXo, outYo);
        }

        // Scale kerning table
        if (Math.Abs(fbScale - 1.0) > 0.001 && ktOff > 0 && ktOff + 16 < newFdt.Length)
        {
            int kOff = ktOff + 16;
            for (int k = 0; k < kcnt && kOff + 16 <= newFdt.Length; k++, kOff += 16)
            {
                int rOff = BitConverter.ToInt32(newFdt, kOff + 12);
                BitConverter.TryWriteBytes(newFdt.AsSpan(kOff + 12), (int)Math.Round(rOff * fbScale));
            }
        }

        // Write FDTs & clean stale .tex
        string[] fdtNames = isChn
            ? ["chnaxis_120.fdt", "chnaxis_140.fdt", "chnaxis_180.fdt", "chnaxis_360.fdt"]
            : ["axis_12.fdt", "axis_14.fdt", "axis_18.fdt", "axis_36.fdt", "axis_96.fdt"];
        foreach (var fn in fdtNames)
            File.WriteAllBytes(Path.Combine(fontOutDir, fn), newFdt);

        foreach (var old in Directory.GetFiles(fontOutDir, "*.tex"))
            try { File.Delete(old); } catch { }

        Progress = 0.85f;
        StatusText = $"正在写出 {pages.Count} 张 4K B8G8R8A8 贴图...";
        foreach (var pg in pages)
        {
            string tn = isChn ? $"font_chn_{pg.Index + 1}.tex" : $"font{pg.Index + 1}.tex";
            pg.WriteFfxivTexBgra8(Path.Combine(fontOutDir, tn));
        }
        return (pages.Count, cntVec, cntVan);
    }

    private static Dictionary<int, RenderedGlyph> GenerateBatch(
        string msdfExe, string workDir, string fontPath, List<int> codepoints,
        double emSize, int pxRange, int pad, string tag, Action<int, int>? onChunk = null)
    {
        var result = new Dictionary<int, RenderedGlyph>(codepoints.Count);
        if (codepoints.Count == 0) return result;

        int chunkSize = 5000;
        int totalChunks = (codepoints.Count + chunkSize - 1) / chunkSize;
        int threads = Math.Clamp(Environment.ProcessorCount, 4, 16);

        for (int ci = 0, idx = 0; ci < codepoints.Count; ci += chunkSize, idx++)
        {
            var chunk = codepoints.GetRange(ci, Math.Min(chunkSize, codepoints.Count - ci));
            string csFile   = Path.Combine(workDir, $"{tag}_{ci}.txt");
            string jsonFile = Path.Combine(workDir, $"{tag}_{ci}.json");
            string rawFile  = Path.Combine(workDir, $"{tag}_{ci}.rgba");
            File.WriteAllText(csFile, string.Join(" ", chunk.Select(c => $"0x{c:X}")));

            string args = $"-font \"{fontPath}\" -charset \"{csFile}\" -type mtsdf " +
                          $"-size {emSize.ToString("0.###", CultureInfo.InvariantCulture)} " +
                          $"-pxrange {pxRange} -pxpadding {pad} -yorigin top -format rgba " +
                          $"-imageout \"{rawFile}\" -json \"{jsonFile}\" -threads {threads}";
            var psi = new ProcessStartInfo(msdfExe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 msdf-atlas-gen.exe");
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"msdf-atlas-gen 失败 ({tag}_{ci}): {stderr}");

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonFile));
            var root = doc.RootElement;
            int aw = root.GetProperty("atlas").GetProperty("width").GetInt32();
            int ah = root.GetProperty("atlas").GetProperty("height").GetInt32();
            byte[] rgba = File.ReadAllBytes(rawFile);
            int hdrOff = (rgba.Length == aw * ah * 4 + 12 && rgba[0] == 'R' && rgba[1] == 'G' && rgba[2] == 'B' && rgba[3] == 'A') ? 12 : 0;

            foreach (var g in root.GetProperty("glyphs").EnumerateArray())
            {
                int uc = g.GetProperty("unicode").GetInt32();
                double adv = g.GetProperty("advance").GetDouble();
                if (!g.TryGetProperty("atlasBounds", out var ab) || !g.TryGetProperty("planeBounds", out var pb))
                {
                    result[uc] = new RenderedGlyph(uc, adv, 0, 0, 0, 0, Array.Empty<byte>());
                    continue;
                }
                double abL = ab.GetProperty("left").GetDouble();
                double abT = ab.GetProperty("top").GetDouble();
                int l = Math.Max(0, (int)Math.Floor(abL));
                int t = Math.Max(0, (int)Math.Floor(abT));
                int r = Math.Min(aw, (int)Math.Ceiling(ab.GetProperty("right").GetDouble()));
                int b = Math.Min(ah, (int)Math.Ceiling(ab.GetProperty("bottom").GetDouble()));
                int gw = Math.Max(1, r - l);
                int gh = Math.Max(1, b - t);
                double exactL = pb.GetProperty("left").GetDouble() * emSize - (abL - l);
                double exactT = pb.GetProperty("top").GetDouble()  * emSize - (abT - t);

                byte[] pix = new byte[gw * gh * 4];
                for (int row = 0; row < gh; row++)
                    Buffer.BlockCopy(rgba, hdrOff + ((t + row) * aw + l) * 4, pix, row * gw * 4, gw * 4);
                result[uc] = new RenderedGlyph(uc, adv, gw, gh, exactL, exactT, pix);
            }

            try { File.Delete(rawFile); File.Delete(jsonFile); File.Delete(csFile); } catch { }
            onChunk?.Invoke(idx + 1, totalChunks);
        }
        return result;
    }

    private static bool PreferLatin(int cp) => (cp >= 0x20 && cp <= 0x7E) || (cp >= 0xC0 && cp <= 0x17F);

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
        int start = 0;
        while (start < 3 && b[start] == 0) start++;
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
            Index = index;
            _size = size;
            _bgra = new byte[size * size * 4];
            // Magic sentinel pixel at (0,0): RGBA(167,93,244,254) -> BGRA(244,93,167,254)
            _bgra[0] = 244; _bgra[1] = 93; _bgra[2] = 167; _bgra[3] = 254;
        }

        public bool TryAlloc(int w, int h, out int x, out int y)
        {
            if (_curX + w > _size) { _curX = 0; _curY += _rowH; _rowH = 0; }
            if (_curY + h > _size) { x = y = 0; return false; }
            x = _curX; y = _curY;
            _curX += w;
            if (h > _rowH) _rowH = h;
            return true;
        }

        public void BlitRgbaAsBgra(byte[] src, int srcW, int srcH, int dstX, int dstY, int cw, int ch)
        {
            for (int y = 0; y < ch; y++)
            {
                int sr = y * srcW * 4;
                int dr = ((dstY + y) * _size + dstX) * 4;
                for (int x = 0; x < cw; x++)
                {
                    int s = sr + x * 4, d = dr + x * 4;
                    _bgra[d + 0] = src[s + 2];
                    _bgra[d + 1] = src[s + 1];
                    _bgra[d + 2] = src[s + 0];
                    _bgra[d + 3] = src[s + 3];
                }
            }
        }

        public void SetAlpha(int x, int y, byte a) => _bgra[(y * _size + x) * 4 + 3] = a;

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
