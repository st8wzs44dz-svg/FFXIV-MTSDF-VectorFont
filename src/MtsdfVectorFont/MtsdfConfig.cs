using System;
using System.IO;
using System.Text;
using System.Text.Json;
using DailyRoutines.Module.Abstractions;

namespace DailyRoutines.ModulesLocal;

public sealed class MtsdfConfig : ModuleConfig
{
    // --- Live DX11 Shader Parameters (240Hz real-time hot-swap, zero restart!) ---
    public bool  EnableLiveShader              { get; set; } = true;
    public bool  SubpixelFontVertexPositioning { get; set; } = true; // Remove vanilla Font*VS round_ni (floor) to eliminate ±1px size/baseline jitter at small font sizes!
    public float EdgeThreshold                 { get; set; } = 0.482f; // 0.38..0.58 (lower = bolder)
    public float OutlinePx        { get; set; } = 1.35f;  // 0.00..2.20
    public float Gamma            { get; set; } = 0.88f;  // 0.65..1.25 (lower = brighter on dark OLED)
    public float SmallBoost       { get; set; } = 0.014f; // 0.00..0.04 (small-text stem clarity lift)
    public float PxRange          { get; set; } = 12.0f;  // Must match generated atlas PX_RANGE

    // --- Font Pairing & Typography ---
    public string CjkFontPath    { get; set; } = DetectDefaultFont("HONORSansCN-DemiBold.ttf", "msyhbd.ttc", "msyh.ttc");
    public string LatinFontPath  { get; set; } = DetectDefaultFont("GoogleSans-SemiBold-TNum.ttf", "seguisb.ttf", "arialbd.ttf");
    public double CjkSize        { get; set; } = 48.0;
    public double LatinSize      { get; set; } = 51.2;
    public double OriginShiftX   { get; set; } = 5.5;
    public int    VanillaLeftPad { get; set; } = 2;
    public double LatinYOffset   { get; set; } = 0.8;
    public double BracketYOffset { get; set; } = -0.5;
    public double ColonYOffset   { get; set; } = -2.5;

    // --- Preserved Vanilla FFXIV Symbols (1:1 lossless from sqpack) ---
    public bool PreservePuaIcons          { get; set; } = true; // U+E000..U+F8FF sprout/crown/gamepad/HQ
    public bool PreserveTitleBrackets     { get; set; } = true; // 《 》 (U+300A/B) & « » (U+00AB/BB)
    public bool PreserveDecorativeSymbols { get; set; } = true; // ■ ★ ☆ ※ ♪ ♥ ♦ ♠ ♣ + geometric/box
    public bool PreserveCircledAndRoman   { get; set; } = true; // ①..⑳ ❶..❾ Ⅰ..Ⅹ

    // --- Penumbra Mod Export & Tool Path ---
    public string ModFolderName    { get; set; } = "FFXIV_MTSDF_4K_VectorFont";
    public bool   IncludeShcdInMod { get; set; } = true; // Also write compiled .shcd into Penumbra mod for zero-hook fallback
    public string MsdfAtlasGenPath { get; set; } = string.Empty; // Optional manual override for msdf-atlas-gen.exe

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
        var dto = new PresetDto(EdgeThreshold, OutlinePx, Gamma, SmallBoost, PxRange,
            CjkSize, LatinSize, OriginShiftX, VanillaLeftPad, LatinYOffset, BracketYOffset, ColonYOffset,
            PreservePuaIcons, PreserveTitleBrackets, PreserveDecorativeSymbols, PreserveCircledAndRoman);
        string json = JsonSerializer.Serialize(dto);
        return "MTSDF1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    public bool TryImportPresetString(string text, out string error)
    {
        error = string.Empty;
        try
        {
            text = (text ?? string.Empty).Trim();
            if (!text.StartsWith("MTSDF1:", StringComparison.Ordinal))
            {
                error = "无效的预设前缀（需以 MTSDF1: 开头）";
                return false;
            }
            string json = Encoding.UTF8.GetString(Convert.FromBase64String(text["MTSDF1:".Length..]));
            var dto = JsonSerializer.Deserialize<PresetDto>(json);
            if (dto == null) { error = "JSON 解析为空"; return false; }

            EdgeThreshold = Math.Clamp(dto.EdgeThreshold, 0.35f, 0.60f);
            OutlinePx     = Math.Clamp(dto.OutlinePx, 0.0f, 2.5f);
            Gamma         = Math.Clamp(dto.Gamma, 0.60f, 1.35f);
            SmallBoost    = Math.Clamp(dto.SmallBoost, 0.0f, 0.05f);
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
            return true;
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
}
