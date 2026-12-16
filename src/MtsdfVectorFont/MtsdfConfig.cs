using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using DailyRoutines.Module.Abstractions;

namespace DailyRoutines.ModulesLocal;

public sealed class MtsdfConfig : ModuleConfig
{
    // --- Live DX11 Shader Parameters (240Hz real-time hot-swap, zero restart!) ---
    public int   SchemaVersion                  { get; set; } = 0; // Auto-migrated to 2 in Init()
    public bool  EnableLiveShader               { get; set; } = true;
    public bool  SubpixelFontVertexPositioning  { get; set; } = true; // Remove vanilla Font*VS round_ni (floor) to eliminate ±1px size/baseline jitter at small font sizes!
    public float EdgeThreshold                  { get; set; } = 0.492f; // 0.42..0.56 (lower = bolder)
    public float OutlinePx                      { get; set; } = 1.35f;  // 0.00..3.00
    public float OledContrast                   { get; set; } = 0.26f;  // 0.00..0.55 (bidirectional sRGB optical contrast)
    public float Gamma                          { get; set; } = 0.88f;  // Legacy v1 field kept only for v1->v2 migration
    public float SmallBoost                     { get; set; } = 0.65f;  // 0.00..1.00 (4K/2K minification stem clarity lift)
    public float PxRange                        { get; set; } = 12.0f;  // Must match generated atlas PX_RANGE

    // --- Font Pairing & Typography ---
    public string CjkFontPath    { get; set; } = DetectDefaultFont("HONORSansCN-DemiBold.ttf", "msyhbd.ttc", "msyh.ttc");
    public string LatinFontPath  { get; set; } = DetectDefaultFont("GoogleSans-SemiBold-TNum.ttf", "seguisb.ttf", "arialbd.ttf");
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

    // --- Full-Game Font Extensions (v2.3.2) ---
    public bool   UnifyHotbarKeybindMiedingerMid  { get; set; } = true;  // Force hotbar keybind letters/combos (e.g. M5/Q/E/a1) to use MiedingerMid MTSDF uniformly with digits!
    public bool   IsolateCombatNumbersToFlyText   { get; set; } = true;  // Route Montserrat combat numbers ONLY to _FlyText; Achievements/Character/all other UIs stay 100% native Jupiter!
    public bool   ReplaceHotbarMiedingerMid       { get; set; } = false; // Optional: replace MiedingerMid glyph shapes with LatinFontPath instead of native MiedingerMid MTSDF
    public bool   IncludeOtherVanillaFonts        { get; set; } = true;  // Bring MiedingerMid/Meidinger/TrumpGothic/Jupiter into MTSDF rendering keeping 100% native shapes
    public bool   BuildStandaloneCombatMod        { get; set; } = true;  // Build standalone combat numbers mod on dedicated font2.tex (page 1, CN tc=3 safe, zero conflict!)
    public string CombatFontPath                  { get; set; } = DetectDefaultFont("Montserrat-SemiBold.ttf", "Montserrat-Bold.ttf", "GoogleSans-SemiBold-TNum.ttf");
    public string CombatModFolderName             { get; set; } = "FFXIV_CombatNumbers_Montserrat_MTSDF";

    // --- Penumbra Mod Export & UI State Fingerprints ---
    public string ModFolderName               { get; set; } = "FFXIV_MTSDF_4K_VectorFont";
    public bool   IncludeShcdInMod            { get; set; } = true; // Also write compiled .shcd into Penumbra mod for zero-hook fallback
    public string MsdfAtlasGenPath            { get; set; } = string.Empty; // Optional manual override for msdf-atlas-gen.exe
    public bool   ManualTypographyOverride    { get; set; } = false;
    public string LastBuiltMainSignature      { get; set; } = string.Empty;
    public string LastBuiltCombatSignature    { get; set; } = string.Empty;
    public string LastExportedShaderSignature { get; set; } = string.Empty;

    public string ComputeMainBuildSignature() => string.Create(CultureInfo.InvariantCulture,
        $"{CjkFontPath}|{LatinFontPath}|{CjkSize:F2}|{LatinSize:F2}|{OriginShiftX:F2}|{VanillaLeftPad}|{LatinYOffset:F2}|{BracketYOffset:F2}|{ColonYOffset:F2}|{PreservePuaIcons}|{PreserveTitleBrackets}|{PreserveDecorativeSymbols}|{PreserveCircledAndRoman}|{ReplaceHotbarMiedingerMid}|{IncludeOtherVanillaFonts}|{PxRange:F2}|aaedt2");

    public string ComputeCombatBuildSignature() => string.Create(CultureInfo.InvariantCulture,
        $"{BuildStandaloneCombatMod}|{CombatFontPath}|{CombatModFolderName}|{PxRange:F2}|aaedt2");

    public string ComputeShaderSignature() => string.Create(CultureInfo.InvariantCulture,
        $"{EdgeThreshold:F4}|{OutlinePx:F4}|{OledContrast:F4}|{SmallBoost:F4}|{PxRange:F2}|{SubpixelFontVertexPositioning}");

    public void MarkBuilt(bool builtMain, bool builtCombat, bool exportedShaders)
    {
        if (builtMain) LastBuiltMainSignature = ComputeMainBuildSignature();
        if (builtCombat) LastBuiltCombatSignature = ComputeCombatBuildSignature();
        if (exportedShaders) LastExportedShaderSignature = ComputeShaderSignature();
    }

    public void MarkShaderExported() => LastExportedShaderSignature = ComputeShaderSignature();

    private static string DetectDefaultFont(params string[] candidates)
    {
        string userFonts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
        string sysFonts  = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        foreach (var file in candidates)
        {
            string p1 = Path.Combine(userFonts, file);
            if (File.Exists(p1)) return p1;
            string p2 = Path.Combine(sysFonts, file);
            if (File.Exists(p2)) return p2;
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

                EdgeThreshold = Math.Clamp(dto.EdgeThreshold, 0.35f, 0.60f);
                OutlinePx     = Math.Clamp(dto.OutlinePx, 0.0f, 3.0f);
                OledContrast  = Math.Clamp(dto.OledContrast, 0.0f, 0.60f);
                SmallBoost    = Math.Clamp(dto.SmallBoost, 0.0f, 1.0f);
                PxRange       = Math.Clamp(dto.PxRange, 4.0f, 20.0f);
                CjkSize       = Math.Clamp(dto.CjkSize, 32.0, 56.0);
                LatinSize     = Math.Clamp(dto.LatinSize, 32.0, 62.0);
                OriginShiftX  = Math.Clamp(dto.OriginShiftX, 0.0, 14.0);
                VanillaLeftPad = Math.Clamp(dto.VanillaLeftPad, 0, 12);
                LatinYOffset   = Math.Clamp(dto.LatinYOffset, -8.0, 8.0);
                BracketYOffset = Math.Clamp(dto.BracketYOffset, -8.0, 8.0);
                ColonYOffset   = Math.Clamp(dto.ColonYOffset, -10.0, 10.0);
                PreservePuaIcons          = dto.PreservePuaIcons;
                PreserveTitleBrackets     = dto.PreserveTitleBrackets;
                PreserveDecorativeSymbols = dto.PreserveDecorativeSymbols;
                PreserveCircledAndRoman   = dto.PreserveCircledAndRoman;
                SchemaVersion = 2;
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

                EdgeThreshold = Math.Clamp(dto.EdgeThreshold + 0.008f, 0.35f, 0.60f);
                OutlinePx     = Math.Clamp(dto.OutlinePx, 0.0f, 3.0f);
                OledContrast  = Math.Clamp((1.0f - dto.Gamma) * 2.15f, 0.0f, 0.55f);
                SmallBoost    = Math.Clamp(dto.SmallBoost * 45.0f, 0.0f, 1.0f);
                PxRange       = Math.Clamp(dto.PxRange, 4.0f, 20.0f);
                CjkSize       = Math.Clamp(dto.CjkSize, 32.0, 56.0);
                LatinSize     = Math.Clamp(dto.LatinSize, 32.0, 62.0);
                OriginShiftX  = Math.Clamp(dto.OriginShiftX, 0.0, 14.0);
                VanillaLeftPad = Math.Clamp(dto.VanillaLeftPad, 0, 12);
                LatinYOffset   = Math.Clamp(dto.LatinYOffset, -8.0, 8.0);
                BracketYOffset = Math.Clamp(dto.BracketYOffset, -8.0, 8.0);
                ColonYOffset   = Math.Clamp(dto.ColonYOffset, -10.0, 10.0);
                PreservePuaIcons          = dto.PreservePuaIcons;
                PreserveTitleBrackets     = dto.PreserveTitleBrackets;
                PreserveDecorativeSymbols = dto.PreserveDecorativeSymbols;
                PreserveCircledAndRoman   = dto.PreserveCircledAndRoman;
                SchemaVersion = 2;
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
