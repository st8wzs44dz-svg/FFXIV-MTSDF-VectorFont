using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using DailyRoutines.Module.Abstractions;

namespace DailyRoutines.ModulesLocal;

public sealed class MtsdfConfig : ModuleConfig
{
    public const string DefaultModFolderName       = "FFXIV_MTSDF_4K_VectorFont";
    public const string DefaultCombatModFolderName = "FFXIV_CombatNumbers_Montserrat_MTSDF";

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    // --- Live DX11 Shader Parameters (240Hz real-time hot-swap, zero restart!) ---
    public int   SchemaVersion                  { get; set; } = 0; // Auto-migrated to 3 in Init()
    public bool  EnableLiveShader               { get; set; } = true;
    public bool  SubpixelFontVertexPositioning  { get; set; } = true; // Remove vanilla Font*VS round_ni (floor) to eliminate ±1px size/baseline jitter at small font sizes!
    public float EdgeThreshold                  { get; set; } = 0.492f; // 0.35..0.60 (lower = bolder)
    public float OutlinePx                      { get; set; } = 1.35f;  // 0.00..3.00
    public float OledContrast                   { get; set; } = 0.26f;  // 0.00..0.60 (bidirectional sRGB optical contrast)
    public float Gamma                          { get; set; } = 0.88f;  // Legacy v1 field kept only for v1->v3 migration
    public float SmallBoost                     { get; set; } = 0.65f;  // 0.00..1.00 (4K/2K minification stem clarity lift)
    public float PxRange                        { get; set; } = 12.0f;  // 4..20, must match generated atlas PX_RANGE

    // --- Per-Font Replace vs Keep-Vanilla (AA-EDT) Controls ---
    public bool   ReplaceCjk                 { get; set; } = true;
    public string CjkFontPath                { get; set; } = DetectDefaultCjkFont();

    public bool   ReplaceLatin               { get; set; } = true;
    public string LatinFontPath              { get; set; } = DetectDefaultLatinFont();

    public bool   ReplaceHotbarMiedingerMid  { get; set; } = false;
    public string HotbarFontPath             { get; set; } = DetectDefaultHotbarFont();

    public bool   ReplaceCooldownTrumpGothic { get; set; } = false;
    public string CooldownFontPath           { get; set; } = DetectDefaultCooldownFont();

    public bool   ReplaceCurrencyMeidinger   { get; set; } = false;
    public string CurrencyFontPath           { get; set; } = DetectDefaultCurrencyFont();

    public bool   ReplaceCombatJupiter       { get; set; } = false;
    public string CombatFontPath             { get; set; } = DetectDefaultCombatFont();

    // --- Typography Metrics (for ChnAXIS CJK/Latin pairing) ---
    public double CjkSize        { get; set; } = 48.0;
    public double LatinSize      { get; set; } = 50.0;
    public double OriginShiftX   { get; set; } = 6.0;
    public int    VanillaLeftPad { get; set; } = 2;
    public double LatinYOffset   { get; set; } = 0.8;
    public double BracketYOffset { get; set; } = -0.5;
    public double ColonYOffset   { get; set; } = -2.5;

    // --- Preserved Vanilla FFXIV Symbols (1:1 lossless from sqpack) ---
    public bool PreservePuaIcons          { get; set; } = true; // U+E000..U+F8FF sprout/crown/gamepad/HQ
    public bool PreserveTitleBrackets     { get; set; } = true; // 《 》 (U+300A/B) & « » (U+00AB/BB)
    public bool PreserveDecorativeSymbols { get; set; } = true; // ■ ★ ☆ ※ ♪ ♥ ♦ ♠ ♣ + geometric/box
    public bool PreserveCircledAndRoman   { get; set; } = true; // ①..⑳ ❶..❾ Ⅰ..Ⅹ

    // --- Live UI Enhancement ---
    public bool UnifyHotbarKeybindMiedingerMid { get; set; } = true; // Force hotbar keybind letters/combos (e.g. M5/Q/E/a1) to use MiedingerMid uniformly with digits!

    // --- Legacy v2 Migration Field (kept so older JSON deserializes cleanly) ---
    public bool   BuildStandaloneCombatMod { get; set; } = false;
    public string CombatModFolderName      { get; set; } = DefaultCombatModFolderName;

    // --- Penumbra Mod Export & UI State Fingerprints ---
    public string ModFolderName               { get; set; } = DefaultModFolderName;
    public bool   IncludeShcdInMod            { get; set; } = true; // Also write compiled .shcd into Penumbra mod for zero-hook fallback
    public string MsdfAtlasGenPath            { get; set; } = string.Empty; // Optional manual override for msdf-atlas-gen.exe
    public bool   ManualTypographyOverride    { get; set; } = false;
    public string LastBuiltChnAxisSignature   { get; set; } = string.Empty;
    public string LastBuiltStdFontsSignature  { get; set; } = string.Empty;
    public string LastExportedShaderSignature { get; set; } = string.Empty;

    public bool RequiresMsdfAtlasGen() =>
        ReplaceCjk || ReplaceLatin || ReplaceHotbarMiedingerMid ||
        ReplaceCooldownTrumpGothic || ReplaceCurrencyMeidinger || ReplaceCombatJupiter;

    public string ComputeChnAxisSignature() => string.Create(CultureInfo.InvariantCulture,
        $"{ReplaceCjk}|{(ReplaceCjk ? CjkFontPath : "VANILLA")}|{ReplaceLatin}|{(ReplaceLatin ? LatinFontPath : "VANILLA")}|{CjkSize:F2}|{LatinSize:F2}|{OriginShiftX:F2}|{VanillaLeftPad}|{LatinYOffset:F2}|{BracketYOffset:F2}|{ColonYOffset:F2}|{PreservePuaIcons}|{PreserveTitleBrackets}|{PreserveDecorativeSymbols}|{PreserveCircledAndRoman}|{PxRange:F2}|v31_chn");

    public string ComputeStdFontsSignature() => string.Create(CultureInfo.InvariantCulture,
        $"{ReplaceHotbarMiedingerMid}|{(ReplaceHotbarMiedingerMid ? HotbarFontPath : "VANILLA")}|{ReplaceCooldownTrumpGothic}|{(ReplaceCooldownTrumpGothic ? CooldownFontPath : "VANILLA")}|{ReplaceCurrencyMeidinger}|{(ReplaceCurrencyMeidinger ? CurrencyFontPath : "VANILLA")}|{ReplaceCombatJupiter}|{(ReplaceCombatJupiter ? CombatFontPath : "VANILLA")}|{OriginShiftX:F2}|{PxRange:F2}|v31_std");

    public string ComputeShaderSignature() => string.Create(CultureInfo.InvariantCulture,
        $"{EdgeThreshold:F4}|{OutlinePx:F4}|{OledContrast:F4}|{SmallBoost:F4}|{PxRange:F2}|{SubpixelFontVertexPositioning}");

    public void MarkShaderExported() => LastExportedShaderSignature = ComputeShaderSignature();

    public void Sanitize()
    {
        EdgeThreshold  = ClampFinite(EdgeThreshold, 0.35f, 0.60f, 0.492f);
        OutlinePx      = ClampFinite(OutlinePx, 0.0f, 3.0f, 1.35f);
        OledContrast   = ClampFinite(OledContrast, 0.0f, 0.60f, 0.26f);
        Gamma          = ClampFinite(Gamma, 0.2f, 2.2f, 0.88f);
        SmallBoost     = ClampFinite(SmallBoost, 0.0f, 1.0f, 0.65f);
        PxRange        = ClampFinite(PxRange, 4.0f, 20.0f, 12.0f);

        CjkSize        = ClampFinite(CjkSize, 32.0, 56.0, 48.0);
        LatinSize      = ClampFinite(LatinSize, 32.0, 62.0, 50.0);
        OriginShiftX   = ClampFinite(OriginShiftX, 0.0, 14.0, 6.0);
        VanillaLeftPad = Math.Clamp(VanillaLeftPad, 0, 12);
        LatinYOffset   = ClampFinite(LatinYOffset, -8.0, 8.0, 0.8);
        BracketYOffset = ClampFinite(BracketYOffset, -8.0, 8.0, -0.5);
        ColonYOffset   = ClampFinite(ColonYOffset, -10.0, 10.0, -2.5);

        CjkFontPath      = SanitizeFilePath(CjkFontPath);
        LatinFontPath    = SanitizeFilePath(LatinFontPath);
        HotbarFontPath   = SanitizeFilePath(HotbarFontPath);
        CooldownFontPath = SanitizeFilePath(CooldownFontPath);
        CurrencyFontPath = SanitizeFilePath(CurrencyFontPath);
        CombatFontPath   = SanitizeFilePath(CombatFontPath);
        MsdfAtlasGenPath = SanitizeFilePath(MsdfAtlasGenPath);

        if (string.IsNullOrEmpty(CjkFontPath))      CjkFontPath      = DetectDefaultCjkFont();
        if (string.IsNullOrEmpty(LatinFontPath))    LatinFontPath    = DetectDefaultLatinFont();
        if (string.IsNullOrEmpty(HotbarFontPath))   HotbarFontPath   = DetectDefaultHotbarFont();
        if (string.IsNullOrEmpty(CooldownFontPath)) CooldownFontPath = DetectDefaultCooldownFont();
        if (string.IsNullOrEmpty(CurrencyFontPath)) CurrencyFontPath = DetectDefaultCurrencyFont();
        if (string.IsNullOrEmpty(CombatFontPath))   CombatFontPath   = DetectDefaultCombatFont();

        ModFolderName       = SanitizeFolderName(ModFolderName, DefaultModFolderName);
        CombatModFolderName = SanitizeFolderName(CombatModFolderName, DefaultCombatModFolderName);
        if (CombatModFolderName.Equals(ModFolderName, StringComparison.OrdinalIgnoreCase))
            CombatModFolderName = ModFolderName + "_LegacyCombat";

        LastBuiltChnAxisSignature   ??= string.Empty;
        LastBuiltStdFontsSignature  ??= string.Empty;
        LastExportedShaderSignature ??= string.Empty;
    }

    public MtsdfConfig Clone()
    {
        var copy = new MtsdfConfig
        {
            SchemaVersion                 = SchemaVersion,
            EnableLiveShader              = EnableLiveShader,
            SubpixelFontVertexPositioning = SubpixelFontVertexPositioning,
            EdgeThreshold                 = EdgeThreshold,
            OutlinePx                     = OutlinePx,
            OledContrast                  = OledContrast,
            Gamma                         = Gamma,
            SmallBoost                    = SmallBoost,
            PxRange                       = PxRange,
            ReplaceCjk                    = ReplaceCjk,
            CjkFontPath                   = CjkFontPath,
            ReplaceLatin                  = ReplaceLatin,
            LatinFontPath                 = LatinFontPath,
            ReplaceHotbarMiedingerMid     = ReplaceHotbarMiedingerMid,
            HotbarFontPath                = HotbarFontPath,
            ReplaceCooldownTrumpGothic    = ReplaceCooldownTrumpGothic,
            CooldownFontPath              = CooldownFontPath,
            ReplaceCurrencyMeidinger      = ReplaceCurrencyMeidinger,
            CurrencyFontPath              = CurrencyFontPath,
            ReplaceCombatJupiter          = ReplaceCombatJupiter,
            CombatFontPath                = CombatFontPath,
            CjkSize                       = CjkSize,
            LatinSize                     = LatinSize,
            OriginShiftX                  = OriginShiftX,
            VanillaLeftPad                = VanillaLeftPad,
            LatinYOffset                  = LatinYOffset,
            BracketYOffset                = BracketYOffset,
            ColonYOffset                  = ColonYOffset,
            PreservePuaIcons              = PreservePuaIcons,
            PreserveTitleBrackets         = PreserveTitleBrackets,
            PreserveDecorativeSymbols     = PreserveDecorativeSymbols,
            PreserveCircledAndRoman       = PreserveCircledAndRoman,
            UnifyHotbarKeybindMiedingerMid = UnifyHotbarKeybindMiedingerMid,
            BuildStandaloneCombatMod      = BuildStandaloneCombatMod,
            CombatModFolderName           = CombatModFolderName,
            ModFolderName                 = ModFolderName,
            IncludeShcdInMod              = IncludeShcdInMod,
            MsdfAtlasGenPath              = MsdfAtlasGenPath,
            ManualTypographyOverride      = ManualTypographyOverride,
            LastBuiltChnAxisSignature     = LastBuiltChnAxisSignature,
            LastBuiltStdFontsSignature    = LastBuiltStdFontsSignature,
            LastExportedShaderSignature   = LastExportedShaderSignature,
        };
        copy.Sanitize();
        return copy;
    }

    private static float ClampFinite(float v, float min, float max, float fallback) =>
        float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    private static double ClampFinite(double v, double min, double max, double fallback) =>
        double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    private static string SanitizeFilePath(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return string.Empty;
        string cleaned = p.Trim().Trim('"');
        var sb = new StringBuilder(cleaned.Length);
        foreach (char c in cleaned)
        {
            if (c >= 32) sb.Append(c);
        }
        cleaned = sb.ToString().Trim();
        if (cleaned.Length == 0 || cleaned.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return string.Empty;
        return cleaned;
    }

    private static string SanitizeFolderName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '/', '\\' };
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            if (c >= 32 && !invalid.Contains(c))
                sb.Append(c);
        }
        string cleaned = sb.ToString().Trim().TrimEnd('.');
        if (cleaned.Length == 0 || cleaned is "." or "..") return fallback;
        string basePart = cleaned.Split('.')[0];
        if (ReservedDeviceNames.Contains(basePart)) return fallback;
        return cleaned;
    }

    private static string DetectDefaultCjkFont() =>
        DetectDefaultFont("HONORSansCN-DemiBold.ttf", "msyhbd.ttc", "msyh.ttc", "simhei.ttf");

    private static string DetectDefaultLatinFont() =>
        DetectDefaultFont("GoogleSans-SemiBold-TNum.ttf", "seguisb.ttf", "arialbd.ttf", "msyhbd.ttc");

    private static string DetectDefaultHotbarFont() =>
        DetectDefaultFont("GoogleSans-SemiBold-TNum.ttf", "seguisb.ttf", "arialbd.ttf");

    private static string DetectDefaultCooldownFont() =>
        DetectDefaultFont("GoogleSans-SemiBold-TNum.ttf", "Montserrat-SemiBold.ttf", "seguisb.ttf", "arialbd.ttf");

    private static string DetectDefaultCurrencyFont() =>
        DetectDefaultFont("GoogleSans-SemiBold-TNum.ttf", "seguisb.ttf", "arialbd.ttf");

    private static string DetectDefaultCombatFont() =>
        DetectDefaultFont("Montserrat-SemiBold.ttf", "Montserrat-Bold.ttf", "GoogleSans-SemiBold-TNum.ttf", "seguisb.ttf", "arialbd.ttf");

    private static string DetectDefaultFont(params string[] candidates)
    {
        string userFonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
        string sysFonts  = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        foreach (var file in candidates)
        {
            try
            {
                string p1 = Path.Combine(userFonts, file);
                if (File.Exists(p1)) return p1;
                string p2 = Path.Combine(sysFonts, file);
                if (File.Exists(p2)) return p2;
            }
            catch { }
        }
        return string.Empty;
    }

    public string ExportPresetString()
    {
        var dto = new PresetDto2(EdgeThreshold, OutlinePx, OledContrast, SmallBoost, PxRange,
            CjkSize, LatinSize, OriginShiftX, VanillaLeftPad, LatinYOffset, BracketYOffset, ColonYOffset,
            PreservePuaIcons, PreserveTitleBrackets, PreserveDecorativeSymbols, PreserveCircledAndRoman);
        string json = JsonSerializer.Serialize(dto);
        return "MTSDF2:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    public bool TryImportPresetString(string text, out string error)
    {
        error = string.Empty;
        try
        {
            text = (text ?? string.Empty).Trim();
            if (text.StartsWith("MTSDF2:", StringComparison.Ordinal))
            {
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(text["MTSDF2:".Length..]));
                var dto = JsonSerializer.Deserialize<PresetDto2>(json);
                if (dto == null) { error = "JSON 解析为空"; return false; }

                EdgeThreshold  = ClampFinite(dto.EdgeThreshold, 0.35f, 0.60f, 0.492f);
                OutlinePx      = ClampFinite(dto.OutlinePx, 0.0f, 3.0f, 1.35f);
                OledContrast   = ClampFinite(dto.OledContrast, 0.0f, 0.60f, 0.26f);
                SmallBoost     = ClampFinite(dto.SmallBoost, 0.0f, 1.0f, 0.65f);
                PxRange        = ClampFinite(dto.PxRange, 4.0f, 20.0f, 12.0f);
                CjkSize        = ClampFinite(dto.CjkSize, 32.0, 56.0, 48.0);
                LatinSize      = ClampFinite(dto.LatinSize, 32.0, 62.0, 50.0);
                OriginShiftX   = ClampFinite(dto.OriginShiftX, 0.0, 14.0, 6.0);
                VanillaLeftPad = Math.Clamp(dto.VanillaLeftPad, 0, 12);
                LatinYOffset   = ClampFinite(dto.LatinYOffset, -8.0, 8.0, 0.8);
                BracketYOffset = ClampFinite(dto.BracketYOffset, -8.0, 8.0, -0.5);
                ColonYOffset   = ClampFinite(dto.ColonYOffset, -10.0, 10.0, -2.5);
                PreservePuaIcons          = dto.PreservePuaIcons;
                PreserveTitleBrackets     = dto.PreserveTitleBrackets;
                PreserveDecorativeSymbols = dto.PreserveDecorativeSymbols;
                PreserveCircledAndRoman   = dto.PreserveCircledAndRoman;
                SchemaVersion = 3;
                Sanitize();
                return true;
            }
            if (!text.StartsWith("MTSDF1:", StringComparison.Ordinal))
            {
                error = "无效的预设前缀（需以 MTSDF1: 或 MTSDF2: 开头）";
                return false;
            }
            {
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(text["MTSDF1:".Length..]));
                var dto = JsonSerializer.Deserialize<PresetDto>(json);
                if (dto == null) { error = "JSON 解析为空"; return false; }

                EdgeThreshold  = ClampFinite(dto.EdgeThreshold + 0.008f, 0.35f, 0.60f, 0.492f);
                OutlinePx      = ClampFinite(dto.OutlinePx, 0.0f, 3.0f, 1.35f);
                OledContrast   = ClampFinite((1.0f - dto.Gamma) * 2.15f, 0.0f, 0.55f, 0.26f);
                SmallBoost     = ClampFinite(dto.SmallBoost * 45.0f, 0.0f, 1.0f, 0.65f);
                PxRange        = ClampFinite(dto.PxRange, 4.0f, 20.0f, 12.0f);
                CjkSize        = ClampFinite(dto.CjkSize, 32.0, 56.0, 48.0);
                LatinSize      = ClampFinite(dto.LatinSize, 32.0, 62.0, 50.0);
                OriginShiftX   = ClampFinite(dto.OriginShiftX, 0.0, 14.0, 6.0);
                VanillaLeftPad = Math.Clamp(dto.VanillaLeftPad, 0, 12);
                LatinYOffset   = ClampFinite(dto.LatinYOffset, -8.0, 8.0, 0.8);
                BracketYOffset = ClampFinite(dto.BracketYOffset, -8.0, 8.0, -0.5);
                ColonYOffset   = ClampFinite(dto.ColonYOffset, -10.0, 10.0, -2.5);
                PreservePuaIcons          = dto.PreservePuaIcons;
                PreserveTitleBrackets     = dto.PreserveTitleBrackets;
                PreserveDecorativeSymbols = dto.PreserveDecorativeSymbols;
                PreserveCircledAndRoman   = dto.PreserveCircledAndRoman;
                SchemaVersion = 3;
                Sanitize();
                return true;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private sealed record PresetDto(
        float EdgeThreshold, float OutlinePx, float Gamma, float SmallBoost, float PxRange,
        double CjkSize, double LatinSize, double OriginShiftX, int VanillaLeftPad,
        double LatinYOffset, double BracketYOffset, double ColonYOffset,
        bool PreservePuaIcons, bool PreserveTitleBrackets, bool PreserveDecorativeSymbols, bool PreserveCircledAndRoman);

    private sealed record PresetDto2(
        float EdgeThreshold, float OutlinePx, float OledContrast, float SmallBoost, float PxRange,
        double CjkSize, double LatinSize, double OriginShiftX, int VanillaLeftPad,
        double LatinYOffset, double BracketYOffset, double ColonYOffset,
        bool PreservePuaIcons, bool PreserveTitleBrackets, bool PreserveDecorativeSymbols, bool PreserveCircledAndRoman);
}
