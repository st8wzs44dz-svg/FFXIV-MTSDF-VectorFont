using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using OmenTools.Dalamud;
using OmenTools.Extensions;

namespace DailyRoutines.ModulesLocal;

/// <summary>
/// Renders crisp cached live preview strips (240x40 RGBA) for all 6 FFXIV font categories:
///   - Vanilla FFXIV preview directly from untouched sqpack .fdt + .tex (via Lumina DataManager)
///   - Custom TTF/OTF/TTC preview via private Win32 GDI font loading (zero handle leaks)
/// </summary>
internal sealed unsafe class FontPreviewService : IDisposable
{
    public const int PREVIEW_W = 240;
    public const int PREVIEW_H = 40;
    private const int SLOT_COUNT = 6;

    private readonly record struct PreviewSpec(
        string SampleText,
        string VanillaFdtPrimary,
        string? VanillaFdtFallback,
        string VanillaTexFormat,
        string? VanillaTexFallbackFormat);

    private static readonly PreviewSpec[] Specs =
    [
        new("艾欧泽亚 光之战士", "common/font/chnaxis_360.fdt",     "common/font/axis_36.fdt", "common/font/font_chn_{0}.tex", "common/font/font{0}.tex"),
        new("Lv.100 12,345 [Abc]", "common/font/chnaxis_360.fdt",  "common/font/axis_36.fdt", "common/font/font_chn_{0}.tex", "common/font/font{0}.tex"),
        new("A1 Q E M5 800",       "common/font/miedingermid_36.fdt", null,                   "common/font/font{0}.tex",      null),
        new("29  15  03",          "common/font/trumpgothic_68.fdt",  null,                   "common/font/font{0}.tex",      null),
        new("12345  +50%",         "common/font/meidinger_40.fdt",    null,                   "common/font/font{0}.tex",      null),
        new("98765! CRIT",         "common/font/jupiter_46.fdt",      null,                   "common/font/font{0}.tex",      null),
    ];

    private readonly IDalamudTextureWrap?[] _vanillaWraps = new IDalamudTextureWrap?[SLOT_COUNT];
    private readonly bool[] _vanillaAttempted = new bool[SLOT_COUNT];
    private readonly (string Key, IDalamudTextureWrap? Wrap)[] _customCache = new (string, IDalamudTextureWrap?)[SLOT_COUNT];
    private bool _disposed;

    public IDalamudTextureWrap? GetVanillaPreview(int slot)
    {
        if (_disposed || slot < 0 || slot >= SLOT_COUNT) return null;
        if (_vanillaAttempted[slot]) return _vanillaWraps[slot];

        _vanillaAttempted[slot] = true;
        try
        {
            var spec = Specs[slot];
            byte[]? alpha = RenderVanillaFdtAlpha(spec);
            if (alpha == null) return null;
            byte[] rgba = ComposePreviewRgba(alpha);
            _vanillaWraps[slot] = CreateTextureWrap(rgba, $"MtsdfPreview_Vanilla_{slot}");
            return _vanillaWraps[slot];
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] Vanilla preview render failed for slot {slot}: {ex.Message}");
            return null;
        }
    }

    public IDalamudTextureWrap? GetCustomPreview(int slot, string fontPath)
    {
        if (_disposed || slot < 0 || slot >= SLOT_COUNT || string.IsNullOrWhiteSpace(fontPath))
            return null;

        string key;
        try
        {
            if (!File.Exists(fontPath)) return null;
            var ticks = File.GetLastWriteTimeUtc(fontPath).Ticks;
            key = $"{fontPath.ToUpperInvariant()}|{ticks}";
        }
        catch
        {
            return null;
        }

        if (string.Equals(_customCache[slot].Key, key, StringComparison.Ordinal))
            return _customCache[slot].Wrap;

        DisposeWrap(ref _customCache[slot].Wrap);
        _customCache[slot] = (key, null);

        try
        {
            byte[]? alpha = RenderCustomFontAlpha(fontPath, Specs[slot].SampleText);
            if (alpha == null) return null;
            byte[] rgba = ComposePreviewRgba(alpha);
            var wrap = CreateTextureWrap(rgba, $"MtsdfPreview_Custom_{slot}");
            _customCache[slot] = (key, wrap);
            return wrap;
        }
        catch (Exception ex)
        {
            DLog.Warning($"[MtsdfVectorFont] Custom preview render failed for '{Path.GetFileName(fontPath)}': {ex.Message}");
            return null;
        }
    }

    public void ClearCustomCache()
    {
        for (int i = 0; i < SLOT_COUNT; i++)
        {
            DisposeWrap(ref _customCache[i].Wrap);
            _customCache[i] = (string.Empty, null);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < SLOT_COUNT; i++)
        {
            DisposeWrap(ref _vanillaWraps[i]);
            _vanillaAttempted[i] = false;
            DisposeWrap(ref _customCache[i].Wrap);
            _customCache[i] = (string.Empty, null);
        }
    }

    private static void DisposeWrap(ref IDalamudTextureWrap? wrap)
    {
        if (wrap == null) return;
        try { wrap.Dispose(); } catch { }
        wrap = null;
    }

    private static IDalamudTextureWrap? CreateTextureWrap(byte[] rgba, string debugName)
    {
        var spec = RawImageSpecification.Rgba32(PREVIEW_W, PREVIEW_H);
        return ITextureProvider.Instance().CreateFromRaw(spec, rgba, debugName);
    }

    // ------------------------------------------------------------------------
    // Vanilla FFXIV sqpack .fdt + .tex Renderer
    // ------------------------------------------------------------------------
    private readonly record struct VanGlyph(ushort TexIdx, ushort U, ushort V, byte W, byte H, sbyte XOff, sbyte YOff);

    private static byte[]? RenderVanillaFdtAlpha(PreviewSpec spec)
    {
        var dataMgr = IDataManager.Instance();
        var fdtFile = dataMgr.GetFile(spec.VanillaFdtPrimary);
        string texFmt = spec.VanillaTexFormat;
        if (fdtFile == null && spec.VanillaFdtFallback != null)
        {
            fdtFile = dataMgr.GetFile(spec.VanillaFdtFallback);
            texFmt = spec.VanillaTexFallbackFormat ?? spec.VanillaTexFormat;
        }
        if (fdtFile == null || fdtFile.Data.Length < 64) return null;

        byte[] fdt = fdtFile.Data;
        int ftOff = BitConverter.ToInt32(fdt, 8);
        if (ftOff < 0 || ftOff + 32 > fdt.Length) return null;
        int gcnt = BitConverter.ToInt32(fdt, ftOff + 4);
        float pts = BitConverter.ToSingle(fdt, ftOff + 20);
        if (pts < 1f) pts = 36f;
        if (gcnt <= 0 || ftOff + 32L + gcnt * 16L > fdt.Length) return null;

        var needed = new HashSet<int>();
        foreach (char ch in spec.SampleText) needed.Add(ch);

        var glyphMap = new Dictionary<int, VanGlyph>(needed.Count);
        for (int i = 0; i < gcnt; i++)
        {
            int o = ftOff + 32 + i * 16;
            uint rawCp = BitConverter.ToUInt32(fdt, o);
            int cp = DecodeFdtUtf8(rawCp);
            if (cp < 0 || !needed.Contains(cp) || glyphMap.ContainsKey(cp)) continue;
            glyphMap[cp] = new VanGlyph(
                BitConverter.ToUInt16(fdt, o + 6),
                BitConverter.ToUInt16(fdt, o + 8),
                BitConverter.ToUInt16(fdt, o + 10),
                fdt[o + 12], fdt[o + 13], (sbyte)fdt[o + 14], (sbyte)fdt[o + 15]);
            if (glyphMap.Count == needed.Count) break;
        }
        if (glyphMap.Count == 0) return null;

        var pageCache = new Dictionary<int, byte[]>();
        byte SampleTex(int page, int ch, int x, int y)
        {
            if (!pageCache.TryGetValue(page, out var raw))
            {
                raw = dataMgr.GetFile(string.Format(texFmt, page + 1))?.Data ?? Array.Empty<byte>();
                pageCache[page] = raw;
            }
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

        // Layout sample string in native glyph coordinates and compute tight ink bounding box
        var placed = new List<(VanGlyph G, int X, int Y)>(spec.SampleText.Length);
        int penX = 0;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        int spaceAdv = Math.Max(4, (int)Math.Round(pts * 0.28));

        foreach (char c in spec.SampleText)
        {
            if (!glyphMap.TryGetValue(c, out var g))
            {
                penX += spaceAdv;
                continue;
            }
            int adv = g.W + g.XOff;
            if (adv <= 0) adv = spaceAdv;
            if (g.W > 0 && g.H > 0)
            {
                placed.Add((g, penX, g.YOff));
                int pg = g.TexIdx / 4, ch = g.TexIdx % 4;
                for (int y = 0; y < g.H; y++)
                {
                    for (int x = 0; x < g.W; x++)
                    {
                        if (SampleTex(pg, ch, g.U + x, g.V + y) >= 24)
                        {
                            int gx = penX + x, gy = g.YOff + y;
                            if (gx < minX) minX = gx;
                            if (gx > maxX) maxX = gx;
                            if (gy < minY) minY = gy;
                            if (gy > maxY) maxY = gy;
                        }
                    }
                }
            }
            penX += adv;
        }
        if (minX > maxX || minY > maxY) return null;

        int inkW = maxX - minX + 1;
        int inkH = maxY - minY + 1;

        byte[] srcBuf = new byte[inkW * inkH];
        foreach (var (g, px, py) in placed)
        {
            int pg = g.TexIdx / 4, ch = g.TexIdx % 4;
            for (int y = 0; y < g.H; y++)
            {
                int dy = (py + y) - minY;
                if (dy < 0 || dy >= inkH) continue;
                int rowOff = dy * inkW;
                for (int x = 0; x < g.W; x++)
                {
                    int dx = (px + x) - minX;
                    if (dx < 0 || dx >= inkW) continue;
                    byte a = SampleTex(pg, ch, g.U + x, g.V + y);
                    if (a > srcBuf[rowOff + dx]) srcBuf[rowOff + dx] = a;
                }
            }
        }

        float scaleY = (PREVIEW_H - 12f) / Math.Max(1f, inkH);
        float scaleX = (PREVIEW_W - 18f) / Math.Max(1f, inkW);
        float scale = Math.Min(scaleX, scaleY);
        float drawW = inkW * scale;
        float drawH = inkH * scale;
        float offX = (PREVIEW_W - drawW) * 0.5f;
        float offY = (PREVIEW_H - drawH) * 0.5f;

        byte[] outAlpha = new byte[PREVIEW_W * PREVIEW_H];
        for (int dy = 0; dy < PREVIEW_H; dy++)
        {
            float sy = (dy + 0.5f - offY) / scale - 0.5f;
            if (sy < -0.5f || sy > inkH - 0.5f) continue;
            float csy = Math.Clamp(sy, 0f, Math.Max(0f, inkH - 1.0001f));
            int iy0 = (int)csy, iy1 = Math.Min(inkH - 1, iy0 + 1);
            float fy = csy - iy0;

            for (int dx = 0; dx < PREVIEW_W; dx++)
            {
                float sx = (dx + 0.5f - offX) / scale - 0.5f;
                if (sx < -0.5f || sx > inkW - 0.5f) continue;
                float csx = Math.Clamp(sx, 0f, Math.Max(0f, inkW - 1.0001f));
                int ix0 = (int)csx, ix1 = Math.Min(inkW - 1, ix0 + 1);
                float fx = csx - ix0;

                float v00 = srcBuf[iy0 * inkW + ix0];
                float v10 = srcBuf[iy0 * inkW + ix1];
                float v01 = srcBuf[iy1 * inkW + ix0];
                float v11 = srcBuf[iy1 * inkW + ix1];
                float v = (v00 * (1f - fx) + v10 * fx) * (1f - fy) + (v01 * (1f - fx) + v11 * fx) * fy;
                outAlpha[dy * PREVIEW_W + dx] = (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
            }
        }
        return outAlpha;
    }

    private static int DecodeFdtUtf8(uint rawCp)
    {
        Span<byte> b = stackalloc byte[4];
        b[0] = (byte)(rawCp >> 24); b[1] = (byte)(rawCp >> 16); b[2] = (byte)(rawCp >> 8); b[3] = (byte)rawCp;
        int start = 0; while (start < 3 && b[start] == 0) start++;
        try { var s = Encoding.UTF8.GetString(b[start..]); return s.Length == 1 ? s[0] : -1; }
        catch { return -1; }
    }

    // ------------------------------------------------------------------------
    // Custom TTF / OTF / TTC Renderer via Private Win32 GDI
    // ------------------------------------------------------------------------
    private const uint FR_PRIVATE          = 0x10;
    private const uint QFR_LOGFONT         = 2;
    private const int  TRANSPARENT         = 1;
    private const byte DEFAULT_CHARSET     = 1;
    private const byte ANTIALIASED_QUALITY = 4;
    private const uint DT_CENTER           = 0x00000001;
    private const uint DT_VCENTER          = 0x00000004;
    private const uint DT_SINGLELINE       = 0x00000020;
    private const uint DT_CALCRECT         = 0x00000400;
    private const uint DT_NOPREFIX         = 0x00000800;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONTW
    {
        public int  lfHeight;
        public int  lfWidth;
        public int  lfEscapement;
        public int  lfOrientation;
        public int  lfWeight;
        public byte lfItalic;
        public byte lfUnderline;
        public byte lfStrikeOut;
        public byte lfCharSet;
        public byte lfOutPrecision;
        public byte lfClipPrecision;
        public byte lfQuality;
        public byte lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint   biSize;
        public int    biWidth;
        public int    biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint   biCompression;
        public uint   biSizeImage;
        public int    biXPelsPerMeter;
        public int    biYPelsPerMeter;
        public uint   biClrUsed;
        public uint   biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint             bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int AddFontResourceExW(string lpszFilename, uint fl, nint pdv);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool RemoveFontResourceExW(string lpFileName, uint fl, nint pdv);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetFontResourceInfoW(string lpFileName, ref uint cbBuffer, nint lpBuffer, uint dwQueryType);

    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint CreateFontIndirectW(ref LOGFONTW lplf);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern int  SetBkMode(nint hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetBkColor(nint hdc, uint color);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint hdc, uint color);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(nint hdc, string lpchText, int cchText, ref RECT lprc, uint format);

    private static byte[]? RenderCustomFontAlpha(string fontPath, string text)
    {
        int added = AddFontResourceExW(fontPath, FR_PRIVATE, 0);
        if (added <= 0) return null;

        nint hdc = 0, hBmp = 0, oldBmp = 0, hFont = 0, oldFont = 0;
        try
        {
            uint cb = 0;
            GetFontResourceInfoW(fontPath, ref cb, 0, QFR_LOGFONT);
            int lfSize = Marshal.SizeOf<LOGFONTW>();
            if (cb < (uint)lfSize) return null;

            byte[] lfBuf = new byte[cb];
            LOGFONTW chosen = default;
            bool found = false;
            fixed (byte* pLf = lfBuf)
            {
                if (!GetFontResourceInfoW(fontPath, ref cb, (nint)pLf, QFR_LOGFONT))
                    return null;
                int count = (int)(cb / (uint)lfSize);
                for (int i = 0; i < count; i++)
                {
                    var candidate = Marshal.PtrToStructure<LOGFONTW>((nint)(pLf + i * lfSize));
                    if (!string.IsNullOrWhiteSpace(candidate.lfFaceName) && !candidate.lfFaceName.StartsWith('@'))
                    {
                        chosen = candidate;
                        found = true;
                        break;
                    }
                }
            }
            if (!found) return null;

            hdc = CreateCompatibleDC(0);
            if (hdc == 0) return null;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize        = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth       = PREVIEW_W,
                    biHeight      = -PREVIEW_H, // top-down DIB
                    biPlanes      = 1,
                    biBitCount    = 32,
                    biCompression = 0,
                }
            };

            hBmp = CreateDIBSection(hdc, ref bmi, 0, out nint pBits, 0, 0);
            if (hBmp == 0 || pBits == 0) return null;
            oldBmp = SelectObject(hdc, hBmp);

            // Clear to black
            int totalBytes = PREVIEW_W * PREVIEW_H * 4;
            new Span<byte>((void*)pBits, totalBytes).Clear();

            chosen.lfHeight    = -26;
            chosen.lfWidth     = 0;
            chosen.lfCharSet   = DEFAULT_CHARSET;
            chosen.lfQuality   = ANTIALIASED_QUALITY;
            chosen.lfUnderline = 0;
            chosen.lfStrikeOut = 0;

            hFont = CreateFontIndirectW(ref chosen);
            if (hFont == 0) return null;
            oldFont = SelectObject(hdc, hFont);

            SetBkMode(hdc, TRANSPARENT);
            SetBkColor(hdc, 0x00000000);
            SetTextColor(hdc, 0x00FFFFFF);

            // Measure & auto-shrink once if sample text exceeds preview width
            var calcRect = new RECT { Left = 0, Top = 0, Right = PREVIEW_W, Bottom = PREVIEW_H };
            DrawTextW(hdc, text, text.Length, ref calcRect, DT_SINGLELINE | DT_CALCRECT | DT_NOPREFIX);
            int measuredW = calcRect.Right - calcRect.Left;
            if (measuredW > PREVIEW_W - 14)
            {
                int shrunkH = Math.Clamp((int)Math.Floor(26.0 * (PREVIEW_W - 18.0) / measuredW), 10, 26);
                chosen.lfHeight = -shrunkH;
                SelectObject(hdc, oldFont);
                DeleteObject(hFont);
                hFont = CreateFontIndirectW(ref chosen);
                if (hFont == 0) { oldFont = 0; return null; }
                oldFont = SelectObject(hdc, hFont);
            }

            var drawRect = new RECT { Left = 6, Top = 0, Right = PREVIEW_W - 6, Bottom = PREVIEW_H };
            DrawTextW(hdc, text, text.Length, ref drawRect, DT_SINGLELINE | DT_CENTER | DT_VCENTER | DT_NOPREFIX);

            byte* px = (byte*)pBits;
            byte[] alpha = new byte[PREVIEW_W * PREVIEW_H];
            for (int i = 0; i < alpha.Length; i++)
            {
                byte b = px[i * 4 + 0];
                byte g = px[i * 4 + 1];
                byte r = px[i * 4 + 2];
                alpha[i] = Math.Max(r, Math.Max(g, b));
            }
            return alpha;
        }
        finally
        {
            if (oldFont != 0) SelectObject(hdc, oldFont);
            if (hFont != 0)   DeleteObject(hFont);
            if (oldBmp != 0)  SelectObject(hdc, oldBmp);
            if (hBmp != 0)    DeleteObject(hBmp);
            if (hdc != 0)     DeleteDC(hdc);
            RemoveFontResourceExW(fontPath, FR_PRIVATE, 0);
        }
    }

    // ------------------------------------------------------------------------
    // Shared Preview Card Compositor (Dark Slate Pill + 1px Crisp Outline)
    // ------------------------------------------------------------------------
    private static byte[] ComposePreviewRgba(byte[] textAlpha)
    {
        byte[] rgba = new byte[PREVIEW_W * PREVIEW_H * 4];
        for (int y = 0; y < PREVIEW_H; y++)
        {
            for (int x = 0; x < PREVIEW_W; x++)
            {
                int i = y * PREVIEW_W + x;
                bool isBorder = x == 0 || y == 0 || x == PREVIEW_W - 1 || y == PREVIEW_H - 1;

                // Backdrop RGB & A
                float bgR = isBorder ? 82f  : 22f;
                float bgG = isBorder ? 96f  : 26f;
                float bgB = isBorder ? 120f : 35f;
                float bgA = isBorder ? 0.67f : 0.88f;

                // 8-neighbor max alpha for 1px dark outline
                byte maxNb = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= PREVIEW_H) continue;
                    int row = ny * PREVIEW_W;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = x + dx;
                        if (nx < 0 || nx >= PREVIEW_W) continue;
                        byte nb = textAlpha[row + nx];
                        if (nb > maxNb) maxNb = nb;
                    }
                }

                float r = bgR, g = bgG, b = bgB, a = bgA;

                if (maxNb > 0)
                {
                    float oa = (maxNb / 255f) * 0.86f;
                    float outA = oa + a * (1f - oa);
                    if (outA > 1e-4f)
                    {
                        r = (0f * oa + r * a * (1f - oa)) / outA;
                        g = (0f * oa + g * a * (1f - oa)) / outA;
                        b = (0f * oa + b * a * (1f - oa)) / outA;
                        a = outA;
                    }
                }

                byte fg = textAlpha[i];
                if (fg > 0)
                {
                    float fa = fg / 255f;
                    float outA = fa + a * (1f - fa);
                    if (outA > 1e-4f)
                    {
                        r = (248f * fa + r * a * (1f - fa)) / outA;
                        g = (250f * fa + g * a * (1f - fa)) / outA;
                        b = (255f * fa + b * a * (1f - fa)) / outA;
                        a = outA;
                    }
                }

                int p = i * 4;
                rgba[p + 0] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
                rgba[p + 1] = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
                rgba[p + 2] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
                rgba[p + 3] = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            }
        }
        return rgba;
    }
}
